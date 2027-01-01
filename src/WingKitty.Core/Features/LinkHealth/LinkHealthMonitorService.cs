using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WingKitty.Core.Caching;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Audit;
using WingKitty.Core.Features.Notifications;
using WingKitty.Core.Features.Upstream;
using WingKitty.Core.Notifications;
using WingKitty.Core.Options;

namespace WingKitty.Core.Features.LinkHealth;

public sealed partial class LinkHealthMonitorService(
    AppDbContext db,
    IHttpClientFactory httpClientFactory,
    AuditService auditService,
    NotificationDispatchChannel notificationChannel,
    HybridCache cache,
    IOptions<WingKittyOptions> optionsAccessor,
    TimeProvider timeProvider,
    ILogger<LinkHealthMonitorService> logger)
{
    private static readonly SemaphoreSlim BatchGate = new(1, 1);

    public async Task<LinkHealthFeedSummaryDto> GetFeedSummaryAsync(
        Feed feed,
        bool includeUnpublished,
        CancellationToken cancellationToken = default)
    {
        EnsureNotVirtual(feed);

        var query = db.Installers
            .AsNoTracking()
            .Where(i => i.PackageVersion.Package.FeedId == feed.Id &&
                        i.BlobSha256 == null &&
                        i.ExternalUrl != null);

        if (!includeUnpublished)
            query = query.Where(i => i.PackageVersion.Status == PackageVersionStatus.Published);

        var counts = await query
            .GroupBy(i => i.LinkHealthStatus)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var lastChecked = await query
            .Where(i => i.LastCheckedAt != null)
            .Select(i => i.LastCheckedAt)
            .MaxAsync(cancellationToken);

        int CountOf(LinkHealthStatus status) => counts.FirstOrDefault(c => c.Status == status)?.Count ?? 0;

        return new LinkHealthFeedSummaryDto(
            feed.Slug,
            counts.Sum(c => c.Count),
            CountOf(LinkHealthStatus.Healthy),
            CountOf(LinkHealthStatus.Broken),
            CountOf(LinkHealthStatus.HashDrift),
            CountOf(LinkHealthStatus.Unknown),
            lastChecked);
    }

    public async Task<LinkHealthCheckSummaryDto> CheckPackageVersionAsync(
        Feed feed,
        string packageIdentifier,
        string version,
        bool? verifyHash = null,
        CancellationToken cancellationToken = default)
    {
        EnsureNotVirtual(feed);
        var options = optionsAccessor.Value;
        EnsureAllowed(options);

        var exists = await db.PackageVersions
            .AsNoTracking()
            .AnyAsync(
                v => v.Package.FeedId == feed.Id &&
                     v.Package.PackageIdentifier == packageIdentifier.Trim() &&
                     v.Version == version.Trim(),
                cancellationToken);
        if (!exists)
        {
            throw new KeyNotFoundException(
                $"Package version '{packageIdentifier}@{version}' was not found in feed '{feed.Slug}'.");
        }

        var installers = await db.Installers
            .Include(i => i.PackageVersion)
            .ThenInclude(v => v.Package)
            .ThenInclude(p => p.Feed)
            .Where(i => i.PackageVersion.Package.FeedId == feed.Id &&
                        i.PackageVersion.Package.PackageIdentifier == packageIdentifier.Trim() &&
                        i.PackageVersion.Version == version.Trim() &&
                        i.BlobSha256 == null &&
                        i.ExternalUrl != null)
            .OrderBy(i => i.Id)
            .ToListAsync(cancellationToken);

        return await CheckInstallersAsync(
            installers,
            verifyHash ?? options.LinkHealth.VerifyHash,
            options,
            cancellationToken);
    }

    public async Task<LinkHealthCheckSummaryDto> CheckDueInstallersAsync(
        int? batchSize = null,
        bool? verifyHash = null,
        bool throwIfDisabled = false,
        CancellationToken cancellationToken = default)
    {
        var options = optionsAccessor.Value;
        if (throwIfDisabled)
            EnsureAllowed(options);
        else if (options.Network.AirGap || !options.LinkHealth.Enabled)
            return new LinkHealthCheckSummaryDto(0, 0, 0, 0, 0, []);

        if (!await BatchGate.WaitAsync(0, cancellationToken))
        {
            if (throwIfDisabled)
                throw new InvalidOperationException("A link health batch check is already running.");

            return new LinkHealthCheckSummaryDto(0, 0, 0, 0, 0, []);
        }

        try
        {
            var limit = Math.Clamp(batchSize ?? options.LinkHealth.BatchSize, 1, 200);
            var threshold = timeProvider.GetUtcNow()
                .AddHours(-Math.Clamp(options.LinkHealth.CheckIntervalHours, 1, 168));

            // Order NULL LastCheckedAt rows FIRST (PostgreSQL ASC defaults to NULLS LAST).
            var installers = await db.Installers
                .Include(i => i.PackageVersion)
                .ThenInclude(v => v.Package)
                .ThenInclude(p => p.Feed)
                .Where(i => i.BlobSha256 == null &&
                            i.ExternalUrl != null &&
                            i.PackageVersion.Status == PackageVersionStatus.Published &&
                            (i.LastCheckedAt == null || i.LastCheckedAt <= threshold))
                .OrderBy(i => i.LastCheckedAt.HasValue)
                .ThenBy(i => i.LastCheckedAt)
                .Take(limit)
                .ToListAsync(cancellationToken);

            return await CheckInstallersAsync(
                installers,
                verifyHash ?? options.LinkHealth.VerifyHash,
                options,
                cancellationToken);
        }
        finally
        {
            BatchGate.Release();
        }
    }

    public static async Task<LinkProbeOutcome> ProbeUrlAsync(
        HttpClient client,
        string externalUrl,
        string expectedSha256,
        bool verifyHash,
        WingKittyOptions options,
        CancellationToken cancellationToken)
    {
        if (options.Network.AirGap)
        {
            throw new AirGapDisabledException(
                "External link health checks are disabled while AirGap mode is enabled.");
        }

        Uri initialUri;
        try
        {
            initialUri = await UpstreamHttpClientFactory.ValidateOutboundUriAsync(
                externalUrl, options, cancellationToken);
        }
        catch (AirGapDisabledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return new LinkProbeOutcome(
                LinkHealthStatus.Broken, false, null, null,
                NotificationChannelHelpers.SanitizeErrorMessage(ex.Message));
        }

        try
        {
            var (headResp, resolvedUri) = await UpstreamHttpClientFactory.SendMethodWithSafeRedirectsAsync(
                client, HttpMethod.Head, initialUri, options, configureRequest: null, cancellationToken);

            long? contentLength;
            int statusCode;
            using (headResp)
            {
                statusCode = (int)headResp.StatusCode;
                contentLength = headResp.Content.Headers.ContentLength;

                if (headResp.StatusCode is HttpStatusCode.MethodNotAllowed
                    or HttpStatusCode.NotImplemented
                    or HttpStatusCode.Forbidden)
                {
                    var (rangeResp, rangeUri) = await UpstreamHttpClientFactory.SendMethodWithSafeRedirectsAsync(
                        client,
                        HttpMethod.Get,
                        resolvedUri,
                        options,
                        req => req.Headers.Range = new RangeHeaderValue(0, 0),
                        cancellationToken);

                    using (rangeResp)
                    {
                        resolvedUri = rangeUri;
                        statusCode = (int)rangeResp.StatusCode;
                        contentLength = rangeResp.StatusCode == HttpStatusCode.PartialContent
                            ? rangeResp.Content.Headers.ContentRange?.Length
                            : rangeResp.Content.Headers.ContentLength;

                        if (!rangeResp.IsSuccessStatusCode)
                        {
                            return new LinkProbeOutcome(
                                LinkHealthStatus.Broken, false, null, statusCode,
                                $"HTTP {statusCode} {rangeResp.ReasonPhrase}".Trim());
                        }
                    }
                }
                else if (!headResp.IsSuccessStatusCode)
                {
                    return new LinkProbeOutcome(
                        LinkHealthStatus.Broken, false, null, statusCode,
                        $"HTTP {statusCode} {headResp.ReasonPhrase}".Trim());
                }
            }

            if (!verifyHash)
                return new LinkProbeOutcome(LinkHealthStatus.Healthy, false, null, statusCode, null);

            var maxHashBytes = Math.Max(1024L, options.LinkHealth.MaxHashCheckBytes);
            if (contentLength is long knownSize && knownSize > maxHashBytes)
            {
                return new LinkProbeOutcome(
                    LinkHealthStatus.Healthy,
                    false,
                    null,
                    statusCode,
                    $"Reachable; SHA-256 verification skipped ({knownSize} bytes exceeds limit {maxHashBytes}).");
            }

            var (getResp, _) = await UpstreamHttpClientFactory.SendMethodWithSafeRedirectsAsync(
                client, HttpMethod.Get, resolvedUri, options, configureRequest: null, cancellationToken);
            using (getResp)
            {
                if (!getResp.IsSuccessStatusCode)
                {
                    return new LinkProbeOutcome(
                        LinkHealthStatus.Broken,
                        false,
                        null,
                        (int)getResp.StatusCode,
                        $"HTTP {(int)getResp.StatusCode} during SHA-256 verification.");
                }

                var observedSha256 = await ComputeStreamSha256BoundedAsync(getResp, maxHashBytes, cancellationToken);
                if (observedSha256 is null)
                {
                    return new LinkProbeOutcome(
                        LinkHealthStatus.Healthy,
                        false,
                        null,
                        (int)getResp.StatusCode,
                        $"Reachable; SHA-256 verification skipped (stream exceeded limit {maxHashBytes} bytes).");
                }

                if (!string.Equals(observedSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return new LinkProbeOutcome(
                        LinkHealthStatus.HashDrift,
                        true,
                        observedSha256,
                        (int)getResp.StatusCode,
                        $"Expected SHA-256 '{expectedSha256.ToLowerInvariant()}', observed '{observedSha256}'.");
                }

                return new LinkProbeOutcome(
                    LinkHealthStatus.Healthy, true, observedSha256, (int)getResp.StatusCode, null);
            }
        }
        catch (AirGapDisabledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            if (cancellationToken.IsCancellationRequested)
                throw;

            return new LinkProbeOutcome(
                LinkHealthStatus.Broken, false, null, null,
                NotificationChannelHelpers.SanitizeErrorMessage(ex.Message));
        }
    }

    private async Task<LinkHealthCheckSummaryDto> CheckInstallersAsync(
        List<Installer> installers,
        bool verifyHash,
        WingKittyOptions options,
        CancellationToken cancellationToken)
    {
        if (installers.Count == 0)
            return new LinkHealthCheckSummaryDto(0, 0, 0, 0, 0, []);

        var now = timeProvider.GetUtcNow();
        var items = new List<LinkHealthCheckItemResultDto>(installers.Count);
        var pendingAlerts = new List<PendingTransitionAlert>();
        var invalidatedFeeds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var invalidatedPackages = new HashSet<(string FeedSlug, string PackageId)>();
        var healthy = 0;
        var broken = 0;
        var drift = 0;
        var quarantined = 0;

        using var client = httpClientFactory.CreateClient(UpstreamHttpClientFactory.HttpClientName);

        foreach (var installer in installers)
        {
            // Stop cleanly if AirGap was enabled mid-batch rather than marking healthy links as Broken.
            if (optionsAccessor.Value.Network.AirGap)
                break;

            var previous = installer.LinkHealthStatus;
            LinkProbeOutcome outcome;
            try
            {
                outcome = await ProbeUrlAsync(
                    client, installer.ExternalUrl!, installer.InstallerSha256, verifyHash, optionsAccessor.Value,
                    cancellationToken);
            }
            catch (AirGapDisabledException)
            {
                break;
            }

            installer.LinkHealthStatus = outcome.Status;
            installer.LastCheckedAt = now;

            var autoQuarantined = false;
            var version = installer.PackageVersion;
            var package = version.Package;
            var feed = package.Feed;

            if (outcome.Status == LinkHealthStatus.HashDrift &&
                options.LinkHealth.AutoQuarantineOnHashDrift &&
                version.Status == PackageVersionStatus.Published)
            {
                var reason = $"Auto-quarantined due to external SHA-256 hash drift: {outcome.Detail}";
                if (reason.Length > 1024)
                    reason = reason[..1024];

                version.Status = PackageVersionStatus.Quarantined;
                version.QuarantineReason = reason;
                package.UpdatedAt = now;
                db.VersionApprovals.Add(new VersionApproval
                {
                    PackageVersionId = version.Id,
                    ReviewerUserId = Guid.Empty,
                    Decision = ApprovalDecision.Quarantined,
                    Comment = reason,
                    CreatedAt = now,
                });
                autoQuarantined = true;
                quarantined++;
                invalidatedFeeds.Add(feed.Slug);
                invalidatedPackages.Add((feed.Slug, package.PackageIdentifier));
            }

            switch (outcome.Status)
            {
                case LinkHealthStatus.Healthy:
                    healthy++;
                    break;
                case LinkHealthStatus.Broken:
                    broken++;
                    break;
                case LinkHealthStatus.HashDrift:
                    drift++;
                    break;
            }

            items.Add(new LinkHealthCheckItemResultDto(
                installer.Id,
                package.PackageIdentifier,
                version.Version,
                installer.ExternalUrl!,
                previous,
                outcome.Status,
                outcome.HashVerified,
                autoQuarantined,
                outcome.Detail));

            if (outcome.Status != previous &&
                outcome.Status is LinkHealthStatus.Broken or LinkHealthStatus.HashDrift)
            {
                pendingAlerts.Add(new PendingTransitionAlert(feed, package, version, installer, outcome,
                    autoQuarantined));
            }
        }

        // Persist all state updates and invalidate caches BEFORE writing audit entries or enqueueing alerts.
        await db.SaveChangesAsync(cancellationToken);

        foreach (var feedSlug in invalidatedFeeds)
            await cache.RemoveByTagAsync(WingKittyCacheTags.Feed(feedSlug), cancellationToken);
        foreach (var (feedSlug, packageId) in invalidatedPackages)
            await cache.RemoveByTagAsync(WingKittyCacheTags.Package(feedSlug, packageId), cancellationToken);

        foreach (var alert in pendingAlerts)
        {
            await RecordTransitionAlertAsync(
                alert.Feed, alert.Package, alert.Version, alert.Installer, alert.Outcome, alert.AutoQuarantined, now,
                cancellationToken);
        }

        if (items.Count > 0)
            LogBatchChecked(logger, items.Count, healthy, broken, drift, quarantined);

        return new LinkHealthCheckSummaryDto(items.Count, healthy, broken, drift, quarantined, items);
    }

    private async Task RecordTransitionAlertAsync(
        Feed feed,
        Package package,
        PackageVersion version,
        Installer installer,
        LinkProbeOutcome outcome,
        bool autoQuarantined,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var isDrift = outcome.Status == LinkHealthStatus.HashDrift;
        var eventType = isDrift ? NotificationEventTypes.PackageHashDrift : NotificationEventTypes.PackageLinkBroken;
        var resource = $"{feed.Slug}/{package.PackageIdentifier}@{version.Version}";
        var safeUrl = UpstreamHttpClientFactory.SanitizeUrlForError(installer.ExternalUrl ?? string.Empty);

        await auditService.RecordAsync(
            new AuditRecordRequest(
                ActorUserId: null,
                ActorName: "system:link-health",
                Action: eventType,
                ResourceType: "Installer",
                ResourceId: $"{resource}/{installer.InstallerIdentifier ?? installer.Id.ToString("D")}",
                Details: new
                {
                    externalUrl = safeUrl,
                    status = outcome.Status.ToString(),
                    detail = outcome.Detail,
                    autoQuarantined,
                }),
            cancellationToken);

        var metadata = new Dictionary<string, string>
        {
            ["Feed"] = feed.Slug,
            ["Package"] = package.PackageIdentifier,
            ["Version"] = version.Version,
            ["Url"] = safeUrl,
            ["Status"] = outcome.Status.ToString(),
        };

        notificationChannel.Enqueue(
            new NotificationEvent(
                eventType,
                isDrift
                    ? $"Hash drift detected for {package.PackageIdentifier} {version.Version}"
                    : $"Broken external link for {package.PackageIdentifier} {version.Version}",
                $"{outcome.Detail ?? outcome.Status.ToString()}{(autoQuarantined ? " (auto-quarantined)" : string.Empty)}",
                now,
                metadata),
            feed.Id);

        if (autoQuarantined)
        {
            notificationChannel.Enqueue(
                new NotificationEvent(
                    NotificationEventTypes.PackageQuarantined,
                    $"{package.PackageIdentifier} {version.Version} auto-quarantined",
                    $"External installer SHA-256 drift detected in feed '{feed.Slug}'.",
                    now,
                    metadata),
                feed.Id);
        }
    }

    private static void EnsureNotVirtual(Feed feed)
    {
        if (feed.FeedType == FeedType.Virtual)
            throw new InvalidOperationException("Link health monitoring is not supported on Virtual feeds.");
    }

    private static void EnsureAllowed(WingKittyOptions options)
    {
        if (options.Network.AirGap)
        {
            throw new AirGapDisabledException(
                "External link health checks are disabled while AirGap mode is enabled.");
        }

        if (!options.LinkHealth.Enabled)
            throw new InvalidOperationException("Link health monitoring is disabled by server configuration.");
    }

    private static async Task<string?> ComputeStreamSha256BoundedAsync(
        HttpResponseMessage response,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81_920];
        long total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read <= 0)
                break;

            total += read;
            if (total > maxBytes)
                return null;

            sha256.AppendData(buffer.AsSpan(0, read));
        }

        return Convert.ToHexStringLower(sha256.GetHashAndReset());
    }

    private sealed record PendingTransitionAlert(
        Feed Feed,
        Package Package,
        PackageVersion Version,
        Installer Installer,
        LinkProbeOutcome Outcome,
        bool AutoQuarantined);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Link health checked {Total} external installers (healthy={Healthy}, broken={Broken}, hashDrift={Drift}, autoQuarantined={Quarantined})")]
    private static partial void LogBatchChecked(
        ILogger logger, int total, int healthy, int broken, int drift, int quarantined);
}

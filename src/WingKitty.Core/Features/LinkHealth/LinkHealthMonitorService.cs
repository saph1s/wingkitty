using System.Buffers;
using System.Collections.Concurrent;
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
    IOptionsMonitor<WingKittyOptions> optionsMonitor,
    TimeProvider timeProvider,
    ILogger<LinkHealthMonitorService> logger)
{
    private static readonly SemaphoreSlim BatchGate = new(1, 1);
    private static readonly Lock VersionGatesLock = new();
    private static readonly ConcurrentDictionary<Guid, VersionGateEntry> VersionGates = new();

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
        var options = optionsMonitor.CurrentValue;
        EnsureAllowed(options);

        var trimmedId = packageIdentifier.Trim();
        var trimmedVersion = version.Trim();

        var versionId = await db.PackageVersions
            .AsNoTracking()
            .Where(v => v.Package.FeedId == feed.Id &&
                        v.Package.PackageIdentifier == trimmedId &&
                        v.Version == trimmedVersion)
            .Select(v => (Guid?)v.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (!versionId.HasValue)
        {
            throw new KeyNotFoundException(
                $"Package version '{packageIdentifier}@{version}' was not found in feed '{feed.Slug}'.");
        }

        var gate = AcquireVersionGate(versionId.Value);
        try
        {
            if (!await gate.Semaphore.WaitAsync(0, cancellationToken))
            {
                throw new InvalidOperationException(
                    $"A link health check is already running for '{trimmedId}@{trimmedVersion}'.");
            }

            try
            {
                var installers = await db.Installers
                    .Include(i => i.PackageVersion)
                    .ThenInclude(v => v.Package)
                    .ThenInclude(p => p.Feed)
                    .Where(i => i.PackageVersionId == versionId.Value &&
                                i.BlobSha256 == null &&
                                i.ExternalUrl != null)
                    .OrderBy(i => i.Id)
                    .ToListAsync(cancellationToken);

                return await CheckInstallersAsync(
                    installers,
                    verifyHash ?? options.LinkHealth.VerifyHash,
                    cancellationToken);
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }
        finally
        {
            ReleaseVersionGate(versionId.Value, gate);
        }
    }

    public async Task<LinkHealthCheckSummaryDto> CheckDueInstallersAsync(
        int? batchSize = null,
        bool? verifyHash = null,
        bool throwIfDisabled = false,
        CancellationToken cancellationToken = default)
    {
        var options = optionsMonitor.CurrentValue;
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
            var (headResp, resolvedUri) = await SendWithTransientRetryAsync(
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
                    var (rangeResp, rangeUri) = await SendWithTransientRetryAsync(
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

                var downloadTimeout = TimeSpan.FromSeconds(Math.Max(options.Upstream.HttpTimeoutSeconds * 5, 300));
                var observedSha256 = await ComputeStreamSha256BoundedAsync(
                    getResp, maxHashBytes, downloadTimeout, cancellationToken);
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
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            if (cancellationToken.IsCancellationRequested)
                throw;

            return new LinkProbeOutcome(
                LinkHealthStatus.Broken, false, null, null,
                NotificationChannelHelpers.SanitizeErrorMessage(ex.Message));
        }
    }

    internal static LinkHealthStatus ResolveEffectiveStatus(LinkHealthStatus previous, LinkProbeOutcome outcome) =>
        outcome.Status == LinkHealthStatus.Healthy &&
        !outcome.HashVerified &&
        previous == LinkHealthStatus.HashDrift
            ? LinkHealthStatus.HashDrift
            : outcome.Status;

    private async Task<LinkHealthCheckSummaryDto> CheckInstallersAsync(
        List<Installer> installers,
        bool verifyHash,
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

        var client = httpClientFactory.CreateClient(UpstreamHttpClientFactory.HttpClientName);

        foreach (var installer in installers)
        {
            // Stop cleanly if AirGap was enabled mid-batch rather than marking healthy links as Broken.
            var currentOptions = optionsMonitor.CurrentValue;
            if (currentOptions.Network.AirGap)
                break;

            var previous = installer.LinkHealthStatus;
            LinkProbeOutcome outcome;
            try
            {
                outcome = await ProbeUrlAsync(
                    client, installer.ExternalUrl!, installer.InstallerSha256, verifyHash, currentOptions,
                    cancellationToken);
            }
            catch (AirGapDisabledException)
            {
                break;
            }

            var effectiveStatus = ResolveEffectiveStatus(previous, outcome);
            var effectiveDetail = effectiveStatus == LinkHealthStatus.HashDrift &&
                                  outcome.Status == LinkHealthStatus.Healthy &&
                                  !outcome.HashVerified
                ? $"Prior HashDrift status preserved because SHA-256 was not re-verified. {outcome.Detail}".Trim()
                : outcome.Detail;

            installer.LinkHealthStatus = effectiveStatus;
            installer.LastCheckedAt = now;

            var autoQuarantined = false;
            var version = installer.PackageVersion;
            var package = version.Package;
            var feed = package.Feed;
            VersionApproval? addedApproval = null;
            var prevVersionStatus = version.Status;
            var prevQuarantineReason = version.QuarantineReason;
            var prevPackageUpdatedAt = package.UpdatedAt;

            if (effectiveStatus == LinkHealthStatus.HashDrift &&
                outcome.HashVerified &&
                currentOptions.LinkHealth.AutoQuarantineOnHashDrift &&
                version.Status == PackageVersionStatus.Published)
            {
                var reason = $"Auto-quarantined due to external SHA-256 hash drift: {effectiveDetail}";
                if (reason.Length > 1024)
                    reason = reason[..1024];

                version.Status = PackageVersionStatus.Quarantined;
                version.QuarantineReason = reason;
                package.UpdatedAt = now;
                addedApproval = new VersionApproval
                {
                    PackageVersionId = version.Id,
                    ReviewerUserId = Guid.Empty,
                    Decision = ApprovalDecision.Quarantined,
                    Comment = reason,
                    CreatedAt = now,
                };
                db.VersionApprovals.Add(addedApproval);
                autoQuarantined = true;
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                LogInstallerConcurrencyConflict(logger, installer.Id, ex);
                if (addedApproval is not null)
                    db.Entry(addedApproval).State = EntityState.Detached;

                if (autoQuarantined)
                {
                    version.Status = prevVersionStatus;
                    version.QuarantineReason = prevQuarantineReason;
                    package.UpdatedAt = prevPackageUpdatedAt;
                    db.Entry(version).State = EntityState.Unchanged;
                    db.Entry(package).State = EntityState.Unchanged;
                }

                db.Entry(installer).State = EntityState.Unchanged;
                continue;
            }

            if (autoQuarantined)
            {
                quarantined++;
                invalidatedFeeds.Add(feed.Slug);
                invalidatedPackages.Add((feed.Slug, package.PackageIdentifier));
            }

            switch (effectiveStatus)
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
                effectiveStatus,
                outcome.HashVerified,
                autoQuarantined,
                effectiveDetail));

            if (effectiveStatus != previous &&
                effectiveStatus is LinkHealthStatus.Broken or LinkHealthStatus.HashDrift)
            {
                pendingAlerts.Add(new PendingTransitionAlert(
                    feed, package, version, installer,
                    outcome with { Status = effectiveStatus, Detail = effectiveDetail },
                    autoQuarantined));
            }
        }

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

        try
        {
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
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogAuditWriteFailed(logger, resource, ex);
        }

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
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(81_920);
        long total = 0;

        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, 81_920), timeoutCts.Token);
                if (read <= 0)
                    break;

                total += read;
                if (total > maxBytes)
                    return null;

                sha256.AppendData(buffer.AsSpan(0, read));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return Convert.ToHexStringLower(sha256.GetHashAndReset());
    }

    private static VersionGateEntry AcquireVersionGate(Guid versionId)
    {
        lock (VersionGatesLock)
        {
            if (!VersionGates.TryGetValue(versionId, out var entry))
            {
                entry = new VersionGateEntry();
                VersionGates[versionId] = entry;
            }

            entry.RefCount++;
            return entry;
        }
    }

    private static void ReleaseVersionGate(Guid versionId, VersionGateEntry entry)
    {
        lock (VersionGatesLock)
        {
            entry.RefCount--;
            if (entry.RefCount <= 0)
            {
                VersionGates.TryRemove(versionId, out _);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class VersionGateEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount { get; set; }
    }

    private static async Task<(HttpResponseMessage Response, Uri ResolvedUri)> SendWithTransientRetryAsync(
        HttpClient client,
        HttpMethod method,
        Uri uri,
        WingKittyOptions options,
        Action<HttpRequestMessage>? configureRequest,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var (response, resolvedUri) = await UpstreamHttpClientFactory.SendMethodWithSafeRedirectsAsync(
                    client, method, uri, options, configureRequest, cancellationToken);

                if (attempt == 0 && IsTransientStatus(response.StatusCode))
                {
                    response.Dispose();
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                    continue;
                }

                return (response, resolvedUri);
            }
            catch (Exception ex) when (attempt == 0 &&
                                       ex is HttpRequestException or TimeoutException &&
                                       !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
        }
    }

    private static bool IsTransientStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.TooManyRequests
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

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

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Skipping link health update for installer {InstallerId} due to concurrent modification")]
    private static partial void LogInstallerConcurrencyConflict(
        ILogger logger, Guid installerId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to record link health audit entry for {Resource}; continuing with notification dispatch")]
    private static partial void LogAuditWriteFailed(
        ILogger logger, string resource, Exception exception);
}

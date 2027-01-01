using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Quartz;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Audit;
using WingKitty.Core.Features.Notifications;
using WingKitty.Core.Features.Packages;
using WingKitty.Core.Features.Uploads;
using WingKitty.Core.Features.Upstream;
using WingKitty.Core.Notifications;
using WingKitty.Core.Options;
using WingKitty.Core.Security;
using WingKitty.Core.Storage;
using WingKitty.Protocol.Versioning;

namespace WingKitty.Core.Features.Watchers;

public sealed partial class WatcherService(
    AppDbContext db,
    IEnumerable<IReleaseProvider> providers,
    IEnvelopeEncryptor envelopeEncryptor,
    IHttpClientFactory httpClientFactory,
    IBlobStore blobStore,
    BlobRegistryService blobRegistry,
    BlobAnalysisService blobAnalysisService,
    PackagePublishService publishService,
    AuditService auditService,
    NotificationDispatchChannel notificationChannel,
    IServiceScopeFactory scopeFactory,
    IOptions<WingKittyOptions> optionsAccessor,
    TimeProvider timeProvider,
    ILogger<WatcherService> logger)
{
    private const string SecretPurpose = "watcher:pat:v1";

    public async Task<IReadOnlyList<WatcherDto>> ListForFeedAsync(
        Feed feed,
        CancellationToken cancellationToken = default) =>
        await db.UpstreamWatchers
            .AsNoTracking()
            .Include(w => w.Package)
            .Where(w => w.Package.FeedId == feed.Id)
            .OrderBy(w => w.Package.PackageIdentifier)
            .Select(w => ToDto(feed.Slug, w.Package.PackageIdentifier, w))
            .ToListAsync(cancellationToken);

    public async Task<WatcherDto?> GetAsync(
        Feed feed,
        Guid watcherId,
        CancellationToken cancellationToken = default)
    {
        var entity = await db.UpstreamWatchers
            .AsNoTracking()
            .Include(w => w.Package)
            .FirstOrDefaultAsync(w => w.Id == watcherId && w.Package.FeedId == feed.Id, cancellationToken);
        return entity is null ? null : ToDto(feed.Slug, entity.Package.PackageIdentifier, entity);
    }

    public async Task<WatcherDto> SaveAsync(
        Feed feed,
        SaveWatcherCommand command,
        Func<UpstreamWatcher?, CancellationToken, Task<bool>>? authorizeAutoPublishAsync = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (feed.FeedType == FeedType.Virtual)
            throw new InvalidOperationException("Release watchers cannot be configured on a Virtual feed.");

        if (string.IsNullOrWhiteSpace(command.PackageIdentifier))
            throw new ArgumentException("PackageIdentifier is required.");

        if (string.IsNullOrWhiteSpace(command.SourceUrl))
            throw new ArgumentException("SourceUrl is required.");

        if (command.Provider is not (UpstreamKind.GitHub or UpstreamKind.GitLab))
        {
            throw new ArgumentException(
                $"Unsupported release watcher provider '{command.Provider}'. Use GitHub or GitLab.");
        }

        // Validate source URL format via the corresponding provider.
        _ = command.Provider == UpstreamKind.GitHub
            ? GitHubReleaseProvider.BuildApiUri(command.SourceUrl)
            : GitLabReleaseProvider.BuildApiUri(command.SourceUrl);

        _ = WatcherRegexHelper.Compile(command.AssetRegex);

        var cron = command.CronExpression?.Trim() ?? string.Empty;
        if (!CronExpression.IsValidExpression(cron))
            throw new ArgumentException($"Invalid Quartz cron expression: '{command.CronExpression}'.");

        var packageId = command.PackageIdentifier.Trim();

        var isRelational = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
        await using var tx = isRelational
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (isRelational)
        {
            // Lock the owning package row so concurrent watcher create/update cannot bypass AutoPublish auth.
            await db.Database.ExecuteSqlAsync(
                $"""
                 SELECT p."Id" FROM packages p
                 WHERE p."FeedId" = {feed.Id}
                   AND p."PackageIdentifier" = {packageId}
                 FOR UPDATE OF p
                 """,
                cancellationToken);
        }

        var package = await db.Packages
                          .Include(p => p.Watcher)
                          .FirstOrDefaultAsync(
                              p => p.FeedId == feed.Id && p.PackageIdentifier == packageId,
                              cancellationToken)
                      ?? throw new KeyNotFoundException(
                          $"Package '{packageId}' was not found in feed '{feed.Slug}'.");

        var watcher = package.Watcher;
        if (authorizeAutoPublishAsync is not null &&
            !await authorizeAutoPublishAsync(watcher, cancellationToken))
        {
            throw new UnauthorizedAccessException(
                "Enabling, re-enabling, or retargeting 'autoPublish' on a watcher requires 'package.publish' permission for this package.");
        }

        var newUrl = command.SourceUrl.Trim();
        if (watcher is not null &&
            !string.IsNullOrWhiteSpace(watcher.EncryptedSecret) &&
            !command.ClearSecret &&
            string.IsNullOrWhiteSpace(command.SecretToken) &&
            (watcher.Provider != command.Provider || !HasSameOrigin(watcher.SourceUrl, newUrl)))
        {
            throw new ArgumentException(
                "Changing watcher provider or source origin requires clearing or replacing the stored access token.");
        }

        if (watcher is null)
        {
            watcher = new UpstreamWatcher
            {
                PackageId = package.Id,
                SourceUrl = newUrl,
                CronExpression = cron,
            };
            db.UpstreamWatchers.Add(watcher);
        }

        watcher.Provider = command.Provider;
        watcher.SourceUrl = newUrl;
        watcher.AssetRegex = string.IsNullOrWhiteSpace(command.AssetRegex) ? null : command.AssetRegex.Trim();
        watcher.CronExpression = cron;
        watcher.AutoPublish = command.AutoPublish;
        watcher.Enabled = command.Enabled;

        if (command.ClearSecret)
        {
            watcher.EncryptedSecret = null;
        }
        else if (!string.IsNullOrWhiteSpace(command.SecretToken))
        {
            watcher.EncryptedSecret = await envelopeEncryptor.EncryptStringAsync(
                command.SecretToken.Trim(), SecretPurpose, cancellationToken);
        }

        if (command.Enabled)
        {
            package.UpstreamKind = command.Provider;
            package.UpstreamRef = watcher.SourceUrl;
        }

        package.UpdatedAt = timeProvider.GetUtcNow();

        await db.SaveChangesAsync(cancellationToken);
        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        return ToDto(feed.Slug, package.PackageIdentifier, watcher);
    }

    public async Task DeleteAsync(
        Feed feed,
        Guid watcherId,
        CancellationToken cancellationToken = default)
    {
        var watcher = await db.UpstreamWatchers
                          .Include(w => w.Package)
                          .FirstOrDefaultAsync(w => w.Id == watcherId && w.Package.FeedId == feed.Id, cancellationToken)
                      ?? throw new KeyNotFoundException($"Watcher '{watcherId}' was not found in feed '{feed.Slug}'.");

        if (watcher.Package.UpstreamKind == watcher.Provider &&
            string.Equals(watcher.Package.UpstreamRef, watcher.SourceUrl, StringComparison.OrdinalIgnoreCase))
        {
            watcher.Package.UpstreamKind = UpstreamKind.Manual;
            watcher.Package.UpstreamRef = null;
        }

        db.UpstreamWatchers.Remove(watcher);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<TestWatcherRegexResultDto> TestRegexAsync(
        TestWatcherRegexCommand command,
        Guid? allowedFeedId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (string.IsNullOrWhiteSpace(command.SourceUrl))
            throw new ArgumentException("SourceUrl is required.");

        if (command.Provider is not (UpstreamKind.GitHub or UpstreamKind.GitLab))
            throw new ArgumentException($"Unsupported release watcher provider '{command.Provider}'.");

        var compiled = WatcherRegexHelper.Compile(command.AssetRegex);
        var secret = command.SecretToken;

        if (string.IsNullOrWhiteSpace(secret) && command.WatcherId.HasValue)
        {
            var existing = await db.UpstreamWatchers
                               .AsNoTracking()
                               .Include(w => w.Package)
                               .FirstOrDefaultAsync(w => w.Id == command.WatcherId.Value, cancellationToken)
                           ?? throw new KeyNotFoundException($"Watcher '{command.WatcherId.Value}' was not found.");

            if (allowedFeedId.HasValue && existing.Package.FeedId != allowedFeedId.Value)
                throw new UnauthorizedAccessException("Watcher does not belong to the authorized feed.");

            // Prevent stored-PAT exfiltration by only reusing secrets against the exact same provider and origin.
            if (existing.Provider != command.Provider || !HasSameOrigin(existing.SourceUrl, command.SourceUrl))
            {
                throw new UnauthorizedAccessException(
                    "Stored watcher access token can only be reused with the same provider and source origin.");
            }

            if (!string.IsNullOrWhiteSpace(existing.EncryptedSecret))
            {
                secret = await envelopeEncryptor.DecryptStringAsync(existing.EncryptedSecret, SecretPurpose,
                    cancellationToken);
            }
        }

        var provider = GetProvider(command.Provider);
        var releases = await provider.ListReleasesAsync(
            command.SourceUrl, secret, Math.Clamp(command.MaxReleases, 1, 15), cancellationToken);

        var totalMatched = 0;
        var previews = new List<WatcherReleasePreviewDto>(releases.Count);
        foreach (var release in releases)
        {
            var matchedAssets = new List<WatcherMatchedAssetDto>(release.Assets.Count);
            foreach (var asset in release.Assets)
            {
                var matched = WatcherRegexHelper.IsMatch(compiled, asset.Name);
                if (matched)
                    totalMatched++;

                matchedAssets.Add(new WatcherMatchedAssetDto(asset.Name, asset.DownloadUrl, asset.SizeBytes, matched));
            }

            previews.Add(new WatcherReleasePreviewDto(
                release.TagName,
                release.NormalizedVersion,
                release.IsPrerelease,
                release.PublishedAt,
                matchedAssets));
        }

        return new TestWatcherRegexResultDto(
            command.SourceUrl.Trim(),
            command.AssetRegex,
            previews.Count,
            totalMatched,
            previews);
    }

    public async Task<WatcherRunResultDto> RunWatcherAsync(
        Feed feed,
        Guid watcherId,
        bool force,
        Guid? actorUserId,
        bool canPublishDirectly,
        CancellationToken cancellationToken = default)
    {
        var options = optionsAccessor.Value;
        UpstreamHttpClientFactory.EnsureOutboundAllowed(options);

        var watcher = await db.UpstreamWatchers
                          .Include(w => w.Package)
                          .FirstOrDefaultAsync(w => w.Id == watcherId && w.Package.FeedId == feed.Id, cancellationToken)
                      ?? throw new KeyNotFoundException($"Watcher '{watcherId}' was not found in feed '{feed.Slug}'.");

        if (feed.FeedType == FeedType.Virtual)
            throw new InvalidOperationException("Cannot run a release watcher against a Virtual feed.");

        var now = timeProvider.GetUtcNow();
        var secret = string.IsNullOrWhiteSpace(watcher.EncryptedSecret)
            ? null
            : await envelopeEncryptor.DecryptStringAsync(watcher.EncryptedSecret, SecretPurpose, cancellationToken);

        var provider = GetProvider(watcher.Provider);
        var releases = await provider.ListReleasesAsync(watcher.SourceUrl, secret, maxReleases: 30, cancellationToken);
        watcher.LastCheckedAt = now;

        var latest = releases
            .Where(r => !r.IsPrerelease && !string.IsNullOrWhiteSpace(r.NormalizedVersion))
            .OrderByDescending(r => r.NormalizedVersion, WinGetVersionComparer.Instance)
            .FirstOrDefault();

        if (latest is null)
        {
            await db.SaveChangesAsync(cancellationToken);
            return new WatcherRunResultDto(
                watcher.Id, watcher.Package.PackageIdentifier, false, null, 0, null,
                "No non-prerelease releases were found.");
        }

        var isNew = force ||
                    string.IsNullOrWhiteSpace(watcher.LastSeenVersion) ||
                    WinGetVersionComparer.Instance.Compare(latest.NormalizedVersion, watcher.LastSeenVersion) > 0;

        if (!isNew)
        {
            await db.SaveChangesAsync(cancellationToken);
            return new WatcherRunResultDto(
                watcher.Id, watcher.Package.PackageIdentifier, false, latest.NormalizedVersion, 0, null,
                $"Already up to date (last seen '{watcher.LastSeenVersion}').");
        }

        var regex = WatcherRegexHelper.Compile(watcher.AssetRegex);
        var matchedAssets = latest.Assets
            .Where(a => WatcherRegexHelper.IsMatch(regex, a.Name))
            .ToArray();

        if (matchedAssets.Length == 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            return new WatcherRunResultDto(
                watcher.Id, watcher.Package.PackageIdentifier, true, latest.NormalizedVersion, 0, null,
                $"Release '{latest.NormalizedVersion}' has no assets matching the configured pattern.");
        }

        var existingVersion = await db.PackageVersions
            .AsNoTracking()
            .AnyAsync(
                v => v.PackageId == watcher.PackageId && v.Version == latest.NormalizedVersion,
                cancellationToken);
        if (existingVersion)
        {
            watcher.LastSeenVersion = latest.NormalizedVersion;
            await db.SaveChangesAsync(cancellationToken);
            return new WatcherRunResultDto(
                watcher.Id, watcher.Package.PackageIdentifier, false, latest.NormalizedVersion, matchedAssets.Length,
                null, $"Version '{latest.NormalizedVersion}' already exists in feed '{feed.Slug}'.");
        }

        var (installers, analyses, primaryAnalysis) = await DownloadAndAnalyzeAssetsAsync(
            feed.Id, matchedAssets, watcher.SourceUrl, watcher.Provider, secret, options, cancellationToken);

        var command = new PublishPackageVersionCommand(
            watcher.Package.PackageIdentifier,
            latest.NormalizedVersion,
            primaryAnalysis?.ProductName ?? watcher.Package.DefaultName,
            primaryAnalysis?.Publisher ?? watcher.Package.DefaultPublisher,
            "Proprietary",
            $"Automated release import from {watcher.Provider} ({latest.TagName}).",
            Description: null,
            PackageLocale: null,
            Moniker: null,
            Channel: null,
            PackageUrl: watcher.SourceUrl,
            PublisherUrl: null,
            LicenseUrl: null,
            ReleaseNotes: latest.Name,
            Tags: null,
            Installers: installers,
            PublishImmediately: watcher.AutoPublish);

        var imported = await publishService.PublishFromCommandAsync(
            feed,
            command,
            actorUserId,
            canPublishDirectly: watcher.AutoPublish && canPublishDirectly,
            precomputedAnalyses: analyses,
            cancellationToken: cancellationToken);

        watcher.LastSeenVersion = latest.NormalizedVersion;
        await db.SaveChangesAsync(cancellationToken);

        if (!actorUserId.HasValue)
        {
            await auditService.RecordAsync(
                new AuditRecordRequest(
                    ActorUserId: null,
                    ActorName: "system:watcher",
                    Action: "watcher.release_imported",
                    ResourceType: "PackageVersion",
                    ResourceId: $"{feed.Slug}/{imported.PackageIdentifier}@{imported.Version}",
                    Details: new { watcherId = watcher.Id, provider = watcher.Provider.ToString(), status = imported.Status.ToString() }),
                cancellationToken);
        }

        if (imported.Status is PackageVersionStatus.Published or PackageVersionStatus.PendingApproval)
        {
            notificationChannel.Enqueue(
                new NotificationEvent(
                    imported.Status == PackageVersionStatus.PendingApproval
                        ? NotificationEventTypes.PackagePendingApproval
                        : NotificationEventTypes.PackagePublished,
                    $"{imported.PackageIdentifier} {imported.Version} imported by watcher",
                    $"Imported from {watcher.Provider} release '{latest.TagName}' into feed '{feed.Slug}' ({imported.Status}).",
                    now,
                    new Dictionary<string, string>
                    {
                        ["Feed"] = feed.Slug,
                        ["Package"] = imported.PackageIdentifier,
                        ["Version"] = imported.Version,
                        ["Status"] = imported.Status.ToString(),
                    }),
                feed.Id);
        }

        LogWatcherImported(logger, watcher.Package.PackageIdentifier, latest.NormalizedVersion, feed.Slug);
        return new WatcherRunResultDto(
            watcher.Id, watcher.Package.PackageIdentifier, true, latest.NormalizedVersion, matchedAssets.Length,
            imported, null);
    }

    public async Task<int> PollDueWatchersAsync(CancellationToken cancellationToken = default)
    {
        var options = optionsAccessor.Value;
        if (options.Network.AirGap || !options.Upstream.Enabled)
            return 0;

        var now = timeProvider.GetUtcNow();
        var dueCandidates = await db.UpstreamWatchers
            .AsNoTracking()
            .Include(w => w.Package)
            .ThenInclude(p => p.Feed)
            .Where(w => w.Enabled)
            .ToListAsync(cancellationToken);

        var executed = 0;
        foreach (var candidate in dueCandidates)
        {
            if (!IsDue(candidate, now))
                continue;

            // Isolate each watcher in its own DI scope so a failure cannot poison AppDbContext for siblings.
            await using var scope = scopeFactory.CreateAsyncScope();
            var scopedDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var scopedWatcherService = scope.ServiceProvider.GetRequiredService<WatcherService>();
            var freshFeed = await scopedDb.Feeds.AsNoTracking()
                .FirstOrDefaultAsync(f => f.Id == candidate.Package.FeedId, cancellationToken);
            if (freshFeed is null)
                continue;

            try
            {
                await scopedWatcherService.RunWatcherAsync(
                    freshFeed,
                    candidate.Id,
                    force: false,
                    actorUserId: null,
                    canPublishDirectly: candidate.AutoPublish && !freshFeed.RequireFourEyesApproval,
                    cancellationToken: cancellationToken);
                executed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogWatcherPollFailed(logger, ex, candidate.Id, candidate.Package.PackageIdentifier);
            }
        }

        return executed;
    }

    internal static bool IsDue(UpstreamWatcher watcher, DateTimeOffset now)
    {
        if (!watcher.Enabled || !CronExpression.IsValidExpression(watcher.CronExpression))
            return false;

        if (!watcher.LastCheckedAt.HasValue)
            return true;

        var cron = new CronExpression(watcher.CronExpression) { TimeZone = TimeZoneInfo.Utc };
        var next = cron.GetNextValidTimeAfter(watcher.LastCheckedAt.Value);
        return next.HasValue && next.Value <= now;
    }

    private async Task<(List<PublishInstallerInput> Installers, Dictionary<string, BlobAnalysisResponse> Analyses,
            BlobAnalysisResponse? PrimaryAnalysis)>
        DownloadAndAnalyzeAssetsAsync(
            Guid feedId,
            ReleaseAssetInfo[] assets,
            string watcherSourceUrl,
            UpstreamKind provider,
            string? secret,
            WingKittyOptions options,
            CancellationToken cancellationToken)
    {
        var sourceOrigin = Uri.TryCreate(watcherSourceUrl, UriKind.Absolute, out var parsedSrc) ? parsedSrc : null;
        var installers = new List<PublishInstallerInput>(assets.Length);
        var analyses = new Dictionary<string, BlobAnalysisResponse>(StringComparer.Ordinal);
        BlobAnalysisResponse? primaryAnalysis = null;
        using var client = httpClientFactory.CreateClient(UpstreamHttpClientFactory.HttpClientName);

        foreach (var asset in assets)
        {
            var uri = await UpstreamHttpClientFactory.ValidateOutboundUriAsync(
                asset.DownloadUrl, options, cancellationToken);
            var safeFileName = BlobStorageKey.SanitizeFileName(asset.Name);
            var tempDir = UpstreamHttpClientFactory.CreatePrivateTempDirectory("wk-watcher");
            var tempFile = Path.Combine(tempDir, safeFileName);

            // Never send stored PATs to third-party external asset hosts.
            var attachAuth = !string.IsNullOrWhiteSpace(secret) &&
                             sourceOrigin is not null &&
                             ShouldAttachSecretToAsset(sourceOrigin, uri, provider);

            try
            {
                using var response = await UpstreamHttpClientFactory.SendWithSafeRedirectsAsync(
                    client,
                    uri,
                    options,
                    req =>
                    {
                        if (!attachAuth)
                            return;

                        if (provider == UpstreamKind.GitHub)
                            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {secret!.Trim()}");
                        else if (provider == UpstreamKind.GitLab)
                            req.Headers.TryAddWithoutValidation("PRIVATE-TOKEN", secret!.Trim());
                    },
                    cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException(
                        $"Failed to download release asset '{safeFileName}' (HTTP {(int)response.StatusCode}).");
                }

                var downloaded = await UpstreamHttpClientFactory.DownloadToFileBoundedAsync(
                    response, tempFile, options.Upstream.MaxRehostFileBytes, cancellationToken);

                var contentType = downloaded.ContentType ?? asset.ContentType ?? "application/octet-stream";
                await using var stream = new FileStream(
                    tempFile, FileMode.Open, FileAccess.Read, FileShare.Read, 81_920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var stored = await blobStore.PutAsync(stream, safeFileName, contentType, cancellationToken);
                await blobRegistry.RegisterOrDeduplicateAsync(
                    stored, safeFileName, contentType, incrementRefCount: false, cancellationToken);
                await blobRegistry.AssociateWithFeedAsync(feedId, stored.Sha256, cancellationToken);

                var analysis = await blobAnalysisService.AnalyzeBlobAsync(
                    stored.Sha256, persistIconBlob: true, requiredFeedId: feedId, cancellationToken: cancellationToken);
                analyses[stored.Sha256] = analysis;
                primaryAnalysis ??= analysis;

                installers.Add(new PublishInstallerInput(
                    Architecture: analysis.DetectedArchitecture ?? "x64",
                    InstallerType: analysis.DetectedInstallerType,
                    BlobSha256: stored.Sha256,
                    ExternalUrl: null,
                    InstallerSha256: stored.Sha256,
                    Scope: null,
                    InstallerLocale: null,
                    NestedInstallerType: analysis.NestedInstallerType,
                    NestedInstallerFiles: null,
                    ProductCode: analysis.ProductCode,
                    UpgradeCode: analysis.UpgradeCode,
                    PackageFamilyName: analysis.PackageFamilyName,
                    Switches: string.IsNullOrWhiteSpace(analysis.SuggestedSilentSwitch)
                        ? null
                        : new WingKitty.Protocol.Models.InstallerSwitches { Silent = analysis.SuggestedSilentSwitch },
                    ArpEntries: null,
                    ExpectedReturnCodes: null,
                    Dependencies: null,
                    Commands: null,
                    UpgradeBehavior: null,
                    ElevationRequirement: null));
            }
            finally
            {
                UpstreamHttpClientFactory.TryDeleteDirectory(tempDir);
            }
        }

        return (installers, analyses, primaryAnalysis);
    }

    internal static bool HasSameOrigin(string urlA, string urlB) =>
        Uri.TryCreate(urlA.Trim(), UriKind.Absolute, out var a) &&
        Uri.TryCreate(urlB.Trim(), UriKind.Absolute, out var b) &&
        UpstreamHttpClientFactory.IsSameOrigin(a, b);

    private static bool ShouldAttachSecretToAsset(Uri sourceOrigin, Uri assetUri, UpstreamKind provider)
    {
        if (UpstreamHttpClientFactory.IsSameOrigin(sourceOrigin, assetUri))
            return true;

        if (provider == UpstreamKind.GitHub &&
            sourceOrigin.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            assetUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            sourceOrigin.IsDefaultPort &&
            assetUri.IsDefaultPort &&
            (sourceOrigin.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
             sourceOrigin.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)) &&
            (assetUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
             assetUri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private IReleaseProvider GetProvider(UpstreamKind kind) =>
        providers.FirstOrDefault(p => p.Provider == kind)
        ?? throw new ArgumentException($"No release provider registered for '{kind}'.");

    private static WatcherDto ToDto(string feedSlug, string packageIdentifier, UpstreamWatcher w) =>
        new(
            w.Id,
            w.PackageId,
            feedSlug,
            packageIdentifier,
            w.Provider,
            w.SourceUrl,
            w.AssetRegex,
            HasSecret: !string.IsNullOrWhiteSpace(w.EncryptedSecret),
            w.CronExpression,
            w.AutoPublish,
            w.LastSeenVersion,
            w.LastCheckedAt,
            w.Enabled);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Watcher imported {PackageIdentifier}@{Version} into feed '{FeedSlug}'")]
    private static partial void LogWatcherImported(ILogger logger, string packageIdentifier, string version, string feedSlug);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Release watcher {WatcherId} ({PackageIdentifier}) failed during scheduled poll")]
    private static partial void LogWatcherPollFailed(ILogger logger, Exception exception, Guid watcherId, string packageIdentifier);
}

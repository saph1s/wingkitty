using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Net.Http.Headers;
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
    private const int MaxMatchedAssetsPerRelease = 32;
    private const int MaxVersionLength = 128;
    private const long WatcherLockNamespaceTag = 0x574B_5741_5443_4831;
    private static readonly TimeSpan TotalRegexTestBudget = TimeSpan.FromSeconds(2);
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> WatcherLocks = new();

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
            (watcher.Provider != command.Provider || !HasSameRepository(command.Provider, watcher.SourceUrl, newUrl)))
        {
            throw new ArgumentException(
                "Changing watcher provider or source repository requires clearing or replacing the stored access token.");
        }

        string? validatedSecret = null;
        if (!command.ClearSecret && !string.IsNullOrWhiteSpace(command.SecretToken))
            validatedSecret = ReleaseProviderHelpers.ValidateHeaderToken(command.SecretToken, "watcher access token");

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
        else if (validatedSecret is not null)
        {
            watcher.EncryptedSecret = await envelopeEncryptor.EncryptStringAsync(
                validatedSecret, SecretPurpose, cancellationToken);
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
        var secret = string.IsNullOrWhiteSpace(command.SecretToken)
            ? null
            : ReleaseProviderHelpers.ValidateHeaderToken(command.SecretToken, "watcher access token");

        if (string.IsNullOrWhiteSpace(secret) && command.WatcherId.HasValue)
        {
            var existing = await db.UpstreamWatchers
                               .AsNoTracking()
                               .Include(w => w.Package)
                               .FirstOrDefaultAsync(w => w.Id == command.WatcherId.Value, cancellationToken)
                           ?? throw new KeyNotFoundException($"Watcher '{command.WatcherId.Value}' was not found.");

            if (allowedFeedId.HasValue && existing.Package.FeedId != allowedFeedId.Value)
                throw new UnauthorizedAccessException("Watcher does not belong to the authorized feed.");

            // Prevent stored-PAT exfiltration by only reusing secrets against the exact same provider and repository.
            if (existing.Provider != command.Provider ||
                !HasSameRepository(command.Provider, existing.SourceUrl, command.SourceUrl))
            {
                throw new UnauthorizedAccessException(
                    "Stored watcher access token can only be reused with the same provider and source repository.");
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

        var stopwatch = Stopwatch.StartNew();
        var totalMatched = 0;
        var previews = new List<WatcherReleasePreviewDto>(releases.Count);
        foreach (var release in releases)
        {
            var matchedAssets = new List<WatcherMatchedAssetDto>(release.Assets.Count);
            foreach (var asset in release.Assets)
            {
                if (stopwatch.Elapsed > TotalRegexTestBudget)
                {
                    throw new ArgumentException(
                        $"Asset regex evaluation exceeded the total {TotalRegexTestBudget.TotalSeconds:F0}-second time budget.");
                }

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
        bool requireEnabled = false,
        CancellationToken cancellationToken = default)
    {
        var options = optionsAccessor.Value;
        UpstreamHttpClientFactory.EnsureOutboundAllowed(options);

        if (feed.FeedType == FeedType.Virtual)
            throw new InvalidOperationException("Cannot run a release watcher against a Virtual feed.");

        var lockHandle = await TryAcquireWatcherLockAsync(watcherId, cancellationToken);
        if (lockHandle is null)
            throw new InvalidOperationException($"A run for release watcher '{watcherId}' is already in progress.");

        try
        {
            return await RunWatcherLockedAsync(
                feed, watcherId, force, actorUserId, canPublishDirectly, options, requireEnabled, cancellationToken);
        }
        finally
        {
            await lockHandle.DisposeAsync();
        }
    }

    private async Task<WatcherRunResultDto> RunWatcherLockedAsync(
        Feed feed,
        Guid watcherId,
        bool force,
        Guid? actorUserId,
        bool canPublishDirectly,
        WingKittyOptions options,
        bool requireEnabled,
        CancellationToken cancellationToken)
    {
        var watcher = await db.UpstreamWatchers
                          .AsNoTracking()
                          .Include(w => w.Package)
                          .FirstOrDefaultAsync(w => w.Id == watcherId && w.Package.FeedId == feed.Id, cancellationToken)
                      ?? throw new KeyNotFoundException($"Watcher '{watcherId}' was not found in feed '{feed.Slug}'.");

        if (requireEnabled && !watcher.Enabled)
        {
            return new WatcherRunResultDto(
                watcher.Id, watcher.Package.PackageIdentifier, false, null, 0, null,
                "Release watcher is disabled.");
        }

        var snapshotProvider = watcher.Provider;
        var snapshotSourceUrl = watcher.SourceUrl;
        var packageId = watcher.PackageId;
        var packageIdentifier = watcher.Package.PackageIdentifier;
        var defaultName = watcher.Package.DefaultName;
        var defaultPublisher = watcher.Package.DefaultPublisher;
        var autoPublish = watcher.AutoPublish;
        var assetRegex = watcher.AssetRegex;
        var lastSeenVersion = watcher.LastSeenVersion;

        var now = timeProvider.GetUtcNow();
        var secret = string.IsNullOrWhiteSpace(watcher.EncryptedSecret)
            ? null
            : await envelopeEncryptor.DecryptStringAsync(watcher.EncryptedSecret, SecretPurpose, cancellationToken);

        var provider = GetProvider(snapshotProvider);
        var releases = await provider.ListReleasesAsync(snapshotSourceUrl, secret, maxReleases: 30, cancellationToken);

        var latest = releases
            .Where(r => !r.IsPrerelease && !string.IsNullOrWhiteSpace(r.NormalizedVersion))
            .OrderByDescending(r => r.NormalizedVersion, WinGetVersionComparer.Instance)
            .FirstOrDefault();

        if (latest is null)
        {
            await PersistWatcherCheckStateAsync(
                watcherId, snapshotProvider, snapshotSourceUrl, now, candidateVersion: null, cancellationToken);
            return new WatcherRunResultDto(
                watcherId, packageIdentifier, false, null, 0, null,
                "No non-prerelease releases were found.");
        }

        if (latest.NormalizedVersion.Length > MaxVersionLength)
        {
            await PersistWatcherCheckStateAsync(
                watcherId, snapshotProvider, snapshotSourceUrl, now, candidateVersion: null, cancellationToken);
            throw new InvalidOperationException(
                $"Detected release version exceeds the maximum allowed length of {MaxVersionLength} characters.");
        }

        var isNew = force ||
                    string.IsNullOrWhiteSpace(lastSeenVersion) ||
                    WinGetVersionComparer.Instance.Compare(latest.NormalizedVersion, lastSeenVersion) > 0;

        if (!isNew)
        {
            await PersistWatcherCheckStateAsync(
                watcherId, snapshotProvider, snapshotSourceUrl, now, candidateVersion: null, cancellationToken);
            return new WatcherRunResultDto(
                watcherId, packageIdentifier, false, latest.NormalizedVersion, 0, null,
                $"Already up to date (last seen '{lastSeenVersion}').");
        }

        var regex = WatcherRegexHelper.Compile(assetRegex);
        var matchedAssets = latest.Assets
            .Where(a => WatcherRegexHelper.IsMatch(regex, a.Name))
            .ToArray();

        if (matchedAssets.Length == 0)
        {
            await PersistWatcherCheckStateAsync(
                watcherId, snapshotProvider, snapshotSourceUrl, now, candidateVersion: null, cancellationToken);
            return new WatcherRunResultDto(
                watcherId, packageIdentifier, true, latest.NormalizedVersion, 0, null,
                $"Release '{latest.NormalizedVersion}' has no assets matching the configured pattern.");
        }

        if (matchedAssets.Length > MaxMatchedAssetsPerRelease)
        {
            await PersistWatcherCheckStateAsync(
                watcherId, snapshotProvider, snapshotSourceUrl, now, candidateVersion: null, cancellationToken);
            throw new InvalidOperationException(
                $"Release '{latest.NormalizedVersion}' matched {matchedAssets.Length} assets, exceeding the maximum allowed limit of {MaxMatchedAssetsPerRelease}.");
        }

        var existingVersion = await db.PackageVersions
            .AsNoTracking()
            .AnyAsync(
                v => v.PackageId == packageId && v.Version == latest.NormalizedVersion,
                cancellationToken);
        if (existingVersion)
        {
            await PersistWatcherCheckStateAsync(
                watcherId, snapshotProvider, snapshotSourceUrl, now, latest.NormalizedVersion, cancellationToken);
            return new WatcherRunResultDto(
                watcherId, packageIdentifier, false, latest.NormalizedVersion, matchedAssets.Length,
                null, $"Version '{latest.NormalizedVersion}' already exists in feed '{feed.Slug}'.");
        }

        var (installers, analyses, primaryAnalysis) = await DownloadAndAnalyzeAssetsAsync(
            feed.Id, matchedAssets, snapshotSourceUrl, snapshotProvider, secret, options, cancellationToken);

        var command = new PublishPackageVersionCommand(
            packageIdentifier,
            latest.NormalizedVersion,
            primaryAnalysis?.ProductName ?? defaultName,
            primaryAnalysis?.Publisher ?? defaultPublisher,
            "Proprietary",
            $"Automated release import from {snapshotProvider} ({latest.TagName}).",
            Description: null,
            PackageLocale: null,
            Moniker: null,
            Channel: null,
            PackageUrl: snapshotSourceUrl,
            PublisherUrl: null,
            LicenseUrl: null,
            ReleaseNotes: latest.Name,
            Tags: null,
            Installers: installers,
            PublishImmediately: autoPublish);

        var imported = await publishService.PublishFromCommandAsync(
            feed,
            command,
            actorUserId,
            canPublishDirectly: autoPublish && canPublishDirectly,
            precomputedAnalyses: analyses,
            cancellationToken: cancellationToken);

        await PersistWatcherCheckStateAsync(
            watcherId, snapshotProvider, snapshotSourceUrl, now, latest.NormalizedVersion, cancellationToken);

        await auditService.RecordAsync(
            new AuditRecordRequest(
                ActorUserId: actorUserId,
                ActorName: actorUserId.HasValue ? actorUserId.Value.ToString("D") : "system:watcher",
                Action: "watcher.release_imported",
                ResourceType: "PackageVersion",
                ResourceId: $"{feed.Slug}/{imported.PackageIdentifier}@{imported.Version}",
                Details: new
                {
                    watcherId,
                    provider = snapshotProvider.ToString(),
                    status = imported.Status.ToString(),
                    force,
                    actorUserId,
                }),
            cancellationToken);

        if (imported.Status is PackageVersionStatus.Published or PackageVersionStatus.PendingApproval)
        {
            notificationChannel.Enqueue(
                new NotificationEvent(
                    imported.Status == PackageVersionStatus.PendingApproval
                        ? NotificationEventTypes.PackagePendingApproval
                        : NotificationEventTypes.PackagePublished,
                    $"{imported.PackageIdentifier} {imported.Version} imported by watcher",
                    $"Imported from {snapshotProvider} release '{latest.TagName}' into feed '{feed.Slug}' ({imported.Status}).",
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

        LogWatcherImported(logger, packageIdentifier, latest.NormalizedVersion, feed.Slug);
        return new WatcherRunResultDto(
            watcherId, packageIdentifier, true, latest.NormalizedVersion, matchedAssets.Length,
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
                    requireEnabled: true,
                    cancellationToken: cancellationToken);
                executed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogWatcherPollFailed(logger, ex, candidate.Id, candidate.Package.PackageIdentifier);
                try
                {
                    await scopedWatcherService.PersistWatcherCheckStateAsync(
                        candidate.Id,
                        candidate.Provider,
                        candidate.SourceUrl,
                        timeProvider.GetUtcNow(),
                        candidateVersion: null,
                        cancellationToken);
                }
                catch (Exception persistEx) when (persistEx is not OperationCanceledException)
                {
                    LogWatcherPollFailed(logger, persistEx, candidate.Id, candidate.Package.PackageIdentifier);
                }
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

        var validatedSecret = string.IsNullOrWhiteSpace(secret)
            ? null
            : ReleaseProviderHelpers.ValidateHeaderToken(secret, "watcher access token");

        foreach (var asset in assets)
        {
            var apiUrl = provider == UpstreamKind.GitHub ? GitHubReleaseProvider.GetApiUrl(asset) : null;
            var useApiUrl = !string.IsNullOrEmpty(validatedSecret) &&
                            provider == UpstreamKind.GitHub &&
                            !string.IsNullOrWhiteSpace(apiUrl) &&
                            sourceOrigin is not null &&
                            Uri.TryCreate(apiUrl, UriKind.Absolute, out var apiCandidateUri) &&
                            ShouldAttachSecretToAsset(sourceOrigin, apiCandidateUri, provider);

            var targetUrl = useApiUrl ? apiUrl! : asset.DownloadUrl;
            var uri = await UpstreamHttpClientFactory.ValidateOutboundUriAsync(
                targetUrl, options, cancellationToken);
            var safeFileName = BlobStorageKey.SanitizeFileName(asset.Name);
            var tempDir = UpstreamHttpClientFactory.CreatePrivateTempDirectory("wk-watcher");
            var tempFile = Path.Combine(tempDir, safeFileName);

            // Never send stored PATs to third-party external asset hosts or over plain HTTP.
            var attachAuth = !string.IsNullOrEmpty(validatedSecret) &&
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
                        if (useApiUrl)
                            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));

                        if (!attachAuth ||
                            req.RequestUri is not { Scheme: var s } ||
                            !s.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                        {
                            return;
                        }

                        if (provider == UpstreamKind.GitHub)
                            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", validatedSecret);
                        else if (provider == UpstreamKind.GitLab)
                            req.Headers.TryAddWithoutValidation("PRIVATE-TOKEN", validatedSecret);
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

    internal static bool HasSameRepository(UpstreamKind provider, string urlA, string urlB)
    {
        if (!HasSameOrigin(urlA, urlB))
            return false;

        try
        {
            if (provider == UpstreamKind.GitHub)
            {
                var a = GitHubReleaseProvider.ParseRepositoryCoordinates(urlA);
                var b = GitHubReleaseProvider.ParseRepositoryCoordinates(urlB);
                return string.Equals(a.Owner, b.Owner, StringComparison.OrdinalIgnoreCase) &&
                       string.Equals(a.Repo, b.Repo, StringComparison.OrdinalIgnoreCase);
            }

            if (provider == UpstreamKind.GitLab)
            {
                var a = GitLabReleaseProvider.ParseProjectCoordinates(urlA);
                var b = GitLabReleaseProvider.ParseProjectCoordinates(urlB);
                return string.Equals(a.BaseApiUri, b.BaseApiUri, StringComparison.OrdinalIgnoreCase) &&
                       string.Equals(a.EncodedProject, b.EncodedProject, StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    internal static bool ShouldAttachSecretToAsset(Uri sourceOrigin, Uri assetUri, UpstreamKind provider)
    {
        if (!sourceOrigin.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !assetUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (provider == UpstreamKind.GitLab)
            return IsGitLabProjectAssetUri(sourceOrigin, assetUri);

        if (UpstreamHttpClientFactory.IsSameOrigin(sourceOrigin, assetUri))
            return true;

        if (provider == UpstreamKind.GitHub &&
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

    private static bool IsGitLabProjectAssetUri(Uri sourceOrigin, Uri assetUri)
    {
        if (!UpstreamHttpClientFactory.IsSameOrigin(sourceOrigin, assetUri))
            return false;

        try
        {
            var (baseApiUri, encodedProject) = GitLabReleaseProvider.ParseProjectCoordinates(sourceOrigin.AbsoluteUri);
            var decodedProject = Uri.UnescapeDataString(encodedProject);
            var baseUri = new Uri(baseApiUri);
            var apiBasePath = baseUri.AbsolutePath.TrimEnd('/');
            const string apiSuffix = "/api/v4";
            var subpath = apiBasePath.EndsWith(apiSuffix, StringComparison.OrdinalIgnoreCase)
                ? apiBasePath[..^apiSuffix.Length]
                : string.Empty;

            var rawPath = assetUri.AbsolutePath;
            var decodedPath = Uri.UnescapeDataString(rawPath);
            if (decodedPath.Contains('\\') ||
                ReleaseProviderHelpers.HasControlChars(decodedPath) ||
                decodedPath.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(s => s is "." or ".."))
            {
                return false;
            }

            string[] encodedApiPrefixes =
            [
                $"{apiBasePath}/projects/{encodedProject}/releases/",
                $"{apiBasePath}/projects/{encodedProject}/packages/",
                $"{apiBasePath}/projects/{encodedProject}/uploads/",
            ];
            if (encodedApiPrefixes.Any(p => rawPath.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                return true;

            string[] decodedPrefixes =
            [
                $"{apiBasePath}/projects/{decodedProject}/releases/",
                $"{apiBasePath}/projects/{decodedProject}/packages/",
                $"{apiBasePath}/projects/{decodedProject}/uploads/",
                $"{subpath}/{decodedProject}/-/releases/",
                $"{subpath}/{decodedProject}/-/package_files/",
                $"{subpath}/{decodedProject}/uploads/",
            ];
            return decodedPrefixes.Any(p => decodedPath.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    internal static long ComputeAdvisoryLockKey(long namespaceTag, Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        var hi = BinaryPrimitives.ReadInt64LittleEndian(bytes[..8]);
        var lo = BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]);
        return namespaceTag ^ hi ^ lo;
    }

    private async Task PersistWatcherCheckStateAsync(
        Guid watcherId,
        UpstreamKind snapshotProvider,
        string snapshotSourceUrl,
        DateTimeOffset checkedAt,
        string? candidateVersion,
        CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var fresh = await db.UpstreamWatchers.FirstOrDefaultAsync(w => w.Id == watcherId, cancellationToken);
        if (fresh is null ||
            fresh.Provider != snapshotProvider ||
            !string.Equals(fresh.SourceUrl, snapshotSourceUrl, StringComparison.Ordinal))
        {
            return;
        }

        fresh.LastCheckedAt = checkedAt;
        if (!string.IsNullOrWhiteSpace(candidateVersion) &&
            ShouldAdvanceLastSeenVersion(fresh.LastSeenVersion, candidateVersion))
        {
            fresh.LastSeenVersion = candidateVersion;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private static bool ShouldAdvanceLastSeenVersion(string? current, string candidate) =>
        candidate.Length <= MaxVersionLength &&
        (string.IsNullOrWhiteSpace(current) ||
         WinGetVersionComparer.Instance.Compare(candidate, current) > 0);

    private async Task<IAsyncDisposable?> TryAcquireWatcherLockAsync(
        Guid watcherId,
        CancellationToken cancellationToken)
    {
        if (!db.Database.IsRelational())
        {
            var semaphore = WatcherLocks.GetOrAdd(watcherId, _ => new SemaphoreSlim(1, 1));
            return await semaphore.WaitAsync(0, cancellationToken)
                ? new SemaphoreLockHandle(semaphore)
                : null;
        }

        var lockKey = ComputeAdvisoryLockKey(WatcherLockNamespaceTag, watcherId);
        var conn = db.Database.GetDbConnection();
        var openedHere = conn.State != ConnectionState.Open;
        if (openedHere)
            await conn.OpenAsync(cancellationToken);

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT pg_try_advisory_lock({lockKey});";
            var result = await cmd.ExecuteScalarAsync(cancellationToken);
            if (result is true)
                return new PgAdvisoryLockHandle(conn, lockKey, openedHere);

            if (openedHere)
                await conn.CloseAsync();
            return null;
        }
        catch
        {
            if (openedHere)
                await conn.CloseAsync();
            throw;
        }
    }

    internal sealed class SemaphoreLockHandle(SemaphoreSlim semaphore) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            semaphore.Release();
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class PgAdvisoryLockHandle(
        System.Data.Common.DbConnection connection,
        long lockKey,
        bool closeOnDispose) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                if (connection.State == ConnectionState.Open)
                {
                    await using var cmd = connection.CreateCommand();
                    cmd.CommandText = $"SELECT pg_advisory_unlock({lockKey});";
                    await cmd.ExecuteScalarAsync(CancellationToken.None);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Data.Common.DbException)
            {
                // Connection teardown releases session advisory locks automatically.
            }
            finally
            {
                if (closeOnDispose && connection.State == ConnectionState.Open)
                    await connection.CloseAsync();
            }
        }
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

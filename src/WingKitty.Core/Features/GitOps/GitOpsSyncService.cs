using System.Collections.Concurrent;
using System.Data;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Audit;
using WingKitty.Core.Features.Notifications;
using WingKitty.Core.Features.Packages;
using WingKitty.Core.Features.Upstream;
using WingKitty.Core.Features.Watchers;
using WingKitty.Core.Notifications;
using WingKitty.Core.Options;
using WingKitty.Core.Security;
using WingKitty.Protocol.Yaml;

namespace WingKitty.Core.Features.GitOps;

public sealed partial class GitOpsSyncService(
    AppDbContext db,
    IHttpClientFactory httpClientFactory,
    IEnvelopeEncryptor envelopeEncryptor,
    PackagePublishService publishService,
    AuditService auditService,
    NotificationDispatchChannel notificationChannel,
    IOptions<WingKittyOptions> optionsAccessor,
    TimeProvider timeProvider,
    ILogger<GitOpsSyncService> logger)
{
    private const string WebhookSecretPurpose = "gitops:webhook:v1";
    private const string AccessTokenPurpose = "gitops:pat:v1";
    private const int MaxManifestGroupsPerSync = 200;
    private const int MaxYamlFilesPerGroup = 20;
    private const int MaxGitLabTreePages = 20;
    private const int MaxCommitShaLength = 128;
    private const long GitOpsLockNamespaceTag = 0x574B_4749_544F_5053;

    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> RepoLocks = new();

    public Task<bool> RepositoryExistsAsync(Guid repositoryId, CancellationToken cancellationToken = default) =>
        db.GitOpsRepositories.AsNoTracking().AnyAsync(r => r.Id == repositoryId, cancellationToken);

    public async Task<IReadOnlyList<GitOpsRepositoryDto>> ListForFeedAsync(
        Feed feed,
        CancellationToken cancellationToken = default) =>
        await db.GitOpsRepositories
            .AsNoTracking()
            .Where(r => r.FeedId == feed.Id)
            .OrderBy(r => r.Name)
            .Select(r => ToDto(feed.Slug, r))
            .ToListAsync(cancellationToken);

    public async Task<GitOpsRepositoryDto> CreateAsync(
        Feed feed,
        SaveGitOpsRepositoryCommand command,
        CancellationToken cancellationToken = default)
    {
        EnsureNotVirtual(feed);
        if (string.IsNullOrWhiteSpace(command.Name))
            throw new ArgumentException("Repository name is required.");
        if (string.IsNullOrWhiteSpace(command.WebhookSecret))
            throw new ArgumentException("WebhookSecret is required when creating a GitOps repository.");

        var normalizedPath = NormalizeManifestsPath(command.ManifestsPath);
        ValidateProviderAndUrl(command.Provider, command.RepositoryUrl, command.Branch);
        var webhookSecret = ReleaseProviderHelpers.ValidateHeaderToken(command.WebhookSecret, "webhook secret");
        var accessToken = string.IsNullOrWhiteSpace(command.AccessToken)
            ? null
            : ReleaseProviderHelpers.ValidateHeaderToken(command.AccessToken, "access token");

        var entity = new GitOpsRepository
        {
            FeedId = feed.Id,
            Name = command.Name.Trim(),
            Provider = command.Provider,
            RepositoryUrl = command.RepositoryUrl.Trim(),
            Branch = command.Branch.Trim(),
            ManifestsPath = normalizedPath,
            EncryptedWebhookSecret = await envelopeEncryptor.EncryptStringAsync(
                webhookSecret, WebhookSecretPurpose, cancellationToken),
            EncryptedAccessToken = accessToken is null
                ? null
                : await envelopeEncryptor.EncryptStringAsync(
                    accessToken, AccessTokenPurpose, cancellationToken),
            AutoPublish = command.AutoPublish,
            Enabled = command.Enabled,
            CreatedAt = timeProvider.GetUtcNow(),
        };

        db.GitOpsRepositories.Add(entity);
        await db.SaveChangesAsync(cancellationToken);
        return ToDto(feed.Slug, entity);
    }

    public async Task<GitOpsRepositoryDto> UpdateAsync(
        Feed feed,
        Guid repositoryId,
        SaveGitOpsRepositoryCommand command,
        Func<GitOpsRepository, CancellationToken, Task<bool>>? authorizeAutoPublishAsync = null,
        CancellationToken cancellationToken = default)
    {
        EnsureNotVirtual(feed);
        if (string.IsNullOrWhiteSpace(command.Name))
            throw new ArgumentException("Repository name is required.");

        var isRelational = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
        await using var tx = isRelational
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (isRelational)
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                 SELECT "Id" FROM gitops_repositories
                 WHERE "Id" = {repositoryId} AND "FeedId" = {feed.Id}
                 FOR UPDATE
                 """,
                cancellationToken);
        }

        var entity = await db.GitOpsRepositories
                         .FirstOrDefaultAsync(r => r.Id == repositoryId && r.FeedId == feed.Id, cancellationToken)
                     ?? throw new KeyNotFoundException(
                         $"GitOps repository '{repositoryId}' was not found in feed '{feed.Slug}'.");

        if (authorizeAutoPublishAsync is not null &&
            !await authorizeAutoPublishAsync(entity, cancellationToken))
        {
            throw new UnauthorizedAccessException(
                "Enabling, re-enabling, retargeting, or rotating credentials on an 'autoPublish' GitOps repository requires full-feed 'package.publish' permission.");
        }

        var normalizedPath = NormalizeManifestsPath(command.ManifestsPath);
        ValidateProviderAndUrl(command.Provider, command.RepositoryUrl, command.Branch);

        var newUrl = command.RepositoryUrl.Trim();
        var newBranch = command.Branch.Trim();
        var validatedWebhookSecret = string.IsNullOrWhiteSpace(command.WebhookSecret)
            ? null
            : ReleaseProviderHelpers.ValidateHeaderToken(command.WebhookSecret, "webhook secret");
        var validatedAccessToken = !command.ClearAccessToken && !string.IsNullOrWhiteSpace(command.AccessToken)
            ? ReleaseProviderHelpers.ValidateHeaderToken(command.AccessToken, "access token")
            : null;

        if (!string.IsNullOrWhiteSpace(entity.EncryptedAccessToken) &&
            !command.ClearAccessToken &&
            validatedAccessToken is null &&
            (entity.Provider != command.Provider ||
             !WatcherService.HasSameRepository(command.Provider, entity.RepositoryUrl, newUrl)))
        {
            throw new ArgumentException(
                "Changing GitOps provider or repository requires clearing or replacing the stored access token.");
        }

        if (entity.Provider != command.Provider ||
            !string.Equals(entity.RepositoryUrl, newUrl, StringComparison.Ordinal) ||
            !string.Equals(entity.Branch, newBranch, StringComparison.Ordinal) ||
            !string.Equals(entity.ManifestsPath, normalizedPath, StringComparison.Ordinal))
        {
            entity.LastCommitSha = null;
        }

        entity.Name = command.Name.Trim();
        entity.Provider = command.Provider;
        entity.RepositoryUrl = newUrl;
        entity.Branch = newBranch;
        entity.ManifestsPath = normalizedPath;
        entity.AutoPublish = command.AutoPublish;
        entity.Enabled = command.Enabled;

        if (validatedWebhookSecret is not null)
        {
            entity.EncryptedWebhookSecret = await envelopeEncryptor.EncryptStringAsync(
                validatedWebhookSecret, WebhookSecretPurpose, cancellationToken);
        }

        if (command.ClearAccessToken)
        {
            entity.EncryptedAccessToken = null;
        }
        else if (validatedAccessToken is not null)
        {
            entity.EncryptedAccessToken = await envelopeEncryptor.EncryptStringAsync(
                validatedAccessToken, AccessTokenPurpose, cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        return ToDto(feed.Slug, entity);
    }

    public async Task DeleteAsync(
        Feed feed,
        Guid repositoryId,
        CancellationToken cancellationToken = default)
    {
        var entity = await db.GitOpsRepositories
                         .FirstOrDefaultAsync(r => r.Id == repositoryId && r.FeedId == feed.Id, cancellationToken)
                     ?? throw new KeyNotFoundException(
                         $"GitOps repository '{repositoryId}' was not found in feed '{feed.Slug}'.");

        db.GitOpsRepositories.Remove(entity);
        await db.SaveChangesAsync(cancellationToken);
        RepoLocks.TryRemove(repositoryId, out _);
    }

    public async Task<(GitOpsWebhookWorkItem? WorkItem, GitOpsSyncResultDto ImmediateResult)> PrepareWebhookAsync(
        Guid repositoryId,
        ReadOnlyMemory<byte> rawBodyBytes,
        string? hubSignature256,
        string? gitlabToken,
        string? githubEvent,
        string? gitlabEvent,
        CancellationToken cancellationToken = default)
    {
        var repo = await db.GitOpsRepositories
            .Include(r => r.Feed)
            .FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken);
        if (repo is null)
            throw new UnauthorizedAccessException("Invalid GitOps webhook signature or token.");

        var webhookSecret = await envelopeEncryptor.DecryptStringAsync(
            repo.EncryptedWebhookSecret, WebhookSecretPurpose, cancellationToken);

        if (!GitOpsWebhookVerifier.VerifySignature(
                repo.Provider, webhookSecret, rawBodyBytes.Span, hubSignature256, gitlabToken))
        {
            throw new UnauthorizedAccessException("Invalid GitOps webhook signature or token.");
        }

        if (!repo.Enabled)
            return (null, new GitOpsSyncResultDto(repo.Id, true, null, 0, 0, 0, ["GitOps repository is disabled."]));

        if (!GitOpsWebhookVerifier.IsPushEvent(repo.Provider, githubEvent, gitlabEvent))
            return (null, new GitOpsSyncResultDto(repo.Id, true, null, 0, 0, 0, ["Ignored non-push webhook event."]));

        var payload = GitOpsWebhookVerifier.ParsePushPayload(rawBodyBytes);
        if (string.IsNullOrWhiteSpace(payload.Branch))
        {
            return (null, new GitOpsSyncResultDto(
                repo.Id, true, payload.CommitSha, 0, 0, 0, ["Ignored webhook event without a branch ref."]));
        }

        if (!payload.Branch.Equals(repo.Branch, StringComparison.OrdinalIgnoreCase))
        {
            return (null, new GitOpsSyncResultDto(
                repo.Id,
                true,
                payload.CommitSha,
                0,
                0,
                0,
                [$"Ignored push to branch '{payload.Branch}' (tracking '{repo.Branch}')."]));
        }

        if (!string.IsNullOrWhiteSpace(payload.CommitSha) &&
            string.Equals(payload.CommitSha, repo.LastCommitSha, StringComparison.OrdinalIgnoreCase))
        {
            return (null, new GitOpsSyncResultDto(
                repo.Id, true, payload.CommitSha, 0, 0, 0, ["Duplicate commit delivery ignored."]));
        }

        if (payload.ChangedYamlPaths.Count == 0)
        {
            return (null, new GitOpsSyncResultDto(
                repo.Id, true, payload.CommitSha, 0, 0, 0, ["No YAML manifest changes in push event."]));
        }

        return (
            new GitOpsWebhookWorkItem(repo.Id, payload.CommitSha, payload.ChangedYamlPaths),
            new GitOpsSyncResultDto(repo.Id, true, payload.CommitSha, 0, 0, 0, ["Webhook accepted for background sync."]));
    }

    public async Task<GitOpsSyncResultDto> ExecuteQueuedWebhookSyncAsync(
        Guid repositoryId,
        string? commitSha,
        IReadOnlyList<string> changedYamlPaths,
        CancellationToken cancellationToken = default)
    {
        var repo = await db.GitOpsRepositories
            .Include(r => r.Feed)
            .FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken);
        if (repo is null || !repo.Enabled)
            return new GitOpsSyncResultDto(repositoryId, true, commitSha, 0, 0, 0, ["GitOps repository is disabled."]);

        return await SyncRepositoryCoreAsync(
            repo,
            commitSha,
            changedYamlPaths,
            actorUserId: null,
            canPublishPackageAsync: (_, _) => Task.FromResult(repo.AutoPublish && !repo.Feed.RequireFourEyesApproval),
            isAnonymousWebhook: true,
            cancellationToken);
    }

    public async Task<GitOpsSyncResultDto> HandleWebhookAsync(
        Guid repositoryId,
        ReadOnlyMemory<byte> rawBodyBytes,
        string? hubSignature256,
        string? gitlabToken,
        string? githubEvent,
        string? gitlabEvent,
        CancellationToken cancellationToken = default)
    {
        var repo = await db.GitOpsRepositories
            .Include(r => r.Feed)
            .FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken);
        if (repo is null)
            throw new UnauthorizedAccessException("Invalid GitOps webhook signature or token.");

        var webhookSecret = await envelopeEncryptor.DecryptStringAsync(
            repo.EncryptedWebhookSecret, WebhookSecretPurpose, cancellationToken);

        if (!GitOpsWebhookVerifier.VerifySignature(
                repo.Provider, webhookSecret, rawBodyBytes.Span, hubSignature256, gitlabToken))
        {
            throw new UnauthorizedAccessException("Invalid GitOps webhook signature or token.");
        }

        if (!repo.Enabled)
            return new GitOpsSyncResultDto(repo.Id, true, null, 0, 0, 0, ["GitOps repository is disabled."]);

        if (!GitOpsWebhookVerifier.IsPushEvent(repo.Provider, githubEvent, gitlabEvent))
            return new GitOpsSyncResultDto(repo.Id, true, null, 0, 0, 0, ["Ignored non-push webhook event."]);

        var payload = GitOpsWebhookVerifier.ParsePushPayload(rawBodyBytes);
        if (string.IsNullOrWhiteSpace(payload.Branch))
        {
            return new GitOpsSyncResultDto(
                repo.Id,
                true,
                payload.CommitSha,
                0,
                0,
                0,
                ["Ignored webhook event without a branch ref."]);
        }

        if (!payload.Branch.Equals(repo.Branch, StringComparison.OrdinalIgnoreCase))
        {
            return new GitOpsSyncResultDto(
                repo.Id,
                true,
                payload.CommitSha,
                0,
                0,
                0,
                [$"Ignored push to branch '{payload.Branch}' (tracking '{repo.Branch}')."]);
        }

        if (!string.IsNullOrWhiteSpace(payload.CommitSha) &&
            string.Equals(payload.CommitSha, repo.LastCommitSha, StringComparison.OrdinalIgnoreCase))
        {
            return new GitOpsSyncResultDto(
                repo.Id, true, payload.CommitSha, 0, 0, 0, ["Duplicate commit delivery ignored."]);
        }

        if (payload.ChangedYamlPaths.Count == 0)
        {
            return new GitOpsSyncResultDto(
                repo.Id, true, payload.CommitSha, 0, 0, 0, ["No YAML manifest changes in push event."]);
        }

        return await SyncRepositoryCoreAsync(
            repo,
            payload.CommitSha,
            payload.ChangedYamlPaths,
            actorUserId: null,
            canPublishPackageAsync: (_, _) => Task.FromResult(repo.AutoPublish && !repo.Feed.RequireFourEyesApproval),
            isAnonymousWebhook: true,
            cancellationToken);
    }

    public async Task<GitOpsSyncResultDto> SyncRepositoryAsync(
        Feed feed,
        Guid repositoryId,
        Guid? actorUserId,
        Func<string, CancellationToken, Task<bool>> canPublishPackageAsync,
        CancellationToken cancellationToken = default)
    {
        EnsureNotVirtual(feed);
        var repo = await db.GitOpsRepositories
                       .Include(r => r.Feed)
                       .FirstOrDefaultAsync(r => r.Id == repositoryId && r.FeedId == feed.Id, cancellationToken)
                   ?? throw new KeyNotFoundException(
                       $"GitOps repository '{repositoryId}' was not found in feed '{feed.Slug}'.");

        return await SyncRepositoryCoreAsync(
            repo,
            commitSha: null,
            changedPaths: null,
            actorUserId,
            canPublishPackageAsync,
            isAnonymousWebhook: false,
            cancellationToken);
    }

    public static string NormalizeManifestsPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return string.Empty;

        var normalized = rawPath.Replace('\\', '/').Trim().Trim('/');
        if (GitOpsWebhookVerifier.HasUnsafePathSegment(normalized))
            throw new ArgumentException($"Invalid manifests path: '{rawPath}'.");

        return normalized;
    }

    public static Uri BuildGitHubTreeUri(string repositoryUrl, string branch)
    {
        ValidateBranch(branch);
        var (scheme, authority, owner, repo, isCloud) = GitHubReleaseProvider.ParseRepositoryCoordinates(repositoryUrl);
        var apiBase = isCloud ? "https://api.github.com" : $"{scheme}://{authority}/api/v3";
        var encodedBranch = string.Join('/', branch.Trim().Split('/').Select(Uri.EscapeDataString));
        return new Uri($"{apiBase}/repos/{owner}/{repo}/git/trees/{encodedBranch}?recursive=1");
    }

    public static Uri BuildGitLabTreeUri(string repositoryUrl, string branch, string manifestsPath, int page = 1)
    {
        ValidateBranch(branch);
        var (baseApiUri, encodedProject) = GitLabReleaseProvider.ParseProjectCoordinates(repositoryUrl);
        var encodedBranch = Uri.EscapeDataString(branch.Trim());
        var pathQuery = string.IsNullOrEmpty(manifestsPath)
            ? string.Empty
            : $"&path={Uri.EscapeDataString(manifestsPath)}";
        return new Uri(
            $"{baseApiUri}/projects/{encodedProject}/repository/tree?ref={encodedBranch}&recursive=true&per_page=100&page={page}{pathQuery}");
    }

    internal static (List<string> Paths, bool Truncated) ParseGitHubTreeJson(string json, string manifestsPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var truncated = doc.RootElement.TryGetProperty("truncated", out var trunc) &&
                            trunc.ValueKind == JsonValueKind.True;

            if (!doc.RootElement.TryGetProperty("tree", out var tree) || tree.ValueKind != JsonValueKind.Array)
                return ([], truncated);

            var results = new List<string>();
            foreach (var item in tree.EnumerateArray())
            {
                var type = item.TryGetProperty("type", out var t) ? t.GetString() : null;
                var path = item.TryGetProperty("path", out var p) ? p.GetString() : null;
                if (!string.Equals(type, "blob", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(path))
                    continue;

                if (IsManifestYamlUnderPath(path, manifestsPath))
                    results.Add(path);
            }

            return (results, truncated);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Invalid JSON from GitHub tree API: {ex.Message}", ex);
        }
    }

    internal static List<string> ParseGitLabTreeJson(string json, string manifestsPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return [];

            var results = new List<string>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var type = item.TryGetProperty("type", out var t) ? t.GetString() : null;
                var path = item.TryGetProperty("path", out var p) ? p.GetString() : null;
                if (!string.Equals(type, "blob", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(path))
                    continue;

                if (IsManifestYamlUnderPath(path, manifestsPath))
                    results.Add(path);
            }

            return results;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Invalid JSON from GitLab tree API: {ex.Message}", ex);
        }
    }

    private async Task<GitOpsSyncResultDto> SyncRepositoryCoreAsync(
        GitOpsRepository repo,
        string? commitSha,
        IReadOnlyList<string>? changedPaths,
        Guid? actorUserId,
        Func<string, CancellationToken, Task<bool>> canPublishPackageAsync,
        bool isAnonymousWebhook,
        CancellationToken cancellationToken)
    {
        var options = optionsAccessor.Value;
        UpstreamHttpClientFactory.EnsureOutboundAllowed(options);
        EnsureNotVirtual(repo.Feed);

        var lockHandle = await TryAcquireRepoLockAsync(repo.Id, cancellationToken);
        if (lockHandle is null)
            throw new InvalidOperationException($"A sync for GitOps repository '{repo.Name}' is already running.");

        try
        {
            return await SyncRepositoryLockedAsync(
                repo, commitSha, changedPaths, actorUserId, canPublishPackageAsync, isAnonymousWebhook, options,
                cancellationToken);
        }
        finally
        {
            await lockHandle.DisposeAsync();
        }
    }

    private async Task<IAsyncDisposable?> TryAcquireRepoLockAsync(
        Guid repositoryId,
        CancellationToken cancellationToken)
    {
        if (!db.Database.IsRelational())
        {
            var repoLock = RepoLocks.GetOrAdd(repositoryId, _ => new SemaphoreSlim(1, 1));
            return await repoLock.WaitAsync(0, cancellationToken)
                ? new WatcherService.SemaphoreLockHandle(repoLock)
                : null;
        }

        var lockKey = WatcherService.ComputeAdvisoryLockKey(GitOpsLockNamespaceTag, repositoryId);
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
                return new WatcherService.PgAdvisoryLockHandle(conn, lockKey, openedHere);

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

    private async Task<GitOpsSyncResultDto> SyncRepositoryLockedAsync(
        GitOpsRepository repo,
        string? commitSha,
        IReadOnlyList<string>? changedPaths,
        Guid? actorUserId,
        Func<string, CancellationToken, Task<bool>> canPublishPackageAsync,
        bool isAnonymousWebhook,
        WingKittyOptions options,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var repoId = repo.Id;
        var feed = repo.Feed;
        var snapshotProvider = repo.Provider;
        var snapshotUrl = repo.RepositoryUrl;
        var snapshotBranch = repo.Branch;
        var snapshotPath = repo.ManifestsPath;
        var accessToken = string.IsNullOrWhiteSpace(repo.EncryptedAccessToken)
            ? null
            : await envelopeEncryptor.DecryptStringAsync(repo.EncryptedAccessToken, AccessTokenPurpose,
                cancellationToken);

        using var client = httpClientFactory.CreateClient(UpstreamHttpClientFactory.HttpClientName);

        var (allYamlPaths, treeTruncated) =
            await ListYamlFilesAsync(client, repo, accessToken, options, cancellationToken);
        if (changedPaths is { Count: > 0 })
        {
            var changedDirs = changedPaths
                .Select(GetDirectoryKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            allYamlPaths = allYamlPaths
                .Where(p => changedDirs.Contains(GetDirectoryKey(p)))
                .ToList();
        }

        var allGroups = allYamlPaths
            .GroupBy(GetDirectoryKey, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var groupsTruncated = allGroups.Count > MaxManifestGroupsPerSync;
        var groups = allGroups.Take(MaxManifestGroupsPerSync).ToList();

        var imported = 0;
        var skippedExisting = 0;
        var errors = 0;
        var aborted = false;
        var messages = new List<string>();
        if (treeTruncated)
            messages.Add("Warning: upstream repository tree response was truncated.");
        if (groupsTruncated)
            messages.Add($"Warning: synced first {MaxManifestGroupsPerSync} of {allGroups.Count} manifest directories.");

        foreach (var group in groups)
        {
            if (aborted)
                break;

            var files = group.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).Take(MaxYamlFilesPerGroup).ToArray();
            var yamlInputs = new List<YamlManifestFileInput>(files.Length);
            foreach (var filePath in files)
            {
                try
                {
                    var content = await FetchRawFileAsync(client, repo, filePath, accessToken, options, cancellationToken);
                    yamlInputs.Add(new YamlManifestFileInput(Path.GetFileName(filePath), content));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors++;
                    messages.Add(isAnonymousWebhook
                        ? $"Failed to download manifest in '{group.Key}'."
                        : $"Failed to download '{filePath}': {ex.Message}");
                    LogGitOpsGroupFailed(logger, ex, repoId, group.Key);
                }
            }

            if (yamlInputs.Count == 0)
                continue;

            // Split directories containing multiple singleton manifests so none are silently dropped.
            foreach (var batch in SplitManifestBatches(yamlInputs))
            {
                try
                {
                    var liveRepo = await db.GitOpsRepositories
                        .AsNoTracking()
                        .Include(r => r.Feed)
                        .FirstOrDefaultAsync(r => r.Id == repoId, cancellationToken);
                    if (liveRepo is null ||
                        !liveRepo.Enabled ||
                        !MatchesSnapshot(liveRepo, snapshotProvider, snapshotUrl, snapshotBranch, snapshotPath))
                    {
                        aborted = true;
                        messages.Add("Sync aborted: repository was disabled or reconfigured mid-sync.");
                        break;
                    }

                    var parsed = WinGetYamlManifestParser.Parse(batch);
                    var exists = await db.PackageVersions
                        .AsNoTracking()
                        .AnyAsync(
                            v => v.Package.FeedId == liveRepo.Feed.Id &&
                                 v.Package.PackageIdentifier == parsed.PackageIdentifier &&
                                 v.Version == parsed.Version.PackageVersion,
                            cancellationToken);

                    if (exists)
                    {
                        skippedExisting++;
                        continue;
                    }

                    var canPublish = liveRepo.AutoPublish &&
                                     (isAnonymousWebhook
                                         ? !liveRepo.Feed.RequireFourEyesApproval
                                         : await canPublishPackageAsync(parsed.PackageIdentifier, cancellationToken));

                    var created = await publishService.ImportParsedManifestAsync(
                        liveRepo.Feed,
                        parsed,
                        installerBlobBindings: null,
                        actorUserId,
                        publishImmediately: liveRepo.AutoPublish,
                        canPublishDirectly: canPublish,
                        upstreamKind: liveRepo.Provider,
                        upstreamRef: liveRepo.RepositoryUrl,
                        cancellationToken);

                    imported++;
                    messages.Add($"Imported {created.PackageIdentifier}@{created.Version}");

                    if (created.Status is PackageVersionStatus.Published or PackageVersionStatus.PendingApproval)
                    {
                        notificationChannel.Enqueue(
                            new NotificationEvent(
                                created.Status == PackageVersionStatus.PendingApproval
                                    ? NotificationEventTypes.PackagePendingApproval
                                    : NotificationEventTypes.PackagePublished,
                                $"{created.PackageIdentifier} {created.Version} synced via GitOps",
                                $"Imported from '{liveRepo.Name}' into feed '{liveRepo.Feed.Slug}' ({created.Status}).",
                                now,
                                new Dictionary<string, string>
                                {
                                    ["Feed"] = liveRepo.Feed.Slug,
                                    ["Package"] = created.PackageIdentifier,
                                    ["Version"] = created.Version,
                                    ["Status"] = created.Status.ToString(),
                                }),
                            liveRepo.Feed.Id);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Clear poisoned entities so subsequent manifest groups and LastStatus persist cleanly.
                    db.ChangeTracker.Clear();
                    errors++;
                    messages.Add(isAnonymousWebhook
                        ? $"Failed to import manifest group '{group.Key}'."
                        : $"Failed '{group.Key}': {ex.Message}");
                    LogGitOpsGroupFailed(logger, ex, repoId, group.Key);
                }
            }
        }

        db.ChangeTracker.Clear();
        var freshRepo = await db.GitOpsRepositories.FirstOrDefaultAsync(r => r.Id == repoId, cancellationToken);
        var effectiveCommitSha = freshRepo?.LastCommitSha;
        if (freshRepo is not null &&
            MatchesSnapshot(freshRepo, snapshotProvider, snapshotUrl, snapshotBranch, snapshotPath))
        {
            // Only advance LastCommitSha on clean, non-truncated, non-aborted syncs within column bounds.
            if (!aborted &&
                errors == 0 &&
                !treeTruncated &&
                !groupsTruncated &&
                !string.IsNullOrWhiteSpace(commitSha) &&
                commitSha.Length <= MaxCommitShaLength)
            {
                freshRepo.LastCommitSha = commitSha;
            }

            freshRepo.LastSyncedAt = now;
            freshRepo.LastStatus = $"imported={imported}, skipped={skippedExisting}, errors={errors}";
            await db.SaveChangesAsync(cancellationToken);
            effectiveCommitSha = freshRepo.LastCommitSha;
        }

        if (isAnonymousWebhook)
        {
            await auditService.RecordAsync(
                new AuditRecordRequest(
                    ActorUserId: null,
                    ActorName: "system:gitops-webhook",
                    Action: "gitops.webhook_synced",
                    ResourceType: "GitOpsRepository",
                    ResourceId: repoId.ToString("D"),
                    Details: new { feed = feed.Slug, commitSha, imported, skippedExisting, errors }),
                cancellationToken);
        }

        return new GitOpsSyncResultDto(
            repoId, Skipped: false, effectiveCommitSha, imported, skippedExisting, errors, messages);
    }

    internal static IReadOnlyList<IReadOnlyList<YamlManifestFileInput>> SplitManifestBatches(
        IReadOnlyList<YamlManifestFileInput> files)
    {
        if (files.Count <= 1)
            return [files];

        var singletons = new List<YamlManifestFileInput>();
        var others = new List<YamlManifestFileInput>();

        foreach (var file in files)
        {
            if (LooksLikeSingletonManifest(file.Content))
                singletons.Add(file);
            else
                others.Add(file);
        }

        if (singletons.Count <= 1 && others.Count == 0)
            return [files];

        var batches = new List<IReadOnlyList<YamlManifestFileInput>>();
        foreach (var s in singletons)
            batches.Add([s]);
        if (others.Count > 0)
            batches.Add(others);

        return batches;
    }

    [GeneratedRegex(@"^\uFEFF?ManifestType\s*:\s*['""]?singleton['""]?\s*(?:#.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex SingletonManifestTypeRegex();

    private static bool LooksLikeSingletonManifest(string content) =>
        SingletonManifestTypeRegex().IsMatch(content);

    private static bool MatchesSnapshot(
        GitOpsRepository repo,
        UpstreamKind provider,
        string repositoryUrl,
        string branch,
        string manifestsPath) =>
        repo.Provider == provider &&
        string.Equals(repo.RepositoryUrl, repositoryUrl, StringComparison.Ordinal) &&
        string.Equals(repo.Branch, branch, StringComparison.Ordinal) &&
        string.Equals(repo.ManifestsPath, manifestsPath, StringComparison.Ordinal);

    private static async Task<(List<string> Paths, bool Truncated)> ListYamlFilesAsync(
        HttpClient client,
        GitOpsRepository repo,
        string? accessToken,
        WingKittyOptions options,
        CancellationToken cancellationToken)
    {
        if (repo.Provider == UpstreamKind.GitHub)
        {
            var treeUri = BuildGitHubTreeUri(repo.RepositoryUrl, repo.Branch);
            using var response = await UpstreamHttpClientFactory.SendWithSafeRedirectsAsync(
                client, treeUri, options, req => ApplyAuth(req, repo.Provider, accessToken), cancellationToken);

            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"GitOps tree query failed (HTTP {(int)response.StatusCode}).");

            var json = await UpstreamHttpClientFactory.ReadTextBoundedAsync(response, 4L * 1024 * 1024, cancellationToken);
            return ParseGitHubTreeJson(json, repo.ManifestsPath);
        }

        var allPaths = new List<string>();
        var truncated = false;
        for (var page = 1; page <= MaxGitLabTreePages; page++)
        {
            var treeUri = BuildGitLabTreeUri(repo.RepositoryUrl, repo.Branch, repo.ManifestsPath, page);
            using var response = await UpstreamHttpClientFactory.SendWithSafeRedirectsAsync(
                client, treeUri, options, req => ApplyAuth(req, repo.Provider, accessToken), cancellationToken);

            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"GitOps tree query failed (HTTP {(int)response.StatusCode}).");

            var json = await UpstreamHttpClientFactory.ReadTextBoundedAsync(response, 4L * 1024 * 1024, cancellationToken);
            allPaths.AddRange(ParseGitLabTreeJson(json, repo.ManifestsPath));

            var nextPage = response.Headers.TryGetValues("X-Next-Page", out var values)
                ? values.FirstOrDefault()?.Trim()
                : null;
            if (string.IsNullOrEmpty(nextPage))
                break;

            if (page == MaxGitLabTreePages)
                truncated = true;
        }

        return (allPaths, truncated);
    }

    private static async Task<string> FetchRawFileAsync(
        HttpClient client,
        GitOpsRepository repo,
        string filePath,
        string? accessToken,
        WingKittyOptions options,
        CancellationToken cancellationToken)
    {
        Uri rawUri;
        if (repo.Provider == UpstreamKind.GitHub)
        {
            var (scheme, authority, owner, repoName, isCloud) =
                GitHubReleaseProvider.ParseRepositoryCoordinates(repo.RepositoryUrl);
            var apiBase = isCloud ? "https://api.github.com" : $"{scheme}://{authority}/api/v3";
            var escapedPath = string.Join('/', filePath.Split('/').Select(Uri.EscapeDataString));
            rawUri = new Uri(
                $"{apiBase}/repos/{owner}/{repoName}/contents/{escapedPath}?ref={Uri.EscapeDataString(repo.Branch)}");
        }
        else
        {
            var (baseApiUri, encodedProject) = GitLabReleaseProvider.ParseProjectCoordinates(repo.RepositoryUrl);
            var encodedFile = Uri.EscapeDataString(filePath);
            rawUri = new Uri(
                $"{baseApiUri}/projects/{encodedProject}/repository/files/{encodedFile}/raw?ref={Uri.EscapeDataString(repo.Branch)}");
        }

        using var response = await UpstreamHttpClientFactory.SendWithSafeRedirectsAsync(
            client,
            rawUri,
            options,
            req =>
            {
                ApplyAuth(req, repo.Provider, accessToken);
                if (repo.Provider == UpstreamKind.GitHub)
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.raw+json"));
            },
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"GitOps raw file download failed for '{filePath}' (HTTP {(int)response.StatusCode}).");
        }

        return await UpstreamHttpClientFactory.ReadTextBoundedAsync(
            response, options.Upstream.MaxManifestFileBytes, cancellationToken);
    }

    private static void ApplyAuth(HttpRequestMessage request, UpstreamKind provider, string? accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
            return;

        if (request.RequestUri is not { Scheme: var scheme } ||
            !scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Refusing to attach a stored access token to non-HTTPS {provider} URL.");
        }

        var validated = ReleaseProviderHelpers.ValidateHeaderToken(accessToken, "access token");
        if (provider == UpstreamKind.GitHub)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", validated);
        else if (provider == UpstreamKind.GitLab)
            request.Headers.TryAddWithoutValidation("PRIVATE-TOKEN", validated);
    }

    private static void EnsureNotVirtual(Feed feed)
    {
        if (feed.FeedType == FeedType.Virtual)
            throw new InvalidOperationException("GitOps sync is not supported on Virtual feeds.");
    }

    internal static void ValidateBranch(string branch)
    {
        if (string.IsNullOrWhiteSpace(branch))
            throw new ArgumentException("Branch is required.");

        if (ReleaseProviderHelpers.HasControlChars(branch))
            throw new ArgumentException("Branch must not contain control characters.");

        var trimmed = branch.Trim();
        if (trimmed.StartsWith('/') ||
            trimmed.EndsWith('/') ||
            trimmed.AsSpan().IndexOfAny('\\', '?', '#') >= 0 ||
            trimmed.Split('/').Any(seg => seg.Length == 0 || seg is "." or ".."))
        {
            throw new ArgumentException($"Invalid branch name: '{branch}'.");
        }
    }

    private static void ValidateProviderAndUrl(UpstreamKind provider, string repositoryUrl, string branch)
    {
        if (provider is not (UpstreamKind.GitHub or UpstreamKind.GitLab))
            throw new ArgumentException($"Unsupported GitOps provider '{provider}'. Use GitHub or GitLab.");

        ValidateBranch(branch);

        if (provider == UpstreamKind.GitHub)
            _ = GitHubReleaseProvider.ParseRepositoryCoordinates(repositoryUrl);
        else
            _ = GitLabReleaseProvider.ParseProjectCoordinates(repositoryUrl);
    }

    private static bool IsManifestYamlUnderPath(string path, string manifestsPath)
    {
        var normalized = path.Replace('\\', '/').Trim().TrimStart('/');
        if (GitOpsWebhookVerifier.HasUnsafePathSegment(normalized))
            return false;

        if (!normalized.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) &&
            !normalized.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrEmpty(manifestsPath))
            return true;

        return normalized.Equals(manifestsPath, StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith(manifestsPath + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetDirectoryKey(string filePath)
    {
        var normalized = filePath.Replace('\\', '/').Trim('/');
        var idx = normalized.LastIndexOf('/');
        return idx < 0 ? string.Empty : normalized[..idx];
    }

    private static GitOpsRepositoryDto ToDto(string feedSlug, GitOpsRepository r) =>
        new(
            r.Id,
            r.FeedId,
            feedSlug,
            r.Name,
            r.Provider,
            r.RepositoryUrl,
            r.Branch,
            r.ManifestsPath,
            HasWebhookSecret: !string.IsNullOrWhiteSpace(r.EncryptedWebhookSecret),
            HasAccessToken: !string.IsNullOrWhiteSpace(r.EncryptedAccessToken),
            r.AutoPublish,
            r.Enabled,
            r.LastCommitSha,
            r.LastSyncedAt,
            r.LastStatus,
            r.CreatedAt);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "GitOps sync failed for repository {RepoId} manifest group '{GroupKey}'")]
    private static partial void LogGitOpsGroupFailed(ILogger logger, Exception exception, Guid repoId, string groupKey);
}

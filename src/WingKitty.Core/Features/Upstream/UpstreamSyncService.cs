using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Features.Notifications;
using WingKitty.Core.Options;

namespace WingKitty.Core.Features.Upstream;

public sealed partial class UpstreamSyncService(
    AppDbContext db,
    IHttpClientFactory httpClientFactory,
    IOptions<WingKittyOptions> optionsAccessor,
    TimeProvider timeProvider,
    ILogger<UpstreamSyncService> logger)
{
    private const int MaxSearchQueryLength = 128;
    private const int MaxVersionsCount = 256;
    private const int MaxTagsCount = 64;
    private const int MaxCommandsCount = 64;
    private const int MaxVersionLength = 128;
    private const int MaxTagLength = 64;
    private const int MaxCommandLength = 64;
    private const int MaxSearchTextLength = 4096;

    public async Task<UpstreamSyncStatusDto> GetSyncStatusAsync(CancellationToken cancellationToken = default)
    {
        var options = optionsAccessor.Value;
        var sourceName = NormalizeSourceName(options.Upstream.SourceName);
        var state = await db.UpstreamSyncStates
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.SourceName == sourceName, cancellationToken);

        return new UpstreamSyncStatusDto(
            sourceName,
            UpstreamHttpClientFactory.SanitizeUrlForError(options.Upstream.SourceMsixUrl),
            options.Upstream.Enabled,
            options.Network.AirGap,
            state?.LastAttemptedAt,
            state?.LastSucceededAt,
            state?.PackageCount ?? 0,
            state?.LastError);
    }

    public async Task<UpstreamPackagePageDto> SearchAsync(
        string? query,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var options = optionsAccessor.Value;
        var sourceName = NormalizeSourceName(options.Upstream.SourceName);
        var safePage = Math.Max(1, page);
        var safePageSize = Math.Clamp(pageSize, 1, 100);

        var baseQuery = db.UpstreamCatalogEntries
            .AsNoTracking()
            .Where(e => e.SourceName == sourceName);

        if (!string.IsNullOrWhiteSpace(query))
        {
            var term = Truncate(query.Trim(), MaxSearchQueryLength).ToLowerInvariant();
            if (db.Database.IsNpgsql())
            {
                var pattern = $"%{EscapeLikePattern(term)}%";
                baseQuery = baseQuery.Where(e => EF.Functions.ILike(e.SearchText, pattern, "\\"));
            }
            else
            {
                baseQuery = baseQuery.Where(e => e.SearchText.Contains(term, StringComparison.OrdinalIgnoreCase));
            }
        }

        var totalCount = await baseQuery.CountAsync(cancellationToken);
        var items = await baseQuery
            .OrderBy(e => e.PackageIdentifier)
            .Skip((safePage - 1) * safePageSize)
            .Take(safePageSize)
            .Select(e => new UpstreamPackageSummaryDto(
                e.SourceName,
                e.PackageIdentifier,
                e.Name,
                e.Publisher,
                e.Moniker,
                e.LatestVersion,
                e.Tags,
                e.Commands,
                e.SyncedAt))
            .ToListAsync(cancellationToken);

        var status = await GetSyncStatusAsync(cancellationToken);
        return new UpstreamPackagePageDto(items, totalCount, safePage, safePageSize, status);
    }

    public async Task<UpstreamPackageDetailDto?> GetPackageAsync(
        string packageIdentifier,
        CancellationToken cancellationToken = default)
    {
        var sourceName = NormalizeSourceName(optionsAccessor.Value.Upstream.SourceName);
        var trimmedId = packageIdentifier.Trim();

        return await db.UpstreamCatalogEntries
            .AsNoTracking()
            .Where(e => e.SourceName == sourceName && e.PackageIdentifier == trimmedId)
            .Select(e => new UpstreamPackageDetailDto(
                e.SourceName,
                e.PackageIdentifier,
                e.Name,
                e.Publisher,
                e.Moniker,
                e.LatestVersion,
                e.Versions,
                e.Tags,
                e.Commands,
                e.SyncedAt))
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<UpstreamSyncResultDto> SyncIndexAsync(
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        var options = optionsAccessor.Value;
        UpstreamHttpClientFactory.EnsureOutboundAllowed(options);

        var sourceName = NormalizeSourceName(options.Upstream.SourceName);
        var sourceUrl = options.Upstream.SourceMsixUrl.Trim();
        if (sourceUrl.Length > 1024)
            throw new ArgumentException("Upstream SourceMsixUrl exceeds maximum allowed length of 1024 characters.");

        if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var sourceUri) ||
            (sourceUri.Scheme != Uri.UriSchemeHttp && sourceUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException(
                $"Upstream SourceMsixUrl must be an absolute HTTP or HTTPS URL: '{UpstreamHttpClientFactory.SanitizeUrlForError(sourceUrl)}'.");
        }

        var leaseToken = Guid.CreateVersion7();
        var leaseAcquired = await TryAcquireLeaseAsync(sourceName, sourceUrl, leaseToken, cancellationToken);
        if (!leaseAcquired)
        {
            throw new InvalidOperationException(
                $"An upstream index sync for '{sourceName}' is already running.");
        }

        try
        {
            return await SyncIndexCoreAsync(sourceName, sourceUrl, sourceUri, force, leaseToken, options, cancellationToken);
        }
        finally
        {
            await ReleaseLeaseAsync(sourceName, leaseToken);
        }
    }

    private async Task<UpstreamSyncResultDto> SyncIndexCoreAsync(
        string sourceName,
        string sourceUrl,
        Uri sourceUri,
        bool force,
        Guid leaseToken,
        WingKittyOptions options,
        CancellationToken cancellationToken)
    {
        var startedAt = timeProvider.GetUtcNow();
        var state = await db.UpstreamSyncStates
            .FirstOrDefaultAsync(s => s.SourceName == sourceName, cancellationToken);
        var previousUrl = state?.SourceUrl;
        var urlChanged = !string.IsNullOrWhiteSpace(previousUrl) &&
                         !string.Equals(previousUrl, sourceUrl, StringComparison.Ordinal);

        if (state is null)
        {
            state = new UpstreamSyncState
            {
                SourceName = sourceName,
                SourceUrl = sourceUrl,
            };
            db.UpstreamSyncStates.Add(state);
        }

        var conditionalEtag = force || urlChanged ? null : state.ETag;
        var conditionalLastModified = force || urlChanged ? null : state.LastModifiedHeader;

        state.LastAttemptedAt = startedAt;
        await db.SaveChangesAsync(cancellationToken);

        var tempDir = UpstreamHttpClientFactory.CreatePrivateTempDirectory("wk-upstream");
        var msixPath = Path.Combine(tempDir, "source.msix");
        var indexDbPath = Path.Combine(tempDir, "index.db");

        try
        {
            using var client = httpClientFactory.CreateClient(UpstreamHttpClientFactory.HttpClientName);
            using var response = await UpstreamHttpClientFactory.SendWithSafeRedirectsAsync(
                client,
                sourceUri,
                options,
                req =>
                {
                    if (!string.IsNullOrWhiteSpace(conditionalEtag))
                        req.Headers.TryAddWithoutValidation("If-None-Match", conditionalEtag);
                    if (!string.IsNullOrWhiteSpace(conditionalLastModified))
                        req.Headers.TryAddWithoutValidation("If-Modified-Since", conditionalLastModified);
                },
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                var doneAt = timeProvider.GetUtcNow();
                state.SourceUrl = sourceUrl;
                var newEtag = response.Headers.ETag?.ToString();
                if (!string.IsNullOrWhiteSpace(newEtag))
                    state.ETag = Truncate(newEtag, 256);
                var newLastModified = response.Content.Headers.LastModified?.ToString("R");
                if (!string.IsNullOrWhiteSpace(newLastModified))
                    state.LastModifiedHeader = Truncate(newLastModified, 128);
                state.LastSucceededAt = doneAt;
                state.LastError = null;
                state.LockedUntil = null;
                state.LockToken = null;
                await db.SaveChangesAsync(cancellationToken);
                LogIndexNotModified(logger, sourceName);
                return new UpstreamSyncResultDto(true, state.PackageCount, doneAt, state.ETag);
            }

            if (!response.IsSuccessStatusCode)
            {
                var mappedStatus = response.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests
                    ? 503
                    : 502;
                throw new UpstreamRequestException(
                    $"Failed to download upstream source.msix (HTTP {(int)response.StatusCode}).",
                    mappedStatus);
            }

            await UpstreamHttpClientFactory.DownloadToFileBoundedAsync(
                response, msixPath, options.Upstream.MaxSourceMsixBytes, cancellationToken);

            await RenewLeaseAsync(sourceName, leaseToken, cancellationToken);

            await WinGetSourceIndexReader.ExtractIndexDbFromMsixAsync(
                msixPath, indexDbPath, options.Upstream.MaxIndexDbBytes, cancellationToken);

            var records = await WinGetSourceIndexReader.ReadPackagesAsync(indexDbPath, cancellationToken);
            var etag = response.Headers.ETag?.ToString();
            if (etag is { Length: > 256 })
                etag = etag[..256];
            var lastModified = response.Content.Headers.LastModified?.ToString("R");
            if (lastModified is { Length: > 128 })
                lastModified = lastModified[..128];

            var completedAt = timeProvider.GetUtcNow();
            var packageCount = await ReplaceCatalogSnapshotAndStateAsync(
                state, sourceName, sourceUrl, etag, lastModified, records, completedAt, cancellationToken);

            LogIndexSynced(logger, sourceName, packageCount);
            return new UpstreamSyncResultDto(false, packageCount, completedAt, etag);
        }
        catch (HttpRequestException ex)
        {
            db.ChangeTracker.Clear();
            var sanitizedError = Truncate(NotificationChannelHelpers.SanitizeErrorMessage(ex.Message), 2000);
            await db.UpstreamSyncStates
                .Where(s => s.SourceName == sourceName)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(x => x.LastError, sanitizedError),
                    CancellationToken.None);
            LogIndexSyncFailed(logger, ex, sourceName);
            throw new UpstreamRequestException($"Upstream sync transport failure: {sanitizedError}", 502, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Clear potentially poisoned catalog entities before persisting LastError.
            db.ChangeTracker.Clear();
            var sanitizedError = Truncate(NotificationChannelHelpers.SanitizeErrorMessage(ex.Message), 2000);
            await db.UpstreamSyncStates
                .Where(s => s.SourceName == sourceName)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(x => x.LastError, sanitizedError),
                    CancellationToken.None);
            LogIndexSyncFailed(logger, ex, sourceName);
            throw;
        }
        finally
        {
            UpstreamHttpClientFactory.TryDeleteDirectory(tempDir);
        }
    }

    private async Task<int> ReplaceCatalogSnapshotAndStateAsync(
        UpstreamSyncState state,
        string sourceName,
        string sourceUrl,
        string? etag,
        string? lastModified,
        IReadOnlyList<UpstreamIndexRecord> records,
        DateTimeOffset syncedAt,
        CancellationToken cancellationToken)
    {
        var isRelational = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
        await using var tx = isRelational
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        var existing = await db.UpstreamCatalogEntries
            .Where(e => e.SourceName == sourceName)
            .ToDictionaryAsync(e => e.PackageIdentifier.ToLowerInvariant(), StringComparer.Ordinal, cancellationToken);

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var toAdd = new List<UpstreamCatalogEntry>();

        foreach (var record in records)
        {
            var packageId = Truncate(record.PackageIdentifier.Trim(), 128);
            var key = packageId.ToLowerInvariant();
            if (string.IsNullOrEmpty(packageId) || !seenIds.Add(key))
                continue;

            var name = Truncate(string.IsNullOrWhiteSpace(record.Name) ? packageId : record.Name.Trim(), 256);
            var publisher = Truncate(
                string.IsNullOrWhiteSpace(record.Publisher) ? "Unknown" : record.Publisher.Trim(), 256);
            var moniker = string.IsNullOrWhiteSpace(record.Moniker) ? null : Truncate(record.Moniker.Trim(), 128);
            var latestVersion = string.IsNullOrWhiteSpace(record.LatestVersion)
                ? null
                : Truncate(record.LatestVersion.Trim(), MaxVersionLength);
            var versions = record.Versions
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => Truncate(v.Trim(), MaxVersionLength))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxVersionsCount)
                .ToArray();
            var tags = record.Tags
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => Truncate(t.Trim().ToLowerInvariant(), MaxTagLength))
                .Distinct(StringComparer.Ordinal)
                .Take(MaxTagsCount)
                .ToArray();
            var commands = record.Commands
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => Truncate(c.Trim().ToLowerInvariant(), MaxCommandLength))
                .Distinct(StringComparer.Ordinal)
                .Take(MaxCommandsCount)
                .ToArray();
            var searchText = Truncate(
                BuildSearchText(packageId, name, publisher, moniker, tags, commands),
                MaxSearchTextLength);

            if (existing.TryGetValue(key, out var current))
            {
                var changed =
                    !string.Equals(current.PackageIdentifier, packageId, StringComparison.Ordinal) ||
                    !string.Equals(current.Name, name, StringComparison.Ordinal) ||
                    !string.Equals(current.Publisher, publisher, StringComparison.Ordinal) ||
                    !string.Equals(current.Moniker, moniker, StringComparison.Ordinal) ||
                    !string.Equals(current.LatestVersion, latestVersion, StringComparison.Ordinal) ||
                    !string.Equals(current.SearchText, searchText, StringComparison.Ordinal) ||
                    !current.Versions.AsSpan().SequenceEqual(versions) ||
                    !current.Tags.AsSpan().SequenceEqual(tags) ||
                    !current.Commands.AsSpan().SequenceEqual(commands);

                if (changed)
                {
                    current.PackageIdentifier = packageId;
                    current.Name = name;
                    current.Publisher = publisher;
                    current.Moniker = moniker;
                    current.LatestVersion = latestVersion;
                    current.Versions = versions;
                    current.Tags = tags;
                    current.Commands = commands;
                    current.SearchText = searchText;
                    current.SyncedAt = syncedAt;
                }
            }
            else
            {
                toAdd.Add(new UpstreamCatalogEntry
                {
                    SourceName = sourceName,
                    PackageIdentifier = packageId,
                    Name = name,
                    Publisher = publisher,
                    Moniker = moniker,
                    LatestVersion = latestVersion,
                    Versions = versions,
                    Tags = tags,
                    Commands = commands,
                    SearchText = searchText,
                    SyncedAt = syncedAt,
                });
            }
        }

        if (toAdd.Count > 0)
            db.UpstreamCatalogEntries.AddRange(toAdd);

        foreach (var stale in existing.Values.Where(e => !seenIds.Contains(e.PackageIdentifier.ToLowerInvariant())))
            db.UpstreamCatalogEntries.Remove(stale);

        state.SourceUrl = sourceUrl;
        state.ETag = etag;
        state.LastModifiedHeader = lastModified;
        state.LastSucceededAt = syncedAt;
        state.PackageCount = seenIds.Count;
        state.LastError = null;
        state.LockedUntil = null;
        state.LockToken = null;

        await db.SaveChangesAsync(cancellationToken);

        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        return seenIds.Count;
    }

    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(10);

    private async Task<bool> TryAcquireLeaseAsync(
        string sourceName,
        string sourceUrl,
        Guid leaseToken,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var expiresAt = now.Add(LeaseDuration);

        var updated = await db.UpstreamSyncStates
            .Where(s => s.SourceName == sourceName && (s.LockedUntil == null || s.LockedUntil <= now))
            .ExecuteUpdateAsync(
                s => s.SetProperty(x => x.LockedUntil, expiresAt)
                    .SetProperty(x => x.LockToken, leaseToken)
                    .SetProperty(x => x.LastAttemptedAt, now),
                cancellationToken);

        if (updated > 0)
            return true;

        var exists = await db.UpstreamSyncStates
            .AsNoTracking()
            .AnyAsync(s => s.SourceName == sourceName, cancellationToken);
        if (exists)
            return false;

        try
        {
            db.UpstreamSyncStates.Add(new UpstreamSyncState
            {
                SourceName = sourceName,
                SourceUrl = sourceUrl,
                LastAttemptedAt = now,
                LockedUntil = expiresAt,
                LockToken = leaseToken,
            });
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task RenewLeaseAsync(string sourceName, Guid leaseToken, CancellationToken cancellationToken)
    {
        var expiresAt = timeProvider.GetUtcNow().Add(LeaseDuration);
        await db.UpstreamSyncStates
            .Where(s => s.SourceName == sourceName && s.LockToken == leaseToken)
            .ExecuteUpdateAsync(
                s => s.SetProperty(x => x.LockedUntil, expiresAt),
                cancellationToken);
    }

    private async Task ReleaseLeaseAsync(string sourceName, Guid leaseToken)
    {
        try
        {
            await db.UpstreamSyncStates
                .Where(s => s.SourceName == sourceName && s.LockToken == leaseToken)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(x => x.LockedUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.LockToken, (Guid?)null),
                    CancellationToken.None);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Data.Common.DbException)
        {
            // Lease expires automatically via LockedUntil.
        }
    }

    internal static string BuildSearchText(
        string packageId,
        string name,
        string publisher,
        string? moniker,
        string[] tags,
        string[] commands)
    {
        var sb = new StringBuilder(256);
        sb.Append(packageId);
        sb.Append(' ').Append(name);
        sb.Append(' ').Append(publisher);
        if (!string.IsNullOrWhiteSpace(moniker))
            sb.Append(' ').Append(moniker);
        foreach (var tag in tags)
            sb.Append(' ').Append(tag);
        foreach (var cmd in commands)
            sb.Append(' ').Append(cmd);
        return sb.ToString().ToLowerInvariant();
    }

    public static string NormalizeSourceName(string? name)
    {
        var normalized = string.IsNullOrWhiteSpace(name) ? "winget-pkgs" : name.Trim().ToLowerInvariant();
        return normalized.Length <= 64 ? normalized : normalized[..64];
    }

    private static string EscapeLikePattern(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    [LoggerMessage(Level = LogLevel.Information, Message = "Upstream index '{SourceName}' unchanged (304 Not Modified)")]
    private static partial void LogIndexNotModified(ILogger logger, string sourceName);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Synced upstream index '{SourceName}' ({PackageCount} packages)")]
    private static partial void LogIndexSynced(ILogger logger, string sourceName, int packageCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to sync upstream index '{SourceName}'")]
    private static partial void LogIndexSyncFailed(ILogger logger, Exception exception, string sourceName);
}

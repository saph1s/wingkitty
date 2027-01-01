using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Packages;

namespace WingKitty.Core.Features.Watchers;

public sealed record ReleaseAssetInfo(
    string Name,
    string DownloadUrl,
    long? SizeBytes,
    string? ContentType,
    string? ApiUrl = null);

public sealed record UpstreamReleaseInfo(
    string TagName,
    string NormalizedVersion,
    string? Name,
    bool IsPrerelease,
    DateTimeOffset? PublishedAt,
    IReadOnlyList<ReleaseAssetInfo> Assets);

public sealed record WatcherDto(
    Guid Id,
    Guid PackageId,
    string FeedSlug,
    string PackageIdentifier,
    UpstreamKind Provider,
    string SourceUrl,
    string? AssetRegex,
    bool HasSecret,
    string CronExpression,
    bool AutoPublish,
    string? LastSeenVersion,
    DateTimeOffset? LastCheckedAt,
    bool Enabled);

public sealed record SaveWatcherCommand(
    string PackageIdentifier,
    UpstreamKind Provider,
    string SourceUrl,
    string? AssetRegex,
    string? SecretToken,
    bool ClearSecret,
    string CronExpression,
    bool AutoPublish,
    bool Enabled);

public sealed record TestWatcherRegexCommand(
    UpstreamKind Provider,
    string SourceUrl,
    string? AssetRegex,
    string? SecretToken = null,
    Guid? WatcherId = null,
    int MaxReleases = 5);

public sealed record WatcherMatchedAssetDto(
    string Name,
    string DownloadUrl,
    long? SizeBytes,
    bool Matched);

public sealed record WatcherReleasePreviewDto(
    string TagName,
    string Version,
    bool IsPrerelease,
    DateTimeOffset? PublishedAt,
    IReadOnlyList<WatcherMatchedAssetDto> Assets);

public sealed record TestWatcherRegexResultDto(
    string SourceUrl,
    string? AssetRegex,
    int TotalReleases,
    int TotalMatchedAssets,
    IReadOnlyList<WatcherReleasePreviewDto> Releases);

public sealed record WatcherRunResultDto(
    Guid WatcherId,
    string PackageIdentifier,
    bool NewVersionDetected,
    string? DetectedVersion,
    int MatchedAssetCount,
    PackageVersionDetailDto? ImportedVersion,
    string? Message);

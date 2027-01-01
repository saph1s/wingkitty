using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Packages;

namespace WingKitty.Core.Features.Upstream;

public sealed record UpstreamIndexRecord(
    string PackageIdentifier,
    string Name,
    string Publisher,
    string? Moniker,
    string? LatestVersion,
    IReadOnlyList<string> Versions,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Commands);

public sealed record UpstreamPackageSummaryDto(
    string SourceName,
    string PackageIdentifier,
    string Name,
    string Publisher,
    string? Moniker,
    string? LatestVersion,
    string[] Tags,
    string[] Commands,
    DateTimeOffset SyncedAt);

public sealed record UpstreamPackagePageDto(
    IReadOnlyList<UpstreamPackageSummaryDto> Items,
    int TotalCount,
    int Page,
    int PageSize,
    UpstreamSyncStatusDto? SyncStatus);

public sealed record UpstreamPackageDetailDto(
    string SourceName,
    string PackageIdentifier,
    string Name,
    string Publisher,
    string? Moniker,
    string? LatestVersion,
    string[] Versions,
    string[] Tags,
    string[] Commands,
    DateTimeOffset SyncedAt);

public sealed record UpstreamSyncStatusDto(
    string SourceName,
    string SourceUrl,
    bool Enabled,
    bool AirGapBlocked,
    DateTimeOffset? LastAttemptedAt,
    DateTimeOffset? LastSucceededAt,
    int PackageCount,
    string? LastError);

public sealed record UpstreamSyncResultDto(
    bool SkippedNotModified,
    int PackageCount,
    DateTimeOffset SyncedAt,
    string? ETag);

public sealed record MirrorImportCommand(
    string PackageIdentifier,
    string? Version = null,
    bool? RehostBinaries = null,
    bool PublishImmediately = true);

public sealed record MirrorImportResultDto(
    PackageVersionDetailDto Version,
    UpstreamKind UpstreamKind,
    string UpstreamRef,
    int RehostedInstallerCount,
    int ExternalInstallerCount,
    int ManifestFileCount);

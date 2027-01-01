using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Protocol.Models;

namespace WingKitty.Core.Features.Packages;

public sealed record PackageListItemDto(
    Guid Id,
    string PackageIdentifier,
    string DefaultName,
    string DefaultPublisher,
    string? LatestVersion,
    PackageVersionStatus? LatestStatus,
    int VersionCount,
    long TotalDownloads,
    string[] Tags,
    DateTimeOffset UpdatedAt);

public sealed record PackageListPageDto(
    IReadOnlyList<PackageListItemDto> Items,
    int TotalCount,
    int Page,
    int PageSize);

public sealed record InstallerDetailDto(
    Guid Id,
    string? InstallerIdentifier,
    string Architecture,
    string InstallerType,
    string? NestedInstallerType,
    string? Scope,
    string? InstallerLocale,
    string? BlobSha256,
    string InstallerSha256,
    long? SizeBytes,
    string? OriginalFileName,
    string? ExternalUrl,
    string? ProductCode,
    string? UpgradeCode,
    string? PackageFamilyName,
    InstallerSwitchesRecord? Switches,
    IReadOnlyList<InstallerArpEntryRecord>? ArpEntries,
    IReadOnlyList<InstallerExpectedReturnCodeRecord>? ExpectedReturnCodes,
    ScanStatus ScanStatus,
    InstallerAuthenticodeRecord? Authenticode = null,
    LinkHealthStatus LinkHealthStatus = LinkHealthStatus.Unknown,
    DateTimeOffset? LastCheckedAt = null);

public sealed record VersionSummaryDto(
    Guid Id,
    string Version,
    string? Channel,
    PackageVersionStatus Status,
    string? QuarantineReason,
    string DefaultLocale,
    string[] Tags,
    string[] Monikers,
    string[] Commands,
    bool IsPinned,
    Guid? CreatedByUserId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? PublishedAt,
    int InstallerCount);

public sealed record PackageDetailDto(
    Guid Id,
    Guid FeedId,
    string FeedSlug,
    string PackageIdentifier,
    string DefaultName,
    string DefaultPublisher,
    string? ShortDescription,
    string? License,
    long TotalDownloads,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<VersionSummaryDto> Versions);

public sealed record PackageVersionDetailDto(
    Guid Id,
    string PackageIdentifier,
    string Version,
    string? Channel,
    PackageVersionStatus Status,
    string? QuarantineReason,
    string DefaultLocale,
    string[] Tags,
    string[] Monikers,
    string[] Commands,
    bool IsPinned,
    Guid? CreatedByUserId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? PublishedAt,
    ManifestVersion Manifest,
    IReadOnlyList<InstallerDetailDto> Installers);

public sealed record PublishInstallerInput(
    string Architecture,
    string InstallerType,
    string? BlobSha256,
    string? ExternalUrl,
    string? InstallerSha256,
    string? Scope,
    string? InstallerLocale,
    string? NestedInstallerType,
    IReadOnlyList<NestedInstallerFile>? NestedInstallerFiles,
    string? ProductCode,
    string? UpgradeCode,
    string? PackageFamilyName,
    InstallerSwitches? Switches,
    IReadOnlyList<AppsAndFeaturesEntry>? ArpEntries,
    IReadOnlyList<ExpectedReturnCode>? ExpectedReturnCodes,
    InstallerDependencies? Dependencies,
    IReadOnlyList<string>? Commands,
    string? UpgradeBehavior,
    string? ElevationRequirement);

public sealed record PublishPackageVersionCommand(
    string PackageIdentifier,
    string PackageVersion,
    string PackageName,
    string Publisher,
    string License,
    string ShortDescription,
    string? Description,
    string? PackageLocale,
    string? Moniker,
    string? Channel,
    string? PackageUrl,
    string? PublisherUrl,
    string? LicenseUrl,
    string? ReleaseNotes,
    IReadOnlyList<string>? Tags,
    IReadOnlyList<PublishInstallerInput> Installers,
    bool PublishImmediately);

public sealed record ChangeVersionStatusCommand(
    string PackageIdentifier,
    string Version,
    PackageVersionStatus TargetStatus,
    string? Comment,
    Guid ActorUserId,
    bool CanQuarantine = false);

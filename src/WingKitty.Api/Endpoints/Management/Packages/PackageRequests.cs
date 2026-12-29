using System.ComponentModel.DataAnnotations;
using WingKitty.Core.Data.Enums;
using WingKitty.Protocol.Models;

namespace WingKitty.Api.Endpoints.Management.Packages;

public sealed record PublishInstallerRequest(
    [property: Required, StringLength(32, MinimumLength = 2)]
    string Architecture,
    [property: Required, StringLength(32, MinimumLength = 2)]
    string InstallerType,
    [property: StringLength(64)] string? BlobSha256 = null,
    [property: StringLength(2048)] string? ExternalUrl = null,
    [property: StringLength(64)] string? InstallerSha256 = null,
    [property: StringLength(32)] string? Scope = null,
    [property: StringLength(20)] string? InstallerLocale = null,
    [property: StringLength(32)] string? NestedInstallerType = null,
    IReadOnlyList<NestedInstallerFile>? NestedInstallerFiles = null,
    [property: StringLength(255)] string? ProductCode = null,
    [property: StringLength(255)] string? UpgradeCode = null,
    [property: StringLength(255)] string? PackageFamilyName = null,
    InstallerSwitches? Switches = null,
    IReadOnlyList<AppsAndFeaturesEntry>? ArpEntries = null,
    IReadOnlyList<ExpectedReturnCode>? ExpectedReturnCodes = null,
    InstallerDependencies? Dependencies = null,
    IReadOnlyList<string>? Commands = null,
    [property: StringLength(32)] string? UpgradeBehavior = null,
    [property: StringLength(32)] string? ElevationRequirement = null);

public sealed record PublishPackageRequest(
    [property: Required, StringLength(128, MinimumLength = 3)]
    string PackageIdentifier,
    [property: Required, StringLength(128, MinimumLength = 1)]
    string PackageVersion,
    [property: Required, StringLength(256, MinimumLength = 1)]
    string PackageName,
    [property: Required, StringLength(256, MinimumLength = 1)]
    string Publisher,
    [property: Required, StringLength(256, MinimumLength = 1)]
    string License,
    [property: Required, StringLength(512, MinimumLength = 1)]
    string ShortDescription,
    string? Description = null,
    [property: StringLength(20)] string? PackageLocale = "en-US",
    [property: StringLength(64)] string? Moniker = null,
    [property: StringLength(32)] string? Channel = null,
    [property: StringLength(2048)] string? PackageUrl = null,
    [property: StringLength(2048)] string? PublisherUrl = null,
    [property: StringLength(2048)] string? LicenseUrl = null,
    string? ReleaseNotes = null,
    IReadOnlyList<string>? Tags = null,
    [property: Required, MinLength(1)] IReadOnlyList<PublishInstallerRequest>? Installers = null,
    bool PublishImmediately = true);

public sealed record YamlFilePayload(
    [property: Required, StringLength(256, MinimumLength = 1)]
    string FileName,
    [property: Required] string Content);

public sealed record ImportYamlPackageRequest(
    [property: Required, MinLength(1)] IReadOnlyList<YamlFilePayload> Files,
    Dictionary<int, string>? InstallerBlobBindings = null,
    bool PublishImmediately = true);

public sealed record ChangeVersionStatusRequest(
    PackageVersionStatus TargetStatus,
    [property: StringLength(2000)] string? Comment = null);

public sealed record RejectVersionRequest(
    [property: Required, StringLength(2000, MinimumLength = 3)]
    string Comment);

public sealed record PromotePackageRequest(
    [property: Required, StringLength(64, MinimumLength = 2)]
    string TargetFeedSlug,
    [property: StringLength(2000)] string? Comment = null);

public sealed record SetVersionPinnedRequest(bool IsPinned);

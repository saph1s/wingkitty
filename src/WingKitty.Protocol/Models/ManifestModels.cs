namespace WingKitty.Protocol.Models;

public sealed record PackageManifestResponse
{
    public PackageManifestData? Data { get; init; }
    public string? ContinuationToken { get; init; }
    public IReadOnlyList<string>? UnsupportedQueryParameters { get; init; }
    public IReadOnlyList<string>? RequiredQueryParameters { get; init; }
}

public sealed record PackageManifestData
{
    public required string PackageIdentifier { get; init; }
    public IReadOnlyList<ManifestVersion>? Versions { get; init; }
}

public sealed record ManifestVersion
{
    public required string PackageVersion { get; init; }
    public required DefaultLocaleManifest DefaultLocale { get; init; }
    public string? Channel { get; init; }
    public IReadOnlyList<OptionalLocaleManifest>? Locales { get; init; }
    public IReadOnlyList<InstallerManifest>? Installers { get; init; }
}

public record OptionalLocaleManifest
{
    public required string PackageLocale { get; init; }
    public string? Publisher { get; init; }
    public string? PublisherUrl { get; init; }
    public string? PublisherSupportUrl { get; init; }
    public string? PrivacyUrl { get; init; }
    public string? Author { get; init; }
    public string? PackageName { get; init; }
    public string? PackageUrl { get; init; }
    public string? License { get; init; }
    public string? LicenseUrl { get; init; }
    public string? Copyright { get; init; }
    public string? CopyrightUrl { get; init; }
    public string? ShortDescription { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
    public string? ReleaseNotes { get; init; }
    public string? ReleaseNotesUrl { get; init; }
    public IReadOnlyList<PackageAgreement>? Agreements { get; init; }
    public string? PurchaseUrl { get; init; }
    public string? InstallationNotes { get; init; }
    public IReadOnlyList<PackageDocumentation>? Documentations { get; init; }
    public IReadOnlyList<PackageIcon>? Icons { get; init; }
}

public sealed record DefaultLocaleManifest : OptionalLocaleManifest
{
    public string? Moniker { get; init; }
}

public sealed record PackageAgreement
{
    public string? AgreementLabel { get; init; }
    public string? Agreement { get; init; }
    public string? AgreementUrl { get; init; }
}

public sealed record PackageDocumentation
{
    public string? DocumentLabel { get; init; }
    public string? DocumentUrl { get; init; }
}

public sealed record PackageIcon
{
    public required string IconUrl { get; init; }
    public required string IconFileType { get; init; }
    public string? IconResolution { get; init; }
    public string? IconTheme { get; init; }
    public string? IconSha256 { get; init; }
}

public sealed record InstallerManifest
{
    public string? InstallerIdentifier { get; init; }
    public string? InstallerSha256 { get; init; }
    public string? InstallerUrl { get; init; }
    public required string Architecture { get; init; }
    public string? InstallerLocale { get; init; }
    public IReadOnlyList<string>? Platform { get; init; }
    public string? MinimumOSVersion { get; init; }
    public required string InstallerType { get; init; }
    public string? Scope { get; init; }
    public string? SignatureSha256 { get; init; }
    public IReadOnlyList<string>? InstallModes { get; init; }
    public InstallerSwitches? InstallerSwitches { get; init; }
    public IReadOnlyList<long>? InstallerSuccessCodes { get; init; }
    public IReadOnlyList<ExpectedReturnCode>? ExpectedReturnCodes { get; init; }
    public string? UpgradeBehavior { get; init; }
    public IReadOnlyList<string>? Commands { get; init; }
    public IReadOnlyList<string>? Protocols { get; init; }
    public IReadOnlyList<string>? FileExtensions { get; init; }
    public InstallerDependencies? Dependencies { get; init; }
    public string? PackageFamilyName { get; init; }
    public string? ProductCode { get; init; }
    public IReadOnlyList<string>? Capabilities { get; init; }
    public IReadOnlyList<string>? RestrictedCapabilities { get; init; }
    public string? MSStoreProductIdentifier { get; init; }
    public bool? InstallerAbortsTerminal { get; init; }
    public string? ReleaseDate { get; init; }
    public bool? InstallLocationRequired { get; init; }
    public bool? RequireExplicitUpgrade { get; init; }
    public string? ElevationRequirement { get; init; }
    public IReadOnlyList<string>? UnsupportedOSArchitectures { get; init; }
    public IReadOnlyList<AppsAndFeaturesEntry>? AppsAndFeaturesEntries { get; init; }
    public InstallerMarkets? Markets { get; init; }
    public string? NestedInstallerType { get; init; }
    public IReadOnlyList<NestedInstallerFile>? NestedInstallerFiles { get; init; }
    public bool? DisplayInstallWarnings { get; init; }
    public IReadOnlyList<string>? UnsupportedArguments { get; init; }
    public InstallationMetadata? InstallationMetadata { get; init; }
    public bool? DownloadCommandProhibited { get; init; }
    public string? RepairBehavior { get; init; }
    public bool? ArchiveBinariesDependOnPath { get; init; }
    public InstallerAuthentication? Authentication { get; init; }
}

public sealed record InstallerSwitches
{
    public string? Silent { get; init; }
    public string? SilentWithProgress { get; init; }
    public string? Interactive { get; init; }
    public string? InstallLocation { get; init; }
    public string? Log { get; init; }
    public string? Upgrade { get; init; }
    public string? Custom { get; init; }
    public string? Repair { get; init; }
}

public sealed record ExpectedReturnCode
{
    public required long InstallerReturnCode { get; init; }
    public required string ReturnResponse { get; init; }
    public string? ReturnResponseUrl { get; init; }
}

public sealed record InstallerDependencies
{
    public IReadOnlyList<string>? WindowsFeatures { get; init; }
    public IReadOnlyList<string>? WindowsLibraries { get; init; }
    public IReadOnlyList<PackageDependency>? PackageDependencies { get; init; }
    public IReadOnlyList<string>? ExternalDependencies { get; init; }
}

public sealed record PackageDependency
{
    public required string PackageIdentifier { get; init; }
    public string? MinimumVersion { get; init; }
}

public sealed record AppsAndFeaturesEntry
{
    public string? DisplayName { get; init; }
    public string? Publisher { get; init; }
    public string? DisplayVersion { get; init; }
    public string? ProductCode { get; init; }
    public string? UpgradeCode { get; init; }
    public string? InstallerType { get; init; }
}

public sealed record InstallerMarkets
{
    public IReadOnlyList<string>? AllowedMarkets { get; init; }
    public IReadOnlyList<string>? ExcludedMarkets { get; init; }
}

public sealed record NestedInstallerFile
{
    public required string RelativeFilePath { get; init; }
    public string? PortableCommandAlias { get; init; }
}

public sealed record InstallationMetadata
{
    public string? DefaultInstallLocation { get; init; }
    public IReadOnlyList<InstallationMetadataFile>? Files { get; init; }
}

public sealed record InstallationMetadataFile
{
    public required string RelativeFilePath { get; init; }
    public string? FileSha256 { get; init; }
    public string? FileType { get; init; }
    public string? InvocationParameter { get; init; }
    public string? DisplayName { get; init; }
}

public sealed record InstallerAuthentication
{
    public required string AuthenticationType { get; init; }
    public MicrosoftEntraIdAuthenticationInfo? MicrosoftEntraIdAuthenticationInfo { get; init; }
}

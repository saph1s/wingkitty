using WingKitty.Protocol.Models;

namespace WingKitty.Core.Features.Overlays;

/// <summary>
/// Declarative corporate patch stored in <c>Package.CorporateOverlayJson</c> and automatically
/// applied whenever a package version is published, imported from YAML, mirrored from upstream,
/// or ingested by a release watcher.
/// </summary>
public sealed record CorporateOverlaySpec
{
    public IReadOnlyList<string>? AllowedArchitectures { get; init; }
    public IReadOnlyList<string>? ExcludedArchitectures { get; init; }
    public IReadOnlyList<string>? AllowedInstallerTypes { get; init; }
    public IReadOnlyList<string>? ExcludedInstallerTypes { get; init; }
    public IReadOnlyList<string>? AllowedLocales { get; init; }

    public string? ScopeOverride { get; init; }
    public string? UpgradeBehaviorOverride { get; init; }
    public string? ElevationRequirementOverride { get; init; }
    public bool? RequireExplicitUpgradeOverride { get; init; }

    public string? ChannelOverride { get; init; }
    public string? MonikerOverride { get; init; }
    public string? InstallationNotesOverride { get; init; }

    public InstallerSwitches? SwitchOverrides { get; init; }

    /// <summary>
    /// When <see langword="true"/>, <see cref="SwitchOverrides"/>.<c>Custom</c> is appended to
    /// an installer's existing custom switch instead of replacing it.
    /// </summary>
    public bool AppendCustomSwitch { get; init; }

    public IReadOnlyList<ExpectedReturnCode>? ExpectedReturnCodesOverride { get; init; }

    /// <summary>
    /// When <see langword="true"/>, replaces each installer's expected return codes entirely
    /// instead of merging by <see cref="ExpectedReturnCode.InstallerReturnCode"/>.
    /// </summary>
    public bool ReplaceExpectedReturnCodes { get; init; }

    public IReadOnlyList<string>? AdditionalTags { get; init; }
    public IReadOnlyList<string>? AdditionalCommands { get; init; }
}

public sealed record CorporateOverlayApplyResult(
    ManifestVersion Manifest,
    int OriginalInstallerCount,
    int RemovedInstallerCount,
    IReadOnlyList<string> AppliedRules);

public sealed record CorporateOverlayDto(
    Guid PackageId,
    string FeedSlug,
    string PackageIdentifier,
    CorporateOverlaySpec? Overlay,
    DateTimeOffset UpdatedAt);

public sealed record CorporateOverlayPreviewResult(
    string PackageIdentifier,
    string Version,
    ManifestVersion OriginalManifest,
    ManifestVersion PatchedManifest,
    int OriginalInstallerCount,
    int RemovedInstallerCount,
    IReadOnlyList<string> AppliedRules);

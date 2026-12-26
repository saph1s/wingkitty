using WingKitty.Protocol.Models;

namespace WingKitty.Protocol;

/// <summary>
/// Downgrades canonical v1.12 package manifests and source information payloads
/// to match older <c>winget.exe</c> REST client schema versions (v1.4–v1.10),
/// preventing strict C++ client deserialization failures on newer properties.
/// </summary>
public static class ManifestVersionDowngrader
{
    public static SourceInformation DowngradeInformation(SourceInformation info, WinGetApiVersion targetVersion)
    {
        if (targetVersion >= WinGetApiVersion.V1Dot7)
            return info;

        return info with
        {
            Authentication = null,
        };
    }

    public static PackageManifestData DowngradeManifest(PackageManifestData manifest, WinGetApiVersion targetVersion)
    {
        if (manifest.Versions is null)
            return manifest;

        var downgradedVersions = manifest.Versions
            .Select(v => DowngradeVersion(v, targetVersion))
            .Where(v => v is not null)
            .Select(v => v!)
            .ToArray();

        return manifest with
        {
            Versions = downgradedVersions.Length > 0 ? downgradedVersions : null,
        };
    }

    private static ManifestVersion? DowngradeVersion(ManifestVersion version, WinGetApiVersion target)
    {
        var defaultLocale = DowngradeDefaultLocale(version.DefaultLocale, target);
        var locales = version.Locales?.Select(l => DowngradeLocale(l, target)).ToArray();
        var hadInstallers = version.Installers is { Count: > 0 };
        var installers = version.Installers?
            .Where(i => IsInstallerSupportedInVersion(i, target))
            .Select(i => DowngradeInstaller(i, target))
            .ToArray();

        if (hadInstallers && installers is not { Length: > 0 })
            return null;

        return version with
        {
            DefaultLocale = defaultLocale,
            Locales = locales is { Length: > 0 } ? locales : null,
            Installers = installers is { Length: > 0 } ? installers : null,
        };
    }

    private static bool IsInstallerSupportedInVersion(InstallerManifest installer, WinGetApiVersion target) =>
        target >= WinGetApiVersion.V1Dot12 ||
        (!string.Equals(installer.InstallerType, "font", StringComparison.OrdinalIgnoreCase) &&
         !string.Equals(installer.NestedInstallerType, "font", StringComparison.OrdinalIgnoreCase));

    private static DefaultLocaleManifest
        DowngradeDefaultLocale(DefaultLocaleManifest locale, WinGetApiVersion target) =>
        locale with
        {
            Tags = NormalizeList(locale.Tags),
            Agreements = NormalizeList(locale.Agreements),
            Documentations = NormalizeList(locale.Documentations),
            Icons = target >= WinGetApiVersion.V1Dot5 ? NormalizeList(locale.Icons) : null,
        };

    private static OptionalLocaleManifest DowngradeLocale(OptionalLocaleManifest locale, WinGetApiVersion target) =>
        locale with
        {
            Tags = NormalizeList(locale.Tags),
            Agreements = NormalizeList(locale.Agreements),
            Documentations = NormalizeList(locale.Documentations),
            Icons = target >= WinGetApiVersion.V1Dot5 ? NormalizeList(locale.Icons) : null,
        };

    private static InstallerManifest DowngradeInstaller(InstallerManifest installer, WinGetApiVersion target)
    {
        var switches = installer.InstallerSwitches;
        if (switches is not null && target < WinGetApiVersion.V1Dot9)
            switches = switches with { Repair = null };

        return installer with
        {
            Platform = NormalizeList(installer.Platform),
            InstallModes = NormalizeList(installer.InstallModes),
            InstallerSwitches = switches,
            InstallerSuccessCodes = NormalizeList(installer.InstallerSuccessCodes),
            ExpectedReturnCodes = NormalizeList(installer.ExpectedReturnCodes),
            Commands = NormalizeList(installer.Commands),
            Protocols = NormalizeList(installer.Protocols),
            FileExtensions = NormalizeList(installer.FileExtensions),
            Capabilities = NormalizeList(installer.Capabilities),
            RestrictedCapabilities = NormalizeList(installer.RestrictedCapabilities),
            UnsupportedOSArchitectures = NormalizeList(installer.UnsupportedOSArchitectures),
            AppsAndFeaturesEntries = NormalizeList(installer.AppsAndFeaturesEntries),
            NestedInstallerFiles = NormalizeList(installer.NestedInstallerFiles),
            UnsupportedArguments = NormalizeList(installer.UnsupportedArguments),
            DownloadCommandProhibited = target >= WinGetApiVersion.V1Dot7 ? installer.DownloadCommandProhibited : null,
            RepairBehavior = target >= WinGetApiVersion.V1Dot9 ? installer.RepairBehavior : null,
            ArchiveBinariesDependOnPath =
            target >= WinGetApiVersion.V1Dot10 ? installer.ArchiveBinariesDependOnPath : null,
            Authentication = target >= WinGetApiVersion.V1Dot10 ? installer.Authentication : null,
        };
    }

    private static IReadOnlyList<T>? NormalizeList<T>(IReadOnlyList<T>? list) =>
        list is { Count: > 0 } ? list : null;
}

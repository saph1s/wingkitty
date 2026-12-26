using System.Globalization;
using WingKitty.Protocol.Models;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace WingKitty.Protocol.Yaml;

public sealed record YamlManifestFileInput(string FileName, string Content);

public sealed record ParsedWinGetManifest(
    string PackageIdentifier,
    ManifestVersion Version);

public sealed class ManifestParseException(string message) : Exception(message);

/// <summary>
/// Parses official <c>microsoft/winget-pkgs</c> YAML manifests (both <c>singleton</c> and
/// multi-file <c>version</c> + <c>defaultLocale</c> + <c>locale</c> + <c>installer</c>)
/// into WingKitty's canonical v1.12 <see cref="ParsedWinGetManifest"/> representation.
/// </summary>
public static class WinGetYamlManifestParser
{
    private const int MaxManifestFiles = 20;
    private const int MaxYamlFileChars = 512 * 1024;
    private const int MaxYamlEvents = 15_000;
    private const int MaxYamlDepth = 32;
    private const int MaxYamlAliases = 32;

    public static ParsedWinGetManifest Parse(IReadOnlyList<YamlManifestFileInput> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0)
            throw new ManifestParseException("At least one YAML manifest file is required.");

        if (files.Count > MaxManifestFiles)
        {
            throw new ManifestParseException(
                $"Too many manifest files ({files.Count}); maximum allowed is {MaxManifestFiles}.");
        }

        var docs = new List<(string FileName, YamlMappingNode Root, string ManifestType)>();
        foreach (var file in files)
        {
            if (string.IsNullOrWhiteSpace(file.Content))
                throw new ManifestParseException($"Manifest file '{file.FileName}' is empty.");

            if (file.Content.Length > MaxYamlFileChars)
            {
                throw new ManifestParseException(
                    $"Manifest file '{file.FileName}' exceeds maximum allowed size of {MaxYamlFileChars} characters.");
            }

            ValidateYamlSafety(file.FileName, file.Content);

            var yaml = new YamlStream();
            try
            {
                using var reader = new StringReader(file.Content);
                yaml.Load(reader);
            }
            catch (Exception ex)
            {
                throw new ManifestParseException($"Invalid YAML syntax in '{file.FileName}': {ex.Message}");
            }

            if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode is not YamlMappingNode root)
            {
                throw new ManifestParseException(
                    $"Manifest file '{file.FileName}' must contain a YAML mapping object.");
            }

            var manifestType = GetString(root, "ManifestType")?.ToLowerInvariant() ?? "singleton";
            docs.Add((file.FileName, root, manifestType));
        }

        var singleton = docs.FirstOrDefault(d => d.ManifestType == "singleton");
        if (singleton.Root is not null)
            return ParseSingleton(singleton.Root);

        return ParseMultiFile(docs);
    }

    private static ParsedWinGetManifest ParseSingleton(YamlMappingNode root)
    {
        var packageId = RequireString(root, "PackageIdentifier");
        var packageVersion = RequireString(root, "PackageVersion");
        var defaultLocale = ParseDefaultLocale(root, requireMandatoryFields: true);
        var installers = ParseInstallers(root);
        var channel = GetString(root, "Channel");

        var version = new ManifestVersion
        {
            PackageVersion = packageVersion,
            DefaultLocale = defaultLocale,
            Channel = channel,
            Locales = null,
            Installers = installers,
        };

        return new ParsedWinGetManifest(packageId, version);
    }

    private static ParsedWinGetManifest ParseMultiFile(
        List<(string FileName, YamlMappingNode Root, string ManifestType)> docs)
    {
        var versionDoc = docs.FirstOrDefault(d => d.ManifestType == "version").Root;
        var defaultLocaleDoc = docs.FirstOrDefault(d => d.ManifestType == "defaultlocale").Root;
        var installerDoc = docs.FirstOrDefault(d => d.ManifestType == "installer").Root;
        var extraLocaleDocs = docs.Where(d => d.ManifestType == "locale").Select(d => d.Root).ToList();

        if (defaultLocaleDoc is null)
            throw new ManifestParseException("Multi-file manifest is missing a 'defaultLocale' YAML file.");

        if (installerDoc is null)
            throw new ManifestParseException("Multi-file manifest is missing an 'installer' YAML file.");

        var primaryDoc = versionDoc ?? defaultLocaleDoc;
        var packageId = RequireString(primaryDoc, "PackageIdentifier");
        var packageVersion = RequireString(primaryDoc, "PackageVersion");

        foreach (var (fileName, root, _) in docs)
        {
            var docId = GetString(root, "PackageIdentifier");
            var docVer = GetString(root, "PackageVersion");
            if (!string.IsNullOrWhiteSpace(docId) &&
                !string.Equals(docId, packageId, StringComparison.OrdinalIgnoreCase))
            {
                throw new ManifestParseException(
                    $"File '{fileName}' has PackageIdentifier '{docId}', expected '{packageId}'.");
            }

            if (!string.IsNullOrWhiteSpace(docVer) &&
                !string.Equals(docVer, packageVersion, StringComparison.OrdinalIgnoreCase))
            {
                throw new ManifestParseException(
                    $"File '{fileName}' has PackageVersion '{docVer}', expected '{packageVersion}'.");
            }
        }

        var defaultLocale = ParseDefaultLocale(defaultLocaleDoc, requireMandatoryFields: true);
        var locales = extraLocaleDocs.Count > 0
            ? extraLocaleDocs.Select(ParseOptionalLocale).ToArray()
            : null;
        var installers = ParseInstallers(installerDoc);
        var channel = GetString(installerDoc, "Channel") ?? GetString(primaryDoc, "Channel");

        var version = new ManifestVersion
        {
            PackageVersion = packageVersion,
            DefaultLocale = defaultLocale,
            Channel = channel,
            Locales = locales,
            Installers = installers,
        };

        return new ParsedWinGetManifest(packageId, version);
    }

    private static DefaultLocaleManifest ParseDefaultLocale(YamlMappingNode node, bool requireMandatoryFields)
    {
        var packageLocale = GetString(node, "PackageLocale") ?? "en-US";
        var publisher = requireMandatoryFields ? RequireString(node, "Publisher") : GetString(node, "Publisher");
        var packageName = requireMandatoryFields ? RequireString(node, "PackageName") : GetString(node, "PackageName");
        var license = requireMandatoryFields ? RequireString(node, "License") : GetString(node, "License");
        var shortDesc = requireMandatoryFields
            ? RequireString(node, "ShortDescription")
            : GetString(node, "ShortDescription");

        return new DefaultLocaleManifest
        {
            PackageLocale = packageLocale,
            Publisher = publisher,
            PublisherUrl = GetString(node, "PublisherUrl"),
            PublisherSupportUrl = GetString(node, "PublisherSupportUrl"),
            PrivacyUrl = GetString(node, "PrivacyUrl"),
            Author = GetString(node, "Author"),
            PackageName = packageName,
            PackageUrl = GetString(node, "PackageUrl"),
            License = license,
            LicenseUrl = GetString(node, "LicenseUrl"),
            Copyright = GetString(node, "Copyright"),
            CopyrightUrl = GetString(node, "CopyrightUrl"),
            ShortDescription = shortDesc,
            Description = GetString(node, "Description"),
            Moniker = GetString(node, "Moniker"),
            Tags = GetStringList(node, "Tags"),
            ReleaseNotes = GetString(node, "ReleaseNotes"),
            ReleaseNotesUrl = GetString(node, "ReleaseNotesUrl"),
            Agreements = ParseAgreements(node),
            PurchaseUrl = GetString(node, "PurchaseUrl"),
            InstallationNotes = GetString(node, "InstallationNotes"),
            Documentations = ParseDocumentations(node),
            Icons = ParseIcons(node),
        };
    }

    private static OptionalLocaleManifest ParseOptionalLocale(YamlMappingNode node) =>
        new()
        {
            PackageLocale = RequireString(node, "PackageLocale"),
            Publisher = GetString(node, "Publisher"),
            PublisherUrl = GetString(node, "PublisherUrl"),
            PublisherSupportUrl = GetString(node, "PublisherSupportUrl"),
            PrivacyUrl = GetString(node, "PrivacyUrl"),
            Author = GetString(node, "Author"),
            PackageName = GetString(node, "PackageName"),
            PackageUrl = GetString(node, "PackageUrl"),
            License = GetString(node, "License"),
            LicenseUrl = GetString(node, "LicenseUrl"),
            Copyright = GetString(node, "Copyright"),
            CopyrightUrl = GetString(node, "CopyrightUrl"),
            ShortDescription = GetString(node, "ShortDescription"),
            Description = GetString(node, "Description"),
            Tags = GetStringList(node, "Tags"),
            ReleaseNotes = GetString(node, "ReleaseNotes"),
            ReleaseNotesUrl = GetString(node, "ReleaseNotesUrl"),
            Agreements = ParseAgreements(node),
            PurchaseUrl = GetString(node, "PurchaseUrl"),
            InstallationNotes = GetString(node, "InstallationNotes"),
            Documentations = ParseDocumentations(node),
            Icons = ParseIcons(node),
        };

    private static InstallerManifest[] ParseInstallers(YamlMappingNode root)
    {
        if (!TryGetSequence(root, "Installers", out var installerSeq) || installerSeq.Children.Count == 0)
            throw new ManifestParseException("Manifest must define at least one entry under 'Installers'.");

        // Top-level inherited defaults per WinGet installer manifest specification
        var rootLocale = GetString(root, "InstallerLocale");
        var rootPlatform = GetStringList(root, "Platform");
        var rootMinOs = GetString(root, "MinimumOSVersion");
        var rootInstallerType = GetString(root, "InstallerType");
        var rootNestedType = GetString(root, "NestedInstallerType");
        var rootNestedFiles = ParseNestedInstallerFiles(root);
        var rootScope = GetString(root, "Scope");
        var rootInstallModes = GetStringList(root, "InstallModes");
        var rootSwitches = ParseSwitches(root);
        var rootSuccessCodes = GetLongList(root, "InstallerSuccessCodes");
        var rootExpectedReturnCodes = ParseExpectedReturnCodes(root);
        var rootUpgradeBehavior = GetString(root, "UpgradeBehavior");
        var rootCommands = GetStringList(root, "Commands");
        var rootProtocols = GetStringList(root, "Protocols");
        var rootFileExtensions = GetStringList(root, "FileExtensions");
        var rootDependencies = ParseDependencies(root);
        var rootPackageFamilyName = GetString(root, "PackageFamilyName");
        var rootProductCode = GetString(root, "ProductCode");
        var rootCapabilities = GetStringList(root, "Capabilities");
        var rootRestrictedCapabilities = GetStringList(root, "RestrictedCapabilities");
        var rootAbortsTerminal = GetBool(root, "InstallerAbortsTerminal");
        var rootReleaseDate = GetString(root, "ReleaseDate");
        var rootInstallLocationReq = GetBool(root, "InstallLocationRequired");
        var rootRequireExplicitUpgrade = GetBool(root, "RequireExplicitUpgrade");
        var rootElevation = GetString(root, "ElevationRequirement");
        var rootUnsupportedOsArch = GetStringList(root, "UnsupportedOSArchitectures");
        var rootArp = ParseArpEntries(root);
        var rootMarkets = ParseMarkets(root);
        var rootDisplayWarnings = GetBool(root, "DisplayInstallWarnings");
        var rootUnsupportedArgs = GetStringList(root, "UnsupportedArguments");
        var rootInstallMeta = ParseInstallationMetadata(root);
        var rootDownloadProhibited = GetBool(root, "DownloadCommandProhibited");
        var rootRepairBehavior = GetString(root, "RepairBehavior");
        var rootArchivePath = GetBool(root, "ArchiveBinariesDependOnPath");

        var result = new List<InstallerManifest>(installerSeq.Children.Count);
        foreach (var child in installerSeq.Children)
        {
            if (child is not YamlMappingNode item)
                throw new ManifestParseException("Each item in 'Installers' must be a YAML mapping.");

            var arch = RequireString(item, "Architecture");
            var installerType = GetString(item, "InstallerType") ?? rootInstallerType;
            if (string.IsNullOrWhiteSpace(installerType))
                throw new ManifestParseException("Installer is missing required 'InstallerType'.");

            var itemSwitches = ParseSwitches(item);
            var mergedSwitches = MergeSwitches(rootSwitches, itemSwitches);

            result.Add(new InstallerManifest
            {
                InstallerIdentifier = GetString(item, "InstallerIdentifier"),
                Architecture = arch,
                InstallerType = installerType,
                NestedInstallerType = GetString(item, "NestedInstallerType") ?? rootNestedType,
                NestedInstallerFiles = ParseNestedInstallerFiles(item) ?? rootNestedFiles,
                InstallerUrl = GetString(item, "InstallerUrl"),
                InstallerSha256 = GetString(item, "InstallerSha256")?.ToLowerInvariant(),
                SignatureSha256 = GetString(item, "SignatureSha256")?.ToLowerInvariant(),
                InstallerLocale = GetString(item, "InstallerLocale") ?? rootLocale,
                Platform = GetStringList(item, "Platform") ?? rootPlatform,
                MinimumOSVersion = GetString(item, "MinimumOSVersion") ?? rootMinOs,
                Scope = GetString(item, "Scope") ?? rootScope,
                InstallModes = GetStringList(item, "InstallModes") ?? rootInstallModes,
                InstallerSwitches = mergedSwitches,
                InstallerSuccessCodes = GetLongList(item, "InstallerSuccessCodes") ?? rootSuccessCodes,
                ExpectedReturnCodes = ParseExpectedReturnCodes(item) ?? rootExpectedReturnCodes,
                UpgradeBehavior = GetString(item, "UpgradeBehavior") ?? rootUpgradeBehavior,
                Commands = GetStringList(item, "Commands") ?? rootCommands,
                Protocols = GetStringList(item, "Protocols") ?? rootProtocols,
                FileExtensions = GetStringList(item, "FileExtensions") ?? rootFileExtensions,
                Dependencies = ParseDependencies(item) ?? rootDependencies,
                PackageFamilyName = GetString(item, "PackageFamilyName") ?? rootPackageFamilyName,
                ProductCode = GetString(item, "ProductCode") ?? rootProductCode,
                Capabilities = GetStringList(item, "Capabilities") ?? rootCapabilities,
                RestrictedCapabilities = GetStringList(item, "RestrictedCapabilities") ?? rootRestrictedCapabilities,
                MSStoreProductIdentifier = GetString(item, "MSStoreProductIdentifier"),
                InstallerAbortsTerminal = GetBool(item, "InstallerAbortsTerminal") ?? rootAbortsTerminal,
                ReleaseDate = GetString(item, "ReleaseDate") ?? rootReleaseDate,
                InstallLocationRequired = GetBool(item, "InstallLocationRequired") ?? rootInstallLocationReq,
                RequireExplicitUpgrade = GetBool(item, "RequireExplicitUpgrade") ?? rootRequireExplicitUpgrade,
                ElevationRequirement = GetString(item, "ElevationRequirement") ?? rootElevation,
                UnsupportedOSArchitectures = GetStringList(item, "UnsupportedOSArchitectures") ?? rootUnsupportedOsArch,
                AppsAndFeaturesEntries = ParseArpEntries(item) ?? rootArp,
                Markets = ParseMarkets(item) ?? rootMarkets,
                DisplayInstallWarnings = GetBool(item, "DisplayInstallWarnings") ?? rootDisplayWarnings,
                UnsupportedArguments = GetStringList(item, "UnsupportedArguments") ?? rootUnsupportedArgs,
                InstallationMetadata = ParseInstallationMetadata(item) ?? rootInstallMeta,
                DownloadCommandProhibited = GetBool(item, "DownloadCommandProhibited") ?? rootDownloadProhibited,
                RepairBehavior = GetString(item, "RepairBehavior") ?? rootRepairBehavior,
                ArchiveBinariesDependOnPath = GetBool(item, "ArchiveBinariesDependOnPath") ?? rootArchivePath,
            });
        }

        return [.. result];
    }

    private static InstallerSwitches? MergeSwitches(InstallerSwitches? root, InstallerSwitches? item)
    {
        if (root is null)
            return item;

        if (item is null)
            return root;

        return new InstallerSwitches
        {
            Silent = item.Silent ?? root.Silent,
            SilentWithProgress = item.SilentWithProgress ?? root.SilentWithProgress,
            Interactive = item.Interactive ?? root.Interactive,
            InstallLocation = item.InstallLocation ?? root.InstallLocation,
            Log = item.Log ?? root.Log,
            Upgrade = item.Upgrade ?? root.Upgrade,
            Custom = item.Custom ?? root.Custom,
            Repair = item.Repair ?? root.Repair,
        };
    }

    private static InstallerSwitches? ParseSwitches(YamlMappingNode node)
    {
        if (!TryGetMapping(node, "InstallerSwitches", out var sw))
            return null;

        var parsed = new InstallerSwitches
        {
            Silent = GetString(sw, "Silent"),
            SilentWithProgress = GetString(sw, "SilentWithProgress"),
            Interactive = GetString(sw, "Interactive"),
            InstallLocation = GetString(sw, "InstallLocation"),
            Log = GetString(sw, "Log"),
            Upgrade = GetString(sw, "Upgrade"),
            Custom = GetString(sw, "Custom"),
            Repair = GetString(sw, "Repair"),
        };

        return parsed is
        {
            Silent: null,
            SilentWithProgress: null,
            Interactive: null,
            InstallLocation: null,
            Log: null,
            Upgrade: null,
            Custom: null,
            Repair: null,
        }
            ? null
            : parsed;
    }

    private static ExpectedReturnCode[]? ParseExpectedReturnCodes(YamlMappingNode node)
    {
        if (!TryGetSequence(node, "ExpectedReturnCodes", out var seq) || seq.Children.Count == 0)
            return null;

        var list = new List<ExpectedReturnCode>();
        foreach (var child in seq.Children.OfType<YamlMappingNode>())
        {
            var code = GetLong(child, "InstallerReturnCode");
            var response = GetString(child, "ReturnResponse");
            if (code.HasValue && !string.IsNullOrWhiteSpace(response))
            {
                list.Add(new ExpectedReturnCode
                {
                    InstallerReturnCode = code.Value,
                    ReturnResponse = response,
                    ReturnResponseUrl = GetString(child, "ReturnResponseUrl"),
                });
            }
        }

        return list.Count > 0 ? [.. list] : null;
    }

    private static InstallerDependencies? ParseDependencies(YamlMappingNode node)
    {
        if (!TryGetMapping(node, "Dependencies", out var dep))
            return null;

        var winFeatures = GetStringList(dep, "WindowsFeatures");
        var winLibs = GetStringList(dep, "WindowsLibraries");
        var external = GetStringList(dep, "ExternalDependencies");
        PackageDependency[]? pkgDeps = null;

        if (TryGetSequence(dep, "PackageDependencies", out var seq) && seq.Children.Count > 0)
        {
            var list = new List<PackageDependency>();
            foreach (var child in seq.Children.OfType<YamlMappingNode>())
            {
                var id = GetString(child, "PackageIdentifier");
                if (!string.IsNullOrWhiteSpace(id))
                {
                    list.Add(new PackageDependency
                    {
                        PackageIdentifier = id,
                        MinimumVersion = GetString(child, "MinimumVersion"),
                    });
                }
            }

            if (list.Count > 0)
                pkgDeps = [.. list];
        }

        if (winFeatures is null && winLibs is null && pkgDeps is null && external is null)
            return null;

        return new InstallerDependencies
        {
            WindowsFeatures = winFeatures,
            WindowsLibraries = winLibs,
            PackageDependencies = pkgDeps,
            ExternalDependencies = external,
        };
    }

    private static AppsAndFeaturesEntry[]? ParseArpEntries(YamlMappingNode node)
    {
        if (!TryGetSequence(node, "AppsAndFeaturesEntries", out var seq) || seq.Children.Count == 0)
            return null;

        var list = new List<AppsAndFeaturesEntry>();
        foreach (var child in seq.Children.OfType<YamlMappingNode>())
        {
            list.Add(new AppsAndFeaturesEntry
            {
                DisplayName = GetString(child, "DisplayName"),
                Publisher = GetString(child, "Publisher"),
                DisplayVersion = GetString(child, "DisplayVersion"),
                ProductCode = GetString(child, "ProductCode"),
                UpgradeCode = GetString(child, "UpgradeCode"),
                InstallerType = GetString(child, "InstallerType"),
            });
        }

        return list.Count > 0 ? [.. list] : null;
    }

    private static InstallerMarkets? ParseMarkets(YamlMappingNode node)
    {
        if (!TryGetMapping(node, "Markets", out var markets))
            return null;

        var allowed = GetStringList(markets, "AllowedMarkets");
        var excluded = GetStringList(markets, "ExcludedMarkets");
        if (allowed is null && excluded is null)
            return null;

        return new InstallerMarkets
        {
            AllowedMarkets = allowed,
            ExcludedMarkets = excluded,
        };
    }

    private static NestedInstallerFile[]? ParseNestedInstallerFiles(YamlMappingNode node)
    {
        if (!TryGetSequence(node, "NestedInstallerFiles", out var seq) || seq.Children.Count == 0)
            return null;

        var list = new List<NestedInstallerFile>();
        foreach (var child in seq.Children.OfType<YamlMappingNode>())
        {
            var rel = GetString(child, "RelativeFilePath");
            if (!string.IsNullOrWhiteSpace(rel))
            {
                list.Add(new NestedInstallerFile
                {
                    RelativeFilePath = rel,
                    PortableCommandAlias = GetString(child, "PortableCommandAlias"),
                });
            }
        }

        return list.Count > 0 ? [.. list] : null;
    }

    private static InstallationMetadata? ParseInstallationMetadata(YamlMappingNode node)
    {
        if (!TryGetMapping(node, "InstallationMetadata", out var meta))
            return null;

        var defaultLoc = GetString(meta, "DefaultInstallLocation");
        InstallationMetadataFile[]? files = null;

        if (TryGetSequence(meta, "Files", out var seq) && seq.Children.Count > 0)
        {
            var list = new List<InstallationMetadataFile>();
            foreach (var child in seq.Children.OfType<YamlMappingNode>())
            {
                var rel = GetString(child, "RelativeFilePath");
                if (!string.IsNullOrWhiteSpace(rel))
                {
                    list.Add(new InstallationMetadataFile
                    {
                        RelativeFilePath = rel,
                        FileSha256 = GetString(child, "FileSha256")?.ToLowerInvariant(),
                        FileType = GetString(child, "FileType"),
                        InvocationParameter = GetString(child, "InvocationParameter"),
                        DisplayName = GetString(child, "DisplayName"),
                    });
                }
            }

            if (list.Count > 0)
                files = [.. list];
        }

        if (defaultLoc is null && files is null)
            return null;

        return new InstallationMetadata
        {
            DefaultInstallLocation = defaultLoc,
            Files = files,
        };
    }

    private static PackageAgreement[]? ParseAgreements(YamlMappingNode node)
    {
        if (!TryGetSequence(node, "Agreements", out var seq) || seq.Children.Count == 0)
            return null;

        var list = seq.Children.OfType<YamlMappingNode>()
            .Select(c => new PackageAgreement
            {
                AgreementLabel = GetString(c, "AgreementLabel"),
                Agreement = GetString(c, "Agreement"),
                AgreementUrl = GetString(c, "AgreementUrl"),
            })
            .ToArray();

        return list.Length > 0 ? list : null;
    }

    private static PackageDocumentation[]? ParseDocumentations(YamlMappingNode node)
    {
        if (!TryGetSequence(node, "Documentations", out var seq) || seq.Children.Count == 0)
            return null;

        var list = seq.Children.OfType<YamlMappingNode>()
            .Select(c => new PackageDocumentation
            {
                DocumentLabel = GetString(c, "DocumentLabel"),
                DocumentUrl = GetString(c, "DocumentUrl"),
            })
            .ToArray();

        return list.Length > 0 ? list : null;
    }

    private static PackageIcon[]? ParseIcons(YamlMappingNode node)
    {
        if (!TryGetSequence(node, "Icons", out var seq) || seq.Children.Count == 0)
            return null;

        var list = new List<PackageIcon>();
        foreach (var child in seq.Children.OfType<YamlMappingNode>())
        {
            var url = GetString(child, "IconUrl");
            var type = GetString(child, "IconFileType");
            if (!string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(type))
            {
                list.Add(new PackageIcon
                {
                    IconUrl = url,
                    IconFileType = type,
                    IconResolution = GetString(child, "IconResolution"),
                    IconTheme = GetString(child, "IconTheme"),
                    IconSha256 = GetString(child, "IconSha256")?.ToLowerInvariant(),
                });
            }
        }

        return list.Count > 0 ? [.. list] : null;
    }

    private static string RequireString(YamlMappingNode node, string key)
    {
        var value = GetString(node, key);
        if (string.IsNullOrWhiteSpace(value))
            throw new ManifestParseException($"Missing required manifest property '{key}'.");

        return value;
    }

    private static string? GetString(YamlMappingNode node, string key)
    {
        if (!TryGetNode(node, key, out var value) || value is not YamlScalarNode scalar)
            return null;

        return string.IsNullOrWhiteSpace(scalar.Value) ? null : scalar.Value.Trim();
    }

    private static bool? GetBool(YamlMappingNode node, string key)
    {
        var str = GetString(node, key);
        return bool.TryParse(str, out var parsed) ? parsed : null;
    }

    private static long? GetLong(YamlMappingNode node, string key)
    {
        var str = GetString(node, key);
        return long.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static string[]? GetStringList(YamlMappingNode node, string key)
    {
        if (!TryGetSequence(node, key, out var seq) || seq.Children.Count == 0)
            return null;

        var items = seq.Children
            .OfType<YamlScalarNode>()
            .Select(s => s.Value?.Trim())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return items.Length > 0 ? items : null;
    }

    private static long[]? GetLongList(YamlMappingNode node, string key)
    {
        if (!TryGetSequence(node, key, out var seq) || seq.Children.Count == 0)
            return null;

        var items = new List<long>();
        foreach (var scalar in seq.Children.OfType<YamlScalarNode>())
        {
            if (long.TryParse(scalar.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val))
                items.Add(val);
        }

        return items.Count > 0 ? [.. items] : null;
    }

    private static bool TryGetMapping(YamlMappingNode node, string key, out YamlMappingNode mapping)
    {
        if (TryGetNode(node, key, out var value) && value is YamlMappingNode m)
        {
            mapping = m;
            return true;
        }

        mapping = null!;
        return false;
    }

    private static bool TryGetSequence(YamlMappingNode node, string key, out YamlSequenceNode sequence)
    {
        if (TryGetNode(node, key, out var value) && value is YamlSequenceNode s)
        {
            sequence = s;
            return true;
        }

        sequence = null!;
        return false;
    }

    private static void ValidateYamlSafety(string fileName, string content)
    {
        using var reader = new StringReader(content);
        var parser = new Parser(reader);
        var events = 0;
        var depth = 0;
        var aliases = 0;

        try
        {
            while (parser.MoveNext())
            {
                if (++events > MaxYamlEvents)
                    throw new ManifestParseException($"Manifest file '{fileName}' exceeds maximum YAML complexity.");

                switch (parser.Current)
                {
                    case MappingStart or SequenceStart:
                        if (++depth > MaxYamlDepth)
                        {
                            throw new ManifestParseException(
                                $"Manifest file '{fileName}' exceeds maximum YAML nesting depth.");
                        }

                        break;
                    case MappingEnd or SequenceEnd:
                        depth = Math.Max(0, depth - 1);
                        break;
                    case AnchorAlias:
                        if (++aliases > MaxYamlAliases)
                        {
                            throw new ManifestParseException(
                                $"Manifest file '{fileName}' exceeds maximum allowed YAML aliases.");
                        }

                        break;
                }
            }
        }
        catch (ManifestParseException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ManifestParseException($"Invalid YAML syntax in '{fileName}': {ex.Message}");
        }
    }

    private static bool TryGetNode(YamlMappingNode node, string key, out YamlNode value)
    {
        foreach (var entry in node.Children)
        {
            if (entry.Key is YamlScalarNode scalar &&
                string.Equals(scalar.Value, key, StringComparison.OrdinalIgnoreCase))
            {
                value = entry.Value;
                return true;
            }
        }

        value = null!;
        return false;
    }
}

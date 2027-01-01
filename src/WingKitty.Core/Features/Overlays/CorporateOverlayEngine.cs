using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using WingKitty.Protocol.Models;

namespace WingKitty.Core.Features.Overlays;

/// <summary>
/// Pure, deterministic engine that validates, serializes, and applies a
/// <see cref="CorporateOverlaySpec"/> onto a canonical WinGet v1.12 <see cref="ManifestVersion"/>.
/// </summary>
public static class CorporateOverlayEngine
{
    private const int MaxListItems = 64;
    private const int MaxTagOrCommandItems = 16;
    private const int MaxTagOrCommandLength = 40;
    private const int MaxChannelLength = 16;
    private const int MaxMonikerLength = 128;
    private const int MaxNotesLength = 256;
    private const int MaxSwitchLength = 512;
    private const int MaxCustomSwitchLength = 2048;
    private const int MaxTokenLength = 128;
    private const long MinInstallerReturnCode = int.MinValue;
    private const long MaxInstallerReturnCode = uint.MaxValue;

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly FrozenSet<string> ValidScopes =
        new[] { "machine", "user" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ValidUpgradeBehaviors =
        new[] { "install", "uninstallPrevious", "deny" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ValidElevationRequirements =
        new[] { "elevationRequired", "elevatesSelf", "limited" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ValidReturnResponses = new[]
    {
        "packageInUse",
        "packageInUseByApplication",
        "installInProgress",
        "fileInUse",
        "missingDependency",
        "diskFull",
        "insufficientMemory",
        "invalidParameter",
        "noNetwork",
        "contactSupport",
        "rebootRequiredToFinish",
        "rebootRequiredForInstall",
        "rebootInitiated",
        "cancelledByUser",
        "alreadyInstalled",
        "downgrade",
        "blockedByPolicy",
        "systemNotSupported",
        "custom",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static CorporateOverlaySpec? ParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        return JsonSerializer.Deserialize<CorporateOverlaySpec>(json, JsonOptions);
    }

    public static string SerializeJson(CorporateOverlaySpec spec)
    {
        var normalized = NormalizeAndValidate(spec);
        return JsonSerializer.Serialize(normalized, JsonOptions);
    }

    public static CorporateOverlaySpec NormalizeAndValidate(CorporateOverlaySpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var scope = NormalizeOptionalEnum(spec.ScopeOverride, ValidScopes, nameof(spec.ScopeOverride));
        var upgradeBehavior = NormalizeOptionalEnum(
            spec.UpgradeBehaviorOverride, ValidUpgradeBehaviors, nameof(spec.UpgradeBehaviorOverride));
        var elevation = NormalizeOptionalEnum(
            spec.ElevationRequirementOverride, ValidElevationRequirements, nameof(spec.ElevationRequirementOverride));

        var allowedArches = NormalizeList(spec.AllowedArchitectures, lowerCase: true, nameof(spec.AllowedArchitectures));
        var excludedArches = NormalizeList(spec.ExcludedArchitectures, lowerCase: true, nameof(spec.ExcludedArchitectures));
        EnsureDisjoint(allowedArches, excludedArches, "architectures");

        var allowedTypes = NormalizeList(spec.AllowedInstallerTypes, lowerCase: true, nameof(spec.AllowedInstallerTypes));
        var excludedTypes = NormalizeList(spec.ExcludedInstallerTypes, lowerCase: true, nameof(spec.ExcludedInstallerTypes));
        EnsureDisjoint(allowedTypes, excludedTypes, "installer types");

        var allowedLocales = NormalizeList(spec.AllowedLocales, lowerCase: false, nameof(spec.AllowedLocales));
        var additionalTags = NormalizeList(
            spec.AdditionalTags, lowerCase: false, nameof(spec.AdditionalTags),
            MaxTagOrCommandItems, MaxTagOrCommandLength);
        var additionalCommands = NormalizeList(
            spec.AdditionalCommands, lowerCase: false, nameof(spec.AdditionalCommands),
            MaxTagOrCommandItems, MaxTagOrCommandLength);

        var channel = ValidateMaxLength(spec.ChannelOverride, MaxChannelLength, nameof(spec.ChannelOverride));
        var moniker = ValidateMaxLength(spec.MonikerOverride, MaxMonikerLength, nameof(spec.MonikerOverride));
        var notes = ValidateMaxLength(
            spec.InstallationNotesOverride, MaxNotesLength, nameof(spec.InstallationNotesOverride));

        var switchOverrides = NormalizeSwitches(spec.SwitchOverrides);
        var returnCodes = NormalizeReturnCodes(spec.ExpectedReturnCodesOverride);

        return new CorporateOverlaySpec
        {
            AllowedArchitectures = allowedArches,
            ExcludedArchitectures = excludedArches,
            AllowedInstallerTypes = allowedTypes,
            ExcludedInstallerTypes = excludedTypes,
            AllowedLocales = allowedLocales,
            ScopeOverride = scope,
            UpgradeBehaviorOverride = upgradeBehavior,
            ElevationRequirementOverride = elevation,
            RequireExplicitUpgradeOverride = spec.RequireExplicitUpgradeOverride,
            ChannelOverride = channel,
            MonikerOverride = moniker,
            InstallationNotesOverride = notes,
            SwitchOverrides = switchOverrides,
            AppendCustomSwitch = spec.AppendCustomSwitch,
            ExpectedReturnCodesOverride = returnCodes,
            ReplaceExpectedReturnCodes = spec.ReplaceExpectedReturnCodes,
            AdditionalTags = additionalTags,
            AdditionalCommands = additionalCommands,
        };
    }

    public static CorporateOverlayApplyResult Apply(ManifestVersion manifest, CorporateOverlaySpec? spec)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var sourceInstallers = manifest.Installers ?? [];
        if (spec is null)
            return new CorporateOverlayApplyResult(manifest, sourceInstallers.Count, 0, []);

        var normalized = NormalizeAndValidate(spec);
        return ApplyNormalized(manifest, normalized);
    }

    internal static (CorporateOverlayApplyResult Result, List<int> SurvivingIndices) ApplyWithIndices(
        ManifestVersion manifest,
        CorporateOverlaySpec spec)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var normalized = NormalizeAndValidate(spec);
        var sourceInstallers = manifest.Installers ?? [];
        var appliedRules = new List<string>();
        var survivingIndices = FilterInstallerIndicesInternal(sourceInstallers, normalized, appliedRules);
        var result = ApplyNormalizedCore(manifest, normalized, sourceInstallers, survivingIndices, appliedRules);
        return (result, survivingIndices);
    }

    /// <summary>
    /// Filters installer indices according to <paramref name="spec"/> so callers can remap
    /// per-installer blob bindings without losing alignment.
    /// </summary>
    public static List<int> FilterInstallerIndices(
        IReadOnlyList<InstallerManifest> installers,
        CorporateOverlaySpec spec)
    {
        var normalized = NormalizeAndValidate(spec);
        return FilterInstallerIndicesInternal(installers, normalized, []);
    }

    private static CorporateOverlayApplyResult ApplyNormalized(
        ManifestVersion manifest,
        CorporateOverlaySpec normalized)
    {
        var sourceInstallers = manifest.Installers ?? [];
        var appliedRules = new List<string>();
        var survivingIndices = FilterInstallerIndicesInternal(sourceInstallers, normalized, appliedRules);
        return ApplyNormalizedCore(manifest, normalized, sourceInstallers, survivingIndices, appliedRules);
    }

    private static CorporateOverlayApplyResult ApplyNormalizedCore(
        ManifestVersion manifest,
        CorporateOverlaySpec normalized,
        IReadOnlyList<InstallerManifest> sourceInstallers,
        List<int> survivingIndices,
        List<string> appliedRules)
    {
        var removedCount = sourceInstallers.Count - survivingIndices.Count;
        if (sourceInstallers.Count > 0 && survivingIndices.Count == 0)
        {
            throw new InvalidOperationException(
                "Corporate overlay filtered out all installers for this package version.");
        }

        var patchedInstallers = new List<InstallerManifest>(survivingIndices.Count);
        var switchesChanged = false;
        var addedCommands = new List<string>();
        var addedCommandSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var index in survivingIndices)
        {
            var (patched, instSwitchesChanged, instAddedCommands) =
                PatchInstaller(sourceInstallers[index], normalized);
            patchedInstallers.Add(patched);
            if (instSwitchesChanged)
                switchesChanged = true;
            foreach (var cmd in instAddedCommands)
            {
                if (addedCommandSet.Add(cmd))
                    addedCommands.Add(cmd);
            }
        }

        RecordInstallerOverrideRules(normalized, switchesChanged, addedCommands, appliedRules);

        var patchedLocale = manifest.DefaultLocale;
        if (normalized.MonikerOverride is not null)
        {
            patchedLocale = patchedLocale with { Moniker = normalized.MonikerOverride };
            appliedRules.Add($"moniker={normalized.MonikerOverride}");
        }

        if (normalized.InstallationNotesOverride is not null)
        {
            patchedLocale = patchedLocale with { InstallationNotes = normalized.InstallationNotesOverride };
            appliedRules.Add("installationNotes=overridden");
        }

        if (normalized.AdditionalTags is { Count: > 0 })
        {
            var (mergedTags, addedTags) = MergeDistinctWithAdditions(
                patchedLocale.Tags, normalized.AdditionalTags, MaxTagOrCommandItems, MaxTagOrCommandLength, "Tags");
            patchedLocale = patchedLocale with { Tags = mergedTags };
            if (addedTags.Count > 0)
                appliedRules.Add($"tags+=[{string.Join(", ", addedTags)}]");
        }

        var patchedChannel = manifest.Channel;
        if (normalized.ChannelOverride is not null)
        {
            patchedChannel = normalized.ChannelOverride;
            appliedRules.Add($"channel={normalized.ChannelOverride}");
        }

        var patchedManifest = manifest with
        {
            Channel = patchedChannel,
            DefaultLocale = patchedLocale,
            Installers = patchedInstallers.Count > 0 ? patchedInstallers : null,
        };

        return new CorporateOverlayApplyResult(
            patchedManifest, sourceInstallers.Count, removedCount, appliedRules);
    }

    private static List<int> FilterInstallerIndicesInternal(
        IReadOnlyList<InstallerManifest> installers,
        CorporateOverlaySpec spec,
        List<string> appliedRules)
    {
        var allowedArches = ToSet(spec.AllowedArchitectures);
        var excludedArches = ToSet(spec.ExcludedArchitectures);
        var allowedTypes = ToSet(spec.AllowedInstallerTypes);
        var excludedTypes = ToSet(spec.ExcludedInstallerTypes);
        var allowedLocales = ToSet(spec.AllowedLocales);

        var indices = new List<int>(installers.Count);
        for (var i = 0; i < installers.Count; i++)
        {
            var inst = installers[i];
            if (allowedArches is not null && !allowedArches.Contains(inst.Architecture))
                continue;
            if (excludedArches is not null && excludedArches.Contains(inst.Architecture))
                continue;
            if (allowedTypes is not null && !allowedTypes.Contains(inst.InstallerType))
                continue;
            if (excludedTypes is not null && excludedTypes.Contains(inst.InstallerType))
                continue;

            // Keep locale-neutral installers when filtering by AllowedLocales.
            if (allowedLocales is not null &&
                !string.IsNullOrWhiteSpace(inst.InstallerLocale) &&
                !allowedLocales.Contains(inst.InstallerLocale))
            {
                continue;
            }

            indices.Add(i);
        }

        if (allowedArches is not null)
            appliedRules.Add($"allowedArchitectures=[{string.Join(", ", allowedArches)}]");
        if (excludedArches is not null)
            appliedRules.Add($"excludedArchitectures=[{string.Join(", ", excludedArches)}]");
        if (allowedTypes is not null)
            appliedRules.Add($"allowedInstallerTypes=[{string.Join(", ", allowedTypes)}]");
        if (excludedTypes is not null)
            appliedRules.Add($"excludedInstallerTypes=[{string.Join(", ", excludedTypes)}]");
        if (allowedLocales is not null)
            appliedRules.Add($"allowedLocales=[{string.Join(", ", allowedLocales)}]");

        return indices;
    }

    private static (InstallerManifest Patched, bool SwitchesChanged, IReadOnlyList<string> AddedCommands)
        PatchInstaller(InstallerManifest inst, CorporateOverlaySpec spec)
    {
        var switches = MergeSwitches(inst.InstallerSwitches, spec.SwitchOverrides, spec.AppendCustomSwitch);
        var switchesChanged = !AreSwitchesEqual(inst.InstallerSwitches, switches);
        var returnCodes = MergeReturnCodes(
            inst.ExpectedReturnCodes, spec.ExpectedReturnCodesOverride, spec.ReplaceExpectedReturnCodes);
        IReadOnlyList<string>? commands = inst.Commands;
        IReadOnlyList<string> addedCommands = [];
        if (spec.AdditionalCommands is { Count: > 0 })
        {
            var (merged, added) = MergeDistinctWithAdditions(
                inst.Commands, spec.AdditionalCommands, MaxTagOrCommandItems, MaxTagOrCommandLength, "Commands");
            commands = merged;
            addedCommands = added;
        }

        var patched = inst with
        {
            Scope = spec.ScopeOverride ?? inst.Scope,
            UpgradeBehavior = spec.UpgradeBehaviorOverride ?? inst.UpgradeBehavior,
            ElevationRequirement = spec.ElevationRequirementOverride ?? inst.ElevationRequirement,
            RequireExplicitUpgrade = spec.RequireExplicitUpgradeOverride ?? inst.RequireExplicitUpgrade,
            InstallerSwitches = switches,
            ExpectedReturnCodes = returnCodes,
            Commands = commands,
        };

        return (patched, switchesChanged, addedCommands);
    }

    private static bool AreSwitchesEqual(InstallerSwitches? a, InstallerSwitches? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null)
            return false;

        return string.Equals(a.Silent, b.Silent, StringComparison.Ordinal) &&
               string.Equals(a.SilentWithProgress, b.SilentWithProgress, StringComparison.Ordinal) &&
               string.Equals(a.Interactive, b.Interactive, StringComparison.Ordinal) &&
               string.Equals(a.InstallLocation, b.InstallLocation, StringComparison.Ordinal) &&
               string.Equals(a.Log, b.Log, StringComparison.Ordinal) &&
               string.Equals(a.Upgrade, b.Upgrade, StringComparison.Ordinal) &&
               string.Equals(a.Custom, b.Custom, StringComparison.Ordinal) &&
               string.Equals(a.Repair, b.Repair, StringComparison.Ordinal);
    }

    private static void RecordInstallerOverrideRules(
        CorporateOverlaySpec spec,
        bool switchesChanged,
        List<string> addedCommands,
        List<string> appliedRules)
    {
        if (spec.ScopeOverride is not null)
            appliedRules.Add($"scope={spec.ScopeOverride}");
        if (spec.UpgradeBehaviorOverride is not null)
            appliedRules.Add($"upgradeBehavior={spec.UpgradeBehaviorOverride}");
        if (spec.ElevationRequirementOverride is not null)
            appliedRules.Add($"elevationRequirement={spec.ElevationRequirementOverride}");
        if (spec.RequireExplicitUpgradeOverride.HasValue)
            appliedRules.Add($"requireExplicitUpgrade={spec.RequireExplicitUpgradeOverride.Value}");
        if (switchesChanged)
            appliedRules.Add(spec.AppendCustomSwitch ? "switches=merged(appendCustom)" : "switches=merged");
        if (spec.ExpectedReturnCodesOverride is { Count: > 0 })
        {
            appliedRules.Add(spec.ReplaceExpectedReturnCodes
                ? $"expectedReturnCodes=replaced({spec.ExpectedReturnCodesOverride.Count})"
                : $"expectedReturnCodes=merged({spec.ExpectedReturnCodesOverride.Count})");
        }

        if (addedCommands.Count > 0)
            appliedRules.Add($"commands+=[{string.Join(", ", addedCommands)}]");
    }

    private static InstallerSwitches? MergeSwitches(
        InstallerSwitches? existing,
        InstallerSwitches? overrides,
        bool appendCustom)
    {
        if (overrides is null)
            return existing;

        var custom = overrides.Custom;
        if (appendCustom &&
            !string.IsNullOrWhiteSpace(existing?.Custom) &&
            !string.IsNullOrWhiteSpace(overrides.Custom))
        {
            // Append only tokens not already present so repeated reapply stays idempotent.
            var existingTokens = existing.Custom
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var additions = overrides.Custom
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Where(t => existingTokens.Add(t))
                .ToArray();
            custom = additions.Length > 0
                ? $"{existing.Custom.Trim()} {string.Join(' ', additions)}"
                : existing.Custom.Trim();
        }

        var mergedCustom = custom ?? existing?.Custom;
        if (mergedCustom is not null && mergedCustom.Length > MaxCustomSwitchLength)
        {
            throw new ArgumentException(
                $"Merged 'InstallerSwitches.Custom' exceeds maximum length of {MaxCustomSwitchLength} characters.");
        }

        var merged = new InstallerSwitches
        {
            Silent = overrides.Silent ?? existing?.Silent,
            SilentWithProgress = overrides.SilentWithProgress ?? existing?.SilentWithProgress,
            Interactive = overrides.Interactive ?? existing?.Interactive,
            InstallLocation = overrides.InstallLocation ?? existing?.InstallLocation,
            Log = overrides.Log ?? existing?.Log,
            Upgrade = overrides.Upgrade ?? existing?.Upgrade,
            Custom = mergedCustom,
            Repair = overrides.Repair ?? existing?.Repair,
        };

        return HasAnySwitch(merged) ? merged : null;
    }

    private static IReadOnlyList<ExpectedReturnCode>? MergeReturnCodes(
        IReadOnlyList<ExpectedReturnCode>? existing,
        IReadOnlyList<ExpectedReturnCode>? overrides,
        bool replace)
    {
        if (overrides is not { Count: > 0 })
            return existing;

        if (replace || existing is not { Count: > 0 })
            return overrides.OrderBy(e => e.InstallerReturnCode).ToArray();

        var byCode = new Dictionary<long, ExpectedReturnCode>();
        foreach (var entry in existing)
            byCode[entry.InstallerReturnCode] = entry;
        foreach (var entry in overrides)
            byCode[entry.InstallerReturnCode] = entry;

        return byCode.Values.OrderBy(e => e.InstallerReturnCode).ToArray();
    }

    private static InstallerSwitches? NormalizeSwitches(InstallerSwitches? raw)
    {
        if (raw is null)
            return null;

        var cleaned = new InstallerSwitches
        {
            Silent = ValidateMaxLength(raw.Silent, MaxSwitchLength, "SwitchOverrides.Silent"),
            SilentWithProgress = ValidateMaxLength(
                raw.SilentWithProgress, MaxSwitchLength, "SwitchOverrides.SilentWithProgress"),
            Interactive = ValidateMaxLength(raw.Interactive, MaxSwitchLength, "SwitchOverrides.Interactive"),
            InstallLocation = ValidateMaxLength(
                raw.InstallLocation, MaxSwitchLength, "SwitchOverrides.InstallLocation"),
            Log = ValidateMaxLength(raw.Log, MaxSwitchLength, "SwitchOverrides.Log"),
            Upgrade = ValidateMaxLength(raw.Upgrade, MaxSwitchLength, "SwitchOverrides.Upgrade"),
            Custom = ValidateMaxLength(raw.Custom, MaxCustomSwitchLength, "SwitchOverrides.Custom"),
            Repair = ValidateMaxLength(raw.Repair, MaxSwitchLength, "SwitchOverrides.Repair"),
        };

        return HasAnySwitch(cleaned) ? cleaned : null;
    }

    private static bool HasAnySwitch(InstallerSwitches s) =>
        s.Silent is not null ||
        s.SilentWithProgress is not null ||
        s.Interactive is not null ||
        s.InstallLocation is not null ||
        s.Log is not null ||
        s.Upgrade is not null ||
        s.Custom is not null ||
        s.Repair is not null;

    private static List<ExpectedReturnCode>? NormalizeReturnCodes(IReadOnlyList<ExpectedReturnCode>? codes)
    {
        if (codes is not { Count: > 0 })
            return null;

        if (codes.Count > MaxListItems)
            throw new ArgumentException($"ExpectedReturnCodesOverride cannot exceed {MaxListItems} items.");

        var seen = new HashSet<long>();
        var result = new List<ExpectedReturnCode>(codes.Count);
        foreach (var item in codes)
        {
            if (item.InstallerReturnCode == 0 ||
                item.InstallerReturnCode < MinInstallerReturnCode ||
                item.InstallerReturnCode > MaxInstallerReturnCode)
            {
                throw new ArgumentException(
                    $"Invalid InstallerReturnCode '{item.InstallerReturnCode}': must be non-zero and within [{MinInstallerReturnCode}, {MaxInstallerReturnCode}].");
            }

            var response = NormalizeOptionalEnum(
                               item.ReturnResponse, ValidReturnResponses, nameof(item.ReturnResponse))
                           ?? throw new ArgumentException("Expected return code requires a valid ReturnResponse.");

            if (!seen.Add(item.InstallerReturnCode))
                throw new ArgumentException($"Duplicate expected return code '{item.InstallerReturnCode}'.");

            var responseUrl = CleanOptional(item.ReturnResponseUrl);
            if (responseUrl is not null &&
                (!Uri.TryCreate(responseUrl, UriKind.Absolute, out var uri) ||
                 (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
            {
                throw new ArgumentException(
                    $"Invalid ReturnResponseUrl for return code '{item.InstallerReturnCode}': must be an absolute HTTP or HTTPS URL.");
            }

            result.Add(new ExpectedReturnCode
            {
                InstallerReturnCode = item.InstallerReturnCode,
                ReturnResponse = response,
                ReturnResponseUrl = responseUrl,
            });
        }

        return result;
    }

    private static string? NormalizeOptionalEnum(string? value, FrozenSet<string> allowed, string fieldName)
    {
        var cleaned = CleanOptional(value);
        if (cleaned is null)
            return null;

        if (!allowed.TryGetValue(cleaned, out var canonical))
        {
            throw new ArgumentException(
                $"Invalid value '{cleaned}' for '{fieldName}'. Allowed values: {string.Join(", ", allowed.Order())}.");
        }

        return canonical;
    }

    private static string[]? NormalizeList(
        IReadOnlyList<string>? values,
        bool lowerCase,
        string fieldName,
        int maxItems = MaxListItems,
        int maxLength = MaxTokenLength)
    {
        if (values is not { Count: > 0 })
            return null;

        if (values.Count > maxItems)
            throw new ArgumentException($"'{fieldName}' cannot exceed {maxItems} items.");

        var normalized = values
            .Select(v => v?.Trim())
            .Where(v => !string.IsNullOrEmpty(v))
            .Select(v =>
            {
                if (v!.Length > maxLength)
                    throw new ArgumentException($"Entry in '{fieldName}' exceeds maximum length of {maxLength}.");
                return lowerCase ? v.ToLowerInvariant() : v;
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return normalized.Length > 0 ? normalized : null;
    }

    private static string? ValidateMaxLength(string? value, int maxLength, string fieldName)
    {
        var cleaned = CleanOptional(value);
        if (cleaned is not null && cleaned.Length > maxLength)
            throw new ArgumentException($"'{fieldName}' exceeds maximum length of {maxLength} characters.");

        return cleaned;
    }

    private static void EnsureDisjoint(
        IReadOnlyList<string>? allowed,
        IReadOnlyList<string>? excluded,
        string label)
    {
        if (allowed is null || excluded is null)
            return;

        var overlap = allowed.Intersect(excluded, StringComparer.OrdinalIgnoreCase).ToArray();
        if (overlap.Length > 0)
        {
            throw new ArgumentException(
                $"Overlay cannot both allow and exclude the same {label}: {string.Join(", ", overlap)}.");
        }
    }

    private static HashSet<string>? ToSet(IReadOnlyList<string>? values) =>
        values is { Count: > 0 } ? values.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;

    private static (string[] Merged, IReadOnlyList<string> Added) MergeDistinctWithAdditions(
        IReadOnlyList<string>? existing,
        IReadOnlyList<string> additions,
        int maxItems,
        int maxLength,
        string fieldName)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<string>();
        var added = new List<string>();

        if (existing is not null)
        {
            foreach (var raw in existing)
            {
                var value = raw?.Trim();
                if (!string.IsNullOrEmpty(value) && seen.Add(value))
                    merged.Add(value);
            }
        }

        foreach (var raw in additions)
        {
            var value = raw?.Trim();
            if (!string.IsNullOrEmpty(value) && seen.Add(value))
            {
                merged.Add(value);
                added.Add(value);
            }
        }

        if (merged.Count > maxItems)
            throw new ArgumentException($"Merged '{fieldName}' cannot exceed {maxItems} items.");

        foreach (var item in merged)
        {
            if (item.Length > maxLength)
                throw new ArgumentException($"Entry in merged '{fieldName}' exceeds maximum length of {maxLength}.");
        }

        return (merged.ToArray(), added);
    }

    private static string? CleanOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

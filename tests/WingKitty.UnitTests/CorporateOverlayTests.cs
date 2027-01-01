using WingKitty.Core.Features.Overlays;
using WingKitty.Protocol.Models;
using Xunit;

namespace WingKitty.UnitTests;

public sealed class CorporateOverlayTests
{
    private static ManifestVersion CreateSampleManifest() =>
        new()
        {
            PackageVersion = "1.2.3",
            Channel = "stable",
            DefaultLocale = new DefaultLocaleManifest
            {
                PackageLocale = "en-US",
                Publisher = "Contoso",
                PackageName = "Contoso App",
                License = "Proprietary",
                ShortDescription = "Sample desktop app",
                Moniker = "contoso",
                Tags = ["utility", "desktop"],
            },
            Installers =
            [
                new InstallerManifest
                {
                    InstallerIdentifier = "x64-msi",
                    Architecture = "x64",
                    InstallerType = "msi",
                    InstallerLocale = "en-US",
                    Scope = "user",
                    UpgradeBehavior = "install",
                    InstallerUrl = "https://example.com/contoso-x64.msi",
                    InstallerSha256 = new string('a', 64),
                    InstallerSwitches = new InstallerSwitches
                    {
                        Silent = "/qn",
                        Custom = "ALLUSERS=1",
                    },
                    ExpectedReturnCodes =
                    [
                        new ExpectedReturnCode { InstallerReturnCode = 1603, ReturnResponse = "installTechnologyFailure" },
                        new ExpectedReturnCode { InstallerReturnCode = 3010, ReturnResponse = "rebootRequiredToFinish" },
                    ],
                    Commands = ["contoso"],
                },
                new InstallerManifest
                {
                    InstallerIdentifier = "x86-exe",
                    Architecture = "x86",
                    InstallerType = "exe",
                    InstallerLocale = "en-US",
                    Scope = "user",
                    InstallerUrl = "https://example.com/contoso-x86.exe",
                    InstallerSha256 = new string('b', 64),
                },
                new InstallerManifest
                {
                    InstallerIdentifier = "arm64-msi-de",
                    Architecture = "arm64",
                    InstallerType = "msi",
                    InstallerLocale = "de-DE",
                    InstallerUrl = "https://example.com/contoso-arm64-de.msi",
                    InstallerSha256 = new string('c', 64),
                },
                new InstallerManifest
                {
                    InstallerIdentifier = "x64-msi-neutral",
                    Architecture = "x64",
                    InstallerType = "msi",
                    InstallerUrl = "https://example.com/contoso-x64-neutral.msi",
                    InstallerSha256 = new string('d', 64),
                },
            ],
        };

    [Fact]
    public void Apply_FiltersInstallersAndKeepsLocaleNeutral()
    {
        var manifest = CreateSampleManifest();
        var spec = new CorporateOverlaySpec
        {
            AllowedArchitectures = ["x64", "arm64"],
            AllowedInstallerTypes = ["msi"],
            AllowedLocales = ["en-US"],
        };

        var result = CorporateOverlayEngine.Apply(manifest, spec);

        Assert.Equal(4, result.OriginalInstallerCount);
        Assert.Equal(2, result.RemovedInstallerCount);
        Assert.NotNull(result.Manifest.Installers);
        Assert.Equal(["x64-msi", "x64-msi-neutral"],
            result.Manifest.Installers.Select(i => i.InstallerIdentifier).ToArray());

        var indices = CorporateOverlayEngine.FilterInstallerIndices(manifest.Installers!, spec);
        Assert.Equal([0, 3], indices);
    }

    [Fact]
    public void Apply_OverridesSwitchesMetadataAndMergesReturnCodes()
    {
        var manifest = CreateSampleManifest();
        var spec = new CorporateOverlaySpec
        {
            AllowedArchitectures = ["x64"],
            AllowedLocales = ["en-US"],
            ScopeOverride = "MACHINE",
            UpgradeBehaviorOverride = "uninstallPrevious",
            ElevationRequirementOverride = "elevationRequired",
            RequireExplicitUpgradeOverride = true,
            ChannelOverride = "corp-lts",
            MonikerOverride = "contoso-corp",
            InstallationNotesOverride = "Managed by IT",
            SwitchOverrides = new InstallerSwitches
            {
                Silent = "/qn /norestart",
                Custom = "TELEMETRY=0",
            },
            AppendCustomSwitch = true,
            ExpectedReturnCodesOverride =
            [
                new ExpectedReturnCode { InstallerReturnCode = 1603, ReturnResponse = "contactSupport" },
                new ExpectedReturnCode { InstallerReturnCode = 1641, ReturnResponse = "rebootInitiated" },
            ],
            AdditionalTags = ["corporate", "Desktop"],
            AdditionalCommands = ["contoso-cli", "Contoso"],
        };

        var result = CorporateOverlayEngine.Apply(manifest, spec);

        Assert.Equal("corp-lts", result.Manifest.Channel);
        Assert.Equal("contoso-corp", result.Manifest.DefaultLocale.Moniker);
        Assert.Equal("Managed by IT", result.Manifest.DefaultLocale.InstallationNotes);
        Assert.Equal(["utility", "desktop", "corporate"], result.Manifest.DefaultLocale.Tags);

        var patched = result.Manifest.Installers![0];
        Assert.Equal("machine", patched.Scope);
        Assert.Equal("uninstallPrevious", patched.UpgradeBehavior);
        Assert.Equal("elevationRequired", patched.ElevationRequirement);
        Assert.True(patched.RequireExplicitUpgrade);
        Assert.Equal("/qn /norestart", patched.InstallerSwitches?.Silent);
        Assert.Equal("ALLUSERS=1 TELEMETRY=0", patched.InstallerSwitches?.Custom);
        Assert.Equal(["contoso", "contoso-cli"], patched.Commands);
        Assert.Equal(3, patched.ExpectedReturnCodes?.Count);
        Assert.Equal("contactSupport",
            patched.ExpectedReturnCodes!.Single(c => c.InstallerReturnCode == 1603).ReturnResponse);
        Assert.Equal("rebootInitiated",
            patched.ExpectedReturnCodes!.Single(c => c.InstallerReturnCode == 1641).ReturnResponse);
        Assert.NotEmpty(result.AppliedRules);
    }

    [Fact]
    public void Apply_WhenReplaceExpectedReturnCodesIsTrue_ReplacesExistingCodes()
    {
        var manifest = CreateSampleManifest();
        var spec = new CorporateOverlaySpec
        {
            ExpectedReturnCodesOverride =
            [
                new ExpectedReturnCode { InstallerReturnCode = 3010, ReturnResponse = "rebootRequiredToFinish" },
            ],
            ReplaceExpectedReturnCodes = true,
        };

        var result = CorporateOverlayEngine.Apply(manifest, spec);

        var first = result.Manifest.Installers![0];
        Assert.Single(first.ExpectedReturnCodes!);
        Assert.Equal(3010, first.ExpectedReturnCodes![0].InstallerReturnCode);
    }

    [Fact]
    public void Apply_WhenAllInstallersFilteredOut_ThrowsInvalidOperationException()
    {
        var manifest = CreateSampleManifest();
        var spec = new CorporateOverlaySpec
        {
            AllowedArchitectures = ["arm"],
        };

        Assert.Throws<InvalidOperationException>(() => CorporateOverlayEngine.Apply(manifest, spec));
    }

    [Fact]
    public void NormalizeAndValidate_RejectsConflictingFiltersAndInvalidEnums()
    {
        Assert.Throws<ArgumentException>(() => CorporateOverlayEngine.NormalizeAndValidate(new CorporateOverlaySpec
        {
            AllowedArchitectures = ["x64"],
            ExcludedArchitectures = ["X64"],
        }));

        Assert.Throws<ArgumentException>(() => CorporateOverlayEngine.NormalizeAndValidate(new CorporateOverlaySpec
        {
            ScopeOverride = "system",
        }));

        Assert.Throws<ArgumentException>(() => CorporateOverlayEngine.NormalizeAndValidate(new CorporateOverlaySpec
        {
            ExpectedReturnCodesOverride =
            [
                new ExpectedReturnCode { InstallerReturnCode = 1603, ReturnResponse = "unknownCode" },
            ],
        }));
    }

    [Fact]
    public void SerializeAndParse_RoundTripsCleanly()
    {
        var spec = new CorporateOverlaySpec
        {
            ExcludedArchitectures = ["x86"],
            ScopeOverride = "machine",
            SwitchOverrides = new InstallerSwitches { Silent = "/S" },
            AdditionalTags = ["corp"],
        };

        var json = CorporateOverlayEngine.SerializeJson(spec);
        var parsed = CorporateOverlayEngine.ParseJson(json);

        Assert.NotNull(parsed);
        Assert.Equal(["x86"], parsed.ExcludedArchitectures);
        Assert.Equal("machine", parsed.ScopeOverride);
        Assert.Equal("/S", parsed.SwitchOverrides?.Silent);
        Assert.Equal(["corp"], parsed.AdditionalTags);
    }

    [Fact]
    public void Apply_WithNullOverlay_ReturnsOriginalManifestUnchanged()
    {
        var manifest = CreateSampleManifest();

        var result = CorporateOverlayEngine.Apply(manifest, null);

        Assert.Same(manifest, result.Manifest);
        Assert.Equal(4, result.OriginalInstallerCount);
        Assert.Equal(0, result.RemovedInstallerCount);
        Assert.Empty(result.AppliedRules);
    }

    [Fact]
    public void Apply_AppendCustomSwitch_IsIdempotentOnRepeatedReapply()
    {
        var manifest = CreateSampleManifest();
        var spec = new CorporateOverlaySpec
        {
            AllowedArchitectures = ["x64"],
            AllowedLocales = ["en-US"],
            SwitchOverrides = new InstallerSwitches { Custom = "TELEMETRY=0" },
            AppendCustomSwitch = true,
        };

        var once = CorporateOverlayEngine.Apply(manifest, spec);
        var twice = CorporateOverlayEngine.Apply(once.Manifest, spec);

        Assert.Equal("ALLUSERS=1 TELEMETRY=0", once.Manifest.Installers![0].InstallerSwitches?.Custom);
        Assert.Equal("ALLUSERS=1 TELEMETRY=0", twice.Manifest.Installers![0].InstallerSwitches?.Custom);
    }

    [Fact]
    public void NormalizeAndValidate_RejectsLongChannelAndNonHttpReturnResponseUrl()
    {
        Assert.Throws<ArgumentException>(() => CorporateOverlayEngine.NormalizeAndValidate(new CorporateOverlaySpec
        {
            ChannelOverride = new string('c', 33),
        }));

        Assert.Throws<ArgumentException>(() => CorporateOverlayEngine.NormalizeAndValidate(new CorporateOverlaySpec
        {
            ExpectedReturnCodesOverride =
            [
                new ExpectedReturnCode
                {
                    InstallerReturnCode = 1603,
                    ReturnResponse = "contactSupport",
                    ReturnResponseUrl = "javascript:alert(1)",
                },
            ],
        }));
    }

    [Fact]
    public void MatchInstallers_PreservesRowsWithNullInstallerIdentifiers()
    {
        var src = new[]
        {
            new InstallerManifest { Architecture = "x64", InstallerType = "msi", InstallerSha256 = new string('1', 64) },
            new InstallerManifest { Architecture = "x86", InstallerType = "msi", InstallerSha256 = new string('2', 64) },
        };
        var patched = new[] { src[0] };
        var id1 = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var id2 = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var dbRows = new List<WingKitty.Core.Data.Entities.Installer>
        {
            new() { Id = id1, Architecture = "x64", InstallerType = "msi", InstallerSha256 = new string('1', 64) },
            new() { Id = id2, Architecture = "x86", InstallerType = "msi", InstallerSha256 = new string('2', 64) },
        };

        var (removed, surviving) = CorporateOverlayService.MatchInstallers(src, patched, [0], dbRows);

        Assert.Single(surviving);
        Assert.Equal(id1, surviving[0].Entity.Id);
        Assert.Single(removed);
        Assert.Equal(id2, removed[0].Id);
    }
}

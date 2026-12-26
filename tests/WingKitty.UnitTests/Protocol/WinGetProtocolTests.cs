using System.Text.Json;
using WingKitty.Protocol;
using WingKitty.Protocol.Models;
using Xunit;

namespace WingKitty.UnitTests.Protocol;

public sealed class WinGetProtocolTests
{
    [Theory]
    [InlineData(null, "1.12.0")]
    [InlineData("", "1.12.0")]
    [InlineData("1.4.0", "1.4.0")]
    [InlineData("1.6.5", "1.6.0")]
    [InlineData("1.7.0", "1.7.0")]
    [InlineData("1.10.0", "1.10.0")]
    [InlineData("1.12.0", "1.12.0")]
    [InlineData("2.0.0", "1.12.0")]
    public void Negotiate_SelectsHighestCompatibleServerVersion(string? header, string expected)
    {
        var negotiated = WinGetApiVersion.Negotiate(header);
        Assert.Equal(expected, negotiated.ToString());
    }

    [Fact]
    public void Serializer_UsesPascalCase_AndOmitsNulls()
    {
        var payload = new InformationResponse
        {
            Data = new SourceInformation
            {
                SourceIdentifier = "WingKitty.corp-prod",
                ServerSupportedVersions = WinGetApiVersion.SupportedVersionStrings,
                Authentication = null,
            },
        };

        var json = WinGetJsonSerializer.Serialize(payload);
        using var doc = JsonDocument.Parse(json);

        Assert.True(doc.RootElement.TryGetProperty("Data", out var data));
        Assert.True(data.TryGetProperty("SourceIdentifier", out _));
        Assert.False(data.TryGetProperty("Authentication", out _));
        Assert.False(data.TryGetProperty("sourceIdentifier", out _));
    }

    [Fact]
    public void Downgrader_StripsNewerFields_AndFiltersFonts_ForOlderClients()
    {
        var canonical = new PackageManifestData
        {
            PackageIdentifier = "Corp.App",
            Versions =
            [
                new ManifestVersion
                {
                    PackageVersion = "1.0.0",
                    DefaultLocale = new DefaultLocaleManifest
                    {
                        PackageLocale = "en-US",
                        Publisher = "Corp",
                        PackageName = "App",
                        License = "Proprietary",
                        ShortDescription = "Internal App",
                        Tags = [],
                        Icons = [new PackageIcon { IconUrl = "https://repo.local/icon.png", IconFileType = "png" }],
                    },
                    Installers =
                    [
                        new InstallerManifest
                        {
                            Architecture = "x64",
                            InstallerType = "msi",
                            RepairBehavior = "modify",
                            ArchiveBinariesDependOnPath = true,
                            DownloadCommandProhibited = true,
                            InstallerSwitches = new InstallerSwitches { Silent = "/qn", Repair = "/fa" },
                        },
                        new InstallerManifest
                        {
                            Architecture = "neutral",
                            InstallerType = "font",
                        },
                    ],
                },
            ],
        };

        var v14 = ManifestVersionDowngrader.DowngradeManifest(canonical, WinGetApiVersion.V1Dot4);
        var version = Assert.Single(v14.Versions!);

        Assert.Null(version.DefaultLocale.Tags);
        Assert.Null(version.DefaultLocale.Icons);

        var installer = Assert.Single(version.Installers!);
        Assert.Equal("msi", installer.InstallerType);
        Assert.Null(installer.RepairBehavior);
        Assert.Null(installer.ArchiveBinariesDependOnPath);
        Assert.Null(installer.DownloadCommandProhibited);
        Assert.Null(installer.InstallerSwitches!.Repair);
        Assert.Equal("/qn", installer.InstallerSwitches.Silent);

        // Even on v1.12, empty arrays violating OpenAPI minItems: 1 must be omitted.
        var v112 = ManifestVersionDowngrader.DowngradeManifest(canonical, WinGetApiVersion.V1Dot12);
        var v112Version = Assert.Single(v112.Versions!);
        Assert.Null(v112Version.DefaultLocale.Tags);
        Assert.Equal(2, v112Version.Installers!.Count);
    }

    [Fact]
    public void Downgrader_OmitsVersionsWithOnlyUnsupportedInstallers()
    {
        var fontOnly = new PackageManifestData
        {
            PackageIdentifier = "Corp.Font",
            Versions =
            [
                new ManifestVersion
                {
                    PackageVersion = "1.0.0",
                    DefaultLocale = new DefaultLocaleManifest
                    {
                        PackageLocale = "en-US",
                        Publisher = "Corp",
                        PackageName = "Corp Font",
                        License = "Proprietary",
                        ShortDescription = "Corporate Font",
                    },
                    Installers =
                    [
                        new InstallerManifest
                        {
                            Architecture = "neutral",
                            InstallerType = "font",
                        },
                    ],
                },
            ],
        };

        var v110 = ManifestVersionDowngrader.DowngradeManifest(fontOnly, WinGetApiVersion.V1Dot10);
        Assert.Null(v110.Versions);

        var v112 = ManifestVersionDowngrader.DowngradeManifest(fontOnly, WinGetApiVersion.V1Dot12);
        Assert.Single(v112.Versions!);
    }
}

using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Options;
using WingKitty.Protocol.Yaml;
using Xunit;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace WingKitty.UnitTests;

public sealed class ManagementCoreTests
{
    [Fact]
    public void YamlParser_SingletonManifest_ParsesAllCorporateFields()
    {
        var yaml = """
                   PackageIdentifier: Contoso.SecureAgent
                   PackageVersion: 2.4.1
                   PackageLocale: en-US
                   Publisher: Contoso Corp
                   PackageName: Contoso Secure Agent
                   License: Proprietary
                   ShortDescription: Enterprise security agent
                   Moniker: secure-agent
                   Tags:
                     - security
                     - enterprise
                   InstallerType: msi
                   Scope: machine
                   Installers:
                     - Architecture: x64
                       InstallerUrl: https://dl.contoso.local/agent-2.4.1.msi
                       InstallerSha256: AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
                       ProductCode: "{11111111-2222-3333-4444-555555555555}"
                       InstallerSwitches:
                         Silent: /qn /norestart
                       AppsAndFeaturesEntries:
                         - DisplayName: Contoso Secure Agent
                           UpgradeCode: "{99999999-8888-7777-6666-555555555555}"
                       ExpectedReturnCodes:
                         - InstallerReturnCode: 3010
                           ReturnResponse: rebootRequiredToFinish
                   ManifestType: singleton
                   ManifestVersion: 1.10.0
                   """;

        var parsed = WinGetYamlManifestParser.Parse([new YamlManifestFileInput("Contoso.SecureAgent.yaml", yaml)]);

        Assert.Equal("Contoso.SecureAgent", parsed.PackageIdentifier);
        Assert.Equal("2.4.1", parsed.Version.PackageVersion);
        Assert.Equal("Contoso Corp", parsed.Version.DefaultLocale.Publisher);
        Assert.Equal("secure-agent", parsed.Version.DefaultLocale.Moniker);
        Assert.NotNull(parsed.Version.DefaultLocale.Tags);
        Assert.Contains("security", parsed.Version.DefaultLocale.Tags);

        Assert.NotNull(parsed.Version.Installers);
        var installer = Assert.Single(parsed.Version.Installers);
        Assert.Equal("x64", installer.Architecture);
        Assert.Equal("msi", installer.InstallerType);
        Assert.Equal("machine", installer.Scope);
        Assert.Equal("/qn /norestart", installer.InstallerSwitches?.Silent);
        Assert.Equal(new string('a', 64), installer.InstallerSha256);
        Assert.Equal(3010, installer.ExpectedReturnCodes?[0].InstallerReturnCode);
        Assert.Equal("{99999999-8888-7777-6666-555555555555}", installer.AppsAndFeaturesEntries?[0].UpgradeCode);
    }

    [Fact]
    public void YamlParser_MultiFileManifest_InheritsRootInstallerDefaultsAndMergesLocales()
    {
        var versionYaml = """
                          PackageIdentifier: Acme.CliTool
                          PackageVersion: 1.5.0
                          DefaultLocale: en-US
                          ManifestType: version
                          ManifestVersion: 1.10.0
                          """;

        var defaultLocaleYaml = """
                                PackageIdentifier: Acme.CliTool
                                PackageVersion: 1.5.0
                                PackageLocale: en-US
                                Publisher: Acme Inc
                                PackageName: Acme CLI
                                License: MIT
                                ShortDescription: Command line helper
                                ManifestType: defaultLocale
                                ManifestVersion: 1.10.0
                                """;

        var ruLocaleYaml = """
                           PackageIdentifier: Acme.CliTool
                           PackageVersion: 1.5.0
                           PackageLocale: ru-RU
                           Publisher: Acme Inc
                           PackageName: Acme CLI
                           ShortDescription: Консольная утилита
                           ManifestType: locale
                           ManifestVersion: 1.10.0
                           """;

        var installerYaml = """
                            PackageIdentifier: Acme.CliTool
                            PackageVersion: 1.5.0
                            InstallerType: zip
                            NestedInstallerType: portable
                            InstallerSwitches:
                              Silent: --quiet
                            Commands:
                              - acme
                            Installers:
                              - Architecture: x64
                                InstallerUrl: https://dl.acme.local/acme-x64.zip
                                InstallerSha256: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb
                                NestedInstallerFiles:
                                  - RelativeFilePath: bin\acme.exe
                                    PortableCommandAlias: acme
                                InstallerSwitches:
                                  Custom: --corp
                            ManifestType: installer
                            ManifestVersion: 1.10.0
                            """;

        var parsed = WinGetYamlManifestParser.Parse([
            new YamlManifestFileInput("Acme.CliTool.yaml", versionYaml),
            new YamlManifestFileInput("Acme.CliTool.locale.en-US.yaml", defaultLocaleYaml),
            new YamlManifestFileInput("Acme.CliTool.locale.ru-RU.yaml", ruLocaleYaml),
            new YamlManifestFileInput("Acme.CliTool.installer.yaml", installerYaml),
        ]);

        Assert.Equal("Acme.CliTool", parsed.PackageIdentifier);
        Assert.NotNull(parsed.Version.Locales);
        Assert.Single(parsed.Version.Locales);
        Assert.Equal("ru-RU", parsed.Version.Locales[0].PackageLocale);

        var inst = Assert.Single(parsed.Version.Installers!);
        Assert.Equal("zip", inst.InstallerType);
        Assert.Equal("portable", inst.NestedInstallerType);
        Assert.Equal("--quiet", inst.InstallerSwitches?.Silent);
        Assert.Equal("--corp", inst.InstallerSwitches?.Custom);
        Assert.Equal("bin\\acme.exe", inst.NestedInstallerFiles?[0].RelativeFilePath);
        Assert.Contains("acme", inst.Commands!);
    }

    [Theory]
    [InlineData("Contoso.App", "Contoso.*", true)]
    [InlineData("contoso.app.sub", "Contoso.", true)]
    [InlineData("Contoso.App", "Contoso", true)]
    [InlineData("ContosoEvil.App", "Contoso", false)]
    [InlineData("Other.App", "*", true)]
    [InlineData("Other.App", "Contoso.*", false)]
    public void Rbac_MatchesPackagePrefix_EvaluatesCorrectly(string packageId, string prefix, bool expected)
    {
        Assert.Equal(expected, RbacService.MatchesPackagePrefix(packageId, prefix));
    }

    [Theory]
    [InlineData("*", "*", true)]
    [InlineData("*", "Contoso.*", true)]
    [InlineData("Contoso.*", "*", false)]
    [InlineData("Contoso.*", "Contoso.App*", true)]
    [InlineData("Contoso.*", "Contoso.App", true)]
    [InlineData("Contoso.*", "Contoso", false)]
    [InlineData("Contoso.App", "Contoso.App*", false)]
    [InlineData("Contoso.App", "Contoso.App.*", true)]
    [InlineData("Contoso.App", "Contoso.App.Sub", true)]
    [InlineData("Contoso.App", "Contoso.App2", false)]
    public void Rbac_PrefixCovers_PreventsPackagePrefixEscalation(string heldPrefix, string targetPrefix, bool expected)
    {
        Assert.Equal(expected, RbacService.PrefixCovers(heldPrefix, targetPrefix));
    }

    [Fact]
    public void YamlParser_RejectsYamlAliasBomb()
    {
        var aliases = string.Join("\n", Enumerable.Range(0, 40).Select(i => $"  - *a"));
        var bomb = $"""
                    Anchor: &a "payload"
                    Tags:
                    {aliases}
                    """;

        Assert.Throws<ManifestParseException>(() =>
            WinGetYamlManifestParser.Parse([new YamlManifestFileInput("bomb.yaml", bomb)]));
    }

    [Fact]
    public void FeedService_ValidateAndNormalizeCidrs_HandlesValidAndInvalidInputs()
    {
        var normalized = FeedService.ValidateAndNormalizeCidrs(["10.0.0.0/8", "192.168.1.5", "fd00::/48"]);
        Assert.Equal(["10.0.0.0/8", "192.168.1.5/32", "fd00::/48"], normalized);

        Assert.Throws<ArgumentException>(() => FeedService.ValidateAndNormalizeCidrs(["not-a-cidr"]));
    }

    [Fact]
    public void FeedTokenService_GeneratesHighEntropyTokenAndSha512Hash()
    {
        var token1 = FeedTokenService.GenerateRawToken();
        var token2 = FeedTokenService.GenerateRawToken();

        Assert.StartsWith("wk_", token1, StringComparison.Ordinal);
        Assert.NotEqual(token1, token2);
        Assert.True(token1.Length >= 40);

        var hash = FeedTokenService.HashToken(token1);
        Assert.Equal(128, hash.Length);
        Assert.Equal(hash, FeedTokenService.HashToken(token1));
    }

    [Fact]
    public void GpoOnboardingService_GeneratesAdmxRegPowerShellAndIntuneSnippets()
    {
        var svc = new GpoOnboardingService(OptionsFactory.Create(new WingKittyOptions
        {
            PublicBaseUrl = "https://winget.corp.local",
        }));

        var feed = new Feed
        {
            Slug = "corp-prod",
            DisplayName = "Corporate Prod",
            AuthMode = FeedAuthMode.UrlToken,
        };

        var result = svc.Generate(feed, rawToken: "wk_secret_token_123", explicitSource: true);

        Assert.Equal("https://winget.corp.local/s/corp-prod/t/wk_secret_token_123/api", result.SourceUrl);
        Assert.Equal("WingKitty.corp-prod", result.SourceIdentifier);
        Assert.Contains("\"Type\": \"Microsoft.Rest\"", result.AdmxAdditionalSourcesJson, StringComparison.Ordinal);
        Assert.Contains("\"Explicit\": true", result.AdmxAdditionalSourcesJson, StringComparison.Ordinal);
        Assert.Contains("Windows Registry Editor Version 5.00", result.RegistryFileContent, StringComparison.Ordinal);
        Assert.Contains(
            "[HKEY_LOCAL_MACHINE\\SOFTWARE\\Policies\\Microsoft\\Windows\\AppInstaller\\AdditionalSources]",
            result.RegistryFileContent,
            StringComparison.Ordinal);
        Assert.Contains("\"1\"=", result.RegistryFileContent, StringComparison.Ordinal);
        Assert.Contains("winget source add", result.PowerShellScript, StringComparison.Ordinal);
        Assert.Equal("./Device/Vendor/MSFT/Policy/Config/DesktopAppInstaller/EnableAdditionalSources",
            result.IntuneOmaUriPath);
        Assert.Contains("<enabled/>", result.IntuneOmaUriValue, StringComparison.Ordinal);

        // Verify HeaderToken PowerShell output uses single-quoted variable escaping (safe against $(...) injection).
        var headerFeed = new Feed
        {
            Slug = "hdr",
            DisplayName = "Header's Feed",
            AuthMode = FeedAuthMode.HeaderToken,
        };
        var headerResult = svc.Generate(headerFeed, rawToken: "wk_$(calc)'test");
        Assert.Contains("$headerToken = 'wk_$(calc)''test'", headerResult.PowerShellScript, StringComparison.Ordinal);
        Assert.Contains("--header $headerToken", headerResult.PowerShellScript, StringComparison.Ordinal);
    }
}

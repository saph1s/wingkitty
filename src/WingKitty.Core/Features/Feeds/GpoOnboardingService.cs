using System.Text.Json;
using Microsoft.Extensions.Options;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Options;

namespace WingKitty.Core.Features.Feeds;

public sealed class GpoOnboardingService(IOptions<WingKittyOptions> options)
{
    private const string IntuneAdditionalSourcesPath =
        "./Device/Vendor/MSFT/Policy/Config/DesktopAppInstaller/EnableAdditionalSources";

    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };

    public GpoOnboardingResult Generate(
        Feed feed,
        string? rawToken = null,
        bool explicitSource = false,
        string? requestBaseUrl = null)
    {
        var resolvedBaseUrl = !string.IsNullOrWhiteSpace(options.Value.PublicBaseUrl)
            ? options.Value.PublicBaseUrl
            : requestBaseUrl;

        if (string.IsNullOrWhiteSpace(resolvedBaseUrl))
        {
            throw new InvalidOperationException(
                "Either WingKitty:PublicBaseUrl or requestBaseUrl must be provided to generate onboarding snippets.");
        }

        var baseUrl = resolvedBaseUrl.TrimEnd('/');

        var sourceIdentifier = $"WingKitty.{feed.Slug}";
        var tokenSegment = string.IsNullOrWhiteSpace(rawToken) ? "<FEED_TOKEN>" : rawToken.Trim();

        var sourceUrl = feed.AuthMode == FeedAuthMode.UrlToken
            ? $"{baseUrl}/s/{feed.Slug}/t/{tokenSegment}/api"
            : $"{baseUrl}/s/{feed.Slug}/api";

        var sourceEntry = new
        {
            Arg = sourceUrl,
            Data = sourceUrl,
            Identifier = sourceIdentifier,
            Name = feed.DisplayName,
            Type = "Microsoft.Rest",
            Explicit = explicitSource,
            TrustLevel = new[] { "Trusted" },
        };

        var policyModel = new
        {
            Sources = new[] { sourceEntry },
        };

        var admxPretty = JsonSerializer.Serialize(policyModel, PrettyJson);
        var admxCompact = JsonSerializer.Serialize(policyModel, CompactJson);

        var regEscapedJson = admxCompact
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        var registryFile =
            "Windows Registry Editor Version 5.00\r\n\r\n" +
            "[HKEY_LOCAL_MACHINE\\SOFTWARE\\Policies\\Microsoft\\Windows\\AppInstaller]\r\n" +
            "\"EnableAppInstaller\"=dword:00000001\r\n" +
            "\"EnableAdditionalSources\"=dword:00000001\r\n\r\n" +
            "[HKEY_LOCAL_MACHINE\\SOFTWARE\\Policies\\Microsoft\\Windows\\AppInstaller\\AdditionalSources]\r\n" +
            $"\"1\"=\"{regEscapedJson}\"\r\n";

        var psHeaderSetup = feed.AuthMode == FeedAuthMode.HeaderToken
            ? $"$headerToken = '{EscapePsSingleQuoted(tokenSegment)}'\n"
            : string.Empty;
        var psHeaderArg = feed.AuthMode == FeedAuthMode.HeaderToken
            ? " --header $headerToken"
            : string.Empty;

        var psScript =
            $"# Register WingKitty feed '{EscapePsComment(feed.DisplayName)}' ({feed.Slug})\n" +
            $"$sourceName = '{EscapePsSingleQuoted(feed.DisplayName)}'\n" +
            $"$sourceUrl = '{EscapePsSingleQuoted(sourceUrl)}'\n" +
            psHeaderSetup +
            "winget source remove --name $sourceName 2>$null | Out-Null\n" +
            $"winget source add --name $sourceName --arg $sourceUrl --type Microsoft.Rest{psHeaderArg} --accept-source-agreements\n" +
            "winget source update --name $sourceName\n";

        var intuneValue = $"<enabled/><data id=\"AdditionalSources\" value=\"{EscapeXmlAttribute(admxCompact)}\"/>";

        return new GpoOnboardingResult(
            feed.DisplayName,
            sourceIdentifier,
            sourceUrl,
            feed.AuthMode.ToString(),
            admxPretty,
            registryFile,
            psScript,
            IntuneAdditionalSourcesPath,
            intuneValue);
    }

    private static string EscapePsSingleQuoted(string input) =>
        input.Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Replace("'", "''", StringComparison.Ordinal);

    private static string EscapePsComment(string input) =>
        input.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);

    private static string EscapeXmlAttribute(string input) =>
        input
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
}

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WingKitty.Core.Data.Entities;
using WingKitty.Protocol;
using WingKitty.Protocol.Models;

namespace WingKitty.Core.Features.WinGetSearch;

internal sealed record SearchCandidatePackage(
    Guid FeedId,
    string PackageIdentifier,
    string DefaultName,
    string DefaultPublisher,
    List<SearchCandidateVersion> Versions);

internal sealed record SearchCandidateVersion(
    string Version,
    string? Channel,
    string SearchText,
    string[] Tags,
    string[] Monikers,
    string[] Commands,
    string? ManifestJson,
    List<SearchCandidateInstaller> Installers);

internal sealed record SearchCandidateInstaller(
    string InstallerType,
    string? NestedInstallerType,
    string? ProductCode,
    string? UpgradeCode,
    string? PackageFamilyName,
    List<InstallerArpEntryRecord>? ArpEntries);

/// <summary>
/// Pure WinGet search predicate evaluator supporting all 7 <c>MatchType</c> modes,
/// all 11 <c>PackageMatchField</c> targets, market filtering, and continuation offsets.
/// </summary>
public static class WinGetMatchEvaluator
{
    internal static bool MatchesSearchRequest(
        SearchCandidatePackage pkg,
        ManifestSearchRequest request,
        bool hasQuery,
        bool hasInclusions,
        bool hasFilters)
    {
        if (!hasQuery && !hasInclusions && !hasFilters)
            return true;

        var matchedQueryOrInclusion = !hasQuery && !hasInclusions;

        if (hasQuery && MatchesGlobalQuery(pkg, request.Query!))
            matchedQueryOrInclusion = true;

        if (!matchedQueryOrInclusion && hasInclusions)
            matchedQueryOrInclusion = request.Inclusions!.Any(inclusion => MatchesFieldFilter(pkg, inclusion));

        if (!matchedQueryOrInclusion)
            return false;

        return !hasFilters || request.Filters!.All(filter => MatchesFieldFilter(pkg, filter));
    }

    public static bool MatchesMarket(InstallerMarkets? markets, string market)
    {
        if (markets is null)
            return true;

        if (markets.ExcludedMarkets is { Count: > 0 } &&
            markets.ExcludedMarkets.Contains(market, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        if (markets.AllowedMarkets is { Count: > 0 })
            return markets.AllowedMarkets.Contains(market, StringComparer.OrdinalIgnoreCase);

        return true;
    }

    public static bool MatchesText(string? candidate, string keyword, string matchType)
    {
        if (string.IsNullOrEmpty(candidate))
            return false;

        return matchType.ToLowerInvariant() switch
        {
            "exact" => string.Equals(candidate, keyword, StringComparison.Ordinal),
            "caseinsensitive" => string.Equals(candidate, keyword, StringComparison.OrdinalIgnoreCase),
            "startswith" => candidate.StartsWith(keyword, StringComparison.OrdinalIgnoreCase),
            "substring" => candidate.Contains(keyword, StringComparison.OrdinalIgnoreCase),
            "wildcard" => MatchesWildcard(candidate, keyword),
            "fuzzy" or "fuzzysubstring" =>
                candidate.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                ComputeTrigramSimilarity(candidate, keyword) >= 0.25,
            _ => candidate.Contains(keyword, StringComparison.OrdinalIgnoreCase),
        };
    }

    public static bool IsTrigramOrSubstringCompatible(string matchType) =>
        matchType.Equals("Substring", StringComparison.OrdinalIgnoreCase) ||
        matchType.Equals("Fuzzy", StringComparison.OrdinalIgnoreCase) ||
        matchType.Equals("FuzzySubstring", StringComparison.OrdinalIgnoreCase);

    public static int DecodeContinuationOffset(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return 0;

        try
        {
            var padded = token.Replace('-', '+').Replace('_', '/');
            var mod = padded.Length % 4;
            if (mod > 0)
                padded += new string('=', 4 - mod);

            var json = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("o", out var prop) && prop.TryGetInt32(out var offset) && offset > 0)
                return offset;
        }
        catch (FormatException)
        {
            // Ignore malformed continuation tokens
        }
        catch (JsonException)
        {
            // Ignore malformed continuation tokens
        }

        return 0;
    }

    public static string EncodeContinuationOffset(int offset)
    {
        var json = $"{{\"o\":{offset}}}";
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static bool MatchesGlobalQuery(SearchCandidatePackage pkg, SearchRequestMatch match)
    {
        if (string.IsNullOrWhiteSpace(match.KeyWord))
            return true;

        var keyword = match.KeyWord.Trim();
        var matchType = match.MatchType ?? "Substring";

        if (MatchesText(pkg.PackageIdentifier, keyword, matchType) ||
            MatchesText(pkg.DefaultName, keyword, matchType) ||
            MatchesText(pkg.DefaultPublisher, keyword, matchType))
        {
            return true;
        }

        return pkg.Versions.Any(ver =>
            MatchesText(ver.SearchText, keyword, matchType) ||
            ver.Tags.Any(t => MatchesText(t, keyword, matchType)) ||
            ver.Monikers.Any(m => MatchesText(m, keyword, matchType)) ||
            ver.Commands.Any(c => MatchesText(c, keyword, matchType)));
    }

    private static bool MatchesFieldFilter(SearchCandidatePackage pkg, SearchRequestPackageMatchFilter filter)
    {
        var field = filter.PackageMatchField;
        var keyword = filter.RequestMatch?.KeyWord?.Trim();
        var matchType = filter.RequestMatch?.MatchType ?? "CaseInsensitive";

        if (string.IsNullOrWhiteSpace(field) || string.IsNullOrWhiteSpace(keyword))
            return true;

        return field.ToLowerInvariant() switch
        {
            "packageidentifier" => MatchesText(pkg.PackageIdentifier, keyword, matchType),
            "packagename" => MatchesText(pkg.DefaultName, keyword, matchType) ||
                             pkg.Versions.Any(v => v.Installers.Any(i =>
                                 i.ArpEntries?.Any(a => MatchesText(a.DisplayName, keyword, matchType)) == true)),
            "moniker" => pkg.Versions.Any(v => v.Monikers.Any(m => MatchesText(m, keyword, matchType))),
            "command" => pkg.Versions.Any(v => v.Commands.Any(c => MatchesText(c, keyword, matchType))),
            "tag" => pkg.Versions.Any(v => v.Tags.Any(t => MatchesText(t, keyword, matchType))),
            "packagefamilyname" => pkg.Versions.Any(v => v.Installers.Any(i =>
                MatchesText(i.PackageFamilyName, keyword, matchType))),
            "productcode" => pkg.Versions.Any(v => v.Installers.Any(i =>
                MatchesText(i.ProductCode, keyword, matchType) ||
                i.ArpEntries?.Any(a => MatchesText(a.ProductCode, keyword, matchType)) == true)),
            "upgradecode" => pkg.Versions.Any(v => v.Installers.Any(i =>
                MatchesText(i.UpgradeCode, keyword, matchType) ||
                i.ArpEntries?.Any(a => MatchesText(a.UpgradeCode, keyword, matchType)) == true)),
            "normalizedpackagenameandpublisher" => MatchesNormalizedNameAndPublisher(pkg, keyword, matchType),
            "market" => pkg.Versions.Any(v => VersionMatchesMarket(v.ManifestJson, keyword)),
            "hasinstallertype" => pkg.Versions.Any(v => v.Installers.Any(i =>
                MatchesText(i.InstallerType, keyword, matchType) ||
                MatchesText(i.NestedInstallerType, keyword, matchType))),
            _ => true,
        };
    }

    private static bool MatchesNormalizedNameAndPublisher(
        SearchCandidatePackage pkg,
        string keyword,
        string matchType)
    {
        var combined = $"{NormalizeAlphaNumeric(pkg.DefaultName)} {NormalizeAlphaNumeric(pkg.DefaultPublisher)}";
        var normalizedKeyword = NormalizeAlphaNumeric(keyword);
        if (MatchesText(combined, normalizedKeyword, matchType))
            return true;

        return pkg.Versions.Any(v => v.Installers.Any(i =>
            i.ArpEntries?.Any(a =>
                MatchesText(
                    $"{NormalizeAlphaNumeric(a.DisplayName)} {NormalizeAlphaNumeric(a.Publisher)}",
                    normalizedKeyword,
                    matchType)) == true));
    }

    private static string NormalizeAlphaNumeric(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var sb = new StringBuilder(input.Length);
        foreach (var ch in input.Where(char.IsLetterOrDigit))
            sb.Append(char.ToLowerInvariant(ch));

        return sb.ToString();
    }

    private static bool VersionMatchesMarket(string? manifestJson, string market)
    {
        if (string.IsNullOrWhiteSpace(manifestJson))
            return true;

        var parsed = WinGetJsonSerializer.Deserialize<ManifestVersion>(manifestJson);
        if (parsed?.Installers is not { Count: > 0 })
            return true;

        return parsed.Installers.Any(i => MatchesMarket(i.Markets, market));
    }

    private static bool MatchesWildcard(string candidate, string pattern)
    {
        var regexPattern = "^" + Regex.Escape(pattern)
            .Replace("\\*", ".*", StringComparison.Ordinal)
            .Replace("\\?", ".", StringComparison.Ordinal) + "$";
        try
        {
            return Regex.IsMatch(
                candidate,
                regexPattern,
                RegexOptions.IgnoreCase | RegexOptions.NonBacktracking,
                TimeSpan.FromMilliseconds(100));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static double ComputeTrigramSimilarity(string source, string target)
    {
        var a = ExtractTrigrams(source);
        var b = ExtractTrigrams(target);
        if (a.Count == 0 || b.Count == 0)
            return 0;

        var intersection = a.Count(b.Contains);
        var union = a.Count + b.Count - intersection;
        return union == 0 ? 0 : (double)intersection / union;
    }

    private static HashSet<string> ExtractTrigrams(string text)
    {
        var padded = $"  {text.ToLowerInvariant()} ";
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i <= padded.Length - 3; i++)
            set.Add(padded.Substring(i, 3));

        return set;
    }
}

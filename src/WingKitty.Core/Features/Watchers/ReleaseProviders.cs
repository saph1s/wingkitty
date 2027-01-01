using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Options;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Upstream;
using WingKitty.Core.Options;

namespace WingKitty.Core.Features.Watchers;

internal static class ReleaseProviderHelpers
{
    public static string ValidateHeaderToken(string token, string paramName = "token")
    {
        if (token.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
            throw new ArgumentException($"The {paramName} must not contain CR, LF, or null characters.");

        return token.Trim();
    }

    public static void EnsureHttpsForToken(Uri uri, string providerName)
    {
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Refusing to attach a stored access token to non-HTTPS {providerName} URL.");
        }
    }

    public static bool IsHttpOrHttpsUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public static string UnescapeAndValidateSegment(string rawSegment, string label)
    {
        var decoded = Uri.UnescapeDataString(rawSegment);
        if (string.IsNullOrWhiteSpace(decoded) ||
            decoded is "." or ".." ||
            decoded.Contains('/') ||
            decoded.Contains('\\') ||
            HasControlChars(decoded))
        {
            throw new ArgumentException($"Invalid {label} segment.");
        }

        return decoded;
    }

    public static bool HasControlChars(string value)
    {
        foreach (var ch in value)
        {
            if (ch < 0x20 || ch == 0x7f)
                return true;
        }

        return false;
    }
}

public interface IReleaseProvider
{
    UpstreamKind Provider { get; }

    Task<IReadOnlyList<UpstreamReleaseInfo>> ListReleasesAsync(
        string sourceUrl,
        string? secretToken,
        int maxReleases,
        CancellationToken cancellationToken = default);
}

public sealed class GitHubReleaseProvider(
    IHttpClientFactory httpClientFactory,
    IOptions<WingKittyOptions> optionsAccessor) : IReleaseProvider
{
    private const long MaxResponseBytes = 4L * 1024 * 1024;
    private static readonly ConditionalWeakTable<ReleaseAssetInfo, string> AssetApiUrls = new();

    public UpstreamKind Provider => UpstreamKind.GitHub;

    internal static string? GetApiUrl(ReleaseAssetInfo asset) =>
        AssetApiUrls.TryGetValue(asset, out var apiUrl) ? apiUrl : null;

    public async Task<IReadOnlyList<UpstreamReleaseInfo>> ListReleasesAsync(
        string sourceUrl,
        string? secretToken,
        int maxReleases,
        CancellationToken cancellationToken = default)
    {
        var options = optionsAccessor.Value;
        UpstreamHttpClientFactory.EnsureOutboundAllowed(options);

        var apiUri = BuildApiUri(sourceUrl, Math.Clamp(maxReleases, 1, 100));
        string? validatedToken = null;
        if (!string.IsNullOrWhiteSpace(secretToken))
        {
            validatedToken = ReleaseProviderHelpers.ValidateHeaderToken(secretToken, "GitHub access token");
            ReleaseProviderHelpers.EnsureHttpsForToken(apiUri, "GitHub");
        }

        using var client = httpClientFactory.CreateClient(UpstreamHttpClientFactory.HttpClientName);
        using var response = await UpstreamHttpClientFactory.SendWithSafeRedirectsAsync(
            client,
            apiUri,
            options,
            req =>
            {
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
                if (!string.IsNullOrEmpty(validatedToken) &&
                    req.RequestUri is { Scheme: var s } &&
                    s.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", validatedToken);
                }
            },
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"GitHub releases query failed (HTTP {(int)response.StatusCode}).");
        }

        var json = await UpstreamHttpClientFactory.ReadTextBoundedAsync(response, MaxResponseBytes, cancellationToken);
        return ParseReleasesJson(json);
    }

    public static Uri BuildApiUri(string sourceUrl, int perPage = 10)
    {
        var (scheme, authority, owner, repo, isCloud) = ParseRepositoryCoordinates(sourceUrl);
        var apiBase = isCloud ? "https://api.github.com" : $"{scheme}://{authority}/api/v3";
        return new Uri($"{apiBase}/repos/{owner}/{repo}/releases?per_page={perPage}");
    }

    public static (string Scheme, string Authority, string Owner, string Repo, bool IsCloud)
        ParseRepositoryCoordinates(string sourceUrl)
    {
        if (!Uri.TryCreate(sourceUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"Invalid GitHub repository URL: '{UpstreamHttpClientFactory.SanitizeUrlForError(sourceUrl)}'.");
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var isCloud = uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                      uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase);

        // Handle GHE API URLs: /api/v3/repos/{owner}/{repo}/...
        if (segments.Length >= 3 &&
            segments[0].Equals("api", StringComparison.OrdinalIgnoreCase) &&
            segments[1].Equals("v3", StringComparison.OrdinalIgnoreCase) &&
            segments[2].Equals("repos", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length < 5)
            {
                throw new ArgumentException(
                    "GitHub Enterprise API URL must include owner and repository name (/api/v3/repos/owner/repo).");
            }

            var gheOwner = ReleaseProviderHelpers.UnescapeAndValidateSegment(segments[3], "GitHub owner");
            var gheRepo = StripGitSuffix(
                ReleaseProviderHelpers.UnescapeAndValidateSegment(segments[4], "GitHub repository"));
            if (string.IsNullOrWhiteSpace(gheRepo) || gheRepo is "." or "..")
                throw new ArgumentException("GitHub Enterprise API URL repository name cannot be empty.");

            return (
                uri.Scheme,
                uri.Authority,
                Uri.EscapeDataString(gheOwner),
                Uri.EscapeDataString(gheRepo),
                false);
        }

        // Handle GitHub API URLs: /repos/{owner}/{repo}/...
        if (segments.Length >= 3 && segments[0].Equals("repos", StringComparison.OrdinalIgnoreCase))
        {
            var apiOwner = ReleaseProviderHelpers.UnescapeAndValidateSegment(segments[1], "GitHub owner");
            var apiRepo = StripGitSuffix(
                ReleaseProviderHelpers.UnescapeAndValidateSegment(segments[2], "GitHub repository"));
            if (string.IsNullOrWhiteSpace(apiRepo) || apiRepo is "." or "..")
                throw new ArgumentException("GitHub API URL repository name cannot be empty.");

            return (
                uri.Scheme,
                uri.Authority,
                Uri.EscapeDataString(apiOwner),
                Uri.EscapeDataString(apiRepo),
                isCloud);
        }

        if (segments.Length < 2)
        {
            throw new ArgumentException(
                "GitHub URL must include owner and repository name (e.g. https://github.com/owner/repo).");
        }

        var ownerName = ReleaseProviderHelpers.UnescapeAndValidateSegment(segments[0], "GitHub owner");
        var repoName = StripGitSuffix(
            ReleaseProviderHelpers.UnescapeAndValidateSegment(segments[1], "GitHub repository"));
        if (string.IsNullOrWhiteSpace(repoName) || repoName is "." or "..")
            throw new ArgumentException("GitHub repository name cannot be empty.");

        return (
            uri.Scheme,
            uri.Authority,
            Uri.EscapeDataString(ownerName),
            Uri.EscapeDataString(repoName),
            isCloud);
    }

    internal static IReadOnlyList<UpstreamReleaseInfo> ParseReleasesJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Unexpected GitHub releases API response: expected a JSON array.");

            var releases = new List<UpstreamReleaseInfo>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var isDraft = item.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True;
                if (isDraft)
                    continue;

                var tagName = GetString(item, "tag_name");
                if (string.IsNullOrWhiteSpace(tagName))
                    continue;

                var isPrerelease = item.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True;
                var name = GetString(item, "name");
                var publishedAt = TryGetDateTimeOffset(item, "published_at");
                var assets = ParseGitHubAssets(item);

                releases.Add(new UpstreamReleaseInfo(
                    tagName,
                    WatcherRegexHelper.NormalizeReleaseVersion(tagName),
                    name,
                    isPrerelease,
                    publishedAt,
                    assets));
            }

            return releases;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Invalid JSON from GitHub releases API: {ex.Message}", ex);
        }
    }

    private static List<ReleaseAssetInfo> ParseGitHubAssets(JsonElement release)
    {
        var assets = new List<ReleaseAssetInfo>();
        if (!release.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
            return assets;

        foreach (var asset in assetsEl.EnumerateArray())
        {
            var name = GetString(asset, "name");
            var url = GetString(asset, "browser_download_url");
            if (string.IsNullOrWhiteSpace(name) ||
                string.IsNullOrWhiteSpace(url) ||
                !ReleaseProviderHelpers.IsHttpOrHttpsUrl(url))
            {
                continue;
            }

            long? size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var sz) ? sz : null;
            var contentType = GetString(asset, "content_type");
            var info = new ReleaseAssetInfo(name, url, size, contentType);

            var apiUrl = GetString(asset, "url");
            if (!string.IsNullOrWhiteSpace(apiUrl) && ReleaseProviderHelpers.IsHttpOrHttpsUrl(apiUrl))
                AssetApiUrls.AddOrUpdate(info, apiUrl);

            assets.Add(info);
        }

        return assets;
    }

    private static string StripGitSuffix(string name) =>
        name.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset? TryGetDateTimeOffset(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String && v.TryGetDateTimeOffset(out var dt)
            ? dt
            : null;
}

public sealed class GitLabReleaseProvider(
    IHttpClientFactory httpClientFactory,
    IOptions<WingKittyOptions> optionsAccessor) : IReleaseProvider
{
    private const long MaxResponseBytes = 4L * 1024 * 1024;

    public UpstreamKind Provider => UpstreamKind.GitLab;

    public async Task<IReadOnlyList<UpstreamReleaseInfo>> ListReleasesAsync(
        string sourceUrl,
        string? secretToken,
        int maxReleases,
        CancellationToken cancellationToken = default)
    {
        var options = optionsAccessor.Value;
        UpstreamHttpClientFactory.EnsureOutboundAllowed(options);

        var apiUri = BuildApiUri(sourceUrl, Math.Clamp(maxReleases, 1, 100));
        string? validatedToken = null;
        if (!string.IsNullOrWhiteSpace(secretToken))
        {
            validatedToken = ReleaseProviderHelpers.ValidateHeaderToken(secretToken, "GitLab access token");
            ReleaseProviderHelpers.EnsureHttpsForToken(apiUri, "GitLab");
        }

        using var client = httpClientFactory.CreateClient(UpstreamHttpClientFactory.HttpClientName);
        using var response = await UpstreamHttpClientFactory.SendWithSafeRedirectsAsync(
            client,
            apiUri,
            options,
            req =>
            {
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (!string.IsNullOrEmpty(validatedToken) &&
                    req.RequestUri is { Scheme: var s } &&
                    s.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    req.Headers.TryAddWithoutValidation("PRIVATE-TOKEN", validatedToken);
                }
            },
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"GitLab releases query failed (HTTP {(int)response.StatusCode}).");
        }

        var json = await UpstreamHttpClientFactory.ReadTextBoundedAsync(response, MaxResponseBytes, cancellationToken);
        return ParseReleasesJson(json);
    }

    public static Uri BuildApiUri(string sourceUrl, int perPage = 10)
    {
        var (baseApiUri, encodedProject) = ParseProjectCoordinates(sourceUrl);
        return new Uri($"{baseApiUri}/projects/{encodedProject}/releases?per_page={perPage}");
    }

    public static (string BaseApiUri, string EncodedProject) ParseProjectCoordinates(string sourceUrl)
    {
        if (!Uri.TryCreate(sourceUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"Invalid GitLab project URL: '{UpstreamHttpClientFactory.SanitizeUrlForError(sourceUrl)}'.");
        }

        // Reject raw dot-segment traversal before System.Uri collapses "/.." in AbsolutePath.
        var rawPath = ExtractRawPath(sourceUrl.Trim());
        if (HasUnsafePathSegment(rawPath))
        {
            throw new ArgumentException(
                $"Invalid GitLab project URL: unsafe path segment in '{UpstreamHttpClientFactory.SanitizeUrlForError(sourceUrl)}'.");
        }

        var path = uri.AbsolutePath.Trim('/');
        const string apiProjectsPrefix = "api/v4/projects/";
        var apiProjectsIndex = path.IndexOf(apiProjectsPrefix, StringComparison.OrdinalIgnoreCase);
        if (apiProjectsIndex >= 0)
        {
            // Preserve optional GitLab relative-url subpath (e.g., https://corp.local/gitlab/api/v4/projects/...).
            var subpath = string.Empty;
            if (apiProjectsIndex > 0)
            {
                var rawSubpathSegments = path[..apiProjectsIndex]
                    .Trim('/')
                    .Split('/', StringSplitOptions.RemoveEmptyEntries);
                var normalizedSubpathSegments = rawSubpathSegments
                    .Select(s => Uri.EscapeDataString(
                        ReleaseProviderHelpers.UnescapeAndValidateSegment(s, "GitLab subpath")))
                    .ToArray();
                subpath = normalizedSubpathSegments.Length > 0
                    ? "/" + string.Join('/', normalizedSubpathSegments)
                    : string.Empty;
            }

            var afterPrefix = path[(apiProjectsIndex + apiProjectsPrefix.Length)..];
            var projectSegment = afterPrefix.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(projectSegment))
                throw new ArgumentException("Invalid GitLab API projects URL.");

            var decodedProject = Uri.UnescapeDataString(projectSegment);
            if (string.IsNullOrWhiteSpace(decodedProject) ||
                decodedProject.Contains('\\') ||
                ReleaseProviderHelpers.HasControlChars(decodedProject))
            {
                throw new ArgumentException("Invalid GitLab API projects URL.");
            }

            var projectParts = decodedProject.Split('/');
            if (projectParts.Any(seg => string.IsNullOrWhiteSpace(seg) || seg is "." or ".."))
                throw new ArgumentException("Invalid GitLab API projects URL: unsafe project path segment.");

            var normalizedProject = string.Join('/', projectParts);
            return ($"{uri.Scheme}://{uri.Authority}{subpath}/api/v4", Uri.EscapeDataString(normalizedProject));
        }

        // Strip trailing "/-/releases..." when users paste a browser URL.
        var dashIdx = path.IndexOf("/-/", StringComparison.Ordinal);
        if (dashIdx >= 0)
            path = path[..dashIdx];

        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            path = path[..^4];

        if (string.IsNullOrWhiteSpace(path) || !path.Contains('/'))
        {
            throw new ArgumentException(
                "GitLab URL must include namespace and project path (e.g. https://gitlab.example.com/group/project).");
        }

        var rawSegments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length < 2)
        {
            throw new ArgumentException(
                "GitLab URL must include namespace and project path (e.g. https://gitlab.example.com/group/project).");
        }

        var decodedSegments = rawSegments
            .Select(s => ReleaseProviderHelpers.UnescapeAndValidateSegment(s, "GitLab project"))
            .ToArray();
        var joinedPath = string.Join('/', decodedSegments);
        return ($"{uri.Scheme}://{uri.Authority}/api/v4", Uri.EscapeDataString(joinedPath));
    }

    internal static IReadOnlyList<UpstreamReleaseInfo> ParseReleasesJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Unexpected GitLab releases API response: expected a JSON array.");

            var releases = new List<UpstreamReleaseInfo>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var tagName = GetString(item, "tag_name");
                if (string.IsNullOrWhiteSpace(tagName))
                    continue;

                var name = GetString(item, "name");
                var isUpcoming = item.TryGetProperty("upcoming_release", out var up) && up.ValueKind == JsonValueKind.True;
                var releasedAt = TryGetDateTimeOffset(item, "released_at");
                var assets = ParseGitLabAssets(item);

                releases.Add(new UpstreamReleaseInfo(
                    tagName,
                    WatcherRegexHelper.NormalizeReleaseVersion(tagName),
                    name,
                    isUpcoming,
                    releasedAt,
                    assets));
            }

            return releases;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Invalid JSON from GitLab releases API: {ex.Message}", ex);
        }
    }

    private static List<ReleaseAssetInfo> ParseGitLabAssets(JsonElement release)
    {
        var assets = new List<ReleaseAssetInfo>();
        if (!release.TryGetProperty("assets", out var assetsEl) ||
            !assetsEl.TryGetProperty("links", out var linksEl) ||
            linksEl.ValueKind != JsonValueKind.Array)
        {
            return assets;
        }

        foreach (var link in linksEl.EnumerateArray())
        {
            var url = GetString(link, "direct_asset_url") ?? GetString(link, "url");
            var labelName = GetString(link, "name");
            if (string.IsNullOrWhiteSpace(url) || !ReleaseProviderHelpers.IsHttpOrHttpsUrl(url))
                continue;

            var urlFileName = Uri.TryCreate(url, UriKind.Absolute, out var uri)
                ? Path.GetFileName(uri.LocalPath)
                : null;

            // Prefer URL filename when GitLab link name is a human label without an installer extension.
            var name = !string.IsNullOrWhiteSpace(labelName) && WatcherRegexHelper.IsSupportedInstallerExtension(labelName)
                ? labelName
                : !string.IsNullOrWhiteSpace(urlFileName)
                    ? urlFileName
                    : labelName;

            if (string.IsNullOrWhiteSpace(name))
                continue;

            assets.Add(new ReleaseAssetInfo(name, url, SizeBytes: null, ContentType: null));
        }

        return assets;
    }

    private static string ExtractRawPath(string url)
    {
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
            return string.Empty;

        var pathStart = url.IndexOf('/', schemeEnd + 3);
        if (pathStart < 0)
            return string.Empty;

        var queryOrFrag = url.IndexOfAny(['?', '#'], pathStart);
        return queryOrFrag >= 0 ? url[pathStart..queryOrFrag] : url[pathStart..];
    }

    private static bool HasUnsafePathSegment(string rawPath)
    {
        foreach (var segment in rawPath.Split('/'))
        {
            if (segment is "." or "..")
                return true;

            var unescaped = Uri.UnescapeDataString(segment);
            if (unescaped is "." or ".." || unescaped.Contains('\\') || ReleaseProviderHelpers.HasControlChars(unescaped))
                return true;

            if (unescaped.Split('/').Any(part => part is "." or ".."))
                return true;
        }

        return false;
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset? TryGetDateTimeOffset(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String && v.TryGetDateTimeOffset(out var dt)
            ? dt
            : null;
}

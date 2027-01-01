using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Upstream;
using WingKitty.Core.Options;

namespace WingKitty.Core.Features.Watchers;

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

    public UpstreamKind Provider => UpstreamKind.GitHub;

    public async Task<IReadOnlyList<UpstreamReleaseInfo>> ListReleasesAsync(
        string sourceUrl,
        string? secretToken,
        int maxReleases,
        CancellationToken cancellationToken = default)
    {
        var options = optionsAccessor.Value;
        UpstreamHttpClientFactory.EnsureOutboundAllowed(options);

        var apiUri = BuildApiUri(sourceUrl, Math.Clamp(maxReleases, 1, 100));
        using var client = httpClientFactory.CreateClient(UpstreamHttpClientFactory.HttpClientName);
        using var response = await UpstreamHttpClientFactory.SendWithSafeRedirectsAsync(
            client,
            apiUri,
            options,
            req =>
            {
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
                if (!string.IsNullOrWhiteSpace(secretToken))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretToken.Trim());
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

            var gheRepo = StripGitSuffix(segments[4]);
            if (string.IsNullOrWhiteSpace(gheRepo))
                throw new ArgumentException("GitHub Enterprise API URL repository name cannot be empty.");

            return (
                uri.Scheme,
                uri.Authority,
                Uri.EscapeDataString(segments[3]),
                Uri.EscapeDataString(gheRepo),
                false);
        }

        // Handle GitHub API URLs: /repos/{owner}/{repo}/...
        if (segments.Length >= 3 && segments[0].Equals("repos", StringComparison.OrdinalIgnoreCase))
        {
            var apiRepo = StripGitSuffix(segments[2]);
            if (string.IsNullOrWhiteSpace(apiRepo))
                throw new ArgumentException("GitHub API URL repository name cannot be empty.");

            return (
                uri.Scheme,
                uri.Authority,
                Uri.EscapeDataString(segments[1]),
                Uri.EscapeDataString(apiRepo),
                isCloud);
        }

        if (segments.Length < 2)
        {
            throw new ArgumentException(
                "GitHub URL must include owner and repository name (e.g. https://github.com/owner/repo).");
        }

        var repoName = StripGitSuffix(segments[1]);
        if (string.IsNullOrWhiteSpace(repoName))
            throw new ArgumentException("GitHub repository name cannot be empty.");

        return (
            uri.Scheme,
            uri.Authority,
            Uri.EscapeDataString(segments[0]),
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
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                continue;

            long? size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var sz) ? sz : null;
            var contentType = GetString(asset, "content_type");
            assets.Add(new ReleaseAssetInfo(name, url, size, contentType));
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
        using var client = httpClientFactory.CreateClient(UpstreamHttpClientFactory.HttpClientName);
        using var response = await UpstreamHttpClientFactory.SendWithSafeRedirectsAsync(
            client,
            apiUri,
            options,
            req =>
            {
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (!string.IsNullOrWhiteSpace(secretToken))
                    req.Headers.TryAddWithoutValidation("PRIVATE-TOKEN", secretToken.Trim());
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

        var path = uri.AbsolutePath.Trim('/');
        const string apiProjectsPrefix = "api/v4/projects/";
        var apiProjectsIndex = path.IndexOf(apiProjectsPrefix, StringComparison.OrdinalIgnoreCase);
        if (apiProjectsIndex >= 0)
        {
            // Preserve optional GitLab relative-url subpath (e.g., https://corp.local/gitlab/api/v4/projects/...).
            var subpath = apiProjectsIndex > 0 ? "/" + path[..apiProjectsIndex].TrimEnd('/') : string.Empty;
            var afterPrefix = path[(apiProjectsIndex + apiProjectsPrefix.Length)..];
            var projectSegment = afterPrefix.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(projectSegment))
                throw new ArgumentException("Invalid GitLab API projects URL.");

            return ($"{uri.Scheme}://{uri.Authority}{subpath}/api/v4", projectSegment);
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

        return ($"{uri.Scheme}://{uri.Authority}/api/v4", Uri.EscapeDataString(path));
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
            if (string.IsNullOrWhiteSpace(url))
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

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset? TryGetDateTimeOffset(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String && v.TryGetDateTimeOffset(out var dt)
            ? dt
            : null;
}

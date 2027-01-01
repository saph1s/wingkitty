using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using WingKitty.Core.Options;
using WingKitty.Protocol.Yaml;

namespace WingKitty.Core.Features.Upstream;

/// <summary>
/// Fetches official <c>microsoft/winget-pkgs</c> YAML manifest files for a package version
/// via the GitHub Contents API + raw download endpoint, respecting Air-Gap and SSRF guards.
/// </summary>
public sealed class WinGetPkgsManifestFetcher(
    IHttpClientFactory httpClientFactory,
    IOptions<WingKittyOptions> optionsAccessor)
{
    private const int MaxFilesPerVersion = 20;

    public static string BuildManifestDirectoryPath(string packageIdentifier, string version)
    {
        var idSegments = ValidatePathSegments(packageIdentifier, nameof(packageIdentifier), splitOnDot: true);
        var versionSegment = ValidateSingleSegment(version, nameof(version));

        var firstChar = char.ToLowerInvariant(idSegments[0][0]).ToString();
        return string.Join('/', [firstChar, .. idSegments, versionSegment]);
    }

    public async Task<IReadOnlyList<YamlManifestFileInput>> FetchManifestFilesAsync(
        string packageIdentifier,
        string version,
        CancellationToken cancellationToken = default)
    {
        var options = optionsAccessor.Value;
        UpstreamHttpClientFactory.EnsureOutboundAllowed(options);

        var relativeDir = BuildManifestDirectoryPath(packageIdentifier, version);
        var apiBaseUri = ParseTrustedBaseUri(
            options.Upstream.ManifestApiBaseUrl, nameof(options.Upstream.ManifestApiBaseUrl));
        var apiUri = BuildUriWithPathSegments(apiBaseUri, relativeDir);
        var rawBaseUri = ParseTrustedBaseUri(
            options.Upstream.ManifestRawBaseUrl, nameof(options.Upstream.ManifestRawBaseUrl));

        using var client = httpClientFactory.CreateClient(UpstreamHttpClientFactory.HttpClientName);
        using var dirResponse = await UpstreamHttpClientFactory.SendWithSafeRedirectsAsync(
            client,
            apiUri,
            options,
            req =>
            {
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                ApplyOptionalGitHubAuth(req, options.Upstream.GitHubToken);
            },
            cancellationToken);

        if (!dirResponse.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Failed to list upstream manifests for '{packageIdentifier}@{version}' (HTTP {(int)dirResponse.StatusCode}).");
        }

        var dirJson = await UpstreamHttpClientFactory.ReadTextBoundedAsync(
            dirResponse, maxBytes: 1024 * 1024, cancellationToken);
        var entries = ParseGitHubDirectoryListing(dirJson);

        var yamlEntries = entries
            .Where(e => e.IsFile && IsYamlFileName(e.Name))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (yamlEntries.Length == 0)
        {
            throw new KeyNotFoundException(
                $"No YAML manifest files found upstream for '{packageIdentifier}@{version}'.");
        }

        if (yamlEntries.Length > MaxFilesPerVersion)
        {
            throw new InvalidOperationException(
                $"Upstream version '{packageIdentifier}@{version}' contains {yamlEntries.Length} YAML files (limit {MaxFilesPerVersion}).");
        }

        var results = new List<YamlManifestFileInput>(yamlEntries.Length);

        foreach (var entry in yamlEntries)
        {
            var safeFileName = ValidateSingleSegment(entry.Name, "manifestFileName");
            var fallbackUri = BuildUriWithPathSegments(rawBaseUri, $"{relativeDir}/{safeFileName}");
            var fileUri = ResolveSafeDownloadUri(entry.DownloadUrl, fallbackUri.AbsoluteUri, apiBaseUri, rawBaseUri);

            var attachAuth = UpstreamHttpClientFactory.IsSameOrigin(fileUri, apiBaseUri) ||
                             UpstreamHttpClientFactory.IsSameOrigin(fileUri, rawBaseUri);

            using var fileResponse = await UpstreamHttpClientFactory.SendWithSafeRedirectsAsync(
                client,
                fileUri,
                options,
                req =>
                {
                    if (attachAuth)
                        ApplyOptionalGitHubAuth(req, options.Upstream.GitHubToken);
                },
                cancellationToken);

            if (!fileResponse.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"Failed to download upstream manifest '{safeFileName}' (HTTP {(int)fileResponse.StatusCode}).");
            }

            var content = await UpstreamHttpClientFactory.ReadTextBoundedAsync(
                fileResponse, options.Upstream.MaxManifestFileBytes, cancellationToken);
            results.Add(new YamlManifestFileInput(safeFileName, content));
        }

        return results;
    }

    internal static Uri ResolveSafeDownloadUri(
        string? candidateDownloadUrl,
        string fallbackUrl,
        Uri trustedApiOrigin,
        Uri trustedRawOrigin)
    {
        if (!string.IsNullOrWhiteSpace(candidateDownloadUrl) &&
            !HasRawTraversalSegment(candidateDownloadUrl) &&
            Uri.TryCreate(candidateDownloadUrl, UriKind.Absolute, out var candidate) &&
            string.IsNullOrEmpty(candidate.UserInfo) &&
            (candidate.Scheme == Uri.UriSchemeHttps || candidate.Scheme == Uri.UriSchemeHttp) &&
            (IsUnderTrustedOriginAndPath(candidate, trustedRawOrigin) ||
             IsUnderTrustedOriginAndPath(candidate, trustedApiOrigin)))
        {
            return candidate;
        }

        return new Uri(fallbackUrl);
    }

    private static bool HasRawTraversalSegment(string url)
    {
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
            return true;

        var pathStart = url.IndexOf('/', schemeEnd + 3);
        if (pathStart < 0)
            return false;

        var queryOrFrag = url.IndexOfAny(['?', '#'], pathStart);
        var rawPath = queryOrFrag >= 0 ? url[pathStart..queryOrFrag] : url[pathStart..];

        foreach (var segment in rawPath.Split('/'))
        {
            if (segment is "." or "..")
                return true;

            var unescaped = Uri.UnescapeDataString(segment);
            if (unescaped is "." or ".." || unescaped.Contains('/') || unescaped.Contains('\\'))
                return true;
        }

        return false;
    }

    private static bool IsUnderTrustedOriginAndPath(Uri candidate, Uri trustedBase)
    {
        if (!UpstreamHttpClientFactory.IsSameOrigin(candidate, trustedBase))
            return false;

        var basePath = trustedBase.AbsolutePath.TrimEnd('/') + "/";
        if (!candidate.AbsolutePath.StartsWith(basePath, StringComparison.Ordinal))
            return false;

        foreach (var segment in candidate.AbsolutePath.Split('/'))
        {
            if (segment is "." or "..")
                return false;

            var unescaped = Uri.UnescapeDataString(segment);
            if (unescaped is "." or ".." || unescaped.Contains('/') || unescaped.Contains('\\'))
                return false;
        }

        return true;
    }

    private static Uri ParseTrustedBaseUri(string rawBaseUrl, string configName)
    {
        if (!Uri.TryCreate(rawBaseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException($"Invalid upstream configuration URL '{configName}'.");
        }

        var builder = new UriBuilder(uri);
        if (!builder.Path.EndsWith('/'))
            builder.Path += '/';
        return builder.Uri;
    }

    private static Uri BuildUriWithPathSegments(Uri baseUri, string relativePath)
    {
        var builder = new UriBuilder(baseUri);
        var existingPath = builder.Path.TrimEnd('/');
        var escapedRelative = EscapePathSegments(relativePath).TrimStart('/');
        builder.Path = string.IsNullOrEmpty(existingPath)
            ? "/" + escapedRelative
            : $"{existingPath}/{escapedRelative}";
        return builder.Uri;
    }

    private static string[] ValidatePathSegments(string raw, string paramName, bool splitOnDot)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException($"Value for '{paramName}' is required.", paramName);

        var trimmed = raw.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains('\0') || trimmed.Contains(".."))
            throw new ArgumentException($"Invalid path characters in '{paramName}'.", paramName);

        var parts = splitOnDot ? trimmed.Split('.') : [trimmed];
        if (parts.Length == 0 || parts.Any(p => string.IsNullOrWhiteSpace(p) || p is "." or ".."))
            throw new ArgumentException($"Invalid identifier segments in '{paramName}'.", paramName);

        return parts;
    }

    private static string ValidateSingleSegment(string raw, string paramName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException($"Value for '{paramName}' is required.", paramName);

        var trimmed = raw.Trim();
        if (trimmed is "." or ".." ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            trimmed.Contains('\0') ||
            trimmed.Contains(".."))
        {
            throw new ArgumentException($"Invalid path segment in '{paramName}'.", paramName);
        }

        return trimmed;
    }

    private static string EscapePathSegments(string path) =>
        string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    private static bool IsYamlFileName(string name) =>
        name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase);

    private static void ApplyOptionalGitHubAuth(HttpRequestMessage request, string? token)
    {
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
    }

    internal static List<GitHubContentEntry> ParseGitHubDirectoryListing(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Unexpected GitHub Contents API response: expected a JSON array.");

            var entries = new List<GitHubContentEntry>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                var type = item.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString()
                    : null;
                var name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                    ? n.GetString()
                    : null;
                var downloadUrl = item.TryGetProperty("download_url", out var d) && d.ValueKind == JsonValueKind.String
                    ? d.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(name))
                    continue;

                entries.Add(new GitHubContentEntry(
                    name,
                    string.Equals(type, "file", StringComparison.OrdinalIgnoreCase),
                    downloadUrl));
            }

            return entries;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Invalid JSON from GitHub Contents API: {ex.Message}", ex);
        }
    }

    internal sealed record GitHubContentEntry(string Name, bool IsFile, string? DownloadUrl);
}

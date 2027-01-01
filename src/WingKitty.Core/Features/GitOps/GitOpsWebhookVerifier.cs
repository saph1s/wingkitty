using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WingKitty.Core.Data.Enums;

namespace WingKitty.Core.Features.GitOps;

/// <summary>
/// Constant-time webhook authenticator and push-payload extractor for GitHub/Gitea/Forgejo
/// (<c>X-Hub-Signature-256</c>) and GitLab (<c>X-Gitlab-Token</c>).
/// </summary>
public static class GitOpsWebhookVerifier
{
    public static bool VerifySignature(
        UpstreamKind provider,
        string secret,
        ReadOnlySpan<byte> rawBodyBytes,
        string? hubSignature256,
        string? gitlabToken)
    {
        if (string.IsNullOrEmpty(secret))
            return false;

        return provider switch
        {
            UpstreamKind.GitHub => VerifyHmacSha256(secret, rawBodyBytes, hubSignature256),
            UpstreamKind.GitLab => FixedTimeEqualsHashed(secret, gitlabToken),
            _ => false,
        };
    }

    public static bool VerifyHmacSha256(string secret, ReadOnlySpan<byte> rawBodyBytes, string? signatureHeader)
    {
        if (string.IsNullOrWhiteSpace(signatureHeader))
            return false;

        var trimmed = signatureHeader.Trim();
        const string prefix = "sha256=";
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var hex = trimmed[prefix.Length..].Trim();
        if (hex.Length != 64)
            return false;

        byte[] provided;
        try
        {
            provided = Convert.FromHexString(hex);
        }
        catch (FormatException)
        {
            return false;
        }

        var keyBytes = Encoding.UTF8.GetBytes(secret);
        var expected = HMACSHA256.HashData(keyBytes, rawBodyBytes);
        return CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    public static bool IsPushEvent(UpstreamKind provider, string? githubEvent, string? gitlabEvent) =>
        provider switch
        {
            UpstreamKind.GitHub => string.IsNullOrWhiteSpace(githubEvent) ||
                                   githubEvent.Trim().Equals("push", StringComparison.OrdinalIgnoreCase),
            UpstreamKind.GitLab => string.IsNullOrWhiteSpace(gitlabEvent) ||
                                   gitlabEvent.Trim().Equals("Push Hook", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };

    public static GitOpsPushPayload ParsePushPayload(ReadOnlyMemory<byte> rawBodyBytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawBodyBytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Invalid GitOps webhook JSON payload: expected a JSON object.");

            var refValue = root.TryGetProperty("ref", out var r) && r.ValueKind == JsonValueKind.String
                ? r.GetString()
                : null;
            string? branch = null;
            if (!string.IsNullOrWhiteSpace(refValue))
            {
                const string headsPrefix = "refs/heads/";
                branch = refValue.StartsWith(headsPrefix, StringComparison.OrdinalIgnoreCase)
                    ? refValue[headsPrefix.Length..]
                    : refValue;
            }

            var commitSha = GetString(root, "after") ?? GetString(root, "checkout_sha");
            var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (root.TryGetProperty("commits", out var commits) && commits.ValueKind == JsonValueKind.Array)
            {
                foreach (var commit in commits.EnumerateArray())
                {
                    AddYamlPaths(commit, "added", changed);
                    AddYamlPaths(commit, "modified", changed);
                }
            }

            return new GitOpsPushPayload(
                branch, commitSha, changed.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray());
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Invalid GitOps webhook JSON payload: {ex.Message}", ex);
        }
    }

    private static void AddYamlPaths(JsonElement commit, string propName, HashSet<string> target)
    {
        if (!commit.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                continue;

            var raw = item.GetString();
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var normalized = raw.Replace('\\', '/').Trim().TrimStart('/');
            if (HasUnsafePathSegment(normalized))
                continue;

            if (normalized.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) ||
                normalized.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
            {
                target.Add(normalized);
            }
        }
    }

    internal static bool HasUnsafePathSegment(string normalizedPath) =>
        normalizedPath.Contains('\0') ||
        normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(seg => seg is "." or "..");

    // Hash both secrets with SHA-256 before FixedTimeEquals to avoid leaking token length.
    private static bool FixedTimeEqualsHashed(string expected, string? actual)
    {
        if (string.IsNullOrEmpty(actual))
            return false;

        var a = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(actual));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

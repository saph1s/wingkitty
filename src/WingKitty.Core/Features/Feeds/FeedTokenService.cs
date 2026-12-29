using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;

namespace WingKitty.Core.Features.Feeds;

public sealed record FeedTokenValidationResult(
    bool IsValid,
    string? Prefix = null,
    Guid? TokenId = null);

public sealed class FeedTokenService(AppDbContext db, TimeProvider timeProvider)
{
    public static readonly FrozenSet<string> AllowedScopes = new[]
    {
        "feed:read",
        "feed:push",
        "feed:promote",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static string GenerateRawToken()
    {
        // 256 bits of CSPRNG entropy encoded as URL-safe Base64 with a recognizable prefix.
        Span<byte> random = stackalloc byte[32];
        RandomNumberGenerator.Fill(random);
        var encoded = Convert.ToBase64String(random)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return $"wk_{encoded}";
    }

    public static string HashToken(string rawToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawToken);
        var bytes = Encoding.UTF8.GetBytes(rawToken.Trim());
        return Convert.ToHexStringLower(SHA512.HashData(bytes));
    }

    public async Task<IReadOnlyList<FeedTokenDto>> ListTokensAsync(
        Guid feedId,
        CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        var tokens = await db.FeedTokens
            .AsNoTracking()
            .Where(t => t.FeedId == feedId)
            .OrderByDescending(t => t.CreatedAt)
            .ToListAsync(cancellationToken);

        return tokens.Select(t => ToDto(t, now)).ToArray();
    }

    public async Task<IssuedFeedTokenResult> CreateTokenAsync(
        Guid feedId,
        string name,
        string[]? scopes,
        DateTimeOffset? expiresAt,
        Guid? createdByUserId,
        CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        if (expiresAt.HasValue && expiresAt.Value <= now)
            throw new ArgumentException("Token expiration must be in the future.");

        var rawToken = GenerateRawToken();
        var token = new FeedToken
        {
            FeedId = feedId,
            Name = name.Trim(),
            TokenHash = HashToken(rawToken),
            Prefix = rawToken[..Math.Min(12, rawToken.Length)],
            Scopes = NormalizeScopes(scopes),
            ExpiresAt = expiresAt,
            CreatedAt = now,
            CreatedByUserId = createdByUserId,
        };

        db.FeedTokens.Add(token);
        await db.SaveChangesAsync(cancellationToken);

        return new IssuedFeedTokenResult(ToDto(token, now), rawToken);
    }

    public async Task<RotatedFeedTokenResult> RotateTokenAsync(
        Guid feedId,
        Guid tokenId,
        int graceHours,
        Guid? actorUserId,
        CancellationToken cancellationToken = default)
    {
        if (graceHours is < 0 or > 24 * 90)
        {
            throw new ArgumentOutOfRangeException(
                nameof(graceHours),
                "Grace period must be between 0 and 2160 hours (90 days).");
        }

        var oldToken = await db.FeedTokens.FirstOrDefaultAsync(
                           t => t.Id == tokenId && t.FeedId == feedId,
                           cancellationToken)
                       ?? throw new KeyNotFoundException($"Feed token '{tokenId}' was not found.");

        var now = timeProvider.GetUtcNow();
        var graceUntil = now.AddHours(graceHours);
        oldToken.GraceUntil = oldToken.ExpiresAt.HasValue && oldToken.ExpiresAt.Value < graceUntil
            ? oldToken.ExpiresAt.Value
            : graceUntil;

        var rawToken = GenerateRawToken();
        var replacement = new FeedToken
        {
            FeedId = feedId,
            Name = oldToken.Name,
            TokenHash = HashToken(rawToken),
            Prefix = rawToken[..Math.Min(12, rawToken.Length)],
            Scopes = [.. oldToken.Scopes],
            ExpiresAt = oldToken.ExpiresAt,
            CreatedAt = now,
            CreatedByUserId = actorUserId,
        };

        db.FeedTokens.Add(replacement);
        await db.SaveChangesAsync(cancellationToken);

        return new RotatedFeedTokenResult(ToDto(replacement, now), rawToken, ToDto(oldToken, now));
    }

    public async Task RevokeTokenAsync(
        Guid feedId,
        Guid tokenId,
        CancellationToken cancellationToken = default)
    {
        var token = await db.FeedTokens.FirstOrDefaultAsync(
                        t => t.Id == tokenId && t.FeedId == feedId,
                        cancellationToken)
                    ?? throw new KeyNotFoundException($"Feed token '{tokenId}' was not found.");

        db.FeedTokens.Remove(token);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> ValidateTokenAsync(
        Guid feedId,
        string rawToken,
        string requiredScope = "feed:read",
        CancellationToken cancellationToken = default)
    {
        var result = await ValidateTokenWithDetailsAsync(feedId, rawToken, [requiredScope], cancellationToken);
        return result.IsValid;
    }

    public async Task<FeedTokenValidationResult> ValidateTokenWithDetailsAsync(
        Guid feedId,
        string rawToken,
        IReadOnlyList<string> acceptedScopes,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
            return new FeedTokenValidationResult(false);

        var hash = HashToken(rawToken);
        var now = timeProvider.GetUtcNow();

        var token = await db.FeedTokens
            .AsNoTracking()
            .FirstOrDefaultAsync(
                t => t.FeedId == feedId && t.TokenHash == hash,
                cancellationToken);

        if (token is null)
            return new FeedTokenValidationResult(false);

        if (token.ExpiresAt.HasValue && token.ExpiresAt.Value <= now)
            return new FeedTokenValidationResult(false);

        if (token.GraceUntil.HasValue && token.GraceUntil.Value <= now)
            return new FeedTokenValidationResult(false);

        if (token.Scopes.Length == 0 ||
            !acceptedScopes.Any(req => token.Scopes.Contains(req, StringComparer.OrdinalIgnoreCase)))
        {
            return new FeedTokenValidationResult(false);
        }

        // Throttle LastUsedAt writes atomically to avoid write amplification on hot WinGet endpoints.
        var cutoff = now - TimeSpan.FromMinutes(5);
        if (!token.LastUsedAt.HasValue || token.LastUsedAt.Value < cutoff)
        {
            await db.FeedTokens
                .Where(t => t.Id == token.Id && (t.LastUsedAt == null || t.LastUsedAt < cutoff))
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.LastUsedAt, now), cancellationToken);
        }

        return new FeedTokenValidationResult(true, token.Prefix, token.Id);
    }

    private static FeedTokenDto ToDto(FeedToken token, DateTimeOffset now)
    {
        var expired = (token.ExpiresAt.HasValue && token.ExpiresAt.Value <= now) ||
                      (token.GraceUntil.HasValue && token.GraceUntil.Value <= now);

        return new FeedTokenDto(
            token.Id,
            token.FeedId,
            token.Name,
            token.Prefix,
            token.Scopes,
            token.GraceUntil,
            token.ExpiresAt,
            token.LastUsedAt,
            token.CreatedAt,
            expired);
    }

    private static string[] NormalizeScopes(string[]? scopes)
    {
        if (scopes is null || scopes.Length == 0)
            return ["feed:read"];

        var cleaned = scopes
            .Select(s => s.Trim().ToLowerInvariant())
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (cleaned.Length == 0)
            return ["feed:read"];

        var unknown = cleaned.Where(s => !AllowedScopes.Contains(s)).ToArray();
        if (unknown.Length > 0)
            throw new ArgumentException($"Unknown feed token scope(s): {string.Join(", ", unknown)}.");

        return cleaned;
    }
}

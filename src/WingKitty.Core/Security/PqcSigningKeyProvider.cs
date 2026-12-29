using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Options;

namespace WingKitty.Core.Security;

/// <summary>
/// Crypto-agile signing key provider backed by PostgreSQL <c>signing_keys</c>.
/// Prefers native .NET 11 NIST Post-Quantum <c>ML-DSA-65</c> (FIPS 204) when supported by the
/// runtime OpenSSL 3.5+ / CNG provider, with automatic fallback to <c>ES384</c> (ECDSA P-384).
/// Also maintains a compact <c>ES384</c> key for URL-length-bounded CDN tokens.
/// </summary>
public sealed class PqcSigningKeyProvider(
    AppDbContext dbContext,
    IEnvelopeEncryptor encryptor,
    IOptions<WingKittyOptions> options,
    TimeProvider timeProvider) : ISigningKeyProvider
{
    public const string AlgMlDsa65 = "ML-DSA-65";
    public const string AlgEcdsaP384 = "ES384";
    private const string KeyEnvelopePurpose = "SigningKeyPrivate";
    private const long SigningKeyAdvisoryLockId = 749182640192837467L;

    public bool IsPostQuantumSupported => MLDsa.IsSupported;

    public string ActiveAlgorithmName =>
        options.Value.Security.PreferPostQuantumSignatures && MLDsa.IsSupported
            ? AlgMlDsa65
            : AlgEcdsaP384;

    public async Task<SignatureEnvelope> SignAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        var activeKey = await GetOrCreateActiveKeyAsync(ActiveAlgorithmName, cancellationToken);
        return await SignWithKeyAsync(activeKey, payload, cancellationToken);
    }

    public async Task<SignatureEnvelope> SignCompactAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        // CDN query-string tokens require compact signatures (<200 chars), whereas ML-DSA-65 is 4.4 KB.
        var compactKey = await GetOrCreateActiveKeyAsync(AlgEcdsaP384, cancellationToken);
        return await SignWithKeyAsync(compactKey, payload, cancellationToken);
    }

    public async Task<bool> VerifyAsync(
        ReadOnlyMemory<byte> payload,
        SignatureEnvelope signature,
        bool allowRetiredKeys = false,
        CancellationToken cancellationToken = default)
    {
        var query = dbContext.SigningKeys
            .AsNoTracking()
            .Where(k => k.KeyId == signature.KeyId);

        if (!allowRetiredKeys)
            query = query.Where(k => k.Status != SigningKeyStatus.Retired);

        var key = await query.FirstOrDefaultAsync(cancellationToken);

        if (key is null || !string.Equals(key.Algorithm, signature.Algorithm, StringComparison.Ordinal))
            return false;

        return key.Algorithm switch
        {
            AlgMlDsa65 => VerifyMlDsa65(key.PublicKeyPem, payload.Span, signature.Signature),
            AlgEcdsaP384 => VerifyEcdsaP384(key.PublicKeyPem, payload.Span, signature.Signature),
            _ => false,
        };
    }

    public async Task<IReadOnlyList<PublicSigningKeyInfo>> GetPublicKeysAsync(
        CancellationToken cancellationToken = default)
    {
        var keys = await dbContext.SigningKeys
            .AsNoTracking()
            .Where(k => k.Status != SigningKeyStatus.Retired)
            .OrderByDescending(k => k.CreatedAt)
            .ToListAsync(cancellationToken);

        return keys
            .Select(k => new PublicSigningKeyInfo(
                k.KeyId,
                k.Algorithm,
                k.PublicKeyPem,
                IsPostQuantum: k.Algorithm.StartsWith("ML-DSA", StringComparison.Ordinal) ||
                               k.Algorithm.StartsWith("SLH-DSA", StringComparison.Ordinal)))
            .ToArray();
    }

    private async Task<SignatureEnvelope> SignWithKeyAsync(
        SigningKey activeKey,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        var privateKeyBytes = await encryptor.DecryptAsync(
            activeKey.EncryptedPrivateKey,
            KeyEnvelopePurpose,
            cancellationToken);

        try
        {
            var signature = activeKey.Algorithm switch
            {
                AlgMlDsa65 => SignMlDsa65(privateKeyBytes, payload.Span),
                AlgEcdsaP384 => SignEcdsaP384(privateKeyBytes, payload.Span),
                _ => throw new NotSupportedException($"Unsupported signing algorithm '{activeKey.Algorithm}'."),
            };

            return new SignatureEnvelope(activeKey.KeyId, activeKey.Algorithm, signature);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKeyBytes);
        }
    }

    private async Task<SigningKey> GetOrCreateActiveKeyAsync(string algorithm, CancellationToken cancellationToken)
    {
        var active = await dbContext.SigningKeys
            .OrderByDescending(k => k.CreatedAt)
            .FirstOrDefaultAsync(
                k => k.Status == SigningKeyStatus.Active && k.Algorithm == algorithm,
                cancellationToken);

        if (active is not null)
            return active;

        var isRelational = dbContext.Database.IsRelational();
        var ownsTransaction = isRelational && dbContext.Database.CurrentTransaction is null;
        await using var tx = ownsTransaction
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (isRelational)
        {
            await dbContext.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock({SigningKeyAdvisoryLockId})",
                cancellationToken);

            active = await dbContext.SigningKeys
                .OrderByDescending(k => k.CreatedAt)
                .FirstOrDefaultAsync(
                    k => k.Status == SigningKeyStatus.Active && k.Algorithm == algorithm,
                    cancellationToken);
            if (active is not null)
            {
                if (tx is not null)
                    await tx.CommitAsync(cancellationToken);

                return active;
            }
        }

        var now = timeProvider.GetUtcNow();
        var keyId = $"wk-{now:yyyyMMdd}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}";

        var (publicPem, privateBytes) = algorithm switch
        {
            AlgMlDsa65 => GenerateMlDsa65(),
            AlgEcdsaP384 => GenerateEcdsaP384(),
            _ => throw new NotSupportedException($"Unsupported signing algorithm '{algorithm}'."),
        };

        try
        {
            var entity = new SigningKey
            {
                Id = Guid.CreateVersion7(),
                KeyId = keyId,
                Algorithm = algorithm,
                Status = SigningKeyStatus.Active,
                PublicKeyPem = publicPem,
                EncryptedPrivateKey = await encryptor.EncryptAsync(
                    privateBytes,
                    KeyEnvelopePurpose,
                    cancellationToken),
                CreatedAt = now,
            };

            dbContext.SigningKeys.Add(entity);
            await dbContext.SaveChangesAsync(cancellationToken);

            if (tx is not null)
                await tx.CommitAsync(cancellationToken);

            return entity;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateBytes);
        }
    }

    private static (string PublicPem, byte[] PrivatePkcs8) GenerateMlDsa65()
    {
        using var key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
        return (key.ExportSubjectPublicKeyInfoPem(), key.ExportPkcs8PrivateKey());
    }

    private static byte[] SignMlDsa65(byte[] privatePkcs8, ReadOnlySpan<byte> payload)
    {
        using var key = MLDsa.ImportPkcs8PrivateKey(privatePkcs8);
        return key.SignData(payload.ToArray());
    }

    private static bool VerifyMlDsa65(string publicPem, ReadOnlySpan<byte> payload, byte[] signature)
    {
        if (!MLDsa.IsSupported)
            return false;

        using var key = MLDsa.ImportFromPem(publicPem);
        return key.VerifyData(payload, signature);
    }

    private static (string PublicPem, byte[] PrivatePkcs8) GenerateEcdsaP384()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        return (key.ExportSubjectPublicKeyInfoPem(), key.ExportPkcs8PrivateKey());
    }

    private static byte[] SignEcdsaP384(byte[] privatePkcs8, ReadOnlySpan<byte> payload)
    {
        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(privatePkcs8, out _);
        return key.SignData(payload, HashAlgorithmName.SHA384);
    }

    private static bool VerifyEcdsaP384(string publicPem, ReadOnlySpan<byte> payload, byte[] signature)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(publicPem);
        return key.VerifyData(payload, signature, HashAlgorithmName.SHA384);
    }
}

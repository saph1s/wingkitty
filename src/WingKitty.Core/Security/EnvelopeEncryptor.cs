using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using WingKitty.Core.Options;

namespace WingKitty.Core.Security;

/// <summary>
/// Loads and validates the optional 256-bit Master KEK from <c>WingKitty:Security:KekFile</c>.
/// Fails fast on startup if a KEK path is configured but the secret file is missing or malformed.
/// </summary>
public sealed class MasterKekProvider
{
    private readonly byte[]? _masterKek;

    public bool HasExternalKek => _masterKek is not null;

    public MasterKekProvider(IOptions<WingKittyOptions> options)
    {
        var kekFile = options.Value.Security.KekFile;
        if (string.IsNullOrWhiteSpace(kekFile))
            return;

        if (!File.Exists(kekFile))
        {
            throw new FileNotFoundException(
                $"Configured Master KEK file '{kekFile}' (WingKitty:Security:KekFile) was not found.",
                kekFile);
        }

        var raw = File.ReadAllText(kekFile).Trim();
        var keyBytes = Convert.FromBase64String(raw);
        if (keyBytes.Length != 32)
        {
            throw new InvalidOperationException(
                $"Master KEK file '{kekFile}' must contain a base64-encoded 256-bit (32-byte) key.");
        }

        _masterKek = keyBytes;
    }

    internal byte[]? DerivePurposeKey(string purpose)
    {
        if (_masterKek is null)
            return null;

        var info = Encoding.UTF8.GetBytes($"WingKitty.KEK.v1:{purpose}");
        return HKDF.DeriveKey(HashAlgorithmName.SHA512, _masterKek, outputLength: 32, info: info);
    }
}

/// <summary>
/// Quantum-safe (NIST Category 5) symmetric envelope encryptor.
/// Uses a 256-bit Master KEK loaded from a mounted container/K8s secret file (<c>WingKitty__Security__KekFile</c>)
/// with AES-256-GCM + HKDF-SHA512 per-purpose key derivation, or falls back to the
/// PostgreSQL-backed ASP.NET Core Data Protection ring when no external KEK is mounted.
/// </summary>
public sealed class EnvelopeEncryptor(
    MasterKekProvider kekProvider,
    IDataProtectionProvider dataProtectionProvider) : IEnvelopeEncryptor
{
    private const string KekEnvelopePrefix = "wk-aes256gcm-v1:";
    private const string DpEnvelopePrefix = "wk-dp-v1:";
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public bool HasExternalKek => kekProvider.HasExternalKek;

    public ValueTask<string> EncryptAsync(
        ReadOnlyMemory<byte> plaintext,
        string purpose,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        cancellationToken.ThrowIfCancellationRequested();

        var derivedKey = kekProvider.DerivePurposeKey(purpose);
        if (derivedKey is not null)
        {
            try
            {
                var nonce = RandomNumberGenerator.GetBytes(NonceSize);
                var ciphertext = new byte[plaintext.Length];
                var tag = new byte[TagSize];
                var aad = Encoding.UTF8.GetBytes(purpose);

                using var aes = new AesGcm(derivedKey, TagSize);
                aes.Encrypt(nonce, plaintext.Span, ciphertext, tag, aad);

                var combined = new byte[NonceSize + TagSize + ciphertext.Length];
                nonce.CopyTo(combined, 0);
                tag.CopyTo(combined, NonceSize);
                ciphertext.CopyTo(combined, NonceSize + TagSize);

                return ValueTask.FromResult(KekEnvelopePrefix + Convert.ToBase64String(combined));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(derivedKey);
            }
        }

        var protector = dataProtectionProvider.CreateProtector($"WingKitty.Envelope.{purpose}");
        var protectedBytes = protector.Protect(plaintext.ToArray());
        return ValueTask.FromResult(DpEnvelopePrefix + Convert.ToBase64String(protectedBytes));
    }

    public ValueTask<byte[]> DecryptAsync(
        string ciphertext,
        string purpose,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ciphertext);
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        cancellationToken.ThrowIfCancellationRequested();

        if (ciphertext.StartsWith(KekEnvelopePrefix, StringComparison.Ordinal))
        {
            var derivedKey = kekProvider.DerivePurposeKey(purpose)
                             ?? throw new InvalidOperationException(
                                 "Cannot decrypt KEK-protected secret because WingKitty:Security:KekFile (WingKitty__Security__KekFile) is not configured.");

            try
            {
                var combined = Convert.FromBase64String(ciphertext[KekEnvelopePrefix.Length..]);
                if (combined.Length < NonceSize + TagSize)
                    throw new CryptographicException("Corrupted KEK envelope payload.");

                var nonce = combined.AsSpan(0, NonceSize);
                var tag = combined.AsSpan(NonceSize, TagSize);
                var encrypted = combined.AsSpan(NonceSize + TagSize);
                var plaintext = new byte[encrypted.Length];
                var aad = Encoding.UTF8.GetBytes(purpose);

                using var aes = new AesGcm(derivedKey, TagSize);
                aes.Decrypt(nonce, encrypted, tag, plaintext, aad);
                return ValueTask.FromResult(plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(derivedKey);
            }
        }

        if (ciphertext.StartsWith(DpEnvelopePrefix, StringComparison.Ordinal))
        {
            var protector = dataProtectionProvider.CreateProtector($"WingKitty.Envelope.{purpose}");
            var protectedBytes = Convert.FromBase64String(ciphertext[DpEnvelopePrefix.Length..]);
            return ValueTask.FromResult(protector.Unprotect(protectedBytes));
        }

        throw new CryptographicException("Unrecognized envelope encryption format.");
    }
}

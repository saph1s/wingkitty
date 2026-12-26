using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using WingKitty.Core.Options;

namespace WingKitty.Core.Security;

/// <summary>
/// Quantum-safe (NIST Category 5) symmetric envelope encryptor.
/// Uses a 256-bit Master KEK loaded from a mounted container/K8s secret file (<c>WingKitty__Security__KekFile</c>)
/// with AES-256-GCM + HKDF-SHA512 per-purpose key derivation, or falls back to the
/// PostgreSQL-backed ASP.NET Core Data Protection ring when no external KEK is mounted.
/// </summary>
public sealed class EnvelopeEncryptor : IEnvelopeEncryptor
{
    private const string KekEnvelopePrefix = "wk-aes256gcm-v1:";
    private const string DpEnvelopePrefix = "wk-dp-v1:";
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly byte[]? _masterKek;
    private readonly IDataProtectionProvider _dataProtectionProvider;

    public bool HasExternalKek => _masterKek is not null;

    public EnvelopeEncryptor(
        IOptions<WingKittyOptions> options,
        IDataProtectionProvider dataProtectionProvider)
    {
        _dataProtectionProvider = dataProtectionProvider;

        var kekFile = options.Value.Security.KekFile;
        if (!string.IsNullOrWhiteSpace(kekFile) && File.Exists(kekFile))
        {
            var raw = File.ReadAllText(kekFile).Trim();
            var keyBytes = Convert.FromBase64String(raw);
            if (keyBytes.Length != 32)
            {
                throw new InvalidOperationException(
                    $"Master KEK file '{kekFile}' must contain a base64-encoded 256-bit (32-byte) key.");
            }

            _masterKek = keyBytes;
        }
    }

    public ValueTask<string> EncryptAsync(
        ReadOnlyMemory<byte> plaintext,
        string purpose,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        cancellationToken.ThrowIfCancellationRequested();

        if (_masterKek is not null)
        {
            var derivedKey = DerivePurposeKey(_masterKek, purpose);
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

            CryptographicOperations.ZeroMemory(derivedKey);
            return ValueTask.FromResult(KekEnvelopePrefix + Convert.ToBase64String(combined));
        }

        var protector = _dataProtectionProvider.CreateProtector($"WingKitty.Envelope.{purpose}");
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
            if (_masterKek is null)
            {
                throw new InvalidOperationException(
                    "Cannot decrypt KEK-protected secret because WingKitty:Security:KekFile (WingKitty__Security__KekFile) is not configured.");
            }

            var combined = Convert.FromBase64String(ciphertext[KekEnvelopePrefix.Length..]);
            if (combined.Length < NonceSize + TagSize)
                throw new CryptographicException("Corrupted KEK envelope payload.");

            var nonce = combined.AsSpan(0, NonceSize);
            var tag = combined.AsSpan(NonceSize, TagSize);
            var encrypted = combined.AsSpan(NonceSize + TagSize);
            var plaintext = new byte[encrypted.Length];
            var aad = Encoding.UTF8.GetBytes(purpose);
            var derivedKey = DerivePurposeKey(_masterKek, purpose);

            try
            {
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
            var protector = _dataProtectionProvider.CreateProtector($"WingKitty.Envelope.{purpose}");
            var protectedBytes = Convert.FromBase64String(ciphertext[DpEnvelopePrefix.Length..]);
            return ValueTask.FromResult(protector.Unprotect(protectedBytes));
        }

        throw new CryptographicException("Unrecognized envelope encryption format.");
    }

    private static byte[] DerivePurposeKey(byte[] masterKek, string purpose)
    {
        var info = Encoding.UTF8.GetBytes($"WingKitty.KEK.v1:{purpose}");
        return HKDF.DeriveKey(HashAlgorithmName.SHA512, masterKek, outputLength: 32, info: info);
    }
}

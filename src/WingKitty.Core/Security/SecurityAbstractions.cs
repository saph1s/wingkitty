using System.Security.Cryptography;
using System.Text;

namespace WingKitty.Core.Security;

public interface IPasswordHasher
{
    string HashPassword(string password);
    bool VerifyPassword(string password, string encodedHash);
}

public interface IEnvelopeEncryptor
{
    bool HasExternalKek { get; }

    ValueTask<string> EncryptAsync(
        ReadOnlyMemory<byte> plaintext,
        string purpose,
        CancellationToken cancellationToken = default);

    ValueTask<byte[]> DecryptAsync(
        string ciphertext,
        string purpose,
        CancellationToken cancellationToken = default);
}

public static class EnvelopeEncryptorExtensions
{
    extension(IEnvelopeEncryptor encryptor)
    {
        public async ValueTask<string> EncryptStringAsync(
            string plaintext,
            string purpose,
            CancellationToken cancellationToken = default)
        {
            var bytes = Encoding.UTF8.GetBytes(plaintext);
            try
            {
                return await encryptor.EncryptAsync(bytes, purpose, cancellationToken);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }

        public async ValueTask<string> DecryptStringAsync(
            string ciphertext,
            string purpose,
            CancellationToken cancellationToken = default)
        {
            var bytes = await encryptor.DecryptAsync(ciphertext, purpose, cancellationToken);
            try
            {
                return Encoding.UTF8.GetString(bytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }
}

public sealed record SignatureEnvelope(
    string KeyId,
    string Algorithm,
    byte[] Signature);

public sealed record PublicSigningKeyInfo(
    string KeyId,
    string Algorithm,
    string PublicKeyPem,
    bool IsPostQuantum);

public interface ISigningKeyProvider
{
    bool IsPostQuantumSupported { get; }
    string ActiveAlgorithmName { get; }

    Task<SignatureEnvelope> SignAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default);

    Task<SignatureEnvelope> SignCompactAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default);

    Task<bool> VerifyAsync(
        ReadOnlyMemory<byte> payload,
        SignatureEnvelope signature,
        bool allowRetiredKeys = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PublicSigningKeyInfo>> GetPublicKeysAsync(
        CancellationToken cancellationToken = default);
}

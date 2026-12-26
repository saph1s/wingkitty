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

    Task<bool> VerifyAsync(
        ReadOnlyMemory<byte> payload,
        SignatureEnvelope signature,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PublicSigningKeyInfo>> GetPublicKeysAsync(
        CancellationToken cancellationToken = default);
}

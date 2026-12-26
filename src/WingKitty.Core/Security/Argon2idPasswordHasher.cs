using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace WingKitty.Core.Security;

/// <summary>
/// Argon2id password hasher for local break-glass administrator credentials.
/// Encodes parameters in PHC string format: <c>$argon2id$v=19$m=65536,t=3,p=4$&lt;salt&gt;$&lt;hash&gt;</c>.
/// </summary>
public sealed class Argon2idPasswordHasher : IPasswordHasher
{
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const int MemorySizeKb = 65536;
    private const int Iterations = 3;

    private const int DegreeOfParallelism = 4;

    // Cap concurrent 64 MiB Argon2id evaluations to protect container memory under auth floods.
    private static readonly SemaphoreSlim ConcurrencyGate = new(8, 8);

    public string HashPassword(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);

        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = ComputeHash(password, salt, MemorySizeKb, Iterations, DegreeOfParallelism, HashBytes);

        return
            $"$argon2id$v=19$m={MemorySizeKb},t={Iterations},p={DegreeOfParallelism}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public bool VerifyPassword(string password, string encodedHash)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(encodedHash))
            return false;

        var parts = encodedHash.Split('$', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5 ||
            !string.Equals(parts[0], "argon2id", StringComparison.Ordinal) ||
            !string.Equals(parts[1], "v=19", StringComparison.Ordinal))
        {
            return false;
        }

        var memory = 0;
        var iterations = 0;
        var parallelism = 0;

        foreach (var pair in parts[2].Split(','))
        {
            var kv = pair.Split('=');
            if (kv.Length != 2 || !int.TryParse(kv[1], out var val))
                return false;

            switch (kv[0])
            {
                case "m": memory = val; break;
                case "t": iterations = val; break;
                case "p": parallelism = val; break;
                default: return false;
            }
        }

        if (memory is <= 0 or > 512 * 1024 ||
            iterations is <= 0 or > 20 ||
            parallelism is <= 0 or > 16)
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[3]);
            var expected = Convert.FromBase64String(parts[4]);
            var actual = ComputeHash(password, salt, memory, iterations, parallelism, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static byte[] ComputeHash(
        string password,
        byte[] salt,
        int memorySizeKb,
        int iterations,
        int parallelism,
        int hashBytes)
    {
        ConcurrencyGate.Wait();
        try
        {
            using var argon2 = new Argon2id(Encoding.UTF8.GetBytes(password))
            {
                Salt = salt,
                MemorySize = memorySizeKb,
                Iterations = iterations,
                DegreeOfParallelism = parallelism,
            };

            return argon2.GetBytes(hashBytes);
        }
        finally
        {
            ConcurrencyGate.Release();
        }
    }
}

using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using WingKitty.Core.Data;
using WingKitty.Core.Options;
using WingKitty.Core.Security;
using Xunit;

namespace WingKitty.UnitTests.Core;

public sealed class SecurityTests
{
    [Fact]
    public void Argon2idPasswordHasher_HashesAndVerifiesCorrectly()
    {
        var hasher = new Argon2idPasswordHasher();
        var hash = hasher.HashPassword("SuperSecret!2026");

        Assert.StartsWith("$argon2id$v=19$", hash, StringComparison.Ordinal);
        Assert.True(hasher.VerifyPassword("SuperSecret!2026", hash));
        Assert.False(hasher.VerifyPassword("WrongPassword", hash));
    }

    [Fact]
    public async Task EnvelopeEncryptor_WithExternalKek_RoundTripsAndBindsPurpose()
    {
        var ct = TestContext.Current.CancellationToken;
        var kekPath = Path.Combine(Path.GetTempPath(), $"wingkitty-kek-test-{Guid.NewGuid():N}.key");
        try
        {
            var rawKey = RandomNumberGenerator.GetBytes(32);
            await File.WriteAllTextAsync(kekPath, Convert.ToBase64String(rawKey), ct);

            var options = Options.Create(new WingKittyOptions
            {
                Security = new SecurityOptions { KekFile = kekPath },
            });

            var encryptor = new EnvelopeEncryptor(options, new EphemeralDataProtectionProvider());
            Assert.True(encryptor.HasExternalKek);

            var secret = Encoding.UTF8.GetBytes("glpat-super-secret-token");
            var encrypted = await encryptor.EncryptAsync(secret, "WatcherSecret", ct);

            Assert.StartsWith("wk-aes256gcm-v1:", encrypted, StringComparison.Ordinal);
            Assert.Equal(secret, await encryptor.DecryptAsync(encrypted, "WatcherSecret", ct));
            await Assert.ThrowsAnyAsync<CryptographicException>(async () =>
                await encryptor.DecryptAsync(encrypted, "DifferentPurpose", ct));
        }
        finally
        {
            if (File.Exists(kekPath))
                File.Delete(kekPath);
        }
    }

    [Fact]
    public void SystemRoles_OnlyContainValidAtomicPermissions()
    {
        foreach (var role in SystemRoles.All)
        {
            Assert.NotEmpty(role.Permissions);
            Assert.All(role.Permissions, p => Assert.True(Permissions.IsValid(p), $"Invalid permission '{p}'"));
        }

        Assert.Equal(Permissions.All.Count, SystemRoles.SuperAdmin.Permissions.Length);
    }

    [Fact]
    public void AppDbContext_HasNoPendingModelChanges()
    {
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=wingkitty_model_check", npgsql =>
            {
                npgsql.SetPostgresVersion(18, 0);
                npgsql.MigrationsAssembly(typeof(AppDbContext).Assembly.FullName);
            })
            .Options;

        using var db = new AppDbContext(dbOptions);
        Assert.False(db.Database.HasPendingModelChanges());
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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

            var encryptor =
                new EnvelopeEncryptor(new MasterKekProvider(options), new EphemeralDataProtectionProvider());
            Assert.True(encryptor.HasExternalKek);

            var secret = Encoding.UTF8.GetBytes("test-secret-payload-value");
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
    public void MasterKekProvider_ThrowsFileNotFound_WhenConfiguredFileMissing()
    {
        var missingPath = Path.Combine(Path.GetTempPath(), $"wingkitty-nonexistent-{Guid.NewGuid():N}.key");
        var options = Options.Create(new WingKittyOptions
        {
            Security = new SecurityOptions { KekFile = missingPath },
        });

        Assert.Throws<FileNotFoundException>(() => new MasterKekProvider(options));
    }

    [Fact]
    public async Task KekXmlEncryptor_RoundTripsDataProtectionXmlElement()
    {
        var ct = TestContext.Current.CancellationToken;
        var kekPath = Path.Combine(Path.GetTempPath(), $"wingkitty-xml-kek-{Guid.NewGuid():N}.key");
        try
        {
            await File.WriteAllTextAsync(kekPath, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), ct);
            var options = Options.Create(new WingKittyOptions
            {
                Security = new SecurityOptions { KekFile = kekPath },
            });

            var kekProvider = new MasterKekProvider(options);
            var services = new ServiceCollection()
                .AddSingleton(kekProvider)
                .BuildServiceProvider();

            var encryptor = new KekXmlEncryptor(kekProvider);
            var plaintextXml = new XElement("key", new XElement("masterKey", "secret-key-material"));
            var encrypted = encryptor.Encrypt(plaintextXml);

            Assert.Equal(typeof(KekXmlDecryptor), encrypted.DecryptorType);
            Assert.DoesNotContain("secret-key-material", encrypted.EncryptedElement.ToString(),
                StringComparison.Ordinal);

            var decryptor = new KekXmlDecryptor(services);
            var decrypted = decryptor.Decrypt(encrypted.EncryptedElement);
            Assert.Equal("secret-key-material", decrypted.Element("masterKey")?.Value);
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

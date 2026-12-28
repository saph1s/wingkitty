using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Options;
using WingKitty.Core.Security;
using WingKitty.Core.Storage;
using Xunit;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace WingKitty.UnitTests;

public sealed class StorageTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"wk-storage-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public async Task LocalFsBlobStore_PutAndMultipart_ComputesSha256Sha512AndDeduplicates()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new LocalFsBlobStore(_tempRoot);

        var payload = Encoding.UTF8.GetBytes("Hello WingKitty CAS Storage! ".PadRight(4096, 'X'));
        var expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(payload));
        var expectedSha512 = Convert.ToHexStringLower(SHA512.HashData(payload));

        // 1. Direct PutAsync
        using var stream = new MemoryStream(payload);
        var putResult = await store.PutAsync(stream, "app.msi", "application/octet-stream", ct);

        Assert.Equal(expectedSha256, putResult.Sha256);
        Assert.Equal(expectedSha512, putResult.Sha512);
        Assert.Equal(payload.Length, putResult.SizeBytes);
        Assert.Equal($"{expectedSha256[..2]}/{expectedSha256[2..4]}/{expectedSha256}", putResult.StorageKey);
        Assert.True(await store.ExistsAsync(putResult.StorageKey, ct));

        // 2. Chunked Multipart upload of the exact same bytes (out-of-order parts)
        var init = await store.InitiateMultipartUploadAsync(".uploads/test", "application/octet-stream", ct);
        using var part2Stream = new MemoryStream(payload, 2000, payload.Length - 2000);
        using var part1Stream = new MemoryStream(payload, 0, 2000);

        var part2 = await store.UploadPartAsync(init.TempStorageKey, init.UploadId, 2, part2Stream, part2Stream.Length,
            ct);
        var part1 = await store.UploadPartAsync(init.TempStorageKey, init.UploadId, 1, part1Stream, part1Stream.Length,
            ct);

        var completed = await store.CompleteMultipartUploadAsync(
            init.TempStorageKey,
            init.UploadId,
            [part2, part1],
            "app-copy.msi",
            "application/octet-stream",
            ct);

        Assert.Equal(expectedSha256, completed.Sha256);
        Assert.Equal(expectedSha512, completed.Sha512);
        Assert.Equal(putResult.StorageKey, completed.StorageKey);

        // 3. Range read verification
        await using var range = await store.OpenReadRangeAsync(putResult.StorageKey, 6, 14, ct);
        Assert.NotNull(range);
        Assert.True(range.IsPartial);
        Assert.Equal(9, range.ContentLength);

        var slice = new byte[9];
        var bytesRead = await range.Stream.ReadAsync(slice, ct);
        Assert.Equal(9, bytesRead);
        Assert.Equal("WingKitty", Encoding.UTF8.GetString(slice));
    }

    [Fact]
    public async Task BoundedInputStream_ThrowsPayloadTooLarge_WhenStreamExceedsLimit()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = new byte[1024];
        using var inner = new MemoryStream(data);
        await using var bounded = new BoundedInputStream(inner, maxBytes: 512);
        var buf = new byte[256];

        Assert.Equal(256, await bounded.ReadAsync(buf, ct));
        Assert.Equal(256, await bounded.ReadAsync(buf, ct));
        await Assert.ThrowsAsync<PayloadTooLargeException>(async () => { _ = await bounded.ReadAsync(buf, ct); });
    }

    [Fact]
    public async Task LocalFsBlobStore_RejectsPathTraversalKeys()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new LocalFsBlobStore(_tempRoot);

        await Assert.ThrowsAsync<ArgumentException>(() => store.ExistsAsync("../etc/passwd", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ExistsAsync("/etc/passwd", ct));
    }

    [Fact]
    public async Task DownloadUrlGenerator_ProxiedMode_ProtectsAndEnforcesExpiration()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var dp = new EphemeralDataProtectionProvider();
        var store = new LocalFsBlobStore(_tempRoot);
        var opts = OptionsFactory.Create(new WingKittyOptions
        {
            PublicBaseUrl = "https://winget.corp.local",
            Storage = new StorageOptions
            {
                Provider = BlobStorageProvider.Local,
                DeliveryMode = DeliveryMode.Proxied,
                SignedUrlTtlMinutes = 10,
            },
        });

        var generator = new DownloadUrlGenerator(dp, store, new StubSigningKeyProvider(), opts, clock);

        var sha256 = new string('a', 64);
        var feed = new Feed { Slug = "corp", DisplayName = "Corp", DeliveryMode = DeliveryMode.Inherit };
        var package = new Package
        {
            FeedId = feed.Id,
            PackageIdentifier = "Contoso.App",
            DefaultName = "App",
            DefaultPublisher = "Contoso",
        };
        var version = new PackageVersion
        {
            PackageId = package.Id,
            Version = "1.0.0",
            NormalizedVersion = "1",
            DefaultLocale = "en-US",
            ManifestJson = "{}",
            SearchText = "app",
        };
        var installer = new Installer
        {
            PackageVersionId = version.Id,
            Architecture = "x64",
            InstallerType = "msi",
            BlobSha256 = sha256,
            InstallerSha256 = sha256,
        };
        var blob = new Blob
        {
            Sha256 = sha256,
            Sha512 = new string('b', 128),
            StorageKey = BlobStorageKey.ForSha256(sha256),
            SizeBytes = 1024,
            OriginalFileName = "ContosoApp.msi",
            ContentType = "application/octet-stream",
        };

        var url = await generator.GenerateInstallerUrlAsync(feed, package, version, installer, blob, null, ct);
        Assert.NotNull(url);
        Assert.StartsWith("https://winget.corp.local/dl/", url, StringComparison.Ordinal);
        Assert.EndsWith("/ContosoApp.msi", url, StringComparison.Ordinal);

        var token = Uri.UnescapeDataString(url.Split("/dl/")[1].Split('/')[0]);
        Assert.True(generator.TryUnprotectDownloadToken(token, out var payload));
        Assert.NotNull(payload);
        Assert.Equal(sha256, payload.Sha256);
        Assert.Equal(feed.Id, payload.FeedId);
        Assert.Equal("1.0.0", payload.PackageVersion);

        // Advance clock past TTL (10 minutes)
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.False(generator.TryUnprotectDownloadToken(token, out _));
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class StubSigningKeyProvider : ISigningKeyProvider
    {
        public bool IsPostQuantumSupported => false;
        public string ActiveAlgorithmName => "ES384";

        public Task<SignatureEnvelope> SignAsync(ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new SignatureEnvelope("kid-1", "ES384", [1, 2, 3, 4]));

        public Task<SignatureEnvelope> SignCompactAsync(ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new SignatureEnvelope("kid-1", "ES384", [1, 2, 3, 4]));

        public Task<bool> VerifyAsync(ReadOnlyMemory<byte> payload, SignatureEnvelope signature,
            bool allowRetiredKeys = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<IReadOnlyList<PublicSigningKeyInfo>> GetPublicKeysAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PublicSigningKeyInfo>>([]);
    }
}

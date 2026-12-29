using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Options;
using WingKitty.Core.Security;

namespace WingKitty.Core.Storage;

public sealed record DownloadTokenPayload(
    string Sha256,
    Guid FeedId,
    Guid PackageId,
    string PackageVersion,
    string FileName);

public sealed record DownloadUrlTarget(
    Guid FeedId,
    DeliveryMode FeedDeliveryMode,
    Guid PackageId,
    string PackageVersion,
    string? ExternalUrl,
    string? BlobSha256,
    string? BlobStorageKey,
    string? BlobOriginalFileName);

public interface IDownloadUrlGenerator
{
    Task<string?> GenerateInstallerUrlAsync(
        DownloadUrlTarget target,
        string? requestBaseUrl,
        CancellationToken cancellationToken = default);

    Task<string?> GenerateInstallerUrlAsync(
        Feed feed,
        Package package,
        PackageVersion version,
        Installer installer,
        Blob? blob,
        string? requestBaseUrl,
        CancellationToken cancellationToken = default);

    bool TryUnprotectDownloadToken(string token, out DownloadTokenPayload? payload);
}

public sealed class DownloadUrlGenerator(
    IDataProtectionProvider dataProtectionProvider,
    IBlobStore blobStore,
    ISigningKeyProvider signingKeyProvider,
    IOptions<WingKittyOptions> options,
    TimeProvider timeProvider) : IDownloadUrlGenerator
{
    private const string ProtectorPurpose = "WingKitty.Download.v1";

    private readonly ITimeLimitedDataProtector _protector =
        dataProtectionProvider.CreateProtector(ProtectorPurpose).ToTimeLimitedDataProtector();

    public Task<string?> GenerateInstallerUrlAsync(
        Feed feed,
        Package package,
        PackageVersion version,
        Installer installer,
        Blob? blob,
        string? requestBaseUrl,
        CancellationToken cancellationToken = default) =>
        GenerateInstallerUrlAsync(
            new DownloadUrlTarget(
                feed.Id,
                feed.DeliveryMode,
                package.Id,
                version.Version,
                installer.ExternalUrl,
                installer.BlobSha256,
                blob?.StorageKey,
                blob?.OriginalFileName),
            requestBaseUrl,
            cancellationToken);

    public async Task<string?> GenerateInstallerUrlAsync(
        DownloadUrlTarget target,
        string? requestBaseUrl,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(target.BlobSha256) || string.IsNullOrWhiteSpace(target.BlobStorageKey))
            return target.ExternalUrl;

        var opt = options.Value;
        var mode = target.FeedDeliveryMode == DeliveryMode.Inherit
            ? opt.Storage.DeliveryMode
            : target.FeedDeliveryMode;

        if (mode == DeliveryMode.Inherit)
            mode = DeliveryMode.Proxied;

        var ttl = TimeSpan.FromMinutes(Math.Clamp(opt.Storage.SignedUrlTtlMinutes, 1, 1440));
        var safeFileName = BlobStorageKey.SanitizeFileName(target.BlobOriginalFileName);

        if (mode == DeliveryMode.DirectPresigned)
        {
            var presigned = await blobStore.TryCreatePresignedDownloadUrlAsync(
                target.BlobStorageKey,
                safeFileName,
                ttl,
                cancellationToken);
            if (!string.IsNullOrWhiteSpace(presigned))
                return presigned;
        }

        if (mode == DeliveryMode.CdnRedirect && !string.IsNullOrWhiteSpace(opt.Storage.CdnBaseUrl))
        {
            var cdnBase = opt.Storage.CdnBaseUrl.TrimEnd('/');
            var exp = timeProvider.GetUtcNow().Add(ttl).ToUnixTimeSeconds();
            var canonical = $"{target.BlobStorageKey}\n{exp}";
            var signature =
                await signingKeyProvider.SignCompactAsync(Encoding.UTF8.GetBytes(canonical), cancellationToken);
            var sigEncoded = Convert.ToBase64String(signature.Signature)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');

            return
                $"{cdnBase}/{target.BlobStorageKey}?exp={exp}&kid={Uri.EscapeDataString(signature.KeyId)}&sig={sigEncoded}";
        }

        // Default & fallback: Proxied download gateway protected by ASP.NET Core DataProtection (no raw HMAC secret).
        var payload = new DownloadTokenPayload(
            target.BlobSha256,
            target.FeedId,
            target.PackageId,
            target.PackageVersion,
            safeFileName);
        var json = JsonSerializer.Serialize(payload);
        var protectedToken = _protector.Protect(json, timeProvider.GetUtcNow().Add(ttl));
        var baseUrl = ResolveBaseUrl(requestBaseUrl, opt.PublicBaseUrl);

        return $"{baseUrl}/dl/{Uri.EscapeDataString(protectedToken)}/{Uri.EscapeDataString(safeFileName)}";
    }

    public bool TryUnprotectDownloadToken(string token, out DownloadTokenPayload? payload)
    {
        payload = null;
        if (string.IsNullOrWhiteSpace(token))
            return false;

        try
        {
            var json = _protector.Unprotect(token, out var expiration);
            if (expiration <= timeProvider.GetUtcNow())
                return false;

            var parsed = JsonSerializer.Deserialize<DownloadTokenPayload>(json);
            if (parsed is null || !BlobStorageKey.IsValidSha256(parsed.Sha256))
                return false;

            payload = parsed;
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string ResolveBaseUrl(string? requestBaseUrl, string configuredBaseUrl)
    {
        if (!string.IsNullOrWhiteSpace(configuredBaseUrl))
            return configuredBaseUrl.TrimEnd('/');

        if (!string.IsNullOrWhiteSpace(requestBaseUrl))
            return requestBaseUrl.TrimEnd('/');

        throw new InvalidOperationException(
            "Either WingKitty:PublicBaseUrl or requestBaseUrl must be provided to generate download URLs.");
    }
}

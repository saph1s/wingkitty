using WingKitty.Core.Data.Entities;

namespace WingKitty.Core.Features.Packages;

/// <summary>
/// Enforces per-feed <c>RequireAuthenticode</c>, certificate validity windows,
/// and <c>AllowedAuthenticodeThumbprints</c> (SHA-256) policies.
/// </summary>
public static class AuthenticodePolicyValidator
{
    public static void ValidateForFeed(
        Feed feed,
        string? blobSha256,
        InstallerAuthenticodeRecord? authenticode,
        string? installerLabel,
        DateTimeOffset? now = null)
    {
        if (!feed.RequireAuthenticode)
            return;

        var label = string.IsNullOrWhiteSpace(installerLabel) ? "Installer" : $"Installer '{installerLabel}'";

        if (string.IsNullOrWhiteSpace(blobSha256))
        {
            throw new InvalidOperationException(
                $"Feed '{feed.Slug}' requires Authenticode verification, which is only supported for hosted CAS blobs ({label} uses an external URL).");
        }

        if (authenticode is null || !authenticode.IsSigned)
        {
            throw new InvalidOperationException(
                $"Feed '{feed.Slug}' requires Authenticode signatures, but {label} is not signed.");
        }

        if (!authenticode.IsCryptographicallyValid)
        {
            throw new InvalidOperationException(
                $"Feed '{feed.Slug}' rejected {label}: Authenticode cryptographic signature verification failed.");
        }

        var checkTime = now ?? DateTimeOffset.UtcNow;
        if (authenticode.NotAfter.HasValue && authenticode.NotAfter.Value < checkTime)
        {
            throw new InvalidOperationException(
                $"Feed '{feed.Slug}' rejected {label}: signer certificate expired at {authenticode.NotAfter.Value:O}.");
        }

        if (authenticode.NotBefore.HasValue && authenticode.NotBefore.Value > checkTime.AddMinutes(5))
        {
            throw new InvalidOperationException(
                $"Feed '{feed.Slug}' rejected {label}: signer certificate is not valid until {authenticode.NotBefore.Value:O}.");
        }

        if (feed.AllowedAuthenticodeThumbprints.Length > 0)
        {
            var thumbprint = authenticode.Thumbprint?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(thumbprint) ||
                !feed.AllowedAuthenticodeThumbprints.Contains(thumbprint, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Feed '{feed.Slug}' rejected {label}: signer certificate thumbprint '{thumbprint ?? "unknown"}' is not in the feed's allowlist.");
            }

            return;
        }

        if (!authenticode.HasCodeSigningEku)
        {
            throw new InvalidOperationException(
                $"Feed '{feed.Slug}' rejected {label}: signer certificate lacks the Code Signing Extended Key Usage (1.3.6.1.5.5.7.3.3).");
        }

        if (!authenticode.IsChainTrusted)
        {
            throw new InvalidOperationException(
                $"Feed '{feed.Slug}' rejected {label}: signer certificate chain is not trusted by system or configured enterprise root CAs (pin its SHA-256 thumbprint or configure TrustedAuthenticodeRootPaths).");
        }
    }
}

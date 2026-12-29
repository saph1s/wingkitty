using System.Collections.Frozen;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using PeNet;

namespace WingKitty.Analyzers;

/// <summary>
/// Linux-native Authenticode verifier using <see cref="PeNet"/> + .NET 11 <see cref="SignedCms"/>.
/// Verifies both cryptographic CMS signatures AND underlying file content digests (PE Authenticode hash,
/// MS-CFB MSI storage tree digest, and MSIX/APPX <c>AppxSignature.p7x</c> block digests), rejecting
/// weak digest algorithms (MD5/SHA-1) and detecting NIST Post-Quantum signature OIDs.
/// </summary>
public static class AuthenticodeVerifier
{
    private const string SpcIndirectDataOid = "1.3.6.1.4.1.311.2.1.4";
    private const string CodeSigningEkuOid = "1.3.6.1.5.5.7.3.3";
    private const string OidSha256 = "2.16.840.1.101.3.4.2.1";
    private const string OidSha384 = "2.16.840.1.101.3.4.2.2";
    private const string OidSha512 = "2.16.840.1.101.3.4.2.3";
    private const string OidSha1 = "1.3.14.3.2.26";
    private const string OidMd5 = "1.2.840.113549.2.5";
    private const int MaxCustomRootFiles = 256;

    private static readonly FrozenSet<string> SupportedCertExtensions = new[]
    {
        ".pem", ".crt", ".cer", ".der",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static ReadOnlySpan<byte> AppxSignatureMagic => "PKCX"u8;
    private static ReadOnlySpan<byte> AppxDigestMagic => "APPX"u8;

    private static readonly FrozenSet<string> PostQuantumOids = new[]
    {
        // NIST FIPS 204 ML-DSA-44 / ML-DSA-65 / ML-DSA-87
        "2.16.840.1.101.3.4.3.17",
        "2.16.840.1.101.3.4.3.18",
        "2.16.840.1.101.3.4.3.19",
        // NIST FIPS 205 SLH-DSA (SHA2 & SHAKE 128s..256f)
        "2.16.840.1.101.3.4.3.20",
        "2.16.840.1.101.3.4.3.21",
        "2.16.840.1.101.3.4.3.22",
        "2.16.840.1.101.3.4.3.23",
        "2.16.840.1.101.3.4.3.24",
        "2.16.840.1.101.3.4.3.25",
        "2.16.840.1.101.3.4.3.26",
        "2.16.840.1.101.3.4.3.27",
        "2.16.840.1.101.3.4.3.28",
        "2.16.840.1.101.3.4.3.29",
        "2.16.840.1.101.3.4.3.30",
        "2.16.840.1.101.3.4.3.31",
        // HashML-DSA pre-hash variants
        "2.16.840.1.101.3.4.3.32",
        "2.16.840.1.101.3.4.3.33",
        "2.16.840.1.101.3.4.3.34",
        // IETF LAMPS Composite ML-DSA OIDs (draft-ietf-lamps-pq-composite-sigs)
        "1.3.6.1.5.5.7.6.37",
        "1.3.6.1.5.5.7.6.38",
        "1.3.6.1.5.5.7.6.39",
        "1.3.6.1.5.5.7.6.40",
        "1.3.6.1.5.5.7.6.41",
        "1.3.6.1.5.5.7.6.42",
        "1.3.6.1.5.5.7.6.43",
        "1.3.6.1.5.5.7.6.44",
        "1.3.6.1.5.5.7.6.45",
        "1.3.6.1.5.5.7.6.46",
        "1.3.6.1.5.5.7.6.47",
        "1.3.6.1.5.5.7.6.48",
        "1.3.6.1.5.5.7.6.49",
        "1.3.6.1.5.5.7.6.50",
        "1.3.6.1.5.5.7.6.51",
        "1.3.6.1.5.5.7.6.52",
        "1.3.6.1.5.5.7.6.53",
        "1.3.6.1.5.5.7.6.54",
    }.ToFrozenSet(StringComparer.Ordinal);

    public static AuthenticodeSignatureInfo NotSigned { get; } = new(
        IsSigned: false,
        IsCryptographicallyValid: false,
        Subject: null,
        Issuer: null,
        Thumbprint: null,
        SignatureAlgorithmOid: null,
        DigestAlgorithm: null,
        IsPostQuantum: false,
        NotBefore: null,
        NotAfter: null);

    public static bool IsPostQuantumAlgorithmOid(string? oid)
    {
        if (string.IsNullOrWhiteSpace(oid))
            return false;

        var trimmed = oid.Trim();
        return PostQuantumOids.Contains(trimmed) ||
               trimmed.StartsWith("2.16.840.1.114027.80.8.1.", StringComparison.Ordinal);
    }

    public static AuthenticodeSignatureInfo VerifyPeFile(
        PeFile peFile,
        AuthenticodeTrustOptions? trustOptions = null)
    {
        ArgumentNullException.ThrowIfNull(peFile);

        if (peFile.WinCertificate is null)
            return NotSigned;

        var certSpan = peFile.WinCertificate.BCertificate;
        if (certSpan.IsEmpty)
            return NotSigned;

        // Fail closed: PeNet must positively confirm the PE Authenticode digest matches.
        var peDigestValid = peFile.AuthenticodeInfo?.IsAuthenticodeValid == true;
        return VerifyCmsBytes(certSpan.ToArray(), contentHashMatches: peDigestValid, trustOptions: trustOptions);
    }

    public static AuthenticodeSignatureInfo VerifyMsiFile(
        string filePath,
        AuthenticodeTrustOptions? trustOptions = null)
    {
        var digestMatches = CompoundFileSignatureReader.TryVerifyMsiAuthenticode(
            filePath,
            out var pkcs7,
            ExtractSpcDigestAlgorithm,
            ExtractSpcDigestBytes);

        return pkcs7 is { Length: > 0 }
            ? VerifyCmsBytes(pkcs7, contentHashMatches: digestMatches, trustOptions: trustOptions)
            : NotSigned;
    }

    public static AuthenticodeSignatureInfo VerifyAppxSignatureP7x(
        ReadOnlySpan<byte> p7xBytes,
        ReadOnlySpan<byte> contentTypesXmlBytes = default,
        ReadOnlySpan<byte> blockMapXmlBytes = default,
        ReadOnlySpan<byte> codeIntegrityCatBytes = default,
        bool blockMapContentVerified = false,
        AuthenticodeTrustOptions? trustOptions = null)
    {
        if (p7xBytes.Length <= 4 || !p7xBytes[..4].SequenceEqual(AppxSignatureMagic))
            return NotSigned;

        var pkcs7 = p7xBytes[4..].ToArray();
        var digestValid = blockMapContentVerified &&
                          VerifyAppxSignedDigests(
                              pkcs7, contentTypesXmlBytes, blockMapXmlBytes, codeIntegrityCatBytes);
        return VerifyCmsBytes(pkcs7, contentHashMatches: digestValid, trustOptions: trustOptions);
    }

    public static AuthenticodeSignatureInfo VerifyCmsBytes(
        byte[] pkcs7Bytes,
        bool contentHashMatches = true,
        AuthenticodeTrustOptions? trustOptions = null)
    {
        if (pkcs7Bytes.Length == 0)
            return NotSigned;

        try
        {
            var cms = new SignedCms();
            cms.Decode(pkcs7Bytes);

            try
            {
                if (cms.SignerInfos.Count == 0)
                    return NotSigned;

                var signer = SelectBestSigner(cms.SignerInfos);
                var cert = signer.Certificate ?? FindMatchingCertificate(signer, cms.Certificates);

                bool cmsSignatureValid;
                try
                {
                    cms.CheckSignature(verifySignatureOnly: true);
                    cmsSignatureValid = true;
                }
                catch (CryptographicException)
                {
                    cmsSignatureValid = false;
                }

                var digestAlg = NormalizeDigestAlgorithm(signer.DigestAlgorithm);
                var isStrongDigest = !IsWeakDigest(signer.DigestAlgorithm.Value);
                var isValid = cmsSignatureValid && contentHashMatches && isStrongDigest;

                var hasCodeSigningEku = cert is not null && HasCodeSigningEku(cert);
                var isChainTrusted = isValid &&
                                     cert is not null &&
                                     hasCodeSigningEku &&
                                     EvaluateChainTrust(cert, cms.Certificates, trustOptions);

                var sigAlgOid = signer.SignatureAlgorithm.Value ?? cert?.SignatureAlgorithm.Value;
                var isPqc = IsPostQuantumAlgorithmOid(sigAlgOid) ||
                            IsPostQuantumAlgorithmOid(cert?.PublicKey.Oid.Value);

                var thumbprint = cert?.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();
                DateTimeOffset? notBefore = cert is not null
                    ? new DateTimeOffset(cert.NotBefore.ToUniversalTime(), TimeSpan.Zero)
                    : null;
                DateTimeOffset? notAfter = cert is not null
                    ? new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero)
                    : null;

                return new AuthenticodeSignatureInfo(
                    IsSigned: true,
                    IsCryptographicallyValid: isValid,
                    Subject: cert?.Subject,
                    Issuer: cert?.Issuer,
                    Thumbprint: thumbprint,
                    SignatureAlgorithmOid: sigAlgOid,
                    DigestAlgorithm: digestAlg,
                    IsPostQuantum: isPqc,
                    NotBefore: notBefore,
                    NotAfter: notAfter,
                    IsChainTrusted: isChainTrusted,
                    HasCodeSigningEku: hasCodeSigningEku);
            }
            finally
            {
                foreach (var c in cms.Certificates)
                    c.Dispose();
            }
        }
        catch (CryptographicException)
        {
            return new AuthenticodeSignatureInfo(
                IsSigned: true,
                IsCryptographicallyValid: false,
                Subject: null,
                Issuer: null,
                Thumbprint: null,
                SignatureAlgorithmOid: null,
                DigestAlgorithm: null,
                IsPostQuantum: false,
                NotBefore: null,
                NotAfter: null);
        }
    }

    internal static bool TryExtractSpcIndirectData(
        byte[] pkcs7Bytes,
        out HashAlgorithmName digestAlgorithm,
        out byte[] expectedDigest)
    {
        digestAlgorithm = default;
        expectedDigest = [];

        try
        {
            var cms = new SignedCms();
            cms.Decode(pkcs7Bytes);
            try
            {
                if (!string.Equals(cms.ContentInfo.ContentType.Value, SpcIndirectDataOid, StringComparison.Ordinal))
                    return false;

                var reader = new AsnReader(cms.ContentInfo.Content, AsnEncodingRules.BER);
                var rootSeq = reader.ReadSequence();
                // Skip SpcAttributeTypeAndOptionalValue
                _ = rootSeq.ReadEncodedValue();

                // Read DigestInfo ::= SEQUENCE { digestAlgorithm AlgorithmIdentifier, digest OCTET STRING }
                var digestInfo = rootSeq.ReadSequence();
                var algSeq = digestInfo.ReadSequence();
                var oid = algSeq.ReadObjectIdentifier();
                var mapped = MapHashAlgorithm(oid);
                if (mapped is null)
                    return false;

                digestAlgorithm = mapped.Value;
                expectedDigest = digestInfo.ReadOctetString();
                return expectedDigest.Length > 0;
            }
            finally
            {
                foreach (var c in cms.Certificates)
                    c.Dispose();
            }
        }
        catch (Exception ex) when (ex is CryptographicException or AsnContentException)
        {
            return false;
        }
    }

    private static bool VerifyAppxSignedDigests(
        byte[] pkcs7Bytes,
        ReadOnlySpan<byte> contentTypesXmlBytes,
        ReadOnlySpan<byte> blockMapXmlBytes,
        ReadOnlySpan<byte> codeIntegrityCatBytes)
    {
        if (contentTypesXmlBytes.IsEmpty || blockMapXmlBytes.IsEmpty)
            return false;

        if (!TryExtractSpcIndirectData(pkcs7Bytes, out var alg, out var digestBlob))
            return false;

        // APPX/MSIX SpcIndirectDataContent digest starts with ASCII "APPX" followed by 4-byte tag + hash pairs:
        // AXPC (package), AXCD (central directory), AXCT ([Content_Types].xml), AXBM (AppxBlockMap.xml), AXCI (optional).
        var hashLen = GetHashByteLength(alg);
        var entryLen = 4 + hashLen;
        if (hashLen <= 0 ||
            digestBlob.Length < 4 + entryLen ||
            (digestBlob.Length - 4) % entryLen != 0 ||
            !digestBlob.AsSpan(0, 4).SequenceEqual(AppxDigestMagic))
        {
            return false;
        }

        var state = new AppxDigestState(alg, contentTypesXmlBytes, blockMapXmlBytes, codeIntegrityCatBytes);
        for (var offset = 4; offset < digestBlob.Length; offset += entryLen)
        {
            var tag = digestBlob.AsSpan(offset, 4);
            var expected = digestBlob.AsSpan(offset + 4, hashLen);

            if (!VerifyAppxTagDigest(ref state, tag, expected))
                return false;
        }

        return state.MatchedCt && state.MatchedBm && (codeIntegrityCatBytes.IsEmpty || state.MatchedCi);
    }

    private static bool VerifyAppxTagDigest(
        ref AppxDigestState state,
        ReadOnlySpan<byte> tag,
        ReadOnlySpan<byte> expected)
    {
        if (tag.SequenceEqual("AXCT"u8))
        {
            state.MatchedCt = CryptographicOperations.FixedTimeEquals(
                ComputeHash(state.Algorithm, state.ContentTypesXml), expected);
            return state.MatchedCt;
        }

        if (tag.SequenceEqual("AXBM"u8))
        {
            state.MatchedBm = CryptographicOperations.FixedTimeEquals(
                ComputeHash(state.Algorithm, state.BlockMapXml), expected);
            return state.MatchedBm;
        }

        if (tag.SequenceEqual("AXCI"u8))
        {
            state.MatchedCi = !state.CodeIntegrityCat.IsEmpty &&
                              CryptographicOperations.FixedTimeEquals(
                                  ComputeHash(state.Algorithm, state.CodeIntegrityCat), expected);
            return state.MatchedCi;
        }

        // AXPC / AXCD are covered end-to-end by full AppxBlockMap.xml archive verification performed by caller;
        // fail closed on any unknown digest tag.
        return tag.SequenceEqual("AXPC"u8) || tag.SequenceEqual("AXCD"u8);
    }

    private ref struct AppxDigestState(
        HashAlgorithmName algorithm,
        ReadOnlySpan<byte> contentTypesXml,
        ReadOnlySpan<byte> blockMapXml,
        ReadOnlySpan<byte> codeIntegrityCat)
    {
        public HashAlgorithmName Algorithm { get; } = algorithm;
        public ReadOnlySpan<byte> ContentTypesXml { get; } = contentTypesXml;
        public ReadOnlySpan<byte> BlockMapXml { get; } = blockMapXml;
        public ReadOnlySpan<byte> CodeIntegrityCat { get; } = codeIntegrityCat;
        public bool MatchedCt { get; set; }
        public bool MatchedBm { get; set; }
        public bool MatchedCi { get; set; }
    }

    private static bool HasCodeSigningEku(X509Certificate2 cert) =>
        cert.Extensions
            .OfType<X509EnhancedKeyUsageExtension>()
            .Any(ext => ext.EnhancedKeyUsages
                .Cast<Oid>()
                .Any(oid => string.Equals(oid.Value, CodeSigningEkuOid, StringComparison.Ordinal)));

    private static bool EvaluateChainTrust(
        X509Certificate2 cert,
        X509Certificate2Collection embeddedCerts,
        AuthenticodeTrustOptions? trustOptions)
    {
        var checkRevocation = trustOptions?.CheckCertificateRevocation == true;
        if (TryBuildChain(cert, embeddedCerts, customRoots: null, checkRevocation))
            return true;

        var configuredPaths = trustOptions?.TrustedRootCertificatePaths;
        if (configuredPaths is not { Count: > 0 })
            return false;

        var customRoots = LoadTrustedRootCertificates(configuredPaths);
        try
        {
            return customRoots.Count > 0 && TryBuildChain(cert, embeddedCerts, customRoots, checkRevocation);
        }
        finally
        {
            foreach (var root in customRoots)
                root.Dispose();
        }
    }

    private static bool TryBuildChain(
        X509Certificate2 cert,
        X509Certificate2Collection embeddedCerts,
        X509Certificate2Collection? customRoots,
        bool checkRevocation)
    {
        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = checkRevocation
                ? X509RevocationMode.Online
                : X509RevocationMode.NoCheck;
            chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid(CodeSigningEkuOid));

            foreach (var extra in embeddedCerts)
                chain.ChainPolicy.ExtraStore.Add(extra);

            if (customRoots is not null)
            {
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.AddRange(customRoots);
            }
            else
            {
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.System;
            }

            return chain.Build(cert);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static X509Certificate2Collection LoadTrustedRootCertificates(IReadOnlyList<string> paths)
    {
        var roots = new X509Certificate2Collection();
        var loadedFiles = 0;

        foreach (var rawPath in paths.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            if (loadedFiles >= MaxCustomRootFiles)
                break;

            var trimmed = rawPath.Trim();
            if (Directory.Exists(trimmed))
            {
                foreach (var file in EnumerateCertFiles(trimmed))
                {
                    if (loadedFiles >= MaxCustomRootFiles)
                        break;

                    TryImportRootCertificateFile(file, roots);
                    loadedFiles++;
                }
            }
            else if (File.Exists(trimmed))
            {
                TryImportRootCertificateFile(trimmed, roots);
                loadedFiles++;
            }
        }

        return roots;
    }

    private static IEnumerable<string> EnumerateCertFiles(string directoryPath)
    {
        try
        {
            return Directory.EnumerateFiles(directoryPath)
                .Where(f => SupportedCertExtensions.Contains(Path.GetExtension(f)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static void TryImportRootCertificateFile(string filePath, X509Certificate2Collection target)
    {
        try
        {
            var before = target.Count;
            target.ImportFromPemFile(filePath);
            if (target.Count > before)
                return;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException
                                       or ArgumentException)
        {
            // Fall through to binary DER/PKCS7 loading below
        }

        try
        {
            var cert = X509CertificateLoader.LoadCertificateFromFile(filePath);
            target.Add(cert);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            // Ignore unreadable or malformed non-certificate files
        }
    }

    private static HashAlgorithmName? ExtractSpcDigestAlgorithm(byte[] pkcs7Bytes) =>
        TryExtractSpcIndirectData(pkcs7Bytes, out var alg, out _) ? alg : null;

    private static byte[]? ExtractSpcDigestBytes(byte[] pkcs7Bytes) =>
        TryExtractSpcIndirectData(pkcs7Bytes, out _, out var digest) ? digest : null;

    private static SignerInfo SelectBestSigner(SignerInfoCollection signers) =>
        // Prefer the first signer using a strong SHA-2+ digest if dual-signed (SHA-1 + SHA-256).
        signers.Cast<SignerInfo>().FirstOrDefault(s => !IsWeakDigest(s.DigestAlgorithm.Value)) ?? signers[0];

    private static X509Certificate2? FindMatchingCertificate(SignerInfo signer, X509Certificate2Collection certificates)
    {
        if (certificates.Count == 0)
            return null;

        if (signer.SignerIdentifier.Type == SubjectIdentifierType.SubjectKeyIdentifier &&
            signer.SignerIdentifier.Value is string ski)
        {
            var match = certificates.FirstOrDefault(c =>
                c.Extensions.OfType<X509SubjectKeyIdentifierExtension>()
                    .Any(ext => string.Equals(ext.SubjectKeyIdentifier, ski, StringComparison.OrdinalIgnoreCase)));
            if (match is not null)
                return match;
        }

        // Prefer a leaf (non-CA) end-entity certificate over intermediate/root CAs.
        var leaf = certificates.FirstOrDefault(c =>
            c.Extensions.OfType<X509BasicConstraintsExtension>().All(bc => !bc.CertificateAuthority));
        return leaf ?? certificates[0];
    }

    private static bool IsWeakDigest(string? oid) =>
        oid is OidSha1 or OidMd5;

    private static HashAlgorithmName? MapHashAlgorithm(string? oid) =>
        oid switch
        {
            OidSha256 => HashAlgorithmName.SHA256,
            OidSha384 => HashAlgorithmName.SHA384,
            OidSha512 => HashAlgorithmName.SHA512,
            _ => null,
        };

    private static int GetHashByteLength(HashAlgorithmName alg) =>
        alg == HashAlgorithmName.SHA256 ? 32
        : alg == HashAlgorithmName.SHA384 ? 48
        : alg == HashAlgorithmName.SHA512 ? 64
        : 0;

    private static byte[] ComputeHash(HashAlgorithmName alg, ReadOnlySpan<byte> data) =>
        alg == HashAlgorithmName.SHA256 ? SHA256.HashData(data)
        : alg == HashAlgorithmName.SHA384 ? SHA384.HashData(data)
        : SHA512.HashData(data);

    private static string? NormalizeDigestAlgorithm(Oid? oid)
    {
        if (oid is null)
            return null;

        return oid.Value switch
        {
            OidSha256 => "SHA256",
            OidSha384 => "SHA384",
            OidSha512 => "SHA512",
            OidSha1 => "SHA1",
            OidMd5 => "MD5",
            _ => oid.FriendlyName ?? oid.Value,
        };
    }
}

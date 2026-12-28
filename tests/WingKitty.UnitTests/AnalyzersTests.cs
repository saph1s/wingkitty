using System.Buffers.Binary;
using System.Formats.Asn1;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using WingKitty.Analyzers;
using Xunit;

namespace WingKitty.UnitTests;

public sealed class AnalyzersTests
{
    [Fact]
    public void AuthenticodeVerifier_ValidSelfSignedCms_VerifiesAndExtractsMetadata()
    {
        var (cmsBytes, expectedThumbprint) = CreateSelfSignedCms("CN=WingKitty Test Signer");

        var result = AuthenticodeVerifier.VerifyCmsBytes(cmsBytes);

        Assert.True(result.IsSigned);
        Assert.True(result.IsCryptographicallyValid);
        Assert.Contains("WingKitty Test Signer", result.Subject);
        Assert.Equal(expectedThumbprint, result.Thumbprint);
        Assert.Equal("SHA256", result.DigestAlgorithm);
        Assert.False(result.IsPostQuantum);
        Assert.NotNull(result.NotBefore);
        Assert.NotNull(result.NotAfter);
    }

    [Fact]
    public void AuthenticodeVerifier_TamperedCms_FailsCryptographicValidation()
    {
        var (cmsBytes, _) = CreateSelfSignedCms("CN=Tamper Test");
        // Flip a byte near the end inside the signature octet string.
        cmsBytes[^4] ^= 0xFF;

        var result = AuthenticodeVerifier.VerifyCmsBytes(cmsBytes);

        Assert.True(result.IsSigned);
        Assert.False(result.IsCryptographicallyValid);
    }

    [Theory]
    [InlineData("2.16.840.1.101.3.4.3.17", true)]
    [InlineData("2.16.840.1.101.3.4.3.18", true)]
    [InlineData("2.16.840.1.101.3.4.3.19", true)]
    [InlineData("2.16.840.1.101.3.4.3.20", true)]
    [InlineData("1.3.6.1.5.5.7.6.37", true)]
    [InlineData("1.3.6.1.5.5.7.6.2", false)]
    [InlineData("1.2.840.113549.1.1.11", false)]
    [InlineData("1.2.840.10045.4.3.2", false)]
    public void AuthenticodeVerifier_DetectsPostQuantumOids(string oid, bool expectedPqc)
    {
        Assert.Equal(expectedPqc, AuthenticodeVerifier.IsPostQuantumAlgorithmOid(oid));
    }

    [Fact]
    public void MsiBinaryAnalyzer_ParsesPropertyTsvAndSumInfoArchitecture()
    {
        const string tsv =
            "Property\tValue\n" +
            "s72\tl0\n" +
            "Property\tProperty\n" +
            "ProductName\tContoso Agent\n" +
            "Manufacturer\tContoso Corp\n" +
            "ProductVersion\t2.5.1\n" +
            "ProductCode\t{11111111-2222-3333-4444-555555555555}\n" +
            "UpgradeCode\t{99999999-8888-7777-6666-555555555555}\n";

        var props = MsiBinaryAnalyzer.ParsePropertyTable(tsv);
        Assert.Equal("Contoso Agent", props["ProductName"]);
        Assert.Equal("Contoso Corp", props["Manufacturer"]);
        Assert.Equal("2.5.1", props["ProductVersion"]);
        Assert.Equal("{11111111-2222-3333-4444-555555555555}", props["ProductCode"]);
        Assert.Equal("{99999999-8888-7777-6666-555555555555}", props["UpgradeCode"]);

        Assert.Equal("x64", MsiBinaryAnalyzer.ParseSumInfoArchitecture("Title: Installation\nTemplate: x64;1033\n"));
        Assert.Equal("arm64", MsiBinaryAnalyzer.ParseSumInfoArchitecture("Template: Arm64;1033\n"));
        Assert.Equal("x86", MsiBinaryAnalyzer.ParseSumInfoArchitecture("Template: Intel;1033\n"));
    }

    [Fact]
    public void MsixBinaryAnalyzer_ComputePublisherId_MatchesKnownWindowsValue()
    {
        // Canonical Microsoft Store PublisherId vector from Windows AppX packaging spec.
        var id = MsixBinaryAnalyzer.ComputePublisherId(
            "CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US");
        Assert.Equal("8wekyb3d8bbwe", id);
    }

    [Fact]
    public async Task MsixBinaryAnalyzer_ExtractsManifestFamilyNameSignatureAndLogo()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempMsix = Path.Combine(Path.GetTempPath(), $"wk-test-{Guid.NewGuid():N}.msix");
        var tempTampered = Path.Combine(Path.GetTempPath(), $"wk-tampered-{Guid.NewGuid():N}.msix");
        try
        {
            var contentTypesXml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><Types/>"u8.ToArray();
            var blockMapXml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><BlockMap/>"u8.ToArray();
            var (cmsBytes, thumbprint) = CreateAppxSpcSignedCms("CN=\"Contoso, Inc.\", O=\"Contoso, Inc.\"",
                contentTypesXml, blockMapXml);
            var p7x = new byte[4 + cmsBytes.Length];
            "PKCX"u8.CopyTo(p7x);
            cmsBytes.CopyTo(p7x, 4);
            var expectedSigSha = Convert.ToHexStringLower(SHA256.HashData(p7x));

            var fakePng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };

            using (var zip = ZipFile.Open(tempMsix, ZipArchiveMode.Create))
            {
                AddTextEntry(zip, "AppxManifest.xml", """
                                                      <?xml version="1.0" encoding="utf-8"?>
                                                      <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
                                                        <Identity Name="Contoso.DesktopApp" Publisher="CN=Contoso Corp" Version="3.1.0.0" ProcessorArchitecture="x64" />
                                                        <Properties>
                                                          <DisplayName>Contoso Desktop</DisplayName>
                                                          <PublisherDisplayName>Contoso Corporation</PublisherDisplayName>
                                                          <Logo>Assets\Logo.png</Logo>
                                                        </Properties>
                                                      </Package>
                                                      """);
                AddBinaryEntry(zip, "[Content_Types].xml", contentTypesXml);
                AddBinaryEntry(zip, "AppxBlockMap.xml", blockMapXml);
                AddBinaryEntry(zip, "AppxSignature.p7x", p7x);
                AddBinaryEntry(zip, "Assets/Logo.scale-200.png", fakePng);
            }

            var analyzer = new MsixBinaryAnalyzer();
            var result = await analyzer.AnalyzeAsync(tempMsix, "Contoso.msix", ct);

            Assert.Equal("msix", result.DetectedInstallerType);
            Assert.Equal("x64", result.DetectedArchitecture);
            Assert.Equal("Contoso Desktop", result.ProductName);
            Assert.Equal("Contoso Corporation", result.Publisher);
            Assert.Equal("3.1.0.0", result.ProductVersion);
            Assert.StartsWith("Contoso.DesktopApp_", result.PackageFamilyName, StringComparison.Ordinal);
            Assert.Equal(expectedSigSha, result.SignatureSha256);
            Assert.NotNull(result.Authenticode);
            Assert.True(result.Authenticode!.IsSigned);
            Assert.True(result.Authenticode.IsCryptographicallyValid);
            Assert.Equal(thumbprint, result.Authenticode.Thumbprint);
            Assert.Equal(fakePng, result.ExtractedIconPng);

            // Transplanting AppxSignature.p7x onto modified AppxBlockMap.xml MUST fail cryptographic validation!
            using (var badZip = ZipFile.Open(tempTampered, ZipArchiveMode.Create))
            {
                AddBinaryEntry(badZip, "[Content_Types].xml", contentTypesXml);
                AddBinaryEntry(badZip, "AppxBlockMap.xml",
                    "<?xml version=\"1.0\"?><BlockMap tampered=\"true\"/>"u8.ToArray());
                AddBinaryEntry(badZip, "AppxSignature.p7x", p7x);
            }

            var tamperedResult = await analyzer.AnalyzeAsync(tempTampered, "Tampered.msix", ct);
            Assert.NotNull(tamperedResult.Authenticode);
            Assert.True(tamperedResult.Authenticode!.IsSigned);
            Assert.False(tamperedResult.Authenticode.IsCryptographicallyValid);
        }
        finally
        {
            if (File.Exists(tempMsix))
                File.Delete(tempMsix);
            if (File.Exists(tempTampered))
                File.Delete(tempTampered);
        }
    }

    [Fact]
    public async Task ZipSafetyGuard_RejectsPathTraversalAndZipBomb()
    {
        Assert.Throws<InvalidOperationException>(() => ZipSafetyGuard.ValidateAndNormalizeEntryPath("../evil.exe"));
        Assert.Throws<InvalidOperationException>(() =>
            ZipSafetyGuard.ValidateAndNormalizeEntryPath("sub/../../evil.exe"));
        Assert.Throws<InvalidOperationException>(() => ZipSafetyGuard.ValidateAndNormalizeEntryPath("/etc/passwd"));
        Assert.Throws<InvalidOperationException>(() =>
            ZipSafetyGuard.ValidateAndNormalizeEntryPath("C:\\Windows\\cmd.exe"));
        Assert.Throws<InvalidOperationException>(() =>
            ZipSafetyGuard.ValidateAndNormalizeEntryPath("sub/file.msi:ads"));
        Assert.Throws<InvalidOperationException>(() =>
            ZipSafetyGuard.ValidateAndNormalizeEntryPath("sub/.. /evil.exe"));
        Assert.Throws<InvalidOperationException>(() => ZipSafetyGuard.ValidateAndNormalizeEntryPath("sub/CON.txt"));

        // Case-insensitive duplicate entry paths must be rejected to prevent NTFS overwrite attacks.
        var dupZipPath = Path.Combine(Path.GetTempPath(), $"wk-dup-{Guid.NewGuid():N}.zip");
        try
        {
            using (var dupZip = ZipFile.Open(dupZipPath, ZipArchiveMode.Create))
            {
                AddTextEntry(dupZip, "setup.msi", "first");
                AddTextEntry(dupZip, "SETUP.MSI", "second");
            }

            using var readDup = ZipFile.OpenRead(dupZipPath);
            Assert.Throws<InvalidOperationException>(() => ZipSafetyGuard.InspectArchive(readDup));
        }
        finally
        {
            if (File.Exists(dupZipPath))
                File.Delete(dupZipPath);
        }

        var tempZip = Path.Combine(Path.GetTempPath(), $"wk-bomb-{Guid.NewGuid():N}.zip");
        try
        {
            using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                // Highly compressible 4 MiB of zeros triggers compression ratio > 100:1.
                var entry = zip.CreateEntry("zeros.bin", CompressionLevel.SmallestSize);
                await using var s = entry.Open();
                var zeros = new byte[64 * 1024];
                for (var i = 0; i < 64; i++)
                    await s.WriteAsync(zeros, TestContext.Current.CancellationToken);
            }

            using var readZip = ZipFile.OpenRead(tempZip);
            Assert.Throws<InvalidOperationException>(() => ZipSafetyGuard.InspectArchive(readZip));
        }
        finally
        {
            if (File.Exists(tempZip))
                File.Delete(tempZip);
        }
    }

    [Fact]
    public async Task FontBinaryAnalyzer_ExtractsOpenTypeNameTableMetadata()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempFont = Path.Combine(Path.GetTempPath(), $"wk-font-{Guid.NewGuid():N}.ttf");
        try
        {
            await File.WriteAllBytesAsync(tempFont, BuildMinimalSfntFont(
                family: "Contoso Sans",
                publisher: "Contoso Foundry",
                version: "Version 2.104;PS 002.104"), ct);

            var analyzer = new FontBinaryAnalyzer();
            var result = await analyzer.AnalyzeAsync(tempFont, "ContosoSans.ttf", ct);

            Assert.Equal("font", result.DetectedInstallerType);
            Assert.Equal("neutral", result.DetectedArchitecture);
            Assert.Equal("Contoso Sans", result.ProductName);
            Assert.Equal("Contoso Foundry", result.Publisher);
            Assert.Equal("2.104", result.ProductVersion);
        }
        finally
        {
            if (File.Exists(tempFont))
                File.Delete(tempFont);
        }
    }

    [Fact]
    public async Task MsiTransformRepackager_CreatesNestedZipWithSafeTransformsAndRejectsTraversal()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"wk-repack-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var msiPath = Path.Combine(tempDir, "App.msi");
            var mstPath = Path.Combine(tempDir, "Corp.mst");
            var cfgPath = Path.Combine(tempDir, "config.xml");
            var outZip = Path.Combine(tempDir, "out.zip");

            await File.WriteAllBytesAsync(msiPath, "FAKE-MSI-BYTES"u8.ToArray(), ct);
            await File.WriteAllBytesAsync(mstPath, "FAKE-MST-BYTES"u8.ToArray(), ct);
            await File.WriteAllTextAsync(cfgPath, "<cfg/>", ct);

            var result = await MsiTransformRepackager.RepackageAsync(
                new MsiRepackageRequest(
                    new RepackageFileEntry(msiPath, "App.msi"),
                    [new RepackageFileEntry(mstPath, "Corp.mst")],
                    [new RepackageFileEntry(cfgPath, "config/config.xml")]),
                outZip,
                cancellationToken: ct);

            Assert.Equal("msi", result.NestedInstallerType);
            Assert.Equal("App.msi", result.PrimaryMsiRelativePath);
            Assert.Equal("/qn /norestart TRANSFORMS=\"Corp.mst\"", result.RecommendedSilentSwitch);
            Assert.Equal(64, result.Sha256.Length);
            Assert.Equal(128, result.Sha512.Length);
            Assert.Equal(3, result.IncludedRelativePaths.Count);

            // ZipBinaryAnalyzer should also detect the repackaged MSI + MST transforms.
            var registry = new BinaryAnalyzerRegistry();
            var zipAnalysis = await registry.AnalyzeAsync(outZip, result.ZipFileName, ct);
            Assert.NotNull(zipAnalysis);
            Assert.Equal("zip", zipAnalysis.DetectedInstallerType);
            Assert.Equal("msi", zipAnalysis.NestedInstallerType);
            Assert.Contains("App.msi", zipAnalysis.NestedRelativePaths ?? []);
            Assert.Contains("TRANSFORMS=\"Corp.mst\"", zipAnalysis.SuggestedSilentSwitch, StringComparison.Ordinal);

            // Reject traversal & command-injection characters in transform filenames.
            await Assert.ThrowsAsync<InvalidOperationException>(() => MsiTransformRepackager.RepackageAsync(
                new MsiRepackageRequest(
                    new RepackageFileEntry(msiPath, "App.msi"),
                    [new RepackageFileEntry(mstPath, "../evil.mst")]),
                Path.Combine(tempDir, "bad1.zip"),
                cancellationToken: ct));

            await Assert.ThrowsAsync<ArgumentException>(() => MsiTransformRepackager.RepackageAsync(
                new MsiRepackageRequest(
                    new RepackageFileEntry(msiPath, "App.msi"),
                    [new RepackageFileEntry(mstPath, "bad\"quote.mst")]),
                Path.Combine(tempDir, "bad2.zip"),
                cancellationToken: ct));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static (byte[] CmsBytes, string Sha256Thumbprint) CreateSelfSignedCms(string subjectName)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(subjectName, ecdsa, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        using var cert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(30));

        var contentInfo = new ContentInfo("WingKittyAuthenticodeTestPayload"u8.ToArray());
        var signedCms = new SignedCms(contentInfo, detached: false);
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, cert)
        {
            DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"),
            IncludeOption = X509IncludeOption.EndCertOnly,
        };
        signedCms.ComputeSignature(signer);

        var thumbprint = cert.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();
        return (signedCms.Encode(), thumbprint);
    }

    private static (byte[] CmsBytes, string Sha256Thumbprint) CreateAppxSpcSignedCms(
        string subjectName,
        byte[] contentTypesXml,
        byte[] blockMapXml)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(subjectName, ecdsa, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        using var cert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(30));

        // Build APPX digest payload: "APPX" + "AXCT" + SHA256(CT) + "AXBM" + SHA256(BM)
        using var digestMs = new MemoryStream();
        digestMs.Write("APPX"u8);
        digestMs.Write("AXCT"u8);
        digestMs.Write(SHA256.HashData(contentTypesXml));
        digestMs.Write("AXBM"u8);
        digestMs.Write(SHA256.HashData(blockMapXml));

        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence())
                writer.WriteObjectIdentifier("1.3.6.1.4.1.311.2.1.30");

            using (writer.PushSequence())
            {
                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier("2.16.840.1.101.3.4.2.1");
                    writer.WriteNull();
                }

                writer.WriteOctetString(digestMs.ToArray());
            }
        }

        var spcContent = new ContentInfo(new Oid("1.3.6.1.4.1.311.2.1.4"), writer.Encode());
        var signedCms = new SignedCms(spcContent, detached: false);
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, cert)
        {
            DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"),
            IncludeOption = X509IncludeOption.EndCertOnly,
        };
        signedCms.ComputeSignature(signer);

        var thumbprint = cert.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();
        return (signedCms.Encode(), thumbprint);
    }

    private static void AddTextEntry(ZipArchive zip, string path, string text)
    {
        var entry = zip.CreateEntry(path);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(text);
    }

    private static void AddBinaryEntry(ZipArchive zip, string path, byte[] data)
    {
        var entry = zip.CreateEntry(path);
        using var stream = entry.Open();
        stream.Write(data, 0, data.Length);
    }

    private static byte[] BuildMinimalSfntFont(string family, string publisher, string version)
    {
        var records = new (ushort NameId, string Value)[]
        {
            (1, family),
            (5, version),
            (8, publisher),
        };

        var stringStorage = new List<byte>();
        var recBytes = new List<byte>();

        foreach (var (nameId, val) in records)
        {
            var encoded = Encoding.BigEndianUnicode.GetBytes(val);
            var rec = new byte[12];
            BinaryPrimitives.WriteUInt16BigEndian(rec.AsSpan(0, 2), 3); // Windows platform
            BinaryPrimitives.WriteUInt16BigEndian(rec.AsSpan(2, 2), 1); // Unicode BMP
            BinaryPrimitives.WriteUInt16BigEndian(rec.AsSpan(4, 2), 0x0409); // en-US
            BinaryPrimitives.WriteUInt16BigEndian(rec.AsSpan(6, 2), nameId);
            BinaryPrimitives.WriteUInt16BigEndian(rec.AsSpan(8, 2), (ushort)encoded.Length);
            BinaryPrimitives.WriteUInt16BigEndian(rec.AsSpan(10, 2), (ushort)stringStorage.Count);
            recBytes.AddRange(rec);
            stringStorage.AddRange(encoded);
        }

        var nameHeader = new byte[6];
        BinaryPrimitives.WriteUInt16BigEndian(nameHeader.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(nameHeader.AsSpan(2, 2), (ushort)records.Length);
        BinaryPrimitives.WriteUInt16BigEndian(nameHeader.AsSpan(4, 2), (ushort)(6 + recBytes.Count));

        var nameTable = nameHeader.Concat(recBytes).Concat(stringStorage).ToArray();

        // 12-byte offset table + 16-byte single 'name' directory entry -> table starts at offset 28.
        var file = new byte[28 + nameTable.Length];
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(0, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(4, 2), 1); // numTables = 1
        "name"u8.CopyTo(file.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(20, 4), 28u);
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(24, 4), (uint)nameTable.Length);
        nameTable.CopyTo(file, 28);
        return file;
    }
}

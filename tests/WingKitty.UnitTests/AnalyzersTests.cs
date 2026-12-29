using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Globalization;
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
        var tempTamperedBlockMap = Path.Combine(Path.GetTempPath(), $"wk-tampered-bm-{Guid.NewGuid():N}.msix");
        var tempTamperedManifest = Path.Combine(Path.GetTempPath(), $"wk-tampered-mf-{Guid.NewGuid():N}.msix");
        var tempUnlistedFile = Path.Combine(Path.GetTempPath(), $"wk-unlisted-{Guid.NewGuid():N}.msix");
        try
        {
            var manifestXml = """
                              <?xml version="1.0" encoding="utf-8"?>
                              <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
                                <Identity Name="Contoso.DesktopApp" Publisher="CN=Contoso Corp" Version="3.1.0.0" ProcessorArchitecture="x64" />
                                <Properties>
                                  <DisplayName>Contoso Desktop</DisplayName>
                                  <PublisherDisplayName>Contoso Corporation</PublisherDisplayName>
                                  <Logo>Assets\Logo.png</Logo>
                                </Properties>
                              </Package>
                              """;
            var manifestBytes = Encoding.UTF8.GetBytes(manifestXml);
            var fakePng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
            var contentTypesXml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><Types/>"u8.ToArray();
            var blockMapXml = BuildAppxBlockMapXml(
            [
                ("AppxManifest.xml", manifestBytes),
                ("Assets\\Logo.scale-200.png", fakePng),
            ]);
            var (cmsBytes, thumbprint) = CreateAppxSpcSignedCms("CN=\"Contoso, Inc.\", O=\"Contoso, Inc.\"",
                contentTypesXml, blockMapXml);
            var p7x = new byte[4 + cmsBytes.Length];
            "PKCX"u8.CopyTo(p7x);
            cmsBytes.CopyTo(p7x, 4);
            var expectedSigSha = Convert.ToHexStringLower(SHA256.HashData(p7x));

            using (var zip = ZipFile.Open(tempMsix, ZipArchiveMode.Create))
            {
                AddBinaryEntry(zip, "AppxManifest.xml", manifestBytes);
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

            // 1. Transplanting AppxSignature.p7x onto modified AppxBlockMap.xml MUST fail validation.
            using (var badZip = ZipFile.Open(tempTamperedBlockMap, ZipArchiveMode.Create))
            {
                AddBinaryEntry(badZip, "[Content_Types].xml", contentTypesXml);
                AddBinaryEntry(badZip, "AppxBlockMap.xml",
                    "<?xml version=\"1.0\"?><BlockMap tampered=\"true\"/>"u8.ToArray());
                AddBinaryEntry(badZip, "AppxSignature.p7x", p7x);
            }

            var tamperedBmResult = await analyzer.AnalyzeAsync(tempTamperedBlockMap, "Tampered.msix", ct);
            Assert.True(tamperedBmResult.Authenticode!.IsSigned);
            Assert.False(tamperedBmResult.Authenticode.IsCryptographicallyValid);

            // 2. Keeping [Content_Types].xml, AppxBlockMap.xml, and AppxSignature.p7x untouched while
            //    tampering with AppxManifest.xml MUST fail block-hash verification.
            using (var badManifestZip = ZipFile.Open(tempTamperedManifest, ZipArchiveMode.Create))
            {
                AddBinaryEntry(badManifestZip, "AppxManifest.xml",
                    Encoding.UTF8.GetBytes(manifestXml.Replace("3.1.0.0", "9.9.9.9", StringComparison.Ordinal)));
                AddBinaryEntry(badManifestZip, "[Content_Types].xml", contentTypesXml);
                AddBinaryEntry(badManifestZip, "AppxBlockMap.xml", blockMapXml);
                AddBinaryEntry(badManifestZip, "AppxSignature.p7x", p7x);
                AddBinaryEntry(badManifestZip, "Assets/Logo.scale-200.png", fakePng);
            }

            var tamperedManifestResult = await analyzer.AnalyzeAsync(tempTamperedManifest, "TamperedMf.msix", ct);
            Assert.True(tamperedManifestResult.Authenticode!.IsSigned);
            Assert.False(tamperedManifestResult.Authenticode.IsCryptographicallyValid);

            // 3. Injecting an unlisted payload file not covered by AppxBlockMap.xml MUST fail validation.
            using (var unlistedZip = ZipFile.Open(tempUnlistedFile, ZipArchiveMode.Create))
            {
                AddBinaryEntry(unlistedZip, "AppxManifest.xml", manifestBytes);
                AddBinaryEntry(unlistedZip, "[Content_Types].xml", contentTypesXml);
                AddBinaryEntry(unlistedZip, "AppxBlockMap.xml", blockMapXml);
                AddBinaryEntry(unlistedZip, "AppxSignature.p7x", p7x);
                AddBinaryEntry(unlistedZip, "Assets/Logo.scale-200.png", fakePng);
                AddBinaryEntry(unlistedZip, "evil.exe", "MZ-UNLISTED"u8.ToArray());
            }

            var unlistedResult = await analyzer.AnalyzeAsync(tempUnlistedFile, "Unlisted.msix", ct);
            Assert.True(unlistedResult.Authenticode!.IsSigned);
            Assert.False(unlistedResult.Authenticode.IsCryptographicallyValid);
        }
        finally
        {
            foreach (var p in new[] { tempMsix, tempTamperedBlockMap, tempTamperedManifest, tempUnlistedFile })
            {
                if (File.Exists(p))
                    File.Delete(p);
            }
        }
    }

    [Fact]
    public void AuthenticodeVerifier_EvaluatesCodeSigningEkuAndCustomTrustedRootChain()
    {
        var tempRootPem = Path.Combine(Path.GetTempPath(), $"wk-root-ca-{Guid.NewGuid():N}.pem");
        try
        {
            using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var rootReq = new CertificateRequest("CN=WingKitty Enterprise Root CA", rootKey, HashAlgorithmName.SHA256);
            rootReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            rootReq.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            var now = DateTimeOffset.UtcNow;
            using var rootCert = rootReq.CreateSelfSigned(now.AddMinutes(-10), now.AddDays(365));
            File.WriteAllText(tempRootPem, rootCert.ExportCertificatePem());

            var trustOptions = new AuthenticodeTrustOptions([tempRootPem]);

            // Leaf cert WITH Code Signing EKU (1.3.6.1.5.5.7.3.3) signed by Enterprise Root CA
            var codeSignCms = CreateCaIssuedCms(rootCert, "CN=Contoso Code Signer", "1.3.6.1.5.5.7.3.3");
            var untrustedResult = AuthenticodeVerifier.VerifyCmsBytes(codeSignCms);
            Assert.True(untrustedResult.IsCryptographicallyValid);
            Assert.True(untrustedResult.HasCodeSigningEku);
            Assert.False(untrustedResult.IsChainTrusted);

            var trustedResult = AuthenticodeVerifier.VerifyCmsBytes(codeSignCms, trustOptions: trustOptions);
            Assert.True(trustedResult.IsCryptographicallyValid);
            Assert.True(trustedResult.HasCodeSigningEku);
            Assert.True(trustedResult.IsChainTrusted);

            // Leaf cert WITH TLS Server EKU (1.3.6.1.5.5.7.3.1) only -> MUST NOT pass Code Signing EKU/trust
            var serverAuthCms = CreateCaIssuedCms(rootCert, "CN=web.corp.local", "1.3.6.1.5.5.7.3.1");
            var wrongEkuResult = AuthenticodeVerifier.VerifyCmsBytes(serverAuthCms, trustOptions: trustOptions);
            Assert.True(wrongEkuResult.IsCryptographicallyValid);
            Assert.False(wrongEkuResult.HasCodeSigningEku);
            Assert.False(wrongEkuResult.IsChainTrusted);
        }
        finally
        {
            if (File.Exists(tempRootPem))
                File.Delete(tempRootPem);
        }
    }

    [Fact]
    public async Task CompoundFileSignatureReader_VerifiesSignedMsiWithLargeSignatureAndMiniStream()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempMsi = Path.Combine(Path.GetTempPath(), $"wk-large-sig-{Guid.NewGuid():N}.msi");
        try
        {
            var miniPropertyPayload = Encoding.UTF8.GetBytes("ProductName=Contoso\nProductVersion=1.0.0\n");
            var rootClsid = new byte[16];
            rootClsid[0] = 0x84;
            rootClsid[15] = 0x42;

            // Compute expected MS-CFB MSI content digest (Property stream bytes + root storage CLSID).
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hasher.AppendData(miniPropertyPayload);
            hasher.AppendData(rootClsid);
            var expectedDigest = hasher.GetHashAndReset();

            // Create a valid SPC Authenticode CMS whose size is >= 4096 bytes (forces regular-sector storage
            // for \x05DigitalSignature while Property sits in the < 4 KiB MiniStream).
            var largeSigCms = CreatePaddedSpcCms(expectedDigest, minBytes: 5_000);
            Assert.True(largeSigCms.Length >= 4096);

            var cfbBytes =
                BuildMinimalSignedCfbFile(miniPropertyPayload, rootClsid, largeSigCms, out var miniPayloadOffset);
            await File.WriteAllBytesAsync(tempMsi, cfbBytes, ct);

            var verified = AuthenticodeVerifier.VerifyMsiFile(tempMsi);
            Assert.True(verified.IsSigned);
            Assert.True(verified.IsCryptographicallyValid);

            // Tamper 1 byte inside the MiniStream Property payload -> digest MUST fail!
            cfbBytes[miniPayloadOffset] ^= 0x55;
            await File.WriteAllBytesAsync(tempMsi, cfbBytes, ct);

            var tampered = AuthenticodeVerifier.VerifyMsiFile(tempMsi);
            Assert.True(tampered.IsSigned);
            Assert.False(tampered.IsCryptographicallyValid);
        }
        finally
        {
            if (File.Exists(tempMsi))
                File.Delete(tempMsi);
        }
    }

    [Fact]
    public async Task ZipBinaryAnalyzer_DowngradesAuthenticodeForNonInertCompanionsLikeCabAndConfig()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"wk-zip-auth-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Build a valid cryptographically signed MSIX to nest inside ZIPs.
            var manifestBytes = Encoding.UTF8.GetBytes("""
                                                       <?xml version="1.0" encoding="utf-8"?>
                                                       <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
                                                         <Identity Name="Contoso.Nested" Publisher="CN=Contoso Corp" Version="1.0.0.0" ProcessorArchitecture="x64" />
                                                       </Package>
                                                       """);
            var contentTypesXml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><Types/>"u8.ToArray();
            var blockMapXml = BuildAppxBlockMapXml([("AppxManifest.xml", manifestBytes)]);
            var (cmsBytes, _) = CreateAppxSpcSignedCms("CN=Contoso Corp", contentTypesXml, blockMapXml);
            var p7x = new byte[4 + cmsBytes.Length];
            "PKCX"u8.CopyTo(p7x);
            cmsBytes.CopyTo(p7x, 4);

            var msixPath = Path.Combine(tempDir, "nested.msix");
            using (var msix = ZipFile.Open(msixPath, ZipArchiveMode.Create))
            {
                AddBinaryEntry(msix, "AppxManifest.xml", manifestBytes);
                AddBinaryEntry(msix, "[Content_Types].xml", contentTypesXml);
                AddBinaryEntry(msix, "AppxBlockMap.xml", blockMapXml);
                AddBinaryEntry(msix, "AppxSignature.p7x", p7x);
            }

            var msixBytes = await File.ReadAllBytesAsync(msixPath, ct);

            var registry = new BinaryAnalyzerRegistry();

            // Inert README.txt companion preserves signature validity.
            var cleanZip = Path.Combine(tempDir, "clean.zip");
            using (var z = ZipFile.Open(cleanZip, ZipArchiveMode.Create))
            {
                AddBinaryEntry(z, "app.msix", msixBytes);
                AddTextEntry(z, "README.txt", "Install instructions");
            }

            var cleanRes = await registry.AnalyzeAsync(cleanZip, "clean.zip", ct);
            Assert.True(cleanRes!.Authenticode!.IsCryptographicallyValid);

            // External .cab companion MUST downgrade Authenticode validity.
            var cabZip = Path.Combine(tempDir, "with-cab.zip");
            using (var z = ZipFile.Open(cabZip, ZipArchiveMode.Create))
            {
                AddBinaryEntry(z, "app.msix", msixBytes);
                AddBinaryEntry(z, "data1.cab", "MSCF-FAKE-CAB"u8.ToArray());
            }

            var cabRes = await registry.AnalyzeAsync(cabZip, "with-cab.zip", ct);
            Assert.False(cabRes!.Authenticode!.IsCryptographicallyValid);
            Assert.Contains("archive_contains_unverified_companions", cabRes.Warnings ?? []);

            // .config companion MUST downgrade Authenticode validity.
            var cfgZip = Path.Combine(tempDir, "with-config.zip");
            using (var z = ZipFile.Open(cfgZip, ZipArchiveMode.Create))
            {
                AddBinaryEntry(z, "app.msix", msixBytes);
                AddTextEntry(z, "app.exe.config", "<configuration/>");
            }

            var cfgRes = await registry.AnalyzeAsync(cfgZip, "with-config.zip", ct);
            Assert.False(cfgRes!.Authenticode!.IsCryptographicallyValid);
            Assert.Contains("archive_contains_unverified_companions", cfgRes.Warnings ?? []);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task PeBinaryAnalyzer_HandlesMalformedPeWithoutThrowing()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempExe = Path.Combine(Path.GetTempPath(), $"wk-corrupt-{Guid.NewGuid():N}.exe");
        try
        {
            // Minimal MZ header pointing to truncated/garbage PE signature.
            var junk = new byte[128];
            junk[0] = (byte)'M';
            junk[1] = (byte)'Z';
            junk[60] = 64;
            "PE\0\0"u8.CopyTo(junk.AsSpan(64));
            await File.WriteAllBytesAsync(tempExe, junk, ct);

            var analyzer = new PeBinaryAnalyzer();
            var result = await analyzer.AnalyzeAsync(tempExe, "corrupt.exe", ct);
            Assert.Equal("exe", result.DetectedInstallerType);
        }
        finally
        {
            if (File.Exists(tempExe))
                File.Delete(tempExe);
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

    private static byte[] BuildAppxBlockMapXml(IReadOnlyList<(string Name, byte[] Bytes)> entries)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.Append(
            "<BlockMap xmlns=\"http://schemas.microsoft.com/appx/2010/blockmap\" HashMethod=\"http://www.w3.org/2001/04/xmlenc#sha256\">");
        foreach (var (name, bytes) in entries)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<File Name=\"{name}\" Size=\"{bytes.Length}\" LfhSize=\"30\">");
            for (var offset = 0; offset < bytes.Length; offset += 65_536)
            {
                var len = Math.Min(65_536, bytes.Length - offset);
                var hash = Convert.ToBase64String(SHA256.HashData(bytes.AsSpan(offset, len)));
                sb.Append(CultureInfo.InvariantCulture, $"<Block Hash=\"{hash}\" />");
            }

            sb.Append("</File>");
        }

        sb.Append("</BlockMap>");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static byte[] CreateCaIssuedCms(X509Certificate2 rootCert, string subjectName, string ekuOid)
    {
        using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(subjectName, leafKey, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(ekuOid) }, critical: false));
        var now = DateTimeOffset.UtcNow;
        var serial = new byte[8];
        RandomNumberGenerator.Fill(serial);
        using var leafCert = req.Create(rootCert, now.AddMinutes(-5), now.AddDays(30), serial);
        using var leafWithKey = leafCert.CopyWithPrivateKey(leafKey);

        var contentInfo = new ContentInfo("WingKittyTrustChainPayload"u8.ToArray());
        var signedCms = new SignedCms(contentInfo, detached: false);
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, leafWithKey)
        {
            DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"),
            IncludeOption = X509IncludeOption.EndCertOnly,
        };
        signedCms.ComputeSignature(signer);
        return signedCms.Encode();
    }

    private static byte[] CreatePaddedSpcCms(byte[] digestBytes, int minBytes)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=WingKitty MSI Large Sig Signer", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.3") }, false));
        var now = DateTimeOffset.UtcNow;
        using var cert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(30));

        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence())
                writer.WriteObjectIdentifier("1.3.6.1.4.1.311.2.1.15");

            using (writer.PushSequence())
            {
                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier("2.16.840.1.101.3.4.2.1");
                    writer.WriteNull();
                }

                writer.WriteOctetString(digestBytes);
            }
        }

        var spcContent = new ContentInfo(new Oid("1.3.6.1.4.1.311.2.1.4"), writer.Encode());
        var signedCms = new SignedCms(spcContent, detached: false);
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, cert)
        {
            DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"),
            IncludeOption = X509IncludeOption.EndCertOnly,
        };
        // Include extra unauthenticated attribute padding to push PKCS#7 past the 4096-byte MiniStream cutoff.
        var padBytes = new byte[Math.Max(0, minBytes - 1500)];
        var asnPad = new AsnWriter(AsnEncodingRules.DER);
        asnPad.WriteOctetString(padBytes);
        var attrOid = new Oid("1.2.840.113549.1.9.16.2.14");
        signer.UnsignedAttributes.Add(new CryptographicAttributeObject(
            attrOid,
            new AsnEncodedDataCollection(new AsnEncodedData(attrOid, asnPad.Encode()))));
        signedCms.ComputeSignature(signer);
        return signedCms.Encode();
    }

    private static byte[] BuildMinimalSignedCfbFile(
        byte[] miniPropertyPayload,
        byte[] rootClsid,
        byte[] signatureCmsBytes,
        out int miniPayloadFileOffset)
    {
        const int sectorSize = 512;
        const uint endOfChain = 0xFFFFFFFE;
        const uint fatSect = 0xFFFFFFFD;
        const uint freeSect = 0xFFFFFFFF;
        const uint noStream = 0xFFFFFFFF;

        // Sector layout (after 512-byte CFB header):
        //   0: FAT sector
        //   1: Directory sector (Root, Property, \x05DigitalSignature)
        //   2: MiniFAT sector
        //   3: Root MiniStream sector (contains Property payload in mini-sector 0)
        //   4..(4 + sigSectors - 1): \x05DigitalSignature regular sectors (>= 4096 bytes)
        var sigSectors = (signatureCmsBytes.Length + sectorSize - 1) / sectorSize;
        var totalSectors = 4 + sigSectors;
        var file = new byte[sectorSize * (1 + totalSectors)];

        // CFB v3 header
        new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(file, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(24, 2), 0x003E); // minor
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(26, 2), 0x0003); // major v3
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(28, 2), 0xFFFE); // byte order
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(30, 2), 9); // sector shift 512
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(32, 2), 6); // mini sector shift 64
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(44, 4), 1); // num FAT sectors
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(48, 4), 1); // first dir sector
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(56, 4), 4096); // mini stream cutoff
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(60, 4), 2); // first MiniFAT sector
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(64, 4), 1); // num MiniFAT sectors
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(68, 4), endOfChain); // first DIFAT sector
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(72, 4), 0); // num DIFAT sectors
        // DIFAT[0] = sector 0, remaining 108 entries = FreeSect
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(76, 4), 0);
        for (var i = 1; i < 109; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(76 + i * 4, 4), freeSect);

        // Sector 0: FAT
        var fatSpan = file.AsSpan(sectorSize * 1, sectorSize);
        for (var i = 0; i < 128; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(fatSpan.Slice(i * 4, 4), freeSect);
        BinaryPrimitives.WriteUInt32LittleEndian(fatSpan.Slice(0 * 4, 4), fatSect);
        BinaryPrimitives.WriteUInt32LittleEndian(fatSpan.Slice(1 * 4, 4), endOfChain); // Directory
        BinaryPrimitives.WriteUInt32LittleEndian(fatSpan.Slice(2 * 4, 4), endOfChain); // MiniFAT
        BinaryPrimitives.WriteUInt32LittleEndian(fatSpan.Slice(3 * 4, 4), endOfChain); // MiniStream
        for (var s = 0; s < sigSectors; s++)
        {
            var next = s == sigSectors - 1 ? endOfChain : (uint)(4 + s + 1);
            BinaryPrimitives.WriteUInt32LittleEndian(fatSpan.Slice((4 + s) * 4, 4), next);
        }

        // Sector 1: Directory entries (0 = Root Entry, 1 = Property, 2 = \x05DigitalSignature)
        var dirBase = sectorSize * 2;
        WriteDirEntry(file.AsSpan(dirBase, 128), "Root Entry", 5, noStream, noStream, 1, rootClsid, 3, 64);
        WriteDirEntry(file.AsSpan(dirBase + 128, 128), "Property", 2, noStream, 2, noStream, new byte[16], 0,
            (uint)miniPropertyPayload.Length);
        WriteDirEntry(file.AsSpan(dirBase + 256, 128), "\u0005DigitalSignature", 2, noStream, noStream, noStream,
            new byte[16], 4, (uint)signatureCmsBytes.Length);

        // Sector 2: MiniFAT (mini-sector 0 -> EndOfChain)
        var miniFatSpan = file.AsSpan(sectorSize * 3, sectorSize);
        for (var i = 0; i < 128; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(miniFatSpan.Slice(i * 4, 4), freeSect);
        BinaryPrimitives.WriteUInt32LittleEndian(miniFatSpan.Slice(0, 4), endOfChain);

        // Sector 3: Root MiniStream (contains miniPropertyPayload at offset 0)
        miniPayloadFileOffset = sectorSize * 4;
        miniPropertyPayload.CopyTo(file, miniPayloadFileOffset);

        // Sectors 4..: \x05DigitalSignature bytes
        signatureCmsBytes.CopyTo(file, sectorSize * 5);

        return file;
    }

    private static void WriteDirEntry(
        Span<byte> entry,
        string name,
        byte objectType,
        uint leftId,
        uint rightId,
        uint childId,
        byte[] clsid,
        uint startSector,
        uint size)
    {
        var nameBytes = Encoding.Unicode.GetBytes(name + "\0");
        nameBytes.CopyTo(entry);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[64..66], (ushort)nameBytes.Length);
        entry[66] = objectType;
        BinaryPrimitives.WriteUInt32LittleEndian(entry[68..72], leftId);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[72..76], rightId);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[76..80], childId);
        clsid.CopyTo(entry[80..96]);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[116..120], startSector);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[120..124], size);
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

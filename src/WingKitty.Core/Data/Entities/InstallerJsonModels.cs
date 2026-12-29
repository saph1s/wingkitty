namespace WingKitty.Core.Data.Entities;

public sealed class InstallerSwitchesRecord
{
    public string? Silent { get; set; }
    public string? SilentWithProgress { get; set; }
    public string? Interactive { get; set; }
    public string? InstallLocation { get; set; }
    public string? Log { get; set; }
    public string? Upgrade { get; set; }
    public string? Custom { get; set; }
    public string? Repair { get; set; }
}

public sealed class InstallerAuthenticodeRecord
{
    public bool IsSigned { get; set; }
    public bool IsCryptographicallyValid { get; set; }
    public string? Subject { get; set; }
    public string? Issuer { get; set; }
    public string? Thumbprint { get; set; }
    public string? SignatureAlgorithmOid { get; set; }
    public string? DigestAlgorithm { get; set; }
    public bool IsPostQuantum { get; set; }
    public DateTimeOffset? NotBefore { get; set; }
    public DateTimeOffset? NotAfter { get; set; }
    public bool IsChainTrusted { get; set; }
    public bool HasCodeSigningEku { get; set; }
}

public sealed class InstallerArpEntryRecord
{
    public string? DisplayName { get; set; }
    public string? Publisher { get; set; }
    public string? DisplayVersion { get; set; }
    public string? ProductCode { get; set; }
    public string? UpgradeCode { get; set; }
    public string? InstallerType { get; set; }
}

public sealed class InstallerExpectedReturnCodeRecord
{
    public long InstallerReturnCode { get; set; }
    public string ReturnResponse { get; set; } = string.Empty;
    public string? ReturnResponseUrl { get; set; }
}

public sealed class UploadPartRecord
{
    public int PartNumber { get; set; }
    public string ETag { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
}

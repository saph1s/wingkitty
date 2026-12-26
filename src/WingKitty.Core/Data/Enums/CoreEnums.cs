namespace WingKitty.Core.Data.Enums;

public enum FeedType
{
    Hosted = 0,
    Mirror = 1,
    Virtual = 2,
}

public enum FeedAuthMode
{
    InternalPublic = 0,
    UrlToken = 1,
    HeaderToken = 2,
    EntraId = 3,
}

public enum DeliveryMode
{
    Inherit = 0,
    DirectPresigned = 1,
    Proxied = 2,
    CdnRedirect = 3,
}

public enum PackageVersionStatus
{
    Draft = 0,
    PendingApproval = 1,
    Published = 2,
    Quarantined = 3,
}

public enum ApprovalDecision
{
    Approved = 0,
    Rejected = 1,
    Promoted = 2,
    Quarantined = 3,
}

public enum UpstreamKind
{
    Manual = 0,
    WinGetPkgs = 1,
    GitHub = 2,
    GitLab = 3,
    CustomJson = 4,
}

public enum BlobStorageProvider
{
    S3 = 0,
    Local = 1,
}

public enum ScanStatus
{
    Pending = 0,
    Clean = 1,
    Infected = 2,
    Skipped = 3,
}

public enum LinkHealthStatus
{
    Unknown = 0,
    Healthy = 1,
    Broken = 2,
    HashDrift = 3,
}

public enum IdentitySource
{
    Local = 0,
    Oidc = 1,
    Scim = 2,
    Ldap = 3,
}

public enum RoleScopeType
{
    Global = 0,
    Feed = 1,
    PackagePrefix = 2,
}

public enum ProfileOutputFormat
{
    WinGetImport = 0,
    DscYaml = 1,
}

public enum SigningKeyStatus
{
    Active = 0,
    VerifyOnly = 1,
    Retired = 2,
}

namespace WingKitty.Protocol.Models;

public sealed record WinGetApiVersion(int Major, int Minor, int Patch = 0) : IComparable<WinGetApiVersion>
{
    public static readonly WinGetApiVersion V1Dot4 = new(1, 4, 0);
    public static readonly WinGetApiVersion V1Dot5 = new(1, 5, 0);
    public static readonly WinGetApiVersion V1Dot6 = new(1, 6, 0);
    public static readonly WinGetApiVersion V1Dot7 = new(1, 7, 0);
    public static readonly WinGetApiVersion V1Dot9 = new(1, 9, 0);
    public static readonly WinGetApiVersion V1Dot10 = new(1, 10, 0);
    public static readonly WinGetApiVersion V1Dot12 = new(1, 12, 0);

    public static IReadOnlyList<string> SupportedVersionStrings { get; } =
    [
        "1.4.0",
        "1.5.0",
        "1.6.0",
        "1.7.0",
        "1.9.0",
        "1.10.0",
        "1.12.0",
    ];

    public static WinGetApiVersion Negotiate(string? requestedHeader)
    {
        if (string.IsNullOrWhiteSpace(requestedHeader))
            return V1Dot12;

        if (!TryParse(requestedHeader.Trim(), out var requested))
            return V1Dot12;

        return (requested.Major, requested.Minor) switch
        {
            (>= 2, _) or (1, >= 12) => V1Dot12,
            (1, >= 10) => V1Dot10,
            (1, >= 9) => V1Dot9,
            (1, >= 7) => V1Dot7,
            (1, 6) => V1Dot6,
            (1, 5) => V1Dot5,
            _ => V1Dot4,
        };
    }

    public static bool TryParse(string value, out WinGetApiVersion version)
    {
        var parts = value.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 &&
            int.TryParse(parts[0], out var major) &&
            int.TryParse(parts[1], out var minor))
        {
            var patch = parts.Length >= 3 && int.TryParse(parts[2], out var p) ? p : 0;
            version = new WinGetApiVersion(major, minor, patch);
            return true;
        }

        version = V1Dot12;
        return false;
    }

    public int CompareTo(WinGetApiVersion? other)
    {
        if (other is null)
            return 1;

        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0)
            return cmp;

        cmp = Minor.CompareTo(other.Minor);
        return cmp != 0 ? cmp : Patch.CompareTo(other.Patch);
    }

    public static bool operator >=(WinGetApiVersion left, WinGetApiVersion right) => left.CompareTo(right) >= 0;
    public static bool operator <=(WinGetApiVersion left, WinGetApiVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >(WinGetApiVersion left, WinGetApiVersion right) => left.CompareTo(right) > 0;
    public static bool operator <(WinGetApiVersion left, WinGetApiVersion right) => left.CompareTo(right) < 0;

    public override string ToString() => $"{Major}.{Minor}.{Patch}";
}

public sealed record WinGetError(int ErrorCode, string ErrorMessage);

public sealed record InformationResponse
{
    public required SourceInformation Data { get; init; }
}

public sealed record SourceInformation
{
    public required string SourceIdentifier { get; init; }
    public SourceAgreements? SourceAgreements { get; init; }
    public required IReadOnlyList<string> ServerSupportedVersions { get; init; }
    public IReadOnlyList<string>? UnsupportedPackageMatchFields { get; init; }
    public IReadOnlyList<string>? RequiredPackageMatchFields { get; init; }
    public IReadOnlyList<string>? UnsupportedQueryParameters { get; init; }
    public IReadOnlyList<string>? RequiredQueryParameters { get; init; }
    public SourceAuthentication? Authentication { get; init; }
}

public sealed record SourceAgreements
{
    public required string AgreementsIdentifier { get; init; }
    public IReadOnlyList<PackageAgreement>? Agreements { get; init; }
}

public sealed record SourceAuthentication
{
    public required string AuthenticationType { get; init; }
    public MicrosoftEntraIdAuthenticationInfo? MicrosoftEntraIdAuthenticationInfo { get; init; }
}

public sealed record MicrosoftEntraIdAuthenticationInfo
{
    public required string Resource { get; init; }
    public string? Scope { get; init; }
}

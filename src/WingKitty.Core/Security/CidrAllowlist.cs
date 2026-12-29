using System.Net;

namespace WingKitty.Core.Security;

/// <summary>
/// Evaluates client IP addresses against a feed's configured CIDR/IP allowlist.
/// </summary>
public static class CidrAllowlist
{
    public static bool IsIpAllowed(IPAddress? remoteIp, IReadOnlyList<string> allowedCidrs)
    {
        if (allowedCidrs.Count == 0)
            return true;

        if (remoteIp is null)
            return false;

        var normalizedIp = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp;
        return allowedCidrs.Any(raw =>
            (IPNetwork.TryParse(raw, out var network) && network.Contains(normalizedIp)) ||
            (IPAddress.TryParse(raw, out var exactIp) && exactIp.Equals(normalizedIp)));
    }
}

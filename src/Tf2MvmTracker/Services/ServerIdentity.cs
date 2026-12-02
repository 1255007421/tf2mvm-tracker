using System.Net;
using System.Text.RegularExpressions;

namespace Tf2MvmTracker.Services;

internal static class ServerIdentity
{
    private static readonly Regex SteamId = new(@"^\[[A-Z]:[0-9]+:[0-9]+(?::[0-9]+)?\]$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsSteamId(string key) => SteamId.IsMatch(key);

    public static bool IsAddress(string key) => GetIp(key) is { } ip &&
        !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any);

    public static bool IsKey(string key) => IsSteamId(key) || IsAddress(key);

    public static bool Matches(HashSet<string> keys, string hostname, HashSet<string> otherKeys, string otherHostname)
    {
        var shared = keys.Where(otherKeys.Contains).ToArray();
        if (shared.Any(key => IsSteamId(key) || IsEndpoint(key)))
            return true;

        // Several TF2 servers can share a public IP. Distinct ports or Steam IDs identify different servers.
        if ((keys.Any(IsSteamId) && otherKeys.Any(IsSteamId)) || (keys.Any(IsEndpoint) && otherKeys.Any(IsEndpoint)))
            return false;
        if (shared.Length > 0)
            return true;
        if (hostname.Length == 0 || hostname != otherHostname)
            return false;

        var addresses = keys.Select(GetIp).OfType<IPAddress>().ToHashSet();
        var otherAddresses = otherKeys.Select(GetIp).OfType<IPAddress>().ToHashSet();
        return addresses.Count == 0 || otherAddresses.Count == 0 || addresses.Overlaps(otherAddresses);
    }

    private static bool IsEndpoint(string key) => !IPAddress.TryParse(key, out _) &&
        IPEndPoint.TryParse(key, out var endpoint) && endpoint.Port > 0;

    private static IPAddress? GetIp(string key)
    {
        if (!key.Contains('.') && !key.Contains(':'))
            return null;
        if (IPAddress.TryParse(key, out var ip))
            return ip;
        return IPEndPoint.TryParse(key, out var endpoint) && endpoint.Port > 0 ? endpoint.Address : null;
    }
}

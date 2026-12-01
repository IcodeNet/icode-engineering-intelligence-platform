using System.Net;
using System.Net.Sockets;

namespace ReviewHost.Plugins;

/// <summary>
/// Validates an endpoint taken from the policy (<c>ai.baseUrl</c>) before a credential is sent to it. The URL must be absolute, use
/// https and carry no user information. Unless <c>ai.allowPrivateNetwork</c> is true, the host must not be a loopback, private,
/// carrier-grade NAT, unspecified or multicast address, <c>localhost</c>, a name under <c>.localhost</c>, <c>.local</c>,
/// <c>.internal</c> or <c>.localdomain</c>, or a single-label name. Link-local addresses (for example the cloud metadata address
/// 169.254.169.254) are refused even with <c>ai.allowPrivateNetwork</c>.
/// The check reads the URL as written. It does not resolve host names, so a public name that resolves to a private address is not caught.
/// </summary>
internal static class AiEndpointGuard
{
    internal const string NotAbsolute = "the URL is empty or not absolute";
    internal const string NotHttps = "the URL must use https";
    internal const string HasUserInfo = "the URL must not contain user information";
    internal const string LinkLocal = "link-local addresses, including the cloud metadata address, are not allowed";
    internal const string PrivateAddress = "loopback, private and local addresses need ai.allowPrivateNetwork: true";

    private static readonly string[] LocalSuffixes = [".localhost", ".local", ".internal", ".localdomain"];

    /// <summary>True when <paramref name="url"/> passes. Otherwise <paramref name="reason"/> is one of the constants above.</summary>
    public static bool TryValidate(string? url, bool allowPrivateNetwork, out Uri? uri, out string? reason)
    {
        uri = null;
        reason = null;

        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed))
        {
            reason = NotAbsolute;
            return false;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            reason = NotHttps;
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            reason = HasUserInfo;
            return false;
        }

        var host = parsed.DnsSafeHost.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0)
        {
            reason = NotAbsolute;
            return false;
        }

        if (IPAddress.TryParse(host, out var address))
        {
            if (IsLinkLocal(address))
            {
                reason = LinkLocal;
                return false;
            }

            if (!allowPrivateNetwork && IsPrivate(address))
            {
                reason = PrivateAddress;
                return false;
            }
        }
        else if (!allowPrivateNetwork && IsLocalName(host))
        {
            reason = PrivateAddress;
            return false;
        }

        uri = parsed;
        return true;
    }

    private static bool IsLocalName(string host)
    {
        if (host == "localhost" || !host.Contains('.'))
            return true;
        foreach (var suffix in LocalSuffixes)
        {
            if (host.EndsWith(suffix, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static IPAddress Unmap(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool IsLinkLocal(IPAddress address)
    {
        address = Unmap(address);
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal;
        var b = address.GetAddressBytes();
        return b[0] == 169 && b[1] == 254;
    }

    private static bool IsPrivate(IPAddress address)
    {
        address = Unmap(address);
        if (IPAddress.IsLoopback(address))
            return true;

        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // Unspecified (::), site-local (fec0::/10), unique local (fc00::/7) and multicast (ff00::/8).
            return address.Equals(IPAddress.IPv6Any)
                || address.IsIPv6SiteLocal
                || (b[0] & 0xFE) == 0xFC
                || b[0] == 0xFF;
        }

        return b[0] == 0
            || b[0] == 10
            || (b[0] == 100 && (b[1] & 0xC0) == 64)
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || b[0] >= 224;
    }
}

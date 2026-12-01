using System.Net;
using System.Net.Sockets;

namespace ReviewHost.Plugins;

/// <summary>
/// Validates an endpoint taken from the policy (<c>ai.baseUrl</c>) before a credential is sent to it. The URL must be absolute, use
/// https and carry no user information. Unless <c>ai.allowPrivateNetwork</c> is true, the host must not be a loopback, private,
/// carrier-grade NAT, unspecified or multicast address, <c>localhost</c>, a name under <c>.localhost</c>, <c>.local</c>,
/// <c>.internal</c> or <c>.localdomain</c>, or a single-label name. Link-local addresses (for example the cloud metadata address
/// 169.254.169.254) are refused even with <c>ai.allowPrivateNetwork</c>.
/// An IPv6 address that carries an IPv4 address is checked as that IPv4 address when the form is a translation prefix (IPv4-mapped
/// <c>::ffff:a.b.c.d</c>, IPv4-translated <c>::ffff:0:a.b.c.d</c>, NAT64 <c>64:ff9b::/96</c>, 6to4 <c>2002::/16</c>). The IPv4-compatible
/// form <c>::a.b.c.d</c>, Teredo (<c>2001::/32</c>) and the local-use NAT64 prefix (<c>64:ff9b:1::/48</c>) are refused with every setting, because
/// they do not name a host that can be checked. A host that ends in a number is read as an IPv4 address in the legacy forms of
/// <c>inet_aton</c> (decimal, octal with a leading 0, hexadecimal with 0x, and one to four parts), so <c>0x7f.1</c> and <c>2130706433</c>
/// are the loopback address; a numeric host that cannot be read that way is refused.
/// The check reads the URL as written. It does not resolve host names, so a public name that resolves to a private address is not caught.
/// The overload with an allow-list also requires the host to be one of the names in <c>ai.allowedHosts</c> (exact names, compared without regard to case).
/// </summary>
internal static class AiEndpointGuard
{
    internal const string NotAbsolute = "the URL is empty or not absolute";
    internal const string NotHttps = "the URL must use https";
    internal const string HasUserInfo = "the URL must not contain user information";
    internal const string LinkLocal = "link-local addresses, including the cloud metadata address, are not allowed";
    internal const string PrivateAddress = "loopback, private and local addresses need ai.allowPrivateNetwork: true";
    internal const string EmbeddedAddress = "IPv6 addresses in the IPv4-compatible, Teredo and local-use NAT64 forms are not allowed";
    internal const string InvalidNumericHost = "a host that ends in a number must be a valid IPv4 address";

    internal const string PlainHttpNeedsLoopback = "http is allowed only for a loopback host (localhost, 127.0.0.0/8 or ::1) together with ai.allowPrivateNetwork: true";

    internal const string NotInAllowList = "the host is not listed in ai.allowedHosts";
    internal const string NoAllowList = "ai.allowedHosts must list the host";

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

        IPAddress? address;
        if (!host.Contains(':') && EndsInNumber(host))
        {
            if (!TryParseLegacyIPv4(host, out address))
            {
                reason = InvalidNumericHost;
                return false;
            }
        }
        else if (!IPAddress.TryParse(host, out address))
        {
            address = null;
        }

        if (address != null)
        {
            address = Unmap(address);
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                switch (Embedded(address, out var carried))
                {
                    case EmbeddedForm.Refused:
                        reason = EmbeddedAddress;
                        return false;
                    case EmbeddedForm.Carries:
                        address = carried!;
                        break;
                }
            }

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

    /// <summary>
    /// As <see cref="TryValidate(string?, bool, out Uri?, out string?)"/>, and the host must also be in <paramref name="allowedHosts"/> when that list is not
    /// empty. With <paramref name="requireAllowList"/> an empty or missing list refuses every URL (<see cref="NoAllowList"/>).
    /// </summary>
    public static bool TryValidate(string? url, bool allowPrivateNetwork, IReadOnlyList<string>? allowedHosts, bool requireAllowList, out Uri? uri, out string? reason)
    {
        if (!TryValidate(url, allowPrivateNetwork, out uri, out reason))
            return false;

        if (allowedHosts is not { Count: > 0 })
        {
            if (!requireAllowList)
                return true;
            uri = null;
            reason = NoAllowList;
            return false;
        }

        if (!IsAllowedHost(uri!.DnsSafeHost, allowedHosts))
        {
            uri = null;
            reason = NotInAllowList;
            return false;
        }

        return true;
    }

    /// <summary>
    /// The endpoint rules of the <c>ollama</c> provider. They are those of <see cref="TryValidate(string?, bool, out Uri?, out string?)"/> with one exception: a plain <c>http</c> URL is accepted when
    /// <paramref name="allowPrivateNetwork"/> is true and the host is a loopback name or address (<c>localhost</c>, 127.0.0.0/8, <c>::1</c>, in the forms the guard reads), because a model server on the
    /// same machine as the review has no TLS. Any other <c>http</c> URL is refused (<see cref="PlainHttpNeedsLoopback"/>), and user information, link-local addresses and the other address rules apply to both
    /// schemes. The URL is read as written; no name is resolved.
    /// </summary>
    public static bool TryValidateOllamaAddress(string? url, bool allowPrivateNetwork, out Uri? uri, out string? reason)
    {
        uri = null;
        reason = null;

        var candidate = url;
        Uri? plainHttp = null;
        if (Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var parsed) && string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(parsed.UserInfo))
            {
                reason = HasUserInfo;
                return false;
            }

            if (!allowPrivateNetwork || !IsLoopbackHost(parsed.DnsSafeHost))
            {
                reason = PlainHttpNeedsLoopback;
                return false;
            }

            // The other rules are checked on the same address as https.
            plainHttp = parsed;
            candidate = "https://" + parsed.Authority + parsed.PathAndQuery;
        }

        if (!TryValidate(candidate, allowPrivateNetwork, out var guarded, out reason) || guarded == null)
            return false;

        uri = plainHttp ?? guarded;
        return true;
    }

    /// <summary>
    /// As <see cref="TryValidateOllamaAddress"/>, and the host must be in <paramref name="allowedHosts"/> when that list is not empty. A host that is not a loopback host needs the list; a loopback host
    /// does not, because the request never leaves the machine.
    /// </summary>
    public static bool TryValidateOllama(string? url, bool allowPrivateNetwork, IReadOnlyList<string>? allowedHosts, out Uri? uri, out string? reason)
    {
        if (!TryValidateOllamaAddress(url, allowPrivateNetwork, out uri, out reason))
            return false;

        if (allowedHosts is not { Count: > 0 })
        {
            if (IsLoopbackHost(uri!.DnsSafeHost))
                return true;
            uri = null;
            reason = NoAllowList;
            return false;
        }

        if (!IsAllowedHost(uri!.DnsSafeHost, allowedHosts))
        {
            uri = null;
            reason = NotInAllowList;
            return false;
        }

        return true;
    }

    /// <summary>True when <paramref name="host"/> is <c>localhost</c> or a loopback address (127.0.0.0/8, <c>::1</c>, an IPv4-mapped loopback), read in the forms <see cref="TryValidate(string?, bool, out Uri?, out string?)"/> reads.</summary>
    internal static bool IsLoopbackHost(string host)
    {
        var name = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (name == "localhost")
            return true;

        IPAddress? address;
        if (!name.Contains(':') && EndsInNumber(name))
        {
            if (!TryParseLegacyIPv4(name, out address))
                return false;
        }
        else if (!IPAddress.TryParse(name, out address))
        {
            return false;
        }

        return address != null && IPAddress.IsLoopback(Unmap(address));
    }

    /// <summary>
    /// True when <paramref name="host"/> equals one of <paramref name="allowedHosts"/>: exact host names, compared without regard to case, a trailing dot ignored.
    /// An entry with a scheme, a port, a path or a wildcard is not a host name and matches nothing.
    /// </summary>
    public static bool IsAllowedHost(string host, IReadOnlyList<string> allowedHosts)
    {
        var wanted = host.Trim().TrimEnd('.');
        foreach (var entry in allowedHosts)
        {
            var name = entry.Trim().TrimEnd('.');
            if (name.Length > 0 && string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private enum EmbeddedForm
    {
        /// <summary>The address does not carry an IPv4 address.</summary>
        None,
        /// <summary>The address carries an IPv4 address that the guard checks in its place.</summary>
        Carries,
        /// <summary>The address is in a form the guard does not accept.</summary>
        Refused
    }

    /// <summary>Classifies an IPv6 address that is not IPv4-mapped. <paramref name="carried"/> is set for <see cref="EmbeddedForm.Carries"/>.</summary>
    private static EmbeddedForm Embedded(IPAddress address, out IPAddress? carried)
    {
        carried = null;
        var b = address.GetAddressBytes();

        static bool AllZero(byte[] bytes, int from, int to)
        {
            for (var i = from; i < to; i++)
            {
                if (bytes[i] != 0)
                    return false;
            }

            return true;
        }

        IPAddress Take(int offset) => new IPAddress(new[] { b[offset], b[offset + 1], b[offset + 2], b[offset + 3] });

        // IPv4-compatible ::a.b.c.d (deprecated). The unspecified address :: and the loopback ::1 are left to the private-address check.
        if (AllZero(b, 0, 12))
            return address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback) ? EmbeddedForm.None : EmbeddedForm.Refused;

        // IPv4-translated ::ffff:0:a.b.c.d.
        if (AllZero(b, 0, 8) && b[8] == 0xFF && b[9] == 0xFF && b[10] == 0 && b[11] == 0)
        {
            carried = Take(12);
            return EmbeddedForm.Carries;
        }

        // NAT64 64:ff9b::/96 carries the address in the last 32 bits; the local-use prefix 64:ff9b:1::/48 is refused.
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B)
        {
            if (AllZero(b, 4, 12))
            {
                carried = Take(12);
                return EmbeddedForm.Carries;
            }

            if (b[4] == 0x00 && b[5] == 0x01)
                return EmbeddedForm.Refused;
        }

        // 6to4 2002::/16 carries the address in bits 16 to 47.
        if (b[0] == 0x20 && b[1] == 0x02)
        {
            carried = Take(2);
            return EmbeddedForm.Carries;
        }

        // Teredo 2001:0::/32 carries a server and an obfuscated client address.
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00)
            return EmbeddedForm.Refused;

        return EmbeddedForm.None;
    }

    private static bool IsNumericLabel(string label)
    {
        if (label.Length == 0)
            return false;
        if (label.All(char.IsAsciiDigit))
            return true;
        return label.Length > 2 && label.StartsWith("0x", StringComparison.Ordinal) && label[2..].All(char.IsAsciiHexDigit);
    }

    /// <summary>True when the last label of the host is a number (decimal or 0x hexadecimal), so a resolver may read the whole host as an IPv4 address.</summary>
    private static bool EndsInNumber(string host)
    {
        var lastDot = host.LastIndexOf('.');
        var last = lastDot < 0 ? host : host[(lastDot + 1)..];
        return IsNumericLabel(last) || last == "0x";
    }

    /// <summary>
    /// Reads <paramref name="host"/> like <c>inet_aton</c>: one to four parts, each decimal, octal (leading 0) or hexadecimal (0x); the
    /// last part fills the remaining bytes. Returns false for anything else, including a part that is not a number.
    /// </summary>
    private static bool TryParseLegacyIPv4(string host, out IPAddress? address)
    {
        address = null;
        var parts = host.Split('.');
        if (parts.Length is < 1 or > 4)
            return false;

        var values = new ulong[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!TryParsePart(parts[i], out values[i]))
                return false;
        }

        var last = values[^1];
        var lastBytes = 5 - parts.Length; // the last part fills this many bytes
        if (last >= 1UL << (8 * lastBytes))
            return false;

        var bytes = new byte[4];
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (values[i] > 255)
                return false;
            bytes[i] = (byte)values[i];
        }

        for (var i = 0; i < lastBytes; i++)
            bytes[3 - i] = (byte)(last >> (8 * i));

        address = new IPAddress(bytes);
        return true;
    }

    private static bool TryParsePart(string part, out ulong value)
    {
        value = 0;
        if (part.Length == 0)
            return false;

        var radix = 10;
        var digits = part;
        if (part.Length > 1 && part[0] == '0')
        {
            if (part[1] is 'x' or 'X')
            {
                radix = 16;
                digits = part[2..];
                if (digits.Length == 0)
                    return false;
            }
            else
            {
                radix = 8;
                digits = part[1..];
            }
        }

        foreach (var c in digits)
        {
            int digit;
            if (char.IsAsciiDigit(c))
                digit = c - '0';
            else if (radix == 16 && char.IsAsciiHexDigit(c))
                digit = char.ToLowerInvariant(c) - 'a' + 10;
            else
                return false;

            if (digit >= radix)
                return false;
            value = value * (ulong)radix + (ulong)digit;
            if (value > uint.MaxValue)
                return false;
        }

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

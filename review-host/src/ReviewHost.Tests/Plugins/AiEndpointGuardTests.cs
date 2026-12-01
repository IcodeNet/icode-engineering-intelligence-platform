using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

/// <summary>The endpoint guard reads the URL as written; no test resolves a name or opens a connection.</summary>
public class AiEndpointGuardTests
{
    [Theory]
    [InlineData("https://api.acme-co.example/v1")]
    [InlineData("https://acme-eip-ai.openai.azure.com/openai/v1/")]
    [InlineData("https://gateway.acme-co.example:8443/azure")]
    [InlineData("https://8.8.8.8/v1")]
    [InlineData("https://172.32.0.1/v1")]
    [InlineData("https://172.15.255.255/v1")]
    [InlineData("https://100.128.0.1/v1")]
    [InlineData("https://[2001:db8::1]/v1")]
    public void PublicHttpsEndpoints_Pass(string url)
    {
        Assert.True(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: false, out var uri, out var reason));
        Assert.NotNull(uri);
        Assert.Null(reason);
    }

    [Theory]
    [InlineData("http://api.acme-co.example/v1")]
    [InlineData("ftp://api.acme-co.example/v1")]
    public void NonHttpsSchemes_AreRefused_EvenWithPrivateNetworkAllowed(string url)
    {
        Assert.False(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: false, out var uri, out var reason));
        Assert.Null(uri);
        Assert.Equal(AiEndpointGuard.NotHttps, reason);

        Assert.False(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: true, out _, out var reasonWithPrivate));
        Assert.Equal(AiEndpointGuard.NotHttps, reasonWithPrivate);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a url")]
    public void NotAnAbsoluteUrl_IsRefused(string url)
    {
        Assert.False(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: true, out var uri, out var reason));
        Assert.Null(uri);
        Assert.Equal(AiEndpointGuard.NotAbsolute, reason);
    }

    [Fact]
    public void NullUrl_IsRefused()
    {
        Assert.False(AiEndpointGuard.TryValidate(null, allowPrivateNetwork: false, out var uri, out var reason));
        Assert.Null(uri);
        Assert.Equal(AiEndpointGuard.NotAbsolute, reason);
    }

    [Fact]
    public void UserInformation_IsRefused()
    {
        Assert.False(AiEndpointGuard.TryValidate("https://user:secret@api.acme-co.example/v1", allowPrivateNetwork: true, out _, out var reason));
        Assert.Equal(AiEndpointGuard.HasUserInfo, reason);
    }

    [Theory]
    [InlineData("https://localhost/v1")]
    [InlineData("https://localhost:11434/v1")]
    [InlineData("https://LOCALHOST./v1")]
    [InlineData("https://ollama.localhost/v1")]
    [InlineData("https://127.0.0.1/v1")]
    [InlineData("https://127.1.2.3/v1")]
    [InlineData("https://[::1]/v1")]
    [InlineData("https://0.0.0.0/v1")]
    [InlineData("https://10.0.0.5/v1")]
    [InlineData("https://172.16.0.1/v1")]
    [InlineData("https://172.31.255.255/v1")]
    [InlineData("https://192.168.1.10/v1")]
    [InlineData("https://100.64.0.1/v1")]
    [InlineData("https://224.0.0.1/v1")]
    [InlineData("https://[fd00::1]/v1")]
    [InlineData("https://[::ffff:10.0.0.1]/v1")]
    [InlineData("https://[::ffff:127.0.0.1]/v1")]
    [InlineData("https://intranet/v1")]
    [InlineData("https://models.internal/v1")]
    [InlineData("https://printer.local/v1")]
    public void LoopbackPrivateAndLocalHosts_AreRefused_ByDefault(string url)
    {
        Assert.False(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: false, out var uri, out var reason));
        Assert.Null(uri);
        Assert.Equal(AiEndpointGuard.PrivateAddress, reason);
    }

    [Theory]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://169.254.0.1/v1")]
    [InlineData("https://[fe80::1]/v1")]
    [InlineData("https://[::ffff:169.254.169.254]/v1")]
    public void LinkLocalAddresses_AreRefused_EvenWithPrivateNetworkAllowed(string url)
    {
        Assert.False(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: false, out _, out var reason));
        Assert.Equal(AiEndpointGuard.LinkLocal, reason);

        Assert.False(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: true, out var uri, out var reasonWithPrivate));
        Assert.Null(uri);
        Assert.Equal(AiEndpointGuard.LinkLocal, reasonWithPrivate);
    }

    [Theory]
    [InlineData("https://localhost:8443/v1")]
    [InlineData("https://127.0.0.1:8443/v1")]
    [InlineData("https://[::1]:8443/v1")]
    [InlineData("https://10.0.0.5/v1")]
    [InlineData("https://192.168.1.10/v1")]
    [InlineData("https://172.20.0.4/v1")]
    [InlineData("https://models.internal/v1")]
    [InlineData("https://intranet/v1")]
    public void PrivateNetworkHosts_Pass_WhenAllowPrivateNetworkIsTrue(string url)
    {
        Assert.True(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: true, out var uri, out var reason));
        Assert.NotNull(uri);
        Assert.Null(reason);
    }

    [Fact]
    public void ANumericHostInAnotherNotation_IsReadAsTheAddressItNames()
    {
        // The URI parser turns this decimal form into 127.0.0.1.
        Assert.False(AiEndpointGuard.TryValidate("https://2130706433/v1", allowPrivateNetwork: false, out _, out var reason));
        Assert.Equal(AiEndpointGuard.PrivateAddress, reason);
    }

    [Theory]
    [InlineData("https://xn--bcher-kva.example/v1")]
    [InlineData("https://xn--80ak6aa92e.example/v1")]
    [InlineData("https://[2002:808:808::1]/v1")]
    [InlineData("https://[64:ff9b::808:808]/v1")]
    [InlineData("https://[::ffff:0:8.8.8.8]/v1")]
    public void PunycodeNames_AndPublicEmbeddedAddresses_Pass(string url)
    {
        Assert.True(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: false, out var uri, out var reason));
        Assert.NotNull(uri);
        Assert.Null(reason);
    }

    // The URI parser may turn these into dotted decimal or leave them as written; the guard refuses them either way.
    [Theory]
    [InlineData("https://0x7f.1/v1")]
    [InlineData("https://0x7f000001/v1")]
    [InlineData("https://017700000001/v1")]
    [InlineData("https://0177.0.0.1/v1")]
    [InlineData("https://127.1/v1")]
    [InlineData("https://127.0.1/v1")]
    [InlineData("https://2130706433/v1")]
    [InlineData("https://127.0.0.1./v1")]
    [InlineData("https://10.1/v1")]
    [InlineData("https://0xa.0.0.1/v1")]
    public void NumericHostsInLegacyForms_AreRefused_ByDefault(string url)
    {
        Assert.False(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: false, out var uri, out var reason));
        Assert.Null(uri);
        Assert.NotNull(reason);
    }

    [Theory]
    [InlineData("https://0xa9fea9fe/v1")]
    [InlineData("https://2852039166/v1")]
    [InlineData("https://0251.0376.0251.0376/v1")]
    [InlineData("https://169.254.43518/v1")]
    [InlineData("https://169.254.169.254./v1")]
    public void LinkLocalAddressesInLegacyForms_AreRefused_EvenWithPrivateNetworkAllowed(string url)
    {
        Assert.False(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: true, out var uri, out var reason));
        Assert.Null(uri);
        Assert.NotNull(reason);
    }

    [Theory]
    [InlineData("https://999.1.1.1/v1")]
    [InlineData("https://1.2.3.4.5/v1")]
    [InlineData("https://gateway.acme-co.example.123/v1")]
    public void NumericHostsThatAreNotAnAddress_AreRefused_EvenWithPrivateNetworkAllowed(string url)
    {
        Assert.False(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: true, out var uri, out _));
        Assert.Null(uri);
    }

    [Theory]
    [InlineData("https://[::127.0.0.1]/v1")]
    [InlineData("https://[::7f00:1]/v1")]
    [InlineData("https://[::10.0.0.5]/v1")]
    [InlineData("https://[::169.254.169.254]/v1")]
    [InlineData("https://[::8.8.8.8]/v1")]
    [InlineData("https://[2001:0:4136:e378:8000:63bf:3fff:fdd2]/v1")]
    [InlineData("https://[2001::1]/v1")]
    [InlineData("https://[64:ff9b:1::1]/v1")]
    public void Ipv4CompatibleTeredoAndLocalUseNat64Addresses_AreRefused_WithEverySetting(string url)
    {
        Assert.False(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: false, out var uri, out var reason));
        Assert.Null(uri);
        Assert.NotNull(reason);

        Assert.False(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: true, out var uriWithPrivate, out var reasonWithPrivate));
        Assert.Null(uriWithPrivate);
        Assert.NotNull(reasonWithPrivate);
    }

    [Theory]
    [InlineData("https://[::127.0.0.1]/v1")]
    [InlineData("https://[2001:0:4136:e378:8000:63bf:3fff:fdd2]/v1")]
    [InlineData("https://[64:ff9b:1::1]/v1")]
    public void TheRefusedIpv6Forms_GiveTheEmbeddedAddressReason(string url)
    {
        Assert.False(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: false, out _, out var reason));
        Assert.Equal(AiEndpointGuard.EmbeddedAddress, reason);
    }

    [Theory]
    [InlineData("https://[64:ff9b::7f00:1]/v1")]
    [InlineData("https://[64:ff9b::127.0.0.1]/v1")]
    [InlineData("https://[64:ff9b::a00:1]/v1")]
    [InlineData("https://[64:ff9b::c0a8:101]/v1")]
    [InlineData("https://[2002:7f00:1::]/v1")]
    [InlineData("https://[2002:a00:1::1]/v1")]
    [InlineData("https://[2002:c0a8:101::1]/v1")]
    [InlineData("https://[::ffff:0:127.0.0.1]/v1")]
    [InlineData("https://[::ffff:0:10.0.0.1]/v1")]
    public void Nat64SixToFourAndTranslatedAddresses_ThatCarryAPrivateAddress_NeedPrivateNetworkAllowed(string url)
    {
        Assert.False(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: false, out var uri, out var reason));
        Assert.Null(uri);
        Assert.Equal(AiEndpointGuard.PrivateAddress, reason);

        Assert.True(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: true, out var allowed, out var reasonWithPrivate));
        Assert.NotNull(allowed);
        Assert.Null(reasonWithPrivate);
    }

    [Theory]
    [InlineData("https://[64:ff9b::a9fe:a9fe]/v1")]
    [InlineData("https://[64:ff9b::169.254.169.254]/v1")]
    [InlineData("https://[2002:a9fe:a9fe::1]/v1")]
    [InlineData("https://[::ffff:0:169.254.169.254]/v1")]
    public void Nat64SixToFourAndTranslatedAddresses_ThatCarryALinkLocalAddress_AreRefused_EvenWithPrivateNetworkAllowed(string url)
    {
        Assert.False(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: false, out _, out var reason));
        Assert.Equal(AiEndpointGuard.LinkLocal, reason);

        Assert.False(AiEndpointGuard.TryValidate(url, allowPrivateNetwork: true, out var uri, out var reasonWithPrivate));
        Assert.Null(uri);
        Assert.Equal(AiEndpointGuard.LinkLocal, reasonWithPrivate);
    }
}

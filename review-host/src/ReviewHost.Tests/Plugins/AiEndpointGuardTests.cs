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
}

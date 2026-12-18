using System.Net;
using Sportarr.Api.Startup;

namespace Sportarr.Api.Tests.Services;

public sealed class MetadataImageProxyTests
{
    private static readonly Uri Image = new("https://images.example.com/poster.jpg");

    [Fact]
    public void TheConfiguredProxyEndpointIsRecognised()
    {
        var proxy = new WebProxy("http://192.168.1.2:3128");

        Assert.True(ServiceCollectionExtensions.IsProxyEndpoint(proxy, Image, new DnsEndPoint("192.168.1.2", 3128)));
    }

    [Fact]
    public void AnotherPrivateEndpointIsNotTheProxy()
    {
        var proxy = new WebProxy("http://192.168.1.2:3128");

        Assert.False(ServiceCollectionExtensions.IsProxyEndpoint(proxy, Image, new DnsEndPoint("192.168.1.2", 80)));
        Assert.False(ServiceCollectionExtensions.IsProxyEndpoint(proxy, Image, new DnsEndPoint("192.168.1.3", 3128)));
    }

    [Fact]
    public void ABypassedOrMissingProxyIsNotUsed()
    {
        var bypassing = new WebProxy("http://192.168.1.2:3128", true, new[] { @"images\.example\.com" });

        Assert.False(ServiceCollectionExtensions.IsProxyEndpoint(bypassing, Image, new DnsEndPoint("192.168.1.2", 3128)));
        Assert.False(ServiceCollectionExtensions.IsProxyEndpoint(null, Image, new DnsEndPoint("192.168.1.2", 3128)));
    }
}

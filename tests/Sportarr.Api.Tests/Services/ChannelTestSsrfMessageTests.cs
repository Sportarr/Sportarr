using System.Net;
using System.Net.Http;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Sportarr.Api.Data;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue #483: a channel whose stream URL is a private LAN address is
/// refused by the SSRF guard, and the toast told the user only that the
/// channel was offline. The refusal
/// now names the host and the setting that allows it.
/// </summary>
[Collection(WallClockFixtureCollection.Name)]
public class ChannelTestSsrfMessageTests
{
    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("boom");
    }

    private sealed class NoAddressesHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new SsrfRefusedException("foo.local", Array.Empty<IPAddress>());
    }

    private static SportarrDbContext Db() => new(
        new DbContextOptionsBuilder<SportarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static IptvSourceService BuildService(SportarrDbContext db, IServiceProvider provider)
    {
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        return new IptvSourceService(
            Mock.Of<ILogger<IptvSourceService>>(),
            db,
            new M3uParserService(Mock.Of<ILogger<M3uParserService>>(), factory),
            new XtreamCodesClient(Mock.Of<ILogger<XtreamCodesClient>>(), factory),
            factory,
            Mock.Of<IServiceScopeFactory>());
    }

    private static IptvChannel AddChannel(SportarrDbContext db, string streamUrl)
    {
        var source = new IptvSource
        {
            Name = "Local",
            Type = IptvSourceType.M3U,
            Url = "http://192.168.1.50:9191/get.php",
        };
        db.IptvSources.Add(source);
        db.SaveChanges();

        var channel = new IptvChannel
        {
            Name = "Local",
            StreamUrl = streamUrl,
            SourceId = source.Id,
            IsEnabled = true,
        };
        db.IptvChannels.Add(channel);
        db.SaveChanges();
        return channel;
    }

    [Fact]
    public async Task Refused_private_address_names_the_host_and_the_trusted_networks_setting()
    {
        var services = new ServiceCollection();
        services.AddHttpClient("StreamProxy").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectCallback = (ctx, ct) => SsrfGuard.ConnectValidatedAsync(ctx.DnsEndPoint, ct),
        });
        using var provider = services.BuildServiceProvider();
        var db = Db();
        var channel = AddChannel(db, "http://192.168.1.50:9191/proxy/ts/stream/abc");
        var service = BuildService(db, provider);

        var (success, error) = await service.TestChannelAsync(channel.Id);

        success.Should().BeFalse();
        error.Should().Be("Refused to connect to 192.168.1.50 because it is a private network address. To allow it, add it to Trusted Stream Networks under IPTV settings > Recording > Advanced.");

        var reloaded = await db.IptvChannels.FirstAsync(c => c.Id == channel.Id);
        reloaded.Status.Should().Be(IptvChannelStatus.Error);
        reloaded.LastError.Should().Be(error);
    }

    [Fact]
    public async Task Hostname_that_resolves_to_a_private_address_names_the_resolved_address()
    {
        var services = new ServiceCollection();
        services.AddHttpClient("StreamProxy").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectCallback = (ctx, ct) => SsrfGuard.ConnectValidatedAsync(ctx.DnsEndPoint, ct),
        });
        using var provider = services.BuildServiceProvider();
        var db = Db();
        var channel = AddChannel(db, "http://localhost:9191/stream/abc");
        var service = BuildService(db, provider);

        var (success, error) = await service.TestChannelAsync(channel.Id);

        success.Should().BeFalse();
        error.Should().Contain("localhost");
        error.Should().Contain("127.0.0.1");
        error.Should().Contain("resolves to a private network address");
        error.Should().Contain("Trusted Stream Networks under IPTV settings > Recording > Advanced");

        var reloaded = await db.IptvChannels.FirstAsync(c => c.Id == channel.Id);
        reloaded.Status.Should().Be(IptvChannelStatus.Error);
        reloaded.LastError.Should().Be(error);
    }

    [Fact]
    public async Task Guard_refusal_carries_the_resolved_addresses()
    {
        Func<Task> act = () => SsrfGuard.ConnectValidatedAsync(
            new DnsEndPoint("192.168.1.50", 9191), CancellationToken.None).AsTask();

        var ex = await act.Should().ThrowAsync<SsrfRefusedException>();
        ex.Which.Host.Should().Be("192.168.1.50");
        ex.Which.ResolvedAddresses.Select(a => a.ToString()).Should().Contain("192.168.1.50");
    }

    [Fact]
    public async Task Host_with_no_resolved_addresses_falls_back_to_host_only_wording()
    {
        var services = new ServiceCollection();
        services.AddHttpClient("StreamProxy").ConfigurePrimaryHttpMessageHandler(() => new NoAddressesHandler());
        using var provider = services.BuildServiceProvider();
        var db = Db();
        var channel = AddChannel(db, "http://foo.local:9191/stream/abc");
        var service = BuildService(db, provider);

        var (success, error) = await service.TestChannelAsync(channel.Id);

        success.Should().BeFalse();
        error.Should().Be("Refused to connect to foo.local because it resolves to no public address. To allow it, add the address it resolves to to Trusted Stream Networks under IPTV settings > Recording > Advanced.");

        var reloaded = await db.IptvChannels.FirstAsync(c => c.Id == channel.Id);
        reloaded.Status.Should().Be(IptvChannelStatus.Error);
        reloaded.LastError.Should().Be(error);
    }

    [Fact]
    public async Task Exception_chain_with_no_refusal_keeps_the_original_message()
    {
        var services = new ServiceCollection();
        services.AddHttpClient("StreamProxy").ConfigurePrimaryHttpMessageHandler(() => new ThrowingHandler());
        using var provider = services.BuildServiceProvider();
        var db = Db();
        var channel = AddChannel(db, "http://iptv.test/local");
        var service = BuildService(db, provider);

        var (success, error) = await service.TestChannelAsync(channel.Id);

        success.Should().BeFalse();
        error.Should().Be("boom");
    }
}

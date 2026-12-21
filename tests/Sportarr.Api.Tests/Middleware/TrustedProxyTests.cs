using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Authentication;
using Sportarr.Api.Data;
using Sportarr.Api.Middleware;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Xunit;

namespace Sportarr.Api.Tests.Middleware;

/// <summary>
/// External authentication reads sign-in headers only from a trusted proxy.
/// These tests run the real middleware with a chosen TCP peer.
/// </summary>
public class TrustedProxyTests
{
    private const string PeerHeader = "X-Test-Peer";

    [Theory]
    [InlineData("10.0.0.5", "10.0.0.5")]
    [InlineData("10.0.0.0/24", "10.0.0.77")]
    [InlineData("192.168.1.2, 10.0.0.5", "10.0.0.5")]
    [InlineData("192.168.1.2\n10.0.0.5", "10.0.0.5")]
    [InlineData("10.0.0.5", "::ffff:10.0.0.5")]
    [InlineData("::ffff:10.0.0.5", "10.0.0.5")]
    [InlineData("10.0.0.0/24", "::ffff:10.0.0.9")]
    [InlineData("fd12::/16", "fd12::1")]
    [InlineData("203.0.113.10", "203.0.113.10")]
    public async Task A_peer_in_the_list_signs_in_with_the_header(string trustedProxies, string peer)
    {
        await using var server = await AuthServer.StartAsync(new SecuritySettings
        {
            AuthenticationMethod = "external",
            AuthenticationRequired = "enabled",
            TrustedProxies = trustedProxies
        });

        var response = await server.SendAsync(peer, ("Remote-User", "me"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("10.0.0.5", "192.168.1.9")]
    [InlineData("10.0.0.5", "127.0.0.1")]
    [InlineData("10.0.0.0/24", "10.0.1.1")]
    [InlineData("10.0.0.5", "::ffff:10.0.0.6")]
    [InlineData("10.0.0.5", "8.8.8.8")]
    public async Task A_peer_outside_the_list_is_refused_even_with_the_header(string trustedProxies, string peer)
    {
        await using var server = await AuthServer.StartAsync(new SecuritySettings
        {
            AuthenticationMethod = "external",
            AuthenticationRequired = "enabled",
            TrustedProxies = trustedProxies
        });

        var response = await server.SendAsync(peer, ("X-Forwarded-User", "me"));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync()).Should().Contain("config.xml", "a locked-out user must learn how to recover");
    }

    [Theory]
    [InlineData("10/8", "10.0.0.5")]
    [InlineData("0.0.0.0/0", "10.0.0.5")]
    [InlineData("::/0", "fd12::1")]
    public async Task An_entry_the_settings_page_refuses_trusts_nobody_from_config_xml(string trustedProxies, string peer)
    {
        await using var server = await AuthServer.StartAsync(new SecuritySettings
        {
            AuthenticationMethod = "external",
            AuthenticationRequired = "enabled",
            TrustedProxies = trustedProxies
        });

        var response = await server.SendAsync(peer, ("Remote-User", "me"));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("192.168.1.9")]
    [InlineData("::ffff:172.18.0.2")]
    [InlineData("127.0.0.1")]
    public async Task An_empty_list_trusts_no_peer(string peer)
    {
        await using var server = await AuthServer.StartAsync(new SecuritySettings
        {
            AuthenticationMethod = "external",
            AuthenticationRequired = "enabled",
            TrustedProxies = ""
        });

        var response = await server.SendAsync(peer, ("Remote-User", "me"));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("192.168.1.9")]
    [InlineData("::ffff:172.18.0.2")]
    [InlineData("10.0.0.5")]
    public async Task An_empty_list_with_the_legacy_marker_keeps_trusting_private_peers(string peer)
    {
        await using var server = await AuthServer.StartAsync(new SecuritySettings
        {
            AuthenticationMethod = "external",
            AuthenticationRequired = "enabled",
            TrustedProxies = "",
            LegacyProxyTrust = true
        });

        var response = await server.SendAsync(peer, ("Remote-User", "me"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("::ffff:8.8.8.8")]
    public async Task The_legacy_marker_never_trusts_a_public_peer(string peer)
    {
        await using var server = await AuthServer.StartAsync(new SecuritySettings
        {
            AuthenticationMethod = "external",
            AuthenticationRequired = "enabled",
            TrustedProxies = "",
            LegacyProxyTrust = true
        });

        var response = await server.SendAsync(peer, ("Remote-User", "me"));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_list_replaces_the_legacy_private_network_trust()
    {
        await using var server = await AuthServer.StartAsync(new SecuritySettings
        {
            AuthenticationMethod = "external",
            AuthenticationRequired = "enabled",
            TrustedProxies = "10.0.0.5",
            LegacyProxyTrust = true
        });

        (await server.SendAsync("192.168.1.9", ("Remote-User", "me"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await server.SendAsync("10.0.0.5", ("Remote-User", "me"))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_forwarded_address_does_not_count_as_the_peer()
    {
        await using var server = await AuthServer.StartAsync(new SecuritySettings
        {
            AuthenticationMethod = "external",
            AuthenticationRequired = "enabled",
            TrustedProxies = "10.0.0.5"
        });

        var response = await server.SendAsync("192.168.1.9", ("Remote-User", "me"), ("X-Forwarded-For", "10.0.0.5"));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("/page")]
    [InlineData("/api/probe")]
    public async Task With_a_list_a_direct_local_caller_must_sign_in(string path)
    {
        await using var server = await AuthServer.StartAsync(new SecuritySettings
        {
            AuthenticationMethod = "external",
            AuthenticationRequired = "disabledforlocaladdresses",
            TrustedProxies = "172.18.0.2"
        });

        (await server.SendAsync("192.168.1.9", path)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await server.SendAsync("127.0.0.1", path)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await server.SendAsync("192.168.1.9", path, ("X-Api-Key", "testkey"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await server.SendAsync("172.18.0.2", path, ("Remote-User", "me"))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task With_the_legacy_marker_a_direct_local_caller_keeps_the_exemption()
    {
        await using var server = await AuthServer.StartAsync(new SecuritySettings
        {
            AuthenticationMethod = "external",
            AuthenticationRequired = "disabledforlocaladdresses",
            TrustedProxies = "",
            LegacyProxyTrust = true
        });

        (await server.SendAsync("192.168.1.9", "/page")).StatusCode.Should().Be(HttpStatusCode.OK);
        // The API itself still needs the key, as before.
        (await server.SendAsync("192.168.1.9", "/api/probe")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // The /initialize.json and page key gate uses this decision.
    [Theory]
    [InlineData("172.18.0.2", false, "192.168.1.9", "disabledforlocaladdresses", false)]
    [InlineData("172.18.0.2", false, "127.0.0.1", "disabledforlocaladdresses", false)]
    [InlineData("", true, "192.168.1.9", "disabledforlocaladdresses", true)]
    [InlineData("", true, "::ffff:127.0.0.1", "disabledforlocaladdresses", true)]
    [InlineData("", true, "8.8.8.8", "disabledforlocaladdresses", false)]
    [InlineData("", true, "192.168.1.9", "enabled", false)]
    public void The_api_key_goes_to_a_direct_local_caller_only_without_a_list(
        string trustedProxies, bool legacy, string peer, string authRequired, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        var security = new SecuritySettings
        {
            AuthenticationMethod = "external",
            TrustedProxies = trustedProxies,
            LegacyProxyTrust = legacy
        };

        DynamicAuthenticationMiddleware.ExternalLocalExemptionApplies(context, security, authRequired).Should().Be(expected);
    }

    [Fact]
    public void The_connection_peer_route_needs_authentication()
    {
        DynamicAuthenticationMiddleware.IsPublicPath("/api/settings/connection-peer", "GET").Should().BeFalse();
    }

    private sealed class AuthServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _dataPath;
        private readonly HttpClient _client;

        private AuthServer(WebApplication app, string dataPath)
        {
            _app = app;
            _dataPath = dataPath;
            _client = app.GetTestClient();
        }

        public static async Task<AuthServer> StartAsync(SecuritySettings security)
        {
            var dataPath = Path.Combine(Path.GetTempPath(), $"trusted-proxy-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dataPath);
            await File.WriteAllTextAsync(Path.Combine(dataPath, "config.xml"),
                "<Config><SettingsUpgradeLevel>999</SettingsUpgradeLevel><ApiKey>testkey</ApiKey></Config>");

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sportarr:DataPath"] = dataPath,
                ["Sportarr:ApiKey"] = "testkey"
            });
            var databaseName = $"trusted-proxy-{Guid.NewGuid():N}";
            builder.Services.AddSingleton<ConfigService>();
            builder.Services.AddDbContext<SportarrDbContext>(options => options.UseInMemoryDatabase(databaseName));
            builder.Services.AddScoped<SimpleAuthService>();
            builder.Services.AddAppAuthentication();

            var app = builder.Build();
            using (var scope = app.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
                db.AppSettings.Add(new AppSettings { Id = 1, SecuritySettings = JsonSerializer.Serialize(security) });
                await db.SaveChangesAsync();
            }

            // The test server has no socket. This sets the peer the way
            // Kestrel would.
            app.Use((context, next) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers[PeerHeader].ToString());
                return next(context);
            });
            app.UseConnectionPeerCapture();
            // The same options as Program.cs. They accept X-Forwarded-For
            // from any peer, so the peer capture must hold the line.
            var forwarded = new ForwardedHeadersOptions
            {
                ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
            };
            forwarded.KnownIPNetworks.Clear();
            forwarded.KnownProxies.Clear();
            app.UseForwardedHeaders(forwarded);
            app.UseDynamicAuthentication();
            app.MapGet("/api/probe", () => Results.Ok());
            app.MapGet("/page", () => Results.Ok());
            await app.StartAsync();
            return new AuthServer(app, dataPath);
        }

        public Task<HttpResponseMessage> SendAsync(string peer, params (string Name, string Value)[] headers)
            => SendAsync(peer, "/api/probe", headers);

        public async Task<HttpResponseMessage> SendAsync(string peer, string path, params (string Name, string Value)[] headers)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add(PeerHeader, peer);
            foreach (var (name, value) in headers)
            {
                request.Headers.Add(name, value);
            }
            return await _client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.DisposeAsync();
            Directory.Delete(_dataPath, recursive: true);
        }
    }
}

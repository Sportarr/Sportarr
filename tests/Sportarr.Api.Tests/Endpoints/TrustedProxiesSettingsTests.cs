using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Data;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Middleware;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Validators;

namespace Sportarr.Api.Tests.Endpoints;

public class TrustedProxiesSettingsTests
{
    private const string LegacyExternalConfig =
        "<AuthenticationMethod>external</AuthenticationMethod><ExternalAuthLegacyProxyTrust>true</ExternalAuthLegacyProxyTrust>";

    [Fact]
    public async Task A_new_external_setup_without_trusted_proxies_is_refused()
    {
        await using var server = await SettingsServer.StartAsync();

        using var response = await server.SaveSecurityAsync(s =>
        {
            s["authenticationMethod"] = "external";
            s["trustedProxies"] = "";
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Trusted proxies is required");
        (await server.ConfigAsync()).AuthenticationMethod.Should().NotBeEquivalentTo("external");
    }

    [Fact]
    public async Task A_client_cannot_set_the_legacy_marker()
    {
        await using var server = await SettingsServer.StartAsync();

        using (var empty = await server.SaveSecurityAsync(s =>
               {
                   s["authenticationMethod"] = "external";
                   s["trustedProxies"] = "";
                   s["legacyProxyTrust"] = true;
               }))
        {
            empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using var saved = await server.SaveSecurityAsync(s =>
        {
            s["authenticationMethod"] = "none";
            s["legacyProxyTrust"] = true;
        });

        saved.IsSuccessStatusCode.Should().BeTrue(await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).ExternalAuthLegacyProxyTrust.Should().BeFalse();
        (await server.StoredSecurityAsync()).LegacyProxyTrust.Should().BeFalse();
    }

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("10.0.0.0/7")]
    [InlineData("172.18.0.2, ::/0")]
    [InlineData("fd00::/15")]
    public async Task A_range_that_is_too_wide_is_refused_by_name(string list)
    {
        await using var server = await SettingsServer.StartAsync();

        using var response = await server.SaveSecurityAsync(s =>
        {
            s["authenticationMethod"] = "external";
            s["trustedProxies"] = list;
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("too wide");
        body.Should().Contain(list.Split(", ").Last());
    }

    [Theory]
    [InlineData("10/8")]
    [InlineData("192.168.1/24")]
    [InlineData("10.1")]
    [InlineData("0x0a.0.0.1")]
    [InlineData("192.168.001.010")]
    [InlineData("010.0.0.1/24")]
    public async Task A_shorthand_ipv4_entry_is_refused_by_name(string entry)
    {
        await using var server = await SettingsServer.StartAsync();

        using var response = await server.SaveSecurityAsync(s =>
        {
            s["authenticationMethod"] = "external";
            s["trustedProxies"] = entry;
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(entry);
    }

    [Fact]
    public async Task A_listed_peer_without_a_sign_in_header_is_told_to_sign_in_through_the_proxy()
    {
        await using var server = await SettingsServer.StartAsync();

        using var response = await server.SaveFromBrowserAsync(s =>
        {
            s["authenticationMethod"] = "external";
            s["trustedProxies"] = "172.18.0.2";
        }, "172.18.0.2");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Your proxy did not send a sign-in header on this request");
    }

    [Fact]
    public async Task A_script_may_send_the_api_key_in_the_query()
    {
        await using var server = await SettingsServer.StartAsync();

        using var response = await server.SaveSecurityAsync(s =>
        {
            s["authenticationMethod"] = "external";
            s["trustedProxies"] = "172.18.0.2";
        }, "127.0.0.1", query: $"apikey={SettingsServer.ApiKey}");

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_query_api_key_from_a_browser_does_not_skip_the_check()
    {
        await using var server = await SettingsServer.StartAsync();

        using var response = await server.SaveSecurityAsync(s =>
        {
            s["authenticationMethod"] = "external";
            s["trustedProxies"] = "172.18.0.2";
        }, "192.168.1.9", query: $"apikey={SettingsServer.ApiKey}", ("Origin", "http://sportarr.local"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Saving would lock you out");
    }

    [Theory]
    [InlineData("192.168.1.9", false)]
    [InlineData("192.168.1.9", true)]
    public async Task A_browser_save_that_would_lock_itself_out_is_refused(string peer, bool sendsUserHeader)
    {
        await using var server = await SettingsServer.StartAsync();
        var headers = sendsUserHeader ? new[] { ("Remote-User", "me") } : Array.Empty<(string, string)>();

        using var response = await server.SaveFromBrowserAsync(s =>
        {
            s["authenticationMethod"] = "external";
            s["trustedProxies"] = "172.18.0.2";
        }, peer, headers);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Saving would lock you out");
        (await server.ConfigAsync()).AuthenticationMethod.Should().NotBeEquivalentTo("external");
    }

    [Theory]
    [InlineData("172.18.0.2", "172.18.0.2")]
    [InlineData("::ffff:172.18.0.2", "172.18.0.0/16")]
    public async Task A_browser_save_through_a_listed_proxy_is_accepted(string peer, string list)
    {
        await using var server = await SettingsServer.StartAsync();

        using var response = await server.SaveFromBrowserAsync(s =>
        {
            s["authenticationMethod"] = "external";
            s["trustedProxies"] = list;
        }, peer, ("Remote-User", "me"));

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_script_without_the_api_key_is_held_to_the_browser_rule()
    {
        await using var server = await SettingsServer.StartAsync();

        using var wrongKey = await server.SaveSecurityAsync(s =>
        {
            s["authenticationMethod"] = "external";
            s["trustedProxies"] = "172.18.0.2";
        }, "127.0.0.1", ("X-Api-Key", "wrong"));

        wrongKey.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await wrongKey.Content.ReadAsStringAsync()).Should().Contain("Saving would lock you out");
    }

    [Fact]
    public async Task A_save_that_changes_no_proxy_trust_skips_the_lockout_check()
    {
        await using var server = await SettingsServer.StartAsync(LegacyExternalConfig);

        // An existing External install saves another setting from the LAN.
        using var response = await server.SaveFromBrowserAsync(_ => { }, "192.168.1.9");

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_new_external_setup_with_trusted_proxies_is_saved_and_synced()
    {
        await using var server = await SettingsServer.StartAsync();

        using var response = await server.SaveSecurityAsync(s =>
        {
            s["authenticationMethod"] = "external";
            s["trustedProxies"] = " 172.18.0.2,\n10.0.0.0/24 ";
        });

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        (await server.SecurityAsync())["trustedProxies"]!.GetValue<string>().Should().Be("172.18.0.2,\n10.0.0.0/24");

        var stored = await server.StoredSecurityAsync();
        stored.TrustedProxies.Should().Be("172.18.0.2,\n10.0.0.0/24");
        stored.LegacyProxyTrust.Should().BeFalse();
    }

    [Theory]
    [InlineData("172.18.0.2, proxy.local", "proxy.local")]
    [InlineData("10.0.0.0/33", "10.0.0.0/33")]
    public async Task An_entry_that_is_not_an_address_is_refused_by_name(string list, string bad)
    {
        await using var server = await SettingsServer.StartAsync();

        using var response = await server.SaveSecurityAsync(s =>
        {
            s["authenticationMethod"] = "external";
            s["trustedProxies"] = list;
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(bad);
    }

    [Fact]
    public async Task A_save_block_that_omits_the_field_keeps_the_stored_list()
    {
        await using var server = await SettingsServer.StartAsync();
        using (var first = await server.SaveSecurityAsync(s =>
               {
                   s["authenticationMethod"] = "external";
                   s["trustedProxies"] = "172.18.0.2";
               }))
        {
            first.IsSuccessStatusCode.Should().BeTrue(await first.Content.ReadAsStringAsync());
        }

        // A cached page from before this setting sends no field.
        using var second = await server.SaveSecurityAsync(s => s.Remove("trustedProxies"));

        second.IsSuccessStatusCode.Should().BeTrue(await second.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).TrustedProxies.Should().Be("172.18.0.2");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_existing_external_install_can_still_save_with_an_empty_list(bool legacy)
    {
        await using var server = await SettingsServer.StartAsync(
            $"<AuthenticationMethod>external</AuthenticationMethod><ExternalAuthLegacyProxyTrust>{legacy.ToString().ToLowerInvariant()}</ExternalAuthLegacyProxyTrust>");

        using var response = await server.SaveSecurityAsync(_ => { });

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).ExternalAuthLegacyProxyTrust.Should().Be(legacy);
        (await server.SecurityAsync())["legacyProxyTrust"]!.GetValue<bool>().Should().Be(legacy);
    }

    [Fact]
    public async Task An_upgraded_install_cannot_save_a_list_from_a_direct_browser()
    {
        await using var server = await SettingsServer.StartAsync(LegacyExternalConfig);

        // This browser is not behind the listed proxy, so the save would
        // lock it out.
        using var response = await server.SaveFromBrowserAsync(s => s["trustedProxies"] = "172.18.0.2", "192.168.1.9");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Saving would lock you out");
        (await server.ConfigAsync()).TrustedProxies.Should().BeEmpty();
    }

    [Fact]
    public async Task Setting_a_list_clears_the_legacy_marker()
    {
        await using var server = await SettingsServer.StartAsync(LegacyExternalConfig);

        using var response = await server.SaveSecurityAsync(s => s["trustedProxies"] = "172.18.0.2");

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).ExternalAuthLegacyProxyTrust.Should().BeFalse();
        (await server.StoredSecurityAsync()).LegacyProxyTrust.Should().BeFalse();
    }

    [Fact]
    public async Task Turning_external_off_clears_the_legacy_marker()
    {
        await using var server = await SettingsServer.StartAsync(LegacyExternalConfig);

        using (var off = await server.SaveSecurityAsync(s => s["authenticationMethod"] = "none"))
        {
            off.IsSuccessStatusCode.Should().BeTrue(await off.Content.ReadAsStringAsync());
        }
        (await server.ConfigAsync()).ExternalAuthLegacyProxyTrust.Should().BeFalse();

        using var on = await server.SaveSecurityAsync(s => s["authenticationMethod"] = "external");
        on.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("172.18.0.2", "172.18.0.2")]
    [InlineData("::ffff:172.18.0.2", "172.18.0.2")]
    [InlineData("fd00::5", "fd00::5")]
    public async Task The_connection_peer_route_returns_the_tcp_peer(string peer, string expected)
    {
        await using var server = await SettingsServer.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/settings/connection-peer");
        request.Headers.Add(SettingsServer.PeerHeader, peer);
        request.Headers.Add("X-Forwarded-For", "203.0.113.50");

        using var response = await server.Client.SendAsync(request);

        response.IsSuccessStatusCode.Should().BeTrue();
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        body["address"]!.GetValue<string>().Should().Be(expected);
        body["forwarded"]!.GetValue<bool>().Should().BeTrue();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("X-Forwarded-For", true)]
    [InlineData("Remote-User", true)]
    public async Task The_connection_peer_route_says_whether_a_proxy_carried_the_request(string? header, bool expected)
    {
        await using var server = await SettingsServer.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/settings/connection-peer");
        request.Headers.Add(SettingsServer.PeerHeader, "192.168.1.9");
        if (header != null)
        {
            request.Headers.Add(header, header == "Remote-User" ? "me" : "203.0.113.50");
        }

        using var response = await server.Client.SendAsync(request);

        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        body["forwarded"]!.GetValue<bool>().Should().Be(expected);
        body["address"]!.GetValue<string>().Should().Be("192.168.1.9");
    }

    private sealed class SettingsServer : IAsyncDisposable
    {
        public const string PeerHeader = "X-Test-Peer";
        public const string ApiKey = "testkey";
        private readonly WebApplication _app;
        private readonly string _dataPath;
        public HttpClient Client { get; }

        private SettingsServer(WebApplication app, string dataPath)
        {
            _app = app;
            _dataPath = dataPath;
            Client = app.GetTestClient();
        }

        // A script: it sends the API key and no Origin.
        public Task<HttpResponseMessage> SaveSecurityAsync(Action<JsonObject> change)
            => SaveSecurityAsync(change, "127.0.0.1", ("X-Api-Key", ApiKey));

        public Task<HttpResponseMessage> SaveSecurityAsync(Action<JsonObject> change, string peer, params (string Name, string Value)[] headers)
            => SaveSecurityAsync(change, peer, null, headers);

        public async Task<HttpResponseMessage> SaveSecurityAsync(Action<JsonObject> change, string peer, string? query, params (string Name, string Value)[] headers)
        {
            var settings = JsonNode.Parse(await Client.GetStringAsync("api/settings"))!.AsObject();
            var security = JsonNode.Parse(settings["securitySettings"]!.GetValue<string>())!.AsObject();
            change(security);
            settings["securitySettings"] = security.ToJsonString();
            using var request = new HttpRequestMessage(HttpMethod.Put, query == null ? "api/settings" : $"api/settings?{query}") { Content = JsonContent.Create(settings) };
            request.Headers.Add(PeerHeader, peer);
            foreach (var (name, value) in headers)
            {
                request.Headers.Add(name, value);
            }
            return await Client.SendAsync(request);
        }

        // A browser: it sends the key it read from the page, and Origin.
        public Task<HttpResponseMessage> SaveFromBrowserAsync(Action<JsonObject> change, string peer, params (string Name, string Value)[] headers)
            => SaveSecurityAsync(change, peer, headers.Append(("X-Api-Key", ApiKey)).Append(("Origin", "http://sportarr.local")).ToArray());

        public async Task<JsonObject> SecurityAsync()
        {
            var settings = JsonNode.Parse(await Client.GetStringAsync("api/settings"))!.AsObject();
            return JsonNode.Parse(settings["securitySettings"]!.GetValue<string>())!.AsObject();
        }

        public Task<Config> ConfigAsync() => _app.Services.GetRequiredService<ConfigService>().GetConfigAsync();

        public async Task<SecuritySettings> StoredSecurityAsync()
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
            var row = await db.AppSettings.AsNoTracking().FirstAsync();
            return JsonSerializer.Deserialize<SecuritySettings>(row.SecuritySettings)!;
        }

        public static async Task<SettingsServer> StartAsync(string extraConfig = "")
        {
            var dataPath = Path.Combine(Path.GetTempPath(), $"trusted-proxies-settings-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dataPath);
            await File.WriteAllTextAsync(Path.Combine(dataPath, "config.xml"),
                $"<Config><SettingsUpgradeLevel>999</SettingsUpgradeLevel><ApiKey>{ApiKey}</ApiKey>{extraConfig}</Config>");

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sportarr:DataPath"] = dataPath
            });
            var databaseName = $"trusted-proxies-settings-{Guid.NewGuid():N}";
            builder.Services.AddSingleton<ConfigService>();
            builder.Services.AddDbContext<SportarrDbContext>(options =>
                options.UseInMemoryDatabase(databaseName));
            builder.Services.AddValidatorsFromAssemblyContaining<ScheduleDvrRecordingRequestValidator>();
            builder.Services.AddScoped<SimpleAuthService>();
            builder.Services.AddScoped<FileFormatManager>();
            builder.Services.AddSingleton<IUpdateMethodSource>(new FakeUpdateMethodSource());

            var app = builder.Build();
            // The test server has no socket. This sets the peer the way
            // Kestrel would, before the capture and the forwarded headers.
            app.Use((context, next) =>
            {
                var peer = context.Request.Headers[PeerHeader].ToString();
                context.Connection.RemoteIpAddress = IPAddress.Parse(string.IsNullOrEmpty(peer) ? "127.0.0.1" : peer);
                return next(context);
            });
            app.UseConnectionPeerCapture();
            var forwarded = new ForwardedHeadersOptions
            {
                ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
            };
            forwarded.KnownIPNetworks.Clear();
            forwarded.KnownProxies.Clear();
            app.UseForwardedHeaders(forwarded);
            app.MapSettingsEndpoints();
            await app.StartAsync();
            return new SettingsServer(app, dataPath);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
            Directory.Delete(_dataPath, recursive: true);
        }
    }
}

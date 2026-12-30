using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Sportarr.Api.Models;
using Sportarr.Api.Tests.SingleSignOn;
using Xunit;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// The gate under LDAP. It is always required, like single sign-on, and
/// it takes the session cookie of the login route.
/// </summary>
public class LdapGateTests
{
    private static Action<Config> WithLdapOn() => config =>
    {
        config.AuthenticationMethod = "ldap";
        config.LdapHost = LdapTestServer.Host;
        config.LdapBaseDn = LdapTestServer.BaseDn;
        config.LdapIdAttribute = LdapTestServer.IdAttribute;
        config.LdapAccounts.Add(new SsoAccount
        {
            ProviderKey = LdapTestServer.DirectoryKey,
            Subject = "id-jane",
            Label = "jane",
        });
    };

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.1.50")]
    [InlineData("8.8.8.8")]
    public async Task The_gate_asks_for_a_sign_in_from_a_local_address_too(string peer)
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn()(config);
            config.AuthenticationRequired = "DisabledForLocalAddresses";
        });
        var browser = server.Browser(peer);

        using var api = await browser.GetAsync("/api/probe");

        // The rule for local addresses belongs to Forms and Basic. LDAP
        // does not have it, as single sign-on does not.
        api.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await api.Content.ReadAsStringAsync()).Should().Be("{\"error\":\"Unauthorized\"}");
    }

    [Fact]
    public async Task The_api_key_still_works_under_ldap()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());

        using var response = await server.Browser().GetAsync("/api/probe", ("X-Api-Key", LdapTestServer.ApiKey));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_session_cookie_is_taken_under_ldap()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        var browser = server.Browser();

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "hunter2", rememberMe = false });
        login.StatusCode.Should().Be(HttpStatusCode.OK);

        using var probe = await browser.GetAsync("/api/probe");

        probe.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_api_request_without_one_gets_401()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());

        using var probe = await server.Browser().GetAsync("/api/probe");

        probe.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await probe.Content.ReadAsStringAsync()).Should().Be("{\"error\":\"Unauthorized\"}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_basic_header_with_the_right_local_pair_gets_401_under_ldap(bool secondWayIn)
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn()(config);
            config.LdapAllowPassword = secondWayIn;
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });

        var credentials = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("owner:correct horse"));
        using var probe = await server.Browser().SendAsync(HttpMethod.Get, "/api/probe", null,
            ("Authorization", "Basic " + credentials));

        // The gate tries Basic only when Basic is the method. Under LDAP the
        // right pair is no way in, with the second way in on and with it off.
        probe.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await probe.Content.ReadAsStringAsync()).Should().Be("{\"error\":\"Unauthorized\"}");
    }

    [Fact]
    public async Task The_initialize_json_gives_no_api_key_to_a_caller_with_no_session_under_ldap()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn()(config);
            config.AuthenticationRequired = "DisabledForLocalAddresses";
        });

        using var key = await server.Browser("127.0.0.1").GetAsync("/initialize.json");

        // The rule for local addresses belongs to Forms and Basic. LDAP does
        // not have it, so a local address gets no key either.
        key.StatusCode.Should().Be(HttpStatusCode.OK);
        (await key.Content.ReadAsStringAsync()).Should().Be("false", "no key for a caller with no session");
    }

    [Fact]
    public async Task The_auth_check_says_ldap_and_nothing_about_the_directory()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());

        // Not signed in. The body holds the named fields and nothing else.
        using var check = await server.Browser().GetAsync("/api/auth/check");
        var state = JsonNode.Parse(await check.Content.ReadAsStringAsync())!.AsObject();
        state.Select(pair => pair.Key).Should().BeEquivalentTo("authenticated", "authMethod");
        state["authenticated"]!.GetValue<bool>().Should().BeFalse();
        state["authMethod"]!.GetValue<string>().Should().Be("ldap");

        // Signed in. The name comes with the two fields above.
        var browser = server.Browser();
        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "hunter2", rememberMe = false });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        using var withSession = await browser.GetAsync("/api/auth/check");
        var signedIn = JsonNode.Parse(await withSession.Content.ReadAsStringAsync())!.AsObject();
        signedIn.Select(pair => pair.Key).Should().BeEquivalentTo("authenticated", "username", "authMethod");
        signedIn["authenticated"]!.GetValue<bool>().Should().BeTrue();
        signedIn["username"]!.GetValue<string>().Should().Be("jane");
        signedIn["authMethod"]!.GetValue<string>().Should().Be("ldap");
    }
}
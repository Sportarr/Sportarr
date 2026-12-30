using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Sportarr.Api.Services.Ldap;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// The test route of the settings page. It sits behind the gate, it makes
/// no session, and it answers every refusal with one sentence.
/// </summary>
public class LdapTestRouteTests
{
    private static async Task<string> ErrorOfAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!.GetValue<string>();
    }

    private static Task<HttpResponseMessage> TestAsync(LdapTestServer server, JsonObject block,
        string username = "jane", string password = "hunter2") =>
        server.PostAsync("/api/settings/ldap/test", new JsonObject
        {
            ["ldap"] = block.DeepClone(),
            ["username"] = username,
            ["password"] = password,
        });

    [Fact]
    public async Task The_test_route_is_behind_the_gate()
    {
        await using var server = await LdapTestServer.StartAsync();
        var browser = server.Browser();

        // No session and no API key. The gate answers, and the directory
        // is never asked.
        using var refused = await browser.SendAsync(HttpMethod.Post, "/api/settings/ldap/test", new JsonObject
        {
            ["ldap"] = server.LdapBlock(),
            ["username"] = "jane",
            ["password"] = "hunter2",
        });

        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        server.Directory.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_passed_test_answers_with_the_test_id_and_the_account_and_makes_no_session()
    {
        await using var server = await LdapTestServer.StartAsync();

        using var response = await TestAsync(server, server.LdapBlock());
        var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        answer["testId"]!.GetValue<string>().Should().NotBeEmpty();
        answer["providerKey"]!.GetValue<string>().Should().Be(LdapTestServer.DirectoryKey);
        answer["subject"]!.GetValue<string>().Should().Be("id-jane");
        answer["label"]!.GetValue<string>().Should().Be("jane");
        response.Headers.TryGetValues("Set-Cookie", out _).Should().BeFalse("the test makes no session");
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    public static TheoryData<string, string, string, string> Refusals() => new()
    {
        { "an empty password", "jane", "", "Enter the password of the account." },
        { "a password of white space only", "jane", "   ", "Enter the password of the account." },
        { "no entry for the username", "jane", "hunter2", "No entry matches the user filter for this username." },
        { "two entries for the username", "jane", "hunter2", "More than one entry matches the user filter. The filter must find exactly one entry." },
        { "an entry with no ID value", "jane", "hunter2", "The entry has no value for the ID attribute. Choose an attribute that every account has." },
        { "a wrong password", "jane", "hunter2", "The directory refused this username and password." },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Every_refusal_has_its_sentence(string what, string username, string password, string expected)
    {
        await using var server = await LdapTestServer.StartAsync();
        // The made-up directory answers what the row needs. The empty and
        // the white-space password never reach it.
        switch (what)
        {
            case "no entry for the username":
                server.Directory.Find = (_, _, _) => Task.FromResult<LdapLookup>(new LdapLookup.NotFound());
                break;
            case "two entries for the username":
                server.Directory.Find = (_, _, _) => Task.FromResult<LdapLookup>(new LdapLookup.Ambiguous());
                break;
            case "an entry with no ID value":
                server.Directory.Find = (_, _, _) => Task.FromResult<LdapLookup>(new LdapLookup.NoId("uid=jane,dc=example,dc=com"));
                break;
            case "a wrong password":
                server.Directory.Bind = (_, _, _, _) => Task.FromResult(false);
                break;
        }

        using var response = await TestAsync(server, server.LdapBlock(), username, password);

        (await ErrorOfAsync(response)).Should().Be(expected, what);
    }

    [Fact]
    public async Task A_directory_that_fails_gives_its_message()
    {
        await using var server = await LdapTestServer.StartAsync();
        server.Directory.Find = (_, _, _) => throw new LdapDirectoryException(LdapDirectoryException.Unreachable,
            "The directory server at ldap.test did not answer.");

        using var response = await TestAsync(server, server.LdapBlock());

        (await ErrorOfAsync(response)).Should().Be("The directory server at ldap.test did not answer.");
    }

    [Fact]
    public async Task With_no_encryption_a_public_host_is_refused_before_any_contact()
    {
        await using var server = await LdapTestServer.StartAsync();
        var block = server.LdapBlock();
        block["encryption"] = "none";
        // An address, so the rule needs no lookup of a name.
        block["host"] = "8.8.8.8";

        using var response = await TestAsync(server, block);

        (await ErrorOfAsync(response)).Should().Be("Host must be on your own network when Encryption is none.");
        server.Directory.Calls.Should().BeEmpty();
    }

    public static TheoryData<string, Action<JsonObject>, string> BreakingValues() => new()
    {
        {
            "a host with a scheme", block => block["host"] = "https://ldap.test",
            "Host must be a host name or an IP address with no scheme, no path and no space."
        },
        {
            "a port of zero", block => block["port"] = 0,
            "Port must be a number from 1 to 65535."
        },
        {
            "a filter with no username", block => block["userFilter"] = "(uid=jane)",
            "User filter must hold {username} at least one time."
        },
    };

    [Theory]
    [MemberData(nameof(BreakingValues))]
    public async Task A_value_that_breaks_a_rule_is_refused_before_any_contact(string what, Action<JsonObject> breakIt, string expected)
    {
        await using var server = await LdapTestServer.StartAsync();
        var block = server.LdapBlock();
        breakIt(block);

        using var response = await TestAsync(server, block);

        (await ErrorOfAsync(response)).Should().Be(expected, what);
        server.Directory.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task The_mask_in_a_test_means_the_stored_bind_password()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            config.LdapBindDn = "cn=search,dc=example,dc=com";
            config.LdapBindPassword = "stored-bind-secret";
        });
        LdapSettings? seen = null;
        server.Directory.Find = (settings, username, _) =>
        {
            seen = settings;
            return Task.FromResult<LdapLookup>(new LdapLookup.Found($"uid={username},{settings.BaseDn}", $"id-{username}"));
        };
        var block = server.LdapBlock();
        block["bindDn"] = "cn=search,dc=example,dc=com";
        block["bindPassword"] = "••••••••";

        using var response = await TestAsync(server, block);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        seen!.BindPassword.Should().Be("stored-bind-secret");
    }
}
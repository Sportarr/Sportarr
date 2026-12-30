using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Ldap;
using Sportarr.Api.Tests.SingleSignOn;
using Xunit;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// The login route of an LDAP install. The local pair is checked first
/// when the copy allows it. The directory gets every other sign-in, and
/// a save that lands while the sign-in runs ends the session.
/// </summary>
public class LdapLoginRouteTests
{
    private static SsoAccount JaneAccount => new()
    {
        ProviderKey = LdapTestServer.DirectoryKey,
        Subject = "id-jane",
        Label = "jane",
    };

    /// <summary>An install with LDAP on and Jane on the list.</summary>
    private static Action<Config> WithLdapOn(params SsoAccount[] accounts) => config =>
    {
        config.AuthenticationMethod = "ldap";
        config.LdapHost = LdapTestServer.Host;
        config.LdapBaseDn = LdapTestServer.BaseDn;
        config.LdapIdAttribute = LdapTestServer.IdAttribute;
        foreach (var account in accounts.Length > 0 ? accounts : new[] { JaneAccount })
        {
            config.LdapAccounts.Add(account);
        }
    };

    [Fact]
    public async Task A_listed_account_signs_in_and_gets_a_session_cookie()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        var browser = server.Browser();

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "hunter2", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.OK);
        (await login.Content.ReadAsStringAsync()).Should().Contain("Login successful");
        browser.Cookie("SportarrAuth").Should().NotBeNullOrEmpty();

        using var check = await browser.GetAsync("/api/auth/check");
        var state = JsonNode.Parse(await check.Content.ReadAsStringAsync())!.AsObject();
        state["authenticated"]!.GetValue<bool>().Should().BeTrue();
        state["authMethod"]!.GetValue<string>().Should().Be("ldap");
        state["username"]!.GetValue<string>().Should().Be("jane");

        var stored = (await server.SessionsAsync()).Single();
        stored.Username.Should().Be("jane");
        stored.IpAddress.Should().Be("192.168.1.50");
        stored.UserAgent.Should().Be("TestBrowser/1.0");
        stored.RememberMe.Should().BeFalse();
    }

    [Fact]
    public async Task An_account_that_is_not_on_the_list_gets_401_and_its_password_never_reaches_the_directory()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        var browser = server.Browser();

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "bob", password = "bobsecret", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
        // The search ran, but the bind with the typed password never did.
        server.Directory.Calls.Should().ContainSingle(call => call.Method == "Find" && call.Dn == "bob");
        server.Directory.Binds.Should().BeEmpty("the password of an account that is not on the list never reaches the directory");
    }

    [Fact]
    public async Task A_wrong_password_gets_401_and_no_cookie()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        server.Directory.Bind = (_, _, _, _) => Task.FromResult(false);
        var browser = server.Browser();

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "wrong", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
        server.Directory.Binds.Should().ContainSingle();
    }

    [Fact]
    public async Task An_empty_password_never_reaches_the_directory()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        var browser = server.Browser();

        using var empty = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "", rememberMe = false });
        using var white = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "   ", rememberMe = false });

        // The login validator takes an empty and a white-space password
        // before the route runs. Neither goes to the directory.
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        white.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
        server.Directory.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_password_of_spaces_gets_400_from_the_validator_and_never_reaches_the_directory()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        var browser = server.Browser();

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "   ", rememberMe = false });

        // The login validator takes a white-space password before the route
        // runs, so the answer is a validation problem that names the field,
        // not a refusal of the sign-in. The directory is never asked.
        login.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        JsonNode.Parse(await login.Content.ReadAsStringAsync())!["errors"]!["Password"]![0]!.GetValue<string>()
            .Should().Be("Password is required.");
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
        server.Directory.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_username_of_more_than_100_characters_never_reaches_the_directory()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        var browser = server.Browser();

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = new string('j', 101), password = "hunter2", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        browser.Cookie("SportarrAuth").Should().BeNull();
        server.Directory.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_directory_that_fails_gives_503_with_the_sentence_and_no_session()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        server.Directory.Find = (_, _, _) => throw new LdapDirectoryException(LdapDirectoryException.Unreachable,
            $"The directory server at {LdapTestServer.Host} did not answer.");
        var browser = server.Browser();

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "hunter2", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        JsonNode.Parse(await login.Content.ReadAsStringAsync())!["error"]!.GetValue<string>()
            .Should().Be("The directory server did not answer. Try again in a moment.");
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
        // The message of the outcome goes to the log, and never to the page.
        server.Logs.Should().Contain(line => line.Contains($"The directory server at {LdapTestServer.Host} did not answer.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_right_local_pair_signs_in_and_the_directory_is_never_asked()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn()(config);
            config.LdapAllowPassword = true;
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        var browser = server.Browser();

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.OK);
        browser.Cookie("SportarrAuth").Should().NotBeNullOrEmpty();
        (await server.SessionsAsync()).Single().Username.Should().Be("owner");
        server.Directory.Calls.Should().BeEmpty("the local pair is right, so the directory is never asked");
    }

    [Fact]
    public async Task A_wrong_local_password_goes_on_to_the_directory()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn()(config);
            config.LdapAllowPassword = true;
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        var browser = server.Browser();

        // The typed username is the local one, but the password is wrong.
        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "wrong", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
        // The route went on to the directory with the local username. The
        // name it finds is not on the list, so the password never goes out.
        server.Directory.Calls.Should().ContainSingle(call => call.Method == "Find" && call.Dn == "owner");
        server.Directory.Binds.Should().BeEmpty();
    }

    [Fact]
    public async Task With_the_second_way_in_off_the_local_pair_is_no_way_in()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn()(config);
            // LdapAllowPassword stays false.
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        var browser = server.Browser();

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });

        // The local branch is skipped and the directory refuses the name.
        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
        server.Directory.Calls.Should().ContainSingle(call => call.Method == "Find" && call.Dn == "owner");
    }

    [Fact]
    public async Task The_flag_of_the_other_method_does_not_open_the_local_pair_under_ldap()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn()(config);
            // LdapAllowPassword stays false. The flag of single sign-on is on.
            config.SsoAllowPassword = true;
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        var browser = server.Browser();

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });

        // The route reads the flag of the method in use, which is LDAP, so
        // the local pair is no way in and the name goes to the directory.
        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
        server.Directory.Calls.Should().ContainSingle(call => call.Method == "Find" && call.Dn == "owner");
        server.Directory.Binds.Should().BeEmpty();
    }

    [Fact]
    public async Task A_local_pair_that_ends_after_the_second_way_in_went_off_gets_no_session()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn()(config);
            config.LdapAllowPassword = true;
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        var browser = server.Browser();
        // Another request turns the second way in off after this login made
        // its session but before its second look. The look ends the session.
        server.BeforeSessionSaved = () => server.ChangeStoredSecurity(copy => copy.LdapAllowPassword = false);

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await server.SessionsAsync()).Should().BeEmpty();
        browser.Cookie("SportarrAuth").Should().BeNull();
    }

    [Fact]
    public async Task No_session_when_the_password_changes_between_the_two_looks_at_the_local_pair()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn()(config);
            config.LdapAllowPassword = true;
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        var browser = server.Browser();
        // The session row gets written, and another request stores a new
        // password at that moment. The second look at the pair sees it.
        server.BeforeSessionSaved = () => server.ChangeStoredSecurity(copy => copy.PasswordHash = Convert.ToBase64String(new byte[32]));

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await server.SessionsAsync()).Should().BeEmpty();
        browser.Cookie("SportarrAuth").Should().BeNull();
    }

    [Fact]
    public async Task No_session_when_the_copy_changes_method_after_the_local_session_was_made()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn()(config);
            config.LdapAllowPassword = true;
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        var browser = server.Browser();
        // The session row gets written, and another request changes the
        // copy to forms at that moment. config.xml still names LDAP, so
        // the second look at the copy has to see the change.
        server.BeforeSessionSaved = () => server.ChangeStoredSecurity(copy => copy.AuthenticationMethod = "forms");

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await server.SessionsAsync()).Should().BeEmpty();
        browser.Cookie("SportarrAuth").Should().BeNull();
    }

    [Fact]
    public async Task No_session_while_the_gates_copy_does_not_name_ldap()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        var browser = server.Browser();
        // config.xml says LDAP. The copy for the gate says forms, as a save
        // that failed half way leaves it.
        server.ChangeStoredSecurity(copy => copy.AuthenticationMethod = "forms");

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "hunter2", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
        server.Directory.Calls.Should().BeEmpty("the route reads the method from the copy, and the copy says forms");
    }

    [Fact]
    public async Task No_session_for_a_directory_sign_in_when_the_copy_names_ldap_with_no_generation()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        var browser = server.Browser();
        // config.xml names LDAP and Jane is on the list. The copy for the
        // gate holds the method with no generation, as a hand write of the
        // row leaves it. No save writes such a copy.
        server.WriteStoredSecurity("""{"AuthenticationMethod":"ldap"}""");

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "hunter2", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task No_session_for_the_local_pair_when_the_copy_names_ldap_with_no_generation()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn()(config);
            config.LdapAllowPassword = true;
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        var browser = server.Browser();
        // The copy for the gate holds the method, the flag, the username
        // and the hash of the local password, and no generation. The pair
        // is right, but a session needs a generation above 0.
        var salt = new byte[16];
        System.Security.Cryptography.RandomNumberGenerator.Fill(salt);
        var hash = Microsoft.AspNetCore.Cryptography.KeyDerivation.KeyDerivation.Pbkdf2("correct horse", salt,
            Microsoft.AspNetCore.Cryptography.KeyDerivation.KeyDerivationPrf.HMACSHA512, 210000, 32);
        server.WriteStoredSecurity($$"""{"AuthenticationMethod":"ldap","LdapAllowPassword":true,"Username":"owner","PasswordHash":"{{Convert.ToBase64String(hash)}}","PasswordSalt":"{{Convert.ToBase64String(salt)}}","PasswordIterations":210000}""");

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
        server.Directory.Calls.Should().BeEmpty("the local pair is checked before the directory");
    }

    [Fact]
    public async Task An_account_that_leaves_the_list_during_the_sign_in_gets_no_session()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        var browser = server.Browser();
        // Another request removes the account while the sign-in runs.
        server.Directory.Bind = async (_, _, _, _) =>
        {
            var configService = server.Services.GetRequiredService<ConfigService>();
            await configService.UpdateConfigAsync(config => config.LdapAccounts.RemoveAt(0));
            return true;
        };

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "hunter2", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_method_change_during_the_sign_in_leaves_no_session()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        var browser = server.Browser();
        // Another request changes the method while the sign-in runs.
        server.Directory.Bind = async (_, _, _, _) =>
        {
            var configService = server.Services.GetRequiredService<ConfigService>();
            await configService.UpdateConfigAsync(config => config.AuthenticationMethod = "Forms");
            server.ChangeStoredSecurity(copy => copy.AuthenticationMethod = "forms");
            return true;
        };

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "hunter2", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_method_change_in_the_file_during_the_sign_in_leaves_no_session()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        var browser = server.Browser();
        // The sign-in's bind changes config.xml only. The copy still names
        // LDAP, so the session is made, and the fresh look has to see the
        // file and end it.
        server.Directory.Bind = async (_, _, _, _) =>
        {
            var configService = server.Services.GetRequiredService<ConfigService>();
            await configService.UpdateConfigAsync(config => config.AuthenticationMethod = "Forms");
            return true;
        };

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "hunter2", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task No_session_when_the_copy_changes_method_after_the_directory_session_was_made()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        var browser = server.Browser();
        // The session row gets written, and another request changes the
        // copy to forms at that moment. config.xml still names LDAP, so
        // the look after the session has to see the change.
        server.BeforeSessionSaved = () => server.ChangeStoredSecurity(copy => copy.AuthenticationMethod = "forms");

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "hunter2", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_directory_change_during_the_sign_in_leaves_no_session()
    {
        // Jane is on the list under the new directory key too, so the list
        // leg passes and only the directory key of the sign-in shows the
        // change.
        const string otherKey = "ldap://ldap2.test/dc=example,dc=com#entryuuid";
        await using var server = await LdapTestServer.StartAsync(config =>
            WithLdapOn(
                new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "jane" },
                new SsoAccount { ProviderKey = otherKey, Subject = "id-jane", Label = "jane" })(config));
        var browser = server.Browser();
        // The sign-in's bind changes the directory in config.xml. The session
        // was made against the directory of the start, and the fresh look
        // sees another one, so it ends the session.
        server.Directory.Bind = async (_, _, _, _) =>
        {
            var configService = server.Services.GetRequiredService<ConfigService>();
            await configService.UpdateConfigAsync(config => config.LdapHost = "ldap2.test");
            return true;
        };

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "hunter2", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_filter_change_during_the_sign_in_leaves_no_session()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        var browser = server.Browser();
        // Another request changes the user filter while the sign-in runs.
        // The filter decides who can sign in, so the fresh look reads a
        // different fingerprint and ends the session.
        server.Directory.Bind = async (_, _, _, _) =>
        {
            var configService = server.Services.GetRequiredService<ConfigService>();
            await configService.UpdateConfigAsync(config => config.LdapUserFilter = "(mail={username})");
            return true;
        };

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "hunter2", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        browser.Cookie("SportarrAuth").Should().BeNull();
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Forms")]
    [InlineData("Basic")]
    [InlineData("None")]
    [InlineData("Sso")]
    public async Task With_another_method_the_login_route_never_asks_the_directory(string method)
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            // The LDAP values stay in the file, but the method is another one.
            config.AuthenticationMethod = method;
            config.AuthenticationRequired = "Enabled";
            config.LdapHost = LdapTestServer.Host;
            config.LdapBaseDn = LdapTestServer.BaseDn;
            config.LdapAccounts.Add(JaneAccount);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        var browser = server.Browser();

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });

        // The route does what it does for the method. The forms, basic and
        // none password signs in, and single sign-on refuses the password.
        login.StatusCode.Should().Be(method == "Sso" ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
        server.Directory.Calls.Should().BeEmpty("the method of the copy is not LDAP");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Remember_me_gives_the_long_session_and_without_it_the_short_one(bool rememberMe)
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        var browser = server.Browser();

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = "hunter2", rememberMe });

        login.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = (await server.SessionsAsync()).Single();
        stored.RememberMe.Should().Be(rememberMe);
        (stored.ExpiresAt - stored.CreatedAt).Should().BeCloseTo(
            rememberMe ? TimeSpan.FromDays(30) : TimeSpan.FromDays(7), TimeSpan.FromMinutes(1));

        var cookie = browser.SetCookies.Single(c => c.StartsWith("SportarrAuth=", StringComparison.Ordinal));
        var expires = cookie.Split(';', StringSplitOptions.TrimEntries)
            .Single(part => part.StartsWith("expires=", StringComparison.OrdinalIgnoreCase))[8..];
        (DateTimeOffset.Parse(expires, CultureInfo.InvariantCulture) - DateTimeOffset.UtcNow)
            .Should().BeCloseTo(rememberMe ? TimeSpan.FromDays(30) : TimeSpan.FromDays(7), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task No_log_line_holds_the_typed_password()
    {
        const string rare = "the-rare-directory-password";
        await using var server = await LdapTestServer.StartAsync(WithLdapOn());
        var browser = server.Browser();

        // A sign-in that passes.
        using var pass = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = rare, rememberMe = false });
        pass.StatusCode.Should().Be(HttpStatusCode.OK);

        // A sign-in that fails at the bind.
        server.Directory.Bind = (_, _, _, _) => Task.FromResult(false);
        using var wrong = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = rare, rememberMe = false });
        wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // A sign-in that fails because the directory is down.
        server.Directory.Find = (_, _, _) => throw new LdapDirectoryException(LdapDirectoryException.Unreachable,
            $"The directory server at {LdapTestServer.Host} did not answer.");
        using var down = await server.Browser().SendAsync(HttpMethod.Post, "/api/login", new { username = "jane", password = rare, rememberMe = false });
        down.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        server.Logs.Should().NotContain(line => line.Contains(rare, StringComparison.Ordinal));
    }
}
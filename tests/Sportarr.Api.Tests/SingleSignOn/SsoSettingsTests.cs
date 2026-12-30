using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Sportarr.Api.Models;

namespace Sportarr.Api.Tests.SingleSignOn;

/// <summary>
/// A wrong single sign-on value locks the person out, and a typed-in
/// account lets a stranger in. A save must refuse both.
/// </summary>
public class SsoSettingsTests
{
    private const string NeedsTest = "Use Sign in to test first. A change of the single sign-on settings is saved only after a test sign-in with these values has passed in the last 10 minutes.";
    private const string OtherValues = "The values changed after the test sign-in. Use Sign in to test again, then save.";
    private const string OnlyByTest = "An account gets on the list only by a test sign-in. Use Sign in to test, then save.";
    private const string TestedAccountMissing = "The account of the test sign-in must be on the list. Without it, nobody could sign in after this save.";
    private const string EnterCredentials = "Enter a username and a password, or turn off \"Also allow the username and password\".";
    private const string NoCarryOver = EnterCredentials + " A password that was set before does not carry over.";

    private sealed class ManualTime : TimeProvider
    {
        private TimeSpan _offset = TimeSpan.Zero;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;
        public void Advance(TimeSpan by) => _offset += by;
    }

    private static async Task<string> ErrorOfAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!.GetValue<string>();
    }

    private static Action<JsonObject> TurnOn(JsonObject block, string? testId) => security =>
    {
        security["authenticationMethod"] = "sso";
        var copy = block.DeepClone().AsObject();
        if (testId != null) copy["testId"] = testId;
        security["sso"] = copy;
    };

    private static (string, string) Jane(FakeProvider provider) => (provider.Issuer, "subject-jane");

    // ---- Turning it on ----

    [Fact]
    public async Task Turning_single_sign_on_on_is_refused_without_a_test_sign_in()
    {
        await using var server = await SsoTestServer.StartAsync();

        using var saved = await server.SaveAsync(TurnOn(server.OidcBlock(Jane(server.Provider)), testId: null));

        (await ErrorOfAsync(saved)).Should().Be(NeedsTest);
        (await server.ConfigAsync()).AuthenticationMethod.Should().Be("None");
        (await server.ConfigAsync()).SsoClientSecret.Should().BeEmpty();
        (await server.StoredSecurityAsync()).AuthenticationMethod.Should().Be("none");
    }

    [Fact]
    public async Task After_a_passed_test_the_save_stores_the_values_and_the_tested_account()
    {
        await using var server = await SsoTestServer.StartAsync();
        var block = server.OidcBlock(Jane(server.Provider));
        var (testId, page) = await server.RunTestAsync(block);
        page.Should().Contain("The test sign-in passed.");

        using var saved = await server.SaveAsync(TurnOn(block, testId));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var config = await server.ConfigAsync();
        config.AuthenticationMethod.Should().Be("sso");
        config.SsoProviderType.Should().Be("oidc");
        config.SsoProviderName.Should().Be("Test ID");
        config.SsoIssuer.Should().Be(server.Provider.Issuer);
        config.SsoClientId.Should().Be(FakeProvider.ClientId);
        config.SsoClientSecret.Should().Be(FakeProvider.ClientSecret);
        config.SsoAppUrl.Should().Be("https://sportarr.test");
        config.SsoAllowPassword.Should().BeFalse();
        // The label comes from the provider. The request said "typed in".
        config.SsoAccounts.Should().BeEquivalentTo([new SsoAccount { ProviderKey = server.Provider.Issuer, Subject = "subject-jane", Label = "Jane Example" }]);

        // The sign-in now works with the saved values.
        var browser = server.Browser();
        using var start = await browser.GetAsync("/api/auth/sso/start");
        using var done = await browser.GetAsync(server.Provider.Authorize(start.Headers.Location!.ToString()).ToString());
        done.StatusCode.Should().Be(HttpStatusCode.OK);
        using var probe = await browser.GetAsync("/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_copy_in_the_database_holds_the_method_and_the_flag_and_never_the_secret()
    {
        await using var server = await SsoTestServer.StartAsync();
        var block = server.OidcBlock(Jane(server.Provider));
        var (testId, _) = await server.RunTestAsync(block);

        using var saved = await server.SaveAsync(TurnOn(block, testId));

        saved.IsSuccessStatusCode.Should().BeTrue();
        var copy = await server.StoredSecurityAsync();
        copy.AuthenticationMethod.Should().Be("sso");
        copy.SsoAllowPassword.Should().BeFalse();
        copy.Sso.Should().BeNull();
        var text = await server.StoredSecurityTextAsync();
        text.Should().NotContain(FakeProvider.ClientSecret).And.NotContain("fake-secret").And.NotContain(FakeProvider.ClientId);
    }

    [Fact]
    public async Task A_test_sign_in_makes_no_session()
    {
        await using var server = await SsoTestServer.StartAsync();
        var browser = server.Browser();

        var (_, page) = await server.RunTestAsync(server.OidcBlock(), browser);

        page.Should().Contain("The test sign-in passed.").And.Contain("You can close this tab.");
        page.Should().Contain("<script>window.close();</script>", "the tab closes by itself where the browser lets it");
        (await server.SessionsAsync()).Should().BeEmpty();
        browser.Cookie("SportarrAuth").Should().BeNull();
        browser.Cookie("SportarrSso").Should().BeNull();
    }

    public static TheoryData<string, Action<JsonObject>> ValuesChangedAfterTheTest() => new()
    {
        { "the client id", block => block["clientId"] = "another-client" },
        { "the client secret", block => block["clientSecret"] = "another-secret" },
        { "the issuer", block => block["issuer"] = "https://id.test/application/o/other/" },
        { "the app address", block => block["appUrl"] = "https://other-sportarr.test" },
        { "the provider type", block => { block["providerType"] = "oauth2"; block["authorizeUrl"] = "https://id.test/oauth/authorize"; block["tokenUrl"] = "https://id.test/oauth/token"; block["userInfoUrl"] = "https://id.test/oauth/user"; } },
    };

    [Theory]
    [MemberData(nameof(ValuesChangedAfterTheTest))]
    public async Task A_test_with_other_values_does_not_prove_the_values_of_the_save(string what, Action<JsonObject> change)
    {
        await using var server = await SsoTestServer.StartAsync();
        var block = server.OidcBlock(Jane(server.Provider));
        var (testId, _) = await server.RunTestAsync(block);
        change(block);

        using var saved = await server.SaveAsync(TurnOn(block, testId));

        (await ErrorOfAsync(saved)).Should().BeOneOf([OtherValues, OnlyByTest], what);
        (await server.ConfigAsync()).AuthenticationMethod.Should().Be("None");
    }

    [Fact]
    public async Task A_test_with_another_certificate_mode_does_not_prove_the_mode_of_the_save()
    {
        await using var server = await SsoTestServer.StartAsync();
        var block = server.OidcBlock(Jane(server.Provider));
        var (testId, _) = await server.RunTestAsync(block, certificateValidation: "enabled");

        using var saved = await server.SaveAsync(security =>
        {
            TurnOn(block, testId)(security);
            security["certificateValidation"] = "disabled";
        });

        (await ErrorOfAsync(saved)).Should().Be(OtherValues);
    }

    [Fact]
    public async Task A_failed_test_proves_nothing()
    {
        await using var server = await SsoTestServer.StartAsync();
        var block = server.OidcBlock(Jane(server.Provider));
        server.Provider.EditClaims = claims => claims["aud"] = "another-client";
        var (testId, page) = await server.RunTestAsync(block);
        page.Should().Contain("The test sign-in failed.").And.Contain("it was issued to another client");

        using var saved = await server.SaveAsync(TurnOn(block, testId));

        (await ErrorOfAsync(saved)).Should().Be(NeedsTest);
    }

    [Fact]
    public async Task A_test_from_more_than_ten_minutes_ago_proves_nothing()
    {
        var time = new ManualTime();
        await using var server = await SsoTestServer.StartAsync(time: time);
        var block = server.OidcBlock(Jane(server.Provider));
        var (testId, _) = await server.RunTestAsync(block);

        time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(5));
        using var saved = await server.SaveAsync(TurnOn(block, testId));

        (await ErrorOfAsync(saved)).Should().Be(NeedsTest);
    }

    [Fact]
    public async Task A_made_up_test_id_proves_nothing()
    {
        await using var server = await SsoTestServer.StartAsync();

        using var saved = await server.SaveAsync(TurnOn(server.OidcBlock(Jane(server.Provider)), "made-up-test-id"));

        (await ErrorOfAsync(saved)).Should().Be(NeedsTest);
    }

    [Fact]
    public async Task The_account_of_the_test_must_be_on_the_list()
    {
        await using var server = await SsoTestServer.StartAsync();
        var block = server.OidcBlock();
        var (testId, _) = await server.RunTestAsync(block);

        using var saved = await server.SaveAsync(TurnOn(block, testId));

        (await ErrorOfAsync(saved)).Should().Be(TestedAccountMissing);
    }

    [Theory]
    [InlineData("oauth")]
    [InlineData("OAuth 2")]
    [InlineData("saml")]
    public async Task A_provider_type_that_no_sign_in_accepts_is_not_saved(string type)
    {
        // OAuth2 is on, and the password is off. The code reads every type that is
        // not "oidc" with the OAuth2 values, so such a save must not look like no change.
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.OAuth2(provider), provider: provider);

        using var saved = await server.SaveAsync(security => security["sso"]!["providerType"] = type);

        (await ErrorOfAsync(saved)).Should().Be("Provider type must be OpenID Connect or OAuth2.");
        (await server.ConfigAsync()).SsoProviderType.Should().Be("oauth2");
        using var start = await server.Browser().GetAsync("/api/auth/sso/start");
        start.Headers.Location!.ToString().Should().StartWith("https://id.test/oauth/authorize?", "the sign-in still works");
    }

    [Fact]
    public async Task A_passed_oauth2_test_does_not_prove_another_provider_type()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(provider: provider);
        var settings = provider.OAuth2Settings();
        var block = new JsonObject
        {
            ["providerType"] = "oauth2",
            ["providerName"] = "Octo",
            ["authorizeUrl"] = settings.AuthorizeUrl,
            ["tokenUrl"] = settings.TokenUrl,
            ["userInfoUrl"] = settings.UserInfoUrl,
            ["idField"] = "id",
            ["scopes"] = settings.Scopes,
            ["clientId"] = FakeProvider.ClientId,
            ["clientSecret"] = FakeProvider.ClientSecret,
            ["appUrl"] = SsoTestServer.Origin,
            ["allowPassword"] = false,
            ["accounts"] = new JsonArray(new JsonObject { ["providerKey"] = settings.ProviderKey, ["subject"] = "583231", ["label"] = "typed in" }),
        };
        var (testId, page) = await server.RunTestAsync(block);
        page.Should().Contain("The test sign-in passed.");
        var other = block.DeepClone().AsObject();
        other["providerType"] = "oauth";

        using var refused = await server.SaveAsync(TurnOn(other, testId));
        using var saved = await server.SaveAsync(TurnOn(block, testId));

        (await ErrorOfAsync(refused)).Should().Be("Provider type must be OpenID Connect or OAuth2.");
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).SsoProviderType.Should().Be("oauth2");
        // A sign-in runs with the type that the save stored.
        using var start = await server.Browser().GetAsync("/api/auth/sso/start");
        start.Headers.Location!.ToString().Should().StartWith(settings.AuthorizeUrl);
    }

    [Fact]
    public async Task A_value_that_the_settings_file_cannot_hold_is_not_saved()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);

        // The OAuth2 values are not in use for this provider type, and the test sign-in does not look at them.
        using var tooLong = await server.SaveAsync(security => security["sso"]!["tokenUrl"] = "https://id.test/" + new string('a', 2000));
        using var odd = await server.SaveAsync(security => security["sso"]!["scopes"] = "read" + '\uFFFE');
        using var name = await server.SaveAsync(security => security["sso"]!["providerName"] = "Home" + '\uFFFE' + "ID");
        using var fine = await server.SaveAsync(security => security["sso"]!["tokenUrl"] = "https://id.test/later");

        (await ErrorOfAsync(tooLong)).Should().Be("Token address is too long.");
        (await ErrorOfAsync(odd)).Should().Be("Scopes must be plain text.");
        (await ErrorOfAsync(name)).Should().Be("Provider name must be plain text.");
        fine.StatusCode.Should().Be(HttpStatusCode.OK, await fine.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).SsoTokenUrl.Should().Be("https://id.test/later");
    }

    [Fact]
    public async Task A_stored_value_that_breaks_a_rule_does_not_block_the_save_of_another_setting()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            // A file that was changed by hand.
            config.SsoProviderName = "";
            config.SsoTokenUrl = new string('a', 3000);
        }, provider: provider);

        using var saved = await server.SaveAsync(_ => { }, host => host["instanceName"] = "Living room");

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).InstanceName.Should().Be("Living room");
    }

    // ---- The list of accounts ----

    [Fact]
    public async Task An_account_that_no_test_signed_in_cannot_get_on_the_list()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var block = server.OidcBlock(Jane(provider), (provider.Issuer, "subject-mallory"));
        var (testId, _) = await server.RunTestAsync(block);

        using var withTest = await server.SaveAsync(TurnOn(block, testId));
        using var withoutTest = await server.SaveAsync(TurnOn(block, null));

        (await ErrorOfAsync(withTest)).Should().Be(OnlyByTest);
        (await ErrorOfAsync(withoutTest)).Should().Be(NeedsTest);
        (await server.ConfigAsync()).SsoAccounts.Should().ContainSingle(a => a.Subject == "subject-jane");
    }

    [Fact]
    public async Task An_account_that_the_request_names_two_times_is_on_the_list_one_time()
    {
        await using var server = await SsoTestServer.StartAsync();
        var block = server.OidcBlock(Jane(server.Provider), Jane(server.Provider));
        var (testId, _) = await server.RunTestAsync(block);

        using var saved = await server.SaveAsync(TurnOn(block, testId));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).SsoAccounts.Should().ContainSingle();
    }

    [Fact]
    public async Task A_second_account_is_added_by_a_test_sign_in_of_that_account()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var signedIn = server.Browser();
        using (var done = await signedIn.GetAsync(provider.Authorize((await signedIn.GetAsync("/api/auth/sso/start")).Headers.Location!.ToString()).ToString()))
        {
            done.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        provider.Account = new() { ["sub"] = "subject-bob", ["name"] = "Bob Example" };
        var block = server.OidcBlock(Jane(provider), (provider.Issuer, "subject-bob"));
        var (testId, _) = await server.RunTestAsync(block, freshSignIn: true);
        provider.LastAuthorize!.Parameters["prompt"].Should().Be("login", "the provider must ask who signs in");

        using var saved = await server.SaveAsync(TurnOn(block, testId));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).SsoAccounts.Select(a => (a.Subject, a.Label)).Should().BeEquivalentTo([("subject-jane", "Jane Example"), ("subject-bob", "Bob Example")]);
        (await server.SessionsAsync()).Should().HaveCount(1, "nobody left the list, so nobody is signed out");
    }

    [Fact]
    public async Task Taking_an_account_off_the_list_needs_a_test_and_ends_every_session()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider, "",
            new SsoAccount { ProviderKey = provider.Issuer, Subject = "subject-jane", Label = "Jane Example" },
            new SsoAccount { ProviderKey = provider.Issuer, Subject = "subject-bob", Label = "Bob Example" }), provider: provider);
        provider.Account = new() { ["sub"] = "subject-bob", ["name"] = "Bob Example" };
        var bob = server.Browser("192.168.1.77");
        using (var done = await bob.GetAsync(provider.Authorize((await bob.GetAsync("/api/auth/sso/start")).Headers.Location!.ToString()).ToString()))
        {
            done.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        provider.Account = new() { ["sub"] = "subject-jane", ["name"] = "Jane Example" };
        var onlyJane = server.OidcBlock(Jane(provider));
        using var withoutTest = await server.SaveAsync(TurnOn(onlyJane, null));
        (await ErrorOfAsync(withoutTest)).Should().Be(NeedsTest);
        (await server.SessionsAsync()).Should().HaveCount(1);

        var (testId, _) = await server.RunTestAsync(onlyJane);
        using var saved = await server.SaveAsync(TurnOn(onlyJane, testId));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).SsoAccounts.Should().ContainSingle(a => a.Subject == "subject-jane");
        (await server.SessionsAsync()).Should().BeEmpty();
        using var probe = await bob.GetAsync("/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static async Task<(SsoTestServer Server, FakeProvider Provider, TestBrowser Bob)> WithJaneAndBobSignedInAsync()
    {
        var provider = new FakeProvider();
        var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider, "",
            new SsoAccount { ProviderKey = provider.Issuer, Subject = "subject-jane", Label = "Jane Example" },
            new SsoAccount { ProviderKey = provider.Issuer, Subject = "subject-bob", Label = "Bob Example" }), provider: provider);
        provider.Account = new() { ["sub"] = "subject-bob", ["name"] = "Bob Example" };
        var bob = server.Browser("192.168.1.77");
        using (var done = await bob.GetAsync(provider.Authorize((await bob.GetAsync("/api/auth/sso/start")).Headers.Location!.ToString()).ToString()))
        {
            done.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        provider.Account = new() { ["sub"] = "subject-jane", ["name"] = "Jane Example" };
        return (server, provider, bob);
    }

    [Fact]
    public async Task A_save_that_fails_after_the_file_write_has_ended_the_sessions_already()
    {
        var (server, provider, bob) = await WithJaneAndBobSignedInAsync();
        await using var cleanup = server;
        var onlyJane = server.OidcBlock(Jane(provider));
        var (testId, _) = await server.RunTestAsync(onlyJane);
        // A later step of the save fails one time, after config.xml has the new list.
        var failed = false;
        server.OnSavingChanges = context =>
        {
            if (!failed && context.ChangeTracker.Entries<MediaManagementSettings>().Any(entry => entry.State is EntityState.Added or EntityState.Modified))
            {
                failed = true;
                throw new InvalidOperationException("The database is locked.");
            }
        };

        using var first = await server.SaveAsync(TurnOn(onlyJane, testId));
        // The person sees the error and saves again. This save finds the list already changed.
        using var second = await server.SaveAsync(TurnOn(onlyJane, testId));

        first.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        second.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync());
        failed.Should().BeTrue();
        (await server.ConfigAsync()).SsoAccounts.Should().ContainSingle(a => a.Subject == "subject-jane");
        (await server.SessionsAsync()).Should().BeEmpty("the session of the removed account must not live on");
        using var probe = await bob.GetAsync("/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_save_that_fails_after_the_file_write_leaves_the_gate_with_the_new_settings()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);
        var block = server.OidcBlock(Jane(provider));
        var (testId, _) = await server.RunTestAsync(block);
        server.OnSavingChanges = context =>
        {
            if (context.ChangeTracker.Entries<MediaManagementSettings>().Any(entry => entry.State is EntityState.Added or EntityState.Modified))
            {
                throw new InvalidOperationException("The database is locked.");
            }
        };

        // The save turns the password off, and fails after config.xml is written.
        using var saved = await server.SaveAsync(TurnOn(block, testId));
        using var login = await server.Browser().SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });

        saved.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await server.ConfigAsync()).SsoAllowPassword.Should().BeFalse();
        (await server.StoredSecurityAsync()).SsoAllowPassword.Should().BeFalse("the gate reads this copy, and it must not stay behind the file");
        login.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_save_that_fails_at_the_copy_for_the_gate_and_is_sent_again_ends_every_session_of_the_password()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);
        var browser = server.Browser();
        using (var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false }))
        {
            login.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var block = server.OidcBlock(Jane(provider));
        var (testId, _) = await server.RunTestAsync(block);
        // The write of the copy fails one time, after config.xml says that the password is off.
        var failed = false;
        server.OnSavingChanges = context =>
        {
            if (!failed && context.ChangeTracker.Entries<AppSettings>().Any(entry => entry.State is EntityState.Added or EntityState.Modified))
            {
                failed = true;
                throw new InvalidOperationException("The database is locked.");
            }
        };

        using var first = await server.SaveAsync(TurnOn(block, testId));
        first.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        failed.Should().BeTrue();
        (await server.ConfigAsync()).SsoAllowPassword.Should().BeFalse();
        // The gate still works with the copy from before, so the password signs in one more time.
        var late = server.Browser("192.168.1.60");
        using (var between = await late.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false }))
        {
            between.StatusCode.Should().Be(HttpStatusCode.OK, "the copy for the gate is still the one from before the failed save");
        }

        // The person sees the error and saves again. This save finds the password already off in config.xml.
        using var second = await server.SaveAsync(TurnOn(block, testId));

        second.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync());
        (await server.StoredSecurityAsync()).SsoAllowPassword.Should().BeFalse();
        (await server.SessionsAsync()).Should().BeEmpty("no session of the password must live on");
        using var probe = await browser.GetAsync("/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var lateProbe = await late.GetAsync("/api/probe");
        lateProbe.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var again = await late.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });
        again.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// An install where a save turned the password off in config.xml and
    /// failed before it wrote the copy for the gate. The gate still takes
    /// the password, and one session of the password exists.
    /// </summary>
    private static async Task<(SsoTestServer Server, TestBrowser Browser)> WithACopyBehindTheFileAsync()
    {
        var provider = new FakeProvider();
        var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = false;
        }, provider: provider);
        server.ChangeStoredSecurity(copy => copy.SsoAllowPassword = true);
        var browser = server.Browser();
        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });
        login.StatusCode.Should().Be(HttpStatusCode.OK, "the gate works with its copy");
        return (server, browser);
    }

    [Fact]
    public async Task A_save_brings_a_copy_that_is_behind_up_to_date_and_that_write_alone_ends_the_sessions()
    {
        var (server, browser) = await WithACopyBehindTheFileAsync();
        await using var cleanup = server;
        // The removal of the session rows is a write of its own, after the
        // copy says that the password is off. It fails here. The next save
        // finds the copy up to date and has no reason to end a session, so
        // the write of the copy itself must have ended them.
        server.OnSavingChanges = context =>
        {
            var writesTheCopy = context.ChangeTracker.Entries<AppSettings>().Any(entry => entry.State is EntityState.Added or EntityState.Modified);
            if (!writesTheCopy &&
                context.ChangeTracker.Entries<AuthSession>().Any(entry => entry.State == EntityState.Deleted) &&
                !server.StoredSecurityAsync().GetAwaiter().GetResult().SsoAllowPassword)
            {
                throw new InvalidOperationException("The database is locked.");
            }
        };

        // A save of another settings page. It changes no value of single sign-on.
        using var saved = await server.SaveAsync(_ => { });

        saved.StatusCode.Should().Be(HttpStatusCode.OK, "a row that could not be removed does not fail the save");
        (await server.StoredSecurityAsync()).SsoAllowPassword.Should().BeFalse();
        (await server.SessionsAsync()).Should().ContainSingle("the removal of the rows failed in this test");
        using var probe = await browser.GetAsync("/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the session came from a password that the settings turned off");

        // The save that is sent again has nothing to do, and the session stays ended.
        server.OnSavingChanges = null;
        using var again = await server.SaveAsync(_ => { });
        again.StatusCode.Should().Be(HttpStatusCode.OK);
        using var later = await browser.GetAsync("/api/probe");
        later.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_login_that_lands_during_the_save_gets_no_session_that_outlives_a_failed_removal_of_the_rows()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);
        var block = server.OidcBlock(Jane(provider));
        var (testId, _) = await server.RunTestAsync(block);
        // A password login ends while the save writes the copy for the
        // gate. Its session lands after the save removed the sessions for
        // the first time, and its last look still read the copy from
        // before. Then the removal of the rows after the write fails.
        string? late = null;
        server.OnSavingChanges = context =>
        {
            var writesTheCopy = context.ChangeTracker.Entries<AppSettings>().Any(entry => entry.State is EntityState.Added or EntityState.Modified);
            if (late == null && writesTheCopy)
            {
                late = server.AddSession("owner");
            }
            else if (late != null && !writesTheCopy && context.ChangeTracker.Entries<AuthSession>().Any(entry => entry.State == EntityState.Deleted))
            {
                throw new InvalidOperationException("The database is locked.");
            }
        };

        using var saved = await server.SaveAsync(TurnOn(block, testId));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        late.Should().NotBeNull();
        (await server.SessionsAsync()).Should().Contain(session => session.SessionId == late, "the removal of the rows failed in this test");
        (await server.IsSessionValidAsync(late!)).Should().BeFalse("the write of the copy ended every session that was made before it");

        // Neither the save that is sent again nor a later one brings it back.
        server.OnSavingChanges = null;
        using var again = await server.SaveAsync(TurnOn(block, testId));
        again.StatusCode.Should().Be(HttpStatusCode.OK);
        (await server.IsSessionValidAsync(late!)).Should().BeFalse();
    }

    [Fact]
    public async Task A_session_that_lands_while_a_copy_that_is_behind_is_replaced_ends_too()
    {
        var (server, _) = await WithACopyBehindTheFileAsync();
        await using var cleanup = server;
        // A password login ends at this moment. Its session lands after
        // the save read the sessions that it ends with the copy, and its
        // last look still read the copy from before.
        var added = false;
        server.OnSavingChanges = context =>
        {
            if (!added && context.ChangeTracker.Entries<AppSettings>().Any(entry => entry.State is EntityState.Added or EntityState.Modified))
            {
                added = true;
                server.AddSession("owner");
            }
        };

        using var saved = await server.SaveAsync(_ => { });

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        added.Should().BeTrue();
        (await server.SessionsAsync()).Should().BeEmpty("a session of the password must not outlive the write that turns the password off for the gate");
    }

    [Fact]
    public async Task A_save_with_no_security_block_also_brings_a_copy_that_is_behind_up_to_date()
    {
        var (server, browser) = await WithACopyBehindTheFileAsync();
        await using var cleanup = server;

        using var saved = await server.SaveSettingsAsync(settings => settings["securitySettings"] = "null");

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.StoredSecurityAsync()).SsoAllowPassword.Should().BeFalse();
        (await server.SessionsAsync()).Should().BeEmpty();
        using var again = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });
        again.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_session_of_an_account_that_leaves_the_list_is_gone_before_the_file_is_written()
    {
        var (server, provider, bob) = await WithJaneAndBobSignedInAsync();
        await using var cleanup = server;
        var onlyJane = server.OidcBlock(Jane(provider));
        var (testId, _) = await server.RunTestAsync(onlyJane);
        // The write of the copy for the gate fails, after config.xml has
        // the new list. The gate then still works with the copy from
        // before, and nobody sends the save again in this test.
        server.OnSavingChanges = context =>
        {
            if (context.ChangeTracker.Entries<AppSettings>().Any(entry => entry.State is EntityState.Added or EntityState.Modified))
            {
                throw new InvalidOperationException("The database is locked.");
            }
        };

        using var failed = await server.SaveAsync(TurnOn(onlyJane, testId));

        failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await server.ConfigAsync()).SsoAccounts.Should().ContainSingle(a => a.Subject == "subject-jane");
        using var probe = await bob.GetAsync("/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the removed account must not stay signed in until the next save");
    }

    [Fact]
    public async Task The_sessions_of_a_password_that_goes_off_are_gone_before_the_file_is_written()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);
        var browser = server.Browser();
        using (var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false }))
        {
            login.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var block = server.OidcBlock(Jane(provider));
        var (testId, _) = await server.RunTestAsync(block);
        // The write of the copy for the gate fails, after config.xml says
        // that the password is off. Nobody sends the save again in this test.
        server.OnSavingChanges = context =>
        {
            if (context.ChangeTracker.Entries<AppSettings>().Any(entry => entry.State is EntityState.Added or EntityState.Modified))
            {
                throw new InvalidOperationException("The database is locked.");
            }
        };

        using var failed = await server.SaveAsync(TurnOn(block, testId));

        failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await server.ConfigAsync()).SsoAllowPassword.Should().BeFalse();
        using var probe = await browser.GetAsync("/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "a session of the password must not stay signed in until the next save");
    }

    [Fact]
    public async Task The_sessions_of_the_provider_from_before_are_gone_before_the_file_is_written()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var before = server.Browser();
        using (var done = await before.GetAsync(provider.Authorize((await before.GetAsync("/api/auth/sso/start")).Headers.Location!.ToString()).ToString()))
        {
            done.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        provider.Issuer = "https://id.test/application/o/second/";
        var onlyNew = server.OidcBlock((provider.Issuer, "subject-jane"));
        var (testId, _) = await server.RunTestAsync(onlyNew);
        server.OnSavingChanges = context =>
        {
            if (context.ChangeTracker.Entries<AppSettings>().Any(entry => entry.State is EntityState.Added or EntityState.Modified))
            {
                throw new InvalidOperationException("The database is locked.");
            }
        };

        using var failed = await server.SaveAsync(TurnOn(onlyNew, testId));

        failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await server.ConfigAsync()).SsoIssuer.Should().Be(provider.Issuer);
        using var probe = await before.GetAsync("/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "an account of the provider from before must not stay signed in until the next save");
    }

    [Fact]
    public async Task A_save_that_failed_at_the_copy_and_is_sent_again_ends_the_sessions_that_were_made_in_between()
    {
        var (server, provider, _) = await WithJaneAndBobSignedInAsync();
        await using var cleanup = server;
        var onlyJane = server.OidcBlock(Jane(provider));
        var (testId, _) = await server.RunTestAsync(onlyJane);
        var failed = false;
        string? late = null;
        server.OnSavingChanges = context =>
        {
            if (!failed && context.ChangeTracker.Entries<AppSettings>().Any(entry => entry.State is EntityState.Added or EntityState.Modified))
            {
                failed = true;
                // A sign-in of the account that leaves the list ended just
                // before config.xml changed. Its session lands now.
                late = server.AddSession("Bob Example");
                throw new InvalidOperationException("The database is locked.");
            }
        };

        using var first = await server.SaveAsync(TurnOn(onlyJane, testId));
        first.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await server.IsSessionValidAsync(late!)).Should().BeTrue("the gate still works with the copy from before the failed save");

        // This save finds the list already changed in config.xml. The copy that it replaces still shows the change.
        using var second = await server.SaveAsync(TurnOn(onlyJane, testId));

        second.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync());
        (await server.IsSessionValidAsync(late!)).Should().BeFalse("a session of the removed account must not outlive the save that removed it");
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_session_that_lands_while_the_settings_are_written_ends_too()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);
        var block = server.OidcBlock(Jane(provider));
        var (testId, _) = await server.RunTestAsync(block);
        // A password login ends at this moment. Its session lands after
        // the save ended the sessions, and its last look still read the
        // settings from before.
        var added = false;
        server.OnSavingChanges = context =>
        {
            if (!added && context.ChangeTracker.Entries<AppSettings>().Any(entry => entry.State is EntityState.Added or EntityState.Modified))
            {
                added = true;
                server.AddSession("owner");
            }
        };

        using var saved = await server.SaveAsync(TurnOn(block, testId));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        added.Should().BeTrue();
        (await server.SessionsAsync()).Should().BeEmpty("a session of the password must not outlive the save that turns the password off");
    }

    [Fact]
    public async Task A_session_that_lands_while_an_account_leaves_the_list_ends_too()
    {
        var (server, provider, _) = await WithJaneAndBobSignedInAsync();
        await using var cleanup = server;
        var onlyJane = server.OidcBlock(Jane(provider));
        var (testId, _) = await server.RunTestAsync(onlyJane);
        // A sign-in of the account that leaves the list ends at this
        // moment. Its last look at the list came before config.xml changed,
        // and its session lands after the save ended the sessions.
        var added = false;
        server.OnSavingChanges = _ =>
        {
            if (!added && server.ConfigAsync().GetAwaiter().GetResult().SsoAccounts.Count == 1)
            {
                added = true;
                server.AddSession("Bob Example");
            }
        };

        using var saved = await server.SaveAsync(TurnOn(onlyJane, testId));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        added.Should().BeTrue();
        (await server.SessionsAsync()).Should().BeEmpty("a session of the removed account must not outlive the save that removed it");
    }

    [Fact]
    public async Task The_end_of_sessions_goes_on_when_another_request_removed_one_of_them()
    {
        var (server, provider, bob) = await WithJaneAndBobSignedInAsync();
        await using var cleanup = server;
        var jane = server.Browser("192.168.1.78");
        using (var done = await jane.GetAsync(provider.Authorize((await jane.GetAsync("/api/auth/sso/start")).Headers.Location!.ToString()).ToString()))
        {
            done.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var onlyJane = server.OidcBlock(Jane(provider));
        var (testId, _) = await server.RunTestAsync(onlyJane, freshSignIn: true);
        (await server.SessionsAsync()).Should().HaveCount(2);
        // A sign-out removes one session at the moment when the save removes them all.
        var removed = false;
        server.OnSavingChanges = context =>
        {
            if (!removed && context.ChangeTracker.Entries<AuthSession>().Any(entry => entry.State == EntityState.Deleted))
            {
                removed = true;
                server.RemoveOneSession();
            }
        };

        using var saved = await server.SaveAsync(TurnOn(onlyJane, testId));

        removed.Should().BeTrue();
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Two_saves_do_not_run_at_the_same_moment()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        using var firstIsInside = new ManualResetEventSlim();
        using var letFirstGoOn = new ManualResetEventSlim();
        using var secondPassedTheGate = new ManualResetEventSlim();
        var saves = 0;
        var arrivals = 0;
        server.OnLogLine = line =>
        {
            if (!line.Contains("[CONFIG] Settings update requested", StringComparison.Ordinal)) return;
            // The first save waits inside. A second one must not get in beside it.
            if (Interlocked.Increment(ref saves) == 1)
            {
                firstIsInside.Set();
                letFirstGoOn.Wait(TimeSpan.FromSeconds(20));
            }
        };
        server.AfterGate = context =>
        {
            if (context.Request.Method == "PUT" && context.Request.Path.Value!.EndsWith("/api/settings", StringComparison.Ordinal) &&
                Interlocked.Increment(ref arrivals) == 2)
            {
                secondPassedTheGate.Set();
            }
        };

        var first = Task.Run(() => server.SaveAsync(_ => { }, host => host["instanceName"] = "First"));
        firstIsInside.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
        var second = Task.Run(() => server.SaveAsync(_ => { }, host => host["instanceName"] = "Second"));
        // The second request is past the gate here, so only the wait for the first save holds it back.
        secondPassedTheGate.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
        await Task.Delay(500);
        var insideWhileTheFirstWaited = Volatile.Read(ref saves);
        letFirstGoOn.Set();
        using var firstAnswer = await first;
        using var secondAnswer = await second;

        insideWhileTheFirstWaited.Should().Be(1, "the second save waits until the first one has written");
        firstAnswer.StatusCode.Should().Be(HttpStatusCode.OK);
        secondAnswer.StatusCode.Should().Be(HttpStatusCode.OK);
        (await server.ConfigAsync()).InstanceName.Should().Be("Second");
    }

    [Fact]
    public async Task A_save_that_waited_for_another_save_works_with_the_copy_that_the_other_save_wrote()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);
        var block = server.OidcBlock(Jane(provider));
        var (testId, _) = await server.RunTestAsync(block);
        var generationBefore = (await server.StoredSecurityAsync()).SessionGeneration;
        using var firstIsInside = new ManualResetEventSlim();
        using var secondPassedTheGate = new ManualResetEventSlim();
        var saves = 0;
        var arrivals = 0;
        var secondCameWhileTheFirstWaited = false;
        server.OnLogLine = line =>
        {
            if (!line.Contains("[CONFIG] Settings update requested", StringComparison.Ordinal)) return;
            // The first save waits inside until the second one has passed
            // the gate. The gate read the settings row for the second save
            // by then, with the values from before the first save.
            if (Interlocked.Increment(ref saves) == 1)
            {
                firstIsInside.Set();
                Volatile.Write(ref secondCameWhileTheFirstWaited, secondPassedTheGate.Wait(TimeSpan.FromSeconds(20)));
            }
        };
        server.AfterGate = context =>
        {
            if (context.Request.Method == "PUT" && context.Request.Path.Value!.EndsWith("/api/settings", StringComparison.Ordinal) &&
                Interlocked.Increment(ref arrivals) == 2)
            {
                secondPassedTheGate.Set();
            }
        };

        // The first save turns the password off, so the gate moves to the next generation.
        var first = Task.Run(() => server.SaveAsync(TurnOn(block, testId)));
        firstIsInside.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
        // The second save takes no way in away. It names the username and the password, so it may keep
        // the password allowed, and its copy has the password allowed as the row from before had it.
        var second = Task.Run(() => server.SaveAsync(security =>
        {
            security["trustedProxies"] = "10.9.8.7";
            security["sso"]!["allowPassword"] = true;
            security["username"] = "owner";
            security["password"] = "correct horse";
        }));
        using var firstAnswer = await first;
        using var secondAnswer = await second;

        firstAnswer.StatusCode.Should().Be(HttpStatusCode.OK, await firstAnswer.Content.ReadAsStringAsync());
        secondAnswer.StatusCode.Should().Be(HttpStatusCode.OK, await secondAnswer.Content.ReadAsStringAsync());
        arrivals.Should().Be(2);
        Volatile.Read(ref secondCameWhileTheFirstWaited).Should().BeTrue("without that order the test says nothing about the row from before");
        var stored = await server.StoredSecurityAsync();
        stored.TrustedProxies.Should().Be("10.9.8.7");
        stored.SsoAllowPassword.Should().BeTrue();
        // A second save that worked with the row from before would find no change, because that row
        // still had the password allowed, and it would write the old generation again. Every session
        // that the first save ended would then be good again.
        stored.SessionGeneration.Should().Be(generationBefore + 1);
    }

    [Fact]
    public async Task The_person_cannot_take_the_account_of_the_test_off_the_list()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider, "",
            new SsoAccount { ProviderKey = provider.Issuer, Subject = "subject-jane", Label = "Jane Example" },
            new SsoAccount { ProviderKey = provider.Issuer, Subject = "subject-bob", Label = "Bob Example" }), provider: provider);
        var onlyBob = server.OidcBlock((provider.Issuer, "subject-bob"));
        var (testId, _) = await server.RunTestAsync(onlyBob);

        using var saved = await server.SaveAsync(TurnOn(onlyBob, testId));

        (await ErrorOfAsync(saved)).Should().Be(TestedAccountMissing);
        (await server.ConfigAsync()).SsoAccounts.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_change_of_the_provider_drops_the_accounts_of_the_old_one_and_ends_every_session()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var before = server.Browser();
        using (var done = await before.GetAsync(provider.Authorize((await before.GetAsync("/api/auth/sso/start")).Headers.Location!.ToString()).ToString()))
        {
            done.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var oldIssuer = provider.Issuer;
        provider.Issuer = "https://id.test/application/o/second/";
        var both = server.OidcBlock((oldIssuer, "subject-jane"), (provider.Issuer, "subject-jane"));
        var (testId, _) = await server.RunTestAsync(both);
        using var withOldAccount = await server.SaveAsync(TurnOn(both, testId));
        (await ErrorOfAsync(withOldAccount)).Should().Be(OnlyByTest, "the account of the old provider is a stranger at the new one");

        var onlyNew = server.OidcBlock((provider.Issuer, "subject-jane"));
        var (secondTest, _) = await server.RunTestAsync(onlyNew);
        using var saved = await server.SaveAsync(TurnOn(onlyNew, secondTest));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).SsoAccounts.Should().BeEquivalentTo([new SsoAccount { ProviderKey = provider.Issuer, Subject = "subject-jane", Label = "Jane Example" }]);
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    // ---- Saves that change nothing of single sign-on ----

    [Fact]
    public async Task Another_settings_page_saves_with_no_test_and_changes_nothing()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        using (var done = await browser.GetAsync(provider.Authorize((await browser.GetAsync("/api/auth/sso/start")).Headers.Location!.ToString()).ToString()))
        {
            done.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // The page reads the settings and sends the security block back as it came.
        using var saved = await server.SaveAsync(_ => { });

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var config = await server.ConfigAsync();
        config.AuthenticationMethod.Should().Be("sso");
        config.SsoClientSecret.Should().Be(FakeProvider.ClientSecret, "the mask came back, so the secret stays");
        config.SsoAccounts.Should().ContainSingle(a => a.Subject == "subject-jane" && a.Label == "Jane Example");
        (await server.SessionsAsync()).Should().HaveCount(1);
    }

    [Fact]
    public async Task An_old_page_that_sends_no_single_sign_on_block_keeps_the_stored_values()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);

        using var saved = await server.SaveAsync(security =>
        {
            security.Remove("sso");
            security.Remove("ssoAllowPassword");
        });

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var config = await server.ConfigAsync();
        config.SsoIssuer.Should().Be(provider.Issuer);
        config.SsoClientSecret.Should().Be(FakeProvider.ClientSecret);
        config.SsoAccounts.Should().HaveCount(1);
    }

    [Fact]
    public async Task The_name_on_the_button_changes_with_no_test()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);

        using var saved = await server.SaveAsync(security => security["sso"]!["providerName"] = "Home ID");
        using var empty = await server.SaveAsync(security => security["sso"]!["providerName"] = " ");

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await ErrorOfAsync(empty)).Should().Be("Provider name is required. It is the text on the sign-in button.");
        (await server.ConfigAsync()).SsoProviderName.Should().Be("Home ID");
    }

    [Fact]
    public async Task An_account_of_another_provider_in_a_hand_made_file_is_not_shown_and_does_not_block_a_save()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider, "",
            new SsoAccount { ProviderKey = provider.Issuer, Subject = "subject-jane", Label = "Jane Example" },
            new SsoAccount { ProviderKey = "https://old.test/", Subject = "subject-old", Label = "Old" }), provider: provider);

        var shown = (await server.SecurityAsync())["sso"]!["accounts"]!.AsArray();
        using var saved = await server.SaveAsync(_ => { });

        shown.Should().ContainSingle();
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
    }

    // ---- The secret ----

    [Fact]
    public async Task The_secret_is_masked_on_a_read_and_in_the_answer_to_a_save()
    {
        await using var server = await SsoTestServer.StartAsync();
        // The block carries the secret in full, as a page does after the person typed it.
        var block = server.OidcBlock(Jane(server.Provider));
        var (testId, _) = await server.RunTestAsync(block);

        using var saved = await server.SaveAsync(TurnOn(block, testId));
        var answer = await saved.Content.ReadAsStringAsync();
        var security = await server.SecurityAsync();

        saved.IsSuccessStatusCode.Should().BeTrue(answer);
        answer.Should().NotContain("fake-secret", "the answer to a save is the request body, and the secret in it is masked");
        security["sso"]!["clientSecret"]!.GetValue<string>().Should().Be("••••••••");
        security.ToJsonString().Should().NotContain("fake-secret");
        (await server.ConfigAsync()).SsoClientSecret.Should().Be(FakeProvider.ClientSecret);
    }

    [Fact]
    public async Task An_empty_install_reads_an_empty_secret_and_no_accounts()
    {
        await using var server = await SsoTestServer.StartAsync();

        var sso = (await server.SecurityAsync())["sso"]!;

        sso["clientSecret"]!.GetValue<string>().Should().BeEmpty();
        sso["accounts"]!.AsArray().Should().BeEmpty();
        sso["providerType"]!.GetValue<string>().Should().Be("oidc");
        sso["idField"]!.GetValue<string>().Should().Be("id");
        sso["passwordSet"]!.GetValue<bool>().Should().BeFalse();
    }

    // ---- The username and password beside it ----

    [Fact]
    public async Task The_box_is_on_at_first_when_a_password_is_stored()
    {
        // The install signs in with a password, and single sign-on is not on yet.
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            config.AuthenticationMethod = "Forms";
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });

        var read = await server.SecurityAsync();

        read["sso"]!["allowPassword"]!.GetValue<bool>().Should().BeTrue();
        // The page must ask for the password. The stored one does not carry over.
        read["sso"]!["passwordSet"]!.GetValue<bool>().Should().BeFalse();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task The_page_learns_whether_the_stored_password_is_the_second_way_in(bool allowPassword, bool expected)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = allowPassword;
        }, provider: provider);

        (await server.SecurityAsync())["sso"]!["passwordSet"]!.GetValue<bool>().Should().Be(expected);
    }

    [Fact]
    public async Task The_box_is_off_at_first_when_no_password_is_stored()
    {
        await using var server = await SsoTestServer.StartAsync();

        var read = await server.SecurityAsync();

        read["sso"]!["allowPassword"]!.GetValue<bool>().Should().BeFalse();
        read["sso"]!["passwordSet"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task While_single_sign_on_is_on_the_box_shows_the_stored_choice()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            // A password is stored, and the person turned it off for single sign-on.
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = false;
        }, provider: provider);

        (await server.SecurityAsync())["sso"]!["allowPassword"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task Turning_single_sign_on_on_asks_for_the_password_when_one_is_stored_and_the_request_does_not_say()
    {
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            config.AuthenticationMethod = "Forms";
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        var block = server.OidcBlock(Jane(server.Provider));
        block.Remove("allowPassword");
        var (testId, _) = await server.RunTestAsync(block);

        // The password would go off without a word, or stay on with a password that nobody named.
        using var refused = await server.SaveAsync(TurnOn(block, testId));
        var methodAfterRefusal = (await server.ConfigAsync()).AuthenticationMethod;
        using var saved = await server.SaveAsync(security =>
        {
            TurnOn(block, testId)(security);
            security["username"] = "owner";
            security["password"] = "correct horse";
        });

        (await ErrorOfAsync(refused)).Should().Be(NoCarryOver);
        methodAfterRefusal.Should().Be("Forms");
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).SsoAllowPassword.Should().BeTrue();
        (await server.StoredSecurityAsync()).SsoAllowPassword.Should().BeTrue();
    }

    [Fact]
    public async Task A_password_from_before_single_sign_on_does_not_become_the_second_way_in()
    {
        // The Basic method takes a password of any length. The login page takes 256 characters.
        var fromBasic = new string('p', 257);
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            config.AuthenticationMethod = "Basic";
            config.AuthenticationRequired = "Enabled";
            SsoSignInTests.WithPassword(config, "owner", fromBasic);
        });
        var basic = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"owner:{fromBasic}"));
        using (var probe = await server.Browser().GetAsync("/api/probe", ("Authorization", $"Basic {basic}")))
        {
            probe.StatusCode.Should().Be(HttpStatusCode.OK, "the install signs in with this password today");
        }

        var block = server.OidcBlock(Jane(server.Provider));
        block["allowPassword"] = true;
        var (testId, _) = await server.RunTestAsync(block);

        // With the stored password as the second way in, a new URL base would be allowed. After the
        // restart, single sign-on would point at the old address, and the login would refuse this password.
        using var blank = await server.SaveAsync(TurnOn(block, testId), host => host["urlBase"] = "/sportarr");
        using var typedAgain = await server.SaveAsync(security =>
        {
            TurnOn(block, testId)(security);
            security["username"] = "owner";
            security["password"] = fromBasic;
        }, host => host["urlBase"] = "/sportarr");

        (await ErrorOfAsync(blank)).Should().Be(NoCarryOver);
        (await ErrorOfAsync(typedAgain)).Should().Be("Password must be at most 256 characters.");
        var config = await server.ConfigAsync();
        config.AuthenticationMethod.Should().Be("Basic");
        config.UrlBase.Should().BeEmpty();
        config.SsoAllowPassword.Should().BeFalse();
    }

    [Fact]
    public async Task The_login_takes_a_password_of_256_characters_and_refuses_one_more()
    {
        var longest = new string('p', 256);
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            config.AuthenticationMethod = "Forms";
            config.AuthenticationRequired = "Enabled";
            SsoSignInTests.WithPassword(config, "owner", longest + "p");
        });

        // The stored password has 257 characters, and the login never looks at it.
        using var tooLong = await server.Browser().SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = longest + "p", rememberMe = false });
        using var wrong = await server.Browser().SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = longest, rememberMe = false });

        tooLong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "256 characters pass the length rule, and this password is not the stored one");
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Turning_single_sign_on_on_with_no_password_stored_leaves_the_password_off_when_the_request_does_not_say()
    {
        await using var server = await SsoTestServer.StartAsync();
        var block = server.OidcBlock(Jane(server.Provider));
        block.Remove("allowPassword");
        var (testId, _) = await server.RunTestAsync(block);

        using var saved = await server.SaveAsync(TurnOn(block, testId));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).SsoAllowPassword.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task The_password_cannot_stay_allowed_with_an_empty_username(string username)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);

        // The save would write the empty username, and the password could not sign in after it.
        using var saved = await server.SaveAsync(security => security["username"] = username);

        (await ErrorOfAsync(saved)).Should().Be(EnterCredentials);
        (await server.ConfigAsync()).Username.Should().Be("owner");
    }

    [Fact]
    public async Task A_new_password_with_no_username_in_the_request_is_not_a_way_in()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            // The install holds a username and no password.
            config.Username = "owner";
        }, provider: provider);

        // The save stores a new password only with a username in the same request.
        using var saved = await server.SaveAsync(security =>
        {
            security["sso"]!["allowPassword"] = true;
            security["username"] = null;
            security["password"] = "correct horse";
        });

        (await ErrorOfAsync(saved)).Should().Be(EnterCredentials);
        (await server.ConfigAsync()).SsoAllowPassword.Should().BeFalse();
        (await server.ConfigAsync()).PasswordHash.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task A_password_that_a_save_allowed_signs_in()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);

        using var saved = await server.SaveAsync(security =>
        {
            security["sso"]!["allowPassword"] = true;
            security["username"] = "owner";
            security["password"] = "correct horse";
        });
        var browser = server.Browser();
        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });
        using var probe = await browser.GetAsync("/api/probe");

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        probe.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Allowing_the_password_needs_a_password_and_no_test()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);

        using var withoutPassword = await server.SaveAsync(security => security["sso"]!["allowPassword"] = true);
        using var tooShort = await server.SaveAsync(security =>
        {
            security["sso"]!["allowPassword"] = true;
            security["username"] = "owner";
            security["password"] = "short";
        });
        // Six characters are the shortest password that a save takes.
        using var saved = await server.SaveAsync(security =>
        {
            security["sso"]!["allowPassword"] = true;
            security["username"] = "owner";
            security["password"] = "horses";
        });

        (await ErrorOfAsync(withoutPassword)).Should().Be(EnterCredentials);
        (await ErrorOfAsync(tooShort)).Should().Be("Password must be at least 6 characters.");
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).SsoAllowPassword.Should().BeTrue();
        (await server.StoredSecurityAsync()).SsoAllowPassword.Should().BeTrue();

        var browser = server.Browser();
        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "horses", rememberMe = false });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task After_another_method_the_password_must_be_named_again()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);

        // Single sign-on goes off. The flag stays in config.xml with the other values, and
        // another method stores a password of any length.
        using var off = await server.SaveAsync(security => security["authenticationMethod"] = "none");
        var flagWhileOff = (await server.ConfigAsync()).SsoAllowPassword;
        var block = server.OidcBlock(Jane(provider));
        block["allowPassword"] = true;
        var (testId, _) = await server.RunTestAsync(block);
        using var boxOnly = await server.SaveAsync(TurnOn(block, testId));
        using var named = await server.SaveAsync(security =>
        {
            TurnOn(block, testId)(security);
            security["username"] = "owner";
            security["password"] = "correct horse";
        });

        off.StatusCode.Should().Be(HttpStatusCode.OK, await off.Content.ReadAsStringAsync());
        flagWhileOff.Should().BeTrue();
        (await ErrorOfAsync(boxOnly)).Should().Be(NoCarryOver);
        named.StatusCode.Should().Be(HttpStatusCode.OK, await named.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_file_that_allows_the_password_with_no_password_stored_is_not_kept_as_it_is()
    {
        // Only a change of config.xml by hand gives this state. The login page shows a form that no password opens.
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            config.Username = "owner";
            config.SsoAllowPassword = true;
        }, provider: provider);

        using var asItIs = await server.SaveAsync(_ => { });
        using var named = await server.SaveAsync(security =>
        {
            security["username"] = "owner";
            security["password"] = "correct horse";
        });

        // No hash is stored, so the sentence about a password from before would be wrong here.
        (await ErrorOfAsync(asItIs)).Should().Be(EnterCredentials);
        named.StatusCode.Should().Be(HttpStatusCode.OK, await named.Content.ReadAsStringAsync());
        (await server.SecurityAsync())["sso"]!["passwordSet"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task A_username_or_password_that_the_login_refuses_for_its_length_is_no_second_way_in()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var longestName = new string('u', 100);
        var longestPassword = new string('p', 256);

        using var longPassword = await server.SaveAsync(security =>
        {
            security["sso"]!["allowPassword"] = true;
            security["username"] = "owner";
            security["password"] = longestPassword + "p";
        });
        using var longName = await server.SaveAsync(security =>
        {
            security["sso"]!["allowPassword"] = true;
            security["username"] = longestName + "u";
            security["password"] = "correct horse";
        });
        // The settings object is the live one, so the two values are read before the next save.
        var allowedAfterRefusals = (await server.ConfigAsync()).SsoAllowPassword;
        var hashAfterRefusals = (await server.ConfigAsync()).PasswordHash;
        using var saved = await server.SaveAsync(security =>
        {
            security["sso"]!["allowPassword"] = true;
            security["username"] = longestName;
            security["password"] = longestPassword;
        });

        // The login takes a password of 256 characters. A longer one would be stored, and nobody could sign in with it.
        (await ErrorOfAsync(longPassword)).Should().Be("Password must be at most 256 characters.");
        (await ErrorOfAsync(longName)).Should().Be("Username must be at most 100 characters.");
        allowedAfterRefusals.Should().BeFalse();
        hashAfterRefusals.Should().BeNullOrEmpty("a refused save stores no password");
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

        // The longest values that a save takes are values that the login takes.
        new Sportarr.Api.Validators.LoginRequestValidator()
            .Validate(new LoginRequest { Username = longestName, Password = longestPassword }).IsValid.Should().BeTrue();
        var browser = server.Browser();
        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = longestName, password = longestPassword, rememberMe = false });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("urlBase", "/sportarr")]
    [InlineData("port", 9999)]
    public async Task A_password_that_the_login_refuses_does_not_let_the_address_change(string field, object value)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var before = await server.ConfigAsync();
        var (urlBase, port) = (before.UrlBase, before.Port);

        // After the restart, single sign-on would point at the old address, and this password would be the only way in.
        using var refused = await server.SaveAsync(security =>
        {
            security["sso"]!["allowPassword"] = true;
            security["username"] = "owner";
            security["password"] = new string('p', 257);
        }, host => host[field] = JsonValue.Create(value));

        (await ErrorOfAsync(refused)).Should().Be("Password must be at most 256 characters.");
        var after = await server.ConfigAsync();
        after.UrlBase.Should().Be(urlBase);
        after.Port.Should().Be(port);
        after.SsoAllowPassword.Should().BeFalse();
    }

    [Fact]
    public async Task A_stored_username_that_is_too_long_cannot_become_the_second_way_in()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, new string('u', 101), "correct horse");
            config.SsoAllowPassword = false;
        }, provider: provider);
        var hashBefore = (await server.ConfigAsync()).PasswordHash;

        // The page sends the stored username back as it read it. That name would be the way in.
        using var refused = await server.SaveAsync(security =>
        {
            security["sso"]!["allowPassword"] = true;
            security["password"] = "correct horse";
        });

        (await ErrorOfAsync(refused)).Should().Be("Username must be at most 100 characters.");
        (await server.ConfigAsync()).SsoAllowPassword.Should().BeFalse();
        (await server.ConfigAsync()).PasswordHash.Should().Be(hashBefore, "a refused save stores no password");
    }

    [Fact]
    public async Task A_stored_username_that_is_too_long_is_measured_also_when_the_request_names_none()
    {
        // Only a change of config.xml by hand gives this state. The password is the second way in, and
        // the session row on PostgreSQL has no room for this name.
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, new string('u', 101), "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);

        // A client that sends "null" for the security block, so the rule has only the stored name to measure.
        using var refused = await server.SaveSettingsAsync(settings => settings["securitySettings"] = "null");
        using var shorter = await server.SaveAsync(security => security["username"] = new string('u', 100));

        (await ErrorOfAsync(refused)).Should().Be("Username must be at most 100 characters.");
        shorter.StatusCode.Should().Be(HttpStatusCode.OK, await shorter.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_request_with_no_username_cannot_keep_the_password_allowed()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);

        // A security block with no username member reads as an empty username, and the save would write it.
        using var refused = await server.SaveAsync(security => security.Remove("username"));

        (await ErrorOfAsync(refused)).Should().Be(EnterCredentials);
        (await server.ConfigAsync()).Username.Should().Be("owner");
    }

    [Fact]
    public async Task A_username_that_the_settings_file_cannot_hold_is_not_saved()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);
        var browser = server.Browser();
        using (var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false }))
        {
            login.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // The file writer refuses such text. Without the rule, the copy for the gate would
        // have the new name, the file the old one, and no later save could write the file.
        using var control = await server.SaveAsync(security => security["username"] = "ow" + '\u0001' + "ner");
        using var odd = await server.SaveAsync(security => security["username"] = "owner" + '\uFFFE');
        using var later = await server.SaveAsync(security => security["sso"]!["providerName"] = "Home ID");

        (await ErrorOfAsync(control)).Should().Be("Username must be plain text.");
        (await ErrorOfAsync(odd)).Should().Be("Username must be plain text.");
        (await server.ConfigAsync()).Username.Should().Be("owner");
        (await server.StoredSecurityAsync()).Username.Should().Be("owner");
        (await server.SessionsAsync()).Should().ContainSingle("a refused save ends no session");
        later.StatusCode.Should().Be(HttpStatusCode.OK, await later.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("short", "Password must be at least 6 characters.")]
    [InlineData(null, "Password must be at most 256 characters.")]
    public async Task A_new_password_is_measured_also_while_the_password_is_off(string? password, string expected)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);

        // The box is off, and the request still names a username and a password.
        using var refused = await server.SaveAsync(security =>
        {
            security["username"] = "owner";
            security["password"] = password ?? new string('p', 257);
        });

        (await ErrorOfAsync(refused)).Should().Be(expected);
        (await server.ConfigAsync()).PasswordHash.Should().BeNullOrEmpty("a refused save stores no password");
    }

    [Fact]
    public async Task A_password_that_was_stored_while_the_password_was_off_does_not_carry_over()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);

        // The first save stores a password while the box is off. The second one turns the box on with no password.
        using var stored = await server.SaveAsync(security =>
        {
            security["username"] = "owner";
            security["password"] = "correct horse";
        });
        using var withoutPassword = await server.SaveAsync(security => security["sso"]!["allowPassword"] = true, host => host["urlBase"] = "/sportarr");
        var browser = server.Browser();
        using var early = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });
        using var withPassword = await server.SaveAsync(security =>
        {
            security["sso"]!["allowPassword"] = true;
            security["username"] = "owner";
            security["password"] = "a newer password";
        });
        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "a newer password", rememberMe = false });

        stored.StatusCode.Should().Be(HttpStatusCode.OK, await stored.Content.ReadAsStringAsync());
        (await ErrorOfAsync(withoutPassword)).Should().Be(NoCarryOver);
        early.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the password is still off");
        withPassword.StatusCode.Should().Be(HttpStatusCode.OK, await withPassword.Content.ReadAsStringAsync());
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        (await server.ConfigAsync()).UrlBase.Should().BeEmpty("the refused save moved nothing");
    }

    [Fact]
    public async Task A_page_that_still_shows_the_box_on_cannot_turn_the_password_back_on()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);
        // A page reads the settings while the password is allowed.
        var readBefore = await server.SecurityAsync();
        var block = server.OidcBlock(Jane(provider));
        var (testId, _) = await server.RunTestAsync(block);
        using var off = await server.SaveAsync(TurnOn(block, testId));

        // The page saves what it read. Its block still says that the password is allowed.
        using var stale = await server.SaveAsync(security =>
        {
            security["sso"] = readBefore["sso"]!.DeepClone();
            security["trustedProxies"] = "10.9.8.7";
        });
        using var login = await server.Browser().SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });

        off.StatusCode.Should().Be(HttpStatusCode.OK, await off.Content.ReadAsStringAsync());
        (await ErrorOfAsync(stale)).Should().Be(NoCarryOver);
        (await server.ConfigAsync()).SsoAllowPassword.Should().BeFalse();
        login.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Turning_the_password_off_needs_a_test_and_ends_every_session()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);
        var browser = server.Browser();
        using (var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false }))
        {
            login.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var withoutTest = await server.SaveAsync(security => security["sso"]!["allowPassword"] = false);
        (await ErrorOfAsync(withoutTest)).Should().Be(NeedsTest);
        (await server.SessionsAsync()).Should().HaveCount(1);

        var block = server.OidcBlock(Jane(provider));
        var (testId, _) = await server.RunTestAsync(block);
        using var saved = await server.SaveAsync(TurnOn(block, testId));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.StoredSecurityAsync()).SsoAllowPassword.Should().BeFalse();
        (await server.SessionsAsync()).Should().BeEmpty();
        using var again = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });
        again.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Turning_single_sign_on_on_with_the_password_allowed_takes_the_password_of_the_save()
    {
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            config.AuthenticationMethod = "Forms";
            config.AuthenticationRequired = "Enabled";
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        var browser = server.Browser();
        using (var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false }))
        {
            login.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var block = server.OidcBlock(Jane(server.Provider));
        block["allowPassword"] = true;
        var (testId, _) = await server.RunTestAsync(block);
        using var saved = await server.SaveAsync(security =>
        {
            TurnOn(block, testId)(security);
            security["username"] = "owner";
            security["password"] = "a newer password";
        });

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        // A save that names a password ends every session, as a change of the password always did.
        (await server.SessionsAsync()).Should().BeEmpty();
        using var before = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });
        using var after = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "a newer password", rememberMe = false });
        before.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the password from before is not the second way in");
        after.StatusCode.Should().Be(HttpStatusCode.OK);
        (await server.SecurityAsync())["sso"]!["passwordSet"]!.GetValue<bool>().Should().BeTrue();

        // From here on the stored password is the second way in, and a save can keep it.
        using var later = await server.SaveAsync(security => security["sso"]!["providerName"] = "Home ID");
        later.StatusCode.Should().Be(HttpStatusCode.OK, await later.Content.ReadAsStringAsync());
        using var probe = await browser.GetAsync("/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.OK, "a save that keeps the password ends no session");
    }

    [Fact]
    public async Task On_an_install_from_an_older_release_turning_single_sign_on_on_ends_the_sessions_one_time()
    {
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            config.AuthenticationMethod = "Forms";
            config.AuthenticationRequired = "Enabled";
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        // The copy of an install that came from an older release has no number, and its session ids are plain.
        server.ChangeStoredSecurity(copy => copy.SessionGeneration = 0);
        var browser = server.Browser();
        using (var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false }))
        {
            login.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        browser.Cookie("SportarrAuth").Should().MatchRegex("^[0-9A-F]{64}$");

        // The save names the same password again, so no way in goes away. The count must start all the
        // same, because a session from the time of single sign-on must have a number in front.
        var block = server.OidcBlock(Jane(server.Provider));
        block["allowPassword"] = true;
        var (testId, _) = await server.RunTestAsync(block);
        using var saved = await server.SaveAsync(security =>
        {
            TurnOn(block, testId)(security);
            security["username"] = "owner";
            security["password"] = "correct horse";
        });

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var generation = (await server.StoredSecurityAsync()).SessionGeneration;
        generation.Should().BeGreaterThan(0);
        (await server.SessionsAsync()).Should().BeEmpty();
        using (var probe = await browser.GetAsync("/api/probe"))
        {
            probe.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // The password still signs in, and the new session has the number in front.
        using (var again = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false }))
        {
            again.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        browser.Cookie("SportarrAuth").Should().StartWith($"{generation}.");

        // A later save that takes nothing away signs nobody out.
        using var later = await server.SaveAsync(security => security["sso"]!["providerName"] = "Home ID");
        later.StatusCode.Should().Be(HttpStatusCode.OK, await later.Content.ReadAsStringAsync());
        (await server.StoredSecurityAsync()).SessionGeneration.Should().Be(generation);
        using var stillIn = await browser.GetAsync("/api/probe");
        stillIn.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Turning_single_sign_on_on_with_the_password_off_ends_the_sessions_of_the_password()
    {
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            config.AuthenticationMethod = "Forms";
            config.AuthenticationRequired = "Enabled";
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        var browser = server.Browser();
        using (var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false }))
        {
            login.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var block = server.OidcBlock(Jane(server.Provider));
        var (testId, _) = await server.RunTestAsync(block);
        using var saved = await server.SaveAsync(TurnOn(block, testId));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    // ---- The address after a restart ----

    [Theory]
    [InlineData("urlBase", "/sportarr")]
    [InlineData("port", 9999)]
    public async Task The_url_base_and_the_port_change_only_while_the_password_is_allowed(string field, object value)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        }, provider: provider);

        using var refused = await server.SaveAsync(_ => { }, host => host[field] = JsonValue.Create(value));
        // The stored password was never the second way in, so the box alone does not make it one.
        using var boxOnly = await server.SaveAsync(security => security["sso"]!["allowPassword"] = true, host => host[field] = JsonValue.Create(value));
        using var allowed = await server.SaveAsync(security =>
        {
            security["sso"]!["allowPassword"] = true;
            security["username"] = "owner";
            security["password"] = "correct horse";
        }, host => host[field] = JsonValue.Create(value));

        (await ErrorOfAsync(refused)).Should().Be(AddressNeedsPassword);
        (await ErrorOfAsync(boxOnly)).Should().Be(NoCarryOver);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK, await allowed.Content.ReadAsStringAsync());
    }

    private const string AddressNeedsPassword = "With single sign-on on, the URL base and the port can change only while the username and password are allowed. Turn that on first.";
    private const string WaitForRestart = "The URL base or the port changes at the next restart. Keep the username and password allowed until Sportarr has restarted.";

    [Theory]
    [InlineData("urlBase", "/sportarr")]
    [InlineData("port", 9999)]
    public async Task The_password_stays_allowed_until_sportarr_has_restarted_on_the_new_address(string field, object value)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);

        // The first save moves the address, with the password allowed.
        using var moved = await server.SaveAsync(_ => { }, host => host[field] = JsonValue.Create(value));
        // Before the restart, a test still passes on the address of this run. The second save turns the password off.
        var block = server.OidcBlock(Jane(provider));
        var (testId, _) = await server.RunTestAsync(block);
        using var off = await server.SaveAsync(TurnOn(block, testId));

        moved.StatusCode.Should().Be(HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
        (await ErrorOfAsync(off)).Should().Be(WaitForRestart);
        (await server.ConfigAsync()).SsoAllowPassword.Should().BeTrue();
        (await server.StoredSecurityAsync()).SsoAllowPassword.Should().BeTrue();
    }

    [Fact]
    public async Task Single_sign_on_cannot_go_on_without_the_password_while_a_new_address_waits_for_a_restart()
    {
        await using var server = await SsoTestServer.StartAsync(config => SsoSignInTests.WithPassword(config, "owner", "correct horse"));
        using var moved = await server.SaveAsync(_ => { }, host => host["port"] = 9999);
        var block = server.OidcBlock(Jane(server.Provider));
        var (testId, _) = await server.RunTestAsync(block);

        using var withoutPassword = await server.SaveAsync(TurnOn(block, testId));
        block["allowPassword"] = true;
        using var withPassword = await server.SaveAsync(security =>
        {
            TurnOn(block, testId)(security);
            security["username"] = "owner";
            security["password"] = "correct horse";
        });

        moved.StatusCode.Should().Be(HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
        (await ErrorOfAsync(withoutPassword)).Should().Be(WaitForRestart);
        withPassword.StatusCode.Should().Be(HttpStatusCode.OK, await withPassword.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_password_can_go_off_in_the_save_that_puts_the_address_of_this_run_back()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);
        using var moved = await server.SaveAsync(_ => { }, host => host["port"] = 9999);
        var block = server.OidcBlock(Jane(provider));
        var (testId, _) = await server.RunTestAsync(block);

        using var back = await server.SaveAsync(TurnOn(block, testId), host => host["port"] = 1867);

        moved.StatusCode.Should().Be(HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
        back.StatusCode.Should().Be(HttpStatusCode.OK, await back.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).Port.Should().Be(1867);
        (await server.ConfigAsync()).SsoAllowPassword.Should().BeFalse();
    }

    [Fact]
    public async Task A_save_with_no_security_block_cannot_move_the_address_while_the_password_is_off()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);

        using var moved = await server.SaveSettingsAsync(settings =>
        {
            // A client that sends "null" for the security block and changes the host block.
            settings["securitySettings"] = "null";
            var host = JsonNode.Parse(settings["hostSettings"]!.GetValue<string>())!.AsObject();
            host["port"] = 9999;
            settings["hostSettings"] = host.ToJsonString();
        });

        (await ErrorOfAsync(moved)).Should().Be(AddressNeedsPassword);
        (await server.ConfigAsync()).Port.Should().Be(1867);
    }

    [Fact]
    public async Task A_save_with_no_security_block_changes_other_settings_as_before()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        using var start = await browser.GetAsync("/api/auth/sso/start");
        using var done = await browser.GetAsync(provider.Authorize(start.Headers.Location!.ToString()).ToString());

        using var saved = await server.SaveSettingsAsync(settings =>
        {
            settings["securitySettings"] = "null";
            var host = JsonNode.Parse(settings["hostSettings"]!.GetValue<string>())!.AsObject();
            host["instanceName"] = "Living room";
            settings["hostSettings"] = host.ToJsonString();
        });

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var config = await server.ConfigAsync();
        config.InstanceName.Should().Be("Living room");
        config.AuthenticationMethod.Should().Be("sso");
        config.SsoAccounts.Should().ContainSingle();
        (await server.SessionsAsync()).Should().ContainSingle("a save that changes nothing of single sign-on ends no session");
    }

    [Fact]
    public async Task Another_method_changes_the_url_base_as_before()
    {
        await using var server = await SsoTestServer.StartAsync();

        using var saved = await server.SaveAsync(_ => { }, host => host["urlBase"] = "/sportarr");

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).UrlBase.Should().Be("/sportarr");
    }

    // ---- Certificate Validation ----

    [Fact]
    public async Task A_change_of_certificate_validation_needs_a_test_that_ran_with_the_new_mode()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);

        using var withoutTest = await server.SaveAsync(security => security["certificateValidation"] = "disabled");
        (await ErrorOfAsync(withoutTest)).Should().Be(NeedsTest);

        var block = server.OidcBlock(Jane(provider));
        var (testId, _) = await server.RunTestAsync(block, certificateValidation: "disabled");
        using var saved = await server.SaveAsync(security =>
        {
            TurnOn(block, testId)(security);
            security["certificateValidation"] = "disabled";
        });

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).CertificateValidation.Should().Be("disabled");
    }

    [Fact]
    public async Task Another_method_changes_certificate_validation_as_before()
    {
        await using var server = await SsoTestServer.StartAsync();

        using var saved = await server.SaveAsync(security => security["certificateValidation"] = "disabled");

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
    }

    // ---- The method ----

    [Theory]
    // "ldap" is a known method now. LdapSettingsSaveTests carries the row
    // that a method name Sportarr does not know is refused, and that ldap
    // is known.
    [InlineData("sso2")]
    [InlineData("")]
    // The gate takes no space off the name, so a name with a space is not a method.
    [InlineData(" sso")]
    [InlineData("sso ")]
    [InlineData(" forms ")]
    public async Task A_method_that_sportarr_does_not_know_is_refused(string method)
    {
        await using var server = await SsoTestServer.StartAsync();

        using var saved = await server.SaveAsync(security => security["authenticationMethod"] = method);

        (await ErrorOfAsync(saved)).Should().Be("The authentication method is not one that Sportarr knows.");
        (await server.ConfigAsync()).AuthenticationMethod.Should().Be("None");
    }

    [Theory]
    [InlineData("SSO")]
    [InlineData("Sso")]
    public async Task The_method_name_counts_in_any_letter_case(string method)
    {
        await using var server = await SsoTestServer.StartAsync();
        var block = server.OidcBlock(Jane(server.Provider));
        Action<JsonObject> TurnOnAs(string? testId) => security =>
        {
            TurnOn(block, testId)(security);
            security["authenticationMethod"] = method;
        };

        // Single sign-on in capitals is still single sign-on, so the save needs a test.
        using var refused = await server.SaveAsync(TurnOnAs(null));
        var (testId, _) = await server.RunTestAsync(block);
        using var saved = await server.SaveAsync(TurnOnAs(testId));
        using var probe = await server.Browser("127.0.0.1").GetAsync("/api/probe");

        (await ErrorOfAsync(refused)).Should().Be(NeedsTest);
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.StoredSecurityAsync()).AuthenticationMethod.Should().Be("sso");
        probe.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the gate reads the saved name as single sign-on");
    }

    [Fact]
    public async Task An_unknown_method_that_an_old_file_already_holds_does_not_block_other_saves()
    {
        await using var server = await SsoTestServer.StartAsync(config => config.AuthenticationMethod = "Custom");

        using var saved = await server.SaveAsync(_ => { });

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("forms")]
    [InlineData("basic")]
    public async Task Turning_single_sign_on_off_ends_the_sessions_that_it_made(string method)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);
        var browser = server.Browser();
        using (var start = await browser.GetAsync("/api/auth/sso/start"))
        using (var done = await browser.GetAsync(provider.Authorize(start.Headers.Location!.ToString()).ToString()))
        {
            done.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var before = await browser.GetAsync("/api/probe"))
        {
            before.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // The username stays and no password comes, so the save changes no credential.
        using var saved = await server.SaveAsync(security => security["authenticationMethod"] = method);

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).AuthenticationMethod.Should().Be(method);
        // The account of the provider never had the password. It must not stay in under the next method.
        using var probe = await browser.GetAsync("/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var key = await browser.GetAsync("/initialize.json");
        (await key.Content.ReadAsStringAsync()).Should().Be("false", "the old cookie must not get the API key either");
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("forms")]
    [InlineData("basic")]
    public async Task After_single_sign_on_a_password_method_takes_only_a_password_that_was_the_second_way_in(string method)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            // The password is from before single sign-on. It was never the second way in.
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = false;
        }, provider: provider);

        using var kept = await server.SaveAsync(security => security["authenticationMethod"] = method);
        var methodAfterRefusal = (await server.ConfigAsync()).AuthenticationMethod;
        using var named = await server.SaveAsync(security =>
        {
            security["authenticationMethod"] = method;
            security["username"] = "owner";
            security["password"] = "a newer password";
        });

        // Nothing shows that the person still has the password from before. Without the rule,
        // the save would sign everybody out and leave that password as the only way in.
        (await ErrorOfAsync(kept)).Should().Be("Password is required when enabling authentication for the first time.");
        methodAfterRefusal.Should().Be("sso");
        named.StatusCode.Should().Be(HttpStatusCode.OK, await named.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).AuthenticationMethod.Should().Be(method);
    }

    [Fact]
    public async Task Turning_single_sign_on_off_needs_no_test_and_keeps_the_values_for_later()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);

        using var off = await server.SaveAsync(security => security["authenticationMethod"] = "none");

        off.StatusCode.Should().Be(HttpStatusCode.OK, await off.Content.ReadAsStringAsync());
        var config = await server.ConfigAsync();
        config.AuthenticationMethod.Should().Be("none");
        config.SsoIssuer.Should().Be(provider.Issuer);
        config.SsoAccounts.Should().HaveCount(1);

        // Back on is a change, so it needs a test again.
        using var on = await server.SaveAsync(security => security["authenticationMethod"] = "sso");
        (await ErrorOfAsync(on)).Should().Be(NeedsTest);
    }

    // ---- The test routes ----

    [Fact]
    public async Task The_settings_page_reads_the_result_of_a_test()
    {
        await using var server = await SsoTestServer.StartAsync();
        using var prepared = await server.PostAsync("/api/settings/sso/test", new JsonObject { ["sso"] = server.OidcBlock() });
        var answer = JsonNode.Parse(await prepared.Content.ReadAsStringAsync())!;
        var testId = answer["testId"]!.GetValue<string>();
        answer["startUrl"]!.GetValue<string>().Should().Be($"/api/auth/sso/start?test={testId}");

        var pending = await server.GetJsonAsync($"/api/settings/sso/test?id={testId}");
        var browser = server.Browser();
        using var start = await browser.GetAsync(answer["startUrl"]!.GetValue<string>());
        using var done = await browser.GetAsync(server.Provider.Authorize(start.Headers.Location!.ToString()).ToString());
        var passed = await server.GetJsonAsync($"/api/settings/sso/test?id={testId}");

        pending.ToJsonString().Should().Be("""{"status":"pending","providerKey":null,"subject":null,"label":null,"error":null}""");
        passed["status"]!.GetValue<string>().Should().Be("passed");
        passed["providerKey"]!.GetValue<string>().Should().Be(server.Provider.Issuer);
        passed["subject"]!.GetValue<string>().Should().Be("subject-jane");
        passed["label"]!.GetValue<string>().Should().Be("Jane Example");
    }

    [Fact]
    public async Task A_failed_test_tells_the_settings_page_why()
    {
        await using var server = await SsoTestServer.StartAsync();
        var block = server.OidcBlock();
        block["clientSecret"] = "a-wrong-secret-11";

        var (testId, page) = await server.RunTestAsync(block);
        var result = await server.GetJsonAsync($"/api/settings/sso/test?id={testId}");

        page.Should().Contain("The test sign-in failed.").And.Contain("The provider refused the token request (invalid_client).");
        page.Should().NotContain("a-wrong-secret-11");
        result["status"]!.GetValue<string>().Should().Be("failed");
        result["error"]!.GetValue<string>().Should().Be("The provider refused the token request (invalid_client). Check the client ID and the client secret.");
        result["subject"].Should().BeNull();
    }

    [Fact]
    public async Task A_test_that_ends_in_an_error_that_the_code_did_not_expect_shows_a_fixed_text()
    {
        await using var server = await SsoTestServer.StartAsync();
        server.Provider.Intercept = request => request.RequestUri!.AbsolutePath == "/token"
            ? throw new InvalidOperationException("The handler broke with client_secret=leak-in-page-7")
            : null;

        var (testId, page) = await server.RunTestAsync(server.OidcBlock());
        var result = await server.GetJsonAsync($"/api/settings/sso/test?id={testId}");

        // The text of such an error was not written for a reader, and it can hold anything.
        page.Should().Contain("The sign-in failed with an error in Sportarr. The log has the details.");
        page.Should().NotContain("leak-in-page-7").And.NotContain("The handler broke");
        result["error"]!.GetValue<string>().Should().Be("The sign-in failed with an error in Sportarr. The log has the details.");
    }

    [Fact]
    public async Task The_page_of_a_failed_test_shows_text_from_the_provider_as_text()
    {
        var provider = new FakeProvider { ReportedIssuer = "https://id.test/<img src=x onerror=alert(1)>&\"" };
        await using var server = await SsoTestServer.StartAsync(provider: provider);

        var (_, page) = await server.RunTestAsync(server.OidcBlock());

        page.Should().Contain("The test sign-in failed.").And.Contain("&lt;img src=x onerror=alert(1)&gt;&amp;&quot;");
        page.Should().NotContain("<img");
    }

    [Fact]
    public async Task A_test_sign_in_reads_the_configuration_of_the_provider_again_at_both_steps()
    {
        // The provider says that it always names its issuer in the answer. A sign-in keeps that configuration.
        var provider = new FakeProvider { IssParameterSupported = true };
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var first = server.Browser();
        using (var start = await first.GetAsync("/api/auth/sso/start"))
        using (var done = await first.GetAsync(provider.Authorize(start.Headers.Location!.ToString()).ToString()))
        {
            done.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // The provider changes. It has another authorize address, and it names its issuer no more.
        provider.IssParameterSupported = false;
        provider.DiscoveryExtra["authorization_endpoint"] = FakeProvider.Origin + "/authorize/v2";
        using var prepared = await server.PostAsync("/api/settings/sso/test", new JsonObject { ["sso"] = server.OidcBlock(Jane(provider)) });
        var startUrl = JsonNode.Parse(await prepared.Content.ReadAsStringAsync())!["startUrl"]!.GetValue<string>();
        var browser = server.Browser();
        using var testStart = await browser.GetAsync(startUrl);
        using var testDone = await browser.GetAsync(provider.Authorize(testStart.Headers.Location!.ToString()).ToString());

        testStart.Headers.Location!.ToString().Should().StartWith("https://id.test/authorize/v2?", "the start reads the configuration again");
        (await testDone.Content.ReadAsStringAsync()).Should().Contain("The test sign-in passed.", "the return reads the configuration again");
    }

    [Fact]
    public async Task After_a_save_the_next_sign_in_reads_the_configuration_of_the_provider_again()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        using (var start = await server.Browser().GetAsync("/api/auth/sso/start"))
        {
            start.Headers.Location!.ToString().Should().StartWith("https://id.test/authorize?");
        }

        // The provider moves its authorize address, and the person saves the settings page.
        provider.DiscoveryExtra["authorization_endpoint"] = FakeProvider.Origin + "/authorize/v2";
        using var saved = await server.SaveAsync(security => security["sso"]!["providerName"] = "Home ID");
        using var next = await server.Browser().GetAsync("/api/auth/sso/start");

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        next.Headers.Location!.ToString().Should().StartWith("https://id.test/authorize/v2?");
    }

    [Fact]
    public async Task A_test_that_cannot_reach_the_provider_fails_at_its_start()
    {
        var provider = new FakeProvider { Unreachable = true };
        await using var server = await SsoTestServer.StartAsync(provider: provider);

        var (testId, page) = await server.RunTestAsync(server.OidcBlock());

        page.Should().Contain("The test sign-in failed.").And.Contain("could not be read from https://id.test");
        (await server.GetJsonAsync($"/api/settings/sso/test?id={testId}"))["status"]!.GetValue<string>().Should().Be("failed");
    }

    [Fact]
    public async Task A_test_id_starts_one_sign_in_only()
    {
        await using var server = await SsoTestServer.StartAsync();
        var (testId, _) = await server.RunTestAsync(server.OidcBlock());

        using var again = await server.Browser().GetAsync($"/api/auth/sso/start?test={testId}");
        using var unknown = await server.Browser().GetAsync("/api/auth/sso/start?test=unknown-test-id");

        again.StatusCode.Should().Be(HttpStatusCode.NotFound);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_test_on_another_address_goes_to_the_address_of_the_test_and_still_starts_one_time()
    {
        await using var server = await SsoTestServer.StartAsync();
        using var prepared = await server.PostAsync("/api/settings/sso/test", new JsonObject { ["sso"] = server.OidcBlock() });
        var testId = JsonNode.Parse(await prepared.Content.ReadAsStringAsync())!["testId"]!.GetValue<string>();
        var browser = server.Browser();

        using var moved = await browser.GetAsync($"http://192.168.1.5:1867/api/auth/sso/start?test={testId}");
        using var start = await browser.GetAsync(moved.Headers.Location!.ToString());

        moved.Headers.Location!.ToString().Should().Be($"https://sportarr.test/api/auth/sso/start?test={testId}&canonical=1");
        start.Headers.Location!.ToString().Should().StartWith("https://id.test/authorize?", "the move did not use the test id up");
    }

    [Theory]
    [InlineData("issuer", "http://8.8.8.8/issuer", "Issuer address must start with https://. Plain http works only for a provider on your own network.")]
    [InlineData("clientId", "", "Client ID is required.")]
    [InlineData("clientSecret", "", "Client secret is required.")]
    [InlineData("appUrl", "https://sportarr.test/elsewhere", "The address of this Sportarr could not be read. Open the settings page on the address that you use for Sportarr, then try again.")]
    [InlineData("providerType", "saml", "Provider type must be OpenID Connect or OAuth2.")]
    public async Task A_test_with_a_value_that_breaks_a_rule_is_not_prepared(string field, string value, string expected)
    {
        await using var server = await SsoTestServer.StartAsync();
        var block = server.OidcBlock();
        block[field] = value;

        using var prepared = await server.PostAsync("/api/settings/sso/test", new JsonObject { ["sso"] = block });

        (await ErrorOfAsync(prepared)).Should().Be(expected);
        server.Provider.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_test_uses_the_stored_secret_when_the_page_sends_the_mask()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var block = server.OidcBlock(Jane(provider));
        block["clientSecret"] = "••••••••";

        var (testId, page) = await server.RunTestAsync(block);

        page.Should().Contain("The test sign-in passed.");
        (await server.GetJsonAsync($"/api/settings/sso/test?id={testId}"))["status"]!.GetValue<string>().Should().Be("passed");
    }

    [Fact]
    public async Task The_test_routes_of_the_settings_page_need_a_sign_in()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();

        using var prepare = await browser.SendAsync(HttpMethod.Post, "/api/settings/sso/test", new JsonObject { ["sso"] = server.OidcBlock() });
        using var read = await browser.GetAsync("/api/settings/sso/test?id=some-id");
        using var unknown = await browser.GetAsync("/api/settings/sso/test?id=some-id", ("X-Api-Key", SsoTestServer.ApiKey));

        prepare.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        read.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_test_request_with_no_values_or_with_a_huge_value_is_refused()
    {
        await using var server = await SsoTestServer.StartAsync();
        var huge = server.OidcBlock();
        huge["issuer"] = "https://id.test/" + new string('a', 2100);

        using var empty = await server.PostAsync("/api/settings/sso/test", new JsonObject());
        using var tooLong = await server.PostAsync("/api/settings/sso/test", new JsonObject { ["sso"] = huge });

        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        tooLong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}

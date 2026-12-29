using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Web;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Services.SingleSignOn;

namespace Sportarr.Api.Tests.SingleSignOn;

/// <summary>
/// A sign-in from the first click to the session, through the real gate.
/// Every way to fail must end with no session and no session cookie.
/// </summary>
public class SsoSignInTests
{
    private const string Start = "/api/auth/sso/start";

    /// <summary>
    /// Runs the start step and plays the person at the provider. Returns
    /// the address that the provider sends the browser back to.
    /// </summary>
    private static async Task<Uri> StartAtProviderAsync(SsoTestServer server, TestBrowser browser, string query = "")
    {
        using var start = await browser.GetAsync($"{server.UrlBase}{Start}{query}");
        start.StatusCode.Should().Be(HttpStatusCode.Redirect, await start.Content.ReadAsStringAsync());
        return server.Provider.Authorize(start.Headers.Location!.ToString());
    }

    private static async Task ShouldHaveNoSessionAsync(SsoTestServer server, TestBrowser browser)
    {
        (await server.SessionsAsync()).Should().BeEmpty();
        browser.Cookie("SportarrAuth").Should().BeNull();
        browser.SetCookies.Should().NotContain(c => c.StartsWith("SportarrAuth=", StringComparison.Ordinal) && !c.Contains("01 Jan 1970", StringComparison.OrdinalIgnoreCase));
        using var probe = await browser.GetAsync($"{server.UrlBase}/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static void ShouldGoToLogin(HttpResponseMessage response, string code, string urlBase = "")
    {
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().Should().BeOneOf(
            $"{SsoTestServer.Origin}{urlBase}/login?error={code}",
            $"{urlBase}/login?error={code}");
    }

    [Fact]
    public async Task An_openid_connect_sign_in_ends_in_a_session_that_the_gate_accepts()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();

        using var start = await browser.GetAsync($"{Start}?returnUrl=%2Fleagues");

        start.StatusCode.Should().Be(HttpStatusCode.Redirect);
        start.Headers.Location!.ToString().Should().StartWith("https://id.test/authorize?");
        start.Headers.CacheControl!.NoStore.Should().BeTrue();
        var binding = browser.SetCookies.Single();
        binding.Should().StartWith("SportarrSso=");
        binding.ToLowerInvariant().Should().Contain("path=/api/auth/sso").And.Contain("max-age=600").And.Contain("secure").And.Contain("samesite=lax").And.Contain("httponly");

        var back = server.Provider.Authorize(start.Headers.Location.ToString());
        back.GetLeftPart(UriPartial.Path).Should().Be("https://sportarr.test/api/auth/sso/callback");
        using var done = await browser.GetAsync(back.ToString());

        done.StatusCode.Should().Be(HttpStatusCode.OK);
        done.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        done.Headers.CacheControl!.NoStore.Should().BeTrue();
        var page = await done.Content.ReadAsStringAsync();
        page.Should().Contain("window.location.replace(\"/leagues\");").And.Contain("url=/leagues\"");
        var session = browser.SetCookies.Single(c => c.StartsWith("SportarrAuth=", StringComparison.Ordinal));
        session.ToLowerInvariant().Should().Contain("path=/").And.Contain("secure").And.Contain("samesite=strict").And.Contain("httponly");
        var expires = session.Split(';', StringSplitOptions.TrimEntries).Single(part => part.StartsWith("expires=", StringComparison.OrdinalIgnoreCase))[8..];
        (DateTimeOffset.Parse(expires, CultureInfo.InvariantCulture) - DateTimeOffset.UtcNow)
            .Should().BeCloseTo(TimeSpan.FromDays(7), TimeSpan.FromMinutes(5), "the cookie lasts as long as the session row");
        browser.Cookie("SportarrSso").Should().BeNull("the callback takes the cookie of the sign-in away");

        var stored = (await server.SessionsAsync()).Single();
        stored.Username.Should().Be("Jane Example");
        stored.IpAddress.Should().Be("192.168.1.50");
        stored.UserAgent.Should().Be("TestBrowser/1.0");
        stored.RememberMe.Should().BeFalse();
        (stored.ExpiresAt - stored.CreatedAt).Should().BeCloseTo(TimeSpan.FromDays(7), TimeSpan.FromMinutes(1));

        using var probe = await browser.GetAsync("/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.OK);
        using var key = await browser.GetAsync("/initialize.json");
        (await key.Content.ReadAsStringAsync()).Should().Be("true", "the page gets the API key with this session");
        using var check = await browser.GetAsync("/api/auth/check");
        var state = JsonNode.Parse(await check.Content.ReadAsStringAsync())!;
        state["authenticated"]!.GetValue<bool>().Should().BeTrue();
        state["username"]!.GetValue<string>().Should().Be("Jane Example");
        state["authMethod"]!.GetValue<string>().Should().Be("sso");
    }

    [Fact]
    public async Task An_oauth2_sign_in_ends_in_a_session()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.OAuth2(provider), provider: provider);
        var browser = server.Browser();

        var back = await StartAtProviderAsync(server, browser);
        using var done = await browser.GetAsync(back.ToString());

        done.StatusCode.Should().Be(HttpStatusCode.OK);
        (await server.SessionsAsync()).Single().Username.Should().Be("octocat");
        using var probe = await browser.GetAsync("/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_session_works_only_for_the_browser_and_the_address_that_signed_in()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        using var done = await browser.GetAsync((await StartAtProviderAsync(server, browser)).ToString());
        var cookie = browser.Cookie("SportarrAuth")!;

        var otherBrowser = server.Browser();
        otherBrowser.UserAgent = "OtherBrowser/2.0";
        otherBrowser.SetCookie("SportarrAuth", cookie);
        using var fromOtherBrowser = await otherBrowser.GetAsync("/api/probe");
        var otherAddress = server.Browser("192.168.1.99");
        otherAddress.SetCookie("SportarrAuth", cookie);
        using var fromOtherAddress = await otherAddress.GetAsync("/api/probe");

        fromOtherBrowser.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        fromOtherAddress.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("192.168.1.50")]
    [InlineData("127.0.0.1")]
    [InlineData("8.8.8.8")]
    public async Task Without_a_session_the_api_answers_401_from_every_address_and_a_page_path_passes(string peer)
    {
        var provider = new FakeProvider();
        // The rule for local addresses belongs to Forms and Basic. Single sign-on does not have it.
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            config.AuthenticationRequired = "DisabledForLocalAddresses";
        }, provider: provider);
        var browser = server.Browser(peer);

        using var api = await browser.GetAsync("/api/probe");
        using var page = await browser.GetAsync("/page");
        using var key = await browser.GetAsync("/initialize.json");

        api.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        // The whole answer. A method with no sign-in also answers 401 here, with "API key required" in it.
        (await api.Content.ReadAsStringAsync()).Should().Be("{\"error\":\"Unauthorized\"}", "this is the answer of a method that asks for a sign-in");
        page.StatusCode.Should().Be(HttpStatusCode.OK, "the page loads and then shows the login");
        (await key.Content.ReadAsStringAsync()).Should().Be("false", "no key for a browser that is not signed in");
    }

    [Fact]
    public async Task The_api_key_works_as_before()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);

        using var response = await server.Browser().GetAsync("/api/probe", ("X-Api-Key", SsoTestServer.ApiKey));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("None")]
    [InlineData("Forms")]
    [InlineData("Basic")]
    [InlineData("External")]
    // The gate does not read a name with a space as single sign-on, so the routes do not either.
    [InlineData(" sso")]
    [InlineData("sso ")]
    public async Task The_start_route_does_not_exist_for_another_method(string method)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            config.AuthenticationMethod = method;
        }, provider: provider);
        var browser = server.Browser();

        using var start = await browser.GetAsync(Start);

        start.StatusCode.Should().Be(HttpStatusCode.NotFound);
        browser.SetCookies.Should().BeEmpty();
        provider.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Sso")]
    [InlineData("SSO")]
    public async Task The_method_name_in_the_file_counts_in_any_letter_case(string method)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            config.AuthenticationMethod = method;
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        }, provider: provider);
        var browser = server.Browser("127.0.0.1");

        using var api = await browser.GetAsync("/api/probe");
        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });
        using var check = await browser.GetAsync("/api/auth/check");
        using var done = await browser.GetAsync((await StartAtProviderAsync(server, browser)).ToString());

        api.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the gate reads the name as single sign-on");
        login.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the password is off for single sign-on");
        JsonNode.Parse(await check.Content.ReadAsStringAsync())!["authMethod"]!.GetValue<string>().Should().Be("sso");
        done.StatusCode.Should().Be(HttpStatusCode.OK);
        (await server.SessionsAsync()).Should().ContainSingle();
    }

    [Theory]
    [InlineData("sso", true)]
    [InlineData("SSO", true)]
    [InlineData("Sso", true)]
    [InlineData(" sso", false)]
    [InlineData("sso ", false)]
    [InlineData("sso2", false)]
    [InlineData("forms", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void The_method_name_is_read_the_way_the_gate_reads_it(string? method, bool expected)
    {
        SingleSignOnService.IsMethod(method).Should().Be(expected);
    }

    // ---- The state and the cookie ----

    [Theory]
    [InlineData("")]
    [InlineData("?code=abc")]
    [InlineData("?state=&code=abc")]
    [InlineData("?state=unknown-state&code=abc")]
    public async Task An_answer_with_no_known_state_is_refused(string query)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        await StartAtProviderAsync(server, browser);

        using var done = await browser.GetAsync($"/api/auth/sso/callback{query}");

        ShouldGoToLogin(done, "expired");
        await ShouldHaveNoSessionAsync(server, browser);
        provider.Requests.Should().NotContain(r => r.Url.EndsWith("/token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_state_works_one_time()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        var back = await StartAtProviderAsync(server, browser);
        using var first = await browser.GetAsync(back.ToString());
        first.StatusCode.Should().Be(HttpStatusCode.OK);

        // The same answer again, with the cookie put back as it was.
        var replay = server.Browser();
        replay.SetCookie("SportarrSso", BindingOf(browser), "/api/auth/sso");
        using var second = await replay.GetAsync(back.ToString());

        ShouldGoToLogin(second, "expired");
        (await server.SessionsAsync()).Should().HaveCount(1);
        replay.Cookie("SportarrAuth").Should().BeNull();
    }

    [Fact]
    public async Task An_answer_in_a_browser_that_did_not_start_the_sign_in_is_refused()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var attacker = server.Browser("8.8.4.4");
        var back = await StartAtProviderAsync(server, attacker);

        // The attacker sends the answer address to another person.
        var victim = server.Browser();
        using var done = await victim.GetAsync(back.ToString());

        ShouldGoToLogin(done, "expired");
        await ShouldHaveNoSessionAsync(server, victim);
        provider.Requests.Should().NotContain(r => r.Url.EndsWith("/token", StringComparison.Ordinal), "the code is not redeemed for the wrong browser");
    }

    [Fact]
    public async Task An_answer_with_another_cookie_value_is_refused_and_uses_the_state_up()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        var back = await StartAtProviderAsync(server, browser);
        var binding = BindingOf(browser);

        var other = server.Browser();
        other.SetCookie("SportarrSso", SsoTokens.Random(), "/api/auth/sso");
        using var wrong = await other.GetAsync(back.ToString());
        ShouldGoToLogin(wrong, "expired");

        // The right cookie comes too late. The state is gone.
        var late = server.Browser();
        late.SetCookie("SportarrSso", binding, "/api/auth/sso");
        using var again = await late.GetAsync(back.ToString());
        ShouldGoToLogin(again, "expired");
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    // ---- The provider's answer ----

    [Theory]
    [InlineData("access_denied", "canceled")]
    [InlineData("server_error", "provider_refused")]
    [InlineData("<script>alert(1)</script>", "provider_refused")]
    public async Task An_error_answer_of_the_provider_ends_the_sign_in(string error, string code)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        var back = await StartAtProviderAsync(server, browser);
        var state = HttpUtility.ParseQueryString(back.Query)["state"];

        using var done = await browser.GetAsync($"/api/auth/sso/callback?state={state}&error={Uri.EscapeDataString(error)}");

        ShouldGoToLogin(done, code);
        await ShouldHaveNoSessionAsync(server, browser);
    }

    [Fact]
    public async Task The_issuer_that_the_answer_names_reaches_the_check()
    {
        // This provider says that it always names its issuer in the answer (RFC 9207).
        var provider = new FakeProvider { IssParameterSupported = true };
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);

        var browser = server.Browser();
        var back = await StartAtProviderAsync(server, browser);
        HttpUtility.ParseQueryString(back.Query)["iss"].Should().Be(provider.Issuer);
        using var done = await browser.GetAsync(back.ToString());

        var other = server.Browser();
        var forged = (await StartAtProviderAsync(server, other)).ToString()
            .Replace("iss=" + Uri.EscapeDataString(provider.Issuer), "iss=" + Uri.EscapeDataString("https://other.test/"));
        using var refused = await other.GetAsync(forged);

        done.StatusCode.Should().Be(HttpStatusCode.OK, "the right issuer passes, and a missing one would be refused for this provider");
        ShouldGoToLogin(refused, "provider_answer");
        (await server.SessionsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task An_answer_with_no_code_is_refused()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        var back = await StartAtProviderAsync(server, browser);
        var state = HttpUtility.ParseQueryString(back.Query)["state"];

        using var done = await browser.GetAsync($"/api/auth/sso/callback?state={state}");

        ShouldGoToLogin(done, "provider_answer");
        await ShouldHaveNoSessionAsync(server, browser);
    }

    public static TheoryData<string, Action<FakeProvider>, string> BrokenProviders() => new()
    {
        { "another nonce in the token", p => p.EditClaims = c => c["nonce"] = "other", "provider_answer" },
        { "another audience", p => p.EditClaims = c => c["aud"] = "other-client", "provider_answer" },
        { "another issuer in the token", p => p.EditClaims = c => c["iss"] = "https://other.test/", "provider_answer" },
        { "an expired token", p => p.EditClaims = c => c["exp"] = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds(), "provider_answer" },
        { "no signature", p => p.EditHeader = h => h["alg"] = "none", "provider_answer" },
        { "a shared-secret signature", p => p.EditHeader = h => h["alg"] = "HS256", "provider_answer" },
        { "no id token", p => p.EditTokenAnswer = a => a.Remove("id_token"), "provider_answer" },
        { "a refused token request", p => p.EditTokenAnswer = a => { a.Clear(); a["error"] = "invalid_grant"; }, "provider_refused" },
    };

    [Theory]
    [MemberData(nameof(BrokenProviders))]
    public async Task A_wrong_answer_of_the_provider_gives_no_session(string what, Action<FakeProvider> breakIt, string code)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        var back = await StartAtProviderAsync(server, browser);
        breakIt(provider);

        using var done = await browser.GetAsync(back.ToString());

        ShouldGoToLogin(done, code);
        await ShouldHaveNoSessionAsync(server, browser);
        what.Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_provider_that_does_not_answer_at_the_start_sets_no_cookie()
    {
        var provider = new FakeProvider { Unreachable = true };
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();

        using var start = await browser.GetAsync(Start);

        ShouldGoToLogin(start, "provider_unreachable");
        browser.SetCookies.Should().BeEmpty();
    }

    [Fact]
    public async Task A_provider_that_stops_to_answer_before_the_return_gives_no_session()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        var back = await StartAtProviderAsync(server, browser);
        provider.Intercept = request => request.RequestUri!.AbsolutePath == "/token" ? throw new HttpRequestException("down") : null;

        using var done = await browser.GetAsync(back.ToString());

        ShouldGoToLogin(done, "provider_unreachable");
        await ShouldHaveNoSessionAsync(server, browser);
    }

    // ---- The list of accounts ----

    [Fact]
    public async Task An_account_that_is_not_on_the_list_gets_no_session()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        provider.Account = new() { ["sub"] = "subject-mallory", ["name"] = "Mallory" };
        var browser = server.Browser();

        using var done = await browser.GetAsync((await StartAtProviderAsync(server, browser)).ToString());

        ShouldGoToLogin(done, "not_allowed");
        await ShouldHaveNoSessionAsync(server, browser);
    }

    [Theory]
    // The same subject at another provider is another person.
    [InlineData("https://other.test/", "subject-jane")]
    [InlineData("https://id.test/application/o/sportarr", "subject-jane")]
    // The label decides nothing.
    [InlineData("https://id.test/application/o/sportarr/", "Jane Example")]
    [InlineData("https://id.test/application/o/sportarr/", "SUBJECT-JANE")]
    [InlineData("https://id.test/application/o/sportarr/", "subject-jane ")]
    public async Task Only_the_exact_provider_and_subject_are_on_the_list(string providerKey, string subject)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(
            SsoTestServer.Oidc(provider, "", new SsoAccount { ProviderKey = providerKey, Subject = subject, Label = "Jane Example" }), provider: provider);
        var browser = server.Browser();

        using var done = await browser.GetAsync((await StartAtProviderAsync(server, browser)).ToString());

        ShouldGoToLogin(done, "not_allowed");
        await ShouldHaveNoSessionAsync(server, browser);
    }

    [Fact]
    public async Task An_account_that_leaves_the_list_while_the_sign_in_runs_gets_no_session()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        var back = await StartAtProviderAsync(server, browser);
        (await server.ConfigAsync()).SsoAccounts.Clear();

        using var done = await browser.GetAsync(back.ToString());

        ShouldGoToLogin(done, "not_allowed");
        await ShouldHaveNoSessionAsync(server, browser);
    }

    [Fact]
    public async Task An_account_that_leaves_the_list_while_the_session_is_made_gets_no_session()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        var back = await StartAtProviderAsync(server, browser);
        var config = await server.ConfigAsync();
        // A save takes the account off the list after the first look at the
        // list. That save ends every session, but this one is not written yet.
        server.BeforeSessionSaved = () => config.SsoAccounts.Clear();

        using var done = await browser.GetAsync(back.ToString());

        ShouldGoToLogin(done, "not_allowed");
        await ShouldHaveNoSessionAsync(server, browser);
    }

    // ---- The copy of the settings that the gate reads ----

    [Theory]
    [InlineData("forms")]
    [InlineData("none")]
    public async Task A_sign_in_gets_no_session_while_the_gate_works_with_another_method(string methodOfTheCopy)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            WithPassword(config, "owner", "correct horse");
        }, provider: provider);
        // A save wrote single sign-on to config.xml and failed before it wrote the copy for the gate.
        server.ChangeStoredSecurity(copy =>
        {
            copy.AuthenticationMethod = methodOfTheCopy;
            copy.AuthenticationRequired = "enabled";
            copy.SsoAccountKeys = null;
        });
        var browser = server.Browser();

        using var done = await browser.GetAsync((await StartAtProviderAsync(server, browser)).ToString());

        // The gate would take this session under the method of its copy. A later save that
        // puts that method into config.xml too would find no single sign-on to end.
        ShouldGoToLogin(done, "not_configured");
        (await server.SessionsAsync()).Should().BeEmpty();
        browser.Cookie("SportarrAuth").Should().BeNull();
        server.Logs.Should().Contain(line => line.Contains("Sportarr does not use the single sign-on settings yet", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_sign_in_gets_no_session_in_generation_0()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        // A copy as a release from before the generations writes it. It names the method and has no number.
        server.ChangeStoredSecurity(copy => copy.SessionGeneration = 0);
        var browser = server.Browser();

        using var done = await browser.GetAsync((await StartAtProviderAsync(server, browser)).ToString());

        // A session with no number in front would be good again after every step back to such a release.
        ShouldGoToLogin(done, "not_configured");
        await ShouldHaveNoSessionAsync(server, browser);
    }

    [Fact]
    public async Task A_sign_in_works_again_when_the_save_was_sent_again()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        server.ChangeStoredSecurity(copy =>
        {
            copy.AuthenticationMethod = "none";
            copy.SsoAccountKeys = null;
        });
        var browser = server.Browser();
        using (var refused = await browser.GetAsync((await StartAtProviderAsync(server, browser)).ToString()))
        {
            ShouldGoToLogin(refused, "not_configured");
        }

        // The save that is sent again changes nothing in config.xml. It writes the copy for the gate.
        using var saved = await server.SaveAsync(_ => { });
        using var done = await browser.GetAsync((await StartAtProviderAsync(server, browser)).ToString());

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        done.StatusCode.Should().Be(HttpStatusCode.OK);
        var copy = await server.StoredSecurityAsync();
        copy.AuthenticationMethod.Should().Be("sso");
        browser.Cookie("SportarrAuth").Should().StartWith($"{copy.SessionGeneration}.");
        using var probe = await browser.GetAsync("/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    public static TheoryData<string, Action<Config>> ChangesWhileSigningIn() => new()
    {
        { "the method", c => c.AuthenticationMethod = "Forms" },
        { "the client id", c => c.SsoClientId = "another-client" },
        { "the client secret", c => c.SsoClientSecret = "another-secret" },
        { "the issuer", c => c.SsoIssuer = "https://other.test/" },
        { "the app address", c => c.SsoAppUrl = "https://other-sportarr.test" },
        { "certificate validation", c => c.CertificateValidation = "Disabled" },
    };

    [Theory]
    [MemberData(nameof(ChangesWhileSigningIn))]
    public async Task A_sign_in_that_started_with_other_settings_gets_no_session(string what, Action<Config> change)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        var back = await StartAtProviderAsync(server, browser);
        change(await server.ConfigAsync());

        using var done = await browser.GetAsync(back.ToString());

        ShouldGoToLogin(done, "expired");
        (await server.SessionsAsync()).Should().BeEmpty(what);
        browser.Cookie("SportarrAuth").Should().BeNull();
    }

    // ---- The return path ----

    [Theory]
    [InlineData("%2Fleagues%2F4391", "/leagues/4391")]
    [InlineData("https%3A%2F%2Fevil.example%2F", "/")]
    [InlineData("%2F%2Fevil.example", "/")]
    [InlineData("%2F%2509%2Fevil.example", "/")]
    [InlineData("%2Fapi%2Fsettings", "/")]
    public async Task The_page_after_the_sign_in_goes_only_to_a_page_of_this_sportarr(string returnUrl, string expected)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();

        using var done = await browser.GetAsync((await StartAtProviderAsync(server, browser, $"?returnUrl={returnUrl}")).ToString());

        var page = await done.Content.ReadAsStringAsync();
        page.Should().Contain($"window.location.replace(\"{expected}\");");
        page.Should().NotContain("evil.example");
    }

    [Fact]
    public async Task A_return_path_with_a_query_is_written_into_the_page_as_text()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();

        using var done = await browser.GetAsync((await StartAtProviderAsync(server, browser, "?returnUrl=%2Fcalendar%3Fview%3Dweek%26day%3D3")).ToString());

        var page = await done.Content.ReadAsStringAsync();
        // The "&" is a code in the link and in the refresh line, and in the script string.
        page.Should().Contain("<a href=\"/calendar?view=week&amp;day=3\">");
        page.Should().Contain("content=\"2;url=/calendar?view=week&amp;day=3\"");
        page.Should().Contain("window.location.replace(\"/calendar?view=week\\u0026day=3\");");
    }

    // ---- The app address ----

    [Theory]
    [InlineData("http://192.168.1.5:1867")]
    [InlineData("http://sportarr.test")]
    [InlineData("https://sportarr.test:8443")]
    [InlineData("https://other.test")]
    public async Task A_start_on_another_address_goes_to_the_app_address_one_time(string address)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();

        using var first = await browser.GetAsync($"{address}{Start}?returnUrl=%2Fleagues");

        first.StatusCode.Should().Be(HttpStatusCode.Redirect);
        first.Headers.Location!.ToString().Should().Be("https://sportarr.test/api/auth/sso/start?returnUrl=%2Fleagues&canonical=1");
        browser.SetCookies.Should().BeEmpty("the cookie belongs on the app address");
        provider.Requests.Should().BeEmpty();

        // A proxy that passes another host name. The mark stops a second move.
        using var second = await browser.GetAsync($"{address}{Start}?returnUrl=%2Fleagues&canonical=1");

        second.StatusCode.Should().Be(HttpStatusCode.Redirect);
        second.Headers.Location!.ToString().Should().StartWith("https://id.test/authorize?");
        browser.SetCookies.Should().ContainSingle();
    }

    [Theory]
    [InlineData("https://sportarr.test", "https", "sportarr.test", null, true)]
    [InlineData("https://sportarr.test", "https", "SPORTARR.test", 443, true)]
    [InlineData("https://sportarr.test:8443", "https", "sportarr.test", 8443, true)]
    [InlineData("http://192.168.1.5:1867", "http", "192.168.1.5", 1867, true)]
    [InlineData("http://[fd00::5]:1867", "http", "[fd00::5]", 1867, true)]
    // Another scheme, host or port is another address.
    [InlineData("https://sportarr.test:8443", "http", "sportarr.test", 8443, false)]
    [InlineData("https://sportarr.test", "http", "sportarr.test", null, false)]
    [InlineData("https://sportarr.test", "https", "other.test", null, false)]
    [InlineData("https://sportarr.test", "https", "sportarr.test", 8443, false)]
    [InlineData("not an address", "https", "sportarr.test", null, false)]
    public void The_app_address_is_the_scheme_the_host_and_the_port(string appUrl, string scheme, string host, int? port, bool expected)
    {
        var requestHost = port is { } number ? new HostString(host, number) : new HostString(host);

        SingleSignOnService.IsAppAddress(appUrl, scheme, requestHost).Should().Be(expected);
    }

    [Fact]
    public async Task A_start_with_no_query_gets_the_mark_as_its_only_parameter()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);

        using var first = await server.Browser().GetAsync($"http://192.168.1.5:1867{Start}");

        first.Headers.Location!.ToString().Should().Be("https://sportarr.test/api/auth/sso/start?canonical=1");
    }

    [Fact]
    public async Task A_proxy_that_names_the_app_address_in_its_headers_needs_no_move()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);

        using var start = await server.Browser().GetAsync($"http://sportarr:1867{Start}",
            ("X-Forwarded-Host", "sportarr.test"), ("X-Forwarded-Proto", "https"));

        start.Headers.Location!.ToString().Should().StartWith("https://id.test/authorize?");
    }

    [Fact]
    public async Task Under_a_url_base_the_cookie_the_redirect_address_and_the_return_path_carry_it()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider, "/sportarr"), "/sportarr", provider);
        var browser = server.Browser();

        using var start = await browser.GetAsync($"/sportarr{Start}?returnUrl=%2Fleagues");
        start.StatusCode.Should().Be(HttpStatusCode.Redirect);
        browser.SetCookies.Single().ToLowerInvariant().Should().Contain("path=/sportarr/api/auth/sso");
        var back = provider.Authorize(start.Headers.Location!.ToString());
        back.GetLeftPart(UriPartial.Path).Should().Be("https://sportarr.test/sportarr/api/auth/sso/callback");

        using var done = await browser.GetAsync(back.ToString());

        done.StatusCode.Should().Be(HttpStatusCode.OK);
        (await done.Content.ReadAsStringAsync()).Should().Contain("window.location.replace(\"/sportarr/leagues\");");
        browser.Cookie("SportarrSso").Should().BeNull();
        using var probe = await browser.GetAsync("/sportarr/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Under_a_url_base_a_refusal_goes_to_the_login_page_under_the_base()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider, "/sportarr"), "/sportarr", provider);
        var browser = server.Browser();

        using var unknown = await browser.GetAsync("/sportarr/api/auth/sso/callback?state=unknown&code=x");
        provider.Account = new() { ["sub"] = "subject-mallory" };
        using var notListed = await browser.GetAsync((await StartAtProviderAsync(server, browser)).ToString());

        unknown.Headers.Location!.ToString().Should().Be("/sportarr/login?error=expired");
        notListed.Headers.Location!.ToString().Should().Be("https://sportarr.test/sportarr/login?error=not_allowed");
    }

    [Fact]
    public async Task Values_in_the_file_that_do_not_pass_the_rules_start_no_sign_in()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            config.SsoIssuer = "http://8.8.8.8/issuer";
        }, provider: provider);
        var browser = server.Browser();

        using var start = await browser.GetAsync(Start);

        start.Headers.Location!.ToString().Should().Be("/login?error=not_configured");
        browser.SetCookies.Should().BeEmpty();
        provider.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_provider_name_that_cannot_be_looked_up_reads_as_a_provider_that_does_not_answer()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            // Plain http needs a look at the address of the host. No lookup finds a name under ".invalid".
            config.SsoIssuer = "http://provider.invalid/issuer";
        }, provider: provider);
        var browser = server.Browser();

        using var start = await browser.GetAsync(Start);

        // The values can be right. "Not set up" would send the person to config.xml for nothing.
        start.Headers.Location!.ToString().Should().Be("/login?error=provider_unreachable");
        browser.SetCookies.Should().BeEmpty();
        provider.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_flood_of_starts_does_not_keep_a_new_sign_in_out()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var store = server.Services.GetRequiredService<SsoPendingStore>();
        for (var i = 0; i < SsoPendingStore.FlowCapacity; i++)
        {
            store.AddFlow(new SsoPendingFlow { State = $"s{i}", Settings = provider.OidcSettings(), Nonce = "n", Verifier = "v", BindingHash = "h" });
        }

        var browser = server.Browser();
        using var done = await browser.GetAsync((await StartAtProviderAsync(server, browser)).ToString());

        done.StatusCode.Should().Be(HttpStatusCode.OK, "the store made room for this sign-in");
        (await server.SessionsAsync()).Should().ContainSingle();
    }

    // ---- The limit on attempts ----

    [Fact]
    public async Task The_start_and_the_return_share_the_login_limit_of_one_client()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser("8.8.8.8");

        for (var i = 0; i < 5; i++)
        {
            using var start = await browser.GetAsync(Start);
            start.StatusCode.Should().Be(HttpStatusCode.Redirect);
            using var back = await browser.GetAsync("/api/auth/sso/callback?state=unknown");
            back.StatusCode.Should().Be(HttpStatusCode.Redirect);
        }

        var requestsBefore = provider.Requests.Count;
        var cookiesBefore = browser.SetCookies.Count;
        using var eleventh = await browser.GetAsync(Start);
        using var twelfth = await browser.GetAsync("/api/auth/sso/callback?state=unknown");
        using var otherClient = await server.Browser("8.8.4.4").GetAsync(Start);

        // The browser is on a page load, so the refusal goes to the login page with its text.
        ShouldGoToLogin(eleventh, "busy");
        ShouldGoToLogin(twelfth, "busy");
        provider.Requests.Should().HaveCount(requestsBefore, "a refused start does not reach the provider");
        browser.SetCookies.Should().HaveCount(cookiesBefore, "a refused start sets no cookie");
        otherClient.Headers.Location!.ToString().Should().StartWith("https://id.test/authorize?");
    }

    [Fact]
    public async Task A_test_sign_in_from_the_settings_page_does_not_use_the_start_budget_up()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser("8.8.8.8");

        // Twelve tests are started. Each start is over the limit of ten if it counted.
        for (var i = 0; i < 12; i++)
        {
            using var prepared = await server.PostAsync("/api/settings/sso/test", new System.Text.Json.Nodes.JsonObject { ["sso"] = server.OidcBlock() });
            var startUrl = System.Text.Json.Nodes.JsonNode.Parse(await prepared.Content.ReadAsStringAsync())!["startUrl"]!.GetValue<string>();
            using var start = await browser.GetAsync(startUrl);
            start.StatusCode.Should().Be(HttpStatusCode.Redirect);
            start.Headers.Location!.ToString().Should().StartWith("https://id.test/authorize?", $"test {i + 1}");
        }

        using var signIn = await browser.GetAsync(Start);
        signIn.Headers.Location!.ToString().Should().StartWith("https://id.test/authorize?", "the budget of the address is still whole");
    }

    [Fact]
    public async Task A_start_with_a_test_id_that_is_not_known_uses_the_budget_up()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser("8.8.8.8");

        for (var i = 0; i < 10; i++)
        {
            using var unknown = await browser.GetAsync($"{Start}?test=made-up-{i}");
            unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        using var eleventh = await browser.GetAsync($"{Start}?test=made-up-11");
        ShouldGoToLogin(eleventh, "busy");
    }

    [Fact]
    public async Task A_test_id_that_was_started_counts_like_any_other_start()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser("8.8.8.8");
        var (testId, _) = await server.RunTestAsync(server.OidcBlock(), browser);

        // The id is used up. It cannot be the key to a start with no limit.
        for (var i = 0; i < 9; i++)
        {
            using var again = await browser.GetAsync($"{Start}?test={testId}");
            again.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        using var over = await browser.GetAsync($"{Start}?test={testId}");
        ShouldGoToLogin(over, "busy");
    }

    [Fact]
    public async Task Under_a_url_base_a_page_load_over_the_limit_goes_to_the_login_page_under_the_base()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider, "/sportarr"), "/sportarr", provider);
        var browser = server.Browser("8.8.8.8");
        for (var i = 0; i < 10; i++)
        {
            using var start = await browser.GetAsync("/sportarr/api/auth/sso/start");
            start.Headers.Location!.ToString().Should().StartWith("https://id.test/authorize?");
        }

        using var over = await browser.GetAsync("/sportarr/api/auth/sso/start");

        over.StatusCode.Should().Be(HttpStatusCode.Redirect);
        over.Headers.Location!.ToString().Should().Be("/sportarr/login?error=busy");
    }

    [Fact]
    public async Task The_password_login_over_its_limit_still_answers_429()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);
        var browser = server.Browser("8.8.8.8");

        for (var i = 0; i < 10; i++)
        {
            using var wrong = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "wrong", rememberMe = false });
            wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using var eleventh = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });

        eleventh.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        eleventh.Headers.Location.Should().BeNull();
    }

    // ---- The username and password beside single sign-on ----

    [Fact]
    public async Task The_password_login_is_refused_when_the_settings_do_not_allow_it()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            WithPassword(config, "owner", "correct horse");
        }, provider: provider);
        var browser = server.Browser();

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await login.Content.ReadAsStringAsync()).Should().Contain("The username and password are turned off. Use single sign-on.");
        await ShouldHaveNoSessionAsync(server, browser);
    }

    [Fact]
    public async Task With_the_password_off_the_login_does_not_tell_a_right_password_from_a_wrong_one()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            WithPassword(config, "owner", "correct horse");
        }, provider: provider);
        var browser = server.Browser();

        using var right = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });
        using var wrong = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "a wrong guess", rememberMe = false });
        using var nobody = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "somebody", password = "a wrong guess", rememberMe = false });

        // The refusal comes before any look at the password. Different answers
        // would let a caller try passwords against an install that turned them off.
        right.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        wrong.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        nobody.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await wrong.Content.ReadAsStringAsync()).Should().Be(await right.Content.ReadAsStringAsync());
        server.Logs.Should().NotContain(line => line.Contains("Password validation result", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_password_login_works_when_the_settings_allow_it()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);
        var browser = server.Browser();

        using var wrong = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "wrong", rememberMe = false });
        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });

        wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        using var probe = await browser.GetAsync("/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("Forms")]
    [InlineData("Basic")]
    [InlineData("None")]
    public async Task The_password_login_of_another_method_is_as_before(string method)
    {
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            config.AuthenticationMethod = method;
            config.AuthenticationRequired = "Enabled";
            WithPassword(config, "owner", "correct horse");
        });
        var browser = server.Browser();

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = true });

        login.StatusCode.Should().Be(HttpStatusCode.OK);
        browser.SetCookies.Single().ToLowerInvariant().Should().Contain("samesite=strict").And.Contain("httponly").And.Contain("path=/");
        var stored = (await server.SessionsAsync()).Single();
        (stored.ExpiresAt - stored.CreatedAt).Should().BeCloseTo(TimeSpan.FromDays(30), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task A_password_login_that_ends_after_the_password_was_turned_off_gets_no_session()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            WithPassword(config, "owner", "correct horse");
            config.SsoAllowPassword = true;
        }, provider: provider);
        var browser = server.Browser();
        // Another request saves "password off" after this login passed its
        // first look. That save ends every session, but this one is not written yet.
        server.BeforeSessionSaved = () => server.ChangeStoredSecurity(copy => copy.SsoAllowPassword = false);

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await ShouldHaveNoSessionAsync(server, browser);
    }

    [Fact]
    public async Task A_password_login_that_ends_after_the_password_changed_gets_no_session()
    {
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            config.AuthenticationMethod = "Forms";
            config.AuthenticationRequired = "Enabled";
            WithPassword(config, "owner", "correct horse");
        });
        var browser = server.Browser();
        // Another request stores a new password after this login passed its first look.
        server.BeforeSessionSaved = () => server.ChangeStoredSecurity(copy => copy.PasswordHash = Convert.ToBase64String(new byte[32]));

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await server.SessionsAsync()).Should().BeEmpty();
        browser.Cookie("SportarrAuth").Should().BeNull();
    }

    // ---- The stronger hash that a login stores for an old password ----
    // PasswordLoginConcurrencyTests holds the tests of that write itself.
    // The tests here are about the password that single sign-on turned off.

    private static readonly object OwnerLogin = new { username = "owner", password = "correct horse", rememberMe = false };

    /// <summary>
    /// Lets another request change the stored settings at the moment when
    /// the login has found the password right and makes the stronger hash.
    /// </summary>
    private static void WhileTheLoginMakesItsHash(SsoTestServer server, Action<SecuritySettings> change)
    {
        var first = true;
        server.OnLogLine = line =>
        {
            if (first && line.Contains("[AUTH] Password validation result: True", StringComparison.Ordinal))
            {
                first = false;
                server.ChangeStoredSecurity(change);
            }
        };
    }

    [Fact]
    public async Task A_login_that_stores_a_stronger_hash_keeps_the_generation_and_the_account_keys_of_the_copy()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            WithPassword(config, "owner", "correct horse", iterations: 10000);
            config.SsoAllowPassword = true;
        }, provider: provider, sqlite: true);
        var before = await server.StoredSecurityAsync();

        using var login = await server.Browser().SendAsync(HttpMethod.Post, "/api/login", OwnerLogin);

        login.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = await server.StoredSecurityAsync();
        after.PasswordIterations.Should().Be(210000, "the login stored the stronger hash");
        // A copy that lost its generation would bring every session back that an earlier change ended.
        after.SessionGeneration.Should().Be(before.SessionGeneration).And.BeGreaterThan(0);
        after.SsoAccountKeys.Should().Equal(before.SsoAccountKeys).And.NotBeEmpty();
    }

    [Fact]
    public async Task The_stronger_hash_does_not_bring_back_a_password_that_was_turned_off()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            WithPassword(config, "owner", "correct horse", iterations: 10000);
            config.SsoAllowPassword = true;
        }, provider: provider, sqlite: true);
        var browser = server.Browser();
        // Another request saves "password off" while this login makes its hash.
        WhileTheLoginMakesItsHash(server, copy => copy.SsoAllowPassword = false);

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", OwnerLogin);

        login.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await server.StoredSecurityAsync()).SsoAllowPassword.Should().BeFalse("the login must not write the block back that it read at its start");
        await ShouldHaveNoSessionAsync(server, browser);
    }

    [Fact]
    public async Task A_save_that_lands_just_before_the_write_of_the_stronger_hash_wins()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            WithPassword(config, "owner", "correct horse", iterations: 10000);
            config.SsoAllowPassword = true;
        }, provider: provider, sqlite: true);
        var browser = server.Browser();
        var written = false;
        // The login has read the row again. Another request then saves "password off".
        server.BeforeSettingsRowUpdate = () =>
        {
            written = true;
            server.ChangeStoredSecurity(copy => copy.SsoAllowPassword = false);
        };

        using var login = await browser.SendAsync(HttpMethod.Post, "/api/login", OwnerLogin);

        written.Should().BeTrue("the login reached the write of the stronger hash");
        login.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        // The second look of the login makes the stronger hash again, now from the row as the save left it.
        (await server.StoredSecurityAsync()).SsoAllowPassword.Should().BeFalse("the write must not go over a row that changed after it was read");
        await ShouldHaveNoSessionAsync(server, browser);
    }

    // ---- What the login page may know before sign-in ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_auth_check_tells_the_login_page_the_button_name_and_the_password_flag_and_nothing_else(bool allowPassword)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            SsoTestServer.Oidc(provider)(config);
            config.SsoAllowPassword = allowPassword;
        }, provider: provider);

        using var check = await server.Browser().GetAsync("/api/auth/check");

        var state = JsonNode.Parse(await check.Content.ReadAsStringAsync())!.AsObject();
        state.Select(pair => pair.Key).Should().BeEquivalentTo("authenticated", "authMethod", "ssoProviderName", "ssoPasswordAllowed");
        state["authenticated"]!.GetValue<bool>().Should().BeFalse();
        state["authMethod"]!.GetValue<string>().Should().Be("sso");
        state["ssoProviderName"]!.GetValue<string>().Should().Be("Test ID");
        state["ssoPasswordAllowed"]!.GetValue<bool>().Should().Be(allowPassword);
    }

    [Fact]
    public async Task The_auth_check_says_so_when_it_cannot_read_the_sign_in_settings()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        // The check fails one time at its start, as a locked database makes it fail.
        var failed = false;
        server.OnLogLine = line =>
        {
            if (!failed && line.Contains("[AUTH CHECK] Starting auth check", StringComparison.Ordinal))
            {
                failed = true;
                throw new InvalidOperationException("The database is locked.");
            }
        };
        var browser = server.Browser();

        using var check = await browser.GetAsync("/api/auth/check");
        using var again = await browser.GetAsync("/api/auth/check");

        failed.Should().BeTrue();
        check.StatusCode.Should().Be(HttpStatusCode.OK);
        // "Not signed in" alone reads as the password method, and the login page of an
        // install with single sign-on only would then show a form that the server refuses.
        (await check.Content.ReadAsStringAsync()).Should().Be("{\"authenticated\":false,\"unavailable\":true}");
        JsonNode.Parse(await again.Content.ReadAsStringAsync())!["authMethod"]!.GetValue<string>().Should().Be("sso");
    }

    [Fact]
    public async Task The_auth_check_of_forms_is_as_before()
    {
        await using var server = await SsoTestServer.StartAsync(config =>
        {
            config.AuthenticationMethod = "Forms";
            config.AuthenticationRequired = "Enabled";
            WithPassword(config, "owner", "correct horse");
        });

        using var check = await server.Browser().GetAsync("/api/auth/check");

        (await check.Content.ReadAsStringAsync()).Should().Be("{\"authenticated\":false}");
    }

    [Theory]
    [InlineData("/api/auth/sso/start", true)]
    [InlineData("/api/auth/sso/callback", true)]
    [InlineData("/api/auth/sso/start/x", false)]
    [InlineData("/api/auth/sso/callbackx", false)]
    [InlineData("/api/auth/sso", false)]
    [InlineData("/api/auth/sso/", false)]
    [InlineData("/api/settings/sso/test", false)]
    [InlineData("/api/settings/sso/test/abc", false)]
    public void Only_the_two_exact_sign_in_paths_are_public(string path, bool expected)
    {
        Sportarr.Api.Middleware.DynamicAuthenticationMiddleware.IsPublicPath(path, "GET").Should().Be(expected);
    }

    private static string BindingOf(TestBrowser browser)
    {
        var header = browser.SetCookies.Last(c => c.StartsWith("SportarrSso=", StringComparison.Ordinal) && !c.Contains("01 Jan 1970", StringComparison.OrdinalIgnoreCase));
        return Uri.UnescapeDataString(header.Split(';')[0].Split('=', 2)[1]);
    }

    /// <summary>
    /// Stores a password the way the app does, so the password login can be tried.
    /// </summary>
    internal static void WithPassword(Config config, string username, string password, int iterations = 210000)
    {
        var (hash, salt) = HashOf(password, iterations);
        config.Username = username;
        config.PasswordSalt = salt;
        config.PasswordHash = hash;
        config.PasswordIterations = iterations;
    }

    private static (string Hash, string Salt) HashOf(string password, int iterations)
    {
        var salt = new byte[16];
        System.Security.Cryptography.RandomNumberGenerator.Fill(salt);
        var hash = Microsoft.AspNetCore.Cryptography.KeyDerivation.KeyDerivation.Pbkdf2(password, salt,
            Microsoft.AspNetCore.Cryptography.KeyDerivation.KeyDerivationPrf.HMACSHA512, iterations, 32);
        return (Convert.ToBase64String(hash), Convert.ToBase64String(salt));
    }
}

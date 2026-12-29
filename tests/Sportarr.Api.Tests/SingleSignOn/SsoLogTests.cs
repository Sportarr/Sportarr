using System.Net;
using System.Text.Json.Nodes;
using System.Web;
using FluentAssertions;
using Sportarr.Api.Helpers;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.SingleSignOn;

/// <summary>
/// Logs travel in support bundles and issue reports. The client secret, a
/// code or a token in one of them is a way into the person's Sportarr.
/// </summary>
public class SsoLogTests
{
    // ---- The rules of the log formatter, as a second guard ----

    [Theory]
    [InlineData("GET /api/auth/sso/callback?code=abc123&state=xyz", "abc123")]
    [InlineData("https://sportarr.test/api/auth/sso/callback?state=xyz&code=abc123", "abc123")]
    [InlineData("POST https://id.test/token?client_secret=s3cr3t-9&x=1", "s3cr3t-9")]
    [InlineData("grant_type=authorization_code&code=abc123&code_verifier=ver1f1er&client_secret=s3cr3t-9", "abc123")]
    [InlineData("grant_type=authorization_code&code=abc123&code_verifier=ver1f1er&client_secret=s3cr3t-9", "ver1f1er")]
    [InlineData("grant_type=authorization_code&code=abc123&code_verifier=ver1f1er&client_secret=s3cr3t-9", "s3cr3t-9")]
    [InlineData("client_secret=s3cr3t-9&grant_type=authorization_code", "s3cr3t-9")]
    [InlineData("code_verifier=ver1f1er", "ver1f1er")]
    [InlineData("https://sportarr.test/back?id_token=eyJhbGciOi.payload.signature", "eyJhbGciOi")]
    [InlineData("https://id.test/token?refresh_token=r3fr3sh", "r3fr3sh")]
    [InlineData("{\"access_token\":\"acc3ss\",\"token_type\":\"Bearer\"}", "acc3ss")]
    [InlineData("{\"id_token\":\"eyJhbGciOi.payload.signature\"}", "eyJhbGciOi")]
    [InlineData("{\"refresh_token\": \"r3fr3sh\"}", "r3fr3sh")]
    [InlineData("{\"client_secret\":\"s3cr3t-9\"}", "s3cr3t-9")]
    [InlineData("{\"clientSecret\":\"s3cr3t-9\",\"clientId\":\"sportarr\"}", "s3cr3t-9")]
    [InlineData("{\"code_verifier\":\"ver1f1er\"}", "ver1f1er")]
    [InlineData("<SsoClientSecret>plain</SsoClientSecret> clientSecret: s3cr3t-9", "s3cr3t-9")]
    public void The_log_formatter_masks_a_single_sign_on_value(string line, string secret)
    {
        LogSanitizer.Sanitize(line).Should().NotContain(secret);
    }

    [Theory]
    [InlineData("The decode=fast option is on")]
    [InlineData("https://example.test/list?zipcode=12345&errorcode=7")]
    [InlineData("Exit code 3, status code: 404")]
    [InlineData("https://id.test/authorize?response_type=code&code_challenge_method=S256")]
    [InlineData("{\"clientId\":\"sportarr\",\"state\":\"open\"}")]
    public void The_log_formatter_leaves_other_text_as_it_is(string line)
    {
        LogSanitizer.Sanitize(line).Should().Be(line);
    }

    [Theory]
    [InlineData("client_secret=s3cr3t-9&code_verifier=ver1f1er&id_token=tok3n&refresh_token=r3fr3sh&access_token=acc3ss", new[] { "s3cr3t-9", "ver1f1er", "tok3n", "r3fr3sh", "acc3ss" })]
    [InlineData("{\"client_secret\":\"s3cr3t-9\",\"id_token\":\"tok3n\",\"refresh_token\":\"r3fr3sh\",\"access_token\":\"acc3ss\",\"code_verifier\":\"ver1f1er\"}", new[] { "s3cr3t-9", "ver1f1er", "tok3n", "r3fr3sh", "acc3ss" })]
    [InlineData("{\"clientSecret\":\"s3cr3t-9\",\"clientId\":\"sportarr\"}", new[] { "s3cr3t-9" })]
    public void A_message_helper_masks_the_same_values(string text, string[] secrets)
    {
        var masked = SecretRedactor.Message(text);

        foreach (var secret in secrets)
        {
            masked.Should().NotContain(secret);
        }
    }

    // ---- What the app itself writes, before any mask ----

    private static void ShouldHoldNoSecret(SsoTestServer server, params string?[] more)
    {
        var secrets = new List<string?> { FakeProvider.ClientSecret, "fake-secret" };
        secrets.AddRange(server.Provider.Issued);
        secrets.AddRange(more);
        foreach (var request in server.Provider.Requests)
        {
            // The code verifier leaves the app only in the token request.
            secrets.Add(HttpUtility.ParseQueryString(request.Body)["code_verifier"]);
            secrets.Add(request.Authorization?.Split(' ').Last());
        }

        if (server.Provider.LastAuthorize is { } sent)
        {
            secrets.Add(sent.Parameters.GetValueOrDefault("state"));
            secrets.Add(sent.Parameters.GetValueOrDefault("nonce"));
        }

        var lines = server.Logs.ToList();
        lines.Should().NotBeEmpty();
        foreach (var secret in secrets.Where(s => !string.IsNullOrEmpty(s)).Distinct())
        {
            lines.Should().NotContain(line => line.Contains(secret!, StringComparison.Ordinal), $"no log line may hold {secret![..Math.Min(12, secret!.Length)]}...");
        }
    }

    private static string? BindingOf(TestBrowser browser) =>
        browser.SetCookies.Where(c => c.StartsWith("SportarrSso=", StringComparison.Ordinal))
            .Select(c => c.Split(';')[0].Split('=', 2)[1]).FirstOrDefault(v => v.Length > 0);

    [Fact]
    public async Task A_sign_in_writes_who_signed_in_and_no_secret_code_or_token()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        using var start = await browser.GetAsync("/api/auth/sso/start?returnUrl=%2Fleagues");
        using var done = await browser.GetAsync(provider.Authorize(start.Headers.Location!.ToString()).ToString());
        done.StatusCode.Should().Be(HttpStatusCode.OK);

        server.Logs.Should().Contain(line => line.Contains("[SSO] Jane Example signed in from 192.168.1.50"));
        ShouldHoldNoSecret(server, BindingOf(browser), browser.Cookie("SportarrAuth"));
    }

    [Fact]
    public async Task An_oauth2_sign_in_writes_no_secret_code_or_token()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.OAuth2(provider), provider: provider);
        var browser = server.Browser();
        using var start = await browser.GetAsync("/api/auth/sso/start");
        using var done = await browser.GetAsync(provider.Authorize(start.Headers.Location!.ToString()).ToString());
        done.StatusCode.Should().Be(HttpStatusCode.OK);

        ShouldHoldNoSecret(server, BindingOf(browser), browser.Cookie("SportarrAuth"));
    }

    public static TheoryData<string, Action<FakeProvider>> Failures() => new()
    {
        { "a wrong audience", p => p.EditClaims = c => c["aud"] = "other" },
        { "a wrong signature method", p => p.EditHeader = h => h["alg"] = "HS256" },
        { "a refused token request", p => p.EditTokenAnswer = a => { a.Clear(); a["error"] = "invalid_grant"; a["error_description"] = "code=abc was used"; } },
        { "an account that is not on the list", p => p.Account = new() { ["sub"] = "subject-mallory", ["name"] = "Mallory" } },
        { "a token answer that is no JSON", p => p.Intercept = r => r.RequestUri!.AbsolutePath == "/token" ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("access_token=leak-in-text-1&id_token=leak-in-text-2") } : null },
        { "a provider that goes down", p => p.Intercept = r => r.RequestUri!.AbsolutePath == "/token" ? throw new HttpRequestException("down") : null },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_refused_sign_in_writes_the_reason_and_no_secret_code_or_token(string what, Action<FakeProvider> breakIt)
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        using var start = await browser.GetAsync("/api/auth/sso/start");
        var back = provider.Authorize(start.Headers.Location!.ToString());
        breakIt(provider);

        using var done = await browser.GetAsync(back.ToString());

        done.StatusCode.Should().Be(HttpStatusCode.Redirect, what);
        server.Logs.Should().Contain(line => line.Contains("[SSO] A sign-in was refused:"));
        ShouldHoldNoSecret(server, BindingOf(browser), "leak-in-text-1", "leak-in-text-2");
    }

    [Fact]
    public async Task An_error_that_the_code_did_not_expect_ends_in_a_refusal_and_its_text_is_masked()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        using var start = await browser.GetAsync("/api/auth/sso/start");
        var back = provider.Authorize(start.Headers.Location!.ToString());
        provider.Intercept = request => request.RequestUri!.AbsolutePath == "/token"
            ? throw new InvalidOperationException("The handler broke at https://id.test/token?client_secret=leak-in-error-3")
            : null;

        using var done = await browser.GetAsync(back.ToString());

        done.StatusCode.Should().Be(HttpStatusCode.Redirect);
        done.Headers.Location!.ToString().Should().Be("https://sportarr.test/login?error=provider_answer");
        (await server.SessionsAsync()).Should().BeEmpty();
        server.Logs.Should().Contain(line => line.Contains("[SSO] A sign-in failed with InvalidOperationException"));
        ShouldHoldNoSecret(server, BindingOf(browser), "leak-in-error-3");
    }

    [Fact]
    public async Task A_request_that_fails_writes_its_first_cause_and_masks_a_secret_in_it()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        var browser = server.Browser();
        using var start = await browser.GetAsync("/api/auth/sso/start");
        var back = provider.Authorize(start.Headers.Location!.ToString());
        provider.Intercept = request => request.RequestUri!.AbsolutePath == "/token"
            ? throw new HttpRequestException("The request failed.", new IOException("No route to https://id.test/token?client_secret=leak-in-cause-6"))
            : null;

        using var done = await browser.GetAsync(back.ToString());

        done.Headers.Location!.ToString().Should().Be("https://sportarr.test/login?error=provider_unreachable");
        server.Logs.Should().Contain(line => line.Contains("[SSO] The request to https://id.test failed with IOException: No route to https://id.test/token?client_secret="));
        ShouldHoldNoSecret(server, BindingOf(browser), "leak-in-cause-6");
    }

    [Fact]
    public async Task A_configuration_that_cannot_be_read_writes_its_first_cause()
    {
        var provider = new FakeProvider { Unreachable = true };
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);

        using var start = await server.Browser().GetAsync("/api/auth/sso/start");

        start.Headers.Location!.ToString().Should().Be("https://sportarr.test/login?error=provider_unreachable");
        server.Logs.Should().Contain(line => line.Contains("[SSO] The request to https://id.test failed with HttpRequestException: Connection refused (id.test:443)"));
    }

    [Fact]
    public async Task A_label_from_the_provider_cannot_start_a_log_line_of_its_own()
    {
        var provider = new FakeProvider();
        await using var server = await SsoTestServer.StartAsync(SsoTestServer.Oidc(provider), provider: provider);
        provider.Account = new() { ["sub"] = "subject-jane", ["name"] = "Jane\r\n[AUTH] Login successful for user: owner" };
        var browser = server.Browser();
        using var start = await browser.GetAsync("/api/auth/sso/start");
        using var done = await browser.GetAsync(provider.Authorize(start.Headers.Location!.ToString()).ToString());
        done.StatusCode.Should().Be(HttpStatusCode.OK);

        var lines = server.Logs.ToList();
        lines.Should().Contain(line => line.Contains("[SSO] Jane [AUTH] Login successful for user: owner signed in from"));
        lines.Should().NotContain(line => line.Contains('\n') || line.Contains('\r'));
        (await server.SessionsAsync()).Single().Username.Should().Be("Jane [AUTH] Login successful for user: owner");
    }

    [Fact]
    public async Task A_test_and_a_save_write_no_secret_and_no_test_id()
    {
        await using var server = await SsoTestServer.StartAsync();
        var browser = server.Browser();
        var block = server.OidcBlock((server.Provider.Issuer, "subject-jane"));
        var (testId, _) = await server.RunTestAsync(block, browser);
        using var refused = await server.SaveAsync(security =>
        {
            security["authenticationMethod"] = "sso";
            var changed = block.DeepClone().AsObject();
            changed["clientSecret"] = "leak-in-save-4";
            changed["testId"] = testId;
            security["sso"] = changed;
        });
        using var saved = await server.SaveAsync(security =>
        {
            security["authenticationMethod"] = "sso";
            var same = block.DeepClone().AsObject();
            same["testId"] = testId;
            security["sso"] = same;
        });

        // The settings page asks for the result of the test, as it does every second and a half.
        (await server.GetJsonAsync($"/api/settings/sso/test?id={testId}"))["status"]!.GetValue<string>().Should().Be("passed");

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        server.Logs.Should().Contain(line => line.Contains("[SSO] The test sign-in passed for Jane Example"));
        server.Logs.Should().Contain(line => line.Contains("/api/settings/sso/test"), "the request log is on, so a path with the id in it would show");
        ShouldHoldNoSecret(server, BindingOf(browser), testId, "leak-in-save-4");
    }

    [Fact]
    public async Task A_failed_test_writes_the_reason_and_no_secret()
    {
        await using var server = await SsoTestServer.StartAsync();
        var block = server.OidcBlock();
        block["clientSecret"] = "leak-in-test-5";
        var browser = server.Browser();

        var (testId, page) = await server.RunTestAsync(block, browser);

        page.Should().Contain("The test sign-in failed.");
        server.Logs.Should().Contain(line => line.Contains("[SSO] A test sign-in was refused: The provider refused the token request (invalid_client)."));
        ShouldHoldNoSecret(server, BindingOf(browser), testId, "leak-in-test-5");
    }
}

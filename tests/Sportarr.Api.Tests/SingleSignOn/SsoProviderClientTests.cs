using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Sportarr.Api.Services;
using Sportarr.Api.Services.SingleSignOn;
using Sportarr.Api.Startup;

namespace Sportarr.Api.Tests.SingleSignOn;

/// <summary>
/// The app signs a person in on the word of the provider. Each test makes
/// the provider's answer wrong in one way, and the app must refuse it.
/// </summary>
public class SsoProviderClientTests
{
    private sealed class Harness : IDisposable
    {
        public FakeProvider Provider { get; } = new();
        private readonly ServiceProvider _services;

        public Harness()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSportarrSingleSignOn();
            Provider.AddTo(services);
            _services = services.BuildServiceProvider();
        }

        public SsoProviderClient Client => _services.GetRequiredService<SsoProviderClient>();

        public string? Verifier { get; private set; }
        public string? Nonce { get; private set; }
        public string? State { get; private set; }

        public async Task<SsoIdentity> SignInAsync(SsoProviderSettings settings, bool fresh = false,
            Func<Uri, string?>? issuerParameter = null, string? verifier = null)
        {
            State = SsoTokens.Random();
            Nonce = SsoTokens.Random();
            Verifier = SsoTokens.Random();
            var authorizeUrl = await Client.BuildAuthorizeUrlAsync(settings, State, Nonce, Verifier, freshSignIn: false, fresh, CancellationToken.None);
            var back = Provider.Authorize(authorizeUrl);
            var query = HttpUtility.ParseQueryString(back.Query);
            var issuer = issuerParameter != null ? issuerParameter(back) : query["iss"];
            return await Client.RedeemAsync(settings, query["code"]!, verifier ?? Verifier, Nonce, issuer, fresh, CancellationToken.None);
        }

        public int Count(string urlPart) => Provider.Requests.Count(r => r.Url.Contains(urlPart, StringComparison.Ordinal));

        public void Dispose() => _services.Dispose();
    }

    private static async Task<SsoException> RefusedAsync(Func<Task> act)
    {
        var thrown = await act.Should().ThrowAsync<SsoException>();
        return thrown.Which;
    }

    // ---- OpenID Connect, the good path ----

    [Fact]
    public async Task An_openid_connect_sign_in_gives_the_subject_and_a_label()
    {
        using var h = new Harness();

        var identity = await h.SignInAsync(h.Provider.OidcSettings());

        identity.Should().Be(new SsoIdentity("subject-jane", "Jane Example"));
    }

    [Fact]
    public async Task The_authorize_address_carries_the_parameters_of_the_code_flow_with_pkce()
    {
        using var h = new Harness();
        var settings = h.Provider.OidcSettings();

        var url = await h.Client.BuildAuthorizeUrlAsync(settings, "state-1", "nonce-1", "verifier-1", freshSignIn: false, freshConfiguration: false, CancellationToken.None);

        h.Provider.Authorize(url);
        var sent = h.Provider.LastAuthorize!;
        sent.Endpoint.Should().Be("https://id.test/authorize");
        sent.Parameters.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = FakeProvider.ClientId,
            ["redirect_uri"] = "https://sportarr.test/api/auth/sso/callback",
            ["scope"] = "openid profile email",
            ["state"] = "state-1",
            ["nonce"] = "nonce-1",
            ["code_challenge"] = SsoTokens.Challenge("verifier-1"),
            ["code_challenge_method"] = "S256",
        });
        url.Should().NotContain("verifier-1").And.NotContain(Uri.EscapeDataString(FakeProvider.ClientSecret));
    }

    [Fact]
    public async Task A_fresh_sign_in_asks_the_provider_for_the_account_again()
    {
        using var h = new Harness();

        var url = await h.Client.BuildAuthorizeUrlAsync(h.Provider.OidcSettings(), "s", "n", "v", freshSignIn: true, freshConfiguration: false, CancellationToken.None);

        h.Provider.Authorize(url);
        h.Provider.LastAuthorize!.Parameters["prompt"].Should().Be("login");
    }

    [Fact]
    public async Task The_token_request_uses_http_basic_with_the_encoded_id_and_secret()
    {
        using var h = new Harness();

        await h.SignInAsync(h.Provider.OidcSettings());

        var request = h.Provider.Requests.Single(r => r.Url == "https://id.test/token");
        var expected = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            $"{Uri.EscapeDataString(FakeProvider.ClientId)}:{Uri.EscapeDataString(FakeProvider.ClientSecret)}"));
        request.Method.Should().Be(HttpMethod.Post);
        request.Authorization.Should().Be($"Basic {expected}");
        request.Accept.Should().Contain("application/json");
        request.UserAgent.Should().StartWith("Sportarr/");
        var form = HttpUtility.ParseQueryString(request.Body);
        form.AllKeys.Should().BeEquivalentTo("grant_type", "code", "redirect_uri", "code_verifier");
        form["grant_type"].Should().Be("authorization_code");
        form["redirect_uri"].Should().Be("https://sportarr.test/api/auth/sso/callback");
        form["code_verifier"].Should().Be(h.Verifier);
    }

    [Fact]
    public async Task The_secret_goes_in_the_body_only_when_the_provider_takes_no_basic()
    {
        using var h = new Harness();
        h.Provider.TokenAuthMethods = ["client_secret_post"];

        await h.SignInAsync(h.Provider.OidcSettings());

        var request = h.Provider.Requests.Single(r => r.Url == "https://id.test/token");
        request.Authorization.Should().BeNull();
        var form = HttpUtility.ParseQueryString(request.Body);
        form["client_id"].Should().Be(FakeProvider.ClientId);
        form["client_secret"].Should().Be(FakeProvider.ClientSecret);
    }

    [Fact]
    public async Task Basic_is_used_when_the_provider_takes_both_ways()
    {
        using var h = new Harness();
        h.Provider.TokenAuthMethods = ["client_secret_post", "client_secret_basic"];

        await h.SignInAsync(h.Provider.OidcSettings());

        h.Provider.Requests.Single(r => r.Url == "https://id.test/token").Authorization.Should().StartWith("Basic ");
    }

    // ---- Discovery ----

    [Theory]
    [InlineData("https://id.test/application/o/sportarr/", "https://id.test/application/o/sportarr/.well-known/openid-configuration")]
    [InlineData("https://id.test/realms/home", "https://id.test/realms/home/.well-known/openid-configuration")]
    [InlineData("https://id.test", "https://id.test/.well-known/openid-configuration")]
    [InlineData("https://id.test/", "https://id.test/.well-known/openid-configuration")]
    public async Task The_configuration_is_read_from_the_issuer_with_no_slash_before_the_well_known_path(string issuer, string expectedAddress)
    {
        using var h = new Harness();
        h.Provider.Issuer = issuer;

        var identity = await h.SignInAsync(h.Provider.OidcSettings());

        identity.Subject.Should().Be("subject-jane");
        h.Provider.Requests.First().Url.Should().Be(expectedAddress);
    }

    [Theory]
    [InlineData("https://id.test/application/o/sportarr")]
    [InlineData("https://id.test/Application/o/sportarr/")]
    [InlineData("https://other.test/application/o/sportarr/")]
    public async Task A_provider_that_reports_another_issuer_is_refused_and_the_message_names_it(string reported)
    {
        using var h = new Harness();
        h.Provider.ReportedIssuer = reported;

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderAnswer);
        refused.Message.Should().Be($"The provider reports the issuer \"{reported}\". Enter exactly that as the issuer address.");
    }

    [Fact]
    public async Task A_provider_that_does_not_answer_is_reported_with_its_origin_only()
    {
        using var h = new Harness();
        h.Provider.Unreachable = true;

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderUnreachable);
        refused.Message.Should().Be("The provider's configuration could not be read from https://id.test. Check the issuer address.");
    }

    [Fact]
    public async Task A_provider_that_comes_back_is_asked_again_at_once()
    {
        using var h = new Harness();
        h.Provider.Unreachable = true;
        // More than one failure in a row. A wait that grows with each failure would show here.
        for (var i = 0; i < 4; i++)
        {
            await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));
        }

        h.Count("/.well-known/openid-configuration").Should().Be(4, "each sign-in asks the provider again");
        h.Provider.Unreachable = false;
        var identity = await h.SignInAsync(h.Provider.OidcSettings());

        identity.Subject.Should().Be("subject-jane", "a failed read is not kept");
    }

    [Fact]
    public async Task A_configuration_address_that_answers_with_an_error_is_reported()
    {
        using var h = new Harness();
        h.Provider.DiscoveryStatus = HttpStatusCode.NotFound;

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderUnreachable);
    }

    [Theory]
    [InlineData("token_endpoint", "http://8.8.8.8/token")]
    [InlineData("token_endpoint", "ftp://id.test/token")]
    [InlineData("authorization_endpoint", "javascript:alert(1)")]
    [InlineData("authorization_endpoint", "http://8.8.8.8/authorize")]
    [InlineData("jwks_uri", "http://8.8.8.8/jwks")]
    public async Task An_address_in_the_configuration_must_pass_the_same_rule_as_the_settings(string name, string address)
    {
        using var h = new Harness();
        h.Provider.DiscoveryExtra[name] = address;

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderAnswer);
        refused.Message.Should().Contain("cannot be used");
        h.Provider.Requests.Should().NotContain(r => r.Url.StartsWith("http://8.8.8.8", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("token_endpoint")]
    [InlineData("authorization_endpoint")]
    public async Task An_address_in_the_configuration_that_cannot_be_looked_up_reads_as_a_provider_that_does_not_answer(string name)
    {
        using var h = new Harness();
        // Plain http needs a look at the address of the host. No lookup finds a name under ".invalid".
        h.Provider.DiscoveryExtra[name] = "http://provider.invalid/address";

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        // A lookup that fails now says nothing about the answer of the provider.
        refused.Code.Should().Be(SsoException.ProviderUnreachable);
        refused.Message.Should().EndWith("cannot be used. It has a host name that Sportarr could not look up.");
    }

    [Fact]
    public async Task A_sign_in_reads_the_configuration_once_and_a_test_reads_it_each_time()
    {
        using var h = new Harness();
        var settings = h.Provider.OidcSettings();

        await h.SignInAsync(settings);
        await h.SignInAsync(settings);
        h.Count(".well-known").Should().Be(1);
        h.Count("/jwks").Should().Be(1);

        await h.SignInAsync(settings, fresh: true);
        h.Count(".well-known").Should().Be(3, "a test reads it for the start and for the return");
    }

    // ---- The ID token ----

    public static TheoryData<string, Action<Dictionary<string, object?>>, string> WrongClaims() => new()
    {
        { "issuer", c => c["iss"] = "https://other.test/", "its issuer is not the issuer in the settings" },
        { "issuer without the slash", c => c["iss"] = "https://id.test/application/o/sportarr", "its issuer is not the issuer in the settings" },
        { "audience", c => c["aud"] = "another-client", "it was issued to another client" },
        { "audience list without this client", c => c["aud"] = new[] { "a", "b" }, "it was issued to another client" },
        { "authorized party", c => c["azp"] = "another-client", "it was issued to another client" },
        { "expired", c => c["exp"] = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds(), "it has expired" },
        { "no expiry", c => c.Remove("exp"), "it has no expiry time" },
        { "not valid yet", c => { c["nbf"] = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds(); c["exp"] = DateTimeOffset.UtcNow.AddMinutes(20).ToUnixTimeSeconds(); }, "it is not valid yet" },
        { "valid from a time after its end", c => c["nbf"] = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds(), "its times do not fit together" },
        { "issued in the future", c => c["iat"] = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds(), "its issue time is missing or in the future" },
        { "no issue time", c => c.Remove("iat"), "its issue time is missing or in the future" },
        { "another nonce", c => c["nonce"] = "nonce-of-another-sign-in", "it does not belong to this sign-in" },
        { "no nonce", c => c.Remove("nonce"), "it does not belong to this sign-in" },
        { "no subject", c => c.Remove("sub"), "it names no account" },
        { "empty subject", c => c["sub"] = "", "it names no account" },
        { "subject too long", c => c["sub"] = new string('s', 256), "it names no account" },
        { "subject with a line break", c => c["sub"] = "a\nb", "it names no account" },
    };

    [Theory]
    [MemberData(nameof(WrongClaims))]
    public async Task An_id_token_with_a_wrong_claim_is_refused(string what, Action<Dictionary<string, object?>> edit, string reason)
    {
        using var h = new Harness();
        h.Provider.EditClaims = edit;

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderAnswer, what);
        refused.Message.Should().Be($"The ID token is not valid, because {reason}.");
        h.Count("/jwks").Should().Be(1, "only a wrong signature is a reason to read the keys again");
    }

    [Fact]
    public async Task A_token_inside_the_two_minutes_of_clock_difference_passes()
    {
        using var h = new Harness();
        h.Provider.EditClaims = c =>
        {
            c["exp"] = DateTimeOffset.UtcNow.AddSeconds(-60).ToUnixTimeSeconds();
            c["iat"] = DateTimeOffset.UtcNow.AddSeconds(60).ToUnixTimeSeconds();
        };

        (await h.SignInAsync(h.Provider.OidcSettings())).Subject.Should().Be("subject-jane");
    }

    [Fact]
    public async Task A_token_for_this_client_and_one_more_audience_passes_when_the_authorized_party_is_this_client()
    {
        using var h = new Harness();
        h.Provider.EditClaims = c =>
        {
            c["aud"] = new[] { FakeProvider.ClientId, "account" };
            c["azp"] = FakeProvider.ClientId;
        };

        (await h.SignInAsync(h.Provider.OidcSettings())).Subject.Should().Be("subject-jane");
    }

    [Fact]
    public async Task A_token_with_no_signature_is_refused()
    {
        using var h = new Harness();
        h.Provider.EditHeader = header => header["alg"] = "none";

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderAnswer);
    }

    [Fact]
    public async Task A_token_signed_with_the_public_key_as_a_shared_secret_is_refused()
    {
        using var h = new Harness();
        h.Provider.EditHeader = header => header["alg"] = "HS256";

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderAnswer);
    }

    [Fact]
    public async Task A_token_signed_with_a_shared_secret_is_refused_even_when_the_provider_publishes_that_secret_as_a_key()
    {
        // Without the list of allowed signature methods, this token would pass.
        using var h = new Harness();
        h.Provider.SharedKey = RandomNumberGenerator.GetBytes(48);
        h.Provider.EditHeader = header =>
        {
            header["alg"] = "HS256";
            header["kid"] = FakeProvider.SharedKeyId;
        };

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderAnswer);
    }

    [Fact]
    public async Task The_token_checks_refuse_a_shared_secret_signature_even_with_that_secret_among_the_keys()
    {
        // The library keeps a shared secret out of the provider's keys.
        // This test puts one there by hand. Only the list of allowed
        // signature methods then stands between the token and a pass.
        var provider = new FakeProvider { SharedKey = RandomNumberGenerator.GetBytes(48) };
        provider.EditHeader = header =>
        {
            header["alg"] = "HS256";
            header["kid"] = FakeProvider.SharedKeyId;
        };
        var keys = new[] { new SymmetricSecurityKey(provider.SharedKey) { KeyId = FakeProvider.SharedKeyId } };
        var parameters = SsoProviderClient.IdTokenParameters(provider.OidcSettings(), keys);

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(provider.IdToken("nonce-1"), parameters);

        result.IsValid.Should().BeFalse();

        // The same token passes when the list is taken away, so the list is what refused it.
        parameters.ValidAlgorithms = null;
        (await new JsonWebTokenHandler().ValidateTokenAsync(provider.IdToken("nonce-1"), parameters)).IsValid.Should().BeTrue();
    }

    [Fact]
    public void The_token_checks_ask_for_a_signature_an_expiry_the_issuer_and_this_client()
    {
        var settings = new FakeProvider().OidcSettings();

        var parameters = SsoProviderClient.IdTokenParameters(settings, []);

        parameters.RequireSignedTokens.Should().BeTrue();
        parameters.RequireExpirationTime.Should().BeTrue();
        parameters.ValidateLifetime.Should().BeTrue();
        parameters.ValidateIssuer.Should().BeTrue();
        parameters.ValidIssuer.Should().Be(settings.Issuer);
        parameters.ValidateAudience.Should().BeTrue();
        parameters.ValidAudience.Should().Be(FakeProvider.ClientId);
        parameters.ClockSkew.Should().Be(TimeSpan.FromMinutes(2));
        parameters.ValidAlgorithms.Should().BeEquivalentTo("RS256", "RS384", "RS512", "PS256", "PS384", "PS512", "ES256", "ES384", "ES512");
    }

    [Fact]
    public async Task A_token_signed_by_another_key_under_the_provider_key_id_is_refused()
    {
        using var h = new Harness();
        using var attacker = RSA.Create(2048);
        h.Provider.EditIdToken = token => Resign(h.Provider, token, attacker, keyId: null);

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderAnswer);
        refused.Message.Should().Be("The ID token is not valid, because its signature is wrong.");
    }

    [Theory]
    // With the key id of the provider, and with a key id of its own.
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_key_that_the_token_names_itself_is_not_used(bool ownKeyId)
    {
        using var h = new Harness();
        using var attacker = RSA.Create(2048);
        var attackerKey = attacker.ExportParameters(false);
        h.Provider.EditIdToken = token =>
        {
            var parts = token.Split('.');
            var header = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(System.Buffers.Text.Base64Url.DecodeFromChars(parts[0]))!
                .ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
            var claims = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(System.Buffers.Text.Base64Url.DecodeFromChars(parts[1]))!
                .ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
            if (ownKeyId) header["kid"] = "attacker-key";
            // The token brings the key that signed it, in three of the ways that the header knows.
            header["jwk"] = new Dictionary<string, object?>
            {
                ["kty"] = "RSA",
                ["use"] = "sig",
                ["alg"] = "RS256",
                ["kid"] = ownKeyId ? "attacker-key" : h.Provider.KeyId,
                ["n"] = System.Buffers.Text.Base64Url.EncodeToString(attackerKey.Modulus),
                ["e"] = System.Buffers.Text.Base64Url.EncodeToString(attackerKey.Exponent),
            };
            header["jku"] = "https://attacker.test/keys";
            header["x5u"] = "https://attacker.test/certificate";
            return h.Provider.Sign(header, claims, attacker);
        };

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderAnswer);
        refused.Message.Should().StartWith("The ID token is not valid, because its sign");
        h.Provider.Requests.Should().NotContain(request => request.Url.Contains("attacker.test", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_token_with_a_changed_claim_and_the_old_signature_is_refused()
    {
        using var h = new Harness();
        h.Provider.EditIdToken = token =>
        {
            var parts = token.Split('.');
            var claims = JsonSerializer.Deserialize<Dictionary<string, object?>>(System.Buffers.Text.Base64Url.DecodeFromChars(parts[1]))!;
            claims["sub"] = "subject-of-someone-else";
            return $"{parts[0]}.{System.Buffers.Text.Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(claims))}.{parts[2]}";
        };

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Message.Should().Be("The ID token is not valid, because its signature is wrong.");
    }

    [Fact]
    public async Task A_token_with_an_unknown_key_id_makes_one_more_read_of_the_keys_and_is_then_refused()
    {
        using var h = new Harness();
        var settings = h.Provider.OidcSettings();
        await h.SignInAsync(settings);
        var readsBefore = h.Count("/jwks");
        using var attacker = RSA.Create(2048);
        h.Provider.EditIdToken = token => Resign(h.Provider, token, attacker, keyId: "key-of-the-attacker");

        var refused = await RefusedAsync(() => h.SignInAsync(settings));

        refused.Code.Should().Be(SsoException.ProviderAnswer);
        h.Count("/jwks").Should().Be(readsBefore + 1);
    }

    [Fact]
    public async Task A_sign_in_works_after_the_provider_changed_its_keys()
    {
        using var h = new Harness();
        var settings = h.Provider.OidcSettings();
        await h.SignInAsync(settings);

        h.Provider.RotateKey();
        var identity = await h.SignInAsync(settings);

        identity.Subject.Should().Be("subject-jane");
        h.Count("/jwks").Should().Be(2);
        // The next sign-in reads the keys one more time at most, and then no more.
        await h.SignInAsync(settings);
        await h.SignInAsync(settings);
        h.Count("/jwks").Should().BeLessOrEqualTo(3);
    }

    [Fact]
    public async Task A_sign_in_works_after_the_provider_changed_its_key_and_kept_the_key_id()
    {
        using var h = new Harness();
        var settings = h.Provider.OidcSettings();
        await h.SignInAsync(settings);

        // The kept keys now fail the signature, and the key id gives no hint of the change.
        h.Provider.RotateKey(keepKeyId: true);
        var identity = await h.SignInAsync(settings);

        identity.Subject.Should().Be("subject-jane");
        h.Count("/jwks").Should().Be(2, "one more read of the keys before the refusal");
    }

    [Fact]
    public async Task A_wrong_signature_costs_one_more_read_of_the_keys_and_no_more()
    {
        using var h = new Harness();
        using var attacker = RSA.Create(2048);
        var settings = h.Provider.OidcSettings();
        await h.SignInAsync(settings);
        h.Provider.EditIdToken = token => Resign(h.Provider, token, attacker, keyId: null);

        await RefusedAsync(() => h.SignInAsync(settings));

        h.Count("/jwks").Should().Be(2);
    }

    [Fact]
    public async Task A_test_sign_in_with_a_wrong_signature_reads_the_keys_no_more_than_a_good_one()
    {
        using var good = new Harness();
        await good.SignInAsync(good.Provider.OidcSettings(), fresh: true);
        using var h = new Harness();
        using var attacker = RSA.Create(2048);
        h.Provider.EditIdToken = token => Resign(h.Provider, token, attacker, keyId: null);

        await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings(), fresh: true));

        h.Count("/jwks").Should().Be(good.Count("/jwks"), "a test sign-in has just read the keys");
    }

    [Fact]
    public async Task A_sign_in_works_again_as_soon_as_the_provider_answers_again()
    {
        using var h = new Harness();
        var settings = h.Provider.OidcSettings();
        h.Provider.Unreachable = true;
        await RefusedAsync(() => h.SignInAsync(settings));

        h.Provider.Unreachable = false;

        (await h.SignInAsync(settings)).Subject.Should().Be("subject-jane");
    }

    [Theory]
    [InlineData("garbage", "The ID token could not be read.")]
    [InlineData("a.b.c", "The ID token could not be read.")]
    [InlineData("", "The provider's token answer holds no ID token.")]
    public async Task Text_that_is_no_token_is_refused(string idToken, string reason)
    {
        using var h = new Harness();
        h.Provider.EditTokenAnswer = answer => answer["id_token"] = idToken;

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderAnswer);
        refused.Message.Should().Be(reason);
    }

    [Fact]
    public async Task A_token_answer_with_no_id_token_is_refused()
    {
        using var h = new Harness();
        h.Provider.EditTokenAnswer = answer => answer.Remove("id_token");

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Message.Should().Be("The provider's token answer holds no ID token.");
    }

    // ---- The issuer in the sign-in answer (RFC 9207) ----

    [Fact]
    public async Task A_provider_that_names_its_issuer_in_the_answer_passes_with_the_right_one()
    {
        using var h = new Harness();
        h.Provider.IssParameterSupported = true;

        (await h.SignInAsync(h.Provider.OidcSettings())).Subject.Should().Be("subject-jane");
    }

    [Fact]
    public async Task An_answer_with_no_issuer_is_refused_when_the_provider_always_names_it()
    {
        using var h = new Harness();
        h.Provider.IssParameterSupported = true;

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings(), issuerParameter: _ => null));

        refused.Message.Should().Be("The sign-in answer does not name its issuer, and this provider always names it.");
        h.Count("/token").Should().Be(0, "the code is not sent anywhere after a wrong answer");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_that_names_another_issuer_is_refused(bool providerSaysItNamesTheIssuer)
    {
        using var h = new Harness();
        h.Provider.IssParameterSupported = providerSaysItNamesTheIssuer;

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings(), issuerParameter: _ => "https://other.test/"));

        refused.Message.Should().Be("The sign-in answer names another issuer than the one in the settings.");
        h.Count("/token").Should().Be(0);
    }

    // ---- The token request ----

    [Fact]
    public async Task A_wrong_code_verifier_is_refused_by_the_provider_and_the_refusal_is_reported()
    {
        using var h = new Harness();

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings(), verifier: SsoTokens.Random()));

        refused.Code.Should().Be(SsoException.ProviderRefused);
        refused.Message.Should().Be("The provider refused the token request (invalid_grant).");
    }

    [Fact]
    public async Task A_wrong_client_secret_is_reported_with_the_provider_code_and_without_the_secret()
    {
        using var h = new Harness();
        var settings = h.Provider.OidcSettings() with { ClientSecret = "wrong-secret-91x" };

        var refused = await RefusedAsync(() => h.SignInAsync(settings));

        refused.Message.Should().Be("The provider refused the token request (invalid_client). Check the client ID and the client secret.");
        refused.ToString().Should().NotContain("wrong-secret-91x");
    }

    [Fact]
    public async Task A_client_that_may_not_ask_for_a_token_gets_a_hint_for_both_causes()
    {
        // A real provider answered a wrong client secret with this code.
        using var h = new Harness();
        h.Provider.EditTokenAnswer = answer =>
        {
            answer.Clear();
            answer["error"] = "unauthorized_client";
            answer["error_description"] = "Invalid client or Invalid client credentials";
        };

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderRefused);
        refused.Message.Should().Be("The provider refused the token request (unauthorized_client). Check the client ID and the client secret. " +
            "Check also that the provider lets this client use the authorization code flow.");
    }

    [Fact]
    public async Task An_error_with_status_200_is_a_refusal()
    {
        using var h = new Harness();
        h.Provider.EditTokenAnswer = answer =>
        {
            answer.Clear();
            answer["error"] = "bad_verification_code";
            answer["error_description"] = "The code passed is incorrect or expired.";
        };

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderRefused);
        refused.Message.Should().Be("The provider refused the token request (bad_verification_code).");
    }

    [Fact]
    public async Task An_error_code_from_the_provider_is_cut_down_to_code_characters()
    {
        using var h = new Harness();
        h.Provider.EditTokenAnswer = answer =>
        {
            answer.Clear();
            answer["error"] = "bad code\n[AUTH] forged line <script>" + new string('x', 200);
        };

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Message.Should().NotContain("\n").And.NotContain("<").And.NotContain(" forged");
        refused.Message.Length.Should().BeLessThan(120);
    }

    [Theory]
    [InlineData("<html>Sign in</html>", "text/html")]
    [InlineData("[1,2,3]", "application/json")]
    [InlineData("\"text\"", "application/json")]
    [InlineData("", "application/json")]
    public async Task A_token_answer_that_is_no_json_object_is_refused(string body, string type)
    {
        using var h = new Harness();
        h.Provider.Intercept = request => request.RequestUri!.AbsolutePath == "/token"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) }
            : null;

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderAnswer);
        refused.Message.Should().Be("The answer from https://id.test is not a JSON object (status 200).");
    }

    [Fact]
    public async Task A_redirect_from_the_token_address_is_not_followed()
    {
        using var h = new Harness();
        h.Provider.Intercept = request =>
        {
            if (request.RequestUri!.AbsolutePath != "/token") return null;
            var redirect = new HttpResponseMessage(HttpStatusCode.Found) { Content = new StringContent("") };
            redirect.Headers.Location = new Uri("https://elsewhere.test/token");
            return redirect;
        };

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Message.Should().Be("The answer from https://id.test is not a JSON object (status 302).");
        h.Provider.Requests.Should().NotContain(request => request.Url.Contains("elsewhere.test", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/token")]
    [InlineData("/application/o/sportarr/.well-known/openid-configuration")]
    public async Task An_answer_of_more_than_one_megabyte_is_not_read(string path)
    {
        using var h = new Harness();
        h.Provider.Intercept = request => request.RequestUri!.AbsolutePath == path
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"padding\":\"" + new string('x', 1024 * 1024) + "\"}", Encoding.UTF8, "application/json") }
            : null;

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderUnreachable);
    }

    [Fact]
    public async Task A_token_address_that_does_not_answer_is_reported_with_its_origin()
    {
        using var h = new Harness();
        h.Provider.Intercept = request => request.RequestUri!.AbsolutePath == "/token"
            ? throw new HttpRequestException("No route to host (id.test:443)")
            : null;

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderUnreachable);
        refused.Message.Should().Be("The provider did not answer at https://id.test.");
    }

    // ---- A certificate that does not pass the check ----

    private const string SecureConnectionFailed =
        "The secure connection to https://id.test failed. If the provider has a certificate that this computer does not trust, see Certificate Validation in the advanced settings.";

    // What the HTTP client throws when the certificate check fails.
    private static HttpRequestException CertificateFailure() => new(
        "The SSL connection could not be established, see inner exception.",
        new AuthenticationException("The remote certificate is invalid according to the validation procedure: RemoteCertificateChainErrors"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_secure_connection_to_the_configuration_address_names_certificate_validation(bool fresh)
    {
        using var h = new Harness();
        h.Provider.Intercept = _ => throw CertificateFailure();

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings(), fresh));

        refused.Code.Should().Be(SsoException.ProviderUnreachable);
        refused.Message.Should().Be(SecureConnectionFailed);
    }

    [Fact]
    public async Task A_failed_secure_connection_to_the_token_address_names_certificate_validation()
    {
        using var h = new Harness();
        h.Provider.Intercept = request => request.RequestUri!.AbsolutePath == "/token" ? throw CertificateFailure() : null;

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OidcSettings()));

        refused.Code.Should().Be(SsoException.ProviderUnreachable);
        refused.Message.Should().Be(SecureConnectionFailed);
    }

    [Fact]
    public async Task A_failed_secure_connection_to_an_oauth2_address_names_certificate_validation()
    {
        using var h = new Harness();
        h.Provider.Intercept = request => request.RequestUri!.AbsolutePath == "/oauth/user" ? throw CertificateFailure() : null;

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OAuth2Settings()));

        refused.Code.Should().Be(SsoException.ProviderUnreachable);
        refused.Message.Should().Be(SecureConnectionFailed);
    }

    // ---- The label ----

    public static TheoryData<Dictionary<string, object?>, string> Labels() => new()
    {
        { new() { ["sub"] = "s1", ["name"] = "Jane Example", ["preferred_username"] = "jane", ["email"] = "jane@example.test" }, "Jane Example" },
        { new() { ["sub"] = "s1", ["preferred_username"] = "jane", ["email"] = "jane@example.test" }, "jane" },
        { new() { ["sub"] = "s1", ["name"] = "  ", ["email"] = "jane@example.test" }, "jane@example.test" },
        { new() { ["sub"] = "s1", ["name"] = "Jane\r\n[AUTH] forged\tline" }, "Jane [AUTH] forged line" },
        { new() { ["sub"] = "s1", ["name"] = "<img src=x onerror=alert(1)>" }, "<img src=x onerror=alert(1)>" },
        { new() { ["sub"] = "s1", ["name"] = new string('n', 300) }, new string('n', 100) },
        // The cut does not go through a character pair. The file with the settings could not hold half of one.
        { new() { ["sub"] = "s1", ["name"] = new string('n', 99) + "\U0001F600" + "tail" }, new string('n', 99) },
        { new() { ["sub"] = "s1", ["name"] = new string('n', 98) + "\U0001F600" + "tail" }, new string('n', 98) + "\U0001F600" },
    };

    [Fact]
    public async Task A_label_with_a_character_that_the_settings_file_cannot_hold_gets_a_space_for_it()
    {
        using var h = new Harness();
        h.Provider.Account = new() { ["sub"] = "s1", ["name"] = "Jane" + '\uFFFE' + "Example" + '\uFFFF' };

        var identity = await h.SignInAsync(h.Provider.OidcSettings());

        identity.Label.Should().Be("Jane Example");
        SsoSettingsRules.IsStorableText(identity.Label).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(Labels))]
    public async Task The_label_is_the_first_name_claim_as_short_plain_text(Dictionary<string, object?> account, string expected)
    {
        using var h = new Harness();
        h.Provider.Account = account;

        var identity = await h.SignInAsync(h.Provider.OidcSettings());

        identity.Should().Be(new SsoIdentity("s1", expected));
    }

    [Fact]
    public async Task With_no_name_in_the_token_the_label_comes_from_the_user_info_of_the_same_subject()
    {
        using var h = new Harness();
        h.Provider.Account = new() { ["sub"] = "s1" };
        h.Provider.UserInfoBody = _ => """{"sub":"s1","preferred_username":"jane-from-user-info"}""";

        var identity = await h.SignInAsync(h.Provider.OidcSettings());

        identity.Should().Be(new SsoIdentity("s1", "jane-from-user-info"));
        var request = h.Provider.Requests.Single(r => r.Url == "https://id.test/userinfo");
        request.Authorization.Should().StartWith("Bearer access-");
    }

    [Theory]
    [InlineData("""{"sub":"someone-else","name":"Mallory"}""")]
    [InlineData("""{"name":"No subject"}""")]
    [InlineData("not json")]
    public async Task A_user_info_answer_about_another_subject_is_not_used_and_the_sign_in_stands(string userInfo)
    {
        using var h = new Harness();
        h.Provider.Account = new() { ["sub"] = "s1" };
        h.Provider.UserInfoBody = _ => userInfo;

        var identity = await h.SignInAsync(h.Provider.OidcSettings());

        identity.Should().Be(new SsoIdentity("s1", "s1"));
    }

    // ---- OAuth2 ----

    [Fact]
    public async Task An_oauth2_sign_in_gives_the_id_field_as_plain_digits_and_the_login_as_label()
    {
        using var h = new Harness();

        var identity = await h.SignInAsync(h.Provider.OAuth2Settings());

        identity.Should().Be(new SsoIdentity("583231", "octocat"));
    }

    [Fact]
    public async Task The_oauth2_requests_follow_the_form_that_the_design_names()
    {
        using var h = new Harness();

        await h.SignInAsync(h.Provider.OAuth2Settings());

        var sent = h.Provider.LastAuthorize!;
        sent.Endpoint.Should().Be("https://id.test/oauth/authorize");
        sent.Parameters.Keys.Should().BeEquivalentTo("response_type", "client_id", "redirect_uri", "scope", "state", "code_challenge", "code_challenge_method");
        sent.Parameters["scope"].Should().Be("read:user");

        var token = h.Provider.Requests.Single(r => r.Url == "https://id.test/oauth/token");
        token.Authorization.Should().BeNull();
        token.Accept.Should().Contain("application/json");
        token.UserAgent.Should().StartWith("Sportarr/");
        var form = HttpUtility.ParseQueryString(token.Body);
        form["client_id"].Should().Be(FakeProvider.ClientId);
        form["client_secret"].Should().Be(FakeProvider.ClientSecret);
        form["code_verifier"].Should().Be(h.Verifier);
        form["grant_type"].Should().Be("authorization_code");

        var user = h.Provider.Requests.Single(r => r.Url == "https://id.test/oauth/user");
        user.Method.Should().Be(HttpMethod.Get);
        user.Authorization.Should().StartWith("Bearer access-");
        user.UserAgent.Should().StartWith("Sportarr/");
        h.Count(".well-known").Should().Be(0);
    }

    [Fact]
    public async Task An_oauth2_authorize_address_with_no_scopes_and_with_a_query_of_its_own_stays_whole()
    {
        using var h = new Harness();
        var settings = h.Provider.OAuth2Settings() with { Scopes = "", AuthorizeUrl = "https://id.test/oauth/authorize?tenant=home" };

        var url = await h.Client.BuildAuthorizeUrlAsync(settings, "s", "n", "v", freshSignIn: true, freshConfiguration: false, CancellationToken.None);

        url.Should().StartWith("https://id.test/oauth/authorize?tenant=home&");
        var query = HttpUtility.ParseQueryString(new Uri(url).Query);
        query["scope"].Should().BeNull();
        query["nonce"].Should().BeNull();
        query["prompt"].Should().BeNull("OAuth2 has no standard way to ask for a fresh sign-in");
    }

    [Fact]
    public async Task A_200_answer_with_no_access_token_is_a_refusal()
    {
        using var h = new Harness();
        h.Provider.EditTokenAnswer = answer => answer.Remove("access_token");

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OAuth2Settings()));

        refused.Code.Should().Be(SsoException.ProviderRefused);
        refused.Message.Should().Be("The provider's token answer holds no access token.");
        h.Count("/oauth/user").Should().Be(0);
    }

    [Fact]
    public async Task A_token_answer_as_form_text_is_refused()
    {
        using var h = new Harness();
        h.Provider.OAuthAnswersWithFormText = true;

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OAuth2Settings()));

        refused.Code.Should().Be(SsoException.ProviderAnswer);
    }

    [Fact]
    public async Task A_refused_user_info_request_is_reported()
    {
        using var h = new Harness();
        h.Provider.Intercept = request => request.RequestUri!.AbsolutePath == "/oauth/user"
            ? FakeProvider.Json(HttpStatusCode.Forbidden, new { message = "Resource not accessible" })
            : null;

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OAuth2Settings()));

        refused.Code.Should().Be(SsoException.ProviderRefused);
        refused.Message.Should().Be("The provider refused the user info request (status 403).");
    }

    [Theory]
    [InlineData("""{"id":"abc-123"}""", "abc-123")]
    [InlineData("""{"id":583231}""", "583231")]
    [InlineData("""{"id":12345678901234567890}""", "12345678901234567890")]
    [InlineData("""{"id":-5}""", "-5")]
    [InlineData("""{"id":0}""", "0")]
    public void A_text_or_whole_number_id_is_read_as_it_is_written(string json, string expected)
    {
        using var document = JsonDocument.Parse(json);

        SsoProviderClient.ReadSubject(document.RootElement, "id").Should().Be(expected);
    }

    [Theory]
    [InlineData("""{"id":1.5}""")]
    [InlineData("""{"id":1e3}""")]
    [InlineData("""{"id":1.0}""")]
    [InlineData("""{"id":true}""")]
    [InlineData("""{"id":null}""")]
    [InlineData("""{"id":{"value":1}}""")]
    [InlineData("""{"id":[1]}""")]
    [InlineData("""{"id":""}""")]
    [InlineData("""{"id":"  "}""")]
    [InlineData("""{"id":"a\nb"}""")]
    // The file with the settings cannot hold this character.
    [InlineData("""{"id":"a\uFFFEb"}""")]
    [InlineData("""{"ID":7}""")]
    [InlineData("""{"login":"octocat"}""")]
    [InlineData("""[{"id":7}]""")]
    public void Any_other_id_value_gives_no_subject(string json)
    {
        using var document = JsonDocument.Parse(json);

        SsoProviderClient.ReadSubject(document.RootElement, "id").Should().BeNull();
    }

    [Fact]
    public void An_id_longer_than_255_characters_gives_no_subject()
    {
        using var fits = JsonDocument.Parse($$"""{"id":"{{new string('a', 255)}}"}""");
        using var tooLong = JsonDocument.Parse($$"""{"id":"{{new string('a', 256)}}"}""");

        SsoProviderClient.ReadSubject(fits.RootElement, "id").Should().HaveLength(255);
        SsoProviderClient.ReadSubject(tooLong.RootElement, "id").Should().BeNull();
    }

    [Fact]
    public async Task An_oauth2_account_with_no_usable_id_is_refused()
    {
        using var h = new Harness();
        h.Provider.OAuthUser = new() { ["login"] = "octocat" };

        var refused = await RefusedAsync(() => h.SignInAsync(h.Provider.OAuth2Settings()));

        refused.Message.Should().Be("The user info answer holds no usable \"id\" field.");
    }

    [Theory]
    [InlineData("""{"id":1,"login":"octocat","name":"The Octocat","email":"o@example.test"}""", "octocat")]
    [InlineData("""{"id":1,"name":"The Octocat","email":"o@example.test"}""", "The Octocat")]
    [InlineData("""{"id":1,"email":"o@example.test"}""", "o@example.test")]
    [InlineData("""{"id":1}""", "1")]
    public async Task The_oauth2_label_is_the_login_the_name_the_email_or_the_id(string user, string expected)
    {
        using var h = new Harness();
        h.Provider.UserInfoBody = _ => user;

        (await h.SignInAsync(h.Provider.OAuth2Settings())).Label.Should().Be(expected);
    }

    // ---- The HTTP clients ----

    [Theory]
    [InlineData("Enabled", "SingleSignOn.enabled")]
    [InlineData("disabledforlocaladdresses", "SingleSignOn.disabledforlocaladdresses")]
    [InlineData(" DISABLED ", "SingleSignOn.disabled")]
    [InlineData("", "SingleSignOn.enabled")]
    [InlineData(null, "SingleSignOn.enabled")]
    [InlineData("off", "SingleSignOn.enabled")]
    public void Each_certificate_mode_has_its_client_and_an_unknown_mode_gets_the_strict_one(string? mode, string expected)
    {
        SsoProviderClient.ClientName(mode).Should().Be(expected);
    }

    [Fact]
    public async Task A_sign_in_uses_the_client_of_its_own_certificate_mode()
    {
        // Only the client for "disabled" reaches the provider here.
        var provider = new FakeProvider();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSportarrSingleSignOn();
        provider.AddTo(services);
        foreach (var mode in new[] { "enabled", "disabledforlocaladdresses" })
        {
            services.AddHttpClient(SsoProviderClient.ClientName(mode))
                .ConfigurePrimaryHttpMessageHandler(() => new FailingHandler());
        }

        await using var built = services.BuildServiceProvider();
        var client = built.GetRequiredService<SsoProviderClient>();

        async Task<SsoIdentity> SignInAsync(string mode)
        {
            var settings = provider.OidcSettings() with { CertificateValidation = mode };
            var verifier = SsoTokens.Random();
            var url = await client.BuildAuthorizeUrlAsync(settings, "s", "n", verifier, false, true, CancellationToken.None);
            var code = HttpUtility.ParseQueryString(provider.Authorize(url).Query)["code"]!;
            return await client.RedeemAsync(settings, code, verifier, "n", null, true, CancellationToken.None);
        }

        (await SignInAsync("disabled")).Subject.Should().Be("subject-jane");
        (await RefusedAsync(() => SignInAsync("enabled"))).Code.Should().Be(SsoException.ProviderUnreachable);
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("The certificate is not trusted.");
    }

    [Fact]
    public void The_clients_follow_no_redirect_and_have_the_time_and_size_limits()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSportarrSingleSignOn();
        using var built = services.BuildServiceProvider();

        foreach (var mode in SsoProviderClient.CertificateModes)
        {
            var name = SsoProviderClient.ClientName(mode);
            var client = built.GetRequiredService<IHttpClientFactory>().CreateClient(name);
            client.Timeout.Should().Be(TimeSpan.FromSeconds(10));
            client.MaxResponseContentBufferSize.Should().Be(1024 * 1024);
            client.DefaultRequestHeaders.UserAgent.ToString().Should().StartWith("Sportarr/");

            HttpMessageHandler? handler = built.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name);
            while (handler is DelegatingHandler delegating)
            {
                handler = delegating.InnerHandler;
            }

            var sockets = handler.Should().BeOfType<SocketsHttpHandler>().Subject;
            sockets.AllowAutoRedirect.Should().BeFalse();
            sockets.ConnectTimeout.Should().Be(TimeSpan.FromSeconds(10));
            // The mode in the name of the client decides, not the saved setting.
            var certificateCheck = sockets.SslOptions.RemoteCertificateValidationCallback;
            certificateCheck.Should().NotBeNull();
            certificateCheck!(new object(), null, null, SslPolicyErrors.RemoteCertificateChainErrors).Should().Be(mode == "disabled", mode);
            certificateCheck(new object(), null, null, SslPolicyErrors.None).Should().BeTrue();
        }
    }

    [Theory]
    [InlineData("enabled", false)]
    [InlineData("disabledforlocaladdresses", false)]
    [InlineData("disabled", true)]
    public void A_fixed_mode_decides_whether_a_bad_certificate_passes(string mode, bool accepted)
    {
        var policy = CertificateValidationPolicy.ForMode(mode);

        policy.Accept(new object(), SslPolicyErrors.RemoteCertificateNameMismatch).Should().Be(accepted);
        policy.Accept(new object(), SslPolicyErrors.None).Should().BeTrue();
    }

    private static string Resign(FakeProvider provider, string token, RSA key, string? keyId)
    {
        var parts = token.Split('.');
        var header = JsonSerializer.Deserialize<Dictionary<string, object?>>(System.Buffers.Text.Base64Url.DecodeFromChars(parts[0]))!
            .ToDictionary(pair => pair.Key, pair => (object?)pair.Value?.ToString());
        if (keyId != null) header["kid"] = keyId;
        var claims = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(System.Buffers.Text.Base64Url.DecodeFromChars(parts[1]))!
            .ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
        return provider.Sign(header, claims, key);
    }
}

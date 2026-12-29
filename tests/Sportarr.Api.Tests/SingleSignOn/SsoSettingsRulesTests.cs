using System.Net;
using System.Xml.Serialization;
using FluentAssertions;
using Sportarr.Api.Models;
using Sportarr.Api.Services.SingleSignOn;

namespace Sportarr.Api.Tests.SingleSignOn;

/// <summary>
/// The client secret and the tokens travel to the provider addresses, and
/// the provider sends the browser back to the app address. A wrong value in
/// either place breaks the sign-in or sends a secret to the wrong place.
/// </summary>
public class SsoSettingsRulesTests
{
    private static readonly SsoSettingsRules.HostResolver HomeNetwork = (host, _) => Task.FromResult(host switch
    {
        "auth.lan" => new[] { IPAddress.Parse("192.168.1.20") },
        "mixed.example" => new[] { IPAddress.Parse("192.168.1.20"), IPAddress.Parse("8.8.8.8") },
        "public.example" => new[] { IPAddress.Parse("8.8.8.8") },
        "empty.example" => Array.Empty<IPAddress>(),
        _ => throw new System.Net.Sockets.SocketException(),
    });

    private static SsoProviderSettings Oidc(string issuer = "https://auth.example.com/application/o/sportarr/") => new SsoProviderSettings
    {
        ProviderType = "oidc",
        Issuer = issuer,
        ClientId = "sportarr",
        ClientSecret = "s3cret",
        AppUrl = "https://sportarr.example.com",
    }.Normalized();

    private static SsoProviderSettings OAuth2() => new SsoProviderSettings
    {
        ProviderType = "oauth2",
        AuthorizeUrl = "https://github.com/login/oauth/authorize",
        TokenUrl = "https://github.com/login/oauth/access_token",
        UserInfoUrl = "https://api.github.com/user",
        IdField = "id",
        Scopes = "read:user",
        ClientId = "sportarr",
        ClientSecret = "s3cret",
        AppUrl = "https://sportarr.example.com",
    }.Normalized();

    [Fact]
    public async Task Good_values_of_both_provider_types_pass()
    {
        (await SsoSettingsRules.CheckAsync(Oidc(), "", HomeNetwork)).Should().BeNull();
        (await SsoSettingsRules.CheckAsync(OAuth2(), "", HomeNetwork)).Should().BeNull();
    }

    [Theory]
    [InlineData("saml")]
    [InlineData("")]
    public async Task Another_provider_type_is_refused(string type)
    {
        var error = await SsoSettingsRules.CheckAsync(Oidc() with { ProviderType = type }, "", HomeNetwork);

        error.Should().Be("Provider type must be OpenID Connect or OAuth2.");
    }

    [Fact]
    public async Task The_client_id_and_the_secret_are_required()
    {
        (await SsoSettingsRules.CheckAsync(Oidc() with { ClientId = "" }, "", HomeNetwork)).Should().Be("Client ID is required.");
        (await SsoSettingsRules.CheckAsync(Oidc() with { ClientSecret = "" }, "", HomeNetwork)).Should().Be("Client secret is required.");
    }

    [Theory]
    [InlineData("http://127.0.0.1:9000/issuer")]
    [InlineData("http://[::1]:9000/issuer")]
    [InlineData("http://localhost:9000/issuer")]
    [InlineData("http://192.168.1.20:9000")]
    [InlineData("http://10.0.0.7")]
    [InlineData("http://auth.lan:9000/application/o/sportarr/")]
    public async Task Plain_http_passes_for_a_provider_on_the_own_network(string issuer)
    {
        (await SsoSettingsRules.CheckAsync(Oidc(issuer), "", HomeNetwork)).Should().BeNull();
    }

    [Theory]
    [InlineData("http://8.8.8.8/issuer")]
    [InlineData("http://public.example/issuer")]
    // One public address is enough. The name could lead there.
    [InlineData("http://mixed.example/issuer")]
    // A name that resolves to no address cannot be shown to be on the own network.
    [InlineData("http://empty.example/issuer")]
    public async Task Plain_http_is_refused_for_a_provider_on_the_internet(string issuer)
    {
        var error = await SsoSettingsRules.CheckAsync(Oidc(issuer), "", HomeNetwork);

        error.Should().Be("Issuer address must start with https://. Plain http works only for a provider on your own network.");
    }

    [Theory]
    [InlineData("", "Issuer address is required.")]
    [InlineData("auth.example.com", "Issuer address must be a full address that starts with https://.")]
    [InlineData("ftp://auth.example.com", "Issuer address must be a full address that starts with https://.")]
    [InlineData("javascript:alert(1)", "Issuer address must be a full address that starts with https://.")]
    [InlineData("https://user:pass@auth.example.com", "Issuer address must not hold a username or a password.")]
    [InlineData("https://auth.example.com/#x", "Issuer address must not hold a # part.")]
    [InlineData("https://auth.example.com/?tenant=1", "Issuer address must not hold a ? part.")]
    public async Task A_bad_issuer_address_is_refused(string issuer, string expected)
    {
        (await SsoSettingsRules.CheckAsync(Oidc(issuer), "", HomeNetwork)).Should().Be(expected);
    }

    [Fact]
    public async Task Each_oauth2_address_is_checked_and_may_hold_a_query()
    {
        (await SsoSettingsRules.CheckAsync(OAuth2() with { AuthorizeUrl = "https://id.example/authorize?p=policy" }, "", HomeNetwork)).Should().BeNull();
        (await SsoSettingsRules.CheckAsync(OAuth2() with { AuthorizeUrl = "" }, "", HomeNetwork)).Should().Be("Authorize address is required.");
        (await SsoSettingsRules.CheckAsync(OAuth2() with { TokenUrl = "http://8.8.8.8/token" }, "", HomeNetwork))
            .Should().Be("Token address must start with https://. Plain http works only for a provider on your own network.");
        (await SsoSettingsRules.CheckAsync(OAuth2() with { UserInfoUrl = "https://api.example/user#x" }, "", HomeNetwork))
            .Should().Be("User info address must not hold a # part.");
    }

    [Theory]
    [InlineData("id", true)]
    [InlineData("user_id", true)]
    [InlineData("account.id", true)]
    [InlineData("", false)]
    [InlineData("id name", false)]
    [InlineData("id\"", false)]
    [InlineData("id/x", false)]
    public async Task The_id_field_is_one_plain_field_name(string field, bool good)
    {
        var error = await SsoSettingsRules.CheckAsync(OAuth2() with { IdField = field }, "", HomeNetwork);

        if (good) error.Should().BeNull();
        else error.Should().Be("ID field must be the name of one field in the user info answer, such as id.");
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("read:user", true)]
    [InlineData("read:user user:email", true)]
    [InlineData("read:user\"x", false)]
    [InlineData("read:user\\x", false)]
    public async Task Scopes_hold_only_scope_characters(string scopes, bool good)
    {
        var error = await SsoSettingsRules.CheckAsync(OAuth2() with { Scopes = scopes }, "", HomeNetwork);

        if (good) error.Should().BeNull();
        else error.Should().Be("Scopes must be scope names with a space between them.");
    }

    [Theory]
    [InlineData("https://sportarr.example.com", "")]
    [InlineData("http://192.168.1.5:1867", "")]
    [InlineData("https://sportarr.example.com/sportarr", "/sportarr")]
    [InlineData("https://sportarr.example.com/sportarr", "sportarr/")]
    [InlineData("https://sportarr.example.com/Sportarr", "/sportarr")]
    public void The_app_address_passes_when_its_path_is_the_url_base(string appUrl, string urlBase)
    {
        SsoSettingsRules.CheckAppUrl(appUrl, urlBase).Should().BeNull();
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("sportarr.example.com", "")]
    [InlineData("ftp://sportarr.example.com", "")]
    [InlineData("https://sportarr.example.com/other", "")]
    [InlineData("https://sportarr.example.com", "/sportarr")]
    [InlineData("https://sportarr.example.com/sportarr/x", "/sportarr")]
    [InlineData("https://sportarr.example.com/?next=1", "")]
    [InlineData("https://sportarr.example.com/#x", "")]
    [InlineData("https://me:pw@sportarr.example.com", "")]
    public void Another_app_address_is_refused(string appUrl, string urlBase)
    {
        SsoSettingsRules.CheckAppUrl(appUrl, urlBase).Should().StartWith("The address of this Sportarr could not be read.");
    }

    [Theory]
    [InlineData("Authentik", null)]
    [InlineData("", "Provider name is required. It is the text on the sign-in button.")]
    [InlineData("   ", "Provider name is required. It is the text on the sign-in button.")]
    [InlineData("Two\nlines", "Provider name must be plain text.")]
    public void The_provider_name_is_short_plain_text(string name, string? expected)
    {
        SsoSettingsRules.CheckProviderName(name).Should().Be(expected);
        SsoSettingsRules.CheckProviderName(new string('a', 51)).Should().Be("Provider name can have up to 50 characters.");
    }

    [Fact]
    public void A_provider_name_that_the_settings_file_cannot_hold_is_refused()
    {
        SsoSettingsRules.CheckProviderName("Home" + '\uFFFE' + "ID").Should().Be("Provider name must be plain text.");
        SsoSettingsRules.CheckProviderName("Home" + '\uD83D').Should().Be("Provider name must be plain text.");
    }

    [Fact]
    public void The_provider_key_names_the_provider_of_a_subject()
    {
        Oidc().ProviderKey.Should().Be("https://auth.example.com/application/o/sportarr/");
        OAuth2().ProviderKey.Should().Be("https://api.github.com/user#id");
        (OAuth2() with { IdField = "login" }).ProviderKey.Should().NotBe(OAuth2().ProviderKey);
    }

    [Fact]
    public void The_redirect_address_is_the_app_address_with_the_callback_path()
    {
        (Oidc() with { AppUrl = "https://sportarr.example.com/sportarr/" }).Normalized().RedirectUri
            .Should().Be("https://sportarr.example.com/sportarr/api/auth/sso/callback");
    }

    public static IEnumerable<object?[]> GateCopies() =>
    [
        // The copy that the gate read until now, the copy that replaces it, and whether the sessions must end.
        ["sso, the password goes off", Copy("sso", true), Copy("sso", false), true],
        ["sso in capital letters, the password goes off", Copy("SSO", true), Copy("sso", false), true],
        ["the password method, then sso with the password off", Copy("forms", false), Copy("sso", false), true],
        ["no sign-in at all, then sso with the password off", Copy("none", false), Copy("sso", false), true],
        ["sso, the password was off already", Copy("sso", false), Copy("sso", false), false],
        ["sso, the password stays allowed", Copy("sso", true), Copy("sso", true), false],
        ["sso, the password comes back", Copy("sso", false), Copy("sso", true), false],
        ["the password method stays", Copy("forms", false), Copy("forms", false), false],
        ["the password method, then sso with the password allowed", Copy("forms", false), Copy("sso", true, "a"), false],
        ["sso goes off", Copy("sso", false, "a"), Copy("none", false, "a"), true],
        ["sso in capital letters goes off", Copy("SSO", false, "a"), Copy("none", false, "a"), true],
        ["sso with the password allowed gives way to the password method", Copy("sso", true, "a"), Copy("forms", true, "a"), true],
        ["sso gives way to basic", Copy("sso", true, "a"), Copy("basic", true, "a"), true],
        ["sso gives way to a proxy", Copy("sso", false, "a"), Copy("external", false, "a"), true],
        ["the password method gives way to no sign-in", Copy("forms", false), Copy("none", false), false],
        ["an account leaves the list", Copy("sso", true, "a", "b"), Copy("sso", true, "a"), true],
        ["the only account leaves the list", Copy("sso", true, "a"), Copy("sso", true), true],
        ["an account joins the list", Copy("sso", true, "a"), Copy("sso", true, "a", "b"), false],
        ["the list stays, in another order", Copy("sso", true, "a", "b"), Copy("sso", true, "b", "a"), false],
        ["one account takes the place of another", Copy("sso", true, "a"), Copy("sso", true, "b"), true],
    ];

    private static SecuritySettings Copy(string method, bool allowPassword, params string[] accountKeys) => new()
    {
        AuthenticationMethod = method,
        SsoAllowPassword = allowPassword,
        SsoAccountKeys = accountKeys.Length > 0 ? accountKeys.ToList() : null,
    };

    [Theory]
    [MemberData(nameof(GateCopies))]
    public void The_sessions_end_when_the_next_copy_for_the_gate_takes_a_way_in_away(string what, SecuritySettings before, SecuritySettings next, bool expected)
    {
        SsoGateCopy.SessionsMustEnd(before, next).Should().Be(expected, what);
    }

    private static Config GateConfig(params string[] subjects) => new()
    {
        AuthenticationMethod = "sso",
        SsoProviderType = "oidc",
        SsoIssuer = "https://id.test/",
        SsoAllowPassword = true,
        SsoAccounts = subjects.Select(subject => new SsoAccount { ProviderKey = "https://id.test/", Subject = subject, Label = subject }).ToList(),
    };

    [Fact]
    public void A_copy_for_the_gate_gets_the_next_generation_only_when_the_sessions_must_end()
    {
        var config = GateConfig("subject-jane", "subject-bob");
        var first = Copy("sso", true);

        SsoGateCopy.Stamp(null, first, config).Should().BeTrue("with no copy to compare with, nothing shows which sessions are still good");
        var start = first.SessionGeneration;
        start.Should().BeGreaterThan(0);
        first.SsoAccountKeys.Should().HaveCount(2);

        var same = Copy("sso", true);
        SsoGateCopy.Stamp(System.Text.Json.JsonSerializer.Serialize(first), same, config).Should().BeFalse();
        same.SessionGeneration.Should().Be(start, "a copy that takes no way in away stays in its generation");
        same.SsoAccountKeys.Should().Equal(first.SsoAccountKeys);

        config.SsoAccounts.RemoveAt(1);
        var smaller = Copy("sso", true);
        SsoGateCopy.Stamp(System.Text.Json.JsonSerializer.Serialize(same), smaller, config).Should().BeTrue();
        smaller.SessionGeneration.Should().Be(start + 1);
        smaller.SsoAccountKeys.Should().ContainSingle();

        var passwordOff = Copy("sso", false);
        SsoGateCopy.Stamp(System.Text.Json.JsonSerializer.Serialize(smaller), passwordOff, config).Should().BeTrue();
        passwordOff.SessionGeneration.Should().Be(start + 2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{not json")]
    [InlineData("null")]
    [InlineData("[]")]
    // A settings row that was just made holds this. No write of the copy made it.
    [InlineData("{}")]
    [InlineData(" { } ")]
    public void A_copy_for_the_gate_that_is_missing_or_cannot_be_read_ends_the_sessions(string? copyBefore)
    {
        var next = Copy("forms", false);

        SsoGateCopy.Read(copyBefore).Should().BeNull();
        SsoGateCopy.Stamp(copyBefore, next, GateConfig()).Should().BeTrue();

        next.SessionGeneration.Should().BeGreaterThan(0);
        next.SsoAccountKeys.Should().BeNull("no account is on the list");
    }

    [Fact]
    public void The_list_of_accounts_counts_only_while_single_sign_on_is_the_method()
    {
        // The method is Forms. config.xml still holds the single sign-on values from an earlier time.
        var config = GateConfig("subject-jane", "subject-bob");
        config.AuthenticationMethod = "Forms";
        var first = Copy("forms", false);
        SsoGateCopy.Stamp(null, first, config);
        first.SsoAccountKeys.Should().BeNull("no account signs in through single sign-on now");

        // Somebody takes an account out of the file by hand, and changes the issuer.
        config.SsoAccounts.RemoveAt(1);
        config.SsoIssuer = "https://other.test/";
        var next = Copy("forms", false);

        SsoGateCopy.Stamp(System.Text.Json.JsonSerializer.Serialize(first), next, config).Should().BeFalse("the sessions of the password method have nothing to do with that list");
        next.SessionGeneration.Should().Be(first.SessionGeneration);

        // Single sign-on comes on with the password allowed. Nothing is taken away.
        config.AuthenticationMethod = "sso";
        config.SsoIssuer = "https://id.test/";
        var on = Copy("sso", true);
        SsoGateCopy.Stamp(System.Text.Json.JsonSerializer.Serialize(next), on, config).Should().BeFalse();
        on.SsoAccountKeys.Should().ContainSingle();

        // It goes off again. Its accounts go with it.
        config.AuthenticationMethod = "Forms";
        var off = Copy("forms", true);
        SsoGateCopy.Stamp(System.Text.Json.JsonSerializer.Serialize(on), off, config).Should().BeTrue();
        off.SsoAccountKeys.Should().BeNull();
    }

    public static IEnumerable<object?[]> CopiesAndTheirGeneration() =>
    [
        // The method of the copy before, its generation, the method of the next copy, and whether the count must start.
        ["an install from an older release turns single sign-on on", "forms", 0, "sso", true],
        ["no sign-in before, single sign-on after", "none", 0, "sso", true],
        ["an older release wrote the copy while single sign-on was the method", "sso", 0, "sso", true],
        ["the same in capital letters", "SSO", 0, "SSO", true],
        ["an install that never used single sign-on", "forms", 0, "forms", false],
        ["an older release changed the method away from single sign-on", "sso", 0, "forms", false],
        ["single sign-on comes on after the count started", "forms", 7, "sso", false],
        ["single sign-on stays on", "sso", 7, "sso", false],
    ];

    [Theory]
    [MemberData(nameof(CopiesAndTheirGeneration))]
    public void Single_sign_on_never_runs_in_generation_0(string what, string methodBefore, int generationBefore, string methodNext, bool expected)
    {
        // A release from before the generations writes the copy with no number. A session from the
        // time of single sign-on has a number in front, so such a copy can never make it good again.
        var before = Copy(methodBefore, true);
        before.SessionGeneration = generationBefore;
        var next = Copy(methodNext, true);

        SsoGateCopy.NeedsANumber(before, next).Should().Be(expected, what);
        SsoGateCopy.Stamp(System.Text.Json.JsonSerializer.Serialize(before), next, GateConfig()).Should().Be(
            expected || SsoGateCopy.SessionsMustEnd(before, next), what);
        if (SingleSignOnService.IsMethod(methodNext))
        {
            next.SessionGeneration.Should().BeGreaterThan(0, what);
        }

        if (!expected && generationBefore > 0 && SingleSignOnService.IsMethod(methodBefore) == SingleSignOnService.IsMethod(methodNext))
        {
            next.SessionGeneration.Should().Be(generationBefore, "a copy that takes no way in away stays in its generation");
        }
    }

    [Fact]
    public void With_no_copy_from_before_the_generation_starts_at_a_number_that_an_old_session_row_cannot_hold()
    {
        // The generation from before is not known. A fixed start, such as 1,
        // could be the number of a session row that an earlier copy ended.
        var starts = Enumerable.Range(0, 8).Select(_ =>
        {
            var next = Copy("sso", true);
            SsoGateCopy.Stamp(null, next, GateConfig("subject-jane"));
            return next.SessionGeneration;
        }).ToList();

        starts.Should().OnlyHaveUniqueItems().And.OnlyContain(start => start > 0);
    }

    [Fact]
    public void The_first_generation_after_0_is_a_random_number_too()
    {
        // An older version of the app writes the copy without its number.
        // After such a step back and forward, the count is at 0 again, and
        // session rows of the earlier count can still be there.
        var before = System.Text.Json.JsonSerializer.Serialize(Copy("sso", true));
        var starts = Enumerable.Range(0, 8).Select(_ =>
        {
            var next = Copy("sso", false);
            SsoGateCopy.Stamp(before, next, GateConfig()).Should().BeTrue();
            return next.SessionGeneration;
        }).ToList();

        starts.Should().OnlyHaveUniqueItems().And.OnlyContain(start => start > 0);
    }

    [Fact]
    public void A_copy_from_before_the_generations_stays_in_generation_0()
    {
        // The copy of an install that comes from an earlier version has neither of the two values.
        const string old = """{"AuthenticationMethod":"forms","AuthenticationRequired":"enabled","Username":"owner","PasswordHash":"h","PasswordSalt":"s","PasswordIterations":210000}""";
        var next = Copy("forms", false);

        SsoGateCopy.Stamp(old, next, new Config { AuthenticationMethod = "Forms" }).Should().BeFalse("an update must not sign anybody out");

        next.SessionGeneration.Should().Be(0);
    }

    [Fact]
    public void The_key_of_an_account_stands_for_the_provider_and_the_account()
    {
        var config = GateConfig("subject-jane", "subject-bob");
        var keys = SsoGateCopy.AccountKeys(config)!;
        keys.Should().HaveCount(2).And.OnlyHaveUniqueItems().And.BeInAscendingOrder(StringComparer.Ordinal);
        keys.Should().OnlyContain(key => !key.Contains("jane", StringComparison.OrdinalIgnoreCase) && key.Length == 64);

        // The same subjects at another provider are other accounts.
        var moved = GateConfig("subject-jane", "subject-bob");
        moved.SsoIssuer = "https://other.test/";
        moved.SsoAccounts.ForEach(account => account.ProviderKey = "https://other.test/");
        SsoGateCopy.AccountKeys(moved).Should().NotIntersectWith(keys);

        // The client id does not say who signs people in.
        var otherClient = GateConfig("subject-jane", "subject-bob");
        otherClient.SsoClientId = "another-client";
        SsoGateCopy.AccountKeys(otherClient).Should().Equal(keys);

        // An account of another provider in a hand-made file cannot sign in, so it has no key.
        var stray = GateConfig("subject-jane");
        stray.SsoAccounts.Add(new SsoAccount { ProviderKey = "https://old.test/", Subject = "subject-old" });
        SsoGateCopy.AccountKeys(stray).Should().ContainSingle();

        // The same account two times is one account.
        var twice = GateConfig("subject-jane", "subject-jane");
        SsoGateCopy.AccountKeys(twice).Should().ContainSingle();
    }

    [Fact]
    public void A_change_of_an_oauth2_address_changes_the_key_of_every_account()
    {
        Config OAuth2Config(string tokenUrl) => new()
        {
            AuthenticationMethod = "sso",
            SsoProviderType = "oauth2",
            SsoAuthorizeUrl = "https://github.com/login/oauth/authorize",
            SsoTokenUrl = tokenUrl,
            SsoUserInfoUrl = "https://api.github.com/user",
            SsoIdField = "id",
            SsoAccounts = [new SsoAccount { ProviderKey = "https://api.github.com/user#id", Subject = "583231" }],
        };

        var before = SsoGateCopy.AccountKeys(OAuth2Config("https://github.com/login/oauth/access_token"))!;
        var after = SsoGateCopy.AccountKeys(OAuth2Config("https://other.example/token"))!;

        // The list on the page stays the same, but another address now says who the account is.
        before.Should().ContainSingle();
        after.Should().ContainSingle().And.NotIntersectWith(before);
    }

    [Fact]
    public void The_two_gate_values_are_written_only_when_they_are_set_and_survive_a_round_trip()
    {
        var plain = System.Text.Json.JsonSerializer.Serialize(new SecuritySettings());
        plain.Should().NotContain("SessionGeneration").And.NotContain("SsoAccountKeys");

        var stamped = System.Text.Json.JsonSerializer.Serialize(new SecuritySettings { SessionGeneration = 4, SsoAccountKeys = ["key-a", "key-b"] });
        var read = SsoGateCopy.Read(stamped)!;

        read.SessionGeneration.Should().Be(4);
        read.SsoAccountKeys.Should().Equal("key-a", "key-b");
    }

    [Fact]
    public void Every_value_that_a_sign_in_uses_changes_the_fingerprint()
    {
        var oidc = Oidc();
        var changed = new[]
        {
            oidc with { Issuer = "https://auth.example.com/application/o/other/" },
            oidc with { ClientId = "other" },
            oidc with { ClientSecret = "other" },
            oidc with { AppUrl = "https://other.example.com" },
            oidc with { CertificateValidation = "disabled" },
        };
        changed.Select(s => s.Fingerprint()).Should().OnlyHaveUniqueItems().And.NotContain(oidc.Fingerprint());

        var oauth = OAuth2();
        var changedOAuth = new[]
        {
            oauth with { AuthorizeUrl = "https://other.example/authorize" },
            oauth with { TokenUrl = "https://other.example/token" },
            oauth with { UserInfoUrl = "https://other.example/user" },
            oauth with { IdField = "login" },
            oauth with { Scopes = "user" },
            oauth with { ClientId = "other" },
            oauth with { ClientSecret = "other" },
            oauth with { AppUrl = "https://other.example.com" },
            oauth with { CertificateValidation = "disabled" },
        };
        changedOAuth.Select(s => s.Fingerprint()).Should().OnlyHaveUniqueItems().And.NotContain(oauth.Fingerprint());
    }

    [Theory]
    [InlineData("oauth")]
    [InlineData("saml")]
    [InlineData("")]
    public void A_provider_type_that_no_sign_in_accepts_has_a_fingerprint_of_its_own(string type)
    {
        // The code reads every type that is not "oidc" with the OAuth2 values. The
        // fingerprint of such a type must still differ, or a save would take it with no test.
        (OAuth2() with { ProviderType = type }).Fingerprint().Should().NotBe(OAuth2().Fingerprint());
        (Oidc() with { ProviderType = type }).Fingerprint().Should().NotBe(Oidc().Fingerprint());
    }

    [Theory]
    // The character goes in as its number, so no test name holds a character that a report file cannot hold.
    [InlineData(0x41, true)]
    [InlineData(0xEB, true)]
    [InlineData(0x4E2D, true)]
    [InlineData(0xFFFD, true)]
    [InlineData(0x09, false)]
    [InlineData(0x0A, false)]
    [InlineData(0x00, false)]
    [InlineData(0x01, false)]
    [InlineData(0x7F, false)]
    [InlineData(0x85, false)]
    [InlineData(0xFFFE, false)]
    [InlineData(0xFFFF, false)]
    public void Text_for_the_settings_file_has_no_character_that_xml_cannot_hold(int character, bool expected)
    {
        SsoSettingsRules.IsStorableText("a" + (char)character + "b").Should().Be(expected);
        SsoSettingsRules.IsStorableText("").Should().BeTrue();
    }

    [Fact]
    public void Half_of_a_character_pair_is_no_text_for_the_settings_file()
    {
        // An attribute cannot hold these strings, so they are made here.
        var high = "a" + '\uD83D' + "b";
        var low = "a" + '\uDE00';
        var reversed = "" + '\uDE00' + '\uD83D';

        SsoSettingsRules.IsStorableText(high).Should().BeFalse();
        SsoSettingsRules.IsStorableText(low).Should().BeFalse();
        SsoSettingsRules.IsStorableText(reversed).Should().BeFalse();
        SsoSettingsRules.IsStorableText("" + '\uD83D' + '\uDE00').Should().BeTrue("a whole pair is one character");
    }

    // Each row has a name and makes its values in the test, so no test name holds the values themselves.
    public static TheoryData<string, Func<SsoProviderSettings>, string?> ValuesToStore() => new()
    {
        { "good OpenID Connect values", () => Oidc(), null },
        { "good OAuth2 values", () => OAuth2(), null },
        { "a type that no sign-in accepts", () => Oidc() with { ProviderType = "oauth" }, "Provider type must be OpenID Connect or OAuth2." },
        // A value that the provider type does not use goes into the file too.
        { "a long address of the other type", () => Oidc() with { AuthorizeUrl = new string('a', 2001) }, "Authorize address is too long." },
        { "U+FFFE in an address of the other type", () => Oidc() with { TokenUrl = "https://id.test/\uFFFE" }, "Token address must be plain text." },
        { "a long issuer under OAuth2", () => OAuth2() with { Issuer = new string('a', 2001) }, "Issuer address is too long." },
        { "a line break", () => Oidc() with { UserInfoUrl = "two\nlines" }, "User info address must be plain text." },
        { "a long id field", () => Oidc() with { IdField = new string('a', 65) }, "ID field is too long." },
        { "long scopes", () => Oidc() with { Scopes = new string('a', 513) }, "Scopes is too long." },
        { "a long client id", () => Oidc() with { ClientId = new string('a', 513) }, "Client ID is too long." },
        { "a control character in the secret", () => Oidc() with { ClientSecret = "s3cret\u0001" }, "Client secret must be plain text." },
        { "a long secret", () => Oidc() with { ClientSecret = new string('a', 2049) }, "Client secret is too long." },
        { "a long app address", () => Oidc() with { AppUrl = "https://sportarr.example.com/" + new string('a', 2000) }, "The address of this Sportarr is too long." },
    };

    [Theory]
    [MemberData(nameof(ValuesToStore))]
    public void Every_value_of_a_save_must_be_one_that_the_settings_file_can_hold(string what, Func<SsoProviderSettings> make, string? expected)
    {
        SsoSettingsRules.CheckStorable(make()).Should().Be(expected, what);
    }

    [Fact]
    public async Task A_host_name_that_cannot_be_looked_up_is_not_called_a_wrong_value()
    {
        var error = await SsoSettingsRules.CheckAsync(Oidc("http://unknown.example/issuer"), "", HomeNetwork);

        error.Should().Be("Issuer address has a host name that Sportarr could not look up.");
        SsoSettingsRules.IsLookupFailure(error).Should().BeTrue();
        SsoSettingsRules.IsLookupFailure("Issuer address must start with https://. Plain http works only for a provider on your own network.").Should().BeFalse();
        SsoSettingsRules.IsLookupFailure(null).Should().BeFalse();
    }

    [Fact]
    public void A_value_of_the_other_provider_type_does_not_change_the_fingerprint()
    {
        (Oidc() with { TokenUrl = "https://left.over/token", Scopes = "x" }).Fingerprint().Should().Be(Oidc().Fingerprint());
        (OAuth2() with { Issuer = "https://left.over/" }).Fingerprint().Should().Be(OAuth2().Fingerprint());
    }

    [Fact]
    public void Two_values_cannot_run_together_into_the_fingerprint_of_other_values()
    {
        var first = Oidc() with { ClientId = "ab", ClientSecret = "c" };
        var second = Oidc() with { ClientId = "a", ClientSecret = "bc" };

        first.Fingerprint().Should().NotBe(second.Fingerprint());
    }

    [Fact]
    public void A_save_block_keeps_the_stored_value_for_a_null_and_for_the_mask()
    {
        var stored = new Config
        {
            SsoProviderType = "oidc",
            SsoIssuer = "https://auth.example.com/",
            SsoClientId = "stored-id",
            SsoClientSecret = "stored-secret",
            SsoAppUrl = "https://sportarr.example.com",
            CertificateValidation = "Enabled",
        };

        var kept = SsoProviderSettings.FromBlock(new SsoSettingsBlock { ClientSecret = "MASK" }, stored, null, "MASK");
        kept.ClientSecret.Should().Be("stored-secret");
        kept.ClientId.Should().Be("stored-id");
        kept.Issuer.Should().Be("https://auth.example.com/");
        kept.CertificateValidation.Should().Be("enabled");
        kept.Fingerprint().Should().Be(SsoProviderSettings.FromConfig(stored).Fingerprint());

        var replaced = SsoProviderSettings.FromBlock(
            new SsoSettingsBlock { ClientSecret = "new-secret", ClientId = " new-id " }, stored, "Disabled", "MASK");
        replaced.ClientSecret.Should().Be("new-secret");
        replaced.ClientId.Should().Be("new-id");
        replaced.CertificateValidation.Should().Be("disabled");

        SsoProviderSettings.FromBlock(null, stored, null, "MASK").Fingerprint()
            .Should().Be(SsoProviderSettings.FromConfig(stored).Fingerprint());
    }

    [Fact]
    public void The_accounts_and_the_values_survive_a_config_file_round_trip()
    {
        var config = new Config
        {
            AuthenticationMethod = "sso",
            SsoProviderType = "oauth2",
            SsoProviderName = "GitHub",
            SsoUserInfoUrl = "https://api.github.com/user",
            SsoClientSecret = "s3cret & <more>",
            SsoAllowPassword = true,
            SsoAccounts =
            {
                new SsoAccount { ProviderKey = "https://api.github.com/user#id", Subject = "583231", Label = "octocat" },
                new SsoAccount { ProviderKey = "https://api.github.com/user#id", Subject = "9919", Label = "Second <one>" },
            },
        };
        var serializer = new XmlSerializer(typeof(Config));
        using var stream = new MemoryStream();
        serializer.Serialize(stream, config);
        stream.Position = 0;

        var loaded = (Config)serializer.Deserialize(stream)!;

        loaded.SsoProviderType.Should().Be("oauth2");
        loaded.SsoProviderName.Should().Be("GitHub");
        loaded.SsoClientSecret.Should().Be("s3cret & <more>");
        loaded.SsoAllowPassword.Should().BeTrue();
        loaded.SsoAccounts.Should().BeEquivalentTo(config.SsoAccounts, options => options.WithStrictOrdering());
    }

    [Fact]
    public void A_config_file_from_before_single_sign_on_loads_with_the_defaults()
    {
        var serializer = new XmlSerializer(typeof(Config));
        using var reader = new StringReader("<Config><ApiKey>key</ApiKey><AuthenticationMethod>Forms</AuthenticationMethod></Config>");

        var loaded = (Config)serializer.Deserialize(reader)!;

        loaded.SsoProviderType.Should().Be("oidc");
        loaded.SsoIdField.Should().Be("id");
        loaded.SsoAllowPassword.Should().BeFalse();
        loaded.SsoAccounts.Should().BeEmpty();
        loaded.SsoClientSecret.Should().BeEmpty();
    }
}

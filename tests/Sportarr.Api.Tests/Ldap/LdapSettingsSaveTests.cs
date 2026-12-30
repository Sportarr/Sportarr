using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Sportarr.Api.Models;
using Sportarr.Api.Services.Ldap;
using Sportarr.Api.Services.SingleSignOn;
using Sportarr.Api.Tests.SingleSignOn;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// A wrong LDAP value locks the person out, and a typed-in account lets a
/// stranger in. A save must refuse both, as the single sign-on save does.
/// </summary>
public class LdapSettingsSaveTests
{
    private const string NeedsTest = "Use Test sign-in first. A change of the LDAP settings is saved only after a test sign-in with these values has passed in the last 10 minutes.";
    private const string OtherValues = "The values changed after the test sign-in. Use Test sign-in again, then save.";
    private const string OnlyByTest = "An account gets on the list only by a test sign-in. Use Test sign-in, then save.";
    private const string TestedAccountMissing = "The account of the test sign-in must be on the list. Without it, nobody could sign in after this save.";
    private const string EnterCredentials = "Enter a username and a password, or turn off \"Also allow the local username and password\".";
    private const string NoCarryOver = EnterCredentials + " A password that was set before does not carry over.";

    private const string OtherDirectoryKey = "ldap://ldap2.test/dc=example,dc=com#entryuuid";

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
        security["authenticationMethod"] = "ldap";
        var copy = block.DeepClone().AsObject();
        if (testId != null) copy["testId"] = testId;
        security["ldap"] = copy;
    };

    /// <summary>A stored install with LDAP on and one account.</summary>
    private static Action<Config> WithLdapOn(params SsoAccount[] accounts) => config =>
    {
        config.AuthenticationMethod = "ldap";
        config.LdapHost = LdapTestServer.Host;
        config.LdapBaseDn = LdapTestServer.BaseDn;
        config.LdapIdAttribute = LdapTestServer.IdAttribute;
        foreach (var account in accounts)
        {
            config.LdapAccounts.Add(account);
        }
    };

    // ---- Turning it on ----

    [Fact]
    public async Task Turning_ldap_on_needs_a_passed_test_with_the_same_values()
    {
        await using var server = await LdapTestServer.StartAsync();
        var block = server.LdapBlock(("id-jane", "typed in"));

        using var refused = await server.SaveAsync(TurnOn(block, testId: null));

        (await ErrorOfAsync(refused)).Should().Be(NeedsTest);
        var config = await server.ConfigAsync();
        config.AuthenticationMethod.Should().Be("None");
        config.LdapHost.Should().BeEmpty();
        (await server.StoredSecurityAsync()).AuthenticationMethod.Should().Be("none");

        var testId = await server.RunTestAsync(block);
        using var saved = await server.SaveAsync(TurnOn(block, testId));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        config = await server.ConfigAsync();
        config.AuthenticationMethod.Should().Be("ldap");
        config.LdapHost.Should().Be("ldap.test");
        config.LdapPort.Should().Be(636);
        config.LdapEncryption.Should().Be("ldaps");
        config.LdapBaseDn.Should().Be("dc=example,dc=com");
        config.LdapUserFilter.Should().Be("(uid={username})");
        config.LdapIdAttribute.Should().Be("entryUUID");
        config.LdapAllowPassword.Should().BeFalse();
        config.LdapAccounts.Should().BeEquivalentTo([new SsoAccount
        {
            ProviderKey = LdapTestServer.DirectoryKey,
            Subject = "id-jane",
            Label = "jane",
        }]);

        // The copy for the gate holds the method and the flag, and never the block.
        var copy = await server.StoredSecurityAsync();
        copy.AuthenticationMethod.Should().Be("ldap");
        copy.LdapAllowPassword.Should().BeFalse();
        copy.Ldap.Should().BeNull();
    }

    public static TheoryData<string, Action<JsonObject>, Action<JsonObject>?> ValuesChanged() => new()
    {
        { "the host", block => block["host"] = "ldap2.test", null },
        { "the port", block => block["port"] = 389, null },
        { "the encryption", block => block["encryption"] = "starttls", null },
        { "the bind DN", block => block["bindDn"] = "cn=search,dc=example,dc=com", null },
        { "the bind password", block => block["bindPassword"] = "another-secret", null },
        { "the base DN", block => block["baseDn"] = "dc=other,dc=com", null },
        { "the user filter", block => block["userFilter"] = "(mail={username})", null },
        { "the ID attribute", block => block["idAttribute"] = "gidNumber", null },
        { "the certificate validation", _ => { }, security => security["certificateValidation"] = "disabled" },
    };

    [Theory]
    [MemberData(nameof(ValuesChanged))]
    public async Task A_change_of_any_value_needs_a_new_test(string what, Action<JsonObject> change, Action<JsonObject>? changeSecurity)
    {
        await using var server = await LdapTestServer.StartAsync();
        var block = server.LdapBlock(("id-jane", "typed in"));
        var testId = await server.RunTestAsync(block);
        using var first = await server.SaveAsync(TurnOn(block, testId));
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());

        // The page changes one value and saves with the test of the old values.
        change(block);
        using var changed = await server.SaveAsync(security =>
        {
            TurnOn(block, testId)(security);
            changeSecurity?.Invoke(security);
        });

        (await ErrorOfAsync(changed)).Should().Be(OtherValues, what);
        var config = await server.ConfigAsync();
        config.LdapHost.Should().Be("ldap.test");
        config.LdapBaseDn.Should().Be("dc=example,dc=com");
    }

    [Fact]
    public async Task A_test_of_other_values_does_not_fit()
    {
        await using var server = await LdapTestServer.StartAsync();
        var tested = server.LdapBlock(("id-jane", "typed in"));
        var testId = await server.RunTestAsync(tested);

        // The page moves the host after the test and saves with its id.
        var other = tested.DeepClone().AsObject();
        other["host"] = "ldap2.test";
        using var saved = await server.SaveAsync(TurnOn(other, testId));

        (await ErrorOfAsync(saved)).Should().Be(OtherValues);
        (await server.ConfigAsync()).AuthenticationMethod.Should().Be("None");
    }

    [Fact]
    public async Task A_test_older_than_10_minutes_does_not_count()
    {
        var time = new ManualTime();
        await using var server = await LdapTestServer.StartAsync(time: time);
        var block = server.LdapBlock(("id-jane", "typed in"));
        var testId = await server.RunTestAsync(block);

        time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(5));
        using var saved = await server.SaveAsync(TurnOn(block, testId));

        (await ErrorOfAsync(saved)).Should().Be(NeedsTest);
    }

    // ---- The list of accounts ----

    [Fact]
    public async Task An_account_gets_on_the_list_only_from_the_test()
    {
        await using var server = await LdapTestServer.StartAsync();
        var block = server.LdapBlock(("id-jane", "typed in"), ("id-mallory", "Mallory"));
        var testId = await server.RunTestAsync(block);

        using var withTest = await server.SaveAsync(TurnOn(block, testId));
        using var withoutTest = await server.SaveAsync(TurnOn(block, null));

        (await ErrorOfAsync(withTest)).Should().Be(OnlyByTest);
        (await ErrorOfAsync(withoutTest)).Should().Be(NeedsTest);
        (await server.ConfigAsync()).LdapAccounts.Should().BeEmpty();
    }

    [Fact]
    public async Task The_subject_and_the_label_come_from_the_test_and_not_from_the_request()
    {
        await using var server = await LdapTestServer.StartAsync();
        // The request names the subject of the test, and a label of its own.
        var block = server.LdapBlock(("id-jane", "typed in"));
        var testId = await server.RunTestAsync(block, username: "jane");

        using var saved = await server.SaveAsync(TurnOn(block, testId));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).LdapAccounts.Should().BeEquivalentTo([new SsoAccount
        {
            ProviderKey = LdapTestServer.DirectoryKey,
            Subject = "id-jane",
            Label = "jane",
        }], "the label is the username the test typed, not the one of the request");
    }

    [Fact]
    public async Task An_account_label_from_a_username_the_settings_file_cannot_hold_is_cleaned()
    {
        await using var server = await LdapTestServer.StartAsync();
        // The directory finds the entry for any username, so the typed
        // username only becomes the label of the account.
        server.Directory.Find = (_, _, _) => Task.FromResult<LdapLookup>(
            new LdapLookup.Found("uid=jane,dc=example,dc=com", "id-jane"));
        var block = server.LdapBlock(("id-jane", "typed in"));
        // The username holds a control character. The file writer of
        // config.xml refuses one, and the account would break every later
        // save until the process restarts.
        var testId = await server.RunTestAsync(block, username: "jane\u0001owner");

        using var saved = await server.SaveAsync(TurnOn(block, testId));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).LdapAccounts.Should().BeEquivalentTo([new SsoAccount
        {
            ProviderKey = LdapTestServer.DirectoryKey,
            Subject = "id-jane",
            Label = "jane owner",
        }], "the control character became a space, as the single sign-on label does");
    }

    [Fact]
    public async Task The_account_of_the_test_must_be_on_the_list()
    {
        await using var server = await LdapTestServer.StartAsync();
        var block = server.LdapBlock();
        var testId = await server.RunTestAsync(block);

        using var saved = await server.SaveAsync(TurnOn(block, testId));

        (await ErrorOfAsync(saved)).Should().Be(TestedAccountMissing);
        (await server.ConfigAsync()).LdapAccounts.Should().BeEmpty();
    }

    [Fact]
    public async Task The_accounts_of_another_directory_are_dropped()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn(
            new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "jane" },
            new SsoAccount { ProviderKey = OtherDirectoryKey, Subject = "id-bob", Label = "bob" }));

        // The read shows only the accounts of the directory in use.
        var shown = (await server.SecurityAsync())["ldap"]!["accounts"]!.AsArray();
        shown.Should().ContainSingle();

        using var saved = await server.SaveAsync(_ => { });

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).LdapAccounts.Should().BeEquivalentTo([new SsoAccount
        {
            ProviderKey = LdapTestServer.DirectoryKey,
            Subject = "id-jane",
            Label = "jane",
        }], "the account of the other directory is dropped");
    }

    [Fact]
    public async Task An_account_of_another_directory_named_in_the_block_is_refused()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn(
            new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "jane" }));

        // The block names an account of another directory beside the one of
        // the list. Only a test of this directory can put an account on it.
        var block = server.LdapBlock(("id-jane", "jane"));
        block["accounts"] = new JsonArray(new JsonObject
        {
            ["providerKey"] = LdapTestServer.DirectoryKey,
            ["subject"] = "id-jane",
            ["label"] = "jane",
        }, new JsonObject
        {
            ["providerKey"] = OtherDirectoryKey,
            ["subject"] = "id-bob",
            ["label"] = "bob",
        });
        var testId = await server.RunTestAsync(block);

        using var saved = await server.SaveAsync(TurnOn(block, testId));

        (await ErrorOfAsync(saved)).Should().Be(OnlyByTest);
        (await server.ConfigAsync()).LdapAccounts.Should().ContainSingle(a => a.Subject == "id-jane");
    }

    [Fact]
    public async Task Removing_an_account_needs_a_test_and_ends_the_sessions()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn(
            new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "jane" },
            new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-bob", Label = "bob" }));
        server.AddSession("jane");

        // The page reads the list and removes Bob.
        var onlyJane = server.LdapBlock(("id-jane", "jane"));
        using var withoutTest = await server.SaveAsync(TurnOn(onlyJane, null));
        (await ErrorOfAsync(withoutTest)).Should().Be(NeedsTest);
        (await server.SessionsAsync()).Should().HaveCount(1);

        var testId = await server.RunTestAsync(onlyJane);
        using var saved = await server.SaveAsync(TurnOn(onlyJane, testId));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).LdapAccounts.Should().ContainSingle(a => a.Subject == "id-jane");
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_save_that_changes_only_the_user_filter_ends_the_sessions()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn(
            new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "jane" }));
        server.AddSession("jane");

        // The filter decides who can sign in. A tighter one shuts people
        // out, so the save ends their sessions.
        var tighter = server.LdapBlock(("id-jane", "jane"));
        tighter["userFilter"] = "(mail={username})";
        var testId = await server.RunTestAsync(tighter);
        using var saved = await server.SaveAsync(TurnOn(tighter, testId));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).LdapUserFilter.Should().Be("(mail={username})");
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_save_that_changes_only_the_port_or_the_bind_password_keeps_the_sessions()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn(
            new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "jane" }));
        server.AddSession("jane");

        // The port is not part of the directory key, of the filter, or of
        // the account keys. The sessions of the sign-in stay.
        var newPort = server.LdapBlock(("id-jane", "jane"));
        newPort["port"] = 389;
        var portTest = await server.RunTestAsync(newPort);
        using var portSave = await server.SaveAsync(TurnOn(newPort, portTest));

        portSave.StatusCode.Should().Be(HttpStatusCode.OK, await portSave.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).LdapPort.Should().Be(389);
        (await server.SessionsAsync()).Should().HaveCount(1);

        // A new bind password is not part of the directory key, of the
        // filter, or of the account keys either.
        var newSecret = server.LdapBlock(("id-jane", "jane"));
        newSecret["bindDn"] = "cn=search,dc=example,dc=com";
        newSecret["bindPassword"] = "another-secret";
        var secretTest = await server.RunTestAsync(newSecret);
        using var secretSave = await server.SaveAsync(TurnOn(newSecret, secretTest));

        secretSave.StatusCode.Should().Be(HttpStatusCode.OK, await secretSave.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).LdapBindPassword.Should().Be("another-secret");
        (await server.SessionsAsync()).Should().HaveCount(1);
    }

    [Fact]
    public async Task Another_directory_key_ends_the_sessions_and_another_bind_password_does_not()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn(
            new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "jane" }));
        server.AddSession("jane");

        // A new bind password changes the values, not the directory.
        var newSecret = server.LdapBlock(("id-jane", "jane"));
        newSecret["bindDn"] = "cn=search,dc=example,dc=com";
        newSecret["bindPassword"] = "another-secret";
        var secretTest = await server.RunTestAsync(newSecret);
        using var secretSave = await server.SaveAsync(TurnOn(newSecret, secretTest));

        secretSave.StatusCode.Should().Be(HttpStatusCode.OK, await secretSave.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).LdapBindPassword.Should().Be("another-secret");
        (await server.SessionsAsync()).Should().HaveCount(1, "the directory did not change, so the sessions stay");

        // The second save names another directory. Its account gets on by
        // its own test, and the sessions of the old directory end.
        var otherDirectory = server.LdapBlock();
        otherDirectory["host"] = "ldap2.test";
        otherDirectory["bindDn"] = "cn=search,dc=example,dc=com";
        otherDirectory["bindPassword"] = "••••••••";
        otherDirectory["accounts"] = new JsonArray(new JsonObject
        {
            ["providerKey"] = OtherDirectoryKey,
            ["subject"] = "id-jane",
            ["label"] = "jane",
        });
        var otherTest = await server.RunTestAsync(otherDirectory);
        using var otherSave = await server.SaveAsync(TurnOn(otherDirectory, otherTest));

        otherSave.StatusCode.Should().Be(HttpStatusCode.OK, await otherSave.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).LdapHost.Should().Be("ldap2.test");
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    // ---- The second way in ----

    [Fact]
    public async Task Turning_the_second_way_in_off_needs_a_test_and_ends_the_sessions()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn(new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "jane" })(config);
            config.LdapAllowPassword = true;
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        server.AddSession("owner");

        var block = (await server.SecurityAsync())["ldap"]!.AsObject();
        using var withoutTest = await server.SaveAsync(security => security["ldap"]!["allowPassword"] = false);
        (await ErrorOfAsync(withoutTest)).Should().Be(NeedsTest);
        (await server.SessionsAsync()).Should().HaveCount(1);

        var testId = await server.RunTestAsync(block);
        using var saved = await server.SaveAsync(security =>
        {
            var copy = block.DeepClone().AsObject();
            copy["testId"] = testId;
            copy["allowPassword"] = false;
            security["ldap"] = copy;
        });

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).LdapAllowPassword.Should().BeFalse();
        (await server.SessionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public void The_decision_ends_the_sessions_when_the_second_way_in_goes_off_and_nothing_else_changes()
    {
        // The page turns "Also allow the local username and password" off
        // and changes no other value. The decision still ends the sessions
        // of the second way in. This test reads the decision itself, not a
        // save through the server.
        var stored = new Config
        {
            AuthenticationMethod = SecondWayIn.Ldap,
            LdapHost = LdapTestServer.Host,
            LdapBaseDn = LdapTestServer.BaseDn,
            LdapIdAttribute = LdapTestServer.IdAttribute,
            LdapAllowPassword = true,
            Username = "owner",
            PasswordHash = "hash",
            PasswordSalt = "salt",
        };
        stored.LdapAccounts.Add(new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "Jane" });

        var after = LdapSettings.FromConfig(stored);
        var tests = new LdapTestStore();
        var testId = tests.Add(after, "id-jane", "Jane");

        var incoming = new SecuritySettings
        {
            AuthenticationMethod = SecondWayIn.Ldap,
            Username = "owner",
            Ldap = new LdapSettingsBlock { AllowPassword = false, TestId = testId },
        };

        var (decision, error) = LdapSettingsSave.Check(stored, incoming, "••••••••", tests);

        error.Should().BeNull();
        decision!.EndSessions.Should().BeTrue("the second way in goes off, so its sessions end");
        decision.AllowPassword.Should().BeFalse();
    }

    [Fact]
    public async Task An_ldap_save_that_fails_at_the_copy_write_and_is_sent_again_ends_in_the_same_state()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn(new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "jane" })(config);
            config.LdapAllowPassword = true;
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        var browser = server.Browser();
        // The local pair signs in. The save below turns that way in off.
        using (var login = await browser.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false }))
        {
            login.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var block = (await server.SecurityAsync())["ldap"]!.AsObject();
        var testId = await server.RunTestAsync(block);
        Action<JsonObject> offWithTest = security =>
        {
            var copy = block.DeepClone().AsObject();
            copy["testId"] = testId;
            copy["allowPassword"] = false;
            security["ldap"] = copy;
        };

        // The write of the copy fails one time, after config.xml says that
        // the second way in is off.
        var failed = false;
        server.OnSavingChanges = context =>
        {
            if (!failed && context.ChangeTracker.Entries<AppSettings>().Any(entry => entry.State is EntityState.Added or EntityState.Modified))
            {
                failed = true;
                throw new InvalidOperationException("The database is locked.");
            }
        };

        using var first = await server.SaveAsync(offWithTest);

        first.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        failed.Should().BeTrue();
        (await server.ConfigAsync()).LdapAllowPassword.Should().BeFalse("the file holds the save");

        // The gate works with the copy from before, so the pair signs in
        // one more time.
        var late = server.Browser("192.168.1.60");
        using var between = await late.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });
        between.StatusCode.Should().Be(HttpStatusCode.OK, "the copy for the gate is still the one from before the failed save");

        // The person sees the error and saves again. This save finds the
        // way in already off in config.xml.
        using var second = await server.SaveAsync(offWithTest);

        second.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync());
        (await server.StoredSecurityAsync()).LdapAllowPassword.Should().BeFalse();
        (await server.SessionsAsync()).Should().BeEmpty("no session of the second way in must live on");
        using var probe = await browser.GetAsync("/api/probe");
        probe.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var lateProbe = await late.GetAsync("/api/probe");
        lateProbe.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var again = await late.SendAsync(HttpMethod.Post, "/api/login", new { username = "owner", password = "correct horse", rememberMe = false });
        again.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the copy now says the second way in is off");
    }

    [Fact]
    public async Task A_save_from_another_settings_page_changes_nothing_of_ldap_and_needs_no_test()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn()(config);
            config.LdapBindPassword = "stored-bind-secret";
            config.LdapAllowPassword = true;
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        server.AddSession("owner");

        // A security block with no ldap block keeps the stored values.
        using var noBlock = await server.SaveAsync(security => security.Remove("ldap"));
        noBlock.StatusCode.Should().Be(HttpStatusCode.OK, await noBlock.Content.ReadAsStringAsync());

        // A save with no security block at all does the same.
        using var noSecurity = await server.SaveSettingsAsync(settings => settings["securitySettings"] = "null");
        noSecurity.StatusCode.Should().Be(HttpStatusCode.OK, await noSecurity.Content.ReadAsStringAsync());

        var config = await server.ConfigAsync();
        config.LdapHost.Should().Be("ldap.test");
        config.LdapBaseDn.Should().Be("dc=example,dc=com");
        config.LdapBindPassword.Should().Be("stored-bind-secret");
        config.LdapAllowPassword.Should().BeTrue();
        config.LdapAccounts.Should().BeEmpty();
        (await server.SessionsAsync()).Should().HaveCount(1, "a save that changes nothing of LDAP ends no session");
    }

    [Fact]
    public async Task A_save_that_sends_the_ldap_block_back_as_the_read_gave_it_changes_nothing()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn(new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "jane" })(config);
            config.LdapBindDn = "cn=search,dc=example,dc=com";
            config.LdapBindPassword = "stored-bind-secret";
        });
        server.AddSession("jane");

        // The read masks the bind password. Another settings page sends the
        // whole security block back as it read it, with no test id.
        var block = (await server.SecurityAsync())["ldap"]!.AsObject();
        block["bindPassword"]!.GetValue<string>().Should().Be("••••••••");

        using var saved = await server.SaveAsync(security => security["ldap"] = block.DeepClone());

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var config = await server.ConfigAsync();
        config.LdapHost.Should().Be("ldap.test");
        config.LdapPort.Should().Be(636);
        config.LdapBindDn.Should().Be("cn=search,dc=example,dc=com");
        config.LdapBindPassword.Should().Be("stored-bind-secret", "the mask keeps the stored bind password");
        config.LdapAccounts.Should().BeEquivalentTo([new SsoAccount
        {
            ProviderKey = LdapTestServer.DirectoryKey,
            Subject = "id-jane",
            Label = "jane",
        }]);
        (await server.SessionsAsync()).Should().HaveCount(1, "a save that changes nothing ends no session");
    }

    [Fact]
    public async Task A_save_with_no_ldap_block_and_another_certificate_validation_needs_a_new_test()
    {
        await using var server = await LdapTestServer.StartAsync(WithLdapOn(
            new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "jane" }));

        // The page keeps the stored values and changes only the certificate
        // validation. The fingerprint covers that value, so the save needs
        // a test with the new values.
        using var changed = await server.SaveAsync(security =>
        {
            security.Remove("ldap");
            security["certificateValidation"] = "disabled";
        });

        (await ErrorOfAsync(changed)).Should().Be(NeedsTest);
        var config = await server.ConfigAsync();
        config.LdapHost.Should().Be("ldap.test");
        config.CertificateValidation.Should().Be("Enabled", "the save was refused");
    }

    [Fact]
    public async Task The_mask_keeps_the_stored_bind_password()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            config.LdapBindDn = "cn=search,dc=example,dc=com";
            config.LdapBindPassword = "stored-bind-secret";
        });
        // The page reads the mask and sends it back, with the stored bind DN.
        var block = server.LdapBlock(("id-jane", "typed in"));
        block["bindDn"] = "cn=search,dc=example,dc=com";
        block["bindPassword"] = "••••••••";
        var testId = await server.RunTestAsync(block);

        using var saved = await server.SaveAsync(TurnOn(block, testId));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var config = await server.ConfigAsync();
        config.LdapBindPassword.Should().Be("stored-bind-secret");
        config.LdapBindDn.Should().Be("cn=search,dc=example,dc=com");
        config.LdapHost.Should().Be("ldap.test");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task The_second_way_in_must_name_the_username_and_the_password(string username)
    {
        await using var server = await LdapTestServer.StartAsync();
        var block = server.LdapBlock(("id-jane", "typed in"));
        block["allowPassword"] = true;
        var testId = await server.RunTestAsync(block);

        using var saved = await server.SaveAsync(security =>
        {
            TurnOn(block, testId)(security);
            security["username"] = username;
        });

        (await ErrorOfAsync(saved)).Should().Be(EnterCredentials);
        var config = await server.ConfigAsync();
        config.AuthenticationMethod.Should().Be("None");
        config.LdapAllowPassword.Should().BeFalse();
    }

    [Fact]
    public async Task A_username_of_101_characters_in_a_save_that_names_the_second_way_in_is_refused()
    {
        await using var server = await LdapTestServer.StartAsync();
        var block = server.LdapBlock(("id-jane", "typed in"));
        block["allowPassword"] = true;
        var testId = await server.RunTestAsync(block);

        using var saved = await server.SaveAsync(security =>
        {
            TurnOn(block, testId)(security);
            security["username"] = new string('u', 101);
            security["password"] = "correct horse";
        });

        (await ErrorOfAsync(saved)).Should().Be("Username must be at most 100 characters.");
        var config = await server.ConfigAsync();
        config.AuthenticationMethod.Should().Be("None");
        config.LdapAllowPassword.Should().BeFalse();
    }

    [Fact]
    public async Task A_password_from_before_ldap_does_not_carry_over()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            config.AuthenticationMethod = "Forms";
            config.AuthenticationRequired = "Enabled";
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        var block = server.LdapBlock(("id-jane", "typed in"));
        block["allowPassword"] = true;
        var testId = await server.RunTestAsync(block);

        // The page sends the stored username back and no password.
        using var refused = await server.SaveAsync(TurnOn(block, testId));
        (await ErrorOfAsync(refused)).Should().Be(NoCarryOver);
        (await server.ConfigAsync()).AuthenticationMethod.Should().Be("Forms");

        // The password named in the save becomes the second way in.
        using var saved = await server.SaveAsync(security =>
        {
            TurnOn(block, testId)(security);
            security["username"] = "owner";
            security["password"] = "correct horse";
        });
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).LdapAllowPassword.Should().BeTrue();
    }

    [Fact]
    public async Task From_single_sign_on_with_the_password_in_use_to_ldap_the_password_stays_in_use()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            config.AuthenticationMethod = "sso";
            config.SsoAllowPassword = true;
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        var hashBefore = (await server.ConfigAsync()).PasswordHash;
        var block = server.LdapBlock(("id-jane", "typed in"));
        block["allowPassword"] = true;
        var testId = await server.RunTestAsync(block);

        // The switch names the username and keeps the password that is in use.
        using var saved = await server.SaveAsync(security =>
        {
            TurnOn(block, testId)(security);
            security["username"] = "owner";
        });

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var config = await server.ConfigAsync();
        config.AuthenticationMethod.Should().Be("ldap");
        config.LdapAllowPassword.Should().BeTrue();
        config.PasswordHash.Should().Be(hashBefore);

        // The password is the second way in of LDAP now. A later save keeps it.
        using var later = await server.SaveAsync(security => security["username"] = "owner");
        later.StatusCode.Should().Be(HttpStatusCode.OK, await later.Content.ReadAsStringAsync());
        (await server.SecurityAsync())["ldap"]!["passwordSet"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public void From_ldap_with_the_password_in_use_to_single_sign_on_the_password_stays_in_use()
    {
        // The other direction of the same rule. The password passed the
        // rules while LDAP was the method, so the switch to single sign-on
        // keeps it. The single sign-on test store holds a passed test, as
        // the provider's tab would leave it.
        var stored = new Config
        {
            AuthenticationMethod = SecondWayIn.Ldap,
            LdapHost = LdapTestServer.Host,
            LdapBaseDn = LdapTestServer.BaseDn,
            LdapAllowPassword = true,
            Username = "owner",
            PasswordHash = "hash",
            PasswordSalt = "salt",
        };
        var block = new SsoSettingsBlock
        {
            ProviderType = "oidc",
            ProviderName = "Test ID",
            Issuer = "https://id.test/",
            ClientId = "client-id",
            ClientSecret = "client-secret",
            AppUrl = LdapTestServer.Origin,
            Accounts = [new SsoAccount { ProviderKey = "https://id.test/", Subject = "subject-jane" }],
        };
        var pending = new SsoPendingStore();
        var prepared = pending.PrepareTest(SsoProviderSettings.FromBlock(block, stored, null, "••••••••"), freshSignIn: false)!;
        pending.StartTest(prepared.Id);
        pending.PassTest(prepared.Id, "subject-jane", "Jane Example");
        block.TestId = prepared.Id;

        var (decision, error) = SsoSettingsSave.Check(stored,
            new SecuritySettings { AuthenticationMethod = SecondWayIn.Sso, Sso = block, Username = "owner" },
            host: null, "••••••••", pending);

        error.Should().BeNull();
        decision!.AllowPassword.Should().BeTrue();
    }

    [Theory]
    [InlineData("forms")]
    [InlineData("basic")]
    public async Task After_ldap_a_password_method_takes_only_a_password_that_was_the_second_way_in(string method)
    {
        // The password is from before LDAP. It was never the second way in.
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn()(config);
            config.LdapAllowPassword = false;
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });

        using var kept = await server.SaveAsync(security => security["authenticationMethod"] = method);
        var methodAfterRefusal = (await server.ConfigAsync()).AuthenticationMethod;
        using var named = await server.SaveAsync(security =>
        {
            security["authenticationMethod"] = method;
            security["username"] = "owner";
            security["password"] = "a newer password";
        });

        // Nothing shows that the person still has the password from before.
        (await ErrorOfAsync(kept)).Should().Be("Password is required when enabling authentication for the first time.");
        methodAfterRefusal.Should().Be("ldap");
        named.StatusCode.Should().Be(HttpStatusCode.OK, await named.Content.ReadAsStringAsync());
        (await server.ConfigAsync()).AuthenticationMethod.Should().Be(method);

        // The password that was the second way in needs no new password.
        await using var inUse = await LdapTestServer.StartAsync(config =>
        {
            WithLdapOn()(config);
            config.LdapAllowPassword = true;
            SsoSignInTests.WithPassword(config, "owner", "correct horse");
        });
        using var keptNow = await inUse.SaveAsync(security => security["authenticationMethod"] = method);

        keptNow.StatusCode.Should().Be(HttpStatusCode.OK, await keptNow.Content.ReadAsStringAsync());
        (await inUse.ConfigAsync()).AuthenticationMethod.Should().Be(method);
    }

    // ---- The method ----

    [Fact]
    public async Task A_method_name_that_sportarr_does_not_know_is_refused_and_ldap_is_known()
    {
        await using var server = await LdapTestServer.StartAsync();

        using var unknown = await server.SaveAsync(security => security["authenticationMethod"] = "sso2");
        (await ErrorOfAsync(unknown)).Should().Be("The authentication method is not one that Sportarr knows.");

        // ldap is a known method. The save is not refused for the name, and
        // it needs a test like every other change.
        using var ldap = await server.SaveAsync(security => security["authenticationMethod"] = "ldap");
        (await ErrorOfAsync(ldap)).Should().Be(NeedsTest);

        (await server.ConfigAsync()).AuthenticationMethod.Should().Be("None");
    }
}
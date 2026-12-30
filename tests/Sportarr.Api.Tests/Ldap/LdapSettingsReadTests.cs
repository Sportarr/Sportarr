using System.Text.Json.Nodes;
using FluentAssertions;
using Sportarr.Api.Models;
using Sportarr.Api.Tests.SingleSignOn;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// The settings read of the LDAP block. The bind password never leaves the
/// server, and the block shows what the page needs for the method in use.
/// </summary>
public class LdapSettingsReadTests
{
    private static Action<Config> Install(string method, bool ssoAllowPassword, bool ldapAllowPassword, bool withPassword) =>
        config =>
        {
            config.AuthenticationMethod = method;
            config.SsoAllowPassword = ssoAllowPassword;
            config.LdapAllowPassword = ldapAllowPassword;
            if (withPassword)
            {
                SsoSignInTests.WithPassword(config, "owner", "correct horse");
            }
        };

    [Fact]
    public async Task The_block_is_in_the_read()
    {
        await using var server = await LdapTestServer.StartAsync();

        var ldap = (await server.SecurityAsync())["ldap"]!;

        ldap["host"]!.GetValue<string>().Should().Be("");
        ldap["port"]!.GetValue<int>().Should().Be(636);
        ldap["encryption"]!.GetValue<string>().Should().Be("ldaps");
        ldap["bindDn"]!.GetValue<string>().Should().Be("");
        ldap["bindPassword"]!.GetValue<string>().Should().Be("");
        ldap["baseDn"]!.GetValue<string>().Should().Be("");
        ldap["userFilter"]!.GetValue<string>().Should().Be("(uid={username})");
        ldap["idAttribute"]!.GetValue<string>().Should().Be("entryUUID");
        ldap["allowPassword"]!.GetValue<bool>().Should().BeFalse();
        ldap["accounts"]!.AsArray().Should().BeEmpty();
        ldap["passwordSet"]!.GetValue<bool>().Should().BeFalse();
        ldap["testId"].Should().BeNull("the test id is save only");
    }

    [Fact]
    public async Task The_bind_password_is_the_mask_and_the_stored_value_is_nowhere_in_the_answer()
    {
        const string stored = "rare-stored-bind-secret-331";
        await using var server = await LdapTestServer.StartAsync(config => config.LdapBindPassword = stored);

        var ldap = (await server.SecurityAsync())["ldap"]!;

        ldap["bindPassword"]!.GetValue<string>().Should().Be("••••••••");
        (await server.SettingsTextAsync()).Should().NotContain(stored);
        (await server.ConfigAsync()).LdapBindPassword.Should().Be(stored, "config.xml keeps it");
    }

    [Fact]
    public async Task The_accounts_are_those_of_the_directory_in_use()
    {
        const string otherKey = "ldap://ldap2.test/dc=example,dc=com#entryuuid";
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            config.LdapHost = LdapTestServer.Host;
            config.LdapBaseDn = LdapTestServer.BaseDn;
            config.LdapAccounts.Add(new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-jane", Label = "jane" });
            config.LdapAccounts.Add(new SsoAccount { ProviderKey = otherKey, Subject = "id-bob", Label = "bob" });
            config.LdapAccounts.Add(new SsoAccount { ProviderKey = LdapTestServer.DirectoryKey, Subject = "id-carol", Label = "carol" });
        });

        var accounts = (await server.SecurityAsync())["ldap"]!["accounts"]!.AsArray();

        accounts.Should().HaveCount(2);
        accounts.Select(account => account!["subject"]!.GetValue<string>())
            .Should().BeEquivalentTo(["id-jane", "id-carol"]);
    }

    [Theory]
    // method, sso flag, ldap flag, password stored, passwordSet, allowPassword
    [InlineData("ldap", false, true, true, true, true)]
    [InlineData("ldap", false, false, true, false, false)]
    [InlineData("ldap", false, false, false, false, false)]
    [InlineData("sso", true, false, true, true, true)]
    [InlineData("sso", false, false, true, false, false)]
    [InlineData("forms", false, false, true, false, true)]
    [InlineData("forms", false, false, false, false, false)]
    [InlineData("none", false, false, false, false, false)]
    public async Task PasswordSet_and_allowPassword_say_what_the_second_way_in_is(string method, bool ssoFlag,
        bool ldapFlag, bool withPassword, bool expectedPasswordSet, bool expectedAllowPassword)
    {
        await using var server = await LdapTestServer.StartAsync(Install(method, ssoFlag, ldapFlag, withPassword));

        var ldap = (await server.SecurityAsync())["ldap"]!;

        ldap["passwordSet"]!.GetValue<bool>().Should().Be(expectedPasswordSet);
        ldap["allowPassword"]!.GetValue<bool>().Should().Be(expectedAllowPassword);
    }
}
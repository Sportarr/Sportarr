using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Sportarr.Api.Services.Ldap;
using Sportarr.Api.Services.SingleSignOn;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// A wrong value here breaks the sign-in or sends the password to the wrong
/// place. Each rule of the contract has its row.
/// </summary>
public class LdapSettingsRulesTests
{
    private static readonly SsoSettingsRules.HostResolver HomeNetwork = (host, _) => Task.FromResult(host switch
    {
        "ldap.lan" => new[] { IPAddress.Parse("192.168.1.20") },
        "mixed.example" => new[] { IPAddress.Parse("192.168.1.20"), IPAddress.Parse("8.8.8.8") },
        "public.example" => new[] { IPAddress.Parse("8.8.8.8") },
        "empty.example" => Array.Empty<IPAddress>(),
        _ => throw new SocketException(),
    });

    private static LdapSettings Settings => new("ldap.test", 636, LdapSettings.Ldaps, "cn=search,dc=example,dc=com",
        "secret", "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");

    [Fact]
    public async Task Good_values_pass() =>
        (await LdapSettingsRules.CheckAsync(Settings, HomeNetwork)).Should().BeNull();

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task The_host_is_required(string host) =>
        (await LdapSettingsRules.CheckAsync(Settings with { Host = host }, HomeNetwork)).Should().Be("Host is required.");

    [Fact]
    public async Task The_host_is_at_most_255_characters() =>
        (await LdapSettingsRules.CheckAsync(Settings with { Host = new string('a', 256) }, HomeNetwork))
            .Should().Be("Host is too long.");

    [Theory]
    [InlineData("https://ldap.test")]
    [InlineData("ldap://ldap.test")]
    [InlineData("ldap.test/users")]
    [InlineData("ldap test")]
    [InlineData("ldap.\ntest")]
    public async Task The_host_is_a_bare_host_name_or_address(string host) =>
        (await LdapSettingsRules.CheckAsync(Settings with { Host = host }, HomeNetwork))
            .Should().Be("Host must be a host name or an IP address with no scheme, no path and no space.");

    [Theory]
    [InlineData("ldap.test")]
    [InlineData("192.168.1.20")]
    [InlineData("::1")]
    public async Task A_host_name_or_an_ip_address_passes(string host) =>
        (await LdapSettingsRules.CheckAsync(Settings with { Host = host }, HomeNetwork)).Should().BeNull();

    [Theory]
    [InlineData("ldap.test:636", "Host must not hold a port. Use the Port field.")]
    [InlineData("user@host", "Host must be a host name or an IP address with no scheme, no path and no space.")]
    [InlineData("[::1]", "Host must be a host name or an IP address with no scheme, no path and no space.")]
    public async Task The_host_rule_refuses_a_port_a_user_part_and_a_bracketed_address(string host, string expected) =>
        (await LdapSettingsRules.CheckAsync(Settings with { Host = host }, HomeNetwork))
            .Should().Be(expected);

    [Theory]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("192.168.1.10")]
    public async Task An_ip_address_host_passes_with_no_lookup(string host) =>
        (await LdapSettingsRules.CheckAsync(Settings with { Host = host }, HomeNetwork)).Should().BeNull();

    [Theory]
    [InlineData(1)]
    [InlineData(65535)]
    public async Task The_first_and_the_last_port_pass(int port) =>
        (await LdapSettingsRules.CheckAsync(Settings with { Port = port }, HomeNetwork)).Should().BeNull();

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public async Task The_port_is_a_number_from_1_to_65535(int port) =>
        (await LdapSettingsRules.CheckAsync(Settings with { Port = port }, HomeNetwork))
            .Should().Be("Port must be a number from 1 to 65535.");

    [Theory]
    [InlineData("")]
    [InlineData("LDAPS")]
    [InlineData("tls")]
    public async Task The_encryption_is_one_of_the_three_values(string encryption) =>
        (await LdapSettingsRules.CheckAsync(Settings with { Encryption = encryption }, HomeNetwork))
            .Should().Be("Encryption must be ldaps, starttls or none.");

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task The_base_dn_is_required(string baseDn) =>
        (await LdapSettingsRules.CheckAsync(Settings with { BaseDn = baseDn }, HomeNetwork)).Should().Be("Base DN is required.");

    [Fact]
    public async Task The_base_dn_is_at_most_2000_characters() =>
        (await LdapSettingsRules.CheckAsync(Settings with { BaseDn = new string('d', 2001) }, HomeNetwork))
            .Should().Be("Base DN is too long.");

    [Fact]
    public async Task The_user_filter_is_required() =>
        (await LdapSettingsRules.CheckAsync(Settings with { UserFilter = "" }, HomeNetwork))
            .Should().Be("User filter is required.");

    [Fact]
    public async Task The_user_filter_is_at_most_1000_characters() =>
        (await LdapSettingsRules.CheckAsync(Settings with { UserFilter = "(uid=" + new string('a', 1000) + "{username})" }, HomeNetwork))
            .Should().Be("User filter is too long.");

    [Fact]
    public async Task The_user_filter_holds_the_username_at_least_one_time() =>
        (await LdapSettingsRules.CheckAsync(Settings with { UserFilter = "(uid=jane)" }, HomeNetwork))
            .Should().Be("User filter must hold {username} at least one time.");

    [Theory]
    [InlineData("(uid={username}")]
    [InlineData("uid={username})")]
    [InlineData("((uid={username})")]
    public async Task The_user_filter_is_one_filter_in_balanced_parentheses(string filter) =>
        (await LdapSettingsRules.CheckAsync(Settings with { UserFilter = filter }, HomeNetwork))
            .Should().Be("User filter must start with ( and end with ), with balanced parentheses.");

    [Theory]
    [InlineData("(|(uid={username})(mail={username}))")]
    [InlineData("(&(uid={username})(objectClass=person))")]
    public async Task A_filter_with_more_places_for_the_username_passes(string filter) =>
        (await LdapSettingsRules.CheckAsync(Settings with { UserFilter = filter }, HomeNetwork)).Should().BeNull();

    [Theory]
    [InlineData("")]
    [InlineData("2entryUUID")]
    [InlineData("entry UUID")]
    [InlineData("entry/UUID")]
    [InlineData("entryUUID!")]
    public async Task The_id_attribute_is_one_attribute_name(string attribute) =>
        (await LdapSettingsRules.CheckAsync(Settings with { IdAttribute = attribute }, HomeNetwork))
            .Should().Be("ID attribute must be the name of one attribute in the directory, such as entryUUID.");

    [Fact]
    public async Task A_long_id_attribute_is_refused() =>
        (await LdapSettingsRules.CheckAsync(Settings with { IdAttribute = new string('a', 65) }, HomeNetwork))
            .Should().Be("ID attribute must be the name of one attribute in the directory, such as entryUUID.");

    [Theory]
    [InlineData("entryUUID")]
    [InlineData("gidNumber")]
    [InlineData("objectClass")]
    [InlineData("entry-UUID;x")]
    public async Task An_attribute_name_passes(string attribute) =>
        (await LdapSettingsRules.CheckAsync(Settings with { IdAttribute = attribute }, HomeNetwork)).Should().BeNull();

    [Fact]
    public async Task The_bind_dn_is_at_most_2000_characters() =>
        (await LdapSettingsRules.CheckAsync(Settings with { BindDn = "cn=" + new string('c', 2000) }, HomeNetwork))
            .Should().Be("Bind DN is too long.");

    [Fact]
    public async Task The_bind_password_is_at_most_1000_characters() =>
        (await LdapSettingsRules.CheckAsync(Settings with { BindPassword = new string('p', 1001) }, HomeNetwork))
            .Should().Be("Bind password is too long.");

    [Fact]
    public async Task A_bind_dn_needs_a_bind_password() =>
        (await LdapSettingsRules.CheckAsync(Settings with { BindPassword = "" }, HomeNetwork))
            .Should().Be("Enter a bind password for the bind DN, or leave the bind DN empty to search anonymously.");

    [Fact]
    public async Task A_bind_password_with_a_line_break_is_refused() =>
        (await LdapSettingsRules.CheckAsync(Settings with { BindPassword = "sec\nret" }, HomeNetwork))
            .Should().Be("Bind password must be plain text.");

    [Fact]
    public async Task A_bind_password_needs_a_bind_dn() =>
        (await LdapSettingsRules.CheckAsync(Settings with { BindDn = "" }, HomeNetwork))
            .Should().Be("Enter a bind DN for the bind password, or leave the bind password empty.");

    [Fact]
    public async Task An_empty_bind_dn_and_an_empty_bind_password_pass() =>
        (await LdapSettingsRules.CheckAsync(Settings with { BindDn = "", BindPassword = "" }, HomeNetwork)).Should().BeNull();

    public static TheoryData<string, Func<LdapSettings, LdapSettings>, string> TextsThatXmlCannotHold() => new()
    {
        { "a U+FFFE in the host", s => s with { Host = "ldap\uFFFE.test" }, "Host must be plain text." },
        { "a U+FFFE in the bind DN", s => s with { BindDn = "cn=search\uFFFE,dc=example,dc=com" }, "Bind DN must be plain text." },
        { "a U+FFFE in the bind password", s => s with { BindPassword = "sec\uFFFEret" }, "Bind password must be plain text." },
        { "a U+FFFE in the base DN", s => s with { BaseDn = "dc=example\uFFFE,dc=com" }, "Base DN must be plain text." },
        { "a U+FFFE in the user filter", s => s with { UserFilter = "(uid={username}\uFFFE)" }, "User filter must be plain text." },
    };

    [Theory]
    [MemberData(nameof(TextsThatXmlCannotHold))]
    public async Task Every_text_is_one_that_the_settings_file_can_hold(string what, Func<LdapSettings, LdapSettings> change, string expected) =>
        (await LdapSettingsRules.CheckAsync(change(Settings), HomeNetwork)).Should().Be(expected, what);

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.1.20")]
    [InlineData("ldap.lan")]
    public async Task With_encryption_none_a_host_on_the_own_network_passes(string host) =>
        (await LdapSettingsRules.CheckAsync(Settings with { Encryption = LdapSettings.None, Host = host }, HomeNetwork))
            .Should().BeNull();

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("public.example")]
    // One public address is enough. The name could lead there.
    [InlineData("mixed.example")]
    // A name that resolves to no address cannot be shown to be on the own network.
    [InlineData("empty.example")]
    public async Task With_encryption_none_a_public_host_is_refused(string host) =>
        (await LdapSettingsRules.CheckAsync(Settings with { Encryption = LdapSettings.None, Host = host }, HomeNetwork))
            .Should().Be("Host must be on your own network when Encryption is none.");

    [Fact]
    public async Task With_encryption_ldaps_any_host_passes() =>
        (await LdapSettingsRules.CheckAsync(Settings with { Host = "public.example" }, HomeNetwork)).Should().BeNull();

    [Fact]
    public async Task A_host_that_cannot_be_looked_up_is_not_called_a_wrong_value()
    {
        var error = await LdapSettingsRules.CheckAsync(
            Settings with { Encryption = LdapSettings.None, Host = "unknown.example" }, HomeNetwork);

        error.Should().Be("Host has a host name that Sportarr could not look up.");
        LdapSettingsRules.IsLookupFailure(error).Should().BeTrue();
        SsoSettingsRules.IsLookupFailure(error).Should().BeTrue("the single sign-on helper reads the same words");
    }
}
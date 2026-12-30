using FluentAssertions;
using Sportarr.Api.Models;
using Sportarr.Api.Services.Ldap;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// The directory key names the directory of an account, and the fingerprint
/// proves the values of a passed test.
/// </summary>
public class LdapSettingsTests
{
    private static LdapSettings Settings => new("LDAP.test", 636, LdapSettings.Ldaps, "cn=search,dc=example,dc=com",
        "bind-secret", "dc=Example,dc=com", "(uid={username})", "entryUUID", "Enabled");

    [Fact]
    public void The_directory_key_names_the_directory_of_an_account()
    {
        // The host goes in as lower case, the base DN as it was given, and
        // the ID attribute as lower case.
        Settings.DirectoryKey.Should().Be("ldap://ldap.test/dc=Example,dc=com#entryuuid");

        (Settings with { Host = "other.test" }).DirectoryKey.Should().NotBe(Settings.DirectoryKey);
        (Settings with { BaseDn = "dc=other,dc=com" }).DirectoryKey.Should().NotBe(Settings.DirectoryKey);
        (Settings with { IdAttribute = "gidNumber" }).DirectoryKey.Should().NotBe(Settings.DirectoryKey);
    }

    [Fact]
    public void Every_value_that_a_sign_in_uses_changes_the_fingerprint()
    {
        var changed = new[]
        {
            Settings with { Host = "other.test" },
            Settings with { Port = 389 },
            Settings with { Encryption = LdapSettings.StartTls },
            Settings with { BindDn = "cn=other,dc=example,dc=com" },
            Settings with { BindPassword = "another-secret" },
            Settings with { BaseDn = "dc=other,dc=com" },
            Settings with { UserFilter = "(mail={username})" },
            Settings with { IdAttribute = "gidNumber" },
            Settings with { CertificateValidation = "disabled" },
        };

        changed.Select(settings => settings.Fingerprint())
            .Should().OnlyHaveUniqueItems().And.NotContain(Settings.Fingerprint());
    }

    [Fact]
    public void The_same_values_give_the_same_fingerprint()
    {
        Settings.Fingerprint().Should().Be(Settings.Fingerprint());

        // Two values cannot run together into the fingerprint of other values.
        (Settings with { Host = "ab", BindDn = "c" }).Fingerprint()
            .Should().NotBe((Settings with { Host = "a", BindDn = "bc" }).Fingerprint());
    }

    [Fact]
    public void The_bind_password_keeps_the_spaces_it_was_given()
    {
        // A password can begin or end with a space. The trim that every
        // other value gets would change the password itself.
        var settings = LdapSettings.FromConfig(StoredConfig("ldap.test", " secret "));

        settings.BindPassword.Should().Be(" secret ");
    }

    [Fact]
    public void A_new_bind_password_keeps_its_spaces()
    {
        var settings = LdapSettings.FromBlock(
            new LdapSettingsBlock { BindPassword = " new " }, StoredConfig("ldap.test"), null, "MASK");

        settings.BindPassword.Should().Be(" new ");
    }

    [Fact]
    public void The_host_goes_in_as_lower_case()
    {
        // The fingerprint and the directory key read the host the same
        // way, whatever letter case config.xml holds.
        var upper = LdapSettings.FromConfig(StoredConfig(" LDAP.TEST "));
        var lower = LdapSettings.FromConfig(StoredConfig("ldap.test"));

        upper.Host.Should().Be("ldap.test");
        upper.DirectoryKey.Should().Be(lower.DirectoryKey);
        upper.Fingerprint().Should().Be(lower.Fingerprint());
    }

    private static Config StoredConfig(string host, string bindPassword = "stored-secret") => new()
    {
        LdapHost = host,
        LdapPort = 636,
        LdapEncryption = "ldaps",
        LdapBindDn = "cn=search,dc=example,dc=com",
        LdapBindPassword = bindPassword,
        LdapBaseDn = "dc=example,dc=com",
        LdapUserFilter = "(uid={username})",
        LdapIdAttribute = "entryUUID",
        CertificateValidation = "Enabled",
    };

    [Fact]
    public void The_settings_of_a_sign_in_come_from_the_stored_config()
    {
        var settings = LdapSettings.FromConfig(new Config
        {
            LdapHost = " ldap.test ",
            LdapPort = 389,
            LdapEncryption = "starttls",
            LdapBindDn = "cn=search,dc=example,dc=com",
            LdapBindPassword = "stored-secret",
            LdapBaseDn = "dc=example,dc=com",
            LdapUserFilter = "(uid={username})",
            LdapIdAttribute = "entryUUID",
            CertificateValidation = "Enabled",
        });

        settings.Host.Should().Be("ldap.test");
        settings.Port.Should().Be(389);
        settings.Encryption.Should().Be("starttls");
        settings.BindDn.Should().Be("cn=search,dc=example,dc=com");
        settings.BindPassword.Should().Be("stored-secret");
        settings.BaseDn.Should().Be("dc=example,dc=com");
        settings.UserFilter.Should().Be("(uid={username})");
        settings.IdAttribute.Should().Be("entryUUID");
        settings.CertificateValidation.Should().Be("enabled");
    }

    [Fact]
    public void A_save_block_keeps_the_stored_value_for_a_null_and_for_the_mask()
    {
        var stored = new Config
        {
            LdapHost = "ldap.test",
            LdapPort = 636,
            LdapEncryption = "ldaps",
            LdapBindDn = "cn=search,dc=example,dc=com",
            LdapBindPassword = "stored-secret",
            LdapBaseDn = "dc=example,dc=com",
            LdapUserFilter = "(uid={username})",
            LdapIdAttribute = "entryUUID",
            CertificateValidation = "Enabled",
        };

        var kept = LdapSettings.FromBlock(new LdapSettingsBlock { BindPassword = "MASK" }, stored, null, "MASK");
        kept.BindPassword.Should().Be("stored-secret");
        kept.Host.Should().Be("ldap.test");
        kept.CertificateValidation.Should().Be("enabled");
        kept.Fingerprint().Should().Be(LdapSettings.FromConfig(stored).Fingerprint());

        var replaced = LdapSettings.FromBlock(
            new LdapSettingsBlock { BindPassword = "new-secret", Host = " ldap2.test ", Port = 389 }, stored, "Disabled", "MASK");
        replaced.BindPassword.Should().Be("new-secret");
        replaced.Host.Should().Be("ldap2.test");
        replaced.Port.Should().Be(389);
        replaced.CertificateValidation.Should().Be("disabled");

        LdapSettings.FromBlock(null, stored, null, "MASK").Fingerprint()
            .Should().Be(LdapSettings.FromConfig(stored).Fingerprint());
    }
}
using System.Text;
using FluentAssertions;
using Novell.Directory.Ldap;
using Sportarr.Api.Services.Ldap;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// The ID value of one entry. One value only, text that config.xml can
/// hold, the hex form for an ID that comes from bytes, and 256
/// characters at most for the whole ID. The entries are made in the
/// test, no server runs.
/// </summary>
public class NovellLdapDirectoryIdTests
{
    private const string Dn = "uid=jane,dc=example,dc=com";

    private static LdapSettings Settings(string idAttribute = "entryUUID") =>
        new("ldap.test", 636, LdapSettings.Ldaps, "", "", "dc=example,dc=com", "(uid={username})", idAttribute, "enabled");

    private static LdapEntry Entry(LdapAttribute attribute) =>
        new(Dn, new LdapAttributeSet { { attribute.Name, attribute } });

    [Fact]
    public void The_text_of_the_id_attribute_is_the_id()
    {
        var lookup = NovellLdapDirectory.LookupOf(Entry(new LdapAttribute("entryUUID", "id-jane")), Settings());

        lookup.Should().Be(new LdapLookup.Found(Dn, "id-jane"));
    }

    [Theory]
    [InlineData("objectGUID")]
    [InlineData("OBJECTGUID")]
    public void ObjectGUID_is_hex_whatever_the_letter_case(string attributeName)
    {
        var bytes = new byte[] { 0xAB, 0xCD, 0xEF, 0x01 };
        var lookup = NovellLdapDirectory.LookupOf(
            Entry(new LdapAttribute(attributeName, bytes)), Settings("objectGUID"));

        lookup.Should().Be(new LdapLookup.Found(Dn, "hex:abcdef01"));
    }

    [Fact]
    public void Bytes_that_are_no_utf8_text_are_hex()
    {
        // The byte 0xFF is no valid UTF-8 start byte.
        var bytes = new byte[] { 0x61, 0xFF, 0x62 };
        var lookup = NovellLdapDirectory.LookupOf(Entry(new LdapAttribute("entryUUID", bytes)), Settings());

        lookup.Should().Be(new LdapLookup.Found(Dn, "hex:61ff62"));
    }

    [Fact]
    public void An_entry_with_no_id_attribute_is_no_id()
    {
        var entry = new LdapEntry(Dn, new LdapAttributeSet { { "uid", new LdapAttribute("uid", "jane") } });

        NovellLdapDirectory.LookupOf(entry, Settings()).Should().Be(new LdapLookup.NoId(Dn));
    }

    [Fact]
    public void An_empty_value_is_no_id()
    {
        var lookup = NovellLdapDirectory.LookupOf(Entry(new LdapAttribute("entryUUID", "")), Settings());

        lookup.Should().Be(new LdapLookup.NoId(Dn));
    }

    [Fact]
    public void Two_values_are_no_id_because_the_order_is_not_fixed()
    {
        var attribute = new LdapAttribute("entryUUID", new[] { "id-jane", "id-other" });

        NovellLdapDirectory.LookupOf(Entry(attribute), Settings()).Should().Be(new LdapLookup.NoId(Dn));
    }

    [Fact]
    public void An_attribute_name_in_another_letter_case_is_found()
    {
        // The settings hold entryUUID, the server answers ENTRYUUID.
        var lookup = NovellLdapDirectory.LookupOf(
            Entry(new LdapAttribute("ENTRYUUID", "id-jane")), Settings());

        lookup.Should().Be(new LdapLookup.Found(Dn, "id-jane"));
    }

    [Fact]
    public void Text_that_config_xml_cannot_hold_is_hex()
    {
        // U+0001 is a control character. The ID goes into config.xml, so
        // text that the file cannot hold becomes hex.
        var bytes = Encoding.UTF8.GetBytes("id\u0001jane");
        var lookup = NovellLdapDirectory.LookupOf(Entry(new LdapAttribute("entryUUID", bytes)), Settings());

        lookup.Should().Be(new LdapLookup.Found(Dn, "hex:" + Convert.ToHexString(bytes).ToLowerInvariant()));
    }

    [Fact]
    public void The_bytes_FF_and_the_text_ff_give_different_ids()
    {
        // The byte 0xFF is no valid UTF-8 text, so it reads as hex. The
        // text ff stays text. The two values are two different IDs.
        var fromBytes = NovellLdapDirectory.LookupOf(
            Entry(new LdapAttribute("entryUUID", new byte[] { 0xFF })), Settings());
        var fromText = NovellLdapDirectory.LookupOf(
            Entry(new LdapAttribute("entryUUID", "ff")), Settings());

        fromBytes.Should().Be(new LdapLookup.Found(Dn, "hex:ff"));
        fromText.Should().Be(new LdapLookup.Found(Dn, "ff"));
    }

    [Theory]
    [InlineData("hex:ff")]
    [InlineData("HEX:ff")]
    [InlineData("Hex:abcdef")]
    public void A_text_value_that_begins_with_hex_is_no_id(string value)
    {
        // It could not be told from the hex form, so it is no ID.
        var lookup = NovellLdapDirectory.LookupOf(Entry(new LdapAttribute("entryUUID", value)), Settings());

        lookup.Should().Be(new LdapLookup.NoId(Dn));
    }

    [Fact]
    public void The_256_characters_hold_for_the_whole_id_in_the_hex_form()
    {
        // The hex form carries four characters of prefix. 126 bytes give
        // 252 hex characters and 256 in all, so it stays. 127 bytes give
        // 254 and 258, so it is no ID.
        var kept = NovellLdapDirectory.LookupOf(
            Entry(new LdapAttribute("objectGUID", new byte[126])), Settings("objectGUID"));
        var tooLong = NovellLdapDirectory.LookupOf(
            Entry(new LdapAttribute("objectGUID", new byte[127])), Settings("objectGUID"));

        kept.Should().Be(new LdapLookup.Found(Dn, "hex:" + new string('0', 252)));
        tooLong.Should().Be(new LdapLookup.NoId(Dn));
    }

    [Fact]
    public void An_id_of_257_characters_is_no_id()
    {
        var lookup = NovellLdapDirectory.LookupOf(
            Entry(new LdapAttribute("entryUUID", new string('x', 257))), Settings());

        lookup.Should().Be(new LdapLookup.NoId(Dn));
    }

    [Fact]
    public void An_id_of_256_characters_is_kept()
    {
        var text = new string('x', 256);
        var lookup = NovellLdapDirectory.LookupOf(Entry(new LdapAttribute("entryUUID", text)), Settings());

        lookup.Should().Be(new LdapLookup.Found(Dn, text));
    }
}
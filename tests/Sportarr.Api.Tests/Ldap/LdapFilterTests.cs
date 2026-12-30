using FluentAssertions;
using Sportarr.Api.Services.Ldap;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// The typed username goes into the filter as text. A username that holds
/// filter syntax must not change what the filter searches for.
/// </summary>
public class LdapFilterTests
{
    public static TheoryData<char, string> FiveCharacters() => new()
    {
        { '*', "\\2a" },
        { '(', "\\28" },
        { ')', "\\29" },
        { '\\', "\\5c" },
        { '\0', "\\00" },
    };

    [Theory]
    [MemberData(nameof(FiveCharacters))]
    public void The_five_characters_get_their_escape(char character, string expected) =>
        LdapFilter.Escape(character.ToString()).Should().Be(expected);

    [Fact]
    public void A_username_cannot_change_the_filter() =>
        LdapFilter.ForUser("(uid={username})", "a*)(uid=*").Should().Be("(uid=a\\2a\\29\\28uid=\\2a)");

    [Fact]
    public void Every_place_of_the_username_is_filled() =>
        LdapFilter.ForUser("(|(uid={username})(mail={username}))", "jane")
            .Should().Be("(|(uid=jane)(mail=jane))");

    [Fact]
    public void A_username_that_holds_the_marker_stays_text()
    {
        // The marker in the username is text of the username. One pass
        // fills every {username}, and the answer holds the text as it is.
        LdapFilter.Escape("{username}").Should().Be("{username}");
        LdapFilter.ForUser("(uid={username})", "{username}").Should().Be("(uid={username})");
    }

    [Fact]
    public void A_username_that_holds_an_escape_stays_text()
    {
        // The backslash is escaped, so the server reads the text \29 as
        // text and not as a closing parenthesis.
        LdapFilter.ForUser("(uid={username})", "\\29").Should().Be("(uid=\\5c29)");
    }

    [Fact]
    public void Other_text_stays_as_it_is()
    {
        LdapFilter.Escape("Jane Ölsén 日本").Should().Be("Jane Ölsén 日本");
        LdapFilter.ForUser("(&(uid={username})(objectClass=person))", "jane.doe")
            .Should().Be("(&(uid=jane.doe)(objectClass=person))");
    }
}
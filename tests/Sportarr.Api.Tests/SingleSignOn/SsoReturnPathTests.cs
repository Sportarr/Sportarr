using System.Buffers.Text;
using FluentAssertions;
using Sportarr.Api.Services.SingleSignOn;

namespace Sportarr.Api.Tests.SingleSignOn;

/// <summary>
/// The return path comes from the address bar. A link from another site can
/// set it, so it must never lead off this Sportarr.
/// </summary>
public class SsoReturnPathTests
{
    [Theory]
    [InlineData("/leagues", "", "/leagues")]
    [InlineData("/settings/general", "", "/settings/general")]
    [InlineData("/calendar?view=month&day=2026-12-27", "", "/calendar?view=month&day=2026-12-27")]
    [InlineData("/leagues/4391", "/sportarr", "/sportarr/leagues/4391")]
    [InlineData("/", "/sportarr", "/sportarr/")]
    // A percent code is at home after the "?".
    [InlineData("/search?q=a%2Db", "", "/search?q=a%2Db")]
    [InlineData("/calendar?day=2026%2D12%2D27&view=week", "/sportarr", "/sportarr/calendar?day=2026%2D12%2D27&view=week")]
    // A dot inside a name is part of the name.
    [InlineData("/files/report.v2", "", "/files/report.v2")]
    [InlineData("/leagues/..x/...", "", "/leagues/..x/...")]
    public void A_page_path_is_kept_and_gets_the_url_base(string returnUrl, string urlBase, string expected)
    {
        SsoReturnPath.Normalize(returnUrl, urlBase).Should().Be(expected);
    }

    [Theory]
    [InlineData("/sportarr/leagues", "/sportarr", "/sportarr/leagues")]
    [InlineData("/sportarr", "/sportarr", "/sportarr/")]
    [InlineData("/Sportarr/leagues", "/sportarr", "/sportarr/leagues")]
    // The base is a whole path part. A path that only starts with the same letters is not under it.
    [InlineData("/sportarrx", "/sportarr", "/sportarr/sportarrx")]
    public void A_path_that_already_holds_the_url_base_does_not_get_it_twice(string returnUrl, string urlBase, string expected)
    {
        SsoReturnPath.Normalize(returnUrl, urlBase).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("leagues")]
    [InlineData("https://evil.example/")]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    [InlineData("\\\\evil.example")]
    [InlineData("/leagues//evil.example")]
    // A browser drops the tab, and two slashes are left.
    [InlineData("/%09/evil.example")]
    [InlineData("/%0a/evil.example")]
    [InlineData("/%0D/evil.example")]
    [InlineData("/%2F%2Fevil.example")]
    [InlineData("/%2f/evil.example")]
    [InlineData("/%5Cevil.example")]
    [InlineData("/%00")]
    [InlineData("/%7F")]
    [InlineData("/%20x")]
    // A second decode would make a slash from this.
    [InlineData("/%252Fevil.example")]
    [InlineData("/%")]
    [InlineData("/%2")]
    [InlineData("/%zz")]
    [InlineData("/leagues\n")]
    [InlineData("/leagues\t/x")]
    [InlineData("/a b")]
    [InlineData("/a\"b")]
    [InlineData("/a<b")]
    [InlineData("/a'b")]
    [InlineData("/a#b")]
    [InlineData("/a@evil.example")]
    [InlineData("/a:b")]
    [InlineData("/a;b")]
    [InlineData("/api")]
    [InlineData("/api/")]
    [InlineData("/API/settings")]
    [InlineData("/api?x=1")]
    [InlineData("/api/auth/sso/start")]
    // A browser takes "." and ".." out of a path. The path is then under /api, or outside the URL base.
    [InlineData("/x/../api/settings")]
    [InlineData("/./api/settings")]
    [InlineData("/../other")]
    [InlineData("/..")]
    [InlineData("/leagues/..")]
    [InlineData("/leagues/.")]
    // A browser reads the code for a dot as a dot, and the code for a letter as the letter.
    [InlineData("/%2e%2e/api/settings")]
    [InlineData("/%2E%2E/api/settings")]
    [InlineData("/.%2e/api/settings")]
    [InlineData("/x/%2e/y")]
    [InlineData("/%61pi/settings")]
    [InlineData("/a%70i/x")]
    [InlineData("/%41PI/x")]
    [InlineData("/league%2Dname")]
    // After the "?", a page can pass the text on as an address.
    [InlineData("/leagues?next=%2F%2Fevil.example")]
    [InlineData("/leagues?next=%5Cevil.example")]
    [InlineData("/leagues?next=%09")]
    [InlineData("/leagues?next=%00")]
    [InlineData("/leagues?next=%252F")]
    [InlineData("/leagues?next=%zz")]
    [InlineData("/leagues?next=%2")]
    public void Anything_else_becomes_the_start_page(string? returnUrl)
    {
        SsoReturnPath.Normalize(returnUrl, "").Should().Be("/");
        SsoReturnPath.Normalize(returnUrl, "/sportarr").Should().Be("/sportarr/");
    }

    [Fact]
    public void A_page_whose_name_starts_like_the_api_is_still_a_page()
    {
        SsoReturnPath.Normalize("/apidocs", "").Should().Be("/apidocs");
    }

    [Fact]
    public void A_very_long_path_becomes_the_start_page()
    {
        SsoReturnPath.Normalize("/" + new string('a', 2000), "").Should().Be("/");
        SsoReturnPath.Normalize("/" + new string('a', 1999), "").Should().HaveLength(2000);
    }

    [Fact]
    public void The_code_challenge_matches_the_example_of_rfc_7636()
    {
        // RFC 7636, appendix B.
        var octets = new byte[]
        {
            116, 24, 223, 180, 151, 153, 224, 37, 79, 250, 96, 125, 216, 173, 187, 186,
            22, 212, 37, 77, 105, 214, 191, 240, 91, 88, 5, 88, 83, 132, 141, 121,
        };
        var verifier = Base64Url.EncodeToString(octets);

        verifier.Should().Be("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk");
        SsoTokens.Challenge(verifier).Should().Be("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM");
    }

    [Fact]
    public void A_random_value_has_43_characters_that_are_safe_in_an_address()
    {
        var values = Enumerable.Range(0, 50).Select(_ => SsoTokens.Random()).ToList();

        values.Should().OnlyHaveUniqueItems();
        values.Should().OnlyContain(v => v.Length == 43 && v.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'));
    }

    [Fact]
    public void Two_texts_are_the_same_only_when_both_are_there_and_equal()
    {
        SsoTokens.SameText("abc", "abc").Should().BeTrue();
        SsoTokens.SameText("abc", "abd").Should().BeFalse();
        SsoTokens.SameText("abc", "abcd").Should().BeFalse();
        SsoTokens.SameText(null, null).Should().BeFalse();
        SsoTokens.SameText("abc", null).Should().BeFalse();
    }
}

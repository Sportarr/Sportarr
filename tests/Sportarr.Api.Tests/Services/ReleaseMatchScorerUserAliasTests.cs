using FluentAssertions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// A release that names both teams by the aliases the user added must score
/// like one that uses the main team names (Sportarr#523).
/// </summary>
public class ReleaseMatchScorerUserAliasTests
{
    private const string IssueTitle = "Чемпионат Англии 2026-2027 / 15-й тур / Фулхэм - Брентфорд / Canal+ Sport HD [12.12.2026, Футбол, IPTV/1080p/50fps, MKV/H.264, RU/EN] RUS";

    private static Event Match(string home, string homeAliases, string away, string awayAliases) => new()
    {
        Title = $"{home} vs {away}",
        Sport = "Soccer",
        Season = "2026-2027",
        EventDate = new DateTime(2026, 12, 12, 15, 0, 0, DateTimeKind.Utc),
        BroadcastDate = new DateTime(2026, 12, 12),
        BroadcastDateVerified = true,
        HomeTeamId = 1,
        AwayTeamId = 2,
        HomeTeamName = home,
        AwayTeamName = away,
        HomeTeam = new Team { Name = home, UserAliases = homeAliases },
        AwayTeam = new Team { Name = away, UserAliases = awayAliases },
        League = new League { Name = "English Premier League", Sport = "Soccer" }
    };

    private static int Score(string title, Event evt) => new ReleaseMatchScorer().CalculateMatchScore(title, evt);

    [Theory]
    [InlineData(IssueTitle)]
    [InlineData("Fulham - Брентфорд [12.12.2026, 1080p]")]
    public void BothTeamsNamed_ByAlias_Matches(string title)
    {
        Score(title, Match("Fulham", "Фулхэм", "Brentford", "Брентфорд"))
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Theory]
    [InlineData("Paris Saint-Germain", "ПСЖ", "Liverpool", "Ливерпуль", "ПСЖ - Ливерпуль [12.12.2026, 1080p]")]
    [InlineData("Chelsea", "첼시", "Arsenal", "아스널", "첼시 vs 아스널 2026.12.12 1080p")]
    [InlineData("Fulham", "Cottagers|Фулхэм", "Brentford", "Bees, Брентфорд", "Фулхэм - Брентфорд [12.12.2026, 1080p]")]
    public void ShortOrListedAlias_NamingBothTeams_Matches(string home, string homeAliases, string away, string awayAliases, string title)
    {
        Score(title, Match(home, homeAliases, away, awayAliases))
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Theory]
    [InlineData("Фулхэм - Арсенал [12.12.2026, 1080p]")]
    [InlineData("Фулхэмский - Брентфордский [12.12.2026, 1080p]")]
    [InlineData("Фулхэм - Брентфорд [19.12.2026, 1080p]")]
    public void AnotherGame_NamedWithAnAlias_IsRejected(string title)
    {
        Score(title, Match("Fulham", "Фулхэм", "Brentford", "Брентфорд")).Should().Be(0);
    }

    [Fact]
    public void OneName_InsideTheOtherTeamsAlias_DoesNotCountForBoth()
    {
        var evt = Match("Real Madrid", "Реал", "Real Sociedad", "Реал Сосьедад");

        Score("Реал Сосьедад - Барселона 2026-2027 / 15-й тур", evt).Should().Be(0);
    }
}

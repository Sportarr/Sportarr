using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

public class EventQueryServiceWrestlingTests
{
    private static EventQueryService CreateService() =>
        new(NullLogger<EventQueryService>.Instance);

    [Fact]
    public void BuildEventQueries_WweWeeklyShow_UsesDateNotEpisodeNumber()
    {
        var service = CreateService();
        var evt = new Event
        {
            Title = "SmackDown #1377",
            Sport = "Wrestling",
            EventDate = new DateTime(2026, 1, 9, 0, 0, 0, DateTimeKind.Utc),
            League = new League { Name = "WWE", Sport = "Wrestling" },
        };

        var queries = service.BuildEventQueries(evt);

        // Date-based org + show query, the format that actually returns results.
        queries.Should().Contain("WWE SmackDown 2026 01 09");
        // The episode number from the title ("#1377") must never leak into a query.
        queries.Should().NotContain(q => q.Contains("1377"));
    }

    [Fact]
    public void BuildEventQueries_WweWeeklyShow_UsesOnlyExactDate()
    {
        var service = CreateService();
        var evt = new Event
        {
            Title = "Monday Night Raw #1500",
            Sport = "Wrestling",
            EventDate = new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc),
            League = new League { Name = "WWE", Sport = "Wrestling" },
        };

        var queries = service.BuildEventQueries(evt);

        queries.Should().Equal("WWE Raw 2026 03 02");
        queries.Should().NotContain(q => q.Contains("1500"));
    }

    [Theory]
    [InlineData("ROH", "Final Battle", "2026-12-05 01:00", "2026-12-04", "ROH Final Battle 2026")]
    [InlineData("NJPW", "World Tag League Day 16", "2026-12-13", "2026-12-13", "NJPW World Tag League Day 16 2026")]
    [InlineData("Stardom", "Nighter In Korakuen", "2026-12-10", "2026-12-10", "Stardom Nighter In Korakuen 2026")]
    [InlineData("RevPro", "Live In London 114", "2026-12-06", "2026-12-06", "RevPro Live In London 114 2026")]
    [InlineData("RevPro", "Contenders", "2026-12-05", "2026-12-05", "RevPro Contenders 2026")]
    // A Grand Prix in the title must not pull a promotion's event into the
    // motorsport builder before the wrestling check runs.
    [InlineData("Stardom", "5STAR Grand Prix Day 15", "2026-08-18", "2026-08-18", "Stardom 5STAR Grand Prix Day 15 2026")]
    [InlineData("wXw", "Pro Wrestling Grand Prix Day 3", "2026-09-27", "2026-09-27", "wXw Pro Wrestling Grand Prix Day 3 2026")]
    [InlineData("CMLL", "Grand Prix Internacional", "2026-08-07", "2026-08-07", "CMLL Grand Prix Internacional 2026")]
    [InlineData("RevPro", "Womens Grand Prix Show 1", "2026-07-25", "2026-07-25", "RevPro Womens Grand Prix Show 1 2026")]
    public void CombatLeaguesNamedForPromotions_GetPrefixedQueries(
        string leagueName, string title, string eventDate, string broadcastDate, string expectedQuery)
    {
        var evt = new Event
        {
            Title = title,
            Sport = "Combat",
            EventDate = DateTime.SpecifyKind(
                DateTime.Parse(eventDate, CultureInfo.InvariantCulture), DateTimeKind.Utc),
            BroadcastDate = DateTime.Parse(broadcastDate, CultureInfo.InvariantCulture),
            League = new League { Name = leagueName, Sport = "Combat" },
        };

        CreateService().BuildEventQueries(evt).Should().Equal(expectedQuery);
    }

    [Fact]
    public void RohHonorClubWeeklyShow_QueriesByDateUnderCombatLeague()
    {
        var evt = new Event
        {
            Title = "HonorClub #194 Black Friday",
            Sport = "Combat",
            EventDate = new DateTime(2026, 11, 27, 0, 0, 0, DateTimeKind.Utc),
            BroadcastDate = new DateTime(2026, 11, 27),
            League = new League { Name = "ROH", Sport = "Combat" },
        };

        var queries = CreateService().BuildEventQueries(evt);

        queries.Should().Equal("ROH Honor Club 2026 11 27");
        queries.Should().NotContain(q => q.Contains("194"));
    }

    [Fact]
    public void RpwLeagueName_ResolvesToRevProOrg()
    {
        EventQueryService.ResolveWrestlingOrg("RPW", "").Should().Be("RevPro");
    }

    [Theory]
    [InlineData("ROH", true)]
    [InlineData("NJPW", true)]
    [InlineData("Stardom", true)]
    [InlineData("RevPro", true)]
    [InlineData("RPW", true)]
    [InlineData("wXw", true)]
    [InlineData("DDT Pro", true)]
    [InlineData("EuroHockey Championship", false)]
    [InlineData("Vietnam Basketball Association", false)]
    [InlineData("UFC", false)]
    public void PromotionAliasRouting_MatchesWholeWordsOnly(string leagueName, bool expected)
    {
        EventQueryService.MatchesWrestlingPromotion(leagueName).Should().Be(expected);
    }
}

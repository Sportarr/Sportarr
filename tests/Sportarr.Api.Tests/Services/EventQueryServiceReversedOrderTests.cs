using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

public class EventQueryServiceReversedOrderTests
{
    private static EventQueryService CreateService() =>
        new(NullLogger<EventQueryService>.Instance);

    private static Event CollegeEvent() => new()
    {
        Title = "South Florida vs Old Dominion",
        Sport = "Football",
        EventDate = new DateTime(2025, 12, 17, 0, 0, 0, DateTimeKind.Utc),
        League = new League { Name = "NCAA Division 1", Sport = "Football" },
    };

    [Fact]
    public void CollegeFootball_NameColumnsOnly_UsesMeasuredQuery()
    {
        var service = CreateService();
        var evt = CollegeEvent();
        evt.HomeTeamName = "South Florida";
        evt.AwayTeamName = "Old Dominion";

        var queries = service.BuildEventQueries(evt);

        queries.Should().Equal("NCAAF 2025 South Florida Old Dominion");
    }

    [Fact]
    public void CollegeFootball_NoTeamData_DerivesMeasuredQueryFromTitle()
    {
        var service = CreateService();
        var evt = CollegeEvent();

        var queries = service.BuildEventQueries(evt);

        queries.Should().Equal("NCAAF 2025 South Florida Old Dominion");
    }

    [Fact]
    public void CollegeFootball_NavigationsOnly_UsesMeasuredQuery()
    {
        var service = CreateService();
        var evt = CollegeEvent();
        evt.HomeTeam = new Team { Name = "South Florida", Sport = "Football" };
        evt.AwayTeam = new Team { Name = "Old Dominion", Sport = "Football" };

        var queries = service.BuildEventQueries(evt);

        queries.Should().Equal("NCAAF 2025 South Florida Old Dominion");
    }

    [Fact]
    public void Boxing_MatchupTitle_UsesOneSurnamePairQuery()
    {
        var service = CreateService();
        var evt = new Event
        {
            Title = "Fabio Wardley vs Daniel Dubois",
            Sport = "Boxing",
            EventDate = new DateTime(2026, 5, 9, 0, 0, 0, DateTimeKind.Utc),
            League = new League { Name = "Boxing", Sport = "Boxing" },
        };

        var queries = service.BuildEventQueries(evt);

        queries.Should().Equal("Wardley vs Dubois");
    }

    [Fact]
    public void Ucl_ManchesterCity_AddsShortClubQuery()
    {
        var service = CreateService();
        var evt = new Event
        {
            Title = "Manchester City vs Real Madrid",
            Sport = "Soccer",
            EventDate = new DateTime(2026, 3, 17, 0, 0, 0, DateTimeKind.Utc),
            HomeTeamName = "Manchester City",
            AwayTeamName = "Real Madrid",
            League = new League { Name = "UEFA Champions League", Sport = "Soccer" },
        };

        var queries = service.BuildEventQueries(evt);

        queries.Should().Contain("Manchester City vs Real Madrid");
        queries.Should().Contain("Real Madrid vs Manchester City");
        queries.Should().Contain("Man City vs Real Madrid");
    }

    [Fact]
    public void Ucl_NoShortNameEntry_AddsNoExtraQuery()
    {
        var service = CreateService();
        var evt = new Event
        {
            Title = "Arsenal vs Real Madrid",
            Sport = "Soccer",
            EventDate = new DateTime(2026, 3, 17, 0, 0, 0, DateTimeKind.Utc),
            HomeTeamName = "Arsenal",
            AwayTeamName = "Real Madrid",
            League = new League { Name = "UEFA Champions League", Sport = "Soccer" },
        };

        var queries = service.BuildEventQueries(evt);

        queries.Should().Equal("Arsenal vs Real Madrid", "Real Madrid vs Arsenal");
    }

    [Fact]
    public void Fighting_NumberedCard_AddsBothSurnameOrdersAfterCardQuery()
    {
        var service = CreateService();
        var evt = new Event
        {
            Title = "UFC 299: O'Malley vs Vera",
            Sport = "MMA",
            EventDate = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc),
            League = new League { Name = "UFC", Sport = "MMA" },
        };

        var queries = service.BuildEventQueries(evt);

        queries[0].Should().Be("UFC 299");
        var surnameIdx = queries.FindIndex(q => q.Contains("vs", StringComparison.OrdinalIgnoreCase) && !q.StartsWith("UFC", StringComparison.OrdinalIgnoreCase));
        surnameIdx.Should().BePositive();
        var reversedExists = queries.Exists(q => q.Split(" vs ") is { Length: 2 } p && queries.Contains($"{p[1]} vs {p[0]}"));
        reversedExists.Should().BeTrue();
    }
}

using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Xunit;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Rugby indexers can title a release "Bath Rugby v Bristol Bears" while the
/// "vs" query returns nothing. A rugby event without a release-name rule now
/// gets the "v" spelling by default, and a custom template can ask for
/// either spelling.
/// </summary>
public class EventQueryServiceSeparatorTokenTests
{
    private static EventQueryService Service() =>
        new(NullLogger<EventQueryService>.Instance);

    // The real values from the reporter's league: a "Bath Rugby vs Bristol
    // Bears" event in English Prem Rugby, the pairing the indexer names with
    // a single "v".
    private static Event BristolBearsRugbyEvent() => new()
    {
        Title = "Bath Rugby vs Bristol Bears",
        Sport = "Rugby",
        EventDate = new DateTime(2026, 12, 4, 19, 45, 0, DateTimeKind.Utc),
        League = new League { Name = "English Prem Rugby", Sport = "Rugby" },
        HomeTeamName = "Bath Rugby",
        AwayTeamName = "Bristol Bears",
    };

    [Fact]
    public void SeparatorTokens_ExpandToTheWordEachOneNames()
    {
        var query = Service().BuildQueryFromTemplate(
            "{HomeTeam} {v} {AwayTeam} and {HomeTeam} {vs} {AwayTeam} and {HomeTeam} v {AwayTeam}",
            BristolBearsRugbyEvent());

        query.Should().Be("Bath Rugby v Bristol Bears and Bath Rugby vs Bristol Bears and Bath Rugby v Bristol Bears");
    }

    [Fact]
    public void BuildEventQueries_LeagueTemplateWithVToken_SendsTheVQuery()
    {
        var queries = Service().BuildEventQueries(
            BristolBearsRugbyEvent(), null, "{HomeTeam} {v} {AwayTeam}");

        queries.Should().Equal("Bath Rugby v Bristol Bears");
    }

    [Fact]
    public void BuildEventQueries_NoTemplate_RugbyEventGetsTheDefaultVQuery()
    {
        var queries = Service().BuildEventQueries(BristolBearsRugbyEvent());

        // Equal pins the full list. Contain checks one needle and turns
        // the extra strings into a failure message.
        queries.Should().Equal(
            "Bath Rugby vs Bristol Bears",
            "Bristol Bears vs Bath Rugby",
            "Bath Rugby v Bristol Bears");
    }

    [Fact]
    public void BuildEventQueries_NoTemplate_RugbyEventWithoutTeamColumns_StillGetsTheDefaultVQuery()
    {
        // The title-split fallback exists for events sync wrote no name columns
        // for. The "v" query must use the pair the reversed query used, so it
        // comes from the title here too.
        var evt = new Event
        {
            Title = "Bath Rugby vs Bristol Bears",
            Sport = "Rugby",
            EventDate = new DateTime(2026, 12, 4, 19, 45, 0, DateTimeKind.Utc),
            League = new League { Name = "English Prem Rugby", Sport = "Rugby" },
        };

        var queries = Service().BuildEventQueries(evt);

        queries.Should().Equal(
            "Bath Rugby vs Bristol Bears",
            "Bristol Bears vs Bath Rugby",
            "Bath Rugby v Bristol Bears");
    }

    [Fact]
    public void BuildEventQueries_NoTemplate_RugbyLeagueSport_StillGetsTheDefaultVQuery()
    {
        // The routing rule that filed this event as a team sport matches any
        // sport containing "rugby", so the default "v" query must too, not just
        // the bare word "Rugby".
        var evt = BristolBearsRugbyEvent();
        evt.Sport = "Rugby League";
        evt.League!.Sport = "Rugby League";

        var queries = Service().BuildEventQueries(evt);

        queries.Should().Equal(
            "Bath Rugby vs Bristol Bears",
            "Bristol Bears vs Bath Rugby",
            "Bath Rugby v Bristol Bears");
    }
}
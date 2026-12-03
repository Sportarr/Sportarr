using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Release groups shorten club names ("Man City" for "Manchester City").
/// Validation must accept those forms or the release never comes back.
/// Covers the issue's exact release and the wrong-opponent / wrong-date guards.
/// </summary>
public class ClubShortNameMatchingTests
{
    private readonly ReleaseMatchingService _matcher;

    public ClubShortNameMatchingTests()
    {
        var parser = new SportsFileNameParser(NullLogger<SportsFileNameParser>.Instance);
        var partDetector = new EventPartDetector(NullLogger<EventPartDetector>.Instance);
        _matcher = new ReleaseMatchingService(
            NullLogger<ReleaseMatchingService>.Instance,
            parser,
            partDetector);
    }

    private static Event UclEvent() => new()
    {
        Id = 13,
        Title = "Manchester City vs Real Madrid",
        Sport = "Soccer",
        HomeTeamName = "Manchester City",
        AwayTeamName = "Real Madrid",
        EventDate = new DateTime(2026, 3, 17, 0, 0, 0, DateTimeKind.Utc),
        League = new League { Id = 1, Name = "UEFA Champions League", Sport = "Soccer" }
    };

    private static ReleaseSearchResult Rel(string title) => new()
    {
        Title = title,
        Guid = title,
        DownloadUrl = "http://test/" + title,
        Indexer = "Test"
    };

    [Fact]
    public void ValidateRelease_ManCityShortName_AcceptsObservedRelease()
    {
        var result = _matcher.ValidateRelease(
            Rel("UEFA.Champions.League.2026.03.17.Man.City.vs.Real.Madrid.720p.WEB.h264-ULTRAS"),
            UclEvent());

        result.IsMatch.Should().BeTrue();
        result.IsHardRejection.Should().BeFalse();
        result.MatchReasons.Should().Contain("Both team names found");
    }

    [Fact]
    public void ValidateRelease_ManCityShortName_WrongOpponentStillRejected()
    {
        var result = _matcher.ValidateRelease(
            Rel("UEFA.Champions.League.2026.03.17.Man.City.vs.Barcelona.720p.WEB.h264-ULTRAS"),
            UclEvent());

        result.IsMatch.Should().BeFalse();
        result.IsHardRejection.Should().BeTrue();
        result.Rejections.Should().Contain("Only one team name found - likely a different matchup");
    }

    [Fact]
    public void ValidateRelease_ManCityShortName_WrongDateStillRejected()
    {
        var result = _matcher.ValidateRelease(
            Rel("UEFA.Champions.League.2026.03.11.Man.City.vs.Real.Madrid.720p.WEB.h264-ULTRAS"),
            UclEvent());

        result.IsMatch.Should().BeFalse();
        result.Rejections.Should().Contain(r => r.StartsWith("Date mismatch"));
    }
}

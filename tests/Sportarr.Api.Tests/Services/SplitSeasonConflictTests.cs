using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// A release stamped with an explicit split season (e.g. "2026-2027") must
/// not match an event whose season is a different split-season span
/// (e.g. "2025-2026"), even when the release start year equals the event
/// year and the title carries no full date.
/// </summary>
public class SplitSeasonConflictTests
{
    private const string Release2026Season =
        "Fussball.1.Bundesliga.2026-2027.05.Spieltag.Borussia.Dortmund.vs.Werder.Bremen.GERMAN.1080p.WEB.H264-TSCC";
    private const string Release2025Season =
        "Fussball.1.Bundesliga.2025-2026.05.Spieltag.Borussia.Dortmund.vs.Werder.Bremen.GERMAN.1080p.WEB.H264-TSCC";

    private static ReleaseMatchingService Matcher()
    {
        var parser = new SportsFileNameParser(Mock.Of<ILogger<SportsFileNameParser>>());
        var partDetector = new EventPartDetector(Mock.Of<ILogger<EventPartDetector>>());
        return new ReleaseMatchingService(Mock.Of<ILogger<ReleaseMatchingService>>(), parser, partDetector);
    }

    private static ReleaseSearchResult Rel(string title) => new()
    {
        Title = title,
        Guid = title,
        DownloadUrl = "http://test/" + title,
        Indexer = "Test",
    };

    // Werder Bremen vs Borussia Dortmund, played 2026-05-16 in the German
    // Bundesliga (lg-000004), local event id 31099, season 2025-2026.
    private static Event BundesligaEvent(string? season) => new()
    {
        Id = 31099,
        Title = "Werder Bremen vs Borussia Dortmund",
        Sport = "Soccer",
        Season = season,
        Status = "Completed",
        HomeTeamName = "Werder Bremen",
        AwayTeamName = "Borussia Dortmund",
        EventDate = new DateTime(2026, 5, 16, 0, 0, 0, DateTimeKind.Utc),
        League = new League { Id = 4, Name = "German Bundesliga", Sport = "Soccer", ExternalId = "lg-000004" },
    };

    [Fact]
    public void ConflictingSplitSeason_IsHardRejected()
    {
        var result = Matcher().ValidateRelease(Rel(Release2026Season), BundesligaEvent("2025-2026"));

        result.IsHardRejection.Should().BeTrue();
        result.Rejections.Should().Contain(r => r.Contains("Season mismatch"));
    }

    [Fact]
    public void MatchingSplitSeason_IsNotRejectedForSeason()
    {
        var result = Matcher().ValidateRelease(Rel(Release2025Season), BundesligaEvent("2025-2026"));

        result.Rejections.Should().NotContain(r => r.Contains("Season mismatch"));
        result.Rejections.Should().NotContain(r => r.Contains("Year mismatch"));
    }

    [Fact]
    public void SingleYearEventSeason_KeepsExistingBehaviour()
    {
        var result = Matcher().ValidateRelease(Rel(Release2026Season), BundesligaEvent("2026"));

        result.Rejections.Should().NotContain(r => r.Contains("Season mismatch"));
        result.MatchReasons.Should().Contain(r => r.Contains("Year matches"));
    }
}

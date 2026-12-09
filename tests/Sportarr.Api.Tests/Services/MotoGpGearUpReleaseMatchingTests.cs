using Sportarr.Api.Services;
using Sportarr.Api.Models;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Coverage for issue #462: a MotoGP "Gear Up" pre-show release was grabbed
/// for the Race event. The file name parser already reads the show as
/// "Pre-Show", but the search path's release-side session detection did not,
/// so the matcher fell back to "Assumed Race session (no session indicator in
/// release)" and let the release pass.
/// </summary>
public class MotoGpGearUpReleaseMatchingTests
{
    private readonly ReleaseMatchingService _svc;

    public MotoGpGearUpReleaseMatchingTests()
    {
        var parser = new SportsFileNameParser(Mock.Of<ILogger<SportsFileNameParser>>());
        var partDetector = new EventPartDetector(Mock.Of<ILogger<EventPartDetector>>());
        _svc = new ReleaseMatchingService(Mock.Of<ILogger<ReleaseMatchingService>>(), parser, partDetector);
    }

    private static Event RaceEvent() => new()
    {
        Id = 1,
        Title = "Catalonia GP - Race",
        Sport = "Motorsport",
        Round = "06",
        EventDate = new DateTime(2026, 5, 17, 12, 0, 0, DateTimeKind.Utc),
        League = new League { Id = 1, Name = "MotoGP", Sport = "Motorsport" }
    };

    private static ReleaseSearchResult Rel(string title) => new()
    {
        Title = title,
        Guid = title,
        DownloadUrl = "http://test/" + title,
        Indexer = "Test",
    };

    private const string GearUpRelease = "MotoGP.2026.Round06.Spain.Catalunya.Gear.Up.WEB-DL.1080p.H264.English-MWR";

    [Fact]
    public void GearUpRelease_IsHardRejectedAgainstRaceEvent()
    {
        var result = _svc.ValidateRelease(Rel(GearUpRelease), RaceEvent());

        result.IsHardRejection.Should().BeTrue();
        result.IsMatch.Should().BeFalse();
        result.Rejections.Should().Contain(r => r.Contains("Session mismatch: release is 'Pre-Show', event is 'Race'"));
        result.MatchReasons.Should().NotContain(r => r.StartsWith("Assumed Race session"));
    }
}

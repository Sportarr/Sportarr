using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

public class MotoGpPracticeSessionTests
{
    private readonly ReleaseMatchingService _matcher = new(
        Mock.Of<ILogger<ReleaseMatchingService>>(),
        new SportsFileNameParser(Mock.Of<ILogger<SportsFileNameParser>>()),
        new EventPartDetector(Mock.Of<ILogger<EventPartDetector>>()));

    private static Event MotoGpEvent(string title, string round, string location) => new()
    {
        Id = 310,
        Title = title,
        Sport = "Motorsport",
        Round = round,
        EventDate = new DateTime(2026, 1, 19, 12, 0, 0, DateTimeKind.Utc),
        Location = location,
        League = new League { Id = 310, Name = "MotoGP", Sport = "Motorsport" }
    };

    private static Event F1Event(string title, string round, string location) => new()
    {
        Id = 311,
        Title = title,
        Sport = "Motorsport",
        Round = round,
        EventDate = new DateTime(2026, 1, 19, 12, 0, 0, DateTimeKind.Utc),
        Location = location,
        League = new League { Id = 311, Name = "Formula 1", Sport = "Motorsport" }
    };

    private static ReleaseSearchResult Release(string title) => new()
    {
        Title = title,
        Guid = title,
        DownloadUrl = "http://test/" + title,
        Indexer = "Test"
    };

    [Fact]
    public void MotoGpBarePracticeIsItsOwnSession()
    {
        EventPartDetector.DetectMotorsportSessionType("Thailand Practice", "MotoGP").Should().Be("Practice");
    }

    [Fact]
    public void NormalizePracticeIsDistinctFromPractice1()
    {
        EventPartDetector.NormalizeMotorsportSession("Practice").Should().Be("Practice");
        EventPartDetector.NormalizeMotorsportSession("Free Practice").Should().Be("Practice 1");
    }

    [Fact]
    public void MotoGpFp1ReleaseIsRejectedForPracticeEvent()
    {
        var evt = MotoGpEvent("Thailand Practice", "1", "Thailand");
        var result = _matcher.ValidateRelease(
            Release("MotoGP.2026.Round01.Thailand.FP1.WEB-DL.1080p.H264.English-MWR"), evt);

        result.IsHardRejection.Should().BeTrue();
        result.Rejections.Should().Contain(r => r.Contains("Session mismatch:"));
    }

    [Fact]
    public void MotoGpPracticeReleaseIsRejectedForFreePractice1Event()
    {
        var evt = MotoGpEvent("Brazil - Free Practice 1", "2", "Brazil");
        var result = _matcher.ValidateRelease(
            Release("MotoGP.2026.Round02.Brazil.Practice.WEB-DL.1080p.H264.English-MWR"), evt);

        result.IsHardRejection.Should().BeTrue();
        result.Rejections.Should().Contain(r => r.Contains("Session mismatch:"));
    }

    [Fact]
    public void MotoGpPracticeEventMatchesItsPracticeRelease()
    {
        var evt = MotoGpEvent("Brazil Practice", "2", "Brazil");
        var result = _matcher.ValidateRelease(
            Release("MotoGP.2026.Round02.Brazil.Practice.WEB-DL.1080p.H264.English-MWR"), evt);

        result.IsHardRejection.Should().BeFalse();
        result.IsMatch.Should().BeTrue();
        result.MatchReasons.Should().Contain(r => r == "Session type matches: Practice");
    }

    [Fact]
    public void MotoGpFp1ReleaseStillMatchesFp1Event()
    {
        var evt = MotoGpEvent("Thailand - Free Practice 1", "1", "Thailand");
        var result = _matcher.ValidateRelease(
            Release("MotoGP.2026.Round01.Thailand.FP1.WEB-DL.1080p.H264.English-MWR"), evt);

        result.IsMatch.Should().BeTrue();
        result.MatchReasons.Should().Contain(r => r == "Session type matches: Practice 1");
    }

    [Fact]
    public void MotoGpFreePractice1ReleaseMatchesOnlyFreePractice1Event()
    {
        var evt = MotoGpEvent("Thailand - Free Practice 1", "1", "Thailand");
        var matching = _matcher.ValidateRelease(
            Release("MotoGP.2026.Round01.Thailand.Free.Practice.1.WEB-DL.1080p.H264.English-MWR"), evt);
        matching.IsMatch.Should().BeTrue();
        matching.MatchReasons.Should().Contain(r => r == "Session type matches: Practice 1");

        var bare = MotoGpEvent("Thailand Practice", "1", "Thailand");
        var rejecting = _matcher.ValidateRelease(
            Release("MotoGP.2026.Round01.Thailand.Free.Practice.1.WEB-DL.1080p.H264.English-MWR"), bare);
        rejecting.IsHardRejection.Should().BeTrue();
        rejecting.Rejections.Should().Contain(r => r.Contains("Session mismatch:"));
    }

    [Fact]
    public void MotoGpBareFreePracticeStillReadsAsPractice1()
    {
        EventPartDetector.DetectMotorsportSessionType("Thailand - Free Practice", "MotoGP").Should().Be("Practice 1");
    }

    [Fact]
    public void F1BarePracticeReleaseStillMatchesFreePractice1Event()
    {
        var evt = F1Event("Austria - Free Practice 1", "1", "Austria");
        var result = _matcher.ValidateRelease(
            Release("Formula1.2026.Round01.Austria.Practice.1080p.WEB-DL"), evt);

        result.IsHardRejection.Should().BeFalse();
        result.IsMatch.Should().BeTrue();
    }
}

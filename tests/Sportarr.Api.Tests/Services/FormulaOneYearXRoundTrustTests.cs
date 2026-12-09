using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue #454. A country-only F1 release ("2026x21.USA") identifies the race
/// by its F1 round number, not by a circuit name. The round is trusted in
/// both directions. A rejection happens only when the rounds differ.
/// </summary>
public class FormulaOneYearXRoundTrustTests
{
    private delegate Event? FindMatch(ReleaseSearchResult release, List<Event> events,
        ReleaseMatchingService matcher, ReleaseMatchScorer scorer, EventPartDetector partDetector, bool multiPart,
        IReadOnlyDictionary<int, int?> earlyLimits,
        IReadOnlyCollection<League> knownLeagues, IReadOnlyCollection<Event> datePeers,
        IReadOnlyDictionary<(int? LeagueId, string? Season, string? Round), List<int>> roundRaceNumbersByRound,
        IReadOnlyDictionary<(int? LeagueId, string? Season), NascarVenueMatchContext> nascarVenues,
        bool acceptAnyMonitoredPart);

    private static readonly League FormulaOne = new() { Id = 1, Name = "Formula 1", Sport = "Motorsport" };

    private readonly ReleaseMatchingService _matching = new(
        NullLogger<ReleaseMatchingService>.Instance,
        new SportsFileNameParser(NullLogger<SportsFileNameParser>.Instance),
        new EventPartDetector(NullLogger<EventPartDetector>.Instance));

    [Fact]
    public void CountryOnlyRelease_MatchingRound_MatchesLasVegas()
    {
        var result = _matching.ValidateRelease(
            Release("Formula.1.2026x21.USA.Qualifying.SkyF1HD.1080p"),
            LasVegas("21", "Qualifying"));

        result.IsMatch.Should().BeTrue(string.Join("; ", result.Rejections));
        result.IsHardRejection.Should().BeFalse();
        result.Rejections.Should().NotContain(reason => reason.Contains("Location mismatch"));
        result.MatchReasons.Should().Contain("Round number matches: Round 21");
    }

    [Fact]
    public void CountryOnlyRelease_OtherRound_RejectedForUnitedStatesGrandPrix()
    {
        var result = _matching.ValidateRelease(
            Release("Formula.1.2026x21.USA.Qualifying.SkyF1HD.1080p"),
            UnitedStates("18", "Qualifying"));

        result.IsMatch.Should().BeFalse();
        result.IsHardRejection.Should().BeTrue();
        result.Rejections.Should().Contain(reason => reason.Contains("Round mismatch"));
    }

    [Fact]
    public void CountryOnlyRelease_RoundMatches_UnitedStatesGrandPrixEarnsRound()
    {
        var result = _matching.ValidateRelease(
            Release("Formula.1.2026x18.USA.Race.SkyF1HD.SD"),
            UnitedStates("18", "Race"));

        result.IsMatch.Should().BeTrue(string.Join("; ", result.Rejections));
        result.IsHardRejection.Should().BeFalse();
        result.MatchReasons.Should().Contain("Round number matches: Round 18");
    }

    [Fact]
    public void CountryOnlyRelease_OtherRound_RejectedForLasVegas()
    {
        var result = _matching.ValidateRelease(
            Release("Formula.1.2026x21.USA.Qualifying.SkyF1HD.1080p"),
            LasVegas("22", "Qualifying"));

        result.IsMatch.Should().BeFalse();
        result.IsHardRejection.Should().BeTrue();
        result.Rejections.Should().Contain(reason => reason.Contains("Round mismatch"));
    }

    [Fact]
    public void CountryOnlyRelease_WrongSession_StillRejected()
    {
        var result = _matching.ValidateRelease(
            Release("Formula.1.2026x21.USA.Qualifying.SkyF1HD.1080p"),
            LasVegas("21", "Race"));

        result.IsMatch.Should().BeFalse();
        result.IsHardRejection.Should().BeTrue();
        result.Rejections.Should().Contain(reason => reason.Contains("Session mismatch"));
    }

    [Fact]
    public void RaceNamedRelease_KeepsLocationCheck()
    {
        var result = _matching.ValidateRelease(
            Release("Formula.1.2026x21.Miami.Qualifying.SkyF1HD.1080p"),
            LasVegas("21", "Qualifying"));

        result.IsMatch.Should().BeFalse();
        result.IsHardRejection.Should().BeTrue();
        result.Rejections.Should().Contain(reason => reason.Contains("Location mismatch"));
    }

    [Fact]
    public void SessionIndexAboveRoundLimit_IsNotARound()
    {
        var result = _matching.ValidateRelease(
            Release("Formula.1.2026x98.United.States.Qualifying.MULTi.2160p.SS"),
            UnitedStates("18", "Qualifying"));

        result.Rejections.Should().NotContain(reason => reason.Contains("Round mismatch"));
        result.MatchReasons.Should().NotContain(reason => reason.StartsWith("Round number matches"));
    }

    [Fact]
    public void RssSync_PicksLasVegasForCountryOnlyRound21()
    {
        var events = new List<Event>
        {
            LasVegas("21", "Qualifying", id: 21),
            UnitedStates("18", "Qualifying", id: 18),
        };
        using var services = new ServiceCollection().BuildServiceProvider();
        using var rss = new RssSyncService(services, NullLogger<RssSyncService>.Instance);
        var findMatch = typeof(RssSyncService).GetMethod(
            "FindMatchingEvent", BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<FindMatch>(rss);

        var result = findMatch(
            Release("Formula.1.2026x21.USA.Qualifying.SkyF1HD.1080p"),
            events,
            _matching,
            new ReleaseMatchScorer(),
            new EventPartDetector(NullLogger<EventPartDetector>.Instance),
            true,
            new Dictionary<int, int?>(),
            new[] { FormulaOne },
            events,
            new Dictionary<(int? LeagueId, string? Season, string? Round), List<int>>(),
            new Dictionary<(int? LeagueId, string? Season), NascarVenueMatchContext>(),
            false);

        result.Should().NotBeNull();
        result!.Id.Should().Be(21);
    }

    [Fact]
    public void CountryOnlyRelease_SharedCountryChildLocations_DoNotCrash()
    {
        var result = _matching.ValidateRelease(
            Release("Formula.1.2026x21.Italy.Qualifying.SkyF1HD.1080p"),
            LasVegas("21", "Qualifying"));

        result.IsMatch.Should().BeFalse();
        result.IsHardRejection.Should().BeTrue();
        result.Rejections.Should().Contain(reason => reason.Contains("Location mismatch"));
    }

    [Fact]
    public void CountryOnlyRelease_UnitedStatesGrandPrixRound21_Matches()
    {
        var result = _matching.ValidateRelease(
            Release("Formula.1.2026x21.USA.Qualifying.SkyF1HD.1080p"),
            UnitedStatesGrandPrix("21", "Qualifying"));

        result.IsMatch.Should().BeTrue(string.Join("; ", result.Rejections));
        result.MatchReasons.Should().Contain("Round number matches: Round 21");
        result.Rejections.Should().NotContain(reason => reason.Contains("Location mismatch"));
    }

    private static Event UnitedStatesGrandPrix(string round, string session, int id = 0) => new()
    {
        Id = id,
        Title = $"U.S. Grand Prix - {session}",
        Sport = "Motorsport",
        LeagueId = FormulaOne.Id,
        League = FormulaOne,
        Season = "2026",
        Round = round,
        EventDate = new DateTime(2026, 10, 17, 12, 0, 0, DateTimeKind.Utc),
        Monitored = true
    };

    private static ReleaseSearchResult Release(string title) => new()
    {
        Title = title,
        Guid = title,
        DownloadUrl = "https://example.invalid/" + title,
        Indexer = "Fixture"
    };

    private static Event LasVegas(string round, string session, int id = 0) => new()
    {
        Id = id,
        Title = $"Las Vegas Grand Prix - {session}",
        Sport = "Motorsport",
        LeagueId = FormulaOne.Id,
        League = FormulaOne,
        Season = "2026",
        Round = round,
        EventDate = new DateTime(2026, 11, 21, 12, 0, 0, DateTimeKind.Utc),
        Monitored = true
    };

    private static Event UnitedStates(string round, string session, int id = 0) => new()
    {
        Id = id,
        Title = $"United States Grand Prix - {session}",
        Sport = "Motorsport",
        LeagueId = FormulaOne.Id,
        League = FormulaOne,
        Season = "2026",
        Round = round,
        EventDate = new DateTime(2026, 10, 17, 12, 0, 0, DateTimeKind.Utc),
        Monitored = true
    };
}

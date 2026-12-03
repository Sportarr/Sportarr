using System;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Field report: Russian-language Formula 1 releases carry a day-first date
/// range and Russian motorsport session words (Этап, Гран-при, Гонка) that the
/// parser and matchers did not read, so the release was hard-rejected for
/// insufficient evidence instead of landing on the Sunday race.
/// </summary>
public class RussianMotorsportReleaseTests
{
    private const string ExampleRelease = "Formula 1 2026. Этап 21. Гран-при Лас-Вегаса. Sky Sports F1 HD [18.11.2026-21.11.2026, Формула 1, IPTV/1080p/50fps, MKV/H.264, EN] + Гонка RUS";

    private readonly SportsFileNameParser _parser;
    private readonly ReleaseMatchingService _matcher;

    public RussianMotorsportReleaseTests()
    {
        _parser = new SportsFileNameParser(Mock.Of<ILogger<SportsFileNameParser>>());
        var partDetector = new EventPartDetector(Mock.Of<ILogger<EventPartDetector>>());
        _matcher = new ReleaseMatchingService(Mock.Of<ILogger<ReleaseMatchingService>>(), _parser, partDetector);
    }

    private static ReleaseSearchResult Rel(string title) => new()
    {
        Title = title,
        Guid = title,
        DownloadUrl = "http://test/" + title,
        Indexer = "Test",
    };

    private static Event LasVegasEvent(string title, int month, int day, string round) => new()
    {
        Id = 21,
        Title = title,
        Sport = "Motorsport",
        Season = "2026",
        Round = round,
        EventDate = new DateTime(2026, month, day, 12, 0, 0, DateTimeKind.Utc),
        League = new League { Id = 1, Name = "Formula 1", Sport = "Motorsport" }
    };

    [Fact]
    public void Parse_DateRangeEndIsTheEventDate()
    {
        var result = _parser.Parse(ExampleRelease);

        result.EventDate.Should().Be(new DateTime(2026, 11, 21));
        result.SeasonYearEnd.Should().NotBe(2021);
    }

    [Fact]
    public void Parse_RangeWithoutSpan_KeepsTheTitleYear()
    {
        var result = _parser.Parse("Formula 1 2026 [18.11.2026-21.11.2026] + Гонка RUS");

        result.EventDate.Should().Be(new DateTime(2026, 11, 21));
        result.EventYear.Should().Be(2026);
    }

    [Fact]
    public void Parse_RangeWithoutAnySpan_KeepsAnEventYear()
    {
        var result = _parser.Parse(ExampleRelease);

        result.EventYear.Should().Be(2026);
    }

    [Fact]
    public void Parse_RangeWithoutTitleYear_UsesTheRangeEndYear()
    {
        var result = _parser.Parse("Formula 1 [30.12.2026-02.01.2027] + Гонка RUS");

        result.EventDate.Should().Be(new DateTime(2027, 1, 2));
        result.EventYear.Should().Be(2027);
    }

    [Fact]
    public void Parse_RangeWithoutTitleYear_SingleYearRange_KeepsTheRangeYear()
    {
        var result = _parser.Parse("Formula 1 [18.11.2026-21.11.2026] + Гонка RUS");

        result.EventDate.Should().Be(new DateTime(2026, 11, 21));
        result.EventYear.Should().Be(2026);
    }

    [Fact]
    public void Parse_MotorsportRangeWithExplicitDate_KeepsTheExplicitDate()
    {
        // An explicit single date outside the range wins over the weekend.
        var result = _parser.Parse("Formula 1 2026 20.10.2026 [18.11.2026-21.11.2026] + Гонка RUS");

        result.EventDate.Should().Be(new DateTime(2026, 10, 20));
    }

    [Fact]
    public void Parse_MotorsportExplicitDateAfterRange_WinsOverTheFirstInRangeDate()
    {
        // The explicit date sits after the range; the first day-first match
        // (18.11.2026) is inside the range and must not block the explicit one.
        var result = _parser.Parse("Formula 1 2026 [18.11.2026-21.11.2026] 20.10.2026 + Гонка RUS");

        result.EventDate.Should().Be(new DateTime(2026, 10, 20));
    }

    [Fact]
    public void GrandPrix_Alone_IsNotASession()
    {
        EventPartDetector.DetectMotorsportSessionFromFilename("Formula 1 2026. Этап 21. Гран-при Лас-Вегаса.")
            .Should().BeNull();
    }

    [Fact]
    public void Parse_FourDayRangeIsTheEventDate()
    {
        _parser.Parse("Formula 1 2026. Этап 21. Гран-при Лас-Вегаса. [18.11.2026-22.11.2026] + Гонка RUS")
            .EventDate.Should().Be(new DateTime(2026, 11, 22));
    }

    [Fact]
    public void Parse_SevenDayRangeIsNotAnEventDate()
    {
        _parser.Parse("Paris-Nice 2026 [08.03.2026-15.03.2026]")
            .EventDate.Should().BeNull();
    }

    [Fact]
    public void Parse_LongDateRangeIsNotAnEventDate()
    {
        // A range with a day-30/31 end leaves no spurious span to block the
        // fall-back day-first date, so the guard must be what keeps the date
        // out.
        _parser.Parse("Formula 1 2026 [01.03.2026-30.11.2026]")
            .EventDate.Should().BeNull();
    }

    [Theory]
    [InlineData(11, 19)] // mid-range: 2 days from the range end
    [InlineData(11, 20)] // 1 day from the range end
    public void MidRangeEvent_IsNotRejectedAsDateMismatch(int month, int day)
    {
        var result = _matcher.ValidateRelease(Rel(ExampleRelease),
            LasVegasEvent("Las Vegas Grand Prix - Race", month, day, "21"));

        result.Rejections.Should().NotContain(r => r.StartsWith("Date mismatch", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(ExampleRelease, "Race")]
    [InlineData("Formula 1 2026. Этап 21. Гран-при Лас-Вегаса. Sky Sports F1 HD [18.11.2026-20.11.2026, Формула 1, IPTV/1080p/50fps, MKV/H.264, EN] + Квалификация RUS", "Qualifying")]
    [InlineData("Formula 1 2026. Этап 21. Гран-при Лас-Вегаса. Sky Sports F1 HD [18.11.2026-20.11.2026, Формула 1, IPTV/1080p/50fps, MKV/H.264, EN] + Спринт RUS", "Sprint")]
    [InlineData("Formula 1 2026. Этап 21. Гран-при Лас-Вегаса. Sky Sports F1 HD [18.11.2026-20.11.2026, Формула 1, IPTV/1080p/50fps, MKV/H.264, EN] + Спринт-квалификация RUS", "Sprint Qualifying")]
    [InlineData("Formula 1 2026. Этап 21. Гран-при Лас-Вегаса. Sky Sports F1 HD [18.11.2026-20.11.2026, Формула 1, IPTV/1080p/50fps, MKV/H.264, EN] + Практика 2 RUS", "Practice 2")]
    [InlineData("Formula 1 2026. Этап 21. Гран-при Лас-Вегаса. Sky Sports F1 HD [18.11.2026-21.11.2026, Формула 1, IPTV/1080p/50fps, MKV/H.264, EN] + Практика RUS", "Practice")]
    [InlineData("Formula 1 2026. Этап 21. Гран-при Лас-Вегаса. Sky Sports F1 HD [18.11.2026-21.11.2026, Формула 1, IPTV/1080p/50fps, MKV/H.264, EN] + Практика 1 RUS", "Practice 1")]
    [InlineData("Formula 1 2026. Этап 21. Гран-при Лас-Вегаса. Sky Sports F1 HD [18.11.2026-21.11.2026, Формула 1, IPTV/1080p/50fps, MKV/H.264, EN] + Практика 3 RUS", "Practice 3")]
    [InlineData("Formula 1 2026. Этап 21. Гран-при Лас-Вегаса. Sky Sports F1 HD [18.11.2026-21.11.2026, Формула 1, IPTV/1080p/50fps, MKV/H.264, EN]", null)]
    public void RussianSessions_AreDetected(string title, string? expected)
    {
        EventPartDetector.DetectMotorsportSessionFromFilename(title).Should().Be(expected);
    }

    [Fact]
    public void ExampleRelease_MatchesTheRace()
    {
        var result = _matcher.ValidateRelease(Rel(ExampleRelease),
            LasVegasEvent("Las Vegas Grand Prix - Race", 11, 21, "21"));

        result.IsMatch.Should().BeTrue();
        result.MatchReasons.Should().Contain("Date matches exactly");
        result.MatchReasons.Should().Contain("Session type matches: Race");
        result.MatchReasons.Should().Contain("Round number matches: Round 21");
        result.Rejections.Should().NotContain(r => r.StartsWith("Insufficient evidence", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OtherRound_IsRejected()
    {
        var result = _matcher.ValidateRelease(Rel(ExampleRelease),
            LasVegasEvent("Las Vegas Grand Prix - Race", 11, 21, "22"));

        result.IsHardRejection.Should().BeTrue();
        result.Rejections.Should().Contain(r => r.StartsWith("Round mismatch", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RaceRelease_IsRejectedForQualifying()
    {
        var result = _matcher.ValidateRelease(Rel(ExampleRelease),
            LasVegasEvent("Las Vegas Grand Prix - Qualifying", 11, 20, "21"));

        result.IsHardRejection.Should().BeTrue();
        result.Rejections.Should().Contain(r => r.StartsWith("Session mismatch", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scorer_ReadsEtapRound()
    {
        new ReleaseMatchScorer().ParseReleaseTitle(ExampleRelease).RoundNumber.Should().Be(21);
    }
}

using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue #521. Russian-language winter sports releases from RuTracker: the
/// search has to ask in Russian, and the matcher has to read the Russian
/// sport, gender, discipline and date out of the release title.
/// </summary>
public class RussianWinterSportsTests
{
    private static readonly EventQueryService QueryService = new(NullLogger<EventQueryService>.Instance);

    private static readonly ReleaseMatchingService Matcher = new(
        NullLogger<ReleaseMatchingService>.Instance,
        new SportsFileNameParser(NullLogger<SportsFileNameParser>.Instance),
        new EventPartDetector(NullLogger<EventPartDetector>.Instance));

    private static readonly ReleaseMatchScorer Scorer = new();

    // The reporter's literal RuTracker titles.
    private const string AlpineSlalom =
        "Горные лыжи. Кубок мира 2026-2027. Мадонна-ди-Кампильо . Мужчины. Слалом. Eurosport HD [23.12.2026, WEB-DL, 720p, 50 fps, MKV, H.264, RU/EN/INT] RUS";
    private const string AlpineSuperG =
        "Горные лыжи. Кубок мира 2026-2027. Санкт-Мориц . Женщины. Супергигант. Eurosport HD [18.12.2026, IPTV, 1080p, 50 fps, MKV, H.264, RU/EN] RUS";
    private const string BiathlonMassStart =
        "Биатлон / Кубок мира 2026-27. 3-й этап. Анси . Мужчины. Масс-старт 15 км / Eurosport HD [13.12.2026, Биатлон, IPTV/1080p/50fps, MKV/H.264, RU/EN] RUS";
    private const string SkiJumpingIndividual =
        "Прыжки на лыжах с трамплина. Кубок мира 2026-2027. Энгельберг . Мужчины. HS 140. Индивидуальные соревнования. Eurosport HD [20.12.2026, IPTV, 1080p, 25 fps, MKV, H.264, RU/EN] RUS";
    private const string CrossCountryMassStart =
        "Лыжные гонки / Кубок мира 2026/27 / 3-й этап / Давос / Масс старт по забегам / Свободный стиль / 5 км / Женщины / Okko [13.12.2026, Лыжные гонки, WEB-DL/1080p/50fps, MKV/H.264, RUS/INT] + Студия RUS";

    private const string AlpineGiantSlalom =
        "Горные лыжи. Кубок мира 2026-2027. Альта-Бадия . Мужчины. Гигантский слалом. Eurosport HD [20.12.2026, WEB-DL, 1080p, 50 fps, MKV, H.264, RU/EN] RUS";
    private const string AlpineDualGender =
        "Горные лыжи. Кубок мира 2026-2027. Куршевель . Мужчины. Слалом. Женщины. Слалом. Eurosport HD [22.12.2026, WEB-DL, 1080p, 50 fps, MKV, H.264, RU/EN] RUS";
    private const string SkiJumpingQualification =
        "Прыжки на лыжах с трамплина. Кубок мира 2026-2027. Энгельберг . Мужчины. Квалификация. Eurosport HD [20.12.2026, IPTV, 1080p, 25 fps, MKV, H.264, RU/EN] RUS";

    // A dated Bormio downhill: the day, the gender and the discipline are
    // the event's, and the title spells the venue Бормио.
    private const string AlpineBormioDownhill =
        "Горные лыжи. Кубок мира 2026-2027. Бормио . Мужчины. Скоростной спуск. Eurosport HD [29.12.2026, WEB-DL, 1080p] RUS";

    // The same titles with the bracketed broadcast date left out. The
    // season span "2026-27" and the stage ordinal "3-й этап" must not read as
    // a day and month. The titles keep their venue in Cyrillic, so the venue
    // guard has to read it in the Russian form.
    private const string BiathlonMassStartDateless =
        "Биатлон / Кубок мира 2026-27. 3-й этап. Анси . Мужчины. Масс-старт 15 км / Eurosport HD 1080p WEB-DL";
    private const string CrossCountryMassStartDateless =
        "Лыжные гонки / Кубок мира 2026/27 / 3-й этап / Давос / Масс старт по забегам / Свободный стиль / 5 км / Женщины / Okko";
    private const string AlpineSlalomDateless =
        "Горные лыжи. Кубок мира 2026-2027. Мадонна-ди-Кампильо . Мужчины. Слалом. Eurosport HD 1080p WEB-DL";

    // The hub's real 2026/27 cross-country names: a sprint final carries no
    // Final word, a qualification race says Qualification, and a session
    // name can carry "Final" without naming a final race.
    private const string CrossCountrySprintFinals =
        "Лыжные гонки / Кубок мира 2026/27 / Тоблах / Спринт / Свободный стиль / Женщины / Финалы / Okko [30.01.2027, Лыжные гонки, WEB-DL/1080p/50fps, MKV/H.264, RUS/INT] + Студия RUS";
    private const string CrossCountrySprintQualification =
        "Лыжные гонки / Кубок мира 2026/27 / Тоблах / Спринт / Свободный стиль / Женщины / Квалификация / Okko [30.01.2027, Лыжные гонки, WEB-DL/1080p/50fps, MKV/H.264, RUS/INT] + Студия RUS";
    private const string CrossCountryMassStartFinalClimb =
        "Лыжные гонки / Кубок мира 2026/27 / Валь-ди-Фьемме / Масс старт / Свободный стиль / 10 км / Женщины / Okko [10.01.2027, Лыжные гонки, WEB-DL/1080p/50fps, MKV/H.264, RUS/INT] + Студия RUS";

    [Theory]
    [MemberData(nameof(WorldCupQueryCases))]
    public void WorldCupLeaguesSearchWithRussianTerms(Event evt, string[] expected)
    {
        QueryService.BuildEventQueries(evt).Should().Equal(expected);
    }

    public static IEnumerable<object[]> WorldCupQueryCases()
    {
        yield return new object[]
        {
            BiathlonEvent("Mens 15km Mass Start", new DateTime(2026, 12, 13), "3"),
            new[] { "Mens 15km Mass Start", "Биатлон Кубок мира" }
        };
        yield return new object[]
        {
            AlpineEvent("Mens Slalom at Madonna di Campiglio", new DateTime(2026, 12, 23), "14", "Madonna di Campiglio"),
            new[] { "FIS Alpine 2026 Madonna di Campiglio", "Горные лыжи Кубок мира" }
        };
        yield return new object[]
        {
            CrossCountryEvent("Womens 5km Heat Mass Start Free", new DateTime(2026, 12, 13), "3"),
            new[] { "Womens 5km Heat Mass Start Free", "Лыжные гонки Кубок мира" }
        };
        yield return new object[]
        {
            SkiJumpingEvent("Mens Individual Large Hill", new DateTime(2026, 12, 20), "5"),
            new[] { "Mens Individual Large Hill", "Прыжки с трамплина" }
        };
    }

    [Fact]
    public void SessionWordFirstInAnEventTitleIsNotTheAlpineQueryVenue()
    {
        // "Qualifying - Planica" carries no Location: the session word is
        // not a venue, so the query falls back to the title instead of
        // asking every indexer for "FIS Alpine 2026 Qualifying".
        var evt = AlpineEvent("Qualifying - Planica", new DateTime(2026, 12, 20), "5");

        QueryService.BuildEventQueries(evt)
            .Should().Equal("Qualifying - Planica", "Горные лыжи Кубок мира");
    }

    [Theory]
    [MemberData(nameof(RussianReleaseCases))]
    public void RussianReleaseMatchesItsEventAcrossRoutes(Event evt, string title)
    {
        var validation = Matcher.ValidateRelease(Release(title), evt);
        var score = Scorer.CalculateMatchScore(title, evt);
        var (parsed, importTitle) = ParseForImport(title);
        var importScore = ImportMatchingTestHarness.Service()
            .ScoreMatch(importTitle, evt.Title, null, evt, parsed).Core;

        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        validation.IsHardRejection.Should().BeFalse();
        score.Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
        importScore.Should().BeGreaterThanOrEqualTo(50);
        LibraryScore(title, importTitle, evt, parsed).Should().BeGreaterThanOrEqualTo(40);
    }

    public static IEnumerable<object[]> RussianReleaseCases()
    {
        yield return new object[]
        {
            AlpineEvent("Mens Slalom at Madonna di Campiglio", new DateTime(2026, 12, 23), "14", "Madonna di Campiglio"),
            AlpineSlalom
        };
        yield return new object[]
        {
            AlpineEvent("Womens Super G at St. Moritz", new DateTime(2026, 12, 18), "10", "St. Moritz"),
            AlpineSuperG
        };
        yield return new object[]
        {
            BiathlonEvent("Mens 15km Mass Start", new DateTime(2026, 12, 13), "3"),
            BiathlonMassStart
        };
        yield return new object[]
        {
            SkiJumpingEvent("Mens Individual Large Hill", new DateTime(2026, 12, 20), "5"),
            SkiJumpingIndividual
        };
        yield return new object[]
        {
            CrossCountryEvent("Womens 5km Heat Mass Start Free", new DateTime(2026, 12, 13), "3"),
            CrossCountryMassStart
        };
        yield return new object[]
        {
            AlpineEvent("Mens Downhill at Bormio", new DateTime(2026, 12, 29), "15", "Bormio"),
            AlpineBormioDownhill
        };
    }

    [Fact]
    public void SeasonSpanAndStageOrdinalAreNotAReleaseDate()
    {
        // "2026-27. 3-й этап" is a season span and a stage ordinal. A day
        // and month, with or without the year, is a date of the release, in
        // the day-first or the year-first form.
        WinterSportsNames.NamesDayAndMonth(BiathlonMassStartDateless).Should().BeFalse();
        WinterSportsNames.NamesDayAndMonth(CrossCountryMassStartDateless).Should().BeFalse();
        WinterSportsNames.NamesDayAndMonth(BiathlonMassStart).Should().BeTrue();
        WinterSportsNames.NamesDayAndMonth(CrossCountryMassStart).Should().BeTrue();
        WinterSportsNames.NamesDayAndMonth("Biathlon World Cup 2017.12.13.Annecy.Mens.15km.Mass.Start")
            .Should().BeTrue();
    }

    [Fact]
    public void SeasonSpanNamesBothOfItsYears()
    {
        WinterSportsNames.SeasonYears("Кубок мира 2025-26. 10-й этап")
            .Should().BeEquivalentTo(new[] { 2025, 2026 });
        WinterSportsNames.SeasonYears("Кубок мира 2026/27")
            .Should().BeEquivalentTo(new[] { 2026, 2027 });
        WinterSportsNames.SeasonYears("Кубок мира 2026-2027")
            .Should().BeEquivalentTo(new[] { 2026, 2027 });
        WinterSportsNames.SeasonYears("Мужчины. Масс-старт 15 км")
            .Should().BeEmpty();

        // "H.264", "1080p" and "50fps" are not years: the year words read
        // four-digit runs that start with 19 or 20. A dotted date still
        // reads its year, so a title with no season span names one.
        WinterSportsNames.SeasonYears(
            "Биатлон / Кубок мира 2026-27. Масс-старт 15 км / Eurosport HD [13.12.2026, IPTV/1080p/50fps, MKV/H.264, RU/EN] RUS")
            .Should().BeEquivalentTo(new[] { 2026, 2027 });
        WinterSportsNames.SeasonYears(
            "Биатлон. Анси. Мужчины. Масс-старт 15 км / Eurosport HD [13.12.2025, RU/EN] RUS")
            .Should().BeEquivalentTo(new[] { 2025 });
        // A title that names no year names none, codec tags included, so
        // the year guard stays skipped for it.
        WinterSportsNames.SeasonYears(
            "Биатлон. Анси. Мужчины. Масс-старт 15 км / Eurosport HD [WEB-DL, 1080p, 50fps, MKV/H.264, RU/EN] RUS")
            .Should().BeEmpty();
    }

    [Fact]
    public void ResolutionPairsAreNotSeasonYears()
    {
        // "1920x1080", "2048x858" and "1920x1200" are pixel counts: a
        // year word beside a resolution digit names no season edition.
        WinterSportsNames.SeasonYears(
            "Горные лыжи. Кубок мира. Мадонна-ди-Кампильо. Мужчины. Слалом. Eurosport HD 1920x1080 WEB-DL")
            .Should().BeEmpty();
        WinterSportsNames.SeasonYears(
            "Горные лыжи. Кубок мира. Бормио. Мужчины. Скоростной спуск. Eurosport HD 2048x858 WEB-DL")
            .Should().BeEmpty();
        WinterSportsNames.SeasonYears(
            "Горные лыжи. Кубок мира. Слалом. Eurosport HD 1920x1200 WEB-DL")
            .Should().BeEmpty();
        WinterSportsNames.SeasonYears("Биатлон. Кубок мира 2026. Спринт 1080x1920 WEB-DL")
            .Should().BeEquivalentTo(new[] { 2026 });
    }

    [Fact]
    public void ResolutionTagInADatelessTitleIsNotASeasonConflict()
    {
        // A correct release with no season span and no bracketed date
        // carries "1920x1080". The year guard must not read the
        // resolution for an edition: the release is no longer hard-rejected
        // and the scorer files it at the auto-grab score. The title names
        // no date and no year, so the venue tie is its only evidence and
        // the matcher's confidence stays below its IsMatch threshold, as
        // every year-less title does.
        var evt = AlpineEvent("Mens Slalom at Madonna di Campiglio", new DateTime(2026, 12, 23), "14", "Madonna di Campiglio");
        var release =
            "Горные лыжи. Кубок мира. Мадонна-ди-Кампильо. Мужчины. Слалом. Eurosport HD 1920x1080 WEB-DL";

        LeagueReleaseNamePolicy.HasIdentityConflict(release, evt).Should().BeFalse();
        var validation = Matcher.ValidateRelease(Release(release), evt);
        validation.IsHardRejection.Should().BeFalse();
        validation.Rejections.Should().BeEmpty();
        validation.MatchReasons.Should().Contain("Competition and event identity match");
        Scorer.CalculateMatchScore(release, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Theory]
    [MemberData(nameof(DatelessRussianReleaseCases))]
    public void DatelessRussianReleaseMatchesItsEventAcrossRoutes(Event evt, string title)
    {
        var validation = Matcher.ValidateRelease(Release(title), evt);
        var score = Scorer.CalculateMatchScore(title, evt);
        var (parsed, importTitle) = ParseForImport(title);
        var importScore = ImportMatchingTestHarness.Service()
            .ScoreMatch(importTitle, evt.Title, null, evt, parsed).Core;

        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        validation.IsHardRejection.Should().BeFalse();
        score.Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
        importScore.Should().BeGreaterThanOrEqualTo(50);
        LibraryScore(title, importTitle, evt, parsed).Should().BeGreaterThanOrEqualTo(40);
    }

    public static IEnumerable<object[]> DatelessRussianReleaseCases()
    {
        yield return new object[]
        {
            BiathlonEvent("Mens 15km Mass Start", new DateTime(2026, 12, 13), "3", "Annecy"),
            BiathlonMassStartDateless
        };
        yield return new object[]
        {
            CrossCountryEvent("Womens 5km Heat Mass Start Free", new DateTime(2026, 12, 13), "3", "Davos"),
            CrossCountryMassStartDateless
        };
        yield return new object[]
        {
            AlpineEvent("Mens Slalom at Madonna di Campiglio", new DateTime(2026, 12, 23), "14", "Madonna di Campiglio"),
            AlpineSlalomDateless
        };
    }

    [Fact]
    public void DatelessReleaseFromAnotherVenueIsRejected()
    {
        // The venue is the fallback when the title carries no date of its
        // own: a dateless Val d'Isere slalom is neither the Madonna di
        // Campiglio race nor the Courchevel one.
        var release =
            "Горные лыжи. Кубок мира 2026-2027. Валь-д'Изер. Мужчины. Слалом. Eurosport HD 1080p WEB-DL";
        var madonna = AlpineEvent("Mens Slalom at Madonna di Campiglio", new DateTime(2026, 12, 23), "14", "Madonna di Campiglio");
        var courchevel = AlpineEvent("Mens Slalom at Courchevel", new DateTime(2026, 12, 22), "13", "Courchevel");

        var madonnaValidation = Matcher.ValidateRelease(Release(release), madonna);
        madonnaValidation.IsHardRejection.Should().BeTrue();
        madonnaValidation.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(release, madonna).Should().Be(0);

        var courchevelValidation = Matcher.ValidateRelease(Release(release), courchevel);
        courchevelValidation.IsHardRejection.Should().BeTrue();
        courchevelValidation.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(release, courchevel).Should().Be(0);
    }

    [Fact]
    public void DatelessRussianVenueTitleMatchesOnlyItsOwnVenue()
    {
        // "Val di Fassa" has a listed Russian form, so the guard reads the
        // venue from the table: a dateless title naming another venue is a
        // different race, and the right venue in its Russian spelling still
        // matches.
        var evt = AlpineEvent("Mens Slalom at Val di Fassa", new DateTime(2026, 12, 20), "12", "Val di Fassa");
        var otherVenue =
            "Горные лыжи. Кубок мира 2026-2027. Альта-Бадия. Мужчины. Слалом. Eurosport HD 1080p WEB-DL";
        var rightVenue =
            "Горные лыжи. Кубок мира 2026-2027. Валь-ди-Фасса. Мужчины. Слалом. Eurosport HD 1080p WEB-DL";

        var rejection = Matcher.ValidateRelease(Release(otherVenue), evt);
        rejection.IsHardRejection.Should().BeTrue();
        rejection.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(otherVenue, evt).Should().Be(0);

        var match = Matcher.ValidateRelease(Release(rightVenue), evt);
        match.IsHardRejection.Should().BeFalse();
        match.IsMatch.Should().BeTrue();
        Scorer.CalculateMatchScore(rightVenue, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Fact]
    public void DatedReleaseFromAnotherVenueIsRejected()
    {
        // The issue warns of two races on one day. The venue guard runs
        // before the date guard: a Courchevel slalom on the day of the
        // Madonna di Campiglio race is a different race even when the day
        // and month agree.
        var evt = AlpineEvent("Mens Slalom at Madonna di Campiglio", new DateTime(2026, 12, 23), "14", "Madonna di Campiglio");
        var release = "Горные лыжи. Кубок мира 2026-2027. Куршевель . Мужчины. Слалом. Eurosport HD [23.12.2026, WEB-DL, 1080p] RUS";

        LeagueReleaseNamePolicy.HasIdentityConflict(release, evt).Should().BeTrue();
        var validation = Matcher.ValidateRelease(Release(release), evt);
        validation.IsHardRejection.Should().BeTrue();
        validation.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(release, evt).Should().Be(0);
    }

    [Fact]
    public void EnglishReleaseFromAnotherVenueIsRejectedForAListedVenueEvent()
    {
        // The venue guard reads both scripts: an English title naming
        // Pokljuka is the Pokljuka race, not the Hochfilzen one, even when
        // the day, the gender and the discipline all agree. The event's
        // own venue in Latin still matches.
        var evt = BiathlonEvent("Mens 10km Sprint", new DateTime(2026, 12, 13), "3", "Hochfilzen");
        var otherVenue = "Biathlon World Cup 2026.12.13.Pokljuka.Mens.10km.Sprint.1080p.WEB.x264";
        var ownVenue = "Biathlon World Cup 2026.12.13.Hochfilzen.Mens.10km.Sprint.1080p.WEB.x264";

        LeagueReleaseNamePolicy.HasIdentityConflict(otherVenue, evt).Should().BeTrue();
        var rejection = Matcher.ValidateRelease(Release(otherVenue), evt);
        rejection.IsHardRejection.Should().BeTrue();
        rejection.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(otherVenue, evt).Should().Be(0);

        LeagueReleaseNamePolicy.HasIdentityConflict(ownVenue, evt).Should().BeFalse();
        var validation = Matcher.ValidateRelease(Release(ownVenue), evt);
        validation.IsHardRejection.Should().BeFalse();
        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        Scorer.CalculateMatchScore(ownVenue, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Fact]
    public void DatedReleaseWithAnUnlistedVenueSpellingIsNotHardRejected()
    {
        // The table spells the venue "Бормио"; the title writes "Бормиo"
        // with a Latin o. The misspelling proves nothing: the day, the
        // gender and the discipline are the event's, so a correct release
        // for a real race is not thrown out as another resort.
        var evt = AlpineEvent("Mens Downhill at Bormio", new DateTime(2026, 12, 29), "15", "Bormio");
        var release =
            "Горные лыжи. Кубок мира 2026-2027. Бормиo . Мужчины. Скоростной спуск. Eurosport HD [29.12.2026, WEB-DL, 1080p] RUS";

        LeagueReleaseNamePolicy.HasIdentityConflict(release, evt).Should().BeFalse();
        var validation = Matcher.ValidateRelease(Release(release), evt);
        validation.IsHardRejection.Should().BeFalse();
        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        Scorer.CalculateMatchScore(release, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Theory]
    [InlineData("Кицбюэль")]
    [InlineData("Китцбюэль")]
    public void BothKitzbuhelSpellingsMatchTheDownhillEvent(string venueWord)
    {
        // The table lists both spellings the Russian titles write, so
        // either one names the event's venue.
        var evt = AlpineEvent("Mens Downhill at Kitzbuhel", new DateTime(2026, 12, 13), "3", "Kitzbuhel");
        var release =
            $"Горные лыжи. Кубок мира 2026-2027. {venueWord} . Мужчины. Скоростной спуск. Eurosport HD [13.12.2026, WEB-DL, 1080p, 50 fps, MKV, H.264, RU/EN] RUS";

        var validation = Matcher.ValidateRelease(Release(release), evt);
        validation.IsHardRejection.Should().BeFalse();
        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        Scorer.CalculateMatchScore(release, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Theory]
    [InlineData("Östersund",
        "Биатлон / Кубок мира 2026-27. 3-й этап. Поклюка . Мужчины. Масс-старт 15 км / Eurosport HD 1080p WEB-DL")]
    [InlineData("Falun",
        "Биатлон / Кубок мира 2026-27. 3-й этап. Хохфильцен . Мужчины. Масс-старт 15 км / Eurosport HD 1080p WEB-DL")]
    public void UnlistedVenueStillGuardsTheRaceAgainstADatelessRelease(string location, string release)
    {
        // The venue table lists the venues it knows, and a Location can
        // name one that is not on the list. Absence from the title then
        // proves nothing, but a title that names a listed venue is still
        // a different race.
        var evt = BiathlonEvent("Mens 15km Mass Start", new DateTime(2026, 12, 13), "3", location);

        LeagueReleaseNamePolicy.HasIdentityConflict(release, evt).Should().BeTrue();
        var validation = Matcher.ValidateRelease(Release(release), evt);
        validation.IsHardRejection.Should().BeTrue();
        validation.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(release, evt).Should().Be(0);
    }

    [Fact]
    public void VenueWithACountrySuffixAndDiacriticsResolvesThroughTheTable()
    {
        WinterSportsNames.VenueForm("Kitzbühel").Should().Equal("Кицбюэль", "Китцбюэль");
        WinterSportsNames.VenueForm("davos, switzerland").Should().Equal("Давос");
        WinterSportsNames.VenueForm("Val d'Isere").Should().Equal("Валь-д'Изер", "Валь-д-Изер", "Вал-д-Изер");
        WinterSportsNames.VenueForm("Falun").Should().BeEmpty();

        // "Davos, Switzerland" carries a country suffix: the lookup reads
        // the venue out of it. A dateless title from another venue is
        // rejected, and the Russian form of the venue still matches.
        var evt = CrossCountryEvent(
            "Womens 5km Heat Mass Start Free", new DateTime(2026, 12, 13), "3", "Davos, Switzerland");
        var otherVenue =
            "Лыжные гонки / Кубок мира 2026-27 / Анси / Женщины. Масс старт. Свободный стиль. 5 км / Okko";
        var rightVenue =
            "Лыжные гонки / Кубок мира 2026-27 / Давос / Женщины. Масс старт. Свободный стиль. 5 км / Okko";

        var rejection = Matcher.ValidateRelease(Release(otherVenue), evt);
        rejection.IsHardRejection.Should().BeTrue();
        rejection.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(otherVenue, evt).Should().Be(0);

        var match = Matcher.ValidateRelease(Release(rightVenue), evt);
        match.IsHardRejection.Should().BeFalse();
        match.IsMatch.Should().BeTrue();
        Scorer.CalculateMatchScore(rightVenue, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Fact]
    public void VenueGuardNamesADifferentVenueInEitherScript()
    {
        // The guard folds the title once and tests the cached forms: the
        // event's own form, in Russian or in the English key, is the event's
        // venue; another venue's Russian form or English name is a different
        // race; a title naming no venue names none.
        var hochfilzen = WinterSportsNames.VenueForm("Hochfilzen");

        WinterSportsNames.NamesAnotherVenue("Биатлон. Кубок мира. Хохфильцен. Мужчины", hochfilzen)
            .Should().BeFalse();
        WinterSportsNames.NamesAnotherVenue("Biathlon World Cup Hochfilzen Mens Sprint", hochfilzen)
            .Should().BeFalse();
        WinterSportsNames.NamesAnotherVenue("Биатлон. Кубок мира. Поклюка. Мужчины", hochfilzen)
            .Should().BeTrue();
        WinterSportsNames.NamesAnotherVenue("Biathlon World Cup Pokljuka Mens Sprint", hochfilzen)
            .Should().BeTrue();
        WinterSportsNames.NamesAnotherVenue("Биатлон. Кубок мира. Мужчины. Спринт", hochfilzen)
            .Should().BeFalse();

        // An unlisted event venue names no own form, so any listed venue in
        // the title is a different race, in either script.
        WinterSportsNames.NamesAnotherVenue("Biathlon World Cup Pokljuka", Array.Empty<string>())
            .Should().BeTrue();
        WinterSportsNames.NamesAnotherVenue("Биатлон. Кубок мира. Поклюка", Array.Empty<string>())
            .Should().BeTrue();
        WinterSportsNames.NamesAnotherVenue("Biathlon World Cup Falun", Array.Empty<string>())
            .Should().BeFalse();
    }

    [Fact]
    public void LocationWithASuffixWithoutACommaResolvesToItsVenue()
    {
        // A country word without a comma, and a spelling variant of the
        // table key, still resolve: "Saint Moritz" reads as "St. Moritz"
        // and "Davos Switzerland" as "Davos". The reporter's Super G title
        // names Санкт-Мориц, so it is the event's race, while a title from
        // another venue is still a different race.
        WinterSportsNames.VenueForm("Saint Moritz").Should().Equal("Санкт-Мориц");
        WinterSportsNames.VenueForm("Davos Switzerland").Should().Equal("Давос");
        WinterSportsNames.VenueForm("Madonna di Campiglio Italy").Should().Equal("Мадонна-ди-Кампильо");

        var evt = AlpineEvent("Womens Super G at St. Moritz", new DateTime(2026, 12, 18), "10", "Saint Moritz");

        var validation = Matcher.ValidateRelease(Release(AlpineSuperG), evt);
        validation.IsHardRejection.Should().BeFalse();
        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        Scorer.CalculateMatchScore(AlpineSuperG, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);

        var otherVenue =
            "Горные лыжи. Кубок мира 2026-2027. Анси . Женщины. Супергигант. Eurosport HD 1080p WEB-DL";
        var rejection = Matcher.ValidateRelease(Release(otherVenue), evt);
        rejection.IsHardRejection.Should().BeTrue();
        rejection.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(otherVenue, evt).Should().Be(0);
    }

    [Fact]
    public void UnlistedVenueFallsBackToTheStageNumber()
    {
        // The event's venue is not listed, so absence proves nothing, and
        // the title names no venue. The stage ordinal stands in: the right
        // stage matches and another stage is a different race.
        WinterSportsNames.StageOrdinal("Кубок мира 2026-27. 3-й этап").Should().Be(3);
        WinterSportsNames.StageOrdinal("Мужчины. Масс-старт 15 км").Should().BeNull();

        var evt = BiathlonEvent("Mens 15km Mass Start", new DateTime(2026, 12, 13), "3", "Östersund");
        var rightStage =
            "Биатлон / Кубок мира 2026-27. 3-й этап. Мужчины. Масс-старт 15 км / Eurosport HD 1080p WEB-DL";
        var otherStage =
            "Биатлон / Кубок мира 2026-27. 5-й этап. Мужчины. Масс-старт 15 км / Eurosport HD 1080p WEB-DL";

        var match = Matcher.ValidateRelease(Release(rightStage), evt);
        match.IsHardRejection.Should().BeFalse();
        match.IsMatch.Should().BeTrue();

        var rejection = Matcher.ValidateRelease(Release(otherStage), evt);
        rejection.IsHardRejection.Should().BeTrue();
        rejection.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(otherStage, evt).Should().Be(0);
    }

    [Fact]
    public void DatelessReleaseFromAnotherStageIsRejectedWhenTheEventNamesNoVenue()
    {
        // The event names no venue, so the stage ordinal is the round
        // guard: a dateless stage-7 release is the round-7 race and must
        // not file under the round-3 event as well.
        var round3 = BiathlonEvent("Mens 15km Mass Start", new DateTime(2026, 12, 13), "3");
        var round7 = BiathlonEvent("Mens 15km Mass Start", new DateTime(2026, 12, 13), "7");
        var release =
            "Биатлон / Кубок мира 2026-27. 7-й этап. Мужчины. Масс-старт 15 км / Eurosport HD 1080p WEB-DL";

        var rejection = Matcher.ValidateRelease(Release(release), round3);
        rejection.IsHardRejection.Should().BeTrue();
        rejection.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(release, round3).Should().Be(0);

        var match = Matcher.ValidateRelease(Release(release), round7);
        match.IsHardRejection.Should().BeFalse();
        match.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            match.Confidence,
            string.Join(", ", match.MatchReasons),
            string.Join(", ", match.Rejections));
        Scorer.CalculateMatchScore(release, round7)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Fact]
    public void DatelessReleaseNamingTheVenueInItsRealRussianSpellingMatches()
    {
        // "Рупольдинг" is not the transliteration of "Ruhpolding"
        // ("рухполдинг"), and "Титизе-Нойштадт" is not "титизе неуштадт".
        // A dateless release that names the venue in its real Russian
        // spelling is the right race, not a missing venue.
        var biathlon = BiathlonEvent("Mens 15km Mass Start", new DateTime(2026, 12, 13), "3", "Ruhpolding");
        var ruhpool =
            "Биатлон / Кубок мира 2026-27. 3-й этап. Рупольдинг . Мужчины. Масс-старт 15 км / Eurosport HD 1080p WEB-DL";

        var validation = Matcher.ValidateRelease(Release(ruhpool), biathlon);
        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        validation.IsHardRejection.Should().BeFalse();
        Scorer.CalculateMatchScore(ruhpool, biathlon)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);

        // A dateless title from another listed venue is still a different
        // race: the guard reads the venue from the table, not from a guess.
        var otherVenue =
            "Биатлон / Кубок мира 2026-27. 3-й этап. Поклюка . Мужчины. Масс-старт 15 км / Eurosport HD 1080p WEB-DL";
        var rejection = Matcher.ValidateRelease(Release(otherVenue), biathlon);
        rejection.IsHardRejection.Should().BeTrue();
        rejection.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(otherVenue, biathlon).Should().Be(0);

        var jumping = SkiJumpingEvent("Mens Individual Large Hill", new DateTime(2026, 12, 11), "4", "Titisee-Neustadt");
        var titisee =
            "Прыжки на лыжах с трамплина. Кубок мира 2026-2027. Титизе-Нойштадт. Мужчины. HS 140. Индивидуальные соревнования. Eurosport HD 1080p WEB-DL";
        Matcher.ValidateRelease(Release(titisee), jumping).IsMatch.Should().BeTrue();
        Scorer.CalculateMatchScore(titisee, jumping)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Fact]
    public void DatelessReleaseMatchesWhenTheEventNamesNoVenue()
    {
        // The event names no venue and the title carries no date, so the
        // event's missing data must not become a hard conflict: the date is
        // the only guard left, and a dateless title that names the venue,
        // the gender, the discipline and the distance is the event's race.
        var evt = BiathlonEvent("Mens 15km Mass Start", new DateTime(2026, 12, 13), "3");

        var validation = Matcher.ValidateRelease(Release(BiathlonMassStartDateless), evt);
        validation.IsHardRejection.Should().BeFalse();
        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        Scorer.CalculateMatchScore(BiathlonMassStartDateless, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Fact]
    public void EventTitleAloneCarryingTheVenueStillGuardsTheRace()
    {
        // "Planica - Practice 2" carries the venue in its title alone, so
        // the guard reads it there: a dateless title from another venue is a
        // different race, and the right venue in its Russian spelling still
        // matches.
        var evt = SkiJumpingEvent("Planica - Practice 2", new DateTime(2026, 12, 20), "5");
        var otherVenue =
            "Прыжки на лыжах с трамплина. Кубок мира 2026-27. Хохфильцен. Мужчины. Eurosport HD 1080p WEB-DL";
        var rightVenue =
            "Прыжки на лыжах с трамплина. Кубок мира 2026-27. Планица. Мужчины. Eurosport HD 1080p WEB-DL";

        var rejection = Matcher.ValidateRelease(Release(otherVenue), evt);
        rejection.IsHardRejection.Should().BeTrue();
        rejection.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(otherVenue, evt).Should().Be(0);

        var match = Matcher.ValidateRelease(Release(rightVenue), evt);
        match.IsHardRejection.Should().BeFalse();
        match.IsMatch.Should().BeTrue();
        Scorer.CalculateMatchScore(rightVenue, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Theory]
    [InlineData("Biathlon World Cup - Mens 15km Mass Start")]
    [InlineData("World Cup - Mens 15km Mass Start")]
    [InlineData("Mens 15km Mass Start - Biathlon World Cup")]
    public void SeriesNameInAnEventTitleIsNotAVenue(string eventTitle)
    {
        // A hub row can carry the series name where a venue would sit. The
        // segment is the series, not a place, so the venue guard must not
        // run on it: the reporter's title names the venue (Анси), the
        // gender, the discipline and the distance of this event.
        var evt = BiathlonEvent(eventTitle, new DateTime(2026, 12, 13), "3");

        LeagueReleaseNamePolicy.HasIdentityConflict(BiathlonMassStart, evt).Should().BeFalse();
        var validation = Matcher.ValidateRelease(Release(BiathlonMassStart), evt);
        validation.IsHardRejection.Should().BeFalse();
        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        Scorer.CalculateMatchScore(BiathlonMassStart, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Fact]
    public void HubVenueSpellingsOfTheAnnecyStageMatchTheReportersTitle()
    {
        // The hub holds the Annecy biathlon stage under the city
        // "Le Grand-Bornand", in four spellings. The reporter's title
        // names the stage in its Russian form Анси, so the venue table
        // has to read the hub spellings, or the release is rejected for
        // its own race.
        WinterSportsNames.VenueForm("Le Grand-Bornand")
            .Should().Equal("Анси", "Гран-Борнан", "Ле-Гран-Борнан");
        WinterSportsNames.VenueForm("Le Grand Bornand")
            .Should().Equal("Анси", "Гран-Борнан", "Ле-Гран-Борнан");
        WinterSportsNames.VenueForm("Annecy-Le Grand-Bornand")
            .Should().Equal("Анси", "Гран-Борнан", "Ле-Гран-Борнан");
        WinterSportsNames.VenueForm("Annecy-Le Grand Bornand")
            .Should().Equal("Анси", "Гран-Борнан", "Ле-Гран-Борнан");

        var evt = BiathlonEvent(
            "Mens 15km Mass Start at Le Grand-Bornand", new DateTime(2026, 12, 13), "3", "Le Grand-Bornand");

        LeagueReleaseNamePolicy.HasIdentityConflict(BiathlonMassStart, evt).Should().BeFalse();
        var validation = Matcher.ValidateRelease(Release(BiathlonMassStart), evt);
        validation.IsHardRejection.Should().BeFalse();
        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        Scorer.CalculateMatchScore(BiathlonMassStart, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);

        // The dateless title ties through the venue: Анси is one of the
        // accepted forms of the hub's city.
        var dateless = Matcher.ValidateRelease(Release(BiathlonMassStartDateless), evt);
        dateless.IsHardRejection.Should().BeFalse();
        dateless.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            dateless.Confidence,
            string.Join(", ", dateless.MatchReasons),
            string.Join(", ", dateless.Rejections));
        Scorer.CalculateMatchScore(BiathlonMassStartDateless, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Fact]
    public void AnnecyStageIsOneVenueUnderEverySpelling()
    {
        // The hub holds the Annecy stage under several spellings of the
        // city, and the guard has to read them as one venue: the event's
        // own venue under another spelling is not "another venue", in
        // either script, and a Location spelled without a table key still
        // resolves to the stage.
        WinterSportsNames.VenueForm("Annecy")
            .Should().Equal("Анси", "Гран-Борнан", "Ле-Гран-Борнан");
        WinterSportsNames.VenueForm("Grand-Bornand")
            .Should().Equal("Анси", "Гран-Борнан", "Ле-Гран-Борнан");
        WinterSportsNames.VenueForm("Grand Bornand")
            .Should().Equal("Анси", "Гран-Борнан", "Ле-Гран-Борнан");

        var own = WinterSportsNames.VenueForm("Le Grand-Bornand");

        // The English release names the stage by its other city: Annecy
        // is the event's venue, not another one.
        WinterSportsNames.NamesAnotherVenue(
                "Biathlon World Cup 2026.12.13.Annecy.Mens.15km.Mass.Start.1080p.WEB.h264", own)
            .Should().BeFalse();
        // The mirror: a Location of "Annecy" reads Гран-Борнан as its own.
        WinterSportsNames.NamesAnotherVenue(
                "Биатлон / Кубок мира 2026-27. 3-й этап. Гран-Борнан. Мужчины. Масс-старт 15 км / Eurosport HD 1080p WEB-DL",
                WinterSportsNames.VenueForm("Annecy"))
            .Should().BeFalse();
        // A Location spelled without a table key resolves to the stage.
        WinterSportsNames.NamesAnotherVenue(
                "Биатлон / Кубок мира 2026-27. 3-й этап. Гран-Борнан. Мужчины. Масс-старт 15 км / Eurosport HD 1080p WEB-DL",
                WinterSportsNames.VenueForm("Grand-Bornand"))
            .Should().BeFalse();

        // The guard still reads a listed venue that is not the stage as a
        // different race, in either script.
        WinterSportsNames.NamesAnotherVenue("Biathlon World Cup Pokljuka Mens Sprint", own)
            .Should().BeTrue();
        WinterSportsNames.NamesAnotherVenue(
                "Биатлон / Кубок мира 2026-27. Давос. Мужчины. Масс-старт 15 км / Eurosport HD 1080p WEB-DL", own)
            .Should().BeTrue();
    }

    [Theory]
    [InlineData("Le Grand-Bornand")]
    [InlineData("Annecy")]
    [InlineData("Grand-Bornand")]
    public void AnnecyStageReleaseMatchesUnderEveryHubSpelling(string location)
    {
        // End to end: the hub holds the stage under the city
        // "Le Grand-Bornand", a release can name it "Annecy" or
        // "Гран-Борнан", and the event's own venue must not read as
        // another venue in either script.
        var evt = BiathlonEvent("Mens 15km Mass Start", new DateTime(2026, 12, 13), "3", location);
        var english = "Biathlon World Cup 2026.12.13.Annecy.Mens.15km.Mass.Start.1080p.WEB.h264";
        var russian =
            "Биатлон / Кубок мира 2026-27. 3-й этап. Гран-Борнан. Мужчины. Масс-старт 15 км / Eurosport HD [13.12.2026, Биатлон, IPTV/1080p/50fps, MKV/H.264, RU/EN] RUS";

        foreach (var release in new[] { english, russian })
        {
            LeagueReleaseNamePolicy.HasIdentityConflict(release, evt).Should().BeFalse();
            var validation = Matcher.ValidateRelease(Release(release), evt);
            validation.IsHardRejection.Should().BeFalse();
            validation.IsMatch.Should().BeTrue(
                "confidence was {0}; matches were {1}; rejections were {2}",
                validation.Confidence,
                string.Join(", ", validation.MatchReasons),
                string.Join(", ", validation.Rejections));
            Scorer.CalculateMatchScore(release, evt)
                .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
        }
    }

    [Theory]
    [MemberData(nameof(SessionWordFirstEventTitles))]
    public void SessionWordFirstInAnEventTitleIsNotAVenue(Event evt, string title)
    {
        // A hub row can carry the session word first and the venue second:
        // "Mass Start - Annecy", "Qualifying - Hochfilzen", "Heat - Davos"
        // and "Practice - Planica". The session word names the race, not a
        // place, so the venue guard must not run on it: the release names
        // the venue in its Russian form, the gender and the discipline.
        LeagueReleaseNamePolicy.HasIdentityConflict(title, evt).Should().BeFalse();
        var validation = Matcher.ValidateRelease(Release(title), evt);
        validation.IsHardRejection.Should().BeFalse();
        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        Scorer.CalculateMatchScore(title, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    public static IEnumerable<object[]> SessionWordFirstEventTitles()
    {
        // "Mass Start" is a discipline word of the table; "Qualifying",
        // "Heat", "Practice" and "Team" are session words beside the table.
        // The releases of the session-word rows carry no discipline word of
        // their own, so the venue guard is the only check that could read
        // the first segment as a place.
        yield return new object[]
        {
            BiathlonEvent("Mass Start - Annecy", new DateTime(2026, 12, 13), "3"),
            BiathlonMassStart
        };
        yield return new object[]
        {
            BiathlonEvent("Qualifying - Hochfilzen", new DateTime(2026, 12, 13), "3"),
            "Биатлон / Кубок мира 2026-27. 3-й этап. Хохфильцен . Мужчины / Eurosport HD 1080p WEB-DL"
        };
        yield return new object[]
        {
            CrossCountryEvent("Heat - Davos", new DateTime(2026, 12, 13), "3"),
            "Лыжные гонки / Кубок мира 2026-27 / 3-й этап / Давос / Женщины / Okko 1080p WEB-DL"
        };
        yield return new object[]
        {
            SkiJumpingEvent("Practice - Planica", new DateTime(2026, 12, 20), "5"),
            "Прыжки на лыжах с трамплина. Кубок мира 2026-27. Планица. Мужчины. Eurosport HD 1080p WEB-DL"
        };
        yield return new object[]
        {
            SkiJumpingEvent("Mens Team Large Hill - Engelberg", new DateTime(2026, 12, 11), "4"),
            "Прыжки на лыжах с трамплина. Кубок мира 2026-2027. Энгельберг . Мужчины. Eurosport HD 1080p WEB-DL"
        };
    }

    [Theory]
    [MemberData(nameof(SessionFirstVenueGuardCases))]
    public void ReleaseFromAnotherVenueIsRejectedForASessionFirstEvent(Event evt, string release)
    {
        // A hub row can title the session first: "Mass Start - Annecy",
        // "Heat - Davos". The venue guard reads the venue the same way the
        // identity tie does, so a release from another venue is a different
        // race even when the day, the stage and the words all agree.
        LeagueReleaseNamePolicy.HasIdentityConflict(release, evt).Should().BeTrue();
        var validation = Matcher.ValidateRelease(Release(release), evt);
        validation.IsHardRejection.Should().BeTrue();
        validation.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(release, evt).Should().Be(0);
    }

    public static IEnumerable<object[]> SessionFirstVenueGuardCases()
    {
        // The Davos mass start on the Annecy day and stage: the same-day,
        // wrong-race release the issue warns of.
        yield return new object[]
        {
            BiathlonEvent("Mass Start - Annecy", new DateTime(2026, 12, 13), "3"),
            "Биатлон / Кубок мира 2026-27. 3-й этап. Давос . Мужчины. Масс-старт 15 км / Eurosport HD [13.12.2026, Биатлон, IPTV/1080p/50fps, MKV/H.264, RU/EN] RUS"
        };
        // The dateless Анси heat against the Davos event: the release names
        // a listed venue that is not the event's venue.
        yield return new object[]
        {
            CrossCountryEvent("Heat - Davos", new DateTime(2026, 12, 13), "3"),
            "Лыжные гонки / Кубок мира 2026-27 / 3-й этап / Анси / Женщины / Okko 1080p WEB-DL"
        };
    }

    [Theory]
    [InlineData("Large Hill - Engelberg",
        "Прыжки на лыжах с трамплина. Кубок мира 2026-2027. Энгельберг . Мужчины. Eurosport HD 1080p WEB-DL")]
    [InlineData("Normal Hill - Planica",
        "Прыжки на лыжах с трамплина. Кубок мира 2026-27. Планица. Мужчины. Eurosport HD 1080p WEB-DL")]
    [InlineData("Training - Planica",
        "Прыжки на лыжах с трамплина. Кубок мира 2026-27. Планица. Мужчины. Eurosport HD 1080p WEB-DL")]
    public void HillClassOrTrainingFirstInAnEventTitleIsNotAVenue(string eventTitle, string title)
    {
        // A hub row can carry the hill class or "Training" first: "Large
        // Hill - Engelberg". The word names the race day, not a place, so
        // the venue guard must not run on it: the release names the venue
        // in its Russian form.
        var evt = SkiJumpingEvent(eventTitle, new DateTime(2026, 12, 20), "5");

        LeagueReleaseNamePolicy.HasIdentityConflict(title, evt).Should().BeFalse();
        var validation = Matcher.ValidateRelease(Release(title), evt);
        validation.IsHardRejection.Should().BeFalse();
        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        Scorer.CalculateMatchScore(title, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Theory]
    [InlineData("Qualifying", true)]
    [InlineData("Heats", true)]
    [InlineData("Practice", true)]
    [InlineData("Run", true)]
    [InlineData("Team", true)]
    [InlineData("Training", true)]
    [InlineData("Mass Start", true)]
    [InlineData("Слалом", true)]
    [InlineData("Davos", false)]
    [InlineData("Hochfilzen", false)]
    [InlineData("Madonna di Campiglio", false)]
    public void SessionOrFormatWordsAreNotVenueSegments(string segment, bool expected)
    {
        WinterSportsNames.NamesSessionOrFormatWord(segment).Should().Be(expected);
    }

    [Fact]
    public void DayAndMonthWithoutAYearIsADateTheGuardUses()
    {
        // Beside an event of 13.12, a title that names 21.12 without a year
        // still names a different day.
        var evt = BiathlonEvent("Mens 15km Mass Start", new DateTime(2026, 12, 13), "3");
        var otherDay =
            "Биатлон / Кубок мира 2026-27. 3-й этап. Анси . Мужчины. Масс-старт 15 км / 21.12 / Eurosport HD 1080p WEB-DL";

        var validation = Matcher.ValidateRelease(Release(otherDay), evt);
        validation.IsHardRejection.Should().BeTrue();
        validation.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(otherDay, evt).Should().Be(0);
    }

    [Fact]
    public void YearFirstDateOrSeasonSpanOfAnotherEditionIsRejected()
    {
        // "2017.12.13" is a year-first date and "2017-18" a season span of
        // another edition. The day-first pattern reads neither, so the guard
        // compares the title's year words against the event year.
        var evt = BiathlonEvent("Mens 15km Mass Start", new DateTime(2026, 12, 13), "3", "Annecy");

        var yearFirst = "Biathlon World Cup 2017.12.13.Annecy.Mens.15km.Mass.Start.1080p.WEB.h264";
        var validation = Matcher.ValidateRelease(Release(yearFirst), evt);
        validation.IsHardRejection.Should().BeTrue();
        validation.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(yearFirst, evt).Should().Be(0);

        var otherSeason =
            "Биатлон / Кубок мира 2017-18. 5-й этап. Анси . Мужчины. Масс-старт 15 км / Eurosport HD 1080p WEB-DL";
        var seasonValidation = Matcher.ValidateRelease(Release(otherSeason), evt);
        seasonValidation.IsHardRejection.Should().BeTrue();
        seasonValidation.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(otherSeason, evt).Should().Be(0);
    }

    [Fact]
    public void SeasonSpanCoveringTheEventYearIsNotAConflict()
    {
        // The 2025-26 season covers March 2026: the span names the event's
        // year at its tail, so the guard does not call the dateless title
        // another edition.
        var relay = BiathlonEvent("Mixed Team Relay", new DateTime(2026, 3, 7), "10");
        var release =
            "Биатлон / Кубок мира 2025-26. 10-й этап. Контиолахти . Смешанная эстафета 4x6 км / Eurosport HD 1080p WEB-DL";

        LeagueReleaseNamePolicy.HasIdentityConflict(release, relay).Should().BeFalse();
        LeagueReleaseNamePolicy.HasStrongEventIdentity(release, relay).Should().BeTrue();
    }

    [Fact]
    public void PreviousEditionSeasonSpanIsAConflict()
    {
        // The 2025/26 season ends in spring 2026, so a December 2026 race
        // is the 2026/27 season. A title that names the previous span is
        // another edition even though the span contains the event year,
        // dateless or with a 2025 broadcast date of its own.
        var evt = AlpineEvent("Mens Slalom at Madonna di Campiglio", new DateTime(2026, 12, 23), "14", "Madonna di Campiglio");
        var dateless =
            "Горные лыжи. Кубок мира 2025-2026. Мадонна-ди-Кампильо . Мужчины. Слалом. Eurosport HD 1080p WEB-DL";
        var dated =
            "Горные лыжи. Кубок мира 2025-2026. Мадонна-ди-Кампильо . Мужчины. Слалом. Eurosport HD [23.12.2025, WEB-DL, 720p, 50 fps, MKV, H.264, RU/EN/INT] RUS";

        LeagueReleaseNamePolicy.HasIdentityConflict(dateless, evt).Should().BeTrue();
        var validation = Matcher.ValidateRelease(Release(dateless), evt);
        validation.IsHardRejection.Should().BeTrue();
        validation.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(dateless, evt).Should().Be(0);

        LeagueReleaseNamePolicy.HasIdentityConflict(dated, evt).Should().BeTrue();
        var datedValidation = Matcher.ValidateRelease(Release(dated), evt);
        datedValidation.IsHardRejection.Should().BeTrue();
        datedValidation.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(dated, evt).Should().Be(0);
    }

    [Fact]
    public void SeasonSpanCoversOnlyTheSeasonItNames()
    {
        // A span names its head year's autumn and its tail year's spring.
        WinterSportsNames.SeasonSpanOfAnotherSeason(
            "Кубок мира 2026-2027", new DateTime(2026, 12, 23)).Should().BeFalse();
        WinterSportsNames.SeasonSpanOfAnotherSeason(
            "Кубок мира 2025-2026", new DateTime(2026, 12, 23)).Should().BeTrue();
        WinterSportsNames.SeasonSpanOfAnotherSeason(
            "Кубок мира 2025-26", new DateTime(2026, 3, 7)).Should().BeFalse();
        WinterSportsNames.SeasonSpanOfAnotherSeason(
            "Кубок мира 2026/27", new DateTime(2027, 3, 7)).Should().BeFalse();
        WinterSportsNames.SeasonSpanOfAnotherSeason(
            "Мужчины. Масс-старт 15 км", new DateTime(2026, 12, 13)).Should().BeFalse();
    }

    [Fact]
    public void MensReleaseIsRejectedForWomensEventOnSameDay()
    {
        var evt = AlpineEvent("Womens Slalom at Madonna di Campiglio", new DateTime(2026, 12, 23), "14", "Madonna di Campiglio");

        var validation = Matcher.ValidateRelease(Release(AlpineSlalom), evt);

        validation.IsHardRejection.Should().BeTrue();
        validation.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(AlpineSlalom, evt).Should().Be(0);
    }

    [Fact]
    public void GiantSlalomIsNotSlalom()
    {
        var giantSlalom = AlpineEvent("Mens Giant Slalom at Alta Badia", new DateTime(2026, 12, 20), "12", "Alta Badia");
        Matcher.ValidateRelease(Release(AlpineGiantSlalom), giantSlalom).IsMatch.Should().BeTrue();
        Scorer.CalculateMatchScore(AlpineGiantSlalom, giantSlalom)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);

        var slalom = AlpineEvent("Mens Slalom at Madonna di Campiglio", new DateTime(2026, 12, 20), "12", "Madonna di Campiglio");
        var validation = Matcher.ValidateRelease(Release(AlpineGiantSlalom), slalom);
        validation.IsHardRejection.Should().BeTrue();
        validation.IsMatch.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(DisciplineWordMatchCases))]
    public void RussianDisciplineWordsMapToTheirEnglishEvents(Event evt, string title)
    {
        var validation = Matcher.ValidateRelease(Release(title), evt);
        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        validation.IsHardRejection.Should().BeFalse();
        Scorer.CalculateMatchScore(title, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    public static IEnumerable<object[]> DisciplineWordMatchCases()
    {
        // The Russian discipline words of the issue that no other test
        // exercises, each against the English event title it maps onto.
        yield return new object[]
        {
            AlpineEvent("Mens Downhill at Kitzbuhel", new DateTime(2026, 12, 13), "3", "Kitzbuhel"),
            "Горные лыжи. Кубок мира 2026-2027. Кицбюэль . Мужчины. Скоростной спуск. Eurosport HD [13.12.2026, WEB-DL, 1080p, 50 fps, MKV, H.264, RU/EN] RUS"
        };
        yield return new object[]
        {
            CrossCountryEvent("Mens Pursuit", new DateTime(2026, 12, 13), "3", "Davos"),
            "Лыжные гонки / Кубок мира 2026-27 / Давос / Мужчины. Гонка преследования / 20 км / Okko [13.12.2026, Лыжные гонки, WEB-DL/1080p/50fps, MKV/H.264, RUS/INT]"
        };
        yield return new object[]
        {
            BiathlonEvent("Mens Individual", new DateTime(2026, 12, 13), "3", "Ruhpolding"),
            "Биатлон / Кубок мира 2026-27. 3-й этап. Рупольдинг . Мужчины. Индивидуальная гонка / 20 км / Eurosport HD [13.12.2026, Биатлон, IPTV/1080p/50fps, MKV/H.264, RU/EN] RUS"
        };
        yield return new object[]
        {
            CrossCountryEvent("Mens Team Sprint", new DateTime(2026, 12, 13), "3", "Davos"),
            "Лыжные гонки / Кубок мира 2026-27 / Давос / Командный спринт / Мужчины / Okko [13.12.2026, Лыжные гонки, WEB-DL/1080p/50fps, MKV/H.264, RUS/INT]"
        };
        yield return new object[]
        {
            CrossCountryEvent("Womens 10km Classic", new DateTime(2026, 12, 13), "3", "Davos"),
            "Лыжные гонки / Кубок мира 2026-27 / Давос / Классический стиль / 10 км / Женщины / Okko [13.12.2026, Лыжные гонки, WEB-DL/1080p/50fps, MKV/H.264, RUS/INT]"
        };
        yield return new object[]
        {
            BiathlonEvent("Mens Sprint", new DateTime(2026, 12, 13), "3", "Hochfilzen"),
            "Биатлон / Кубок мира 2026-27. 3-й этап. Хохфильцен . Мужчины. Спринт / Eurosport HD [13.12.2026, Биатлон, IPTV/1080p/50fps, MKV/H.264, RU/EN] RUS"
        };
        yield return new object[]
        {
            SkiJumpingEvent("Mens Team Large Hill Final", new DateTime(2026, 12, 13), "3", "Engelberg"),
            "Прыжки на лыжах с трамплина. Кубок мира 2026-2027. Энгельберг . Мужчины. HS 140. Финал. Eurosport HD [13.12.2026, IPTV, 1080p, 25 fps, MKV, H.264, RU/EN] RUS"
        };
        yield return new object[]
        {
            SkiJumpingEvent("Mens Team Large Hill Final", new DateTime(2026, 12, 13), "3", "Engelberg"),
            "Прыжки на лыжах с трамплина. Кубок мира 2026-2027. Энгельберг . Мужчины. HS 140. Финалы. Eurosport HD [13.12.2026, IPTV, 1080p, 25 fps, MKV, H.264, RU/EN] RUS"
        };
    }

    [Theory]
    [MemberData(nameof(ConflictingDisciplineWords))]
    public void ConflictingDisciplineWordsRejectTheRelease(Event evt, string title)
    {
        // "Командный спринт" must not collapse into "Спринт", and a
        // mirrored negative: a Спринт release is not the Pursuit race.
        LeagueReleaseNamePolicy.HasIdentityConflict(title, evt).Should().BeTrue();
        var validation = Matcher.ValidateRelease(Release(title), evt);
        validation.IsHardRejection.Should().BeTrue();
        validation.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(title, evt).Should().Be(0);
    }

    public static IEnumerable<object[]> ConflictingDisciplineWords()
    {
        yield return new object[]
        {
            CrossCountryEvent("Mens Sprint", new DateTime(2026, 12, 13), "3", "Davos"),
            "Лыжные гонки / Кубок мира 2026-27 / Давос / Командный спринт / Мужчины / Okko [13.12.2026, Лыжные гонки, WEB-DL/1080p/50fps, MKV/H.264, RUS/INT]"
        };
        yield return new object[]
        {
            CrossCountryEvent("Mens Pursuit", new DateTime(2026, 12, 13), "3", "Davos"),
            "Лыжные гонки / Кубок мира 2026-27 / Давос / Спринт / Мужчины / Okko [13.12.2026, Лыжные гонки, WEB-DL/1080p/50fps, MKV/H.264, RUS/INT]"
        };
    }

    [Fact]
    public void DualGenderUploadMatchesBothEvents()
    {
        var day = new DateTime(2026, 12, 22);
        var womens = AlpineEvent("Womens Slalom at Courchevel", day, "13", "Courchevel");
        var mens = AlpineEvent("Mens Slalom at Courchevel", day, "13", "Courchevel");

        Matcher.ValidateRelease(Release(AlpineDualGender), womens).IsMatch.Should().BeTrue();
        Matcher.ValidateRelease(Release(AlpineDualGender), mens).IsMatch.Should().BeTrue();
    }

    [Fact]
    public void QualificationReleaseIsRejectedForIndividualEvent()
    {
        var individual = SkiJumpingEvent("Mens Individual Large Hill", new DateTime(2026, 12, 20), "5");

        var qualification = Matcher.ValidateRelease(Release(SkiJumpingQualification), individual);
        qualification.IsHardRejection.Should().BeTrue();
        qualification.IsMatch.Should().BeFalse();

        Matcher.ValidateRelease(Release(SkiJumpingIndividual), individual).IsMatch.Should().BeTrue();

        var previousDay = SkiJumpingEvent("Mens Individual Large Hill", new DateTime(2026, 12, 19), "5");
        Matcher.ValidateRelease(Release(SkiJumpingIndividual), previousDay).IsHardRejection.Should().BeTrue();

        var qualificationEvent = SkiJumpingEvent("Mens Individual Large Hill Qualification", new DateTime(2026, 12, 18), "5");
        Matcher.ValidateRelease(Release(SkiJumpingIndividual), qualificationEvent).IsHardRejection.Should().BeTrue();
    }

    [Fact]
    public void SkiJumpingTitleWithNoDisciplineWordMatchesTheIndividualEvent()
    {
        // An upload can carry no discipline word at all: the hub names the
        // race "Mens Individual Large Hill" and the title says "HS 140".
        // For the ski jumping key the empty word set is the individual
        // race, while the qualification upload names a different one.
        var evt = SkiJumpingEvent("Mens Individual Large Hill", new DateTime(2026, 12, 19), "5");
        var noDisciplineWord =
            "Прыжки на лыжах с трамплина. Кубок мира 2026-2027. Энгельберг . Мужчины. HS 140. Eurosport HD [19.12.2026, IPTV, 1080p, 25 fps, MKV, H.264, RU/EN] RUS";
        var qualification =
            "Прыжки на лыжах с трамплина. Кубок мира 2026-2027. Энгельберг . Мужчины. Квалификация. Eurosport HD [19.12.2026, IPTV, 1080p, 25 fps, MKV, H.264, RU/EN] RUS";

        LeagueReleaseNamePolicy.HasIdentityConflict(noDisciplineWord, evt).Should().BeFalse();
        var validation = Matcher.ValidateRelease(Release(noDisciplineWord), evt);
        validation.IsHardRejection.Should().BeFalse();
        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        Scorer.CalculateMatchScore(noDisciplineWord, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);

        var rejection = Matcher.ValidateRelease(Release(qualification), evt);
        rejection.IsHardRejection.Should().BeTrue();
        rejection.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(qualification, evt).Should().Be(0);
    }

    [Fact]
    public void HubSprintFinalNameMatchesTheFinalsUpload()
    {
        // The hub titles the sprint final "Womens Sprint Free" with no
        // Final word, while the upload says Финалы: the final round is the
        // default, so the word sets are equal and the dated upload is the
        // event's race.
        var evt = CrossCountryEvent("Womens Sprint Free", new DateTime(2027, 1, 30), "5", "Toblach");

        var validation = Matcher.ValidateRelease(Release(CrossCountrySprintFinals), evt);
        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        validation.IsHardRejection.Should().BeFalse();
        Scorer.CalculateMatchScore(CrossCountrySprintFinals, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Fact]
    public void HubQualificationNameMatchesTheQualificationUpload()
    {
        // Qualification stays a token: the qualification upload names the
        // same three words as the hub event, and the finals upload does
        // not, in both directions.
        var evt = CrossCountryEvent("Womens Sprint Qualification Free", new DateTime(2027, 1, 30), "5", "Toblach");

        var validation = Matcher.ValidateRelease(Release(CrossCountrySprintQualification), evt);
        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        validation.IsHardRejection.Should().BeFalse();
        Scorer.CalculateMatchScore(CrossCountrySprintQualification, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);

        var rejection = Matcher.ValidateRelease(Release(CrossCountrySprintFinals), evt);
        rejection.IsHardRejection.Should().BeTrue();
        rejection.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(CrossCountrySprintFinals, evt).Should().Be(0);
    }

    [Fact]
    public void FinalClimbSessionNameIsNotAFinalRace()
    {
        // "Final Climb" is a session of the mass start, not a final race:
        // the hub name gives {Mass Start, Free} once Final is set aside,
        // the same words the dated upload carries.
        var evt = CrossCountryEvent("Womens 10km Mass Start Free - Final Climb", new DateTime(2027, 1, 10), "6", "Val di Fiemme");

        LeagueReleaseNamePolicy.HasStrongEventIdentity(CrossCountryMassStartFinalClimb, evt).Should().BeTrue();
        var validation = Matcher.ValidateRelease(Release(CrossCountryMassStartFinalClimb), evt);
        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        validation.IsHardRejection.Should().BeFalse();
        Scorer.CalculateMatchScore(CrossCountryMassStartFinalClimb, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Fact]
    public void TitleWithNoDateStageOrVenueIsNotAStrongMatch()
    {
        // The sport word, the series and a clean conflict check are the
        // same everywhere in the circuit: they prove nothing on their own.
        // An unlisted venue like Oestersund proves nothing by absence
        // either, so a title with no date, stage or venue is not the
        // event's race and stays out of the top grab score.
        var unlisted = BiathlonEvent("Mens 10km Sprint", new DateTime(2026, 12, 13), "3", "Oestersund");
        var russian = "Биатлон / Кубок мира 2026-27. Мужчины. Спринт 10 км / Eurosport HD 1080p";

        LeagueReleaseNamePolicy.HasStrongEventIdentity(russian, unlisted).Should().BeFalse();
        Scorer.CalculateMatchScore(russian, unlisted).Should().BeLessThan(ReleaseMatchScorer.AutoGrabMatchScore);

        // The English mirror: no year, so no date to tie to, and an event
        // with no location names no venue for the title to tie to. The
        // season qualifier keeps the generic event-title match below the
        // auto-grab threshold: only "mens" and "sprint" of its words read
        // in the title.
        var noLocation = BiathlonEvent("Mens 10km Sprint Season Opener", new DateTime(2026, 12, 13), "3");
        var english = "Biathlon World Cup Mens Sprint";

        LeagueReleaseNamePolicy.HasStrongEventIdentity(english, noLocation).Should().BeFalse();
        Scorer.CalculateMatchScore(english, noLocation).Should().BeLessThan(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Fact]
    public void MassStartDistanceRejectsOtherDistanceOnSameDay()
    {
        var evt = BiathlonEvent("Mens 15km Mass Start", new DateTime(2026, 12, 13), "3");
        var release =
            "Биатлон / Кубок мира 2026-27. 3-й этап. Анси . Мужчины. Масс-старт 10 км / Eurosport HD [13.12.2026, Биатлон, IPTV/1080p/50fps, MKV/H.264, RU/EN] RUS";

        var validation = Matcher.ValidateRelease(Release(release), evt);

        validation.IsHardRejection.Should().BeTrue();
        validation.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(release, evt).Should().Be(0);
    }

    [Fact]
    public void LargeHillReleaseIsRejectedForNormalHillEvent()
    {
        var day = new DateTime(2026, 12, 20);
        var largeHill = SkiJumpingEvent("Mens Individual Large Hill", day, "5");
        var normalHill = SkiJumpingEvent("Mens Individual Normal Hill", day, "5");

        Matcher.ValidateRelease(Release(SkiJumpingIndividual), largeHill).IsMatch.Should().BeTrue();

        var rejection = Matcher.ValidateRelease(Release(SkiJumpingIndividual), normalHill);
        rejection.IsHardRejection.Should().BeTrue();
        rejection.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(SkiJumpingIndividual, normalHill).Should().Be(0);
    }

    [Fact]
    public void RelayFormatUploadMatchesItsOwnFormatEvent()
    {
        // Kontiolahti ran both relay formats on 2018-03-10; only the
        // distances tell the two events apart.
        var day = new DateTime(2018, 3, 10);
        var fourBySix = BiathlonEvent("4x6km Mixed Relay", day, "10");
        var singleMixed = BiathlonEvent("6km + 7.5km Single Mixed Relay", day, "10");
        var release =
            "Биатлон / Кубок мира 2017-18. 10-й этап. Контиолахти . Смешанная эстафета 4x6 км / Eurosport HD [10.03.2018, Биатлон, IPTV/1080p/50fps, MKV/H.264, RUS/INT] RUS";

        Matcher.ValidateRelease(Release(release), fourBySix).IsMatch.Should().BeTrue();
        Scorer.CalculateMatchScore(release, fourBySix)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);

        var validation = Matcher.ValidateRelease(Release(release), singleMixed);
        validation.IsHardRejection.Should().BeTrue();
        validation.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(release, singleMixed).Should().Be(0);
    }

    [Fact]
    public void MixedTeamRelayUploadMatchesRelayEvent()
    {
        // "Team" is not a discipline word of its own, so a mixed relay event
        // reads as a relay and the upload is not rejected beside it.
        var relay = BiathlonEvent("Mixed Team Relay", new DateTime(2026, 3, 7), "10");
        var release =
            "Биатлон / Кубок мира 2025-26. 10-й этап. Контиолахти . Смешанная эстафета 4x6 км / Eurosport HD [07.03.2026, Биатлон, IPTV/1080p/50fps, MKV/H.264, RUS/INT] RUS";

        Matcher.ValidateRelease(Release(release), relay).IsMatch.Should().BeTrue();
        Scorer.CalculateMatchScore(release, relay)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Fact]
    public void SingleMixedRelayAndMixedRelayOnOneDayReadApart()
    {
        // The hub holds both relay formats on 2025-11-30 in Oestersund,
        // with no distance in either name: the Single word is the only
        // thing that tells the two races apart.
        var day = new DateTime(2025, 11, 30);
        var mixed = BiathlonEvent("Mixed Relay", day, "1", "Oestersund");
        var singleMixed = BiathlonEvent("Single Mixed Relay", day, "1", "Oestersund");

        var singleReleases = new[]
        {
            "Biathlon World Cup 2025.11.30.Oestersund.Single.Mixed.Relay.1080p.WEB.h264",
            "Биатлон / Кубок мира 2025-26. 1-й этап. Остерсунд. Одиночная смешанная эстафета / Eurosport HD [30.11.2025, Биатлон, IPTV/1080p/50fps, MKV/H.264, RUS/INT] RUS",
            "Биатлон / Кубок мира 2025-26. 1-й этап. Остерсунд. Сингл-микст / Eurosport HD [30.11.2025, Биатлон, IPTV/1080p/50fps, MKV/H.264, RUS/INT] RUS",
        };

        foreach (var release in singleReleases)
        {
            var validation = Matcher.ValidateRelease(Release(release), singleMixed);
            validation.IsMatch.Should().BeTrue(
                "confidence was {0}; matches were {1}; rejections were {2}",
                validation.Confidence,
                string.Join(", ", validation.MatchReasons),
                string.Join(", ", validation.Rejections));
            validation.IsHardRejection.Should().BeFalse();
            Scorer.CalculateMatchScore(release, singleMixed)
                .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);

            LeagueReleaseNamePolicy.HasStrongEventIdentity(release, singleMixed).Should().BeTrue();
            LeagueReleaseNamePolicy.HasStrongEventIdentity(release, mixed).Should().BeFalse();

            var rejection = Matcher.ValidateRelease(Release(release), mixed);
            rejection.IsHardRejection.Should().BeTrue();
            rejection.IsMatch.Should().BeFalse();
            Scorer.CalculateMatchScore(release, mixed).Should().Be(0);
        }

        // The plain mixed relay stays with its own event.
        var mixedRelay =
            "Биатлон / Кубок мира 2025-26. 1-й этап. Остерсунд. Смешанная эстафета / Eurosport HD [30.11.2025, Биатлон, IPTV/1080p/50fps, MKV/H.264, RUS/INT] RUS";

        var mixedValidation = Matcher.ValidateRelease(Release(mixedRelay), mixed);
        mixedValidation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            mixedValidation.Confidence,
            string.Join(", ", mixedValidation.MatchReasons),
            string.Join(", ", mixedValidation.Rejections));
        Scorer.CalculateMatchScore(mixedRelay, mixed)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);

        var mixedRejection = Matcher.ValidateRelease(Release(mixedRelay), singleMixed);
        mixedRejection.IsHardRejection.Should().BeTrue();
        mixedRejection.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(mixedRelay, singleMixed).Should().Be(0);
    }

    [Fact]
    public void CyrillicXRelayDistanceMatchesTheHubRelay()
    {
        // The hub names the relay "Mens 4x7.5km Relay" with a Latin x; a
        // Russian title writes "4х7,5 км" with a Cyrillic х and a comma.
        // The two read as one distance, or the distance guard rejects the
        // release of the very race it names.
        WinterSportsNames.Distances("Mens 4x7.5km Relay").Should().Equal("4x7.5");
        WinterSportsNames.Distances("Эстафета 4х7,5 км").Should().Equal("4x7.5");
        WinterSportsNames.Distances("Эстафета 4Х7,5 км").Should().Equal("4x7.5");
        WinterSportsNames.Distances("Эстафета 4X7,5 км").Should().Equal("4x7.5");

        var evt = BiathlonEvent("Mens 4x7.5km Relay", new DateTime(2025, 11, 29), "1", "Oestersund");
        var release =
            "Биатлон / Кубок мира 2025-26. 1-й этап. Остерсунд . Мужчины. Эстафета 4х7,5 км / Eurosport HD [29.11.2025, Биатлон, IPTV/1080p/50fps, MKV/H.264, RUS/INT] RUS";

        var validation = Matcher.ValidateRelease(Release(release), evt);
        validation.IsHardRejection.Should().BeFalse();
        validation.IsMatch.Should().BeTrue(
            "confidence was {0}; matches were {1}; rejections were {2}",
            validation.Confidence,
            string.Join(", ", validation.MatchReasons),
            string.Join(", ", validation.Rejections));
        Scorer.CalculateMatchScore(release, evt)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Fact]
    public void TeamEventRejectsIndividualRaceUpload()
    {
        var team = SkiJumpingEvent("Mens Team Large Hill", new DateTime(2026, 12, 11), "4");
        var individual =
            "Прыжки на лыжах с трамплина. Кубок мира 2026-2027. Титизе-Нойштадт . Мужчины. HS 140. Индивидуальные соревнования. Eurosport HD [11.12.2026, IPTV, 1080p, 25 fps, MKV, H.264, RU/EN] RUS";
        var teamRace =
            "Прыжки на лыжах с трамплина. Кубок мира 2026-2027. Титизе-Нойштадт . Мужчины. Команда. Eurosport HD [11.12.2026, IPTV, 1080p, 25 fps, MKV, H.264, RU/EN] RUS";

        var rejection = Matcher.ValidateRelease(Release(individual), team);
        rejection.IsHardRejection.Should().BeTrue();
        rejection.IsMatch.Should().BeFalse();

        // The mirror: a discipline named on one side only is a different
        // race, in both directions.
        var individualEvent = SkiJumpingEvent("Mens Individual Large Hill", new DateTime(2026, 12, 11), "4");
        var mirror = Matcher.ValidateRelease(Release(teamRace), individualEvent);
        mirror.IsHardRejection.Should().BeTrue();
        mirror.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(teamRace, individualEvent).Should().Be(0);

        Matcher.ValidateRelease(Release(teamRace), team).IsMatch.Should().BeTrue();
    }

    [Fact]
    public void EnglishWinterSportReleaseMatchesItsEvent()
    {
        var biathlon = BiathlonEvent("Mens 15km Mass Start", new DateTime(2026, 12, 13), "3");
        var biathlonRelease = "Biathlon World Cup 2026.12.13.Annecy.Mens.15km.Mass.Start.1080p.WEB.h264";
        Matcher.ValidateRelease(Release(biathlonRelease), biathlon).IsMatch.Should().BeTrue();
        Scorer.CalculateMatchScore(biathlonRelease, biathlon)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);

        var crossCountry = CrossCountryEvent("Womens 5km Heat Mass Start Free", new DateTime(2026, 12, 13), "3");
        var crossCountryRelease = "FIS Cross-Country Ski World Cup 2026.12.13.Davos.Womens.5km.Mass.Start.Free.1080p.WEB.h264";
        Matcher.ValidateRelease(Release(crossCountryRelease), crossCountry).IsMatch.Should().BeTrue();
        Scorer.CalculateMatchScore(crossCountryRelease, crossCountry)
            .Should().BeGreaterThanOrEqualTo(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    [Theory]
    [InlineData("FIS Alpine Masters", "Mens Slalom at Killington", "Mens Slalom at Killington")]
    [InlineData("FIS Alpine World Ski Championships", "Mens Downhill at Kitzbuhel", "Mens Downhill at Kitzbuhel")]
    [InlineData("FIS Ski Jumping World Championships", "Mens Individual Large Hill", "Mens Individual Large Hill")]
    // The alpine key predates the World Cup leagues, so the Championships
    // keep the alpine query they had before; only the Russian query is new.
    [InlineData("FIS Alpine Ski World Championships", "Mens Downhill at Kitzbuhel", "FIS Alpine 2026 Kitzbuhel")]
    [InlineData("Olympics Biathlon", "Mens 15km Mass Start", "Mens 15km Mass Start")]
    public void OtherWinterLeaguesKeepTheirQueries(string league, string title, string expectedQuery)
    {
        var evt = new Event
        {
            Title = title,
            Sport = "Skiing",
            Season = "2026",
            EventDate = new DateTime(2026, 12, 23, 0, 0, 0, DateTimeKind.Utc),
            BroadcastDate = new DateTime(2026, 12, 23),
            BroadcastDateVerified = true,
            League = new League { Name = league, Sport = "Skiing" }
        };

        QueryService.BuildEventQueries(evt).Should().Equal(expectedQuery);
    }

    [Fact]
    public void ChampionshipsLeagueKeepsTheAlpineKeyAndGenderGuard()
    {
        // "FIS Alpine Ski World Championships" is not a World Cup league,
        // but it keeps the alpine key and the guard on the English alpine
        // releases that key already carried.
        LeagueReleaseNamePolicy.LeagueKey("FIS Alpine Ski World Championships").Should().Be("FISAlpine");
        LeagueReleaseNamePolicy.UsesCompleteCatalogIdentity(new Event
        {
            Title = "Mens Slalom at Kitzbuhel",
            Sport = "Skiing",
            League = new League { Name = "FIS Alpine Ski World Championships", Sport = "Skiing" }
        }).Should().BeTrue();

        var evt = new Event
        {
            Title = "Mens Slalom at Kitzbuhel",
            Sport = "Skiing",
            Season = "2026",
            EventDate = new DateTime(2026, 1, 24, 0, 0, 0, DateTimeKind.Utc),
            BroadcastDate = new DateTime(2026, 1, 24),
            BroadcastDateVerified = true,
            Location = "Kitzbuhel",
            League = new League { Name = "FIS Alpine Ski World Championships", Sport = "Skiing" }
        };
        var release = "FIS Alpine Ski World Cup 2026.01.24.Kitzbuhel.Womens.Slalom.720p";

        var validation = Matcher.ValidateRelease(Release(release), evt);
        validation.IsHardRejection.Should().BeTrue();
        validation.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(release, evt).Should().Be(0);
    }

    [Fact]
    public void ChampionshipsLeagueDoesNotAutoGrabAWorldCupRelease()
    {
        // "FIS Alpine Ski World Championships" keeps the alpine key, but a
        // Russian World Cup title names another series than the event's
        // league. The Championships keeps the English alpine path, which
        // reads no identity out of the Russian title, so the race is not
        // filed as a Championships event.
        var evt = new Event
        {
            Title = "Mens Slalom at Kitzbuhel",
            Sport = "Skiing",
            Season = "2026",
            EventDate = new DateTime(2026, 1, 24, 0, 0, 0, DateTimeKind.Utc),
            BroadcastDate = new DateTime(2026, 1, 24),
            BroadcastDateVerified = true,
            Location = "Kitzbuhel",
            League = new League { Name = "FIS Alpine Ski World Championships", Sport = "Skiing" }
        };
        var release = "Горные лыжи. Кубок мира 2025-2026. Китцбюэль. Мужчины. Слалом. Eurosport HD [24.01.2026, WEB-DL, 1080p] RUS";

        LeagueReleaseNamePolicy.HasStrongEventIdentity(release, evt).Should().BeFalse();
        var validation = Matcher.ValidateRelease(Release(release), evt);
        validation.IsMatch.Should().BeFalse();
        Scorer.CalculateMatchScore(release, evt).Should().BeLessThan(ReleaseMatchScorer.AutoGrabMatchScore);
    }

    private static Event AlpineEvent(string title, DateTime date, string round, string? location = null) => new()
    {
        Title = title,
        Sport = "Skiing",
        Season = "2026",
        EventDate = DateTime.SpecifyKind(date, DateTimeKind.Utc),
        BroadcastDate = date,
        BroadcastDateVerified = true,
        Round = round,
        Location = location,
        League = new League { Name = "FIS Alpine Ski World Cup", Sport = "Skiing" }
    };

    private static Event BiathlonEvent(string title, DateTime date, string round, string? location = null) => new()
    {
        Title = title,
        Sport = "Skiing",
        Season = "2026-2027",
        EventDate = DateTime.SpecifyKind(date, DateTimeKind.Utc),
        BroadcastDate = date,
        BroadcastDateVerified = true,
        Round = round,
        Location = location,
        League = new League { Name = "Biathlon World Cup", Sport = "Skiing" }
    };

    private static Event CrossCountryEvent(string title, DateTime date, string round, string? location = null) => new()
    {
        Title = title,
        Sport = "Skiing",
        Season = "2026-2027",
        EventDate = DateTime.SpecifyKind(date, DateTimeKind.Utc),
        BroadcastDate = date,
        BroadcastDateVerified = true,
        Round = round,
        Location = location,
        League = new League { Name = "FIS Cross-Country Ski World Cup", Sport = "Skiing" }
    };

    private static Event SkiJumpingEvent(string title, DateTime date, string round, string? location = null) => new()
    {
        Title = title,
        Sport = "Skiing",
        Season = "2026",
        EventDate = DateTime.SpecifyKind(date, DateTimeKind.Utc),
        BroadcastDate = date,
        BroadcastDateVerified = true,
        Round = round,
        Location = location,
        League = new League { Name = "FIS Ski Jumping World Cup", Sport = "Skiing" }
    };

    private static ReleaseSearchResult Release(string title) => new()
    {
        Title = title,
        Guid = title,
        DownloadUrl = "http://fixture.invalid/" + Uri.EscapeDataString(title),
        Indexer = "Fixture"
    };

    private static (SportsParseResult Parsed, string EventTitle) ParseForImport(string title)
    {
        var sports = new SportsFileNameParser(NullLogger<SportsFileNameParser>.Instance).Parse(title);
        var media = new MediaFileParser(NullLogger<MediaFileParser>.Instance).Parse(title);
        var eventTitle = sports.Confidence >= 60 && !string.IsNullOrWhiteSpace(sports.EventTitle)
            ? sports.EventTitle
            : media.EventTitle;
        return (sports, eventTitle ?? string.Empty);
    }

    private static int LibraryScore(string sourceTitle, string eventTitle, Event evt, SportsParseResult parsed) =>
        LibraryImportService.CalculateMatchConfidence(
            eventTitle,
            evt.Title,
            parsed.Organization,
            evt,
            parsed.EventDate,
            parsed.EventYear ?? parsed.EventDate?.Year,
            parsed.RoundNumber,
            parsed.SeasonYearEnd,
            parsedLocation: parsed.Location,
            parsedSport: parsed.Sport,
            sourceTitle: sourceTitle);
}
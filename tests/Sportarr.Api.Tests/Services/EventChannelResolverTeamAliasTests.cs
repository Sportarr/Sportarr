using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Field report (#455): Sky Germany's Bundesliga guide lists a match only as a
/// countdown row with club codes ("BMG - BVB") and a later "Live: BL" block.
/// BuildEpgMatchesAsync only searched guide listings for full team names, so
/// no channel got a guide match and the resolver fell back to equal
/// league-mapping scores. Team ShortName and UserAliases are now searchable.
/// </summary>
public class EventChannelResolverTeamAliasTests
{
    private static readonly DateTime EventDate = new(2026, 11, 21, 14, 30, 0, DateTimeKind.Utc);

    private sealed class Fixture : IDisposable
    {
        public required SportarrDbContext Db { get; init; }
        public required int EpgSourceId { get; init; }
        public required League League { get; init; }
        public required Team HomeTeam { get; init; }
        public required Team AwayTeam { get; init; }
        public required Event Event { get; init; }
        public required IptvChannel A { get; init; }
        public required IptvChannel A2 { get; init; }
        public required IptvChannel B { get; init; }
        public required IptvChannel C { get; init; }
        public required IptvChannel D { get; init; }

        public void Dispose() => Db.Dispose();
    }

    private static SportarrDbContext Db() => new(
        new DbContextOptionsBuilder<SportarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static EventChannelResolverService Svc(SportarrDbContext db) =>
        new(db, Mock.Of<ILogger<EventChannelResolverService>>());

    private static Fixture BuildFixture(
        string homeShortName = "MGL",
        string awayShortName = "DOR",
        string? homeUserAliases = null,
        string? awayUserAliases = "BVB")
    {
        var db = Db();

        var source = new IptvSource
        {
            Name = "Provider",
            Url = "http://iptv.test/m3u",
            IsActive = true
        };
        db.IptvSources.Add(source);
        db.SaveChanges();

        var epgSource = new EpgSource
        {
            Name = "EPG",
            Url = "http://epg.test",
            IsActive = true
        };
        db.EpgSources.Add(epgSource);
        db.SaveChanges();

        var league = new League
        {
            Name = "Bundesliga",
            Sport = "Soccer"
        };
        db.Leagues.Add(league);
        db.SaveChanges();

        var home = new Team
        {
            Name = "Borussia Mönchengladbach",
            ShortName = homeShortName,
            UserAliases = homeUserAliases,
            Sport = "Soccer",
            LeagueId = league.Id
        };
        var away = new Team
        {
            Name = "Borussia Dortmund",
            ShortName = awayShortName,
            UserAliases = awayUserAliases,
            Sport = "Soccer",
            LeagueId = league.Id
        };
        db.Teams.AddRange(home, away);
        db.SaveChanges();

        var evt = new Event
        {
            Title = "Borussia Mönchengladbach vs Borussia Dortmund",
            Sport = "Soccer",
            LeagueId = league.Id,
            HomeTeamId = home.Id,
            AwayTeamId = away.Id,
            HomeTeamName = home.Name,
            AwayTeamName = away.Name,
            EventDate = EventDate
        };
        db.Events.Add(evt);
        db.SaveChanges();

        IptvChannel AddChannel(string name, string? tvgId)
        {
            var channel = new IptvChannel
            {
                Name = name,
                StreamUrl = $"http://iptv.test/stream/{name}",
                SourceId = source.Id,
                IsEnabled = true,
                TvgId = tvgId
            };
            db.IptvChannels.Add(channel);
            return channel;
        }

        // A and A2 share a tvg-id; C carries no tvg-id at all. All five are
        // mapped to the league, so every one of them is a league-mapping
        // candidate on its own.
        var a = AddChannel("Sky Sport Bundesliga 1", "Sky.Sport.Bundesliga.1.de");
        var a2 = AddChannel("Sky Sport Bundesliga 1 (SD)", "Sky.Sport.Bundesliga.1.de");
        var b = AddChannel("Sky Sport Bundesliga 2", "Sky.Sport.Bundesliga.2.de");
        var c = AddChannel("Sky Sport Bundesliga 3 (no guide)", null);
        var d = AddChannel("Sky Sport Bundesliga 3", "Sky.Sport.Bundesliga.3.de");
        db.SaveChanges();
        foreach (var channel in new[] { a, a2, b, c, d })
        {
            db.ChannelLeagueMappings.Add(new ChannelLeagueMapping
            {
                ChannelId = channel.Id,
                LeagueId = league.Id,
                Confidence = 80
            });
        }
        db.SaveChanges();

        return new Fixture
        {
            Db = db,
            EpgSourceId = epgSource.Id,
            League = league,
            HomeTeam = home,
            AwayTeam = away,
            Event = evt,
            A = a,
            A2 = a2,
            B = b,
            C = c,
            D = d
        };
    }

    private static void AddEpg(
        Fixture fx,
        string channelTvgId,
        string title,
        DateTime start,
        DateTime end,
        string? description = null)
    {
        fx.Db.EpgPrograms.Add(new EpgProgram
        {
            EpgSourceId = fx.EpgSourceId,
            ChannelId = channelTvgId,
            Title = title,
            Description = description,
            StartTime = start,
            EndTime = end
        });
        fx.Db.SaveChanges();
    }

    [Fact]
    public async Task AUserAliasCodeInTheCountdownListingIsAGuideMatch()
    {
        using var fx = BuildFixture();

        AddEpg(fx, "Sky.Sport.Bundesliga.1.de", "Live: BL: NEO.bet Countdown - BMG - BVB, 10. Spieltag",
            EventDate.AddMinutes(-30), EventDate.AddMinutes(-15));
        AddEpg(fx, "Sky.Sport.Bundesliga.1.de", "Live: BL",
            EventDate.AddMinutes(-15), EventDate.AddHours(2),
            "Aus dem Borussia-Park in Mönchengladbach, Deutschland.");
        AddEpg(fx, "Sky.Sport.Bundesliga.2.de", "Live: BL: NEO.bet Countdown - SGE - TSG",
            EventDate.AddMinutes(-30), EventDate.AddMinutes(-15));
        AddEpg(fx, "Sky.Sport.Bundesliga.2.de", "Live: BL",
            EventDate.AddMinutes(-15), EventDate.AddHours(2));
        AddEpg(fx, "Sky.Sport.Bundesliga.3.de", "Live: BL",
            EventDate.AddMinutes(-15), EventDate.AddHours(2));

        var ranked = (await Svc(fx.Db).ResolveAsync(fx.Event.Id)).ToList();

        ranked.Should().NotBeEmpty();

        var topTwo = ranked.Take(2).Select(c => c.ChannelId).ToList();
        topTwo.Should().BeEquivalentTo(new[] { fx.A.Id, fx.A2.Id },
            "a tvg-id duplicate entry must rank next to its original, ahead of mapping-only channels");

        ranked.Where(c => c.ChannelId == fx.A.Id || c.ChannelId == fx.A2.Id)
            .Should().OnlyContain(c => c.Source == "epg_program",
                "the club code in the countdown must be evidence of the channel, not a league-mapping guess");

        ranked.Where(c => c.ChannelId != fx.A.Id && c.ChannelId != fx.A2.Id)
            .Should().OnlyContain(c => c.Source == "league-mapping",
                "the other channels have no guide evidence for this event");
    }

    private static IptvChannel AddUnmappedChannel(Fixture fx, string name, string? tvgId)
    {
        var channel = new IptvChannel
        {
            Name = name,
            StreamUrl = $"http://iptv.test/stream/{name}",
            SourceId = fx.Db.IptvSources.First().Id,
            IsEnabled = true,
            TvgId = tvgId
        };
        fx.Db.IptvChannels.Add(channel);
        fx.Db.SaveChanges();
        return channel;
    }

    [Fact]
    public async Task ANationalShortNameDoesNotMatchTaggedListings()
    {
        using var fx = BuildFixture(homeShortName: "ENG", awayShortName: "GER",
            homeUserAliases: null, awayUserAliases: null);
        var unmapped = AddUnmappedChannel(fx, "Regional News", "Regional.News.de");
        AddEpg(fx, "Regional.News.de", "[ENG] England vs Wales",
            EventDate.AddMinutes(-15), EventDate.AddHours(2));

        var ranked = await Svc(fx.Db).ResolveAsync(fx.Event.Id);

        ranked.Should().NotContain(c => c.ChannelId == unmapped.Id,
            "ENG is a nationality token, not a team code, so a listing that only tags the region is not evidence");
    }

    [Fact]
    public async Task ALoneCodeOnAnUnmappedChannelIsNotAMatch()
    {
        using var fx = BuildFixture();
        var unmapped = AddUnmappedChannel(fx, "Regional Sports", "Regional.Sports.de");
        AddEpg(fx, "Regional.Sports.de", "Countdown - BVB",
            EventDate.AddMinutes(-15), EventDate.AddHours(2));

        var ranked = await Svc(fx.Db).ResolveAsync(fx.Event.Id);

        ranked.Should().NotContain(c => c.ChannelId == unmapped.Id,
            "a bare code carries no other team and no league term");
    }

    [Fact]
    public async Task ALoneCodeWithALeagueTermOnAnUnmappedChannelIsAMatch()
    {
        using var fx = BuildFixture();
        var unmapped = AddUnmappedChannel(fx, "Regional Sports", "Regional.Sports.de");
        AddEpg(fx, "Regional.Sports.de", "Bundesliga - BVB",
            EventDate.AddMinutes(-15), EventDate.AddHours(2));

        var ranked = (await Svc(fx.Db).ResolveAsync(fx.Event.Id)).ToList();

        ranked.Should().Contain(c => c.ChannelId == unmapped.Id && c.Source == "epg_program",
            "the league term next to the code is the second signal the code needs");
    }

    [Fact]
    public async Task ACodeWithTheOtherTeamCodeOnAnUnmappedChannelIsAMatch()
    {
        using var fx = BuildFixture();
        var unmapped = AddUnmappedChannel(fx, "Regional Sports", "Regional.Sports.de");
        AddEpg(fx, "Regional.Sports.de", "Countdown - MGL - BVB",
            EventDate.AddMinutes(-15), EventDate.AddHours(2));

        var ranked = (await Svc(fx.Db).ResolveAsync(fx.Event.Id)).ToList();

        ranked.Should().Contain(c => c.ChannelId == unmapped.Id && c.Source == "epg_program",
            "the other team's code next to this one is the second signal");
    }

    [Fact]
    public async Task TheSyncedShortNameAloneDoesNotMatchADifferentCode()
    {
        using var fx = BuildFixture(awayUserAliases: null);

        AddEpg(fx, "Sky.Sport.Bundesliga.1.de", "Live: BL: NEO.bet Countdown - BMG - BVB, 10. Spieltag",
            EventDate.AddMinutes(-30), EventDate.AddMinutes(-15));
        AddEpg(fx, "Sky.Sport.Bundesliga.1.de", "Live: BL",
            EventDate.AddMinutes(-15), EventDate.AddHours(2),
            "Aus dem Borussia-Park in Mönchengladbach, Deutschland.");

        var ranked = await Svc(fx.Db).ResolveAsync(fx.Event.Id);

        ranked.Should().NotBeEmpty();
        ranked.Should().OnlyContain(c => c.Source != "epg_program",
            "Sportarr carries DOR, the guide says BVB, and no user alias was set");
    }

    [Fact]
    public async Task AShortNameCodeMatchesOnlyInCapitals()
    {
        using var fx = BuildFixture(homeShortName: "MIN", awayUserAliases: null);

        AddEpg(fx, "Sky.Sport.Bundesliga.1.de", "Live: BL",
            EventDate.AddMinutes(-30), EventDate.AddMinutes(-15),
            "90 Min. Live");
        AddEpg(fx, "Sky.Sport.Bundesliga.2.de", "Countdown - MIN - BVB",
            EventDate.AddMinutes(-30), EventDate.AddMinutes(-15));

        var ranked = (await Svc(fx.Db).ResolveAsync(fx.Event.Id)).ToList();

        ranked.Single(c => c.ChannelId == fx.B.Id).Source.Should().Be("epg_program",
            "the all-capital club code in the listing must match");
        ranked.Single(c => c.ChannelId == fx.A.Id).Source.Should().Be("league-mapping",
            "a lower-case word such as Min. must not count as the code");
    }

    [Fact]
    public async Task ANonCodeAliasMatchesAsAWholeWord()
    {
        using var fx = BuildFixture(homeUserAliases: "Gladbach");

        AddEpg(fx, "Sky.Sport.Bundesliga.1.de", "Countdown - Gladbach gegen Dortmund",
            EventDate.AddMinutes(-30), EventDate.AddMinutes(-15));
        AddEpg(fx, "Sky.Sport.Bundesliga.2.de", "Mönchengladbach",
            EventDate.AddMinutes(-15), EventDate.AddHours(2));

        var ranked = (await Svc(fx.Db).ResolveAsync(fx.Event.Id)).ToList();

        ranked.Single(c => c.ChannelId == fx.A.Id).Source.Should().Be("epg_program",
            "a non-code alias must match as a whole word, like full team names");
        ranked.Single(c => c.ChannelId == fx.B.Id).Source.Should().Be("league-mapping",
            "a listing carrying only a partial word must not match the full team name");
    }

    [Fact]
    public async Task ALiveBlockWithoutTeamTextIsNotAMatch()
    {
        using var fx = BuildFixture();

        AddEpg(fx, "Sky.Sport.Bundesliga.3.de", "Live: BL",
            EventDate.AddMinutes(-15), EventDate.AddHours(2));

        var ranked = await Svc(fx.Db).ResolveAsync(fx.Event.Id);

        ranked.Should().NotBeEmpty();
        ranked.Should().NotContain(c => c.Source == "epg_program",
            "a bare \"Live: BL\" block carries no team evidence");
        ranked.Should().OnlyContain(c => c.Source == "league-mapping");
    }
}

using System.Globalization;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Xunit;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue #500. Some providers write per-event channel names in layouts the
/// matcher did not read: a stamp with spaces in the date, and a long-form
/// date after a pipe. The zones differ per channel family, as in issue #383.
/// </summary>
public class EventChannelResolverNameLayoutTests : IDisposable
{
    private readonly List<string> _dataPaths = new();

    public void Dispose()
    {
        foreach (var path in _dataPaths)
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    private static SportarrDbContext Db() => new(
        new DbContextOptionsBuilder<SportarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    // The tests set the configured zone to US Eastern, the zone the DAZN
    // and Paramount slots write in.
    private EventChannelResolverService Svc(SportarrDbContext db)
    {
        var dataPath = Path.Combine(Path.GetTempPath(), "sportarr-evch-" + Guid.NewGuid().ToString("N"));
        _dataPaths.Add(dataPath);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Sportarr:DataPath"] = dataPath })
            .Build();
        var configService = new ConfigService(configuration, NullLogger<ConfigService>.Instance);
        configService.GetConfigAsync().GetAwaiter().GetResult().TimeZone = "America/New_York";
        return new EventChannelResolverService(
            db, Mock.Of<ILogger<EventChannelResolverService>>(), configService);
    }

    private sealed class Rig
    {
        public required IptvSource Source { get; init; }
        public required Event Event { get; init; }
    }

    private static Rig Seed(SportarrDbContext db, string home, string away, DateTime kickoffUtc,
        string league = "American Major League Soccer", string? alternate = null)
    {
        var source = db.IptvSources.FirstOrDefault()
            ?? new IptvSource { Name = "Provider", Url = "http://iptv.test/xtream", IsActive = true };
        if (source.Id == 0) db.IptvSources.Add(source);
        var lg = db.Leagues.FirstOrDefault(l => l.Name == league)
            ?? new League
            {
                Name = league,
                Sport = "Soccer",
                AlternateName = alternate ?? (league == "American Major League Soccer" ? "MLS, Major League Soccer" : null),
            };
        if (lg.Id == 0) db.Leagues.Add(lg);
        db.SaveChanges();

        var homeTeam = new Team { Name = home, Sport = "Soccer", LeagueId = lg.Id };
        var awayTeam = new Team { Name = away, Sport = "Soccer", LeagueId = lg.Id };
        db.Teams.AddRange(homeTeam, awayTeam);
        db.SaveChanges();

        var evt = new Event
        {
            Title = $"{home} vs {away}",
            Sport = "Soccer",
            LeagueId = lg.Id,
            HomeTeamId = homeTeam.Id,
            AwayTeamId = awayTeam.Id,
            HomeTeamName = home,
            AwayTeamName = away,
            EventDate = kickoffUtc,
        };
        db.Events.Add(evt);
        db.SaveChanges();
        return new Rig { Source = source, Event = evt };
    }

    private static IptvChannel Channel(SportarrDbContext db, Rig rig, string name, string? group = null)
    {
        var channel = new IptvChannel
        {
            Name = name,
            StreamUrl = "http://iptv.test/live/" + Guid.NewGuid().ToString("N"),
            SourceId = rig.Source.Id,
            Group = group,
            IsEnabled = true,
        };
        db.IptvChannels.Add(channel);
        db.SaveChanges();
        return channel;
    }

    [Theory]
    [InlineData("US (Paramount 084) | Dortmund vs. Inter (2026 12 09 15:00:30)",
        "US (Paramount 084)", "Dortmund", "Inter", "2026-12-09T15:00:30")]
    [InlineData("Bundesliga 06ⓧ: RB Leipzig vs. Borussia Dortmund | Saturday 19 December 2026 17:30",
        "Bundesliga 06ⓧ", "RB Leipzig", "Borussia Dortmund", "2026-12-19T17:30:00")]
    [InlineData("AU (STAN 51) | Everton v Liverpool  Premier League Matchweek 12 2026/2027 (2026 11 29 22:00:50)",
        "AU (STAN 51)", "Everton", "Liverpool", "2026-11-29T22:00:50")]
    public void The_parser_reads_the_new_layouts(
        string name, string prefix, string a, string b, string stamp)
    {
        var parsed = EventChannelNameMatcher.TryParse(name);

        parsed.Should().NotBeNull();
        parsed!.Prefix.Should().Be(prefix);
        parsed.SideA.Should().Be(a);
        parsed.SideB.Should().Be(b);
        parsed.Stamp.Should().Be(DateTime.Parse(stamp, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("UEFA | 4   Club Brugge vs Liverpool 12:60")]
    [InlineData("UEFA | 4   Club Brugge vs Liverpool 8:75")]
    public void A_clock_with_an_impossible_minute_is_not_read(string name)
    {
        EventChannelNameMatcher.TryParse(name).Should().BeNull();
    }

    [Fact]
    public async Task A_space_separated_stamp_reads_like_a_dashed_one()
    {
        using var db = Db();
        // 12:30 US Eastern on 19 December 2026, 17:30 UTC.
        var rig = Seed(db, "RB Leipzig", "Borussia Dortmund",
            new DateTime(2026, 12, 19, 17, 30, 0, DateTimeKind.Utc),
            league: "German Bundesliga", alternate: "Bundesliga");
        var channel = Channel(db, rig, "(CA) (Dazn 036) | Bundesliga | Leipzig vs. Dortmund (2026 12 19 12:30:00)");

        var ranked = await Svc(db).ResolveAsync(rig.Event.Id);

        ranked.Should().ContainSingle();
        ranked[0].ChannelId.Should().Be(channel.Id);
        ranked[0].Source.Should().Be(EventChannelResolverService.EventChannelSource);
        ranked[0].Confidence.Should().Be(95);
    }

    [Fact]
    public async Task Two_families_in_one_source_each_read_in_their_own_zone()
    {
        using var db = Db();
        var rig = Seed(db, "RB Leipzig", "Borussia Dortmund",
            new DateTime(2026, 12, 19, 17, 30, 0, DateTimeKind.Utc),
            league: "German Bundesliga", alternate: "Bundesliga");
        // The DAZN family writes US Eastern, the Bundesliga and EPL family
        // writes UK time. Each family sits in its own group.
        var dazn = Channel(db, rig, "(CA) (Dazn 036) | Bundesliga | Leipzig vs. Dortmund (2026 12 19 12:30:00)", "DAZN");
        Channel(db, rig, "(CA) (Dazn 037) | Bundesliga | Hoffenheim vs. Freiburg (2026 12 19 09:30:00)", "DAZN");
        var bundesliga = Channel(db, rig,
            "Bundesliga 06ⓧ: RB Leipzig vs. Borussia Dortmund | Saturday 19 December 2026 17:30", "Bundesliga");
        Channel(db, rig, "Bundesliga 07ⓧ: Hoffenheim vs. Freiburg | Saturday 19 December 2026 14:30", "Bundesliga");

        var ranked = await Svc(db).ResolveAsync(rig.Event.Id);

        ranked.Select(c => c.ChannelId).Should().BeEquivalentTo(new[] { dazn.Id, bundesliga.Id });
        ranked.Should().OnlyContain(c => c.Confidence == 95
            && c.Source == EventChannelResolverService.EventChannelSource);
    }

    [Fact]
    public async Task An_epl_long_form_slot_reads_in_uk_time()
    {
        using var db = Db();
        var rig = Seed(db, "Liverpool", "Manchester United",
            new DateTime(2026, 11, 22, 16, 30, 0, DateTimeKind.Utc), league: "English Premier League");
        var channel = Channel(db, rig, "EPL 09ⓧ: Liverpool FC vs. Manchester United | Sunday 22 November 2026 16:30");

        var ranked = await Svc(db).ResolveAsync(rig.Event.Id);

        ranked.Should().ContainSingle();
        ranked[0].ChannelId.Should().Be(channel.Id);
        ranked[0].Source.Should().Be(EventChannelResolverService.EventChannelSource);
        ranked[0].Confidence.Should().Be(95);
    }

    [Fact]
    public async Task A_stan_slot_reads_in_utc_plus_ten()
    {
        using var db = Db();
        // 22:00:50 in Brisbane, 12:00:50 UTC.
        var rig = Seed(db, "Everton", "Liverpool",
            new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc), league: "English Premier League");
        var channel = Channel(db, rig,
            "AU (STAN 51) | Everton v Liverpool  Premier League Matchweek 12 2026/2027 (2026 11 29 22:00:50)");

        var ranked = await Svc(db).ResolveAsync(rig.Event.Id);

        ranked.Should().ContainSingle();
        ranked[0].ChannelId.Should().Be(channel.Id);
        ranked[0].Source.Should().Be(EventChannelResolverService.EventChannelSource);
        ranked[0].Confidence.Should().Be(95);
    }

    [Fact]
    public async Task A_long_form_stamp_on_another_day_is_left_out()
    {
        using var db = Db();
        var rig = Seed(db, "RB Leipzig", "Borussia Dortmund",
            new DateTime(2026, 12, 19, 17, 30, 0, DateTimeKind.Utc),
            league: "German Bundesliga", alternate: "Bundesliga");
        var channel = Channel(db, rig,
            "Bundesliga 06ⓧ: RB Leipzig vs. Borussia Dortmund | Saturday 12 December 2026 17:30", "Bundesliga");

        var resolution = await Svc(db).ResolveDetailedAsync(rig.Event.Id);

        resolution.ForeignEventChannelIds.Should().Contain(channel.Id);
        resolution.Candidates.Should().BeEmpty();
    }

    [Fact]
    public async Task A_clock_with_an_impossible_minute_does_not_break_resolution()
    {
        using var db = Db();
        var rig = Seed(db, "Club Brugge", "Liverpool",
            new DateTime(2026, 11, 25, 20, 0, 0, DateTimeKind.Utc), league: "UEFA Champions League");
        Channel(db, rig, "UEFA | 4   Club Brugge vs Liverpool 12:60");

        var resolution = await Svc(db).ResolveDetailedAsync(rig.Event.Id);

        resolution.Candidates.Should().BeEmpty();
    }
}
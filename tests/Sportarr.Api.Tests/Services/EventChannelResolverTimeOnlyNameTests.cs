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
/// Issue #500. A per-event name can end with a clock and no date, as in
/// "UEFA | 4   Club Brugge vs Liverpool 8:00pm". The clock names the
/// provider's today, so the name reads on the current day and scores below
/// a full stamp. The resolver reads the clock against the wall clock, so
/// the tests seed the real current day.
/// </summary>
public class EventChannelResolverTimeOnlyNameTests : IDisposable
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

    // A time-only name reads on the provider's today, so the seeds sit on
    // the real current day. 20:00 UTC is the 8:00pm clock in London and
    // UTC, and one hour off in summer, so the zone vote holds all day.
    private static DateTime TodayUtc(int hour, int minute = 0) =>
        DateTime.SpecifyKind(DateTime.UtcNow.Date.AddHours(hour).AddMinutes(minute), DateTimeKind.Utc);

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
        "US (Paramount 084)", "Dortmund", "Inter")]
    [InlineData("UEFA | 4   Club Brugge vs Liverpool 8:00pm",
        "UEFA", "Club Brugge", "Liverpool")]
    public void A_clock_name_reads_like_a_dated_one(string name, string prefix, string a, string b)
    {
        var parsed = EventChannelNameMatcher.TryParse(name);

        parsed.Should().NotBeNull();
        parsed!.Prefix.Should().Be(prefix);
        parsed.SideA.Should().Be(a);
        parsed.SideB.Should().Be(b);
    }

    [Fact]
    public async Task A_time_only_slot_matches_the_same_day_below_a_full_stamp()
    {
        using var db = Db();
        var rig = Seed(db, "Club Brugge", "Liverpool",
            TodayUtc(20), league: "UEFA Champions League");
        var uefa = Channel(db, rig, "UEFA | 4   Club Brugge vs Liverpool 8:00pm", "UEFA");
        Channel(db, rig, "UEFA | 5   Galatasaray vs Arsenal 8:00pm", "UEFA");
        // The same kick-off as a full stamp in US Eastern. The dated name
        // outranks the clock.
        var eastern = TimeZoneInfo.ConvertTime(rig.Event.EventDate,
            TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));
        var paramount = Channel(db, rig,
            $"US (Paramount 101) | Club Brugge vs. Liverpool ({eastern:yyyy-MM-dd HH:mm:ss})", "Paramount");

        var ranked = await Svc(db).ResolveAsync(rig.Event.Id);

        ranked.Select(c => c.ChannelId).Should().Equal(paramount.Id, uefa.Id);
        ranked.Select(c => c.Confidence).Should().Equal(95, 93);
    }

    [Fact]
    public async Task A_time_only_name_is_never_foreign_by_time()
    {
        using var db = Db();
        // The clock cannot say which day the name means, so a miss on the
        // hour does not make the name foreign. 14:00 UTC is far from the
        // 8:00pm clock in every candidate zone, on any day.
        var rig = Seed(db, "Club Brugge", "Liverpool",
            TodayUtc(14), league: "UEFA Champions League");
        var channel = Channel(db, rig, "UEFA | 4   Club Brugge vs Liverpool 8:00pm", "UEFA");

        var resolution = await Svc(db).ResolveDetailedAsync(rig.Event.Id);

        resolution.Candidates.Should().NotContain(c => c.ChannelId == channel.Id);
        resolution.ForeignEventChannelIds.Should().NotContain(channel.Id);
    }

    [Fact]
    public async Task A_time_only_name_does_not_follow_the_teams_to_the_next_meeting()
    {
        using var db = Db();
        // The clock names the provider's today. The first meeting sits on
        // the real current day and the return leg a week later, at the same
        // clock.
        var first = Seed(db, "Club Brugge", "Liverpool",
            TodayUtc(20), league: "UEFA Champions League");
        var uefa = Channel(db, first, "UEFA | 4   Club Brugge vs Liverpool 8:00pm", "UEFA");
        var second = Seed(db, "Club Brugge", "Liverpool",
            first.Event.EventDate.AddDays(7), league: "UEFA Champions League");

        // The first meeting tonight still reads.
        var tonight = await Svc(db).ResolveAsync(first.Event.Id);
        tonight.Should().Contain(c => c.ChannelId == uefa.Id && c.Confidence == 93);

        // The return leg is a week away, so the clock is not evidence for
        // it. It stays a plain name, neither a candidate nor foreign.
        var later = await Svc(db).ResolveDetailedAsync(second.Event.Id);
        later.Candidates.Should().NotContain(c => c.ChannelId == uefa.Id);
        later.ForeignEventChannelIds.Should().NotContain(uefa.Id);
    }

    [Fact]
    public async Task Time_only_names_do_not_outvote_dated_names()
    {
        using var db = Db();
        var rig = Seed(db, "RB Leipzig", "Borussia Dortmund",
            TodayUtc(17, 30),
            league: "German Bundesliga", alternate: "Bundesliga");
        // One DAZN slot in US Eastern, then five clock slots in the same
        // group. Each clock names an event on the provider's today at the
        // clock hour, so all five land in London and UTC at once. The crowd
        // must not move the zone the dated slot reads in.
        var dazn = Channel(db, rig,
            $"(CA) (Dazn 036) | Bundesliga | Leipzig vs. Dortmund ({rig.Event.EventDate:yyyy-MM-dd} 12:30:00)", "DAZN");
        var slots = new[]
        {
            ("Galatasaray", "Arsenal"),
            ("Ajax", "Benfica"),
            ("Porto", "Marseille"),
            ("Inter", "Barcelona"),
            ("Napoli", "Eintracht"),
        };
        for (var i = 0; i < slots.Length; i++)
        {
            Seed(db, slots[i].Item1, slots[i].Item2,
                TodayUtc(20), league: "UEFA Champions League");
            Channel(db, rig, $"UEFA | {i + 1}   {slots[i].Item1} vs {slots[i].Item2} 8:00pm", "DAZN");
        }

        var ranked = await Svc(db).ResolveAsync(rig.Event.Id);

        ranked.Should().ContainSingle();
        ranked[0].ChannelId.Should().Be(dazn.Id);
        ranked[0].Confidence.Should().Be(95);
    }
}
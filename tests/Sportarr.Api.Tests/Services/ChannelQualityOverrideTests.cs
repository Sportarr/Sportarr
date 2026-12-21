using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Xunit;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// A channel's quality comes from its name, and provider names often claim
/// more than the stream delivers (#505). A manual override survives playlist
/// syncs, a finished recording's measurement replaces the name in the
/// ranking, and 50 fps beats 25 fps at the same resolution.
/// </summary>
public class ChannelQualityOverrideTests
{
    private sealed class Rig : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        public SportarrDbContext Db { get; }
        public IptvSource Source { get; private set; } = null!;

        private Rig(SqliteConnection connection, SportarrDbContext db)
        {
            _connection = connection;
            Db = db;
        }

        public static async Task<Rig> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
                .UseSqlite(connection)
                .Options);
            await db.Database.EnsureCreatedAsync();
            // The live database has this index. It rejects a second
            // preferred row for a league.
            await db.Database.ExecuteSqlRawAsync(
                "CREATE UNIQUE INDEX IF NOT EXISTS \"UX_ChannelLeagueMappings_PreferredPerLeague\" " +
                "ON \"ChannelLeagueMappings\" (\"LeagueId\") WHERE \"IsPreferred\" = 1");

            var rig = new Rig(connection, db);
            rig.Source = new IptvSource { Name = "Playlist", Url = "http://iptv.test/m3u", IsActive = true };
            db.IptvSources.Add(rig.Source);
            await db.SaveChangesAsync();
            return rig;
        }

        public ChannelAutoMappingService Service() =>
            new(Mock.Of<ILogger<ChannelAutoMappingService>>(), Db);

        public IptvSourceService SourceService()
        {
            var http = Mock.Of<IHttpClientFactory>();
            return new IptvSourceService(
                Mock.Of<ILogger<IptvSourceService>>(),
                Db,
                new M3uParserService(Mock.Of<ILogger<M3uParserService>>(), http),
                new XtreamCodesClient(Mock.Of<ILogger<XtreamCodesClient>>(), http),
                http,
                Mock.Of<IServiceScopeFactory>());
        }

        public League League(string name, string sport = "Soccer")
        {
            var league = new League { Name = name, Sport = sport };
            Db.Leagues.Add(league);
            Db.SaveChanges();
            return league;
        }

        public IptvChannel Channel(string name, string? tvgId)
        {
            var channel = new IptvChannel
            {
                Name = name,
                StreamUrl = $"http://iptv.test/{Uri.EscapeDataString(name)}",
                SourceId = Source.Id,
                IsEnabled = true,
                TvgId = tvgId,
            };
            Db.IptvChannels.Add(channel);
            Db.SaveChanges();
            return channel;
        }

        public ChannelLeagueMapping Map(IptvChannel channel, League league, int confidence)
        {
            var mapping = new ChannelLeagueMapping
            {
                ChannelId = channel.Id,
                LeagueId = league.Id,
                Confidence = confidence,
                Priority = 200,
            };
            Db.ChannelLeagueMappings.Add(mapping);
            Db.SaveChanges();
            return mapping;
        }

        public async Task<string?> PreferredNameAsync(int leagueId)
        {
            Db.ChangeTracker.Clear();
            return await Db.ChannelLeagueMappings
                .Where(m => m.LeagueId == leagueId && m.IsPreferred)
                .Select(m => m.Channel!.Name)
                .SingleOrDefaultAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    // The quality setter, the manual flag and the measured fields are new in
    // this fix. The tests reach them through reflection so this file also
    // builds against the code before the fix. There the assertions fail on
    // the missing behaviour, not on the build.

    private static async Task<IptvChannel?> SetQualityAsync(Rig rig, IptvChannel channel, int? score, string? label)
    {
        var setter = typeof(IptvSourceService).GetMethod("SetChannelQualityAsync");
        if (setter != null)
            return await (Task<IptvChannel?>)setter.Invoke(rig.SourceService(), new object?[] { channel.Id, score, label })!;

        // Without the setter a hand-set value can only go straight onto the
        // channel. No flag protects it, so a sync overwrites it, and nothing
        // can clear it back to the name.
        if (score.HasValue)
        {
            channel.QualityScore = score.Value;
            channel.DetectedQuality = label ?? channel.DetectedQuality;
        }
        return channel;
    }

    private static void SetMeasured(IptvChannel channel, int height, double frameRate)
    {
        typeof(IptvChannel).GetProperty("MeasuredHeight")?.SetValue(channel, height);
        typeof(IptvChannel).GetProperty("MeasuredFrameRate")?.SetValue(channel, frameRate);
    }

    private static bool? ManualFlag(IptvChannel channel) =>
        (bool?)typeof(IptvChannel).GetProperty("QualityScoreIsManual")?.GetValue(channel);

    [Fact]
    public async Task ManualOverrideSurvivesAPlaylistSync()
    {
        await using var rig = await Rig.CreateAsync();
        var channel = rig.Channel("UK: TNT Sports 2", "tnt2.uk");

        await SetQualityAsync(rig, channel, 350, "FHD");

        // The same channel parsed again. The name carries no quality
        // marker, so the parse gives HD / 200.
        var incoming = new List<IptvChannel>
        {
            new()
            {
                Name = "UK: TNT Sports 2",
                StreamUrl = channel.StreamUrl,
                SourceId = channel.SourceId,
                DetectedQuality = "HD",
                QualityScore = 200,
            },
        };
        await rig.SourceService().UpsertChannelsAsync(rig.Source, incoming);
        await rig.Db.SaveChangesAsync();

        rig.Db.ChangeTracker.Clear();
        var stored = await rig.Db.IptvChannels.AsNoTracking().SingleAsync(c => c.Id == channel.Id);
        stored.QualityScore.Should().Be(350);
        stored.DetectedQuality.Should().Be("FHD");
        ManualFlag(stored).Should().BeTrue();
    }

    [Fact]
    public async Task ClearingTheOverrideRestoresTheNameScore()
    {
        await using var rig = await Rig.CreateAsync();
        var channel = rig.Channel("UK: TNT Sports 2", "tnt2.uk");

        await SetQualityAsync(rig, channel, 350, "FHD");
        var cleared = await SetQualityAsync(rig, channel, null, null);

        cleared!.QualityScore.Should().Be(200);
        cleared!.DetectedQuality.Should().Be("HD");
        ManualFlag(cleared).Should().BeFalse();
    }

    [Fact]
    public async Task FiftyFramesBeatsTwentyFiveFramesAtTheSameResolution()
    {
        await using var rig = await Rig.CreateAsync();
        var league = rig.League("Premier League");

        // The reporter's measurements. The FHD-named channel delivers
        // 25 fps, the plain-named one 50 fps, both at 1080.
        var fhd = rig.Channel("UK: TNT SPORT 2 FHD", "tntsport2.uk");
        var fifty = rig.Channel("UK: TNT Sports 2", "tntsports2.uk");
        SetMeasured(fhd, 1080, 25);
        SetMeasured(fifty, 1080, 50);
        await rig.Db.SaveChangesAsync();

        rig.Map(fhd, league, 80);
        rig.Map(fifty, league, 80);

        var picked = await rig.Service().UpdatePreferredChannelForLeagueAsync(league.Id);

        picked.Should().BeTrue();
        (await rig.PreferredNameAsync(league.Id)).Should().Be("UK: TNT Sports 2");
        rig.Db.ChangeTracker.Clear();
        var row = await rig.Db.ChannelLeagueMappings.AsNoTracking()
            .SingleAsync(m => m.ChannelId == fifty.Id && m.LeagueId == league.Id);
        row.IsPreferred.Should().BeTrue();
        row.Priority.Should().Be(350);
    }

    [Fact]
    public async Task ManualOverrideWinsOverMeasuredQuality()
    {
        await using var rig = await Rig.CreateAsync();
        var league = rig.League("Premier League");

        var overridden = rig.Channel("UK: TNT Sports 2", "tnt2.uk");
        await SetQualityAsync(rig, overridden, 250, null);
        SetMeasured(overridden, 1080, 50);
        await rig.Db.SaveChangesAsync();

        var plain = rig.Channel("UK: SKY SPORTS MAIN EVENT FHD", "skyme.uk");
        rig.Map(overridden, league, 80);
        rig.Map(plain, league, 80);

        await rig.Service().UpdatePreferredChannelForLeagueAsync(league.Id);

        (await rig.PreferredNameAsync(league.Id)).Should().Be("UK: SKY SPORTS MAIN EVENT FHD");
        // The pick writes the override's score, not the name's.
        rig.Db.ChangeTracker.Clear();
        var row = await rig.Db.ChannelLeagueMappings.AsNoTracking()
            .SingleAsync(m => m.ChannelId == overridden.Id && m.LeagueId == league.Id);
        row.Priority.Should().Be(250);
    }

    [Fact]
    public async Task ResolverOrdersMeasuredQualityAboveTheNameScore()
    {
        await using var rig = await Rig.CreateAsync();
        var league = rig.League("Premier League");

        var measured = rig.Channel("UK: TNT Sports 2", "tnt2.uk");
        SetMeasured(measured, 1080, 50);
        measured.DetectedQuality = "HD";
        measured.QualityScore = 200;
        var fhd = rig.Channel("UK: TNT SPORT 2 FHD", "tntsport2.uk");
        fhd.DetectedQuality = "FHD";
        fhd.QualityScore = 300;
        await rig.Db.SaveChangesAsync();

        rig.Map(measured, league, 80);
        rig.Map(fhd, league, 80);

        var evt = new Event
        {
            Title = "Premier League: Team A vs Team B",
            Sport = "Soccer",
            LeagueId = league.Id,
            EventDate = DateTime.UtcNow.AddDays(1),
            Monitored = true,
        };
        rig.Db.Events.Add(evt);
        await rig.Db.SaveChangesAsync();

        var resolver = new EventChannelResolverService(rig.Db, NullLogger<EventChannelResolverService>.Instance);
        var candidates = await resolver.ResolveAsync(evt.Id);

        candidates.Should().HaveCount(2);
        candidates.Select(c => c.Confidence).Should().OnlyContain(c => c == 86);
        candidates[0].ChannelName.Should().Be("UK: TNT Sports 2");
    }
}

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue #451. A recording booked before the guide reaches its date keeps the
/// default 3-hour window once the guide lists the event on its channel. The
/// scheduler pass and the league sync must both follow the guide, the same as
/// a booking made after the guide had it.
/// </summary>
public class GuideBackedRecordingTimesTests : IAsyncLifetime
{
    private const string EventTitle = "Guide Backed Race";
    private const string TvgId = "guide-451-tvg";
    private const string LeagueExternalId = "lg-guide451";
    private const int ChannelId = 901;
    private const int SourceId = 902;

    private SqliteConnection _connection = null!;
    private SportarrDbContext _db = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private async Task<(Event Event, DvrRecording Recording)> FixtureAsync(
        DateTime eventDate, DateTime recordingEnd, DateTime? programmeStart = null, DateTime? programmeEnd = null)
    {
        _db.IptvSources.Add(new IptvSource { Id = SourceId, Name = "Guide Fixture", Url = "http://test/guide", IsActive = true });
        _db.IptvChannels.Add(new IptvChannel
        {
            Id = ChannelId, SourceId = SourceId, Name = "Guide Fixture", StreamUrl = "http://test/guide/1",
            TvgId = TvgId, IsEnabled = true,
        });
        _db.EpgSources.Add(new EpgSource { Id = 1, Name = "Guide", Url = "http://test/epg.xml" });
        var evt = new Event
        {
            Title = EventTitle, Sport = "Motorsport", EventDate = eventDate, Monitored = true, Status = "Scheduled",
        };
        _db.Events.Add(evt);
        await _db.SaveChangesAsync();
        var recording = new DvrRecording
        {
            EventId = evt.Id, ChannelId = ChannelId, Title = EventTitle,
            ScheduledStart = eventDate, ScheduledEnd = recordingEnd,
            OriginalScheduledEnd = recordingEnd,
            PrePadding = 5, PostPadding = 30,
        };
        _db.DvrRecordings.Add(recording);
        if (programmeStart.HasValue && programmeEnd.HasValue)
        {
            _db.EpgPrograms.Add(new EpgProgram
            {
                EpgSourceId = 1, ChannelId = TvgId, Title = EventTitle,
                StartTime = programmeStart.Value, EndTime = programmeEnd.Value,
                IsSportsProgram = true,
            });
        }
        await _db.SaveChangesAsync();
        return (evt, recording);
    }

    private DvrAutoSchedulerService Scheduler()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_db);
        services.AddSingleton(new EpgSchedulingService(NullLogger<EpgSchedulingService>.Instance, _db));
        return new DvrAutoSchedulerService(services.BuildServiceProvider(), NullLogger<DvrAutoSchedulerService>.Instance);
    }

    [Fact]
    public async Task A_default_window_recording_follows_the_guide_once_it_lists_the_event()
    {
        var day = DateTime.UtcNow.Date.AddDays(3);
        var (_, recording) = await FixtureAsync(
            day.AddMinutes(30), day.AddHours(3).AddMinutes(30),
            day, day.AddHours(1).AddMinutes(55));

        var updated = await Scheduler().FollowGuideTimesAsync();

        updated.Should().Be(1);
        var stored = await _db.DvrRecordings.AsNoTracking().SingleAsync(r => r.Id == recording.Id);
        stored.ScheduledStart.Should().Be(day, "the recording follows the guide");
        stored.ScheduledEnd.Should().Be(day.AddHours(1).AddMinutes(55), "the recording follows the guide");
        stored.Status.Should().Be(DvrRecordingStatus.Scheduled);
    }

    [Fact]
    public async Task A_guide_start_an_hour_early_keeps_the_later_default_end()
    {
        var day = DateTime.UtcNow.Date.AddDays(3);
        var (_, recording) = await FixtureAsync(
            day.AddHours(4), day.AddHours(7),
            day.AddHours(3), day.AddHours(6));

        var updated = await Scheduler().FollowGuideTimesAsync();

        updated.Should().Be(1);
        var stored = await _db.DvrRecordings.AsNoTracking().SingleAsync(r => r.Id == recording.Id);
        stored.ScheduledStart.Should().Be(day.AddHours(3), "the guide start wins when it is earlier");
        stored.ScheduledEnd.Should().Be(day.AddHours(7), "the later default end stands");
    }

    [Fact]
    public async Task A_recording_with_no_guide_listing_keeps_its_times()
    {
        var day = DateTime.UtcNow.Date.AddDays(3);
        var (_, recording) = await FixtureAsync(
            day.AddMinutes(30), day.AddHours(3).AddMinutes(30));

        var updated = await Scheduler().FollowGuideTimesAsync();

        updated.Should().Be(0);
        var stored = await _db.DvrRecordings.AsNoTracking().SingleAsync(r => r.Id == recording.Id);
        stored.ScheduledStart.Should().Be(day.AddMinutes(30));
        stored.ScheduledEnd.Should().Be(day.AddHours(3).AddMinutes(30));
        stored.Status.Should().Be(DvrRecordingStatus.Scheduled);
    }

    [Fact]
    public async Task A_user_edited_recording_is_not_moved()
    {
        var day = DateTime.UtcNow.Date.AddDays(3);
        var (_, recording) = await FixtureAsync(
            day.AddMinutes(30), day.AddHours(5),
            day, day.AddHours(1).AddMinutes(55));

        var updated = await Scheduler().FollowGuideTimesAsync();

        updated.Should().Be(0, "a recording that is no longer the default window keeps its own times");
        var stored = await _db.DvrRecordings.AsNoTracking().SingleAsync(r => r.Id == recording.Id);
        stored.ScheduledStart.Should().Be(day.AddMinutes(30));
        stored.ScheduledEnd.Should().Be(day.AddHours(5));
    }

    [Fact]
    public async Task A_follow_guide_times_pass_leaves_hand_edited_times_alone()
    {
        var day = DateTime.UtcNow.Date.AddDays(3);
        var (_, recording) = await FixtureAsync(
            day.AddMinutes(30), day.AddHours(3).AddMinutes(30),
            day, day.AddHours(1).AddMinutes(55));
        recording.TimesPinned = true;
        await _db.SaveChangesAsync();

        var updated = await Scheduler().FollowGuideTimesAsync();

        updated.Should().Be(0, "the user set these times by hand");
        var stored = await _db.DvrRecordings.AsNoTracking().SingleAsync(r => r.Id == recording.Id);
        stored.ScheduledStart.Should().Be(day.AddMinutes(30));
        stored.ScheduledEnd.Should().Be(day.AddHours(3).AddMinutes(30));
    }

    // --- Sync side -------------------------------------------------------

    private sealed record WireEvent(string Id, string Title, DateTime Date, string? TsdbId = null);

    private static async Task<(PartIdentityIntegrationHarness Rig, int LeagueId, Event Event)> SyncFixtureAsync(
        DateTime wireDate, bool withProgramme, DateTime? programmeStart = null, DateTime? programmeEnd = null)
    {
        var rig = await PartIdentityIntegrationHarness.CreateAsync(title: EventTitle, sport: "Motorsport",
            leagueName: "Guide Fixture", relational: true, multipart: false);
        var league = await rig.Db.Leagues.SingleAsync(l => l.Id == rig.Event.LeagueId);
        league.ExternalId = LeagueExternalId;
        league.SportFormat = "EventSport";
        league.MonitoredParts = null;
        league.MonitorType = MonitorType.All;
        // A fresh stamp skips the league metadata lookup.
        league.LastUpdate = DateTime.UtcNow;
        rig.Db.Events.Remove(rig.Event);
        await rig.Db.SaveChangesAsync();

        var source = new IptvSource { Name = "Guide Fixture", Url = "https://iptv.invalid/list" };
        var channel = new IptvChannel
        {
            Source = source, Name = "Guide Fixture", StreamUrl = "https://iptv.invalid/stream", TvgId = TvgId,
        };
        rig.Db.EpgSources.Add(new EpgSource { Id = 1, Name = "Guide", Url = "https://iptv.invalid/guide" });
        var evt = new Event
        {
            ExternalId = "ev-guide-451", Title = EventTitle, Sport = "Motorsport", LeagueId = league.Id,
            EventDate = wireDate, Season = "2026", SeasonNumber = 2026, Status = "Completed", Monitored = true,
        };
        rig.Db.Events.Add(evt);
        await rig.Db.SaveChangesAsync();
        var recording = new DvrRecording
        {
            EventId = evt.Id, Channel = channel, Title = EventTitle, Status = DvrRecordingStatus.Scheduled,
            ScheduledStart = programmeStart ?? wireDate, ScheduledEnd = programmeEnd ?? wireDate.AddHours(3),
            OriginalScheduledEnd = programmeEnd ?? wireDate.AddHours(3),
            PrePadding = 5, PostPadding = 30,
        };
        rig.Db.DvrRecordings.Add(recording);
        if (withProgramme)
        {
            rig.Db.EpgPrograms.Add(new EpgProgram
            {
                EpgSourceId = 1, ChannelId = TvgId, Title = EventTitle,
                StartTime = programmeStart!.Value, EndTime = programmeEnd!.Value,
                IsSportsProgram = true,
            });
        }
        await rig.Db.SaveChangesAsync();
        return (rig, league.Id, evt);
    }

    private static LeagueEventSyncService Sync(PartIdentityIntegrationHarness rig, FakeHub hub,
        ILogger<LeagueEventSyncService>? logger = null)
    {
        var api = new SportarrApiClient(new HttpClient(hub), NullLogger<SportarrApiClient>.Instance,
            rig.Services.GetRequiredService<IConfiguration>(), rig.Services.GetRequiredService<ConfigService>(),
            new MemoryCache(new MemoryCacheOptions()));
        var rename = ActivatorUtilities.CreateInstance<FileRenameService>(rig.Services, api);
        var stream = ActivatorUtilities.CreateInstance<EventStreamService>(rig.Services);
        return logger == null
            ? ActivatorUtilities.CreateInstance<LeagueEventSyncService>(rig.Services, api, rename, stream)
            : ActivatorUtilities.CreateInstance<LeagueEventSyncService>(rig.Services, api, rename, stream, logger);
    }

    private sealed class CapturingLogger : ILogger<LeagueEventSyncService>
    {
        public List<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private static async Task<DvrRecording> SavedRecordingAsync(PartIdentityIntegrationHarness rig, Event evt)
    {
        rig.Db.ChangeTracker.Clear();
        return await rig.Db.DvrRecordings.AsNoTracking().SingleAsync(r => r.EventId == evt.Id);
    }

    [Fact]
    public async Task A_league_sync_keeps_a_recording_that_follows_the_guide()
    {
        var day = DateTime.UtcNow.Date.AddDays(3);
        var localDate = day.AddMinutes(30);
        var (rig, leagueId, evt) = await SyncFixtureAsync(localDate, true, day, day.AddHours(1).AddMinutes(55));
        await using var __ = rig;
        var hub = new FakeHub(new[] { "2026" });
        hub.Serve("2026", new[] { new WireEvent("ev-guide-451", EventTitle, localDate) });

        var result = await Sync(rig, hub).SyncLeagueEventsAsync(leagueId, fullHistoricalSync: true);

        result.Success.Should().BeTrue(result.Message);
        var rec = await SavedRecordingAsync(rig, evt);
        rec.ScheduledStart.Should().Be(day, "the recording follows the guide and its times stay");
        rec.ScheduledEnd.Should().Be(day.AddHours(1).AddMinutes(55), "the recording follows the guide and its times stay");
    }

    [Fact]
    public async Task A_league_sync_still_realigns_when_the_guide_has_no_listing()
    {
        var day = DateTime.UtcNow.Date.AddDays(3);
        var localDate = day.AddMinutes(30);
        var (rig, leagueId, evt) = await SyncFixtureAsync(localDate, false, day, day.AddHours(1).AddMinutes(55));
        await using var __ = rig;
        var hub = new FakeHub(new[] { "2026" });
        hub.Serve("2026", new[] { new WireEvent("ev-guide-451", EventTitle, localDate) });

        var result = await Sync(rig, hub).SyncLeagueEventsAsync(leagueId, fullHistoricalSync: true);

        result.Success.Should().BeTrue(result.Message);
        var rec = await SavedRecordingAsync(rig, evt);
        rec.ScheduledStart.Should().Be(localDate, "the recording follows the event time");
        rec.ScheduledEnd.Should().Be(localDate.AddHours(1).AddMinutes(55), "the recording keeps its length");
    }

    [Fact]
    public async Task A_league_sync_realigns_when_the_event_time_changes()
    {
        var day = DateTime.UtcNow.Date.AddDays(3);
        var localDate = day.AddMinutes(30);
        var (rig, leagueId, evt) = await SyncFixtureAsync(localDate, true, day, day.AddHours(1).AddMinutes(55));
        await using var __ = rig;
        var hub = new FakeHub(new[] { "2026" });
        hub.Serve("2026", new[] { new WireEvent("ev-guide-451", EventTitle, day.AddHours(2).AddMinutes(30)) });

        var result = await Sync(rig, hub).SyncLeagueEventsAsync(leagueId, fullHistoricalSync: true);

        result.Success.Should().BeTrue(result.Message);
        var rec = await SavedRecordingAsync(rig, evt);
        rec.ScheduledStart.Should().Be(day.AddHours(2).AddMinutes(30), "the recording follows the moved event");
        rec.ScheduledEnd.Should().Be(day.AddHours(4).AddMinutes(25), "the recording keeps its length");
    }

    [Fact]
    public async Task A_league_sync_leaves_hand_edited_times_alone()
    {
        var day = DateTime.UtcNow.Date.AddDays(3);
        var localDate = day.AddMinutes(30);
        var (rig, leagueId, evt) = await SyncFixtureAsync(localDate, false, day, day.AddHours(1).AddMinutes(55));
        await using var __ = rig;
        var recording = await rig.Db.DvrRecordings.SingleAsync(r => r.EventId == evt.Id);
        recording.TimesPinned = true;
        await rig.Db.SaveChangesAsync();
        var hub = new FakeHub(new[] { "2026" });
        hub.Serve("2026", new[] { new WireEvent("ev-guide-451", EventTitle, localDate) });

        var result = await Sync(rig, hub).SyncLeagueEventsAsync(leagueId, fullHistoricalSync: true);

        result.Success.Should().BeTrue(result.Message);
        var rec = await SavedRecordingAsync(rig, evt);
        rec.ScheduledStart.Should().Be(day, "the user set these times by hand");
        rec.ScheduledEnd.Should().Be(day.AddHours(1).AddMinutes(55), "the user set these times by hand");
    }

    [Fact]
    public async Task A_league_sync_merge_leaves_hand_edited_times_alone()
    {
        var day = DateTime.UtcNow.Date.AddDays(3);
        var localDate = day.AddMinutes(30);
        var (rig, leagueId, evt) = await SyncFixtureAsync(localDate, false, day, day.AddHours(1).AddMinutes(55));
        await using var __ = rig;
        var recording = await rig.Db.DvrRecordings.SingleAsync(r => r.EventId == evt.Id);
        recording.TimesPinned = true;
        await rig.Db.SaveChangesAsync();

        // The hub re-identifies the event under a new id. The schedule
        // carries the new row and the lookup of the old id points at it,
        // so the sync merges the duplicate onto the hub's row. The hub's
        // row has a different date, so the merge would realign the times
        // if the pin did not stop it.
        var newWire = new WireEvent("ev-guide-451-b", EventTitle, localDate.AddHours(2));
        var hub = new FakeHub(new[] { "2026" });
        hub.Serve("2026", new[] { newWire });
        hub.ServeLookup("ev-guide-451", newWire);
        var logs = new CapturingLogger();

        var result = await Sync(rig, hub, logs).SyncLeagueEventsAsync(leagueId, fullHistoricalSync: true);

        result.Success.Should().BeTrue(result.Message);
        var replacement = await rig.Db.Events.AsNoTracking().SingleAsync(e => e.ExternalId == "ev-guide-451-b");
        var rec = await rig.Db.DvrRecordings.AsNoTracking().SingleAsync();
        rec.EventId.Should().Be(replacement.Id, "the recording moved onto the hub's row");
        rec.ScheduledStart.Should().Be(day, "the user set these times by hand");
        rec.ScheduledEnd.Should().Be(day.AddHours(1).AddMinutes(55), "the user set these times by hand");
        rec.TimesPinned.Should().BeTrue();
        logs.Messages.Should().Contain(m => m.Contains("keeps the times the user set"),
            "the pin stopped the write, not a concurrent change");
    }

    // Answers the season list and the schedules it is given. Everything
    // else is a 404, like a hub route that has no data.
    private sealed class FakeHub : HttpMessageHandler
    {
        private readonly string[] _seasons;
        private readonly Dictionary<string, WireEvent[]> _schedules = new();
        private readonly Dictionary<string, WireEvent> _lookups = new();

        public FakeHub(string[] seasons) =>
            _seasons = seasons.OrderByDescending(s => SeasonNumberParser.Parse(s) ?? 0).ThenByDescending(s => s, StringComparer.Ordinal).ToArray();

        public void Serve(string season, WireEvent[] events) => _schedules[season] = events;

        // The hub answers a lookup of an old id with the re-identified
        // event, so a protected row can merge onto the hub's row.
        public void ServeLookup(string id, WireEvent found) => _lookups[id] = found;

        private static object Wire(WireEvent e, string season) => new Dictionary<string, object?>
        {
            ["idEvent"] = e.Id, ["strEvent"] = e.Title, ["strSport"] = "Motorsport", ["idLeague"] = LeagueExternalId,
            ["strSeason"] = season, ["strTimestamp"] = e.Date.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["dateEvent"] = e.Date.ToString("yyyy-MM-dd"), ["strStatus"] = "Match Finished",
            ["tsdbId"] = e.TsdbId,
        };

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith($"/list/seasons/{LeagueExternalId}", StringComparison.Ordinal))
                return Task.FromResult(Json(new { list = _seasons.Select(s => new { strSeason = s }).ToArray() }));

            const string lookup = "/lookup/event/";
            var lookupAt = path.IndexOf(lookup, StringComparison.Ordinal);
            if (lookupAt >= 0)
            {
                var id = Uri.UnescapeDataString(path[(lookupAt + lookup.Length)..]);
                return Task.FromResult(Json(new
                {
                    data = _lookups.TryGetValue(id, out var found)
                        ? new[] { Wire(found, "2026") }
                        : Array.Empty<object>(),
                }));
            }

            var prefix = $"/schedule/league/{LeagueExternalId}/";
            var at = path.IndexOf(prefix, StringComparison.Ordinal);
            if (at >= 0)
            {
                var season = Uri.UnescapeDataString(path[(at + prefix.Length)..]);
                var events = _schedules.TryGetValue(season, out var served) ? served : Array.Empty<WireEvent>();
                return Task.FromResult(Json(new { data = new { schedule = events.Select(e => Wire(e, season)).ToArray() } }));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}

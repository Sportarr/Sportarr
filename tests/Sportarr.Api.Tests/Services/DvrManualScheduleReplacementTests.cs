using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Xunit;

namespace Sportarr.Api.Tests.Services;

// A manual schedule for an event replaces the event's own auto-scheduled row instead of colliding with it.
public class DvrManualScheduleReplacementTests
{
    private const int EventE = 7001;
    private const int EventF = 7002;
    private const int ChannelA = 1;
    private const int ChannelB = 2;
    private const int ChannelC = 3;

    // IsManual was added with the fix, so the suite sets it by reflection to keep compiling against the pre-fix model.
    private static ScheduleDvrRecordingRequest ManualRequest(
        int? eventId, int channelId, DateTime start, DateTime end, string? partName = null)
    {
        var request = new ScheduleDvrRecordingRequest
        {
            EventId = eventId,
            ChannelId = channelId,
            PartName = partName,
            ScheduledStart = start,
            ScheduledEnd = end,
            Method = DvrRecordingMethod.Live,
        };
        typeof(ScheduleDvrRecordingRequest).GetProperty("IsManual")?.SetValue(request, true);
        return request;
    }

    // TimesPinned was added with the fix, so this file reads it through
    // reflection to keep compiling against the pre-fix model.
    private static bool? TimesPinnedOf(DvrRecording recording) =>
        typeof(DvrRecording).GetProperty("TimesPinned")?.GetValue(recording) as bool?;

    [Fact]
    public async Task AFreshSchedulePinsTheTimesTheUserChose()
    {
        await using var fixture = await Fixture.CreateAsync(sourceMaxStreams: 5);

        var manual = await fixture.Service.ScheduleRecordingAsync(ManualRequest(EventE, ChannelB,
            DateTime.UtcNow.AddHours(1), DateTime.UtcNow.AddHours(2)));
        TimesPinnedOf(manual).Should().BeTrue("the user picked these times on the schedule form");

        var automatic = await fixture.Service.ScheduleRecordingAsync(new ScheduleDvrRecordingRequest
        {
            EventId = EventF,
            ChannelId = ChannelA,
            ScheduledStart = DateTime.UtcNow.AddHours(1),
            ScheduledEnd = DateTime.UtcNow.AddHours(2),
        });
        TimesPinnedOf(automatic).Should().BeFalse("the guide can still move an automatic booking");
    }

    [Fact]
    public async Task Manual_schedule_replaces_the_scheduled_row_for_the_same_event()
    {
        await using var fixture = await Fixture.CreateAsync();
        var oldId = await fixture.AddScheduledAsync(ChannelA, EventE);

        var recording = await fixture.Service.ScheduleRecordingAsync(ManualRequest(EventE, ChannelB,
            DateTime.UtcNow.AddHours(1), DateTime.UtcNow.AddHours(2)));

        recording.ChannelId.Should().Be(ChannelB);
        recording.Status.Should().Be(DvrRecordingStatus.Scheduled);

        var old = await fixture.ReadAsync(oldId);
        old.Status.Should().Be(DvrRecordingStatus.Cancelled);
        old.ErrorMessage.Should().Contain("Replaced by a manual schedule");

        var active = await fixture.ActiveForAsync(EventE);
        active.Should().ContainSingle().Which.Id.Should().Be(recording.Id);
    }

    [Fact]
    public async Task Overlapping_row_for_another_event_still_refuses_and_keeps_the_existing_row()
    {
        await using var fixture = await Fixture.CreateAsync();
        var oldId = await fixture.AddScheduledAsync(ChannelA, EventE);
        await fixture.AddScheduledAsync(ChannelA, EventF);

        var act = () => fixture.Service.ScheduleRecordingAsync(ManualRequest(EventE, ChannelB,
            DateTime.UtcNow.AddHours(1), DateTime.UtcNow.AddHours(2)));

        await act.Should().ThrowAsync<InvalidOperationException>();

        (await fixture.ReadAsync(oldId)).Status.Should().Be(DvrRecordingStatus.Scheduled);
        var allForE = await fixture.AllForAsync(EventE);
        allForE.Should().ContainSingle().Which.Id.Should().Be(oldId);
    }

    [Fact]
    public async Task Live_recording_for_the_same_event_still_counts()
    {
        await using var fixture = await Fixture.CreateAsync();
        var liveId = await fixture.AddScheduledAsync(ChannelA, EventE, DvrRecordingStatus.Recording);

        var act = () => fixture.Service.ScheduleRecordingAsync(ManualRequest(EventE, ChannelB,
            DateTime.UtcNow.AddHours(1), DateTime.UtcNow.AddHours(2)));

        await act.Should().ThrowAsync<InvalidOperationException>();

        var live = await fixture.ReadAsync(liveId);
        live.Status.Should().Be(DvrRecordingStatus.Recording);
        (await fixture.AllForAsync(EventE)).Should().ContainSingle().Which.Id.Should().Be(liveId);
    }

    [Fact]
    public async Task Manual_schedule_leaves_a_non_overlapping_row_for_a_different_part_alone()
    {
        await using var fixture = await Fixture.CreateAsync();
        var qualifyingId = await fixture.AddScheduledAsync(ChannelA, EventE,
            DvrRecordingStatus.Scheduled, partName: "Qualifying",
            start: DateTime.UtcNow.AddHours(-2), end: DateTime.UtcNow.AddHours(-1));

        var recording = await fixture.Service.ScheduleRecordingAsync(ManualRequest(EventE, ChannelB,
            DateTime.UtcNow.AddHours(1), DateTime.UtcNow.AddHours(2), partName: "Race"));

        recording.Status.Should().Be(DvrRecordingStatus.Scheduled);
        recording.PartName.Should().Be("Race");

        var qualifying = await fixture.ReadAsync(qualifyingId);
        qualifying.Status.Should().Be(DvrRecordingStatus.Scheduled);
        qualifying.ErrorMessage.Should().NotContain("Replaced by a manual schedule");

        (await fixture.ActiveForAsync(EventE)).Should().HaveCount(2);
    }

    [Fact]
    public async Task Manual_schedule_replaces_an_overlapping_row_for_a_different_part()
    {
        await using var fixture = await Fixture.CreateAsync();
        var qualifyingId = await fixture.AddScheduledAsync(ChannelA, EventE,
            DvrRecordingStatus.Scheduled, partName: "Qualifying",
            start: DateTime.UtcNow.AddMinutes(30), end: DateTime.UtcNow.AddMinutes(90));

        var recording = await fixture.Service.ScheduleRecordingAsync(ManualRequest(EventE, ChannelB,
            DateTime.UtcNow.AddHours(1), DateTime.UtcNow.AddHours(2), partName: "Race"));

        recording.Status.Should().Be(DvrRecordingStatus.Scheduled);

        var qualifying = await fixture.ReadAsync(qualifyingId);
        qualifying.Status.Should().Be(DvrRecordingStatus.Cancelled);
        qualifying.ErrorMessage.Should().Contain("Replaced by a manual schedule");

        (await fixture.ActiveForAsync(EventE)).Should().ContainSingle().Which.Id.Should().Be(recording.Id);
    }

    [Fact]
    public async Task Internal_schedules_with_the_same_event_do_not_replace_each_other()
    {
        await using var fixture = await Fixture.CreateAsync(sourceMaxStreams: 5);

        var primary = await fixture.Service.ScheduleRecordingAsync(new ScheduleDvrRecordingRequest
        {
            EventId = EventE,
            ChannelId = ChannelA,
            ScheduledStart = DateTime.UtcNow.AddHours(1),
            ScheduledEnd = DateTime.UtcNow.AddHours(2),
            Method = DvrRecordingMethod.Live,
        });
        var copy1 = await fixture.Service.ScheduleRecordingAsync(new ScheduleDvrRecordingRequest
        {
            EventId = EventE,
            ChannelId = ChannelB,
            ScheduledStart = DateTime.UtcNow.AddHours(1),
            ScheduledEnd = DateTime.UtcNow.AddHours(2),
            Method = DvrRecordingMethod.Live,
        });
        var copy2 = await fixture.Service.ScheduleRecordingAsync(new ScheduleDvrRecordingRequest
        {
            EventId = EventE,
            ChannelId = ChannelC,
            ScheduledStart = DateTime.UtcNow.AddHours(1),
            ScheduledEnd = DateTime.UtcNow.AddHours(2),
            Method = DvrRecordingMethod.Live,
        });

        var active = await fixture.ActiveForAsync(EventE);
        active.Should().HaveCount(3);
        active.Select(r => r.Id).Should().Contain([primary.Id, copy1.Id, copy2.Id]);

        // The redundant copies must not cancel the primary.
        (await fixture.ReadAsync(primary.Id)).Status.Should().Be(DvrRecordingStatus.Scheduled);
    }

    [Fact]
    public async Task Internal_schedule_counts_the_event_own_scheduled_row_against_max_streams()
    {
        await using var fixture = await Fixture.CreateAsync();

        var primary = await fixture.Service.ScheduleRecordingAsync(new ScheduleDvrRecordingRequest
        {
            EventId = EventE,
            ChannelId = ChannelA,
            ScheduledStart = DateTime.UtcNow.AddHours(1),
            ScheduledEnd = DateTime.UtcNow.AddHours(2),
            Method = DvrRecordingMethod.Live,
        });

        var act = () => fixture.Service.ScheduleRecordingAsync(new ScheduleDvrRecordingRequest
        {
            EventId = EventE,
            ChannelId = ChannelB,
            ScheduledStart = DateTime.UtcNow.AddHours(1),
            ScheduledEnd = DateTime.UtcNow.AddHours(2),
            Method = DvrRecordingMethod.Live,
        });

        await act.Should().ThrowAsync<InvalidOperationException>();

        (await fixture.ReadAsync(primary.Id)).Status.Should().Be(DvrRecordingStatus.Scheduled);
        (await fixture.AllForAsync(EventE)).Should().ContainSingle().Which.Id.Should().Be(primary.Id);
    }

    [Fact]
    public async Task Replace_message_is_joined_with_a_separator()
    {
        await using var fixture = await Fixture.CreateAsync();
        var oldId = await fixture.AddScheduledAsync(ChannelA, EventE,
            errorMessage: "Tuner busy");

        await fixture.Service.ScheduleRecordingAsync(ManualRequest(EventE, ChannelB,
            DateTime.UtcNow.AddHours(1), DateTime.UtcNow.AddHours(2)));

        var old = await fixture.ReadAsync(oldId);
        old.Status.Should().Be(DvrRecordingStatus.Cancelled);
        old.ErrorMessage.Should().Contain("Tuner busy");
        old.ErrorMessage.Should().Contain("Replaced by a manual schedule");
        old.ErrorMessage.Should().NotContain("busyReplaced");
    }

    [Fact]
    public async Task Manual_schedule_without_an_event_succeeds_and_cancels_nothing()
    {
        await using var fixture = await Fixture.CreateAsync(sourceMaxStreams: 2);
        var scheduledId = await fixture.AddScheduledAsync(ChannelA, EventE);

        var recording = await fixture.Service.ScheduleRecordingAsync(ManualRequest(null, ChannelB,
            DateTime.UtcNow.AddHours(1), DateTime.UtcNow.AddHours(2)));

        recording.Status.Should().Be(DvrRecordingStatus.Scheduled);
        recording.EventId.Should().BeNull();

        var scheduled = await fixture.ReadAsync(scheduledId);
        scheduled.Status.Should().Be(DvrRecordingStatus.Scheduled);
        scheduled.ErrorMessage.Should().NotContain("Replaced by a manual schedule");

        var active = await fixture.ActiveForAsync(EventE);
        active.Should().ContainSingle().Which.Id.Should().Be(scheduledId);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _connectionString;
        private readonly string _directory;
        private readonly List<SportarrDbContext> _contexts = new();
        private int _nextRecordingId = 80000;
        public SportarrDbContext Db { get; }
        public DvrRecordingService Service { get; }

        private Fixture(string connectionString, string directory, SportarrDbContext db, DvrRecordingService service)
        {
            _connectionString = connectionString;
            _directory = directory;
            Db = db;
            Service = service;
            _contexts.Add(db);
        }

        public async Task<DvrRecording> ReadAsync(int id)
        {
            await using var reader = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
                .UseSqlite(_connectionString).Options);
            return await reader.DvrRecordings.AsNoTracking().SingleAsync(r => r.Id == id);
        }

        public async Task<List<DvrRecording>> ActiveForAsync(int eventId)
        {
            await using var reader = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
                .UseSqlite(_connectionString).Options);
            return await reader.DvrRecordings.AsNoTracking()
                .Where(r => r.EventId == eventId
                        && (r.Status == DvrRecordingStatus.Scheduled || r.Status == DvrRecordingStatus.Recording))
                .ToListAsync();
        }

        public async Task<List<DvrRecording>> AllForAsync(int eventId)
        {
            await using var reader = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
                .UseSqlite(_connectionString).Options);
            return await reader.DvrRecordings.AsNoTracking()
                .Where(r => r.EventId == eventId)
                .ToListAsync();
        }

        public async Task<int> AddScheduledAsync(int channelId, int eventId,
            DvrRecordingStatus status = DvrRecordingStatus.Scheduled, int? id = null,
            string? partName = null, DateTime? start = null, DateTime? end = null,
            string? errorMessage = null)
        {
            var begin = start ?? DateTime.UtcNow.AddMinutes(-30);
            var recording = new DvrRecording
            {
                Id = id ?? ++_nextRecordingId,
                ChannelId = channelId,
                EventId = eventId,
                Title = $"Auto {eventId}",
                Status = status,
                Method = DvrRecordingMethod.Live,
                ScheduledStart = begin,
                ScheduledEnd = end ?? begin.AddHours(2),
                PostPadding = 0,
                PartName = partName,
                ErrorMessage = errorMessage,
                Created = DateTime.UtcNow,
            };
            Db.DvrRecordings.Add(recording);
            await Db.SaveChangesAsync();
            return recording.Id;
        }

        public static async Task<Fixture> CreateAsync(int sourceMaxStreams = 1)
        {
            var directory = Path.Combine(Path.GetTempPath(), $"dvr-manual-replacement-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sportarr:DataPath"] = directory,
                ["SportarrApi:BaseUrl"] = "https://metadata.invalid/api/v2/json",
            }).Build();
            var config = new ConfigService(configuration, NullLogger<ConfigService>.Instance);
            var settings = await config.GetConfigAsync();
            settings.DvrConflictPolicy = "Refuse";
            settings.DvrMaxConcurrentRecordings = 0;
            await config.SaveConfigAsync(settings);

            var connectionString = $"Data Source={Path.Combine(directory, "test.db")};Default Timeout=30;Pooling=False";
            await using (var seed = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
                .UseSqlite(connectionString).Options))
            {
                await seed.Database.EnsureCreatedAsync();
                seed.Leagues.Add(new League { Id = 1, Name = "Fixture", Sport = "Motorsport", ExternalId = "lg-000001" });
                seed.Events.Add(new Event { Id = EventE, LeagueId = 1, Title = "Fixture Event E", Sport = "Motorsport", ExternalId = "ev-000001", EventDate = DateTime.UtcNow.AddHours(1) });
                seed.Events.Add(new Event { Id = EventF, LeagueId = 1, Title = "Fixture Event F", Sport = "Motorsport", ExternalId = "ev-000002", EventDate = DateTime.UtcNow.AddHours(1) });
                seed.IptvSources.Add(new IptvSource { Id = 1, Name = "Fixture", Url = "https://iptv.invalid/list", MaxStreams = sourceMaxStreams });
                seed.IptvChannels.AddRange(
                    new IptvChannel { Id = ChannelA, SourceId = 1, Name = "Fixture Channel A", StreamUrl = "https://iptv.invalid/stream" },
                    new IptvChannel { Id = ChannelB, SourceId = 1, Name = "Fixture Channel B", StreamUrl = "https://iptv.invalid/backup" },
                    new IptvChannel { Id = ChannelC, SourceId = 1, Name = "Fixture Channel C", StreamUrl = "https://iptv.invalid/tertiary" });
                await seed.SaveChangesAsync();
            }

            var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
                .UseSqlite(connectionString).Options);
            var recorder = new FFmpegRecorderService(NullLogger<FFmpegRecorderService>.Instance, config, null!);
            var service = new DvrRecordingService(NullLogger<DvrRecordingService>.Instance, db,
                recorder, null!, config, null!, null!, null!, null!, null!, new DvrEarlyFinishGuard());
            return new Fixture(connectionString, directory, db, service);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var context in _contexts)
                await context.DisposeAsync();
            Directory.Delete(_directory, recursive: true);
        }
    }
}

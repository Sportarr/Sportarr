using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue #453. A re-resolve move to a channel whose guide lists the event
/// adopts the guide programme window, but only when the resolver and the
/// scheduling search name the same programme. Times the user set by hand
/// never change, and a move without an agreed programme keeps its times.
/// </summary>
public class ReresolveGuideTimesTests
{
    private const string EventTitle = "Boost Mobile Gold Coast 500 Qualifying - Race 32";
    private const string ProgrammeTitle = "Supercars Championship Gold Coast 500 Qualifying";

    private sealed class Rig : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly string _dataPath;
        public SportarrDbContext Db { get; }
        public ConfigService Config { get; }
        public int RecordingId { get; private set; }

        // The event starts three hours from now, outside the re-resolve
        // lock window. The guide lists the event 25 minutes after the
        // event time, which is inside the resolver's search window, so
        // both guide searches can name that programme.
        public DateTime EventStart { get; } = DateTime.UtcNow.AddHours(3);

        private Rig(SqliteConnection connection, SportarrDbContext db)
        {
            _connection = connection;
            Db = db;
            _dataPath = Path.Combine(Path.GetTempPath(), "sportarr-guide-times-" + Guid.NewGuid().ToString("N"));
            Config = new ConfigService(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Sportarr:DataPath"] = _dataPath })
                .Build(), NullLogger<ConfigService>.Instance);
        }

        public static async Task<Rig> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var rig = new Rig(connection, db);

            db.IptvSources.Add(new IptvSource { Id = 1, Name = "Source", Url = "http://test", IsActive = true });
            db.IptvChannels.AddRange(
                new IptvChannel { Id = 1, SourceId = 1, Name = "Mapped Guess", StreamUrl = "http://test/1" },
                new IptvChannel { Id = 2, SourceId = 1, Name = "Guide Channel", StreamUrl = "http://test/2", TvgId = "guide.au" });
            db.EpgSources.Add(new EpgSource { Id = 1, Name = "Guide", Url = "http://test/epg.xml" });
            db.Leagues.Add(new League { Id = 1, Name = "Supercars Championship", Sport = "Motorsport" });
            db.ChannelLeagueMappings.Add(new ChannelLeagueMapping { ChannelId = 1, LeagueId = 1 });
            var evt = new Event
            {
                Title = EventTitle,
                Sport = "Motorsport",
                LeagueId = 1,
                EventDate = rig.EventStart,
            };
            db.Events.Add(evt);
            await db.SaveChangesAsync();

            db.EpgPrograms.Add(new EpgProgram
            {
                EpgSourceId = 1,
                ChannelId = "guide.au",
                Title = ProgrammeTitle,
                Category = "Motorsport",
                StartTime = rig.EventStart.AddMinutes(25),
                EndTime = rig.EventStart.AddMinutes(170),
                IsSportsProgram = true,
            });
            // A booking made before the guide reached its date: channel A
            // from the league mapping, on the broad default window.
            var recording = new DvrRecording
            {
                EventId = evt.Id,
                ChannelId = 1,
                Title = "Qualifying",
                ScheduledStart = rig.EventStart,
                ScheduledEnd = rig.EventStart.AddHours(3),
                PrePadding = 5,
                PostPadding = 30,
                Status = DvrRecordingStatus.Scheduled,
            };
            db.DvrRecordings.Add(recording);
            await db.SaveChangesAsync();
            rig.RecordingId = recording.Id;
            return rig;
        }

        public async Task<int> RunReresolveAsync()
        {
            var services = new ServiceCollection()
                .AddSingleton(Db)
                .AddSingleton(Config)
                .AddSingleton(new EventChannelResolverService(Db, NullLogger<EventChannelResolverService>.Instance))
                .AddSingleton(new EpgSchedulingService(NullLogger<EpgSchedulingService>.Instance, Db))
                .BuildServiceProvider();
            var service = new DvrChannelReresolveService(services, NullLogger<DvrChannelReresolveService>.Instance);
            return await service.RunPassAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
            if (Directory.Exists(_dataPath)) Directory.Delete(_dataPath, recursive: true);
        }
    }

    private static DvrRecordingService RecordingService(Rig rig)
    {
        // The service has many collaborators and these paths use only the
        // context and the config.
        var service = (DvrRecordingService)RuntimeHelpers.GetUninitializedObject(typeof(DvrRecordingService));
        typeof(DvrRecordingService).GetField("_db", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, rig.Db);
        typeof(DvrRecordingService).GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, NullLogger<DvrRecordingService>.Instance);
        typeof(DvrRecordingService).GetField("_configService", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, rig.Config);
        return service;
    }

    // The pin goes through reflection so this file also compiles against
    // code that predates the TimesPinned column. On that code the property
    // is missing, the pin never lands, and TimesPinnedOf returns null.
    private static void PinTimes(DvrRecording recording) =>
        typeof(DvrRecording).GetProperty("TimesPinned")?.SetValue(recording, true);

    private static bool? TimesPinnedOf(DvrRecording recording) =>
        typeof(DvrRecording).GetProperty("TimesPinned")?.GetValue(recording) as bool?;

    [Fact]
    public async Task AGuideMatchedMoveAdoptsTheProgrammeWindow()
    {
        await using var rig = await Rig.CreateAsync();

        (await rig.RunReresolveAsync()).Should().Be(1);

        var saved = await rig.Db.DvrRecordings.AsNoTracking().SingleAsync();
        saved.ChannelId.Should().Be(2);
        saved.ScheduledStart.Should().Be(rig.EventStart.AddMinutes(25), "the recording follows the guide programme");
        saved.ScheduledEnd.Should().Be(rig.EventStart.AddMinutes(170), "the recording follows the guide programme");
        saved.PrePadding.Should().Be(5, "padding is the recorder's job, not the window's");
        saved.PostPadding.Should().Be(30, "padding is the recorder's job, not the window's");
    }

    [Fact]
    public async Task AListingLaterThanTheEventAdoptsTheProgrammeStart()
    {
        await using var rig = await Rig.CreateAsync();
        // The reported shape: the booking is 19:00 -> 22:00 and the guide
        // lists the event 25 minutes late, ending at the default duration
        // end. Both searches name the programme, so the move adopts its
        // window: the start follows the listing and the end equals the
        // booked end.
        var programme = await rig.Db.EpgPrograms.SingleAsync();
        programme.StartTime = rig.EventStart.AddMinutes(25);
        programme.EndTime = rig.EventStart.AddHours(3);
        await rig.Db.SaveChangesAsync();

        (await rig.RunReresolveAsync()).Should().Be(1);

        var saved = await rig.Db.DvrRecordings.AsNoTracking().SingleAsync();
        saved.ChannelId.Should().Be(2, "the channel still moves");
        saved.ScheduledStart.Should().Be(rig.EventStart.AddMinutes(25), "the agreed programme's start stands");
        saved.ScheduledEnd.Should().Be(rig.EventStart.AddHours(3), "the programme end equals the default duration end");
    }

    [Fact]
    public async Task AListingFortyFiveMinutesLateReachesTheAgreementCheck()
    {
        await using var rig = await Rig.CreateAsync();
        // The reported shape: the booking is 19:00 -> 22:00 and the
        // guide lists channel B 19:45 -> 22:00. The resolver's late
        // window is wide enough for the listing, so both searches name
        // the programme, and the move adopts its own window: the start
        // follows the listing, the end stays at the booked end.
        var programme = await rig.Db.EpgPrograms.SingleAsync();
        programme.StartTime = rig.EventStart.AddMinutes(45);
        programme.EndTime = rig.EventStart.AddHours(3);
        await rig.Db.SaveChangesAsync();

        (await rig.RunReresolveAsync()).Should().Be(1);

        var saved = await rig.Db.DvrRecordings.AsNoTracking().SingleAsync();
        saved.ChannelId.Should().Be(2, "the channel still moves");
        saved.ScheduledStart.Should().Be(rig.EventStart.AddMinutes(45), "the agreed programme's own start is adopted");
        saved.ScheduledEnd.Should().Be(rig.EventStart.AddHours(3), "the agreed programme end equals the booked end");
    }

    [Fact]
    public async Task ABookedWindowLongerThanTheGuideRowAdoptsTheGuideEnd()
    {
        await using var rig = await Rig.CreateAsync();
        // The booking runs past the default three hours. The guide later
        // lists the same event on channel B as a shorter row. Both
        // searches agree, so the move adopts the guide window: the start
        // already matches, and the end follows the agreed programme.
        var programme = await rig.Db.EpgPrograms.SingleAsync();
        programme.StartTime = rig.EventStart;
        programme.EndTime = rig.EventStart.AddMinutes(165);
        var recording = await rig.Db.DvrRecordings.SingleAsync();
        recording.ScheduledEnd = rig.EventStart.AddHours(4);
        await rig.Db.SaveChangesAsync();

        (await rig.RunReresolveAsync()).Should().Be(1);

        var saved = await rig.Db.DvrRecordings.AsNoTracking().SingleAsync();
        saved.ChannelId.Should().Be(2, "the channel still moves");
        saved.ScheduledStart.Should().Be(rig.EventStart, "the agreed programme starts at the event time, which is the booked start");
        saved.ScheduledEnd.Should().Be(rig.EventStart.AddMinutes(165), "the agreed programme end is the window end");
    }

    [Fact]
    public async Task ALeadInListingAdoptsTheListingWindow()
    {
        await using var rig = await Rig.CreateAsync();
        // The cut-short shape: channel B's only guide row is a countdown
        // that ends when the event starts, 18:40 -> 19:00. Both searches
        // name it, so the move adopts the listing window: it starts with
        // the countdown and ends where it ends.
        var programme = await rig.Db.EpgPrograms.SingleAsync();
        programme.StartTime = rig.EventStart.AddMinutes(-20);
        programme.EndTime = rig.EventStart;
        await rig.Db.SaveChangesAsync();

        (await rig.RunReresolveAsync()).Should().Be(1);

        var saved = await rig.Db.DvrRecordings.AsNoTracking().SingleAsync();
        saved.ChannelId.Should().Be(2);
        saved.ScheduledStart.Should().Be(rig.EventStart.AddMinutes(-20), "the recording follows the guide listing");
        saved.ScheduledEnd.Should().Be(rig.EventStart, "the listing's end is the window end");
    }

    [Fact]
    public async Task AMalformedGuideRowKeepsTheTimes()
    {
        await using var rig = await Rig.CreateAsync();
        // A guide row whose end equals its start still matches both
        // searches on time proximity alone, but its window is empty. The
        // move changes the channel and the times stay.
        var programme = await rig.Db.EpgPrograms.SingleAsync();
        programme.StartTime = rig.EventStart.AddMinutes(25);
        programme.EndTime = programme.StartTime;
        await rig.Db.SaveChangesAsync();

        (await rig.RunReresolveAsync()).Should().Be(1);

        var saved = await rig.Db.DvrRecordings.AsNoTracking().SingleAsync();
        saved.ChannelId.Should().Be(2, "the channel still moves");
        saved.ScheduledStart.Should().Be(rig.EventStart, "the empty window is not adopted");
        saved.ScheduledEnd.Should().Be(rig.EventStart.AddHours(3), "the empty window is not adopted");
    }

    [Fact]
    public async Task TwoSourcesCarryTheChannelThePreferredGuideWins()
    {
        await using var rig = await Rig.CreateAsync();
        // Two sources carry the same tvg-id. The preferred source lists
        // the event closest to the event time, the other source lists it
        // earlier and longer. The resolver keeps only the preferred
        // source's rows, and the scheduling search scores the preferred
        // programme highest, so both name that programme and the window
        // moves to it.
        rig.Db.EpgSources.Add(new EpgSource
        {
            Id = 2,
            Name = "Other Guide",
            Url = "http://test/epg2.xml",
            Priority = 50,
        });
        var programme = await rig.Db.EpgPrograms.SingleAsync();
        programme.StartTime = rig.EventStart.AddMinutes(10);
        programme.EndTime = rig.EventStart.AddMinutes(160);
        rig.Db.EpgPrograms.Add(new EpgProgram
        {
            EpgSourceId = 2,
            ChannelId = "guide.au",
            Title = ProgrammeTitle,
            Category = "Motorsport",
            StartTime = rig.EventStart.AddMinutes(-45),
            EndTime = rig.EventStart.AddHours(2),
            IsSportsProgram = true,
        });
        await rig.Db.SaveChangesAsync();

        (await rig.RunReresolveAsync()).Should().Be(1);

        var saved = await rig.Db.DvrRecordings.AsNoTracking().SingleAsync();
        saved.ChannelId.Should().Be(2);
        saved.ScheduledStart.Should().Be(rig.EventStart.AddMinutes(10), "the preferred source's programme");
        saved.ScheduledEnd.Should().Be(rig.EventStart.AddMinutes(160), "the agreed programme end is the window end");
    }

    [Fact]
    public async Task AGuideWindowInsideTheLockWindowKeepsTheTimes()
    {
        await using var rig = await Rig.CreateAsync();
        // Both guide searches name the same programme, so the move would
        // adopt its window if the new start were outside the lock window.
        // It is not: the recording is close enough to start that the
        // channel moves and the times stay.
        var now = DateTime.UtcNow;
        var evt = await rig.Db.Events.SingleAsync();
        evt.EventDate = now.AddMinutes(60);
        var programme = await rig.Db.EpgPrograms.SingleAsync();
        programme.StartTime = now.AddMinutes(30);
        programme.EndTime = now.AddMinutes(150);
        var recording = await rig.Db.DvrRecordings.SingleAsync();
        recording.ScheduledStart = now.AddMinutes(60);
        recording.ScheduledEnd = now.AddHours(3);
        await rig.Db.SaveChangesAsync();

        (await rig.RunReresolveAsync()).Should().Be(1, "the channel still moves");

        var saved = await rig.Db.DvrRecordings.AsNoTracking().SingleAsync();
        saved.ChannelId.Should().Be(2);
        saved.ScheduledStart.Should().Be(now.AddMinutes(60), "the guide window starts inside the lock window");
        saved.ScheduledEnd.Should().Be(now.AddHours(3), "the guide window starts inside the lock window");
    }

    [Fact]
    public async Task AnExtendedTimeSurvivesAGuideMatchedMove()
    {
        await using var rig = await Rig.CreateAsync();
        // The user extends the end by hand. The re-resolve still moves the
        // channel, but the extension and its baseline must survive the move.
        var extended = await RecordingService(rig).ExtendRecordingAsync(rig.RecordingId, 30, "test");
        extended.Outcome.Should().Be(DvrEndChangeOutcome.Changed);

        (await rig.RunReresolveAsync()).Should().Be(1, "the channel still moves");

        var saved = await rig.Db.DvrRecordings.AsNoTracking().SingleAsync();
        saved.ChannelId.Should().Be(2);
        saved.ScheduledStart.Should().Be(rig.EventStart, "the user extended the end by hand");
        saved.ScheduledEnd.Should().Be(rig.EventStart.AddHours(3).AddMinutes(30), "the user extended the end by hand");
        saved.OriginalScheduledEnd!.Value.Should().Be(rig.EventStart.AddHours(3), "the extension baseline stays");
    }

    [Fact]
    public async Task AFinishedTimeSurvivesAGuideMatchedMove()
    {
        await using var rig = await Rig.CreateAsync();
        // A finish can only pull a scheduled end in while the event is
        // still ahead of it, so this recording starts close enough for
        // the finish call to leave a window.
        var now = DateTime.UtcNow;
        var recording = await rig.Db.DvrRecordings.SingleAsync();
        recording.ScheduledStart = now.AddMinutes(50);
        recording.ScheduledEnd = now.AddHours(2);
        await rig.Db.SaveChangesAsync();

        var finished = await RecordingService(rig).FinishRecordingAsync(rig.RecordingId, 55, "test");
        finished.Outcome.Should().Be(DvrEndChangeOutcome.Changed);

        (await rig.RunReresolveAsync()).Should().Be(1, "the channel still moves");

        var saved = await rig.Db.DvrRecordings.AsNoTracking().SingleAsync();
        saved.ChannelId.Should().Be(2);
        saved.ScheduledStart.Should().Be(now.AddMinutes(50), "the user finished the recording by hand");
        saved.ScheduledEnd.Should().Be(finished.ScheduledEnd!.Value, "the user finished the recording by hand");
    }

    [Fact]
    public async Task HandEditedTimesSurviveAGuideMatchedMove()
    {
        await using var rig = await Rig.CreateAsync();
        PinTimes(await rig.Db.DvrRecordings.SingleAsync());
        await rig.Db.SaveChangesAsync();

        (await rig.RunReresolveAsync()).Should().Be(1, "the channel still moves");

        var saved = await rig.Db.DvrRecordings.AsNoTracking().SingleAsync();
        saved.ChannelId.Should().Be(2);
        saved.ScheduledStart.Should().Be(rig.EventStart, "the user set these times by hand");
        saved.ScheduledEnd.Should().Be(rig.EventStart.AddHours(3), "the user set these times by hand");
        TimesPinnedOf(saved).Should().BeTrue();
    }

    [Fact]
    public async Task AGuessMoveKeepsTheExistingTimes()
    {
        await using var rig = await Rig.CreateAsync();
        // No guide listing anywhere. A stronger mapping moves the recording,
        // and a mapping guess has no programme window to adopt.
        rig.Db.EpgPrograms.RemoveRange(await rig.Db.EpgPrograms.ToListAsync());
        var mapping = await rig.Db.ChannelLeagueMappings.SingleAsync();
        mapping.IsManual = true;
        mapping.Confidence = 100;
        rig.Db.ChannelLeagueMappings.Add(new ChannelLeagueMapping { ChannelId = 2, LeagueId = 1 });
        var recording = await rig.Db.DvrRecordings.SingleAsync();
        recording.ChannelId = 2;
        await rig.Db.SaveChangesAsync();

        (await rig.RunReresolveAsync()).Should().Be(1);

        var saved = await rig.Db.DvrRecordings.AsNoTracking().SingleAsync();
        saved.ChannelId.Should().Be(1);
        saved.ScheduledStart.Should().Be(rig.EventStart);
        saved.ScheduledEnd.Should().Be(rig.EventStart.AddHours(3));
    }

    [Fact]
    public async Task ASearchDisagreementKeepsTheExistingTimes()
    {
        await using var rig = await Rig.CreateAsync();
        // The resolver matches a long block that began before its search
        // window. The scheduling search cannot see that block and matches
        // the programme that starts 10 minutes before the event instead.
        // The two searches name different programmes, so the channel moves
        // and the times stay. The scheduling search's programme would
        // replace the booked window if it were adopted alone, so this
        // test fails without the agreement check.
        rig.Db.EpgPrograms.RemoveRange(await rig.Db.EpgPrograms.ToListAsync());
        rig.Db.EpgPrograms.Add(new EpgProgram
        {
            EpgSourceId = 1, ChannelId = "guide.au", Title = ProgrammeTitle, Category = "Motorsport",
            StartTime = rig.EventStart.AddMinutes(-90),
            EndTime = rig.EventStart.AddMinutes(90),
            IsSportsProgram = true,
        });
        rig.Db.EpgPrograms.Add(new EpgProgram
        {
            EpgSourceId = 1, ChannelId = "guide.au", Title = ProgrammeTitle, Category = "Motorsport",
            StartTime = rig.EventStart.AddMinutes(-10),
            EndTime = rig.EventStart.AddMinutes(100),
            IsSportsProgram = true,
        });
        await rig.Db.SaveChangesAsync();

        (await rig.RunReresolveAsync()).Should().Be(1);

        var saved = await rig.Db.DvrRecordings.AsNoTracking().SingleAsync();
        saved.ChannelId.Should().Be(2, "channel B is still the move target");
        saved.ScheduledStart.Should().Be(rig.EventStart, "the two searches name different programmes");
        saved.ScheduledEnd.Should().Be(rig.EventStart.AddHours(3), "the two searches name different programmes");
    }

    [Fact]
    public async Task AnEditThatChangesTimesPinsThem()
    {
        await using var putRig = await Rig.CreateAsync();
        await RecordingService(putRig).UpdateRecordingAsync(putRig.RecordingId, new ScheduleDvrRecordingRequest
        {
            ChannelId = 1,
            ScheduledStart = putRig.EventStart.AddMinutes(10),
            ScheduledEnd = putRig.EventStart.AddHours(2),
        });
        TimesPinnedOf(await putRig.Db.DvrRecordings.AsNoTracking().SingleAsync()).Should().BeTrue();

        await using var patchRig = await Rig.CreateAsync();
        var assignment = new DvrAssignmentService(patchRig.Db, NullLogger<DvrAssignmentService>.Instance);
        await assignment.UpdateAsync(patchRig.RecordingId, new DvrAssignmentPatchRequest
        {
            ScheduledStart = patchRig.EventStart.AddMinutes(10),
            ScheduledEnd = patchRig.EventStart.AddHours(2),
        });
        TimesPinnedOf(await patchRig.Db.DvrRecordings.AsNoTracking().SingleAsync()).Should().BeTrue();

        await using var keepRig = await Rig.CreateAsync();
        await RecordingService(keepRig).UpdateRecordingAsync(keepRig.RecordingId, new ScheduleDvrRecordingRequest
        {
            ChannelId = 1,
            ScheduledStart = keepRig.EventStart,
            ScheduledEnd = keepRig.EventStart.AddHours(3),
        });
        TimesPinnedOf(await keepRig.Db.DvrRecordings.AsNoTracking().SingleAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task ASameInstantInAnotherZoneDoesNotPinTheTimes()
    {
        await using var rig = await Rig.CreateAsync();
        // The client PUTs the stored times written in another zone. The
        // ticks differ and the instant does not, so the row stays open
        // for the guide, the way DvrAssignmentService treats the same
        // edit on its PATCH route.
        await RecordingService(rig).UpdateRecordingAsync(rig.RecordingId, new ScheduleDvrRecordingRequest
        {
            ChannelId = 1,
            ScheduledStart = rig.EventStart.ToLocalTime(),
            ScheduledEnd = rig.EventStart.AddHours(3).ToLocalTime(),
        });

        var saved = await rig.Db.DvrRecordings.AsNoTracking().SingleAsync();
        TimesPinnedOf(saved).Should().BeFalse("the same instant in another zone is not an edit");
        saved.ScheduledStart.Should().Be(rig.EventStart, "the stored instant never moves");
        saved.ScheduledEnd.Should().Be(rig.EventStart.AddHours(3), "the stored instant never moves");
    }

    [Fact]
    public async Task AChannelOnlyPatchLeavesTheTimesUnpinned()
    {
        await using var rig = await Rig.CreateAsync();
        // The patch carries no times, so the service derives them from the
        // stored row. UtcDateTimeConverter reads every row back as Kind=Utc,
        // so the times compare equal and the row stays unpinned. A wrong pin
        // here would stop the guide from ever adopting the programme window.
        var assignment = new DvrAssignmentService(rig.Db, NullLogger<DvrAssignmentService>.Instance);
        await assignment.UpdateAsync(rig.RecordingId, new DvrAssignmentPatchRequest { ChannelId = 2 });

        var saved = await rig.Db.DvrRecordings.AsNoTracking().SingleAsync();
        saved.ChannelId.Should().Be(2, "the patch moved the channel");
        TimesPinnedOf(saved).Should().BeFalse("the user never touched the times");
    }
}
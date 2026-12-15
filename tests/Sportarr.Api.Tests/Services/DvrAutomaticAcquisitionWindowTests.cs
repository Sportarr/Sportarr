using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Xunit;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Automatic DVR origin and the per-league acquisition windows (issue
/// #281). An automatic request for an event outside the window creates no
/// row and logs only at Debug; a manual schedule or start is the user's own
/// action and is never refused; a late start of an automatic row cancels it
/// once with the reason; fallback rotation keeps the origin.
/// </summary>
public class DvrAutomaticAcquisitionWindowTests
{
    private const int EventId = 7100;
    private const int ChannelA = 1;
    private const int ChannelB = 2;

    private const string WindowReason = "Event is outside the 14-day automatic missing downloads window";

    private static DateTime OldEventDate() => DateTime.UtcNow.Date.AddDays(-15);

    [Fact]
    public async Task AnAutomaticScheduleOutsideTheWindowCreatesNoRow()
    {
        await using var fixture = await Fixture.CreateAsync(
            configureLeague: l => l.AutomaticMissingMaxAgeDays = 14,
            eventDate: OldEventDate());

        var recording = await fixture.Service.ScheduleRecordingAsync(new ScheduleDvrRecordingRequest
        {
            EventId = EventId,
            ChannelId = ChannelA,
            ScheduledStart = DateTime.UtcNow.AddHours(1),
            ScheduledEnd = DateTime.UtcNow.AddHours(2),
            IsAutomatic = true,
        });

        recording.Should().BeNull();
        (await fixture.CountRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AManualScheduleForTheSameEventIsStillCreated()
    {
        await using var fixture = await Fixture.CreateAsync(
            configureLeague: l => l.AutomaticMissingMaxAgeDays = 14,
            eventDate: OldEventDate());

        var recording = await fixture.Service.ScheduleRecordingAsync(new ScheduleDvrRecordingRequest
        {
            EventId = EventId,
            ChannelId = ChannelA,
            ScheduledStart = DateTime.UtcNow.AddHours(1),
            ScheduledEnd = DateTime.UtcNow.AddHours(2),
            IsManual = true,
        });

        recording.Should().NotBeNull();
        recording!.Status.Should().Be(DvrRecordingStatus.Scheduled);
        recording.IsAutomatic.Should().BeFalse();
    }

    [Fact]
    public async Task AnAutomaticScheduleInsideTheWindowCarriesTheOrigin()
    {
        await using var fixture = await Fixture.CreateAsync(
            configureLeague: l => l.AutomaticMissingMaxAgeDays = 14,
            eventDate: DateTime.UtcNow.AddHours(1));

        var recording = await fixture.Service.ScheduleRecordingAsync(new ScheduleDvrRecordingRequest
        {
            EventId = EventId,
            ChannelId = ChannelA,
            ScheduledStart = DateTime.UtcNow.AddHours(1),
            ScheduledEnd = DateTime.UtcNow.AddHours(2),
            IsAutomatic = true,
        });

        recording.Should().NotBeNull();
        recording!.IsAutomatic.Should().BeTrue();
    }

    [Fact]
    public async Task ALateStartCancelsAnAutomaticRowOnceWithTheReason()
    {
        await using var fixture = await Fixture.CreateAsync(
            configureLeague: l => l.AutomaticMissingMaxAgeDays = 14,
            eventDate: OldEventDate());
        var rowId = await fixture.AddScheduledAsync(isAutomatic: true);

        var result = await fixture.Service.StartRecordingAsync(rowId);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(WindowReason);
        var row = await fixture.ReadAsync(rowId);
        row.Status.Should().Be(DvrRecordingStatus.Cancelled);
        row.ErrorMessage.Should().Be(WindowReason);

        // The row left the Scheduled state, so a second pass never meets it.
        var second = await fixture.Service.StartRecordingAsync(rowId);
        second.Success.Should().BeFalse();
        (await fixture.ReadAsync(rowId)).Status.Should().Be(DvrRecordingStatus.Cancelled);
    }

    [Fact]
    public async Task ALateCatchupDownloadCancelsAnAutomaticRowOnceWithTheReason()
    {
        await using var fixture = await Fixture.CreateAsync(
            configureLeague: l => l.AutomaticMissingMaxAgeDays = 14,
            eventDate: OldEventDate());
        var rowId = await fixture.AddScheduledCatchupAsync(isAutomatic: true);

        var options = new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(fixture.ConnectionString).Options;
        var services = new ServiceCollection()
            .AddScoped(_ => new SportarrDbContext(options))
            .AddSingleton(fixture.Config)
            .BuildServiceProvider();
        var catchup = new CatchupDownloadService(services, NullLogger<CatchupDownloadService>.Instance);

        await catchup.PassAsync(CancellationToken.None);

        var row = await fixture.ReadAsync(rowId);
        row.Status.Should().Be(DvrRecordingStatus.Cancelled);
        row.ErrorMessage.Should().Be(WindowReason);

        // The row left the Scheduled state, so a second pass never meets it.
        await catchup.PassAsync(CancellationToken.None);
        var second = await fixture.ReadAsync(rowId);
        second.Status.Should().Be(DvrRecordingStatus.Cancelled);
        second.ErrorMessage.Should().Be(WindowReason);
    }

    [Fact]
    public async Task AManualStartOfAnAutomaticRowIsNeverRefused()
    {
        await using var fixture = await Fixture.CreateAsync(
            configureLeague: l => l.AutomaticMissingMaxAgeDays = 14,
            eventDate: OldEventDate());
        var savedCapture = Path.Combine(fixture.Directory, "saved-capture.ts");
        await File.WriteAllTextAsync(savedCapture, "recording");
        var rowId = await fixture.AddScheduledAsync(
            status: DvrRecordingStatus.Failed, outputPath: savedCapture, isAutomatic: true);

        var result = await fixture.Service.StartRecordingAsync(rowId, manualStart: true);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("saved capture");
        var row = await fixture.ReadAsync(rowId);
        row.Status.Should().Be(DvrRecordingStatus.Failed);
        row.ErrorMessage.Should().NotBe(WindowReason);
    }

    [Fact]
    public async Task FallbackRotationKeepsTheAutomaticOrigin()
    {
        await using var fixture = await Fixture.CreateAsync(eventDate: DateTime.UtcNow.AddHours(3));
        var rowId = await fixture.AddScheduledAsync(isAutomatic: true);
        var failed = await fixture.LoadTrackedAsync(rowId);
        failed.FallbackChannelIds = $"[{ChannelB}]";
        failed.ScheduledStart = DateTime.UtcNow.AddHours(3);
        failed.ScheduledEnd = DateTime.UtcNow.AddHours(5);
        await fixture.Db.SaveChangesAsync();

        var rotatedId = await fixture.Service.TryRescheduleOnFallbackAsync(failed, "test rotation");

        rotatedId.Should().NotBeNull();
        var rotated = await fixture.ReadAsync(rotatedId!.Value);
        rotated.IsAutomatic.Should().BeTrue();
        rotated.ChannelId.Should().Be(ChannelB);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly List<SportarrDbContext> _contexts = new();

        public string Directory { get; }
        public string ConnectionString { get; }
        public SportarrDbContext Db { get; }
        public DvrRecordingService Service { get; }
        public ConfigService Config { get; }

        private Fixture(string directory, string connectionString, SportarrDbContext db,
            DvrRecordingService service, ConfigService config)
        {
            Directory = directory;
            ConnectionString = connectionString;
            Db = db;
            Service = service;
            Config = config;
            _contexts.Add(db);
        }

        public Task<int> CountRowsAsync() => Db.DvrRecordings.CountAsync();

        public async Task<DvrRecording> ReadAsync(int id)
        {
            var row = await Db.DvrRecordings.AsNoTracking().SingleAsync(r => r.Id == id);
            return row;
        }

        public async Task<DvrRecording> LoadTrackedAsync(int id)
            => await Db.DvrRecordings.SingleAsync(r => r.Id == id);

        public async Task<int> AddScheduledAsync(int channelId = ChannelA,
            bool isAutomatic = false,
            DvrRecordingStatus status = DvrRecordingStatus.Scheduled,
            string? outputPath = null)
        {
            var begin = DateTime.UtcNow.AddMinutes(-30);
            var recording = new DvrRecording
            {
                ChannelId = channelId,
                EventId = EventId,
                Title = $"Window {EventId}",
                Status = status,
                Method = DvrRecordingMethod.Live,
                ScheduledStart = begin,
                ScheduledEnd = begin.AddHours(2),
                PostPadding = 0,
                OutputPath = outputPath,
                IsAutomatic = isAutomatic,
                Created = DateTime.UtcNow,
            };
            Db.DvrRecordings.Add(recording);
            await Db.SaveChangesAsync();
            return recording.Id;
        }

        public async Task<int> AddScheduledCatchupAsync(bool isAutomatic = false)
        {
            var recording = new DvrRecording
            {
                ChannelId = ChannelA,
                EventId = EventId,
                Title = $"Catchup {EventId}",
                Status = DvrRecordingStatus.Scheduled,
                Method = DvrRecordingMethod.Catchup,
                // Due for the next tick: the end is in the past and the
                // ready grace (15 minutes by default) has passed.
                ScheduledStart = DateTime.UtcNow.AddHours(-3),
                ScheduledEnd = DateTime.UtcNow.AddHours(-1),
                PostPadding = 0,
                IsAutomatic = isAutomatic,
                Created = DateTime.UtcNow,
            };
            Db.DvrRecordings.Add(recording);
            await Db.SaveChangesAsync();
            return recording.Id;
        }

        public static async Task<Fixture> CreateAsync(Action<League>? configureLeague = null, DateTime? eventDate = null)
        {
            var directory = Path.Combine(Path.GetTempPath(), $"dvr-acq-window-{Guid.NewGuid():N}");
            System.IO.Directory.CreateDirectory(directory);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sportarr:DataPath"] = directory,
            }).Build();
            var config = new ConfigService(configuration, NullLogger<ConfigService>.Instance);
            var settings = await config.GetConfigAsync();
            settings.DvrConflictPolicy = "Refuse";
            settings.DvrMaxConcurrentRecordings = 0;
            settings.SkipFreeSpaceCheck = true;
            await config.SaveConfigAsync(settings);

            var connectionString = $"Data Source={Path.Combine(directory, "test.db")};Default Timeout=30;Pooling=False";
            var league = new League { Id = 1, Name = "Window Fixture", Sport = "Motorsport", ExternalId = "lg-000001" };
            configureLeague?.Invoke(league);
            await using (var seed = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
                .UseSqlite(connectionString).Options))
            {
                await seed.Database.EnsureCreatedAsync();
                seed.Leagues.Add(league);
                seed.Events.Add(new Event
                {
                    Id = EventId,
                    LeagueId = league.Id,
                    Title = "Window Fixture Event",
                    Sport = "Motorsport",
                    ExternalId = "ev-000001",
                    EventDate = eventDate ?? DateTime.UtcNow.AddHours(1),
                });
                seed.IptvSources.Add(new IptvSource { Id = 1, Name = "Fixture", Url = "https://iptv.invalid/list", MaxStreams = 5 });
                seed.IptvChannels.AddRange(
                    new IptvChannel { Id = ChannelA, SourceId = 1, Name = "Fixture Channel A", StreamUrl = "https://iptv.invalid/stream" },
                    new IptvChannel { Id = ChannelB, SourceId = 1, Name = "Fixture Channel B", StreamUrl = "https://iptv.invalid/backup" });
                await seed.SaveChangesAsync();
            }

            var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
                .UseSqlite(connectionString).Options);
            var recorder = new FFmpegRecorderService(NullLogger<FFmpegRecorderService>.Instance, config, null!);
            var service = new DvrRecordingService(NullLogger<DvrRecordingService>.Instance, db,
                recorder, null!, config, null!, null!, null!, null!, null!, new DvrEarlyFinishGuard());
            return new Fixture(directory, connectionString, db, service, config);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var context in _contexts)
                await context.DisposeAsync();
            System.IO.Directory.Delete(Directory, recursive: true);
        }
    }
}

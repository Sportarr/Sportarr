using System.Collections.Concurrent;
using System.Reflection;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue #408. A live capture ended with ffmpeg exit 1 and
/// "av_interleaved_write_frame(): Invalid data found when processing input"
/// three times during one game. The remux step already skips corrupt data.
/// The live capture now uses the same input flags.
/// </summary>
public class DvrLiveCaptureErrorToleranceTests : IDisposable
{
    private const string StreamUrl = "http://127.0.0.1:1867/proxy/stream/42";
    private const string OutputPath = "/data/dvr/.Ohio State vs USC.ts";
    private const string ToleranceFlags = "-fflags +genpts+discardcorrupt -err_detect ignore_err";

    private readonly string _dataPath = Path.Combine(Path.GetTempPath(), $"dvr-live-args-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dataPath)) Directory.Delete(_dataPath, recursive: true);
    }

    private async Task<string> BuildLiveCommandAsync(string? extraInputArgs)
    {
        var config = new ConfigService(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Sportarr:DataPath"] = _dataPath }).Build(),
            NullLogger<ConfigService>.Instance);
        var recorder = new FFmpegRecorderService(NullLogger<FFmpegRecorderService>.Instance, config, null!);
        var method = typeof(FFmpegRecorderService).GetMethod(
            "BuildFFmpegArgumentsFromConfigAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        // An empty ffmpeg path skips the version probe, so the test starts no process.
        return await (Task<string>)method.Invoke(recorder,
            new object?[] { "", StreamUrl, OutputPath, null, extraInputArgs, false })!;
    }

    [Fact]
    public async Task ALiveCaptureSkipsCorruptPackets()
    {
        var command = await BuildLiveCommandAsync(extraInputArgs: null);

        command.Should().Contain(ToleranceFlags + " -i \"" + StreamUrl + "\"",
            "one bad packet must not end the capture");
    }

    [Fact]
    public void TheSecondLiveBuilderCarriesTheToleranceFlagsOnTheLiveCommand()
    {
        // Direct call, no reflection: the profile-based builder is public,
        // and this test must not depend on a method being found.
        var config = new ConfigService(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Sportarr:DataPath"] = _dataPath }).Build(),
            NullLogger<ConfigService>.Instance);
        var recorder = new FFmpegRecorderService(NullLogger<FFmpegRecorderService>.Instance, config, null!);

        var command = recorder.BuildFFmpegArguments(StreamUrl, OutputPath, null, null);

        command.Should().Contain(ToleranceFlags + " -i \"" + StreamUrl + "\"");
    }

    [Fact]
    public async Task TheDefaultCommandIsExactlyThePreFixCommandWithTheToleranceFlagsInserted()
    {
        var command = await BuildLiveCommandAsync(extraInputArgs: null);

        command.Should().Be(
            "-y -hide_banner -loglevel warning -user_agent \"VLC/3.0.18 LibVLC/3.0.18\" " +
            "-reconnect 1 -reconnect_streamed 1 -reconnect_delay_max 5 " +
            "-fflags +genpts+discardcorrupt -err_detect ignore_err " +
            "-i \"http://127.0.0.1:1867/proxy/stream/42\" -c:v copy -c:a copy \"/data/dvr/.Ohio State vs USC.ts\"");
    }

    [Fact]
    public async Task SourceInputArgsStillReachTheCommand()
    {
        var command = await BuildLiveCommandAsync("-analyzeduration 5000000 -probesize 5000000");

        command.Should().Contain(ToleranceFlags + " -analyzeduration 5000000 -probesize 5000000 -i \"" + StreamUrl + "\"");
    }

    [Fact]
    public async Task ASourceThatSetsOnlyErrDetectStillGainsFflags()
    {
        var command = await BuildLiveCommandAsync("-err_detect pass");

        CountOf(command, "-fflags").Should().Be(1);
        CountOf(command, "-err_detect").Should().Be(1);
        command.Should().Contain("-fflags +genpts+discardcorrupt -err_detect pass -i \"" + StreamUrl + "\"");
    }

    [Fact]
    public async Task ASourceFflagsValueIsKeptAndTheOtherFlagIsStillAdded()
    {
        var command = await BuildLiveCommandAsync("-fflags +nobuffer");

        CountOf(command, "-fflags").Should().Be(1);
        CountOf(command, "-err_detect").Should().Be(1);
        command.Should().Contain("-err_detect ignore_err -fflags +nobuffer -i \"" + StreamUrl + "\"");
    }

    // Dedup pin, not a flags-fix pin: the base code already dedupes.
    [Fact]
    public async Task ASourceThatSetsTheWorkaroundStringUnchangedIsNotDuplicated()
    {
        var command = await BuildLiveCommandAsync("-fflags +genpts+discardcorrupt -err_detect ignore_err");

        CountOf(command, "-fflags").Should().Be(1);
        CountOf(command, "-err_detect").Should().Be(1);
        command.Should().Contain(ToleranceFlags + " -i \"" + StreamUrl + "\"");
    }

    [Fact]
    public async Task ACompletedEarlyExitIsReportedWithTheExitCodeAndTheRowIsCompleted()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"dvr-warning-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(directory);
        var connection = new SqliteConnection("Data Source=:memory:");
        ILoggerFactory? loggerFactory = null;
        CapturedLogs? captured = null;
        SportarrDbContext? db = null;
        try
        {
            await connection.OpenAsync();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sportarr:DataPath"] = directory,
                ["SportarrApi:BaseUrl"] = "https://metadata.invalid/api/v2/json"
            }).Build();
            var config = new ConfigService(configuration, NullLogger<ConfigService>.Instance);
            db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();

            var league = new League { Id = 1, Name = "Fixture League", Sport = "Football" };
            var evt = new Event
            {
                Id = 1, LeagueId = league.Id, League = league, Title = "Fixture", Sport = "Football",
                EventDate = new DateTime(2026, 11, 24, 17, 0, 0, DateTimeKind.Utc),
                SeasonNumber = 2026, EpisodeNumber = 8
            };
            var source = new IptvSource { Id = 1, Name = "Fixture", Url = "https://iptv.invalid/list" };
            var channel = new IptvChannel
            {
                Id = 1, SourceId = source.Id, Source = source, Name = "Fixture FHD", StreamUrl = "https://iptv.invalid/stream"
            };
            var filePath = Path.Combine(directory, "Fixture - HDTV-1080p.DVR.ts");
            await File.WriteAllBytesAsync(filePath, new byte[2 * 1024 * 1024]);
            var recording = new DvrRecording
            {
                // A unique id keeps this row apart from the static finish-request
                // state other tests share with this service.
                Id = 44001, EventId = evt.Id, Event = evt, ChannelId = channel.Id, Channel = channel,
                Title = "Fixture", Status = DvrRecordingStatus.Recording,
                ScheduledStart = DateTime.UtcNow.AddHours(-4),
                ScheduledEnd = DateTime.UtcNow.AddMinutes(10),
                PostPadding = 0, Quality = "HDTV-1080p", OutputPath = filePath,
                Method = DvrRecordingMethod.Live
            };
            db.DvrRecordings.Add(recording);
            db.MediaManagementSettings.Add(new MediaManagementSettings
            {
                Id = 1, RenameEvents = true, StandardFileFormat = "{Event Title} - {Quality Full}",
                CreateLeagueFolders = false, CreateSeasonFolders = false, CreateEventFolders = false
            });
            await db.SaveChangesAsync();

            captured = new CapturedLogs();
            loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(captured));
            var logger = loggerFactory.CreateLogger<DvrRecordingService>();
            var cache = new MemoryCache(new MemoryCacheOptions());
            var api = new SportarrApiClient(Mock.Of<IHttpClientFactory>().CreateClient("metadata"), NullLogger<SportarrApiClient>.Instance, configuration, config, cache);
            var recorder = new FFmpegRecorderService(NullLogger<FFmpegRecorderService>.Instance, config, null!);
            var service = new DvrRecordingService(
                logger,
                db,
                recorder,
                null!,
                config,
                new FileNamingService(NullLogger<FileNamingService>.Instance),
                new DiskSpaceService(NullLogger<DiskSpaceService>.Instance),
                null!,
                api,
                new EpisodeNumberResolver(db, api, NullLogger<EpisodeNumberResolver>.Instance),
                new DvrEarlyFinishGuard());

            await service.HandleRecorderExitAsync(recording.Id, 1, "stream ended");

            db.ChangeTracker.Clear();
            var row = await db.DvrRecordings.SingleAsync(r => r.Id == recording.Id);
            row.Status.Should().Be(DvrRecordingStatus.Completed);
            captured.Messages.Should().Contain(e => e.Level == LogLevel.Warning
                && e.Message.Contains("exited with code 1 before the end of its window"));
        }
        finally
        {
            loggerFactory?.Dispose();
            if (db != null) await db.DisposeAsync();
            await connection.DisposeAsync();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public void AnErrorExitInTheEarlyEndGraceIsFlagged(int exitCode, bool flagged)
    {
        var windowEnd = new DateTime(2026, 11, 1, 3, 32, 0, DateTimeKind.Utc);
        var exitAt = new DateTime(2026, 11, 1, 2, 54, 0, DateTimeKind.Utc);

        DvrRecordingService.EarlyEndMayHideAFailure(exitCode, exitAt, windowEnd).Should().Be(flagged);
    }

    [Fact]
    public void AnErrorExitAtTheEndOfTheWindowIsNotFlagged()
    {
        var windowEnd = new DateTime(2026, 11, 1, 3, 32, 0, DateTimeKind.Utc);

        DvrRecordingService.EarlyEndMayHideAFailure(1, windowEnd.AddSeconds(-10), windowEnd).Should().BeFalse();
    }

    private sealed class CapturedLogs : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Capture(Messages);
        public void Dispose() { }

        private sealed class Capture(ConcurrentQueue<(LogLevel Level, string Message)> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => messages.Enqueue((logLevel, formatter(state, exception)));
        }
    }

    private static int CountOf(string text, string token)
        => text.Split(' ').Count(part => part == token);
}

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using FluentAssertions;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

[Collection(DvrChoiceStateCollection.Name)]
public class DvrHiddenCaptureFinalizeTests
{
    [Fact]
    public async Task FinalizeKeepsARemuxedCaptureHidden()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using var fixture = await HiddenFixture.CreateAsync(remuxSucceeds: true);
        var path = Path.Combine(fixture.Directory, ".Fixture - HDTV-1080p.DVR.ts");
        await File.WriteAllTextAsync(path, "recording");

        var result = await fixture.Service.FinalizeCapturePathAsync(path);

        var expected = Path.Combine(fixture.Directory, ".Fixture - HDTV-1080p.DVR.mkv");
        result.Should().Be(expected);
        File.Exists(expected).Should().BeTrue("the remuxed capture stays hidden");
        File.Exists(path).Should().BeFalse("the .ts is replaced by the remux");
    }

    [Fact]
    public async Task FinalizeLeavesAHiddenMkvAlone()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using var fixture = await HiddenFixture.CreateAsync(remuxSucceeds: true);
        var path = Path.Combine(fixture.Directory, ".Fixture - HDTV-1080p.DVR.mkv");
        await File.WriteAllTextAsync(path, "recording");

        var result = await fixture.Service.FinalizeCapturePathAsync(path);

        result.Should().Be(path);
        File.Exists(path).Should().BeTrue();
    }

    [Fact]
    public async Task FinalizeKeepsTheCaptureHiddenWhenTheRemuxFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using var fixture = await HiddenFixture.CreateAsync(remuxSucceeds: false);
        var path = Path.Combine(fixture.Directory, ".Fixture - HDTV-1080p.DVR.ts");
        await File.WriteAllTextAsync(path, "recording");

        var result = await fixture.Service.FinalizeCapturePathAsync(path);

        result.Should().Be(path);
        File.Exists(path).Should().BeTrue();
    }

    [Fact]
    public async Task RenameRevealsACaptureItDoesNotMove()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using var fixture = await HiddenFixture.CreateAsync(remuxSucceeds: true);
        var path = Path.Combine(fixture.Directory, ".Fixture - HDTV-1080p.DVR.mkv");
        await File.WriteAllTextAsync(path, "recording");
        fixture.Recording.OutputPath = path;
        fixture.Recording.ImportMode = "move";
        await fixture.Db.SaveChangesAsync();

        await fixture.Service.RenameCompletedOutputAsync(fixture.Recording);

        var expected = Path.Combine(fixture.Directory, "Fixture - HDTV-1080p.DVR.mkv");
        fixture.Recording.OutputPath.Should().Be(expected);
        File.Exists(expected).Should().BeTrue();
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task RenameMovesAHiddenCaptureStraightToItsDetectedQualityName()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using var fixture = await HiddenFixture.CreateAsync(remuxSucceeds: true);
        var path = Path.Combine(fixture.Directory, ".Fixture - HDTV-1080p.DVR.mkv");
        await File.WriteAllTextAsync(path, "recording");
        fixture.Recording.OutputPath = path;
        fixture.Recording.Quality = "HDTV-720p";
        await fixture.Db.SaveChangesAsync();

        await fixture.Service.RenameCompletedOutputAsync(fixture.Recording);

        var expected = Path.Combine(fixture.Directory, "Fixture - HDTV-720p.DVR.mkv");
        fixture.Recording.OutputPath.Should().Be(expected);
        (await fixture.Db.DvrRecordings.SingleAsync()).OutputPath.Should().Be(expected);
        File.Exists(path).Should().BeFalse("the hidden capture is renamed, not revealed");
        File.Exists(Path.Combine(fixture.Directory, ".Fixture - HDTV-720p.DVR.mkv")).Should().BeFalse(
            "the move goes straight to the visible detected-quality name");
    }

    private sealed class HiddenFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly MemoryCache _cache;
        private readonly HttpClient _http;
        public string Directory { get; }
        public SportarrDbContext Db { get; }
        public DvrRecording Recording { get; }
        public DvrRecordingService Service { get; }

        private HiddenFixture(
            string directory,
            SqliteConnection connection,
            MemoryCache cache,
            HttpClient http,
            SportarrDbContext db,
            DvrRecording recording,
            DvrRecordingService service)
        {
            Directory = directory;
            _connection = connection;
            _cache = cache;
            _http = http;
            Db = db;
            Recording = recording;
            Service = service;
        }

        public static async Task<HiddenFixture> CreateAsync(bool remuxSucceeds)
        {
            var directory = Path.Combine(Path.GetTempPath(), $"dvr-hidden-capture-{Guid.NewGuid():N}");
            System.IO.Directory.CreateDirectory(directory);
            var script = Path.Combine(directory, "ffmpeg-fake.sh");
            await File.WriteAllTextAsync(script, remuxSucceeds
                ? "#!/bin/sh\n" +
                  "in=\"\"\n" +
                  "prev=\"\"\n" +
                  "last=\"\"\n" +
                  "for arg in \"$@\"; do\n" +
                  "  if [ \"$prev\" = \"-i\" ]; then in=\"$arg\"; fi\n" +
                  "  prev=\"$arg\"\n" +
                  "  last=\"$arg\"\n" +
                  "done\n" +
                  "cp \"$in\" \"$last\"\n"
                : "#!/bin/sh\nexit 1\n");
            File.SetUnixFileMode(script,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sportarr:DataPath"] = directory,
                ["SportarrApi:BaseUrl"] = "https://metadata.invalid/api/v2/json"
            }).Build();
            var config = new ConfigService(configuration, NullLogger<ConfigService>.Instance);
            var appConfig = await config.GetConfigAsync();
            appConfig.DvrRecordingPath = directory;
            appConfig.DvrContainer = "mkv";
            appConfig.DvrFfmpegPath = script;
            await config.SaveConfigAsync(appConfig);

            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();

            var league = new League { Id = 1, Name = "Fixture League", Sport = "Football" };
            var evt = new Event
            {
                Id = 1,
                LeagueId = league.Id,
                League = league,
                Title = "Fixture",
                Sport = "Football",
                EventDate = new DateTime(2026, 9, 14, 17, 0, 0, DateTimeKind.Utc),
                SeasonNumber = 2026,
                EpisodeNumber = 8
            };
            var source = new IptvSource { Id = 1, Name = "Fixture", Url = "https://iptv.invalid/list" };
            var channel = new IptvChannel
            {
                Id = 1,
                SourceId = source.Id,
                Source = source,
                Name = "Fixture FHD",
                StreamUrl = "https://iptv.invalid/stream"
            };
            var recording = new DvrRecording
            {
                Id = 1,
                EventId = evt.Id,
                Event = evt,
                ChannelId = channel.Id,
                Channel = channel,
                Title = evt.Title,
                Status = DvrRecordingStatus.Completed,
                ScheduledStart = evt.EventDate,
                ScheduledEnd = evt.EventDate.AddHours(3),
                Quality = "HDTV-1080p"
            };
            db.DvrRecordings.Add(recording);
            db.MediaManagementSettings.Add(new MediaManagementSettings
            {
                Id = 1,
                RenameEvents = true,
                StandardFileFormat = "{Event Title} - {Quality Full}",
                CreateLeagueFolders = false,
                CreateSeasonFolders = false,
                CreateEventFolders = false
            });
            await db.SaveChangesAsync();

            var http = new HttpClient();
            var cache = new MemoryCache(new MemoryCacheOptions());
            var api = new SportarrApiClient(
                http,
                NullLogger<SportarrApiClient>.Instance,
                configuration,
                config,
                cache);
            var recorder = new FFmpegRecorderService(NullLogger<FFmpegRecorderService>.Instance, config, null!);
            var service = new DvrRecordingService(
                NullLogger<DvrRecordingService>.Instance,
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

            return new HiddenFixture(directory, connection, cache, http, db, recording, service);
        }

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            _cache.Dispose();
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
            System.IO.Directory.Delete(Directory, recursive: true);
        }
    }
}

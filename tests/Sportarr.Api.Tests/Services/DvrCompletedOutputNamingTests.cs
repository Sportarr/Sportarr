using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using FluentAssertions;
using Moq;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

[Collection(DvrChoiceStateCollection.Name)]
public class DvrCompletedOutputNamingTests
{
    [Fact]
    public async Task FallbackRecordingKeepsPartAndImportMode()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var failed = fixture.Recording;
        failed.Status = DvrRecordingStatus.Failed;
        failed.PartName = "Main Card";
        failed.ImportMode = "move";
        failed.ScheduledStart = DateTime.UtcNow.AddHours(1);
        failed.ScheduledEnd = failed.ScheduledStart.AddHours(3);
        var backup = new IptvChannel
        {
            Id = 2,
            SourceId = failed.Channel!.SourceId,
            Name = "Backup",
            StreamUrl = "https://iptv.invalid/backup"
        };
        fixture.Db.IptvChannels.Add(backup);
        failed.FallbackChannelIds = "[2]";
        await fixture.Db.SaveChangesAsync();

        var rotatedId = await fixture.Service.TryRescheduleOnFallbackAsync(failed, "stream failed");

        rotatedId.Should().NotBeNull();
        var rotated = await fixture.Db.DvrRecordings.SingleAsync(recording => recording.Id == rotatedId);
        rotated.PartName.Should().Be("Main Card");
        rotated.ImportMode.Should().Be("move");
    }

    [Fact]
    public async Task RetryKeepsAUsableFailedCaptureUntilTheUserMovesIt()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var savedPath = fixture.CreateRecordingFile("failed-capture.ts");
        fixture.Recording.Status = DvrRecordingStatus.Failed;
        fixture.Recording.OutputPath = savedPath;
        await fixture.Db.SaveChangesAsync();

        var result = await fixture.Service.StartRecordingAsync(fixture.Recording.Id);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("saved capture");
        fixture.Recording.OutputPath.Should().Be(savedPath);
        File.Exists(savedPath).Should().BeTrue();
    }

    [Fact]
    public async Task CompletedImportUsesProbedQualityInFileAndDatabasePaths()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using var fixture = await NamingFixture.CreateAsync();
        var originalPath = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.mp4");
        fixture.Recording.OutputPath = originalPath;
        fixture.Recording.Method = DvrRecordingMethod.Catchup;
        await fixture.Db.SaveChangesAsync();
        var ffprobePath = await InstallFakeFfprobeReporting720pAsync();

        try
        {
            var imported = await fixture.CreateEventDvrService().ImportCompletedRecordingAsync(fixture.Recording.Id);

            var expectedPath = Path.Combine(fixture.Directory, "Fixture - HDTV-720p.DVR.mp4");
            imported.Should().BeTrue();
            File.Exists(originalPath).Should().BeFalse();
            File.Exists(expectedPath).Should().BeTrue();
            var recording = await fixture.Db.DvrRecordings.SingleAsync();
            recording.Quality.Should().Be("HDTV-720p");
            recording.OutputPath.Should().Be(expectedPath);
            recording.Status.Should().Be(DvrRecordingStatus.Imported);
            (await fixture.Db.EventFiles.SingleAsync()).FilePath.Should().Be(expectedPath);
            (await fixture.Db.Events.SingleAsync()).FilePath.Should().Be(expectedPath);
        }
        finally
        {
            File.Delete(ffprobePath);
        }
    }

    [Fact]
    public async Task CompletedImportScoresTheRecordingAgainstTheProfilesCustomFormats()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using var fixture = await NamingFixture.CreateAsync();
        var format = new CustomFormat { Name = "720p", Specifications = new List<FormatSpecification>
        {
            new() { Name = "Title", Implementation = "ReleaseTitleSpecification", Required = true,
                Fields = new Dictionary<string, object> { { "value", "720p" } } },
        } };
        fixture.Db.CustomFormats.Add(format);
        await fixture.Db.SaveChangesAsync();
        var profile = new QualityProfile { Name = "DVR fixture" };
        profile.FormatItems.Add(new ProfileFormatItem { FormatId = format.Id, Score = 25 });
        fixture.Db.QualityProfiles.Add(profile);
        await fixture.Db.SaveChangesAsync();
        fixture.Recording.Event!.League!.QualityProfileId = profile.Id;
        fixture.Recording.OutputPath = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.mp4");
        fixture.Recording.Method = DvrRecordingMethod.Catchup;
        await fixture.Db.SaveChangesAsync();
        var ffprobePath = await InstallFakeFfprobeReporting720pAsync();
        using var formatCache = new CustomFormatMatchCache(NullLogger<CustomFormatMatchCache>.Instance);
        var evaluator = new ReleaseEvaluator(NullLogger<ReleaseEvaluator>.Instance,
            new EventPartDetector(NullLogger<EventPartDetector>.Instance), formatCache);

        try
        {
            var imported = await fixture.CreateEventDvrService(evaluator).ImportCompletedRecordingAsync(fixture.Recording.Id);

            imported.Should().BeTrue();
            var recording = await fixture.Db.DvrRecordings.SingleAsync();
            recording.CustomFormatScore.Should().Be(25,
                "the probed 720p recording matches the profile's 720p custom format");
        }
        finally
        {
            File.Delete(ffprobePath);
        }
    }

    [Fact]
    public async Task CompletedImport_StoresTheProbedCodecsAndLanguages()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        fixture.Recording.OutputPath = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.ts");
        fixture.Recording.VideoCodec = "h264";
        fixture.Recording.AudioCodec = "aac";
        await fixture.Db.SaveChangesAsync();
        var inspector = new Moq.Mock<MediaFileInspector>(Moq.Mock.Of<Microsoft.Extensions.Logging.ILogger<MediaFileInspector>>());
        inspector.Setup(i => i.InspectAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, CancellationToken _) =>
                new MediaFileInspector(NullLogger<MediaFileInspector>.Instance).ParseProbeJson(FileMediaInfoTests.H264AacEnglishProbe, path));
        var parser = new MediaFileParser(NullLogger<MediaFileParser>.Instance, inspector.Object);

        var imported = await fixture.CreateEventDvrService(mediaParser: parser).ImportCompletedRecordingAsync(fixture.Recording.Id);

        imported.Should().BeTrue();
        var file = await fixture.Db.EventFiles.AsNoTracking().SingleAsync();
        file.Codec.Should().Be("h264", "a recording stores the codec of the recorder, as before");
        EventFileResponse.FromEventFile(file).Codec.Should().Be("H.264");
        file.AudioCodec.Should().Be("AAC");
        file.Languages.Should().Equal("English");
        file.MediaProbedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task RecordingImportedInPlaceTriggersTheDownloadNotification()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        // A recording with no import mode stays where the recorder wrote it.
        // The library import never runs, so the in-place branch must send
        // the OnDownload notification itself.
        fixture.Recording.Method = DvrRecordingMethod.Live;
        fixture.Recording.OutputPath = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.mkv");
        fixture.Db.Notifications.Add(new Notification
        {
            Name = "Download hook",
            Implementation = "Webhook",
            Enabled = true,
            ConfigJson = "{\"webhook\":\"http://example.com/hook\",\"onDownload\":true}"
        });
        await fixture.Db.SaveChangesAsync();

        var handler = new CountingHandler();
        using var httpClient = new HttpClient(handler);
        await using var notificationServices = new ServiceCollection()
            .AddScoped(_ => fixture.CreateDb())
            .AddSingleton(fixture.CreateConfigService())
            .BuildServiceProvider();
        var notifications = new NotificationService(
            notificationServices,
            NullLogger<NotificationService>.Instance,
            httpClient,
            new FixedHttpClientFactory(httpClient));

        var imported = await fixture.CreateEventDvrService(notificationService: notifications)
            .ImportCompletedRecordingAsync(fixture.Recording.Id);

        imported.Should().BeTrue();
        handler.RequestCount.Should().Be(1, "the in-place import sends the OnDownload notification once");

        // The notification must carry the file path and the quality the issue names.
        using var payload = JsonDocument.Parse(handler.LastRequestBody);
        var root = payload.RootElement;
        root.GetProperty("eventType").GetString().Should().Be("Download");
        var episodeFile = root.GetProperty("episodeFile");
        episodeFile.GetProperty("path").GetString().Should().Be(fixture.Recording.OutputPath);
        episodeFile.GetProperty("relativePath").GetString().Should().Be("Fixture - HDTV-1080p.DVR.mkv");
        episodeFile.GetProperty("quality").GetString().Should().Be("HDTV-1080p");
    }

    private sealed class FixedHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public string LastRequestBody { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            LastRequestBody = request.Content == null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    /// <summary>
    /// Puts an ffprobe next to the test assembly that reports a 1280x720 h264
    /// file with stereo AAC; the caller deletes it.
    /// </summary>
    private static async Task<string> InstallFakeFfprobeReporting720pAsync()
    {
        var ffprobePath = Path.Combine(AppContext.BaseDirectory, "ffprobe");
        File.Exists(ffprobePath).Should().BeFalse("the test must not replace a real ffprobe binary");
        await File.WriteAllTextAsync(ffprobePath,
            "#!/bin/sh\n" +
            "printf '%s\\n' '{\"streams\":[{\"codec_type\":\"video\",\"codec_name\":\"h264\",\"width\":1280,\"height\":720,\"avg_frame_rate\":\"60/1\"},{\"codec_type\":\"audio\",\"codec_name\":\"aac\",\"channels\":2}],\"format\":{\"format_name\":\"mov,mp4\"}}'\n");
        File.SetUnixFileMode(ffprobePath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return ffprobePath;
    }

    // Issue #409: with Rename Events off, a DVR name had no SxxEyy. Jellyfin
    // then grouped two sessions of one day as two versions of one episode.
    private static string EventOutputFileName(
        NamingFixture fixture, MediaManagementSettings settings, string title, DateTime start, int episode, string? partName = null)
    {
        var evt = new Event
        {
            Title = title, Sport = "Motorsport", EventDate = start, SeasonNumber = 2026, EpisodeNumber = episode,
            League = new League { Name = "SBK", Sport = "Motorsport" }
        };
        var recording = new DvrRecording { Title = title, ScheduledStart = start, Quality = "HDTV-1080p", PartName = partName };
        var method = typeof(DvrRecordingService).GetMethod(
            "BuildEventOutputFileName", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        return (string)method.Invoke(fixture.Service, new object?[] { recording, evt, settings, "mkv", episode })!;
    }

    [Fact]
    public async Task WithRenamingOffSameDaySessionsGetTheirOwnEpisodeTag()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var settings = new MediaManagementSettings { RenameEvents = false };

        var superpole = EventOutputFileName(fixture, settings,
            "Pirelli Spanish Round Superpole - Race", new DateTime(2026, 10, 18, 9, 10, 0, DateTimeKind.Utc), 2);
        var race2 = EventOutputFileName(fixture, settings,
            "Pirelli Spanish Round - Race 2", new DateTime(2026, 10, 18, 13, 30, 0, DateTimeKind.Utc), 3);

        superpole.Should().Be("Pirelli Spanish Round Superpole - Race - S2026E02 [2026-10-18_0910].mkv");
        race2.Should().Be("Pirelli Spanish Round - Race 2 - S2026E03 [2026-10-18_1330].mkv");
    }

    [Fact]
    public async Task WithRenamingOffThePartFollowsTheEpisodeTag()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var settings = new MediaManagementSettings { RenameEvents = false };

        EventOutputFileName(fixture, settings, "UFC 320 Ankalaev vs Pereira 2",
                new DateTime(2026, 10, 4, 22, 0, 0, DateTimeKind.Utc), 31, partName: "Main Card")
            .Should().Be("UFC 320 Ankalaev vs Pereira 2 - S2026E31 - Main Card [2026-10-04_2200].mkv");
    }

    [Fact]
    public async Task WithRenamingOnTheStandardFormatStillDecides()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var settings = new MediaManagementSettings
        {
            RenameEvents = true,
            StandardFileFormat = "{Series} - {Season}{Episode}{Part} - {Event Title} - {Quality Full}"
        };

        EventOutputFileName(fixture, settings,
                "Pirelli Spanish Round - Race 2", new DateTime(2026, 10, 18, 13, 30, 0, DateTimeKind.Utc), 3)
            .Should().Be("SBK - S2026E03 - Pirelli Spanish Round - Race 2 - HDTV-1080p.DVR.mkv");
    }

    [Fact]
    public async Task RenamesDirectRecordingWithDetectedQualityAndFinalExtension()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var originalPath = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.mp4");
        fixture.Recording.OutputPath = originalPath;
        fixture.Recording.Quality = "HDTV-720p";
        await fixture.Db.SaveChangesAsync();

        await fixture.Service.RenameCompletedOutputAsync(fixture.Recording);

        var expectedPath = Path.Combine(fixture.Directory, "Fixture - HDTV-720p.DVR.mp4");
        File.Exists(originalPath).Should().BeFalse();
        File.Exists(expectedPath).Should().BeTrue();
        fixture.Recording.OutputPath.Should().Be(expectedPath);
        (await fixture.Db.DvrRecordings.SingleAsync()).OutputPath.Should().Be(expectedPath);
    }

    [Fact]
    public async Task UsesAFreeNameWhenDetectedQualityNameAlreadyExists()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var originalPath = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.mp4");
        fixture.CreateRecordingFile("Fixture - HDTV-720p.DVR.mp4");
        fixture.Recording.OutputPath = originalPath;
        fixture.Recording.Quality = "HDTV-720p";
        await fixture.Db.SaveChangesAsync();

        await fixture.Service.RenameCompletedOutputAsync(fixture.Recording);

        var expectedPath = Path.Combine(fixture.Directory, "Fixture - HDTV-720p.DVR (2).mp4");
        File.Exists(originalPath).Should().BeFalse();
        File.Exists(expectedPath).Should().BeTrue();
        fixture.Recording.OutputPath.Should().Be(expectedPath);
    }

    [Fact]
    public async Task KeepsCompletedRecordingInItsExistingDirectory()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var existingDirectory = Path.Combine(fixture.Directory, "existing-location");
        System.IO.Directory.CreateDirectory(existingDirectory);
        var originalPath = Path.Combine(existingDirectory, "Fixture - HDTV-1080p.DVR.mp4");
        await File.WriteAllTextAsync(originalPath, "recording");
        fixture.Recording.OutputPath = originalPath;
        fixture.Recording.Quality = "HDTV-720p";
        await fixture.Db.SaveChangesAsync();

        await fixture.Service.RenameCompletedOutputAsync(fixture.Recording);

        var expectedPath = Path.Combine(existingDirectory, "Fixture - HDTV-720p.DVR.mp4");
        File.Exists(expectedPath).Should().BeTrue();
        fixture.Recording.OutputPath.Should().Be(expectedPath);
    }

    [Fact]
    public async Task UpdatesExistingEventPathsThatReferenceTheRenamedRecording()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var originalPath = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.mp4");
        fixture.Recording.OutputPath = originalPath;
        fixture.Recording.Quality = "HDTV-720p";
        await fixture.Db.SaveChangesAsync();
        await using (var writer = fixture.CreateDb())
        {
            var eventInfo = await writer.Events.SingleAsync();
            eventInfo.FilePath = originalPath;
            writer.EventFiles.Add(new EventFile
            {
                EventId = fixture.Recording.EventId!.Value,
                FilePath = originalPath,
                Quality = "HDTV-1080p"
            });
            await writer.SaveChangesAsync();
        }

        await fixture.Service.RenameCompletedOutputAsync(fixture.Recording);

        var expectedPath = Path.Combine(fixture.Directory, "Fixture - HDTV-720p.DVR.mp4");
        (await fixture.Db.EventFiles.SingleAsync()).FilePath.Should().Be(expectedPath);
        (await fixture.Db.Events.SingleAsync()).FilePath.Should().Be(expectedPath);
    }

    [Fact]
    public async Task KeepsOriginalFileWhenDetectedQualityRenameFails()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var originalPath = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.mp4");
        var blockedPath = Path.Combine(fixture.Directory, "Fixture - HDTV-720p.DVR.mp4");
        System.IO.Directory.CreateDirectory(blockedPath);
        fixture.Recording.OutputPath = originalPath;
        fixture.Recording.Quality = "HDTV-720p";
        await fixture.Db.SaveChangesAsync();

        await fixture.Service.RenameCompletedOutputAsync(fixture.Recording);

        File.Exists(originalPath).Should().BeTrue();
        fixture.Recording.OutputPath.Should().Be(originalPath);
        (await fixture.Db.DvrRecordings.SingleAsync()).OutputPath.Should().Be(originalPath);
    }

    [Theory]
    [InlineData("move")]
    [InlineData("copy")]
    [InlineData("hardlink")]
    public async Task LeavesLibraryImportModesForTheLibraryImporter(string importMode)
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var originalPath = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.mp4");
        fixture.Recording.OutputPath = originalPath;
        fixture.Recording.Quality = "HDTV-720p";
        fixture.Recording.ImportMode = importMode;
        await fixture.Db.SaveChangesAsync();

        await fixture.Service.RenameCompletedOutputAsync(fixture.Recording);

        File.Exists(originalPath).Should().BeTrue();
        fixture.Recording.OutputPath.Should().Be(originalPath);
    }

    [Fact]
    public async Task DirectFightNightPrelimsRecordingKeepsMainCardWanted()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var evt = fixture.Recording.Event!;
        evt.Title = "UFC Fight Night 999";
        evt.Sport = "Fighting";
        evt.League!.Name = "UFC";
        evt.League.Sport = "Fighting";
        fixture.Recording.PartName = "Prelims";
        fixture.Recording.OutputPath = fixture.CreateRecordingFile("UFC Fight Night 999 Prelims.mp4");
        await fixture.Db.SaveChangesAsync();

        var imported = await fixture.CreateEventDvrService()
            .ImportCompletedRecordingAsync(fixture.Recording.Id);

        imported.Should().BeTrue();
        fixture.Db.ChangeTracker.Clear();
        (await fixture.Db.EventFiles.SingleAsync()).PartNumber.Should().Be(1);
        (await fixture.Db.Events.SingleAsync()).HasFile.Should().BeFalse();
    }

    [Fact]
    public async Task ADirectImportMarksTheFileAsAnIptvRecording()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        fixture.Recording.OutputPath = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.mp4");
        await fixture.Db.SaveChangesAsync();

        var imported = await fixture.CreateEventDvrService()
            .ImportCompletedRecordingAsync(fixture.Recording.Id);

        imported.Should().BeTrue();
        fixture.Db.ChangeTracker.Clear();
        (await fixture.Db.EventFiles.SingleAsync()).IsIptvRecording.Should().BeTrue();
    }

    [Fact]
    public async Task CompletedRecordingAlreadyLinkedByPathSettlesWithoutAddingAnotherFile()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var path = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.mp4");
        fixture.Recording.OutputPath = path;
        fixture.Db.EventFiles.Add(new EventFile
        {
            EventId = fixture.Recording.EventId!.Value,
            FilePath = path,
            Quality = "HDTV-1080p",
            Exists = false
        });
        await fixture.Db.SaveChangesAsync();

        var imported = await fixture.CreateEventDvrService()
            .ImportCompletedRecordingAsync(fixture.Recording.Id);

        imported.Should().BeTrue();
        fixture.Db.ChangeTracker.Clear();
        (await fixture.Db.EventFiles.CountAsync()).Should().Be(1);
        (await fixture.Db.EventFiles.SingleAsync()).Exists.Should().BeTrue();
        (await fixture.Db.Events.SingleAsync()).HasFile.Should().BeTrue();
        (await fixture.Db.Events.SingleAsync()).FilePath.Should().Be(path);
        var recording = await fixture.Db.DvrRecordings.SingleAsync();
        recording.Status.Should().Be(DvrRecordingStatus.Imported);
        recording.ImportedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task BulkImportQueuesLateRecordingForManualChoiceWhenIndexerOwnsItsPart()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var recordingPath = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.mp4");
        var indexerPath = fixture.CreateRecordingFile("Fixture - WEBDL-1080p.mkv");
        fixture.Recording.OutputPath = recordingPath;
        fixture.Db.EventFiles.Add(new EventFile
        {
            EventId = fixture.Recording.EventId!.Value,
            FilePath = indexerPath,
            Quality = "WEBDL-1080p",
            Added = fixture.Recording.ScheduledEnd.AddMinutes(-1),
            Exists = true
        });
        await fixture.Db.SaveChangesAsync();

        var service = fixture.CreateEventDvrService();
        var imported = await service.ImportAllCompletedRecordingsAsync();
        (await service.ImportAllCompletedRecordingsAsync()).Should().Be(0);

        imported.Should().Be(0);
        File.Exists(recordingPath).Should().BeTrue();
        fixture.Db.ChangeTracker.Clear();
        (await fixture.Db.EventFiles.SingleAsync()).FilePath.Should().Be(indexerPath);
        (await fixture.Db.DvrRecordings.SingleAsync()).Status.Should().Be(DvrRecordingStatus.Completed);
        var pending = await fixture.Db.PendingImports.SingleAsync();
        pending.FilePath.Should().Be(recordingPath);
        pending.SuggestedEventId.Should().Be(fixture.Recording.EventId);
        pending.Status.Should().Be(PendingImportStatus.Pending);

        pending.Status = PendingImportStatus.Importing;
        await fixture.Db.SaveChangesAsync();
        (await service.ImportAllCompletedRecordingsAsync()).Should().Be(0);
        (await fixture.Db.PendingImports.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task BulkImportDoesNotQueueAnotherRecordingAsAnIndexerConflict()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var recordingPath = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.mp4");
        var heldPath = fixture.CreateRecordingFile("Fixture - HDTV-720p.DVR.ts");
        fixture.Recording.OutputPath = recordingPath;
        fixture.Db.EventFiles.Add(new EventFile
        {
            EventId = fixture.Recording.EventId!.Value,
            FilePath = heldPath,
            Quality = "HDTV-720p",
            Source = "IPTV",
            Exists = true
        });
        await fixture.Db.SaveChangesAsync();

        var service = fixture.CreateEventDvrService();
        (await service.ImportAllCompletedRecordingsAsync()).Should().Be(0);
        (await service.ImportAllCompletedRecordingsAsync()).Should().Be(0);
        (await fixture.Db.PendingImports.CountAsync()).Should().Be(0);
        File.Exists(recordingPath).Should().BeTrue();
        File.Exists(heldPath).Should().BeTrue();
    }

    [Fact]
    public async Task DirectImportDoesNotQueueAnotherRecordingAsAChoice()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var recordingPath = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.mp4");
        var heldPath = fixture.CreateRecordingFile("Fixture - HDTV-720p.DVR.ts");
        fixture.Recording.OutputPath = recordingPath;
        fixture.Db.EventFiles.Add(new EventFile
        {
            EventId = fixture.Recording.EventId!.Value,
            FilePath = heldPath,
            Quality = "HDTV-720p",
            Source = "IPTV",
            IsIptvRecording = true,
            Exists = true
        });
        await fixture.Db.SaveChangesAsync();

        (await fixture.CreateEventDvrService().ImportCompletedRecordingAsync(fixture.Recording.Id)).Should().BeFalse();
        (await fixture.Db.PendingImports.CountAsync()).Should().Be(0);
        (await fixture.Db.EventFiles.SingleAsync()).FilePath.Should().Be(heldPath);
    }

    [Fact]
    public async Task MissingIndexerFileKeepsItsRowAndQueuesTheRecordingForChoice()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var recordingPath = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.mp4");
        var missingPath = Path.Combine(fixture.Directory, "temporarily-unavailable.mkv");
        fixture.Recording.OutputPath = recordingPath;
        var missingFile = new EventFile
        {
            EventId = fixture.Recording.EventId!.Value,
            FilePath = missingPath,
            Quality = "WEBDL-1080p",
            Added = fixture.Recording.ScheduledEnd.AddMinutes(-1),
            Exists = false,
            MissingSince = DateTime.UtcNow
        };
        fixture.Db.EventFiles.Add(missingFile);
        await fixture.Db.SaveChangesAsync();

        var service = fixture.CreateEventDvrService();
        (await service.ImportCompletedRecordingAsync(fixture.Recording.Id)).Should().BeFalse();
        (await service.ImportAllCompletedRecordingsAsync()).Should().Be(0);
        fixture.Db.ChangeTracker.Clear();
        (await fixture.Db.EventFiles.SingleAsync()).FilePath.Should().Be(missingPath);
        (await fixture.Db.DvrRecordings.SingleAsync()).Status.Should().Be(DvrRecordingStatus.Completed);
        (await fixture.Db.DvrRecordings.SingleAsync()).ImportedAt.Should().BeNull();
        File.Exists(recordingPath).Should().BeTrue();
        var choice = await fixture.Db.PendingImports.SingleAsync();
        choice.DownloadId.Should().Be($"dvr-{fixture.Recording.Id}");
        choice.Status.Should().Be(PendingImportStatus.Pending);
        choice.ErrorMessage.Should().Contain("missing from disk");
    }

    [Fact]
    public async Task ExistingIndexerFileTakesPriorityOverAnOlderMissingRow()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var recordingPath = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.mp4");
        var livePath = fixture.CreateRecordingFile("Fixture - WEBDL-1080p.mkv");
        fixture.Recording.OutputPath = recordingPath;
        fixture.Db.EventFiles.AddRange(
            new EventFile
            {
                EventId = fixture.Recording.EventId!.Value,
                FilePath = Path.Combine(fixture.Directory, "missing.mkv"), Quality = "WEBDL-720p",
                Added = fixture.Recording.ScheduledEnd.AddMinutes(-10), Exists = false
            },
            new EventFile
            {
                EventId = fixture.Recording.EventId!.Value,
                FilePath = livePath, Quality = "WEBDL-1080p",
                Added = fixture.Recording.ScheduledEnd.AddMinutes(-5), Exists = true
            });
        await fixture.Db.SaveChangesAsync();

        (await fixture.CreateEventDvrService().ImportCompletedRecordingAsync(fixture.Recording.Id)).Should().BeFalse();
        var pending = await fixture.Db.PendingImports.SingleAsync();
        pending.ErrorMessage.Should().NotContain("missing from disk");
        pending.ErrorMessage.Should().Contain("WEBDL-1080p");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaterIndexerWithSourcePrecedenceSettlesRecordingWithoutRetry(bool markedAsExisting)
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var recordingPath = fixture.CreateRecordingFile("Fixture - HDTV-1080p.DVR.mp4");
        var livePath = fixture.CreateRecordingFile("Fixture - WEBDL-1080p.mkv");
        fixture.Recording.OutputPath = recordingPath;
        var configService = fixture.CreateConfigService();
        var config = await configService.GetConfigAsync();
        config.DvrReplaceRecordingsWithIndexerReleases = true;
        await configService.SaveConfigAsync(config);
        fixture.Db.EventFiles.Add(new EventFile
        {
            EventId = fixture.Recording.EventId!.Value,
            FilePath = livePath, Quality = "WEBDL-1080p",
            Added = fixture.Recording.ScheduledEnd.AddMinutes(5), Exists = markedAsExisting
        });
        await fixture.Db.SaveChangesAsync();

        var service = fixture.CreateEventDvrService();
        (await service.ImportCompletedRecordingAsync(fixture.Recording.Id)).Should().BeFalse();
        (await service.ImportAllCompletedRecordingsAsync()).Should().Be(0);
        (await fixture.Db.PendingImports.CountAsync()).Should().Be(0);
        (await fixture.Db.DvrRecordings.SingleAsync()).Status.Should().Be(DvrRecordingStatus.Ignored);
        (await fixture.Db.EventFiles.SingleAsync()).Exists.Should().BeTrue();
        File.Exists(recordingPath).Should().BeTrue();
    }

    [Fact]
    public async Task FailedCaptureIsKeptInRecoveryFolderOutsideTheLibraryScan()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var path = Path.Combine(fixture.Directory, ".Fixture - HDTV-1080p.DVR.ts");
        await File.WriteAllBytesAsync(path, new byte[2 * 1024 * 1024]);
        fixture.Recording.OutputPath = path;
        fixture.Recording.Status = DvrRecordingStatus.Recording;
        fixture.Recording.ScheduledStart = DateTime.UtcNow.AddMinutes(-10);
        fixture.Recording.ScheduledEnd = DateTime.UtcNow.AddHours(1);
        await fixture.Db.SaveChangesAsync();

        await fixture.Service.HandleRecorderExitAsync(fixture.Recording.Id, 1, "stream ended");

        fixture.Db.ChangeTracker.Clear();
        var recording = await fixture.Db.DvrRecordings.SingleAsync();
        recording.Status.Should().Be(DvrRecordingStatus.Failed);
        recording.OutputPath.Should().Contain(".sportarr-dvr-recovery");
        File.Exists(path).Should().BeFalse();
        File.Exists(recording.OutputPath).Should().BeTrue();
        Sportarr.Api.Helpers.LibraryPathFilter.IsExcluded(recording.OutputPath).Should().BeTrue();
    }

    [Fact]
    public async Task AStreamDropAfterAFinishRequestCompletesTheRecording()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var path = Path.Combine(fixture.Directory, ".Finish fixture - HDTV-1080p.DVR.ts");
        await File.WriteAllBytesAsync(path, new byte[2 * 1024 * 1024]);
        // The finish requests are static in the service. A unique id keeps
        // this row apart from the rows of other tests.
        fixture.Db.DvrRecordings.Add(new DvrRecording
        {
            Id = 44300, EventId = fixture.Recording.EventId, ChannelId = fixture.Recording.ChannelId,
            Title = "Finish fixture", Status = DvrRecordingStatus.Recording, Method = DvrRecordingMethod.Live,
            OutputPath = path, ScheduledStart = DateTime.UtcNow.AddMinutes(-10),
            ActualStart = DateTime.UtcNow.AddMinutes(-10), ScheduledEnd = DateTime.UtcNow.AddHours(1),
            PostPadding = 0, Quality = "HDTV-1080p"
        });
        await fixture.Db.SaveChangesAsync();
        Assert.Equal(DvrEndChangeOutcome.Changed, (await fixture.Service.FinishRecordingAsync(44300, 10, "test")).Outcome);

        await fixture.Service.HandleRecorderExitAsync(44300, 1, "stream ended");

        fixture.Db.ChangeTracker.Clear();
        var recording = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == 44300);
        recording.Status.Should().Be(DvrRecordingStatus.Completed);
        recording.OutputPath.Should().NotContain(".sportarr-dvr-recovery");
        File.Exists(recording.OutputPath).Should().BeTrue();
        (await fixture.Db.DvrRecordings.CountAsync()).Should().Be(2, "a completed recording does not rotate to a fallback");
    }

    private sealed class NamingFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly MemoryCache _cache;
        private readonly HttpClient _http;
        public string Directory { get; }
        public SportarrDbContext Db { get; }
        public DvrRecording Recording { get; }
        public DvrRecordingService Service { get; }

        private NamingFixture(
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

        public string CreateRecordingFile(string filename)
        {
            var path = Path.Combine(Directory, filename);
            File.WriteAllText(path, "recording");
            return path;
        }

        public SportarrDbContext CreateDb()
        {
            return new SportarrDbContext(
                new DbContextOptionsBuilder<SportarrDbContext>().UseSqlite(_connection).Options);
        }

        public EventDvrService CreateEventDvrService(ReleaseEvaluator? releaseEvaluator = null, MediaFileParser? mediaParser = null,
            NotificationService? notificationService = null)
        {
            return new EventDvrService(
                NullLogger<EventDvrService>.Instance,
                Db,
                Service,
                null!,
                null!,
                new FFmpegRecorderService(NullLogger<FFmpegRecorderService>.Instance, GetConfig(), null!),
                releaseEvaluator!,
                null!,
                null!,
                GetConfig(),
                null!,
                mediaParser,
                notificationService);
        }

        public ConfigService CreateConfigService() => GetConfig();

        private ConfigService GetConfig()
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sportarr:DataPath"] = Directory,
                ["SportarrApi:BaseUrl"] = "https://metadata.invalid/api/v2/json"
            }).Build();
            return new ConfigService(configuration, NullLogger<ConfigService>.Instance);
        }

        public static async Task<NamingFixture> CreateAsync()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"dvr-completed-name-{Guid.NewGuid():N}");
            System.IO.Directory.CreateDirectory(directory);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sportarr:DataPath"] = directory,
                ["SportarrApi:BaseUrl"] = "https://metadata.invalid/api/v2/json"
            }).Build();
            var config = new ConfigService(configuration, NullLogger<ConfigService>.Instance);
            var appConfig = await config.GetConfigAsync();
            appConfig.DvrRecordingPath = directory;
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

            return new NamingFixture(directory, connection, cache, http, db, recording, service);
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

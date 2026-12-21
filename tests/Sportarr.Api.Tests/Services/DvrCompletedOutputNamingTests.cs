using System.Net;
using System.Text.Json;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using FluentAssertions;
using Moq;
using Sportarr.Api.Data;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Validators;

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

    // Seeds the #499 rotation: a 2h 42m failed capture waits in the recovery folder while a 27-minute tail completes.
    private static async Task<(DvrRecording Longer, DvrRecording Tail)> SeedRotationPiecesAsync(NamingFixture fixture)
    {
        var scheduledEnd = new DateTime(2026, 12, 19, 19, 30, 0, DateTimeKind.Utc);
        fixture.Recording.Event!.EventDate = new DateTime(2026, 12, 19, 17, 30, 0, DateTimeKind.Utc);

        var tail = fixture.Recording;
        tail.ScheduledStart = new DateTime(2026, 12, 19, 16, 20, 0, DateTimeKind.Utc);
        tail.ScheduledEnd = scheduledEnd.AddMinutes(10);
        tail.ActualStart = new DateTime(2026, 12, 19, 19, 7, 56, DateTimeKind.Utc);
        tail.ActualEnd = new DateTime(2026, 12, 19, 19, 34, 51, DateTimeKind.Utc);
        tail.DurationSeconds = 1615;
        tail.Status = DvrRecordingStatus.Completed;
        tail.OutputPath = fixture.CreateRecordingFile("rotated-tail.ts");

        var recovery = Path.Combine(fixture.Directory, ".sportarr-dvr-recovery");
        System.IO.Directory.CreateDirectory(recovery);
        var longer = new DvrRecording
        {
            Id = 37,
            EventId = tail.EventId,
            ChannelId = tail.ChannelId,
            Title = tail.Title,
            Status = DvrRecordingStatus.Failed,
            ScheduledStart = tail.ScheduledStart,
            ScheduledEnd = scheduledEnd,
            ActualStart = new DateTime(2026, 12, 19, 16, 25, 32, DateTimeKind.Utc),
            ActualEnd = new DateTime(2026, 12, 19, 19, 7, 46, DateTimeKind.Utc),
            ErrorMessage = "Recorder exited unexpectedly (code 0)",
            Quality = "HDTV-1080p",
            OutputPath = Path.Combine(recovery, "37-long-piece.ts"),
        };
        await File.WriteAllBytesAsync(longer.OutputPath, new byte[2 * 1024 * 1024]);
        fixture.Db.DvrRecordings.Add(longer);
        await fixture.Db.SaveChangesAsync();
        return (longer, tail);
    }

    [Fact]
    public async Task LongerFailedPieceIsImportedInsteadOfTheShortRotatedTail()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var (longer, tail) = await SeedRotationPiecesAsync(fixture);

        var imported = await fixture.CreateEventDvrService().ImportCompletedRecordingAsync(tail.Id);

        imported.Should().BeFalse("the 27-minute tail loses to the 2h 42m failed piece");
        fixture.Db.ChangeTracker.Clear();
        var promoted = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == longer.Id);
        promoted.Status.Should().Be(DvrRecordingStatus.Imported);
        promoted.OutputPath.Should().NotContain(".sportarr-dvr-recovery");
        File.Exists(promoted.OutputPath).Should().BeTrue();
        (await fixture.Db.EventFiles.SingleAsync()).FilePath.Should().Be(promoted.OutputPath);
        (await fixture.Db.Events.SingleAsync()).FilePath.Should().Be(promoted.OutputPath);

        var ignored = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == tail.Id);
        ignored.Status.Should().Be(DvrRecordingStatus.Ignored);
        ignored.ErrorMessage.Should().Contain("37");
        ignored.ErrorMessage.Should().Contain("2h 42m");
        ignored.ErrorMessage.Should().Contain("27m");
        ignored.OutputPath.Should().Contain(".sportarr-dvr-recovery");
        File.Exists(ignored.OutputPath).Should().BeTrue();
    }

    [Fact]
    public async Task TailImportReportsSupersededWhenTheLongerPieceWins()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var (longer, tail) = await SeedRotationPiecesAsync(fixture);

        var outcome = await fixture.CreateEventDvrService().ImportCompletedRecordingWithOutcomeAsync(tail.Id);

        outcome.Should().Be(RecordingImportOutcome.Superseded,
            "the 2h 42m failed piece was imported instead of the 27-minute tail");
        fixture.Db.ChangeTracker.Clear();
        (await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == longer.Id)).Status
            .Should().Be(DvrRecordingStatus.Imported);
        var ignored = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == tail.Id);
        ignored.Status.Should().Be(DvrRecordingStatus.Ignored);
        ignored.ErrorMessage.Should().Contain("37", "the stored message names the recording imported instead");
    }

    [Fact]
    public async Task ResolvedChoiceRowDoesNotMakeTheTailWait()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var (longer, tail) = await SeedRotationPiecesAsync(fixture);
        var plainPath = Path.Combine(fixture.Directory, "37-piece.ts");
        File.Move(longer.OutputPath!, plainPath);
        longer.Status = DvrRecordingStatus.Completed;
        longer.DurationSeconds = 9734;
        longer.OutputPath = plainPath;
        longer.ErrorMessage = null;
        // The user settled the choice for recording 37. The row stays
        // behind, resolved, while the recording is still Completed.
        fixture.Db.PendingImports.Add(new PendingImport
        {
            DownloadId = "dvr-37",
            Title = "37-piece.ts",
            FilePath = plainPath,
            Size = 2 * 1024 * 1024,
            Quality = longer.Quality,
            SuggestedEventId = tail.EventId,
            Protocol = "DVR",
            Status = PendingImportStatus.Completed,
            ResolvedAt = DateTime.UtcNow,
        });
        await fixture.Db.SaveChangesAsync();

        var outcome = await fixture.CreateEventDvrService().ImportCompletedRecordingWithOutcomeAsync(tail.Id);

        outcome.Should().Be(RecordingImportOutcome.Superseded,
            "a resolved choice row must not hold the tail while recording 37 can still import");
        fixture.Db.ChangeTracker.Clear();
        var promoted = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == longer.Id);
        promoted.Status.Should().Be(DvrRecordingStatus.Imported);
        promoted.OutputPath.Should().Be(plainPath);
        File.Exists(promoted.OutputPath).Should().BeTrue();
        (await fixture.Db.EventFiles.SingleAsync()).FilePath.Should().Be(promoted.OutputPath);
        var ignored = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == tail.Id);
        ignored.Status.Should().Be(DvrRecordingStatus.Ignored);
        ignored.ErrorMessage.Should().Contain("37");
        ignored.OutputPath.Should().Contain(".sportarr-dvr-recovery");
        File.Exists(ignored.OutputPath).Should().BeTrue();
    }

    [Fact]
    public async Task TailImportWaitsWhileALongerCaptureOfTheWindowIsStillRecording()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var (longer, tail) = await SeedRotationPiecesAsync(fixture);
        // The 2h 42m capture is still running on its channel, not Failed yet.
        var runningPath = Path.Combine(fixture.Directory, "37-long-piece.ts");
        File.Move(longer.OutputPath!, runningPath);
        longer.Status = DvrRecordingStatus.Recording;
        longer.OutputPath = runningPath;
        longer.ActualEnd = null;
        longer.ErrorMessage = null;
        await fixture.Db.SaveChangesAsync();

        var service = fixture.CreateEventDvrService();

        (await service.ImportCompletedRecordingAsync(tail.Id)).Should().BeFalse(
            "the tail must not import over a capture of the same window still running");

        fixture.Db.ChangeTracker.Clear();
        (await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == tail.Id)).Status
            .Should().Be(DvrRecordingStatus.Completed);
        (await fixture.Db.EventFiles.CountAsync()).Should().Be(0,
            "the running capture decides what the event gets");

        // The capture ends. The next import takes the longer piece. The row
        // is detached after the clear above, so Update re-attaches it.
        longer.Status = DvrRecordingStatus.Completed;
        longer.ActualEnd = new DateTime(2026, 12, 19, 19, 7, 46, DateTimeKind.Utc);
        longer.DurationSeconds = 9734;
        fixture.Db.DvrRecordings.Update(longer);
        await fixture.Db.SaveChangesAsync();

        (await service.ImportCompletedRecordingAsync(tail.Id)).Should().BeFalse();

        fixture.Db.ChangeTracker.Clear();
        var promoted = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == longer.Id);
        promoted.Status.Should().Be(DvrRecordingStatus.Imported);
        promoted.OutputPath.Should().Be(runningPath);
        var ignored = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == tail.Id);
        ignored.Status.Should().Be(DvrRecordingStatus.Ignored);
        ignored.ErrorMessage.Should().Contain("37");
        (await fixture.Db.EventFiles.SingleAsync()).FilePath.Should().Be(runningPath);
    }

    [Fact]
    public async Task ResolvedChoiceRowDoesNotHoldTheRecordingFromOpeningAChoice()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var (longer, tail) = await SeedRotationPiecesAsync(fixture);
        var plainPath = Path.Combine(fixture.Directory, "37-piece.ts");
        File.Move(longer.OutputPath!, plainPath);
        longer.Status = DvrRecordingStatus.Completed;
        longer.DurationSeconds = 9734;
        longer.OutputPath = plainPath;
        longer.ErrorMessage = null;
        // An indexer file holds the part, and the user settled an earlier
        // choice for recording 37. The settled row stays behind, resolved.
        var indexerPath = fixture.CreateRecordingFile("match.WEBDL-1080p.mkv");
        fixture.Db.EventFiles.Add(new EventFile
        {
            EventId = tail.EventId!.Value,
            FilePath = indexerPath,
            Quality = "WEBDL-1080p",
            Added = longer.ActualEnd!.Value.AddMinutes(-1),
            Exists = true,
        });
        fixture.Db.PendingImports.Add(new PendingImport
        {
            DownloadId = "dvr-37",
            Title = "37-piece.ts",
            FilePath = plainPath,
            Size = 2 * 1024 * 1024,
            Quality = longer.Quality,
            SuggestedEventId = tail.EventId,
            Protocol = "DVR",
            Status = PendingImportStatus.Completed,
            ResolvedAt = DateTime.UtcNow,
        });
        await fixture.Db.SaveChangesAsync();

        var imported = await fixture.CreateEventDvrService().ImportCompletedRecordingAsync(longer.Id);

        imported.Should().BeFalse("the indexer file holds the part, so the user chooses");
        fixture.Db.ChangeTracker.Clear();
        var choice = await fixture.Db.PendingImports.SingleAsync(p => p.Status == PendingImportStatus.Pending);
        choice.DownloadId.Should().Be("dvr-37", "a settled choice row must not hold the recording");
        (await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == longer.Id)).Status
            .Should().Be(DvrRecordingStatus.Completed);
    }

    [Fact]
    public async Task ManualImportOfTheTailAnswersSupersededWithTheWinnersMessage()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var (longer, tail) = await SeedRotationPiecesAsync(fixture);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(fixture.CreateConfigService());
        builder.Services.AddValidatorsFromAssemblyContaining<ScheduleDvrRecordingRequestValidator>();
        builder.Services.AddSingleton(fixture.CreateEventDvrService());
        builder.Services.AddSingleton(fixture.Db);
        // The other DVR endpoints infer these services at map time. The
        // import must not resolve them.
        foreach (var type in new[]
        {
            typeof(DvrRecordingService), typeof(DvrQualityScoreCalculator),
            typeof(IptvOrgSyncService), typeof(EventChannelResolverService), typeof(DvrAutoSchedulerService),
            typeof(DvrChannelReresolveService), typeof(FFmpegRecorderService), typeof(DiskSpaceService)
        })
        {
            builder.Services.AddScoped(type, _ => throw new InvalidOperationException("The import must not resolve unrelated services."));
        }
        await using var app = builder.Build();
        app.MapDvrEndpoints();
        await app.StartAsync();

        using var response = await app.GetTestClient().PostAsync($"/api/dvr/recordings/{tail.Id}/import", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var body = json.RootElement;
        body.GetProperty("success").GetBoolean().Should().BeTrue();
        body.GetProperty("superseded").GetBoolean().Should().BeTrue();
        body.GetProperty("message").GetString().Should().Contain("37",
            "the reply names the recording imported instead");

        fixture.Db.ChangeTracker.Clear();
        (await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == longer.Id)).Status
            .Should().Be(DvrRecordingStatus.Imported);
        (await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == tail.Id)).Status
            .Should().Be(DvrRecordingStatus.Ignored);
    }

    [Fact]
    public async Task PromotedCaptureLandsInItsEventFolderBesideTheTail()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var (longer, tail) = await SeedRotationPiecesAsync(fixture);

        // League and season folders on: the tail's completed file sits in
        // the event folder, the way GenerateOutputPathAsync writes it.
        var settings = await fixture.Db.MediaManagementSettings.SingleAsync();
        settings.CreateLeagueFolders = true;
        settings.CreateSeasonFolders = true;
        settings.LeagueFolderFormat = "{League}";
        settings.SeasonFolderFormat = "Season {Season}";
        await fixture.Db.SaveChangesAsync();
        var eventFolder = Path.Combine(fixture.Directory, "Fixture League", "Season 2026");
        System.IO.Directory.CreateDirectory(eventFolder);
        var tailPath = Path.Combine(eventFolder, "rotated-tail.ts");
        File.Move(tail.OutputPath!, tailPath);
        tail.OutputPath = tailPath;
        await fixture.Db.SaveChangesAsync();

        var imported = await fixture.CreateEventDvrService().ImportCompletedRecordingAsync(tail.Id);

        imported.Should().BeFalse("the 27-minute tail loses to the 2h 42m failed piece");
        fixture.Db.ChangeTracker.Clear();
        var promoted = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == longer.Id);
        promoted.Status.Should().Be(DvrRecordingStatus.Imported);
        Path.GetDirectoryName(promoted.OutputPath).Should().Be(eventFolder,
            "the promoted capture lands beside the tail, in the event folder");
        File.Exists(promoted.OutputPath).Should().BeTrue();
        (await fixture.Db.EventFiles.SingleAsync()).FilePath.Should().Be(promoted.OutputPath);
        (await fixture.Db.Events.SingleAsync()).FilePath.Should().Be(promoted.OutputPath);

        var ignored = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == tail.Id);
        ignored.Status.Should().Be(DvrRecordingStatus.Ignored);
        ignored.OutputPath.Should().Contain(".sportarr-dvr-recovery");
        File.Exists(ignored.OutputPath).Should().BeTrue();
    }

    [Fact]
    public async Task SweepImportsTheLongerPieceAndASecondSweepLeavesItInPlace()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var (longer, tail) = await SeedRotationPiecesAsync(fixture);

        var service = fixture.CreateEventDvrService();

        (await service.ImportAllCompletedRecordingsAsync()).Should().Be(0);
        (await service.ImportAllCompletedRecordingsAsync()).Should().Be(0);

        fixture.Db.ChangeTracker.Clear();
        (await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == longer.Id)).Status
            .Should().Be(DvrRecordingStatus.Imported);
        var ignored = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == tail.Id);
        ignored.Status.Should().Be(DvrRecordingStatus.Ignored);
        ignored.OutputPath.Should().Contain(".sportarr-dvr-recovery");
        var file = await fixture.Db.EventFiles.SingleAsync();
        file.IsIptvRecording.Should().BeTrue();
        new FileInfo(file.FilePath).Length.Should().Be(2 * 1024 * 1024,
            "the event file is the longer capture, not the tail");
        (await fixture.Db.Events.SingleAsync()).FilePath.Should().Be(file.FilePath);
    }

    [Fact]
    public async Task LongerCompletedPieceWinsOverAShorterTailOnManualImport()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var (longer, tail) = await SeedRotationPiecesAsync(fixture);
        var plainPath = Path.Combine(fixture.Directory, "37-piece.ts");
        File.Move(longer.OutputPath!, plainPath);
        longer.Status = DvrRecordingStatus.Completed;
        longer.DurationSeconds = 9734;
        longer.OutputPath = plainPath;
        longer.ErrorMessage = null;
        await fixture.Db.SaveChangesAsync();

        var imported = await fixture.CreateEventDvrService().ImportCompletedRecordingAsync(tail.Id);

        imported.Should().BeFalse();
        fixture.Db.ChangeTracker.Clear();
        var promoted = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == longer.Id);
        promoted.Status.Should().Be(DvrRecordingStatus.Imported);
        promoted.OutputPath.Should().NotContain(".sportarr-dvr-recovery");
        File.Exists(promoted.OutputPath).Should().BeTrue();
        (await fixture.Db.EventFiles.SingleAsync()).FilePath.Should().Be(promoted.OutputPath);
        (await fixture.Db.Events.SingleAsync()).FilePath.Should().Be(promoted.OutputPath);

        var ignored = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == tail.Id);
        ignored.Status.Should().Be(DvrRecordingStatus.Ignored);
        ignored.ErrorMessage.Should().Contain("37");
        ignored.ErrorMessage.Should().Contain("2h 42m");
        ignored.ErrorMessage.Should().Contain("27m");
        ignored.OutputPath.Should().Contain(".sportarr-dvr-recovery");
        File.Exists(ignored.OutputPath).Should().BeTrue();
    }

    [Fact]
    public async Task ShorterOrMissingSiblingDoesNotChangeTheImport()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var (longer, tail) = await SeedRotationPiecesAsync(fixture);
        File.Delete(longer.OutputPath!);
        longer.OutputPath = null;
        var shortSiblingPath = fixture.CreateRecordingFile("short-sibling.ts");
        fixture.Db.DvrRecordings.Add(new DvrRecording
        {
            Id = 38,
            EventId = tail.EventId,
            ChannelId = tail.ChannelId,
            Title = tail.Title,
            Status = DvrRecordingStatus.Failed,
            ScheduledStart = longer.ScheduledStart,
            ScheduledEnd = longer.ScheduledEnd,
            ActualStart = new DateTime(2026, 12, 19, 18, 0, 0, DateTimeKind.Utc),
            ActualEnd = new DateTime(2026, 12, 19, 18, 10, 0, DateTimeKind.Utc),
            ErrorMessage = "Recorder exited unexpectedly (code 1)",
            OutputPath = shortSiblingPath,
        });
        await fixture.Db.SaveChangesAsync();

        var imported = await fixture.CreateEventDvrService().ImportCompletedRecordingAsync(tail.Id);

        imported.Should().BeTrue();
        fixture.Db.ChangeTracker.Clear();
        (await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == tail.Id)).Status
            .Should().Be(DvrRecordingStatus.Imported);
        (await fixture.Db.EventFiles.SingleAsync()).FilePath.Should().Be(tail.OutputPath);
        File.Exists(shortSiblingPath).Should().BeTrue("the shorter failed piece stays where it is");
    }

    [Fact]
    public async Task PromotionStopsWhenTheCaptureCannotLeaveTheRecoveryFolder()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var (longer, _) = await SeedRotationPiecesAsync(fixture);
        // A folder in the way makes the move out of the recovery folder fail.
        System.IO.Directory.CreateDirectory(Path.Combine(fixture.Directory, "long-piece.ts"));

        await fixture.Service.PromoteCaptureAsync(longer);

        fixture.Db.ChangeTracker.Clear();
        var kept = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == longer.Id);
        kept.Status.Should().Be(DvrRecordingStatus.Failed,
            "a capture that stayed in the recovery folder must not import from there");
        kept.OutputPath.Should().Contain(".sportarr-dvr-recovery");
        File.Exists(kept.OutputPath).Should().BeTrue();
    }

    [Fact]
    public async Task LongerPieceThatStartedBeforeTheWindowIsStillPromoted()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var (longer, tail) = await SeedRotationPiecesAsync(fixture);
        // A manual start can begin a capture before its padded window opens:
        // recording 37 starts at 16:14, a minute before the 16:15 window.
        longer.ActualStart = new DateTime(2026, 12, 19, 16, 14, 0, DateTimeKind.Utc);
        await fixture.Db.SaveChangesAsync();

        var imported = await fixture.CreateEventDvrService().ImportCompletedRecordingAsync(tail.Id);

        imported.Should().BeFalse("the early start still covers the window");
        fixture.Db.ChangeTracker.Clear();
        var promoted = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == longer.Id);
        promoted.Status.Should().Be(DvrRecordingStatus.Imported);
        promoted.OutputPath.Should().NotContain(".sportarr-dvr-recovery");
        File.Exists(promoted.OutputPath).Should().BeTrue();
        (await fixture.Db.EventFiles.SingleAsync()).FilePath.Should().Be(promoted.OutputPath);
        var ignored = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == tail.Id);
        ignored.Status.Should().Be(DvrRecordingStatus.Ignored);
        ignored.ErrorMessage.Should().Contain("37");
        ignored.ErrorMessage.Should().Contain("27m");
        ignored.OutputPath.Should().Contain(".sportarr-dvr-recovery");
        File.Exists(ignored.OutputPath).Should().BeTrue();
    }

    [Fact]
    public async Task TailIsParkedWhenTheLongerPieceIsAlreadyTheEventsFile()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var (longer, tail) = await SeedRotationPiecesAsync(fixture);
        // An indexer file holds the event's part, so recording 37's import
        // opens a manual choice instead of importing.
        var indexerPath = fixture.CreateRecordingFile("match.WEBDL-1080p.mkv");
        fixture.Db.EventFiles.Add(new EventFile
        {
            EventId = tail.EventId!.Value,
            FilePath = indexerPath,
            Quality = "WEBDL-1080p",
            Added = longer.ActualEnd!.Value.AddMinutes(-1),
            Exists = true,
        });
        await fixture.Db.SaveChangesAsync();

        var service = fixture.CreateEventDvrService();

        // The hook promotes 37; its import opens the choice; the tail waits.
        (await service.ImportAllCompletedRecordingsAsync()).Should().Be(0);
        fixture.Db.ChangeTracker.Clear();
        var promotedRow = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == longer.Id);
        promotedRow.Status.Should().Be(DvrRecordingStatus.Completed);
        var promotedPath = promotedRow.OutputPath!;
        var choice = await fixture.Db.PendingImports.SingleAsync();
        choice.DownloadId.Should().Be("dvr-37");
        choice.Status.Should().Be(PendingImportStatus.Pending);
        (await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == tail.Id)).Status
            .Should().Be(DvrRecordingStatus.Completed, "the tail waits while the choice is open");

        // The user settles the choice with the recording, the way the accept
        // endpoint does: the recording becomes the event file and the choice
        // row stays behind, resolved.
        var indexerFile = await fixture.Db.EventFiles.SingleAsync();
        fixture.Db.EventFiles.Remove(indexerFile);
        File.Delete(indexerFile.FilePath);
        fixture.Db.EventFiles.Add(new EventFile
        {
            EventId = tail.EventId!.Value,
            FilePath = promotedPath,
            Quality = "HDTV-1080p",
            Source = "IPTV",
            IsIptvRecording = true,
            Size = new FileInfo(promotedPath).Length,
            Exists = true,
        });
        promotedRow.Status = DvrRecordingStatus.Imported;
        promotedRow.ImportedAt = DateTime.UtcNow;
        promotedRow.ErrorMessage = null;
        choice.Status = PendingImportStatus.Completed;
        choice.ResolvedAt = DateTime.UtcNow;
        (await fixture.Db.Events.SingleAsync()).FilePath = promotedPath;
        await fixture.Db.SaveChangesAsync();

        // The next sweep must park the tail, not import it beside 37's file.
        (await service.ImportAllCompletedRecordingsAsync()).Should().Be(0);

        fixture.Db.ChangeTracker.Clear();
        var ignored = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == tail.Id);
        ignored.Status.Should().Be(DvrRecordingStatus.Ignored);
        ignored.ErrorMessage.Should().Contain("37");
        ignored.ErrorMessage.Should().Contain("2h 42m");
        ignored.ErrorMessage.Should().Contain("27m");
        ignored.OutputPath.Should().Contain(".sportarr-dvr-recovery");
        File.Exists(ignored.OutputPath).Should().BeTrue();
        (await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == longer.Id)).Status
            .Should().Be(DvrRecordingStatus.Imported);
        (await fixture.Db.EventFiles.SingleAsync()).FilePath.Should().Be(promotedPath);
    }

    [Fact]
    public async Task PromotionCarriesOnWhenTheRollbackOfAFailedSaveAlsoFails()
    {
        var interceptor = new FailOneSaveWhenArmed();
        await using var fixture = await NamingFixture.CreateAsync(interceptor);
        var (longer, tail) = await SeedRotationPiecesAsync(fixture);
        // The save after the move out fails, and the file the failed save
        // leaves behind blocks the move back into the recovery folder. The
        // capture stays where it landed and the promotion carries on.
        interceptor.BlockPath = longer.OutputPath;
        interceptor.Armed = true;

        var imported = await fixture.CreateEventDvrService().ImportCompletedRecordingAsync(tail.Id);

        imported.Should().BeFalse();
        fixture.Db.ChangeTracker.Clear();
        var promoted = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == longer.Id);
        promoted.Status.Should().Be(DvrRecordingStatus.Imported);
        promoted.OutputPath.Should().NotContain(".sportarr-dvr-recovery");
        File.Exists(promoted.OutputPath).Should().BeTrue();
        var ignored = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == tail.Id);
        ignored.Status.Should().Be(DvrRecordingStatus.Ignored);
        ignored.OutputPath.Should().Contain(".sportarr-dvr-recovery");
        File.Exists(ignored.OutputPath).Should().BeTrue();
    }

    // Issue #499, reviewer round: with DvrSimultaneousChannels = 2 both
    // copies of one window complete seconds apart (primary 1080p at
    // 3597 s, redundant 720p at 3600 s). The sweep must not swap them:
    // the primary stays imported and the copy stays Completed in place.
    [Fact]
    public async Task TwoCompleteCopiesSecondsApartKeepThePrimaryAndLeaveTheCopyInPlace()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        var windowStart = new DateTime(2026, 12, 19, 16, 55, 0, DateTimeKind.Utc);
        var windowEnd = new DateTime(2026, 12, 19, 17, 55, 0, DateTimeKind.Utc);
        var primary = fixture.Recording;
        primary.ScheduledStart = windowStart.AddMinutes(5);
        primary.ScheduledEnd = windowEnd;
        primary.PostPadding = 0;
        primary.ActualStart = windowStart.AddSeconds(3);
        primary.ActualEnd = windowEnd;
        primary.DurationSeconds = 3597;
        primary.Status = DvrRecordingStatus.Completed;
        primary.OutputPath = fixture.CreateRecordingFile("copy-primary.ts");

        var copyPath = fixture.CreateRecordingFile("copy-redundant.ts");
        var copy = new DvrRecording
        {
            Id = 2,
            EventId = primary.EventId,
            ChannelId = primary.ChannelId,
            Title = primary.Title,
            Status = DvrRecordingStatus.Completed,
            ScheduledStart = primary.ScheduledStart,
            ScheduledEnd = primary.ScheduledEnd,
            PostPadding = 0,
            ActualStart = windowStart,
            ActualEnd = windowEnd,
            DurationSeconds = 3600,
            Quality = "HDTV-720p",
            OutputPath = copyPath,
        };
        fixture.Db.DvrRecordings.Add(copy);
        await fixture.Db.SaveChangesAsync();

        var imported = await fixture.CreateEventDvrService().ImportAllCompletedRecordingsAsync();

        imported.Should().Be(1, "only the primary imports; the copy stays Completed in place");
        fixture.Db.ChangeTracker.Clear();
        var importedRow = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == primary.Id);
        importedRow.Status.Should().Be(DvrRecordingStatus.Imported);
        (await fixture.Db.EventFiles.SingleAsync()).FilePath.Should().Be(importedRow.OutputPath);
        (await fixture.Db.Events.SingleAsync()).FilePath.Should().Be(importedRow.OutputPath);

        var kept = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == copy.Id);
        kept.Status.Should().Be(DvrRecordingStatus.Completed,
            "a full copy seconds behind the primary is not a rotation tail");
        kept.ImportedAt.Should().BeNull();
        kept.OutputPath.Should().Be(copyPath);
        File.Exists(copyPath).Should().BeTrue();
    }

    // Issue #499, reviewer round: the sweep can reach the tail before the
    // full copy imports. The copy ran to its own window end, but it is
    // still a candidate: the tail must not import over it.
    [Fact]
    public async Task FullUnimportedCopyRanToItsWindowEndStillBeatsTheTail()
    {
        await using var fixture = await NamingFixture.CreateAsync();
        fixture.Recording.Event!.EventDate = new DateTime(2026, 12, 19, 17, 30, 0, DateTimeKind.Utc);
        var tail = fixture.Recording;
        tail.ScheduledStart = new DateTime(2026, 12, 19, 16, 20, 0, DateTimeKind.Utc);
        tail.ScheduledEnd = new DateTime(2026, 12, 19, 19, 40, 0, DateTimeKind.Utc);
        tail.ActualStart = new DateTime(2026, 12, 19, 19, 7, 56, DateTimeKind.Utc);
        tail.ActualEnd = new DateTime(2026, 12, 19, 19, 34, 51, DateTimeKind.Utc);
        tail.DurationSeconds = 1615;
        tail.Status = DvrRecordingStatus.Completed;
        tail.OutputPath = fixture.CreateRecordingFile("rotated-tail.ts");

        var full = new DvrRecording
        {
            Id = 37,
            EventId = tail.EventId,
            ChannelId = tail.ChannelId,
            Title = tail.Title,
            Status = DvrRecordingStatus.Completed,
            ScheduledStart = new DateTime(2026, 12, 19, 16, 20, 0, DateTimeKind.Utc),
            ScheduledEnd = new DateTime(2026, 12, 19, 19, 30, 0, DateTimeKind.Utc),
            PostPadding = 30,
            ActualStart = new DateTime(2026, 12, 19, 16, 20, 0, DateTimeKind.Utc),
            ActualEnd = new DateTime(2026, 12, 19, 20, 0, 0, DateTimeKind.Utc),
            DurationSeconds = 13200,
            Quality = "HDTV-1080p",
            OutputPath = fixture.CreateRecordingFile("full-window-copy.ts"),
        };
        fixture.Db.DvrRecordings.Add(full);
        await fixture.Db.SaveChangesAsync();

        var imported = await fixture.CreateEventDvrService().ImportCompletedRecordingAsync(tail.Id);

        imported.Should().BeFalse("the 3h 40m full copy beats the 27-minute tail");
        fixture.Db.ChangeTracker.Clear();
        var promoted = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == full.Id);
        promoted.Status.Should().Be(DvrRecordingStatus.Imported);
        File.Exists(promoted.OutputPath).Should().BeTrue();
        (await fixture.Db.EventFiles.SingleAsync()).FilePath.Should().Be(promoted.OutputPath);
        (await fixture.Db.Events.SingleAsync()).FilePath.Should().Be(promoted.OutputPath);

        var ignored = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == tail.Id);
        ignored.Status.Should().Be(DvrRecordingStatus.Ignored);
        ignored.ErrorMessage.Should().Contain("37");
        ignored.ErrorMessage.Should().Contain("3h 40m");
        ignored.ErrorMessage.Should().Contain("27m");
        ignored.OutputPath.Should().Contain(".sportarr-dvr-recovery");
        File.Exists(ignored.OutputPath).Should().BeTrue();
    }

    // The promoted capture becomes the event file, so it gets the
    // post-recording command like any normal completion.
    [Fact]
    public async Task PromotedCaptureRunsThePostRecordingCommandOnceWithTheFinalPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var work = Path.Combine(Path.GetTempPath(), $"promote-announce-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        try
        {
            var callLog = Path.Combine(work, "calls.log");
            var script = Path.Combine(work, "post-recording.sh");
            await File.WriteAllTextAsync(script,
                "#!/bin/sh\n" +
                $"printf '%s|%s|%s|%s\\n' \"$SPORTARR_RECORDING_PATH\" \"$SPORTARR_RECORDING_ID\" \"$SPORTARR_EVENT_ID\" \"$SPORTARR_DURATION_SECONDS\" >> '{callLog}'\n");
            File.SetUnixFileMode(script,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            await using var fixture = await NamingFixture.CreateAsync(postRecordingCommand: script);
            var (longer, _) = await SeedRotationPiecesAsync(fixture);

            await fixture.Service.PromoteCaptureAsync(longer);

            var calls = await WaitForScriptCallsAsync(callLog);
            calls.Should().NotBeEmpty("the promoted capture announces like a normal completion");
            // Give a second run time to show up before the count is checked.
            await Task.Delay(TimeSpan.FromSeconds(1));
            calls = await File.ReadAllLinesAsync(callLog);

            fixture.Db.ChangeTracker.Clear();
            var promoted = await fixture.Db.DvrRecordings.SingleAsync(r => r.Id == longer.Id);
            promoted.Status.Should().Be(DvrRecordingStatus.Completed);
            calls.Should().ContainSingle()
                .Which.Should().Be($"{promoted.OutputPath}|37|1|{promoted.DurationSeconds}");
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static async Task<string[]> WaitForScriptCallsAsync(string callLog)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(callLog))
            {
                var lines = await File.ReadAllLinesAsync(callLog);
                if (lines.Length > 0)
                {
                    return lines;
                }
            }
            await Task.Delay(100);
        }
        return Array.Empty<string>();
    }

    // Fails one SaveChangesAsync while armed. BlockPath is a file the failed
    // save leaves behind, in the way of a rollback move.
    private sealed class FailOneSaveWhenArmed : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public string? BlockPath { get; set; }
        private bool _failed;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Armed && !_failed)
            {
                _failed = true;
                if (BlockPath != null)
                    File.WriteAllText(BlockPath, "blocked");
                throw new IOException("Injected save failure");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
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

        public static async Task<NamingFixture> CreateAsync(SaveChangesInterceptor? saveInterceptor = null,
            string? postRecordingCommand = null)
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
            if (!string.IsNullOrEmpty(postRecordingCommand))
                appConfig.DvrPostRecordingCommand = postRecordingCommand;
            await config.SaveConfigAsync(appConfig);

            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<SportarrDbContext>().UseSqlite(connection);
            if (saveInterceptor != null)
                options.AddInterceptors(saveInterceptor);
            var db = new SportarrDbContext(options.Options);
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

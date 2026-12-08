using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Sportarr.Api.Data;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// The integration API promises codec, audio codec and language values for
/// each file. A library import stored the codec token of the file name
/// ("x264"), no audio codec and no languages, although ffprobe had read the
/// file. These tests hold the values to what the probe reads.
/// </summary>
public class FileMediaInfoTests
{
    // ffprobe output for a 6 second clip made with libx264 and aac, with the
    // audio track tagged "eng". Fields that the inspector does not read are
    // left out.
    internal const string H264AacEnglishProbe = """
        {
         "streams": [
          { "index": 0, "codec_name": "h264", "codec_type": "video", "width": 320, "height": 180,
            "tags": { "ENCODER": "Lavc61.19.101 libx264", "DURATION": "00:00:06.000000000" } },
          { "index": 1, "codec_name": "aac", "codec_type": "audio", "sample_rate": "48000", "channels": 1,
            "tags": { "language": "eng", "ENCODER": "Lavc61.19.101 aac", "DURATION": "00:00:06.021000000" } }
         ],
         "format": { "filename": "/c/clip1.mkv", "format_name": "matroska,webm", "duration": "6.021000",
           "size": "149955", "tags": { "ENCODER": "Lavf61.7.103" } }
        }
        """;

    private const string HevcEac3Probe = """
        {
         "streams": [
          { "index": 0, "codec_name": "hevc", "codec_type": "video", "width": 1920, "height": 1080 },
          { "index": 1, "codec_name": "eac3", "codec_type": "audio", "tags": { "language": "spa" } },
          { "index": 2, "codec_name": "ac3", "codec_type": "audio", "tags": { "language": "und" } },
          { "index": 3, "codec_name": "ac3", "codec_type": "audio", "tags": { "language": "en" } }
         ],
         "format": { "duration": "10800.5" }
        }
        """;

    private static MediaFileInspection Parse(string json, string path = "/media/file.mkv") =>
        new MediaFileInspector(NullLogger<MediaFileInspector>.Instance).ParseProbeJson(json, path)!;

    [Fact]
    public void TheProbe_GivesTheContractNames_AndKeepsTheNamingTokens()
    {
        var probe = Parse(H264AacEnglishProbe);

        probe.FileAudioCodec.Should().Be("AAC");
        probe.Languages.Should().Equal("English");
        // The parser uses these two as file naming tokens, so they keep their old form.
        probe.VideoCodec.Should().Be("x264");
        probe.AudioCodec.Should().Be("AAC");
        probe.Duration.Should().Be(TimeSpan.FromSeconds(6.021));
    }

    [Fact]
    public void TheProbe_NamesTheFirstAudioTrack_AndSkipsUndefinedLanguages()
    {
        var probe = Parse(HevcEac3Probe);

        probe.VideoCodec.Should().Be("x265");
        probe.FileAudioCodec.Should().Be("E-AC-3");
        probe.Languages.Should().Equal("Spanish", "English");
    }

    [Theory]
    [InlineData("x264", "H.264")]
    [InlineData("H264", "H.264")]
    [InlineData("h.264", "H.264")]
    [InlineData("AVC", "H.264")]
    [InlineData("x265", "HEVC")]
    [InlineData("H.265", "HEVC")]
    [InlineData("hevc", "HEVC")]
    [InlineData("mpeg2video", "MPEG-2")]
    [InlineData("MPEG2", "MPEG-2")]
    [InlineData("XviD", "MPEG-4")]
    [InlineData("vc1", "VC-1")]
    [InlineData("av1", "AV1")]
    [InlineData("prores", "prores")]
    [InlineData("Unknown", null)]
    public void VideoCodecNames(string value, string? expected)
    {
        MediaInfoNames.VideoCodec(value).Should().Be(expected);
    }

    [Theory]
    [InlineData("aac", "AAC")]
    [InlineData("AAC2.0", "AAC")]
    [InlineData("ac3", "AC-3")]
    [InlineData("AC3", "AC-3")]
    [InlineData("DD5.1", "AC-3")]
    [InlineData("eac3", "E-AC-3")]
    [InlineData("E-AC-3", "E-AC-3")]
    [InlineData("DDP", "E-AC-3")]
    [InlineData("DDP5.1", "E-AC-3")]
    [InlineData("DD+", "E-AC-3")]
    [InlineData("dts", "DTS")]
    [InlineData("DTS-HD", "DTS")]
    [InlineData("truehd", "TrueHD")]
    [InlineData("opus", "Opus")]
    [InlineData("mp3", "MP3")]
    [InlineData("pcm_s16le", "PCM")]
    [InlineData("Atmos", "Atmos")]
    [InlineData("DD+5.1", "E-AC-3")]
    [InlineData("TrueHD.Atmos", "TrueHD")]
    [InlineData("DDP Atmos", "E-AC-3")]
    [InlineData("Unknown", null)]
    public void AudioCodecNames(string value, string? expected)
    {
        MediaInfoNames.AudioCodec(value).Should().Be(expected);
    }

    [Fact]
    public void LanguageNames_MapCodes_KeepNames_AndDropRepeats()
    {
        MediaInfoNames.LanguageNames(new[] { "eng", "en", "English", "ger", "deu", "pt-BR", "und", "", "xyz" })
            .Should().Equal("English", "German", "Portuguese", "xyz");
        MediaInfoNames.VideoCodec(null).Should().BeNull();
        MediaInfoNames.AudioCodec(" ").Should().BeNull();
    }

    [Fact]
    public async Task ALibraryImport_StoresWhatTheProbeRead()
    {
        await using var rig = await RigAsync(path => Parse(H264AacEnglishProbe, path));
        var source = WriteSource(rig, "UFC.9999.Main.Card.1080p.WEB-DL.H264-E2E.mkv");

        var result = await rig.Services.GetRequiredService<LibraryImportService>().ImportFilesAsync(new List<FileImportRequest>
        {
            new() { FilePath = source, EventId = rig.Event.Id, ImportMode = "copy" },
        });

        result.Errors.Should().BeEmpty();
        var file = await SingleFileAsync(rig);
        file.Codec.Should().Be("x264", "the stored codec keeps the form that the compatibility API sends");
        EventFileResponse.FromEventFile(file).Codec.Should().Be("H.264");
        file.AudioCodec.Should().Be("AAC");
        file.Languages.Should().Equal("English");
    }

    // A grab stores the codec of its release. Other imports store the codec
    // token of the file name, or the token of what the probe reads.
    [Theory]
    [InlineData("library", "UFC.9999.Main.Card.1080p.WEB-DL.H264-E2E.mkv", null, "x264")]
    [InlineData("library", "UFC.9999.Main.Card.1080p.WEB-DL-E2E.mkv", null, "x264")]
    [InlineData("download", "UFC.9999.Main.Card.1080p.WEB-DL.AAC.H264-E2E.mkv", "H.264", "H.264")]
    [InlineData("download", "UFC.9999.Main.Card.1080p.WEB-DL.AAC.x265-E2E.mkv", null, "x265")]
    public async Task ANewImport_ReadsThroughTheCompatibilityApi_AsBefore(
        string path, string fileName, string? releaseCodec, string expected)
    {
        await using var rig = await RigAsync(p => Parse(path == "library" ? H264AacEnglishProbe : HevcEac3Probe, p));
        if (path == "library")
        {
            var result = await rig.Services.GetRequiredService<LibraryImportService>().ImportFilesAsync(
                new List<FileImportRequest> { new() { FilePath = WriteSource(rig, fileName), EventId = rig.Event.Id, ImportMode = "copy" } });
            result.Errors.Should().BeEmpty();
        }
        else
        {
            var queue = new DownloadQueueItem
            {
                EventId = rig.Event.Id, Title = Path.GetFileNameWithoutExtension(fileName),
                DownloadId = Guid.NewGuid().ToString("N"), Quality = "WEBDL-1080p", Codec = releaseCodec,
                Protocol = "Usenet", Status = DownloadStatus.Completed,
            };
            rig.Db.DownloadQueue.Add(queue);
            await rig.ImportAsync(queue.Title, fileName, acquiredQueue: queue);
        }
        await using var app = await Sportarr.Api.Tests.Endpoints.V3EpisodeFileCompatTests.HostAsync(rig);
        using var client = app.GetTestClient();

        var sent = await client.GetFromJsonAsync<System.Text.Json.JsonElement>(
            $"/api/v3/episodefile?seriesId={rig.Event.LeagueId}");

        sent[0].GetProperty("mediaInfo").GetProperty("videoCodec").GetString().Should().Be(expected);
        EventFileResponse.FromEventFile(await SingleFileAsync(rig)).Codec.Should().Be(MediaInfoNames.VideoCodec(expected));
    }

    [Fact]
    public async Task ALibraryImport_KeepsTheValuesThatTheUserSet()
    {
        await using var rig = await RigAsync(path => Parse(H264AacEnglishProbe, path));
        var source = WriteSource(rig, "UFC.9999.Main.Card.1080p.WEB-DL.H264-E2E.mkv");

        await rig.Services.GetRequiredService<LibraryImportService>().ImportFilesAsync(new List<FileImportRequest>
        {
            new()
            {
                FilePath = source, EventId = rig.Event.Id, ImportMode = "copy",
                Codec = "x265", Languages = new List<string> { "Japanese" },
            },
        });

        var file = await SingleFileAsync(rig);
        file.Codec.Should().Be("x265");
        file.Languages.Should().Equal("Japanese");
        file.AudioCodec.Should().Be("AAC");
    }

    [Fact]
    public async Task ALibraryImport_FallsBackToTheNameTokens_WhenTheProbeCannotReadTheFile()
    {
        await using var rig = await RigAsync(_ => null);
        var source = WriteSource(rig, "UFC.9999.Main.Card.1080p.WEB-DL.DDP5.1.H264-E2E.mkv");

        await rig.Services.GetRequiredService<LibraryImportService>().ImportFilesAsync(new List<FileImportRequest>
        {
            new() { FilePath = source, EventId = rig.Event.Id, ImportMode = "copy" },
        });

        var file = await SingleFileAsync(rig);
        file.Codec.Should().Be("x264");
        file.AudioCodec.Should().Be("E-AC-3");
        file.Languages.Should().BeEmpty("languages come only from the file");
    }

    [Fact]
    public async Task ADownloadImport_PrefersTheProbeForAudio_AndKeepsTheReleaseCodec()
    {
        await using var rig = await RigAsync(path => Parse(HevcEac3Probe, path));
        var queue = new DownloadQueueItem
        {
            EventId = rig.Event.Id, Title = "UFC.9999.Main.Card.1080p.WEB-DL.AAC.H264-E2E",
            DownloadId = Guid.NewGuid().ToString("N"), Quality = "WEBDL-1080p", Codec = "H.264",
            Protocol = "Usenet", Status = DownloadStatus.Completed,
        };
        rig.Db.DownloadQueue.Add(queue);

        var file = await rig.ImportAsync(queue.Title, "UFC.9999.Main.Card.1080p.WEB-DL.AAC.H264-E2E.mkv", acquiredQueue: queue);

        file.Codec.Should().Be("H.264", "a grab stores the codec of its release");
        file.AudioCodec.Should().Be("E-AC-3");
        file.Languages.Should().Equal("Spanish", "English");
    }

    [Fact]
    public async Task ADownloadImport_UsesTheReleaseCodec_WhenTheProbeCannotReadTheFile()
    {
        await using var rig = await RigAsync(_ => null);
        var queue = new DownloadQueueItem
        {
            EventId = rig.Event.Id, Title = "UFC.9999.Main.Card.1080p.WEB-DL.AC3.x265-E2E",
            DownloadId = Guid.NewGuid().ToString("N"), Quality = "WEBDL-1080p", Codec = "HEVC",
            Protocol = "Usenet", Status = DownloadStatus.Completed,
        };
        rig.Db.DownloadQueue.Add(queue);

        // The file name says x264, so only the release codec gives HEVC.
        var file = await rig.ImportAsync(queue.Title, "UFC.9999.Main.Card.1080p.WEB-DL.AC3.x264-E2E.mkv", acquiredQueue: queue);

        file.Codec.Should().Be("HEVC");
        file.AudioCodec.Should().Be("AC-3");
        file.Languages.Should().BeEmpty();
    }

    [Fact]
    public void TheFileResponse_GivesOneNameForOlderSpellings()
    {
        var response = EventFileResponse.FromEventFile(new EventFile
        {
            FilePath = "/media/a.mkv", Codec = "x264", AudioCodec = "AC3",
            Languages = new List<string> { "eng", "Spanish" },
        });

        response.Codec.Should().Be("H.264");
        response.AudioCodec.Should().Be("AC-3");
        response.Languages.Should().Equal("English", "Spanish");
    }

    [Fact]
    public async Task TheBackfill_FillsAnOlderRecord_OnceOnly()
    {
        using var media = new TempMedia();
        var probes = 0;
        await using var backfill = BackfillHost(path => { probes++; return Parse(H264AacEnglishProbe, path); });
        var id = await backfill.AddFileAsync(new EventFile { FilePath = media.Write("a.mkv"), Codec = "x264" });

        (await backfill.Service.ProbeAsync(id, CancellationToken.None)).Should().BeTrue();
        (await backfill.Service.ProbeAsync(id, CancellationToken.None)).Should().BeFalse();
        backfill.Service.Request(id).Should().BeFalse("a probed file is not queued again");

        probes.Should().Be(1);
        var file = await backfill.ReadAsync(id);
        file.Codec.Should().Be("x264", "a probe fills only empty fields, so the compatibility API keeps its value");
        EventFileResponse.FromEventFile(file).Codec.Should().Be("H.264");
        file.AudioCodec.Should().Be("AAC");
        file.Languages.Should().Equal("English");
    }

    [Fact]
    public async Task TheBackfill_KeepsACodecThatTheUserChanged_AndLanguagesThatTheUserSet()
    {
        using var media = new TempMedia();
        await using var backfill = BackfillHost(path => Parse(H264AacEnglishProbe, path));
        var id = await backfill.AddFileAsync(new EventFile
        {
            FilePath = media.Write("a.mkv"), Codec = "x265", Languages = new List<string> { "Japanese" },
        });

        await backfill.Service.ProbeAsync(id, CancellationToken.None);

        var file = await backfill.ReadAsync(id);
        file.Codec.Should().Be("x265");
        file.Languages.Should().Equal("Japanese");
        file.AudioCodec.Should().Be("AAC");
    }

    [Fact]
    public void Fill_LeavesALanguageListThatTheUserCleared()
    {
        // A probe or the user made this record final. The empty list is the user's choice.
        var file = new EventFile
        {
            FilePath = "/media/a.mkv", AudioCodec = "AAC", Codec = "H.264", MediaProbedAt = DateTime.UtcNow,
        };

        EventFileMediaInfo.Fill(file, Parse(H264AacEnglishProbe)).Should().BeFalse();

        file.Languages.Should().BeEmpty();
    }

    [Fact]
    public async Task TheBackfill_DoesNotProbeAFileThatHasValues_OrAMissingFile()
    {
        using var media = new TempMedia();
        var probes = 0;
        await using var backfill = BackfillHost(path => { probes++; return Parse(H264AacEnglishProbe, path); });
        var filled = await backfill.AddFileAsync(new EventFile
        {
            FilePath = media.Write("a.mkv"), AudioCodec = "AAC", MediaProbedAt = DateTime.UtcNow,
        });
        var missing = await backfill.AddFileAsync(new EventFile { FilePath = media.Write("b.mkv"), Exists = false });

        (await backfill.Service.ProbeAsync(filled, CancellationToken.None)).Should().BeFalse();
        (await backfill.Service.ProbeAsync(missing, CancellationToken.None)).Should().BeFalse();
        (await backfill.Service.RequestMissingAsync(backfill.Db, CancellationToken.None)).Should().Be(0);

        probes.Should().Be(0);
    }

    [Fact]
    public async Task TheBackfill_QueuesEachFileOnce()
    {
        using var media = new TempMedia();
        await using var backfill = BackfillHost(path => Parse(H264AacEnglishProbe, path));
        var first = await backfill.AddFileAsync(new EventFile { FilePath = media.Write("a.mkv") });
        var second = await backfill.AddFileAsync(new EventFile { FilePath = media.Write("b.mkv") });

        (await backfill.Service.RequestMissingAsync(backfill.Db, CancellationToken.None)).Should().Be(2);
        (await backfill.Service.RequestMissingAsync(backfill.Db, CancellationToken.None)).Should().Be(0);
        backfill.Service.Request(first).Should().BeFalse();
        backfill.Service.IsWaiting(first).Should().BeTrue();
        backfill.Service.IsWaiting(second).Should().BeTrue();
    }

    [Fact]
    public void AFullQueue_RefusesTheRequest_AndDoesNotMarkItWaiting()
    {
        using var backfill = new BackfillTestHostSync();
        for (var id = 1; id <= MediaInfoBackfillService.QueueCapacity; id++)
            backfill.Service.Request(id).Should().BeTrue();

        var extra = MediaInfoBackfillService.QueueCapacity + 1;
        backfill.Service.Request(extra).Should().BeFalse();
        backfill.Service.IsWaiting(extra).Should().BeFalse("a refused id must be free to ask again later");
    }

    [Fact]
    public async Task TheBackfill_Stops_AfterRepeatedTimeouts()
    {
        using var media = new TempMedia();
        var probes = 0;
        await using var backfill = BackfillHost(_ => { probes++; return null; }, MediaProbeOutcome.TimedOut);
        var ids = new List<int>();
        for (var i = 0; i < MediaInfoBackfillService.TimeoutsBeforeStop + 2; i++)
            ids.Add(await backfill.AddFileAsync(new EventFile { FilePath = media.Write($"{i}.mkv") }));

        foreach (var id in ids.Take(MediaInfoBackfillService.TimeoutsBeforeStop))
            await backfill.Service.ProbeAsync(id, CancellationToken.None);

        backfill.Service.Stopped.Should().BeTrue();
        backfill.Service.Request(ids[^1]).Should().BeFalse();
        (await backfill.Service.RequestMissingAsync(backfill.Db, CancellationToken.None)).Should().Be(0);
        probes.Should().Be(MediaInfoBackfillService.TimeoutsBeforeStop);
    }

    [Fact]
    public async Task TheBackfill_Stops_WhenFfprobeIsMissing()
    {
        using var media = new TempMedia();
        await using var backfill = BackfillHost(_ => null, MediaProbeOutcome.BinaryMissing);
        var id = await backfill.AddFileAsync(new EventFile { FilePath = media.Write("a.mkv") });

        await backfill.Service.ProbeAsync(id, CancellationToken.None);

        backfill.Service.Stopped.Should().BeTrue();
    }

    [Fact]
    public async Task TheDiskScanQueue_LeavesOutUnreachablePaths()
    {
        using var media = new TempMedia();
        await using var backfill = BackfillHost(path => Parse(H264AacEnglishProbe, path));
        var reachable = await backfill.AddFileAsync(new EventFile { FilePath = media.Write("a.mkv") });
        var unreachable = await backfill.AddFileAsync(new EventFile { FilePath = "/mnt/gone/b.mkv" });

        (await backfill.Service.RequestMissingAsync(backfill.Db, CancellationToken.None,
            path => path.StartsWith("/mnt/gone/", StringComparison.Ordinal))).Should().Be(1);

        backfill.Service.IsWaiting(reachable).Should().BeTrue();
        backfill.Service.IsWaiting(unreachable).Should().BeFalse();
    }

    private sealed class BackfillTestHostSync : IDisposable
    {
        private readonly ServiceProvider _provider;

        public BackfillTestHostSync()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<MediaInfoBackfillService>();
            _provider = services.BuildServiceProvider();
            Service = _provider.GetRequiredService<MediaInfoBackfillService>();
        }

        public MediaInfoBackfillService Service { get; }

        public void Dispose() => _provider.Dispose();
    }

    [Fact]
    public async Task AFailedImportProbe_IsFilledLaterByTheBackfill()
    {
        var readable = false;
        await using var rig = await RigAsync(path => readable ? Parse(H264AacEnglishProbe, path) : null);
        var source = WriteSource(rig, "UFC.9999.Main.Card.1080p.WEB-DL.AAC.H264-E2E.mkv");
        await rig.Services.GetRequiredService<LibraryImportService>().ImportFilesAsync(new List<FileImportRequest>
        {
            new() { FilePath = source, EventId = rig.Event.Id, ImportMode = "copy" },
        });
        var imported = await SingleFileAsync(rig);
        imported.MediaProbedAt.Should().BeNull("the probe could not read the file");
        imported.AudioCodec.Should().Be("AAC", "the name token is the fallback");
        imported.Languages.Should().BeEmpty();

        // The mount comes back and the background probe reads the file.
        readable = true;
        var backfill = new MediaInfoBackfillService(rig.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MediaInfoBackfillService>.Instance);
        (await backfill.ProbeAsync(imported.Id, CancellationToken.None)).Should().BeTrue();

        var file = await SingleFileAsync(rig);
        file.Languages.Should().Equal("English");
        file.MediaProbedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task ALanguageListTheUserClearedAtImport_StaysEmpty()
    {
        await using var rig = await RigAsync(path => Parse(H264AacEnglishProbe, path));
        var source = WriteSource(rig, "UFC.9999.Main.Card.1080p.WEB-DL.H264-E2E.mkv");
        await rig.Services.GetRequiredService<LibraryImportService>().ImportFilesAsync(new List<FileImportRequest>
        {
            new() { FilePath = source, EventId = rig.Event.Id, ImportMode = "copy", Languages = new List<string>() },
        });
        var imported = await SingleFileAsync(rig);
        var backfill = new MediaInfoBackfillService(rig.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MediaInfoBackfillService>.Instance);

        (await backfill.ProbeAsync(imported.Id, CancellationToken.None)).Should().BeFalse();

        (await SingleFileAsync(rig)).Languages.Should().BeEmpty();
    }

    [Fact]
    public async Task AnOlderRow_KeepsTheListThatTheUserClearedInTheEditor()
    {
        using var media = new TempMedia();
        await using var backfill = BackfillHost(path => Parse(H264AacEnglishProbe, path));
        var id = await backfill.AddFileAsync(new EventFile { FilePath = media.Write("a.mkv"), Codec = "x264" });
        var row = await backfill.Db.EventFiles.SingleAsync(f => f.Id == id);

        // The user saves the editor with an empty language list.
        Sportarr.Api.Endpoints.EventFileEditorEndpoints.ApplyEdits(row,
            new Sportarr.Api.Endpoints.EventFileEditorEndpoints.EventFileEditRequest { Languages = new List<string>() });
        await backfill.Db.SaveChangesAsync();

        (await backfill.Service.ProbeAsync(id, CancellationToken.None)).Should().BeFalse();
        var file = await backfill.ReadAsync(id);
        file.Languages.Should().BeEmpty();
        file.MediaProbedAt.Should().NotBeNull();
    }


    private static async Task<PartIdentityIntegrationHarness> RigAsync(Func<string, MediaFileInspection?> probe)
    {
        var inspector = new Mock<MediaFileInspector>(Mock.Of<ILogger<MediaFileInspector>>());
        inspector.Setup(i => i.InspectAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, CancellationToken _) => probe(path));
        return await PartIdentityIntegrationHarness.CreateAsync(
            configureServices: services => services.AddSingleton(inspector.Object));
    }

    private static string WriteSource(PartIdentityIntegrationHarness rig, string name)
    {
        var root = rig.Db.RootFolders.AsNoTracking().Single().Path;
        var folder = Path.Combine(Path.GetDirectoryName(root)!, "incoming", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var source = Path.Combine(folder, name);
        // The bytes are not media. The probe stands in for ffprobe.
        File.WriteAllBytes(source, Encoding.UTF8.GetBytes(new string('x', 4096)));
        return source;
    }

    private static async Task<EventFile> SingleFileAsync(PartIdentityIntegrationHarness rig)
    {
        rig.Db.ChangeTracker.Clear();
        return await rig.Db.EventFiles.AsNoTracking().SingleAsync(f => f.EventId == rig.Event.Id);
    }

    private static BackfillTestHost BackfillHost(Func<string, MediaFileInspection?> probe,
        MediaProbeOutcome outcome = MediaProbeOutcome.Read) => new(probe, outcome);

    private sealed class BackfillTestHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;

        public BackfillTestHost(Func<string, MediaFileInspection?> probe, MediaProbeOutcome outcome)
        {
            var inspector = new Mock<MediaFileInspector>(Mock.Of<ILogger<MediaFileInspector>>());
            inspector.Setup(i => i.InspectAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string path, CancellationToken _) => probe(path));
            inspector.SetupGet(i => i.LastOutcome).Returns(outcome);
            var services = new ServiceCollection();
            var name = Guid.NewGuid().ToString("N");
            services.AddDbContext<SportarrDbContext>(o => o.UseInMemoryDatabase(name));
            services.AddSingleton(inspector.Object);
            services.AddLogging();
            services.AddSingleton<MediaInfoBackfillService>();
            _provider = services.BuildServiceProvider();
            Db = _provider.CreateScope().ServiceProvider.GetRequiredService<SportarrDbContext>();
            Service = _provider.GetRequiredService<MediaInfoBackfillService>();
        }

        public SportarrDbContext Db { get; }
        public MediaInfoBackfillService Service { get; }

        public async Task<int> AddFileAsync(EventFile file)
        {
            var evt = new Event { Title = "UFC 9999", Sport = "Fighting", EventDate = DateTime.UtcNow };
            Db.Events.Add(evt);
            await Db.SaveChangesAsync();
            file.EventId = evt.Id;
            Db.EventFiles.Add(file);
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
            return file.Id;
        }

        public async Task<EventFile> ReadAsync(int id)
        {
            Db.ChangeTracker.Clear();
            return await Db.EventFiles.AsNoTracking().SingleAsync(f => f.Id == id);
        }

        public async ValueTask DisposeAsync() => await _provider.DisposeAsync();
    }

    private sealed class TempMedia : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "sportarr-media-info-" + Guid.NewGuid().ToString("N"));

        public TempMedia() => Directory.CreateDirectory(_directory);

        public string Write(string name)
        {
            var path = Path.Combine(_directory, name);
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
            return path;
        }

        public void Dispose()
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        }
    }
}

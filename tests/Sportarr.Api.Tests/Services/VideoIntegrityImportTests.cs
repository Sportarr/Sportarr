using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using System.Text;
using System.Text.Json;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue #517: NZBGet ends a bare .mkv post as FAILURE/HEALTH when one small
/// side file is missing, and pre-allocates the video at full size, so a
/// missing video article hides behind a full-size file. When the client
/// flagged missing articles, the import decode-checks the video before it
/// transfers it. The decode runs in the background: the import holds the row
/// until the result is cached, a whole video imports, a holed one is
/// blocklisted.
/// </summary>
public class VideoIntegrityImportTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "sportarr-517-import-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Fact]
    public async Task DamagedVideoFailsTheImport()
    {
        var checkedFiles = new List<string>();
        var service = NewService();
        service.VideoIntegrityCheck = path =>
        {
            checkedFiles.Add(path);
            return Task.FromResult(VideoIntegrityOutcome.Damaged);
        };

        var act = async () => await service.VerifyVideoIntegrityAsync("race.mkv", true);

        await act.Should().ThrowAsync<DownloadFailedException>();
        checkedFiles.Should().Equal("race.mkv");
    }

    [Theory]
    [InlineData(VideoIntegrityOutcome.Verified)]
    [InlineData(VideoIntegrityOutcome.Unavailable)]
    // A decode that outlived its budget says the host is slower than the
    // budget allows, not that the file is broken. Blocklisting on a timeout
    // would reproduce issue #517 on a healthy full-length event, so the
    // import proceeds; the checker has logged the warning.
    [InlineData(VideoIntegrityOutcome.TimedOut)]
    public async Task WholeOrUncheckableVideoImports(VideoIntegrityOutcome outcome)
    {
        var service = NewService();
        service.VideoIntegrityCheck = _ => Task.FromResult(outcome);

        var act = async () => await service.VerifyVideoIntegrityAsync("race.mkv", true);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task FlagOffSkipsTheCheck()
    {
        var ran = false;
        var service = NewService();
        service.VideoIntegrityCheck = _ =>
        {
            ran = true;
            return Task.FromResult(VideoIntegrityOutcome.Damaged);
        };

        await service.VerifyVideoIntegrityAsync("race.mkv", false);

        ran.Should().BeFalse(because: "only a client-flagged missing-articles download is checked");
    }

    // The decode runs in the background, so the first call finds it pending
    // and the import waits instead of blocking the monitor's poll loop on a
    // full ffmpeg decode.
    [Fact]
    public async Task PendingResultHoldsTheImportAsFileNotReady()
    {
        var decode = new TaskCompletionSource<VideoIntegrityOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = NewService(NewVerifier((_, _) => decode.Task));

        var act = async () => await service.VerifyVideoIntegrityAsync("race.mkv", true);

        var thrown = await act.Should().ThrowAsync<FileNotReadyException>();
        thrown.Which.Message.Should().Contain("Verifying video integrity",
            because: "the row's message tells the operator what the monitor waits for");
    }

    // The decode finishes damaged. The retry reuses the cached result and
    // fails the download; the check does not run again.
    [Fact]
    public async Task CachedDamagedResultFailsTheImportWithoutRunningTheCheckAgain()
    {
        var runs = 0;
        var verifier = NewVerifier((_, _) => { runs++; return Task.FromResult(VideoIntegrityOutcome.Damaged); });
        var service = NewService(verifier);

        var first = async () => await service.VerifyVideoIntegrityAsync("race.mkv", true);
        await first.Should().ThrowAsync<FileNotReadyException>(
            because: "the check is still running on its first call");

        await WaitUntilCachedAsync(verifier, "race.mkv");

        var second = async () => await service.VerifyVideoIntegrityAsync("race.mkv", true);
        await second.Should().ThrowAsync<DownloadFailedException>();

        runs.Should().Be(1, because: "the cached result is reused instead of decoding again");
    }

    // --- Wiring -------------------------------------------------------------
    // The tests above hand the flag to the verify step. These run the real
    // import: a FAILURE/HEALTH NZBGet history must reach the decode check
    // through GetDownloadPathAsync, and a manual import with an override path
    // must keep the flag off.

    [Fact]
    public async Task FlaggedNzbGetHistoryDecodesTheVideoBeforeImport()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: false);
        var client = await rig.Db.DownloadClients.SingleAsync();
        client.Type = DownloadClientType.NzbGet;
        await rig.Db.SaveChangesAsync();

        var folder = Path.Combine(Path.GetTempPath(), "sportarr-517-wiring-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var source = Path.Combine(folder, "UFC.9999.720p.WEB-DL.mkv");
            await File.WriteAllBytesAsync(source, Encoding.UTF8.GetBytes(new string('x', 4096)));
            rig.Transport.NzbGetHistoryJson = FlaggedHistoryJson(folder);

            var row = NewRow(client.Id, rig.Event.Id);
            rig.Db.DownloadQueue.Add(row);
            await rig.Db.SaveChangesAsync();

            var service = rig.Services.GetRequiredService<FileImportService>();
            var checkedFiles = new List<string>();
            service.VideoIntegrityCheck = path =>
            {
                checkedFiles.Add(path);
                return Task.FromResult(VideoIntegrityOutcome.Verified);
            };

            var history = await service.ImportDownloadAsync(row, overridePath: null, PostImportMode.Copy);

            history.Should().NotBeNull(because: "the whole video imports");
            checkedFiles.Should().Equal(new[] { source },
                "the FAILURE/HEALTH flag must reach the decode check before the transfer");
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task ManualImportWithOverridePathSkipsTheDecodeCheck()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: false);
        var client = await rig.Db.DownloadClients.SingleAsync();
        client.Type = DownloadClientType.NzbGet;
        await rig.Db.SaveChangesAsync();

        var folder = Path.Combine(Path.GetTempPath(), "sportarr-517-wiring-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var source = Path.Combine(folder, "UFC.9999.720p.WEB-DL.mkv");
            await File.WriteAllBytesAsync(source, Encoding.UTF8.GetBytes(new string('x', 4096)));
            rig.Transport.NzbGetHistoryJson = FlaggedHistoryJson(folder);

            var row = NewRow(client.Id, rig.Event.Id);
            rig.Db.DownloadQueue.Add(row);
            await rig.Db.SaveChangesAsync();

            var service = rig.Services.GetRequiredService<FileImportService>();
            var checkedFiles = new List<string>();
            service.VideoIntegrityCheck = path =>
            {
                checkedFiles.Add(path);
                return Task.FromResult(VideoIntegrityOutcome.Verified);
            };

            var history = await service.ImportDownloadAsync(row, source, PostImportMode.Copy);

            history.Should().NotBeNull();
            checkedFiles.Should().BeEmpty(
                because: "a manual import names its own file; the client's flag must not force a decode");
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    // The verify step under test touches only the verifier and the service
    // seam, so the service's other dependencies stay null.
    private static FileImportService NewService(VideoIntegrityVerifier? verifier = null) => new(
        null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
        null!, null!, null!, verifier!);

    private VideoIntegrityVerifier NewVerifier(Func<string, CancellationToken, Task<VideoIntegrityOutcome>> check)
    {
        Directory.CreateDirectory(_directory);
        var config = new ConfigService(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Sportarr:DataPath"] = _directory })
                .Build(),
            NullLogger<ConfigService>.Instance);
        var recorder = new FFmpegRecorderService(NullLogger<FFmpegRecorderService>.Instance, config, null!);
        return new VideoIntegrityVerifier(config, recorder, Mock.Of<IHostApplicationLifetime>(),
            NullLogger<VideoIntegrityVerifier>.Instance)
        {
            CheckAsync = check
        };
    }

    private static async Task WaitUntilCachedAsync(VideoIntegrityVerifier verifier, string path)
    {
        // The check finishes on a background task; poll until its outcome is cached.
        for (var attempt = 0; attempt < 500; attempt++)
        {
            if (verifier.GetOrStart(path) is { } outcome) return;
            await Task.Delay(10);
        }
        throw new TimeoutException("The background video integrity check never finished.");
    }

    private static DownloadQueueItem NewRow(int clientId, int eventId) => new()
    {
        EventId = eventId,
        Title = "UFC.9999.720p.WEB-DL",
        DownloadId = "1",
        Quality = "WEBDL-720p",
        Protocol = "Usenet",
        Status = DownloadStatus.Completed,
        DownloadClientId = clientId,
    };

    private static string FlaggedHistoryJson(string destDir) => JsonSerializer.Serialize(new[]
    {
        new
        {
            NZBID = 1,
            Name = "UFC.9999.720p.WEB-DL",
            Status = "FAILURE/HEALTH",
            DeleteStatus = "NONE",
            ParStatus = "NONE",
            UnpackStatus = "NONE",
            MoveStatus = "NONE",
            ScriptStatus = "NONE",
            DestDir = destDir,
            Category = "sportarr",
            FileSizeLo = 4096L,
            FileSizeHi = 0L,
            HistoryTime = 0,
        }
    });
}

using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Helpers;
using Xunit;

namespace Sportarr.Api.Tests.Helpers;

/// <summary>
/// The decode budget scales with the file, not a flat cap. ffmpeg decodes
/// H.264 1080p at roughly 1-3x realtime, so a full-length event used to
/// outlast a 10-minute timeout and the check returned Unavailable: the
/// holed video imported with no check having run. Twice the probed duration
/// lets a whole two-hour game finish decoding. An unknown duration is sized
/// to the file's bytes, so a long event does not outlast a flat floor either.
/// </summary>
public class VideoIntegrityCheckerTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "sportarr-517-checker-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Fact]
    public void FullLengthEventGetsADurationScaledBudget()
    {
        // The issue's 90-minute event: the old flat 10-minute cap could never
        // finish decoding it.
        VideoIntegrityChecker.ComputeDecodeBudget(TimeSpan.FromMinutes(90), 0)
            .Should().Be(TimeSpan.FromMinutes(180));
    }

    [Fact]
    public void TwoHourGameFitsTheCeiling()
    {
        VideoIntegrityChecker.ComputeDecodeBudget(TimeSpan.FromHours(2), 0)
            .Should().Be(TimeSpan.FromHours(4));
    }

    [Fact]
    public void VeryLongFileIsClampedToTheCeiling()
    {
        VideoIntegrityChecker.ComputeDecodeBudget(TimeSpan.FromHours(6), 0)
            .Should().Be(TimeSpan.FromHours(4));
    }

    [Fact]
    public void ShortClipKeepsTheFloor()
    {
        VideoIntegrityChecker.ComputeDecodeBudget(TimeSpan.FromMinutes(2), 0)
            .Should().Be(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void UnknownDurationSizedToTheFile()
    {
        // 450 MB at the assumed 1 Mbps minimum, twice the slow-decode
        // allowance: a two-hour event whose container ffprobe cannot parse
        // must not fall back to the 10-minute floor.
        VideoIntegrityChecker.ComputeDecodeBudget(null, 450_000_000)
            .Should().Be(TimeSpan.FromHours(2));
    }

    [Fact]
    public void UnknownDurationOnALongFileIsClampedToTheCeiling()
    {
        VideoIntegrityChecker.ComputeDecodeBudget(null, 900_000_000)
            .Should().Be(TimeSpan.FromHours(4));
    }

    [Fact]
    public void SmallUnknownFileKeepsTheFloor()
    {
        VideoIntegrityChecker.ComputeDecodeBudget(null, 1_000_000)
            .Should().Be(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void UnknownDurationAndSizeKeepsTheFloor()
    {
        VideoIntegrityChecker.ComputeDecodeBudget(null, 0).Should().Be(TimeSpan.FromMinutes(10));
        VideoIntegrityChecker.ComputeDecodeBudget(TimeSpan.Zero, 0).Should().Be(TimeSpan.FromMinutes(10));
    }

    // --- Issue #517: what a non-zero ffmpeg exit means -----------------------
    // The decode maps the video stream only. -xerror stops on the first error
    // from any decoded stream, so a bad packet in a commentary audio track, a
    // subtitle or a data track must not exit non-zero and blocklist a release
    // whose video is whole.

    [Fact]
    public async Task TheDecodeMapsTheVideoStreamOnly()
    {
        var video = NewVideoFile();
        var argsFile = Path.Combine(_directory, "ffmpeg-args.txt");
        var ffmpeg = FakeFfmpeg(argsFile, exitCode: 0, stderr: null);

        var outcome = await VideoIntegrityChecker.CheckAsync(video, ffmpeg, FakeFfprobe(), NullLogger.Instance);

        outcome.Should().Be(VideoIntegrityOutcome.Verified);
        var args = await File.ReadAllLinesAsync(argsFile);
        var mapIndex = Array.IndexOf(args, "-map");
        mapIndex.Should().BeGreaterThan(-1,
            because: "only the video stream may be decoded, so a side stream's errors cannot fail the check");
        args[mapIndex + 1].Should().Be("0:v:0");
    }

    [Fact]
    public async Task NoVideoStreamIsUnavailableNotDamaged()
    {
        var video = NewVideoFile();
        var ffmpeg = FakeFfmpeg(Path.Combine(_directory, "ffmpeg-args-2.txt"), exitCode: 1,
            stderr: "Stream map '0:v:0' matches no streams.\nTo ignore this, add a trailing '?' to the map.");

        var outcome = await VideoIntegrityChecker.CheckAsync(video, ffmpeg, FakeFfprobe(), NullLogger.Instance);

        outcome.Should().Be(VideoIntegrityOutcome.Unavailable,
            because: "a file with no video stream has nothing to decode-check, and that is not damage");
    }

    [Fact]
    public async Task VideoStreamErrorsStillMeanDamaged()
    {
        var video = NewVideoFile();
        var ffmpeg = FakeFfmpeg(Path.Combine(_directory, "ffmpeg-args-3.txt"), exitCode: 1,
            stderr: "[h264 @ 0x55f1c04] non-existing PPS 0 referenced\n[h264 @ 0x55f1c04] decode_slice_header error");

        var outcome = await VideoIntegrityChecker.CheckAsync(video, ffmpeg, FakeFfprobe(), NullLogger.Instance);

        outcome.Should().Be(VideoIntegrityOutcome.Damaged,
            because: "a video stream error is the damage the check exists to catch");
    }

    private string NewVideoFile()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "race.mkv");
        File.WriteAllBytes(path, new byte[1024]);
        return path;
    }

    // The fake records its arguments, prints the chosen stderr through a
    // quoted heredoc (verbatim, quotes and all) and exits with the chosen
    // code.
    private string FakeFfmpeg(string argsFile, int exitCode, string? stderr)
    {
        Directory.CreateDirectory(_directory);
        var script = new StringBuilder("#!/bin/sh\n");
        script.Append("printf '%s\\n' \"$@\" > '").Append(argsFile).Append("'\n");
        if (stderr != null)
            script.Append("cat <<'E2E517EOF' >&2\n").Append(stderr).Append("\nE2E517EOF\n");
        script.Append("exit ").Append(exitCode).Append('\n');
        return WriteScript("fake-ffmpeg.sh", script.ToString());
    }

    // The duration probe reads the container header only.
    private string FakeFfprobe() => WriteScript("fake-ffprobe.sh", "#!/bin/sh\nprintf '120.0\\n'\n");

    private string WriteScript(string name, string content)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, content);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}

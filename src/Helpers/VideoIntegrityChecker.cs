using System.Diagnostics;
using System.Globalization;
using Sportarr.Api.Services;

namespace Sportarr.Api.Helpers;

/// <summary>
/// Decode-checks a video file with ffmpeg so an import does not transfer a
/// file with holes in it. NZBGet pre-allocates the video at its full expected
/// size (DirectWrite) and ends the post as FAILURE/HEALTH when articles are
/// missing, so file size and history statuses cannot tell a whole video from
/// one with a missing piece. A full decode of the video stream is the only
/// check that does.
/// </summary>
public static class VideoIntegrityChecker
{
    // ffmpeg decodes H.264 1080p at roughly 1-3x realtime, so a full-length
    // game outlasts any flat cap. The budget is twice the probed duration:
    // slow decodes still finish, and a hung decode still ends. -xerror stops
    // a damaged file at the first bad frame, so the timeout mostly guards a
    // hung mount.
    private const double SlowDecodeAllowance = 2.0;

    // With no probed duration the budget is sized to the file: assume at
    // least 1 Mbps and keep the same slow-decode allowance, so a long
    // flagged event does not outlast a flat floor.
    private const double MinAssumedBitrateBytesPerSecond = 125_000;

    private static readonly TimeSpan MinDecodeBudget = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MaxDecodeBudget = TimeSpan.FromHours(4);

    // The duration probe reads the container header only, so it is quick even
    // for a multi-gigabyte file.
    private static readonly TimeSpan DurationProbeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Returns Verified when ffmpeg decoded the whole video stream without
    /// an error, Damaged when the video stream reported one, TimedOut when
    /// the decode outlived its budget, and Unavailable when the check could
    /// not run (ffmpeg missing, or the file holds no video stream). Only
    /// Damaged blocks an import: a timeout, a missing ffmpeg or a missing
    /// video stream does not prove the video is damaged, and failing the
    /// download on any of them would blocklist a healthy release, which is
    /// the symptom issue #517 reported. The checker logs the other cases.
    /// The caller passes the ffmpeg and ffprobe executables to run, resolved
    /// the same way FFmpegKeyframeSampler resolves them.
    /// </summary>
    public static async Task<VideoIntegrityOutcome> CheckAsync(
        string filePath,
        string ffmpegPath,
        string ffprobePath,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        var duration = await ProbeDurationAsync(filePath, ffprobePath, cancellationToken);
        long fileBytes;
        try { fileBytes = new FileInfo(filePath).Length; }
        catch { fileBytes = 0; }
        var budget = ComputeDecodeBudget(duration, fileBytes);
        if (duration == null)
        {
            logger.LogDebug("[Import] Duration probe gave nothing for '{Path}'; the decode budget is sized to the file's {Bytes} bytes",
                filePath, fileBytes);
        }

        // ArgumentList, never an interpolated Arguments string: a quote in a
        // filename would otherwise split into extra arguments (same rule as
        // MediaFileInspector).
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-xerror");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(filePath);
        // Video stream only, the keyframe sampler's map. -xerror stops on the
        // first error from any decoded stream, so one bad packet in a
        // commentary audio track, a subtitle or a data track would exit
        // non-zero and blocklist a release whose video is whole.
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:v:0");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("null");
        psi.ArgumentList.Add("-");

        try
        {
            using var process = new Process { StartInfo = psi };
            process.Start();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(budget);

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                if (cancellationToken.IsCancellationRequested) throw;
                logger.LogWarning("[Import] Video integrity check timed out after {Minutes} minutes for '{Path}'; the file stays unverified",
                    budget.TotalMinutes, filePath);
                return VideoIntegrityOutcome.TimedOut;
            }

            await stdoutTask;
            var stderr = await stderrTask;

            if (process.ExitCode != 0)
            {
                // No video stream means nothing to decode-check. That is not
                // damage; the import proceeds, as FFmpegKeyframeSampler
                // treats its own no-video capture.
                if (FFmpegKeyframeSampler.MeansNoVideo(stderr))
                {
                    logger.LogWarning("[Import] '{Path}' holds no video stream; the decode check skipped it",
                        filePath);
                    return VideoIntegrityOutcome.Unavailable;
                }

                logger.LogWarning("[Import] Video integrity check found errors in '{Path}': {Err}",
                    filePath, Truncate(stderr));
                return VideoIntegrityOutcome.Damaged;
            }

            return VideoIntegrityOutcome.Verified;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            logger.LogWarning("[Import] FFmpeg could not be started ({Path}); video integrity check skipped for '{File}'", ffmpegPath, filePath);
            return VideoIntegrityOutcome.Unavailable;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Import] Video integrity check could not run for '{Path}'", filePath);
            return VideoIntegrityOutcome.Unavailable;
        }
    }

    /// <summary>
    /// Decode budget for one file. Twice the probed duration covers decodes
    /// slower than realtime; short clips keep the floor and very long files
    /// keep the ceiling. An unknown duration is sized to the file's bytes at
    /// an assumed minimum bitrate, so a long event does not outlast a flat
    /// floor on a host whose ffprobe cannot parse the container.
    /// </summary>
    internal static TimeSpan ComputeDecodeBudget(TimeSpan? duration, long fileBytes)
    {
        TimeSpan budget;
        if (duration is TimeSpan probed && probed > TimeSpan.Zero)
            budget = TimeSpan.FromSeconds(probed.TotalSeconds * SlowDecodeAllowance);
        else
            budget = TimeSpan.FromSeconds(fileBytes / MinAssumedBitrateBytesPerSecond * SlowDecodeAllowance);

        if (budget < MinDecodeBudget) return MinDecodeBudget;
        return budget > MaxDecodeBudget ? MaxDecodeBudget : budget;
    }

    /// <summary>
    /// Reads the container duration with ffprobe. Returns null when ffprobe
    /// is missing, the probe times out, or the value will not parse; the
    /// caller then sizes the budget to the file instead.
    /// </summary>
    private static async Task<TimeSpan?> ProbeDurationAsync(string filePath, string ffprobePath, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffprobePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("format=duration");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
        psi.ArgumentList.Add(filePath);

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(DurationProbeTimeout);

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                if (cancellationToken.IsCancellationRequested) throw;
                return null;
            }

            var stdout = await stdoutTask;
            await stderrTask;

            if (process.ExitCode != 0) return null;

            if (double.TryParse(stdout.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
                return TimeSpan.FromSeconds(seconds);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string Truncate(string s) =>
        s.Length <= 300 ? s : s.Substring(0, 300) + "…";
}

/// <summary>How one video integrity check ended.</summary>
public enum VideoIntegrityOutcome
{
    /// <summary>ffmpeg decoded the whole video stream without an error.</summary>
    Verified,
    /// <summary>The video stream reported at least one error; the file has a hole or corrupt data.</summary>
    Damaged,
    /// <summary>The decode outlived its budget. The file stays unverified; the import proceeds on the checker's warning.</summary>
    TimedOut,
    /// <summary>The check could not run (ffmpeg missing, or no video stream to check). The import proceeds unverified.</summary>
    Unavailable,
}
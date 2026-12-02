using System.Diagnostics;
using System.Text.Json;

namespace Sportarr.Api.Services;

/// <summary>
/// Reads codec / resolution / language metadata directly from a video file
/// using ffprobe (bundled with ffmpeg, present in the Docker image).
///
/// Sits as the third tier of the parser pipeline: regex (filename) -> extension
/// hint -> THIS, the actual file-binary inspection. It reads only the
/// fields Sportarr actually consumes.
/// </summary>
public class MediaFileInspector
{
    private readonly ILogger<MediaFileInspector> _logger;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);

    // A missing ffprobe gives the same error for every file. One warning is enough.
    private static int _missingBinaryWarned;

    // File.Exists cannot be cancelled. On a hung mount each check holds a
    // thread until the mount answers, so only a few checks run at once.
    private static readonly SemaphoreSlim ExistsGate = new(4, 4);
    internal const int TimeoutsBeforeCoolDown = 3;
    internal static readonly TimeSpan CoolDown = TimeSpan.FromMinutes(2);
    private static int _consecutiveTimeouts;
    private static long _coolDownUntilTicks;

    /// <summary>
    /// How the last InspectAsync call on this instance ended. The backfill
    /// reads it to stop when ffprobe is missing or a mount hangs.
    /// </summary>
    public virtual MediaProbeOutcome LastOutcome { get; private set; }

    public MediaFileInspector(ILogger<MediaFileInspector> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Inspect a file with ffprobe. Returns null when ffprobe is unavailable,
    /// the path doesn't exist, or the binary couldn't be parsed. Never throws —
    /// callers treat null as "no augmentation, fall back to filename parsing".
    /// Tests override it to give a probe result without ffprobe.
    /// </summary>
    public virtual async Task<MediaFileInspection?> InspectAsync(string filePath, CancellationToken cancellationToken = default)
    {
        LastOutcome = MediaProbeOutcome.Unreadable;
        if (string.IsNullOrEmpty(filePath))
            return null;

        // After repeated timeouts the mount is taken as hung for a while.
        // Each check then fails at once, so no more threads wait on it.
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _coolDownUntilTicks))
        {
            LastOutcome = MediaProbeOutcome.TimedOut;
            return null;
        }

        var exists = await FileExistsWithTimeoutAsync(filePath, cancellationToken);
        if (exists == null)
            return null;
        if (exists == false)
        {
            _logger.LogDebug("[MediaInfo] Skipping inspect: path does not exist '{Path}'", filePath);
            return null;
        }

        // ArgumentList, never an interpolated Arguments string: a quote in a
        // filename would otherwise split into extra arguments (same rule as
        // FFmpegStreamService).
        var psi = new ProcessStartInfo
        {
            FileName = "ffprobe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-print_format");
        psi.ArgumentList.Add("json");
        psi.ArgumentList.Add("-show_streams");
        psi.ArgumentList.Add("-show_format");
        psi.ArgumentList.Add(filePath);

        try
        {
            using var process = new Process { StartInfo = psi };
            process.Start();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ProbeTimeout);

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                if (cancellationToken.IsCancellationRequested)
                {
                    // The caller stopped. That says nothing about the mount.
                    LastOutcome = MediaProbeOutcome.Unreadable;
                    return null;
                }
                _logger.LogWarning("[MediaInfo] ffprobe timed out after {Seconds}s for '{Path}'", ProbeTimeout.TotalSeconds, filePath);
                NoteTimeout();
                return null;
            }

            if (process.ExitCode != 0)
            {
                var err = await stderrTask;
                _logger.LogDebug("[MediaInfo] ffprobe exit {Code} for '{Path}': {Err}", process.ExitCode, filePath, Truncate(err, 300));
                return null;
            }

            var stdout = await stdoutTask;
            Interlocked.Exchange(ref _consecutiveTimeouts, 0);
            var parsed = ParseProbeJson(stdout, filePath);
            if (parsed != null) LastOutcome = MediaProbeOutcome.Read;
            return parsed;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            LastOutcome = MediaProbeOutcome.BinaryMissing;
            if (Interlocked.Exchange(ref _missingBinaryWarned, 1) == 0)
                _logger.LogWarning("[MediaInfo] ffprobe not available on PATH ({Msg}). File metadata inspection disabled.", ex.Message);
            else
                _logger.LogDebug("[MediaInfo] ffprobe not available on PATH ({Msg})", ex.Message);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[MediaInfo] ffprobe failed for '{Path}'", filePath);
            return null;
        }
    }

    /// <summary>
    /// File.Exists under the probe timeout. Returns null when the check timed
    /// out or the caller stopped. The probe uses the same rule: a timeout
    /// counts toward the cool-down, a caller stop does not.
    /// </summary>
    private async Task<bool?> FileExistsWithTimeoutAsync(string filePath, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ExistsGate.WaitAsync(ProbeTimeout, cancellationToken))
            {
                _logger.LogWarning("[MediaInfo] Every file check slot is busy. A mount may be hung. Skipping '{Path}'", filePath);
                NoteTimeout();
                return null;
            }
        }
        catch (OperationCanceledException)
        {
            LastOutcome = MediaProbeOutcome.Unreadable;
            return null;
        }

        // The slot is given back when the check ends, not when the wait
        // ends, so a hung check keeps its slot.
        var check = Task.Run(() =>
        {
            try { return File.Exists(filePath); }
            finally { ExistsGate.Release(); }
        });
        try
        {
            var exists = await check.WaitAsync(ProbeTimeout, cancellationToken);
            Interlocked.Exchange(ref _consecutiveTimeouts, 0);
            return exists;
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("[MediaInfo] The file check timed out after {Seconds}s for '{Path}'", ProbeTimeout.TotalSeconds, filePath);
            NoteTimeout();
            return null;
        }
        catch (OperationCanceledException)
        {
            LastOutcome = MediaProbeOutcome.Unreadable;
            return null;
        }
    }

    private void NoteTimeout()
    {
        LastOutcome = MediaProbeOutcome.TimedOut;
        if (Interlocked.Increment(ref _consecutiveTimeouts) < TimeoutsBeforeCoolDown) return;
        Interlocked.Exchange(ref _consecutiveTimeouts, 0);
        Interlocked.Exchange(ref _coolDownUntilTicks, DateTime.UtcNow.Add(CoolDown).Ticks);
        _logger.LogWarning("[MediaInfo] {Count} file checks in a row timed out. Skipping file checks for {Minutes} minutes.",
            TimeoutsBeforeCoolDown, CoolDown.TotalMinutes);
    }

    internal MediaFileInspection? ParseProbeJson(string json, string filePath)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            int? width = null;
            int? height = null;
            string? videoCodec = null;
            string? audioCodec = null;
            var languages = new List<string>();

            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in streams.EnumerateArray())
                {
                    var codecType = s.TryGetProperty("codec_type", out var ct) ? ct.GetString() : null;
                    if (codecType == "video" && videoCodec == null)
                    {
                        videoCodec = s.TryGetProperty("codec_name", out var cn) ? cn.GetString() : null;
                        if (s.TryGetProperty("width", out var w) && w.TryGetInt32(out var iw)) width = iw;
                        if (s.TryGetProperty("height", out var h) && h.TryGetInt32(out var ih)) height = ih;
                    }
                    else if (codecType == "audio")
                    {
                        if (audioCodec == null)
                            audioCodec = s.TryGetProperty("codec_name", out var cn) ? cn.GetString() : null;

                        if (s.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
                        {
                            if (tags.TryGetProperty("language", out var lang))
                            {
                                var l = lang.GetString();
                                if (!string.IsNullOrWhiteSpace(l) && l != "und" &&
                                    !languages.Contains(l, StringComparer.OrdinalIgnoreCase))
                                {
                                    languages.Add(l);
                                }
                            }
                        }
                    }
                }
            }

            // Embedded sportarr id (docs/RELEASE_NAMING.md): a Matroska
            // global tag named SPORTARR carrying "ev-XXXXXXX". ffprobe
            // surfaces global/segment tags under format.tags, and the value
            // is normalized so a malformed tag reads as absent.
            string? sportarrId = null;
            if (root.TryGetProperty("format", out var format) &&
                format.TryGetProperty("tags", out var formatTags) &&
                formatTags.ValueKind == JsonValueKind.Object)
            {
                foreach (var tag in formatTags.EnumerateObject())
                {
                    if (IsSportarrTagKey(tag.Name))
                    {
                        sportarrId = Sportarr.Api.Helpers.SportarrIdToken.Normalize(tag.Value.GetString());
                        break;
                    }
                }
            }

            TimeSpan? duration = null;
            if (root.TryGetProperty("format", out var formatForDuration) &&
                formatForDuration.TryGetProperty("duration", out var durationProp))
            {
                var durationStr = durationProp.ValueKind == JsonValueKind.String
                    ? durationProp.GetString()
                    : durationProp.ValueKind == JsonValueKind.Number ? durationProp.GetRawText() : null;
                if (double.TryParse(durationStr, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
                {
                    duration = TimeSpan.FromSeconds(seconds);
                }
            }

            // This name goes to the file record. The tokens below are for
            // file names, so they keep their old form.
            var fileAudioCodec = Sportarr.Api.Helpers.MediaInfoNames.AudioCodec(audioCodec);

            // Map ffprobe codec_name to Sportarr's verbose codec form
            videoCodec = NormalizeVideoCodec(videoCodec);
            audioCodec = NormalizeAudioCodec(audioCodec);

            // Map width/height to a verbose resolution string consistent with MediaFileParser output
            string? resolution = MapDimensionsToResolution(width, height);
            string? source = (resolution != null) ? "HDTV" : null;
            // ffprobe alone can't tell BluRay vs WEB-DL vs HDTV — the file is just bytes.
            // We assign "HDTV" as the conservative source-bucket so the resulting Quality
            // string is parseable downstream. Filename parsing should still beat this when
            // it has a real source token to offer.

            return new MediaFileInspection
            {
                FilePath = filePath,
                Width = width,
                Height = height,
                Resolution = resolution,
                Source = source,
                VideoCodec = videoCodec,
                AudioCodec = audioCodec,
                FileAudioCodec = fileAudioCodec,
                Languages = Sportarr.Api.Helpers.MediaInfoNames.LanguageNames(languages),
                SportarrId = sportarrId,
                Duration = duration
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[MediaInfo] Failed to parse ffprobe JSON for '{Path}'", filePath);
            return null;
        }
    }

    private static string? MapDimensionsToResolution(int? width, int? height)
    {
        if (width is null || height is null) return null;

        // Resolution is a line count, and comparing the width against
        // widescreen widths got broadcast sports wrong in both directions.
        // Anamorphic HD arrives 1440 wide by 1080 lines and was filed as 720p,
        // so the library recorded a lower quality than the file actually has
        // and the upgrade hunt went looking for something it already had.
        // Letterboxed 1080p arrives 1920 by 800 and would be filed as 720p by
        // lines alone. Taking the larger of the real line count and the line
        // count a widescreen frame of that width implies reads both correctly.
        var lines = Math.Max(
            Math.Min(width.Value, height.Value),
            (int)Math.Round(Math.Max(width.Value, height.Value) * 9.0 / 16.0));

        return lines switch
        {
            >= 2160 => "2160P",
            >= 1080 => "1080P",
            >= 720 => "720P",
            >= 576 => "576P",
            >= 540 => "540P",
            >= 480 => "480P",
            >= 360 => "360P",
            _ => null
        };
    }

    private static string? NormalizeVideoCodec(string? codecName)
    {
        if (string.IsNullOrEmpty(codecName)) return null;
        return codecName.ToLowerInvariant() switch
        {
            "h264" or "avc" or "avc1" => "x264",
            "hevc" or "h265" => "x265",
            "av1" => "AV1",
            "vp9" => "VP9",
            "mpeg2video" or "mpeg2" => "MPEG2",
            "mpeg4" or "xvid" or "divx" => "XviD",
            _ => codecName.ToUpperInvariant()
        };
    }

    private static string? NormalizeAudioCodec(string? codecName)
    {
        if (string.IsNullOrEmpty(codecName)) return null;
        return codecName.ToLowerInvariant() switch
        {
            "aac" => "AAC",
            "ac3" => "AC3",
            "eac3" => "E-AC-3",
            "dts" => "DTS",
            "truehd" => "TrueHD",
            "flac" => "FLAC",
            "mp3" => "MP3",
            "opus" => "Opus",
            _ => codecName.ToUpperInvariant()
        };
    }

    /// <summary>
    /// Match a format.tags key against the SPORTARR tag name, tolerating
    /// ffmpeg's Matroska key flattening: an optional TargetType string or
    /// nested SimpleTag parent becomes a "PREFIX/" path ("MOVIE/SPORTARR"),
    /// and a non-default TagLanguage appends a "-lng" suffix
    /// ("SPORTARR-eng"). Casing varies by muxer.
    /// </summary>
    internal static bool IsSportarrTagKey(string key)
    {
        var name = key;
        var slash = name.LastIndexOf('/');
        if (slash >= 0) name = name[(slash + 1)..];
        var dash = name.IndexOf('-');
        if (dash > 0) name = name[..dash];
        return name.Equals("SPORTARR", StringComparison.OrdinalIgnoreCase);
    }

    private static string Truncate(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : s.Substring(0, max) + "…";
    }
}

/// <summary>How one probe ended.</summary>
public enum MediaProbeOutcome
{
    /// <summary>No probe ran.</summary>
    None = 0,
    /// <summary>ffprobe read the file.</summary>
    Read,
    /// <summary>The file is missing, or ffprobe could not read it.</summary>
    Unreadable,
    /// <summary>ffprobe did not finish in time.</summary>
    TimedOut,
    /// <summary>ffprobe is not installed.</summary>
    BinaryMissing,
}

public class MediaFileInspection
{
    public required string FilePath { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? Resolution { get; set; }
    public string? Source { get; set; }
    public string? VideoCodec { get; set; }
    public string? AudioCodec { get; set; }

    /// <summary>The audio codec in the names that the file record keeps,
    /// such as "AAC" or "AC-3". AudioCodec above is the file naming token.</summary>
    public string? FileAudioCodec { get; set; }

    /// <summary>English names of the audio track languages, such as "English".</summary>
    public List<string> Languages { get; set; } = new();

    /// <summary>Media duration read from ffprobe's format.duration, or null
    /// when ffprobe couldn't determine it. Used to reject sample/trailer
    /// clips a download client's post-processing left behind.</summary>
    public TimeSpan? Duration { get; set; }

    /// <summary>Canonical sportarr id ("ev-XXXXXXX"/"lg-XXXXXX") read from the
    /// file's embedded SPORTARR global tag, or null when absent/invalid.
    /// Survives any rename, so it matches files whose names carry nothing.</summary>
    public string? SportarrId { get; set; }
}

using System.Collections.Concurrent;
using Sportarr.Api.Helpers;

namespace Sportarr.Api.Services;

/// <summary>
/// Runs the video integrity decode check in the background and caches every
/// finished outcome. The download monitor imports one download at a time, so
/// a full ffmpeg decode inside the import would stall every other download's
/// status, failure handling and import. NZBGet ends a bare .mkv post as
/// FAILURE/HEALTH when one small side file is missing (issue #517); the
/// import decode-checks the video before it transfers it, and this service
/// keeps that decode off the monitor's poll loop. The first call for one
/// file state starts the check once, later calls reuse the finished result,
/// and a retry after a later import error does not decode the same file
/// twice.
/// </summary>
public class VideoIntegrityVerifier
{
    // A finished outcome stays cached this long, then the entry is dropped so
    // the cache stays small. A re-import of the same unchanged file within
    // the window reuses the result.
    private static readonly TimeSpan EntryLifetime = TimeSpan.FromHours(24);

    private readonly ConfigService _configService;
    private readonly FFmpegRecorderService _recorder;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<VideoIntegrityVerifier> _logger;
    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly object _gate = new();

    /// <summary>
    /// Test seam: replaces the ffmpeg decode check.
    /// </summary>
    internal Func<string, CancellationToken, Task<VideoIntegrityOutcome>>? CheckAsync { get; set; }

    public VideoIntegrityVerifier(
        ConfigService configService,
        FFmpegRecorderService recorder,
        IHostApplicationLifetime lifetime,
        ILogger<VideoIntegrityVerifier> logger)
    {
        _configService = configService;
        _recorder = recorder;
        _lifetime = lifetime;
        _logger = logger;
    }

    /// <summary>
    /// The finished outcome for the file as it stands now, or null while the
    /// background check runs. The first call for one file state starts the
    /// check; every later call reuses it. The check is cancelled with app
    /// shutdown.
    /// </summary>
    public VideoIntegrityOutcome? GetOrStart(string path)
    {
        PruneExpired();

        var key = BuildKey(path);
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                // A completed task's outcome write is visible before
                // IsCompleted reads true.
                return existing.Check.IsCompleted ? existing.Outcome : null;
            }

            // Store before starting, so a check cancelled at once finds its
            // own entry to remove instead of leaving a half result behind.
            var entry = new Entry();
            _entries[key] = entry;
            entry.Check = Task.Run(() => RunCheckAsync(key, path, entry));
            return null;
        }
    }

    private async Task RunCheckAsync(string key, string path, Entry entry)
    {
        try
        {
            entry.Outcome = await RunCheckCoreAsync(path);
        }
        catch (OperationCanceledException)
        {
            // App shutdown cancelled the decode. Drop the entry so a later
            // start re-checks instead of reading a half result.
            lock (_gate) _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Import] Video integrity check could not run for '{Path}'", path);
            entry.Outcome = VideoIntegrityOutcome.Unavailable;
        }
        entry.FinishedAtUtc = DateTime.UtcNow;
    }

    private async Task<VideoIntegrityOutcome> RunCheckCoreAsync(string path)
    {
        var seam = CheckAsync;
        if (seam != null)
            return await seam(path, _lifetime.ApplicationStopping);

        var ffmpeg = ResolveFfmpeg();
        if (string.IsNullOrEmpty(ffmpeg))
        {
            _logger.LogWarning("[Import] FFmpeg was not found; the video integrity check cannot run for '{Path}'", path);
            return VideoIntegrityOutcome.Unavailable;
        }

        return await VideoIntegrityChecker.CheckAsync(path, ffmpeg, ResolveFfprobe(ffmpeg), _logger, _lifetime.ApplicationStopping);
    }

    // The same resolution as FFmpegKeyframeSampler: the configured
    // DvrFfmpegPath wins, then the recorder's auto-detection.
    private string? ResolveFfmpeg()
    {
        var configured = _configService.GetConfigAsync().GetAwaiter().GetResult().DvrFfmpegPath?.Trim();
        if (!string.IsNullOrEmpty(configured) && File.Exists(configured))
            return configured;
        return _recorder.GetFFmpegPath();
    }

    // ffprobe next to the resolved ffmpeg; the bare name is the fallback.
    private static string ResolveFfprobe(string ffmpeg)
    {
        var folder = Path.GetDirectoryName(ffmpeg);
        if (!string.IsNullOrEmpty(folder))
        {
            foreach (var candidate in new[] { "ffprobe.exe", "ffprobe" })
            {
                var nextTo = Path.Combine(folder, candidate);
                if (File.Exists(nextTo)) return nextTo;
            }
        }
        return "ffprobe";
    }

    // Full path plus the file's length and last write time: a changed file
    // gets a fresh check, an unchanged one reuses the cached outcome.
    private static string BuildKey(string path)
    {
        var full = Path.GetFullPath(path);
        try
        {
            var info = new FileInfo(full);
            return $"{full}|{info.Length}|{info.LastWriteTimeUtc:O}";
        }
        catch (Exception)
        {
            // The file cannot be stat'ed (gone, or no access). The key falls
            // back to the path so one stray call cannot start two decodes.
            return full;
        }
    }

    private void PruneExpired()
    {
        var cutoff = DateTime.UtcNow - EntryLifetime;
        foreach (var pair in _entries)
        {
            if (pair.Value.FinishedAtUtc != default && pair.Value.FinishedAtUtc < cutoff)
                _entries.TryRemove(pair);
        }
    }

    private sealed class Entry
    {
        public Task Check = Task.CompletedTask;
        public VideoIntegrityOutcome Outcome;
        public DateTime FinishedAtUtc;
    }
}

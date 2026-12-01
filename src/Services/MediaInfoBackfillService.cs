using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Sportarr.Api.Data;
using Sportarr.Api.Models;

namespace Sportarr.Api.Services;

/// <summary>
/// Probes library files that have no stored codec or language values, and
/// stores what the probe reads.
///
/// Older import paths stored no audio codec and no languages, so files
/// imported before this service existed have empty values. The disk scan and
/// the API reads ask this service for those files. It probes one file at a
/// time with a pause between files, so a large library fills in over time
/// and does not start hundreds of ffprobe processes at once.
///
/// Each file is probed at most once while the app runs. A file that the probe
/// cannot read, or that has no audio track, is not probed again until the
/// next start. After a restart such files are probed once more, which costs
/// one probe per file and no more.
/// </summary>
public class MediaInfoBackfillService : BackgroundService
{
    /// <summary>The most files that can wait for a probe.</summary>
    internal const int QueueCapacity = 5000;

    /// <summary>The most files that one disk scan asks for.</summary>
    internal const int ScanBatchSize = 1000;

    /// <summary>The rows that one candidate query reads.</summary>
    internal const int CandidatePageSize = 500;

    /// <summary>Pages in a row that queue nothing, after which a walk stops.</summary>
    internal const int IdlePagesBeforeStop = 3;

    /// <summary>The pause after each probe.</summary>
    private static readonly TimeSpan PauseBetweenProbes = TimeSpan.FromMilliseconds(250);

    /// <summary>Timeouts in a row after which the backfill stops.</summary>
    internal const int TimeoutsBeforeStop = 3;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<MediaInfoBackfillService> _logger;
    private readonly Channel<int> _queue = Channel.CreateBounded<int>(new BoundedChannelOptions(QueueCapacity)
    {
        // With Wait, TryWrite on a full queue returns false and does not block.
        // DropWrite reports success for an item that it drops, which left the
        // id marked as waiting for good.
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
    });
    private readonly ConcurrentDictionary<int, byte> _waiting = new();
    private readonly ConcurrentDictionary<int, byte> _attempted = new();
    private int _consecutiveTimeouts;
    private int _stopped;

    /// <summary>
    /// True after ffprobe was missing, or after several probes in a row timed
    /// out. The backfill then does no more probes until the app restarts.
    /// </summary>
    internal bool Stopped => Volatile.Read(ref _stopped) == 1;

    public MediaInfoBackfillService(IServiceScopeFactory scopeFactory, ILogger<MediaInfoBackfillService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <summary>
    /// Ask for a probe of one file. Returns false when the file already
    /// waits, was already probed, or the queue is full. Never blocks.
    /// </summary>
    public bool Request(int eventFileId)
    {
        if (Stopped || _attempted.ContainsKey(eventFileId)) return false;
        if (!_waiting.TryAdd(eventFileId, 0)) return false;
        if (_queue.Writer.TryWrite(eventFileId)) return true;
        _waiting.TryRemove(eventFileId, out _);
        return false;
    }

    /// <summary>True while a file waits for its probe.</summary>
    internal bool IsWaiting(int eventFileId) => _waiting.ContainsKey(eventFileId);

    /// <summary>Ask for a probe of each file in a response that lacks values.</summary>
    public int RequestMissing(IEnumerable<EventFileResponse> files)
    {
        var count = 0;
        foreach (var file in files)
        {
            if (file.Exists && file.NeedsMediaProbe && Request(file.Id)) count++;
        }
        return count;
    }

    /// <summary>Ask for a probe of each file in a list of event responses.</summary>
    public int RequestMissing(IEnumerable<EventResponse> events)
    {
        return RequestMissing(events.SelectMany(e => e.Files));
    }

    /// <summary>
    /// Ask for a probe of the library files that lack values, up to one batch.
    /// The disk scan calls this, so the library fills in without a client.
    /// </summary>
    /// <param name="skipPath">True for a path that must not be probed, such
    /// as a path under a root folder that the disk scan cannot reach.</param>
    public async Task<int> RequestMissingAsync(SportarrDbContext db, CancellationToken ct,
        Func<string, bool>? skipPath = null)
    {
        if (Stopped) return 0;
        var count = 0;
        var afterId = 0;
        var idlePages = 0;
        // Read in pages, so a large library is not loaded at once. Pages that
        // queue nothing hold files that wait or were tried. A few in a row
        // end the walk, so a large tried library is not read on each scan.
        while (count < ScanBatchSize && idlePages < IdlePagesBeforeStop)
        {
            var queuedBefore = count;
            var page = await db.EventFiles.AsNoTracking()
                .Where(f => f.Id > afterId && f.Exists && f.MediaProbedAt == null)
                .OrderBy(f => f.Id)
                .Select(f => new { f.Id, f.FilePath })
                .Take(CandidatePageSize)
                .ToListAsync(ct);
            if (page.Count == 0) break;
            foreach (var row in page)
            {
                afterId = row.Id;
                if (count >= ScanBatchSize) break;
                if (skipPath != null && skipPath(row.FilePath)) continue;
                if (Request(row.Id)) count++;
            }
            idlePages = count == queuedBefore ? idlePages + 1 : 0;
            if (page.Count < CandidatePageSize) break;
        }
        if (count > 0)
            _logger.LogInformation("[MediaInfo] Queued {Count} library files for a codec and language probe", count);
        return count;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var id in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                _waiting.TryRemove(id, out _);
                // A stopped backfill empties the queue and probes nothing.
                if (Stopped) continue;
                try
                {
                    await ProbeAsync(id, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[MediaInfo] Probe of file record {Id} failed", id);
                }
                await Task.Delay(PauseBetweenProbes, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // The host stops.
        }
    }

    /// <summary>
    /// Probe one file and store the values. Returns true when the record
    /// changed. Tests call this directly.
    /// </summary>
    internal async Task<bool> ProbeAsync(int eventFileId, CancellationToken ct)
    {
        if (!_attempted.TryAdd(eventFileId, 0)) return false;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        var inspector = scope.ServiceProvider.GetRequiredService<MediaFileInspector>();

        var before = await db.EventFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == eventFileId, ct);
        if (before == null || !before.Exists || !EventFileMediaInfo.NeedsProbe(before)) return false;

        var probe = await inspector.InspectAsync(before.FilePath, ct);
        NoteOutcome(inspector.LastOutcome);
        if (probe == null) return false;

        // The probe can take seconds. Read the row again, so a change made in
        // that time, such as a rename or a user edit, is not overwritten.
        var file = await db.EventFiles.FirstOrDefaultAsync(f => f.Id == eventFileId, ct);
        if (file == null || !file.Exists || file.FilePath != before.FilePath || !EventFileMediaInfo.NeedsProbe(file))
            return false;
        if (!EventFileMediaInfo.Fill(file, probe)) return false;
        await db.SaveChangesAsync(ct);
        _logger.LogDebug("[MediaInfo] Stored codec {Codec}, audio {Audio} and languages [{Languages}] for '{Path}'",
            file.Codec, file.AudioCodec, string.Join(", ", file.Languages), file.FilePath);
        return true;
    }

    private void NoteOutcome(MediaProbeOutcome outcome)
    {
        if (outcome == MediaProbeOutcome.BinaryMissing)
        {
            Stop("ffprobe is not installed");
            return;
        }
        if (outcome == MediaProbeOutcome.TimedOut)
        {
            // A hung mount makes every probe wait for the full timeout.
            if (Interlocked.Increment(ref _consecutiveTimeouts) >= TimeoutsBeforeStop)
                Stop($"{TimeoutsBeforeStop} probes in a row timed out");
            return;
        }
        Interlocked.Exchange(ref _consecutiveTimeouts, 0);
    }

    private void Stop(string reason)
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0)
            _logger.LogWarning("[MediaInfo] Stopped the codec and language backfill: {Reason}. It starts again when Sportarr restarts.", reason);
    }
}

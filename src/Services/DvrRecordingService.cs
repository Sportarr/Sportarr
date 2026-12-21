using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Data;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;
using Sportarr.Api.Services.MotorsportLive;

namespace Sportarr.Api.Services;

/// <summary>
/// Service for managing DVR recordings.
/// Handles scheduling, starting, stopping, and managing recordings.
/// </summary>
public class DvrRecordingService
{
    /// <summary>
    /// Error returned when a start is refused because another start for
    /// the same recording is still in flight. The scheduler treats this
    /// as benign (its tick raced a manual start), so it must stay a
    /// stable, comparable value.
    /// </summary>
    public const string StartAlreadyInProgressError = "Recording start already in progress";

    // The service is scoped, so the in-flight set must be static to be
    // shared across the manual-start endpoint's scope and the
    // scheduler's scope. FFmpeg takes several seconds to spawn and
    // probe before the row flips to Recording; without this gate both
    // callers pass the status check and spawn duplicate processes
    // writing the same output file.
    private static readonly ConcurrentDictionary<int, byte> _startsInFlight = new();

    private const int OvertimeStepMinutes = 10;

    // Time limit for one series timing lookup in the early finish checks.
    private static readonly TimeSpan SeriesTimingBudget = TimeSpan.FromSeconds(5);

    // Time limit for one series timing lookup at the scheduled end. A cold
    // MotoGP lookup reads the calendar and then the event page, each with a
    // 4 second limit. A shorter limit would stop a live race.
    private static readonly TimeSpan OvertimeSeriesTimingBudget = TimeSpan.FromSeconds(9);

    // Time limit for all series timing checks in one scheduler pass. It is
    // separate from the livescore checks.
    private static readonly TimeSpan SeriesTimingTickBudget = TimeSpan.FromSeconds(10);

    // Time limit for all series timing lookups at the scheduled end in one
    // scheduler pass. The scheduler makes a new instance for each pass. Two
    // cold lookups fit. Hanging sources then delay the other stops of the
    // pass by this limit at most. Only the time in the lookups counts,
    // because a stop can take minutes.
    private static readonly TimeSpan OvertimeSeriesTimingPassBudget = TimeSpan.FromSeconds(18);

    // A lookup with less time than this cannot finish, so it is not started.
    private static readonly TimeSpan OvertimeSeriesTimingMinimum = TimeSpan.FromMilliseconds(100);

    internal TimeSpan OvertimeSeriesLookupLimit { get; set; } = OvertimeSeriesTimingBudget;
    internal TimeSpan OvertimeSeriesPassLimit { get; set; } = OvertimeSeriesTimingPassBudget;
    private TimeSpan _overtimeSeriesSpent;

    // A finish request holds the time at which the scheduler stops a live
    // recording. Every change to a recording end and the last check before a
    // scheduled stop run inside the gate. Thus two changes cannot pass the
    // cap together, and a stop cannot miss an extension that came first.
    private static readonly ConcurrentDictionary<int, DateTime> _finishRequests = new();
    private static readonly SemaphoreSlim _endChangeGate = new(1, 1);

    /// <summary>Largest extension one extend call accepts.</summary>
    public const int MaxExtendMinutesPerCall = 240;

    /// <summary>Largest delay one finish call accepts.</summary>
    public const int MaxFinishDelayMinutes = 60;

    /// <summary>
    /// Total extension cap when the overtime ceiling setting is 0. A helper
    /// that goes wrong cannot keep a recording open longer than this.
    /// </summary>
    public const int ExtensionSafetyCapMinutes = 360;

    /// <summary>
    /// Error of a scheduled stop that did not run, because the end of the
    /// recording changed after the stop decision.
    /// </summary>
    public const string StopSkippedError = "The scheduled stop did not run because the recording changed.";

    // A stream drop this long before the requested finish time can still
    // lose the end of the event.
    private static readonly TimeSpan FinishDropMargin = TimeSpan.FromMinutes(1);

    // A recorder that stops (naturally or via the watchdog's stall
    // detection) within this fraction of the scheduled duration of the
    // scheduled end is treated as a normal completion rather than a
    // failure. Sports events routinely finish ahead of their scheduled
    // window - a lopsided match called early, a weather delay that
    // shortens play - and the upstream IPTV feed drops the channel the
    // moment the broadcast ends, which looks identical to a dead stream
    // from the byte-growth check alone. Relative rather than a flat grace
    // period so a 5-minute highlights recording and a 4-hour cricket
    // match get proportionate leeway.
    private const double EarlyEndGraceFraction = 0.20;

    private readonly ILogger<DvrRecordingService> _logger;
    private readonly SportarrDbContext _db;
    private readonly FFmpegRecorderService _ffmpegRecorder;
    private readonly IptvSourceService _iptvService;
    private readonly ConfigService _configService;
    private readonly FileNamingService _namingService;
    private readonly DiskSpaceService _diskSpaceService;
    private readonly NotificationService _notificationService;
    private readonly SportarrApiClient _sportarrApiClient;
    private readonly EpisodeNumberResolver _episodeNumberResolver;
    private readonly DvrEarlyFinishGuard _earlyFinishGuard;
    private readonly IMotorsportLiveStatusService? _motorsportLive;

    public DvrRecordingService(
        ILogger<DvrRecordingService> logger,
        SportarrDbContext db,
        FFmpegRecorderService ffmpegRecorder,
        IptvSourceService iptvService,
        ConfigService configService,
        FileNamingService namingService,
        DiskSpaceService diskSpaceService,
        NotificationService notificationService,
        SportarrApiClient sportarrApiClient,
        EpisodeNumberResolver episodeNumberResolver,
        DvrEarlyFinishGuard earlyFinishGuard,
        IMotorsportLiveStatusService? motorsportLive = null)
    {
        _logger = logger;
        _db = db;
        _ffmpegRecorder = ffmpegRecorder;
        _iptvService = iptvService;
        _configService = configService;
        _namingService = namingService;
        _diskSpaceService = diskSpaceService;
        _notificationService = notificationService;
        _sportarrApiClient = sportarrApiClient;
        _episodeNumberResolver = episodeNumberResolver;
        _earlyFinishGuard = earlyFinishGuard;
        _motorsportLive = motorsportLive;
    }

    /// <summary>
    /// Send a recording lifecycle notification. Failures are logged and
    /// swallowed - a broken Discord webhook must never break a recording.
    /// </summary>
    private async Task NotifyRecordingAsync(NotificationTrigger trigger, string title, string message, DvrRecording recording)
    {
        try
        {
            // Load the linked event on demand when a caller's query didn't already
            // include it. Callers vary (some Include it, some use FindAsync), so this
            // keeps every recording notification path able to send series identity
            // instead of only whichever ones happened to eager-load it.
            if (recording.EventId.HasValue && recording.Event == null)
            {
                await _db.Entry(recording).Reference(r => r.Event).LoadAsync();
            }
            if (recording.Event?.LeagueId.HasValue == true && recording.Event.League == null)
            {
                await _db.Entry(recording.Event).Reference(e => e.League).LoadAsync();
            }

            await _notificationService.SendNotificationAsync(trigger, title, message,
                new NotificationEventData
                {
                    RecordingId = recording.Id,
                    RecordingTitle = recording.Title,
                    ChannelId = recording.ChannelId,
                    // Null (omitted from the wire payload), not a fake 0,
                    // when this recording has no linked library event.
                    EventId = recording.EventId,
                    EventExternalId = recording.Event?.ExternalId,
                    EventTitle = recording.Event?.Title,
                    League = recording.Event?.League?.Name,
                    Sport = recording.Event?.Sport,
                });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[DVR] Failed to send {Trigger} notification for recording {Id}", trigger, recording.Id);
        }
    }

    /// <summary>
    /// Remove a failed recording's output file when it holds no usable
    /// content (under 1 MB). Larger partials are kept deliberately - half
    /// a match is still watchable and the user can decide what to do with
    /// it. Shared with the watchdog's failure paths.
    /// </summary>
    public void CleanupWorthlessPartial(DvrRecording recording)
    {
        try
        {
            if (string.IsNullOrEmpty(recording.OutputPath) || !File.Exists(recording.OutputPath))
                return;

            var info = new FileInfo(recording.OutputPath);
            if (info.Length < 1024 * 1024)
            {
                File.Delete(recording.OutputPath);
                _logger.LogInformation("[DVR] Removed worthless partial file ({Bytes} bytes) for failed recording {Id}",
                    info.Length, recording.Id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[DVR] Partial-file cleanup failed for recording {Id}", recording.Id);
        }
    }

    private const string RecoveryFolderName = ".sportarr-dvr-recovery";

    // A Failed row never stores a duration, so the actual start and end are
    // the only measure both kinds of row share.
    internal static int? CapturedSeconds(DvrRecording recording)
    {
        if (recording.DurationSeconds.HasValue)
            return recording.DurationSeconds;
        if (recording.ActualStart is { } start && recording.ActualEnd is { } end)
            return (int)Math.Max(0, (end - start).TotalSeconds);
        return null;
    }

    private async Task PreserveFailedCaptureAsync(DvrRecording recording)
    {
        if (recording.Status != DvrRecordingStatus.Failed)
            return;

        await MoveIntoRecoveryAsync(recording);
    }

    public Task MoveSupersededPieceToRecoveryAsync(DvrRecording recording) =>
        MoveIntoRecoveryAsync(recording);

    private async Task MoveIntoRecoveryAsync(DvrRecording recording)
    {
        if (string.IsNullOrWhiteSpace(recording.OutputPath) || !File.Exists(recording.OutputPath))
            return;

        var originalPath = recording.OutputPath;
        try
        {
            var config = await _configService.GetConfigAsync();
            var configuredPath = config.DvrRecordingPath?.Trim();
            string? basePath = null;
            if (!string.IsNullOrWhiteSpace(configuredPath) && IsInsideDirectory(originalPath, configuredPath))
                basePath = configuredPath;
            else
                basePath = (await _db.RootFolders.AsNoTracking().Select(root => root.Path).ToListAsync())
                    .Where(root => IsInsideDirectory(originalPath, root))
                    .OrderByDescending(root => root.Length)
                    .FirstOrDefault();

            if (basePath == null)
            {
                _logger.LogWarning("[DVR] Recording {Id} is outside DVR storage and media roots; keeping {Path}",
                    recording.Id, originalPath);
                return;
            }

            var recoveryDirectory = Path.Combine(basePath, RecoveryFolderName);
            if (IsInsideDirectory(originalPath, recoveryDirectory))
                return;

            Directory.CreateDirectory(recoveryDirectory);
            var name = Path.GetFileName(originalPath).TrimStart('.');
            var destination = Path.Combine(recoveryDirectory, $"{recording.Id}-{name}");
            if (File.Exists(destination))
                destination = Path.Combine(recoveryDirectory, $"{recording.Id}-{Guid.NewGuid():N}-{name}");

            File.Move(originalPath, destination);
            recording.OutputPath = destination;
            recording.LastUpdated = DateTime.UtcNow;
            try
            {
                await _db.SaveChangesAsync();
            }
            catch
            {
                File.Move(destination, originalPath);
                recording.OutputPath = originalPath;
                throw;
            }

            _logger.LogInformation("[DVR] Kept recording {Id} in recovery folder: {Path}",
                recording.Id, destination);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[DVR] Could not move recording {Id} to recovery folder; kept {Path}",
                recording.Id, originalPath);
        }
    }

    private async Task MoveOutOfRecoveryAsync(DvrRecording recording)
    {
        if (string.IsNullOrWhiteSpace(recording.OutputPath) || !File.Exists(recording.OutputPath))
            return;

        var originalPath = recording.OutputPath;
        if (!IsInsideRecoveryFolder(originalPath))
            return;

        var name = Path.GetFileName(originalPath);
        var prefix = $"{recording.Id}-";
        if (name.StartsWith(prefix, StringComparison.Ordinal))
            name = name[prefix.Length..];
        // A name clash on the way in added a "{guid}-" part before the name.
        if (name.Length > 33 && name[32] == '-' && name[..32].All(Uri.IsHexDigit))
            name = name[33..];

        var folder = await ResolveCaptureFolderAsync(recording);
        var destination = Path.Combine(folder, name);
        if (File.Exists(destination))
            destination = BuildUnusedCapturePath(destination);

        var moved = false;
        try
        {
            SelfMoveTracker.Register(originalPath, destination);
            File.Move(originalPath, destination);
            moved = true;
            recording.OutputPath = destination;
            recording.LastUpdated = DateTime.UtcNow;
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            if (moved)
            {
                try
                {
                    SelfMoveTracker.Register(destination, originalPath);
                    File.Move(destination, originalPath);
                    recording.OutputPath = originalPath;
                }
                catch (Exception rollbackEx)
                {
                    // The capture stays at the moved path and the row follows
                    // it on the next save. Throwing would hide the save failure.
                    _logger.LogWarning(rollbackEx,
                        "[DVR] Could not move recording {Id} back to {Path} after the failed move; it stays at {Moved}",
                        recording.Id, originalPath, destination);
                }
            }
            _logger.LogWarning(ex, "[DVR] Could not move recording {Id} out of the recovery folder; kept {Path}",
                recording.Id, recording.OutputPath);
            return;
        }

        _logger.LogInformation("[DVR] Recording {Id} left the recovery folder: {Path}", recording.Id, destination);
    }

    // A promoted capture belongs in the event folder that
    // GenerateOutputPathAsync builds, not in the recovery folder's parent.
    // A generated folder under another root could need a cross-volume
    // move; the parent takes over then.
    private async Task<string> ResolveCaptureFolderAsync(DvrRecording recording)
    {
        var recoveryParent = Path.GetDirectoryName(Path.GetDirectoryName(recording.OutputPath!)!) ?? string.Empty;
        try
        {
            if (recording.Event == null && recording.EventId.HasValue)
                await _db.Entry(recording).Reference(r => r.Event).LoadAsync();
            var generated = await GenerateOutputPathAsync(recording);
            var folder = Path.GetDirectoryName(generated) ?? recoveryParent;
            return PathsMatch(folder, recoveryParent) || IsInsideDirectory(folder, recoveryParent)
                ? folder
                : recoveryParent;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[DVR] Could not build the capture folder for recording {Id}; using {Path}",
                recording.Id, recoveryParent);
            return recoveryParent;
        }
    }

    public async Task PromoteCaptureAsync(DvrRecording recording)
    {
        if (recording.Status == DvrRecordingStatus.Completed)
            return;
        if (string.IsNullOrWhiteSpace(recording.OutputPath) || !File.Exists(recording.OutputPath))
            return;

        // The rename below works in the file's current folder, so the
        // capture has to leave the recovery folder first.
        await MoveOutOfRecoveryAsync(recording);
        if (IsInsideRecoveryFolder(recording.OutputPath))
        {
            // Importing from the recovery folder would hide the event file
            // behind a dot-folder. The next sweep promotes it again.
            _logger.LogWarning("[DVR] Recording {Id} is still in the recovery folder; promotion stopped",
                recording.Id);
            return;
        }

        await FinalizeCaptureContainerAsync(recording);
        await ProbeCompletedOutputAsync(recording);
        await RenameCompletedOutputAsync(recording);

        if (!string.IsNullOrWhiteSpace(recording.OutputPath) && File.Exists(recording.OutputPath))
        {
            try { recording.FileSize = new FileInfo(recording.OutputPath).Length; }
            catch (IOException) { /* keep the size the row already has */ }
        }
        recording.DurationSeconds = CapturedSeconds(recording);
        if (recording.FileSize.HasValue && recording.DurationSeconds is > 0)
            recording.AverageBitrate = (recording.FileSize.Value * 8) / recording.DurationSeconds.Value;
        recording.Status = DvrRecordingStatus.Completed;
        recording.ErrorMessage = null;
        recording.LastUpdated = DateTime.UtcNow;
        await PersistRecordingStatusAsync(recording, "promoted");

        _logger.LogInformation("[DVR] Promoted recording {Id} to completed ({Duration}s, {Size} bytes)",
            recording.Id, recording.DurationSeconds, recording.FileSize);

        // The promoted capture is the event file, so it gets the same
        // post-recording command and completed notification as a normal end.
        await AnnounceCompletedRecordingAsync(recording);
    }

    private static bool IsInsideDirectory(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative != "." && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !Path.IsPathRooted(relative);
    }

    private static bool IsInsideRecoveryFolder(string? path) =>
        !string.IsNullOrEmpty(path) &&
        Path.GetFileName(Path.GetDirectoryName(path) ?? string.Empty) == RecoveryFolderName;

    /// <summary>
    /// Failure notification shared with the watchdog, which detects dead
    /// and stalled recorders on its own tick.
    /// </summary>
    public Task NotifyRecordingFailedAsync(DvrRecording recording, string reason, int? rotatedToRecordingId = null)
        => NotifyRecordingAsync(
            NotificationTrigger.OnRecordingFailed,
            $"Recording failed: {recording.Title}",
            reason + (rotatedToRecordingId.HasValue
                ? " Retrying on a fallback channel."
                : ""),
            recording);

    // ============================================================================
    // Recording CRUD
    // ============================================================================

    /// <summary>
    /// Get all recordings with optional filtering
    /// </summary>
    public async Task<List<DvrRecording>> GetRecordingsAsync(
        DvrRecordingStatus? status = null,
        int? eventId = null,
        int? channelId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        int? limit = null)
    {
        var query = _db.DvrRecordings
            .Include(r => r.Event)
            .Include(r => r.Channel)
            .ThenInclude(c => c!.Source)
            .AsQueryable();

        if (status.HasValue)
        {
            query = query.Where(r => r.Status == status.Value);
        }

        if (eventId.HasValue)
        {
            query = query.Where(r => r.EventId == eventId.Value);
        }

        if (channelId.HasValue)
        {
            query = query.Where(r => r.ChannelId == channelId.Value);
        }

        if (fromDate.HasValue)
        {
            query = query.Where(r => r.ScheduledStart >= fromDate.Value);
        }

        if (toDate.HasValue)
        {
            query = query.Where(r => r.ScheduledEnd <= toDate.Value);
        }

        query = query.OrderByDescending(r => r.ScheduledStart);

        if (limit.HasValue)
        {
            query = query.Take(limit.Value);
        }

        return await query.ToListAsync();
    }

    /// <summary>
    /// Get a recording by ID
    /// </summary>
    public async Task<DvrRecording?> GetRecordingByIdAsync(int id)
    {
        return await _db.DvrRecordings
            .Include(r => r.Event)
            .Include(r => r.Channel)
            .ThenInclude(c => c!.Source)
            .FirstOrDefaultAsync(r => r.Id == id);
    }

    /// <summary>
    /// Schedule a new recording. Returns null when an automatic request
    /// was refused by the league's acquisition windows; a manual request
    /// is never refused here.
    /// </summary>
    public async Task<DvrRecording?> ScheduleRecordingAsync(ScheduleDvrRecordingRequest request)
    {
        // All scheduling math compares against DateTime.UtcNow, so pin
        // the incoming times to UTC. JSON datetimes without an offset
        // deserialize as Kind=Unspecified (meant as UTC by the frontend);
        // offset-carrying values arrive Kind=Local and need converting.
        request.ScheduledStart = NormalizeToUtc(request.ScheduledStart);
        request.ScheduledEnd = NormalizeToUtc(request.ScheduledEnd);

        if (request.ScheduledEnd <= request.ScheduledStart)
        {
            throw new ArgumentException("Scheduled end must be after scheduled start.");
        }

        // A live recording whose whole window already passed can never
        // capture anything - without this check the row is accepted,
        // sits in Scheduled, and the watchdog flags it "missed" minutes
        // later with a misleading downtime/slot explanation. Catchup is
        // exempt: a closed window is its normal trigger condition.
        if (request.Method != DvrRecordingMethod.Catchup &&
            request.ScheduledEnd.AddMinutes(request.PostPadding) <= DateTime.UtcNow)
        {
            throw new ArgumentException(
                $"The scheduled window is already in the past (ends {request.ScheduledEnd:yyyy-MM-dd HH:mm} UTC). Nothing would be recorded - check the start and end times.");
        }

        var channel = await _db.IptvChannels
            .Include(c => c.Source)
            .FirstOrDefaultAsync(c => c.Id == request.ChannelId);

        if (channel == null)
        {
            throw new ArgumentException($"Channel {request.ChannelId} not found");
        }

        Event? evt = null;
        if (request.EventId.HasValue)
        {
            evt = await _db.Events
                .Include(e => e.HomeTeam)
                .Include(e => e.AwayTeam)
                .Include(e => e.League)
                .FirstOrDefaultAsync(e => e.Id == request.EventId.Value);
            if (evt == null)
            {
                throw new ArgumentException($"Event {request.EventId} not found");
            }

            // Per-league automatic acquisition windows (issue #281). An
            // automatic request for an event outside the league's window
            // creates no row, so no scheduler pass has to clean it up, and
            // the refusal is a Debug line rather than an error on every
            // pass. A manual request is the user's own action and is never
            // refused; a legacy row of unknown origin stays manual-
            // compatible because IsAutomatic defaults to false.
            //
            // The window check runs before the conflict check: a refused
            // request must cancel no recording.
            if (request.IsAutomatic)
            {
                var policyLeague = evt.LeagueId.HasValue
                    ? await _db.Leagues.AsNoTracking().FirstOrDefaultAsync(l => l.Id == evt.LeagueId.Value)
                    : null;
                var policyRefusal = AutomaticAcquisitionPolicy.RefusalReason(
                    policyLeague, evt.EventDate, evt.HasFile, DateTime.UtcNow);
                if (policyRefusal != null)
                {
                    _logger.LogDebug("[DVR] Refused automatic recording for event {EventId}: {Reason}",
                        request.EventId, policyRefusal);
                    return null;
                }
            }
        }

        // Conflict check: enforce the configured policy if scheduling
        // would push the IPTV source past its MaxStreams cap or the
        // global concurrent-recording cap during the new run's
        // window. Only counts recordings that overlap in time and
        // are still active (Scheduled or Recording).
        //
        // Catchup rows skip this: they consume no tuner during the event
        // window (the archive download happens after airing, and
        // CatchupDownloadService serializes downloads to a single
        // connection), so overlapping live recordings are not in
        // contention with them.
        if (request.Method != DvrRecordingMethod.Catchup)
        {
            await EnforceConflictPolicyAsync(request, channel, evt);
        }

        if (request.IsManual && request.EventId.HasValue)
        {
            // A manual schedule replaces the event's own Scheduled rows.
            // Internal schedulers each create their own row and must not cancel each other.
            var windowStart = request.ScheduledStart.AddMinutes(-request.PrePadding);
            var windowEnd = request.ScheduledEnd.AddMinutes(request.PostPadding);

            var scheduled = await _db.DvrRecordings
                .Where(r => r.EventId == request.EventId && r.Status == DvrRecordingStatus.Scheduled)
                .ToListAsync();
            var replaced = scheduled.Where(r => IsReplacementRow(r, windowStart, windowEnd)).ToList();
            if (replaced.Count > 0)
            {
                foreach (var row in replaced)
                {
                    row.Status = DvrRecordingStatus.Cancelled;
                    row.LastUpdated = DateTime.UtcNow;
                    var note = $"Replaced by a manual schedule at {DateTime.UtcNow:o}.";
                    row.ErrorMessage = string.IsNullOrEmpty(row.ErrorMessage)
                        ? note
                        : $"{row.ErrorMessage.TrimEnd()} {note}";
                }
                _logger.LogInformation("[DVR] Replaced scheduled recording(s) {Ids} for event {EventId}",
                    string.Join(", ", replaced.Select(r => r.Id)), request.EventId.Value);
            }
        }

        // Generate title if not provided
        var title = request.Title;
        if (string.IsNullOrEmpty(title))
        {
            if (evt != null)
            {
                title = evt.Title;
                if (!string.IsNullOrEmpty(request.PartName))
                {
                    title += $" - {request.PartName}";
                }
            }
            else
            {
                title = $"Recording - {channel.Name} - {request.ScheduledStart:yyyy-MM-dd HH:mm}";
            }
        }

        // Map channel's detected quality to HDTV quality name for scoring
        // Pass channel name as fallback to detect quality from names like "Sky Sports 4K"
        var qualityName = MapChannelQualityToHdtvQuality(channel.DetectedQuality, channel.QualityScore, channel.Name);

        var recording = new DvrRecording
        {
            EventId = request.EventId,
            ChannelId = request.ChannelId,
            Title = title,
            ScheduledStart = request.ScheduledStart,
            ScheduledEnd = request.ScheduledEnd,
            PrePadding = request.PrePadding,
            PostPadding = request.PostPadding,
            PartName = request.PartName,
            ImportMode = NormalizeImportMode(request.ImportMode),
            Status = DvrRecordingStatus.Scheduled,
            Quality = qualityName, // Set quality based on channel's detected quality
            Method = request.Method,
            // The schedule form is where the user picks the times. Pin a
            // manual booking so league sync and the guide never move it.
            TimesPinned = request.IsManual,
            // Origin of the schedule, carried into fallback rotations so a
            // late start or catchup can still apply the acquisition windows.
            IsAutomatic = request.IsAutomatic,
            Created = DateTime.UtcNow
        };

        // A booking that lands clears the lost-slot flag: the event is
        // recorded, so the schedulers and the backlog owe it nothing.
        if (evt != null)
        {
            evt.PreemptedSearchPending = false;
        }

        _db.DvrRecordings.Add(recording);
        await _db.SaveChangesAsync();

        _logger.LogInformation("[DVR] Scheduled {Method} recording: {Title} on {Channel} from {Start} to {End}",
            recording.Method == DvrRecordingMethod.Catchup ? "catchup" : "live",
            recording.Title, channel.Name, recording.ScheduledStart, recording.ScheduledEnd);

        return recording;
    }

    private static bool IsReplacementRow(DvrRecording row, DateTime windowStart, DateTime windowEnd)
    {
        return row.ScheduledStart.AddMinutes(-row.PrePadding) < windowEnd
            && row.ScheduledEnd.AddMinutes(row.PostPadding) > windowStart;
    }

    private static DateTime NormalizeToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    /// <summary>
    /// Update a scheduled recording
    /// </summary>
    public async Task<DvrRecording?> UpdateRecordingAsync(int id, ScheduleDvrRecordingRequest request)
    {
        // An extend call changes the end inside the gate. This edit uses the
        // gate too, so it cannot write over an extension.
        await _endChangeGate.WaitAsync();
        try
        {
            return await UpdateRecordingInsideGateAsync(id, request);
        }
        finally
        {
            _endChangeGate.Release();
        }
    }

    private async Task<DvrRecording?> UpdateRecordingInsideGateAsync(int id, ScheduleDvrRecordingRequest request)
    {
        var recording = await LoadCurrentRecordingAsync(id, CancellationToken.None);
        if (recording == null)
        {
            return null;
        }

        // Can only update scheduled recordings
        if (recording.Status != DvrRecordingStatus.Scheduled)
        {
            throw new InvalidOperationException($"Cannot update recording in status {recording.Status}");
        }

        if (request.ChannelId != recording.ChannelId) recording.ChannelPinned = true;
        recording.ChannelId = request.ChannelId;
        // The same instant written in another zone is not an edit. Compare
        // normalised times, the way DvrAssignmentService does.
        var start = NormalizeToUtc(request.ScheduledStart);
        var end = NormalizeToUtc(request.ScheduledEnd);
        if (start != recording.ScheduledStart || end != recording.ScheduledEnd)
        {
            recording.TimesPinned = true;
        }
        recording.ScheduledStart = start;
        // A new end that the user sets is the new plan. The extension budget
        // then starts again from it. The same end keeps the budget.
        if (end != recording.ScheduledEnd)
        {
            recording.ScheduledEnd = end;
            recording.OriginalScheduledEnd = null;
        }
        recording.PrePadding = request.PrePadding;
        recording.PostPadding = request.PostPadding;
        recording.PartName = request.PartName;
        recording.ImportMode = NormalizeImportMode(request.ImportMode);
        recording.LastUpdated = DateTime.UtcNow;

        if (!string.IsNullOrEmpty(request.Title))
        {
            recording.Title = request.Title;
        }

        await _db.SaveChangesAsync();

        _logger.LogInformation("[DVR] Updated recording {Id}: {Title}", id, recording.Title);

        return recording;
    }

    /// <summary>
    /// Cancel a scheduled recording
    /// </summary>
    public async Task<bool> CancelRecordingAsync(int id)
    {
        var recording = await _db.DvrRecordings.FindAsync(id);
        if (recording == null)
        {
            return false;
        }

        if (recording.Status == DvrRecordingStatus.Recording)
        {
            // Stop active recording first
            await StopRecordingAsync(id);
        }

        recording.Status = DvrRecordingStatus.Cancelled;
        recording.LastUpdated = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        _logger.LogInformation("[DVR] Cancelled recording {Id}: {Title}", id, recording.Title);

        return true;
    }

    /// <summary>
    /// Delete a recording (and optionally its file)
    /// </summary>
    public async Task<bool> DeleteRecordingAsync(int id, bool deleteFile = false)
    {
        var recording = await _db.DvrRecordings.FindAsync(id);
        if (recording == null)
        {
            return false;
        }

        // Stop if currently recording
        if (recording.Status == DvrRecordingStatus.Recording)
        {
            await StopRecordingAsync(id);
        }

        // Delete file if requested
        if (deleteFile && !string.IsNullOrEmpty(recording.OutputPath) && File.Exists(recording.OutputPath))
        {
            try
            {
                File.Delete(recording.OutputPath);
                _logger.LogInformation("[DVR] Deleted recording file: {Path}", recording.OutputPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[DVR] Failed to delete recording file: {Path}", recording.OutputPath);
            }
        }

        _db.DvrRecordings.Remove(recording);
        await _db.SaveChangesAsync();

        _logger.LogInformation("[DVR] Deleted recording {Id}: {Title}", id, recording.Title);

        return true;
    }

    // ============================================================================
    // Recording Control
    // ============================================================================

    /// <summary>
    /// Start a recording immediately. <paramref name="manualStart"/> marks
    /// the user's own start: it bypasses the late-start acquisition check.
    /// The scheduler and fallback rotations leave it false.
    /// </summary>
    public async Task<RecordingResult> StartRecordingAsync(int recordingId, bool manualStart = false)
    {
        if (!_startsInFlight.TryAdd(recordingId, 0))
        {
            _logger.LogDebug("[DVR] Start of recording {Id} skipped: another start is already in flight", recordingId);
            return new RecordingResult { Success = false, Error = StartAlreadyInProgressError };
        }

        try
        {
            return await StartRecordingCoreAsync(recordingId, manualStart);
        }
        finally
        {
            _startsInFlight.TryRemove(recordingId, out _);
        }
    }

    private async Task<RecordingResult> StartRecordingCoreAsync(int recordingId, bool manualStart)
    {
        var recording = await _db.DvrRecordings
            .Include(r => r.Channel)
            .ThenInclude(c => c!.Source)
            .Include(r => r.Event)
            .ThenInclude(e => e!.League)
            .FirstOrDefaultAsync(r => r.Id == recordingId);

        if (recording == null)
        {
            return new RecordingResult { Success = false, Error = "Recording not found" };
        }

        if (recording.Status == DvrRecordingStatus.Recording)
        {
            return new RecordingResult { Success = false, Error = "Recording already in progress" };
        }

        // Late-start check (issue #281): an automatic row whose event left
        // the league's acquisition window between scheduling and start time
        // is cancelled once, with the reason. The row leaves the Scheduled
        // state, so no later pass meets it again. A manual start, and any
        // row of unknown origin (IsAutomatic false), always starts.
        if (!manualStart && recording.IsAutomatic && recording.Event is { } startedEvent)
        {
            var startRefusal = AutomaticAcquisitionPolicy.RefusalReason(
                startedEvent.League, startedEvent.EventDate, startedEvent.HasFile, DateTime.UtcNow);
            if (startRefusal != null)
            {
                recording.Status = DvrRecordingStatus.Cancelled;
                recording.ErrorMessage = startRefusal;
                recording.LastUpdated = DateTime.UtcNow;
                await _db.SaveChangesAsync();
                _logger.LogInformation("[DVR] Cancelled automatic recording {Id} at its start time: {Reason}",
                    recordingId, startRefusal);
                return new RecordingResult { Success = false, Error = startRefusal };
            }
        }

        // A capture that already exists must not be written over. The output
        // path is deterministic, so starting one of these again records on top
        // of the file the library may already hold.
        if (recording.Status is DvrRecordingStatus.Completed
            or DvrRecordingStatus.Importing
            or DvrRecordingStatus.Imported
            or DvrRecordingStatus.Ignored)
        {
            return new RecordingResult
            {
                Success = false,
                Error = $"Recording is already {recording.Status.ToString().ToLowerInvariant()}. Delete it first to record the event again."
            };
        }

        if (recording.Status is (DvrRecordingStatus.Failed or DvrRecordingStatus.Cancelled) &&
            !string.IsNullOrWhiteSpace(recording.OutputPath) && File.Exists(recording.OutputPath))
        {
            return new RecordingResult
            {
                Success = false,
                Error = "This recording still has a saved capture. Move it before retrying."
            };
        }

        // Catchup rows pull the aired window from the provider archive after
        // the event. CatchupDownloadService owns them, and the scheduler skips
        // them for the same reason.
        if (recording.Method != DvrRecordingMethod.Live)
        {
            return new RecordingResult
            {
                Success = false,
                Error = "Catchup recordings download after the event and cannot be started as a live capture"
            };
        }

        if (recording.Channel == null)
        {
            return new RecordingResult { Success = false, Error = "Channel not found" };
        }

        // Generate output path. Fails when a configured DVR Recording Path is
        // inaccessible - surface that as a failed recording with the reason,
        // same shape as the disk-space gate below, instead of letting the
        // exception ride up into the scheduler.
        string outputPath;
        try
        {
            outputPath = await GenerateOutputPathAsync(recording);
        }
        catch (InvalidOperationException pathEx)
        {
            recording.Status = DvrRecordingStatus.Failed;
            recording.ErrorMessage = pathEx.Message;
            recording.LastUpdated = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            _logger.LogError("[DVR] Refusing to start recording {Id}: {Reason}", recordingId, pathEx.Message);
            await NotifyRecordingFailedAsync(recording, pathEx.Message);

            return new RecordingResult { Success = false, Error = pathEx.Message };
        }
        recording.OutputPath = outputPath;

        // Disk-space gate. GenerateOutputPathAsync already picked the
        // ROOMIEST accessible root, so if even that sits below the floor,
        // every root is full - failing now beats recording until the disk
        // jams and the watchdog reports a confusing "output stalled".
        // Deliberately no fallback rotation: another channel writes to the
        // same disk. Honors the same MinimumFreeSpace / SkipFreeSpaceCheck
        // settings imports use; an unknown free-space reading proceeds.
        var startConfig = await _configService.GetConfigAsync();
        if (!startConfig.SkipFreeSpaceCheck)
        {
            var availableBytes = _diskSpaceService.GetAvailableSpace(Path.GetDirectoryName(outputPath) ?? outputPath);
            var minFreeBytes = (long)startConfig.MinimumFreeSpace * 1024 * 1024;
            if (availableBytes.HasValue && availableBytes.Value < minFreeBytes)
            {
                var mbFree = availableBytes.Value / 1024 / 1024;
                recording.Status = DvrRecordingStatus.Failed;
                recording.ErrorMessage = $"Not enough disk space to record ({mbFree} MB free, {startConfig.MinimumFreeSpace} MB floor)";
                recording.LastUpdated = DateTime.UtcNow;
                await _db.SaveChangesAsync();

                _logger.LogError("[DVR] Refusing to start recording {Id}: {Free} MB free is below the {Min} MB floor",
                    recordingId, mbFree, startConfig.MinimumFreeSpace);
                await NotifyRecordingFailedAsync(recording, $"Not enough disk space ({mbFree} MB free, {startConfig.MinimumFreeSpace} MB floor).");

                return new RecordingResult { Success = false, Error = recording.ErrorMessage };
            }
        }

        // Get per-source stream options
        var userAgent = recording.Channel.Source?.UserAgent;
        var extraInputArgs = recording.Channel.Source?.FfmpegInputArgs;

        // Start the recording
        var result = await _ffmpegRecorder.StartRecordingAsync(
            recordingId,
            recording.Channel.StreamUrl,
            outputPath,
            userAgent,
            extraInputArgs);

        if (result.Success)
        {
            recording.Status = DvrRecordingStatus.Recording;
            recording.ActualStart = DateTime.UtcNow;
            recording.LastUpdated = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            _logger.LogInformation("[DVR] Started recording {Id}: {Title} -> {Path}",
                recordingId, recording.Title, outputPath);

            await NotifyRecordingAsync(NotificationTrigger.OnRecordingStarted,
                $"Recording started: {recording.Title}",
                $"Channel: {recording.Channel.Name}\nWindow: {recording.ScheduledStart:yyyy-MM-dd HH:mm} - {recording.ScheduledEnd:HH:mm} UTC",
                recording);
        }
        else
        {
            recording.Status = DvrRecordingStatus.Failed;
            recording.ErrorMessage = result.Error;
            recording.LastUpdated = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            _logger.LogError("[DVR] Failed to start recording {Id}: {Error}", recordingId, result.Error);
            CleanupWorthlessPartial(recording);
            await PreserveFailedCaptureAsync(recording);

            // Phase 3 — auto-rotate to fallback channel when start
            // fails. Most "failed to start" cases are channel-specific
            // (offline source, ffmpeg can't open the stream, source
            // tuner saturated) and a different channel airing the same
            // event will succeed.
            var rotatedId = await TryRescheduleOnFallbackAsync(recording, "start failed: " + result.Error);

            await NotifyRecordingFailedAsync(recording,
                $"Could not start on channel {recording.Channel.Name}: {result.Error}",
                rotatedId);
        }

        return result;
    }

    // Cap auto-retries so a broken event (every channel fails) doesn't
    // loop forever. Once we exhaust the fallback list we leave the failed
    // recording as the final state.
    internal const int MaxAutoRetries = 4;

    /// <summary>
    /// True when a failure of this recording now would rotate to a fallback
    /// channel that is not known to be dead. The check uses the same rules
    /// as the rotation but changes nothing. The recording itself does not
    /// count against its source's stream limit, because the stop frees that
    /// slot.
    /// </summary>
    public async Task<bool> HasUsableFallbackAsync(DvrRecording recording)
    {
        var (nextChannel, _) = await PickFallbackChannelAsync(recording, excludeRecordingId: recording.Id, log: false);

        // The rotation still tries a dead channel as a last resort. A stop
        // for that channel only trades a loop for a failure.
        return nextChannel != null && !Sportarr.Api.Helpers.ChannelHealth.IsKnownBad(nextChannel.Status);
    }

    /// <summary>
    /// The fallback channel a rotation would use, and the stored fallback
    /// list. The list is null when no rotation is possible at all.
    /// </summary>
    private async Task<(IptvChannel? Next, List<int>? Backups)> PickFallbackChannelAsync(
        DvrRecording failed, int? excludeRecordingId, bool log)
    {
        if (failed.AutoRetryCount >= MaxAutoRetries)
        {
            if (log)
                _logger.LogWarning("[DVR] Recording {Id} exhausted fallback retries ({Count}); not re-rotating",
                    failed.Id, failed.AutoRetryCount);
            return (null, null);
        }

        if (string.IsNullOrWhiteSpace(failed.FallbackChannelIds))
        {
            if (log)
                _logger.LogDebug("[DVR] Recording {Id} failed but no fallback channels stored", failed.Id);
            return (null, null);
        }

        List<int>? backups;
        try
        {
            backups = JsonSerializer.Deserialize<List<int>>(failed.FallbackChannelIds);
        }
        catch (JsonException ex)
        {
            if (log)
                _logger.LogWarning(ex, "[DVR] Recording {Id}: FallbackChannelIds parse failed", failed.Id);
            return (null, null);
        }
        if (backups == null || backups.Count == 0) return (null, null);

        // Pick the next channel that is enabled and online. Skip a channel
        // whose source is already at its stream limit. It would fail again
        // at once.
        var sourceIdsAtCapacity = await GetSourceIdsAtCapacityAsync(excludeRecordingId);
        var viable = new List<IptvChannel>();

        foreach (var candidateId in backups)
        {
            var candidate = await _db.IptvChannels
                .Include(c => c.Source)
                .FirstOrDefaultAsync(c => c.Id == candidateId);
            if (candidate == null || !candidate.IsEnabled) continue;
            if (candidate.Source == null || !candidate.Source.IsActive) continue;
            if (sourceIdsAtCapacity.Contains(candidate.SourceId)) continue;
            viable.Add(candidate);
        }

        // Keep the recorded order, but try a channel a health check has already
        // found dead only once the others are exhausted. Rotating onto one of
        // those just fails again and burns another attempt from the retry
        // budget while the window is still open.
        var nextChannel = viable
            .OrderByDescending(c => Sportarr.Api.Helpers.ChannelHealth.Rank(c.Status))
            .FirstOrDefault();
        return (nextChannel, backups);
    }

    /// <summary>
    /// When a recording fails, rotate to the next channel in
    /// DvrRecording.FallbackChannelIds (Phase 3). Creates a NEW
    /// DvrRecording row carrying the same event + scheduled times +
    /// padding but with the next channel as primary and the remaining
    /// fallbacks as backups. Returns the new recording id, or null
    /// when no fallbacks remain.
    /// </summary>
    public async Task<int?> TryRescheduleOnFallbackAsync(DvrRecording failed, string reason)
    {
        var (nextChannel, backups) = await PickFallbackChannelAsync(failed, excludeRecordingId: null, log: true);
        if (backups == null) return null;
        var remainingBackups = new List<int>(backups);

        if (nextChannel == null)
        {
            _logger.LogInformation("[DVR] Recording {Id} ({Title}): no usable fallback channels remain (reason: {Reason})",
                failed.Id, failed.Title, reason);
            return null;
        }

        // Drop the channel just chosen. Carrying it forward means a second
        // failure rotates onto the very same channel, and every retry after
        // that does too, so the other fallbacks are never reached and the
        // retry budget is spent on one dead channel.
        remainingBackups.Remove(nextChannel.Id);

        // Create the rotated recording carrying forward times + padding.
        var rotated = new DvrRecording
        {
            EventId = failed.EventId,
            ChannelId = nextChannel.Id,
            Title = failed.Title,
            ScheduledStart = failed.ScheduledStart,
            ScheduledEnd = failed.ScheduledEnd,
            // The copy keeps the extension budget of the failed row.
            OriginalScheduledEnd = failed.OriginalScheduledEnd,
            PrePadding = failed.PrePadding,
            PostPadding = failed.PostPadding,
            PartName = failed.PartName,
            ImportMode = failed.ImportMode,
            Status = DvrRecordingStatus.Scheduled,
            FallbackChannelIds = remainingBackups.Count > 0 ? JsonSerializer.Serialize(remainingBackups) : null,
            AutoRetryCount = failed.AutoRetryCount + 1,
            ChannelPinned = failed.ChannelPinned,
            TimesPinned = failed.TimesPinned,
            // The rotation keeps the origin: an automatic row stays subject
            // to the late-start acquisition check on the new channel.
            IsAutomatic = failed.IsAutomatic,
            Created = DateTime.UtcNow,
        };
        _db.DvrRecordings.Add(rotated);
        // Update the failed row's message so the UI surfaces what happened.
        failed.ErrorMessage = $"{failed.ErrorMessage ?? reason} | rotated to channel {nextChannel.Name}";
        failed.LastUpdated = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        _logger.LogInformation("[DVR] Recording {Id} failed; rotated to fallback channel '{Channel}' as recording {NewId} (retry {Count}/{Max})",
            failed.Id, nextChannel.Name, rotated.Id, rotated.AutoRetryCount, MaxAutoRetries);

        // If the failed recording was scheduled to start now-ish,
        // attempt to start the rotated one immediately. Otherwise it
        // will be picked up by the scheduler's normal start loop.
        if (rotated.ScheduledStart <= DateTime.UtcNow.AddMinutes(2))
        {
            try
            {
                await StartRecordingAsync(rotated.Id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[DVR] Failed to immediately start rotated recording {Id}", rotated.Id);
            }
        }

        return rotated.Id;
    }

    /// <summary>
    /// Called by the recorder's monitor task when an ffmpeg process
    /// exited without a stop request (stream death, provider drop,
    /// crash), and by the watchdog when it kills a stalled recorder.
    /// Fails the row and rotates to a fallback channel while the
    /// scheduled window is still open; when the exit landed at the
    /// natural end of the window, or within EarlyEndGraceFraction of the
    /// scheduled duration before the scheduled end, with data on disk,
    /// finalizes it as Completed instead - covers both a stream that
    /// ends exactly on time and a live event that wraps up early and
    /// drops the feed.
    /// </summary>
    /// <summary>
    /// Whether a recorder exit reads as the end of the broadcast rather than
    /// a failure. True at the natural end of the window, and true once the
    /// last EarlyEndGraceFraction of the scheduled duration has been reached,
    /// which is where a live event that finished early drops its feed. Always
    /// false with nothing on disk, so an empty capture never finalizes as a
    /// completed recording.
    /// </summary>
    internal static bool ExitLooksLikeANormalEnd(
        DateTime now, DateTime scheduledStart, DateTime scheduledEnd, int postPaddingMinutes, long fileSize)
    {
        if (fileSize <= 0) return false;

        var windowEnd = scheduledEnd.AddMinutes(postPaddingMinutes);
        if (now >= windowEnd.AddSeconds(-30)) return true;

        var earlyEndThreshold = scheduledEnd - ((scheduledEnd - scheduledStart) * EarlyEndGraceFraction);
        return now >= earlyEndThreshold;
    }

    /// <summary>
    /// Whether a recorder exit finalizes as Completed. A pending finish
    /// request counts as a normal end at any time, but only with data on
    /// disk. A Completed exit never rotates to a fallback channel.
    /// </summary>
    internal static bool ExitCountsAsCompleted(
        DateTime now, DateTime scheduledStart, DateTime scheduledEnd, int postPaddingMinutes, long fileSize,
        bool finishRequested)
        => ExitLooksLikeANormalEnd(now, scheduledStart, scheduledEnd, postPaddingMinutes, fileSize) ||
           (finishRequested && fileSize > 0);

    /// <summary>
    /// Whether to warn that a completed recording can miss the end of the
    /// event. A finish request removes the warning only when the drop came
    /// close to the requested finish time.
    /// </summary>
    internal static bool ExitMayLoseTheEnd(int exitCode, DateTime now, DateTime windowEnd, DateTime? finishAt)
        => EarlyEndMayHideAFailure(exitCode, now, windowEnd) &&
           (finishAt == null || now < finishAt.Value - FinishDropMargin);

    /// <summary>
    /// Whether a recorder exit that finalizes as Completed can hide a failed
    /// stream. True for an error exit inside the early-end grace window. The
    /// event can still be live at that time, so the tail can be missing.
    /// </summary>
    internal static bool EarlyEndMayHideAFailure(int exitCode, DateTime now, DateTime windowEnd)
        => exitCode != 0 && now < windowEnd.AddSeconds(-30);

    public async Task HandleRecorderExitAsync(int recordingId, int exitCode, string? errorSummary)
    {
        var recording = await _db.DvrRecordings
            .Include(r => r.Channel)
            .ThenInclude(c => c!.Source)
            .FirstOrDefaultAsync(r => r.Id == recordingId);

        // The stop path or the watchdog may have finalized the row
        // between process exit and this callback; never overwrite a
        // terminal state.
        if (recording == null || recording.Status != DvrRecordingStatus.Recording)
            return;

        using var finalizing = _ffmpegRecorder.TryBeginFinalizing(recordingId);
        if (finalizing == null)
            return;

        var now = DateTime.UtcNow;
        var windowEnd = recording.ScheduledEnd.AddMinutes(recording.PostPadding);
        var finishRequested = _finishRequests.TryRemove(recordingId, out var finishAt);
        _earlyFinishGuard.Forget(recordingId);

        // Null means "couldn't read it" (missing, or a transient
        // IOException from the file still flushing/closing) rather than
        // "empty" - callers decide whether that means zero or "keep
        // whatever we read last".
        long? TryReadFileSize()
        {
            if (string.IsNullOrEmpty(recording.OutputPath) || !File.Exists(recording.OutputPath))
                return null;
            try { return new FileInfo(recording.OutputPath).Length; }
            catch (IOException) { return null; }
        }

        var fileSize = TryReadFileSize() ?? 0;

        recording.ActualEnd = now;
        recording.LastUpdated = now;

        // Discard a worthless partial before deciding Completed vs
        // Failed - otherwise a near-instant drop that happens to land
        // close to the scheduled end (e.g. a very short scheduled
        // window) could finalize as a "completed" recording of an
        // effectively empty file. CleanupWorthlessPartial only deletes
        // when the file is under its size floor, so a real partial
        // capture is untouched here; re-read the size afterward since
        // it may now be gone.
        CleanupWorthlessPartial(recording);
        fileSize = TryReadFileSize() ?? 0;

        // Exited at or after the natural end (30s grace), or after
        // EarlyEndGraceFraction of the scheduled duration has already
        // elapsed, with data on disk: either the stream ran to its
        // scheduled finish, or the live event wrapped up early and the
        // feed dropped - both are completed runs, not failures.
        // A finish request says that the event is over. Then the feed can
        // drop before the requested stop, and that drop is not a failure.
        if (ExitCountsAsCompleted(now, recording.ScheduledStart, recording.ScheduledEnd, recording.PostPadding, fileSize, finishRequested))
        {
            await FinalizeCaptureContainerAsync(recording);
            await ProbeCompletedOutputAsync(recording);
            await RenameCompletedOutputAsync(recording);
            fileSize = TryReadFileSize() ?? fileSize; // keep the pre-remux size if the re-read fails

            recording.Status = DvrRecordingStatus.Completed;
            recording.FileSize = fileSize;
            var started = recording.ActualStart ?? recording.ScheduledStart;
            var duration = (int)Math.Max(1, (now - started).TotalSeconds);
            recording.DurationSeconds = duration;
            recording.AverageBitrate = (fileSize * 8) / duration;
            await PersistRecordingStatusAsync(recording, "completed");

            _logger.LogInformation("[DVR] Recording {Id}: recorder exited {When} (scheduled end {End}); finalized as completed ({Size} bytes)",
                recordingId,
                now >= windowEnd.AddSeconds(-30) ? "at the end of its window"
                    : finishRequested ? "after a finish request" : "within the early-end grace window",
                recording.ScheduledEnd, fileSize);
            if (ExitMayLoseTheEnd(exitCode, now, windowEnd, finishRequested ? finishAt : (DateTime?)null))
            {
                _logger.LogWarning("[DVR] Recording {Id}: recorder exited with code {Code} before the end of its window ({Error}). " +
                    "It is kept as completed, but the end of the event can be missing",
                    recordingId, exitCode, string.IsNullOrEmpty(errorSummary) ? "no error output" : SecretRedactor.Message(errorSummary));
            }
            await AnnounceCompletedRecordingAsync(recording);
            return;
        }

        recording.Status = DvrRecordingStatus.Failed;
        recording.ErrorMessage = $"Recorder exited unexpectedly (code {exitCode})" +
            (string.IsNullOrEmpty(errorSummary) ? "" : $": {errorSummary}");
        await PersistRecordingStatusAsync(recording, "failed");
        await PreserveFailedCaptureAsync(recording);

        _logger.LogWarning("[DVR] Recording {Id}: recorder exited mid-window (code {Code}); marked Failed", recordingId, exitCode);

        int? rotatedId = null;
        if (now < windowEnd)
        {
            rotatedId = await TryRescheduleOnFallbackAsync(recording, "recorder exited mid-window");
        }

        await NotifyRecordingFailedAsync(recording,
            $"The stream died mid-recording ({recording.ErrorMessage}).",
            rotatedId);
    }

    /// <summary>
    /// Persist a recording's terminal status with retries. The recorder's
    /// exit callback is the only writer of the Completed transition; when a
    /// busy database throws a transient 'database is locked' here and the
    /// write is dropped, the row stays Recording, the watchdog later
    /// declares the (finished) recording failed, and users see a completed
    /// import wearing a watchdog error. Same shape as the task queue's
    /// terminal-status retry: EF keeps pending changes across a failed
    /// SaveChanges, so retrying the same context is safe.
    /// </summary>
    private async Task PersistRecordingStatusAsync(DvrRecording recording, string transition)
    {
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                await _db.SaveChangesAsync();
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "[DVR] {Transition} status write failed for recording {Id} (attempt {Attempt}/5)",
                    transition, recording.Id, attempt);
                if (attempt == 5) throw;
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt));
            }
        }
    }

    /// <summary>
    /// Return the set of IPTV source ids that already have at least
    /// MaxStreams active recordings — picking another channel from
    /// these sources would deadlock at the tuner level. Phase 3
    /// tuner-conflict awareness for both initial scheduling and
    /// auto-fallback rotation.
    /// </summary>
    private async Task<HashSet<int>> GetSourceIdsAtCapacityAsync(int? excludeRecordingId = null)
    {
        var active = await _db.DvrRecordings
            .Include(r => r.Channel)
            .ThenInclude(c => c!.Source)
            .Where(r => r.Status == DvrRecordingStatus.Recording)
            .Where(r => excludeRecordingId == null || r.Id != excludeRecordingId)
            .Where(r => r.Channel != null && r.Channel.Source != null)
            .Select(r => new { SourceId = r.Channel!.SourceId, MaxStreams = r.Channel.Source!.MaxStreams })
            .ToListAsync();

        return active
            .GroupBy(a => a.SourceId)
            .Where(g => g.Count() >= g.First().MaxStreams && g.First().MaxStreams > 0)
            .Select(g => g.Key)
            .ToHashSet();
    }

    /// <summary>
    /// Stop an active recording
    /// </summary>
    /// <summary>
    /// Turn a finished .ts capture into the container the user configured.
    /// A stream copy toward an mp4 or mkv target always lands as .ts (see
    /// GenerateOutputPathAsync). This remuxes the file and swaps OutputPath on
    /// success. When both remux passes fail, the .ts stays as the final file.
    /// A playable recording in the wrong container beats no recording.
    /// </summary>
    private async Task FinalizeCaptureContainerAsync(DvrRecording recording)
    {
        recording.OutputPath = await FinalizeCapturePathAsync(recording.OutputPath);
    }

    /// <summary>
    /// Remux a finished capture to the configured container. A capture keeps
    /// its hidden name until it has its final one, so a media server never
    /// sees the transport stream or the intermediate container. Live
    /// recordings and catch-up downloads both end here. Returns the path the
    /// file has afterwards.
    /// </summary>
    public async Task<string> FinalizeCapturePathAsync(string? path)
    {
        if (string.IsNullOrEmpty(path) ||
            !path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(path))
            return path ?? string.Empty;

        try
        {
            var config = await _configService.GetConfigAsync();
            var desired = (config.DvrContainer ?? "mp4").TrimStart('.').ToLowerInvariant();
            if (!ContainersCapturedAsTransportStream.Contains(desired))
                return path;

            // Never write over a file that already has this name.
            var target = Path.ChangeExtension(path, "." + desired);
            if (File.Exists(target))
                target = BuildUnusedCapturePath(target);

            SelfMoveTracker.Register(path, target);
            if (await _ffmpegRecorder.RemuxAsync(path, target))
            {
                try { File.Delete(path); }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "[DVR] Could not delete capture file {Path} after remux", path);
                }
                return target;
            }

            _logger.LogWarning("[DVR] Keeping transport-stream capture {Path}; remux to {Container} failed",
                path, desired);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The capture keeps its hidden name. Keep the path so the
            // import still finds it.
            _logger.LogWarning(ex, "[DVR] Could not convert capture {Path} to the configured container", path);
        }
        return path;
    }

    /// <summary>
    /// Stop an active recording. The scheduler gives the end that its stop
    /// decision saw. When the end changed since that decision, the stop
    /// does not run and the result carries StopSkippedError.
    /// </summary>
    public async Task<RecordingResult> StopRecordingAsync(int recordingId, DateTime? expectedScheduledEnd = null)
    {
        var recording = await _db.DvrRecordings.FindAsync(recordingId);
        if (recording == null)
        {
            return new RecordingResult { Success = false, Error = "Recording not found" };
        }

        // Hold the row off the watchdog for the whole stop, not just while the
        // process is alive. Revealing and remuxing a large capture runs for
        // minutes with no process behind it, which is the state the watchdog
        // treats as a crashed recorder.
        using var finalizing = _ffmpegRecorder.TryBeginFinalizing(recordingId);
        if (finalizing == null)
            return new RecordingResult { Success = false, Error = "Recording is already being finalized." };

        if (expectedScheduledEnd.HasValue &&
            await StopBlockerAsync(recording, expectedScheduledEnd.Value) is { } blocker)
        {
            _logger.LogInformation("[DVR] Recording {Id}: the scheduled stop did not run because {Reason} (end {End:o})",
                recordingId, blocker, recording.ScheduledEnd);
            return new RecordingResult { Success = false, Error = StopSkippedError };
        }

        var result = await _ffmpegRecorder.StopRecordingAsync(recordingId);

        _finishRequests.TryRemove(recordingId, out _);
        _earlyFinishGuard.Forget(recordingId);

        // The watchdog or the recorder's exit callback may have finalized
        // (and possibly fallback-rotated) this row while we waited for the
        // process to stop - both re-check before writing and so must we.
        // Overwriting a terminal state here re-marked watchdog-failed rows
        // and rotated them a second time, creating duplicate fallback
        // recordings for the same event.
        await _db.Entry(recording).ReloadAsync();
        if (recording.Status is DvrRecordingStatus.Completed
            or DvrRecordingStatus.Failed
            or DvrRecordingStatus.Cancelled
            or DvrRecordingStatus.Importing
            or DvrRecordingStatus.Imported
            or DvrRecordingStatus.Ignored)
        {
            _logger.LogDebug("[DVR] Recording {Id} was already finalized as {Status} while stopping; not overwriting",
                recordingId, recording.Status);
            return recording.Status == DvrRecordingStatus.Completed
                ? new RecordingResult { Success = true, FileSize = recording.FileSize, DurationSeconds = recording.DurationSeconds }
                : new RecordingResult { Success = false, Error = recording.ErrorMessage ?? "Recording was finalized as failed while stopping" };
        }

        recording.ActualEnd = DateTime.UtcNow;
        recording.LastUpdated = DateTime.UtcNow;

        if (result.Success)
        {
            await FinalizeCaptureContainerAsync(recording);
            await ProbeCompletedOutputAsync(recording);
            await RenameCompletedOutputAsync(recording);

            recording.Status = DvrRecordingStatus.Completed;
            recording.FileSize = result.FileSize;
            if (!string.IsNullOrEmpty(recording.OutputPath) && File.Exists(recording.OutputPath))
            {
                try { recording.FileSize = new FileInfo(recording.OutputPath).Length; }
                catch (IOException) { /* keep the recorder-reported size */ }
            }
            recording.DurationSeconds = result.DurationSeconds;

            // Calculate average bitrate
            if (recording.FileSize.HasValue && result.DurationSeconds.HasValue && result.DurationSeconds > 0)
            {
                recording.AverageBitrate = (recording.FileSize.Value * 8) / result.DurationSeconds.Value;
            }

            _logger.LogInformation("[DVR] Completed recording {Id}: {Title}, Duration: {Duration}s, Size: {Size}",
                recordingId, recording.Title, result.DurationSeconds, result.FileSize);
        }
        else
        {
            recording.Status = DvrRecordingStatus.Failed;
            recording.ErrorMessage = result.Error;

            _logger.LogError("[DVR] Recording {Id} failed to stop properly: {Error}", recordingId, result.Error);
        }

        await _db.SaveChangesAsync();

        if (recording.Status == DvrRecordingStatus.Failed)
            await PreserveFailedCaptureAsync(recording);

        // Phase 3 — if the recording errored partway through, also
        // try to rotate to a fallback channel so a brief blip doesn't
        // leave the viewer with a half-complete file. Skip when the
        // recording completed cleanly (the common case).
        if (recording.Status == DvrRecordingStatus.Failed)
        {
            var rotatedId = await TryRescheduleOnFallbackAsync(recording, "stop failed: " + result.Error);
            await NotifyRecordingFailedAsync(recording, $"Recording did not stop cleanly: {result.Error}", rotatedId);
        }
        else if (recording.Status == DvrRecordingStatus.Completed)
        {
            await AnnounceCompletedRecordingAsync(recording);
        }

        return result;
    }

    /// <summary>
    /// Run the post-recording command and send the completed notification.
    /// Live captures and catchup downloads both call this once, after the
    /// final name is set and before the library import.
    /// </summary>
    public async Task AnnounceCompletedRecordingAsync(DvrRecording recording)
    {
        FirePostRecordingCommand(recording);

        var sizeMb = (recording.FileSize ?? 0) / 1024.0 / 1024.0;
        await NotifyRecordingAsync(NotificationTrigger.OnRecordingCompleted,
            $"Recording completed: {recording.Title}",
            $"Duration: {(recording.DurationSeconds ?? 0) / 60}m\nSize: {sizeMb:F0} MB",
            recording);
    }

    /// <summary>
    /// Run the user's post-recording command for a completed recording.
    /// Custom-script hook in the arr tradition: the configured executable
    /// runs once per completed recording with the details passed as
    /// SPORTARR_* environment variables, never on the command line, so a
    /// recording path with spaces or quotes can't inject arguments. Fire
    /// and forget: commercial detection on a multi-hour recording can run
    /// a long time and must never block the recorder or the API.
    /// </summary>
    private void FirePostRecordingCommand(DvrRecording recording)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var config = await _configService.GetConfigAsync();
                var command = config.DvrPostRecordingCommand?.Trim();
                if (string.IsNullOrEmpty(command) || string.IsNullOrEmpty(recording.OutputPath))
                {
                    return;
                }

                var psi = new ProcessStartInfo
                {
                    FileName = command,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.Environment["SPORTARR_RECORDING_PATH"] = recording.OutputPath;
                psi.Environment["SPORTARR_RECORDING_TITLE"] = recording.Title;
                psi.Environment["SPORTARR_RECORDING_ID"] = recording.Id.ToString();
                psi.Environment["SPORTARR_EVENT_ID"] = recording.EventId?.ToString() ?? "";
                psi.Environment["SPORTARR_DURATION_SECONDS"] = recording.DurationSeconds?.ToString() ?? "";
                psi.Environment["SPORTARR_FILE_SIZE"] = recording.FileSize?.ToString() ?? "";

                _logger.LogInformation("[DVR] Running post-recording command for recording {Id}: {Command}",
                    recording.Id, command);

                using var process = Process.Start(psi);
                if (process == null)
                {
                    _logger.LogWarning("[DVR] Post-recording command failed to start: {Command}", command);
                    return;
                }

                // Read both streams concurrently so neither pipe buffer can
                // fill up and deadlock a chatty script.
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();

                // Generous ceiling: comskip on a four-hour recording is slow,
                // but a hung script must not leak a process forever.
                using var cts = new CancellationTokenSource(TimeSpan.FromHours(6));
                try
                {
                    await process.WaitForExitAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    _logger.LogWarning("[DVR] Post-recording command timed out after 6h for recording {Id}; killing it", recording.Id);
                    try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                    return;
                }

                var stdout = await stdoutTask;
                var stderr = await stderrTask;

                if (process.ExitCode == 0)
                {
                    _logger.LogInformation("[DVR] Post-recording command finished for recording {Id} (exit 0)", recording.Id);
                    if (!string.IsNullOrWhiteSpace(stdout))
                    {
                        _logger.LogDebug("[DVR] Post-recording command output: {Output}", stdout.Trim());
                    }
                }
                else
                {
                    _logger.LogWarning("[DVR] Post-recording command exited {Code} for recording {Id}: {Error}",
                        process.ExitCode, recording.Id,
                        string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim());
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[DVR] Post-recording command failed for recording {Id}", recording.Id);
            }
        });
    }

    /// <summary>
    /// Get live status of an active recording
    /// </summary>
    public RecordingStatus? GetRecordingStatus(int recordingId)
    {
        return _ffmpegRecorder.GetRecordingStatus(recordingId);
    }

    /// <summary>
    /// Get all active recordings
    /// </summary>
    public List<RecordingStatus> GetActiveRecordings()
    {
        return _ffmpegRecorder.GetAllActiveRecordings();
    }

    // ============================================================================
    // Scheduling Helpers
    // ============================================================================

    /// <summary>
    /// Get recordings that should start soon (for scheduler)
    /// </summary>
    public async Task<List<DvrRecording>> GetUpcomingRecordingsAsync(int minutesAhead = 5)
    {
        var now = DateTime.UtcNow;
        var cutoff = now.AddMinutes(minutesAhead);

        // Recover recordings whose effective start is anywhere from
        // ScheduledEnd ago up to `cutoff` in the future. A scheduler
        // that filtered too aggressively here (the previous version
        // refused anything more than 1 minute past) silently dropped
        // every recording that was due during app downtime - they
        // sat in Scheduled forever and the user never saw them
        // start. Now we still pick them up if the recording window
        // hasn't fully closed: ScheduledEnd + PostPadding hasn't
        // passed yet.
        return await _db.DvrRecordings
            .Include(r => r.Channel)
            .ThenInclude(c => c!.Source)
            .Where(r => r.Status == DvrRecordingStatus.Scheduled)
            // Catchup rows never start a live capture - they wait for
            // CatchupDownloadService to pull the archive after the event.
            .Where(r => r.Method == DvrRecordingMethod.Live)
            .Where(r => r.ScheduledStart.AddMinutes(-r.PrePadding) <= cutoff)
            .Where(r => r.ScheduledEnd.AddMinutes(r.PostPadding) > now)
            .OrderBy(r => r.ScheduledStart)
            .ToListAsync();
    }

    /// <summary>
    /// Get live recordings due to stop by schedule or confirmed final status
    /// </summary>
    public async Task<List<DvrRecording>> GetRecordingsToStopAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var config = await _configService.GetConfigAsync();
        var recordings = await _db.DvrRecordings
            .Include(r => r.Event).ThenInclude(e => e!.League)
            .Where(r => r.Status == DvrRecordingStatus.Recording)
            // Catchup downloads are in Recording state while pulling from
            // the archive, with a window that's in the past by design -
            // the wall-clock stop rule only applies to live captures.
            .Where(r => r.Method == DvrRecordingMethod.Live)
            .ToListAsync(cancellationToken);

        _earlyFinishGuard.RetainOnly(config.DvrEarlyFinishGuardEnabled
            ? recordings.Select(r => r.Id) : Array.Empty<int>());
        var ready = recordings
            .Where(r => r.ScheduledEnd.AddMinutes(r.PostPadding) <= now || FinishRequestIsDue(r.Id, now))
            .ToList();
        if (!config.DvrEarlyFinishGuardEnabled)
            return ready;

        // Livescore recordings come first. A slow series timing source then
        // cannot use their time or reset their confirmations.
        var pending = recordings.Except(ready).ToList();
        var seriesTimed = pending.Where(r => r.Event != null && UsesSeriesTiming(config, r.Event)).ToList();

        // Optional status checks must not hold the scheduler through an outage.
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            budget.CancelAfter(TimeSpan.FromSeconds(10));
            foreach (var recording in pending.Except(seriesTimed))
            {
                if (_ffmpegRecorder.IsFinalizing(recording.Id))
                {
                    _earlyFinishGuard.Forget(recording.Id);
                    continue;
                }
                try
                {
                    if (await ShouldStopEarlyAsync(recording, budget.Token))
                        ready.Add(recording);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    _earlyFinishGuard.RetainOnly(seriesTimed.Select(r => r.Id));
                    break;
                }
            }
        }

        using (var seriesBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            seriesBudget.CancelAfter(SeriesTimingTickBudget);
            foreach (var recording in seriesTimed)
            {
                if (_ffmpegRecorder.IsFinalizing(recording.Id))
                {
                    _earlyFinishGuard.Forget(recording.Id);
                    continue;
                }
                try
                {
                    if (await ShouldStopEarlyAsync(recording, seriesBudget.Token))
                        ready.Add(recording);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Only the series timed recordings lose their state. The
                    // next pass asks again.
                    foreach (var skipped in seriesTimed)
                        _earlyFinishGuard.Forget(skipped.Id);
                    break;
                }
            }
        }
        return ready;
    }

    public async Task<bool> IsReadyToStopAsync(DvrRecording recording, CancellationToken cancellationToken = default)
    {
        // Finalizing another recording can take minutes. Recheck this row before stopping it.
        await _db.Entry(recording).ReloadAsync(cancellationToken);
        if (_ffmpegRecorder.IsFinalizing(recording.Id) || _db.Entry(recording).State == EntityState.Detached ||
            recording.Status != DvrRecordingStatus.Recording || recording.Method != DvrRecordingMethod.Live)
            return false;
        if (FinishRequestIsDue(recording.Id, DateTime.UtcNow))
        {
            _logger.LogInformation("[DVR] Recording {Id}: the requested finish time arrived; stopping it as finished", recording.Id);
            return true;
        }
        if (recording.ScheduledEnd.AddMinutes(recording.PostPadding) <= DateTime.UtcNow)
        {
            if (await ShouldExtendForOvertimeAsync(recording, cancellationToken))
                return false;
            await _db.Entry(recording).ReloadAsync(cancellationToken);
            return !_ffmpegRecorder.IsFinalizing(recording.Id) && _db.Entry(recording).State != EntityState.Detached &&
                recording.Status == DvrRecordingStatus.Recording && recording.Method == DvrRecordingMethod.Live &&
                recording.ScheduledEnd.AddMinutes(recording.PostPadding) <= DateTime.UtcNow;
        }
        // A pending finish sets the stop time. An early stop from the feed
        // would only be skipped at the last check, on every pass.
        if (_finishRequests.ContainsKey(recording.Id))
            return false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            return await ShouldStopEarlyAsync(recording, budget.Token, logDecision: true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _earlyFinishGuard.Forget(recording.Id);
            return false;
        }
    }

    private async Task<bool> ShouldStopEarlyAsync(DvrRecording recording, CancellationToken cancellationToken,
        bool logDecision = false)
    {
        var config = await _configService.GetConfigAsync();
        if (!config.DvrEarlyFinishGuardEnabled || !recording.EventId.HasValue)
        {
            _earlyFinishGuard.Forget(recording.Id);
            return false;
        }

        var evt = await _db.Events.AsNoTracking().Include(e => e.League)
            .FirstOrDefaultAsync(e => e.Id == recording.EventId.Value, cancellationToken);
        var leagueId = evt?.League?.ExternalId;
        var hasLivescoreIdentity = !string.IsNullOrWhiteSpace(evt?.ExternalId) && !string.IsNullOrWhiteSpace(leagueId);
        var seriesTiming = evt != null && UsesSeriesTiming(config, evt);
        if (evt == null || (!hasLivescoreIdentity && !seriesTiming))
        {
            _earlyFinishGuard.Forget(recording.Id);
            return false;
        }

        var eventId = recording.EventId;
        var actualStart = recording.ActualStart;
        var scores = hasLivescoreIdentity
            ? await _sportarrApiClient.GetDvrLivescoreByLeagueAsync(leagueId!, cancellationToken)
            : null;
        var matches = scores?.Where(score => score.EventId == evt.ExternalId && score.LeagueId == leagueId).ToList();
        var score = matches?.Count == 1 ? matches[0] : null;
        if (score?.RequestOrigin != _sportarrApiClient.DvrLiveSourceOrigin)
            score = null;

        // The livescore feed has no motorsport. Ask the series timing source
        // only when the feed has nothing usable for this event.
        MotorsportLiveStatus? series = null;
        if (seriesTiming && (score == null || !score.IsFresh(DateTimeOffset.UtcNow)))
            series = await GetSeriesStatusAsync(evt, recording, cancellationToken);

        config = await _configService.GetConfigAsync();
        await _db.Entry(recording).ReloadAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!config.DvrEarlyFinishGuardEnabled || _ffmpegRecorder.IsFinalizing(recording.Id) ||
            _db.Entry(recording).State == EntityState.Detached ||
            recording.EventId != eventId || recording.ActualStart != actualStart)
        {
            _earlyFinishGuard.Forget(recording.Id);
            return false;
        }
        var currentIdentity = await _db.Events.AsNoTracking()
            .Where(e => e.Id == eventId)
            .Select(e => new { e.ExternalId, e.LeagueId, e.EventDate,
                LeagueExternalId = e.League != null ? e.League.ExternalId : null })
            .SingleOrDefaultAsync(cancellationToken);
        if (currentIdentity == null || currentIdentity.ExternalId != evt.ExternalId ||
            currentIdentity.LeagueId != evt.LeagueId || currentIdentity.LeagueExternalId != leagueId ||
            currentIdentity.EventDate > DateTime.UtcNow)
        {
            _earlyFinishGuard.Forget(recording.Id);
            return false;
        }

        if (series == null)
            return _earlyFinishGuard.Observe(recording, score, evt.ExternalId ?? "", leagueId ?? "",
                DateTimeOffset.UtcNow, config.DvrEarlyFinishBufferMinutes);

        _earlyFinishGuard.Forget(recording.Id);
        if (!config.DvrMotorsportSeriesTimingEnabled || series.Phase != MotorsportLivePhase.Finished ||
            !series.Confirmed || !series.FinishedDuringRecording || series.FinishedAt == null)
            return false;

        var buffer = Math.Clamp(config.DvrEarlyFinishBufferMinutes, 0, 60);
        if (DateTimeOffset.UtcNow < series.FinishedAt.Value.AddMinutes(buffer))
            return false;

        if (logDecision)
        {
            _logger.LogInformation(
                "[DVR] Early finish guard: series timing ({Source}) shows '{Session}' finished at {FinishedAt:o} ({Basis}); " +
                "stopping recording {Id} for '{Title}' after the {Buffer}m buffer",
                series.Source, series.SessionName, series.FinishedAt.Value,
                series.FinishedAtReported ? "reported by the source" : "first seen", recording.Id, evt.Title, buffer);
        }
        return true;
    }

    /// <summary>
    /// Ask the series timing source, inside its own time limit. A slow source
    /// then cannot use the time of the checks for other recordings.
    /// </summary>
    private async Task<MotorsportLiveStatus?> GetSeriesStatusAsync(
        Event evt, DvrRecording recording, CancellationToken cancellationToken, TimeSpan? limit = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(limit ?? SeriesTimingBudget);
        try
        {
            return await _motorsportLive!.GetStatusAsync(evt, recording, budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// True when the series timing setting is on and a timing source covers
    /// the league of the event.
    /// </summary>
    private bool UsesSeriesTiming(Config config, Event evt) =>
        config.DvrMotorsportSeriesTimingEnabled && _motorsportLive?.ResolveSeries(evt.League) != null;

    /// <summary>
    /// Overtime guard: before an event-linked live recording is stopped at
    /// its scheduled end, ask the league's livescore feed whether the event
    /// is still in progress. If it is, push ScheduledEnd out another
    /// increment (which the scheduler and watchdog both respect) instead of
    /// cutting off the finish - the padding-based cutoff losing overtime,
    /// extra innings, and stoppage time is the classic sports DVR failure.
    /// Extension only happens on POSITIVE evidence: the event must appear
    /// in the feed with a non-terminal status. No feed, no match, an error,
    /// or the cap reached all mean "stop as scheduled", so the guard can
    /// never keep a recording alive on ambiguity.
    /// </summary>
    public async Task<bool> ShouldExtendForOvertimeAsync(DvrRecording recording, CancellationToken cancellationToken = default)
    {
        if (recording.EventId == null || recording.Method != DvrRecordingMethod.Live)
            return false;

        // A finish request says that the event is over. Do not extend past it.
        if (_finishRequests.ContainsKey(recording.Id))
            return false;

        try
        {
            var config = await _configService.GetConfigAsync();
            if (!config.DvrOvertimeGuardEnabled || config.DvrOvertimeMaxExtensionMinutes <= 0)
                return false;

            if (ExtensionRoomMinutes(recording, config.DvrOvertimeMaxExtensionMinutes) <= 0)
            {
                _logger.LogWarning(
                    "[DVR] Recording {Id} hit the overtime extension ceiling ({Max}m); stopping at current end",
                    recording.Id, config.DvrOvertimeMaxExtensionMinutes);
                return false;
            }

            var evt = await _db.Events
                .Include(e => e.League)
                .FirstOrDefaultAsync(e => e.Id == recording.EventId.Value, cancellationToken);
            var hasLivescoreIdentity = evt?.ExternalId != null && evt.League?.ExternalId != null;
            var seriesTiming = evt != null && UsesSeriesTiming(config, evt);
            if (evt == null || (!hasLivescoreIdentity && !seriesTiming))
                return false;

            var eventId = recording.EventId;
            var livescore = hasLivescoreIdentity
                ? await _sportarrApiClient.GetDvrLivescoreByLeagueAsync(evt.League!.ExternalId!, cancellationToken)
                : null;
            var matches = livescore?.Where(l => l.EventId == evt.ExternalId && l.LeagueId == evt.League?.ExternalId).ToList();
            var liveEntry = matches?.Count == 1 ? matches[0] : null;
            if (liveEntry?.RequestOrigin != _sportarrApiClient.DvrLiveSourceOrigin)
                liveEntry = null;

            // The livescore feed has no motorsport. Ask the series timing source
            // only when the feed has nothing usable for this event.
            MotorsportLiveStatus? series = null;
            if (seriesTiming && (liveEntry == null || !liveEntry.IsFresh(DateTimeOffset.UtcNow)))
            {
                var left = OvertimeSeriesPassLimit - _overtimeSeriesSpent;
                if (left >= OvertimeSeriesTimingMinimum)
                {
                    var spent = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        series = await GetSeriesStatusAsync(evt, recording, cancellationToken,
                            left < OvertimeSeriesLookupLimit ? left : OvertimeSeriesLookupLimit);
                    }
                    finally
                    {
                        _overtimeSeriesSpent += spent.Elapsed;
                    }
                }
            }
            config = await _configService.GetConfigAsync();

            // An extend call can land while the feed request runs. Read the
            // row again inside the gate and check the cap again there.
            await _endChangeGate.WaitAsync(cancellationToken);
            try
            {
                await _db.Entry(recording).ReloadAsync(cancellationToken);
                if (_db.Entry(recording).State == EntityState.Detached ||
                    recording.Status != DvrRecordingStatus.Recording || recording.Method != DvrRecordingMethod.Live ||
                    recording.EventId != eventId || recording.ScheduledEnd.AddMinutes(recording.PostPadding) > DateTime.UtcNow)
                    return true;
                if (!config.DvrOvertimeGuardEnabled || config.DvrOvertimeMaxExtensionMinutes <= 0 ||
                    _finishRequests.ContainsKey(recording.Id))
                    return false;
                if (liveEntry == null || !liveEntry.IsFresh(DateTimeOffset.UtcNow) || !liveEntry.IsInProgress)
                {
                    return series != null && config.DvrMotorsportSeriesTimingEnabled &&
                        await ExtendForSeriesTimingInsideGateAsync(recording, evt, series, config, cancellationToken);
                }

                var extension = await ExtendInsideGateAsync(recording, OvertimeStepMinutes,
                    config.DvrOvertimeMaxExtensionMinutes, cancellationToken);
                if (extension.RowChanged)
                {
                    // Another writer changed the row. Decide again on the next pass.
                    _logger.LogInformation("[DVR] Overtime guard: recording {Id} not extended because {Reason}",
                        recording.Id, extension.Reason);
                    return true;
                }
                if (extension.Applied <= 0)
                {
                    _logger.LogWarning(
                        "[DVR] Recording {Id} hit the overtime extension ceiling ({Max}m); stopping at current end",
                        recording.Id, config.DvrOvertimeMaxExtensionMinutes);
                    return false;
                }

                _logger.LogInformation(
                    "[DVR] Overtime guard: '{Title}' is still in progress ({Status}); extended recording {Id} by {Step}m ({Total}m/{Max}m used)",
                    evt.Title, liveEntry.Status, recording.Id, extension.Applied,
                    extension.Used, config.DvrOvertimeMaxExtensionMinutes);
                return true;
            }
            finally
            {
                _endChangeGate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[DVR] Overtime check failed for recording {Id}; stopping as scheduled", recording.Id);
            return false;
        }
    }

    /// <summary>
    /// Overtime guard for a motorsport session that the series timing source
    /// reports. A live session extends the recording one step, and so does a
    /// session whose start time passed before it began. When the Early Finish
    /// Guard is on, a session that finished during the recording keeps the
    /// recording until the buffer after the finish ends. Call this only
    /// inside the gate.
    /// </summary>
    /// <returns>True when the recording must not stop now.</returns>
    private async Task<bool> ExtendForSeriesTimingInsideGateAsync(
        DvrRecording recording, Event evt, MotorsportLiveStatus series, Config config, CancellationToken cancellationToken)
    {
        int minutes;
        string state;
        if (series.Phase == MotorsportLivePhase.Live)
        {
            minutes = OvertimeStepMinutes;
            state = "is live";
        }
        else if (series.Phase == MotorsportLivePhase.NotStarted && series.SessionStart.HasValue &&
                 series.SessionStart.Value <= DateTimeOffset.UtcNow)
        {
            // The start time passed, but the session has not begun. The
            // start is late, so the session still runs after the end.
            minutes = OvertimeStepMinutes;
            state = $"has not started, but its start time {series.SessionStart.Value:o} has passed";
        }
        else if (series.Phase == MotorsportLivePhase.Finished && config.DvrEarlyFinishGuardEnabled &&
                 series.FinishedDuringRecording && series.FinishedAt.HasValue)
        {
            // The buffer after a finish belongs to the Early Finish Guard.
            // When that guard is off, its buffer setting is hidden and unused.
            var buffer = Math.Clamp(config.DvrEarlyFinishBufferMinutes, 0, 60);
            var remaining = (series.FinishedAt.Value.AddMinutes(buffer) - DateTimeOffset.UtcNow).TotalMinutes;
            if (remaining <= 0)
                return false;
            minutes = (int)Math.Ceiling(remaining);
            state = $"finished at {series.FinishedAt.Value:o}; keeping the {buffer}m buffer";
        }
        else
        {
            return false;
        }

        var extension = await ExtendInsideGateAsync(recording, minutes, config.DvrOvertimeMaxExtensionMinutes, cancellationToken);
        if (extension.RowChanged)
        {
            _logger.LogInformation("[DVR] Overtime guard: recording {Id} not extended because {Reason}",
                recording.Id, extension.Reason);
            return true;
        }
        if (extension.Applied <= 0)
        {
            _logger.LogWarning(
                "[DVR] Recording {Id} hit the overtime extension ceiling ({Max}m); stopping at current end",
                recording.Id, config.DvrOvertimeMaxExtensionMinutes);
            return false;
        }

        _logger.LogInformation(
            "[DVR] Overtime guard: series timing ({Source}) shows '{Session}' {State}; extended recording {Id} for '{Title}' " +
            "by {Step}m ({Total}m/{Max}m used)",
            series.Source, series.SessionName, state, recording.Id, evt.Title, extension.Applied,
            extension.Used, config.DvrOvertimeMaxExtensionMinutes);
        return true;
    }

    private readonly record struct ExtensionChange(int Applied, int Used, bool RowChanged)
    {
        /// <summary>Why nothing was applied, or null when the end moved.</summary>
        public string? Reason => Applied > 0 ? null : RowChanged ? "the row changed during the check" : "the extension cap is reached";
    }

    /// <summary>
    /// Move the end of a recording later. Call this only inside the gate,
    /// with a row that was read inside the gate. The scheduler and the
    /// watchdog read ScheduledEnd from the row on each tick, so a running
    /// recorder keeps going until the new end. The cap counts from
    /// OriginalScheduledEnd, which the row keeps, so the cap holds after a
    /// restart. When less room is left than asked, the room left is used.
    /// </summary>
    private async Task<ExtensionChange> ExtendInsideGateAsync(
        DvrRecording recording, int minutes, int capMinutes, CancellationToken cancellationToken)
    {
        var room = ExtensionRoomMinutes(recording, capMinutes);
        if (room <= 0)
            return new ExtensionChange(0, UsedExtensionMinutes(recording), false);

        var applied = Math.Min(minutes, room);
        var oldEnd = recording.ScheduledEnd;
        var newEnd = oldEnd.AddMinutes(applied);
        var original = recording.OriginalScheduledEnd ?? oldEnd;
        var status = recording.Status;
        var updatedAt = DateTime.UtcNow;

        // Write only when the row still holds the values read in the gate.
        // A writer outside the gate, such as a status change, then wins.
        var changed = await _db.DvrRecordings
            .Where(r => r.Id == recording.Id && r.ScheduledEnd == oldEnd && r.Status == status)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(r => r.ScheduledEnd, newEnd)
                .SetProperty(r => r.OriginalScheduledEnd, original)
                .SetProperty(r => r.LastUpdated, updatedAt), cancellationToken);
        await _db.Entry(recording).ReloadAsync(cancellationToken);
        if (changed != 1)
            return new ExtensionChange(0, UsedExtensionMinutes(recording), true);
        return new ExtensionChange(applied, UsedExtensionMinutes(recording), false);
    }

    /// <summary>
    /// Whole minutes the end moved past the end before the first extension.
    /// </summary>
    internal static int UsedExtensionMinutes(DvrRecording recording)
    {
        if (recording.OriginalScheduledEnd == null)
            return 0;
        var used = (recording.ScheduledEnd - recording.OriginalScheduledEnd.Value).TotalMinutes;
        return used <= 0 ? 0 : (int)Math.Ceiling(used - 0.001);
    }

    /// <summary>
    /// Whole minutes left before the end reaches the original end plus the cap.
    /// </summary>
    internal static int ExtensionRoomMinutes(DvrRecording recording, int capMinutes)
    {
        var limit = (recording.OriginalScheduledEnd ?? recording.ScheduledEnd).AddMinutes(capMinutes);
        var room = (limit - recording.ScheduledEnd).TotalMinutes;
        return room <= 0 ? 0 : (int)Math.Floor(room + 0.001);
    }

    /// <summary>
    /// Total extension cap for a recording. The overtime ceiling setting is
    /// the cap when it is above 0. Otherwise the fixed safety cap applies.
    /// </summary>
    public static int ExtensionCapMinutes(Config config) =>
        config.DvrOvertimeMaxExtensionMinutes > 0 ? config.DvrOvertimeMaxExtensionMinutes : ExtensionSafetyCapMinutes;

    private static bool FinishRequestIsDue(int recordingId, DateTime now) =>
        _finishRequests.TryGetValue(recordingId, out var finishAt) && finishAt <= now;

    /// <summary>
    /// Last check before a scheduled stop, after the finalizing hold is in
    /// place. It runs inside the gate. An extend call that finished before
    /// this check moved the end, so the stop does not run. An extend call
    /// after this check sees the finalizing hold and is refused.
    /// </summary>
    /// <returns>Why the stop must not run, or null when it can run.</returns>
    private async Task<string?> StopBlockerAsync(DvrRecording recording, DateTime expectedScheduledEnd)
    {
        await _endChangeGate.WaitAsync();
        try
        {
            await _db.Entry(recording).ReloadAsync();
            if (_db.Entry(recording).State == EntityState.Detached)
                return "the row is gone";
            if (recording.Status != DvrRecordingStatus.Recording)
                return $"the status changed to {recording.Status}";
            if (recording.ScheduledEnd != expectedScheduledEnd)
                return "the end changed";

            // A newer finish call can ask for a later stop than the decision saw.
            var now = DateTime.UtcNow;
            if (_finishRequests.TryGetValue(recording.Id, out var finishAt) && finishAt > now &&
                recording.ScheduledEnd.AddMinutes(recording.PostPadding) > now)
                return "a later finish is pending";
            return null;
        }
        finally
        {
            _endChangeGate.Release();
        }
    }

    /// <summary>
    /// Why the end of this recording cannot change, or null when it can.
    /// </summary>
    private string? EndChangeBlocker(DvrRecording recording)
    {
        if (recording.Status == DvrRecordingStatus.Scheduled)
            return null;
        if (recording.Status != DvrRecordingStatus.Recording)
            return $"The recording is {recording.Status}. Only a scheduled or running recording can change its end.";
        if (recording.Method != DvrRecordingMethod.Live)
            return "A catchup download is running. Its end cannot change.";
        if (_ffmpegRecorder.IsFinalizing(recording.Id))
            return "The recording is being finalized.";
        return null;
    }

    private async Task<DvrRecording?> LoadCurrentRecordingAsync(int id, CancellationToken cancellationToken)
    {
        var recording = await _db.DvrRecordings.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (recording == null)
            return null;
        // The context can already track this row. Read the stored values again.
        await _db.Entry(recording).ReloadAsync(cancellationToken);
        return _db.Entry(recording).State == EntityState.Detached ? null : recording;
    }

    /// <summary>
    /// Extend a scheduled or running recording by the given minutes. The
    /// extension uses the same path as the Overtime Guard and the same
    /// budget. When the budget has less room than the request, the call
    /// uses the room that is left. A pending finish request is dropped,
    /// because the caller says that the event goes on.
    /// </summary>
    public async Task<DvrEndChangeResult> ExtendRecordingAsync(
        int id, int minutes, string caller, CancellationToken cancellationToken = default)
    {
        if (minutes < 1 || minutes > MaxExtendMinutesPerCall)
            return DvrEndChangeResult.Fail(DvrEndChangeOutcome.Invalid,
                $"minutes must be a whole number from 1 to {MaxExtendMinutesPerCall}.");

        await _endChangeGate.WaitAsync(cancellationToken);
        try
        {
            var recording = await LoadCurrentRecordingAsync(id, cancellationToken);
            if (recording == null)
                return DvrEndChangeResult.Fail(DvrEndChangeOutcome.NotFound, "Recording not found.");
            var blocker = EndChangeBlocker(recording);
            if (blocker != null)
                return DvrEndChangeResult.Fail(DvrEndChangeOutcome.NotChangeable, blocker);

            var config = await _configService.GetConfigAsync();
            var cap = ExtensionCapMinutes(config);
            var previousEnd = recording.ScheduledEnd;
            var extension = await ExtendInsideGateAsync(recording, minutes, cap, cancellationToken);
            if (extension.RowChanged)
                return DvrEndChangeResult.Fail(DvrEndChangeOutcome.NotChangeable,
                    "The recording changed during the request. Try again.");
            if (extension.Applied <= 0)
            {
                _logger.LogInformation(
                    "[DVR] Extend request from {Caller} for recording {Id} refused: the extension cap of {Cap}m is reached",
                    caller, id, cap);
                return DvrEndChangeResult.Fail(DvrEndChangeOutcome.CapReached,
                    $"The extension cap of {cap} minutes is reached. The recording ends at its current end.",
                    recording.ScheduledEnd, extension.Used, cap);
            }

            var applied = extension.Applied;
            var total = extension.Used;
            var droppedFinish = _finishRequests.TryRemove(id, out _);

            // A hand extend is the user's new plan. Background time writers
            // keep it, so the row is pinned.
            recording.TimesPinned = true;
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "[DVR] Extend request from {Caller}: recording {Id} ({Status}) end moved from {OldEnd:o} to {NewEnd:o} " +
                "(+{Applied}m of {Requested}m asked, {Total}m/{Cap}m used){Dropped}",
                caller, id, recording.Status, previousEnd, recording.ScheduledEnd, applied, minutes, total, cap,
                droppedFinish ? "; the pending finish request is dropped" : "");

            return new DvrEndChangeResult(DvrEndChangeOutcome.Changed, null, recording.Status,
                previousEnd, recording.ScheduledEnd, null, applied, total, cap);
        }
        finally
        {
            _endChangeGate.Release();
        }
    }

    /// <summary>
    /// Finish a recording because the event is over. A running recording
    /// stops after the given delay through the same scheduler stop as the
    /// Early Finish Guard, so it completes and is imported, and no fallback
    /// channel takes over. A scheduled recording gets its end set to now
    /// plus the delay. The finish never moves an end later.
    /// </summary>
    public async Task<DvrEndChangeResult> FinishRecordingAsync(
        int id, int afterMinutes, string caller, CancellationToken cancellationToken = default)
    {
        if (afterMinutes < 0 || afterMinutes > MaxFinishDelayMinutes)
            return DvrEndChangeResult.Fail(DvrEndChangeOutcome.Invalid,
                $"afterMinutes must be a whole number from 0 to {MaxFinishDelayMinutes}.");

        await _endChangeGate.WaitAsync(cancellationToken);
        try
        {
            var recording = await LoadCurrentRecordingAsync(id, cancellationToken);
            if (recording == null)
                return DvrEndChangeResult.Fail(DvrEndChangeOutcome.NotFound, "Recording not found.");
            var blocker = EndChangeBlocker(recording);
            if (blocker != null)
                return DvrEndChangeResult.Fail(DvrEndChangeOutcome.NotChangeable, blocker);

            var cap = ExtensionCapMinutes(await _configService.GetConfigAsync());
            var used = UsedExtensionMinutes(recording);
            var now = DateTime.UtcNow;
            var finishAt = now.AddMinutes(afterMinutes);
            var previousEnd = recording.ScheduledEnd;

            if (recording.Status == DvrRecordingStatus.Recording)
            {
                // The window end can come first. Then the normal stop applies.
                var windowEnd = NormalizeToUtc(recording.ScheduledEnd).AddMinutes(recording.PostPadding);
                if (finishAt > windowEnd)
                    finishAt = windowEnd;
                _finishRequests[id] = finishAt;
                _logger.LogInformation(
                    "[DVR] Finish request from {Caller}: recording {Id} stops as finished at {FinishAt:o} " +
                    "(in {After}m; scheduled end {End:o} stays)",
                    caller, id, finishAt, afterMinutes, previousEnd);
                return new DvrEndChangeResult(DvrEndChangeOutcome.Changed, null, recording.Status,
                    previousEnd, recording.ScheduledEnd, finishAt, 0, used, cap);
            }

            // The recording has not started. Its padding still applies when it runs.
            var currentEnd = NormalizeToUtc(recording.ScheduledEnd);
            var newEnd = finishAt < currentEnd ? finishAt : currentEnd;
            if (newEnd <= NormalizeToUtc(recording.ScheduledStart) ||
                (recording.Method == DvrRecordingMethod.Live && newEnd.AddMinutes(recording.PostPadding) <= now))
            {
                return DvrEndChangeResult.Fail(DvrEndChangeOutcome.NotChangeable,
                    "The recording has not started, and this end leaves nothing to record. Cancel it instead.");
            }

            // A finish that moves the end is the user's new plan. A finish
            // that changes nothing must not freeze the window.
            var endChanged = newEnd != currentEnd;
            recording.ScheduledEnd = newEnd;
            if (endChanged) recording.TimesPinned = true;
            recording.LastUpdated = now;
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "[DVR] Finish request from {Caller}: scheduled recording {Id} end moved from {OldEnd:o} to {NewEnd:o}",
                caller, id, previousEnd, newEnd);
            // The recorder stops after the post padding, so that is the real finish time.
            return new DvrEndChangeResult(DvrEndChangeOutcome.Changed, null, recording.Status,
                previousEnd, newEnd, newEnd.AddMinutes(recording.PostPadding), 0, used, cap);
        }
        finally
        {
            _endChangeGate.Release();
        }
    }

    /// <summary>
    /// A status counts as in-progress when the event appears in the
    /// livescore feed and its status is not one of the known terminal or
    /// pre-game labels. Being listed in the feed at all is already strong
    /// evidence of liveness; the label check filters the edges.
    /// </summary>
    public static bool IndicatesInProgress(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return false;

        var s = status.Trim().ToLowerInvariant();

        // Pre-game labels
        if (s is "scheduled" or "not started" or "ns" or "time to be defined" or "tbd")
            return false;

        // Terminal labels
        if (s.Contains("finish") || s.Contains("final") || s.Contains("ended") ||
            s.Contains("completed") || s.Contains("after") ||
            s is "ft" or "aet" or "aot" or "pen" or "postponed" or "cancelled" or "canceled" or "abandoned" or "suspended")
            return false;

        // Everything else on a live feed ("live", "1st half", "q3", "ht",
        // period/lap/round descriptors...) counts as in progress.
        return true;
    }

    /// <summary>
    /// Schedule recordings for an event based on channel-league mappings
    /// </summary>
    public async Task<List<DvrRecording>> ScheduleRecordingsForEventAsync(int eventId)
    {
        var evt = await _db.Events
            .Include(e => e.League)
            .FirstOrDefaultAsync(e => e.Id == eventId);

        if (evt == null || evt.League == null)
        {
            throw new ArgumentException($"Event {eventId} not found or has no league");
        }

        // A per-event channel named for the event comes first. Then the
        // team preference and the league preference follow. A per-event slot
        // that names another match is skipped, as on the other paths.
        var config = await _configService.GetConfigAsync();
        var picker = new EventChannelPicker(
            _db, _iptvService,
            new EventChannelResolverService(_db, NullLogger<EventChannelResolverService>.Instance, _configService),
            config.TimeZone);
        var channel = await picker.PickAsync(evt);

        if (channel == null)
        {
            _logger.LogWarning("[DVR] No channel mapped to league {League} for event {Event}",
                evt.League.Name, evt.Title);
            return new List<DvrRecording>();
        }

        var recordings = new List<DvrRecording>();

        // Check if recording already exists for this event
        var existingRecording = await _db.DvrRecordings
            .FirstOrDefaultAsync(r => r.EventId == eventId && r.Status != DvrRecordingStatus.Cancelled);

        if (existingRecording != null)
        {
            _logger.LogDebug("[DVR] Recording already exists for event {EventId}", eventId);
            return recordings;
        }

        // Create recording
        var recording = await ScheduleRecordingAsync(new ScheduleDvrRecordingRequest
        {
            EventId = eventId,
            ChannelId = channel.Id,
            ScheduledStart = evt.EventDate,
            ScheduledEnd = evt.EventDate.AddHours(3), // Default 3 hour duration
            PrePadding = 5,
            PostPadding = 30  // Extra padding for sports events
        });

        if (recording != null)
            recordings.Add(recording);

        return recordings;
    }

    // ============================================================================
    // Helpers
    // ============================================================================

    /// <summary>
    /// Probe a finalized recording and replace its assumed channel quality
    /// with the media file's detected quality.
    /// </summary>
    /// <param name="probeFileAsync">Stands in for the recorder's probe in tests.</param>
    public async Task<MediaProbeResult?> ProbeCompletedOutputAsync(
        DvrRecording recording,
        Func<string, Task<MediaProbeResult>>? probeFileAsync = null)
    {
        if (string.IsNullOrWhiteSpace(recording.OutputPath) || !File.Exists(recording.OutputPath))
        {
            return null;
        }

        try
        {
            var probeResult = await (probeFileAsync ?? _ffmpegRecorder.ProbeFileAsync)(recording.OutputPath);
            if (!probeResult.Success)
            {
                _logger.LogWarning("[DVR] Failed to probe recording {Id}: {Error}", recording.Id, probeResult.Error);
                return null;
            }

            recording.VideoWidth = probeResult.Width;
            recording.VideoHeight = probeResult.Height;
            recording.VideoCodec = probeResult.GetCodecDisplay();
            recording.AudioCodec = probeResult.AudioCodec;
            recording.AudioChannels = probeResult.AudioChannels;
            var resolution = probeResult.GetResolution();
            recording.Quality = QualityParser.MapQuality(QualityParser.QualitySource.IPTV, resolution, false).Name;

            if (probeResult.Height.HasValue && recording.ChannelId > 0)
            {
                // ExecuteUpdateAsync writes the channel row straight away.
                // It does not save the recording's pending changes, which
                // the finalize path owns.
                var measuredAt = DateTime.UtcNow;
                var measuredBitRate = probeResult.VideoBitrate ?? probeResult.TotalBitrate;
                await _db.IptvChannels
                    .Where(c => c.Id == recording.ChannelId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(c => c.MeasuredHeight, probeResult.Height)
                        .SetProperty(c => c.MeasuredFrameRate, probeResult.FrameRate)
                        .SetProperty(c => c.MeasuredBitRate, measuredBitRate)
                        .SetProperty(c => c.MeasuredAt, measuredAt));
            }

            return probeResult;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[DVR] Error probing recording {Id}", recording.Id);
            return null;
        }
    }

    /// <summary>
    /// Rename a direct completed recording after the media probe replaces the
    /// channel's assumed quality with the file's detected quality. Also gives
    /// the finished capture its visible name.
    /// </summary>
    public async Task RenameCompletedOutputAsync(DvrRecording recording)
    {
        try
        {
            await RenameToDetectedQualityAsync(recording);
        }
        finally
        {
            // A capture the rename did not move still has to become visible.
            var revealed = await RevealFinishedCaptureAsync(recording.OutputPath);
            if (!string.IsNullOrEmpty(revealed))
                recording.OutputPath = revealed;
        }
    }

    /// <summary>
    /// Rename the capture to its detected-quality name.
    /// </summary>
    private async Task RenameToDetectedQualityAsync(DvrRecording recording)
    {
        if (!string.IsNullOrWhiteSpace(recording.ImportMode)
            || !recording.EventId.HasValue
            || string.IsNullOrWhiteSpace(recording.OutputPath)
            || !File.Exists(recording.OutputPath))
        {
            return;
        }

        var originalPath = recording.OutputPath;
        var finalContainer = Path.GetExtension(originalPath).TrimStart('.');
        if (string.IsNullOrWhiteSpace(finalContainer))
        {
            _logger.LogWarning(
                "[DVR] Cannot update the completed name for recording {Id}; the output path has no file extension: {Path}",
                recording.Id, originalPath);
            return;
        }

        string expectedPath;
        Event eventInfo;
        try
        {
            if (recording.Event == null)
            {
                await _db.Entry(recording).Reference(r => r.Event).LoadAsync();
            }
            if (recording.Event?.LeagueId.HasValue == true && recording.Event.League == null)
            {
                await _db.Entry(recording.Event).Reference(e => e.League).LoadAsync();
            }
            if (recording.Event == null)
            {
                return;
            }
            eventInfo = recording.Event;

            var settings = await GetMediaManagementSettingsAsync();
            if (!settings.RenameEvents)
            {
                return;
            }

            var episodeNumber = await _episodeNumberResolver.ResolveAsync(eventInfo);
            if (!eventInfo.EpisodeNumber.HasValue || eventInfo.EpisodeNumber.Value != episodeNumber)
            {
                eventInfo.EpisodeNumber = episodeNumber;
            }

            var filename = BuildEventOutputFileName(recording, eventInfo, settings, finalContainer, episodeNumber);
            expectedPath = Path.Combine(Path.GetDirectoryName(originalPath) ?? string.Empty, filename);
            expectedPath = await ClaimFreeOutputPathAsync(expectedPath, recording);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "[DVR] Could not build the detected-quality name for recording {Id}; keeping {Path}",
                recording.Id, originalPath);
            return;
        }

        if (PathsMatch(originalPath, expectedPath))
        {
            return;
        }

        var moved = false;
        var linkedFiles = new List<EventFile>();
        var linkedEvents = new List<Event>();
        try
        {
            linkedFiles = await _db.EventFiles.Where(f => f.FilePath == originalPath).ToListAsync();
            linkedEvents = await _db.Events.Where(e => e.FilePath == originalPath).ToListAsync();
            SelfMoveTracker.Register(originalPath, expectedPath);
            File.Move(originalPath, expectedPath);
            moved = true;
            recording.OutputPath = expectedPath;
            foreach (var linkedFile in linkedFiles)
            {
                linkedFile.FilePath = expectedPath;
            }
            foreach (var linkedEvent in linkedEvents)
            {
                linkedEvent.FilePath = expectedPath;
            }
            await _db.SaveChangesAsync();
            _logger.LogInformation(
                "[DVR] Updated completed recording {Id} to its detected-quality name: {Path}",
                recording.Id, expectedPath);
        }
        catch (Exception ex)
        {
            if (moved)
            {
                try
                {
                    SelfMoveTracker.Register(expectedPath, originalPath);
                    File.Move(expectedPath, originalPath);
                }
                catch (Exception rollbackEx)
                {
                    recording.OutputPath = expectedPath;
                    _logger.LogError(rollbackEx,
                        "[DVR] Could not restore recording {Id} after its path update failed; the file remains at {Path}",
                        recording.Id, expectedPath);
                    return;
                }
            }

            recording.OutputPath = originalPath;
            foreach (var linkedFile in linkedFiles)
            {
                linkedFile.FilePath = originalPath;
            }
            foreach (var linkedEvent in linkedEvents)
            {
                linkedEvent.FilePath = originalPath;
            }
            _logger.LogWarning(ex,
                "[DVR] Could not rename completed recording {Id}; keeping {Path}",
                recording.Id, originalPath);
        }
    }

    /// <summary>
    /// Generate output path for DVR recording using the same folder structure as regular imports.
    /// Uses MediaManagementSettings and FileNamingService for consistency with indexer downloads.
    /// Public so CatchupDownloadService produces identical event-aware paths for archive downloads.
    /// </summary>
    public async Task<string> GenerateOutputPathAsync(DvrRecording recording)
    {
        var config = await _configService.GetConfigAsync();
        var settings = await GetMediaManagementSettingsAsync();

        // An explicitly configured DVR recording path always wins - it exists
        // precisely so raw captures can be isolated from the media library.
        // If it is unusable, FAIL the recording with a clear error instead of
        // silently falling back into a Media Management root: a silent
        // fallback drops raw captures into the production library, which is
        // worse than no recording. Only when no DVR path is configured does
        // the root-folder selection below apply.
        var configuredDvrPath = (config.DvrRecordingPath ?? string.Empty).Trim();
        string basePath;
        if (!string.IsNullOrEmpty(configuredDvrPath))
        {
            try
            {
                Directory.CreateDirectory(configuredDvrPath);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"The configured DVR Recording Path '{configuredDvrPath}' is not accessible ({ex.Message}). " +
                    "Fix the path in IPTV > Options > Recording or clear it to record into a Media Management root folder.",
                    ex);
            }
            basePath = configuredDvrPath;
        }
        else
        {
            // Get root folder (same logic as FileImportService). Root folders live
            // in the RootFolders table, loaded + live-state-refreshed here.
            var rootFolders = await RootFolderLoader.LoadAsync(_db, _diskSpaceService);
            var rootFolder = rootFolders
                .Where(rf => rf.Accessible)
                .OrderByDescending(rf => rf.FreeSpace)
                .FirstOrDefault();

            if (rootFolder == null)
            {
                // Recording to the application directory was the old answer
                // here. In Docker that is /app, which is not a mounted volume,
                // so those recordings were invisible on the host, grew the
                // container's writable layer, and were lost on the next
                // update. Refusing matches what the configured-path branch
                // above already does: no recording beats a recording the user
                // cannot find and will lose.
                throw new InvalidOperationException(
                    "No DVR Recording Path is set and no accessible root folder exists, so there is nowhere " +
                    "durable to record. Set a path in IPTV > Options > Recording, or add a root folder in " +
                    "Settings > Media Management.");
            }

            basePath = rootFolder.Path;
        }

        // Get container format
        var container = config.DvrContainer ?? "mp4";
        container = container.TrimStart('.').ToLowerInvariant();

        container = CaptureContainer(container, config.DvrVideoCodec ?? "copy");

        // Build destination path using same logic as FileImportService
        var destinationPath = basePath;

        if (recording.Event != null)
        {
            // Linked to an event - use same folder structure as regular imports
            var eventInfo = recording.Event;

            // The folder and file name use the league name. Without the league
            // they fall back to the sport, as in "Motorsport" for Formula 1.
            // Load it only when this context tracks the event.
            if (eventInfo.LeagueId.HasValue && eventInfo.League == null &&
                _db.Entry(eventInfo).State != EntityState.Detached)
            {
                await _db.Entry(eventInfo).Reference(e => e.League).LoadAsync();
            }

            // IMPORTANT: Calculate episode number BEFORE building folder path
            // This ensures the {Episode} token in EventFolderFormat has the correct value
            var episodeNumber = await _episodeNumberResolver.ResolveAsync(eventInfo);

            // Update event's episode number if needed
            if (!eventInfo.EpisodeNumber.HasValue || eventInfo.EpisodeNumber.Value != episodeNumber)
            {
                eventInfo.EpisodeNumber = episodeNumber;
            }

            // Build folder path using granular folder settings (league/season/event folders)
            // Now uses the correct episode number
            var folderPath = _namingService.BuildFolderPath(settings, eventInfo);
            if (!string.IsNullOrWhiteSpace(folderPath))
            {
                destinationPath = Path.Combine(destinationPath, folderPath);
            }

            var filename = BuildEventOutputFileName(recording, eventInfo, settings, container, episodeNumber);
            destinationPath = Path.Combine(destinationPath, filename);
        }
        else
        {
            // Manual recording (no linked event) - use DVR subfolder for organization
            var folderPath = Path.Combine(basePath, "DVR", "Manual");
            var timestamp = recording.ScheduledStart.ToString("yyyy-MM-dd_HHmm");
            var partSuffix = !string.IsNullOrEmpty(recording.PartName)
                ? $" - {SanitizeFileName(recording.PartName)}"
                : "";
            var filename = $"{SanitizeFileName(recording.Title)}{partSuffix} [{timestamp}].{container}";
            destinationPath = Path.Combine(folderPath, filename);
        }

        // Ensure directory exists
        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
            _logger.LogDebug("[DVR] Created directory: {Directory}", directory);
        }

        destinationPath = await ClaimFreeOutputPathAsync(destinationPath, recording);

        return HideWhileWriting(destinationPath);
    }

    private string BuildEventOutputFileName(
        DvrRecording recording,
        Event eventInfo,
        MediaManagementSettings settings,
        string container,
        int episodeNumber)
    {
        var brandingDate = eventInfo.BroadcastDate ?? eventInfo.EventDate.Date;
        var season = eventInfo.SeasonNumber?.ToString("0000") ?? eventInfo.Season ?? brandingDate.Year.ToString();
        var episode = episodeNumber.ToString("00");

        if (!settings.RenameEvents)
        {
            // Sportarr makes this file, so there is no release name to keep.
            // The episode tag stays. Without it a media server can merge two
            // sessions of one day into one episode (issue #409).
            var timestamp = recording.ScheduledStart.ToString("yyyy-MM-dd_HHmm");
            var unrenamedPartSuffix = !string.IsNullOrEmpty(recording.PartName)
                ? $" - {SanitizeFileName(recording.PartName)}"
                : "";
            var episodeTag = SanitizeFileName(FileNamingService.SeasonEpisodeTag(season, episode, eventInfo.EpisodeDigits));
            return $"{SanitizeFileName(eventInfo.Title)} - {episodeTag}{unrenamedPartSuffix} [{timestamp}].{container}";
        }

        var partSuffix = !string.IsNullOrEmpty(recording.PartName)
            ? $" - {recording.PartName}"
            : "";
        var tokens = new FileNamingTokens
        {
            EventTitle = eventInfo.Title,
            EventTitleThe = eventInfo.Title,
            SportarrId = eventInfo.ExternalId ?? string.Empty,
            AirDate = brandingDate,
            Quality = recording.Quality ?? "HDTV-1080p",
            QualityFull = $"{recording.Quality ?? "HDTV-1080p"}.DVR",
            ReleaseGroup = "DVR",
            OriginalTitle = recording.Title,
            OriginalFilename = recording.Title,
            Series = eventInfo.League?.Name ?? eventInfo.Sport,
            Season = season,
            Episode = episode,
            EpisodeDigits = eventInfo.EpisodeDigits,
            Part = partSuffix
        };

        return _namingService.BuildFileName(
            settings.StandardFileFormat,
            tokens,
            $".{container}",
            settings.ReplaceIllegalCharacters);
    }

    /// <summary>
    /// Pick a name no other recording has taken.
    ///
    /// The name is built from the event and the scheduled start, and a
    /// fallback rotation carries both forward, so every attempt at one event
    /// resolved to the same file. Each finished capture then remuxed onto it,
    /// and a completed race was replaced by a forty second fragment from a
    /// later rotation (issue #259).
    ///
    /// A recording keeps whatever name it already has: this is about two
    /// recordings wanting one name, not about a retry of the same one.
    /// </summary>
    private async Task<string> ClaimFreeOutputPathAsync(string candidate, DvrRecording recording)
    {
        var directory = Path.GetDirectoryName(candidate) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(candidate);
        var extension = Path.GetExtension(candidate);

        for (var attempt = 1; attempt < 100; attempt++)
        {
            var path = attempt == 1
                ? candidate
                : Path.Combine(directory, $"{stem} ({attempt}){extension}");

            if (await IsOutputPathFreeAsync(path, recording))
            {
                if (attempt > 1)
                {
                    _logger.LogInformation(
                        "[DVR] Recording {Id} writes to {Path}; the name it would have used belongs to another recording of the same event",
                        recording.Id, path);
                }

                return path;
            }
        }

        // A hundred recordings of one event is not a real situation, but a
        // name nothing else holds still beats writing over one that exists.
        return Path.Combine(directory, $"{stem} ({recording.Id}){extension}");
    }

    /// <summary>
    /// True when no other recording holds this name and nothing sits there.
    /// Every container is checked, since a capture is written as .ts and may
    /// then be remuxed to .mp4 or .mkv under the same stem.
    /// </summary>
    private async Task<bool> IsOutputPathFreeAsync(string path, DvrRecording recording)
    {
        // The recording's own file is not in its way.
        if (!string.IsNullOrEmpty(recording.OutputPath)
            && PathsMatch(StripInProgressPrefix(recording.OutputPath), path))
        {
            return true;
        }

        foreach (var container in new[] { path, Path.ChangeExtension(path, ".ts"), Path.ChangeExtension(path, ".mp4"), Path.ChangeExtension(path, ".mkv") })
        {
            if (File.Exists(container) || File.Exists(HideWhileWriting(container)))
            {
                return false;
            }
        }

        var stem = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, Path.GetFileNameWithoutExtension(path));
        var taken = await _db.DvrRecordings
            .Where(r => r.Id != recording.Id && r.OutputPath != null && r.OutputPath != "")
            .Select(r => r.OutputPath!)
            .ToListAsync();

        return !taken.Any(other => PathsMatch(
            Path.Combine(Path.GetDirectoryName(StripInProgressPrefix(other)) ?? string.Empty,
                Path.GetFileNameWithoutExtension(StripInProgressPrefix(other))),
            stem));
    }

    private static string StripInProgressPrefix(string path)
    {
        var directory = Path.GetDirectoryName(path);
        var filename = Path.GetFileName(path);
        if (string.IsNullOrEmpty(filename) || !filename.StartsWith(InProgressPrefix, StringComparison.Ordinal))
            return path;

        var visible = filename.Substring(InProgressPrefix.Length);
        return string.IsNullOrEmpty(directory) ? visible : Path.Combine(directory, visible);
    }

    private static bool PathsMatch(string a, string b)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return string.Equals(a.TrimEnd(Path.DirectorySeparatorChar), b.TrimEnd(Path.DirectorySeparatorChar), comparison);
    }

    /// <summary>
    /// Containers whose stream-copy capture goes to a transport stream first.
    /// A live IPTV feed can carry a corrupt audio frame. Muxing it straight into
    /// mp4 or mkv stops the whole recording. A .ts capture keeps going, and a
    /// crashed recorder still leaves a playable file. Finalize remuxes the file
    /// to the configured container. It keeps the .ts when the remux fails.
    /// </summary>
    internal static readonly IReadOnlySet<string> ContainersCapturedAsTransportStream =
        new HashSet<string> { "mp4", "mkv" };

    /// <summary>
    /// The container a recording is captured in, for the configured output
    /// container and video codec. Re-encoding writes the output container
    /// directly; see <see cref="ContainersCapturedAsTransportStream"/>.
    /// </summary>
    internal static string CaptureContainer(string container, string videoCodec)
    {
        var copiesVideo = string.Equals(videoCodec, "copy", StringComparison.OrdinalIgnoreCase);
        return copiesVideo && ContainersCapturedAsTransportStream.Contains(container) ? "ts" : container;
    }

    /// <summary>
    /// Prefix of a capture that is still being written.
    /// </summary>
    public const string InProgressPrefix = ".";

    /// <summary>
    /// Hide a capture from a media server while it is written. A partial
    /// transport stream still plays, so Plex, Jellyfin and Emby all add a
    /// half-recorded event to the library on their next scan. Every one of
    /// them skips a file whose name starts with a dot. The extension is left
    /// alone because the catchup downloader reads the container from it.
    /// </summary>
    public static string HideWhileWriting(string path)
    {
        var directory = Path.GetDirectoryName(path);
        var filename = Path.GetFileName(path);
        if (string.IsNullOrEmpty(filename) || filename.StartsWith(InProgressPrefix, StringComparison.Ordinal))
            return path;

        var hidden = InProgressPrefix + filename;
        return string.IsNullOrEmpty(directory) ? hidden : Path.Combine(directory, hidden);
    }

    /// <summary>
    /// Give a finished capture its real name so a media server can see it.
    /// Returns the path the file now has, which is unchanged when the file is
    /// already visible or the rename fails.
    /// </summary>
    public async Task<string> RevealFinishedCaptureAsync(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return path ?? string.Empty;

        var directory = Path.GetDirectoryName(path);
        var filename = Path.GetFileName(path);
        if (!filename.StartsWith(InProgressPrefix, StringComparison.Ordinal))
            return path;

        var visible = filename.Substring(InProgressPrefix.Length);
        var target = string.IsNullOrEmpty(directory) ? visible : Path.Combine(directory, visible);

        // The name comes from event metadata alone, so a second capture of the
        // same event lands on the same name. Never write over a file the
        // library already tracks: a fallback rotation would otherwise destroy
        // the capture the user has.
        try
        {
            if (File.Exists(target) &&
                await _db.EventFiles.AnyAsync(f => f.FilePath == target && f.Exists))
            {
                var unique = BuildUnusedCapturePath(target);
                _logger.LogWarning("[DVR] {Target} is already in the library, so this capture is revealed as {Path} instead",
                    target, unique);
                target = unique;
            }
        }
        catch (Exception ex)
        {
            // The library lookup failing must not abort the finalize around
            // this call. It threw out of here before, which skipped marking
            // the recording complete and left a playable capture dot-hidden
            // from every media server. A numbered name is the safe answer
            // when the question could not be asked.
            _logger.LogWarning(ex, "[DVR] Could not check the library before revealing {Path}", target);
            if (File.Exists(target))
            {
                target = BuildUnusedCapturePath(target);
            }
        }

        try
        {
            if (File.Exists(path))
            {
                SelfMoveTracker.Register(path, target);
                File.Move(path, target, overwrite: true);
                _logger.LogDebug("[DVR] Capture finished, revealed as {Path}", target);
                return target;
            }
        }
        catch (Exception ex)
        {
            // A capture nobody can rename is still a usable recording, so keep
            // the hidden path rather than failing the whole recording.
            _logger.LogWarning(ex, "[DVR] Could not reveal finished capture {Path}", path);
            return path;
        }

        return path;
    }

    /// <summary>
    /// Find a capture name nothing holds yet, by numbering it.
    /// </summary>
    private static string BuildUnusedCapturePath(string target)
    {
        var directory = Path.GetDirectoryName(target) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(target);
        var extension = Path.GetExtension(target);

        for (var n = 2; n < 1000; n++)
        {
            var candidate = Path.Combine(directory, $"{stem} ({n}){extension}");
            if (!File.Exists(candidate))
                return candidate;
        }

        return Path.Combine(directory, $"{stem} ({Guid.NewGuid():N}){extension}");
    }

    /// <summary>
    /// Get media management settings (same as FileImportService)
    /// </summary>
    private async Task<MediaManagementSettings> GetMediaManagementSettingsAsync()
    {
        var settings = await _db.MediaManagementSettings.FirstOrDefaultAsync();

        if (settings == null)
        {
            // Create default settings with granular folder options
            settings = new MediaManagementSettings
            {
                RenameFiles = true,
                StandardFileFormat = "{Series} - {Season}{Episode}{Part} - {Event Title} - {Quality Full} - {Sportarr Id}",
                // Granular folder settings - default: league/season folders enabled, event folders disabled
                CreateLeagueFolders = true,
                CreateSeasonFolders = true,
                CreateEventFolders = false,
                LeagueFolderFormat = "{Series}",
                SeasonFolderFormat = "Season {Season}",
                EventFolderFormat = "{Event Title} ({Year}-{Month}-{Day}) E{Episode}",
                CopyFiles = false,
                MinimumFreeSpace = 100
                // Note: RemoveCompletedDownloads is now a per-client setting
            };
        }

        // Root folders live in the RootFolders table (loaded via RootFolderLoader).
        return settings;
    }

    // Linux allows quotes and backslashes in file names. ffmpeg gets the
    // output path inside its argument text, so strip them here too.
    private static readonly char[] RecordingInvalidFileChars = Path.GetInvalidFileNameChars()
        .Concat(new[] { '"', '\\' })
        .Distinct()
        .ToArray();

    internal static string SanitizeFileName(string name)
    {
        var invalid = RecordingInvalidFileChars;
        return string.Join("_", name.Split(invalid, StringSplitOptions.RemoveEmptyEntries)).Trim();
    }

    /// <summary>
    /// Map channel's detected quality to HDTV quality name for scoring
    /// Uses QualityScore, DetectedQuality, and channel name for best accuracy
    /// </summary>
    /// <summary>
    /// Accept only the three modes the library import understands. Anything
    /// else becomes null, which leaves the recording where it was written.
    /// </summary>
    private static string? NormalizeImportMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
            return null;

        return mode.Trim().ToLowerInvariant() switch
        {
            "move" => "move",
            "copy" => "copy",
            "hardlink" => "hardlink",
            _ => null,
        };
    }

    private static string MapChannelQualityToHdtvQuality(string? detectedQuality, int qualityScore, string? channelName = null)
    {
        // First try to map by quality score (most reliable if available)
        if (qualityScore >= 400)
            return "HDTV-2160p";  // 4K/UHD
        if (qualityScore >= 300)
            return "HDTV-1080p";  // FHD
        if (qualityScore >= 200)
            return "HDTV-720p";   // HD
        if (qualityScore >= 100)
            return "SDTV";        // SD

        // Try detected quality string
        if (!string.IsNullOrEmpty(detectedQuality))
        {
            var quality = detectedQuality.ToUpperInvariant();
            if (quality.Contains("4K") || quality.Contains("UHD") || quality.Contains("2160"))
                return "HDTV-2160p";
            if (quality.Contains("FHD") || quality.Contains("1080"))
                return "HDTV-1080p";
            if (quality.Contains("HD") || quality.Contains("720"))
                return "HDTV-720p";
            if (quality.Contains("SD") || quality.Contains("480") || quality.Contains("576"))
                return "SDTV";
        }

        // Fall back to channel name - many channels include quality in their name
        // e.g., "Sky Sports 4K", "ESPN HD", "BBC One FHD"
        if (!string.IsNullOrEmpty(channelName))
        {
            var name = channelName.ToUpperInvariant();
            // Check for 4K/UHD first (most specific)
            if (name.Contains("4K") || name.Contains("UHD") || name.Contains("2160"))
                return "HDTV-2160p";
            // Check for FHD (before HD to avoid false matches)
            if (name.Contains("FHD") || name.Contains("1080"))
                return "HDTV-1080p";
            // Check for HD/720p
            if (name.Contains(" HD") || name.Contains("-HD") || name.Contains("720"))
                return "HDTV-720p";
            // Check for SD
            if (name.Contains(" SD") || name.Contains("-SD") || name.Contains("480") || name.Contains("576"))
                return "SDTV";
        }

        // Default to 1080p if quality cannot be determined
        return "HDTV-1080p";
    }

    /// <summary>
    /// Check if FFmpeg is available
    /// </summary>
    public async Task<(bool Available, string? Version, string? Path)> CheckFFmpegAsync()
    {
        return await _ffmpegRecorder.CheckFFmpegAvailableAsync();
    }

    /// <summary>
    /// Apply DvrConflictPolicy when scheduling a new recording would
    /// otherwise push an IPTV source past MaxStreams or the global
    /// DvrMaxConcurrentRecordings cap during the requested window.
    ///
    /// Three policies:
    ///   - Refuse: throw InvalidOperationException with a clear
    ///     message; the API surfaces it as 409. Default and safest.
    ///   - Queue: silently allow the schedule; the recorder will
    ///     start it when a slot frees. Existing scheduler/watchdog
    ///     handle the late start.
    ///   - Preempt: cancel the lowest-priority overlapping
    ///     recording on the conflicting source to make room. Never
    ///     preempts a recording that has already started (Status =
    ///     Recording) - only Scheduled rows are eligible victims.
    /// </summary>
    private async Task EnforceConflictPolicyAsync(ScheduleDvrRecordingRequest request, IptvChannel channel, Event? evt)
    {
        var config = await _configService.GetConfigAsync();
        var policy = (config.DvrConflictPolicy ?? "Refuse").Trim();

        var windowStart = request.ScheduledStart.AddMinutes(-request.PrePadding);
        var windowEnd = request.ScheduledEnd.AddMinutes(request.PostPadding);

        // Manual schedules skip the event's own Scheduled rows, which they replace.
        var overlapping = await _db.DvrRecordings
            .Include(r => r.Channel).ThenInclude(c => c!.Source)
            .Include(r => r.Event).ThenInclude(e => e!.HomeTeam)
            .Include(r => r.Event).ThenInclude(e => e!.AwayTeam)
            .Include(r => r.Event).ThenInclude(e => e!.League)
            .Where(r => r.Status == DvrRecordingStatus.Scheduled || r.Status == DvrRecordingStatus.Recording)
            .Where(r => r.ScheduledStart.AddMinutes(-r.PrePadding) < windowEnd
                     && r.ScheduledEnd.AddMinutes(r.PostPadding) > windowStart)
            .ToListAsync();

        if (request.IsManual && request.EventId.HasValue)
        {
            overlapping = overlapping
                .Where(r => r.EventId != request.EventId || r.Status != DvrRecordingStatus.Scheduled)
                .ToList();
        }

        // Per-source MaxStreams check.
        var sameSourceCount = channel.SourceId == 0
            ? 0
            : overlapping.Count(r => r.Channel?.SourceId == channel.SourceId);
        var sourceCap = channel.Source?.MaxStreams ?? 0;
        var sourceConflict = sourceCap > 0 && sameSourceCount >= sourceCap;

        // Global concurrent-recording check.
        var globalCap = config.DvrMaxConcurrentRecordings;
        var globalConflict = globalCap > 0 && overlapping.Count >= globalCap;

        if (!sourceConflict && !globalConflict) return;

        var reason = sourceConflict
            ? $"IPTV source '{channel.Source?.Name ?? "(unknown)"}' is at its MaxStreams cap of {sourceCap} during this window"
            : $"Global DvrMaxConcurrentRecordings cap of {globalCap} would be exceeded during this window";

        if (string.Equals(policy, "Queue", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "[DVR] Conflict-policy=Queue: {Reason}. Recording will be queued and start late once a slot frees.",
                reason);
            return; // proceed with insert; scheduler picks it up when a slot opens.
        }

        if (string.Equals(policy, "Preempt", StringComparison.OrdinalIgnoreCase))
        {
            // Cancel the lowest-ranked Scheduled row so a higher-ranked
            // event keeps the slot. The insert saves the cancel, so a
            // refused booking cancels nothing.
            var requestPriority = EventPriority(evt);
            var victim = overlapping
                .Where(r => r.Status == DvrRecordingStatus.Scheduled)
                .Where(r => !request.EventId.HasValue || r.EventId != request.EventId.Value)
                .Where(r => sourceConflict ? r.Channel?.SourceId == channel.SourceId : true)
                .Where(r => EventPriority(r.Event) <= requestPriority)
                .OrderBy(r => EventPriority(r.Event))
                .ThenBy(r => r.Created)
                .FirstOrDefault();

            if (victim != null)
            {
                _logger.LogWarning(
                    "[DVR] Conflict-policy=Preempt: cancelling recording {VictimId} ('{Title}') to make room. {Reason}",
                    victim.Id, victim.Title, reason);
                victim.Status = DvrRecordingStatus.Cancelled;
                victim.ErrorMessage = (victim.ErrorMessage ?? "") +
                    $"Preempted by a higher-priority schedule at {DateTime.UtcNow:o}.";
                if (victim.Event != null)
                {
                    victim.Event.PreemptedSearchPending = true;
                }
                return;
            }
            // Nothing to preempt - fall through to refuse.
            _logger.LogWarning(
                "[DVR] Conflict-policy=Preempt: no eligible victim to cancel. {Reason}. Falling back to Refuse.",
                reason);

            // The automatic request lost to holders that all outrank it.
            // Flag the event so the schedulers skip it meanwhile and the
            // backlog pass searches it once it has aired. An event that
            // already holds a Scheduled or Recording row is not lost.
            if (request.IsAutomatic && evt != null &&
                !await _db.DvrRecordings.AnyAsync(r => r.EventId == evt.Id &&
                    (r.Status == DvrRecordingStatus.Scheduled || r.Status == DvrRecordingStatus.Recording)))
            {
                evt.PreemptedSearchPending = true;
                await _db.SaveChangesAsync();
                _logger.LogDebug(
                    "[DVR] Conflict-policy=Preempt: flagged event {EventId} for a backlog search after the refusal. {Reason}",
                    evt.Id, reason);
            }
        }

        // Default: Refuse.
        throw new InvalidOperationException(
            $"Cannot schedule recording: {reason}. " +
            $"Either cancel a conflicting recording, raise the cap, or change DvrConflictPolicy to Queue or Preempt.");
    }

    /// <summary>
    /// The event's recording priority rank (issue #504): the highest of
    /// its home team, away team and league ranks. A missing one counts
    /// as 0, so an event without ranks ties with every other event.
    /// </summary>
    internal static int EventPriority(Event? evt) =>
        evt is null ? 0 : Math.Max(
            evt.HomeTeam?.Priority ?? 0,
            Math.Max(evt.AwayTeam?.Priority ?? 0, evt.League?.Priority ?? 0));
}

public enum DvrEndChangeOutcome
{
    Changed,
    Invalid,
    NotFound,
    NotChangeable,
    CapReached,
}

/// <summary>
/// Result of an extend or finish call. ScheduledEnd is the end after the
/// call. FinishAt is when a finish takes effect. Minutes are whole minutes.
/// </summary>
public sealed record DvrEndChangeResult(
    DvrEndChangeOutcome Outcome,
    string? Error,
    DvrRecordingStatus? Status,
    DateTime? PreviousEnd,
    DateTime? ScheduledEnd,
    DateTime? FinishAt,
    int AppliedMinutes,
    int TotalExtensionMinutes,
    int ExtensionCapMinutes)
{
    public static DvrEndChangeResult Fail(DvrEndChangeOutcome outcome, string error,
        DateTime? scheduledEnd = null, int totalExtensionMinutes = 0, int extensionCapMinutes = 0) =>
        new(outcome, error, null, null, scheduledEnd, null, 0, totalExtensionMinutes, extensionCapMinutes);
}

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sportarr.Api.Data;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;

namespace Sportarr.Api.Services;

/// <summary>
/// Service for integrating DVR recordings with events.
/// Handles automatic recording scheduling, status tracking, and recording import.
/// </summary>
public class EventDvrService
{
    private readonly ILogger<EventDvrService> _logger;
    private readonly SportarrDbContext _db;
    private readonly DvrRecordingService _dvrService;
    private readonly IptvSourceService _iptvService;
    private readonly ChannelAutoMappingService _autoMappingService;
    private readonly FFmpegRecorderService _ffmpegService;
    private readonly ReleaseEvaluator _releaseEvaluator;
    private readonly EpgSchedulingService _epgSchedulingService;
    private readonly EventChannelResolverService _channelResolver;
    private readonly ConfigService _configService;
    private readonly LibraryImportService _libraryImport;

    private readonly MediaFileParser? _mediaParser;

    private readonly NotificationService? _notificationService;

    public EventDvrService(
        ILogger<EventDvrService> logger,
        SportarrDbContext db,
        DvrRecordingService dvrService,
        IptvSourceService iptvService,
        ChannelAutoMappingService autoMappingService,
        FFmpegRecorderService ffmpegService,
        ReleaseEvaluator releaseEvaluator,
        EpgSchedulingService epgSchedulingService,
        EventChannelResolverService channelResolver,
        ConfigService configService,
        LibraryImportService libraryImport,
        MediaFileParser? mediaParser = null,
        NotificationService? notificationService = null)
    {
        _mediaParser = mediaParser;
        _notificationService = notificationService;
        _logger = logger;
        _db = db;
        _dvrService = dvrService;
        _iptvService = iptvService;
        _autoMappingService = autoMappingService;
        _ffmpegService = ffmpegService;
        _releaseEvaluator = releaseEvaluator;
        _epgSchedulingService = epgSchedulingService;
        _channelResolver = channelResolver;
        _configService = configService;
        _libraryImport = libraryImport;
    }

    /// <summary>
    /// Schedule DVR recording for an event when it becomes monitored.
    /// Only schedules if:
    /// - Event has a league, and a channel mapped to that league or to one
    ///   of its teams
    /// - Event date is in the future, OR the event already aired and the
    ///   resolved channel keeps a catchup archive (catchup backfill)
    /// - No existing recording for this event
    /// Channels with an Xtream catchup archive get Method=Catchup
    /// (downloaded after airing by CatchupDownloadService); the rest
    /// keep the live recording path.
    /// <paramref name="isManual"/> marks the user's own schedule request:
    /// it is never refused by the league's acquisition windows. The
    /// schedulers leave it false, so their rows carry the automatic origin.
    /// </summary>
    public async Task<DvrRecording?> ScheduleRecordingForEventAsync(int eventId, bool isManual = false)
    {
        var evt = await _db.Events
            .Include(e => e.League)
            .FirstOrDefaultAsync(e => e.Id == eventId);

        if (evt == null)
        {
            _logger.LogWarning("[EventDVR] Event {EventId} not found", eventId);
            return null;
        }

        // Only schedule for monitored events
        if (!evt.Monitored)
        {
            _logger.LogDebug("[EventDVR] Event {EventId} is not monitored, skipping DVR scheduling", eventId);
            return null;
        }

        // Past events can't be recorded live, but they CAN still be
        // downloaded from a catchup archive if the resolved channel keeps
        // one (checked after channel resolution below). Remember the
        // distinction here instead of rejecting outright.
        //
        // An event counts as past only once its expected runtime has elapsed.
        // Measuring from the start time alone throws away an event that is
        // still on air: a game joined ten minutes after kickoff still has
        // most of its runtime left to record. The scheduler accepts a start
        // time in the past and begins on its next tick, so the remainder is
        // captured.
        var expectedEnd = evt.EventDate.AddHours(EpgSchedulingService.DefaultDurationHours);
        var isPastEvent = expectedEnd <= DateTime.UtcNow;

        // Check if event has a league
        if (evt.LeagueId == null)
        {
            _logger.LogDebug("[EventDVR] Event {EventId} has no league, skipping DVR scheduling", eventId);
            return null;
        }

        // Get the channels mapped to the event's teams, in rank order. The
        // home team comes first, because regional channels follow the
        // hosting market. The away team comes next.
        var teamChannels = await _iptvService.GetOrderedTeamChannelsForEventAsync(
            evt.HomeTeamId, evt.AwayTeamId);

        // Pull the full ranked candidate list from the event-channel
        // resolver. The rest of the merged order becomes FallbackChannelIds
        // on the recording, so the DVR service can rotate to them when a
        // recording fails partway through.
        var resolution = await _channelResolver.ResolveDetailedAsync(evt.Id);
        var candidates = resolution.Candidates;

        // A team can be mapped to a per-event slot channel. When the slot
        // names another match today, it must not record this event.
        teamChannels = teamChannels
            .Where(c => !resolution.ForeignEventChannelIds.Contains(c.Id))
            .ToList();

        IptvChannel? channel = null;
        if (teamChannels.Count > 0)
        {
            // A team channel wins unless the guide shows the game only on
            // another channel. A guide listing is evidence. A team mapping
            // is a standing preference that can be wrong for one game.
            var knownBad = await KnownBadChannelIdsAsync(candidates
                .Where(TeamChannelSelection.IsEvidence)
                .Select(c => c.ChannelId));
            var primaryId = TeamChannelSelection.PickPrimaryChannelId(teamChannels, candidates, knownBad);
            channel = teamChannels.FirstOrDefault(c => c.Id == primaryId)
                ?? await _db.IptvChannels
                    .Include(c => c.Source)
                    .FirstOrDefaultAsync(c => c.Id == primaryId);
            if (channel != null)
            {
                _logger.LogDebug("[EventDVR] Using channel '{Channel}' for event {EventId} from {Count} team channels",
                    channel.Name, eventId, teamChannels.Count);
            }
        }
        else if (candidates.Count > 0)
        {
            // Evidence comes first, as on the manual path. The first guide or
            // per-event match that is not known to be dead wins. Otherwise the
            // resolver's top candidate is used.
            var knownBad = await KnownBadChannelIdsAsync(candidates
                .Where(TeamChannelSelection.IsEvidence)
                .Select(c => c.ChannelId));
            var pickId = candidates
                .FirstOrDefault(c => TeamChannelSelection.IsEvidence(c) && !knownBad.Contains(c.ChannelId))?.ChannelId
                ?? candidates[0].ChannelId;
            channel = await _db.IptvChannels
                .Include(c => c.Source)
                .FirstOrDefaultAsync(c => c.Id == pickId);
        }

        // Team channels by rank come first, then the resolver candidates.
        var mergedOrder = TeamChannelSelection.MergeOrder(teamChannels, candidates);

        // Fall back to the legacy single-channel paths when the resolver
        // didn't return anything (e.g., league has no broadcast string,
        // no EPG match, no scored mappings) — these still produce a
        // recording, just without fallback candidates.
        // A league channel that is a slot named for another match today is
        // skipped here too.
        if (channel == null)
        {
            channel = await _autoMappingService.GetBestChannelForLeagueAsync(
                evt.LeagueId.Value, resolution.ForeignEventChannelIds);
        }
        if (channel == null)
        {
            channel = await _iptvService.GetPreferredChannelForLeagueAsync(
                evt.LeagueId.Value, resolution.ForeignEventChannelIds);
        }

        if (channel == null)
        {
            _logger.LogDebug("[EventDVR] No IPTV channel mapped to league {LeagueId} for event {EventId}",
                evt.LeagueId, eventId);
            return null;
        }

        // Log quality info for the selected channel
        _logger.LogDebug("[EventDVR] Selected channel '{Channel}' (Quality: {Quality}, Score: {Score}) for event {EventId}",
            channel.Name, channel.DetectedQuality ?? "Unknown", channel.QualityScore, eventId);

        // Check if recording already exists
        var existingRecording = await _db.DvrRecordings
            .FirstOrDefaultAsync(r => r.EventId == eventId &&
                                     r.Status != DvrRecordingStatus.Cancelled &&
                                     r.Status != DvrRecordingStatus.Failed);

        if (existingRecording != null)
        {
            _logger.LogDebug("[EventDVR] Recording already exists for event {EventId}: {RecordingId}",
                eventId, existingRecording.Id);
            return existingRecording;
        }

        // Catchup-first: when the resolved channel keeps a provider-side
        // archive (Xtream tv_archive), defer to a catchup download after
        // the event finishes instead of capturing live. No start/end
        // guessing, immune to app downtime during the broadcast, and
        // retryable while the archive retains the window. Channels
        // without an archive keep the live path - catchup augments the
        // recorder, it doesn't replace it. Method ported from timeshifter
        // by scottrobertson (github.com/scottrobertson/timeshifter).
        var config = await _configService.GetConfigAsync();
        var sourceType = channel.Source?.Type
            ?? await _db.IptvSources
                .Where(s => s.Id == channel.SourceId)
                .Select(s => s.Type)
                .FirstOrDefaultAsync();
        var useCatchup = config.DvrUseCatchupWhenAvailable
            && channel.HasArchive
            && sourceType == IptvSourceType.Xtream;

        // A past event can only be acquired from an archive. Without a
        // catchup-capable channel there is nothing to record from.
        if (isPastEvent && !useCatchup)
        {
            _logger.LogDebug(
                "[EventDVR] Event {EventId} already aired and channel '{Channel}' has no catchup archive, skipping",
                eventId, channel.Name);
            return null;
        }

        // Resolve padding from the league override + sport defaults
        // before falling back to a generic 5/30. NFL games run long
        // and need ~30min post-roll; soccer matches usually need
        // ~15. The League can override the sport default.
        var league = evt.League;
        var pad = Sportarr.Api.Helpers.DvrPaddingDefaults.Resolve(
            league?.Sport,
            league?.DvrPrePadMinutes,
            league?.DvrPostRollMinutes,
            fallbackPre: 5,
            fallbackPost: 30);
        var prePadding = pad.PrePadMinutes;
        var postPadding = pad.PostRollMinutes;
        var timeOptimization = await _epgSchedulingService.GetOptimizedRecordingTimesAsync(
            evt, channel, prePadding, postPadding);

        if (timeOptimization.TimeMismatchDetected)
        {
            _logger.LogWarning("[EventDVR] EPG time mismatch for event {EventId}: {Title} - " +
                "Sports API: {ApiTime}, EPG differs by {Diff:+0;-0} minutes. Using optimized times.",
                eventId, evt.Title, evt.EventDate.ToString("HH:mm"), timeOptimization.TimeMismatchMinutes);
        }

        var failedWindows = await FailedLiveWindowsAsync(eventId);

        // Schedule the recording with EPG-optimized times
        try
        {
            // A failed row holds a window the user edited or extended. The
            // guide and the default duration do not know about it.
            var window = WidenToFailedWindows(
                timeOptimization.OptimizedStartTime.AddMinutes(prePadding), // Remove double padding
                timeOptimization.OptimizedEndTime.AddMinutes(-postPadding), // Remove double padding
                prePadding, postPadding, failedWindows);
            var recording = await _dvrService.ScheduleRecordingAsync(new ScheduleDvrRecordingRequest
            {
                EventId = eventId,
                ChannelId = channel.Id,
                ScheduledStart = window.Start,
                ScheduledEnd = window.End,
                PrePadding = window.Pre,
                PostPadding = window.Post,
                Method = useCatchup ? DvrRecordingMethod.Catchup : DvrRecordingMethod.Live,
                IsAutomatic = !isManual
            });

            // An automatic request outside the league's acquisition
            // windows created no row. The refusal is logged at Debug by
            // the DVR service; nothing else about this event is scheduled.
            if (recording == null)
                return null;

            // Redundant recording: when configured, also record the event
            // from the next-best DISTINCT channels, preferring a different
            // source than the primary, so one provider dropping mid-event
            // can't lose the whole recording. The copies get no fallback
            // rotation of their own (the primary owns rotation).
            var redundantChannelIds = new List<int>();
            var dvrConfig = await _configService.GetConfigAsync();
            var simultaneous = Math.Clamp(dvrConfig.DvrSimultaneousChannels, 1, 5);
            if (simultaneous > 1 && !useCatchup && recording != null)
            {
                var usedChannelIds = new HashSet<int> { channel.Id };
                var usedSourceIds = new HashSet<int> { channel.SourceId };
                var extraCandidateIds = mergedOrder
                    .Where(id => id != channel.Id)
                    .ToList();
                // A copy from a channel that a health check found dead
                // records nothing and holds a stream slot, so skip it.
                var extraChannels = await _db.IptvChannels
                    .Include(c => c.Source)
                    .Where(c => extraCandidateIds.Contains(c.Id) && c.IsEnabled
                        && c.Status != IptvChannelStatus.Offline && c.Status != IptvChannelStatus.Error)
                    .ToListAsync();
                // Different-source channels first (cross-provider redundancy
                // is the point), merged order within each group.
                var ordered = extraChannels
                    .OrderBy(c => usedSourceIds.Contains(c.SourceId) ? 1 : 0)
                    .ThenBy(c => extraCandidateIds.IndexOf(c.Id))
                    .ToList();

                foreach (var extra in ordered)
                {
                    if (redundantChannelIds.Count >= simultaneous - 1) break;
                    if (!usedChannelIds.Add(extra.Id)) continue;
                    try
                    {
                        var extraTimes = await _epgSchedulingService.GetOptimizedRecordingTimesAsync(
                            evt, extra, prePadding, postPadding);
                        var extraWindow = WidenToFailedWindows(
                            extraTimes.OptimizedStartTime.AddMinutes(prePadding),
                            extraTimes.OptimizedEndTime.AddMinutes(-postPadding),
                            prePadding, postPadding, failedWindows);
                        var extraRecording = await _dvrService.ScheduleRecordingAsync(new ScheduleDvrRecordingRequest
                        {
                            EventId = eventId,
                            ChannelId = extra.Id,
                            ScheduledStart = extraWindow.Start,
                            ScheduledEnd = extraWindow.End,
                            PrePadding = extraWindow.Pre,
                            PostPadding = extraWindow.Post,
                            Method = DvrRecordingMethod.Live,
                            IsAutomatic = !isManual
                        });
                        if (extraRecording != null)
                        {
                            redundantChannelIds.Add(extra.Id);
                            usedSourceIds.Add(extra.SourceId);
                            _logger.LogInformation(
                                "[EventDVR] Scheduled redundant recording for event {EventId} on channel '{Channel}' (source: {Source})",
                                eventId, extra.Name, extra.Source?.Name ?? extra.SourceId.ToString());
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "[EventDVR] Failed to schedule redundant recording on channel {ChannelId} for event {EventId}",
                            extra.Id, eventId);
                    }
                }
            }

            // Persist fallback channel list so the DVR service can
            // auto-rotate to backups on failure. Drop the primary out
            // of the list (it's already ChannelId), drop any channel a
            // redundant copy is already recording from (a failed primary
            // must not rotate onto a channel that's mid-recording the
            // same event), and keep the rest in merged order.
            var fallbackIds = TeamChannelSelection.BuildFallbackIds(mergedOrder, channel.Id, redundantChannelIds);
            if (recording != null && fallbackIds.Count > 0)
            {
                recording.FallbackChannelIds = JsonSerializer.Serialize(fallbackIds);
                await _db.SaveChangesAsync();
            }

            var durationInfo = timeOptimization.UsedEpgData
                ? $"{timeOptimization.DurationMinutes}min from EPG"
                : $"{timeOptimization.DurationMinutes}min (default)";

            _logger.LogInformation("[EventDVR] Scheduled {Method} recording for event {EventId}: {Title} on channel {Channel} ({Quality}) - {Duration} (fallbacks: {Fallbacks})",
                useCatchup ? "catchup" : "live DVR", eventId, evt.Title, channel.Name, channel.DetectedQuality ?? "HD", durationInfo, fallbackIds.Count);

            return recording;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[EventDVR] Failed to schedule recording for event {EventId}", eventId);
            return null;
        }
    }

    private async Task<List<(DateTime Start, DateTime End, int Pre, int Post)>> FailedLiveWindowsAsync(int eventId)
    {
        var rows = await _db.DvrRecordings
            .AsNoTracking()
            .Where(r => r.EventId == eventId
                && r.Status == DvrRecordingStatus.Failed
                && r.Method == DvrRecordingMethod.Live)
            .Select(r => new { r.ScheduledStart, r.ScheduledEnd, r.PrePadding, r.PostPadding })
            .ToListAsync();
        return rows.Select(r => (r.ScheduledStart, r.ScheduledEnd, r.PrePadding, r.PostPadding)).ToList();
    }

    /// <summary>
    /// Widens a computed recording window over the failed windows of the
    /// same event. A failed row holds a window the user edited or extended;
    /// the guide and the default duration do not know about it. Only rows
    /// that overlap the computed window count, judged against the computed
    /// window and not the widened one. The result never narrows.
    /// </summary>
    internal static (DateTime Start, DateTime End, int Pre, int Post) WidenToFailedWindows(
        DateTime start,
        DateTime end,
        int prePadding,
        int postPadding,
        IEnumerable<(DateTime Start, DateTime End, int Pre, int Post)> failed)
    {
        var widenedStart = start;
        var widenedEnd = end;
        var widenedPre = prePadding;
        var widenedPost = postPadding;
        foreach (var f in failed)
        {
            if (f.Start < end && f.End > start)
            {
                if (f.Start < widenedStart) widenedStart = f.Start;
                if (f.End > widenedEnd) widenedEnd = f.End;
                if (f.Pre > widenedPre) widenedPre = f.Pre;
                if (f.Post > widenedPost) widenedPost = f.Post;
            }
        }
        return (widenedStart, widenedEnd, widenedPre, widenedPost);
    }

    private async Task<HashSet<int>> KnownBadChannelIdsAsync(IEnumerable<int> channelIds)
    {
        var ids = channelIds.ToList();
        if (ids.Count == 0)
        {
            return new HashSet<int>();
        }
        var bad = await _db.IptvChannels
            .Where(c => ids.Contains(c.Id)
                && (c.Status == IptvChannelStatus.Offline || c.Status == IptvChannelStatus.Error))
            .Select(c => c.Id)
            .ToListAsync();
        return bad.ToHashSet();
    }

    /// <summary>
    /// Cancel DVR recording for an event when it becomes unmonitored.
    /// </summary>
    public async Task CancelRecordingsForEventAsync(int eventId)
    {
        var recordings = await _db.DvrRecordings
            .Where(r => r.EventId == eventId && r.Status == DvrRecordingStatus.Scheduled)
            .ToListAsync();

        foreach (var recording in recordings)
        {
            await _dvrService.CancelRecordingAsync(recording.Id);
            _logger.LogInformation("[EventDVR] Cancelled DVR recording {RecordingId} for event {EventId}",
                recording.Id, eventId);
        }
    }

    /// <summary>
    /// Handle event monitoring change - schedule or cancel recordings accordingly.
    /// </summary>
    public async Task HandleEventMonitoringChangeAsync(int eventId, bool monitored)
    {
        if (monitored)
        {
            await ScheduleRecordingForEventAsync(eventId);
        }
        else
        {
            await CancelRecordingsForEventAsync(eventId);
        }
    }

    private EventChannelPicker? _statusPicker;

    /// <summary>
    /// Get DVR status for an event.
    /// </summary>
    public async Task<EventDvrStatus?> GetEventDvrStatusAsync(int eventId)
    {
        var evt = await _db.Events
            .Include(e => e.League)
            .FirstOrDefaultAsync(e => e.Id == eventId);

        if (evt == null)
            return null;

        // Get all recordings for this event
        var recordings = await _db.DvrRecordings
            .Include(r => r.Channel)
            .Where(r => r.EventId == eventId)
            .OrderByDescending(r => r.Created)
            .ToListAsync();

        // Check if league has a mapped channel
        bool hasChannelMapping = false;
        string? mappedChannelName = null;

        if (evt.LeagueId.HasValue)
        {
            // The picker is kept for the scope, so a status for many events
            // parses the channel names once.
            _statusPicker ??= new EventChannelPicker(
                _db, _iptvService, _channelResolver, (await _configService.GetConfigAsync()).TimeZone);
            var channel = await _statusPicker.PickAsync(evt);
            hasChannelMapping = channel != null;
            mappedChannelName = channel?.Name;
        }

        return new EventDvrStatus
        {
            EventId = eventId,
            HasChannelMapping = hasChannelMapping,
            MappedChannelName = mappedChannelName,
            CanScheduleRecording = evt.Monitored && evt.EventDate > DateTime.UtcNow && hasChannelMapping,
            Recordings = recordings.Select(r => new EventDvrRecordingInfo
            {
                Id = r.Id,
                Status = r.Status,
                ChannelName = r.Channel?.Name ?? "Unknown",
                ScheduledStart = r.ScheduledStart,
                ScheduledEnd = r.ScheduledEnd,
                ActualStart = r.ActualStart,
                ActualEnd = r.ActualEnd,
                OutputPath = r.OutputPath,
                FileSize = r.FileSize,
                ErrorMessage = r.ErrorMessage
            }).ToList()
        };
    }

    /// <summary>
    /// Get DVR status for multiple events.
    /// </summary>
    public async Task<Dictionary<int, EventDvrStatus>> GetEventDvrStatusesAsync(IEnumerable<int> eventIds)
    {
        var statuses = new Dictionary<int, EventDvrStatus>();

        foreach (var eventId in eventIds)
        {
            var status = await GetEventDvrStatusAsync(eventId);
            if (status != null)
            {
                statuses[eventId] = status;
            }
        }

        return statuses;
    }

    /// <summary>
    /// Schedule recordings for all monitored upcoming events that don't have recordings.
    /// </summary>
    public async Task<int> ScheduleRecordingsForUpcomingEventsAsync()
    {
        var upcomingEvents = await _db.Events
            .Include(e => e.League)
            .Where(e => e.Monitored)
            .Where(e => e.EventDate > DateTime.UtcNow)
            .Where(e => e.LeagueId != null)
            .ToListAsync();

        int scheduledCount = 0;

        foreach (var evt in upcomingEvents)
        {
            var recording = await ScheduleRecordingForEventAsync(evt.Id);
            if (recording != null)
            {
                scheduledCount++;
            }
        }

        if (scheduledCount > 0)
        {
            _logger.LogInformation("[EventDVR] Scheduled {Count} DVR recordings for upcoming events", scheduledCount);
        }

        return scheduledCount;
    }

    /// <summary>
    /// Import a completed DVR recording as an event file.
    /// </summary>
    public async Task<bool> ImportCompletedRecordingAsync(int recordingId, bool bulkSweep = false) =>
        await ImportCompletedRecordingWithOutcomeAsync(recordingId, bulkSweep) == RecordingImportOutcome.Imported;

    /// <summary>
    /// Import a completed DVR recording and say why it did not import when
    /// another caller works on it now.
    /// </summary>
    public async Task<RecordingImportOutcome> ImportCompletedRecordingWithOutcomeAsync(int recordingId,
        bool bulkSweep = false)
    {
        // Another sweep or the retention prune can work on this recording now.
        // The claim keeps them apart for the whole import, also while the
        // KeepBetter import runs without the gate.
        using var claim = DvrIndexerChoice.TryClaimRecording(recordingId);
        if (claim == null)
        {
            _logger.LogDebug("[EventDVR] Recording {RecordingId} is in use. The next sweep tries again", recordingId);
            return RecordingImportOutcome.InUse;
        }
        return await ImportClaimedRecordingAsync(recordingId);
    }

    /// <summary>
    /// The import itself. The caller holds the recording claim. Returns what
    /// became of the recording; only a longer piece of the same window
    /// counts as <see cref="RecordingImportOutcome.Superseded"/>.
    /// </summary>
    private async Task<RecordingImportOutcome> ImportClaimedRecordingAsync(int recordingId)
    {
        var recording = await _db.DvrRecordings
            .Include(r => r.Event)
            .ThenInclude(e => e!.League)
            .Include(r => r.Channel)
            .FirstOrDefaultAsync(r => r.Id == recordingId);

        if (recording == null)
        {
            _logger.LogWarning("[EventDVR] Recording {RecordingId} not found for import", recordingId);
            return RecordingImportOutcome.NotImported;
        }

        if (recording.Status != DvrRecordingStatus.Completed)
        {
            _logger.LogWarning("[EventDVR] Recording {RecordingId} is not completed (status: {Status})",
                recordingId, recording.Status);
            return RecordingImportOutcome.NotImported;
        }

        if (recording.Event == null)
        {
            _logger.LogDebug("[EventDVR] Recording {RecordingId} has no associated event, skipping import",
                recordingId);
            return RecordingImportOutcome.NotImported;
        }

        if (string.IsNullOrEmpty(recording.OutputPath) || !File.Exists(recording.OutputPath))
        {
            _logger.LogWarning("[EventDVR] Recording {RecordingId} output file not found: {Path}",
                recordingId, recording.OutputPath);
            recording.Status = DvrRecordingStatus.Failed;
            recording.ErrorMessage = "Output file not found";
            await _db.SaveChangesAsync();
            return RecordingImportOutcome.NotImported;
        }

        var pathOwner = await _db.EventFiles
            .FirstOrDefaultAsync(file => file.FilePath == recording.OutputPath);
        if (pathOwner != null)
        {
            if (pathOwner.EventId != recording.EventId || pathOwner.PartName != recording.PartName)
            {
                _logger.LogWarning("[EventDVR] Recording {RecordingId} output is linked to a different event part", recordingId);
                return RecordingImportOutcome.NotImported;
            }

            pathOwner.Source = "IPTV";
            pathOwner.IsIptvRecording = true;
            pathOwner.MarkPresent();
            pathOwner.LastVerified = DateTime.UtcNow;
            pathOwner.Size = new FileInfo(recording.OutputPath).Length;
            var configForLinkedFile = await _configService.GetConfigAsync();
            var linkedParts = await _db.EventFiles
                .Where(file => file.EventId == recording.EventId && file.Exists && !file.IsParked)
                .Select(file => file.PartNumber)
                .ToListAsync();
            linkedParts.Add(pathOwner.PartNumber);
            recording.Event.HasFile = EventPartDetector.AreAllMonitoredPartsPresent(
                recording.Event.Sport, recording.Event.Title, recording.Event.League?.Name,
                recording.Event.MonitoredParts, recording.Event.League?.MonitoredParts,
                linkedParts, configForLinkedFile.EnableMultiPartEpisodes);
            if (recording.Event.FilePath == null || recording.Event.FilePath == pathOwner.FilePath)
            {
                recording.Event.FilePath = pathOwner.FilePath;
                recording.Event.FileSize = pathOwner.Size;
                recording.Event.Quality = pathOwner.Quality;
            }
            recording.Status = DvrRecordingStatus.Imported;
            recording.ImportedAt = DateTime.UtcNow;
            recording.ErrorMessage = null;
            recording.LastUpdated = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            return RecordingImportOutcome.Imported;
        }

        var pendingDownloadId = $"dvr-{recording.Id}";
        // A settled choice must not hold the import: only an open choice or
        // a running import still owns the recording. A resolved row stays.
        if (await _db.PendingImports.AnyAsync(pending => pending.DownloadId == pendingDownloadId &&
                (pending.Status == PendingImportStatus.Pending || pending.Status == PendingImportStatus.Importing)))
        {
            return RecordingImportOutcome.NotImported;
        }

        var promotion = await PromoteLongerPieceAsync(recording);
        if (promotion == Promotion.Parked)
            return RecordingImportOutcome.Superseded;
        if (promotion != Promotion.None)
            return RecordingImportOutcome.NotImported;

        var heldFiles = await _db.EventFiles
            .Where(file => file.EventId == recording.EventId)
            .ToListAsync();
        var refreshed = false;
        foreach (var file in heldFiles)
        {
            if (!SourcePrecedence.RecordingConflictsWithIndexerFile([file], recording.PartName,
                    includeMissing: true))
                continue;
            var existsOnDisk = File.Exists(file.FilePath);
            if (file.Exists == existsOnDisk)
                continue;
            if (existsOnDisk)
                file.MarkPresent();
            else
                file.MarkMissing();
            file.LastVerified = DateTime.UtcNow;
            refreshed = true;
        }
        if (refreshed)
            await _db.SaveChangesAsync();
        var indexerFiles = heldFiles.Where(file =>
            SourcePrecedence.RecordingConflictsWithIndexerFile([file], recording.PartName,
                includeMissing: true)).ToList();
        var preferredFiles = indexerFiles.Any(file => file.Exists)
            ? indexerFiles.Where(file => file.Exists)
            : indexerFiles;
        EventFile? indexerFile = null;
        foreach (var file in preferredFiles)
        {
            var grabbedAt = await _db.GrabHistory.AsNoTracking()
                .Where(grab => grab.EventId == recording.EventId &&
                    grab.DestinationPath == file.FilePath && grab.WasImported)
                .OrderByDescending(grab => grab.GrabbedAt)
                .Select(grab => (DateTime?)grab.GrabbedAt)
                .FirstOrDefaultAsync();
            if ((grabbedAt ?? file.Added) <= (recording.ActualEnd ?? recording.ScheduledEnd))
            {
                indexerFile = file;
                break;
            }
        }
        var laterIndexerFile = indexerFiles.Count > 0;
        if (indexerFile == null && !laterIndexerFile && string.IsNullOrWhiteSpace(recording.ImportMode) &&
            heldFiles.Any(file => string.Equals(SourcePrecedence.NormalizePart(file.PartName),
                SourcePrecedence.NormalizePart(recording.PartName), StringComparison.OrdinalIgnoreCase)))
        {
            _logger.LogInformation("[EventDVR] Event {EventId} still tracks another file for part {Part}; recording {RecordingId} remains completed",
                recording.EventId, recording.PartName ?? "Main", recordingId);
            return RecordingImportOutcome.NotImported;
        }

        // Probe the file to detect quality
        await ProbeAndUpdateRecordingQualityAsync(recording);

        var config = await _configService.GetConfigAsync();
        if (indexerFile != null)
        {
            // An overlapping import can decide this recording first. The gate
            // and the checks below make sure only one decision is made.
            await DvrIndexerChoice.EnterGateAsync();
            try
            {
                if (!await RecordingStillUndecidedAsync(recording.Id, pendingDownloadId))
                    return RecordingImportOutcome.NotImported;

                // Without the downloaded file on disk the recording is the only
                // copy, so only the user decides.
                var downloadedOnDisk = await DvrIndexerChoice.DownloadedFileOnDiskAsync(_db, recording.EventId,
                    recording.PartName);
                if (downloadedOnDisk && SourcePrecedence.Compare(config, incomingIsIptvRecording: true,
                        existingIsIptvRecording: false) == SourcePrecedence.Verdict.ExistingWins)
                {
                    recording.Status = DvrRecordingStatus.Ignored;
                    recording.ErrorMessage = SourcePrecedence.IptvRecordingRejection;
                    recording.LastUpdated = DateTime.UtcNow;
                    await _db.SaveChangesAsync();
                    _logger.LogInformation("[EventDVR] Recording {RecordingId} is ignored because a downloaded file holds its part and source precedence is on", recordingId);
                    return RecordingImportOutcome.NotImported;
                }
                if (!downloadedOnDisk || !DvrIndexerChoice.KeepsBetterFile(config))
                {
                    await AddRecordingChoiceAsync(recording, indexerFile, pendingDownloadId);
                    return RecordingImportOutcome.NotImported;
                }
                // The import can take long, so it runs without the gate.
                // The recording claim stays in place.
            }
            finally
            {
                DvrIndexerChoice.Gate.Release();
            }

            // No file to compare, or an import error, opens the choice.
            // Only a real rejection settles the recording.
            var kept = await ImportRecordingIntoLibraryAsync(recording,
                string.IsNullOrWhiteSpace(recording.ImportMode) ? "move" : null,
                settleRejection: true, rejectEqual: true, requireOccupant: true);
            if (kept != null)
                return kept.Value ? RecordingImportOutcome.Imported : RecordingImportOutcome.NotImported;

            await DvrIndexerChoice.EnterGateAsync();
            try
            {
                if (await RecordingStillUndecidedAsync(recording.Id, pendingDownloadId))
                    await AddRecordingChoiceAsync(recording, indexerFile, pendingDownloadId);
            }
            finally
            {
                DvrIndexerChoice.Gate.Release();
            }
            return RecordingImportOutcome.NotImported;
        }

        // A recording with an import mode goes through the library import, so
        // it lands in the event's folder under the normal naming rules. Without
        // one it stays where the recorder wrote it and only the path is
        // registered, which is what every recording did before the mode
        // existed.
        var usableIndexerFile = indexerFiles.Any(file => file.Exists);
        if (!string.IsNullOrWhiteSpace(recording.ImportMode))
        {
            // A rejection against a downloaded file on disk is final. Without
            // this the next sweep tries the same import again.
            return await ImportRecordingIntoLibraryAsync(recording, settleRejection: usableIndexerFile,
                rejectEqual: laterIndexerFile) == true
                ? RecordingImportOutcome.Imported
                : RecordingImportOutcome.NotImported;
        }

        if (laterIndexerFile)
        {
            if (usableIndexerFile && SourcePrecedence.Compare(config, incomingIsIptvRecording: true,
                    existingIsIptvRecording: false) == SourcePrecedence.Verdict.ExistingWins)
            {
                recording.Status = DvrRecordingStatus.Ignored;
                recording.ErrorMessage = SourcePrecedence.IptvRecordingRejection;
                recording.LastUpdated = DateTime.UtcNow;
                await _db.SaveChangesAsync();
                return RecordingImportOutcome.NotImported;
            }
            return await ImportRecordingIntoLibraryAsync(recording, "move", settleRejection: usableIndexerFile,
                rejectEqual: true) == true
                ? RecordingImportOutcome.Imported
                : RecordingImportOutcome.NotImported;
        }

        if (recording.Method == DvrRecordingMethod.Catchup)
        {
            await _dvrService.RenameCompletedOutputAsync(recording);
        }

        // Get quality score based on event's quality profile
        var qualityScore = recording.QualityScore ?? 50;
        var customFormatScore = recording.CustomFormatScore ?? 0;

        // Create event file record
        var eventFile = new EventFile
        {
            EventId = recording.EventId!.Value,
            FilePath = recording.OutputPath,
            Size = recording.FileSize ?? 0,
            Quality = recording.Quality ?? "DVR",
            QualityScore = qualityScore,
            CustomFormatScore = customFormatScore,
            Source = "IPTV",
            IsIptvRecording = true,
            Codec = recording.VideoCodec,
            AudioCodec = MediaInfoNames.AudioCodec(recording.AudioCodec),
            PartName = recording.PartName,
            PartNumber = EventPartDetector.ResolvePartNumber(
                recording.PartName, recording.Event.Sport, recording.Event.Title,
                recording.Event.League?.Name),
            Added = DateTime.UtcNow,
            LastVerified = DateTime.UtcNow,
            Exists = true,
            OriginalTitle = $"DVR Recording - {recording.Channel?.Name ?? "Unknown"}"
        };
        // Record the audio tracks of the file, as the other imports do. The
        // recorder's own audio codec is the fallback.
        if (_mediaParser != null && !string.IsNullOrEmpty(recording.OutputPath))
        {
            var parsedMedia = await _mediaParser.ParseWithInspectionAsync(
                Path.GetFileName(recording.OutputPath), recording.OutputPath);
            EventFileMediaInfo.Set(eventFile, parsedMedia);
            eventFile.AudioCodec ??= MediaInfoNames.AudioCodec(recording.AudioCodec);
        }

        _db.EventFiles.Add(eventFile);

        // Update event status
        var presentParts = await _db.EventFiles
            .Where(file => file.EventId == recording.EventId && file.Exists && !file.IsParked)
            .Select(file => file.PartNumber)
            .ToListAsync();
        presentParts.Add(eventFile.PartNumber);
        recording.Event.HasFile = EventPartDetector.AreAllMonitoredPartsPresent(
            recording.Event.Sport, recording.Event.Title, recording.Event.League?.Name,
            recording.Event.MonitoredParts, recording.Event.League?.MonitoredParts,
            presentParts, config.EnableMultiPartEpisodes);
        recording.Event.FilePath = recording.OutputPath;
        recording.Event.FileSize = recording.FileSize;
        recording.Event.Quality = recording.Quality ?? "DVR";
        recording.Event.LastUpdate = DateTime.UtcNow;

        // Update recording status to imported. A successful import proves
        // the file is usable, so drop any stale watchdog/exit error text -
        // leaving it on an Imported card reads as a failure that never
        // happened (the log keeps the full history).
        recording.Status = DvrRecordingStatus.Imported;
        recording.ErrorMessage = null;
        recording.LastUpdated = DateTime.UtcNow;
        recording.ImportedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();

        _logger.LogInformation("[EventDVR] Imported DVR recording {RecordingId} as file for event {EventId}: {Title} ({Quality}, Score: {Score})",
            recordingId, recording.EventId, recording.Event.Title, recording.Quality, qualityScore);

        // The library import sends the OnDownload notification, and the media
        // servers refresh behind it. A recording without an import mode never
        // reaches that import, so send the same notification here.
        if (_notificationService != null)
        {
            try
            {
                await _notificationService.SendNotificationAsync(
                    NotificationTrigger.OnDownload,
                    $"Imported: {recording.Event.Title}",
                    $"File: {Path.GetFileName(recording.OutputPath)}\nQuality: {recording.Quality ?? "DVR"}",
                    new NotificationEventData
                    {
                        EventId = recording.EventId,
                        EventExternalId = recording.Event.ExternalId,
                        EventTitle = recording.Event.Title,
                        League = recording.Event.League?.Name,
                        Sport = recording.Event.Sport,
                        File = new NotificationFileData
                        {
                            Path = recording.OutputPath!,
                            Quality = recording.Quality ?? "DVR",
                            Size = recording.FileSize
                        }
                    },
                    recording.Event.League?.Tags);
            }
            catch (Exception ex)
            {
                // A notification failure must not fail the import.
                _logger.LogWarning(ex, "[EventDVR] Failed to send notification for imported recording {RecordingId}: {Error}",
                    recordingId, ex.Message);
            }
        }

        return RecordingImportOutcome.Imported;
    }

    // Two copies of one run finish seconds apart. Only a rotation split,
    // where one piece ran much longer than the other, justifies a swap.
    private const int PromotionMarginSeconds = 5 * 60;

    /// <summary>
    /// What the longer-piece check did with the recording it ran on.
    /// </summary>
    private enum Promotion
    {
        /// <summary>No longer piece of the window; the recording imports as it is.</summary>
        None,
        /// <summary>A longer piece owns the window now; the recording stays Completed.</summary>
        Held,
        /// <summary>A longer piece was imported instead and the recording parked.</summary>
        Parked,
    }

    // A rotation can leave a short tail Completed while a longer capture of
    // the same window waits Failed. Import the longer piece, park the tail.
    private async Task<Promotion> PromoteLongerPieceAsync(DvrRecording recording)
    {
        var siblings = await _db.DvrRecordings
            .Where(r => r.EventId == recording.EventId && r.Id != recording.Id)
            .Where(r => r.Status == DvrRecordingStatus.Recording
                || r.Status == DvrRecordingStatus.Failed
                || (r.Status == DvrRecordingStatus.Completed && r.ImportedAt == null)
                || r.Status == DvrRecordingStatus.Imported)
            .Where(r => r.OutputPath != null && r.ActualStart != null)
            .ToListAsync();

        var part = SourcePrecedence.NormalizePart(recording.PartName);
        var windowStart = recording.ScheduledStart.AddMinutes(-recording.PrePadding);
        var windowEnd = recording.ScheduledEnd.AddMinutes(recording.PostPadding);

        DvrRecording? longer = null;
        var longerSeconds = 0;
        DvrRecording? stillRecording = null;
        foreach (var sibling in siblings)
        {
            if (!string.Equals(SourcePrecedence.NormalizePart(sibling.PartName), part,
                    StringComparison.OrdinalIgnoreCase))
                continue;
            // The span decides, not the start alone: a manual start can begin
            // a row before its padded window, and the capture still covers it.
            var siblingWindowEnd = sibling.ScheduledEnd.AddMinutes(sibling.PostPadding);
            var spanEnd = sibling.ActualEnd ?? siblingWindowEnd;
            if (sibling.ActualStart!.Value > windowEnd || spanEnd < windowStart)
                continue;
            if (sibling.Status == DvrRecordingStatus.Recording)
            {
                stillRecording = sibling;
                continue;
            }
            if (!File.Exists(sibling.OutputPath))
                continue;
            var seconds = DvrRecordingService.CapturedSeconds(sibling);
            if (seconds == null)
                continue;
            if (longer == null || seconds.Value > longerSeconds)
            {
                longer = sibling;
                longerSeconds = seconds.Value;
            }
        }

        // A capture of this window is still running. A piece imported now
        // would hold the event file and trap that capture: its own import
        // would meet this file and stay completed. Wait for the run to end.
        if (stillRecording != null)
        {
            _logger.LogInformation("[EventDVR] Recording {RecordingId} waits while recording {RunningId} still records the same window",
                recording.Id, stillRecording.Id);
            return Promotion.Held;
        }

        var captured = DvrRecordingService.CapturedSeconds(recording) ?? 0;
        // Only a real margin swaps the pieces. The margin also blocks a tie
        // from promoting in a circle, because the promoted piece runs this
        // same check on import.
        if (longer == null || longerSeconds - captured < PromotionMarginSeconds)
            return Promotion.None;

        // An already-Imported longer piece holds the event file: its import
        // was deferred by a choice the user has since settled. The check runs
        // before the choice wait below, because a resolved choice row stays.
        if (longer.Status == DvrRecordingStatus.Imported)
        {
            _logger.LogInformation("[EventDVR] Recording {RecordingId} ({Short}) is superseded by recording {LongerId} ({Long}), which already holds the event file",
                recording.Id, FormatCaptured(captured), longer.Id, FormatCaptured(longerSeconds));
            await ParkSupersededTailAsync(recording, longer, longerSeconds, captured);
            return Promotion.Parked;
        }

        if (await _db.PendingImports.AnyAsync(p => p.DownloadId == $"dvr-{longer.Id}" &&
                p.Status == PendingImportStatus.Pending))
        {
            _logger.LogInformation("[EventDVR] Recording {RecordingId} waits while recording {LongerId} covers more of the window and awaits a manual choice",
                recording.Id, longer.Id);
            return Promotion.Held;
        }

        _logger.LogInformation("[EventDVR] Recording {RecordingId} ({Short}) covers less of the window than recording {LongerId} ({Long}); promoting the longer capture",
            recording.Id, FormatCaptured(captured), longer.Id, FormatCaptured(longerSeconds));
        await _dvrService.PromoteCaptureAsync(longer);
        var outcome = await ImportCompletedRecordingWithOutcomeAsync(longer.Id);
        if (outcome != RecordingImportOutcome.Imported)
            return Promotion.Held;

        await ParkSupersededTailAsync(recording, longer, longerSeconds, captured);
        return Promotion.Parked;
    }

    private async Task ParkSupersededTailAsync(DvrRecording recording, DvrRecording longer, int longerSeconds, int captured)
    {
        recording.Status = DvrRecordingStatus.Ignored;
        recording.ErrorMessage = $"Recording {longer.Id} ({FormatCaptured(longerSeconds)}) covers more of this window than recording {recording.Id} ({FormatCaptured(captured)}) and was imported instead";
        recording.LastUpdated = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await _dvrService.MoveSupersededPieceToRecoveryAsync(recording);
    }

    private static string FormatCaptured(int seconds)
    {
        var minutes = (int)Math.Round(seconds / 60.0, MidpointRounding.AwayFromZero);
        return minutes >= 60 ? $"{minutes / 60}h {minutes % 60}m" : $"{minutes}m";
    }

    /// <summary>
    /// The recording has no open choice row and is still Completed. A settled
    /// row does not hold it. The caller holds <see cref="DvrIndexerChoice.Gate"/>.
    /// </summary>
    private async Task<bool> RecordingStillUndecidedAsync(int recordingId, string pendingDownloadId) =>
        !await _db.PendingImports.AnyAsync(pending => pending.DownloadId == pendingDownloadId &&
            (pending.Status == PendingImportStatus.Pending || pending.Status == PendingImportStatus.Importing)) &&
        await _db.DvrRecordings.AsNoTracking().AnyAsync(r =>
            r.Id == recordingId && r.Status == DvrRecordingStatus.Completed);

    /// <summary>
    /// Open the choice between the recording and the downloaded file. The
    /// caller holds <see cref="DvrIndexerChoice.Gate"/>.
    /// </summary>
    private async Task AddRecordingChoiceAsync(DvrRecording recording, EventFile indexerFile, string pendingDownloadId)
    {
        _db.PendingImports.Add(new PendingImport
        {
            DownloadId = pendingDownloadId,
            Title = Path.GetFileName(recording.OutputPath),
            FilePath = recording.OutputPath!,
            Size = new FileInfo(recording.OutputPath!).Length,
            Quality = recording.Quality,
            QualityScore = recording.QualityScore ?? 0,
            SuggestedEventId = recording.EventId,
            SuggestedPart = recording.PartName,
            SuggestionConfidence = 100,
            Protocol = "DVR",
            ErrorMessage = $"Downloaded file{(indexerFile.Exists ? "" : " (missing from disk)")}: {indexerFile.Quality ?? "Unknown"} (quality {indexerFile.QualityScore}, score {indexerFile.CustomFormatScore}). Recording: {recording.Quality ?? "Unknown"} (quality {recording.QualityScore ?? 0}, score {recording.CustomFormatScore ?? 0}). Choose which file to keep."
        });
        await _db.SaveChangesAsync();
        _logger.LogInformation("[EventDVR] Recording {RecordingId} awaits a manual choice because an indexer file already covers its part", recording.Id);
    }

    /// <summary>
    /// Place a finished recording in the library with the mode the user chose
    /// when they scheduled it. The library import owns the destination folder,
    /// the file name and the transfer, so the recording ends up organised the
    /// same way a downloaded release does.
    /// </summary>
    /// <returns>
    /// True when the recording is imported. False when it is not. Null when
    /// requireOccupant is set and the event holds no file to compare it with.
    /// </returns>
    private async Task<bool?> ImportRecordingIntoLibraryAsync(DvrRecording recording, string? modeOverride = null,
        bool settleRejection = false, bool rejectEqual = false, bool requireOccupant = false)
    {
        var result = await _libraryImport.ImportFilesAsync(new List<FileImportRequest>
        {
            new()
            {
                FilePath = recording.OutputPath!,
                EventId = recording.EventId,
                Quality = recording.Quality,
                PartName = recording.PartName,
                ImportMode = modeOverride ?? recording.ImportMode,
                // A recording replaces what the event holds only with an upgrade;
                // a rejected recording stays in the DVR folder with the reason logged.
                OnlyIfUpgrade = true,
                // A tie keeps the downloaded file the event already holds.
                RejectEqual = rejectEqual,
                RequireOccupant = requireOccupant,
                IsIptvRecording = true,
            }
        });

        if (requireOccupant && result.Imported.Count + result.Created.Count == 0 &&
            (result.Rejected.Count == 0 ||
             result.Rejected.Any(r => r.Reason == LibraryImportService.NoComparableFileRejection)))
        {
            if (result.Errors.Count > 0)
                _logger.LogWarning("[EventDVR] Recording {RecordingId} was not compared: {Reason}",
                    recording.Id, string.Join("; ", result.Errors));
            return null;
        }

        if (result.Imported.Count + result.Created.Count == 0)
        {
            var reason = result.Errors.Count > 0
                ? string.Join("; ", result.Errors)
                : result.Rejected.Count > 0
                    ? string.Join("; ", result.Rejected.Select(r => r.Reason))
                    : "the library import did not take the file";
            _logger.LogWarning(
                "[EventDVR] Recording {RecordingId} was not imported: {Reason}", recording.Id, reason);
            recording.ErrorMessage = reason;
            if (settleRejection && result.Rejected.Count > 0)
                recording.Status = DvrRecordingStatus.Ignored;
            recording.LastUpdated = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            return false;
        }

        // The import created the EventFile and pointed the event at the new
        // path, so only the recording's own state is left to settle.
        recording.Status = DvrRecordingStatus.Imported;
        recording.ErrorMessage = null;
        recording.LastUpdated = DateTime.UtcNow;
        recording.ImportedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        _logger.LogInformation(
            "[EventDVR] Imported recording {RecordingId} into the library for event {EventId} using {Mode}",
            recording.Id, recording.EventId, modeOverride ?? recording.ImportMode);
        return true;
    }

    /// <summary>
    /// Probe a recording file to detect and update quality information
    /// </summary>
    private async Task ProbeAndUpdateRecordingQualityAsync(DvrRecording recording)
    {
        if (string.IsNullOrEmpty(recording.OutputPath) || !File.Exists(recording.OutputPath))
            return;

        try
        {
            var probeResult = await _dvrService.ProbeCompletedOutputAsync(recording);
            if (probeResult == null)
            {
                return;
            }

            var resolution = probeResult.GetResolution();
            var qualityDef = QualityParser.MapQuality(QualityParser.QualitySource.IPTV, resolution, false);

            // Calculate quality score based on event's quality profile
            if (recording.Event != null)
            {
                var qualityProfile = await GetEventQualityProfileAsync(recording.Event.Id);
                if (qualityProfile != null)
                {
    recording.QualityScore = _releaseEvaluator.CalculateQualityScore(qualityDef.Name, qualityProfile);

                    // Calculate custom format score
                    // For DVR recordings, we can create a synthetic "title" with detected info for custom format matching
                    var syntheticTitle = BuildSyntheticTitle(recording, probeResult);
                    var customFormats = await _db.CustomFormats.ToListAsync();
                    var formatScore = _releaseEvaluator.CalculateCustomFormatScore(syntheticTitle, qualityProfile, customFormats);
                    recording.CustomFormatScore = formatScore;
                }
                else
                {
                    // Default score if no profile
                    recording.QualityScore = GetDefaultQualityScore(qualityDef);
                }
            }

            _logger.LogDebug("[EventDVR] Probed recording {RecordingId}: {Width}x{Height} {Codec} -> {Quality} (Score: {Score})",
                recording.Id, recording.VideoWidth, recording.VideoHeight, recording.VideoCodec,
                recording.Quality, recording.QualityScore);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[EventDVR] Error probing recording {RecordingId}", recording.Id);
        }
    }

    /// <summary>
    /// Build a synthetic release title from recording info for custom format matching.
    /// Follows scene release naming conventions so TRaSH Guide custom formats can match properly.
    /// Example: "Event.Name.2024.1080p.HDTV.H.264.AAC.2.0-DVR"
    /// </summary>
    private static string BuildSyntheticTitle(DvrRecording recording, MediaProbeResult probeResult)
    {
        var parts = new List<string>();

        // Add event title if available (sanitized for release name)
        if (!string.IsNullOrEmpty(recording.Title))
        {
            parts.Add(SanitizeForReleaseName(recording.Title));
        }

        // Add year
        parts.Add(DateTime.UtcNow.Year.ToString());

        // Add resolution (e.g., "1080p", "720p", "2160p")
        if (probeResult.Height.HasValue)
        {
            parts.Add(probeResult.GetResolutionString());
        }

        // Add source type - HDTV for DVR/IPTV recordings (matches scene naming conventions)
        // DVR recordings are essentially TV captures, so HDTV is the correct source tag
        parts.Add("HDTV");

        // Add video codec in scene format (H.264, HEVC, x264, x265)
        if (!string.IsNullOrEmpty(probeResult.VideoCodec))
        {
            var codec = probeResult.VideoCodec.ToLowerInvariant() switch
            {
                "h264" or "avc" or "avc1" => "H.264",
                "hevc" or "h265" or "hvc1" => "HEVC",
                "vp9" => "VP9",
                "av1" => "AV1",
                "mpeg2video" => "MPEG2",
                _ => probeResult.VideoCodec.ToUpperInvariant()
            };
            parts.Add(codec);
        }

        // Add audio codec in scene format (AAC, AC3, DTS, EAC3, etc.)
        if (!string.IsNullOrEmpty(probeResult.AudioCodec))
        {
            var audioCodec = probeResult.AudioCodec.ToLowerInvariant() switch
            {
                "aac" => "AAC",
                "ac3" or "ac-3" => "DD", // Dolby Digital
                "eac3" or "e-ac-3" => "DDP", // Dolby Digital Plus
                "dts" => "DTS",
                "truehd" => "TrueHD",
                "flac" => "FLAC",
                "mp3" => "MP3",
                "opus" => "OPUS",
                "vorbis" => "Vorbis",
                "mp2" => "MP2",
                _ => probeResult.AudioCodec.ToUpperInvariant()
            };
            parts.Add(audioCodec);

            // Add audio channel layout (2.0, 5.1, 7.1)
            if (probeResult.AudioChannels.HasValue)
            {
                var channelLayout = probeResult.AudioChannels.Value switch
                {
                    1 => "1.0",
                    2 => "2.0",
                    6 => "5.1",
                    8 => "7.1",
                    _ => $"{probeResult.AudioChannels}.0"
                };
                parts.Add(channelLayout);
            }
        }

        // Add release group suffix to indicate DVR source
        var result = string.Join(".", parts);
        result += "-DVR";

        return result;
    }

    /// <summary>
    /// Sanitize a title for use in a scene-style release name
    /// </summary>
    private static string SanitizeForReleaseName(string title)
    {
        if (string.IsNullOrEmpty(title))
            return string.Empty;

        // Replace spaces and special characters with dots
        var sanitized = System.Text.RegularExpressions.Regex.Replace(title, @"[^\w\d]+", ".");
        // Remove consecutive dots
        sanitized = System.Text.RegularExpressions.Regex.Replace(sanitized, @"\.+", ".");
        // Trim dots from start and end
        return sanitized.Trim('.');
    }

    /// <summary>
    /// Get the quality profile for an event
    /// </summary>
    private async Task<QualityProfile?> GetEventQualityProfileAsync(int eventId)
    {
        var evt = await _db.Events
            .Include(e => e.League)
            .FirstOrDefaultAsync(e => e.Id == eventId);

        if (evt?.League?.QualityProfileId == null)
            return null;

        return await _db.QualityProfiles.FirstOrDefaultAsync(p => p.Id == evt.League.QualityProfileId);
    }

    /// <summary>
    /// Get default quality score when no profile is available
    /// </summary>
    private static int GetDefaultQualityScore(QualityParser.QualityDefinition quality)
    {
        // Map quality to a reasonable score based on resolution
        return quality.Resolution switch
        {
            QualityParser.Resolution.R2160p => 400,
            QualityParser.Resolution.R1080p => 300,
            QualityParser.Resolution.R720p => 200,
            QualityParser.Resolution.R576p or QualityParser.Resolution.R540p or QualityParser.Resolution.R480p => 100,
            _ => 50
        };
    }

    /// <summary>
    /// Import all completed recordings that haven't been imported yet.
    /// </summary>
    public async Task<int> ImportAllCompletedRecordingsAsync()
    {
        var completedRecordings = await _db.DvrRecordings
            .Where(r => r.Status == DvrRecordingStatus.Completed && r.ImportedAt == null)
            .Where(r => r.EventId != null)
            .Where(r => r.OutputPath != null)
            .OrderBy(r => r.Id)
            .Select(r => r.Id)
            .ToListAsync();

        int importedCount = 0;

        foreach (var recordingId in completedRecordings)
        {
            try
            {
                if (await ImportCompletedRecordingAsync(recordingId, bulkSweep: true))
                    importedCount++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[EventDVR] Could not import completed recording {RecordingId}", recordingId);
            }
        }

        if (importedCount > 0)
        {
            _logger.LogInformation("[EventDVR] Imported {Count} completed DVR recordings", importedCount);
        }

        return importedCount;
    }

}

/// <summary>
/// DVR status information for an event.
/// </summary>
public class EventDvrStatus
{
    public int EventId { get; set; }
    public bool HasChannelMapping { get; set; }
    public string? MappedChannelName { get; set; }
    public bool CanScheduleRecording { get; set; }
    public List<EventDvrRecordingInfo> Recordings { get; set; } = new();
}

/// <summary>
/// DVR recording information for an event.
/// </summary>
public class EventDvrRecordingInfo
{
    public int Id { get; set; }
    public DvrRecordingStatus Status { get; set; }
    public string ChannelName { get; set; } = string.Empty;
    public DateTime ScheduledStart { get; set; }
    public DateTime ScheduledEnd { get; set; }
    public DateTime? ActualStart { get; set; }
    public DateTime? ActualEnd { get; set; }
    public string? OutputPath { get; set; }
    public long? FileSize { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// The result of a request to import a completed recording.
/// </summary>
public enum RecordingImportOutcome
{
    Imported,
    NotImported,
    /// <summary>Another sweep, import or the retention prune works on the recording now.</summary>
    InUse,
    /// <summary>A longer recording of the same window was imported instead.</summary>
    Superseded,
}

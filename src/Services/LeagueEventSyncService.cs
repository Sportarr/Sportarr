using Sportarr.Api.Data;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;
using Sportarr.Api.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Sportarr.Api.Services;

/// <summary>
/// Service for syncing events from Sportarr API to populate league events.
/// </summary>
public class LeagueEventSyncService
{
    private readonly SportarrDbContext _db;
    private readonly SportarrApiClient _sportarrApiClient;
    private readonly FileRenameService _fileRenameService;
    private readonly IMetadataWriterService _metadataWriterService;
    private readonly INotificationService _notificationService;
    private readonly ILogger<LeagueEventSyncService> _logger;

    // Track seasons that need episode renumbering due to date changes
    private readonly HashSet<(int LeagueId, string Season)> _seasonsNeedingRenumber = new();

    // The removal pass asks the hub about each protected event. This cap
    // limits the events one sync asks about. The events past the cap stay
    // as they are until a later sync.
    private const int MaxStaleEventLookups = 50;

    // TheSportsDB answers one season with at most this many events on its
    // premium tier, and the hub seeds a season from that answer. This is
    // the fallback count only: with no episode map to measure against, a
    // season arriving at exactly this count may be missing events.
    internal const int SeasonEventLimit = 3000;

    // Moves the lookup window on each sync in this process.
    private static int _lookupRound;

    // Ids the hub answered with no event, and when to ask again. The sync
    // does not ask about them again before then. The cache lives in memory.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _emptyLookups = new();
    private static readonly TimeSpan EmptyLookupTtl = TimeSpan.FromHours(24);

    // Forgets the ids the hub answered with no event.
    internal static void ForgetEmptyLookups() => _emptyLookups.Clear();

    // League-season pairs already announced as short, and when to
    // announce them again. A season that stays short is announced at
    // most once per TTL, not on every sync.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _shortSeasonNotices = new();
    private static readonly TimeSpan ShortSeasonNoticeTtl = TimeSpan.FromHours(24);

    // Forgets the short-season announcements.
    internal static void ForgetShortSeasonNotices() => _shortSeasonNotices.Clear();

    public LeagueEventSyncService(
        SportarrDbContext db,
        SportarrApiClient sportarrApiClient,
        FileRenameService fileRenameService,
        IMetadataWriterService metadataWriterService,
        EventStreamService eventStream,
        INotificationService notificationService,
        ILogger<LeagueEventSyncService> logger,
        EpgSchedulingService epgSchedulingService)
    {
        _db = db;
        _sportarrApiClient = sportarrApiClient;
        _fileRenameService = fileRenameService;
        _metadataWriterService = metadataWriterService;
        _eventStream = eventStream;
        _notificationService = notificationService;
        _logger = logger;
        _epgSchedulingService = epgSchedulingService;
    }

    private readonly EpgSchedulingService _epgSchedulingService;

    private readonly EventStreamService _eventStream;

    // Adds and updates hold entity refs because a new event has no Id
    // until the per-season SaveChanges; removals capture their ids at
    // removal time. Both flush through FlushStreamAsync after a save.
    private readonly List<(Event Entity, string Action)> _pendingStream = new();
    private readonly List<StreamEvent> _pendingRemovals = new();

    private async Task FlushStreamAsync()
    {
        if (_pendingStream.Count == 0 && _pendingRemovals.Count == 0) return;
        var batch = new List<StreamEvent>(_pendingStream.Count + _pendingRemovals.Count);
        foreach (var (entity, action) in _pendingStream)
        {
            batch.Add(new StreamEvent
            {
                ResourceType = "event",
                Action = action,
                EventId = entity.Id,
                ExternalId = entity.ExternalId,
                LeagueId = entity.LeagueId,
            });
        }
        batch.AddRange(_pendingRemovals);
        _pendingStream.Clear();
        _pendingRemovals.Clear();
        await _eventStream.PublishBatchAsync(batch);
    }

    private void CaptureRemoval(Event evt)
    {
        _pendingRemovals.Add(new StreamEvent
        {
            ResourceType = "event",
            Action = "removed",
            EventId = evt.Id,
            ExternalId = evt.ExternalId,
            LeagueId = evt.LeagueId,
        });
    }

    // Returns the last year of a season string, for example 2025 for
    // "2024-2025" or "2024/25", and 2024 for "2024". Only a number right
    // after the first year and a dash or slash counts as the second year,
    // so "2024 Round 3" stays 2024. Returns null when the string holds no
    // year.
    internal static int? SeasonEndYear(string? season)
    {
        var start = SeasonNumberParser.Parse(season);
        if (start == null) return null;
        var match = System.Text.RegularExpressions.Regex.Match(season!, @"^\s*\d{4}\s*[-/]\s*(\d{4}|\d{2})(?!\d)");
        if (!match.Success) return start;
        var end = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        if (end < 100)
        {
            end += start.Value / 100 * 100;
            if (end < start.Value) end += 100;
        }
        return Math.Max(start.Value, end);
    }

    // True when the year ranges of two seasons share a year. A season with
    // no year overlaps every season, because the sync cannot place it.
    internal static bool SeasonsOverlap(string? a, string? b)
    {
        var aStart = SeasonNumberParser.Parse(a);
        var bStart = SeasonNumberParser.Parse(b);
        if (aStart == null || bStart == null) return true;
        var aEnd = SeasonEndYear(a) ?? aStart.Value;
        var bEnd = SeasonEndYear(b) ?? bStart.Value;
        return aStart.Value <= bEnd && bStart.Value <= aEnd;
    }

    // Picks at most size items, starting at an offset that moves each day.
    // Over the days every item gets its turn, with no stored state.
    internal static List<T> PickRotatingWindow<T>(IReadOnlyList<T> items, int size, int day)
    {
        if (items.Count <= size) return items.ToList();
        var start = (int)((long)day * size % items.Count);
        return Enumerable.Range(0, size).Select(i => items[(start + i) % items.Count]).ToList();
    }

    // Moves the records of one event to another event. The sync uses this
    // when it removes a duplicate row, so that nothing points at the row
    // that goes. Files move only when moveFiles is true.
    //
    // Every foreign key to Event in SportarrDbContext, and what happens:
    //   EventFile.EventId (cascade): moves with moveFiles, else stays.
    //   DownloadQueueItem.EventId (cascade): moves, so the download imports.
    //   PendingRelease.EventId (cascade): moves, so the delayed grab stays.
    //   GrabHistory.EventId (cascade): moves, so the history stays.
    //   SearchHistoryEntry.EventId (cascade): moves, so the history stays.
    //   BlocklistItem.EventId (set null): moves, so the block still applies.
    //   ImportHistory.EventId (set null): moves.
    //   EventFileHistory.EventId (set null): moves.
    //   DvrRecording.EventId (set null): moves, then a scheduled recording
    //     moves to the new row's time and keeps its length.
    //   PendingImport.SuggestedEventId (set null): points at the new row.
    //   EpgProgram.MatchedEventId (set null): points at the new row.
    // StreamEvent.EventId is a change log with no relationship. It stays.
    private async Task MoveEventRecordsAsync(Event from, Event to, bool moveFiles)
    {
        // The file fields change only when file rows really move. A row with
        // no files must not mark the other row as downloaded.
        if (moveFiles && from.Files.Any())
        {
            foreach (var file in from.Files.ToList())
            {
                from.Files.Remove(file);
                to.Files.Add(file);
                file.EventId = to.Id;
            }
            to.HasFile = true;
            to.FilePath = from.FilePath;
            to.FileSize = from.FileSize;
            to.Quality = from.Quality;
            from.HasFile = false;
        }

        // Each row gets the new key and the new navigation, so the change
        // tracker cannot put back the old link.
        foreach (var item in await _db.DownloadQueue.Where(q => q.EventId == from.Id).ToListAsync())
        {
            item.EventId = to.Id;
            item.Event = to;
        }
        foreach (var pending in await _db.PendingReleases.Where(p => p.EventId == from.Id).ToListAsync())
        {
            pending.EventId = to.Id;
            pending.Event = to;
        }
        foreach (var grab in await _db.GrabHistory.Where(g => g.EventId == from.Id).ToListAsync())
        {
            grab.EventId = to.Id;
            grab.Event = to;
        }
        foreach (var search in await _db.SearchHistory.Where(h => h.EventId == from.Id).ToListAsync())
        {
            search.EventId = to.Id;
            search.Event = to;
        }
        foreach (var blocked in await _db.Blocklist.Where(b => b.EventId == from.Id).ToListAsync())
        {
            blocked.EventId = to.Id;
            blocked.Event = to;
        }
        foreach (var import in await _db.ImportHistories.Where(h => h.EventId == from.Id).ToListAsync())
        {
            import.EventId = to.Id;
            import.Event = to;
        }
        foreach (var history in await _db.EventFileHistory.Where(h => h.EventId == from.Id).ToListAsync())
        {
            history.EventId = to.Id;
            history.Event = to;
        }
        foreach (var suggested in await _db.PendingImports.Where(p => p.SuggestedEventId == from.Id).ToListAsync())
        {
            suggested.SuggestedEventId = to.Id;
            suggested.SuggestedEvent = to;
        }
        foreach (var program in await _db.EpgPrograms.Where(p => p.MatchedEventId == from.Id).ToListAsync())
        {
            program.MatchedEventId = to.Id;
            program.MatchedEvent = to;
        }
        foreach (var recording in await _db.DvrRecordings.Where(r => r.EventId == from.Id).ToListAsync())
        {
            recording.EventId = to.Id;
            recording.Event = to;
            if (recording.Status == DvrRecordingStatus.Scheduled &&
                recording.ScheduledStart != to.EventDate)
            {
                if (recording.TimesPinned)
                {
                    _logger.LogInformation(
                        "[League Event Sync] Recording {RecordingId} keeps the times the user set",
                        recording.Id);
                }
                else if (!TryRealignScheduledRecording(_db, recording, to.EventDate))
                {
                    _logger.LogInformation(
                        "[League Event Sync] Recording {RecordingId} changed during the sync; its times stay as they are",
                        recording.Id);
                }
            }
        }

        CarryManualMonitor(from, to);
    }

    // Carries a monitor choice the user made by hand from a row that goes
    // to the row that stays. Only a choice to monitor moves, so the event
    // that stays is never searched less than before. When the row that
    // stays has its own hand-made choice, that choice wins.
    internal static void CarryManualMonitor(Event from, Event to)
    {
        if (!from.ManuallyMonitored || !from.Monitored || to.ManuallyMonitored)
        {
            return;
        }
        to.ManuallyMonitored = true;
        if (!to.Monitored)
        {
            to.Monitored = true;
            to.MonitoredParts = from.MonitoredParts;
        }
    }

    // Puts a protected event where the hub has it now. Returns true when
    // the row moved or handed its records to the hub's row for the event.
    // Returns false when the row stays as it is. The row is never removed
    // with its records.
    private async Task<bool> PlaceProtectedEventAsync(Event row, Event? hubEvent, League league,
        HashSet<string>? hubSeasons, Dictionary<int, Event> localById, HashSet<string> claimedIds)
    {
        if (hubEvent == null)
        {
            _logger.LogWarning(
                "[League Event Sync] Kept event '{Title}' (S{Season}) with its files, downloads and recordings. The hub has no event with id {Id}.",
                row.Title, row.Season, row.ExternalId);
            return false;
        }
        if (!string.Equals(hubEvent.LeagueExternalId, league.ExternalId, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(hubEvent.Season) ||
            (hubSeasons != null && !hubSeasons.Contains(hubEvent.Season!)))
        {
            _logger.LogWarning(
                "[League Event Sync] Kept event '{Title}' (S{Season}). The hub has it outside the listed seasons of this league.",
                row.Title, row.Season);
            return false;
        }

        var idChanged = !string.IsNullOrEmpty(hubEvent.ExternalId) &&
            !string.Equals(hubEvent.ExternalId, row.ExternalId, StringComparison.Ordinal);
        if (idChanged)
        {
            // The hub answers under a new id. A season fetch can already have
            // made a row with that id. Two rows for one event would make the
            // old one look cancelled on the next sync. So the records go to
            // the new row, and the old row goes.
            var newRow = localById.Values.FirstOrDefault(e => e.Id != row.Id &&
                string.Equals(e.ExternalId, hubEvent.ExternalId, StringComparison.Ordinal));
            if (newRow != null)
            {
                if (newRow.HasFile || newRow.Files.Any())
                {
                    _logger.LogWarning(
                        "[League Event Sync] Kept event '{Title}' (S{Season}). The hub's row for it already has files.",
                        row.Title, row.Season);
                    return false;
                }
                var fileCount = row.Files.Count;
                await MoveEventRecordsAsync(row, newRow, moveFiles: true);
                _logger.LogInformation(
                    "[League Event Sync] Moved {FileCount} file(s) and the other records of event '{Title}' (S{Season}) to the hub's row for it in season {NewSeason}",
                    fileCount, row.Title, row.Season, newRow.Season);
                _seasonsNeedingRenumber.Add((league.Id, newRow.Season ?? hubEvent.Season!));
                CaptureRemoval(row);
                _db.Events.Remove(row);
                localById.Remove(row.Id);
                return true;
            }

            // Two old rows must not take the same new id.
            if (!claimedIds.Add(hubEvent.ExternalId!))
            {
                _logger.LogWarning(
                    "[League Event Sync] Kept event '{Title}' (S{Season}). Another row already took hub id {Id} in this sync.",
                    row.Title, row.Season, hubEvent.ExternalId);
                return false;
            }
            row.ExternalId = hubEvent.ExternalId;
        }

        if (string.Equals(hubEvent.Season, row.Season, StringComparison.OrdinalIgnoreCase))
        {
            if (!idChanged)
            {
                _logger.LogInformation(
                    "[League Event Sync] Kept event '{Title}' (S{Season}). The hub still has it in this season.",
                    row.Title, row.Season);
                return false;
            }
            row.LastUpdate = DateTime.UtcNow;
            return true;
        }

        _logger.LogInformation(
            "[League Event Sync] Moved event '{Title}' from season {OldSeason} to {NewSeason}, where the hub has it now. Its files, downloads and recordings stay with it.",
            row.Title, row.Season, hubEvent.Season);
        if (!string.IsNullOrEmpty(row.Season))
        {
            _seasonsNeedingRenumber.Add((league.Id, row.Season!));
        }
        _seasonsNeedingRenumber.Add((league.Id, hubEvent.Season!));
        row.Season = hubEvent.Season;
        row.SeasonNumber = SeasonNumberParser.Parse(hubEvent.Season);
        row.LastUpdate = DateTime.UtcNow;
        return true;
    }

    // Removes an event that its season's schedule no longer returns. The
    // caller loads the event with its Files.
    private void RemoveOrphanedEvent(Event orphan, string season)
    {
        if (orphan.HasFile || orphan.Files.Any())
        {
            _logger.LogWarning("[League Event Sync] Removing cancelled event '{Title}' (S{Season}) which has {FileCount} file(s) on disk - files left for manual cleanup",
                orphan.Title, season, orphan.Files.Count);
            _db.EventFiles.RemoveRange(orphan.Files);
        }
        else
        {
            _logger.LogDebug("[League Event Sync] Removing cancelled event '{Title}' (S{Season}) - no longer in API schedule",
                orphan.Title, season);
        }
        CaptureRemoval(orphan);
        _db.Events.Remove(orphan);
    }

    /// <summary>
    /// Sync events for a league from Sportarr API API
    /// </summary>
    /// <param name="leagueId">Internal Sportarr league ID</param>
    /// <param name="seasons">Seasons to sync (e.g., ["2024", "2025"]). If null, uses smart defaults.</param>
    /// <param name="fullHistoricalSync">If true, syncs ALL historical seasons (for initial league add).
    /// If false (default), only syncs current/future seasons (for scheduled refreshes).</param>
    /// <param name="forceRefresh">If true, the upstream Sportarr API calls send Cache-Control: no-cache so
    /// sportarr.net bypasses its own cache and refetches from TheSportsDB synchronously. Use this for the
    /// user-driven blue refresh button in the UI. Defaults to false so background syncs continue to use the
    /// cheap stale-while-revalidate path that doesn't burden the upstream API key budget.</param>
    /// <param name="onProgress">Optional callback invoked with (percentage 0-100, message) at meaningful
    /// checkpoints during the sync — used by TaskService to write live progress onto an AppTask row so the
    /// frontend FooterStatusBar can render the in-flight refresh next to download / search progress.</param>
    /// <param name="cancellationToken">Used by TaskService to abort the sync mid-flight when the user cancels
    /// the task from the UI. The async sync respects cancellation between seasons.</param>
    /// <param name="allowRemovals">When false, the sync adds and updates events but removes none.
    /// The changes poller sets it to false when the targeted season sync before a walk did not
    /// finish, because events that the hub moved to a new season still carry the old one.</param>
    /// <returns>Result with counts of new, updated, and skipped events</returns>
    public async Task<LeagueEventSyncResult> SyncLeagueEventsAsync(
        int leagueId,
        List<string>? seasons = null,
        bool fullHistoricalSync = false,
        bool forceRefresh = false,
        Func<int, string, Task>? onProgress = null,
        CancellationToken cancellationToken = default,
        bool allowRemovals = true)
    {
        var result = new LeagueEventSyncResult { LeagueId = leagueId };

        // Objective sync diagnostics. Counts DB round-trips and hub HTTP
        // calls issued on this async flow so the [Sync Metrics] line below
        // gives a measurable baseline (and proves later optimizations, e.g.
        // the per-season N+1 lookup elimination, with real numbers rather
        // than assertions). No-op cost outside this block.
        using var measure = Sportarr.Api.Helpers.SyncMetrics.BeginMeasure();

        _logger.LogInformation("[League Event Sync] Starting sync for league ID: {LeagueId}", leagueId);

        // Get league from database with monitored teams
        var league = await _db.Leagues
            .Include(l => l.MonitoredTeams)
            .ThenInclude(lt => lt.Team)
            .FirstOrDefaultAsync(l => l.Id == leagueId);

        if (league == null)
        {
            result.Success = false;
            result.Message = "League not found";
            _logger.LogWarning("[League Event Sync] League not found: {LeagueId}", leagueId);
            return result;
        }

        // If ExternalId is missing, we can't sync from Sportarr API
        if (string.IsNullOrEmpty(league.ExternalId))
        {
            result.Success = false;
            result.Message = "League is missing Sportarr API External ID";
            _logger.LogWarning("[League Event Sync] League missing External ID: {LeagueName}", league.Name);
            return result;
        }

        // Opportunistic league-metadata refresh. The 24h LeagueEventAutoSync
        // cycle previously only touched events, never the league row
        // itself, so fields like AlternateName / LogoUrl / Description
        // that were added or corrected upstream never propagated to
        // existing leagues — admins had to delete + re-add a league to
        // pick up new metadata. This call piggy-backs on every event
        // sync; the freshness gate keeps it from hammering upstream by
        // bypassing the lookup when the league was refreshed within the
        // TTL window. force-refresh callers (the blue refresh button)
        // skip the gate entirely so a manual refresh always re-pulls.
        if (onProgress != null)
        {
            await onProgress(2, $"Refreshing metadata for {league.Name}...");
        }
        await RefreshLeagueMetadataIfStaleAsync(league, forceRefresh);

        if (onProgress != null)
        {
            await onProgress(5, $"Migrating legacy ids for {league.Name}...");
        }
        // One-shot ExternalId migration for the league and its teams.
        // Sportarr-hub flipped idLeague / idTeam from TheSportsDB ids
        // to its own short_ids (lg-XXXXXX / tm-XXXXXX) and now ships
        // the TheSportsDB id alongside as the auxiliary tsdbId field.
        // Renamer rows synced before that flip still carry the
        // TheSportsDB id in their ExternalId column, so the team
        // filter further down (monitoredTeamIds.Contains(...)) fails
        // and event creation links to the wrong / no Team row. This
        // migration pass is idempotent: when ExternalId already
        // matches the API short_id, the lookup is a no-op.
        await MigrateLegacyExternalIdsAsync(league);

        // Determine current season for MonitorType filtering
        var currentSeason = DateTime.UtcNow.Year.ToString();

        // MonitorType.LatestSeason default: "no authoritative season list
        // available" degrades to the same behavior as CurrentSeason (honest
        // fallback, not a fabricated value) - overwritten below once
        // fullHubSeasons is populated from the API.
        var latestSeasonWithData = currentSeason;

        // Check for team-based filtering
        // Note: Disable team-based filtering for certain sports where events don't have home/away teams:
        // - Fighting (UFC, Boxing, MMA): "teams" are weight classes, not fight participants
        // - Cycling: races don't have home/away teams, all teams participate in each race
        // - Motorsport: races don't have home/away teams
        // - Golf: tournaments have all players competing together, not home/away teams
        // - Darts: matches are between individual players, not teams
        // - Climbing: individual climbers compete, not teams
        // - Gambling (Poker, WSOP): individual players compete in tournaments, not teams
        // - Badminton (BWF World Tour): individual players compete in tournaments, not teams
        // - Table Tennis: individual players compete in tournaments, not teams
        // - Snooker: individual players compete in tournaments, not teams
        // - Individual Tennis (ATP, WTA): matches are between players, not teams
        //   Note: Team-based tennis (Fed Cup, Davis Cup, Olympics) still needs team filtering
        var monitoredTeamIds = new HashSet<string>();

        if (!LeagueSportRules.IsTeamlessSport(league.Sport, league.Name, league.SportFormat))
        {
            monitoredTeamIds = league.MonitoredTeams
                .Where(lt => lt.Monitored && lt.Team != null)
                .Select(lt => lt.Team!.ExternalId)
                .Where(id => !string.IsNullOrEmpty(id))
                .Select(id => id!)
                .ToHashSet();

            if (monitoredTeamIds.Any())
            {
                _logger.LogInformation("[League Event Sync] Team-based filtering enabled - monitoring {Count} teams: {Teams}",
                    monitoredTeamIds.Count,
                    string.Join(", ", league.MonitoredTeams.Where(lt => lt.Monitored && lt.Team != null).Select(lt => lt.Team!.Name).Take(5)));
            }
            else
            {
                _logger.LogInformation("[League Event Sync] No team filtering - will sync all events in league");
            }
        }
        else
        {
            _logger.LogInformation("[League Event Sync] {Sport} sport detected - team filtering disabled (events don't have home/away teams)", league.Sport);
        }

        // Authoritative season list from upstream, used by the
        // stale-season cleanup below regardless of whether the
        // sync loop only walks a current/future subset of it.
        // Stays null when the caller passed an explicit seasons
        // list (we have no full-catalog reference in that case
        // and the stale-season cleanup must be skipped to avoid
        // wrongly flagging the un-iterated seasons as orphan).
        List<string>? fullHubSeasons = null;

        // Default to smart season fetching if no seasons specified
        // Query Sportarr API for actual available seasons instead of guessing years
        if (seasons == null || !seasons.Any())
        {
            _logger.LogInformation("[League Event Sync] Fetching available seasons from Sportarr API for league: {LeagueName} (fullHistoricalSync: {FullSync})",
                league.Name, fullHistoricalSync);

            var availableSeasons = await _sportarrApiClient.GetAllSeasonsAsync(league.ExternalId, forceRefresh);

            if (availableSeasons != null && availableSeasons.Any())
            {
                // Get all seasons from Sportarr API
                var allSeasons = availableSeasons
                    .Where(s => !string.IsNullOrEmpty(s.StrSeason))
                    .Select(s => s.StrSeason!)
                    .ToList();
                fullHubSeasons = allSeasons.ToList();

                // The most recent season the hub actually reports data for,
                // capped at the current calendar year - during an off-season
                // gap (next season not listed yet, or listed with no events)
                // this correctly stays on last season instead of jumping to
                // an empty "current" one. See SeasonStringFormatter for why.
                latestSeasonWithData = SeasonStringFormatter.GetLatestSeasonNotAfter(allSeasons, DateTime.UtcNow.Year)
                    ?? currentSeason;

                if (fullHistoricalSync)
                {
                    // FULL SYNC: Include ALL historical seasons (for initial league add)
                    // This ensures users have complete event history for the league
                    seasons = allSeasons;
                    _logger.LogInformation("[League Event Sync] Full historical sync - including ALL {Count} seasons: {FirstFew}...",
                        allSeasons.Count, string.Join(", ", allSeasons.Take(10)));
                }
                else
                {
                    // OPTIMIZED SYNC: Only current/future seasons (for scheduled refreshes)
                    // Past seasons are finalized and don't need re-syncing
                    seasons = allSeasons
                        .Where(s => IsCurrentOrFutureSeason(s))
                        .ToList();

                    var skippedCount = allSeasons.Count - seasons.Count;
                    _logger.LogInformation("[League Event Sync] Optimized sync - {Count} current/future seasons (skipped {Skipped} historical): {Seasons}",
                        seasons.Count, skippedCount, string.Join(", ", seasons));
                }

                // Add future seasons to catch upcoming events even when
                // /list/seasons hasn't picked them up upstream yet.
                // Limited to current year + 2 years -- previously we
                // walked +5 years which produced lots of wasted upstream
                // round-trips against future seasons thesportsdb has no
                // data for yet. Two years forward is enough cushion for
                // the dual-year-span leagues (NHL 2025-2026 + 2026-2027)
                // and the rare league that publishes a season list a
                // year in advance. Format-aware so leagues like NBA /
                // NHL get future strings like "2026-2027" instead of
                // bare 4-digit years that would 404.
                var currentYear = DateTime.UtcNow.Year;
                foreach (var future in SeasonStringFormatter.GenerateFutureSeasons(seasons, currentYear, 2))
                {
                    if (!seasons.Contains(future))
                    {
                        seasons.Add(future);
                    }
                }
            }
            else
            {
                // Fallback to old method if API fails
                _logger.LogWarning("[League Event Sync] Could not fetch seasons from API, falling back to year range");
                result.SeasonListUnavailable = true;
                result.HubListedNoSeasons = availableSeasons != null;
                seasons = GenerateSeasonRange(league.Sport);
            }
        }

        result.SeasonsTried = seasons.Count;
        _logger.LogInformation("[League Event Sync] Syncing {Count} seasons for league: {LeagueName}",
            seasons.Count, league.Name);

        // One query per season for every Scheduled DVR recording, replacing
        // the former per-existing-event lookup that was the second-largest
        // contributor in the [Sync Metrics] baseline. Loaded inside the loop
        // rather than hoisted above it, because the per-season tracker clear
        // detaches whatever the previous season loaded, and a realignment
        // written to a detached row saves nothing. Each season works on rows
        // this context is actually tracking.
        async Task<Dictionary<int, List<DvrRecording>>> LoadScheduledRecordingsAsync() =>
            (await _db.DvrRecordings
                .Where(r => r.Status == DvrRecordingStatus.Scheduled && r.EventId != null)
                .ToListAsync())
            .GroupBy(r => r.EventId!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());

        // A removal is safe only when the sync has all the data. A season the
        // hub renamed or an event it moved to another season looks gone until
        // the sync fetches the new season. These sets record which seasons
        // the sync got in full, which it did not get, and every event id the
        // hub returned. The removals run after the loop and use them.
        var completeSeasons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emptySeasons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var processingFailedSeasons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failedSeasons = new List<string>();
        var seenApiIds = new HashSet<string>();
        var pendingOrphans = new List<(int EventId, string Season)>();

        int seasonIndex = 0;
        // Sync each season
        foreach (var season in seasons)
        {
            cancellationToken.ThrowIfCancellationRequested();
            seasonIndex++;

            var scheduledRecordingsByEventId = await LoadScheduledRecordingsAsync();
            var seasonStartCount = result.NewCount + result.UpdatedCount;
            var seasonStartFailed = result.FailedCount;

            // Per-season progress checkpoint. Maps the season index
            // onto a 10-90 band so the early "loading league" and final
            // "rename + cleanup" steps have room above and below.
            if (onProgress != null)
            {
                var pct = 10 + (int)(80.0 * (seasonIndex - 1) / Math.Max(1, seasons.Count));
                await onProgress(pct, $"Processing season {seasonIndex}/{seasons.Count}: {season}");
            }

            _logger.LogInformation("[League Event Sync] Processing season {Current}/{Total}: {Season}",
                seasonIndex, seasons.Count, season);

            // Only force-refresh current/future seasons. Historical seasons
            // are immutable once finalized, so a cache hit against sportarr-api
            // is correct — and dropping forceRefresh on them lets the refresh
            // button walk the full season list (picking up seasons that were
            // populated upstream after the league was first added) without
            // multiplying TheSportsDB load by the league's history depth.
            // For NBA that's the difference between 7 upstream fetches and 72.
            var seasonForceRefresh = forceRefresh && IsCurrentOrFutureSeason(season);
            var events = await _sportarrApiClient.GetLeagueSeasonAsync(league.ExternalId, season, seasonForceRefresh);

            if (events == null)
            {
                _logger.LogWarning("[League Event Sync] Season {Season}: API returned null (skipping cleanup to avoid data loss)", season);
                result.SkippedSeasons.Add(season);
                failedSeasons.Add(season);
                continue;
            }

            if (!events.Any())
            {
                _logger.LogInformation("[League Event Sync] Season {Season}: 0 events from API", season);
                // Don't continue - fall through to cleanup so cancelled seasons get their local events removed
            }

            // Fetch episode numbers from sportarr.net API for this season
            // This ensures episode numbering matches Plex metadata (sequential across ALL events in the league)
            var apiEpisodeMap = await _sportarrApiClient.GetEpisodeNumbersFromApiAsync(league.ExternalId, season);
            if (apiEpisodeMap != null && apiEpisodeMap.Any())
            {
                _logger.LogInformation("[League Event Sync] Season {Season}: Loaded {Count} episode numbers from API",
                    season, apiEpisodeMap.Count);
            }
            else
            {
                _logger.LogDebug("[League Event Sync] Season {Season}: No API episode numbers available, will calculate locally",
                    season);
            }

            // A season the source answered short of the events the hub holds
            // is cut. The hub numbers a season sequentially, so the highest
            // episode number is the count the hub holds, and an answer below
            // it is short at any size. The source limit is the fallback when
            // no episode map arrives.
            var seasonIsShort = apiEpisodeMap is { Count: > 0 }
                ? events.Count < apiEpisodeMap.Values.Max()
                : events.Count == SeasonEventLimit;
            if (seasonIsShort)
            {
                result.PossiblyTruncatedSeasons.Add(season);
                _logger.LogWarning(
                    "[League Event Sync] Season {Season}: the data source answered with {Answered} events. The season may be missing events; a later sync may bring more.",
                    season, events.Count);
            }

            // Filter events by monitored teams if team-based filtering is enabled.
            // Finals and playoff rounds can bypass the filter when the league
            // opts in (MonitorFinals / MonitorPlayoffs) — users who follow one
            // team usually still want the championship game and/or postseason
            // regardless of who's playing.
            var originalEventCount = events.Count;
            // Cup competitions mark knockout rounds as bare stage sizes
            // ("32" = Round of 32) while their group games carry no round
            // at all. Which stage sizes really are knockout stages for this
            // season is decided by bracket arithmetic in
            // ComputeCupStageSizes (a Round of 32 is at most 16 games; MLB
            // series rounds 2..21 carry 90-270 games each and never fit).
            // Computed from the season's full pre-filter list and reused by
            // the cleanup predicates below so all sides classify
            // identically.
            var fullSeasonEvents = events.ToList();

            // Date and title signatures that more than one event of this
            // answer share, such as a doubleheader. The match with a stale
            // season skips them, because it cannot tell the games apart.
            var repeatedSignatures = fullSeasonEvents
                .GroupBy(e => BuildEventMatchSignature(e.EventDate, e.Title))
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var e in fullSeasonEvents) e.LeagueId = league.Id;
            SpecialEventClassifier.ApplySeasonFinalContext(fullSeasonEvents);
            var cupStageSizes = SpecialEventClassifier.ComputeCupStageSizes(events.Select(e => e.Round));
            var fullSeasonById = SpecialEventClassifier.IndexSourceEvents(fullSeasonEvents);
            bool MatchesTeamFilter(Event e) =>
                (e.HomeTeamExternalId != null && monitoredTeamIds.Contains(e.HomeTeamExternalId)) ||
                (e.AwayTeamExternalId != null && monitoredTeamIds.Contains(e.AwayTeamExternalId));
            // A category set to Off does not remove events. The sync keeps
            // them and does not monitor them, so only the team filter
            // decides which events the league holds.
            bool IsIncluded(Event e)
            {
                if (monitoredTeamIds.Count == 0) return true;
                var current = SpecialEventClassifier.ResolveSourceEvent(e, fullSeasonById);
                return SpecialEventClassifier.IsIncludedByTeamSelection(league, current.Round,
                    current.Title, MatchesTeamFilter(e), cupStageSizes, current.HasLaterSeasonFinal);
            }
            if (monitoredTeamIds.Any())
            {
                events = events.Where(e => IsIncluded(e) || league.KeepAllEvents).ToList();
                result.FilteredOutCount += originalEventCount - events.Count;

                _logger.LogInformation("[League Event Sync] Season {Season}: Filtered {Original} events to {Filtered} based on monitored teams{SpecialNote}",
                    season, originalEventCount, events.Count,
                    league.MonitorFinals || league.MonitorPlayoffs
                        ? $" (+ {(league.MonitorFinals ? "finals" : "")}{(league.MonitorFinals && league.MonitorPlayoffs ? "/" : "")}{(league.MonitorPlayoffs ? "playoffs" : "")} bypass)"
                        : "");
            }

            if (!events.Any())
            {
                _logger.LogInformation("[League Event Sync] Season {Season}: 0 events after filtering", season);
                // Don't continue - fall through to cleanup
            }

            // Per-season preload of the existence-lookup working set and the
            // team links, replacing one to two Events round-trips plus up to
            // two Teams round-trips per event — the N+1 the [Sync Metrics]
            // baseline put at ~2 DB commands per event. One Contains query
            // each; EF translates the id list as a single JSON parameter, so
            // the statement stays constant-size regardless of season size.
            // Rows come back tracked, so field updates inside ProcessEvent
            // persist on the per-season SaveChanges exactly as before.
            var apiIds = new HashSet<string>();
            foreach (var ev in events)
            {
                if (!string.IsNullOrEmpty(ev.ExternalId)) apiIds.Add(ev.ExternalId!);
                if (!string.IsNullOrEmpty(ev.TsdbId)) apiIds.Add(ev.TsdbId!);
            }
            var existingByExternalId = new Dictionary<string, Event>();
            if (apiIds.Count > 0)
            {
                var idList = apiIds.ToList();
                var existingRows = await _db.Events
                    .Where(e => e.ExternalId != null && idList.Contains(e.ExternalId!))
                    .ToListAsync();
                foreach (var row in existingRows)
                {
                    // TryAdd preserves FirstOrDefault's take-the-first
                    // behavior should duplicate ExternalId rows exist.
                    existingByExternalId.TryAdd(row.ExternalId!, row);
                }
            }

            // Local rows of this league keyed by their stored TheSportsDB id.
            // The hub can delete an event and make it again under a new short
            // id. The TheSportsDB id stays, so it finds the old row.
            var existingByTsdbId = new Dictionary<string, Event>(StringComparer.Ordinal);
            var apiTsdbIds = events.Where(ev => !string.IsNullOrEmpty(ev.TsdbId)).Select(ev => ev.TsdbId!).Distinct().ToList();
            if (apiTsdbIds.Count > 0)
            {
                // When several rows share the id, the row that holds files or
                // a choice the user made wins. The oldest row comes next.
                var tsdbRows = await _db.Events
                    .Include(e => e.Files)
                    .Where(e => e.LeagueId == league.Id && e.TsdbId != null && apiTsdbIds.Contains(e.TsdbId!))
                    .ToListAsync();
                foreach (var row in tsdbRows
                    .OrderByDescending(e => e.HasFile || e.Files.Count > 0)
                    .ThenByDescending(e => e.ManuallyMonitored)
                    .ThenBy(e => e.Id))
                {
                    existingByTsdbId.TryAdd(row.TsdbId!, row);
                }
            }

            var apiTeamIds = new HashSet<string>();
            foreach (var ev in events)
            {
                if (!string.IsNullOrEmpty(ev.HomeTeamExternalId)) apiTeamIds.Add(ev.HomeTeamExternalId!);
                if (!string.IsNullOrEmpty(ev.AwayTeamExternalId)) apiTeamIds.Add(ev.AwayTeamExternalId!);
            }
            var teamsByExternalId = new Dictionary<string, Team>();
            if (apiTeamIds.Count > 0)
            {
                var teamIdList = apiTeamIds.ToList();
                foreach (var team in await _db.Teams
                    .Where(t => t.ExternalId != null && teamIdList.Contains(t.ExternalId!))
                    .ToListAsync())
                {
                    teamsByExternalId.TryAdd(team.ExternalId!, team);
                }
            }

            // Preload the season's local events keyed by a date+title
            // signature. ProcessEvent uses this as a last-resort matcher: when
            // the upstream re-identifies an event (its short_id AND TheSportsDB
            // id both miss the local ExternalId — e.g. the hub flipped the
            // wire id but stopped emitting the TheSportsDB cross-reference),
            // pairing on date+title lets us update the existing row in place
            // instead of deleting it and inserting a fresh one. The delete +
            // recreate is what orphaned scheduled DVR recordings, which the
            // auto-scheduler then cancelled as "Event was deleted". Built once
            // per season; the rows come back tracked, so the same instances are
            // reused by existingByExternalId and the cleanup pass below.
            var localByDateTitle = new Dictionary<string, List<Event>>(StringComparer.Ordinal);
            var localSeasonRows = await _db.Events
                .Where(e => e.LeagueId == league.Id && e.Season == season && e.ExternalId != null)
                .ToListAsync();
            // Refresh retained rows even when the new filter excludes them.
            SpecialEventClassifier.ApplySeasonFinalContext(localSeasonRows, fullSeasonEvents);
            // Rows in seasons the hub no longer lists join the match. The hub
            // can rename a season and give its events new ids with no
            // TheSportsDB id. The date and title then find the old row, so it
            // moves in place and no second copy stays monitored.
            // They form a second map. The match uses it only when no row of
            // this season is a candidate, so it cannot make a match that
            // worked before ambiguous.
            var staleByDateTitle = new Dictionary<string, List<Event>>(StringComparer.Ordinal);
            if (fullHubSeasons != null && fullHubSeasons.Count > 0)
            {
                var listedSeasons = fullHubSeasons;
                var listedSet = new HashSet<string>(fullHubSeasons, StringComparer.OrdinalIgnoreCase);
                var seasonRowIds = localSeasonRows.Select(e => e.Id).ToHashSet();
                var staleRows = (await _db.Events
                        .Where(e => e.LeagueId == league.Id && e.Season != null && e.ExternalId != null &&
                            e.Season != season && !listedSeasons.Contains(e.Season!))
                        .ToListAsync())
                    .Where(e => !listedSet.Contains(e.Season!) && seasonRowIds.Add(e.Id));
                foreach (var stale in staleRows)
                {
                    var staleSig = BuildEventMatchSignature(stale.EventDate, stale.Title);
                    if (!staleByDateTitle.TryGetValue(staleSig, out var staleBucket))
                    {
                        staleBucket = new List<Event>();
                        staleByDateTitle[staleSig] = staleBucket;
                    }
                    staleBucket.Add(stale);
                }
            }
            foreach (var local in localSeasonRows)
            {
                var sig = BuildEventMatchSignature(local.EventDate, local.Title);
                if (!localByDateTitle.TryGetValue(sig, out var bucket))
                {
                    bucket = new List<Event>();
                    localByDateTitle[sig] = bucket;
                }
                bucket.Add(local);
            }
            // Tracks local rows already adopted by an API event this season so a
            // second unmatched API event can't claim the same row twice.
            var adoptedLocalEventIds = new HashSet<int>();

            // Process each event
            foreach (var apiEvent in events)
            {
                try
                {
                    await ProcessEventAsync(apiEvent, league, result, currentSeason, latestSeasonWithData, apiEpisodeMap,
                        existingByExternalId, teamsByExternalId, scheduledRecordingsByEventId,
                        localByDateTitle, apiIds, adoptedLocalEventIds, cupStageSizes, monitoredTeamIds,
                        existingByTsdbId, staleByDateTitle, repeatedSignatures);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[League Event Sync] Failed to process event: {EventTitle}",
                        apiEvent.Title);
                    result.FailedCount++;
                }
            }

            // Remove events that the API no longer returns (cancelled/deleted from schedule).
            //
            // Build the "do not delete" set from the full source response,
            // including events excluded by monitoring choices. Include the new
            // short_id (apiEvent.ExternalId) AND the TheSportsDB
            // cross-reference (apiEvent.TsdbId) for every returned
            // event. Legacy local rows whose ExternalId still holds
            // the TheSportsDB id from before the hub flip must be
            // recognised in this set or the cleanup pass below
            // hard-deletes them on every sync until they happen to
            // be processed by ProcessEvent's migration step.
            var apiExternalIds = new HashSet<string>();
            foreach (var ev in fullSeasonEvents)
            {
                if (!string.IsNullOrEmpty(ev.ExternalId))
                {
                    apiExternalIds.Add(ev.ExternalId);
                }
                if (!string.IsNullOrEmpty(ev.TsdbId))
                {
                    apiExternalIds.Add(ev.TsdbId);
                }
            }
            seenApiIds.UnionWith(apiExternalIds);

            // An event that failed to process is still in seenApiIds, so no
            // removal below can take its own row. But it can be a new id for
            // a local row that the date and title match would have taken.
            // That row then looks cancelled, so this season keeps its
            // orphans for this pass.
            if (result.FailedCount > seasonStartFailed)
            {
                processingFailedSeasons.Add(season);
            }

            // A short answer is not a complete season: the events the
            // answer left out can still be local. Record the season as
            // failed so the removal pass holds those rows until a sync
            // gets the whole season.
            //
            // An empty answer, or one with no ids, is not proof that the
            // season holds nothing either. The stale cleanup checks these
            // seasons again below.
            if (seasonIsShort)
            {
                failedSeasons.Add(season);
            }
            else if (originalEventCount > 0 && apiExternalIds.Count > 0)
            {
                completeSeasons.Add(season);
            }
            else
            {
                emptySeasons.Add(season);
            }

            // Safety guard. The cleanup pass below hard-deletes every
            // local event whose ExternalId isn't in apiExternalIds, so
            // an empty apiExternalIds set wipes the entire season for
            // the league. A missing upstream response is not proof that
            // every game was cancelled. Stop cleanup when the source has
            // no events or no usable identifiers.
            if (originalEventCount == 0)
            {
                _logger.LogWarning(
                    "[League Event Sync] Season {Season}: API returned no events at all; skipping cleanup so a transient upstream issue can't delete the local season",
                    season);
                continue;
            }
            if (apiExternalIds.Count == 0)
            {
                _logger.LogWarning(
                    "[League Event Sync] Season {Season}: source returned {OriginalCount} events without usable identifiers. Refusing to clean up local events",
                    season, originalEventCount);
                continue;
            }

            var allLocalSeasonEvents = await _db.Events
                .Include(e => e.Files)
                .Where(e => e.LeagueId == league.Id && e.Season == season && e.ExternalId != null)
                .ToListAsync();

            // The TsdbId entries in the do-not-delete set exist so a legacy
            // row (ExternalId still holding the TheSportsDB id from before
            // the hub flip) survives until ProcessEvent's migration step
            // adopts it. But when the MIGRATED twin already exists locally,
            // Step 1 matches the twin first and the legacy row can never be
            // adopted again - without the check below, the TsdbId protection
            // makes such fossils immortal duplicates that survive every deep
            // sync (observed in the field as pairs like 'Mexico City Grand
            // Prix Qualifying' + 'Mexico City Grand Prix - Qualifying'
            // sharing one episode number). Detect them: a local row whose
            // ExternalId equals some API event's TsdbId while a DIFFERENT
            // local row already carries that API event's short id.
            var apiShortIdByTsdbId = new Dictionary<string, string>();
            foreach (var ev in events)
            {
                if (!string.IsNullOrEmpty(ev.TsdbId) && !string.IsNullOrEmpty(ev.ExternalId))
                {
                    apiShortIdByTsdbId.TryAdd(ev.TsdbId!, ev.ExternalId!);
                }
            }
            var localRowsByExternalId = allLocalSeasonEvents
                .GroupBy(e => e.ExternalId!)
                .ToDictionary(g => g.Key, g => g.First());
            var fossilTwinByEventId = new Dictionary<int, Event>();
            foreach (var localEvent in allLocalSeasonEvents)
            {
                if (apiShortIdByTsdbId.TryGetValue(localEvent.ExternalId!, out var twinShortId) &&
                    twinShortId != localEvent.ExternalId &&
                    localRowsByExternalId.TryGetValue(twinShortId, out var twin) &&
                    twin.Id != localEvent.Id)
                {
                    fossilTwinByEventId[localEvent.Id] = twin;
                }
            }

            // When team filtering is active, only clean up events the filter
            // would have admitted — monitored-team games plus any special
            // events the league's finals/playoffs opt-ins let through. The
            // predicate must mirror the API-side filter above exactly, or
            // cleanup would either delete events the filter keeps or never
            // remove cancelled special events. Filtered in memory because the
            // special-event classification isn't expressible in SQL.
            //
            // KeepAllEvents has to be part of the gate for the same reason.
            // Without it the API side counted a whole season while the floor
            // below counted only the monitored teams' games, so a badly
            // truncated response for a KeepAll league cleared the floor and
            // took those games with it.
            var localEventsForSeason = monitoredTeamIds.Any() && !league.KeepAllEvents
                ? allLocalSeasonEvents.Where(IsIncluded)
                    .ToList()
                : allLocalSeasonEvents;

            var orphanedEvents = localEventsForSeason
                .Where(e => !apiExternalIds.Contains(e.ExternalId!) || fossilTwinByEventId.ContainsKey(e.Id))
                .ToList();

            // Second safety guard: if more than half the local season
            // looks orphaned, refuse to delete. Real cancellations
            // happen one or two events at a time; a wholesale "the API
            // doesn't know about half my season" is almost always a
            // sync regression on the upstream side, not legitimate
            // mass cancellation.
            //
            // Escape hatch: when the API clearly returned a healthy
            // response (>= HEALTHY_API_THRESHOLD events for this season),
            // we trust it as authoritative even when the orphan ratio is
            // high. The original guard couldn't distinguish "upstream
            // legitimately deduped" (sportarr-hub's May 2026 dedup pass
            // removed ~2,900 duplicate MLB rows in one go) from "upstream
            // is broken" (returned a sparse response). The threshold
            // catches the broken case (< 100 events = clearly not a
            // working MLB / NBA / NHL response) while letting the
            // legitimate-dedup case proceed.
            //
            // The floor is relative as well as absolute. A flat 100 events
            // reads as healthy for a 30 event league and for a 2,400 event
            // MLB season alike, so a badly truncated response for a big
            // league passed the check and took most of the season with it.
            // A quarter of the local season keeps the dedup case working,
            // because that pass still returned about half of what was held
            // locally.
            const int healthyApiThreshold = 100;
            var healthyApiFloor = Math.Max(healthyApiThreshold, localEventsForSeason.Count / 4);
            if (localEventsForSeason.Count > 0 &&
                orphanedEvents.Count > localEventsForSeason.Count / 2 &&
                orphanedEvents.Count >= 20 &&
                events.Count < healthyApiFloor)
            {
                _logger.LogWarning(
                    "[League Event Sync] Season {Season}: {Orphaned}/{Local} local events appear orphaned ({ApiCount} API ids returned only {EventCount} events, {Floor} needed). Refusing cleanup. The API response looks unhealthy, so investigate the upstream response before retrying.",
                    season, orphanedEvents.Count, localEventsForSeason.Count, apiExternalIds.Count, events.Count, healthyApiFloor);
                // A cut-short answer can leave out events that moved here
                // from another season. Treat it as a failed season.
                completeSeasons.Remove(season);
                emptySeasons.Remove(season);
                failedSeasons.Add(season);
                continue;
            }
            if (localEventsForSeason.Count > 0 &&
                orphanedEvents.Count > localEventsForSeason.Count / 2 &&
                orphanedEvents.Count >= 20)
            {
                _logger.LogInformation(
                    "[League Event Sync] Season {Season}: {Orphaned}/{Local} local events orphaned ({ApiCount} API ids returned {EventCount} events). API response is healthy (>= {Threshold} events), proceeding with cleanup -- treating upstream as authoritative.",
                    season, orphanedEvents.Count, localEventsForSeason.Count, apiExternalIds.Count, events.Count, healthyApiFloor);
            }

            var removedFossils = 0;
            if (orphanedEvents.Any())
            {
                // Safety net for the re-identification case the in-place
                // matcher (ProcessEvent Step 4) couldn't pair — e.g. the title
                // drifted as well as the id. Index this season's freshly
                // created rows (Id == 0 until the SaveChanges below assigns one,
                // so this is precisely "new this sync") by their date+title
                // signature. If an orphan that carries scheduled DVR recordings
                // matches a brand-new replacement, move the recordings onto the
                // replacement before deleting the orphan, so a re-identified
                // fixture never leaves the recording stranded for the
                // auto-scheduler to cancel as "Event was deleted".
                var replacementsBySignature = new Dictionary<string, Event>(StringComparer.Ordinal);
                foreach (var candidate in existingByExternalId.Values)
                {
                    if (candidate.Id != 0) continue; // only rows added this sync
                    var sig = BuildEventMatchSignature(candidate.EventDate, candidate.Title);
                    replacementsBySignature.TryAdd(sig, candidate);
                }

                foreach (var orphan in orphanedEvents)
                {
                    if (scheduledRecordingsByEventId.TryGetValue(orphan.Id, out var orphanRecordings) &&
                        orphanRecordings.Count > 0)
                    {
                        var sig = BuildEventMatchSignature(orphan.EventDate, orphan.Title);
                        if (replacementsBySignature.TryGetValue(sig, out var replacement))
                        {
                            foreach (var rec in orphanRecordings)
                            {
                                // Re-point via the navigation property; EF
                                // propagates the replacement's generated key to
                                // rec.EventId on SaveChanges (the replacement is
                                // a tracked, not-yet-persisted row).
                                rec.Event = replacement;

                                // Keep the recording window aligned to the
                                // replacement's time, preserving its duration.
                                if (rec.Status == DvrRecordingStatus.Scheduled &&
                                    rec.ScheduledStart != replacement.EventDate)
                                {
                                    if (rec.TimesPinned)
                                    {
                                        _logger.LogInformation(
                                            "[League Event Sync] Recording {RecordingId} keeps the times the user set",
                                            rec.Id);
                                    }
                                    else if (!TryRealignScheduledRecording(_db, rec, replacement.EventDate))
                                    {
                                        _logger.LogInformation(
                                            "[League Event Sync] Recording {RecordingId} changed during the sync; its times stay as they are",
                                            rec.Id);
                                    }
                                }
                            }
                            _logger.LogInformation(
                                "[League Event Sync] Re-linked {Count} scheduled recording(s) from re-identified event '{Title}' (S{Season}) to its replacement instead of orphaning them",
                                orphanRecordings.Count, orphan.Title, season);
                        }
                    }

                    // A duplicate-of-a-migrated-twin fossil may hold the
                    // user's imported file and other records. Hand them to
                    // the twin before the duplicate goes, so the library
                    // keeps tracking them under the surviving event. When
                    // the caller holds removals, the duplicate stays as it
                    // is.
                    if (allowRemovals && fossilTwinByEventId.TryGetValue(orphan.Id, out var fossilTwin))
                    {
                        var transferred = orphan.Files.Count;
                        if (!fossilTwin.HasFile && !fossilTwin.Files.Any())
                        {
                            await MoveEventRecordsAsync(orphan, fossilTwin, moveFiles: orphan.Files.Any());
                        }
                        else
                        {
                            // The twin has files. Give it only the parts it
                            // does not have. A part that both rows hold
                            // stays on the duplicate, so no file row is lost.
                            // The part number decides when it is set. The
                            // name decides only for a file with no number.
                            static string PartKey(EventFile f) => f.PartNumber is int number
                                ? $"n:{number}"
                                : $"name:{(f.PartName ?? string.Empty).ToLowerInvariant()}";
                            var twinParts = fossilTwin.Files.Select(PartKey).ToHashSet();
                            transferred = 0;
                            foreach (var file in orphan.Files.ToList())
                            {
                                if (!twinParts.Add(PartKey(file))) continue;
                                orphan.Files.Remove(file);
                                fossilTwin.Files.Add(file);
                                file.EventId = fossilTwin.Id;
                                transferred++;
                            }
                            if (orphan.Files.Any())
                            {
                                // The twin holds the event, so the duplicate
                                // stops searching. Its files stay. A choice
                                // the user made by hand to monitor it goes
                                // to the twin.
                                CarryManualMonitor(orphan, fossilTwin);
                                orphan.HasFile = true;
                                orphan.Monitored = false;
                                _logger.LogWarning(
                                    "[League Event Sync] Kept duplicate legacy event '{Title}' (S{Season}). Its twin '{TwinTitle}' already has {Count} of its part(s), so those files stay on the duplicate.",
                                    orphan.Title, season, fossilTwin.Title, orphan.Files.Count);
                                continue;
                            }
                            orphan.HasFile = false;
                            await MoveEventRecordsAsync(orphan, fossilTwin, moveFiles: false);
                        }
                        if (transferred > 0)
                        {
                            _logger.LogInformation(
                                "[League Event Sync] Transferred {Count} file(s) from duplicate legacy event '{Title}' (S{Season}) to its migrated twin '{TwinTitle}' before removing the duplicate",
                                transferred, orphan.Title, season, fossilTwin.Title);
                        }

                        // The twin in this season holds the event, so the
                        // duplicate can go now.
                        RemoveOrphanedEvent(orphan, season);
                        removedFossils++;
                    }
                    else if (fossilTwinByEventId.ContainsKey(orphan.Id))
                    {
                        continue;
                    }
                    else
                    {
                        // The hub can move an event to a season that this
                        // sync has not fetched yet. The removal waits until
                        // every season is done, then checks again.
                        pendingOrphans.Add((orphan.Id, season));
                    }
                }

                result.RemovedCount += removedFossils;
                _logger.LogInformation("[League Event Sync] Season {Season}: {Count} event(s) no longer in the API schedule, removed {Fossils} duplicate(s) now, the rest are checked after all seasons",
                    season, orphanedEvents.Count, removedFossils);
            }

            // SELF-HEAL for out-of-filter events. The team filter prevents
            // these rows from being CREATED, but rows can predate a narrowed
            // team selection, and the cup-shape misclassification (see
            // SeasonHasCupRoundShape) let non-team games sync in monitored.
            // The orphan cleanup above deliberately ignores out-of-filter
            // rows, so without this pass they stay monitored forever and RSS
            // keeps grabbing them. File-less rows are removed outright -
            // under a correct filter they would never have existed (rows
            // with an active queue item are left for the import to finish
            // and get picked up here on the next sync). Rows holding files
            // are kept but unmonitored, so they stop upgrade-grabbing and
            // the user decides what to do with the media.
            if (monitoredTeamIds.Any() && !league.KeepAllEvents)
            {
                var orphanedIds = orphanedEvents.Select(e => e.Id).ToHashSet();
                var outOfFilter = allLocalSeasonEvents
                    .Where(e => !orphanedIds.Contains(e.Id))
                    .Where(e => !IsIncluded(e))
                    .ToList();

                // SAFETY GUARD: a broken team-id mapping (the pre-short-id
                // failure mode MigrateLegacyExternalIdsAsync exists for)
                // makes the filter reject EVERY event. A working selection
                // always has its own team's games locally, so when not a
                // single event matches the team side of the filter, refuse
                // the cleanup rather than wipe the season.
                if (outOfFilter.Any() && !allLocalSeasonEvents.Any(MatchesTeamFilter))
                {
                    _logger.LogWarning("[League Event Sync] Season {Season}: every local event fails the monitored-team filter ({Count} candidates). This looks like a team id mismatch, not a real selection - skipping out-of-filter cleanup.",
                        season, outOfFilter.Count);
                    outOfFilter.Clear();
                }

                if (outOfFilter.Any())
                {
                    var outOfFilterIds = outOfFilter.Select(e => e.Id).ToList();
                    var queuedEventIds = (await _db.DownloadQueue
                            .Where(q => outOfFilterIds.Contains(q.EventId))
                            .Select(q => q.EventId)
                            .ToListAsync())
                        .ToHashSet();

                    // A recording is as good a reason to keep a row as a
                    // download in flight. The clean-up spares these too.
                    var scheduledEventIds = (await _db.DvrRecordings
                            .Where(r => r.EventId != null && outOfFilterIds.Contains(r.EventId.Value))
                            .Select(r => r.EventId!.Value)
                            .ToListAsync())
                        .ToHashSet();

                    var strayRemovedCount = 0;
                    var strayUnmonitoredCount = 0;
                    var strayKeptCount = 0;
                    foreach (var stray in outOfFilter)
                    {
                        // A person asked for this one. It sits outside the
                        // filter because that is what they asked for, so it
                        // stays. The claim outlives an automatic unmonitor,
                        // because switching a league off and on again must
                        // not quietly make a picked game deletable.
                        if (stray.ManuallyMonitored)
                        {
                            strayKeptCount++;
                            continue;
                        }

                        if (stray.HasFile || stray.Files.Any() || queuedEventIds.Contains(stray.Id) || scheduledEventIds.Contains(stray.Id))
                        {
                            if (stray.Monitored)
                            {
                                stray.Monitored = false;
                                strayUnmonitoredCount++;
                                _logger.LogDebug("[League Event Sync] Unmonitored out-of-filter event '{Title}' (S{Season}) - not a monitored team's game and no specials bypass applies",
                                    stray.Title, season);
                            }
                            continue;
                        }

                        // A caller that holds removals keeps the row.
                        if (!allowRemovals)
                        {
                            strayKeptCount++;
                            continue;
                        }

                        CaptureRemoval(stray);
                        _db.Events.Remove(stray);
                        strayRemovedCount++;
                        _logger.LogDebug("[League Event Sync] Removed out-of-filter event '{Title}' (S{Season}) - not a monitored team's game and no specials bypass applies",
                            stray.Title, season);
                    }

                    if (strayRemovedCount > 0 || strayUnmonitoredCount > 0 || strayKeptCount > 0)
                    {
                        result.RemovedCount += strayRemovedCount;
                        _logger.LogInformation("[League Event Sync] Season {Season}: Out-of-filter cleanup removed {Removed} file-less event(s), unmonitored {Unmonitored} with files/queue, and kept {Kept} monitored by hand - events outside the monitored team selection",
                            season, strayRemovedCount, strayUnmonitoredCount, strayKeptCount);
                    }
                }
            }

            // Save changes after each season (batch save)
            await _db.SaveChangesAsync();

            // Forget the season we just saved. Every entity from every earlier
            // season stayed tracked otherwise, so a thirty-season league held
            // thousands of them and DetectChanges walked the whole set on each
            // season's save, which made the sync slower the longer it ran.
            _db.ChangeTracker.Clear();

            await FlushStreamAsync();

            var seasonEventsProcessed = (result.NewCount + result.UpdatedCount) - seasonStartCount;
            var seasonRemovals = removedFossils;

            // Only recalculate episode numbers for:
            // 1. Current or future seasons (old seasons are finalized and won't change)
            // 2. Seasons where we actually added/updated/removed events
            // This prevents unnecessary API calls and processing for historical data
            var isCurrentOrFutureSeason = IsCurrentOrFutureSeason(season);
            var hadChanges = seasonEventsProcessed > 0 || seasonRemovals > 0;

            if (isCurrentOrFutureSeason || hadChanges)
            {
                _seasonsNeedingRenumber.Add((league.Id, season));
                _logger.LogDebug("[League Event Sync] Season {Season} marked for episode recalculation (current/future: {IsCurrent}, changes: {HasChanges})",
                    season, isCurrentOrFutureSeason, hadChanges);
            }
            else
            {
                _logger.LogDebug("[League Event Sync] Season {Season} skipped for episode recalculation (past season with no changes)",
                    season);
            }
            _logger.LogInformation("[League Event Sync] Season {Season}: {Count} events processed ({New} new, {Updated} updated)",
                season, seasonEventsProcessed, result.NewCount - seasonStartCount + result.UpdatedCount, result.UpdatedCount);
        }

        // REMOVAL PASS. A removal is safe only on data the sync really got.
        // A renamed season or a moved event looks gone until the sync
        // fetches the new season. The rules below keep every row that the
        // missing data could still explain.
        var hubSeasonSet = fullHubSeasons != null
            ? new HashSet<string>(fullHubSeasons, StringComparer.OrdinalIgnoreCase)
            : null;

        // A targeted sync with no orphans has nothing to check here, so it
        // does not load the league.
        var needLocalEvents = allowRemovals && (pendingOrphans.Count > 0 || hubSeasonSet != null);
        var localEventsByLeague = needLocalEvents
            ? await _db.Events
                .Include(e => e.Files)
                .Where(e => e.LeagueId == league.Id)
                .ToListAsync()
            : new List<Event>();
        var localSeasonNames = new HashSet<string>(
            localEventsByLeague.Where(e => !string.IsNullOrEmpty(e.Season)).Select(e => e.Season!),
            StringComparer.OrdinalIgnoreCase);
        var staleSeasonNames = hubSeasonSet == null
            ? new List<string>()
            : localSeasonNames.Where(s => !hubSeasonSet.Contains(s)).ToList();

        // A listed season that answered empty is suspect when local events
        // sit in it, or when its years overlap a stale season. It can then be
        // a renamed season that answered empty for a moment. An empty season
        // with neither, such as an old placeholder or a future season, is fine.
        var suspectSeasons = hubSeasonSet == null
            ? new List<string>()
            : emptySeasons
                .Where(s => hubSeasonSet.Contains(s) &&
                    (localSeasonNames.Contains(s) || staleSeasonNames.Any(t => SeasonsOverlap(s, t))))
                .ToList();

        // Only seasons the hub listed count when the list is known. The
        // extra future seasons the sync guesses often do not exist yet.
        var incompleteSeasons = failedSeasons
            .Where(s => hubSeasonSet == null || hubSeasonSet.Contains(s))
            .Concat(suspectSeasons)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // A season that failed holds back only the removals in the years it
        // covers. An event moved within the same years can be in it. When
        // the season list changed (stale seasons exist), a moved event can
        // be anywhere, so a failed season holds back every removal.
        var seasonListChanged = staleSeasonNames.Count > 0;
        bool HeldByIncompleteSeason(string? season) =>
            incompleteSeasons.Count > 0 &&
            (seasonListChanged || incompleteSeasons.Any(f => SeasonsOverlap(f, season)));

        if (incompleteSeasons.Count > 0)
        {
            _logger.LogWarning(
                "[League Event Sync] {League}: season(s) {Seasons} failed or answered empty in this sync. {Scope} No event is removed on data the sync did not get. The next sync tries again.",
                league.Name, string.Join(", ", incompleteSeasons),
                seasonListChanged
                    ? "The season list changed, so no events are removed this pass."
                    : "Events in seasons that overlap these years are kept.");
        }
        if (!allowRemovals)
        {
            _logger.LogWarning(
                "[League Event Sync] {League}: the season sync before this one did not finish. No events are removed this pass, because events the hub moved to a new season can still carry the old one.",
                league.Name);
        }

        // An event with files, a download in the queue or a DVR recording is
        // never removed on a guess. The sync asks the hub where the event is.
        var queuedLeagueEventIds = new HashSet<int>();
        var recordedEventIds = new HashSet<int>();
        var historyEventIds = new HashSet<int>();
        if (needLocalEvents)
        {
            // A league can hold more events than SQLite allows parameters. The subquery keeps the id list in the database.
            var leagueEventIds = _db.Events.Where(e => e.LeagueId == league.Id).Select(e => e.Id);
            // A download that is imported or failed, and a recording that is
            // done, failed or cancelled, do not protect a row. Grab history, a
            // blocklist entry and a choice the user made by hand do, because a
            // removal would lose them.
            var activeQueueStates = new[]
            {
                DownloadStatus.Queued, DownloadStatus.Downloading, DownloadStatus.Paused,
                DownloadStatus.Warning, DownloadStatus.Importing, DownloadStatus.ImportPending,
                // Completed waits for the import. ImportWarning holds a file the
                // user still has to decide on.
                DownloadStatus.Completed, DownloadStatus.ImportWarning,
            };
            var activeRecordingStates = new[]
            {
                DvrRecordingStatus.Scheduled, DvrRecordingStatus.Recording, DvrRecordingStatus.Importing,
            };
            queuedLeagueEventIds = (await _db.DownloadQueue
                    .Where(q => leagueEventIds.Contains(q.EventId) && activeQueueStates.Contains(q.Status))
                    .Select(q => q.EventId)
                    .ToListAsync())
                .ToHashSet();
            recordedEventIds = (await _db.DvrRecordings
                    .Where(r => r.EventId != null && leagueEventIds.Contains(r.EventId.Value) &&
                        activeRecordingStates.Contains(r.Status))
                    .Select(r => r.EventId!.Value)
                    .ToListAsync())
                .ToHashSet();
            historyEventIds = (await _db.GrabHistory
                    .Where(g => leagueEventIds.Contains(g.EventId))
                    .Select(g => g.EventId)
                    .ToListAsync())
                .ToHashSet();
            // A delayed grab is deleted with its event, so it protects the row.
            historyEventIds.UnionWith(await _db.PendingReleases
                .Where(p => leagueEventIds.Contains(p.EventId))
                .Select(p => p.EventId)
                .ToListAsync());
            historyEventIds.UnionWith(await _db.Blocklist
                .Where(b => b.EventId != null && leagueEventIds.Contains(b.EventId.Value))
                .Select(b => b.EventId!.Value)
                .ToListAsync());
        }
        bool IsProtected(Event e) =>
            e.HasFile || e.Files.Any() || e.ManuallyMonitored ||
            queuedLeagueEventIds.Contains(e.Id) || recordedEventIds.Contains(e.Id) ||
            historyEventIds.Contains(e.Id);

        var localById = localEventsByLeague.ToDictionary(e => e.Id);
        var lookupQueue = new List<Event>();
        var removedOrphans = 0;
        var keptOrphans = 0;

        // Events that left their season's schedule. The hub can move an event
        // to another season and keep its id. A later season then updates the
        // row in place and changes its season. Only the rows that still sit
        // in the old season, and that no fetched season returned, are left.
        if (allowRemovals)
        {
            var orphanSeasonById = new Dictionary<int, string>();
            foreach (var (eventId, orphanSeason) in pendingOrphans)
            {
                orphanSeasonById.TryAdd(eventId, orphanSeason);
            }

            foreach (var (eventId, orphanSeason) in orphanSeasonById)
            {
                if (!localById.TryGetValue(eventId, out var orphan))
                {
                    continue;
                }
                if (processingFailedSeasons.Contains(orphanSeason) ||
                    !string.Equals(orphan.Season, orphanSeason, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(orphan.ExternalId) && seenApiIds.Contains(orphan.ExternalId!)) ||
                    HeldByIncompleteSeason(orphanSeason))
                {
                    keptOrphans++;
                    continue;
                }

                // The hub can move an event to a season this sync did not
                // fetch, such as an older season on a daily refresh. A
                // targeted sync keeps the row and leaves the lookup to the
                // next walk, so the poller does not ask on every cycle.
                if (IsProtected(orphan))
                {
                    if (hubSeasonSet != null)
                    {
                        lookupQueue.Add(orphan);
                    }
                    else
                    {
                        keptOrphans++;
                    }
                    continue;
                }

                RemoveOrphanedEvent(orphan, orphanSeason);
                localById.Remove(orphan.Id);
                _seasonsNeedingRenumber.Add((league.Id, orphanSeason));
                removedOrphans++;
            }
            result.RemovedCount += removedOrphans;
        }

        // Stale-season cleanup: events tagged with a Season string the
        // API no longer lists. The per-season loop above only walks
        // seasons the hub lists now. So events from a season that the hub
        // merged away (for example a "1992-1993" copy that the hub merged
        // into "1992") stay in the database. Without this cleanup a daily
        // refresh never removes them, and the duplicate monitored rows can
        // grab the same release twice.
        //
        // The cleanup compares against `fullHubSeasons`, the full season
        // list. It does not use the local `seasons` list, because an
        // optimized refresh holds only current and future seasons there.
        // Every past season would then look stale.
        //
        // Every sync removes the stale events that have no files, no
        // download in the queue and no recording, unless a failed season
        // holds the pass back. A stale event that has one of these waits
        // for a sync that fetches every listed season. That sync asks the
        // hub where the event is, and moves the row or keeps it.
        //
        // A caller-supplied seasons list leaves `fullHubSeasons` null, so
        // the cleanup does not run. Without the full list, a season the
        // caller chose not to sync would look stale.
        var removedFromStaleSeasons = 0;
        var keptStale = 0;
        var isFullPass = false;
        if (allowRemovals && hubSeasonSet != null && hubSeasonSet.Count > 0)
        {
            var hubSeasons = hubSeasonSet;

            // An id that a fetched season returned is still live upstream,
            // even when the team filter kept the sync from moving the row.
            var staleEvents = localById.Values
                .Where(e => !string.IsNullOrEmpty(e.Season) && !hubSeasons.Contains(e.Season!))
                .Where(e => string.IsNullOrEmpty(e.ExternalId) || !seenApiIds.Contains(e.ExternalId!))
                .ToList();

            isFullPass = hubSeasons.All(s => completeSeasons.Contains(s) ||
                (emptySeasons.Contains(s) && !suspectSeasons.Contains(s, StringComparer.OrdinalIgnoreCase)));

            if (staleEvents.Any())
            {
                var staleSeasonCounts = staleEvents
                    .GroupBy(e => e.Season!)
                    .ToDictionary(g => g.Key, g => g.Count());

                // Halfway threshold guard: if the events tagged with
                // stale season strings outweigh more than half the
                // league's footprint, something is wrong upstream
                // (a corrupted season-list response) and a wholesale
                // delete would destroy real data. Bail with a
                // warning -- next refresh runs again and re-evaluates.
                if (localEventsByLeague.Count > 0 &&
                    staleEvents.Count > localEventsByLeague.Count / 2)
                {
                    _logger.LogWarning(
                        "[League Event Sync] Stale-season cleanup: {Stale}/{Total} local events sit under {SeasonCount} season(s) the API no longer returns. Refusing cleanup -- ratio is too high to trust. Investigate the upstream season list before retrying. Stale seasons: {Seasons}",
                        staleEvents.Count, localEventsByLeague.Count, staleSeasonCounts.Count,
                        string.Join(", ", staleSeasonCounts.Select(kv => $"{kv.Key}={kv.Value}")));
                }
                else
                {
                    foreach (var stale in staleEvents)
                    {
                        if (HeldByIncompleteSeason(stale.Season))
                        {
                            keptStale++;
                            continue;
                        }

                        if (IsProtected(stale))
                        {
                            if (isFullPass)
                            {
                                lookupQueue.Add(stale);
                            }
                            else
                            {
                                keptStale++;
                            }
                            continue;
                        }

                        // A season that covers this year or a later one can
                        // drop off the hub list for a moment while the hub
                        // makes it again. Its events stay. Only past seasons
                        // lose their stale events here.
                        if ((SeasonEndYear(stale.Season) ?? int.MaxValue) >= DateTime.UtcNow.Year)
                        {
                            keptStale++;
                            continue;
                        }

                        CaptureRemoval(stale);
                        _db.Events.Remove(stale);
                        localById.Remove(stale.Id);
                        removedFromStaleSeasons++;
                    }

                    result.RemovedCount += removedFromStaleSeasons;
                    _logger.LogInformation(
                        "[League Event Sync] Stale-season cleanup: removed {Count} event(s) and kept {Kept} across {SeasonCount} season(s) no longer in API: {Seasons}",
                        removedFromStaleSeasons, keptStale, staleSeasonCounts.Count,
                        string.Join(", ", staleSeasonCounts.Select(kv => $"{kv.Key}={kv.Value}")));
                }
            }
        }

        // Ask the hub about each protected event. The number of requests
        // has a cap. The window moves each day, so every event gets a turn.
        // The lookups stop at the first failed request. A 429 also stops the
        // sync after this pass is saved, so the caller can stop its requests.
        HttpRequestException? rateLimited = null;
        var movedProtected = 0;
        var keptProtected = 0;
        if (lookupQueue.Count > 0)
        {
            var ordered = lookupQueue.DistinctBy(e => e.Id).OrderBy(e => e.Id).ToList();
            // The offset moves each day and on each sync in this process,
            // so two walks on one day do not ask about the same events.
            var day = (int)(DateTime.UtcNow.Date - DateTime.UnixEpoch).TotalDays;
            var round = Interlocked.Increment(ref _lookupRound);
            var window = PickRotatingWindow(ordered, MaxStaleEventLookups, day + round);
            keptProtected += ordered.Count - window.Count;
            var stopped = false;
            var claimedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in window)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    stopped = true;
                }
                if (stopped || string.IsNullOrEmpty(row.ExternalId))
                {
                    keptProtected++;
                    continue;
                }
                var cacheKey = $"{league.ExternalId}|{row.ExternalId}";
                if (_emptyLookups.TryGetValue(cacheKey, out var askAgain) && askAgain > DateTime.UtcNow)
                {
                    keptProtected++;
                    continue;
                }

                (bool Answered, Event? Event) answer;
                try
                {
                    answer = await _sportarrApiClient.TryLookupEventAsync(row.ExternalId!, cancellationToken);

                    // The hub does not resolve a deleted short id. When it
                    // deletes an event and makes it again, only the
                    // TheSportsDB id leads to the new event.
                    if (answer.Answered && answer.Event == null &&
                        !string.IsNullOrEmpty(row.TsdbId) &&
                        !string.Equals(row.TsdbId, row.ExternalId, StringComparison.Ordinal))
                    {
                        answer = await _sportarrApiClient.TryLookupEventAsync(row.TsdbId!, cancellationToken);
                    }
                }
                catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                {
                    rateLimited = ex;
                    stopped = true;
                    keptProtected++;
                    continue;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The pass is saved below, then the cancel goes on.
                    stopped = true;
                    keptProtected++;
                    continue;
                }
                if (!answer.Answered)
                {
                    _logger.LogWarning(
                        "[League Event Sync] {League}: an event lookup failed, so the other lookups wait for a later sync",
                        league.Name);
                    stopped = true;
                    keptProtected++;
                    continue;
                }

                if (answer.Event == null)
                {
                    _emptyLookups[cacheKey] = DateTime.UtcNow + EmptyLookupTtl;
                }
                if (await PlaceProtectedEventAsync(row, answer.Event, league, hubSeasonSet, localById, claimedIds))
                {
                    movedProtected++;
                }
                else
                {
                    keptProtected++;
                }
            }
        }

        if (removedOrphans > 0 || keptOrphans > 0 || movedProtected > 0 || keptProtected > 0)
        {
            _logger.LogInformation(
                "[League Event Sync] {League}: removed {Removed} cancelled event(s), kept {Kept} that may still be live upstream, moved {Moved} and kept {KeptProtected} event(s) with files, downloads or recordings",
                league.Name, removedOrphans, keptOrphans, movedProtected, keptProtected);
        }
        result.UpdatedCount += movedProtected;
        await _db.SaveChangesAsync();
        await FlushStreamAsync();

        // Forget the league rows loaded for this pass. For a big league they
        // would slow every later save in this sync.
        _db.ChangeTracker.Clear();

        // A cancel during the lookups ends the sync here. The pass is saved.
        cancellationToken.ThrowIfCancellationRequested();

        // Update league's last sync timestamp. The per-season tracker clear
        // detached the league loaded at the top, so stamping that copy would
        // save nothing and the auto sync would treat the league as forever
        // stale and walk the whole schedule again on every pass.
        var stampedLeague = await _db.Leagues.FirstOrDefaultAsync(l => l.Id == league.Id);
        if (stampedLeague != null)
        {
            stampedLeague.LastUpdate = DateTime.UtcNow;
            league.LastUpdate = stampedLeague.LastUpdate;
        }
        await _db.SaveChangesAsync();
        await FlushStreamAsync();

        if (onProgress != null)
        {
            await onProgress(92, $"Renumbering + renaming files for {league.Name}...");
        }

        // Process all synced seasons - recalculate episode numbers and rename files to match current naming format
        // This ensures all files have correct episode numbers and follow the standard event format
        if (_seasonsNeedingRenumber.Any())
        {
            _logger.LogInformation("[League Event Sync] Processing {Count} seasons for episode number sync and file renaming",
                _seasonsNeedingRenumber.Count);

            int totalRenumbered = 0;
            int totalRenamed = 0;

            foreach (var (seasonLeagueId, seasonStr) in _seasonsNeedingRenumber)
            {
                try
                {
                    // Recalculate episode numbers from API (ensures DB matches Plex metadata)
                    var renumberedCount = await _fileRenameService.RecalculateEpisodeNumbersAsync(seasonLeagueId, seasonStr);
                    totalRenumbered += renumberedCount;

                    if (renumberedCount > 0)
                    {
                        _logger.LogInformation("[League Event Sync] Renumbered {Count} episodes in season {Season}",
                            renumberedCount, seasonStr);
                    }

                    // Rename only the files whose season or episode marker no
                    // longer matches, so a renumbered season keeps its files
                    // identifiable. A naming format change on its own is left
                    // to a manual rename, as in the other arrs. This used to
                    // enforce the whole format and rewrote every file in a
                    // library the moment its owner edited the format.
                    var renamedCount = await _fileRenameService.RenameAllFilesInSeasonAsync(seasonLeagueId, seasonStr, numberingOnly: true);
                    totalRenamed += renamedCount;

                    if (renamedCount > 0)
                    {
                        _logger.LogInformation("[League Event Sync] Renamed {Count} files in season {Season} to match naming format",
                            renamedCount, seasonStr);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[League Event Sync] Failed to renumber/rename season {Season}", seasonStr);
                }
            }

            if (totalRenumbered > 0 || totalRenamed > 0)
            {
                _logger.LogInformation("[League Event Sync] File sync complete: {Renumbered} episodes renumbered, {Renamed} files renamed",
                    totalRenumbered, totalRenamed);
            }

            // Clear the set for next sync
            _seasonsNeedingRenumber.Clear();
        }

        // Refresh per-season poster art from TheSportsDB's season archive so
        // each season can carry its own poster in media servers. One hub call
        // per league sync; best-effort - season art must never fail the sync.
        // After a 429 the poster request would only meet the rate limit.
        if (rateLimited == null)
        {
            await SyncSeasonPostersAsync(league, cancellationToken);
        }

        // Followed-athlete monitoring: after the season writes, force-monitor
        // any event in this league that a followed athlete appears on. Runs
        // as a post-pass rather than inside the per-event creation so new
        // bookings (a fighter added to a future card) get picked up on
        // every refresh, for existing rows as well as new ones. Best-effort:
        // athlete monitoring must never fail the sync.
        await ApplyFollowedAthleteMonitoringAsync(league, cancellationToken);

        // Kodi local metadata: refresh tvshow.nfo / poster / banner at the
        // league root. No-op when no Kodi metadata provider is enabled.
        // Best-effort like the season-poster/athlete passes above - a
        // metadata-write failure must never fail the sync.
        try
        {
            await _metadataWriterService.WriteLeagueMetadataAsync(league);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[League Event Sync] Failed to write local league metadata for '{League}'", league.Name);
        }

        result.Success = true;
        result.Message = $"Synced {result.NewCount} new events, updated {result.UpdatedCount} events, skipped {result.SkippedCount} duplicates";
        _logger.LogInformation("[League Event Sync] Completed: {Message}", result.Message);

        // The system notification. The scheduled sync passes discard the
        // result, so the note goes out from here, naming every season the
        // source answered short. A season that stays short is announced
        // once per TTL, not on every sync.
        var noticeNow = DateTime.UtcNow;
        var unannouncedSeasons = result.PossiblyTruncatedSeasons
            .Where(s => !_shortSeasonNotices.TryGetValue($"{league.Id}|{s}", out var announced) || announced <= noticeNow)
            .ToList();
        if (unannouncedSeasons.Count > 0)
        {
            try
            {
                var delivered = await _notificationService.SendNotificationAsync(
                    NotificationTrigger.OnHealthIssue,
                    $"Incomplete season: {league.Name}",
                    result.DescribePossiblyTruncatedSeasons()!,
                    new NotificationEventData
                    {
                        League = league.Name,
                        LeagueId = league.Id,
                        Sport = league.Sport,
                    },
                    league.Tags);
                // Remember only a delivered announcement, so a season
                // nobody was told about is announced again next sync.
                if (delivered)
                {
                    foreach (var s in result.PossiblyTruncatedSeasons)
                    {
                        _shortSeasonNotices[$"{league.Id}|{s}"] = noticeNow + ShortSeasonNoticeTtl;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[League Event Sync] Failed to send the short-season notification for '{League}'", league.Name);
            }
        }

        // Baseline/proof line. eventsProcessed is the work the per-event
        // loop actually touched; dbCommands divided by eventsProcessed is
        // the N+1 ratio we expect to collapse toward ~1-per-season.
        var eventsProcessed = result.NewCount + result.UpdatedCount + result.SkippedCount;
        _logger.LogInformation(
            "[Sync Metrics] league={LeagueName} seasons={Seasons} eventsProcessed={Events} removed={Removed} dbCommands={DbCommands} httpCalls={HttpCalls} elapsedMs={ElapsedMs}",
            league.Name, seasons?.Count ?? 0, eventsProcessed, result.RemovedCount,
            measure.DbCommands, measure.HttpCalls, measure.ElapsedMs);

        // Per-shape breakdown of the dbCommands total. Names the exact
        // queries (and how many times each ran) so the N+1 fix targets the
        // real offenders instead of the ones visible from reading the code.
        foreach (var shape in measure.CommandShapes.Take(10))
        {
            _logger.LogInformation("[Sync Metrics]   {Count}x {Sql}", shape.Value, shape.Key);
        }

        // The hub rate limited a lookup. The sync finished its own work, so
        // the caller now sees the 429 and can stop its hub requests. The
        // exception carries the result, so a caller can report the saved work.
        if (rateLimited != null)
        {
            throw new LeagueSyncRateLimitedException(result, rateLimited);
        }

        return result;
    }

    /// <summary>
    /// Upsert per-season poster art for a league from TheSportsDB's season
    /// archive. Best-effort: failures (including the proxy endpoint not being
    /// deployed yet) log a warning and leave existing rows untouched, so the
    /// metadata endpoints simply keep serving whatever art they already have.
    /// </summary>
    /// <summary>
    /// Force-monitor events a followed athlete appears on. The metadata API
    /// carries person-level participation for fighting sports, so the
    /// athlete's event list (by external id) is the authoritative "their
    /// fights" set. Only flips Monitored on, never off - unfollowing an
    /// athlete leaves their events monitored until the user says otherwise,
    /// matching how unfollowing a team behaves.
    /// </summary>
    private async Task ApplyFollowedAthleteMonitoringAsync(League league, CancellationToken cancellationToken)
    {
        try
        {
            var athletes = await _db.FollowedAthletes.ToListAsync(cancellationToken);
            if (!athletes.Any())
                return;

            var athleteEventIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var athlete in athletes)
            {
                var events = await _sportarrApiClient.GetPlayerEventsAsync(athlete.ExternalId);
                if (events == null)
                    continue;
                foreach (var e in events)
                {
                    if (!string.IsNullOrEmpty(e.ExternalId))
                        athleteEventIds.Add(e.ExternalId);
                }
            }

            if (!athleteEventIds.Any())
                return;

            var toMonitor = await _db.Events
                .Where(e => e.LeagueId == league.Id
                    && !e.Monitored
                    && e.ExternalId != null
                    && athleteEventIds.Contains(e.ExternalId))
                .ToListAsync(cancellationToken);

            if (!toMonitor.Any())
                return;

            // The facet rules (League.MonitoredFacets) do not apply here. This
            // is intentional. The user follows this athlete, so each event of
            // the athlete is monitored. This includes events that the league
            // rules exclude, for example a discipline the user did not pick.
            foreach (var e in toMonitor)
            {
                e.Monitored = true;
                e.ManuallyMonitored = true;
            }
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "[League Event Sync] Followed-athlete monitoring: monitored {Count} events in {League} for {Athletes} followed athletes",
                toMonitor.Count, league.Name, athletes.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[League Event Sync] Followed-athlete monitoring pass failed for {League}", league.Name);
        }
    }

    private async Task SyncSeasonPostersAsync(League league, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(league.ExternalId)) return;

        try
        {
            var posters = await _sportarrApiClient.GetSeasonPostersAsync(league.ExternalId);
            if (posters == null || posters.Count == 0) return;

            var incoming = posters
                .Where(p => !string.IsNullOrWhiteSpace(p.StrSeason) && !string.IsNullOrWhiteSpace(p.StrPoster))
                .GroupBy(p => p.StrSeason!.Trim())
                .ToDictionary(g => g.Key, g => g.First().StrPoster!);

            if (incoming.Count == 0) return;

            var existing = await _db.SeasonPosters
                .Where(sp => sp.LeagueId == league.Id)
                .ToListAsync(cancellationToken);
            var existingBySeason = existing
                .GroupBy(sp => sp.Season, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var added = 0;
            var updated = 0;
            foreach (var (season, posterUrl) in incoming)
            {
                if (existingBySeason.TryGetValue(season, out var row))
                {
                    if (row.PosterUrl != posterUrl)
                    {
                        row.PosterUrl = posterUrl;
                        updated++;
                    }
                    row.LastSyncedAt = DateTime.UtcNow;
                }
                else
                {
                    _db.SeasonPosters.Add(new SeasonPoster
                    {
                        LeagueId = league.Id,
                        Season = season,
                        PosterUrl = posterUrl,
                    });
                    added++;
                }
            }

            await _db.SaveChangesAsync(cancellationToken);

            if (added > 0 || updated > 0)
            {
                _logger.LogInformation(
                    "[League Event Sync] Season posters synced for {LeagueName}: {Added} added, {Updated} updated ({Total} seasons with art)",
                    league.Name, added, updated, incoming.Count);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[League Event Sync] Season poster sync failed for {LeagueName} - continuing without season art", league.Name);
        }
    }

    /// <summary>
    /// How long a league's metadata stays fresh before the auto-sync
    /// loop is allowed to re-pull it from upstream. League-level fields
    /// (alternate names, logos, description, website, formed year)
    /// change very rarely, so a once-a-week refresh is plenty and keeps
    /// the upstream API key budget healthy across hundreds of monitored
    /// leagues. force-refresh callers (the blue UI button + initial add)
    /// bypass this gate entirely.
    /// </summary>
    private static readonly TimeSpan _leagueMetadataTtl = TimeSpan.FromDays(7);

    /// <summary>
    /// Refresh a league's metadata fields from upstream when the cached
    /// snapshot is older than the TTL (or has never been refreshed).
    /// Mutates the entity in place and saves. Failure to refresh is
    /// <summary>
    /// One-shot ExternalId migration for the league and its teams.
    ///
    /// Sportarr-hub used to wire idLeague / idTeam / idEvent to
    /// TheSportsDB ids. As of the short_id-primary flip those fields
    /// now carry the hub's own short_ids (lg-XXXXXX / tm-XXXXXX /
    /// ev-XXXXXX) and the TheSportsDB id rides alongside in tsdbId.
    /// Renamer rows persisted before the flip still hold TheSportsDB
    /// ids in their ExternalId column, which means:
    ///   * GetLeagueTeamsAsync's response (keyed by short_id) doesn't
    ///     match local Team rows on the first sync after the flip,
    ///     so new event creation runs FirstOrDefault(t.ExternalId ==
    ///     apiHomeTeamExternalId) → null and HomeTeamId never gets
    ///     populated.
    ///   * monitoredTeamIds (built from local Team.ExternalId) never
    ///     intersects e.HomeTeamExternalId (built from the API
    ///     response), so the team filter rejects every event.
    ///
    /// This pass calls the league + team lookups once at the top of
    /// every league sync, finds local rows whose ExternalId matches
    /// the response's tsdbId, and rewrites them to the response's
    /// new short_id ExternalId. Idempotent — local rows already on
    /// short_ids skip silently.
    ///
    /// Network cost is one extra lookup-by-league + one list-teams
    /// call per sync. Both responses are server-cached upstream, so
    /// the steady-state overhead is small; the win is that one
    /// refresh fully migrates a league and the cost falls to zero
    /// afterwards.
    /// </summary>
    private async Task MigrateLegacyExternalIdsAsync(League league)
    {
        if (string.IsNullOrEmpty(league.ExternalId)) return;

        // 1) Migrate the League row itself.
        try
        {
            var apiLeague = await _sportarrApiClient.LookupLeagueAsync(league.ExternalId);
            if (apiLeague != null &&
                !string.IsNullOrEmpty(apiLeague.ExternalId) &&
                !string.IsNullOrEmpty(apiLeague.TsdbId) &&
                apiLeague.TsdbId == league.ExternalId &&
                apiLeague.ExternalId != league.ExternalId)
            {
                _logger.LogInformation(
                    "[League Event Sync] Migrating League ExternalId for '{Name}': {OldId} -> {NewId}",
                    league.Name, league.ExternalId, apiLeague.ExternalId);
                league.ExternalId = apiLeague.ExternalId;
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "[League Event Sync] Could not migrate League.ExternalId for {LeagueName}; continuing with current id",
                league.Name);
        }

        // 2) Migrate Team rows + the HomeTeamExternalId / AwayTeamExternalId
        //    columns on existing Event rows for this league. Teamless
        //    sports skip — no team rows to update.
        if (LeagueSportRules.IsTeamlessSport(league.Sport, league.Name, league.SportFormat)) return;

        List<Team>? apiTeams;
        try
        {
            apiTeams = await _sportarrApiClient.GetLeagueTeamsAsync(league.ExternalId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "[League Event Sync] Could not load teams for {LeagueName} during ExternalId migration; continuing",
                league.Name);
            return;
        }
        if (apiTeams == null || apiTeams.Count == 0) return;

        // Refresh upstream alias metadata on every sync. The hub grows
        // alternate names over time (localized national-team spellings,
        // bare scene names) and the release matcher reads them from the
        // local Team row, which was otherwise frozen at creation time:
        // without this, aliases added upstream never reach matching on
        // existing installs.
        var apiTeamsById = new Dictionary<string, Team>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in apiTeams)
        {
            if (!string.IsNullOrEmpty(t.ExternalId)) apiTeamsById[t.ExternalId!] = t;
            if (!string.IsNullOrEmpty(t.TsdbId)) apiTeamsById.TryAdd(t.TsdbId!, t);
        }
        var apiTeamIdList = apiTeamsById.Keys.ToList();
        var localTeamsForAliasRefresh = await _db.Teams
            .Where(t => t.ExternalId != null && apiTeamIdList.Contains(t.ExternalId))
            .ToListAsync();
        var aliasRefreshCount = 0;
        foreach (var localTeam in localTeamsForAliasRefresh)
        {
            if (!apiTeamsById.TryGetValue(localTeam.ExternalId!, out var apiTeam)) continue;
            if (!string.IsNullOrEmpty(apiTeam.AlternateName) &&
                !string.Equals(apiTeam.AlternateName, localTeam.AlternateName, StringComparison.Ordinal))
            {
                localTeam.AlternateName = apiTeam.AlternateName;
                aliasRefreshCount++;
            }
        }
        if (aliasRefreshCount > 0)
        {
            await _db.SaveChangesAsync();
            _logger.LogInformation(
                "[League Event Sync] Refreshed alternate names for {Count} team(s) in {LeagueName}",
                aliasRefreshCount, league.Name);
        }

        var tsdbToShort = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in apiTeams)
        {
            if (!string.IsNullOrEmpty(t.TsdbId) &&
                !string.IsNullOrEmpty(t.ExternalId) &&
                t.TsdbId != t.ExternalId)
            {
                tsdbToShort[t.TsdbId!] = t.ExternalId!;
            }
        }
        if (tsdbToShort.Count == 0) return;

        // EF Core only translates Contains() over a concrete List / array,
        // not over Dictionary.Keys, so project the keys to a List once and
        // reuse it for both the team and event queries.
        var tsdbKeys = tsdbToShort.Keys.ToList();

        // Update local Team rows whose ExternalId still holds a TheSportsDB id.
        var teamsToMigrate = await _db.Teams
            .Where(t => t.ExternalId != null && tsdbKeys.Contains(t.ExternalId))
            .ToListAsync();
        foreach (var team in teamsToMigrate)
        {
            var newId = tsdbToShort[team.ExternalId!];
            _logger.LogInformation(
                "[League Event Sync] Migrating Team ExternalId for '{Name}': {OldId} -> {NewId}",
                team.Name, team.ExternalId, newId);
            team.ExternalId = newId;
        }

        // Update Event rows' HomeTeamExternalId / AwayTeamExternalId for
        // this league. Without this, a legacy event row continues to
        // carry the TheSportsDB team id and the per-event team filter
        // mismatches even after the Team row itself is migrated.
        var eventsToMigrate = await _db.Events
            .Where(e => e.LeagueId == league.Id &&
                ((e.HomeTeamExternalId != null && tsdbKeys.Contains(e.HomeTeamExternalId)) ||
                 (e.AwayTeamExternalId != null && tsdbKeys.Contains(e.AwayTeamExternalId))))
            .ToListAsync();
        foreach (var evt in eventsToMigrate)
        {
            if (evt.HomeTeamExternalId != null && tsdbToShort.TryGetValue(evt.HomeTeamExternalId, out var newHome))
            {
                evt.HomeTeamExternalId = newHome;
            }
            if (evt.AwayTeamExternalId != null && tsdbToShort.TryGetValue(evt.AwayTeamExternalId, out var newAway))
            {
                evt.AwayTeamExternalId = newAway;
            }
        }

        if (teamsToMigrate.Count > 0 || eventsToMigrate.Count > 0)
        {
            await _db.SaveChangesAsync();
            _logger.LogInformation(
                "[League Event Sync] Migrated {TeamCount} Team rows and {EventCount} Event rows from TheSportsDB ids to hub short_ids in '{LeagueName}'",
                teamsToMigrate.Count, eventsToMigrate.Count, league.Name);
        }
    }

    /// <summary>
    /// logged at Warning but never breaks event sync — the caller
    /// continues with whatever metadata it already has.
    /// </summary>
    private async Task RefreshLeagueMetadataIfStaleAsync(League league, bool forceRefresh)
    {
        if (string.IsNullOrEmpty(league.ExternalId)) return;

        // The TTL gate that used to short-circuit this method when
        // MetadataLastSyncedAt was within the past 7 days has been
        // removed. The hub is the authoritative cache and its image
        // URLs carry a `?v={generation}-{hash}` query string that
        // changes whenever the underlying bytes change, so asking the
        // hub on every sync is cheap: when nothing has changed the
        // local LogoUrl / BannerUrl / PosterUrl / etc. are overwritten
        // with the same string they already held and the browser
        // continues to use its cached image. When something has
        // changed (a new primary image was set on the hub, an upload
        // landed, an admin replaced the artwork) the URL is different,
        // sportarr writes the new URL, and the browser refetches on
        // its own. Running the lookup unconditionally keeps logos,
        // badges, posters, and descriptions in sync with the hub on
        // exactly the same cadence as events and seasons -- the user-
        // facing refresh button (and the background auto-sync) now
        // updates artwork like everything else, without needing a
        // "force refresh" toggle.
        //
        // MetadataLastSyncedAt is still written below so the field
        // remains queryable for "when did we last hear from upstream"
        // diagnostics, just not consulted as a gate.
        var lastSync = league.MetadataLastSyncedAt;

        try
        {
            _logger.LogInformation(
                "[League Event Sync] Refreshing metadata from upstream for {LeagueName} (lastSync: {LastSync}, forceRefresh: {Force})",
                league.Name, lastSync?.ToString("u") ?? "never", forceRefresh);

            var fullDetails = await _sportarrApiClient.LookupLeagueAsync(league.ExternalId);
            if (fullDetails == null)
            {
                _logger.LogWarning(
                    "[League Event Sync] Upstream lookup returned null for {LeagueName} (id: {ExternalId})",
                    league.Name, league.ExternalId);
                return;
            }

            // Copy fields that come from upstream — never overwrite with
            // empty / null. AlternateName / LogoUrl / etc. land here
            // when upstream surfaces a value the existing row was
            // missing (the most common case for legacy leagues added
            // before the new bindings landed).
            // The name follows the source too. A competition can be renamed
            // (V8 Supercars became Supercars in 2016) and the old name is then
            // in no release, so a search built from it finds nothing. The
            // league folder is built from this name, so the files already
            // imported stay where they are and stay linked, and Library >
            // rename moves them when the user wants that.
            if (!string.IsNullOrEmpty(fullDetails.Name) &&
                !string.Equals(fullDetails.Name, league.Name, StringComparison.Ordinal))
            {
                _logger.LogInformation(
                    "[League Event Sync] {Old} is now called {New} upstream. Searches use the new name; files already imported keep their folder until a rename.",
                    league.Name, fullDetails.Name);
                league.Name = fullDetails.Name;
            }
            league.SportFormat = LeagueSportRules.NormalizeSportFormat(fullDetails.SportFormat) ?? league.SportFormat;
            // Names the user added in league settings stay. Upstream's list
            // comes first and any extra names the row already had are kept
            // after it, so an alias like "Формула 1" survives a refresh.
            league.AlternateName = MergeAlternateNames(fullDetails.AlternateName, league.AlternateName);
            if (!string.IsNullOrEmpty(fullDetails.LogoUrl))       league.LogoUrl = fullDetails.LogoUrl;
            if (!string.IsNullOrEmpty(fullDetails.BannerUrl))     league.BannerUrl = fullDetails.BannerUrl;
            if (!string.IsNullOrEmpty(fullDetails.PosterUrl))     league.PosterUrl = fullDetails.PosterUrl;
            if (!string.IsNullOrEmpty(fullDetails.Description))   league.Description = fullDetails.Description;
            if (!string.IsNullOrEmpty(fullDetails.Website))       league.Website = fullDetails.Website;
            if (!string.IsNullOrEmpty(fullDetails.FormedYear))    league.FormedYear = fullDetails.FormedYear;
            if (!string.IsNullOrEmpty(fullDetails.Country))       league.Country = fullDetails.Country;

            league.MetadataLastSyncedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            _logger.LogInformation(
                "[League Event Sync] Metadata refreshed for {LeagueName} - AlternateName: {HasAlt}, Logo: {HasLogo}",
                league.Name,
                !string.IsNullOrEmpty(league.AlternateName),
                !string.IsNullOrEmpty(league.LogoUrl));
        }
        catch (Exception ex)
        {
            // Never let metadata refresh take down the event sync. Log
            // and continue — the event-sync path is the more important
            // half of this loop.
            _logger.LogWarning(ex,
                "[League Event Sync] Metadata refresh failed for {LeagueName}: {Message}",
                league.Name, ex.Message);
        }
    }

    /// <summary>
    /// Combine upstream's alternate league names with the ones already on the
    /// row. Upstream's text is kept as it is, and every existing name it does
    /// not list (compared without case) is added after it. With no upstream
    /// value the existing names are left alone. Separators match the ones
    /// release matching splits on.
    /// </summary>
    internal static string? MergeAlternateNames(string? upstream, string? existing)
    {
        if (string.IsNullOrWhiteSpace(upstream)) return existing;
        var separators = new[] { ',', '|', '/' };
        var options = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
        var known = new HashSet<string>(upstream.Split(separators, options), StringComparer.OrdinalIgnoreCase);
        var kept = string.IsNullOrWhiteSpace(existing)
            ? new List<string>()
            : existing.Split(separators, options).Where(name => known.Add(name)).ToList();
        return kept.Count == 0 ? upstream : upstream + ", " + string.Join(", ", kept);
    }

    /// <summary>
    /// Move a scheduled recording to new start and end times. The extension
    /// baseline moves by the same amount as the end, so a time change does
    /// not count as an extension. The write runs only when the row still
    /// holds the times that were read, so it cannot undo an extension that
    /// came in the meantime. Returns false when the row changed. The tracked
    /// row gets the new times as saved values, so a later save does not
    /// write them again.
    /// </summary>
    internal static bool TryMoveScheduledRecording(SportarrDbContext db, DvrRecording rec, DateTime newStart, DateTime newEnd)
    {
        var oldStart = rec.ScheduledStart;
        var oldEnd = rec.ScheduledEnd;
        var endDrift = newEnd - oldEnd;
        var newOriginal = rec.OriginalScheduledEnd + endDrift;
        // The TimesPinned guard lets a hand edit that lands during the pass win.
        var changed = db.DvrRecordings
            .Where(r => r.Id == rec.Id && r.Status == DvrRecordingStatus.Scheduled &&
                        r.ScheduledStart == oldStart && r.ScheduledEnd == oldEnd && !r.TimesPinned)
            .ExecuteUpdate(setters => setters
                .SetProperty(r => r.ScheduledStart, newStart)
                .SetProperty(r => r.ScheduledEnd, newEnd)
                .SetProperty(r => r.OriginalScheduledEnd, newOriginal));
        if (changed != 1)
            return false;

        var entry = db.Entry(rec);
        SetSaved(entry.Property(r => r.ScheduledStart), newStart);
        SetSaved(entry.Property(r => r.ScheduledEnd), newEnd);
        SetSaved(entry.Property(r => r.OriginalScheduledEnd), newOriginal);
        return true;

        static void SetSaved<T>(Microsoft.EntityFrameworkCore.ChangeTracking.PropertyEntry<DvrRecording, T> property, T value)
        {
            property.CurrentValue = value;
            property.OriginalValue = value;
            property.IsModified = false;
        }
    }

    /// <summary>
    /// Move a scheduled recording to a new start and keep its length.
    /// </summary>
    internal static bool TryRealignScheduledRecording(SportarrDbContext db, DvrRecording rec, DateTime newStart)
        => TryMoveScheduledRecording(db, rec, newStart, rec.ScheduledEnd + (newStart - rec.ScheduledStart));

    /// <summary>
    /// Whether the guide lists the event on this recording's channel. The
    /// recording row does not carry its channel, so it is loaded fresh.
    /// </summary>
    private async Task<bool> GuideListsEventAsync(DvrRecording rec, Event evt)
    {
        var channel = await _db.IptvChannels
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == rec.ChannelId);
        if (channel == null)
        {
            return false;
        }
        return await _epgSchedulingService.FindMatchingEpgProgramAsync(evt, channel) != null;
    }

    internal static (bool Changed, bool DateChanged) ApplyBroadcastDate(Event existingEvent, Event apiEvent)
    {
        if (!apiEvent.BroadcastDate.HasValue)
            return (false, false);

        var dateChanged = existingEvent.BroadcastDate != apiEvent.BroadcastDate;
        if (dateChanged)
        {
            existingEvent.BroadcastDate = apiEvent.BroadcastDate;
            existingEvent.BroadcastDateVerified = !apiEvent.BroadcastDateIsFallback;
            return (true, true);
        }

        if (!apiEvent.BroadcastDateIsFallback && !existingEvent.BroadcastDateVerified)
        {
            existingEvent.BroadcastDateVerified = true;
            return (true, false);
        }

        return (false, false);
    }

    /// <summary>
    /// Process a single event from Sportarr API API
    /// </summary>
    /// <param name="apiEpisodeMap">Episode numbers from sportarr.net API (ExternalId -> EpisodeNumber). If null, falls back to local calculation.</param>
    private async Task ProcessEventAsync(Event apiEvent, League league, LeagueEventSyncResult result, string currentSeason, string latestSeasonWithData,
        Dictionary<string, int>? apiEpisodeMap,
        Dictionary<string, Event> existingByExternalId,
        Dictionary<string, Team> teamsByExternalId,
        Dictionary<int, List<DvrRecording>> scheduledRecordingsByEventId,
        Dictionary<string, List<Event>> localByDateTitle,
        HashSet<string> apiIds,
        HashSet<int> adoptedLocalEventIds,
        IReadOnlySet<int> cupStageSizes,
        HashSet<string> monitoredTeamIds,
        Dictionary<string, Event>? existingByTsdbId = null,
        Dictionary<string, List<Event>>? staleByDateTitle = null,
        HashSet<string>? repeatedSignatures = null)
    {
        // Two-pass match against the preloaded existence dictionary (one
        // bulk query per season replaces the former one-to-two DB
        // round-trips per event).
        //
        // Hub flipped its wire-primary identifier from the TheSportsDB
        // external id to its own short_id (ev-XXXXXX) in May 2026.
        // Fresh syncs land with apiEvent.ExternalId = short_id, and
        // newly-created local rows persist that short_id as ExternalId.
        // Legacy rows synced before the flip still carry the
        // TheSportsDB id in their ExternalId column.
        //
        // Step 1: look up by short_id. New + already-migrated rows
        //         match here on the first attempt.
        // Step 2: if no match AND the response carries a tsdbId
        //         auxiliary field, retry against that. Catches legacy
        //         rows mid-migration.
        // Step 3: when the fallback match succeeds, rewrite the local
        //         ExternalId to the short_id so the next sync matches
        //         on the primary path directly. One-time per row.
        Event? existingEvent = null;
        if (!string.IsNullOrEmpty(apiEvent.ExternalId))
        {
            existingByExternalId.TryGetValue(apiEvent.ExternalId!, out existingEvent);
        }

        if (existingEvent == null && !string.IsNullOrEmpty(apiEvent.TsdbId))
        {
            existingByExternalId.TryGetValue(apiEvent.TsdbId!, out existingEvent);

            if (existingEvent != null && !string.IsNullOrEmpty(apiEvent.ExternalId))
            {
                _logger.LogInformation(
                    "[League Event Sync] Migrating event ExternalId from TheSportsDB id {OldId} to hub short_id {NewId} ('{Title}')",
                    apiEvent.TsdbId, apiEvent.ExternalId, apiEvent.Title);
                existingEvent.ExternalId = apiEvent.ExternalId;
                existingByExternalId.TryAdd(apiEvent.ExternalId!, existingEvent);
            }
        }

        // Step 3b: match the stored TheSportsDB id of a local row. The hub
        // can delete an event and make it again with a new short id and a
        // changed title or day. Its TheSportsDB id stays the same. The row
        // must not belong to another event in this response.
        if (existingEvent == null && existingByTsdbId != null && !string.IsNullOrEmpty(apiEvent.TsdbId) &&
            existingByTsdbId.TryGetValue(apiEvent.TsdbId!, out var byTsdb) &&
            (string.IsNullOrEmpty(byTsdb.ExternalId) || !apiIds.Contains(byTsdb.ExternalId!)) &&
            !adoptedLocalEventIds.Contains(byTsdb.Id))
        {
            existingEvent = byTsdb;
            adoptedLocalEventIds.Add(byTsdb.Id);
            _logger.LogInformation(
                "[League Event Sync] Matched event by its TheSportsDB id {TsdbId}: local row {LocalId} (old id {OldId}) takes hub id {NewId} ('{Title}')",
                apiEvent.TsdbId, byTsdb.Id, byTsdb.ExternalId, apiEvent.ExternalId, apiEvent.Title);
            if (!string.IsNullOrEmpty(apiEvent.ExternalId))
            {
                byTsdb.ExternalId = apiEvent.ExternalId;
                existingByExternalId.TryAdd(apiEvent.ExternalId!, byTsdb);
            }
        }

        // Step 4 (last resort): neither the short_id nor the TheSportsDB id
        // paired. Before treating this as a brand-new event, try to pair it
        // with an existing local row by date + title. This rescues events the
        // upstream re-identified without supplying a TheSportsDB cross-reference
        // (the case Step 2 can't catch): without it the unmatched local row is
        // deleted by the cleanup pass and any scheduled DVR recording pinned to
        // it is orphaned, which the auto-scheduler then cancels as "Event was
        // deleted". We only adopt a row that ISN'T claimed by some other event
        // in this same response — its ExternalId must be absent from apiIds —
        // so we rescue a would-be orphan rather than steal a row another event
        // owns. Ambiguous matches (more than one adoptable candidate, e.g. a
        // doubleheader) are skipped so we never guess.
        if (existingEvent == null && (localByDateTitle.Count > 0 || staleByDateTitle?.Count > 0))
        {
            var signature = BuildEventMatchSignature(apiEvent.EventDate, apiEvent.Title);
            List<Event> Adoptable(Dictionary<string, List<Event>>? map) =>
                map != null && map.TryGetValue(signature, out var found)
                    ? found
                        .Where(c => !adoptedLocalEventIds.Contains(c.Id))
                        .Where(c => string.IsNullOrEmpty(c.ExternalId) || !apiIds.Contains(c.ExternalId!))
                        .ToList()
                    : new List<Event>();

            // Rows of this season come first. Rows of a season the hub no
            // longer lists count only when this season has no candidate.
            // The stale map is not used when this answer holds more than one
            // event with the signature, or when a row of this season with
            // the signature belongs to a live event of this answer. A second
            // game on the same day must not take the first game's old copy.
            var adoptable = Adoptable(localByDateTitle);
            var signatureIsLive = localByDateTitle.TryGetValue(signature, out var seasonRows) &&
                seasonRows.Any(r => !string.IsNullOrEmpty(r.ExternalId) && apiIds.Contains(r.ExternalId!));
            if (adoptable.Count == 0 && !signatureIsLive &&
                (repeatedSignatures == null || !repeatedSignatures.Contains(signature)))
            {
                adoptable = Adoptable(staleByDateTitle);
            }

            if (adoptable.Count == 1)
            {
                existingEvent = adoptable[0];
                adoptedLocalEventIds.Add(existingEvent.Id);
                _logger.LogInformation(
                    "[League Event Sync] Re-identified event by date+title: local row {LocalId} (old id {OldId}) adopted as hub id {NewId} ('{Title}'), so its DVR links stay",
                    existingEvent.Id, existingEvent.ExternalId, apiEvent.ExternalId, apiEvent.Title);

                if (!string.IsNullOrEmpty(apiEvent.ExternalId))
                {
                    existingEvent.ExternalId = apiEvent.ExternalId;
                    existingByExternalId.TryAdd(apiEvent.ExternalId!, existingEvent);
                }
            }
            else if (adoptable.Count > 1)
            {
                _logger.LogDebug(
                    "[League Event Sync] Skipped date+title rescue for '{Title}' on {Date:yyyy-MM-dd}: {Count} ambiguous local candidates",
                    apiEvent.Title, apiEvent.EventDate, adoptable.Count);
            }
        }

        if (existingEvent != null)
        {
            // Event already exists - update important fields
            _logger.LogDebug("[League Event Sync] Event already exists: {EventTitle}", apiEvent.Title);

            // Update key fields that may have changed
            bool needsUpdate = false;
            bool dateChanged = false;
            bool titleChanged = false;
            bool episodeNumberChanged = false;

            // Event Date and Time (CRITICAL: triggers episode renumbering if changed)
            // Compare full DateTime (not just .Date) so time-of-day updates are detected.
            // Sportarr API may initially return null strTimestamp (date-only fallback at midnight),
            // then later populate strTimestamp with the actual event time (e.g., 03:50 UTC).
            // Without comparing time, same-day events (Q1, Q2, Sprint) keep midnight timestamps
            // and fall back to ExternalId ordering, which doesn't match chronological order.
            if (existingEvent.EventDate != apiEvent.EventDate)
            {
                _logger.LogInformation("[League Event Sync] Event date/time changed for '{EventTitle}': {OldDate} → {NewDate}",
                    apiEvent.Title,
                    existingEvent.EventDate.ToString("yyyy-MM-dd HH:mm:ss"),
                    apiEvent.EventDate.ToString("yyyy-MM-dd HH:mm:ss"));
                existingEvent.EventDate = apiEvent.EventDate;
                dateChanged = true;
                needsUpdate = true;

                // Mark this season for episode renumbering
                if (!string.IsNullOrEmpty(apiEvent.Season))
                {
                    _seasonsNeedingRenumber.Add((league.Id, apiEvent.Season));
                }
            }

            // Realign any not-yet-started recording to the current event
            // time, regardless of whether this sync was the one that
            // changed the time. The invariant is ScheduledStart ==
            // EventDate; we check on every sync so a recording that
            // drifted in a previous build (e.g. an earlier sync corrected
            // EventDate but didn't update the recording row) gets
            // repaired the next time the league refreshes. The shift
            // preserves the original duration (ScheduledEnd - ScheduledStart)
            // and the user's PrePadding / PostPadding exactly. Only rows
            // in Scheduled status are touched, never live or historical.
            var scheduledRecordings = scheduledRecordingsByEventId.TryGetValue(existingEvent.Id, out var recs)
                ? recs
                : new List<DvrRecording>();
            foreach (var rec in scheduledRecordings)
            {
                if (rec.ScheduledStart == existingEvent.EventDate)
                {
                    continue;
                }
                if (rec.TimesPinned)
                {
                    _logger.LogInformation(
                        "[League Event Sync] Recording {RecordingId} keeps the times the user set",
                        rec.Id);
                    continue;
                }
                // The guide is evidence: a recording that follows it keeps
                // its times when the event time did not change in this sync.
                if (!dateChanged && await GuideListsEventAsync(rec, existingEvent))
                {
                    _logger.LogInformation(
                        "[League Event Sync] Recording {RecordingId} follows the guide; its times stay",
                        rec.Id);
                    continue;
                }
                var drift = existingEvent.EventDate - rec.ScheduledStart;
                if (!TryRealignScheduledRecording(_db, rec, existingEvent.EventDate))
                {
                    _logger.LogInformation(
                        "[League Event Sync] Recording {RecordingId} changed during the sync; its times stay as they are",
                        rec.Id);
                    continue;
                }
                _logger.LogInformation(
                    "[League Event Sync] Realigned scheduled recording {RecordingId} for '{EventTitle}' to event time (drift was {Drift})",
                    rec.Id, apiEvent.Title, drift);
            }

            // Broadcast date (separate from EventDate UTC). Backfills existing
            // events that pre-date this column and keeps it current on re-sync.
            // A BroadcastDate change means an admin retuned the league's
            // broadcast_timezone (the renamer hits whatever the metadata API
            // emits — sportarr-hub recomputes broadcast_date via DB trigger
            // when leagues.broadcast_timezone changes). Flag the season for
            // renumber + rename so existing files pick up the new branding
            // calendar date in their filename.
            // An equal API date can still upgrade provenance.
            // A legacy UTC fallback can match the API date.
            var oldBroadcastDate = existingEvent.BroadcastDate;
            var broadcastDateUpdate = ApplyBroadcastDate(existingEvent, apiEvent);
            if (broadcastDateUpdate.Changed)
            {
                needsUpdate = true;

                if (broadcastDateUpdate.DateChanged)
                {
                    _logger.LogInformation("[League Event Sync] Broadcast date changed for '{EventTitle}': {OldDate} → {NewDate}",
                        apiEvent.Title,
                        oldBroadcastDate?.ToString("yyyy-MM-dd") ?? "null",
                        existingEvent.BroadcastDate?.ToString("yyyy-MM-dd") ?? "null");
                    dateChanged = true;

                    if (!string.IsNullOrEmpty(apiEvent.Season))
                    {
                        _seasonsNeedingRenumber.Add((league.Id, apiEvent.Season));
                    }
                }
                else
                {
                    _logger.LogInformation(
                        "[League Event Sync] Verified broadcast date for '{EventTitle}': {Date}",
                        apiEvent.Title,
                        existingEvent.BroadcastDate?.ToString("yyyy-MM-dd") ?? "null");
                }
            }

            // TheSportsDB cross-reference (webhook payloads carry it)
            if (!string.IsNullOrEmpty(apiEvent.TsdbId) && existingEvent.TsdbId != apiEvent.TsdbId)
            {
                existingEvent.TsdbId = apiEvent.TsdbId;
                needsUpdate = true;
            }

            var wasOffCategory = SpecialEventClassifier.IsDisabledSpecial(league, existingEvent, cupStageSizes);

            // Event Title (triggers file rename if changed)
            if (existingEvent.Title != apiEvent.Title)
            {
                _logger.LogInformation("[League Event Sync] Event title changed: '{OldTitle}' → '{NewTitle}'",
                    existingEvent.Title, apiEvent.Title);
                existingEvent.Title = apiEvent.Title;
                titleChanged = true;
                needsUpdate = true;
            }

            // Season (important for proper grouping/filtering)
            if (existingEvent.Season != apiEvent.Season)
            {
                _logger.LogInformation("[League Event Sync] Updating season for {EventTitle}: {Old} → {New}",
                    apiEvent.Title, existingEvent.Season ?? "null", apiEvent.Season ?? "null");

                // If event moved to a different season, both seasons need renumbering
                if (!string.IsNullOrEmpty(existingEvent.Season))
                {
                    _seasonsNeedingRenumber.Add((league.Id, existingEvent.Season));
                }
                if (!string.IsNullOrEmpty(apiEvent.Season))
                {
                    _seasonsNeedingRenumber.Add((league.Id, apiEvent.Season));
                }

                existingEvent.Season = apiEvent.Season;
                existingEvent.SeasonNumber = SeasonNumberParser.Parse(apiEvent.Season);
                needsUpdate = true;
            }

            // Round/Week
            if (existingEvent.HasLaterSeasonFinal != apiEvent.HasLaterSeasonFinal)
            {
                existingEvent.HasLaterSeasonFinal = apiEvent.HasLaterSeasonFinal;
                needsUpdate = true;
            }
            if (existingEvent.Round != apiEvent.Round)
            {
                existingEvent.Round = apiEvent.Round;
                needsUpdate = true;
            }

            // An event that moves into a category set to Off stops being
            // monitored. Routine syncs leave the monitored state alone, so a
            // choice the user made stays. A game that leaves an Off category
            // keeps its state.
            if (!wasOffCategory && existingEvent.Monitored && !existingEvent.ManuallyMonitored &&
                SpecialEventClassifier.IsDisabledSpecial(league, existingEvent, cupStageSizes))
            {
                existingEvent.Monitored = false;
                needsUpdate = true;
                _logger.LogInformation("[League Event Sync] {Title} is now unmonitored, because its category is set to Off for the league",
                    apiEvent.Title);
            }

            // Status (Scheduled, Live, Completed, etc.)
            if (existingEvent.Status != apiEvent.Status)
            {
                existingEvent.Status = apiEvent.Status;
                needsUpdate = true;
            }

            // Scores (for completed events)
            if (existingEvent.HomeScore != apiEvent.HomeScore)
            {
                existingEvent.HomeScore = apiEvent.HomeScore;
                needsUpdate = true;
            }
            if (existingEvent.AwayScore != apiEvent.AwayScore)
            {
                existingEvent.AwayScore = apiEvent.AwayScore;
                needsUpdate = true;
            }

            // Venue/Location (may change for rescheduled events)
            if (existingEvent.Venue != apiEvent.Venue)
            {
                existingEvent.Venue = apiEvent.Venue;
                needsUpdate = true;
            }
            if (existingEvent.Location != apiEvent.Location)
            {
                existingEvent.Location = apiEvent.Location;
                needsUpdate = true;
            }

            // Description / overview. The hub now synthesizes a spoiler-free
            // overview ("Home vs Away · League Season · Round N · Venue") into
            // strDescriptionEN, which is what surfaces as the episode Overview
            // in Plex/Jellyfin/Emby. Previously left unmapped, so episodes had
            // no overview text.
            if (existingEvent.Description != apiEvent.Description)
            {
                existingEvent.Description = apiEvent.Description;
                needsUpdate = true;
            }

            // Broadcast info (may be added later)
            if (existingEvent.Broadcast != apiEvent.Broadcast)
            {
                existingEvent.Broadcast = apiEvent.Broadcast;
                needsUpdate = true;
            }

            // Update images if new ones are available from API (backfill for events with missing images)
            var newImages = CollectEventImages(apiEvent);
            if (newImages.Count > 0 && (existingEvent.Images == null || existingEvent.Images.Count == 0 ||
                !newImages.SequenceEqual(existingEvent.Images)))
            {
                existingEvent.Images = newImages;
                needsUpdate = true;
                _logger.LogDebug("[League Event Sync] Updated images for {EventTitle}: {Count} images",
                    apiEvent.Title, newImages.Count);
            }

            // Backfill Plex episode numbers for existing events (migration support)
            if (!existingEvent.SeasonNumber.HasValue && !string.IsNullOrEmpty(apiEvent.Season))
            {
                existingEvent.SeasonNumber = SeasonNumberParser.Parse(apiEvent.Season);
                needsUpdate = true;
            }

            // Get episode number from API (matches Plex metadata) or fall back to local calculation.
            // Postponed/cancelled events resolve to null (no episode index), matching the hub.
            var correctEpisodeNumber = GetEpisodeNumberFromApiOrCalculate(
                apiEpisodeMap, existingEvent.ExternalId, league.Id, apiEvent.Season, existingEvent.EventDate, apiEvent.Status);

            // Update episode number whenever it differs from the freshly
            // computed value. A plain inequality handles every case including
            // nullable: missing->numbered, numbered->different, and
            // numbered->null (postponed/cancelled now clears its stale index).
            // null->null is equal, so already-cleared events don't churn.
            if (existingEvent.EpisodeNumber != correctEpisodeNumber)
            {
                var oldEpisodeNumber = existingEvent.EpisodeNumber;
                existingEvent.EpisodeNumber = correctEpisodeNumber;
                needsUpdate = true;

                if (oldEpisodeNumber.HasValue && oldEpisodeNumber != correctEpisodeNumber)
                {
                    episodeNumberChanged = true;
                    _logger.LogInformation("[League Event Sync] Corrected episode number for {Title}: E{Old} -> E{New} (synced with API)",
                        apiEvent.Title, oldEpisodeNumber, correctEpisodeNumber);

                    // Flag the season so the rename pass runs - the file on disk still
                    // carries the OLD episode number and must be renamed to match.
                    // This is the F1-cancellation case: the hub drops a round and the
                    // surviving events shift numbers WITHOUT a date change, so the
                    // date-change trigger above never fires and the files would
                    // otherwise be left stale (the event then reads as not-downloaded
                    // and gets needlessly re-searched).
                    if (!string.IsNullOrEmpty(apiEvent.Season))
                    {
                        _seasonsNeedingRenumber.Add((league.Id, apiEvent.Season));
                    }
                }
            }

            // A special event the league's settings say to monitor, that is not
            // monitored, gets monitored. Deliberately one direction and one
            // kind of event.
            //
            // One direction because the time-based scopes read "what to start
            // monitoring", not "what should still be monitored": under the
            // default Future scope every event stops matching the moment it
            // airs, and unmonitoring it there would close the window in which
            // anything can be downloaded for it.
            //
            // One kind because a setting like "always monitor finals" used to
            // reach only the events created after it changed, which left the
            // finals of every older season unmonitored with no way to repair
            // them. Ordinary games are left alone, so a game somebody
            // unmonitored on purpose stays that way even when nothing recorded
            // that they chose it.
            if (!existingEvent.ManuallyMonitored && !existingEvent.Monitored && league.Monitored)
            {
                var isTeamless = LeagueSportRules.IsTeamlessSport(league.Sport, league.Name, league.SportFormat);
                var isSpecial = isTeamless
                    ? SpecialEventClassifier.BypassesTeamFilter(apiEvent.Round, null,
                        league.MonitorFinals, league.MonitorPlayoffs, league.MonitorPreseason,
                        cupStageSizes, apiEvent.HasLaterSeasonFinal)
                    : SpecialEventClassifier.Classify(apiEvent.Round, apiEvent.Title, cupStageSizes,
                        apiEvent.HasLaterSeasonFinal) != SpecialEventClassifier.SpecialTier.None &&
                      SpecialEventClassifier.IsIncludedByTeamSelection(league, apiEvent.Round,
                        apiEvent.Title,
                        (apiEvent.HomeTeamExternalId != null && monitoredTeamIds.Contains(apiEvent.HomeTeamExternalId)) ||
                        (apiEvent.AwayTeamExternalId != null && monitoredTeamIds.Contains(apiEvent.AwayTeamExternalId)),
                        cupStageSizes, apiEvent.HasLaterSeasonFinal);

                if (isSpecial
                    && ShouldMonitorEvent(league, apiEvent.EventDate, apiEvent.Season, currentSeason, latestSeasonWithData,
                        apiEvent.Round, apiEvent.Title, cupStageSizes, apiEvent.HasLaterSeasonFinal)
                    && ShouldMonitorMotorsportSession(league.Sport, league.Name, apiEvent.Title, league.MonitoredSessionTypes)
                    && ShouldMonitorFightingEventType(league.Sport, league.Name, apiEvent.Title, league.MonitoredEventTypes)
                    && EventFacets.IsMonitored(league, apiEvent.Title))
                {
                    existingEvent.Monitored = true;
                    needsUpdate = true;
                    _logger.LogInformation("[League Event Sync] {Title} is now monitored, which the league's special-event settings ask for",
                        apiEvent.Title);
                }
            }

            // NOTE: We do NOT update MonitoredParts for existing events during sync
            // This preserves any custom event-level MonitoredParts settings the user may have configured
            // MonitoredParts is only inherited from league when events are first created
            // If users want to bulk update MonitoredParts for existing events, they should use the
            // "Edit League" -> "Update all events" feature (future enhancement)

            if (needsUpdate)
            {
                existingEvent.LastUpdate = DateTime.UtcNow;
                _pendingStream.Add((existingEvent, "updated"));
                result.UpdatedCount++;
                _logger.LogInformation("[League Event Sync] Updated event: {EventTitle}{DateNote}{TitleNote}{EpisodeNote}",
                    apiEvent.Title,
                    dateChanged ? " (date changed)" : "",
                    titleChanged ? " (title changed)" : "",
                    episodeNumberChanged ? " (episode corrected)" : "");

                // Note: File renaming is handled at the end of sync via RenameAllFilesInSeasonAsync
                // which scans all files and renames any that don't match the expected naming format
            }
            else
            {
                result.SkippedCount++;
            }

            return;
        }

        // Event doesn't exist - create new one
        _logger.LogDebug("[League Event Sync] Creating new event: {EventTitle}", apiEvent.Title);

        // Handle team relationships (for team sports)
        int? homeTeamId = null;
        int? awayTeamId = null;

        // Try to link to existing Team entities using external IDs
        // (preloaded per season — no per-event Teams round-trips)
        if (!string.IsNullOrEmpty(apiEvent.HomeTeamExternalId) &&
            teamsByExternalId.TryGetValue(apiEvent.HomeTeamExternalId!, out var homeTeam))
        {
            homeTeamId = homeTeam.Id;
            _logger.LogDebug("[League Event Sync] Linked home team: {TeamName}", homeTeam.Name);
        }

        if (!string.IsNullOrEmpty(apiEvent.AwayTeamExternalId) &&
            teamsByExternalId.TryGetValue(apiEvent.AwayTeamExternalId!, out var awayTeam))
        {
            awayTeamId = awayTeam.Id;
            _logger.LogDebug("[League Event Sync] Linked away team: {TeamName}", awayTeam.Name);
        }

        // Create new event entity
        var newEvent = new Event
        {
            ExternalId = apiEvent.ExternalId,
            TsdbId = apiEvent.TsdbId,
            Title = apiEvent.Title,
            // The league decides the sport. The API sends a per-event value that
            // drifts from the league it belongs to, so NFL events arrived as
            // "Football" under a league named "American Football" and UFC events
            // as "Combat" under "Fighting". Anything comparing the two then
            // disagreed with itself.
            Sport = !string.IsNullOrWhiteSpace(league.Sport) ? league.Sport : apiEvent.Sport,
            LeagueId = league.Id,

            // Team relationships (internal database IDs)
            HomeTeamId = homeTeamId,
            AwayTeamId = awayTeamId,

            // Team external IDs from Sportarr API (for filtering)
            HomeTeamExternalId = apiEvent.HomeTeamExternalId,
            AwayTeamExternalId = apiEvent.AwayTeamExternalId,
            HomeTeamName = apiEvent.HomeTeamName,
            AwayTeamName = apiEvent.AwayTeamName,

            Season = apiEvent.Season,
            SeasonNumber = SeasonNumberParser.Parse(apiEvent.Season),
            // Use API episode number (matches Plex metadata) or fall back to local calculation.
            // Postponed/cancelled events resolve to null (no episode index), matching the hub.
            EpisodeNumber = GetEpisodeNumberFromApiOrCalculate(
                apiEpisodeMap, apiEvent.ExternalId, league.Id, apiEvent.Season, apiEvent.EventDate, apiEvent.Status),
            Round = apiEvent.Round,
            HasLaterSeasonFinal = apiEvent.HasLaterSeasonFinal,
            EventDate = apiEvent.EventDate,
            BroadcastDate = apiEvent.BroadcastDate,
            BroadcastDateVerified = apiEvent.BroadcastDate.HasValue && !apiEvent.BroadcastDateIsFallback,
            Venue = apiEvent.Venue,
            Location = apiEvent.Location,
            Broadcast = apiEvent.Broadcast,
            Status = apiEvent.Status,
            HomeScore = apiEvent.HomeScore,
            AwayScore = apiEvent.AwayScore,
            Description = apiEvent.Description,
            Images = CollectEventImages(apiEvent),

            // Determine if event should be monitored based on league MonitorType
            // For motorsports, also check if the event matches the monitored session types
            // For UFC-style fighting leagues, also check if the event matches monitored event types
            Monitored = league.Monitored
                && IsInsideTeamSelection(apiEvent, league, monitoredTeamIds, cupStageSizes)
                && ShouldMonitorEvent(league, apiEvent.EventDate, apiEvent.Season, currentSeason, latestSeasonWithData,
                    apiEvent.Round, apiEvent.Title, cupStageSizes, apiEvent.HasLaterSeasonFinal)
                && ShouldMonitorMotorsportSession(league.Sport, league.Name, apiEvent.Title, league.MonitoredSessionTypes)
                && ShouldMonitorFightingEventType(league.Sport, league.Name, apiEvent.Title, league.MonitoredEventTypes)
                && EventFacets.IsMonitored(league, apiEvent.Title),
            // Session/event types the league maps to a specific quality profile
            // (Race vs Practice, PPV vs weekly show) get that profile; the rest
            // inherit the league's. Multi-part fight cards are one event, so
            // every part of a mapped PPV searches at the mapped profile.
            QualityProfileId = SessionTypeQualityResolver.Resolve(league, apiEvent.Title) ?? league.QualityProfileId,

            // Inherit monitored parts from league (for Fighting sports with multi-part episodes)
            MonitoredParts = league.MonitoredParts,

            // File tracking
            HasFile = false,
            FilePath = null,
            Quality = null,

            // Timestamps
            Added = DateTime.UtcNow,
            LastUpdate = DateTime.UtcNow
        };

        _db.Events.Add(newEvent);
        if (!string.IsNullOrEmpty(newEvent.ExternalId))
        {
            // Register the pending row so a duplicate id later in this
            // season's response updates it instead of inserting a second
            // copy — the old per-event DB lookup could never see rows
            // still waiting on the per-season SaveChanges.
            existingByExternalId.TryAdd(newEvent.ExternalId!, newEvent);
        }
        _pendingStream.Add((newEvent, "added"));
        result.NewCount++;

        _logger.LogDebug("[League Event Sync] Added event: {EventTitle} on {EventDate}",
            newEvent.Title, newEvent.EventDate.ToString("yyyy-MM-dd"));
    }

    /// <summary>
    /// Generate comprehensive season range for a sport.
    /// Returns ALL seasons so the full event history is discovered, not just
    /// the most recent ones.
    /// </summary>
    private List<string> GenerateSeasonRange(string sport)
    {
        var seasons = new List<string>();
        var currentYear = DateTime.UtcNow.Year;

        // Fallback range: Last 10 years + next 5 years
        // Only used when seasons API fails - most leagues should have season data in Sportarr API
        // If you need more historical data, the league should be added to Sportarr API with season info
        const int yearsBack = 10;
        const int yearsForward = 5;
        int oldestYear = currentYear - yearsBack;
        int newestYear = currentYear + yearsForward;

        // Generate in REVERSE order (newest first) to get current/recent events first
        for (int year = newestYear; year >= oldestYear; year--)
        {
            seasons.Add(year.ToString());
        }

        _logger.LogInformation("[League Event Sync] Generated fallback season range for {Sport}: {NewestYear}-{OldestYear} ({Count} seasons, newest first)",
            sport, newestYear, oldestYear, seasons.Count);

        return seasons;
    }

    /// <summary>
    /// True when the event is one the user's team selection covers. Only
    /// KeepAllEvents leagues ever see a false here, because every other
    /// league drops these events before they reach this point. Kept events
    /// must arrive unmonitored, or enabling the setting would start a search
    /// for every game in the league.
    /// </summary>
    internal static bool IsInsideTeamSelection(Event apiEvent, League league,
        HashSet<string> monitoredTeamIds, IReadOnlySet<int> cupStageSizes)
    {
        if (monitoredTeamIds.Count == 0)
        {
            return true;
        }

        var matchesTeam =
            (!string.IsNullOrEmpty(apiEvent.HomeTeamExternalId) && monitoredTeamIds.Contains(apiEvent.HomeTeamExternalId!)) ||
            (!string.IsNullOrEmpty(apiEvent.AwayTeamExternalId) && monitoredTeamIds.Contains(apiEvent.AwayTeamExternalId!));

        return SpecialEventClassifier.IsIncludedByTeamSelection(league, apiEvent.Round,
            apiEvent.Title, matchesTeam, cupStageSizes, apiEvent.HasLaterSeasonFinal);
    }

    /// <summary>
    /// Determines if an event should be monitored based on the league's MonitorType setting
    /// </summary>
    internal static bool ShouldMonitorEvent(League league, DateTime eventDate, string? eventSeason, string currentSeason, string latestSeasonWithData,
        string? round, string? title, IReadOnlySet<int> cupStageSizes, bool? hasLaterSeasonFinal = null,
        bool manualOverride = false)
    {
        var now = DateTime.UtcNow;

        // Nothing is monitored, and no toggle argues with that.
        if (league.MonitorType == MonitorType.None)
        {
            return false;
        }

        var isTeamless = LeagueSportRules.IsTeamlessSport(league.Sport, league.Name, league.SportFormat);
        var tier = SpecialEventClassifier.Classify(round, isTeamless ? null : title,
            cupStageSizes, hasLaterSeasonFinal);
        var isSpecial = isTeamless
            ? SpecialEventClassifier.BypassesTeamFilter(round, null, league.MonitorFinals,
                league.MonitorPlayoffs, league.MonitorPreseason, cupStageSizes, hasLaterSeasonFinal)
            : tier != SpecialEventClassifier.SpecialTier.None &&
                (manualOverride || SpecialEventClassifier.TeamMode(league, tier) != SpecialEventTeamMode.Off);
        if (!isTeamless && tier != SpecialEventClassifier.SpecialTier.None && !isSpecial)
        {
            return false;
        }

        // Special events only. Which kinds is the toggles above, how far back
        // is the reach beside them, so this reads the same way as every other
        // league whatever is chosen here.
        if (league.MonitorType == MonitorType.SpecialsOnly)
        {
            return isSpecial && MatchesMonitorScope(league.SpecialEventsMonitorType, eventDate,
                eventSeason, currentSeason, latestSeasonWithData, now);
        }

        if (MatchesMonitorScope(league.MonitorType, eventDate, eventSeason,
                currentSeason, latestSeasonWithData, now))
        {
            return true;
        }

        // The event is outside the league's own window. The toggles carry a
        // special event past that window, and how far they carry it is the
        // reach beside them. Without one it silently meant every season the
        // league has ever had, so switching on finals brought back a
        // championship from decades ago. Carrying an event past the TEAM
        // filter is a separate thing and is unchanged.
        return isSpecial && MatchesMonitorScope(league.SpecialEventsMonitorType, eventDate,
            eventSeason, currentSeason, latestSeasonWithData, now);
    }

    /// <summary>
    /// Whether an event falls inside one scope, the same question the league
    /// setting and the special-event reach both ask.
    /// </summary>
    private static bool MatchesMonitorScope(MonitorType scope, DateTime eventDate,
        string? eventSeason, string currentSeason, string latestSeasonWithData, DateTime now)
    {
        return scope switch
        {
            MonitorType.All => true,
            MonitorType.Future => eventDate > now,
            MonitorType.CurrentSeason => eventSeason == currentSeason,
            // Distinct from CurrentSeason: the most recent season the hub
            // actually has data for, which during an off-season gap (next
            // season not listed/empty yet) stays on last season instead of
            // matching nothing. See SeasonStringFormatter.GetLatestSeasonNotAfter.
            MonitorType.LatestSeason => eventSeason == latestSeasonWithData,
            MonitorType.NextSeason => !string.IsNullOrEmpty(eventSeason) &&
                                      int.TryParse(eventSeason.Split('-')[0], out var year) &&
                                      year == now.Year + 1,
            MonitorType.Recent => eventDate >= now.AddDays(-30),
            MonitorType.None => false,
            // Not a season window. Which events count as special is asked
            // separately, before this, and the answer here is only how far
            // back to look.
            MonitorType.SpecialsOnly => false,
            _ => true // Default to monitoring if unknown type
        };
    }

    /// <summary>
    /// Determines if a motorsport session should be monitored based on the league's MonitoredSessionTypes setting
    /// For non-motorsport leagues, this always returns true
    /// For motorsports, checks if the event's session type matches the monitored session types
    /// - null = all sessions monitored (default, no explicit selection)
    /// - "" (empty) = NO sessions monitored (user explicitly deselected all)
    /// - "Race,Qualifying" = only those session types monitored
    /// </summary>
    private static bool ShouldMonitorMotorsportSession(string sport, string leagueName, string eventTitle, string? monitoredSessionTypes)
    {
        // Only apply session type filtering for Motorsport (hub ships these
        // leagues as "Racing", TheSportsDB as "Motorsport" — accept both).
        if (!LeagueSportRules.IsMotorsport(sport))
            return true;

        // null = no filter applied, monitor all sessions (default behavior)
        if (monitoredSessionTypes == null)
            return true;

        // Use EventPartDetector to check if this session type should be monitored
        // This handles: "" = none, "Race,Qualifying" = specific sessions
        return EventPartDetector.IsMotorsportSessionMonitored(eventTitle, leagueName, monitoredSessionTypes);
    }

    /// <summary>
    /// Determines if a fighting event should be monitored based on the league's MonitoredEventTypes setting
    /// For non-fighting leagues or fighting leagues without event type definitions, this always returns true
    /// For UFC-style leagues, checks if the event's type (PPV, FightNight, ContenderSeries) matches monitored types
    /// - null = all event types monitored (default, no explicit selection)
    /// - "" (empty) = NO event types monitored (user explicitly deselected all)
    /// - "PPV,FightNight" = only those event types monitored
    /// </summary>
    private static bool ShouldMonitorFightingEventType(string sport, string leagueName, string eventTitle, string? monitoredEventTypes)
    {
        // Only apply event type filtering for Fighting sports
        if (!EventPartDetector.IsFightingSport(sport))
            return true;

        // Only apply to leagues that have event type definitions (UFC-style)
        var availableTypes = EventPartDetector.GetFightingEventTypes(leagueName);
        if (availableTypes.Count == 0)
            return true;

        // null = no filter applied, monitor all event types (default behavior)
        if (monitoredEventTypes == null)
            return true;

        // Use EventPartDetector to check if this event type should be monitored
        // This handles: "" = none, "PPV,FightNight" = specific event types
        return EventPartDetector.IsFightingEventTypeMonitored(eventTitle, monitoredEventTypes, leagueName);
    }

    /// <summary>
    /// Collect all available event images from API response fields into Images list
    /// Sportarr API provides images in separate strPoster, strThumb, strBanner, strFanart fields
    /// </summary>
    private static List<string> CollectEventImages(Event apiEvent)
    {
        var images = new List<string>();

        // Add poster first (highest priority for display)
        if (!string.IsNullOrEmpty(apiEvent.PosterUrl))
            images.Add(apiEvent.PosterUrl);

        // Add thumbnail
        if (!string.IsNullOrEmpty(apiEvent.ThumbUrl))
            images.Add(apiEvent.ThumbUrl);

        // Add banner
        if (!string.IsNullOrEmpty(apiEvent.BannerUrl))
            images.Add(apiEvent.BannerUrl);

        // Add fanart
        if (!string.IsNullOrEmpty(apiEvent.FanartUrl))
            images.Add(apiEvent.FanartUrl);

        // Also include any images from the existing Images list (in case API passes them differently)
        if (apiEvent.Images != null && apiEvent.Images.Count > 0)
        {
            foreach (var img in apiEvent.Images)
            {
                if (!string.IsNullOrEmpty(img) && !images.Contains(img))
                    images.Add(img);
            }
        }

        return images;
    }

    /// <summary>
    /// Build a stable "this is the same fixture" key from an event's calendar
    /// day (UTC) plus its normalized title. Used as the last-resort matcher
    /// when an event's upstream identifier changed and neither the hub short_id
    /// nor the TheSportsDB id pairs to a local row. Matching on the day rather
    /// than the full timestamp tolerates the common case where the upstream
    /// later refines a midnight placeholder to the real kickoff time, and the
    /// title is normalized (trimmed, lower-cased, whitespace-collapsed) so
    /// cosmetic punctuation/spacing drift doesn't break the pairing.
    /// </summary>
    private static string BuildEventMatchSignature(DateTime eventDate, string? title)
    {
        var day = eventDate.Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var normalized = string.Join(
            ' ',
            (title ?? string.Empty).ToLowerInvariant()
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return $"{day}|{normalized}";
    }

    /// <summary>
    /// Get episode number from the sportarr.net API map, or fall back to local calculation.
    /// Using API episode numbers ensures files match Plex metadata regardless of which teams are monitored locally.
    /// </summary>
    /// <param name="apiEpisodeMap">Dictionary mapping ExternalId to episode number from API. Can be null.</param>
    /// <param name="externalId">Sportarr API event ID</param>
    /// <param name="leagueId">Internal league ID for fallback calculation</param>
    /// <param name="season">Season string for fallback calculation</param>
    /// <param name="eventDate">Event date for fallback calculation</param>
    /// <returns>Episode number from API if available, otherwise locally calculated</returns>
    private int? GetEpisodeNumberFromApiOrCalculate(
        Dictionary<string, int>? apiEpisodeMap,
        string? externalId,
        int leagueId,
        string? season,
        DateTime eventDate,
        string? status)
    {
        // Postponed / cancelled events get NO episode number. Neither airs on
        // its scheduled date, so assigning one (a) shows a bogus S..E.. badge
        // and (b) the descending-episode sort floats them above the real
        // games. sportarr-hub already omits them from its Plex/Emby/Jellyfin
        // episode sequence (apiEpisodeMap won't contain them); without this
        // guard the local fallback below would invent a number for them.
        // Returns null so the column is cleared; the event still appears in
        // the season list (behind the showCancelled toggle) just unnumbered.
        if (IsUnnumberedStatus(status))
        {
            return null;
        }

        // Try to get episode number from API first (preferred - matches Plex metadata)
        if (apiEpisodeMap != null && !string.IsNullOrEmpty(externalId) && apiEpisodeMap.TryGetValue(externalId, out var apiEpisodeNumber))
        {
            _logger.LogDebug("[League Event Sync] Using API episode number E{EpisodeNumber} for event {ExternalId}",
                apiEpisodeNumber, externalId);
            return apiEpisodeNumber;
        }

        // Fall back to local calculation (for events not in API, or if API
        // fetch failed). The previous version counted rows with
        // `(EventDate < eventDate || (EventDate == eventDate && Compare(ExternalId) < 0))`,
        // but when the incoming event's externalId is null OR many same-date
        // events share an identical (date, externalId) tuple at midnight
        // (date-only parse with no time), the inner branch was never true and
        // every collision-set event got the same `existingCount + 1` number.
        // Visible symptom: every game on 2026-09-05 + 2026-09-06 in the MLB
        // league page rendered as S2026E4045.
        //
        // Fix: pull the existing IDs in (EventDate, ExternalId, Id) order and
        // find the deterministic position the incoming event would occupy.
        // Id (the local PK) is the final tiebreaker so even rows with NULL
        // ExternalId get a unique slot. Cheap on a single season since the
        // dataset is at most a few thousand rows.
        if (string.IsNullOrEmpty(season))
            return 1;

        // Exclude postponed / cancelled events from the position count so the
        // surviving games stay densely numbered (E1..En with no gaps) and the
        // fallback matches the hub's API numbering, which also omits them.
        var seasonEventKeys = _db.Events
            .Where(e => e.LeagueId == leagueId && e.Season == season
                        && e.Status != "Postponed" && e.Status != "postponed"
                        && e.Status != "Cancelled" && e.Status != "cancelled"
                        && e.Status != "Canceled" && e.Status != "canceled")
            .OrderBy(e => e.EventDate)
            .ThenBy(e => e.ExternalId)
            .ThenBy(e => e.Id)
            .Select(e => new { e.EventDate, e.ExternalId, e.Id })
            .ToList();

        int position = 0;
        foreach (var k in seasonEventKeys)
        {
            if (k.EventDate < eventDate)
            {
                position++;
                continue;
            }
            if (k.EventDate > eventDate)
                break;
            // Same EventDate -- compare ExternalId, then fall back so each row
            // still gets a unique slot when externalId is null on either side.
            var cmp = string.Compare(k.ExternalId ?? string.Empty, externalId ?? string.Empty, StringComparison.Ordinal);
            if (cmp < 0)
            {
                position++;
                continue;
            }
            // cmp == 0 (same externalId, including both null) or cmp > 0:
            // the incoming event lands here or earlier.
            break;
        }

        var localEpisodeNumber = position + 1;
        _logger.LogDebug("[League Event Sync] Using local episode number E{EpisodeNumber} for event {ExternalId} (API data not available)",
            localEpisodeNumber, externalId);
        return localEpisodeNumber;
    }

    /// <summary>
    /// Events with these statuses are excluded from episode numbering — they
    /// don't air on their scheduled date, so they get no S..E.. index (matching
    /// sportarr-hub). Case-insensitive: the hub emits lowercase, the local DB
    /// has historically stored Title-case.
    /// </summary>
    private static bool IsUnnumberedStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return false;
        return status.Equals("Postponed", StringComparison.OrdinalIgnoreCase)
            || status.Equals("Cancelled", StringComparison.OrdinalIgnoreCase)
            || status.Equals("Canceled", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Get the episode number for an event based on its chronological position within the season.
    /// Episode numbers are assigned based on event date+time order, not insertion order.
    /// This ensures proper ordering for same-day events (e.g., multiple NBA games on one date).
    /// For events with the exact same date+time, ExternalId is used as a stable tiebreaker.
    /// NOTE: This method is now primarily used as a fallback. Prefer GetEpisodeNumberFromApiOrCalculate.
    /// </summary>
    private async Task<int> GetEpisodeNumberByDateAsync(int leagueId, string? season, DateTime eventDate, string? externalId = null)
    {
        if (string.IsNullOrEmpty(season))
            return 1;

        // Count how many events in this season have an earlier date/time than this event
        // For events at the exact same time, use ExternalId as a tiebreaker
        // This gives us the correct episode number based on chronological order
        var earlierEventsCount = await _db.Events
            .Where(e => e.LeagueId == leagueId && e.Season == season &&
                       (e.EventDate < eventDate ||
                        (e.EventDate == eventDate && externalId != null &&
                         string.Compare(e.ExternalId, externalId) < 0)))
            .CountAsync();

        return earlierEventsCount + 1;
    }

    /// <summary>
    /// Determines if a season string represents a current or future season.
    /// Past seasons (more than 1 year old) don't need episode recalculation during sync
    /// because their data is finalized and won't change.
    ///
    /// Examples of current/future seasons (assuming current year is 2025):
    /// - "2025" -> true
    /// - "2024-2025" -> true (contains current year)
    /// - "2025-2026" -> true
    /// - "2023-2024" -> false (ended before current year)
    /// - "2020" -> false
    /// </summary>
    /// <summary>
    /// Hub seasons in the current/future window that have no local events.
    /// The changes-feed cursor can be current while a league locally
    /// misses whole seasons: the league was monitored after its changes
    /// flowed, the events predate the feed, or local rows were lost. A
    /// cursor poll alone can never heal those, so refresh verifies
    /// coverage with this before trusting "library is current".
    /// </summary>
    internal static List<string> FindMissingCurrentSeasons(
        IEnumerable<string> hubSeasons, IEnumerable<string> localSeasons)
    {
        var local = new HashSet<string>(localSeasons, StringComparer.OrdinalIgnoreCase);
        return hubSeasons
            .Where(s => !string.IsNullOrEmpty(s) && IsCurrentOrFutureSeason(s))
            .Where(s => !local.Contains(s))
            .ToList();
    }

    internal static bool IsCurrentOrFutureSeason(string season)
    {
        if (string.IsNullOrEmpty(season))
            return false;

        var currentYear = DateTime.UtcNow.Year;

        // Extract year(s) from season string
        // Handles: "2025", "2024-2025", "2024/25", "2024-25"
        var parts = season.Split(new[] { '-', '/', ' ' }, StringSplitOptions.RemoveEmptyEntries);

        foreach (var part in parts)
        {
            // Try to parse each part as a year
            if (int.TryParse(part, out var year))
            {
                // Handle 2-digit year abbreviations (e.g., "24" -> 2024)
                if (year < 100)
                    year += 2000;

                // Season is current/future if any year in it is >= last year
                // We use (currentYear - 1) to include seasons that just ended
                // (e.g., in January 2025, we still want to process 2024-2025)
                if (year >= currentYear - 1)
                    return true;
            }
        }

        return false;
    }

}

/// <summary>
/// The hub rate limited a lookup at the end of a league sync. The sync saved
/// its work before this was thrown. The status is 429, so callers that stop
/// on a rate limit still see it.
/// </summary>
public class LeagueSyncRateLimitedException : HttpRequestException
{
    public LeagueSyncRateLimitedException(LeagueEventSyncResult result, Exception inner)
        : base("Rate limited by Sportarr API (429) after the league sync saved its work", inner,
            System.Net.HttpStatusCode.TooManyRequests)
    {
        Result = result;
    }

    public LeagueEventSyncResult Result { get; }
}

/// <summary>
/// Result of league event sync operation
/// </summary>
public class LeagueEventSyncResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public int LeagueId { get; set; }
    public int NewCount { get; set; }
    public int UpdatedCount { get; set; }
    public int SkippedCount { get; set; }
    public int FailedCount { get; set; }
    public int RemovedCount { get; set; }
    public int TotalCount => NewCount + UpdatedCount + SkippedCount;

    // Seasons the hub did not answer for. Their events were left as they
    // were, so a caller that must apply a change knows to try again.
    public List<string> SkippedSeasons { get; } = new();

    // True when the hub's season list was unavailable and the sync walked
    // a guessed year range instead.
    public bool SeasonListUnavailable { get; set; }

    // True when the hub answered the season request with an empty list.
    // SeasonListUnavailable is also true then. This tells "no answer" apart
    // from "nothing to list".
    public bool HubListedNoSeasons { get; set; }

    // How many seasons the sync asked the hub about.
    public int SeasonsTried { get; set; }

    // Events the hub returned that the league settings left out, such as
    // events that involve none of the followed teams.
    public int FilteredOutCount { get; set; }

    // Seasons the data source answered short of the events the hub
    // holds. A short season may be missing events the source has not
    // sent yet.
    public List<string> PossiblyTruncatedSeasons { get; } = new();

    /// <summary>
    /// A plain sentence that says why a sync found nothing, or null when it
    /// found, changed or removed at least one event. A sync with an empty
    /// result used to end as "Synced 0 new events", which left the league
    /// page waiting for events that were never coming.
    /// </summary>
    public string? DescribeNothingSynced()
    {
        if (NewCount + UpdatedCount + SkippedCount + RemovedCount + FailedCount > 0)
            return null;

        if (FilteredOutCount > 0)
            return "Sportarr found events for this league, but none match the teams or event types you follow. Change what you follow to see them.";

        if (SeasonListUnavailable && !HubListedNoSeasons)
            return "Sportarr could not get the list of seasons from its data source. The data source may be busy or offline. Try Sync again later.";

        if (HubListedNoSeasons && SkippedSeasons.Count >= SeasonsTried)
            return "Sportarr's data source has no seasons or events for this league yet. Try Sync again later.";

        if (SkippedSeasons.Count > 0 && SkippedSeasons.Count >= SeasonsTried)
            return "Sportarr's data source did not return any events for this league. It may be busy or offline. Try Sync again later.";

        return "Sportarr's data source has no events for this league yet. Try Sync again later.";
    }

    /// <summary>
    /// Names the seasons the data source answered short, or null when
    /// none were. A short season may hold more events; the rest can
    /// arrive on a later sync.
    /// </summary>
    public string? DescribePossiblyTruncatedSeasons()
    {
        if (PossiblyTruncatedSeasons.Count == 0)
            return null;

        var seasons = string.Join(", ", PossiblyTruncatedSeasons);
        if (PossiblyTruncatedSeasons.Count == 1)
        {
            return $"The data source answered season {seasons} with fewer events than the hub holds. The season may have more events. Try Sync again later.";
        }

        return $"The data source answered seasons {seasons} with fewer events than the hub holds. These seasons may have more events. Try Sync again later.";
    }
}

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Data;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;
using Sportarr.Api.Models.Requests;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Interfaces;
using System.Data;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Sportarr.Api.Endpoints;

public static class LeagueEndpoints
{
    // Per-league in-memory cooldown for the manual refresh button.
    // Users who spam the button (or whose UI accidentally double-fires)
    // were the largest single source of cache-bypassing traffic against
    // sportarr.net before this cap landed. 5 minutes is short enough to
    // feel responsive ("I clicked, the data refreshed, I clicked again
    // a few minutes later") and long enough to absorb accidental
    // duplicate clicks. State is per-process and not persisted -- a
    // restart clears the cooldown, which is fine since the refresh
    // pressure is exactly what a restart already trims.
    private static readonly ConcurrentDictionary<int, DateTime> _refreshCooldowns = new();
    private static readonly TimeSpan _refreshCooldown = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Starts the refresh cooldown for a league. Returns false when one is already active.
    /// </summary>
    internal static bool TryStartRefreshCooldown(int leagueId)
    {
        var now = DateTime.UtcNow;
        if (_refreshCooldowns.TryGetValue(leagueId, out var last) && now - last < _refreshCooldown)
            return false;

        _refreshCooldowns[leagueId] = now;
        return true;
    }

    internal static async Task<RefreshEventsRequest?> ReadRefreshEventsRequestAsync(HttpRequest request)
    {
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var body = await reader.ReadToEndAsync(request.HttpContext.RequestAborted);
        if (body.Length == 0)
            return null;

        return JsonSerializer.Deserialize<RefreshEventsRequest>(body, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
    }

    /// <summary>
    /// Set a league's monitored parts. Turning "Full Event" off restores the
    /// earlier parts. The league editor shows the kept parts again, so a request
    /// for exactly those parts is a restore too. Returns true for a restore.
    /// </summary>
    internal static bool ApplyLeagueMonitoredParts(League league, string? requestedParts, bool restoreRequested)
    {
        var restorePrevious = restoreRequested
            || (EventPartDetector.IsFullEventOnly(league.MonitoredParts, null)
                && league.PartsBeforeFullEvent != null
                && EventPartDetector.SameMonitoredParts(requestedParts,
                    EventPartDetector.DecodePartsBeforeFullEvent(league.PartsBeforeFullEvent)));
        var change = EventPartDetector.ChangeMonitoredParts(
            league.MonitoredParts, league.PartsBeforeFullEvent, requestedParts, restorePrevious);
        league.MonitoredParts = change.MonitoredParts;
        league.PartsBeforeFullEvent = change.PartsBeforeFullEvent;
        return restorePrevious;
    }

    /// <summary>
    /// Reads one automatic acquisition window from a request body. Whole
    /// days of 0 or more, 0 = unlimited. Non-numeric, fractional and
    /// negative values fail with the reason instead of being clamped.
    /// </summary>
    internal static bool TryReadWholeAgeDays(JsonElement prop, out int days, out string? error)
    {
        days = 0;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var parsed) && parsed >= 0)
        {
            days = parsed;
            error = null;
            return true;
        }

        error = "Acquisition window days must be a whole number of 0 or more (0 = unlimited)";
        return false;
    }

    /// <summary>
    /// Copy the league's monitored parts to one event. Each event keeps, or on
    /// a restore gets back, its own earlier parts.
    /// </summary>
    internal static void CascadeMonitoredParts(League league, Event evt, bool restorePrevious)
    {
        var change = EventPartDetector.ChangeMonitoredParts(
            evt.MonitoredParts, evt.PartsBeforeFullEvent, league.MonitoredParts, restorePrevious);
        evt.MonitoredParts = change.MonitoredParts;
        evt.PartsBeforeFullEvent = change.PartsBeforeFullEvent;
    }

    public static IEndpointRouteBuilder MapLeagueEndpoints(this IEndpointRouteBuilder app)
    {
// API: Get leagues (universal for all sports)
// Fill LeagueResponse.Path for a set of leagues. Integrations key a library
// on one unique folder per league, so the value has to come from the same
// root folder and naming settings the importer uses, not be guessed.
static async Task FillLeaguePathsAsync(
    SportarrDbContext db, FileNamingService naming, IEnumerable<LeagueResponse> responses, IEnumerable<League> leagues)
{
    var settings = await db.MediaManagementSettings.FirstOrDefaultAsync() ?? new MediaManagementSettings();
    var roots = await db.RootFolders.ToDictionaryAsync(r => r.Id, r => r.Path);
    var leagueById = leagues.ToDictionary(l => l.Id);

    foreach (var response in responses)
    {
        if (!leagueById.TryGetValue(response.Id, out var league)
            || league.RootFolderId is null
            || !roots.TryGetValue(league.RootFolderId.Value, out var rootPath)
            || string.IsNullOrWhiteSpace(rootPath))
        {
            continue;
        }

        var folder = naming.BuildLeagueFolderName(settings, league);
        // No folder name means league folders are off, so this league shares
        // the root with every other one. Report null rather than a path that
        // is not unique to it.
        response.Path = string.IsNullOrEmpty(folder) ? null : System.IO.Path.Combine(rootPath, folder);
    }
}

app.MapGet("/api/leagues", async (SportarrDbContext db, FileNamingService naming, string? sport) =>
{
    var query = db.Leagues.AsQueryable();

    // Filter by sport if provided
    if (!string.IsNullOrEmpty(sport))
    {
        query = query.Where(l => l.Sport == sport);
    }

    var leagues = await query
        .OrderBy(l => l.Sport)
        .ThenBy(l => l.Name)
        .ToListAsync();

    var now = DateTime.UtcNow;
    var leagueIds = leagues.Select(l => (int?)l.Id).ToList();

    var statsByLeague = await GetLibraryStatsAsync(db, leagueIds, now);

    var response = leagues.Select(league =>
    {
        statsByLeague.TryGetValue(league.Id, out var stats);
        return LeagueResponse.FromLeague(
            league,
            stats?.EventCount ?? 0,
            stats?.MonitoredEventCount ?? 0,
            stats?.FileCount ?? 0,
            stats?.DownloadedMonitoredCount ?? 0,
            stats?.HasFutureEvents ?? false,
            stats?.UpcomingCount ?? 0);
    }).ToList();

    await FillLeaguePathsAsync(db, naming, response, leagues);

    return Results.Ok(response);
});

// API: Get league by ID
app.MapGet("/api/leagues/{id:int}", async (int id, SportarrDbContext db, FileNamingService naming) =>
{
    var league = await db.Leagues
        .AsNoTracking()
        .Include(l => l.MonitoredTeams)
        .ThenInclude(lt => lt.Team)
        .FirstOrDefaultAsync(l => l.Id == id);

    if (league == null)
    {
        return Results.NotFound(new { error = "League not found" });
    }

    // Counts only. Loading every event row of a long-running league just to
    // count three things read the whole history into memory on each visit to
    // the league page. One grouped query answers all three at once, so a sync
    // running alongside cannot be seen half-done, the way separate counts
    // could. The filter leaves a single group, and none at all when the
    // league has no events yet.
    var stats = await db.Events
        .AsNoTracking()
        .Where(e => e.LeagueId == id)
        .GroupBy(e => e.LeagueId)
        .Select(g => new
        {
            EventCount = g.Count(),
            MonitoredEventCount = g.Count(e => e.Monitored),
            FileCount = g.Count(e => e.HasFile)
        })
        .FirstOrDefaultAsync();

    // Same rule as the list endpoint. Null when league folders are off, since
    // the league then has no folder of its own.
    string? leaguePath = null;
    if (league.RootFolderId is not null)
    {
        var mmSettings = await db.MediaManagementSettings.FirstOrDefaultAsync() ?? new MediaManagementSettings();
        var rootPath = (await db.RootFolders.FirstOrDefaultAsync(r => r.Id == league.RootFolderId.Value))?.Path;
        var folderName = naming.BuildLeagueFolderName(mmSettings, league);
        if (!string.IsNullOrWhiteSpace(rootPath) && !string.IsNullOrEmpty(folderName))
        {
            leaguePath = System.IO.Path.Combine(rootPath, folderName);
        }
    }

    return Results.Ok(new
    {
        league.Id,
        league.ExternalId,
        league.Name,
        league.AlternateName,
        league.Sport,
        league.SportFormat,
        league.Country,
        league.Description,
        league.Monitored,
        league.EnableDvr,
        league.MonitorType,
        league.QualityProfileId,
        league.SearchForMissingEvents,
        league.SearchForCutoffUnmetEvents,
        league.MonitoredParts,
        // The edit modal restores these parts when Full Event is turned off.
        league.PartsBeforeFullEvent,
        league.MonitoredSessionTypes,
        league.MonitoredEventTypes,
        league.MonitoredFacets,
        league.SessionTypeQualityProfiles,
        league.SessionTypeRetentionDays,
        // The edit modal initializes its checkboxes from this response, so
        // every flag it can save must round-trip here - omitting one means
        // the modal re-saves it as false/default every time.
        league.MonitorFinals,
        league.MonitorPlayoffs,
        league.MonitorPreseason,
        league.FinalTeamMode,
        league.PlayoffTeamMode,
        league.PreseasonTeamMode,
        league.EventSortOrder,
        league.SpecialEventsMonitorType,
        league.KeepAllEvents,
        league.AllowHighlights,
        league.RetentionDays,
        league.AutomaticMissingEnabled,
        league.AutomaticMissingMaxAgeDays,
        league.AutomaticUpgradeEnabled,
        league.AutomaticUpgradeMaxAgeDays,
        league.Priority,
        league.RootFolderId,
        Path = leaguePath,
        league.SearchQueryTemplate,
        league.LogoUrl,
        league.BannerUrl,
        league.PosterUrl,
        league.Website,
        league.FormedYear,
        league.Added,
        league.LastUpdate,
        league.Tags,
        // Monitored teams
        MonitoredTeams = league.MonitoredTeams.Select(lt => new
        {
            lt.Id,
            lt.LeagueId,
            lt.TeamId,
            lt.Monitored,
            lt.Added,
            Team = lt.Team != null ? new
            {
                lt.Team.Id,
                lt.Team.ExternalId,
                lt.Team.Name,
                lt.Team.ShortName,
                lt.Team.BadgeUrl
            } : null
        }).ToList(),
        // Stats
        EventCount = stats?.EventCount ?? 0,
        MonitoredEventCount = stats?.MonitoredEventCount ?? 0,
        FileCount = stats?.FileCount ?? 0
    });
});

// API: What a clean-up would remove, and what it would keep. The edit
// dialog offers the clean-up only when there is something to remove, so it
// asks this first. The signature travels to the delete, which refuses to run
// against a different set than the one the user agreed to.
app.MapGet("/api/leagues/{id:int}/unfollowed-events", async (
    int id,
    SportarrDbContext db,
    CancellationToken cancellationToken) =>
{
    var league = await db.Leagues
        .AsNoTracking()
        .Include(l => l.MonitoredTeams)
        .ThenInclude(lt => lt.Team)
        .AsNoTracking()
        .FirstOrDefaultAsync(l => l.Id == id, cancellationToken);

    if (league == null)
    {
        return Results.NotFound(new { error = "League not found" });
    }

    var summary = await ClassifyUnfollowedEventsAsync(db, league, cancellationToken);

    return Results.Ok(new
    {
        total = summary.Total,
        removable = summary.Removable.Count,
        keptManuallyMonitored = summary.KeptManuallyMonitored,
        keptWithFiles = summary.KeptWithFiles,
        keptBusy = summary.KeptBusy,
        keptLocalOnly = summary.KeptLocalOnly,
        signature = summary.Signature
    });
});

// API: Remove the events this league would not store today. Everything a
// person asked for stays, and anything removed comes back from a deep sync,
// so the only cost of a mistake is that sync.
app.MapDelete("/api/leagues/{id:int}/unfollowed-events", async (
    int id,
    string? signature,
    SportarrDbContext db,
    TaskService taskService,
    EventStreamService eventStream,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    var league = await db.Leagues
        .Include(l => l.MonitoredTeams)
        .ThenInclude(lt => lt.Team)
        .AsNoTracking()
        .FirstOrDefaultAsync(l => l.Id == id, cancellationToken);

    if (league == null)
    {
        return Results.NotFound(new { error = "League not found" });
    }

    // A sync writes the same rows this removes, and it decides what to keep
    // from the upstream season rather than from what is stored, so the two
    // must not run together.
    if (await taskService.IsLeagueSyncRunningAsync(id))
    {
        return Results.Json(
            new { error = "This league is syncing. Try again once it finishes." },
            statusCode: StatusCodes.Status409Conflict);
    }

    var summary = await ClassifyUnfollowedEventsAsync(db, league, cancellationToken);

    // The count in front of the user came from the preview, which names the
    // set it counted. Anything that changed that set since, a team added in
    // another tab most of all, changes what this would remove, so ask again
    // rather than remove a set nobody agreed to. A caller with no signature
    // never saw a count at all.
    if (signature != summary.Signature)
    {
        return Results.Json(
            new { error = "The league changed since this was counted. Reopen the dialog." },
            statusCode: StatusCodes.Status409Conflict);
    }

    if (summary.Removable.Count > 0)
    {
        // Read before the delete, so open pages can be told which rows went.
        // The sync says the same thing about its own removals.
        var removed = await db.Events
            .Where(e => summary.Removable.Contains(e.Id))
            .Select(e => new { e.Id, e.ExternalId })
            .ToListAsync(cancellationToken);

        {
            // ExecuteDelete rather than a tracked RemoveRange: these rows hold
            // no files by definition, and the database's own cascade rules
            // clear what points at them. Chunked, and each chunk stands on its
            // own, because one transaction across a league of tens of
            // thousands would hold the write lock for the whole run and every
            // other writer would wait it out. A run that stops half way leaves
            // a smaller set that this same call finishes.
            foreach (var chunk in summary.Removable.Chunk(500))
            {
                var ids = chunk.ToList();
                await db.Events.Where(e => ids.Contains(e.Id)).ExecuteDeleteAsync(cancellationToken);
            }

            await eventStream.PublishBatchAsync(removed
                .Select(e => new StreamEvent
                {
                    ResourceType = "event",
                    Action = "removed",
                    EventId = e.Id,
                    ExternalId = e.ExternalId,
                    LeagueId = league.Id,
                })
                .ToList());
        }
    }

    logger.LogInformation(
        "[LEAGUES] Clean-up removed {Removed} unfollowed event(s) from {Name}, kept {Manual} monitored by hand, {Files} with files, {Busy} downloading or scheduled",
        summary.Removable.Count, league.Name, summary.KeptManuallyMonitored, summary.KeptWithFiles, summary.KeptBusy);

    return Results.Ok(new
    {
        removed = summary.Removable.Count,
        keptManuallyMonitored = summary.KeptManuallyMonitored,
        keptWithFiles = summary.KeptWithFiles,
        keptBusy = summary.KeptBusy,
        keptLocalOnly = summary.KeptLocalOnly
    });
});

// API: Get all events for a specific league (filtered by monitoring settings).
// showAll=true drops the monitoring-based filters so the caller sees every
// event the league holds, including sessions and teams the user does not
// follow. Used by the league page's "show every event" toggle.
// API: One row per season, so the league page can draw its season list without
// pulling every event. A league with tens of thousands of events answered ~1.2 KB
// per event before, for a page that shows collapsed seasons until you open one.
app.MapGet("/api/leagues/{id:int}/seasons", async (int id, bool? showAll, SportarrDbContext db, ILogger<Program> logger) =>
{
    var league = await db.Leagues
        .AsNoTracking()
        .Include(l => l.MonitoredTeams)
        .ThenInclude(lt => lt.Team)
        .FirstOrDefaultAsync(l => l.Id == id);

    if (league == null)
        return Results.NotFound(new { error = "League not found" });

    // Only the columns the visibility rules read. The team filter needs the
    // external ids, the specials bypass needs the round and the title, and the
    // summary needs the rest.
    var rows = await db.Events
        .AsNoTracking()
        .Where(e => e.LeagueId == id)
        .Select(e => new Event
        {
            Id = e.Id,
            Season = e.Season,
            Title = e.Title,
            Sport = e.Sport,
            Round = e.Round,
            HasLaterSeasonFinal = e.HasLaterSeasonFinal,
            HomeTeamExternalId = e.HomeTeamExternalId,
            AwayTeamExternalId = e.AwayTeamExternalId,
            HasFile = e.HasFile,
            Monitored = e.Monitored,
            ManuallyMonitored = e.ManuallyMonitored,
            EventDate = e.EventDate,
            Status = e.Status,
        })
        .ToListAsync();

    var visible = SelectVisibleEvents(rows, league, showAll == true);

    var seasons = visible
        .GroupBy(e => string.IsNullOrEmpty(e.Season) ? "Unknown" : e.Season!)
        .Select(g => new
        {
            season = g.Key,
            eventCount = g.Count(),
            monitoredCount = g.Count(e => e.Monitored),
            fileCount = g.Count(e => e.HasFile),
            cancelledCount = g.Count(e => e.Status != null &&
                (e.Status.ToUpper() == "CANCELLED" || e.Status.ToUpper() == "CANCELED" || e.Status.ToUpper() == "POSTPONED")),
            firstEventDate = g.Min(e => e.EventDate),
            lastEventDate = g.Max(e => e.EventDate),
        })
        .OrderByDescending(s => s.season == "Unknown" ? "" : s.season)
        .ToList();

    logger.LogDebug("[LEAGUES] {Seasons} seasons for league {LeagueId} from {Total} events",
        seasons.Count, id, rows.Count);

    return Results.Ok(new { totalEvents = visible.Count, seasons });
});

app.MapGet("/api/leagues/{id:int}/events", async (int id, int? page, int? pageSize, bool? showAll, string? season, bool? includeMissing, HttpContext ctx, SportarrDbContext db, ConfigService configService, ILogger<Program> logger) =>
{
    // A file without codec values gets a background probe. The values are in
    // the next read, and this read does not wait for the probe.
    var mediaInfoBackfill = ctx.RequestServices.GetService<MediaInfoBackfillService>();
    var config = await configService.GetConfigAsync();
    logger.LogInformation("[LEAGUES] Getting events for league ID: {LeagueId}", id);

    // Get league with monitored teams for filtering
    var league = await db.Leagues
        .AsNoTracking()
        .Include(l => l.MonitoredTeams)
        .ThenInclude(lt => lt.Team)
        .FirstOrDefaultAsync(l => l.Id == id);

    if (league == null)
    {
        logger.LogWarning("[LEAGUES] League not found: {LeagueId}", id);
        return Results.NotFound(new { error = "League not found" });
    }

    // Paging is opt-in so the frontend and every existing consumer keep the
    // plain array they already expect. Integrations ask for a page and get an
    // envelope instead. A full MLB season is around 2400 events, and an
    // integration doing a first sync walks every monitored league, so pulling
    // whole seasons in single responses does not scale.
    if (page.HasValue || pageSize.HasValue)
    {
        var (currentPage, size) = NormalizeLeagueEventsPaging(page, pageSize);

        if (showAll == true || league.KeepAllEvents)
        {
            // Unfiltered requests can page in the database.
            var unfilteredSlice = await GetUnfilteredEventPageAsync(db, id, season, currentPage, size);
            var totalRecords = unfilteredSlice.TotalRecords;
            var pageEvents = unfilteredSlice.Records;

            logger.LogDebug("[LEAGUES] Showing {Filtered}/{Total} events (showAll: {ShowAll})",
                pageEvents.Count, totalRecords, showAll == true);

            var pageItems = pageEvents
                .Select(e => EventResponse.FromEvent(e, config.EnableMultiPartEpisodes, filesLoaded: true, leagueOverride: league,
                    includeMissingFiles: includeMissing == true))
                .ToList();
            mediaInfoBackfill?.RequestMissing(pageItems);

            logger.LogInformation("[LEAGUES] Returning page {Page} ({Count} of {Total}) for league: {LeagueName}",
                currentPage, pageItems.Count, totalRecords, league.Name);

            return Results.Ok(new
            {
                page = currentPage,
                pageSize = size,
                totalRecords,
                totalPages = LeagueEventsTotalPages(totalRecords, size),
                records = pageItems
            });
        }

        // Filtered requests need the whole season for cup visibility.
        var slice = await GetFilteredEventPageAsync(db, league, season, showAll == true, currentPage, size);

        var filteredPageItems = slice.Records
            .Select(e => EventResponse.FromEvent(e, config.EnableMultiPartEpisodes, filesLoaded: true, leagueOverride: league,
                includeMissingFiles: includeMissing == true))
            .ToList();
        mediaInfoBackfill?.RequestMissing(filteredPageItems);

        logger.LogInformation("[LEAGUES] Returning page {Page} ({Count} of {Total}) for league: {LeagueName}",
            currentPage, filteredPageItems.Count, slice.TotalRecords, league.Name);

        return Results.Ok(new
        {
            page = currentPage,
            pageSize = size,
            totalRecords = slice.TotalRecords,
            totalPages = LeagueEventsTotalPages(slice.TotalRecords, size),
            records = filteredPageItems
        });
    }

    var events = await LoadLeagueEventsForVisibilityAsync(db, id, season);

    var filteredEvents = SelectVisibleEvents(events, league, showAll == true);
    logger.LogDebug("[LEAGUES] Showing {Filtered}/{Total} events (showAll: {ShowAll})",
        filteredEvents.Count, events.Count, showAll == true);

    // Convert to DTOs
    var response = filteredEvents.Select(e => EventResponse.FromEvent(e, config.EnableMultiPartEpisodes, filesLoaded: true, leagueOverride: league,
                includeMissingFiles: includeMissing == true)).ToList();
    mediaInfoBackfill?.RequestMissing(response);

    logger.LogInformation("[LEAGUES] Found {Count} events for league: {LeagueName} (filtered from {Total})",
        response.Count, league.Name, events.Count);
    return Results.Ok(response);
});

// API: Get all files for a league (across all seasons)
app.MapGet("/api/leagues/{id:int}/files", async (int id, SportarrDbContext db, ILogger<Program> logger) =>
{
    logger.LogInformation("[LEAGUES] Getting all files for league ID: {LeagueId}", id);

    // Verify league exists
    var league = await db.Leagues.FindAsync(id);
    if (league == null)
    {
        logger.LogWarning("[LEAGUES] League not found: {LeagueId}", id);
        return Results.NotFound(new { error = "League not found" });
    }

    // Get all files for events in this league by querying EventFiles directly with join
    var files = await db.EventFiles
        .AsNoTracking()
        .Where(f => f.Exists && f.Event != null && f.Event.LeagueId == id)
        .Include(f => f.Event)
        .OrderByDescending(f => f.Event!.EventDate)
        .ThenBy(f => f.PartNumber)
        .Select(f => new
        {
            id = f.Id,
            eventId = f.EventId,
            eventTitle = f.Event!.Title,
            eventDate = f.Event.EventDate,
            season = f.Event.Season ?? "Unknown",
            filePath = f.FilePath,
            size = f.Size,
            quality = f.Quality,
            qualityScore = f.QualityScore,
            customFormatScore = f.CustomFormatScore,
            codec = MediaInfoNames.VideoCodec(f.Codec),
            source = f.Source,
            releaseGroup = f.ReleaseGroup,
            originalTitle = f.OriginalTitle,
            languages = MediaInfoNames.LanguageNames(f.Languages),
            indexerFlags = f.IndexerFlags,
            partName = f.PartName,
            partNumber = f.PartNumber,
            added = f.Added,
            exists = f.Exists,
            isParked = f.IsParked,
            fileName = Path.GetFileName(f.FilePath)
        })
        .ToListAsync();

    var totalSize = files.Sum(f => f.size);
    logger.LogInformation("[LEAGUES] Found {Count} files for league: {LeagueName}, Total size: {Size} bytes",
        files.Count, league.Name, totalSize);

    return Results.Ok(new
    {
        leagueId = id,
        leagueName = league.Name,
        totalFiles = files.Count,
        totalSize = totalSize,
        files = files
    });
});

// API: Download-client identifiers for a league's grabbed releases. Media
// lifecycle tools (Maintainerr) call this after deleting a league/season/event
// so they can remove the backing torrent/nzb from the download client, the way
// they already do for the *arr apps. Each row maps a grab to its event and its
// removal id (the torrent infohash, or the client download id for usenet), so a
// caller can remove only the downloads whose events it actually deleted.
//
// Superseded grabs (old releases replaced by an upgrade) are hidden by default
// since their file is already gone; pass includeSuperseded=true for the full
// ledger. Capped to keep the response bounded on large leagues.
app.MapGet("/api/leagues/{id:int}/download-history", async (int id, SportarrDbContext db, ILogger<Program> logger, bool includeSuperseded = false) =>
{
    logger.LogInformation("[LEAGUES] Getting download history for league ID: {LeagueId}", id);

    var league = await db.Leagues.FindAsync(id);
    if (league == null)
        return Results.NotFound(new { error = "League not found" });

    var query = db.GrabHistory
        .Join(db.Events.Where(e => e.LeagueId == id),
            g => g.EventId,
            e => e.Id,
            (g, e) => new { Grab = g, Event = e });

    if (!includeSuperseded)
        query = query.Where(x => !x.Grab.Superseded);

    var rows = await query
        .OrderByDescending(x => x.Grab.GrabbedAt)
        .Take(2000)
        .Select(x => new
        {
            eventId = x.Event.Id,
            eventExternalId = x.Event.ExternalId,
            seasonNumber = x.Event.SeasonNumber,
            title = x.Grab.Title,
            indexer = x.Grab.Indexer,
            protocol = x.Grab.Protocol,
            // The id the download client uses to remove the item: the torrent
            // infohash when present, otherwise the client download id (usenet).
            downloadId = x.Grab.TorrentInfoHash ?? x.Grab.DownloadId,
            torrentInfoHash = x.Grab.TorrentInfoHash,
            grabbedAt = x.Grab.GrabbedAt,
            wasImported = x.Grab.WasImported,
            fileExists = x.Grab.FileExists
        })
        .ToListAsync();

    return Results.Ok(rows);
});

// API: Get all files for a specific season in a league
app.MapGet("/api/leagues/{id:int}/seasons/{season}/files", async (int id, string season, SportarrDbContext db, ILogger<Program> logger) =>
{
    logger.LogInformation("[LEAGUES] Getting files for league ID: {LeagueId}, Season: {Season}", id, season);

    // Verify league exists
    var league = await db.Leagues.FindAsync(id);
    if (league == null)
    {
        logger.LogWarning("[LEAGUES] League not found: {LeagueId}", id);
        return Results.NotFound(new { error = "League not found" });
    }

    // Get all files for events in this league and season by querying EventFiles directly
    var files = await db.EventFiles
        .AsNoTracking()
        .Where(f => f.Exists && f.Event != null && f.Event.LeagueId == id && f.Event.Season == season)
        .Include(f => f.Event)
        .OrderByDescending(f => f.Event!.EventDate)
        .ThenBy(f => f.PartNumber)
        .Select(f => new
        {
            id = f.Id,
            eventId = f.EventId,
            eventTitle = f.Event!.Title,
            eventDate = f.Event.EventDate,
            season = f.Event.Season ?? "Unknown",
            filePath = f.FilePath,
            size = f.Size,
            quality = f.Quality,
            qualityScore = f.QualityScore,
            customFormatScore = f.CustomFormatScore,
            codec = MediaInfoNames.VideoCodec(f.Codec),
            source = f.Source,
            releaseGroup = f.ReleaseGroup,
            originalTitle = f.OriginalTitle,
            languages = MediaInfoNames.LanguageNames(f.Languages),
            indexerFlags = f.IndexerFlags,
            partName = f.PartName,
            partNumber = f.PartNumber,
            added = f.Added,
            exists = f.Exists,
            isParked = f.IsParked,
            fileName = Path.GetFileName(f.FilePath)
        })
        .ToListAsync();

    var totalSize = files.Sum(f => f.size);
    logger.LogInformation("[LEAGUES] Found {Count} files for league: {LeagueName}, Season: {Season}, Total size: {Size} bytes",
        files.Count, league.Name, season, totalSize);

    return Results.Ok(new
    {
        leagueId = id,
        leagueName = league.Name,
        season = season,
        totalFiles = files.Count,
        totalSize = totalSize,
        files = files
    });
});

// API: Get teams by external league ID (for Add League modal - before league is added to DB)
app.MapGet("/api/leagues/external/{externalId}/teams", async (string externalId, SportarrApiClient sportsDbClient, ILogger<Program> logger) =>
{
    logger.LogInformation("[LEAGUES] Getting teams for external league ID: {ExternalId}", externalId);

    // Fetch teams from Sportarr API
    var teams = await sportsDbClient.GetLeagueTeamsAsync(externalId);
    if (teams == null || !teams.Any())
    {
        logger.LogWarning("[LEAGUES] No teams found for external league ID: {ExternalId}", externalId);
        return Results.Ok(new List<object>()); // Return empty array instead of error
    }

    logger.LogInformation("[LEAGUES] Found {Count} teams for external league ID: {ExternalId}", teams.Count, externalId);
    return Results.Ok(teams);
});

app.MapGet("/api/leagues/external/{externalId}/team-selection", async (string externalId, SportarrApiClient sportsDbClient) =>
{
    var selection = await sportsDbClient.GetLeagueTeamSelectionAsync(externalId);
    return Results.Ok(new
    {
        teams = selection?.Teams ?? new List<Team>(),
        recentTeamIds = selection?._Meta?.RecentTeamIds ?? new List<string>()
    });
});

// API: Get motorsport session types for a league (based on league name)
// Used by the Add League modal to show which sessions can be monitored
app.MapGet("/api/motorsport/session-types", (string leagueName) =>
{
    var sessionTypes = EventPartDetector.GetMotorsportSessionTypes(leagueName);
    return Results.Ok(sessionTypes);
});

// API: Get the facet schema of a league, for example gender and discipline.
// The Add League modal shows one choice per dimension. 204 means the league
// has no facets.
app.MapGet("/api/leagues/facets", (string? sport, string? leagueName, string? externalId) =>
{
    var schema = EventFacets.GetSchema(sport, leagueName, externalId);
    if (schema == null) return Results.NoContent();
    return Results.Ok(new
    {
        schema.Id,
        Dimensions = schema.Dimensions.Select(d => new { d.Key, d.Label, d.Values })
    });
});

// API: Get fighting event types for a league (based on league name)
// Used by the Add League modal to show which event types can be monitored (UFC PPV, Fight Night, DWCS)
app.MapGet("/api/fighting/event-types", (string leagueName) =>
{
    var eventTypes = EventPartDetector.GetFightingEventTypes(leagueName);
    return Results.Ok(eventTypes);
});

// API: Get teams for a league (for team selection in Add League modal)
app.MapGet("/api/leagues/{id:int}/teams", async (int id, SportarrDbContext db, SportarrApiClient sportsDbClient, ILogger<Program> logger) =>
{
    logger.LogInformation("[LEAGUES] Getting teams for league ID: {LeagueId}", id);

    // Verify league exists
    var league = await db.Leagues.FindAsync(id);
    if (league == null)
    {
        logger.LogWarning("[LEAGUES] League not found: {LeagueId}", id);
        return Results.NotFound(new { error = "League not found" });
    }

    // Check if league has external ID (required for Sportarr API)
    if (string.IsNullOrEmpty(league.ExternalId))
    {
        logger.LogWarning("[LEAGUES] League missing external ID: {LeagueName}", league.Name);
        return Results.BadRequest(new { error = "League is missing Sportarr API external ID" });
    }

    // Fetch teams from Sportarr API
    var teams = await sportsDbClient.GetLeagueTeamsAsync(league.ExternalId);
    if (teams == null || !teams.Any())
    {
        logger.LogWarning("[LEAGUES] No teams found for league: {LeagueName}", league.Name);
        return Results.Ok(new List<object>()); // Return empty array instead of error
    }

    logger.LogInformation("[LEAGUES] Found {Count} teams for league: {LeagueName}", teams.Count, league.Name);
    return Results.Ok(teams);
});

// API: Update league (including monitor toggle)
app.MapPut("/api/leagues/{id:int}", async (int id, JsonElement body, SportarrDbContext db, FileRenameService fileRenameService, TaskService taskService, ConfigService configService, NotificationService notificationService, ILogger<Program> logger) =>
{
    var league = await db.Leagues.FindAsync(id);
    if (league == null)
    {
        return Results.NotFound(new { error = "League not found" });
    }

    var keepAllEventsTurnedOn = false;
    List<Event>? eventsToReconcile = null;
    // A setting that widens what the library should hold has to go and get it.
    // A scheduled sync walks current and future seasons only, so a season that
    // is over is never revisited, and the recalculation below only re-reads
    // events that are already stored.
    var reachWidened = false;

    // Log the raw request body for debugging
    logger.LogInformation("[LEAGUES] Updating league: {Name} (ID: {Id}), Request body properties: {Properties}",
        league.Name, id, string.Join(", ", body.EnumerateObject().Select(p => p.Name)));

    // Track what changed for event updates
    bool monitoredChanged = false;
    bool monitorTypeChanged = false;
    bool sessionTypesChanged = false;
    var oldMonitorType = league.MonitorType;

    // Update properties from JSON body
    if (body.TryGetProperty("monitored", out var monitoredProp))
    {
        var newMonitored = monitoredProp.GetBoolean();
        if (league.Monitored != newMonitored)
        {
            logger.LogInformation("[LEAGUES] Monitored changing from {Old} to {New}", league.Monitored, newMonitored);
            league.Monitored = newMonitored;
            monitoredChanged = true;
        }
        else
        {
            logger.LogDebug("[LEAGUES] Monitored unchanged: {Value}", league.Monitored);
        }
    }

    // Per-league DVR opt-out, independent from Monitored (#204). Only gates
    // the auto-scheduler - manual recordings stay available either way.
    if (body.TryGetProperty("enableDvr", out var enableDvrProp) &&
        (enableDvrProp.ValueKind == JsonValueKind.True || enableDvrProp.ValueKind == JsonValueKind.False))
    {
        var newEnableDvr = enableDvrProp.GetBoolean();
        if (league.EnableDvr != newEnableDvr)
        {
            logger.LogInformation("[LEAGUES] EnableDvr changing from {Old} to {New}", league.EnableDvr, newEnableDvr);
            league.EnableDvr = newEnableDvr;
        }
    }

    // Recording priority rank for DVR stream-slot conflicts (issue #504).
    // An event's rank is the highest of its home team, away team and this
    // league. Whole numbers 0-100; a field left out never resets a stored
    // value, the same as the other settings here.
    if (body.TryGetProperty("priority", out var priorityProp))
    {
        if (priorityProp.ValueKind != JsonValueKind.Number ||
            !priorityProp.TryGetInt32(out var newPriority) ||
            newPriority < 0 || newPriority > 100)
        {
            return Results.BadRequest(new { error = "priority must be a whole number between 0 and 100" });
        }
        if (league.Priority != newPriority)
        {
            logger.LogInformation("[LEAGUES] Priority changing from {Old} to {New}", league.Priority, newPriority);
            league.Priority = newPriority;
        }
    }

    var cascadeEventProfiles = false;

    if (body.TryGetProperty("qualityProfileId", out var qualityProp))
    {
        var newQualityProfileId = qualityProp.ValueKind == JsonValueKind.Null ? null : (int?)qualityProp.GetInt32();
        league.QualityProfileId = newQualityProfileId;
        logger.LogInformation("[LEAGUES] Updated quality profile ID to: {QualityProfileId}", league.QualityProfileId?.ToString() ?? "null");
        cascadeEventProfiles = true;
    }

    // Per-session-type quality profile overrides (JSON map of type name to
    // profile id). Sent as an object by the UI; stored as its JSON string.
    if (body.TryGetProperty("sessionTypeQualityProfiles", out var sessionQualityProp))
    {
        string? newMap = sessionQualityProp.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => sessionQualityProp.GetString(),
            JsonValueKind.Object => sessionQualityProp.GetRawText(),
            _ => null
        };
        // Normalize an empty object to null so "no overrides" has one spelling.
        if (newMap != null && (newMap.Trim() == "{}" || newMap.Trim().Length == 0))
        {
            newMap = null;
        }
        // Reject maps that don't parse or reference profiles that don't exist,
        // so events can never be stamped with a dangling profile id.
        if (newMap != null)
        {
            Dictionary<string, int>? parsedMap;
            try
            {
                parsedMap = JsonSerializer.Deserialize<Dictionary<string, int>>(newMap);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "sessionTypeQualityProfiles must be a JSON object of type name to quality profile id" });
            }
            if (parsedMap != null && parsedMap.Count > 0)
            {
                var referencedIds = parsedMap.Values.Where(v => v > 0).Distinct().ToList();
                var knownIds = await db.QualityProfiles
                    .Where(p => referencedIds.Contains(p.Id))
                    .Select(p => p.Id)
                    .ToListAsync();
                var missing = referencedIds.Except(knownIds).ToList();
                if (missing.Count > 0)
                {
                    return Results.BadRequest(new { error = $"sessionTypeQualityProfiles references unknown quality profile id(s): {string.Join(", ", missing)}" });
                }
            }
        }
        if (league.SessionTypeQualityProfiles != newMap)
        {
            logger.LogInformation("[LEAGUES] SessionTypeQualityProfiles changing from '{Old}' to '{New}'",
                league.SessionTypeQualityProfiles ?? "(none)", newMap ?? "(none)");
            league.SessionTypeQualityProfiles = newMap;
            cascadeEventProfiles = true;
        }
    }

    // Always apply quality profiles to ALL events in this league (monitored or
    // not) when the league profile or the per-session-type map changed. Events
    // whose title classifies to a mapped session/event type get that profile;
    // everything else gets the league profile. User can still override
    // individual events afterwards, but a league save cascades to all.
    if (cascadeEventProfiles)
    {
        var eventsToUpdate = await db.Events
            .Where(e => e.LeagueId == id)
            .ToListAsync();

        if (eventsToUpdate.Count > 0)
        {
            logger.LogInformation("[LEAGUES] Cascading quality profile {ProfileId} (with {MapState} session-type overrides) to {Count} events in league",
                league.QualityProfileId?.ToString() ?? "null",
                league.SessionTypeQualityProfiles == null ? "no" : "active",
                eventsToUpdate.Count);

            foreach (var evt in eventsToUpdate)
            {
                evt.QualityProfileId = SessionTypeQualityResolver.Resolve(league, evt.Title) ?? league.QualityProfileId;
                evt.LastUpdate = DateTime.UtcNow;
            }

            logger.LogInformation("[LEAGUES] Successfully updated quality profile for {Count} events", eventsToUpdate.Count);
        }
    }

    if (body.TryGetProperty("retentionDays", out var retentionProp))
    {
        var newRetentionDays = Math.Max(0, retentionProp.GetInt32());
        if (league.RetentionDays != newRetentionDays)
        {
            logger.LogInformation("[LEAGUES] RetentionDays changing from {Old} to {New} (0 = keep forever)",
                league.RetentionDays, newRetentionDays);
            league.RetentionDays = newRetentionDays;
        }
    }

    // Per-league automatic acquisition windows (issue #281). A field left
    // out never resets a stored value. Days are whole numbers of 0 or
    // more, 0 = unlimited; anything else is a bad request, not a clamp.
    if (body.TryGetProperty("automaticMissingEnabled", out var autoMissingProp) &&
        (autoMissingProp.ValueKind == JsonValueKind.True || autoMissingProp.ValueKind == JsonValueKind.False))
    {
        league.AutomaticMissingEnabled = autoMissingProp.GetBoolean();
    }

    if (body.TryGetProperty("automaticMissingMaxAgeDays", out var autoMissingAgeProp))
    {
        if (!TryReadWholeAgeDays(autoMissingAgeProp, out var autoMissingAgeDays, out var autoMissingAgeError))
            return Results.BadRequest(new { error = autoMissingAgeError });
        league.AutomaticMissingMaxAgeDays = autoMissingAgeDays;
    }

    if (body.TryGetProperty("automaticUpgradeEnabled", out var autoUpgradeProp) &&
        (autoUpgradeProp.ValueKind == JsonValueKind.True || autoUpgradeProp.ValueKind == JsonValueKind.False))
    {
        league.AutomaticUpgradeEnabled = autoUpgradeProp.GetBoolean();
    }

    if (body.TryGetProperty("automaticUpgradeMaxAgeDays", out var autoUpgradeAgeProp))
    {
        if (!TryReadWholeAgeDays(autoUpgradeAgeProp, out var autoUpgradeAgeDays, out var autoUpgradeAgeError))
            return Results.BadRequest(new { error = autoUpgradeAgeError });
        league.AutomaticUpgradeMaxAgeDays = autoUpgradeAgeDays;
    }

    // Per-session-type retention overrides (JSON map of type name to days).
    // Sent as an object by the UI; stored as its JSON string.
    if (body.TryGetProperty("sessionTypeRetentionDays", out var sessionRetentionProp))
    {
        string? newMap = sessionRetentionProp.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => sessionRetentionProp.GetString(),
            // Numbers, booleans and arrays fall through as raw text so
            // TryNormalize rejects them instead of storing a silent null.
            _ => sessionRetentionProp.GetRawText()
        };
        if (!SessionTypeRetentionResolver.TryNormalize(newMap, out var normalizedMap, out var retentionError))
        {
            return Results.BadRequest(new { error = retentionError });
        }
        if (league.SessionTypeRetentionDays != normalizedMap)
        {
            logger.LogInformation("[LEAGUES] SessionTypeRetentionDays changing from '{Old}' to '{New}'",
                league.SessionTypeRetentionDays ?? "(none)", normalizedMap ?? "(none)");
            league.SessionTypeRetentionDays = normalizedMap;
        }
    }

    if (body.TryGetProperty("monitorType", out var monitorTypeProp))
    {
        var monitorTypeStr = monitorTypeProp.GetString();
        if (Enum.TryParse<MonitorType>(monitorTypeStr, out var monitorType))
        {
            if (league.MonitorType != monitorType)
            {
                logger.LogInformation("[LEAGUES] MonitorType changing from {Old} to {New}", league.MonitorType, monitorType);
                league.MonitorType = monitorType;
                monitorTypeChanged = true;
            }
            else
            {
                logger.LogDebug("[LEAGUES] MonitorType unchanged: {Value}", league.MonitorType);
            }
        }
        else
        {
            logger.LogWarning("[LEAGUES] Failed to parse MonitorType: {Value}", monitorTypeStr);
        }
    }

    if (body.TryGetProperty("searchForMissingEvents", out var searchMissingProp))
    {
        league.SearchForMissingEvents = searchMissingProp.GetBoolean();
        logger.LogInformation("[LEAGUES] Updated search for missing events to: {SearchForMissingEvents}", league.SearchForMissingEvents);
    }

    if (body.TryGetProperty("searchForCutoffUnmetEvents", out var searchCutoffProp))
    {
        league.SearchForCutoffUnmetEvents = searchCutoffProp.GetBoolean();
        logger.LogInformation("[LEAGUES] Updated search for cutoff unmet events to: {SearchForCutoffUnmetEvents}", league.SearchForCutoffUnmetEvents);
    }

    if (body.TryGetProperty("monitoredParts", out var monitoredPartsProp))
    {
        var requestedParts = monitoredPartsProp.ValueKind == JsonValueKind.Null ? null : monitoredPartsProp.GetString();
        var restoreRequested = body.TryGetProperty("restorePrevious", out var restoreProp)
            && restoreProp.ValueKind == JsonValueKind.True;
        var restorePrevious = ApplyLeagueMonitoredParts(league, requestedParts, restoreRequested);
        logger.LogInformation("[LEAGUES] Updated monitored parts to: {MonitoredParts}", league.MonitoredParts ?? "all parts (default)");

        // Honor the frontend's "apply to existing events" checkbox.
        // Default to true if the field is missing for backwards compatibility — historic
        // behavior was to always cascade, so unchanged callers keep working.
        bool applyToEvents = true;
        if (body.TryGetProperty("applyMonitoredPartsToEvents", out var applyProp) &&
            applyProp.ValueKind == JsonValueKind.False)
        {
            applyToEvents = false;
        }

        var config = await configService.GetConfigAsync();
        var eventsToUpdate = await db.Events
            .Include(e => e.Files)
            .Where(e => e.LeagueId == id)
            .ToListAsync();

        if (applyToEvents)
        {
            // Cascade to ALL events of all types (PPV, Fight Night, Contender Series, etc.)
            // BuildPartStatuses on each event then renders only the parts that exist for that
            // event type, so a Fight Night event with "Main Card,Prelims,Early Prelims" stored
            // shows just Main Card and Prelims (which is correct).
            if (eventsToUpdate.Count > 0)
            {
                logger.LogInformation("[LEAGUES] Cascading monitored parts to {Count} events: {Parts}",
                    eventsToUpdate.Count, league.MonitoredParts ?? "all parts");

                foreach (var evt in eventsToUpdate)
                {
                    CascadeMonitoredParts(league, evt, restorePrevious);
                    evt.LastUpdate = DateTime.UtcNow;
                }

                logger.LogInformation("[LEAGUES] Successfully updated monitored parts for {Count} events", eventsToUpdate.Count);
            }
        }
        else
        {
            logger.LogInformation("[LEAGUES] applyMonitoredPartsToEvents=false — league-level parts updated, existing events untouched");
        }

        foreach (var evt in eventsToUpdate)
            evt.HasFile = EventPartDetector.AreAllMonitoredPartsPresent(evt, config.EnableMultiPartEpisodes, league);
        // Files move only after every check passed and the change is saved.
        eventsToReconcile = eventsToUpdate;
    }

    // Handle monitored session types for motorsport leagues (currently only F1)
    if (body.TryGetProperty("monitoredSessionTypes", out var sessionTypesProp))
    {
        var newSessionTypes = sessionTypesProp.ValueKind == JsonValueKind.Null ? null : sessionTypesProp.GetString();
        if (league.MonitoredSessionTypes != newSessionTypes)
        {
            logger.LogInformation("[LEAGUES] MonitoredSessionTypes changing from '{Old}' to '{New}'",
                league.MonitoredSessionTypes ?? "(all)", newSessionTypes ?? "(all)");
            league.MonitoredSessionTypes = newSessionTypes;
            sessionTypesChanged = true;
        }
        else
        {
            logger.LogDebug("[LEAGUES] MonitoredSessionTypes unchanged: {Value}", league.MonitoredSessionTypes ?? "(all)");
        }
    }

    // Track if event types changed for UFC-style fighting leagues
    bool eventTypesChanged = false;
    if (body.TryGetProperty("monitoredEventTypes", out var eventTypesProp))
    {
        var newEventTypes = eventTypesProp.ValueKind == JsonValueKind.Null ? null : eventTypesProp.GetString();
        if (league.MonitoredEventTypes != newEventTypes)
        {
            logger.LogInformation("[LEAGUES] MonitoredEventTypes changing from '{Old}' to '{New}'",
                league.MonitoredEventTypes ?? "(all)", newEventTypes ?? "(all)");
            league.MonitoredEventTypes = newEventTypes;
            eventTypesChanged = true;
        }
        else
        {
            logger.LogDebug("[LEAGUES] MonitoredEventTypes unchanged: {Value}", league.MonitoredEventTypes ?? "(all)");
        }
    }

    // Facet rules, for example gender and discipline in alpine skiing. The UI
    // sends a JSON string. A raw array is accepted too.
    bool facetsChanged = false;
    if (body.TryGetProperty("monitoredFacets", out var facetsProp))
    {
        if (facetsProp.ValueKind is not (JsonValueKind.Null or JsonValueKind.String or JsonValueKind.Array))
        {
            return Results.BadRequest(new { error = "monitoredFacets must be a JSON list of rules" });
        }
        string? requestedFacets = facetsProp.ValueKind switch
        {
            JsonValueKind.String => facetsProp.GetString(),
            JsonValueKind.Array => facetsProp.GetRawText(),
            _ => null
        };
        var normalizedFacets = EventFacets.NormalizeForLeague(league.Sport, league.Name, league.ExternalId,
            requestedFacets, league.MonitoredFacets, out var facetsError);
        if (facetsError != null)
        {
            return Results.BadRequest(new { error = facetsError });
        }
        if (league.MonitoredFacets != normalizedFacets)
        {
            logger.LogInformation("[LEAGUES] MonitoredFacets changing from '{Old}' to '{New}'",
                league.MonitoredFacets ?? "(all)", normalizedFacets ?? "(all)");
            league.MonitoredFacets = normalizedFacets;
            facetsChanged = true;
        }
    }

    // Which end of a season the event list starts at. Display only. No
    // resync, because it changes nothing about which events the league holds.
    if (body.TryGetProperty("eventSortOrder", out var sortOrderProp) &&
        sortOrderProp.ValueKind == JsonValueKind.String)
    {
        var requested = sortOrderProp.GetString();
        var newSortOrder = string.Equals(requested, "asc", StringComparison.OrdinalIgnoreCase) ? "asc" : "desc";
        if (league.EventSortOrder != newSortOrder)
        {
            logger.LogInformation("[LEAGUES] EventSortOrder changing from {Old} to {New}", league.EventSortOrder, newSortOrder);
            league.EventSortOrder = newSortOrder;
        }
    }

    // Special-event monitoring opt-ins: finals/championships and playoff
    // rounds bypassing the monitored-team filter. Changing either flag
    // affects which events the next sync admits, so both count as an
    // event-affecting change (rides the same resync trigger as event types).
    if (body.TryGetProperty("monitorFinals", out var monitorFinalsProp) &&
        (monitorFinalsProp.ValueKind == JsonValueKind.True || monitorFinalsProp.ValueKind == JsonValueKind.False))
    {
        var newMonitorFinals = monitorFinalsProp.GetBoolean();
        if (league.MonitorFinals != newMonitorFinals ||
            (!body.TryGetProperty("finalTeamMode", out _) &&
             league.FinalTeamMode != (newMonitorFinals ? SpecialEventTeamMode.AllTeams : SpecialEventTeamMode.Off)))
        {
            logger.LogInformation("[LEAGUES] MonitorFinals changing from {Old} to {New}", league.MonitorFinals, newMonitorFinals);
            league.MonitorFinals = newMonitorFinals;
            league.FinalTeamMode = newMonitorFinals ? SpecialEventTeamMode.AllTeams : SpecialEventTeamMode.Off;
            eventTypesChanged = true;
            reachWidened |= newMonitorFinals;
        }
    }
    if (body.TryGetProperty("monitorPlayoffs", out var monitorPlayoffsProp) &&
        (monitorPlayoffsProp.ValueKind == JsonValueKind.True || monitorPlayoffsProp.ValueKind == JsonValueKind.False))
    {
        var newMonitorPlayoffs = monitorPlayoffsProp.GetBoolean();
        if (league.MonitorPlayoffs != newMonitorPlayoffs ||
            (!body.TryGetProperty("playoffTeamMode", out _) &&
             league.PlayoffTeamMode != (newMonitorPlayoffs ? SpecialEventTeamMode.AllTeams : SpecialEventTeamMode.Off)))
        {
            logger.LogInformation("[LEAGUES] MonitorPlayoffs changing from {Old} to {New}", league.MonitorPlayoffs, newMonitorPlayoffs);
            league.MonitorPlayoffs = newMonitorPlayoffs;
            league.PlayoffTeamMode = newMonitorPlayoffs ? SpecialEventTeamMode.AllTeams : SpecialEventTeamMode.Off;
            eventTypesChanged = true;
            reachWidened |= newMonitorPlayoffs;
        }
    }
    if (body.TryGetProperty("monitorPreseason", out var monitorPreseasonProp) &&
        (monitorPreseasonProp.ValueKind == JsonValueKind.True || monitorPreseasonProp.ValueKind == JsonValueKind.False))
    {
        var newMonitorPreseason = monitorPreseasonProp.GetBoolean();
        if (league.MonitorPreseason != newMonitorPreseason ||
            (!body.TryGetProperty("preseasonTeamMode", out _) &&
             league.PreseasonTeamMode != (newMonitorPreseason ? SpecialEventTeamMode.AllTeams : SpecialEventTeamMode.Off)))
        {
            logger.LogInformation("[LEAGUES] MonitorPreseason changing from {Old} to {New}", league.MonitorPreseason, newMonitorPreseason);
            league.MonitorPreseason = newMonitorPreseason;
            league.PreseasonTeamMode = newMonitorPreseason ? SpecialEventTeamMode.AllTeams : SpecialEventTeamMode.Off;
            eventTypesChanged = true;
            reachWidened |= newMonitorPreseason;
        }
    }

    foreach (var (property, currentMode, apply) in new (string Property, SpecialEventTeamMode Current,
        Action<SpecialEventTeamMode> Apply)[]
    {
        ("finalTeamMode", league.FinalTeamMode, mode => { league.FinalTeamMode = mode; league.MonitorFinals = mode == SpecialEventTeamMode.AllTeams; }),
        ("playoffTeamMode", league.PlayoffTeamMode, mode => { league.PlayoffTeamMode = mode; league.MonitorPlayoffs = mode == SpecialEventTeamMode.AllTeams; }),
        ("preseasonTeamMode", league.PreseasonTeamMode, mode => { league.PreseasonTeamMode = mode; league.MonitorPreseason = mode == SpecialEventTeamMode.AllTeams; })
    })
    {
        if (!body.TryGetProperty(property, out var modeProp)) continue;
        if (modeProp.ValueKind != JsonValueKind.String ||
            !Enum.TryParse<SpecialEventTeamMode>(modeProp.GetString(), true, out var newMode) ||
            !Enum.IsDefined(newMode))
        {
            return Results.BadRequest(new { error = $"Invalid {property}" });
        }
        if (currentMode == newMode) continue;
        apply(newMode);
        eventTypesChanged = true;
        reachWidened = true;
    }

    // How far back those toggles reach. It decides which events the next sync
    // admits just as the toggles themselves do, so it rides the same resync.
    if (body.TryGetProperty("specialEventsMonitorType", out var specialReachProp) &&
        specialReachProp.ValueKind == JsonValueKind.String &&
        Enum.TryParse<MonitorType>(specialReachProp.GetString(), ignoreCase: true, out var newSpecialReach))
    {
        if (league.SpecialEventsMonitorType != newSpecialReach)
        {
            logger.LogInformation("[LEAGUES] SpecialEventsMonitorType changing from {Old} to {New}",
                league.SpecialEventsMonitorType, newSpecialReach);
            league.SpecialEventsMonitorType = newSpecialReach;
            eventTypesChanged = true;
            reachWidened = true;
        }
    }

    // Showing every event changes what the sync writes, not what is
    // monitored, so no event re-monitoring is triggered here. Turning it off
    // lets the sync's out-of-filter cleanup remove the extra events again.
    if (body.TryGetProperty("keepAllEvents", out var keepAllEventsProp) &&
        (keepAllEventsProp.ValueKind == JsonValueKind.True || keepAllEventsProp.ValueKind == JsonValueKind.False))
    {
        var newKeepAllEvents = keepAllEventsProp.GetBoolean();
        if (league.KeepAllEvents != newKeepAllEvents)
        {
            logger.LogInformation("[LEAGUES] KeepAllEvents changing from {Old} to {New}", league.KeepAllEvents, newKeepAllEvents);
            league.KeepAllEvents = newKeepAllEvents;
            // Turning it on must go and get the events the team filter kept
            // out, the same way a changed team set does. Nothing else
            // re-fetches them, so the setting would look broken until the
            // next daily sync. Turning it off leaves them, and the edit
            // dialog offers to remove them.
            keepAllEventsTurnedOn = newKeepAllEvents;
        }
    }

    // Extra names the league is known by. Release matching already reads
    // these, but with no way to set one, a release carrying a sponsor-branded
    // name that upstream metadata does not list was simply missed.
    if (body.TryGetProperty("alternateName", out var alternateNameProp) &&
        (alternateNameProp.ValueKind == JsonValueKind.String || alternateNameProp.ValueKind == JsonValueKind.Null))
    {
        var newAlternateName = alternateNameProp.ValueKind == JsonValueKind.Null
            ? null
            : alternateNameProp.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(newAlternateName)) newAlternateName = null;
        if (league.AlternateName != newAlternateName)
        {
            logger.LogInformation("[LEAGUES] AlternateName changing for {Name}", league.Name);
            league.AlternateName = newAlternateName;
        }
    }

    // Allow Highlights releases: affects future release matching only, no
    // event re-monitoring needed.
    if (body.TryGetProperty("allowHighlights", out var allowHighlightsProp) &&
        (allowHighlightsProp.ValueKind == JsonValueKind.True || allowHighlightsProp.ValueKind == JsonValueKind.False))
    {
        var newAllowHighlights = allowHighlightsProp.GetBoolean();
        if (league.AllowHighlights != newAllowHighlights)
        {
            logger.LogInformation("[LEAGUES] AllowHighlights changing from {Old} to {New}", league.AllowHighlights, newAllowHighlights);
            league.AllowHighlights = newAllowHighlights;
        }
    }

    // Handle custom search query template
    if (body.TryGetProperty("searchQueryTemplate", out var searchTemplateProp))
    {
        // One template per line. Normalizing on save keeps blank lines,
        // stray whitespace, and duplicates out of the stored value, so every
        // reader sees the same list.
        var submittedTemplate = searchTemplateProp.ValueKind == JsonValueKind.Null
            ? null
            : searchTemplateProp.GetString();

        // Refuse rather than truncate. Normalizing alone would drop the
        // extras and the user would never learn their templates vanished.
        var submittedCount = SearchTemplateList.CountDistinct(submittedTemplate);
        if (submittedCount > SearchTemplateList.MaxTemplates)
        {
            return Results.BadRequest(new
            {
                error = $"A league can hold at most {SearchTemplateList.MaxTemplates} search templates, and {submittedCount} were sent. " +
                        "Each template searches every indexer once per event, so remove some lines and save again."
            });
        }

        var newTemplate = submittedTemplate == null ? null : SearchTemplateList.Normalize(submittedTemplate);
        if (league.SearchQueryTemplate != newTemplate)
        {
            logger.LogInformation("[LEAGUES] SearchQueryTemplate changing from '{Old}' to '{New}'",
                league.SearchQueryTemplate ?? "(default)", newTemplate ?? "(default)");
            league.SearchQueryTemplate = newTemplate;
        }
        else
        {
            logger.LogDebug("[LEAGUES] SearchQueryTemplate unchanged: {Value}", league.SearchQueryTemplate ?? "(default)");
        }
    }

    if (body.TryGetProperty("tags", out var tagsProp))
    {
        league.Tags = System.Text.Json.JsonSerializer.Deserialize<List<int>>(tagsProp.GetRawText()) ?? new();
        db.Entry(league).Property(l => l.Tags).IsModified = true;
        logger.LogInformation("[LEAGUES] Updated tags to: [{Tags}]", string.Join(", ", league.Tags));
    }

    // Determine if we need to recalculate event monitoring
    // This happens when: monitored, monitorType, sessionTypes, eventTypes or facets changes
    bool needsEventUpdate = monitoredChanged || monitorTypeChanged || sessionTypesChanged || eventTypesChanged || facetsChanged;
    logger.LogInformation("[LEAGUES] Event update needed: {Needed} (monitoredChanged={MC}, monitorTypeChanged={MTC}, sessionTypesChanged={STC}, eventTypesChanged={ETC}, facetsChanged={FC})",
        needsEventUpdate, monitoredChanged, monitorTypeChanged, sessionTypesChanged, eventTypesChanged, facetsChanged);

    if (needsEventUpdate)
    {
        var allEvents = await db.Events
            .Where(e => e.LeagueId == id)
            .ToListAsync();

        logger.LogInformation("[LEAGUES] Recalculating monitoring for {Count} events in league {Name}", allEvents.Count, league.Name);

        if (allEvents.Count > 0)
        {
            var currentSeason = DateTime.UtcNow.Year.ToString();
            int monitoredCount = 0;
            int unmonitoredCount = 0;
            int unchangedCount = 0;

            // SpecialsOnly classification needs to know which bare
            // stage-size rounds are real knockout stages per season (see
            // SpecialEventClassifier.ComputeCupStageSizes). Computed once
            // per season here so the per-event loop stays cheap. Teamless
            // sports skip the title-keyword fallback, mirroring the
            // sync-time logic.
            var cupStageSizesBySeason = allEvents
                .GroupBy(e => e.Season ?? "")
                .ToDictionary(g => g.Key, g => SpecialEventClassifier.ComputeCupStageSizes(g.Select(e => e.Round)));
            var isTeamlessSport = LeagueSportRules.IsTeamlessSport(league.Sport, league.Name, league.SportFormat);

            // A KeepAllEvents league stores games with none of the user's
            // teams in them. Every other league deletes those at sync, so
            // this loop never met one and needed no team test. Without it,
            // saving any league setting would monitor the whole league and
            // start searching for it.
            // Loaded here rather than off the league: this handler fetches
            // the league with FindAsync, so its MonitoredTeams are empty and
            // the gate would silently pass everything.
            var recalcTeamIds = isTeamlessSport
                ? new HashSet<string>()
                : (await db.LeagueTeams
                    .Where(lt => lt.LeagueId == id && lt.Monitored && lt.Team != null && lt.Team.ExternalId != null)
                    .Select(lt => lt.Team!.ExternalId!)
                    .ToListAsync()).ToHashSet();

            foreach (var evt in allEvents)
            {
                // Base monitoring: is the league monitored?
                //
                // A person who picked this game overrode the team selection,
                // and that is the only rule they overrode. So it stands in for
                // the team side alone, and every other rule below still
                // applies. Switching the whole league off still switches it
                // off, and switching it back on brings the picked games back
                // with it, which is what makes the claim worth keeping.
                var handPicked = evt.ManuallyMonitored;
                bool shouldMonitor = league.Monitored
                    && (handPicked
                        || LeagueEventSyncService.IsInsideTeamSelection(evt, league, recalcTeamIds,
                            cupStageSizesBySeason[evt.Season ?? ""]));

                // Which season rule applies, and how far the special-event
                // toggles reach past it, is one decision and it lives in one
                // place. This used to be a second copy of it here, which then
                // had to be kept in step by hand and was not: the reach the
                // league now carries was ignored on save, so saving a league
                // put back the very championships the setting had just been
                // narrowed to exclude.
                //
                // The latest season is passed as the current one, which is
                // what this path already did.
                if (shouldMonitor)
                {
                    shouldMonitor = LeagueEventSyncService.ShouldMonitorEvent(
                        league, evt.EventDate, evt.Season, currentSeason, currentSeason,
                        evt.Round, evt.Title, cupStageSizesBySeason[evt.Season ?? ""], evt.HasLaterSeasonFinal,
                        manualOverride: handPicked);
                }

                // Apply motorsport session type filter (only for F1 currently)
                // Note: null = all sessions, "" = no sessions, "Race,Qualifying" = specific sessions
                if (shouldMonitor && LeagueSportRules.IsMotorsport(league.Sport) && league.MonitoredSessionTypes != null)
                {
                    var isSessionMonitored = EventPartDetector.IsMotorsportSessionMonitored(evt.Title, league.Name, league.MonitoredSessionTypes);
                    logger.LogDebug("[LEAGUES] Event '{Title}': session type filter applied, monitored = {IsMonitored} (filter: '{Filter}')",
                        evt.Title, isSessionMonitored, league.MonitoredSessionTypes);
                    shouldMonitor = isSessionMonitored;
                }

                // Apply the facet rules (gender, discipline, ...). Null = all events.
                // A change to the rules applies them to every event. This also
                // turns off an excluded event that the user monitored by hand.
                // This is intentional, because the new rules are the newer
                // choice. The next sync monitors
                // followed-athlete events again (see LeagueEventSyncService).
                // A save that keeps the rules never newly monitors an excluded
                // event. It keeps the monitored state that the event has now.
                if (shouldMonitor && !EventFacets.IsMonitored(league, evt.Title))
                {
                    shouldMonitor = facetsChanged ? false : evt.Monitored;
                    logger.LogDebug("[LEAGUES] Event '{Title}': facet rules exclude it, monitored = {IsMonitored} (rules: '{Rules}')",
                        evt.Title, shouldMonitor, league.MonitoredFacets);
                }

                // Apply UFC-style fighting event type filter (PPV, FightNight, ContenderSeries)
                // Note: null = all event types, "" = no event types, "PPV,FightNight" = specific types
                if (shouldMonitor && EventPartDetector.IsFightingSport(league.Sport) && league.MonitoredEventTypes != null)
                {
                    // Only apply if this league has event type definitions (UFC-style)
                    var availableTypes = EventPartDetector.GetFightingEventTypes(league.Name);
                    if (availableTypes.Count > 0)
                    {
                        var isEventTypeMonitored = EventPartDetector.IsFightingEventTypeMonitored(evt.Title, league.MonitoredEventTypes, league.Name);
                        logger.LogDebug("[LEAGUES] Event '{Title}': event type filter applied, monitored = {IsMonitored} (filter: '{Filter}')",
                            evt.Title, isEventTypeMonitored, league.MonitoredEventTypes);
                        shouldMonitor = isEventTypeMonitored;
                    }
                }

                // Update if changed
                if (evt.Monitored != shouldMonitor)
                {
                    logger.LogDebug("[LEAGUES] Event '{Title}' monitoring changing from {Old} to {New}", evt.Title, evt.Monitored, shouldMonitor);
                    evt.Monitored = shouldMonitor;
                    evt.LastUpdate = DateTime.UtcNow;
                    if (shouldMonitor) monitoredCount++;
                    else unmonitoredCount++;
                }
                else
                {
                    unchangedCount++;
                }
            }

            logger.LogInformation("[LEAGUES] Event monitoring updated: {Monitored} now monitored, {Unmonitored} now unmonitored, {Unchanged} unchanged",
                monitoredCount, unmonitoredCount, unchangedCount);
        }

        // If session types changed for motorsports, recalculate episode numbers
        // This ensures episodes are numbered correctly when sessions are added/removed
        if (sessionTypesChanged && LeagueSportRules.IsMotorsport(league.Sport))
        {
            logger.LogInformation("[LEAGUES] Session types changed - recalculating episode numbers for all seasons");

            // Get all unique seasons in this league
            var seasons = await db.Events
                .Where(e => e.LeagueId == id && !string.IsNullOrEmpty(e.Season))
                .Select(e => e.Season)
                .Distinct()
                .ToListAsync();

            int totalRenumbered = 0;
            foreach (var season in seasons)
            {
                if (!string.IsNullOrEmpty(season))
                {
                    var renumbered = await fileRenameService.RecalculateEpisodeNumbersAsync(id, season);
                    totalRenumbered += renumbered;
                }
            }

            logger.LogInformation("[LEAGUES] Recalculated episode numbers: {Count} events renumbered across {SeasonCount} seasons",
                totalRenumbered, seasons.Count);

            // Rename files for events that have files (to reflect new episode numbers)
            if (totalRenumbered > 0)
            {
                var eventsWithFiles = await db.Events
                    .Include(e => e.Files)
                    .Where(e => e.LeagueId == id && e.Files.Any())
                    .ToListAsync();

                int totalFilesRenamed = 0;
                foreach (var evt in eventsWithFiles)
                {
                    var renamedCount = await fileRenameService.RenameEventFilesAsync(evt.Id);
                    totalFilesRenamed += renamedCount;
                }

                if (totalFilesRenamed > 0)
                {
                    logger.LogInformation("[LEAGUES] Renamed {Count} files to reflect new episode numbers",
                        totalFilesRenamed);
                }
            }
        }
    }
    else
    {
        logger.LogInformation("[LEAGUES] No event update needed - no monitoring-related settings changed");
    }

    league.LastUpdate = DateTime.UtcNow;
    await db.SaveChangesAsync();
    // The change is saved. Now the files follow each event's mode.
    if (eventsToReconcile != null)
    {
        await FileParking.ReconcileAndSaveAsync(db, eventsToReconcile,
            (await configService.GetConfigAsync()).EnableMultiPartEpisodes, notificationService, logger);
    }

    if (keepAllEventsTurnedOn || reachWidened)
    {
        var refreshAlreadyQueued = await db.Tasks.AnyAsync(t =>
            t.CommandName == "RefreshLeague" &&
            t.Status == Sportarr.Api.Models.TaskStatus.Queued &&
            t.Body != null && t.Body.Contains($"\"leagueId\":{league.Id},"));
        if (refreshAlreadyQueued)
        {
            logger.LogInformation("[LEAGUES] {Name} needs the seasons walked again; a league refresh is already queued and will apply it", league.Name);
        }
        else
        {
            logger.LogInformation("[LEAGUES] Settings widened for {Name} - queueing deep sync to bring in the events the filter kept out, past seasons included", league.Name);
            var showAllSyncBody = JsonSerializer.Serialize(new { leagueId = league.Id, scope = "full" });
            await taskService.QueueTaskAsync($"Deep Sync {league.Name}", "RefreshLeague", priority: 0, body: showAllSyncBody);
        }
    }

    logger.LogInformation("[LEAGUES] Successfully updated league: {Name}", league.Name);
    return Results.Ok(LeagueResponse.FromLeague(league));
});

// API: Scan league folder for untracked video files
// Creates PendingImport records for manual approval
app.MapPost("/api/leagues/{id:int}/scan", async (int id, SportarrDbContext db, ImportMatchingService importMatchingService, ConfigService configService, ILogger<Program> logger) =>
{
    var league = await db.Leagues.FindAsync(id);
    if (league == null)
        return Results.NotFound(new { error = "League not found" });
    var recycleBin = (await configService.GetConfigAsync()).RecycleBin;

    // Root folders live in the RootFolders table — the single source of truth
    // the UI writes to and what every path (health check, league add, imports)
    // reads.
    var rootFolders = await db.RootFolders.ToListAsync();
    if (rootFolders.Count == 0)
        return Results.BadRequest(new { error = "No root folders configured. Go to Settings > Media Management to add a root folder." });

    // Still load settings for the league-folder naming format (defaulting if
    // the settings row doesn't exist yet).
    var settings = await db.MediaManagementSettings.FirstOrDefaultAsync();
    var leagueFolderFormat = string.IsNullOrEmpty(settings?.LeagueFolderFormat)
        ? "{Series}"
        : settings.LeagueFolderFormat;

    var videoExtensions = new HashSet<string>(SupportedExtensions.Video, StringComparer.OrdinalIgnoreCase);

    // Build set of already tracked file paths, remembering which event owns
    // each path so a skipped file can be explained (a file can be tracked by
    // an event OTHER than the one its name suggests, e.g. after upstream
    // episode renumbering, and that otherwise looks like a scan that "missed"
    // the file).
    var trackedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var trackedOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var eventPathRows = await db.Events.AsNoTracking()
        .Where(e => !string.IsNullOrEmpty(e.FilePath))
        .Select(e => new { Path = e.FilePath!, e.Title }).ToListAsync();
    foreach (var row in eventPathRows)
    {
        trackedPaths.Add(row.Path);
        trackedOwners.TryAdd(row.Path, row.Title);
    }

    var eventFileRows = await db.EventFiles.AsNoTracking()
        .Select(ef => new { ef.FilePath, Title = ef.Event != null ? ef.Event.Title : null }).ToListAsync();
    foreach (var row in eventFileRows)
    {
        trackedPaths.Add(row.FilePath);
        if (row.Title != null) trackedOwners.TryAdd(row.FilePath, row.Title);
    }

    var pendingRecords = await db.PendingImports
        .Select(pi => new { pi.FilePath, pi.Status }).ToListAsync();
    var pendingPaths = new HashSet<string>(
        pendingRecords.Select(pi => pi.FilePath), StringComparer.OrdinalIgnoreCase);
    // An ignored download can be a folder. Skip the files below it too,
    // as the disk scan and the file watcher do.
    var ignoredPaths = pendingRecords.Where(pi => pi.Status == PendingImportStatus.Ignored)
        .Select(pi => DownloadPathSafety.Normalize(pi.FilePath)).OfType<string>()
        .ToHashSet(DownloadPathSafety.Comparer);

    // Blocklist suppresses re-discovery of paths the user has rejected via
    // /api/pending-imports/{id}/reject or /remove-from-client.
    var blocklistedPaths = new HashSet<string>(
        await db.Blocklist
            .Where(b => b.FilePath != null)
            .Select(b => b.FilePath!).ToListAsync(),
        StringComparer.OrdinalIgnoreCase);

    var pendingImports = new List<(PendingImport Import, ImportSuggestion? Suggestion)>();
    var leagueFolderName = leagueFolderFormat.Replace("{Series}", league.Name);

    // Skip-reason counters. A scan that reports "0 new files" while the user
    // can see untracked-looking files in the folder is a dead end unless it
    // says WHY each file was skipped (already tracked by some event, already
    // waiting in the import queue, or blocklisted by an earlier rejection).
    var skippedTracked = 0;
    var skippedPending = 0;
    var skippedBlocklisted = 0;

    foreach (var rootFolder in rootFolders)
    {
        // Scan league-specific folder within root folder
        var leaguePath = Path.Combine(rootFolder.Path, leagueFolderName);
        if (!Directory.Exists(leaguePath))
        {
            logger.LogDebug("[League Scan] League folder not found: {Path}", leaguePath);
            continue;
        }

        try
        {
            var files = LibraryPathFilter.FilterExcluded(
                Directory.EnumerateFiles(leaguePath, "*.*", SearchOption.AllDirectories)
                    .Where(f => videoExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())),
                recycleBin);

            foreach (var filePath in files)
            {
                if (trackedPaths.Contains(filePath))
                {
                    skippedTracked++;
                    logger.LogDebug("[League Scan] Skipping {File}: already tracked by event '{Owner}'",
                        Path.GetFileName(filePath), trackedOwners.GetValueOrDefault(filePath, "(unknown)"));
                    continue;
                }
                if (ignoredPaths.Count > 0 && DownloadPathSafety.FileAndAncestors(filePath).Any(ignoredPaths.Contains))
                {
                    skippedPending++;
                    logger.LogInformation("[League Scan] Skipping {File}: it belongs to an ignored download (Activity > Blocklist)",
                        Path.GetFileName(filePath));
                    continue;
                }
                if (pendingPaths.Contains(filePath))
                {
                    skippedPending++;
                    logger.LogInformation("[League Scan] Skipping {File}: already waiting in the import queue (Activity > Import)",
                        Path.GetFileName(filePath));
                    continue;
                }
                if (blocklistedPaths.Contains(filePath))
                {
                    skippedBlocklisted++;
                    logger.LogWarning("[League Scan] Skipping {File}: previously rejected and blocklisted; remove it from the Blocklist to rediscover it",
                        Path.GetFileName(filePath));
                    continue;
                }

                try
                {
                    var fileInfo = new FileInfo(filePath);
                    var filename = fileInfo.Name;

                    // Use ImportMatchingService for proper matching
                    var suggestion = await importMatchingService.FindBestMatchAsync(Path.GetFileNameWithoutExtension(filename), filePath);

                    // Detect quality
                    string? quality = suggestion?.Quality;
                    if (string.IsNullOrEmpty(quality))
                    {
                        var fn = filename.ToUpperInvariant();
                        if (fn.Contains("2160P") || fn.Contains("4K")) quality = "2160p";
                        else if (fn.Contains("1080P")) quality = "1080p";
                        else if (fn.Contains("720P")) quality = "720p";
                        else if (fn.Contains("480P")) quality = "480p";
                    }

                    var pendingImport = new PendingImport
                    {
                        DownloadClientId = null,
                        DownloadId = $"disk-{Guid.NewGuid():N}",
                        Title = filename,
                        FilePath = filePath,
                        Size = fileInfo.Length,
                        Quality = quality,
                        SuggestedEventId = suggestion?.EventId,
                        SuggestedPart = suggestion?.Part,
                        SuggestionConfidence = suggestion?.Confidence ?? 0,
                        Detected = DateTime.UtcNow,
                        Status = PendingImportStatus.Pending
                    };

                    db.PendingImports.Add(pendingImport);
                    pendingPaths.Add(filePath);
                    pendingImports.Add((pendingImport, suggestion));

                    logger.LogInformation("[League Scan] Discovered: {File} → {Event} ({Confidence}%)",
                        filename, suggestion?.EventTitle ?? "no match", suggestion?.Confidence ?? 0);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "[League Scan] Error processing file: {Path}", filePath);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[League Scan] Error scanning folder: {Path}", leaguePath);
        }
    }

    if (pendingImports.Count > 0)
        await db.SaveChangesAsync(); // IDs are now assigned

    logger.LogInformation("[League Scan] Scan complete for {League}: {Count} new files discovered (skipped: {Tracked} already tracked, {Pending} in import queue, {Blocklisted} blocklisted)",
        league.Name, pendingImports.Count, skippedTracked, skippedPending, skippedBlocklisted);

    // Build response: newly discovered files + existing pending imports in league folders
    var allFiles = pendingImports.Select(p => new
    {
        id = p.Import.Id,
        title = p.Import.Title,
        filePath = p.Import.FilePath,
        size = p.Import.Size,
        quality = p.Import.Quality,
        suggestedEventId = p.Import.SuggestedEventId,
        suggestedEventTitle = p.Suggestion?.EventTitle,
        suggestedLeague = p.Suggestion?.League,
        suggestionConfidence = PendingImportResponse.ShownConfidence(p.Import.SuggestionConfidence),
        part = p.Suggestion?.Part
    }).ToList();

    // Include existing pending imports whose files are in this league's folders
    if (pendingPaths.Count > 0)
    {
        var leagueFolders = new List<string>();
        foreach (var rootFolder in rootFolders)
        {
            var lp = Path.Combine(rootFolder.Path, leagueFolderName);
            if (Directory.Exists(lp)) leagueFolders.Add(lp);
        }

        var existingPending = await db.PendingImports
            .AsNoTracking()
            .Where(pi => pi.Status == PendingImportStatus.Pending)
            .Include(pi => pi.SuggestedEvent)
            .ToListAsync();

        var existingInLeague = existingPending
            .Where(pi => leagueFolders.Any(lf => pi.FilePath.StartsWith(lf, StringComparison.OrdinalIgnoreCase)))
            .Where(pi => !allFiles.Any(f => f.id == pi.Id)) // exclude already-added new ones
            .Select(pi => new
            {
                id = pi.Id,
                title = pi.Title,
                filePath = pi.FilePath,
                size = pi.Size,
                quality = pi.Quality,
                suggestedEventId = pi.SuggestedEventId,
                suggestedEventTitle = pi.SuggestedEvent?.Title,
                suggestedLeague = (string?)null,
                suggestionConfidence = PendingImportResponse.ShownConfidence(pi.SuggestionConfidence),
                part = pi.SuggestedPart
            });

        allFiles.AddRange(existingInLeague);
    }

    return Results.Ok(new
    {
        league = league.Name,
        discoveredCount = allFiles.Count,
        files = allFiles
    });
});

// API: Preview search query template for a league
// Returns sample queries for a few recent events to show user what the template produces
app.MapPost("/api/leagues/{id:int}/search-template-preview", async (int id, JsonElement body, SportarrDbContext db, EventQueryService eventQueryService, ILogger<Program> logger) =>
{
    var league = await db.Leagues.FindAsync(id);
    if (league == null)
    {
        return Results.NotFound(new { error = "League not found" });
    }

    // Get template from request body
    var template = body.TryGetProperty("template", out var templateProp) && templateProp.ValueKind != JsonValueKind.Null
        ? templateProp.GetString()
        : null;

    logger.LogInformation("[LEAGUES] Previewing search template for league {Name}: '{Template}'",
        league.Name, template ?? "(default)");

    // Get a few recent events to preview the template
    var sampleEvents = await db.Events
        .Include(e => e.League)
        .Include(e => e.HomeTeam)
        .Include(e => e.AwayTeam)
        .Where(e => e.LeagueId == id)
        .OrderByDescending(e => e.EventDate)
        .Take(3)
        .ToListAsync();

    if (sampleEvents.Count == 0)
    {
        return Results.Ok(new
        {
            template = template ?? "(default)",
            samples = new List<object>(),
            message = "No events found in this league to preview"
        });
    }

    // Every template is previewed, so a user writing three of them sees all
    // three queries per event rather than only the first.
    var previewTemplates = SearchTemplateList.Parse(template);

    var samples = sampleEvents.Select(evt =>
    {
        // Built the same way the search builds them, so the preview also
        // shows the team-alias variants and the real query count.
        var queries = previewTemplates.Count > 0
            ? eventQueryService.BuildEventQueries(evt, null, string.Join("\n", previewTemplates))
            : new List<string> { eventQueryService.BuildEventQueries(evt).FirstOrDefault() ?? evt.Title };

        return new
        {
            eventTitle = evt.Title,
            eventDate = evt.EventDate.ToString("yyyy-MM-dd"),
            generatedQuery = queries.FirstOrDefault() ?? evt.Title,
            generatedQueries = queries
        };
    }).ToList();

    return Results.Ok(new
    {
        template = template ?? "(default)",
        samples
    });
});

// API: Get available search template tokens with descriptions
app.MapGet("/api/search/available-tokens", (ILogger<Program> logger) =>
{
    logger.LogInformation("[SEARCH] Returning available search template tokens");

    var tokens = new[]
    {
        new { token = "{League}", description = "League name (normalized abbreviation)", example = "NFL, UFC, Formula1" },
        new { token = "{Year}", description = "Event year (4 digits)", example = "2025" },
        new { token = "{Month}", description = "Event month (2 digits)", example = "01, 12" },
        new { token = "{Day}", description = "Event day (2 digits)", example = "01, 31" },
        new { token = "{Round}", description = "Round/race number (for motorsports)", example = "01, 15" },
        new { token = "{Week}", description = "Week number (for team sports)", example = "1, 15" },
        new { token = "{EventTitle}", description = "Full event title (raw)", example = "UFC 299, Super Bowl LVIII" },
        new { token = "{EventName}", description = "Event title with trailing 'fighter1 vs fighter2' stripped (use for fighting cards where releases name the card, not the fighters)", example = "ONE Friday Fights 150 (from 'ONE Friday Fights 150 Kompetch vs Attachai')" },
        new { token = "{HomeTeam}", description = "Home team name", example = "Chiefs, Lakers" },
        new { token = "{AwayTeam}", description = "Away team name", example = "Raiders, Celtics" },
        new { token = "{vs}", description = "Versus separator", example = "vs" },
        new { token = "{v}", description = "Versus separator spelled with a single letter v", example = "v" },
        new { token = "{Season}", description = "Season identifier", example = "2024-25, 2025" }
    };

    return Results.Ok(tokens);
});

// API: Get all leagues from Sportarr API (cached)
app.MapGet("/api/leagues/all", async (SportarrApiClient sportsDbClient, ILogger<Program> logger) =>
{
    var results = await sportsDbClient.GetAllLeaguesAsync();

    if (results == null || !results.Any())
    {
        logger.LogWarning("[LEAGUES] No leagues found in cache");
        return Results.Ok(new List<object>());
    }

    logger.LogDebug("[LEAGUES] Returning {Count} leagues", results.Count);

    // Convert to DTO to ensure correct field names for frontend (strBadge, strLogo, etc.)
    var dtos = results.Select(SportarrLeagueDto.FromLeague).ToList();
    return Results.Ok(dtos);
});

// API: Search leagues from Sportarr API
app.MapGet("/api/leagues/search/{query}", async (string query, SportarrApiClient sportsDbClient, ILogger<Program> logger) =>
{
    logger.LogInformation("[LEAGUES SEARCH] Searching for: {Query}", query);

    var results = await sportsDbClient.SearchLeagueAsync(query);

    if (results == null || !results.Any())
    {
        logger.LogWarning("[LEAGUES SEARCH] No results found for: {Query}", query);
        return Results.Ok(new List<object>());
    }

    logger.LogInformation("[LEAGUES SEARCH] Found {Count} results", results.Count);
    // Convert to DTO to ensure correct field names for frontend (strBadge, strLogo, etc.)
    var dtos = results.Select(SportarrLeagueDto.FromLeague).ToList();
    return Results.Ok(dtos);
});

// API: Add league to library
app.MapPost("/api/leagues", async (HttpContext context, LeagueAddService leagueAddService, ILogger<Program> logger) =>
{
    logger.LogInformation("[LEAGUES] POST /api/leagues - Request received");

    // Enable buffering to allow reading the request body multiple times
    context.Request.EnableBuffering();

    // Read and log the raw request body for debugging
    using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
    var requestBody = await reader.ReadToEndAsync();
    logger.LogInformation("[LEAGUES] Request body: {Body}", requestBody);

    // Reset stream position for potential re-reading
    context.Request.Body.Position = 0;

    // Deserialize the AddLeagueRequest DTO from the request body
    // Use DTO to avoid JsonPropertyName conflicts (strLeague vs name)
    AddLeagueRequest? request;
    try
    {
        request = JsonSerializer.Deserialize<AddLeagueRequest>(requestBody, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        if (request == null)
        {
            logger.LogError("[LEAGUES] Failed to deserialize league request from request body");
            return Results.BadRequest(new { error = "Invalid league data" });
        }

        logger.LogInformation("[LEAGUES] Deserialized request - Name: {Name}, Sport: {Sport}, ExternalId: {ExternalId}",
            request.Name, request.Sport, request.ExternalId);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[LEAGUES] JSON deserialization error: {Message}", ex.Message);
        return Results.BadRequest(new { error = $"Invalid JSON: {ex.Message}" });
    }

    // Validate the per-session-type retention map before the league is added.
    if (!SessionTypeRetentionResolver.TryNormalize(request.SessionTypeRetentionDays, out var normalizedSessionRetention, out var sessionRetentionError))
    {
        return Results.BadRequest(new { error = sessionRetentionError });
    }
    request.SessionTypeRetentionDays = normalizedSessionRetention;

    // Automatic acquisition windows (issue #281): whole days of 0 or more,
    // 0 = unlimited. A negative window is a bad request, not a clamp.
    if (request.AutomaticMissingMaxAgeDays < 0 || request.AutomaticUpgradeMaxAgeDays < 0)
    {
        return Results.BadRequest(new { error = "Acquisition window days must be a whole number of 0 or more (0 = unlimited)" });
    }

    // Core add-league logic (dedup, root-folder/quality-profile cascade,
    // teamless-sport detection, team monitoring setup, initial sync
    // queueing) lives in LeagueAddService so the SportarrList import list
    // type can drive the exact same path - see LeagueAddService's own
    // doc comment.
    var result = await leagueAddService.AddLeagueAsync(request);

    if (!result.Success)
    {
        return result.StatusCode == 400
            ? Results.BadRequest(new { error = result.ErrorMessage })
            : Results.Problem(detail: result.ErrorMessage, statusCode: result.StatusCode, title: "Error adding league");
    }

    if (!result.Monitored)
    {
        return Results.Ok(new
        {
            message = "League added successfully (not monitored - no teams selected)",
            leagueId = result.League!.Id,
            monitored = false
        });
    }

    var response = LeagueResponse.FromLeague(result.League!);
    return Results.Created($"/api/leagues/{result.League!.Id}", response);
});

// API: Update league
// Removed duplicate PUT endpoint - now using JsonElement-based endpoint above for partial updates

// API: Update monitored teams for a league
app.MapPut("/api/leagues/{id:int}/teams", async (int id, UpdateMonitoredTeamsRequest request, SportarrDbContext db, SportarrApiClient sportsDbClient, TaskService taskService, ILogger<Program> logger) =>
{
    // Use a transaction to ensure all changes succeed or fail together
    using var transaction = await db.Database.BeginTransactionAsync();

    try
    {
        logger.LogInformation("[LEAGUES] Updating monitored teams for league ID: {LeagueId}", id);

        var league = await db.Leagues
            .Include(l => l.MonitoredTeams)
            .ThenInclude(lt => lt.Team)
            .FirstOrDefaultAsync(l => l.Id == id);

        if (league == null)
        {
            return Results.NotFound(new { error = "League not found" });
        }

        // A legacy client can still submit country selections for event sports.
        if (LeagueSportRules.IsTeamlessSport(league.Sport, league.Name, league.SportFormat))
        {
            return Results.Ok(new { message = "This league does not use team filtering", leagueId = league.Id });
        }

        // Snapshot the current monitored set so we can tell whether this
        // request actually changed anything (the frontend re-sends the
        // full list on every save).
        var previousTeamIds = league.MonitoredTeams
            .Where(lt => lt.Monitored && lt.Team?.ExternalId != null)
            .Select(lt => lt.Team!.ExternalId!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Remove existing monitored teams
        var existingTeams = await db.LeagueTeams.Where(lt => lt.LeagueId == id).ToListAsync();
        db.LeagueTeams.RemoveRange(existingTeams);

        // If no teams provided, set league as not monitored
        if (request.MonitoredTeamIds == null || !request.MonitoredTeamIds.Any())
        {
            logger.LogInformation("[LEAGUES] No teams selected - setting league as not monitored");
            league.Monitored = false;

            // For fighting sports, also set MonitoredParts to empty to indicate no parts are monitored
            // This ensures consistency: no teams = no events = no parts should be monitored
            if (EventPartDetector.IsFightingSport(league.Sport))
            {
                // Empty string = no parts monitored
                var noPartsChange = EventPartDetector.ChangeMonitoredParts(
                    league.MonitoredParts, league.PartsBeforeFullEvent, "");
                league.MonitoredParts = noPartsChange.MonitoredParts;
                league.PartsBeforeFullEvent = noPartsChange.PartsBeforeFullEvent;
                logger.LogInformation("[LEAGUES] Fighting sport with no teams - setting MonitoredParts to empty (no parts monitored)");
            }

            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return Results.Ok(new { message = "League updated - no teams monitored", leagueId = league.Id });
        }

        // Add new monitored teams
        logger.LogInformation("[LEAGUES] Adding {Count} monitored teams", request.MonitoredTeamIds.Count);

        var appliedTeamIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var teamExternalId in request.MonitoredTeamIds)
        {
            // Find or create team in database
            var team = await db.Teams.FirstOrDefaultAsync(t => t.ExternalId == teamExternalId);

            if (team == null)
            {
                // Fetch team details from Sportarr API
                var teams = await sportsDbClient.GetLeagueTeamsAsync(league.ExternalId!);
                var teamData = teams?.FirstOrDefault(t => t.ExternalId == teamExternalId);

                if (teamData != null)
                {
                    team = teamData;
                    team.LeagueId = league.Id;
                    team.Sport = league.Sport; // Populate from league since API doesn't return it
                    db.Teams.Add(team);
                    // Save immediately to get the team ID before creating LeagueTeam relationship
                    await db.SaveChangesAsync();
                    logger.LogInformation("[LEAGUES] Added new team: {TeamName} (ExternalId: {ExternalId}, Id: {Id})",
                        team.Name, team.ExternalId, team.Id);
                }
                else
                {
                    logger.LogWarning("[LEAGUES] Could not find team with ExternalId: {ExternalId}", teamExternalId);
                    continue;
                }
            }

            // Create LeagueTeam entry - team.Id is now guaranteed to be valid
            var leagueTeam = new LeagueTeam
            {
                LeagueId = league.Id,
                TeamId = team.Id,
                Monitored = true
            };

            db.LeagueTeams.Add(leagueTeam);
            if (!string.IsNullOrEmpty(team.ExternalId))
            {
                appliedTeamIds.Add(team.ExternalId);
            }
            logger.LogInformation("[LEAGUES] Marked team as monitored: {TeamName} for league: {LeagueName}",
                team.Name, league.Name);
        }

        // Set league as monitored
        league.Monitored = true;

        // Save all changes and commit transaction
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        // A changed team set means the last event sync's monitored-team
        // filter no longer matches the user's selection: events for newly
        // monitored teams were filtered out at sync time, and nothing else
        // ever re-fetches them. A Quick Sync doesn't help because the hub
        // has no new changes (the gap is local), so it truthfully reports
        // "library is current" while the new team's events stay missing.
        // Queue the same deep sync a league add runs so the selection takes
        // effect on events without manual intervention. Skip only when a
        // refresh for this league is still QUEUED (it will read the new
        // team set when it starts); a RUNNING one may already be past the
        // affected seasons with the old filter, so queue behind it.
        if (!appliedTeamIds.SetEquals(previousTeamIds))
        {
            var refreshAlreadyQueued = await db.Tasks.AnyAsync(t =>
                t.CommandName == "RefreshLeague" &&
                t.Status == Sportarr.Api.Models.TaskStatus.Queued &&
                t.Body != null && t.Body.Contains($"\"leagueId\":{league.Id},"));
            if (refreshAlreadyQueued)
            {
                logger.LogInformation("[LEAGUES] Monitored team set changed for {Name}; a league refresh is already queued and will apply it", league.Name);
            }
            else
            {
                logger.LogInformation("[LEAGUES] Monitored team set changed for {Name} - queueing deep sync to apply the new selection to events", league.Name);
                var teamChangeSyncBody = JsonSerializer.Serialize(new { leagueId = league.Id, scope = "full" });
                await taskService.QueueTaskAsync($"Deep Sync {league.Name}", "RefreshLeague", priority: 0, body: teamChangeSyncBody);
            }
        }

        logger.LogInformation("[LEAGUES] Successfully updated {Count} monitored teams", request.MonitoredTeamIds.Count);
        return Results.Ok(new { message = "Monitored teams updated successfully", leagueId = league.Id, teamCount = request.MonitoredTeamIds.Count });
    }
    catch (Exception ex)
    {
        // Rollback transaction on any error
        await transaction.RollbackAsync();
        logger.LogError(ex, "[LEAGUES] Error updating monitored teams for league ID: {LeagueId}", id);
        return Results.Problem(
            detail: ex.Message,
            statusCode: 500,
            title: "Error updating monitored teams"
        );
    }
});

// API: Delete league
app.MapDelete("/api/leagues/{id:int}", async (int id, bool deleteFiles, SportarrDbContext db, FileNamingService naming,
    [FromServices] IMetadataWriterService metadataWriterService, IServiceScopeFactory scopeFactory, ILogger<Program> logger) =>
{
    var league = await db.Leagues.FindAsync(id);

    if (league == null)
    {
        return Results.NotFound(new { error = "League not found" });
    }

    logger.LogInformation("[LEAGUES] Deleting league: {Name} (deleteFiles: {DeleteFiles})", league.Name, deleteFiles);

    // Delete all events associated with this league (cascade delete).
    var events = await db.Events.Where(e => e.LeagueId == id).ToListAsync();
    var eventIds = events.Select(e => e.Id).ToList();

    // Get all event files before deleting from database
    var eventFiles = eventIds.Any()
        ? await db.EventFiles.Where(ef => eventIds.Contains(ef.EventId)).ToListAsync()
        : new List<EventFile>();

    var notice = await LeagueDeleteNotifier.CaptureAsync(db, league, events, eventFiles, deleteFiles);

    // Track league folders to delete (collect unique league folders from file paths)
    var leagueFoldersToDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    if (deleteFiles && eventFiles.Any())
    {
        logger.LogInformation("[LEAGUES] Deleting {Count} event files for league: {Name}", eventFiles.Count, league.Name);

        foreach (var eventFile in eventFiles)
        {
            try
            {
                if (File.Exists(eventFile.FilePath))
                {
                    File.Delete(eventFile.FilePath);
                    logger.LogDebug("[LEAGUES] Deleted file: {Path}", eventFile.FilePath);
                }
                await metadataWriterService.DeleteEventMetadataAsync(eventFile);
                // A parked folder goes once its last file is gone.
                FileParking.RemoveParkedFolderIfEmpty(eventFile.FilePath, logger);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[LEAGUES] Failed to delete file: {Path}", eventFile.FilePath);
            }
        }

        // The folder to remove is the league's OWN folder, resolved from its
        // root folder and the naming settings. It used to be inferred by
        // walking two parents up from a file path, which assumed the layout
        // {Root}/{League}/Season X/. With season folders turned off that walk
        // lands on the root folder itself and the recursive delete below wiped
        // every other league. BuildLeagueFolderName returns nothing when
        // league folders are off, and then the league has no folder of its own.
        string? leagueRootPath = null;
        if (league.RootFolderId is not null)
        {
            var mmSettingsForDelete = await db.MediaManagementSettings.FirstOrDefaultAsync() ?? new MediaManagementSettings();
            var rootPathForDelete = (await db.RootFolders.FirstOrDefaultAsync(r => r.Id == league.RootFolderId.Value))?.Path;
            leagueRootPath = rootPathForDelete;
            var folderNameForDelete = naming.BuildLeagueFolderName(mmSettingsForDelete, league);
            if (!string.IsNullOrWhiteSpace(rootPathForDelete) && !string.IsNullOrEmpty(folderNameForDelete))
            {
                leagueFoldersToDelete.Add(Path.Combine(rootPathForDelete, folderNameForDelete));
            }
        }

        // Nothing at or above a configured root folder may ever be deleted.
        var configuredRoots = await db.RootFolders.Select(r => r.Path).ToListAsync();

        // Delete league folders (the {LeagueName} directory that contains all Season folders)
        foreach (var leagueFolder in leagueFoldersToDelete)
        {
            if (!IsSafeLeagueFolderTarget(leagueFolder, leagueRootPath, configuredRoots))
            {
                logger.LogWarning("[LEAGUES] Refusing to delete {Path}: it is not a folder inside this league's root", leagueFolder);
                continue;
            }

            // The folder above is worked out from the naming settings as they
            // are now, not from where the files actually went. Change the
            // league folder format after importing and it names a folder this
            // league never used, which may be somebody else's. Being inside a
            // root folder does not make it this league's to remove, so the
            // files it holds have to say so.
            if (!await FolderBelongsToLeagueAsync(db, leagueFolder, id))
            {
                logger.LogWarning(
                    "[LEAGUES] Refusing to delete {Path}: none of this league's files were in it, or another league's were",
                    leagueFolder);
                continue;
            }
            try
            {
                if (Directory.Exists(leagueFolder))
                {
                    Directory.Delete(leagueFolder, recursive: true);
                    logger.LogInformation("[LEAGUES] Deleted league folder: {Path}", leagueFolder);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[LEAGUES] Failed to delete league folder: {Path}", leagueFolder);
            }
        }
    }

    if (events.Any())
    {
        logger.LogInformation("[LEAGUES] Deleting {Count} events for league: {Name}", events.Count, league.Name);
        db.Events.RemoveRange(events);
    }

    db.Leagues.Remove(league);
    await db.SaveChangesAsync();

    _ = LeagueDeleteNotifier.SendInBackground(scopeFactory, notice, logger);

    var filesDeletedMsg = deleteFiles ? $", {eventFiles.Count} files deleted" : "";
    var foldersDeletedMsg = deleteFiles && leagueFoldersToDelete.Any() ? $", {leagueFoldersToDelete.Count} folder(s) deleted" : "";
    logger.LogInformation("[LEAGUES] Successfully deleted league: {Name} and {EventCount} events{FilesMsg}{FoldersMsg}",
        league.Name, events.Count, filesDeletedMsg, foldersDeletedMsg);
    return Results.Ok(new { success = true, message = $"League deleted successfully ({events.Count} events removed{filesDeletedMsg}{foldersDeletedMsg})" });
});

// API: Preview rename for a league - shows what files would be renamed
app.MapGet("/api/leagues/{id:int}/rename-preview", async (int id, SportarrDbContext db, FileRenameService fileRenameService, ILogger<Program> logger) =>
{
    logger.LogDebug("[LEAGUES] GET /api/leagues/{Id}/rename-preview - Previewing file renames", id);

    var league = await db.Leagues.FindAsync(id);
    if (league == null)
    {
        return Results.NotFound(new { error = "League not found" });
    }

    try
    {
        var previews = await fileRenameService.PreviewLeagueRenamesAsync(id);
        logger.LogDebug("[LEAGUES] Found {Count} files to rename for league: {Name}", previews.Count, league.Name);
        return Results.Ok(previews.Select(p => new
        {
            existingPath = p.CurrentPath,
            newPath = p.NewPath,
            existingFileName = p.CurrentFileName,
            newFileName = p.NewFileName,
            folderChanged = Path.GetDirectoryName(p.CurrentPath) != Path.GetDirectoryName(p.NewPath),
            changes = new[]
            {
                new { field = "Filename", oldValue = p.CurrentFileName, newValue = p.NewFileName }
            }
        }));
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[LEAGUES] Error previewing renames for league: {Name}", league.Name);
        return Results.Problem(detail: ex.Message, statusCode: 500, title: "Error previewing file renames");
    }
});

// API: Execute rename for a league - renames all files in the league
app.MapPost("/api/leagues/{id:int}/rename", async (int id, SportarrDbContext db, FileRenameService fileRenameService, ILogger<Program> logger) =>
{
    logger.LogInformation("[LEAGUES] POST /api/leagues/{Id}/rename - Renaming files", id);

    var league = await db.Leagues.FindAsync(id);
    if (league == null)
    {
        return Results.NotFound(new { error = "League not found" });
    }

    try
    {
        var renamedCount = await fileRenameService.RenameAllFilesInLeagueAsync(id);
        logger.LogInformation("[LEAGUES] Renamed {Count} files for league: {Name}", renamedCount, league.Name);
        return Results.Ok(new { success = true, renamedCount = renamedCount, message = $"Successfully renamed {renamedCount} file(s)" });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[LEAGUES] Error renaming files for league: {Name}", league.Name);
        return Results.Problem(detail: ex.Message, statusCode: 500, title: "Error renaming files");
    }
});

// API: Preview rename for multiple leagues (bulk operation)
app.MapPost("/api/leagues/rename-preview", async (HttpContext context, SportarrDbContext db, FileRenameService fileRenameService, ILogger<Program> logger) =>
{
    logger.LogDebug("[LEAGUES] POST /api/leagues/rename-preview - Bulk preview file renames");

    try
    {
        var requestBody = await new StreamReader(context.Request.Body).ReadToEndAsync();
        var request = JsonSerializer.Deserialize<BulkRenameRequest>(requestBody, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        if (request?.LeagueIds == null || !request.LeagueIds.Any())
        {
            return Results.BadRequest(new { error = "No league IDs provided" });
        }

        var allPreviews = new List<object>();
        foreach (var leagueId in request.LeagueIds)
        {
            var league = await db.Leagues.FindAsync(leagueId);
            if (league == null) continue;

            var previews = await fileRenameService.PreviewLeagueRenamesAsync(leagueId, request.Season, request.FileIds is { Count: > 0 } ? request.FileIds : null);
            allPreviews.AddRange(previews.Select(p => new
            {
                leagueId = leagueId,
                leagueName = league.Name,
                existingPath = p.CurrentPath,
                newPath = p.NewPath,
                existingFileName = p.CurrentFileName,
                newFileName = p.NewFileName,
                folderChanged = Path.GetDirectoryName(p.CurrentPath) != Path.GetDirectoryName(p.NewPath),
                changes = new[]
                {
                    new { field = "Filename", oldValue = p.CurrentFileName, newValue = p.NewFileName }
                }
            }));
        }

        logger.LogDebug("[LEAGUES] Found {Count} total files to rename across {LeagueCount} leagues", allPreviews.Count, request.LeagueIds.Count);
        return Results.Ok(allPreviews);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[LEAGUES] Error bulk previewing renames");
        return Results.Problem(detail: ex.Message, statusCode: 500, title: "Error previewing file renames");
    }
});

// API: Execute rename for multiple leagues (bulk operation)
app.MapPost("/api/leagues/rename", async (HttpContext context, SportarrDbContext db, FileRenameService fileRenameService, ILogger<Program> logger) =>
{
    logger.LogInformation("[LEAGUES] POST /api/leagues/rename - Bulk renaming files");

    try
    {
        var requestBody = await new StreamReader(context.Request.Body).ReadToEndAsync();
        var request = JsonSerializer.Deserialize<BulkRenameRequest>(requestBody, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        if (request?.LeagueIds == null || !request.LeagueIds.Any())
        {
            return Results.BadRequest(new { error = "No league IDs provided" });
        }

        int totalRenamed = 0;
        var results = new List<object>();

        foreach (var leagueId in request.LeagueIds)
        {
            var league = await db.Leagues.FindAsync(leagueId);
            if (league == null) continue;

            var renamedCount = await fileRenameService.RenameAllFilesInLeagueAsync(leagueId, request.Season, request.FileIds is { Count: > 0 } ? request.FileIds : null);
            totalRenamed += renamedCount;
            results.Add(new { leagueId = leagueId, leagueName = league.Name, renamedCount = renamedCount });
        }

        logger.LogInformation("[LEAGUES] Bulk renamed {Count} files across {LeagueCount} leagues", totalRenamed, request.LeagueIds.Count);
        return Results.Ok(new { success = true, totalRenamed = totalRenamed, results = results });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[LEAGUES] Error bulk renaming files");
        return Results.Problem(detail: ex.Message, statusCode: 500, title: "Error renaming files");
    }
});

// API: Refresh events for a league from Sportarr API
app.MapPost("/api/leagues/{id:int}/refresh-events", async (
    int id,
    SportarrDbContext db,
    LeagueEventSyncService syncService,
    TaskService taskService,
    ILogger<Program> logger,
    HttpContext context) =>
{
    logger.LogInformation("[LEAGUES] POST /api/leagues/{Id}/refresh-events - Queueing background task", id);

    // Per-league cooldown gate. Reject (don't queue) if the same
    // league was refreshed less than 5 minutes ago -- a fresh click
    // can't actually return materially different data, so letting
    // it through just multiplies sportarr.net load with no user
    // benefit. Returns 429 with Retry-After so the UI can show a
    // sensible cooldown timer.
    if (_refreshCooldowns.TryGetValue(id, out var lastRefresh))
    {
        var elapsed = DateTime.UtcNow - lastRefresh;
        if (elapsed < _refreshCooldown)
        {
            var remaining = _refreshCooldown - elapsed;
            logger.LogInformation(
                "[LEAGUES] Refresh for league {Id} rejected: cooldown active ({Remaining:F0}s remaining)",
                id, remaining.TotalSeconds);
            context.Response.Headers["Retry-After"] = ((int)Math.Ceiling(remaining.TotalSeconds)).ToString();
            return Results.Json(
                new
                {
                    error = "Refresh recently completed. Try again shortly.",
                    retryAfterSeconds = (int)Math.Ceiling(remaining.TotalSeconds)
                },
                statusCode: StatusCodes.Status429TooManyRequests);
        }
    }

    try
    {
        // Parse request body for optional seasons filter + scope
        var request = await ReadRefreshEventsRequestAsync(context.Request);
        List<string>? seasons = request?.Seasons;
        string? scope = request?.Scope;

        // Scope decides whether the refresh walks every historical
        // season or just the current/future window. "full" exists for
        // the rare case where a user knows sportarr-api had wrong
        // historical data that was since corrected and they want
        // their local DB re-synced against every season. Default
        // "current" handles the common case (did anything new happen
        // this season?) in 5-8 cached requests instead of 40-50
        // mostly-cold ones. Unknown / missing values fall through to
        // "current" -- safer default for clients that don't yet send
        // the field.
        var fullHistoricalSync = string.Equals(scope, "full", StringComparison.OrdinalIgnoreCase);

        // forceRefresh=false in both modes. sportarr-api owns its
        // cache freshness via TTLs and stale-while-revalidate; clients
        // should never send Cache-Control: no-cache. If a user needs
        // wrong historical data refreshed, they pick scope="full" and
        // walk every season -- each individual request still goes
        // through the cache normally, but the walk includes the older
        // seasons that don't get touched by the default "current"
        // scope.

        // Look up the league name for the task display label. Fall
        // back to the id so the queued task still has a meaningful
        // label even when the row is mid-creation or deleted under us.
        var league = await db.Leagues.AsNoTracking().FirstOrDefaultAsync(l => l.Id == id);
        // "current" scope runs an immediate hub changes poll (global, applies
        // whatever the feed reports for any monitored league); "full" is the
        // blind every-season walk for recovery. Label accordingly so the
        // task list reflects what actually runs.
        var taskLabel = fullHistoricalSync
            ? (league?.Name != null ? $"Deep Sync {league.Name}" : $"Deep Sync league #{id}")
            : "Quick Sync";

        var taskBody = JsonSerializer.Serialize(new
        {
            leagueId = id,
            scope = scope ?? "current"
        });

        var queued = await taskService.QueueTaskAsync(taskLabel, "RefreshLeague", priority: 0, body: taskBody);

        // Record the queued refresh so the cooldown gate engages.
        // Doing it here (rather than after the sync completes) means a
        // user can't fire 20 parallel refreshes for the same league
        // while one is still processing -- the cooldown window starts
        // the moment the task is queued.
        _refreshCooldowns[id] = DateTime.UtcNow;

        logger.LogInformation(
            "[LEAGUES] Refresh task {TaskId} queued for league {Id} ({Name}) scope={Scope}",
            queued.Id, id, league?.Name ?? "?", scope ?? "current");

        return Results.Accepted($"/api/task/{queued.Id}", new
        {
            success = true,
            queued = true,
            taskId = queued.Id,
            message = $"Refresh queued for {league?.Name ?? $"league #{id}"}"
        });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[LEAGUES] Error queueing refresh for league {Id}: {Message}", id, ex.Message);
        return Results.Problem(
            detail: ex.Message,
            statusCode: 500,
            title: "Error queueing refresh"
        );
    }
});

// API: Manually recalculate episode numbers for a league (useful for fixing incorrect numbering)
app.MapPost("/api/leagues/{id:int}/recalculate-episodes", async (
    int id,
    SportarrDbContext db,
    FileRenameService fileRenameService,
    ILogger<Program> logger) =>
{
    logger.LogInformation("[LEAGUES] POST /api/leagues/{Id}/recalculate-episodes - Recalculating episode numbers", id);

    try
    {
        var league = await db.Leagues.FindAsync(id);
        if (league == null)
        {
            return Results.NotFound(new { error = "League not found" });
        }

        // Get all unique seasons for this league
        var seasons = await db.Events
            .Where(e => e.LeagueId == id && !string.IsNullOrEmpty(e.Season))
            .Select(e => e.Season)
            .Distinct()
            .ToListAsync();

        if (!seasons.Any())
        {
            return Results.Ok(new { success = true, message = "No seasons found to recalculate", renumberedCount = 0, renamedCount = 0 });
        }

        int totalRenumbered = 0;
        int totalFilesRenamed = 0;

        foreach (var season in seasons)
        {
            if (!string.IsNullOrEmpty(season))
            {
                logger.LogInformation("[LEAGUES] Recalculating episode numbers for season {Season}", season);

                var renumbered = await fileRenameService.RecalculateEpisodeNumbersAsync(id, season);
                totalRenumbered += renumbered;

                if (renumbered > 0)
                {
                    logger.LogInformation("[LEAGUES] Renumbered {Count} events in season {Season}", renumbered, season);
                }

                // Always rename, even when nothing was renumbered here. The sync
                // path usually writes the hub's new numbers first, so this call
                // finds 0 to correct while the files on disk still carry the old
                // ones. Gating the rename on renumbered > 0 made this endpoint a
                // no-op in exactly the case a user runs it for.
                // Numbering only: this endpoint exists to put the hub's new
                // numbers on the files, not to enforce the naming format.
                var renamed = await fileRenameService.RenameAllFilesInSeasonAsync(id, season, numberingOnly: true);
                totalFilesRenamed += renamed;

                if (renamed > 0)
                {
                    logger.LogInformation("[LEAGUES] Renamed {Count} files in season {Season}", renamed, season);
                }
            }
        }

        logger.LogInformation("[LEAGUES] Recalculation complete: {Renumbered} events renumbered, {Renamed} files renamed across {SeasonCount} seasons",
            totalRenumbered, totalFilesRenamed, seasons.Count);

        return Results.Ok(new
        {
            success = true,
            message = $"Recalculated episode numbers for {seasons.Count} seasons",
            seasonsProcessed = seasons.Count,
            renumberedCount = totalRenumbered,
            renamedCount = totalFilesRenamed
        });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[LEAGUES] Error recalculating episode numbers for league {Id}: {Message}", id, ex.Message);
        return Results.Problem(
            detail: ex.Message,
            statusCode: 500,
            title: "Error recalculating episode numbers"
        );
    }
});

// PUT /api/leagues/{id}/move — change a league's RootFolderId binding,
// optionally moving its on-disk media folder to the new root in the
// process. The two flags map to the upstream Move Series feature: the
// rootFolderId is the destination, moveFiles toggles whether files
// follow (true) or stay where they are (false). Failures are surfaced
// as the appropriate HTTP status code so the UI can show a useful
// message rather than a generic 500.
app.MapPut("/api/leagues/{id:int}/move", async (int id, MoveLeagueRequest request, LeagueMoveService moveService, ILogger<Program> logger) =>
{
    if (request == null)
    {
        return Results.BadRequest(new { error = "Request body is required" });
    }
    logger.LogInformation("[LEAGUES] PUT /api/leagues/{Id}/move - rootFolderId={RootId}, moveFiles={MoveFiles}",
        id, request.RootFolderId, request.MoveFiles);

    var result = await moveService.MoveLeagueAsync(id, request.RootFolderId, request.MoveFiles);
    return MapMoveResultToHttp(result);
});

// POST /api/leagues/{id}/reorganize - consolidate a league's files
// into a single root folder when MoveLeagueAsync rejected the move
// with SourceFolderAmbiguous because files were scattered across
// multiple roots. Each scattered file is moved to {targetRoot}/{its
// relative path under the current root}; files already under the
// target are left alone. The league's binding is updated on success
// so a subsequent rename or move sees a clean state.
app.MapPost("/api/leagues/{id:int}/reorganize", async (int id, ReorganizeLeagueRequest request, LeagueMoveService moveService, ILogger<Program> logger) =>
{
    if (request == null)
    {
        return Results.BadRequest(new { error = "Request body is required" });
    }
    logger.LogInformation("[LEAGUES] POST /api/leagues/{Id}/reorganize - rootFolderId={RootId}",
        id, request.RootFolderId);

    var result = await moveService.ReorganizeLeagueAsync(id, request.RootFolderId);
    return MapMoveResultToHttp(result);
});

// PUT /api/leagues/bulk - mass editor field changes (monitored, quality
// profile, tags) across many leagues in one call. Root-folder changes go
// through POST /api/leagues/move/bulk below, which also relocates files.
app.MapPut("/api/leagues/bulk", async (BulkEditLeaguesRequest request, SportarrDbContext db, ILogger<Program> logger) =>
{
    if (request == null || request.LeagueIds == null || request.LeagueIds.Count == 0)
    {
        return Results.BadRequest(new { error = "leagueIds must not be empty" });
    }

    if (request.QualityProfileId.HasValue &&
        !await db.QualityProfiles.AnyAsync(p => p.Id == request.QualityProfileId.Value))
    {
        return Results.BadRequest(new { error = $"Quality profile {request.QualityProfileId} does not exist" });
    }

    var leagues = await db.Leagues
        .Where(l => request.LeagueIds.Contains(l.Id))
        .ToListAsync();

    foreach (var league in leagues)
    {
        if (request.Monitored.HasValue)
        {
            league.Monitored = request.Monitored.Value;
        }

        if (request.QualityProfileId.HasValue)
        {
            league.QualityProfileId = request.QualityProfileId.Value;
        }

        if (request.RetentionDays.HasValue)
        {
            league.RetentionDays = Math.Max(0, request.RetentionDays.Value);
        }

        // Per-league automatic acquisition windows (issue #281). Clamped
        // like retention: a negative window would refuse every event.
        if (request.AutomaticMissingEnabled.HasValue)
        {
            league.AutomaticMissingEnabled = request.AutomaticMissingEnabled.Value;
        }

        if (request.AutomaticMissingMaxAgeDays.HasValue)
        {
            league.AutomaticMissingMaxAgeDays = Math.Max(0, request.AutomaticMissingMaxAgeDays.Value);
        }

        if (request.AutomaticUpgradeEnabled.HasValue)
        {
            league.AutomaticUpgradeEnabled = request.AutomaticUpgradeEnabled.Value;
        }

        if (request.AutomaticUpgradeMaxAgeDays.HasValue)
        {
            league.AutomaticUpgradeMaxAgeDays = Math.Max(0, request.AutomaticUpgradeMaxAgeDays.Value);
        }

        // Tags: "replace" applies even with an empty list (clear all);
        // add/remove are no-ops without tags to add or remove.
        if (request.TagsAction == "replace" || request.Tags is { Count: > 0 })
        {
            var tags = request.Tags ?? new List<int>();
            league.Tags = request.TagsAction switch
            {
                "add" => league.Tags.Union(tags).ToList(),
                "remove" => league.Tags.Except(tags).ToList(),
                "replace" => tags,
                _ => league.Tags,
            };
        }
    }

    await db.SaveChangesAsync();
    logger.LogInformation("[LEAGUES] Mass edit applied to {Count} league(s)", leagues.Count);
    return Results.Ok(new { updated = leagues.Count });
});

// POST /api/leagues/move/bulk — same operation across many leagues.
// Each league is moved in its own DB transaction, so a failure on one
// doesn't abort the others; the per-league results come back in the
// response so the UI can surface the failures individually.
app.MapPost("/api/leagues/move/bulk", async (BulkMoveLeaguesRequest request, LeagueMoveService moveService, ILogger<Program> logger) =>
{
    if (request == null || request.LeagueIds == null || request.LeagueIds.Count == 0)
    {
        return Results.BadRequest(new { error = "leagueIds must not be empty" });
    }
    logger.LogInformation("[LEAGUES] POST /api/leagues/move/bulk - {Count} leagues -> rootFolderId={RootId}, moveFiles={MoveFiles}",
        request.LeagueIds.Count, request.RootFolderId, request.MoveFiles);

    var results = await moveService.MoveLeaguesAsync(request.LeagueIds, request.RootFolderId, request.MoveFiles);
    var anyFailed = results.Any(r => !r.Success);
    return Results.Json(new
    {
        results = results.Select(r => new
        {
            leagueId = r.LeagueId,
            success = r.Success,
            status = r.Status.ToString(),
            message = r.Message,
            filesMoved = r.FilesMoved,
            oldPath = r.OldPath,
            newPath = r.NewPath,
        }),
        anyFailed,
    }, statusCode: anyFailed ? 207 /* Multi-Status */ : 200);
});

        return app;
    }

    /// <summary>Translate a LeagueMoveResult into the HTTP response shape.</summary>
    private static IResult MapMoveResultToHttp(LeagueMoveResult result)
    {
        return result.Status switch
        {
            LeagueMoveStatus.Ok => Results.Ok(new
            {
                leagueId = result.LeagueId,
                rootFolderId = result.NewRootFolderId,
                filesMoved = result.FilesMoved,
                oldPath = result.OldPath,
                newPath = result.NewPath,
                message = result.Message,
            }),
            LeagueMoveStatus.SameRootFolder => Results.Ok(new
            {
                leagueId = result.LeagueId,
                rootFolderId = result.NewRootFolderId,
                message = "League is already bound to that root folder; nothing to do.",
            }),
            LeagueMoveStatus.LeagueNotFound => Results.NotFound(new { error = $"League {result.LeagueId} not found" }),
            LeagueMoveStatus.RootFolderNotFound => Results.BadRequest(new { error = $"Root folder {result.NewRootFolderId} does not exist." }),
            LeagueMoveStatus.RootFolderInaccessible => Results.BadRequest(new { error = $"Root folder is not accessible: {result.Message}" }),
            LeagueMoveStatus.SourceFolderAmbiguous => Results.BadRequest(new { error = result.Message ?? "Could not resolve the league's current on-disk folder." }),
            LeagueMoveStatus.DestinationExists => Results.Conflict(new { error = result.Message ?? "Destination already exists." }),
            LeagueMoveStatus.MoveFailed => Results.Problem(detail: result.Message, statusCode: 500, title: "League move failed"),
            _ => Results.Problem(detail: "Unknown move status", statusCode: 500),
        };
    }

    /// <summary>
    /// Decides which of a league's events the page shows. Motorsport leagues
    /// filter by session type, team leagues by monitored team. showAll skips
    /// both, so a user can find a session or a team's game they do not follow
    /// and monitor it by hand.
    /// </summary>

    /// <summary>
    /// True when a folder is safe to delete recursively for a league. The
    /// target must sit strictly inside that league's own root folder, and it
    /// must never be a configured root or an ancestor of one. Containment is
    /// what stops a naming format or a league name from resolving sideways
    /// out of the root; the root check stops the layout assumptions that
    /// previously resolved to the root itself.
    /// </summary>
    /// <summary>
    /// Whether a folder holds this league's files and nobody else's.
    ///
    /// The folder chosen for deletion comes from the naming settings as they
    /// stand, so it can name somewhere this league never wrote to. Recursive
    /// deletion needs more than a plausible name, so the tracked paths are
    /// asked: at least one of this league's files has to be in there, and none
    /// of any other league's.
    /// </summary>
    private static async Task<bool> FolderBelongsToLeagueAsync(SportarrDbContext db, string folder, int leagueId)
    {
        string prefix;
        try
        {
            prefix = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        }
        catch
        {
            return false;
        }

        var tracked = await db.EventFiles
            .Where(f => f.FilePath != null && f.FilePath != "")
            .Select(f => new { f.FilePath, LeagueId = f.Event != null ? f.Event.LeagueId : null })
            .ToListAsync();

        var mine = false;

        foreach (var file in tracked)
        {
            string full;
            try
            {
                full = Path.GetFullPath(file.FilePath!);
            }
            catch
            {
                continue;
            }

            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

            // Somebody else keeps files in here, so it is not this league's
            // folder to remove whatever it is called.
            if (file.LeagueId != leagueId) return false;

            mine = true;
        }

        return mine;
    }

    internal static bool IsSafeLeagueFolderTarget(string target, string? leagueRootPath, IEnumerable<string> rootFolderPaths)
    {
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(leagueRootPath))
        {
            return false;
        }

        string full, root;
        try
        {
            full = Normalize(target);
            root = Normalize(leagueRootPath);
        }
        catch
        {
            return false;
        }

        // Must be strictly below the league's own root.
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var configured in rootFolderPaths)
        {
            if (string.IsNullOrWhiteSpace(configured))
            {
                continue;
            }

            string other;
            try { other = Normalize(configured); } catch { return false; }

            if (string.Equals(full, other, StringComparison.OrdinalIgnoreCase)
                || other.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;

        static string Normalize(string p) =>
            Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
    /// <summary>
    /// Events the league stores but would not store today, split by what
    /// keeps each one. This mirrors what the sync ingests, not what the page
    /// shows. A session type the page hides is still stored, so removing it
    /// would only make the next sync fetch it again.
    /// </summary>
    internal static async Task<UnfollowedEventSummary> ClassifyUnfollowedEventsAsync(
        SportarrDbContext db, League league, CancellationToken cancellationToken)
    {
        var summary = new UnfollowedEventSummary
        {
            Total = await db.Events.CountAsync(e => e.LeagueId == league.Id, cancellationToken)
        };

        // The sync stores every game while this is on, and stores every game
        // of a teamless sport or a league with no team selection. Answered
        // before the events are read, because these are the common cases.
        if (league.KeepAllEvents || LeagueSportRules.IsTeamlessSport(league.Sport, league.Name, league.SportFormat))
        {
            return summary;
        }

        var monitoredTeamIds = MonitoredTeamExternalIds(league);
        if (monitoredTeamIds.Count == 0)
        {
            return summary;
        }

        var events = await db.Events
            .Where(e => e.LeagueId == league.Id)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        // Files are read as a set of ids rather than a loaded graph. A league
        // holds tens of thousands of events and this runs on every dialog.
        var eventIdsWithFiles = (await db.EventFiles
                .Where(f => f.Event != null && f.Event.LeagueId == league.Id)
                .Select(f => f.EventId)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();

        var busyEventIds = await BusyEventIdsAsync(db, league.Id, cancellationToken);

        ClassifyUnfollowedEvents(events, league, busyEventIds, eventIdsWithFiles, summary);
        return summary;
    }

    internal static HashSet<string> MonitoredTeamExternalIds(League league) =>
        league.MonitoredTeams
            .Where(lt => lt.Monitored && lt.Team != null)
            .Select(lt => lt.Team!.ExternalId)
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .ToHashSet();

    internal static bool MatchesMonitoredTeams(Event evt, HashSet<string> monitoredTeamIds) =>
        (evt.HomeTeamExternalId != null && monitoredTeamIds.Contains(evt.HomeTeamExternalId)) ||
        (evt.AwayTeamExternalId != null && monitoredTeamIds.Contains(evt.AwayTeamExternalId));

    /// <summary>
    /// The classification itself, season by season, so a broken team mapping
    /// in one season cannot offer up another.
    /// </summary>
    internal static void ClassifyUnfollowedEvents(
        List<Event> events,
        League league,
        HashSet<int> busyEventIds,
        HashSet<int> eventIdsWithFiles,
        UnfollowedEventSummary summary)
    {
        // Repeated from the caller, which skips reading the events at all in
        // these cases. The rule belongs with the classification, not with the
        // query that avoids it.
        if (league.KeepAllEvents || LeagueSportRules.IsTeamlessSport(league.Sport, league.Name, league.SportFormat))
        {
            return;
        }

        var monitoredTeamIds = MonitoredTeamExternalIds(league);
        if (monitoredTeamIds.Count == 0)
        {
            return;
        }

        foreach (var season in events.GroupBy(e => e.Season))
        {
            // A season the events do not name cannot be classified. Cup rounds
            // are read from the shape of a whole season, and there is no
            // season here to read.
            if (string.IsNullOrWhiteSpace(season.Key))
            {
                continue;
            }

            var seasonEvents = season.ToList();

            // Same guard the sync applies, and per season for the same reason.
            // Every event failing the team side means the team ids do not line
            // up, not that the user follows nobody who plays.
            if (!seasonEvents.Any(e => MatchesMonitoredTeams(e, monitoredTeamIds)))
            {
                continue;
            }

            // Held by reference, not by id, so an event that has never been
            // saved still classifies correctly.
            var stored = FilterEventsByMonitoredTeams(seasonEvents, monitoredTeamIds, league).ToHashSet();

            foreach (var evt in seasonEvents.Where(e => !stored.Contains(e)))
            {
                // Nothing upstream to fetch it back with. A game added by hand
                // or created by a library import is gone for good, so it is
                // never on offer.
                if (string.IsNullOrEmpty(evt.ExternalId))
                {
                    summary.KeptLocalOnly++;
                }
                else if (evt.ManuallyMonitored)
                {
                    summary.KeptManuallyMonitored++;
                }
                else if (evt.HasFile || eventIdsWithFiles.Contains(evt.Id))
                {
                    summary.KeptWithFiles++;
                }
                else if (busyEventIds.Contains(evt.Id))
                {
                    summary.KeptBusy++;
                }
                else
                {
                    summary.Removable.Add(evt.Id);
                }
            }
        }
    }

    internal sealed class UnfollowedEventSummary
    {
        public int Total { get; set; }
        public List<int> Removable { get; } = new();
        public int KeptManuallyMonitored { get; set; }
        public int KeptWithFiles { get; set; }
        public int KeptBusy { get; set; }
        public int KeptLocalOnly { get; set; }

        /// <summary>
        /// Names this exact set of events, so a removal can tell that the set
        /// changed between the count and the click.
        /// </summary>
        public string Signature
        {
            get
            {
                var ids = string.Join(",", Removable.OrderBy(id => id));
                var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ids));
                return Convert.ToHexString(hash)[..16];
            }
        }
    }

    /// <summary>
    /// Events with something in flight against them: a download, a release
    /// waiting out a delay profile, an import waiting on a decision, or a
    /// recording. Also events with grab history, because that history is how
    /// a file that went missing is fetched again and the database cascades it
    /// away with the event.
    /// </summary>
    internal static async Task<HashSet<int>> BusyEventIdsAsync(
        SportarrDbContext db, int leagueId, CancellationToken cancellationToken)
    {
        var queued = await db.DownloadQueue
            .Where(q => q.Event != null && q.Event.LeagueId == leagueId)
            .Select(q => q.EventId)
            .ToListAsync(cancellationToken);

        var scheduled = await db.DvrRecordings
            .Where(r => r.Event != null && r.Event.LeagueId == leagueId)
            .Select(r => r.EventId!.Value)
            .ToListAsync(cancellationToken);

        // Only history that still means something. An import records how a
        // file that later went missing is fetched again, and the database
        // cascades that record away with the event. A grab that never landed
        // pins nothing.
        var grabbed = await db.GrabHistory
            .Where(g => g.Event != null && g.Event.LeagueId == leagueId && g.WasImported)
            .Select(g => g.EventId)
            .ToListAsync(cancellationToken);

        var pending = await db.PendingReleases
            .Where(r => r.Event != null && r.Event.LeagueId == leagueId)
            .Select(r => r.EventId)
            .ToListAsync(cancellationToken);

        return queued.Concat(scheduled).Concat(grabbed).Concat(pending).ToHashSet();
    }

    internal static List<Event> SelectVisibleEvents(List<Event> events, League league, bool showAll)
    {
        // "Show all events" is one choice about the whole league. The sync
        // stores every event for it, and the list shows every event it
        // stored. Without this the setting filled the library with games the
        // page then hid again.
        if (showAll || league.KeepAllEvents)
        {
            return events;
        }

        if (EventPartDetector.IsMotorsport(league.Sport))
        {
            // null means no session filter. An empty string means the user
            // cleared every session, so nothing shows.
            if (league.MonitoredSessionTypes == null) return events;
            if (league.MonitoredSessionTypes.Length == 0) return new List<Event>();

            return events
                .Where(e => EventPartDetector.IsMotorsportSessionMonitored(e.Title, league.Name, league.MonitoredSessionTypes))
                .ToList();
        }

        // Teamless sports have no meaningful home/away structure, so they
        // never filter by team.
        var monitoredTeamIds = new HashSet<string>();
        if (!LeagueSportRules.IsTeamlessSport(league.Sport, league.Name, league.SportFormat))
        {
            monitoredTeamIds = league.MonitoredTeams
                .Where(lt => lt.Monitored && lt.Team != null)
                .Select(lt => lt.Team!.ExternalId)
                .Where(id => !string.IsNullOrEmpty(id))
                .Select(id => id!)
                .ToHashSet();
        }

        return monitoredTeamIds.Count == 0
            ? events
            : FilterEventsByMonitoredTeams(events, monitoredTeamIds, league, includeManualSelections: true);
    }

    /// <summary>
    /// Display-side counterpart of the sync's monitored-team filter. Keeps
    /// team games, events the specials opt-ins bypass the filter for, and
    /// events that hold files. Cup stage sizes are computed per season, the
    /// same way the sync computes them.
    /// </summary>
    internal static List<Event> FilterEventsByMonitoredTeams(
        List<Event> events, HashSet<string> monitoredTeamIds, League league,
        bool includeManualSelections = false)
    {
        // Season-less strays would pool into one bucket and let bracket
        // arithmetic infer cup stages from unrelated events, so they get
        // no cup inference. Numeric codes and word rounds still classify.
        var cupStageSizesBySeason = events
            .GroupBy(e => e.Season ?? "")
            .ToDictionary(g => g.Key, g => g.Key.Length == 0
                ? (IReadOnlySet<int>)new HashSet<int>()
                : SpecialEventClassifier.ComputeCupStageSizes(g.Select(ev => ev.Round)));

        return events
            .Where(e =>
                (includeManualSelections && e.ManuallyMonitored) ||
                e.HasFile ||
                SpecialEventClassifier.IsIncludedByTeamSelection(league, e.Round, e.Title,
                    MatchesMonitoredTeams(e, monitoredTeamIds),
                    cupStageSizesBySeason[e.Season ?? ""], e.HasLaterSeasonFinal))
            .ToList();
    }

    internal sealed record LeagueLibraryStats(
        int EventCount,
        int MonitoredEventCount,
        int FileCount,
        int DownloadedMonitoredCount,
        int UpcomingCount,
        bool HasFutureEvents);

    // One aggregate query replaces the old per-league loop (previously
    // 4x CountAsync + 1x AnyAsync per league - 200-250 round trips for a
    // 40-50 league library on every load of the main library view).
    // An event is upcoming only when its start is after now. A live or just
    // started event is not upcoming, so it stays visible as missing.
    internal static async Task<Dictionary<int, LeagueLibraryStats>> GetLibraryStatsAsync(
        SportarrDbContext db, List<int?> leagueIds, DateTime now)
    {
        var rows = await db.Events
            .AsNoTracking()
            .Where(e => e.LeagueId != null && leagueIds.Contains(e.LeagueId.Value))
            .GroupBy(e => e.LeagueId!.Value)
            .Select(g => new
            {
                LeagueId = g.Key,
                EventCount = g.Count(),
                MonitoredEventCount = g.Count(e => e.Monitored),
                FileCount = g.Count(e => e.HasFile),
                DownloadedMonitoredCount = g.Count(e => e.Monitored && e.HasFile),
                UpcomingCount = g.Count(e => e.Monitored && !e.HasFile && e.EventDate > now),
                HasFutureEvents = g.Any(e => e.Monitored && e.EventDate > now)
            })
            .ToListAsync();

        return rows.ToDictionary(
            r => r.LeagueId,
            r => new LeagueLibraryStats(
                r.EventCount,
                r.MonitoredEventCount,
                r.FileCount,
                r.DownloadedMonitoredCount,
                r.UpcomingCount,
                r.HasFutureEvents));
    }

    internal static (int CurrentPage, int Size) NormalizeLeagueEventsPaging(int? page, int? pageSize)
        => (Math.Max(1, page ?? 1), Math.Clamp(pageSize ?? 100, 1, 1000));

    internal static int LeagueEventsTotalPages(int totalRecords, int size)
        => (int)Math.Ceiling(totalRecords / (double)size);

    internal static int LeagueEventsPageOffset(int currentPage, int size)
        => (int)Math.Clamp(((long)currentPage - 1) * size, 0, int.MaxValue);

    internal static async Task<List<Event>> LoadLeagueEventsForVisibilityAsync(
        SportarrDbContext db, int leagueId, string? season)
    {
        var query = db.Events
            .AsNoTracking()
            .Include(e => e.HomeTeam)
            .Include(e => e.AwayTeam)
            .Include(e => e.Files)
            .Where(e => e.LeagueId == leagueId);

        if (!string.IsNullOrEmpty(season))
        {
            query = season == "Unknown"
                ? query.Where(e => e.Season == null || e.Season == "")
                : query.Where(e => e.Season == season);
        }

        return await query
            .OrderByDescending(e => e.EventDate)
            .ThenByDescending(e => e.Id)
            .ToListAsync();
    }

    // Cup visibility needs every round in a season before paging.
    internal static async Task<LeagueEventsPageSlice> GetFilteredEventPageAsync(
        SportarrDbContext db, League league, string? season, bool showAll, int currentPage, int size)
    {
        var events = await LoadLeagueEventsForVisibilityAsync(db, league.Id, season);
        var filteredEvents = SelectVisibleEvents(events, league, showAll);

        return new LeagueEventsPageSlice
        {
            TotalRecords = filteredEvents.Count,
            Records = filteredEvents
                .Skip(LeagueEventsPageOffset(currentPage, size))
                .Take(size)
                .ToList(),
        };
    }

    internal sealed class LeagueEventsPageSlice
    {
        public required int TotalRecords { get; init; }
        public required List<Event> Records { get; init; }
    }

    internal static async Task<LeagueEventsPageSlice> GetUnfilteredEventPageAsync(
        SportarrDbContext db, int leagueId, string? season, int currentPage, int size)
    {
        var (countQuery, pageQuery) = ComposeUnfilteredEventPageQueries(db, leagueId, season, currentPage, size);
        async Task<LeagueEventsPageSlice> ReadPageAsync()
        {
            var totalRecords = await countQuery.CountAsync();
            var records = await pageQuery.ToListAsync();
            return new LeagueEventsPageSlice { TotalRecords = totalRecords, Records = records };
        }

        if (db.Database.IsSqlite())
        {
            await db.Database.OpenConnectionAsync();
            try
            {
                var connection = (SqliteConnection)db.Database.GetDbConnection();
                // A deferred transaction lets WAL writers proceed during the page read.
                await using var sqliteTransaction = connection.BeginTransaction(IsolationLevel.Serializable, deferred: true);
                await using var transaction = await db.Database.UseTransactionAsync(sqliteTransaction);
                var page = await ReadPageAsync();
                await transaction!.CommitAsync();
                return page;
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }

        await using var postgresTransaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        var result = await ReadPageAsync();
        await postgresTransaction.CommitAsync();
        return result;
    }

    // The Id tiebreaker keeps page boundaries stable for tied dates.
    internal static (IQueryable<Event> CountQuery, IQueryable<Event> PageQuery) ComposeUnfilteredEventPageQueries(
        SportarrDbContext db, int leagueId, string? season, int currentPage, int size)
    {
        var query = db.Events
            .AsNoTracking()
            .Where(e => e.LeagueId == leagueId);

        // "Unknown" includes null and empty season values.
        if (!string.IsNullOrEmpty(season))
        {
            query = season == "Unknown"
                ? query.Where(e => e.Season == null || e.Season == "")
                : query.Where(e => e.Season == season);
        }

        var pageQuery = query
            .Include(e => e.HomeTeam)
            .Include(e => e.AwayTeam)
            .Include(e => e.Files)
            .OrderByDescending(e => e.EventDate)
            .ThenByDescending(e => e.Id)
            .Skip(LeagueEventsPageOffset(currentPage, size))
            .Take(size);

        return (CountQuery: query, PageQuery: pageQuery);
    }
}

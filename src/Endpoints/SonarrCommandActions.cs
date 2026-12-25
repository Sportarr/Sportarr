using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using TaskStatus = Sportarr.Api.Models.TaskStatus;

namespace Sportarr.Api.Endpoints;

/// <summary>
/// Runs the v3 commands that have a match in Sportarr, and shapes the replies.
/// </summary>
internal static class SonarrCommandActions
{
    // Replies without a task row need ids that no task row can have.
    private const int FirstMadeUpId = 1_000_000_000;
    private static int _madeUpId = FirstMadeUpId;

    // Each search costs indexer requests, and a league can hold thousands of events.
    private const int MaxSearchesPerCommand = 100;

    // League ids start at 1.
    private const int AllLeaguesCooldownId = 0;

    private static readonly SemaphoreSlim QueueOnceGate = new(1, 1);

    private static readonly string[] FightCardParts = { "Early Prelims", "Prelims", "Main Card" };

    private static readonly Dictionary<string, string> V3NamesByTask = new()
    {
        ["RefreshDownloads"] = "RefreshMonitoredDownloads",
        ["RefreshLeague"] = "RefreshSeries",
        ["EventSearch"] = "EpisodeSearch",
        ["BacklogSearch"] = "MissingEpisodeSearch"
    };

    internal static int NextMadeUpId() => Interlocked.Increment(ref _madeUpId);

    internal static async Task<object> RunAsync(
        string? commandName, JsonElement root, SportarrDbContext db, IServiceProvider services, ILogger logger)
    {
        switch (commandName?.ToLowerInvariant())
        {
            case "rsssync":
                return ToV3Command(await QueueOnceAsync(db, services, "RSS Sync", "RssSync"), commandName);

            case "refreshmonitoreddownloads":
            case "processmonitoreddownloads":
                return ToV3Command(await QueueOnceAsync(db, services, "Refresh Downloads", "RefreshDownloads"), commandName);

            case "refreshseries":
                return await RefreshSeriesAsync(commandName, ReadIds(root, "seriesId", "seriesIds"), db, services, logger);

            case "rescanseries":
                services.GetRequiredService<DiskScanService>().TriggerScanNow();
                return Completed(commandName, "Disk scan started");

            case "episodesearch":
                return await SearchEpisodesAsync(commandName, ReadIds(root, "episodeId", "episodeIds"), db, services, logger);

            case "seriessearch":
            case "seasonsearch":
            {
                var seriesIds = ReadIds(root, "seriesId");
                if (seriesIds.Count == 0)
                {
                    return Completed(commandName, "No series was given");
                }

                int? season = null;
                if (commandName.Equals("SeasonSearch", StringComparison.OrdinalIgnoreCase))
                {
                    season = ReadIds(root, "seasonNumber").Cast<int?>().FirstOrDefault();
                    if (season == null)
                    {
                        return Completed(commandName, "No season was given");
                    }
                }

                return await SearchLeagueAsync(commandName, seriesIds[0], season, missingOnly: season == null, db, services, logger);
            }

            case "missingepisodesearch":
            {
                var seriesIds = ReadIds(root, "seriesId");
                return seriesIds.Count > 0
                    ? await SearchLeagueAsync(commandName, seriesIds[0], season: null, missingOnly: true, db, services, logger)
                    : await StartBacklogSearchAsync(commandName, services);
            }

            case "cutoffunmetepisodesearch":
                return await StartBacklogSearchAsync(commandName, services);

            default:
                logger.LogInformation("[V3-COMPAT] Command '{Command}' has no match here, nothing was run", commandName);
                return Completed(commandName, "This command has no effect in Sportarr");
        }
    }

    /// <summary>
    /// The unfinished tasks, followed by the newest finished ones.
    /// </summary>
    internal static async Task<List<object>> ListAsync(SportarrDbContext db)
    {
        var active = await db.Tasks.AsNoTracking()
            .Where(t => t.Status == TaskStatus.Queued || t.Status == TaskStatus.Running || t.Status == TaskStatus.Aborting)
            .OrderBy(t => t.Id)
            .Take(200)
            .ToListAsync();
        var finished = await db.Tasks.AsNoTracking()
            .Where(t => t.Status != TaskStatus.Queued && t.Status != TaskStatus.Running && t.Status != TaskStatus.Aborting)
            .OrderByDescending(t => t.Id)
            .Take(50)
            .ToListAsync();

        return active.Concat(finished).Select(t => ToV3Command(t)).ToList();
    }

    internal static async Task<object> GetAsync(int id, SportarrDbContext db)
    {
        var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id);

        // Old task rows are cleaned up, and some replies never had a row.
        // Both kinds are finished, and a poll must be able to end.
        return task == null ? Completed(string.Empty, "Completed", id) : ToV3Command(task);
    }

    internal static async Task<bool> CancelAsync(int id, SportarrDbContext db, IServiceProvider services)
    {
        var searchId = await db.Tasks.AsNoTracking().Where(t => t.Id == id).Select(t => t.CancellationId).FirstOrDefaultAsync();

        // Searches run from their own queue. A change to the task row alone does not stop them.
        return searchId != null && SearchQueueService.UnfinishedSearchIds().Contains(searchId)
            ? await services.GetRequiredService<SearchQueueService>().CancelSearchAsync(searchId)
            : await services.GetRequiredService<TaskService>().CancelTaskAsync(id);
    }

    private static async Task<object> RefreshSeriesAsync(
        string commandName, List<int> seriesIds, SportarrDbContext db, IServiceProvider services, ILogger logger)
    {
        if (seriesIds.Count == 0)
        {
            if (!LeagueEndpoints.TryStartRefreshCooldown(AllLeaguesCooldownId))
            {
                return Completed(commandName, "Refreshed a short time ago, skipped");
            }

            var poll = services.GetRequiredService<HubChangesPollerService>().PollNowAsync(CancellationToken.None);
            _ = poll.ContinueWith(
                t => logger.LogWarning(t.Exception, "[V3-COMPAT] Refresh of all series failed"),
                TaskContinuationOptions.OnlyOnFaulted);
            return Completed(commandName, "Refresh started");
        }

        var leagues = await db.Leagues.AsNoTracking()
            .Where(l => seriesIds.Contains(l.Id))
            .Select(l => l.Id)
            .ToListAsync();

        AppTask? last = null;
        foreach (var leagueId in leagues)
        {
            // The refresh button has the same limit, to protect the hub.
            if (!LeagueEndpoints.TryStartRefreshCooldown(leagueId))
            {
                continue;
            }

            var body = JsonSerializer.Serialize(new { leagueId, scope = "current" });
            last = await QueueOnceAsync(db, services, "Quick Sync", "RefreshLeague", body);
        }

        if (last != null)
        {
            return ToV3Command(last, commandName);
        }

        return Completed(commandName, leagues.Count == 0 ? "Series not found" : "Refreshed a short time ago, skipped");
    }

    private static async Task<object> SearchEpisodesAsync(
        string commandName, List<int> episodeIds, SportarrDbContext db, IServiceProvider services, ILogger logger)
    {
        var now = DateTime.UtcNow;
        var events = await SearchableEvents(db)
            .Where(e => episodeIds.Contains(e.Id) && e.EventDate <= now)
            .ToListAsync();
        return await QueueSearchesAsync(commandName, events, isManualSearch: true, services, logger);
    }

    private static async Task<object> SearchLeagueAsync(
        string commandName, int leagueId, int? season, bool missingOnly, SportarrDbContext db, IServiceProvider services, ILogger logger)
    {
        // Releases do not exist until the event is over.
        var cutoff = DateTime.UtcNow.AddHours(-1);
        var query = SearchableEvents(db)
            .Where(e => e.LeagueId == leagueId && e.Monitored && e.EventDate <= cutoff);
        if (season.HasValue)
        {
            query = query.Where(e => e.SeasonNumber == season.Value);
        }

        if (missingOnly)
        {
            query = query.Where(e => !e.HasFile);
        }

        return await QueueSearchesAsync(commandName, await query.ToListAsync(), isManualSearch: false, services, logger);
    }

    private static IQueryable<Event> SearchableEvents(SportarrDbContext db) =>
        db.Events.AsNoTracking()
            .Include(e => e.League)
            .Where(e => e.Status == null
                || (e.Status.ToLower() != "postponed" && e.Status.ToLower() != "cancelled" && e.Status.ToLower() != "canceled"));

    private static async Task<object> QueueSearchesAsync(
        string commandName, List<Event> events, bool isManualSearch, IServiceProvider services, ILogger logger)
    {
        if (events.Count == 0)
        {
            return Completed(commandName, "No events are ready to search");
        }

        var queue = services.GetRequiredService<SearchQueueService>();
        var config = await services.GetRequiredService<ConfigService>().GetConfigAsync();

        var searches = events
            .OrderByDescending(e => e.EventDate)
            .SelectMany(e => PartsToSearch(e, config.EnableMultiPartEpisodes).Select(part => (EventId: e.Id, Part: part)))
            .ToList();
        if (searches.Count > MaxSearchesPerCommand)
        {
            logger.LogWarning("[V3-COMPAT] {Command} asked for {Count} searches. Only the newest {Max} are queued",
                commandName, searches.Count, MaxSearchesPerCommand);
        }

        int? lastTaskId = null;
        foreach (var search in searches.Take(MaxSearchesPerCommand))
        {
            var item = await queue.QueueSearchAsync(search.EventId, search.Part, isManualSearch);
            lastTaskId = item.TaskId ?? lastTaskId;
        }

        if (lastTaskId == null)
        {
            return Completed(commandName, "No search was queued");
        }

        // The last search ends last, so a client that polls it waits for all of them.
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == lastTaskId.Value);
        return task == null ? Completed(commandName, "Completed", lastTaskId) : ToV3Command(task, commandName);
    }

    private static IEnumerable<string?> PartsToSearch(Event evt, bool multiPartEnabled)
    {
        if (!EventPartDetector.IsFightingSport(evt.Sport ?? string.Empty)
            || !EventPartDetector.UsesParts(multiPartEnabled, evt, evt.League))
        {
            return new string?[] { null };
        }

        var monitored = evt.MonitoredParts ?? evt.League?.MonitoredParts;
        return string.IsNullOrEmpty(monitored)
            ? FightCardParts
            : monitored.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static async Task<object> StartBacklogSearchAsync(string commandName, IServiceProvider services)
    {
        var task = await services.GetRequiredService<TaskService>()
            .StartManualPassAsync("Backlog Search", "BacklogSearch", services.GetRequiredService<BacklogSearchService>());
        return task == null
            ? Completed(commandName, "Backlog search is already running")
            : ToV3Command(task, commandName);
    }

    // Some clients send the same command every few seconds. One waiting or
    // running task is enough for all of them.
    private static async Task<AppTask> QueueOnceAsync(
        SportarrDbContext db, IServiceProvider services, string name, string commandName, string? body = null)
    {
        await QueueOnceGate.WaitAsync();
        try
        {
            var existing = await db.Tasks.AsNoTracking()
                .Where(t => t.CommandName == commandName && t.Body == body
                    && (t.Status == TaskStatus.Queued || t.Status == TaskStatus.Running))
                .OrderByDescending(t => t.Id)
                .FirstOrDefaultAsync();
            return existing
                ?? await services.GetRequiredService<TaskService>().QueueTaskAsync(name, commandName, body: body);
        }
        finally
        {
            QueueOnceGate.Release();
        }
    }

    // Accepts a number or an array of numbers under any of the given names.
    private static List<int> ReadIds(JsonElement root, params string[] properties)
    {
        var ids = new List<int>();
        foreach (var property in properties)
        {
            if (!root.TryGetProperty(property, out var value))
            {
                continue;
            }

            var elements = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : new List<JsonElement> { value };
            foreach (var element in elements)
            {
                if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var id))
                {
                    ids.Add(id);
                }
            }
        }

        return ids.Distinct().ToList();
    }

    private static object ToV3Command(AppTask task, string? requestedName = null)
    {
        var name = requestedName ?? V3NamesByTask.GetValueOrDefault(task.CommandName, task.CommandName);
        var status = task.Status switch
        {
            TaskStatus.Queued => "queued",
            TaskStatus.Running or TaskStatus.Aborting => "started",
            TaskStatus.Completed => "completed",
            TaskStatus.Failed => "failed",
            _ => "cancelled"
        };
        var result = task.Status switch
        {
            TaskStatus.Completed => "successful",
            TaskStatus.Failed => "unsuccessful",
            _ => "unknown"
        };

        return Shape(task.Id, name, task.Message, status, result, task.Queued, task.Started, task.Ended,
            task.Duration, task.Exception, task.IsManual ? "manual" : "unspecified");
    }

    private static object Completed(string? name, string message, int? id = null)
    {
        var now = DateTime.UtcNow;
        return Shape(id ?? NextMadeUpId(), name, message, "completed", "successful", now, now, now, TimeSpan.Zero, null, "manual");
    }

    private static object Shape(
        int id, string? name, string? message, string status, string result,
        DateTime queued, DateTime? started, DateTime? ended, TimeSpan? duration, string? exception, string trigger) => new
    {
        id,
        name,
        commandName = name,
        message,
        body = new { },
        priority = "normal",
        status,
        result,
        queued = queued.ToString("o"),
        started = started?.ToString("o"),
        ended = ended?.ToString("o"),
        duration = duration?.ToString("c"),
        exception,
        trigger,
        stateChangeTime = (ended ?? started ?? queued).ToString("o"),
        sendUpdatesToClient = true,
        updateScheduledTask = false,
        lastExecutionTime = (string?)null
    };
}

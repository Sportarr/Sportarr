using Microsoft.EntityFrameworkCore;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services.Interfaces;

namespace Sportarr.Api.Services;

/// <summary>
/// Background service that auto-unmonitors and deletes files for events once
/// they've aged past a per-type or per-league retention window (League.RetentionDays,
/// 0 = keep forever; League.SessionTypeRetentionDays overrides per session or
/// event type). Sports content ages out differently than TV - once a
/// match airs, most users have no reason to keep it, and old events otherwise
/// pile up on disk indefinitely - but how long varies by competition, so the
/// window is per league rather than global. Installs that had opted into the
/// old global retention get its value seeded onto every league once, then
/// the global flag is retired.
/// </summary>
public class EventRetentionService : BackgroundService, IManualPassService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<EventRetentionService> _logger;
    private readonly ScheduledPassGate _passGate = new();

    // Retention doesn't need to be checked often - once a day is plenty for a
    // day-granularity threshold.
    private readonly TimeSpan _checkInterval = TimeSpan.FromHours(24);

    public EventRetentionService(
        IServiceProvider serviceProvider,
        ILogger<EventRetentionService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("[Event Retention] Service started");

        // Let other services (config, database) finish initializing first.
        await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _passGate.RunScheduledAsync(() => RunRetentionPassAsync(stoppingToken), _checkInterval / 2, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Event Retention] Error during retention pass");
            }

            await Task.Delay(_checkInterval, stoppingToken);
        }

        _logger.LogInformation("[Event Retention] Service stopped");
    }

    /// <summary>
    /// Runs one retention pass now.
    /// </summary>
    public async Task PassAsync(CancellationToken cancellationToken) => await RunRetentionPassAsync(cancellationToken);

    public ScheduledPassGate PassGate => _passGate;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await _passGate.StopAsync(cancellationToken);
    }

    /// <summary>
    /// Find old monitored events and old unmonitored events with files,
    /// delete their files (respecting the recycle bin, same as the manual
    /// "delete all files" action), and unmonitor them so they stop being
    /// re-searched. Returns the number of events processed. Public so
    /// tests can run a pass directly. Run Now goes through PassAsync.
    /// </summary>
    public async Task<int> RunRetentionPassAsync(CancellationToken cancellationToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        var configService = scope.ServiceProvider.GetRequiredService<ConfigService>();
        var notificationService = scope.ServiceProvider.GetRequiredService<NotificationService>();
        var metadataWriterService = scope.ServiceProvider.GetRequiredService<IMetadataWriterService>();

        var config = await configService.GetConfigAsync();

        // One-time upgrade path: installs that had opted into the retired
        // global retention keep their behavior by seeding its window onto
        // every league that hasn't set its own, then the global flag is
        // cleared so this never runs again (and the user's subsequent
        // per-league choices are never overwritten).
        if (config.EnableEventRetention && config.EventRetentionDays > 0)
        {
            var seeded = 0;
            var leaguesToSeed = await db.Leagues
                .Where(l => l.RetentionDays == 0)
                .ToListAsync(cancellationToken);
            foreach (var league in leaguesToSeed)
            {
                league.RetentionDays = config.EventRetentionDays;
                seeded++;
            }
            await db.SaveChangesAsync(cancellationToken);

            config.EnableEventRetention = false;
            await configService.SaveConfigAsync(config);

            _logger.LogInformation(
                "[Event Retention] Migrated retired global retention ({Days} days) onto {Count} league(s); retention is per-league from now on",
                config.EventRetentionDays, seeded);
        }

        var now = DateTime.UtcNow;

        // Pull retention-enabled leagues first. Each event carries its own
        // per-type window within a league, so the query uses the shortest
        // window and the in-memory check picks what really expired.
        var retentionLeagues = await db.Leagues
            .Where(l => l.RetentionDays > 0 || l.SessionTypeRetentionDays != null)
            .ToListAsync(cancellationToken);

        if (retentionLeagues.Count == 0)
            return 0;

        var eventsToProcess = new List<Event>();
        var retentionDaysByEvent = new Dictionary<int, int>();
        foreach (var league in retentionLeagues)
        {
            var windowDays = new List<int>();
            if (league.RetentionDays > 0)
                windowDays.Add(league.RetentionDays);
            Dictionary<string, int>? typeMap = null;
            if (!string.IsNullOrWhiteSpace(league.SessionTypeRetentionDays))
            {
                try
                {
                    typeMap = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(league.SessionTypeRetentionDays);
                }
                catch (System.Text.Json.JsonException)
                {
                    typeMap = null;
                }
                if (typeMap != null)
                    windowDays.AddRange(typeMap.Values.Where(v => v > 0));
            }
            if (windowDays.Count == 0)
                continue;
            var cutoff = now.AddDays(-windowDays.Min());
            var expired = await db.Events
                .Include(e => e.Files)
                .Include(e => e.League)
                .Where(e => e.LeagueId == league.Id && e.EventDate < cutoff
                    && (e.Monitored || e.Files.Any()))
                .ToListAsync(cancellationToken);

            foreach (var evt in expired)
            {
                var effectiveDays = Sportarr.Api.Helpers.SessionTypeRetentionResolver.EffectiveDays(league, evt.Title);
                if (effectiveDays <= 0 || evt.EventDate >= now.AddDays(-effectiveDays))
                    continue;
                eventsToProcess.Add(evt);
                retentionDaysByEvent[evt.Id] = effectiveDays;
            }
        }

        if (eventsToProcess.Count == 0)
            return 0;

        var recycleBinPath = config.RecycleBin;
        var useRecycleBin = !string.IsNullOrEmpty(recycleBinPath) && Directory.Exists(recycleBinPath);

        foreach (var evt in eventsToProcess)
        {
            var retentionDays = retentionDaysByEvent.GetValueOrDefault(evt.Id);
            var hadFiles = evt.Files.Count > 0;
            var deletedFilesData = evt.Files
                .Where(f => !string.IsNullOrEmpty(f.FilePath))
                .Select(f => new NotificationFileData { Path = f.FilePath, Quality = f.Quality, Size = f.Size })
                .ToList();

            // Rows for files that would not delete stay put. Removing them
            // anyway left the file on disk with nothing tracking it, and the
            // event is unmonitored a few lines below, so nothing would ever
            // look at it again. A file already gone is still removable: that
            // is the ordinary case of a file deleted outside Sportarr.
            var removableFiles = new List<EventFile>();

            foreach (var file in evt.Files.ToList())
            {
                string? recycledVideoPath = null;
                if (!File.Exists(file.FilePath))
                {
                    if (useRecycleBin)
                        recycledVideoPath = Sportarr.Api.Helpers.RecyclePaths.FindFree(recycleBinPath!, Path.GetFileName(file.FilePath));
                    try
                    {
                        await metadataWriterService.DeleteEventMetadataAsync(file, recycledVideoPath);
                        // A parked folder goes once its last file is gone.
                        FileParking.RemoveParkedFolderIfEmpty(file.FilePath, _logger);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[Event Retention] Failed to remove orphaned sidecars for: {FilePath}", file.FilePath);
                    }
                    removableFiles.Add(file);
                    continue;
                }

                try
                {
                    if (useRecycleBin)
                    {
                        var fileName = Path.GetFileName(file.FilePath);
                        var recyclePath = Sportarr.Api.Helpers.RecyclePaths.FindFree(recycleBinPath!, fileName);
                        File.Move(file.FilePath, recyclePath);
                        recycledVideoPath = recyclePath;
                    }
                    else
                    {
                        File.Delete(file.FilePath);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[Event Retention] Failed to delete file: {FilePath}", file.FilePath);
                    continue;
                }

                removableFiles.Add(file);

                try
                {
                    await metadataWriterService.DeleteEventMetadataAsync(file, recycledVideoPath);
                    // A parked folder goes once its last file is gone.
                    FileParking.RemoveParkedFolderIfEmpty(file.FilePath, _logger);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Event Retention] Failed to delete local metadata sidecars for: {FilePath}", file.FilePath);
                }
            }

            if (hadFiles)
            {
                db.RemoveRange(removableFiles);

                var keptFiles = evt.Files.Except(removableFiles).ToList();
                if (keptFiles.Count == 0)
                {
                    evt.FilePath = null;
                    evt.FileSize = null;
                    evt.Quality = null;
                }
                else
                {
                    // A file that survived is still the event's file.
                    var kept = keptFiles[0];
                    evt.FilePath = kept.FilePath;
                    evt.FileSize = kept.Size;
                    evt.Quality = kept.Quality;
                    _logger.LogWarning("[Event Retention] Event {EventId} keeps {Count} file(s) that could not be removed",
                        evt.Id, keptFiles.Count);
                }

                evt.HasFile = EventPartDetector.AreAllMonitoredPartsPresent(
                    evt.Sport, evt.Title, evt.League?.Name,
                    evt.MonitoredParts, evt.League?.MonitoredParts,
                    keptFiles.Where(f => f.Exists && !f.IsParked && File.Exists(f.FilePath))
                        .Select(f => f.PartNumber).ToArray(), config.EnableMultiPartEpisodes);

                // Report only what actually went.
                deletedFilesData = removableFiles
                    .Where(f => !string.IsNullOrEmpty(f.FilePath))
                    .Select(f => new NotificationFileData { Path = f.FilePath, Quality = f.Quality, Size = f.Size })
                    .ToList();
            }

            evt.Monitored = false;

            // Retention releases the event's manual monitoring claim.
            evt.ManuallyMonitored = false;

            _logger.LogInformation(
                "[Event Retention] Unmonitored{FileNote} event {EventId} ({Title}) - past its {Days}-day retention window (event date {EventDate:yyyy-MM-dd})",
                hadFiles ? " and deleted files for" : "", evt.Id, evt.Title, retentionDays, evt.EventDate);

            if (deletedFilesData.Count > 0)
            {
                try
                {
                    await notificationService.SendNotificationAsync(
                        NotificationTrigger.OnEventFileDelete,
                        $"Deleted: {evt.Title}",
                        $"Removed by league retention policy ({retentionDays} days)",
                        new NotificationEventData
                        {
                            EventId = evt.Id,
                            EventExternalId = evt.ExternalId,
                            EventTitle = evt.Title ?? "",
                            League = evt.League?.Name,
                            Sport = evt.Sport,
                            DeletedFiles = deletedFilesData.Count > 0 ? deletedFilesData : null
                        },
                        evt.League?.Tags);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Event Retention] Failed to send delete notification for event {EventId}", evt.Id);
                }
            }
        }

        await db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "[Event Retention] Processed {Count} event(s) past their league retention thresholds",
            eventsToProcess.Count);

        return eventsToProcess.Count;
    }
}

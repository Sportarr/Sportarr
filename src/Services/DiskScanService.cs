using Microsoft.EntityFrameworkCore;
using Sportarr.Api.Data;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;

namespace Sportarr.Api.Services;

/// <summary>
/// Background service that verifies file existence and updates event status,
/// and discovers new files dropped into root folders outside the import flow.
/// </summary>
public class DiskScanService : BackgroundService, IAsyncDisposable
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<DiskScanService> _logger;
    private const int ScanIntervalMinutes = 720; // Fallback if config can't be read; normally overridden by Config.DiskScanIntervalMinutes

    /// <summary>
    /// The grace-period delete keeps the records of a root folder with at
    /// least this many records while more than half of them are missing. A
    /// share that is down can look the same, and a kept record only waits.
    /// </summary>
    internal const int MassPruneMinimumRecords = 10;

    // When each held root folder last got its warning. A held root folder
    // can stay held for good, so it warns once a day and logs Debug between.
    private readonly Dictionary<string, DateTime> _heldRootWarned = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The root folders whose records the grace-period delete keeps: those
    /// with at least MassPruneMinimumRecords records, of which more than half
    /// are missing. Every missing record counts, also one whose grace period
    /// still runs, so records that go missing over a few days do not leave in
    /// turns. The answer comes only from the records, so a restart does not
    /// change it.
    /// </summary>
    internal static Dictionary<string, (int Missing, int Total)> MassPruneRoots(
        IEnumerable<(string? Path, bool Missing)> records, IEnumerable<string?> rootPaths)
    {
        var roots = rootPaths.ToList();
        return records
            .Select(r => (Root: RootFolderReachability.RootOf(r.Path, roots), r.Missing))
            .Where(r => r.Root != null)
            .GroupBy(r => r.Root!, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Root: g.Key, Missing: g.Count(r => r.Missing), Total: g.Count()))
            .Where(g => g.Total >= MassPruneMinimumRecords && g.Missing * 2 > g.Total)
            .ToDictionary(g => g.Root, g => (g.Missing, g.Total), StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<Dictionary<string, (int Missing, int Total)>> MassPruneRootsAsync(
        SportarrDbContext db, IEnumerable<string?> rootPaths, CancellationToken cancellationToken)
    {
        var records = await db.EventFiles.AsNoTracking()
            .Select(ef => new { ef.FilePath, Missing = !ef.Exists })
            .ToListAsync(cancellationToken);
        return MassPruneRoots(records.Select(r => ((string?)r.FilePath, r.Missing)), rootPaths);
    }

    private bool WarnToday(string root, DateTime now)
    {
        if (_heldRootWarned.TryGetValue(root, out var last) && now - last < TimeSpan.FromDays(1))
            return false;
        _heldRootWarned[root] = now;
        return true;
    }

    // Semaphore used as an async-friendly trigger. Initialized to 0 so the
    // first WaitAsync inside ExecuteAsync blocks until either the interval
    // timeout elapses or TriggerScanNow() releases the semaphore. Was a
    // ManualResetEventSlim, but the only way to wait on that with a timeout
    // is the synchronous Wait(TimeSpan), which permanently consumes one of
    // the small handful of ThreadPool workers when wrapped in Task.Run.
    // A managed-dump capture caught it blocked there. SemaphoreSlim.WaitAsync
    // is purely cooperative — no worker thread parked.
    private readonly SemaphoreSlim _scanTrigger = new(0, 1);
    private bool _disposed = false;

    public DiskScanService(
        IServiceProvider serviceProvider,
        ILogger<DiskScanService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    /// <summary>
    /// Trigger an immediate disk scan (instance method for DI). Idempotent —
    /// already-pending triggers are swallowed so the caller never has to care
    /// whether a previous trigger has been observed yet.
    /// </summary>
    public void TriggerScanNow()
    {
        try { _scanTrigger.Release(); }
        catch (SemaphoreFullException) { /* already pending - nothing to do */ }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Disk Scan Service stopping...");
        await base.StopAsync(cancellationToken);
        DisposeResources();
    }

    public async ValueTask DisposeAsync()
    {
        DisposeResources();
        GC.SuppressFinalize(this);
        await Task.CompletedTask;
    }

    private void DisposeResources()
    {
        if (!_disposed)
        {
            _scanTrigger?.Dispose();
            _disposed = true;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Disk Scan Service started");

        // Wait 2 minutes before first scan to let the app fully start
        await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ScanAllFilesAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during disk scan");
            }

            // Read fresh each cycle so a config change takes effect on the
            // next tick without an app restart.
            var scanIntervalMinutes = ScanIntervalMinutes;
            try
            {
                using var intervalScope = _serviceProvider.CreateScope();
                var configService = intervalScope.ServiceProvider.GetRequiredService<ConfigService>();
                var config = await configService.GetConfigAsync();
                scanIntervalMinutes = Math.Max(5, config.DiskScanIntervalMinutes);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read disk scan interval from config, using default");
            }

            // Wait for next scan or manual trigger. WaitAsync returns true when
            // TriggerScanNow released the semaphore (manual trigger), false when
            // the timeout elapses (regular cadence). Either is fine — we just
            // loop back to scan. OperationCanceledException = host shutdown.
            try
            {
                await _scanTrigger.WaitAsync(TimeSpan.FromMinutes(scanIntervalMinutes), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Rename rescue: a tracked file whose path no longer exists, while its
    /// directory contains exactly one untracked video file of exactly the
    /// same byte size, was almost certainly renamed in place - users do this
    /// by hand to fix naming, and a rename never changes the size. Re-point
    /// the records instead of letting miss-detection flag the event missing
    /// and eventually re-search or re-download it. Live renames are already
    /// reconciled by the file watcher; this covers renames made while
    /// Sportarr was stopped and on network mounts that never deliver watcher
    /// events. Ambiguity (zero or multiple size matches) falls through to
    /// normal miss-detection - this must never guess.
    /// </summary>
    private async Task RescueRenamedFilesAsync(SportarrDbContext db, Config config, CancellationToken cancellationToken)
    {
        var files = await db.EventFiles
            .AsNoTracking()
            .Where(ef => ef.FilePath != null && ef.FilePath != "" && ef.Size > 0)
            .Select(ef => new { ef.Id, ef.FilePath, ef.Size })
            .ToListAsync(cancellationToken);
        if (files.Count == 0)
            return;

        // Every path Sportarr already tracks, so a candidate that is just
        // another tracked file (multi-part sets, a second event's file in
        // the same folder) can never be claimed as a rename target.
        var trackedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files) trackedPaths.Add(f.FilePath!);
        var eventPaths = await db.Events
            .AsNoTracking()
            .Where(e => e.FilePath != null && e.FilePath != "")
            .Select(e => e.FilePath!)
            .ToListAsync(cancellationToken);
        foreach (var p in eventPaths) trackedPaths.Add(p);

        var videoExtensions = new HashSet<string>(SupportedExtensions.Video, StringComparer.OrdinalIgnoreCase);
        var dirListingCache = new Dictionary<string, List<FileInfo>>(StringComparer.OrdinalIgnoreCase);
        var rescued = 0;

        foreach (var file in files)
        {
            if (LibraryPathFilter.IsExcluded(file.FilePath, config.RecycleBin))
                continue;
            if (File.Exists(file.FilePath))
                continue;

            var dir = Path.GetDirectoryName(file.FilePath);
            // A missing parent directory means the mount is down or the
            // folder itself was moved - not a rename; leave it to the
            // unreachable-root and miss-detection handling.
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                continue;

            if (!dirListingCache.TryGetValue(dir, out var listing))
            {
                try
                {
                    listing = new DirectoryInfo(dir).EnumerateFiles()
                        .Where(fi => videoExtensions.Contains(fi.Extension))
                        .ToList();
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[Disk Scan] Could not list {Dir} for rename rescue", dir);
                    listing = new List<FileInfo>();
                }
                dirListingCache[dir] = listing;
            }

            var candidates = listing
                .Where(fi => fi.Length == file.Size && !trackedPaths.Contains(fi.FullName))
                .ToList();
            if (candidates.Count != 1)
                continue;

            var oldPath = file.FilePath!;
            var newPath = candidates[0].FullName;

            var row = await db.EventFiles.FirstOrDefaultAsync(ef => ef.Id == file.Id, cancellationToken);
            if (row == null)
                continue;
            row.FilePath = newPath;
            row.MarkPresent();
            row.LastVerified = DateTime.UtcNow;

            var eventsPointingAtOld = await db.Events
                .Where(e => e.FilePath == oldPath)
                .ToListAsync(cancellationToken);
            foreach (var evt in eventsPointingAtOld)
            {
                evt.FilePath = newPath;
                evt.HasFile = true;
            }

            // The watcher or a folder scan may have already filed the renamed
            // file as a new manual-import candidate; that row is stale once
            // the rename is reconciled.
            var stalePending = await db.PendingImports
                .Where(pi => pi.FilePath == newPath && pi.Status == PendingImportStatus.Pending)
                .ToListAsync(cancellationToken);
            if (stalePending.Count > 0)
                db.PendingImports.RemoveRange(stalePending);

            trackedPaths.Add(newPath);
            rescued++;
            _logger.LogInformation("[Disk Scan] Tracked file was renamed on disk; re-pointed record: {Old} -> {New}", oldPath, newPath);
        }

        if (rescued > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("[Disk Scan] Rename rescue re-pointed {Count} file record(s)", rescued);
        }
    }

    /// <summary>
    /// Scan all event files and verify they exist on disk.
    /// Optimized to use AsNoTracking and batch updates for memory efficiency.
    ///
    /// Missing-file handling is grace-period based: when a path's File.Exists()
    /// flips from true to false the row is marked Exists=false and stamped
    /// MissingSince=now. The hard-delete only happens after the file has been
    /// continuously missing for Config.EventFileMissingDeleteAfterDays. Files
    /// living under root folders that aren't currently reachable (mount not
    /// attached, NAS down, restored backup whose paths haven't been remapped
    /// yet) are skipped entirely so a transient outage can't trigger the
    /// missing-transition for a thousand files at once.
    /// </summary>
    private async Task ScanAllFilesAsync(CancellationToken cancellationToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        var configService = scope.ServiceProvider.GetRequiredService<ConfigService>();
        var config = await configService.GetConfigAsync();

        _logger.LogInformation("[Disk Scan] Starting disk scan...");

        // Rename rescue must run before miss-detection so a hand-renamed file
        // is re-pointed instead of flagged missing (and eventually re-searched).
        try
        {
            await RescueRenamedFilesAsync(db, config, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Disk Scan] Rename rescue failed; continuing with normal scan");
        }

        // Identify unreachable root folders up front. Files under any of them
        // are excluded from the existence check - we don't know whether they're
        // really missing or the mount is just down, so we leave their state
        // alone instead of marking them missing. Applied at the root-folder
        // level, mirroring the skip-cleanup-when-folder-missing guard the arr
        // family uses. An empty root folder counts too, because a share that is
        // down leaves its mount point as an empty folder. Marking, stamping,
        // the probe queue and the grace-period delete all use this one rule.
        var rootPaths = await db.RootFolders.AsNoTracking().Select(rf => rf.Path).ToListAsync(cancellationToken);
        var unreachableRoots = rootPaths
            .Where(path => !string.IsNullOrEmpty(path) && RootFolderReachability.IsRootUnreachable(path))
            .ToList();
        var unreachableRootsLookup = unreachableRoots
            .Select(p => p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar)
            .ToList();
        if (unreachableRoots.Count > 0)
        {
            _logger.LogWarning(
                "[Disk Scan] Skipping miss-detection for files under {Count} unreachable root folder(s): {Roots}",
                unreachableRoots.Count, string.Join(", ", unreachableRoots));
        }

        bool IsUnderUnreachableRoot(string? path)
        {
            if (string.IsNullOrEmpty(path) || unreachableRootsLookup.Count == 0) return false;
            return unreachableRootsLookup.Any(prefix =>
                path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        // Under a root folder whose records the grace-period delete keeps,
        // the per-file lines go to Debug. That delete logs one warning for
        // the root.
        var quietRoots = config.EventFileMissingDeleteAfterDays > 0
            ? await MassPruneRootsAsync(db, rootPaths, cancellationToken)
            : new Dictionary<string, (int Missing, int Total)>();
        LogLevel MissingFileLevel(string? path) =>
            RootFolderReachability.RootOf(path, rootPaths) is string root && quietRoots.ContainsKey(root)
                ? LogLevel.Debug : LogLevel.Warning;

        var totalMissing = 0;
        var totalFound = 0;
        var totalVerified = 0;
        var totalSkippedUnreachable = 0;

        // First, scan Events table directly using AsNoTracking and batch updates
        // Only select the fields we need to check file existence
        var eventsToCheck = await db.Events
            .AsNoTracking()
            .Where(e => e.HasFile && !string.IsNullOrEmpty(e.FilePath))
            .Select(e => new { e.Id, e.Title, e.FilePath })
            .ToListAsync(cancellationToken);

        _logger.LogInformation("[Disk Scan] Checking {Count} events with direct file paths...", eventsToCheck.Count);

        // Find missing files
        var missingEventIds = new List<int>();
        foreach (var evt in eventsToCheck)
        {
            if (IsUnderUnreachableRoot(evt.FilePath))
            {
                totalSkippedUnreachable++;
                continue;
            }
            // A path inside the recycle bin (or any excluded folder) is treated as missing,
            // not "present". This self-heals records the watcher previously re-pointed into
            // the recycle bin, which would otherwise pass File.Exists and never be flagged.
            // A parked file sits in a dot folder on purpose. It is present.
            if ((LibraryPathFilter.IsExcluded(evt.FilePath, config.RecycleBin) && !FileParking.IsParkedPath(evt.FilePath))
                || !File.Exists(evt.FilePath))
            {
                _logger.Log(MissingFileLevel(evt.FilePath), "[Disk Scan] Missing file for event '{Title}': {FilePath}", evt.Title, evt.FilePath);
                missingEventIds.Add(evt.Id);
                totalMissing++;
            }
            else
            {
                totalVerified++;
            }
        }

        // Batch update missing events. Only flips HasFile=false; FilePath /
        // FileSize / Quality stay so the next scan can re-verify when the
        // path becomes reachable again. Cleanup of these fields happens
        // separately, after the grace period elapses, gated on EventFiles'
        // MissingSince column.
        if (missingEventIds.Count > 0)
        {
            await db.Events
                .Where(e => missingEventIds.Contains(e.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.HasFile, false),
                    cancellationToken);
        }

        // Then scan EventFiles table using AsNoTracking
        var eventFilesToCheck = await db.EventFiles
            .AsNoTracking()
            .Select(ef => new { ef.Id, ef.EventId, ef.FilePath, ef.Exists, ef.MissingSince, ef.PartName, ef.PartNumber, ef.PartUnmonitoredByScan, EventTitle = ef.Event != null ? ef.Event.Title : null })
            .ToListAsync(cancellationToken);

        _logger.LogInformation("[Disk Scan] Checking {Count} event file records...", eventFilesToCheck.Count);

        var filesToMarkMissing = new List<int>();
        var filesToMarkFound = new List<int>();
        var filesToHeal = new List<int>();
        var now = DateTime.UtcNow;

        foreach (var file in eventFilesToCheck)
        {
            if (IsUnderUnreachableRoot(file.FilePath))
            {
                totalSkippedUnreachable++;
                continue;
            }

            // Treat recycle-bin / excluded paths as not present (see the Events loop above).
            // A parked file sits in a dot folder on purpose. It is present.
            var exists = (!LibraryPathFilter.IsExcluded(file.FilePath, config.RecycleBin) || FileParking.IsParkedPath(file.FilePath))
                && File.Exists(file.FilePath);
            var previousExists = file.Exists;

            // A park or unpark can move a file and then fail to save its new
            // path. Such a row is repaired below instead of marked missing.
            if (!exists && previousExists && !string.IsNullOrEmpty(file.FilePath)
                && File.Exists(FileParking.AlternatePathFor(file.FilePath)))
            {
                filesToHeal.Add(file.Id);
                continue;
            }

            if (exists != previousExists)
            {
                if (exists)
                {
                    _logger.LogDebug("[Disk Scan] File found again: {Path} (Event: {EventTitle})",
                        file.FilePath, file.EventTitle);
                    filesToMarkFound.Add(file.Id);
                    totalFound++;
                }
                else
                {
                    _logger.Log(MissingFileLevel(file.FilePath), "[Disk Scan] File missing: {Path} (Event: {EventTitle})",
                        file.FilePath, file.EventTitle);
                    filesToMarkMissing.Add(file.Id);
                    totalMissing++;
                }
            }
            else
            {
                if (exists) totalVerified++;
            }
        }


        // Repair moved rows. A row whose other path another row owns stays
        // missing, so two rows never share one file.
        if (filesToHeal.Count > 0)
        {
            var rows = await db.EventFiles.Where(ef => filesToHeal.Contains(ef.Id)).ToListAsync(cancellationToken);
            await FileParking.HealAsync(db, rows, _logger, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            filesToMarkMissing.AddRange(rows.Where(r => !File.Exists(r.FilePath)).Select(r => r.Id));
            totalVerified += rows.Count(r => File.Exists(r.FilePath));
        }

        // Batch update files that are now missing.
        // Stamp MissingSince=now for the grace-period cleanup downstream.
        if (filesToMarkMissing.Count > 0)
        {
            await db.EventFiles
                .Where(ef => filesToMarkMissing.Contains(ef.Id))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(ef => ef.Exists, false)
                    .SetProperty(ef => ef.MissingSince, (DateTime?)now)
                    .SetProperty(ef => ef.LastVerified, now),
                    cancellationToken);
        }

        // Batch update files that are now found.
        // Clear MissingSince so the grace-period clock resets if the file
        // ever goes missing again, and clear the unmonitored-part flag so a
        // later deletion unmonitors the part again.
        if (filesToMarkFound.Count > 0)
        {
            await db.EventFiles
                .Where(ef => filesToMarkFound.Contains(ef.Id))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(ef => ef.Exists, true)
                    .SetProperty(ef => ef.MissingSince, (DateTime?)null)
                    .SetProperty(ef => ef.PartUnmonitoredByScan, false)
                    .SetProperty(ef => ef.LastVerified, now),
                    cancellationToken);
        }

        // Other paths marked files missing without a time before they stamped
        // one. Start their grace-period clock now, so the API can report it.
        // A row under an unreachable root waits, because its state is unknown.
        var unstampedIds = eventFilesToCheck
            .Where(f => !f.Exists && f.MissingSince == null && !IsUnderUnreachableRoot(f.FilePath))
            .Select(f => f.Id)
            .Except(filesToMarkFound)
            .ToList();
        if (unstampedIds.Count > 0)
        {
            await db.EventFiles
                .Where(ef => unstampedIds.Contains(ef.Id) && !ef.Exists && ef.MissingSince == null)
                .ExecuteUpdateAsync(s => s.SetProperty(ef => ef.MissingSince, (DateTime?)now), cancellationToken);
        }

        // Update LastVerified for all existing files (that weren't changed
        // and weren't skipped due to unreachable root)
        var processedIds = new HashSet<int>(filesToMarkMissing.Concat(filesToMarkFound));
        var skippedIds = new HashSet<int>(eventFilesToCheck
            .Where(f => IsUnderUnreachableRoot(f.FilePath))
            .Select(f => f.Id));
        var unchangedFileIds = eventFilesToCheck
            .Where(f => !processedIds.Contains(f.Id) && !skippedIds.Contains(f.Id))
            .Select(f => f.Id)
            .ToList();

        if (unchangedFileIds.Count > 0)
        {
            await db.EventFiles
                .Where(ef => unchangedFileIds.Contains(ef.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(ef => ef.LastVerified, now), cancellationToken);
        }

        // Files from older imports have no codec or language values. The
        // backfill probes them one at a time in the background, so this scan
        // does not wait for the probes.
        var mediaInfoBackfill = _serviceProvider.GetService<MediaInfoBackfillService>();
        if (mediaInfoBackfill != null)
        {
            try
            {
                await mediaInfoBackfill.RequestMissingAsync(db, cancellationToken, IsUnderUnreachableRoot);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "[Disk Scan] Could not queue files for the codec and language probe");
            }
        }

        // Grace-period hard-delete. Rows that have been continuously missing
        // for longer than Config.EventFileMissingDeleteAfterDays get pruned.
        // 0 = never auto-delete. The grace period covers backup-restore and
        // transient unreachability while still letting genuine user
        // deletions clean themselves up over time.
        var graceDays = config.EventFileMissingDeleteAfterDays;

        // A record under an unreachable root folder stays. Its share can
        // come back with the file. So do the records of a root folder
        // where more than half of the records are missing.
        var pruneHeld = graceDays > 0
            ? await MassPruneRootsAsync(db, rootPaths, cancellationToken)
            : new Dictionary<string, (int Missing, int Total)>();
        bool IsHeld(string? path) => IsUnderUnreachableRoot(path)
            || (RootFolderReachability.RootOf(path, rootPaths) is string root && pruneHeld.ContainsKey(root));

        if (graceDays > 0)
        {
            var cutoff = now.AddDays(-graceDays);
            // A root that lets go warns again when a later hold starts.
            foreach (var released in _heldRootWarned.Keys.Where(root => !pruneHeld.ContainsKey(root)).ToList())
                _heldRootWarned.Remove(released);
            var stale = await db.EventFiles.AsNoTracking()
                .Where(ef => !ef.Exists && ef.MissingSince != null && ef.MissingSince <= cutoff)
                .Select(ef => new { ef.Id, ef.FilePath })
                .ToListAsync(cancellationToken);
            foreach (var kept in stale
                .Where(ef => !IsUnderUnreachableRoot(ef.FilePath))
                .GroupBy(ef => RootFolderReachability.RootOf(ef.FilePath, rootPaths))
                .Where(g => g.Key != null && pruneHeld.ContainsKey(g.Key)))
            {
                var counts = pruneHeld[kept.Key!];
                _logger.Log(WarnToday(kept.Key!, now) ? LogLevel.Warning : LogLevel.Debug,
                    "[Disk Scan] {Missing} of {Total} file records under root folder {Root} are missing, and {Due} of them are past the grace period. Keeping them, because a share that is down looks the same.",
                    counts.Missing, counts.Total, kept.Key, kept.Count());
            }
            var staleIds = stale.Where(ef => !IsHeld(ef.FilePath)).Select(ef => ef.Id).ToList();
            if (staleIds.Count < stale.Count)
            {
                _logger.LogInformation(
                    "[Disk Scan] Kept {Count} EventFile rows past the grace period, because their root folder is unreachable or more than half of its records are missing",
                    stale.Count - staleIds.Count);
            }
            var staleRemoved = staleIds.Count == 0 ? 0 : await db.EventFiles
                .Where(ef => staleIds.Contains(ef.Id))
                .ExecuteDeleteAsync(cancellationToken);

            if (staleRemoved > 0)
            {
                _logger.LogInformation(
                    "[Disk Scan] Pruned {Count} EventFile rows missing for more than {Days} days",
                    staleRemoved, graceDays);
            }

            // Apply the same cutoff to the Event-level Quality/FilePath/FileSize
            // wipe. An Event with HasFile=false and ALL of its EventFiles either
            // gone or still missing past the cutoff is genuinely deleted; we
            // can clear the legacy direct fields without losing recoverable
            // metadata. Done as a single SQL statement so we don't load the
            // whole Events table into memory.
            var eventsWithLingeringPath = (await db.Events
                .Where(e => !e.HasFile && e.FilePath != null && !e.Files.Any(f => f.Exists || (f.MissingSince != null && f.MissingSince > cutoff)))
                .Select(e => new { e.Id, e.FilePath, FilePaths = e.Files.Select(f => f.FilePath).ToList() })
                .ToListAsync(cancellationToken))
                .Where(e => !IsHeld(e.FilePath) && !e.FilePaths.Any(IsHeld))
                .Select(e => e.Id)
                .ToList();
            if (eventsWithLingeringPath.Count > 0)
            {
                await db.Events
                    .Where(e => eventsWithLingeringPath.Contains(e.Id))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(e => e.FilePath, (string?)null)
                        .SetProperty(e => e.FileSize, (long?)null)
                        .SetProperty(e => e.Quality, (string?)null),
                        cancellationToken);
                _logger.LogInformation(
                    "[Disk Scan] Cleared legacy file fields on {Count} events whose files are past the grace period",
                    eventsWithLingeringPath.Count);
            }
        }

        try
        {
            var rows = await LoadEventFileRowsAsync(db, cancellationToken);
            var pruned = await PruneRedundantMissingRowsAsync(db, rows, IsHeld, cancellationToken);
            if (pruned > 0)
                _logger.LogInformation(
                    "[Disk Scan] Removed {Count} missing file record(s) whose part another file on disk now holds",
                    pruned);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[Disk Scan] Redundant missing row prune failed; continuing with normal scan");
        }

        // Keep both rows until the files are reconciled. Dropping one row leaves its video untracked.
        var duplicateFiles = await db.EventFiles
            .Where(ef => ef.Exists)
            .GroupBy(ef => new { ef.EventId, ef.PartNumber })
            .Where(g => g.Count() > 1)
            .Select(g => new { g.Key.EventId, g.Key.PartNumber, Count = g.Count() })
            .ToListAsync(cancellationToken);

        foreach (var duplicate in duplicateFiles)
        {
            _logger.LogWarning("[Disk Scan] Event {EventId} has {Count} tracked files for part {Part}",
                duplicate.EventId, duplicate.Count, duplicate.PartNumber?.ToString() ?? "full event");
        }

        // Keep event completeness aligned with the parts still on disk.
        var newlyMissingFileIds = filesToMarkMissing.ToHashSet();
        var eventsLosingFiles = eventFilesToCheck
            .Where(f => newlyMissingFileIds.Contains(f.Id))
            .Select(f => f.EventId)
            .ToHashSet();
        // Every part file gone now is lost, except a part the scan already
        // unmonitored. The flag keeps a manual re-monitor alive: the scan
        // skips the flagged row, so the part the user re-monitored stays
        // monitored. A deletion recorded while Unmonitor Deleted Events was
        // off carries no flag, so turning the setting on unmonitors it.
        // eventFilesToCheck holds pre-scan states, so "gone now" is a row
        // that flipped this scan or was already missing and was not found.
        var foundIds = filesToMarkFound.ToHashSet();
        var partsLostByEvent = eventFilesToCheck
            .Where(f => f.PartNumber > 0
                && !f.PartUnmonitoredByScan
                && !IsUnderUnreachableRoot(f.FilePath)
                && (newlyMissingFileIds.Contains(f.Id)
                    || (!f.Exists && !foundIds.Contains(f.Id))))
            .GroupBy(f => f.EventId)
            .ToDictionary(g => g.Key, g => g.Select(f => (f.Id, f.PartNumber, f.PartName)).ToList());
        await UpdateEventFileStatusAsync(db, config, eventsLosingFiles, partsLostByEvent, cancellationToken);

        // Files that went missing can change which files stay hidden. A "Full
        // Event" event that lost its whole file shows its part files again.
        try
        {
            db.ChangeTracker.Clear();
            await FileParking.ReconcileLibraryAsync(db, config.EnableMultiPartEpisodes,
                scope.ServiceProvider.GetService<NotificationService>(), _logger, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Disk Scan] Parked file reconcile failed");
        }

        _logger.LogInformation("[Disk Scan] Complete. Verified: {Verified}, Missing: {Missing}, Found: {Found}",
            totalVerified, totalMissing, totalFound);

        // Discover new untracked files in root folders
        await DiscoverNewFilesAsync(db, config.RecycleBin, cancellationToken);

        // Remove stale disk-discovered PendingImport rows whose source file is gone
        await CleanupStalePendingImportsAsync(db, config, cancellationToken);
    }

    /// <summary>
    /// One EventFiles row as the prune step sees it.
    /// </summary>
    internal sealed record EventFileRow(int Id, int EventId, string FilePath, bool Exists, int? PartNumber, string? PartName);

    /// <summary>
    /// Loads the rows the prune step decides with, one per EventFiles record.
    /// </summary>
    internal static async Task<List<EventFileRow>> LoadEventFileRowsAsync(
        SportarrDbContext db, CancellationToken cancellationToken) =>
        (await db.EventFiles.AsNoTracking()
            .Select(ef => new { ef.Id, ef.EventId, ef.FilePath, ef.Exists, ef.PartNumber, ef.PartName })
            .ToListAsync(cancellationToken))
        .Select(r => new EventFileRow(r.Id, r.EventId, r.FilePath, r.Exists, r.PartNumber, r.PartName))
        .ToList();

    /// <summary>
    /// Remove missing file records whose part a present record already holds.
    /// A file on disk fills the part, so the missing record only records a
    /// replaced file. A record under a held root stays, because its share can
    /// come back with the file. The caller passes the rows it vouches for:
    /// a present row whose file the disk has not confirmed stays out, because
    /// a stored Exists flag can be stale between scans.
    /// </summary>
    internal static async Task<int> PruneRedundantMissingRowsAsync(
        SportarrDbContext db, IReadOnlyList<EventFileRow> rows,
        Func<string?, bool> isHeld, CancellationToken cancellationToken)
    {
        var presentParts = new HashSet<(int EventId, string Key)>();
        foreach (var row in rows.Where(r => r.Exists))
            presentParts.Add((row.EventId, PartKeyOf(row.PartNumber, row.PartName)));

        var redundantIds = rows
            .Where(r => !r.Exists && presentParts.Contains((r.EventId, PartKeyOf(r.PartNumber, r.PartName))))
            .Where(r => !isHeld(r.FilePath))
            .Select(r => r.Id)
            .ToList();
        if (redundantIds.Count == 0)
            return 0;

        var doomed = await db.EventFiles
            .Where(ef => redundantIds.Contains(ef.Id))
            .ToListAsync(cancellationToken);
        db.EventFiles.RemoveRange(doomed);
        return await db.SaveChangesAsync(cancellationToken);
    }

    private static string PartKeyOf(int? partNumber, string? partName) =>
        (partNumber is null or 0) && EventPartDetector.IsFullEvent(partName)
            ? "whole"
            : partNumber is int number
                ? $"n:{number}"
                : $"name:{(partName ?? string.Empty).ToLowerInvariant()}";

    /// <summary>
    /// Remove disk-discovered PendingImport rows (DownloadClientId == null - found by
    /// this service, FileWatcherService, or a manual league scan, not reported by a
    /// tracked download client) whose source file no longer exists. Without this,
    /// a download client configured to remove completed/failed downloads after
    /// processing (e.g. SABnzbd) deletes the file out from under an unmatched
    /// "No match found" row, which then has nothing left to import and piles up in
    /// the Activity page forever (issue #129) - clicking Refresh re-fetches the same
    /// stale rows since nothing re-checks the file's existence.
    ///
    /// Client-tracked rows (DownloadClientId set) are already reconciled against the
    /// client's live queue/history by EnhancedDownloadMonitorService and are excluded
    /// here. Uses the same grace-period + parent-directory-reachability guard as the
    /// EventFile missing-file handling above: a download directory that's temporarily
    /// unmounted must not be mistaken for "the file was deleted".
    /// </summary>
    private async Task CleanupStalePendingImportsAsync(SportarrDbContext db, Config config, CancellationToken cancellationToken)
    {
        if (config.EventFileMissingDeleteAfterDays <= 0)
            return; // 0 = never auto-delete, same convention as the EventFile grace period

        var graceCutoff = DateTime.UtcNow.AddDays(-config.EventFileMissingDeleteAfterDays);

        var candidates = await db.PendingImports
            .Where(p => p.DownloadClientId == null
                && p.Status == PendingImportStatus.Pending
                && p.Detected < graceCutoff)
            .ToListAsync(cancellationToken);

        if (candidates.Count == 0)
            return;

        var removed = 0;
        var staleChoices = new List<PendingImport>();
        foreach (var pending in candidates)
        {
            if (File.Exists(pending.FilePath))
                continue;

            var parentDir = Path.GetDirectoryName(pending.FilePath);
            if (string.IsNullOrEmpty(parentDir) || !Directory.Exists(parentDir))
                continue; // Containing directory is gone too - the mount may just be down, not the file itself

            if (pending.DownloadId.StartsWith("dvr-", StringComparison.Ordinal))
            {
                staleChoices.Add(pending);
                continue;
            }

            _logger.LogInformation(
                "[Disk Scan] Removing stale PendingImport {Id} ({Title}) - source file has been missing for over {Days} days: {Path}",
                pending.Id, pending.Title, config.EventFileMissingDeleteAfterDays, pending.FilePath);
            db.PendingImports.Remove(pending);
            removed++;
        }

        if (removed > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("[Disk Scan] Removed {Count} stale pending import(s)", removed);
        }

        if (staleChoices.Count > 0)
            await RemoveStaleChoicesAsync(db, staleChoices, config.EventFileMissingDeleteAfterDays, cancellationToken);
    }

    /// <summary>
    /// Remove recording choice rows whose recording file is gone. Recording
    /// retention, the accept endpoint and a Library Import resolve the same
    /// rows under the recording choice gate, so this step takes it too. The
    /// disk scan never holds the gate when it calls this.
    /// </summary>
    private async Task RemoveStaleChoicesAsync(SportarrDbContext db, IReadOnlyList<PendingImport> choices, int days,
        CancellationToken cancellationToken)
    {
        await DvrIndexerChoice.EnterGateAsync(cancellationToken);
        try
        {
            var removed = 0;
            foreach (var choice in choices)
            {
                // Another step can resolve the row while this one waits for the gate.
                var status = await db.PendingImports.AsNoTracking()
                    .Where(p => p.Id == choice.Id)
                    .Select(p => (PendingImportStatus?)p.Status)
                    .FirstOrDefaultAsync(cancellationToken);
                if (status != PendingImportStatus.Pending || DvrIndexerChoice.IsImporting(choice.Id))
                    continue;
                _logger.LogInformation(
                    "[Disk Scan] Removing stale recording choice {Id} ({Title}) - recording file has been missing for over {Days} days: {Path}",
                    choice.Id, choice.Title, days, choice.FilePath);
                db.PendingImports.Remove(choice);
                removed++;
            }
            if (removed > 0)
                await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            DvrIndexerChoice.Gate.Release();
        }
    }

    /// <summary>
    /// Update Event.HasFile from the monitored parts that exist.
    /// </summary>
    private async Task UpdateEventFileStatusAsync(
        SportarrDbContext db, Config config, IReadOnlySet<int> eventsLosingFiles,
        IReadOnlyDictionary<int, List<(int Id, int? PartNumber, string? PartName)>> partsLostByEvent,
        CancellationToken cancellationToken)
    {
        var eventIds = await db.EventFiles
            .AsNoTracking()
            .Select(f => f.EventId)
            .Distinct()
            .ToListAsync(cancellationToken);
        if (eventIds.Count == 0) return;

        var existingFiles = await db.EventFiles
            .AsNoTracking()
            .Where(f => f.Exists && !f.IsParked)
            .Select(f => new { f.EventId, f.PartNumber, f.FilePath, f.Size, f.Quality })
            .ToListAsync(cancellationToken);
        // Loaded after the scan's batch missing/found updates, so a file
        // linked during this scan counts as present.
        var filesByEvent = existingFiles.GroupBy(f => f.EventId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var presentPartsByEvent = filesByEvent.ToDictionary(
            g => g.Key, g => g.Value.Select(f => f.PartNumber).ToList());

        // Runs before the event projection loads, so the completeness check
        // below sees the narrowed MonitoredParts value.
        await UnmonitorDeletedPartsAsync(db, config, partsLostByEvent, presentPartsByEvent, cancellationToken);

        var events = await db.Events
            .AsNoTracking()
            .Where(e => eventIds.Contains(e.Id))
            .Select(e => new
            {
                e.Id, e.Title, e.Sport, e.MonitoredParts, e.HasFile,
                LeagueName = e.League != null ? e.League.Name : null,
                LeagueMonitoredParts = e.League != null ? e.League.MonitoredParts : null
            })
            .ToListAsync(cancellationToken);

        var eventsToMarkIncomplete = new List<int>();
        var eventsWithNoFiles = new List<int>();
        var eventsToRestore = new List<(int Id, string FilePath, long Size, string Quality)>();
        var updatedCount = 0;

        foreach (var evt in events)
        {
            filesByEvent.TryGetValue(evt.Id, out var files);
            var presentParts = files?.Select(f => f.PartNumber).ToList() ?? new List<int?>();
            var complete = EventPartDetector.AreAllMonitoredPartsPresent(
                evt.Sport, evt.Title, evt.LeagueName, evt.MonitoredParts,
                evt.LeagueMonitoredParts, presentParts, config.EnableMultiPartEpisodes);
            if (files is null && (evt.HasFile || eventsLosingFiles.Contains(evt.Id)))
                eventsWithNoFiles.Add(evt.Id);

            if (complete != evt.HasFile)
            {
                if (!complete)
                {
                    eventsToMarkIncomplete.Add(evt.Id);
                    if (files is null)
                    {
                        _logger.LogWarning("Event {EventTitle} marked as missing - all files deleted", evt.Title);
                    }
                }
                else if (files is { Count: > 0 })
                {
                    var first = files[0];
                    eventsToRestore.Add((evt.Id, first.FilePath, first.Size, first.Quality ?? ""));
                    _logger.LogDebug("Event {EventTitle} file restored: {Path}", evt.Title, first.FilePath);
                }

                updatedCount++;
            }
        }

        // Batch update events marked as missing. Only flips HasFile=false;
        // FilePath / FileSize / Quality stay (see earlier comment in the
        // direct-path-check branch above for the rationale — temporarily
        // unreachable paths must not destroy user data).
        if (eventsToMarkIncomplete.Count > 0)
        {
            await db.Events
                .Where(e => eventsToMarkIncomplete.Contains(e.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.HasFile, false),
                    cancellationToken);
        }

        // A partial event can already have HasFile=false when its last file
        // disappears. Use the file transition to unmonitor it in that case.
        if (eventsWithNoFiles.Count > 0)
        {
            var mediaSettings = await db.MediaManagementSettings.AsNoTracking()
                .FirstOrDefaultAsync(cancellationToken);
            if (mediaSettings?.UnmonitorDeletedEvents == true)
            {
                var unmonitored = await db.Events
                    .Where(e => eventsWithNoFiles.Contains(e.Id) && e.Monitored)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.Monitored, false),
                        cancellationToken);
                if (unmonitored > 0)
                {
                    _logger.LogInformation(
                        "[Disk Scan] Unmonitored {Count} event(s) whose files were deleted from disk (Unmonitor Deleted Events is enabled)",
                        unmonitored);
                }
            }
        }

        // For restored events, we need individual updates since each has different file info
        foreach (var restore in eventsToRestore)
        {
            await db.Events
                .Where(e => e.Id == restore.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.HasFile, true)
                    .SetProperty(e => e.FilePath, restore.FilePath)
                    .SetProperty(e => e.FileSize, restore.Size)
                    .SetProperty(e => e.Quality, restore.Quality),
                    cancellationToken);
        }

        if (updatedCount > 0)
        {
            _logger.LogInformation("Updated HasFile status for {Count} events", updatedCount);
        }
    }

    /// <summary>
    /// Unmonitor the parts of an event whose files are gone from disk,
    /// when Unmonitor Deleted Events is on. Only the parts whose files
    /// are gone lose monitoring; the event's other parts keep their
    /// state. An event with no present file is skipped: the caller
    /// unmonitors it whole and logs the event-level line. A part whose
    /// file is present again stays monitored, and a part the scan already
    /// unmonitored keeps the monitoring the user gave it afterwards.
    /// </summary>
    private async Task UnmonitorDeletedPartsAsync(
        SportarrDbContext db, Config config,
        IReadOnlyDictionary<int, List<(int Id, int? PartNumber, string? PartName)>> partsLostByEvent,
        IReadOnlyDictionary<int, List<int?>> presentPartsByEvent,
        CancellationToken cancellationToken)
    {
        if (partsLostByEvent.Count == 0) return;

        var mediaSettings = await db.MediaManagementSettings.AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);
        if (mediaSettings?.UnmonitorDeletedEvents != true) return;

        var lostEventIds = partsLostByEvent.Keys.ToList();
        var events = await db.Events
            .Include(e => e.League)
            .Where(e => lostEventIds.Contains(e.Id))
            .ToListAsync(cancellationToken);

        var changed = false;
        foreach (var evt in events)
        {
            if (!evt.Monitored) continue;
            var league = evt.League;
            if (!EventPartDetector.UsesParts(config.EnableMultiPartEpisodes, evt.MonitoredParts, league?.MonitoredParts)) continue;

            // An event with no present file at all is left to the caller's
            // event-level unmonitor, which logs the "Unmonitored N event(s)"
            // line. The part path handles partial losses only.
            if (!presentPartsByEvent.TryGetValue(evt.Id, out var presentParts)) continue;

            // A re-added file can be linked while the scan runs, so re-check
            // each lost part against the records present now. A whole-event
            // record covers every part.
            var lost = partsLostByEvent[evt.Id]
                .Where(p => !presentParts.Contains(p.PartNumber)
                    && !presentParts.Contains(null) && !presentParts.Contains(0))
                .ToList();
            if (lost.Count == 0) continue;

            var definitions = EventPartDetector.GetSegmentDefinitions(evt.Sport, evt.Title, league?.Name);
            var lostParts = new List<(int Id, string Name)>();
            foreach (var part in lost)
            {
                var name = string.IsNullOrWhiteSpace(part.PartName)
                    ? definitions.FirstOrDefault(d => d.PartNumber == part.PartNumber)?.Name
                    : part.PartName;
                if (!string.IsNullOrWhiteSpace(name))
                    lostParts.Add((part.Id, name!));
            }
            if (lostParts.Count == 0) continue;

            var lostNames = lostParts.Select(p => p.Name).ToList();

            // A blank parts value means no part filter, so it falls back to
            // the league value and then to every segment definition.
            var effective = string.IsNullOrWhiteSpace(evt.MonitoredParts)
                ? league?.MonitoredParts
                : evt.MonitoredParts;
            var currentNames = string.IsNullOrWhiteSpace(effective)
                ? definitions.Where(d => d.PartNumber > 0).Select(d => d.Name).ToList()
                : effective.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

            var removed = currentNames
                .Where(n => lostNames.Any(l => EventPartDetector.PartNamesMatch(l, n)))
                .ToList();
            if (removed.Count == 0) continue;

            var removedLookup = removed.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var remaining = currentNames.Where(n => !removedLookup.Contains(n)).ToList();

            if (remaining.Count > 0)
            {
                var change = EventPartDetector.ChangeMonitoredParts(
                    evt.MonitoredParts, evt.PartsBeforeFullEvent, string.Join(",", remaining));
                evt.MonitoredParts = change.MonitoredParts;
                evt.PartsBeforeFullEvent = change.PartsBeforeFullEvent;
            }
            else
            {
                // The search reads an empty parts value as "no part filter",
                // so the last monitored part is never written back empty.
                evt.Monitored = false;
            }

            // Flag the removed parts' rows. Later scans skip them, so a
            // manual re-monitor of a part survives the next scan.
            var flaggedRowIds = lostParts
                .Where(p => removed.Any(n => EventPartDetector.PartNamesMatch(p.Name, n)))
                .Select(p => p.Id)
                .ToList();
            if (flaggedRowIds.Count > 0)
            {
                await db.EventFiles
                    .Where(ef => flaggedRowIds.Contains(ef.Id))
                    .ExecuteUpdateAsync(s => s.SetProperty(ef => ef.PartUnmonitoredByScan, true),
                        cancellationToken);
            }

            _logger.LogInformation(
                "[Disk Scan] Unmonitored part(s) {Parts} of '{Title}' whose files were deleted from disk (Unmonitor Deleted Events is enabled)",
                string.Join(", ", removed), evt.Title);
            changed = true;
        }

        if (!changed) return;
        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();
    }

    /// <summary>
    /// Discover new untracked video files in root folders and create PendingImport records.
    /// Files are shown in the Activity page for user review before being linked to events.
    /// </summary>
    private async Task DiscoverNewFilesAsync(SportarrDbContext db, string? recycleBin, CancellationToken cancellationToken)
    {
        // Root folders live in the RootFolders table (the UI's source of truth).
        var rootFolders = await db.RootFolders.ToListAsync(cancellationToken);
        if (rootFolders.Count == 0)
        {
            _logger.LogWarning("[Disk Scan] No root folders configured — skipping file discovery. Configure root folders in Settings > Media Management.");
            return;
        }

        // Build set of all tracked file paths
        var trackedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var eventPaths = await db.Events
            .AsNoTracking()
            .Where(e => !string.IsNullOrEmpty(e.FilePath))
            .Select(e => e.FilePath!)
            .ToListAsync(cancellationToken);
        foreach (var p in eventPaths) trackedPaths.Add(p);

        var eventFilePaths = await db.EventFiles
            .AsNoTracking()
            .Select(ef => ef.FilePath)
            .ToListAsync(cancellationToken);
        foreach (var p in eventFilePaths) trackedPaths.Add(p);

        // Exclude paths the user is currently being asked about (open PendingImport
        // rows) so we don't re-add a duplicate row each scan while it's awaiting
        // resolution.
        var pendingRecords = await db.PendingImports
            .Select(pi => new { pi.FilePath, pi.Status }).ToListAsync(cancellationToken);
        var pendingPaths = pendingRecords.Where(p => p.Status != PendingImportStatus.Ignored)
            .Select(p => p.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ignoredPaths = pendingRecords.Where(p => p.Status == PendingImportStatus.Ignored)
            .Select(p => DownloadPathSafety.Normalize(p.FilePath)).OfType<string>().ToHashSet(DownloadPathSafety.Comparer);
        // Keep a row at 100 or above. 101 is the user's pick
        // (FileMatchSuggestionCollector.UserChoiceConfidence), and 100 is an
        // exact match. A new guess must replace neither.
        var refreshablePendingByPath = (await db.PendingImports
                .Where(pi => pi.DownloadClientId == null && pi.Status == PendingImportStatus.Pending &&
                    pi.SuggestionConfidence < 100)
                .ToListAsync(cancellationToken))
            .ToLookup(pi => pi.FilePath, StringComparer.OrdinalIgnoreCase);

        // Exclude paths the user has blocklisted. When a user rejects a
        // disk-discovered import via /api/pending-imports/{id}/remove-from-client
        // or /reject, the row is hard-deleted and a Blocklist entry is written
        // with FilePath set. Without honoring it here the next scan would just
        // re-discover the same file and recreate the PendingImport, producing
        // an infinite loop where Remove never sticks.
        var blocklistedPaths = new HashSet<string>(
            await db.Blocklist
                .Where(b => b.FilePath != null)
                .Select(b => b.FilePath!)
                .ToListAsync(cancellationToken),
            StringComparer.OrdinalIgnoreCase);

        // A recording in flight writes its file for the length of the
        // broadcast. Offering it for import while the recorder still holds it
        // imports a part-written file. The DVR imports its own recording when
        // it finishes, so the scan passes over an active one.
        var activeRecordingPaths = new HashSet<string>(
            await db.DvrRecordings
                .Where(r => r.OutputPath != null &&
                            (r.Status == DvrRecordingStatus.Recording ||
                             r.Status == DvrRecordingStatus.Scheduled))
                .Select(r => r.OutputPath!)
                .ToListAsync(cancellationToken),
            StringComparer.OrdinalIgnoreCase);

        var videoExtensions = new HashSet<string>(SupportedExtensions.Video, StringComparer.OrdinalIgnoreCase);
        var discoveredCount = 0;
        var refreshedCount = 0;
        var tokenEventCache = new Dictionary<string, int?>(StringComparer.Ordinal);

        async Task<int?> UniqueTokenEventIdAsync(string tokenId)
        {
            if (tokenEventCache.TryGetValue(tokenId, out var cachedId)) return cachedId;
            var eventIds = await db.Events.AsNoTracking()
                .Where(e => e.ExternalId == tokenId)
                .Select(e => e.Id)
                .Take(2)
                .ToListAsync(cancellationToken);
            var eventId = eventIds.Count == 1 ? eventIds[0] : (int?)null;
            tokenEventCache[tokenId] = eventId;
            return eventId;
        }

        foreach (var rootFolder in rootFolders)
        {
            if (cancellationToken.IsCancellationRequested) break;

            if (!Directory.Exists(rootFolder.Path))
            {
                _logger.LogDebug("[Disk Scan] Root folder not accessible: {Path}", rootFolder.Path);
                continue;
            }

            try
            {
                // A parked file without a row would stay hidden for good. Put it
                // back in view first, so this scan offers it for import.
                await FileParking.ReturnUntrackedParkedFilesAsync(db, rootFolder.Path, trackedPaths, videoExtensions,
                    _logger, cancellationToken);

                var files = Directory.EnumerateFiles(rootFolder.Path, "*.*", SearchOption.AllDirectories)
                    .Where(f => videoExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()));
                // Skip recycle bin, dot folders, and system folders so recycled/system copies
                // are never re-discovered as new files (the source of the "47 files vs 21" inflation).
                files = LibraryPathFilter.FilterExcluded(files, recycleBin);
                // Skip release sample clips so a stray preview is never suggested
                // as a pending import for a real event.
                files = SampleFileFilter.FilterSamples(files, rootFolder.Path);

                foreach (var filePath in files)
                {
                    if (cancellationToken.IsCancellationRequested) break;

                    // Skip if already tracked, already pending, or blocklisted
                    if (trackedPaths.Contains(filePath) ||
                        blocklistedPaths.Contains(filePath) || activeRecordingPaths.Contains(filePath))
                        continue;

                    if (ignoredPaths.Count > 0 && DownloadPathSafety.FileAndAncestors(filePath).Any(ignoredPaths.Contains)) continue;

                    if (pendingPaths.Contains(filePath))
                    {
                        var pendingRows = refreshablePendingByPath[filePath].ToList();
                        if (pendingRows.Count > 0)
                        {
                            var tokenIds = SportarrIdToken.ExtractEventIds(Path.GetFileNameWithoutExtension(filePath));
                            if (tokenIds.Count > 0)
                            {
                                var tokenEventId = tokenIds.Count == 1
                                    ? await UniqueTokenEventIdAsync(tokenIds[0])
                                    : null;
                                foreach (var pending in pendingRows)
                                {
                                    var confidence = tokenEventId.HasValue ? 100 : 0;
                                    if (pending.SuggestedEventId == tokenEventId &&
                                        pending.SuggestionConfidence == confidence) continue;
                                    FileMatchSuggestionCollector.ApplyAutomaticSuggestion(pending, tokenEventId, confidence);
                                    refreshedCount++;
                                }
                            }
                        }
                        continue;
                    }

                    try
                    {
                        var fileInfo = new FileInfo(filePath);
                        var filename = Path.GetFileNameWithoutExtension(filePath);

                        // Try simple event matching by searching DB for title similarity
                        int? suggestedEventId = null;
                        int confidence = 0;

                        // Clean filename for matching
                        var cleanTitle = System.Text.RegularExpressions.Regex.Replace(filename,
                            @"[\.\-_](1080p|720p|2160p|4K|WEB-DL|WEBRip|BluRay|HDTV|x264|x265|HEVC|AAC|DDP?\d?\.\d).*$",
                            "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        cleanTitle = cleanTitle.Replace('.', ' ').Replace('_', ' ').Replace('-', ' ').Trim();

                        var tokenIds = SportarrIdToken.ExtractEventIds(filename);
                        if (tokenIds.Count == 1)
                        {
                            var tokenEventId = await UniqueTokenEventIdAsync(tokenIds[0]);
                            if (tokenEventId.HasValue)
                            {
                                suggestedEventId = tokenEventId;
                                confidence = 100;
                            }
                        }

                        if (tokenIds.Count == 0 && !string.IsNullOrEmpty(cleanTitle) && cleanTitle.Length > 3)
                        {
                            var pattern = $"%{cleanTitle}%";
                            var matchedEvents = await db.Events
                                .AsNoTracking()
                                .Where(e => EF.Functions.Like(e.Title, pattern) ||
                                           e.Title != null && cleanTitle.Contains(e.Title))
                                .Select(e => new { e.Id, e.HasFile })
                                .Take(2)
                                .ToListAsync(cancellationToken);

                            if (matchedEvents.Count == 1 && !matchedEvents[0].HasFile)
                            {
                                suggestedEventId = matchedEvents[0].Id;
                                confidence = 50;
                            }
                        }

                        // Detect quality from filename
                        string? quality = null;
                        if (filename.Contains("2160p", StringComparison.OrdinalIgnoreCase) || filename.Contains("4K", StringComparison.OrdinalIgnoreCase))
                            quality = "2160p";
                        else if (filename.Contains("1080p", StringComparison.OrdinalIgnoreCase))
                            quality = "1080p";
                        else if (filename.Contains("720p", StringComparison.OrdinalIgnoreCase))
                            quality = "720p";
                        else if (filename.Contains("480p", StringComparison.OrdinalIgnoreCase))
                            quality = "480p";

                        var pendingImport = new PendingImport
                        {
                            DownloadClientId = null, // Sentinel: disk-discovered (no download client)
                            DownloadId = $"disk-{Guid.NewGuid():N}",
                            Title = fileInfo.Name,
                            FilePath = filePath,
                            Size = fileInfo.Length,
                            Quality = quality,
                            SuggestedEventId = suggestedEventId,
                            SuggestionConfidence = confidence,
                            Detected = DateTime.UtcNow,
                            Status = PendingImportStatus.Pending
                        };

                        db.PendingImports.Add(pendingImport);
                        pendingPaths.Add(filePath); // Prevent duplicates within this scan
                        discoveredCount++;

                        _logger.LogDebug("[Disk Scan] Discovered untracked file: {Path} (Confidence: {Confidence}%)",
                            filePath, confidence);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "[Disk Scan] Error processing file: {Path}", filePath);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Disk Scan] Error scanning root folder: {Path}", rootFolder.Path);
            }
        }

        if (discoveredCount > 0 || refreshedCount > 0)
        {
            // The walk reads the ignored rows once, at the start. An ignore can
            // finish during the walk. Read the rows again under the lease and
            // drop new rows for those paths before the save.
            var coordinator = _serviceProvider.GetRequiredService<DownloadOwnershipCoordinator>();
            using var processing = await coordinator.EnterAcquisitionAsync(cancellationToken);
            var ignored = await db.PendingImports.AsNoTracking()
                .Where(p => p.Status == PendingImportStatus.Ignored)
                .Select(p => new { p.Id, p.FilePath }).ToListAsync(cancellationToken);
            var ignoredIds = ignored.Select(p => p.Id).ToHashSet();
            ignoredPaths = ignored.Select(p => DownloadPathSafety.Normalize(p.FilePath))
                .OfType<string>().ToHashSet(DownloadPathSafety.Comparer);
            foreach (var entry in db.ChangeTracker.Entries<PendingImport>()
                         .Where(e => e.State is EntityState.Added or EntityState.Modified).ToArray())
            {
                if (!ignoredIds.Contains(entry.Entity.Id) &&
                    !DownloadPathSafety.FileAndAncestors(entry.Entity.FilePath).Any(ignoredPaths.Contains)) continue;
                if (entry.State == EntityState.Added) { entry.State = EntityState.Detached; discoveredCount--; }
                else { entry.State = EntityState.Unchanged; refreshedCount--; }
            }
            await db.SaveChangesAsync(cancellationToken);
        }

        if (refreshedCount > 0)
            _logger.LogInformation("[Disk Scan] Refreshed {Count} pending event suggestions", refreshedCount);

        if (discoveredCount > 0)
        {
            _logger.LogInformation("[Disk Scan] Discovered {Count} new untracked files (available as pending imports in Activity)",
                discoveredCount);

            // One aggregate notification per scan, not one per file - a
            // first scan of a large library can queue hundreds at once.
            try
            {
                using var notifyScope = _serviceProvider.CreateScope();
                var notificationService = notifyScope.ServiceProvider.GetRequiredService<NotificationService>();
                await notificationService.SendNotificationAsync(
                    NotificationTrigger.OnManualInteractionRequired,
                    $"{discoveredCount} file(s) awaiting manual import",
                    "Untracked files were discovered on disk and queued for review under Activity.",
                    new NotificationEventData { PendingCount = discoveredCount });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Disk Scan] Failed to send pending-import notification");
            }
        }
    }
}

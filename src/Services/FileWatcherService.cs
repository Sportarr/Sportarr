using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Sportarr.Api.Data;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;
using Sportarr.Api.Services.Import;

namespace Sportarr.Api.Services;

/// <summary>
/// Background service that monitors root folders for file changes using FileSystemWatcher.
/// Detects new, renamed, and deleted video files in real-time.
/// New/renamed files create PendingImport records for user review.
/// Deleted files update event tracking status.
/// </summary>
public class FileWatcherService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<FileWatcherService> _logger;
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<string, System.Threading.Timer> _debounceTimers = new();

    // Root and watch folders that have no working watcher. While one is
    // missing, the refresh runs sooner, so a folder that comes back is
    // watched again soon. The retries back off while it stays missing.
    private int _unwatchedFolders;
    private int _retryStep;
    private static readonly TimeSpan[] RetryDelays =
    {
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30),
    };
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(30);

    // Released by a watcher error, so the refresh loop wakes at once.
    private readonly SemaphoreSlim _wake = new(0, 1);

    // Guards adds to and removes from _watchers against the error handler,
    // which runs on its own thread.
    private readonly object _watchersGate = new();

    // Watchers that the error handler restarts now. The refresh leaves them
    // alone and counts them as working.
    private readonly HashSet<FileSystemWatcher> _restarting = new();

    /// <summary>Runs after a refresh reads the watchers. Tests set it.</summary>
    internal Action? AfterRefreshSnapshot { get; set; }

    /// <summary>Runs when the error handler starts a restart. Tests set it.</summary>
    internal Action? DuringRestart { get; set; }

    // Watch folders that are missing. Each logs one warning until it is back.
    private readonly HashSet<string> _missingWatchFolders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The clock. Tests set it.</summary>
    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>Makes the watcher for a folder. Tests set it.</summary>
    internal Func<string, FileSystemWatcher> WatcherFactory { get; set; } = path => new FileSystemWatcher(path);

    /// <summary>The time between two sweeps of the watch folders.</summary>
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromHours(2);

    private DateTime _lastSweep = DateTime.MinValue;

    // Folders that failed to get a watcher: the failures in a row, and the
    // time of the next try.
    private readonly Dictionary<string, (int Failures, DateTime NextTry)> _failedFolders = new(StringComparer.OrdinalIgnoreCase);

    // Root folders that were empty at the last look. A share that mounts over
    // an empty mount point hides the folder that the watcher sees, so a root
    // folder that gets entries again gets a new watcher. Download watch
    // folders are often empty, so the rule is for root folders only.
    private readonly HashSet<string> _emptyRoots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when the watch folder sweep is due. It runs on elapsed time, so a
    /// quick retry for a missing folder does not delay or repeat it.
    /// </summary>
    internal bool TakeSweepTurn(DateTime now)
    {
        if (now - _lastSweep < SweepInterval) return false;
        _lastSweep = now;
        return true;
    }

    /// <summary>The wait before the next try for a folder that failed to get a watcher.</summary>
    internal static TimeSpan CreateRetryDelay(int failures) => failures switch
    {
        <= 1 => TimeSpan.FromMinutes(5),
        2 => TimeSpan.FromMinutes(15),
        _ => TimeSpan.FromMinutes(30),
    };

    internal int UnwatchedFolders => Volatile.Read(ref _unwatchedFolders);

    /// <summary>
    /// The wait before the next refresh: 30 minutes while every folder is
    /// watched, else 1, 5, 15 and then 30 minutes while a folder stays
    /// without a watcher.
    /// </summary>
    internal TimeSpan NextRefreshDelay => UnwatchedFolders == 0
        ? RefreshInterval
        : RetryDelays[Math.Min(Volatile.Read(ref _retryStep), RetryDelays.Length - 1)];

    /// <summary>
    /// Wait for the next refresh. A watcher error ends the wait early.
    /// Returns true when an error ended it.
    /// </summary>
    internal Task<bool> WaitForNextRefreshAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        _wake.WaitAsync(delay, cancellationToken);

    private void WakeRefresh()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // The loop is already due to wake.
        }
    }
    private readonly HashSet<string> _videoExtensions;
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromSeconds(2);

    // Configured recycle bin path, cached so per-event filtering doesn't hit the DB.
    // Refreshed alongside the watcher list. The dot-folder rule in LibraryPathFilter
    // already catches the default ".Recycle.Bin"; this also covers a non-dotted custom path.
    private volatile string? _recycleBinPath;

    public FileWatcherService(
        IServiceProvider serviceProvider,
        ILogger<FileWatcherService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _videoExtensions = new HashSet<string>(SupportedExtensions.Video, StringComparer.OrdinalIgnoreCase);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("[File Watcher] Service started");

        // Wait for app to initialize
        await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);

        // Guarded because an exception escaping ExecuteAsync stops the whole
        // host by default. A root folder that is missing or unreadable at boot
        // must not take Sportarr down; the refresh in the loop below picks the
        // watchers up once it is back.
        try
        {
            await SetupWatchersAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[File Watcher] Could not set up watchers at startup; will retry on the next refresh");
        }

        // Keep running and periodically refresh watchers (in case root folders change)
        while (!stoppingToken.IsCancellationRequested)
        {
            await WaitForNextRefreshAsync(NextRefreshDelay, stoppingToken);

            // Refresh watchers in case root folders were added/removed. The
            // full sweep behind it exists for events the watchers missed, so
            // it runs every two hours; on every refresh, it re-read whole
            // folder trees twice an hour and the drives underneath never
            // rested.
            try
            {
                await RefreshWatchersAsync(stoppingToken, sweep: TakeSweepTurn(Clock()));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[File Watcher] Error refreshing watchers");
            }
        }
    }

    private async Task SetupWatchersAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
            var config = await scope.ServiceProvider.GetRequiredService<ConfigService>().GetConfigAsync();
            _recycleBinPath = config.RecycleBin;

            var rootFolders = await db.RootFolders.ToListAsync(cancellationToken);
            var watchFolders = ResolveWatchFolders(config, rootFolders.Select(r => r.Path));
            if (rootFolders.Count == 0 && watchFolders.Count == 0)
            {
                _logger.LogInformation("[File Watcher] No root folders or watch folders configured, watching disabled");
                return;
            }

            foreach (var rootFolder in rootFolders)
            {
                if (!Directory.Exists(rootFolder.Path))
                {
                    _logger.LogWarning("[File Watcher] Root folder not accessible: {Path}", rootFolder.Path);
                    continue;
                }

                CreateWatcher(rootFolder.Path, "root folder");
            }

            foreach (var watchFolder in watchFolders)
            {
                CreateWatcher(watchFolder, "watch folder");
            }

            _logger.LogInformation("[File Watcher] Monitoring {Count} folder(s) ({Roots} root, {Watch} watch)",
                _watchers.Count, rootFolders.Count(r => Directory.Exists(r.Path)), watchFolders.Count);
            CountUnwatched(rootFolders.Select(r => r.Path).Concat(watchFolders));

            // Recordings/drops that finished while Sportarr was down produced
            // no watcher events, and no other scan covers folders outside the
            // library roots - sweep watch folders once at startup.
            SweepWatchFolders(watchFolders);
            _lastSweep = Clock();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[File Watcher] Error during setup");
        }
    }

    /// <summary>
    /// Normalize the configured watch folders: drop blanks and missing
    /// directories, and skip any folder already covered by a root-folder
    /// watcher (identical path or nested inside one).
    /// </summary>
    private List<string> ResolveWatchFolders(Config config, IEnumerable<string> rootPaths)
    {
        var roots = rootPaths.ToList();
        var resolved = new List<string>();
        foreach (var raw in config.WatchFolders ?? new List<string>())
        {
            var path = raw?.Trim();
            if (string.IsNullOrEmpty(path))
                continue;
            if (!Directory.Exists(path))
            {
                // One warning when the folder goes missing, then Debug.
                if (_missingWatchFolders.Add(path))
                    _logger.LogWarning("[File Watcher] Watch folder not accessible: {Path}", path);
                else
                    _logger.LogDebug("[File Watcher] Watch folder still not accessible: {Path}", path);
                continue;
            }
            if (_missingWatchFolders.Remove(path))
                _logger.LogInformation("[File Watcher] Watch folder is back: {Path}", path);
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (roots.Any(r => IsSameOrUnder(normalized, r)))
            {
                _logger.LogDebug("[File Watcher] Watch folder {Path} is inside a root folder; already watched", path);
                continue;
            }
            if (!resolved.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            {
                resolved.Add(normalized);
            }
        }
        return resolved;
    }

    private static bool IsSameOrUnder(string path, string parent)
    {
        var normalizedParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        if (string.Equals(path, normalizedParent, StringComparison.OrdinalIgnoreCase))
            return true;
        return path.StartsWith(normalizedParent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(normalizedParent + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private void CountUnwatched(IEnumerable<string> configuredPaths)
    {
        HashSet<string> active;
        lock (_watchersGate)
        {
            active = _watchers.Where(w => w.EnableRaisingEvents || _restarting.Contains(w))
                .Select(w => w.Path)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        var unwatched = configuredPaths
            .Where(path => !string.IsNullOrEmpty(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count(path => !active.Contains(path));
        var before = Interlocked.Exchange(ref _unwatchedFolders, unwatched);
        // A new loss starts the retries over. A folder that stays missing backs off.
        if (unwatched == 0 || unwatched > before)
            Volatile.Write(ref _retryStep, 0);
        else
            Volatile.Write(ref _retryStep, Math.Min(_retryStep + 1, RetryDelays.Length - 1));
    }

    private void CreateWatcher(string path, string kind)
    {
        var now = Clock();
        _failedFolders.TryGetValue(path, out var failed);
        if (failed.Failures > 0 && now < failed.NextTry)
            return;

        FileSystemWatcher? watcher = null;
        try
        {
            watcher = WatcherFactory(path);
            watcher.IncludeSubdirectories = true;
            watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite;
            watcher.Created += OnFileCreated;
            watcher.Renamed += OnFileRenamed;
            watcher.Deleted += OnFileDeleted;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;

            lock (_watchersGate)
            {
                _watchers.Add(watcher);
            }
            if (_failedFolders.Remove(path))
                _logger.LogInformation("[File Watcher] Watching {Kind} again: {Path}", kind, path);
            else
                _logger.LogInformation("[File Watcher] Watching {Kind}: {Path}", kind, path);
            if (kind == "root folder" && IsEmptyFolder(path))
                _emptyRoots.Add(path);
            else
                _emptyRoots.Remove(path);
        }
        catch (Exception ex)
        {
            watcher?.Dispose();
            var failures = failed.Failures + 1;
            var retry = CreateRetryDelay(failures);
            _failedFolders[path] = (failures, now + retry);
            // One error when the folder starts to fail, then Debug, so a
            // permission or inotify limit problem does not log every minute.
            if (failures == 1)
                _logger.LogError(ex, "[File Watcher] Failed to create watcher for: {Path}. Trying again in {Minutes} minutes", path, retry.TotalMinutes);
            else
                _logger.LogDebug(ex, "[File Watcher] Still cannot create a watcher for {Path}. Trying again in {Minutes} minutes", path, retry.TotalMinutes);
        }
    }

    private static bool IsEmptyFolder(string path)
    {
        try
        {
            return !Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Kick off analysis for every untracked video file already sitting in
    /// the watch folders. HandleNewFileAsync is idempotent (tracked/pending
    /// checks plus an in-flight guard) and waits for file stability itself,
    /// so each file is fire-and-forget - a recording still in progress just
    /// parks in the stability wait like it would after a watcher event.
    /// FileSystemWatcher is also unreliable on network mounts, so the
    /// periodic refresh re-sweeps as a polling fallback.
    /// </summary>
    private void SweepWatchFolders(IReadOnlyCollection<string> watchFolders)
    {
        foreach (var folder in watchFolders)
        {
            try
            {
                var candidates = LibraryPathFilter
                    .FilterExcluded(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories), _recycleBinPath)
                    .Where(IsVideoFile)
                    .ToList();
                if (candidates.Count == 0)
                    continue;

                _logger.LogDebug("[File Watcher] Sweeping watch folder {Path}: {Count} video file(s)", folder, candidates.Count);
                foreach (var file in candidates)
                {
                    _ = HandleNewFileAsync(file);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[File Watcher] Failed to sweep watch folder {Path}", folder);
            }
        }
    }

    private async Task RefreshWatchersAsync(CancellationToken cancellationToken, bool sweep = true)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        var config = await scope.ServiceProvider.GetRequiredService<ConfigService>().GetConfigAsync();
        _recycleBinPath = config.RecycleBin;

        var rootPaths = (await db.RootFolders.ToListAsync(cancellationToken)).Select(r => r.Path).ToList();
        var watchFolders = ResolveWatchFolders(config, rootPaths);

        var configuredPaths = rootPaths
            .Concat(watchFolders)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // A root folder that is empty now may be a mount point whose share is
        // down. When it has entries again, the share may cover the folder that
        // the old watcher sees, so that watcher is replaced.
        var rootSet = rootPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool RootFilledAgain(string path)
        {
            if (!rootSet.Contains(path)) return false;
            if (IsEmptyFolder(path))
            {
                _emptyRoots.Add(path);
                return false;
            }
            return _emptyRoots.Remove(path);
        }

        // A watcher that an error stopped stays off, and a watcher whose
        // folder went away cannot be trusted. Drop them, so the folder gets a
        // new watcher while it is there.
        // The watcher state is read under the lock. A watcher that the error
        // handler restarts is left out, so a refresh never replaces it for the
        // short off state of its restart. The folder checks run outside the
        // lock, so a hung share cannot block the error handler.
        List<(FileSystemWatcher Watcher, bool Running)> snapshot;
        lock (_watchersGate)
        {
            snapshot = _watchers.Where(w => !_restarting.Contains(w))
                .Select(w => (w, w.EnableRaisingEvents)).ToList();
        }
        AfterRefreshSnapshot?.Invoke();
        var candidates = snapshot
            .Where(s => !s.Running || !Directory.Exists(s.Watcher.Path) || RootFilledAgain(s.Watcher.Path))
            .Select(s => s.Watcher)
            .ToList();
        // An error can land after the snapshot. The error handler then owns
        // the watcher, so the removal leaves it alone.
        var staleWatchers = new List<FileSystemWatcher>();
        lock (_watchersGate)
        {
            foreach (var stale in candidates)
            {
                if (!_restarting.Contains(stale) && _watchers.Remove(stale))
                    staleWatchers.Add(stale);
            }
        }
        foreach (var stale in staleWatchers)
        {
            _logger.LogInformation("[File Watcher] Replacing the watcher for {Path}", stale.Path);
            try
            {
                stale.EnableRaisingEvents = false;
                stale.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[File Watcher] Could not stop the watcher for {Path}", stale.Path);
            }
        }

        var watchedPaths = _watchers.Select(w => w.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Add watchers for newly configured root/watch folders
        foreach (var path in configuredPaths.Except(watchedPaths))
        {
            if (!Directory.Exists(path)) continue;
            CreateWatcher(path, watchFolders.Contains(path, StringComparer.OrdinalIgnoreCase) ? "watch folder" : "root folder");
        }

        // Remove watchers for folders no longer configured
        var watchersToRemove = _watchers.Where(w => !configuredPaths.Contains(w.Path)).ToList();
        foreach (var watcher in watchersToRemove)
        {
            lock (_watchersGate)
            {
                // A restarting watcher goes at a later refresh.
                if (_restarting.Contains(watcher) || !_watchers.Remove(watcher))
                    continue;
            }
            _logger.LogInformation("[File Watcher] Removing watcher for removed folder: {Path}", watcher.Path);
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }

        CountUnwatched(configuredPaths);

        // Poll fallback: watcher events are best-effort on network mounts,
        // and a watch folder has no other scan covering it. Only some
        // refreshes carry it, so an idle download drive gets to rest.
        if (sweep)
        {
            SweepWatchFolders(watchFolders);
        }
    }

    private void OnFileCreated(object sender, FileSystemEventArgs e)
    {
        if (!IsVideoFile(e.FullPath)) return;
        // Ignore files appearing inside the recycle bin / dot / system folders. A file the
        // app moved to the recycle bin must not be re-imported as a "new" library file.
        if (IsExcluded(e.FullPath)) return;
        // Ignore events produced by Sportarr's own moves (rename, renumber, import).
        if (SelfMoveTracker.ShouldIgnore(e.FullPath)) return;
        DebouncedHandleNewFile(e.FullPath);
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        // Skip renames that are Sportarr's own work (renumber/rename/import). Reacting to
        // them races our synchronous DB update and can duplicate or re-point records.
        if (SelfMoveTracker.ShouldIgnore(e.FullPath) || SelfMoveTracker.ShouldIgnore(e.OldFullPath))
            return;

        // A move INTO the recycle bin (or any excluded folder) surfaces as a rename. Treat it
        // as a deletion of the old (library) path, NOT as a rename that would re-point the
        // tracked record into the recycle bin. This is the fix for event files ending up
        // pointing at /data/.Recycle.Bin/...
        if (IsExcluded(e.FullPath))
        {
            if (IsVideoFile(e.OldFullPath) && !IsExcluded(e.OldFullPath))
                _ = HandleDeletedFileAsync(e.OldFullPath);
            return;
        }

        // A move OUT of an excluded folder into the library is just a new file at the new path.
        if (IsExcluded(e.OldFullPath))
        {
            if (IsVideoFile(e.FullPath))
                DebouncedHandleNewFile(e.FullPath);
            return;
        }

        // Handle video-to-video renames by updating existing records in place
        if (IsVideoFile(e.OldFullPath) && IsVideoFile(e.FullPath))
        {
            _ = HandleRenamedFileAsync(e.OldFullPath, e.FullPath);
            return;
        }

        // Non-video renamed to video = new file
        if (IsVideoFile(e.FullPath))
            DebouncedHandleNewFile(e.FullPath);

        // Video renamed to non-video = deleted
        if (IsVideoFile(e.OldFullPath))
            _ = HandleDeletedFileAsync(e.OldFullPath);
    }

    private void OnFileDeleted(object sender, FileSystemEventArgs e)
    {
        if (!IsVideoFile(e.FullPath)) return;
        if (IsExcluded(e.FullPath)) return;
        if (SelfMoveTracker.ShouldIgnore(e.FullPath)) return;
        _ = HandleDeletedFileAsync(e.FullPath);
    }

    private bool IsExcluded(string path) => LibraryPathFilter.IsExcluded(path, _recycleBinPath);

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        if (sender is not FileSystemWatcher watcher)
        {
            _logger.LogWarning(e.GetException(), "[File Watcher] Watcher error for an unknown folder");
            return;
        }

        lock (_watchersGate)
        {
            // A refresh can replace the watcher while its error is on the way.
            if (!_watchers.Contains(watcher) || !_restarting.Add(watcher))
            {
                _logger.LogDebug(e.GetException(), "[File Watcher] Error from a replaced or restarting watcher for {Path}", watcher.Path);
                return;
            }
        }
        _logger.LogWarning(e.GetException(), "[File Watcher] Watcher error for {Path}", watcher.Path);
        DuringRestart?.Invoke();

        // The folder check and the restart run outside the lock. A restart
        // walks every subfolder, so on a hung share it could hold the lock
        // for a long time. The refresh skips the watcher while it restarts.
        var stopped = false;
        var replaced = false;
        try
        {
            var folderExists = Directory.Exists(watcher.Path);
            watcher.EnableRaisingEvents = false;
            if (folderExists)
                watcher.EnableRaisingEvents = true;
        }
        catch (ObjectDisposedException)
        {
            // The watcher was disposed meanwhile. The check below drops it.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[File Watcher] Failed to restart watcher for: {Path}", watcher.Path);
        }
        finally
        {
            lock (_watchersGate)
            {
                _restarting.Remove(watcher);
                replaced = !_watchers.Contains(watcher);
                stopped = !replaced && !watcher.EnableRaisingEvents;
            }
        }
        if (replaced)
        {
            // The folder is not watched by this watcher any more.
            watcher.Dispose();
            return;
        }
        if (!stopped)
            _logger.LogInformation("[File Watcher] Restarted watcher for: {Path}", watcher.Path);

        // Count the folder at once and wake the refresh loop, so it tries
        // again now instead of after its delay.
        if (stopped)
        {
            Interlocked.Increment(ref _unwatchedFolders);
            Volatile.Write(ref _retryStep, 0);
            WakeRefresh();
        }
    }

    private bool IsVideoFile(string path)
    {
        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && _videoExtensions.Contains(ext.ToLowerInvariant());
    }

    /// <summary>
    /// Debounce file creation events to handle files being copied/written over time.
    /// </summary>
    private void DebouncedHandleNewFile(string filePath)
    {
        // Cancel any existing timer for this path
        if (_debounceTimers.TryRemove(filePath, out var existingTimer))
        {
            existingTimer.Dispose();
        }

        // Set a new timer
        var timer = new System.Threading.Timer(state =>
        {
            _debounceTimers.TryRemove(filePath, out _);
            _ = HandleNewFileAsync(filePath);
        }, null, DebounceDelay, Timeout.InfiniteTimeSpan);

        _debounceTimers[filePath] = timer;
    }

    // Paths currently mid-analysis. FileSystemWatcher fires multiple events
    // for one file (create + several changes while it's written); without
    // this, each event races through the stability wait and the file gets
    // analyzed / pended more than once.
    private readonly ConcurrentDictionary<string, byte> _inFlightNewFiles = new(StringComparer.Ordinal);

    private async Task HandleNewFileAsync(string filePath)
    {
        if (!_inFlightNewFiles.TryAdd(filePath, 0))
        {
            return;
        }
        try
        {
            if (!File.Exists(filePath)) return;

            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();

            // Check if file is already tracked
            var isTracked = await db.Events.AnyAsync(e => e.FilePath == filePath) ||
                           await db.EventFiles.AnyAsync(ef => ef.FilePath == filePath);
            if (isTracked) return;

            if (await db.PendingImports.AnyAsync(p => p.FilePath == filePath && p.Status == PendingImportStatus.Pending &&
                (p.DownloadClientId != null || p.ErrorMessage != null))) return;

            // Skip a file the user ignored. Two records do this. A rejected
            // pending import writes a Blocklist row with the path. An ignored
            // download writes an Ignored row with its job file or folder.
            // Without this check the watcher finds the file again on the next
            // filesystem event and can import it. DiskScanService applies the
            // same rule.
            var isIgnored = await IsIgnoredDownloadFileAsync(db, filePath) ||
                await IsBlocklistedFileAsync(db, filePath);
            if (isIgnored)
            {
                _logger.LogDebug("[File Watcher] Skipping ignored file: {Path}", filePath);
                return;
            }

            // A DVR recording writes its file for as long as the broadcast
            // runs, which is hours. The stability wait below gives up long
            // before that, so without this check the part-written .ts lands
            // in the manual import queue with an Import button while the
            // recorder still holds it. The DVR imports its own recording
            // when it finishes, so the watcher leaves an active one alone.
            if (await IsDvrOwnedFileAsync(db, filePath))
            {
                _logger.LogDebug(
                    "[File Watcher] Skipping file owned by the DVR: {Path}", filePath);
                return;
            }

            // Wait for the file to stop growing before analyzing it.
            // Transcode tools (the Tdarr replace-in-place flow this path
            // exists for) write the new file over minutes; matching or
            // importing a half-written file would move it out from under
            // the writer. We're on a fire-and-forget task, so waiting here
            // blocks nothing. A file that never stabilizes within the cap
            // still gets a pending record below, just never an auto-import.
            var stable = await WaitForStableFileAsync(filePath, TimeSpan.FromMinutes(10));
            if (!File.Exists(filePath)) return;

            // Wait outside the decision gate, then hold a processing lease through
            // the fresh ownership checks and import. Ignore cannot report success mid-import.
            var coordinator = scope.ServiceProvider.GetRequiredService<DownloadOwnershipCoordinator>();
            using var processing = await coordinator.EnterAcquisitionAsync();
            if (await IsIgnoredDownloadFileAsync(db, filePath) ||
                await IsBlocklistedFileAsync(db, filePath)) return;

            // The disk scan lists a file without judging it. A row it made
            // first is kept and filled in below, or the reason a copy was
            // left out would never show. A row a download client owns, or
            // one that already carries a reason, is left alone.
            var existingPending = await db.PendingImports
                .FirstOrDefaultAsync(pi => pi.FilePath == filePath && pi.Status == PendingImportStatus.Pending);
            if (existingPending != null && (existingPending.DownloadClientId != null || existingPending.ErrorMessage != null))
            {
                return;
            }

            // The recorder can claim or finish this file while the stability
            // wait is running. Check again before matching or importing it.
            var trackedWhileWaiting = await db.Events.AnyAsync(e => e.FilePath == filePath) ||
                                      await db.EventFiles.AnyAsync(ef => ef.FilePath == filePath);
            if (trackedWhileWaiting)
            {
                return;
            }

            if (await IsDvrOwnedFileAsync(db, filePath))
            {
                _logger.LogDebug(
                    "[File Watcher] Skipping file claimed by the DVR while waiting: {Path}", filePath);
                return;
            }

            var fileInfo = new FileInfo(filePath);

            // Run the same match engine the library rescan uses, scoped to
            // the file's own folder. The old inline LIKE-pattern matcher
            // pinned every match at confidence 50, which guaranteed a
            // manual-review PendingImport no matter how obvious the match;
            // the real engine produces a genuine 0-100 score, so the
            // watcher can auto-import at the same floor the periodic
            // rescan already trusts.
            var libraryImport = scope.ServiceProvider.GetRequiredService<LibraryImportService>();
            var parentFolder = Path.GetDirectoryName(filePath);
            ImportableFile? analysis = null;
            if (!string.IsNullOrEmpty(parentFolder))
            {
                var scan = await libraryImport.ScanFolderAsync(
                    parentFolder, includeSubfolders: false, options: ScanOptions.LibraryBackground);
                analysis = scan.MatchedFiles.FirstOrDefault(f => f.FilePath == filePath)
                        ?? scan.AlreadyInLibrary.FirstOrDefault(f => f.FilePath == filePath)
                        ?? scan.UnmatchedFiles.FirstOrDefault(f => f.FilePath == filePath);

                if (scan.AlreadyInLibrary.Any(f => f.FilePath == filePath))
                {
                    _logger.LogDebug("[File Watcher] File already linked in library, nothing to do: {Path}", filePath);
                    return;
                }
            }

            var suggestedEventId = analysis?.MatchedEventId;
            var confidence = analysis?.MatchConfidence ?? 0;
            var quality = analysis?.Quality;
            string? rejectionReason = null;

            // Manually split part files (ptN in the name) only auto-import
            // for fighting sports, where parts are first-class (Prelims,
            // Main Card) and a transcoded part file must reattach on its
            // own. For every other sport a ptN file is a manual split
            // Sportarr doesn't model (e.g. an F1 pre-show plus race cut),
            // so whether and how it attaches is a human decision - it
            // surfaces as a pending suggestion to import or ignore instead.
            var isPartFile = System.Text.RegularExpressions.Regex.IsMatch(
                fileInfo.Name, @"(?<![a-zA-Z])pt\d+\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var blockPartAutoImport = false;
            if (isPartFile && suggestedEventId.HasValue)
            {
                var targetEvent = await db.Events
                    .FirstOrDefaultAsync(e => e.Id == suggestedEventId.Value);
                blockPartAutoImport = targetEvent == null ||
                    !EventPartDetector.IsFightingSport(targetEvent.Sport ?? "");
            }

            // Auto-import when the match clears the same confidence floor
            // the library rescan auto-imports at, the target event isn't
            // already satisfied, and the file proved stable. The
            // highest-confidence case is exactly the transcode flow: the
            // replacement lands in the folder of a just-deleted tracked
            // file for the same event.
            if (stable &&
                !blockPartAutoImport &&
                suggestedEventId.HasValue &&
                confidence >= LibraryImportService.AutoImportConfidenceFloor &&
                analysis?.ExistingEventId == null)
            {
                try
                {
                    var importResult = await libraryImport.ImportFilesAsync(new List<FileImportRequest>
                    {
                        new()
                        {
                            FilePath = filePath,
                            EventId = suggestedEventId,
                            Quality = quality,
                            // A file found on disk replaces what the event holds
                            // only as an upgrade; a rejection leaves it where it is.
                            OnlyIfUpgrade = true,
                        }
                    });
                    if (importResult.Imported.Count + importResult.Created.Count > 0)
                    {
                        _logger.LogInformation(
                            "[File Watcher] Auto-imported {Path} (confidence {Confidence}%, event {EventId})",
                            filePath, confidence, suggestedEventId);
                        if (existingPending != null)
                        {
                            existingPending.Status = PendingImportStatus.Completed;
                            await db.SaveChangesAsync();
                        }
                        return;
                    }
                    if (importResult.Rejected.Count > 0)
                    {
                        // Left where it is; the pending row below carries the
                        // reason to Activity and stops the file being judged again.
                        rejectionReason = importResult.Rejected[0].Reason;
                        _logger.LogInformation("[File Watcher] {Reason} Left where it is, Library Import can still take it: {Path}",
                            rejectionReason, filePath);
                    }
                    else
                    {
                        _logger.LogWarning(
                            "[File Watcher] Auto-import of {Path} did not import (skipped: {Skipped}, failed: {Failed}); leaving it for manual review",
                            filePath, importResult.Skipped.Count, importResult.Failed.Count + importResult.Errors.Count);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[File Watcher] Auto-import of {Path} failed; leaving it for manual review", filePath);
                }
            }

            if (existingPending != null)
            {
                existingPending.Size = fileInfo.Length;
                existingPending.Quality = quality;
                FileMatchSuggestionCollector.ApplyAutomaticSuggestion(existingPending, suggestedEventId, confidence);
                existingPending.ErrorMessage = rejectionReason;
                await db.SaveChangesAsync();
                _logger.LogInformation("[File Watcher] Filled in the listed file: {Path} (Confidence: {Confidence}%)",
                    filePath, confidence);
                return;
            }

            var pendingImport = new PendingImport
            {
                DownloadClientId = null,
                DownloadId = $"disk-{Guid.NewGuid():N}",
                Title = fileInfo.Name,
                FilePath = filePath,
                Size = fileInfo.Length,
                Quality = quality,
                SuggestedEventId = suggestedEventId,
                SuggestionConfidence = confidence,
                Detected = DateTime.UtcNow,
                Status = PendingImportStatus.Pending,
                ErrorMessage = rejectionReason
            };

            db.PendingImports.Add(pendingImport);
            await db.SaveChangesAsync();

            _logger.LogInformation("[File Watcher] New file detected: {Path} (Confidence: {Confidence}%)",
                filePath, confidence);

            try
            {
                var notificationService = scope.ServiceProvider.GetRequiredService<NotificationService>();

                // A file dropped straight into the library folder never went through a
                // grab, so there's no release/indexer to report - only fill in the
                // suggested event's identity when the auto-match found one.
                string? eventTitle = null;
                string? eventExternalId = null;
                string? league = null;
                string? sport = null;
                if (suggestedEventId.HasValue)
                {
                    var suggestedEvent = await db.Events
                        .Include(e => e.League)
                        .FirstOrDefaultAsync(e => e.Id == suggestedEventId.Value);
                    eventTitle = suggestedEvent?.Title;
                    eventExternalId = suggestedEvent?.ExternalId;
                    league = suggestedEvent?.League?.Name;
                    sport = suggestedEvent?.Sport;
                }

                await notificationService.SendNotificationAsync(
                    NotificationTrigger.OnManualInteractionRequired,
                    $"Manual import required: {fileInfo.Name}",
                    $"A new file appeared in the library folders and could not be matched automatically (confidence {confidence}%). Review it under Activity.",
                    new NotificationEventData
                    {
                        DownloadId = pendingImport.DownloadId,
                        EventId = suggestedEventId,
                        EventExternalId = eventExternalId,
                        EventTitle = eventTitle,
                        League = league,
                        Sport = sport,
                        File = new NotificationFileData { Path = filePath, Quality = quality, Size = fileInfo.Length },
                        Confidence = confidence,
                    });
            }
            catch (Exception notifyEx)
            {
                _logger.LogWarning(notifyEx, "[File Watcher] Failed to send pending-import notification");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[File Watcher] Error handling new file: {Path}", filePath);
        }
        finally
        {
            _inFlightNewFiles.TryRemove(filePath, out _);
        }
    }

    internal static Task<bool> IsIgnoredDownloadFileAsync(SportarrDbContext db, string filePath)
    {
        // Match a file or any containing download folder, with separator boundaries.
        // Query only ancestors rather than loading every ignored download for each file event.
        var paths = DownloadPathSafety.FileAndAncestors(filePath).ToArray();
        if (OperatingSystem.IsWindows())
        {
            paths = paths.Select(p => p.ToLowerInvariant()).ToArray();
            return db.PendingImports.AnyAsync(p => p.Status == PendingImportStatus.Ignored && paths.Contains(p.FilePath.ToLower()));
        }
        return db.PendingImports.AnyAsync(p => p.Status == PendingImportStatus.Ignored && paths.Contains(p.FilePath));
    }

    internal static Task<bool> IsBlocklistedFileAsync(SportarrDbContext db, string filePath)
    {
        // DiskScanService and LibraryImportService match blocklisted paths case-insensitively,
        // so the watcher does too. SQLite lower() folds only ASCII, so the exact path is checked too.
        var lowerPath = filePath.ToLowerInvariant();
        return db.Blocklist.AnyAsync(b => b.FilePath == filePath || b.FilePath!.ToLower() == lowerPath);
    }

    internal static bool IsSameDvrCapture(string recordingPath, string candidatePath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var recordingDirectory = Path.TrimEndingDirectorySeparator(
            Path.GetDirectoryName(recordingPath) ?? string.Empty);
        var candidateDirectory = Path.TrimEndingDirectorySeparator(
            Path.GetDirectoryName(candidatePath) ?? string.Empty);
        if (!string.Equals(recordingDirectory, candidateDirectory, comparison))
        {
            return false;
        }

        var recordingStem = Path.GetFileNameWithoutExtension(recordingPath).TrimStart('.');
        var candidateStem = Path.GetFileNameWithoutExtension(candidatePath).TrimStart('.');
        return string.Equals(recordingStem, candidateStem, comparison);
    }

    internal static async Task<bool> IsDvrOwnedFileAsync(
        SportarrDbContext db,
        string candidatePath)
    {
        var dvrPaths = await db.DvrRecordings
            .AsNoTracking()
            .Where(r => r.OutputPath != null &&
                (r.Status == DvrRecordingStatus.Recording ||
                 r.Status == DvrRecordingStatus.Scheduled ||
                 r.Status == DvrRecordingStatus.Completed ||
                 r.Status == DvrRecordingStatus.Importing))
            .Select(r => r.OutputPath!)
            .ToListAsync();
        return dvrPaths.Any(path => IsSameDvrCapture(path, candidatePath));
    }

    /// <summary>
    /// True once the file's size has stayed unchanged across two
    /// consecutive probes; false if the cap elapses first (or the file
    /// vanishes). Probes every 10 seconds.
    /// </summary>
    private static async Task<bool> WaitForStableFileAsync(string filePath, TimeSpan maxWait)
    {
        var deadline = DateTime.UtcNow + maxWait;
        long lastSize = -1;
        var stableProbes = 0;
        while (DateTime.UtcNow < deadline)
        {
            if (!File.Exists(filePath)) return false;
            long size;
            try
            {
                size = new FileInfo(filePath).Length;
            }
            catch (IOException)
            {
                size = -1; // still locked by the writer
            }

            if (size >= 0 && size == lastSize)
            {
                stableProbes++;
                if (stableProbes >= 2) return true;
            }
            else
            {
                stableProbes = 0;
            }
            lastSize = size;
            await Task.Delay(TimeSpan.FromSeconds(10));
        }
        return false;
    }

    private async Task HandleRenamedFileAsync(string oldPath, string newPath)
    {
        try
        {
            if (!File.Exists(newPath)) return;

            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();

            var updated = false;

            // Update EventFile record if the old path is tracked there
            var eventFile = await db.EventFiles.FirstOrDefaultAsync(ef => ef.FilePath == oldPath);
            if (eventFile != null)
            {
                eventFile.FilePath = newPath;
                eventFile.LastVerified = DateTime.UtcNow;

                // Also update the parent Event's FilePath if it points to the old path
                var evt = await db.Events.FindAsync(eventFile.EventId);
                if (evt != null && evt.FilePath == oldPath)
                {
                    evt.FilePath = newPath;
                }

                updated = true;
                _logger.LogInformation("[File Watcher] File renamed (EventFile updated): {OldPath} -> {NewPath}", oldPath, newPath);
            }

            // Update Event direct file path if tracked there
            var directEvent = await db.Events.FirstOrDefaultAsync(e => e.FilePath == oldPath);
            if (directEvent != null)
            {
                directEvent.FilePath = newPath;
                updated = true;
                _logger.LogInformation("[File Watcher] File renamed (Event updated): {OldPath} -> {NewPath}", oldPath, newPath);
            }

            if (updated)
            {
                await db.SaveChangesAsync();
            }
            else
            {
                // Old path wasn't tracked, treat new path as a new file
                _logger.LogDebug("[File Watcher] Renamed file not tracked, treating as new: {Path}", newPath);
                await HandleNewFileAsync(newPath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[File Watcher] Error handling renamed file: {OldPath} -> {NewPath}", oldPath, newPath);
        }
    }

    /// <summary>
    /// Honor the Unmonitor Deleted Events setting: an externally deleted
    /// file (cron cleanup, media server delete-after-watch) unmonitors its
    /// event so it isn't re-downloaded. Sportarr-initiated replacements are
    /// naturally exempt because their new file is tracked before the old
    /// path's deletion is observed (the event still has files, so this path
    /// never runs), and retention deletions unmonitor on their own anyway.
    /// </summary>
    private async Task MaybeUnmonitorDeletedAsync(SportarrDbContext db, Event evt)
    {
        if (!evt.Monitored) return;

        var mediaSettings = await db.MediaManagementSettings.AsNoTracking().FirstOrDefaultAsync();
        if (mediaSettings?.UnmonitorDeletedEvents != true) return;

        evt.Monitored = false;
        _logger.LogInformation("[File Watcher] Unmonitored '{Title}' - its file was deleted from disk (Unmonitor Deleted Events is enabled)",
            evt.Title);
    }

    private async Task UpdateEventAfterDeletedFileAsync(
        SportarrDbContext db, Event evt, string deletedPath, bool enableMultiPartEpisodes)
    {
        var remaining = evt.Files
            .Where(file => file.Exists && !file.IsParked && file.FilePath != deletedPath)
            .OrderByDescending(file => file.Size)
            .ThenBy(file => file.Id)
            .ToList();
        evt.HasFile = EventPartDetector.AreAllMonitoredPartsPresent(
            evt.Sport, evt.Title, evt.League?.Name, evt.MonitoredParts,
            evt.League?.MonitoredParts, remaining.Select(file => file.PartNumber).ToArray(),
            enableMultiPartEpisodes);

        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (remaining.Count == 0 || string.Equals(evt.FilePath, deletedPath, pathComparison))
        {
            var selected = remaining.FirstOrDefault();
            evt.FilePath = selected?.FilePath;
            evt.FileSize = selected?.Size;
            evt.Quality = selected?.Quality;
        }

        if (remaining.Count == 0)
            await MaybeUnmonitorDeletedAsync(db, evt);
    }

    private async Task HandleDeletedFileAsync(string filePath)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();

            // An upgrade deletes the old file itself and imports the new one
            // straight after. Reacting to that deletion would mark the event as
            // having no file and save it, and a consumer reading in the gap
            // sees an event that briefly owns nothing.
            var suppression = scope.ServiceProvider.GetRequiredService<ImportFileSuppressionService>();
            if (suppression.IsSuppressed(filePath))
            {
                _logger.LogDebug("[File Watcher] Ignoring our own deletion during import: {Path}", filePath);
                return;
            }
            var config = await scope.ServiceProvider.GetRequiredService<ConfigService>().GetConfigAsync();

            // Check EventFiles table
            var eventFile = await db.EventFiles.FirstOrDefaultAsync(ef => ef.FilePath == filePath);
            if (eventFile != null)
            {
                eventFile.MarkMissing();
                eventFile.LastVerified = DateTime.UtcNow;

                var evt = await db.Events
                    .Include(e => e.League)
                    .Include(e => e.Files)
                    .FirstOrDefaultAsync(e => e.Id == eventFile.EventId);
                if (evt != null)
                    await UpdateEventAfterDeletedFileAsync(db, evt, filePath, config.EnableMultiPartEpisodes);

                await db.SaveChangesAsync();
                _logger.LogWarning("[File Watcher] File deleted: {Path}", filePath);
            }

            // Check Events table direct file path
            var directEvent = await db.Events
                .Include(e => e.League)
                .Include(e => e.Files)
                .FirstOrDefaultAsync(e => e.FilePath == filePath);
            if (directEvent != null)
            {
                await UpdateEventAfterDeletedFileAsync(db, directEvent, filePath, config.EnableMultiPartEpisodes);
                await db.SaveChangesAsync();
                _logger.LogWarning("[File Watcher] File deleted (direct event): {Path}", filePath);
            }
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException)
        {
            // Race condition: the API endpoint already deleted/updated this record
            // before the FileWatcher could process it. This is expected and harmless.
            _logger.LogDebug("[File Watcher] File already handled by another process: {Path}", filePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[File Watcher] Error handling deleted file: {Path}", filePath);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("[File Watcher] Service stopping...");

        foreach (var watcher in _watchers)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
        _watchers.Clear();

        foreach (var timer in _debounceTimers.Values)
        {
            timer.Dispose();
        }
        _debounceTimers.Clear();

        await base.StopAsync(cancellationToken);
    }
}

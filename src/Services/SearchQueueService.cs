using System.Collections.Concurrent;
using System.Text.Json;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Sportarr.Api.Services;

/// <summary>
/// Service for managing a queue of search requests with parallel execution.
/// Allows users to queue many searches (e.g., entire league) without blocking the UI.
/// Searches execute in parallel (up to MaxConcurrentSearches) while excess requests wait in queue.
///
/// Rate Limiting Strategy:
/// - Max 3 concurrent event searches
/// - 5-second delay between starting new event searches (prevents indexer rate limiting)
/// - Each search hits indexers sequentially with per-indexer rate limiting at HTTP layer
/// - HTTP 429 responses trigger indexer-specific backoff (uses Retry-After header)
/// </summary>
public class SearchQueueService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SearchQueueService> _logger;

    // Max concurrent searches (prevents overwhelming indexers)
    private const int MaxConcurrentSearches = 3;

    // Delay between starting new event searches.
    // Prevents rapid sequential searches from triggering indexer rate limits.
    private const int InterSearchDelayMs = 5000; // 5 seconds between search starts

    // How long to keep completed searches before cleanup (reduced from 5 minutes to 2 minutes for memory optimization)
    private const int CompletedSearchRetentionMinutes = 2;

    // Semaphore to limit concurrent searches
    private static readonly SemaphoreSlim _searchSemaphore = new(MaxConcurrentSearches, MaxConcurrentSearches);

    // Queue of pending search requests
    private static readonly ConcurrentQueue<SearchQueueItem> _pendingQueue = new();

    // Active searches (for status reporting)
    private static readonly ConcurrentDictionary<string, SearchQueueItem> _activeSearches = new();

    // Completed searches (kept for status, cleaned up automatically by timer)
    private static readonly ConcurrentDictionary<string, SearchQueueItem> _completedSearches = new();

    // Searches this queue still has to finish, by queue id. Each one has a
    // task row with that id as its CancellationId. The task runner skips
    // those rows. A search waiting for a slot is in no list above, so this
    // set is kept apart.
    private static readonly ConcurrentDictionary<string, byte> _unfinished = new();

    // Lock for queue processing
    private static readonly SemaphoreSlim _processingLock = new(1, 1);

    // Track last search start time for inter-search throttling
    private static DateTime _lastSearchStartTime = DateTime.MinValue;
    private static readonly object _lastSearchTimeLock = new();

    // Timer for automatic cleanup of completed searches (prevents unbounded memory growth)
    private static readonly System.Threading.Timer _cleanupTimer;

#pragma warning disable CS0414 // Field is assigned but never used - kept for future debugging/status tracking
    private static bool _isProcessing = false;
#pragma warning restore CS0414

    // Static constructor to initialize cleanup timer
    static SearchQueueService()
    {
        // Run cleanup every 60 seconds to remove old completed searches
        _cleanupTimer = new System.Threading.Timer(
            CleanupCompletedSearches,
            null,
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// Automatic cleanup of completed searches older than retention period.
    /// This prevents unbounded memory growth when UI isn't actively polling.
    /// </summary>
    private static void CleanupCompletedSearches(object? state)
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-CompletedSearchRetentionMinutes);
        var removedCount = 0;

        foreach (var key in _completedSearches.Keys.ToList())
        {
            if (_completedSearches.TryGetValue(key, out var item) && item.CompletedAt < cutoff)
            {
                if (_completedSearches.TryRemove(key, out _))
                {
                    removedCount++;
                }
            }
        }

        // Only log if we actually removed something (avoid log spam)
        if (removedCount > 0)
        {
            // Note: Can't use ILogger here since this is a static method
            // The cleanup is silent but effective
        }
    }

    public SearchQueueService(IServiceScopeFactory scopeFactory, ILogger<SearchQueueService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <summary>
    /// Queue a search for an event. Returns immediately with a queue ID.
    /// Also creates an entry in the Tasks table for visibility in System > Tasks.
    /// </summary>
    public async Task<SearchQueueItem> QueueSearchAsync(int eventId, string? part = null, bool isManualSearch = true)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();

        // Get event details for display and validation
        var evt = await db.Events
            .Include(e => e.League)
            .FirstOrDefaultAsync(e => e.Id == eventId);
        var eventTitle = evt?.Title ?? $"Event #{eventId}";

        // Validate part against event type (e.g., Fight Night events don't have "Early Prelims")
        if (!string.IsNullOrEmpty(part) && evt != null && EventPartDetector.IsFightingSport(evt.Sport ?? ""))
        {
            // Skip "Full Event" - that means search without part
            if (EventPartDetector.IsFullEvent(part))
            {
                part = null;
            }
            else
            {
                // Validate the part is valid for this event type
                var validSegments = EventPartDetector.GetSegmentDefinitions(evt.Sport ?? "Fighting", evt.Title, evt.League?.Name);
                // A request for Main Card runs as Main Show on a wrestling show.
                part = EventPartDetector.CanonicalPartName(part, validSegments);
                var validPartNames = validSegments.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

                if (!validPartNames.Contains(part))
                {
                    _logger.LogWarning("[SEARCH QUEUE] Rejecting invalid part '{Part}' for event '{Title}' - not valid for this event type (valid parts: {ValidParts})",
                        part, evt.Title, string.Join(", ", validPartNames));

                    // Return a failed queue item instead of throwing
                    return new SearchQueueItem
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        EventId = eventId,
                        EventTitle = eventTitle,
                        Part = part,
                        IsManualSearch = isManualSearch,
                        Status = SearchQueueStatus.Failed,
                        QueuedAt = DateTime.UtcNow,
                        CompletedAt = DateTime.UtcNow,
                        Message = $"Invalid part '{part}' for this event type. Valid parts: {string.Join(", ", validPartNames.Where(p => p != EventPartDetector.FullEventSegmentName))}"
                    };
                }
            }
        }

        // One search per event and part at a time. Nothing stopped the same
        // event being queued repeatedly, and each entry ran its own search and
        // grabbed again, so one user got the same release sent to SABnzbd three
        // times in ten seconds and was left with folder, folder.1 and folder.2.
        // The search already in flight is returned instead. An equal request
        // joins it and does not run a second time.
        // A manual request never joins a running AUTOMATIC search: the joined
        // item's flag is what the runner reads, and a running item has already
        // been handed off, so the manual request queues its own item instead of
        // running under the automatic decision. A manual request joins a queued
        // item of either origin and upgrades it: the item has not run yet, so
        // the flag still steers it. An automatic request joins whatever is in
        // flight, as before.
        var inFlight = _activeSearches.Values
            .Concat(_pendingQueue)
            .FirstOrDefault(q => q.EventId == eventId
                && string.Equals(q.Part, part, StringComparison.OrdinalIgnoreCase)
                && (q.Status == SearchQueueStatus.Queued || q.Status == SearchQueueStatus.Searching)
                && (!isManualSearch || q.IsManualSearch || q.Status == SearchQueueStatus.Queued));
        if (inFlight != null)
        {
            if (isManualSearch && inFlight.Status == SearchQueueStatus.Queued)
                inFlight.IsManualSearch = true;
            _logger.LogInformation(
                "[SEARCH QUEUE] Search already in flight for '{Title}'{Part}, joining it instead of queueing another",
                eventTitle, part != null ? $" ({part})" : "");
            return inFlight;
        }

        var queueItem = new SearchQueueItem
        {
            Id = Guid.NewGuid().ToString("N"),
            EventId = eventId,
            EventTitle = eventTitle,
            Part = part,
            IsManualSearch = isManualSearch,
            Status = SearchQueueStatus.Queued,
            QueuedAt = DateTime.UtcNow,
            Message = "Waiting in queue..."
        };

        // Create a task entry for visibility in System > Tasks
        var taskName = part != null ? $"Search: {eventTitle} ({part})" : $"Search: {eventTitle}";
        var task = new AppTask
        {
            Name = taskName,
            CommandName = "EventSearch",
            Status = Models.TaskStatus.Queued,
            Queued = DateTime.UtcNow,
            Priority = 10,
            Body = part != null ? $"{eventId}|{part}" : eventId.ToString(),
            CancellationId = queueItem.Id,
            Message = "Waiting in search queue..."
        };
        // Claim the row before it exists, so the task runner never sees it unclaimed.
        _unfinished[queueItem.Id] = 0;
        db.Tasks.Add(task);
        try
        {
            await db.SaveChangesAsync();
        }
        catch
        {
            _unfinished.TryRemove(queueItem.Id, out _);
            throw;
        }

        queueItem.TaskId = task.Id;
        _pendingQueue.Enqueue(queueItem);

        _logger.LogInformation("[SEARCH QUEUE] Queued search: {Title}{Part} (ID: {QueueId}, TaskId: {TaskId})",
            eventTitle, part != null ? $" ({part})" : "", queueItem.Id, task.Id);

        // Start processing queue (non-blocking)
        _ = ProcessQueueAsync();

        return queueItem;
    }

    /// <summary>
    /// Get current queue status (pending, active, and recent completed).
    /// Note: Cleanup is now handled automatically by a background timer (CleanupCompletedSearches)
    /// to prevent unbounded memory growth even when UI isn't polling.
    /// </summary>
    public SearchQueueStatusResponse GetQueueStatus()
    {
        return new SearchQueueStatusResponse
        {
            PendingCount = _pendingQueue.Count,
            ActiveCount = _activeSearches.Count,
            MaxConcurrent = MaxConcurrentSearches,
            PendingSearches = _pendingQueue.ToList(),
            ActiveSearches = _activeSearches.Values.ToList(),
            RecentlyCompleted = _completedSearches.Values
                .OrderByDescending(s => s.CompletedAt)
                .Take(20)
                .ToList()
        };
    }

    /// <summary>
    /// Get status of a specific queued search.
    /// </summary>
    public SearchQueueItem? GetSearchStatus(string queueId)
    {
        // Check active
        if (_activeSearches.TryGetValue(queueId, out var active))
            return active;

        // Check completed
        if (_completedSearches.TryGetValue(queueId, out var completed))
            return completed;

        // Check pending queue
        return _pendingQueue.FirstOrDefault(q => q.Id == queueId);
    }

    /// <summary>
    /// Cancel a pending search (cannot cancel active searches).
    /// </summary>
    public async Task<bool> CancelSearchAsync(string queueId)
    {
        // Can only cancel pending searches, not active ones
        // For now, we'll mark it as cancelled when it gets dequeued
        var pending = _pendingQueue.FirstOrDefault(q => q.Id == queueId);
        if (pending != null)
        {
            pending.Status = SearchQueueStatus.Cancelled;
            pending.Message = "Cancelled by user";
            await MarkTaskCancelledAsync(pending, "Cancelled by user");
            _logger.LogInformation("[SEARCH QUEUE] Marked search for cancellation: {QueueId}", queueId);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Clear all pending searches.
    /// </summary>
    public async Task<int> ClearPendingSearchesAsync()
    {
        int count = 0;
        while (_pendingQueue.TryDequeue(out var item))
        {
            item.Status = SearchQueueStatus.Cancelled;
            item.Message = "Queue cleared";
            item.CompletedAt = DateTime.UtcNow;
            // Close the row first. A Queued row the queue no longer claims
            // is free for the task runner to run.
            await MarkTaskCancelledAsync(item, "Queue cleared");
            Finish(item);
            count++;
        }
        _logger.LogInformation("[SEARCH QUEUE] Cleared {Count} pending searches", count);
        return count;
    }

    /// <summary>
    /// Close out the task row behind a cancelled search.
    ///
    /// Cancelling only changed the in-memory item, so the row stayed Queued
    /// for good and the task history claimed work was still waiting that
    /// nothing would ever pick up.
    /// </summary>
    private async Task MarkTaskCancelledAsync(SearchQueueItem item, string message)
    {
        if (!item.TaskId.HasValue) return;

        // The in-memory item is already cancelled by the time this runs, so
        // nothing comes back for a second try. One failed save left the row
        // Queued for ever, which is exactly the state this method exists to
        // prevent, so it gets a few attempts of its own.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
                var task = await db.Tasks.FindAsync(item.TaskId.Value);
                if (task == null) return;

                task.Status = Models.TaskStatus.Cancelled;
                task.Ended = DateTime.UtcNow;
                task.Duration = task.Ended - (task.Started ?? task.Queued);
                task.Message = message;
                await db.SaveChangesAsync();
                return;
            }
            catch (Exception ex)
            {
                if (attempt == 3)
                {
                    _logger.LogWarning(ex, "[SEARCH QUEUE] Could not close the task row for cancelled search {QueueId}", item.Id);
                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(attempt));
            }
        }
    }

    /// <summary>
    /// Process the search queue — runs searches in parallel up to
    /// MaxConcurrentSearches with inter-search delays to prevent rate limiting.
    /// </summary>
    private async Task ProcessQueueAsync()
    {
        // Prevent multiple queue processors
        if (!await _processingLock.WaitAsync(0))
        {
            return;
        }

        try
        {
            _isProcessing = true;

            while (_pendingQueue.TryDequeue(out var queueItem))
            {
                // Skip cancelled items
                if (queueItem.Status == SearchQueueStatus.Cancelled)
                {
                    queueItem.CompletedAt = DateTime.UtcNow;
                    Finish(queueItem);
                    continue;
                }

                // Wait for available search slot
                await _searchSemaphore.WaitAsync();

                // THROTTLING: Enforce minimum delay between search starts
                // to prevent rapid-fire searches from overwhelming indexers.
                TimeSpan waitTime;
                lock (_lastSearchTimeLock)
                {
                    var timeSinceLastSearch = DateTime.UtcNow - _lastSearchStartTime;
                    var requiredDelay = TimeSpan.FromMilliseconds(InterSearchDelayMs);

                    if (timeSinceLastSearch < requiredDelay)
                    {
                        waitTime = requiredDelay - timeSinceLastSearch;
                    }
                    else
                    {
                        waitTime = TimeSpan.Zero;
                    }
                }

                if (waitTime > TimeSpan.Zero)
                {
                    _logger.LogDebug("[SEARCH QUEUE] Throttling: waiting {WaitMs}ms before next search (inter-search delay)",
                        (int)waitTime.TotalMilliseconds);
                    await Task.Delay(waitTime);
                }

                // Update last search time
                lock (_lastSearchTimeLock)
                {
                    _lastSearchStartTime = DateTime.UtcNow;
                }

                // Check again. The slot wait and the throttling delay above
                // can take seconds, and a cancel that arrived during them was
                // ignored, so a search the user had stopped still ran and
                // could grab a release.
                if (queueItem.Status == SearchQueueStatus.Cancelled)
                {
                    _searchSemaphore.Release();
                    queueItem.CompletedAt = DateTime.UtcNow;
                    await MarkTaskCancelledAsync(queueItem, queueItem.Message);
                    Finish(queueItem);
                    continue;
                }

                // Move to active
                queueItem.Status = SearchQueueStatus.Searching;
                queueItem.StartedAt = DateTime.UtcNow;
                queueItem.Message = "Searching indexers...";
                _activeSearches[queueItem.Id] = queueItem;

                _logger.LogInformation("[SEARCH QUEUE] Starting search: {Title}{Part} (Queue: {Pending} pending, {Active} active)",
                    queueItem.EventTitle, queueItem.Part != null ? $" ({queueItem.Part})" : "",
                    _pendingQueue.Count, _activeSearches.Count);

                // Execute search in background (don't await - allows parallel execution)
                _ = ExecuteSearchAsync(queueItem);
            }
        }
        finally
        {
            _isProcessing = false;
            _processingLock.Release();
        }

        // Anything queued between the last empty read and the release above
        // saw a processor already holding the lock, gave up, and left its item
        // sitting there until some unrelated search happened along. Re-check
        // now that the lock is free.
        if (!_pendingQueue.IsEmpty)
        {
            _ = ProcessQueueAsync();
        }
    }

    /// <summary>
    /// The queue ids of searches this queue has not finished. Their task rows
    /// belong to this queue, and the task runner must not run them.
    /// A restart empties the set. Startup then cancels every Queued or Running
    /// task row (DatabaseInitializer), so no row is left for the runner to take.
    /// </summary>
    internal static IReadOnlyCollection<string> UnfinishedSearchIds() => _unfinished.Keys.ToList();

    private static void Finish(SearchQueueItem item)
    {
        _completedSearches[item.Id] = item;
        _unfinished.TryRemove(item.Id, out _);
    }

    /// <summary>
    /// The line a finished search shows when it found releases but grabbed none.
    /// The count is added only when the reason does not give it already.
    /// </summary>
    internal static string NotGrabbedMessage(AutomaticSearchResult result) =>
        result.Message.StartsWith("Found ", StringComparison.Ordinal)
            ? result.Message
            : $"Found {result.ReleasesFound} release{(result.ReleasesFound == 1 ? "" : "s")} - {result.Message}";

    /// <summary>
    /// The task row for a finished search. A search that found releases but
    /// grabbed none still completed. Its result tells the status bar that
    /// nothing was grabbed, so it shows neither a success nor a failure.
    /// </summary>
    internal static (Models.TaskStatus Status, string? Result) TaskOutcome(SearchQueueItem item) =>
        item.Status == SearchQueueStatus.Completed
            ? (Models.TaskStatus.Completed, JsonSerializer.Serialize(new { grabbed = item.Success }))
            : (Models.TaskStatus.Failed, null);

    /// <summary>
    /// Execute a single search.
    /// </summary>
    private async Task ExecuteSearchAsync(SearchQueueItem queueItem)
    {
        try
        {
            // Last look before anything is spent. A cancel can land in the
            // gap between the queue processor handing this off and the search
            // actually starting.
            if (queueItem.Status == SearchQueueStatus.Cancelled)
            {
                await MarkTaskCancelledAsync(queueItem, queueItem.Message);
                return;
            }

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
            var automaticSearchService = scope.ServiceProvider.GetRequiredService<AutomaticSearchService>();

            // Update task to Running status
            if (queueItem.TaskId.HasValue)
            {
                var task = await db.Tasks.FindAsync(queueItem.TaskId.Value);
                if (task != null)
                {
                    task.Status = Models.TaskStatus.Running;
                    task.Started = DateTime.UtcNow;
                    task.Progress = 10;
                    task.Message = "Searching indexers...";
                    await db.SaveChangesAsync();
                }
            }

            // Perform the search
            var result = await automaticSearchService.SearchAndDownloadEventAsync(
                queueItem.EventId,
                qualityProfileId: null,
                part: queueItem.Part,
                isManualSearch: queueItem.IsManualSearch
            );

            // Update queue item with results
            queueItem.ReleasesFound = result.ReleasesFound;
            queueItem.Success = result.Success;

            if (result.Success)
            {
                queueItem.Status = SearchQueueStatus.Completed;
                queueItem.Message = $"Downloaded: {result.SelectedRelease}";
                queueItem.SelectedRelease = result.SelectedRelease;
                queueItem.Quality = result.Quality;
            }
            else if (result.ReleasesFound > 0)
            {
                queueItem.Status = SearchQueueStatus.Completed;
                queueItem.Message = NotGrabbedMessage(result);
            }
            else
            {
                queueItem.Status = SearchQueueStatus.NoResults;
                queueItem.Message = result.Message ?? "No releases found";
            }

            // Update task to Completed status
            if (queueItem.TaskId.HasValue)
            {
                var task = await db.Tasks.FindAsync(queueItem.TaskId.Value);
                if (task != null)
                {
                    (task.Status, task.Result) = TaskOutcome(queueItem);
                    task.Ended = DateTime.UtcNow;
                    task.Duration = task.Ended - task.Started;
                    task.Progress = 100;
                    task.Message = queueItem.Message;
                    await db.SaveChangesAsync();
                }
            }

            _logger.LogInformation("[SEARCH QUEUE] Completed search: {Title}{Part} - {Message}",
                queueItem.EventTitle, queueItem.Part != null ? $" ({queueItem.Part})" : "", queueItem.Message);
        }
        catch (Exception ex)
        {
            queueItem.Status = SearchQueueStatus.Failed;
            queueItem.Message = ex.Message;
            queueItem.Success = false;

            // Update task to Failed status
            if (queueItem.TaskId.HasValue)
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
                var task = await db.Tasks.FindAsync(queueItem.TaskId.Value);
                if (task != null)
                {
                    task.Status = Models.TaskStatus.Failed;
                    task.Ended = DateTime.UtcNow;
                    task.Duration = task.Ended - task.Started;
                    task.Message = ex.Message;
                    task.Exception = ex.ToString();
                    await db.SaveChangesAsync();
                }
            }

            _logger.LogError(ex, "[SEARCH QUEUE] Search failed: {Title}{Part}",
                queueItem.EventTitle, queueItem.Part != null ? $" ({queueItem.Part})" : "");
        }
        finally
        {
            queueItem.CompletedAt = DateTime.UtcNow;

            // Move from active to completed
            _activeSearches.TryRemove(queueItem.Id, out _);
            Finish(queueItem);

            // Release semaphore for next search
            _searchSemaphore.Release();

            // Continue processing queue
            _ = ProcessQueueAsync();
        }
    }
}

/// <summary>
/// Represents a search request in the queue.
/// </summary>
public class SearchQueueItem
{
    public string Id { get; set; } = "";
    public int EventId { get; set; }
    public string EventTitle { get; set; } = "";
    public string? Part { get; set; }
    public bool IsManualSearch { get; set; } = true;
    public SearchQueueStatus Status { get; set; } = SearchQueueStatus.Queued;
    public string Message { get; set; } = "";
    public DateTime QueuedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public int ReleasesFound { get; set; }
    public bool Success { get; set; }
    public string? SelectedRelease { get; set; }
    public string? Quality { get; set; }
    public int? TaskId { get; set; } // Links to AppTask for visibility in System > Tasks
}

/// <summary>
/// Search queue item status.
/// </summary>
public enum SearchQueueStatus
{
    Queued,
    Searching,
    Completed,
    NoResults,
    Failed,
    Cancelled
}

/// <summary>
/// Overall queue status response.
/// </summary>
public class SearchQueueStatusResponse
{
    public int PendingCount { get; set; }
    public int ActiveCount { get; set; }
    public int MaxConcurrent { get; set; }
    public List<SearchQueueItem> PendingSearches { get; set; } = new();
    public List<SearchQueueItem> ActiveSearches { get; set; } = new();
    public List<SearchQueueItem> RecentlyCompleted { get; set; } = new();
}

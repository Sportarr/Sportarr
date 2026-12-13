using Microsoft.EntityFrameworkCore;
using Sportarr.Api.Data;
using Sportarr.Api.Models;

namespace Sportarr.Api.Services;

/// <summary>
/// Service for managing indexer health status and rate limiting.
///
/// Design notes:
/// 1. Separate query vs grab backoffs - grab failures don't prevent searching.
/// 2. Connection errors don't escalate - DNS/network issues are user problems.
/// 3. HTTP 429 respects only Retry-After without adding exponential backoff.
/// 4. Startup grace period - don't over-penalize during initialization.
///
/// Uses IDbContextFactory to support concurrent indexer searches without DbContext threading issues.
/// </summary>
public class IndexerStatusService
{
    private readonly IDbContextFactory<SportarrDbContext> _dbFactory;
    private readonly ILogger<IndexerStatusService> _logger;

    // Track when the service started to implement startup grace period
    private static readonly DateTime _startupTime = DateTime.UtcNow;

    // Startup grace period: limit backoff to 5 minutes max during first 15 minutes
    // This prevents over-penalizing indexers during initialization
    private static readonly TimeSpan StartupGracePeriod = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaxBackoffDuringStartup = TimeSpan.FromMinutes(5);

    // Escalation backoff configuration: 0, 1, 5, 15, 30, 60 minutes, then 1 day.
    // Each consecutive failure bumps the level; success resets to 0.
    private static readonly TimeSpan[] BackoffDurations = new[]
    {
        TimeSpan.Zero,              // Level 0: Immediate retry (first failure)
        TimeSpan.FromMinutes(1),    // Level 1: 1 minute
        TimeSpan.FromMinutes(5),    // Level 2: 5 minutes
        TimeSpan.FromMinutes(15),   // Level 3: 15 minutes
        TimeSpan.FromMinutes(30),   // Level 4: 30 minutes
        TimeSpan.FromHours(1),      // Level 5: 1 hour
        TimeSpan.FromHours(3),      // Level 6: 3 hours
        TimeSpan.FromHours(6),      // Level 7: 6 hours
        TimeSpan.FromHours(12),     // Level 8: 12 hours
        TimeSpan.FromHours(24),     // Level 9+: 24 hours (max)
    };

    public IndexerStatusService(
        IDbContextFactory<SportarrDbContext> dbFactory,
        ILogger<IndexerStatusService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    /// <summary>
    /// Check if we're still in the startup grace period
    /// </summary>
    private bool IsInStartupGracePeriod => DateTime.UtcNow - _startupTime < StartupGracePeriod;

    /// <summary>
    /// One gate per indexer around every read-modify-write of its status row.
    ///
    /// Each of these methods reads the row, changes a counter, and saves it
    /// through its own DbContext. Concurrent searches and grabs against the
    /// same indexer therefore read the same starting value and wrote the same
    /// result. Two failures counted as one, so the backoff stayed a level
    /// behind, and hourly query and grab counts undercounted, so the
    /// configured limits let more requests through than the user allowed.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, SemaphoreSlim> StatusGates = new();

    private static async Task<T> WithStatusLockAsync<T>(int indexerId, Func<Task<T>> action, CancellationToken cancellationToken = default)
    {
        var gate = StatusGates.GetOrAdd(indexerId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task WithStatusLockAsync(int indexerId, Func<Task> action)
    {
        var gate = StatusGates.GetOrAdd(indexerId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            await action();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task ReserveQueryAttemptAsync(int indexerId, CancellationToken cancellationToken = default)
    {
        if (indexerId <= 0)
            throw new IndexerQueryAdmissionException(indexerId, QueryAdmissionFailure.Denied, "A saved indexer is required");

        try
        {
            await WithStatusLockAsync(indexerId, async () =>
            {
                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
                var indexer = await db.Indexers.FirstOrDefaultAsync(i => i.Id == indexerId, cancellationToken);
                if (indexer == null || !indexer.Enabled)
                    throw new IndexerQueryAdmissionException(indexerId, QueryAdmissionFailure.Denied, "Indexer is disabled");

                var now = DateTime.UtcNow;
                var status = await db.IndexerStatuses.FirstOrDefaultAsync(s => s.IndexerId == indexerId, cancellationToken);
                if (status == null)
                {
                    status = new IndexerStatus { IndexerId = indexerId, HourResetTime = now.AddHours(1) };
                    db.IndexerStatuses.Add(status);
                }

                // Provider Retry-After and ambiguous failure cooldowns remain
                // binding for every saved query, including manual Test.
                if (status.RateLimitedUntil > now)
                    throw new IndexerQueryAdmissionException(indexerId, QueryAdmissionFailure.Denied,
                        $"Indexer provider rate limit is active until {status.RateLimitedUntil:O}");

                var cooldown = new[] { status.QueryDisabledUntil, status.DisabledUntil }.Max();
                if (cooldown > now)
                    throw new IndexerQueryAdmissionException(indexerId, QueryAdmissionFailure.Denied,
                        $"Indexer query cooldown is active until {cooldown:O}");

                var reset = !status.HourResetTime.HasValue || now >= status.HourResetTime.Value;
                if (reset)
                {
                    status.QueriesThisHour = 0;
                    status.GrabsThisHour = 0;
                    status.HourResetTime = now.AddHours(1);
                }

                if (indexer.QueryLimit.HasValue && status.QueriesThisHour >= indexer.QueryLimit.Value)
                {
                    if (reset) await db.SaveChangesAsync(cancellationToken);
                    throw new IndexerQueryAdmissionException(indexerId, QueryAdmissionFailure.Denied,
                        $"Indexer query limit reached; window resets at {status.HourResetTime:O}");
                }

                status.QueriesThisHour++;
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }, cancellationToken);
        }
        catch (IndexerQueryAdmissionException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new IndexerQueryAdmissionException(indexerId, QueryAdmissionFailure.Persistence,
                "Could not persist query admission", ex);
        }
    }

    public Task RecordSuccessHealthAsync(int indexerId) =>
        WithStatusLockAsync(indexerId, () => RecordSuccessCoreAsync(indexerId, countQuery: false));

    /// <summary>
    /// Apply query-health recovery after a verified saved-indexer test query.
    ///
    /// The probe already counted its request through admission, so the success
    /// write must not count it again. Returns false when the row or the health
    /// state changed after the probe started: a slow probe must not overwrite a
    /// newer configuration or a newer failure, even when that failure's window
    /// expired while the probe was still running.
    /// </summary>
    public Task<bool> RecordSavedTestSuccessAsync(Indexer probed, DateTime startedAt) =>
        WithStatusLockAsync(probed.Id, () => RecordSavedTestSuccessCoreAsync(probed, startedAt));

    public Task RecordQueryFailureHealthAsync(int indexerId, string reason) =>
        WithStatusLockAsync(indexerId, () => RecordQueryFailureCoreAsync(indexerId, reason, countQuery: false));

    public Task RecordConnectionErrorHealthAsync(int indexerId, string reason) =>
        WithStatusLockAsync(indexerId, () => RecordConnectionErrorCoreAsync(indexerId, reason, countQuery: false));

    public Task<IndexerStatus> GetOrCreateStatusAsync(int indexerId) =>
        WithStatusLockAsync(indexerId, () => GetOrCreateStatusCoreAsync(indexerId));

    public Task<(bool IsAvailable, string? Reason)> IsIndexerAvailableAsync(int indexerId) =>
        WithStatusLockAsync(indexerId, () => IsIndexerAvailableCoreAsync(indexerId));

    public Task<(bool IsAllowed, string? Reason)> CanGrabAsync(int indexerId) =>
        WithStatusLockAsync(indexerId, () => CanGrabCoreAsync(indexerId));

    public Task RecordSuccessAsync(int indexerId) =>
        WithStatusLockAsync(indexerId, () => RecordSuccessCoreAsync(indexerId));

    public Task RecordGrabAsync(int indexerId) =>
        WithStatusLockAsync(indexerId, () => RecordGrabCoreAsync(indexerId));

    public Task RecordQueryFailureAsync(int indexerId, string reason) =>
        WithStatusLockAsync(indexerId, () => RecordQueryFailureCoreAsync(indexerId, reason));

    public Task RecordGrabFailureAsync(int indexerId, string reason) =>
        WithStatusLockAsync(indexerId, () => RecordGrabFailureCoreAsync(indexerId, reason));

    public Task RecordConnectionErrorAsync(int indexerId, string reason) =>
        WithStatusLockAsync(indexerId, () => RecordConnectionErrorCoreAsync(indexerId, reason));

    public Task RecordRateLimitedAsync(int indexerId, TimeSpan? retryAfter = null) =>
        WithStatusLockAsync(indexerId, () => RecordRateLimitedCoreAsync(indexerId, retryAfter));

    /// <summary>
    /// Get or create status for an indexer
    /// </summary>
    private async Task<IndexerStatus> GetOrCreateStatusCoreAsync(int indexerId)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var status = await db.IndexerStatuses
            .FirstOrDefaultAsync(s => s.IndexerId == indexerId);

        if (status == null)
        {
            status = new IndexerStatus
            {
                IndexerId = indexerId,
                HourResetTime = DateTime.UtcNow.AddHours(1)
            };
            db.IndexerStatuses.Add(status);
            await db.SaveChangesAsync();
        }

        return status;
    }

    /// <summary>
    /// Check if an indexer is available for querying (searching/RSS)
    /// Uses QueryDisabledUntil for query-specific backoff
    /// </summary>
    private async Task<(bool IsAvailable, string? Reason)> IsIndexerAvailableCoreAsync(int indexerId)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var status = await db.IndexerStatuses
            .FirstOrDefaultAsync(s => s.IndexerId == indexerId);

        if (status == null)
        {
            status = new IndexerStatus
            {
                IndexerId = indexerId,
                HourResetTime = DateTime.UtcNow.AddHours(1)
            };
            db.IndexerStatuses.Add(status);
            await db.SaveChangesAsync();
        }

        var indexer = await db.Indexers.FindAsync(indexerId);

        if (indexer == null || !indexer.Enabled)
        {
            return (false, "Indexer is disabled");
        }

        // Check query-specific backoff first (new separate tracking)
        if (status.QueryDisabledUntil.HasValue && status.QueryDisabledUntil.Value > DateTime.UtcNow)
        {
            var remaining = status.QueryDisabledUntil.Value - DateTime.UtcNow;
            return (false, $"Temporarily disabled for {remaining.TotalMinutes:F0} minutes after {status.QueryFailures} query failures");
        }

        // Legacy: Check if temporarily disabled due to failures (for backward compatibility)
        if (status.DisabledUntil.HasValue && status.DisabledUntil.Value > DateTime.UtcNow)
        {
            var remaining = status.DisabledUntil.Value - DateTime.UtcNow;
            return (false, $"Temporarily disabled for {remaining.TotalMinutes:F0} minutes after {status.ConsecutiveFailures} consecutive failures");
        }

        // Check if rate limited by HTTP 429
        if (status.RateLimitedUntil.HasValue && status.RateLimitedUntil.Value > DateTime.UtcNow)
        {
            var remaining = status.RateLimitedUntil.Value - DateTime.UtcNow;
            return (false, $"Rate limited by indexer for {remaining.TotalSeconds:F0} seconds");
        }

        // Reset hourly counters if needed
        if (!status.HourResetTime.HasValue || DateTime.UtcNow >= status.HourResetTime.Value)
        {
            status.QueriesThisHour = 0;
            status.GrabsThisHour = 0;
            status.HourResetTime = DateTime.UtcNow.AddHours(1);
            await db.SaveChangesAsync();
        }

        // Check query limit
        if (indexer.QueryLimit.HasValue && status.QueriesThisHour >= indexer.QueryLimit.Value)
        {
            var resetIn = status.HourResetTime.HasValue ? status.HourResetTime.Value - DateTime.UtcNow : TimeSpan.Zero;
            return (false, $"Query limit ({indexer.QueryLimit}) reached. Resets in {resetIn.TotalMinutes:F0} minutes");
        }

        return (true, null);
    }

    /// <summary>
    /// Check if an indexer is available for grabbing (downloading).
    /// Separate from query availability — grab failures shouldn't prevent searching.
    /// </summary>
    private async Task<(bool IsAllowed, string? Reason)> CanGrabCoreAsync(int indexerId)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var status = await db.IndexerStatuses
            .FirstOrDefaultAsync(s => s.IndexerId == indexerId);

        if (status == null)
        {
            status = new IndexerStatus
            {
                IndexerId = indexerId,
                HourResetTime = DateTime.UtcNow.AddHours(1)
            };
            db.IndexerStatuses.Add(status);
            await db.SaveChangesAsync();
        }

        var indexer = await db.Indexers.FindAsync(indexerId);

        if (indexer == null || !indexer.Enabled)
        {
            return (false, "Indexer is disabled");
        }

        // Check grab-specific backoff (new separate tracking)
        if (status.GrabDisabledUntil.HasValue && status.GrabDisabledUntil.Value > DateTime.UtcNow)
        {
            var remaining = status.GrabDisabledUntil.Value - DateTime.UtcNow;
            return (false, $"Grab temporarily disabled for {remaining.TotalMinutes:F0} minutes after {status.GrabFailures} grab failures");
        }

        // A 429 covers the whole indexer, not just searching. Grabs ignored it
        // and kept knocking through the exact window the indexer asked us to
        // stay away for, which is how a throttle turns into a ban.
        if (status.RateLimitedUntil.HasValue && status.RateLimitedUntil.Value > DateTime.UtcNow)
        {
            var remaining = status.RateLimitedUntil.Value - DateTime.UtcNow;
            return (false, $"Rate limited by indexer for {remaining.TotalSeconds:F0} seconds");
        }

        // Reset hourly counters if needed
        if (!status.HourResetTime.HasValue || DateTime.UtcNow >= status.HourResetTime.Value)
        {
            status.QueriesThisHour = 0;
            status.GrabsThisHour = 0;
            status.HourResetTime = DateTime.UtcNow.AddHours(1);
            await db.SaveChangesAsync();
        }

        // Check grab limit
        if (indexer.GrabLimit.HasValue && status.GrabsThisHour >= indexer.GrabLimit.Value)
        {
            var resetIn = status.HourResetTime.HasValue ? status.HourResetTime.Value - DateTime.UtcNow : TimeSpan.Zero;
            return (false, $"Grab limit ({indexer.GrabLimit}) reached. Resets in {resetIn.TotalMinutes:F0} minutes");
        }

        return (true, null);
    }

    /// <summary>
    /// Record a successful query to an indexer
    /// </summary>
    private async Task RecordSuccessCoreAsync(int indexerId, bool countQuery = true)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var status = await db.IndexerStatuses
            .FirstOrDefaultAsync(s => s.IndexerId == indexerId);

        if (status == null)
        {
            status = new IndexerStatus
            {
                IndexerId = indexerId,
                HourResetTime = DateTime.UtcNow.AddHours(1)
            };
            db.IndexerStatuses.Add(status);
        }

        // Reset query failure counters on success
        status.QueryFailures = 0;
        status.QueryDisabledUntil = null;
        status.LastQueryFailure = null;
        status.LastQueryFailureReason = null;

        // Legacy: Reset old failure counters for backward compatibility
        status.ConsecutiveFailures = 0;
        status.LastFailure = null;
        status.LastFailureReason = null;
        status.DisabledUntil = null;

        // Clear rate limiting only once it has actually elapsed. A request
        // already in flight when the 429 landed would finish, report success,
        // and wipe a backoff the indexer had just asked for.
        if (status.RateLimitedUntil.HasValue && status.RateLimitedUntil.Value <= DateTime.UtcNow)
        {
            status.RateLimitedUntil = null;
        }

        // Reset connection error tracking on success
        status.ConnectionErrors = 0;
        status.LastConnectionError = null;

        status.LastSuccess = DateTime.UtcNow;

        // Reset hourly counters if needed
        if (countQuery)
        {
            if (!status.HourResetTime.HasValue || DateTime.UtcNow >= status.HourResetTime.Value)
            {
                status.QueriesThisHour = 0;
                status.GrabsThisHour = 0;
                status.HourResetTime = DateTime.UtcNow.AddHours(1);
            }
            status.QueriesThisHour++;
        }

        await db.SaveChangesAsync();

        _logger.LogDebug("[Indexer Status] Recorded success for indexer {IndexerId}", indexerId);
    }

    private async Task<bool> RecordSavedTestSuccessCoreAsync(Indexer probed, DateTime startedAt)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var row = await db.Indexers.FirstOrDefaultAsync(i => i.Id == probed.Id);
        if (row is null || !row.Enabled
            || row.Created != probed.Created || row.LastModified != probed.LastModified
            || !SameRequestShape(probed, row))
            return false;

        var status = await db.IndexerStatuses.FirstOrDefaultAsync(s => s.IndexerId == probed.Id);
        if (HasStateNewerThan(status, startedAt))
            return false;

        await RecordSuccessCoreAsync(probed.Id, countQuery: false);
        return true;
    }

    private static bool HasStateNewerThan(IndexerStatus? status, DateTime startedAt) =>
        (status?.LastQueryFailure.HasValue == true && status.LastQueryFailure.Value > startedAt)
        || (status?.LastConnectionError.HasValue == true && status.LastConnectionError.Value > startedAt)
        || (status?.RateLimitedUntil.HasValue == true && status.RateLimitedUntil.Value > startedAt)
        || (status?.QueryDisabledUntil.HasValue == true && status.QueryDisabledUntil.Value > startedAt)
        || (status?.DisabledUntil.HasValue == true && status.DisabledUntil.Value > startedAt);

    private static bool SameRequestShape(Indexer probed, Indexer current) =>
        probed.Type == current.Type
        && string.Equals(probed.Url, current.Url, StringComparison.Ordinal)
        && string.Equals(probed.ApiPath, current.ApiPath, StringComparison.Ordinal)
        && string.Equals(probed.ApiKey, current.ApiKey, StringComparison.Ordinal)
        && string.Join(',', probed.Categories) == string.Join(',', current.Categories)
        && string.Equals(probed.AdditionalParameters, current.AdditionalParameters, StringComparison.Ordinal)
        && probed.RequestDelayMs == current.RequestDelayMs
        && probed.DisableSslCertificateValidation == current.DisableSslCertificateValidation;

    /// <summary>
    /// Record a successful grab from an indexer
    /// </summary>
    private async Task RecordGrabCoreAsync(int indexerId)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var status = await db.IndexerStatuses
            .FirstOrDefaultAsync(s => s.IndexerId == indexerId);

        if (status == null)
        {
            status = new IndexerStatus
            {
                IndexerId = indexerId,
                HourResetTime = DateTime.UtcNow.AddHours(1)
            };
            db.IndexerStatuses.Add(status);
        }

        // Reset grab failure counters on successful grab
        status.GrabFailures = 0;
        status.GrabDisabledUntil = null;
        status.LastGrabFailure = null;
        status.LastGrabFailureReason = null;

        // Reset hourly counters if needed
        if (!status.HourResetTime.HasValue || DateTime.UtcNow >= status.HourResetTime.Value)
        {
            status.QueriesThisHour = 0;
            status.GrabsThisHour = 0;
            status.HourResetTime = DateTime.UtcNow.AddHours(1);
        }
        status.GrabsThisHour++;

        await db.SaveChangesAsync();

        _logger.LogDebug("[Indexer Status] Recorded grab for indexer {IndexerId}", indexerId);
    }

    /// <summary>
    /// Record a query failure for an indexer (implements exponential backoff)
    /// Only for actual indexer errors, NOT for connection/DNS issues
    /// </summary>
    private async Task RecordQueryFailureCoreAsync(int indexerId, string reason, bool countQuery = true)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var status = await db.IndexerStatuses
            .FirstOrDefaultAsync(s => s.IndexerId == indexerId);

        if (status == null)
        {
            status = new IndexerStatus
            {
                IndexerId = indexerId,
                HourResetTime = DateTime.UtcNow.AddHours(1)
            };
            db.IndexerStatuses.Add(status);
        }

        status.QueryFailures++;
        status.LastQueryFailure = DateTime.UtcNow;
        status.LastQueryFailureReason = reason;

        // A failed query still consumed a request. Counting only successes let
        // an indexer with a query limit be hit well past it.
        if (countQuery)
        {
            if (!status.HourResetTime.HasValue || DateTime.UtcNow >= status.HourResetTime.Value)
            {
                status.QueriesThisHour = 0;
                status.GrabsThisHour = 0;
                status.HourResetTime = DateTime.UtcNow.AddHours(1);
            }
            status.QueriesThisHour++;
        }

        // Calculate backoff duration using exponential backoff
        var backoffIndex = Math.Min(status.QueryFailures - 1, BackoffDurations.Length - 1);
        var backoffDuration = BackoffDurations[backoffIndex];

        // During startup grace period, limit backoff to prevent over-penalizing indexers
        if (IsInStartupGracePeriod && backoffDuration > MaxBackoffDuringStartup)
        {
            _logger.LogInformation("[Indexer Status] Startup grace period active - limiting query backoff from {Original} to {Limited}",
                backoffDuration, MaxBackoffDuringStartup);
            backoffDuration = MaxBackoffDuringStartup;
        }

        status.QueryDisabledUntil = DateTime.UtcNow.Add(backoffDuration);

        await db.SaveChangesAsync();

        _logger.LogWarning("[Indexer Status] Indexer {IndexerId} query failure #{FailureCount}: {Reason}. Query disabled until {DisabledUntil} ({Duration} backoff)",
            indexerId, status.QueryFailures, reason, status.QueryDisabledUntil, backoffDuration);
    }

    /// <summary>
    /// Record a grab failure for an indexer (separate from query failures).
    /// Grab failures shouldn't prevent searching.
    /// </summary>
    private async Task RecordGrabFailureCoreAsync(int indexerId, string reason)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var status = await db.IndexerStatuses
            .FirstOrDefaultAsync(s => s.IndexerId == indexerId);

        if (status == null)
        {
            status = new IndexerStatus
            {
                IndexerId = indexerId,
                HourResetTime = DateTime.UtcNow.AddHours(1)
            };
            db.IndexerStatuses.Add(status);
        }

        status.GrabFailures++;
        status.LastGrabFailure = DateTime.UtcNow;
        status.LastGrabFailureReason = reason;

        // A failed grab still consumed a request against the grab limit.
        if (!status.HourResetTime.HasValue || DateTime.UtcNow >= status.HourResetTime.Value)
        {
            status.QueriesThisHour = 0;
            status.GrabsThisHour = 0;
            status.HourResetTime = DateTime.UtcNow.AddHours(1);
        }
        status.GrabsThisHour++;

        // Calculate backoff duration using exponential backoff
        var backoffIndex = Math.Min(status.GrabFailures - 1, BackoffDurations.Length - 1);
        var backoffDuration = BackoffDurations[backoffIndex];

        // During startup grace period, limit backoff
        if (IsInStartupGracePeriod && backoffDuration > MaxBackoffDuringStartup)
        {
            _logger.LogInformation("[Indexer Status] Startup grace period active - limiting grab backoff from {Original} to {Limited}",
                backoffDuration, MaxBackoffDuringStartup);
            backoffDuration = MaxBackoffDuringStartup;
        }

        status.GrabDisabledUntil = DateTime.UtcNow.Add(backoffDuration);

        await db.SaveChangesAsync();

        _logger.LogWarning("[Indexer Status] Indexer {IndexerId} grab failure #{FailureCount}: {Reason}. Grab disabled until {DisabledUntil} ({Duration} backoff)",
            indexerId, status.GrabFailures, reason, status.GrabDisabledUntil, backoffDuration);
    }

    /// <summary>
    /// Record a connection error (DNS, timeout, network issues).
    /// Connection errors don't escalate backoff — they're likely user network
    /// issues, not indexer problems.
    /// </summary>
    private async Task RecordConnectionErrorCoreAsync(int indexerId, string reason, bool countQuery = true)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var status = await db.IndexerStatuses
            .FirstOrDefaultAsync(s => s.IndexerId == indexerId);

        if (status == null)
        {
            status = new IndexerStatus
            {
                IndexerId = indexerId,
                HourResetTime = DateTime.UtcNow.AddHours(1)
            };
            db.IndexerStatuses.Add(status);
        }

        status.ConnectionErrors++;
        status.LastConnectionError = DateTime.UtcNow;

        // The request went out even though it never landed, so it counts.
        if (countQuery)
        {
            if (!status.HourResetTime.HasValue || DateTime.UtcNow >= status.HourResetTime.Value)
            {
                status.QueriesThisHour = 0;
                status.GrabsThisHour = 0;
                status.HourResetTime = DateTime.UtcNow.AddHours(1);
            }
            status.QueriesThisHour++;
        }

        await db.SaveChangesAsync();

        // Only log as info, don't disable the indexer - this is likely a user network issue
        _logger.LogInformation("[Indexer Status] Indexer {IndexerId} connection error #{Count}: {Reason}. Not escalating backoff (likely user network issue)",
            indexerId, status.ConnectionErrors, reason);
    }

    /// <summary>
    /// Record a failure for an indexer (legacy method for backward compatibility)
    /// Routes to appropriate new method based on error type
    /// </summary>
    public Task RecordFailureAsync(int indexerId, string reason) =>
        RecordFailureCoreAsync(indexerId, reason, countQuery: true);

    public Task RecordFailureHealthAsync(int indexerId, string reason) =>
        RecordFailureCoreAsync(indexerId, reason, countQuery: false);

    private async Task RecordFailureCoreAsync(int indexerId, string reason, bool countQuery)
    {
        // Detect connection errors and route appropriately
        var reasonLower = reason.ToLowerInvariant();
        if (reasonLower.Contains("dns") ||
            reasonLower.Contains("nameresolution") ||
            reasonLower.Contains("timeout") ||
            reasonLower.Contains("connection refused") ||
            reasonLower.Contains("network") ||
            reasonLower.Contains("socket"))
        {
            if (countQuery) await RecordConnectionErrorAsync(indexerId, reason);
            else await RecordConnectionErrorHealthAsync(indexerId, reason);
            return;
        }

        // Default to query failure for other errors
        if (countQuery) await RecordQueryFailureAsync(indexerId, reason);
        else await RecordQueryFailureHealthAsync(indexerId, reason);
    }

    /// <summary>
    /// Record HTTP 429 rate limit response.
    /// Uses ONLY Retry-After — does not add exponential backoff on top.
    /// </summary>
    private async Task RecordRateLimitedCoreAsync(int indexerId, TimeSpan? retryAfter = null)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var status = await db.IndexerStatuses
            .FirstOrDefaultAsync(s => s.IndexerId == indexerId);

        if (status == null)
        {
            status = new IndexerStatus
            {
                IndexerId = indexerId,
                HourResetTime = DateTime.UtcNow.AddHours(1)
            };
            db.IndexerStatuses.Add(status);
        }

        // Use Retry-After if provided, otherwise default to 5 minutes.
        // ONLY Retry-After — no additional exponential backoff on top.
        var waitTime = retryAfter ?? TimeSpan.FromMinutes(5);

        // Bound untrusted retry times without retrying before a shorter server deadline.
        if (waitTime > TimeSpan.FromDays(1))
        {
            waitTime = TimeSpan.FromDays(1);
        }

        var now = DateTime.UtcNow;
        var requestedUntil = now.Add(waitTime);
        // Keep the longest deadline when in-flight requests finish out of order.
        if (!status.RateLimitedUntil.HasValue || status.RateLimitedUntil.Value < requestedUntil)
        {
            status.RateLimitedUntil = requestedUntil;
        }

        await db.SaveChangesAsync();

        _logger.LogWarning("[Indexer Status] Indexer {IndexerId} rate limited (HTTP 429). Retry after {WaitTime} (using Retry-After only, no extra backoff)",
            indexerId, status.RateLimitedUntil.Value - now);
    }

    /// <summary>
    /// Get all indexers with their availability status
    /// </summary>
    public async Task<List<(Indexer Indexer, bool IsAvailable, string? Reason)>> GetAllIndexerStatusesAsync()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var indexers = await db.Indexers
            .Include(i => i.Status)
            .ToListAsync();

        var results = new List<(Indexer, bool, string?)>();

        foreach (var indexer in indexers)
        {
            var (isAvailable, reason) = await IsIndexerAvailableAsync(indexer.Id);
            results.Add((indexer, isAvailable, reason));
        }

        return results;
    }

    /// <summary>
    /// Get delay before querying an indexer (respects RequestDelayMs)
    /// </summary>
    public async Task<int> GetRequestDelayAsync(int indexerId)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var indexer = await db.Indexers.FindAsync(indexerId);
        return indexer?.RequestDelayMs ?? 0;
    }

    /// <summary>
    /// Clear failure history for an indexer (manual reset)
    /// </summary>
    public async Task ClearFailureHistoryAsync(int indexerId)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var status = await db.IndexerStatuses
            .FirstOrDefaultAsync(s => s.IndexerId == indexerId);

        if (status == null)
        {
            return; // Nothing to clear
        }

        // Clear query failures
        status.QueryFailures = 0;
        status.QueryDisabledUntil = null;
        status.LastQueryFailure = null;
        status.LastQueryFailureReason = null;

        // Clear grab failures
        status.GrabFailures = 0;
        status.GrabDisabledUntil = null;
        status.LastGrabFailure = null;
        status.LastGrabFailureReason = null;

        // Clear legacy failures
        status.ConsecutiveFailures = 0;
        status.LastFailure = null;
        status.LastFailureReason = null;
        status.DisabledUntil = null;

        // Clear rate limiting
        status.RateLimitedUntil = null;

        // Clear connection errors
        status.ConnectionErrors = 0;
        status.LastConnectionError = null;

        await db.SaveChangesAsync();

        _logger.LogInformation("[Indexer Status] Cleared all failure history for indexer {IndexerId}", indexerId);
    }

    /// <summary>
    /// Clear rate limits for all indexers (manual reset)
    /// </summary>
    public async Task<int> ClearAllRateLimitsAsync()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var rateLimitedStatuses = await db.IndexerStatuses
            .Where(s => s.RateLimitedUntil != null || s.DisabledUntil != null ||
                        s.QueryDisabledUntil != null || s.GrabDisabledUntil != null)
            .ToListAsync();

        foreach (var status in rateLimitedStatuses)
        {
            // Clear all backoffs
            status.QueryFailures = 0;
            status.QueryDisabledUntil = null;
            status.GrabFailures = 0;
            status.GrabDisabledUntil = null;
            status.ConsecutiveFailures = 0;
            status.DisabledUntil = null;
            status.RateLimitedUntil = null;
            status.ConnectionErrors = 0;
        }

        await db.SaveChangesAsync();

        _logger.LogInformation("[Indexer Status] Cleared rate limits and backoffs for {Count} indexers", rateLimitedStatuses.Count);
        return rateLimitedStatuses.Count;
    }

    /// <summary>
    /// Get time remaining until indexer is available for queries
    /// </summary>
    public async Task<TimeSpan?> GetTimeUntilAvailableAsync(int indexerId)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var status = await db.IndexerStatuses
            .FirstOrDefaultAsync(s => s.IndexerId == indexerId);

        if (status == null)
        {
            return null; // No status = available
        }

        var queryDisabledRemaining = status.QueryDisabledUntil.HasValue
            ? status.QueryDisabledUntil.Value - DateTime.UtcNow
            : TimeSpan.Zero;

        var disabledRemaining = status.DisabledUntil.HasValue
            ? status.DisabledUntil.Value - DateTime.UtcNow
            : TimeSpan.Zero;

        var rateLimitRemaining = status.RateLimitedUntil.HasValue
            ? status.RateLimitedUntil.Value - DateTime.UtcNow
            : TimeSpan.Zero;

        var maxRemaining = new[] { queryDisabledRemaining, disabledRemaining, rateLimitRemaining }.Max();

        return maxRemaining > TimeSpan.Zero ? maxRemaining : null;
    }

    /// <summary>
    /// Get time remaining until indexer is available for grabs
    /// </summary>
    public async Task<TimeSpan?> GetTimeUntilGrabAvailableAsync(int indexerId)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var status = await db.IndexerStatuses
            .FirstOrDefaultAsync(s => s.IndexerId == indexerId);

        if (status == null)
        {
            return null; // No status = available
        }

        var grabDisabledRemaining = status.GrabDisabledUntil.HasValue
            ? status.GrabDisabledUntil.Value - DateTime.UtcNow
            : TimeSpan.Zero;

        return grabDisabledRemaining > TimeSpan.Zero ? grabDisabledRemaining : null;
    }
}

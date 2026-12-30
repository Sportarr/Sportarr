using Sportarr.Api.Data;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;
using Sportarr.Api.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Sportarr.Api.Services;

/// <summary>
/// Automatic search and download service for monitored events.
/// Implements the search → select → download pipeline.
/// Includes concurrent event search limiting (max 3) to prevent indexer rate limiting.
/// </summary>
public class AutomaticSearchService : IAutomaticSearchService
{
    private readonly SportarrDbContext _db;
    private readonly IndexerSearchService _indexerSearchService;
    private readonly DownloadClientService _downloadClientService;
    private readonly EventQueryService _eventQueryService;
    private readonly DelayProfileService _delayProfileService;
    private readonly ReleaseMatchingService _releaseMatchingService;
    private readonly ConfigService _configService;
    private readonly ReleaseCacheService _releaseCacheService;
    private readonly ReleaseMatchScorer _releaseMatchScorer;
    private readonly SearchResultCache _searchResultCache;
    private readonly ReleaseEvaluator _releaseEvaluator;
    private readonly ReleaseProfileService _releaseProfileService;
    private readonly EventPartDetector _partDetector;
    private readonly NotificationService _notificationService;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AutomaticSearchService> _logger;
    private readonly SearchHistoryService? _searchHistory;

    // Max 3 concurrent event searches to prevent overwhelming indexers
    private static readonly SemaphoreSlim _eventSearchSemaphore = new(3, 3);

    // Delay between starting new event searches when processing many events
    private const int EventSearchDelayMs = 3000;

    public AutomaticSearchService(
        SportarrDbContext db,
        IndexerSearchService indexerSearchService,
        DownloadClientService downloadClientService,
        EventQueryService eventQueryService,
        DelayProfileService delayProfileService,
        ReleaseMatchingService releaseMatchingService,
        ConfigService configService,
        ReleaseCacheService releaseCacheService,
        ReleaseMatchScorer releaseMatchScorer,
        SearchResultCache searchResultCache,
        ReleaseEvaluator releaseEvaluator,
        ReleaseProfileService releaseProfileService,
        EventPartDetector partDetector,
        NotificationService notificationService,
        IServiceScopeFactory scopeFactory,
        ILogger<AutomaticSearchService> logger,
        SearchHistoryService? searchHistory = null)
    {
        _db = db;
        _scopeFactory = scopeFactory;
        _searchHistory = searchHistory;
        _indexerSearchService = indexerSearchService;
        _downloadClientService = downloadClientService;
        _eventQueryService = eventQueryService;
        _delayProfileService = delayProfileService;
        _releaseMatchingService = releaseMatchingService;
        _configService = configService;
        _releaseCacheService = releaseCacheService;
        _releaseMatchScorer = releaseMatchScorer;
        _searchResultCache = searchResultCache;
        _releaseEvaluator = releaseEvaluator;
        _releaseProfileService = releaseProfileService;
        _partDetector = partDetector;
        _notificationService = notificationService;
        _logger = logger;
    }

    /// <summary>
    /// Automatically search and download for a specific event (universal for all sports)
    /// </summary>
    /// <param name="eventId">The event ID to search for</param>
    /// <param name="qualityProfileId">Optional quality profile ID</param>
    /// <param name="part">Optional multi-part episode segment (e.g., "Early Prelims", "Prelims", "Main Card")</param>
    /// <param name="isManualSearch">If true, bypasses monitored check and retry backoff (user-initiated search)</param>
    public async Task<AutomaticSearchResult> SearchAndDownloadEventAsync(int eventId, int? qualityProfileId = null, string? part = null, bool isManualSearch = false)
    {
        var trace = new SearchTrace(DateTime.UtcNow);
        var result = await SearchAndDownloadEventCoreAsync(eventId, qualityProfileId, part, isManualSearch, trace);
        if (trace.Started && _searchHistory != null)
            await _searchHistory.RecordAsync(eventId, isManualSearch, result, trace);
        return result;
    }

    private async Task<AutomaticSearchResult> SearchAndDownloadEventCoreAsync(int eventId, int? qualityProfileId,
        string? part, bool isManualSearch, SearchTrace trace)
    {
        var result = new AutomaticSearchResult { EventId = eventId };
        var searchType = isManualSearch ? "Manual Search" : "Automatic Search";

        try
        {
            // Load config for multi-part episode setting and queue threshold
            var config = await _configService.GetConfigAsync();
            var fullEventUpper = EventPartDetector.FullEventSegmentName.ToUpperInvariant();

            // QUEUE THRESHOLD CHECK
            // For automatic searches, check if download queue exceeds threshold
            // This prevents overwhelming download clients and indexers
            if (!isManualSearch)
            {
                if (config.MaxDownloadQueueSize > 0)
                {
                    var activeDownloads = await _db.DownloadQueue
                        .CountAsync(d => d.Status == DownloadStatus.Queued ||
                                        d.Status == DownloadStatus.Downloading);

                    if (activeDownloads >= config.MaxDownloadQueueSize)
                    {
                        result.Success = false;
                        result.Message = $"Queue threshold reached ({activeDownloads}/{config.MaxDownloadQueueSize}). Pausing automatic searches.";
                        _logger.LogInformation("[{SearchType}] Queue threshold reached ({Active}/{Max}). Skipping search for event {EventId}",
                            searchType, activeDownloads, config.MaxDownloadQueueSize, eventId);
                        return result;
                    }
                }
            }

            // Get event with the bound RootFolder eagerly so the grab path
            // below can resolve a per-root DefaultDownloadClientCategory
            // override without a follow-up query.
            var evt = await _db.Events
                .Include(e => e.HomeTeam)
                .Include(e => e.AwayTeam)
                .Include(e => e.League)
                .ThenInclude(l => l!.RootFolder)
                .FirstOrDefaultAsync(e => e.Id == eventId);
            if (evt == null)
            {
                result.Success = false;
                result.Message = "Event not found";
                return result;
            }

            // A "Full Event" event is one file, so it searches as if parts were off.
            var usesParts = EventPartDetector.UsesParts(config.EnableMultiPartEpisodes, evt);

            if (!usesParts ||
                !EventPartDetector.EventUsesMultiPart(evt.Title, evt.Sport ?? string.Empty, evt.League?.Name))
            {
                part = null;
            }
            else
            {
                // Main Card and Main Show are one segment. Use the name this event defines.
                part = EventPartDetector.CanonicalPartName(part, evt.Sport, evt.Title, evt.League?.Name);
            }

            // A "Full Event" request searches the whole event of a part event.
            // It searches as if parts were off, so part releases are rejected.
            // The grab is filed as the whole event.
            var wholeEventRequest = part != null && EventPartDetector.IsFullEvent(part);
            if (wholeEventRequest)
            {
                part = null;
                usesParts = false;
            }

            // PER-LEAGUE AUTOMATIC ACQUISITION WINDOWS (issue #281). Event
            // age, not release publish age, and a manual search is the user's
            // own decision, so only automatic searches pass through the gate.
            // The trace starts here so the refusal lands in search history
            // with the plain reason instead of vanishing. The side is the
            // file state of what is searched, the same per-part logic the
            // release-level filter below uses: a named part is judged by its
            // own held file, and a partless search over a multi-part event
            // that already holds files can still fill missing parts, so it
            // is refused only when both windows refuse.
            if (!isManualSearch)
            {
                string? policyRefusal;
                if (!string.IsNullOrEmpty(part))
                {
                    var gateHeldFiles = await _db.EventFiles.AsNoTracking().HeldFiles(eventId).ToListAsync();
                    var gatePartHasFile = HeldFileForPart(gateHeldFiles, part, evt) != null
                        || gateHeldFiles.Any(EventPartDetector.IsWholeEventFile);
                    policyRefusal = Helpers.AutomaticAcquisitionPolicy.RefusalReason(
                        evt.League, evt.EventDate, gatePartHasFile, DateTime.UtcNow);
                }
                else if (!evt.HasFile || !usesParts ||
                    !EventPartDetector.EventUsesMultiPart(evt.Title, evt.Sport ?? string.Empty, evt.League?.Name))
                {
                    // Nothing is held, or the event is one file: the
                    // aggregate state picks the side.
                    policyRefusal = Helpers.AutomaticAcquisitionPolicy.RefusalReason(
                        evt.League, evt.EventDate, evt.HasFile, DateTime.UtcNow);
                }
                else
                {
                    var missingRefusal = Helpers.AutomaticAcquisitionPolicy.RefusalReason(
                        evt.League, evt.EventDate, hasFile: false, DateTime.UtcNow);
                    var upgradeRefusal = Helpers.AutomaticAcquisitionPolicy.RefusalReason(
                        evt.League, evt.EventDate, hasFile: true, DateTime.UtcNow);
                    policyRefusal = missingRefusal != null && upgradeRefusal != null ? upgradeRefusal : null;
                }

                if (policyRefusal != null)
                {
                    result.Success = false;
                    result.Message = policyRefusal;
                    trace.Start(evt.Title, part);
                    _logger.LogInformation("[{SearchType}] Skipping {Title}: {Reason}",
                        searchType, evt.Title, policyRefusal);
                    return result;
                }
            }

            // MONITORED CHECK: Only applies to automatic background searches
            // Manual searches (user clicking search button) should always work
            // Individual event monitoring takes precedence over league monitoring
            if (!isManualSearch)
            {
                // Check if event is unmonitored
                // NOTE: We check event first because users can manually monitor individual events
                // even when the league itself is unmonitored (no teams selected)
                if (!evt.Monitored)
                {
                    result.Success = false;
                    result.Message = "Event is unmonitored (skipped by automatic search)";
                    _logger.LogInformation("[{SearchType}] Skipping unmonitored event: {Title}", searchType, evt.Title);
                    return result;
                }

                // Postponed / cancelled events never appear in indexer results
                // and aren't missing — never search for them automatically.
                if (IsUnsearchableStatus(evt.Status))
                {
                    result.Success = false;
                    result.Message = $"Event is {evt.Status?.ToLowerInvariant()} (skipped by automatic search)";
                    _logger.LogInformation("[{SearchType}] Skipping {Status} event: {Title}", searchType, evt.Status, evt.Title);
                    return result;
                }

                // If event IS monitored, we proceed regardless of league status
                // This allows users to manually monitor specific events even when no teams are selected
                if (evt.League != null && !evt.League.Monitored)
                {
                    _logger.LogInformation("[{SearchType}] Event is individually monitored (league unmonitored): {Title}",
                        searchType, evt.Title);
                }
            }

            if (isManualSearch && !evt.Monitored)
            {
                _logger.LogInformation("[{SearchType}] Processing unmonitored event (manual search): {Title}", searchType, evt.Title);
            }

            // PRE-EVENT CHECK: don't search until the event has actually started.
            // Media literally cannot exist before the event begins; searching earlier
            // just burns indexer API calls. Manual searches bypass entirely.
            // (Pre-event scene fakes are rejected at the release level by their
            //  PublishDate vs evt.EventDate comparison; we don't need an extra
            //  airdate-grace gate here since events have wildly variable durations.)
            if (!isManualSearch && DateTime.UtcNow < evt.EventDate)
            {
                result.Success = false;
                result.Message = $"Event hasn't started yet (begins {evt.EventDate:yyyy-MM-dd HH:mm} UTC). Automatic search skipped.";
                _logger.LogInformation("[{SearchType}] Skipping pre-event search: {Title} (starts: {Date} UTC)",
                    searchType, evt.Title, evt.EventDate.ToString("yyyy-MM-dd HH:mm"));
                return result;
            }

            // Check for recent failed downloads - prevent immediate re-attempts.
            // Retry backoff: don't hammer failed downloads.
            // NOTE: Manual searches bypass this check - user explicitly wants to retry
            DownloadQueueItem? recentFailedDownload = null;
            var partlessMultiPartRequest = string.IsNullOrEmpty(part) && usesParts &&
                EventPartDetector.EventUsesMultiPart(evt.Title, evt.Sport ?? string.Empty, evt.League?.Name);
            if (!isManualSearch && !partlessMultiPartRequest)
            {
                recentFailedDownload = await DownloadRetryState.LatestFailureAsync(_db, eventId, part);

                if (recentFailedDownload != null)
                {
                    var retryBlockReason = Helpers.DownloadFailurePolicy.AutomaticRetryBlockReason(
                        recentFailedDownload, config);
                    if (retryBlockReason != null)
                    {
                        result.Success = false;
                        result.Message = retryBlockReason;
                        _logger.LogInformation("[{SearchType}] Skipping {Title}: {Reason}",
                            searchType, evt.Title, retryBlockReason);
                        return result;
                    }

                    // User-configurable exponential backoff via Config.AutoSearchRetryBackoffMinutes
                    // (CSV like "30,60,120,240,480"). The last entry is reused once exhausted.
                    var retryDelays = ParseRetryBackoff(config.AutoSearchRetryBackoffMinutes);
                    var currentRetryCount = recentFailedDownload.RetryCount ?? 0;
                    var delayMinutes = currentRetryCount < retryDelays.Length ? retryDelays[currentRetryCount] : retryDelays[^1];
                    var nextRetryTime = (recentFailedDownload.FailedAt ?? recentFailedDownload.LastUpdate ?? recentFailedDownload.Added).AddMinutes(delayMinutes);

                    if (DateTime.UtcNow < nextRetryTime)
                    {
                        var waitTime = nextRetryTime - DateTime.UtcNow;
                        result.Success = false;
                        result.Message = $"Recent failed download - retry #{currentRetryCount + 1} available in {Math.Ceiling(waitTime.TotalMinutes)} minutes";
                        _logger.LogInformation("[{SearchType}] Skipping {Title} - recent failed download (retry #{Retry} in {Minutes} minutes)",
                            searchType, evt.Title, currentRetryCount + 1, Math.Ceiling(waitTime.TotalMinutes));
                        return result;
                    }

                    _logger.LogInformation("[{SearchType}] Retry #{Retry} for {Title} after {Delay} minute backoff",
                        searchType, currentRetryCount + 1, evt.Title, delayMinutes);
                }
            }
            else if (isManualSearch && !partlessMultiPartRequest)
            {
                // For manual searches, still get the failed download for retry count tracking
                recentFailedDownload = await DownloadRetryState.LatestFailureAsync(_db, eventId, part);
            }

            // An event that is already downloading is not missing, however long
            // the download takes. RSS sync has always checked this before
            // grabbing (RssSyncService, "Better or equal release already
            // queued"), and the scheduled searches did not, so a large event
            // still transferring stayed a missing candidate and every pass
            // grabbed another release for it (issue #194). The anti-churn guard
            // could not catch that: each grab was a different release.
            // A manual search is the user asking on purpose, so it still runs.
            if (!isManualSearch)
            {
                var isFullEventRequest = EventPartDetector.IsFullEvent(part);
                var activeDownload = await _db.DownloadQueue
                    .Where(d => d.EventId == eventId &&
                                ActiveDownloadGate.InFlightStatuses.Contains(d.Status))
                    .Where(d => isFullEventRequest
                        ? d.Part == null || d.Part == "" || d.Part.ToUpper() == fullEventUpper
                        : d.Part == part)
                    .OrderByDescending(d => d.LastUpdate)
                    .FirstOrDefaultAsync();

                if (activeDownload != null)
                {
                    result.Success = false;
                    result.Message = $"Already downloading '{activeDownload.Title}' for this event ({activeDownload.Status})";
                    _logger.LogInformation(
                        "[{SearchType}] Skipping {Title} - '{Release}' is already {Status} for this event",
                        searchType, evt.Title, activeDownload.Title, activeDownload.Status);
                    return result;
                }
            }

            var searchTarget = part != null ? $"{evt.Title} ({part})" : evt.Title;
            _logger.LogInformation("[Automatic Search] Starting search for event: {Title} ({Sport})",
                searchTarget, evt.Sport);
            trace.Start(evt.Title, part);

            // Load related entities for query building (universal - league/teams used for all sports)
            await _db.Entry(evt).Reference(e => e.HomeTeam).LoadAsync();
            await _db.Entry(evt).Reference(e => e.AwayTeam).LoadAsync();
            await _db.Entry(evt).Reference(e => e.League).LoadAsync();

            // Resolve quality profile BEFORE searching so custom formats are applied during evaluation.
            // Without this, cached and live search results skip custom format scoring entirely.
            // Fallback chain: provided ID → event's profile → league's profile → default,
            // through the same resolver RSS sync and the reaper use. Taking the
            // event's id on trust handed a profile that no longer exists down to
            // the evaluator, which then graded with no profile at all: no
            // allowed-quality gate, no minimum format score, no size check,
            // while the selection step below resolved the league's profile and
            // gated by that.
            //
            // A supplied id is checked too. Three callers pre-resolve the
            // event's or league's id themselves and pass it in, and a deleted
            // profile is freely reachable because nothing clears those ids
            // when a profile goes, so the same dangling id arrived here as a
            // "provided" one and was trusted just the same.
            var profiles = await _db.QualityProfiles.ToListAsync();
            if (!qualityProfileId.HasValue || profiles.All(p => p.Id != qualityProfileId.Value))
            {
                qualityProfileId = RssSyncService.ResolveQualityProfile(evt, profiles)?.Id;
            }
            trace.QualityProfile = profiles.FirstOrDefault(p => p.Id == qualityProfileId)?.Name;

            // No quality profile anywhere = nothing to evaluate releases against.
            // Abort cleanly so we don't run a search whose results can never be approved
            // (custom format scoring is skipped without a profile, and the user almost
            // certainly hasn't finished setup).
            if (!qualityProfileId.HasValue)
            {
                result.Success = false;
                result.Message = "No quality profile configured. Add at least one quality profile under Settings -> Profiles.";
                _logger.LogWarning("[{SearchType}] Aborting search for {Title}: no quality profile configured",
                    searchType, evt.Title);
                return result;
            }

            // Build queries WITH the part included for accurate results
            // Indexers return different results: "UFC 299" vs "UFC 299 Prelims"
            // Pass league's custom search template if available
            var customTemplate = evt.League?.SearchQueryTemplate;
            var hasCustomTemplates = SearchTemplateList.Parse(customTemplate).Count > 0;
            var queries = _eventQueryService.BuildEventQueries(evt, part, customTemplate);
            var metadataProbe = hasCustomTemplates ? null : _eventQueryService.BuildMetadataTitleProbe(evt, queries);

            _logger.LogInformation("[Automatic Search] Built {Count} prioritized queries for {Sport}{PartInfo}{TemplateInfo}",
                queries.Count, evt.Sport, part != null ? $" (Part: {part})" : "",
                !string.IsNullOrEmpty(customTemplate) ? " (using custom template)" : "");

            // Reuse a complete source request for repeated searches of this event.
            var allReleases = new List<ReleaseSearchResult>();
            trace.TrackReleases(() => allReleases);
            var seenGuids = new HashSet<string>();
            var primaryQuery = queries.FirstOrDefault();
            bool usedCache = false;
            var searchComplete = true;
            var searchCacheable = true;
            DateTimeOffset? cacheExpiresAt = null;
            var sportarrId = Helpers.SportarrIdToken.Normalize(evt.ExternalId);
            var leagueTags = evt.League?.Tags ?? new List<int>();
            // This search grabs without a user choice, so it uses only indexers with automatic search on.
            var sourceFingerprint = await _indexerSearchService.GetSearchSourceFingerprintAsync(false, leagueTags);

            // The merged answer belongs to the complete source request.
            var eventCacheScope = sportarrId == null && EventQueryService.MayUseOverflowFallback(evt, customTemplate)
                ? evt.Id : (int?)null;
            var cacheKey = SearchResultCache.RequestKey(queries, leagueTags, 100, true, sportarrId,
                sourceFingerprint, eventCacheScope);

            // Only one caller fills a given key. A fighting event searches
            // once per part and the part is not in the query, so all of its
            // parts asked for the same thing at the same moment, all missed,
            // and each ran the whole search against every indexer. The parts
            // behind the first one now find the answer waiting.
            using var fillSlot = string.IsNullOrEmpty(primaryQuery)
                ? null
                : await _searchResultCache.EnterFillAsync(cacheKey);

            if (!string.IsNullOrEmpty(primaryQuery))
            {
                var cachedResults = _searchResultCache.TryGetCached(cacheKey, config.SearchCacheDuration);
                if (cachedResults != null)
                {
                    allReleases = _searchResultCache.ToSearchResults(cachedResults);
                    searchComplete &= cachedResults.SearchComplete;
                    result.SearchDiagnostics.AddRange(cachedResults.SearchDiagnostics);
                    usedCache = true;
                    _logger.LogInformation("[Automatic Search] Using cached results for query '{Query}' ({Count} releases, cache valid for {Duration}s)",
                        primaryQuery, allReleases.Count, config.SearchCacheDuration);

                    // Re-evaluate cached releases against quality profile
                    // Cached releases have Approved=true and empty Rejections by default
                    // We must run ReleaseEvaluator to apply CF minimum score and other profile requirements
                    await ReEvaluateCachedReleasesAsync(allReleases, qualityProfileId, part, evt.Sport, usesParts, evt.Title, leagueTags,
                        allowHighlights: evt.League?.AllowHighlights ?? false,
                        leagueName: evt.League?.Name,
                        monitoredParts: evt.MonitoredParts ?? evt.League?.MonitoredParts);

                    // Pre-populate seenGuids so supplementary queries below don't re-add cached releases
                    foreach (var r in allReleases)
                        if (!string.IsNullOrEmpty(r.Guid))
                            seenGuids.Add(r.Guid);
                }
            }

            // A cached plan already includes its alternate query forms.
            var queriesToRun = usedCache ? new List<string>() : queries.ToList();

            if (queriesToRun.Any())
            {
                int queriesAttempted = 0;

                for (var queryIndex = 0; queryIndex < queriesToRun.Count; queryIndex++)
                {
                    var query = queriesToRun[queryIndex];
                    queriesAttempted++;
                    _logger.LogInformation("[Automatic Search] Trying query {Attempt}/{Total}: '{Query}'",
                        queriesAttempted, queriesToRun.Count, query);

                    // Pass part to indexer for proper filtering (with league tag-based indexer selection)
                    var outcome = await _indexerSearchService.SearchAllIndexersDetailedAsync(query, maxResultsPerIndexer: 100, qualityProfileId, part, evt.Sport, usesParts, evt.Title, leagueTags,
                        allowHighlights: evt.League?.AllowHighlights ?? false,
                        sportarrId: sportarrId,
                        interactiveSearch: false,
                        cacheSuccessfulSources: true,
                        leagueName: evt.League?.Name,
                        monitoredParts: evt.MonitoredParts ?? evt.League?.MonitoredParts);
                    var releases = outcome.Releases;
                    result.SearchDiagnostics.AddRange(outcome.Diagnostics);
                    searchComplete &= outcome.SatisfiesRequest;
                    searchCacheable &= outcome.CanCache;
                    if (outcome.CacheExpiresAt is { } expiry && (!cacheExpiresAt.HasValue || expiry < cacheExpiresAt.Value))
                        cacheExpiresAt = expiry;

                    if (queryIndex < queries.Count)
                    {
                        foreach (var fallback in _eventQueryService.BuildOverflowFallbackQueries(
                            evt, queries, outcome.Diagnostics, customTemplate))
                        {
                            if (!queriesToRun.Contains(fallback, StringComparer.OrdinalIgnoreCase))
                                queriesToRun.Add(fallback);
                        }
                    }

                    if (releases.Count == 0)
                    {
                        _logger.LogInformation("[Automatic Search] No results for query '{Query}'", query);
                    }
                    else
                    {
                        foreach (var release in releases)
                        {
                            if (string.IsNullOrEmpty(release.Guid) || seenGuids.Add(release.Guid))
                            {
                                allReleases.Add(release);
                            }
                        }

                        _logger.LogInformation("[Automatic Search] Found {Count} results so far",
                            allReleases.Count);
                    }
                }

                // Store results in cache for subsequent searches using the same query.
                // Negative caching: store even when allReleases is empty, so a season-wide click storm
                // doesn't re-query the same 20 indexers once per event for identical empty responses.
                // The cache-hit path correctly handles empty results (short-circuits to "No releases found").
                // Skip re-storing on a cache hit so the supplementary-query results don't overwrite the
                // primary-query cache entry.
                if (!usedCache && searchCacheable && !string.IsNullOrEmpty(primaryQuery))
                {
                    _searchResultCache.Store(cacheKey, allReleases, config.SearchCacheDuration,
                        searchComplete: searchComplete, diagnostics: result.SearchDiagnostics, expiresAt: cacheExpiresAt);
                    _logger.LogDebug("[Automatic Search] Cached {Count} results for query '{Query}'",
                        allReleases.Count, primaryQuery);
                }
            }

            // The gate only has to cover the fetch and the store. Held past
            // this point it would also serialise scoring, selection and the
            // download client call, so a slow grab on one part would stall
            // the parts waiting behind it for no reason. Disposing twice is
            // safe, so the using declaration stays as the failure backstop.
            fillSlot?.Dispose();
            result.SearchComplete = searchComplete;

            var knownLeagues = await LeagueMatchContext.LoadAsync(_db);
            var venueContext = await NascarVenueMatchContext.LoadAsync(_db, evt);
            IReadOnlyCollection<Event>? datePeers = null;
            if (EventDateMatchContext.ShouldLoadPeers(evt))
            {
                datePeers = await EventDateMatchContext.LoadAsync(_db, evt);
            }
            List<int>? roundRaceNumbers = null;
            if (!string.IsNullOrEmpty(evt.Round) &&
                evt.League?.Name.Contains("Supercars", StringComparison.OrdinalIgnoreCase) == true)
            {
                var roundTitles = await _db.Events
                    .AsNoTracking()
                    .Where(e => e.LeagueId == evt.LeagueId && e.Season == evt.Season && e.Round == evt.Round)
                    .Select(e => e.Title)
                    .ToListAsync();
                roundRaceNumbers = ReleaseMatchingService.RaceNumbersInTitles(roundTitles);
            }

            const int AutoGrabMinMatchScore = ReleaseMatchScorer.AutoGrabMatchScore;
            var allowMetadataProbe = true;
            async Task<List<ReleaseSearchResult>?> ValidateCandidatesAsync()
            {
                if (!allReleases.Any())
                {
                    result.Success = false;
                    result.Message = "No releases found";
                    _logger.LogWarning("[Automatic Search] No releases found for: {Title}", evt.Title);
                    return null;
                }

                result.ReleasesFound = allReleases.Count;
                _logger.LogInformation("[Automatic Search] Found {Count} total releases", allReleases.Count);

                // MONITORED-PART FILTER (part-less automatic searches of fighting events).
                // Callers like the backlog/missing search invoke this with part == null, and
                // with no specific part requested the release evaluator accepts ANY part - so
                // an unmonitored pre-lims release could be grabbed while the monitored main
                // card is ignored. When the event (or, by inheritance, its league) monitors
                // only specific parts, drop releases whose detected part is not monitored.
                // Packs and full-event releases remain eligible.
                // A user search with no part gets the same filter, because it also picks the release.
                // A search that names a part skips the filter, so any part can still be searched.
                if (string.IsNullOrEmpty(part) &&
                    usesParts && EventPartDetector.IsFightingSport(evt.Sport ?? ""))
                {
                    var effectiveMonitoredParts = evt.MonitoredParts ?? evt.League?.MonitoredParts;
                    if (!string.IsNullOrEmpty(effectiveMonitoredParts))
                    {
                        var monitoredSet = effectiveMonitoredParts
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);

                        var beforeCount = allReleases.Count;
                        allReleases = allReleases.Where(r =>
                        {
                            if (r.IsPack)
                                return true;
                            var identity = Helpers.PartIdentityResolver.Resolve(
                                null, r.Title, null, evt.Sport, evt.Title, evt.League?.Name,
                                usesParts);
                            var releasePart = EffectivePart(identity, null, evt, r.Title, false, config.AcceptAnyMonitoredPart);
                            // With the accept-any-monitored-part toggle off, the old
                            // behaviour reads an ambiguous release from the detector.
                            if (!config.AcceptAnyMonitoredPart &&
                                identity.Kind is Helpers.PartIdentityKind.Ambiguous or Helpers.PartIdentityKind.UnsupportedLabel)
                                releasePart = _partDetector.DetectPart(
                                    r.Title, evt.Sport ?? string.Empty, evt.Title, evt.League?.Name)?.SegmentName;
                            return releasePart == null || EventPartDetector.IsFullEvent(releasePart) ||
                                EventPartDetector.IsMonitored(monitoredSet, releasePart);
                        }).ToList();

                        var dropped = beforeCount - allReleases.Count;
                        if (dropped > 0)
                        {
                            _logger.LogInformation("[Automatic Search] Dropped {Dropped} release(s) for unmonitored parts (monitored: {Parts}) for: {Title}",
                                dropped, effectiveMonitoredParts, evt.Title);
                        }

                        if (allReleases.Count == 0)
                        {
                            result.Success = false;
                            result.Message = $"Only unmonitored parts available (monitored: {effectiveMonitoredParts}). Waiting for a monitored part to be released.";
                            _logger.LogInformation("[Automatic Search] No monitored-part releases yet for: {Title} (monitored: {Parts})",
                                evt.Title, effectiveMonitoredParts);
                            return null;
                        }
                    }
                }

                // MATCH SCORING: Calculate how well each release matches the event
                // This is critical for filtering out wrong releases (different games, TV shows, etc.)
                // Cached releases already have MatchScore set, but live indexer results need calculation
                var scoredCount = 0;
                foreach (var release in allReleases)
                {
                    // Only calculate if not already scored (cached releases have scores)
                    if (release.MatchScore == 0)
                    {
                        release.MatchScore = _releaseMatchScorer.CalculateMatchScore(
                            release.Title, evt, knownLeagues, part, usesParts,
                            roundRaceNumbers, venueContext, release.SportarrEventId);
                        scoredCount++;
                    }

                    // Mark releases that don't meet minimum match score as rejected
                    // This ensures they're filtered out and the rejection reason is visible
                    if (release.MatchScore < ReleaseMatchScorer.MinimumMatchScore)
                    {
                        release.Approved = false;
                        if (!release.Rejections.Contains($"Release doesn't match event (score: {release.MatchScore})"))
                        {
                            release.Rejections.Add($"Release doesn't match event (score: {release.MatchScore})");
                        }
                    }
                }

                if (scoredCount > 0)
                {
                    _logger.LogInformation("[{SearchType}] Calculated match scores for {Count} live indexer results",
                        searchType, scoredCount);

                    // Log match score distribution for debugging
                    var matchingCount = allReleases.Count(r => r.MatchScore >= ReleaseMatchScorer.MinimumMatchScore);
                    var nonMatchingCount = allReleases.Count - matchingCount;
                    if (nonMatchingCount > 0)
                    {
                        _logger.LogDebug("[{SearchType}] Match score distribution: {Matching} matching (>={MinScore}), {NonMatching} non-matching",
                            searchType, matchingCount, ReleaseMatchScorer.MinimumMatchScore, nonMatchingCount);
                    }
                }

                // BLOCKLIST CHECK: Reject releases that are in the blocklist
                // This prevents auto-grabbing releases that were previously removed/failed
                // Supports both torrent (by hash) and Usenet (by title+indexer)
                var blocklistItems = await _db.Blocklist
                    .AsNoTracking()
                    .ToListAsync();

                // Build hash set for torrent blocklist (fast lookup)
                var blocklistHashSet = new HashSet<string>(
                    blocklistItems.Where(b => !string.IsNullOrEmpty(b.TorrentInfoHash)).Select(b => b.TorrentInfoHash!),
                    StringComparer.OrdinalIgnoreCase);

                var blocklistMatcher = new BlocklistMatcher(blocklistItems);

                // Indexers that opted out of hash-based blocklist rejection
                // (RejectBlocklistedTorrentHashes = false). Title-based Usenet
                // blocking always applies.
                var hashRejectionDisabled = (await _db.Indexers
                    .Where(i => !i.RejectBlocklistedTorrentHashes)
                    .Select(i => i.Name)
                    .ToListAsync())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var blocklistedCount = 0;
                foreach (var release in allReleases)
                {
                    bool isBlocked = false;

                    // Check torrent hash blocklist
                    if (!string.IsNullOrEmpty(release.TorrentInfoHash) &&
                        blocklistHashSet.Contains(release.TorrentInfoHash) &&
                        !hashRejectionDisabled.Contains(release.Indexer ?? ""))
                    {
                        isBlocked = true;
                    }
                    else if (blocklistMatcher.MatchesTitleIdentity(
                                 release.Title, release.Indexer, release.Protocol))
                    {
                        isBlocked = true;
                    }

                    if (isBlocked)
                    {
                        release.IsBlocklisted = true;
                        release.Approved = false;
                        release.Rejections.Add("Release is blocklisted");
                        blocklistedCount++;
                    }
                }

                if (blocklistedCount > 0)
                {
                    _logger.LogInformation("[{SearchType}] {Count} releases rejected (blocklisted)", searchType, blocklistedCount);
                }

                if (metadataProbe?.StartsWith("NBA ", StringComparison.OrdinalIgnoreCase) == true)
                {
                    var validateRetrievedIdentity = await CreateIdentityValidatorAsync();
                    allowMetadataProbe = !allReleases.Any(release =>
                        !release.IsBlocklisted &&
                        release.MatchScore >= AutoGrabMinMatchScore &&
                        !validateRetrievedIdentity(release).IsHardRejection);
                }

                // RELEASE FILTERING: Use releases that passed ReleaseEvaluator validation
                // ReleaseEvaluator already handles:
                // - Part validation (Main Card vs Prelims)
                // - Size validation (min/max per quality)
                // - Quality cutoff checking
                // - Custom format minimum score
                // Releases with Approved=true and no rejections are valid candidates
                // Under source precedence a release that would replace an IPTV
                // recording isn't held to the profile's allowed qualities or
                // minimum format score.
                // Each release is judged against the file for the part it
                // would fill, found as the upgrade check below finds it: the
                // backlog searches multi-part events with no part.
                if (config.DvrReplaceRecordingsWithIndexerReleases)
                {
                    var heldFiles = await _db.EventFiles.AsNoTracking()
                        .HeldFiles(evt.Id)
                        .ToListAsync();
                    foreach (var release in allReleases)
                    {
                        var releasePart = EffectivePart(Helpers.PartIdentityResolver.Resolve(
                            part, release.Title, null, evt.Sport, evt.Title, evt.League?.Name,
                            usesParts, release.IsPack), part, evt, release.Title, release.IsPack, config.AcceptAnyMonitoredPart);
                        var heldForLift = releasePart == null
                            ? heldFiles.FirstOrDefault(EventPartDetector.IsWholeEventFile)
                            : HeldFileForPart(heldFiles, releasePart, evt);
                        if (releasePart == null && heldFiles.Any(f => f.PartName != null))
                            continue;
                        if (!string.IsNullOrEmpty(releasePart) &&
                            !EventPartDetector.IsFullEvent(releasePart) &&
                            heldFiles.Any(f => f.PartName == null))
                            continue;
                        if ((release.IsPack || EventPartDetector.IsFullEvent(releasePart)) &&
                            heldFiles.Any(f => !f.IsIptvRecording))
                            continue;
                        if (Helpers.SourcePrecedence.IndexerReleaseReplaces(config, heldForLift))
                        {
                            Helpers.SourcePrecedence.LiftQualityProfileRejections(release);
                        }
                    }
                }

                var approvedReleases = allReleases
                    .Where(r => r.Approved && !r.Rejections.Any())
                    .ToList();

                async Task<Func<ReleaseSearchResult, ReleaseMatchResult>> CreateIdentityValidatorAsync()
                {
                    var earlyReleaseLimits = await _db.Indexers
                        .Where(i => i.EarlyReleaseLimit.HasValue)
                        .Select(i => new { i.Id, i.EarlyReleaseLimit })
                        .ToDictionaryAsync(i => i.Id, i => i.EarlyReleaseLimit);

                    return release =>
                    {
                        var earlyLimit = ReleaseMatchingService.ResolveEarlyReleaseLimit(release, earlyReleaseLimits);
                        return _releaseMatchingService.ValidateRelease(release, evt, part, usesParts,
                            earlyReleaseLimitDays: earlyLimit, roundRaceNumbers: roundRaceNumbers,
                            knownLeagues: knownLeagues, datePeers: datePeers,
                            acceptAnyMonitoredPart: config.AcceptAnyMonitoredPart);
                    };
                }

                // Minimum-age filter: hold off grabbing releases that just
                // appeared at the indexer. A search the user starts skips it.
                // The rule is about timing, not about the right event.
                if (!isManualSearch && config.IndexerMinimumAgeMinutes > 0)
                {
                    var ageThreshold = DateTime.UtcNow.AddMinutes(-config.IndexerMinimumAgeMinutes);
                    var beforeAgeFilter = approvedReleases;
                    var beforeFilter = approvedReleases.Count;
                    approvedReleases = approvedReleases
                        .Where(r => r.PublishDate == default || r.PublishDate <= ageThreshold)
                        .ToList();
                    foreach (var young in beforeAgeFilter.Except(approvedReleases))
                        trace.Hold(young, $"{SearchHistoryService.MinimumAgePrefix}the minimum age is {config.IndexerMinimumAgeMinutes} minutes");
                    if (metadataProbe != null && beforeFilter > 0 && approvedReleases.Count == 0)
                    {
                        // A young wrong-event release must not suppress retrieval.
                        var validateHeldIdentity = await CreateIdentityValidatorAsync();
                        allowMetadataProbe &= !beforeAgeFilter.Any(release =>
                            release.MatchScore >= AutoGrabMinMatchScore && !validateHeldIdentity(release).IsHardRejection);
                    }
                    if (approvedReleases.Count < beforeFilter)
                    {
                        _logger.LogInformation(
                            "[Automatic Search] Minimum-age filter: {Filtered}/{Before} releases held back (need {Min}m old)",
                            beforeFilter - approvedReleases.Count, beforeFilter, config.IndexerMinimumAgeMinutes);
                    }
                }

                _logger.LogInformation("[Automatic Search] {ApprovedCount}/{TotalCount} releases approved by quality/part validation",
                    approvedReleases.Count, allReleases.Count);

                // MATCH SCORE FILTERING: hold back releases below the auto-grab score.
                // This search always picks the release itself.
                // That is also true when the user clicks Search, so the floor has no bypass.
                // The interactive search is where the user picks a loose match by hand.
                var highConfidenceReleases = approvedReleases
                    .Where(r => r.MatchScore >= AutoGrabMinMatchScore)
                    .ToList();
                foreach (var low in approvedReleases.Where(r => r.MatchScore < AutoGrabMinMatchScore))
                    trace.Hold(low, $"{SearchHistoryService.LowConfidencePrefix}{low.MatchScore} is below the automatic grab minimum of {AutoGrabMinMatchScore}");

                if (highConfidenceReleases.Count < approvedReleases.Count)
                {
                    _logger.LogInformation("[Automatic Search] Match score filter: {HighCount}/{TotalCount} releases have score >= {MinScore}",
                        highConfidenceReleases.Count, approvedReleases.Count, AutoGrabMinMatchScore);

                    // Log low-scoring releases for debugging
                    var lowScoreReleases = approvedReleases
                        .Where(r => r.MatchScore < AutoGrabMinMatchScore)
                        .OrderByDescending(r => r.MatchScore)
                        .Take(3);
                    foreach (var low in lowScoreReleases)
                    {
                        _logger.LogDebug("[Automatic Search] Low match score release: '{Title}' (Score: {Score})",
                            low.Title, low.MatchScore);
                    }
                }

                if (!highConfidenceReleases.Any() && approvedReleases.Any())
                {
                    // Have approved releases but none meet match score threshold
                    result.Success = false;
                    result.Message = $"Found {approvedReleases.Count} release{(approvedReleases.Count == 1 ? "" : "s")}, but none clearly match this event. Use Manual Search to pick one.";
                    _logger.LogWarning("[Automatic Search] All {Count} approved releases have low match scores for: {Title}. " +
                        "Top score: {TopScore}. Consider using manual search.",
                        approvedReleases.Count, evt.Title,
                        approvedReleases.Max(r => r.MatchScore));
                    return null;
                }

                approvedReleases = highConfidenceReleases;

                if (!approvedReleases.Any())
                {
                    // Log rejection reasons for debugging
                    var rejectionSummary = allReleases
                        .Where(r => r.Rejections.Any())
                        .GroupBy(r => r.Rejections.FirstOrDefault() ?? "Unknown")
                        .Select(g => $"{g.Key}: {g.Count()}")
                        .Take(5);

                    result.Success = false;
                    result.Message = $"No approved releases found. {allReleases.Count} releases were rejected.";
                    _logger.LogWarning("[Automatic Search] All {Count} releases rejected for: {Title}. Top reasons: {Reasons}",
                        allReleases.Count, evt.Title, string.Join(", ", rejectionSummary));
                    return null;
                }

                // DATE/EVENT VALIDATION: Apply ReleaseMatchingService validation to filter out wrong dates
                // This catches releases like NBA.2024.03.12... when searching for a June 2025 event
                // The validation uses SportsFileNameParser to extract dates and hard-rejects mismatches >30 days
                var validateIdentity = await CreateIdentityValidatorAsync();
                var validatedReleases = new List<ReleaseSearchResult>();
                var dateRejectionCount = 0;

                foreach (var release in approvedReleases)
                {
                    var matchResult = validateIdentity(release);

                    if (matchResult.IsHardRejection)
                    {
                        // Hard rejection (date mismatch, year mismatch, etc.)
                        dateRejectionCount++;
                        _logger.LogDebug("[Automatic Search] Release rejected by validation: {Title} - {Reason}",
                            release.Title, string.Join(", ", matchResult.Rejections));

                        // Add rejection reason to the release so it shows in UI
                        release.Approved = false;
                        release.Rejections.AddRange(matchResult.Rejections);
                    }
                    else
                    {
                        validatedReleases.Add(release);
                    }
                }

                if (dateRejectionCount > 0)
                {
                    _logger.LogInformation("[Automatic Search] {RejectedCount} releases rejected by date/event validation",
                        dateRejectionCount);
                }

                if (!validatedReleases.Any())
                {
                    // Log rejection reasons for debugging
                    var rejectionSummary = approvedReleases
                        .Where(r => r.Rejections.Any())
                        .SelectMany(r => r.Rejections)
                        .GroupBy(r => r)
                        .Select(g => $"{g.Key}: {g.Count()}")
                        .Take(5);

                    result.Success = false;
                    result.Message = $"No valid releases found. {approvedReleases.Count} releases were rejected by date/event validation.";
                    _logger.LogWarning("[Automatic Search] All releases rejected by date/event validation for: {Title}. Reasons: {Reasons}",
                        evt.Title, string.Join(", ", rejectionSummary));
                    return null;
                }

                _logger.LogInformation("[Automatic Search] {ValidCount}/{ApprovedCount} releases passed date/event validation",
                    validatedReleases.Count, approvedReleases.Count);

                return validatedReleases;
            }

            var matchedReleases = await ValidateCandidatesAsync();
            if (matchedReleases == null && metadataProbe != null && allowMetadataProbe)
            {
                // A separate raw entry records only a probe that was fetched.
                var probeCacheKey = SearchResultCache.RequestKey(new[] { metadataProbe }, leagueTags, 100, true,
                    sportarrId, sourceFingerprint, eventCacheScope);
                List<ReleaseSearchResult> probeReleases;
                using (await _searchResultCache.EnterFillAsync(probeCacheKey))
                {
                    var cachedProbe = _searchResultCache.TryGetCached(probeCacheKey, config.SearchCacheDuration);
                    if (cachedProbe != null)
                    {
                        probeReleases = _searchResultCache.ToSearchResults(cachedProbe);
                        result.SearchComplete &= cachedProbe.SearchComplete;
                        result.SearchDiagnostics.AddRange(cachedProbe.SearchDiagnostics);
                    }
                    else
                    {
                        _logger.LogInformation("[Automatic Search] Trying metadata fallback: '{Query}'", metadataProbe);
                        var outcome = await _indexerSearchService.SearchAllIndexersDetailedAsync(metadataProbe,
                            maxResultsPerIndexer: 100, qualityProfileId, part, evt.Sport, usesParts,
                            evt.Title, leagueTags, allowHighlights: evt.League?.AllowHighlights ?? false,
                            sportarrId: sportarrId,
                            interactiveSearch: false,
                            cacheSuccessfulSources: true,
                            leagueName: evt.League?.Name,
                            monitoredParts: evt.MonitoredParts ?? evt.League?.MonitoredParts);
                        probeReleases = outcome.Releases;
                        result.SearchComplete &= outcome.SatisfiesRequest;
                        result.SearchDiagnostics.AddRange(outcome.Diagnostics);
                        if (outcome.CanCache)
                            _searchResultCache.Store(probeCacheKey, probeReleases, config.SearchCacheDuration,
                                searchComplete: outcome.SatisfiesRequest, diagnostics: outcome.Diagnostics, expiresAt: outcome.CacheExpiresAt);
                    }
                }

                foreach (var release in probeReleases)
                {
                    if (string.IsNullOrEmpty(release.Guid) || seenGuids.Add(release.Guid))
                        allReleases.Add(release);
                }

                // Rebuild raw copies so the first validation cannot affect the retry.
                allReleases = allReleases.Select(release => SearchResultCache.RawRelease.FromSearchResult(release).ToSearchResult()).ToList();
                await ReEvaluateCachedReleasesAsync(allReleases, qualityProfileId, part, evt.Sport,
                    usesParts, evt.Title, leagueTags,
                    allowHighlights: evt.League?.AllowHighlights ?? false,
                    leagueName: evt.League?.Name,
                    monitoredParts: evt.MonitoredParts ?? evt.League?.MonitoredParts);
                matchedReleases = await ValidateCandidatesAsync();
            }

            if (matchedReleases == null)
                return result;

            // PER-LEAGUE AUTOMATIC ACQUISITION WINDOWS, release level. The
            // event-level check above judged the event's own file state. A
            // multi-part event can hold some parts and still miss others, so
            // every release is judged by the part it would fill. A restrictive
            // policy cannot verify what a pack covers and refuses it. A manual
            // search is the user's own decision and bypasses the gate.
            string? AcquisitionPart(ReleaseSearchResult release) => wholeEventRequest
                ? EventPartDetector.FullEventSegmentName
                : EffectivePart(Helpers.PartIdentityResolver.Resolve(
                    part, release.Title, null, evt.Sport, evt.Title, evt.League?.Name,
                    usesParts, release.IsPack), part, evt, release.Title, release.IsPack, config.AcceptAnyMonitoredPart);

            if (!isManualSearch)
            {
                var policyHeldFiles = await _db.EventFiles.AsNoTracking()
                    .HeldFiles(eventId)
                    .ToListAsync();
                var firstPolicyRefusal = (string?)null;
                var policyCandidates = new List<ReleaseSearchResult>();
                foreach (var release in matchedReleases)
                {
                    var releasePart = AcquisitionPart(release);
                    var releaseHasFile = string.IsNullOrEmpty(releasePart) || EventPartDetector.IsFullEvent(releasePart)
                        ? evt.HasFile
                        : HeldFileForPart(policyHeldFiles, releasePart, evt) != null
                          || policyHeldFiles.Any(EventPartDetector.IsWholeEventFile);
                    var refusal = Helpers.AutomaticAcquisitionPolicy.RefusalReason(
                        evt.League, evt.EventDate, releaseHasFile, DateTime.UtcNow, release.IsPack);
                    if (refusal == null)
                    {
                        policyCandidates.Add(release);
                        continue;
                    }
                    // The dropped release shows in search history as rejected,
                    // with the plain reason beside it.
                    if (!release.Rejections.Contains(refusal))
                        release.Rejections.Add(refusal);
                    release.Approved = false;
                    firstPolicyRefusal ??= refusal;
                }
                matchedReleases = policyCandidates;
                if (matchedReleases.Count == 0)
                {
                    result.Success = false;
                    result.Message = firstPolicyRefusal ?? "No releases fit the league acquisition windows";
                    _logger.LogInformation("[{SearchType}] Skipping {Title}: {Reason}",
                        searchType, evt.Title, result.Message);
                    return result;
                }
            }

            // A search with no part fills the missing parts first, whoever starts it.
            var isIncompletePartlessSearch = string.IsNullOrEmpty(part) && !evt.HasFile &&
                usesParts &&
                EventPartDetector.EventUsesMultiPart(evt.Title, evt.Sport ?? string.Empty, evt.League?.Name);
            if (isIncompletePartlessSearch)
            {
                var presentPartFiles = await _db.EventFiles.AsNoTracking()
                    .Where(f => f.EventId == eventId && f.Exists && (f.PartName != null || f.PartNumber != null))
                    .ToListAsync();
                if (presentPartFiles.Count > 0)
                {
                    var beforeCount = matchedReleases.Count;
                    matchedReleases = matchedReleases.Where(release =>
                    {
                        var identity = Helpers.PartIdentityResolver.Resolve(
                            null, release.Title, null, evt.Sport, evt.Title, evt.League?.Name,
                            usesParts, release.IsPack);
                        var releasePart = EffectivePart(identity, null, evt, release.Title, release.IsPack, config.AcceptAnyMonitoredPart);
                        var heldForPart = releasePart == null || EventPartDetector.IsFullEvent(releasePart)
                            ? null : HeldFileForPart(presentPartFiles, releasePart, evt);
                        return heldForPart == null ||
                            Helpers.SourcePrecedence.IndexerReleaseReplaces(config, heldForPart);
                    }).ToList();
                    if (matchedReleases.Count < beforeCount)
                        _logger.LogInformation("[Automatic Search] Skipped {Count} release(s) for parts already present: {Title}",
                            beforeCount - matchedReleases.Count, evt.Title);
                    if (matchedReleases.Count == 0)
                    {
                        result.Success = false;
                        result.Message = "Only releases for already downloaded parts were found";
                        return result;
                    }
                }
            }

            // MULTI-PART CONSISTENCY CHECK: ensure new releases match the parts already held.
            // This prevents downloading mismatched quality/codec/source for multi-part episodes
            // Plex requires all parts to have matching quality and codec for proper playback
            // A search with no part applies it whoever starts it, because it picks the part too.
            // A user search on one named part skips it. That search is an explicit upgrade of
            // that part, and the other parts can still be upgraded the same way.
            if ((!string.IsNullOrEmpty(part) && !isManualSearch) || isIncompletePartlessSearch)
            {
                var existingPartFiles = await _db.EventFiles
                    .Where(f => f.EventId == eventId && f.Exists && f.PartName != null)
                    .ToListAsync();

                if (existingPartFiles.Any())
                {
                    var consistentReleases = matchedReleases.Where(r =>
                    {
                        var releasePart = part;
                        if (isIncompletePartlessSearch)
                        {
                            var identity = Helpers.PartIdentityResolver.Resolve(
                                null, r.Title, null, evt.Sport, evt.Title, evt.League?.Name,
                                usesParts, r.IsPack);
                            releasePart = EffectivePart(identity, null, evt, r.Title, r.IsPack, config.AcceptAnyMonitoredPart);
                            if (releasePart == null || EventPartDetector.IsFullEvent(releasePart))
                                return true;
                        }
                        var replacedFile = !string.IsNullOrEmpty(releasePart) &&
                            !EventPartDetector.IsFullEvent(releasePart)
                            ? HeldFileForPart(existingPartFiles, releasePart, evt) : null;
                        var survivingFiles = existingPartFiles.Where(f => f != replacedFile);

                        // Extract resolution from release Quality (format: "WEBDL-1080p")
                        var releaseResolution = ExtractResolution(r.Quality);
                        var releaseQualityGroup = FindQualityGroup(r.Quality);

                        foreach (var referenceFile in survivingFiles)
                        {
                            var referenceResolution = ExtractResolution(referenceFile.Quality);
                            var referenceQualityForGroup = BuildQualityString(referenceFile.Source, referenceResolution);
                            var referenceQualityGroup = FindQualityGroup(referenceQualityForGroup);
                            var referenceCodec = referenceFile.Codec;

                            // Check resolution match - REQUIRED for Plex compatibility
                            bool resolutionMatch = string.IsNullOrEmpty(referenceResolution) ||
                                string.Equals(releaseResolution, referenceResolution, StringComparison.OrdinalIgnoreCase);

                        // Check quality group match (WEBDL and WEBRip are in same "WEB" group)
                        // This allows downloading WEBRip when existing file is WEBDL, as they're equivalent quality
                            bool qualityGroupMatch = string.IsNullOrEmpty(referenceQualityGroup) ||
                                string.IsNullOrEmpty(releaseQualityGroup) ||
                                string.Equals(releaseQualityGroup, referenceQualityGroup, StringComparison.OrdinalIgnoreCase);

                        // Codec match - REQUIRED for Plex compatibility when reference has a codec
                        // Mismatched codecs (e.g., H.264 vs H.265) cause playback issues in Plex
                            bool codecMatch = Helpers.VideoCodecIdentity.Matches(referenceCodec, r.Codec);

                            if (!resolutionMatch)
                            {
                                _logger.LogDebug("[Automatic Search] Rejecting release {Title}: Resolution mismatch (need {Ref}, got {Release})",
                                    r.Title, referenceResolution, releaseResolution);
                            }
                            else if (!qualityGroupMatch)
                            {
                                _logger.LogDebug("[Automatic Search] Rejecting release {Title}: Quality group mismatch (need {Ref}, got {Release})",
                                    r.Title, referenceQualityGroup, releaseQualityGroup);
                            }
                            else if (!codecMatch)
                            {
                                _logger.LogDebug("[Automatic Search] Rejecting release {Title}: Codec mismatch (need {Ref}, got {Release})",
                                    r.Title, referenceCodec, r.Codec);
                            }

                            if (!resolutionMatch || !qualityGroupMatch || !codecMatch)
                                return false;
                        }

                        return true;
                    }).ToList();

                    if (consistentReleases.Any())
                    {
                        _logger.LogInformation("[Automatic Search] Found {Count} releases matching existing part specs (filtered from {Total})",
                            consistentReleases.Count, matchedReleases.Count);
                        matchedReleases = consistentReleases;
                    }
                    else
                    {
                        _logger.LogWarning("[Automatic Search] No releases match the other parts' specs. Skipping to avoid Plex playback issues.");
                        result.Success = false;
                        result.Message = "No releases found matching existing parts";
                        return result;
                    }
                }
            }

            // Get quality profile - use provided ID, then event's profile, then league's, then default
            // Items and FormatItems are stored as JSON columns, so they're automatically loaded
            QualityProfile? qualityProfile = null;

            // First: Use explicitly provided profile ID
            if (qualityProfileId.HasValue)
            {
                qualityProfile = await _db.QualityProfiles
                    .FirstOrDefaultAsync(p => p.Id == qualityProfileId.Value);
            }

            // Second: Use event's assigned quality profile
            if (qualityProfile == null && evt.QualityProfileId.HasValue)
            {
                qualityProfile = await _db.QualityProfiles
                    .FirstOrDefaultAsync(p => p.Id == evt.QualityProfileId.Value);
            }

            // Third: Use league's quality profile
            if (qualityProfile == null && evt.League?.QualityProfileId != null)
            {
                qualityProfile = await _db.QualityProfiles
                    .FirstOrDefaultAsync(p => p.Id == evt.League.QualityProfileId.Value);
            }

            // Final fallback: the profile flagged as default, else first by id.
            // The same answer RSS sync and the reaper give.
            if (qualityProfile == null)
            {
                qualityProfile = await _db.QualityProfiles
                    .OrderBy(q => q.IsDefault ? 0 : 1)
                    .ThenBy(q => q.Id)
                    .FirstOrDefaultAsync();
            }

            _logger.LogInformation("[{SearchType}] Using quality profile '{ProfileName}' (ID: {ProfileId}) for event '{EventTitle}'",
                searchType, qualityProfile?.Name ?? "None", qualityProfile?.Id, evt.Title);

            if (qualityProfile == null)
            {
                result.Success = false;
                result.Message = "No quality profile configured";
                return result;
            }

            // Get delay profile for this event
            var delayProfile = await _delayProfileService.GetDelayProfileForEventAsync(eventId);
            if (delayProfile == null)
            {
                _logger.LogWarning("[Automatic Search] No delay profile found, using defaults");
                delayProfile = new DelayProfile();
            }

            // Anti-churn for automatic searches. The scheduled missing/backlog
            // pass previously had no memory of its own grabs: an event whose
            // import never succeeds (bad match, failing download) got the same
            // top-ranked release re-sent to the download client on EVERY cycle,
            // forever. Apply the same cooldown/cap policy the RSS path uses:
            // drop candidates that were already fetched and haven't imported,
            // unless their cooldown elapsed and they're under the retry cap.
            // Manual searches bypass this - an explicit user grab always wins.
            List<GrabHistory> eventGrabs = new();
            if (!isManualSearch)
            {
                eventGrabs = await _db.GrabHistory
                    .Where(g => g.EventId == eventId)
                    .ToListAsync();

                GrabHistoryReleaseIdentity.PriorGrab? FindPriorGrab(ReleaseSearchResult r) =>
                    GrabHistoryReleaseIdentity.FindPrior(eventGrabs, r);

                if (eventGrabs.Count > 0)
                {
                    var nowUtc = DateTime.UtcNow;
                    var beforeChurnFilter = matchedReleases.Count;
                    matchedReleases = matchedReleases
                        .Where(r =>
                        {
                            var prior = FindPriorGrab(r);
                            var decision = GrabHistoryChurnGuard.Evaluate(
                                prior?.History, nowUtc, prior?.RegrabCount);
                            return decision is GrabHistoryChurnGuard.Decision.Allow
                                or GrabHistoryChurnGuard.Decision.AllowControlledRetry;
                        })
                        .ToList();
                    if (matchedReleases.Count < beforeChurnFilter)
                    {
                        _logger.LogInformation(
                            "[Automatic Search] Anti-churn: skipped {Skipped} of {Total} candidate release(s) already grabbed for '{Title}' without a successful import",
                            beforeChurnFilter - matchedReleases.Count, beforeChurnFilter, evt.Title);
                    }
                    if (matchedReleases.Count == 0)
                    {
                        result.Success = false;
                        result.Message = "All candidate releases were already grabbed without importing - not re-fetching (check why imports fail for this event)";
                        return result;
                    }
                }
            }

            if (partlessMultiPartRequest)
            {
                // A release without a part can otherwise be compared with another part's file.
                var heldReleaseTitles = (await _db.EventFiles.AsNoTracking()
                        .HeldFiles(eventId)
                        .Select(f => new { f.ReleaseTitle, f.OriginalTitle })
                        .ToListAsync())
                    .SelectMany(f => new[] { f.ReleaseTitle, f.OriginalTitle })
                    .OfType<string>()
                    .Where(title => !string.IsNullOrWhiteSpace(title))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                matchedReleases = matchedReleases
                    .Where(release => release.IsPack || !heldReleaseTitles.Contains(release.Title))
                    .ToList();
                if (matchedReleases.Count == 0)
                {
                    result.Success = false;
                    result.Message = "Only releases already held for this event were found";
                    return result;
                }
            }

            // A search the user starts may retry a failed part at once.
            if (partlessMultiPartRequest && !isManualSearch)
            {
                var failuresByPart = new Dictionary<string, DownloadQueueItem?>(StringComparer.OrdinalIgnoreCase);
                var availableReleases = new List<ReleaseSearchResult>();
                string? firstRetryRefusal = null;
                foreach (var release in matchedReleases)
                {
                    var identity = Helpers.PartIdentityResolver.Resolve(
                        part, release.Title, null, evt.Sport, evt.Title, evt.League?.Name,
                        usesParts, release.IsPack);
                    var releasePart = EffectivePart(identity, part, evt, release.Title, release.IsPack, config.AcceptAnyMonitoredPart);
                    var partKey = releasePart ?? string.Empty;
                    if (!failuresByPart.TryGetValue(partKey, out var failure))
                    {
                        failure = await DownloadRetryState.LatestFailureAsync(_db, eventId, releasePart);
                        failuresByPart[partKey] = failure;
                    }

                    string? refusal = null;
                    if (failure != null)
                    {
                        refusal = Helpers.DownloadFailurePolicy.AutomaticRetryBlockReason(failure, config);
                        if (refusal == null)
                        {
                            var retryDelays = ParseRetryBackoff(config.AutoSearchRetryBackoffMinutes);
                            var retryCountForPart = failure.RetryCount ?? 0;
                            var delayMinutes = retryCountForPart < retryDelays.Length
                                ? retryDelays[retryCountForPart] : retryDelays[^1];
                            var nextRetryTime = (failure.FailedAt ?? failure.LastUpdate ?? failure.Added).AddMinutes(delayMinutes);
                            if (DateTime.UtcNow < nextRetryTime)
                                refusal = $"Recent failed download - retry available at {nextRetryTime:HH:mm}";
                        }
                    }
                    if (refusal != null)
                    {
                        firstRetryRefusal ??= refusal;
                        continue;
                    }
                    availableReleases.Add(release);
                }

                matchedReleases = availableReleases;
                if (matchedReleases.Count == 0)
                {
                    result.Success = false;
                    result.Message = firstRetryRefusal ?? "No releases available for retry";
                    return result;
                }
            }

            // Keep score upgrades at the cutoff visible to the release picker.
            if (qualityProfile.CutoffQuality.HasValue)
            {
                var cutoffRank = Helpers.QualityProfileRanker.GetCutoffRank(qualityProfile, qualityProfile.CutoffQuality.Value);
                if (cutoffRank > 0)
                {
                    var heldFilesAtCutoff = await _db.EventFiles.AsNoTracking()
                        .HeldFiles(eventId)
                        .ToListAsync();
                    if (heldFilesAtCutoff.Count > 0 || (evt.HasFile && !string.IsNullOrEmpty(evt.FilePath)))
                    {
                        matchedReleases = matchedReleases.Where(release =>
                        {
                            var identity = Helpers.PartIdentityResolver.Resolve(
                                part, release.Title, null, evt.Sport, evt.Title, evt.League?.Name,
                                usesParts, release.IsPack);
                            var releasePart = EffectivePart(identity, part, evt, release.Title, release.IsPack, config.AcceptAnyMonitoredPart);
                            if (!evt.HasFile && (releasePart == null || EventPartDetector.IsFullEvent(releasePart)))
                                return true;

                            var heldFile = HeldFileForPart(heldFilesAtCutoff, releasePart, evt, wholeEventRequest);
                            if (Helpers.SourcePrecedence.IndexerReleaseReplaces(config, heldFile))
                                return true;

                            var existingQuality = heldFile?.Quality;
                            if (heldFile == null && evt.HasFile && !string.IsNullOrEmpty(evt.FilePath)
                                && (!wholeEventRequest || heldFilesAtCutoff.Count == 0)
                                && (releasePart == null || EventPartDetector.IsFullEvent(releasePart)))
                                existingQuality = evt.Quality;
                            if (existingQuality == null)
                                return true;

                            var existingRank = Helpers.QualityProfileRanker.GetRank(qualityProfile, existingQuality);
                            return existingRank < cutoffRank
                                || Helpers.QualityProfileRanker.GetRank(qualityProfile, release.Quality) <= existingRank;
                        }).ToList();
                        if (matchedReleases.Count == 0)
                        {
                            result.Success = false;
                            result.Message = "Only releases above the reached quality cutoff were found";
                            return result;
                        }
                    }
                }
            }

            // Select best release using delay profile and protocol priority (from validated releases only)
            var bestRelease = _delayProfileService.SelectBestReleaseWithDelayProfile(
                matchedReleases, delayProfile, qualityProfile, config.DownloadPropersAndRepacks);

            if (bestRelease == null)
            {
                result.Success = false;
                result.Message = "No releases available (may be delayed or filtered)";
                _logger.LogWarning("[Automatic Search] No releases available for: {Title}", evt.Title);
                return result;
            }

            var acquiredIdentity = Helpers.PartIdentityResolver.Resolve(
                part, bestRelease.Title, null, evt.Sport, evt.Title, evt.League?.Name,
                usesParts, bestRelease.IsPack);
            var effectivePart = wholeEventRequest
                ? EventPartDetector.FullEventSegmentName
                : EffectivePart(acquiredIdentity, part, evt, bestRelease.Title, bestRelease.IsPack, config.AcceptAnyMonitoredPart);
            var isFullEventPart = EventPartDetector.IsFullEvent(effectivePart);

            if (partlessMultiPartRequest)
            {
                recentFailedDownload = await DownloadRetryState.LatestFailureAsync(_db, eventId, effectivePart);

                if (!isManualSearch && recentFailedDownload != null)
                {
                    var retryBlockReason = Helpers.DownloadFailurePolicy.AutomaticRetryBlockReason(
                        recentFailedDownload, config);
                    if (retryBlockReason != null)
                    {
                        result.Success = false;
                        result.Message = retryBlockReason;
                        return result;
                    }

                    var retryDelays = ParseRetryBackoff(config.AutoSearchRetryBackoffMinutes);
                    var selectedRetryCount = recentFailedDownload.RetryCount ?? 0;
                    var delayMinutes = selectedRetryCount < retryDelays.Length
                        ? retryDelays[selectedRetryCount] : retryDelays[^1];
                    var nextRetryTime = (recentFailedDownload.FailedAt ?? recentFailedDownload.LastUpdate ?? recentFailedDownload.Added).AddMinutes(delayMinutes);
                    if (DateTime.UtcNow < nextRetryTime)
                    {
                        result.Success = false;
                        result.Message = $"Recent failed download - retry available in {Math.Ceiling((nextRetryTime - DateTime.UtcNow).TotalMinutes)} minutes";
                        return result;
                    }
                }
            }

            // A whole-event request can select a part already downloading.
            using var eventDecision = await _downloadClientService.EnterEventDecisionAsync(eventId);
            await _db.Entry(evt).ReloadAsync();
            if (_db.Entry(evt).State == EntityState.Detached)
            {
                result.Success = false;
                result.Message = "Event no longer exists";
                return result;
            }
            if (!isManualSearch)
            {
                // Retention or the file watcher can unmonitor the event while the search runs.
                // The reload above is the first fresh read under the event lock.
                if (!evt.Monitored)
                {
                    result.Success = false;
                    result.Message = "Event is unmonitored (skipped by automatic search)";
                    _logger.LogInformation("[{SearchType}] Skipping {Title}: unmonitored during the search",
                        searchType, evt.Title);
                    return result;
                }

                var activeSelectedPart = await _db.DownloadQueue.AsNoTracking()
                    .Where(d => d.EventId == eventId && ActiveDownloadGate.InFlightStatuses.Contains(d.Status))
                    .Where(d => isFullEventPart
                        ? d.Part == null || d.Part == "" || d.Part.ToUpper() == fullEventUpper
                        : d.Part == effectivePart)
                    .OrderByDescending(d => d.LastUpdate)
                    .FirstOrDefaultAsync();
                if (activeSelectedPart != null)
                {
                    result.Success = false;
                    result.Message = $"Already downloading '{activeSelectedPart.Title}' for this event ({activeSelectedPart.Status})";
                    _logger.LogInformation("[Automatic Search] Selected part {Part} already has an active download for event {EventId}",
                        effectivePart, eventId);
                    return result;
                }
            }

            // Recheck before the transfer: the league's windows or the
            // event's file state may have moved while the search ran. The
            // event was reloaded under the decision lease above; the league
            // policy is read fresh. The side is the file state of the
            // selected release's part, read fresh too, the same per-part
            // logic the release-level filter uses.
            if (!isManualSearch)
            {
                var recheckHasFile = evt.HasFile;
                if (!string.IsNullOrEmpty(effectivePart) && !EventPartDetector.IsFullEvent(effectivePart))
                {
                    var recheckHeldFiles = await _db.EventFiles.AsNoTracking().HeldFiles(eventId).ToListAsync();
                    recheckHasFile = HeldFileForPart(recheckHeldFiles, effectivePart, evt) != null
                        || recheckHeldFiles.Any(EventPartDetector.IsWholeEventFile);
                }
                var transferRefusal = Helpers.AutomaticAcquisitionPolicy.RefusalReason(
                    evt.LeagueId.HasValue
                        ? await _db.Leagues.AsNoTracking().FirstOrDefaultAsync(l => l.Id == evt.LeagueId.Value)
                        : null,
                    evt.EventDate, recheckHasFile, DateTime.UtcNow, bestRelease.IsPack);
                if (transferRefusal != null)
                {
                    result.Success = false;
                    result.Message = transferRefusal;
                    _logger.LogInformation("[Automatic Search] Recheck before transfer refused {Title}: {Reason}",
                        evt.Title, transferRefusal);
                    return result;
                }
            }

            result.SelectedRelease = bestRelease.Title;
            result.SelectedIndexer = bestRelease.Indexer;
            result.Quality = bestRelease.Quality;
            trace.Selected = bestRelease;
            _logger.LogInformation("[Automatic Search] Selected: {Release} from {Indexer} (Score: {Score})",
                bestRelease.Title, bestRelease.Indexer, bestRelease.Score);

            // UPGRADE CHECK: Part-aware file comparison
            // When searching for a specific part, check if:
            // 1. A full event file exists (PartName is null) - full event covers all parts, skip download
            // 2. A file for THIS specific part exists - do quality comparison
            // 3. No file for this part exists - allow download (other parts may exist)
            if (evt.HasFile || (effectivePart != null && !isFullEventPart))
            {
                // Get existing files for this event
                var existingFiles = await _db.EventFiles.AsNoTracking()
                    .HeldFiles(eventId)
                    .ToListAsync();

                EventFile? relevantFile = null;

                if (!string.IsNullOrEmpty(effectivePart) && !isFullEventPart)
                {
                    // Searching for a specific part - check for full event file OR matching part file
                    var fullEventFile = existingFiles.FirstOrDefault(EventPartDetector.IsWholeEventFile);
                    var partSpecificFile = HeldFileForPart(existingFiles, effectivePart, evt);

                    if (fullEventFile != null)
                    {
                        // Full event file exists - it covers all parts including the requested one
                        _logger.LogInformation("[Automatic Search] Full event file exists (covers all parts): {Quality}",
                            fullEventFile.Quality);
                        result.Success = false;
                        result.Message = $"Full event file already exists ({fullEventFile.Quality}). No need to download individual parts.";
                        return result;
                    }

                    if (partSpecificFile != null)
                    {
                        // File for this specific part exists - use for quality comparison
                        relevantFile = partSpecificFile;
                        _logger.LogInformation("[Automatic Search] Found existing file for part '{Part}': {Quality}",
                            effectivePart, partSpecificFile.Quality);
                    }
                    else
                    {
                        // No file for this part yet - allow download
                        _logger.LogInformation("[Automatic Search] No existing file for part '{Part}' - proceeding with download", effectivePart);
                    }
                }
                else
                {
                    // Not searching for a specific part - use event-level quality (legacy behavior)
                    // Or use the first/best existing file
                    relevantFile = HeldFileForPart(existingFiles, effectivePart, evt, wholeEventRequest);
                    if (relevantFile != null)
                    {
                        _logger.LogInformation("[Automatic Search] Event already has file: {Quality} (Part: {Part})",
                            relevantFile.Quality, relevantFile.PartName ?? "Full Event");
                    }
                    else if (!string.IsNullOrEmpty(evt.FilePath) && (!wholeEventRequest || existingFiles.Count == 0))
                    {
                        // A whole-event request ignores the path of a part file.
                        // Legacy import: Event has a direct FilePath/Quality but no EventFile row
                        // (older Sportarr versions only set Event-level fields). Synthesize a
                        // stand-in so the upgrade gate below still fires instead of silently
                        // re-downloading the file.
                        relevantFile = new EventFile
                        {
                            EventId = eventId,
                            FilePath = evt.FilePath,
                            Quality = evt.Quality,
                            Size = evt.FileSize ?? 0,
                            Exists = true,
                            CustomFormatScore = 0
                        };
                        _logger.LogInformation("[Automatic Search] Event has direct file path with no EventFile row, using event-level quality for upgrade check: {Quality}",
                            evt.Quality ?? "null");
                    }
                }

                // Perform upgrade eligibility check if we have a relevant existing file.
                // Upgrade logic:
                // 1. Refuse auto-upgrade when existing quality scores 0 (Unknown/null/empty)
                // 2. Check if UpgradesAllowed is enabled on the quality profile
                // 3. Check if existing file meets or exceeds CutoffQuality
                // 4. Check if existing file meets or exceeds CutoffFormatScore
                // 5. Compare profile rank and format score
                // Source precedence skips all of it: an indexer release
                // replaces an IPTV recording whatever the profile says.
                if (Helpers.SourcePrecedence.IndexerReleaseReplaces(config, relevantFile))
                {
                    _logger.LogInformation("[Automatic Search] Replacing IPTV recording ({Quality}) with indexer release {Title}",
                        relevantFile.Quality ?? "null", bestRelease.Title);
                }
                else if (relevantFile != null)
                {
                    // Use deterministic scoring only to identify an unreadable existing quality.
                    // Use the profile rank for preference decisions.
                    var existingQualityScore = ReleaseEvaluator.CalculateQualityScoreFromName(relevantFile.Quality);
                    var existingQualityRank = Helpers.QualityProfileRanker.GetRank(qualityProfile, relevantFile.Quality);
                    var existingFormatScore = relevantFile.CustomFormatScore;
                    var newReleaseQualityRank = Helpers.QualityProfileRanker.GetRank(qualityProfile, bestRelease.Quality);
                    var newReleaseFormatScore = bestRelease.CustomFormatScore;

                    // REFUSE-UNKNOWN-UPGRADE GATE: Library imports whose filenames lacked a quality keyword
                    // get persisted with Quality="Unknown" (or null/empty), which scores 0. Every indexer
                    // result then looks like an upgrade and the event gets re-downloaded, defeating the
                    // user's import. Refuse to auto-upgrade when we can't classify the existing file.
                    // Manual searches bypass this so users can still force an upgrade explicitly.
                    // Sits ahead of every other check on purpose: catches null Quality, empty Quality,
                    // and the literal "Unknown" string in one place.
                    if (!isManualSearch && existingQualityScore == 0)
                    {
                        result.Success = false;
                        result.Message = $"Existing file quality is unrecognized ('{relevantFile.Quality ?? "null"}'). Refusing automatic re-download to avoid duplicating an imported library file. Trigger a manual search to override.";
                        _logger.LogInformation("[Automatic Search] Skipping {Title} - existing file quality unparseable ('{Quality}'); manual search required to upgrade",
                            evt.Title, relevantFile.Quality ?? "null");
                        return result;
                    }

                    // CHECK 1: UpgradesAllowed
                    // If upgrades are disabled on the quality profile, don't upgrade existing files
                    if (!qualityProfile.UpgradesAllowed)
                    {
                        result.Success = false;
                        result.Message = $"Upgrades disabled on quality profile '{qualityProfile.Name}'. Existing file: {relevantFile.Quality ?? "null"}";
                        _logger.LogInformation("[Automatic Search] Skipping - upgrades disabled on profile '{Profile}': {Title}",
                            qualityProfile.Name, evt.Title);
                        return result;
                    }

                    _logger.LogInformation("[Automatic Search] Upgrade check - Existing: Quality={ExistingQuality} (profile rank={ExistingRank}), Format={ExistingFScore} | New: Quality={NewQuality} (profile rank={NewRank}), Format={NewFScore}",
                        relevantFile.Quality ?? "null", existingQualityRank, existingFormatScore,
                        bestRelease.Quality, newReleaseQualityRank, newReleaseFormatScore);

                    // CHECK 2: CutoffQuality
                    // If existing file quality meets or exceeds cutoff, don't upgrade based on quality alone
                    bool qualityCutoffMet = false;
                    if (qualityProfile.CutoffQuality.HasValue)
                    {
                        var cutoffRank = Helpers.QualityProfileRanker.GetCutoffRank(qualityProfile, qualityProfile.CutoffQuality.Value);
                        qualityCutoffMet = cutoffRank > 0 && existingQualityRank >= cutoffRank;

                        if (qualityCutoffMet)
                        {
                            _logger.LogInformation("[Automatic Search] Quality cutoff met (existing rank={Existing} >= cutoff rank={Cutoff})",
                                existingQualityRank, cutoffRank);
                        }
                    }

                    // CHECK 3: CutoffFormatScore
                    // If existing file custom format score meets or exceeds cutoff, don't upgrade based on format score
                    bool formatCutoffMet = false;
                    if (qualityProfile.CutoffFormatScore.HasValue)
                    {
                        formatCutoffMet = existingFormatScore >= qualityProfile.CutoffFormatScore.Value;

                        if (formatCutoffMet)
                        {
                            _logger.LogInformation("[Automatic Search] Format score cutoff met (existing={Existing} >= cutoff={Cutoff})",
                                existingFormatScore, qualityProfile.CutoffFormatScore.Value);
                        }
                    }

                    var propersSetting = (await _configService.GetConfigAsync()).DownloadPropersAndRepacks;
                    var revisionComparison = Helpers.ReleaseRevision.Parse(bestRelease.Title)
                        .CompareTo(Helpers.ReleaseRevision.Parse(relevantFile.OriginalTitle ?? relevantFile.Quality));
                    var revisionUpgrade = propersSetting == "preferAndUpgrade"
                        && newReleaseQualityRank == existingQualityRank
                        && revisionComparison > 0;

                    // Both cutoffs met = no upgrade needed
                    if (!revisionUpgrade && qualityCutoffMet && (formatCutoffMet || !qualityProfile.CutoffFormatScore.HasValue))
                    {
                        result.Success = false;
                        result.Message = $"Cutoff met - existing file ({relevantFile.Quality ?? "null"}) meets quality profile requirements. No upgrade needed.";
                        _logger.LogInformation("[Automatic Search] Skipping - cutoff met for: {Title}", evt.Title);
                        return result;
                    }

                    // CHECK 4: Is the new release actually better?
                    // Compare profile rank before custom format score.
                    bool isQualityUpgrade = newReleaseQualityRank > existingQualityRank;
                    bool isFormatUpgrade = newReleaseFormatScore > existingFormatScore &&
                                          (newReleaseFormatScore - existingFormatScore) >= qualityProfile.FormatScoreIncrement;

                    // If quality cutoff not met, allow quality upgrades
                    // If quality cutoff met but format cutoff not met, only allow format upgrades at the same quality
                    bool shouldUpgrade;
                    string upgradeReason;

                    if (!qualityCutoffMet && isQualityUpgrade)
                    {
                        shouldUpgrade = true;
                        upgradeReason = $"quality profile upgrade ({existingQualityRank} -> {newReleaseQualityRank})";
                    }
                    else if (revisionUpgrade)
                    {
                        shouldUpgrade = true;
                        upgradeReason = "proper/repack revision of the same quality rank";
                    }
                    else if (qualityCutoffMet && !formatCutoffMet && isFormatUpgrade && newReleaseQualityRank == existingQualityRank)
                    {
                        shouldUpgrade = true;
                        upgradeReason = $"format score upgrade ({existingFormatScore} -> {newReleaseFormatScore})";
                    }
                    else if (!qualityCutoffMet && newReleaseQualityRank == existingQualityRank && isFormatUpgrade)
                    {
                        // Same quality but better format score
                        shouldUpgrade = true;
                        upgradeReason = $"format score upgrade at same quality ({existingFormatScore} -> {newReleaseFormatScore})";
                    }
                    else
                    {
                        shouldUpgrade = false;
                        upgradeReason = "not better than existing";
                    }

                    // The import applies the same profile rank before revision
                    // and custom format score. A search the user starts also
                    // picks the release itself, so these guards apply to it too.
                    // Otherwise it downloads a release that never imports.
                    if (shouldUpgrade && newReleaseQualityRank < existingQualityRank)
                    {
                        shouldUpgrade = false;
                        upgradeReason = $"lower quality profile rank than the existing file ({existingQualityRank} > {newReleaseQualityRank})";
                    }
                    else if (shouldUpgrade && newReleaseQualityRank == existingQualityRank
                             && propersSetting != "doNotPrefer"
                             && revisionComparison < 0)
                    {
                        // An older revision of the same quality: the importer refuses it.
                        shouldUpgrade = false;
                        upgradeReason = "an older revision of the existing file";
                    }

                    if (!shouldUpgrade)
                    {
                        result.Success = false;
                        result.Message = $"Existing file ({relevantFile.Quality ?? "null"}) is already good enough. New release is {upgradeReason}.";
                        _logger.LogInformation("[Automatic Search] Skipping - {Reason}: {Title}", upgradeReason, evt.Title);
                        return result;
                    }

                    _logger.LogInformation("[Automatic Search] Proceeding with {Reason} for: {Title}", upgradeReason, evt.Title);
                }
            }

            // Look up the indexer record first - its assigned download client
            // (if any) takes precedence over priority/tag-based selection, and
            // its seed settings are passed along with the grab.
            var enabledIndexers = _db.Indexers.Where(i => i.Enabled && i.EnableAutomaticSearch);
            var indexerRecord = bestRelease.IndexerId.HasValue
                ? await enabledIndexers.FirstOrDefaultAsync(i => i.Id == bestRelease.IndexerId.Value)
                : await enabledIndexers.FirstOrDefaultAsync(i => i.Name == bestRelease.Indexer);
            if (indexerRecord == null)
            {
                result.Success = false;
                result.Message = $"The source indexer for '{bestRelease.Title}' is no longer enabled for this search mode";
                _logger.LogInformation("[{SearchType}] Skipping stale release because its source indexer is unavailable: {Title}",
                    searchType, bestRelease.Title);
                return result;
            }

            // Get download client for this protocol (with league tag-based filtering)
            var downloadClientLeagueTags = evt.League?.Tags ?? new List<int>();
            var downloadClient = await GetPreferredDownloadClientAsync(
                bestRelease.Protocol, downloadClientLeagueTags, indexerRecord?.DownloadClientId);

            if (downloadClient == null)
            {
                result.Success = false;
                result.Message = $"No {bestRelease.Protocol} download client configured";
                _logger.LogError("[Automatic Search] No {Protocol} download client found for: {Title}",
                    bestRelease.Protocol, evt.Title);
                return result;
            }

            _logger.LogInformation("[Automatic Search] Using {ClientType} download client: {ClientName} for {Protocol} release",
                downloadClient.Type, downloadClient.Name, bestRelease.Protocol);

            // NOTE: We do NOT specify download path - download client uses its own configured directory
            // The category is used to track Sportarr downloads.
            // Root folders are used later during the import process (not here).

            // Resolve the effective category. Per-root override (Phase 4)
            // wins so leagues bound to "fast SSD" can hit one category
            // while leagues bound to "archive HDD" hit another, even
            // when both share a download client.
            var grabCategory = !string.IsNullOrWhiteSpace(evt.League?.RootFolder?.DefaultDownloadClientCategory)
                ? evt.League.RootFolder.DefaultDownloadClientCategory!
                : downloadClient.Category;

            // Send to download client with seed config from indexer.
            // Season/multi-event packs use the pack-specific seed time when
            // the indexer defines one (packs are typically expected to seed
            // longer than single events).
            using var acquisition = await _downloadClientService.BeginAcquisitionAsync();
            var downloadResult = await _downloadClientService.AddDownloadWithResultAsync(
                downloadClient,
                bestRelease.DownloadUrl,
                grabCategory,
                bestRelease.Title,
                indexerRecord?.SeedRatio,
                bestRelease.IsPack
                    ? (indexerRecord?.SeasonPackSeedTime ?? indexerRecord?.SeedTime)
                    : indexerRecord?.SeedTime
            );

            var downloadId = downloadResult.DownloadId;
            if (!downloadResult.Success || downloadId == null)
            {
                result.Success = false;
                var reason = string.IsNullOrWhiteSpace(downloadResult.ErrorMessage)
                    ? null
                    : SecretRedactor.Message(downloadResult.ErrorMessage);
                result.Message = reason == null || reason == "Download client returned null - check logs for details"
                    ? $"Failed to add to {downloadClient.Name}. Check System > Logs for details."
                    : $"Failed to add to {downloadClient.Name}: {reason}";
                _logger.LogError("[Automatic Search] Failed to add to download client {Client}: {Error}",
                    downloadClient.Name, result.Message);
                return result;
            }

            result.DownloadId = downloadId;
            var torrentInfoHash = Helpers.TorrentHashHelper.ResolveTrackedInfoHash(
                bestRelease.Protocol, bestRelease.TorrentInfoHash, downloadId);
            _logger.LogInformation("[Automatic Search] Added to download client: {Client} (ID: {DownloadId})",
                downloadClient.Name, downloadId);

            // Recent/older event queue priority (issue #220). An event from
            // the last 14 days is recent. ApplyQueuePriorityAsync
            // interprets the raw value per client type and is a silent no-op
            // for client types with no queue concept.
            var isRecentEvent = evt.EventDate >= DateTime.UtcNow.AddDays(-14);
            var requestedPriority = isRecentEvent ? downloadClient.RecentPriority : downloadClient.OlderPriority;

            try
            {
                var prioritySet = await _downloadClientService.ApplyQueuePriorityAsync(downloadClient, downloadId, requestedPriority);
                if (!prioritySet)
                {
                    _logger.LogWarning("[Automatic Search] Failed to set queue priority for {DownloadId} on {Client}",
                        downloadId, downloadClient.Name);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Automatic Search] Error setting queue priority for {DownloadId}", downloadId);
            }

            // UNIVERSAL: Add to download queue tracking (event-level, no fight card subdivisions)
            // If this is a retry, increment the retry count from the previous failed download
            var retryCount = recentFailedDownload?.RetryCount ?? 0;

            var queueItem = new DownloadQueueItem
            {
                EventId = eventId,
                Title = bestRelease.Title,
                DownloadId = downloadId,
                DownloadClientId = downloadClient.Id,
                GrabCategory = grabCategory,
                Status = DownloadStatus.Queued,
                Quality = bestRelease.Quality,
                Codec = bestRelease.Codec,
                Source = bestRelease.Source,
                Size = bestRelease.Size,
                IndexerFlags = bestRelease.IndexerFlags,
                Downloaded = 0,
                Progress = 0,
                Indexer = bestRelease.Indexer,
                IndexerId = indexerRecord?.Id,
                Protocol = bestRelease.Protocol,
                TorrentInfoHash = torrentInfoHash,
                RetryCount = retryCount,
                LastUpdate = DateTime.UtcNow,
                QualityScore = bestRelease.QualityScore,
                CustomFormatScore = bestRelease.CustomFormatScore,
                Part = effectivePart,
                IsPack = bestRelease.IsPack,
                IsManualSearch = isManualSearch
            };

            queueItem = await QueueJobAttachment.AddOrAttachAsync(_db, queueItem);

            try
            {
                await _notificationService.SendNotificationAsync(
                    NotificationTrigger.OnGrab,
                    $"Grabbed: {bestRelease.Title}",
                    $"Event: {evt.Title}\nQuality: {bestRelease.Quality ?? "Unknown"}\nIndexer: {bestRelease.Indexer}\nSize: {bestRelease.Size / 1024.0 / 1024.0 / 1024.0:F2} GB",
                    new NotificationEventData
                    {
                        EventId = eventId,
                        EventExternalId = evt.ExternalId,
                        EventTitle = evt.Title ?? "",
                        League = evt.League?.Name,
                        Sport = evt.Sport,
                        Indexer = bestRelease.Indexer,
                        Quality = bestRelease.Quality ?? "",
                        Size = bestRelease.Size,
                        DownloadId = downloadId,
                        DownloadClientName = downloadClient.Name,
                    },
                    evt.League?.Tags);
            }
            catch (Exception notifyEx)
            {
                _logger.LogWarning(notifyEx, "[Automatic Search] Failed to send grab notification");
            }

            // Save grab history for potential re-grabbing (Sportarr-exclusive feature)
            // This allows users to re-download the exact same release if they lose their media files

            // If this automatic grab is a controlled retry of a release we
            // already fetched, advance its cooldown/cap counters so the
            // churn guard can eventually stop a release that never imports.
            // The counters must land on the NEW row created below. This method
            // writes one row per grab, and the guard reads only the most recent
            // row for a release. A count written only to the older row is never
            // read again, so the cap never applied and the same release went to
            // the download client every 6 hours forever.
            var regrabCount = 0;
            DateTime? lastRegrabAttempt = null;
            if (!isManualSearch)
            {
                var priorGrabOfSelected = GrabHistoryReleaseIdentity.FindPrior(eventGrabs, bestRelease);
                if (priorGrabOfSelected != null && !priorGrabOfSelected.History.WasImported)
                {
                    regrabCount = priorGrabOfSelected.RegrabCount + 1;
                    lastRegrabAttempt = DateTime.UtcNow;
                    _logger.LogInformation(
                        "[Automatic Search] Controlled re-grab {Count}/{Max} of '{Title}' for event {EventId}",
                        regrabCount, GrabHistoryChurnGuard.MaxAutomaticRegrabs, bestRelease.Title, eventId);
                }
            }

            // Mark any previous grabs for the same event+part as superseded
            // This prevents users from re-grabbing an old file that was replaced
            var previousGrabs = await _db.GrabHistory
                .Where(g => g.EventId == eventId && !g.Superseded)
                .Where(g => isFullEventPart
                    ? g.PartName == null || g.PartName == "" || g.PartName.ToUpper() == fullEventUpper
                    : g.PartName == effectivePart)
                .ToListAsync();
            foreach (var oldGrab in previousGrabs)
            {
                oldGrab.Superseded = true;
                _logger.LogDebug("[Automatic Search] Marked previous grab as superseded: {Title}", oldGrab.Title);
            }

            var grabHistory = new GrabHistory
            {
                EventId = eventId,
                Title = bestRelease.Title,
                Indexer = bestRelease.Indexer,
                IndexerId = indexerRecord?.Id,
                DownloadUrl = bestRelease.DownloadUrl,
                Guid = bestRelease.Guid,
                Protocol = bestRelease.Protocol,
                TorrentInfoHash = torrentInfoHash,
                Size = bestRelease.Size,
                Quality = bestRelease.Quality,
                Codec = bestRelease.Codec,
                Source = bestRelease.Source,
                QualityScore = bestRelease.QualityScore,
                CustomFormatScore = bestRelease.CustomFormatScore,
                PartName = effectivePart,
                GrabbedAt = DateTime.UtcNow,
                DownloadClientId = downloadClient.Id,
                DownloadId = downloadId,
                RegrabCount = regrabCount,
                LastRegrabAttempt = lastRegrabAttempt,
                GrabSource = isManualSearch ? GrabSource.UserStartedAutomatic : GrabSource.Automatic,
                MatchScoreAtGrab = bestRelease.MatchScore
            };
            _db.GrabHistory.Add(grabHistory);

            // Same compensation as the manual grab endpoint: the download is
            // already in the client, so a persistence failure here must not
            // orphan it as an "external" download. Queue tracking is what
            // import hangs off; retry without the history row before giving up.
            try
            {
                await _db.SaveChangesAsync();
            }
            catch (Exception saveEx)
            {
                _logger.LogError(saveEx,
                    "[Automatic Search] Failed to persist queue + history for download {DownloadId} - retrying without the history row",
                    downloadId);
                _db.Entry(grabHistory).State = EntityState.Detached;
                try
                {
                    await _db.SaveChangesAsync();
                    _logger.LogWarning(
                        "[Automatic Search] Queue item for download {DownloadId} saved without grab history - re-grab cross-referencing is unavailable for this grab",
                        downloadId);
                }
                catch (Exception retryEx)
                {
                    // Same last-resort compensation as the manual grab endpoint:
                    // the download is already active in the client but neither
                    // save attempt persisted, so Sportarr has zero tracking
                    // record of it. Surface this distinctly instead of letting
                    // it fall through to the generic outer catch below, which
                    // would report the same "Error: ..." shape as any other
                    // failure and give no indication the download is still
                    // live and untracked.
                    _logger.LogCritical(retryEx,
                        "[Automatic Search] Could not persist ANY tracking for download {DownloadId} ({Title}) - it is active in {ClientName} but Sportarr is not tracking it. Remove it from the client manually or import it manually on completion.",
                        downloadId, evt.Title, downloadClient.Name);
                    result.Success = false;
                    result.Message = $"Download added to {downloadClient.Name} (id {downloadId}) but Sportarr could not save its tracking records: {retryEx.Message}. " +
                        "The download will complete but will not auto-import; remove it from the client or import it manually.";
                    return result;
                }
            }

            acquisition.Dispose();

            // Immediately check download status so it appears in the Activity
            // page with real-time status without waiting for the next poll.
            _logger.LogInformation("[Automatic Search] Performing immediate status check...");
            try
            {
                // Give SABnzbd a moment to register the download in its queue
                // SABnzbd may need 1-2 seconds after AddNzbAsync returns before the download appears in queue API
                await Task.Delay(2000); // 2 second delay
                _logger.LogDebug("[Automatic Search] Checking status after 2s delay...");

                var status = await _downloadClientService.GetDownloadStatusAsync(downloadClient, downloadId);
                if (status != null && queueItem.Status is not (DownloadStatus.Importing or DownloadStatus.Imported))
                {
                    queueItem.Status = status.Status switch
                    {
                        "downloading" => DownloadStatus.Downloading,
                        "paused" => DownloadStatus.Paused,
                        "completed" => DownloadStatus.Completed,
                        "queued" or "waiting" => DownloadStatus.Queued,
                        _ => DownloadStatus.Queued
                    };
                    if (status.Downloaded > queueItem.Downloaded || status.Progress > queueItem.Progress)
                        queueItem.LastProgressAt = DateTime.UtcNow;
                    queueItem.Progress = status.Progress;
                    queueItem.Downloaded = status.Downloaded;
                    queueItem.Size = status.Size > 0 ? status.Size : bestRelease.Size;
                    queueItem.LastUpdate = DateTime.UtcNow;
                    // A cached debrid grab can already be complete on this first
                    // check. Record the path now so the queue shim has an
                    // outputPath immediately instead of after the next poll.
                    if (!string.IsNullOrWhiteSpace(status.SavePath))
                    {
                        queueItem.OutputPath = status.SavePath;
                    }
                    await _db.SaveChangesAsync();
                    _logger.LogInformation("[Automatic Search] Initial status: {Status}, Progress: {Progress:F1}%",
                        queueItem.Status, queueItem.Progress);
                }
                else
                {
                    _logger.LogDebug("[Automatic Search] Status not available yet (download still initializing)");
                }
            }
            catch (Exception ex)
            {
                // Don't fail the automatic search if status check fails
                _logger.LogWarning(ex, "[Automatic Search] Failed to get initial status (download will be tracked by monitor)");
            }

            result.Success = true;
            result.Message = "Download started successfully";
            result.QueueItemId = queueItem.Id;

            _logger.LogInformation("[Automatic Search] SUCCESS: Event {Title} queued for download", evt.Title);

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Automatic Search] Error searching for event {EventId}", eventId);
            result.Success = false;
            result.Message = $"Error: {ex.Message}";
            return result;
        }
    }

    /// <summary>
    /// Search for all monitored events (checks for upgrades if files exist)
    /// For multi-part events (fighting sports), searches each missing monitored part separately
    /// Uses concurrent limiting (max 3 parallel searches) to prevent indexer rate limiting
    /// </summary>
    public async Task<List<AutomaticSearchResult>> SearchAllMonitoredEventsAsync()
    {
        _logger.LogInformation("[Automatic Search] Searching all monitored events (max 3 concurrent)");

        // QUEUE THRESHOLD CHECK - check at batch level before starting
        var config = await _configService.GetConfigAsync();
        if (config.MaxDownloadQueueSize > 0)
        {
            var activeDownloads = await _db.DownloadQueue
                .CountAsync(d => d.Status == DownloadStatus.Queued ||
                                d.Status == DownloadStatus.Downloading);

            if (activeDownloads >= config.MaxDownloadQueueSize)
            {
                _logger.LogInformation("[Automatic Search] Queue threshold reached ({Active}/{Max}). Skipping batch search cycle. Will retry in {Sleep} seconds.",
                    activeDownloads, config.MaxDownloadQueueSize, config.SearchSleepDuration);
                return new List<AutomaticSearchResult>
                {
                    new() { Success = false, Message = $"Queue threshold reached ({activeDownloads}/{config.MaxDownloadQueueSize})" }
                };
            }

            _logger.LogDebug("[Automatic Search] Queue check passed: {Active}/{Max} downloads active",
                activeDownloads, config.MaxDownloadQueueSize);
        }

        // Get all monitored events from monitored leagues only
        // Both the event AND the league must be monitored for automatic background search
        // Include Files to check which parts are already downloaded
        // Postponed / cancelled events are never searched: they won't appear in
        // indexer results and aren't "missing" — they simply will not happen on
        // their scheduled date. Excluding them here keeps the background search
        // from endlessly querying for media that cannot exist. (DB stores both
        // Title-case and lowercase status; guard both.)
        // Events that haven't started yet (+1h buffer) are excluded too: there is no
        // release for a future event yet, so searching it either returns nothing or
        // pulls in an unrelated release (e.g. a different city's race for the same
        // league), wasting indexer hits. Mirrors the same filter/reasoning already
        // applied to the per-league search endpoint.
        var searchableCutoff = DateTime.UtcNow - TimeSpan.FromHours(1);
        var events = await _db.Events
            .Include(e => e.League)
            .Include(e => e.Files)
            .Where(e => e.Monitored && e.League != null && e.League.Monitored
                && e.EventDate <= searchableCutoff
                && e.Status != "Postponed" && e.Status != "postponed"
                && e.Status != "Cancelled" && e.Status != "cancelled"
                && e.Status != "Canceled" && e.Status != "canceled")
            .ToListAsync();

        _logger.LogInformation("[Automatic Search] Found {Count} monitored events (from monitored leagues) to search", events.Count);

        // Preload the active download-queue keys for all candidate events in one
        // query, instead of an AnyAsync per part inside the loop below (previously
        // hundreds to low-thousands of individual queries for a large library with
        // multi-part events).
        var eventIds = events.Select(e => e.Id).ToList();
        var activeQueueKeys = (await _db.DownloadQueue
            .Where(d => eventIds.Contains(d.EventId) &&
                (d.Status == DownloadStatus.Queued ||
                 d.Status == DownloadStatus.Downloading ||
                 d.Status == DownloadStatus.Completed ||
                 d.Status == DownloadStatus.Importing))
            .Select(d => new { d.EventId, d.Part })
            .ToListAsync())
            .Select(d => (d.EventId, d.Part))
            .ToHashSet();

        // Build list of search targets (event + optional part)
        // For multi-part fighting events, expand into individual part searches
        var searchTargets = new List<(int EventId, string? Part, string Description)>();

        foreach (var evt in events)
        {
            // Check if this is a fighting sport with multi-part episodes enabled
            if (EventPartDetector.UsesParts(config.EnableMultiPartEpisodes, evt) &&
                EventPartDetector.EventUsesMultiPart(evt.Title, evt.Sport ?? "", evt.League?.Name))
            {
                // Get parts for this event type (respects Fight Night vs PPV differences)
                var segmentDefinitions = EventPartDetector.GetSegmentDefinitions(evt.Sport ?? "Fighting", evt.Title, evt.League?.Name);
                var parts = segmentDefinitions.Where(s => s.PartNumber > 0).ToList();

                // Reorder parts for search priority: Main Card first, then Prelims, then Early Prelims, then Post Show last
                // This ensures the most important content is downloaded first
                parts = parts
                    .OrderBy(p => p.Name switch
                    {
                        "Main Card" or "Main Show" => 1,    // Most important - download first
                        "Prelims" => 2,      // Second priority
                        "Early Prelims" => 3, // Third priority
                        "Post Show" => 4,     // Least important - download last
                        _ => 5               // Any other parts after
                    })
                    .ToList();

                // Parse monitored parts
                // null = all parts monitored by default
                // "" = no parts monitored
                // "Part1,Part2" = specific parts monitored
                // Fall back to the league's MonitoredParts when the event doesn't set its
                // own (evt.MonitoredParts == null means "inherit from league"), matching
                // RSS sync and the documented model. Without this, a league-level
                // "Main Card only" setting was ignored and every part - including
                // unmonitored pre-lims - got its own search target.
                var effectiveMonitoredParts = evt.MonitoredParts ?? evt.League?.MonitoredParts;
                var monitoredPartNames = effectiveMonitoredParts == null
                    ? null // null (no event or league setting) means all monitored
                    : effectiveMonitoredParts.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(p => p.Trim())
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var part in parts)
                {
                    // Check if this part is monitored
                    bool isMonitored = monitoredPartNames == null || // null = all monitored
                                      EventPartDetector.IsMonitored(monitoredPartNames, part.Name);

                    if (!isMonitored)
                    {
                        _logger.LogDebug("[Automatic Search] Skipping unmonitored part: {Event} - {Part}",
                            evt.Title, part.Name);
                        continue;
                    }

                    // Check if this part already has a file
                    var hasFile = evt.Files.Any(f => f.PartNumber == part.PartNumber && f.Exists);
                    if (hasFile)
                    {
                        // TODO: Could check for upgrades here in the future
                        _logger.LogDebug("[Automatic Search] Skipping {Event} - {Part} (already downloaded)",
                            evt.Title, part.Name);
                        continue;
                    }

                    // Check if already in download queue (part-aware)
                    var alreadyQueued = activeQueueKeys.Contains((evt.Id, part.Name));

                    if (alreadyQueued)
                    {
                        _logger.LogDebug("[Automatic Search] Skipping {Event} - {Part} (already in download queue)",
                            evt.Title, part.Name);
                        continue;
                    }

                    searchTargets.Add((evt.Id, part.Name, $"{evt.Title} ({part.Name})"));
                }
            }
            else
            {
                // Non-fighting sport or multi-part disabled - search for full event
                if (!evt.HasFile)
                {
                    // Check if already in download queue (full event, Part = null)
                    var alreadyQueued = activeQueueKeys.Contains((evt.Id, (string?)null));

                    if (alreadyQueued)
                    {
                        _logger.LogDebug("[Automatic Search] Skipping {Event} (already in download queue)",
                            evt.Title);
                        continue;
                    }

                    searchTargets.Add((evt.Id, null, evt.Title ?? $"Event {evt.Id}"));
                }
            }
        }

        _logger.LogInformation("[Automatic Search] Expanded to {Count} search targets (events + parts)", searchTargets.Count);

        if (!searchTargets.Any())
        {
            _logger.LogInformation("[Automatic Search] No missing events/parts to search");
            return new List<AutomaticSearchResult>();
        }

        // Use concurrent limiting with staggered starts
        var tasks = searchTargets.Select(async (target, index) =>
        {
            // Stagger start times to spread load
            if (index > 0)
            {
                await Task.Delay(index * 1000); // 1 second stagger between starts
            }

            // Wait for available slot in semaphore (max 3 concurrent)
            await _eventSearchSemaphore.WaitAsync();
            try
            {
                // Additional delay before search
                await Task.Delay(EventSearchDelayMs);
                _logger.LogDebug("[Automatic Search] Searching: {Description}", target.Description);

                // Each search gets its own scope, and so its own DbContext. Up
                // to three of these run at once and a DbContext is not safe to
                // share between them: concurrent use throws outright, and two
                // saves racing on one context can write each other's half
                // finished work. That is what made a batch search fail here and
                // there, miss grabs, and leave interleaved queue and history
                // rows behind.
                using var scope = _scopeFactory.CreateScope();
                var scopedSearch = scope.ServiceProvider.GetRequiredService<AutomaticSearchService>();
                return await scopedSearch.SearchAndDownloadEventAsync(target.EventId, null, target.Part, isManualSearch: false);
            }
            finally
            {
                _eventSearchSemaphore.Release();
            }
        });

        var results = await Task.WhenAll(tasks);

        var successful = results.Count(r => r.Success);
        _logger.LogInformation("[Automatic Search] Completed: {Success}/{Total} successful",
            successful, results.Length);

        return results.ToList();
    }

    // Private helper methods

    /// <summary>
    /// Re-evaluate cached releases against the current quality profile and release profiles
    /// Cached releases have Approved=true and empty Rejections - we need to apply
    /// ReleaseEvaluator logic to enforce CF minimum scores, size limits, and release profile filtering.
    /// </summary>
    private async Task ReEvaluateCachedReleasesAsync(
        List<ReleaseSearchResult> releases,
        int? qualityProfileId,
        string? requestedPart,
        string? sport,
        bool enableMultiPartEpisodes,
        string? eventTitle,
        List<int>? leagueTags = null,
        bool allowHighlights = false,
        string? leagueName = null,
        string? monitoredParts = null)
    {
        if (!releases.Any()) return;

        var acceptAnyMonitoredPart = (await _configService.GetConfigAsync()).AcceptAnyMonitoredPart;
        await _indexerSearchService.EvaluateReleasesAsync(releases, qualityProfileId, requestedPart, sport,
            enableMultiPartEpisodes, eventTitle, leagueTags, allowHighlights, leagueName,
            monitoredParts, acceptAnyMonitoredPart);
    }

    private async Task<DownloadClient?> GetPreferredDownloadClientAsync(string protocol, List<int>? leagueTags = null, int? indexerAssignedClientId = null)
    {
        // Get client types that support this protocol
        var supportedTypes = DownloadClientService.GetClientTypesForProtocol(protocol);

        if (supportedTypes.Count == 0)
        {
            _logger.LogWarning("[Automatic Search] Unknown protocol: {Protocol}", protocol);
            return null;
        }

        // Get highest priority enabled download client that supports this protocol
        var clients = await _db.DownloadClients
            .Where(dc => dc.Enabled && supportedTypes.Contains(dc.Type))
            .OrderBy(dc => dc.Priority)
            .ToListAsync();

        // The indexer's explicitly assigned client wins over priority/tag selection
        var assigned = DownloadClientService.PickAssignedClient(clients, indexerAssignedClientId, _logger, "[Automatic Search]");
        if (assigned != null)
        {
            return assigned;
        }

        // Filter by tag matching (untagged clients apply to all leagues)
        if (leagueTags != null && leagueTags.Count > 0)
        {
            var tagFiltered = clients.Where(dc => Helpers.TagHelper.TagsMatch(dc.Tags, leagueTags)).ToList();
            if (tagFiltered.Any())
                return tagFiltered.First();
        }

        // Fallback: return first untagged client, or first client if no tag filtering
        return clients.Where(dc => dc.Tags.Count == 0).FirstOrDefault() ?? clients.FirstOrDefault();
    }

    /// <summary>
    /// Postponed / cancelled events must never be searched — they won't appear
    /// in indexer results and aren't "missing". Case-insensitive because the DB
    /// stores both Title-case (local) and lowercase (hub) status strings.
    /// Public because the Wanted page's search-all endpoint applies the same
    /// rule when bulk-queueing.
    /// </summary>
    public static bool IsUnsearchableStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return false;
        return status.Equals("Postponed", StringComparison.OrdinalIgnoreCase)
            || status.Equals("Cancelled", StringComparison.OrdinalIgnoreCase)
            || status.Equals("Canceled", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The part a release would fill: the part named in its title or the
    /// requested part when the title names none.
    /// </summary>
    private string? EffectivePart(Helpers.PartIdentityResolution identity, string? requestedPart, Event evt,
        string releaseTitle, bool isPack, bool acceptAnyMonitoredPart = false)
    {
        if (identity.Kind == Helpers.PartIdentityKind.NotApplicable)
            return null;
        if (identity.Kind == Helpers.PartIdentityKind.CompleteEventLabel)
            return EventPartDetector.FullEventSegmentName;
        var detected = _partDetector.DetectPart(releaseTitle, evt.Sport ?? string.Empty, evt.Title, evt.League?.Name)?.SegmentName;
        if (acceptAnyMonitoredPart)
        {
            // With the toggle on, every partless or explicit release is still
            // read as the part the event fills. A requested part that the
            // release matches is returned as-is.
            if (identity.Kind == Helpers.PartIdentityKind.ExplicitPart)
            {
                // An explicit request on an unlabelled release the evaluator
                // accepted as the main card keeps the requested part. The fill
                // rule only applies when the release names or detects a part.
                var named = Helpers.PartIdentityResolver.NamedPartNames(
                    releaseTitle, evt.Sport, evt.Title, evt.League?.Name);
                if (detected is null && named.Count == 0)
                    return identity.Part?.SegmentName ?? requestedPart;
                return MonitoredFillingPart(releaseTitle, evt, detected, requestedPart, false);
            }
            if (string.IsNullOrEmpty(requestedPart) && !isPack)
            {
                // A fill that comes back null because no monitored part is named
                // still names a part; fall back to the detected part so the
                // monitored-part filter rejects the release, as the RSS path does.
                return MonitoredFillingPart(releaseTitle, evt, detected, null, false) ?? detected;
            }
        }
        if (identity.Kind == Helpers.PartIdentityKind.Unlabelled && string.IsNullOrEmpty(requestedPart) && !isPack)
            return detected;
        return identity.Part?.SegmentName ?? requestedPart;
    }

    /// <summary>
    /// The part a release fills when the accept-any-monitored-part toggle is on.
    /// Delegates to the shared rule in PartIdentityResolver.MonitoredPartFill.
    /// </summary>
    private string? MonitoredFillingPart(string releaseTitle, Event evt, string? detected, string? requestedPart, bool fallbackToRequest)
        => Helpers.PartIdentityResolver.MonitoredPartFill(evt, releaseTitle, detected, requestedPart, fallbackToRequest);

    /// <summary>
    /// The held file a release for this part is measured against: that
    /// part's file, or for no part (or the full event) the first held file,
    /// which HeldFiles orders whole-event first. With wholeFileOnly, only a
    /// whole-event file counts, so a part file never blocks a whole release.
    /// </summary>
    private static EventFile? HeldFileForPart(IEnumerable<EventFile> heldFiles, string? effectivePart, Event evt,
        bool wholeFileOnly = false)
    {
        if (string.IsNullOrEmpty(effectivePart) || EventPartDetector.IsFullEvent(effectivePart))
            return wholeFileOnly
                ? heldFiles.FirstOrDefault(EventPartDetector.IsWholeEventFile)
                : heldFiles.FirstOrDefault();

        var partNumber = EventPartDetector.GetSegmentDefinitions(evt.Sport ?? string.Empty, evt.Title, evt.League?.Name)
            .FirstOrDefault(part => string.Equals(part.Name, effectivePart, StringComparison.OrdinalIgnoreCase))?.PartNumber;
        return heldFiles.FirstOrDefault(file =>
                   string.Equals(file.PartName, effectivePart, StringComparison.OrdinalIgnoreCase))
               ?? (partNumber > 0
                   ? heldFiles.FirstOrDefault(file => file.PartNumber == partNumber)
                   : null);
    }

    /// <summary>
    /// Extract resolution from quality string (handles multiple formats)
    /// Supports: "1080p WEB-DL" (EventFile format), "WEBDL-1080p" (Release format), etc.
    /// </summary>
    private static string? ExtractResolution(string? quality)
    {
        if (string.IsNullOrEmpty(quality)) return null;

        // Match common resolution patterns: 2160p, 1080p, 720p, 480p, 360p
        var match = System.Text.RegularExpressions.Regex.Match(
            quality,
            @"\b(2160p|1080p|720p|480p|360p|4K)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        if (match.Success)
        {
            var resolution = match.Value.ToLower();
            // Normalize 4K to 2160p
            return resolution == "4k" ? "2160p" : resolution;
        }

        return null;
    }

    /// <summary>
    /// Build quality string in standard format for group matching
    /// Converts source formats like "WEB-DL" to "WEBDL-1080p"
    /// </summary>
    private static string? BuildQualityString(string? source, string? resolution)
    {
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(resolution))
            return null;

        // Normalize source names (WEB-DL -> WEBDL, Web-DL -> WEBDL)
        var normalizedSource = source
            .Replace("-", "")
            .Replace(" ", "");

        return $"{normalizedSource}-{resolution}";
    }

    /// <summary>
    /// Quality group mappings - matches ReleaseEvaluator.QualityGroupMappings
    /// WEB groups contain both WEBDL and WEBRip as equivalent qualities
    /// </summary>
    private static readonly Dictionary<string, string[]> QualityGroupMappings = new()
    {
        // WEB groups - WEBDL and WEBRip are equivalent at each resolution
        { "WEB 2160p", new[] { "WEBDL-2160p", "WEBRip-2160p", "WEB-DL-2160p", "WEBDL2160p" } },
        { "WEB 1080p", new[] { "WEBDL-1080p", "WEBRip-1080p", "WEB-DL-1080p", "WEBDL1080p" } },
        { "WEB 720p", new[] { "WEBDL-720p", "WEBRip-720p", "WEB-DL-720p", "WEBDL720p" } },
        { "WEB 480p", new[] { "WEBDL-480p", "WEBRip-480p", "WEB-DL-480p", "WEBDL480p" } },

        // HDTV groups
        { "HDTV 2160p", new[] { "HDTV-2160p", "HDTV2160p" } },
        { "HDTV 1080p", new[] { "HDTV-1080p", "HDTV1080p" } },
        { "HDTV 720p", new[] { "HDTV-720p", "HDTV720p" } },

        // Bluray groups
        { "Bluray 2160p", new[] { "Bluray-2160p", "BluRay-2160p", "Bluray2160p" } },
        { "Bluray 1080p", new[] { "Bluray-1080p", "BluRay-1080p", "Bluray1080p" } },
        { "Bluray 720p", new[] { "Bluray-720p", "BluRay-720p", "Bluray720p" } },
    };

    /// <summary>
    /// Find which quality group a quality string belongs to
    /// e.g., "WEBDL-1080p" and "WEBRip-1080p" both return "WEB 1080p"
    /// </summary>
    private static string? FindQualityGroup(string? quality)
    {
        if (string.IsNullOrEmpty(quality)) return null;

        foreach (var (groupName, members) in QualityGroupMappings)
        {
            if (members.Any(m => quality.Contains(m.Replace("-", ""), StringComparison.OrdinalIgnoreCase) ||
                                 m.Equals(quality, StringComparison.OrdinalIgnoreCase)))
            {
                return groupName;
            }
        }

        // Try to match by resolution and source type
        var resolution = ExtractResolution(quality);
        if (resolution != null)
        {
            if (quality.Contains("WEB", StringComparison.OrdinalIgnoreCase))
                return $"WEB {resolution}";
            if (quality.Contains("HDTV", StringComparison.OrdinalIgnoreCase))
                return $"HDTV {resolution}";
            if (quality.Contains("Blu", StringComparison.OrdinalIgnoreCase))
                return $"Bluray {resolution}";
        }

        return null;
    }

    /// <summary>
    /// Parse the user-configurable retry backoff CSV (e.g. "30,60,120,240,480")
    /// into a minutes array. Falls back to the default schedule on any parse
    /// error so a malformed config never blocks searches entirely.
    /// </summary>
    internal static int[] ParseRetryBackoff(string? csv)
    {
        var defaults = new[] { 30, 60, 120, 240, 480 };
        if (string.IsNullOrWhiteSpace(csv)) return defaults;
        try
        {
            var parsed = csv
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => int.TryParse(s, out var n) ? n : -1)
                .Where(n => n > 0)
                .ToArray();
            return parsed.Length > 0 ? parsed : defaults;
        }
        catch
        {
            return defaults;
        }
    }
}

/// <summary>
/// Result of automatic search operation
/// </summary>
public class AutomaticSearchResult
{
    public bool SearchComplete { get; set; }
    public List<IndexerSearchDiagnostic> SearchDiagnostics { get; set; } = new();
    public int EventId { get; set; }
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public int ReleasesFound { get; set; }
    public string? SelectedRelease { get; set; }
    public string? SelectedIndexer { get; set; }
    public string? Quality { get; set; }
    public string? DownloadId { get; set; }
    public int? QueueItemId { get; set; }
}

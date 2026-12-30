using Sportarr.Api.Helpers;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;

namespace Sportarr.Api.Services;

/// <summary>
/// RSS Sync background service — passive discovery of new releases.
///
/// CRITICAL ARCHITECTURAL CHANGE:
/// - OLD APPROACH: Search per monitored event = N queries per sync (thousands of queries/day)
/// - NEW APPROACH: Fetch RSS feeds once per indexer = M queries per sync (24-100 queries/day)
///
/// How RSS sync works:
/// 1. Every X minutes (default 15), fetch RSS feeds from all RSS-enabled indexers
/// 2. RSS feeds return the latest 50-100 releases WITHOUT a search query
/// 3. Locally compare those releases against ALL monitored items
/// 4. If a release matches a monitored event, grab it
///
/// This is much more efficient because:
/// - 10 indexers = 10 queries every 15 min = 960 queries/day
/// - vs 100 events * 10 indexers = 1000 queries every 15 min = 96,000 queries/day
/// </summary>
public class RssSyncService : BackgroundService
{
    // How long a paused or warning grab keeps blocking an equal release.
    private static readonly TimeSpan HeldDownloadMaxAge = TimeSpan.FromHours(24);

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<RssSyncService> _logger;
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    // Track when we last did a sync for catch-up logic
    private DateTime _lastSyncTime = DateTime.MinValue;

    // A release can stay in the feed for days. This set makes sure the
    // process reports it once. A failed send removes its keys again.
    private const int MaxReportedObservations = 5000;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _reportedObservations = new(StringComparer.Ordinal);

    public RssSyncService(
        IServiceProvider serviceProvider,
        ILogger<RssSyncService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("[RSS Sync] Service started - passive discovery enabled");

        // Wait before starting to allow app to fully initialize
        await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Load config to get current interval
                using var scope = _serviceProvider.CreateScope();
                var configService = scope.ServiceProvider.GetRequiredService<ConfigService>();
                var config = await configService.GetConfigAsync();

                // Validate and clamp interval to safe bounds (min 10, max 120 minutes)
                var intervalMinutes = Math.Clamp(config.RssSyncInterval, 10, 120);
                var syncInterval = TimeSpan.FromMinutes(intervalMinutes);

                _logger.LogInformation("[RSS Sync] Starting RSS sync cycle (interval: {Interval} min)", intervalMinutes);

                await SyncNowAsync(stoppingToken);

                _lastSyncTime = DateTime.UtcNow;

                await Task.Delay(syncInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Normal shutdown
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[RSS Sync] Error during RSS sync");
                // Wait 5 minutes before retrying on error
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
            }
        }

        _logger.LogInformation("[RSS Sync] Service stopped");
    }

    public async Task SyncNowAsync(CancellationToken cancellationToken)
    {
        await _syncGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await PerformRssSyncAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            _syncGate.Release();
        }
    }

    /// <summary>
    /// Perform a passive RSS sync:
    /// 1. Fetch all RSS feeds (ONE query per indexer)
    /// 2. Match releases locally against monitored events
    /// 3. Grab matching releases
    /// </summary>
    protected virtual async Task PerformRssSyncAsync(CancellationToken cancellationToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        var indexerSearchService = scope.ServiceProvider.GetRequiredService<IndexerSearchService>();
        var downloadClientService = scope.ServiceProvider.GetRequiredService<DownloadClientService>();
        var notificationService = scope.ServiceProvider.GetRequiredService<NotificationService>();
        var delayProfileService = scope.ServiceProvider.GetRequiredService<DelayProfileService>();
        var configService = scope.ServiceProvider.GetRequiredService<ConfigService>();
        var partDetector = scope.ServiceProvider.GetRequiredService<EventPartDetector>();
        var releaseMatchingService = scope.ServiceProvider.GetRequiredService<ReleaseMatchingService>();
        var releaseMatchScorer = scope.ServiceProvider.GetRequiredService<ReleaseMatchScorer>();
        var releaseEvaluator = scope.ServiceProvider.GetRequiredService<ReleaseEvaluator>();
        var releaseProfileService = scope.ServiceProvider.GetRequiredService<ReleaseProfileService>();

        var config = await configService.GetConfigAsync();

        // STEP 1: Fetch RSS feeds from all indexers (ONE query per indexer)
        var allReleases = await indexerSearchService.FetchAllRssFeedsAsync(config.MaxRssReleasesPerIndexer);

        if (!allReleases.Any())
        {
            _logger.LogDebug("[RSS Sync] No releases found in RSS feeds");
            return;
        }

        _logger.LogInformation("[RSS Sync] Fetched {Count} releases from RSS feeds", allReleases.Count);

        // Filter releases by age limit (use the more restrictive of RSS age limit and indexer retention)
        var rssAgeLimit = config.RssReleaseAgeLimit;
        var indexerRetention = config.IndexerRetention;
        var effectiveAgeLimit = indexerRetention > 0
            ? Math.Min(rssAgeLimit, indexerRetention)
            : rssAgeLimit;
        var ageCutoff = DateTime.UtcNow.AddDays(-effectiveAgeLimit);
        var recentReleases = allReleases
            .Where(r => r.PublishDate >= ageCutoff)
            .ToList();

        _logger.LogDebug("[RSS Sync] {Count} releases within {Days}-day age limit (RSS limit: {RssLimit}, Indexer retention: {Retention})",
            recentReleases.Count, effectiveAgeLimit, rssAgeLimit, indexerRetention > 0 ? indexerRetention : "disabled");

        // STEP 2: Get all monitored events that have aired. Pre-event scene
        // fakes are rejected at the release level (PublishDate < EventDate),
        // so the trigger here is just "the event has started." This avoids
        // gating sport durations differently (a 90m soccer match vs a 6h MMA
        // PPV both work the same way).
        var nowUtc = DateTime.UtcNow;
        var monitoredEvents = await db.Events
            .Include(e => e.League)
            .ThenInclude(l => l!.RootFolder)
            .Include(e => e.HomeTeam)
            .Include(e => e.AwayTeam)
            // Postponed / cancelled events never produce releases and aren't
            // missing — exclude them so RSS matching never targets them.
            .Where(e => e.Monitored && e.League != null && e.EventDate <= nowUtc
                && e.Status != "Postponed" && e.Status != "postponed"
                && e.Status != "Cancelled" && e.Status != "cancelled"
                && e.Status != "Canceled" && e.Status != "canceled")
            .ToListAsync(cancellationToken);

        if (!monitoredEvents.Any())
        {
            _logger.LogDebug("[RSS Sync] No monitored events have aired yet");
            return;
        }

        // Split into missing vs upgrade candidates
        var missingEvents = monitoredEvents.Where(e => !e.HasFile).ToList();
        var upgradeEvents = monitoredEvents.Where(e => e.HasFile).ToList();

        _logger.LogInformation("[RSS Sync] Matching {ReleaseCount} releases against {Missing} missing + {Upgrade} upgrade candidates",
            recentReleases.Count, missingEvents.Count, upgradeEvents.Count);

        int newDownloadsAdded = 0;
        int upgradesFound = 0;
        int matchedReleases = 0;

        // Pre-load quality profiles, custom formats, and release profiles for evaluation.
        // Note: Specifications is stored as JSON in CustomFormat, not a navigation property, so no Include needed.
        var qualityProfiles = await db.QualityProfiles.ToListAsync(cancellationToken);
        var customFormats = await db.CustomFormats.ToListAsync(cancellationToken);
        var qualityDefinitions = await db.QualityDefinitions.ToListAsync(cancellationToken);
        var releaseProfiles = await releaseProfileService.LoadReleaseProfilesAsync();
        var earlyReleaseLimits = await db.Indexers
            .Where(i => i.EarlyReleaseLimit.HasValue)
            .Select(i => new { i.Id, i.EarlyReleaseLimit })
            .ToDictionaryAsync(i => i.Id, i => i.EarlyReleaseLimit, cancellationToken);
        var knownLeagues = await LeagueMatchContext.LoadAsync(db, cancellationToken);
        var releaseDates = recentReleases
            .Select(release => releaseMatchingService.ParseRelease(release.Title).EventDate)
            .Where(date => date.HasValue)
            .Select(date => date!.Value)
            .ToArray();
        var datePeerLeagueIds = monitoredEvents
            .Where(EventDateMatchContext.ShouldLoadPeers)
            .Select(evt => evt.LeagueId)
            .Where(leagueId => leagueId.HasValue)
            .Select(leagueId => leagueId!.Value)
            .Distinct()
            .ToArray();
        var datePeers = await EventDateMatchContext.LoadAsync(
            db,
            releaseDates,
            datePeerLeagueIds,
            cancellationToken);
        var roundRaceNumbersByRound = await LoadSupercarsRoundRaceNumbersAsync(
            db, monitoredEvents, cancellationToken);
        var nascarVenues = await LoadNascarVenueContextsAsync(db, monitoredEvents, cancellationToken);

        _logger.LogDebug("[RSS Sync] Loaded {ProfileCount} quality profiles, {FormatCount} custom formats, {ReleaseProfileCount} release profiles for evaluation",
            qualityProfiles.Count, customFormats.Count, releaseProfiles.Count);

        var monitoredLeagues = config.SendAnonymousUsageData
            ? await db.Leagues
                .AsNoTracking()
                .Where(league => league.Monitored && league.ExternalId != null && league.ExternalId != "")
                .ToListAsync(cancellationToken)
            : new List<League>();
        var knownEventDays = await LoadKnownEventDaysAsync(db, monitoredLeagues, nowUtc, cancellationToken);
        var observations = new List<EventObservation>();

        // STEP 3: For each release, check if it matches any monitored event
        // This is the inverse of the old approach (per-event search)
        foreach (var release in recentReleases)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                // Try to match this release to a monitored event
                var matchedEvent = FindMatchingEvent(
                    release,
                    monitoredEvents,
                    releaseMatchingService,
                    releaseMatchScorer,
                    partDetector,
                    config.EnableMultiPartEpisodes,
                    earlyReleaseLimits,
                    knownLeagues,
                    datePeers,
                    roundRaceNumbersByRound,
                    nascarVenues,
                    config.AcceptAnyMonitoredPart);

                if (matchedEvent == null)
                {
                    if (config.SendAnonymousUsageData)
                    {
                        CollectObservation(release.Title, () => releaseMatchingService.ParseRelease(release.Title),
                            monitoredLeagues, knownEventDays, nowUtc, observations);
                    }
                    continue;
                }

                matchedReleases++;

                // Evaluate release against quality profile and custom formats.
                // This is the SAME evaluation that manual search uses — identical decision engine.
                var qualityProfile = ResolveQualityProfile(matchedEvent, qualityProfiles);

                if (qualityProfile != null)
                {
                    EvaluateMatchedRelease(
                        release, matchedEvent, qualityProfile, customFormats, qualityDefinitions, releaseProfiles,
                        releaseEvaluator, releaseProfileService, config.EnableMultiPartEpisodes,
                        config.DefaultSportsRuntimeMinutes,
                        matchedEvent.MonitoredParts ?? matchedEvent.League?.MonitoredParts,
                        config.AcceptAnyMonitoredPart);
                    await LiftRejectionsWhenReplacingIptvRecordingAsync(
                        db, release, matchedEvent, config, partDetector, cancellationToken);

                    // Skip if evaluation rejected the release
                    if (release.Rejections.Any())
                    {
                        // Info, not Debug: this fires only for releases that already
                        // matched a monitored event, so it is low volume and it is the
                        // line operators need to see why a matched release was not taken.
                        _logger.LogInformation("[RSS Sync] Skipping matched release '{Release}' for '{Event}': {Rejections}",
                            release.Title, matchedEvent.Title, string.Join(", ", release.Rejections));
                        continue;
                    }
                }

                // Check if we should grab this release (now returns part info too)
                using var eventDecision = await downloadClientService.EnterEventDecisionAsync(matchedEvent.Id, cancellationToken);
                var shouldGrab = await ShouldGrabReleaseAsync(
                    db, matchedEvent, release, config, qualityProfile, partDetector, delayProfileService,
                    downloadClientService, releaseProfileService, releaseProfiles, cancellationToken);

                if (!shouldGrab.Grab)
                {
                    _logger.LogInformation("[RSS Sync] Not grabbing matched release '{Release}' for '{Event}': {Reason}",
                        release.Title, matchedEvent.Title, shouldGrab.Reason);
                    continue;
                }

                // GRAB IT! (pass the detected part)
                var cascadeParts = await GetCascadingPartSearchTargetsAsync(
                    db, matchedEvent, release.Quality, shouldGrab.ReleasePart, qualityProfile, config, cancellationToken);
                var grabbed = await GrabReleaseAsync(
                    db, matchedEvent, release, downloadClientService, notificationService, shouldGrab.ReleasePart, cancellationToken);
                eventDecision.Dispose();

                if (grabbed)
                {
                    StartCascadingPartSearchesAfterGrab(matchedEvent, release.Quality, shouldGrab.ReleasePart, cascadeParts);
                    if (matchedEvent.HasFile)
                    {
                        upgradesFound++;
                        _logger.LogInformation("[RSS Sync] 🔄 Quality upgrade grabbed: {Release} for {Event}",
                            release.Title, matchedEvent.Title);
                    }
                    else
                    {
                        newDownloadsAdded++;
                        _logger.LogInformation("[RSS Sync] ✓ Grabbed: {Release} for {Event}",
                            release.Title, matchedEvent.Title);
                    }

                    // Rate limiting between grabs
                    await Task.Delay(1000, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[RSS Sync] Error processing release: {Release}", release.Title);
            }
        }

        // Zero matches across a non-empty feed is almost always the category
        // filter, not matching: RSS requests are category-filtered while
        // searches are not, so releases filed under categories outside the
        // configured list never reach the matcher at all. Say so, or the
        // operator has nothing to go on ("searches work, RSS never does").
        if (matchedReleases == 0 && recentReleases.Count > 0)
        {
            _logger.LogInformation("[RSS Sync] None of the {Count} fetched releases matched a monitored event. If manual or automatic searches DO find releases for these events, check each indexer's Categories setting: RSS fetches are category-filtered (searches are not), so sports releases your tracker files under other categories never appear in the feed.",
                recentReleases.Count);
        }

        await SubmitObservationsAsync(scope, configService, observations);

        _logger.LogInformation("[RSS Sync] Completed - {New} new downloads, {Upgrades} quality upgrades",
            newDownloadsAdded, upgradesFound);
    }

    private void CollectObservation(
        string releaseTitle,
        Func<SportsParseResult> parsed,
        IReadOnlyCollection<League> monitoredLeagues,
        IReadOnlySet<(int LeagueId, DateTime Day)> knownEventDays,
        DateTime nowUtc,
        List<EventObservation> observations)
    {
        if (observations.Count >= EventObservationCollector.MaxPerBatch)
            return;
        EventObservation? observation;
        try
        {
            observation = EventObservationCollector.FromUnmatchedRelease(
                releaseTitle, parsed(), monitoredLeagues, nowUtc, knownEventDays);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[RSS Sync] Usage-data check skipped for {Title}", releaseTitle);
            return;
        }
        if (observation == null)
            return;
        // A full set is cleared, not trimmed. Old keys are sent again, and
        // the metadata service merges repeats.
        if (_reportedObservations.Count >= MaxReportedObservations)
            _reportedObservations.Clear();
        if (!_reportedObservations.TryAdd(observation.DedupeKey, 0))
            return;
        observations.Add(observation);
    }

    /// <summary>
    /// Opt-out via Settings > General > Analytics. The sync never waits on
    /// this call.
    /// </summary>
    private async Task SubmitObservationsAsync(
        IServiceScope scope,
        ConfigService configService,
        List<EventObservation> observations)
    {
        if (observations.Count == 0)
            return;
        try
        {
            // Read the live config again. A user who opts out during a long
            // sync then sends nothing.
            var config = await configService.GetConfigAsync();
            if (!config.SendAnonymousUsageData)
            {
                ForgetObservations(observations);
                return;
            }
            var installId = await configService.GetOrCreateAnalyticsInstanceIdAsync();
            if (installId == null)
            {
                ForgetObservations(observations);
                return;
            }
            var client = scope.ServiceProvider.GetRequiredService<SportarrApiClient>();
            _logger.LogDebug("[RSS Sync] Reporting {Count} unmatched releases as usage data", observations.Count);
            _ = client.SubmitEventObservationsAsync(installId, observations)
                .ContinueWith(task =>
                {
                    // A failed send must not block the next sync from trying again.
                    if (!task.IsCompletedSuccessfully || !task.Result)
                        ForgetObservations(observations);
                }, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            ForgetObservations(observations);
            _logger.LogDebug(ex, "[RSS Sync] Usage-data report skipped");
        }
    }

    /// <summary>
    /// Days in the report window on which each monitored league already has
    /// an event, monitored or not. A release on such a day is not a missing
    /// event. It can be an event that the user does not monitor.
    /// </summary>
    private static async Task<IReadOnlySet<(int LeagueId, DateTime Day)>> LoadKnownEventDaysAsync(
        SportarrDbContext db,
        IReadOnlyCollection<League> monitoredLeagues,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        if (monitoredLeagues.Count == 0)
            return new HashSet<(int, DateTime)>();

        var leagueIds = monitoredLeagues.Select(league => league.Id).ToList();
        var from = nowUtc.Date - EventObservationCollector.LookBack - TimeSpan.FromDays(1);
        var to = nowUtc.Date + EventObservationCollector.LookAhead + TimeSpan.FromDays(2);
        var rows = await db.Events
            .AsNoTracking()
            .Where(evt => evt.LeagueId != null && leagueIds.Contains(evt.LeagueId.Value)
                && evt.EventDate >= from && evt.EventDate < to)
            .Select(evt => new { LeagueId = evt.LeagueId!.Value, evt.EventDate })
            .ToListAsync(cancellationToken);
        return rows.Select(row => (row.LeagueId, row.EventDate.Date)).ToHashSet();
    }

    private void ForgetObservations(IEnumerable<EventObservation> observations)
    {
        foreach (var observation in observations)
            _reportedObservations.TryRemove(observation.DedupeKey, out _);
    }

    /// <summary>
    /// Evaluate a release that already matched a monitored event: quality
    /// profile, custom formats, then release profiles. Mutates the release's
    /// evaluation fields (Quality, scores, Approved, Rejections). Shared by
    /// the RSS loop and pushed releases so both run the identical decision
    /// engine.
    /// </summary>
    private void EvaluateMatchedRelease(
        ReleaseSearchResult release,
        Event matchedEvent,
        QualityProfile qualityProfile,
        List<CustomFormat> customFormats,
        List<QualityDefinition> qualityDefinitions,
        List<ReleaseProfile> releaseProfiles,
        ReleaseEvaluator releaseEvaluator,
        ReleaseProfileService releaseProfileService,
        bool enableMultiPartEpisodes,
        int defaultRuntimeMinutes,
        string? monitoredParts = null,
        bool acceptAnyMonitoredPart = false)
    {
        var isPack = PackImportBoundary.IsPackRelease(
            release.Title, release.IsPack, release.SportarrLeagueId, release.SportarrEventId);
        var evaluation = releaseEvaluator.EvaluateRelease(
            release,
            qualityProfile,
            customFormats,
            qualityDefinitions,
            requestedPart: null, // Passive discovery doesn't request specific parts
            sport: matchedEvent.Sport,
            enableMultiPartEpisodes: EventPartDetector.UsesParts(enableMultiPartEpisodes, matchedEvent),
            eventTitle: matchedEvent.Title,
            runtimeMinutes: defaultRuntimeMinutes,
            allowHighlights: matchedEvent.League?.AllowHighlights ?? false,
            isSizeExemptPack: isPack,
            leagueName: matchedEvent.League?.Name,
            monitoredParts: monitoredParts,
            acceptAnyMonitoredPart: acceptAnyMonitoredPart);

        // Apply evaluation results to release (same as IndexerSearchService does)
        release.Quality = evaluation.Quality;
        release.QualityScore = evaluation.QualityScore;
        release.CustomFormatScore = evaluation.CustomFormatScore;
        release.Score = evaluation.TotalScore;
        release.Approved = evaluation.Approved && !evaluation.Rejections.Any();
        release.Rejections = evaluation.Rejections;

        // Apply release profile filtering (Required/Ignored keywords, Preferred score)
        if (releaseProfiles.Any())
        {
            var profileEval = releaseProfileService.EvaluateRelease(release, releaseProfiles, matchedEvent.League?.Tags);

            // Add rejections from release profiles
            if (profileEval.IsRejected)
            {
                release.Approved = false;
                release.Rejections.AddRange(profileEval.Rejections);
            }

            // Add preferred score to custom format score (affects ranking)
            if (profileEval.PreferredScore != 0)
            {
                release.CustomFormatScore += profileEval.PreferredScore;
                release.Score += profileEval.PreferredScore;
            }
        }

        _logger.LogDebug("[RSS Sync] Evaluated '{Release}': Quality={Quality} ({QScore}), CF={CScore}, Approved={Approved}",
            release.Title, release.Quality, release.QualityScore, release.CustomFormatScore, release.Approved);
    }

    /// <summary>
    /// Under source precedence a release that would replace an IPTV
    /// recording isn't held to the quality profile's allowed qualities or
    /// minimum format score. The part is found the way ShouldGrabReleaseAsync
    /// finds it.
    /// </summary>
    private static async Task LiftRejectionsWhenReplacingIptvRecordingAsync(
        SportarrDbContext db,
        ReleaseSearchResult release,
        Event evt,
        Config config,
        EventPartDetector partDetector,
        CancellationToken cancellationToken)
    {
        if (!config.DvrReplaceRecordingsWithIndexerReleases || !release.Rejections.Any())
            return;

        string? part = null;
        if (EventPartDetector.UsesParts(config.EnableMultiPartEpisodes, evt)
            && EventPartDetector.EventUsesMultiPart(evt.Title, evt.Sport ?? "", evt.League?.Name))
        {
            part = partDetector.DetectPart(release.Title, evt.Sport ?? "", evt.Title, evt.League?.Name)?.SegmentName
                ?? EventPartDetector.GetMainPartName(evt.Sport ?? "", evt.Title, evt.League?.Name);
        }

        // A null part here means the event isn't multi-part, so only the
        // whole-event file counts, as in ShouldGrabReleaseAsync.
        var heldFiles = await db.EventFiles.AsNoTracking()
            .HeldFiles(evt.Id)
            .ToListAsync(cancellationToken);
        if (part != null && heldFiles.Any(f => f.PartName == null))
            return;
        if (release.IsPack && heldFiles.Any(f => !f.IsIptvRecording))
            return;
        var heldFile = heldFiles.FirstOrDefault(f => f.PartName == part);
        if (Helpers.SourcePrecedence.IndexerReleaseReplaces(config, heldFile))
            Helpers.SourcePrecedence.LiftQualityProfileRejections(release);
    }

    /// <summary>
    /// Run a single externally pushed release (autobrr and similar IRC
    /// announce / RSS watchers posting to the v3-compatible
    /// /api/v3/release/push endpoint) through the exact same
    /// match → evaluate → grab pipeline as the RSS sync loop, and report the
    /// decision back so the pusher can log approved/rejected with reasons.
    /// </summary>
    public async Task<PushedReleaseOutcome> ProcessPushedReleaseAsync(
        ReleaseSearchResult release,
        CancellationToken cancellationToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        var downloadClientService = scope.ServiceProvider.GetRequiredService<DownloadClientService>();
        var notificationService = scope.ServiceProvider.GetRequiredService<NotificationService>();
        var delayProfileService = scope.ServiceProvider.GetRequiredService<DelayProfileService>();
        var configService = scope.ServiceProvider.GetRequiredService<ConfigService>();
        var partDetector = scope.ServiceProvider.GetRequiredService<EventPartDetector>();
        var releaseMatchingService = scope.ServiceProvider.GetRequiredService<ReleaseMatchingService>();
        var releaseMatchScorer = scope.ServiceProvider.GetRequiredService<ReleaseMatchScorer>();
        var releaseEvaluator = scope.ServiceProvider.GetRequiredService<ReleaseEvaluator>();
        var releaseProfileService = scope.ServiceProvider.GetRequiredService<ReleaseProfileService>();

        var config = await configService.GetConfigAsync();

        // Same candidate set as the RSS loop: monitored, aired, not
        // postponed/cancelled. A pushed release for an event that hasn't
        // started yet is a pre-air fake by definition, so the gate applies
        // to pushes too.
        var nowUtc = DateTime.UtcNow;
        var monitoredEvents = await db.Events
            .Include(e => e.League)
            .ThenInclude(l => l!.RootFolder)
            .Include(e => e.HomeTeam)
            .Include(e => e.AwayTeam)
            .Where(e => e.Monitored && e.League != null && e.EventDate <= nowUtc
                && e.Status != "Postponed" && e.Status != "postponed"
                && e.Status != "Cancelled" && e.Status != "cancelled"
                && e.Status != "Canceled" && e.Status != "canceled")
            .ToListAsync(cancellationToken);

        if (!monitoredEvents.Any())
        {
            return new PushedReleaseOutcome(false, false, null,
                new List<string> { "No monitored events have aired yet" });
        }

        var earlyReleaseLimits = await db.Indexers
            .Where(i => i.EarlyReleaseLimit.HasValue)
            .Select(i => new { i.Id, i.EarlyReleaseLimit })
            .ToDictionaryAsync(i => i.Id, i => i.EarlyReleaseLimit, cancellationToken);
        var knownLeagues = await LeagueMatchContext.LoadAsync(db, cancellationToken);
        var parsedReleaseDate = releaseMatchingService.ParseRelease(release.Title).EventDate;
        var datePeerLeagueIds = monitoredEvents
            .Where(EventDateMatchContext.ShouldLoadPeers)
            .Select(evt => evt.LeagueId)
            .Where(leagueId => leagueId.HasValue)
            .Select(leagueId => leagueId!.Value)
            .Distinct()
            .ToArray();
        var datePeers = await EventDateMatchContext.LoadAsync(
            db,
            parsedReleaseDate.HasValue ? new[] { parsedReleaseDate.Value } : Array.Empty<DateTime>(),
            datePeerLeagueIds,
            cancellationToken);
        var roundRaceNumbersByRound = await LoadSupercarsRoundRaceNumbersAsync(
            db, monitoredEvents, cancellationToken);
        var nascarVenues = await LoadNascarVenueContextsAsync(db, monitoredEvents, cancellationToken);

        var matchedEvent = FindMatchingEvent(
            release,
            monitoredEvents,
            releaseMatchingService,
            releaseMatchScorer,
            partDetector,
            config.EnableMultiPartEpisodes,
            earlyReleaseLimits,
            knownLeagues,
            datePeers,
            roundRaceNumbersByRound,
            nascarVenues,
            config.AcceptAnyMonitoredPart);

        if (matchedEvent == null)
        {
            return new PushedReleaseOutcome(false, false, null,
                new List<string> { "No monitored event matched this release title" });
        }

        var qualityProfiles = await db.QualityProfiles.ToListAsync(cancellationToken);
        var customFormats = await db.CustomFormats.ToListAsync(cancellationToken);
        var qualityDefinitions = await db.QualityDefinitions.ToListAsync(cancellationToken);
        var releaseProfiles = await releaseProfileService.LoadReleaseProfilesAsync();

        var qualityProfile = ResolveQualityProfile(matchedEvent, qualityProfiles);

        if (qualityProfile != null)
        {
            EvaluateMatchedRelease(
                release, matchedEvent, qualityProfile, customFormats, qualityDefinitions, releaseProfiles,
                releaseEvaluator, releaseProfileService, config.EnableMultiPartEpisodes,
                config.DefaultSportsRuntimeMinutes,
                matchedEvent.MonitoredParts ?? matchedEvent.League?.MonitoredParts,
                config.AcceptAnyMonitoredPart);
            await LiftRejectionsWhenReplacingIptvRecordingAsync(
                db, release, matchedEvent, config, partDetector, cancellationToken);

            if (release.Rejections.Any())
                return new PushedReleaseOutcome(false, false, matchedEvent.Title, release.Rejections.ToList());
        }

        using var eventDecision = await downloadClientService.EnterEventDecisionAsync(matchedEvent.Id, cancellationToken);
        var shouldGrab = await ShouldGrabReleaseAsync(
            db, matchedEvent, release, config, qualityProfile, partDetector, delayProfileService,
            downloadClientService, releaseProfileService, releaseProfiles, cancellationToken);

        if (!shouldGrab.Grab)
        {
            // A delay-profile hold isn't a rejection: the release sits in
            // PendingReleases and the reaper grabs the best-of-window when the
            // timer expires, so report it as temporarily rejected.
            var pending = shouldGrab.Reason.StartsWith("Held by delay profile", StringComparison.OrdinalIgnoreCase);
            return new PushedReleaseOutcome(false, pending, matchedEvent.Title,
                new List<string> { shouldGrab.Reason });
        }

        var cascadeParts = await GetCascadingPartSearchTargetsAsync(
            db, matchedEvent, release.Quality, shouldGrab.ReleasePart, qualityProfile, config, cancellationToken);
        var grabbed = await GrabReleaseAsync(
            db, matchedEvent, release, downloadClientService, notificationService, shouldGrab.ReleasePart, cancellationToken);

        if (!grabbed)
        {
            return new PushedReleaseOutcome(false, false, matchedEvent.Title,
                new List<string> { "Failed to send release to a download client" });
        }

        eventDecision.Dispose();
        StartCascadingPartSearchesAfterGrab(matchedEvent, release.Quality, shouldGrab.ReleasePart, cascadeParts);
        return new PushedReleaseOutcome(true, false, matchedEvent.Title, new List<string>());
    }

    /// <summary>
    /// Network/broadcaster words that appear as branding prefixes on
    /// reposted releases. Used only on the TOKEN DIFFERENCE between two
    /// titles - words both titles share never reach this set, so common
    /// words here can't suppress genuine upgrades.
    /// </summary>
    private static readonly HashSet<string> BroadcasterWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "sky", "sports", "sport", "espn", "espn2", "eurosport", "tnt", "bein",
        "dazn", "peacock", "fox", "nbc", "cbs", "abc", "itv", "tsn", "sportsnet",
        "supersport", "viaplay", "ziggo", "movistar", "canal", "setanta",
        "arena", "stan", "kayo", "star", "premier", "tv", "channel", "network",
    };

    /// <summary>
    /// True when two release titles describe the same content and differ only
    /// by broadcaster branding tokens ("Sky Sports _ Formula1_2026_…" vs
    /// "Formula1.2026.…"). Any non-broadcaster difference (HDR, PROPER, a
    /// different group, another session) keeps normal upgrade rules in play.
    /// </summary>
    internal static bool TitlesDifferOnlyByBroadcasterBranding(string? existingTitle, string? newTitle)
    {
        if (string.IsNullOrWhiteSpace(existingTitle) || string.IsNullOrWhiteSpace(newTitle))
            return false;

        static HashSet<string> Tokens(string title) => title
            .ToLowerInvariant()
            .Split(new[] { ' ', '.', '_', '-', '(', ')', '[', ']' }, StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var existing = Tokens(existingTitle);
        var incoming = Tokens(newTitle);
        if (existing.Count == 0 || incoming.Count == 0)
            return false;

        var difference = existing.Except(incoming).Concat(incoming.Except(existing)).ToList();
        return difference.Count > 0 && difference.All(t => BroadcasterWords.Contains(t));
    }

    /// <summary>
    /// Resolve the quality profile that governs an event, mirroring the
    /// search path: the event's own profile, else its league's, else the
    /// profile flagged default, else the first by id. RSS previously jumped
    /// straight from the event to "first profile in the table", so a user
    /// who disabled upgrades on their league's profile was evaluated against
    /// an unrelated profile that still allowed them, and events with files
    /// were re-grabbed as upgrades.
    /// </summary>
    internal static QualityProfile? ResolveQualityProfile(Event evt, List<QualityProfile> profiles)
    {
        if (evt.QualityProfileId.HasValue)
        {
            var own = profiles.FirstOrDefault(p => p.Id == evt.QualityProfileId.Value);
            if (own != null) return own;
        }
        if (evt.League?.QualityProfileId != null)
        {
            var league = profiles.FirstOrDefault(p => p.Id == evt.League.QualityProfileId.Value);
            if (league != null) return league;
        }
        return profiles.FirstOrDefault(p => p.IsDefault)
            ?? profiles.OrderBy(p => p.Id).FirstOrDefault();
    }

    /// <summary>
    /// Find the BEST monitored event that matches this release.
    /// Evaluates all candidate events, scores each, and returns the
    /// highest-confidence match. Previously this was first-match-wins which
    /// could grab a release for the wrong event when a release matched
    /// multiple monitored events (common for fight cards where Prelims and
    /// Main Card are separate events but share keywords).
    /// </summary>
    private Event? FindMatchingEvent(
        ReleaseSearchResult release,
        List<Event> monitoredEvents,
        ReleaseMatchingService matchingService,
        ReleaseMatchScorer matchScorer,
        EventPartDetector partDetector,
        bool enableMultiPartEpisodes,
        IReadOnlyDictionary<int, int?> earlyReleaseLimits,
        IReadOnlyCollection<League> knownLeagues,
        IReadOnlyCollection<Event> datePeers,
        IReadOnlyDictionary<(int? LeagueId, string? Season, string? Round), List<int>> roundRaceNumbersByRound,
        IReadOnlyDictionary<(int? LeagueId, string? Season), NascarVenueMatchContext> nascarVenues,
        bool acceptAnyMonitoredPart = false)
    {
        Event? bestMatch = null;
        int bestConfidence = int.MinValue;

        // Parse the release title ONCE outside the per-event loop. Without
        // this, ValidateRelease re-runs the sports-pattern regex chain
        // against the same string for every monitored event we test,
        // which becomes O(events × releases) regex work per RSS poll
        // and floods the log sink (see SportsFileNameParser memoization
        // for the related symptom). The cached result is read-only at
        // ValidateRelease's use sites so sharing it across iterations is
        // safe.
        var preParsed = matchingService.ParseRelease(release.Title);
        var earlyLimit = ReleaseMatchingService.ResolveEarlyReleaseLimit(release, earlyReleaseLimits);
        foreach (var evt in monitoredEvents)
        {
            // No keyword pre-filter. The previous implementation required a
            // literal word from evt.Title to appear in the release title,
            // which silently dropped every F1 release: events are titled by
            // grand-prix name (e.g. "Canadian Grand Prix") while scene
            // releases name the country (Canada.Race.2160p...). The same
            // gap hits any sport whose release naming convention diverges
            // from the event title -- motorsport country names, combat
            // event numbers vs PPV titles, etc. ValidateRelease already
            // does its own hard sport/date/year filtering via the
            // ReleaseMatchingService domain logic (DetectDifferentSport,
            // year-bounds checks, etc.), with preParsed memoized above,
            // so per-event validation is cheap enough to skip the brittle
            // keyword prefilter entirely.
            // A "Full Event" event matches as if parts were off.
            var eventUsesParts = EventPartDetector.UsesParts(enableMultiPartEpisodes, evt);
            var requestedPart = eventUsesParts
                ? partDetector.DetectPart(release.Title, evt.Sport ?? string.Empty, evt.Title, evt.League?.Name)?.SegmentName
                : null;
            roundRaceNumbersByRound.TryGetValue((evt.LeagueId, evt.Season, evt.Round), out var roundRaceNumbers);
            var matchResult = matchingService.ValidateRelease(release, evt, requestedPart, eventUsesParts, preParsed,
                earlyReleaseLimitDays: earlyLimit, roundRaceNumbers: roundRaceNumbers,
                knownLeagues: knownLeagues, datePeers: datePeers,
                acceptAnyMonitoredPart: acceptAnyMonitoredPart);
            if (!matchResult.IsMatch || matchResult.IsHardRejection)
                continue;

            var releaseEventId = preParsed.SportarrEventId ?? release.SportarrEventId;
            var exactEventId = !string.IsNullOrEmpty(releaseEventId) &&
                evt.ExternalId?.StartsWith("ev-", StringComparison.OrdinalIgnoreCase) == true &&
                string.Equals(releaseEventId, evt.ExternalId, StringComparison.OrdinalIgnoreCase);
            if (!exactEventId && nascarVenues.TryGetValue((evt.LeagueId, evt.Season), out var venues) &&
                matchScorer.GetNascarLocationScore(release.Title, evt, venues) < 0)
                continue;

            // Honor league custom-search-template required keywords.
            // A league can carry several templates for different release
            // groups. The release only has to satisfy ONE of them: requiring
            // every template's keywords at once would reject everything,
            // since each template names its own group.
            var templates = SearchTemplateList.Parse(evt.League?.SearchQueryTemplate);
            if (templates.Count > 0)
            {
                var keywordSets = templates
                    .Select(ExtractRequiredKeywordsFromTemplate)
                    .ToList();

                // A template built only from tokens ("{HomeTeam} {AwayTeam}")
                // asks for no literal word, so it accepts anything the event
                // matcher already accepted. One of those means no filter at
                // all, rather than one fewer alternative.
                var everyTemplateHasKeywords = keywordSets.All(k => k.Any());

                if (keywordSets.Any() && everyTemplateHasKeywords &&
                    !keywordSets.Any(k => ReleaseSatisfiesTemplateKeywords(release.Title, k)))
                {
                    _logger.LogDebug(
                        "[RSS Sync] Release '{Release}' matched event '{Event}' but satisfied none of the {Count} search template(s)",
                        release.Title, evt.Title, keywordSets.Count);
                    continue;
                }
            }

            if (matchResult.Confidence > bestConfidence)
            {
                bestConfidence = matchResult.Confidence;
                bestMatch = evt;
            }
        }

        if (bestMatch != null)
        {
            _logger.LogDebug("[RSS Sync] Release '{Release}' best match: event '{Event}' (confidence: {Confidence})",
                release.Title, bestMatch.Title, bestConfidence);
        }

        return bestMatch;
    }

    private static async Task<Dictionary<(int? LeagueId, string? Season), NascarVenueMatchContext>>
        LoadNascarVenueContextsAsync(SportarrDbContext db, IReadOnlyCollection<Event> monitoredEvents,
            CancellationToken cancellationToken)
    {
        var contexts = new Dictionary<(int? LeagueId, string? Season), NascarVenueMatchContext>();
        foreach (var group in monitoredEvents
            .Where(evt => evt.League?.Name.StartsWith("NASCAR Cup", StringComparison.OrdinalIgnoreCase) == true)
            .GroupBy(evt => (evt.LeagueId, evt.Season)))
        {
            var context = await NascarVenueMatchContext.LoadAsync(db, group.First(), cancellationToken);
            if (context != null)
                contexts.Add(group.Key, context);
        }

        return contexts;
    }

    private static async Task<Dictionary<(int? LeagueId, string? Season, string? Round), List<int>>> LoadSupercarsRoundRaceNumbersAsync(
        SportarrDbContext db,
        IReadOnlyCollection<Event> monitoredEvents,
        CancellationToken cancellationToken)
    {
        var leagueIds = monitoredEvents
            .Where(evt => evt.LeagueId.HasValue &&
                evt.League?.Name.Contains("Supercars", StringComparison.OrdinalIgnoreCase) == true)
            .Select(evt => evt.LeagueId!.Value)
            .Distinct()
            .ToArray();
        if (leagueIds.Length == 0)
        {
            return new Dictionary<(int?, string?, string?), List<int>>();
        }

        var scheduleEvents = await db.Events
            .AsNoTracking()
            .Where(evt => evt.LeagueId.HasValue && leagueIds.Contains(evt.LeagueId.Value))
            .Select(evt => new { evt.LeagueId, evt.Season, evt.Round, evt.Title })
            .ToListAsync(cancellationToken);

        return scheduleEvents
            .Where(evt => !string.IsNullOrEmpty(evt.Round))
            .GroupBy(evt => (evt.LeagueId, evt.Season, evt.Round))
            .ToDictionary(
                group => group.Key,
                group => ReleaseMatchingService.RaceNumbersInTitles(group.Select(evt => evt.Title)));
    }

    /// <summary>
    /// Extract literal required keywords from a SearchQueryTemplate.
    /// Strips template tokens ({Year}, {Round:00}, etc.) and returns the
    /// remaining words as required keywords for RSS release filtering.
    /// Example: "formula1 f1tv {Year}" -> ["formula1", "f1tv"]
    /// </summary>
    internal static List<string> ExtractRequiredKeywordsFromTemplate(string template)
    {
        var stripped = Regex.Replace(template, @"\{[^}]+\}", " ");

        return stripped.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(w => w.Length >= 2)
            .ToList();
    }

    /// <summary>
    /// Check if a release title contains ALL required keywords from the league's
    /// SearchQueryTemplate. Dots, hyphens, and underscores are treated as word
    /// separators (matching scene naming conventions).
    /// </summary>
    internal static bool ReleaseSatisfiesTemplateKeywords(string releaseTitle, List<string> requiredKeywords)
    {
        var normalizedTitle = NormalizeKeywordSeparators(releaseTitle);
        var joinedTitle = normalizedTitle.Replace(" ", "");

        foreach (var keyword in requiredKeywords)
        {
            // The keyword gets the same separators as the title. A template
            // literal such as "Formula.1" otherwise never matches.
            var normalizedKeyword = NormalizeKeywordSeparators(keyword);
            if (normalizedKeyword.Length == 0)
                continue;
            if (normalizedTitle.IndexOf(normalizedKeyword, StringComparison.OrdinalIgnoreCase) >= 0)
                continue;

            // Only a keyword that had a separator may also match with no
            // separator, so "Formula.1" finds "Formula1". Plain keywords keep
            // the old test, so no existing template gets looser.
            if (normalizedKeyword.Contains(' ') &&
                joinedTitle.IndexOf(normalizedKeyword.Replace(" ", ""), StringComparison.OrdinalIgnoreCase) >= 0)
                continue;

            return false;
        }

        return true;
    }

    private static string NormalizeKeywordSeparators(string text) =>
        Regex.Replace(text.Replace('.', ' ').Replace('-', ' ').Replace('_', ' '), @"\s+", " ").Trim();

    /// <summary>
    /// The monitored part a release fills when the accept-any-monitored-part
    /// toggle is on: the part the release is read as, when a monitored part,
    /// otherwise the first monitored part the release names. Null when nothing
    /// monitored is named.
    /// </summary>
    private static string? MonitoredFillPart(ReleaseSearchResult release, Event evt, EventPartDetector partDetector,
        IReadOnlyCollection<string> partsArray)
    {
        var detected = partDetector.DetectPart(release.Title, evt.Sport ?? string.Empty, evt.Title, evt.League?.Name)?.SegmentName;
        if (detected != null && EventPartDetector.IsMonitored(partsArray, detected))
            return detected;
        var named = PartIdentityResolver.NamedPartNames(release.Title, evt.Sport, evt.Title, evt.League?.Name);
        return named.FirstOrDefault(name => EventPartDetector.IsMonitored(partsArray, name));
    }

    /// <summary>
    /// Check if we should grab this release for the matched event.
    /// The profile rank wins before revision and custom format score.
    /// A preferred release can replace a queued item.
    /// </summary>
    private async Task<(bool Grab, string Reason, string? ReleasePart)> ShouldGrabReleaseAsync(
        SportarrDbContext db,
        Event evt,
        ReleaseSearchResult release,
        Config config,
        QualityProfile? profile,
        EventPartDetector partDetector,
        DelayProfileService delayProfileService,
        DownloadClientService downloadClientService,
        ReleaseProfileService releaseProfileService,
        List<ReleaseProfile> releaseProfiles,
        CancellationToken cancellationToken)
    {
        await db.Entry(evt).ReloadAsync(cancellationToken);
        if (db.Entry(evt).State == EntityState.Detached || !evt.Monitored)
            return (false, "Event is no longer monitored", null);

        // 0. Minimum age: wait N minutes after the indexer posted the release
        // before grabbing it. Helps Usenet posts settle and gives torrent
        // swarms time to attract seeders.
        if (config.IndexerMinimumAgeMinutes > 0 && release.PublishDate != default)
        {
            var ageMinutes = (DateTime.UtcNow - release.PublishDate).TotalMinutes;
            if (ageMinutes < config.IndexerMinimumAgeMinutes)
            {
                var waitMinutes = config.IndexerMinimumAgeMinutes - ageMinutes;
                return (false,
                    $"Release too new ({ageMinutes:F0}m old, minimum {config.IndexerMinimumAgeMinutes}m). Will retry in {waitMinutes:F0}m.",
                    null);
            }
        }

        // 1. Detect part FIRST (for fighting sports) - needed for all subsequent checks
        string? releasePart = null;
        if (EventPartDetector.EventUsesMultiPart(evt.Title, evt.Sport ?? "", evt.League?.Name))
        {
            var partInfo = partDetector.DetectPart(
                release.Title, evt.Sport ?? "", evt.Title, evt.League?.Name);

            if (EventPartDetector.UsesParts(config.EnableMultiPartEpisodes, evt))
            {
                // Multi-part ENABLED. A labelled part (Prelims, Early Prelims, ...)
                // is taken as-is. An UNLABELLED fighting release is the main card,
                // not a "full event" dump: prelims are essentially always labelled,
                // while the main card ships under the bare event title (e.g. "UFC
                // Fight Night 280 Fiziev vs Torres 720p WEB-DL"). Map it to the main
                // segment so it auto-grabs, matching what manual/automatic search
                // already does via ReleaseEvaluator. Previously this returned "Full
                // event file" and dropped the main card, so the prelims grabbed but
                // the main card never did.
                releasePart = partInfo?.SegmentName
                    ?? EventPartDetector.GetMainPartName(evt.Sport ?? "", evt.Title, evt.League?.Name);

                if (string.IsNullOrEmpty(releasePart))
                    return (false, "Full event file (multi-part enabled)", null);

                // Check if this part is monitored
                var monitoredParts = evt.MonitoredParts ?? evt.League?.MonitoredParts;
                if (!string.IsNullOrEmpty(monitoredParts))
                {
                    var partsArray = monitoredParts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (!EventPartDetector.IsMonitored(partsArray, releasePart))
                    {
                        // With the accept-any-monitored-part toggle on, a release that
                        // names any monitored part is accepted and queued as that part.
                        var filled = config.AcceptAnyMonitoredPart
                            ? MonitoredFillPart(release, evt, partDetector, partsArray)
                            : null;
                        if (filled == null)
                            return (false, $"Part '{releasePart}' not monitored", null);
                        releasePart = filled;
                    }
                }
            }
            else
            {
                // Multi-part is off, or the event is a "Full Event" event.
                // Skip part files. Download only full event files.
                if (partInfo != null)
                    return (false, $"Part file '{partInfo.SegmentName}' (multi-part disabled)", null);
            }
        }

        // 2. Check if already in queue (PART-AWARE) - with upgrade logic
        DownloadQueueItem? itemToReplace = null;
        var replacedRank = 0;
        var replacementRank = 0;
        var replacedFormatScore = 0;
        var replacementFormatScore = 0;

        // A grab that waits in the client still holds the event. A torrent
        // with no peers yet reports Warning, and a paused one reports Paused.
        // Both block an equal release, or the same content downloads twice.
        // Only a recent grab counts. A dead torrent can sit in Warning for
        // good, and it must not block every other release for the event.
        var heldSince = DateTime.UtcNow - HeldDownloadMaxAge;
        var existingQueueItem = await db.DownloadQueue.AsNoTracking()
            .Where(d => d.EventId == evt.Id &&
                       (d.Status == DownloadStatus.Queued ||
                        d.Status == DownloadStatus.Downloading ||
                        ((d.Status == DownloadStatus.Paused ||
                          d.Status == DownloadStatus.Warning) &&
                         d.Added > heldSince)))
            .Where(d => releasePart == null ? d.Part == null : d.Part == releasePart)
            .FirstOrDefaultAsync(cancellationToken);

        if (existingQueueItem != null)
        {
            var preference = Helpers.ReleasePreferenceComparer.Compare(
                profile,
                release.Quality, release.Title, release.CustomFormatScore,
                existingQueueItem.Quality, existingQueueItem.Title, existingQueueItem.CustomFormatScore,
                config.DownloadPropersAndRepacks);

            if (preference > 0)
            {
                // The new release wins, but do not cancel the running download
                // yet. Every check below can still reject this release, and a
                // cancel here deletes the files of a download that nothing
                // replaces. The swap happens once the decision is final.
                itemToReplace = existingQueueItem;
                replacedRank = Helpers.QualityProfileRanker.GetRank(profile, existingQueueItem.Quality);
                replacementRank = Helpers.QualityProfileRanker.GetRank(profile, release.Quality);
                replacedFormatScore = existingQueueItem.CustomFormatScore;
                replacementFormatScore = release.CustomFormatScore;
            }
            else
            {
                return (false, "Better or equal release already queued", releasePart);
            }
        }

        // Also check for items being imported (don't replace those)
        var importingItem = await db.DownloadQueue
            .Where(d => d.EventId == evt.Id &&
                       (d.Status == DownloadStatus.Completed ||
                        d.Status == DownloadStatus.Importing ||
                        d.Status == DownloadStatus.ImportPending))
            .Where(d => releasePart == null ? d.Part == null : d.Part == releasePart)
            .FirstOrDefaultAsync(cancellationToken);

        if (importingItem != null)
            return (false, $"Already importing ({releasePart ?? "full event"})", releasePart);

        // 3. Check blocklist - supports both torrent (by hash) and Usenet (by title+indexer)
        bool isBlocklisted = false;

        var rejectByHash = true;
        if (!string.IsNullOrEmpty(release.TorrentInfoHash))
        {
            rejectByHash = await db.Indexers
                .Where(i => i.Name == release.Indexer)
                .Select(i => (bool?)i.RejectBlocklistedTorrentHashes)
                .FirstOrDefaultAsync(cancellationToken) ?? true;
        }

        var matchingBlocklistItems = await db.Blocklist
            .AsNoTracking()
            .Where(b =>
                (!string.IsNullOrEmpty(release.TorrentInfoHash) &&
                 b.TorrentInfoHash == release.TorrentInfoHash) ||
                (b.Title == release.Title &&
                 (b.Protocol == "Usenet" || string.IsNullOrEmpty(b.TorrentInfoHash))))
            .ToListAsync(cancellationToken);
        isBlocklisted = rejectByHash && !string.IsNullOrEmpty(release.TorrentInfoHash) &&
                         matchingBlocklistItems.Any(b => string.Equals(
                             b.TorrentInfoHash, release.TorrentInfoHash, StringComparison.OrdinalIgnoreCase));
        if (!isBlocklisted)
        {
            isBlocklisted = new BlocklistMatcher(matchingBlocklistItems)
                .MatchesTitleIdentity(release.Title, release.Indexer, release.Protocol);
        }

        if (isBlocklisted)
            return (false, "Blocklisted", releasePart);

        // 3b. Anti-churn guard (issue #175): never re-fetch the SAME release from an
        // indexer in a tight loop. Match the most recent prior grab by InfoHash/Guid
        // REGARDLESS of Superseded. RecordGrab() marks every prior same-event+part grab
        // Superseded whenever a competing release is grabbed, so the old `&& !g.Superseded`
        // filter let two releases for one missing event ping-pong and re-grab on every RSS
        // cycle (the duplicate-download loop indexers flag). "Superseded" means the file
        // was replaced — it must NOT erase the memory that we already fetched this URL.
        var priorGrab = await GrabHistoryReleaseIdentity.LoadPriorAsync(
            db, evt.Id, release, cancellationToken);

        // Decide whether re-fetching this exact release is churn. The decision is a pure
        // function of the prior grab's state (imported?, attempt count, last-attempt age),
        // extracted to GrabHistoryChurnGuard so it can be unit-tested without a DbContext.
        // A successful prior import (Decision.Allow) defers to the existing-file score gate
        // below; a genuine quality upgrade arrives as a DIFFERENT release so never lands here.
        if (priorGrab != null)
        {
            var now = DateTime.UtcNow;
            switch (GrabHistoryChurnGuard.Evaluate(
                priorGrab.History, now, priorGrab.RegrabCount))
            {
                case GrabHistoryChurnGuard.Decision.BlockCapReached:
                    return (false,
                        $"Anti-churn: already grabbed this release {priorGrab.RegrabCount}x without a successful import — not re-fetching (blocklist it or fix the event match)",
                        releasePart);

                case GrabHistoryChurnGuard.Decision.BlockCooldown:
                    var sinceLast = now - (priorGrab.History.LastRegrabAttempt ?? priorGrab.History.GrabbedAt);
                    return (false,
                        $"Anti-churn: grabbed this exact release {sinceLast.TotalMinutes:F0}m ago, within the {GrabHistoryChurnGuard.RegrabCooldownHours}h cooldown",
                        releasePart);

                case GrabHistoryChurnGuard.Decision.AllowControlledRetry:
                    // Cooldown elapsed and under the cap: allow ONE controlled retry,
                    // recording it so the cooldown and cap advance for next time.
                    priorGrab.History.RegrabCount = priorGrab.RegrabCount + 1;
                    priorGrab.History.LastRegrabAttempt = now;
                    await db.SaveChangesAsync(cancellationToken);
                    _logger.LogInformation(
                        "[RSS Sync] Controlled re-grab {Count}/{Max} of '{Title}' for event {EventId} after {Cooldown}h cooldown",
                        priorGrab.History.RegrabCount, GrabHistoryChurnGuard.MaxAutomaticRegrabs, release.Title, evt.Id, GrabHistoryChurnGuard.RegrabCooldownHours);
                    break;

                // Decision.Allow: prior grab imported (or none) — fall through to normal flow.
            }
        }

        // 4. Check for recent failed downloads with backoff (part-aware)
        var recentFailedDownload = await DownloadRetryState.LatestFailureAsync(
            db, evt.Id, releasePart, cancellationToken);

        if (recentFailedDownload != null)
        {
            var retryBlockReason = Helpers.DownloadFailurePolicy.AutomaticRetryBlockReason(
                recentFailedDownload, config);
            if (retryBlockReason != null)
                return (false, retryBlockReason, releasePart);

            var retryDelays = new[] { 30, 60, 120, 240, 480 }; // minutes
            var retryCount = recentFailedDownload.RetryCount ?? 0;
            var delayMinutes = retryCount < retryDelays.Length ? retryDelays[retryCount] : retryDelays[^1];
            var nextRetryTime = (recentFailedDownload.FailedAt ?? recentFailedDownload.LastUpdate ?? recentFailedDownload.Added).AddMinutes(delayMinutes);

            if (DateTime.UtcNow < nextRetryTime)
                return (false, $"Backoff until {nextRetryTime:HH:mm}", releasePart);
        }

        // 5. Check existing files (PART-AWARE, SCORE-BASED)
        var currentFiles = await db.EventFiles.AsNoTracking()
            .Where(f => f.EventId == evt.Id).ToListAsync(cancellationToken);
        var existingFile = releasePart != null
            ? currentFiles.FirstOrDefault(f => f.PartName == releasePart && f.Exists)
            : currentFiles.FirstOrDefault(f => f.PartName == null && f.Exists);

        // Per-league automatic acquisition windows (issue #281). The event's
        // age decides, not the release's publish age, and the file state of
        // the part this release fills picks the side: a release filling a
        // part that already has a file is an upgrade, anything else is a
        // missing download. The RSS and push parsers do not set IsPack, so
        // the pack flag comes from the same import boundary the queue and
        // pending inserts use. A restrictive policy cannot verify pack
        // coverage, so packs are refused.
        var policyRefusal = Helpers.AutomaticAcquisitionPolicy.RefusalReason(
            evt.League, evt.EventDate, existingFile != null, DateTime.UtcNow,
            PackImportBoundary.IsPackRelease(release.Title, release.IsPack,
                release.SportarrLeagueId, release.SportarrEventId));
        if (policyRefusal != null)
            return (false, policyRefusal, releasePart);

        if (existingFile != null)
        {
            // One decision, shared with the pending-release reaper. The rules
            // lived inline here and the reaper mirrored only the score half
            // of them, so a hold released later grabbed over files this gate
            // refuses and dropped propers it lets through.
            var preferredBroadcasterUpgrade =
                TitlesDifferOnlyByBroadcasterBranding(existingFile.OriginalTitle, release.Title) &&
                await releaseProfileService.HasHigherPositivePreferredScoreAsync(
                    existingFile, release, releaseProfiles, evt.League?.Tags, cancellationToken);
            var refusal = Helpers.ExistingFileUpgradeGate.RefusalReason(
                existingFile, release.Title, release.Quality, release.CustomFormatScore, profile, config,
                preferredBroadcasterUpgrade);
            if (refusal != null)
            {
                return (false, refusal, releasePart);
            }

            _logger.LogInformation("[RSS Sync] File upgrade detected: profile rank {OldRank}, CF {OldCf} -> profile rank {NewRank}, CF {NewCf} for {Part}",
                Helpers.QualityProfileRanker.GetRank(profile, existingFile.Quality), existingFile.CustomFormatScore,
                Helpers.QualityProfileRanker.GetRank(profile, release.Quality), release.CustomFormatScore,
                releasePart ?? "full event");
        }

        // 6. Check quality profile. The caller resolved it once, through the
        // same resolver the reaper uses, and the existing-file gate above
        // already judged by it. A second lookup here by the event's own id
        // alone answered "no quality profile" for an event pointing at a
        // profile that no longer exists, while the gate had happily used the
        // league's.
        var qualityProfile = profile;

        if (qualityProfile == null)
            return (false, "No quality profile", releasePart);

        // 7. An active hold owns the event part until the reaper settles it.
        var pendingGroup = await db.PendingReleases
            .Where(p => p.EventId == evt.Id
                && p.Part == releasePart
                && p.Status == PendingReleaseStatus.Pending)
            .ToListAsync(cancellationToken);
        var alreadyPending = pendingGroup.FirstOrDefault(p =>
            (!string.IsNullOrWhiteSpace(release.Guid)
                && string.Equals(p.Guid, release.Guid, StringComparison.Ordinal)
                && string.Equals(p.Indexer, release.Indexer, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(release.DownloadUrl)
                && string.Equals(p.DownloadUrl, release.DownloadUrl, StringComparison.Ordinal)));
        if (alreadyPending != null)
            return (false, $"Held by delay profile until {alreadyPending.ReleasableAt:yyyy-MM-dd HH:mm} UTC", releasePart);

        // 8. Hold new releases while a pending group exists. A new candidate
        // must join the same choice even when its own delay has elapsed.
        var delayProfile = await delayProfileService.GetDelayProfileForEventAsync(evt.Id);
        var protocolDelay = delayProfile == null ? 0
            : release.Protocol.Equals("Usenet", StringComparison.OrdinalIgnoreCase)
                ? delayProfile.UsenetDelay
                : delayProfile.TorrentDelay;
        var bypass = delayProfile != null
            && delayProfileService.BypassesDelay(release, delayProfile, qualityProfile);
        var nowUtc = DateTime.UtcNow;
        var releasableAt = protocolDelay > 0 && !bypass
            ? release.PublishDate.AddMinutes(protocolDelay)
            : nowUtc;

        if (pendingGroup.Count > 0 || releasableAt > nowUtc)
        {
            db.PendingReleases.Add(new PendingRelease
            {
                EventId = evt.Id,
                Title = release.Title,
                Guid = release.Guid,
                DownloadUrl = release.DownloadUrl,
                InfoUrl = release.InfoUrl,
                Indexer = release.Indexer,
                IndexerId = release.IndexerId,
                TorrentInfoHash = release.TorrentInfoHash,
                Protocol = release.Protocol,
                Size = release.Size,
                Quality = release.Quality,
                Source = release.Source,
                Codec = release.Codec,
                Language = release.Language,
                ReleaseGroup = release.ReleaseGroup,
                QualityScore = release.QualityScore,
                CustomFormatScore = release.CustomFormatScore,
                Score = release.Score,
                MatchScore = release.MatchScore,
                Part = releasePart,
                IsPack = PackImportBoundary.IsPackRelease(release.Title, release.IsPack,
                    release.SportarrLeagueId, release.SportarrEventId),
                Seeders = release.Seeders,
                Leechers = release.Leechers,
                PublishDate = release.PublishDate,
                AddedToPendingAt = nowUtc,
                ReleasableAt = releasableAt,
                Reason = $"DelayProfile-{release.Protocol}-{protocolDelay}m",
                Status = PendingReleaseStatus.Pending
            });
            await db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "[RSS Sync] Held release '{Title}' for event '{Event}' until {ReleasableAt} ({Delay}m delay)",
                release.Title, evt.Title, releasableAt, protocolDelay);

            return (false, $"Held by delay profile until {releasableAt:yyyy-MM-dd HH:mm} UTC", releasePart);
        }

        // 9. Check if release quality is allowed AND has no rejections.
        // Approved=true alone isn't sufficient: ReleaseEvaluator sets Approved=true
        // even when rejections (e.g. MinFormatScore below threshold, size limits,
        // 0 seeders) were added, leaving downstream filters to enforce them.
        if (!release.Approved)
            return (false, "Quality not approved", releasePart);
        if (release.Rejections != null && release.Rejections.Count > 0)
            return (false, $"Release rejected: {release.Rejections[0]}", releasePart);

        // The decision is final, so the queued download this release beats can
        // go now.
        if (itemToReplace != null)
        {
            await RemoveAndCancelQueueItemAsync(db, itemToReplace, downloadClientService, cancellationToken);
            _logger.LogInformation("[RSS Sync] Replacing queued item with better release: profile rank {OldRank}, CF {OldCf} -> profile rank {NewRank}, CF {NewCf} for {Part}",
                replacedRank, replacedFormatScore, replacementRank, replacementFormatScore,
                releasePart ?? "full event");
        }

        return (true, "OK", releasePart);
    }

    // Process-wide lock around the upgrade-cancel sequence. Without it, two
    // concurrent callers (a future parallel RSS pass, an API-triggered sync,
    // or a manual upgrade) can both fetch the same queue item, both call
    // RemoveDownloadAsync against the client, and both attempt to delete the
    // same DB row - racing with confusing error messages and partial state.
    private static readonly SemaphoreSlim _queueUpgradeLock = new(1, 1);

    /// <summary>
    /// Remove a queue item and cancel its download in the download client.
    /// Used when a higher-scored release is found to replace a queued item.
    /// </summary>
    private async Task RemoveAndCancelQueueItemAsync(
        SportarrDbContext db,
        DownloadQueueItem queueItem,
        DownloadClientService downloadClientService,
        CancellationToken cancellationToken)
    {
        await _queueUpgradeLock.WaitAsync(cancellationToken);
        try
        {
            // Re-load the queue item under the lock - another worker may have
            // already cancelled and removed it in the time we waited.
            var current = await db.DownloadQueue
                .FirstOrDefaultAsync(q => q.Id == queueItem.Id, cancellationToken);
            if (current == null)
            {
                _logger.LogDebug("[RSS Sync] Queue item {Id} already removed by another worker", queueItem.Id);
                return;
            }

            var downloadClient = await db.DownloadClients
                .FirstOrDefaultAsync(dc => dc.Id == current.DownloadClientId, cancellationToken);

            if (downloadClient != null && !string.IsNullOrEmpty(current.DownloadId))
            {
                if (downloadClient.PreserveOnReplacement)
                {
                    _logger.LogInformation("[RSS Sync] Kept download {DownloadId} in the client while replacing it with a better release",
                        current.DownloadId);
                }
                else
                {
                    try
                    {
                        await downloadClientService.RemoveDownloadAsync(downloadClient, current.DownloadId, deleteFiles: true);
                        _logger.LogInformation("[RSS Sync] Cancelled download {DownloadId} to upgrade to better release",
                            current.DownloadId);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[RSS Sync] Failed to cancel download {DownloadId}, proceeding anyway",
                            current.DownloadId);
                    }
                }

                // Complete local cleanup after the client removal attempt.
                cancellationToken = CancellationToken.None;
            }

            db.DownloadQueue.Remove(current);
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            _queueUpgradeLock.Release();
        }
    }

    /// <summary>
    /// Send release to download client and add to queue
    /// </summary>
    private async Task<bool> GrabReleaseAsync(
        SportarrDbContext db,
        Event evt,
        ReleaseSearchResult release,
        DownloadClientService downloadClientService,
        NotificationService notificationService,
        string? releasePart,
        CancellationToken cancellationToken)
    {
        // Get download client that supports this protocol
        var supportedTypes = DownloadClientService.GetClientTypesForProtocol(release.Protocol);

        if (supportedTypes.Count == 0)
        {
            _logger.LogWarning("[RSS Sync] Unknown protocol: {Protocol}", release.Protocol);
            return false;
        }

        // Look up the indexer record first - its assigned download client (if
        // any) takes precedence over priority/tag-based selection, and its
        // seed settings are passed along with the grab.
        var indexerRecord = await db.Indexers
            .FirstOrDefaultAsync(i => i.Name == release.Indexer, cancellationToken);

        // Filter download clients by league tags (untagged clients apply to all leagues)
        var rssLeagueTags = evt.League?.Tags ?? new List<int>();
        var allClients = await db.DownloadClients
            .Where(dc => dc.Enabled && supportedTypes.Contains(dc.Type))
            .OrderBy(dc => dc.Priority)
            .ToListAsync(cancellationToken);
        var tagFilteredClients = allClients.Where(dc => Helpers.TagHelper.TagsMatch(dc.Tags, rssLeagueTags)).ToList();
        var downloadClient =
            DownloadClientService.PickAssignedClient(allClients, indexerRecord?.DownloadClientId, _logger, "[RSS Sync]")
            ?? tagFilteredClients.FirstOrDefault();

        if (downloadClient == null)
        {
            _logger.LogWarning("[RSS Sync] No {Protocol} download client for {Event}", release.Protocol, evt.Title);
            return false;
        }

        // Per-root override beats the download client's default category.
        var rssGrabCategory = !string.IsNullOrWhiteSpace(evt.League?.RootFolder?.DefaultDownloadClientCategory)
            ? evt.League.RootFolder.DefaultDownloadClientCategory!
            : downloadClient.Category;

        // Recheck before the transfer: the league's windows or the event's
        // file state may have moved since ShouldGrabReleaseAsync answered.
        // The same pack evidence the decision used feeds the recheck.
        var recheckFiles = await db.EventFiles.AsNoTracking()
            .Where(f => f.EventId == evt.Id && f.Exists)
            .ToListAsync(cancellationToken);
        var recheckExistingFile = releasePart != null
            ? recheckFiles.FirstOrDefault(f => f.PartName == releasePart && f.Exists)
            : recheckFiles.FirstOrDefault(f => f.PartName == null && f.Exists);
        var recheckRefusal = Helpers.AutomaticAcquisitionPolicy.RefusalReason(
            evt.League, evt.EventDate, recheckExistingFile != null, DateTime.UtcNow,
            PackImportBoundary.IsPackRelease(release.Title, release.IsPack,
                release.SportarrLeagueId, release.SportarrEventId));
        if (recheckRefusal != null)
        {
            _logger.LogInformation("[RSS Sync] Recheck before transfer refused '{Release}' for '{Event}': {Reason}",
                release.Title, evt.Title, recheckRefusal);
            return false;
        }

        // Send to download client with seed config from indexer. Packs use
        // the pack-specific seed time when the indexer defines one.
        using var acquisition = await downloadClientService.BeginAcquisitionAsync(cancellationToken);
        var downloadId = await downloadClientService.AddDownloadAsync(
            downloadClient,
            release.DownloadUrl,
            rssGrabCategory,
            release.Title,
            indexerRecord?.SeedRatio,
            release.IsPack
                ? (indexerRecord?.SeasonPackSeedTime ?? indexerRecord?.SeedTime)
                : indexerRecord?.SeedTime
        );

        if (downloadId == null)
        {
            _logger.LogError("[RSS Sync] Failed to add to download client: {Client}", downloadClient.Name);
            return false;
        }

        var torrentInfoHash = Helpers.TorrentHashHelper.ResolveTrackedInfoHash(
            release.Protocol, release.TorrentInfoHash, downloadId);

        // Record an accepted client job even if the caller cancels.
        cancellationToken = AcceptedDownloadPersistence.AfterAdd(downloadId, cancellationToken);

        // Recent/older event queue priority (issue #220) - same logic as the
        // automatic-search grab path, duplicated here because RSS sync and
        // release-push (autobrr et al) grab through this function instead,
        // not AutomaticSearchService.
        var isRecentRssEvent = evt.EventDate >= DateTime.UtcNow.AddDays(-14);
        var requestedRssPriority = isRecentRssEvent ? downloadClient.RecentPriority : downloadClient.OlderPriority;

        try
        {
            var prioritySet = await downloadClientService.ApplyQueuePriorityAsync(downloadClient, downloadId, requestedRssPriority);
            if (!prioritySet)
            {
                _logger.LogWarning("[RSS Sync] Failed to set queue priority for {DownloadId} on {Client}",
                    downloadId, downloadClient.Name);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[RSS Sync] Error setting queue priority for {DownloadId}", downloadId);
        }

        var previousFailedDownload = await DownloadRetryState.LatestFailureAsync(
            db, evt.Id, releasePart, cancellationToken);

        // Add to download queue
        var queueItem = new DownloadQueueItem
        {
            EventId = evt.Id,
            Title = release.Title,
            DownloadId = downloadId,
            DownloadClientId = downloadClient.Id,
            GrabCategory = rssGrabCategory,
            Status = DownloadStatus.Queued,
            Quality = release.Quality,
            Codec = release.Codec,
            Source = release.Source,
            Size = release.Size,
            IndexerFlags = release.IndexerFlags,
            Downloaded = 0,
            Progress = 0,
            Indexer = release.Indexer,
            IndexerId = indexerRecord?.Id,
            Protocol = release.Protocol,
            TorrentInfoHash = torrentInfoHash,
            RetryCount = previousFailedDownload?.RetryCount ?? 0,
            LastUpdate = DateTime.UtcNow,
            QualityScore = release.QualityScore,
            CustomFormatScore = release.CustomFormatScore,
            Part = releasePart,  // Use the part passed from ShouldGrabReleaseAsync
            IsPack = PackImportBoundary.IsPackRelease(release.Title, release.IsPack,
                release.SportarrLeagueId, release.SportarrEventId),
            IsManualSearch = false // RSS sync is always automatic
        };

        queueItem = await QueueJobAttachment.AddOrAttachAsync(db, queueItem, cancellationToken);

        try
        {
            await notificationService.SendNotificationAsync(
                NotificationTrigger.OnGrab,
                $"Grabbed: {release.Title}",
                $"Event: {evt.Title}\nQuality: {release.Quality ?? "Unknown"}\nIndexer: {release.Indexer}\nSize: {release.Size / 1024.0 / 1024.0 / 1024.0:F2} GB",
                new NotificationEventData
                {
                    EventId = evt.Id,
                    EventExternalId = evt.ExternalId,
                    EventTitle = evt.Title ?? "",
                    League = evt.League?.Name,
                    Sport = evt.Sport,
                    Indexer = release.Indexer,
                    Quality = release.Quality ?? "",
                    Size = release.Size,
                    DownloadId = downloadId,
                    DownloadClientName = downloadClient.Name,
                },
                evt.League?.Tags);
        }
        catch (Exception notifyEx)
        {
            _logger.LogWarning(notifyEx, "[RSS Sync] Failed to send grab notification");
        }

        // Use the releasePart passed from ShouldGrabReleaseAsync (no need to re-detect)
        var partName = releasePart;

        // Mark any previous grabs for the same event+part as superseded
        // This prevents users from re-grabbing an old file that was replaced
        var previousGrabs = await db.GrabHistory
            .Where(g => g.EventId == evt.Id && g.PartName == partName && !g.Superseded)
            .ToListAsync(cancellationToken);
        foreach (var oldGrab in previousGrabs)
        {
            oldGrab.Superseded = true;
            _logger.LogDebug("[RSS Sync] Marked previous grab as superseded: {Title}", oldGrab.Title);
        }

        // Carry the anti-churn counters onto the new row. The eligibility check
        // above advances them on the PRIOR row, but this method adds a row per
        // grab and the guard reads only the most recent one. Without this the
        // new row reset the count to zero every time, so the cap never applied
        // and the same release went to the download client every 6 hours.
        var priorGrabOfRelease = await GrabHistoryReleaseIdentity.LoadPriorAsync(
            db, evt.Id, release, cancellationToken);
        var carriedRegrabCount = priorGrabOfRelease is { History.WasImported: false }
            ? priorGrabOfRelease.RegrabCount : 0;
        var carriedLastRegrabAttempt = priorGrabOfRelease is { History.WasImported: false }
            ? priorGrabOfRelease.History.LastRegrabAttempt : null;

        var grabHistory = new GrabHistory
        {
            EventId = evt.Id,
            Title = release.Title,
            Indexer = release.Indexer,
            IndexerId = indexerRecord?.Id,
            DownloadUrl = release.DownloadUrl,
            Guid = release.Guid,
            Protocol = release.Protocol,
            TorrentInfoHash = torrentInfoHash,
            Size = release.Size,
            Quality = release.Quality,
            Codec = release.Codec,
            Source = release.Source,
            QualityScore = release.QualityScore,
            CustomFormatScore = release.CustomFormatScore,
            PartName = partName,
            GrabbedAt = DateTime.UtcNow,
            DownloadClientId = downloadClient.Id,
            DownloadId = downloadId,
            RegrabCount = carriedRegrabCount,
            LastRegrabAttempt = carriedLastRegrabAttempt,
            GrabSource = GrabSource.Rss
        };
        db.GrabHistory.Add(grabHistory);

        // Same compensation as the manual grab endpoint and AutomaticSearchService:
        // the download is already in the client, so a persistence failure here
        // must not orphan it as an "external" download. Queue tracking is what
        // import hangs off; retry without the history row before giving up.
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception saveEx)
        {
            _logger.LogError(saveEx,
                "[RSS Sync] Failed to persist queue + history for download {DownloadId} - retrying without the history row",
                downloadId);
            db.Entry(grabHistory).State = EntityState.Detached;
            await db.SaveChangesAsync(cancellationToken);
            _logger.LogWarning(
                "[RSS Sync] Queue item for download {DownloadId} saved without grab history - re-grab cross-referencing is unavailable for this grab",
                downloadId);
        }

        return true;
    }

    #region Cascading Part Upgrade Helpers

    private static async Task<List<string>> GetCascadingPartSearchTargetsAsync(
        SportarrDbContext db,
        Event evt,
        string? releaseQuality,
        string? releasePart,
        QualityProfile? profile,
        Config config,
        CancellationToken cancellationToken)
    {
        if (releasePart == null || !EventPartDetector.UsesParts(config.EnableMultiPartEpisodes, evt) || profile == null)
            return new List<string>();

        var otherPartFiles = await db.EventFiles.AsNoTracking()
            .Where(f => f.EventId == evt.Id && f.PartName != null && f.PartName != releasePart && f.Exists)
            .ToListAsync(cancellationToken);
        return GetCascadingPartSearchTargets(otherPartFiles, releaseQuality, releasePart, profile, config);
    }

    internal static List<string> GetCascadingPartSearchTargets(
        IEnumerable<EventFile> currentFiles,
        string? releaseQuality,
        string? releasePart,
        QualityProfile? profile,
        Config config)
    {
        if (releasePart == null || !config.EnableMultiPartEpisodes || profile == null)
            return new List<string>();

        return currentFiles
            .Where(f => f.PartName != null && f.PartName != releasePart && f.Exists)
            .Where(f => Helpers.QualityProfileRanker.Compare(profile, releaseQuality, f.Quality) > 0)
            .Select(f => f.PartName!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal void StartCascadingPartSearchesAfterGrab(
        Event evt,
        string? releaseQuality,
        string? releasePart,
        List<string> partsNeedingUpgrade)
    {
        if (partsNeedingUpgrade.Count == 0)
            return;

        _logger.LogInformation(
            "[RSS Sync] Cascading upgrade: Grabbed {Part} at {Quality}, searching for {Count} lower-quality parts: {Parts}",
            releasePart, releaseQuality, partsNeedingUpgrade.Count, string.Join(", ", partsNeedingUpgrade));
        _ = TriggerCascadingPartSearchesAsync(
            evt, partsNeedingUpgrade, releaseQuality ?? "Unknown", ExtractResolution(releaseQuality));
    }

    // Track active cascading searches to prevent circular triggers
    private static readonly HashSet<string> _activeCascadeSearches = new();
    private static readonly object _cascadeLock = new();

    /// <summary>
    /// Extract resolution from quality string (e.g., "HDTV-1080p" -> "1080p")
    /// </summary>
    private static string? ExtractResolution(string? quality)
    {
        if (string.IsNullOrEmpty(quality)) return null;

        var resolutions = new[] { "2160p", "1080p", "720p", "576p", "540p", "480p", "360p" };
        foreach (var res in resolutions)
        {
            if (quality.Contains(res, StringComparison.OrdinalIgnoreCase))
                return res;
        }
        return null;
    }

    /// <summary>
    /// Extract source/quality group from quality string (e.g., "WEBDL-1080p" -> "WEB")
    /// </summary>
    private static string? ExtractQualityGroup(string? quality)
    {
        if (string.IsNullOrEmpty(quality)) return null;

        var upperQuality = quality.ToUpperInvariant();
        if (upperQuality.Contains("WEBDL") || upperQuality.Contains("WEB-DL") || upperQuality.Contains("WEBRIP"))
            return "WEB";
        if (upperQuality.Contains("BLURAY") || upperQuality.Contains("BLU-RAY") || upperQuality.Contains("BDRIP"))
            return "BLURAY";
        if (upperQuality.Contains("HDTV"))
            return "HDTV";
        if (upperQuality.Contains("DVD"))
            return "DVD";
        return null;
    }

    /// <summary>
    /// Trigger searches for other parts when a higher quality release is found.
    /// Runs in background (fire-and-forget) to not block RSS sync.
    /// </summary>
    private async Task TriggerCascadingPartSearchesAsync(
        Event evt,
        List<string> partsToSearch,
        string targetQuality,
        string? targetResolution)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var autoSearchService = scope.ServiceProvider.GetRequiredService<AutomaticSearchService>();

            foreach (var partName in partsToSearch)
            {
                // Check for circular cascade
                var cascadeKey = $"{evt.Id}_{partName}_{targetResolution}";
                lock (_cascadeLock)
                {
                    if (_activeCascadeSearches.Contains(cascadeKey))
                    {
                        _logger.LogDebug("[Cascading Upgrade] Skipping {Part} - cascade already in progress", partName);
                        continue;
                    }
                    _activeCascadeSearches.Add(cascadeKey);
                }

                try
                {
                    _logger.LogDebug("[Cascading Upgrade] Searching for {Event} - {Part} at {Quality}",
                        evt.Title, partName, targetQuality);

                    // Use AutomaticSearchService which already has part-aware search with quality consistency
                    var result = await autoSearchService.SearchAndDownloadEventAsync(
                        evt.Id,
                        qualityProfileId: null,
                        part: partName,
                        isManualSearch: false);

                    if (result.Success && !string.IsNullOrEmpty(result.DownloadId))
                    {
                        _logger.LogInformation("[Cascading Upgrade] Successfully grabbed {Event} - {Part}",
                            evt.Title, partName);
                    }
                    else
                    {
                        _logger.LogDebug("[Cascading Upgrade] No suitable release found for {Event} - {Part}: {Reason}",
                            evt.Title, partName, result.Message);
                    }

                    // Rate limiting between cascading searches
                    await Task.Delay(2000);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Cascading Upgrade] Failed to search for {Event} - {Part}",
                        evt.Title, partName);
                }
                finally
                {
                    lock (_cascadeLock)
                    {
                        _activeCascadeSearches.Remove(cascadeKey);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Cascading Upgrade] Error during cascading search for {Event}", evt.Title);
        }
    }

    #endregion
}

/// <summary>
/// Decision for a single pushed release. Grabbed = sent to a download client;
/// Pending = held by a delay profile (Sportarr owns it via PendingReleases,
/// not a rejection); otherwise rejected with the reasons listed.
/// </summary>
public sealed record PushedReleaseOutcome(
    bool Grabbed,
    bool Pending,
    string? MatchedEventTitle,
    List<string> Rejections);

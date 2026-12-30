using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services.Interfaces;
using System.Collections.Concurrent;

namespace Sportarr.Api.Services;

/// <summary>
/// Service for managing EPG (Electronic Program Guide) data.
/// Handles EPG source management, XMLTV parsing, and program queries.
/// </summary>
public class EpgService
{
    private readonly ILogger<EpgService> _logger;
    private readonly SportarrDbContext _db;
    private readonly XmltvParserService _xmltvParser;
    private readonly INotificationService _notificationService;
    private readonly IServiceScopeFactory _scopeFactory;

    public EpgService(
        ILogger<EpgService> logger,
        SportarrDbContext db,
        XmltvParserService xmltvParser,
        INotificationService notificationService,
        IServiceScopeFactory scopeFactory)
    {
        _logger = logger;
        _db = db;
        _xmltvParser = xmltvParser;
        _notificationService = notificationService;
        _scopeFactory = scopeFactory;
    }

    // ============================================================================
    // EPG Source CRUD
    // ============================================================================

    /// <summary>
    /// Get all EPG sources
    /// </summary>
    public async Task<List<EpgSource>> GetAllSourcesAsync()
    {
        return await _db.EpgSources
            .OrderBy(s => s.Name)
            .ToListAsync();
    }

    /// <summary>
    /// Get EPG source by ID
    /// </summary>
    public async Task<EpgSource?> GetSourceByIdAsync(int id)
    {
        return await _db.EpgSources.FindAsync(id);
    }

    /// <summary>
    /// Add a new EPG source
    /// </summary>
    public async Task<EpgSource> AddSourceAsync(string name, string url, int priority = 25, int? iptvSourceId = null)
    {
        _logger.LogInformation("[EPG] Adding new EPG source: {Name}", name);

        var source = new EpgSource
        {
            Name = name,
            Url = url,
            IsActive = true,
            Priority = priority,
            IptvSourceId = iptvSourceId,
            Created = DateTime.UtcNow
        };

        _db.EpgSources.Add(source);
        await _db.SaveChangesAsync();

        _logger.LogInformation("[EPG] EPG source added with ID: {Id}", source.Id);

        return source;
    }

    /// <summary>
    /// Update an EPG source
    /// </summary>
    public async Task<EpgSource?> UpdateSourceAsync(int id, string name, string url, bool isActive, int priority = 25, int? iptvSourceId = null)
    {
        var source = await _db.EpgSources.FindAsync(id);
        if (source == null)
            return null;

        _logger.LogInformation("[EPG] Updating EPG source: {Id} ({Name})", id, name);

        source.Name = name;
        source.Url = url;
        source.IsActive = isActive;
        source.Priority = priority;
        source.IptvSourceId = iptvSourceId;

        await _db.SaveChangesAsync();

        return source;
    }

    /// <summary>
    /// Delete an EPG source and its programs
    /// </summary>
    public async Task<bool> DeleteSourceAsync(int id)
    {
        var source = await _db.EpgSources.FindAsync(id);
        if (source == null)
            return false;

        _logger.LogInformation("[EPG] Deleting EPG source: {Id} ({Name})", id, source.Name);

        // Delete all programs from this source
        await _db.EpgPrograms
            .Where(p => p.EpgSourceId == id)
            .ExecuteDeleteAsync();

        // Clear the stale mapping on any IPTV channel pointed at a channel from this
        // source before deleting the source's EpgChannels rows. Without this, TvgId
        // stays set to an XMLTV id that no longer resolves to anything, so the
        // channel still shows "Mapped" in the UI and AutoMapChannelsAsync (which only
        // maps channels with a null TvgId) silently skips it forever - removing and
        // re-adding the source looked like it "did nothing" because of this leftover.
        var epgChannelsForSource = await _db.EpgChannels
            .Where(c => c.EpgSourceId == id)
            .ToListAsync();
        var channelIds = epgChannelsForSource.Select(c => c.ChannelId).ToHashSet();
        if (channelIds.Count > 0)
        {
            var affected = await _db.IptvChannels
                .Where(c => c.TvgId != null && channelIds.Contains(c.TvgId))
                .ExecuteUpdateAsync(setters => setters.SetProperty(c => c.TvgId, (string?)null));
            if (affected > 0)
            {
                _logger.LogInformation("[EPG] Cleared stale EPG mapping on {Count} IPTV channel(s) referencing deleted source {Id}", affected, id);
            }
        }

        // Tracked RemoveRange, not a bulk ExecuteDeleteAsync: EpgChannel -> EpgSource is
        // configured OnDelete(Cascade), and a bulk delete here bypasses the change
        // tracker entirely. If anything in this scope had already loaded one of these
        // EpgChannel rows, EF's own cascade handling would try to delete it again when
        // removing the parent EpgSource below and throw a concurrency exception when it
        // finds zero rows left to delete. Letting EF track and delete these itself keeps
        // that cascade consistent. Volume here is bounded (a source's channel count, not
        // its potentially huge program count), so this isn't the perf-sensitive path
        // EpgPrograms' bulk delete above is.
        _db.EpgChannels.RemoveRange(epgChannelsForSource);

        _db.EpgSources.Remove(source);
        await _db.SaveChangesAsync();

        return true;
    }

    // ============================================================================
    // EPG Sync
    // ============================================================================

    // One sync per source at a time. The queued re-sync for a newly wanted
    // guide id can overlap a manual or scheduled sync, and two replace
    // transactions on one source fight for the database write lock.
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> SyncGates = new();

    // One re-sync queue per source. An id that joins while the source's
    // sync runs waits for that worker's next pass, so a burst of mappings
    // costs one guide download per pass instead of one per mapping.
    private static readonly ConcurrentDictionary<int, GuideSyncQueue> QueuedGuideSyncs = new();

    private sealed class GuideSyncQueue
    {
        // Guarded by the instance itself.
        public readonly Queue<string> Pending = new();
        public bool WorkerActive;
    }

    /// <summary>
    /// Sync EPG data from a source
    /// </summary>
    public async Task<EpgSyncResult> SyncSourceAsync(int sourceId, CancellationToken cancellationToken = default)
    {
        var gate = SyncGates.GetOrAdd(sourceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);

        // Guide ids the post-commit auto-map made wanted after the kept set
        // was decided. Queued once the gate is free, or the re-sync would
        // wait on the sync that is holding it.
        var refetchGuideIds = new List<string>();
        EpgSyncResult result;
        try
        {
            result = await SyncSourceCoreAsync(sourceId, cancellationToken, refetchGuideIds);
        }
        finally
        {
            gate.Release();
        }

        if (refetchGuideIds.Count > 0)
        {
            await QueueSyncForGuideIdsAsync(refetchGuideIds, cancellationToken);
        }

        return result;
    }

    private async Task<EpgSyncResult> SyncSourceCoreAsync(int sourceId, CancellationToken cancellationToken, List<string> refetchGuideIds)
    {
        var source = await _db.EpgSources.FindAsync(sourceId);
        if (source == null)
        {
            return new EpgSyncResult
            {
                Success = false,
                Error = "EPG source not found"
            };
        }

        _logger.LogInformation("[EPG] Syncing EPG source: {Id} ({Name})", source.Id, source.Name);
        var sourceUrl = source.Url;

        // The download happens before the transaction opens. On SQLite the
        // replace transaction holds the write lock, and a slow provider
        // inside it blocked every unrelated write for the whole download.
        var spool = await _xmltvParser.SpoolFromUrlAsync(sourceUrl, cancellationToken);
        if (!spool.Success)
        {
            await RecordSyncErrorAsync(sourceId, spool.Error);
            return new EpgSyncResult { Success = false, Error = spool.Error };
        }

        var guideCommitted = false;

        try
        {
            // Replace the old guide inside a transaction. ExecuteDelete runs
            // straight away, so without one a failed insert below left the
            // deletes committed and the source holding no channels and no
            // future programs at all. The guide going empty stops EPG
            // matching and every recording that depends on it until a later
            // sync succeeds. The guide is already on local disk, so the
            // transaction only spans the parse and the inserts.
            await using var syncTransaction = await _db.Database.BeginTransactionAsync(cancellationToken);

            var now = DateTime.UtcNow;
            await _db.EpgChannels
                .Where(c => c.EpgSourceId == sourceId)
                .ExecuteDeleteAsync(cancellationToken);
            await _db.EpgPrograms
                .Where(p => p.EpgSourceId == sourceId && p.EndTime > now)
                .ExecuteDeleteAsync(cancellationToken);

            // The guide is parsed as it downloads and saved a batch at a
            // time, with the tracker cleared after each save. The old path
            // held every row of the guide tracked at once, which for a large
            // provider was the biggest single allocation in the app. Nothing
            // is left tracked from here on, the source row included; it is
            // read back fresh once the outcome is known.
            _db.ChangeTracker.Clear();

            var channelCount = 0;
            var programCount = 0;
            var mappedCount = 0;

            // The guide ids the playlist reads. Every reader of EpgPrograms
            // joins on IptvChannel.TvgId, so a programme for any other id is
            // never read, and a merged guide covering a whole provider costs
            // the playlist's share of rows instead of the provider's file.
            // Decided once, before the first programme batch is filtered.
            HashSet<string>? keptIds = null;

            async Task<HashSet<string>> EnsureKeptIdsAsync()
            {
                if (keptIds != null) return keptIds;

                // Auto-map runs inside the transaction so the channel rows
                // saved so far are visible on this connection, and a rollback
                // undoes the mappings when the parse fails.
                mappedCount += await AutoMapChannelsAsync(sourceId);
                _db.ChangeTracker.Clear();

                var ids = await _db.IptvChannels
                    .Where(c => !string.IsNullOrEmpty(c.TvgId) && (c.IsEnabled || c.TvgIdIsManual))
                    .Select(c => c.TvgId!)
                    .ToListAsync(cancellationToken);
                keptIds = ids.ToHashSet(StringComparer.Ordinal);
                return keptIds;
            }

            await using var spoolFile = new FileStream(
                spool.FilePath!, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: false);

            var streamResult = await _xmltvParser.StreamParseAsync(
                spoolFile, sourceId, sourceUrl, spool.CharSet,
                onChannels: async batch =>
                {
                    // Every guide channel row stays, even though #506 asked
                    // to keep only the channels the playlist uses. Four
                    // readers need the full list. The manual picker lists
                    // these rows, so a user can map a channel to an id the
                    // playlist never offers. The map endpoint refuses an id
                    // that is not stored here. The auto-map matches channel
                    // names against these rows. The re-sync lookup finds a
                    // source through them. Only the programme table is
                    // trimmed, to the ids the playlist reads.
                    _db.EpgChannels.AddRange(batch.Select(c => new EpgChannel
                    {
                        EpgSourceId = sourceId,
                        ChannelId = c.Id,
                        DisplayName = c.DisplayName,
                        NormalizedName = c.NormalizedName,
                        IconUrl = c.IconUrl
                    }));
                    await _db.SaveChangesAsync(cancellationToken);
                    _db.ChangeTracker.Clear();
                    channelCount += batch.Count;
                },
                onPrograms: async batch =>
                {
                    var ids = await EnsureKeptIdsAsync();

                    // Only future programmes on channels the playlist reads
                    // are kept, matching the delete above.
                    var future = batch.Where(p => p.EndTime > now && ids.Contains(p.ChannelId)).ToList();
                    programCount += future.Count;
                    if (future.Count == 0) return;

                    _db.EpgPrograms.AddRange(future);
                    await _db.SaveChangesAsync(cancellationToken);
                    _db.ChangeTracker.Clear();
                },
                cancellationToken);

            if (!streamResult.Success)
            {
                // Nothing was committed, so the old guide is intact.
                await syncTransaction.RollbackAsync(cancellationToken);
                _db.ChangeTracker.Clear();
                await RecordSyncErrorAsync(sourceId, streamResult.Error);

                return new EpgSyncResult
                {
                    Success = false,
                    Error = streamResult.Error
                };
            }

            // A guide with channels but no programmes never reaches
            // onPrograms; auto-map still runs before the commit, so its
            // mappings land with the guide or roll back with it.
            if (keptIds == null)
            {
                await EnsureKeptIdsAsync();
            }

            // Stamp the source inside the same transaction, on a fresh read,
            // because the batching cleared the tracked copy.
            var syncedSource = await _db.EpgSources.FirstAsync(s => s.Id == sourceId, cancellationToken);
            syncedSource.LastUpdated = DateTime.UtcNow;
            syncedSource.LastError = null;
            syncedSource.ProgramCount = programCount;
            await _db.SaveChangesAsync(cancellationToken);
            await syncTransaction.CommitAsync(cancellationToken);
            guideCommitted = true;

            _logger.LogInformation("[EPG] Synced {ChannelCount} channels and {ProgramCount} programs for source {Id}",
                channelCount, programCount, sourceId);
            _logger.LogInformation("[EPG] Source {Id}: parsed {ParsedCount} programs, kept {KeptCount} for the playlist's channels",
                sourceId, streamResult.ProgramCount, programCount);

            // Auto-map IPTV channels to EPG channels. Runs again after the
            // commit to catch the rare guide that lists a channel after its
            // programmes.
            var postCommitMappedIds = new HashSet<string>(StringComparer.Ordinal);
            mappedCount += await AutoMapChannelsAsync(sourceId, postCommitMappedIds);
            _logger.LogInformation("[EPG] Auto-mapped {MappedCount} IPTV channels to EPG channels", mappedCount);

            // An id mapped after the kept set was decided had its programmes
            // dropped during the parse. Hand them to the caller, which queues
            // the re-sync once the source's gate is free.
            foreach (var guideId in postCommitMappedIds)
            {
                if (keptIds is null || !keptIds.Contains(guideId))
                {
                    refetchGuideIds.Add(guideId);
                }
            }

            var completedAt = DateTime.UtcNow;
            try
            {
                await _notificationService.SendNotificationAsync(
                    NotificationTrigger.OnEpgSyncCompleted,
                    "EPG sync completed",
                    $"{source.Name} synced {channelCount} channels and {programCount} programs. Auto-mapped {mappedCount} channels.",
                    new NotificationEventData
                    {
                        EpgSourceId = sourceId,
                        EpgSourceName = source.Name,
                        ChannelCount = channelCount,
                        ProgramCount = programCount,
                        AutoMappedChannelCount = mappedCount,
                        CompletedAt = completedAt
                    });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[EPG] Could not send the sync completion notification for source {Id}", sourceId);
            }

            return new EpgSyncResult
            {
                Success = true,
                ChannelCount = channelCount,
                ProgramCount = programCount,
                MappedChannelCount = mappedCount
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[EPG] Failed to sync EPG source: {Id}", sourceId);

            // Forget tracked state before recording the failure. If the guide
            // committed before auto-mapping failed, keep the new guide and
            // record that the remaining sync work did not finish.
            _db.ChangeTracker.Clear();
            await RecordSyncErrorAsync(sourceId, ex.Message);

            if (guideCommitted)
            {
                _logger.LogWarning("[EPG] Guide data committed before source {Id} failed to finish", sourceId);
            }

            return new EpgSyncResult
            {
                Success = false,
                Error = ex.Message
            };
        }
        finally
        {
            spool.Delete();
        }
    }

    private async Task RecordSyncErrorAsync(int sourceId, string? error)
    {
        try
        {
            var source = await _db.EpgSources.FirstOrDefaultAsync(s => s.Id == sourceId);
            if (source == null) return;

            source.LastError = string.IsNullOrWhiteSpace(error) ? "EPG sync failed" : error;
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[EPG] Could not record the sync error for source {Id}", sourceId);
        }
    }

    /// <summary>
    /// Re-sync, in the background, every active guide source whose saved
    /// channel rows carry any of the given guide ids. A sync keeps only
    /// the programmes of ids the playlist reads, so an id that became
    /// wanted after the last sync - a manual map, a channel enabled, a
    /// playlist refresh - would otherwise stay empty until the next
    /// scheduled one, up to EpgRefreshHours away.
    /// </summary>
    /// <returns>
    /// A task that completes when the re-syncs finish. When a worker is
    /// already draining the source, it completes once the ids have joined
    /// that worker's queue, and the running passes cover them. The lookup
    /// and the syncs run on a scope of their own, so a request that queued
    /// them can end while the guide is still downloading.
    /// </returns>
    public Task QueueSyncForGuideIdsAsync(IEnumerable<string> guideIds, CancellationToken cancellationToken = default)
    {
        var ids = guideIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (ids.Count == 0) return Task.CompletedTask;

        // The caller's scope can end while the guide downloads, so every
        // read and the syncs themselves run on a scope of their own.
        return Task.Run(async () =>
        {
            var started = new List<(int SourceId, GuideSyncQueue Queue)>();
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var epg = scope.ServiceProvider.GetRequiredService<EpgService>();

                List<int> sourceIds;
                try
                {
                    sourceIds = await epg.FindActiveSourcesWithChannelIdsAsync(ids, cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[EPG] Could not look up guide sources for {IdCount} newly wanted id(s)", ids.Count);
                    return;
                }

                foreach (var sourceId in sourceIds)
                {
                    var queue = QueuedGuideSyncs.GetOrAdd(sourceId, _ => new GuideSyncQueue());
                    lock (queue)
                    {
                        foreach (var id in ids) queue.Pending.Enqueue(id);
                        if (queue.WorkerActive) continue;
                        queue.WorkerActive = true;
                        started.Add((sourceId, queue));
                    }
                }
                if (started.Count == 0) return;

                _logger.LogInformation("[EPG] {IdCount} guide id(s) became wanted; queued sync of {SourceCount} source(s) listing them",
                    ids.Count, started.Count);

                foreach (var (sourceId, queue) in started)
                {
                    try
                    {
                        // The sync reads the wanted ids from the database,
                        // so one pass covers every id that joined before
                        // it. Ids that joined while it ran get the next
                        // pass of this worker, instead of a second worker
                        // downloading the same guide.
                        while (true)
                        {
                            lock (queue)
                            {
                                if (queue.Pending.Count == 0)
                                {
                                    queue.WorkerActive = false;
                                    break;
                                }
                                queue.Pending.Clear();
                            }

                            try
                            {
                                await epg.SyncSourceAsync(sourceId);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "[EPG] Queued guide sync of source {Id} failed", sourceId);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[EPG] Queued guide sync of source {Id} stopped", sourceId);
                        lock (queue) queue.WorkerActive = false;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[EPG] Queued guide sync could not run");
            }
        });
    }

    private async Task<List<int>> FindActiveSourcesWithChannelIdsAsync(List<string> guideIds, CancellationToken cancellationToken)
    {
        return await _db.EpgSources
            .Where(s => s.IsActive)
            .Where(s => _db.EpgChannels.Any(c => c.EpgSourceId == s.Id && guideIds.Contains(c.ChannelId)))
            .Select(s => s.Id)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Auto-map IPTV channels to EPG channels based on name similarity.
    /// Only maps channels that don't already have a TvgId set.
    /// When <paramref name="newlyMappedGuideIds"/> is given, it collects the
    /// guide ids the mappings just assigned, for the caller to re-sync.
    /// </summary>
    public async Task<int> AutoMapChannelsAsync(int? epgSourceId = null, HashSet<string>? newlyMappedGuideIds = null)
    {
        // Get all EPG channels (optionally filtered by source)
        var epgChannelsQuery = _db.EpgChannels.AsQueryable();
        if (epgSourceId.HasValue)
        {
            epgChannelsQuery = epgChannelsQuery.Where(c => c.EpgSourceId == epgSourceId.Value);
        }
        var epgChannels = await epgChannelsQuery.ToListAsync();

        if (epgChannels.Count == 0)
        {
            _logger.LogDebug("[EPG] No EPG channels to map");
            return 0;
        }

        // Get IPTV channels without TvgId
        var iptvChannels = await _db.IptvChannels
            .Where(c => string.IsNullOrEmpty(c.TvgId))
            .ToListAsync();

        if (iptvChannels.Count == 0)
        {
            _logger.LogDebug("[EPG] No IPTV channels need mapping (all have TvgId)");
            return 0;
        }

        _logger.LogDebug("[EPG] Attempting to auto-map {IptvCount} IPTV channels to {EpgCount} EPG channels",
            iptvChannels.Count, epgChannels.Count);

        // Build a dictionary of EPG channels by normalized name for fast lookup
        var epgByNormalizedName = epgChannels
            .Where(c => !string.IsNullOrEmpty(c.NormalizedName))
            .GroupBy(c => c.NormalizedName!)
            .ToDictionary(g => g.Key, g => g.First());

        // Also build a dictionary by display name (case-insensitive)
        var epgByDisplayName = epgChannels
            .GroupBy(c => c.DisplayName.ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.First());

        int mappedCount = 0;

        foreach (var iptvChannel in iptvChannels)
        {
            // Try exact match on normalized name first
            var normalizedIptvName = XmltvParserService.NormalizeName(iptvChannel.Name);

            if (!string.IsNullOrEmpty(normalizedIptvName) && epgByNormalizedName.TryGetValue(normalizedIptvName, out var matchedChannel))
            {
                iptvChannel.TvgId = matchedChannel.ChannelId;
                newlyMappedGuideIds?.Add(matchedChannel.ChannelId);
                mappedCount++;
                _logger.LogDebug("[EPG] Mapped '{IptvChannel}' -> '{EpgChannel}' (normalized: {Normalized})",
                    iptvChannel.Name, matchedChannel.DisplayName, normalizedIptvName);
                continue;
            }

            // Try exact match on display name (case-insensitive)
            var lowerIptvName = iptvChannel.Name.ToLowerInvariant();
            if (epgByDisplayName.TryGetValue(lowerIptvName, out matchedChannel))
            {
                iptvChannel.TvgId = matchedChannel.ChannelId;
                newlyMappedGuideIds?.Add(matchedChannel.ChannelId);
                mappedCount++;
                _logger.LogDebug("[EPG] Mapped '{IptvChannel}' -> '{EpgChannel}' (exact name match)",
                    iptvChannel.Name, matchedChannel.DisplayName);
                continue;
            }

            // Try partial/fuzzy match - look for EPG channels that contain the IPTV channel name or vice versa
            // Containment is only trusted when the leftover text after
            // removing the shorter name is pure decoration (HD/FHD/4K and
            // similar), so "ESPN HD" still matches "ESPN" but "ESPN2" no
            // longer does. The old bidirectional bare Contains cross-mapped
            // sibling channels, and its first-match-wins pick made the
            // result depend on EPG file order. Ambiguity (more than one
            // surviving candidate) skips the channel entirely - the manual
            // EPG picker exists for those.
            var fuzzyCandidates = epgChannels
                .Where(e => IsDecorationOnlyContainment(
                    normalizedIptvName,
                    e.NormalizedName ?? XmltvParserService.NormalizeName(e.DisplayName)))
                .ToList();

            if (fuzzyCandidates.Count == 1)
            {
                iptvChannel.TvgId = fuzzyCandidates[0].ChannelId;
                newlyMappedGuideIds?.Add(fuzzyCandidates[0].ChannelId);
                mappedCount++;
                _logger.LogDebug("[EPG] Mapped '{IptvChannel}' -> '{EpgChannel}' (decoration-only fuzzy match)",
                    iptvChannel.Name, fuzzyCandidates[0].DisplayName);
            }
            else if (fuzzyCandidates.Count > 1)
            {
                _logger.LogDebug("[EPG] Skipping ambiguous auto-map for '{IptvChannel}' ({Count} candidates); use the manual picker",
                    iptvChannel.Name, fuzzyCandidates.Count);
            }
        }

        if (mappedCount > 0)
        {
            await _db.SaveChangesAsync();
        }

        return mappedCount;
    }

    /// <summary>
    /// True when one normalized channel name contains the other AND the
    /// leftover characters are only quality/feed decorations, so "espnhd"
    /// matches "espn" while "espn2" does not.
    /// </summary>
    public static bool IsDecorationOnlyContainment(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
            return false;

        var longer = a.Length >= b.Length ? a : b;
        var shorter = a.Length >= b.Length ? b : a;

        if (longer == shorter)
            return true;

        var idx = longer.IndexOf(shorter, StringComparison.Ordinal);
        if (idx < 0)
            return false;

        var leftover = longer.Remove(idx, shorter.Length);
        return IsDecoration(leftover);
    }

    // Quality/feed suffixes that never change which channel a name refers
    // to. Longest first so compound leftovers ("fhdhevc") strip cleanly.
    private static readonly string[] DecorationTokens =
        { "hevc", "h265", "x265", "fhd", "uhd", "plus", "raw", "hd", "sd", "hq", "4k", "8k" };

    private static bool IsDecoration(string leftover)
    {
        var s = leftover.ToLowerInvariant();
        foreach (var token in DecorationTokens)
        {
            s = s.Replace(token, " ");
        }
        return s.Trim(' ', '-', '_', '.', ':', '|', '(', ')', '[', ']', '+').Length == 0;
    }

    /// <summary>
    /// Sync all active EPG sources
    /// </summary>
    public async Task<List<EpgSyncResult>> SyncAllSourcesAsync(CancellationToken cancellationToken = default)
    {
        var sources = await _db.EpgSources
            .Where(s => s.IsActive)
            .ToListAsync(cancellationToken);

        var results = new List<EpgSyncResult>();

        foreach (var source in sources)
        {
            var result = await SyncSourceAsync(source.Id, cancellationToken);
            result.SourceId = source.Id;
            result.SourceName = source.Name;
            results.Add(result);
        }

        return results;
    }

    // ============================================================================
    // TV Guide Queries
    // ============================================================================

    /// <summary>
    /// Get TV Guide data for a time range with DVR recordings overlaid
    /// </summary>
    public async Task<TvGuideResponse> GetTvGuideAsync(
        DateTime startTime,
        DateTime endTime,
        bool? sportsOnly = null,
        bool? scheduledOnly = null,
        bool? enabledChannelsOnly = null,
        string? group = null,
        string? country = null,
        bool? hasEpgOnly = null,
        int? limit = null,
        int offset = 0,
        string? search = null)
    {
        _logger.LogDebug("[EPG] Getting TV Guide: {Start} to {End}, sportsOnly={SportsOnly}, scheduledOnly={ScheduledOnly}, group={Group}, country={Country}, hasEpgOnly={HasEpgOnly}",
            startTime, endTime, sportsOnly, scheduledOnly, group, country, hasEpgOnly);

        // Get channels with their EPG programs
        var channelsQuery = _db.IptvChannels
            .Where(c => !c.IsHidden)
            .AsQueryable();

        if (enabledChannelsOnly == true)
        {
            channelsQuery = channelsQuery.Where(c => c.IsEnabled);
        }

        if (sportsOnly == true)
        {
            channelsQuery = channelsQuery.Where(c => c.IsSportsChannel);
        }

        if (!string.IsNullOrEmpty(group))
        {
            channelsQuery = channelsQuery.Where(c => c.Group == group);
        }

        if (!string.IsNullOrEmpty(country))
        {
            channelsQuery = channelsQuery.Where(c => c.Country == country);
        }

        // The search runs before paging, so it also finds channels past the
        // ones the guide loads.
        var searchTerm = search?.Trim();
        if (!string.IsNullOrEmpty(searchTerm))
        {
            var searchLower = searchTerm.ToLower();
            int? searchNumber = int.TryParse(searchTerm, out var number) ? number : null;
            channelsQuery = channelsQuery.Where(c =>
                c.Name.ToLower().Contains(searchLower) ||
                (searchNumber != null && c.ChannelNumber == searchNumber));
        }

        // If hasEpgOnly filter is set, only include channels that have EPG data
        // We need to check if the channel's TvgId exists in EpgPrograms for the time range
        if (hasEpgOnly == true)
        {
            var channelIdsWithEpg = await _db.EpgPrograms
                .Where(p => p.StartTime < endTime && p.EndTime > startTime)
                .Select(p => p.ChannelId)
                .Distinct()
                .ToListAsync();

            channelsQuery = channelsQuery.Where(c => !string.IsNullOrEmpty(c.TvgId) && channelIdsWithEpg.Contains(c.TvgId));
        }

        // Get DVR recordings for the time range
        var dvrRecordings = await _db.DvrRecordings
            .Where(r => r.ScheduledStart < endTime && r.ScheduledEnd > startTime)
            .Where(r => r.Status != DvrRecordingStatus.Cancelled)
            .ToListAsync();

        // Build a lookup of DVR recordings by channel ID
        var dvrByChannel = dvrRecordings
            .GroupBy(r => r.ChannelId)
            .ToDictionary(g => g.Key, g => g.ToList());

        // If scheduledOnly, filter to only channels with DVR recordings
        if (scheduledOnly == true)
        {
            var channelIdsWithDvr = dvrByChannel.Keys.ToList();
            channelsQuery = channelsQuery.Where(c => channelIdsWithDvr.Contains(c.Id));
        }

        var totalChannels = await channelsQuery.CountAsync();

        // Apply pagination
        var channels = await channelsQuery
            .OrderBy(c => c.ChannelNumber ?? int.MaxValue)
            .ThenBy(c => c.Name)
            // A unique last key keeps pages from overlapping or skipping rows.
            .ThenBy(c => c.Id)
            .Skip(offset)
            .Take(limit ?? 100)
            .ToListAsync();

        // Get TVG IDs for EPG lookup
        var tvgIds = channels
            .Where(c => !string.IsNullOrEmpty(c.TvgId))
            .Select(c => c.TvgId!)
            .ToList();

        _logger.LogDebug("[EPG] Looking up programs for {ChannelCount} channels with TvgIds. Sample TvgIds: {SampleIds}",
            tvgIds.Count, string.Join(", ", tvgIds.Take(5)));

        // Get EPG programs for these channels in the time range
        var programs = await _db.EpgPrograms
            .Where(p => tvgIds.Contains(p.ChannelId))
            .Where(p => p.StartTime < endTime && p.EndTime > startTime)
            .OrderBy(p => p.StartTime)
            .ToListAsync();

        // When several EPG sources carry the same channel id, keep only the
        // preferred source's rows per channel: lowest Priority wins, ties
        // break on the older source. Stops the guide showing every
        // programme once per source.
        var guideSourcePriorities = await _db.EpgSources
            .ToDictionaryAsync(s => s.Id, s => s.Priority);
        programs = programs
            .GroupBy(p => p.ChannelId, StringComparer.OrdinalIgnoreCase)
            .SelectMany(g =>
            {
                var preferredSource = g
                    .Select(p => p.EpgSourceId)
                    .Distinct()
                    .OrderBy(id => guideSourcePriorities.GetValueOrDefault(id, int.MaxValue))
                    .ThenBy(id => id)
                    .First();
                return g.Where(p => p.EpgSourceId == preferredSource);
            })
            .OrderBy(p => p.StartTime)
            .ToList();

        _logger.LogDebug("[EPG] Found {ProgramCount} programs matching channels in time range", programs.Count);

        // If no programs found, check what channel IDs exist in EPG
        if (programs.Count == 0)
        {
            var sampleEpgChannelIds = await _db.EpgPrograms
                .Where(p => p.StartTime < endTime && p.EndTime > startTime)
                .Select(p => p.ChannelId)
                .Distinct()
                .Take(10)
                .ToListAsync();

            _logger.LogWarning("[EPG] No matching programs. Sample EPG ChannelIds in database: {EpgIds}. Channel TvgIds: {TvgIds}",
                string.Join(", ", sampleEpgChannelIds), string.Join(", ", tvgIds.Take(10)));
        }

        // Build program lookup by channel ID
        var programsByChannel = programs
            .GroupBy(p => p.ChannelId)
            .ToDictionary(g => g.Key, g => g.ToList());

        // Build response
        var response = new TvGuideResponse
        {
            // Ensure times are marked as UTC so they serialize with 'Z' suffix
            StartTime = DateTime.SpecifyKind(startTime, DateTimeKind.Utc),
            EndTime = DateTime.SpecifyKind(endTime, DateTimeKind.Utc),
            TotalChannels = totalChannels,
            Channels = new List<TvGuideChannelResponse>()
        };

        foreach (var channel in channels)
        {
            var channelResponse = new TvGuideChannelResponse
            {
                Id = channel.Id,
                Name = channel.Name,
                LogoUrl = channel.LogoUrl,
                ChannelNumber = channel.ChannelNumber,
                TvgId = channel.TvgId,
                Programs = new List<TvGuideProgram>()
            };

            // Add EPG programs
            if (!string.IsNullOrEmpty(channel.TvgId) && programsByChannel.TryGetValue(channel.TvgId, out var channelPrograms))
            {
                foreach (var program in channelPrograms)
                {
                    var guideProgram = new TvGuideProgram
                    {
                        Id = program.Id,
                        Title = program.Title,
                        Description = program.Description,
                        Category = program.Category,
                        // Ensure times are marked as UTC so they serialize with 'Z' suffix
                        StartTime = DateTime.SpecifyKind(program.StartTime, DateTimeKind.Utc),
                        EndTime = DateTime.SpecifyKind(program.EndTime, DateTimeKind.Utc),
                        IconUrl = program.IconUrl,
                        IsSportsProgram = program.IsSportsProgram,
                        MatchedEventId = program.MatchedEventId
                    };

                    // Check if there's a DVR recording for this program
                    if (dvrByChannel.TryGetValue(channel.Id, out var channelDvr))
                    {
                        var matchingDvr = channelDvr.FirstOrDefault(d =>
                            d.ScheduledStart <= program.StartTime && d.ScheduledEnd >= program.EndTime);

                        if (matchingDvr != null)
                        {
                            guideProgram.HasDvrRecording = true;
                            guideProgram.DvrRecordingId = matchingDvr.Id;
                            guideProgram.DvrRecordingStatus = matchingDvr.Status.ToString();
                        }
                    }

                    channelResponse.Programs.Add(guideProgram);
                }
            }

            // Add DVR recordings that don't have matching EPG programs
            if (dvrByChannel.TryGetValue(channel.Id, out var dvrList))
            {
                foreach (var dvr in dvrList)
                {
                    // Check if we already added this via EPG
                    var alreadyAdded = channelResponse.Programs.Any(p =>
                        p.HasDvrRecording && p.DvrRecordingId == dvr.Id);

                    if (!alreadyAdded)
                    {
                        channelResponse.Programs.Add(new TvGuideProgram
                        {
                            Id = 0, // No EPG program ID
                            Title = dvr.Title,
                            Description = null,
                            Category = "DVR Recording",
                            // Ensure times are marked as UTC so they serialize with 'Z' suffix
                            StartTime = DateTime.SpecifyKind(dvr.ScheduledStart, DateTimeKind.Utc),
                            EndTime = DateTime.SpecifyKind(dvr.ScheduledEnd, DateTimeKind.Utc),
                            IsSportsProgram = true, // Assume DVR recordings are sports
                            HasDvrRecording = true,
                            DvrRecordingId = dvr.Id,
                            DvrRecordingStatus = dvr.Status.ToString(),
                            MatchedEventId = dvr.EventId
                        });
                    }
                }

                // Re-sort programs by start time
                channelResponse.Programs = channelResponse.Programs
                    .OrderBy(p => p.StartTime)
                    .ToList();
            }

            response.Channels.Add(channelResponse);
        }

        return response;
    }

    /// <summary>
    /// Get a single EPG program by ID
    /// </summary>
    public async Task<EpgProgram?> GetProgramByIdAsync(int id)
    {
        return await _db.EpgPrograms
            .Include(p => p.EpgSource)
            .Include(p => p.MatchedEvent)
            .FirstOrDefaultAsync(p => p.Id == id);
    }

    /// <summary>
    /// Get programs for a specific channel in a time range
    /// </summary>
    public async Task<List<EpgProgram>> GetProgramsForChannelAsync(string channelId, DateTime startTime, DateTime endTime)
    {
        return await _db.EpgPrograms
            .Where(p => p.ChannelId == channelId)
            .Where(p => p.StartTime < endTime && p.EndTime > startTime)
            .OrderBy(p => p.StartTime)
            .ToListAsync();
    }

    // A single large delete held the SQLite write lock for 90 minutes and
    // blocked every other write.
    private const int CleanupBatchSize = 1000;

    /// <summary>
    /// Clean up old EPG programs
    /// </summary>
    public async Task<int> CleanupOldProgramsAsync(int daysToKeep = 1, CancellationToken cancellationToken = default)
    {
        var cutoff = DateTime.UtcNow.AddDays(-daysToKeep);

        var total = 0;
        while (true)
        {
            var ids = await _db.EpgPrograms
                .Where(p => p.EndTime < cutoff)
                .OrderBy(p => p.Id)
                .Select(p => p.Id)
                .Take(CleanupBatchSize)
                .ToListAsync(cancellationToken);

            if (ids.Count == 0) break;

            total += await _db.EpgPrograms
                .Where(p => ids.Contains(p.Id))
                .ExecuteDeleteAsync(cancellationToken);

            if (ids.Count < CleanupBatchSize) break;
        }

        _logger.LogInformation("[EPG] Cleaned up {Count} old EPG programs", total);

        return total;
    }
}

/// <summary>
/// Result of EPG sync operation
/// </summary>
public class EpgSyncResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public int? SourceId { get; set; }
    public string? SourceName { get; set; }
    public int ChannelCount { get; set; }
    public int ProgramCount { get; set; }
    public int MappedChannelCount { get; set; }
}

/// <summary>
/// TV Guide response containing channels with their programs
/// </summary>
public class TvGuideResponse
{
    public DateTime StartTime { get; set; }
    public DateTime EndTime { get; set; }
    public List<TvGuideChannelResponse> Channels { get; set; } = new();
    public int TotalChannels { get; set; }
}

/// <summary>
/// Channel with its programs for TV Guide display
/// </summary>
public class TvGuideChannelResponse
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? LogoUrl { get; set; }
    public int? ChannelNumber { get; set; }
    public string? TvgId { get; set; }
    public List<TvGuideProgram> Programs { get; set; } = new();
}

/// <summary>
/// Program entry for TV Guide display
/// </summary>
public class TvGuideProgram
{
    public int Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? Category { get; set; }
    public DateTime StartTime { get; set; }
    public DateTime EndTime { get; set; }
    public string? IconUrl { get; set; }
    public bool IsSportsProgram { get; set; }
    public bool HasDvrRecording { get; set; }
    public int? DvrRecordingId { get; set; }
    public string? DvrRecordingStatus { get; set; }
    public int? MatchedEventId { get; set; }
}

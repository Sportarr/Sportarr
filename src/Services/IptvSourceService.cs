using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sportarr.Api.Data;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Models;
using Sportarr.Api.Helpers;

namespace Sportarr.Api.Services;

/// <summary>
/// Service for managing IPTV sources and channels.
/// Handles CRUD operations, channel syncing, and channel testing.
/// </summary>
public class IptvSourceService
{
    private readonly ILogger<IptvSourceService> _logger;
    private readonly SportarrDbContext _db;
    private readonly M3uParserService _m3uParser;
    private readonly XtreamCodesClient _xtreamClient;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IServiceScopeFactory _scopeFactory;

    public IptvSourceService(
        ILogger<IptvSourceService> logger,
        SportarrDbContext db,
        M3uParserService m3uParser,
        XtreamCodesClient xtreamClient,
        IHttpClientFactory httpClientFactory,
        IServiceScopeFactory scopeFactory)
    {
        _logger = logger;
        _db = db;
        _m3uParser = m3uParser;
        _xtreamClient = xtreamClient;
        _httpClientFactory = httpClientFactory;
        _scopeFactory = scopeFactory;
    }

    // ============================================================================
    // IPTV Source CRUD
    // ============================================================================

    /// <summary>
    /// Get all IPTV sources
    /// </summary>
    public async Task<List<IptvSource>> GetAllSourcesAsync()
    {
        return await _db.IptvSources
            .OrderBy(s => s.Name)
            .ToListAsync();
    }

    /// <summary>
    /// Get IPTV source by ID
    /// </summary>
    public async Task<IptvSource?> GetSourceByIdAsync(int id)
    {
        return await _db.IptvSources
            .Include(s => s.Channels)
            .FirstOrDefaultAsync(s => s.Id == id);
    }

    /// <summary>
    /// Add a new IPTV source
    /// </summary>
    public async Task<IptvSource> AddSourceAsync(AddIptvSourceRequest request)
    {
        _logger.LogInformation("[IPTV] Adding new source: {Name} ({Type})", request.Name, request.Type);

        var source = request.ToEntity();

        // Guard against duplicate sources. The initial channel sync below runs
        // inline and can take a long time for large providers, so a user who
        // clicks Add again during that wait would otherwise stack identical
        // copies (reported: 12 duplicates from repeated clicks). Reject a source
        // whose URL + username + type already exists.
        var existing = await _db.IptvSources.FirstOrDefaultAsync(s =>
            s.Url == source.Url && s.Username == source.Username && s.Type == source.Type);
        if (existing != null)
        {
            throw new InvalidOperationException(
                $"An IPTV source with this URL already exists (\"{existing.Name}\"). Edit or delete the existing one instead of adding it again.");
        }

        _db.IptvSources.Add(source);
        await _db.SaveChangesAsync();

        _logger.LogInformation("[IPTV] Source added with ID: {Id}", source.Id);

        // Kick off the initial channel sync in the background so the Add request
        // returns immediately. A large provider's first sync can take minutes;
        // running it inline made the POST hang for tens of seconds and invited
        // repeated Add clicks. Uses a fresh DI scope because this request's
        // DbContext is disposed as soon as the response is sent.
        var sourceId = source.Id;
        _ = Task.Run(async () =>
        {
            using var scope = _scopeFactory.CreateScope();
            var provider = scope.ServiceProvider;
            var svc = provider.GetRequiredService<IptvSourceService>();
            var log = provider.GetRequiredService<ILogger<IptvSourceService>>();
            try
            {
                await svc.SyncChannelsAsync(sourceId);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "[IPTV] Background initial sync failed for source {Id}", sourceId);
                var db = provider.GetRequiredService<SportarrDbContext>();
                var s = await db.IptvSources.FirstOrDefaultAsync(x => x.Id == sourceId);
                if (s != null)
                {
                    s.LastError = $"Initial sync failed: {ex.Message}";
                    await db.SaveChangesAsync();
                }
            }
        });

        return source;
    }

    /// <summary>
    /// Update an IPTV source
    /// </summary>
    public async Task<IptvSource?> UpdateSourceAsync(int id, AddIptvSourceRequest request)
    {
        var source = await _db.IptvSources.FindAsync(id);
        if (source == null)
            return null;

        _logger.LogInformation("[IPTV] Updating source: {Id} ({Name})", id, request.Name);

        source.Name = request.Name;
        source.Type = request.Type;
        source.Url = request.Url;
        source.Username = request.Username;
        // Only update password if a new one is provided (preserve existing if empty)
        if (!string.IsNullOrEmpty(request.Password))
        {
            source.Password = request.Password;
        }
        source.MaxStreams = request.MaxStreams;
        source.UserAgent = request.UserAgent;
        source.FfmpegInputArgs = request.FfmpegInputArgs;

        await _db.SaveChangesAsync();

        return source;
    }

    /// <summary>
    /// Delete an IPTV source and all its channels
    /// </summary>
    public async Task<bool> DeleteSourceAsync(int id)
    {
        var source = await _db.IptvSources.FindAsync(id);
        if (source == null)
            return false;

        _logger.LogInformation("[IPTV] Deleting source: {Id} ({Name})", id, source.Name);

        // Detach any guide sources linked to this playlist so they remain as
        // standalone EPG sources instead of pointing at a deleted provider.
        var linkedGuides = await _db.EpgSources.Where(e => e.IptvSourceId == id).ToListAsync();
        foreach (var guide in linkedGuides)
            guide.IptvSourceId = null;

        _db.IptvSources.Remove(source);
        await _db.SaveChangesAsync();

        return true;
    }

    /// <summary>
    /// Delete several sources in one transaction. Lets the user clear out a batch
    /// of sources (e.g. accidental duplicates) with a single action instead of a
    /// separate request per source.
    /// </summary>
    public async Task<int> DeleteSourcesAsync(IEnumerable<int> ids)
    {
        var idList = ids.Distinct().ToList();
        if (idList.Count == 0)
            return 0;

        var sources = await _db.IptvSources.Where(s => idList.Contains(s.Id)).ToListAsync();
        if (sources.Count == 0)
            return 0;

        _logger.LogInformation("[IPTV] Bulk-deleting {Count} source(s)", sources.Count);

        // Detach any guide sources linked to these playlists (see DeleteSourceAsync).
        var linkedGuides = await _db.EpgSources
            .Where(e => e.IptvSourceId != null && idList.Contains(e.IptvSourceId.Value))
            .ToListAsync();
        foreach (var guide in linkedGuides)
            guide.IptvSourceId = null;

        _db.IptvSources.RemoveRange(sources);
        await _db.SaveChangesAsync();

        return sources.Count;
    }

    /// <summary>
    /// Toggle source active status
    /// </summary>
    public async Task<IptvSource?> ToggleSourceActiveAsync(int id)
    {
        var source = await _db.IptvSources.FindAsync(id);
        if (source == null)
            return null;

        source.IsActive = !source.IsActive;
        await _db.SaveChangesAsync();

        _logger.LogInformation("[IPTV] Source {Id} is now {Status}",
            id, source.IsActive ? "active" : "inactive");

        return source;
    }

    // ============================================================================
    // Channel Operations
    // ============================================================================

    /// <summary>
    /// Sync channels from an IPTV source
    /// </summary>
    // One sync per source at a time. Two syncs that overlap both see no
    // existing rows and both insert every channel.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, SemaphoreSlim> SyncGates = new();

    /// <summary>
    /// True while a playlist sync for this source runs.
    /// </summary>
    public static bool IsSyncRunning(int sourceId) =>
        SyncGates.TryGetValue(sourceId, out var gate) && gate.CurrentCount == 0;

    public async Task<int> SyncChannelsAsync(int sourceId)
    {
        var gate = SyncGates.GetOrAdd(sourceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            return await SyncChannelsCoreAsync(sourceId);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Keep the first channel for each stream URL. Providers often list one
    /// stream in two categories. The second copy then matched no existing
    /// row and was added again on every sync, so the guide showed it twice.
    /// </summary>
    internal static List<IptvChannel> DistinctByStreamUrl(List<IptvChannel> channels)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return channels.Where(c => string.IsNullOrEmpty(c.StreamUrl) || seen.Add(c.StreamUrl)).ToList();
    }

    private async Task<int> SyncChannelsCoreAsync(int sourceId)
    {
        var source = await _db.IptvSources.FindAsync(sourceId);
        if (source == null)
            throw new ArgumentException($"Source {sourceId} not found");

        _logger.LogInformation("[IPTV] Syncing channels for source: {Name} ({Type})",
            source.Name, source.Type);

        try
        {
            List<IptvChannel> channels;

            if (source.Type == IptvSourceType.M3U)
            {
                channels = await _m3uParser.ParseFromUrlAsync(source.Url, source.Id, source.UserAgent);
            }
            else if (source.Type == IptvSourceType.Xtream)
            {
                if (string.IsNullOrEmpty(source.Username) || string.IsNullOrEmpty(source.Password))
                    throw new InvalidOperationException("Xtream source requires username and password");

                channels = await _xtreamClient.FetchChannelsAsync(
                    source.Url, source.Username, source.Password, source.Id);
            }
            else
            {
                throw new NotSupportedException($"Source type {source.Type} not supported");
            }

            var listed = channels.Count;
            channels = DistinctByStreamUrl(channels);
            if (channels.Count < listed)
            {
                _logger.LogInformation("[IPTV] {Source} lists {Count} stream(s) more than once; kept one copy of each",
                    source.Name, listed - channels.Count);
            }

            // Upsert in place. The old delete-and-recreate approach gave
            // every channel a new Id on every refresh, which cascade-deleted
            // league mappings, team mappings, and the ENTIRE DvrRecordings
            // history for the source, and reset favorites, hidden flags, and
            // EPG mappings.
            var newlyWantedGuideIds = new HashSet<string>(StringComparer.Ordinal);
            var liveCount = await UpsertChannelsAsync(source, channels, newlyWantedGuideIds);

            // Update source metadata
            source.ChannelCount = liveCount;
            source.LastUpdated = DateTime.UtcNow;
            source.LastError = null;

            await _db.SaveChangesAsync();

            _logger.LogInformation("[IPTV] Synced {Count} channels for source: {Name}",
                liveCount, source.Name);

            // A guide sync that ran before this refresh dropped the
            // programmes of ids the playlist did not read yet. The sources
            // carrying the new ones re-sync in the background.
            QueueGuideSync(newlyWantedGuideIds);

            return liveCount;
        }
        catch (Exception ex)
        {
            source.LastError = ex.Message;
            source.LastUpdated = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            _logger.LogError(ex, "[IPTV] Failed to sync channels for source: {Name}", source.Name);
            throw;
        }
    }

    /// <summary>
    /// Marker written to LastError when a channel is auto-retired because it
    /// vanished from the provider playlist. Lets a later sync distinguish an
    /// auto-retired channel (safe to re-enable when it returns) from one the
    /// user disabled by hand.
    /// </summary>
    public const string RemovedFromPlaylistError = "No longer present in the provider playlist";

    /// <summary>
    /// Kick the guide re-sync for ids the playlist just started reading.
    /// Fire and forget, the same shape as the initial sync in AddSourceAsync:
    /// the request returns while the guide downloads.
    /// </summary>
    private void QueueGuideSync(IEnumerable<string?> guideIds)
    {
        var ids = guideIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (ids.Count == 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var epg = scope.ServiceProvider.GetRequiredService<EpgService>();
                await epg.QueueSyncForGuideIdsAsync(ids);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[IPTV] Could not queue the guide re-sync for {Count} newly wanted id(s)", ids.Count);
            }
        });
    }

    /// <summary>
    /// The guide id a sync keeps programmes for, or null when the channel
    /// does not read the guide: it needs an id and is either enabled or
    /// manually mapped.
    /// </summary>
    private static string? WantedGuideId(IptvChannel channel) =>
        !string.IsNullOrWhiteSpace(channel.TvgId) && (channel.IsEnabled || channel.TvgIdIsManual)
            ? channel.TvgId
            : null;

    /// <summary>
    /// Reconcile the freshly parsed channel list against the existing rows
    /// without ever recreating a surviving channel. Matching is three-pass:
    /// stream URL first (stable for M3U, carries the stream id for Xtream),
    /// then tvg-id, then name - the latter two only when the key is unique on
    /// both sides, which handles Xtream credential rotation where every URL
    /// changes at once. Matched rows are updated in place (preserving Id,
    /// favorites, hidden flag, and an established EPG mapping in TvgId).
    /// Channels that vanished from the playlist are deleted only when nothing
    /// references them; rows with mappings, recordings, or a favorite flag
    /// are retired (disabled + marked) instead, because deleting them would
    /// cascade away the user's mappings and recording history.
    /// When <paramref name="newlyWantedGuideIds"/> is given, it collects the
    /// guide ids the refresh just made wanted, for the caller to re-sync.
    /// </summary>
    internal async Task<int> UpsertChannelsAsync(
        IptvSource source,
        List<IptvChannel> incoming,
        HashSet<string>? newlyWantedGuideIds = null)
    {
        var existing = await _db.IptvChannels
            .Where(c => c.SourceId == source.Id)
            .OrderBy(c => c.Id)
            .ToListAsync();

        var matched = new List<(IptvChannel Existing, IptvChannel Incoming)>();
        var claimedExisting = new HashSet<int>();
        var consumedIncoming = new HashSet<IptvChannel>();

        // Pass 1: exact stream URL. Older syncs could store one stream twice.
        // Of those copies, the one the user set up keeps the stream, so its
        // mappings and recordings stay on an enabled channel. The others
        // then count as gone from the playlist and are retired or removed.
        var duplicateIds = existing
            .GroupBy(c => c.StreamUrl, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .SelectMany(g => g.Select(c => c.Id))
            .ToList();
        var inUse = new HashSet<int>();
        if (duplicateIds.Count > 0)
        {
            inUse.UnionWith(await _db.ChannelLeagueMappings
                .Where(m => duplicateIds.Contains(m.ChannelId)).Select(m => m.ChannelId).ToListAsync());
            inUse.UnionWith(await _db.ChannelTeamMappings
                .Where(m => duplicateIds.Contains(m.ChannelId)).Select(m => m.ChannelId).ToListAsync());
            inUse.UnionWith(await _db.DvrRecordings
                .Where(r => duplicateIds.Contains(r.ChannelId)).Select(r => r.ChannelId).ToListAsync());
        }
        bool SetUp(IptvChannel c) => inUse.Contains(c.Id) || c.IsFavorite || c.TvgIdIsManual || !string.IsNullOrWhiteSpace(c.TvgId);

        var byUrl = new Dictionary<string, IptvChannel>(StringComparer.Ordinal);
        foreach (var c in existing.OrderByDescending(SetUp).ThenBy(c => c.Id))
            byUrl.TryAdd(c.StreamUrl, c);

        foreach (var inc in incoming)
        {
            if (byUrl.TryGetValue(inc.StreamUrl, out var ex) && claimedExisting.Add(ex.Id))
            {
                matched.Add((ex, inc));
                consumedIncoming.Add(inc);
            }
        }

        // Passes 2 + 3: tvg-id, then name - only where the key is unique
        // among the still-unmatched rows on BOTH sides, so duplicated keys
        // can never cross-wire two different channels.
        void MatchByKey(Func<IptvChannel, string?> keyOf)
        {
            var remainingExisting = existing
                .Where(c => !claimedExisting.Contains(c.Id))
                .Select(c => (Channel: c, Key: keyOf(c)))
                .Where(t => !string.IsNullOrWhiteSpace(t.Key))
                .GroupBy(t => t.Key!, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.First().Channel, StringComparer.OrdinalIgnoreCase);

            var remainingIncoming = incoming
                .Where(c => !consumedIncoming.Contains(c))
                .Select(c => (Channel: c, Key: keyOf(c)))
                .Where(t => !string.IsNullOrWhiteSpace(t.Key))
                .GroupBy(t => t.Key!, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.First().Channel, StringComparer.OrdinalIgnoreCase);

            foreach (var (key, ex) in remainingExisting)
            {
                if (remainingIncoming.TryGetValue(key, out var inc) && claimedExisting.Add(ex.Id))
                {
                    matched.Add((ex, inc));
                    consumedIncoming.Add(inc);
                }
            }
        }

        MatchByKey(c => c.TvgId);
        MatchByKey(c => c.Name);

        // Update matched rows in place.
        foreach (var (ex, inc) in matched)
        {
            var wantedGuideIdBefore = WantedGuideId(ex);

            ex.Name = inc.Name;
            ex.StreamUrl = inc.StreamUrl;
            ex.ChannelNumber = inc.ChannelNumber;
            ex.LogoUrl = inc.LogoUrl;
            ex.Group = inc.Group;
            ex.TvgName = inc.TvgName;
            ex.IsSportsChannel = inc.IsSportsChannel;
            ex.Country = inc.Country;
            ex.Language = inc.Language;
            ex.DetectedNetwork = inc.DetectedNetwork;
            // A quality the user set by hand stays. The playlist's name
            // detection only fills channels nobody corrected.
            if (!ex.QualityScoreIsManual)
            {
                ex.DetectedQuality = inc.DetectedQuality;
                ex.QualityScore = inc.QualityScore;
            }
            ex.HasArchive = inc.HasArchive;
            ex.ArchiveDays = inc.ArchiveDays;

            // Channels that predate the manual marker carry no record of who
            // chose their id. A playlist that offers none while one is stored
            // is the clear case: that id came from somewhere else, which means
            // somebody set it, so it is recognised as theirs and the channel
            // is kept when the provider drops it.
            //
            // Deliberately not inferred from the two ids merely differing. A
            // provider rotating its identifiers looks exactly like that, and
            // marking every channel manual would put back the very hoarding
            // this was meant to end.
            if (!ex.TvgIdIsManual
                && !string.IsNullOrWhiteSpace(ex.TvgId)
                && string.IsNullOrWhiteSpace(inc.TvgId))
            {
                ex.TvgIdIsManual = true;
            }

            // TvgId doubles as the EPG mapping (set by auto-map or the manual
            // picker); never clobber an established mapping with playlist data.
            if (string.IsNullOrWhiteSpace(ex.TvgId) && !string.IsNullOrWhiteSpace(inc.TvgId))
            {
                // Nothing stored, so take what the playlist offers. It came
                // from the playlist, which is what the marker records.
                ex.TvgId = inc.TvgId;
            }

            // A channel we auto-retired in an earlier sync has returned.
            if (!ex.IsEnabled && ex.LastError == RemovedFromPlaylistError)
            {
                ex.IsEnabled = true;
                ex.LastError = null;
                ex.Status = IptvChannelStatus.Unknown;
            }

            var wantedGuideIdAfter = WantedGuideId(ex);
            if (wantedGuideIdAfter != null && wantedGuideIdAfter != wantedGuideIdBefore)
            {
                newlyWantedGuideIds?.Add(wantedGuideIdAfter);
            }
        }

        // Handle channels that vanished from the playlist.
        var disappeared = existing.Where(c => !claimedExisting.Contains(c.Id)).ToList();
        var removed = 0;
        var retired = 0;
        if (disappeared.Count > 0)
        {
            var ids = disappeared.Select(c => c.Id).ToList();
            var referenced = new HashSet<int>();
            referenced.UnionWith(await _db.ChannelLeagueMappings
                .Where(m => ids.Contains(m.ChannelId)).Select(m => m.ChannelId).Distinct().ToListAsync());
            referenced.UnionWith(await _db.ChannelTeamMappings
                .Where(m => ids.Contains(m.ChannelId)).Select(m => m.ChannelId).Distinct().ToListAsync());
            referenced.UnionWith(await _db.DvrRecordings
                .Where(r => ids.Contains(r.ChannelId)).Select(r => r.ChannelId).Distinct().ToListAsync());

            foreach (var c in disappeared)
            {
                // Anything the user has touched is retired rather than deleted.
                // A provider dropping a channel for one refresh is common, and
                // deleting it threw away the hidden flag, a deliberate disable
                // and the EPG mapping with it, so the channel came back with
                // defaults and reappeared in lists the user had taken it out
                // of. A retired row keeps all of that and is revived when the
                // channel returns.
                var userConfigured = c.IsFavorite
                    || c.IsHidden
                    || (!c.IsEnabled && c.LastError != RemovedFromPlaylistError)
                    || c.TvgIdIsManual;

                if (referenced.Contains(c.Id) || userConfigured)
                {
                    // Only a channel that was enabled gets the auto-retired
                    // marker. Stamping it on one the user had disabled would
                    // make the revival on its return read it as the app's own
                    // retirement and switch it back on, undoing the very
                    // setting this branch exists to keep.
                    if (c.IsEnabled)
                    {
                        c.IsEnabled = false;
                        c.Status = IptvChannelStatus.Offline;
                        c.LastError = RemovedFromPlaylistError;
                        retired++;
                    }
                }
                else
                {
                    _db.IptvChannels.Remove(c);
                    removed++;
                }
            }
        }

        var added = incoming.Where(c => !consumedIncoming.Contains(c)).ToList();
        _db.IptvChannels.AddRange(added);

        foreach (var channel in added)
        {
            var guideId = WantedGuideId(channel);
            if (guideId != null) newlyWantedGuideIds?.Add(guideId);
        }

        _logger.LogInformation(
            "[IPTV] Channel reconcile for {Name}: {Updated} updated, {Added} added, {Removed} removed, {Retired} retired (had mappings/recordings/favorite)",
            source.Name, matched.Count, added.Count, removed, retired);

        return matched.Count + added.Count;
    }

    /// <summary>
    /// Get channels for a source with optional filtering
    /// </summary>
    public async Task<List<IptvChannel>> GetChannelsAsync(
        int sourceId,
        bool? sportsOnly = null,
        string? group = null,
        string? search = null,
        int? limit = null,
        int offset = 0)
    {
        var query = _db.IptvChannels
            .Where(c => c.SourceId == sourceId);

        if (sportsOnly == true)
        {
            query = query.Where(c => c.IsSportsChannel);
        }

        if (!string.IsNullOrEmpty(group))
        {
            query = query.Where(c => c.Group == group);
        }

        if (!string.IsNullOrEmpty(search))
        {
            var searchLower = search.ToLower();
            query = query.Where(c =>
                c.Name.ToLower().Contains(searchLower) ||
                (c.Group != null && c.Group.ToLower().Contains(searchLower)));
        }

        query = query
            .OrderBy(c => c.ChannelNumber)
            .ThenBy(c => c.Name)
            .Skip(offset);

        if (limit.HasValue)
        {
            query = query.Take(limit.Value);
        }

        return await query.ToListAsync();
    }

    /// <summary>
    /// Get all unique groups/categories for a source
    /// </summary>
    public async Task<List<string>> GetChannelGroupsAsync(int sourceId)
    {
        return await _db.IptvChannels
            .Where(c => c.SourceId == sourceId && c.Group != null)
            .Select(c => c.Group!)
            .Distinct()
            .OrderBy(g => g)
            .ToListAsync();
    }

    /// <summary>
    /// Get channel statistics for a source
    /// </summary>
    public async Task<ChannelStats> GetChannelStatsAsync(int sourceId)
    {
        var channels = await _db.IptvChannels
            .Where(c => c.SourceId == sourceId)
            .ToListAsync();

        return new ChannelStats
        {
            TotalCount = channels.Count,
            SportsCount = channels.Count(c => c.IsSportsChannel),
            OnlineCount = channels.Count(c => c.Status == IptvChannelStatus.Online),
            OfflineCount = channels.Count(c => c.Status == IptvChannelStatus.Offline),
            UnknownCount = channels.Count(c => c.Status == IptvChannelStatus.Unknown),
            EnabledCount = channels.Count(c => c.IsEnabled),
            GroupCount = channels.Where(c => c.Group != null).Select(c => c.Group).Distinct().Count()
        };
    }

    /// <summary>
    /// Test a channel's stream connectivity
    /// </summary>

    /// <summary>
    /// Ask a stream URL whether it is alive. HEAD is tried first because it
    /// costs nothing, but a great many IPTV servers refuse it while serving the
    /// same URL over GET, so a refusal falls back to a GET for the first byte
    /// with the body left unread. Without that fallback a working channel was
    /// recorded as offline.
    /// </summary>
    private Task<HttpResponseMessage> ProbeChannelAsync(
        HttpClient httpClient, IptvChannel channel, CancellationToken ct) =>
        ProbeChannelAsync(
            httpClient,
            new Uri(channel.StreamUrl, UriKind.Absolute),
            channel.Source?.UserAgent,
            ct);

    internal static async Task<HttpResponseMessage> ProbeChannelAsync(
        HttpClient httpClient,
        Uri streamUri,
        string? userAgent,
        CancellationToken ct)
    {
        var effectiveUserAgent = string.IsNullOrEmpty(userAgent)
            ? "VLC/3.0.18 LibVLC/3.0.18"
            : userAgent;

        HttpResponseMessage? headResponse = null;
        try
        {
            headResponse = await IptvEndpoints.SendStreamRequestAsync(
                httpClient,
                HttpMethod.Head,
                streamUri,
                effectiveUserAgent,
                ct);

            if (headResponse.IsSuccessStatusCode)
            {
                return headResponse;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            // Some servers close the connection on HEAD rather than answering.
        }

        // Headers only: a live stream would otherwise be pulled for as long as
        // the probe held it open. The shared helper also follows provider
        // redirects before this health check evaluates the status.
        var getResponse = await IptvEndpoints.SendStreamRequestAsync(
            httpClient,
            HttpMethod.Get,
            streamUri,
            effectiveUserAgent,
            ct,
            request => request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1));

        if (getResponse.IsSuccessStatusCode || headResponse == null)
        {
            headResponse?.Dispose();
            return getResponse;
        }

        // Neither worked, so report whichever the server gave for HEAD.
        getResponse.Dispose();
        return headResponse;
    }
    public async Task<(bool Success, string? Error)> TestChannelAsync(int channelId)
    {
        var channel = await _db.IptvChannels
            .Include(c => c.Source)
            .FirstOrDefaultAsync(c => c.Id == channelId);

        if (channel == null)
            return (false, "Channel not found");

        try
        {
            _logger.LogDebug("[IPTV] Testing channel: {Name} ({Url})",
                channel.Name, Sportarr.Api.Helpers.SecretRedactor.Url(channel.StreamUrl));

            // Use the SSRF-guarded client. Redirects are followed by the shared
            // helper so each hop is scheme-checked, bounded, and validated by
            // the client's ConnectCallback before a socket is opened.
            var httpClient = _httpClientFactory.CreateClient("StreamProxy");

            // Use a short timeout for testing
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            // HEAD first, then a ranged GET if that is refused. Plenty of IPTV
            // servers, Xtream ones especially, answer HEAD with 405 or 400 while
            // serving the same URL happily over GET, and the channel was marked
            // offline on the strength of that. Channel selection now sends a
            // channel it believes to be dead to the back of the queue, so a
            // false reading here keeps a recording off a working stream.
            using var response = await ProbeChannelAsync(httpClient, channel, cts.Token);

            if (response.IsSuccessStatusCode)
            {
                channel.Status = IptvChannelStatus.Online;
                channel.LastChecked = DateTime.UtcNow;
                channel.LastError = null;
                await _db.SaveChangesAsync();

                return (true, null);
            }
            else
            {
                var error = $"HTTP {(int)response.StatusCode}: {response.ReasonPhrase}";
                channel.Status = IptvChannelStatus.Offline;
                channel.LastChecked = DateTime.UtcNow;
                channel.LastError = error;
                await _db.SaveChangesAsync();

                return (false, error);
            }
        }
        catch (TaskCanceledException)
        {
            channel.Status = IptvChannelStatus.Offline;
            channel.LastChecked = DateTime.UtcNow;
            channel.LastError = "Connection timed out";
            await _db.SaveChangesAsync();

            return (false, "Connection timed out");
        }
        catch (Exception ex) when (FindSsrfRefusal(ex) is { } refusal)
        {
            // Point the user at the setting that allows a LAN stream source.
            var error = SsrfRefusalMessage(refusal);
            channel.Status = IptvChannelStatus.Error;
            channel.LastChecked = DateTime.UtcNow;
            channel.LastError = error;
            await _db.SaveChangesAsync();

            return (false, error);
        }
        catch (Exception ex)
        {
            channel.Status = IptvChannelStatus.Error;
            channel.LastChecked = DateTime.UtcNow;
            channel.LastError = ex.Message;
            await _db.SaveChangesAsync();

            return (false, ex.Message);
        }
    }

    private static string SsrfRefusalMessage(SsrfRefusedException refusal)
    {
        if (IPAddress.TryParse(refusal.Host, out _))
            return $"Refused to connect to {refusal.Host} because it is a private network address. To allow it, add it to Trusted Stream Networks under IPTV settings > Recording > Advanced.";

        var ips = string.Join(", ", refusal.ResolvedAddresses.Select(a => a.ToString()));
        if (ips.Length == 0)
            return $"Refused to connect to {refusal.Host} because it resolves to no public address. To allow it, add the address it resolves to to Trusted Stream Networks under IPTV settings > Recording > Advanced.";

        return $"Refused to connect to {refusal.Host} ({ips}) because it resolves to a private network address. To allow it, add {ips} to Trusted Stream Networks under IPTV settings > Recording > Advanced.";
    }

    private static SsrfRefusedException? FindSsrfRefusal(Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            if (current is SsrfRefusedException refusal)
                return refusal;
        }
        return null;
    }

    /// <summary>
    /// Toggle channel enabled status
    /// </summary>
    public async Task<IptvChannel?> ToggleChannelEnabledAsync(int channelId)
    {
        var channel = await _db.IptvChannels.FindAsync(channelId);
        if (channel == null)
            return null;

        channel.IsEnabled = !channel.IsEnabled;
        await _db.SaveChangesAsync();

        // Enabling makes the guide id wanted. A sync that ran while the
        // channel was off dropped its programmes; re-sync the sources
        // listing the id so the guide fills in.
        if (channel.IsEnabled)
        {
            QueueGuideSync(new[] { channel.TvgId });
        }

        return channel;
    }

    /// <summary>
    /// Set a channel's quality label and score by hand, or clear the
    /// override with a null score and restore name detection.
    /// </summary>
    public async Task<IptvChannel?> SetChannelQualityAsync(int channelId, int? score, string? label)
    {
        var channel = await _db.IptvChannels.FindAsync(channelId);
        if (channel == null)
            return null;

        if (score.HasValue)
        {
            channel.QualityScore = score.Value;
            channel.DetectedQuality = label ?? channel.DetectedQuality;
            channel.QualityScoreIsManual = true;
            _logger.LogInformation("[IPTV] Channel {ChannelId} quality set by hand: {Score} ({Label})",
                channelId, channel.QualityScore, channel.DetectedQuality);
        }
        else
        {
            channel.QualityScoreIsManual = false;
            var (detectedLabel, detectedScore) = M3uParserService.DetectChannelQuality(channel.Name);
            channel.DetectedQuality = detectedLabel;
            channel.QualityScore = detectedScore;
            _logger.LogInformation("[IPTV] Channel {ChannelId} quality override cleared; back to {Score} ({Label}) from the name",
                channelId, channel.QualityScore, channel.DetectedQuality);
        }

        await _db.SaveChangesAsync();

        return channel;
    }

    // ============================================================================
    // Channel-League Mappings
    // ============================================================================

    /// <summary>
    /// Map a channel to leagues
    /// </summary>
    public async Task<List<ChannelLeagueMapping>> MapChannelToLeaguesAsync(MapChannelToLeaguesRequest request)
    {
        var channel = await _db.IptvChannels.FindAsync(request.ChannelId);
        if (channel == null)
            throw new ArgumentException($"Channel {request.ChannelId} not found");

        var existingMappings = await _db.ChannelLeagueMappings
            .Where(m => m.ChannelId == request.ChannelId)
            .ToListAsync();

        // The form sends the preferred league every time it saves. Only a new
        // choice is the user's. A resave keeps an automatic pick automatic,
        // and a pick the user made stays the user's.
        var oldPreferredRow = request.PreferredLeagueId is int chosenLeagueId
            ? existingMappings.FirstOrDefault(m => m.LeagueId == chosenLeagueId)
            : null;
        var preferredSetByUser = oldPreferredRow == null
            || !oldPreferredRow.IsPreferred
            || oldPreferredRow.PreferredSetByUser;

        // Replace the rows for the leagues in the request.
        _db.ChannelLeagueMappings.RemoveRange(existingMappings
            .Where(m => request.LeagueIds.Contains(m.LeagueId)));

        // The form lists mapped leagues only, so an exclusion is never in the
        // request. Keep it.
        var unticked = existingMappings
            .Where(m => !m.IsExcluded && !request.LeagueIds.Contains(m.LeagueId))
            .ToList();
        if (request.LoadedLeagueIds == null)
        {
            // An older client does not say what it showed. Delete the rows, as
            // before. An exclusion here could block a league the user never saw.
            _db.ChannelLeagueMappings.RemoveRange(unticked);
        }
        else
        {
            // An unticked league that the form showed becomes an exclusion, the
            // same as Unmap. A deleted row came back on the next sweep. A row
            // the auto-mapper added while the form was open was never shown,
            // so it stays as it is.
            foreach (var row in unticked.Where(m => request.LoadedLeagueIds.Contains(m.LeagueId)))
            {
                row.IsManual = true;
                row.IsPreferred = false;
                row.PreferredSetByUser = false;
                row.Confidence = 0;
                row.Priority = ChannelLeagueMapping.ExcludedPriority;
            }
        }

        // Add new mappings. IsManual makes the user's decision durable:
        // the auto-mapper drops non-manual rows it can't justify by score,
        // and a hand-picked channel usually has nothing in its name for the
        // scorer to justify - without the flag, the next auto-map run
        // silently deleted exactly the mappings the user just made.
        var newMappings = request.LeagueIds.Select(leagueId => new ChannelLeagueMapping
        {
            ChannelId = request.ChannelId,
            LeagueId = leagueId,
            IsPreferred = leagueId == request.PreferredLeagueId,
            PreferredSetByUser = leagueId == request.PreferredLeagueId && preferredSetByUser,
            IsManual = true,
            Confidence = 100,
            Created = DateTime.UtcNow
        }).ToList();

        // A league has one preferred channel. The new choice replaces the old
        // one, the same as the league's preferred-channel setting.
        if (request.PreferredLeagueId is int preferredLeagueId && request.LeagueIds.Contains(preferredLeagueId))
        {
            var previous = await _db.ChannelLeagueMappings
                .Where(m => m.LeagueId == preferredLeagueId && m.IsPreferred && m.ChannelId != request.ChannelId)
                .ToListAsync();
            foreach (var mapping in previous)
            {
                mapping.IsPreferred = false;
                mapping.PreferredSetByUser = false;
            }
        }

        _db.ChannelLeagueMappings.AddRange(newMappings);
        await _db.SaveChangesAsync();

        _logger.LogInformation("[IPTV] Mapped channel {ChannelId} to {Count} leagues",
            request.ChannelId, newMappings.Count);

        return newMappings;
    }

    /// <summary>
    /// Get channels mapped to a league
    /// </summary>
    public async Task<List<IptvChannel>> GetChannelsForLeagueAsync(int leagueId)
    {
        return await _db.ChannelLeagueMappings
            .Where(m => m.LeagueId == leagueId && m.Priority >= 0)
            .Include(m => m.Channel)
            .OrderByDescending(m => m.IsPreferred)
            .ThenBy(m => m.Priority)
            .Select(m => m.Channel!)
            .ToListAsync();
    }

    /// <summary>
    /// Get the channels excluded from a league, with their channel and source.
    /// </summary>
    public async Task<List<ChannelLeagueMapping>> GetLeagueExclusionsAsync(int leagueId)
    {
        return await _db.ChannelLeagueMappings
            .AsNoTracking()
            .Where(m => m.LeagueId == leagueId && m.Priority < 0)
            .Include(m => m.Channel)
            .ThenInclude(c => c!.Source)
            .OrderBy(m => m.Channel!.Name)
            .ToListAsync();
    }

    /// <summary>
    /// Remove the exclusion of a channel from a league. Returns false when
    /// the pair has no exclusion.
    /// </summary>
    public async Task<bool> RemoveLeagueExclusionAsync(int leagueId, int channelId)
    {
        var exclusion = await _db.ChannelLeagueMappings
            .FirstOrDefaultAsync(m => m.LeagueId == leagueId && m.ChannelId == channelId && m.Priority < 0);
        if (exclusion == null)
            return false;

        // Delete the row. Do not turn it back into a mapping. The channel is
        // then unmapped, and the auto-mapper can map it again on evidence.
        _db.ChannelLeagueMappings.Remove(exclusion);
        await _db.SaveChangesAsync();
        return true;
    }

    /// <summary>
    /// Get the preferred channel for a league
    /// </summary>
    public async Task<IptvChannel?> GetPreferredChannelForLeagueAsync(int leagueId, IReadOnlySet<int>? excluded = null)
    {
        var mappings = await _db.ChannelLeagueMappings
            .Where(m => m.LeagueId == leagueId && m.Priority >= 0)
            .Include(m => m.Channel)
            .ThenInclude(c => c!.Source)
            .ToListAsync();

        // An excluded channel, such as a slot named for another match, is
        // passed over, so the next mapping gets its turn.
        return mappings
            .Where(m => m.Channel != null && m.Channel.IsEnabled && m.Channel.Source?.IsActive == true)
            .Where(m => excluded?.Contains(m.ChannelId) != true)
            .OrderByDescending(m => ChannelHealth.Rank(m.Channel!.Status))
            .ThenByDescending(m => m.IsPreferred)
            .ThenByDescending(m => m.Priority)
            .FirstOrDefault()?.Channel;
    }

    /// <summary>
    /// Get the preferred channel for an event. This is the first channel of
    /// the event's ranked team list, else the league preference. The team list
    /// holds the home team's channels by rank, then the away team's, with
    /// dead channels last. Home comes first because regional channels follow
    /// the hosting market's broadcast.
    /// </summary>
    public async Task<IptvChannel?> GetPreferredChannelForEventAsync(int? homeTeamId, int? awayTeamId, int? leagueId)
    {
        var teamChannels = await GetOrderedTeamChannelsForEventAsync(homeTeamId, awayTeamId);
        if (teamChannels.Count > 0)
        {
            return teamChannels[0];
        }

        return leagueId.HasValue
            ? await GetPreferredChannelForLeagueAsync(leagueId.Value)
            : null;
    }

    /// <summary>
    /// The usable team channels for an event in rank order. See
    /// TeamChannelSelection.GetOrderedTeamChannelsAsync.
    /// </summary>
    public Task<List<IptvChannel>> GetOrderedTeamChannelsForEventAsync(int? homeTeamId, int? awayTeamId) =>
        TeamChannelSelection.GetOrderedTeamChannelsAsync(_db, homeTeamId, awayTeamId);

    /// <summary>
    /// Get a single channel by ID
    /// </summary>
    public async Task<IptvChannel?> GetChannelByIdAsync(int channelId)
    {
        return await _db.IptvChannels
            .Include(c => c.Source)
            .Include(c => c.LeagueMappings)
            .FirstOrDefaultAsync(c => c.Id == channelId);
    }

    /// <summary>
    /// Get all channels across all sources with optional filtering
    /// </summary>
    public async Task<List<IptvChannel>> GetAllChannelsAsync(
        bool? sportsOnly = null,
        bool? enabledOnly = null,
        bool? favoritesOnly = null,
        string? search = null,
        List<string>? countries = null,
        List<string>? groups = null,
        bool? hasEpgOnly = null,
        bool? attentionOnly = null,
        int? limit = null,
        int offset = 0)
    {
        var query = _db.IptvChannels
            .Include(c => c.Source)
            .Include(c => c.LeagueMappings)
            .Where(c => c.Source != null && c.Source.IsActive);

        if (sportsOnly == true)
        {
            query = query.Where(c => c.IsSportsChannel);
        }

        if (enabledOnly == true)
        {
            query = query.Where(c => c.IsEnabled);
        }

        if (favoritesOnly == true)
        {
            query = query.Where(c => c.IsFavorite);
        }

        if (attentionOnly == true)
        {
            query = query.Where(c =>
                !c.IsEnabled ||
                c.Status == IptvChannelStatus.Offline ||
                c.Status == IptvChannelStatus.Error ||
                (c.IsSportsChannel &&
                 ((c.TvgId == null || c.TvgId.Trim() == "") || !c.LeagueMappings.Any())));
        }

        if (!string.IsNullOrEmpty(search))
        {
            var searchLower = search.ToLower();
            query = query.Where(c =>
                c.Name.ToLower().Contains(searchLower) ||
                (c.Group != null && c.Group.ToLower().Contains(searchLower)));
        }

        // Filter by countries if specified
        if (countries != null && countries.Count > 0)
        {
            query = query.Where(c => c.Country != null && countries.Contains(c.Country));
        }

        // Filter by groups if specified
        if (groups != null && groups.Count > 0)
        {
            query = query.Where(c => c.Group != null && groups.Contains(c.Group));
        }

        // If hasEpgOnly filter is set, only include channels that have a TvgId mapped to EPG data
        if (hasEpgOnly == true)
        {
            // Get all channel IDs that have EPG data (programs in the next 24 hours)
            var now = DateTime.UtcNow;
            var endTime = now.AddHours(24);
            var channelIdsWithEpg = await _db.EpgPrograms
                .Where(p => p.StartTime < endTime && p.EndTime > now)
                .Select(p => p.ChannelId)
                .Distinct()
                .ToListAsync();

            query = query.Where(c => !string.IsNullOrEmpty(c.TvgId) && channelIdsWithEpg.Contains(c.TvgId));
        }

        query = query
            .OrderBy(c => c.Source!.Name)
            .ThenBy(c => c.ChannelNumber)
            .ThenBy(c => c.Name)
            .Skip(offset);

        if (limit.HasValue)
        {
            query = query.Take(limit.Value);
        }

        return await query.ToListAsync();
    }

    public Task<int> GetAttentionChannelCountAsync()
    {
        return _db.IptvChannels.CountAsync(c =>
            c.Source != null && c.Source.IsActive &&
            (!c.IsEnabled ||
             c.Status == IptvChannelStatus.Offline ||
             c.Status == IptvChannelStatus.Error ||
             (c.IsSportsChannel &&
              ((c.TvgId == null || c.TvgId.Trim() == "") || !c.LeagueMappings.Any()))));
    }

    /// <summary>
    /// Bulk enable/disable channels
    /// </summary>
    public async Task<int> BulkSetChannelsEnabledAsync(List<int> channelIds, bool enabled)
    {
        var channels = await _db.IptvChannels
            .Where(c => channelIds.Contains(c.Id))
            .ToListAsync();

        // Only the rows that flip count: an id a sync already kept does
        // not need the guide re-synced.
        var newlyEnabledGuideIds = enabled
            ? channels.Where(c => !c.IsEnabled).Select(c => c.TvgId).ToList()
            : new List<string?>();

        foreach (var channel in channels)
        {
            channel.IsEnabled = enabled;
        }

        await _db.SaveChangesAsync();

        _logger.LogInformation("[IPTV] Bulk {Action} {Count} channels",
            enabled ? "enabled" : "disabled", channels.Count);

        QueueGuideSync(newlyEnabledGuideIds);

        return channels.Count;
    }

    /// <summary>
    /// Bulk test channels for connectivity
    /// </summary>
    public async Task<Dictionary<int, (bool Success, string? Error)>> BulkTestChannelsAsync(List<int> channelIds)
    {
        var results = new Dictionary<int, (bool Success, string? Error)>();

        foreach (var channelId in channelIds)
        {
            var result = await TestChannelAsync(channelId);
            results[channelId] = result;
        }

        return results;
    }

    /// <summary>
    /// Get league mappings for a channel
    /// </summary>
    public async Task<List<ChannelLeagueMapping>> GetChannelMappingsAsync(int channelId)
    {
        return await _db.ChannelLeagueMappings
            .Where(m => m.ChannelId == channelId && m.Priority >= 0)
            .Include(m => m.League)
            .ToListAsync();
    }

    /// <summary>
    /// Update channel sport detection flag
    /// </summary>
    public async Task<IptvChannel?> SetChannelSportsStatusAsync(int channelId, bool isSportsChannel)
    {
        var channel = await _db.IptvChannels.FindAsync(channelId);
        if (channel == null)
            return null;

        channel.IsSportsChannel = isSportsChannel;
        await _db.SaveChangesAsync();

        return channel;
    }

    /// <summary>
    /// Set channel favorite status
    /// </summary>
    public async Task<IptvChannel?> SetChannelFavoriteStatusAsync(int channelId, bool isFavorite)
    {
        var channel = await _db.IptvChannels.FindAsync(channelId);
        if (channel == null)
            return null;

        channel.IsFavorite = isFavorite;
        await _db.SaveChangesAsync();

        _logger.LogInformation("[IPTV] Channel {ChannelId} favorite status set to {IsFavorite}", channelId, isFavorite);
        return channel;
    }

    /// <summary>
    /// Set channel hidden status
    /// </summary>
    public async Task<IptvChannel?> SetChannelHiddenStatusAsync(int channelId, bool isHidden)
    {
        var channel = await _db.IptvChannels.FindAsync(channelId);
        if (channel == null)
            return null;

        channel.IsHidden = isHidden;
        await _db.SaveChangesAsync();

        _logger.LogInformation("[IPTV] Channel {ChannelId} hidden status set to {IsHidden}", channelId, isHidden);
        return channel;
    }

    /// <summary>
    /// Bulk set channels as favorites
    /// </summary>
    public async Task<int> BulkSetChannelsFavoriteAsync(List<int> channelIds, bool isFavorite)
    {
        var channels = await _db.IptvChannels
            .Where(c => channelIds.Contains(c.Id))
            .ToListAsync();

        foreach (var channel in channels)
        {
            channel.IsFavorite = isFavorite;
        }

        await _db.SaveChangesAsync();

        _logger.LogInformation("[IPTV] Bulk {Action} {Count} channels as favorites",
            isFavorite ? "added" : "removed", channels.Count);

        return channels.Count;
    }

    /// <summary>
    /// Bulk set channels as hidden
    /// </summary>
    public async Task<int> BulkSetChannelsHiddenAsync(List<int> channelIds, bool isHidden)
    {
        var channels = await _db.IptvChannels
            .Where(c => channelIds.Contains(c.Id))
            .ToListAsync();

        foreach (var channel in channels)
        {
            channel.IsHidden = isHidden;
        }

        await _db.SaveChangesAsync();

        _logger.LogInformation("[IPTV] Bulk {Action} {Count} channels",
            isHidden ? "hid" : "unhid", channels.Count);

        return channels.Count;
    }

    /// <summary>
    /// Hide all non-sports channels
    /// Uses the existing IsSportsChannel detection
    /// </summary>
    public async Task<int> HideNonSportsChannelsAsync()
    {
        var nonSportsChannels = await _db.IptvChannels
            .Where(c => !c.IsSportsChannel && !c.IsHidden)
            .ToListAsync();

        foreach (var channel in nonSportsChannels)
        {
            channel.IsHidden = true;
        }

        await _db.SaveChangesAsync();

        _logger.LogInformation("[IPTV] Hid {Count} non-sports channels", nonSportsChannels.Count);

        return nonSportsChannels.Count;
    }

    /// <summary>
    /// Unhide all channels
    /// </summary>
    public async Task<int> UnhideAllChannelsAsync()
    {
        var hiddenChannels = await _db.IptvChannels
            .Where(c => c.IsHidden)
            .ToListAsync();

        foreach (var channel in hiddenChannels)
        {
            channel.IsHidden = false;
        }

        await _db.SaveChangesAsync();

        _logger.LogInformation("[IPTV] Unhid {Count} channels", hiddenChannels.Count);

        return hiddenChannels.Count;
    }

    /// <summary>
    /// Get all leagues with their channel mappings
    /// </summary>
    public async Task<List<(int LeagueId, string LeagueName, int ChannelCount)>> GetLeaguesWithChannelCountsAsync()
    {
        var mappings = await _db.ChannelLeagueMappings
            .Where(m => m.Priority >= 0)
            .Include(m => m.League)
            .GroupBy(m => new { m.LeagueId, m.League!.Name })
            .Select(g => new { g.Key.LeagueId, g.Key.Name, Count = g.Count() })
            .ToListAsync();

        return mappings.Select(m => (m.LeagueId, m.Name, m.Count)).ToList();
    }

    // ============================================================================
    // Source Testing
    // ============================================================================

    /// <summary>
    /// Test connection to an IPTV source
    /// </summary>
    public async Task<(bool Success, string? Error, int? ChannelCount)> TestSourceAsync(
        IptvSourceType type,
        string url,
        string? username,
        string? password,
        string? userAgent)
    {
        try
        {
            if (type == IptvSourceType.M3U)
            {
                var count = await _m3uParser.GetChannelCountAsync(url, userAgent);
                if (count > 0)
                {
                    return (true, null, count);
                }
                return (false, "No channels found in playlist", 0);
            }
            else if (type == IptvSourceType.Xtream)
            {
                if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
                    return (false, "Username and password required for Xtream", null);

                var (success, error, maxConn) = await _xtreamClient.TestConnectionAsync(url, username, password);
                return (success, error, maxConn);
            }

            return (false, $"Unknown source type: {type}", null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    // ============================================================================
    // Automatic Channel Testing
    // ============================================================================

    /// <summary>
    /// Test all channels for a source asynchronously with concurrency control.
    /// Used after syncing to determine channel status.
    /// </summary>
    public async Task<ChannelTestResult> TestAllChannelsForSourceAsync(
        int sourceId,
        int maxConcurrency = 10,
        CancellationToken cancellationToken = default)
    {
        var channels = await _db.IptvChannels
            .Where(c => c.SourceId == sourceId && c.IsEnabled)
            .ToListAsync(cancellationToken);

        if (channels.Count == 0)
        {
            return new ChannelTestResult { TotalTested = 0, Online = 0, Offline = 0, Errors = 0 };
        }

        _logger.LogInformation("[IPTV] Starting automatic channel testing for source {SourceId}: {Count} channels",
            sourceId, channels.Count);

        var result = new ChannelTestResult();
        var semaphore = new SemaphoreSlim(maxConcurrency);
        var tasks = new List<Task>();

        foreach (var channel in channels)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            tasks.Add(Task.Run(async () =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    var (success, _) = await TestChannelAsync(channel.Id);
                    Interlocked.Increment(ref result.TotalTested);

                    if (success)
                        Interlocked.Increment(ref result.Online);
                    else
                        Interlocked.Increment(ref result.Offline);
                }
                catch
                {
                    Interlocked.Increment(ref result.Errors);
                }
                finally
                {
                    semaphore.Release();
                }
            }, cancellationToken));
        }

        await Task.WhenAll(tasks);

        _logger.LogInformation("[IPTV] Channel testing complete for source {SourceId}: {Online} online, {Offline} offline, {Errors} errors",
            sourceId, result.Online, result.Offline, result.Errors);

        return result;
    }

    /// <summary>
    /// Test a sample of channels (for quick validation without testing all).
    /// Tests up to sampleSize channels, prioritizing sports channels.
    /// </summary>
    public async Task<ChannelTestResult> TestChannelSampleAsync(
        int sourceId,
        int sampleSize = 20,
        CancellationToken cancellationToken = default)
    {
        // Get a sample of channels, prioritizing sports channels
        var channels = await _db.IptvChannels
            .Where(c => c.SourceId == sourceId && c.IsEnabled)
            .OrderByDescending(c => c.IsSportsChannel)
            .ThenBy(c => c.ChannelNumber)
            .Take(sampleSize)
            .ToListAsync(cancellationToken);

        if (channels.Count == 0)
        {
            return new ChannelTestResult { TotalTested = 0, Online = 0, Offline = 0, Errors = 0 };
        }

        _logger.LogInformation("[IPTV] Testing sample of {Count} channels for source {SourceId}",
            channels.Count, sourceId);

        var result = new ChannelTestResult();

        foreach (var channel in channels)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            try
            {
                var (success, _) = await TestChannelAsync(channel.Id);
                result.TotalTested++;

                if (success)
                    result.Online++;
                else
                    result.Offline++;
            }
            catch
            {
                result.Errors++;
            }
        }

        _logger.LogInformation("[IPTV] Sample testing complete: {Online} online, {Offline} offline out of {Total}",
            result.Online, result.Offline, result.TotalTested);

        return result;
    }
}

/// <summary>
/// Channel statistics for a source
/// </summary>
public class ChannelStats
{
    public int TotalCount { get; set; }
    public int SportsCount { get; set; }
    public int OnlineCount { get; set; }
    public int OfflineCount { get; set; }
    public int UnknownCount { get; set; }
    public int EnabledCount { get; set; }
    public int GroupCount { get; set; }
}

/// <summary>
/// Result of automatic channel testing
/// </summary>
public class ChannelTestResult
{
    public int TotalTested;
    public int Online;
    public int Offline;
    public int Errors;
}

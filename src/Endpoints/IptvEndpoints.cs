using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Data;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;
using Sportarr.Api.Models.Requests;
using Sportarr.Api.Services;
using System.Text.Json;
using Sportarr.Api.Validators;

namespace Sportarr.Api.Endpoints;

public static class IptvEndpoints
{
    private const int MaxStreamRedirects = 10;

    private static bool IsRedirectStatusCode(int statusCode) =>
        statusCode is 301 or 302 or 303 or 307 or 308;

    internal static int GetProxyResponseStatusCode(int upstreamStatusCode) =>
        IsRedirectStatusCode(upstreamStatusCode)
            ? StatusCodes.Status502BadGateway
            : upstreamStatusCode;

    internal static bool IsHlsResponse(string? mediaType, Uri initialUri, Uri effectiveUri)
    {
        var hasHlsMediaType = mediaType is not null &&
            (mediaType.Equals("application/vnd.apple.mpegurl", StringComparison.OrdinalIgnoreCase) ||
             mediaType.Equals("application/x-mpegurl", StringComparison.OrdinalIgnoreCase) ||
             mediaType.Equals("audio/mpegurl", StringComparison.OrdinalIgnoreCase) ||
             mediaType.Equals("audio/x-mpegurl", StringComparison.OrdinalIgnoreCase));
        if (hasHlsMediaType)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(mediaType) &&
            !mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return initialUri.ToString().Contains("m3u8", StringComparison.OrdinalIgnoreCase) ||
               effectiveUri.ToString().Contains("m3u8", StringComparison.OrdinalIgnoreCase);
    }

    internal static Task<HttpResponseMessage> SendStreamRequestAsync(
        HttpClient httpClient,
        Uri initialUri,
        CancellationToken cancellationToken) =>
        SendStreamRequestAsync(
            httpClient,
            HttpMethod.Get,
            initialUri,
            "VLC/3.0.18 LibVLC/3.0.18",
            cancellationToken);

    internal static async Task<HttpResponseMessage> SendStreamRequestAsync(
        HttpClient httpClient,
        HttpMethod method,
        Uri initialUri,
        string userAgent,
        CancellationToken cancellationToken,
        Action<HttpRequestMessage>? configureRequest = null)
    {
        var currentUri = initialUri;

        for (var redirectCount = 0; redirectCount <= MaxStreamRedirects; redirectCount++)
        {
            using var request = new HttpRequestMessage(method, currentUri);
            request.Headers.Add("User-Agent", userAgent);
            request.Headers.Add("Accept", "*/*");
            configureRequest?.Invoke(request);

            var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            response.RequestMessage ??= request;

            var statusCode = (int)response.StatusCode;
            var location = response.Headers.Location;
            if (!IsRedirectStatusCode(statusCode) || location == null)
            {
                return response;
            }

            if (redirectCount == MaxStreamRedirects)
            {
                return response;
            }

            var redirectUri = location.IsAbsoluteUri
                ? location
                : new Uri(currentUri, location);

            // Do not follow non-HTTP redirects. Returning the response lets
            // the caller turn it into a controlled 502 instead of allowing a
            // browser-facing proxy to become a file/data URI fetcher.
            if (redirectUri.Scheme != Uri.UriSchemeHttp &&
                redirectUri.Scheme != Uri.UriSchemeHttps)
            {
                return response;
            }

            response.Dispose();
            currentUri = redirectUri;
        }

        throw new InvalidOperationException("Stream redirect loop exceeded the configured limit.");
    }

    /// <summary>
    /// Ceiling on an HLS playlist. A real one is a few kilobytes.
    /// </summary>
    internal const long MaxHlsPlaylistBytes = 8L * 1024 * 1024;

    /// <summary>
    /// Reads and rewrites an upstream HLS playlist. A playlist over the
    /// ceiling, or one that stalls, gives an HttpRequestException, so the
    /// caller answers 502 as for other upstream failures.
    /// </summary>
    internal static async Task<string> ReadAndRewriteHlsPlaylistAsync(
        HttpResponseMessage response,
        Uri fallbackUri,
        int? channelId,
        HlsProxyTokenStore tokens,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        string playlistContent;
        try
        {
            playlistContent = await BoundedHttpContent.ReadAsStringAsync(
                response.Content, "The HLS playlist", MaxHlsPlaylistBytes, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            throw new HttpRequestException(ex.Message, ex);
        }

        var baseUri = response.RequestMessage?.RequestUri ?? fallbackUri;
        return HlsRewriter.RewritePlaylist(playlistContent, baseUri, tokens, logger, channelId);
    }

    /// <summary>
    /// Finds the upstream URL for a proxy token. An unknown or expired token
    /// gives 404. A retry with the same token also gives 404. The built-in
    /// player loads the channel playlist again to get new tokens. An external
    /// player must open the channel again.
    /// </summary>
    internal static IResult? ResolveProxyToken(HlsProxyTokenStore tokens, string? token, out string url)
    {
        if (string.IsNullOrEmpty(token))
        {
            url = string.Empty;
            return Results.BadRequest(new { error = "Stream token is missing" });
        }

        return tokens.TryResolve(token, out url)
            ? null
            : Results.NotFound(new { error = "Stream token is unknown or expired" });
    }

    public static IEndpointRouteBuilder MapIptvEndpoints(this IEndpointRouteBuilder app)
    {
// IPTV/DVR API Endpoints
// ============================================================================

// Get all IPTV sources
app.MapGet("/api/iptv/sources", async (IptvSourceService iptvService) =>
{
    var sources = await iptvService.GetAllSourcesAsync();
    return Results.Ok(sources.Select(IptvSourceResponse.FromEntity));
});

// Get IPTV source by ID
app.MapGet("/api/iptv/sources/{id:int}", async (int id, IptvSourceService iptvService) =>
{
    var source = await iptvService.GetSourceByIdAsync(id);
    if (source == null)
        return Results.NotFound();

    return Results.Ok(IptvSourceResponse.FromEntity(source));
});

// Add new IPTV source
app.MapPost("/api/iptv/sources", async (AddIptvSourceRequest request, IptvSourceService iptvService, ILogger<Program> logger) =>
{
    try
    {
        logger.LogInformation("[IPTV] Adding new source: {Name} ({Type})", request.Name, request.Type);
        var source = await iptvService.AddSourceAsync(request);
        return Results.Created($"/api/iptv/sources/{source.Id}", IptvSourceResponse.FromEntity(source));
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[IPTV] Failed to add source: {Name}", request.Name);
        return Results.BadRequest(new { error = ex.Message });
    }
}).WithRequestValidation<AddIptvSourceRequest>();

// Update IPTV source
app.MapPut("/api/iptv/sources/{id:int}", async (int id, AddIptvSourceRequest request, IptvSourceService iptvService) =>
{
    var source = await iptvService.UpdateSourceAsync(id, request);
    if (source == null)
        return Results.NotFound();

    return Results.Ok(IptvSourceResponse.FromEntity(source));
}).WithRequestValidation<AddIptvSourceRequest>();

// Delete IPTV source
app.MapDelete("/api/iptv/sources/{id:int}", async (int id, IptvSourceService iptvService) =>
{
    var deleted = await iptvService.DeleteSourceAsync(id);
    if (!deleted)
        return Results.NotFound();

    return Results.NoContent();
});

// Bulk-delete IPTV sources in one request (e.g. clearing accidental duplicates)
app.MapPost("/api/iptv/sources/bulk-delete", async (BulkDeleteSourcesRequest request, IptvSourceService iptvService) =>
{
    var count = await iptvService.DeleteSourcesAsync(request.Ids ?? new List<int>());
    return Results.Ok(new { deleted = count });
});

// Toggle IPTV source active status
app.MapPost("/api/iptv/sources/{id:int}/toggle", async (int id, IptvSourceService iptvService) =>
{
    var source = await iptvService.ToggleSourceActiveAsync(id);
    if (source == null)
        return Results.NotFound();

    return Results.Ok(IptvSourceResponse.FromEntity(source));
});

// Sync channels for an IPTV source
// Set testChannels=true to automatically test channel connectivity after sync
app.MapPost("/api/iptv/sources/{id:int}/sync", async (int id, IptvSourceService iptvService, ILogger<Program> logger, bool testChannels = false) =>
{
    try
    {
        logger.LogInformation("[IPTV] Syncing channels for source: {Id}", id);
        var count = await iptvService.SyncChannelsAsync(id);

        // Optionally test channels after sync (runs a sample test to get quick status)
        ChannelTestResult? testResult = null;
        if (testChannels)
        {
            logger.LogInformation("[IPTV] Running automatic channel test for source {Id}", id);
            // Test a sample of channels first for quick feedback
            testResult = await iptvService.TestChannelSampleAsync(id, 20);
        }

        return Results.Ok(new
        {
            channelCount = count,
            message = $"Synced {count} channels",
            testResult = testResult != null ? new
            {
                tested = testResult.TotalTested,
                online = testResult.Online,
                offline = testResult.Offline,
                errors = testResult.Errors
            } : null
        });
    }
    catch (ArgumentException)
    {
        return Results.NotFound();
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[IPTV] Failed to sync channels for source: {Id}", id);
        return Results.BadRequest(new { error = ex.Message });
    }
});

// One-button pipeline: sync every active IPTV source's channels, refresh all
// EPG sources, then re-run both auto-mappers so newly arrived channels come
// out the other end fully wired (league mapping + guide data). The per-step
// endpoints above/below remain for troubleshooting individual stages.
app.MapPost("/api/iptv/sync-now", async (
    SportarrDbContext db,
    IptvSourceService iptvService,
    EpgService epgService,
    ChannelAutoMappingService autoMappingService,
    ILogger<Program> logger) =>
{
    logger.LogInformation("[IPTV] Sync Now: starting full pipeline (sources -> EPG -> mapping)");

    var sources = await db.IptvSources
        .Where(s => s.IsActive)
        .Select(s => new { s.Id, s.Name })
        .ToListAsync();

    var channelCount = 0;
    var sourcesSynced = 0;
    var sourceErrors = new List<object>();
    foreach (var source in sources)
    {
        try
        {
            channelCount += await iptvService.SyncChannelsAsync(source.Id);
            sourcesSynced++;
        }
        catch (Exception ex)
        {
            // One dead provider must not abort the whole pipeline - record it
            // and keep going so the remaining sources still refresh.
            logger.LogWarning(ex, "[IPTV] Sync Now: source {Name} failed to sync", source.Name);
            sourceErrors.Add(new { source.Id, source.Name, error = ex.Message });
        }
    }

    var epgResults = await epgService.SyncAllSourcesAsync();
    var programCount = epgResults.Where(r => r.Success).Sum(r => r.ProgramCount);
    var epgErrors = epgResults
        .Where(r => !r.Success)
        .Select(r => new { id = r.SourceId, name = r.SourceName, error = r.Error })
        .ToList();

    var leagueMapping = await autoMappingService.AutoMapAllChannelsAsync();
    var mappedGuideIds = new HashSet<string>(StringComparer.Ordinal);
    var epgMappedCount = await epgService.AutoMapChannelsAsync(null, mappedGuideIds);

    // A guide sync that ran before these mappings dropped the new ids'
    // programmes. The sources listing them re-sync in the background.
    _ = epgService.QueueSyncForGuideIdsAsync(mappedGuideIds);

    logger.LogInformation(
        "[IPTV] Sync Now complete: {Sources}/{Total} sources, {Channels} channels, {Programs} programs, {LeagueMappings} league mappings, {EpgMappings} EPG mappings",
        sourcesSynced, sources.Count, channelCount, programCount, leagueMapping.MappingsCreated, epgMappedCount);

    return Results.Ok(new
    {
        sourcesSynced,
        sourcesTotal = sources.Count,
        channelCount,
        epgSourcesSynced = epgResults.Count(r => r.Success),
        programCount,
        leagueMappingsCreated = leagueMapping.MappingsCreated,
        epgChannelsMapped = epgMappedCount,
        sourceErrors,
        epgErrors
    });
});

// Test all channels for an IPTV source
// This can be run after sync to determine channel status
app.MapPost("/api/iptv/sources/{id:int}/test-all", async (int id, IptvSourceService iptvService, ILogger<Program> logger) =>
{
    try
    {
        logger.LogInformation("[IPTV] Testing all channels for source: {Id}", id);
        var result = await iptvService.TestAllChannelsForSourceAsync(id, maxConcurrency: 10);
        return Results.Ok(new
        {
            tested = result.TotalTested,
            online = result.Online,
            offline = result.Offline,
            errors = result.Errors,
            message = $"Tested {result.TotalTested} channels: {result.Online} online, {result.Offline} offline"
        });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[IPTV] Failed to test channels for source: {Id}", id);
        return Results.BadRequest(new { error = ex.Message });
    }
});

// Test IPTV source connection (without saving)
app.MapPost("/api/iptv/sources/test", async (AddIptvSourceRequest request, IptvSourceService iptvService, SportarrDbContext db, ILogger<Program> logger) =>
{
    try
    {
        logger.LogInformation("[IPTV] Testing source: {Name} ({Type})", request.Name, request.Type);

        // Testing an existing source without retyping its password used to
        // send whatever the form was showing in place of it and report the
        // credentials as bad. Fall back to the stored one.
        var password = request.Password;
        if (string.IsNullOrEmpty(password) && request.SourceId is > 0)
        {
            password = await db.IptvSources
                .Where(s => s.Id == request.SourceId.Value)
                .Select(s => s.Password)
                .FirstOrDefaultAsync();
        }

        var (success, error, channelCount) = await iptvService.TestSourceAsync(
            request.Type, request.Url, request.Username, password, request.UserAgent);

        if (success)
        {
            return Results.Ok(new { success = true, channelCount, message = "Connection successful" });
        }

        return Results.BadRequest(new { success = false, error, message = $"Connection failed: {error}" });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[IPTV] Test failed: {Message}", ex.Message);
        return Results.BadRequest(new { success = false, error = ex.Message });
    }
});

// Get channels for a source
app.MapGet("/api/iptv/sources/{sourceId:int}/channels", async (
    int sourceId,
    IptvSourceService iptvService,
    bool? sportsOnly,
    string? group,
    string? search,
    int? limit,
    int offset = 0) =>
{
    var channels = await iptvService.GetChannelsAsync(sourceId, sportsOnly, group, search, limit, offset);
    return Results.Ok(channels.Select(IptvChannelResponse.FromEntity));
});

// Get channel groups for a source
app.MapGet("/api/iptv/sources/{sourceId:int}/groups", async (int sourceId, IptvSourceService iptvService) =>
{
    var groups = await iptvService.GetChannelGroupsAsync(sourceId);
    return Results.Ok(groups);
});

// Get channel statistics for a source
app.MapGet("/api/iptv/sources/{sourceId:int}/stats", async (int sourceId, IptvSourceService iptvService) =>
{
    var stats = await iptvService.GetChannelStatsAsync(sourceId);
    return Results.Ok(stats);
});

// Test a channel's stream
app.MapPost("/api/iptv/channels/{channelId:int}/test", async (int channelId, IptvSourceService iptvService, ILogger<Program> logger) =>
{
    logger.LogDebug("[IPTV] Testing channel: {ChannelId}", channelId);
    var (success, error) = await iptvService.TestChannelAsync(channelId);

    if (success)
    {
        return Results.Ok(new { success = true, message = "Channel is online" });
    }

    return Results.Ok(new { success = false, error, message = $"Channel test failed: {error}" });
});

// Toggle channel enabled status
app.MapPost("/api/iptv/channels/{channelId:int}/toggle", async (int channelId, IptvSourceService iptvService) =>
{
    var channel = await iptvService.ToggleChannelEnabledAsync(channelId);
    if (channel == null)
        return Results.NotFound();

    return Results.Ok(IptvChannelResponse.FromEntity(channel));
});

// Set or clear a channel's quality override. A hand-set value survives
// playlist syncs; a null score clears it and restores name detection.
app.MapPost("/api/iptv/channels/{channelId:int}/quality", async (
    int channelId, SetChannelQualityRequest request, IptvSourceService iptvService) =>
{
    var channel = await iptvService.SetChannelQualityAsync(channelId, request.Score, request.Label);
    if (channel == null)
        return Results.NotFound();

    return Results.Ok(IptvChannelResponse.FromEntity(channel));
}).WithRequestValidation<SetChannelQualityRequest>();

// Map channel to leagues
app.MapPost("/api/iptv/channels/map", async (MapChannelToLeaguesRequest request, IptvSourceService iptvService, ILogger<Program> logger) =>
{
    try
    {
        logger.LogInformation("[IPTV] Mapping channel {ChannelId} to {Count} leagues", request.ChannelId, request.LeagueIds.Count);
        var mappings = await iptvService.MapChannelToLeaguesAsync(request);
        return Results.Ok(new { success = true, mappingCount = mappings.Count });
    }
    catch (ArgumentException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
}).WithRequestValidation<MapChannelToLeaguesRequest>();

// Get channels for a league
app.MapGet("/api/iptv/leagues/{leagueId:int}/channels", async (int leagueId, IptvSourceService iptvService) =>
{
    var channels = await iptvService.GetChannelsForLeagueAsync(leagueId);
    return Results.Ok(channels.Select(IptvChannelResponse.FromEntity));
});

// Phase 4 — joined channel + mapping view scoped to one league. The
// existing /api/iptv/leagues/{lid}/channels returns channels but
// drops the per-channel mapping fields the coverage page's
// expand-row UI needs (confidence, manual lock, preferred, signals).
// Doing it as one query here avoids the N+1 round-trip the UI
// would otherwise need (channels list + N mapping fetches).
app.MapGet("/api/iptv/leagues/{leagueId:int}/mappings", async (int leagueId, SportarrDbContext db) =>
{
    var rows = await db.ChannelLeagueMappings
        .AsNoTracking()
        .Include(m => m.Channel)
        .ThenInclude(c => c!.Source)
        .Where(m => m.LeagueId == leagueId && m.Priority >= 0)
        .OrderByDescending(m => m.IsPreferred)
        .ThenByDescending(m => m.Confidence)
        .ThenByDescending(m => m.Priority)
        .ToListAsync();

    return Results.Ok(rows.Select(m => new
    {
        mappingId = m.Id,
        channelId = m.ChannelId,
        channelName = m.Channel?.Name,
        sourceName = m.Channel?.Source?.Name,
        country = m.Channel?.Country,
        language = m.Channel?.Language,
        detectedQuality = m.Channel?.DetectedQuality,
        qualityScore = m.Channel?.QualityScore ?? 0,
        detectedNetwork = m.Channel?.DetectedNetwork,
        tvgId = m.Channel?.TvgId,
        status = m.Channel?.Status.ToString(),
        isEnabled = m.Channel?.IsEnabled ?? false,
        // Mapping fields the UI needs to render badges + actions:
        m.IsPreferred,
        m.IsManual,
        m.Confidence,
        m.Priority,
        m.LastAutoMapped,
    }));
});

// The channels excluded from a league. Unmap keeps a row as an exclusion,
// and every other list hides it. This list lets the user see and undo it.
app.MapGet("/api/iptv/leagues/{leagueId:int}/exclusions", async (int leagueId, IptvSourceService iptvService) =>
{
    var rows = await iptvService.GetLeagueExclusionsAsync(leagueId);
    return Results.Ok(rows.Select(m => new
    {
        mappingId = m.Id,
        channelId = m.ChannelId,
        channelName = m.Channel?.Name,
        sourceName = m.Channel?.Source?.Name,
        country = m.Channel?.Country,
    }));
});

// Remove an exclusion. The channel becomes unmapped, not mapped.
app.MapDelete("/api/iptv/leagues/{leagueId:int}/exclusions/{channelId:int}", async (
    int leagueId, int channelId, IptvSourceService iptvService, ILogger<Program> logger) =>
{
    if (!await iptvService.RemoveLeagueExclusionAsync(leagueId, channelId))
        return Results.NotFound(new { error = "Exclusion not found" });
    logger.LogInformation("[IPTV] Removed exclusion channel={Channel} league={League}", channelId, leagueId);
    return Results.NoContent();
});

// Get all channels across all sources (for Channel Management page)
app.MapGet("/api/iptv/channels", async (
    IptvSourceService iptvService,
    bool? sportsOnly,
    bool? enabledOnly,
    bool? favoritesOnly,
    string? search,
    string? countries,
    string? groups,
    bool? hasEpgOnly,
    bool? attentionOnly,
    int? limit,
    int offset = 0) =>
{
    // Parse groups parameter (comma-separated list)
    List<string>? groupList = null;
    if (!string.IsNullOrEmpty(groups))
    {
        groupList = groups.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }
    // Parse countries parameter (comma-separated list)
    List<string>? countryList = null;
    if (!string.IsNullOrEmpty(countries))
    {
        countryList = countries.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }
    var channels = await iptvService.GetAllChannelsAsync(sportsOnly, enabledOnly, favoritesOnly, search, countryList, groupList, hasEpgOnly, attentionOnly, limit, offset);
    return Results.Ok(channels.Select(IptvChannelResponse.FromEntity));
});

app.MapGet("/api/iptv/channels/attention-count", async (IptvSourceService iptvService) =>
{
    return Results.Ok(new { count = await iptvService.GetAttentionChannelCountAsync() });
});

// Get a single channel by ID
app.MapGet("/api/iptv/channels/{channelId:int}", async (int channelId, IptvSourceService iptvService) =>
{
    var channel = await iptvService.GetChannelByIdAsync(channelId);
    if (channel == null)
        return Results.NotFound();
    return Results.Ok(IptvChannelResponse.FromEntity(channel));
});

// Get channel's league mappings
app.MapGet("/api/iptv/channels/{channelId:int}/mappings", async (int channelId, IptvSourceService iptvService) =>
{
    var mappings = await iptvService.GetChannelMappingsAsync(channelId);
    return Results.Ok(mappings.Select(m => new
    {
        m.Id,
        m.ChannelId,
        m.LeagueId,
        LeagueName = m.League?.Name,
        LeagueSport = m.League?.Sport,
        m.IsPreferred,
        m.Priority,
        // Phase 1 additions: surface confidence + manual flag + last-touch
        // timestamp so the UI can render "Auto · 82% · 3 hours ago" badges.
        m.Confidence,
        m.IsManual,
        m.LastAutoMapped,
    }));
});

// Phase 4 — explain a single mapping: return the JSON-decoded
// MappingSignals list so the admin UI can show "this channel was
// mapped to NBA because tvg-id contained 'nba', the channel name
// contained 'nba', and 47 / 124 EPG programs match the sport". Used
// by the "Why is this mapped?" tooltip on the channels settings page.
app.MapGet("/api/iptv/channels/{channelId:int}/mappings/{leagueId:int}/explain", async (
    int channelId, int leagueId, SportarrDbContext db) =>
{
    var mapping = await db.ChannelLeagueMappings
        .AsNoTracking()
        .Include(m => m.Channel)
        .Include(m => m.League)
        .FirstOrDefaultAsync(m => m.ChannelId == channelId && m.LeagueId == leagueId);
    if (mapping == null) return Results.NotFound(new { error = "Mapping not found" });

    object[] signals = Array.Empty<object>();
    if (!string.IsNullOrWhiteSpace(mapping.MappingSignals))
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(mapping.MappingSignals);
            signals = doc.RootElement.EnumerateArray()
                .Select(e => (object)new
                {
                    kind = e.TryGetProperty("Kind", out var k) ? k.GetString() : null,
                    score = e.TryGetProperty("Score", out var s) ? s.GetInt32() : 0,
                    detail = e.TryGetProperty("Detail", out var d) ? d.GetString() : null,
                })
                .ToArray();
        }
        catch (System.Text.Json.JsonException) { /* leave signals empty */ }
    }

    return Results.Ok(new
    {
        mapping.Id,
        channel = new { mapping.ChannelId, name = mapping.Channel?.Name, country = mapping.Channel?.Country, tvgId = mapping.Channel?.TvgId },
        league = new { mapping.LeagueId, name = mapping.League?.Name, sport = mapping.League?.Sport, country = mapping.League?.Country },
        mapping.Confidence,
        mapping.IsManual,
        mapping.IsPreferred,
        mapping.LastAutoMapped,
        mapping.Created,
        signals,
    });
});

// Phase 4 — toggle the IsManual flag on a mapping. Admin lock:
// when true, the auto-mapper will never overwrite or remove this
// row on future re-runs. Used by the channels settings page to let
// admins fix a wrong auto-mapping (e.g., a US ESPN channel mis-mapped
// to a Spanish La Liga league) and have the fix stick.
app.MapPost("/api/iptv/channels/{channelId:int}/mappings/{leagueId:int}/manual", async (
    int channelId, int leagueId, HttpRequest request, SportarrDbContext db, ILogger<Program> logger) =>
{
    using var reader = new StreamReader(request.Body);
    var json = await reader.ReadToEndAsync();
    var data = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);
    var isManual = data.TryGetProperty("isManual", out var prop) && prop.GetBoolean();

    return await SetMappingManualAsync(channelId, leagueId, isManual, db, logger);
});

// Phase 4 — DELETE a mapping. This is the "this channel is NOT for this
// league" override. Removing the row did not hold: the auto-mapper put it
// straight back on the next sweep whenever the evidence still crossed the
// confidence threshold, so the admin had to delete the same wrong mapping
// again and again. The row is kept as an exclusion instead. It is flagged
// manual so the mapper skips the pair, and pushed to a negative priority so
// every resolver and coverage count filters it out. Re-mapping the pair
// clears it.
app.MapDelete("/api/iptv/channels/{channelId:int}/mappings/{leagueId:int}", async (
    int channelId, int leagueId, SportarrDbContext db, ILogger<Program> logger) =>
{
    var mapping = await db.ChannelLeagueMappings
        .FirstOrDefaultAsync(m => m.ChannelId == channelId && m.LeagueId == leagueId);
    if (mapping == null) return Results.NotFound();
    mapping.IsManual = true;
    mapping.IsPreferred = false;
    mapping.PreferredSetByUser = false;
    mapping.Confidence = 0;
    mapping.Priority = ChannelLeagueMapping.ExcludedPriority;
    await db.SaveChangesAsync();
    logger.LogInformation("[IPTV] Admin excluded mapping channel={Channel} league={League}", channelId, leagueId);
    return Results.NoContent();
});

// Team-level channel preference: the DVR resolver checks these BEFORE
// the league preference, so one team's events can record from a
// regional channel while the rest of the league uses the national one.

// List a channel's team mappings with the channel's rank in each team's
// list (0 = first choice).
app.MapGet("/api/iptv/channels/{channelId:int}/team-mappings", async (
    int channelId, SportarrDbContext db) =>
{
    var teamIds = await db.ChannelTeamMappings
        .Where(m => m.ChannelId == channelId)
        .Select(m => m.TeamId)
        .ToListAsync();
    var rows = await db.ChannelTeamMappings
        .AsNoTracking()
        .Where(m => teamIds.Contains(m.TeamId))
        .Include(m => m.Team)
        .ToListAsync();
    var mappings = rows
        .GroupBy(m => m.TeamId)
        .SelectMany(g => TeamChannelSelection.RankOrder(g).Select((m, rank) => new { m, rank }))
        .Where(x => x.m.ChannelId == channelId)
        .OrderBy(x => x.m.Team != null ? x.m.Team.Name : null)
        .Select(x => new
        {
            x.m.Id,
            x.m.TeamId,
            teamName = x.m.Team?.Name,
            isPreferred = x.rank == 0,
            priority = x.rank
        })
        .ToList();
    return Results.Ok(mappings);
});

// List every team-channel mapping (team-centric view), in rank order
// within each team. Priority is the rank (0 = first choice).
app.MapGet("/api/iptv/team-mappings", async (SportarrDbContext db) =>
{
    var rows = await db.ChannelTeamMappings
        .AsNoTracking()
        .Include(m => m.Team)
        .Include(m => m.Channel)
        .ToListAsync();
    var mappings = rows
        .GroupBy(m => m.TeamId)
        .OrderBy(g => g.Key)
        .SelectMany(g => TeamChannelSelection.RankOrder(g).Select((m, rank) => new
        {
            m.Id,
            m.TeamId,
            teamName = m.Team?.Name,
            m.ChannelId,
            channelName = m.Channel?.Name,
            isPreferred = rank == 0,
            priority = rank
        }))
        .ToList();
    return Results.Ok(mappings);
});

// A team's ranked channel list. The DVR tries rank 0 first, and the rest
// become the backups in order.
app.MapGet("/api/iptv/teams/{teamId:int}/channel-mappings", async (int teamId, SportarrDbContext db) =>
{
    if (!await db.Teams.AnyAsync(t => t.Id == teamId))
        return Results.NotFound(new { error = "Team not found" });
    return Results.Ok(await TeamChannelRanking.GetAsync(db, teamId));
});

// Replace a team's ranked channel list with the given order.
app.MapPut("/api/iptv/teams/{teamId:int}/channel-mappings", (
    int teamId, TeamChannelMappingsRequest? request, SportarrDbContext db, ILogger<Program> logger) =>
    ReplaceTeamChannelsAsync(teamId, request, db, logger));

// Add a channel to the end of a team's ranked list. The first channel a
// team gets is its preferred channel. A channel already in the list keeps
// its rank.
app.MapPost("/api/iptv/channels/{channelId:int}/team-mappings/{teamId:int}", async (
    int channelId, int teamId, SportarrDbContext db, ILogger<Program> logger) =>
{
    var channel = await db.IptvChannels.FindAsync(channelId);
    if (channel == null) return Results.NotFound(new { error = "Channel not found" });
    var team = await db.Teams.FindAsync(teamId);
    if (team == null) return Results.NotFound(new { error = "Team not found" });

    var mapping = await TeamChannelRanking.AppendAsync(db, teamId, channelId);

    logger.LogInformation("[IPTV] Channel '{Channel}' is in the DVR channel list of team '{Team}'",
        channel.Name, team.Name);
    // Report the rank the same way as the GET endpoints.
    var entry = (await TeamChannelRanking.GetAsync(db, teamId)).First(e => e.ChannelId == channelId);
    return Results.Ok(new { mapping.Id, mapping.ChannelId, mapping.TeamId, entry.IsPreferred, entry.Priority });
});

// Remove a team's mapping to this channel. The ranks below it move up.
app.MapDelete("/api/iptv/channels/{channelId:int}/team-mappings/{teamId:int}", async (
    int channelId, int teamId, SportarrDbContext db, ILogger<Program> logger) =>
{
    if (!await TeamChannelRanking.RemoveAsync(db, teamId, channelId)) return Results.NotFound();
    logger.LogInformation("[IPTV] Removed a channel from a team's DVR channel list (channel={Channel}, team={Team})",
        channelId, teamId);
    return Results.NoContent();
});

// Phase 4 — coverage report. For each followed league: how many
// channels are mapped, how many have a primary, how many events
// scheduled in the next N days have a primary + backup channel
// resolved, and how many have nothing. Drives the bot's coverage
// digest and a planned admin dashboard panel.
app.MapGet("/api/iptv/coverage-report", (SportarrDbContext db, int days = 14) => CoverageReportAsync(db, days));

// Test resolve — diagnostic. Pick a sample upcoming event for a
// league (or use ?eventId=N for a specific one) and run the
// EventChannelResolverService to show the full candidate list + each
// candidate's confidence + source signal ("epg_program" / "broadcast"
// / "league-mapping"). Turns "auto-scheduling isn't working" from a
// silent mystery into "here's exactly what the resolver sees".
app.MapGet("/api/iptv/leagues/{leagueId:int}/test-resolve", async (
    int leagueId,
    SportarrDbContext db,
    EventChannelResolverService resolver,
    int? eventId = null) =>
{
    var now = DateTime.UtcNow;
    Event? evt;
    if (eventId.HasValue)
    {
        evt = await db.Events.Include(e => e.League).FirstOrDefaultAsync(e => e.Id == eventId.Value);
    }
    else
    {
        // Default: nearest future event for this league, or nearest past
        // event if no future one exists. Mirrors what the auto-scheduler
        // would actually try to resolve.
        evt = await db.Events
            .AsNoTracking()
            .Include(e => e.League)
            .Where(e => e.LeagueId == leagueId)
            .Where(e => e.EventDate >= now)
            .OrderBy(e => e.EventDate)
            .FirstOrDefaultAsync();
        if (evt == null)
        {
            evt = await db.Events
                .AsNoTracking()
                .Include(e => e.League)
                .Where(e => e.LeagueId == leagueId)
                .OrderByDescending(e => e.EventDate)
                .FirstOrDefaultAsync();
        }
    }

    if (evt == null)
    {
        return Results.Ok(new
        {
            error = "no_events",
            message = "This league has no events in the database. Sync the league's events from the Sportarr API first.",
        });
    }

    // Snapshot the inputs the resolver will rely on so the response
    // tells the full story when no candidate clears the threshold.
    var mappingsCount = await db.ChannelLeagueMappings.CountAsync(m => m.LeagueId == leagueId && m.Priority >= 0);
    var channelsCount = await db.IptvChannels.CountAsync(c => c.IsEnabled && c.Source != null && c.Source.IsActive);
    var hasBroadcast = !string.IsNullOrWhiteSpace(evt.Broadcast);
    var epgWindowStart = evt.EventDate.AddMinutes(-30);
    var epgWindowEnd = evt.EventDate.AddMinutes(30);
    var epgProgramsInWindow = await db.EpgPrograms
        .AsNoTracking()
        .Where(p => p.StartTime >= epgWindowStart && p.StartTime <= epgWindowEnd)
        .CountAsync();

    var candidates = await resolver.ResolveAsync(evt.Id);

    // Determine why ZERO candidates may have come back so the UI can
    // show actionable next steps instead of a blank "0 candidates".
    var diagnostics = new List<string>();
    if (channelsCount == 0)
        diagnostics.Add("No IPTV channels are enabled. Add an IPTV source on the Sources page.");
    if (mappingsCount == 0)
        diagnostics.Add($"League '{evt.League?.Name}' has zero channels mapped to it. Run auto-mapping on the Channels page or manually lock a channel from the Coverage page.");
    if (!hasBroadcast && epgProgramsInWindow == 0 && mappingsCount == 0)
        diagnostics.Add("No broadcast string on the event AND no EPG programs in the ±30 min window AND no channel mappings — the resolver has nothing to work with.");
    if (!hasBroadcast && epgProgramsInWindow == 0 && mappingsCount > 0 && candidates.Count == 0)
        diagnostics.Add("Channel mappings exist but their derived confidence sits below the 65-point minimum. Lock one as preferred or try auto-mapping again to refresh signals.");
    if (candidates.Count > 0 && candidates[0].Confidence < 85)
        diagnostics.Add("Best candidate is below high-confidence (85). The auto-scheduler only schedules at high confidence — manually lock a preferred channel from the Coverage page to force-schedule with this match.");

    return Results.Ok(new
    {
        evaluatedEvent = new
        {
            id = evt.Id,
            title = evt.Title,
            scheduledStart = evt.EventDate,
            league = evt.League?.Name,
            broadcast = evt.Broadcast,
            broadcastIsEmpty = !hasBroadcast,
        },
        signalsAvailable = new
        {
            mappedChannels = mappingsCount,
            enabledChannels = channelsCount,
            broadcastString = hasBroadcast ? evt.Broadcast : null,
            epgProgramsInWindow,
        },
        candidates = candidates.Select(c => new
        {
            channelId = c.ChannelId,
            channelName = c.ChannelName,
            sourceName = c.SourceName,
            confidence = c.Confidence,
            source = c.Source,
            detectedQuality = c.DetectedQuality,
            qualityScore = c.QualityScore,
        }),
        wouldAutoSchedule = candidates.Count > 0 && candidates[0].Confidence >= 85,
        diagnostics,
    });
});

// Set channel sports status
app.MapPost("/api/iptv/channels/{channelId:int}/sports", async (int channelId, HttpRequest request, IptvSourceService iptvService) =>
{
    using var reader = new StreamReader(request.Body);
    var json = await reader.ReadToEndAsync();
    var data = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);
    var isSportsChannel = data.TryGetProperty("isSportsChannel", out var prop) && prop.GetBoolean();

    var channel = await iptvService.SetChannelSportsStatusAsync(channelId, isSportsChannel);
    if (channel == null)
        return Results.NotFound();
    return Results.Ok(IptvChannelResponse.FromEntity(channel));
});

// Set channel favorite status
app.MapPost("/api/iptv/channels/{channelId:int}/favorite", async (int channelId, HttpRequest request, IptvSourceService iptvService) =>
{
    using var reader = new StreamReader(request.Body);
    var json = await reader.ReadToEndAsync();
    var data = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);
    var isFavorite = data.TryGetProperty("isFavorite", out var prop) && prop.GetBoolean();

    var channel = await iptvService.SetChannelFavoriteStatusAsync(channelId, isFavorite);
    if (channel == null)
        return Results.NotFound();
    return Results.Ok(IptvChannelResponse.FromEntity(channel));
});

// Set channel hidden status
app.MapPost("/api/iptv/channels/{channelId:int}/hidden", async (int channelId, HttpRequest request, IptvSourceService iptvService) =>
{
    using var reader = new StreamReader(request.Body);
    var json = await reader.ReadToEndAsync();
    var data = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);
    var isHidden = data.TryGetProperty("isHidden", out var prop) && prop.GetBoolean();

    var channel = await iptvService.SetChannelHiddenStatusAsync(channelId, isHidden);
    if (channel == null)
        return Results.NotFound();
    return Results.Ok(IptvChannelResponse.FromEntity(channel));
});

// Bulk set channels as favorites
app.MapPost("/api/iptv/channels/bulk/favorite", async (HttpRequest request, IptvSourceService iptvService, ILogger<Program> logger) =>
{
    using var reader = new StreamReader(request.Body);
    var json = await reader.ReadToEndAsync();
    var data = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);

    var channelIds = data.GetProperty("channelIds").EnumerateArray().Select(e => e.GetInt32()).ToList();
    var isFavorite = data.TryGetProperty("isFavorite", out var prop) && prop.GetBoolean();

    logger.LogInformation("[IPTV] Bulk {Action} {Count} channels as favorites", isFavorite ? "marking" : "unmarking", channelIds.Count);
    var count = await iptvService.BulkSetChannelsFavoriteAsync(channelIds, isFavorite);
    return Results.Ok(new { success = true, updatedCount = count });
});

// Bulk hide/unhide channels
app.MapPost("/api/iptv/channels/bulk/hidden", async (HttpRequest request, IptvSourceService iptvService, ILogger<Program> logger) =>
{
    using var reader = new StreamReader(request.Body);
    var json = await reader.ReadToEndAsync();
    var data = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);

    var channelIds = data.GetProperty("channelIds").EnumerateArray().Select(e => e.GetInt32()).ToList();
    var isHidden = data.TryGetProperty("isHidden", out var prop) && prop.GetBoolean();

    logger.LogInformation("[IPTV] Bulk {Action} {Count} channels", isHidden ? "hiding" : "unhiding", channelIds.Count);
    var count = await iptvService.BulkSetChannelsHiddenAsync(channelIds, isHidden);
    return Results.Ok(new { success = true, updatedCount = count });
});

// Hide all non-sports channels
app.MapPost("/api/iptv/channels/hide-non-sports", async (IptvSourceService iptvService, ILogger<Program> logger) =>
{
    logger.LogInformation("[IPTV] Hiding all non-sports channels");
    var count = await iptvService.HideNonSportsChannelsAsync();
    return Results.Ok(new { success = true, hiddenCount = count });
});

// Unhide all channels
app.MapPost("/api/iptv/channels/unhide-all", async (IptvSourceService iptvService, ILogger<Program> logger) =>
{
    logger.LogInformation("[IPTV] Unhiding all channels");
    var count = await iptvService.UnhideAllChannelsAsync();
    return Results.Ok(new { success = true, unhiddenCount = count });
});

// Bulk enable/disable channels
app.MapPost("/api/iptv/channels/bulk/enable", async (HttpRequest request, IptvSourceService iptvService, ILogger<Program> logger) =>
{
    using var reader = new StreamReader(request.Body);
    var json = await reader.ReadToEndAsync();
    var data = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);

    var channelIds = data.GetProperty("channelIds").EnumerateArray().Select(e => e.GetInt32()).ToList();
    var enabled = data.TryGetProperty("enabled", out var prop) && prop.GetBoolean();

    logger.LogInformation("[IPTV] Bulk {Action} {Count} channels", enabled ? "enabling" : "disabling", channelIds.Count);
    var count = await iptvService.BulkSetChannelsEnabledAsync(channelIds, enabled);
    return Results.Ok(new { success = true, updatedCount = count });
});

// Bulk test channels
app.MapPost("/api/iptv/channels/bulk/test", async (HttpRequest request, IptvSourceService iptvService, ILogger<Program> logger) =>
{
    using var reader = new StreamReader(request.Body);
    var json = await reader.ReadToEndAsync();
    var data = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);

    var channelIds = data.GetProperty("channelIds").EnumerateArray().Select(e => e.GetInt32()).ToList();

    logger.LogInformation("[IPTV] Bulk testing {Count} channels", channelIds.Count);
    var results = await iptvService.BulkTestChannelsAsync(channelIds);

    return Results.Ok(new
    {
        success = true,
        results = results.Select(r => new
        {
            channelId = r.Key,
            success = r.Value.Success,
            error = r.Value.Error
        })
    });
});

// Get leagues with their channel counts (for mapping UI)
app.MapGet("/api/iptv/leagues/channel-counts", async (IptvSourceService iptvService) =>
{
    var counts = await iptvService.GetLeaguesWithChannelCountsAsync();
    return Results.Ok(counts.Select(c => new
    {
        leagueId = c.LeagueId,
        leagueName = c.LeagueName,
        channelCount = c.ChannelCount
    }));
});

// Auto-map all channels to leagues based on detected networks
app.MapPost("/api/iptv/channels/auto-map", async (ChannelAutoMappingService autoMappingService, ILogger<Program> logger) =>
{
    try
    {
        logger.LogInformation("[IPTV] Starting automatic channel-to-league mapping");
        var result = await autoMappingService.AutoMapAllChannelsAsync();
        logger.LogInformation("[IPTV] Auto-mapping complete: {Channels} channels processed, {Mappings} mappings created",
            result.ChannelsProcessed, result.MappingsCreated);
        return Results.Ok(new
        {
            success = true,
            channelsProcessed = result.ChannelsProcessed,
            mappingsCreated = result.MappingsCreated,
            errors = result.Errors,
            message = $"Auto-mapped {result.MappingsCreated} channels to leagues"
        });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[IPTV] Auto-mapping failed");
        return Results.BadRequest(new { success = false, error = ex.Message });
    }
});

// Update preferred channels for all leagues. Each league gets the channel that
// shows it most in the guide. A preferred channel set by hand stays.
app.MapPost("/api/iptv/leagues/update-preferred", async (ChannelAutoMappingService autoMappingService, ILogger<Program> logger) =>
{
    try
    {
        logger.LogInformation("[IPTV] Updating preferred channels for all leagues");
        var updated = await autoMappingService.UpdateAllPreferredChannelsAsync();
        return Results.Ok(new
        {
            success = true,
            leaguesUpdated = updated,
            message = $"Updated preferred channels for {updated} leagues"
        });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[IPTV] Failed to update preferred channels");
        return Results.BadRequest(new { success = false, error = ex.Message });
    }
});

// Get best quality channel for a league
app.MapGet("/api/iptv/leagues/{leagueId:int}/best-channel", async (int leagueId, ChannelAutoMappingService autoMappingService) =>
{
    var channel = await autoMappingService.GetBestChannelForLeagueAsync(leagueId);
    if (channel == null)
        return Results.NotFound(new { error = "No channels mapped to this league" });

    return Results.Ok(IptvChannelResponse.FromEntity(channel));
});

// Get all channels for a league ordered by quality
app.MapGet("/api/iptv/leagues/{leagueId:int}/channels-by-quality", async (int leagueId, ChannelAutoMappingService autoMappingService, Sportarr.Api.Data.SportarrDbContext db) =>
{
    var channels = await autoMappingService.GetChannelsForLeagueByQualityAsync(leagueId);

    // Get the currently preferred channel mapping for this league
    var preferredMapping = await db.ChannelLeagueMappings
        .AsNoTracking()
        .Where(m => m.LeagueId == leagueId && m.IsPreferred)
        .FirstOrDefaultAsync();

    return Results.Ok(channels.Select(c => new
    {
        channel = IptvChannelResponse.FromEntity(c.Channel),
        quality = c.Quality.Label,
        qualityScore = c.Quality.Score,
        isPreferred = preferredMapping?.ChannelId == c.Channel.Id
    }));
});

// Set preferred channel for a league (for DVR recording)
app.MapPost("/api/iptv/leagues/{leagueId:int}/preferred-channel", async (int leagueId, HttpContext context, Sportarr.Api.Data.SportarrDbContext db, ILogger<Program> logger) =>
{
    try
    {
        var body = await context.Request.ReadFromJsonAsync<SetPreferredChannelRequest>();
        if (body == null)
            return Results.BadRequest(new { error = "Request body is required" });

        return await SetLeaguePreferredChannelAsync(leagueId, body.ChannelId, db, logger);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[IPTV] Failed to set preferred channel for league {LeagueId}", leagueId);
        return Results.BadRequest(new { success = false, error = ex.Message });
    }
});

// Get detected networks for a channel
app.MapGet("/api/iptv/channels/{channelId:int}/detected-networks", async (int channelId, IptvSourceService iptvService, ChannelAutoMappingService autoMappingService) =>
{
    var channel = await iptvService.GetChannelByIdAsync(channelId);
    if (channel == null)
        return Results.NotFound();

    var networks = autoMappingService.GetDetectedNetworksForChannel(channel.Name, channel.Group);
    var leagues = networks.SelectMany(n => autoMappingService.GetLeaguesForNetwork(n)).Distinct().ToList();

    return Results.Ok(new
    {
        channelId,
        channelName = channel.Name,
        detectedNetworks = networks,
        potentialLeagues = leagues,
        detectedQuality = channel.DetectedQuality,
        qualityScore = channel.QualityScore
    });
});

// Stream debug endpoint - test stream connectivity and return detailed info
app.MapGet("/api/iptv/stream/{channelId:int}/debug", async (
    int channelId,
    IptvSourceService iptvService,
    IHttpClientFactory httpClientFactory,
    ILogger<Program> logger,
    HttpContext context) =>
{
    var channel = await iptvService.GetChannelByIdAsync(channelId);
    if (channel == null)
    {
        return Results.NotFound(new { error = "Channel not found" });
    }

    // Get user agent, handling empty string case
    var userAgent = !string.IsNullOrEmpty(channel.Source?.UserAgent)
        ? channel.Source!.UserAgent
        : "VLC/3.0.18 LibVLC/3.0.18";

    var debugInfo = new Dictionary<string, object>
    {
        ["channelId"] = channelId,
        ["channelName"] = channel.Name,
        ["streamUrl"] = SecretRedactor.Url(channel.StreamUrl),
        ["userAgent"] = userAgent
    };
    HttpResponseMessage? headResponse = null;
    HttpResponseMessage? getResponse = null;

    try
    {
        var httpClient = httpClientFactory.CreateClient("StreamProxy");
        httpClient.Timeout = TimeSpan.FromSeconds(15);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        string? headError = null;

        try
        {
            headResponse = await SendStreamRequestAsync(
                httpClient,
                HttpMethod.Head,
                new Uri(channel.StreamUrl, UriKind.Absolute),
                userAgent,
                context.RequestAborted);
            stopwatch.Stop();
        }
        catch (Exception ex)
        {
            headError = SecretRedactor.Message(ex.Message);
            stopwatch.Stop();
        }

        debugInfo["headRequest"] = new Dictionary<string, object?>
        {
            ["success"] = headResponse?.IsSuccessStatusCode ?? false,
            ["statusCode"] = headResponse != null ? (int)headResponse.StatusCode : null,
            ["statusReason"] = headResponse?.ReasonPhrase,
            ["responseTimeMs"] = stopwatch.ElapsedMilliseconds,
            ["contentType"] = headResponse?.Content.Headers.ContentType?.ToString(),
            ["contentLength"] = headResponse?.Content.Headers.ContentLength,
            ["error"] = headError
        };

        string? getError = null;
        byte[]? sampleBytes = null;

        stopwatch.Restart();
        try
        {
            // Use the same bounded redirect handling as the playback proxy.
            getResponse = await SendStreamRequestAsync(
                httpClient,
                HttpMethod.Get,
                new Uri(channel.StreamUrl, UriKind.Absolute),
                userAgent,
                context.RequestAborted);
            stopwatch.Stop();
            var headerTime = stopwatch.ElapsedMilliseconds;

            if (getResponse.IsSuccessStatusCode)
            {
                // For live streams, just read a small sample with a short timeout
                stopwatch.Restart();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    await using var stream = await getResponse.Content.ReadAsStreamAsync(cts.Token);
                    sampleBytes = new byte[2048]; // Read up to 2KB
                    var bytesRead = 0;
                    var totalRead = 0;

                    // Read in small chunks until we have enough or timeout
                    while (totalRead < sampleBytes.Length)
                    {
                        bytesRead = await stream.ReadAsync(sampleBytes.AsMemory(totalRead, Math.Min(256, sampleBytes.Length - totalRead)), cts.Token);
                        if (bytesRead == 0) break; // Stream ended
                        totalRead += bytesRead;
                        if (totalRead >= 256) break; // Got enough for format detection
                    }

                    // Trim to actual size
                    if (totalRead < sampleBytes.Length)
                    {
                        Array.Resize(ref sampleBytes, totalRead);
                    }
                }
                catch (OperationCanceledException)
                {
                    // This is expected for live streams - we just need enough bytes for detection
                    if (sampleBytes?.Length == 0)
                    {
                        getError = "Timeout reading stream data (stream may require different player)";
                    }
                }
                stopwatch.Stop();
            }
        }
        catch (Exception ex)
        {
            getError = SecretRedactor.Message(ex.Message);
            stopwatch.Stop();
        }

        // Detect stream type from content
        string? detectedFormat = null;
        if (sampleBytes != null && sampleBytes.Length > 0)
        {
            // Check for MPEG-TS sync byte (0x47)
            if (sampleBytes[0] == 0x47)
            {
                detectedFormat = "MPEG-TS";
            }
            // Check for FLV header
            else if (sampleBytes.Length >= 3 && sampleBytes[0] == 'F' && sampleBytes[1] == 'L' && sampleBytes[2] == 'V')
            {
                detectedFormat = "FLV";
            }
            // Check for M3U8 playlist
            else if (sampleBytes.Length >= 7)
            {
                var header = System.Text.Encoding.UTF8.GetString(sampleBytes, 0, Math.Min(7, sampleBytes.Length));
                if (header.StartsWith("#EXTM3U"))
                {
                    detectedFormat = "HLS/M3U8";
                }
            }
        }

        debugInfo["getRequest"] = new Dictionary<string, object?>
        {
            ["success"] = getResponse?.IsSuccessStatusCode ?? false,
            ["statusCode"] = getResponse != null ? (int)getResponse.StatusCode : null,
            ["statusReason"] = getResponse?.ReasonPhrase,
            ["responseTimeMs"] = stopwatch.ElapsedMilliseconds,
            ["contentType"] = getResponse?.Content.Headers.ContentType?.ToString(),
            ["bytesReceived"] = sampleBytes?.Length ?? 0,
            ["detectedFormat"] = detectedFormat,
            ["error"] = getError
        };

        // Determine stream type from URL and content
        var effectiveUri = getResponse?.RequestMessage?.RequestUri
            ?? headResponse?.RequestMessage?.RequestUri
            ?? new Uri(channel.StreamUrl, UriKind.Absolute);
        var urlLower = effectiveUri.ToString().ToLowerInvariant();
        string urlStreamType = "unknown";
        if (urlLower.Contains(".m3u8") || urlLower.Contains("m3u8"))
            urlStreamType = "HLS";
        else if (urlLower.Contains(".ts") || urlLower.Contains("/ts/"))
            urlStreamType = "MPEG-TS";
        else if (urlLower.Contains(".flv"))
            urlStreamType = "FLV";
        else if (urlLower.Contains(".mp4"))
            urlStreamType = "MP4";

        debugInfo["streamType"] = new Dictionary<string, object?>
        {
            ["fromUrl"] = urlStreamType,
            ["fromContent"] = detectedFormat,
            ["contentTypeHeader"] = getResponse?.Content.Headers.ContentType?.ToString()
        };

        // Playability assessment
        var canPlay = (headResponse?.IsSuccessStatusCode ?? false) || (getResponse?.IsSuccessStatusCode ?? false);
        var playabilityIssues = new List<string>();

        if (!canPlay)
        {
            playabilityIssues.Add("Stream is not accessible");
        }
        if (headError != null || getError != null)
        {
            playabilityIssues.Add($"Connection error: {headError ?? getError}");
        }
        if (detectedFormat == null && sampleBytes?.Length > 0)
        {
            playabilityIssues.Add("Unknown stream format - may not be playable in browser");
        }

        debugInfo["playability"] = new Dictionary<string, object>
        {
            ["canPlay"] = canPlay,
            ["issues"] = playabilityIssues,
            ["recommendation"] = canPlay
                ? (detectedFormat == "HLS/M3U8" || urlStreamType == "HLS"
                    ? "Use HLS.js player (default)"
                    : detectedFormat == "MPEG-TS" || urlStreamType == "MPEG-TS"
                        ? "Use mpegts.js player"
                        : "Try HLS or direct playback")
                : "Stream may be offline or blocked"
        };

        logger.LogInformation("[StreamDebug] Channel {ChannelId} debug complete: canPlay={CanPlay}, format={Format}",
            channelId, canPlay, detectedFormat ?? urlStreamType);

        return Results.Ok(debugInfo);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[StreamDebug] Error debugging stream for channel {ChannelId}", channelId);
        debugInfo["error"] = SecretRedactor.Message(ex.Message);
        return Results.Ok(debugInfo);
    }
    finally
    {
        headResponse?.Dispose();
        getResponse?.Dispose();
    }
});

// Stream proxy endpoint - proxies IPTV streams to avoid CORS issues in browser
app.MapGet("/api/iptv/stream/{channelId:int}", async (
    int channelId,
    IptvSourceService iptvService,
    IHttpClientFactory httpClientFactory,
    SportarrDbContext db,
    StreamSessionTracker sessionTracker,
    HlsProxyTokenStore proxyTokens,
    ILogger<Program> logger,
    HttpContext context) =>
{
    var channel = await iptvService.GetChannelByIdAsync(channelId);
    if (channel == null)
    {
        logger.LogWarning("[StreamProxy] Channel {ChannelId} not found", channelId);
        return Results.NotFound(new { error = "Channel not found" });
    }

    // Enforce the source's MaxStreams across viewers AND active recordings
    // so a player can't take the provider's last connection out from under
    // the DVR. Viewers are refused at capacity; recordings always have
    // first claim on the budget. The lease is released when the response
    // completes, including client disconnects.
    var streamSource = await db.IptvSources.FindAsync(channel.SourceId);

    // One identity per viewer, shared by the cap accounting here and by the
    // HLS entry below. The client name joins the address so two different
    // players behind one router are not read as the same viewer.
    var viewerKey = BuildViewerKey(context, channelId);

    // Held here so the HLS branch below can hand it over to the persistent
    // viewer entry. The same viewer must not be counted by both.
    IDisposable? viewerLease = null;

    // An HLS player refetches its playlist every few seconds. Those refreshes
    // belong to a viewer that already holds a slot, so they must be recognised
    // before anything tries to reserve a second one. Without this a one-stream
    // source refuses its own only viewer on the second playlist and playback
    // stops.
    var alreadyCounted = streamSource is { MaxStreams: > 0 }
        && sessionTracker.RefreshHlsViewer(channel.SourceId, viewerKey);

    if (streamSource is { MaxStreams: > 0 } && !alreadyCounted)
    {
        var activeRecordings = await db.DvrRecordings
            .AsNoTracking()
            .CountAsync(r => r.Status == DvrRecordingStatus.Recording &&
                             r.Channel != null && r.Channel.SourceId == channel.SourceId);
        var viewerSlots = Math.Max(0, streamSource.MaxStreams - activeRecordings);
        var lease = sessionTracker.TryAcquire(channel.SourceId, viewerSlots);
        viewerLease = lease;
        if (lease == null)
        {
            logger.LogWarning(
                "[StreamProxy] Source '{Source}' is at its {Max}-stream cap ({Recordings} recording, {Viewers} viewing); refusing viewer for channel {ChannelId}",
                streamSource.Name, streamSource.MaxStreams, activeRecordings,
                sessionTracker.GetActiveCount(channel.SourceId), channelId);
            return Results.StatusCode(503);
        }
        context.Response.RegisterForDispose(lease);
    }

    logger.LogInformation("[StreamProxy] Starting stream proxy for channel {ChannelId}: {Name} -> {Url}",
        channelId, channel.Name, SecretRedactor.Url(channel.StreamUrl));

    try
    {
        var httpClient = httpClientFactory.CreateClient("StreamProxy");
        httpClient.Timeout = TimeSpan.FromSeconds(30);

        // Set common IPTV headers
        var response = await SendStreamRequestAsync(
            httpClient,
            new Uri(channel.StreamUrl, UriKind.Absolute),
            context.RequestAborted);

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "[StreamProxy] Upstream returned {StatusCode} after redirect handling for channel {ChannelId}; location={Location}",
                response.StatusCode, channelId, response.Headers.Location?.ToString() ?? "none");
            var statusCode = GetProxyResponseStatusCode((int)response.StatusCode);
            response.Dispose();
            return Results.StatusCode(statusCode);
        }

        // Results.Stream does not own the HttpResponseMessage. Dispose it when
        // ASP.NET finishes the downstream response, including disconnects.
        context.Response.RegisterForDispose(response);

        // Get content type from upstream or detect from URL
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        var initialUri = new Uri(channel.StreamUrl, UriKind.Absolute);
        var effectiveUri = response.RequestMessage?.RequestUri
            ?? initialUri;
        var streamUrl = effectiveUri.ToString().ToLowerInvariant();

        // Detect content type from URL if not set properly
        if (contentType == "application/octet-stream")
        {
            if (IsHlsResponse(contentType, initialUri, effectiveUri))
                contentType = "application/vnd.apple.mpegurl";
            else if (streamUrl.Contains(".ts"))
                contentType = "video/mp2t";
            else if (streamUrl.Contains(".mp4"))
                contentType = "video/mp4";
            else if (streamUrl.Contains(".flv"))
                contentType = "video/x-flv";
        }

        logger.LogDebug("[StreamProxy] Proxying stream with content-type: {ContentType}", contentType);

        // Set CORS headers
        context.Response.Headers.Append("Access-Control-Allow-Origin", "*");
        context.Response.Headers.Append("Access-Control-Allow-Methods", "GET, OPTIONS");
        context.Response.Headers.Append("Access-Control-Allow-Headers", "*");
        context.Response.Headers.Append("Cache-Control", "no-cache, no-store, must-revalidate");

        // For HLS playlists, we need to rewrite the URLs to also go through our proxy
        if (IsHlsResponse(contentType, initialUri, effectiveUri))
        {
            // An HLS player keeps no connection open, so the lease taken above
            // was released the moment this request finished and no HLS viewer
            // counted against the source at all. Note the viewer here, on the
            // playlist fetch they repeat every few seconds; the entry lapses
            // shortly after they stop watching.
            if (streamSource is { MaxStreams: > 0 })
            {
                // Release the request lease first. It reserved a slot for this
                // very viewer, so counting it as well as the entry about to be
                // made would refuse a one-stream source its only viewer on
                // every playlist fetch. Disposing twice is harmless, so the
                // registration on the response can stand.
                viewerLease?.Dispose();

                var hlsRecordings = await db.DvrRecordings
                    .AsNoTracking()
                    .CountAsync(r => r.Status == DvrRecordingStatus.Recording &&
                                     r.Channel != null && r.Channel.SourceId == channel.SourceId);
                var hlsSlots = Math.Max(0, streamSource.MaxStreams - hlsRecordings);
                if (!sessionTracker.TouchHlsViewer(channel.SourceId, viewerKey, hlsSlots))
                {
                    logger.LogWarning(
                        "[StreamProxy] Source '{Source}' is at its {Max}-stream cap; refusing HLS viewer for channel {ChannelId}",
                        streamSource.Name, streamSource.MaxStreams, channelId);
                    return Results.StatusCode(503);
                }
            }

            var rewrittenPlaylist = await ReadAndRewriteHlsPlaylistAsync(
                response,
                new Uri(channel.StreamUrl, UriKind.Absolute),
                channelId,
                proxyTokens,
                logger,
                context.RequestAborted);
            logger.LogDebug("[StreamProxy] HLS playlist rewritten, length: {Length}", rewrittenPlaylist.Length);

            return Results.Content(rewrittenPlaylist, contentType);
        }

        // For binary streams, return as stream
        var stream = await response.Content.ReadAsStreamAsync(context.RequestAborted);
        return Results.Stream(stream, contentType);
    }
    catch (TaskCanceledException)
    {
        logger.LogDebug("[StreamProxy] Stream cancelled by client for channel {ChannelId}", channelId);
        return Results.StatusCode(499); // Client Closed Request
    }
    catch (HttpRequestException ex)
    {
        logger.LogError(ex, "[StreamProxy] HTTP error proxying stream for channel {ChannelId}", channelId);
        return Results.StatusCode(502); // Bad Gateway
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[StreamProxy] Error proxying stream for channel {ChannelId}", channelId);
        return Results.StatusCode(500);
    }
}).AllowAnonymous(); // Allow anonymous - media players (mpegts.js/hls.js) make their own HTTP requests without API key

// Stream proxy for the entries of a rewritten HLS playlist. The caller sends
// a token, never a URL, so the route cannot fetch an arbitrary address.
app.MapGet("/api/iptv/stream/url", async (
    IHttpClientFactory httpClientFactory,
    ConfigService configService,
    StreamSessionTracker sessionTracker,
    HlsProxyTokenStore proxyTokens,
    ILogger<Program> logger,
    HttpContext context,
    string? t = null,
    int? channelId = null) =>
{
    var unresolved = ResolveProxyToken(proxyTokens, t, out var url);
    if (unresolved != null)
    {
        return unresolved;
    }

    // A master playlist sends the player here for the variant playlist and
    // every segment after it, and it never returns to the channel endpoint.
    // Only that endpoint kept the viewer entry alive, so the viewer stopped
    // being counted a minute into watching and the source could hand out more
    // streams than its cap allows. Refreshing here keeps the entry for as long
    // as the player keeps asking. Nothing is reserved: admission stays with
    // the channel endpoint, which is the one that knows the source.
    if (channelId.HasValue)
    {
        sessionTracker.RefreshHlsViewer(BuildViewerKey(context, channelId.Value));
    }

    // SSRF guard: this endpoint is anonymous (HLS players send no API key), so a playlist-
    // supplied URL must never be allowed to target the server's own network. Only fetch
    // http/https URLs that resolve to public addresses; reject loopback/private/link-local
    // (incl. cloud metadata 169.254.169.254) targets. The trusted stream networks in
    // settings are the one deliberate exception, for LAN tuners.
    var trustedNetworks = Sportarr.Api.Helpers.SsrfGuard.ParseTrustedNetworks((await configService.GetConfigAsync()).IptvTrustedNetworks);
    if (!await Sportarr.Api.Helpers.SsrfGuard.IsAllowedHttpUrlAsync(url, trustedNetworks, context.RequestAborted))
    {
        logger.LogWarning("[StreamProxy] Rejected non-public or invalid proxy URL");
        return Results.BadRequest(new { error = "URL is not an allowed stream target" });
    }

    logger.LogDebug("[StreamProxy] Proxying URL: {Url}", SecretRedactor.Url(url));

    try
    {
        var httpClient = httpClientFactory.CreateClient("StreamProxy");
        httpClient.Timeout = TimeSpan.FromSeconds(30);

        var response = await SendStreamRequestAsync(
            httpClient,
            new Uri(url, UriKind.Absolute),
            context.RequestAborted);

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "[StreamProxy] Upstream returned {StatusCode} after redirect handling for proxied URL; location={Location}",
                response.StatusCode, response.Headers.Location?.ToString() ?? "none");
            var statusCode = GetProxyResponseStatusCode((int)response.StatusCode);
            response.Dispose();
            return Results.StatusCode(statusCode);
        }

        context.Response.RegisterForDispose(response);
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        var initialUri = new Uri(url, UriKind.Absolute);
        var effectiveUri = response.RequestMessage?.RequestUri ?? initialUri;

        if (contentType == "application/octet-stream")
        {
            var effectiveUrl = effectiveUri.ToString().ToLowerInvariant();
            if (IsHlsResponse(contentType, initialUri, effectiveUri))
                contentType = "application/vnd.apple.mpegurl";
            else if (effectiveUrl.Contains(".ts"))
                contentType = "video/mp2t";
            else if (effectiveUrl.Contains(".mp4"))
                contentType = "video/mp4";
            else if (effectiveUrl.Contains(".flv"))
                contentType = "video/x-flv";
        }

        // Set CORS headers
        context.Response.Headers.Append("Access-Control-Allow-Origin", "*");
        context.Response.Headers.Append("Access-Control-Allow-Methods", "GET, OPTIONS");
        context.Response.Headers.Append("Access-Control-Allow-Headers", "*");

        if (IsHlsResponse(contentType, initialUri, effectiveUri))
        {
            var rewrittenPlaylist = await ReadAndRewriteHlsPlaylistAsync(
                response,
                new Uri(url, UriKind.Absolute),
                channelId,
                proxyTokens,
                logger,
                context.RequestAborted);
            return Results.Content(rewrittenPlaylist, contentType);
        }

        var stream = await response.Content.ReadAsStreamAsync(context.RequestAborted);
        return Results.Stream(stream, contentType);
    }
    catch (HttpRequestException ex)
    {
        logger.LogError("[StreamProxy] HTTP error proxying URL: {Url}. {Error}",
            SecretRedactor.Url(url), SecretRedactor.Message(ex.Message));
        return Results.StatusCode(502);
    }
    catch (Exception ex)
    {
        logger.LogError("[StreamProxy] Error proxying URL: {Url}. {Error}",
            SecretRedactor.Url(url), SecretRedactor.Message(ex.ToString()));
        return Results.StatusCode(500);
    }
}).AllowAnonymous(); // Allow anonymous - media players make their own HTTP requests

// ============================================================================
// Filtered M3U/EPG Export Endpoints (for external IPTV apps)
// ============================================================================

// Generate filtered M3U playlist
app.MapGet("/api/iptv/filtered.m3u", async (
    bool? sportsOnly,
    bool? favoritesOnly,
    int? sourceId,
    FilteredExportService exportService,
    HttpContext context) =>
{
    var baseUrl = $"{context.Request.Scheme}://{context.Request.Host}";
    var content = await exportService.GenerateFilteredM3uAsync(baseUrl, sportsOnly, favoritesOnly, sourceId);

    context.Response.ContentType = "application/x-mpegurl";
    context.Response.Headers.Append("Content-Disposition", "attachment; filename=\"sportarr.m3u\"");
    context.Response.Headers.Append("Access-Control-Allow-Origin", "*");

    return Results.Content(content, "application/x-mpegurl");
}).AllowAnonymous(); // Allow anonymous for external IPTV apps

// Generate filtered XMLTV EPG
app.MapGet("/api/iptv/filtered.xml", async (
    DateTime? start,
    DateTime? end,
    bool? sportsOnly,
    int? sourceId,
    FilteredExportService exportService,
    HttpContext context) =>
{
    var content = await exportService.GenerateFilteredEpgAsync(start, end, sportsOnly, sourceId);

    context.Response.ContentType = "application/xml";
    context.Response.Headers.Append("Content-Disposition", "attachment; filename=\"sportarr-epg.xml\"");
    context.Response.Headers.Append("Access-Control-Allow-Origin", "*");

    return Results.Content(content, "application/xml");
}).AllowAnonymous(); // Allow anonymous for external IPTV apps

// Get subscription URLs
app.MapGet("/api/iptv/subscription-urls", (HttpContext context, FilteredExportService exportService) =>
{
    var baseUrl = $"{context.Request.Scheme}://{context.Request.Host}";
    var urls = exportService.GetSubscriptionUrls(baseUrl);
    return Results.Ok(urls);
});

// ============================================================================
// FFmpeg HLS Stream Endpoints (for reliable browser playback)
// ============================================================================

// Start an FFmpeg HLS stream for a channel
app.MapPost("/api/v1/stream/{channelId:int}/start", async (
    int channelId,
    IptvSourceService iptvService,
    FFmpegStreamService streamService,
    ILogger<Program> logger,
    bool normalize = false) =>
{
    var channel = await iptvService.GetChannelByIdAsync(channelId);
    if (channel == null)
    {
        return Results.NotFound(new { error = "Channel not found" });
    }

    logger.LogInformation("[HLSStream] Starting HLS stream for channel {ChannelId}: {Name}", channelId, channel.Name);

    var result = await streamService.StartStreamAsync(
        channelId.ToString(),
        channel.StreamUrl,
        "VLC/3.0.18 LibVLC/3.0.18",
        normalize);

    if (!result.Success)
    {
        logger.LogError("[HLSStream] Failed to start stream: {Error}", result.Error);
        return Results.BadRequest(new { error = result.Error });
    }

    return Results.Ok(new
    {
        success = true,
        sessionId = result.SessionId,
        leaseId = result.LeaseId,
        playlistUrl = result.PlaylistUrl
    });
});

// Stop an FFmpeg HLS stream
app.MapPost("/api/v1/stream/{channelId:int}/stop", async (
    int channelId,
    string sessionId,
    string leaseId,
    FFmpegStreamService streamService,
    ILogger<Program> logger) =>
{
    logger.LogInformation(
        "[HLSStream] Stopping HLS stream for channel {ChannelId}, session {SessionId}",
        channelId,
        sessionId);
    await streamService.StopStreamAsync(channelId.ToString(), sessionId, leaseId);
    return Results.Ok(new { success = true });
});

app.MapPost("/api/v1/stream/{channelId:int}/heartbeat", (
    int channelId,
    string sessionId,
    string leaseId,
    FFmpegStreamService streamService) =>
{
    return streamService.RefreshViewerLease(channelId.ToString(), sessionId, leaseId)
        ? Results.Ok(new { success = true })
        : Results.NotFound(new { error = "Stream viewer lease not found" });
});

// Get HLS playlist file (AllowAnonymous - HLS.js makes its own requests without API key)
app.MapGet("/api/v1/stream/{sessionId}/playlist.m3u8", (
    string sessionId,
    FFmpegStreamService streamService,
    HttpContext context,
    ILogger<Program> logger) =>
{
    var filePath = streamService.GetHlsFilePath(sessionId, "playlist.m3u8");
    if (filePath == null)
    {
        logger.LogWarning("[HLSStream] Playlist not found for session {SessionId}", sessionId);
        return Results.NotFound(new { error = "Session not found or playlist not ready" });
    }

    // Set CORS and cache headers
    context.Response.Headers.Append("Access-Control-Allow-Origin", "*");
    context.Response.Headers.Append("Cache-Control", "no-cache, no-store, must-revalidate");

    var content = File.ReadAllText(filePath);
    return Results.Content(content, "application/vnd.apple.mpegurl");
}).AllowAnonymous();

// Get HLS segment file (AllowAnonymous - HLS.js makes its own requests without API key)
app.MapGet("/api/v1/stream/{sessionId}/{filename}", (
    string sessionId,
    string filename,
    FFmpegStreamService streamService,
    HttpContext context,
    ILogger<Program> logger) =>
{
    // Only allow .ts segment files
    if (!filename.EndsWith(".ts"))
    {
        return Results.BadRequest(new { error = "Invalid file type" });
    }

    var filePath = streamService.GetHlsFilePath(sessionId, filename);
    if (filePath == null)
    {
        logger.LogWarning("[HLSStream] Segment {Filename} not found for session {SessionId}", filename, sessionId);
        return Results.NotFound();
    }

    // Set CORS headers
    context.Response.Headers.Append("Access-Control-Allow-Origin", "*");
    context.Response.Headers.Append("Cache-Control", "no-cache");

    return Results.File(filePath, "video/mp2t");
}).AllowAnonymous();

// Get all active HLS stream sessions
app.MapGet("/api/v1/stream/sessions", (FFmpegStreamService streamService) =>
{
    var sessions = streamService.GetActiveSessions();
    return Results.Ok(sessions);
});

        return app;
    }

    /// <summary>
    /// Identify one viewer of one channel for the stream cap.
    ///
    /// An HLS player holds no connection open, so it is recognised across its
    /// repeated playlist fetches by what the request says about it. The client
    /// name joins the address because several players commonly share one
    /// address behind a router, and on the address alone they would count as a
    /// single viewer while each opened its own upstream connection.
    ///
    /// Two identical players behind one address still read as one viewer.
    /// Nothing in an HLS request separates them, which is why the cap is
    /// enforced most strictly for the continuous streams that hold a
    /// connection open.
    /// </summary>
    private static string BuildViewerKey(HttpContext context, int channelId)
    {
        var address = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var client = context.Request.Headers.UserAgent.ToString();
        if (string.IsNullOrWhiteSpace(client)) client = "unknown";

        return $"{address}|{client}|{channelId}";
    }

    /// <summary>
    /// Sets the user's preferred channel for a league, or clears it when
    /// channelId is null. Update Preferred does not replace a channel set here.
    /// </summary>
    public static async Task<IResult> SetLeaguePreferredChannelAsync(
        int leagueId, int? channelId, SportarrDbContext db, ILogger logger)
    {
        var mappings = await db.ChannelLeagueMappings
            .Where(m => m.LeagueId == leagueId)
            .ToListAsync();

        if (mappings.Count == 0)
            return Results.NotFound(new { error = "No channels are mapped to this league" });

        // A null channel clears the preferred channel. DVR then picks the best channel.
        if (channelId == null)
        {
            foreach (var mapping in mappings)
            {
                mapping.IsPreferred = false;
                mapping.PreferredSetByUser = false;
            }
            await db.SaveChangesAsync();

            logger.LogInformation("[IPTV] Cleared preferred channel for league {LeagueId} (auto-select mode)", leagueId);
            return Results.Ok(new { success = true, message = "Cleared preferred channel - will auto-select best quality" });
        }

        if (!mappings.Any(m => m.ChannelId == channelId))
            return Results.BadRequest(new { error = "Channel is not mapped to this league" });

        // The two saves run in one transaction. A failed second save then
        // leaves the old preferred channel in place.
        var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync()
            : null;
        try
        {
            // Clear the old preferred row in its own save. The database allows
            // one preferred row per league and checks each update.
            var previous = mappings.Where(m => m.IsPreferred && m.ChannelId != channelId).ToList();
            if (previous.Count > 0)
            {
                foreach (var mapping in previous)
                {
                    mapping.IsPreferred = false;
                    mapping.PreferredSetByUser = false;
                }
                await db.SaveChangesAsync();
            }

            // The flag marks the choice as the user's, so Update Preferred
            // leaves the league alone.
            foreach (var mapping in mappings)
            {
                mapping.IsPreferred = mapping.ChannelId == channelId;
                mapping.PreferredSetByUser = mapping.ChannelId == channelId;
            }
            await db.SaveChangesAsync();

            if (transaction != null)
                await transaction.CommitAsync();
        }
        finally
        {
            if (transaction != null)
                await transaction.DisposeAsync();
        }

        var channel = await db.IptvChannels.FirstOrDefaultAsync(c => c.Id == channelId);
        logger.LogInformation("[IPTV] Set preferred channel for league {LeagueId}: {ChannelName} (ID: {ChannelId})",
            leagueId, channel?.Name ?? "Unknown", channelId);

        return Results.Ok(new { success = true, message = $"Set '{channel?.Name}' as preferred channel for DVR recordings" });
    }

    /// <summary>
    /// Sets or clears the manual lock on a mapping. Locking an excluded pair
    /// maps it again.
    /// </summary>
    public static async Task<IResult> SetMappingManualAsync(
        int channelId, int leagueId, bool isManual, SportarrDbContext db, ILogger logger)
    {
        var mapping = await db.ChannelLeagueMappings
            .FirstOrDefaultAsync(m => m.ChannelId == channelId && m.LeagueId == leagueId);
        if (mapping == null)
        {
            // Locking a pair that has no row creates a manual mapping. This
            // is how the user adds a league that the auto-mapper missed.
            if (!isManual) return Results.NotFound(new { error = "Mapping not found" });
            mapping = new ChannelLeagueMapping
            {
                ChannelId = channelId,
                LeagueId = leagueId,
                IsManual = true,
                // Manual mappings get a top-of-the-band confidence so the
                // event resolver treats them as authoritative.
                Confidence = 95,
                IsPreferred = false,
                Priority = 300, // ~FHD-equivalent
            };
            db.ChannelLeagueMappings.Add(mapping);
            await db.SaveChangesAsync();
            logger.LogInformation("[IPTV] Manually created mapping channel={Channel} league={League}", channelId, leagueId);
            return Results.Ok(new { mapping.Id, mapping.IsManual, created = true });
        }

        // Locking an excluded pair clears the exclusion and maps it again.
        if (mapping.IsExcluded)
        {
            mapping.Priority = 1;
        }

        mapping.IsManual = isManual;
        if (isManual)
        {
            // Mark high-confidence so it ranks above auto-mapped competitors.
            mapping.Confidence = Math.Max(mapping.Confidence, 95);
        }
        await db.SaveChangesAsync();
        logger.LogInformation("[IPTV] Toggled IsManual={IsManual} for mapping channel={Channel} league={League}",
            isManual, channelId, leagueId);
        return Results.Ok(new { mapping.Id, mapping.IsManual, mapping.Confidence });
    }

    /// <summary>
    /// Builds the per-league channel and event coverage report.
    /// </summary>
    public static async Task<IResult> CoverageReportAsync(SportarrDbContext db, int days)
    {
        var now = DateTime.UtcNow;
        var horizon = now.AddDays(Math.Clamp(days, 1, 90));

        var leagues = await db.Leagues
            .AsNoTracking()
            .Where(l => l.Monitored)
            .ToListAsync();

        // One query for channel counts per league.
        var channelCounts = await db.ChannelLeagueMappings
            .Where(m => m.Priority >= 0)
            .GroupBy(m => m.LeagueId)
            .Select(g => new
            {
                LeagueId = g.Key,
                Total = g.Count(),
                Preferred = g.Count(m => m.IsPreferred),
                Manual = g.Count(m => m.IsManual),
                AverageConfidence = g.Average(m => (double)m.Confidence),
            })
            .ToDictionaryAsync(x => x.LeagueId, x => x);

        var excludedCounts = await db.ChannelLeagueMappings
            .Where(m => m.Priority < 0)
            .GroupBy(m => m.LeagueId)
            .Select(g => new { LeagueId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.LeagueId, x => x.Count);

        // One query for upcoming event counts + how many have a recording
        // already scheduled (proxy for "has a resolved channel"). Events
        // without recordings + without manual mappings are the coverage gap.
        var upcomingEvents = await db.Events
            .Where(e => e.Monitored)
            .Where(e => e.EventDate > now && e.EventDate <= horizon)
            .GroupBy(e => e.LeagueId)
            .Select(g => new
            {
                LeagueId = g.Key,
                Total = g.Count(),
                WithRecording = g.Count(e => db.DvrRecordings.Any(r => r.EventId == e.Id && r.Status != DvrRecordingStatus.Cancelled && r.Status != DvrRecordingStatus.Failed)),
                WithFallback = g.Count(e => db.DvrRecordings.Any(r => r.EventId == e.Id && r.FallbackChannelIds != null)),
            })
            .ToDictionaryAsync(x => x.LeagueId ?? 0, x => x);

        var leagueRows = leagues.Select(l =>
        {
            channelCounts.TryGetValue(l.Id, out var ch);
            upcomingEvents.TryGetValue(l.Id, out var ev);
            return new
            {
                leagueId = l.Id,
                leagueName = l.Name,
                sport = l.Sport,
                country = l.Country,
                channels = new
                {
                    total = ch?.Total ?? 0,
                    preferred = ch?.Preferred ?? 0,
                    manual = ch?.Manual ?? 0,
                    averageConfidence = ch != null ? Math.Round(ch.AverageConfidence, 1) : 0,
                    excluded = excludedCounts.GetValueOrDefault(l.Id),
                },
                upcomingEvents = new
                {
                    total = ev?.Total ?? 0,
                    withRecording = ev?.WithRecording ?? 0,
                    withFallback = ev?.WithFallback ?? 0,
                    uncovered = (ev?.Total ?? 0) - (ev?.WithRecording ?? 0),
                },
            };
        }).ToList();

        var totals = new
        {
            leagues = leagueRows.Count,
            leaguesWithAnyChannel = leagueRows.Count(r => r.channels.total > 0),
            leaguesWithPreferred = leagueRows.Count(r => r.channels.preferred > 0),
            upcomingEvents = leagueRows.Sum(r => r.upcomingEvents.total),
            eventsWithRecording = leagueRows.Sum(r => r.upcomingEvents.withRecording),
            eventsWithFallback = leagueRows.Sum(r => r.upcomingEvents.withFallback),
            eventsUncovered = leagueRows.Sum(r => r.upcomingEvents.uncovered),
        };

        return Results.Ok(new { generatedAt = now, horizonDays = days, totals, leagues = leagueRows });
    }

    /// <summary>
    /// Replaces a team's ranked channel list. A missing list is a bad
    /// request, so a body with a misspelled key cannot clear the list. An
    /// empty list clears it.
    /// </summary>
    public static async Task<IResult> ReplaceTeamChannelsAsync(
        int teamId, TeamChannelMappingsRequest? request, SportarrDbContext db, ILogger logger)
    {
        if (request?.ChannelIds == null)
            return Results.BadRequest(new { error = "channelIds is required. Send an empty list to clear the team's channels." });

        var team = await db.Teams.FindAsync(teamId);
        if (team == null) return Results.NotFound(new { error = "Team not found" });

        var missing = await TeamChannelRanking.ReplaceAsync(db, teamId, request.ChannelIds);
        if (missing.Count > 0)
            return Results.BadRequest(new { error = "Channel not found", channelIds = missing });

        logger.LogInformation("[IPTV] Team '{Team}' now has {Count} ranked DVR channels",
            team.Name, request.ChannelIds.Distinct().Count());
        return Results.Ok(await TeamChannelRanking.GetAsync(db, teamId));
    }
}

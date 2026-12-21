using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using System.Text.Json;
using Sportarr.Api.Validators;

namespace Sportarr.Api.Endpoints;

public static class DvrEndpoints
{
    public static IEndpointRouteBuilder MapDvrEndpoints(this IEndpointRouteBuilder app)
    {
// Check FFmpeg availability
app.MapGet("/api/dvr/ffmpeg/status", async (DvrRecordingService dvrService) =>
{
    var (available, version, path) = await dvrService.CheckFFmpegAsync();
    return Results.Ok(new { available, version, path });
});

// Get DVR statistics
app.MapGet("/api/dvr/stats", async (SportarrDbContext db) =>
{
    var recordings = await db.DvrRecordings.ToListAsync();

    var stats = new
    {
        totalRecordings = recordings.Count,
        scheduledCount = recordings.Count(r => r.Status == DvrRecordingStatus.Scheduled),
        recordingCount = recordings.Count(r => r.Status == DvrRecordingStatus.Recording),
        completedCount = recordings.Count(r => r.Status == DvrRecordingStatus.Completed),
        importedCount = recordings.Count(r => r.Status == DvrRecordingStatus.Imported),
        importingCount = recordings.Count(r => r.Status == DvrRecordingStatus.Importing),
        failedCount = recordings.Count(r => r.Status == DvrRecordingStatus.Failed),
        cancelledCount = recordings.Count(r => r.Status == DvrRecordingStatus.Cancelled),
        ignoredCount = recordings.Count(r => r.Status == DvrRecordingStatus.Ignored),
        // Bytes sitting in the DVR folders, and only those. Recordings are a
        // separate acquisition path from indexer grabs, so this number never
        // counts a torrent or a usenet download, and those totals never count
        // a recording.
        //
        // A row's FileSize is only written when the recording ends, so an
        // in-flight capture and a failed one both carry null and used to count
        // as nothing. That is how a page could report 0 B while a failed
        // capture held megabytes. Those two states are measured from the file
        // instead; a finished recording is trusted from the row, which keeps
        // this off the disk for the bulk of the list.
        totalStorageUsed = recordings.Sum(r =>
        {
            if (r.Status is DvrRecordingStatus.Recording or DvrRecordingStatus.Failed)
            {
                try
                {
                    if (!string.IsNullOrEmpty(r.OutputPath) && File.Exists(r.OutputPath))
                        return new FileInfo(r.OutputPath).Length;
                }
                catch (IOException) { /* fall through to the recorded size */ }
            }

            // A finished recording's size was trusted from the row whatever
            // had happened to the file since, so a capture that was imported
            // into the library, or simply deleted, went on being counted as
            // bytes sitting in the DVR folders. When the row says where the
            // file is, that is checked.
            if (!string.IsNullOrEmpty(r.OutputPath))
            {
                try
                {
                    return File.Exists(r.OutputPath) ? new FileInfo(r.OutputPath).Length : 0L;
                }
                catch (IOException)
                {
                    return r.FileSize ?? 0L;
                }
            }

            return r.FileSize ?? 0L;
        })
    };

    return Results.Ok(stats);
});

// Get all recordings with optional filtering
app.MapGet("/api/dvr/recordings", async (
    DvrRecordingService dvrService,
    DvrQualityScoreCalculator scoreCalculator,
    ConfigService configService,
    SportarrDbContext db,
    ILogger<Program> logger,
    DvrRecordingStatus? status,
    int? eventId,
    int? channelId,
    DateTime? fromDate,
    DateTime? toDate,
    int? limit) =>
{
    var recordings = await dvrService.GetRecordingsAsync(status, eventId, channelId, fromDate, toDate, limit);
    var responses = recordings.Select(DvrRecordingResponse.FromEntity).ToList();

    // For scheduled recordings, calculate expected scores based on DVR encoding settings in config
    var scheduledResponses = responses.Where(r => r.Status == DvrRecordingStatus.Scheduled).ToList();
    if (scheduledResponses.Any())
    {
        try
        {
            var config = await configService.GetConfigAsync();

            // Build a virtual DvrQualityProfile from config settings
            var dvrProfile = new DvrQualityProfile
            {
                VideoCodec = config.DvrVideoCodec ?? "copy",
                AudioCodec = config.DvrAudioCodec ?? "copy",
                AudioChannels = config.DvrAudioChannels ?? "original",
                AudioBitrate = config.DvrAudioBitrate,
                VideoBitrate = config.DvrVideoBitrate,
                Container = config.DvrContainer ?? "mp4",
                Resolution = "original",
                FrameRate = "original"
            };

            // Get the user's default quality profile for scoring
            var defaultQualityProfile = await db.QualityProfiles.FirstOrDefaultAsync(p => p.IsDefault)
                ?? await db.QualityProfiles.FirstOrDefaultAsync();
            var qualityProfileId = defaultQualityProfile?.Id;

            var estimate = await scoreCalculator.CalculateEstimatedScoresAsync(dvrProfile, qualityProfileId);

            foreach (var response in scheduledResponses)
            {
                response.ExpectedQualityScore = estimate.QualityScore;
                response.ExpectedCustomFormatScore = estimate.CustomFormatScore;
                response.ExpectedTotalScore = estimate.TotalScore;
                response.ExpectedQualityName = estimate.QualityName;
                response.ExpectedFormatDescription = estimate.FormatDescription;
                response.ExpectedMatchedFormats = estimate.MatchedFormats;
            }
        }
        catch (Exception ex)
        {
            // Log but don't fail the request - expected scores are informational
            logger.LogWarning(ex, "[DVR] Failed to calculate expected scores for scheduled recordings");
        }
    }

    return Results.Ok(responses);
});

// Get a single recording
app.MapGet("/api/dvr/recordings/{id:int}", async (int id, DvrRecordingService dvrService) =>
{
    var recording = await dvrService.GetRecordingByIdAsync(id);
    if (recording == null)
        return Results.NotFound();
    return Results.Ok(DvrRecordingResponse.FromEntity(recording));
});

// Schedule a new recording
app.MapPost("/api/dvr/recordings", async (ScheduleDvrRecordingRequest request, DvrRecordingService dvrService, SportarrDbContext db, ILogger<Program> logger) =>
{
    try
    {
        logger.LogInformation("[DVR] Scheduling recording for channel {ChannelId}", request.ChannelId);
        request.IsManual = true;
        // A manual schedule is the user's own action: the acquisition
        // windows never refuse it, so the row is always there. A body flag
        // cannot turn the user's own action into an automatic one.
        request.IsAutomatic = false;
        var recording = await dvrService.ScheduleRecordingAsync(request);
        await PinUserChosenChannelAsync(db, recording!);
        return Results.Created($"/api/dvr/recordings/{recording!.Id}", DvrRecordingResponse.FromEntity(recording!));
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (InvalidOperationException ex)
    {
        // Conflict-policy=Refuse fires this when MaxStreams or
        // DvrMaxConcurrentRecordings would be exceeded. 409 lets
        // the UI render a "conflict" state distinct from generic
        // 4xx so the user can choose to override.
        return Results.Conflict(new { error = ex.Message });
    }
}).WithRequestValidation<ScheduleDvrRecordingRequest>();

// Update a scheduled recording
app.MapPut("/api/dvr/recordings/{id:int}", async (int id, ScheduleDvrRecordingRequest request, DvrRecordingService dvrService) =>
{
    try
    {
        var recording = await dvrService.UpdateRecordingAsync(id, request);
        if (recording == null)
            return Results.NotFound();
        return Results.Ok(DvrRecordingResponse.FromEntity(recording));
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}).WithRequestValidation<ScheduleDvrRecordingRequest>();

app.MapPatch("/api/dvr/recordings/{id:int}/assignment", async (
    int id, DvrAssignmentPatchRequest request, [FromServices] DvrAssignmentService assignmentService,
    CancellationToken cancellationToken) =>
{
    try
    {
        var result = await assignmentService.UpdateAsync(id, request, cancellationToken);
        return result == null ? Results.NotFound() : Results.Ok(result);
    }
    catch (DvrAssignmentConflictException ex)
    {
        return Results.Conflict(new { error = ex.Message });
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}).WithRequestValidation<DvrAssignmentPatchRequest>();

// Delete a recording (defaults to deleting the file on disk too)
app.MapDelete("/api/dvr/recordings/{id:int}", async (int id, DvrRecordingService dvrService, bool? deleteFile) =>
{
    // Default to true - when user deletes a recording, they typically want the file gone too
    // Pass deleteFile=false explicitly to only remove from database (keep file)
    var deleted = await dvrService.DeleteRecordingAsync(id, deleteFile ?? true);
    if (!deleted)
        return Results.NotFound();
    return Results.NoContent();
});

// Start a recording immediately
app.MapPost("/api/dvr/recordings/{id:int}/start", async (int id, DvrRecordingService dvrService, ILogger<Program> logger) =>
{
    logger.LogInformation("[DVR] Starting recording {Id}", id);
    // The user's own start: the late-start acquisition check does not apply.
    var result = await dvrService.StartRecordingAsync(id, manualStart: true);
    if (!result.Success)
    {
        return Results.BadRequest(new { error = result.Error });
    }
    return Results.Ok(new { success = true, processId = result.ProcessId, outputPath = result.OutputPath });
});

// Stop an active recording
app.MapPost("/api/dvr/recordings/{id:int}/stop", async (int id, DvrRecordingService dvrService, ILogger<Program> logger) =>
{
    logger.LogInformation("[DVR] Stopping recording {Id}", id);
    var result = await dvrService.StopRecordingAsync(id);
    if (!result.Success)
    {
        return Results.BadRequest(new { error = result.Error });
    }
    return Results.Ok(new { success = true, fileSize = result.FileSize, durationSeconds = result.DurationSeconds });
});

// Extend a scheduled or running recording. An outside helper can use this
// when it knows that an event runs long.
app.MapPost("/api/dvr/recordings/{id:int}/extend", async (
    int id, HttpContext context, DvrRecordingService dvrService, CancellationToken cancellationToken) =>
{
    var (body, bodyError) = await ReadEndChangeBodyAsync(context.Request, required: true, cancellationToken);
    if (bodyError != null)
        return Results.BadRequest(new { error = bodyError });
    if (!TryReadWholeMinutes(body, "minutes", required: true, out var minutes, out var fieldError))
        return Results.BadRequest(new { error = fieldError });

    var result = await dvrService.ExtendRecordingAsync(id, minutes, DescribeCaller(context), cancellationToken);
    return EndChangeResponse(result);
});

// Finish a scheduled or running recording because the event is over.
app.MapPost("/api/dvr/recordings/{id:int}/finish", async (
    int id, HttpContext context, DvrRecordingService dvrService, CancellationToken cancellationToken) =>
{
    var (body, bodyError) = await ReadEndChangeBodyAsync(context.Request, required: false, cancellationToken);
    if (bodyError != null)
        return Results.BadRequest(new { error = bodyError });
    if (!TryReadWholeMinutes(body, "afterMinutes", required: false, out var afterMinutes, out var fieldError))
        return Results.BadRequest(new { error = fieldError });

    var result = await dvrService.FinishRecordingAsync(id, afterMinutes, DescribeCaller(context), cancellationToken);
    return EndChangeResponse(result);
});

// Cancel a scheduled recording
app.MapPost("/api/dvr/recordings/{id:int}/cancel", async (int id, DvrRecordingService dvrService) =>
{
    var cancelled = await dvrService.CancelRecordingAsync(id);
    if (!cancelled)
        return Results.NotFound();
    return Results.Ok(new { success = true });
});

// Get status of an active recording
app.MapGet("/api/dvr/recordings/{id:int}/status", (int id, DvrRecordingService dvrService) =>
{
    var status = dvrService.GetRecordingStatus(id);
    if (status == null)
        return Results.NotFound(new { error = "Recording not found or not active" });
    return Results.Ok(status);
});

// Get all active recordings
app.MapGet("/api/dvr/active", (DvrRecordingService dvrService) =>
{
    var recordings = dvrService.GetActiveRecordings();
    return Results.Ok(recordings);
});

// Schedule recordings for an event (uses channel-league mappings)
app.MapPost("/api/dvr/events/{eventId:int}/schedule", async (int eventId, DvrRecordingService dvrService, ILogger<Program> logger) =>
{
    try
    {
        logger.LogInformation("[DVR] Scheduling recordings for event {EventId}", eventId);
        var recordings = await dvrService.ScheduleRecordingsForEventAsync(eventId);
        return Results.Ok(new { success = true, recordingsScheduled = recordings.Count });
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// Get DVR status for an event
app.MapGet("/api/events/{eventId:int}/dvr", async (int eventId, EventDvrService eventDvrService) =>
{
    var status = await eventDvrService.GetEventDvrStatusAsync(eventId);
    if (status == null)
        return Results.NotFound(new { error = "Event not found" });
    return Results.Ok(status);
});

// Schedule DVR recording for an event
app.MapPost("/api/events/{eventId:int}/dvr/schedule", async (int eventId, EventDvrService eventDvrService) =>
{
    // A schedule request from the event page is the user's own action and
    // bypasses the league's acquisition windows.
    var recording = await eventDvrService.ScheduleRecordingForEventAsync(eventId, isManual: true);
    if (recording == null)
        return Results.BadRequest(new { error = "Could not schedule recording. Check that the event is monitored, has a future date, and has a channel mapped to its league or one of its teams." });
    return Results.Ok(DvrRecordingResponse.FromEntity(recording));
});

// Cancel DVR recordings for an event
app.MapPost("/api/events/{eventId:int}/dvr/cancel", async (int eventId, EventDvrService eventDvrService) =>
{
    await eventDvrService.CancelRecordingsForEventAsync(eventId);
    return Results.Ok(new { success = true });
});

// iptv-org canonical channel matching. The database is a public
// metadata catalog (Unlicense / CC0) of every TV channel in the
// world keyed by stable "Name.cc" ids. We don't pull their stream
// lists - the user always provides M3U sources - we only use the
// catalog to resolve display name/logo/country and to anchor
// channel identity across provider rebrands.
app.MapPost("/api/iptv/iptv-org/refresh", async (
    IptvOrgSyncService svc,
    CancellationToken ct) =>
{
    var count = await svc.RefreshCacheAsync(ct);
    return Results.Ok(new { success = true, canonicalChannelCount = count });
});

app.MapPost("/api/iptv/iptv-org/match", async (
    IptvOrgSyncService svc,
    bool? overwrite,
    CancellationToken ct) =>
{
    var updated = await svc.MatchUserChannelsAsync(overwriteHighConfidence: overwrite ?? false, ct);
    return Results.Ok(new { success = true, channelsUpdated = updated });
});

// List candidate IPTV channels for an event ranked by confidence,
// blending the metadata API's broadcast assertion (Event.Broadcast)
// with the user's existing channel-league mappings and country
// hints. Frontend uses this to render "Auto-record on..." pickers
// and to surface match-quality warnings before an unattended
// recording fires.
app.MapGet("/api/events/{eventId:int}/channels/candidates", async (
    int eventId,
    EventChannelResolverService resolver,
    CancellationToken ct) =>
{
    var ranked = await resolver.ResolveAsync(eventId, ct);
    return Results.Ok(new { eventId, candidates = ranked });
});

// Import a completed DVR recording to the event library
app.MapPost("/api/dvr/recordings/{recordingId:int}/import", async (int recordingId, EventDvrService eventDvrService, SportarrDbContext db) =>
{
    var outcome = await eventDvrService.ImportCompletedRecordingWithOutcomeAsync(recordingId);
    if (outcome == RecordingImportOutcome.InUse)
        return Results.Conflict(new { error = "This recording is being imported." });
    if (outcome == RecordingImportOutcome.Superseded)
    {
        // A longer piece of the same window was imported instead. The
        // recording's stored message names it, so the reply can too.
        var message = await db.DvrRecordings.AsNoTracking()
            .Where(r => r.Id == recordingId)
            .Select(r => r.ErrorMessage)
            .FirstOrDefaultAsync();
        return Results.Ok(new { success = true, superseded = true, message });
    }
    if (outcome != RecordingImportOutcome.Imported)
        return Results.BadRequest(new { error = "Could not import recording. Check that the recording is completed and has an associated event." });
    return Results.Ok(new { success = true });
});

// Schedule DVR recordings for all upcoming monitored events
app.MapPost("/api/dvr/schedule-upcoming", async (DvrAutoSchedulerService dvrAutoScheduler) =>
{
    var result = await dvrAutoScheduler.ScheduleUpcomingEventsAsync();
    return Results.Ok(new
    {
        success = true,
        eventsChecked = result.EventsChecked,
        recordingsScheduled = result.RecordingsScheduled,
        skippedAlreadyScheduled = result.SkippedAlreadyScheduled,
        skippedNoChannel = result.SkippedNoChannel,
        errors = result.Errors,
        message = $"Scheduled {result.RecordingsScheduled} recordings, {result.SkippedNoChannel} events have no channel mapping"
    });
});

// Re-resolve the channel on scheduled recordings, without waiting for the
// next background pass.
app.MapPost("/api/dvr/reresolve-channels", async (DvrChannelReresolveService reresolveService) =>
{
    var moved = await reresolveService.RunPassAsync();
    return Results.Ok(new
    {
        success = true,
        recordingsMoved = moved,
        message = moved == 0
            ? "No scheduled recording had a better channel available"
            : $"Moved {moved} scheduled recording(s) to a better channel"
    });
});

// Import all completed DVR recordings
app.MapPost("/api/dvr/import-completed", async (EventDvrService eventDvrService) =>
{
    var count = await eventDvrService.ImportAllCompletedRecordingsAsync();
    return Results.Ok(new { success = true, importedCount = count });
});

// ============================================================================
// DVR Quality Profile Endpoints
// ============================================================================
// Note: DVR encoding settings are now stored directly in config (DvrVideoCodec, DvrAudioCodec, etc.)
// The DvrQualityProfile table is no longer used for settings - only for score calculation API

// Detect available hardware acceleration methods
app.MapGet("/api/dvr/hardware-acceleration", async (FFmpegRecorderService ffmpegService) =>
{
    var available = await ffmpegService.DetectHardwareAccelerationAsync();
    return Results.Ok(available);
});

// Check FFmpeg availability and version
app.MapGet("/api/dvr/ffmpeg-status", async (FFmpegRecorderService ffmpegService) =>
{
    var (available, version, path) = await ffmpegService.CheckFFmpegAvailableAsync();
    return Results.Ok(new
    {
        available,
        version,
        path,
        message = available ? "FFmpeg is available" : "FFmpeg not found. Please install FFmpeg."
    });
});

// Calculate estimated scores for a DVR profile (without saving)
// Useful for previewing what scores a profile will produce before creating/updating
// Pass qualityProfileId to get accurate scores based on user's quality profile and custom formats
// NOTE: Accepts partial DvrQualityProfile data - only encoding settings are required for score calculation
app.MapPost("/api/dvr/profiles/calculate-scores", async (HttpRequest request, DvrQualityScoreCalculator scoreCalculator, ILogger<Program> logger, int? qualityProfileId, string? sourceResolution) =>
{
    try
    {
        // Read the request body as JSON
        using var reader = new StreamReader(request.Body);
        var json = await reader.ReadToEndAsync();

        logger.LogDebug("[DVR Score] Received calculate-scores request: qualityProfileId={QualityProfileId}, sourceResolution={SourceResolution}, body={Body}",
            qualityProfileId, sourceResolution, json);

        if (string.IsNullOrWhiteSpace(json))
        {
            logger.LogWarning("[DVR Score] Empty request body received");
            return Results.BadRequest(new { error = "Request body is empty" });
        }

        // Deserialize to DvrQualityProfile (partial data is fine - all properties have defaults)
        var profile = System.Text.Json.JsonSerializer.Deserialize<DvrQualityProfile>(json, new System.Text.Json.JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        if (profile == null)
        {
            logger.LogWarning("[DVR Score] Failed to deserialize profile from body: {Body}", json);
            return Results.BadRequest(new { error = "Invalid profile data" });
        }

        // Set a default name if not provided (required field but not needed for score calculation)
        if (string.IsNullOrEmpty(profile.Name))
        {
            profile.Name = "Score Preview";
        }

        logger.LogDebug("[DVR Score] Parsed profile: VideoCodec={VideoCodec}, AudioCodec={AudioCodec}, AudioChannels={AudioChannels}, Container={Container}",
            profile.VideoCodec, profile.AudioCodec, profile.AudioChannels, profile.Container);

        var estimate = await scoreCalculator.CalculateEstimatedScoresAsync(profile, qualityProfileId, sourceResolution);

        logger.LogDebug("[DVR Score] Calculated scores: QualityScore={QScore}, CFScore={CFScore}, Total={Total}, QualityName={QualityName}",
            estimate.QualityScore, estimate.CustomFormatScore, estimate.TotalScore, estimate.QualityName);

        return Results.Ok(new
        {
            qualityScore = estimate.QualityScore,
            customFormatScore = estimate.CustomFormatScore,
            totalScore = estimate.TotalScore,
            qualityName = estimate.QualityName,
            formatDescription = estimate.FormatDescription,
            syntheticTitle = estimate.SyntheticTitle,
            matchedFormats = estimate.MatchedFormats
        });
    }
    catch (System.Text.Json.JsonException ex)
    {
        logger.LogError(ex, "[DVR Score] JSON parsing error");
        return Results.BadRequest(new { error = $"Invalid JSON: {ex.Message}" });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[DVR Score] Error calculating scores");
        return Results.Problem($"Error calculating scores: {ex.Message}");
    }
});

// Compare a DVR profile with an indexer release to see which is better quality
// Pass qualityProfileId to get accurate scoring based on user's quality profile and custom formats
app.MapPost("/api/dvr/profiles/compare", async (HttpRequest request, DvrQualityScoreCalculator scoreCalculator) =>
{
    // Expected body: { profile, indexerQualityScore, indexerCustomFormatScore, indexerQuality, qualityProfileId? }
    using var reader = new StreamReader(request.Body);
    var json = await reader.ReadToEndAsync();
    var body = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);

    if (!body.TryGetProperty("profile", out var profileJson))
        return Results.BadRequest(new { error = "Missing 'profile' in request body" });

    var profile = System.Text.Json.JsonSerializer.Deserialize<DvrQualityProfile>(profileJson.GetRawText());
    if (profile == null)
        return Results.BadRequest(new { error = "Invalid profile data" });

    var indexerQualityScore = body.TryGetProperty("indexerQualityScore", out var qs) ? qs.GetInt32() : 0;
    var indexerCfScore = body.TryGetProperty("indexerCustomFormatScore", out var cfs) ? cfs.GetInt32() : 0;
    var indexerQuality = body.TryGetProperty("indexerQuality", out var q) ? q.GetString() ?? "Unknown" : "Unknown";
    int? qualityProfileId = body.TryGetProperty("qualityProfileId", out var qpId) ? qpId.GetInt32() : null;

    var comparison = await scoreCalculator.CompareWithIndexerReleaseAsync(profile, indexerQualityScore, indexerCfScore, indexerQuality, qualityProfileId);
    return Results.Ok(comparison);
});

// Get DVR settings from config
// Captures left behind by a recording that failed. A failed recording keeps
// whatever it managed to write, and that file is hidden while it is being
// written, so nothing in the UI showed it and nobody could reclaim the space.
// This is the DVR equivalent of a failed download sitting in Activity.
app.MapGet("/api/dvr/recordings/failed-captures", async (SportarrDbContext db) =>
{
    var failed = await db.DvrRecordings
        .AsNoTracking()
        .Include(r => r.Event)
        .Include(r => r.Channel)
        .Where(r => r.Status == DvrRecordingStatus.Failed && r.OutputPath != null)
        .OrderByDescending(r => r.LastUpdated ?? r.Created)
        .ToListAsync();

    var orphans = failed
        .Select(r =>
        {
            long size = 0;
            var exists = false;
            try
            {
                if (File.Exists(r.OutputPath))
                {
                    exists = true;
                    size = new FileInfo(r.OutputPath!).Length;
                }
            }
            catch (IOException) { /* an unreadable file is reported as missing */ }

            return new
            {
                r.Id,
                r.Title,
                r.EventId,
                EventTitle = r.Event?.Title,
                ChannelName = r.Channel?.Name,
                r.OutputPath,
                r.ErrorMessage,
                r.ScheduledStart,
                FileExists = exists,
                FileSize = size,
            };
        })
        .Where(r => r.FileExists)
        .ToList();

    return Results.Ok(orphans);
});

// Where recordings actually land right now. An empty Recording Path does not
// mean one fixed place: it means the roomiest accessible root folder at the
// moment a recording starts, which can differ between recordings and is
// invisible to the user. This reports the resolved answer so the settings page
// can show it instead of leaving people to guess.
app.MapGet("/api/dvr/settings/effective-path", async (
    ConfigService configService,
    SportarrDbContext db,
    DiskSpaceService diskSpaceService) =>
{
    var config = await configService.GetConfigAsync();
    var configured = (config.DvrRecordingPath ?? string.Empty).Trim();

    if (!string.IsNullOrEmpty(configured))
    {
        var accessible = Directory.Exists(configured);
        return Results.Ok(new
        {
            path = configured,
            source = "configured",
            accessible,
            warning = accessible
                ? null
                : "This path does not exist yet. Sportarr creates it when a recording starts, and fails the recording if it cannot.",
        });
    }

    var rootFolders = await RootFolderLoader.LoadAsync(db, diskSpaceService);
    var chosen = rootFolders
        .Where(rf => rf.Accessible)
        .OrderByDescending(rf => rf.FreeSpace)
        .FirstOrDefault();

    if (chosen == null)
    {
        return Results.Ok(new
        {
            path = (string?)null,
            source = "none",
            accessible = false,
            warning = "Recording is not possible yet. No Recording Path is set and no accessible root folder exists, " +
                      "so there is nowhere durable to record. Set a path here, or add a root folder in Media Management.",
        });
    }

    return Results.Ok(new
    {
        path = chosen.Path,
        source = "rootFolder",
        accessible = true,
        warning = rootFolders.Count(rf => rf.Accessible) > 1
            ? "Recording Path is empty, so each recording goes to whichever root folder has the most free space at the time. Set a path to keep them together."
            : null,
    });
});

app.MapGet("/api/dvr/settings", async (ConfigService configService) =>
{
    var config = await configService.GetConfigAsync();
    return Results.Ok(new
    {
        defaultProfileId = config.DvrDefaultProfileId,
        recordingPath = config.DvrRecordingPath,
        trustedNetworks = config.IptvTrustedNetworks,
        fileNamingPattern = config.DvrFileNamingPattern,
        prePaddingMinutes = config.DvrPrePaddingMinutes,
        postPaddingMinutes = config.DvrPostPaddingMinutes,
        maxConcurrentRecordings = config.DvrMaxConcurrentRecordings,
        simultaneousChannels = config.DvrSimultaneousChannels,
        conflictPolicy = config.DvrConflictPolicy,
        deleteAfterImport = config.DvrDeleteAfterImport,
        replaceRecordingsWithIndexerReleases = config.DvrReplaceRecordingsWithIndexerReleases,
        indexerConflictPolicy = DvrIndexerChoice.NormalizePolicy(config.DvrIndexerConflictPolicy),
        recordingRetentionDays = config.DvrRecordingRetentionDays,
        keepLastRecordingsPerLeague = config.DvrKeepLastRecordingsPerLeague,
        hardwareAcceleration = config.DvrHardwareAcceleration,
        ffmpegPath = config.DvrFfmpegPath,
        postRecordingCommand = config.DvrPostRecordingCommand,
        overtimeGuardEnabled = config.DvrOvertimeGuardEnabled,
        overtimeMaxExtensionMinutes = config.DvrOvertimeMaxExtensionMinutes,
        earlyFinishGuardEnabled = config.DvrEarlyFinishGuardEnabled,
        earlyFinishBufferMinutes = Math.Clamp(config.DvrEarlyFinishBufferMinutes, 0, 60),
        unrecordedWarningHours = Math.Clamp(config.DvrUnrecordedWarningHours, 1, 72),
        motorsportSeriesTimingEnabled = config.DvrMotorsportSeriesTimingEnabled,
        reresolveChannelsEnabled = config.DvrReresolveChannelsEnabled,
        reresolveLockMinutes = config.DvrReresolveLockMinutes,
        reresolveMinImprovement = config.DvrReresolveMinImprovement,
        refreshChannelsBeforeRecordings = config.DvrRefreshChannelsBeforeRecordings,
        enableReconnect = config.DvrEnableReconnect,
        maxReconnectAttempts = config.DvrMaxReconnectAttempts,
        // Values stored before the 5-300 clamp existed display as the
        // effective value the recorder uses.
        reconnectDelaySeconds = Math.Clamp(config.DvrReconnectDelaySeconds, 5, 300),
        readTimeoutSeconds = config.DvrReadTimeoutSeconds,
        loopDetectionEnabled = config.DvrLoopDetectionEnabled,
        // Catchup settings
        useCatchupWhenAvailable = config.DvrUseCatchupWhenAvailable,
        catchupReadyGraceMinutes = config.DvrCatchupReadyGraceMinutes,
        catchupTimeshiftMode = config.DvrCatchupTimeshiftMode,
        catchupBackfillHours = config.DvrCatchupBackfillHours,
        // Encoding settings (direct config, not profile-based)
        videoCodec = config.DvrVideoCodec,
        audioCodec = config.DvrAudioCodec,
        audioChannels = config.DvrAudioChannels,
        audioBitrate = config.DvrAudioBitrate,
        videoBitrate = config.DvrVideoBitrate,
        container = config.DvrContainer
    });
});

// Update DVR settings
app.MapPut("/api/dvr/settings", async (HttpRequest request, ConfigService configService) =>
{
    using var reader = new StreamReader(request.Body);
    var json = await reader.ReadToEndAsync();
    JsonElement settings;
    try
    {
        settings = JsonSerializer.Deserialize<JsonElement>(json);
    }
    catch (JsonException)
    {
        return Results.BadRequest(new { error = "DVR settings must be a JSON object." });
    }

    if (settings.ValueKind != JsonValueKind.Object)
        return Results.BadRequest(new { error = "DVR settings must be a JSON object." });

    var hasEarlyFinishGuard = settings.TryGetProperty("earlyFinishGuardEnabled", out var earlyFinishGuard);
    if (hasEarlyFinishGuard && earlyFinishGuard.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        return Results.BadRequest(new { error = "earlyFinishGuardEnabled must be a boolean." });

    var hasEarlyFinishBuffer = settings.TryGetProperty("earlyFinishBufferMinutes", out var earlyFinishBuffer);
    var earlyFinishBufferMinutes = 0;
    if (hasEarlyFinishBuffer && (earlyFinishBuffer.ValueKind != JsonValueKind.Number ||
        !earlyFinishBuffer.TryGetInt32(out earlyFinishBufferMinutes)))
        return Results.BadRequest(new { error = "earlyFinishBufferMinutes must be an integer." });

    var hasUnrecordedHours = settings.TryGetProperty("unrecordedWarningHours", out var unrecordedHours);
    var unrecordedWarningHours = 0;
    if (hasUnrecordedHours && (unrecordedHours.ValueKind != JsonValueKind.Number ||
        !unrecordedHours.TryGetInt32(out unrecordedWarningHours)))
        return Results.BadRequest(new { error = "unrecordedWarningHours must be an integer." });

    var hasSeriesTiming = settings.TryGetProperty("motorsportSeriesTimingEnabled", out var seriesTiming);
    if (hasSeriesTiming && seriesTiming.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        return Results.BadRequest(new { error = "motorsportSeriesTimingEnabled must be a boolean." });

    var hasIndexerConflictPolicy = settings.TryGetProperty("indexerConflictPolicy", out var indexerConflictPolicy);
    if (hasIndexerConflictPolicy && (indexerConflictPolicy.ValueKind != JsonValueKind.String ||
        indexerConflictPolicy.GetString() is not (DvrIndexerChoice.AskPolicy or DvrIndexerChoice.KeepBetterPolicy)))
        return Results.BadRequest(new { error = "indexerConflictPolicy must be Ask or KeepBetter." });

    var config = await configService.GetConfigAsync();

    if (hasIndexerConflictPolicy)
        config.DvrIndexerConflictPolicy = indexerConflictPolicy.GetString()!;
    if (settings.TryGetProperty("defaultProfileId", out var defaultProfileId))
        config.DvrDefaultProfileId = defaultProfileId.GetInt32();
    if (settings.TryGetProperty("recordingPath", out var recordingPath))
        config.DvrRecordingPath = recordingPath.GetString() ?? "";
    if (settings.TryGetProperty("trustedNetworks", out var trustedNetworks))
        config.IptvTrustedNetworks = trustedNetworks.GetString() ?? "";
    if (settings.TryGetProperty("fileNamingPattern", out var pattern))
        config.DvrFileNamingPattern = pattern.GetString() ?? "{Title} - {Date}";
    if (settings.TryGetProperty("prePaddingMinutes", out var prePadding))
        config.DvrPrePaddingMinutes = prePadding.GetInt32();
    if (settings.TryGetProperty("postPaddingMinutes", out var postPadding))
        config.DvrPostPaddingMinutes = postPadding.GetInt32();
    if (settings.TryGetProperty("maxConcurrentRecordings", out var maxConcurrent))
        config.DvrMaxConcurrentRecordings = maxConcurrent.GetInt32();
    if (settings.TryGetProperty("simultaneousChannels", out var simultaneousChannels))
        // Clamp: 1 = preferred channel only (default); a runaway value
        // would burn every tuner slot on one event.
        config.DvrSimultaneousChannels = Math.Clamp(simultaneousChannels.GetInt32(), 1, 5);
    if (settings.TryGetProperty("conflictPolicy", out var conflictPolicyJson))
    {
        var v = conflictPolicyJson.GetString();
        // Whitelist - reject unknown policy strings to keep the
        // service-side switch deterministic.
        config.DvrConflictPolicy = v switch
        {
            "Refuse" or "Queue" or "Preempt" => v!,
            _ => "Refuse"
        };
    }
    if (settings.TryGetProperty("deleteAfterImport", out var deleteAfter))
        config.DvrDeleteAfterImport = deleteAfter.GetBoolean();
    if (settings.TryGetProperty("replaceRecordingsWithIndexerReleases", out var replaceRecordings))
        config.DvrReplaceRecordingsWithIndexerReleases = replaceRecordings.GetBoolean();
    if (settings.TryGetProperty("recordingRetentionDays", out var retention))
        config.DvrRecordingRetentionDays = retention.GetInt32();
    if (settings.TryGetProperty("keepLastRecordingsPerLeague", out var keepLast))
        config.DvrKeepLastRecordingsPerLeague = Math.Max(0, keepLast.GetInt32());
    if (settings.TryGetProperty("hardwareAcceleration", out var hwAccel))
        config.DvrHardwareAcceleration = hwAccel.GetInt32();
    if (settings.TryGetProperty("ffmpegPath", out var ffmpegPath))
        config.DvrFfmpegPath = ffmpegPath.GetString() ?? "";
    if (settings.TryGetProperty("postRecordingCommand", out var postRecordingCommand))
        config.DvrPostRecordingCommand = postRecordingCommand.GetString() ?? "";

    if (settings.TryGetProperty("overtimeGuardEnabled", out var overtimeGuardEnabled))
        config.DvrOvertimeGuardEnabled = overtimeGuardEnabled.GetBoolean();

    if (settings.TryGetProperty("overtimeMaxExtensionMinutes", out var overtimeMaxExtensionMinutes))
        config.DvrOvertimeMaxExtensionMinutes = Math.Clamp(overtimeMaxExtensionMinutes.GetInt32(), 0, 360);

    if (hasEarlyFinishGuard)
        config.DvrEarlyFinishGuardEnabled = earlyFinishGuard.GetBoolean();
    if (hasEarlyFinishBuffer)
        config.DvrEarlyFinishBufferMinutes = Math.Clamp(earlyFinishBufferMinutes, 0, 60);
    if (hasUnrecordedHours)
        config.DvrUnrecordedWarningHours = Math.Clamp(unrecordedWarningHours, 1, 72);
    if (hasSeriesTiming)
        config.DvrMotorsportSeriesTimingEnabled = seriesTiming.GetBoolean();

    if (settings.TryGetProperty("reresolveChannelsEnabled", out var reresolveEnabled))
        config.DvrReresolveChannelsEnabled = reresolveEnabled.GetBoolean();
    if (settings.TryGetProperty("reresolveLockMinutes", out var reresolveLock))
        // Floor of 5 minutes. The channel must settle before the recorder
        // opens the stream.
        config.DvrReresolveLockMinutes = Math.Clamp(reresolveLock.GetInt32(), 5, 720);
    if (settings.TryGetProperty("reresolveMinImprovement", out var reresolveMargin))
        // Floor of 1 point. A zero margin lets two equal channels swap on
        // every pass.
        config.DvrReresolveMinImprovement = Math.Clamp(reresolveMargin.GetInt32(), 1, 50);
    if (settings.TryGetProperty("refreshChannelsBeforeRecordings", out var refreshBefore))
        config.DvrRefreshChannelsBeforeRecordings = refreshBefore.GetBoolean();
    if (settings.TryGetProperty("enableReconnect", out var enableReconnect))
        config.DvrEnableReconnect = enableReconnect.GetBoolean();
    if (settings.TryGetProperty("maxReconnectAttempts", out var maxReconnect))
        config.DvrMaxReconnectAttempts = maxReconnect.GetInt32();
    if (settings.TryGetProperty("reconnectDelaySeconds", out var reconnectDelay))
        // Clamped on save so the page never shows a value the recorder
        // would silently correct.
        config.DvrReconnectDelaySeconds = Math.Clamp(reconnectDelay.GetInt32(), 5, 300);
    if (settings.TryGetProperty("readTimeoutSeconds", out var readTimeout))
        // 0 disables the ffmpeg-level read timeout. The cap matches the DVR
        // watchdog's two-minute no-growth kill, which makes any larger value
        // a dead letter.
        config.DvrReadTimeoutSeconds = Math.Clamp(readTimeout.GetInt32(), 0, 120);
    if (settings.TryGetProperty("loopDetectionEnabled", out var loopDetection))
        config.DvrLoopDetectionEnabled = loopDetection.GetBoolean();

    // Catchup settings
    if (settings.TryGetProperty("useCatchupWhenAvailable", out var useCatchup))
        config.DvrUseCatchupWhenAvailable = useCatchup.GetBoolean();
    if (settings.TryGetProperty("catchupReadyGraceMinutes", out var catchupGrace))
        config.DvrCatchupReadyGraceMinutes = catchupGrace.GetInt32();
    if (settings.TryGetProperty("catchupTimeshiftMode", out var catchupModeJson))
    {
        var v = catchupModeJson.GetString();
        // Whitelist - same determinism rationale as DvrConflictPolicy.
        config.DvrCatchupTimeshiftMode = v switch
        {
            "auto" or "path" or "php" => v!,
            _ => "auto"
        };
    }
    if (settings.TryGetProperty("catchupBackfillHours", out var catchupBackfill))
        config.DvrCatchupBackfillHours = catchupBackfill.GetInt32();

    // Encoding settings (direct config, not profile-based)
    if (settings.TryGetProperty("videoCodec", out var videoCodec))
        config.DvrVideoCodec = videoCodec.GetString() ?? "copy";
    if (settings.TryGetProperty("audioCodec", out var audioCodec))
        config.DvrAudioCodec = audioCodec.GetString() ?? "copy";
    if (settings.TryGetProperty("audioChannels", out var audioChannels))
        config.DvrAudioChannels = audioChannels.GetString() ?? "original";
    if (settings.TryGetProperty("audioBitrate", out var audioBitrate))
        config.DvrAudioBitrate = audioBitrate.GetInt32();
    if (settings.TryGetProperty("videoBitrate", out var videoBitrate))
        config.DvrVideoBitrate = videoBitrate.GetInt32();
    if (settings.TryGetProperty("container", out var container))
        config.DvrContainer = container.GetString() ?? "mp4";

    await configService.SaveConfigAsync(config);

    return Results.Ok(new { success = true });
});

        return app;
    }

    private const int MaxEndChangeBodyBytes = 4096;

    /// <summary>
    /// Read the small JSON object that the extend and finish calls take.
    /// An empty body is allowed only when the body is optional.
    /// </summary>
    private static async Task<(JsonElement? Body, string? Error)> ReadEndChangeBodyAsync(
        HttpRequest request, bool required, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxEndChangeBodyBytes)
                return (null, "The request body is too large.");
            buffer.Write(chunk, 0, read);
        }

        if (buffer.Length == 0 || buffer.ToArray().All(b => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            return required ? (null, "A JSON body is required.") : (null, null);

        try
        {
            using var document = JsonDocument.Parse(buffer.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return (null, "The request body must be a JSON object.");
            return (document.RootElement.Clone(), null);
        }
        catch (JsonException)
        {
            return (null, "The request body is not valid JSON.");
        }
    }

    /// <summary>
    /// Read a whole number of minutes from the body. A missing optional
    /// field gives 0. The service checks the range.
    /// </summary>
    private static bool TryReadWholeMinutes(JsonElement? body, string name, bool required,
        out int minutes, out string? error)
    {
        minutes = 0;
        error = null;
        JsonElement value = default;
        var found = false;
        if (body.HasValue)
        {
            foreach (var property in body.Value.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    found = true;
                    break;
                }
            }
        }

        if (!found)
        {
            if (!required)
                return true;
            error = $"{name} is required.";
            return false;
        }
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out minutes))
        {
            error = $"{name} must be a whole number.";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Name the caller for the log. The app has one user, so the sign-in
    /// method is enough to tell a script with an API key from the UI. A
    /// forms login comes as a "Session" identity from the session cookie,
    /// or as a "Forms" identity from the cookie scheme.
    /// </summary>
    internal static string DescribeCaller(HttpContext context)
    {
        var identity = context.User?.Identity;
        if (identity?.IsAuthenticated != true)
            return "unknown";
        return identity.AuthenticationType switch
        {
            "Session" or "Forms" => "forms login",
            "ApiKey" => "API key",
            "Basic" => "basic login",
            "NoAuth" => "no authentication",
            var other => other ?? identity.Name ?? "unknown",
        };
    }

    private static IResult EndChangeResponse(DvrEndChangeResult result)
    {
        static DateTime? Utc(DateTime? value) => value.HasValue && value.Value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc)
            : value?.ToUniversalTime();

        return result.Outcome switch
        {
            DvrEndChangeOutcome.Changed => Results.Ok(new
            {
                success = true,
                status = result.Status?.ToString(),
                previousEnd = Utc(result.PreviousEnd),
                scheduledEnd = Utc(result.ScheduledEnd),
                finishAt = Utc(result.FinishAt),
                appliedMinutes = result.AppliedMinutes,
                totalExtensionMinutes = result.TotalExtensionMinutes,
                extensionCapMinutes = result.ExtensionCapMinutes,
            }),
            DvrEndChangeOutcome.Invalid => Results.BadRequest(new { error = result.Error }),
            DvrEndChangeOutcome.NotFound => Results.NotFound(new { error = result.Error }),
            DvrEndChangeOutcome.CapReached => Results.Conflict(new
            {
                error = result.Error,
                capReached = true,
                scheduledEnd = Utc(result.ScheduledEnd),
                totalExtensionMinutes = result.TotalExtensionMinutes,
                extensionCapMinutes = result.ExtensionCapMinutes,
            }),
            _ => Results.Conflict(new { error = result.Error }),
        };
    }

    // Only this endpoint takes a channel the user picked. Automatic and
    // event-based scheduling call the service directly and stay unpinned.
    internal static async Task PinUserChosenChannelAsync(SportarrDbContext db, DvrRecording recording)
    {
        recording.ChannelPinned = true;
        await db.SaveChangesAsync();
    }
}

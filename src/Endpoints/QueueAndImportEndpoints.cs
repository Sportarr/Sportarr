using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Data;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;
using Sportarr.Api.Models.Requests;
using Sportarr.Api.Services;
using Sportarr.Api.Validators;

namespace Sportarr.Api.Endpoints;

public static class QueueAndImportEndpoints
{
    public static IEndpointRouteBuilder MapQueueAndImportEndpoints(this IEndpointRouteBuilder app)
    {
// API: Download Queue Management
app.MapGet("/api/queue", async (SportarrDbContext db) =>
{
    // Activity/Queue page: Show items that haven't been imported yet,
    // PLUS recently imported items (last 30 seconds) so frontend can detect the state change
    // and show "Imported" notification before the item disappears from queue
    var recentlyImportedCutoff = DateTime.UtcNow.AddSeconds(-30);
    var queue = await db.DownloadQueue
        .AsNoTracking()
        .Include(dq => dq.Event)
        .Include(dq => dq.DownloadClient)
        .Where(dq => dq.Status != DownloadStatus.Imported ||
                     (dq.Status == DownloadStatus.Imported && dq.ImportedAt > recentlyImportedCutoff))
        .OrderByDescending(dq => dq.Added)
        .ToListAsync();

    // Map to response format with clean Event serialization
    // The Event model has [JsonPropertyName] attributes for Sportarr API deserialization
    // which conflict with frontend expectations (strEvent vs title)
    var response = queue.Select(dq => new
    {
        dq.Id,
        dq.EventId,
        // Map Event to clean format without Sportarr API JsonPropertyName attributes
        Event = dq.Event != null ? new
        {
            dq.Event.Id,
            ExternalId = dq.Event.ExternalId,
            Title = dq.Event.Title,
            Sport = dq.Event.Sport,
            dq.Event.LeagueId,
            dq.Event.Season,
            dq.Event.SeasonNumber,
            dq.Event.EpisodeNumber,
            dq.Event.EventDate,
            dq.Event.Monitored,
            dq.Event.HasFile
        } : null,
        dq.Title,
        dq.DownloadId,
        dq.DownloadClientId,
        DownloadClient = dq.DownloadClient != null ? new
        {
            dq.DownloadClient.Id,
            dq.DownloadClient.Name,
            dq.DownloadClient.PostImportCategory
        } : null,
        dq.Status,
        dq.Quality,
        dq.Size,
        dq.Downloaded,
        dq.Progress,
        CanRetryImport = PackImportBoundary.CanRetryImport(dq),
        CanImportAnyway = ManualQueueImportPolicy.CanImportAnyway(dq),
        CanChooseVideo = ManualQueueImportPolicy.CanChooseVideo(dq),
        dq.TimeRemaining,
        dq.ErrorMessage,
        dq.StatusMessages,
        dq.Added,
        dq.LastUpdate,
        dq.LastProgressAt,
        dq.CompletedAt,
        dq.ImportedAt,
        dq.RetryCount,
        dq.Indexer,
        dq.Protocol,
        dq.TorrentInfoHash,
        dq.QualityScore,
        dq.CustomFormatScore,
        dq.Part
    });

    return Results.Ok(response);
});

// API: Activity counts (lightweight endpoint for sidebar badges)
app.MapGet("/api/activity/counts", async (SportarrDbContext db) =>
{
    // Count active queue items (not imported)
    var queueCount = await db.DownloadQueue
        .AsNoTracking()
        .Where(dq => dq.Status != DownloadStatus.Imported)
        .CountAsync();

    // Count pending imports ("No match found" / manual-import rows). Only the ones
    // still awaiting action (Status == Pending) — which is exactly what GET
    // /api/pending-imports returns and what the Activity > Queue tab shows. Accepted
    // imports stay in the table as Status == Completed (and Importing/Rejected linger
    // too); counting all of them inflated the sidebar badge with rows the user can't
    // see or remove (the reported "queue is empty but the badge still shows 257").
    var pendingImportCount = await db.PendingImports
        .Where(pi => pi.Status == PendingImportStatus.Pending)
        .CountAsync();

    // Count blocklist items
    var blocklistCount = await db.Blocklist.CountAsync();

    return Results.Ok(new
    {
        queueCount,
        pendingImportCount,
        blocklistCount
    });
});

app.MapGet("/api/queue/{id:int}", async (int id, SportarrDbContext db) =>
{
    var dq = await db.DownloadQueue
        .AsNoTracking()
        .Include(dq => dq.Event)
        .Include(dq => dq.DownloadClient)
        .FirstOrDefaultAsync(dq => dq.Id == id);

    if (dq is null) return Results.NotFound();

    // Map to response format with clean Event serialization
    var response = new
    {
        dq.Id,
        dq.EventId,
        Event = dq.Event != null ? new
        {
            dq.Event.Id,
            ExternalId = dq.Event.ExternalId,
            Title = dq.Event.Title,
            Sport = dq.Event.Sport,
            dq.Event.LeagueId,
            dq.Event.Season,
            dq.Event.SeasonNumber,
            dq.Event.EpisodeNumber,
            dq.Event.EventDate,
            dq.Event.Monitored,
            dq.Event.HasFile
        } : null,
        dq.Title,
        dq.DownloadId,
        dq.DownloadClientId,
        DownloadClient = dq.DownloadClient != null ? new
        {
            dq.DownloadClient.Id,
            dq.DownloadClient.Name,
            dq.DownloadClient.PostImportCategory
        } : null,
        dq.Status,
        dq.Quality,
        dq.Size,
        dq.Downloaded,
        dq.Progress,
        CanRetryImport = PackImportBoundary.CanRetryImport(dq),
        CanImportAnyway = ManualQueueImportPolicy.CanImportAnyway(dq),
        CanChooseVideo = ManualQueueImportPolicy.CanChooseVideo(dq),
        dq.TimeRemaining,
        dq.ErrorMessage,
        dq.StatusMessages,
        dq.Added,
        dq.LastUpdate,
        dq.LastProgressAt,
        dq.CompletedAt,
        dq.ImportedAt,
        dq.RetryCount,
        dq.Indexer,
        dq.Protocol,
        dq.TorrentInfoHash,
        dq.QualityScore,
        dq.CustomFormatScore
    };

    return Results.Ok(response);
});

app.MapDelete("/api/queue/{id:int}", async (
    int id,
    string removalMethod,
    string blocklistAction,
    QueueRemovalService queueRemovalService) =>
{
    var result = await queueRemovalService.RemoveAsync(id, removalMethod, blocklistAction);
    return result.StatusCode switch
    {
        404 => Results.NotFound(),
        400 => Results.BadRequest(result.ErrorMessage),
        409 => Results.Conflict(new { error = result.ErrorMessage }),
        // The row went but the client would not confirm the deletion. Say so
        // rather than returning a bare success for a download still running.
        200 => Results.Ok(new { warning = result.ErrorMessage }),
        _ => Results.NoContent(),
    };
});


// API: Queue Operations - Pause Download
app.MapPost("/api/queue/{id:int}/pause", async (int id, SportarrDbContext db, DownloadClientService downloadClientService) =>
{
    var item = await db.DownloadQueue
        .Include(dq => dq.DownloadClient)
        .FirstOrDefaultAsync(dq => dq.Id == id);

    if (item is null) return Results.NotFound();
    if (item.DownloadClient is null) return Results.BadRequest("No download client assigned");

    // Pause in download client
    var success = await downloadClientService.PauseDownloadAsync(item.DownloadClient, item.DownloadId);

    if (success)
    {
        item.Status = DownloadStatus.Paused;
        item.LastUpdate = DateTime.UtcNow;
        await db.SaveChangesAsync();
        // The row holds its download client. Send only the id and the status,
        // so the client password and API key stay on the server.
        return Results.Ok(new { item.Id, item.Status });
    }

    return Results.StatusCode(500);
});

// API: Queue Operations - Resume Download
app.MapPost("/api/queue/{id:int}/resume", async (int id, SportarrDbContext db, DownloadClientService downloadClientService) =>
{
    var item = await db.DownloadQueue
        .Include(dq => dq.DownloadClient)
        .FirstOrDefaultAsync(dq => dq.Id == id);

    if (item is null) return Results.NotFound();
    if (item.DownloadClient is null) return Results.BadRequest("No download client assigned");

    // Resume in download client
    var success = await downloadClientService.ResumeDownloadAsync(item.DownloadClient, item.DownloadId);

    if (success)
    {
        item.Status = DownloadStatus.Downloading;
        item.LastUpdate = DateTime.UtcNow;
        await db.SaveChangesAsync();
        // Only the id and the status. The row holds the client secrets.
        return Results.Ok(new { item.Id, item.Status });
    }

    return Results.StatusCode(500);
});

// API: Queue Operations - Force Import
app.MapPost("/api/queue/{id:int}/import", async (int id, SportarrDbContext db, FileImportService fileImportService, ILogger<Program> logger, [FromServices] DownloadOwnershipCoordinator coordinator) =>
{
    using var decision = await coordinator.WaitForExternalDecisionAsync(coordinator.UserActionWait);
    if (decision == null)
        return Results.Conflict(new { error = "A download is being processed. Try again when processing finishes." });

    var item = await db.DownloadQueue
        .Include(dq => dq.Event)
        .Include(dq => dq.DownloadClient)
        .FirstOrDefaultAsync(dq => dq.Id == id);

    if (item is null) return Results.NotFound();

    try
    {
        item.Status = DownloadStatus.Importing;
        item.LastUpdate = DateTime.UtcNow;
        await db.SaveChangesAsync();

        // The import service owns the terminal state. Stamping it again here
        // replaced the import history's timestamp with a slightly later one,
        // and reported a rejected import as a success.
        var result = await fileImportService.ImportDownloadAsync(item);
        await db.SaveChangesAsync();

        if (result == null)
        {
            logger.LogInformation("[QUEUE] Import rejected for queue item {Id}: {Title} - {Reason}",
                item.Id, item.Title, item.ErrorMessage);
            return Results.BadRequest(new { error = item.ErrorMessage ?? "Import was rejected" });
        }

        // Only the id and the status. The row holds the client secrets.
        return Results.Ok(new { item.Id, item.Status });
    }
    catch (Exception ex)
    {
        item.Status = DownloadStatus.Failed;
        item.ErrorMessage = $"Import failed: {ex.Message}";
        await db.SaveChangesAsync();
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapManualQueueImportEndpoint();

// API: Queue Operations - Retry Import (for failed imports)
app.MapPost("/api/queue/{id:int}/retry", async (int id, SportarrDbContext db, FileImportService fileImportService, ILogger<Program> logger, IServiceProvider services, DownloadClientService downloadClientService, [FromServices] DownloadOwnershipCoordinator coordinator) =>
{
    var item = await db.DownloadQueue
        .Include(dq => dq.Event)
        .Include(dq => dq.DownloadClient)
        .FirstOrDefaultAsync(dq => dq.Id == id);

    if (item is null) return Results.NotFound(new { error = "Queue item not found" });

    using var decision = await coordinator.WaitForExternalDecisionAsync(coordinator.UserActionWait);
    if (decision == null)
        return Results.Conflict(new { error = "A download is being processed. Try again when processing finishes." });
    await db.Entry(item).ReloadAsync();
    if (db.Entry(item).State == EntityState.Detached) return Results.NotFound();

    var heldPackMember = PackImportBoundary.IsHeld(item);
    if (item.Status != DownloadStatus.Failed && !heldPackMember)
    {
        return Results.BadRequest(new { error = $"Cannot retry import - item status is {item.Status}, not Failed" });
    }

    // Check if download is complete (has progress of 100%)
    if (!PackImportBoundary.CanRetryImport(item))
    {
        return Results.BadRequest(new { error = "Cannot retry import - download is not complete" });
    }

    logger.LogInformation("Retrying import for queue item {Id}: {Title}", item.Id, item.Title);

    try
    {
        if (!heldPackMember)
        {
            item.Status = DownloadStatus.Importing;
            item.LastUpdate = DateTime.UtcNow;
            item.ErrorMessage = null;
            item.RetryCount = (item.RetryCount ?? 0) + 1;
            await db.SaveChangesAsync();
        }

        // Attempt import. The import service marks the terminal state,
        // including clearing the error this retry was started for.
        var result = item.IsPack
            ? await fileImportService.ImportCompletedPackAsync(item,
                () => new CompletedDownloadCleanup(services, logger).RunAsync(item, downloadClientService, db), retryHeld: heldPackMember)
            : await fileImportService.ImportDownloadAsync(item);
        await db.SaveChangesAsync();

        if (result == null)
        {
            logger.LogInformation("Retry import rejected for queue item {Id}: {Title} - {Reason}",
                item.Id, item.Title, item.ErrorMessage);
            return Results.BadRequest(new { success = false, message = item.ErrorMessage ?? "Import was rejected" });
        }

        logger.LogInformation("Retry import succeeded for queue item {Id}: {Title}", item.Id, item.Title);
        return Results.Ok(new { success = true, message = "Import successful" });
    }
    catch (Exception ex)
    {
        // Failed again - keep as failed with updated error
        item.Status = DownloadStatus.Failed;
        item.ErrorMessage = $"Import retry failed: {ex.Message}";
        await db.SaveChangesAsync();

        logger.LogWarning(ex, "Retry import failed for queue item {Id}: {Title}", item.Id, item.Title);
        return Results.BadRequest(new { error = ex.Message });
    }
});

// API: Pending Imports (Manual Import for External Downloads)
app.MapGet("/api/queue/ignored", async (SportarrDbContext db) => Results.Ok(
    await db.PendingImports.AsNoTracking()
        .Where(p => p.Status == PendingImportStatus.Ignored)
        .OrderByDescending(p => p.ResolvedAt)
        .Select(p => new { p.Id, p.Title, ClientName = p.DownloadClient == null ? null : p.DownloadClient.Name, IgnoredAt = p.ResolvedAt })
        .ToListAsync()));

app.MapPost("/api/queue/ignored/clear", async (QueueRemovalService service) =>
{
    var result = await service.ResumeIgnoredAsync();
    return result.StatusCode == 409
        ? Results.Conflict(new { error = result.ErrorMessage })
        : Results.NoContent();
});

app.MapPost("/api/queue/ignored/{id:int}/resume", async (int id, QueueRemovalService service) =>
{
    var result = await service.ResumeIgnoredAsync(id);
    return result.StatusCode switch
    {
        404 => Results.NotFound(),
        409 => Results.Conflict(new { error = result.ErrorMessage }),
        _ => Results.NoContent()
    };
});

app.MapGet("/api/pending-imports", async (SportarrDbContext db, ConfigService configService) =>
{
    var config = await configService.GetConfigAsync();
    // Get all pending imports (external downloads needing manual mapping)
    var imports = await db.PendingImports
        .AsNoTracking()
        .Include(pi => pi.DownloadClient)
        .Include(pi => pi.SuggestedEvent)
            .ThenInclude(e => e!.League)
        .Where(pi => pi.Status == PendingImportStatus.Pending)
        .OrderByDescending(pi => pi.Detected)
        .ToListAsync();
    // DTO, because the Event entity serializes Title as "strEvent"
    return Results.Ok(imports.Select(import =>
        PendingImportResponse.FromPendingImport(import, config.EnableMultiPartEpisodes)));
});

app.MapGet("/api/pending-imports/{id:int}", async (int id, SportarrDbContext db, ConfigService configService) =>
{
    var config = await configService.GetConfigAsync();
    var import = await db.PendingImports
        .AsNoTracking()
        .Include(pi => pi.DownloadClient)
        .Include(pi => pi.SuggestedEvent)
            .ThenInclude(e => e!.League)
        .FirstOrDefaultAsync(pi => pi.Id == id);
    return import is null
        ? Results.NotFound()
        : Results.Ok(PendingImportResponse.FromPendingImport(import, config.EnableMultiPartEpisodes));
});

app.MapGet("/api/pending-imports/{id:int}/matches", async (
    int id,
    SportarrDbContext db,
    ImportMatchingService matchingService) =>
{
    // Get all possible event matches for user to choose from
    var import = await db.PendingImports.FindAsync(id);
    if (import is null) return Results.NotFound();

    var matches = await matchingService.GetAllPossibleMatchesAsync(import.Title);
    return Results.Ok(matches);
});

app.MapPut("/api/pending-imports/{id:int}/suggestion", async (
    int id,
    UpdateSuggestionRequest request,
    SportarrDbContext db,
    ConfigService configService) =>
{
    // Update the suggested event/part for a pending import
    var import = await db.PendingImports.FindAsync(id);
    if (import is null) return Results.NotFound();
    if (import.Status == PendingImportStatus.Ignored)
        return Results.Conflict(new { error = "Unignore this download before changing it." });

    // A new event marks the row as the user's choice. The accept endpoint
    // reads that mark. A change of part alone keeps the confidence.
    FileMatchSuggestionCollector.ApplyUserEdit(import, request.EventId, request.Part);

    await db.SaveChangesAsync();
    var config = await configService.GetConfigAsync();
    var saved = await db.PendingImports
        .AsNoTracking()
        .Include(pi => pi.DownloadClient)
        .Include(pi => pi.SuggestedEvent)
            .ThenInclude(e => e!.League)
        .FirstAsync(pi => pi.Id == id);
    return Results.Ok(PendingImportResponse.FromPendingImport(saved, config.EnableMultiPartEpisodes));
});

app.MapGet("/api/pending-imports/{id:int}/video-candidates", async (
    int id, SportarrDbContext db, FileImportService fileImportService) =>
{
    var import = await db.PendingImports.FindAsync(id);
    if (import is null) return Results.NotFound();
    if (import.Status != PendingImportStatus.Pending)
        return Results.BadRequest(new { error = "This import is no longer pending." });
    try
    {
        return Results.Ok(fileImportService.ListVideoCandidatesAtPath(import.FilePath));
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/pending-imports/{id:int}/accept", async (
    int id,
    HttpRequest req,
    SportarrDbContext db,
    FileImportService fileImportService,
    LibraryImportService libraryImportService,
    ConfigService configService,
    EventPartDetector partDetector,
    CustomFormatService customFormatService,
    [FromServices] DownloadOwnershipCoordinator coordinator) =>
{
    using var decision = await coordinator.WaitForExternalDecisionAsync(coordinator.UserActionWait);
    if (decision == null)
        return Results.Conflict(new { error = "A download is being processed. Try again when processing finishes." });
    // Accept a pending import and perform the actual import.
    // Body is optional: when present, may carry { metadataOverrides: { quality, source,
    // codec, releaseGroup, originalTitle, languages, indexerFlags, partName, partNumber } }
    // which the editor modal sends so user-corrected values land on the EventFile
    // before it goes live in the library.
    Sportarr.Api.Endpoints.EventFileEditorEndpoints.EventFileEditRequest? overrides = null;
    // Auto unless the import screen asked for something specific.
    var importMode = PostImportMode.Auto;
    string? selectedRelativePath = null;
    if (req.ContentLength is null or > 0)
    {
        try
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(req.Body);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("metadataOverrides", out var ov) &&
                ov.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                overrides = System.Text.Json.JsonSerializer.Deserialize
                    <Sportarr.Api.Endpoints.EventFileEditorEndpoints.EventFileEditRequest>(
                    ov.GetRawText(),
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }

            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("importMode", out var modeProp) &&
                modeProp.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                importMode = ParseImportMode(modeProp.GetString());
            }

            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("selectedRelativePath", out var pathProp) &&
                pathProp.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                selectedRelativePath = pathProp.GetString();
            }
        }
        catch
        {
            // Body was empty or unparseable — ignore, accept without overrides.
        }
    }

    var import = await db.PendingImports
        .Include(pi => pi.DownloadClient)
        .Include(pi => pi.SuggestedEvent)
        .FirstOrDefaultAsync(pi => pi.Id == id);

    if (import is null) return Results.NotFound();
    if (import.SuggestedEventId is null)
        return Results.BadRequest(new { error = "No event selected for import" });
    if (import.Status == PendingImportStatus.Ignored)
        return Results.Conflict(new { error = "Resume processing this ignored download before importing it." });

    var acceptConfig = await configService.GetConfigAsync();
    // A move takes the sidecar away, so read its Sportarr id now. Skip
    // the read when Send Anonymous Usage Data is off.
    var preImportSidecarId = acceptConfig.SendAnonymousUsageData
        ? libraryImportService.ReadSidecarSportarrId(import.FilePath)
        : null;
    // The source and the imported path of the file whose match this
    // accept reports, if any.
    string? matchSourcePath = null;
    string? matchImportedPath = null;

    IDisposable? dvrClaim = null;
    if (import.DownloadId.StartsWith("dvr-", StringComparison.Ordinal))
    {
        // Recording retention can resolve the same choice. The gate makes one of them wait.
        await DvrIndexerChoice.EnterGateAsync(req.HttpContext.RequestAborted);
        try
        {
            var currentStatus = await db.PendingImports.AsNoTracking()
                .Where(pending => pending.Id == id)
                .Select(pending => (PendingImportStatus?)pending.Status)
                .FirstOrDefaultAsync();
            if (currentStatus == null)
                return Results.NotFound();
            // A second accept of a resolved row would reset it to Pending in the catch below.
            if (currentStatus is PendingImportStatus.Completed or PendingImportStatus.Rejected)
                return Results.Json(new { error = "This import is already resolved." }, statusCode: StatusCodes.Status410Gone);
            dvrClaim = DvrIndexerChoice.TryStartImport(id);
            if (dvrClaim == null)
                return Results.Conflict(new { error = "This recording is being imported." });
            import.Status = PendingImportStatus.Importing;
            await db.SaveChangesAsync();
        }
        catch
        {
            dvrClaim?.Dispose();
            throw;
        }
        finally
        {
            DvrIndexerChoice.Gate.Release();
        }
    }

    try
    {
        import.Status = PendingImportStatus.Importing;
        await db.SaveChangesAsync();

        // Check if this is a disk-discovered file (no download client)
        var dvrRecordingId = 0;
        var isDvrConflict = import.DownloadId.StartsWith("dvr-", StringComparison.Ordinal)
            && int.TryParse(import.DownloadId.AsSpan(4), out dvrRecordingId);
        var isDiskDiscovered = import.DownloadId.StartsWith("disk-", StringComparison.Ordinal)
            || isDvrConflict;
        EventFile importedFile;
        ImportHistory? importedHistory = null;
        var overridesApplied = false;

        if (isDiskDiscovered && File.Exists(import.FilePath))
        {
            // Disk-discovered: file is already on disk, just link it to the event
            var evt = await db.Events.Include(e => e.League).FirstOrDefaultAsync(e => e.Id == import.SuggestedEventId.Value);
            if (evt == null) throw new Exception($"Event {import.SuggestedEventId} not found");

            var fileInfo = new FileInfo(import.FilePath);
            var selectedPartName = NormalizePendingPartOverride(overrides, evt)
                ?? import.SuggestedPart ?? partDetector.DetectPart(
                Path.GetFileNameWithoutExtension(import.FilePath), evt.Sport ?? string.Empty,
                evt.Title, evt.League?.Name)?.SegmentName;
            var selectedPart = EventPartDetector
                .GetSegmentDefinitions(evt.Sport, evt.Title, evt.League?.Name)
                .FirstOrDefault(part => string.Equals(
                    part.Name, selectedPartName, StringComparison.OrdinalIgnoreCase));
            var storedPartName = EventPartDetector.IsFullEvent(selectedPartName)
                ? null : selectedPart?.Name ?? selectedPartName;
            var storedPartNumber = storedPartName == null ? null : selectedPart?.PartNumber;
            var recording = isDvrConflict
                ? await db.DvrRecordings.FirstOrDefaultAsync(r => r.Id == dvrRecordingId)
                : await db.DvrRecordings.FirstOrDefaultAsync(r =>
                    r.EventId == evt.Id && r.OutputPath == import.FilePath &&
                    r.Status == DvrRecordingStatus.Completed);
            if (isDvrConflict && (recording == null || recording.EventId != evt.Id
                || recording.OutputPath != import.FilePath || recording.Status != DvrRecordingStatus.Completed))
                throw new InvalidOperationException("This recording is no longer available for manual import.");
            if (isDvrConflict)
            {
                var recordingPart = EventPartDetector.IsFullEvent(recording!.PartName)
                    ? null : recording.PartName;
                if (!string.Equals(storedPartName, recordingPart, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("This recording belongs to a different event part.");
            }

            var pathOwner = await db.EventFiles.FirstOrDefaultAsync(f => f.FilePath == import.FilePath);
            if (pathOwner != null)
            {
                if (pathOwner.EventId != evt.Id || pathOwner.PartNumber != storedPartNumber)
                    throw new InvalidOperationException("This file is already linked to another event or part.");

                pathOwner.MarkPresent();
                pathOwner.LastVerified = DateTime.UtcNow;
                pathOwner.Size = fileInfo.Length;
                if (recording != null)
                {
                    pathOwner.Source = "IPTV";
                    pathOwner.IsIptvRecording = true;
                    recording.Status = DvrRecordingStatus.Imported;
                    recording.ImportedAt = DateTime.UtcNow;
                    recording.LastUpdated = DateTime.UtcNow;
                    recording.ErrorMessage = null;
                }
                if (overrides != null)
                    Sportarr.Api.Endpoints.EventFileEditorEndpoints.ApplyEdits(pathOwner, overrides);

                var linkedParts = await db.EventFiles.AsNoTracking()
                    .Where(file => file.EventId == evt.Id && file.Exists && !file.IsParked)
                    .Select(file => file.PartNumber)
                    .ToListAsync();
                linkedParts.Add(pathOwner.PartNumber);
                var linkedConfig = await configService.GetConfigAsync();
                evt.HasFile = EventPartDetector.AreAllMonitoredPartsPresent(
                    evt.Sport, evt.Title, evt.League?.Name, evt.MonitoredParts,
                    evt.League?.MonitoredParts, linkedParts, linkedConfig.EnableMultiPartEpisodes);
                if (evt.FilePath == null || evt.FilePath == pathOwner.FilePath)
                {
                    evt.FilePath = pathOwner.FilePath;
                    evt.FileSize = pathOwner.Size;
                    evt.Quality = pathOwner.Quality;
                }

                import.Status = PendingImportStatus.Completed;
                import.ResolvedAt = DateTime.UtcNow;
                import.ErrorMessage = null;
                await db.SaveChangesAsync();
                return Results.Ok(PendingImportResponse.FromPendingImport(import, acceptConfig.EnableMultiPartEpisodes));
            }

            var heldFiles = await db.EventFiles
                .Where(f => f.EventId == evt.Id && (f.Exists || isDvrConflict))
                .ToListAsync();
            if (!isDvrConflict && storedPartName == null && heldFiles.Any(f => f.PartNumber == null &&
                    SourcePrecedence.NormalizePart(f.PartName) != null))
                throw new InvalidOperationException("A full-event import cannot replace existing part files. Review them first.");

            var occupiedCandidates = heldFiles.Where(f =>
                string.Equals(SourcePrecedence.NormalizePart(f.PartName),
                    SourcePrecedence.NormalizePart(storedPartName), StringComparison.OrdinalIgnoreCase)
                || (storedPartNumber.HasValue && f.PartNumber == storedPartNumber)).ToList();
            if (occupiedCandidates.Any(f => f.Exists))
                occupiedCandidates = occupiedCandidates.Where(f => f.Exists).ToList();
            if (occupiedCandidates.Count > 1)
                throw new InvalidOperationException("Multiple tracked files cover this event part. Resolve them before importing.");
            var occupiedPart = occupiedCandidates.SingleOrDefault();
            if (occupiedPart != null)
            {
                if (isDvrConflict && !SourcePrecedence.RecordingConflictsWithIndexerFile(
                    [occupiedPart], recording!.PartName, includeMissing: true))
                    throw new InvalidOperationException("The file in this part has changed. Review the recording again.");

                var request = new FileImportRequest
                {
                    FilePath = import.FilePath,
                    EventId = evt.Id,
                    Quality = overrides?.Quality ?? recording?.Quality ?? import.Quality,
                    PartName = storedPartName ?? "Full Event",
                    PartNumber = storedPartNumber,
                    OnlyIfUpgrade = !isDvrConflict,
                    OverrideSourcePrecedence = isDvrConflict,
                    ReplaceOccupiedFile = isDvrConflict,
                    IsIptvRecording = recording != null,
                    Source = recording != null ? "IPTV" : overrides?.Source,
                    ImportMode = "move",
                    Codec = overrides?.Codec,
                    ReleaseGroup = overrides?.ReleaseGroup,
                    OriginalTitle = overrides?.OriginalTitle,
                    Languages = overrides?.Languages,
                    IndexerFlags = overrides?.IndexerFlags,
                    // The user chose the event. A recording's event came from the DVR.
                    ReportMatch = recording == null && preImportSidecarId == null
                        && !FileMatchSuggestionCollector.CarriesIdToken(import.Title),
                    SuggestedEventId = FileMatchSuggestionCollector.SuggestionBeforeUserChoice(import),
                };
                var replacement = await libraryImportService.ImportFilesAsync([request]);
                if (replacement.Imported.Count != 1)
                {
                    var reason = replacement.Rejected.FirstOrDefault()?.Reason
                        ?? replacement.Errors.FirstOrDefault()
                        ?? "The file did not replace the existing event file.";
                    throw new InvalidOperationException(reason);
                }

                var replacementPath = replacement.Imported[0];
                importedFile = await db.EventFiles.SingleAsync(f => f.EventId == evt.Id && f.FilePath == replacementPath);
                if (recording != null)
                {
                    recording.OutputPath = replacementPath;
                    recording.Status = DvrRecordingStatus.Imported;
                    recording.ImportedAt = DateTime.UtcNow;
                    recording.LastUpdated = DateTime.UtcNow;
                    recording.ErrorMessage = null;
                }
                if (overrides != null)
                {
                    Sportarr.Api.Endpoints.EventFileEditorEndpoints.ApplyEdits(importedFile, overrides);
                    overridesApplied = true;
                }
                import.Status = PendingImportStatus.Completed;
                import.ResolvedAt = DateTime.UtcNow;
                import.ErrorMessage = null;
                await db.SaveChangesAsync();
                return Results.Ok(PendingImportResponse.FromPendingImport(import, acceptConfig.EnableMultiPartEpisodes));
            }

            // Extract release group from filename
            var rgMatch = System.Text.RegularExpressions.Regex.Match(
                Path.GetFileNameWithoutExtension(import.FilePath), @"-([A-Za-z0-9]+)$");
            string? releaseGroup = null;
            if (rgMatch.Success)
            {
                var rg = rgMatch.Groups[1].Value;
                var excluded = new[] { "DL", "WEB", "HD", "SD", "UHD" };
                if (!excluded.Contains(rg.ToUpper())) releaseGroup = rg;
            }

            // The file's name earns its custom format score. Left at 0,
            // every release with a positive score would look like an upgrade.
            var formatScore = customFormatService.ScoreName(
                overrides?.OriginalTitle ?? Path.GetFileNameWithoutExtension(import.FilePath),
                RssSyncService.ResolveQualityProfile(evt, await db.QualityProfiles.AsNoTracking().ToListAsync()),
                await db.CustomFormats.AsNoTracking().ToListAsync());

            // Create EventFile record
            var eventFile = new EventFile
            {
                EventId = evt.Id,
                FilePath = import.FilePath,
                Size = fileInfo.Length,
                Quality = recording?.Quality ?? import.Quality ?? "Unknown",
                QualityScore = recording?.QualityScore ?? 0,
                Source = recording != null ? "IPTV" : overrides?.Source,
                IsIptvRecording = recording != null,
                Codec = recording?.VideoCodec,
                ReleaseGroup = releaseGroup,
                CustomFormatScore = formatScore,
                PartName = storedPartName,
                PartNumber = storedPartNumber,
                Exists = true,
                Added = DateTime.UtcNow,
                LastVerified = DateTime.UtcNow
            };
            // Record the audio tracks of the file. The user's values below still win.
            var mediaParser = req.HttpContext.RequestServices.GetService<MediaFileParser>();
            if (mediaParser != null)
            {
                var parsedMedia = await mediaParser.ParseWithInspectionAsync(
                    Path.GetFileName(import.FilePath), import.FilePath);
                EventFileMediaInfo.Set(eventFile, parsedMedia);
                if (recording != null && eventFile.AudioCodec == null)
                    eventFile.AudioCodec = Sportarr.Api.Helpers.MediaInfoNames.AudioCodec(recording.AudioCodec);
            }
            db.EventFiles.Add(eventFile);
            importedFile = eventFile;
            if (overrides != null)
            {
                Sportarr.Api.Endpoints.EventFileEditorEndpoints.ApplyEdits(eventFile, overrides);
                overridesApplied = true;
            }

            // Update event status
            var presentParts = await db.EventFiles.AsNoTracking()
                .Where(file => file.EventId == evt.Id && file.Exists && !file.IsParked)
                .Select(file => file.PartNumber)
                .ToListAsync();
            presentParts.Add(eventFile.PartNumber);
            var config = await configService.GetConfigAsync();
            evt.HasFile = EventPartDetector.AreAllMonitoredPartsPresent(
                evt.Sport, evt.Title, evt.League?.Name, evt.MonitoredParts,
                evt.League?.MonitoredParts, presentParts, config.EnableMultiPartEpisodes);
            evt.FilePath = import.FilePath;
            evt.FileSize = fileInfo.Length;
            evt.Quality = eventFile.Quality;

            // Create import history record
            db.ImportHistories.Add(new ImportHistory
            {
                EventId = evt.Id,
                SourcePath = import.FilePath,
                DestinationPath = import.FilePath,
                Quality = eventFile.Quality,
                Size = fileInfo.Length,
                Part = eventFile.PartName,
                Decision = ImportDecision.Approved,
                ImportedAt = DateTime.UtcNow
            });
            if (recording != null)
            {
                recording.Status = DvrRecordingStatus.Imported;
                recording.ImportedAt = DateTime.UtcNow;
                recording.LastUpdated = DateTime.UtcNow;
                recording.ErrorMessage = null;
            }
            else
            {
                matchSourcePath = import.FilePath;
                matchImportedPath = import.FilePath;
            }
        }
        else
        {
            // Download client import: use FileImportService to move/copy/hardlink
            var tempQueueItem = BuildManualImportQueueItem(import);
            if (overrides != null && (overrides.PartName != null || overrides.PartNumber.HasValue))
            {
                var evt = await db.Events.Include(e => e.League)
                    .SingleAsync(e => e.Id == import.SuggestedEventId.Value);
                tempQueueItem.Part = NormalizePendingPartOverride(overrides, evt);
            }

            // Import the download using FileImportService
            // Pass the stored FilePath directly since we already have it from the pending import
            // This avoids re-querying the download client which may return incomplete path info
            var imported = await fileImportService.ImportDownloadAsync(tempQueueItem, import.FilePath, importMode,
                selectedRelativePath: selectedRelativePath);
            if (imported == null)
                throw new InvalidOperationException(tempQueueItem.ErrorMessage ?? "The file was not imported.");
            importedHistory = imported;
            matchSourcePath = imported.SourcePath;
            matchImportedPath = imported.DestinationPath;

            importedFile = await db.EventFiles.SingleOrDefaultAsync(f =>
                f.EventId == import.SuggestedEventId.Value && f.FilePath == imported.DestinationPath)
                ?? throw new InvalidOperationException("The imported file record was not found.");
        }

        // Mark as completed
        import.Status = PendingImportStatus.Completed;
        import.ResolvedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        // Apply edits only to the file returned by this import.
        if (overrides != null && !overridesApplied)
        {
            Sportarr.Api.Endpoints.EventFileEditorEndpoints.ApplyEdits(importedFile, overrides);
            if (importedHistory != null && (overrides.PartName != null || overrides.PartNumber.HasValue))
            {
                importedHistory.Part = importedFile.PartName;
                var evt = await db.Events.Include(e => e.League)
                    .SingleAsync(e => e.Id == import.SuggestedEventId.Value);
                var presentParts = await db.EventFiles.AsNoTracking()
                    .Where(file => file.EventId == evt.Id && file.Exists && !file.IsParked && file.Id != importedFile.Id)
                    .Select(file => file.PartNumber)
                    .ToListAsync();
                presentParts.Add(importedFile.PartNumber);
                var config = await configService.GetConfigAsync();
                evt.HasFile = EventPartDetector.AreAllMonitoredPartsPresent(
                    evt.Sport, evt.Title, evt.League?.Name, evt.MonitoredParts,
                    evt.League?.MonitoredParts, presentParts, config.EnableMultiPartEpisodes);
            }
            await db.SaveChangesAsync();
        }

        if (matchSourcePath != null && matchImportedPath != null)
        {
            await libraryImportService.ReportAcceptedPendingImportAsync(
                import, matchSourcePath, matchImportedPath, preImportSidecarId);
        }

        return Results.Ok(PendingImportResponse.FromPendingImport(import, acceptConfig.EnableMultiPartEpisodes));
    }
    catch (Exception ex)
    {
        import.Status = PendingImportStatus.Pending;
        import.ResolvedAt = null;
        import.ErrorMessage = ex.Message;
        await db.SaveChangesAsync();
        return Results.BadRequest(new { error = ex.Message });
    }
    finally
    {
        // The claim ends with the import, also when it throws.
        dvrClaim?.Dispose();
    }
});

app.MapPost("/api/pending-imports/{id:int}/reject", async (
    int id,
    HttpContext httpContext,
    SportarrDbContext db,
    [FromServices] DownloadOwnershipCoordinator coordinator,
    IServiceScopeFactory scopeFactory,
    ILogger<Program> logger,
    ConfigService configService,
    bool search = false,
    bool? deleteFile = null) =>
{
    using var decision = await coordinator.WaitForExternalDecisionAsync(coordinator.UserActionWait);
    if (decision == null)
        return Results.Conflict(new { error = "A download is being processed. Try again when processing finishes." });

    // Reject a pending import (user doesn't want to import it). Hard-deletes the
    // PendingImport row and writes a Blocklist entry so the disk-scan and
    // external-download detectors won't re-discover it on the next poll.
    var import = await db.PendingImports.FindAsync(id);
    if (import is null) return Results.NotFound();
    // A resolved row can point at a file the library now holds. A blocklist row would block that file.
    if (import.Status is PendingImportStatus.Completed or PendingImportStatus.Rejected)
        return Results.Json(new { error = "This import is already resolved." }, statusCode: StatusCodes.Status410Gone);
    if (import.Status == PendingImportStatus.Ignored)
        return Results.Conflict(new { error = "Unignore this download before changing it." });

    var suggestedEventId = import.SuggestedEventId;
    var suggestedPart = import.SuggestedPart;

    var isDvrChoice = import.DownloadId.StartsWith("dvr-", StringComparison.Ordinal);
    if (isDvrChoice)
    {
        // Recording retention resolves a choice with the same helper.
        DvrIndexerChoice.Outcome outcome;
        await DvrIndexerChoice.EnterGateAsync(httpContext.RequestAborted);
        try
        {
            outcome = await DvrIndexerChoice.KeepDownloadAsync(db, import, blocklist: true);
        }
        finally
        {
            DvrIndexerChoice.Gate.Release();
        }
        switch (outcome)
        {
            case DvrIndexerChoice.Outcome.DownloadedFileMissing:
                return Results.BadRequest(new { error = "The downloaded file is missing. Import the recording or restore the downloaded file first." });
            case DvrIndexerChoice.Outcome.Busy:
                return Results.Conflict(new { error = "This recording is being imported." });
            case DvrIndexerChoice.Outcome.Gone:
                return Results.NotFound();
            case DvrIndexerChoice.Outcome.Closed:
                return Results.Json(new { error = "This import is already resolved." }, statusCode: StatusCodes.Status410Gone);
        }
    }
    else
    {
        db.Blocklist.Add(DvrIndexerChoice.RejectedImportBlock(import));
        db.PendingImports.Remove(import);
        await db.SaveChangesAsync();
    }

    logger.LogInformation("[Pending Import] Rejected and blocklisted {Title} (path {FilePath}, hash {Hash})",
        import.Title, import.FilePath, import.TorrentInfoHash ?? "n/a");
    await RemoveDiskFoundFileAsync(import, isDvrChoice ? false : deleteFile, db, configService, logger);

    // "Blocklist and search for replacement" asked for a replacement. Without
    // this the choice did nothing that plain blocklisting did not, even though
    // the same dialog honours it for queue items.
    if (search && !isDvrChoice && suggestedEventId.HasValue)
    {
        await StartReplacementSearchAsync(scopeFactory, suggestedEventId.Value, suggestedPart, db, logger);
    }

    return Results.NoContent();
});

app.MapDelete("/api/pending-imports/{id:int}", async (
    int id,
    SportarrDbContext db,
    [FromServices] DownloadOwnershipCoordinator coordinator,
    ConfigService configService,
    ILogger<Program> logger,
    bool? deleteFile = null) =>
{
    using var decision = await coordinator.WaitForExternalDecisionAsync(coordinator.UserActionWait);
    if (decision == null)
        return Results.Conflict(new { error = "A download is being processed. Try again when processing finishes." });

    // Delete a pending import record. For a row the scan made from a file
    // on disk the file goes too, the way a download client removal takes
    // the download's files, unless the caller says deleteFile=false.
    var import = await db.PendingImports.FindAsync(id);
    if (import is null) return Results.NotFound();
    if (import.Status == PendingImportStatus.Ignored)
        return Results.Conflict(new { error = "Unignore this download before changing it." });

    if (import.DownloadId.StartsWith("dvr-", StringComparison.Ordinal))
        return Results.BadRequest(new { error = "Choose a file to keep for this recording." });

    db.PendingImports.Remove(import);
    await db.SaveChangesAsync();
    await RemoveDiskFoundFileAsync(import, deleteFile, db, configService, logger);

    return Results.NoContent();
});

// Remove pending import AND remove from download client.
app.MapPost("/api/pending-imports/{id:int}/remove-from-client", async (
    int id,
    SportarrDbContext db,
    [FromServices] DownloadOwnershipCoordinator coordinator,
    DownloadClientService downloadClientService,
    IServiceScopeFactory scopeFactory,
    ILogger<Program> logger,
    bool search = false) =>
{
    using var decision = await coordinator.WaitForExternalDecisionAsync(coordinator.UserActionWait);
    if (decision == null)
        return Results.Conflict(new { error = "A download is being processed. Try again when processing finishes." });

    var import = await db.PendingImports
        .Include(pi => pi.DownloadClient)
        .FirstOrDefaultAsync(pi => pi.Id == id);

    if (import is null) return Results.NotFound();
    if (import.Status == PendingImportStatus.Ignored)
        return Results.Conflict(new { error = "Unignore this download before changing it." });

    if (import.DownloadId.StartsWith("dvr-", StringComparison.Ordinal))
        return Results.BadRequest(new { error = "Choose a file to keep for this recording." });

    // Try to remove from download client
    if (import.DownloadClient != null && !string.IsNullOrEmpty(import.DownloadId))
    {
        try
        {
            var removed = await downloadClientService.RemoveDownloadAsync(import.DownloadClient, import.DownloadId, deleteFiles: true);
            if (removed)
            {
                logger.LogInformation("[Pending Import] Removed download {Title} (id {DownloadId}) from client {Client}",
                    import.Title, import.DownloadId, import.DownloadClient.Name);
            }
            else
            {
                logger.LogWarning("[Pending Import] Client {Client} reported nothing to remove for {Title} (id {DownloadId}) — blocklist will keep it from re-detecting",
                    import.DownloadClient.Name, import.Title, import.DownloadId);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Pending Import] Failed to remove from download client, continuing with blocklist insert");
        }
    }

    // Rejection: hard-delete the PendingImport row and record a Blocklist
    // entry. The blocklist is the durable signal that the user does
    // not want this download — DiskScanService and EnhancedDownloadMonitorService
    // both consult it during their dedup passes, so even when the download client
    // silently fails to remove the file (SABnzbd queue-delete returning success
    // for a history-only id is the canonical case), the detectors won't re-add
    // it on the next poll. Without the blocklist this previously produced an
    // infinite re-add loop where the user clicked Remove every 30 seconds.
    db.Blocklist.Add(new BlocklistItem
    {
        EventId = import.SuggestedEventId,
        Title = import.Title,
        TorrentInfoHash = import.TorrentInfoHash,
        Protocol = import.Protocol,
        Part = import.SuggestedPart,
        FilePath = import.FilePath,
        Reason = BlocklistReason.ManualBlock,
        Message = "User removed pending import and asked client to delete",
        BlockedAt = DateTime.UtcNow
    });

    var suggestedEventId = import.SuggestedEventId;
    var suggestedPart = import.SuggestedPart;

    db.PendingImports.Remove(import);
    await db.SaveChangesAsync();

    // The dialog offers a replacement search alongside this removal. Without
    // honouring it here, choosing to search did nothing whenever the download
    // was also being removed from the client.
    if (search && suggestedEventId.HasValue)
    {
        await StartReplacementSearchAsync(scopeFactory, suggestedEventId.Value, suggestedPart, db, logger);
    }

    return Results.NoContent();
});

// API: Pack Import (Multi-file pack downloads like NFL-2025-Week15)
app.MapPost("/api/pack-import/scan", async (
    PackImportScanRequest request,
    PackImportService packImportService) =>
{
    // Scan a pack download directory for files matching monitored events
    if (string.IsNullOrEmpty(request.Path))
        return Results.BadRequest(new { error = "Path is required" });

    var matches = await packImportService.ScanPackForMatchesAsync(request.Path, request.LeagueId);
    return Results.Ok(new {
        path = request.Path,
        filesFound = matches.Count,
        matches = matches.Select(m => new {
            m.FileName,
            m.EventId,
            m.EventTitle,
            m.MatchConfidence
        })
    });
});

app.MapPost("/api/pack-import/import", async (
    PackImportRequest request,
    PackImportService packImportService) =>
{
    // Import all matching files from a pack download
    if (string.IsNullOrEmpty(request.Path))
        return Results.BadRequest(new { error = "Path is required" });

    var result = await packImportService.ImportPackAsync(
        request.Path,
        request.LeagueId,
        // Default to NOT deleting. Deletion recursively removes unmatched video files (and
        // prunes emptied directories) under a caller-supplied path, so it must be an explicit
        // opt-in rather than the default behavior.
        request.DeleteUnmatched ?? false,
        request.DryRun ?? false);

    return Results.Ok(new {
        filesScanned = result.FilesScanned,
        filesImported = result.FilesImported,
        filesSkipped = result.FilesSkipped,
        filesDeleted = result.FilesDeleted,
        matches = result.Matches.Select(m => new {
            m.FileName,
            m.EventId,
            m.EventTitle,
            m.MatchConfidence,
            m.WasImported,
            m.Error
        }),
        errors = result.Errors
    });
});

// Pack import from pending imports
app.MapPost("/api/pending-imports/{id:int}/import-pack", async (
    int id,
    SportarrDbContext db,
    PackImportService packImportService,
    ILogger<Program> logger,
    [FromServices] DownloadOwnershipCoordinator coordinator) =>
{
    using var decision = await coordinator.WaitForExternalDecisionAsync(coordinator.UserActionWait);
    if (decision == null)
        return Results.Conflict(new { error = "A download is being processed. Try again when processing finishes." });
    // Import all matching files from a pack-type pending import
    var import = await db.PendingImports
        .Include(pi => pi.DownloadClient)
        .FirstOrDefaultAsync(pi => pi.Id == id);

    if (import is null) return Results.NotFound();
    if (import.Status == PendingImportStatus.Ignored)
        return Results.Conflict(new { error = "Resume processing this ignored download before importing it." });
    if (!import.IsPack)
        return Results.BadRequest(new { error = "This is not a pack download. Use the regular accept endpoint." });

    try
    {
        import.Status = PendingImportStatus.Importing;
        await db.SaveChangesAsync();

        // Look before anything is deleted. Unmatched files go to the bin
        // as the real run scans, so a pack where nothing matched was
        // stripped bare and then left pending as though it could be tried
        // again, with nothing left to try against.
        var probe = await packImportService.ImportPackAsync(
            import.FilePath,
            leagueId: null,
            deleteUnmatched: false,
            dryRun: true);

        var result = probe.Matches.Count > 0
            ? await packImportService.ImportPackAsync(
                import.FilePath,
                leagueId: null,
                deleteUnmatched: true,
                dryRun: false)
            : probe;

        // A pack that imported nothing is not resolved. Leaving it pending
        // keeps it on the Activity page, where the user can look at why every
        // file missed and try again, rather than having it disappear as done.
        if (result.FilesImported > 0)
        {
            import.Status = PendingImportStatus.Completed;
            import.ResolvedAt = DateTime.UtcNow;
            import.ErrorMessage = null;
            logger.LogInformation("[Pack Import] Imported {Count} of {Scanned} files from pack: {Title}",
                result.FilesImported, result.FilesScanned, import.Title);
        }
        else
        {
            import.Status = PendingImportStatus.Pending;
            import.ErrorMessage = result.Errors.Count > 0
                ? string.Join("; ", result.Errors)
                : $"No file in this pack matched a monitored event ({result.FilesScanned} scanned)";
            logger.LogWarning("[Pack Import] No file matched an event in pack: {Title}", import.Title);
        }

        import.MatchedEventsCount = result.FilesImported;
        await db.SaveChangesAsync();

        return Results.Ok(new {
            filesScanned = result.FilesScanned,
            filesImported = result.FilesImported,
            filesSkipped = result.FilesSkipped,
            filesDeleted = result.FilesDeleted,
            matches = result.Matches.Select(m => new {
                m.FileName,
                m.EventId,
                m.EventTitle,
                m.MatchConfidence,
                m.WasImported,
                m.Error
            }),
            errors = result.Errors
        });
    }
    catch (Exception ex)
    {
        import.Status = PendingImportStatus.Pending;
        import.ErrorMessage = ex.Message;
        await db.SaveChangesAsync();
        logger.LogError(ex, "[Pack Import] Failed to import pack: {Title}", import.Title);
        return Results.BadRequest(new { error = ex.Message });
    }
});

// Get pack scan preview from pending import
app.MapGet("/api/pending-imports/{id:int}/pack-matches", async (
    int id,
    SportarrDbContext db,
    PackImportService packImportService) =>
{
    var import = await db.PendingImports.FindAsync(id);
    if (import is null) return Results.NotFound();
    if (import.Status == PendingImportStatus.Ignored)
        return Results.Conflict(new { error = "Unignore this download before you scan it." });
    if (!import.IsPack)
        return Results.BadRequest(new { error = "This is not a pack download" });

    var matches = await packImportService.ScanPackForMatchesAsync(import.FilePath);
    return Results.Ok(new {
        path = import.FilePath,
        title = import.Title,
        filesFound = matches.Count,
        matches = matches.Select(m => new {
            m.FileName,
            m.EventId,
            m.EventTitle,
            m.MatchConfidence
        })
    });
});

        return app;
    }

    public static IEndpointRouteBuilder MapManualQueueImportEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/queue/{id:int}/video-files", async (
            int id, SportarrDbContext db, FileImportService fileImportService) =>
        {
            var item = await db.DownloadQueue.Include(row => row.DownloadClient).FirstOrDefaultAsync(row => row.Id == id);
            if (item is null) return Results.NotFound();
            if (!ManualQueueImportPolicy.CanChooseVideo(item))
                return Results.BadRequest(new { error = "This download is not waiting for a video choice." });
            try
            {
                return Results.Ok(await fileImportService.ListVideoCandidatesAsync(item));
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/queue/{id:int}/import-selected", async (
            int id, ImportSelectedRequest request, SportarrDbContext db, FileImportService fileImportService,
            DownloadClientService downloadClientService, [FromServices] DownloadOwnershipCoordinator coordinator,
            ILogger<Program> logger) =>
        {
            var item = await db.DownloadQueue
                .Include(row => row.Event)
                .Include(row => row.DownloadClient)
                .FirstOrDefaultAsync(row => row.Id == id);
            if (item is null) return Results.NotFound();
            if (!ManualQueueImportPolicy.CanChooseVideo(item))
                return Results.BadRequest(new { error = "This download is not waiting for a video choice." });

            using var decision = coordinator.TryEnterExternalDecision(item.DownloadClientId, item.DownloadId);
            if (decision is null)
                return Results.Conflict(new { error = "This download is already being processed. Try again shortly." });

            var clientStatus = await downloadClientService.GetDownloadStatusAsync(item.DownloadClient!, item.DownloadId, item.GrabCategory);
            if (clientStatus is not null && !ManualQueueImportPolicy.IsCompletedClientStatus(clientStatus))
                return Results.BadRequest(new { error = "The download client no longer reports this download as complete." });
            if (clientStatus is null && string.IsNullOrWhiteSpace(item.OutputPath))
                return Results.BadRequest(new { error = "The download is no longer in the client and its saved path is unavailable." });

            IReadOnlyList<ImportVideoCandidate> candidates;
            try
            {
                candidates = await fileImportService.ListVideoCandidatesAsync(item);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            if (!candidates.Any(candidate => string.Equals(candidate.RelativePath, request.RelativePath, StringComparison.Ordinal)))
                return Results.BadRequest(new { error = "The selected video is no longer in this download. Choose a file again." });

            if (!await ManualQueueImportPolicy.TryClaimAsync(db, id))
                return Results.Conflict(new { error = "This download was already claimed or changed. Refresh the queue and try again." });
            await db.Entry(item).ReloadAsync();

            try
            {
                var result = await fileImportService.ImportDownloadAsync(item, allowPreferenceOverride: true,
                    allowSavedPath: true, selectedRelativePath: request.RelativePath);
                if (result is null) ManualQueueImportPolicy.MarkIncompleteImport(item);
                await db.SaveChangesAsync();
                if (result is null) return Results.BadRequest(new { error = item.ErrorMessage ?? "Import was rejected" });
                return Results.Ok(new { item.Id, item.Status });
            }
            catch (SelectedVideoUnavailableException ex)
            {
                ManualQueueImportPolicy.RestoreVideoChoice(item);
                await db.SaveChangesAsync();
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                item.Status = DownloadStatus.Failed;
                item.ErrorMessage = $"Import failed: {ex.Message}";
                await db.SaveChangesAsync();
                logger.LogError(ex, "[QUEUE] Selected video import failed for queue item {Id}", item.Id);
                return Results.BadRequest(new { error = ex.Message, retryRequired = true });
            }
        }).WithRequestValidation<ImportSelectedRequest>();

        app.MapPost("/api/queue/{id:int}/import-anyway", async (
            int id, SportarrDbContext db, FileImportService fileImportService, DownloadClientService downloadClientService,
            DownloadOwnershipCoordinator coordinator, IServiceProvider services, ILogger<Program> logger) =>
        {
            var item = await db.DownloadQueue
                .Include(dq => dq.Event)
                .Include(dq => dq.DownloadClient)
                .FirstOrDefaultAsync(dq => dq.Id == id);

            if (item is null) return Results.NotFound();
            if (!ManualQueueImportPolicy.CanImportAnyway(item))
                return Results.BadRequest(new { error = "Only a completed download held by a quality, revision, or custom format warning can be imported this way." });
            if (item.DownloadClient is null)
                return Results.BadRequest(new { error = "The download client is no longer available." });

            using var decision = coordinator.TryEnterExternalDecision(item.DownloadClientId, item.DownloadId);
            if (decision is null)
                return Results.Conflict(new { error = "This download is already being processed. Try again shortly." });

            var clientStatus = await downloadClientService.GetDownloadStatusAsync(item.DownloadClient, item.DownloadId, item.GrabCategory);
            if (clientStatus is not null && !ManualQueueImportPolicy.IsCompletedClientStatus(clientStatus))
                return Results.BadRequest(new { error = "The download client no longer reports this download as complete." });
            if (clientStatus is null && string.IsNullOrWhiteSpace(item.OutputPath))
                return Results.BadRequest(new { error = "The download is no longer in the client and its saved path is unavailable." });

            if (!await ManualQueueImportPolicy.TryClaimAsync(db, id))
                return Results.Conflict(new { error = "This download was already claimed or changed. Refresh the queue and try again." });
            await db.Entry(item).ReloadAsync();

            try
            {
                var result = item.IsPack
                    ? await fileImportService.ImportCompletedPackAsync(item,
                        () => new CompletedDownloadCleanup(services, logger).RunAsync(item, downloadClientService, db),
                        allowPreferenceOverride: true, allowSavedPath: true)
                    : await fileImportService.ImportDownloadAsync(item, allowPreferenceOverride: true, allowSavedPath: true);
                if (result is null) ManualQueueImportPolicy.MarkIncompleteImport(item);
                await db.SaveChangesAsync();

                if (result is null)
                    return Results.BadRequest(new { error = item.ErrorMessage ?? "Import was rejected" });

                return Results.Ok(new { item.Id, item.Status });
            }
            catch (Exception ex)
            {
                item.Status = DownloadStatus.Failed;
                item.ErrorMessage = $"Import failed: {ex.Message}";
                await db.SaveChangesAsync();
                logger.LogError(ex, "[QUEUE] Manual import failed for queue item {Id}", item.Id);
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        return app;
    }

    /// <summary>
    /// Start a replacement search for an event whose download was rejected.
    ///
    /// The search outlives the request that asked for it, and the request's
    /// scope takes its database context away the moment the response
    /// completes, so the work gets a scope of its own.
    /// </summary>
    /// <summary>
    /// Removes the file behind a pending import the scan made from disk, when
    /// the user removes the row. Rows from a download client keep their files
    /// here; the client removal handles those. Off only when the caller says
    /// deleteFile=false. Recycle bin first, root folders only.
    /// </summary>
    private static async Task RemoveDiskFoundFileAsync(
        PendingImport import, bool? deleteFile, SportarrDbContext db, ConfigService configService, ILogger logger)
    {
        if (!PendingImportFiles.ShouldRemove(import.DownloadClientId, deleteFile, import.Status)) return;
        var config = await configService.GetConfigAsync();
        var roots = await db.RootFolders.Select(r => r.Path).ToListAsync();
        // A row can go stale: the library may have imported this very file
        // since the scan listed it. A tracked file is never deleted here.
        var tracked = await db.EventFiles.AnyAsync(f => f.FilePath == import.FilePath)
                      || await db.Events.AnyAsync(e => e.FilePath == import.FilePath);
        try
        {
            var outcome = PendingImportFiles.RemoveFromDisk(import.FilePath, config.RecycleBin, roots, tracked);
            logger.LogInformation("[Pending Import] File of removed row {Title}: {Detail}", import.Title, outcome.Detail);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Pending Import] Could not remove the file of {Title}: {Path}", import.Title, import.FilePath);
        }
    }

    private static async Task StartReplacementSearchAsync(
        IServiceScopeFactory scopeFactory,
        int eventId,
        string? part,
        SportarrDbContext db,
        ILogger logger)
    {
        var evt = await db.Events
            .AsNoTracking()
            .Include(e => e.League)
            .FirstOrDefaultAsync(e => e.Id == eventId);

        if (evt is not { Monitored: true })
        {
            logger.LogInformation(
                "[Pending Import] No replacement search for event {EventId}; it is not monitored", eventId);
            return;
        }

        var qualityProfileId = evt.QualityProfileId ?? evt.League?.QualityProfileId;

        _ = Task.Run(async () =>
        {
            using var scope = scopeFactory.CreateScope();
            var scopedSearch = scope.ServiceProvider.GetRequiredService<AutomaticSearchService>();
            var scopedLogger = scope.ServiceProvider.GetRequiredService<ILogger<AutomaticSearchService>>();
            try
            {
                scopedLogger.LogInformation("[Pending Import] Searching for replacement for event {EventId}, part: {Part}",
                    eventId, part ?? "all");
                await scopedSearch.SearchAndDownloadEventAsync(eventId, qualityProfileId, part, isManualSearch: true);
            }
            catch (Exception ex)
            {
                scopedLogger.LogError(ex, "[Pending Import] Failed to search for replacement for event {EventId}", eventId);
            }
        });
    }

    /// <summary>
    /// Read the import mode the import screen sent. Anything unrecognised
    /// falls back to Auto, which reads the media management settings.
    /// </summary>
    public static PostImportMode ParseImportMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        "copy" => PostImportMode.Copy,
        "hardlink" => PostImportMode.Hardlink,
        "move" => PostImportMode.Move,
        "symlink" => PostImportMode.Symlink,
        _ => PostImportMode.Auto
    };

    /// <summary>
    /// Build the queue item a manually accepted import is transferred with.
    ///
    /// The download client has to travel with it, not just its id. The import
    /// service asks the client whether the torrent is still seeding, and with
    /// no client to ask it answers no. An accepted import then moved a file
    /// that was still being seeded, which broke the seed.
    /// </summary>
    public static DownloadQueueItem BuildManualImportQueueItem(PendingImport import) => new()
    {
        DownloadClientId = import.DownloadClientId,
        DownloadClient = import.DownloadClient,
        DownloadId = import.DownloadId,
        EventId = import.SuggestedEventId!.Value,
        Title = import.Title,
        Size = import.Size,
        Downloaded = import.Size,
        Progress = 100,
        Quality = import.Quality ?? "Unknown",
        Indexer = "Manual Import",
        Status = DownloadStatus.Completed,
        Added = import.Detected,
        CompletedAt = DateTime.UtcNow,
        // A hash means a torrent even when the protocol was never recorded.
        // Read as usenet, the transfer plan moves the file and the seed dies.
        Protocol = !string.IsNullOrEmpty(import.Protocol)
            ? import.Protocol
            : (!string.IsNullOrEmpty(import.TorrentInfoHash) ? "Torrent" : "Unknown"),
        TorrentInfoHash = import.TorrentInfoHash,
        Part = import.SuggestedPart
    };

    private static string? NormalizePendingPartOverride(
        EventFileEditorEndpoints.EventFileEditRequest? overrides, Event evt)
    {
        if (overrides == null || overrides.PartName == null && !overrides.PartNumber.HasValue)
            return null;

        var requestedName = overrides.PartName?.Trim();
        var requestedNumber = overrides.PartNumber;
        var wholeEvent = requestedName != null && EventPartDetector.IsFullEvent(requestedName)
            || requestedNumber is <= 0;
        if (wholeEvent)
        {
            if (requestedName is { Length: > 0 } && !EventPartDetector.IsFullEvent(requestedName) ||
                requestedNumber is > 0)
                throw new InvalidOperationException("The selected part name and number disagree.");
            overrides.PartName = "";
            overrides.PartNumber = 0;
            return EventPartDetector.FullEventSegmentName;
        }

        var parts = EventPartDetector.GetSegmentDefinitions(evt.Sport, evt.Title, evt.League?.Name);
        var part = requestedName != null
            ? parts.FirstOrDefault(value => string.Equals(value.Name, requestedName, StringComparison.OrdinalIgnoreCase))
            : parts.FirstOrDefault(value => value.PartNumber == requestedNumber);
        if (part == null || requestedNumber.HasValue && requestedNumber != part.PartNumber)
            throw new InvalidOperationException("The selected part is not valid for this event.");

        overrides.PartName = part.Name;
        overrides.PartNumber = part.PartNumber;
        return part.Name;
    }
}

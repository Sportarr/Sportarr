using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using System.Globalization;
using System.Text.Json;

namespace Sportarr.Api.Endpoints;

public static class IndexerEndpoints
{
    public static IEndpointRouteBuilder MapIndexerEndpoints(this IEndpointRouteBuilder app)
    {
// API: Indexers Management
app.MapGet("/api/indexer", async (SportarrDbContext db) =>
{
    var indexers = await db.Indexers.OrderBy(i => i.Priority).ToListAsync();

    return Results.Ok(indexers.Select(TransformIndexer).ToList());
});

// Single-indexer read in the same transformed shape as the list. External
// application syncs (see docs/APPLICATION_API.md) fetch one indexer by the
// id they stored to decide whether their copy drifted.
app.MapGet("/api/indexer/{id:int}", async (int id, SportarrDbContext db) =>
{
    var indexer = await db.Indexers.FindAsync(id);
    return indexer is null ? Results.NotFound() : Results.Ok(TransformIndexer(indexer));
});

// Implementation templates: which indexer implementations exist and which
// fields each accepts, in the same shape the CRUD endpoints speak. External
// applications build their payloads from these instead of hardcoding the
// field list, so additive field changes never break them.
app.MapGet("/api/indexer/schema", () =>
{
    return Results.Ok(new[]
    {
        IndexerSchemaTemplate("Newznab", "NewznabSettings"),
        IndexerSchemaTemplate("Torznab", "TorznabSettings"),
    });
});

app.MapPost("/api/indexer", async (HttpRequest request, SportarrDbContext db, ILogger<Program> logger) =>
{
    try
    {
        // Read raw JSON. The frontend sends the fields-array indexer format.
        using var reader = new StreamReader(request.Body);
        var json = await reader.ReadToEndAsync();
        logger.LogDebug("[INDEXER CREATE] Received payload: {Json}", Sportarr.Api.Helpers.SecretRedactor.Json(json));

        // Deserialize as dynamic JSON to extract fields
        var apiIndexer = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);

        // Convert the fields-array format to the Indexer model
        var indexer = new Indexer
        {
            Name = apiIndexer.GetProperty("name").GetString() ?? "Unknown",
            Type = ResolveIndexerType(apiIndexer.GetProperty("implementation").GetString()),
            Url = "",
            ApiKey = "",
            Created = DateTime.UtcNow
        };

        // Extract enable/disable flags if present
        if (apiIndexer.TryGetProperty("enable", out var enable))
        {
            indexer.Enabled = enable.GetBoolean();
        }
        if (apiIndexer.TryGetProperty("enableRss", out var enableRss))
        {
            indexer.EnableRss = enableRss.GetBoolean();
        }
        if (apiIndexer.TryGetProperty("enableAutomaticSearch", out var enableAuto))
        {
            indexer.EnableAutomaticSearch = enableAuto.GetBoolean();
        }
        if (apiIndexer.TryGetProperty("enableInteractiveSearch", out var enableInteractive))
        {
            indexer.EnableInteractiveSearch = enableInteractive.GetBoolean();
        }
        if (apiIndexer.TryGetProperty("priority", out var priority))
        {
            indexer.Priority = priority.GetInt32();
        }

        // Extract fields from the fields array
        if (apiIndexer.TryGetProperty("fields", out var fields))
        {
            foreach (var field in fields.EnumerateArray())
            {
                var fieldName = field.GetProperty("name").GetString();
                var fieldValue = ReadFieldValue(field);

                switch (fieldName)
                {
                    case "baseUrl":
                        indexer.Url = fieldValue?.TrimEnd('/') ?? "";
                        break;
                    case "apiPath":
                        var apiPath = fieldValue ?? "";
                        indexer.ApiPath = string.IsNullOrEmpty(apiPath) ? "" : (apiPath.StartsWith('/') ? apiPath : $"/{apiPath}");
                        break;
                    case "apiKey":
                        indexer.ApiKey = fieldValue;
                        break;
                    case "categories":
                        // An empty value is a deliberate "clear" and must stick.
                        // Silently keeping the old list is why clearing all
                        // categories appeared to revert on save. Empty categories
                        // fall back to the sport defaults at search time.
                        indexer.Categories = string.IsNullOrEmpty(fieldValue)
                            ? new List<string>()
                            : fieldValue.Split(',').Select(c => c.Trim()).ToList();
                        break;
                    case "minimumSeeders":
                        if (int.TryParse(fieldValue, out var minSeeders))
                        {
                            indexer.MinimumSeeders = minSeeders;
                        }
                        break;
                    case "seedRatio":
                        // Invariant parse: the wire value is always period-decimal
                        // ("0.5"), which comma-decimal host locales would misread.
                        // Empty or unparseable clears the value so external managers
                        // can reconcile a cleared setting instead of drifting forever.
                        indexer.SeedRatio = double.TryParse(fieldValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var seedRatio)
                            ? seedRatio
                            : null;
                        break;
                    case "seedTime":
                        indexer.SeedTime = int.TryParse(fieldValue, out var seedTime) ? seedTime : null;
                        break;
                    case "queryLimit":
                        // Empty or non-numeric clears the cap (null = unlimited).
                        indexer.QueryLimit = int.TryParse(fieldValue, out var queryLimit) ? queryLimit : null;
                        break;
                    case "grabLimit":
                        indexer.GrabLimit = int.TryParse(fieldValue, out var grabLimit) ? grabLimit : null;
                        break;
                    case "requestDelayMs":
                        indexer.RequestDelayMs = int.TryParse(fieldValue, out var requestDelayMs) && requestDelayMs > 0
                            ? requestDelayMs
                            : 0;
                        break;
                    case "earlyReleaseLimit":
                        // Null uses the seven-day default. A positive value can tighten it.
                        indexer.EarlyReleaseLimit = int.TryParse(fieldValue, out var earlyLimit) && earlyLimit > 0
                            ? Math.Min(earlyLimit, 7)
                            : null;
                        break;
                    case "cookie":
                        indexer.Cookie = string.IsNullOrWhiteSpace(fieldValue) ? null : fieldValue;
                        break;
                    case "allowZeroSize":
                        indexer.RssAllowZeroSize = string.Equals(fieldValue, "true", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "failDownloads":
                        indexer.FailDownloads = string.IsNullOrWhiteSpace(fieldValue)
                            ? new List<int>()
                            : fieldValue.Split(',', StringSplitOptions.RemoveEmptyEntries)
                                .Select(s => int.TryParse(s.Trim(), out var v) ? (int?)v : null)
                                .Where(v => v.HasValue)
                                .Select(v => v!.Value)
                                .ToList();
                        break;
                    case "downloadClientId":
                        // Empty or 0 means "Use Default" (no assignment).
                        indexer.DownloadClientId = int.TryParse(fieldValue, out var dcId) && dcId > 0
                            ? dcId
                            : null;
                        break;
                    case "animeCategories":
                        indexer.AnimeCategories = string.IsNullOrWhiteSpace(fieldValue)
                            ? null
                            : fieldValue.Split(',').Select(c => c.Trim()).ToList();
                        break;
                    case "seasonPackSeedTime":
                        indexer.SeasonPackSeedTime = int.TryParse(fieldValue, out var packSeedTime)
                            ? packSeedTime
                            : null;
                        break;
                    case "additionalParameters":
                        indexer.AdditionalParameters = string.IsNullOrWhiteSpace(fieldValue) ? null : fieldValue;
                        break;
                    case "multiLanguages":
                        indexer.MultiLanguages = string.IsNullOrWhiteSpace(fieldValue)
                            ? null
                            : fieldValue.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();
                        break;
                    case "rejectBlocklistedTorrentHashes":
                        indexer.RejectBlocklistedTorrentHashes = string.Equals(fieldValue, "true", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "disableSslCertificateValidation":
                        indexer.DisableSslCertificateValidation = string.Equals(fieldValue, "true", StringComparison.OrdinalIgnoreCase);
                        break;
                }
            }
        }

        IndexerTlsPolicy.ClientName(indexer);

        // Auto-detect the parser variant for plain-RSS feeds so the user
        // doesn't have to fiddle with the ezRSS / enclosure /
        // description-regex switches by hand. Searches against RSS fetch
        // the current feed and filter locally, so the search-enable flags
        // are honored as saved (previously they were forced off here,
        // which read as the checkboxes silently unchecking).
        if (indexer.Type == IndexerType.Rss)
        {
            var detectorService = request.HttpContext.RequestServices.GetRequiredService<IndexerSearchService>();
            var detection = await detectorService.DetectRssSettingsAsync(indexer);
            if (!detection.Success)
            {
                logger.LogWarning("[INDEXER CREATE] RSS auto-detect failed for {Name}: {Reason}", indexer.Name, detection.Message);
                return Results.BadRequest(new { success = false, message = detection.Message });
            }
            logger.LogInformation("[INDEXER CREATE] RSS auto-detect: {Summary}", detection.Message);
        }

        logger.LogInformation("[INDEXER CREATE] Creating {Type} indexer: {Name} at {Url}{ApiPath}",
            indexer.Type, indexer.Name, indexer.Url, indexer.ApiPath);

        db.Indexers.Add(indexer);
        await db.SaveChangesAsync();

        return Results.Created($"/api/indexer/{indexer.Id}", indexer);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[INDEXER CREATE] Failed to create indexer");
        return Results.BadRequest(new { success = false, message = $"Failed to create indexer: {ex.Message}" });
    }
});

app.MapPut("/api/indexer/{id:int}", async (int id, HttpRequest request, SportarrDbContext db, ILogger<Program> logger) =>
{
    try
    {
        var indexer = await db.Indexers.FindAsync(id);
        if (indexer is null) return Results.NotFound();

        // Read raw JSON. The frontend sends the fields-array indexer format.
        using var reader = new StreamReader(request.Body);
        var json = await reader.ReadToEndAsync();
        logger.LogDebug("[INDEXER UPDATE] Received payload for ID {Id}: {Json}", id, Sportarr.Api.Helpers.SecretRedactor.Json(json));

        // Deserialize as dynamic JSON to extract fields
        var apiIndexer = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);

        // Update basic fields
        if (apiIndexer.TryGetProperty("name", out var name))
        {
            indexer.Name = name.GetString() ?? indexer.Name;
        }
        if (apiIndexer.TryGetProperty("implementation", out var impl))
        {
            indexer.Type = ResolveIndexerType(impl.GetString());
        }

        // Update enable/disable flags
        if (apiIndexer.TryGetProperty("enable", out var enable))
        {
            indexer.Enabled = enable.GetBoolean();
        }
        if (apiIndexer.TryGetProperty("enableRss", out var enableRss))
        {
            indexer.EnableRss = enableRss.GetBoolean();
        }
        if (apiIndexer.TryGetProperty("enableAutomaticSearch", out var enableAuto))
        {
            indexer.EnableAutomaticSearch = enableAuto.GetBoolean();
        }
        if (apiIndexer.TryGetProperty("enableInteractiveSearch", out var enableInteractive))
        {
            indexer.EnableInteractiveSearch = enableInteractive.GetBoolean();
        }
        if (apiIndexer.TryGetProperty("priority", out var priority))
        {
            indexer.Priority = priority.GetInt32();
        }

        // Extract fields from the fields array
        if (apiIndexer.TryGetProperty("fields", out var fields))
        {
            foreach (var field in fields.EnumerateArray())
            {
                var fieldName = field.GetProperty("name").GetString();
                var fieldValue = ReadFieldValue(field);

                switch (fieldName)
                {
                    case "baseUrl":
                        if (!string.IsNullOrEmpty(fieldValue))
                        {
                            indexer.Url = fieldValue.TrimEnd('/');
                        }
                        break;
                    case "apiPath":
                        var updatedApiPath = fieldValue ?? "";
                        indexer.ApiPath = string.IsNullOrEmpty(updatedApiPath) ? "" : (updatedApiPath.StartsWith('/') ? updatedApiPath : $"/{updatedApiPath}");
                        break;
                    case "apiKey":
                        // Only update API key if a new value is provided (not empty)
                        if (!string.IsNullOrEmpty(fieldValue))
                        {
                            indexer.ApiKey = fieldValue;
                        }
                        break;
                    case "categories":
                        // An empty value is a deliberate "clear" and must stick.
                        // Silently keeping the old list is why clearing all
                        // categories appeared to revert on save. Empty categories
                        // fall back to the sport defaults at search time.
                        indexer.Categories = string.IsNullOrEmpty(fieldValue)
                            ? new List<string>()
                            : fieldValue.Split(',').Select(c => c.Trim()).ToList();
                        break;
                    case "minimumSeeders":
                        if (int.TryParse(fieldValue, out var minSeeders))
                        {
                            indexer.MinimumSeeders = minSeeders;
                        }
                        break;
                    case "seedRatio":
                        // Invariant parse: the wire value is always period-decimal
                        // ("0.5"), which comma-decimal host locales would misread.
                        // Empty or unparseable clears the value so external managers
                        // can reconcile a cleared setting instead of drifting forever.
                        indexer.SeedRatio = double.TryParse(fieldValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var seedRatio)
                            ? seedRatio
                            : null;
                        break;
                    case "seedTime":
                        indexer.SeedTime = int.TryParse(fieldValue, out var seedTime) ? seedTime : null;
                        break;
                    case "queryLimit":
                        // Empty or non-numeric clears the cap (null = unlimited).
                        indexer.QueryLimit = int.TryParse(fieldValue, out var queryLimit) ? queryLimit : null;
                        break;
                    case "grabLimit":
                        indexer.GrabLimit = int.TryParse(fieldValue, out var grabLimit) ? grabLimit : null;
                        break;
                    case "requestDelayMs":
                        indexer.RequestDelayMs = int.TryParse(fieldValue, out var requestDelayMs) && requestDelayMs > 0
                            ? requestDelayMs
                            : 0;
                        break;
                    case "earlyReleaseLimit":
                        // Null uses the seven-day default. A positive value can tighten it.
                        indexer.EarlyReleaseLimit = int.TryParse(fieldValue, out var earlyLimitUpdate) && earlyLimitUpdate > 0
                            ? Math.Min(earlyLimitUpdate, 7)
                            : null;
                        break;
                    case "cookie":
                        indexer.Cookie = string.IsNullOrWhiteSpace(fieldValue) ? null : fieldValue;
                        break;
                    case "allowZeroSize":
                        indexer.RssAllowZeroSize = string.Equals(fieldValue, "true", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "failDownloads":
                        indexer.FailDownloads = string.IsNullOrWhiteSpace(fieldValue)
                            ? new List<int>()
                            : fieldValue.Split(',', StringSplitOptions.RemoveEmptyEntries)
                                .Select(s => int.TryParse(s.Trim(), out var v) ? (int?)v : null)
                                .Where(v => v.HasValue)
                                .Select(v => v!.Value)
                                .ToList();
                        break;
                    case "downloadClientId":
                        // Empty or 0 means "Use Default" and must clear the
                        // assignment. This field was silently dropped before,
                        // so the selection always reverted on save (#198).
                        indexer.DownloadClientId = int.TryParse(fieldValue, out var dcId) && dcId > 0
                            ? dcId
                            : null;
                        break;
                    case "animeCategories":
                        indexer.AnimeCategories = string.IsNullOrWhiteSpace(fieldValue)
                            ? null
                            : fieldValue.Split(',').Select(c => c.Trim()).ToList();
                        break;
                    case "seasonPackSeedTime":
                        indexer.SeasonPackSeedTime = int.TryParse(fieldValue, out var packSeedTime)
                            ? packSeedTime
                            : null;
                        break;
                    case "additionalParameters":
                        indexer.AdditionalParameters = string.IsNullOrWhiteSpace(fieldValue) ? null : fieldValue;
                        break;
                    case "multiLanguages":
                        indexer.MultiLanguages = string.IsNullOrWhiteSpace(fieldValue)
                            ? null
                            : fieldValue.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();
                        break;
                    case "rejectBlocklistedTorrentHashes":
                        indexer.RejectBlocklistedTorrentHashes = string.Equals(fieldValue, "true", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "disableSslCertificateValidation":
                        indexer.DisableSslCertificateValidation = string.Equals(fieldValue, "true", StringComparison.OrdinalIgnoreCase);
                        break;
                }
            }
        }

        // Update tags (explicitly mark as modified to ensure EF Core detects JSON list changes)
        if (apiIndexer.TryGetProperty("tags", out var indexerTags))
        {
            indexer.Tags = System.Text.Json.JsonSerializer.Deserialize<List<int>>(indexerTags.GetRawText()) ?? new();
            db.Entry(indexer).Property(i => i.Tags).IsModified = true;
        }

        IndexerTlsPolicy.ClientName(indexer);
        indexer.LastModified = DateTime.UtcNow;

        logger.LogInformation("[INDEXER UPDATE] Updated {Type} indexer: {Name} at {Url}{ApiPath}",
            indexer.Type, indexer.Name, indexer.Url, indexer.ApiPath);

        await db.SaveChangesAsync();
        return Results.Ok(indexer);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[INDEXER UPDATE] Failed to update indexer {Id}", id);
        return Results.BadRequest(new { success = false, message = $"Failed to update indexer: {ex.Message}" });
    }
});

app.MapDelete("/api/indexer/{id:int}", async (int id, SportarrDbContext db) =>
{
    var indexer = await db.Indexers.FindAsync(id);
    if (indexer is null) return Results.NotFound();

    db.Indexers.Remove(indexer);
    await db.SaveChangesAsync();
    return Results.NoContent();
});

// API: Bulk delete indexers
app.MapPost("/api/indexer/bulk/delete", async (HttpRequest request, SportarrDbContext db, ILogger<Program> logger) =>
{
    using var reader = new StreamReader(request.Body);
    var json = await reader.ReadToEndAsync();
    logger.LogInformation("[INDEXER] POST /api/indexer/bulk/delete - Request: {Json}", json);

    try
    {
        var bulkRequest = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);

        // Parse IDs from request body { "ids": [1, 2, 3] }
        var ids = new List<int>();
        if (bulkRequest.TryGetProperty("ids", out var idsArray) && idsArray.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            ids = idsArray.EnumerateArray().Select(x => x.GetInt32()).ToList();
        }

        if (!ids.Any())
        {
            return Results.BadRequest(new { error = "No indexer IDs provided" });
        }

        // Find all indexers to delete
        var indexersToDelete = await db.Indexers
            .Where(i => ids.Contains(i.Id))
            .ToListAsync();

        if (!indexersToDelete.Any())
        {
            return Results.NotFound(new { error = "No indexers found with the provided IDs" });
        }

        var deletedNames = indexersToDelete.Select(i => i.Name).ToList();
        var deletedCount = indexersToDelete.Count;

        db.Indexers.RemoveRange(indexersToDelete);
        await db.SaveChangesAsync();

        logger.LogInformation("[INDEXER] Bulk deleted {Count} indexers: {Names}", deletedCount, string.Join(", ", deletedNames));

        return Results.Ok(new { deletedCount, deletedIds = ids, deletedNames });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[INDEXER] Error during bulk delete");
        return Results.BadRequest(new { error = ex.Message });
    }
});

// API: Clear all indexer rate limits
app.MapPost("/api/indexer/clearratelimits", async (
    IndexerStatusService indexerStatusService,
    ILogger<Program> logger) =>
{
    logger.LogInformation("[INDEXER] Clearing all indexer rate limits");
    var clearedCount = await indexerStatusService.ClearAllRateLimitsAsync();
    return Results.Ok(new { success = true, cleared = clearedCount });
});

// API: Release Search (Indexer Integration)
app.MapPost("/api/release/search", async (
    ReleaseSearchRequest request,
    IndexerSearchService indexerSearchService,
    SportarrDbContext db) =>
{
    // Search all enabled indexers
    var results = await indexerSearchService.SearchAllIndexersAsync(request.Query, request.MaxResultsPerIndexer);

    // If quality profile ID is provided, select best release
    if (request.QualityProfileId.HasValue)
    {
        var qualityProfile = await db.QualityProfiles.FindAsync(request.QualityProfileId.Value);
        if (qualityProfile != null)
        {
            var bestRelease = indexerSearchService.SelectBestRelease(results, qualityProfile);
            if (bestRelease != null)
            {
                results = new List<ReleaseSearchResult> { bestRelease };
            }
        }
    }

    return Results.Ok(results);
});

// API: Fetch supported categories for an in-progress indexer config.
// Used by the indexer edit form to render a multi-select
// of named categories rather than a free-text comma-separated ID box.
// Takes the same payload shape as /api/indexer/test (a
// fields array) so the frontend can probe before save without
// persisting anything.
app.MapPost("/api/indexer/caps", async (
    HttpRequest request,
    IHttpClientFactory httpClientFactory,
    ILoggerFactory loggerFactory,
    ILogger<Program> logger) =>
{
    try
    {
        using var reader = new StreamReader(request.Body);
        var json = await reader.ReadToEndAsync();
        var apiIndexer = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);

        var implementation = apiIndexer.TryGetProperty("implementation", out var implProp)
            ? implProp.GetString()
            : null;
        var indexerType = ResolveIndexerType(implementation);

        // Caps lookup only makes sense for Newznab/Torznab. Plain RSS
        // feeds don't expose a /caps endpoint.
        if (indexerType != IndexerType.Torznab && indexerType != IndexerType.Newznab)
        {
            return Results.BadRequest(new { success = false, message = "Caps lookup is only supported for Newznab and Torznab indexers." });
        }

        var probe = new Indexer
        {
            Name = apiIndexer.TryGetProperty("name", out var n) ? (n.GetString() ?? "Probe") : "Probe",
            Type = indexerType,
            Url = "",
            ApiKey = ""
        };

        if (apiIndexer.TryGetProperty("fields", out var fields))
        {
            foreach (var field in fields.EnumerateArray())
            {
                var fieldName = field.GetProperty("name").GetString();
                var fieldValue = ReadFieldValue(field);
                switch (fieldName)
                {
                    case "baseUrl":
                        probe.Url = fieldValue?.TrimEnd('/') ?? "";
                        break;
                    case "apiPath":
                        var apiPath = fieldValue ?? "/api";
                        probe.ApiPath = apiPath.StartsWith('/') ? apiPath : $"/{apiPath}";
                        break;
                    case "apiKey":
                        probe.ApiKey = fieldValue;
                        break;
                    case "disableSslCertificateValidation":
                        probe.DisableSslCertificateValidation = string.Equals(fieldValue, "true", StringComparison.OrdinalIgnoreCase);
                        break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(probe.Url))
        {
            return Results.BadRequest(new { success = false, message = "baseUrl is required to fetch categories." });
        }

        // Newznab and Torznab share the same caps XML schema, so we
        // route both through TorznabClient.GetCapabilitiesAsync. Caps
        // lookup doesn't need quality detection, so we omit it.
        var httpClient = httpClientFactory.CreateClient(IndexerTlsPolicy.ClientName(probe));
        var torznabLogger = loggerFactory.CreateLogger<TorznabClient>();
        var client = new TorznabClient(httpClient, torznabLogger);

        var caps = await client.GetCapabilitiesAsync(probe);
        if (caps == null)
        {
            return Results.BadRequest(new { success = false, message = "Could not reach the indexer's caps endpoint. Check the URL and API key." });
        }

        var categoryDtos = caps.Categories
            .Where(c => !string.IsNullOrWhiteSpace(c.Id) && !string.IsNullOrWhiteSpace(c.Name))
            .Select(c => new { id = c.Id, name = c.Name })
            .ToList();

        logger.LogInformation("[INDEXER CAPS] Fetched {Count} categories from {Url}", categoryDtos.Count, probe.Url);
        return Results.Ok(new { success = true, categories = categoryDtos });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[INDEXER CAPS] Error fetching caps: {Message}", ex.Message);
        return Results.BadRequest(new { success = false, message = $"Failed to fetch categories: {ex.Message}" });
    }
});

// API: Test indexer connection
app.MapPost("/api/indexer/test", async (
    HttpRequest request,
    IndexerSearchService indexerSearchService,
    ILogger<Program> logger) =>
{
    try
    {
        // Read raw JSON. The frontend sends the fields-array indexer format.
        using var reader = new StreamReader(request.Body);
        var json = await reader.ReadToEndAsync();
        logger.LogInformation("[INDEXER TEST] Received payload: {Json}", Sportarr.Api.Helpers.SecretRedactor.Json(json));

        // Deserialize as dynamic JSON to extract fields
        var apiIndexer = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);

        // Convert the fields-array format to the Indexer model
        var indexer = new Indexer
        {
            Name = apiIndexer.GetProperty("name").GetString() ?? "Test",
            Type = ResolveIndexerType(apiIndexer.GetProperty("implementation").GetString()),
            Url = "",
            ApiKey = ""
        };

        // Extract fields from the fields array
        if (apiIndexer.TryGetProperty("fields", out var fields))
        {
            foreach (var field in fields.EnumerateArray())
            {
                var fieldName = field.GetProperty("name").GetString();
                var fieldValue = ReadFieldValue(field);

                switch (fieldName)
                {
                    case "baseUrl":
                        // Trim trailing slash from baseUrl to avoid double slashes
                        indexer.Url = fieldValue?.TrimEnd('/') ?? "";
                        break;
                    case "apiPath":
                        // Ensure apiPath starts with slash
                        var apiPath = fieldValue ?? "/api";
                        indexer.ApiPath = apiPath.StartsWith('/') ? apiPath : $"/{apiPath}";
                        break;
                    case "apiKey":
                        indexer.ApiKey = fieldValue;
                        break;
                    case "disableSslCertificateValidation":
                        indexer.DisableSslCertificateValidation = string.Equals(fieldValue, "true", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "categories":
                        if (!string.IsNullOrEmpty(fieldValue))
                        {
                            indexer.Categories = fieldValue.Split(',').ToList();
                        }
                        break;
                    case "minimumSeeders":
                        if (int.TryParse(fieldValue, out var minSeeders))
                        {
                            indexer.MinimumSeeders = minSeeders;
                        }
                        break;
                    case "cookie":
                        indexer.Cookie = string.IsNullOrWhiteSpace(fieldValue) ? null : fieldValue;
                        break;
                    case "allowZeroSize":
                        indexer.RssAllowZeroSize = string.Equals(fieldValue, "true", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "failDownloads":
                        indexer.FailDownloads = string.IsNullOrWhiteSpace(fieldValue)
                            ? new List<int>()
                            : fieldValue.Split(',', StringSplitOptions.RemoveEmptyEntries)
                                .Select(s => int.TryParse(s.Trim(), out var v) ? (int?)v : null)
                                .Where(v => v.HasValue)
                                .Select(v => v!.Value)
                                .ToList();
                        break;
                }
            }
        }

        IndexerTlsPolicy.ClientName(indexer);
        logger.LogInformation("[INDEXER TEST] Testing {Type} indexer: {Name} at {Url}{ApiPath}",
            indexer.Type, indexer.Name, indexer.Url, indexer.ApiPath);
        logger.LogInformation("[INDEXER TEST] ApiKey present: {HasApiKey}, Categories: {Categories}",
            !string.IsNullOrEmpty(indexer.ApiKey), string.Join(",", indexer.Categories ?? new List<string>()));

        // Plain-RSS test path is special: instead of a yes/no probe, run
        // the auto-detector. The user gets back a friendly summary of
        // what was discovered ("Detected ezRSS" / "Generic — size from
        // <description>") so they can verify the parser variant before
        // saving.
        if (indexer.Type == IndexerType.Rss)
        {
            var detection = await indexerSearchService.DetectRssSettingsAsync(indexer);
            if (detection.Success)
            {
                logger.LogInformation("[INDEXER TEST] ✓ RSS test succeeded for {Name}: {Summary}", indexer.Name, detection.Message);
                return Results.Ok(new { success = true, message = detection.Message });
            }
            logger.LogWarning("[INDEXER TEST] ✗ RSS test failed for {Name}: {Reason}", indexer.Name, detection.Message);
            return Results.BadRequest(new { success = false, message = detection.Message });
        }

        var success = await indexerSearchService.TestIndexerAsync(indexer);

        if (success)
        {
            logger.LogInformation("[INDEXER TEST] ✓ Test succeeded for {Name}", indexer.Name);
            return Results.Ok(new { success = true, message = "Connection successful" });
        }

        logger.LogWarning("[INDEXER TEST] ✗ Test failed for {Name}", indexer.Name);
        return Results.BadRequest(new { success = false, message = "Connection failed" });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[INDEXER TEST] Error testing indexer: {Message}", ex.Message);
        return Results.BadRequest(new { success = false, message = $"Test failed: {ex.Message}" });
    }
});

// API: Verify a saved indexer with one real query. Unlike the payload
// diagnostic above, a success refreshes the saved row's query health. The
// query goes through the same admission, pacing and quota accounting a
// real search uses.
app.MapPost("/api/indexer/{id:int}/test", async (
    int id,
    SportarrDbContext db,
    IndexerSearchService indexerSearchService,
    IndexerStatusService indexerStatusService,
    ILogger<Program> logger) =>
{
    try
    {
        var indexer = await db.Indexers.FirstOrDefaultAsync(i => i.Id == id);
        if (indexer is null)
        {
            logger.LogWarning("[INDEXER TEST] Saved test requested for unknown indexer {Id}", id);
            return Results.NotFound(new { success = false, message = "Indexer not found" });
        }

        if (!indexer.Enabled || indexer.Type is not (IndexerType.Torznab or IndexerType.Newznab))
            return Results.BadRequest(new { success = false, message = "An enabled saved Torznab or Newznab indexer is required" });

        var startedAt = DateTime.UtcNow;
        var outcome = await indexerSearchService.TestSavedIndexerAsync(indexer);

        if (outcome.Failure is IndexerQueryAdmissionException admission)
        {
            logger.LogInformation("[INDEXER TEST] Admission denied the saved test for {Name}: {Reason}", indexer.Name, admission.Message);
            return Results.BadRequest(new { success = false, message = admission.Message });
        }

        if (outcome.Failure is IndexerRateLimitException rateLimit)
        {
            await indexerStatusService.RecordRateLimitedAsync(indexer.Id, rateLimit.RetryAfter);
            logger.LogWarning("[INDEXER TEST] Provider rate limited the saved test for {Name}", indexer.Name);
            return Results.BadRequest(new { success = false, message = "The indexer rate limited the test query (HTTP 429)." });
        }

        // A parsed document with broken paging metadata is not a complete
        // valid query response, so it must not refresh the row's health.
        if (outcome.Failure is not null || !outcome.SatisfiesRequest)
        {
            logger.LogWarning("[INDEXER TEST] Saved test for {Name} got no complete valid query response: {Reason}",
                indexer.Name, outcome.Failure?.Message ?? outcome.Termination.ToString());
            return Results.BadRequest(new { success = false, message = "The saved indexer did not return a complete valid query response." });
        }

        var healthUpdated = await indexerStatusService.RecordSavedTestSuccessAsync(indexer, startedAt);
        if (!healthUpdated)
        {
            logger.LogWarning("[INDEXER TEST] Row or health state changed during the saved test for {Name}", indexer.Name);
            return Results.BadRequest(new { success = false, message = "Configuration or health state changed during the test." });
        }

        logger.LogInformation("[INDEXER TEST] ✓ Saved test succeeded for {Name}", indexer.Name);
        return Results.Ok(new { success = true, message = "Query successful; saved indexer query health updated" });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[INDEXER TEST] Error running saved test for indexer {Id}: {Message}", id, ex.Message);
        return Results.BadRequest(new { success = false, message = $"Test failed: {ex.Message}" });
    }
});

        return app;
    }

    /// <summary>
    /// Map the upstream-style implementation string to our IndexerType
    /// enum. The frontend templates send "Newznab" / "Torznab" / "Rss"
    /// / "TorrentRss" / "Torrent RSS Feed" interchangeably depending on
    /// where the template label was authored, so we tolerate all of them
    /// and default to Torznab on anything unrecognized to preserve
    /// existing behavior.
    /// </summary>
    private static IndexerType ResolveIndexerType(string? implementation)
    {
        var key = implementation?.Trim().ToLowerInvariant() ?? "";
        return key switch
        {
            "newznab" => IndexerType.Newznab,
            "rss" or "torrentrss" or "torrent rss feed" => IndexerType.Rss,
            "broadcasthenet" or "btn" => IndexerType.BroadcasTheNet, // "btn" kept for legacy/import compat
            _ => IndexerType.Torznab,
        };
    }

    /// <summary>
    /// The transformed indexer shape shared by the list, single-read, and
    /// schema endpoints: implementation string, flat enable flags, and a
    /// fields array. Categories serialize as a comma-joined string (the shape
    /// the web frontend edits); the write endpoints accept both that and a
    /// JSON array of category ids.
    /// </summary>
    private static object TransformIndexer(Indexer i) => new
    {
        id = i.Id,
        name = i.Name,
        implementation = i.Type.ToString(), // Torznab, Newznab, Rss, Torrent
        configContract = i.Type == IndexerType.Newznab ? "NewznabSettings" : "TorznabSettings",
        enable = i.Enabled,
        enableRss = i.EnableRss,
        enableAutomaticSearch = i.EnableAutomaticSearch,
        enableInteractiveSearch = i.EnableInteractiveSearch,
        priority = i.Priority,
        fields = new object[]
        {
            new { name = "baseUrl", value = i.Url },
            new { name = "apiPath", value = i.ApiPath },
            new { name = "apiKey", value = i.ApiKey ?? "" },
            new { name = "categories", value = string.Join(",", i.Categories) },
            new { name = "animeCategories", value = i.AnimeCategories != null ? string.Join(",", i.AnimeCategories) : "" },
            new { name = "minimumSeeders", value = i.MinimumSeeders.ToString() },
            new { name = "seedRatio", value = i.SeedRatio?.ToString(CultureInfo.InvariantCulture) ?? "" },
            new { name = "seedTime", value = i.SeedTime?.ToString() ?? "" },
            new { name = "queryLimit", value = i.QueryLimit?.ToString() ?? "" },
            new { name = "grabLimit", value = i.GrabLimit?.ToString() ?? "" },
            new { name = "requestDelayMs", value = i.RequestDelayMs.ToString() },
            new { name = "seasonPackSeedTime", value = i.SeasonPackSeedTime?.ToString() ?? "" },
            new { name = "earlyReleaseLimit", value = i.EarlyReleaseLimit?.ToString() ?? "" },
            new { name = "additionalParameters", value = i.AdditionalParameters ?? "" },
            new { name = "multiLanguages", value = i.MultiLanguages != null ? string.Join(",", i.MultiLanguages) : "" },
            new { name = "rejectBlocklistedTorrentHashes", value = i.RejectBlocklistedTorrentHashes.ToString() },
            new { name = "disableSslCertificateValidation", value = i.DisableSslCertificateValidation.ToString().ToLowerInvariant() },
            new { name = "downloadClientId", value = i.DownloadClientId?.ToString() ?? "" },
            new { name = "cookie", value = i.Cookie ?? "" },
            new { name = "allowZeroSize", value = i.RssAllowZeroSize.ToString().ToLowerInvariant() },
            new { name = "failDownloads", value = string.Join(",", i.FailDownloads ?? new List<int>()) }
        },
        tags = i.Tags ?? new List<int>()
    };

    /// <summary>
    /// An empty indexer in the transformed shape, used by the schema endpoint
    /// as the template for one implementation. Field defaults mirror what the
    /// add dialog starts from.
    /// </summary>
    private static object IndexerSchemaTemplate(string implementation, string configContract) => new
    {
        id = 0,
        name = "",
        implementation,
        configContract,
        enable = true,
        enableRss = true,
        enableAutomaticSearch = true,
        enableInteractiveSearch = true,
        priority = 25,
        fields = new object[]
        {
            new { name = "baseUrl", value = "" },
            new { name = "apiPath", value = "/api" },
            new { name = "apiKey", value = "" },
            new { name = "categories", value = "" },
            new { name = "minimumSeeders", value = "1" },
            new { name = "seedRatio", value = "" },
            new { name = "seedTime", value = "" },
            new { name = "queryLimit", value = "" },
            new { name = "grabLimit", value = "" },
            new { name = "requestDelayMs", value = "0" },
            new { name = "seasonPackSeedTime", value = "" },
            new { name = "additionalParameters", value = "" },
            new { name = "rejectBlocklistedTorrentHashes", value = "false" },
            new { name = "disableSslCertificateValidation", value = "false" }
        },
        tags = new List<int>()
    };

    /// <summary>
    /// Read a field's value tolerantly. The web frontend sends every value as
    /// a string, but external application syncs built against the documented
    /// contract send JSON-typed values: categories as an array of ints,
    /// enabled flags as booleans, seeders as numbers. GetString() on any of
    /// those throws, so this normalizes every shape to the string form the
    /// field switch already understands (arrays become comma-joined).
    /// </summary>
    private static string? ReadFieldValue(System.Text.Json.JsonElement field)
    {
        if (!field.TryGetProperty("value", out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            System.Text.Json.JsonValueKind.String => value.GetString(),
            System.Text.Json.JsonValueKind.Number => value.GetRawText(),
            System.Text.Json.JsonValueKind.True => "true",
            System.Text.Json.JsonValueKind.False => "false",
            System.Text.Json.JsonValueKind.Array => string.Join(",",
                value.EnumerateArray().Select(e =>
                    e.ValueKind == System.Text.Json.JsonValueKind.String ? e.GetString() : e.GetRawText())),
            _ => null,
        };
    }
}

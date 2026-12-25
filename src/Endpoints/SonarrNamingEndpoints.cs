using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Endpoints;

public static class SonarrNamingEndpoints
{
    private static readonly string[] EpisodeTokens =
    {
        "{Episode}", "{Event Title}", "{Event Title The}", "{Event CleanTitle}", "{Original Title}", "{Original Filename}"
    };

    private static readonly string[] PartTokens = { "{Part}", "{Part Name}" };

    // BuildLeagueFolderName replaces only these tokens.
    private static readonly string[] LeagueFolderTokens = { "{Series}", "{League}", "{Sport}" };

    public static IEndpointRouteBuilder MapSonarrNamingEndpoints(this IEndpointRouteBuilder app)
    {
        // GET /api/v3/config/naming - File and folder naming (v3 format).
        // Sync tools read it on every run and report an error without it.
        app.MapGet("/api/v3/config/naming", GetNamingAsync);
        app.MapGet("/api/v3/config/naming/{id:int}", (int id, SportarrDbContext db, ConfigService config, ILogger<Program> logger) =>
            GetNamingAsync(db, config, logger));

        // PUT /api/v3/config/naming - Update file and folder naming.
        app.MapPut("/api/v3/config/naming", UpdateNamingAsync);
        app.MapPut("/api/v3/config/naming/{id:int}", (int id, HttpContext context, SportarrDbContext db, ConfigService config, FileNamingService naming, ILogger<Program> logger) =>
            UpdateNamingAsync(context, db, config, naming, logger));

        return app;
    }

    private static async Task<IResult> GetNamingAsync(SportarrDbContext db, ConfigService configService, ILogger<Program> logger)
    {
        logger.LogDebug("[V3-COMPAT] GET /api/v3/config/naming");

        var config = await configService.GetConfigAsync();
        var settings = await db.MediaManagementSettings.AsNoTracking().FirstOrDefaultAsync() ?? new MediaManagementSettings();
        return Results.Ok(ToV3Naming(config, settings));
    }

    private static async Task<IResult> UpdateNamingAsync(
        HttpContext context, SportarrDbContext db, ConfigService configService, FileNamingService naming, ILogger<Program> logger)
    {
        using var reader = new StreamReader(context.Request.Body);
        var json = await reader.ReadToEndAsync();
        logger.LogInformation("[V3-COMPAT] PUT /api/v3/config/naming - {Json}", json);

        bool? renameEvents;
        bool? replaceIllegal;
        string? fileFormat;
        string? leagueFormat;
        string? seasonFormat;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Results.BadRequest(new { error = "Invalid JSON body" });
            }

            renameEvents = ReadBool(root, "renameEpisodes");
            replaceIllegal = ReadBool(root, "replaceIllegalCharacters");
            fileFormat = ReadString(root, "standardEpisodeFormat");
            leagueFormat = ReadString(root, "seriesFolderFormat");
            seasonFormat = ReadString(root, "seasonFolderFormat");
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "Invalid JSON body" });
        }

        var settings = await db.MediaManagementSettings.FirstOrDefaultAsync();
        if (settings == null)
        {
            settings = new MediaManagementSettings();
            db.MediaManagementSettings.Add(settings);
        }

        // Unknown tokens vanish from the finished name, so a format written for
        // TV episodes would give files that share one name. Keep the stored
        // format in that case. The reply shows the value that is in use.
        var fileTokens = naming.GetAvailableFileTokens().Append("{Part Name Disabled}").ToList();
        var config = await configService.GetConfigAsync();
        if (config.EnableMultiPartEpisodes && fileFormat != null && fileFormat != settings.StandardFileFormat
            && !PartTokens.Any(fileFormat.Contains))
        {
            // Without a part token, all parts of one fight card get the same name.
            logger.LogWarning("[V3-COMPAT] Kept the current standardEpisodeFormat '{Stored}'. The new value '{Incoming}' has no part token and multi-part events are on",
                settings.StandardFileFormat, fileFormat);
            fileFormat = null;
        }

        settings.StandardFileFormat = ChooseFormat(
            "standardEpisodeFormat", fileFormat, settings.StandardFileFormat, fileTokens, EpisodeTokens, logger);
        settings.LeagueFolderFormat = ChooseFormat(
            "seriesFolderFormat", leagueFormat, settings.LeagueFolderFormat, LeagueFolderTokens, new[] { "{Series}", "{League}" }, logger);
        settings.SeasonFolderFormat = ChooseFormat(
            "seasonFolderFormat", seasonFormat, settings.SeasonFolderFormat, naming.GetAvailableFolderTokens(), new[] { "{Season}", "{Year}" }, logger);

        // Config.xml and the settings row both hold these two values.
        var newRename = renameEvents ?? config.RenameEvents;
        var newReplace = replaceIllegal ?? config.ReplaceIllegalCharacters;
        settings.RenameEvents = newRename;
        settings.ReplaceIllegalCharacters = newReplace;
        settings.LastModified = DateTime.UtcNow;
        await db.SaveChangesAsync();

        if (newRename != config.RenameEvents || newReplace != config.ReplaceIllegalCharacters)
        {
            await configService.UpdateConfigAsync(c =>
            {
                c.RenameEvents = newRename;
                c.ReplaceIllegalCharacters = newReplace;
            });
            config = await configService.GetConfigAsync();
        }

        return Results.Ok(ToV3Naming(config, settings));
    }

    private static string ChooseFormat(
        string field, string? incoming, string stored, IReadOnlyCollection<string> allowedTokens, IReadOnlyCollection<string> requiredTokens, ILogger logger)
    {
        if (incoming == null || incoming == stored)
        {
            return stored;
        }

        var tokens = Regex.Matches(incoming, @"\{[^{}]*\}").Select(m => m.Value).ToList();
        var rest = Regex.Replace(incoming, @"\{[^{}]*\}", string.Empty);
        var unknown = tokens.Where(t => !allowedTokens.Contains(t)).Distinct().ToList();

        string? problem = null;
        if (unknown.Count > 0)
        {
            problem = $"it uses tokens that do not exist here: {string.Join(", ", unknown)}";
        }
        else if (rest.IndexOfAny(new[] { '{', '}', '/', '\\' }) >= 0)
        {
            problem = "it holds a brace or a path separator outside a token";
        }
        else if (!tokens.Any(requiredTokens.Contains))
        {
            problem = $"it needs one of: {string.Join(", ", requiredTokens)}";
        }

        if (problem == null)
        {
            return incoming;
        }

        logger.LogWarning("[V3-COMPAT] Kept the current {Field} '{Stored}'. The new value '{Incoming}' cannot be used because {Problem}",
            field, stored, incoming, problem);
        return stored;
    }

    private static object ToV3Naming(Config config, MediaManagementSettings settings) => new
    {
        id = 1,
        renameEpisodes = config.RenameEvents,
        replaceIllegalCharacters = config.ReplaceIllegalCharacters,
        colonReplacementFormat = 0,
        customColonReplacementFormat = string.Empty,
        multiEpisodeStyle = 0,
        standardEpisodeFormat = settings.StandardFileFormat,
        dailyEpisodeFormat = settings.StandardFileFormat,
        animeEpisodeFormat = settings.StandardFileFormat,
        seriesFolderFormat = settings.LeagueFolderFormat,
        seasonFolderFormat = settings.SeasonFolderFormat,
        specialsFolderFormat = settings.SeasonFolderFormat
    };

    private static bool? ReadBool(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : throw new JsonException($"'{property}' must be true or false.");
    }

    private static string? ReadString(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : throw new JsonException($"'{property}' must be text.");
    }
}

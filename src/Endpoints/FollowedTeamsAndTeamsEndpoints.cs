using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Models.Requests;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Interfaces;
using Sportarr.Api.Validators;
using System.Text.Json;

namespace Sportarr.Api.Endpoints;

public static class FollowedTeamsAndTeamsEndpoints
{
    public static IEndpointRouteBuilder MapFollowedTeamsAndTeamsEndpoints(this IEndpointRouteBuilder app)
    {
// API: Get supported sports for team following
app.MapGet("/api/followed-teams/supported-sports", () =>
{
    var sports = TeamLeagueDiscoveryService.GetSupportedSportsList();
    return Results.Ok(new
    {
        sports,
        // Built from the same list the gate enforces so this message can
        // never drift out of sync with what actually works.
        message = $"Follow Team is currently available for {string.Join(", ", sports)}. Want support for other sports? Open a GitHub issue or ask on Discord."
    });
});

// API: Get all followed teams
app.MapGet("/api/followed-teams", async (SportarrDbContext db) =>
{
    var followedTeams = await db.FollowedTeams
        .AsNoTracking()
        .OrderBy(ft => ft.Sport)
        .ThenBy(ft => ft.Name)
        .ToListAsync();

    return Results.Ok(followedTeams);
});

// API: Follow a team (add to followed teams)
app.MapPost("/api/followed-teams", async (HttpContext context, SportarrDbContext db, SportarrApiClient sportsDbClient, ILogger<Program> logger) =>
{
    try
    {
        var body = await context.Request.ReadFromJsonAsync<JsonElement>();

        var externalId = body.TryGetProperty("externalId", out var extIdProp) ? extIdProp.GetString() : null;
        var name = body.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
        var sport = body.TryGetProperty("sport", out var sportProp) ? sportProp.GetString() : null;
        var badgeUrl = body.TryGetProperty("badgeUrl", out var badgeProp) ? badgeProp.GetString() : null;

        if (string.IsNullOrEmpty(externalId) || string.IsNullOrEmpty(name) || string.IsNullOrEmpty(sport))
        {
            return Results.BadRequest(new { error = "externalId, name, and sport are required" });
        }

        // Check if sport is supported
        if (!TeamLeagueDiscoveryService.IsSportSupported(sport))
        {
            return Results.BadRequest(new { error = $"Sport '{sport}' is not supported for team following. Supported sports: {string.Join(", ", TeamLeagueDiscoveryService.GetSupportedSportsList())}" });
        }

        // Check if team is already followed
        var existing = await db.FollowedTeams.FirstOrDefaultAsync(ft => ft.ExternalId == externalId);
        if (existing != null)
        {
            return Results.Conflict(new { error = "Team is already being followed", team = existing });
        }

        var followedTeam = new FollowedTeam
        {
            ExternalId = externalId,
            Name = name,
            Sport = sport,
            BadgeUrl = badgeUrl,
            Added = DateTime.UtcNow
        };

        db.FollowedTeams.Add(followedTeam);
        await db.SaveChangesAsync();

        logger.LogInformation("[FOLLOWED-TEAMS] Added team {Name} ({ExternalId}) to followed teams", name, externalId);

        return Results.Created($"/api/followed-teams/{followedTeam.Id}", followedTeam);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[FOLLOWED-TEAMS] Error following team");
        return Results.Problem(detail: ex.Message, statusCode: 500, title: "Error following team");
    }
});

// API: Unfollow a team (remove from followed teams)
app.MapDelete("/api/followed-teams/{id:int}", async (int id, SportarrDbContext db, ILogger<Program> logger) =>
{
    var followedTeam = await db.FollowedTeams.FindAsync(id);
    if (followedTeam == null)
    {
        return Results.NotFound(new { error = "Followed team not found" });
    }

    db.FollowedTeams.Remove(followedTeam);
    await db.SaveChangesAsync();

    logger.LogInformation("[FOLLOWED-TEAMS] Removed team {Name} ({ExternalId}) from followed teams", followedTeam.Name, followedTeam.ExternalId);

    return Results.Ok(new { message = $"Unfollowed team: {followedTeam.Name}" });
});

// API: Discover leagues for a followed team
app.MapGet("/api/followed-teams/{id:int}/leagues", async (int id, SportarrDbContext db, TeamLeagueDiscoveryService discoveryService, ILogger<Program> logger) =>
{
    var followedTeam = await db.FollowedTeams.FindAsync(id);
    if (followedTeam == null)
    {
        return Results.NotFound(new { error = "Followed team not found" });
    }

    try
    {
        logger.LogInformation("[FOLLOWED-TEAMS] Discovering leagues for team {Name} ({ExternalId})", followedTeam.Name, followedTeam.ExternalId);

        var discoveredLeagues = await discoveryService.DiscoverLeaguesForTeamAsync(followedTeam.ExternalId);

        // Update last discovery timestamp
        followedTeam.LastLeagueDiscovery = DateTime.UtcNow;
        await db.SaveChangesAsync();

        var monitoredLeagueIds = await db.LeagueTeams
            .AsNoTracking()
            .Where(link => link.Monitored && link.Team!.ExternalId == followedTeam.ExternalId)
            .Select(link => link.LeagueId)
            .ToListAsync();
        var followedLeagueIds = await db.Leagues
            .AsNoTracking()
            .Where(league => league.Monitored && league.ExternalId != null && monitoredLeagueIds.Contains(league.Id))
            .Select(league => league.ExternalId!)
            .ToListAsync();
        var libraryLeagueIds = await db.Leagues
            .AsNoTracking()
            .Where(league => league.ExternalId != null)
            .Select(league => league.ExternalId!)
            .ToListAsync();

        var response = discoveredLeagues.Select(l => new
        {
            externalId = l.ExternalId,
            name = l.Name,
            sport = l.Sport,
            country = l.Country,
            badgeUrl = l.BadgeUrl,
            eventCount = l.EventCount,
            isAdded = followedLeagueIds.Contains(l.ExternalId) ||
                (l.LegacyExternalId != null && followedLeagueIds.Contains(l.LegacyExternalId)),
            isInLibrary = libraryLeagueIds.Contains(l.ExternalId) ||
                (l.LegacyExternalId != null && libraryLeagueIds.Contains(l.LegacyExternalId))
        }).ToList();

        logger.LogInformation("[FOLLOWED-TEAMS] Found {Count} leagues for team {Name}", discoveredLeagues.Count, followedTeam.Name);

        return Results.Ok(new
        {
            teamId = followedTeam.Id,
            teamName = followedTeam.Name,
            leagues = response
        });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[FOLLOWED-TEAMS] Error discovering leagues for team {Id}", id);
        return Results.Problem(detail: ex.Message, statusCode: 500, title: "Error discovering leagues");
    }
});

// API: Bulk add leagues for a followed team
app.MapPost("/api/followed-teams/{id:int}/add-leagues", async (int id, HttpContext context, SportarrDbContext db, SportarrApiClient sportsDbClient, ITaskService taskService, ILogger<Program> logger) =>
{
    var followedTeam = await db.FollowedTeams.FindAsync(id);
    if (followedTeam == null)
    {
        return Results.NotFound(new { error = "Followed team not found" });
    }

    try
    {
        var body = await context.Request.ReadFromJsonAsync<JsonElement>();

        // Get league external IDs to add
        if (!body.TryGetProperty("leagueExternalIds", out var leagueIdsProp) || leagueIdsProp.ValueKind != JsonValueKind.Array)
        {
            return Results.BadRequest(new { error = "leagueExternalIds array is required" });
        }

        var leagueExternalIds = leagueIdsProp.EnumerateArray()
            .Select(e => e.GetString())
            .Where(s => !string.IsNullOrEmpty(s))
            .ToList();

        if (!leagueExternalIds.Any())
        {
            return Results.BadRequest(new { error = "At least one league external ID is required" });
        }

        // Get shared settings for all leagues
        var monitorEvents = body.TryGetProperty("monitorEvents", out var monitorProp) && monitorProp.GetBoolean();
        var requestedMonitorType = monitorEvents ? MonitorType.Future : MonitorType.None;
        if (body.TryGetProperty("monitorType", out var monitorTypeProp))
        {
            if (monitorTypeProp.ValueKind != JsonValueKind.String ||
                !Enum.TryParse<MonitorType>(monitorTypeProp.GetString(), true, out requestedMonitorType) ||
                !Enum.IsDefined(requestedMonitorType))
            {
                return Results.BadRequest(new { error = "Invalid monitor type" });
            }
        }
        var qualityProfileId = body.TryGetProperty("qualityProfileId", out var qpProp) ? qpProp.GetInt32() : 1;
        var searchOnAdd = body.TryGetProperty("searchOnAdd", out var searchProp) && searchProp.GetBoolean();
        var searchForUpgrades = body.TryGetProperty("searchForUpgrades", out var upgradeProp) && upgradeProp.GetBoolean();

        // Validate quality profile exists
        var qualityProfile = await db.QualityProfiles.FindAsync(qualityProfileId);
        if (qualityProfile == null)
        {
            return Results.BadRequest(new { error = $"Quality profile with ID {qualityProfileId} not found" });
        }

        // The league needs a folder to import into. The path was worked out
        // here and then never used, and the league was created with no root
        // folder at all, so imports fell back to a guess or to a hard-coded
        // path nobody had configured.
        var rootFolder = await db.RootFolders.FirstOrDefaultAsync();
        if (rootFolder == null)
        {
            return Results.BadRequest(new
            {
                error = "Configure a root folder under Settings > Media Management before adding leagues."
            });
        }

        var addedLeagues = new List<object>();
        var skippedLeagues = new List<object>();
        var erroredLeagues = new List<object>();

        foreach (var externalId in leagueExternalIds)
        {
            // Each league is all or nothing. The league row was saved first and
            // the team link afterwards, so a failure in between left the league
            // in the library, monitored, while the response reported it as an
            // error and the team association it existed for was never made.
            await using var leagueTransaction = await db.Database.BeginTransactionAsync();
            try
            {
                var leagueExternalId = externalId!;
                League? leagueDetails = null;
                if (!leagueExternalId.StartsWith("lg-", StringComparison.OrdinalIgnoreCase))
                {
                    leagueDetails = await sportsDbClient.LookupLeagueAsync(leagueExternalId);
                    if (string.IsNullOrWhiteSpace(leagueDetails?.ExternalId) ||
                        !leagueDetails.ExternalId.StartsWith("lg-", StringComparison.OrdinalIgnoreCase) ||
                        (leagueExternalId.All(char.IsDigit) && leagueDetails.TsdbId != leagueExternalId))
                    {
                        erroredLeagues.Add(new { externalId, reason = "League identity could not be verified in the Sportarr API" });
                        continue;
                    }

                    leagueExternalId = leagueDetails.ExternalId;
                }

                var matchingLeagues = await db.Leagues
                    .Where(l => l.ExternalId == leagueExternalId)
                    .ToListAsync();
                if (matchingLeagues.Count > 1)
                {
                    erroredLeagues.Add(new { externalId, reason = "Multiple local leagues share this Sportarr ID" });
                    continue;
                }

                var existingLeague = matchingLeagues.SingleOrDefault();
                if (existingLeague == null)
                {
                    leagueDetails ??= await sportsDbClient.LookupLeagueAsync(leagueExternalId);
                    if (leagueDetails == null || leagueDetails.ExternalId != leagueExternalId)
                    {
                        erroredLeagues.Add(new { externalId, reason = "League identity could not be verified in the Sportarr API" });
                        continue;
                    }

                    var legacyExternalId = leagueExternalId == externalId ? leagueDetails.TsdbId : externalId;
                    if (!string.IsNullOrWhiteSpace(legacyExternalId) && legacyExternalId.All(char.IsDigit))
                    {
                        var legacyLeagues = await db.Leagues
                            .Where(l => l.ExternalId == legacyExternalId)
                            .ToListAsync();
                        if (legacyLeagues.Count > 1 ||
                            (legacyLeagues.Count == 1 && !LeagueSportRules.AreEquivalentSports(legacyLeagues[0].Sport, leagueDetails.Sport)))
                        {
                            erroredLeagues.Add(new { externalId, reason = "Legacy league identity is ambiguous" });
                            continue;
                        }

                        existingLeague = legacyLeagues.SingleOrDefault();
                        if (existingLeague != null)
                        {
                            existingLeague.ExternalId = leagueExternalId;
                            await db.SaveChangesAsync();
                        }
                    }
                }

                if (existingLeague != null)
                {
                    var teamLinkChanged = false;
                    // League exists - check if team is already monitored
                    var existingTeamMonitor = await db.LeagueTeams
                        .FirstOrDefaultAsync(lt => lt.LeagueId == existingLeague.Id && lt.Team!.ExternalId == followedTeam.ExternalId);

                    if (existingTeamMonitor?.Monitored == true && existingLeague.Monitored)
                    {
                        skippedLeagues.Add(new { externalId, name = existingLeague.Name, reason = "Team already monitored in this league" });
                    }
                    else
                    {
                        if (existingTeamMonitor == null)
                        {
                            var team = await db.Teams.FirstOrDefaultAsync(t => t.ExternalId == followedTeam.ExternalId);
                            if (team == null)
                            {
                                team = new Team
                                {
                                    ExternalId = followedTeam.ExternalId,
                                    Name = followedTeam.Name,
                                    Sport = followedTeam.Sport,
                                    BadgeUrl = followedTeam.BadgeUrl,
                                    Added = DateTime.UtcNow
                                };
                                db.Teams.Add(team);
                                await db.SaveChangesAsync();
                            }

                            db.LeagueTeams.Add(new LeagueTeam
                            {
                                LeagueId = existingLeague.Id,
                                TeamId = team.Id,
                                Monitored = true,
                                Added = DateTime.UtcNow
                            });
                        }
                        else
                        {
                            existingTeamMonitor.Monitored = true;
                        }
                        await db.SaveChangesAsync();

                        // Following a team into a league the user already has
                        // has to switch that league on for the events they now
                        // care about. Adding only the join row left the league
                        // unmonitored and unsearched, so their team's events
                        // were never found.
                        if (requestedMonitorType != MonitorType.None && existingLeague.MonitorType == MonitorType.None)
                        {
                            existingLeague.MonitorType = requestedMonitorType;
                        }
                        if (searchOnAdd) existingLeague.SearchForMissingEvents = true;
                        if (searchForUpgrades) existingLeague.SearchForCutoffUnmetEvents = true;
                        existingLeague.Monitored = true;
                        await db.SaveChangesAsync();

                        addedLeagues.Add(new { externalId, name = existingLeague.Name, isNew = false });
                        teamLinkChanged = true;
                    }
                    await leagueTransaction.CommitAsync();
                    if (teamLinkChanged)
                    {
                        try
                        {
                            var refreshAlreadyQueued = await db.Tasks.AnyAsync(task =>
                                task.CommandName == "RefreshLeague" &&
                                task.Status == Sportarr.Api.Models.TaskStatus.Queued &&
                                task.Body != null && task.Body.Contains($"\"leagueId\":{existingLeague.Id},") &&
                                task.Body.Contains("\"scope\":\"full\""));
                            if (!refreshAlreadyQueued)
                            {
                                var syncBody = JsonSerializer.Serialize(new { leagueId = existingLeague.Id, scope = "full" });
                                await taskService.QueueTaskAsync($"Deep Sync {existingLeague.Name}", "RefreshLeague", priority: 0, body: syncBody);
                            }
                        }
                        catch (Exception syncError)
                        {
                            logger.LogError(syncError, "[FOLLOWED-TEAMS] Could not queue team sync for league {LeagueId}", existingLeague.Id);
                        }
                    }
                    continue;
                }

                // Fetch league details from API
                leagueDetails ??= await sportsDbClient.LookupLeagueAsync(leagueExternalId);
                if (leagueDetails == null || leagueDetails.ExternalId != leagueExternalId)
                {
                    erroredLeagues.Add(new { externalId, reason = "League not found in Sportarr API" });
                    continue;
                }

                // Create the new league
                // Determine MonitorType based on monitorEvents boolean
                var monitorType = requestedMonitorType;

                var newLeague = new League
                {
                    ExternalId = leagueExternalId,
                    Name = leagueDetails.Name,
                    Sport = leagueDetails.Sport,
                    Country = leagueDetails.Country,
                    Description = leagueDetails.Description,
                    LogoUrl = leagueDetails.LogoUrl,
                    BannerUrl = leagueDetails.BannerUrl,
                    PosterUrl = leagueDetails.PosterUrl,
                    Website = leagueDetails.Website,
                    QualityProfileId = qualityProfileId,
                    RootFolderId = rootFolder.Id,
                    Monitored = true,  // League is always monitored, MonitorType controls what events
                    MonitorType = monitorType,
                    SearchForMissingEvents = searchOnAdd,
                    SearchForCutoffUnmetEvents = searchForUpgrades,
                    Added = DateTime.UtcNow
                };

                db.Leagues.Add(newLeague);
                await db.SaveChangesAsync();

                // Create team record if it doesn't exist
                var teamRecord = await db.Teams.FirstOrDefaultAsync(t => t.ExternalId == followedTeam.ExternalId);
                if (teamRecord == null)
                {
                    teamRecord = new Team
                    {
                        ExternalId = followedTeam.ExternalId,
                        Name = followedTeam.Name,
                        Sport = followedTeam.Sport,
                        BadgeUrl = followedTeam.BadgeUrl,
                        LeagueId = newLeague.Id,
                        Added = DateTime.UtcNow
                    };
                    db.Teams.Add(teamRecord);
                    await db.SaveChangesAsync();
                }

                // Add LeagueTeam entry to monitor the followed team
                var newLeagueTeam = new LeagueTeam
                {
                    LeagueId = newLeague.Id,
                    TeamId = teamRecord.Id,
                    Monitored = true,
                    Added = DateTime.UtcNow
                };
                db.LeagueTeams.Add(newLeagueTeam);
                await db.SaveChangesAsync();

                addedLeagues.Add(new { externalId, name = newLeague.Name, id = newLeague.Id, isNew = true });
                await leagueTransaction.CommitAsync();

                logger.LogInformation("[FOLLOWED-TEAMS] Added league {LeagueName} with team {TeamName} monitored", newLeague.Name, followedTeam.Name);

                try
                {
                    var initialSyncBody = JsonSerializer.Serialize(new { leagueId = newLeague.Id, scope = "full" });
                    await taskService.QueueTaskAsync($"Deep Sync {newLeague.Name}", "RefreshLeague", priority: 0, body: initialSyncBody);
                }
                catch (Exception syncError)
                {
                    logger.LogError(syncError, "[FOLLOWED-TEAMS] Could not queue initial sync for league {LeagueId}", newLeague.Id);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[FOLLOWED-TEAMS] Error adding league {ExternalId}", externalId);
                try { await leagueTransaction.RollbackAsync(); }
                catch (Exception rollbackEx)
                {
                    logger.LogWarning(rollbackEx, "[FOLLOWED-TEAMS] Could not roll back the partial add for {ExternalId}", externalId);
                }

                // Rolling the database back leaves the change tracker as it was.
                // The entity that failed is still marked for insert and the ones that
                // did save still look saved, so the next league in the batch retries
                // them and either recreates half of this league or fails on a key
                // that no longer exists. Every league re-reads what it needs, so
                // dropping the tracked state is safe.
                db.ChangeTracker.Clear();

                erroredLeagues.Add(new { externalId, reason = ex.Message });
            }
        }

        return Results.Ok(new
        {
            teamId = followedTeam.Id,
            teamName = followedTeam.Name,
            added = addedLeagues,
            skipped = skippedLeagues,
            errors = erroredLeagues
        });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[FOLLOWED-TEAMS] Error adding leagues for team {Id}", id);
        return Results.Problem(detail: ex.Message, statusCode: 500, title: "Error adding leagues");
    }
});

// ====================================================================================
// TEAMS API - Universal Sports Support
// ====================================================================================

// API: Get all teams
app.MapGet("/api/teams", async (SportarrDbContext db, int? leagueId, string? sport, string? externalId) =>
{
    var query = db.Teams
        .AsNoTracking()
        .Include(t => t.League)
        .AsQueryable();

    // Filter by league if provided
    if (leagueId.HasValue)
    {
        // A team's own LeagueId names one competition, but a team plays in
        // several and the association that matters is the join table. Filtering
        // on the column alone left out teams genuinely monitored in this
        // league, simply because their primary league is another one.
        var lid = leagueId.Value;
        query = query.Where(t => t.LeagueId == lid ||
            db.LeagueTeams.Any(lt => lt.LeagueId == lid && lt.TeamId == t.Id));
    }

    // Filter by sport if provided
    if (!string.IsNullOrEmpty(sport))
    {
        query = query.Where(t => t.Sport == sport);
    }

    // The Follow page knows a team only by its external id.
    if (!string.IsNullOrEmpty(externalId))
    {
        query = query.Where(t => t.ExternalId == externalId);
    }

    var teams = await query
        .OrderBy(t => t.Sport)
        .ThenBy(t => t.Name)
        .ToListAsync();

    return Results.Ok(teams);
});

// API: Update a team's user-defined aliases (comma-separated). Local-only
// field the metadata sync never writes, so edits survive refreshes. Used by
// release matching alongside the upstream alternate names.
app.MapPut("/api/teams/{id:int}/aliases", async (int id, System.Text.Json.JsonElement body, SportarrDbContext db, ConfigService configService, SportarrApiClient sportarrApiClient, ILogger<Program> logger) =>
{
    var team = await db.Teams.FindAsync(id);
    if (team == null)
    {
        return Results.NotFound(new { error = "Team not found" });
    }

    string? aliases = null;
    List<string> cleaned = new();
    if (body.TryGetProperty("userAliases", out var aliasesProp) &&
        aliasesProp.ValueKind == System.Text.Json.JsonValueKind.String)
    {
        // Normalize: trim entries, drop blanks, dedupe, re-join.
        cleaned = (aliasesProp.GetString() ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        aliases = cleaned.Count > 0 ? string.Join(", ", cleaned) : null;
    }

    team.UserAliases = aliases;
    await db.SaveChangesAsync();

    logger.LogInformation("[TEAMS] Updated user aliases for '{Team}': {Aliases}", team.Name, aliases ?? "(cleared)");

    // Anonymous usage data: share the alias list so popular aliases can be
    // tallied and promoted into the shared alternates for everyone. Opt-out
    // via Settings > General > Analytics; fire-and-forget so the save never
    // waits on (or fails with) the metadata service.
    var config = await configService.GetConfigAsync();
    var installId = config.SendAnonymousUsageData && cleaned.Count > 0 && !string.IsNullOrEmpty(team.ExternalId)
        ? await configService.GetOrCreateAnalyticsInstanceIdAsync()
        : null;
    if (installId != null)
    {
        var teamExternalId = team.ExternalId!;
        var teamName = team.Name;
        var leagueExternalId = team.LeagueId.HasValue
            ? await db.Leagues.Where(l => l.Id == team.LeagueId.Value).Select(l => l.ExternalId).FirstOrDefaultAsync()
            : null;
        _ = sportarrApiClient.SubmitTeamAliasSuggestionAsync(installId, teamExternalId, teamName, leagueExternalId, cleaned);
    }

    return Results.Ok(new { team.Id, userAliases = team.UserAliases });
});

// API: Update a team's recording priority rank (issue #504). Local-only
// field the metadata sync never writes. Under the Preempt conflict policy
// the lowest-ranked overlapping recording gives its stream slot to a
// higher-ranked event.
app.MapPut("/api/teams/{id:int}/priority", async (int id, UpdateTeamPriorityRequest request, SportarrDbContext db, ILogger<Program> logger) =>
{
    var team = await db.Teams.FindAsync(id);
    if (team == null)
    {
        return Results.NotFound(new { error = "Team not found" });
    }

    team.Priority = request.Priority;
    await db.SaveChangesAsync();

    logger.LogInformation("[TEAMS] Updated recording priority for '{Team}': {Priority}", team.Name, team.Priority);

    return Results.Ok(new { team.Id, team.Priority });
}).WithRequestValidation<UpdateTeamPriorityRequest>();

// API: Get team by ID
app.MapGet("/api/teams/{id:int}", async (int id, SportarrDbContext db) =>
{
    var team = await db.Teams
        .AsNoTracking()
        .Include(t => t.League)
        .FirstOrDefaultAsync(t => t.Id == id);

    if (team == null)
    {
        return Results.NotFound(new { error = "Team not found" });
    }

    // Get event count and stats
    var homeEvents = await db.Events.Where(e => e.HomeTeamId == id).CountAsync();
    var awayEvents = await db.Events.Where(e => e.AwayTeamId == id).CountAsync();

    return Results.Ok(new
    {
        team.Id,
        team.ExternalId,
        team.Name,
        team.ShortName,
        team.AlternateName,
        team.LeagueId,
        League = team.League != null ? new { team.League.Name, team.League.Sport } : null,
        team.Sport,
        team.Country,
        team.Stadium,
        team.StadiumLocation,
        team.StadiumCapacity,
        team.Description,
        team.BadgeUrl,
        team.JerseyUrl,
        team.BannerUrl,
        team.Website,
        team.FormedYear,
        team.PrimaryColor,
        team.SecondaryColor,
        team.Added,
        team.LastUpdate,
        // Stats
        HomeEventCount = homeEvents,
        AwayEventCount = awayEvents,
        TotalEventCount = homeEvents + awayEvents
    });
});

// API: Search teams from Sportarr API
app.MapGet("/api/teams/search/{query}", async (string query, SportarrApiClient sportsDbClient, ILogger<Program> logger) =>
{
    logger.LogInformation("[TEAMS SEARCH] Searching for: {Query}", query);

    var results = await sportsDbClient.SearchTeamAsync(query);

    if (results == null || !results.Any())
    {
        logger.LogWarning("[TEAMS SEARCH] No results found for: {Query}", query);
        return Results.Ok(new List<object>());
    }

    logger.LogInformation("[TEAMS SEARCH] Found {Count} results", results.Count);
    return Results.Ok(results);
});

// API: Get all teams for supported sports (see TeamLeagueDiscoveryService.SupportedSports)
// Used by the Add Team page to show all teams that can be followed
app.MapGet("/api/teams/all", async (string? sports, bool? refresh, SportarrApiClient sportsDbClient, ILogger<Program> logger) =>
{
    // Parse optional sports filter (comma-separated list)
    var sportsList = !string.IsNullOrEmpty(sports)
        ? sports.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
        : null;

    var sportsForLog = sportsList != null ? string.Join(", ", sportsList) : "all supported sports";
    logger.LogInformation("[TEAMS ALL] Fetching all teams for sports: {Sports}{Refresh}", sportsForLog, refresh == true ? " (force refresh)" : "");

    var results = await sportsDbClient.GetAllTeamsForSportsAsync(sportsList, forceRefresh: refresh == true);

    if (results == null || !results.Any())
    {
        logger.LogWarning("[TEAMS ALL] No teams found for sports: {Sports}", sportsForLog);
        return Results.Ok(new List<object>());
    }

    logger.LogInformation("[TEAMS ALL] Found {Count} unique teams for sports: {Sports}", results.Count, sportsForLog);
    return Results.Ok(results);
});

        return app;
    }
}

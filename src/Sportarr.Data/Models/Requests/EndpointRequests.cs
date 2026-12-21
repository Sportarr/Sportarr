namespace Sportarr.Api.Models.Requests;

public record UpdateSuggestionRequest(int? EventId, string? Part);
public record SetPreferredChannelRequest(int? ChannelId);
public record BulkRenameRequest(List<int> LeagueIds, string? Season = null, List<int>? FileIds = null);
public record PackImportScanRequest(string Path, int? LeagueId);
public record PackImportRequest(string Path, int? LeagueId, bool? DeleteUnmatched, bool? DryRun);

// PUT /api/leagues/{id}/move
public record MoveLeagueRequest(int RootFolderId, bool MoveFiles);

// PUT /api/teams/{id}/priority
public record UpdateTeamPriorityRequest(int Priority);

// POST /api/leagues/move/bulk
public record BulkMoveLeaguesRequest(List<int> LeagueIds, int RootFolderId, bool MoveFiles);

// POST /api/leagues/{id}/reorganize
public record ReorganizeLeagueRequest(int RootFolderId);

// PUT /api/leagues/bulk (mass editor field changes)
public record BulkEditLeaguesRequest(List<int> LeagueIds, bool? Monitored, int? QualityProfileId, List<int>? Tags, string? TagsAction, int? RetentionDays,
    bool? AutomaticMissingEnabled = null, int? AutomaticMissingMaxAgeDays = null,
    bool? AutomaticUpgradeEnabled = null, int? AutomaticUpgradeMaxAgeDays = null);

// POST /api/blocklist/bulk/delete
public record BulkBlocklistDeleteRequest(List<int> Ids);

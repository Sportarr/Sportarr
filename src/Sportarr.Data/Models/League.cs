using System.Text.Json.Serialization;
using Sportarr.Api.Helpers;

namespace Sportarr.Api.Models;

/// <summary>
/// Monitoring type for league events.
/// Determines which events are automatically monitored when syncing.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MonitorType
{
    /// <summary>
    /// Monitor all events (past, present, and future)
    /// </summary>
    All,

    /// <summary>
    /// Monitor only future events (events that haven't occurred yet)
    /// </summary>
    Future,

    /// <summary>
    /// Monitor only events in the current season
    /// </summary>
    CurrentSeason,

    /// <summary>
    /// Monitor only events in the latest/most recent season
    /// </summary>
    LatestSeason,

    /// <summary>
    /// Monitor only events in the next upcoming season
    /// </summary>
    NextSeason,

    /// <summary>
    /// Monitor recent events (last 30 days)
    /// </summary>
    Recent,

    /// <summary>
    /// Do not monitor any events (manual monitoring only)
    /// </summary>
    None,

    /// <summary>
    /// Monitor only special events (finals / playoffs / preseason, per the
    /// league's MonitorFinals / MonitorPlayoffs / MonitorPreseason toggles)
    /// across all seasons. Lets users collect e.g. every Super Bowl without
    /// monitoring the rest of the league. Appended last: the column stores
    /// the enum's numeric value, so existing rows must keep their values.
    /// </summary>
    SpecialsOnly
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SpecialEventTeamMode
{
    Off,
    SelectedTeams,
    AllTeams
}

/// <summary>
/// Represents a sports league/competition (e.g., NFL, NBA, UFC, Premier League).
/// A container for events/games/matches that share monitoring and quality settings.
/// </summary>
public class League
{
    public int Id { get; set; }

    /// <summary>
    /// League ID from Sportarr API. As of the hub's short_id-primary
    /// flip this carries the hub short_id (lg-XXXXXX) on every
    /// response. Stored in the DB as the stable foreign key.
    /// </summary>
    [JsonPropertyName("idLeague")]
    public string? ExternalId { get; set; }

    /// <summary>
    /// TheSportsDB cross-reference id. Inbound-only, never persisted.
    /// Used during sync to migrate legacy rows whose ExternalId still
    /// holds the TheSportsDB id from before the short_id-primary
    /// flip.
    /// </summary>
    [JsonPropertyName("tsdbId")]
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string? TsdbId { get; set; }

    /// <summary>
    /// League name (e.g., "UFC", "NFL", "Premier League")
    /// </summary>
    [JsonPropertyName("strLeague")]
    public required string Name { get; set; }

    /// <summary>
    /// Sport type (e.g., "Soccer", "Fighting", "Basketball", "Baseball")
    /// </summary>
    [JsonPropertyName("strSport")]
    public required string Sport { get; set; }

    [JsonPropertyName("strSportFormat")]
    public string? SportFormat { get; set; }

    /// <summary>
    /// League country/region (e.g., "USA", "England", "International")
    /// </summary>
    [JsonPropertyName("strCountry")]
    public string? Country { get; set; }

    /// <summary>
    /// Comma-separated alternate names for this league as published by
    /// the upstream API (e.g. "English Prem Rugby" has the alternate
    /// "Gallagher Premiership Rugby" — the sponsor-branded name scene
    /// release groups actually use). The release matcher splits on
    /// commas and accepts any of the alternates as a valid league
    /// reference, so a release titled "Gallagher Premiership..." gets
    /// matched against the canonical league.
    /// Sourced from TheSportsDB strLeagueAlternate via sportarr-api;
    /// admins can set additional aliases via the metadata service UI.
    /// </summary>
    [JsonPropertyName("strLeagueAlternate")]
    public string? AlternateName { get; set; }

    /// <summary>
    /// When the league's upstream metadata (AlternateName, LogoUrl,
    /// Description, etc.) was last refreshed from the Sportarr API.
    /// LeagueEventAutoSyncService re-pulls the league once a week
    /// (TTL configured in LeagueEventSyncService) so legacy leagues
    /// added before a new binding existed eventually pick it up
    /// without an admin re-add. Null = never refreshed; gets set on
    /// first successful upstream lookup. Not bound to any upstream
    /// field — internal bookkeeping only.
    /// </summary>
    public DateTime? MetadataLastSyncedAt { get; set; }

    /// <summary>
    /// League description
    /// </summary>
    [JsonPropertyName("strDescriptionEN")]
    public string? Description { get; set; }

    /// <summary>
    /// Whether this league is monitored for automatic downloads
    /// </summary>
    public bool Monitored { get; set; } = true;

    /// <summary>
    /// Whether the DVR auto-scheduler may resolve IPTV channels and schedule
    /// recordings for this league's events. Independent from Monitored so a
    /// league can stay on indexer-based downloads while never touching IPTV
    /// (the auto-scheduler falls back to EPG/broadcaster channel matching, so
    /// simply not mapping a channel doesn't opt a league out). Manual
    /// recordings are unaffected.
    /// </summary>
    public bool EnableDvr { get; set; } = true;

    /// <summary>
    /// Recording priority rank for DVR stream-slot conflicts (issue #504).
    /// The second level behind Team.Priority: an event's rank is the highest
    /// of its home team, away team and this league. Higher wins under the
    /// Preempt conflict policy. Local-only: metadata sync never writes it.
    /// </summary>
    public int Priority { get; set; }

    /// <summary>
    /// How events should be monitored when syncing (All, Future, CurrentSeason, etc.)
    /// </summary>
    public MonitorType MonitorType { get; set; } = MonitorType.Future;

    /// <summary>
    /// Default quality profile for all events in this league
    /// Events can override this with their own QualityProfileId
    /// </summary>
    public int? QualityProfileId { get; set; }

    /// <summary>
    /// Per-league retention: once an event's air date is older than this many
    /// days, the retention pass unmonitors it and deletes its files
    /// (recycle-bin aware). 0 = keep forever (retention disabled for this
    /// league). Replaces the retired global EnableEventRetention/
    /// EventRetentionDays config pair.
    /// </summary>
    public int RetentionDays { get; set; } = 0;

    /// <summary>
    /// Per-league automatic acquisition windows. These gate automatic
    /// acquisition only: RSS, pushed releases, scheduled and backlog searches
    /// and automatic DVR. Manual search, manual grab, regrab and manual DVR
    /// are the user's own action and bypass them. Monitoring, files, season
    /// selection and retention are untouched by any of them.
    /// </summary>
    /// <remarks>
    /// The windows measure event age (now minus the event's air date), not
    /// release publish age. 0 means unlimited, so the default preserves the
    /// behaviour every league had before the windows existed. An event
    /// exactly at the cutoff is still eligible.
    /// </remarks>
    public bool AutomaticMissingEnabled { get; set; } = true;

    /// <summary>
    /// How old an event without a file may be for automatic missing-download
    /// acquisition. 0 = unlimited.
    /// </summary>
    public int AutomaticMissingMaxAgeDays { get; set; } = 0;

    /// <summary>
    /// Whether automatic acquisition may replace the file an event already
    /// has (upgrades, cutoff passes and automatic DVR of a held event).
    /// </summary>
    public bool AutomaticUpgradeEnabled { get; set; } = true;

    /// <summary>
    /// How old an event with a file may be for automatic upgrade
    /// acquisition. 0 = unlimited.
    /// </summary>
    public int AutomaticUpgradeMaxAgeDays { get; set; } = 0;

    /// <summary>
    /// The RootFolder this league's media should live under. Set at add time
    /// from the Add League modal and used by the import path builder so a
    /// single league always lands in the same root regardless of which root
    /// has the most free space at any given import. Null for legacy leagues
    /// added before this column existed; the importer falls back to the
    /// free-space heuristic in that case.
    /// </summary>
    public int? RootFolderId { get; set; }

    /// <summary>
    /// Navigation property to the bound RootFolder. Lets grab and import
    /// services pull the per-root defaults (DefaultQualityProfileId,
    /// DefaultDownloadClientCategory) without an extra round trip.
    /// </summary>
    public RootFolder? RootFolder { get; set; }

    /// <summary>
    /// Automatically search for missing events when league is added or settings are updated
    /// This is a one-time search, not an ongoing background search
    /// </summary>
    public bool SearchForMissingEvents { get; set; } = false;

    /// <summary>
    /// Automatically search for quality upgrades when league is added or settings are updated
    /// This is a one-time search, not an ongoing background search
    /// </summary>
    public bool SearchForCutoffUnmetEvents { get; set; } = false;

    /// <summary>
    /// Which fight card parts to monitor for Fighting sports (comma-separated: "Early Prelims,Prelims,Main Card")
    /// If null or empty, all parts are monitored (default behavior)
    /// Only applies when EnableMultiPartEpisodes is true in config and Sport is Fighting/MMA/UFC/Boxing/etc.
    /// </summary>
    public string? MonitoredParts { get; set; }

    /// <summary>
    /// The MonitoredParts value from before "Full Event" was chosen. Turning
    /// Full Event off restores it. "*" stands for null (all parts). Null means
    /// nothing is stored.
    /// </summary>
    public string? PartsBeforeFullEvent { get; set; }

    /// <summary>
    /// Which session types to monitor for Motorsports (comma-separated: "Qualifying,Race")
    /// If null or empty, all session types are monitored (default behavior)
    /// Only applies to motorsport leagues (Formula 1, NASCAR, MotoGP, etc.)
    /// </summary>
    public string? MonitoredSessionTypes { get; set; }

    /// <summary>
    /// Which event types to monitor for UFC-style fighting leagues (comma-separated: "PPV,FightNight,ContenderSeries")
    /// If null, all event types are monitored (default behavior)
    /// If empty string, no events are monitored
    /// Only applies to UFC-style leagues with event type classification
    /// </summary>
    public string? MonitoredEventTypes { get; set; }

    /// <summary>
    /// Which events to monitor for a league with a facet schema (see
    /// EventFacets), for example gender and discipline in alpine skiing.
    /// JSON list of rules. Each rule maps a dimension to a list of values or
    /// "*". An event is monitored when any rule matches it.
    /// Example: [{"gender":["Men"],"discipline":["Downhill","Super G"]},{"gender":["Women"],"discipline":["Slalom"]}]
    /// Null means all events are monitored. "[]" means none.
    /// </summary>
    public string? MonitoredFacets { get; set; }

    /// <summary>
    /// Optional quality profile per session/event type, stored as a JSON map of
    /// type name to profile id (e.g. {"Race":2,"Free Practice 1":5} for
    /// motorsport sessions, {"PPV":3,"Weekly":1} for fighting/wrestling event
    /// types). Types absent from the map use the league's quality profile.
    /// Applied by stamping Event.QualityProfileId, so every downstream path
    /// (searches, upgrades, and every PART of a multi-part fight card) follows
    /// the mapped profile automatically.
    /// </summary>
    public string? SessionTypeQualityProfiles { get; set; }

    /// <summary>
    /// Optional retention window per session/event type, stored as a JSON map of
    /// type name to days (e.g. {"Qualifying":14} for motorsport sessions,
    /// {"PPV":30} for fighting/wrestling event types). Types absent from the map
    /// use League.RetentionDays. A mapped 0 keeps that type forever even when the
    /// league window is positive; a positive mapped value applies even when the
    /// league window is 0.
    /// </summary>
    public string? SessionTypeRetentionDays { get; set; }

    /// <summary>
    /// Also monitor finals/championship events (Super Bowl, NBA Finals,
    /// cup finals) even when team-based filtering is active and the
    /// monitored teams are not playing. Users who follow one team usually
    /// still want the championship game regardless of who is in it.
    /// Only changes behavior when monitored teams are set; without team
    /// filtering every event is synced anyway.
    /// </summary>
    public bool MonitorFinals { get; set; } = false;

    /// <summary>
    /// Also monitor playoff / postseason rounds (wild card, divisional,
    /// conference, quarter/semi-finals) even when team-based filtering is
    /// active and the monitored teams are not playing. Separate from
    /// MonitorFinals so users can opt into just the championship game
    /// without the full postseason, or vice versa.
    /// </summary>
    public bool MonitorPlayoffs { get; set; } = false;

    /// <summary>
    /// Also monitor preseason / exhibition games even when team-based
    /// filtering is active and the monitored teams are not playing.
    /// TheSportsDB reserves round code 500 for pre-season.
    /// </summary>
    public bool MonitorPreseason { get; set; } = false;

    public SpecialEventTeamMode FinalTeamMode { get; set; } = SpecialEventTeamMode.Off;
    public SpecialEventTeamMode PlayoffTeamMode { get; set; } = SpecialEventTeamMode.Off;
    public SpecialEventTeamMode PreseasonTeamMode { get; set; } = SpecialEventTeamMode.Off;

    /// <summary>
    /// Which end of a season the event list starts at. "desc" puts the newest
    /// event first, "asc" starts at episode one. Kept per league because a
    /// person follows a long-running league from the start and a current
    /// season from the latest game.
    /// </summary>
    public string EventSortOrder { get; set; } = "desc";

    /// <summary>
    /// How far back the special-event toggles above reach.
    ///
    /// Those toggles do two things. They carry a special event past the team
    /// filter, which is what they were written for, and they carry it past
    /// the season rule as well. The second part had no limit of its own, so
    /// switching on "finals and championships" monitored the championship of
    /// every season the league has ever had, which is rarely what someone
    /// picking it expects.
    ///
    /// This gives that reach the same choices the league itself has. It only
    /// governs the season rule; carrying a special event past the team filter
    /// is unchanged.
    ///
    /// New leagues follow the league default of Future. Leagues that already
    /// existed take All, which is what they were doing before this setting
    /// was here.
    /// </summary>
    public MonitorType SpecialEventsMonitorType { get; set; } = MonitorType.Future;

    /// <summary>
    /// Keep every event this league has, including games with none of the
    /// monitored teams in them. Without this the sync refuses to create
    /// those events and deletes any that already exist without a file, so
    /// a one-off game can never be found. Kept events arrive unmonitored,
    /// so nothing searches for them until the user asks. Costs disk: a
    /// league can hold thousands of events per season.
    /// </summary>
    public bool KeepAllEvents { get; set; } = false;

    /// <summary>
    /// Allow Highlights releases to match and grab for this league. By
    /// default highlights are hard-rejected as non-event content, which is
    /// right for most sports, but some (sumo notably) ship each day as a
    /// multi-hour Live cut and a short Highlights cut, and users may want
    /// the highlights. When enabled, highlights releases also skip the
    /// per-quality minimum size check, since that assumes full-event runtime.
    /// </summary>
    public bool AllowHighlights { get; set; } = false;

    /// <summary>
    /// Custom search query template. Supports tokens: {League}, {Year}, {Month}, {Day},
    /// {Round}, {Week}, {EventTitle}, {HomeTeam}, {AwayTeam}, {vs}, {Season}
    /// If null/empty, uses default query generation based on sport type.
    /// Example: "{League} {Year} {Month} {Day}" produces "NFL 2025 01 15"
    /// </summary>
    public string? SearchQueryTemplate { get; set; }

    /// <summary>
    /// Override the global DVR pre-roll padding (minutes before the
    /// scheduled event start) for this league. Null falls back to
    /// sport-specific defaults, then to the global setting. Sports
    /// like the NFL routinely run long; this lets the user pad NFL
    /// recordings without inflating every other league's runtime.
    /// </summary>
    public int? DvrPrePadMinutes { get; set; }

    /// <summary>
    /// Override the global DVR post-roll padding (minutes after the
    /// scheduled event end) for this league. Null falls back to the
    /// sport-specific default in DvrPaddingDefaults, then to the
    /// global setting. Useful for sports that overrun: NFL ~30,
    /// NBA ~15, EPL ~10, UFC PPVs ~30, F1 ~15.
    /// </summary>
    public int? DvrPostRollMinutes { get; set; }

    // Image URLs go through ImageUrlNormalizer on set so any legacy
    // www.thesportsdb.com/images/... URL gets rewritten to the
    // current r2.thesportsdb.com mirror as it lands. The legacy host
    // returns 404 for image requests; the upstream API still hands
    // us old URLs for older entities. Normalizing at the property
    // setter catches every code path that writes the field — JSON
    // deserialization, manual assignment, EF Core load — without
    // having to touch each call site.

    /// <summary>
    /// League logo/badge URL
    /// </summary>
    [JsonPropertyName("strBadge")]
    public string? LogoUrl
    {
        get => _logoUrl;
        set => _logoUrl = ImageUrlNormalizer.Normalize(value);
    }
    private string? _logoUrl;

    /// <summary>
    /// League banner image URL
    /// </summary>
    [JsonPropertyName("strBanner")]
    public string? BannerUrl
    {
        get => _bannerUrl;
        set => _bannerUrl = ImageUrlNormalizer.Normalize(value);
    }
    private string? _bannerUrl;

    /// <summary>
    /// League poster/trophy image URL
    /// </summary>
    [JsonPropertyName("strPoster")]
    public string? PosterUrl
    {
        get => _posterUrl;
        set => _posterUrl = ImageUrlNormalizer.Normalize(value);
    }
    private string? _posterUrl;

    /// <summary>
    /// Official league website
    /// </summary>
    [JsonPropertyName("strWebsite")]
    public string? Website { get; set; }

    /// <summary>
    /// Year the league was formed (stored as string to match Sportarr API API format)
    /// </summary>
    [JsonPropertyName("intFormedYear")]
    public string? FormedYear { get; set; }

    /// <summary>
    /// When this league was added to the library
    /// </summary>
    public DateTime Added { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Last time league metadata was updated from Sportarr API
    /// </summary>
    public DateTime? LastUpdate { get; set; }

    /// <summary>
    /// Monitored teams for this league (for team-based filtering)
    /// </summary>
    public List<LeagueTeam> MonitoredTeams { get; set; } = new();

    /// <summary>
    /// Tags for scoping configuration entities (indexers, delay profiles, release profiles, etc.)
    /// </summary>
    public List<int> Tags { get; set; } = new();
}

/// <summary>
/// DTO for adding a league from the frontend (uses camelCase)
/// Frontend sends camelCase JSON, this DTO accepts it without JsonPropertyName conflicts
/// </summary>
public class AddLeagueRequest
{
    public string? ExternalId { get; set; }
    public required string Name { get; set; }
    public required string Sport { get; set; }
    public string? SportFormat { get; set; }
    public string? Country { get; set; }
    public string? Description { get; set; }
    public bool Monitored { get; set; } = true;

    /// <summary>
    /// Whether the DVR auto-scheduler may resolve IPTV channels and schedule
    /// recordings for this league at creation time (see League.EnableDvr for
    /// the full rationale - independent from Monitored, closes #204 for
    /// leagues added with IPTV already turned off rather than only via a
    /// later edit). Defaults to true so existing add-league behavior is
    /// unchanged unless the caller explicitly opts out.
    /// </summary>
    public bool EnableDvr { get; set; } = true;

    /// <summary>
    /// Keep events that fall outside the monitored-team filter.
    ///
    /// This could only be turned on by editing the league afterwards, so a
    /// caller who asked for every event at creation time had the ones outside
    /// the filter dropped by the very first sync.
    /// </summary>
    public bool KeepAllEvents { get; set; }

    /// <summary>
    /// How events should be monitored (All, Future, CurrentSeason, LatestSeason, etc.)
    /// </summary>
    public MonitorType MonitorType { get; set; } = MonitorType.Future;

    public int? QualityProfileId { get; set; }

    /// <summary>
    /// Optional root folder selection. If null, the importer picks by free
    /// space; if set, the importer always uses this folder for the league.
    /// </summary>
    public int? RootFolderId { get; set; }

    /// <summary>
    /// Automatically search for missing events when league is added or settings are updated
    /// This is a one-time search, not an ongoing background search
    /// </summary>
    public bool SearchForMissingEvents { get; set; } = false;

    /// <summary>
    /// Automatically search for quality upgrades when league is added or settings are updated
    /// This is a one-time search, not an ongoing background search
    /// </summary>
    public bool SearchForCutoffUnmetEvents { get; set; } = false;

    public string? LogoUrl { get; set; }
    public string? BannerUrl { get; set; }
    public string? PosterUrl { get; set; }
    public string? Website { get; set; }
    public string? FormedYear { get; set; }

    /// <summary>
    /// List of team external IDs to monitor for this league
    /// If empty/null, all teams in the league are monitored (default behavior)
    /// If specified, only events involving these teams will be synced
    /// </summary>
    public List<string>? MonitoredTeamIds { get; set; }

    public List<int>? Tags { get; set; }

    /// <summary>
    /// Which fight card parts to monitor for Fighting sports (comma-separated: "Early Prelims,Prelims,Main Card")
    /// If null or empty, all parts are monitored (default behavior)
    /// Only applies when EnableMultiPartEpisodes is true in config and Sport is Fighting/MMA/UFC/Boxing/etc.
    /// </summary>
    public string? MonitoredParts { get; set; }

    /// <summary>
    /// Which session types to monitor for Motorsports (comma-separated: "Qualifying,Race")
    /// If null or empty, all session types are monitored (default behavior)
    /// Only applies to motorsport leagues (Formula 1, NASCAR, MotoGP, etc.)
    /// </summary>
    public string? MonitoredSessionTypes { get; set; }

    /// <summary>
    /// Which event types to monitor for UFC-style fighting leagues (comma-separated: "PPV,FightNight,ContenderSeries")
    /// If null, all event types are monitored (default behavior)
    /// If empty string, no events are monitored
    /// Only applies to UFC-style leagues with event type classification
    /// </summary>
    public string? MonitoredEventTypes { get; set; }

    /// <summary>JSON list of facet rules (see League.MonitoredFacets).</summary>
    public string? MonitoredFacets { get; set; }

    /// <summary>JSON map of session/event type name to quality profile id (see League).</summary>
    public string? SessionTypeQualityProfiles { get; set; }

    /// <summary>JSON map of session/event type name to retention days (see League).</summary>
    public string? SessionTypeRetentionDays { get; set; }

    /// <summary>Monitor finals/championship events even when monitored teams aren't playing.</summary>
    public bool MonitorFinals { get; set; } = false;

    /// <summary>Monitor playoff/postseason rounds even when monitored teams aren't playing.</summary>
    public bool MonitorPlayoffs { get; set; } = false;

    /// <summary>Monitor preseason/exhibition games even when monitored teams are not playing.</summary>
    public bool MonitorPreseason { get; set; } = false;
    public SpecialEventTeamMode? FinalTeamMode { get; set; }
    public SpecialEventTeamMode? PlayoffTeamMode { get; set; }
    public SpecialEventTeamMode? PreseasonTeamMode { get; set; }
    public MonitorType SpecialEventsMonitorType { get; set; } = MonitorType.Future;

    /// <summary>Allow Highlights releases to match and grab for this league.</summary>
    public bool AllowHighlights { get; set; } = false;

    /// <summary>Per-league retention window in days (0 = keep forever).</summary>
    public int RetentionDays { get; set; } = 0;

    /// <summary>Whether automatic missing-download acquisition may run for this league.</summary>
    public bool AutomaticMissingEnabled { get; set; } = true;

    /// <summary>Event-age window in days for automatic missing downloads (0 = unlimited).</summary>
    public int AutomaticMissingMaxAgeDays { get; set; } = 0;

    /// <summary>Whether automatic upgrade acquisition may run for this league.</summary>
    public bool AutomaticUpgradeEnabled { get; set; } = true;

    /// <summary>Event-age window in days for automatic upgrades (0 = unlimited).</summary>
    public int AutomaticUpgradeMaxAgeDays { get; set; } = 0;

    /// <summary>
    /// Custom search query template. Supports tokens: {League}, {Year}, {Month}, {Day},
    /// {Round}, {Week}, {EventTitle}, {HomeTeam}, {AwayTeam}, {vs}, {Season}
    /// If null/empty, uses default query generation based on sport type.
    /// </summary>
    public string? SearchQueryTemplate { get; set; }

    /// <summary>
    /// Convert DTO to League entity for database
    /// </summary>
    public League ToLeague()
    {
        return new League
        {
            ExternalId = ExternalId,
            Name = Name,
            Sport = Sport,
            SportFormat = SportFormat,
            Country = Country,
            Description = Description,
            Monitored = Monitored,
            EnableDvr = EnableDvr,
            MonitorType = MonitorType,
            QualityProfileId = QualityProfileId,
            RootFolderId = RootFolderId,
            SearchForMissingEvents = SearchForMissingEvents,
            SearchForCutoffUnmetEvents = SearchForCutoffUnmetEvents,
            // "Full Event" is stored in one spelling, so queries can match it.
            MonitoredParts = Sportarr.Api.Services.EventPartDetector.IsFullEventOnly(MonitoredParts, null)
                ? Sportarr.Api.Services.EventPartDetector.FullEventSegmentName
                : MonitoredParts,
            MonitoredSessionTypes = MonitoredSessionTypes,
            MonitoredEventTypes = MonitoredEventTypes,
            MonitoredFacets = MonitoredFacets,
            SessionTypeQualityProfiles = SessionTypeQualityProfiles,
            SessionTypeRetentionDays = SessionTypeRetentionDays,
            MonitorFinals = FinalTeamMode.HasValue ? FinalTeamMode == SpecialEventTeamMode.AllTeams : MonitorFinals,
            MonitorPlayoffs = PlayoffTeamMode.HasValue ? PlayoffTeamMode == SpecialEventTeamMode.AllTeams : MonitorPlayoffs,
            MonitorPreseason = PreseasonTeamMode.HasValue ? PreseasonTeamMode == SpecialEventTeamMode.AllTeams : MonitorPreseason,
            FinalTeamMode = FinalTeamMode ?? (MonitorFinals ? SpecialEventTeamMode.AllTeams : SpecialEventTeamMode.Off),
            PlayoffTeamMode = PlayoffTeamMode ?? (MonitorPlayoffs ? SpecialEventTeamMode.AllTeams : SpecialEventTeamMode.Off),
            PreseasonTeamMode = PreseasonTeamMode ?? (MonitorPreseason ? SpecialEventTeamMode.AllTeams : SpecialEventTeamMode.Off),
            SpecialEventsMonitorType = SpecialEventsMonitorType,
            AllowHighlights = AllowHighlights,
            KeepAllEvents = KeepAllEvents,
            RetentionDays = Math.Max(0, RetentionDays),
            AutomaticMissingEnabled = AutomaticMissingEnabled,
            AutomaticMissingMaxAgeDays = Math.Max(0, AutomaticMissingMaxAgeDays),
            AutomaticUpgradeEnabled = AutomaticUpgradeEnabled,
            AutomaticUpgradeMaxAgeDays = Math.Max(0, AutomaticUpgradeMaxAgeDays),
            SearchQueryTemplate = SearchQueryTemplate,
            LogoUrl = LogoUrl,
            BannerUrl = BannerUrl,
            PosterUrl = PosterUrl,
            Website = Website,
            FormedYear = FormedYear,
            Tags = Tags ?? new(),
            Added = DateTime.UtcNow
        };
    }
}

/// <summary>
/// DTO for returning leagues to the frontend (uses camelCase without JsonPropertyName)
/// Avoids JsonPropertyName conflicts when serializing to frontend
/// </summary>
public class LeagueResponse
{
    public int Id { get; set; }
    public string? ExternalId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Sport { get; set; } = string.Empty;
    public string? SportFormat { get; set; }
    public string? Country { get; set; }
    public string? Description { get; set; }
    public bool Monitored { get; set; }
    public MonitorType MonitorType { get; set; }
    public int? QualityProfileId { get; set; }
    public int RetentionDays { get; set; }
    public bool AutomaticMissingEnabled { get; set; } = true;
    public int AutomaticMissingMaxAgeDays { get; set; }
    public bool AutomaticUpgradeEnabled { get; set; } = true;
    public int AutomaticUpgradeMaxAgeDays { get; set; }

    /// <summary>
    /// Recording priority rank for DVR stream-slot conflicts (issue #504).
    /// An event's rank is the highest of its home team, away team and this
    /// league. Higher wins under the Preempt conflict policy.
    /// </summary>
    public int Priority { get; set; }

    public int? RootFolderId { get; set; }

    /// <summary>
    /// Absolute folder holding this league's files. Null when no root folder is
    /// bound, or when league folders are turned off, because then the league has
    /// no folder of its own. The endpoint fills this in; the mapper cannot,
    /// since it needs the root folder and the media management settings.
    /// </summary>
    public string? Path { get; set; }

    public bool SearchForMissingEvents { get; set; }
    public bool SearchForCutoffUnmetEvents { get; set; }
    public string? MonitoredParts { get; set; }
    // The parts to restore when Full Event is turned off. "*" stands for all parts.
    public string? PartsBeforeFullEvent { get; set; }
    public string? MonitoredSessionTypes { get; set; }
    public string? MonitoredEventTypes { get; set; }
    public string? MonitoredFacets { get; set; }
    public string? SessionTypeQualityProfiles { get; set; }
    public string? SessionTypeRetentionDays { get; set; }
    public bool MonitorFinals { get; set; }
    public bool MonitorPlayoffs { get; set; }
    public bool MonitorPreseason { get; set; }
    public SpecialEventTeamMode FinalTeamMode { get; set; }
    public SpecialEventTeamMode PlayoffTeamMode { get; set; }
    public SpecialEventTeamMode PreseasonTeamMode { get; set; }
    public MonitorType SpecialEventsMonitorType { get; set; }
    public bool AllowHighlights { get; set; }

    /// <summary>
    /// Whether the DVR auto-scheduler may record this league.
    ///
    /// The setting could be written but never read back, so after a reload no
    /// client could tell an explicit opt-out from the default, and an edit
    /// round trip switched automatic recording back on.
    /// </summary>
    public bool EnableDvr { get; set; } = true;

    /// <summary>
    /// Whether events outside the monitored-team filter are kept.
    ///
    /// Same problem: it could not be seen or set through the normal league
    /// contract, so events the caller asked to keep were dropped by the next
    /// sync anyway.
    /// </summary>
    public bool KeepAllEvents { get; set; }

    /// <summary>
    /// Extra names this league is known by, separated by commas, pipes or
    /// slashes. Release matching already reads these, but with no way to see
    /// or set them a release using a sponsor-branded name was simply missed.
    /// </summary>
    public string? AlternateName { get; set; }

    public string? SearchQueryTemplate { get; set; }
    public string? LogoUrl { get; set; }
    public string? BannerUrl { get; set; }
    public string? PosterUrl { get; set; }
    public string? Website { get; set; }
    public string? FormedYear { get; set; }
    public DateTime Added { get; set; }
    public DateTime? LastUpdate { get; set; }

    /// <summary>
    /// Total number of events in this league (calculated field, not stored in DB)
    /// </summary>
    public int EventCount { get; set; }

    /// <summary>
    /// Number of monitored events in this league (calculated field, not stored in DB)
    /// </summary>
    public int MonitoredEventCount { get; set; }

    /// <summary>
    /// Number of downloaded/imported events (calculated field, not stored in DB)
    /// </summary>
    public int FileCount { get; set; }

    /// <summary>
    /// Number of monitored events that have been downloaded (calculated field)
    /// Used for progress calculation: DownloadedMonitoredCount / MonitoredEventCount
    /// </summary>
    public int DownloadedMonitoredCount { get; set; }

    /// <summary>
    /// Number of monitored events that should have a file by now but do not
    /// (calculated field). Events that start in the future are not counted.
    /// </summary>
    public int MissingCount { get; set; }

    /// <summary>
    /// Number of monitored events without a file that start after now
    /// (calculated field). They cannot have aired yet, so they are not missing.
    /// </summary>
    public int UpcomingCount { get; set; }

    public List<int> Tags { get; set; } = new();

    /// <summary>
    /// Download progress percentage (0-100) for monitored events
    /// </summary>
    public double ProgressPercent { get; set; }

    /// <summary>
    /// Status of the league's download progress
    /// - "complete" = all monitored events downloaded
    /// - "continuing" = has future events, some downloaded
    /// - "missing" = missing downloads for monitored events
    /// - "unmonitored" = no events monitored
    /// </summary>
    public string ProgressStatus { get; set; } = "unmonitored";

    /// <summary>
    /// Convert League entity to response DTO
    /// </summary>
    public static LeagueResponse FromLeague(
        League league,
        int eventCount = 0,
        int monitoredEventCount = 0,
        int fileCount = 0,
        int downloadedMonitoredCount = 0,
        bool hasFutureEvents = false,
        int upcomingCount = 0)
    {
        // Progress accounting: an unmonitored event that has a file still
        // counts as downloaded. A common workflow is unmonitoring an event
        // once it has reached the desired quality (to stop upgrade searches);
        // those files must not vanish from the stats. The "wanted" set is
        // monitored events plus unmonitored events that already have files.
        // Upcoming events have not started, so they are neither missing nor
        // wanted yet. Missing is monitored events without a file that have
        // started. This matches the Wanted page.
        var withoutFileCount = monitoredEventCount - downloadedMonitoredCount;
        upcomingCount = Math.Clamp(upcomingCount, 0, Math.Max(0, withoutFileCount));
        var missingCount = withoutFileCount - upcomingCount;
        var unmonitoredDownloadedCount = Math.Max(0, fileCount - downloadedMonitoredCount);
        var wantedCount = monitoredEventCount - upcomingCount + unmonitoredDownloadedCount;
        var progressPercent = wantedCount > 0
            ? (double)fileCount / wantedCount * 100
            : 0;

        // Determine status
        string progressStatus;
        if (wantedCount == 0)
        {
            // Only upcoming events are monitored, so nothing is due yet.
            progressStatus = upcomingCount > 0 ? "continuing" : "unmonitored";
        }
        else if (fileCount >= wantedCount)
        {
            // Everything wanted is downloaded
            progressStatus = hasFutureEvents ? "continuing" : "complete";
        }
        else if (fileCount > 0)
        {
            progressStatus = "partial";
        }
        else
        {
            progressStatus = "missing";
        }

        return new LeagueResponse
        {
            Id = league.Id,
            ExternalId = league.ExternalId,
            Name = league.Name,
            Sport = league.Sport,
            SportFormat = league.SportFormat,
            Country = league.Country,
            Description = league.Description,
            Monitored = league.Monitored,
            MonitorType = league.MonitorType,
            QualityProfileId = league.QualityProfileId,
            RootFolderId = league.RootFolderId,
            SearchForMissingEvents = league.SearchForMissingEvents,
            SearchForCutoffUnmetEvents = league.SearchForCutoffUnmetEvents,
            MonitoredParts = league.MonitoredParts,
            PartsBeforeFullEvent = league.PartsBeforeFullEvent,
            MonitoredSessionTypes = league.MonitoredSessionTypes,
            MonitoredEventTypes = league.MonitoredEventTypes,
            MonitoredFacets = league.MonitoredFacets,
            SessionTypeQualityProfiles = league.SessionTypeQualityProfiles,
            SessionTypeRetentionDays = league.SessionTypeRetentionDays,
            MonitorFinals = league.MonitorFinals,
            MonitorPlayoffs = league.MonitorPlayoffs,
            MonitorPreseason = league.MonitorPreseason,
            FinalTeamMode = league.FinalTeamMode,
            PlayoffTeamMode = league.PlayoffTeamMode,
            PreseasonTeamMode = league.PreseasonTeamMode,
            SpecialEventsMonitorType = league.SpecialEventsMonitorType,
            AllowHighlights = league.AllowHighlights,
            EnableDvr = league.EnableDvr,
            KeepAllEvents = league.KeepAllEvents,
            AlternateName = league.AlternateName,
            RetentionDays = league.RetentionDays,
            AutomaticMissingEnabled = league.AutomaticMissingEnabled,
            AutomaticMissingMaxAgeDays = league.AutomaticMissingMaxAgeDays,
            AutomaticUpgradeEnabled = league.AutomaticUpgradeEnabled,
            AutomaticUpgradeMaxAgeDays = league.AutomaticUpgradeMaxAgeDays,
            Priority = league.Priority,
            SearchQueryTemplate = league.SearchQueryTemplate,
            LogoUrl = league.LogoUrl,
            BannerUrl = league.BannerUrl,
            PosterUrl = league.PosterUrl,
            Website = league.Website,
            FormedYear = league.FormedYear,
            Added = league.Added,
            LastUpdate = league.LastUpdate,
            EventCount = eventCount,
            MonitoredEventCount = monitoredEventCount,
            FileCount = fileCount,
            DownloadedMonitoredCount = downloadedMonitoredCount,
            MissingCount = missingCount,
            UpcomingCount = upcomingCount,
            ProgressPercent = Math.Round(progressPercent, 1),
            ProgressStatus = progressStatus,
            Tags = league.Tags
        };
    }
}

/// <summary>
/// DTO for Sportarr API league data returned to frontend
/// Uses exact field names that frontend expects (strLeague, strSport, strBadge, etc.)
/// This avoids issues with JsonPropertyName not being applied during serialization
/// </summary>
public class SportarrLeagueDto
{
    public string IdLeague { get; set; } = string.Empty;
    public string StrLeague { get; set; } = string.Empty;
    public string StrSport { get; set; } = string.Empty;
    public string? StrSportFormat { get; set; }
    public string? StrLeagueAlternate { get; set; }
    public string? IntFormedYear { get; set; }
    public string? StrCountry { get; set; }
    public string? StrDescriptionEN { get; set; }
    public string? StrBadge { get; set; }
    public string? StrLogo { get; set; }
    public string? StrBanner { get; set; }
    public string? StrPoster { get; set; }
    public string? StrWebsite { get; set; }

    public static SportarrLeagueDto FromLeague(League league)
    {
        return new SportarrLeagueDto
        {
            IdLeague = league.ExternalId ?? "",
            StrLeague = league.Name,
            StrSport = league.Sport,
            StrSportFormat = league.SportFormat,
            StrCountry = league.Country,
            StrDescriptionEN = league.Description,
            IntFormedYear = league.FormedYear,
            StrBadge = league.LogoUrl,
            StrLogo = league.LogoUrl,
            StrBanner = league.BannerUrl,
            StrPoster = league.PosterUrl,
            StrWebsite = league.Website
        };
    }
}

/// <summary>
/// Request model for refreshing events from Sportarr API
/// </summary>
public class RefreshEventsRequest
{
    /// <summary>
    /// Seasons to refresh (e.g., ["2024", "2025"]). If null, uses API-provided seasons.
    /// </summary>
    public List<string>? Seasons { get; set; }

    /// <summary>
    /// Scope of the refresh:
    /// - "current" (default): only current and future seasons (~5-8 seasons). Fast.
    ///   Suitable for "did anything new happen this season?" — the common case.
    /// - "full": every historical season the league has on Sportarr API.
    ///   Slow, especially when sportarr-api's cache is cold for older seasons.
    ///   Use when the user knows historical cached data was wrong and was
    ///   corrected on the server, and they want their local Sportarr DB
    ///   re-synced against the corrected data.
    /// Unknown / missing values fall through to "current" for safety.
    /// </summary>
    public string? Scope { get; set; }
}

/// <summary>
/// Request model for updating monitored teams for a league
/// </summary>
public class UpdateMonitoredTeamsRequest
{
    /// <summary>
    /// External team IDs (from Sportarr API) to monitor
    /// If null or empty, league will be set as not monitored
    /// </summary>
    public List<string>? MonitoredTeamIds { get; set; }
}

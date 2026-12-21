using System.Text.Json.Serialization;
using Sportarr.Api.Converters;
using Sportarr.Api.Helpers;
using Sportarr.Api.Services;

namespace Sportarr.Api.Models;

/// <summary>
/// Request model for creating a new event (universal for all sports)
/// </summary>
public class CreateEventRequest
{
    /// <summary>
    /// Whether to look for this event as soon as it is added.
    ///
    /// The add dialog has always offered "Start search immediately" and the
    /// answer had nowhere to go: the field did not exist, so the box did
    /// nothing whichever way it was left.
    /// </summary>
    public bool SearchOnAdd { get; set; }

    /// <summary>
    /// Event ID from Sportarr API API
    /// </summary>
    public string? ExternalId { get; set; }

    public required string Title { get; set; }

    /// <summary>
    /// Sport type (e.g., "Soccer", "Fighting", "Basketball", "Baseball")
    /// </summary>
    public required string Sport { get; set; }

    /// <summary>
    /// League/competition ID (REQUIRED for Sportarr API alignment)
    /// UFC, Premier League, NBA are all leagues in Sportarr API
    /// </summary>
    public int? LeagueId { get; set; }

    /// <summary>
    /// Home team ID (for team sports)
    /// </summary>
    public int? HomeTeamId { get; set; }

    /// <summary>
    /// Away team ID (for team sports)
    /// </summary>
    public int? AwayTeamId { get; set; }

    /// <summary>
    /// Season identifier (e.g., "2024", "2024-25")
    /// </summary>
    public string? Season { get; set; }

    /// <summary>
    /// Plex-compatible season number
    /// </summary>
    public int? SeasonNumber { get; set; }

    /// <summary>
    /// Plex-compatible episode number
    /// </summary>
    public int? EpisodeNumber { get; set; }

    /// <summary>
    /// Round/week number (e.g., "Week 10", "Round 32")
    /// </summary>
    public string? Round { get; set; }

    public DateTime EventDate { get; set; }
    public string? Venue { get; set; }
    public string? Location { get; set; }

    /// <summary>
    /// TV broadcast information (network, channel)
    /// </summary>
    public string? Broadcast { get; set; }

    /// <summary>
    /// Event status from Sportarr API (Scheduled, Live, Completed, etc.)
    /// </summary>
    public string? Status { get; set; }

    public bool Monitored { get; set; } = true;
    public int? QualityProfileId { get; set; }
    public List<string>? Images { get; set; }
}

/// <summary>
/// Universal Event model for all sports
/// Aligns with Sportarr API V2 API structure
/// </summary>
public class Event
{
    public int Id { get; set; }

    /// <summary>
    /// Event ID from Sportarr API. As of the hub's short_id-primary
    /// migration this carries the hub short_id (e.g. ev-848683) on
    /// every response. Stored in the DB as the row's stable foreign
    /// key against the upstream metadata.
    /// </summary>
    [JsonPropertyName("idEvent")]
    public string? ExternalId { get; set; }

    /// <summary>
    /// TheSportsDB cross-reference id when one exists for this
    /// canonical row. Arrives on inbound API responses and is
    /// persisted on sync since 2026-08-10, so consumers such as the
    /// webhook payload can carry it. Also still used during sync to
    /// migrate legacy rows whose stored ExternalId held the
    /// TheSportsDB id from before the short_id-primary flip.
    /// </summary>
    [JsonPropertyName("tsdbId")]
    public string? TsdbId { get; set; }

    [JsonPropertyName("strEvent")]
    public required string Title { get; set; }

    /// <summary>
    /// Sport type (e.g., "Soccer", "Fighting", "Basketball")
    /// </summary>
    [JsonPropertyName("strSport")]
    public required string Sport { get; set; }

    /// <summary>
    /// League/competition this event belongs to
    /// Sportarr API treats UFC, Premier League, NBA all as Leagues
    /// </summary>
    public int? LeagueId { get; set; }
    public League? League { get; set; }

    /// <summary>
    /// League external id (lg- short id) as emitted on metadata API event
    /// rows. JSON-only: lets consumers of cross-league event lists (the
    /// follow-athlete discovery) group by league without a local League row.
    /// </summary>
    [JsonPropertyName("idLeague")]
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string? LeagueExternalId { get; set; }

    /// <summary>
    /// League display name as emitted on metadata API event rows. JSON-only.
    /// </summary>
    [JsonPropertyName("strLeague")]
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string? ApiLeagueName { get; set; }

    /// <summary>
    /// Home team external ID from Sportarr API API
    /// Used for team-based filtering during event sync
    /// </summary>
    [JsonPropertyName("idHomeTeam")]
    public string? HomeTeamExternalId { get; set; }

    /// <summary>
    /// Away team external ID from Sportarr API API
    /// Used for team-based filtering during event sync
    /// </summary>
    [JsonPropertyName("idAwayTeam")]
    public string? AwayTeamExternalId { get; set; }

    /// <summary>
    /// Home team name from Sportarr API API
    /// </summary>
    [JsonPropertyName("strHomeTeam")]
    public string? HomeTeamName { get; set; }

    /// <summary>
    /// Away team name from Sportarr API API
    /// </summary>
    [JsonPropertyName("strAwayTeam")]
    public string? AwayTeamName { get; set; }

    /// <summary>
    /// Home team (for team sports and combat sports)
    /// In combat sports: Fighter 1 or "Red Corner"
    /// </summary>
    public int? HomeTeamId { get; set; }
    public Team? HomeTeam { get; set; }

    /// <summary>
    /// Away team (for team sports and combat sports)
    /// In combat sports: Fighter 2 or "Blue Corner"
    /// </summary>
    public int? AwayTeamId { get; set; }
    public Team? AwayTeam { get; set; }

    /// <summary>
    /// Season year or identifier (e.g., "2024", "2024-25")
    /// </summary>
    [JsonPropertyName("strSeason")]
    public string? Season { get; set; }

    /// <summary>
    /// Plex-compatible season number (extracted from Season string)
    /// For year-based seasons, this is the year as an integer (2024)
    /// For multi-year seasons like "2023-2024", this is the start year (2023)
    /// </summary>
    public int? SeasonNumber { get; set; }

    /// <summary>
    /// Plex-compatible episode number within the season
    /// Auto-assigned sequentially when events are synced
    /// Allows Plex to display events as episodes in a TV show structure
    /// </summary>
    public int? EpisodeNumber { get; set; }

    /// <summary>
    /// Digit width for episode numbers in generated names. The resolver
    /// sets it from the season's highest episode number, so a season past
    /// 99 events names every episode with three digits and names sort in
    /// episode order. Transient; never stored or serialized.
    /// </summary>
    [JsonIgnore]
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public int EpisodeDigits { get; set; } = 2;

    /// <summary>
    /// Round/week number (e.g., "Week 10", "Round 32", "Quarterfinals")
    /// </summary>
    [JsonPropertyName("intRound")]
    public string? Round { get; set; }

    // Keep full-season evidence when team filtering omits the final.
    [JsonIgnore]
    public bool? HasLaterSeasonFinal { get; set; }

    /// <summary>
    /// Event date and time in UTC. Mapped from strTimestamp (preferred, includes time)
    /// or dateEvent (fallback, date only). strTimestamp provides accurate UTC times
    /// for proper timezone conversion in the frontend.
    /// Uses custom converter to handle null strTimestamp values from older events.
    /// </summary>
    [JsonPropertyName("strTimestamp")]
    [JsonConverter(typeof(EventDateConverter))]
    public DateTime EventDate { get; set; }

    /// <summary>
    /// Fallback date field from Sportarr API (date only, no time).
    /// Used during API deserialization, then copied into BroadcastDate.
    /// Not stored in database.
    /// </summary>
    [JsonPropertyName("dateEvent")]
    [JsonConverter(typeof(EventDateConverter))]
    public DateTime DateEventFallback { get; set; }

    /// <summary>
    /// Broadcast-local date (no time component) as published by the
    /// upstream API. The API resolves this from the league's IANA
    /// broadcast timezone, so AEW Dynamite "Dec 31, 2025 8pm Eastern"
    /// arrives as BroadcastDate=2025-12-31 even though
    /// EventDate=2026-01-01T01:00Z. CRITICAL for filenames, indexer
    /// queries, and Plex originallyAvailableAt: scene release groups
    /// and broadcasters all key off this date, not UTC.
    /// API binding: prefers the new "broadcastDate" field (TZ-anchored)
    /// the upstream service computes per league. ApplyBroadcastDateFallback
    /// fills it from EventDate.Date (UTC) when the upstream response
    /// is older / pre-rollout — this fallback drifts a day for
    /// late-Eastern events but matches the previous behavior.
    /// </summary>
    [JsonPropertyName("broadcastDate")]
    [JsonConverter(typeof(NullableEventDateConverter))]
    public DateTime? BroadcastDate { get; set; }

    /// <summary>
    /// True when BroadcastDate was filled by a client-side fallback
    /// (dateEvent or the UTC instant) rather than served by the API.
    /// A fallback is an approximation that can sit one day off for
    /// late-Eastern events, so matching must not treat it as the
    /// authoritative broadcast-local date. Transient; never serialized.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool BroadcastDateIsFallback { get; set; }

    /// <summary>
    /// True when BroadcastDate came off the wire as an authoritative
    /// broadcast-local date. False for client-side approximations and
    /// the legacy boot-time backfill, whose value is UTC-derived and
    /// can sit one day off. Matching only enforces the exact-day rule
    /// for team sports when this is true.
    /// </summary>
    public bool BroadcastDateVerified { get; set; }

    /// <summary>
    /// IANA broadcast timezone (e.g. "America/New_York") resolved by
    /// the upstream API from the league name. Used for UI display
    /// ("airs 8pm America/New_York") and to render scheduled times in
    /// the broadcaster's local clock. Null for events whose league
    /// has no known TZ mapping; UI should fall back to UTC display.
    /// Not persisted — purely transient on API responses.
    /// </summary>
    [JsonPropertyName("broadcastTimezone")]
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string? BroadcastTimezone { get; set; }

    [JsonPropertyName("strVenue")]
    public string? Venue { get; set; }

    [JsonPropertyName("strCountry")]
    public string? Location { get; set; }

    /// <summary>
    /// TV broadcast information (network, channel, streaming service)
    /// Populated from Sportarr API TV schedule
    /// </summary>
    public string? Broadcast { get; set; }

    public bool Monitored { get; set; } = true;

    /// <summary>
    /// True when a person decided this event's monitoring rather than a filter
    /// matching it. Two things read it. The sync works monitoring out again
    /// from the league's settings for every other event, so a setting reaches
    /// events that already existed, and this is what stops it overruling a
    /// choice. The out-of-filter cleanup keeps these events, because an event
    /// sits outside the filter for exactly the reason the person chose.
    ///
    /// Set by the event control either way, since turning monitoring off is
    /// as much a decision as turning it on, and by the season and add-event
    /// controls, the v3 compatibility surface and followed athletes when
    /// they turn it on. A sync's own matching never sets it. It outlives an
    /// automatic unmonitor, so switching a league off and on again cannot
    /// quietly make a picked game deletable. The retention window releases it.
    /// </summary>
    public bool ManuallyMonitored { get; set; }

    /// <summary>
    /// True when this event lost a DVR stream slot to a higher-priority
    /// booking, or an automatic booking for it was refused because every
    /// holder outranks it (issue #504). The backlog pass searches it once
    /// it has aired even when the league has not opted into missing-event
    /// searches; the auto-schedulers skip it meanwhile so a pass does not
    /// re-offer and refuse it. Cleared once the backlog search has run or
    /// the event is booked successfully.
    /// </summary>
    public bool PreemptedSearchPending { get; set; }

    /// <summary>
    /// Which fight card parts to monitor for Fighting sports (comma-separated: "Early Prelims,Prelims,Main Card")
    /// If null or empty, uses league's MonitoredParts setting as default
    /// Only applies when EnableMultiPartEpisodes is true in config and Sport is Fighting/MMA/UFC/Boxing/etc.
    /// </summary>
    public string? MonitoredParts { get; set; }

    /// <summary>
    /// The MonitoredParts value from before "Full Event" was chosen. Turning
    /// Full Event off restores it. "*" stands for null (all parts). Null means
    /// nothing is stored.
    /// </summary>
    public string? PartsBeforeFullEvent { get; set; }

    public bool HasFile { get; set; }
    public string? FilePath { get; set; }
    public long? FileSize { get; set; }
    public string? Quality { get; set; }
    public int? QualityProfileId { get; set; }
    public List<string> Images { get; set; } = new();

    /// <summary>
    /// Event poster image URL from Sportarr API API (not stored in DB, used during deserialization)
    /// </summary>
    // Image URLs go through ImageUrlNormalizer so legacy
    // www.thesportsdb.com URLs get rewritten to r2.thesportsdb.com
    // on assignment. See League.LogoUrl for the rationale.

    [JsonPropertyName("strPoster")]
    public string? PosterUrl
    {
        get => _posterUrl;
        set => _posterUrl = ImageUrlNormalizer.Normalize(value);
    }
    private string? _posterUrl;

    /// <summary>
    /// Event thumbnail image URL from Sportarr API API (not stored in DB, used during deserialization)
    /// </summary>
    [JsonPropertyName("strThumb")]
    public string? ThumbUrl
    {
        get => _thumbUrl;
        set => _thumbUrl = ImageUrlNormalizer.Normalize(value);
    }
    private string? _thumbUrl;

    /// <summary>
    /// Event banner image URL from Sportarr API API (not stored in DB, used during deserialization)
    /// </summary>
    [JsonPropertyName("strBanner")]
    public string? BannerUrl
    {
        get => _bannerUrl;
        set => _bannerUrl = ImageUrlNormalizer.Normalize(value);
    }
    private string? _bannerUrl;

    /// <summary>
    /// Event fanart image URL from Sportarr API API (not stored in DB, used during deserialization)
    /// </summary>
    [JsonPropertyName("strFanart")]
    public string? FanartUrl
    {
        get => _fanartUrl;
        set => _fanartUrl = ImageUrlNormalizer.Normalize(value);
    }
    private string? _fanartUrl;

    public DateTime Added { get; set; } = DateTime.UtcNow;
    public DateTime? LastUpdate { get; set; }


    // Results (populated after event completion)
    /// <summary>
    /// Home team/fighter score (for completed events)
    /// </summary>
    /// Sportarr API sometimes returns scores as strings, so we store as string
    [JsonPropertyName("intHomeScore")]
    public string? HomeScore { get; set; }

    /// <summary>
    /// Away team/fighter score (for completed events)
    /// Sportarr API sometimes returns scores as strings, so we store as string
    /// </summary>
    [JsonPropertyName("intAwayScore")]
    public string? AwayScore { get; set; }

    /// <summary>
    /// Event status from Sportarr API (Scheduled, Live, Completed, Postponed, Cancelled)
    /// </summary>
    [JsonPropertyName("strStatus")]
    public string? Status { get; set; }

    /// <summary>
    /// Event description/summary from the upstream API (strDescriptionEN).
    /// Persisted so the local media-agent metadata API can serve episode
    /// overviews to Plex/Emby/Jellyfin without a round-trip to the hub.
    /// </summary>
    [JsonPropertyName("strDescriptionEN")]
    public string? Description { get; set; }

    /// <summary>
    /// Files associated with this event (for multi-part episodes)
    /// </summary>
    public List<EventFile> Files { get; set; } = new();
}

/// <summary>
/// Represents a file associated with an event
/// For multi-part episodes (fighting sports), multiple files can exist for one event
/// </summary>
public class EventFile
{
    public int Id { get; set; }

    /// <summary>
    /// Event this file belongs to
    /// </summary>
    public int EventId { get; set; }
    public Event? Event { get; set; }

    /// <summary>
    /// Full path to the file on disk
    /// </summary>
    public required string FilePath { get; set; }

    /// <summary>
    /// File size in bytes
    /// </summary>
    public long Size { get; set; }

    /// <summary>
    /// Quality of the file (e.g., "1080p WEB-DL")
    /// </summary>
    public string? Quality { get; set; }

    /// <summary>
    /// Quality score calculated from quality string (higher = better)
    /// Used for upgrade comparison and display
    /// </summary>
    public int QualityScore { get; set; }

    /// <summary>
    /// Score from custom formats (higher = better match to user preferences)
    /// </summary>
    public int CustomFormatScore { get; set; }

    /// <summary>
    /// Video codec (e.g., "H.264", "HEVC", "AV1")
    /// Used for multi-part consistency checks
    /// </summary>
    public string? Codec { get; set; }

    /// <summary>
    /// Video source/container (e.g., "WEB-DL", "BluRay", "HDTV")
    /// Used for multi-part consistency checks
    /// </summary>
    public string? Source { get; set; }

    /// <summary>
    /// True when the file is an IPTV recording made by the DVR. Source can't
    /// say this: a recording imported through the library parses as "HDTV",
    /// the same as an HDTV release from an indexer.
    /// </summary>
    public bool IsIptvRecording { get; set; }

    /// <summary>
    /// Part name for multi-part episodes (e.g., "Early Prelims", "Prelims", "Main Card")
    /// Null for single-file events
    /// </summary>
    public string? PartName { get; set; }

    /// <summary>
    /// Part number for multi-part episodes (1, 2, 3, 4...)
    /// Null for single-file events
    /// </summary>
    public int? PartNumber { get; set; }

    /// <summary>
    /// When this file was added/imported
    /// </summary>
    public DateTime Added { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Last time file existence was verified
    /// </summary>
    public DateTime? LastVerified { get; set; }

    /// <summary>
    /// Whether file currently exists on disk (updated by disk scan service)
    /// </summary>
    public bool Exists { get; set; } = true;

    /// <summary>
    /// True when the file sits in a ".sportarr-parked" folder, hidden from the
    /// media server. FilePath holds that parked path. A "Full Event" event parks
    /// its part files, and the switch back to parts parks the whole file.
    /// </summary>
    public bool IsParked { get; set; }

    /// <summary>
    /// Timestamp the file first went missing (Exists transitioned true to false).
    /// Cleared when the file is found again. The disk scanner uses this with
    /// Config.EventFileMissingDeleteAfterDays as a grace period before hard-
    /// deleting the row. Protects against transient unreachability — backup
    /// restored to a new server, NAS reconnects, container restart racing the
    /// network mount, etc. — without permanently leaking rows for files the
    /// user has actually deleted.
    /// </summary>
    public DateTime? MissingSince { get; set; }

    /// <summary>
    /// True when the disk scan unmonitored this file's part after the file
    /// was deleted. Later scans skip a flagged part, so a manual re-monitor
    /// of the part survives. The flag clears when the file is found again.
    /// </summary>
    public bool PartUnmonitoredByScan { get; set; }

    /// <summary>
    /// Mark the file missing, but do not start the grace-period clock. Only
    /// the disk scan starts it, because only the scan checks whether the
    /// root folder looks like a share that is down. A file that stays
    /// missing keeps its clock.
    /// </summary>
    public void MarkMissing()
    {
        if (Exists)
            MissingSince = null;
        Exists = false;
    }

    /// <summary>
    /// Mark the file present, stop the grace-period clock, and clear the
    /// unmonitored-part flag, so a later deletion unmonitors the part again.
    /// </summary>
    public void MarkPresent()
    {
        Exists = true;
        MissingSince = null;
        PartUnmonitoredByScan = false;
    }

    /// <summary>
    /// Original release title from the indexer (the grabbed filename before renaming)
    /// Useful for verifying correct content was downloaded (e.g., checking "Prelims" vs "Main Card")
    /// </summary>
    public string? OriginalTitle { get; set; }

    /// <summary>
    /// Audio codec, e.g. "AC-3", "E-AC-3", "AAC". Read from the file by the
    /// probe. Kept apart from Codec, which is the VIDEO codec, because a
    /// consumer scoring a subtitle against a release compares both.
    /// </summary>
    public string? AudioCodec { get; set; }

    /// <summary>
    /// When the codec and language fields became final: ffprobe read the
    /// file, or the user saved them. Null means neither happened, so the
    /// background probe may still fill empty fields.
    /// </summary>
    public DateTime? MediaProbedAt { get; set; }

    /// <summary>
    /// The scene release name, set ONLY when this file came from a real grab.
    /// Null for manual imports, library imports and DVR recordings, because
    /// none of those has a release name.
    ///
    /// OriginalTitle cannot serve this purpose. It is always populated, but
    /// depending on the import path it holds a filename or an event title, and
    /// a subtitle provider given one of those searches for a release that never
    /// existed. Null is the useful answer there, since a consumer can then fall
    /// back to matching on the file hash.
    /// </summary>
    public string? ReleaseTitle { get; set; }

    /// <summary>
    /// Release group extracted from the original filename (e.g., "MWR", "FLUX", "NTb")
    /// Used for file renaming with {Release Group} token
    /// </summary>
    public string? ReleaseGroup { get; set; }

    /// <summary>
    /// Audio/subtitle languages present in the file (e.g., ["English", "Spanish"]).
    /// Stored as a JSON array. User-editable via the file metadata editor.
    /// </summary>
    public List<string> Languages { get; set; } = new();

    /// <summary>
    /// Indexer-side flags from the original release (e.g., "Freeleech", "Internal", "Scene", "Nuked").
    /// Stored as a comma-separated token list. Sourced from the indexer at grab time
    /// where available, user-editable via the file metadata editor afterward.
    /// </summary>
    public string? IndexerFlags { get; set; }
}

/// <summary>
/// DTO for returning events to the frontend (uses camelCase without JsonPropertyName)
/// Avoids JsonPropertyName conflicts when serializing to frontend
/// Similar to LeagueResponse pattern
/// </summary>
public class EventResponse
{
    public int Id { get; set; }
    public string? ExternalId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Sport { get; set; } = string.Empty;
    public int? LeagueId { get; set; }
    public string? LeagueName { get; set; }
    public string? LeagueLogoUrl { get; set; }
    public int? HomeTeamId { get; set; }
    public string? HomeTeamName { get; set; }
    public int? AwayTeamId { get; set; }
    public string? AwayTeamName { get; set; }
    public string? Season { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public string? Round { get; set; }
    public DateTime EventDate { get; set; }
    /// <summary>
    /// Broadcast-local date the event is branded by (e.g. "Monday Night
    /// Raw 2026-05-04" stays Monday even though the UTC instant rolls
    /// into Tuesday). Use this for filename-style display and "what date
    /// is this on the broadcaster's calendar" UI; EventDate stays as the
    /// canonical UTC instant for ordering and live status.
    /// </summary>
    public DateTime? BroadcastDate { get; set; }

    /// <summary>
    /// IANA broadcast timezone (e.g. "America/New_York"). UI may use it
    /// to localize EventDate for display. Null when the upstream API
    /// has no league mapping.
    /// </summary>
    public string? BroadcastTimezone { get; set; }
    public string? Venue { get; set; }
    public string? Location { get; set; }
    public string? Broadcast { get; set; }
    public bool Monitored { get; set; }

    /// <summary>
    /// True when a person monitored this event rather than the sync. The
    /// clean-up and the sync both leave these alone, so a consumer can tell
    /// why a row outlived a clean-up.
    /// </summary>
    public bool ManuallyMonitored { get; set; }

    /// <summary>
    /// True when the event lost a DVR stream slot to a higher-priority
    /// booking and the backlog pass still owes it a search (issue #504).
    /// </summary>
    public bool PreemptedSearchPending { get; set; }
    public string? MonitoredParts { get; set; }
    public bool HasFile { get; set; }
    public string? FilePath { get; set; }
    public long? FileSize { get; set; }
    public string? Quality { get; set; }
    public int? QualityProfileId { get; set; }
    public List<string> Images { get; set; } = new();

    /// <summary>
    /// 16:9 event still (strThumb). Kept as its own field so list views can
    /// prefer it over the poster: posters are 2:3 and get badly cropped in
    /// wide/square slots, and TheSportsDB carries a thumb for almost every
    /// event while posters are much sparser.
    /// </summary>
    public string? ThumbUrl { get; set; }
    public DateTime Added { get; set; }
    public DateTime? LastUpdate { get; set; }
    public string? HomeScore { get; set; }
    public string? AwayScore { get; set; }
    public string? Status { get; set; }

    /// <summary>
    /// Files associated with this event (includes part information)
    /// </summary>
    public List<EventFileResponse> Files { get; set; } = new();

    /// <summary>
    /// Part-level status for multi-part episodes (null for single-file events)
    /// </summary>
    public List<PartStatus>? PartStatuses { get; set; }

    /// <summary>
    /// True when the event type defines parts. A Full Event event has no part
    /// rows, so the UI uses this value to offer a switch back to parts.
    /// Null for sports without parts.
    /// </summary>
    public bool? EventTypeHasParts { get; set; }

    /// <summary>
    /// The part names the event type defines, in part order. Empty when the
    /// event type has no parts. Null for sports without parts.
    /// </summary>
    public List<string>? EventTypePartNames { get; set; }

    /// <summary>
    /// DVR recording information for this event (if any)
    /// Populated separately via EventDvrService.GetEventDvrStatusAsync
    /// </summary>
    public EventDvrInfo? DvrInfo { get; set; }

    /// <summary>
    /// Convert Event entity to response DTO
    /// </summary>
    /// <param name="includeMissingFiles">Also list files that are marked
    /// missing. Their Exists is false and MissingSince tells when they went
    /// missing. Off by default, because the library pages treat every listed
    /// file as present.</param>
    public static EventResponse FromEvent(Event evt, bool enableMultiPartEpisodes, bool filesLoaded, League? leagueOverride = null,
        bool includeMissingFiles = false)
    {
        var league = leagueOverride ?? evt.League;
        var completeFromFiles = EventPartDetector.AreAllMonitoredPartsPresent(
            evt, enableMultiPartEpisodes, league);
        var response = new EventResponse
        {
            Id = evt.Id,
            ExternalId = evt.ExternalId,
            Title = evt.Title,
            Sport = evt.Sport,
            LeagueId = evt.LeagueId,
            LeagueName = league?.Name,
            LeagueLogoUrl = league?.LogoUrl,
            HomeTeamId = evt.HomeTeamId,
            HomeTeamName = evt.HomeTeam?.Name,
            AwayTeamId = evt.AwayTeamId,
            AwayTeamName = evt.AwayTeam?.Name,
            Season = evt.Season,
            SeasonNumber = evt.SeasonNumber,
            EpisodeNumber = evt.EpisodeNumber,
            Round = evt.Round,
            EventDate = evt.EventDate,
            BroadcastDate = evt.BroadcastDate,
            BroadcastTimezone = evt.BroadcastTimezone,
            Venue = evt.Venue,
            Location = evt.Location,
            Broadcast = evt.Broadcast,
            Monitored = evt.Monitored,
            ManuallyMonitored = evt.ManuallyMonitored,
            PreemptedSearchPending = evt.PreemptedSearchPending,
            MonitoredParts = evt.MonitoredParts,
            // Trust the stored flag only when this query did not load the files.
            HasFile = filesLoaded ? completeFromFiles : evt.HasFile,
            FilePath = evt.FilePath,
            FileSize = evt.FileSize,
            Quality = evt.Quality,
            QualityProfileId = evt.QualityProfileId,
            Images = evt.Images,
            // The entity's ThumbUrl only carries a value on API-deserialized
            // objects (it is not a DB column); for library events the thumb
            // lives in Images, where the metadata API embeds the image kind
            // in the filename (thumbnail_/poster_/banner_/fanart_).
            ThumbUrl = evt.ThumbUrl
                ?? evt.Images?.FirstOrDefault(u => u != null && u.Contains("thumb", StringComparison.OrdinalIgnoreCase)),
            Added = evt.Added,
            LastUpdate = evt.LastUpdate,
            HomeScore = evt.HomeScore,
            AwayScore = evt.AwayScore,
            Status = evt.Status,
            // Missing files are left out unless the caller asks for them.
            Files = evt.Files.Where(f => f.Exists || includeMissingFiles).Select(EventFileResponse.FromEventFile).ToList()
        };

        // Build part statuses for fighting sports
        if (EventPartDetector.IsFightingSport(evt.Sport ?? string.Empty))
        {
            response.PartStatuses = BuildPartStatuses(evt, league, enableMultiPartEpisodes);
            response.EventTypeHasParts = EventPartDetector.EventUsesMultiPart(
                evt.Title, evt.Sport ?? string.Empty, league?.Name);
            response.EventTypePartNames = response.EventTypeHasParts == true
                ? EventPartDetector.GetSegmentDefinitions(evt.Sport ?? "Fighting", evt.Title, league?.Name)
                    .Where(s => s.PartNumber > 0)
                    .Select(s => s.Name)
                    .ToList()
                : new List<string>();
        }

        return response;
    }

    /// <summary>
    /// Build part status list for multi-part episodes
    /// Uses event-type-aware part detection (e.g., Fight Night events don't have Early Prelims)
    /// </summary>
    private static List<PartStatus> BuildPartStatuses(Event evt, League? league, bool enableMultiPartEpisodes)
    {
        // A "Full Event" event is one file. It has no part rows.
        if (enableMultiPartEpisodes && EventPartDetector.IsFullEventOnly(evt.MonitoredParts, league?.MonitoredParts))
            return new List<PartStatus>();

        // Get event-type-aware segments from EventPartDetector
        // This accounts for differences like UFC PPV (4 parts) vs Fight Night (2 parts)
        var segmentDefinitions = EventPartDetector.GetSegmentDefinitions(evt.Sport ?? "Fighting", evt.Title, league?.Name);

        // Filter out "Full Event" (part number 0) - it's not a multi-part segment
        var allParts = segmentDefinitions
            .Where(s => s.PartNumber > 0)
            .Select(s => new { Name = s.Name, Number = s.PartNumber })
            .ToList();

        // If the event itself is not monitored, all parts are unmonitored.
        // Whether a part has a file is a separate question: reporting them all
        // as not downloaded made an unmonitored event look empty even with
        // every part sitting in the library.
        if (!evt.Monitored)
        {
            return allParts.Select(part =>
            {
                var partFile = evt.Files.FirstOrDefault(f => f.PartNumber == part.Number && f.Exists);
                return new PartStatus
                {
                    PartName = part.Name,
                    PartNumber = part.Number,
                    Monitored = false,
                    Downloaded = partFile != null,
                    File = partFile != null ? EventFileResponse.FromEventFile(partFile) : null
                };
            }).ToList();
        }

        // Parse monitored parts (comma-separated like "Early Prelims,Prelims,Main Card")
        // Convention:
        // - null = all parts monitored (default)
        // - "" (empty string) = NO parts monitored
        // - "Part1,Part2" = specific parts monitored
        var effectiveMonitoredParts = evt.MonitoredParts ?? league?.MonitoredParts;
        var monitoredPartNames = effectiveMonitoredParts == null
            ? new HashSet<string>() // null means all parts monitored by default (handled below)
            : effectiveMonitoredParts.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // If MonitoredParts is null, default to all parts monitored
        // If MonitoredParts is empty string "", no parts are monitored
        var defaultMonitorAll = effectiveMonitoredParts == null;

        var partStatuses = new List<PartStatus>();

        foreach (var part in allParts)
        {
            var isMonitored = defaultMonitorAll || EventPartDetector.IsMonitored(monitoredPartNames, part.Name);
            var file = evt.Files.FirstOrDefault(f => f.PartNumber == part.Number && f.Exists);

            partStatuses.Add(new PartStatus
            {
                PartName = part.Name,
                PartNumber = part.Number,
                Monitored = isMonitored,
                Downloaded = file != null,
                File = file != null ? EventFileResponse.FromEventFile(file) : null
            });
        }

        return partStatuses;
    }
}

/// <summary>
/// DTO for event file information
/// </summary>
public class EventFileResponse
{
    public int Id { get; set; }
    public int EventId { get; set; }
    public string FilePath { get; set; } = string.Empty;
    public long Size { get; set; }
    public string? Quality { get; set; }
    public int QualityScore { get; set; }
    public int CustomFormatScore { get; set; }
    public string? Codec { get; set; }
    /// <summary>Audio codec, read from the file. Codec above is the video codec.</summary>
    public string? AudioCodec { get; set; }
    public string? Source { get; set; }
    public string? ReleaseGroup { get; set; }
    public string? OriginalTitle { get; set; }
    /// <summary>Scene release name, null unless this file came from a real grab.</summary>
    public string? ReleaseTitle { get; set; }
    public List<string> Languages { get; set; } = new();
    public string? IndexerFlags { get; set; }
    public string? PartName { get; set; }
    public int? PartNumber { get; set; }
    public DateTime Added { get; set; }
    public DateTime? LastVerified { get; set; }
    public bool Exists { get; set; }
    /// <summary>When the file went missing. Null while the file is on disk.</summary>
    // Left out when null, so a read without includeMissing sends the same
    // fields as before the grace period existed.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? MissingSince { get; set; }
    /// <summary>True when no probe or user save made the media fields final.
    /// The server uses it to queue a probe, and does not send it.</summary>
    [JsonIgnore]
    public bool NeedsMediaProbe { get; set; }
    public bool IsParked { get; set; }

    public static EventFileResponse FromEventFile(EventFile file)
    {
        // Rows from older imports keep the spelling of their source, such as
        // "x264" or "eng". The API gives one name for each codec and language,
        // so a consumer does not have to know every source.
        return new EventFileResponse
        {
            Id = file.Id,
            EventId = file.EventId,
            FilePath = file.FilePath,
            Size = file.Size,
            Quality = file.Quality,
            QualityScore = file.QualityScore,
            CustomFormatScore = file.CustomFormatScore,
            Codec = MediaInfoNames.VideoCodec(file.Codec),
            AudioCodec = MediaInfoNames.AudioCodec(file.AudioCodec),
            Source = file.Source,
            ReleaseGroup = file.ReleaseGroup,
            OriginalTitle = file.OriginalTitle,
            ReleaseTitle = file.ReleaseTitle,
            Languages = MediaInfoNames.LanguageNames(file.Languages),
            IndexerFlags = file.IndexerFlags,
            PartName = file.PartName,
            PartNumber = file.PartNumber,
            Added = file.Added,
            LastVerified = file.LastVerified,
            Exists = file.Exists,
            MissingSince = file.Exists ? null : file.MissingSince,
            NeedsMediaProbe = file.MediaProbedAt == null,
            IsParked = file.IsParked
        };
    }
}

/// <summary>
/// Status of a specific part for multi-part episodes
/// </summary>
public class PartStatus
{
    /// <summary>
    /// Part name (e.g., "Early Prelims", "Prelims", "Main Card")
    /// </summary>
    public string PartName { get; set; } = string.Empty;

    /// <summary>
    /// Part number (1, 2, 3, 4...)
    /// </summary>
    public int PartNumber { get; set; }

    /// <summary>
    /// Whether this part is monitored by the user
    /// </summary>
    public bool Monitored { get; set; }

    /// <summary>
    /// Whether this part has a file that exists on disk
    /// </summary>
    public bool Downloaded { get; set; }

    /// <summary>
    /// File associated with this part (null if not downloaded)
    /// </summary>
    public EventFileResponse? File { get; set; }
}

/// <summary>
/// DVR recording information for an event (for frontend display)
/// </summary>
public class EventDvrInfo
{
    /// <summary>
    /// Whether a channel is mapped to this event's league
    /// </summary>
    public bool HasChannelMapping { get; set; }

    /// <summary>
    /// Name of the mapped channel (if any)
    /// </summary>
    public string? MappedChannelName { get; set; }

    /// <summary>
    /// Whether DVR recording is possible (monitored + future + has channel)
    /// </summary>
    public bool CanRecord { get; set; }

    /// <summary>
    /// Current DVR status: None, Scheduled, Recording, Completed, Failed
    /// </summary>
    public string Status { get; set; } = "None";

    /// <summary>
    /// Recording ID if a recording exists
    /// </summary>
    public int? RecordingId { get; set; }

    /// <summary>
    /// Scheduled start time of recording
    /// </summary>
    public DateTime? ScheduledStart { get; set; }

    /// <summary>
    /// Scheduled end time of recording
    /// </summary>
    public DateTime? ScheduledEnd { get; set; }

    /// <summary>
    /// Output file path (for completed recordings)
    /// </summary>
    public string? OutputPath { get; set; }

    /// <summary>
    /// File size in bytes (for completed recordings)
    /// </summary>
    public long? FileSize { get; set; }

    /// <summary>
    /// Error message if recording failed
    /// </summary>
    public string? ErrorMessage { get; set; }
}

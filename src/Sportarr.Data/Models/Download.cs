namespace Sportarr.Api.Models;

/// <summary>
/// Download client types supported by Sportarr
/// </summary>
public enum DownloadClientType
{
    QBittorrent,
    Transmission,
    Deluge,
    RTorrent,
    UTorrent,
    Sabnzbd,
    NzbGet,
    Decypharr,
    DecypharrUsenet,
    NZBdav,
    TorrentBlackhole,
    UsenetBlackhole,
    Aria2,
    SynologyDownloadStation,
    SynologyDownloadStationUsenet
}

/// <summary>
/// Initial state for torrents when added to the download client.
/// Useful for testing automation before going live.
/// </summary>
public enum TorrentInitialState
{
    /// <summary>
    /// Start downloading immediately (default, normal behavior)
    /// </summary>
    Started = 0,

    /// <summary>
    /// Force start the torrent (ignore queue limits)
    /// </summary>
    ForceStarted = 1,

    /// <summary>
    /// Add torrent in stopped/paused state (useful for testing automation)
    /// </summary>
    Stopped = 2
}

/// <summary>
/// Binary queue position - the only scale qBittorrent, Deluge, Transmission
/// (and Vuze, which speaks the Transmission RPC) actually expose: move to
/// the front of the queue, or leave it wherever it landed.
/// </summary>
public enum DownloadPriority
{
    /// <summary>Leave the torrent wherever the client queued it (default).</summary>
    Last = 0,

    /// <summary>Move the torrent to the front of the queue right after adding it.</summary>
    First = 1
}

/// <summary>rTorrent's 4-level queue priority (d.priority.set).</summary>
public enum RTorrentQueuePriority
{
    VeryLow = 0,
    Low = 1,
    Normal = 2,
    High = 3
}

/// <summary>SABnzbd's queue priority scale (mode=queue&amp;name=priority).</summary>
public enum SabnzbdQueuePriority
{
    Default = -100,
    Paused = -2,
    Low = -1,
    Normal = 0,
    High = 1,
    Force = 2
}

/// <summary>NZBGet's queue priority scale (editqueue GroupSetPriority).</summary>
public enum NzbGetQueuePriority
{
    VeryLow = -100,
    Low = -50,
    Normal = 0,
    High = 50,
    VeryHigh = 100,
    Force = 900
}

/// <summary>
/// Download client configuration
/// </summary>
public class DownloadClient
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public DownloadClientType Type { get; set; }
    public required string Host { get; set; }
    public int Port { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? ApiKey { get; set; }
    public string? UrlBase { get; set; } // URL base path (e.g., "/sabnzbd" for SABnzbd, empty for root)
    public string Category { get; set; } = "sportarr";
    public string? PostImportCategory { get; set; } // Category to move downloads to after import
    public string? Directory { get; set; } // Override download directory
    public bool UseSsl { get; set; }
    public bool DisableSslCertificateValidation { get; set; } = false; // Allow self-signed certificates (for local networks)
    public bool Enabled { get; set; } = true;
    public int Priority { get; set; } = 1;
    public bool SequentialDownload { get; set; } = false; // Download pieces in order (useful for debrid services like Decypharr)
    public bool FirstAndLastFirst { get; set; } = false; // Prioritize first and last pieces (for quick video preview)
    public TorrentInitialState InitialState { get; set; } = TorrentInitialState.Started; // Initial state when torrent is added (Started, ForceStarted, Stopped)

    /// <summary>
    /// Queue priority for events that aired within the last 14 days (the
    /// "recent" window). Stored as a raw int rather than one
    /// shared enum because each client type's real API exposes a different
    /// scale: qBittorrent/Deluge/Transmission/Vuze are binary
    /// (<see cref="DownloadPriority"/>), rTorrent has 4 levels
    /// (<see cref="RTorrentQueuePriority"/>), and the usenet clients have
    /// their own graded scales (<see cref="SabnzbdQueuePriority"/>,
    /// <see cref="NzbGetQueuePriority"/>). The dispatch in
    /// DownloadClientService.ApplyQueuePriorityAsync interprets this value
    /// according to config.Type.
    /// </summary>
    public int RecentPriority { get; set; } = 0;

    /// <summary>Queue priority for events older than the 14-day recent window. See <see cref="RecentPriority"/>.</summary>
    public int OlderPriority { get; set; } = 0;

    // Per-client removal settings
    // Allows users with both Usenet and Torrents to configure them separately
    // e.g., SABnzbd can remove after import (no seeding needed) while qBittorrent preserves for seeding
    public bool RemoveCompletedDownloads { get; set; } = true; // Default ON for backwards compatibility
    public bool RemoveFailedDownloads { get; set; } = true;

    // Keep the download in the client when RSS replaces it with a better release,
    // instead of unconditionally deleting it. Used when an external manager owns
    // retention (e.g. a tracker-tagged seed service).
    public bool PreserveOnReplacement { get; set; } = false;

    // Blackhole client settings (TorrentBlackhole / UsenetBlackhole only).
    // BlackholeFolder is where grabbed .torrent/.nzb/.magnet files are written for the
    // external downloader to pick up; WatchFolder is where finished downloads appear.
    public string? BlackholeFolder { get; set; }
    public string? WatchFolder { get; set; }
    public bool SaveMagnetFiles { get; set; } // Write .magnet files for magnet-only releases (torrent blackhole)
    public bool ReadOnly { get; set; } = true; // Import by copy/hardlink and never delete watch folder contents

    /// <summary>
    /// How completed downloads from this client enter the library. Auto is the
    /// recommended default: torrents still present in the client are preserved
    /// (hardlink when the global setting allows, else copy) so seeding never
    /// breaks, and everything else moves. The explicit values exist for
    /// virtual-filesystem clients - e.g. Symlink keeps the library pointing at
    /// a streaming mount instead of pulling the bytes off it.
    /// </summary>
    public PostImportMode PostImportMode { get; set; } = PostImportMode.Auto;

    // Tags for scoping to specific leagues
    public List<int> Tags { get; set; } = new();

    public DateTime Created { get; set; } = DateTime.UtcNow;
    public DateTime? LastModified { get; set; }
}

/// <summary>
/// Per-download-client override for how imports transfer files.
/// </summary>
public enum PostImportMode
{
    /// <summary>Seeding-aware: preserve sources torrent clients still need, move the rest.</summary>
    Auto = 0,
    /// <summary>Always copy; source untouched.</summary>
    Copy = 1,
    /// <summary>Always hardlink (falls back to copy); source untouched.</summary>
    Hardlink = 2,
    /// <summary>
    /// Create a symlink in the library pointing at the source. Reserved and
    /// API-accepted but not exposed in the UI: symlink sources (debrid and
    /// virtual-mount tools) are auto-detected and re-linked regardless of
    /// mode, so no real setup needs to select this explicitly.
    /// </summary>
    Symlink = 3,
    /// <summary>Always move; source is consumed.</summary>
    Move = 4
}

/// <summary>
/// Download queue item status
/// </summary>
public enum DownloadStatus
{
    Queued,
    Downloading,
    Paused,
    Completed,
    Failed,
    Warning,
    Importing,
    Imported,
    ImportPending, // Download complete but waiting for path to become accessible
    ImportWarning  // Download complete but not an upgrade for existing file
}

/// <summary>
/// Download queue item
/// </summary>
public class DownloadQueueItem
{
    public int Id { get; set; }
    public int EventId { get; set; }
    public Event? Event { get; set; }
    public required string Title { get; set; }
    public required string DownloadId { get; set; } // ID from download client
    public int? DownloadClientId { get; set; }
    public DownloadClient? DownloadClient { get; set; }
    public DownloadStatus Status { get; set; }
    public string? Quality { get; set; }
    public long Size { get; set; }
    public long Downloaded { get; set; }
    public double Progress { get; set; } // 0-100
    public TimeSpan? TimeRemaining { get; set; }
    public string? ErrorMessage { get; set; }
    public List<string> StatusMessages { get; set; } = new(); // Status messages (warnings, errors)
    public DateTime Added { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
    public DateTime? ImportedAt { get; set; }
    public bool ClientCleanupCompleted { get; set; }
    public DateTime? ClientCleanupCheckedAt { get; set; }
    public DateTime? FailedAt { get; set; }

    // Enhanced download monitoring fields
    public int? RetryCount { get; set; } = 0;
    public int? ImportRetryCount { get; set; } = 0; // Separate counter for import retries (path accessibility)
    public DateTime? LastUpdate { get; set; }
    public DateTime? LastProgressAt { get; set; }
    public string? TorrentInfoHash { get; set; } // For blocklist tracking
    public string? Indexer { get; set; } // Which indexer this came from
    public int? IndexerId { get; set; } // Indexer ID for seed config lookup
    public string? Protocol { get; set; } // "Usenet" or "Torrent"

    /// <summary>
    /// Where the download client says the job landed on disk, captured from
    /// DownloadClientStatus.SavePath on each status poll. The v3 queue
    /// shim reports it as the record's outputPath, which is how external
    /// extractors find the folder when its name differs from the release
    /// title (Unpackerr joins its configured paths with the title first and
    /// falls back to this). Sticky: a poll that reports no path leaves the
    /// last known one in place, because a client drops the path as soon as
    /// the job leaves its history. Null until the first poll that carries a
    /// path, and for rows created before this field existed.
    /// </summary>
    public string? OutputPath { get; set; }

    /// <summary>
    /// Indexer flags carried over from the release that was grabbed (e.g.
    /// "freeleech", "internal", "scene"), so Custom Format IndexerFlag
    /// conditions can be re-evaluated consistently at rename/import time.
    /// Only populated when the queue item was created directly from a
    /// searched release (manual/automatic search, RSS auto-grab) - null for
    /// re-adopted, reaper-recovered, or manually-imported items where no
    /// original release selection exists.
    /// </summary>
    public string? IndexerFlags { get; set; }

    /// <summary>
    /// The download-client category/label this item was actually grabbed under -
    /// the resolved value (per-root-folder DefaultDownloadClientCategory override,
    /// or the client's own default) at the moment AddDownloadAsync was called, not
    /// the client's current configured Category. Download-client polling compares
    /// the live item's category against this instead of the client's live Category
    /// setting, so a legitimate download grabbed under a root-folder override isn't
    /// mistaken for another app's download just because it differs from the
    /// client's default. Null for rows created before this field existed; status
    /// polling falls back to the client's current Category for those.
    /// </summary>
    public string? GrabCategory { get; set; }

    /// <summary>
    /// Counter for tracking consecutive "not found" polls from download client.
    /// When download is removed from client externally (not through Sportarr),
    /// this counter increments. After 3 consecutive "not found" checks,
    /// the queue item is auto-removed.
    /// </summary>
    public int? MissingFromClientCount { get; set; } = 0;

    // Quality scores from the grabbed release
    public int QualityScore { get; set; }
    public int CustomFormatScore { get; set; }

    // Video codec and source for multi-part consistency checks
    public string? Codec { get; set; }  // H.264, HEVC, AV1, etc.
    public string? Source { get; set; } // WEB-DL, BluRay, HDTV, etc.

    /// <summary>
    /// The part of the event (for multi-part events like fight cards: "Early Prelims", "Prelims", "Main Card")
    /// Null if not a multi-part event or applies to the whole event
    /// </summary>
    public string? Part { get; set; }

    /// <summary>
    /// For pack downloads (like weekly packs), groups related queue items together.
    /// All events in the same pack share the same PackGroupId.
    /// This enables season-pack behavior where all episodes appear in queue.
    /// </summary>
    public Guid? PackGroupId { get; set; }

    /// <summary>
    /// Whether this queue item is part of a pack download
    /// </summary>
    public bool IsPack { get; set; } = false;

    /// <summary>
    /// Whether this download was triggered by a manual/interactive search (true)
    /// or an automatic/RSS search (false). Used to determine redownload behavior on failure.
    /// </summary>
    public bool IsManualSearch { get; set; } = false;

    // Universal event tracking (no subdivisions - all sports use Event.Monitored)
    // Event association is handled via EventId in DownloadQueueItem
}

/// <summary>
/// Indexer types for searching releases
/// </summary>
public enum IndexerType
{
    Torznab,
    Newznab,
    Rss,
    Torrent,
    BroadcasTheNet
}

/// <summary>
/// Indexer configuration for searching releases
/// </summary>
public class Indexer
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public IndexerType Type { get; set; }
    public required string Url { get; set; }
    public string? ApiKey { get; set; }
    public string ApiPath { get; set; } = "/api";
    public bool DisableSslCertificateValidation { get; set; } = false;

    // Enable/Disable controls
    public bool Enabled { get; set; } = true;
    public bool EnableRss { get; set; } = true;
    public bool EnableAutomaticSearch { get; set; } = true;
    public bool EnableInteractiveSearch { get; set; } = true;

    // Categories
    public List<string> Categories { get; set; } = new();
    public List<string>? AnimeCategories { get; set; }

    // Priority and seeding
    public int Priority { get; set; } = 25;
    public int MinimumSeeders { get; set; } = 1;
    public double? SeedRatio { get; set; }
    public int? SeedTime { get; set; } // in minutes
    public int? SeasonPackSeedTime { get; set; } // in minutes

    // Advanced settings
    public string? AdditionalParameters { get; set; }
    public List<string>? MultiLanguages { get; set; }
    public bool RejectBlocklistedTorrentHashes { get; set; } = true;
    public int? EarlyReleaseLimit { get; set; }

    // ----------------------------------------------------------------
    // Plain-RSS indexer fields. Only consulted when Type == IndexerType.Rss.
    // Modeled after the upstream "Torrent RSS Feed" indexer: search isn't
    // supported (the feed has no ?q= parameter), so for an Rss-typed
    // indexer EnableAutomaticSearch/EnableInteractiveSearch are forced
    // false at insert/update time. The seven parser-config fields below
    // are filled in by the Test endpoint via auto-detection so the user
    // doesn't pick the parser flavor manually.
    // ----------------------------------------------------------------

    /// <summary>Optional cookie string for protected RSS feeds.</summary>
    public string? Cookie { get; set; }

    /// <summary>
    /// Treat releases with size = 0 as valid. Useful for feeds that don't
    /// expose size at all (otherwise every item is rejected during eval).
    /// </summary>
    public bool RssAllowZeroSize { get; set; } = false;

    /// <summary>
    /// Use the ezRSS schema (xmlns="http://xmlns.ezrss.it/0.1/" — provides
    /// infoHash, contentLength, seeds, magnetURI as first-class elements).
    /// Set by Test auto-detection when the namespace is found on the feed.
    /// </summary>
    public bool RssUseEzrssFormat { get; set; } = false;

    /// <summary>Read the download URL from `<enclosure url="..."/>`.</summary>
    public bool RssUseEnclosureUrl { get; set; } = true;

    /// <summary>Read the size from `<enclosure length="..."/>`.</summary>
    public bool RssUseEnclosureLength { get; set; } = true;

    /// <summary>
    /// Regex-scrape size from `<description>` text (formats like "Size: 4.2 GB").
    /// </summary>
    public bool RssParseSizeInDescription { get; set; } = false;

    /// <summary>
    /// Regex-scrape "Seeder(s): N" / "Leecher(s): N" / "Peer(s): N" from
    /// `<description>` text. Best-effort — items without a match keep
    /// MinimumSeeders=null and pass the seeders filter.
    /// </summary>
    public bool RssParseSeedersInDescription { get; set; } = false;

    /// <summary>
    /// Custom XML element name to read size from (e.g. "size" or "Size" —
    /// some feeds use a non-namespaced bare tag instead of enclosure).
    /// </summary>
    [System.ComponentModel.DataAnnotations.MaxLength(50)]
    public string? RssSizeElementName { get; set; }

    /// <summary>
    /// Indexer-scoped FailDownloads policy. List of int values from the
    /// FailDownloads enum (Executables=0, PotentiallyDangerous=1,
    /// UserDefinedExtensions=2). When the import path detects a file
    /// in the download folder whose extension matches a category the
    /// user enabled here, the grab is escalated to a failed download
    /// (blocklist + retry) instead of being silently warned and skipped.
    /// </summary>
    public List<int> FailDownloads { get; set; } = new();

    // Download client association
    public int? DownloadClientId { get; set; }

    // Tags for filtering
    public List<int> Tags { get; set; } = new();

    // Rate limiting settings
    public int? QueryLimit { get; set; } // Max queries per hour (null = unlimited)
    public int? GrabLimit { get; set; } // Max grabs per hour (null = unlimited)
    public int RequestDelayMs { get; set; } = 0; // Delay between requests in milliseconds

    // Navigation property
    public IndexerStatus? Status { get; set; }

    public DateTime Created { get; set; } = DateTime.UtcNow;
    public DateTime? LastModified { get; set; }
}

/// <summary>
/// Indexer status for tracking health and rate limiting.
/// Tracks separate query and grab backoffs so a streak of grab failures
/// doesn't disable search (and vice versa).
/// </summary>
public class IndexerStatus
{
    public int Id { get; set; }

    // Foreign key to Indexer
    public int IndexerId { get; set; }
    public Indexer? Indexer { get; set; }

    // Query failure tracking (search/RSS failures)
    public int QueryFailures { get; set; } = 0;
    public DateTime? QueryDisabledUntil { get; set; } // Backoff for query failures
    public DateTime? LastQueryFailure { get; set; }
    public string? LastQueryFailureReason { get; set; }

    // Grab failure tracking (download failures) - separate from query failures.
    // Grab failures shouldn't prevent searching.
    public int GrabFailures { get; set; } = 0;
    public DateTime? GrabDisabledUntil { get; set; } // Backoff for grab failures
    public DateTime? LastGrabFailure { get; set; }
    public string? LastGrabFailureReason { get; set; }

    // Legacy field for backward compatibility (will be migrated to QueryFailures)
    public int ConsecutiveFailures { get; set; } = 0;
    public DateTime? LastFailure { get; set; }
    public string? LastFailureReason { get; set; }
    public DateTime? DisabledUntil { get; set; } // Legacy - use QueryDisabledUntil/GrabDisabledUntil

    // Rate limiting tracking (per-hour counters)
    public int QueriesThisHour { get; set; } = 0;
    public int GrabsThisHour { get; set; } = 0;
    public DateTime? HourResetTime { get; set; } // When to reset hourly counters

    // Success tracking
    public DateTime? LastSuccess { get; set; }
    public DateTime? LastRssSyncAttempt { get; set; }

    // HTTP 429 handling - respects Retry-After without adding exponential backoff
    public DateTime? RateLimitedUntil { get; set; } // Retry-After from 429 response

    // Connection error tracking - DNS/network errors don't escalate.
    // These are likely user network issues, not indexer problems.
    public int ConnectionErrors { get; set; } = 0;
    public DateTime? LastConnectionError { get; set; }
}

/// <summary>
/// Search result from indexer with quality evaluation
/// </summary>
public class ReleaseSearchResult
{
    public required string Title { get; set; }
    public required string Guid { get; set; }
    public required string DownloadUrl { get; set; }
    public string? InfoUrl { get; set; }
    public required string Indexer { get; set; }
    public int? IndexerId { get; set; } // For release profile filtering
    public string? TorrentInfoHash { get; set; } // For blocklist tracking
    public string Protocol { get; set; } = "Unknown"; // "Usenet" or "Torrent"
    public long Size { get; set; }
    public string? Quality { get; set; }

    // Keep source quality separate from profile evaluation.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SourceQuality { get; set; }
    public string? Source { get; set; } // WEB-DL, BluRay, HDTV, etc.
    public string? Codec { get; set; } // H.264, HEVC, AV1, etc.
    public string? Language { get; set; } // Detected language from title (English, German, French, etc.)

    /// <summary>
    /// For MULTI releases: the languages this indexer's MULTI releases
    /// carry, copied from the indexer's Multi Languages setting at fetch
    /// time so language custom formats can match against them.
    /// </summary>
    public List<string>? MultiLanguageNames { get; set; }

    public string? ReleaseGroup { get; set; } // Release group extracted from title (e.g., "MWR", "FLUX")
    public int? Seeders { get; set; }
    public int? Leechers { get; set; }
    public DateTime PublishDate { get; set; }

    /// <summary>
    /// Canonical event id ("ev-XXXXXXX") supplied by the indexer as a
    /// "sportarrid" torznab/newznab attribute (docs/RELEASE_NAMING.md).
    /// Normalized at parse time; treated as authoritative for matching,
    /// second in precedence to an id token in the release name itself.
    /// </summary>
    public string? SportarrEventId { get; set; }

    /// <summary>
    /// Canonical league id ("lg-XXXXXX") from the same attribute when the
    /// release is a pack tagged at league level.
    /// </summary>
    public string? SportarrLeagueId { get; set; }

    /// <summary>
    /// Indexer flags (e.g., "freeleech", "internal", "scene")
    /// Used by custom format IndexerFlag specifications
    /// </summary>
    public string? IndexerFlags { get; set; }

    /// <summary>
    /// Total calculated score (quality + custom formats)
    /// </summary>
    public int Score { get; set; }

    /// <summary>
    /// Match score for event-to-release matching (0-100)
    /// Higher score = better match to the event being searched for.
    /// Based on: team names, location, date, round number, etc.
    /// </summary>
    public int MatchScore { get; set; }

    /// <summary>
    /// Whether this release meets profile requirements
    /// </summary>
    public bool Approved { get; set; } = true;

    /// <summary>
    /// Reasons why this release was rejected (empty if approved)
    /// </summary>
    public List<string> Rejections { get; set; } = new();

    /// <summary>
    /// Source precedence lifted the quality profile's rejections because
    /// this release would replace an IPTV recording, so later quality
    /// filters let it through too.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ReplacesIptvRecording { get; set; }

    /// <summary>
    /// Custom formats that matched this release
    /// </summary>
    public List<MatchedFormat> MatchedFormats { get; set; } = new();

    /// <summary>
    /// Base quality score before custom formats
    /// </summary>
    public int QualityScore { get; set; }

    /// <summary>
    /// Score from custom formats
    /// </summary>
    public int CustomFormatScore { get; set; }

    /// <summary>
    /// Size-based score for tiebreaking.
    /// Higher score = closer to preferred size OR larger file when no preferred set.
    /// Uses 200MB rounding chunks to prevent minor differences affecting selection.
    /// </summary>
    public long SizeScore { get; set; }

    /// <summary>
    /// Whether this release is on the blocklist (still shown but marked)
    /// </summary>
    public bool IsBlocklisted { get; set; } = false;

    /// <summary>
    /// Reason for blocklisting (if blocklisted)
    /// </summary>
    public string? BlocklistReason { get; set; }

    /// <summary>
    /// The part of the event this release was searched for (for multi-part events like fight cards)
    /// E.g., "Prelims", "Main Card", "Early Prelims"
    /// Null if search was for the whole event
    /// </summary>
    public string? Part { get; set; }

    /// <summary>
    /// Whether this is a pack release (e.g., NFL-2025-Week15 containing multiple games)
    /// Pack releases require special handling - they contain files for multiple events
    /// </summary>
    public bool IsPack { get; set; } = false;
}

/// <summary>
/// Request model for release search
/// </summary>
public class ReleaseSearchRequest
{
    public required string Query { get; set; }
    public int? QualityProfileId { get; set; }
    public int MaxResultsPerIndexer { get; set; } = 100;
}

/// <summary>
/// Blocklist item for failed or rejected releases
/// </summary>
public class BlocklistItem
{
    public int Id { get; set; }
    public int? EventId { get; set; }
    public Event? Event { get; set; }
    public required string Title { get; set; }
    public string? TorrentInfoHash { get; set; } // For torrent blocking (optional for Usenet)
    public string? Indexer { get; set; }
    public string? Protocol { get; set; } // "Usenet" or "Torrent"
    public BlocklistReason Reason { get; set; }
    public string? Message { get; set; }
    public DateTime BlockedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The part of the event (for multi-part events like fight cards)
    /// Null if applies to the whole event
    /// </summary>
    public string? Part { get; set; }

    /// <summary>
    /// Filesystem path of the rejected import. Used to suppress disk-scan
    /// re-discovery: when the user rejects a disk-discovered PendingImport,
    /// the path is recorded here so DiskScanService.DiscoverNewFilesAsync
    /// skips it on subsequent scans even though the file still exists.
    /// Null for download-client-originated entries — those match by
    /// TorrentInfoHash or Title instead.
    /// </summary>
    public string? FilePath { get; set; }
}

/// <summary>
/// Reasons why a release was blocklisted
/// </summary>
public enum BlocklistReason
{
    FailedDownload,
    MissingFiles,
    CorruptedFiles,
    QualityMismatch,
    ManualBlock,
    ImportFailed
}

/// <summary>
/// Status of pending import (external download needing manual intervention)
/// </summary>
public enum PendingImportStatus
{
    Pending,        // Awaiting user action
    Importing,      // Currently being imported
    Completed,      // Successfully imported
    Rejected,       // User rejected this import
    Ignored         // User ignored this client job. Unignore deletes the row
}

/// <summary>
/// Pending import - external download from download client that needs
/// manual mapping. Surfaces in the Activity page so the user can confirm
/// the suggested event/part or pick a different one.
/// </summary>
public class PendingImport
{
    public int Id { get; set; }

    /// <summary>
    /// Download client that reported this file (null for disk-discovered files)
    /// </summary>
    public int? DownloadClientId { get; set; }
    public DownloadClient? DownloadClient { get; set; }

    /// <summary>
    /// Download ID from client (for tracking/removal)
    /// </summary>
    public required string DownloadId { get; set; }

    /// <summary>
    /// Original filename/title from download client
    /// </summary>
    public required string Title { get; set; }

    /// <summary>
    /// File path on disk (from download client)
    /// </summary>
    public required string FilePath { get; set; }

    /// <summary>
    /// File size in bytes
    /// </summary>
    public long Size { get; set; }

    /// <summary>
    /// Quality detected from filename/file
    /// </summary>
    public string? Quality { get; set; }

    /// <summary>
    /// Quality score calculated from detected quality
    /// </summary>
    public int QualityScore { get; set; }

    /// <summary>
    /// Current status of this import
    /// </summary>
    public PendingImportStatus Status { get; set; } = PendingImportStatus.Pending;

    /// <summary>
    /// Error message if import failed
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// User-selected or AI-suggested event ID for mapping
    /// </summary>
    public int? SuggestedEventId { get; set; }
    public Event? SuggestedEvent { get; set; }

    /// <summary>
    /// User-selected or AI-suggested part for multi-part episodes (Fighting sports)
    /// </summary>
    public string? SuggestedPart { get; set; }

    /// <summary>
    /// Confidence score for the suggestion (0-100)
    /// </summary>
    public int SuggestionConfidence { get; set; }

    /// <summary>
    /// When this was detected/added
    /// </summary>
    public DateTime Detected { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When user took action (completed or rejected)
    /// </summary>
    public DateTime? ResolvedAt { get; set; }

    /// <summary>
    /// Protocol (Torrent or Usenet)
    /// </summary>
    public string? Protocol { get; set; }

    /// <summary>
    /// Torrent info hash for tracking
    /// </summary>
    public string? TorrentInfoHash { get; set; }

    /// <summary>
    /// True if this is a multi-file pack (e.g., NFL-2025-Week15)
    /// Packs require special handling to import multiple events from one download
    /// </summary>
    public bool IsPack { get; set; }

    /// <summary>
    /// Number of video files in this download (for packs)
    /// </summary>
    public int FileCount { get; set; }

    /// <summary>
    /// Number of events this pack matches (populated after pack scan)
    /// </summary>
    public int MatchedEventsCount { get; set; }
}

/// <summary>
/// External download information from download client
/// Used for detecting downloads added outside of Sportarr
/// </summary>
public class ExternalDownloadInfo
{
    /// <summary>
    /// Download client's ID for this download (hash for torrents, nzo_id for usenet)
    /// </summary>
    public required string DownloadId { get; set; }

    /// <summary>
    /// Download title/name
    /// </summary>
    public required string Title { get; set; }

    /// <summary>
    /// Category assigned in download client
    /// </summary>
    public required string Category { get; set; }

    /// <summary>
    /// Full path where download is saved
    /// </summary>
    public required string FilePath { get; set; }

    /// <summary>
    /// Download size in bytes
    /// </summary>
    public long Size { get; set; }

    /// <summary>
    /// Is download completed?
    /// </summary>
    public bool IsCompleted { get; set; }

    /// <summary>
    /// Protocol (Torrent or Usenet)
    /// </summary>
    public string? Protocol { get; set; }

    /// <summary>
    /// Torrent info hash (torrent only)
    /// </summary>
    public string? TorrentInfoHash { get; set; }

    /// <summary>Equivalent IDs supplied by qBittorrent for ownership reconciliation.</summary>
    public string[] TorrentHashAliases { get; set; } = Array.Empty<string>();

    /// <summary>Shared client/category roots that must never be scanned as torrent content.</summary>
    public string[] SharedSavePaths { get; set; } = Array.Empty<string>();

    /// <summary>
    /// When download was completed
    /// </summary>
    public DateTime? CompletedDate { get; set; }
}

/// <summary>
/// Result of adding a download to a download client
/// </summary>
public class AddDownloadResult
{
    public bool Success { get; set; }
    public string? DownloadId { get; set; }
    public string? ErrorMessage { get; set; }
    public AddDownloadErrorType ErrorType { get; set; } = AddDownloadErrorType.None;

    public static AddDownloadResult Succeeded(string downloadId) => new()
    {
        Success = true,
        DownloadId = downloadId
    };

    public static AddDownloadResult Failed(string errorMessage, AddDownloadErrorType errorType = AddDownloadErrorType.Unknown) => new()
    {
        Success = false,
        ErrorMessage = errorMessage,
        ErrorType = errorType
    };
}

/// <summary>
/// Type of error when adding a download fails
/// </summary>
public enum AddDownloadErrorType
{
    None,
    Unknown,
    LoginFailed,
    InvalidTorrent,
    TorrentRejected,
    ConnectionFailed,
    Timeout,
    RateLimited
}

/// <summary>
/// History of grabbed releases - stores original release info for re-grabbing.
/// When users lose their media files but keep their database, they can
/// re-grab the exact same releases they originally downloaded.
/// </summary>
public class GrabHistory
{
    public int Id { get; set; }

    /// <summary>
    /// Event this grab was for
    /// </summary>
    public int EventId { get; set; }
    public Event? Event { get; set; }

    /// <summary>
    /// Original release title from the indexer
    /// </summary>
    public required string Title { get; set; }

    /// <summary>
    /// The indexer name that provided this release
    /// </summary>
    public required string Indexer { get; set; }

    /// <summary>
    /// Indexer ID for re-grabbing (may be null if indexer was deleted)
    /// </summary>
    public int? IndexerId { get; set; }

    /// <summary>
    /// Download URL (torrent file URL, magnet link, or NZB URL)
    /// </summary>
    public required string DownloadUrl { get; set; }

    /// <summary>
    /// GUID from the indexer (for deduplication)
    /// </summary>
    public required string Guid { get; set; }

    /// <summary>
    /// Protocol: "Torrent" or "Usenet"
    /// </summary>
    public required string Protocol { get; set; }

    /// <summary>
    /// Torrent info hash (for torrents - allows magnet link fallback)
    /// </summary>
    public string? TorrentInfoHash { get; set; }

    /// <summary>
    /// Release size in bytes
    /// </summary>
    public long Size { get; set; }

    /// <summary>
    /// Quality string (e.g., "1080p WEB-DL")
    /// </summary>
    public string? Quality { get; set; }

    /// <summary>
    /// Video codec (H.264, HEVC, etc.)
    /// </summary>
    public string? Codec { get; set; }

    /// <summary>
    /// Video source (WEB-DL, BluRay, etc.)
    /// </summary>
    public string? Source { get; set; }

    /// <summary>
    /// Quality score at time of grab
    /// </summary>
    public int QualityScore { get; set; }

    /// <summary>
    /// Custom format score at time of grab
    /// </summary>
    public int CustomFormatScore { get; set; }

    /// <summary>
    /// Part name for multi-part events (e.g., "Prelims", "Main Card")
    /// Null if not a multi-part grab
    /// </summary>
    public string? PartName { get; set; }

    /// <summary>
    /// When this release was grabbed
    /// </summary>
    public DateTime GrabbedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Whether the download was successfully imported
    /// </summary>
    public bool WasImported { get; set; } = false;

    /// <summary>
    /// When the file was imported (if applicable)
    /// </summary>
    public DateTime? ImportedAt { get; set; }

    /// <summary>
    /// Whether the media file currently exists on disk
    /// Updated by disk scan service
    /// </summary>
    public bool FileExists { get; set; } = false;

    /// <summary>
    /// Last time we attempted to re-grab this release
    /// Used to prevent spam re-grabs
    /// </summary>
    public DateTime? LastRegrabAttempt { get; set; }

    /// <summary>
    /// Number of times this has been re-grabbed
    /// </summary>
    public int RegrabCount { get; set; } = 0;

    /// <summary>
    /// Download client ID that was used for the original grab
    /// </summary>
    public int? DownloadClientId { get; set; }

    /// <summary>
    /// Download ID from the download client (torrent hash, SABnzbd nzo_id, etc.)
    /// Used to cross-reference against download client polls to prevent
    /// re-detection of Sportarr-initiated downloads as external.
    /// </summary>
    public string? DownloadId { get; set; }

    /// <summary>
    /// Whether this grab has been superseded by a newer grab for the same event+part.
    /// When a new grab is made (upgrade or replacement), older grabs are marked as superseded
    /// so users don't accidentally re-grab an old/replaced file.
    /// </summary>
    public bool Superseded { get; set; } = false;

    /// <summary>
    /// Where this grab's file landed when it imported. This is what makes a
    /// history row's delete action safe. Without it the row can only name its
    /// event, and deleting from a superseded row removed whatever file the
    /// event held instead, which destroyed a user's 4K file when they deleted
    /// a 720p row. Null for grabs that never imported and for rows created
    /// before this was recorded.
    /// </summary>
    public string? DestinationPath { get; set; }

    /// <summary>How the grab was made. Older rows hold Unknown.</summary>
    public GrabSource GrabSource { get; set; } = GrabSource.Unknown;

    /// <summary>The match score that the app gave the release at the grab, or null when it has none.</summary>
    public int? MatchScoreAtGrab { get; set; }

    /// <summary>True when the identity check hard-rejected the release at the grab.</summary>
    public bool IdentityRejectedAtGrab { get; set; } = false;

    /// <summary>True when the search list showed a crowd answer on this release. Phase 2 sets it.</summary>
    public bool CrowdHintShown { get; set; } = false;
}

/// <summary>
/// Type of file-lifecycle event recorded for an event's timeline. Grabs and
/// imports are already tracked (GrabHistory / ImportHistory); this captures the
/// removals those don't, so the per-event history shows the full chain
/// (grabbed -> imported -> deleted -> re-grabbed) the way the other *arr apps do.
/// </summary>
public enum EventFileHistoryType
{
    /// <summary>The user deleted the file manually.</summary>
    Deleted = 0,
    /// <summary>The file was removed because a better release was imported over it.</summary>
    DeletedForUpgrade = 1,
    /// <summary>The user replaced the file despite its lower preference rank.</summary>
    ReplacedManually = 2
}

/// <summary>
/// Records a file removal for an event so it appears on the event's history
/// timeline. Kept separate from GrabHistory/ImportHistory (which serve grab
/// dedup and import records); the per-event history endpoint merges all three.
/// </summary>
public class EventFileHistory
{
    public int Id { get; set; }

    /// <summary>Event this removal was for (null after the event is deleted).</summary>
    public int? EventId { get; set; }
    public Event? Event { get; set; }

    public EventFileHistoryType Type { get; set; }

    /// <summary>The removed file's path (or name) for display.</summary>
    public string? SourceTitle { get; set; }

    /// <summary>Quality of the removed file.</summary>
    public string? Quality { get; set; }

    /// <summary>Human-readable reason, e.g. "Upgraded to WEBDL-1080p" or "Deleted by user".</summary>
    public string? Reason { get; set; }

    /// <summary>Part name for multi-part events (null for single-file events).</summary>
    public string? Part { get; set; }

    public DateTime Date { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Cached release from RSS sync or search results.
/// This is the core of the RSS-first search strategy:
/// - RSS feeds are polled periodically and releases cached here
/// - When searching for an event, we query the local cache first (instant, no API calls)
/// - Active indexer search only happens as a fallback
///
/// Benefits:
/// - 1 API call per indexer per RSS sync vs N calls per event search
/// - All fuzzy matching happens locally with no rate limits
/// - Releases are discovered as they appear, not when you search
/// </summary>
public class ReleaseCache
{
    public int Id { get; set; }

    /// <summary>
    /// Original release title from the indexer (exactly as returned)
    /// </summary>
    public required string Title { get; set; }

    /// <summary>
    /// Normalized title for searching (lowercase, periods/dashes removed, diacritics stripped)
    /// </summary>
    public required string NormalizedTitle { get; set; }

    /// <summary>
    /// Space-separated searchable terms extracted from title
    /// Includes: original terms, location aliases, demonyms, common substitutions
    /// Example: "formula1 2025 round19 united states usa american cota austin gp"
    /// This enables efficient LIKE queries for fuzzy matching
    /// </summary>
    public required string SearchTerms { get; set; }

    /// <summary>
    /// GUID from the indexer (for deduplication)
    /// </summary>
    public required string Guid { get; set; }

    /// <summary>
    /// Download URL (torrent file URL, magnet link, or NZB URL)
    /// </summary>
    public required string DownloadUrl { get; set; }

    /// <summary>
    /// Info/details page URL (optional)
    /// </summary>
    public string? InfoUrl { get; set; }

    /// <summary>
    /// Name of the indexer that provided this release
    /// </summary>
    public required string Indexer { get; set; }

    /// <summary>
    /// Indexer ID (for faster joins)
    /// </summary>
    public int? IndexerId { get; set; }

    /// <summary>
    /// Protocol: "Torrent" or "Usenet"
    /// </summary>
    public required string Protocol { get; set; }

    /// <summary>
    /// Torrent info hash (for blocklist checking and magnet fallback)
    /// </summary>
    public string? TorrentInfoHash { get; set; }

    /// <summary>
    /// Release size in bytes
    /// </summary>
    public long Size { get; set; }

    /// <summary>
    /// Detected quality (e.g., "WEBDL-1080p", "HDTV-720p")
    /// </summary>
    public string? Quality { get; set; }

    /// <summary>
    /// Video source (WEB-DL, BluRay, HDTV, etc.)
    /// </summary>
    public string? Source { get; set; }

    /// <summary>
    /// Video codec (H.264, HEVC, AV1, etc.)
    /// </summary>
    public string? Codec { get; set; }

    /// <summary>
    /// Detected language from title
    /// </summary>
    public string? Language { get; set; }

    /// <summary>
    /// Number of seeders (for torrents)
    /// </summary>
    public int? Seeders { get; set; }

    /// <summary>
    /// Number of leechers (for torrents)
    /// </summary>
    public int? Leechers { get; set; }

    /// <summary>
    /// When the release was published by the indexer
    /// </summary>
    public DateTime PublishDate { get; set; }

    /// <summary>
    /// Indexer flags (e.g., "freeleech", "internal", "scene")
    /// </summary>
    public string? IndexerFlags { get; set; }

    /// <summary>
    /// When this release was added to the cache
    /// </summary>
    public DateTime CachedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When this cache entry expires (for cleanup)
    /// Default: 7 days from cache time for sports content
    /// </summary>
    public DateTime ExpiresAt { get; set; }

    /// <summary>
    /// Whether this release was from RSS sync (true) or active search (false)
    /// RSS releases are trusted more for timing
    /// </summary>
    public bool FromRss { get; set; } = true;

    /// <summary>
    /// Detected year from the release title (for date-based matching)
    /// </summary>
    public int? Year { get; set; }

    /// <summary>
    /// Detected month from the release title (for date-based matching)
    /// </summary>
    public int? Month { get; set; }

    /// <summary>
    /// Detected day from the release title (for date-based matching)
    /// </summary>
    public int? Day { get; set; }

    /// <summary>
    /// Detected round/week number from the release title (for motorsport/weekly sports)
    /// </summary>
    public int? RoundNumber { get; set; }

    /// <summary>
    /// Detected sport/league prefix (e.g., "Formula1", "UFC", "NFL", "NBA")
    /// </summary>
    public string? SportPrefix { get; set; }

    /// <summary>
    /// Whether this is a pack release (e.g., NFL-2025-Week15 containing multiple games)
    /// </summary>
    public bool IsPack { get; set; } = false;
}

/// <summary>
/// Download status returned from a download client. This lived in the file
/// holding a retired background service, so removing that service took a model
/// every client adapter uses with it.
/// </summary>
public class DownloadClientStatus
{
    public required string Status { get; set; }
    public double Progress { get; set; }
    public long Downloaded { get; set; }
    public long Size { get; set; }
    public TimeSpan? TimeRemaining { get; set; }
    public string? ErrorMessage { get; set; }
    public string? SavePath { get; set; }
    /// <summary>True only when the adapter identified this job's file or folder, rather than a shared root.</summary>
    public bool SavePathIsJobSpecific { get; set; }

    /// <summary>
    /// True when the client called the download complete but some articles
    /// were missing (NZBGet FAILURE/HEALTH with no par or unpack result).
    /// The video file can still be full size: NZBGet pre-allocates it with
    /// DirectWrite, so a missing video article hides behind the right size.
    /// The import decode-checks the video before it transfers it.
    /// </summary>
    public bool VideoIntegrityUnverified { get; set; }

    // Seed tracking fields for torrent clients
    public double? Ratio { get; set; } // Current upload/download ratio
    public DateTime? CompletedAt { get; set; } // When the download completed
    public DateTime? AddedAt { get; set; } // When the client created this job
    public bool TorrentIsStopped { get; set; }
}

/// <summary>
/// Response DTO for a pending import.
/// </summary>
/// <remarks>
/// The Event entity carries TheSportsDB JsonPropertyName attributes, so its
/// Title serializes as "strEvent". Returning the entity gave the manual import
/// dialog a suggestion object with no readable title. Map through
/// EventResponse instead, the same way the events endpoint does.
/// This DTO also keeps download client secrets out of the response.
/// </remarks>
public class PendingImportResponse
{
    public int Id { get; set; }
    public int? DownloadClientId { get; set; }
    public PendingImportClientResponse? DownloadClient { get; set; }
    public string DownloadId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public long Size { get; set; }
    public string? Quality { get; set; }
    public int QualityScore { get; set; }
    public PendingImportStatus Status { get; set; }
    public string? ErrorMessage { get; set; }
    public int? SuggestedEventId { get; set; }
    public EventResponse? SuggestedEvent { get; set; }
    public string? SuggestedPart { get; set; }
    public int SuggestionConfidence { get; set; }
    public DateTime Detected { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public string? Protocol { get; set; }
    public string? TorrentInfoHash { get; set; }

    /// <summary>
    /// The pack fields as the row stores them. The pack routes read the same
    /// flag. Only they scan the folder, so the list stays cheap.
    /// </summary>
    public bool IsPack { get; set; }
    public int FileCount { get; set; }
    public int MatchedEventsCount { get; set; }

    /// <summary>The highest confidence that an API response shows.</summary>
    public const int MaxShownConfidence = 100;

    /// <summary>
    /// The confidence as an API client sees it. The edit endpoint stores 101
    /// to mark the user's choice. That mark stays inside the app.
    /// </summary>
    public static int ShownConfidence(int confidence) => Math.Min(confidence, MaxShownConfidence);

    public static PendingImportResponse FromPendingImport(PendingImport import, bool enableMultiPartEpisodes) => new()
    {
        Id = import.Id,
        DownloadClientId = import.DownloadClientId,
        DownloadClient = import.DownloadClient is null
            ? null
            : new PendingImportClientResponse
            {
                Id = import.DownloadClient.Id,
                Name = import.DownloadClient.Name,
                PostImportCategory = import.DownloadClient.PostImportCategory
            },
        DownloadId = import.DownloadId,
        Title = import.Title,
        FilePath = import.FilePath,
        Size = import.Size,
        Quality = import.Quality,
        QualityScore = import.QualityScore,
        Status = import.Status,
        ErrorMessage = import.ErrorMessage,
        SuggestedEventId = import.SuggestedEventId,
        SuggestedEvent = import.SuggestedEvent is null
            ? null : EventResponse.FromEvent(import.SuggestedEvent, enableMultiPartEpisodes, filesLoaded: false),
        SuggestedPart = import.SuggestedPart,
        SuggestionConfidence = ShownConfidence(import.SuggestionConfidence),
        Detected = import.Detected,
        ResolvedAt = import.ResolvedAt,
        Protocol = import.Protocol,
        TorrentInfoHash = import.TorrentInfoHash,
        IsPack = import.IsPack,
        FileCount = import.FileCount,
        MatchedEventsCount = import.MatchedEventsCount
    };
}

/// <summary>
/// The download client fields the UI needs. Deliberately excludes the
/// password and API key that the full entity would expose.
/// </summary>
public class PendingImportClientResponse
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? PostImportCategory { get; set; }
}

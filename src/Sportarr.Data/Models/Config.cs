using System.Xml.Serialization;

namespace Sportarr.Api.Models;

/// <summary>
/// Main configuration file (config.xml).
/// </summary>
[XmlRoot("Config")]
public class Config
{
    // Merged provider guides run to hundreds of megabytes, so the stock limit
    // has to admit one without a setting change.
    public const int DefaultEpgMaxDownloadSizeMb = 512;
    // The stock limit before the move above. ConfigService raises a config
    // that still holds this value once, so an existing install admits a
    // merged guide without a setting change.
    public const int PreviousDefaultEpgMaxDownloadSizeMb = 256;
    public const int MinimumEpgMaxDownloadSizeMb = 1;
    public const int MaximumEpgMaxDownloadSizeMb = 512;

    // Security
    public string ApiKey { get; set; } = Guid.NewGuid().ToString("N");
    public string AuthenticationMethod { get; set; } = "None"; // None, Basic, Forms, External, Sso, Ldap
    public string AuthenticationRequired { get; set; } = "DisabledForLocalAddresses";
    public bool AuthenticationEnabled { get; set; } = false;

    /// <summary>
    /// IPs or CIDR ranges of the reverse proxy, comma or newline separated.
    /// External authentication reads sign-in headers only from these peers.
    /// </summary>
    public string TrustedProxies { get; set; } = "";

    /// <summary>
    /// External authentication was on before Trusted proxies existed. This
    /// marker grants no trust. It only selects the health warning text that
    /// tells the user that sign-in headers are now refused. Set once by the
    /// settings upgrade, cleared by a save.
    /// </summary>
    public bool ExternalAuthLegacyProxyTrust { get; set; } = false;

    // The first-run setup guide was dismissed or finished. Server-side so the
    // guide stays gone from every browser and machine, not just the one that
    // closed it.
    public bool OnboardingDismissed { get; set; } = false;
    public string Username { get; set; } = "";
    // Clients can POST a plaintext password to the settings endpoint, and an
    // old config.xml can still hold one from before hashing existed. Only the
    // derived hash and salt below are persisted.
    //
    // Readable but never written. XmlIgnore would have kept a plaintext value
    // out of the file, but it also stops the one already in an old file being
    // read, and startup needs to read it to hash it. Without that an upgrade
    // writes an empty hash and locks the user out. ShouldSerializePassword
    // below is what keeps it from being written back.
    public string Password { get; set; } = "";

    /// <summary>
    /// Tells XmlSerializer never to write this element. The plaintext is
    /// something to migrate away from, not something to keep.
    /// </summary>
    public bool ShouldSerializePassword() => false;
    public string PasswordHash { get; set; } = "";
    public string PasswordSalt { get; set; } = "";
    public int PasswordIterations { get; set; } = 10000;
    public string CertificateValidation { get; set; } = "Enabled";
    public string SslCertHash { get; set; } = "";

    // Single sign-on. The value of AuthenticationMethod is "sso".
    public string SsoProviderType { get; set; } = "oidc"; // oidc or oauth2
    public string SsoProviderName { get; set; } = "";
    public string SsoIssuer { get; set; } = "";
    public string SsoAuthorizeUrl { get; set; } = "";
    public string SsoTokenUrl { get; set; } = "";
    public string SsoUserInfoUrl { get; set; } = "";
    public string SsoIdField { get; set; } = "id";
    public string SsoScopes { get; set; } = "";
    public string SsoClientId { get; set; } = "";
    public string SsoClientSecret { get; set; } = "";

    /// <summary>
    /// The address of this Sportarr as the browser sees it, with the URL
    /// base. The redirect address comes from it. A request header never
    /// sets it, because any caller can send one.
    /// </summary>
    public string SsoAppUrl { get; set; } = "";

    /// <summary>
    /// The username and password also sign in while single sign-on is on.
    /// </summary>
    public bool SsoAllowPassword { get; set; } = false;

    /// <summary>
    /// The accounts that may sign in. A test sign-in adds an account.
    /// </summary>
    public List<SsoAccount> SsoAccounts { get; set; } = new();

    // LDAP sign-in. The value of AuthenticationMethod is "ldap".
    public string LdapHost { get; set; } = "";
    public int LdapPort { get; set; } = 636;
    public string LdapEncryption { get; set; } = "ldaps"; // ldaps, starttls or none
    public string LdapBindDn { get; set; } = "";
    public string LdapBindPassword { get; set; } = "";
    public string LdapBaseDn { get; set; } = "";
    public string LdapUserFilter { get; set; } = "(uid={username})";
    public string LdapIdAttribute { get; set; } = "entryUUID";

    /// <summary>
    /// The username and password also sign in while LDAP is on.
    /// </summary>
    public bool LdapAllowPassword { get; set; } = false;

    /// <summary>
    /// The accounts that may sign in. A test sign-in adds an account.
    /// ProviderKey is the directory key of the account's directory.
    /// </summary>
    public List<SsoAccount> LdapAccounts { get; set; } = new();

    // Host
    public string BindAddress { get; set; } = "*";
    public int Port { get; set; } = 1867; // Sportarr's default port
    public string UrlBase { get; set; } = "";
    public string InstanceName { get; set; } = "Sportarr";
    public bool EnableSsl { get; set; } = false;
    public int SslPort { get; set; } = 1868; // Sportarr's default SSL port
    public string SslCertPath { get; set; } = "";
    public string SslCertPassword { get; set; } = "";
    public bool LaunchBrowser { get; set; } = false; // Open the web UI in the default browser on startup

    // Proxy
    public bool UseProxy { get; set; } = false;
    public string ProxyType { get; set; } = "Http";
    public string ProxyHostname { get; set; } = "";
    public int ProxyPort { get; set; } = 8080;
    public string ProxyUsername { get; set; } = "";
    public string ProxyPassword { get; set; } = "";
    public string ProxyBypassFilter { get; set; } = "";
    public bool ProxyBypassLocalAddresses { get; set; } = true;

    // Logging
    public string LogLevel { get; set; } = "Info"; // Trace, Debug, Info, Warn, Error, Fatal
    public string ConsoleLogLevel { get; set; } = ""; // Separate log level for console (Docker). Empty = use LogLevel
    public int LogSizeLimit { get; set; } = 1; // Maximum log file size in MB before rotation

    // Analytics. Default ON for fresh installs (the arr-family convention);
    // existing installs keep whatever value their config.xml already holds.
    // Currently covers team alias suggestions - anonymous (team id + alias
    // strings + random install id), used to tally which aliases are worth
    // promoting into the shared metadata for everyone.
    public bool SendAnonymousUsageData { get; set; } = true;
    public bool AnalyticsEnabled { get; set; } = false;

    /// <summary>
    /// Random anonymous install identifier attached to usage-data
    /// submissions so the server can count one install once. Generated on
    /// first use; carries no personal or machine-derived information.
    /// </summary>
    public string AnalyticsInstanceId { get; set; } = "";

    /// <summary>
    /// Health check types (enum names) the user dismissed from the header
    /// banner. Persisted so a dismissal survives restarts and updates.
    /// Dismissal is honored for Notice/Warning levels only - an Error, or a
    /// dismissed check that escalates to Error, always resurfaces.
    /// </summary>
    public List<string> DismissedHealthCheckTypes { get; set; } = new();

    // Backup
    public string BackupFolder { get; set; } = "";
    public int BackupInterval { get; set; } = 7;
    public int BackupRetention { get; set; } = 28;

    // Update
    public string Branch { get; set; } = "main";
    // The Automatic Updates tick on the settings page. It is off until the
    // user ticks it. Sportarr finds the update method itself.
    public bool AutomaticUpdates { get; set; } = false;

    // v4.1.12 and earlier wrote this tick. It did nothing, so it must not
    // start updates now. Old files keep loading with it. Do not read it.
    [Obsolete("Use AutomaticUpdates. The old tick did nothing and must not start updates.")]
    public bool UpdateAutomatically { get; set; } = false;

    // A custom update script. Only config.xml sets these two. The script
    // runs only when UpdateMechanism is Script and the path is set. Older
    // versions kept the path after the user picked another mechanism. That
    // leftover does nothing. Sportarr reads no other UpdateMechanism value.
    // See UpdateMechanisms.ScriptPathFor.
    public string UpdateMechanism { get; set; } = "";
    public string UpdateScriptPath { get; set; } = "";

    // Automatic updates keep this state, so that each new version is tried once.
    public string AutoUpdateLastVersion { get; set; } = "";
    public DateTime AutoUpdateLastAttemptUtc { get; set; } = DateTime.MinValue;
    public bool AutoUpdateLastSucceeded { get; set; } = false;

    // UI
    public string FirstDayOfWeek { get; set; } = "Sunday";
    public string CalendarWeekColumnHeader { get; set; } = "ddd M/D";
    public string ShortDateFormat { get; set; } = "MMM D YYYY";
    public string LongDateFormat { get; set; } = "dddd, MMMM D YYYY";
    public string TimeFormat { get; set; } = "h:mm A";
    public bool ShowRelativeDates { get; set; } = true;
    public string Theme { get; set; } = "Auto";
    public bool EnableColorImpairedMode { get; set; } = false;
    public string UILanguage { get; set; } = "en";
    public string EventViewMode { get; set; } = "auto";
    public bool ShowUnknownLeagueItems { get; set; } = false;
    public bool ShowEventPath { get; set; } = false;
    public string TimeZone { get; set; } = ""; // Empty = use system timezone, otherwise IANA timezone ID (e.g., "America/New_York")

    // Longest delay the frontend backs off to when requests keep failing. The
    // settings response is rebuilt from this file, so a value kept only in the
    // database copy came back as the default on the next reload.
    public int QueryBackoffCapMs { get; set; } = 120000;

    // Media Management
    public bool RenameEvents { get; set; } = false;
    public bool ReplaceIllegalCharacters { get; set; } = true;
    public bool EnableMultiPartEpisodes { get; set; } = true; // Detect and name multi-part episodes (Early Prelims, Prelims, Main Card) for Fighting sports
    // Fighting sports: accept a release that names any of the monitored parts instead of requiring an exact part match.
    public bool AcceptAnyMonitoredPart { get; set; } = false;
    public string SeriesFolderFormat { get; set; } = "{Series}";
    public string SeasonFolderFormat { get; set; } = "Season {Season}";
    public bool CreateEventFolders { get; set; } = true;
    public bool DeleteEmptyFolders { get; set; } = false;
    public bool SkipFreeSpaceCheck { get; set; } = false;
    public int MinimumFreeSpace { get; set; } = 100;
    // 0 = disabled. Rejects a candidate import whose probed video duration
    // is under this many minutes - catches sample/trailer clips a download
    // client's post-processing left behind (e.g. an un-extracted archive's
    // preview file that otherwise name-matches an event well enough to import).
    public int MinimumImportDurationMinutes { get; set; } = 0;
    public bool UseHardlinks { get; set; } = true;
    public bool ImportExtraFiles { get; set; } = false;
    public string ExtraFileExtensions { get; set; } = "srt,nfo";
    public string ChangeFileDate { get; set; } = "None";
    public string RecycleBin { get; set; } = "";
    public int RecycleBinCleanup { get; set; } = 7;

    /// <summary>
    /// Extra folders outside the library roots that the file watcher
    /// monitors for droppable video files (e.g. an external DVR's recording
    /// folder). Matched files auto-import into the library at the same
    /// confidence floor the library rescan uses; everything else lands in
    /// manual import review. Empty = feature off.
    /// </summary>
    public List<string> WatchFolders { get; set; } = new();

    public bool SetPermissions { get; set; } = false;
    public string ChmodFolder { get; set; } = "755";
    public string ChownGroup { get; set; } = "";

    // Download Client Settings
    public string DownloadClientWorkingFolders { get; set; } = "_UNPACK_,_FAILED_";
    public bool EnableCompletedDownloadHandling { get; set; } = true;
    // Note: RemoveCompletedDownloads and RemoveFailedDownloads are now per-client settings
    // See DownloadClient.RemoveCompletedDownloads and DownloadClient.RemoveFailedDownloads
    public int CheckForFinishedDownloadInterval { get; set; } = 1; // minutes
    public bool RedownloadFailedDownloads { get; set; } = true;
    public bool RedownloadFailedFromInteractiveSearch { get; set; } = true;

    // Search Settings
    public int SearchCacheDuration { get; set; } = 300; // seconds (5 min) - cache raw indexer results (prevents duplicate API calls for multi-part events, same-year searches, and different sessions at same location)

    // Indexer Settings
    public int IndexerRetention { get; set; } = 0; // days - releases older than this won't be grabbed (0 = disabled)

    /// <summary>
    /// Grace period in days before the disk scanner hard-deletes an EventFile
    /// row whose path has been continuously missing. Protects restore-to-new-
    /// server flows, transient NAS unmounts, and similar scenarios. Default 30
    /// days. Set to 0 to never auto-delete (user prunes manually).
    /// </summary>
    public int EventFileMissingDeleteAfterDays { get; set; } = 30;
    public bool PreferIndexerFlags { get; set; } = true; // prefer releases with special indexer flags (Freeleech, Scene, etc.)

    /// <summary>
    /// Minutes between full disk scan passes (DiskScanService). Default 720
    /// (twice a day). The file watcher reports changes as they happen; this
    /// walk is the safety net behind it, and at an hourly default it kept
    /// library drives awake around the clock. Lower it on network storage
    /// (NFS/SMB) where change events from other machines never arrive. A
    /// manual scan can still be triggered on demand regardless.
    /// </summary>
    public int DiskScanIntervalMinutes { get; set; } = 720;

    /// <summary>
    /// One-time settings upgrades already applied to this config file. Kept
    /// at zero by the initializer on purpose: XmlSerializer only overwrites
    /// properties the file contains, so a config written before this field
    /// existed reads back as level zero and receives the upgrades once. A
    /// value the user changes after an upgrade is theirs and stays.
    /// </summary>
    public int SettingsUpgradeLevel { get; set; }

    /// <summary>
    /// RETIRED: event retention moved to League.RetentionDays (per-league).
    /// These two stay only so the retention service can read an existing
    /// install's old global opt-in once and seed it onto every league, after
    /// which EnableEventRetention is flipped false and never consulted again.
    /// Do not surface in settings UI or wire models.
    /// </summary>
    public bool EnableEventRetention { get; set; } = false;
    public int EventRetentionDays { get; set; } = 30;

    // Queue Threshold Settings
    // Pause searching when download queue exceeds threshold to prevent overloading
    public int MaxDownloadQueueSize { get; set; } = -1; // -1 = no limit, otherwise pause when queue exceeds this

    /// <summary>
    /// Seconds between EnhancedDownloadMonitorService polls of every
    /// configured download client. Default 30. A user hitting a debrid
    /// service or download client with tight API rate limits can widen this
    /// to back off.
    /// </summary>
    public int DownloadMonitorPollSeconds { get; set; } = 30;
    // OBSOLETE: never wired to a service. The "automatic search cycle" cadence is
    // now BacklogSearchIntervalMinutes (hardcoded default 6h). Field retained so
    // existing config.xml files don't blow up on deserialization; do not read.
    [Obsolete("Use BacklogSearchIntervalMinutes. Field exists only for backwards compatibility.")]
    public int SearchSleepDuration { get; set; } = 900; // seconds between search cycles (default 15 minutes)

    // RSS Sync Settings.
    // RSS Sync pulls the latest releases from indexer RSS feeds and matches against monitored events locally.
    // This is MUCH more efficient than searching per-event:
    // - Old approach: N queries per sync (one per monitored event) = thousands of queries/day
    // - New approach: M queries per sync (one per RSS-enabled indexer) = 24-100 queries/day
    public int RssSyncInterval { get; set; } = 15; // minutes between RSS sync cycles (default 15, min 10, max 120)
    public int MaxRssReleasesPerIndexer { get; set; } = 500; // max releases to fetch per indexer RSS feed (increased from 100 to avoid missing releases)
    public int RssReleaseAgeLimit { get; set; } = 14; // days - only consider releases posted within this window (sports releases are time-sensitive)

    /// <summary>
    /// HTTP request timeout (seconds) for the shared IndexerClient used by
    /// every configured indexer. Default 30. A private tracker behind
    /// Cloudflare/FlareSolverr or a slow Usenet indexer needing longer than
    /// 30s otherwise has every search fail with no way to configure around
    /// it. Read fresh on every IndexerClient creation (HttpClientFactory
    /// rotates handlers periodically), so a change here is picked up without
    /// an app restart, just not necessarily on the very next request.
    /// </summary>
    public int IndexerHttpTimeoutSeconds { get; set; } = 30;

    // IPTV / EPG auto-refresh (IptvEpgRefreshService). Playlists rot as
    // providers rotate channels and guide data ages out fast, so both are
    // refreshed on their own cadence. 0 disables the respective refresh.
    public int IptvPlaylistRefreshHours { get; set; } = 168; // weekly

    /// <summary>
    /// IPs or CIDR ranges the stream guard treats as trusted, for LAN devices
    /// like an HDHomeRun tuner ("192.168.68.143" or "192.168.68.0/24",
    /// comma-separated). Empty keeps the guard fully closed: it refuses every
    /// private, loopback and link-local target. A trusted range is also
    /// reachable through the anonymous stream proxy, so list only devices,
    /// never whole networks with sensitive services on them.
    /// </summary>
    public string IptvTrustedNetworks { get; set; } = "";
    public int EpgRefreshHours { get; set; } = 48; // every 2 days
    public int EpgMaxDownloadSizeMb { get; set; } = DefaultEpgMaxDownloadSizeMb;

    // Backlog Search Settings — scheduled missing/cutoff-unmet search.
    // RSS only catches recent releases. The backlog service walks past-aired monitored
    // events that are missing (or below cutoff) and runs targeted indexer searches for
    // them. Honors League.SearchForMissingEvents and League.SearchForCutoffUnmetEvents.
    public int BacklogSearchIntervalMinutes { get; set; } = 360; // 6 hours between backlog passes
    public int BacklogSearchMaxConcurrent { get; set; } = 3; // SemaphoreSlim cap so backlog doesn't hammer indexers
    public int BacklogSearchMaxAgeDays { get; set; } = 365; // skip events older than this on backlog pass (1y by default; 0 = no cap)
    public bool BacklogSearchEnabled { get; set; } = true;

    /// <summary>
    /// How long after an event's scheduled start the backlog waits before it
    /// counts as missing.
    ///
    /// The backlog used to treat an event as searchable the instant its start
    /// time passed, while it was still being played, and could grab a partial
    /// or otherwise premature release. Four hours clears almost every sport,
    /// including the long ones. Zero restores the old behaviour.
    /// </summary>
    public int BacklogSearchGraceMinutes { get; set; } = 240;

    // Indexer minimum age.
    // Wait this many minutes after a release was posted to the indexer before
    // grabbing it. Useful in slow Usenet groups where posts can be partial or
    // get pulled shortly after upload, and on torrent indexers where letting
    // a few seeders attach first improves grab reliability.
    public int IndexerMinimumAgeMinutes { get; set; } = 0;

    // Auto-search retry backoff schedule (minutes), one entry per retry attempt.
    // Default is an exponential pattern. Comma-separated string for easy editing.
    public string AutoSearchRetryBackoffMinutes { get; set; } = "30,60,120,240,480"; // 30m, 1h, 2h, 4h, 8h

    // DVR Settings
    public int DvrDefaultProfileId { get; set; } = 1; // Default quality profile ID (1 = Copy/No Transcoding) - DEPRECATED, use encoding settings below
    public string DvrRecordingPath { get; set; } = ""; // Root path for DVR recordings (empty = use root folder)
    public string DvrFileNamingPattern { get; set; } = "{Title} - {Date}"; // File naming pattern
    public int DvrPrePaddingMinutes { get; set; } = 5; // Minutes to start recording before scheduled event
    public int DvrPostPaddingMinutes { get; set; } = 30; // Minutes to continue recording after scheduled end
    public int DvrMaxConcurrentRecordings { get; set; } = 0; // Maximum concurrent recordings (0 = unlimited)
    public int DvrSimultaneousChannels { get; set; } = 1; // Channels to record each event from at once (1 = preferred only; more = redundancy against a provider dropping mid-event)
    public bool DvrDeleteAfterImport { get; set; } = false; // Delete recordings after successful import
    public int DvrRecordingRetentionDays { get; set; } = 0; // Days to keep recordings (0 = never delete)
    public int DvrKeepLastRecordingsPerLeague { get; set; } = 0; // Keep only the newest N finished recordings per league, prune older ones (0 = unlimited)
    public int DvrHardwareAcceleration { get; set; } = 99; // HardwareAcceleration enum (99 = Auto)
    public string DvrFfmpegPath { get; set; } = ""; // Custom FFmpeg path (empty = use system PATH)
    public string DvrPostRecordingCommand { get; set; } = ""; // Executable/script run after each completed recording (empty = disabled); recording details passed via SPORTARR_* env vars
    public bool DvrEnableReconnect { get; set; } = true; // Enable stream reconnection on failures
    public int DvrMaxReconnectAttempts { get; set; } = 5; // Maximum reconnection attempts
    public int DvrReconnectDelaySeconds { get; set; } = 5; // Delay between reconnection attempts
    public int DvrReadTimeoutSeconds { get; set; } = 0; // Seconds ffmpeg waits for stream data before giving up. 0 (the default) sets no ffmpeg-level timeout, the DVR watchdog's two-minute rule alone applies, which is the long-standing behavior
    public bool DvrLoopDetectionEnabled { get; set; } = true; // Fail over when a live stream keeps replaying the same clip
    public int StalledDownloadTimeoutMinutes { get; set; } = 60; // Fail, blocklist, and re-search torrents with no progress for this long (0 = never)
    public string DownloadPropersAndRepacks { get; set; } = "preferAndUpgrade"; // preferAndUpgrade | doNotUpgrade | doNotPrefer
    public bool DvrOvertimeGuardEnabled { get; set; } = true; // Keep recording past the scheduled end while livescore says the event is still in progress
    public int DvrOvertimeMaxExtensionMinutes { get; set; } = 120; // Ceiling on total overtime extension per recording (0 = disabled)
    public bool DvrEarlyFinishGuardEnabled { get; set; } = false;
    public int DvrEarlyFinishBufferMinutes { get; set; } = 5;
    public bool DvrMotorsportSeriesTimingEnabled { get; set; } = true; // Let both guards read motorsport live status from series timing sources (ESPN for F1 and IndyCar)
    public bool DvrReresolveChannelsEnabled { get; set; } = true; // Move a scheduled recording to a better channel when new EPG data arrives
    public int DvrReresolveLockMinutes { get; set; } = 45; // Stop changing the channel this many minutes before the recording starts
    public int DvrReresolveMinImprovement { get; set; } = 10; // Confidence points a rival channel must beat the current one by
    public bool DvrRefreshChannelsBeforeRecordings { get; set; } = true; // Sync playlists and the guide shortly before a live recording, then re-resolve its channel
    public bool DvrReplaceRecordingsWithIndexerReleases { get; set; } = false; // Source precedence: an indexer release replaces an IPTV recording whatever its quality

    /// <summary>
    /// What happens when a recording finishes for a part that already has a
    /// downloaded file. "Ask" (default) opens a choice. "KeepBetter" keeps
    /// the better file under the quality profile. A tie keeps the
    /// downloaded file.
    /// </summary>
    public string DvrIndexerConflictPolicy { get; set; } = "Ask";

    /// <summary>
    /// What happens when scheduling a new recording would push an
    /// IPTV source past its MaxStreams cap or push the global
    /// DvrMaxConcurrentRecordings cap. One of: "Refuse", "Queue",
    /// "Preempt". Default Refuse - safest behavior; the user gets
    /// an explicit error and can resolve the conflict manually.
    /// Queue keeps the row in Scheduled state past its start time
    /// until a slot opens. Preempt cancels the lowest-priority
    /// active recording to make room (never preempts a recording
    /// of higher or equal priority).
    /// </summary>
    public string DvrConflictPolicy { get; set; } = "Refuse";

    /// <summary>
    /// How many hours before an event's start the unrecorded-event
    /// warning looks. Saved values are clamped to 1-72.
    /// </summary>
    public int DvrUnrecordedWarningHours { get; set; } = 6;

    // DVR Catchup Settings
    //
    // Catchup downloads pull the already-aired recording window from the
    // provider's timeshift archive after the event finishes, instead of
    // capturing the stream live. No start/end guessing, survives app
    // downtime, retryable while the archive retains the window. Method
    // ported from timeshifter by scottrobertson
    // (github.com/scottrobertson/timeshifter).

    /// <summary>
    /// When true (default), events whose resolved channel has a catchup
    /// archive (Xtream tv_archive) are downloaded from the archive after
    /// they finish airing instead of being recorded live. Channels
    /// without an archive always fall back to live recording.
    /// </summary>
    public bool DvrUseCatchupWhenAvailable { get; set; } = true;

    /// <summary>
    /// Extra minutes to wait after an event's window closes before
    /// downloading it from the archive. Providers can lag in making the
    /// most recent footage available; a grace period avoids pulling a
    /// truncated tail and having to re-download.
    /// </summary>
    public int DvrCatchupReadyGraceMinutes { get; set; } = 15;

    /// <summary>
    /// Timeshift URL style for catchup downloads. "auto" (default) tries
    /// the path style (/timeshift/user/pass/duration/start/streamId.ts,
    /// which most Xtream panels expect), falls back to the "php" style
    /// (streaming/timeshift.php query parameters) on failure, and
    /// remembers per provider which one worked. "path" / "php" force a
    /// single style for unusual panels.
    /// </summary>
    public string DvrCatchupTimeshiftMode { get; set; } = "auto";

    /// <summary>
    /// How many hours back the catchup auto-scheduler looks for finished
    /// monitored events that never got a recording (missed because the
    /// app was down, the event was added late, or it pre-dates catchup).
    /// Bounded by each channel's own archive retention.
    /// </summary>
    public int DvrCatchupBackfillHours { get; set; } = 48;

    // Development Settings (hidden - only serialized to XML when set)
    public string CustomMetadataApiUrl { get; set; } = ""; // Custom metadata API URL for development/testing (empty = use default sportarr.net)

    /// <summary>
    /// Only serialize CustomMetadataApiUrl to XML if it has a value (keeps config.xml clean)
    /// </summary>
    public bool ShouldSerializeCustomMetadataApiUrl() => !string.IsNullOrEmpty(CustomMetadataApiUrl);

    // DVR Encoding Settings (direct settings instead of profile-based)
    public string DvrVideoCodec { get; set; } = "copy"; // Video codec (copy, h264, hevc, av1, etc.)
    public string DvrAudioCodec { get; set; } = "copy"; // Audio codec (copy, aac, ac3, eac3)
    public string DvrAudioChannels { get; set; } = "original"; // Audio channels (original, stereo, 5.1)
    public int DvrAudioBitrate { get; set; } = 192; // Audio bitrate in kbps (0 = auto)
    public int DvrVideoBitrate { get; set; } = 0; // Video bitrate in kbps (0 = auto/VBR, only used when not copy)
    public string DvrContainer { get; set; } = "mp4"; // Output container format (mp4, mkv, ts)

    // Performance Settings (advanced tuning)
    // These values have sensible defaults but can be adjusted for specific environments

    /// <summary>
    /// Maximum concurrent event searches (prevents overwhelming indexers)
    /// </summary>
    public int MaxConcurrentEventSearches { get; set; } = 3;

    /// <summary>
    /// Delay in milliseconds between starting event searches
    /// </summary>
    public int EventSearchDelayMs { get; set; } = 3000;

    /// <summary>
    /// Maximum concurrent indexer queries per search
    /// </summary>
    public int MaxConcurrentIndexerQueries { get; set; } = 5;

    /// <summary>
    /// Default runtime in minutes for sports events (used for size estimation)
    /// </summary>
    public int DefaultSportsRuntimeMinutes { get; set; } = 180;

    /// <summary>
    /// Size comparison chunk in MB for quality matching
    /// </summary>
    public double SizeComparisonChunkMB { get; set; } = 200.0;

    /// <summary>
    /// Minimum match score for auto-grabbing releases (0-100)
    /// </summary>
    public int AutoGrabMinMatchScore { get; set; } = 50;

    /// <summary>
    /// Minimum match confidence for release matching (0-100)
    /// </summary>
    public int MinimumMatchConfidence { get; set; } = 60;

    /// <summary>
    /// Download client cache sliding expiration in minutes
    /// </summary>
    public int DownloadClientCacheSlidingExpirationMinutes { get; set; } = 30;

    /// <summary>
    /// Download client cache absolute expiration in hours
    /// </summary>
    public int DownloadClientCacheAbsoluteExpirationHours { get; set; } = 2;

    /// <summary>
    /// Default HTTP client timeout in seconds
    /// </summary>
    public int HttpClientTimeoutSeconds { get; set; } = 100;
}

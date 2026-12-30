using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Ldap;
using Sportarr.Api.Services.SingleSignOn;
using Sportarr.Api.Validators;
using System.Text.Json;

namespace Sportarr.Api.Endpoints;

public static class SettingsEndpoints
{
    // Returned in place of stored secrets on GET so the real value never leaves the server.
    // On PUT, a field still equal to this sentinel means "leave the stored secret unchanged".
    internal const string MaskedSecret = "••••••••";

    private static readonly SemaphoreSlim SettingsSaveLock = new(1, 1);

    internal enum ExternalSaveReach
    {
        Reaches,
        UnlistedPeer,
        NoSignInHeader
    }

    /// <summary>
    /// Tells whether this request could still reach Sportarr after External
    /// authentication with the given Trusted proxies takes effect.
    /// A script with the API key keeps access. A browser does not, because
    /// it reads the key from the page, and the page needs the sign-in header.
    /// A browser sends Origin on every write, so Origin marks a browser.
    /// </summary>
    internal static async Task<ExternalSaveReach> ReachAfterExternalSaveAsync(HttpContext context, string trustedProxies, ConfigService configService)
    {
        var request = context.Request;
        if (!request.Headers.ContainsKey("Origin"))
        {
            // The same places the API key handler reads: query, header, Bearer.
            string? key = request.Query[Sportarr.Api.Constants.AuthenticationConstants.ApiKeyQueryParam].ToString();
            if (string.IsNullOrEmpty(key))
                key = request.Headers[Sportarr.Api.Constants.AuthenticationConstants.ApiKeyHeader].ToString();
            var authorization = request.Headers.Authorization.ToString();
            if (string.IsNullOrEmpty(key) && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                key = authorization["Bearer ".Length..].Trim();

            if (await configService.ValidateApiKeyAsync(key))
                return ExternalSaveReach.Reaches;
        }

        if (!Sportarr.Api.Middleware.ConnectionPeer.IsTrustedProxy(context, trustedProxies))
            return ExternalSaveReach.UnlistedPeer;

        return string.IsNullOrEmpty(Sportarr.Api.Middleware.DynamicAuthenticationMiddleware.ReadProxyUserHeader(context))
            ? ExternalSaveReach.NoSignInHeader
            : ExternalSaveReach.Reaches;
    }

    /// <summary>
    /// The single sign-on values for the settings page. The secret is
    /// masked. Only the accounts of the provider in use are shown, because
    /// an account of another provider cannot sign in.
    /// </summary>
    private static SsoSettingsBlock SsoBlockFor(Config config)
    {
        var providerKey = SsoProviderSettings.FromConfig(config).ProviderKey;
        return new SsoSettingsBlock
        {
            ProviderType = config.SsoProviderType,
            ProviderName = config.SsoProviderName,
            Issuer = config.SsoIssuer,
            AuthorizeUrl = config.SsoAuthorizeUrl,
            TokenUrl = config.SsoTokenUrl,
            UserInfoUrl = config.SsoUserInfoUrl,
            IdField = config.SsoIdField,
            Scopes = config.SsoScopes,
            ClientId = config.SsoClientId,
            ClientSecret = string.IsNullOrEmpty(config.SsoClientSecret) ? "" : MaskedSecret,
            AppUrl = config.SsoAppUrl,
            AllowPassword = SsoSettingsSave.DefaultAllowPassword(config),
            Accounts = config.SsoAccounts.Where(account => account.ProviderKey == providerKey).ToList(),
            PasswordSet = SsoSettingsSave.PasswordInUse(config),
        };
    }

    /// <summary>
    /// The LDAP values for the settings page. The bind password is masked.
    /// Only the accounts of the directory in use are shown, because an
    /// account of another directory cannot sign in.
    /// </summary>
    private static LdapSettingsBlock LdapBlockFor(Config config)
    {
        var directoryKey = LdapSettings.FromConfig(config).DirectoryKey;
        return new LdapSettingsBlock
        {
            Host = config.LdapHost,
            Port = config.LdapPort,
            Encryption = config.LdapEncryption,
            BindDn = config.LdapBindDn,
            BindPassword = string.IsNullOrEmpty(config.LdapBindPassword) ? "" : MaskedSecret,
            BaseDn = config.LdapBaseDn,
            UserFilter = config.LdapUserFilter,
            IdAttribute = config.LdapIdAttribute,
            // While LDAP is the method the block shows the stored choice.
            // Before that it is on when a password is stored, as the single
            // sign-on read shows it.
            AllowPassword = SecondWayIn.IsLdap(config.AuthenticationMethod)
                ? config.LdapAllowPassword
                : SecondWayIn.DefaultAllowPassword(config),
            Accounts = (config.LdapAccounts ?? []).Where(account => account.ProviderKey == directoryKey).ToList(),
            PasswordSet = SecondWayIn.PasswordInUse(config),
        };
    }

    public static IEndpointRouteBuilder MapSettingsEndpoints(this IEndpointRouteBuilder app)
    {
app.MapGet("/api/config", async (ConfigService configService) =>
{
    var config = await configService.GetConfigAsync();
    return Results.Ok(new { enableMultiPartEpisodes = config.EnableMultiPartEpisodes });
});

// API: Settings Management (using config.xml)
app.MapGet("/api/settings", async (ConfigService configService, SportarrDbContext db, IUpdateMethodSource updateMethods, ILogger<Program> logger) =>
{
    var config = await configService.GetConfigAsync();
    var updateMethod = updateMethods.Describe(config);
    var dbMediaSettings = await db.MediaManagementSettings.FirstOrDefaultAsync();

    // Debug logging to diagnose folder settings load issue
    if (dbMediaSettings != null)
    {
        // Diagnostic snapshot of the four folder booleans on every read.
        // The frontend polls /api/settings on a cadence, so emitting this
        // at Info dumps four lines per poll into production logs forever.
        // Keep it as Debug so it's available when chasing a folder-config
        // mismatch but never runs at the default Info level.
        logger.LogDebug("[CONFIG] GET /api/settings - Database folder settings: CreateLeagueFolders={League}, CreateSeasonFolders={Season}, CreateEventFolders={Event}, ReorganizeFolders={Reorg}",
            dbMediaSettings.CreateLeagueFolders,
            dbMediaSettings.CreateSeasonFolders,
            dbMediaSettings.CreateEventFolders,
            dbMediaSettings.ReorganizeFolders);
    }
    else
    {
        logger.LogWarning("[CONFIG] GET /api/settings - No MediaManagementSettings row found in database, using defaults");
    }

    var jsonOptions = new System.Text.Json.JsonSerializerOptions
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
    };

    // Build MediaManagementSettings JSON with debug logging
    var mediaSettingsObj = new MediaManagementSettings
    {
        RenameEvents = config.RenameEvents,
        ReplaceIllegalCharacters = config.ReplaceIllegalCharacters,
        DownloadPropersAndRepacks = config.DownloadPropersAndRepacks,
        EnableMultiPartEpisodes = config.EnableMultiPartEpisodes,
        AcceptAnyMonitoredPart = config.AcceptAnyMonitoredPart,
        StandardFileFormat = dbMediaSettings?.StandardFileFormat ?? "{Series} - {Season}{Episode}{Part} - {Event Title} - {Quality Full}",
        // Granular folder format settings
        LeagueFolderFormat = dbMediaSettings?.LeagueFolderFormat ?? "{Series}",
        SeasonFolderFormat = dbMediaSettings?.SeasonFolderFormat ?? "Season {Season}",
        EventFolderFormat = dbMediaSettings?.EventFolderFormat ?? "{Event Title} ({Year}-{Month}-{Day}) E{Episode}",
        RenameFiles = dbMediaSettings?.RenameFiles ?? true,
        // Granular folder creation settings
        CreateLeagueFolders = dbMediaSettings?.CreateLeagueFolders ?? true,
        CreateSeasonFolders = dbMediaSettings?.CreateSeasonFolders ?? true,
        CreateEventTypeFolders = dbMediaSettings?.CreateEventTypeFolders ?? false,
        CreateEventFolders = dbMediaSettings?.CreateEventFolders ?? false,
        ReorganizeFolders = dbMediaSettings?.ReorganizeFolders ?? false,
        CopyFiles = dbMediaSettings?.CopyFiles ?? false,
        // Note: RemoveCompletedDownloads is now a per-client setting in Download Client options
        DeleteEmptyFolders = dbMediaSettings?.DeleteEmptyFolders ?? false,
        UnmonitorDeletedEvents = dbMediaSettings?.UnmonitorDeletedEvents ?? false,
        SkipFreeSpaceCheck = config.SkipFreeSpaceCheck,
        MinimumFreeSpace = config.MinimumFreeSpace,
        MinimumImportDurationMinutes = config.MinimumImportDurationMinutes,
        UseHardlinks = config.UseHardlinks,
        ImportExtraFiles = config.ImportExtraFiles,
        ExtraFileExtensions = config.ExtraFileExtensions,
        DownloadClientWorkingFolders = config.DownloadClientWorkingFolders,
        EventFileMissingDeleteAfterDays = config.EventFileMissingDeleteAfterDays,
        // UserRejectedExtensions is paired with the FailDownloads
        // policy on indexers — surfaced under Importing in the UI.
        UserRejectedExtensions = dbMediaSettings?.UserRejectedExtensions,
        ChangeFileDate = config.ChangeFileDate,
        RecycleBin = config.RecycleBin,
        RecycleBinCleanup = config.RecycleBinCleanup,
        SetPermissions = config.SetPermissions,
        ChmodFolder = config.ChmodFolder,
        ChownGroup = config.ChownGroup,
        WatchFolders = config.WatchFolders ?? new List<string>(),
        // Preserve timestamps from database
        Created = dbMediaSettings?.Created ?? DateTime.UtcNow,
        LastModified = dbMediaSettings?.LastModified
    };
    var mediaSettingsJson = System.Text.Json.JsonSerializer.Serialize(mediaSettingsObj, jsonOptions);
    // Full JSON dump on every read. Useful when reproducing a settings-render
    // mismatch between backend and frontend, but the frontend polls this
    // endpoint so leaving it at Info pumps a multi-KB payload into logs on
    // every poll. Keep at Debug.
    logger.LogDebug("[CONFIG] GET /api/settings - MediaManagementSettings JSON: {Json}", mediaSettingsJson);

    // Convert Config to AppSettings format for frontend compatibility
    var settings = new AppSettings
    {
        HostSettings = System.Text.Json.JsonSerializer.Serialize(new HostSettings
        {
            BindAddress = config.BindAddress,
            Port = config.Port,
            UrlBase = config.UrlBase,
            InstanceName = config.InstanceName,
            EnableSsl = config.EnableSsl,
            SslPort = config.SslPort,
            SslCertPath = config.SslCertPath,
            // Never echo the stored SSL cert password; emit a sentinel if one is set.
            SslCertPassword = string.IsNullOrEmpty(config.SslCertPassword) ? "" : MaskedSecret
        }, jsonOptions),

        SecuritySettings = System.Text.Json.JsonSerializer.Serialize(new SecuritySettings
        {
            AuthenticationMethod = config.AuthenticationMethod.ToLower(),
            AuthenticationRequired = config.AuthenticationRequired.ToLower(),
            Username = config.Username,
            Password = "",
            ApiKey = config.ApiKey,
            CertificateValidation = config.CertificateValidation.ToLower(),
            TrustedProxies = config.TrustedProxies ?? "",
            LegacyProxyTrust = config.ExternalAuthLegacyProxyTrust,
            Sso = SsoBlockFor(config),
            SsoAllowPassword = config.SsoAllowPassword,
            Ldap = LdapBlockFor(config),
            LdapAllowPassword = config.LdapAllowPassword,
            // Never echo the stored hash/salt/iterations to the browser.
            // Echoing them back caused a round-trip bug where the frontend
            // would re-submit the old hash on every save, and the PUT
            // handler would overwrite the freshly-hashed new password with
            // the stale value, silently keeping the old password active.
            PasswordHash = "",
            PasswordSalt = "",
            PasswordIterations = 0
        }, jsonOptions),

        ProxySettings = System.Text.Json.JsonSerializer.Serialize(new ProxySettings
        {
            UseProxy = config.UseProxy,
            ProxyType = config.ProxyType.ToLower(),
            ProxyHostname = config.ProxyHostname,
            ProxyPort = config.ProxyPort,
            ProxyUsername = config.ProxyUsername,
            // Never echo the stored proxy password; emit a sentinel if one is set.
            ProxyPassword = string.IsNullOrEmpty(config.ProxyPassword) ? "" : MaskedSecret,
            ProxyBypassFilter = config.ProxyBypassFilter,
            ProxyBypassLocalAddresses = config.ProxyBypassLocalAddresses
        }, jsonOptions),

        LoggingSettings = System.Text.Json.JsonSerializer.Serialize(new LoggingSettings
        {
            LogLevel = config.LogLevel.ToLower()
        }, jsonOptions),

        AnalyticsSettings = System.Text.Json.JsonSerializer.Serialize(new AnalyticsSettings
        {
            SendAnonymousUsageData = config.SendAnonymousUsageData
        }, jsonOptions),

        BackupSettings = System.Text.Json.JsonSerializer.Serialize(new BackupSettings
        {
            BackupFolder = config.BackupFolder,
            BackupInterval = config.BackupInterval,
            BackupRetention = config.BackupRetention
        }, jsonOptions),

        UpdateSettings = System.Text.Json.JsonSerializer.Serialize(new UpdateSettings
        {
            Branch = config.Branch.ToLower(),
            // Only the new tick. The old UpdateAutomatically did nothing.
            AutomaticUpdates = config.AutomaticUpdates,
            // Sportarr finds the method. The page only shows it.
            Mechanism = updateMethod.Mechanism.ToLowerInvariant(),
            AutomaticAvailable = updateMethod.AutomaticAvailable,
            AutomaticUnavailableReason = updateMethod.AutomaticUnavailableReason,
            ScriptPath = updateMethod.ScriptPath
        }, jsonOptions),

        UISettings = System.Text.Json.JsonSerializer.Serialize(new UISettings
        {
            FirstDayOfWeek = config.FirstDayOfWeek.ToLower(),
            CalendarWeekColumnHeader = config.CalendarWeekColumnHeader,
            ShortDateFormat = config.ShortDateFormat,
            LongDateFormat = config.LongDateFormat,
            TimeFormat = config.TimeFormat,
            ShowRelativeDates = config.ShowRelativeDates,
            Theme = config.Theme.ToLower(),
            EnableColorImpairedMode = config.EnableColorImpairedMode,
            UILanguage = config.UILanguage,
            EventViewMode = config.EventViewMode,
            ShowUnknownLeagueItems = config.ShowUnknownLeagueItems,
            ShowEventPath = config.ShowEventPath,
            TimeZone = config.TimeZone,
            QueryBackoffCapMs = config.QueryBackoffCapMs > 0 ? config.QueryBackoffCapMs : 120000
        }, jsonOptions),

        MediaManagementSettings = mediaSettingsJson,

        // Download handling settings (flat properties for frontend compatibility)
        EnableCompletedDownloadHandling = config.EnableCompletedDownloadHandling,
        // Note: RemoveCompletedDownloads and RemoveFailedDownloads are now per-client settings
        CheckForFinishedDownloadInterval = config.CheckForFinishedDownloadInterval,
        RedownloadFailedDownloads = config.RedownloadFailedDownloads,
        RedownloadFailedFromInteractiveSearch = config.RedownloadFailedFromInteractiveSearch,
        StalledDownloadTimeoutMinutes = config.StalledDownloadTimeoutMinutes,

        // Search Queue Management (pause searches at a queue threshold)
        MaxDownloadQueueSize = config.MaxDownloadQueueSize,
        SearchSleepDuration = config.SearchSleepDuration,

        // Indexer Options (advanced settings)
        IndexerRetention = config.IndexerRetention,
        RssSyncInterval = config.RssSyncInterval,
        PreferIndexerFlags = config.PreferIndexerFlags,
        SearchCacheDuration = config.SearchCacheDuration,
        IndexerMinimumAgeMinutes = config.IndexerMinimumAgeMinutes,
        IptvPlaylistRefreshHours = config.IptvPlaylistRefreshHours,
        EpgRefreshHours = config.EpgRefreshHours,
        EpgMaxDownloadSizeMb = Math.Clamp(
            config.EpgMaxDownloadSizeMb,
            Config.MinimumEpgMaxDownloadSizeMb,
            Config.MaximumEpgMaxDownloadSizeMb),
        MaxRssReleasesPerIndexer = config.MaxRssReleasesPerIndexer,
        RssReleaseAgeLimit = config.RssReleaseAgeLimit,

        // Backlog search pass tuning
        BacklogSearchEnabled = config.BacklogSearchEnabled,
        BacklogSearchIntervalMinutes = config.BacklogSearchIntervalMinutes,
        BacklogSearchMaxConcurrent = config.BacklogSearchMaxConcurrent,
        BacklogSearchMaxAgeDays = config.BacklogSearchMaxAgeDays,
        AutoSearchRetryBackoffMinutes = config.AutoSearchRetryBackoffMinutes,

        // Background-service cadence knobs
        DownloadMonitorPollSeconds = config.DownloadMonitorPollSeconds,
        DiskScanIntervalMinutes = config.DiskScanIntervalMinutes,
        IndexerHttpTimeoutSeconds = config.IndexerHttpTimeoutSeconds,

        // Development Settings (hidden)
        DevelopmentSettings = System.Text.Json.JsonSerializer.Serialize(new DevelopmentSettings
        {
            CustomMetadataApiUrl = config.CustomMetadataApiUrl
        }, jsonOptions),

        LastModified = DateTime.UtcNow
    };

    return Results.Ok(settings);
});

// Write only the interface preferences.
//
// The UI settings page used to read the whole settings object, swap its own
// section and put all of it back, so anything another page had saved in the
// meantime was overwritten with the copy read moments earlier. Nothing else
// on the page needs to travel with it.
app.MapPut("/api/settings/ui", async (UISettings uiSettings, ConfigService configService, SportarrDbContext db, ILogger<Program> logger) =>
{
    var jsonOptions = new System.Text.Json.JsonSerializerOptions
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
    };

    var settings = await db.AppSettings.FirstOrDefaultAsync();
    if (settings == null)
    {
        settings = new AppSettings();
        db.AppSettings.Add(settings);
    }

    settings.UISettings = System.Text.Json.JsonSerializer.Serialize(uiSettings, jsonOptions);
    await db.SaveChangesAsync();

    var config = await configService.GetConfigAsync();
    config.FirstDayOfWeek = uiSettings.FirstDayOfWeek;
    config.CalendarWeekColumnHeader = uiSettings.CalendarWeekColumnHeader;
    config.ShortDateFormat = uiSettings.ShortDateFormat;
    config.LongDateFormat = uiSettings.LongDateFormat;
    config.TimeFormat = uiSettings.TimeFormat;
    config.ShowRelativeDates = uiSettings.ShowRelativeDates;
    config.Theme = uiSettings.Theme;
    config.EnableColorImpairedMode = uiSettings.EnableColorImpairedMode;
    config.UILanguage = uiSettings.UILanguage;
    config.EventViewMode = uiSettings.EventViewMode;
    config.ShowUnknownLeagueItems = uiSettings.ShowUnknownLeagueItems;
    config.ShowEventPath = uiSettings.ShowEventPath;
    config.TimeZone = uiSettings.TimeZone;
    config.QueryBackoffCapMs = uiSettings.QueryBackoffCapMs;
    await configService.SaveConfigAsync(config);

    logger.LogInformation("[CONFIG] Interface settings saved");
    return Results.Ok(new { success = true });
}).WithRequestValidation<UISettings>();

app.MapPut("/api/settings", async (AppSettings updatedSettings, ConfigService configService, SimpleAuthService simpleAuthService, SportarrDbContext db, FileFormatManager fileFormatManager, HttpContext httpContext, ILogger<Program> logger) =>
{
    logger.LogInformation("[CONFIG] Settings update requested");
    try
    {

    var jsonOptions = new System.Text.Json.JsonSerializerOptions
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
    };

    // Parse all settings from frontend format. A block that cannot be
    // read fails the whole request before any of it is applied. These
    // parsed straight into their types, so a malformed block threw
    // mid-handler and surfaced as a bare 500 that never said which block
    // was at fault.
    HostSettings? hostSettings;
    SecuritySettings? securitySettings;
    ProxySettings? proxySettings;
    LoggingSettings? loggingSettings;
    AnalyticsSettings? analyticsSettings;
    BackupSettings? backupSettings;
    UpdateSettings? updateSettingsObj;
    UISettings? uiSettings;
    MediaManagementSettings? mediaManagementSettings;
    DevelopmentSettings? developmentSettings;
    var parsingBlock = "hostSettings";
    try
    {
        hostSettings = System.Text.Json.JsonSerializer.Deserialize<HostSettings>(updatedSettings.HostSettings, jsonOptions);
        parsingBlock = "securitySettings";
        securitySettings = System.Text.Json.JsonSerializer.Deserialize<SecuritySettings>(updatedSettings.SecuritySettings, jsonOptions);
        parsingBlock = "proxySettings";
        proxySettings = System.Text.Json.JsonSerializer.Deserialize<ProxySettings>(updatedSettings.ProxySettings, jsonOptions);
        parsingBlock = "loggingSettings";
        loggingSettings = System.Text.Json.JsonSerializer.Deserialize<LoggingSettings>(updatedSettings.LoggingSettings, jsonOptions);
        parsingBlock = "analyticsSettings";
        analyticsSettings = System.Text.Json.JsonSerializer.Deserialize<AnalyticsSettings>(updatedSettings.AnalyticsSettings, jsonOptions);
        parsingBlock = "backupSettings";
        backupSettings = System.Text.Json.JsonSerializer.Deserialize<BackupSettings>(updatedSettings.BackupSettings, jsonOptions);
        parsingBlock = "updateSettings";
        updateSettingsObj = System.Text.Json.JsonSerializer.Deserialize<UpdateSettings>(updatedSettings.UpdateSettings, jsonOptions);
        parsingBlock = "uiSettings";
        uiSettings = System.Text.Json.JsonSerializer.Deserialize<UISettings>(updatedSettings.UISettings, jsonOptions);
        parsingBlock = "mediaManagementSettings";
        mediaManagementSettings = System.Text.Json.JsonSerializer.Deserialize<MediaManagementSettings>(updatedSettings.MediaManagementSettings, jsonOptions);
        parsingBlock = "developmentSettings";
        developmentSettings = !string.IsNullOrEmpty(updatedSettings.DevelopmentSettings)
            ? System.Text.Json.JsonSerializer.Deserialize<DevelopmentSettings>(updatedSettings.DevelopmentSettings, jsonOptions)
            : null;
    }
    catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentNullException)
    {
        return Results.BadRequest(new { error = $"The {parsingBlock} block could not be read: {ex.Message}" });
    }

    // Get previous EnableMultiPartEpisodes value to detect changes
    var config = await configService.GetConfigAsync();
    var previousEnableMultiPart = config.EnableMultiPartEpisodes;

    // CRITICAL: Validate credentials when enabling Forms or Basic authentication
    // This prevents users from locking themselves out
    if (securitySettings != null)
    {
        var authMethod = securitySettings.AuthenticationMethod?.ToLower() ?? "none";
        if (authMethod == "forms" || authMethod == "basic")
        {
            // Check if credentials already exist in config. After a
            // delegated method, the stored password counts only when it
            // was the second way in. Any other stored password is from
            // before, and nothing shows that the person still has it.
            var hasExistingCredentials = SecondWayIn.IsDelegated(config.AuthenticationMethod)
                ? SecondWayIn.PasswordInUse(config)
                : !string.IsNullOrWhiteSpace(config.Username) && !string.IsNullOrWhiteSpace(config.PasswordHash);

            // Check if user is providing new credentials
            var hasNewUsername = !string.IsNullOrWhiteSpace(securitySettings.Username);
            var hasNewPassword = !string.IsNullOrWhiteSpace(securitySettings.Password);

            if (!hasExistingCredentials && !hasNewUsername)
            {
                logger.LogWarning("[CONFIG] Rejected: Cannot enable {AuthMethod} authentication without username", authMethod);
                return Results.BadRequest(new { error = "Username is required when enabling authentication." });
            }

            if (!hasExistingCredentials && !hasNewPassword)
            {
                logger.LogWarning("[CONFIG] Rejected: Cannot enable {AuthMethod} authentication without password", authMethod);
                return Results.BadRequest(new { error = "Password is required when enabling authentication for the first time." });
            }

            if (hasNewPassword && securitySettings.Password!.Length < 6)
            {
                logger.LogWarning("[CONFIG] Rejected: Password too short");
                return Results.BadRequest(new { error = "Password must be at least 6 characters." });
            }
        }
    }

    // External authentication reads sign-in headers only from a trusted
    // proxy. Refuse a list that names no proxy, or the setting would trust
    // nobody and every browser would be locked out.
    if (securitySettings != null)
    {
        var trustedProxies = securitySettings.TrustedProxies?.Trim() ?? config.TrustedProxies ?? "";
        var proxyNetworks = Sportarr.Api.Helpers.SsrfGuard.ParseTrustedProxies(trustedProxies, out var invalidProxies, out var tooWideProxies);
        if (invalidProxies.Count > 0)
        {
            logger.LogWarning("[CONFIG] Rejected: Trusted proxies holds an entry that is not an IP address or CIDR range");
            return Results.BadRequest(new { error = $"Trusted proxies: \"{invalidProxies[0]}\" is not a full IP address or CIDR range." });
        }

        if (tooWideProxies.Count > 0)
        {
            logger.LogWarning("[CONFIG] Rejected: Trusted proxies holds a range that is too wide");
            return Results.BadRequest(new { error = $"Trusted proxies: \"{tooWideProxies[0]}\" is too wide. Use /{Sportarr.Api.Helpers.SsrfGuard.MinimumProxyPrefixIPv4} or longer for IPv4 and /{Sportarr.Api.Helpers.SsrfGuard.MinimumProxyPrefixIPv6} or longer for IPv6." });
        }

        var wasExternal = string.Equals(config.AuthenticationMethod, "external", StringComparison.OrdinalIgnoreCase);
        var savesExternal = string.Equals(securitySettings.AuthenticationMethod ?? config.AuthenticationMethod, "external", StringComparison.OrdinalIgnoreCase);
        // An install that is already External with an empty list may save
        // other settings. The empty list trusts no peer, so the save adds no
        // trust. A health warning asks for the list.
        var keepsEmptyList = wasExternal &&
                             Sportarr.Api.Helpers.SsrfGuard.ParseTrustedProxies(config.TrustedProxies).Count == 0;
        if (savesExternal && proxyNetworks.Count == 0 && !keepsEmptyList)
        {
            logger.LogWarning("[CONFIG] Rejected: Cannot enable external authentication without trusted proxies");
            return Results.BadRequest(new { error = "Trusted proxies is required for External authentication. Enter the address of your reverse proxy." });
        }

        // After this save, a browser gets in only through a listed proxy that
        // sends a sign-in header. Refuse a save that this browser could not
        // make again.
        var changesProxyTrust = savesExternal &&
                                (!wasExternal || !string.Equals(trustedProxies, config.TrustedProxies ?? "", StringComparison.Ordinal));
        var reach = changesProxyTrust
            ? await ReachAfterExternalSaveAsync(httpContext, trustedProxies, configService)
            : ExternalSaveReach.Reaches;
        if (reach != ExternalSaveReach.Reaches)
        {
            logger.LogWarning("[CONFIG] Rejected: Trusted proxies save would lock out the connection that made it ({Reason})", reach);
            return Results.BadRequest(new
            {
                error = reach == ExternalSaveReach.NoSignInHeader
                    ? "Your proxy did not send a sign-in header on this request. Sign in through your proxy, then save again."
                    : "This connection does not come through a trusted proxy. Saving would lock you out. Open Sportarr through your proxy, or add this address."
            });
        }
    }

    // Single sign-on. A change is saved only after a test sign-in with the
    // same values has passed, so a wrong value cannot lock the person out.
    // The rules also run for a save with no security block, because its
    // host block can move the address that single sign-on depends on.
    var (ssoSave, ssoError) = SsoSettingsSave.Check(config, securitySettings, hostSettings, MaskedSecret,
        httpContext.RequestServices.GetService<SsoPendingStore>(),
        httpContext.RequestServices.GetService<SsoRunningAddress>());
    if (ssoError != null)
    {
        logger.LogWarning("[CONFIG] Rejected: {Reason}", ssoError);
        return Results.BadRequest(new { error = ssoError });
    }

    // LDAP follows the same rule as single sign-on. A change is saved only
    // after a test sign-in with the same values has passed. The rules also
    // run for a save with no security block, because a stored value can
    // change by hand.
    var (ldapSave, ldapError) = LdapSettingsSave.Check(config, securitySettings, MaskedSecret,
        httpContext.RequestServices.GetService<LdapTestStore>());
    if (ldapError != null)
    {
        logger.LogWarning("[CONFIG] Rejected: {Reason}", ldapError);
        return Results.BadRequest(new { error = ldapError });
    }

    // Handle password hashing if needed
    // Only call SetCredentialsAsync when BOTH username AND password are provided (user is setting new credentials)
    // If only username is provided (no password), it's just a settings save - credentials are managed via config.xml
    if (securitySettings != null &&
        !string.IsNullOrWhiteSpace(securitySettings.Username) &&
        !string.IsNullOrWhiteSpace(securitySettings.Password))
    {
        logger.LogInformation("[AUTH] Setting new credentials for user: {Username}", securitySettings.Username);
        await simpleAuthService.SetCredentialsAsync(securitySettings.Username, securitySettings.Password);
        logger.LogInformation("[AUTH] Credentials set successfully");
    }
    else if (securitySettings != null &&
             !string.IsNullOrWhiteSpace(securitySettings.Username) &&
             !string.Equals(securitySettings.Username, config.Username, StringComparison.Ordinal) &&
             !string.IsNullOrWhiteSpace(config.PasswordHash))
    {
        // A username change with no new password used to be written straight
        // into the config here, which never reached SimpleAuthService and so
        // left every session issued to the old name signed in. Send it through
        // the same place a password change goes.
        logger.LogInformation("[AUTH] Updating username to: {Username}", securitySettings.Username);
        await simpleAuthService.SetUsernameAsync(securitySettings.Username);
    }

    // Log incoming security settings for debugging
    logger.LogWarning("[CONFIG] *** SETTINGS SAVE REQUESTED ***");
    if (securitySettings != null)
    {
        logger.LogWarning("[CONFIG] Incoming SecuritySettings: AuthMethod={Method}, AuthRequired={Required}, Username={Username}",
            securitySettings.AuthenticationMethod ?? "(null)",
            securitySettings.AuthenticationRequired ?? "(null)",
            securitySettings.Username ?? "(null)");
    }
    else
    {
        logger.LogWarning("[CONFIG] SecuritySettings is NULL after deserialization!");
        logger.LogWarning("[CONFIG] Raw SecuritySettings JSON: {Json}", updatedSettings.SecuritySettings ?? "(null)");
    }

    // Ends every browser session. Another request can remove one of the
    // rows at the same moment, so a failed delete reads the rows again.
    async Task<int> EndAllSessionsAsync()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var sessions = await db.AuthSessions.ToListAsync();
                db.AuthSessions.RemoveRange(sessions);
                await db.SaveChangesAsync();
                return sessions.Count;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 3)
            {
                foreach (var entry in db.ChangeTracker.Entries<AuthSession>().ToList())
                {
                    entry.State = EntityState.Detached;
                }
            }
        }
    }

    if (ssoSave is { EndSessions: true } || ldapSave is { EndSessions: true })
    {
        // A session of an account that leaves the list, of the directory
        // from before, or one from the password that is turned off, must
        // not stay signed in. The sessions end here, before the settings
        // are written. The write of the copy for the gate ends them for
        // good, but a save that fails between the two writes would leave
        // them signed in until the next save or start.
        var ended = await EndAllSessionsAsync();
        logger.LogInformation("[AUTH] Ended {Count} session(s) because the sign-in settings change", ended);
    }

    // Update config.xml with all settings
    await configService.UpdateConfigAsync(config =>
    {
        logger.LogInformation("[CONFIG] Before update: AuthMethod={Method}, AuthRequired={Required}",
            config.AuthenticationMethod, config.AuthenticationRequired);

        if (hostSettings != null)
        {
            config.BindAddress = hostSettings.BindAddress;
            config.Port = hostSettings.Port;
            config.UrlBase = hostSettings.UrlBase;
            config.InstanceName = hostSettings.InstanceName;
            config.EnableSsl = hostSettings.EnableSsl;
            config.SslPort = hostSettings.SslPort;
            config.SslCertPath = hostSettings.SslCertPath;
            // Only update the stored secret when the client sent a real new value; the
            // sentinel means "unchanged" (the GET handler never returns the real value).
            if (hostSettings.SslCertPassword != MaskedSecret)
            {
                config.SslCertPassword = hostSettings.SslCertPassword;
            }
        }

        if (securitySettings != null)
        {
            // Always update these core authentication settings from frontend
            config.AuthenticationMethod = securitySettings.AuthenticationMethod ?? config.AuthenticationMethod;
            config.AuthenticationRequired = securitySettings.AuthenticationRequired ?? config.AuthenticationRequired;
            config.Username = securitySettings.Username ?? config.Username;
            config.CertificateValidation = securitySettings.CertificateValidation ?? config.CertificateValidation;
            if (securitySettings.TrustedProxies != null)
            {
                config.TrustedProxies = securitySettings.TrustedProxies.Trim();
            }

            // The upgrade marker only selects the health warning text. It ends
            // once a list is set, or once External is turned off.
            // LegacyProxyTrust from the client is never read.
            if (!string.Equals(config.AuthenticationMethod, "external", StringComparison.OrdinalIgnoreCase) ||
                Sportarr.Api.Helpers.SsrfGuard.ParseTrustedProxies(config.TrustedProxies).Count > 0)
            {
                config.ExternalAuthLegacyProxyTrust = false;
            }

            ssoSave?.ApplyTo(config);
            ldapSave?.ApplyTo(config);

            // Don't overwrite API key from frontend (it's read-only, managed by regenerate endpoint)

            // Password hash/salt/iterations are managed exclusively by
            // SimpleAuthService.SetCredentialsAsync (called above when the
            // user provides a new plaintext password). Never accept these
            // fields from the frontend payload: doing so previously
            // clobbered the freshly-hashed new password with the stale
            // hash that GET round-tripped to the browser.

            logger.LogInformation("[CONFIG] After update: AuthMethod={Method}, AuthRequired={Required}",
                config.AuthenticationMethod, config.AuthenticationRequired);
        }

        if (proxySettings != null)
        {
            config.UseProxy = proxySettings.UseProxy;
            config.ProxyType = proxySettings.ProxyType;
            config.ProxyHostname = proxySettings.ProxyHostname;
            config.ProxyPort = proxySettings.ProxyPort;
            config.ProxyUsername = proxySettings.ProxyUsername;
            // Sentinel means "unchanged" — only overwrite with a real submitted value.
            if (proxySettings.ProxyPassword != MaskedSecret)
            {
                config.ProxyPassword = proxySettings.ProxyPassword;
            }
            config.ProxyBypassFilter = proxySettings.ProxyBypassFilter;
            config.ProxyBypassLocalAddresses = proxySettings.ProxyBypassLocalAddresses;
        }

        if (loggingSettings != null)
        {
            config.LogLevel = loggingSettings.LogLevel;
        }

        if (analyticsSettings != null)
        {
            config.SendAnonymousUsageData = analyticsSettings.SendAnonymousUsageData;
        }

        if (backupSettings != null)
        {
            config.BackupFolder = backupSettings.BackupFolder;
            config.BackupInterval = backupSettings.BackupInterval;
            config.BackupRetention = backupSettings.BackupRetention;
        }

        if (updateSettingsObj != null)
        {
            config.Branch = updateSettingsObj.Branch;
            // A block without the new field, as from a v4.1.12 page, keeps
            // the stored tick.
            if (updateSettingsObj.AutomaticUpdates is bool automaticUpdates)
                config.AutomaticUpdates = automaticUpdates;
            // The method is not a setting, and only config.xml sets the
            // script. A save ignores both.
        }

        if (uiSettings != null)
        {
            config.FirstDayOfWeek = uiSettings.FirstDayOfWeek;
            config.CalendarWeekColumnHeader = uiSettings.CalendarWeekColumnHeader;
            config.ShortDateFormat = uiSettings.ShortDateFormat;
            config.LongDateFormat = uiSettings.LongDateFormat;
            config.TimeFormat = uiSettings.TimeFormat;
            config.ShowRelativeDates = uiSettings.ShowRelativeDates;
            config.Theme = uiSettings.Theme;
            config.EnableColorImpairedMode = uiSettings.EnableColorImpairedMode;
            config.UILanguage = uiSettings.UILanguage;
            config.EventViewMode = uiSettings.EventViewMode;
            config.ShowUnknownLeagueItems = uiSettings.ShowUnknownLeagueItems;
            config.ShowEventPath = uiSettings.ShowEventPath;
            config.TimeZone = uiSettings.TimeZone;
            config.QueryBackoffCapMs = uiSettings.QueryBackoffCapMs;
        }

        if (mediaManagementSettings != null)
        {
            config.RenameEvents = mediaManagementSettings.RenameEvents;
            config.ReplaceIllegalCharacters = mediaManagementSettings.ReplaceIllegalCharacters;
            config.DownloadPropersAndRepacks = mediaManagementSettings.DownloadPropersAndRepacks switch
            {
                "doNotUpgrade" => "doNotUpgrade",
                "doNotPrefer" => "doNotPrefer",
                _ => "preferAndUpgrade",
            };
            config.EnableMultiPartEpisodes = mediaManagementSettings.EnableMultiPartEpisodes;
            // A block without the new field, as from a cached pre-upgrade page,
            // keeps the stored tick.
            if (mediaManagementSettings.AcceptAnyMonitoredPart is bool acceptAnyMonitoredPart)
                config.AcceptAnyMonitoredPart = acceptAnyMonitoredPart;
            config.CreateEventFolders = mediaManagementSettings.CreateEventFolders;
            config.DeleteEmptyFolders = mediaManagementSettings.DeleteEmptyFolders;
            config.SkipFreeSpaceCheck = mediaManagementSettings.SkipFreeSpaceCheck;
            config.MinimumFreeSpace = (int)mediaManagementSettings.MinimumFreeSpace;
            config.MinimumImportDurationMinutes = Math.Max(0, mediaManagementSettings.MinimumImportDurationMinutes);
            config.UseHardlinks = mediaManagementSettings.UseHardlinks;
            config.ImportExtraFiles = mediaManagementSettings.ImportExtraFiles;
            config.ExtraFileExtensions = mediaManagementSettings.ExtraFileExtensions;
            config.DownloadClientWorkingFolders = string.IsNullOrWhiteSpace(mediaManagementSettings.DownloadClientWorkingFolders)
                ? "_UNPACK_,_FAILED_"
                : mediaManagementSettings.DownloadClientWorkingFolders.Trim();
            config.ChangeFileDate = mediaManagementSettings.ChangeFileDate;
            config.RecycleBin = mediaManagementSettings.RecycleBin;
            config.RecycleBinCleanup = mediaManagementSettings.RecycleBinCleanup;
            config.EventFileMissingDeleteAfterDays = Math.Max(0, mediaManagementSettings.EventFileMissingDeleteAfterDays); // 0 = never auto-delete
            config.SetPermissions = mediaManagementSettings.SetPermissions;
            config.ChmodFolder = mediaManagementSettings.ChmodFolder;
            config.ChownGroup = mediaManagementSettings.ChownGroup;
            // Sanitize: trim, drop blanks, dedupe. Existence isn't validated
            // here - a watch folder on a network mount can legitimately be
            // offline at save time; the watcher logs and skips it per tick.
            config.WatchFolders = (mediaManagementSettings.WatchFolders ?? new List<string>())
                .Select(p => p?.Trim() ?? "")
                .Where(p => p.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // Download handling settings (flat properties from frontend)
        config.EnableCompletedDownloadHandling = updatedSettings.EnableCompletedDownloadHandling;
        // Note: RemoveCompletedDownloads and RemoveFailedDownloads are now per-client settings
        config.CheckForFinishedDownloadInterval = updatedSettings.CheckForFinishedDownloadInterval;
        config.RedownloadFailedDownloads = updatedSettings.RedownloadFailedDownloads;
        config.RedownloadFailedFromInteractiveSearch = updatedSettings.RedownloadFailedFromInteractiveSearch;
        config.StalledDownloadTimeoutMinutes = Math.Clamp(updatedSettings.StalledDownloadTimeoutMinutes, 0, 1440);

        // Search Queue Management (pause searches at a queue threshold)
        config.MaxDownloadQueueSize = updatedSettings.MaxDownloadQueueSize;
        config.SearchSleepDuration = updatedSettings.SearchSleepDuration;

        // Indexer Options (advanced settings)
        config.IndexerRetention = updatedSettings.IndexerRetention;
        config.RssSyncInterval = Math.Max(10, updatedSettings.RssSyncInterval); // Enforce minimum of 10 minutes
        config.PreferIndexerFlags = updatedSettings.PreferIndexerFlags;
        config.SearchCacheDuration = Math.Max(10, updatedSettings.SearchCacheDuration); // Enforce minimum of 10 seconds
        config.IndexerMinimumAgeMinutes = Math.Max(0, updatedSettings.IndexerMinimumAgeMinutes); // Clamp at 0 (no negative delays)
        config.IptvPlaylistRefreshHours = Math.Max(0, updatedSettings.IptvPlaylistRefreshHours); // 0 = disabled
        config.EpgRefreshHours = Math.Max(0, updatedSettings.EpgRefreshHours); // 0 = disabled
        config.EpgMaxDownloadSizeMb = Math.Clamp(
            updatedSettings.EpgMaxDownloadSizeMb,
            Config.MinimumEpgMaxDownloadSizeMb,
            Config.MaximumEpgMaxDownloadSizeMb);
        config.MaxRssReleasesPerIndexer = Math.Max(1, updatedSettings.MaxRssReleasesPerIndexer);
        config.RssReleaseAgeLimit = Math.Max(0, updatedSettings.RssReleaseAgeLimit); // 0 = no age limit

        // Backlog search pass tuning
        config.BacklogSearchEnabled = updatedSettings.BacklogSearchEnabled;
        config.BacklogSearchIntervalMinutes = Math.Max(15, updatedSettings.BacklogSearchIntervalMinutes); // BacklogSearchService clamps the same way
        config.BacklogSearchMaxConcurrent = Math.Max(1, updatedSettings.BacklogSearchMaxConcurrent);
        config.BacklogSearchMaxAgeDays = Math.Max(0, updatedSettings.BacklogSearchMaxAgeDays); // 0 = no cap
        config.AutoSearchRetryBackoffMinutes = string.IsNullOrWhiteSpace(updatedSettings.AutoSearchRetryBackoffMinutes)
            ? "30,60,120,240,480"
            : updatedSettings.AutoSearchRetryBackoffMinutes.Trim();

        // Background-service cadence knobs
        config.DownloadMonitorPollSeconds = Math.Max(5, updatedSettings.DownloadMonitorPollSeconds);
        config.DiskScanIntervalMinutes = Math.Max(5, updatedSettings.DiskScanIntervalMinutes);
        config.IndexerHttpTimeoutSeconds = Math.Max(5, updatedSettings.IndexerHttpTimeoutSeconds);

        // Development Settings (hidden)
        if (developmentSettings != null)
        {
            config.CustomMetadataApiUrl = developmentSettings.CustomMetadataApiUrl ?? "";
            logger.LogInformation("[CONFIG] Development settings updated: CustomMetadataApiUrl={Url}",
                string.IsNullOrEmpty(config.CustomMetadataApiUrl) ? "(default)" : config.CustomMetadataApiUrl);
        }
    });

    // The gate reads the security settings from its copy in the database
    // (AppSettings.SecuritySettings), not from config.xml. This block
    // writes that copy. It runs right after the file write. A later step
    // of the save can fail, and the gate must not go on with the settings
    // from before. With a delegated method on, every save through this
    // route writes the copy, because an earlier save that failed here
    // leaves it behind config.xml. The copy that is replaced names the
    // method the gate works with now, so it decides too when the request
    // holds no security block and no decision.
    var sessionsMustEnd = false;
    var gateSettings = await db.AppSettings.FirstOrDefaultAsync();
    var copyNamesDelegated = SecondWayIn.IsDelegated(SsoGateCopy.Read(gateSettings?.SecuritySettings)?.AuthenticationMethod);
    if (securitySettings != null || ssoSave != null || ldapSave != null || copyNamesDelegated)
    {
        logger.LogInformation("[CONFIG] Syncing SecuritySettings to database for authentication middleware");

        var appSettings = gateSettings;
        if (appSettings == null)
        {
            appSettings = new AppSettings { Id = 1 };
            db.AppSettings.Add(appSettings);
        }

        // Read the config again. It holds the password hash that SimpleAuthService stored.
        var freshConfig = await configService.GetConfigAsync();

        // The startup writes the same copy, so both build it in one place.
        var dbSecuritySettings = SsoGateCopy.FromConfig(freshConfig);

        // The copy that is replaced here is what the gate worked with
        // until now. The comparison with it says whether a way in goes
        // away, and the decision of the save joins it. A save that ended
        // the sessions before the settings were written ends them with
        // this write too, also when the copy from before never held the
        // key of the account that leaves. The new copy then gets the next
        // generation, and this one write ends every session of the
        // generation before. A save that failed at this write left
        // config.xml ahead of the copy. The save that is sent again
        // finds no change in config.xml, but it still finds the old copy
        // here.
        sessionsMustEnd = SsoGateCopy.Stamp(appSettings.SecuritySettings, dbSecuritySettings, freshConfig,
            ssoSave?.EndSessions == true || ldapSave?.EndSessions == true);
        appSettings.SecuritySettings = System.Text.Json.JsonSerializer.Serialize(dbSecuritySettings);
        await db.SaveChangesAsync();

        logger.LogInformation("[CONFIG] SecuritySettings synced to database: AuthMethod={Method}, AuthRequired={Required}",
            dbSecuritySettings.AuthenticationMethod, dbSecuritySettings.AuthenticationRequired);
    }

    if (ssoSave != null)
    {
        // The next sign-in reads the provider's configuration again.
        httpContext.RequestServices.GetService<SsoDiscoveryCache>()?.Reset();
    }

    if (sessionsMustEnd)
    {
        // The sessions are not valid any more. Only their rows are left.
        // A failure here changes nothing for the gate, so it does not
        // fail the save.
        try
        {
            var ended = await EndAllSessionsAsync();
            logger.LogInformation("[AUTH] Removed {Count} session(s) that the new sign-in settings ended", ended);
        }
        catch (Exception ex)
        {
            foreach (var entry in db.ChangeTracker.Entries<AuthSession>().ToList())
            {
                entry.State = EntityState.Detached;
            }

            logger.LogWarning("[AUTH] The rows of the ended sessions could not be removed ({Error}). The sessions are not valid any more.", ex.GetType().Name);
        }
    }

    // Update MediaManagementSettings in database
    if (mediaManagementSettings != null)
    {
        // Debug logging to diagnose folder settings save issue
        logger.LogInformation("[CONFIG] Folder settings from request - CreateLeagueFolders={League}, CreateSeasonFolders={Season}, CreateEventFolders={Event}, ReorganizeFolders={Reorg}",
            mediaManagementSettings.CreateLeagueFolders,
            mediaManagementSettings.CreateSeasonFolders,
            mediaManagementSettings.CreateEventFolders,
            mediaManagementSettings.ReorganizeFolders);

        var dbSettings = await db.MediaManagementSettings.FirstOrDefaultAsync();
        if (dbSettings == null)
        {
            // Create new settings row if it doesn't exist
            dbSettings = new MediaManagementSettings
            {
                RenameFiles = mediaManagementSettings.RenameFiles,
                StandardFileFormat = mediaManagementSettings.StandardFileFormat ?? "{Series} - {Season}{Episode}{Part} - {Event Title} - {Quality Full}",
                // Granular folder format settings
                LeagueFolderFormat = mediaManagementSettings.LeagueFolderFormat ?? "{Series}",
                SeasonFolderFormat = mediaManagementSettings.SeasonFolderFormat ?? "Season {Season}",
                EventFolderFormat = mediaManagementSettings.EventFolderFormat ?? "{Event Title} ({Year}-{Month}-{Day}) E{Episode}",
                RenameEvents = mediaManagementSettings.RenameEvents,
                ReplaceIllegalCharacters = mediaManagementSettings.ReplaceIllegalCharacters,
                // Granular folder creation settings
                CreateLeagueFolders = mediaManagementSettings.CreateLeagueFolders,
                CreateSeasonFolders = mediaManagementSettings.CreateSeasonFolders,
                CreateEventTypeFolders = mediaManagementSettings.CreateEventTypeFolders,
                CreateEventFolders = mediaManagementSettings.CreateEventFolders,
                ReorganizeFolders = mediaManagementSettings.ReorganizeFolders,
                DeleteEmptyFolders = mediaManagementSettings.DeleteEmptyFolders,
                UnmonitorDeletedEvents = mediaManagementSettings.UnmonitorDeletedEvents,
                SkipFreeSpaceCheck = mediaManagementSettings.SkipFreeSpaceCheck,
                MinimumFreeSpace = mediaManagementSettings.MinimumFreeSpace,
                UseHardlinks = mediaManagementSettings.UseHardlinks,
                ImportExtraFiles = mediaManagementSettings.ImportExtraFiles,
                ExtraFileExtensions = mediaManagementSettings.ExtraFileExtensions ?? "srt,nfo",
                UserRejectedExtensions = string.IsNullOrWhiteSpace(mediaManagementSettings.UserRejectedExtensions)
                    ? null
                    : mediaManagementSettings.UserRejectedExtensions.Trim(),
                ChangeFileDate = mediaManagementSettings.ChangeFileDate ?? "None",
                RecycleBin = mediaManagementSettings.RecycleBin ?? "",
                RecycleBinCleanup = mediaManagementSettings.RecycleBinCleanup,
                SetPermissions = mediaManagementSettings.SetPermissions,
                FileChmod = mediaManagementSettings.FileChmod ?? "644",
                ChmodFolder = mediaManagementSettings.ChmodFolder ?? "755",
                ChownUser = mediaManagementSettings.ChownUser ?? "",
                ChownGroup = mediaManagementSettings.ChownGroup ?? "",
                CopyFiles = mediaManagementSettings.CopyFiles,
                // Note: RemoveCompletedDownloads and RemoveFailedDownloads are now per-client settings
                LastModified = DateTime.UtcNow
            };
            db.MediaManagementSettings.Add(dbSettings);
            logger.LogInformation("[CONFIG] MediaManagementSettings created in database");
        }
        else
        {
            // Update existing settings
            dbSettings.RenameFiles = mediaManagementSettings.RenameFiles;
            dbSettings.StandardFileFormat = mediaManagementSettings.StandardFileFormat;
            // Granular folder format settings
            dbSettings.LeagueFolderFormat = mediaManagementSettings.LeagueFolderFormat;
            dbSettings.SeasonFolderFormat = mediaManagementSettings.SeasonFolderFormat;
            dbSettings.EventFolderFormat = mediaManagementSettings.EventFolderFormat;
            dbSettings.RenameEvents = mediaManagementSettings.RenameEvents;
            dbSettings.ReplaceIllegalCharacters = mediaManagementSettings.ReplaceIllegalCharacters;
            // Granular folder creation settings
            dbSettings.CreateLeagueFolders = mediaManagementSettings.CreateLeagueFolders;
            dbSettings.CreateSeasonFolders = mediaManagementSettings.CreateSeasonFolders;
            dbSettings.CreateEventTypeFolders = mediaManagementSettings.CreateEventTypeFolders;
            dbSettings.CreateEventFolders = mediaManagementSettings.CreateEventFolders;
            dbSettings.ReorganizeFolders = mediaManagementSettings.ReorganizeFolders;
            dbSettings.DeleteEmptyFolders = mediaManagementSettings.DeleteEmptyFolders;
            dbSettings.UnmonitorDeletedEvents = mediaManagementSettings.UnmonitorDeletedEvents;
            dbSettings.SkipFreeSpaceCheck = mediaManagementSettings.SkipFreeSpaceCheck;
            dbSettings.MinimumFreeSpace = mediaManagementSettings.MinimumFreeSpace;
            dbSettings.UseHardlinks = mediaManagementSettings.UseHardlinks;
            dbSettings.ImportExtraFiles = mediaManagementSettings.ImportExtraFiles;
            dbSettings.ExtraFileExtensions = mediaManagementSettings.ExtraFileExtensions;
            dbSettings.UserRejectedExtensions = string.IsNullOrWhiteSpace(mediaManagementSettings.UserRejectedExtensions)
                ? null
                : mediaManagementSettings.UserRejectedExtensions.Trim();
            dbSettings.ChangeFileDate = mediaManagementSettings.ChangeFileDate;
            dbSettings.RecycleBin = mediaManagementSettings.RecycleBin;
            dbSettings.RecycleBinCleanup = mediaManagementSettings.RecycleBinCleanup;

            // Warn (don't block) if the recycle bin is inside a root folder. Scans and the
            // watcher already skip the recycle bin, but keeping it outside the library roots
            // is cleaner and avoids any chance of recycled copies being treated as media.
            if (!string.IsNullOrWhiteSpace(dbSettings.RecycleBin))
            {
                var rb = dbSettings.RecycleBin.Replace('\\', '/').TrimEnd('/');
                foreach (var rf in await db.RootFolders.ToListAsync())
                {
                    var root = (rf.Path ?? "").Replace('\\', '/').TrimEnd('/');
                    if (root.Length > 0 &&
                        (rb.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                         rb.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)))
                    {
                        logger.LogWarning(
                            "[CONFIG] Recycle bin '{RecycleBin}' is inside root folder '{Root}'. This is handled (scans and the file watcher skip the recycle bin), but placing it outside your library roots is recommended.",
                            dbSettings.RecycleBin, rf.Path);
                        break;
                    }
                }
            }
            dbSettings.SetPermissions = mediaManagementSettings.SetPermissions;
            dbSettings.FileChmod = mediaManagementSettings.FileChmod;
            dbSettings.ChmodFolder = mediaManagementSettings.ChmodFolder;
            dbSettings.ChownUser = mediaManagementSettings.ChownUser;
            dbSettings.ChownGroup = mediaManagementSettings.ChownGroup;
            dbSettings.CopyFiles = mediaManagementSettings.CopyFiles;
            // Note: RemoveCompletedDownloads and RemoveFailedDownloads are now per-client settings
            dbSettings.LastModified = DateTime.UtcNow;
            logger.LogInformation("[CONFIG] MediaManagementSettings updated in database");
        }

        await db.SaveChangesAsync();

        // Verify the save by re-reading from database
        var verifySettings = await db.MediaManagementSettings.FirstOrDefaultAsync();
        if (verifySettings != null)
        {
            logger.LogInformation("[CONFIG] Verified folder settings after save - CreateLeagueFolders={League}, CreateSeasonFolders={Season}, CreateEventFolders={Event}, ReorganizeFolders={Reorg}",
                verifySettings.CreateLeagueFolders,
                verifySettings.CreateSeasonFolders,
                verifySettings.CreateEventFolders,
                verifySettings.ReorganizeFolders);
        }
    }

    // Auto-manage {Part} token when EnableMultiPartEpisodes changes
    var updatedConfig = await configService.GetConfigAsync();
    if (updatedConfig.EnableMultiPartEpisodes != previousEnableMultiPart)
    {
        logger.LogInformation("[CONFIG] EnableMultiPartEpisodes changed from {Old} to {New} - updating file format",
            previousEnableMultiPart, updatedConfig.EnableMultiPartEpisodes);
        await fileFormatManager.UpdateFileFormatForMultiPartSetting(updatedConfig.EnableMultiPartEpisodes);

        var fightingSports = EventPartDetector.FightingSportNames
            .Select(s => s.ToLowerInvariant()).ToArray();
        var fightingEvents = await db.Events
            .Include(e => e.League)
            .Include(e => e.Files)
            .AsSplitQuery()
            .Where(e => e.Sport != null && fightingSports.Contains(e.Sport.ToLower())
                && (e.HasFile || e.Files.Any()))
            .ToListAsync();
        foreach (var evt in fightingEvents)
            evt.HasFile = EventPartDetector.AreAllMonitoredPartsPresent(evt, updatedConfig.EnableMultiPartEpisodes);
        await db.SaveChangesAsync();

        // Turning the setting off shows every parked file again. Turning it on
        // hides the other files of each "Full Event" event.
        await FileParking.ReconcileLibraryAsync(db, updatedConfig.EnableMultiPartEpisodes,
            httpContext.RequestServices.GetService<NotificationService>(), logger);
    }

    logger.LogInformation("[CONFIG] Settings saved to config.xml successfully");

    // The response is the request body echoed back, and the security block in
    // it still carries the plain text password the caller just submitted. That
    // put the password into response logs, browser tooling and anything else
    // watching the exchange, for no benefit: the caller already knows it and
    // what gets stored is a hash.
    try
    {
        var echoedSecurity = string.IsNullOrWhiteSpace(updatedSettings.SecuritySettings)
            ? null
            : System.Text.Json.JsonSerializer.Deserialize<SecuritySettings>(updatedSettings.SecuritySettings, jsonOptions);
        var echoesSsoSecret = echoedSecurity?.Sso != null && !string.IsNullOrEmpty(echoedSecurity.Sso.ClientSecret);
        var echoesLdapSecret = echoedSecurity?.Ldap != null && !string.IsNullOrEmpty(echoedSecurity.Ldap.BindPassword);
        if (echoedSecurity != null && (!string.IsNullOrEmpty(echoedSecurity.Password) || echoesSsoSecret || echoesLdapSecret))
        {
            echoedSecurity.Password = "";
            if (echoesSsoSecret)
            {
                // The same reason as for the password. The mask goes back.
                echoedSecurity.Sso!.ClientSecret = MaskedSecret;
            }

            if (echoesLdapSecret)
            {
                // The same reason as for the password. The mask goes back.
                echoedSecurity.Ldap!.BindPassword = MaskedSecret;
            }

            updatedSettings.SecuritySettings = System.Text.Json.JsonSerializer.Serialize(echoedSecurity, jsonOptions);
        }
    }
    catch (System.Text.Json.JsonException)
    {
        // Unreadable security block: send nothing rather than risk echoing it.
        updatedSettings.SecuritySettings = "{}";
    }

    return Results.Ok(updatedSettings);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[CONFIG] Failed to save settings");
        return Results.Problem($"Failed to save settings: {ex.Message}");
    }
}).AddEndpointFilter(async (context, next) =>
{
    // One save at a time. Two saves at the same moment would each pass
    // the rules against the same stored values, and the two together
    // could store what neither may store alone.
    await SettingsSaveLock.WaitAsync(context.HttpContext.RequestAborted);
    try
    {
        // The gate read the settings row for this request before the save
        // got its turn, and the database context still holds that row.
        // Another save can have written the row in the meantime. Read it
        // again, so no step of this save works with the values from before.
        var db = context.HttpContext.RequestServices.GetRequiredService<SportarrDbContext>();
        foreach (var entry in db.ChangeTracker.Entries<AppSettings>().ToList())
        {
            await entry.ReloadAsync(context.HttpContext.RequestAborted);
        }

        return await next(context);
    }
    finally
    {
        SettingsSaveLock.Release();
    }
});

// API: Regenerate API Key (no restart required)
app.MapPost("/api/settings/apikey/regenerate", async (ConfigService configService, ILogger<Program> logger) =>
{
    logger.LogWarning("[API KEY] API key regeneration requested");
    var newApiKey = await configService.RegenerateApiKeyAsync();
    logger.LogWarning("[API KEY] API key regenerated and saved to config.xml - all connected applications must be updated!");
    return Results.Ok(new { apiKey = newApiKey, message = "API key regenerated successfully. Update all connected applications (Prowlarr, download clients, etc.) with the new key." });
});

// API: The address this request came from, for the Trusted proxies field.
// This is the TCP peer, not a forwarded address. Behind a reverse proxy it
// is the proxy.
app.MapGet("/api/settings/connection-peer", (HttpContext httpContext) =>
{
    var peer = Sportarr.Api.Middleware.ConnectionPeer.GetPeerAddress(httpContext);
    if (peer != null && peer.IsIPv4MappedToIPv6)
    {
        peer = peer.MapToIPv4();
    }

    // Forwarded means a proxy carried the request. Without that, the peer
    // is the browser itself, and trusting it would lock the browser out.
    var forwarded = Sportarr.Api.Middleware.DynamicAuthenticationMiddleware.HasForwardingHeaders(httpContext) ||
                    !string.IsNullOrEmpty(Sportarr.Api.Middleware.DynamicAuthenticationMiddleware.ReadProxyUserHeader(httpContext));
    return Results.Ok(new { address = peer?.ToString() ?? "", forwarded });
});

        return app;
    }
}

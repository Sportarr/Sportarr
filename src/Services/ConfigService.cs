using System.Xml;
using System.Xml.Serialization;
using Sportarr.Api.Models;
using Sportarr.Api.Services.Interfaces;

namespace Sportarr.Api.Services;

/// <summary>
/// Service for managing the config.xml file. Thread-safe, with in-memory
/// caching for performance.
/// </summary>
public class ConfigService : IConfigService
{
    private readonly string _configPath;
    private readonly ILogger<ConfigService> _logger;
    private Config? _cachedConfig;
    private readonly SemaphoreSlim _lock = new(1, 1);

    // True when config.xml failed to load and the cache holds defaults.
    private bool _usingLoadFailureDefaults;

    /// <summary>
    /// Why config.xml failed to load, or null when it loaded.
    /// </summary>
    public string? LoadError { get; private set; }

    private readonly XmlSerializer _serializer;

    public ConfigService(IConfiguration configuration, ILogger<ConfigService> logger)
    {
        _logger = logger;
        var dataPath = configuration["Sportarr:DataPath"] ?? Path.Combine(Directory.GetCurrentDirectory(), "data");
        _configPath = Path.Combine(dataPath, "config.xml");
        _serializer = new XmlSerializer(typeof(Config));

        // Ensure data directory exists
        Directory.CreateDirectory(dataPath);
    }

    /// <summary>
    /// Get current configuration (cached)
    /// </summary>
    public async Task<Config> GetConfigAsync()
    {
        if (_cachedConfig != null)
            return _cachedConfig;

        await _lock.WaitAsync();
        try
        {
            if (_cachedConfig != null)
                return _cachedConfig;

            if (File.Exists(_configPath))
            {
                _logger.LogInformation("[CONFIG] Loading config.xml from: {Path}", _configPath);
                using (var stream = File.OpenRead(_configPath))
                {
                    _cachedConfig = (_serializer.Deserialize(stream) as Config) ?? new Config();
                }
                _logger.LogInformation("[CONFIG] Configuration loaded successfully");

                var upgraded = ApplyOneTimeUpgrades(_cachedConfig);
                if (ClearStaleLegacyProxyTrust(_cachedConfig) || upgraded)
                {
                    await TrySaveUpgradeAsync(_cachedConfig);
                }
            }
            else if (File.Exists(_configPath + ".backup"))
            {
                // A save that was interrupted between removing the old file and
                // putting the new one in place used to leave nothing here, and
                // starting with fresh defaults threw away the API key and the
                // authentication settings while the previous copy sat unused
                // beside them. The save is a single rename now, so this only
                // ever recovers an install already left in that state.
                _logger.LogWarning("[CONFIG] config.xml is missing but a backup copy is present; restoring it rather than starting fresh");
                File.Copy(_configPath + ".backup", _configPath);

                using (var backupStream = File.OpenRead(_configPath))
                {
                    _cachedConfig = (_serializer.Deserialize(backupStream) as Config) ?? new Config();
                }
                _logger.LogInformation("[CONFIG] Configuration restored from the backup copy");

                var upgraded = ApplyOneTimeUpgrades(_cachedConfig);
                if (ClearStaleLegacyProxyTrust(_cachedConfig) || upgraded)
                {
                    await TrySaveUpgradeAsync(_cachedConfig);
                }
            }
            else
            {
                _logger.LogInformation("[CONFIG] No config.xml found, creating default configuration");
                _cachedConfig = new Config();
                ApplyOneTimeUpgrades(_cachedConfig);
                await SaveConfigInternalAsync(_cachedConfig);
            }

            return _cachedConfig;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[CONFIG] Error loading config.xml");
            _cachedConfig = new Config();
            _usingLoadFailureDefaults = true;
            // This message gives the line. The inner message can quote the
            // file, and the file holds passwords.
            LoadError = ex.Message;
            return _cachedConfig;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Save the upgraded settings. The loaded settings are good, so a file
    /// that cannot be written must not replace them with defaults.
    /// </summary>
    private async Task TrySaveUpgradeAsync(Config config)
    {
        try
        {
            await SaveConfigInternalAsync(config);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[CONFIG] Could not save the upgraded settings to config.xml. The next start tries again");
        }
    }

    /// <summary>
    /// Return the random install id for anonymous usage data. The first call
    /// creates and saves it under the config lock, so two callers get one id.
    /// Returns null when config.xml did not load.
    /// </summary>
    public async Task<string?> GetOrCreateAnalyticsInstanceIdAsync()
    {
        var config = await GetConfigAsync();
        if (!string.IsNullOrEmpty(config.AnalyticsInstanceId))
            return config.AnalyticsInstanceId;

        await _lock.WaitAsync();
        try
        {
            // A save now would write the defaults over the real config.xml.
            if (_usingLoadFailureDefaults)
                return null;
            if (string.IsNullOrEmpty(config.AnalyticsInstanceId))
            {
                config.AnalyticsInstanceId = Guid.NewGuid().ToString("N");
                try
                {
                    await SaveConfigInternalAsync(config);
                }
                catch (Exception ex)
                {
                    // An id that is not on disk changes at restart, and the
                    // server then counts one install twice.
                    _logger.LogWarning(ex, "[CONFIG] Could not save the usage-data install id");
                    config.AnalyticsInstanceId = "";
                    return null;
                }
            }
            return config.AnalyticsInstanceId;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Save configuration to config.xml
    /// </summary>
    public async Task SaveConfigAsync(Config config)
    {
        await _lock.WaitAsync();
        try
        {
            // One implementation, so both entry points get the single-rename
            // swap. This one used to copy the config aside, delete it and then
            // move the new one in, and a process that stopped between the
            // delete and the move left no config.xml at all. The next start
            // wrote fresh defaults and the install lost its API key, its
            // authentication settings and its URL base.
            await SaveConfigInternalAsync(config);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[CONFIG] Error saving config.xml");
            throw;
        }
        finally
        {
            _lock.Release();
        }
    }


    /// <summary>
    /// Internal save method (assumes lock is already held)
    /// </summary>
    private const int CurrentSettingsUpgradeLevel = 3;

    /// <summary>
    /// Upgrades applied once per config file, stamped by SettingsUpgradeLevel
    /// so a later start never re-imposes a default the user has since
    /// changed back.
    /// </summary>
    private bool ApplyOneTimeUpgrades(Config config)
    {
        if (config.SettingsUpgradeLevel >= CurrentSettingsUpgradeLevel)
        {
            return false;
        }

        if (config.SettingsUpgradeLevel < 1)
        {
            // The disk scan default moved from hourly to twice a day so
            // library drives can reach their spin-down timers. Existing
            // installs carry the old default in their config file, so the
            // move is applied here, once.
            if (config.DiskScanIntervalMinutes < 720)
            {
                _logger.LogInformation(
                    "[CONFIG] Disk scan interval raised from {Old} to 720 minutes so idle drives can spin down; lower it under Settings > Download Clients if you prefer more frequent scans",
                    config.DiskScanIntervalMinutes);
                config.DiskScanIntervalMinutes = 720;
            }
        }

        if (config.SettingsUpgradeLevel < 2)
        {
            // Trusted proxies is new. An install that already uses External
            // authentication has no list yet. Sign-in headers are refused
            // until the user sets one. The marker only selects the health
            // warning text. It grants no trust.
            if (string.Equals(config.AuthenticationMethod, "external", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(config.TrustedProxies))
            {
                _logger.LogWarning(
                    "[CONFIG] External authentication has no trusted proxies. Sportarr refuses External sign-in headers until Trusted proxies is set. Stop Sportarr, add the address of your reverse proxy to TrustedProxies in config.xml, then start Sportarr");
                config.ExternalAuthLegacyProxyTrust = true;
            }
        }

        if (config.SettingsUpgradeLevel < 3)
        {
            // An install on the old stock limit holds 256 in config.xml, so
            // the raised default never reached it and a merged provider guide
            // kept failing the download. A custom value stays.
            if (config.EpgMaxDownloadSizeMb == Config.PreviousDefaultEpgMaxDownloadSizeMb)
            {
                _logger.LogInformation(
                    "[CONFIG] EPG download limit raised from {Old} to {New} MB so a merged provider guide can sync; lower it under IPTV > Options > Advanced if you prefer",
                    Config.PreviousDefaultEpgMaxDownloadSizeMb, Config.DefaultEpgMaxDownloadSizeMb);
                config.EpgMaxDownloadSizeMb = Config.DefaultEpgMaxDownloadSizeMb;
            }
        }

        config.SettingsUpgradeLevel = CurrentSettingsUpgradeLevel;
        return true;
    }

    /// <summary>
    /// The upgrade marker belongs only to External authentication. A config
    /// edited by hand can leave it set for another method, and the upgrade
    /// warning would then come back if External is turned on again.
    /// </summary>
    private bool ClearStaleLegacyProxyTrust(Config config)
    {
        if (!config.ExternalAuthLegacyProxyTrust ||
            string.Equals(config.AuthenticationMethod, "external", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        config.ExternalAuthLegacyProxyTrust = false;
        return true;
    }

    private Task SaveConfigInternalAsync(Config config)
    {
        _logger.LogInformation("[CONFIG] Saving config.xml to: {Path}", _configPath);

        // Write to temporary file first (atomic write pattern)
        var tempPath = _configPath + ".tmp";

        var settings = new XmlWriterSettings
        {
            Indent = true,
            IndentChars = "  ",
            Async = true
        };

        using (var writer = XmlWriter.Create(tempPath, settings))
        {
            _serializer.Serialize(writer, config);
        }

        // Replace the old config in one step. Copying it aside, deleting it
        // and then moving the new one in is three steps, and a process that
        // stopped between the delete and the move left no config.xml at all.
        // The next start then wrote fresh defaults and the install lost its API
        // key, its authentication settings and its URL base, with the copy
        // sitting right beside it unused. Replace and an overwriting Move both
        // swap the file in a single rename.
        var backupPath = _configPath + ".backup";

        if (File.Exists(_configPath))
        {
            try
            {
                File.Replace(tempPath, _configPath, backupPath, ignoreMetadataErrors: true);
            }
            catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or UnauthorizedAccessException)
            {
                // Replace needs both paths on one volume and is not available
                // everywhere. An overwriting move is still a single rename.
                _logger.LogDebug(ex, "[CONFIG] Atomic replace unavailable; falling back to an overwriting move");
                File.Move(tempPath, _configPath, overwrite: true);
            }
        }
        else
        {
            File.Move(tempPath, _configPath);
        }

        // Update cache
        _cachedConfig = config;

        _logger.LogInformation("[CONFIG] Configuration saved successfully");

        return Task.CompletedTask;
    }

    /// <summary>
    /// Update specific configuration values
    /// </summary>
    public async Task UpdateConfigAsync(Action<Config> updateAction)
    {
        var config = await GetConfigAsync();
        updateAction(config);
        await SaveConfigAsync(config);
    }

    /// <summary>
    /// Get API key from config
    /// </summary>
    public async Task<string> GetApiKeyAsync()
    {
        var config = await GetConfigAsync();
        return config.ApiKey;
    }

    /// <summary>
    /// Regenerate API key
    /// </summary>
    public async Task<string> RegenerateApiKeyAsync()
    {
        var newApiKey = Guid.NewGuid().ToString("N");
        await UpdateConfigAsync(config =>
        {
            config.ApiKey = newApiKey;
        });
        _logger.LogWarning("[CONFIG] API key regenerated - update all connected applications!");
        return newApiKey;
    }

    /// <summary>
    /// Validate if provided API key matches current config
    /// </summary>
    public async Task<bool> ValidateApiKeyAsync(string? providedKey)
    {
        if (string.IsNullOrWhiteSpace(providedKey))
            return false;

        var config = await GetConfigAsync();
        return providedKey == config.ApiKey;
    }

    /// <summary>
    /// Get config file path (for lockout recovery instructions)
    /// </summary>
    public string GetConfigFilePath() => _configPath;
}

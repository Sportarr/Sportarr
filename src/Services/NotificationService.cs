using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Web;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Sportarr.Api.Data;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;
using Sportarr.Api.Services.Interfaces;

namespace Sportarr.Api.Services;

/// <summary>
/// Service for sending notifications through various providers (Discord, Telegram, Pushover, etc.)
/// and media server library refreshes (Plex, Jellyfin, Emby).
/// </summary>
public class NotificationService : INotificationService
{
    // Keep in step with the send switch below. That switch compares with case.
    private static readonly string[] KnownImplementations =
    {
        "Discord", "Telegram", "Pushover", "Slack", "Webhook", "Notifiarr", "Email", "Apprise", "Ntfy", "Gotify", "Join",
        "Mattermost", "Pushbullet", "SimplePush", "CustomScript", "Plex", "Jellyfin", "Emby", "Kodi"
    };

    internal static string CanonicalImplementation(string name) =>
        KnownImplementations.FirstOrDefault(k => string.Equals(k, name.Trim(), StringComparison.OrdinalIgnoreCase)) ?? name;

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<NotificationService> _logger;
    private readonly HttpClient _httpClient;
    private readonly IHttpClientFactory _httpClientFactory;

    public NotificationService(
        IServiceProvider serviceProvider,
        ILogger<NotificationService> logger,
        HttpClient httpClient,
        IHttpClientFactory httpClientFactory)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _httpClient = httpClient;
        _httpClientFactory = httpClientFactory;
    }

    private async Task PublishStreamEventsAsync(NotificationTrigger trigger, NotificationEventData? data)
    {
        var stream = _serviceProvider.GetService<EventStreamService>();
        if (stream == null) return;

        switch (trigger)
        {
            case NotificationTrigger.OnEventAdded when data?.EventId != null:
                await stream.PublishAsync("event", "added", data.EventId, data.EventExternalId);
                break;
            case NotificationTrigger.OnEventDelete when data?.EventId != null:
                await stream.PublishAsync("event", "removed", data.EventId, data.EventExternalId);
                break;
            case NotificationTrigger.OnRename when data?.EventId != null:
                await stream.PublishAsync("event", "updated", data.EventId, data.EventExternalId);
                break;
            case NotificationTrigger.OnDownload:
            case NotificationTrigger.OnUpgrade:
                if (data?.File != null)
                {
                    await stream.PublishAsync("file", "imported", data.EventId, data.EventExternalId, path: data.File.Path);
                }
                break;
            // A league delete has no event to name. Its notifier publishes
            // one batch of event removals instead of a frame for each file.
            case NotificationTrigger.OnEventFileDelete when data?.EventId != null:
            case NotificationTrigger.OnEventFileDeleteForUpgrade when data?.EventId != null:
                if (data?.DeletedFiles is { Count: > 0 })
                {
                    foreach (var file in data.DeletedFiles)
                    {
                        await stream.PublishAsync("file", "removed", data.EventId, data.EventExternalId, path: file.Path);
                    }
                }
                else if (data?.File != null)
                {
                    await stream.PublishAsync("file", "removed", data.EventId, data.EventExternalId, path: data.File.Path);
                }
                break;
        }
    }

    /// <summary>
    /// True when at least one enabled connection is subscribed to this
    /// trigger. A send that returns false means either "nobody is listening"
    /// or "a listener failed", and the health monitor needs to tell those
    /// apart: only the second one is worth offering again.
    /// </summary>
    public async Task<bool> HasProviderForTriggerAsync(NotificationTrigger trigger)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        var notifications = await db.Notifications.Where(n => n.Enabled).ToListAsync();

        foreach (var notification in notifications)
        {
            try
            {
                var config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(notification.ConfigJson) ?? new();
                if (ShouldSendForTrigger(config, trigger))
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                // An unreadable config is not a subscription.
            }
        }

        return false;
    }

    /// <summary>
    /// Ask the media server connections (Plex, Jellyfin, Emby) to rescan a
    /// folder. No other notification gets a message, so a user sees nothing.
    /// A connection takes part when it refreshes on imports or renames.
    /// </summary>
    public async Task RefreshMediaServersAsync(string? folderPath, List<int>? leagueTags = null)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        var notifications = await db.Notifications.AsNoTracking()
            .Where(n => n.Enabled && (n.Implementation == "Plex" || n.Implementation == "Jellyfin" || n.Implementation == "Emby"))
            .ToListAsync();
        if (leagueTags != null)
            notifications = notifications.Where(n => Helpers.TagHelper.TagsMatch(n.Tags, leagueTags)).ToList();

        foreach (var notification in notifications)
        {
            try
            {
                var config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(notification.ConfigJson) ?? new();
                if (!ShouldSendForTrigger(config, NotificationTrigger.OnRename) &&
                    !ShouldSendForTrigger(config, NotificationTrigger.OnDownload))
                    continue;

                _ = notification.Implementation switch
                {
                    "Plex" => await RefreshPlexLibraryAsync(config, folderPath),
                    "Jellyfin" => await RefreshJellyfinLibraryAsync(config, folderPath),
                    _ => await RefreshEmbyLibraryAsync(config, folderPath)
                };
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Media server refresh failed via {Implementation}", notification.Implementation);
            }
        }
    }

    /// <summary>
    /// Send a notification through all enabled notification providers that match the trigger
    /// </summary>
    /// <returns>
    /// Whether any provider actually took it. A caller that records having
    /// told the user needs to know, because a provider failing here is not an
    /// exception, and treating it as delivered meant the user was never told
    /// and later saw the all-clear for something they never heard about.
    /// </returns>
    public async Task<bool> SendNotificationAsync(NotificationTrigger trigger, string title, string message, NotificationEventData? data = null, List<int>? leagueTags = null)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        var configService = scope.ServiceProvider.GetRequiredService<ConfigService>();
        var instanceName = (await configService.GetConfigAsync()).InstanceName;

        var notifications = await db.Notifications.Where(n => n.Enabled).ToListAsync();

        // Filter notifications by league tags (untagged notifications apply to all leagues)
        if (leagueTags != null)
        {
            notifications = notifications.Where(n => Helpers.TagHelper.TagsMatch(n.Tags, leagueTags)).ToList();
        }

        // Resolve the event's TheSportsDB id once per dispatch so webhook
        // payloads can carry it. Call sites do not need to thread it.
        if (data?.EventId != null && data.TsdbId == null)
        {
            data.TsdbId = await db.Events.AsNoTracking()
                .Where(e => e.Id == data.EventId.Value)
                .Select(e => e.TsdbId)
                .FirstOrDefaultAsync();
        }

        // The SSE feed observes the same dispatch points the providers
        // do, but fires regardless of configured notifications. Sync
        // publishes its own add/update/remove batch, so only the paths
        // sync never touches map here.
        await PublishStreamEventsAsync(trigger, data);

        var anyDelivered = false;

        foreach (var notification in notifications)
        {
            try
            {
                var config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(notification.ConfigJson) ?? new();

                // Check if this notification is configured for the trigger
                if (!ShouldSendForTrigger(config, trigger))
                    continue;

                // Media server connections (Plex/Jellyfin/Emby) need a path
                // for partial scans. Imports carry File.Path; renames carry
                // SeriesPath (the common folder of the renamed files) -
                // accept either so a rename triggers a folder scan instead
                // of falling back to a full library refresh.
                var filePath = !string.IsNullOrEmpty(data?.File?.Path) ? data!.File!.Path : data?.SeriesPath;
                // Jellyfin and Emby scan the path they are given, so they get
                // a folder that still exists when the sender has one.
                var existingPath = data?.ExistingScanFolder ?? filePath;

                var success = notification.Implementation switch
                {
                    "Discord" => await SendDiscordAsync(config, title, message),
                    "Telegram" => await SendTelegramAsync(config, title, message),
                    "Pushover" => await SendPushoverAsync(config, title, message),
                    "Slack" => await SendSlackAsync(config, title, message),
                    "Webhook" => await SendWebhookAsync(config, title, message, trigger, data, instanceName),
                    "Notifiarr" => await SendNotifiarrAsync(config, title, message, trigger, data, instanceName),
                    "Email" => await SendEmailAsync(config, title, message),
                    "Apprise" => await SendAppriseAsync(config, title, message),
                    "Ntfy" => await SendNtfyAsync(config, title, message),
                    "Gotify" => await SendGotifyAsync(config, title, message),
                    "Join" => await SendJoinAsync(config, title, message),
                    "Mattermost" => await SendMattermostAsync(config, title, message),
                    "Pushbullet" => await SendPushbulletAsync(config, title, message),
                    "SimplePush" => await SendSimplePushAsync(config, title, message),
                    "CustomScript" => RunCustomScript(config, title, message, trigger, data),
                    // Media server library refresh notifications
                    "Plex" => await RefreshPlexLibraryAsync(config, filePath),
                    "Jellyfin" => await RefreshJellyfinLibraryAsync(config, existingPath),
                    "Emby" => await RefreshEmbyLibraryAsync(config, existingPath),
                    "Kodi" => await SendKodiAsync(config, title, message, trigger, filePath),
                    _ => false
                };

                anyDelivered |= success;
                notification.LastNotificationSucceeded = success;
                notification.LastNotificationError = success ? null : $"Failed to send {trigger} notification via {notification.Implementation}";
                notification.LastNotificationAt = DateTime.UtcNow;

                if (success)
                {
                    _logger.LogDebug("Sent {Trigger} notification via {Implementation}: {Title}", trigger, notification.Implementation, title);
                }
                else
                {
                    _logger.LogWarning("Failed to send {Trigger} notification via {Implementation}: {Title}", trigger, notification.Implementation, title);
                }
            }
            catch (Exception ex)
            {
                notification.LastNotificationSucceeded = false;
                notification.LastNotificationError = ex.Message;
                notification.LastNotificationAt = DateTime.UtcNow;
                _logger.LogError(ex, "Error sending notification via {Implementation}", notification.Implementation);
            }
        }

        // Single save for the whole batch - every notification object above
        // came from this same tracked db context.
        await db.SaveChangesAsync();

        return anyDelivered;
    }

    /// <summary>
    /// Test a notification configuration. Records the outcome onto the
    /// entity (LastNotificationSucceeded/Error/At) so the NotificationTestFailed
    /// health check can surface it - callers with a tracked, saved entity
    /// (the by-id test endpoint) persist this; the unsaved test-before-save
    /// endpoint just discards the mutation along with the throwaway object.
    /// </summary>
    public async Task<(bool Success, string Message)> TestNotificationAsync(Notification notification)
    {
        var (success, resultMessage) = await TestNotificationCoreAsync(notification);

        notification.LastNotificationSucceeded = success;
        notification.LastNotificationError = success ? null : resultMessage;
        notification.LastNotificationAt = DateTime.UtcNow;

        return (success, resultMessage);
    }

    private async Task<(bool Success, string Message)> TestNotificationCoreAsync(Notification notification)
    {
        try
        {
            var config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(notification.ConfigJson) ?? new();

            // For media servers, we test the connection instead of sending a notification
            if (notification.Implementation is "Plex" or "Jellyfin" or "Emby")
            {
                return await TestMediaServerConnectionAsync(notification.Implementation, config);
            }

            // Custom scripts run synchronously for tests so a bad path, a
            // missing execute bit, or a nonzero exit surfaces in the UI
            // instead of only in the log. Real notifications stay
            // fire-and-forget (RunCustomScript).
            if (notification.Implementation == "CustomScript")
            {
                return await TestCustomScriptAsync(config);
            }

            // Kodi doesn't fit the apiKey-based TestMediaServerConnectionAsync
            // path (it authenticates with Basic auth, not an API key) and a
            // "test" should be a cheap connectivity probe, not a full
            // scan/clean/popup - so it gets its own dedicated test path too.
            if (notification.Implementation == "Kodi")
            {
                return await TestKodiConnectionAsync(config);
            }

            var success = notification.Implementation switch
            {
                "Discord" => await SendDiscordAsync(config, "Test Notification", "This is a test notification from Sportarr."),
                "Telegram" => await SendTelegramAsync(config, "Test Notification", "This is a test notification from Sportarr."),
                "Pushover" => await SendPushoverAsync(config, "Test Notification", "This is a test notification from Sportarr."),
                "Slack" => await SendSlackAsync(config, "Test Notification", "This is a test notification from Sportarr."),
                "Webhook" => await SendWebhookAsync(config, "Test Notification", "This is a test notification from Sportarr.", NotificationTrigger.Test, null, "Sportarr"),
                "Notifiarr" => await SendNotifiarrAsync(config, "Test Notification", "This is a test notification from Sportarr.", NotificationTrigger.Test, null, "Sportarr"),
                "Email" => await SendEmailAsync(config, "Test Notification", "This is a test notification from Sportarr."),
                "Apprise" => await SendAppriseAsync(config, "Test Notification", "This is a test notification from Sportarr."),
                "Ntfy" => await SendNtfyAsync(config, "Test Notification", "This is a test notification from Sportarr."),
                "Gotify" => await SendGotifyAsync(config, "Test Notification", "This is a test notification from Sportarr."),
                "Join" => await SendJoinAsync(config, "Test Notification", "This is a test notification from Sportarr."),
                "Mattermost" => await SendMattermostAsync(config, "Test Notification", "This is a test notification from Sportarr."),
                "Pushbullet" => await SendPushbulletAsync(config, "Test Notification", "This is a test notification from Sportarr."),
                "SimplePush" => await SendSimplePushAsync(config, "Test Notification", "This is a test notification from Sportarr."),
                // CustomScript is handled above via TestCustomScriptAsync
                _ => false
            };

            if (success)
            {
                return (true, "Notification sent successfully!");
            }

            // Return more helpful error message
            var url = "";
            try
            {
                var testConfig = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(notification.ConfigJson) ?? new();
                url = GetWebhookAddress(testConfig);
            }
            catch { /* ignore */ }

            return (false, $"Failed to send {notification.Implementation} notification{(string.IsNullOrEmpty(url) ? "" : $" to {url}")}. Check the logs for details.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Notification] Error testing {Implementation} notification", notification.Implementation);
            return (false, $"Error: {ex.Message}");
        }
    }

    /// <summary>
    /// Send via an Apprise API server (apprise-api). POSTs to
    /// {serverUrl}/notify, or /notify/{configKey} when a stored config key
    /// is set; explicit target URLs from the config ride along when given.
    /// </summary>
    private async Task<bool> SendAppriseAsync(Dictionary<string, JsonElement> config, string title, string message)
    {
        var serverUrl = GetConfigString(config, "serverUrl").TrimEnd('/');
        if (string.IsNullOrEmpty(serverUrl))
        {
            _logger.LogWarning("[Apprise] No server URL configured");
            return false;
        }

        var configKey = GetConfigString(config, "configKey");
        var endpoint = string.IsNullOrEmpty(configKey) ? $"{serverUrl}/notify" : $"{serverUrl}/notify/{configKey}";

        var payload = new Dictionary<string, object>
        {
            ["title"] = title,
            ["body"] = message,
        };
        var urls = GetConfigString(config, "appriseUrls");
        if (!string.IsNullOrEmpty(urls))
        {
            payload["urls"] = urls;
        }

        var client = _httpClientFactory.CreateClient();
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(endpoint, content);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("[Apprise] Notify failed: {Status}", response.StatusCode);
        }
        return response.IsSuccessStatusCode;
    }

    /// <summary>
    /// Send via an ntfy server (ntfy.sh or self-hosted). Publishes through
    /// ntfy's JSON endpoint (POST to the server root) rather than the
    /// topic-URL-plus-headers form so titles and messages keep full UTF-8
    /// without HTTP header encoding restrictions. An access token wins over
    /// username/password when both are configured.
    /// </summary>
    private async Task<bool> SendNtfyAsync(Dictionary<string, JsonElement> config, string title, string message)
    {
        var serverUrl = GetConfigString(config, "ntfyServerUrl", "https://ntfy.sh").TrimEnd('/');
        if (string.IsNullOrEmpty(serverUrl))
        {
            serverUrl = "https://ntfy.sh";
        }

        var topic = GetConfigString(config, "ntfyTopic");
        if (string.IsNullOrEmpty(topic))
        {
            _logger.LogWarning("[Ntfy] No topic configured");
            return false;
        }

        var payload = new Dictionary<string, object>
        {
            ["topic"] = topic,
            ["title"] = title,
            ["message"] = message,
        };

        // ntfy priorities: 1 = min, 3 = default, 5 = max. Empty means let the
        // server default apply.
        var priorityRaw = GetConfigString(config, "ntfyPriority");
        if (int.TryParse(priorityRaw, out var priority) && priority is >= 1 and <= 5)
        {
            payload["priority"] = priority;
        }

        var tags = GetConfigString(config, "ntfyTags");
        if (!string.IsNullOrEmpty(tags))
        {
            payload["tags"] = tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        var clickUrl = GetConfigString(config, "ntfyClickUrl");
        if (!string.IsNullOrEmpty(clickUrl))
        {
            payload["click"] = clickUrl;
        }

        var request = new HttpRequestMessage(HttpMethod.Post, serverUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

        var accessToken = GetConfigString(config, "ntfyAccessToken");
        var username = GetConfigString(config, "username");
        var password = GetConfigString(config, "password");
        if (!string.IsNullOrEmpty(accessToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }
        else if (!string.IsNullOrEmpty(username) || !string.IsNullOrEmpty(password))
        {
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }

        using var response = await _httpClient.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            var responseBody = await response.Content.ReadAsStringAsync();
            _logger.LogWarning("[Ntfy] Notify failed: {Status} {Body}", response.StatusCode, responseBody);
        }
        return response.IsSuccessStatusCode;
    }

    /// <summary>
    /// Custom script hook in the arr tradition: runs the configured
    /// executable with the event details passed as SPORTARR_* environment
    /// variables, never on the command line, so a title containing quotes
    /// can't inject arguments. Fire-and-forget with a 10-minute ceiling so
    /// a hung script never blocks the notification loop.
    /// </summary>
    /// <summary>
    /// Ceiling on custom script processes running at once, across every
    /// notification. Two is enough for a script that reacts to an import and
    /// keeps a bulk operation from forking one process per file.
    /// </summary>
    private static readonly SemaphoreSlim ScriptConcurrency = new(2, 2);

    /// <summary>
    /// Most files a custom script gets as separate variables. A league delete
    /// can remove thousands of files, and the process environment has a size
    /// limit. SPORTARR_DELETEDFILES_COUNT still gives the full number.
    /// </summary>
    internal const int CustomScriptDeletedFileLimit = 100;

    private bool RunCustomScript(Dictionary<string, JsonElement> config, string title, string message, NotificationTrigger trigger, NotificationEventData? data)
    {
        var scriptPath = GetConfigString(config, "scriptPath");
        if (string.IsNullOrEmpty(scriptPath))
        {
            _logger.LogWarning("[CustomScript] No script path configured");
            return false;
        }
        if (!File.Exists(scriptPath))
        {
            _logger.LogWarning("[CustomScript] Script not found: {Path}", scriptPath);
            return false;
        }

        var psi = BuildCustomScriptStartInfo(config, scriptPath, title, message, trigger, data);

        _ = Task.Run(async () =>
        {
            // Bound how many scripts run at once. This is fire and forget, so
            // a bulk import or a season rename fired one notification per file
            // and each one forked its own process, hundreds at a time, every
            // one of them free to run for the full ten minute ceiling. Waiting
            // tasks are cheap; waiting processes are not.
            await ScriptConcurrency.WaitAsync();
            try
            {
                using var process = Process.Start(psi);
                if (process == null) return;

                // Both pipes are redirected, so they must be drained or a
                // script writing more than the pipe buffer would block and
                // never exit.
                var drain = Task.WhenAll(
                    process.StandardOutput.ReadToEndAsync(),
                    process.StandardError.ReadToEndAsync());

                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                try
                {
                    await process.WaitForExitAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                    _logger.LogWarning("[CustomScript] {Path} exceeded the 10-minute ceiling and was killed", scriptPath);
                    return;
                }

                await drain;
                _logger.LogInformation("[CustomScript] {Path} exited with code {Code} for {Trigger}",
                    scriptPath, process.ExitCode, trigger);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[CustomScript] {Path} failed", scriptPath);
            }
            finally
            {
                ScriptConcurrency.Release();
            }
        });

        return true;
    }

    /// <summary>
    /// Builds the ProcessStartInfo for a custom script invocation. Event
    /// details are passed as SPORTARR_* environment variables, never on the
    /// command line, so a title containing quotes can't inject arguments.
    /// Shared by the fire-and-forget notification path and the synchronous
    /// test path so the two can't drift.
    /// </summary>
    internal ProcessStartInfo BuildCustomScriptStartInfo(
        Dictionary<string, JsonElement> config,
        string scriptPath,
        string title,
        string message,
        NotificationTrigger trigger,
        NotificationEventData? data)
    {
        var psi = new ProcessStartInfo
        {
            FileName = scriptPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        var arguments = GetConfigString(config, "arguments");
        if (!string.IsNullOrEmpty(arguments))
        {
            foreach (var arg in arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                psi.ArgumentList.Add(arg);
            }
        }

        psi.Environment["SPORTARR_EVENT_TYPE"] = trigger.ToString();
        psi.Environment["SPORTARR_TITLE"] = title;
        psi.Environment["SPORTARR_MESSAGE"] = message;
        if (data != null)
        {
            foreach (var (key, value) in data.ToDictionary(CustomScriptDeletedFileLimit))
            {
                psi.Environment[$"SPORTARR_{key.ToUpperInvariant()}"] = value?.ToString() ?? "";
            }
        }

        return psi;
    }

    /// <summary>
    /// Test-button path for custom scripts: runs the script synchronously
    /// with Test event variables and reports the exit code (plus stderr on
    /// failure) so misconfigurations surface in the UI immediately.
    /// </summary>
    private async Task<(bool Success, string Message)> TestCustomScriptAsync(Dictionary<string, JsonElement> config)
    {
        var scriptPath = GetConfigString(config, "scriptPath");
        if (string.IsNullOrEmpty(scriptPath))
        {
            return (false, "No script path configured");
        }
        if (!File.Exists(scriptPath))
        {
            return (false, $"Script not found: {scriptPath}");
        }

        var psi = BuildCustomScriptStartInfo(
            config, scriptPath, "Test Notification", "This is a test notification from Sportarr.", NotificationTrigger.Test, null);

        try
        {
            using var process = Process.Start(psi);
            if (process == null)
            {
                return (false, "Failed to start the script process");
            }

            // Both pipes must be drained even though only stderr is reported:
            // a script writing more than the pipe buffer to stdout would
            // otherwise block and never exit.
            var stdErrTask = process.StandardError.ReadToEndAsync();
            var stdOutTask = process.StandardOutput.ReadToEndAsync();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return (false, "Script did not finish within 60 seconds");
            }

            await stdOutTask;

            if (process.ExitCode == 0)
            {
                return (true, "Script executed successfully (exit code 0)");
            }

            var stderr = (await stdErrTask).Trim();
            if (stderr.Length > 300)
            {
                stderr = stderr[..300];
            }
            return (false, $"Script exited with code {process.ExitCode}{(stderr.Length > 0 ? $": {stderr}" : "")}");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // Typical causes: no execute permission, missing shebang/interpreter.
            return (false, $"Could not execute script: {ex.Message}. Check the file is executable (chmod +x) and has a valid shebang line.");
        }
    }

    private bool ShouldSendForTrigger(Dictionary<string, JsonElement> config, NotificationTrigger trigger)
    {
        // An upgrade IS an import, so consumers subscribed to imports (the
        // media-server refreshers especially) must see upgrades too;
        // enabling only onUpgrade narrows to upgrade imports specifically.
        if (trigger == NotificationTrigger.OnUpgrade)
        {
            return IsTriggerEnabled(config, "onUpgrade") || IsTriggerEnabled(config, "onDownload");
        }

        var fieldName = trigger switch
        {
            NotificationTrigger.OnGrab => "onGrab",
            NotificationTrigger.OnDownload => "onDownload",
            NotificationTrigger.OnUpgrade => "onUpgrade",
            NotificationTrigger.OnRename => "onRename",
            NotificationTrigger.OnEventAdded => "onEventAdded",
            NotificationTrigger.OnEventDelete => "onEventDelete",
            NotificationTrigger.OnEventFileDelete => "onEventFileDelete",
            NotificationTrigger.OnEventFileDeleteForUpgrade => "onEventFileDeleteForUpgrade",
            NotificationTrigger.OnHealthIssue => "onHealthIssue",
            NotificationTrigger.OnHealthRestored => "onHealthRestored",
            NotificationTrigger.OnApplicationUpdate => "onApplicationUpdate",
            NotificationTrigger.OnManualInteractionRequired => "onManualInteractionRequired",
            NotificationTrigger.OnRecordingStarted => "onRecordingStarted",
            NotificationTrigger.OnRecordingCompleted => "onRecordingCompleted",
            NotificationTrigger.OnRecordingFailed => "onRecordingFailed",
            NotificationTrigger.OnEpgSyncCompleted => "onEpgSyncCompleted",
            NotificationTrigger.OnEventUnrecorded => "onEventUnrecorded",
            NotificationTrigger.Test => null, // Always send test notifications
            _ => null
        };

        if (fieldName == null) return true;

        return IsTriggerEnabled(config, fieldName);
    }

    private static bool IsTriggerEnabled(Dictionary<string, JsonElement> config, string fieldName)
        => config.TryGetValue(fieldName, out var value) && value.ValueKind == JsonValueKind.True;

    private string GetConfigString(Dictionary<string, JsonElement> config, string key, string defaultValue = "")
    {
        return config.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? defaultValue
            : defaultValue;
    }

    private int GetConfigInt(Dictionary<string, JsonElement> config, string key, int defaultValue = 0)
    {
        if (!config.TryGetValue(key, out var value)) return defaultValue;
        return value.ValueKind == JsonValueKind.Number ? value.GetInt32() : defaultValue;
    }

    /// <summary>
    /// Reads the address of a generic webhook connection. The settings page
    /// saves it as "webhook". A connection created through the compatible API
    /// can carry it under another field name, so those names count too.
    /// </summary>
    internal static string GetWebhookAddress(Dictionary<string, JsonElement> config)
    {
        foreach (var name in new[] { "webhook", "url", "webhookUrl" })
        {
            foreach (var (key, value) in config)
            {
                if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase) &&
                    value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    return value.GetString()!;
                }
            }
        }
        return string.Empty;
    }

    #region Discord

    private async Task<bool> SendDiscordAsync(Dictionary<string, JsonElement> config, string title, string message)
    {
        var webhook = GetConfigString(config, "webhook");
        var username = GetConfigString(config, "username", "Sportarr");

        if (string.IsNullOrEmpty(webhook))
        {
            _logger.LogWarning("Discord webhook URL not configured");
            return false;
        }

        var payload = new
        {
            username,
            embeds = new[]
            {
                new
                {
                    title,
                    description = message,
                    color = 0xDC2626 // Red color matching Sportarr theme
                }
            }
        };

        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(webhook, content);

        return response.IsSuccessStatusCode;
    }

    #endregion

    #region Telegram

    private async Task<bool> SendTelegramAsync(Dictionary<string, JsonElement> config, string title, string message)
    {
        var token = GetConfigString(config, "token");
        var chatId = GetConfigString(config, "chatId");

        if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(chatId))
        {
            _logger.LogWarning("Telegram bot token or chat ID not configured");
            return false;
        }

        var url = $"https://api.telegram.org/bot{token}/sendMessage";
        var payload = new
        {
            chat_id = chatId,
            text = $"*{EscapeMarkdown(title)}*\n\n{EscapeMarkdown(message)}",
            parse_mode = "MarkdownV2"
        };

        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(url, content);

        return response.IsSuccessStatusCode;
    }

    private static string EscapeMarkdown(string text)
    {
        // MarkdownV2 reads a backslash as an escape, so backslashes are escaped first.
        return text
            .Replace("\\", "\\\\")
            .Replace("_", "\\_")
            .Replace("*", "\\*")
            .Replace("[", "\\[")
            .Replace("]", "\\]")
            .Replace("(", "\\(")
            .Replace(")", "\\)")
            .Replace("~", "\\~")
            .Replace("`", "\\`")
            .Replace(">", "\\>")
            .Replace("#", "\\#")
            .Replace("+", "\\+")
            .Replace("-", "\\-")
            .Replace("=", "\\=")
            .Replace("|", "\\|")
            .Replace("{", "\\{")
            .Replace("}", "\\}")
            .Replace(".", "\\.")
            .Replace("!", "\\!");
    }

    #endregion

    #region Pushover

    private async Task<bool> SendPushoverAsync(Dictionary<string, JsonElement> config, string title, string message)
    {
        var userKey = GetConfigString(config, "userKey");
        var apiToken = GetConfigString(config, "apiToken");
        var devices = GetConfigString(config, "devices");
        var priority = GetConfigInt(config, "priority", 0);
        var sound = GetConfigString(config, "sound", "pushover");
        var retry = GetConfigInt(config, "retry", 60);
        var expire = GetConfigInt(config, "expire", 3600);

        if (string.IsNullOrEmpty(userKey) || string.IsNullOrEmpty(apiToken))
        {
            _logger.LogWarning("Pushover user key or API token not configured");
            return false;
        }

        var formData = new List<KeyValuePair<string, string>>
        {
            new("token", apiToken),
            new("user", userKey),
            new("title", title),
            new("message", message),
            new("priority", priority.ToString()),
            new("sound", sound)
        };

        // Add device targeting if specified
        if (!string.IsNullOrEmpty(devices))
        {
            formData.Add(new("device", devices));
        }

        // Emergency priority requires retry and expire parameters
        if (priority == 2)
        {
            formData.Add(new("retry", Math.Max(30, retry).ToString()));
            formData.Add(new("expire", Math.Min(10800, expire).ToString()));
        }

        var content = new FormUrlEncodedContent(formData);
        using var response = await _httpClient.PostAsync("https://api.pushover.net/1/messages.json", content);

        if (!response.IsSuccessStatusCode)
        {
            var responseBody = await response.Content.ReadAsStringAsync();
            _logger.LogWarning("Pushover API returned {StatusCode}: {Response}", response.StatusCode, responseBody);
        }

        return response.IsSuccessStatusCode;
    }

    #endregion

    #region Slack

    private async Task<bool> SendSlackAsync(Dictionary<string, JsonElement> config, string title, string message)
    {
        var webhook = GetConfigString(config, "webhook");
        var username = GetConfigString(config, "username", "Sportarr");
        var channel = GetConfigString(config, "channel");

        if (string.IsNullOrEmpty(webhook))
        {
            _logger.LogWarning("Slack webhook URL not configured");
            return false;
        }

        var payload = new Dictionary<string, object>
        {
            ["username"] = username,
            ["attachments"] = new[]
            {
                new Dictionary<string, object>
                {
                    ["fallback"] = $"{title}: {message}",
                    ["color"] = "#DC2626",
                    ["title"] = title,
                    ["text"] = message
                }
            }
        };

        if (!string.IsNullOrEmpty(channel))
        {
            payload["channel"] = channel;
        }

        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(webhook, content);

        return response.IsSuccessStatusCode;
    }

    #endregion

    #region Webhook

    private async Task<bool> SendWebhookAsync(Dictionary<string, JsonElement> config, string title, string message, NotificationTrigger trigger, NotificationEventData? data, string instanceName)
    {
        var webhook = GetWebhookAddress(config);

        if (string.IsNullOrEmpty(webhook))
        {
            _logger.LogWarning("[Webhook] URL not configured");
            return false;
        }

        var payload = BuildWebhookPayload(title, message, trigger, data, instanceName);

        // Build request with configurable method (POST or PUT)
        var method = GetConfigString(config, "method", "POST").ToUpperInvariant();
        var httpMethod = method == "PUT" ? HttpMethod.Put : HttpMethod.Post;

        _logger.LogInformation("[Webhook] Sending {Method} to {Url} (trigger: {Trigger})", method, SecretRedactor.UrlOrigin(webhook), trigger);

        var payloadJson = JsonSerializer.Serialize(payload, WebhookJsonOptions);
        _logger.LogDebug("[Webhook] Payload: {Payload}", payloadJson);

        var requestMessage = new HttpRequestMessage(httpMethod, webhook)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };

        // Basic Auth — username and/or password (password-only is allowed).
        var username = GetConfigString(config, "username");
        var password = GetConfigString(config, "password");
        if (!string.IsNullOrEmpty(username) || !string.IsNullOrEmpty(password))
        {
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{username}:{password}"));
            requestMessage.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", credentials);
            _logger.LogDebug("[Webhook] Basic Auth enabled (username: {HasUser}, password: {HasPass})",
                !string.IsNullOrEmpty(username) ? "yes" : "no", !string.IsNullOrEmpty(password) ? "yes" : "no");
        }

        // Custom headers (stored as JSON object: {"Key": "Value", ...})
        var headersJson = GetConfigString(config, "headers");
        if (!string.IsNullOrEmpty(headersJson))
        {
            try
            {
                var headers = JsonSerializer.Deserialize<Dictionary<string, string>>(headersJson);
                if (headers != null)
                {
                    foreach (var header in headers)
                    {
                        requestMessage.Headers.TryAddWithoutValidation(header.Key, header.Value);
                        // Value intentionally not logged: custom headers routinely
                        // carry auth secrets the log sanitizer can't recognize.
                        _logger.LogDebug("[Webhook] Added header: {Key}", header.Key);
                    }
                }
            }
            catch (JsonException)
            {
                _logger.LogWarning("[Webhook] Failed to parse custom headers JSON");
            }
        }

        try
        {
            using var response = await _httpClient.SendAsync(requestMessage);
            var responseBody = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation("[Webhook] Success: {StatusCode} {Reason}", (int)response.StatusCode, response.ReasonPhrase);
                _logger.LogDebug("[Webhook] Response body: {Body}", responseBody);
                return true;
            }

            _logger.LogWarning("[Webhook] Failed: {StatusCode} {Reason} - URL: {Url}", (int)response.StatusCode, response.ReasonPhrase, SecretRedactor.UrlOrigin(webhook));
            _logger.LogWarning("[Webhook] Response body: {Body}", responseBody);
            return false;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "[Webhook] HTTP request failed for {Url}: {Message}", SecretRedactor.UrlOrigin(webhook), ex.Message);
            return false;
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogError(ex, "[Webhook] Request timed out for {Url}", SecretRedactor.UrlOrigin(webhook));
            return false;
        }
    }

    // Maps Sportarr's internal notification triggers onto the eventType strings the wider
    // media-automation ecosystem uses in webhook payloads. The trigger enum names (OnDownload,
    // OnGrab, ...) are connection-setting names, not payload values: tools that consume these
    // webhooks (e.g. Autoscan) switch on "Download"/"Rename"/etc. and ignore anything else.
    private static readonly Dictionary<NotificationTrigger, string> WebhookEventTypeMap = new()
    {
        [NotificationTrigger.OnGrab] = "Grab",
        [NotificationTrigger.OnDownload] = "Download",
        [NotificationTrigger.OnUpgrade] = "Download",
        [NotificationTrigger.OnRename] = "Rename",
        [NotificationTrigger.OnEventFileDelete] = "EpisodeFileDelete",
        [NotificationTrigger.OnEventFileDeleteForUpgrade] = "EpisodeFileDelete",
        [NotificationTrigger.OnEventAdded] = "SeriesAdd",
        [NotificationTrigger.OnEventDelete] = "SeriesDelete",
        [NotificationTrigger.OnHealthIssue] = "Health",
        [NotificationTrigger.OnHealthRestored] = "Health",
        [NotificationTrigger.OnApplicationUpdate] = "ApplicationUpdate",
        [NotificationTrigger.OnManualInteractionRequired] = "ManualInteractionRequired",
        [NotificationTrigger.OnRecordingStarted] = "RecordingStarted",
        [NotificationTrigger.OnRecordingCompleted] = "RecordingCompleted",
        [NotificationTrigger.OnRecordingFailed] = "RecordingFailed",
        [NotificationTrigger.OnEpgSyncCompleted] = "EpgSyncCompleted",
        [NotificationTrigger.OnEventUnrecorded] = "EventUnrecorded",
        [NotificationTrigger.Test] = "Test"
    };

    // camelCase to match the wire format every existing consumer already
    // parses (EventId -> "eventId", FilePath -> "filePath", ...); nulls
    // omitted so a given event type's JSON only carries fields that apply
    // to it instead of a full field list padded with nulls.
    internal static readonly JsonSerializerOptions WebhookJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Builds the webhook payload in the nested v3 webhook shape (WebhookSeries/
    /// WebhookRelease/WebhookEpisodeFile/DeletedFiles) rather than a flat field list - direct
    /// feedback from an integration partner who builds against both. Series/Release/EpisodeFile/
    /// DeletedFiles are derived here, once, from NotificationEventData's flat producer-facing
    /// fields - never independently set - so they can't drift from what they mirror. Consumers
    /// ignore objects they don't recognise, so this single shape works everywhere without a
    /// per-connection toggle.
    /// </summary>
    internal static WebhookPayload BuildWebhookPayload(
        string title, string message, NotificationTrigger trigger, NotificationEventData? data, string instanceName)
    {
        var eventType = WebhookEventTypeMap.TryGetValue(trigger, out var mapped) ? mapped : trigger.ToString();

        var payload = new WebhookPayload
        {
            EventType = eventType,
            Title = title,
            Message = message,
            ApplicationUrl = "",
            InstanceName = instanceName,
            DownloadId = data?.DownloadId,
            IsUpgrade = data?.IsUpgrade,
            RenamedCount = data?.RenamedCount,
            HealthType = data?.HealthType,
            HealthLevel = data?.HealthLevel,
            PreviousVersion = data?.PreviousVersion,
            NewVersion = data?.NewVersion,
            DownloadTitle = data?.DownloadTitle,
            DownloadClient = data?.DownloadClientName,
            DownloadClientName = data?.DownloadClientName,
            Confidence = data?.Confidence,
            PendingCount = data?.PendingCount,
            RecordingId = data?.RecordingId,
            RecordingTitle = data?.RecordingTitle,
            ChannelId = data?.ChannelId,
            EpgSourceId = data?.EpgSourceId,
            EpgSourceName = data?.EpgSourceName,
            ChannelCount = data?.ChannelCount,
            ProgramCount = data?.ProgramCount,
            AutoMappedChannelCount = data?.AutoMappedChannelCount,
            CompletedAt = data?.CompletedAt
        };

        // Series: event/league/sport identity, whenever this trigger concerns a specific
        // event (or a rename batch, which has no single event but does have a covering
        // directory). Path comes from whichever file this event is actually about - Rename
        // supplies its covering directory directly since there's no single file to derive
        // it from.
        if (data != null && (data.EventId != null || data.EventTitle != null || !string.IsNullOrEmpty(data.SeriesPath)))
        {
            var seriesPath = data.SeriesPath
                ?? (data.File != null ? Path.GetDirectoryName(data.File.Path) : null)
                ?? (data.DeletedFiles is { Count: > 0 } ? Path.GetDirectoryName(data.DeletedFiles[0].Path) : null);

            payload.Series = new WebhookSeriesInfo
            {
                Id = data.EventId,
                ExternalId = data.EventExternalId,
                TsdbId = data.TsdbId,
                Title = data.EventTitle ?? "",
                Path = seriesPath,
                League = data.League,
                LeagueId = data.LeagueId,
                Sport = data.Sport
            };
        }

        // Release: Grab only - the release's own claimed quality/size, no file exists yet.
        if (data?.Indexer != null || data?.Quality != null)
        {
            payload.Release = new WebhookReleaseInfo
            {
                Quality = data?.Quality,
                Indexer = data?.Indexer,
                Size = data?.Size
            };
        }

        // EpisodeFile: Download/Upgrade only - the newly imported file.
        if (data?.File != null)
        {
            payload.EpisodeFile = new WebhookFileInfo
            {
                RelativePath = Path.GetFileName(data.File.Path),
                Path = data.File.Path,
                Quality = data.File.Quality,
                Size = data.File.Size
            };
        }

        // DeletedFiles: Upgrade's replaced file(s), or a pure delete's removed file(s) -
        // same field either way, so consumers handle "this stopped existing" one way
        // regardless of which trigger produced it.
        if (data?.DeletedFiles is { Count: > 0 } deletedFiles)
        {
            payload.DeletedFiles = deletedFiles.Select(f => new WebhookFileInfo
            {
                RelativePath = Path.GetFileName(f.Path),
                Path = f.Path,
                Quality = f.Quality,
                Size = f.Size
            }).ToList();
        }

        return payload;
    }

    #endregion

    #region Notifiarr

    // The dedicated route went live 2026-08-15 (confirmed with an
    // integration key: 200 from notifiarr.com, while nightly.notifiarr.app
    // answers 421 "api requests belong on notifiarr.com" - the nightly flag
    // lives on the account, not the API host). Users paste the
    // Sportarr integration API key from their Notifiarr profile.
    private const string NotifiarrEndpoint = "https://notifiarr.com/api/v1/notification/sportarr";

    /// <summary>
    /// Sends events directly to notifiarr.com, no Notifiarr client relay required.
    /// Reuses the same superset payload shape the Webhook provider builds so
    /// their backend gets consistent, fully-populated event data regardless
    /// of which connection type a user configures.
    /// </summary>
    private async Task<bool> SendNotifiarrAsync(Dictionary<string, JsonElement> config, string title, string message, NotificationTrigger trigger, NotificationEventData? data, string instanceName)
    {
        var apiKey = GetConfigString(config, "apiKey");

        if (string.IsNullOrEmpty(apiKey))
        {
            _logger.LogWarning("[Notifiarr] API key not configured");
            return false;
        }

        var payload = BuildWebhookPayload(title, message, trigger, data, instanceName);
        var payloadJson = JsonSerializer.Serialize(payload, WebhookJsonOptions);

        _logger.LogInformation("[Notifiarr] Sending POST to {Url} (trigger: {Trigger})", NotifiarrEndpoint, trigger);
        _logger.LogDebug("[Notifiarr] Payload: {Payload}", payloadJson);

        var requestMessage = new HttpRequestMessage(HttpMethod.Post, NotifiarrEndpoint)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        requestMessage.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);

        try
        {
            using var response = await _httpClient.SendAsync(requestMessage);
            var responseBody = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation("[Notifiarr] Success: {StatusCode} {Reason}", (int)response.StatusCode, response.ReasonPhrase);
                _logger.LogDebug("[Notifiarr] Response body: {Body}", responseBody);
                return true;
            }

            _logger.LogWarning("[Notifiarr] Failed: {StatusCode} {Reason}", (int)response.StatusCode, response.ReasonPhrase);
            _logger.LogWarning("[Notifiarr] Response body: {Body}", responseBody);
            return false;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "[Notifiarr] HTTP request failed: {Message}", ex.Message);
            return false;
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogError(ex, "[Notifiarr] Request timed out");
            return false;
        }
    }

    #endregion

    #region Email

    private async Task<bool> SendEmailAsync(Dictionary<string, JsonElement> config, string title, string message)
    {
        var server = GetConfigString(config, "server");
        var port = GetConfigInt(config, "port", 587);
        var username = GetConfigString(config, "username");
        var password = GetConfigString(config, "password");
        var from = GetConfigString(config, "from");
        var to = GetConfigString(config, "to");
        var useSsl = config.TryGetValue("useSsl", out var sslValue) && sslValue.ValueKind == JsonValueKind.True;

        if (string.IsNullOrEmpty(server) || string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to))
        {
            _logger.LogWarning("Email server, from, or to address not configured");
            return false;
        }

        try
        {
            using var client = new System.Net.Mail.SmtpClient(server, port)
            {
                EnableSsl = useSsl
            };

            if (!string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password))
            {
                client.Credentials = new System.Net.NetworkCredential(username, password);
            }

            var mailMessage = new System.Net.Mail.MailMessage(from, to, title, message)
            {
                IsBodyHtml = false
            };

            await client.SendMailAsync(mailMessage);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send email notification");
            return false;
        }
    }

    #endregion

    #region Plex

    private async Task<(bool Success, string Message)> TestMediaServerConnectionAsync(string type, Dictionary<string, JsonElement> config)
    {
        var host = GetConfigString(config, "host");
        var apiKey = GetConfigString(config, "apiKey");

        if (string.IsNullOrEmpty(host))
        {
            return (false, $"{type} host URL not configured");
        }

        if (string.IsNullOrEmpty(apiKey))
        {
            return (false, $"{type} API key not configured");
        }

        try
        {
            return type switch
            {
                "Plex" => await TestPlexConnectionAsync(host, apiKey),
                "Jellyfin" => await TestJellyfinConnectionAsync(host, apiKey),
                "Emby" => await TestEmbyConnectionAsync(host, apiKey),
                _ => (false, $"Unknown media server type: {type}")
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error testing {Type} connection", type);
            return (false, $"Connection error: {ex.Message}");
        }
    }

    private async Task<(bool Success, string Message)> TestPlexConnectionAsync(string host, string apiKey)
    {
        var client = _httpClientFactory.CreateClient();
        var url = $"{host.TrimEnd('/')}/?X-Plex-Token={apiKey}";

        using var response = await client.GetAsync(url);

        if (response.IsSuccessStatusCode)
        {
            var content = await response.Content.ReadAsStringAsync();
            var doc = XDocument.Parse(content);
            var serverName = doc.Root?.Attribute("friendlyName")?.Value ?? "Plex Server";
            var version = doc.Root?.Attribute("version")?.Value ?? "";

            // Exercise the same call the refresh path depends on, so a token
            // that can reach the server root but can't list sections fails
            // the TEST instead of failing silently on every import (the
            // issue #21 pattern: green test, dead refreshes).
            var sectionsUrl = $"{host.TrimEnd('/')}/library/sections?X-Plex-Token={apiKey}";
            using var sectionsResponse = await client.GetAsync(sectionsUrl);
            if (!sectionsResponse.IsSuccessStatusCode)
            {
                return (false, $"Connected to {serverName} but listing libraries failed ({sectionsResponse.StatusCode}) - library refresh will not work with this token");
            }

            var sectionsContent = await sectionsResponse.Content.ReadAsStringAsync();
            var sectionsDoc = XDocument.Parse(sectionsContent);
            var sectionCount = sectionsDoc.Descendants("Directory").Count();

            return (true, $"Connected to {serverName} (v{version}), {sectionCount} libraries visible");
        }

        return response.StatusCode == System.Net.HttpStatusCode.Unauthorized
            ? (false, "Authentication failed - check your Plex token")
            : (false, $"Connection failed: {response.StatusCode}");
    }

    private async Task<bool> RefreshPlexLibraryAsync(Dictionary<string, JsonElement> config, string? filePath)
    {
        var host = GetConfigString(config, "host");
        var apiKey = GetConfigString(config, "apiKey");
        // Absent means ENABLED: updating the library is the whole point of a
        // media-server connection, and configs saved by older UI builds never
        // wrote this key at all - treating absence as disabled made every
        // such connection a silent no-op (issue #21's "test works but
        // nothing refreshes").
        var updateLibrary = !config.TryGetValue("updateLibrary", out var ul) || ul.ValueKind != JsonValueKind.False;
        var usePartialScan = !config.TryGetValue("usePartialScan", out var ups) || ups.ValueKind != JsonValueKind.False;

        if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(apiKey))
        {
            _logger.LogWarning("[Plex] Host or API key not configured");
            return false;
        }

        if (!updateLibrary)
        {
            _logger.LogDebug("[Plex] Library update disabled, skipping");
            return true;
        }

        try
        {
            var client = _httpClientFactory.CreateClient();
            var baseUrl = host.TrimEnd('/');

            // Apply path mapping if configured
            var serverPath = ApplyPathMapping(filePath, config);

            // Get libraries to find matching section
            var librariesUrl = $"{baseUrl}/library/sections?X-Plex-Token={apiKey}";
            var libResponse = await client.GetAsync(librariesUrl);

            if (!libResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning("[Plex] Failed to get libraries: {Status}", libResponse.StatusCode);
                return false;
            }

            var libContent = await libResponse.Content.ReadAsStringAsync();
            var doc = XDocument.Parse(libContent);

            // Find matching library based on path
            string? sectionId = null;
            foreach (var directory in doc.Descendants("Directory"))
            {
                var libPath = directory.Element("Location")?.Attribute("path")?.Value;
                if (!string.IsNullOrEmpty(serverPath) && !string.IsNullOrEmpty(libPath) &&
                    serverPath.StartsWith(libPath, StringComparison.OrdinalIgnoreCase))
                {
                    sectionId = directory.Attribute("key")?.Value;
                    break;
                }
            }

            // If no specific section found, refresh all show/movie libraries
            if (string.IsNullOrEmpty(sectionId))
            {
                _logger.LogDebug("[Plex] No specific library section found, refreshing all libraries");
                foreach (var directory in doc.Descendants("Directory"))
                {
                    var libType = directory.Attribute("type")?.Value;
                    if (libType is "show" or "movie")
                    {
                        var id = directory.Attribute("key")?.Value;
                        if (!string.IsNullOrEmpty(id))
                        {
                            var refreshUrl = $"{baseUrl}/library/sections/{id}/refresh?X-Plex-Token={apiKey}";
                            await client.GetAsync(refreshUrl);
                        }
                    }
                }
                return true;
            }

            // Refresh specific section
            string refreshSectionUrl;
            if (!string.IsNullOrEmpty(serverPath) && usePartialScan)
            {
                // Plex's partial scan refreshes a DIRECTORY, not a file. serverPath
                // is the imported file's path, so scan its containing folder — passing
                // the file path makes Plex scan nothing and the new event never appears
                // until a manual library scan. Extract the directory without
                // Path.GetDirectoryName so a Linux server path isn't mangled when
                // Sportarr runs on Windows (and vice versa).
                var scanDir = serverPath;
                var lastSep = serverPath.LastIndexOfAny(new[] { '/', '\\' });
                if (lastSep > 0)
                {
                    scanDir = serverPath.Substring(0, lastSep);
                }

                var encodedPath = HttpUtility.UrlEncode(scanDir);
                refreshSectionUrl = $"{baseUrl}/library/sections/{sectionId}/refresh?path={encodedPath}&X-Plex-Token={apiKey}";
                _logger.LogInformation("[Plex] Triggering partial scan for section {Section} path: {Path}", sectionId, scanDir);
            }
            else
            {
                refreshSectionUrl = $"{baseUrl}/library/sections/{sectionId}/refresh?X-Plex-Token={apiKey}";
                _logger.LogInformation("[Plex] Triggering full scan for section {Section}", sectionId);
            }

            using var response = await client.GetAsync(refreshSectionUrl);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Plex] Error refreshing library");
            return false;
        }
    }

    #endregion

    #region Jellyfin

    private async Task<(bool Success, string Message)> TestJellyfinConnectionAsync(string host, string apiKey)
    {
        var client = _httpClientFactory.CreateClient();
        ConfigureJellyfinClient(client, apiKey);

        var url = $"{host.TrimEnd('/')}/System/Info";
        using var response = await client.GetAsync(url);

        if (response.IsSuccessStatusCode)
        {
            var content = await response.Content.ReadAsStringAsync();
            var info = JsonSerializer.Deserialize<JsonElement>(content);
            var serverName = info.TryGetProperty("ServerName", out var name) ? name.GetString() : "Jellyfin Server";
            var version = info.TryGetProperty("Version", out var ver) ? ver.GetString() : "";

            return (true, $"Connected to {serverName} (v{version})");
        }

        return response.StatusCode == System.Net.HttpStatusCode.Unauthorized
            ? (false, "Authentication failed - check your API key")
            : (false, $"Connection failed: {response.StatusCode}");
    }

    private static void ConfigureJellyfinClient(HttpClient client, string apiKey)
    {
        var token = apiKey.Trim()
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "MediaBrowser",
            $"Client=\"Sportarr\", Device=\"Sportarr\", DeviceId=\"sportarr\", Version=\"1\", Token=\"{token}\"");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private async Task<bool> RefreshJellyfinLibraryAsync(Dictionary<string, JsonElement> config, string? filePath)
    {
        var host = GetConfigString(config, "host");
        var apiKey = GetConfigString(config, "apiKey");
        // Absent means ENABLED: updating the library is the whole point of a
        // media-server connection, and configs saved by older UI builds never
        // wrote this key at all - treating absence as disabled made every
        // such connection a silent no-op (issue #21's "test works but
        // nothing refreshes").
        var updateLibrary = !config.TryGetValue("updateLibrary", out var ul) || ul.ValueKind != JsonValueKind.False;
        var usePartialScan = !config.TryGetValue("usePartialScan", out var ups) || ups.ValueKind != JsonValueKind.False;

        if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(apiKey))
        {
            _logger.LogWarning("[Jellyfin] Host or API key not configured");
            return false;
        }

        if (!updateLibrary)
        {
            _logger.LogDebug("[Jellyfin] Library update disabled, skipping");
            return true;
        }

        try
        {
            var client = _httpClientFactory.CreateClient();
            ConfigureJellyfinClient(client, apiKey);

            var baseUrl = host.TrimEnd('/');
            var serverPath = ApplyPathMapping(filePath, config);

            if (!string.IsNullOrEmpty(serverPath) && usePartialScan)
            {
                // Partial scan - notify about specific path change
                var payload = new
                {
                    Updates = new[]
                    {
                        new { Path = serverPath, UpdateType = "Created" }
                    }
                };

                var content = new StringContent(
                    JsonSerializer.Serialize(payload),
                    Encoding.UTF8,
                    "application/json");

                var url = $"{baseUrl}/Library/Media/Updated";
                _logger.LogInformation("[Jellyfin] Triggering partial scan for path: {Path}", serverPath);

                using var response = await client.PostAsync(url, content);
                return response.IsSuccessStatusCode;
            }
            else
            {
                // Full library refresh
                var url = $"{baseUrl}/Library/Refresh";
                _logger.LogInformation("[Jellyfin] Triggering full library refresh");

                using var response = await client.PostAsync(url, null);
                return response.IsSuccessStatusCode;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Jellyfin] Error refreshing library");
            return false;
        }
    }

    #endregion

    #region Emby

    private async Task<(bool Success, string Message)> TestEmbyConnectionAsync(string host, string apiKey)
    {
        var client = _httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Add("X-MediaBrowser-Token", apiKey);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var url = $"{host.TrimEnd('/')}/emby/System/Info";
        using var response = await client.GetAsync(url);

        if (response.IsSuccessStatusCode)
        {
            var content = await response.Content.ReadAsStringAsync();
            var info = JsonSerializer.Deserialize<JsonElement>(content);
            var serverName = info.TryGetProperty("ServerName", out var name) ? name.GetString() : "Emby Server";
            var version = info.TryGetProperty("Version", out var ver) ? ver.GetString() : "";

            return (true, $"Connected to {serverName} (v{version})");
        }

        return response.StatusCode == System.Net.HttpStatusCode.Unauthorized
            ? (false, "Authentication failed - check your API key")
            : (false, $"Connection failed: {response.StatusCode}");
    }

    private async Task<bool> RefreshEmbyLibraryAsync(Dictionary<string, JsonElement> config, string? filePath)
    {
        var host = GetConfigString(config, "host");
        var apiKey = GetConfigString(config, "apiKey");
        // Absent means ENABLED: updating the library is the whole point of a
        // media-server connection, and configs saved by older UI builds never
        // wrote this key at all - treating absence as disabled made every
        // such connection a silent no-op (issue #21's "test works but
        // nothing refreshes").
        var updateLibrary = !config.TryGetValue("updateLibrary", out var ul) || ul.ValueKind != JsonValueKind.False;
        var usePartialScan = !config.TryGetValue("usePartialScan", out var ups) || ups.ValueKind != JsonValueKind.False;

        if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(apiKey))
        {
            _logger.LogWarning("[Emby] Host or API key not configured");
            return false;
        }

        if (!updateLibrary)
        {
            _logger.LogDebug("[Emby] Library update disabled, skipping");
            return true;
        }

        try
        {
            var client = _httpClientFactory.CreateClient();
            client.DefaultRequestHeaders.Add("X-MediaBrowser-Token", apiKey);
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var baseUrl = host.TrimEnd('/');
            var serverPath = ApplyPathMapping(filePath, config);

            if (!string.IsNullOrEmpty(serverPath) && usePartialScan)
            {
                // Partial scan - notify about specific path change
                var payload = new
                {
                    Updates = new[]
                    {
                        new { Path = serverPath, UpdateType = "Created" }
                    }
                };

                var content = new StringContent(
                    JsonSerializer.Serialize(payload),
                    Encoding.UTF8,
                    "application/json");

                var url = $"{baseUrl}/emby/Library/Media/Updated";
                _logger.LogInformation("[Emby] Triggering partial scan for path: {Path}", serverPath);

                using var response = await client.PostAsync(url, content);
                return response.IsSuccessStatusCode;
            }
            else
            {
                // Full library refresh
                var url = $"{baseUrl}/emby/Library/Refresh";
                _logger.LogInformation("[Emby] Triggering full library refresh");

                using var response = await client.PostAsync(url, null);
                return response.IsSuccessStatusCode;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Emby] Error refreshing library");
            return false;
        }
    }

    #endregion

    #region Gotify

    private async Task<bool> SendGotifyAsync(Dictionary<string, JsonElement> config, string title, string message)
    {
        var serverUrl = GetConfigString(config, "gotifyServerUrl").TrimEnd('/');
        var appToken = GetConfigString(config, "gotifyAppToken");

        if (string.IsNullOrEmpty(serverUrl) || string.IsNullOrEmpty(appToken))
        {
            _logger.LogWarning("[Gotify] Server URL or app token not configured");
            return false;
        }

        var priority = GetConfigInt(config, "gotifyPriority", 5);
        var payload = new { title, message, priority };

        var request = new HttpRequestMessage(HttpMethod.Post, $"{serverUrl}/message?token={Uri.EscapeDataString(appToken)}")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

        using var response = await _httpClient.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            var responseBody = await response.Content.ReadAsStringAsync();
            _logger.LogWarning("[Gotify] Notify failed: {Status} {Body}", response.StatusCode, responseBody);
        }
        return response.IsSuccessStatusCode;
    }

    #endregion

    #region Join

    /// <summary>
    /// Join (joaoapps) push. A bare GET with the API key and device id as
    /// query params - no request body, matching Join's own API shape.
    /// Empty deviceId means "all of the user's devices" per Join's API.
    /// </summary>
    private async Task<bool> SendJoinAsync(Dictionary<string, JsonElement> config, string title, string message)
    {
        var apiKey = GetConfigString(config, "joinApiKey");
        if (string.IsNullOrEmpty(apiKey))
        {
            _logger.LogWarning("[Join] API key not configured");
            return false;
        }

        var deviceId = GetConfigString(config, "joinDeviceId");
        var url = $"https://joinjoaomgcd.appspot.com/_ah/api/messaging/v1/sendPush" +
            $"?apikey={Uri.EscapeDataString(apiKey)}" +
            $"&title={Uri.EscapeDataString(title)}" +
            $"&text={Uri.EscapeDataString(message)}";
        if (!string.IsNullOrEmpty(deviceId))
        {
            url += $"&deviceId={Uri.EscapeDataString(deviceId)}";
        }

        using var response = await _httpClient.GetAsync(url);
        if (!response.IsSuccessStatusCode)
        {
            var responseBody = await response.Content.ReadAsStringAsync();
            _logger.LogWarning("[Join] Notify failed: {Status} {Body}", response.StatusCode, responseBody);
            return false;
        }

        // Join returns 200 with a JSON body carrying its own success flag
        // even on a bad API key, so a 200 alone isn't proof of delivery.
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
        {
            var errorMessage = doc.RootElement.TryGetProperty("errorMessage", out var err) ? err.GetString() : "unknown error";
            _logger.LogWarning("[Join] Notify rejected: {Error}", errorMessage);
            return false;
        }

        return true;
    }

    #endregion

    #region Mattermost

    private async Task<bool> SendMattermostAsync(Dictionary<string, JsonElement> config, string title, string message)
    {
        var webhook = GetConfigString(config, "mattermostWebhook");
        var username = GetConfigString(config, "username", "Sportarr");
        var channel = GetConfigString(config, "channel");

        if (string.IsNullOrEmpty(webhook))
        {
            _logger.LogWarning("[Mattermost] Webhook URL not configured");
            return false;
        }

        var payload = new Dictionary<string, object>
        {
            ["username"] = username,
            ["text"] = $"**{title}**\n{message}"
        };

        if (!string.IsNullOrEmpty(channel))
        {
            payload["channel"] = channel;
        }

        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(webhook, content);

        if (!response.IsSuccessStatusCode)
        {
            var responseBody = await response.Content.ReadAsStringAsync();
            _logger.LogWarning("[Mattermost] Notify failed: {Status} {Body}", response.StatusCode, responseBody);
        }
        return response.IsSuccessStatusCode;
    }

    #endregion

    #region Pushbullet

    private async Task<bool> SendPushbulletAsync(Dictionary<string, JsonElement> config, string title, string message)
    {
        var apiKey = GetConfigString(config, "pushbulletApiKey");
        if (string.IsNullOrEmpty(apiKey))
        {
            _logger.LogWarning("[Pushbullet] API key not configured");
            return false;
        }

        var deviceIden = GetConfigString(config, "pushbulletDeviceIden");
        var payload = new Dictionary<string, object>
        {
            ["type"] = "note",
            ["title"] = title,
            ["body"] = message
        };
        if (!string.IsNullOrEmpty(deviceIden))
        {
            payload["device_iden"] = deviceIden;
        }

        var request = new HttpRequestMessage(HttpMethod.Post, "https://api.pushbullet.com/v2/pushes")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Access-Token", apiKey);

        using var response = await _httpClient.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            var responseBody = await response.Content.ReadAsStringAsync();
            _logger.LogWarning("[Pushbullet] Notify failed: {Status} {Body}", response.StatusCode, responseBody);
        }
        return response.IsSuccessStatusCode;
    }

    #endregion

    #region SimplePush

    private async Task<bool> SendSimplePushAsync(Dictionary<string, JsonElement> config, string title, string message)
    {
        var apiKey = GetConfigString(config, "simplePushApiKey");
        if (string.IsNullOrEmpty(apiKey))
        {
            _logger.LogWarning("[SimplePush] API key not configured");
            return false;
        }

        var formData = new List<KeyValuePair<string, string>>
        {
            new("key", apiKey),
            new("title", title),
            new("msg", message)
        };

        var content = new FormUrlEncodedContent(formData);
        using var response = await _httpClient.PostAsync("https://api.simplepush.io/send", content);

        if (!response.IsSuccessStatusCode)
        {
            var responseBody = await response.Content.ReadAsStringAsync();
            _logger.LogWarning("[SimplePush] Notify failed: {Status} {Body}", response.StatusCode, responseBody);
        }
        return response.IsSuccessStatusCode;
    }

    #endregion

    #region Kodi

    /// <summary>
    /// Kodi Connect: GUI popup + VideoLibrary.Scan/Clean over Kodi's JSON-RPC
    /// API. It keeps the standard Kodi connect behavior, including the
    /// gotchas: "Always Update" means "don't check if a video is playing
    /// first," not "force a full rescan," and VideoLibrary.Clean has no
    /// path-scoped form in Kodi's API - it always sweeps the whole library.
    /// </summary>
    private async Task<bool> SendKodiAsync(Dictionary<string, JsonElement> config, string title, string message, NotificationTrigger trigger, string? filePath)
    {
        var host = GetConfigString(config, "host");
        if (string.IsNullOrEmpty(host))
        {
            _logger.LogWarning("[Kodi] Host not configured");
            return false;
        }

        var (client, baseUrl) = BuildKodiClient(config, host);
        var overallSuccess = true;

        // A rename does not pop the GUI notification. It runs a silent
        // library update only, so a renamer run does not spam a
        // notification popup.
        var notify = trigger != NotificationTrigger.OnRename
            && (!config.TryGetValue("notify", out var nv) || nv.ValueKind != JsonValueKind.False);
        if (notify)
        {
            var displayTime = Math.Max(GetConfigInt(config, "displayTime", 5), 2);
            overallSuccess &= await CallKodiJsonRpcAsync(client, baseUrl, "GUI.ShowNotification", new
            {
                title,
                message,
                displaytime = displayTime * 1000
            });
        }

        var isLibraryTrigger = trigger is NotificationTrigger.OnDownload or NotificationTrigger.OnUpgrade
            or NotificationTrigger.OnRename or NotificationTrigger.OnEventFileDelete or NotificationTrigger.OnEventFileDeleteForUpgrade;

        // Absent means ENABLED, matching the Plex/Jellyfin/Emby refreshers'
        // "absence = enabled" convention (issue #21's "test works but
        // nothing refreshes" applies here just the same).
        var updateLibrary = !config.TryGetValue("updateLibrary", out var ul) || ul.ValueKind != JsonValueKind.False;

        if (isLibraryTrigger && updateLibrary)
        {
            var alwaysUpdate = IsTriggerEnabled(config, "alwaysUpdate");
            var videoPlaying = !alwaysUpdate && await IsKodiPlayingVideoAsync(client, baseUrl);

            if (videoPlaying)
            {
                _logger.LogDebug("[Kodi] A video is playing and Always Update is off, skipping scan/clean this cycle");
            }
            else
            {
                var mappedPath = ApplyPathMapping(filePath, config);
                var scanDir = string.IsNullOrEmpty(mappedPath) ? null : Path.GetDirectoryName(mappedPath.Replace('\\', '/'));

                object scanParams = string.IsNullOrEmpty(scanDir) ? new { } : new { directory = scanDir };
                overallSuccess &= await CallKodiJsonRpcAsync(client, baseUrl, "VideoLibrary.Scan", scanParams);

                if (IsTriggerEnabled(config, "cleanLibrary"))
                {
                    _logger.LogInformation("[Kodi] Running VideoLibrary.Clean - Kodi's API has no path-scoped clean, this sweeps the whole library");
                    overallSuccess &= await CallKodiJsonRpcAsync(client, baseUrl, "VideoLibrary.Clean", new { });
                }
            }
        }

        return overallSuccess;
    }

    private async Task<(bool Success, string Message)> TestKodiConnectionAsync(Dictionary<string, JsonElement> config)
    {
        var host = GetConfigString(config, "host");
        if (string.IsNullOrEmpty(host))
        {
            return (false, "Kodi host not configured");
        }

        var (client, baseUrl) = BuildKodiClient(config, host);

        try
        {
            using var response = await client.SendAsync(BuildKodiJsonRpcRequest(baseUrl, "JSONRPC.Version", null));

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                return (false, "Authentication failed - check the username and password");
            }

            if (!response.IsSuccessStatusCode)
            {
                return (false, $"Connection failed: {response.StatusCode}. Confirm 'Allow remote control via HTTP' is enabled in Kodi under Settings > Services > Control.");
            }

            var body = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("result", out var result) &&
                result.TryGetProperty("version", out var version) &&
                version.TryGetProperty("major", out var major) &&
                version.TryGetProperty("minor", out var minor))
            {
                return (true, $"Connected to Kodi (JSON-RPC v{major.GetInt32()}.{minor.GetInt32()})");
            }

            return (true, "Connected to Kodi");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (false, $"Could not reach Kodi at {host} - {ex.Message}. Confirm 'Allow remote control via HTTP' is enabled in Kodi under Settings > Services > Control.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Kodi] Error testing connection");
            return (false, $"Error: {ex.Message}");
        }
    }

    private (HttpClient Client, string BaseUrl) BuildKodiClient(Dictionary<string, JsonElement> config, string host)
    {
        var port = GetConfigInt(config, "kodiPort", 8080);
        var urlBase = GetConfigString(config, "kodiUrlBase", "/jsonrpc");
        if (!urlBase.StartsWith('/')) urlBase = "/" + urlBase;
        var useSsl = IsTriggerEnabled(config, "useSsl");
        var baseUrl = $"{(useSsl ? "https" : "http")}://{host}:{port}{urlBase}";

        var client = _httpClientFactory.CreateClient();
        var username = GetConfigString(config, "username");
        var password = GetConfigString(config, "password");
        if (!string.IsNullOrEmpty(username) || !string.IsNullOrEmpty(password))
        {
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }

        return (client, baseUrl);
    }

    private static HttpRequestMessage BuildKodiJsonRpcRequest(string url, string method, object? jsonRpcParams)
    {
        return new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                method,
                @params = jsonRpcParams,
                id = 1
            }), Encoding.UTF8, "application/json")
        };
    }

    private async Task<bool> CallKodiJsonRpcAsync(HttpClient client, string url, string method, object jsonRpcParams)
    {
        try
        {
            using var response = await client.SendAsync(BuildKodiJsonRpcRequest(url, method, jsonRpcParams));
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync();
                _logger.LogWarning("[Kodi] {Method} failed: {Status} {Body}", method, response.StatusCode, body);
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Kodi] {Method} failed", method);
            return false;
        }
    }

    private async Task<bool> IsKodiPlayingVideoAsync(HttpClient client, string url)
    {
        try
        {
            using var response = await client.SendAsync(BuildKodiJsonRpcRequest(url, "Player.GetActivePlayers", null));
            if (!response.IsSuccessStatusCode) return false;

            var body = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (var player in result.EnumerateArray())
            {
                if (player.TryGetProperty("type", out var type) && type.GetString() == "video")
                {
                    return true;
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Kodi] Could not check active players, proceeding with scan/clean");
            return false;
        }
    }

    #endregion

    #region Path Mapping

    /// <summary>
    /// Apply path mapping from configuration (pathMapFrom -> pathMapTo)
    /// </summary>
    private string? ApplyPathMapping(string? filePath, Dictionary<string, JsonElement> config)
    {
        if (string.IsNullOrEmpty(filePath))
        {
            return filePath;
        }

        var pathMapFrom = GetConfigString(config, "pathMapFrom");
        var pathMapTo = GetConfigString(config, "pathMapTo");

        if (string.IsNullOrEmpty(pathMapFrom) || string.IsNullOrEmpty(pathMapTo))
        {
            return filePath;
        }

        var fromPath = pathMapFrom.TrimEnd('/', '\\');
        var toPath = pathMapTo.TrimEnd('/', '\\');

        // Normalize path separators for comparison
        var normalizedLocal = filePath.Replace('\\', '/');
        var normalizedFrom = fromPath.Replace('\\', '/');

        if (normalizedLocal.StartsWith(normalizedFrom, StringComparison.OrdinalIgnoreCase))
        {
            var relativePath = normalizedLocal.Substring(normalizedFrom.Length);
            var mappedPath = toPath + relativePath;

            _logger.LogDebug("Mapped path: {Local} -> {Server}", filePath, mappedPath);
            return mappedPath;
        }

        return filePath;
    }

    #endregion
}

/// <summary>
/// Types of notification triggers
/// </summary>
public enum NotificationTrigger
{
    OnGrab,
    OnDownload,
    OnUpgrade,
    OnRename,
    OnEventAdded,
    OnEventDelete,
    OnEventFileDelete,
    OnEventFileDeleteForUpgrade,
    OnHealthIssue,
    OnHealthRestored,
    OnApplicationUpdate,
    OnManualInteractionRequired,
    OnRecordingStarted,
    OnRecordingCompleted,
    OnRecordingFailed,
    OnEpgSyncCompleted,
    OnEventUnrecorded,
    Test
}

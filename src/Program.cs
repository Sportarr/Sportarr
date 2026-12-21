using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Sportarr.Api.Constants;
using Sportarr.Api.Data;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Models;
using Sportarr.Api.Models.Metadata;
using Sportarr.Api.Models.Requests;
using Sportarr.Api.Services;
using Sportarr.Api.Middleware;
using Sportarr.Api.Helpers;
using Sportarr.Api.Health;
using Sportarr.Api.Startup;
using Serilog;
using Serilog.Events;
using System.Text.Json;
using Polly;
using Polly.Extensions.Http;
using System.Runtime.InteropServices;
#if WINDOWS
using Sportarr.Windows;
using System.Windows.Forms;
#endif

// Use system SQLite library instead of bundled e_sqlite3 (avoids "invalid opcode" on older CPUs)
SQLitePCL.Batteries_V2.Init();

// Windows single-instance guard. A leftover Windows service (or a tray
// instance) still running while the user launches from the Start Menu
// makes the second copy silently fight the first over the SQLite database
// - the classic symptom is hanging at "Applying database migrations" with
// empty logs. Windows-only: on Linux, multiple intentional instances
// (separate containers/data dirs) are a supported setup.
System.Threading.Mutex? singleInstanceMutex = null;

// Another instance owns the database (usually the Windows service). For a
// double-click launch that is not really an error - the user just wants
// Sportarr open - so take them to the running instance's web UI and keep the
// console visible long enough to read why. Non-interactive launches (the
// service itself, scripts) exit immediately.
static void ExitBecauseAlreadyRunning(params string[] reasonLines)
{
    foreach (var line in reasonLines)
    {
        Console.WriteLine(line);
    }

    bool interactive;
    try { interactive = Environment.UserInteractive && !Console.IsInputRedirected; }
    catch { interactive = false; }

    if (interactive)
    {
        const string url = "http://localhost:1867";
        Console.WriteLine($"[Sportarr] The running instance is serving the web interface - opening {url} in your browser.");
        Console.WriteLine("[Sportarr] (If you changed Sportarr's port, adjust the address in the browser.)");
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // No default browser handler - the printed URL still tells the user where to go.
        }
        Console.WriteLine("[Sportarr] This window closes in 15 seconds.");
        System.Threading.Thread.Sleep(TimeSpan.FromSeconds(15));
    }

    Environment.Exit(1);
}

if (OperatingSystem.IsWindows())
{
    try
    {
        singleInstanceMutex = new System.Threading.Mutex(true, @"Global\Sportarr.SingleInstance", out var isFirstInstance);
        if (!isFirstInstance)
        {
            ExitBecauseAlreadyRunning(
                "[Sportarr] Another Sportarr instance is already running on this machine.",
                "[Sportarr] It is usually the Sportarr Windows service (services.msc), a system-tray icon, or another console window.");
        }
        AppDomain.CurrentDomain.ProcessExit += (_, _) => singleInstanceMutex.Dispose();
    }
    catch (UnauthorizedAccessException)
    {
        // The mutex exists but belongs to a different Windows account - the
        // usual culprit is the Sportarr Windows service (running as SYSTEM) or
        // an elevated console still holding it. Windows then refuses this
        // process access to the handle entirely. That still means another
        // instance is running.
        ExitBecauseAlreadyRunning(
            "[Sportarr] Another Sportarr instance is already running under a different Windows account.",
            "[Sportarr] It is usually the Sportarr Windows service, or a copy launched 'As Administrator'.");
    }
    catch (Exception ex)
    {
        // The guard is a convenience, not a requirement - never let it block
        // startup on exotic permission setups.
        Console.WriteLine($"[Sportarr] WARNING: Could not create the single-instance guard ({ex.Message}). Continuing without it.");
    }
}

// Set default environment variables (same as Docker sets, for consistency outside Docker)
// These can still be overridden by the user if needed
Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT",
    Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Production");
Environment.SetEnvironmentVariable("DOTNET_CLI_TELEMETRY_OPTOUT",
    Environment.GetEnvironmentVariable("DOTNET_CLI_TELEMETRY_OPTOUT") ?? "1");

// Docker-secrets convention: a FILE__<VarName> env var points at a file whose contents
// become the value of <VarName> (e.g. FILE__Sportarr__Database__Password=/run/secrets/pg_pw).
// Generic - works for any Sportarr__* secret. Must run before either WebApplication builder
// below is constructed, since each independently snapshots env vars at construction time.
// Serilog isn't wired up yet at this point, so failures go to Console rather than the logger.
foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
{
    var key = entry.Key as string;
    if (key == null || !key.StartsWith(EnvironmentVariableNames.SecretFilePrefix, StringComparison.Ordinal))
        continue;

    var targetKey = key.Substring(EnvironmentVariableNames.SecretFilePrefix.Length);
    var secretPath = entry.Value as string;
    if (string.IsNullOrWhiteSpace(secretPath))
        continue;

    try
    {
        Environment.SetEnvironmentVariable(targetKey, File.ReadAllText(secretPath).Trim());
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[Sportarr] Failed to read secret file for {targetKey} from '{secretPath}': {ex.Message}");
    }
}

// Parse command-line arguments
var runInTray = args.Contains("--tray") || args.Contains("-t");
var showHelp = args.Contains("--help") || args.Contains("-h") || args.Contains("-?");

// Parse -data argument
// Supports: -data=path, -data path, --data=path, --data path
string? dataArgPath = null;
for (int i = 0; i < args.Length; i++)
{
    var arg = args[i];
    if (arg.StartsWith("-data=", StringComparison.OrdinalIgnoreCase) ||
        arg.StartsWith("--data=", StringComparison.OrdinalIgnoreCase))
    {
        dataArgPath = arg.Substring(arg.IndexOf('=') + 1);
        break;
    }
    else if ((arg.Equals("-data", StringComparison.OrdinalIgnoreCase) ||
              arg.Equals("--data", StringComparison.OrdinalIgnoreCase)) &&
             i + 1 < args.Length)
    {
        dataArgPath = args[i + 1];
        break;
    }
}

if (showHelp)
{
    Console.WriteLine("Sportarr - Universal Sports PVR");
    Console.WriteLine();
    Console.WriteLine("Usage: Sportarr [options]");
    Console.WriteLine();
    Console.WriteLine("Options:");
    Console.WriteLine("  -data <path>  Path to store application data (config, database, logs)");
    Console.WriteLine("  --tray, -t    Start minimized to system tray (Windows only)");
    Console.WriteLine("  --help, -h    Show this help message");
    Console.WriteLine();
    Console.WriteLine("Environment Variables:");
    Console.WriteLine("  Sportarr__DataPath    Path to store data files (default: ./data)");
    Console.WriteLine("  Sportarr__ApiKey      API key for external access");
    Console.WriteLine();
    Console.WriteLine("Examples:");
    Console.WriteLine("  Sportarr -data C:\\ProgramData\\Sportarr");
    Console.WriteLine("  Sportarr -data=/config");
    Console.WriteLine();
    return;
}

// Pre-configure builder to read configuration before setting up Serilog.
// The content root is the folder the binary sits in, not the folder the
// process happened to start in, so appsettings.json is found wherever the
// app is launched from. See the note on the main builder below.
var preBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

// Configuration - get data path first so logs go in the right place
// Priority: 1) -data argument, 2) Sportarr__DataPath env var, 3) Platform default
//
// Windows:
//   If the current working directory is inside a protected location (Program Files,
//   Program Files (x86), or the Windows directory), unconditionally use
//   %ProgramData%\Sportarr. Windows does not auto-elevate items launched from the
//   Startup folder, so the app cannot rely on admin rights and must not write to
//   protected directories. Any residual ./data folder in such a location is
//   migrated to %ProgramData%\Sportarr on first run so existing users do not lose
//   data. For non-protected install locations, keep using ./data if it exists
//   (backwards compat), otherwise default to %ProgramData%\Sportarr.
//
// Non-Windows:
//   ./data relative to the current working directory (unchanged).
var apiKey = preBuilder.Configuration["Sportarr:ApiKey"] ?? Guid.NewGuid().ToString("N");
var dataPath = dataArgPath ?? preBuilder.Configuration["Sportarr:DataPath"];
var isWindowsPlatform = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
    System.Runtime.InteropServices.OSPlatform.Windows);

if (string.IsNullOrEmpty(dataPath))
{
    var cwd = Directory.GetCurrentDirectory();
    var cwdData = Path.Combine(cwd, "data");

    if (isWindowsPlatform)
    {
        var programData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Sportarr");

        // Is the CWD under a Windows protected directory?
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        bool CwdStartsWith(string prefix) =>
            !string.IsNullOrEmpty(prefix) &&
            cwd.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

        var cwdIsProtected = CwdStartsWith(programFiles)
            || CwdStartsWith(programFilesX86)
            || CwdStartsWith(windowsDir);

        if (cwdIsProtected)
        {
            // Always use ProgramData — never write inside Program Files or system32
            dataPath = programData;
        }
        else
        {
            // Non-protected install: prefer existing ./data for backwards compat,
            // otherwise default to ProgramData.
            dataPath = Directory.Exists(cwdData) ? cwdData : programData;
        }
    }
    else
    {
        dataPath = cwdData;
    }
}

Directory.CreateDirectory(dataPath);

// WINDOWS DATA RECOVERY + ACL FIX
// Users upgrading from broken versions can have data scattered across multiple
// legacy locations (install folder, system32, prior CWDs). Search the known
// candidates for a sportarr.db and recover the best one into the current
// dataPath. Also fix ACLs because admin-created files in ProgramData do NOT
// inherit Users-write by default (ProgramData only grants Users Create, not
// Modify, and new files inherit CREATOR OWNER which becomes the creating admin).
if (isWindowsPlatform)
{
    try
    {
        var cwdNow = Directory.GetCurrentDirectory();
        var legacyCandidates = new List<string>
        {
            Path.Combine(cwdNow, "data"),
            Path.Combine(AppContext.BaseDirectory, "data"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "system32", "data"),
        };

        // Also scan Program Files roots for any Sportarr*\data folder — handles
        // custom install folder names like "Sportarr-Sports".
        foreach (var root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        })
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root, "Sportarr*", SearchOption.TopDirectoryOnly))
                {
                    legacyCandidates.Add(Path.Combine(dir, "data"));
                }
            }
            catch { /* best effort */ }
        }

        // Exclude the current dataPath from legacy candidates and dedupe.
        var dataPathFull = Path.GetFullPath(dataPath);
        legacyCandidates = legacyCandidates
            .Where(p => !string.IsNullOrEmpty(p) && Directory.Exists(p))
            .Where(p => !string.Equals(Path.GetFullPath(p), dataPathFull, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Pick the legacy candidate with the largest sportarr.db.
        (string Path, long DbSize)? bestLegacy = null;
        foreach (var p in legacyCandidates)
        {
            var size = GetSportarrDbSizeBytes(p);
            if (size > 0 && (bestLegacy == null || size > bestLegacy.Value.DbSize))
            {
                bestLegacy = (p, size);
            }
        }

        var currentDbSize = GetSportarrDbSizeBytes(dataPath);

        if (bestLegacy != null)
        {
            // Auto-recover if current is empty OR legacy db is more than 2x larger.
            // The 2x heuristic catches this case: user had a real database, then a
            // broken launch created a near-empty schema-only db at the new location,
            // and we need to restore the old one. Refuses to overwrite if both dbs
            // have similar sizes (both have real data — too risky to pick).
            var shouldRecover = currentDbSize == 0 || bestLegacy.Value.DbSize > currentDbSize * 2;

            if (shouldRecover)
            {
                try
                {
                    // Back up anything currently in dataPath before overwriting.
                    if (currentDbSize > 0)
                    {
                        var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                        var currentDb = Path.Combine(dataPath, "sportarr.db");
                        var backup = Path.Combine(dataPath, $"sportarr.db.before-recovery-{timestamp}");
                        File.Copy(currentDb, backup);
                        Console.WriteLine($"[Sportarr] Backed up current database to {backup}");
                    }

                    Console.WriteLine($"[Sportarr] Recovering data from {bestLegacy.Value.Path} " +
                        $"(sportarr.db {bestLegacy.Value.DbSize / 1024} KB) to {dataPath} " +
                        $"(previous db {currentDbSize / 1024} KB)");

                    var filesCopied = CopyDirectoryRecursive(bestLegacy.Value.Path, dataPath, overwrite: true);
                    Console.WriteLine($"[Sportarr] Recovered {filesCopied} file(s). " +
                        $"The old folder at {bestLegacy.Value.Path} can be deleted manually.");
                }
                catch (Exception recEx)
                {
                    Console.WriteLine($"[Sportarr] ERROR: data recovery failed: {recEx.Message}");
                }
            }
            else
            {
                // Don't auto-overwrite a substantial existing db. Log guidance.
                Console.WriteLine($"[Sportarr] NOTE: Found legacy data at {bestLegacy.Value.Path} " +
                    $"(sportarr.db {bestLegacy.Value.DbSize / 1024} KB). " +
                    $"Current data at {dataPath} has sportarr.db {currentDbSize / 1024} KB.");
                Console.WriteLine("[Sportarr] If your imports/indexers appear missing, stop Sportarr, " +
                    "copy the old sportarr.db over the new one, and restart.");
            }
        }

        // Warn about any other stale legacy folders so the user knows they are safe to delete.
        foreach (var p in legacyCandidates)
        {
            if (bestLegacy != null && string.Equals(p, bestLegacy.Value.Path, StringComparison.OrdinalIgnoreCase))
                continue;
            Console.WriteLine($"[Sportarr] NOTE: Stale data folder at {p} is no longer used and can be deleted manually.");
        }
    }
    catch (Exception migEx)
    {
        Console.WriteLine($"[Sportarr] Warning: legacy data check failed: {migEx.Message}");
    }

    // Fix ACLs so non-admin users can write to files created by a previous
    // admin launch. Best-effort: non-admin processes cannot modify ACLs, but
    // when any admin launch happens the permissions get fixed once and stay
    // correct for future non-admin launches.
    try
    {
        if (IsRunningAsWindowsAdministrator())
        {
            Console.WriteLine("[Sportarr] Running with administrator privileges — applying ACL fixup to data directory.");
            EnsureWindowsUsersCanWrite(dataPath);
            Console.WriteLine("[Sportarr] ACL fixup complete. Future non-admin launches should work correctly.");
        }
        // Non-admin launches skip the ACL fix silently (cannot modify ACLs on
        // files owned by others). If the write test below fails because of
        // stale admin-only ACLs, the fallback to %LocalAppData% will kick in
        // and log guidance telling the user to run once as administrator.
    }
    catch (Exception aclEx)
    {
        Console.WriteLine($"[Sportarr] Note: could not adjust ACLs on {dataPath}: {aclEx.Message}");
    }
}

// Defense in depth: verify the chosen directory is actually writable. If the
// primary target is not writable on Windows (typically because an earlier
// admin run created files with admin-only ACLs), fall back to
// %LocalAppData%\Sportarr which is always writable by the current user.
try
{
    var probePath = Path.Combine(dataPath, ".sportarr-write-test");
    File.WriteAllText(probePath, "ok");
    File.Delete(probePath);
}
catch (Exception writeEx)
{
    if (isWindowsPlatform)
    {
        var localAppData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Sportarr");
        Console.WriteLine($"[Sportarr] WARNING: {dataPath} is not writable ({writeEx.Message}).");
        Console.WriteLine($"[Sportarr] Falling back to {localAppData} (per-user data directory).");
        Console.WriteLine("[Sportarr] This usually means the directory was created by an admin process. " +
            "Launch Sportarr once as administrator to fix permissions, or use -data to specify a different path.");
        dataPath = localAppData;
        Directory.CreateDirectory(dataPath);
    }
    else
    {
        Console.WriteLine($"[Sportarr] ERROR: data directory {dataPath} is not writable: {writeEx.Message}");
        Console.WriteLine("[Sportarr] Use -data <path> or set Sportarr__DataPath to a writable directory.");
        throw;
    }
}

Console.WriteLine($"[Sportarr] Data directory: {dataPath}");

// Configure Serilog with logs inside the data directory.
// This ensures logs are accessible in Docker when user maps their config volume.
var logsPath = Path.Combine(dataPath, "logs");
Directory.CreateDirectory(logsPath);
Console.WriteLine($"[Sportarr] Logs directory: {logsPath}");

// Read settings from config.xml if it exists.
// This includes log level, port, and bind address - needed before web host is built.
var configuredLogLevel = LogEventLevel.Information; // Default to Info
int port = 1867; // Default port
string bindAddress = "*"; // Default bind address
var configPath = Path.Combine(dataPath, "config.xml");
if (File.Exists(configPath))
{
    try
    {
        var configXml = System.Xml.Linq.XDocument.Load(configPath);

        // Read log level
        var logLevelElement = configXml.Root?.Element("LogLevel");
        if (logLevelElement != null)
        {
            var logLevelStr = logLevelElement.Value?.ToLower() ?? "info";
            configuredLogLevel = logLevelStr switch
            {
                "trace" => LogEventLevel.Verbose,  // Serilog uses Verbose for Trace
                "debug" => LogEventLevel.Debug,
                "info" or "information" => LogEventLevel.Information,
                "warn" or "warning" => LogEventLevel.Warning,
                "error" => LogEventLevel.Error,
                "fatal" => LogEventLevel.Fatal,
                _ => LogEventLevel.Information
            };
            Console.WriteLine($"[Sportarr] Log level from config: {logLevelStr} -> {configuredLogLevel}");
        }

        // Read port setting
        var portElement = configXml.Root?.Element("Port");
        if (portElement != null && int.TryParse(portElement.Value, out var configPort) && configPort > 0)
        {
            port = configPort;
        }

        // Read bind address setting
        var bindAddressElement = configXml.Root?.Element("BindAddress");
        if (bindAddressElement != null && !string.IsNullOrWhiteSpace(bindAddressElement.Value))
        {
            bindAddress = bindAddressElement.Value;
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[Sportarr] Warning: Could not read config.xml: {ex.Message}");
    }
}

// Environment overrides for orchestrated deployments (TrueNAS apps, compose
// stacks, anything that assigns the listen port at deploy time). Env wins
// over config.xml: the orchestrator owns the port mapping, and a UI-edited
// Port value must not silently fight it after a container recreate.
var envPort = Environment.GetEnvironmentVariable(EnvironmentVariableNames.Port);
if (!string.IsNullOrWhiteSpace(envPort))
{
    if (int.TryParse(envPort, out var parsedEnvPort) && parsedEnvPort >= 1 && parsedEnvPort <= 65535)
    {
        port = parsedEnvPort;
        Console.WriteLine($"[Sportarr] Port from {EnvironmentVariableNames.Port} environment variable: {port}");
    }
    else
    {
        Console.WriteLine($"[Sportarr] Warning: ignoring invalid {EnvironmentVariableNames.Port} value '{envPort}'");
    }
}
var envBindAddress = Environment.GetEnvironmentVariable(EnvironmentVariableNames.BindAddress);
if (!string.IsNullOrWhiteSpace(envBindAddress))
{
    bindAddress = envBindAddress.Trim();
    Console.WriteLine($"[Sportarr] Bind address from {EnvironmentVariableNames.BindAddress} environment variable: {bindAddress}");
}

Console.WriteLine($"[Sportarr] Configured to listen on {bindAddress}:{port}");

// Output template for logs (shared between console and file)
var outputTemplate = "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz}] [{Level:u3}] {Message:lj}{NewLine}{Exception}";

// Create sanitizing formatter to protect sensitive data
var sanitizingFormatter = new SanitizingTextFormatter(outputTemplate);

// Configure Serilog. The file sink is tuned to be gentle on the user's disk:
// one file per day (sportarr.txt -> sportarr_YYYYMMDD.txt), writes BUFFERED and
// flushed every few seconds instead of fsynced on every line, and a bounded
// number of files retained.
//
// This replaces an earlier config that opened the file with shared access and
// flushed to disk every second. Shared access forces a write/seek per event
// AND silently disables retainedFileCountLimit, so on a busy instance the log
// folder grew without bound (one report: ~160 files in a single day) while the
// per-second fsync hammered the drive. Sportarr runs as a single process, so it
// does not need shared access; dropping it lets retention prune old files and
// lets the sink batch writes via `buffered`.
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Is(configuredLogLevel)      // Use configured log level
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
    .MinimumLevel.Override("System", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Logger(main => main
        .Filter.ByIncludingOnly(SearchDetailLog.BelongsInMainLog)
        .WriteTo.Console(formatter: sanitizingFormatter)
        .WriteTo.File(
            formatter: sanitizingFormatter,
            path: Path.Combine(logsPath, "sportarr.txt"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 10,           // ~10 days of logs; oldest auto-pruned
            fileSizeLimitBytes: 52428800,         // 50MB safety cap before a same-day roll
            rollOnFileSizeLimit: true,
            buffered: true,                       // batch writes; flushed on the interval below
            flushToDiskInterval: TimeSpan.FromSeconds(5)))
    // Per-release search decisions go to a small separate file. Only the
    // newest files are kept. Each search also leaves a record in the app.
    .WriteTo.Logger(search => search
        .Filter.ByIncludingOnly(SearchDetailLog.IsSearchDetail)
        .WriteTo.File(
            formatter: sanitizingFormatter,
            path: Path.Combine(logsPath, SearchDetailLog.FileName),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: SearchDetailLog.RetainedFileCount,
            fileSizeLimitBytes: SearchDetailLog.FileSizeLimitBytes,
            rollOnFileSizeLimit: true,
            buffered: true,
            flushToDiskInterval: TimeSpan.FromSeconds(5)))
    .CreateLogger();

// Resolve the app's own folders from the binary, not from the folder the
// process started in. A tar.gz install launched from elsewhere left the web
// root at "<cwd>/wwwroot", which does not exist, so WebRootPath came back
// null and every request 500'd from the SPA fallback's Path.Combine.
//
// Both roots are set when the builder is made, not after. Calling
// UseWebRoot afterwards threw "The web root changed ... Changing the host
// configuration using WebApplicationBuilder.WebHost is not supported" and
// killed the app on start, which is what a systemd unit without a
// WorkingDirectory does. Running from the install folder hid it, because
// the value it set was the value already there.
var bundledWebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Directory.Exists(bundledWebRoot) ? bundledWebRoot : null,
});

// Configure Kestrel to listen on configured port and bind address from config.xml
builder.WebHost.UseUrls($"http://{bindAddress}:{port}");

// Use Serilog for all logging
builder.Host.UseSerilog();

#if WINDOWS
// Register with the Windows Service Control Manager so the SCM receives
// lifecycle signals (started / stopping). This is a no-op when the process
// is not running as a service (interactive / tray mode), so it is safe to
// call unconditionally. Without this call the SCM waits 30 seconds for a
// "running" notification that never comes, then kills the process with
// error 1053 "did not respond to the start request in a timely fashion".
if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
{
    builder.Host.UseWindowsService();
}
#endif

builder.Configuration["Sportarr:ApiKey"] = apiKey;
// Propagate the resolved data path into the DI configuration so that services
// like ConfigService (which loads/saves config.xml) use the same directory as
// the database and logs. Without this, ConfigService falls back to a
// CWD-relative "./data" path, which on Windows ends up in C:\WINDOWS\system32
// or C:\Program Files depending on how the process was launched — causing a
// split-brain where sportarr.db lives in %ProgramData%\Sportarr but config.xml
// is read/written somewhere else.
builder.Configuration["Sportarr:DataPath"] = dataPath;

builder.Services
    .AddSportarrSwagger()
    .AddSportarrCoreServices()
    .AddSportarrHttpClients()
    .AddSportarrIndexing()
    .AddSportarrFileServices()
    .AddSportarrIptv()
    .AddSportarrBackgroundServices()
    .AddSportarrValidation()
    .AddSportarrDatabase(builder.Configuration, System.IO.Path.Combine(dataPath, "sportarr.db"))
    .AddSportarrCors(builder.Environment);

Sportarr.Api.Authentication.AuthenticationBuilderExtensions.AddAppAuthentication(builder.Services);

builder.Services.AddHealthChecks().AddSportarrHealthChecks();

// SignalR serves the v3-compatible /signalr/messages hub. Bazarr and other
// v3 clients connect to it for live status. See the hub class in Hubs/.
builder.Services.AddSignalR();

var app = builder.Build();

// Tell a running update helper which process this is and that it is still
// starting. The marker goes away once the web host is ready.
if (UpdateStartupMarkers.PrepareStart(dataPath, TimeSpan.FromSeconds(20),
        underSystemd: SystemUpdateEnvironment.IsSystemdSystemService(),
        runningVersion: Sportarr.Api.Version.GetFullVersion()))
{
    Environment.Exit(1);
}
app.Lifetime.ApplicationStarted.Register(() => UpdateStartupMarkers.ClearStarting(dataPath));

// Stop any FFmpeg that is still running when the host has stopped. Under
// systemd with KillMode=process nothing else stops it.
app.Lifetime.ApplicationStopped.Register(() => app.Services.GetRequiredService<FFmpegRecorderService>().KillRemainingProcesses());

await DatabaseInitializer.InitializeAsync(app.Services);

using (var scoreScope = app.Services.CreateScope())
{
    var scored = await LibraryFileFormatScores.RescoreUnscoredAsync(
        scoreScope.ServiceProvider.GetRequiredService<SportarrDbContext>(),
        scoreScope.ServiceProvider.GetRequiredService<CustomFormatService>());
    if (scored > 0)
        app.Logger.LogInformation("Stored custom format scores for {Count} library file(s)", scored);
}

AgentInstaller.Install(dataPath, isWindowsPlatform);

// Configure middleware pipeline

// Trust X-Forwarded-* headers from the reverse proxy in front of the app
// (nginx, Traefik, Caddy, etc.) so Request.Scheme/Request.Host reflect what
// the browser actually connected to instead of the plain-HTTP hop Kestrel
// sees internally. Must run before anything that reads Scheme or the remote
// IP - notably before authentication (Secure-cookie decisions) and before
// the UrlBase/asset-rewriting block below.
//
// KnownIPNetworks/KnownProxies are cleared rather than left at ASP.NET Core's
// loopback-only default: a Dockerized deployment's proxy almost always
// reaches the app from a different container IP on the compose network, not
// 127.0.0.1, so the default would silently ignore every forwarded header.
// This mirrors how the rest of the arr ecosystem handles it - the app is
// expected to sit behind exactly one proxy the user themselves configured,
// not to be directly internet-exposed.
var forwardedHeadersOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor
        | ForwardedHeaders.XForwardedProto
        | ForwardedHeaders.XForwardedHost
};
forwardedHeadersOptions.KnownIPNetworks.Clear();
forwardedHeadersOptions.KnownProxies.Clear();
// Keep the real TCP peer before the forwarded headers replace it.
// The login limit and the proxy header trust use this address.
app.UseConnectionPeerCapture();
app.UseForwardedHeaders(forwardedHeadersOptions);

// Stop content type guessing and keep full URLs out of the Referer
// header on requests to other sites.
app.Use((context, next) =>
{
    context.Response.OnStarting(() =>
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "same-origin";
        return Task.CompletedTask;
    });
    return next(context);
});

// URL Base support for reverse proxy setups (e.g., /sportarr).
// Must be configured early in the pipeline, before routing.
//
// The normalized value is captured once at startup and reused for BOTH the
// path stripping here AND the index.html asset rewriting / initialize.json
// below, so the app can never end up half-applied. (Previously UsePathBase was
// fixed at startup while the asset rewriting re-read the config per request, so
// changing URL Base without restarting rewrote asset links to /sportarr while
// the prefix was never stripped — which broke even direct host:port access
// until a restart.) Changing URL Base therefore requires a restart, as in the
// other *arr apps; the Settings page says so.
string configuredUrlBase = "";
{
    var configService = app.Services.GetRequiredService<Sportarr.Api.Services.ConfigService>();
    var config = configService.GetConfigAsync().GetAwaiter().GetResult();
    configuredUrlBase = config.UrlBase?.Trim() ?? "";
    if (!string.IsNullOrEmpty(configuredUrlBase))
    {
        // Ensure proper formatting: starts with /, no trailing /
        if (!configuredUrlBase.StartsWith("/"))
            configuredUrlBase = "/" + configuredUrlBase;
        configuredUrlBase = configuredUrlBase.TrimEnd('/');

        Log.Information("[URL Base] Configured URL base: {UrlBase}", configuredUrlBase);

        // UsePathBase strips the URL base from incoming request paths
        // e.g., /sportarr/api/leagues becomes /api/leagues
        app.UsePathBase(configuredUrlBase);
    }
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Global exception handling - must be early in pipeline
app.UseExceptionHandling();
app.UseRequestLogging();

// Add the X-Application-Version header to all API responses. The indexer manager needs it.
app.UseVersionHeader();

// ASP.NET Core Authentication & Authorization
app.UseAuthentication();
app.UseAuthorization();
app.UseDynamicAuthentication(); // Dynamic scheme selection based on settings

// Map controller routes (for AuthenticationController)
app.MapControllers();

// Map built-in health checks endpoint (provides detailed health status)
app.MapHealthChecks("/health", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    ResponseWriter = async (context, report) =>
    {
        context.Response.ContentType = "application/json";

        // /health is public. The detail holds error text, drive names and
        // free space, so only a caller with a key or session gets it.
        if (!await IsAuthenticatedCallerAsync(context))
        {
            await context.Response.WriteAsJsonAsync(new { status = report.Status.ToString() });
            return;
        }

        var result = new
        {
            status = report.Status.ToString(),
            totalDuration = report.TotalDuration.TotalMilliseconds,
            checks = report.Entries.Select(e => new
            {
                name = e.Key,
                status = e.Value.Status.ToString(),
                duration = e.Value.Duration.TotalMilliseconds,
                description = e.Value.Description,
                data = e.Value.Data.Count > 0 ? e.Value.Data : null,
                exception = e.Value.Exception?.Message
            })
        };
        await context.Response.WriteAsJsonAsync(result);
    }
});

// Explicit routing endpoint selection before SPA middleware.
// This ensures API endpoints are matched to handlers before the SPA fallback
// middleware runs, preventing API routes from being served index.html.
app.UseRouting();

// CORS must run AFTER UseRouting so the matched endpoint's RequireCors metadata is
// visible, and before the endpoint executes. Because the app calls UseRouting()
// explicitly (which suppresses WebApplication's auto-injected routing), a UseCors()
// placed before it never applied to endpoint-scoped policies (e.g. /api/health's
// PublicProbe) — ASP.NET then rejected those requests with HTTP 400 "endpoint contains
// CORS metadata, but a middleware was not found that supports CORS".
app.UseCors();

// Per-IP rate limiting (currently applied to the login endpoint to slow brute
// force). This has to run after UseRouting for the same reason CORS does: the
// login endpoint opts in with RequireRateLimiting, and that metadata belongs to
// the matched endpoint, which does not exist yet before routing. Sitting ahead
// of it, the limiter saw no policy on any request and the login limit was never
// applied at all.
app.UseRateLimiter();

// Configure static files (UI from wwwroot)
// For URL base support, we need to inject the urlBase into index.html
// and rewrite asset paths to include the base
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? "";
    var normalizedPath = NormalizePathForUrlBase(path, configuredUrlBase);
    var endpoint = context.GetEndpoint();

    // Debug: log SPA middleware path classification
    if (path.StartsWith("/api", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/sportarr", StringComparison.OrdinalIgnoreCase))
    {
        Log.Debug("[SPA MIDDLEWARE] Path={Path}, Normalized={Normalized}, PathBase={PathBase}, UrlBase={UrlBase}, EndpointMatched={HasEndpoint}, Endpoint={Endpoint}",
            path, normalizedPath, context.Request.PathBase.Value, configuredUrlBase, endpoint != null, endpoint?.DisplayName);
    }

    // Check if this is a request that should serve index.html (SPA fallback)
    // Skip API routes, static assets, and other special endpoints
    var isApiOrAsset = normalizedPath.StartsWith("/api", StringComparison.OrdinalIgnoreCase) ||
                       normalizedPath.StartsWith("/assets", StringComparison.OrdinalIgnoreCase) ||
                       normalizedPath.StartsWith("/initialize.json", StringComparison.OrdinalIgnoreCase) ||
                       normalizedPath.StartsWith("/ping", StringComparison.OrdinalIgnoreCase) ||
                       normalizedPath.StartsWith("/health", StringComparison.OrdinalIgnoreCase) ||
                       normalizedPath.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase) ||
                       normalizedPath.Contains(".");  // Has file extension (e.g., .js, .css, .svg)

    // Serve index.html with urlBase injected and the asset paths rewritten.
    if (!isApiOrAsset && await ServeIndexHtmlAsync(context))
    {
        return;
    }

    await next();
});

// Serve the built index.html with window.Sportarr injected and the asset
// paths rewritten for the UrlBase. The SPA middleware above and the
// endpoint fallback near the end of this file both call it, so every
// document the app serves goes through the same rewrite.
async Task<bool> ServeIndexHtmlAsync(HttpContext context)
{
    // Fall back to the wwwroot beside the binary if the host did not resolve
    // a web root, so a null path can never crash the SPA fallback (see the
    // UseWebRoot note at startup).
    var webRootPath = app.Environment.WebRootPath;
    if (string.IsNullOrEmpty(webRootPath))
        webRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot");
    var indexPath = Path.Combine(webRootPath, "index.html");

    if (!File.Exists(indexPath))
    {
        return false;
    }

    var html = await File.ReadAllTextAsync(indexPath);

    // Use the startup-captured URL base so the rewritten asset paths
    // always agree with UsePathBase above (changing it needs a restart).
    var configService = context.RequestServices.GetRequiredService<Sportarr.Api.Services.ConfigService>();
    var config = await configService.GetConfigAsync();
    var urlBase = configuredUrlBase;

    // Inject the full window.Sportarr object before the first script tag,
    // regardless of whether a URL base is configured. axios.create() in the
    // frontend reads urlBase + apiRoot at module-load time, and the X-Api-Key
    // interceptor reads apiKey per request. Previously this was only injected
    // when urlBase was non-empty, so the common case (blank URL base, a
    // (sub)domain running at its own root) left window.Sportarr undefined
    // until /initialize.json resolved, racing the first React Query refetch
    // and returning auth-less requests that get rejected mid-render. Mirror
    // the /initialize.json shape so the client has a complete object before
    // any import evaluates. System.Text.Json's default HTML-safe encoder
    // escapes angle brackets, so embedding the serialized object inside a
    // script tag cannot be closed early by a value containing a literal
    // closing tag.
    // Same rule as /initialize.json: never embed the master API key in the
    // page for an unauthenticated caller when UI auth is enabled.
    var db = context.RequestServices.GetRequiredService<SportarrDbContext>();
    var exposeApiKey = await ShouldExposeApiKeyAsync(context, db);
    var initialState = new
    {
        apiRoot = "",
        apiKey = exposeApiKey ? config.ApiKey : "",
        release = Sportarr.Api.Version.GetFullVersion(),
        version = Sportarr.Api.Version.GetFullVersion(),
        instanceName = "Sportarr",
        theme = "auto",
        branch = "main",
        analytics = false,
        urlBase = urlBase,
        isProduction = !app.Environment.IsDevelopment()
    };
    var initialStateJson = JsonSerializer.Serialize(initialState);
    var urlBaseScript = $"<script>window.Sportarr = {initialStateJson};</script>";
    html = html.Replace("<script", urlBaseScript + "<script");

    // Make the built asset paths absolute and prefix them with the
    // UrlBase. The build base is './', so index.html carries relative
    // paths that a deep route would resolve against its own directory.
    html = SpaIndexHtmlRewriter.RewriteAssetPaths(html, urlBase);

    context.Response.ContentType = "text/html";
    await context.Response.WriteAsync(html);
    return true;
}

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        // index.html must always revalidate so a new build's hashed chunk names
        // are picked up on the next load - otherwise browsers (iOS Safari
        // especially) keep serving the previous UI after an update. The hashed
        // /assets/* files are immutable by construction and can cache forever.
        if (string.Equals(ctx.File.Name, "index.html", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers.CacheControl = "no-cache";
        }
        else if (ctx.Context.Request.Path.StartsWithSegments("/assets"))
        {
            ctx.Context.Response.Headers.CacheControl = "public,max-age=31536000,immutable";
        }
    }
});

// Defensive API contract: ensure unmatched API requests return JSON payloads
// rather than HTML fallback pages.
app.UseStatusCodePages(async statusCodeContext =>
{
    var context = statusCodeContext.HttpContext;
    if (context.Response.StatusCode != StatusCodes.Status404NotFound)
    {
        return;
    }

    var path = context.Request.Path.Value ?? "";
    var normalizedPath = NormalizePathForUrlBase(path, configuredUrlBase);
    if (!normalizedPath.StartsWith("/api", StringComparison.OrdinalIgnoreCase))
    {
        return;
    }

    context.Response.ContentType = "application/problem+json";
    var problem = new
    {
        type = "https://tools.ietf.org/html/rfc9110#section-15.5.5",
        title = "API endpoint not found",
        status = StatusCodes.Status404NotFound,
        detail = "The requested API endpoint was not found. Verify UrlBase/reverse-proxy path rewriting and request URL construction.",
        instance = path,
        traceId = context.TraceIdentifier,
        pathBase = context.Request.PathBase.Value,
        method = context.Request.Method
    };

    Log.Warning("[API ROUTING] Unmatched API request. Method={Method}, Path={Path}, PathBase={PathBase}, TraceId={TraceId}",
        context.Request.Method,
        context.Request.Path.Value,
        context.Request.PathBase.Value,
        context.TraceIdentifier);

    await context.Response.WriteAsJsonAsync(problem);
});

// Initialize endpoint (for frontend) - keep for SPA compatibility
app.MapGet("/initialize.json", async (HttpContext httpContext, Sportarr.Api.Services.ConfigService configService, SportarrDbContext db) =>
{
    // Get API key from config.xml (same source that authentication uses)
    var config = await configService.GetConfigAsync();
    // Use the startup-captured URL base so the value the SPA bootstraps with
    // matches the path stripping (UsePathBase). Changing it requires a restart.
    var urlBase = configuredUrlBase;
    // Only expose the master API key to callers who are allowed to have it. When UI auth
    // is enabled (forms/basic/external), an unauthenticated client must NOT be able to read
    // the key here, or it would defeat the auth the user turned on. The web UI receives the
    // key after a successful login (the session cookie authenticates this same request).
    var exposeApiKey = await ShouldExposeApiKeyAsync(httpContext, db);
    return Results.Json(new
    {
        apiRoot = "", // Empty since all API routes already start with /api
        apiKey = exposeApiKey ? config.ApiKey : "",
        release = Sportarr.Api.Version.GetFullVersion(),
        version = Sportarr.Api.Version.GetFullVersion(),
        instanceName = "Sportarr",
        theme = "auto",
        branch = "main",
        analytics = false,
        userHash = Guid.NewGuid().ToString("N")[..8],
        urlBase = urlBase,
        isProduction = !app.Environment.IsDevelopment()
    });
});

// Decide whether the master API key may be returned to the current caller.
// Safe to expose when UI auth is disabled ("none" – there is no auth boundary to defeat),
// when a reverse proxy has already authenticated the request ("external"), or when the
// request itself is already authenticated via the API key or a Forms session.
static async Task<bool> ShouldExposeApiKeyAsync(HttpContext context, SportarrDbContext db)
{
    var authMethod = "none";
    var authRequired = "disabledForLocalAddresses";
    SecuritySettings? securitySettings = null;
    var appSettings = await db.AppSettings.FirstOrDefaultAsync();
    if (appSettings != null)
    {
        try
        {
            // Normalized like the auth middleware: config.xml carries
            // PascalCase and the startup sync stores lowercase, so the
            // comparisons below only work on lowercased values.
            securitySettings = JsonSerializer.Deserialize<SecuritySettings>(appSettings.SecuritySettings);
            authMethod = (securitySettings?.AuthenticationMethod ?? "none").ToLowerInvariant();
            authRequired = (securitySettings?.AuthenticationRequired ?? "disabledForLocalAddresses").ToLowerInvariant();
        }
        catch
        {
            // Treat malformed settings as auth-enabled (fail closed) below.
            authMethod = "unknown";
        }
    }

    if (authMethod == "none")
    {
        return true;
    }

    var apiResult = await context.AuthenticateAsync("API");
    if (apiResult.Succeeded)
    {
        return true;
    }

    // External mode delegates authentication to a reverse proxy (oauth2-proxy,
    // Authelia, Authentik, ...). A browser behind the proxy has no forms session
    // and no key to send, so without this branch the UI can never obtain the key
    // and every write action fails. Mirror the middleware's trust decision: the
    // proxy's auth headers mean the request was already authenticated upstream
    // (GetExternalAuthUser reads them only from a trusted proxy peer),
    // and a direct connection without them keeps the middleware's local-address
    // allowance only while Trusted proxies is empty. /initialize.json is a public path, so this gate, not the
    // middleware, is what stands between an anonymous caller and the key.
    if (authMethod == "external")
    {
        if (!string.IsNullOrEmpty(Sportarr.Api.Middleware.DynamicAuthenticationMiddleware.GetExternalAuthUser(context, securitySettings)))
        {
            return true;
        }

        return Sportarr.Api.Middleware.DynamicAuthenticationMiddleware.ExternalLocalExemptionApplies(context, securitySettings, authRequired);
    }

    var formsResult = await context.AuthenticateAsync("Forms");
    if (formsResult.Succeeded)
    {
        return true;
    }

    // Basic auth carries its credentials on every request, so a page load
    // that got this far under Basic IS the authenticated user. This scheme
    // was never consulted here, so installs using Basic served the UI but
    // withheld the API key from it - every page rendered and every API call
    // the frontend made then failed ("API key not found in initialize data").
    // Only in Basic mode, and with the same failure limit as the middleware.
    // This path is public, so it must not become an unlimited password check.
    if (authMethod == "basic")
    {
        var (basicOutcome, _) = await Sportarr.Api.Middleware.DynamicAuthenticationMiddleware.TryBasicAsync(context);
        if (basicOutcome == Sportarr.Api.Middleware.DynamicAuthenticationMiddleware.BasicOutcome.Succeeded)
        {
            return true;
        }
    }

    // The app's forms login stores a DB-backed session id in the
    // SportarrAuth cookie rather than an ASP.NET cookie ticket, so the
    // "Forms" scheme above never succeeds for real browser sessions.
    // Validate the DB session the same way /api/auth/check does; without
    // this, a logged-in forms user never receives the API key and the UI
    // cannot make a single authenticated request.
    var sessionCookie = context.Request.Cookies["SportarrAuth"];
    if (!string.IsNullOrEmpty(sessionCookie))
    {
        var sessionService = context.RequestServices.GetRequiredService<Sportarr.Api.Services.SessionService>();
        var sessionIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var sessionUserAgent = context.Request.Headers["User-Agent"].ToString();
        var (sessionValid, _) = await sessionService.ValidateSessionAsync(
            sessionCookie, sessionIp, sessionUserAgent,
            strictIpCheck: true, strictUserAgentCheck: true);
        return sessionValid;
    }

    return false;
}

// True when the request carries a valid API key or a valid session cookie.
static async Task<bool> IsAuthenticatedCallerAsync(HttpContext context)
{
    var apiResult = await context.AuthenticateAsync("API");
    if (apiResult.Succeeded)
    {
        return true;
    }

    var sessionCookie = context.Request.Cookies["SportarrAuth"];
    if (string.IsNullOrEmpty(sessionCookie))
    {
        return false;
    }

    var sessionService = context.RequestServices.GetRequiredService<Sportarr.Api.Services.SessionService>();
    var sessionIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    var sessionUserAgent = context.Request.Headers["User-Agent"].ToString();
    var (sessionValid, _) = await sessionService.ValidateSessionAsync(
        sessionCookie, sessionIp, sessionUserAgent,
        strictIpCheck: true, strictUserAgentCheck: true);
    return sessionValid;
}

static string NormalizePathForUrlBase(string path, string configuredUrlBase)
{
    if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(configuredUrlBase))
    {
        return path;
    }

    if (path.StartsWith(configuredUrlBase + "/", StringComparison.OrdinalIgnoreCase))
    {
        return path.Substring(configuredUrlBase.Length);
    }

    if (string.Equals(path, configuredUrlBase, StringComparison.OrdinalIgnoreCase))
    {
        return "/";
    }

    return path;
}

// Health check
app.MapGet("/ping", () => Results.Ok("pong"));

app.MapAuthEndpoints();

// API: System Status
app.MapGet("/api/system/status", async (Sportarr.Api.Services.ConfigService configService, SportarrDbContext db) =>
{
    var config = await configService.GetConfigAsync();
    var isPostgres = db.Database.IsNpgsql();

    // SQLite's own version is fixed at build time (Microsoft.Data.Sqlite bundles it),
    // so "3.x" needs no live check. Postgres varies by what the user is actually
    // running against, so read it from the connection - best-effort, since a status
    // page shouldn't fail just because the version string couldn't be read.
    var databaseVersion = "3.x";
    if (isPostgres)
    {
        databaseVersion = "";
        try
        {
            await db.Database.OpenConnectionAsync();
            databaseVersion = db.Database.GetDbConnection().ServerVersion;
        }
        catch (Exception ex)
        {
            app.Logger.LogWarning(ex, "[System Status] Could not read Postgres server version");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    var status = new SystemStatus
    {
        AppName = "Sportarr",
        Version = Sportarr.Api.Version.GetFullVersion(),  // Use full 4-part version (e.g., 4.0.81.140)
        Branch = Environment.GetEnvironmentVariable("SPORTARR_BRANCH") ?? config.Branch,
        IsDebug = app.Environment.IsDevelopment(),
        IsProduction = app.Environment.IsProduction(),
        IsDocker = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true",
        DatabaseType = isPostgres ? "PostgreSQL" : "SQLite",
        DatabaseVersion = databaseVersion,
        Authentication = "apikey",
        AppData = dataPath,
        StartTime = DateTime.UtcNow,
        TimeZone = string.IsNullOrEmpty(config.TimeZone) ? TimeZoneInfo.Local.Id : config.TimeZone
    };
    return Results.Ok(status);
});

app.MapSystemStatusEndpoints();

app.MapSystemBackupEndpoints();

app.MapSystemAgentEndpoints();

app.MapSystemUpdatesEndpoint();

app.MapUpdateEndpoints();

app.MapSystemMaintenanceEndpoints();

app.MapLibraryEndpoints();

app.MapLogEndpoints(logsPath);

app.MapTaskEndpoints();

// Sportarr native API ----------------------------------------------------
app.MapEventEndpoints();
app.MapStreamEndpoints();
app.MapMetadataAgentEndpoints();
app.MapEventFileEditorEndpoints();
app.MapTagAndQualityProfileEndpoints();
app.MapCustomFormatEndpoints();
app.MapTrashGuidesEndpoints();
app.MapProfileAndListEndpoints();
app.MapTagsManagementEndpoints();
app.MapRootFolderAndNotificationEndpoints();
app.MapSettingsEndpoints();
app.MapDownloadClientEndpoints();
app.MapQueueAndImportEndpoints();
app.MapDownloadCompletionEndpoints();
app.MapHistoryEndpoints();
app.MapBlocklistAndWantedEndpoints();
app.MapIndexerEndpoints();
app.MapIptvEndpoints();
app.MapEpgEndpoints();
app.MapDvrEndpoints();
app.MapOnboardingEndpoints();
// HDHomeRun tuner emulation - lets Plex DVR / Jellyfin Live TV /
// Emby / Channels DVR auto-discover Sportarr's IPTV channels as a
// network tuner. Endpoints are at root paths (/discover.json etc.)
// per the SiliconDust HTTP API contract.
app.MapHdHomeRunEndpoints();
app.MapManualEventSearchEndpoints();
app.MapLeagueEndpoints();
app.MapFollowedTeamsAndTeamsEndpoints();
app.MapFollowedAthletesEndpoints();
app.MapEventSearchAndGrabEndpoints();
app.MapSearchHistoryEndpoints();
app.MapSearchAndCalendarEndpoints();

// Compatibility shims (see docs/API_VERSIONING.md) ----------------
// /api/v1/*: the indexer manager expects this contract.
app.MapV1ProwlarrEndpoints(dataPath);

// /api/v3/* — Decypharr/Maintainerr/ArrControl/Unpackerr expect this contract
app.MapSonarrSystemEndpoints(dataPath);
app.MapSonarrCommandEndpoints();
app.MapSonarrSeriesEndpoints();
app.MapSonarrCalendarEndpoint();
app.MapSonarrEpisodeFileEndpoints();
app.MapSonarrConfigEndpoints();
app.MapSonarrIndexerEndpoints();
app.MapSonarrDownloadClientEndpoint();
app.MapSonarrQueueEndpoints();
app.MapSonarrWantedEndpoint();
app.MapSonarrReleasePushEndpoint();

// v3-compatible SignalR hub. Bazarr opens a SignalR connection here and
// reports the instance DOWN until it succeeds, independent of the REST API,
// so without this the "Series" status stayed red even though every REST call
// worked. Reachable without the dynamic-auth gate (see IsPublicPath) because
// Bazarr's WebSocket transport passes the api key as the access_token query
// param rather than a header, and the hub carries no sensitive data.
app.MapHub<Sportarr.Api.Hubs.SonarrMessageHub>("/signalr/messages");

// Fallback to index.html for SPA routing. The middleware above skips paths
// with a file extension, so a miss like /legacy/bundle.js reaches here and
// must get the same rewritten document: the built index.html carries
// relative ./assets/ paths that would resolve against the miss's directory.
// Same no-cache rule as the direct index.html route: deep links must not
// pin an outdated bundle either.
app.MapFallback(async context =>
{
    context.Response.Headers.CacheControl = "no-cache";
    if (!await ServeIndexHtmlAsync(context))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
    }
});

Log.Information("========================================");
Log.Information("Sportarr is starting...");
Log.Information("App Version: {AppVersion}", Sportarr.Api.Version.GetFullVersion());
Log.Information("API Version: {ApiVersion}", Sportarr.Api.Version.ApiVersion);
Log.Information("Environment: {Environment}", app.Environment.EnvironmentName);
Log.Information("URL: http://localhost:1867");
Log.Information("Logs Directory: {LogsPath}", logsPath);
Log.Information("========================================");

try
{
    Log.Information("[Sportarr] Starting web host");

#if WINDOWS
    // Windows: Support system tray mode (interactive sessions only)
    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
    {
        // When running as a Windows service there is no interactive desktop:
        // Environment.UserInteractive is false, and Windows Forms will fail to
        // create windows. Skip the tray entirely and just run the web host.
        // UseWindowsService() above handles the SCM lifecycle signals.
        if (!Environment.UserInteractive)
        {
            Log.Information("[Sportarr] Running as Windows service - skipping system tray");
            await app.RunAsync();
        }
        else
        {
            // Create shutdown token that tray icon can use to signal exit
            using var appShutdown = new CancellationTokenSource();

            // A stop from inside the app, such as the built-in update, must
            // also end the tray loop below. Otherwise the process stays.
            app.Lifetime.ApplicationStopping.Register(() =>
            {
                try { appShutdown.Cancel(); } catch (ObjectDisposedException) { }
            });

            // If --tray flag is set, hide console and show tray icon
            if (runInTray)
            {
                WindowsTrayIcon.HideConsole();
                Log.Information("[Sportarr] Running in tray mode - console hidden");
            }

            // Always show tray icon on Windows interactive sessions
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetHighDpiMode(HighDpiMode.SystemAware);

            using var trayIcon = new WindowsTrayIcon(1867, appShutdown);

            // Run web host in background, tray icon on UI thread.
            // If the host fails to start (e.g. port already in use), capture the
            // exception, trigger app shutdown so the tray loop exits, and rethrow
            // it to the outer catch so the user sees a clean error instead of a
            // zombie tray icon with no web UI behind it.
            Exception? webHostFailure = null;
            var webHostTask = Task.Run(async () =>
            {
                try
                {
                    await app.RunAsync(appShutdown.Token);
                }
                catch (OperationCanceledException)
                {
                    // Expected when shutting down
                }
                catch (Exception ex)
                {
                    webHostFailure = ex;
                    appShutdown.Cancel();
                }
            });

            // Show startup notification
            trayIcon.ShowBalloon("Sportarr", "Sportarr is running on port 1867", System.Windows.Forms.ToolTipIcon.Info);

            // Run Windows Forms message loop until shutdown requested
            while (!appShutdown.Token.IsCancellationRequested)
            {
                Application.DoEvents();
                Thread.Sleep(100);
            }

            // Wait for the web host to stop fully, so that the stop handlers
            // run. Recordings get time to finish. The bound stops a hung
            // stop from keeping the process forever.
            webHostTask.Wait(TimeSpan.FromSeconds(90));

            // If the web host died on startup, rethrow so the outer catch can
            // translate it into a user-friendly error (e.g. port in use).
            if (webHostFailure != null)
            {
                throw webHostFailure;
            }
        }
    }
    else
    {
        // Non-Windows: just run normally
        await app.RunAsync();
    }
#else
    // Non-Windows build: just run normally
    app.Run();
#endif
}
// Detect the common "port already in use" crash and surface a user-friendly
// message instead of a wall of stack traces. This usually means another
// Sportarr instance is already running — e.g. the user has Sportarr set to
// launch from both a Task Scheduler entry and a Startup shortcut, and the
// second instance loses the race for the port.
catch (Exception ex) when (IsAddressInUseException(ex))
{
    var friendly =
        $"Port {port} is already in use. Another Sportarr instance is probably already running. " +
        $"Check the system tray, or Task Manager for Sportarr.exe, or any services/scheduled tasks " +
        $"that may auto-start Sportarr. You can also change the port in config.xml.";
    Console.WriteLine($"[Sportarr] ERROR: {friendly}");
    Log.Fatal("[Sportarr] {Message}", friendly);
    Log.CloseAndFlush();
    Environment.Exit(1);
}
catch (Exception ex)
{
    Log.Fatal(ex, "[Sportarr] Application terminated unexpectedly");
    throw;
}
finally
{
    Log.Information("[Sportarr] Shutting down...");
    Log.CloseAndFlush();
}

// Walks the exception chain looking for the SocketException with
// AddressAlreadyInUse, regardless of how deeply Kestrel's host pipeline wraps it.
static bool IsAddressInUseException(Exception? ex)
{
    while (ex != null)
    {
        if (ex is System.Net.Sockets.SocketException sx &&
            sx.SocketErrorCode == System.Net.Sockets.SocketError.AddressAlreadyInUse)
        {
            return true;
        }
        ex = ex.InnerException;
    }
    return false;
}

// Returns the size of sportarr.db in the given data directory, or 0 if the file
// does not exist or cannot be read. Used for choosing the best legacy data
// location to recover from.
static long GetSportarrDbSizeBytes(string dataDirectory)
{
    try
    {
        var dbPath = Path.Combine(dataDirectory, "sportarr.db");
        if (!File.Exists(dbPath)) return 0;
        return new FileInfo(dbPath).Length;
    }
    catch
    {
        return 0;
    }
}

// Recursively copies a directory tree. Returns the number of files copied.
// Skips files that cannot be read/written (best effort).
static int CopyDirectoryRecursive(string source, string destination, bool overwrite)
{
    var copied = 0;
    Directory.CreateDirectory(destination);
    foreach (var srcFile in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
    {
        try
        {
            var relative = Path.GetRelativePath(source, srcFile);
            var dstFile = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
            File.Copy(srcFile, dstFile, overwrite);
            copied++;
        }
        catch
        {
            // Skip individual files that fail — best-effort recovery
        }
    }
    return copied;
}

#if WINDOWS
// Returns true if the current Windows process is running with administrator
// privileges (elevated). Used to decide whether to attempt ACL fixups that
// require admin rights.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static bool IsRunningAsWindowsAdministrator()
{
    try
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }
    catch
    {
        return false;
    }
}
#else
static bool IsRunningAsWindowsAdministrator() => false;
#endif

#if WINDOWS
// Ensures that BUILTIN\Users has Modify permissions on the given directory and
// all files inside it. This fixes the common scenario where an admin-launched
// Sportarr created sportarr.db in %ProgramData%\Sportarr with admin-only ACLs,
// blocking subsequent non-admin launches with "readonly database" errors.
// Only attempts to modify ACLs when running as administrator — non-admin
// processes cannot change ACLs on files they do not own.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static void EnsureWindowsUsersCanWrite(string directoryPath)
{
    if (!Directory.Exists(directoryPath)) return;

    // ACL modification requires ownership or WRITE_DAC on each object.
    // Non-admin processes cannot change ACLs on files owned by another user,
    // so skip the entire operation when not elevated — it would just fail
    // silently on every file and waste startup time.
    if (!IsRunningAsWindowsAdministrator()) return;

    var usersSid = new System.Security.Principal.SecurityIdentifier(
        System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null);

    // Directory rule: inherit Modify down to all children, so new files created
    // here (by any user, including admin) will grant Users write access.
    var dirRule = new System.Security.AccessControl.FileSystemAccessRule(
        usersSid,
        System.Security.AccessControl.FileSystemRights.Modify |
            System.Security.AccessControl.FileSystemRights.Synchronize,
        System.Security.AccessControl.InheritanceFlags.ContainerInherit |
            System.Security.AccessControl.InheritanceFlags.ObjectInherit,
        System.Security.AccessControl.PropagationFlags.None,
        System.Security.AccessControl.AccessControlType.Allow);

    var dirInfo = new DirectoryInfo(directoryPath);
    var dirSecurity = dirInfo.GetAccessControl();
    dirSecurity.AddAccessRule(dirRule);
    dirInfo.SetAccessControl(dirSecurity);

    // Existing files don't retroactively inherit — walk them and add an explicit
    // Modify ACE to each. Best-effort per file.
    var fileRule = new System.Security.AccessControl.FileSystemAccessRule(
        usersSid,
        System.Security.AccessControl.FileSystemRights.Modify |
            System.Security.AccessControl.FileSystemRights.Synchronize,
        System.Security.AccessControl.InheritanceFlags.None,
        System.Security.AccessControl.PropagationFlags.None,
        System.Security.AccessControl.AccessControlType.Allow);

    foreach (var file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
    {
        try
        {
            var fi = new FileInfo(file);
            var fs = fi.GetAccessControl();
            fs.AddAccessRule(fileRule);
            fi.SetAccessControl(fs);
        }
        catch
        {
            // Best effort — skip files we can't modify
        }
    }
}
#else
// Non-Windows builds stub this out so the top-level code can call it
// unconditionally under the runtime isWindowsPlatform guard.
static void EnsureWindowsUsersCanWrite(string directoryPath)
{
    // No-op on non-Windows
}
#endif

// Make Program class accessible to integration tests
public partial class Program { }

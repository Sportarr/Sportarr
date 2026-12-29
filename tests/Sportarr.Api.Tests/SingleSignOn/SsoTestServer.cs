using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Serialization;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Authentication;
using Sportarr.Api.Data;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Middleware;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Services.SingleSignOn;
using Sportarr.Api.Startup;
using Sportarr.Api.Tests.Endpoints;
using Sportarr.Api.Validators;

namespace Sportarr.Api.Tests.SingleSignOn;

/// <summary>
/// The real gate, the real sign-in routes and the real settings routes in a
/// test server, with the made-up provider behind the HTTP clients. The
/// pipeline order is the order of Program.cs.
/// </summary>
internal sealed class SsoTestServer : IAsyncDisposable
{
    public const string PeerHeader = "X-Test-Peer";
    public const string ApiKey = "testkey";
    public const string Origin = "https://sportarr.test";

    private readonly WebApplication _app;
    private readonly string _dataPath;
    private readonly SqliteConnection? _connection;

    private readonly Hooks _hooks;

    /// <summary>
    /// Runs just before a new session row is written. A test uses it to
    /// change the settings between the two looks at the list of accounts.
    /// </summary>
    public Action? BeforeSessionSaved
    {
        get => _hooks.BeforeSessionSaved;
        set => _hooks.BeforeSessionSaved = value;
    }

    /// <summary>
    /// Runs before each write of the app to the database, with the context
    /// that writes. A test uses it to fail one write, or to let another
    /// request change a row at that moment.
    /// </summary>
    public Action<DbContext>? OnSavingChanges
    {
        get => _hooks.OnSavingChanges;
        set => _hooks.OnSavingChanges = value;
    }

    /// <summary>
    /// Runs when a request has passed the gate, before its route starts. A
    /// test uses it to know that a request has read the settings row.
    /// </summary>
    public Action<HttpContext>? AfterGate
    {
        get => _hooks.AfterGate;
        set => _hooks.AfterGate = value;
    }

    /// <summary>
    /// Runs when the app writes a log line. A test uses it to let another
    /// request save the settings at a known point of a request.
    /// </summary>
    public Action<string>? OnLogLine
    {
        get => _hooks.OnLogLine;
        set => _hooks.OnLogLine = value;
    }

    /// <summary>
    /// Runs just before a set-based update of the settings row reaches the
    /// database. Only a server on SQLite has such updates.
    /// </summary>
    public Action? BeforeSettingsRowUpdate
    {
        get => _hooks.BeforeSettingsRowUpdate;
        set => _hooks.BeforeSettingsRowUpdate = value;
    }

    public FakeProvider Provider { get; }
    public string UrlBase { get; }
    public ConcurrentQueue<string> Logs { get; }
    public HttpClient Client { get; }
    public IServiceProvider Services => _app.Services;

    private SsoTestServer(WebApplication app, string dataPath, FakeProvider provider, string urlBase, ConcurrentQueue<string> logs, Hooks hooks,
        SqliteConnection? connection)
    {
        _app = app;
        _dataPath = dataPath;
        _hooks = hooks;
        _connection = connection;
        Provider = provider;
        UrlBase = urlBase;
        Logs = logs;
        Client = app.GetTestClient();
    }

    /// <summary>
    /// An install with OpenID Connect single sign-on on, and Jane on the list.
    /// </summary>
    public static Action<Config> Oidc(FakeProvider provider, string urlBase = "", params SsoAccount[] accounts) => config =>
    {
        config.AuthenticationMethod = "sso";
        config.SsoProviderType = "oidc";
        config.SsoProviderName = "Test ID";
        config.SsoIssuer = provider.Issuer;
        config.SsoClientId = FakeProvider.ClientId;
        config.SsoClientSecret = FakeProvider.ClientSecret;
        config.SsoAppUrl = Origin + urlBase;
        config.SsoAccounts = accounts.Length > 0
            ? accounts.ToList()
            : [new SsoAccount { ProviderKey = provider.Issuer, Subject = "subject-jane", Label = "Jane Example" }];
    };

    public static Action<Config> OAuth2(FakeProvider provider) => config =>
    {
        var settings = provider.OAuth2Settings();
        config.AuthenticationMethod = "sso";
        config.SsoProviderType = "oauth2";
        config.SsoProviderName = "Octo";
        config.SsoAuthorizeUrl = settings.AuthorizeUrl;
        config.SsoTokenUrl = settings.TokenUrl;
        config.SsoUserInfoUrl = settings.UserInfoUrl;
        config.SsoIdField = settings.IdField;
        config.SsoScopes = settings.Scopes;
        config.SsoClientId = FakeProvider.ClientId;
        config.SsoClientSecret = FakeProvider.ClientSecret;
        config.SsoAppUrl = Origin;
        config.SsoAccounts = [new SsoAccount { ProviderKey = settings.ProviderKey, Subject = "583231", Label = "octocat" }];
    };

    /// <param name="sqlite">
    /// True for a real SQLite database in memory, as the app uses on disk.
    /// A test needs it when the code under test updates rows with a
    /// condition, which the plain in-memory database cannot do.
    /// </param>
    public static async Task<SsoTestServer> StartAsync(Action<Config>? configure = null, string urlBase = "", FakeProvider? provider = null,
        TimeProvider? time = null, bool sqlite = false)
    {
        provider ??= new FakeProvider();
        var dataPath = Path.Combine(Path.GetTempPath(), $"sso-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        var config = new Config { SettingsUpgradeLevel = 999, ApiKey = ApiKey, UrlBase = urlBase };
        configure?.Invoke(config);
        await using (var stream = File.Create(Path.Combine(dataPath, "config.xml")))
        {
            new XmlSerializer(typeof(Config)).Serialize(stream, config);
        }

        var logs = new ConcurrentQueue<string>();
        var hooks = new Hooks();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Logging.AddProvider(new CapturingLoggerProvider(logs, hooks));
        // A rule for this provider wins over the level in a settings file,
        // so the debug lines are kept too.
        builder.Logging.AddFilter<CapturingLoggerProvider>(_ => true);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Sportarr:DataPath"] = dataPath,
            ["Sportarr:ApiKey"] = ApiKey,
        });
        var databaseName = $"sso-{Guid.NewGuid():N}";
        builder.Services.AddSingleton<ConfigService>();
        SqliteConnection? connection = null;
        if (sqlite)
        {
            // The database lives as long as this one connection is open.
            connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
        }

        builder.Services.AddDbContext<SportarrDbContext>(options =>
        {
            if (connection != null)
            {
                options.UseSqlite(connection);
            }
            else
            {
                options.UseInMemoryDatabase(databaseName);
            }

            options.AddInterceptors(new SessionSaveHook(hooks), new SettingsRowUpdateHook(hooks));
        });
        builder.Services.AddScoped<SimpleAuthService>();
        builder.Services.AddScoped<SessionService>();
        builder.Services.AddScoped<FileFormatManager>();
        builder.Services.AddValidatorsFromAssemblyContaining<ScheduleDvrRecordingRequestValidator>();
        builder.Services.AddSingleton<IUpdateMethodSource>(new FakeUpdateMethodSource());
        builder.Services.AddAppAuthentication();
        if (time != null)
        {
            builder.Services.AddSingleton(time);
        }

        builder.Services.AddSportarrLoginRateLimit();
        builder.Services.AddSportarrSingleSignOn();
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            options.SerializerOptions.PropertyNameCaseInsensitive = true;
        });
        provider.AddTo(builder.Services);

        var app = builder.Build();
        // The startup of the app does the same with the values of its config.xml.
        app.Services.GetRequiredService<SsoRunningAddress>().Set(config.Port, config.UrlBase);
        using (var scope = app.Services.CreateScope())
        {
            // The copy that the app writes at startup.
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
            if (connection != null)
            {
                await db.Database.EnsureCreatedAsync();
            }

            // The startup of the app makes the row and writes the copy with
            // the same call. A first start has no copy to compare with, so
            // the gate starts in a generation of its own.
            var settings = new AppSettings { Id = 1 };
            db.AppSettings.Add(settings);
            await SsoGateCopy.WriteAtStartupAsync(db, settings, config);
        }

        // The test server has no socket. This sets the peer the way Kestrel would.
        app.Use((context, next) =>
        {
            var peer = context.Request.Headers[PeerHeader].ToString();
            context.Connection.RemoteIpAddress = IPAddress.Parse(string.IsNullOrEmpty(peer) ? "192.168.1.50" : peer);
            return next(context);
        });
        app.UseConnectionPeerCapture();
        // The same options as Program.cs. They take the headers from any peer.
        var forwarded = new ForwardedHeadersOptions
        {
            ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
                               | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
                               | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedHost,
        };
        forwarded.KnownIPNetworks.Clear();
        forwarded.KnownProxies.Clear();
        app.UseForwardedHeaders(forwarded);
        if (!string.IsNullOrEmpty(urlBase))
        {
            app.UsePathBase(urlBase);
        }

        // The request log of the app. It writes the path of each request.
        app.UseRequestLogging();
        app.UseDynamicAuthentication();
        app.Use((context, next) =>
        {
            hooks.AfterGate?.Invoke(context);
            return next(context);
        });
        app.UseRouting();
        app.UseRateLimiter();
        app.MapAuthEndpoints();
        app.MapSingleSignOnEndpoints();
        app.MapSettingsEndpoints();
        app.MapGet("/api/probe", () => Results.Ok());
        app.MapGet("/page", () => Results.Ok());
        app.MapGet("/initialize.json", async (HttpContext context, SportarrDbContext db) =>
            Results.Json(await ApiKeyExposure.IsAllowedAsync(context, db)));
        await app.StartAsync();
        return new SsoTestServer(app, dataPath, provider, urlBase, logs, hooks, connection);
    }

    public Task<Config> ConfigAsync() => _app.Services.GetRequiredService<ConfigService>().GetConfigAsync();

    public async Task<List<AuthSession>> SessionsAsync()
    {
        using var scope = _app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<SportarrDbContext>().AuthSessions.AsNoTracking().ToListAsync();
    }

    public async Task<SecuritySettings> StoredSecurityAsync()
    {
        using var scope = _app.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<SportarrDbContext>().AppSettings.AsNoTracking().FirstAsync();
        return JsonSerializer.Deserialize<SecuritySettings>(row.SecuritySettings)!;
    }

    public async Task<string> StoredSecurityTextAsync()
    {
        using var scope = _app.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<SportarrDbContext>().AppSettings.AsNoTracking().FirstAsync()).SecuritySettings;
    }

    /// <summary>
    /// Changes the copy of the security settings in the database, as the
    /// save of another request does.
    /// </summary>
    public void ChangeStoredSecurity(Action<SecuritySettings> change)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        var row = db.AppSettings.First();
        var copy = JsonSerializer.Deserialize<SecuritySettings>(row.SecuritySettings)!;
        change(copy);
        row.SecuritySettings = JsonSerializer.Serialize(copy);
        db.SaveChanges();
    }

    /// <summary>
    /// Removes one session row, as a sign-out of another request does.
    /// </summary>
    public void RemoveOneSession()
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        db.AuthSessions.Remove(db.AuthSessions.First());
        db.SaveChanges();
    }

    /// <summary>
    /// Makes a session, as a sign-in of another request does. Returns its id.
    /// </summary>
    public string AddSession(string username)
    {
        using var scope = _app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<SessionService>()
            .CreateSessionAsync(username, "192.168.1.50", "TestBrowser/1.0", rememberMe: false).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Asks the gate's own check whether a session of AddSession is good.
    /// </summary>
    public async Task<bool> IsSessionValidAsync(string sessionId)
    {
        using var scope = _app.Services.CreateScope();
        var (valid, _) = await scope.ServiceProvider.GetRequiredService<SessionService>()
            .ValidateSessionAsync(sessionId, "192.168.1.50", "TestBrowser/1.0");
        return valid;
    }

    public TestBrowser Browser(string? peer = null) => new(this, peer ?? "192.168.1.50");

    /// <summary>
    /// A script. It sends the API key and reads or changes the settings.
    /// </summary>
    public async Task<JsonObject> SecurityAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{UrlBase}/api/settings");
        request.Headers.Add("X-Api-Key", ApiKey);
        using var response = await Client.SendAsync(request);
        var settings = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        return JsonNode.Parse(settings["securitySettings"]!.GetValue<string>())!.AsObject();
    }

    public Task<HttpResponseMessage> SaveAsync(Action<JsonObject> changeSecurity, Action<JsonObject>? changeHost = null) =>
        SaveSettingsAsync(settings =>
        {
            var security = JsonNode.Parse(settings["securitySettings"]!.GetValue<string>())!.AsObject();
            changeSecurity(security);
            settings["securitySettings"] = security.ToJsonString();
            if (changeHost != null)
            {
                var host = JsonNode.Parse(settings["hostSettings"]!.GetValue<string>())!.AsObject();
                changeHost(host);
                settings["hostSettings"] = host.ToJsonString();
            }
        });

    /// <summary>
    /// A save with a change to the whole settings object, such as a missing block.
    /// </summary>
    public async Task<HttpResponseMessage> SaveSettingsAsync(Action<JsonObject> change)
    {
        using var read = new HttpRequestMessage(HttpMethod.Get, $"{UrlBase}/api/settings");
        read.Headers.Add("X-Api-Key", ApiKey);
        using var current = await Client.SendAsync(read);
        var settings = JsonNode.Parse(await current.Content.ReadAsStringAsync())!.AsObject();
        change(settings);

        using var request = new HttpRequestMessage(HttpMethod.Put, $"{UrlBase}/api/settings") { Content = JsonContent.Create(settings) };
        request.Headers.Add("X-Api-Key", ApiKey);
        return await Client.SendAsync(request);
    }

    /// <summary>
    /// The values that the settings page sends for a test or a save.
    /// </summary>
    public JsonObject OidcBlock(params (string ProviderKey, string Subject)[] accounts) => new()
    {
        ["providerType"] = "oidc",
        ["providerName"] = "Test ID",
        ["issuer"] = Provider.Issuer,
        ["clientId"] = FakeProvider.ClientId,
        ["clientSecret"] = FakeProvider.ClientSecret,
        ["appUrl"] = Origin + UrlBase,
        ["allowPassword"] = false,
        ["accounts"] = new JsonArray(accounts.Select(a => (JsonNode)new JsonObject { ["providerKey"] = a.ProviderKey, ["subject"] = a.Subject, ["label"] = "typed in" }).ToArray()),
    };

    /// <summary>
    /// The settings page prepares a test, and the browser runs it at the
    /// provider. Returns the test id and the page that the tab ends on.
    /// </summary>
    public async Task<(string TestId, string Page)> RunTestAsync(JsonObject block, TestBrowser? browser = null,
        string certificateValidation = "enabled", bool freshSignIn = false)
    {
        using var prepared = await PostAsync("/api/settings/sso/test", new JsonObject
        {
            ["sso"] = block.DeepClone(),
            ["certificateValidation"] = certificateValidation,
            ["freshSignIn"] = freshSignIn,
        });
        var text = await prepared.Content.ReadAsStringAsync();
        if (!prepared.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"The test was not prepared: {(int)prepared.StatusCode} {text}");
        }

        var answer = JsonNode.Parse(text)!;
        var testId = answer["testId"]!.GetValue<string>();
        browser ??= Browser();
        using var start = await browser.GetAsync(answer["startUrl"]!.GetValue<string>());
        if (start.StatusCode != HttpStatusCode.Redirect)
        {
            return (testId, await start.Content.ReadAsStringAsync());
        }

        using var done = await browser.GetAsync(Provider.Authorize(start.Headers.Location!.ToString()).ToString());
        return (testId, await done.Content.ReadAsStringAsync());
    }

    public async Task<HttpResponseMessage> PostAsync(string path, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{UrlBase}{path}") { Content = JsonContent.Create(body) };
        request.Headers.Add("X-Api-Key", ApiKey);
        return await Client.SendAsync(request);
    }

    public async Task<JsonObject> GetJsonAsync(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{UrlBase}{path}");
        request.Headers.Add("X-Api-Key", ApiKey);
        using var response = await Client.SendAsync(request);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
        if (_connection != null)
        {
            await _connection.DisposeAsync();
        }

        Directory.Delete(_dataPath, recursive: true);
    }

    private sealed class Hooks
    {
        public Action? BeforeSessionSaved { get; set; }
        public Action<DbContext>? OnSavingChanges { get; set; }
        public Action<HttpContext>? AfterGate { get; set; }
        public Action<string>? OnLogLine { get; set; }
        public Action? BeforeSettingsRowUpdate { get; set; }
    }

    private sealed class SettingsRowUpdateHook(Hooks hooks) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE \"AppSettings\"", StringComparison.Ordinal))
            {
                // One time only. The hook itself can write the same row.
                var hook = hooks.BeforeSettingsRowUpdate;
                hooks.BeforeSettingsRowUpdate = null;
                hook?.Invoke();
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class SessionSaveHook(Hooks hooks) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            hooks.OnSavingChanges?.Invoke(eventData.Context!);
            if (eventData.Context!.ChangeTracker.Entries<AuthSession>().Any(entry => entry.State == EntityState.Added))
            {
                hooks.BeforeSessionSaved?.Invoke();
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class CapturingLoggerProvider(ConcurrentQueue<string> lines, Hooks hooks) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(lines, categoryName, hooks);

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Keeps the lines that the app's log would hold, before the log
    /// formatter masks anything. The app writes the framework's own lines
    /// only from Warning up (Program.cs), and so does this logger.
    /// </summary>
    private sealed class CapturingLogger(ConcurrentQueue<string> lines, string category, Hooks hooks) : ILogger
    {
        private readonly bool _framework = category.StartsWith("Microsoft", StringComparison.Ordinal) ||
                                           category.StartsWith("System", StringComparison.Ordinal);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => !_framework || logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            // The whole exception goes in, as a file sink would write it.
            var line = $"{logLevel} {category}: {formatter(state, exception)}{(exception == null ? "" : " " + exception)}";
            lines.Enqueue(line);
            hooks.OnLogLine?.Invoke(line);
        }
    }
}

/// <summary>
/// A browser for the test server. It keeps cookies with their paths, sends
/// its own User-Agent and never follows a redirect by itself.
/// </summary>
internal sealed class TestBrowser(SsoTestServer server, string peer)
{
    private readonly List<(string Name, string Value, string Path)> _cookies = new();

    public string UserAgent { get; set; } = "TestBrowser/1.0";
    public string Peer { get; set; } = peer;

    /// <summary>Every Set-Cookie header that this browser received, as text.</summary>
    public List<string> SetCookies { get; } = new();

    public string? Cookie(string name) => _cookies.Where(c => c.Name == name).Select(c => c.Value).FirstOrDefault();

    public void SetCookie(string name, string value, string path = "/")
    {
        _cookies.RemoveAll(c => c.Name == name && c.Path == path);
        _cookies.Add((name, value, path));
    }

    public void DropCookie(string name) => _cookies.RemoveAll(c => c.Name == name);

    public Task<HttpResponseMessage> GetAsync(string pathOrUrl, params (string Name, string Value)[] headers) =>
        SendAsync(HttpMethod.Get, pathOrUrl, null, headers);

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string pathOrUrl, object? json = null, params (string Name, string Value)[] headers)
    {
        var uri = pathOrUrl.StartsWith('/') ? new Uri(SsoTestServer.Origin + pathOrUrl) : new Uri(pathOrUrl);
        using var request = new HttpRequestMessage(method, uri);
        if (json != null)
        {
            request.Content = JsonContent.Create(json);
        }

        request.Headers.Add(SsoTestServer.PeerHeader, Peer);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        var cookies = _cookies.Where(c => PathMatches(uri.AbsolutePath, c.Path)).Select(c => $"{c.Name}={c.Value}").ToList();
        if (cookies.Count > 0)
        {
            request.Headers.Add("Cookie", string.Join("; ", cookies));
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        var response = await server.Client.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (var header in setCookies)
            {
                SetCookies.Add(header);
                Store(header);
            }
        }

        return response;
    }

    private void Store(string header)
    {
        var parts = header.Split(';', StringSplitOptions.TrimEntries);
        var pair = parts[0].Split('=', 2);
        var attributes = parts.Skip(1)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0].ToLowerInvariant(), p => p.Length > 1 ? p[1] : "", StringComparer.Ordinal);
        var path = attributes.GetValueOrDefault("path", "/");
        _cookies.RemoveAll(c => c.Name == pair[0] && c.Path == path);

        var expired = attributes.TryGetValue("expires", out var expires) && DateTimeOffset.Parse(expires) < DateTimeOffset.UtcNow;
        var ended = attributes.TryGetValue("max-age", out var maxAge) && int.Parse(maxAge) <= 0;
        if (!expired && !ended)
        {
            _cookies.Add((pair[0], Uri.UnescapeDataString(pair[1]), path));
        }
    }

    // RFC 6265 5.1.4: the cookie path is the request path, or a prefix of it that ends at a slash.
    private static bool PathMatches(string requestPath, string cookiePath) =>
        requestPath == cookiePath ||
        (requestPath.StartsWith(cookiePath, StringComparison.Ordinal) &&
         (cookiePath.EndsWith('/') || requestPath[cookiePath.Length] == '/'));
}

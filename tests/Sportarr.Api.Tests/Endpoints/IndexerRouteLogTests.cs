using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Data;
using Sportarr.Api.Endpoints;

namespace Sportarr.Api.Tests.Endpoints;

/// <summary>
/// An indexer manager pushes its indexers to /api/v1/indexer, each with its
/// API key. The create route wrote the whole request body to the log, so
/// every pushed key was in the log file.
/// </summary>
public class IndexerRouteLogTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sportarr-indexer-log-" + Guid.NewGuid().ToString("N"));
    private readonly CapturedLogs _logs = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.AddProvider(_logs);
        // A rule for this provider alone. The level from the settings file would hide the debug lines.
        builder.Logging.AddFilter<CapturedLogs>(_ => true);
        builder.Services.AddDbContext<SportarrDbContext>(options =>
            options.UseSqlite("Data Source=" + Path.Combine(_directory, "test.db") + ";Pooling=False"));
        _app = builder.Build();
        _app.MapV1ProwlarrEndpoints(_directory);
        using (var scope = _app.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<SportarrDbContext>().Database.EnsureCreatedAsync();
        }
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        try { Directory.Delete(_directory, true); }
        catch (IOException) { /* The database file can still be open for a moment. */ }
    }

    [Fact]
    public async Task ANewIndexerKeepsItsKeyOutOfTheLog()
    {
        // The field has other properties between its name and its value, as the manager sends it.
        var body = new JsonObject
        {
            ["name"] = "Fixture indexer",
            ["implementation"] = "Torznab",
            ["enable"] = true,
            ["priority"] = 25,
            ["fields"] = new JsonArray(
                new JsonObject { ["order"] = 0, ["name"] = "baseUrl", ["label"] = "URL", ["value"] = "http://manager.invalid:9696/7/" },
                new JsonObject { ["order"] = 1, ["name"] = "apiKey", ["label"] = "API Key", ["helpText"] = null, ["value"] = "key-in-the-body" }),
        };

        var response = await _client.PostAsJsonAsync("/api/v1/indexer", body);

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        var lines = _logs.Messages.Where(m => m.Contains("/api/v1/indexer")).ToList();
        lines.Should().Contain(m => m.Contains("POST /api/v1/indexer") && m.Contains("Fixture indexer"));
        string.Join("\n", _logs.Messages).Should().NotContain("key-in-the-body");
        // The indexer itself keeps its key.
        using var scope = _app.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<SportarrDbContext>().Indexers.AsNoTracking().SingleAsync();
        stored.ApiKey.Should().Be("key-in-the-body");
    }

    private sealed class CapturedLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Capture(Messages);
        public void Dispose() { }

        private sealed class Capture(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => messages.Enqueue(formatter(state, exception));
        }
    }
}

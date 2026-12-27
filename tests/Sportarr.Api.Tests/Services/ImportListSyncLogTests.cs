using System.Collections.Concurrent;
using System.Net;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Xunit;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// A feed address can carry a token or a login, in the query or in the path.
/// Each sync passed the whole address to the log. The log formatter masks a
/// login and the query tokens that it knows. A secret in the path, or under
/// another name, was in the log file after every sync.
/// </summary>
public class ImportListSyncLogTests : IAsyncLifetime
{
    private const string Address =
        "https://user:pass-in-the-address@example.invalid/secret-in-the-path/feed?format=rss&access_token=token-in-the-address";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sportarr-list-log-" + Guid.NewGuid().ToString("N"));
    private readonly CapturedLogs _logs = new();
    private readonly RecordingHandler _handler = new();
    private ServiceProvider _services = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(_logs).SetMinimumLevel(LogLevel.Debug));
        services.AddDbContext<SportarrDbContext>(options =>
            options.UseSqlite("Data Source=" + Path.Combine(_directory, "test.db") + ";Pooling=False"));
        _services = services.BuildServiceProvider();
        using var scope = _services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SportarrDbContext>().Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _services.DisposeAsync();
        try { Directory.Delete(_directory, true); }
        catch (IOException) { /* The database file can still be open for a moment. */ }
    }

    [Theory]
    [InlineData(ImportListType.RSS)]
    [InlineData(ImportListType.Calendar)]
    [InlineData(ImportListType.CustomAPI)]
    public async Task ASyncKeepsTheSecretsOfTheAddressOutOfTheLog(ImportListType type)
    {
        int id;
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
            var list = new ImportList { Name = "Fixture", Enabled = true, ListType = type, Url = Address, QualityProfileId = 1, RootFolderPath = "/data" };
            db.ImportLists.Add(list);
            await db.SaveChangesAsync();
            id = list.Id;
        }
        var service = new ImportListService(
            _services.GetRequiredService<ILogger<ImportListService>>(),
            _services.GetRequiredService<IServiceScopeFactory>(),
            new SingleClientFactory(_handler));

        await service.SyncImportListAsync(id);

        // The request itself still carries the whole address. Only the log leaves it out.
        _handler.Requests.Should().ContainSingle().Which.Should().Contain("/secret-in-the-path/feed?format=rss&access_token=token-in-the-address");
        _logs.Messages.Should().Contain(m => m.EndsWith("from https://example.invalid"));
        string.Join("\n", _logs.Messages).Should().NotContain("token-in-the-address").And.NotContain("pass-in-the-address")
            .And.NotContain("secret-in-the-path");
    }

    [Theory]
    [InlineData(ImportListType.RSS, "rig-user-in-the-address:pass-in-the-address@example.invalid/feed")]
    [InlineData(ImportListType.Calendar, "token-in-the-address:x@example.invalid/feed")]
    [InlineData(ImportListType.CustomAPI, "example.invalid:8080/feed?access_token=token-in-the-address")]
    [InlineData(ImportListType.RSS, "")]
    [InlineData(ImportListType.Calendar, "https://example.invalid:8o80/feed?access_token=token-in-the-address")]
    public async Task ASyncRefusesAnAddressThatIsNotHttpWithAFixedText(ImportListType type, string address)
    {
        // The HTTP client names the scheme that it refuses, and text with no
        // scheme reads as one up to its first colon. The last address has a
        // letter in its port and does not parse.
        int id;
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
            var list = new ImportList { Name = "Fixture", Enabled = true, ListType = type, Url = address, QualityProfileId = 1, RootFolderPath = "/data" };
            db.ImportLists.Add(list);
            await db.SaveChangesAsync();
            id = list.Id;
        }
        var service = new ImportListService(
            _services.GetRequiredService<ILogger<ImportListService>>(),
            _services.GetRequiredService<IServiceScopeFactory>(),
            new SingleClientFactory(_handler));

        var result = await service.SyncImportListAsync(id);

        result.Success.Should().BeFalse();
        result.Message.Should().Be("Error: The list address must be a valid http:// or https:// address");
        _handler.Requests.Should().BeEmpty();
        string.Join("\n", _logs.Messages).Should().NotContain("rig-user-in-the-address").And.NotContain("pass-in-the-address")
            .And.NotContain("token-in-the-address");
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public ConcurrentQueue<string> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request.RequestUri!.ToString());
            // An empty answer in a form that each of the three readers accepts or refuses without a crash of the test.
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"events\":[]}") });
        }
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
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
                Func<TState, Exception?, string> formatter) => messages.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
        }
    }
}

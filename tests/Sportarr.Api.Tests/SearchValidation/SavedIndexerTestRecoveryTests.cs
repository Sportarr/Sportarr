using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Data;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Startup;

namespace Sportarr.Api.Tests.SearchValidation;

[Collection(IndexerStatusFixtureCollection.Name)]
public sealed class SavedIndexerTestRecoveryTests
{
    private const string SuccessMessage = "Query successful; saved indexer query health updated";

    [Theory]
    [InlineData(IndexerType.Torznab)]
    [InlineData(IndexerType.Newznab)]
    public async Task SavedTestUsesPersistedRowAndUpdatesOnlyQueryHealth(IndexerType protocol)
    {
        await using var harness = await SavedTestHarness.CreateAsync(protocol);
        var before = await harness.ReadStatusAsync();

        var response = await harness.Client.PostAsync($"/api/indexer/{harness.RowId}/test", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(SuccessMessage, json.RootElement.GetProperty("message").GetString());

        Assert.Equal(1, harness.Terminal.Sends);
        Assert.Contains("t=search", harness.Terminal.Paths[0]);
        Assert.DoesNotContain("t=caps", harness.Terminal.Paths[0]);

        var after = await harness.ReadStatusAsync();
        Assert.Equal(0, after.QueryFailures);
        Assert.Null(after.QueryDisabledUntil);
        Assert.Null(after.LastQueryFailure);
        Assert.Equal(0, after.ConsecutiveFailures);
        Assert.Null(after.LastFailure);
        Assert.Null(after.DisabledUntil);
        Assert.NotNull(after.LastSuccess);
        Assert.Equal(before.QueriesThisHour + 1, after.QueriesThisHour);
        Assert.Equal(7, after.QueriesThisHour);
        Assert.Equal(before.HourResetTime, after.HourResetTime);
        Assert.Equal(before.GrabFailures, after.GrabFailures);
        Assert.Equal(before.GrabsThisHour, after.GrabsThisHour);
        Assert.Equal(before.GrabDisabledUntil, after.GrabDisabledUntil);
        Assert.Equal(before.LastGrabFailure, after.LastGrabFailure);
    }

    public enum AdmissionBlock
    {
        ProviderRateLimit,
        QueryCooldown,
        LegacyCooldown,
        QueryQuota,
        DisabledRow,
    }

    [Theory]
    [InlineData(AdmissionBlock.ProviderRateLimit)]
    [InlineData(AdmissionBlock.QueryCooldown)]
    [InlineData(AdmissionBlock.LegacyCooldown)]
    [InlineData(AdmissionBlock.QueryQuota)]
    [InlineData(AdmissionBlock.DisabledRow)]
    public async Task SavedTestRespectsAdmissionAndDoesNotReachProvider(AdmissionBlock block)
    {
        var now = DateTime.UtcNow;
        await using var harness = await SavedTestHarness.CreateAsync(
            queryLimit: block == AdmissionBlock.QueryQuota ? 6 : null,
            enabled: block != AdmissionBlock.DisabledRow,
            seed: status =>
            {
                switch (block)
                {
                    case AdmissionBlock.ProviderRateLimit:
                        status.RateLimitedUntil = now.AddMinutes(10);
                        break;
                    case AdmissionBlock.QueryCooldown:
                        status.QueryDisabledUntil = now.AddMinutes(10);
                        break;
                    case AdmissionBlock.LegacyCooldown:
                        status.DisabledUntil = now.AddMinutes(10);
                        break;
                }
            });
        var before = await harness.ReadStatusAsync();

        var response = await harness.Client.PostAsync($"/api/indexer/{harness.RowId}/test", null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var message = json.RootElement.GetProperty("message").GetString();
        var expected = block switch
        {
            AdmissionBlock.ProviderRateLimit => "Indexer provider rate limit is active until",
            AdmissionBlock.QueryCooldown or AdmissionBlock.LegacyCooldown => "Indexer query cooldown is active until",
            AdmissionBlock.QueryQuota => "Indexer query limit reached; window resets at",
            _ => "An enabled saved Torznab or Newznab indexer is required",
        };
        Assert.Contains(expected, message);

        Assert.Equal(0, harness.Terminal.Sends);
        var after = await harness.ReadStatusAsync();
        Assert.Equal(before.QueriesThisHour, after.QueriesThisHour);
        Assert.Equal(before.HourResetTime, after.HourResetTime);
        Assert.Null(after.LastSuccess);
        Assert.Equal(before.RateLimitedUntil, after.RateLimitedUntil);
        Assert.Equal(before.QueryDisabledUntil, after.QueryDisabledUntil);
        Assert.Equal(before.DisabledUntil, after.DisabledUntil);
    }

    [Fact]
    public async Task EmptyValidQueryCanRecoverAfterCooldown()
    {
        await using var harness = await SavedTestHarness.CreateAsync();

        var response = await harness.Client.PostAsync($"/api/indexer/{harness.RowId}/test", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var after = await harness.ReadStatusAsync();
        Assert.Equal(0, after.QueryFailures);
        Assert.Null(after.QueryDisabledUntil);
        Assert.NotNull(after.LastSuccess);
        Assert.Equal(7, after.QueriesThisHour);
    }

    [Fact]
    public async Task UnknownSavedRowReturnsNotFoundWithoutSendingRequest()
    {
        await using var harness = await SavedTestHarness.CreateAsync();

        var response = await harness.Client.PostAsync("/api/indexer/999999/test", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("Indexer not found", json.RootElement.GetProperty("message").GetString());
        Assert.Equal(0, harness.Terminal.Sends);
        Assert.False(await harness.HasStatusAsync(999999));
    }

    [Fact]
    public async Task ConfigurationChangeDuringTestReturnsBadRequest()
    {
        await using var harness = await SavedTestHarness.CreateAsync();
        // Flip the row after admission charged the query and before the health
        // write. This is the window the endpoint's changed-state guard covers.
        harness.Terminal.OnSearch = () => harness.ChangeRowAsync(row => row.Url = "http://changed-during-test.invalid/api");

        var response = await harness.Client.PostAsync($"/api/indexer/{harness.RowId}/test", null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("Configuration or health state changed during the test.", json.RootElement.GetProperty("message").GetString());

        var after = await harness.ReadStatusAsync();
        Assert.Null(after.LastSuccess);
    }

    [Fact]
    public async Task ConfigurationDiagnosticDoesNotRecordSavedQuerySuccess()
    {
        await using var harness = await SavedTestHarness.CreateAsync();
        var before = await harness.ReadStatusAsync();

        var payload = new
        {
            id = harness.RowId,
            name = "Unsaved diagnostic",
            implementation = "Torznab",
            fields = new object[]
            {
                new { name = "baseUrl", value = harness.RowUrl },
                new { name = "apiPath", value = "/api" },
                new { name = "apiKey", value = "fixture" },
            },
        };
        var response = await harness.Client.PostAsJsonAsync("/api/indexer/test", payload);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(json.RootElement.GetProperty("success").GetBoolean());

        Assert.Equal(1, harness.Terminal.Sends);
        Assert.Contains("t=caps", harness.Terminal.Paths[0]);

        var after = await harness.ReadStatusAsync();
        Assert.Equal(before.QueryFailures, after.QueryFailures);
        Assert.Null(after.LastSuccess);
        Assert.Equal(before.QueriesThisHour, after.QueriesThisHour);
    }

    public enum SavedTestReply
    {
        ValidFeed,
        CapsDocument,
        ErrorDocument,
        RateLimited,
        ContradictoryMetadata,
    }

    [Theory]
    [InlineData(SavedTestReply.CapsDocument)]
    [InlineData(SavedTestReply.ErrorDocument)]
    [InlineData(SavedTestReply.RateLimited)]
    [InlineData(SavedTestReply.ContradictoryMetadata)]
    public async Task SavedTestRejectsNonQuerySuccessAndHonorsRetryAfter(SavedTestReply reply)
    {
        await using var harness = await SavedTestHarness.CreateAsync(reply: reply);
        var before = await harness.ReadStatusAsync();

        var response = await harness.Client.PostAsync($"/api/indexer/{harness.RowId}/test", null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var message = json.RootElement.GetProperty("message").GetString();

        var after = await harness.ReadStatusAsync();
        Assert.Null(after.LastSuccess);
        Assert.Equal(before.QueryFailures, after.QueryFailures);
        Assert.Equal(before.LastQueryFailure, after.LastQueryFailure);
        Assert.Equal(before.QueryDisabledUntil, after.QueryDisabledUntil);

        switch (reply)
        {
            case SavedTestReply.CapsDocument:
            case SavedTestReply.ErrorDocument:
            case SavedTestReply.ContradictoryMetadata:
                Assert.Contains("did not return a complete valid query response", message);
                Assert.Equal(1, harness.Terminal.Sends);
                Assert.Null(after.RateLimitedUntil);
                break;
            case SavedTestReply.RateLimited:
                Assert.NotNull(after.RateLimitedUntil);
                Assert.InRange(after.RateLimitedUntil!.Value,
                    DateTime.UtcNow.AddSeconds(110), DateTime.UtcNow.AddSeconds(130));
                break;
        }
    }

    private sealed class SavedTestHarness : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _directory;
        private HttpClient? _client;

        public ReplyHandler Terminal { get; init; } = new();
        public int RowId { get; private set; }
        public string RowUrl { get; private set; } = "";

        public HttpClient Client => _client ??= _app.GetTestClient();

        private SavedTestHarness(WebApplication app, string directory)
        {
            _app = app;
            _directory = directory;
        }

        public static async Task<SavedTestHarness> CreateAsync(
            IndexerType protocol = IndexerType.Torznab,
            bool enabled = true,
            int? queryLimit = null,
            SavedTestReply reply = SavedTestReply.ValidFeed,
            Action<IndexerStatus>? seed = null)
        {
            var directory = Path.Combine(Path.GetTempPath(), "saved-indexer-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            WebApplication? app = null;
            try
            {
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
                builder.WebHost.UseTestServer();
                builder.Logging.ClearProviders();
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Sportarr:DataPath"] = directory,
                });
                builder.Services.AddDbContextFactory<SportarrDbContext>(options =>
                    options.UseSqlite("Data Source=" + Path.Combine(directory, "fixture.db") + ";Pooling=False;Default Timeout=5"));
                builder.Services.AddSingleton<ConfigService>();
                builder.Services.AddSingleton<RateLimitService>();
                builder.Services.AddSingleton<IRateLimitService>(provider => provider.GetRequiredService<RateLimitService>());
                builder.Services.AddTransient<RateLimitHandler>();
                builder.Services.AddSingleton<CustomFormatMatchCache>();
                builder.Services.AddSingleton<EventPartDetector>();
                builder.Services.AddSingleton<ReleaseEvaluator>();
                builder.Services.AddSingleton<QualityDetectionService>();
                builder.Services.AddSingleton<IndexerStatusService>();
                builder.Services.AddScoped<ReleaseProfileService>();
                builder.Services.AddScoped<IndexerSearchService>();
                builder.Services.AddSportarrHttpClients();
                var terminal = new ReplyHandler();
                builder.Services.AddHttpClient("IndexerClient")
                    .ConfigurePrimaryHttpMessageHandler(() => terminal);

                switch (reply)
                {
                    case SavedTestReply.CapsDocument:
                        terminal.SearchBody = "<caps />";
                        break;
                    case SavedTestReply.ErrorDocument:
                        terminal.SearchBody = "<error code=\"100\" />";
                        break;
                    case SavedTestReply.RateLimited:
                        terminal.SearchStatus = HttpStatusCode.TooManyRequests;
                        terminal.RetryAfter = TimeSpan.FromSeconds(120);
                        break;
                    case SavedTestReply.ContradictoryMetadata:
                        // Zero items but a total of five: the paging metadata
                        // contradicts the feed, so the query never completed.
                        terminal.SearchBody = "<rss version=\"2.0\" xmlns:nz=\"http://www.newznab.com/DTD/2010/feeds/attributes/\"><channel><nz:response total=\"5\" /></channel></rss>";
                        break;
                }

                app = builder.Build();
                app.MapIndexerEndpoints();

                int rowId;
                string rowUrl;
                await using (var scope = app.Services.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
                    await db.Database.EnsureCreatedAsync();
                    var row = new Indexer
                    {
                        Name = "Saved test control",
                        Type = protocol,
                        Enabled = enabled,
                        Url = "http://fixture.invalid/" + Guid.NewGuid().ToString("N"),
                        ApiPath = "/api",
                        ApiKey = "fixture",
                        QueryLimit = queryLimit,
                    };
                    db.Indexers.Add(row);
                    await db.SaveChangesAsync();
                    var now = DateTime.UtcNow;
                    var status = new IndexerStatus
                    {
                        IndexerId = row.Id,
                        HourResetTime = now.AddHours(1),
                        QueriesThisHour = 6,
                        GrabsThisHour = 2,
                        QueryFailures = 2,
                        QueryDisabledUntil = now.AddMinutes(-5),
                        LastQueryFailure = now.AddMinutes(-5),
                        LastQueryFailureReason = "HTTP 500",
                        ConsecutiveFailures = 2,
                        LastFailure = now.AddMinutes(-5),
                        LastFailureReason = "HTTP 500",
                        DisabledUntil = now.AddMinutes(-5),
                        GrabFailures = 3,
                        GrabDisabledUntil = now.AddMinutes(10),
                        LastGrabFailure = now.AddMinutes(-2),
                        LastGrabFailureReason = "grab boom",
                    };
                    seed?.Invoke(status);
                    db.IndexerStatuses.Add(status);
                    await db.SaveChangesAsync();
                    rowId = row.Id;
                    rowUrl = row.Url;
                }

                await app.StartAsync();
                var harness = new SavedTestHarness(app, directory)
                {
                    RowId = rowId,
                    RowUrl = rowUrl,
                    Terminal = terminal,
                };
                return harness;
            }
            catch
            {
                if (app != null) await app.DisposeAsync();
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
                throw;
            }
        }

        public async Task<IndexerStatus> ReadStatusAsync()
        {
            await using var scope = _app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
            return await db.IndexerStatuses.AsNoTracking().SingleAsync(s => s.IndexerId == RowId);
        }

        public async Task<bool> HasStatusAsync(int indexerId)
        {
            await using var scope = _app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
            return await db.IndexerStatuses.AnyAsync(s => s.IndexerId == indexerId);
        }

        public async Task ChangeRowAsync(Action<Indexer> change)
        {
            await using var scope = _app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
            var row = await db.Indexers.SingleAsync(i => i.Id == RowId);
            change(row);
            await db.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            await _app.DisposeAsync();
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        }
    }

    private sealed class ReplyHandler : HttpMessageHandler
    {
        public int Sends { get; private set; }
        public List<string> Paths { get; } = new();
        public string SearchBody { get; set; } = "<rss><channel /></rss>";
        public HttpStatusCode SearchStatus { get; set; } = HttpStatusCode.OK;
        public TimeSpan? RetryAfter { get; set; }
        public Func<Task>? OnSearch { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            var uri = request.RequestUri!;
            Paths.Add(uri.PathAndQuery);
            if (uri.Query.Contains("t=caps", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<caps><limits max=\"50\" default=\"50\" /></caps>"),
                };
            }
            if (OnSearch != null) await OnSearch();
            var response = new HttpResponseMessage(SearchStatus)
            {
                Content = new StringContent(SearchBody),
            };
            if (RetryAfter.HasValue)
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(RetryAfter.Value);
            return response;
        }
    }
}

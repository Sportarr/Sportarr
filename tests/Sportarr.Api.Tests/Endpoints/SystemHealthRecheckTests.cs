using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using FluentAssertions;
using Moq;
using Sportarr.Api.Data;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Endpoints;

/// <summary>
/// Issue #497. The reporter put a deleted file back on disk and the
/// "imported file(s) are no longer on disk" warning stayed, because the
/// health pass only counted stamped rows and never re-read the disk. The
/// route re-reads the disk only when the query asks for it, so the plain
/// banner poll counts rows without waking an idle media disk, and the
/// health page's Refresh clears the warning at once.
/// </summary>
public sealed class SystemHealthRecheckTests : IAsyncLifetime
{
    private readonly string _dataPath =
        Path.Combine(Path.GetTempPath(), "sportarr-health-recheck-" + Guid.NewGuid());
    private readonly string _dbName = "health-recheck-" + Guid.NewGuid();
    private readonly string _restoredFile;

    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public SystemHealthRecheckTests()
    {
        Directory.CreateDirectory(_dataPath);
        _restoredFile = Path.Combine(_dataPath, "returned.mkv");
        File.WriteAllText(_restoredFile, "video");
    }

    public async Task InitializeAsync()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Sportarr:DataPath"] = _dataPath })
            .Build();
        var configService = new ConfigService(configuration, Mock.Of<ILogger<ConfigService>>());

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDbContext<SportarrDbContext>(options =>
            options.UseInMemoryDatabase(_dbName));
        builder.Services.AddSingleton(configService);
        // The service is built per request, so its database context lives in
        // the request scope. The stubs stand in for the metadata hub and the
        // trash-guide probes; neither is under test.
        builder.Services.AddScoped<HealthCheckService>(sp =>
        {
            var db = sp.GetRequiredService<SportarrDbContext>();
            var httpClientFactory = new Mock<IHttpClientFactory>();
            httpClientFactory.Setup(f => f.CreateClient("TrashGuides"))
                .Returns(() => new HttpClient(new StubHandler(HttpStatusCode.ServiceUnavailable, "")));
            return new HealthCheckService(
                db,
                Mock.Of<ILogger<HealthCheckService>>(),
                new DownloadClientService(
                    Mock.Of<IHttpClientFactory>(),
                    Mock.Of<ILoggerFactory>(),
                    Mock.Of<ILogger<DownloadClientService>>(),
                    new MemoryCache(new MemoryCacheOptions()),
                    configService,
                    Mock.Of<Sportarr.Api.Services.Interfaces.IRemotePathMappingService>(),
                    new DownloadOwnershipCoordinator()),
                configService,
                new DiskSpaceService(Mock.Of<ILogger<DiskSpaceService>>()),
                new SportarrApiClient(
                    new HttpClient(new StubHandler(HttpStatusCode.OK, "{}")),
                    Mock.Of<ILogger<SportarrApiClient>>(),
                    new ConfigurationBuilder().Build(),
                    configService,
                    new MemoryCache(new MemoryCacheOptions())),
                httpClientFactory.Object,
                new FileNamingService(Mock.Of<ILogger<FileNamingService>>()),
                new DatabaseHealthTracker(),
                new BackupService(db, Mock.Of<ILogger<BackupService>>(), configuration, configService));
        });
        _app = builder.Build();
        _app.MapSystemStatusEndpoints();
        await _app.StartAsync();
        _client = _app.GetTestClient();

        // The stamped row is the reporter's state: the file went missing,
        // then came back. The plain poll still counts it; only the recheck
        // looks for the file.
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        var evt = new Event
        {
            Title = "Hull City vs Everton",
            Sport = "Soccer",
            HasFile = true,
            FilePath = _restoredFile,
            EventDate = DateTime.UtcNow.AddDays(-2),
        };
        db.Events.Add(evt);
        await db.SaveChangesAsync();
        db.EventFiles.Add(new EventFile
        {
            EventId = evt.Id,
            FilePath = _restoredFile,
            Exists = false,
            MissingSince = DateTime.UtcNow.AddDays(-2),
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        if (Directory.Exists(_dataPath))
            Directory.Delete(_dataPath, recursive: true);
    }

    [Fact]
    public async Task RecheckClearsTheWarningOnceTheRestoredFileIsBackOnDisk()
    {
        // The banner's plain poll counts the stamped row and stops.
        using var poll = await _client.GetAsync("/api/system/health");
        poll.StatusCode.Should().Be(HttpStatusCode.OK);
        var pollBody = await poll.Content.ReadFromJsonAsync<JsonElement>();
        var warning = pollBody.EnumerateArray().ToList()
            .Should().Contain(r => r.GetProperty("message").GetString()!.Contains("no longer on disk")).Subject;
        warning.GetProperty("message").GetString().Should().Be("1 imported file(s) are no longer on disk",
            "the plain poll counts the stamp, even though the file is back");

        // The page's Refresh asks for the recheck, and the file is back.
        using var recheck = await _client.GetAsync("/api/system/health?recheck=true");
        recheck.StatusCode.Should().Be(HttpStatusCode.OK);
        var recheckBody = await recheck.Content.ReadFromJsonAsync<JsonElement>();
        recheckBody.EnumerateArray().Should()
            .NotContain(r => r.GetProperty("message").GetString()!.Contains("no longer on disk"),
                "the recheck finds the file on disk and clears the stamp");

        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        var row = await db.EventFiles.AsNoTracking().SingleAsync();
        row.Exists.Should().BeTrue();
        row.MissingSince.Should().BeNull();
    }

    private class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;
        private readonly string _content;
        public StubHandler(HttpStatusCode statusCode, string content)
        {
            _statusCode = statusCode;
            _content = content;
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_content, Encoding.UTF8, "application/json")
            });
        }
    }
}
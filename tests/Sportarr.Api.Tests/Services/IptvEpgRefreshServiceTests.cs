using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Interfaces;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue #527: the scheduled EPG refresh must delete programmes that ended
/// more than a day ago, the same way the manual EPG sync does, and must
/// leave them alone when the EPG refresh is disabled.
///
/// The seeded source carries LastUpdated = now, so no source is due and the
/// pass makes no network call.
/// </summary>
public class IptvEpgRefreshServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly string _dataPath;
    private readonly ServiceProvider _provider;

    public IptvEpgRefreshServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _dataPath = Path.Combine(Path.GetTempPath(), "sportarr-epg-refresh-" + Guid.NewGuid().ToString("N"));

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Sportarr:DataPath"] = _dataPath })
            .Build();

        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient());

        var services = new ServiceCollection();
        services.AddSingleton<ConfigService>(_ =>
            new ConfigService(configuration, NullLogger<ConfigService>.Instance));
        services.AddScoped<SportarrDbContext>(_ => new SportarrDbContext(
            new DbContextOptionsBuilder<SportarrDbContext>().UseSqlite(_connection).Options));
        services.AddSingleton<IServiceScopeFactory>(sp => (IServiceScopeFactory)sp);
        services.AddScoped<EpgService>(sp => new EpgService(
            NullLogger<EpgService>.Instance,
            sp.GetRequiredService<SportarrDbContext>(),
            new XmltvParserService(
                NullLogger<XmltvParserService>.Instance,
                httpFactory.Object,
                sp.GetRequiredService<ConfigService>()),
            Mock.Of<INotificationService>(),
            sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddScoped<IptvSourceService>(sp => new IptvSourceService(
            NullLogger<IptvSourceService>.Instance,
            sp.GetRequiredService<SportarrDbContext>(),
            new M3uParserService(NullLogger<M3uParserService>.Instance, httpFactory.Object),
            new XtreamCodesClient(NullLogger<XtreamCodesClient>.Instance, httpFactory.Object),
            httpFactory.Object,
            sp.GetRequiredService<IServiceScopeFactory>()));
        _provider = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
        try
        {
            Directory.Delete(_dataPath, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder is not worth failing a test over.
        }
    }

    private SportarrDbContext CreateDb()
    {
        var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(_connection)
            .Options);
        db.Database.EnsureCreated();
        return db;
    }

    private async Task SeedGuideAndProgrammesAsync()
    {
        await using var db = CreateDb();
        var source = new EpgSource
        {
            Name = "Guide",
            Url = "http://example.com/epg.xml",
            IsActive = true,
            LastUpdated = DateTime.UtcNow
        };
        db.EpgSources.Add(source);
        await db.SaveChangesAsync();

        var now = DateTime.UtcNow;
        db.EpgPrograms.AddRange(
            new EpgProgram
            {
                EpgSourceId = source.Id, ChannelId = "espn.us", Title = "Old",
                StartTime = now.AddDays(-60).AddHours(-1), EndTime = now.AddDays(-60)
            },
            new EpgProgram
            {
                EpgSourceId = source.Id, ChannelId = "espn.us", Title = "Recent",
                StartTime = now.AddHours(-3), EndTime = now.AddHours(-2)
            },
            new EpgProgram
            {
                EpgSourceId = source.Id, ChannelId = "espn.us", Title = "Future",
                StartTime = new DateTime(2099, 1, 1), EndTime = new DateTime(2099, 1, 1).AddHours(1)
            });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task RefreshPass_DeletesProgrammesThatEndedMoreThanADayAgo()
    {
        await SeedGuideAndProgrammesAsync();

        var refresh = new IptvEpgRefreshService(_provider, NullLogger<IptvEpgRefreshService>.Instance);
        await refresh.RunRefreshPassAsync(CancellationToken.None);

        await using var verifyDb = CreateDb();
        var titles = await verifyDb.EpgPrograms.Select(p => p.Title).ToListAsync();
        titles.Should().BeEquivalentTo(new[] { "Recent", "Future" },
            "the pass deletes the programme that ended more than a day ago");
    }

    [Fact]
    public async Task RefreshPass_LeavesProgrammesWhenEpgRefreshIsDisabled()
    {
        var configService = _provider.GetRequiredService<ConfigService>();
        var config = await configService.GetConfigAsync();
        config.EpgRefreshHours = 0;
        config.IptvPlaylistRefreshHours = 0;
        await configService.SaveConfigAsync(config);

        await SeedGuideAndProgrammesAsync();

        var refresh = new IptvEpgRefreshService(_provider, NullLogger<IptvEpgRefreshService>.Instance);
        await refresh.RunRefreshPassAsync(CancellationToken.None);

        await using var verifyDb = CreateDb();
        var titles = await verifyDb.EpgPrograms.Select(p => p.Title).ToListAsync();
        titles.Should().BeEquivalentTo(new[] { "Old", "Recent", "Future" },
            "a disabled EPG refresh runs no cleanup");
    }
}
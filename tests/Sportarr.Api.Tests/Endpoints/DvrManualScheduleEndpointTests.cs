using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Data;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Validators;

namespace Sportarr.Api.Tests.Endpoints;

// A manual schedule for an event replaces that event's own Scheduled row.
public class DvrManualScheduleEndpointTests
{
    private const int EventE = 7011;
    private const int EventF = 7012;
    private const int ChannelA = 41;
    private const int ChannelB = 42;

    [Fact]
    public async Task ManualScheduleForAnEventWithAScheduledRowSucceeds()
    {
        await using var server = await ScheduleServer.StartAsync();
        var scheduledStart = DateTime.UtcNow.AddHours(1);
        var scheduledEnd = DateTime.UtcNow.AddHours(2);
        await server.AddScheduledRowAsync(44101, ChannelA, EventE, scheduledStart, scheduledEnd);

        using var response = await server.Client.PostAsJsonAsync("api/dvr/recordings", new
        {
            eventId = EventE,
            channelId = ChannelB,
            scheduledStart,
            scheduledEnd,
            method = "Live",
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(ChannelB, body.GetProperty("channelId").GetInt32());
        Assert.Equal(EventE, body.GetProperty("eventId").GetInt32());

        using var oldRecording = await server.Client.GetAsync("api/dvr/recordings/44101");
        Assert.Equal(HttpStatusCode.OK, oldRecording.StatusCode);
        var oldBody = await oldRecording.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Cancelled", oldBody.GetProperty("status").GetString());
    }

    [Fact]
    public async Task ManualScheduleForAnEventWithAnOverlappingRowForAnotherEventStillConflicts()
    {
        await using var server = await ScheduleServer.StartAsync();
        var scheduledStart = DateTime.UtcNow.AddHours(1);
        var scheduledEnd = DateTime.UtcNow.AddHours(2);
        // A Scheduled row for a different event already fills the source's
        // one stream, and the new schedule does not replace it.
        await server.AddScheduledRowAsync(44102, ChannelA, EventE, scheduledStart, scheduledEnd);

        using var response = await server.Client.PostAsJsonAsync("api/dvr/recordings", new
        {
            eventId = EventF,
            channelId = ChannelB,
            scheduledStart,
            scheduledEnd,
            method = "Live",
        });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("MaxStreams", body.GetProperty("error").GetString());

        using var oldRecording = await server.Client.GetAsync("api/dvr/recordings/44102");
        Assert.Equal(HttpStatusCode.OK, oldRecording.StatusCode);
        var oldBody = await oldRecording.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Scheduled", oldBody.GetProperty("status").GetString());
    }

    [Fact]
    public async Task AManualScheduleWithAnAutomaticBodyFlagStillCreatesTheRow()
    {
        await using var server = await ScheduleServer.StartAsync();
        await server.RestrictLeagueWindowAsync(1, 14);
        var oldEventId = 7013;
        await server.AddEventAsync(oldEventId, DateTime.UtcNow.AddDays(-20));
        var scheduledStart = DateTime.UtcNow.AddHours(1);
        var scheduledEnd = DateTime.UtcNow.AddHours(2);

        using var response = await server.Client.PostAsJsonAsync("api/dvr/recordings", new
        {
            eventId = oldEventId,
            channelId = ChannelB,
            scheduledStart,
            scheduledEnd,
            method = "Live",
            isAutomatic = true,
        });

        // The user's own schedule is never automatic: a body flag cannot
        // turn it into a request the league window refuses, which would
        // leave the handler dereferencing a null recording.
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private sealed class ScheduleServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly SqliteConnection _connection;
        private readonly string _dataPath;
        public HttpClient Client { get; }

        private ScheduleServer(WebApplication app, SqliteConnection connection, string dataPath)
        {
            _app = app;
            _connection = connection;
            _dataPath = dataPath;
            Client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        }

        private SportarrDbContext CreateDb() =>
            new(new DbContextOptionsBuilder<SportarrDbContext>().UseSqlite(_connection).Options);

        public async Task AddScheduledRowAsync(int id, int channelId, int eventId, DateTime start, DateTime end)
        {
            await using var db = CreateDb();
            db.DvrRecordings.Add(new DvrRecording
            {
                Id = id, ChannelId = channelId, EventId = eventId, Title = $"Auto {id}",
                Status = DvrRecordingStatus.Scheduled, Method = DvrRecordingMethod.Live,
                ScheduledStart = start, ScheduledEnd = end, PostPadding = 0,
                Created = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        public async Task RestrictLeagueWindowAsync(int leagueId, int maxAgeDays)
        {
            await using var db = CreateDb();
            var league = await db.Leagues.SingleAsync(l => l.Id == leagueId);
            league.AutomaticMissingMaxAgeDays = maxAgeDays;
            await db.SaveChangesAsync();
        }

        public async Task AddEventAsync(int id, DateTime eventDate)
        {
            await using var db = CreateDb();
            db.Events.Add(new Event
            {
                Id = id, LeagueId = 1, Title = $"Fixture Event {id}", Sport = "Football",
                ExternalId = $"ev-0000{id}", EventDate = eventDate,
            });
            await db.SaveChangesAsync();
        }

        public static async Task<ScheduleServer> StartAsync()
        {
            var dataPath = Path.Combine(Path.GetTempPath(), $"dvr-manual-schedule-api-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dataPath);
            // SettingsUpgradeLevel 999 marks the config as fully upgraded, so the
            // first read does not reset DvrConflictPolicy and the DVR caps in between.
            await File.WriteAllTextAsync(Path.Combine(dataPath, "config.xml"),
                "<Config><SettingsUpgradeLevel>999</SettingsUpgradeLevel></Config>");

            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<SportarrDbContext>().UseSqlite(connection).Options;
            await using (var seed = new SportarrDbContext(options))
            {
                await seed.Database.EnsureCreatedAsync();
                seed.Leagues.Add(new League { Id = 1, Name = "Fixture", Sport = "Football", ExternalId = "lg-000101" });
                seed.Events.Add(new Event { Id = EventE, LeagueId = 1, Title = "Fixture Event E", Sport = "Football", ExternalId = "ev-000101", EventDate = DateTime.UtcNow.AddHours(1) });
                seed.Events.Add(new Event { Id = EventF, LeagueId = 1, Title = "Fixture Event F", Sport = "Football", ExternalId = "ev-000102", EventDate = DateTime.UtcNow.AddHours(1) });
                seed.IptvSources.Add(new IptvSource { Id = 1, Name = "Fixture", Url = "https://iptv.invalid/list", MaxStreams = 1 });
                seed.IptvChannels.AddRange(
                    new IptvChannel { Id = ChannelA, SourceId = 1, Name = "Fixture Channel A", StreamUrl = "https://iptv.invalid/stream" },
                    new IptvChannel { Id = ChannelB, SourceId = 1, Name = "Fixture Channel B", StreamUrl = "https://iptv.invalid/backup" });
                await seed.SaveChangesAsync();
            }

            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sportarr:DataPath"] = dataPath
            });
            builder.Services.AddSingleton<ConfigService>();
            builder.Services.AddValidatorsFromAssemblyContaining<ScheduleDvrRecordingRequestValidator>();
            builder.Services.AddScoped(_ => new SportarrDbContext(options));
            builder.Services.AddSingleton(sp => new FFmpegRecorderService(
                NullLogger<FFmpegRecorderService>.Instance, sp.GetRequiredService<ConfigService>(), null!));
            builder.Services.AddScoped(sp => new DvrRecordingService(NullLogger<DvrRecordingService>.Instance,
                sp.GetRequiredService<SportarrDbContext>(), sp.GetRequiredService<FFmpegRecorderService>(), null!,
                sp.GetRequiredService<ConfigService>(), null!, null!, null!, null!, null!, new DvrEarlyFinishGuard()));
            foreach (var type in new[]
            {
                typeof(DvrQualityScoreCalculator), typeof(EventDvrService), typeof(IptvOrgSyncService),
                typeof(EventChannelResolverService), typeof(DvrAutoSchedulerService),
                typeof(DvrChannelReresolveService), typeof(DiskSpaceService)
            })
            {
                builder.Services.AddScoped(type, _ => throw new InvalidOperationException("These tests must not resolve unrelated services."));
            }
            var app = builder.Build();
            app.Urls.Add("http://127.0.0.1:0");
            app.MapDvrEndpoints();
            await app.StartAsync();
            return new ScheduleServer(app, connection, dataPath);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
            await _connection.DisposeAsync();
            Directory.Delete(_dataPath, recursive: true);
        }
    }
}

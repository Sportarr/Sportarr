using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Data;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Interfaces;
using Sportarr.Api.Validators;
using Xunit;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue #504: team and league recording priority ranks under the Preempt
/// conflict policy. The lowest-ranked overlapping Scheduled recording gives
/// its stream slot to a higher-ranked event; a booking that does not land
/// cancels nothing; the event that lost the slot is searched by the backlog
/// pass once it has aired.
/// </summary>
public class DvrSlotPriorityTests
{
    // One event per rank: home team rank 5, 4, 1 and 0, plus league-ranked
    // events without teams (league 1 takes the fixture rank, league 2 stays 0).
    private const int EventHigh = 7101;
    private const int EventMid = 7102;
    private const int EventLow = 7103;
    private const int EventPlain = 7104;
    private const int EventLeagueTwo = 7105;
    private const int EventLeagueRanked = 7106;

    private const int ChannelA = 1;
    private const int ChannelB = 2;
    private const int ChannelC = 3;

    [Fact]
    public async Task PreemptCancelsTheLowestPriorityRecordingNotTheOldest()
    {
        await using var fixture = await Fixture.CreateAsync(sourceMaxStreams: 2);
        var older = await fixture.AddScheduledAsync(ChannelA, EventMid, DateTime.UtcNow.AddHours(-2));
        var newer = await fixture.AddScheduledAsync(ChannelB, EventLow, DateTime.UtcNow.AddHours(-1));

        var recording = await fixture.Service.ScheduleRecordingAsync(
            Request(EventHigh, ChannelC, isManual: true));

        recording.Status.Should().Be(DvrRecordingStatus.Scheduled);

        (await fixture.ReadAsync(newer)).Status.Should().Be(DvrRecordingStatus.Cancelled,
            "the rank-1 recording is the lowest-ranked victim even though it was booked later");
        (await fixture.ReadAsync(newer)).ErrorMessage.Should()
            .Contain("Preempted by a higher-priority schedule");
        (await fixture.PreemptedFlagAsync(EventLow)).Should().BeTrue();

        (await fixture.ReadAsync(older)).Status.Should().Be(DvrRecordingStatus.Scheduled,
            "the rank-4 recording outranks the rank-1 victim");
        (await fixture.PreemptedFlagAsync(EventMid)).Should().BeFalse();
    }

    [Fact]
    public async Task LowerPriorityRequestIsRefusedWhileTheHigherPriorityRecordingHoldsTheSlot()
    {
        await using var fixture = await Fixture.CreateAsync();
        var holder = await fixture.AddScheduledAsync(ChannelA, EventHigh, DateTime.UtcNow.AddHours(-1));

        var act = () => fixture.Service.ScheduleRecordingAsync(
            Request(EventPlain, ChannelB, isManual: true));

        await act.Should().ThrowAsync<InvalidOperationException>();

        (await fixture.ReadAsync(holder)).Status.Should().Be(DvrRecordingStatus.Scheduled,
            "the rank-5 recording keeps its slot against a rank-0 request");
        (await fixture.PreemptedFlagAsync(EventPlain)).Should().BeFalse(
            "a manual request is the user's own action and is never flagged");
    }

    [Fact]
    public async Task RefusedAutomaticLowerPriorityRequestFlagsItsEvent()
    {
        await using var fixture = await Fixture.CreateAsync();
        var holder = await fixture.AddScheduledAsync(ChannelA, EventHigh, DateTime.UtcNow.AddHours(-1));

        var act = () => fixture.Service.ScheduleRecordingAsync(
            Request(EventPlain, ChannelB, isAutomatic: true));

        await act.Should().ThrowAsync<InvalidOperationException>();

        (await fixture.ReadAsync(holder)).Status.Should().Be(DvrRecordingStatus.Scheduled);
        (await fixture.PreemptedFlagAsync(EventPlain)).Should().BeTrue(
            "the lost event still owes itself a backlog search");
    }

    [Fact]
    public async Task RefusedBookingLeavesThePreemptedRecordingAlone()
    {
        await using var fixture = await Fixture.CreateAsync(automaticMissingEnabled: false);
        var holder = await fixture.AddScheduledAsync(ChannelA, EventPlain, DateTime.UtcNow.AddHours(-1));

        // The rank-5 request would preempt the rank-0 holder, but its league
        // refuses automatic acquisition, so the booking never lands.
        var result = await fixture.Service.ScheduleRecordingAsync(
            Request(EventMid, ChannelB, isAutomatic: true));

        result.Should().BeNull();
        (await fixture.ReadAsync(holder)).Status.Should().Be(DvrRecordingStatus.Scheduled,
            "a booking that ends without a new row cancels nothing");
        (await fixture.PreemptedFlagAsync(EventPlain)).Should().BeFalse();
        (await fixture.RecordingCountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task LeaguePriorityRanksTheEventWithoutTeamRanks()
    {
        await using var fixture = await Fixture.CreateAsync(leaguePriority: 3);
        var holder = await fixture.AddScheduledAsync(ChannelA, EventLeagueRanked, DateTime.UtcNow.AddHours(-1));

        var act = () => fixture.Service.ScheduleRecordingAsync(
            Request(EventLeagueTwo, ChannelB, isManual: true));

        await act.Should().ThrowAsync<InvalidOperationException>();

        (await fixture.ReadAsync(holder)).Status.Should().Be(DvrRecordingStatus.Scheduled,
            "the league rank-3 event keeps its slot against a league rank-0 request");
    }

    [Fact]
    public async Task BacklogSearchesAPreemptedEventWithoutTheLeagueOptIn()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: false, relational: true);
        var league = await rig.Db.Leagues.SingleAsync();
        league.SearchForMissingEvents = false;
        rig.Event.EventDate = DateTime.UtcNow.AddHours(-5);
        rig.Event.PreemptedSearchPending = true;
        await rig.Db.SaveChangesAsync();

        var backlog = new BacklogSearchService(rig.Services, NullLogger<BacklogSearchService>.Instance);
        await backlog.PassAsync(CancellationToken.None);

        rig.Transport.SourceRequests.Should().NotBeEmpty(
            "a flagged event is searched even when its league has not opted in");
        var evt = await rig.Db.Events.AsNoTracking().SingleAsync(e => e.Id == rig.Event.Id);
        evt.PreemptedSearchPending.Should().BeFalse("the search ran, so the flag is cleared");
    }

    [Fact]
    public async Task BacklogClearsTheFlagOfAPreemptedEventOutsideTheLeagueWindow()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: false, relational: true);
        var league = await rig.Db.Leagues.SingleAsync();
        league.SearchForMissingEvents = false;
        league.AutomaticMissingMaxAgeDays = 7;
        rig.Event.EventDate = DateTime.UtcNow.AddDays(-8);
        rig.Event.PreemptedSearchPending = true;
        await rig.Db.SaveChangesAsync();

        var backlog = new BacklogSearchService(rig.Services, NullLogger<BacklogSearchService>.Instance);
        await backlog.PassAsync(CancellationToken.None);

        rig.Transport.SourceRequests.Should().BeEmpty(
            "the event is outside the league's 7-day automatic missing window");
        var evt = await rig.Db.Events.AsNoTracking().SingleAsync(e => e.Id == rig.Event.Id);
        evt.PreemptedSearchPending.Should().BeFalse(
            "the pass considered the event, so the badge stops promising a search that will not run");
    }

    [Fact]
    public async Task TeamPriorityRankIsStored()
    {
        await using var fixture = await Fixture.CreateAsync();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddValidatorsFromAssemblyContaining<UpdateTeamPriorityRequestValidator>();
        builder.Services.AddSingleton(fixture.Db);
        // The file's other endpoints reference these services. Minimal API binds an
        // unregistered complex parameter from the body, and the GET handlers in the
        // file refuse an inferred body, so the host needs the registrations even
        // though the priority endpoint resolves none of them.
        foreach (var type in new[]
        {
            typeof(SportarrApiClient), typeof(TeamLeagueDiscoveryService),
            typeof(ConfigService), typeof(ITaskService),
        })
        {
            builder.Services.AddScoped(type, _ => throw new InvalidOperationException("The priority endpoint must not resolve unrelated services."));
        }
        var app = builder.Build();
        app.MapFollowedTeamsAndTeamsEndpoints();
        await app.StartAsync();
        try
        {
            var client = app.GetTestClient();

            using (var response = await client.PutAsJsonAsync("/api/teams/4/priority", new { priority = 7 }))
            {
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
                body.GetProperty("id").GetInt32().Should().Be(4);
                body.GetProperty("priority").GetInt32().Should().Be(7);
            }

            (await fixture.Db.Teams.AsNoTracking().SingleAsync(t => t.Id == 4)).Priority.Should().Be(7);

            using (var response = await client.PutAsJsonAsync("/api/teams/4/priority", new { priority = -1 }))
            {
                response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            }
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task GetLeagueReturnsTheStoredPriority()
    {
        await using var fixture = await Fixture.CreateAsync(leaguePriority: 5);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(fixture.Db);
        builder.Services.AddSingleton(new FileNamingService(NullLogger<FileNamingService>.Instance));
        // The file's other endpoints reference these services. Minimal API binds an
        // unregistered complex parameter from the body, and the GET handlers in the
        // file refuse an inferred body, so the host needs the registrations even
        // though the league GET resolves only the database and the folder namer.
        foreach (var type in new[]
        {
            typeof(ConfigService), typeof(SportarrApiClient), typeof(FileRenameService),
            typeof(TaskService), typeof(NotificationService), typeof(ImportMatchingService),
            typeof(EventQueryService), typeof(LeagueAddService), typeof(LeagueMoveService),
            typeof(LeagueEventSyncService), typeof(EventStreamService), typeof(IMetadataWriterService),
        })
        {
            builder.Services.AddSingleton(type, _ => throw new InvalidOperationException(
                "The league GET must not resolve unrelated services."));
        }
        var app = builder.Build();
        app.MapLeagueEndpoints();
        await app.StartAsync();
        try
        {
            var client = app.GetTestClient();

            using var response = await client.GetAsync("/api/leagues/1");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            body.GetProperty("priority").GetInt32().Should().Be(5,
                "the edit modal initializes its priority input from this response");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task EqualRanksStillCancelTheOldestScheduledRecording()
    {
        await using var fixture = await Fixture.CreateAsync();
        var oldest = await fixture.AddScheduledAsync(ChannelA, EventPlain, DateTime.UtcNow.AddHours(-2));
        var second = await fixture.AddScheduledAsync(ChannelB, EventLeagueRanked, DateTime.UtcNow.AddHours(-1));

        var recording = await fixture.Service.ScheduleRecordingAsync(
            Request(EventLeagueTwo, ChannelC, isManual: true));

        recording.Status.Should().Be(DvrRecordingStatus.Scheduled);
        (await fixture.ReadAsync(oldest)).Status.Should().Be(DvrRecordingStatus.Cancelled,
            "with all ranks at 0 the oldest booking still loses the slot");
        (await fixture.ReadAsync(second)).Status.Should().Be(DvrRecordingStatus.Scheduled);
    }

    private static ScheduleDvrRecordingRequest Request(int eventId, int channelId,
        bool isManual = false, bool isAutomatic = false) => new()
    {
        EventId = eventId,
        ChannelId = channelId,
        ScheduledStart = DateTime.UtcNow.AddHours(1),
        ScheduledEnd = DateTime.UtcNow.AddHours(2),
        Method = DvrRecordingMethod.Live,
        IsManual = isManual,
        IsAutomatic = isAutomatic,
    };

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _connectionString;
        private readonly string _directory;
        private readonly List<SportarrDbContext> _contexts = new();
        private int _nextRecordingId = 91000;
        public SportarrDbContext Db { get; }
        public DvrRecordingService Service { get; }

        private Fixture(string connectionString, string directory, SportarrDbContext db, DvrRecordingService service)
        {
            _connectionString = connectionString;
            _directory = directory;
            Db = db;
            Service = service;
            _contexts.Add(db);
        }

        public async Task<DvrRecording> ReadAsync(int id)
        {
            await using var reader = NewReader();
            return await reader.DvrRecordings.AsNoTracking().SingleAsync(r => r.Id == id);
        }

        public async Task<int> RecordingCountAsync()
        {
            await using var reader = NewReader();
            return await reader.DvrRecordings.AsNoTracking().CountAsync();
        }

        public async Task<bool> PreemptedFlagAsync(int eventId)
        {
            await using var reader = NewReader();
            return await reader.Events.AsNoTracking()
                .Where(e => e.Id == eventId)
                .Select(e => e.PreemptedSearchPending)
                .SingleAsync();
        }

        public async Task<int> AddScheduledAsync(int channelId, int eventId, DateTime created)
        {
            var begin = DateTime.UtcNow.AddMinutes(-30);
            var recording = new DvrRecording
            {
                Id = ++_nextRecordingId,
                ChannelId = channelId,
                EventId = eventId,
                Title = $"Auto {eventId}",
                Status = DvrRecordingStatus.Scheduled,
                Method = DvrRecordingMethod.Live,
                ScheduledStart = begin,
                ScheduledEnd = begin.AddHours(2),
                PrePadding = 0,
                PostPadding = 0,
                Created = created,
            };
            Db.DvrRecordings.Add(recording);
            await Db.SaveChangesAsync();
            return recording.Id;
        }

        private SportarrDbContext NewReader() =>
            new(new DbContextOptionsBuilder<SportarrDbContext>().UseSqlite(_connectionString).Options);

        public static async Task<Fixture> CreateAsync(int sourceMaxStreams = 1,
            bool automaticMissingEnabled = true, int leaguePriority = 0)
        {
            var directory = Path.Combine(Path.GetTempPath(), $"dvr-slot-priority-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sportarr:DataPath"] = directory,
                ["SportarrApi:BaseUrl"] = "https://metadata.invalid/api/v2/json",
            }).Build();
            var config = new ConfigService(configuration, NullLogger<ConfigService>.Instance);
            var settings = await config.GetConfigAsync();
            settings.DvrConflictPolicy = "Preempt";
            settings.DvrMaxConcurrentRecordings = 0;
            await config.SaveConfigAsync(settings);

            var connectionString = $"Data Source={Path.Combine(directory, "test.db")};Default Timeout=30;Pooling=False";
            await using (var seed = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
                .UseSqlite(connectionString).Options))
            {
                await seed.Database.EnsureCreatedAsync();
                seed.Leagues.Add(new League { Id = 1, Name = "Fixture", Sport = "Soccer", ExternalId = "lg-000001",
                    AutomaticMissingEnabled = automaticMissingEnabled, Priority = leaguePriority });
                seed.Leagues.Add(new League { Id = 2, Name = "Second", Sport = "Soccer", ExternalId = "lg-000002" });
                seed.Teams.AddRange(
                    new Team { Id = 1, Name = "Ranked Five", Sport = "Soccer", ExternalId = "tm-000001", Priority = 5 },
                    new Team { Id = 2, Name = "Ranked Four", Sport = "Soccer", ExternalId = "tm-000002", Priority = 4 },
                    new Team { Id = 3, Name = "Ranked One", Sport = "Soccer", ExternalId = "tm-000003", Priority = 1 },
                    new Team { Id = 4, Name = "Unranked", Sport = "Soccer", ExternalId = "tm-000004", Priority = 0 });
                var eventDate = DateTime.UtcNow.AddHours(1);
                seed.Events.AddRange(
                    new Event { Id = EventHigh, LeagueId = 1, HomeTeamId = 1, Title = "High vs Unranked", Sport = "Soccer", ExternalId = "ev-07101", EventDate = eventDate },
                    new Event { Id = EventMid, LeagueId = 1, HomeTeamId = 2, Title = "Mid vs Unranked", Sport = "Soccer", ExternalId = "ev-07102", EventDate = eventDate },
                    new Event { Id = EventLow, LeagueId = 1, HomeTeamId = 3, Title = "Low vs Unranked", Sport = "Soccer", ExternalId = "ev-07103", EventDate = eventDate },
                    new Event { Id = EventPlain, LeagueId = 1, HomeTeamId = 4, Title = "Plain vs Unranked", Sport = "Soccer", ExternalId = "ev-07104", EventDate = eventDate },
                    new Event { Id = EventLeagueTwo, LeagueId = 2, Title = "League Two Event", Sport = "Soccer", ExternalId = "ev-07105", EventDate = eventDate },
                    new Event { Id = EventLeagueRanked, LeagueId = 1, Title = "League Ranked Event", Sport = "Soccer", ExternalId = "ev-07106", EventDate = eventDate });
                seed.IptvSources.Add(new IptvSource { Id = 1, Name = "Fixture", Url = "https://iptv.invalid/list", MaxStreams = sourceMaxStreams });
                seed.IptvChannels.AddRange(
                    new IptvChannel { Id = ChannelA, SourceId = 1, Name = "Fixture Channel A", StreamUrl = "https://iptv.invalid/stream" },
                    new IptvChannel { Id = ChannelB, SourceId = 1, Name = "Fixture Channel B", StreamUrl = "https://iptv.invalid/backup" },
                    new IptvChannel { Id = ChannelC, SourceId = 1, Name = "Fixture Channel C", StreamUrl = "https://iptv.invalid/tertiary" });
                await seed.SaveChangesAsync();
            }

            var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
                .UseSqlite(connectionString).Options);
            var recorder = new FFmpegRecorderService(NullLogger<FFmpegRecorderService>.Instance, config, null!);
            var service = new DvrRecordingService(NullLogger<DvrRecordingService>.Instance, db,
                recorder, null!, config, null!, null!, null!, null!, null!, new DvrEarlyFinishGuard());
            return new Fixture(connectionString, directory, db, service);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var context in _contexts)
                await context.DisposeAsync();
            Directory.Delete(_directory, recursive: true);
        }
    }
}

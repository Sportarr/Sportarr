using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Endpoints;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Interfaces;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// A category set to Off (preseason, postseason, finals) keeps its games in
/// the schedule but does not monitor them. Before this, the sync removed
/// them, so a cup synced only part of its games and a league with no teams
/// picked lost its playoffs and its final.
/// </summary>
public class OffCategoryKeepsEventsTests
{
    private const string LeagueExternalId = "lg-offcat";

    private sealed record WireGame(string Id, string Round, string Home, string Away);

    // Round 1 is a regular game, 125 a quarter-final and 200 the final.
    private static readonly WireGame RegularAb = new("ev-r1-ab", "1", "tm-a", "tm-b");
    private static readonly WireGame RegularCd = new("ev-r1-cd", "1", "tm-c", "tm-d");
    private static readonly WireGame QuarterAc = new("ev-qf-ac", "125", "tm-a", "tm-c");
    private static readonly WireGame QuarterBd = new("ev-qf-bd", "125", "tm-b", "tm-d");
    private static readonly WireGame FinalBd = new("ev-f-bd", "200", "tm-b", "tm-d");

    private static readonly WireGame[] Schedule = { RegularAb, RegularCd, QuarterAc, QuarterBd, FinalBd };

    private static readonly string Season = (DateTime.UtcNow.Year + 1).ToString();

    private static async Task<(PartIdentityIntegrationHarness Rig, int LeagueId)> RigAsync(
        SpecialEventTeamMode mode, params string[] teams) => await RigAsync(mode, keepAllEvents: false, teams);

    private static async Task<(PartIdentityIntegrationHarness Rig, int LeagueId)> RigAsync(
        SpecialEventTeamMode mode, bool keepAllEvents, params string[] teams)
    {
        var rig = await PartIdentityIntegrationHarness.CreateAsync(title: "Fixture", sport: "Soccer",
            leagueName: "Off Category Cup", relational: true, multipart: false);
        var league = await rig.Db.Leagues.SingleAsync(l => l.Id == rig.Event.LeagueId);
        league.ExternalId = LeagueExternalId;
        league.Sport = "Soccer";
        league.SportFormat = null;
        league.Monitored = true;
        league.MonitorType = MonitorType.All;
        league.MonitoredParts = null;
        league.MonitorFinals = mode == SpecialEventTeamMode.AllTeams;
        league.MonitorPlayoffs = mode == SpecialEventTeamMode.AllTeams;
        league.MonitorPreseason = mode == SpecialEventTeamMode.AllTeams;
        league.FinalTeamMode = mode;
        league.PlayoffTeamMode = mode;
        league.PreseasonTeamMode = mode;
        league.KeepAllEvents = keepAllEvents;
        // A fresh stamp skips the league metadata lookup.
        league.LastUpdate = DateTime.UtcNow;
        rig.Db.Events.Remove(rig.Event);
        foreach (var teamId in teams)
        {
            var team = new Team { ExternalId = teamId, Name = teamId, LeagueId = league.Id, Sport = "Soccer" };
            rig.Db.Teams.Add(team);
            await rig.Db.SaveChangesAsync();
            rig.Db.LeagueTeams.Add(new LeagueTeam { LeagueId = league.Id, TeamId = team.Id, Monitored = true });
        }
        await rig.Db.SaveChangesAsync();
        return (rig, league.Id);
    }

    private static LeagueEventSyncService Sync(PartIdentityIntegrationHarness rig, WireGame[] schedule)
    {
        var api = new SportarrApiClient(new HttpClient(new FakeHub(schedule)), NullLogger<SportarrApiClient>.Instance,
            rig.Services.GetRequiredService<IConfiguration>(), rig.Services.GetRequiredService<ConfigService>(),
            new MemoryCache(new MemoryCacheOptions()));
        var rename = ActivatorUtilities.CreateInstance<FileRenameService>(rig.Services, api);
        var stream = ActivatorUtilities.CreateInstance<EventStreamService>(rig.Services);
        return ActivatorUtilities.CreateInstance<LeagueEventSyncService>(rig.Services, api, rename, stream);
    }

    private static async Task SyncAsync(PartIdentityIntegrationHarness rig, int leagueId, WireGame[]? schedule = null)
    {
        var result = await Sync(rig, schedule ?? Schedule).SyncLeagueEventsAsync(leagueId, new List<string> { Season });
        result.Success.Should().BeTrue(result.Message);
        rig.Db.ChangeTracker.Clear();
    }

    private static async Task<Dictionary<string, Event>> StoredAsync(PartIdentityIntegrationHarness rig, int leagueId)
    {
        rig.Db.ChangeTracker.Clear();
        return await rig.Db.Events.AsNoTracking().Where(e => e.LeagueId == leagueId)
            .ToDictionaryAsync(e => e.ExternalId!, e => e);
    }

    [Fact]
    public async Task NoTeamLeague_WithOff_KeepsEveryKnockoutGameUnmonitored()
    {
        var (rig, leagueId) = await RigAsync(SpecialEventTeamMode.Off);
        await using var _ = rig;

        await SyncAsync(rig, leagueId);

        var stored = await StoredAsync(rig, leagueId);
        stored.Keys.Should().BeEquivalentTo(Schedule.Select(g => g.Id), "Off no longer removes games");
        stored[RegularAb.Id].Monitored.Should().BeTrue();
        stored[RegularCd.Id].Monitored.Should().BeTrue();
        stored[QuarterAc.Id].Monitored.Should().BeFalse();
        stored[QuarterBd.Id].Monitored.Should().BeFalse();
        stored[FinalBd.Id].Monitored.Should().BeFalse();
    }

    [Fact]
    public async Task TeamLeague_WithOff_KeepsTheSelectedTeamsPlayoffUnmonitored_AndDropsOtherPlayoffs()
    {
        var (rig, leagueId) = await RigAsync(SpecialEventTeamMode.Off, "tm-a");
        await using var _ = rig;

        await SyncAsync(rig, leagueId);

        var stored = await StoredAsync(rig, leagueId);
        stored.Keys.Should().BeEquivalentTo(new[] { RegularAb.Id, QuarterAc.Id });
        stored[RegularAb.Id].Monitored.Should().BeTrue();
        stored[QuarterAc.Id].Monitored.Should().BeFalse("its category is Off");
    }

    [Fact]
    public async Task AllTeams_KeepsAndMonitorsEveryKnockoutGame()
    {
        var (rig, leagueId) = await RigAsync(SpecialEventTeamMode.AllTeams, "tm-a");
        await using var _ = rig;

        await SyncAsync(rig, leagueId);

        var stored = await StoredAsync(rig, leagueId);
        stored.Keys.Should().BeEquivalentTo(new[] { RegularAb.Id, QuarterAc.Id, QuarterBd.Id, FinalBd.Id });
        stored.Values.Should().AllSatisfy(e => e.Monitored.Should().BeTrue());
    }

    [Fact]
    public async Task AManualPick_SurvivesARoundChangeIntoAnOffCategory()
    {
        var (rig, leagueId) = await RigAsync(SpecialEventTeamMode.Off);
        await using var _ = rig;
        var regularFirst = new[] { RegularAb, RegularCd, QuarterAc, QuarterBd with { Round = "1" }, FinalBd };
        await SyncAsync(rig, leagueId, regularFirst);

        // What the single-event toggle stores.
        var picked = await rig.Db.Events.SingleAsync(e => e.ExternalId == QuarterBd.Id);
        picked.Monitored = true;
        picked.ManuallyMonitored = true;
        await rig.Db.SaveChangesAsync();

        // The hub now names the game a quarter-final, which is Off.
        await SyncAsync(rig, leagueId);

        (await StoredAsync(rig, leagueId))[QuarterBd.Id].Monitored.Should().BeTrue("the user picked it");
    }

    [Fact]
    public async Task KeepAllEvents_WithOff_KeepsEveryGame_AndMonitorsOnlyTheTeamsRegularGame()
    {
        var (rig, leagueId) = await RigAsync(SpecialEventTeamMode.Off, keepAllEvents: true, "tm-a");
        await using var _ = rig;

        await SyncAsync(rig, leagueId);

        var stored = await StoredAsync(rig, leagueId);
        stored.Keys.Should().BeEquivalentTo(Schedule.Select(g => g.Id));
        stored.Values.Where(e => e.Monitored).Select(e => e.ExternalId).Should().Equal(RegularAb.Id);
    }

    [Fact]
    public async Task TeamLeague_Cleanup_StillRemovesAnotherTeamsFilelessPlayoffGame()
    {
        var (rig, leagueId) = await RigAsync(SpecialEventTeamMode.Off, "tm-a");
        await using var _ = rig;
        await SyncAsync(rig, leagueId);
        // A row from before the team selection narrowed.
        rig.Db.Events.Add(new Event
        {
            ExternalId = QuarterBd.Id, Title = "tm-b vs tm-d", Sport = "Soccer", LeagueId = leagueId,
            Season = Season, SeasonNumber = SeasonNumberParser.Parse(Season), Round = QuarterBd.Round,
            HomeTeamExternalId = QuarterBd.Home, AwayTeamExternalId = QuarterBd.Away,
            EventDate = new DateTime(DateTime.UtcNow.Year + 1, 3, 13, 15, 0, 0, DateTimeKind.Utc),
            Status = "Not Started", Monitored = false,
        });
        await rig.Db.SaveChangesAsync();

        await SyncAsync(rig, leagueId);

        var stored = await StoredAsync(rig, leagueId);
        stored.Should().NotContainKey(QuarterBd.Id, "the team filter still removes other teams' games");
        stored.Should().ContainKey(QuarterAc.Id);
    }

    [Fact]
    public async Task SwitchingACategoryToOff_UnmonitorsItsGames_AndKeepsThem()
    {
        var (rig, leagueId) = await RigAsync(SpecialEventTeamMode.AllTeams);
        await using var _ = rig;
        await SyncAsync(rig, leagueId);
        (await StoredAsync(rig, leagueId)).Values.Should().AllSatisfy(e => e.Monitored.Should().BeTrue());
        await using var app = await HostAsync(rig);
        using var client = app.GetTestClient();

        (await client.PutAsJsonAsync($"/api/leagues/{leagueId}",
            new { playoffTeamMode = "Off", finalTeamMode = "Off" })).EnsureSuccessStatusCode();

        var stored = await StoredAsync(rig, leagueId);
        stored.Keys.Should().BeEquivalentTo(Schedule.Select(g => g.Id));
        stored[RegularAb.Id].Monitored.Should().BeTrue();
        stored[QuarterAc.Id].Monitored.Should().BeFalse();
        stored[QuarterBd.Id].Monitored.Should().BeFalse();
        stored[FinalBd.Id].Monitored.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASeasonToggle_SurvivesALeagueSettingsSave(bool monitored)
    {
        var (rig, leagueId) = await RigAsync(SpecialEventTeamMode.Off);
        await using var _ = rig;
        await SyncAsync(rig, leagueId);
        await using var app = await HostAsync(rig);
        using var client = app.GetTestClient();

        (await client.PutAsJsonAsync($"/api/leagues/{leagueId}/seasons/{Season}/toggle", new { monitored }))
            .EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync($"/api/leagues/{leagueId}", new { monitorType = "Future" }))
            .EnsureSuccessStatusCode();

        var stored = await StoredAsync(rig, leagueId);
        foreach (var offGame in new[] { QuarterAc, QuarterBd, FinalBd })
        {
            stored[offGame.Id].Monitored.Should().Be(monitored, $"{offGame.Id} follows the season toggle");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASeasonToggledOnThenOff_KeepsItsOffGamesUnmonitored_AfterASettingsSave(bool keepAllWithTeam)
    {
        var (rig, leagueId) = keepAllWithTeam
            ? await RigAsync(SpecialEventTeamMode.Off, keepAllEvents: true, "tm-a")
            : await RigAsync(SpecialEventTeamMode.Off);
        await using var _ = rig;
        await SyncAsync(rig, leagueId);
        await using var app = await HostAsync(rig);
        using var client = app.GetTestClient();

        foreach (var monitored in new[] { true, false })
        {
            (await client.PutAsJsonAsync($"/api/leagues/{leagueId}/seasons/{Season}/toggle", new { monitored }))
                .EnsureSuccessStatusCode();
        }
        (await client.PutAsJsonAsync($"/api/leagues/{leagueId}", new { monitorType = "Future" }))
            .EnsureSuccessStatusCode();

        var stored = await StoredAsync(rig, leagueId);
        // QuarterBd is outside the team selection in the KeepAllEvents case.
        foreach (var offGame in new[] { QuarterAc, QuarterBd, FinalBd })
        {
            stored[offGame.Id].Monitored.Should().BeFalse($"{offGame.Id} is Off and the season was unmonitored");
            stored[offGame.Id].ManuallyMonitored.Should().BeFalse();
        }
    }

    private static async Task<WebApplication> HostAsync(PartIdentityIntegrationHarness rig)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(rig.Db);
        foreach (var type in new[] {
            typeof(ConfigService), typeof(NotificationService), typeof(FileNamingService), typeof(SportarrApiClient),
            typeof(EventQueryService), typeof(IMetadataWriterService), typeof(LibraryImportService), typeof(FileImportService),
            typeof(EventPartDetector), typeof(DownloadClientService), typeof(PackImportService), typeof(CustomFormatService) })
            builder.Services.AddSingleton(type, rig.Services.GetRequiredService(type));
        builder.Services.AddSingleton(_ => ActivatorUtilities.CreateInstance<FileRenameService>(rig.Services));
        builder.Services.AddSingleton(_ => ActivatorUtilities.CreateInstance<TaskService>(rig.Services));
        builder.Services.AddSingleton(_ => ActivatorUtilities.CreateInstance<LeagueMoveService>(rig.Services));
        builder.Services.AddSingleton(_ => new ImportMatchingService(rig.Db,
            rig.Services.GetRequiredService<MediaFileParser>(),
            rig.Services.GetRequiredService<SportsFileNameParser>(),
            rig.Services.GetRequiredService<EventPartDetector>(),
            rig.Services.GetRequiredService<ILogger<ImportMatchingService>>()));
        // Sibling routes must resolve as services and must never run here.
        builder.Services.AddSingleton<EventStreamService>(_ => throw new InvalidOperationException("Unexpected event stream route"));
        builder.Services.AddSingleton<LeagueAddService>(_ => throw new InvalidOperationException("Unexpected league add route"));
        builder.Services.AddSingleton<LeagueEventSyncService>(_ => throw new InvalidOperationException("Unexpected league sync route"));
        builder.Services.AddSingleton<EventDvrService>(_ => throw new InvalidOperationException("Unexpected DVR route"));
        builder.Services.AddSingleton<SearchQueueService>(_ => throw new InvalidOperationException("Unexpected search queue route"));
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles);
        var app = builder.Build();
        app.MapLeagueEndpoints();
        app.MapEventEndpoints();
        await app.StartAsync();
        return app;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cleanup_KeepsStoredOffCategoryEvents(bool withTeams)
    {
        var (rig, leagueId) = withTeams
            ? await RigAsync(SpecialEventTeamMode.Off, "tm-a")
            : await RigAsync(SpecialEventTeamMode.Off);
        await using var _ = rig;
        await SyncAsync(rig, leagueId);
        var before = (await StoredAsync(rig, leagueId))[QuarterAc.Id];
        before.HasFile.Should().BeFalse();

        await SyncAsync(rig, leagueId);

        var after = await StoredAsync(rig, leagueId);
        after.Should().ContainKey(QuarterAc.Id, "the cleanup no longer removes file-less Off games");
        after[QuarterAc.Id].Id.Should().Be(before.Id);
        after[QuarterAc.Id].Monitored.Should().BeFalse();
    }

    [Fact]
    public async Task AGameThatMovesIntoAnOffCategory_IsUnmonitored()
    {
        var (rig, leagueId) = await RigAsync(SpecialEventTeamMode.Off);
        await using var _ = rig;
        var regularFirst = new[] { RegularAb, RegularCd, QuarterAc, QuarterBd with { Round = "1" }, FinalBd };
        await SyncAsync(rig, leagueId, regularFirst);
        (await StoredAsync(rig, leagueId))[QuarterBd.Id].Monitored.Should().BeTrue();

        await SyncAsync(rig, leagueId);

        (await StoredAsync(rig, leagueId))[QuarterBd.Id].Monitored.Should().BeFalse();
    }

    // Answers the schedule route of a single-season sync. Everything else is 404.
    private sealed class FakeHub(WireGame[] schedule) : HttpMessageHandler
    {
        private static object Wire(WireGame g, int index) => new Dictionary<string, object?>
        {
            ["idEvent"] = g.Id, ["strEvent"] = $"{g.Home} vs {g.Away}", ["strSport"] = "Soccer",
            ["idLeague"] = LeagueExternalId, ["strSeason"] = Season, ["intRound"] = g.Round,
            ["idHomeTeam"] = g.Home, ["idAwayTeam"] = g.Away, ["strHomeTeam"] = g.Home, ["strAwayTeam"] = g.Away,
            ["strTimestamp"] = $"{Season}-03-{10 + index:00}T15:00:00Z", ["dateEvent"] = $"{Season}-03-{10 + index:00}",
            ["strStatus"] = "Not Started",
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (!path.EndsWith($"/schedule/league/{LeagueExternalId}/{Season}", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var body = new { data = new { schedule = schedule.Select(Wire).ToArray() } };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
            });
        }
    }
}

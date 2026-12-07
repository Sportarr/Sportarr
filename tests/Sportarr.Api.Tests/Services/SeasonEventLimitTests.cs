using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Interfaces;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue #452. The data source can answer a season with fewer events
/// than the hub holds. The sync records the season, tells the user
/// through a notification, and the refresh message names it in the
/// task row.
/// </summary>
public class SeasonEventLimitTests
{
    // Each test starts with no remembered empty lookups and no
    // remembered short-season announcements.
    public SeasonEventLimitTests()
    {
        LeagueEventSyncService.ForgetEmptyLookups();
        LeagueEventSyncService.ForgetShortSeasonNotices();
    }

    private const string LeagueExternalId = "lg-cap452";
    private const string Season = "2026";

    [Fact]
    public void NoShortSeasonMeansNoNote()
    {
        new LeagueEventSyncResult { NewCount = 12 }
            .DescribePossiblyTruncatedSeasons().Should().BeNull();
    }

    [Fact]
    public void TheNoteNamesTheShortSeason()
    {
        var result = new LeagueEventSyncResult { NewCount = 3000 };
        result.PossiblyTruncatedSeasons.Add(Season);

        var note = result.DescribePossiblyTruncatedSeasons();

        note.Should().NotBeNull();
        note.Should().Contain(Season);
        note.Should().Contain("answered season " + Season);
        note.Should().Contain("Try Sync again later.");
        note.Should().NotContain("seasons");
    }

    [Fact]
    public void SeveralShortSeasonsAreNamedAsSeasons()
    {
        var result = new LeagueEventSyncResult { NewCount = 6000 };
        result.PossiblyTruncatedSeasons.Add("2025");
        result.PossiblyTruncatedSeasons.Add(Season);

        var note = result.DescribePossiblyTruncatedSeasons();

        note.Should().NotBeNull();
        note.Should().Contain("answered seasons 2025, 2026");
        note.Should().Contain("These seasons may have more events");
    }

    [Fact]
    public void TheTaskMessageCarriesTheSeasonLimitNote()
    {
        var result = new LeagueEventSyncResult { NewCount = 3000 };
        result.PossiblyTruncatedSeasons.Add(Season);

        var message = TaskService.WithSeasonLimitNote(
            "Refresh complete: 3000 new, 0 updated, 0 removed, 0 failed", result);

        message.Should().StartWith("Refresh complete: 3000 new, 0 updated, 0 removed, 0 failed.");
        message.Should().Contain(Season);
        message.Should().EndWith("Try Sync again later.");
    }

    [Fact]
    public async Task ASeasonAtTheLimitIsRecordedAsPossiblyTruncated()
    {
        var (rig, leagueId) = await RigAsync();
        await using var _ = rig;
        var sync = SyncService(rig, new FakeHub(LeagueEventSyncService.SeasonEventLimit));

        var result = await sync.SyncLeagueEventsAsync(leagueId, new List<string> { Season });

        result.Success.Should().BeTrue(result.Message);
        result.NewCount.Should().Be(LeagueEventSyncService.SeasonEventLimit,
            "every event the source served is new");
        result.PossiblyTruncatedSeasons.Should().Equal(Season);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(3001)]
    public async Task ASeasonNotAtTheLimitCarriesNoNote(int eventCount)
    {
        var (rig, leagueId) = await RigAsync();
        await using var _ = rig;
        var sync = SyncService(rig, new FakeHub(eventCount));

        var result = await sync.SyncLeagueEventsAsync(leagueId, new List<string> { Season });

        result.Success.Should().BeTrue(result.Message);
        result.PossiblyTruncatedSeasons.Should().BeEmpty();
        result.DescribePossiblyTruncatedSeasons().Should().BeNull();
    }

    [Fact]
    public async Task ASeasonShortAtAnySizeIsRecordedAsPossiblyTruncated()
    {
        // The issue's WTA Tour 2026 shape: the source answers 3000
        // while the hub holds 3212.
        var (rig, leagueId) = await RigAsync();
        await using var _ = rig;
        var sync = SyncService(rig, new FakeHub(3000, hubEpisodeCount: 3212));

        var result = await sync.SyncLeagueEventsAsync(leagueId, new List<string> { Season });

        result.Success.Should().BeTrue(result.Message);
        result.PossiblyTruncatedSeasons.Should().Equal(Season);
    }

    [Fact]
    public async Task ACompleteSeasonAtTheLimitCarriesNoNote()
    {
        // A season that really holds 3000 events is complete, even
        // though the count is the source limit.
        var (rig, leagueId) = await RigAsync();
        await using var _ = rig;
        var notifications = new RecordingNotifications();
        var sync = SyncService(rig, new FakeHub(3000, hubEpisodeCount: 3000), notifications);

        var result = await sync.SyncLeagueEventsAsync(leagueId, new List<string> { Season });

        result.Success.Should().BeTrue(result.Message);
        result.PossiblyTruncatedSeasons.Should().BeEmpty();
        notifications.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task ASyncOfAShortSeasonNotifiesTheUser()
    {
        var (rig, leagueId) = await RigAsync();
        await using var _ = rig;
        var notifications = new RecordingNotifications();
        var sync = SyncService(rig, new FakeHub(3000, hubEpisodeCount: 3212), notifications);

        await sync.SyncLeagueEventsAsync(leagueId, new List<string> { Season });

        notifications.Sent.Should().ContainSingle();
        var (trigger, title, message) = notifications.Sent.Single();
        trigger.Should().Be(NotificationTrigger.OnHealthIssue);
        title.Should().Contain("Event Limit Fixture");
        message.Should().Contain(Season);
        message.Should().Contain("fewer events than the hub holds");
        message.Should().EndWith("Try Sync again later.");
    }

    [Fact]
    public async Task AShortSeasonKeepsTheLocalEventsItLeftOut()
    {
        // The issue's shape: a previous sync stored the full 3212-event
        // season, then the source answers 3000. The events the short
        // answer omits stay local until a sync gets the whole season.
        var (rig, leagueId) = await RigAsync();
        await using var _ = rig;
        await SyncService(rig, new FakeHub(3212))
            .SyncLeagueEventsAsync(leagueId, new List<string> { Season });

        var result = await SyncService(rig, new FakeHub(3000, hubEpisodeCount: 3212))
            .SyncLeagueEventsAsync(leagueId, new List<string> { Season });

        result.Success.Should().BeTrue(result.Message);
        result.PossiblyTruncatedSeasons.Should().Equal(Season);
        (await rig.Db.Events.CountAsync(e => e.LeagueId == leagueId))
            .Should().Be(3212, "the short answer removed nothing it did not get");
    }

    [Fact]
    public async Task ASeasonThatStaysShortIsAnnouncedOnce()
    {
        var (rig, leagueId) = await RigAsync();
        await using var _ = rig;
        var notifications = new RecordingNotifications();
        var hub = new FakeHub(3000, hubEpisodeCount: 3212);

        await SyncService(rig, hub, notifications).SyncLeagueEventsAsync(leagueId, new List<string> { Season });
        await SyncService(rig, hub, notifications).SyncLeagueEventsAsync(leagueId, new List<string> { Season });

        notifications.Sent.Should().ContainSingle();
    }

    private static async Task<(PartIdentityIntegrationHarness Rig, int LeagueId)> RigAsync()
    {
        var rig = await PartIdentityIntegrationHarness.CreateAsync(title: "Cap Fixture Grand Prix", sport: "Motorsport",
            leagueName: "Event Limit Fixture", relational: true, multipart: false);
        var league = await rig.Db.Leagues.SingleAsync(l => l.Id == rig.Event.LeagueId);
        league.ExternalId = LeagueExternalId;
        league.SportFormat = "EventSport";
        league.MonitoredParts = null;
        league.MonitorType = MonitorType.All;
        // A fresh stamp skips the league metadata lookup.
        league.LastUpdate = DateTime.UtcNow;
        // The harness event plays no part here.
        rig.Db.Events.Remove(rig.Event);
        await rig.Db.SaveChangesAsync();
        return (rig, league.Id);
    }

    private static LeagueEventSyncService SyncService(PartIdentityIntegrationHarness rig, FakeHub hub,
        INotificationService? notifications = null)
    {
        var api = new SportarrApiClient(new HttpClient(hub), NullLogger<SportarrApiClient>.Instance,
            rig.Services.GetRequiredService<IConfiguration>(), rig.Services.GetRequiredService<ConfigService>(),
            new MemoryCache(new MemoryCacheOptions()));
        var rename = ActivatorUtilities.CreateInstance<FileRenameService>(rig.Services, api);
        var stream = ActivatorUtilities.CreateInstance<EventStreamService>(rig.Services);
        return notifications == null
            ? ActivatorUtilities.CreateInstance<LeagueEventSyncService>(rig.Services, api, rename, stream)
            : ActivatorUtilities.CreateInstance<LeagueEventSyncService>(rig.Services, api, rename, stream, notifications);
    }

    private sealed class RecordingNotifications : INotificationService
    {
        public List<(NotificationTrigger Trigger, string Title, string Message)> Sent { get; } = new();

        public Task<bool> SendNotificationAsync(NotificationTrigger trigger, string title, string message,
            NotificationEventData? data = null, List<int>? leagueTags = null)
        {
            Sent.Add((trigger, title, message));
            return Task.FromResult(true);
        }

        public Task<(bool Success, string Message)> TestNotificationAsync(Notification notification) =>
            Task.FromResult((true, string.Empty));
    }

    // Answers the season route with a fixed event count, and optionally
    // the episode route with a fixed hub count numbered 1..N. Everything
    // else is 404.
    private sealed class FakeHub : HttpMessageHandler
    {
        private readonly int _eventCount;
        private readonly int? _hubEpisodeCount;

        public FakeHub(int eventCount, int? hubEpisodeCount = null)
        {
            _eventCount = eventCount;
            _hubEpisodeCount = hubEpisodeCount;
        }

        private object Wire(int index)
        {
            var date = new DateTime(2026, 1, 1).AddDays((index - 1) % 364);
            return new Dictionary<string, object?>
            {
                ["idEvent"] = $"ev-cap-{index}",
                ["strEvent"] = $"Capped Event {index}",
                ["strSport"] = "Motorsport",
                ["idLeague"] = LeagueExternalId,
                ["strSeason"] = Season,
                ["strTimestamp"] = date.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                ["dateEvent"] = date.ToString("yyyy-MM-dd"),
                ["strStatus"] = "Match Finished",
            };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith($"/schedule/league/{LeagueExternalId}/{Season}", StringComparison.Ordinal))
            {
                var body = new { data = new { schedule = Enumerable.Range(1, _eventCount).Select(Wire).ToArray() } };
                return Respond(body);
            }
            if (_hubEpisodeCount.HasValue &&
                path.EndsWith($"/series/{LeagueExternalId}/season/{Season}/episodes", StringComparison.Ordinal))
            {
                var episodes = Enumerable.Range(1, _hubEpisodeCount.Value).Select(index => new
                {
                    id = $"ev-cap-{index}",
                    episode_number = index,
                    episode_number_authoritative = true,
                });
                return Respond(new { episodes });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Respond(object body) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        });
    }
}

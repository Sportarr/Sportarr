using System.Reflection;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// The per-league automatic acquisition windows (issue #281) on the real
/// paths: RSS sync, automatic and manual search, search history, pack
/// refusal, the delayed-release reaper and the backlog pass. Manual actions
/// are the user's own and are never refused.
/// </summary>
public class AutomaticAcquisitionWindowTests
{
    private const string MissingWindowReason = "Event is outside the 14-day automatic missing downloads window";

    [Fact]
    public async Task RssRefusesAnEventOutsideTheMissingWindowAndGrabsInsideAWiderOne()
    {
        await using var rig = await CreateNflWindowRigAsync();
        var league = await rig.Db.Leagues.SingleAsync();
        league.AutomaticMissingMaxAgeDays = 14;
        await rig.Db.SaveChangesAsync();

        // The event is 15 days old: outside the window, nothing is grabbed.
        await rig.Services.GetRequiredService<RssSyncService>().SyncNowAsync(CancellationToken.None);
        Assert.Equal(0, rig.Transport.ClientAdds);
        Assert.Empty(await rig.Db.DownloadQueue.ToListAsync());

        // The same release inside a wider window is grabbed.
        league.AutomaticMissingMaxAgeDays = 16;
        await rig.Db.SaveChangesAsync();
        await rig.Services.GetRequiredService<RssSyncService>().SyncNowAsync(CancellationToken.None);
        Assert.Equal(1, rig.Transport.ClientAdds);
    }

    [Fact]
    public async Task RssRefusesAnEventWhenTheMissingSwitchIsOff()
    {
        await using var rig = await CreateNflWindowRigAsync();
        var league = await rig.Db.Leagues.SingleAsync();
        league.AutomaticMissingEnabled = false;
        await rig.Db.SaveChangesAsync();

        await rig.Services.GetRequiredService<RssSyncService>().SyncNowAsync(CancellationToken.None);

        Assert.Equal(0, rig.Transport.ClientAdds);
        Assert.Empty(await rig.Db.DownloadQueue.ToListAsync());
        Assert.Empty(await rig.Db.PendingReleases.ToListAsync());
    }

    [Fact]
    public async Task AnAutomaticSearchOutsideTheWindowIsRefusedAndAManualSearchStillWorks()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: false);
        var league = await rig.Db.Leagues.SingleAsync();
        league.AutomaticMissingMaxAgeDays = 14;
        await rig.Db.SaveChangesAsync();

        var release = rig.Release("UFC.9999.2020.09.01.1080p.WEB-DL.H264-Window", suffix: "window");
        release.Quality = "WEBDL-1080p";
        release.Size = 4_000_000_000;

        var automatic = await rig.AutomaticAsync(release);
        Assert.False(automatic.Success);
        Assert.Equal(MissingWindowReason, automatic.Message);
        Assert.Equal(0, rig.Transport.ClientAdds);

        // The user's own search of the same event still runs.
        var manual = await rig.AutomaticAsync(release, manual: true);
        Assert.True(manual.Success, manual.Message);
        Assert.Equal(1, rig.Transport.ClientAdds);
    }

    [Fact]
    public async Task ARestrictedWindowRefusesAPackAndTheSameEventGrabsAPlainRelease()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: false);
        var league = await rig.Db.Leagues.SingleAsync();
        league.AutomaticMissingMaxAgeDays = 14;
        var eventDate = DateTime.UtcNow.Date.AddDays(-5);
        rig.Event.EventDate = eventDate;
        await rig.Db.SaveChangesAsync();

        // The event is inside the window, so the event-level check passes.
        // A pack cannot be verified against a restrictive window.
        var packTitle = $"UFC.9999.{eventDate:yyyy.MM.dd}.PACK.1080p.WEB-DL.H264-Pack";
        var pack = rig.Release(packTitle, isPack: true, suffix: "pack");
        pack.Quality = "WEBDL-1080p";
        pack.Size = 4_000_000_000;
        pack.PublishDate = eventDate.AddHours(1);

        var outcome = await rig.AutomaticAsync(pack);
        Assert.False(outcome.Success, outcome.Message);
        Assert.Equal("pack coverage cannot be verified", outcome.Message);
        Assert.Equal(0, rig.Transport.ClientAdds);

        // The plain release of the same event is judged by the window alone.
        var plainTitle = $"UFC.9999.{eventDate:yyyy.MM.dd}.1080p.WEB-DL.H264-Plain";
        var plain = rig.Release(plainTitle, suffix: "plain");
        plain.Quality = "WEBDL-1080p";
        plain.Size = 4_000_000_000;
        plain.PublishDate = eventDate.AddHours(2);

        var grabbed = await rig.AutomaticAsync(plain);
        Assert.True(grabbed.Success, grabbed.Message);
        Assert.Equal(1, rig.Transport.ClientAdds);
    }

    [Fact]
    public async Task ARefusedAutomaticSearchShowsThePlainReasonInSearchHistory()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: false,
            configureServices: services => services.AddSingleton<SearchHistoryService>());
        var league = await rig.Db.Leagues.SingleAsync();
        league.AutomaticMissingEnabled = false;
        await rig.Db.SaveChangesAsync();

        var release = rig.Release("UFC.9999.2020.09.01.1080p.WEB-DL.H264-History", suffix: "history");
        var outcome = await rig.AutomaticAsync(release);

        Assert.False(outcome.Success);
        Assert.Equal("Automatic missing downloads are disabled for this league", outcome.Message);
        Assert.Equal(0, rig.Transport.ClientAdds);

        var entry = await rig.Db.SearchHistory.SingleAsync();
        Assert.False(entry.IsManual);
        Assert.Equal("Automatic missing downloads are disabled for this league", entry.Message);
    }

    [Fact]
    public async Task AMissingPartOfAPartiallyHeldEventFallsToTheMissingWindow()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        var league = await rig.Db.Leagues.SingleAsync();
        league.AutomaticUpgradeMaxAgeDays = 14;
        var eventDate = DateTime.UtcNow.Date.AddDays(-20);
        rig.Event.EventDate = eventDate;
        rig.Event.HasFile = true;
        rig.Db.EventFiles.Add(new EventFile
        {
            EventId = rig.Event.Id,
            FilePath = "/data/e2e-lib/UFC 9999 - Main Card.mkv",
            Size = 4_000_000_000,
            Quality = "WEBDL-1080p",
            Source = "WEBDL",
            Codec = "H264",
            PartName = "Main Card",
            PartNumber = 3,
            ReleaseTitle = $"UFC.9999.{eventDate:yyyy.MM.dd}.Main.Card.1080p.WEB-DL.H264-Held",
            Exists = true
        });
        await rig.Db.SaveChangesAsync();

        // The missing window is unlimited, so the missing Prelims is searched
        // even though the held Main Card makes the event's aggregate file
        // state look like an upgrade.
        var prelims = rig.Release($"UFC.9999.{eventDate:yyyy.MM.dd}.Prelims.1080p.WEB-DL.H264-Missing", suffix: "prelims");
        prelims.Quality = "WEBDL-1080p";
        prelims.Size = 4_000_000_000;
        prelims.PublishDate = eventDate.AddHours(1);

        var outcome = await rig.AutomaticAsync(prelims);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal("Prelims", (await rig.Db.DownloadQueue.SingleAsync()).Part);

        // The upgrade window still refuses a release for the held part.
        var mainCard = rig.Release($"UFC.9999.{eventDate:yyyy.MM.dd}.Main.Card.1080p.WEB-DL.H264-Better", suffix: "main");
        mainCard.Quality = "WEBDL-1080p";
        mainCard.Size = 4_000_000_000;
        mainCard.PublishDate = eventDate.AddHours(2);

        var upgrade = await rig.AutomaticAsync(mainCard);

        Assert.False(upgrade.Success);
        Assert.Equal("Event is outside the 14-day automatic upgrade window", upgrade.Message);
    }

    [Fact]
    public async Task TheReaperCancelsAHeldReleaseOutsideTheWindowWithTheReason()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(relational: true);
        var league = await rig.Db.Leagues.SingleAsync();
        league.AutomaticMissingMaxAgeDays = 14;
        await rig.Db.SaveChangesAsync();
        rig.Db.PendingReleases.Add(new PendingRelease
        {
            EventId = rig.Event.Id,
            Title = "UFC.9999.2020.09.01.1080p.WEB-DL.H264-Held",
            Guid = "held-window",
            DownloadUrl = "http://part-source.invalid/held-window.nzb",
            Indexer = "Part fixture",
            Protocol = "Usenet",
            Quality = "WEBDL-1080p",
            QualityScore = 300,
            Score = 300,
            PublishDate = DateTime.UtcNow.AddHours(-2),
            ReleasableAt = DateTime.UtcNow.AddMinutes(-1),
        });
        await rig.Db.SaveChangesAsync();
        rig.Db.ChangeTracker.Clear();

        await RunReaperAsync(rig);

        var held = await rig.Db.PendingReleases.SingleAsync();
        Assert.Equal(PendingReleaseStatus.Cancelled, held.Status);
        Assert.Equal(MissingWindowReason, held.Reason);
        Assert.Equal(0, rig.Transport.ClientAdds);
    }

    [Fact]
    public async Task TheReaperTreatsALegacyHoldOfUnknownPackOriginAsAPack()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(relational: true);
        var league = await rig.Db.Leagues.SingleAsync();
        league.AutomaticMissingMaxAgeDays = 14;
        rig.Event.EventDate = DateTime.UtcNow.Date.AddDays(-5);
        await rig.Db.SaveChangesAsync();
        rig.Db.PendingReleases.Add(new PendingRelease
        {
            EventId = rig.Event.Id,
            Title = "UFC.9999.PACK.1080p.WEB-DL.H264-Held",
            Guid = "held-legacy-pack",
            DownloadUrl = "http://part-source.invalid/held-legacy-pack.nzb",
            Indexer = "Part fixture",
            Protocol = "Usenet",
            Quality = "WEBDL-1080p",
            QualityScore = 300,
            Score = 300,
            IsPack = null,
            PublishDate = DateTime.UtcNow.AddHours(-2),
            ReleasableAt = DateTime.UtcNow.AddMinutes(-1),
        });
        await rig.Db.SaveChangesAsync();
        rig.Db.ChangeTracker.Clear();

        await RunReaperAsync(rig);

        var held = await rig.Db.PendingReleases.SingleAsync();
        Assert.Equal(PendingReleaseStatus.Cancelled, held.Status);
        Assert.Equal("pack coverage cannot be verified", held.Reason);
        Assert.Equal(0, rig.Transport.ClientAdds);
    }

    [Fact]
    public async Task TheBacklogPassFiltersEventsOutsideTheLeagueWindow()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: false);
        var league = await rig.Db.Leagues.SingleAsync();
        league.SearchForMissingEvents = true;
        league.AutomaticMissingMaxAgeDays = 14;
        rig.Event.EventDate = DateTime.UtcNow.Date.AddDays(-15);
        await rig.Db.SaveChangesAsync();

        var backlog = new BacklogSearchService(rig.Services, NullLogger<BacklogSearchService>.Instance);
        await backlog.PassAsync(CancellationToken.None);

        // Outside the 14-day window: the pass never queries an indexer.
        Assert.Empty(rig.Transport.SourceRequests);
        Assert.Empty(await rig.Db.DownloadQueue.ToListAsync());

        // Inside a wider window the same event is searched. It finds no
        // releases, so nothing is grabbed.
        league.AutomaticMissingMaxAgeDays = 20;
        await rig.Db.SaveChangesAsync();
        await backlog.PassAsync(CancellationToken.None);

        Assert.NotEmpty(rig.Transport.SourceRequests);
        Assert.Empty(await rig.Db.DownloadQueue.ToListAsync());
    }

    [Fact]
    public async Task TheBacklogSkipCountDoesNotCountWindowRefusalsAsQualitySkips()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: false);
        var league = await rig.Db.Leagues.SingleAsync();
        league.SearchForCutoffUnmetEvents = true;
        league.AutomaticUpgradeMaxAgeDays = 14;
        rig.Db.Events.Add(new Event
        {
            LeagueId = league.Id,
            Title = "UFC 9999 Old Cutoff",
            Sport = "Fighting",
            EventDate = DateTime.UtcNow.Date.AddDays(-20),
            Status = "Completed",
            Monitored = true,
            HasFile = true,
            Quality = "WEBDL-720p",
        });
        rig.Db.Events.Add(new Event
        {
            LeagueId = league.Id,
            Title = "UFC 9999 Unparseable Cutoff",
            Sport = "Fighting",
            EventDate = DateTime.UtcNow.Date.AddDays(-5),
            Status = "Completed",
            Monitored = true,
            HasFile = true,
            Quality = "Unknown",
        });
        await rig.Db.SaveChangesAsync();

        var logger = new CapturingBacklogLogger();
        var backlog = new BacklogSearchService(rig.Services, logger);
        await backlog.PassAsync(CancellationToken.None);

        // One candidate is refused by the upgrade window and one by its
        // unparseable quality. The skip line says "unparseable existing
        // quality", so it counts only the quality skip, and neither event
        // reaches an indexer.
        var skipLine = logger.Messages.Single(m => m.Contains("unparseable existing quality"));
        Assert.Contains("Skipped 1 cutoff-upgrade candidates", skipLine);
        Assert.Empty(rig.Transport.SourceRequests);
    }

    /// <summary>
    /// An NFL rig whose event aired 15 days ago, with one release in the
    /// feed that matches it.
    /// </summary>
    private static async Task<PartIdentityIntegrationHarness> CreateNflWindowRigAsync()
    {
        var rig = await PartIdentityIntegrationHarness.CreateAsync(
            multipart: false, title: "Alpha vs Beta", sport: "American Football",
            leagueName: "NFL", relational: true);
        rig.Event.HomeTeamName = "Alpha";
        rig.Event.AwayTeamName = "Beta";
        rig.Event.EventDate = DateTime.UtcNow.Date.AddDays(-15);
        var indexer = await rig.Db.Indexers.SingleAsync();
        indexer.EnableRss = true;
        indexer.ApiPath = "";
        await rig.Db.SaveChangesAsync();

        XNamespace ns = "http://www.newznab.com/DTD/2010/feeds/attributes/";
        var title = $"NFL.{rig.Event.EventDate:yyyy.MM.dd}.Alpha.vs.Beta.720p.WEB-DL.H264-Fixture";
        var published = DateTime.UtcNow.AddHours(-1);
        rig.Transport.RssResponse = new XDocument(new XElement("rss", new XAttribute("version", "2.0"),
            new XElement("channel", new XElement("item",
                new XElement("title", title),
                new XElement("guid", "window-feed"),
                new XElement("pubDate", published.ToString("R")),
                new XElement("enclosure", new XAttribute("url", "http://part-source.invalid/window.nzb"),
                    new XAttribute("length", 4_000_000_000L), new XAttribute("type", "application/x-nzb")),
                new XElement(ns + "attr", new XAttribute("name", "size"),
                    new XAttribute("value", 4_000_000_000L)))))).ToString();
        return rig;
    }

    private static async Task RunReaperAsync(PartIdentityIntegrationHarness rig)
    {
        using var reaper = new PendingReleaseReaperService(rig.Services,
            NullLogger<PendingReleaseReaperService>.Instance);
        var method = typeof(PendingReleaseReaperService).GetMethod("ReapAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        await ((Task)method.Invoke(reaper, new object[] { CancellationToken.None })!)
            .WaitAsync(TimeSpan.FromSeconds(20));
        rig.Db.ChangeTracker.Clear();
    }

    private sealed class CapturingBacklogLogger : ILogger<BacklogSearchService>
    {
        public List<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}

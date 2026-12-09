using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue 449. The accept-any-monitored-part toggle accepts a release that names
/// any of the monitored parts, instead of only an exact part match.
/// </summary>
public class PrelimsAndMainCardSearchTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MainCardSearchGrabsAPrelimsAndMainCardRelease(bool manual)
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Main Card";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.Prelims.&.Main.Card.720p.WEB-DL.H264-Both", "Main Card", suffix: "both");
        release.Size = 2_000_000_000;

        var outcome = await rig.AutomaticAsync(release, "Main Card", manual: manual);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(1, rig.Transport.ClientAdds);
        Assert.Equal("Main Card", (await rig.Db.DownloadQueue.SingleAsync()).Part);
    }

    [Fact]
    public async Task SearchWithNoPartKeepsAPrelimsAndMainCardReleaseWhenMainCardIsMonitored()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Main Card";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.Prelims.&.Main.Card.720p.WEB-DL.H264-Both", "Main Card", suffix: "both");
        release.Size = 2_000_000_000;

        var outcome = await rig.AutomaticAsync(release);

        Assert.True(outcome.Success, outcome.Message);
        Assert.DoesNotContain("Only unmonitored parts available", outcome.Message);
    }

    [Fact]
    public async Task PrelimsOnlySearchAcceptsAJoinedPrelimsAndMainCardReleaseWithTheToggleOff()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Prelims";
        await rig.Db.SaveChangesAsync();
        var release = rig.Release("UFC.9999.2020.09.01.Prelims.&.Main.Card.720p.WEB-DL.H264-Both", "Prelims", suffix: "both");
        release.Size = 2_000_000_000;

        var outcome = await rig.AutomaticAsync(release, "Prelims");

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(1, rig.Transport.ClientAdds);
    }

    [Fact]
    public async Task MainCardSearchRejectsAJoinedPrelimsAndMainCardReleaseWithTheToggleOff()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Main Card";
        await rig.Db.SaveChangesAsync();
        var release = rig.Release("UFC.9999.2020.09.01.Prelims.&.Main.Card.720p.WEB-DL.H264-Both", "Main Card", suffix: "both");
        release.Size = 2_000_000_000;
        rig.Transport.SearchResults = new[] { release };

        using var response = await rig.Client.PostAsJsonAsync($"/api/event/{rig.Event.Id}/search", new { part = "Main Card" });
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        var results = JsonDocument.Parse(body).RootElement.GetProperty("results")
            .Deserialize<List<ReleaseSearchResult>>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var fresh = results!.Should().ContainSingle().Subject;
        fresh.Approved.Should().BeFalse(string.Join("; ", fresh.Rejections));
        fresh.Rejections.Should().Contain(r => r.Contains("Wrong part"));
    }

    /// <summary>
    /// The fresh search path reads the toggle: a Main Card search approves a
    /// joined release that names the requested part, with no wrong-part
    /// rejection.
    /// </summary>
    [Fact]
    public async Task MainCardSearchApprovesAJoinedReleaseInTheFreshSearchPathWithTheToggleOn()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Main Card";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.Prelims.&.Main.Card.720p.WEB-DL.H264-Both", "Main Card", suffix: "both");
        release.Size = 2_000_000_000;
        rig.Transport.SearchResults = new[] { release };

        using var response = await rig.Client.PostAsJsonAsync($"/api/event/{rig.Event.Id}/search", new { part = "Main Card" });
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        var results = JsonDocument.Parse(body).RootElement.GetProperty("results")
            .Deserialize<List<ReleaseSearchResult>>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var fresh = results!.Should().ContainSingle().Subject;
        fresh.Approved.Should().BeTrue(string.Join("; ", fresh.Rejections));
        fresh.Rejections.Should().NotContain(r => r.Contains("Wrong part"));
        fresh.Part.Should().Be("Main Card");
    }

    /// <summary>
    /// With the toggle on, a release that names only a part the event does not
    /// monitor is still rejected in the Main Card search path. The assertion is
    /// on the rejection reason, so the failure is the rejection behaviour, not
    /// a missing API.
    /// </summary>
    [Fact]
    public async Task MainCardSearchPathRejectsAReleaseNamingOnlyAnUnmonitoredPartWithTheToggleOn()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Main Card";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.Prelims.720p.WEB-DL.H264-Unmonitored", "Main Card", suffix: "unmonitored");
        release.Size = 2_000_000_000;
        rig.Transport.SearchResults = new[] { release };

        using var response = await rig.Client.PostAsJsonAsync($"/api/event/{rig.Event.Id}/search", new { part = "Main Card" });
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        var results = JsonDocument.Parse(body).RootElement.GetProperty("results")
            .Deserialize<List<ReleaseSearchResult>>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var fresh = results!.Should().ContainSingle().Subject;
        fresh.Approved.Should().BeFalse(string.Join("; ", fresh.Rejections));
        fresh.Rejections.Should().Contain(r => r.Contains("Wrong part"));
    }

    /// <summary>
    /// A bare PPV/MC label in the title must not count as a named part when the
    /// title already names a stronger part. A Main Card search must reject a
    /// release that is really Early Prelims, with the accept-any toggle on.
    /// </summary>
    [Theory]
    [InlineData("UFC.300.PPV.Early.Prelims.1080p.WEB-DL.H264-PPV", "UFC 300", "UFC", "Main Card")]
    [InlineData("AEW.All.In.PPV.Zero.Hour.1080p.WEB-DL.H264-PPV", "All In", "AEW", "Main Show")]
    public async Task PpvLabelInTheTitleDoesNotAcceptAPreShowAsTheMainPart(
        string title, string eventTitle, string leagueName, string mainPart)
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true,
            title: eventTitle, leagueName: leagueName);
        rig.Event.MonitoredParts = mainPart;
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release(title, mainPart, suffix: "ppv-early");
        release.Size = 2_000_000_000;
        rig.Transport.SearchResults = new[] { release };

        using var response = await rig.Client.PostAsJsonAsync($"/api/event/{rig.Event.Id}/search",
            new { part = mainPart });
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        var results = JsonDocument.Parse(body).RootElement.GetProperty("results")
            .Deserialize<List<ReleaseSearchResult>>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var fresh = results!.Should().ContainSingle().Subject;
        fresh.Approved.Should().BeFalse(string.Join("; ", fresh.Rejections));
        fresh.Rejections.Should().Contain(r => r.Contains("Wrong part"));
    }

    [Fact]
    public async Task PrelimsOnlySearchAcceptsAJoinedReleaseWhenAnyMonitoredPartIsAccepted()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Prelims";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.Prelims.&.Main.Card.720p.WEB-DL.H264-Both", "Prelims", suffix: "both");
        release.Size = 2_000_000_000;

        var outcome = await rig.AutomaticAsync(release, "Prelims");

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(1, rig.Transport.ClientAdds);
    }

    [Fact]
    public async Task PrelimsOnlyPartlessSearchKeepsAJoinedReleaseWhenAnyMonitoredPartIsAccepted()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Prelims";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.Prelims.&.Main.Card.720p.WEB-DL.H264-Both", "Prelims", suffix: "both");
        release.Size = 2_000_000_000;

        var outcome = await rig.AutomaticAsync(release);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(1, rig.Transport.ClientAdds);
        // The queued part is the monitored part the release names, not the detected one.
        Assert.Equal("Prelims", (await rig.Db.DownloadQueue.SingleAsync()).Part);
    }

    [Fact]
    public async Task PrelimsOnlySearchAcceptsAJoinedReleaseForAMonitoredNonPrimaryPart()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Prelims";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.Prelims.and.PPV.1080p.WEB-DL.H264-Both", "Prelims", suffix: "both");
        release.Size = 2_000_000_000;

        var outcome = await rig.AutomaticAsync(release, "Prelims");

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(1, rig.Transport.ClientAdds);
    }

    [Fact]
    public async Task RssSyncKeepsAJoinedPrelimsAndMainCardReleaseWhenMainCardIsMonitored()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(
            multipart: true, title: "UFC 9999", sport: "Fighting", leagueName: "UFC", relational: true);
        rig.Event.MonitoredParts = "Main Card";
        await rig.SetAcceptAnyMonitoredPart(true);
        var indexer = await rig.Db.Indexers.SingleAsync();
        indexer.EnableRss = true;
        indexer.ApiPath = "";
        await rig.Db.SaveChangesAsync();

        XNamespace ns = "http://www.newznab.com/DTD/2010/feeds/attributes/";
        const long size = 2_000_000_000L;
        rig.Transport.RssResponse = new XDocument(new XElement("rss", new XAttribute("version", "2.0"),
            new XElement("channel", new XElement("item",
                new XElement("title", "UFC.9999.2020.09.01.Prelims.&.Main.Card.720p.WEB-DL.H264-RssFixture"),
                new XElement("guid", "rss-joined"),
                new XElement("pubDate", DateTime.UtcNow.AddHours(-1).ToString("R")),
                new XElement("enclosure",
                    new XAttribute("url", "http://part-source.invalid/rss-joined.nzb"),
                    new XAttribute("length", size),
                    new XAttribute("type", "application/x-nzb")),
                new XElement(ns + "attr", new XAttribute("name", "size"),
                    new XAttribute("value", size)))))).ToString();

        await rig.Services.GetRequiredService<RssSyncService>().SyncNowAsync(CancellationToken.None);

        Assert.Equal(1, rig.Transport.ClientAdds);
        var queued = await rig.Db.DownloadQueue.SingleAsync();
        Assert.Equal("Main Card", queued.Part);
    }

    /// <summary>
    /// An uncached manual search evaluates fresh releases against the
    /// accept-any-monitored-part setting, not just the re-evaluation path.
    /// </summary>
    [Fact]
    public async Task UncachedManualSearchAppliesTheToggleToFreshReleases()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Prelims";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);

        var release = rig.Release("UFC.9999.2020.09.01.Prelims.&.Main.Card.720p.WEB-DL.H264-Both", "Main Card", suffix: "fresh");
        release.Size = 2_000_000_000;
        rig.Transport.SearchResults = new[] { release };

        using var response = await rig.Client.PostAsJsonAsync($"/api/event/{rig.Event.Id}/search", new { part = "Prelims" });
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        var results = JsonDocument.Parse(body).RootElement.GetProperty("results")
            .Deserialize<List<ReleaseSearchResult>>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var fresh = results!.Should().ContainSingle().Subject;
        fresh.Approved.Should().BeTrue(string.Join("; ", fresh.Rejections));
    }

    /// <summary>
    /// The toggle accepts a release that names a monitored part even when it
    /// does not name the requested part.
    /// </summary>
    [Fact]
    public async Task MonitoredMainCardReleaseIsAcceptedForAPrelimsSearch()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Main Card";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.Main.Card.720p.WEB-DL.H264-Main", "Main Card", suffix: "main");
        release.Size = 2_000_000_000;

        var outcome = await rig.AutomaticAsync(release, "Prelims");

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(1, rig.Transport.ClientAdds);
    }

    /// <summary>
    /// An undercard release names the Prelims part and is accepted when
    /// Prelims is monitored, with the toggle on.
    /// </summary>
    [Fact]
    public async Task UndercardReleaseIsAcceptedWhenPrelimsIsMonitored()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Prelims";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.Undercard.&.Main.Card.720p.WEB-DL.H264-Both", "Prelims", suffix: "undercard");
        release.Size = 2_000_000_000;

        var outcome = await rig.AutomaticAsync(release, "Prelims");

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(1, rig.Transport.ClientAdds);
    }

    [Fact]
    public async Task UndercardPartlessSearchQueuesTheMonitoredPart()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Prelims";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.Undercard.&.Main.Card.720p.WEB-DL.H264-Both", "Prelims", suffix: "undercard");
        release.Size = 2_000_000_000;

        var outcome = await rig.AutomaticAsync(release);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(1, rig.Transport.ClientAdds);
        Assert.Equal("Prelims", (await rig.Db.DownloadQueue.SingleAsync()).Part);
    }

    /// <summary>
    /// An explicit-part automatic search queues the monitored part the
    /// release fills, not the requested part.
    /// </summary>
    [Fact]
    public async Task ExplicitPartSearchQueuesTheMonitoredPartTheReleaseFills()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Prelims";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.Prelims.720p.WEB-DL.H264-Explicit", "Prelims", suffix: "explicit");
        release.Size = 2_000_000_000;

        var outcome = await rig.AutomaticAsync(release, "Main Card");

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(1, rig.Transport.ClientAdds);
        Assert.Equal("Prelims", (await rig.Db.DownloadQueue.SingleAsync()).Part);
    }

    /// <summary>
    /// An explicit-part search on a release that names no part keeps the
    /// requested part when the toggle is on, instead of stamping the queue
    /// with a null.
    /// </summary>
    [Fact]
    public async Task ExplicitPartSearchQueuesTheRequestedPartForAnUnlabelledReleaseWithTheToggleOn()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Main Card";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.1080p.WEB-DL.H264-Unlabelled", "Main Card", suffix: "unlabelled");
        release.Size = 2_000_000_000;

        var outcome = await rig.AutomaticAsync(release, "Main Card");

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(1, rig.Transport.ClientAdds);
        Assert.Equal("Main Card", (await rig.Db.DownloadQueue.SingleAsync()).Part);
    }

    /// <summary>
    /// A manual search stamps the part the release fills, not the requested
    /// part, when the toggle accepts a non-exact monitored part.
    /// </summary>
    [Fact]
    public async Task ManualSearchStampsTheMonitoredPartWhenTheReleaseNamesOne()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Main Card";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.Main.Card.720p.WEB-DL.H264-ManualMain", "Main Card", suffix: "manual-main");
        release.Size = 2_000_000_000;
        rig.Transport.SearchResults = new[] { release };

        using var response = await rig.Client.PostAsJsonAsync($"/api/event/{rig.Event.Id}/search", new { part = "Prelims" });
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        var results = JsonDocument.Parse(body).RootElement.GetProperty("results")
            .Deserialize<List<ReleaseSearchResult>>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var fresh = results!.Should().ContainSingle().Subject;
        fresh.Approved.Should().BeTrue(string.Join("; ", fresh.Rejections));
        fresh.Part.Should().Be("Main Card");
    }

    /// <summary>
    /// A partless search queues the part the release is read as when it is
    /// monitored, even when another monitored part comes first.
    /// </summary>
    [Fact]
    public async Task PartlessSearchQueuesTheDetectedPartWhenItIsMonitored()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Prelims,Main Card";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.Prelims.and.Main.Card.720p.WEB-DL.H264-Both", "Prelims", suffix: "both");
        release.Size = 2_000_000_000;

        var outcome = await rig.AutomaticAsync(release);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(1, rig.Transport.ClientAdds);
        Assert.Equal("Prelims", (await rig.Db.DownloadQueue.SingleAsync()).Part);
    }

    /// <summary>
    /// With the Prelims part held, a partless search drops the joined release,
    /// which reads as Prelims and is already held.
    /// </summary>
    [Fact]
    public async Task PartlessSearchDropsAJoinedReleaseWhenTheReadPartIsHeld()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Prelims,Main Card";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        rig.Db.EventFiles.Add(new EventFile
        {
            EventId = rig.Event.Id,
            FilePath = "/data/e2e-lib/UFC 9999 - Prelims.mkv",
            Size = 2_000_000_000,
            Quality = "WEBDL-720p",
            Source = "WEBDL",
            Codec = "H264",
            PartName = "Prelims",
            PartNumber = 2,
            ReleaseTitle = "UFC.9999.2020.09.01.Prelims.720p.WEB-DL.H264-Held",
            Exists = true
        });
        await rig.Db.SaveChangesAsync();
        var release = rig.Release("UFC.9999.2020.09.01.Prelims.and.Main.Card.720p.WEB-DL.H264-Both", "Prelims", suffix: "both");
        release.Size = 2_000_000_000;

        var outcome = await rig.AutomaticAsync(release);

        Assert.False(outcome.Success, outcome.Message);
        Assert.Contains("Only releases for already downloaded parts were found", outcome.Message);
        Assert.Equal(0, rig.Transport.ClientAdds);
        Assert.Empty(await rig.Db.DownloadQueue.ToListAsync());
    }
    /// <summary>
    /// With both event and league monitored parts unset, the accept-any-
    /// monitored-part toggle accepts any release that names a part.
    /// </summary>
    [Fact]
    public async Task UnsetMonitoredPartsAcceptsAReleaseNamingAnyPartWithTheToggle()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = null;
        var league = await rig.Db.Leagues.SingleAsync();
        league.MonitoredParts = null;
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.Prelims.720p.WEB-DL.H264-Unset", "Prelims", suffix: "unset");
        release.Size = 2_000_000_000;

        var outcome = await rig.AutomaticAsync(release, "Main Card");

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(1, rig.Transport.ClientAdds);
        Assert.Equal("Prelims", (await rig.Db.DownloadQueue.SingleAsync()).Part);
    }

    /// <summary>
    /// With monitored parts unset, a manual search stamps the part the release
    /// is read as, not the requested part, when the toggle accepts it.
    /// </summary>
    [Fact]
    public async Task UnsetMonitoredPartsManualSearchStampsTheDetectedPart()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = null;
        var league = await rig.Db.Leagues.SingleAsync();
        league.MonitoredParts = null;
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.Prelims.720p.WEB-DL.H264-Unset", "Prelims", suffix: "unset-manual");
        release.Size = 2_000_000_000;
        rig.Transport.SearchResults = new[] { release };

        using var response = await rig.Client.PostAsJsonAsync($"/api/event/{rig.Event.Id}/search", new { part = "Main Card" });
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        var results = JsonDocument.Parse(body).RootElement.GetProperty("results")
            .Deserialize<List<ReleaseSearchResult>>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var fresh = results!.Should().ContainSingle().Subject;
        fresh.Approved.Should().BeTrue(string.Join("; ", fresh.Rejections));
        fresh.Part.Should().Be("Prelims");
    }

    /// <summary>
    /// With both Prelims and Main Card monitored, a Main Card search on a joined
    /// release queues the requested part, which the release names.
    /// </summary>
    [Fact]
    public async Task MainCardSearchQueuesTheJoinedReleaseAsMainCardWithTheToggle()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Prelims,Main Card";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        var release = rig.Release("UFC.9999.2020.09.01.Prelims.&.Main.Card.720p.WEB-DL.H264-Both", "Main Card", suffix: "both");
        release.Size = 2_000_000_000;

        var outcome = await rig.AutomaticAsync(release, "Main Card");

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(1, rig.Transport.ClientAdds);
        Assert.Equal("Main Card", (await rig.Db.DownloadQueue.SingleAsync()).Part);
    }

    /// <summary>
    /// RSS sync passes the accept-any-monitored-part toggle into the
    /// decision engine: a release naming a monitored part other than its
    /// detected part is grabbed as the part it names.
    /// </summary>
    [Fact]
    public async Task RssSyncAcceptsAReleaseNamingAMonitoredPartWithTheToggle()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(
            multipart: true, title: "UFC 9999", sport: "Fighting", leagueName: "UFC", relational: true);
        rig.Event.MonitoredParts = "Prelims";
        await rig.SetAcceptAnyMonitoredPart(true);
        var indexer = await rig.Db.Indexers.SingleAsync();
        indexer.EnableRss = true;
        indexer.ApiPath = "";
        await rig.Db.SaveChangesAsync();

        XNamespace ns = "http://www.newznab.com/DTD/2010/feeds/attributes/";
        const long size = 2_000_000_000L;
        rig.Transport.RssResponse = new XDocument(new XElement("rss", new XAttribute("version", "2.0"),
            new XElement("channel", new XElement("item",
                new XElement("title", "UFC.9999.2020.09.01.Prelims.&.Main.Card.720p.WEB-DL.H264-RssFixture"),
                new XElement("guid", "rss-toggle"),
                new XElement("pubDate", DateTime.UtcNow.AddHours(-1).ToString("R")),
                new XElement("enclosure",
                    new XAttribute("url", "http://part-source.invalid/rss-toggle.nzb"),
                    new XAttribute("length", size),
                    new XAttribute("type", "application/x-nzb")),
                new XElement(ns + "attr", new XAttribute("name", "size"),
                    new XAttribute("value", size)))))).ToString();

        await rig.Services.GetRequiredService<RssSyncService>().SyncNowAsync(CancellationToken.None);

        Assert.Equal(1, rig.Transport.ClientAdds);
        var queued = await rig.Db.DownloadQueue.SingleAsync();
        Assert.Equal("Prelims", queued.Part);
    }

    /// <summary>
    /// A redirected release (the accept-any toggle sent it to a part other
    /// than the requested one) is not queued when that filled part is already held.
    /// </summary>
    [Fact]
    public async Task RedirectedReleaseIsNotQueuedWhenTheFilledPartIsHeld()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: true);
        rig.Event.MonitoredParts = "Prelims,Main Card";
        await rig.Db.SaveChangesAsync();
        await rig.SetAcceptAnyMonitoredPart(true);
        rig.Db.EventFiles.Add(new EventFile
        {
            EventId = rig.Event.Id,
            FilePath = "/data/e2e-lib/UFC 9999 - Prelims.mkv",
            Size = 2_000_000_000,
            Quality = "WEBDL-720p",
            Source = "WEBDL",
            Codec = "H264",
            PartName = "Prelims",
            PartNumber = 2,
            ReleaseTitle = "UFC.9999.2020.09.01.Prelims.720p.WEB-DL.H264-Held",
            Exists = true
        });
        await rig.Db.SaveChangesAsync();
        var release = rig.Release("UFC.9999.2020.09.01.Prelims.720p.WEB-DL.H264-Explicit", "Prelims", suffix: "explicit");
        release.Size = 2_000_000_000;

        var outcome = await rig.AutomaticAsync(release, "Main Card");

        Assert.False(outcome.Success, outcome.Message);
        Assert.Equal(0, rig.Transport.ClientAdds);
        Assert.Empty(await rig.Db.DownloadQueue.ToListAsync());
    }

}

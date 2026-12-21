using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue #503. Event Retention can delete an event's file and unmonitor the
/// event while an automatic search for it is already running. The search
/// re-reads the event under the event lock before the grab, so an event
/// retention unmonitored mid-search is not grabbed again.
/// </summary>
public class RetentionDuringSearchTests
{
    [Fact]
    public async Task AnEventUnmonitoredByRetentionDuringTheSearchIsNotGrabbed()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(
            multipart: false, title: "UFC Fight Night 294 Procházka vs Stirling", leagueName: "UFC");
        var league = await rig.Db.Leagues.SingleAsync();
        const int retentionDays = 21;
        league.RetentionDays = retentionDays;
        // The retention pass reads DateTime.UtcNow and unmonitors events only
        // past the league window. The event's age is relative to that clock,
        // one day past the window, so the race reproduces on any day the
        // suite runs.
        var eventDate = DateTime.UtcNow.AddDays(-(retentionDays + 1));
        rig.Event.EventDate = eventDate;
        rig.Event.HasFile = true;
        rig.Event.Quality = "WEBDL-1080p";
        var dataPath = rig.Services.GetRequiredService<IConfiguration>()["Sportarr:DataPath"]!;
        var filePath = Path.Combine(dataPath, "UFC Fight Night 294 Prochazka vs Stirling 1080p WEB-DL H264-FBB.mkv");
        await File.WriteAllBytesAsync(filePath, new byte[4096]);
        rig.Event.FilePath = filePath;
        rig.Db.EventFiles.Add(new EventFile
        {
            EventId = rig.Event.Id,
            FilePath = filePath,
            Size = 13_000_000_000,
            Quality = "WEBDL-1080p",
            Source = "WEBDL",
            Codec = "H264",
            Exists = true,
        });
        await rig.Db.SaveChangesAsync();

        var release = rig.Release("UFC_Fight_Night_294_Prochazka_vs_Stirling_1080p_WEB-DL_H264-FBB", suffix: "fbb");
        release.Quality = "WEBDL-1080p";
        release.Size = 13_000_000_000;
        release.PublishDate = eventDate.AddHours(3);
        rig.Transport.SearchResults = new[] { release };

        // The indexer call is the search's midpoint: the real retention pass
        // runs there, as it did on the night of the report.
        var retentionProcessed = -1;
        rig.Transport.OnIndexerSearch = async () => retentionProcessed =
            await new EventRetentionService(rig.Services, NullLogger<EventRetentionService>.Instance)
                .RunRetentionPassAsync(CancellationToken.None);

        var result = await rig.Services.GetRequiredService<AutomaticSearchService>()
            .SearchAndDownloadEventAsync(rig.Event.Id, null, null, false);

        // The pass ran mid-search, so the assertions test the re-check and
        // not a pass that found nothing to do.
        Assert.Equal(1, retentionProcessed);

        Assert.False(result.Success);
        Assert.Equal("Event is unmonitored (skipped by automatic search)", result.Message);
        Assert.Equal(0, rig.Transport.ClientAdds);
        Assert.Empty(await rig.Db.DownloadQueue.ToListAsync());
        Assert.Empty(await rig.Db.GrabHistory.ToListAsync());
        var stored = await rig.Db.Events.AsNoTracking().SingleAsync(e => e.Id == rig.Event.Id);
        Assert.False(stored.Monitored);
    }
}
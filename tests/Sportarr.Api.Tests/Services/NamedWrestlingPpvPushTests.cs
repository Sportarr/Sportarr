using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

public class NamedWrestlingPpvPushTests
{
    [Fact]
    public async Task PushedNamedPpvReleaseIsGrabbedForTheEvent()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(
            multipart: false, relational: true, title: "Worlds End",
            sport: "Combat", leagueName: "AEW");
        rig.Event.EventDate = new DateTime(2026, 12, 20, 1, 0, 0, DateTimeKind.Utc);
        rig.Event.BroadcastDate = new DateTime(2026, 12, 19);
        await rig.Db.SaveChangesAsync();
        var release = rig.Release("AEW.Worlds.End.2026.MyAEW.1080p.WEB.H264-XWT");
        release.PublishDate = new DateTime(2026, 12, 20, 5, 36, 0, DateTimeKind.Utc);
        release.Size = 4_000_000_000L;
        release.IndexerId = await rig.Db.Indexers.Select(x => x.Id).SingleAsync();

        var outcome = await rig.Services.GetRequiredService<RssSyncService>()
            .ProcessPushedReleaseAsync(release, CancellationToken.None);

        Assert.True(outcome.Grabbed, string.Join("; ", outcome.Rejections));
        Assert.Equal("Worlds End", outcome.MatchedEventTitle);
    }
}
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Auto Search grabs without the user picking, so it must skip indexers with automatic search off.
/// </summary>
public class AutoSearchIndexerRestrictionTests
{
    [Fact]
    public async Task AutoSearchDoesNotGrabFromAnIndexerWithAutomaticSearchDisabled()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: false);
        await SetReporterIndexerFlagsAsync(rig, automatic: false);
        rig.Transport.SearchResults = new[] { rig.Release("UFC.9999.2020.09.01.720p.WEB-DL.H264-PARTFIXTURE") };

        var result = await rig.Services.GetRequiredService<AutomaticSearchService>()
            .SearchAndDownloadEventAsync(rig.Event.Id, null, null, isManualSearch: true);

        result.Success.Should().BeFalse(result.Message);
        (await rig.Db.DownloadQueue.CountAsync()).Should().Be(0);
        rig.Transport.ClientAdds.Should().Be(0);
        rig.Transport.SourceRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task AutoSearchGrabsFromAnIndexerWithAutomaticSearchEnabled()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: false);
        await SetReporterIndexerFlagsAsync(rig, automatic: true);
        rig.Transport.SearchResults = new[] { rig.Release("UFC.9999.2020.09.01.720p.WEB-DL.H264-PARTFIXTURE") };

        var result = await rig.Services.GetRequiredService<AutomaticSearchService>()
            .SearchAndDownloadEventAsync(rig.Event.Id, null, null, isManualSearch: true);

        result.Success.Should().BeTrue(result.Message);
        (await rig.Db.DownloadQueue.CountAsync()).Should().Be(1);
        rig.Transport.SourceRequests.Should().NotBeEmpty();
    }

    // These flags match the reporter's indexer, which only allowed interactive search.
    private static async Task SetReporterIndexerFlagsAsync(PartIdentityIntegrationHarness rig, bool automatic)
    {
        var indexer = await rig.Db.Indexers.SingleAsync();
        indexer.EnableRss = false;
        indexer.EnableAutomaticSearch = automatic;
        indexer.EnableInteractiveSearch = true;
        await rig.Db.SaveChangesAsync();
    }
}
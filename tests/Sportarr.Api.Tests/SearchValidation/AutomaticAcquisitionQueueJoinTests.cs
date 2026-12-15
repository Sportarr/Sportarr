using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Services;
using Sportarr.Api.Tests.Services;

namespace Sportarr.Api.Tests.SearchValidation;

/// <summary>
/// A user's own action is never demoted or refused by the queue (issue
/// #281): a manual search that joins a search still waiting in the queue
/// upgrades it to manual, and a manual request that finds only a running
/// automatic search queues its own manual search instead of inheriting the
/// automatic decision.
/// </summary>
[Collection(IndexerStatusFixtureCollection.Name)]
public sealed class AutomaticAcquisitionQueueJoinTests
{
    [Fact]
    public async Task AManualSearchUpgradesAQueuedAutomaticSearch()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: false);
        var searchQueue = new SearchQueueService(
            rig.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SearchQueueService>.Instance);

        // Hold the queue processor, so the automatic search waits in the queue.
        var processing = (SemaphoreSlim)typeof(SearchQueueService)
            .GetField("_processingLock", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Assert.True(await processing.WaitAsync(TimeSpan.FromSeconds(30)));
        try
        {
            var automatic = await searchQueue.QueueSearchAsync(rig.Event.Id, isManualSearch: false);
            Assert.Equal(SearchQueueStatus.Queued, automatic.Status);
            Assert.False(automatic.IsManualSearch);

            // The queued item has not run, so the manual request joins it and
            // upgrades it: the runner reads the flag when the search starts.
            var manual = await searchQueue.QueueSearchAsync(rig.Event.Id, isManualSearch: true);
            Assert.Same(automatic, manual);
            Assert.True(manual.IsManualSearch);
        }
        finally
        {
            await searchQueue.ClearPendingSearchesAsync();
            processing.Release();
        }
    }

    [Fact]
    public async Task AManualSearchNeverJoinsARunningAutomaticSearch()
    {
        await using var rig = await PartIdentityIntegrationHarness.CreateAsync(multipart: false);
        var searchQueue = new SearchQueueService(
            rig.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SearchQueueService>.Instance);

        var processing = (SemaphoreSlim)typeof(SearchQueueService)
            .GetField("_processingLock", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var active = (ConcurrentDictionary<string, SearchQueueItem>)typeof(SearchQueueService)
            .GetField("_activeSearches", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        SearchQueueItem? automatic = null;
        Assert.True(await processing.WaitAsync(TimeSpan.FromSeconds(30)));
        try
        {
            automatic = await searchQueue.QueueSearchAsync(rig.Event.Id, isManualSearch: false);

            // Move the item into the running state by hand. The processor is
            // held, so nothing else moves it, and the item is already handed
            // off: its flag can no longer steer a decision.
            active.TryAdd(automatic.Id, automatic);
            automatic.Status = SearchQueueStatus.Searching;

            var manual = await searchQueue.QueueSearchAsync(rig.Event.Id, isManualSearch: true);
            Assert.NotSame(automatic, manual);
            Assert.True(manual.IsManualSearch);
            Assert.Equal(SearchQueueStatus.Queued, manual.Status);
            Assert.False(automatic.IsManualSearch);
        }
        finally
        {
            if (automatic != null)
                active.TryRemove(automatic.Id, out _);
            await searchQueue.ClearPendingSearchesAsync();
            processing.Release();
        }
    }
}

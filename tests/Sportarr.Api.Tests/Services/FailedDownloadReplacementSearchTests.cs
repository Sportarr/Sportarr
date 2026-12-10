using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Tests.SearchValidation;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue 487. A user-started grab of an unmonitored event that the download
/// client reports as Failed gets one replacement search instead of waiting for
/// a search cycle that never covers the event. The event stays unmonitored and
/// the replacement is bounded by the same retry budget as every other grab.
/// </summary>
[Collection(IndexerStatusFixtureCollection.Name)]
public sealed class FailedDownloadReplacementSearchTests : IAsyncLifetime
{
    private const string FailedTitle = "UFC.9999.Main.Card.1080p.WEB.H264-TSCC";
    private const string OtherTitle = "UFC.9999.Main.Card.720p.WEB.H264-OTHER";
    private const string FailMessage = "ET2UloctK66LzKy46g6vR.part1.rar: the NZB lacks segments of this file";

    private PartIdentityIntegrationHarness _rig = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_rig == null) return;
        try
        {
            // SearchQueueService keeps static state across the collection.
            await _rig.Services.GetRequiredService<SearchQueueService>().ClearPendingSearchesAsync();
        }
        finally
        {
            await _rig.DisposeAsync();
        }
    }

    [Fact]
    public async Task FailedUserGrabOfUnmonitoredEventQueuesOneReplacementThatSkipsTheBlocklistedRelease()
    {
        await CreateRigAsync(monitored: false);
        var row = await SeedDownloadingRowAsync(retryCount: 0);

        await RunMonitorPassAsync();

        var failed = await _rig.Db.DownloadQueue.AsNoTracking().SingleAsync(q => q.Id == row.Id);
        Assert.Equal(DownloadStatus.Failed, failed.Status);
        Assert.Equal(1, failed.RetryCount);
        Assert.Contains("lacks segments", failed.ErrorMessage);

        var block = await _rig.Db.Blocklist.AsNoTracking().SingleAsync();
        Assert.Equal(FailedTitle, block.Title);
        Assert.Equal("Part fixture", block.Indexer);
        Assert.Equal("Usenet", block.Protocol);
        Assert.Equal(BlocklistReason.FailedDownload, block.Reason);

        var tasks = await _rig.Db.Tasks.AsNoTracking()
            .Where(t => t.CommandName == "EventSearch").ToListAsync();
        var task = Assert.Single(tasks);
        Assert.Equal($"{_rig.Event.Id}|Main Card", task.Body);

        // The replacement search runs in the background. Wait for it to drain.
        await WaitForSearchToFinishAsync(task.Id);

        Assert.Equal(1, _rig.Transport.ClientAdds);
        var replacement = await _rig.Db.DownloadQueue.AsNoTracking().SingleAsync(q => q.Title == OtherTitle);
        Assert.Equal(_rig.Event.Id, replacement.EventId);
        Assert.Equal("Main Card", replacement.Part);
        Assert.Equal(1, replacement.RetryCount);
        Assert.True(replacement.IsManualSearch);

        var evt = await _rig.Db.Events.AsNoTracking().SingleAsync(e => e.Id == _rig.Event.Id);
        Assert.False(evt.Monitored);
    }

    [Fact]
    public async Task FailedUserGrabAtLastAttemptQueuesNoReplacement()
    {
        await CreateRigAsync(monitored: false);
        var row = await SeedDownloadingRowAsync(retryCount: 2);

        await RunMonitorPassAsync();

        var failed = await _rig.Db.DownloadQueue.AsNoTracking().SingleAsync(q => q.Id == row.Id);
        Assert.Equal(DownloadStatus.Failed, failed.Status);
        Assert.Equal(3, failed.RetryCount);
        Assert.StartsWith("Max retries (3) reached", failed.ErrorMessage);
        Assert.DoesNotContain(await _rig.Db.Tasks.AsNoTracking().ToListAsync(),
            t => t.CommandName == "EventSearch");
        Assert.Equal(0, _rig.Transport.ClientAdds);
    }

    [Fact]
    public async Task FailedUserGrabOfMonitoredEventKeepsNextCycleRetry()
    {
        await CreateRigAsync(monitored: true);
        var row = await SeedDownloadingRowAsync(retryCount: 0);

        await RunMonitorPassAsync();

        var failed = await _rig.Db.DownloadQueue.AsNoTracking().SingleAsync(q => q.Id == row.Id);
        Assert.Equal(DownloadStatus.Failed, failed.Status);
        Assert.Equal(1, failed.RetryCount);
        Assert.Equal(FailedTitle, (await _rig.Db.Blocklist.AsNoTracking().SingleAsync()).Title);
        Assert.DoesNotContain(await _rig.Db.Tasks.AsNoTracking().ToListAsync(),
            t => t.CommandName == "EventSearch");
        Assert.Equal(0, _rig.Transport.ClientAdds);
    }

    private async Task CreateRigAsync(bool monitored)
    {
        _rig = await PartIdentityIntegrationHarness.CreateAsync(
            configureServices: services => services.AddSingleton<SearchQueueService>());
        _rig.Event.Monitored = monitored;
        await _rig.Db.SaveChangesAsync();
        var configService = _rig.Services.GetRequiredService<ConfigService>();
        var config = await configService.GetConfigAsync();
        config.RedownloadFailedDownloads = true;
        config.RedownloadFailedFromInteractiveSearch = true;
        await configService.SaveConfigAsync(config);
        _rig.Transport.FailedDownloadId = "part-job-failed";
        _rig.Transport.FailMessage = FailMessage;
        _rig.Transport.SearchResults = new[]
        {
            _rig.Release(FailedTitle, suffix: "failed"),
            _rig.Release(OtherTitle, suffix: "other"),
        };
    }

    private async Task<DownloadQueueItem> SeedDownloadingRowAsync(int retryCount)
    {
        var client = await _rig.Db.DownloadClients.SingleAsync();
        var row = new DownloadQueueItem
        {
            EventId = _rig.Event.Id,
            Title = FailedTitle,
            DownloadId = "part-job-failed",
            DownloadClientId = client.Id,
            Indexer = "Part fixture",
            Protocol = "Usenet",
            Part = "Main Card",
            Status = DownloadStatus.Downloading,
            Progress = 50,
            IsManualSearch = true,
            RetryCount = retryCount,
            LastUpdate = DateTime.UtcNow,
        };
        _rig.Db.DownloadQueue.Add(row);
        await _rig.Db.SaveChangesAsync();
        return row;
    }

    private async Task RunMonitorPassAsync()
    {
        using var wake = new DownloadMonitorWakeSignal();
        var monitor = new EnhancedDownloadMonitorService(_rig.Services,
            NullLogger<EnhancedDownloadMonitorService>.Instance, wake);
        var pass = typeof(EnhancedDownloadMonitorService).GetMethod("MonitorDownloadsAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)pass.Invoke(monitor, new object[] { CancellationToken.None })!;
    }

    private async Task WaitForSearchToFinishAsync(int taskId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var task = await _rig.Db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
            if (task.Ended != null) return;
            await Task.Delay(250);
        }
        throw new TimeoutException("The replacement search did not finish within 60 seconds.");
    }
}
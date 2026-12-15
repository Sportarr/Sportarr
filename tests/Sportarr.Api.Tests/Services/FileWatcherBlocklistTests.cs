using Sportarr.Api.Models;

namespace Sportarr.Api.Tests.Services;

public class FileWatcherBlocklistTests
{
    [Fact]
    public async Task WatcherSkipsAFileBlocklistedUnderTheExactPath()
    {
        await using var rig = await DownloadOwnershipRaceHttpHarness.CreateAsync();
        await BlockTheFileAsync(rig, rig.SourcePath);
        await rig.WatchFileAsync().WaitAsync(DownloadOwnershipRaceHttpHarness.TestTimeout);
        var state = await rig.ReadAsync();
        Assert.Empty(state.Files);
        Assert.Empty(state.Pending);
        Assert.True(File.Exists(rig.SourcePath));
    }

    [Fact]
    public async Task WatcherSkipsAFileBlocklistedUnderADifferentPathCase()
    {
        await using var rig = await DownloadOwnershipRaceHttpHarness.CreateAsync();
        await BlockTheFileAsync(rig, rig.SourcePath.ToUpperInvariant());
        await rig.WatchFileAsync().WaitAsync(DownloadOwnershipRaceHttpHarness.TestTimeout);
        var state = await rig.ReadAsync();
        Assert.Empty(state.Files);
        Assert.Empty(state.Pending);
    }

    [Fact]
    public async Task WatcherRechecksTheBlocklistAfterWaitingForTheFile()
    {
        await using var rig = await DownloadOwnershipRaceHttpHarness.CreateAsync();
        rig.Analysis.PauseWatcherBeforeWait = true;
        var watcher = rig.WatchFileAsync();
        // The barrier fires on the DVR query, between the watcher's two blocklist checks.
        await rig.Analysis.WatcherRead.Entered.WaitAsync(DownloadOwnershipRaceHttpHarness.TestTimeout);
        await BlockTheFileAsync(rig, rig.SourcePath.ToUpperInvariant());
        rig.Analysis.WatcherRead.Release();
        await watcher.WaitAsync(DownloadOwnershipRaceHttpHarness.TestTimeout);
        var state = await rig.ReadAsync();
        Assert.Empty(state.Files);
        Assert.Empty(state.Pending);
    }

    private static Task BlockTheFileAsync(DownloadOwnershipRaceHttpHarness rig, string path) =>
        rig.WithDatabaseAsync(async db =>
        {
            db.Blocklist.Add(new BlocklistItem
            {
                Title = "League extra",
                Reason = BlocklistReason.ManualBlock,
                FilePath = path,
            });
            await db.SaveChangesAsync();
        });
}

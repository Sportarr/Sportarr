using System.Data.Common;
using System.Reflection;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// The integration API reports when a file went missing. Some paths marked a
/// file missing without that time, so the API had nothing to report and the
/// grace-period clean-up never started for the file.
/// </summary>
public class MissingFileStampTests
{
    // The watcher, a rename and the DVR cannot tell a deleted file from a
    // share that is down. Only the disk scan starts the clock.
    [Fact]
    public void MarkMissing_HidesTheFile_AndLeavesTheClockToTheDiskScan()
    {
        var file = new EventFile { FilePath = "/media/a.mkv", Exists = true };

        file.MarkMissing();

        file.Exists.Should().BeFalse();
        file.MissingSince.Should().BeNull();
    }

    [Fact]
    public void MarkMissing_KeepsTheClockOfAFileThatIsAlreadyMissing()
    {
        var first = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        var file = new EventFile { FilePath = "/media/a.mkv", Exists = false, MissingSince = first };

        file.MarkMissing();

        file.MissingSince.Should().Be(first);
    }

    [Fact]
    public void APresentFileWithAStaleTime_LosesIt_SoTheScanStartsANewClock()
    {
        // A path that brings a row back without MarkPresent leaves the old time.
        var stale = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        var file = new EventFile { FilePath = "/media/a.mkv", Exists = true, MissingSince = stale };

        file.MarkMissing();

        file.MissingSince.Should().BeNull();
    }

    [Fact]
    public void MarkPresent_StopsTheClock()
    {
        var file = new EventFile { FilePath = "/media/a.mkv", Exists = false, MissingSince = DateTime.UtcNow };

        file.MarkPresent();

        file.Exists.Should().BeTrue();
        file.MissingSince.Should().BeNull();
    }

    [Fact]
    public void MarkPresent_ClearsTheUnmonitoredPartFlag()
    {
        var file = new EventFile { FilePath = "/media/a.mkv", Exists = false, PartUnmonitoredByScan = true };

        file.MarkPresent();

        file.PartUnmonitoredByScan.Should().BeFalse("a later deletion must unmonitor the part again");
    }

    [Fact]
    public async Task TheDiskScan_StampsOlderMissingRows_AndQueuesFilesWithoutValues()
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-missing-stamp-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
                .UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var evt = new Event
            {
                Title = "Hull City vs Everton", Sport = "Soccer",
                League = new League { Name = "Premier League", Sport = "Soccer" },
                EventDate = new DateTime(2026, 10, 11, 15, 0, 0, DateTimeKind.Utc),
            };
            db.Events.Add(evt);
            await db.SaveChangesAsync();
            var present = Path.Combine(root, "present.mkv");
            await File.WriteAllTextAsync(present, "video");
            var old = new EventFile { EventId = evt.Id, FilePath = Path.Combine(root, "gone.mkv"), Exists = false };
            var kept = new EventFile { EventId = evt.Id, FilePath = present, Exists = true, PartNumber = 2 };
            db.EventFiles.AddRange(old, kept);
            await db.SaveChangesAsync();

            var settings = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Sportarr:DataPath"] = Path.Combine(root, "config") }).Build();
            var config = new ConfigService(settings, NullLogger<ConfigService>.Instance);
            using var services = new ServiceCollection().AddSingleton(db).AddSingleton(config)
                .AddSingleton<DownloadOwnershipCoordinator>().AddLogging()
                .AddSingleton<MediaInfoBackfillService>()
                .BuildServiceProvider();
            var scan = new DiskScanService(services, NullLogger<DiskScanService>.Instance);
            var method = typeof(DiskScanService).GetMethod("ScanAllFilesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var before = DateTime.UtcNow.AddSeconds(-5);

            await (Task)method.Invoke(scan, new object[] { CancellationToken.None })!;

            db.ChangeTracker.Clear();
            var stamped = await db.EventFiles.AsNoTracking().SingleAsync(f => f.Id == old.Id);
            stamped.Exists.Should().BeFalse();
            stamped.MissingSince.Should().NotBeNull().And.BeOnOrAfter(before);
            services.GetRequiredService<MediaInfoBackfillService>().IsWaiting(kept.Id).Should().BeTrue();
            services.GetRequiredService<MediaInfoBackfillService>().IsWaiting(old.Id).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static readonly DateTime LongAgo = DateTime.UtcNow.AddDays(-40);

    [Fact]
    public async Task TheDiskScan_DoesNotStampAMissingRow_UnderARootFolderThatIsGone()
    {
        await using var rig = await ScanRig.CreateAsync(rootExists: false);
        var row = await rig.AddFileAsync("gone.mkv", exists: false);

        await rig.ScanAsync();

        (await rig.ReadAsync(row)).MissingSince.Should().BeNull("the state of a file under an unreachable root is unknown");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheDiskScan_KeepsAnOldMissingRecord_WhileItsRootFolderIsGoneOrEmpty(bool rootExists)
    {
        await using var rig = await ScanRig.CreateAsync(rootExists);
        var row = await rig.AddFileAsync("gone.mkv", exists: false, missingSince: LongAgo);

        await rig.ScanAsync();

        (await rig.ReadAsync(row)).Should().NotBeNull("a share that is down must not lose its records");
    }

    [Fact]
    public async Task TheDiskScan_DeletesAnOldMissingRecord_UnderAHealthyRootFolder()
    {
        await using var rig = await ScanRig.CreateAsync(rootExists: true);
        await rig.AddFileAsync("present.mkv", exists: true, onDisk: true);
        var row = await rig.AddFileAsync("gone.mkv", exists: false, missingSince: LongAgo);

        await rig.ScanAsync();

        (await rig.ReadAsync(row)).Should().BeNull();
    }

    [Fact]
    public async Task TheDiskScan_StampsAFewMissingFiles_UnderAHealthyRootFolder()
    {
        await using var rig = await ScanRig.CreateAsync(rootExists: true);
        for (var i = 0; i < 10; i++)
            await rig.AddFileAsync($"present{i}.mkv", exists: true, onDisk: true);
        var gone = await rig.AddFileAsync("gone.mkv", exists: true);

        await rig.ScanAsync();

        var file = await rig.ReadAsync(gone);
        file!.Exists.Should().BeFalse();
        file.MissingSince.Should().NotBeNull();
    }

    [Fact]
    public async Task TheDiskScan_StampsOldHiddenRows_WithoutHoldingTheRootFolder()
    {
        // An older watcher hid 60 deleted files long before this scan.
        await using var rig = await ScanRig.CreateAsync(rootExists: true);
        await AddPresentAsync(rig, 50);
        var old = new List<int>();
        for (var i = 0; i < 60; i++)
            old.Add(await rig.AddFileAsync($"old{i}.mkv", exists: false, lastVerified: DateTime.UtcNow.AddDays(-20)));

        await rig.ScanAsync();

        foreach (var id in old)
            (await rig.ReadAsync(id))!.MissingSince.Should().NotBeNull();
        rig.Warnings.Should().NotContain(w => w.Contains("at once"));
    }

    [Fact]
    public async Task TheGracePeriodDelete_KeepsARootFolder_WhenMostOfItsRecordsWouldGoAtOnce()
    {
        await using var rig = await ScanRig.CreateAsync(rootExists: true);
        await AddPresentAsync(rig, 8);
        var due = await AddDueAsync(rig, 12);
        await rig.PointEventAtAsync("gone-event.mkv");

        await rig.ScanAsync();

        foreach (var id in due)
            (await rig.ReadAsync(id)).Should().NotBeNull("12 of 20 records at once looks like a share that is down");
        rig.Warnings.Should().ContainSingle(w => w.Contains("12 of 20"));
        rig.Warnings.Should().NotContain(w => w.Contains("Missing file for event"));
    }

    [Fact]
    public async Task TheGracePeriodDelete_KeepsTheRecords_AfterARestart()
    {
        await using var rig = await ScanRig.CreateAsync(rootExists: true);
        await AddPresentAsync(rig, 8);
        var due = await AddDueAsync(rig, 12);

        await rig.ScanAsync();
        rig.Restart();
        await rig.ScanAsync();

        foreach (var id in due)
            (await rig.ReadAsync(id)).Should().NotBeNull("the guard keeps no state, so a restart changes nothing");
    }

    [Fact]
    public async Task TheGracePeriodDelete_RemovesAFewDueRecords()
    {
        await using var rig = await ScanRig.CreateAsync(rootExists: true);
        await AddPresentAsync(rig, 16);
        var due = await AddDueAsync(rig, 4);

        await rig.ScanAsync();

        foreach (var id in due)
            (await rig.ReadAsync(id)).Should().BeNull();
    }

    [Fact]
    public async Task TheDiskScan_StampsAndPrunesNothing_UnderAnEmptyRootFolder()
    {
        // A share that is down leaves its mount point as an empty folder.
        await using var rig = await ScanRig.CreateAsync(rootExists: true);
        var tracked = new List<int>();
        for (var i = 0; i < 3; i++)
            tracked.Add(await rig.AddFileAsync($"part{i}.mkv", exists: true));
        var hidden = await rig.AddFileAsync("hidden.mkv", exists: false);
        var due = await AddDueAsync(rig, 2);

        await rig.ScanAsync();

        foreach (var id in tracked)
        {
            var file = await rig.ReadAsync(id);
            file!.Exists.Should().BeTrue();
            file.MissingSince.Should().BeNull();
        }
        (await rig.ReadAsync(hidden))!.MissingSince.Should().BeNull();
        foreach (var id in due)
            (await rig.ReadAsync(id)).Should().NotBeNull();
        rig.Warnings.Should().ContainSingle(w => w.Contains("unreachable root folder"));
        rig.Warnings.Should().NotContain(w => w.StartsWith("[Disk Scan] File missing"));
    }

    [Fact]
    public async Task TheDiskScan_SavesMissingEvents_InBatches_NotOneWriteEach()
    {
        var oneEvent = await HasFileWritesForMissingEventsAsync(1);
        var sixEvents = await HasFileWritesForMissingEventsAsync(6);

        sixEvents.Should().Be(oneEvent, "the number of writes must not grow with the number of events");
    }

    private static async Task<int> HasFileWritesForMissingEventsAsync(int count)
    {
        await using var rig = await ScanRig.CreateAsync(rootExists: true);
        await AddPresentAsync(rig, 1);
        for (var i = 0; i < count; i++)
            await rig.AddEventWithFileAsync($"event{i}.mkv");
        await rig.ScanAsync();
        return rig.HasFileUpdates;
    }

    [Fact]
    public async Task TheGracePeriodDelete_CountsEveryMissingRecord_NotOnlyTheDueOnes()
    {
        // 6 records went missing a month ago and 6 more yesterday. Removing
        // the first 6 now would start to empty a root that is mostly gone.
        await using var rig = await ScanRig.CreateAsync(rootExists: true);
        await AddPresentAsync(rig, 8);
        var due = await AddDueAsync(rig, 6);
        await AddRecentlyMissingAsync(rig, 6);

        await rig.ScanAsync();

        foreach (var id in due)
            (await rig.ReadAsync(id)).Should().NotBeNull("12 of 20 records are missing");
    }

    [Fact]
    public async Task TheGracePeriodDelete_RemovesDueRecords_WhenAMinorityIsMissing()
    {
        await using var rig = await ScanRig.CreateAsync(rootExists: true);
        await AddPresentAsync(rig, 12);
        var due = await AddDueAsync(rig, 4);
        await AddRecentlyMissingAsync(rig, 4);

        await rig.ScanAsync();

        foreach (var id in due)
            (await rig.ReadAsync(id)).Should().BeNull("8 of 20 missing records is a real deletion");
    }

    [Theory]
    [InlineData(4, 6, true)]
    [InlineData(5, 5, false)]
    [InlineData(9, 11, true)]
    [InlineData(10, 10, false)]
    [InlineData(0, 9, false)]
    public async Task TheGracePeriodDelete_HoldsOnlyAboveHalf_OfAtLeastTenRecords(int present, int dueCount, bool kept)
    {
        await using var rig = await ScanRig.CreateAsync(rootExists: true);
        rig.TouchRoot();
        await AddPresentAsync(rig, present);
        var due = await AddDueAsync(rig, dueCount);

        await rig.ScanAsync();

        foreach (var id in due)
            (await rig.ReadAsync(id) != null).Should().Be(kept);
    }

    [Fact]
    public async Task TheGracePeriodDelete_WarnsOncePerDay_ForARootFolderItHolds()
    {
        await using var rig = await ScanRig.CreateAsync(rootExists: true);
        await AddPresentAsync(rig, 8);
        await AddDueAsync(rig, 12);

        await rig.ScanAsync();
        await rig.ScanAsync();

        rig.Warnings.Count(w => w.Contains("past the grace period")).Should().Be(1);
    }

    [Fact]
    public async Task TheGracePeriodDelete_WarnsAgain_WhenARootFolderIsHeldAgain()
    {
        await using var rig = await ScanRig.CreateAsync(rootExists: true);
        await AddPresentAsync(rig, 8);
        await AddDueAsync(rig, 12);
        await rig.ScanAsync();
        // More files arrive, so the root lets go and the due records go.
        for (var i = 0; i < 12; i++)
            await rig.AddFileAsync($"more{i}.mkv", exists: true, onDisk: true);
        await rig.ScanAsync();
        // Then most of the root goes missing again.
        for (var i = 0; i < 22; i++)
            await rig.AddFileAsync($"again{i}.mkv", exists: false, missingSince: LongAgo);

        await rig.ScanAsync();

        rig.Warnings.Count(w => w.Contains("past the grace period")).Should().Be(2, "a new hold warns again");
    }

    private static async Task AddRecentlyMissingAsync(ScanRig rig, int count)
    {
        for (var i = 0; i < count; i++)
            await rig.AddFileAsync($"recent{i}.mkv", exists: false, missingSince: DateTime.UtcNow.AddDays(-1));
    }

    private static async Task<List<int>> AddDueAsync(ScanRig rig, int count)
    {
        var ids = new List<int>();
        for (var i = 0; i < count; i++)
            ids.Add(await rig.AddFileAsync($"due{i}.mkv", exists: false, missingSince: LongAgo));
        return ids;
    }

    private static async Task<List<int>> AddPresentAsync(ScanRig rig, int count)
    {
        var ids = new List<int>();
        for (var i = 0; i < count; i++)
            ids.Add(await rig.AddFileAsync($"present{i}.mkv", exists: true, onDisk: true));
        return ids;
    }

    /// <summary>A disk scan over one root folder in a temporary directory.</summary>
    private sealed class ScanRig : IAsyncDisposable
    {
        private readonly string _root;
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;
        private readonly CapturingLogger _logger = new();
        private int _eventId;

        private ScanRig(string root, SqliteConnection connection, SportarrDbContext db, ServiceProvider services)
        {
            _root = root;
            _connection = connection;
            Db = db;
            _services = services;
        }

        public SportarrDbContext Db { get; }
        public IReadOnlyList<string> Warnings => _logger.Warnings;

        public static async Task<ScanRig> CreateAsync(bool rootExists)
        {
            var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-guard-" + Guid.NewGuid());
            if (rootExists) Directory.CreateDirectory(root);
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var counter = new HasFileUpdateCounter();
            var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
                .UseSqlite(connection).AddInterceptors(counter).Options);
            await db.Database.EnsureCreatedAsync();
            db.RootFolders.Add(new RootFolder { Path = root });
            var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sportarr:DataPath"] = Path.Combine(Path.GetTempPath(), "sportarr-scan-config-" + Guid.NewGuid()),
            }).Build();
            var services = new ServiceCollection().AddSingleton(db)
                .AddSingleton(new ConfigService(settings, NullLogger<ConfigService>.Instance))
                .AddSingleton<DownloadOwnershipCoordinator>().AddLogging()
                .BuildServiceProvider();
            var rig = new ScanRig(root, connection, db, services) { _counter = counter };
            var evt = new Event
            {
                Title = "Hull City vs Everton", Sport = "Soccer",
                League = new League { Name = "Premier League", Sport = "Soccer" },
                EventDate = new DateTime(2026, 10, 11, 15, 0, 0, DateTimeKind.Utc),
            };
            db.Events.Add(evt);
            await db.SaveChangesAsync();
            rig._eventId = evt.Id;
            return rig;
        }

        public async Task<int> AddFileAsync(string name, bool exists, bool onDisk = false, DateTime? missingSince = null,
            DateTime? lastVerified = null)
        {
            var path = Path.Combine(_root, name);
            if (onDisk) await File.WriteAllTextAsync(path, "video");
            var file = new EventFile
            {
                EventId = _eventId, FilePath = path, Exists = exists, MissingSince = missingSince,
                LastVerified = lastVerified, PartNumber = Db.EventFiles.Count() + 1,
            };
            Db.EventFiles.Add(file);
            await Db.SaveChangesAsync();
            _paths[file.Id] = path;
            return file.Id;
        }

        public void DeleteFromDisk(int id) => File.Delete(_paths[id]);

        /// <summary>The writes that set HasFile on events.</summary>
        public int HasFileUpdates => _counter.Count;

        private HasFileUpdateCounter _counter = null!;

        /// <summary>Put a file that is not a video in the root, so the root is not empty.</summary>
        public void TouchRoot() => File.WriteAllText(Path.Combine(_root, "keep.txt"), "keep");

        /// <summary>Add an event with a direct file path that is not on disk.</summary>
        public async Task AddEventWithFileAsync(string name)
        {
            var leagueId = (await Db.Events.AsNoTracking().SingleAsync(e => e.Id == _eventId)).LeagueId;
            Db.Events.Add(new Event
            {
                Title = "Event " + name, Sport = "Soccer", LeagueId = leagueId,
                EventDate = new DateTime(2026, 10, 12, 15, 0, 0, DateTimeKind.Utc),
                HasFile = true, FilePath = Path.Combine(_root, name),
            });
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
        }

        /// <summary>Give the event a direct file path, as older imports did.</summary>
        public async Task<int> PointEventAtAsync(string name)
        {
            var evt = await Db.Events.SingleAsync(e => e.Id == _eventId);
            evt.HasFile = true;
            evt.FilePath = Path.Combine(_root, name);
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
            return _eventId;
        }

        /// <summary>Run a scan. One service runs every scan, as in the app.</summary>
        public async Task ScanAsync()
        {
            var method = typeof(DiskScanService).GetMethod("ScanAllFilesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            await (Task)method.Invoke(Scan, new object[] { CancellationToken.None })!;
            Db.ChangeTracker.Clear();
        }

        public DiskScanService Scan => _scan ??= new DiskScanService(_services, _logger);

        /// <summary>Start over with a new scan service, as after a restart.</summary>
        public void Restart() => _scan = null;

        private DiskScanService? _scan;
        private readonly Dictionary<int, string> _paths = new();

        public Task<EventFile?> ReadAsync(int id) => Db.EventFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Id == id);

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class HasFileUpdateCounter : DbCommandInterceptor
    {
        public int Count;

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result)
        {
            Note(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Note(command);
            return ValueTask.FromResult(result);
        }

        private void Note(DbCommand command)
        {
            // Count only writes that set HasFile, not writes that filter on it.
            if (command.CommandText.Contains("UPDATE \"Events\"")
                && System.Text.RegularExpressions.Regex.IsMatch(command.CommandText, "SET\\s+\"HasFile\""))
                Interlocked.Increment(ref Count);
        }
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<DiskScanService>
    {
        public List<string> Warnings { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }
}

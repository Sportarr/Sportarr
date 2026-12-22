using System.Data.Common;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// A missing row whose part another present row holds only records a
/// replaced file, so the disk scan drops it instead of reporting it.
/// </summary>
public class DiskScanRedundantMissingRowTests : IDisposable
{
    private readonly string _tempDir;

    public DiskScanRedundantMissingRowTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "sportarr-diskscan-redundant-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static SportarrDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<SportarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new SportarrDbContext(options);
    }

    private static async Task<int> InvokePruneAsync(SportarrDbContext db, Func<string?, bool> isHeld)
    {
        var rows = await DiskScanService.LoadEventFileRowsAsync(db, CancellationToken.None);
        return await DiskScanService.PruneRedundantMissingRowsAsync(db, rows, isHeld, CancellationToken.None);
    }

    private static Event MakeEvent(string title, string externalId, int episodeNumber, DateTime eventDate) => new()
    {
        Title = title,
        Sport = "Motorsport",
        League = new League { Name = "Supercars", Sport = "Motorsport" },
        ExternalId = externalId,
        Season = "2026",
        EpisodeNumber = episodeNumber,
        EventDate = eventDate,
    };

    [Fact]
    public async Task RemovesTheStaleRowOfAPartAnotherRowHolds()
    {
        using var db = CreateDb();
        var darwin = MakeEvent("betr Darwin Triple Crown - Race 18", "ev-700028", 50,
            new DateTime(2026, 6, 20, 5, 50, 0, DateTimeKind.Utc));
        var melbourne = MakeEvent("Melbourne SuperSprint - Race 6", "ev-700016", 18,
            new DateTime(2026, 3, 7, 6, 55, 0, DateTimeKind.Utc));
        db.Events.AddRange(darwin, melbourne);
        await db.SaveChangesAsync();

        var stalePath = Path.Combine(_tempDir,
            "Supercars - S2026E18 - betr Darwin Triple Crown - Race 18 - 1080P HDTV x264 AAC - sportarr-ev-700028.mkv");
        var currentPath = Path.Combine(_tempDir,
            "Supercars - S2026E50 - betr Darwin Triple Crown - Race 18 - 1080P HDTV x264 AAC - sportarr-ev-700028.mkv");
        var melbournePath = Path.Combine(_tempDir,
            "Supercars - S2026E18 - Melbourne SuperSprint - Race 6 - 1080P x264 - sportarr-ev-700016.mkv");
        await File.WriteAllTextAsync(currentPath, "race");
        await File.WriteAllTextAsync(melbournePath, "race");

        var staleDarwin = new EventFile
        {
            EventId = darwin.Id,
            FilePath = stalePath,
            Exists = false,
            MissingSince = DateTime.UtcNow.AddDays(-5),
        };
        var currentDarwin = new EventFile { EventId = darwin.Id, FilePath = currentPath, Exists = true };
        var melbourneRow = new EventFile { EventId = melbourne.Id, FilePath = melbournePath, Exists = true };
        db.EventFiles.AddRange(staleDarwin, currentDarwin, melbourneRow);
        await db.SaveChangesAsync();

        var removed = await InvokePruneAsync(db, _ => false);

        removed.Should().Be(1);
        (await db.EventFiles.FindAsync(staleDarwin.Id)).Should().BeNull(
            because: "the E50 row holds the Darwin file, so the E18 row only records a replaced file");
        (await db.EventFiles.FindAsync(currentDarwin.Id)).Should().NotBeNull();
        (await db.EventFiles.FindAsync(melbourneRow.Id)).Should().NotBeNull(
            because: "the Melbourne file is its own event's record, whatever its E18 name");
    }

    [Fact]
    public async Task KeepsTheMissingRowOfAPartNoOtherRowHolds()
    {
        using var db = CreateDb();
        var evt = new Event
        {
            Title = "UFC 320",
            Sport = "Fighting",
            EventDate = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc),
        };
        db.Events.Add(evt);
        await db.SaveChangesAsync();

        var prelimsPath = Path.Combine(_tempDir, "UFC 320 - Prelims - 1080P.mkv");
        await File.WriteAllTextAsync(prelimsPath, "prelims");

        var missingPrelims = new EventFile
        {
            EventId = evt.Id,
            FilePath = Path.Combine(_tempDir, "UFC 320 - Prelims - OLD - 1080P.mkv"),
            PartName = "Prelims",
            PartNumber = 1,
            Exists = false,
            MissingSince = DateTime.UtcNow.AddDays(-2),
        };
        var presentPrelims = new EventFile
        {
            EventId = evt.Id,
            FilePath = prelimsPath,
            PartName = "Prelims",
            PartNumber = 1,
            Exists = true,
        };
        var missingMainCard = new EventFile
        {
            EventId = evt.Id,
            FilePath = Path.Combine(_tempDir, "UFC 320 - Main Card - 1080P.mkv"),
            PartName = "Main Card",
            PartNumber = 2,
            Exists = false,
            MissingSince = DateTime.UtcNow.AddDays(-2),
        };
        db.EventFiles.AddRange(missingPrelims, presentPrelims, missingMainCard);
        await db.SaveChangesAsync();

        var removed = await InvokePruneAsync(db, _ => false);

        removed.Should().Be(1);
        (await db.EventFiles.FindAsync(missingPrelims.Id)).Should().BeNull(
            because: "the present Prelims row holds part 1");
        (await db.EventFiles.FindAsync(presentPrelims.Id)).Should().NotBeNull();
        (await db.EventFiles.FindAsync(missingMainCard.Id)).Should().NotBeNull(
            because: "no present row holds Main Card, so its missing row still reports");
    }

    [Fact]
    public async Task RemovesTheRecycleBinRowOfAPartAnotherRowHolds()
    {
        using var db = CreateDb();
        var evt = new Event
        {
            Title = "Hull City vs Everton",
            Sport = "Soccer",
            EventDate = new DateTime(2026, 12, 13, 15, 0, 0, DateTimeKind.Utc),
        };
        db.Events.Add(evt);
        await db.SaveChangesAsync();

        var recycleBin = Path.Combine(_tempDir, ".Recycle.Bin");
        Directory.CreateDirectory(recycleBin);
        var recycledPath = Path.Combine(recycleBin, "returned.mkv");
        await File.WriteAllTextAsync(recycledPath, "video");
        var presentPath = Path.Combine(_tempDir, "returned.mkv");
        await File.WriteAllTextAsync(presentPath, "video");

        var binRow = new EventFile
        {
            EventId = evt.Id,
            FilePath = recycledPath,
            Exists = false,
            MissingSince = DateTime.UtcNow.AddDays(-2),
        };
        var presentRow = new EventFile { EventId = evt.Id, FilePath = presentPath, Exists = true };
        db.EventFiles.AddRange(binRow, presentRow);
        await db.SaveChangesAsync();

        var removed = await InvokePruneAsync(db, _ => false);

        removed.Should().Be(1);
        (await db.EventFiles.FindAsync(binRow.Id)).Should().BeNull(
            because: "the present row holds the part, so the bin row only records a replaced file");
        (await db.EventFiles.FindAsync(presentRow.Id)).Should().NotBeNull();
    }

    [Fact]
    public async Task ScanRemovesTheStaleRowWhenAutoDeleteIsOff()
    {
        var media = Path.Combine(_tempDir, "media");
        Directory.CreateDirectory(media);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var darwin = MakeEvent("betr Darwin Triple Crown - Race 18", "ev-700028", 50,
            new DateTime(2026, 6, 20, 5, 50, 0, DateTimeKind.Utc));
        var melbourne = MakeEvent("Melbourne SuperSprint - Race 6", "ev-700016", 18,
            new DateTime(2026, 3, 7, 6, 55, 0, DateTimeKind.Utc));
        db.Events.AddRange(darwin, melbourne);
        db.RootFolders.Add(new RootFolder { Path = media });
        await db.SaveChangesAsync();

        var stalePath = Path.Combine(media,
            "Supercars - S2026E18 - betr Darwin Triple Crown - Race 18 - 1080P HDTV x264 AAC - sportarr-ev-700028.mkv");
        var currentPath = Path.Combine(media,
            "Supercars - S2026E50 - betr Darwin Triple Crown - Race 18 - 1080P HDTV x264 AAC - sportarr-ev-700028.mkv");
        var melbournePath = Path.Combine(media,
            "Supercars - S2026E18 - Melbourne SuperSprint - Race 6 - 1080P x264 - sportarr-ev-700016.mkv");
        await File.WriteAllTextAsync(currentPath, "race");
        await File.WriteAllTextAsync(melbournePath, "race");

        var staleDarwin = new EventFile
        {
            EventId = darwin.Id,
            FilePath = stalePath,
            Exists = false,
            MissingSince = DateTime.UtcNow.AddDays(-5),
        };
        var currentDarwin = new EventFile { EventId = darwin.Id, FilePath = currentPath, Exists = true };
        var melbourneRow = new EventFile { EventId = melbourne.Id, FilePath = melbournePath, Exists = true };
        db.EventFiles.AddRange(staleDarwin, currentDarwin, melbourneRow);
        await db.SaveChangesAsync();

        await RunScanAsync(db, Path.Combine(_tempDir, "config"));

        (await db.EventFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Id == staleDarwin.Id)).Should().BeNull(
            because: "the E50 row holds the Darwin file, so the E18 row only records a replaced file");
        (await db.EventFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Id == currentDarwin.Id)).Should().NotBeNull();
        (await db.EventFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Id == melbourneRow.Id)).Should().NotBeNull(
            because: "the Melbourne file is its own event's record, whatever its E18 name");
    }

    [Fact]
    public async Task ScanKeepsTheStaleRowUnderAnUnreachableRoot()
    {
        // The root folder is gone: a share that is down looks the same.
        var media = Path.Combine(_tempDir, "media");
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var darwin = MakeEvent("betr Darwin Triple Crown - Race 18", "ev-700028", 50,
            new DateTime(2026, 6, 20, 5, 50, 0, DateTimeKind.Utc));
        var melbourne = MakeEvent("Melbourne SuperSprint - Race 6", "ev-700016", 18,
            new DateTime(2026, 3, 7, 6, 55, 0, DateTimeKind.Utc));
        db.Events.AddRange(darwin, melbourne);
        db.RootFolders.Add(new RootFolder { Path = media });
        await db.SaveChangesAsync();

        var staleDarwin = new EventFile
        {
            EventId = darwin.Id,
            FilePath = Path.Combine(media,
                "Supercars - S2026E18 - betr Darwin Triple Crown - Race 18 - 1080P HDTV x264 AAC - sportarr-ev-700028.mkv"),
            Exists = false,
            MissingSince = DateTime.UtcNow.AddDays(-5),
        };
        var currentDarwin = new EventFile
        {
            EventId = darwin.Id,
            FilePath = Path.Combine(media,
                "Supercars - S2026E50 - betr Darwin Triple Crown - Race 18 - 1080P HDTV x264 AAC - sportarr-ev-700028.mkv"),
            Exists = true,
        };
        var melbourneRow = new EventFile
        {
            EventId = melbourne.Id,
            FilePath = Path.Combine(media,
                "Supercars - S2026E18 - Melbourne SuperSprint - Race 6 - 1080P x264 - sportarr-ev-700016.mkv"),
            Exists = true,
        };
        db.EventFiles.AddRange(staleDarwin, currentDarwin, melbourneRow);
        await db.SaveChangesAsync();

        await RunScanAsync(db, Path.Combine(_tempDir, "config"));

        (await db.EventFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Id == staleDarwin.Id)).Should().NotBeNull(
            because: "a held root can come back with the file");
        (await db.EventFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Id == currentDarwin.Id)).Should().NotBeNull();
        (await db.EventFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Id == melbourneRow.Id)).Should().NotBeNull();
    }

    [Fact]
    public async Task ScanStopsWhenThePruneCallIsCancelled()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new PruneStepCancel())
            .Options);
        await db.Database.EnsureCreatedAsync();

        Func<Task> scan = () => RunScanAsync(db, Path.Combine(_tempDir, "config"));

        await scan.Should().ThrowAsync<OperationCanceledException>();
    }

    private static async Task RunScanAsync(SportarrDbContext db, string configDir)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Sportarr:DataPath"] = configDir }).Build();
        var configService = new ConfigService(settings, NullLogger<ConfigService>.Instance);
        var config = await configService.GetConfigAsync();
        // 0 = never auto-delete, the setting under which the E18 row survived.
        config.EventFileMissingDeleteAfterDays = 0;
        using var services = new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton(configService)
            .AddSingleton<DownloadOwnershipCoordinator>()
            .BuildServiceProvider();
        var scan = new DiskScanService(services, NullLogger<DiskScanService>.Instance);
        var method = typeof(DiskScanService).GetMethod("ScanAllFilesAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(scan, new object[] { CancellationToken.None })!;
    }

    /// <summary>
    /// Stands in for a shutdown: the read the prune step makes of every file
    /// row throws, as a cancelled database call would.
    /// </summary>
    private sealed class PruneStepCancel : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var sql = command.CommandText;
            // Only the prune step reads the part columns without PartUnmonitoredByScan.
            if (sql.Contains("\"PartNumber\"") && sql.Contains("\"PartName\"")
                && !sql.Contains("PartUnmonitoredByScan"))
                throw new OperationCanceledException();
            return ValueTask.FromResult(result);
        }
    }
}

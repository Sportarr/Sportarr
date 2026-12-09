using System.Reflection;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

public class DiskScanPartCompletenessTests
{
    [Fact]
    public async Task DiskScanKeepsBothTrackedRowsWhenTwoFilesClaimOnePart()
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-duplicate-" + Guid.NewGuid());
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
                HasFile = true
            };
            db.Events.Add(evt);
            await db.SaveChangesAsync();
            var dvrPath = Path.Combine(root, "hull-dvr.mp4");
            var webPath = Path.Combine(root, "hull-web.mkv");
            await File.WriteAllTextAsync(dvrPath, "dvr");
            await File.WriteAllTextAsync(webPath, "web");
            db.EventFiles.AddRange(
                new EventFile { EventId = evt.Id, FilePath = dvrPath, Exists = true },
                new EventFile { EventId = evt.Id, FilePath = webPath, Exists = true });
            await db.SaveChangesAsync();

            var settings = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Sportarr:DataPath"] = Path.Combine(root, "config") })
                .Build();
            var config = new ConfigService(settings, NullLogger<ConfigService>.Instance);
            using var services = new ServiceCollection().AddSingleton(db).AddSingleton(config).AddSingleton<DownloadOwnershipCoordinator>()
                .BuildServiceProvider();
            var scan = new DiskScanService(services, NullLogger<DiskScanService>.Instance);
            var method = typeof(DiskScanService).GetMethod("ScanAllFilesAsync",
                BindingFlags.NonPublic | BindingFlags.Instance)!;
            await (Task)method.Invoke(scan, new object[] { CancellationToken.None })!;

            (await db.EventFiles.AsNoTracking().CountAsync()).Should().Be(2);
            File.Exists(dvrPath).Should().BeTrue();
            File.Exists(webPath).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DiskScanUnmonitorsPartialEventWhenItsLastFileWasDeleted()
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-deleted-part-" + Guid.NewGuid());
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
                Title = "UFC 9997", Sport = "Fighting",
                League = new League { Name = "UFC", Sport = "Fighting", MonitoredParts = "Main Card,Prelims" },
                EventDate = new DateTime(2026, 9, 1, 18, 0, 0, DateTimeKind.Utc),
                Monitored = true, HasFile = false
            };
            db.Events.Add(evt);
            db.MediaManagementSettings.Add(new MediaManagementSettings { UnmonitorDeletedEvents = true });
            await db.SaveChangesAsync();
            db.EventFiles.Add(new EventFile
            {
                EventId = evt.Id, FilePath = Path.Combine(root, "deleted-main.mkv"),
                Size = 1024, Exists = true, PartName = "Main Card", PartNumber = 3
            });
            await db.SaveChangesAsync();

            var settings = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Sportarr:DataPath"] = Path.Combine(root, "config") })
                .Build();
            var config = new ConfigService(settings, NullLogger<ConfigService>.Instance);
            using var services = new ServiceCollection()
                .AddSingleton(db)
                .AddSingleton(config).AddSingleton<DownloadOwnershipCoordinator>()
                .BuildServiceProvider();
            var scan = new DiskScanService(services, NullLogger<DiskScanService>.Instance);
            var method = typeof(DiskScanService).GetMethod("ScanAllFilesAsync",
                BindingFlags.NonPublic | BindingFlags.Instance)!;
            await (Task)method.Invoke(scan, new object[] { CancellationToken.None })!;

            (await db.EventFiles.AsNoTracking().SingleAsync()).Exists.Should().BeFalse();
            var saved = await db.Events.AsNoTracking().SingleAsync();
            saved.HasFile.Should().BeFalse();
            saved.Monitored.Should().BeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, true)]
    public async Task DiskScanKeepsStoredCompletenessAlignedWithImportedParts(
        bool hasPrelims, bool fullEvent, bool initiallyComplete, bool expectedComplete)
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-parts-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
                .UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();

            var league = new League { Name = "UFC", Sport = "Fighting", MonitoredParts = "Main Card,Prelims" };
            var evt = new Event
            {
                Title = "UFC 9997", Sport = "Fighting", League = league,
                EventDate = new DateTime(2026, 9, 1, 18, 0, 0, DateTimeKind.Utc),
                Monitored = true, HasFile = initiallyComplete
            };
            db.Events.Add(evt);
            db.MediaManagementSettings.Add(new MediaManagementSettings { UnmonitorDeletedEvents = true });
            await db.SaveChangesAsync();

            async Task AddFileAsync(int? partNumber, string name)
            {
                var path = Path.Combine(root, name);
                await File.WriteAllBytesAsync(path, new byte[1024]);
                db.EventFiles.Add(new EventFile
                {
                    EventId = evt.Id, FilePath = path, Size = 1024,
                    Exists = true, PartNumber = partNumber
                });
            }

            await AddFileAsync(fullEvent ? null : 3, "main.mkv");
            if (hasPrelims) await AddFileAsync(2, "prelims.mkv");
            await db.SaveChangesAsync();

            var settings = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Sportarr:DataPath"] = Path.Combine(root, "config") })
                .Build();
            var config = new ConfigService(settings, NullLogger<ConfigService>.Instance);
            using var services = new ServiceCollection()
                .AddSingleton(db)
                .AddSingleton(config).AddSingleton<DownloadOwnershipCoordinator>()
                .BuildServiceProvider();
            var scan = new DiskScanService(services, NullLogger<DiskScanService>.Instance);
            var method = typeof(DiskScanService).GetMethod("ScanAllFilesAsync",
                BindingFlags.NonPublic | BindingFlags.Instance)!;
            await (Task)method.Invoke(scan, new object[] { CancellationToken.None })!;

            var saved = await db.Events.AsNoTracking().SingleAsync();
            saved.HasFile.Should().Be(expectedComplete);
            saved.Monitored.Should().BeTrue("a partial card is not a deleted event");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DiskScanUnmonitorsTheDeletedPartAndKeepsTheOtherPartsMonitored()
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-unmonitor-one-part-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var (db, evt) = await SeedMultiPartCardAsync(root, unmonitorDeletedEvents: true);
            await AddPartAsync(db, evt, root, "early.mkv", 1, "Early Prelims");
            await AddPartAsync(db, evt, root, "prelims.mkv", 2, "Prelims", writeFile: false);
            await AddPartAsync(db, evt, root, "main.mkv", 3, "Main Card");
            await db.SaveChangesAsync();

            var logger = new RecordingLogger();
            await RunDiskScanAsync(root, db, logger);

            var saved = await db.Events.AsNoTracking().SingleAsync();
            saved.MonitoredParts.Should().Be("Early Prelims,Main Card");
            saved.Monitored.Should().BeTrue("only the deleted part is unmonitored");
            saved.HasFile.Should().BeTrue("the surviving parts still cover the event");
            (await db.EventFiles.AsNoTracking().SingleAsync(f => f.PartNumber == 2))
                .Exists.Should().BeFalse();
            logger.Messages.Should().Contain(m =>
                m.Contains("[Disk Scan] Unmonitored part(s)") && m.Contains("Prelims"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true, "Early Prelims,Main Card")]
    [InlineData(false, null)]
    public async Task DiskScanUnmonitorsTheDeletedPartOnlyWhenTheSettingIsOn(bool unmonitorDeletedEvents, string? expectedParts)
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-unmonitor-setting-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var (db, evt) = await SeedMultiPartCardAsync(root, unmonitorDeletedEvents);
            await AddPartAsync(db, evt, root, "early.mkv", 1, "Early Prelims");
            await AddPartAsync(db, evt, root, "prelims.mkv", 2, "Prelims", writeFile: false);
            await AddPartAsync(db, evt, root, "main.mkv", 3, "Main Card");
            await db.SaveChangesAsync();

            await RunDiskScanAsync(root, db);

            var saved = await db.Events.AsNoTracking().SingleAsync();
            saved.MonitoredParts.Should().Be(expectedParts);
            saved.Monitored.Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DiskScanKeepsAPartMonitoredWhenAnotherFileStillCoversIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-readded-part-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var (db, evt) = await SeedMultiPartCardAsync(root, unmonitorDeletedEvents: true);
            await AddPartAsync(db, evt, root, "early.mkv", 1, "Early Prelims", writeFile: false);
            await AddPartAsync(db, evt, root, "prelims-old.mkv", 2, "Prelims", writeFile: false);
            await AddPartAsync(db, evt, root, "prelims-new.mkv", 2, "Prelims");
            await AddPartAsync(db, evt, root, "main.mkv", 3, "Main Card");
            await db.SaveChangesAsync();

            await RunDiskScanAsync(root, db);

            var saved = await db.Events.AsNoTracking().SingleAsync();
            saved.MonitoredParts.Should().Be("Prelims,Main Card");
            saved.Monitored.Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DiskScanDoesNotRemonitorAnUnmonitoredPartWhenItsFileReturns()
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-part-returns-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var (db, evt) = await SeedMultiPartCardAsync(root, unmonitorDeletedEvents: true);
            await AddPartAsync(db, evt, root, "early.mkv", 1, "Early Prelims");
            await AddPartAsync(db, evt, root, "prelims.mkv", 2, "Prelims", writeFile: false);
            await AddPartAsync(db, evt, root, "main.mkv", 3, "Main Card");
            await db.SaveChangesAsync();

            await RunDiskScanAsync(root, db);
            (await db.Events.AsNoTracking().SingleAsync()).MonitoredParts
                .Should().Be("Early Prelims,Main Card");

            await File.WriteAllBytesAsync(Path.Combine(root, "prelims.mkv"), new byte[1024]);
            await RunDiskScanAsync(root, db);

            var saved = await db.Events.AsNoTracking().SingleAsync();
            saved.MonitoredParts.Should().Be("Early Prelims,Main Card");
            saved.Monitored.Should().BeTrue();
            (await db.EventFiles.AsNoTracking().SingleAsync(f => f.PartNumber == 2))
                .Exists.Should().BeTrue();

            // The file is deleted again. The fresh loss is collected, but
            // the part stays unmonitored: the scan never re-monitors it.
            File.Delete(Path.Combine(root, "prelims.mkv"));
            await RunDiskScanAsync(root, db);

            saved = await db.Events.AsNoTracking().SingleAsync();
            saved.MonitoredParts.Should().Be("Early Prelims,Main Card");
            saved.Monitored.Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DiskScanKeepsThePartsWhenEveryFileOfTheEventIsDeleted()
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-all-parts-deleted-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var (db, evt) = await SeedMultiPartCardAsync(root, unmonitorDeletedEvents: true);
            await AddPartAsync(db, evt, root, "early.mkv", 1, "Early Prelims", writeFile: false);
            await AddPartAsync(db, evt, root, "prelims.mkv", 2, "Prelims", writeFile: false);
            await AddPartAsync(db, evt, root, "main.mkv", 3, "Main Card", writeFile: false);
            await db.SaveChangesAsync();

            var logger = new RecordingLogger();
            await RunDiskScanAsync(root, db, logger);

            var saved = await db.Events.AsNoTracking().SingleAsync();
            saved.Monitored.Should().BeFalse();
            saved.MonitoredParts.Should().BeNull("re-monitoring the event must bring its parts back");
            // The issue's expected line: the event-level branch owns the
            // whole-event case, so it must still log, and the part path
            // must stay silent for it.
            logger.Messages.Should().Contain(m =>
                m.StartsWith("[Disk Scan] Unmonitored 1 event(s) whose files were deleted from disk"));
            logger.Messages.Should().NotContain(m => m.Contains("Unmonitored part(s)"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DiskScanUnmonitorsTheEventWhenItsLastMonitoredPartIsDeleted()
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-last-monitored-part-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var (db, evt) = await SeedMultiPartCardAsync(root, unmonitorDeletedEvents: true);
            evt.MonitoredParts = "Main Card";
            await AddPartAsync(db, evt, root, "prelims.mkv", 2, "Prelims");
            await AddPartAsync(db, evt, root, "main.mkv", 3, "Main Card", writeFile: false);
            await db.SaveChangesAsync();

            await RunDiskScanAsync(root, db);

            var saved = await db.Events.AsNoTracking().SingleAsync();
            saved.Monitored.Should().BeFalse();
            saved.MonitoredParts.Should().Be("Main Card", "an empty value means no part filter");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DiskScanUnmonitorsAPartAlreadyRecordedMissingFromAnEarlierScan()
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-premissing-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var (db, evt) = await SeedMultiPartCardAsync(root, unmonitorDeletedEvents: true);
            await AddPartAsync(db, evt, root, "early.mkv", 1, "Early Prelims");
            // A row an earlier scan already stamped missing: the flag does not
            // flip this time, so it must still be unmonitored on state alone.
            await AddPartAsync(db, evt, root, "prelims.mkv", 2, "Prelims", writeFile: false, exists: false);
            await AddPartAsync(db, evt, root, "main.mkv", 3, "Main Card");
            await db.SaveChangesAsync();

            await RunDiskScanAsync(root, db);

            var saved = await db.Events.AsNoTracking().SingleAsync();
            saved.MonitoredParts.Should().Be("Early Prelims,Main Card");
            saved.Monitored.Should().BeTrue();
            saved.HasFile.Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DiskScanUnmonitorsAPartRecordedMissingWhileTheSettingWasOff()
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-setting-later-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var (db, evt) = await SeedMultiPartCardAsync(root, unmonitorDeletedEvents: false);
            await AddPartAsync(db, evt, root, "early.mkv", 1, "Early Prelims");
            await AddPartAsync(db, evt, root, "prelims.mkv", 2, "Prelims");
            await AddPartAsync(db, evt, root, "main.mkv", 3, "Main Card");
            await db.SaveChangesAsync();

            // The file is deleted and a scan records the loss while
            // Unmonitor Deleted Events is still off.
            File.Delete(Path.Combine(root, "prelims.mkv"));
            await RunDiskScanAsync(root, db);
            (await db.EventFiles.AsNoTracking().SingleAsync(f => f.PartNumber == 2))
                .Exists.Should().BeFalse();

            // The user turns the setting on. The next scan unmonitors the
            // part, because the scan never unmonitored it.
            await db.MediaManagementSettings
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.UnmonitorDeletedEvents, true));
            await RunDiskScanAsync(root, db);

            var saved = await db.Events.AsNoTracking().SingleAsync();
            saved.MonitoredParts.Should().Be("Early Prelims,Main Card");
            saved.Monitored.Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DiskScanKeepsEveryPartMonitoredWhileAWholeEventFileIsPresent()
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-full-event-covers-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var (db, evt) = await SeedMultiPartCardAsync(root, unmonitorDeletedEvents: true);
            await AddPartAsync(db, evt, root, "full.mkv", 0, "Full Event");
            await AddPartAsync(db, evt, root, "prelims.mkv", 2, "Prelims", writeFile: false);
            await AddPartAsync(db, evt, root, "main.mkv", 3, "Main Card", writeFile: false);
            await db.SaveChangesAsync();

            await RunDiskScanAsync(root, db);

            var saved = await db.Events.AsNoTracking().SingleAsync();
            saved.MonitoredParts.Should().BeNull("one whole-event file covers the whole card");
            saved.Monitored.Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DiskScanKeepsAReMonitoredPartMonitoredWhileItsFileStaysMissing()
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-remonitor-part-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var (db, evt) = await SeedMultiPartCardAsync(root, unmonitorDeletedEvents: true);
            await AddPartAsync(db, evt, root, "early.mkv", 1, "Early Prelims");
            await AddPartAsync(db, evt, root, "prelims.mkv", 2, "Prelims", writeFile: false);
            await AddPartAsync(db, evt, root, "main.mkv", 3, "Main Card");
            await db.SaveChangesAsync();

            await RunDiskScanAsync(root, db);
            (await db.Events.AsNoTracking().SingleAsync()).MonitoredParts
                .Should().Be("Early Prelims,Main Card");

            // The user re-monitors the part in the UI. Its file stays gone.
            await db.Events.Where(e => e.Id == evt.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.MonitoredParts, "Early Prelims,Prelims,Main Card"));

            await RunDiskScanAsync(root, db);

            var saved = await db.Events.AsNoTracking().SingleAsync();
            saved.MonitoredParts.Should().Be("Early Prelims,Prelims,Main Card",
                "a manual re-monitor is never undone by a later scan");
            saved.Monitored.Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DiskScanUnmonitorsAReMonitoredPartWhenItsFileIsDeletedAgain()
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-redelete-part-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var (db, evt) = await SeedMultiPartCardAsync(root, unmonitorDeletedEvents: true);
            await AddPartAsync(db, evt, root, "early.mkv", 1, "Early Prelims");
            await AddPartAsync(db, evt, root, "prelims.mkv", 2, "Prelims", writeFile: false);
            await AddPartAsync(db, evt, root, "main.mkv", 3, "Main Card");
            await db.SaveChangesAsync();

            // Scan 1: the file is gone, so the part is unmonitored and the
            // row carries the flag.
            await RunDiskScanAsync(root, db);
            (await db.Events.AsNoTracking().SingleAsync()).MonitoredParts
                .Should().Be("Early Prelims,Main Card");

            // The user re-monitors the part in the UI.
            await db.Events.Where(e => e.Id == evt.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.MonitoredParts, "Early Prelims,Prelims,Main Card"));

            // Scan 2: the file returns. The flag must clear, or a later
            // deletion could never unmonitor the part again.
            await File.WriteAllBytesAsync(Path.Combine(root, "prelims.mkv"), new byte[1024]);
            await RunDiskScanAsync(root, db);
            (await db.EventFiles.AsNoTracking().SingleAsync(f => f.PartNumber == 2))
                .PartUnmonitoredByScan.Should().BeFalse();

            // Scan 3: the file is deleted again. The part is unmonitored again.
            File.Delete(Path.Combine(root, "prelims.mkv"));
            await RunDiskScanAsync(root, db);

            var saved = await db.Events.AsNoTracking().SingleAsync();
            saved.MonitoredParts.Should().Be("Early Prelims,Main Card");
            saved.Monitored.Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DiskScanUnmonitorsADeletedPartWhenTheEventPartsValueIsBlank()
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-blank-parts-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var (db, evt) = await SeedMultiPartCardAsync(root, unmonitorDeletedEvents: true);
            // A blank value means no part filter: the league value applies.
            evt.MonitoredParts = "";
            await AddPartAsync(db, evt, root, "early.mkv", 1, "Early Prelims");
            await AddPartAsync(db, evt, root, "prelims.mkv", 2, "Prelims", writeFile: false);
            await AddPartAsync(db, evt, root, "main.mkv", 3, "Main Card");
            await db.SaveChangesAsync();

            await RunDiskScanAsync(root, db);

            var saved = await db.Events.AsNoTracking().SingleAsync();
            saved.MonitoredParts.Should().Be("Early Prelims,Main Card");
            saved.Monitored.Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DiskScanUnmonitorsADeletedPartOfANonFightingEvent()
    {
        var root = Path.Combine(Path.GetTempPath(), "sportarr-scan-nonfighting-part-" + Guid.NewGuid());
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
                Title = "Arsenal vs Chelsea", Sport = "Soccer",
                League = new League
                {
                    Name = "Premier League", Sport = "Soccer",
                    MonitoredParts = "Full Match,Extended Highlights"
                },
                EventDate = new DateTime(2026, 10, 11, 15, 0, 0, DateTimeKind.Utc),
                Monitored = true, HasFile = true
            };
            db.Events.Add(evt);
            db.MediaManagementSettings.Add(new MediaManagementSettings { UnmonitorDeletedEvents = true });
            await db.SaveChangesAsync();

            var fullPath = Path.Combine(root, "full-match.mkv");
            await File.WriteAllBytesAsync(fullPath, new byte[1024]);
            db.EventFiles.Add(new EventFile
            {
                EventId = evt.Id, FilePath = fullPath, Size = 1024,
                Exists = true, PartName = "Full Match", PartNumber = 1
            });
            db.EventFiles.Add(new EventFile
            {
                EventId = evt.Id, FilePath = Path.Combine(root, "highlights.mkv"), Size = 1024,
                Exists = true, PartName = "Extended Highlights", PartNumber = 2
            });
            await db.SaveChangesAsync();

            await RunDiskScanAsync(root, db);

            var saved = await db.Events.AsNoTracking().SingleAsync();
            saved.MonitoredParts.Should().Be("Full Match");
            saved.Monitored.Should().BeTrue();
            saved.HasFile.Should().BeTrue();
            (await db.EventFiles.AsNoTracking().SingleAsync(f => f.PartNumber == 2))
                .Exists.Should().BeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A UFC card with multi-part episodes: the league monitors all three
    /// parts, the event has no parts value of its own.
    /// </summary>
    private static async Task<(SportarrDbContext Db, Event Event)> SeedMultiPartCardAsync(
        string root, bool unmonitorDeletedEvents)
    {
        // The connection outlives this method: the in-memory database it
        // holds must stay open for the caller's scan runs.
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var evt = new Event
        {
            Title = "UFC 9997", Sport = "Fighting",
            League = new League { Name = "UFC", Sport = "Fighting", MonitoredParts = "Early Prelims,Prelims,Main Card" },
            EventDate = new DateTime(2026, 9, 1, 18, 0, 0, DateTimeKind.Utc),
            Monitored = true, HasFile = true
        };
        db.Events.Add(evt);
        db.MediaManagementSettings.Add(new MediaManagementSettings { UnmonitorDeletedEvents = unmonitorDeletedEvents });
        await db.SaveChangesAsync();
        return (db, evt);
    }

    private static async Task AddPartAsync(SportarrDbContext db, Event evt, string root,
        string fileName, int partNumber, string partName, bool writeFile = true, bool exists = true)
    {
        var path = Path.Combine(root, fileName);
        if (writeFile)
            await File.WriteAllBytesAsync(path, new byte[1024]);
        db.EventFiles.Add(new EventFile
        {
            EventId = evt.Id, FilePath = path, Size = 1024,
            Exists = exists, PartName = partName, PartNumber = partNumber
        });
    }

    private static async Task RunDiskScanAsync(string root, SportarrDbContext db,
        ILogger<DiskScanService>? logger = null)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Sportarr:DataPath"] = Path.Combine(root, "config") })
            .Build();
        var config = new ConfigService(settings, NullLogger<ConfigService>.Instance);
        using var services = new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton(config).AddSingleton<DownloadOwnershipCoordinator>()
            .BuildServiceProvider();
        var scan = new DiskScanService(services, logger ?? NullLogger<DiskScanService>.Instance);
        var method = typeof(DiskScanService).GetMethod("ScanAllFilesAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(scan, new object[] { CancellationToken.None })!;
    }

    private sealed class RecordingLogger : ILogger<DiskScanService>
    {
        public List<string> Messages { get; } = new();

        public IDisposable BeginScope<TState>(TState state) => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }
}

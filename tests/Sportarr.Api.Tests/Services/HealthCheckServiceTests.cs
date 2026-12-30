using System.Net;
using System.Text;
using System.Collections.Concurrent;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;

namespace Sportarr.Api.Tests.Services;

public class HealthCheckServiceTests : IDisposable
{
    private readonly string _tempDataPath;

    public HealthCheckServiceTests()
    {
        _tempDataPath = Path.Combine(Path.GetTempPath(), "sportarr-healthcheck-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(_tempDataPath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDataPath))
            Directory.Delete(_tempDataPath, recursive: true);
    }

    private static SportarrDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<SportarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new SportarrDbContext(options);
    }

    private class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;
        private readonly string _content;
        public StubHandler(HttpStatusCode statusCode, string content)
        {
            _statusCode = statusCode;
            _content = content;
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_content, Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>
    /// Simulates a real connectivity failure (DNS/refused/timeout), distinct
    /// from an HTTP error response - PingAsync treats ANY response, even a
    /// 5xx, as proof of reachability, so only this proves "unreachable".
    /// </summary>
    private class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            throw new HttpRequestException("Simulated connection failure");
        }
    }

    private HealthCheckService CreateService(
        SportarrDbContext db,
        HttpMessageHandler? githubHandler = null,
        HttpMessageHandler? hubHandler = null,
        DatabaseHealthTracker? databaseHealth = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Sportarr:DataPath"] = _tempDataPath })
            .Build();

        var configService = new ConfigService(
            configuration,
            Mock.Of<ILogger<ConfigService>>());

        var downloadClientService = new DownloadClientService(
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<ILoggerFactory>(),
            Mock.Of<ILogger<DownloadClientService>>(),
            new MemoryCache(new MemoryCacheOptions()),
            configService,
            Mock.Of<Sportarr.Api.Services.Interfaces.IRemotePathMappingService>(), new DownloadOwnershipCoordinator());

        var sportarrApiClient = new SportarrApiClient(
            new HttpClient(hubHandler ?? new StubHandler(HttpStatusCode.OK, "{}")),
            Mock.Of<ILogger<SportarrApiClient>>(),
            new ConfigurationBuilder().Build(),
            configService,
            new MemoryCache(new MemoryCacheOptions()));

        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory.Setup(f => f.CreateClient("TrashGuides"))
            .Returns(() => new HttpClient(githubHandler ?? new StubHandler(HttpStatusCode.ServiceUnavailable, "")));

        return new HealthCheckService(
            db,
            Mock.Of<ILogger<HealthCheckService>>(),
            downloadClientService,
            configService,
            new DiskSpaceService(Mock.Of<ILogger<DiskSpaceService>>()),
            sportarrApiClient,
            httpClientFactory.Object,
            new FileNamingService(Mock.Of<ILogger<FileNamingService>>()),
            databaseHealth ?? new DatabaseHealthTracker(),
            new BackupService(db, Mock.Of<ILogger<BackupService>>(), configuration, configService));
    }

    [Theory]
    [InlineData(true, "no longer accepts sign-in headers from any local network address")]
    [InlineData(false, "External sign-in headers are refused until Trusted proxies is set")]
    public async Task PerformAllChecksAsync_ExternalWithoutTrustedProxies_WarnsToSetThem(bool legacy, string expected)
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDataPath, "config.xml"),
            $"<Config><SettingsUpgradeLevel>999</SettingsUpgradeLevel><AuthenticationMethod>external</AuthenticationMethod><ExternalAuthLegacyProxyTrust>{legacy.ToString().ToLowerInvariant()}</ExternalAuthLegacyProxyTrust></Config>");
        using var db = CreateDb();

        var results = await CreateService(db).PerformAllChecksAsync();

        results.Should().ContainSingle(r => r.Type == HealthCheckType.TrustedProxiesMissing
            && r.Level == HealthCheckLevel.Warning
            && r.Details.Contains(expected)
            && r.Details.Contains("refused until Trusted proxies is set")
            && r.Details.Contains("TrustedProxies in config.xml"));
    }

    [Theory]
    [InlineData("external", "172.18.0.2")]
    [InlineData("forms", "")]
    public async Task PerformAllChecksAsync_TrustedProxiesSetOrNotExternal_NoWarning(string method, string proxies)
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDataPath, "config.xml"),
            $"<Config><SettingsUpgradeLevel>999</SettingsUpgradeLevel><AuthenticationMethod>{method}</AuthenticationMethod><TrustedProxies>{proxies}</TrustedProxies></Config>");
        using var db = CreateDb();

        var results = await CreateService(db).PerformAllChecksAsync();

        results.Should().NotContain(r => r.Type == HealthCheckType.TrustedProxiesMissing);
    }

    [Fact]
    public async Task PerformAllChecksAsync_EnabledNotificationWithFailedLastSend_SurfacesNotificationTestFailed()
    {
        using var db = CreateDb();
        db.Notifications.Add(new Notification
        {
            Name = "Broken Discord",
            Implementation = "Discord",
            Enabled = true,
            LastNotificationSucceeded = false,
            LastNotificationError = "401 Unauthorized"
        });
        await db.SaveChangesAsync();

        var results = await CreateService(db).PerformAllChecksAsync();

        results.Should().Contain(r => r.Type == HealthCheckType.NotificationTestFailed
            && r.Message.Contains("Broken Discord")
            && r.Details == "401 Unauthorized");
    }

    [Fact]
    public async Task PerformAllChecksAsync_DisabledNotificationWithFailedLastSend_NotSurfaced()
    {
        using var db = CreateDb();
        db.Notifications.Add(new Notification
        {
            Name = "Disabled Discord",
            Implementation = "Discord",
            Enabled = false,
            LastNotificationSucceeded = false
        });
        await db.SaveChangesAsync();

        var results = await CreateService(db).PerformAllChecksAsync();

        results.Should().NotContain(r => r.Type == HealthCheckType.NotificationTestFailed);
    }

    [Fact]
    public async Task PerformAllChecksAsync_NotificationNeverSent_NotSurfaced()
    {
        using var db = CreateDb();
        db.Notifications.Add(new Notification
        {
            Name = "Never Tested",
            Implementation = "Discord",
            Enabled = true,
            LastNotificationSucceeded = null
        });
        await db.SaveChangesAsync();

        var results = await CreateService(db).PerformAllChecksAsync();

        results.Should().NotContain(r => r.Type == HealthCheckType.NotificationTestFailed);
    }

    [Fact]
    public async Task PerformAllChecksAsync_NotificationLastSendSucceeded_NotSurfaced()
    {
        using var db = CreateDb();
        db.Notifications.Add(new Notification
        {
            Name = "Working Discord",
            Implementation = "Discord",
            Enabled = true,
            LastNotificationSucceeded = true
        });
        await db.SaveChangesAsync();

        var results = await CreateService(db).PerformAllChecksAsync();

        results.Should().NotContain(r => r.Type == HealthCheckType.NotificationTestFailed);
    }

    [Fact]
    public async Task PerformAllChecksAsync_GitHubReleaseIsNewer_SurfacesUpdateAvailable()
    {
        using var db = CreateDb();
        var githubJson = $$"""{"tag_name": "v99.0.0"}""";
        var service = CreateService(db, new StubHandler(HttpStatusCode.OK, githubJson));

        var results = await service.PerformAllChecksAsync();

        results.Should().Contain(r => r.Type == HealthCheckType.UpdateAvailable
            && r.Message.Contains("99.0.0"));
    }

    [Fact]
    public async Task PerformAllChecksAsync_GitHubReleaseIsSameOrOlder_NoUpdateAvailable()
    {
        using var db = CreateDb();
        var githubJson = $$"""{"tag_name": "v0.0.1"}""";
        var service = CreateService(db, new StubHandler(HttpStatusCode.OK, githubJson));

        var results = await service.PerformAllChecksAsync();

        results.Should().NotContain(r => r.Type == HealthCheckType.UpdateAvailable);
    }

    [Fact]
    public async Task PerformAllChecksAsync_GitHubUnreachable_DoesNotThrowOrSurfaceUpdateAvailable()
    {
        using var db = CreateDb();
        var service = CreateService(db, new StubHandler(HttpStatusCode.ServiceUnavailable, ""));

        var act = async () => await service.PerformAllChecksAsync();

        await act.Should().NotThrowAsync();
        var results = await service.PerformAllChecksAsync();
        results.Should().NotContain(r => r.Type == HealthCheckType.UpdateAvailable);
    }

    [Fact]
    public async Task PerformAllChecksAsync_MetadataApiConnectionFails_SurfacesMetadataApiUnavailable()
    {
        using var db = CreateDb();
        var service = CreateService(db, hubHandler: new ThrowingHandler());

        var results = await service.PerformAllChecksAsync();

        results.Should().Contain(r => r.Type == HealthCheckType.MetadataApiUnavailable);
    }

    [Fact]
    public async Task PerformAllChecksAsync_MetadataApiReturnsErrorStatus_StillCountsAsReachable()
    {
        // Any HTTP response (even a 5xx) proves connectivity - only a
        // connection-level exception should surface MetadataApiUnavailable.
        using var db = CreateDb();
        var service = CreateService(db, hubHandler: new StubHandler(HttpStatusCode.ServiceUnavailable, ""));

        var results = await service.PerformAllChecksAsync();

        results.Should().NotContain(r => r.Type == HealthCheckType.MetadataApiUnavailable);
    }

    // Issue #288. A damaged database had no health check of its own. The
    // CorruptedDatabase type existed but only the catch-all raised it, under
    // the message "Health check system error", and only if a check happened
    // to touch a damaged table. An instance ran 15 days without a word.

    [Fact]
    public async Task PerformAllChecksAsync_DamagedDatabase_SurfacesAnError()
    {
        using var db = CreateDb();
        var damaged = new DatabaseHealthTracker();
        damaged.RecordFailure(new Microsoft.Data.Sqlite.SqliteException("database disk image is malformed", 11));
        var service = CreateService(db, databaseHealth: damaged);

        var results = await service.PerformAllChecksAsync();

        var damage = results.Should().ContainSingle(r => r.Type == HealthCheckType.CorruptedDatabase).Subject;
        damage.Level.Should().Be(HealthCheckLevel.Error);
        damage.Message.Should().Contain("damaged");
        damage.Details.Should().Contain("Restoring a backup", "a restore from before the damage is the usual repair");
        damage.Details.Should().Contain("REINDEX", "index damage can sometimes be undone without a restore");
    }

    [Fact]
    public async Task PerformAllChecksAsync_HealthyDatabase_SaysNothingAboutDamage()
    {
        using var db = CreateDb();
        var service = CreateService(db);

        var results = await service.PerformAllChecksAsync();

        results.Should().NotContain(r => r.Type == HealthCheckType.CorruptedDatabase);
    }

    [Fact]
    public async Task PerformAllChecksAsync_OrdinaryQueryFailure_IsNotReportedAsDamage()
    {
        // A constraint violation must never take an instance unhealthy.
        using var db = CreateDb();
        var tracker = new DatabaseHealthTracker();
        tracker.RecordFailure(new Microsoft.Data.Sqlite.SqliteException("UNIQUE constraint failed", 19));
        var service = CreateService(db, databaseHealth: tracker);

        var results = await service.PerformAllChecksAsync();

        results.Should().NotContain(r => r.Type == HealthCheckType.CorruptedDatabase);
    }

    [Fact]
    public async Task PerformAllChecksAsync_NoBackupsYet_SaysNothing()
    {
        // A fresh install and an install whose backups broke look identical
        // from here, so silence until a first backup exists.
        using var db = CreateDb();
        var service = CreateService(db);

        var results = await service.PerformAllChecksAsync();

        results.Should().NotContain(r => r.Type == HealthCheckType.BackupsFailing);
    }

    [Fact]
    public async Task PerformAllChecksAsync_BackupsStoppedAfterWorking_SurfacesAWarning()
    {
        // The scheduled run logs its failure and moves on, so backups that
        // stop leave no trace a user would see.
        using var db = CreateDb();
        var backupFolder = Path.Combine(_tempDataPath, "Backups");
        Directory.CreateDirectory(backupFolder);
        var stale = Path.Combine(backupFolder, "sportarr_backup_20260101_000000.zip");
        await File.WriteAllTextAsync(stale, "not a real archive");
        File.SetCreationTimeUtc(stale, DateTime.UtcNow.AddDays(-60));

        var service = CreateService(db);

        var results = await service.PerformAllChecksAsync();

        var backups = results.Should().ContainSingle(r => r.Type == HealthCheckType.BackupsFailing).Subject;
        backups.Level.Should().Be(HealthCheckLevel.Warning);
        backups.Message.Should().Contain("stopped");
    }

    [Fact]
    public async Task PerformAllChecksAsync_DoesNotWriteToAnIdleRootFolder()
    {
        using var db = CreateDb();
        var root = Path.Combine(_tempDataPath, "library");
        Directory.CreateDirectory(root);
        db.RootFolders.Add(new RootFolder { Path = root });
        await db.SaveChangesAsync();
        var writes = new ConcurrentBag<string>();
        using var watcher = new FileSystemWatcher(root)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
            EnableRaisingEvents = true
        };
        watcher.Created += (_, args) => writes.Add(args.Name ?? string.Empty);
        watcher.Changed += (_, args) => writes.Add(args.Name ?? string.Empty);

        await CreateService(db).PerformAllChecksAsync();
        await Task.Delay(100);

        writes.Should().BeEmpty("recurring health checks must not wake an idle media disk");
    }

    // Issue #497. A file put back on disk raises no event this service sees,
    // so the warning used to wait for the disk scan. A pass with the
    // recheck flag checks every stamped path, and a Refresh clears the
    // notice.
    [Fact]
    public async Task PerformAllChecksAsync_AFileRestoredToDisk_ClearsTheMissingFilesWarning()
    {
        using var db = CreateDb();
        var returned = Path.Combine(_tempDataPath, "returned.mkv");
        await File.WriteAllTextAsync(returned, "video");

        var evt = new Event
        {
            Title = "Hull City vs Everton",
            Sport = "Soccer",
            HasFile = true,
            FilePath = returned,
            EventDate = DateTime.UtcNow.AddDays(-2),
        };
        db.Events.Add(evt);
        await db.SaveChangesAsync();
        db.EventFiles.Add(new EventFile
        {
            EventId = evt.Id,
            FilePath = returned,
            Exists = false,
            MissingSince = DateTime.UtcNow.AddDays(-2),
        });
        await db.SaveChangesAsync();

        var results = await CreateService(db).PerformAllChecksAsync(recheckMissingFiles: true);

        results.Should().NotContain(r => r.Message.Contains("no longer on disk"),
            "the file is back, so the pass clears the stamp");
        var row = await db.EventFiles.AsNoTracking().SingleAsync();
        row.Exists.Should().BeTrue();
        row.MissingSince.Should().BeNull();
        row.LastVerified.Should().NotBeNull();
    }

    // The restored file fills the part, so Refresh drops the bin record
    // like any other replaced file instead of counting it forever.
    [Fact]
    public async Task PerformAllChecksAsync_AFileInTheRecycleBin_DropsWhenTheRestoredFileHoldsThePart()
    {
        using var db = CreateDb();
        var recycleBin = Path.Combine(_tempDataPath, "recyclebin");
        Directory.CreateDirectory(recycleBin);
        var recycled = Path.Combine(recycleBin, "returned.mkv");
        await File.WriteAllTextAsync(recycled, "video");
        var restored = Path.Combine(_tempDataPath, "restored.mkv");
        await File.WriteAllTextAsync(restored, "video");
        await File.WriteAllTextAsync(Path.Combine(_tempDataPath, "config.xml"),
            $"<Config><SettingsUpgradeLevel>999</SettingsUpgradeLevel><RecycleBin>{recycleBin}</RecycleBin></Config>");

        var evt = new Event
        {
            Title = "Hull City vs Everton",
            Sport = "Soccer",
            HasFile = true,
            FilePath = recycled,
            EventDate = DateTime.UtcNow.AddDays(-2),
        };
        db.Events.Add(evt);
        await db.SaveChangesAsync();
        db.EventFiles.Add(new EventFile
        {
            EventId = evt.Id,
            FilePath = recycled,
            Exists = false,
            MissingSince = DateTime.UtcNow.AddDays(-2),
        });
        db.EventFiles.Add(new EventFile
        {
            EventId = evt.Id,
            FilePath = restored,
            Exists = false,
            MissingSince = DateTime.UtcNow.AddDays(-2),
        });
        await db.SaveChangesAsync();

        var results = await CreateService(db).PerformAllChecksAsync(recheckMissingFiles: true);

        results.Should().NotContain(r => r.Message.Contains("no longer on disk"),
            "the file back outside the bin holds the part, so the bin record is redundant");
        var rows = await db.EventFiles.AsNoTracking().ToListAsync();
        rows.Should().NotContain(r => r.FilePath == recycled,
            because: "the restored row covers the part, so the bin record only records a replaced file");
        var returnedRow = rows.Should().ContainSingle(r => r.FilePath == restored).Subject;
        returnedRow.Exists.Should().BeTrue("the file is back outside the bin");
        returnedRow.MissingSince.Should().BeNull();
        returnedRow.LastVerified.Should().NotBeNull();
    }

    // The banner polls the plain pass every 60 s per tab. Checking the disk
    // on every poll would wake idle media disks, so the plain pass counts
    // stamped rows only and leaves the reset to the Refresh recheck.
    [Fact]
    public async Task PerformAllChecksAsync_WithoutRecheck_DoesNotTouchTheDisk()
    {
        using var db = CreateDb();
        var restored = Path.Combine(_tempDataPath, "restored.mkv");
        await File.WriteAllTextAsync(restored, "video");

        var evt = new Event
        {
            Title = "Hull City vs Everton",
            Sport = "Soccer",
            HasFile = true,
            FilePath = restored,
            EventDate = DateTime.UtcNow.AddDays(-2),
        };
        db.Events.Add(evt);
        await db.SaveChangesAsync();
        db.EventFiles.Add(new EventFile
        {
            EventId = evt.Id,
            FilePath = restored,
            Exists = false,
            MissingSince = DateTime.UtcNow.AddDays(-2),
        });
        await db.SaveChangesAsync();

        var results = await CreateService(db).PerformAllChecksAsync();

        var warning = results.Should()
            .ContainSingle(r => r.Message.Contains("no longer on disk")).Subject;
        warning.Message.Should().Be("1 imported file(s) are no longer on disk",
            "the ordinary poll counts the stamp, it does not look for the file");
        var row = await db.EventFiles.AsNoTracking().SingleAsync();
        row.Exists.Should().BeFalse("only a Refresh recheck may clear the stamp");
        row.MissingSince.Should().NotBeNull();
    }

    private static Event MakeSupercarsEvent(string title, string externalId, int episodeNumber, DateTime eventDate) => new()
    {
        Title = title,
        Sport = "Motorsport",
        League = new League { Name = "Supercars", Sport = "Motorsport" },
        ExternalId = externalId,
        Season = "2026",
        EpisodeNumber = episodeNumber,
        EventDate = eventDate,
    };

    // Issue #508. The episode numbers changed, so the event file sits on
    // disk under another name and a fresh row tracks it. The stamped old row
    // only records the replaced file, so a Refresh drops it the way the disk
    // scan does and stops counting it.
    [Fact]
    public async Task Refresh_DropsAMissingRecordWhosePartAnotherFileOnDiskHolds()
    {
        var media = Path.Combine(_tempDataPath, "media");
        Directory.CreateDirectory(media);
        using var db = CreateDb();

        var darwin = MakeSupercarsEvent("betr Darwin Triple Crown - Race 18", "ev-700028", 50,
            new DateTime(2026, 6, 20, 5, 50, 0, DateTimeKind.Utc));
        var melbourne = MakeSupercarsEvent("Melbourne SuperSprint - Race 6", "ev-700016", 18,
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

        var results = await CreateService(db).PerformAllChecksAsync(recheckMissingFiles: true);

        results.Should().NotContain(r => r.Type == HealthCheckType.MissingFilesOnDisk,
            "the E50 row holds the Darwin file, so the E18 row only records a replaced file");
        (await db.EventFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Id == staleDarwin.Id)).Should().BeNull(
            "Refresh deletes the stale row instead of only re-stamping it");
        (await db.EventFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Id == currentDarwin.Id)).Should().NotBeNull();
        (await db.EventFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Id == melbourneRow.Id)).Should().NotBeNull(
            because: "the Melbourne file is its own event's record, whatever its E18 name");
    }

    // A missing record whose part no present record of its event holds still
    // reports after a Refresh: the reporter's Tottenham v Everton file was
    // genuinely gone, not replaced by a renumbered one.
    [Fact]
    public async Task Refresh_KeepsAMissingRecordNoOtherFileReplaces()
    {
        var media = Path.Combine(_tempDataPath, "media");
        Directory.CreateDirectory(media);
        using var db = CreateDb();

        var darwin = MakeSupercarsEvent("betr Darwin Triple Crown - Race 18", "ev-700028", 50,
            new DateTime(2026, 6, 20, 5, 50, 0, DateTimeKind.Utc));
        var melbourne = MakeSupercarsEvent("Melbourne SuperSprint - Race 6", "ev-700016", 18,
            new DateTime(2026, 3, 7, 6, 55, 0, DateTimeKind.Utc));
        var spurs = new Event
        {
            Title = "Tottenham Hotspur v Everton",
            Sport = "Soccer",
            EventDate = new DateTime(2026, 12, 13, 15, 0, 0, DateTimeKind.Utc),
        };
        db.Events.AddRange(darwin, melbourne, spurs);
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
        var totenhamRow = new EventFile
        {
            EventId = spurs.Id,
            FilePath = Path.Combine(media,
                "Premier League - S2026E17 - Tottenham Hotspur v Everton - 1080P.mkv"),
            Exists = false,
            MissingSince = DateTime.UtcNow.AddDays(-19),
        };
        db.EventFiles.AddRange(staleDarwin, currentDarwin, melbourneRow, totenhamRow);
        await db.SaveChangesAsync();

        var results = await CreateService(db).PerformAllChecksAsync(recheckMissingFiles: true);

        var warning = results.Should()
            .ContainSingle(r => r.Type == HealthCheckType.MissingFilesOnDisk).Subject;
        warning.Message.Should().Be("1 imported file(s) are no longer on disk",
            "no present row holds the Tottenham part, so only its stamp counts");
        var row = await db.EventFiles.AsNoTracking().SingleAsync(f => f.Id == totenhamRow.Id);
        row.Exists.Should().BeFalse();
        row.MissingSince.Should().NotBeNull();
    }

    // A stale record under a root folder that is gone stays, as in the disk
    // scan: the share can come back with the file.
    [Fact]
    public async Task Refresh_KeepsTheStaleRecordUnderAnUnreachableRoot()
    {
        var media = Path.Combine(_tempDataPath, "media"); // never created: a share that is down
        using var db = CreateDb();

        var darwin = MakeSupercarsEvent("betr Darwin Triple Crown - Race 18", "ev-700028", 50,
            new DateTime(2026, 6, 20, 5, 50, 0, DateTimeKind.Utc));
        var melbourne = MakeSupercarsEvent("Melbourne SuperSprint - Race 6", "ev-700016", 18,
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

        var results = await CreateService(db).PerformAllChecksAsync(recheckMissingFiles: true);

        var warning = results.Should()
            .ContainSingle(r => r.Type == HealthCheckType.MissingFilesOnDisk).Subject;
        warning.Message.Should().Be("1 imported file(s) are no longer on disk");
        (await db.EventFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Id == staleDarwin.Id)).Should().NotBeNull(
            "a held root can come back with the file");
    }

    // The holder's file was deleted after the last scan, so its stored
    // Exists flag is stale. Refresh re-reads the disk before it lets a
    // present row hold a part, so the missing record still reports.
    [Fact]
    public async Task Refresh_KeepsAMissingRecordWhenTheHoldingFileIsGone()
    {
        var media = Path.Combine(_tempDataPath, "media");
        Directory.CreateDirectory(media);
        await File.WriteAllTextAsync(Path.Combine(media, "untouched.mkv"), "race"); // keeps the root reachable
        using var db = CreateDb();

        var darwin = MakeSupercarsEvent("betr Darwin Triple Crown - Race 18", "ev-700028", 50,
            new DateTime(2026, 6, 20, 5, 50, 0, DateTimeKind.Utc));
        db.Events.Add(darwin);
        db.RootFolders.Add(new RootFolder { Path = media });
        await db.SaveChangesAsync();

        var holderRow = new EventFile
        {
            EventId = darwin.Id,
            FilePath = Path.Combine(media,
                "Supercars - S2026E50 - betr Darwin Triple Crown - Race 18 - 1080P.mkv"), // deleted, never created
            Exists = true,
        };
        var missingRow = new EventFile
        {
            EventId = darwin.Id,
            FilePath = Path.Combine(media,
                "Supercars - S2026E18 - betr Darwin Triple Crown - Race 18 - 1080P.mkv"),
            Exists = false,
            MissingSince = DateTime.UtcNow.AddDays(-5),
        };
        db.EventFiles.AddRange(holderRow, missingRow);
        await db.SaveChangesAsync();

        var results = await CreateService(db).PerformAllChecksAsync(recheckMissingFiles: true);

        var warning = results.Should()
            .ContainSingle(r => r.Type == HealthCheckType.MissingFilesOnDisk).Subject;
        warning.Message.Should().Be("1 imported file(s) are no longer on disk",
            "the holder's file is gone, so its stale Exists flag must not hold the missing part");
        (await db.EventFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Id == missingRow.Id)).Should().NotBeNull(
            "the missing record is the one the user can act on");
        (await db.EventFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Id == holderRow.Id)).Should().NotBeNull(
            "the stale present row waits for the disk scan to stamp it");
    }

    // The holder's file sits in the recycle bin. The reset loop treats the
    // bin as not present. Refresh must not let the bin hold a part, so the
    // missing record still reports.
    [Fact]
    public async Task Refresh_KeepsAMissingRecordWhenTheHoldingFileIsInTheRecycleBin()
    {
        var recycleBin = Path.Combine(_tempDataPath, "recyclebin");
        Directory.CreateDirectory(recycleBin);
        var binned = Path.Combine(recycleBin, "race.mkv");
        await File.WriteAllTextAsync(binned, "video");
        await File.WriteAllTextAsync(Path.Combine(_tempDataPath, "config.xml"),
            $"<Config><SettingsUpgradeLevel>999</SettingsUpgradeLevel><RecycleBin>{recycleBin}</RecycleBin></Config>");
        using var db = CreateDb();

        var evt = new Event
        {
            Title = "Hull City vs Everton",
            Sport = "Soccer",
            EventDate = new DateTime(2026, 12, 13, 15, 0, 0, DateTimeKind.Utc),
        };
        db.Events.Add(evt);
        await db.SaveChangesAsync();

        var holderRow = new EventFile { EventId = evt.Id, FilePath = binned, Exists = true };
        var missingRow = new EventFile
        {
            EventId = evt.Id,
            FilePath = Path.Combine(_tempDataPath, "race-restored.mkv"),
            Exists = false,
            MissingSince = DateTime.UtcNow.AddDays(-2),
        };
        db.EventFiles.AddRange(holderRow, missingRow);
        await db.SaveChangesAsync();

        var results = await CreateService(db).PerformAllChecksAsync(recheckMissingFiles: true);

        var warning = results.Should()
            .ContainSingle(r => r.Type == HealthCheckType.MissingFilesOnDisk).Subject;
        warning.Message.Should().Be("1 imported file(s) are no longer on disk",
            "the recycle bin is not a present file, so it must not hold the missing part");
        (await db.EventFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Id == missingRow.Id)).Should().NotBeNull(
            "the missing record is the one the user can act on");
    }

    // Issue #507. A monitored event about to start with no recording
    // scheduled was silent until the file failed to appear. The health
    // pass now warns about it.
    [Fact]
    public async Task PerformAllChecksAsync_ImminentUnrecordedEvent_Warns()
    {
        using var db = CreateDb();
        db.IptvSources.Add(new IptvSource
        {
            Id = 1,
            Name = "Provider",
            Url = "http://m3u.test/playlist.m3u",
            IsActive = true,
        });
        db.Leagues.Add(new League { Id = 5, Name = "English Premier League", Sport = "Soccer" });
        db.Events.Add(new Event
        {
            Title = "Everton vs Liverpool",
            Sport = "Soccer",
            LeagueId = 5,
            EventDate = DateTime.UtcNow.AddHours(2),
        });
        db.Events.Add(new Event
        {
            Title = "Arsenal vs Chelsea",
            Sport = "Soccer",
            LeagueId = 5,
            EventDate = DateTime.UtcNow.AddHours(4),
        });
        await db.SaveChangesAsync();

        var results = await CreateService(db).PerformAllChecksAsync();

        var warning = results.Should().ContainSingle(r => r.Type == HealthCheckType.EventUnrecorded).Subject;
        warning.Level.Should().Be(HealthCheckLevel.Warning);
        // The monitor keys on Type and Message, so the Message must not
        // carry the count, or every change in it would re-alert.
        warning.Message.Should().Be("Monitored events are starting with no recording scheduled");
        warning.Details.Should().Contain("2 event(s) starting within 6 hour(s)");
        warning.Details.Should().Contain("Everton vs Liverpool");
        warning.Details.Should().Contain("Arsenal vs Chelsea");
        warning.Details.Should().Contain("No channel found");
    }

    // A hand-edited config.xml can hold a warning window outside the 1-72
    // the settings page saves. The health check clamps it, so the number
    // it shows is the window the scan used.
    [Fact]
    public async Task PerformAllChecksAsync_HandEditedWarningHours_ClampsTheShownWindow()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDataPath, "config.xml"),
            "<Config><DvrUnrecordedWarningHours>0</DvrUnrecordedWarningHours></Config>");
        using var db = CreateDb();
        db.IptvSources.Add(new IptvSource
        {
            Id = 1,
            Name = "Provider",
            Url = "http://m3u.test/playlist.m3u",
            IsActive = true,
        });
        db.Leagues.Add(new League { Id = 5, Name = "English Premier League", Sport = "Soccer" });
        db.Events.Add(new Event
        {
            Title = "Everton vs Liverpool",
            Sport = "Soccer",
            LeagueId = 5,
            EventDate = DateTime.UtcNow.AddMinutes(30),
        });
        await db.SaveChangesAsync();

        var results = await CreateService(db).PerformAllChecksAsync();

        var warning = results.Should().ContainSingle(r => r.Type == HealthCheckType.EventUnrecorded).Subject;
        warning.Details.Should().Contain("1 event(s) starting within 1 hour(s)");
        warning.Details.Should().Contain("Everton vs Liverpool");
    }

    [Fact]
    public async Task PerformAllChecksAsync_AFileGoneFromDisk_WarnsUnderItsOwnType()
    {
        using var db = CreateDb();
        var gone = Path.Combine(_tempDataPath, "deleted.mkv");

        var evt = new Event
        {
            Title = "Hull City vs Everton",
            Sport = "Soccer",
            HasFile = true,
            FilePath = gone,
            EventDate = DateTime.UtcNow.AddDays(-2),
        };
        db.Events.Add(evt);
        await db.SaveChangesAsync();
        db.EventFiles.Add(new EventFile
        {
            EventId = evt.Id,
            FilePath = gone,
            Exists = false,
            MissingSince = DateTime.UtcNow.AddDays(-2),
        });
        await db.SaveChangesAsync();

        var results = await CreateService(db).PerformAllChecksAsync();

        var warning = results.Should()
            .ContainSingle(r => r.Message.Contains("no longer on disk")).Subject;
        warning.Type.Should().Be(HealthCheckType.MissingFilesOnDisk,
            "the page offers the orphaned-events list and Fix all only to the empty-path notice");
    }

    // Issue #506. A merged guide outgrew the download limit and every sync
    // failed, but the failure only sat on EpgSource.LastError, which the
    // IPTV settings page shows and nothing else reads. The stale listings
    // looked normal until they ran out.

    [Fact]
    public async Task PerformAllChecksAsync_EpgSourceWithLastError_Warns()
    {
        using var db = CreateDb();
        db.EpgSources.Add(new EpgSource
        {
            Name = "Merged Guide",
            Url = "http://example.com/epg.xml",
            IsActive = true,
            LastError = "Failed to fetch EPG: The EPG guide is larger than the 512 MB download limit."
        });
        await db.SaveChangesAsync();

        var results = await CreateService(db).PerformAllChecksAsync();

        var warning = results.Should()
            .ContainSingle(r => r.Type == HealthCheckType.EpgGuideNotSynced).Subject;
        warning.Level.Should().Be(HealthCheckLevel.Warning);
        warning.Message.Should().Contain("Merged Guide");
        warning.Details.Should().Contain("512 MB download limit");
        warning.Details.Should().Contain("raise EPG download limit under IPTV > Options > Advanced > Refresh schedule and limits");
    }

    [Fact]
    public async Task PerformAllChecksAsync_EpgSourceWithDnsError_GetsNoLimitHint()
    {
        using var db = CreateDb();
        db.EpgSources.Add(new EpgSource
        {
            Name = "Merged Guide",
            Url = "http://epg.example.com/guide.xml",
            IsActive = true,
            LastError = "epg.example.com: Temporary failure in name resolution"
        });
        await db.SaveChangesAsync();

        var results = await CreateService(db).PerformAllChecksAsync();

        var warning = results.Should()
            .ContainSingle(r => r.Type == HealthCheckType.EpgGuideNotSynced).Subject;
        warning.Details.Should().Contain("Temporary failure in name resolution",
            "the failure must stay visible whatever the cause");
        warning.Details.Should().NotContain("EPG download limit",
            "a name resolution failure is not helped by raising the download limit");
        warning.Details.Should().Contain("Check the source under IPTV > Options.");
    }

    [Fact]
    public async Task PerformAllChecksAsync_StaleSourceWarns_FreshAndInactiveSourcesQuiet()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDataPath, "config.xml"),
            "<Config><SettingsUpgradeLevel>999</SettingsUpgradeLevel><EpgRefreshHours>48</EpgRefreshHours></Config>");
        using var db = CreateDb();
        db.EpgSources.AddRange(
            new EpgSource { Name = "Old Guide", Url = "http://example.com/old.xml", LastUpdated = DateTime.UtcNow.AddDays(-5) },
            new EpgSource { Name = "Fresh Guide", Url = "http://example.com/fresh.xml", LastUpdated = DateTime.UtcNow },
            new EpgSource { Name = "Off Guide", Url = "http://example.com/off.xml", IsActive = false, LastError = "Failed to fetch EPG: something" });
        await db.SaveChangesAsync();

        var results = await CreateService(db).PerformAllChecksAsync();

        var warning = results.Should()
            .ContainSingle(r => r.Type == HealthCheckType.EpgGuideNotSynced).Subject;
        warning.Level.Should().Be(HealthCheckLevel.Warning);
        warning.Message.Should().Contain("Old Guide");
        warning.Message.Should().Contain("has not synced since");
        warning.Details.Should().Contain("Check the source under IPTV > Options.");
    }

    // Issue #525. With event folders on, the file's direct parent is the
    // event folder. The league folder check must look past it to the folder
    // that holds the league, not name the event folder as the league folder.
    private const string EventFolder = "Memphis Grizzlies vs Phoenix Suns (2026-12-20) E476";

    private static async Task SeedLeagueFolderCaseAsync(
        SportarrDbContext db,
        string filePath,
        bool createSeasonFolders = true,
        bool createEventFolders = true)
    {
        db.RootFolders.Add(new RootFolder { Path = "/data/Sports" });
        var league = new League { Name = "NBA", Sport = "Basketball" };
        db.Leagues.Add(league);
        db.MediaManagementSettings.Add(new MediaManagementSettings
        {
            CreateLeagueFolders = true,
            CreateSeasonFolders = createSeasonFolders,
            CreateEventFolders = createEventFolders,
            LeagueFolderFormat = "{Series}",
            EventFolderFormat = "{Event Title} ({Year}-{Month}-{Day}) E{Episode}",
        });
        // The save sets league.Id. The event reads it after.
        await db.SaveChangesAsync();

        var evt = new Event
        {
            Title = "Memphis Grizzlies vs Phoenix Suns",
            Sport = "Basketball",
            LeagueId = league.Id,
            EventDate = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc),
            EpisodeNumber = 476,
        };
        db.Events.Add(evt);
        await db.SaveChangesAsync();
        db.EventFiles.Add(new EventFile { EventId = evt.Id, FilePath = filePath, Exists = true });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task PerformAllChecksAsync_EventFolderUnderSeasonFolder_IsNotTheLeagueFolder()
    {
        using var db = CreateDb();
        await SeedLeagueFolderCaseAsync(db, "/data/Sports/NBA/Season 2026/" + EventFolder + "/game.mkv");

        var results = await CreateService(db).PerformAllChecksAsync();

        results.Should().NotContain(r => r.Type == HealthCheckType.HealthCheckFailed,
            "the rename check must have run for the assertion below to mean anything");
        results.Should().NotContain(r => r.Type == HealthCheckType.LeagueFolderRenamed,
            "the league folder is NBA, the event folder sits below the season folder");
    }

    [Fact]
    public async Task PerformAllChecksAsync_StaleLeagueFolderUnderSeasonFolderWithEventFolder_NamesTheLeagueFolder()
    {
        using var db = CreateDb();
        // The file's parent is the event folder, so the check names the
        // folder above the season folder, not the event folder.
        await SeedLeagueFolderCaseAsync(db, "/data/Sports/Old NBA/Season 2026/" + EventFolder + "/game.mkv");

        var results = await CreateService(db).PerformAllChecksAsync();

        var warning = results.Should()
            .ContainSingle(r => r.Type == HealthCheckType.LeagueFolderRenamed).Subject;
        warning.Message.Should().Be("NBA is now named differently from its folder 'Old NBA'");
    }

    [Fact]
    public async Task PerformAllChecksAsync_StaleLeagueFolderUnderSeasonSpanWithEventFolder_NamesTheLeagueFolder()
    {
        using var db = CreateDb();
        // A season span such as "Season 2024-25" is a season folder too.
        await SeedLeagueFolderCaseAsync(db, "/data/Sports/Old NBA/Season 2024-25/" + EventFolder + "/game.mkv");

        var results = await CreateService(db).PerformAllChecksAsync();

        var warning = results.Should()
            .ContainSingle(r => r.Type == HealthCheckType.LeagueFolderRenamed).Subject;
        warning.Message.Should().Be("NBA is now named differently from its folder 'Old NBA'");
    }

    [Fact]
    public async Task PerformAllChecksAsync_LeagueFolderBelowGroupingFolder_WithoutSeasonOrEventFolders_DoesNotWarn()
    {
        using var db = CreateDb();
        // Season and event folders are off, so the file's direct parent is
        // the league folder below the grouping folder.
        await SeedLeagueFolderCaseAsync(db, "/data/Sports/Basketball/NBA/game.mkv",
            createSeasonFolders: false, createEventFolders: false);

        var results = await CreateService(db).PerformAllChecksAsync();

        results.Should().NotContain(r => r.Type == HealthCheckType.HealthCheckFailed,
            "the rename check must have run for the assertion below to mean anything");
        results.Should().NotContain(r => r.Type == HealthCheckType.LeagueFolderRenamed,
            "the file sits in the league folder NBA below the grouping folder");
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Interfaces;
using FluentAssertions;
using Moq;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Coverage for issue #116 and its follow-up: sports content ages out
/// differently than TV, and how fast differs per competition, so retention is
/// a per-league window (League.RetentionDays, 0 = keep forever). The daily
/// pass unmonitors and deletes files for events older than their league's
/// window, and installs that had opted into the retired global setting get it
/// seeded onto their leagues exactly once.
/// </summary>
public class EventRetentionServiceTests : IDisposable
{
    private readonly string _tempDataPath;
    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly ServiceProvider _provider;

    public EventRetentionServiceTests()
    {
        _tempDataPath = Path.Combine(Path.GetTempPath(), "sportarr-retention-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(_tempDataPath);

        var services = new ServiceCollection();
        services.AddDbContext<SportarrDbContext>(o => o.UseInMemoryDatabase(_dbName));
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Sportarr:DataPath"] = _tempDataPath })
            .Build());
        services.AddSingleton<ConfigService>();
        services.AddSingleton<IHttpClientFactory>(Mock.Of<IHttpClientFactory>());
        services.AddSingleton(new HttpClient());
        services.AddScoped<NotificationService>();
        services.AddScoped<IMetadataWriterService, MetadataWriterService>();

        _provider = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _provider.Dispose();
        if (Directory.Exists(_tempDataPath))
            Directory.Delete(_tempDataPath, recursive: true);
    }

    private async Task SeedAsync(Action<SportarrDbContext> configure)
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
        configure(db);
        await db.SaveChangesAsync();
    }

    private async Task<SportarrDbContext> OpenDbAsync()
    {
        var db = _provider.GetRequiredService<IServiceScopeFactory>().CreateScope().ServiceProvider.GetRequiredService<SportarrDbContext>();
        await Task.CompletedTask;
        return db;
    }

    private async Task ConfigureLegacyGlobalRetentionAsync(bool enabled, int days)
    {
        using var scope = _provider.CreateScope();
        var configService = scope.ServiceProvider.GetRequiredService<ConfigService>();
        await configService.UpdateConfigAsync(c =>
        {
            c.EnableEventRetention = enabled;
            c.EventRetentionDays = days;
        });
    }

    private static League MakeLeague(int id, int retentionDays) => new()
    {
        Id = id,
        Name = $"League {id}",
        Sport = "Basketball",
        RetentionDays = retentionDays,
    };

    private static League MakeF1League(int id, int retentionDays, string? map)
    {
        var league = new League
        {
            Id = id,
            Name = "Formula 1",
            Sport = "Motorsport",
            RetentionDays = retentionDays,
        };
        // The map is set when the property exists, so this test still runs on
        // the pre-fix league, where the map is simply absent and the
        // session-specific window is not applied.
        typeof(League).GetProperty("SessionTypeRetentionDays")?.SetValue(league, map);
        return league;
    }

    private EventRetentionService CreateService() =>
        new(_provider, Microsoft.Extensions.Logging.Abstractions.NullLogger<EventRetentionService>.Instance);

    [Fact]
    public async Task RunRetentionPassAsync_DoesNothingWhenLeagueRetentionIsOff()
    {
        await SeedAsync(db =>
        {
            db.Leagues.Add(MakeLeague(1, retentionDays: 0));
            db.Events.Add(new Event
            {
                Id = 1,
                LeagueId = 1,
                Title = "Old Game",
                Sport = "Basketball",
                Monitored = true,
                EventDate = DateTime.UtcNow.AddDays(-100),
            });
        });

        var processed = await CreateService().RunRetentionPassAsync(CancellationToken.None);

        processed.Should().Be(0);
        using var db = await OpenDbAsync();
        (await db.Events.FindAsync(1))!.Monitored.Should().BeTrue();
    }

    [Fact]
    public async Task RunRetentionPassAsync_UnmonitorsAndDeletesFileForOldEvent()
    {
        var tempFile = Path.Combine(_tempDataPath, "old-game.mkv");
        await File.WriteAllTextAsync(tempFile, "fake video data");

        await SeedAsync(db =>
        {
            db.Leagues.Add(MakeLeague(1, retentionDays: 30));
            var evt = new Event
            {
                Id = 1,
                LeagueId = 1,
                Title = "Old Game",
                Sport = "Basketball",
                Monitored = true,
                HasFile = true,
                EventDate = DateTime.UtcNow.AddDays(-100),
            };
            db.Events.Add(evt);
            db.EventFiles.Add(new EventFile
            {
                Id = 1,
                EventId = 1,
                FilePath = tempFile,
                Quality = "1080p",
            });
        });

        var processed = await CreateService().RunRetentionPassAsync(CancellationToken.None);

        processed.Should().Be(1);
        File.Exists(tempFile).Should().BeFalse(because: "the file should have been deleted (no recycle bin configured)");

        using var db = await OpenDbAsync();
        var reloaded = await db.Events.FindAsync(1);
        reloaded!.Monitored.Should().BeFalse();
        reloaded.HasFile.Should().BeFalse();
        (await db.EventFiles.CountAsync(f => f.EventId == 1)).Should().Be(0);
    }

    [Fact]
    public async Task RunRetentionPassAsync_DeletesOldFileForUnmonitoredEvent()
    {
        var tempFile = Path.Combine(_tempDataPath, "old-import.mkv");
        await File.WriteAllTextAsync(tempFile, "imported video");
        await SeedAsync(db =>
        {
            db.Leagues.Add(MakeLeague(1, retentionDays: 2));
            db.Events.Add(new Event
            {
                Id = 1, LeagueId = 1, Title = "Old Import", Sport = "Soccer",
                Monitored = false, HasFile = true, EventDate = DateTime.UtcNow.AddDays(-8)
            });
            db.EventFiles.Add(new EventFile { Id = 1, EventId = 1, FilePath = tempFile });
        });

        (await CreateService().RunRetentionPassAsync(CancellationToken.None)).Should().Be(1);

        File.Exists(tempFile).Should().BeFalse();
        using var db = await OpenDbAsync();
        (await db.EventFiles.CountAsync()).Should().Be(0);
        (await CreateService().RunRetentionPassAsync(CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task RunRetentionPassAsync_SkipsOldUnmonitoredEventWithoutFiles()
    {
        await SeedAsync(db =>
        {
            db.Leagues.Add(MakeLeague(1, retentionDays: 2));
            db.Events.Add(new Event
            {
                Id = 1, LeagueId = 1, Title = "Old Missing Event", Sport = "Soccer",
                Monitored = false, EventDate = DateTime.UtcNow.AddDays(-8)
            });
        });

        (await CreateService().RunRetentionPassAsync(CancellationToken.None)).Should().Be(0);
    }

    [Theory]
    [InlineData(0, 8)]
    [InlineData(2, 1)]
    public async Task RunRetentionPassAsync_KeepsUnmonitoredFileOutsideRetention(int retentionDays, int ageDays)
    {
        var tempFile = Path.Combine(_tempDataPath, "kept-import.mkv");
        await File.WriteAllTextAsync(tempFile, "imported video");
        await SeedAsync(db =>
        {
            db.Leagues.Add(MakeLeague(1, retentionDays));
            db.Events.Add(new Event
            {
                Id = 1, LeagueId = 1, Title = "Kept Import", Sport = "Soccer",
                Monitored = false, HasFile = true, EventDate = DateTime.UtcNow.AddDays(-ageDays)
            });
            db.EventFiles.Add(new EventFile { Id = 1, EventId = 1, FilePath = tempFile });
        });

        (await CreateService().RunRetentionPassAsync(CancellationToken.None)).Should().Be(0);
        File.Exists(tempFile).Should().BeTrue();
    }

    [Fact]
    public async Task RunRetentionPassAsync_DeletesUnmonitoredFileWithSqlite()
    {
        var tempFile = Path.Combine(_tempDataPath, "sqlite-import.mkv");
        await File.WriteAllTextAsync(tempFile, "imported video");
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContext<SportarrDbContext>(o => o.UseSqlite(connection));
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Sportarr:DataPath"] = _tempDataPath })
            .Build());
        services.AddSingleton<ConfigService>();
        services.AddSingleton<IHttpClientFactory>(Mock.Of<IHttpClientFactory>());
        services.AddSingleton(new HttpClient());
        services.AddScoped<NotificationService>();
        services.AddScoped<IMetadataWriterService, MetadataWriterService>();
        using var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SportarrDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Leagues.Add(MakeLeague(1, retentionDays: 2));
            db.Events.Add(new Event
            {
                Id = 1, LeagueId = 1, Title = "SQLite Import", Sport = "Soccer",
                Monitored = false, HasFile = true, EventDate = DateTime.UtcNow.AddDays(-8)
            });
            db.EventFiles.Add(new EventFile { Id = 1, EventId = 1, FilePath = tempFile });
            await db.SaveChangesAsync();
        }

        (await new EventRetentionService(provider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EventRetentionService>.Instance)
            .RunRetentionPassAsync(CancellationToken.None)).Should().Be(1);
        File.Exists(tempFile).Should().BeFalse();
    }

    [Fact]
    public async Task RunRetentionPassAsync_RecyclesSubtitleWhenVideoIsAlreadyMissing()
    {
        var videoPath = Path.Combine(_tempDataPath, "missing-game.mkv");
        var subtitlePath = Path.Combine(_tempDataPath, "missing-game.en.srt");
        var recycleBin = Path.Combine(_tempDataPath, "recycle");
        Directory.CreateDirectory(recycleBin);
        await File.WriteAllTextAsync(subtitlePath, "subtitle");
        using (var scope = _provider.CreateScope())
        {
            var configService = scope.ServiceProvider.GetRequiredService<ConfigService>();
            await configService.UpdateConfigAsync(config => config.RecycleBin = recycleBin);
        }
        await SeedAsync(db =>
        {
            db.Leagues.Add(MakeLeague(1, retentionDays: 30));
            db.Events.Add(new Event
            {
                Id = 1, LeagueId = 1, Title = "Missing Game", Sport = "Basketball",
                Monitored = true, HasFile = true, EventDate = DateTime.UtcNow.AddDays(-100)
            });
            db.EventFiles.Add(new EventFile
            {
                Id = 1, EventId = 1, FilePath = videoPath, Quality = "1080p"
            });
        });

        (await CreateService().RunRetentionPassAsync(CancellationToken.None)).Should().Be(1);

        File.Exists(subtitlePath).Should().BeFalse();
        var recycledSubtitle = Directory.GetFiles(recycleBin, "*_missing-game.en.srt")
            .Should().ContainSingle().Subject;
        File.ReadAllText(recycledSubtitle).Should().Be("subtitle");
    }

    [Fact]
    public async Task RunRetentionPassAsync_ReopensMissingPartWhenAnotherFileCannotBeDeleted()
    {
        var mainCardPath = Path.Combine(_tempDataPath, "main-card.mkv");
        var protectedFolder = Path.Combine(_tempDataPath, "protected");
        var prelimsPath = OperatingSystem.IsLinux()
            ? "/proc/self/status"
            : Path.Combine(protectedFolder, "prelims.mkv");
        await File.WriteAllTextAsync(mainCardPath, "main card");
        if (!OperatingSystem.IsLinux())
        {
            Directory.CreateDirectory(protectedFolder);
            await File.WriteAllTextAsync(prelimsPath, "prelims");
        }

        FileStream? lockedFile = null;
        try
        {
            if (OperatingSystem.IsWindows())
                lockedFile = new FileStream(prelimsPath, FileMode.Open, FileAccess.Read, FileShare.None);
            else if (!OperatingSystem.IsLinux())
                File.SetUnixFileMode(protectedFolder, UnixFileMode.UserRead | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

            await SeedAsync(db =>
            {
                db.Leagues.Add(new League
                {
                    Id = 1, Name = "UFC", Sport = "Fighting", RetentionDays = 30,
                    MonitoredParts = "Main Card,Prelims"
                });
                db.Events.Add(new Event
                {
                    Id = 1, LeagueId = 1, Title = "UFC 9999", Sport = "Fighting",
                    Monitored = true, HasFile = true, FilePath = mainCardPath,
                    FileSize = 9, Quality = "1080p", EventDate = DateTime.UtcNow.AddDays(-100)
                });
                db.EventFiles.AddRange(
                    new EventFile { Id = 1, EventId = 1, FilePath = mainCardPath,
                        PartName = "Main Card", PartNumber = 3, Exists = true },
                    new EventFile { Id = 2, EventId = 1, FilePath = prelimsPath,
                        PartName = "Prelims", PartNumber = 2, Exists = true });
            });

            var processed = await CreateService().RunRetentionPassAsync(CancellationToken.None);

            processed.Should().Be(1);
            File.Exists(mainCardPath).Should().BeFalse();
            File.Exists(prelimsPath).Should().BeTrue();
            using var db = await OpenDbAsync();
            var evt = (await db.Events.FindAsync(1))!;
            evt.Monitored.Should().BeFalse();
            evt.HasFile.Should().BeFalse();
            evt.FilePath.Should().Be(prelimsPath);
            (await db.EventFiles.Where(f => f.EventId == 1).ToListAsync())
                .Should().ContainSingle().Which.PartName.Should().Be("Prelims");

            var retryPath = Path.Combine(_tempDataPath, "prelims-retry.mkv");
            await File.WriteAllTextAsync(retryPath, "prelims");
            var remaining = await db.EventFiles.SingleAsync(f => f.EventId == 1);
            remaining.FilePath = retryPath;
            await db.SaveChangesAsync();

            (await CreateService().RunRetentionPassAsync(CancellationToken.None)).Should().Be(1);
            File.Exists(retryPath).Should().BeFalse();
            (await db.EventFiles.CountAsync(f => f.EventId == 1)).Should().Be(0);
        }
        finally
        {
            lockedFile?.Dispose();
            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
                File.SetUnixFileMode(protectedFolder, UnixFileMode.UserRead | UnixFileMode.UserWrite
                    | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task RunRetentionPassAsync_LeavesRecentEventsAlone()
    {
        await SeedAsync(db =>
        {
            db.Leagues.Add(MakeLeague(1, retentionDays: 30));
            db.Events.Add(new Event
            {
                Id = 1,
                LeagueId = 1,
                Title = "Recent Game",
                Sport = "Basketball",
                Monitored = true,
                EventDate = DateTime.UtcNow.AddDays(-5), // well inside the 30-day window
            });
        });

        var processed = await CreateService().RunRetentionPassAsync(CancellationToken.None);

        processed.Should().Be(0);
        using var db = await OpenDbAsync();
        (await db.Events.FindAsync(1))!.Monitored.Should().BeTrue();
    }

    [Fact]
    public async Task RunRetentionPassAsync_UnmonitorsFilelessOldEventWithoutErroring()
    {
        // An old event with no file (never found) should still stop being
        // searched for once past retention, even though there's nothing to delete.
        await SeedAsync(db =>
        {
            db.Leagues.Add(MakeLeague(1, retentionDays: 30));
            db.Events.Add(new Event
            {
                Id = 1,
                LeagueId = 1,
                Title = "Never Found",
                Sport = "Basketball",
                Monitored = true,
                HasFile = false,
                EventDate = DateTime.UtcNow.AddDays(-100),
            });
        });

        var processed = await CreateService().RunRetentionPassAsync(CancellationToken.None);

        processed.Should().Be(1);
        using var db = await OpenDbAsync();
        (await db.Events.FindAsync(1))!.Monitored.Should().BeFalse();
    }

    [Fact]
    public async Task RunRetentionPassAsync_RespectsPerLeagueWindows()
    {
        // Same-age events in two leagues: the 30-day league's event expires,
        // the retention-off league's event is untouched, and a third league
        // with a longer window than the event's age keeps its event too.
        await SeedAsync(db =>
        {
            db.Leagues.Add(MakeLeague(1, retentionDays: 30));
            db.Leagues.Add(MakeLeague(2, retentionDays: 0));
            db.Leagues.Add(MakeLeague(3, retentionDays: 365));
            db.Events.Add(new Event { Id = 1, LeagueId = 1, Title = "Expired", Sport = "Basketball", Monitored = true, EventDate = DateTime.UtcNow.AddDays(-100) });
            db.Events.Add(new Event { Id = 2, LeagueId = 2, Title = "Keep Forever", Sport = "Basketball", Monitored = true, EventDate = DateTime.UtcNow.AddDays(-100) });
            db.Events.Add(new Event { Id = 3, LeagueId = 3, Title = "Long Window", Sport = "Basketball", Monitored = true, EventDate = DateTime.UtcNow.AddDays(-100) });
        });

        var processed = await CreateService().RunRetentionPassAsync(CancellationToken.None);

        processed.Should().Be(1);
        using var db = await OpenDbAsync();
        (await db.Events.FindAsync(1))!.Monitored.Should().BeFalse();
        (await db.Events.FindAsync(2))!.Monitored.Should().BeTrue();
        (await db.Events.FindAsync(3))!.Monitored.Should().BeTrue();
    }

    [Fact]
    public async Task RunRetentionPassAsync_SeedsRetiredGlobalSettingOntoLeaguesOnce()
    {
        // An install that had opted into the old global retention keeps its
        // behavior: the global window lands on every league without its own,
        // leagues that already chose a window keep it, and the global flag is
        // cleared so later per-league edits are never overwritten.
        await ConfigureLegacyGlobalRetentionAsync(enabled: true, days: 45);
        await SeedAsync(db =>
        {
            db.Leagues.Add(MakeLeague(1, retentionDays: 0));
            db.Leagues.Add(MakeLeague(2, retentionDays: 7));
        });

        await CreateService().RunRetentionPassAsync(CancellationToken.None);

        using var db = await OpenDbAsync();
        (await db.Leagues.FindAsync(1))!.RetentionDays.Should().Be(45);
        (await db.Leagues.FindAsync(2))!.RetentionDays.Should().Be(7);

        using var scope = _provider.CreateScope();
        var config = await scope.ServiceProvider.GetRequiredService<ConfigService>().GetConfigAsync();
        config.EnableEventRetention.Should().BeFalse(because: "the seed must run exactly once");
    }

    [Fact]
    public async Task PerTypeWindowExpiresQualifyingButKeepsRace()
    {
        var qualifyingFile = Path.Combine(_tempDataPath, "qualifying.mkv");
        var raceFile = Path.Combine(_tempDataPath, "race.mkv");
        await File.WriteAllTextAsync(qualifyingFile, "qualifying");
        await File.WriteAllTextAsync(raceFile, "race");

        await SeedAsync(db =>
        {
            db.Leagues.Add(MakeF1League(1, retentionDays: 30, map: "{\"Qualifying\":14}"));
            db.Events.Add(new Event
            {
                Id = 1, LeagueId = 1, Title = "Monaco Grand Prix - Qualifying", Sport = "Motorsport",
                Monitored = true, HasFile = true, EventDate = DateTime.UtcNow.AddDays(-20)
            });
            db.Events.Add(new Event
            {
                Id = 2, LeagueId = 1, Title = "Monaco Grand Prix - Race", Sport = "Motorsport",
                Monitored = true, HasFile = true, EventDate = DateTime.UtcNow.AddDays(-20)
            });
            db.EventFiles.Add(new EventFile { Id = 1, EventId = 1, FilePath = qualifyingFile });
            db.EventFiles.Add(new EventFile { Id = 2, EventId = 2, FilePath = raceFile });
        });

        var processed = await CreateService().RunRetentionPassAsync(CancellationToken.None);

        processed.Should().Be(1);
        File.Exists(qualifyingFile).Should().BeFalse(because: "20 days is past the mapped 14-day Qualifying window");
        File.Exists(raceFile).Should().BeTrue(because: "Race has no mapped window and the league window is 30 days");
        using var db = await OpenDbAsync();
        (await db.Events.FindAsync(1))!.Monitored.Should().BeFalse();
        (await db.Events.FindAsync(2))!.Monitored.Should().BeTrue();
    }

    [Fact]
    public async Task PerTypeZeroKeepsForever()
    {
        await SeedAsync(db =>
        {
            db.Leagues.Add(MakeF1League(1, retentionDays: 30, map: "{\"Race\":0}"));
            db.Events.Add(new Event
            {
                Id = 1, LeagueId = 1, Title = "Monaco Grand Prix - Race", Sport = "Motorsport",
                Monitored = true, EventDate = DateTime.UtcNow.AddDays(-90)
            });
        });

        var processed = await CreateService().RunRetentionPassAsync(CancellationToken.None);

        processed.Should().Be(0);
        using var db = await OpenDbAsync();
        (await db.Events.FindAsync(1))!.Monitored.Should().BeTrue(because: "a mapped 0 keeps the type forever");
    }

    [Fact]
    public async Task PerTypeOverrideAppliesWhenLeagueRetentionIsOff()
    {
        await SeedAsync(db =>
        {
            db.Leagues.Add(MakeF1League(1, retentionDays: 0, map: "{\"Practice 1\":14}"));
            db.Events.Add(new Event
            {
                Id = 1, LeagueId = 1, Title = "Monaco Grand Prix - Practice 1", Sport = "Motorsport",
                Monitored = true, EventDate = DateTime.UtcNow.AddDays(-20)
            });
            db.Events.Add(new Event
            {
                Id = 2, LeagueId = 1, Title = "Monaco Grand Prix - Race", Sport = "Motorsport",
                Monitored = true, EventDate = DateTime.UtcNow.AddDays(-200)
            });
        });

        var processed = await CreateService().RunRetentionPassAsync(CancellationToken.None);

        processed.Should().Be(1);
        using var db = await OpenDbAsync();
        (await db.Events.FindAsync(1))!.Monitored.Should().BeFalse(because: "the mapped 14-day Practice 1 window applies even with the league retention at 0");
        (await db.Events.FindAsync(2))!.Monitored.Should().BeTrue(because: "Race has no mapped window and the league retention is 0");
    }

    [Fact]
    public async Task PerTypeExpiredEventWithoutFilesIsStillUnmonitored()
    {
        await SeedAsync(db =>
        {
            db.Leagues.Add(MakeF1League(1, retentionDays: 0, map: "{\"Qualifying\":14}"));
            db.Events.Add(new Event
            {
                Id = 1, LeagueId = 1, Title = "Monaco Grand Prix - Qualifying", Sport = "Motorsport",
                Monitored = true, ManuallyMonitored = true,
                EventDate = DateTime.UtcNow.AddDays(-20)
            });
        });

        var processed = await CreateService().RunRetentionPassAsync(CancellationToken.None);

        processed.Should().Be(1);
        using var db = await OpenDbAsync();
        var evt = (await db.Events.FindAsync(1))!;
        evt.Monitored.Should().BeFalse();
        evt.ManuallyMonitored.Should().BeFalse(because: "the retention pass releases the manual monitoring claim");
    }

    [Fact]
    public async Task NoMapKeepsLeagueBehaviour()
    {
        await SeedAsync(db =>
        {
            db.Leagues.Add(MakeF1League(1, retentionDays: 30, map: null));
            db.Events.Add(new Event
            {
                Id = 1, LeagueId = 1, Title = "Monaco Grand Prix - Race", Sport = "Motorsport",
                Monitored = true, EventDate = DateTime.UtcNow.AddDays(-20)
            });
            db.Events.Add(new Event
            {
                Id = 2, LeagueId = 1, Title = "Monaco Grand Prix - Race", Sport = "Motorsport",
                Monitored = true, EventDate = DateTime.UtcNow.AddDays(-40)
            });
        });

        var processed = await CreateService().RunRetentionPassAsync(CancellationToken.None);

        processed.Should().Be(1);
        using var db = await OpenDbAsync();
        (await db.Events.FindAsync(1))!.Monitored.Should().BeTrue();
        (await db.Events.FindAsync(2))!.Monitored.Should().BeFalse();
    }
}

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

/// <summary>
/// A root folder that is gone when the watcher starts, or that goes away
/// while it is watched, gets a working watcher again once it is back. The
/// watcher stayed off until a restart, so a delete in that time was missed.
/// </summary>
public sealed class FileWatcherRefreshTests : IAsyncDisposable
{
    private static readonly DateTime Start = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sportarr-watch-root-" + Guid.NewGuid());
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly CapturingLogger _logger = new();
    private ServiceProvider? _services;
    private FileWatcherService? _watcher;
    private DateTime _now = Start;

    [Fact]
    public async Task ARootFolderThatIsBackAfterTheStart_IsWatched_AndRetriedSoon()
    {
        var watcher = await StartAsync(rootExists: false);
        watcher.UnwatchedFolders.Should().Be(1);
        watcher.NextRefreshDelay.Should().Be(TimeSpan.FromMinutes(1));

        Directory.CreateDirectory(_root);
        await RefreshAsync(watcher);

        ActiveWatchers(watcher).Should().ContainSingle(w => w.Path == _root);
        watcher.UnwatchedFolders.Should().Be(0);
        watcher.NextRefreshDelay.Should().Be(TimeSpan.FromMinutes(30));
    }

    [Fact]
    public async Task AWatcherThatAnErrorStopped_IsStartedAgain()
    {
        var watcher = await StartAsync(rootExists: true, withFile: true);
        // The error handler leaves a watcher off when its folder is gone.
        Watchers(watcher).Single().EnableRaisingEvents = false;

        await RefreshAsync(watcher);

        ActiveWatchers(watcher).Should().ContainSingle(w => w.Path == _root);
    }

    [Fact]
    public async Task AWatcherWhoseFolderIsGone_IsDropped_UntilTheFolderIsBack()
    {
        var watcher = await StartAsync(rootExists: true);
        Directory.Delete(_root);

        await RefreshAsync(watcher);

        ActiveWatchers(watcher).Should().BeEmpty();
        watcher.UnwatchedFolders.Should().Be(1);
    }

    [Fact]
    public async Task AWatcherError_CountsTheFolderAsUnwatched_AtOnce()
    {
        var watcher = await StartAsync(rootExists: true);
        var fileWatcher = Watchers(watcher).Single();
        Directory.Delete(_root);

        RaiseError(watcher, fileWatcher);

        watcher.UnwatchedFolders.Should().Be(1);
        watcher.NextRefreshDelay.Should().Be(TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task AWatcherError_WakesTheRefreshLoop_BeforeItsDelayEnds()
    {
        var watcher = await StartAsync(rootExists: true, withFile: true);
        var wait = watcher.WaitForNextRefreshAsync(TimeSpan.FromMinutes(30), CancellationToken.None);
        Directory.Delete(_root, recursive: true);

        RaiseError(watcher, Watchers(watcher).Single());

        (await wait.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue("the error wakes the loop at once");
    }

    [Fact]
    public async Task ARootFolderThatStaysGone_BacksOffItsRetries()
    {
        var watcher = await StartAsync(rootExists: false);
        var delays = new List<TimeSpan> { watcher.NextRefreshDelay };
        for (var i = 0; i < 4; i++)
        {
            await RefreshAsync(watcher);
            delays.Add(watcher.NextRefreshDelay);
        }

        delays.Should().Equal(new[] { 1, 5, 15, 30, 30 }.Select(m => TimeSpan.FromMinutes(m)));

        Directory.CreateDirectory(_root);
        await RefreshAsync(watcher);
        watcher.NextRefreshDelay.Should().Be(TimeSpan.FromMinutes(30));
        Directory.Delete(_root);
        await RefreshAsync(watcher);
        watcher.NextRefreshDelay.Should().Be(TimeSpan.FromMinutes(1), "a new loss starts the retries over");
    }

    [Fact]
    public async Task AMissingWatchFolder_LogsOneWarning_UntilItIsBack()
    {
        var watchFolder = Path.Combine(Path.GetTempPath(), "sportarr-watch-drop-" + Guid.NewGuid());
        var watcher = await StartAsync(rootExists: true, withFile: true, watchFolders: new[] { watchFolder });

        for (var i = 0; i < 3; i++)
            await RefreshAsync(watcher);

        _logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("Watch folder not accessible"))
            .Should().Be(1);
    }

    [Fact]
    public async Task ARootFolderThatEmptiedAndFilledAgain_GetsANewWatcher()
    {
        // A share that unmounts leaves the empty mount point, and the share
        // covers it again when it mounts.
        var watcher = await StartAsync(rootExists: true, withFile: true);
        var first = Watchers(watcher).Single();
        File.Delete(Path.Combine(_root, "other.mkv"));
        await RefreshAsync(watcher);
        Watchers(watcher).Single().Should().BeSameAs(first, "an empty root folder keeps its watcher");

        File.WriteAllText(Path.Combine(_root, "league.txt"), "mounted");
        await RefreshAsync(watcher);

        ActiveWatchers(watcher).Should().ContainSingle().Which.Should().NotBeSameAs(first);
    }

    [Fact]
    public async Task AWatchFolderThatGetsItsFirstDownload_KeepsItsWatcher()
    {
        var watchFolder = Path.Combine(Path.GetTempPath(), "sportarr-watch-drop-" + Guid.NewGuid());
        Directory.CreateDirectory(watchFolder);
        try
        {
            var watcher = await StartAsync(rootExists: true, withFile: true, watchFolders: new[] { watchFolder });
            var first = Watchers(watcher).Single(w => w.Path == watchFolder);
            File.WriteAllText(Path.Combine(watchFolder, "download.txt"), "partial");

            await RefreshAsync(watcher);

            Watchers(watcher).Single(w => w.Path == watchFolder).Should().BeSameAs(first);
        }
        finally
        {
            Directory.Delete(watchFolder, recursive: true);
        }
    }

    [Fact]
    public async Task ARefresh_LeavesAWatcherAlone_WhileAnErrorRestartsIt()
    {
        var watcher = await StartAsync(rootExists: true, withFile: true);
        var original = Watchers(watcher).Single();
        // The refresh reads the watcher as off, so it would replace it.
        original.EnableRaisingEvents = false;
        using var inRestart = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        Task? handler = null;
        watcher.DuringRestart = () =>
        {
            inRestart.Set();
            go.Wait(TimeSpan.FromSeconds(10));
        };
        // The error lands after the refresh read the watchers.
        watcher.AfterRefreshSnapshot = () =>
        {
            handler = Task.Run(() => RaiseError(watcher, original));
            inRestart.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        };

        await RefreshAsync(watcher);
        go.Set();
        await handler!;

        var current = Watchers(watcher).Should().ContainSingle().Subject;
        current.Should().BeSameAs(original, "the error handler owns a watcher while it restarts");
        current.EnableRaisingEvents.Should().BeTrue();
    }

    [Fact]
    public async Task AnErrorFromAWatcherThatARefreshReplaced_IsIgnored()
    {
        // An empty root, so the delete raises no file event of its own.
        var watcher = await StartAsync(rootExists: true);
        var old = Watchers(watcher).Single();
        Directory.Delete(_root);
        await RefreshAsync(watcher);

        RaiseError(watcher, old);

        _logger.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
        watcher.UnwatchedFolders.Should().Be(1);
    }

    [Fact]
    public async Task TheWatchFolderSweep_RunsOnElapsedTime_WhileARootFolderIsRetried()
    {
        var watcher = await StartAsync(rootExists: false);
        watcher.UnwatchedFolders.Should().Be(1, "a root folder that is gone keeps the minute retry going");

        watcher.TakeSweepTurn(Start.AddMinutes(1)).Should().BeFalse();
        watcher.TakeSweepTurn(Start.AddHours(2)).Should().BeTrue();
        watcher.TakeSweepTurn(Start.AddHours(2).AddMinutes(1)).Should().BeFalse();
    }

    [Fact]
    public async Task AFolderThatCannotGetAWatcher_LogsOnce_AndBacksOff()
    {
        var attempts = 0;
        var fail = true;
        var watcher = await StartAsync(rootExists: true, configure: w => w.WatcherFactory = path =>
        {
            attempts++;
            return fail ? throw new UnauthorizedAccessException("denied") : new FileSystemWatcher(path);
        });
        attempts.Should().Be(1);

        _now = Start.AddMinutes(1);
        await RefreshAsync(watcher);
        attempts.Should().Be(1, "the next try waits 5 minutes");

        _now = Start.AddMinutes(6);
        await RefreshAsync(watcher);
        attempts.Should().Be(2);

        fail = false;
        _now = Start.AddMinutes(22);
        await RefreshAsync(watcher);

        attempts.Should().Be(3);
        ActiveWatchers(watcher).Should().ContainSingle(w => w.Path == _root);
        _logger.Entries.Count(e => e.Level == LogLevel.Error).Should().Be(1);
        FileWatcherService.CreateRetryDelay(1).Should().Be(TimeSpan.FromMinutes(5));
        FileWatcherService.CreateRetryDelay(2).Should().Be(TimeSpan.FromMinutes(15));
        FileWatcherService.CreateRetryDelay(5).Should().Be(TimeSpan.FromMinutes(30));
    }

    [Fact]
    public async Task AWatcherMadeOnAnEmptyRootFolder_IsMadeAgain_OnceTheRootHasFiles()
    {
        // A share mounted over an empty mount point hides the folder that the
        // old watcher sees.
        var watcher = await StartAsync(rootExists: true);
        var first = Watchers(watcher).Single();
        File.WriteAllText(Path.Combine(_root, "league.txt"), "mounted");

        await RefreshAsync(watcher);

        var second = ActiveWatchers(watcher).Should().ContainSingle().Subject;
        second.Should().NotBeSameAs(first);
    }

    private async Task<FileWatcherService> StartAsync(bool rootExists, bool withFile = false,
        Action<FileWatcherService>? configure = null, string[]? watchFolders = null)
    {
        if (rootExists) Directory.CreateDirectory(_root);
        if (withFile) File.WriteAllText(Path.Combine(_root, "other.mkv"), "video");
        await _connection.OpenAsync();
        var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>().UseSqlite(_connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.RootFolders.Add(new RootFolder { Path = _root });
        await db.SaveChangesAsync();
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Sportarr:DataPath"] = Path.Combine(Path.GetTempPath(), "sportarr-watch-config-" + Guid.NewGuid()),
        }).Build();
        var config = new ConfigService(settings, NullLogger<ConfigService>.Instance);
        if (watchFolders != null)
            await config.UpdateConfigAsync(c => c.WatchFolders = watchFolders.ToList());
        _services = new ServiceCollection().AddSingleton(db)
            .AddSingleton(config)
            .AddLogging()
            .BuildServiceProvider();
        _watcher = new FileWatcherService(_services, _logger) { Clock = () => _now };
        configure?.Invoke(_watcher);
        await Invoke(_watcher, "SetupWatchersAsync", CancellationToken.None);
        return _watcher;
    }

    private static void RaiseError(FileWatcherService watcher, FileSystemWatcher fileWatcher) =>
        typeof(FileWatcherService).GetMethod("OnWatcherError", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(watcher, new object[] { fileWatcher, new ErrorEventArgs(new IOException("gone")) });

    private static Task RefreshAsync(FileWatcherService watcher) =>
        Invoke(watcher, "RefreshWatchersAsync", CancellationToken.None, false);

    private static async Task Invoke(FileWatcherService watcher, string name, params object[] args)
    {
        var method = typeof(FileWatcherService).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(watcher, args)!;
    }

    private static List<FileSystemWatcher> Watchers(FileWatcherService watcher) =>
        (List<FileSystemWatcher>)typeof(FileWatcherService)
            .GetField("_watchers", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(watcher)!;

    private static List<FileSystemWatcher> ActiveWatchers(FileWatcherService watcher) =>
        Watchers(watcher).Where(w => w.EnableRaisingEvents).ToList();

    public async ValueTask DisposeAsync()
    {
        // Stop the watchers that the test started.
        if (_watcher != null) await _watcher.StopAsync(CancellationToken.None);
        if (_services != null) await _services.DisposeAsync();
        await _connection.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class CapturingLogger : ILogger<FileWatcherService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}

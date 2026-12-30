using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Configuration;
using Moq;
using Sportarr.Api.Services.Interfaces;
using System.Data.Common;
using System.Net;
using System.Text;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Covers EpgService.DeleteSourceAsync's cleanup of stale IptvChannel.TvgId references.
/// Regression guard for "removing and re-adding an EPG source leaves channels stuck
/// showing Mapped, and auto-map refuses to touch them since it only maps channels with
/// a null TvgId" (issue #80).
///
/// Uses a real SQLite ":memory:" connection rather than EF's InMemory provider: the fix
/// relies on ExecuteUpdateAsync/ExecuteDeleteAsync (kept as real bulk operations here
/// since EpgPrograms/EpgChannels can run into the thousands of rows for a busy EPG feed),
/// which the InMemory provider doesn't support at all.
/// </summary>
public class EpgServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;

    public EpgServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
    }

    public void Dispose() => _connection.Dispose();

    private static EpgService CreateService(
        SportarrDbContext db,
        INotificationService? notificationService = null,
        string? xml = null,
        HttpMessageHandler? handler = null)
    {
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(
            handler != null ? new HttpClient(handler)
            : xml != null ? new HttpClient(new XmlBodyHandler(xml))
            : new HttpClient());
        var xmltvParser = new XmltvParserService(
            NullLogger<XmltvParserService>.Instance,
            httpClientFactory.Object,
            new ConfigService(new ConfigurationBuilder().Build(), NullLogger<ConfigService>.Instance));
        notificationService ??= Mock.Of<INotificationService>();

        // A queued re-sync resolves EpgService from a fresh scope. Hand
        // back the instance under test, so the background sync runs
        // against the same database and the same guide.
        EpgService service = null!;
        var scopeFactory = new SelfScopeFactory(() => service);
        service = new EpgService(NullLogger<EpgService>.Instance, db, xmltvParser, notificationService, scopeFactory);
        return service;
    }

    // Serves one existing instance from every scope, standing in for the
    // container: the test database outlives the request that queued the
    // sync, so no second context is needed.
    private sealed class SelfScopeFactory(Func<EpgService> getService) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new SelfScope(getService());
    }

    private sealed class SelfScope(EpgService service) : IServiceScope
    {
        private ServiceProvider? _provider;

        public IServiceProvider ServiceProvider =>
            _provider ??= new ServiceCollection().AddSingleton(service).BuildServiceProvider();

        public void Dispose() => _provider?.Dispose();
    }

    private sealed class XmlBodyHandler(string xml) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(xml, Encoding.UTF8, "application/xml")
            });
        }
    }

    // A guide handler that also counts downloads, so a test can tell "not
    // queued" from "queued and the download failed".
    private sealed class RecordingHandler(string xml) : HttpMessageHandler
    {
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(xml, Encoding.UTF8, "application/xml")
            });
        }
    }

    // A counting handler that holds the first armed download open, so a
    // test can queue work while the source's sync is mid-flight. Later
    // downloads run straight through.
    private sealed class PausingGuideHandler(string xml) : HttpMessageHandler
    {
        public int Requests;

        private readonly SemaphoreSlim _resume = new(0, 1);
        private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _pausedOnce;
        private volatile bool _pausing;

        public Task Paused => _paused.Task;

        public void Arm() => _pausing = true;

        public void Resume() => _resume.Release();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            if (_pausing && Interlocked.CompareExchange(ref _pausedOnce, 1, 0) == 0)
            {
                _paused.TrySetResult();
                await _resume.WaitAsync(cancellationToken);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(xml, Encoding.UTF8, "application/xml")
            };
        }
    }

    // Counts the DELETE statements a test runs, so a batched cleanup can be
    // shown to delete in several small statements instead of one large one.
    private sealed class DeleteCountingInterceptor : DbCommandInterceptor
    {
        public int DeleteCount;

        private void Count(DbCommand command)
        {
            if (command.CommandText.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref DeleteCount);
            }
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Count(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Count(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Count(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count(command);
            return ValueTask.FromResult(result);
        }
    }

    private SportarrDbContext CreateDb(DbCommandInterceptor? interceptor = null)
    {
        var optionsBuilder = new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(_connection);
        if (interceptor != null)
        {
            optionsBuilder.AddInterceptors(interceptor);
        }
        var db = new SportarrDbContext(optionsBuilder.Options);
        db.Database.EnsureCreated();
        return db;
    }

    [Fact]
    public async Task DeleteSourceAsync_ClearsStaleTvgIdOnMappedChannels()
    {
        await using var db = CreateDb();

        var source = new EpgSource { Name = "Test EPG", Url = "http://example.com/epg.xml" };
        db.EpgSources.Add(source);
        await db.SaveChangesAsync();

        var epgChannel = new EpgChannel { EpgSourceId = source.Id, ChannelId = "espn.us", DisplayName = "ESPN" };
        db.EpgChannels.Add(epgChannel);

        var iptvSource = new IptvSource { Name = "Test M3U", Url = "http://example.com/playlist.m3u" };
        db.IptvSources.Add(iptvSource);
        await db.SaveChangesAsync();

        var mappedChannel = new IptvChannel { SourceId = iptvSource.Id, Name = "ESPN HD", StreamUrl = "http://x/1", TvgId = "espn.us" };
        var unrelatedChannel = new IptvChannel { SourceId = iptvSource.Id, Name = "Fox Sports", StreamUrl = "http://x/2", TvgId = "fox.us" };
        db.IptvChannels.AddRange(mappedChannel, unrelatedChannel);
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DeleteSourceAsync(source.Id);

        result.Should().BeTrue();

        // Fresh context for verification: ExecuteUpdateAsync writes straight to the
        // database and bypasses db's change tracker, so re-querying on the SAME
        // context would return the stale tracked copy of mappedChannel via identity
        // resolution rather than what's actually in the database now. A real request
        // would use a fresh scoped DbContext to read this back anyway.
        await using var verifyDb = CreateDb();

        var reloadedMapped = await verifyDb.IptvChannels.FirstAsync(c => c.Id == mappedChannel.Id);
        reloadedMapped.TvgId.Should().BeNull(
            because: "the EPG channel it pointed at no longer exists once its source is deleted, " +
                     "so the stale id must be cleared or the channel can never be auto-mapped again");

        var reloadedUnrelated = await verifyDb.IptvChannels.FirstAsync(c => c.Id == unrelatedChannel.Id);
        reloadedUnrelated.TvgId.Should().Be("fox.us", because: "channels mapped to a different source's EPG must be left alone");
    }

    [Fact]
    public async Task DeleteSourceAsync_RemovesOrphanedEpgChannels()
    {
        await using var db = CreateDb();

        var source = new EpgSource { Name = "Test EPG", Url = "http://example.com/epg.xml" };
        db.EpgSources.Add(source);
        await db.SaveChangesAsync();

        db.EpgChannels.Add(new EpgChannel { EpgSourceId = source.Id, ChannelId = "espn.us", DisplayName = "ESPN" });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.DeleteSourceAsync(source.Id);

        (await db.EpgChannels.AnyAsync(c => c.EpgSourceId == source.Id)).Should().BeFalse(
            because: "leftover EpgChannel rows for a deleted source would otherwise sit in the database forever");
    }

    [Fact]
    public async Task DeleteSourceAsync_UnknownId_ReturnsFalse()
    {
        await using var db = CreateDb();
        var service = CreateService(db);

        (await service.DeleteSourceAsync(999)).Should().BeFalse();
    }

    [Fact]
    public async Task SyncSourceAsync_NotifiesOnceWithFinalCountsAfterAutoMapping()
    {
        await using var db = CreateDb();
        var source = new EpgSource { Name = "Sports Guide", Url = "http://example.com/epg.xml" };
        var iptvSource = new IptvSource { Name = "Sports Streams", Url = "http://example.com/playlist.m3u" };
        db.AddRange(source, iptvSource);
        await db.SaveChangesAsync();
        db.IptvChannels.Add(new IptvChannel
        {
            SourceId = iptvSource.Id,
            Name = "ESPN HD",
            StreamUrl = "http://example.com/espn"
        });
        await db.SaveChangesAsync();

        NotificationEventData? sentData = null;
        var notifications = new Mock<INotificationService>();
        notifications
            .Setup(n => n.SendNotificationAsync(
                NotificationTrigger.OnEpgSyncCompleted,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<NotificationEventData>(),
                null))
            .Callback<NotificationTrigger, string, string, NotificationEventData?, List<int>?>(
                (_, _, _, data, _) => sentData = data)
            .ReturnsAsync(true);

        const string xml = "<tv>" +
            "<channel id=\"espn.us\"><display-name>ESPN</display-name></channel>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"espn.us\"><title>Live Sports</title></programme>" +
            "</tv>";
        var service = CreateService(db, notifications.Object, xml);

        var result = await service.SyncSourceAsync(source.Id);

        result.Success.Should().BeTrue(result.Error);
        result.ChannelCount.Should().Be(1);
        result.ProgramCount.Should().Be(1);
        result.MappedChannelCount.Should().Be(1);
        sentData.Should().NotBeNull();
        sentData!.EpgSourceId.Should().Be(source.Id);
        sentData.EpgSourceName.Should().Be("Sports Guide");
        sentData.ChannelCount.Should().Be(1);
        sentData.ProgramCount.Should().Be(1);
        sentData.AutoMappedChannelCount.Should().Be(1);
        sentData.CompletedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(5));
        (await db.IptvChannels.SingleAsync()).TvgId.Should().Be("espn.us");
        notifications.Verify(n => n.SendNotificationAsync(
            NotificationTrigger.OnEpgSyncCompleted,
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<NotificationEventData>(),
            null), Times.Once);
    }

    [Fact]
    public async Task SyncSourceAsync_StaysSuccessfulWhenCompletionNotificationFails()
    {
        await using var db = CreateDb();
        var source = new EpgSource { Name = "Sports Guide", Url = "http://example.com/epg.xml" };
        db.EpgSources.Add(source);
        await db.SaveChangesAsync();

        var notifications = new Mock<INotificationService>();
        notifications
            .Setup(n => n.SendNotificationAsync(
                NotificationTrigger.OnEpgSyncCompleted,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<NotificationEventData>(),
                null))
            .ThrowsAsync(new InvalidOperationException("notification unavailable"));

        const string xml = "<tv><channel id=\"espn.us\"><display-name>ESPN</display-name></channel></tv>";
        var service = CreateService(db, notifications.Object, xml);

        var result = await service.SyncSourceAsync(source.Id);

        result.Success.Should().BeTrue(result.Error);
        result.ChannelCount.Should().Be(1);
        notifications.VerifyAll();
    }

    [Fact]
    public async Task SyncSourceAsync_DoesNotNotifyWhenParsingFails()
    {
        await using var db = CreateDb();
        var source = new EpgSource { Name = "Broken Guide", Url = "http://example.com/epg.xml" };
        db.EpgSources.Add(source);
        await db.SaveChangesAsync();

        var notifications = new Mock<INotificationService>();
        var service = CreateService(db, notifications.Object, "<guide />");

        var result = await service.SyncSourceAsync(source.Id);

        result.Success.Should().BeFalse();
        notifications.Verify(n => n.SendNotificationAsync(
            NotificationTrigger.OnEpgSyncCompleted,
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<NotificationEventData>(),
            null), Times.Never);
    }

    // Issue #506. A provider replaced its per-account guide with one merged
    // guide for all customers: 12,400 channels, 650,000 programmes, over the
    // download limit. The playlist uses about 120 distinct guide ids, so the
    // sync must keep the programmes of the channels the playlist reads and
    // drop the rest, however large the file grows.

    [Fact]
    public async Task SyncSourceAsync_KeepsOnlyProgrammesThePlaylistUses()
    {
        await using var db = CreateDb();
        var source = new EpgSource { Name = "Merged Guide", Url = "http://example.com/epg.xml" };
        var iptvSource = new IptvSource { Name = "Playlist", Url = "http://example.com/playlist.m3u" };
        db.AddRange(source, iptvSource);
        await db.SaveChangesAsync();

        db.IptvChannels.AddRange(
            new IptvChannel { SourceId = iptvSource.Id, Name = "ESPN HD", StreamUrl = "http://x/espn", TvgId = "espn.us" },
            new IptvChannel { SourceId = iptvSource.Id, Name = "BBC One", StreamUrl = "http://x/bbc", TvgId = "bbc1.uk", IsEnabled = false });
        await db.SaveChangesAsync();

        const string xml = "<tv>" +
            "<channel id=\"espn.us\"><display-name>ESPN</display-name></channel>" +
            "<channel id=\"cnn.us\"><display-name>CNN</display-name></channel>" +
            "<channel id=\"bbc1.uk\"><display-name>BBC One</display-name></channel>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"espn.us\"><title>Live Sports</title></programme>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"cnn.us\"><title>News</title></programme>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"bbc1.uk\"><title>Weather</title></programme>" +
            "</tv>";
        var service = CreateService(db, xml: xml);

        var result = await service.SyncSourceAsync(source.Id);

        result.Success.Should().BeTrue(result.Error);
        result.ChannelCount.Should().Be(3,
            "every guide channel row stays: the manual picker lists them, the map endpoint " +
            "refuses an id that is not stored, the auto-map matches names against them, " +
            "and the re-sync lookup finds a source through these rows");
        (await db.EpgChannels.CountAsync(c => c.EpgSourceId == source.Id)).Should().Be(3);
        (await db.EpgChannels.AnyAsync(c => c.EpgSourceId == source.Id && c.ChannelId == "cnn.us"))
            .Should().BeTrue(
                "the picker lists these rows and the map endpoint refuses an id that is not " +
                "stored, so an id the playlist never uses must stay mappable");
        result.ProgramCount.Should().Be(1,
            "only the enabled ESPN HD channel's guide id is read by the playlist");
        (await db.EpgPrograms
            .Where(p => p.EpgSourceId == source.Id)
            .Select(p => p.ChannelId)
            .ToListAsync())
            .Should().BeEquivalentTo(new[] { "espn.us" });
        (await db.EpgSources.AsNoTracking().SingleAsync(s => s.Id == source.Id))
            .ProgramCount.Should().Be(1);
    }

    [Fact]
    public async Task SyncSourceAsync_KeepsAManuallyMappedIdFromADisabledChannel()
    {
        await using var db = CreateDb();
        var source = new EpgSource { Name = "Guide", Url = "http://example.com/epg.xml" };
        var iptvSource = new IptvSource { Name = "Playlist", Url = "http://example.com/playlist.m3u" };
        db.AddRange(source, iptvSource);
        await db.SaveChangesAsync();

        db.IptvChannels.Add(new IptvChannel
        {
            SourceId = iptvSource.Id,
            Name = "ESPN",
            StreamUrl = "http://x/espn",
            TvgId = "espn.us",
            TvgIdIsManual = true,
            IsEnabled = false
        });
        await db.SaveChangesAsync();

        const string xml = "<tv>" +
            "<channel id=\"espn.us\"><display-name>ESPN</display-name></channel>" +
            "<channel id=\"cnn.us\"><display-name>CNN</display-name></channel>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"espn.us\"><title>Live Sports</title></programme>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"cnn.us\"><title>News</title></programme>" +
            "</tv>";
        var service = CreateService(db, xml: xml);

        var result = await service.SyncSourceAsync(source.Id);

        result.Success.Should().BeTrue(result.Error);
        (await db.EpgPrograms
            .Where(p => p.EpgSourceId == source.Id)
            .Select(p => p.ChannelId)
            .ToListAsync())
            .Should().BeEquivalentTo(new[] { "espn.us" },
                "a manually mapped id stays wanted even while its channel is disabled");
    }

    [Fact]
    public async Task SyncSourceAsync_KeepsProgrammesOfChannelsAutoMappedInTheSameSync()
    {
        await using var db = CreateDb();
        var source = new EpgSource { Name = "Guide", Url = "http://example.com/epg.xml" };
        var iptvSource = new IptvSource { Name = "Playlist", Url = "http://example.com/playlist.m3u" };
        db.AddRange(source, iptvSource);
        await db.SaveChangesAsync();

        db.IptvChannels.AddRange(
            new IptvChannel { SourceId = iptvSource.Id, Name = "ESPN HD", StreamUrl = "http://x/espn", TvgId = "espn.us" },
            new IptvChannel { SourceId = iptvSource.Id, Name = "CNN", StreamUrl = "http://x/cnn" });
        await db.SaveChangesAsync();

        const string xml = "<tv>" +
            "<channel id=\"espn.us\"><display-name>ESPN</display-name></channel>" +
            "<channel id=\"cnn.us\"><display-name>CNN</display-name></channel>" +
            "<channel id=\"bbc1.uk\"><display-name>BBC One</display-name></channel>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"espn.us\"><title>Live Sports</title></programme>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"cnn.us\"><title>News</title></programme>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"bbc1.uk\"><title>Weather</title></programme>" +
            "</tv>";
        var service = CreateService(db, xml: xml);

        var result = await service.SyncSourceAsync(source.Id);

        result.Success.Should().BeTrue(result.Error);
        result.MappedChannelCount.Should().Be(1);
        (await db.IptvChannels.AsNoTracking().SingleAsync(c => c.Name == "CNN"))
            .TvgId.Should().Be("cnn.us",
                "auto-map runs before the first programme batch, so the new mapping decides what is kept");
        (await db.EpgPrograms
            .Where(p => p.EpgSourceId == source.Id)
            .Select(p => p.ChannelId)
            .ToListAsync())
            .Should().BeEquivalentTo(new[] { "espn.us", "cnn.us" });
    }

    [Fact]
    public async Task SyncSourceAsync_FailedParseLeavesMappingsUntouched()
    {
        await using var db = CreateDb();
        var source = new EpgSource { Name = "Guide", Url = "http://example.com/epg.xml" };
        var iptvSource = new IptvSource { Name = "Playlist", Url = "http://example.com/playlist.m3u" };
        db.AddRange(source, iptvSource);
        await db.SaveChangesAsync();

        db.IptvChannels.Add(new IptvChannel { SourceId = iptvSource.Id, Name = "CNN", StreamUrl = "http://x/cnn" });
        await db.SaveChangesAsync();

        // One full batch of programmes reaches the service, so auto-map runs
        // inside the transaction, then a broken element ends the parse.
        var xml = new StringBuilder();
        xml.Append("<tv><channel id=\"cnn.us\"><display-name>CNN</display-name></channel>");
        for (var i = 0; i < XmltvParserService.StreamBatchSize; i++)
        {
            xml.Append("<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"cnn.us\"><title>News ");
            xml.Append(i);
            xml.Append("</title></programme>");
        }
        xml.Append("<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"cnn.us\"><title>Broken");

        var service = CreateService(db, xml: xml.ToString());

        var result = await service.SyncSourceAsync(source.Id);

        result.Success.Should().BeFalse();
        (await db.IptvChannels.AsNoTracking().SingleAsync()).TvgId.Should().BeNull(
            "the rollback must undo the mapping the transaction made before the parse broke");
    }

    // More channels than one batch: the last channel is still pending when
    // the first programme batch reaches the service. The parser saves it
    // first, so the in-transaction auto-map sees it and its programme is
    // kept in the same sync instead of after the next one.

    [Fact]
    public async Task SyncSourceAsync_KeepsProgrammesOfChannelsParsedAfterTheChannelBatchFlush()
    {
        await using var db = CreateDb();
        var source = new EpgSource { Name = "Guide", Url = "http://example.com/epg.xml" };
        var iptvSource = new IptvSource { Name = "Playlist", Url = "http://example.com/playlist.m3u" };
        db.AddRange(source, iptvSource);
        await db.SaveChangesAsync();

        db.IptvChannels.Add(new IptvChannel { SourceId = iptvSource.Id, Name = "BBC One", StreamUrl = "http://x/bbc" });
        await db.SaveChangesAsync();

        var xml = new StringBuilder();
        xml.Append("<tv>");
        for (var i = 0; i < XmltvParserService.StreamBatchSize; i++)
        {
            xml.Append("<channel id=\"ch").Append(i).Append("\"><display-name>Guide Channel ").Append(i).Append("</display-name></channel>");
        }
        xml.Append("<channel id=\"bbc1.uk\"><display-name>BBC One</display-name></channel>");
        for (var i = 0; i < XmltvParserService.StreamBatchSize; i++)
        {
            xml.Append("<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"ch").Append(i).Append("\"><title>News ").Append(i).Append("</title></programme>");
        }
        xml.Append("<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"bbc1.uk\"><title>Weather</title></programme>");
        xml.Append("</tv>");
        var service = CreateService(db, xml: xml.ToString());

        var result = await service.SyncSourceAsync(source.Id);

        result.Success.Should().BeTrue(result.Error);
        result.ChannelCount.Should().Be(XmltvParserService.StreamBatchSize + 1);
        (await db.IptvChannels.AsNoTracking().SingleAsync()).TvgId.Should().Be("bbc1.uk");
        (await db.EpgPrograms
            .Where(p => p.EpgSourceId == source.Id)
            .Select(p => p.ChannelId)
            .ToListAsync())
            .Should().BeEquivalentTo(new[] { "bbc1.uk" },
                "the channel past the batch boundary is saved before the first programme batch is filtered, " +
                "so the auto-map inside the transaction sees it and keeps its programme");
        result.ProgramCount.Should().Be(1);
    }

    // Fewer channels than one batch but a full batch of programmes, so the
    // channels are all still pending when the batch is handed over. Saved
    // before the filtering, they let the name-based auto-map run against
    // real rows in the same sync.

    [Fact]
    public async Task SyncSourceAsync_KeepsAutoMappedChannelsProgrammesWhenAllChannelsArePending()
    {
        await using var db = CreateDb();
        var source = new EpgSource { Name = "Guide", Url = "http://example.com/epg.xml" };
        var iptvSource = new IptvSource { Name = "Playlist", Url = "http://example.com/playlist.m3u" };
        db.AddRange(source, iptvSource);
        await db.SaveChangesAsync();

        db.IptvChannels.AddRange(
            new IptvChannel { SourceId = iptvSource.Id, Name = "ESPN HD", StreamUrl = "http://x/espn", TvgId = "espn.us" },
            new IptvChannel { SourceId = iptvSource.Id, Name = "CNN", StreamUrl = "http://x/cnn" });
        await db.SaveChangesAsync();

        const int cnnProgrammes = 10;
        var xml = new StringBuilder();
        xml.Append("<tv>")
            .Append("<channel id=\"espn.us\"><display-name>ESPN</display-name></channel>")
            .Append("<channel id=\"cnn.us\"><display-name>CNN</display-name></channel>");
        for (var i = 0; i < cnnProgrammes; i++)
        {
            xml.Append("<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"cnn.us\"><title>News ").Append(i).Append("</title></programme>");
        }
        for (var i = 0; i < XmltvParserService.StreamBatchSize; i++)
        {
            xml.Append("<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"espn.us\"><title>Sports ").Append(i).Append("</title></programme>");
        }
        xml.Append("</tv>");
        var service = CreateService(db, xml: xml.ToString());

        var result = await service.SyncSourceAsync(source.Id);

        result.Success.Should().BeTrue(result.Error);
        (await db.IptvChannels.AsNoTracking().SingleAsync(c => c.Name == "CNN")).TvgId.Should().Be("cnn.us");
        (await db.EpgPrograms.CountAsync(p => p.EpgSourceId == source.Id && p.ChannelId == "cnn.us"))
            .Should().Be(cnnProgrammes,
                "the pending channels are saved before the first programme batch is filtered, " +
                "so the auto-map sees CNN and its programmes survive");
        result.ProgramCount.Should().Be(cnnProgrammes + XmltvParserService.StreamBatchSize);
    }

    // Issue #506, reviewer follow-up. The kept set is decided before the
    // first programme batch is filtered, so a guide that lists a channel
    // after its programmes maps it only in the post-commit auto-map. The
    // sync collects that id and re-syncs itself once the gate is free, so
    // one awaited SyncSourceAsync call leaves the programmes in place.

    [Fact]
    public async Task SyncSourceAsync_RefetchesAnIdMappedAfterTheKeptSetWasDecided()
    {
        await using var db = CreateDb();
        var source = new EpgSource { Name = "Guide", Url = "http://example.com/epg.xml" };
        var iptvSource = new IptvSource { Name = "Playlist", Url = "http://example.com/playlist.m3u" };
        db.AddRange(source, iptvSource);
        await db.SaveChangesAsync();

        db.IptvChannels.AddRange(
            new IptvChannel { SourceId = iptvSource.Id, Name = "ESPN HD", StreamUrl = "http://x/espn", TvgId = "espn.us" },
            new IptvChannel { SourceId = iptvSource.Id, Name = "CNN", StreamUrl = "http://x/cnn" });
        await db.SaveChangesAsync();

        // The cnn.us channel element follows a full batch of espn.us
        // programmes, so its row reaches the database only after the
        // first programme batch has been filtered.
        var xml = new StringBuilder();
        xml.Append("<tv>")
            .Append("<channel id=\"espn.us\"><display-name>ESPN</display-name></channel>");
        for (var i = 0; i < XmltvParserService.StreamBatchSize; i++)
        {
            xml.Append("<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"espn.us\"><title>Sports ").Append(i).Append("</title></programme>");
        }
        xml.Append("<channel id=\"cnn.us\"><display-name>CNN</display-name></channel>");
        xml.Append("<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"cnn.us\"><title>News</title></programme>");
        xml.Append("</tv>");
        var service = CreateService(db, xml: xml.ToString());

        var result = await service.SyncSourceAsync(source.Id);

        result.Success.Should().BeTrue(result.Error);
        (await db.IptvChannels.AsNoTracking().SingleAsync(c => c.Name == "CNN")).TvgId.Should().Be("cnn.us",
            "the post-commit auto-map mapped CNN once the channel row was saved");
        (await db.EpgPrograms.CountAsync(p => p.ChannelId == "cnn.us")).Should().Be(1,
            "the id was mapped after the kept set was decided, so the sync's own " +
            "queued re-sync had to fetch the programme the first pass dropped");
        (await db.EpgPrograms.CountAsync(p => p.ChannelId == "espn.us"))
            .Should().Be(XmltvParserService.StreamBatchSize);
    }

    // Issue #506, reviewer follow-up. The sync keeps only the guide ids the
    // playlist reads, so a mapping saved after a sync would leave the id
    // empty until the next scheduled one, up to EpgRefreshHours away. The
    // map endpoint queues the sources listing the id, and the re-sync runs
    // in the background.

    [Fact]
    public async Task QueueSyncForGuideIdsAsync_MappedIdGetsItsProgrammesWithoutTheScheduledRefresh()
    {
        await using var db = CreateDb();
        var source = new EpgSource { Name = "Guide", Url = "http://example.com/epg.xml" };
        var iptvSource = new IptvSource { Name = "Playlist", Url = "http://example.com/playlist.m3u" };
        db.AddRange(source, iptvSource);
        await db.SaveChangesAsync();

        // "News One" matches no guide channel by name, so the first sync
        // leaves it unmapped and drops every cnn.us programme.
        db.IptvChannels.AddRange(
            new IptvChannel { SourceId = iptvSource.Id, Name = "ESPN HD", StreamUrl = "http://x/espn", TvgId = "espn.us" },
            new IptvChannel { SourceId = iptvSource.Id, Name = "News One", StreamUrl = "http://x/news1" });
        await db.SaveChangesAsync();

        const string xml = "<tv>" +
            "<channel id=\"espn.us\"><display-name>ESPN</display-name></channel>" +
            "<channel id=\"cnn.us\"><display-name>CNN</display-name></channel>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"espn.us\"><title>Live Sports</title></programme>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"cnn.us\"><title>News</title></programme>" +
            "</tv>";
        var service = CreateService(db, xml: xml);

        var synced = await service.SyncSourceAsync(source.Id);
        synced.Success.Should().BeTrue(synced.Error);
        (await db.EpgPrograms.CountAsync(p => p.ChannelId == "cnn.us")).Should().Be(0,
            "the id was not wanted when the sync ran");

        // What the manual picker's save does, then the queue call the
        // endpoint makes with the newly mapped id.
        var newsOne = await db.IptvChannels.SingleAsync(c => c.Name == "News One");
        newsOne.TvgId = "cnn.us";
        newsOne.TvgIdIsManual = true;
        await db.SaveChangesAsync();

        await service.QueueSyncForGuideIdsAsync(new[] { "cnn.us" });

        (await db.EpgPrograms.CountAsync(p => p.ChannelId == "cnn.us")).Should().Be(1,
            "the queued re-sync stored the mapped id's programme without waiting for the scheduled refresh");
        (await db.EpgPrograms.CountAsync(p => p.ChannelId == "espn.us")).Should().Be(1,
            "the re-sync replaces the guide, and the id the playlist already read stays kept");
        var reloaded = await db.EpgSources.AsNoTracking().SingleAsync(s => s.Id == source.Id);
        reloaded.LastError.Should().BeNull();
        reloaded.LastUpdated.Should().NotBeNull();
        reloaded.ProgramCount.Should().Be(2);
    }

    // Issue #506, reviewer follow-up. The auto-map endpoint and the
    // sync-now handler collect the ids their mappings just assigned and
    // queue them, so the sources listing a new id re-sync without waiting
    // for the scheduled refresh.

    [Fact]
    public async Task AutoMapChannelsAsync_CollectsNewlyMappedIdsForTheReSync()
    {
        await using var db = CreateDb();
        var source = new EpgSource { Name = "Guide", Url = "http://example.com/epg.xml" };
        var iptvSource = new IptvSource { Name = "Playlist", Url = "http://example.com/playlist.m3u" };
        db.AddRange(source, iptvSource);
        await db.SaveChangesAsync();

        // "News One" matches no guide channel by name, so the sync leaves
        // it unmapped and drops every cnn.us programme.
        db.IptvChannels.AddRange(
            new IptvChannel { SourceId = iptvSource.Id, Name = "ESPN HD", StreamUrl = "http://x/espn", TvgId = "espn.us" },
            new IptvChannel { SourceId = iptvSource.Id, Name = "News One", StreamUrl = "http://x/news1" });
        await db.SaveChangesAsync();

        const string xml = "<tv>" +
            "<channel id=\"espn.us\"><display-name>ESPN</display-name></channel>" +
            "<channel id=\"cnn.us\"><display-name>CNN</display-name></channel>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"espn.us\"><title>Live Sports</title></programme>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"cnn.us\"><title>News</title></programme>" +
            "</tv>";
        var service = CreateService(db, xml: xml);

        var synced = await service.SyncSourceAsync(source.Id);
        synced.Success.Should().BeTrue(synced.Error);
        (await db.EpgPrograms.CountAsync(p => p.ChannelId == "cnn.us")).Should().Be(0,
            "the id was not wanted when the sync ran");

        // The playlist gains a CNN channel after the sync. The endpoint
        // runs the auto-map with a collector, then queues what it picked up.
        db.IptvChannels.Add(new IptvChannel { SourceId = iptvSource.Id, Name = "CNN", StreamUrl = "http://x/cnn" });
        await db.SaveChangesAsync();

        var mappedGuideIds = new HashSet<string>(StringComparer.Ordinal);
        var mapped = await service.AutoMapChannelsAsync(source.Id, mappedGuideIds);

        mapped.Should().Be(1);
        mappedGuideIds.Should().BeEquivalentTo(new[] { "cnn.us" },
            "the collector must report the id the mapping just assigned, " +
            "or the endpoint queues nothing and the programme stays missing");

        await service.QueueSyncForGuideIdsAsync(mappedGuideIds);

        (await db.EpgPrograms.CountAsync(p => p.ChannelId == "cnn.us")).Should().Be(1,
            "the queued re-sync stored the newly mapped id's programme");
    }

    [Fact]
    public async Task QueueSyncForGuideIdsAsync_InactiveSourceIsNotSynced()
    {
        await using var db = CreateDb();
        var source = new EpgSource { Name = "Guide", Url = "http://example.com/epg.xml", IsActive = false };
        db.EpgSources.Add(source);
        await db.SaveChangesAsync();
        db.EpgChannels.Add(new EpgChannel { EpgSourceId = source.Id, ChannelId = "cnn.us", DisplayName = "CNN" });
        await db.SaveChangesAsync();

        // A valid guide, so a sync that ran by mistake would finish and
        // stamp the source. The download count then tells "never queued"
        // apart from "queued and failed".
        var handler = new RecordingHandler("<tv>" +
            "<channel id=\"cnn.us\"><display-name>CNN</display-name></channel>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"cnn.us\"><title>News</title></programme>" +
            "</tv>");
        var service = CreateService(db, handler: handler);

        await service.QueueSyncForGuideIdsAsync(new[] { "cnn.us" });

        handler.Requests.Should().Be(0,
            "an inactive source is not synced, however the id became wanted");
        var reloaded = await db.EpgSources.AsNoTracking().SingleAsync();
        reloaded.LastUpdated.Should().BeNull(
            "an inactive source is not synced, however the id became wanted");
        reloaded.LastError.Should().BeNull();
    }

    // Issue #506, reviewer follow-up. The endpoint queues the re-sync and
    // the request ends: the lookup and the syncs must run on a scope of
    // their own, not on the database the request just disposed.

    [Fact]
    public async Task QueueSyncForGuideIdsAsync_RunsOnItsOwnScopeAfterTheCallersDatabaseEnds()
    {
        await using var backgroundDb = CreateDb();
        var source = new EpgSource { Name = "Guide", Url = "http://example.com/epg.xml" };
        var iptvSource = new IptvSource { Name = "Playlist", Url = "http://example.com/playlist.m3u" };
        backgroundDb.AddRange(source, iptvSource);
        await backgroundDb.SaveChangesAsync();
        backgroundDb.EpgChannels.Add(new EpgChannel { EpgSourceId = source.Id, ChannelId = "cnn.us", DisplayName = "CNN" });
        backgroundDb.IptvChannels.Add(new IptvChannel
        {
            SourceId = iptvSource.Id,
            Name = "CNN",
            StreamUrl = "http://x/cnn",
            TvgId = "cnn.us",
            TvgIdIsManual = true
        });
        await backgroundDb.SaveChangesAsync();

        var handler = new RecordingHandler("<tv>" +
            "<channel id=\"cnn.us\"><display-name>CNN</display-name></channel>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"cnn.us\"><title>News</title></programme>" +
            "</tv>");
        var backgroundService = CreateService(backgroundDb, handler: handler);

        // The caller's service, over a database the request is about to end.
        var callerDb = CreateDb();
        var callerHttpFactory = new Mock<IHttpClientFactory>();
        callerHttpFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient());
        var callerService = new EpgService(
            NullLogger<EpgService>.Instance,
            callerDb,
            new XmltvParserService(
                NullLogger<XmltvParserService>.Instance,
                callerHttpFactory.Object,
                new ConfigService(new ConfigurationBuilder().Build(), NullLogger<ConfigService>.Instance)),
            Mock.Of<INotificationService>(),
            new SelfScopeFactory(() => backgroundService));
        callerDb.Dispose();

        await callerService.QueueSyncForGuideIdsAsync(new[] { "cnn.us" });

        handler.Requests.Should().Be(1,
            "the queued sync downloads the guide on the scope's own database");
        (await backgroundDb.EpgPrograms.CountAsync(p => p.ChannelId == "cnn.us")).Should().Be(1,
            "the lookup and the sync ran on a scope of their own, after the caller's database ended");
    }

    // Issue #506, reviewer follow-up. Mapping channels one after another
    // through the picker queues a re-sync per mapping. The old queue
    // released its key before the sync ran, so every join started its own
    // full download of the guide: ten mappings, ten downloads of a 300 MB
    // file. The queue now keeps one worker per source; an id that joins
    // while the sync runs waits for that worker's next pass.

    [Fact]
    public async Task QueueSyncForGuideIdsAsync_AnIdJoiningARunningSync_DownloadsTheGuideOncePerPass()
    {
        await using var db = CreateDb();
        var source = new EpgSource { Name = "Guide", Url = "http://example.com/epg.xml" };
        var iptvSource = new IptvSource { Name = "Playlist", Url = "http://example.com/playlist.m3u" };
        db.AddRange(source, iptvSource);
        await db.SaveChangesAsync();

        db.IptvChannels.Add(new IptvChannel
        {
            SourceId = iptvSource.Id, Name = "ESPN HD", StreamUrl = "http://x/espn", TvgId = "espn.us"
        });
        await db.SaveChangesAsync();

        const string xml = "<tv>" +
            "<channel id=\"espn.us\"><display-name>ESPN</display-name></channel>" +
            "<channel id=\"cnn.us\"><display-name>CNN</display-name></channel>" +
            "<channel id=\"bbc1.uk\"><display-name>BBC One</display-name></channel>" +
            "<channel id=\"fox.us\"><display-name>Fox</display-name></channel>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"espn.us\"><title>Sports</title></programme>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"cnn.us\"><title>News</title></programme>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"bbc1.uk\"><title>Weather</title></programme>" +
            "<programme start=\"20990101000000 +0000\" stop=\"20990101010000 +0000\" channel=\"fox.us\"><title>Movie</title></programme>" +
            "</tv>";

        var handler = new PausingGuideHandler(xml);
        var service = CreateService(db, handler: handler);

        // The first sync stores the channel rows the queue's lookup searches.
        var initial = await service.SyncSourceAsync(source.Id);
        initial.Success.Should().BeTrue(initial.Error);

        // Three picker mappings, saved before their queue calls, the way
        // the map endpoint makes them.
        db.IptvChannels.AddRange(
            new IptvChannel { SourceId = iptvSource.Id, Name = "News Two", StreamUrl = "http://x/news2", TvgId = "cnn.us", TvgIdIsManual = true },
            new IptvChannel { SourceId = iptvSource.Id, Name = "BBC Two", StreamUrl = "http://x/bbc2", TvgId = "bbc1.uk", TvgIdIsManual = true },
            new IptvChannel { SourceId = iptvSource.Id, Name = "Fox One", StreamUrl = "http://x/fox1", TvgId = "fox.us", TvgIdIsManual = true });
        await db.SaveChangesAsync();

        handler.Arm();
        var first = service.QueueSyncForGuideIdsAsync(new[] { "cnn.us" });
        var reachedPause = await Task.WhenAny(handler.Paused, Task.Delay(TimeSpan.FromSeconds(30)));
        reachedPause.Should().BeSameAs(handler.Paused,
            "the armed download holds the first queued pass open");

        // The join must return once its id sits in the running pass's
        // queue. The old queue instead waited on the sync gate and ran a
        // second full download, which would time out this assertion.
        var second = service.QueueSyncForGuideIdsAsync(new[] { "bbc1.uk" });
        var settled = await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(30)));
        settled.Should().BeSameAs(second,
            "the join returns when the id queues behind the running pass, " +
            "not after a second download of the same guide");
        await service.QueueSyncForGuideIdsAsync(new[] { "fox.us" });

        handler.Resume();
        await first;

        handler.Requests.Should().Be(3,
            "the burst costs the initial sync, one pass for the mappings " +
            "that saved before it, and one drain for the ids that joined " +
            "while it ran, not one download per mapping");
        (await db.EpgPrograms.Select(p => p.ChannelId).Distinct().ToListAsync())
            .Should().BeEquivalentTo(new[] { "espn.us", "cnn.us", "bbc1.uk", "fox.us" },
                "every mapped id ends up with its programme");
    }

    // Issue #527: one large delete of the aged-out programmes held the
    // SQLite write lock for 90 minutes. The cleanup now deletes in small
    // batches, so 2,500 old programmes take three DELETE statements.
    [Fact]
    public async Task CleanupOldProgramsAsync_DeletesOldProgrammesInBatches()
    {
        var interceptor = new DeleteCountingInterceptor();
        await using var db = CreateDb(interceptor);

        var source = new EpgSource { Name = "Guide", Url = "http://example.com/epg.xml" };
        db.EpgSources.Add(source);
        await db.SaveChangesAsync();

        var now = DateTime.UtcNow;
        var oldProgrammes = Enumerable.Range(0, 2500).Select(i => new EpgProgram
        {
            EpgSourceId = source.Id,
            ChannelId = "espn.us",
            Title = "Old " + i,
            StartTime = now.AddDays(-5).AddHours(-1),
            EndTime = now.AddDays(-5)
        });
        var recentProgrammes = Enumerable.Range(0, 500).Select(i => new EpgProgram
        {
            EpgSourceId = source.Id,
            ChannelId = "espn.us",
            Title = "Recent " + i,
            StartTime = now.AddHours(-3),
            EndTime = now.AddHours(-2)
        });
        db.EpgPrograms.AddRange(oldProgrammes.Concat(recentProgrammes));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var deleted = await service.CleanupOldProgramsAsync(1);

        deleted.Should().Be(2500);
        interceptor.DeleteCount.Should().Be(3,
            "2,500 old programmes at 1,000 per batch take three DELETE statements");

        await using var verifyDb = CreateDb();
        (await verifyDb.EpgPrograms.CountAsync(p => p.EndTime < now.AddDays(-1))).Should().Be(0,
            "every programme that ended more than a day ago is gone");
        (await verifyDb.EpgPrograms.CountAsync(p => p.EndTime >= now.AddHours(-3))).Should().Be(500,
            "the recent programmes are left alone");
    }
}

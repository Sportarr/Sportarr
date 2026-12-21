using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Sportarr.Api.Data;
using FluentAssertions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Xunit;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue #506, reviewer follow-up. A playlist refresh makes guide ids
/// wanted: a new channel arrives, a retired one returns, a channel gains
/// the id the playlist offers. A guide sync that ran before the refresh
/// dropped those ids' programmes, so the refresh reports them and the
/// caller re-syncs the sources that list them.
/// </summary>
public class IptvNewlyWantedGuideIdTests
{
    private static async Task<(SqliteConnection Connection, SportarrDbContext Db, IptvSourceService Service, IptvSource Source)> RigAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var db = new SportarrDbContext(new DbContextOptionsBuilder<SportarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var source = new IptvSource { Id = 1, Name = "Provider", Url = "http://test", IsActive = true };
        db.IptvSources.Add(source);
        await db.SaveChangesAsync();
        var http = Mock.Of<IHttpClientFactory>();
        var service = new IptvSourceService(
            Mock.Of<ILogger<IptvSourceService>>(),
            db,
            new M3uParserService(Mock.Of<ILogger<M3uParserService>>(), http),
            new XtreamCodesClient(Mock.Of<ILogger<XtreamCodesClient>>(), http),
            http,
            Mock.Of<IServiceScopeFactory>());
        return (connection, db, service, source);
    }

    [Fact]
    public async Task UpsertChannelsAsync_CollectsTheGuideIdsTheRefreshJustMadeWanted()
    {
        var (connection, db, service, source) = await RigAsync();
        await using var _ = connection;
        await using var __ = db;

        db.IptvChannels.AddRange(
            // Unchanged: the id was already wanted, no re-sync needed.
            new IptvChannel { Id = 1, SourceId = 1, Name = "ESPN HD", StreamUrl = "http://p/1", TvgId = "espn.us" },
            // Enabled, no id yet: the playlist offers one.
            new IptvChannel { Id = 2, SourceId = 1, Name = "BBC One", StreamUrl = "http://p/2" },
            // Auto-retired: its return re-enables the channel.
            new IptvChannel
            {
                Id = 3, SourceId = 1, Name = "Fox News", StreamUrl = "http://p/3", TvgId = "fox.us",
                IsEnabled = false, LastError = IptvSourceService.RemovedFromPlaylistError
            },
            // Disabled by hand, no id: an id the playlist offers stays
            // unwanted until the channel is enabled.
            new IptvChannel { Id = 5, SourceId = 1, Name = "Radio One", StreamUrl = "http://p/r", IsEnabled = false },
            // Disabled by hand with an id the playlist no longer offers:
            // the id is recognised as the user's, so it becomes wanted.
            new IptvChannel { Id = 6, SourceId = 1, Name = "Classic TV", StreamUrl = "http://p/c", TvgId = "classic.us", IsEnabled = false });
        await db.SaveChangesAsync();

        var incoming = new List<IptvChannel>
        {
            new() { SourceId = 1, Name = "ESPN HD", StreamUrl = "http://p/1", TvgId = "espn.us" },
            new() { SourceId = 1, Name = "BBC One", StreamUrl = "http://p/2", TvgId = "bbc1.uk" },
            new() { SourceId = 1, Name = "Fox News", StreamUrl = "http://p/3" },
            new() { SourceId = 1, Name = "Radio One", StreamUrl = "http://p/r", TvgId = "radio.us" },
            new() { SourceId = 1, Name = "Classic TV", StreamUrl = "http://p/c" },
            new() { SourceId = 1, Name = "CNN", StreamUrl = "http://p/4", TvgId = "cnn.us" },
        };

        var newlyWanted = new HashSet<string>(StringComparer.Ordinal);
        var live = await service.UpsertChannelsAsync(source, incoming, newlyWanted);
        await db.SaveChangesAsync();

        live.Should().Be(6);
        newlyWanted.Should().BeEquivalentTo(new[] { "bbc1.uk", "fox.us", "classic.us", "cnn.us" },
            because: "espn.us was already wanted, and radio.us belongs to a channel that stays disabled");

        var rows = await db.IptvChannels.AsNoTracking().OrderBy(c => c.Id).ToListAsync();
        rows.Single(c => c.Id == 2).TvgId.Should().Be("bbc1.uk");
        rows.Single(c => c.Id == 3).IsEnabled.Should().BeTrue();
        rows.Single(c => c.Id == 5).TvgId.Should().Be("radio.us");
        rows.Single(c => c.Id == 5).IsEnabled.Should().BeFalse();
        rows.Single(c => c.Id == 6).TvgIdIsManual.Should().BeTrue();
    }
}

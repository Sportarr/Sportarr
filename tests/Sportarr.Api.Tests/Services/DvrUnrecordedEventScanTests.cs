using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Services;
using Xunit;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Issue #507. The scan behind the unrecorded-event warning: the
/// auto-scheduler's notification and the health check.
/// </summary>
public class DvrUnrecordedEventScanTests
{
    private static readonly DateTime Now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);

    private static SportarrDbContext Db() => new(
        new DbContextOptionsBuilder<SportarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static IptvSource Source(SportarrDbContext db, int maxStreams = 4, bool active = true, int id = 1)
    {
        var source = new IptvSource
        {
            Id = id,
            Name = "Provider " + id,
            Url = "http://m3u.test/playlist.m3u",
            Type = IptvSourceType.M3U,
            MaxStreams = maxStreams,
            IsActive = active,
        };
        db.IptvSources.Add(source);
        return source;
    }

    private static League League(SportarrDbContext db, bool enableDvr = true)
    {
        var league = new League
        {
            Id = 5,
            Name = "English Premier League",
            Sport = "Soccer",
            EnableDvr = enableDvr,
        };
        db.Leagues.Add(league);
        return league;
    }

    private static Event Event(
        SportarrDbContext db, League league, DateTime start, string title = "Everton vs Liverpool",
        bool hasFile = false, string? status = null, string? homeTeamName = "Everton",
        string? awayTeamName = "Liverpool")
    {
        var evt = new Event
        {
            Title = title,
            Sport = "Soccer",
            LeagueId = league.Id,
            HomeTeamName = homeTeamName,
            AwayTeamName = awayTeamName,
            EventDate = start,
            Monitored = true,
            HasFile = hasFile,
            Status = status,
        };
        db.Events.Add(evt);
        return evt;
    }

    private static IptvChannel Channel(SportarrDbContext db, IptvSource source, string name)
    {
        var channel = new IptvChannel
        {
            SourceId = source.Id,
            Name = name,
            StreamUrl = "http://m3u.test/live/" + Guid.NewGuid().ToString("N"),
            IsEnabled = true,
        };
        db.IptvChannels.Add(channel);
        return channel;
    }

    private static Task<List<UnrecordedEvent>> ScanAsync(SportarrDbContext db, int hours = 6, int maxConcurrent = 0) =>
        DvrUnrecordedEventScan.ScanAsync(
            db, new EventChannelResolverService(db, NullLogger<EventChannelResolverService>.Instance),
            hours, "", Now, CancellationToken.None, maxConcurrent);

    [Fact]
    public async Task ImminentEventWithoutRecording_IsListedAsNoChannel()
    {
        using var db = Db();
        Source(db);
        var league = League(db);
        Event(db, league, Now.AddHours(3));
        await db.SaveChangesAsync();

        var results = await ScanAsync(db);

        var item = results.Should().ContainSingle().Subject;
        item.Title.Should().Be("Everton vs Liverpool");
        item.LeagueName.Should().Be("English Premier League");
        item.EventDate.Should().Be(Now.AddHours(3));
        item.Reason.Should().Be("No channel found");
    }

    [Fact]
    public async Task EventWithScheduledRow_IsNotListed()
    {
        using var db = Db();
        var source = Source(db);
        var league = League(db);
        var evt = Event(db, league, Now.AddHours(3));
        var channel = Channel(db, source, "ESPN");
        db.DvrRecordings.Add(new DvrRecording
        {
            EventId = evt.Id,
            ChannelId = channel.Id,
            Title = evt.Title,
            ScheduledStart = Now.AddHours(2),
            ScheduledEnd = Now.AddHours(5),
            Status = DvrRecordingStatus.Scheduled,
        });
        await db.SaveChangesAsync();

        (await ScanAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task EventOutsideTheWindow_IsNotListed()
    {
        using var db = Db();
        Source(db);
        var league = League(db);
        Event(db, league, Now.AddHours(10));
        Event(db, league, Now.AddMinutes(-10), title: "Already started");
        await db.SaveChangesAsync();

        (await ScanAsync(db)).Should().BeEmpty();
        (await ScanAsync(db, hours: 12)).Should().ContainSingle().Which.Title
            .Should().Be("Everton vs Liverpool");
    }

    [Fact]
    public async Task LeagueDvrOptOut_IsNotListed()
    {
        using var db = Db();
        Source(db);
        var league = League(db, enableDvr: false);
        Event(db, league, Now.AddHours(3));
        await db.SaveChangesAsync();

        (await ScanAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task EventWithFile_IsNotListed()
    {
        using var db = Db();
        Source(db);
        var league = League(db);
        Event(db, league, Now.AddHours(3), hasFile: true);
        await db.SaveChangesAsync();

        (await ScanAsync(db)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Postponed")]
    [InlineData("cancelled")]
    public async Task PostponedOrCanceledEvent_IsNotListed(string status)
    {
        using var db = Db();
        Source(db);
        var league = League(db);
        Event(db, league, Now.AddHours(3), status: status);
        await db.SaveChangesAsync();

        (await ScanAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task NoActiveSource_ListsNothing()
    {
        using var db = Db();
        Source(db, active: false);
        var league = League(db);
        Event(db, league, Now.AddHours(3));
        await db.SaveChangesAsync();

        (await ScanAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task PreemptedEvent_ReasonNamesStreamSlot()
    {
        using var db = Db();
        Source(db);
        var league = League(db);
        var evt = Event(db, league, Now.AddHours(3));
        evt.PreemptedSearchPending = true;
        await db.SaveChangesAsync();

        var results = await ScanAsync(db);

        results.Should().ContainSingle().Which.Reason
            .Should().Be("Stream slot lost to a higher-priority recording");
    }

    [Fact]
    public async Task CancelledRow_ReasonNamesCancellation()
    {
        using var db = Db();
        var source = Source(db);
        var league = League(db);
        var evt = Event(db, league, Now.AddHours(3));
        var channel = Channel(db, source, "ESPN");
        db.DvrRecordings.Add(new DvrRecording
        {
            EventId = evt.Id,
            ChannelId = channel.Id,
            Title = evt.Title,
            ScheduledStart = Now.AddHours(2),
            ScheduledEnd = Now.AddHours(5),
            Status = DvrRecordingStatus.Cancelled,
            ErrorMessage = "Event is no longer monitored",
            Created = Now.AddHours(-1),
        });
        await db.SaveChangesAsync();

        var results = await ScanAsync(db);

        var reason = results.Should().ContainSingle().Subject.Reason;
        reason.Should().Contain("cancelled");
        reason.Should().Contain("Event is no longer monitored");
    }

    [Fact]
    public async Task PerEventChannelNamed_ReasonIsNotNoChannel()
    {
        using var db = Db();
        var source = Source(db);
        var league = League(db);
        // The event starts at 15:00 UTC; the slot names the match and
        // the event date, so the near match reads in the UTC zone.
        Event(db, league, Now.AddHours(3));
        Channel(db, source, "Match Time | Everton vs Liverpool (2026-12-19 15:00)");
        await db.SaveChangesAsync();

        var results = await ScanAsync(db);

        results.Should().ContainSingle().Which.Reason
            .Should().Be("Not scheduled yet - a channel was found but the auto-scheduler has not booked it");
    }

    // The reporter's league shape: no league or team mapping, only a
    // per-event channel. The scheduler finds the channel and the stream
    // limit refuses the booking, so the reason names the stream limit.
    // The holder's teams differ, so the match name names no rival game.
    [Fact]
    public async Task PerEventChannelOnly_FullSource_ReasonNamesStreamLimit()
    {
        using var db = Db();
        var source = Source(db, maxStreams: 1);
        var league = League(db);
        Event(db, league, Now.AddHours(3));
        Channel(db, source, "Match Time | Everton vs Liverpool (2026-12-19 15:00)");
        // Another recording holds the source's only stream slot in the
        // window, so the scheduler's booking is refused.
        var holder = Event(db, league, Now.AddHours(3), title: "Fulham vs Chelsea",
            homeTeamName: "Fulham", awayTeamName: "Chelsea");
        var holderChannel = Channel(db, source, "ESPN Two");
        db.DvrRecordings.Add(new DvrRecording
        {
            EventId = holder.Id,
            ChannelId = holderChannel.Id,
            Title = holder.Title,
            ScheduledStart = Now.AddHours(2),
            ScheduledEnd = Now.AddHours(5),
            Status = DvrRecordingStatus.Scheduled,
        });
        await db.SaveChangesAsync();

        var results = await ScanAsync(db);

        var item = results.Should().ContainSingle().Subject;
        item.Reason.Should().StartWith("Stream limit reached");
        item.Reason.Should().Contain("1 recording(s) hold the slots at that time");
    }

    [Fact]
    public async Task MappedChannelWithFullSource_ReasonNamesStreamLimit()
    {
        using var db = Db();
        var source = Source(db, maxStreams: 1);
        var league = League(db);
        Event(db, league, Now.AddHours(3));
        var mapped = Channel(db, source, "ESPN");
        db.ChannelLeagueMappings.Add(new ChannelLeagueMapping
        {
            LeagueId = league.Id,
            ChannelId = mapped.Id,
            IsPreferred = true,
            Priority = 0,
        });
        // Another event holds the source's only stream slot in the window.
        var holder = Event(db, league, Now.AddHours(3), title: "Fulham vs Chelsea");
        var holderChannel = Channel(db, source, "ESPN Two");
        db.DvrRecordings.Add(new DvrRecording
        {
            EventId = holder.Id,
            ChannelId = holderChannel.Id,
            Title = holder.Title,
            ScheduledStart = Now.AddHours(2),
            ScheduledEnd = Now.AddHours(5),
            Status = DvrRecordingStatus.Scheduled,
        });
        await db.SaveChangesAsync();

        var results = await ScanAsync(db);

        var item = results.Should().ContainSingle().Subject;
        item.Reason.Should().StartWith("Stream limit reached");
        item.Reason.Should().Contain("1 recording(s) hold the slots at that time");
    }

    // The health check can run before the scheduler's first pass, or
    // between passes, after a channel was mapped. Nothing was refused
    // then, so the reason names the state instead of claiming a refusal.
    [Fact]
    public async Task MappedChannelWithFreeSlot_ReasonSaysNotBookedYet()
    {
        using var db = Db();
        var source = Source(db);
        var league = League(db);
        Event(db, league, Now.AddHours(3));
        var mapped = Channel(db, source, "ESPN");
        db.ChannelLeagueMappings.Add(new ChannelLeagueMapping
        {
            LeagueId = league.Id,
            ChannelId = mapped.Id,
            IsPreferred = true,
            Priority = 0,
        });
        await db.SaveChangesAsync();

        var results = await ScanAsync(db);

        results.Should().ContainSingle().Which.Reason
            .Should().Be("Not scheduled yet - a channel was found but the auto-scheduler has not booked it");
    }

    // The league's channel sits on a source that is full, while a second
    // source with room carries nothing for the event. The scheduler books
    // only the mapped channel, so the reason names the stream limit.
    [Fact]
    public async Task TwoSources_FullMappedSource_ReasonNamesStreamLimit()
    {
        using var db = Db();
        var full = Source(db, maxStreams: 1, id: 1);
        Source(db, maxStreams: 4, id: 2);
        var league = League(db);
        Event(db, league, Now.AddHours(3));
        var mapped = Channel(db, full, "ESPN");
        db.ChannelLeagueMappings.Add(new ChannelLeagueMapping
        {
            LeagueId = league.Id,
            ChannelId = mapped.Id,
            IsPreferred = true,
            Priority = 0,
        });
        // Another event holds the full source's only slot in the window.
        var holder = Event(db, league, Now.AddHours(3), title: "Fulham vs Chelsea");
        var holderChannel = Channel(db, full, "ESPN Two");
        db.DvrRecordings.Add(new DvrRecording
        {
            EventId = holder.Id,
            ChannelId = holderChannel.Id,
            Title = holder.Title,
            ScheduledStart = Now.AddHours(2),
            ScheduledEnd = Now.AddHours(5),
            Status = DvrRecordingStatus.Scheduled,
        });
        await db.SaveChangesAsync();

        var results = await ScanAsync(db);

        var item = results.Should().ContainSingle().Subject;
        item.Reason.Should().StartWith("Stream limit reached");
        item.Reason.Should().Contain("1 recording(s) hold the slots at that time");
    }

    // A slot whose stamp sits between two games of the same teams names
    // neither: the resolver makes the name doubtful, so the scheduler
    // will not book from it. The scan runs the scheduler's own check, so
    // the reason says no channel was found.
    [Fact]
    public async Task SlotBetweenTwoGames_ReasonSaysNoChannel()
    {
        using var db = Db();
        var source = Source(db);
        var league = League(db);
        Event(db, league, Now.AddHours(3));
        var rival = Event(db, league, Now.AddHours(4), title: "Everton vs Liverpool II");
        rival.Monitored = false;
        Channel(db, source, "Match Time | Everton vs Liverpool (2026-12-19 15:30)");
        await db.SaveChangesAsync();

        var results = await ScanAsync(db);

        var item = results.Should().ContainSingle().Subject;
        item.Title.Should().Be("Everton vs Liverpool");
        item.Reason.Should().Be("No channel found");
    }

    // The scheduler skips per-event name matching for an event without
    // two team names. The scan runs the scheduler's own check, so the
    // reason agrees.
    [Fact]
    public async Task EventWithoutTeamNames_ReasonSaysNoChannel()
    {
        using var db = Db();
        var source = Source(db);
        var league = League(db);
        Event(db, league, Now.AddHours(3), homeTeamName: null, awayTeamName: null);
        Channel(db, source, "Match Time | Everton vs Liverpool (2026-12-19 15:00)");
        await db.SaveChangesAsync();

        var results = await ScanAsync(db);

        results.Should().ContainSingle().Which.Reason.Should().Be("No channel found");
    }

    // A hand-edited config.xml can hold a window outside the 1-72 the
    // settings page saves. The scan clamps it, so the window matches the
    // number the settings page shows.
    [Theory]
    [InlineData(0, 0.5, 1)]
    [InlineData(100, 70, 1)]
    [InlineData(100, 80, 0)]
    public async Task OutOfRangeWarningHours_UsesTheClampedWindow(int hours, double eventHoursOut, int expected)
    {
        using var db = Db();
        Source(db);
        var league = League(db);
        Event(db, league, Now.AddHours(eventHoursOut));
        await db.SaveChangesAsync();

        (await ScanAsync(db, hours: hours)).Should().HaveCount(expected);
    }

    // Production runs on SQLite, where NULL <> 'Postponed' is unknown and
    // a null status would drop the row. The InMemory provider uses C#
    // semantics and cannot see it, so this test runs on SQLite.
    [Fact]
    public async Task NullStatusEvent_IsListed_OnSqlite()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<SportarrDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new SportarrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        db.IptvSources.Add(new IptvSource
        {
            Id = 1,
            Name = "Provider",
            Url = "http://m3u.test/playlist.m3u",
            Type = IptvSourceType.M3U,
            MaxStreams = 4,
            IsActive = true,
        });
        db.Leagues.Add(new League { Id = 5, Name = "English Premier League", Sport = "Soccer", EnableDvr = true });
        db.Events.Add(new Event
        {
            Title = "Everton vs Liverpool",
            Sport = "Soccer",
            LeagueId = 5,
            HomeTeamName = "Everton",
            AwayTeamName = "Liverpool",
            EventDate = Now.AddHours(3),
            Monitored = true,
            Status = null,
        });
        await db.SaveChangesAsync();

        var results = await ScanAsync(db);

        results.Should().ContainSingle().Which.Reason.Should().Be("No channel found");
    }
}
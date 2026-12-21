using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Sportarr.Api.Services;

/// <summary>
/// One monitored event that is about to start with no Scheduled or
/// Recording row, and the reason nothing will record it.
/// </summary>
public sealed record UnrecordedEvent(
    int EventId,
    string Title,
    string LeagueName,
    DateTime EventDate,
    string Reason);

/// <summary>
/// Finds monitored events whose start falls within a warning window and
/// that have no Scheduled or Recording row, and names the reason for
/// each. The DVR auto-scheduler's warning and the health check share
/// this scan, so both tell the same story.
/// </summary>
public static class DvrUnrecordedEventScan
{
    public static async Task<List<UnrecordedEvent>> ScanAsync(
        SportarrDbContext db, EventChannelResolverService resolver, int hoursAhead, string? configuredZone,
        DateTime nowUtc, CancellationToken ct, int maxConcurrentRecordings)
    {
        var results = new List<UnrecordedEvent>();

        // The settings page saves 1-72, but a hand-edited config.xml can
        // hold anything. The clamped window is the one used, and the one
        // the settings page shows.
        hoursAhead = Math.Clamp(hoursAhead, 1, 72);

        // With no active source nothing can record, so there is nothing
        // to warn about.
        if (!await db.IptvSources.AnyAsync(s => s.IsActive, ct))
        {
            return results;
        }

        var candidates = await db.Events
            .AsNoTracking()
            .Include(e => e.League)
            .Include(e => e.HomeTeam)
            .Include(e => e.AwayTeam)
            .Where(e => e.Monitored)
            .Where(e => e.League != null && e.League.EnableDvr)
            .Where(e => !e.HasFile)
            // A null status is a normal event. NULL <> 'Postponed' is
            // unknown in SQL and would drop those rows, so the null
            // check comes first.
            .Where(e => e.Status == null
                     || (e.Status != "Postponed" && e.Status != "postponed"
                         && e.Status != "Cancelled" && e.Status != "cancelled"
                         && e.Status != "Canceled" && e.Status != "canceled"))
            .Where(e => e.EventDate > nowUtc && e.EventDate <= nowUtc.AddHours(hoursAhead))
            .Where(e => !db.DvrRecordings.Any(r =>
                r.EventId == e.Id &&
                (r.Status == DvrRecordingStatus.Scheduled ||
                 r.Status == DvrRecordingStatus.Recording)))
            .ToListAsync(ct);

        if (candidates.Count == 0)
        {
            return results;
        }

        candidates.Sort((a, b) => a.EventDate.CompareTo(b.EventDate));

        // The league mapping uses the predicate of
        // IptvSourceService.GetPreferredChannelForLeagueAsync: a
        // priority of 0 or more, an enabled channel on an active source.
        // Each mapped channel's source says which source could carry
        // the event.
        var leagueIds = candidates.Select(e => e.LeagueId!.Value).Distinct().ToList();
        var leagueSources = (await db.ChannelLeagueMappings
            .Where(m => leagueIds.Contains(m.LeagueId)
                && m.Priority >= 0
                && m.Channel != null && m.Channel.IsEnabled
                && m.Channel.Source != null && m.Channel.Source.IsActive)
            .Select(m => new { m.LeagueId, SourceId = m.Channel!.SourceId })
            .Distinct()
            .ToListAsync(ct))
            .Select(m => (LeagueId: m.LeagueId, SourceId: m.SourceId))
            .ToList();
        var leaguesWithChannels = leagueSources.Select(m => m.LeagueId).ToHashSet();
        var teamsWithChannels = await DvrAutoSchedulerService.TeamsWithChannelsAsync(db, candidates, ct);
        var teamSources = await TeamChannelSourcesAsync(db, candidates, ct);

        // A channel named for the match is a channel too, so the reason
        // does not claim "No channel found" when one exists. The
        // scheduler's own check decides it, its team-name filter and the
        // resolver's confirmation included, so the two cannot drift.
        var unmapped = candidates
            .Where(e => !DvrAutoSchedulerService.HasMappedChannel(e, leaguesWithChannels, teamsWithChannels))
            .ToList();
        var perEventChannels = unmapped.Count > 0
            ? await DvrAutoSchedulerService.EventsWithEventChannelsAsync(db, resolver, unmapped, configuredZone, ct)
            : new Dictionary<int, HashSet<int>>();

        // A channel named for the match carries the event from its source
        // too, so the reason's carrier test counts those sources.
        var namedChannelIds = perEventChannels.Values.SelectMany(ids => ids).Distinct().ToList();
        var sourceByChannelId = namedChannelIds.Count == 0
            ? new Dictionary<int, int>()
            : (await db.IptvChannels
                .Where(c => namedChannelIds.Contains(c.Id))
                .Select(c => new { c.Id, c.SourceId })
                .ToListAsync(ct))
                .ToDictionary(c => c.Id, c => c.SourceId);
        var perEventSources = perEventChannels.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Select(id => sourceByChannelId[id]).ToHashSet());

        // The newest row of each event, for the cancelled and failed
        // reasons. A Completed or Imported newest row says nothing.
        var eventIds = candidates.Select(e => e.Id).ToList();
        var newestRows = (await db.DvrRecordings
            .Where(r => r.EventId != null && eventIds.Contains(r.EventId.Value))
            .Select(r => new { r.EventId, r.Status, r.ErrorMessage, r.Created, r.Id })
            .ToListAsync(ct))
            .Where(r => r.EventId != null)
            .GroupBy(r => r.EventId!.Value)
            .ToDictionary(g => g.Key, g =>
            {
                var last = g.OrderByDescending(r => r.Created).ThenByDescending(r => r.Id).First();
                return (last.Status, last.ErrorMessage);
            });

        // The bookings that hold stream slots, over the widest window
        // this scan covers, with the overlap test of
        // DvrRecordingService.EnforceConflictPolicyAsync. Each event's
        // own window is cut from these rows in memory.
        var unionStart = candidates.Min(e => e.EventDate);
        var unionEnd = candidates.Max(e => e.EventDate).AddHours(EpgSchedulingService.DefaultDurationHours);
        var bookings = (await db.DvrRecordings
            .Where(r => r.Status == DvrRecordingStatus.Scheduled || r.Status == DvrRecordingStatus.Recording)
            .Where(r => r.ScheduledStart.AddMinutes(-r.PrePadding) < unionEnd
                     && r.ScheduledEnd.AddMinutes(r.PostPadding) > unionStart)
            .Select(r => new { r.Channel!.SourceId, r.ScheduledStart, r.PrePadding, r.ScheduledEnd, r.PostPadding })
            .ToListAsync(ct))
            .Select(r => new SlotBooking(r.SourceId, r.ScheduledStart, r.PrePadding, r.ScheduledEnd, r.PostPadding))
            .ToList();
        var cappedSources = (await db.IptvSources
            .Where(s => s.IsActive && s.MaxStreams > 0)
            .Select(s => new { s.Id, s.MaxStreams })
            .ToListAsync(ct))
            .Select(s => new CappedSource(s.Id, s.MaxStreams))
            .ToList();

        foreach (var evt in candidates)
        {
            results.Add(new UnrecordedEvent(
                evt.Id, evt.Title, evt.League!.Name, evt.EventDate,
                ReasonFor(evt, leaguesWithChannels, teamsWithChannels, perEventSources,
                    newestRows, bookings, leagueSources, teamSources, cappedSources, maxConcurrentRecordings)));
        }

        return results;
    }

    /// <summary>
    /// The first reason that applies: the event lost its stream slot, a
    /// previous booking was cancelled or failed, no channel was found,
    /// the slots were full at the start time, or a channel was found but
    /// the auto-scheduler has not booked the event yet.
    /// </summary>
    private static string ReasonFor(
        Event evt,
        ISet<int> leaguesWithChannels, ISet<int> teamsWithChannels,
        IReadOnlyDictionary<int, HashSet<int>> perEventSources,
        IReadOnlyDictionary<int, (DvrRecordingStatus Status, string? ErrorMessage)> newestRows,
        IReadOnlyList<SlotBooking> bookings,
        IReadOnlyList<(int LeagueId, int SourceId)> leagueSources,
        IReadOnlyList<(int TeamId, int SourceId)> teamSources,
        IReadOnlyList<CappedSource> cappedSources,
        int maxConcurrentRecordings)
    {
        if (evt.PreemptedSearchPending)
        {
            return "Stream slot lost to a higher-priority recording";
        }

        if (newestRows.TryGetValue(evt.Id, out var last)
            && last.Status is DvrRecordingStatus.Cancelled or DvrRecordingStatus.Failed)
        {
            var reason = last.Status == DvrRecordingStatus.Cancelled
                ? "Previous recording was cancelled"
                : "Previous recording failed";
            return string.IsNullOrWhiteSpace(last.ErrorMessage) ? reason : $"{reason}: {last.ErrorMessage}";
        }

        if (!DvrAutoSchedulerService.HasMappedChannel(evt, leaguesWithChannels, teamsWithChannels)
            && !perEventSources.ContainsKey(evt.Id))
        {
            return "No channel found";
        }

        // The window a booking for this event would cover: the start
        // through the scheduler's default event length.
        var windowEnd = evt.EventDate.AddHours(EpgSchedulingService.DefaultDurationHours);
        var overlapping = bookings
            .Where(r => r.ScheduledStart.AddMinutes(-r.PrePadding) < windowEnd
                     && r.ScheduledEnd.AddMinutes(r.PostPadding) > evt.EventDate)
            .ToList();

        var globalFull = maxConcurrentRecordings > 0 && overlapping.Count >= maxConcurrentRecordings;

        // A source could carry the event when one of its channels is
        // mapped to the event's league or one of its teams, or is named
        // for the match. The cap refuses the booking only when every
        // source that could carry the event is capped and full. A
        // source with room, capped or not, can still record the event.
        var carriers = leagueSources.Where(m => m.LeagueId == evt.LeagueId).Select(m => m.SourceId)
            .Concat(teamSources.Where(m => m.TeamId == evt.HomeTeamId || m.TeamId == evt.AwayTeamId).Select(m => m.SourceId))
            .Concat(perEventSources.TryGetValue(evt.Id, out var namedSources) ? namedSources : Enumerable.Empty<int>())
            .Distinct()
            .ToList();
        var allCarriersFull = carriers.Count > 0 && carriers.All(sourceId =>
            cappedSources.FirstOrDefault(c => c.Id == sourceId) is { } cap
            && overlapping.Count(r => r.SourceId == sourceId) >= cap.MaxStreams);

        return globalFull || allCarriersFull
            ? $"Stream limit reached: {overlapping.Count} recording(s) hold the slots at that time"
            : "Not scheduled yet - a channel was found but the auto-scheduler has not booked it";
    }

    /// <summary>
    /// The sources of the teams' mapped channels, under the same
    /// predicate as DvrAutoSchedulerService.TeamsWithChannelsAsync.
    /// </summary>
    private static async Task<List<(int TeamId, int SourceId)>> TeamChannelSourcesAsync(
        SportarrDbContext db, IReadOnlyList<Event> candidates, CancellationToken ct)
    {
        var teamIds = candidates
            .SelectMany(e => new[] { e.HomeTeamId, e.AwayTeamId })
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();
        if (teamIds.Count == 0)
        {
            return new List<(int TeamId, int SourceId)>();
        }

        var rows = await db.ChannelTeamMappings
            .Where(m => teamIds.Contains(m.TeamId)
                && m.Channel != null && m.Channel.IsEnabled
                && m.Channel.Source != null && m.Channel.Source.IsActive)
            .Select(m => new { m.TeamId, SourceId = m.Channel!.SourceId })
            .Distinct()
            .ToListAsync(ct);
        return rows.Select(m => (TeamId: m.TeamId, SourceId: m.SourceId)).ToList();
    }

    private sealed record SlotBooking(int? SourceId, DateTime ScheduledStart, int PrePadding, DateTime ScheduledEnd, int PostPadding);

    private sealed record CappedSource(int Id, int MaxStreams);
}
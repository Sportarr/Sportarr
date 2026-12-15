using Sportarr.Api.Models;

namespace Sportarr.Api.Helpers;

/// <summary>
/// The per-league automatic acquisition windows (issue #281).
///
/// Retention decides which files the library keeps. Release publish age
/// decides which postings RSS sync considers new. Neither can say "stop
/// automatic acquisition of old events" per league. This gate answers that
/// for every automatic path: RSS and pushed releases, search, backlog,
/// regrab, delayed-release holds and automatic DVR. It measures event age,
/// not release publish age. Destructive retention is not an acquisition
/// policy, and nothing here deletes a file or changes monitoring.
///
/// A manual action is the user's own decision and never comes through here.
/// </summary>
public static class AutomaticAcquisitionPolicy
{
    /// <summary>
    /// A restrictive window cannot see which events a pack covers, so the
    /// pack is refused conservatively. Callers that hold rows with unknown
    /// pack provenance (a legacy PendingRelease with IsPack null) pass the
    /// pack flag as true.
    /// </summary>
    public const string PackCoverageRefusal = "pack coverage cannot be verified";

    /// <summary>
    /// The reason automatic acquisition must refuse this event, or null when
    /// it may proceed. <paramref name="hasFile"/> picks the side: an event
    /// without a file is a missing download, an event with a file is an
    /// upgrade. The two windows are independent.
    /// </summary>
    public static string? RefusalReason(League? league, DateTime eventDate, bool hasFile, DateTime nowUtc, bool isPack = false) =>
        RefusalReason(
            league?.AutomaticMissingEnabled ?? true,
            league?.AutomaticMissingMaxAgeDays ?? 0,
            league?.AutomaticUpgradeEnabled ?? true,
            league?.AutomaticUpgradeMaxAgeDays ?? 0,
            eventDate, hasFile, nowUtc, isPack);

    /// <summary>
    /// The same decision from the four league fields alone. The backlog pass
    /// loads only those columns, so it cannot hand over a League entity.
    /// </summary>
    public static string? RefusalReason(
        bool missingEnabled, int missingMaxAgeDays,
        bool upgradeEnabled, int upgradeMaxAgeDays,
        DateTime eventDate, bool hasFile, DateTime nowUtc, bool isPack = false)
    {
        var enabled = hasFile ? upgradeEnabled : missingEnabled;
        var maxAgeDays = hasFile ? upgradeMaxAgeDays : missingMaxAgeDays;

        // Whole days elapsed. The count truncates, so an event exactly at the
        // cutoff stays eligible when the clock moved between the caller's
        // event date and this read.
        if (maxAgeDays > 0 && (nowUtc - eventDate).Days > maxAgeDays)
        {
            return hasFile
                ? $"Event is outside the {maxAgeDays}-day automatic upgrade window"
                : $"Event is outside the {maxAgeDays}-day automatic missing downloads window";
        }

        // A restrictive policy is one switch off, or one window above 0. An
        // unlimited policy judges packs normally. An event outside a window
        // is already refused above, so a pack only reaches here when the
        // window lets the event through.
        if (isPack && (!enabled || maxAgeDays > 0))
            return PackCoverageRefusal;

        if (!enabled)
        {
            return hasFile
                ? "Automatic upgrade downloads are disabled for this league"
                : "Automatic missing downloads are disabled for this league";
        }

        return null;
    }
}

using System;
using System.Collections.Generic;
using System.Text.Json;
using Sportarr.Api.Models;

namespace Sportarr.Api.Helpers;

/// <summary>
/// Resolves the retention window a league's SessionTypeRetentionDays map
/// assigns to an event. The map holds type name to days; a mapped 0 keeps
/// the type forever, and a positive mapped value applies even when the
/// league window is 0. Types absent from the map get the league's own
/// RetentionDays, and an unclassifiable title gets it too.
/// </summary>
public static class SessionTypeRetentionResolver
{
    public static int? Resolve(League league, string? eventTitle)
    {
        if (string.IsNullOrWhiteSpace(league.SessionTypeRetentionDays) || string.IsNullOrWhiteSpace(eventTitle))
            return null;

        Dictionary<string, int>? map;
        try
        {
            map = JsonSerializer.Deserialize<Dictionary<string, int>>(league.SessionTypeRetentionDays);
        }
        catch (JsonException)
        {
            return null;
        }

        if (map == null || map.Count == 0)
            return null;

        var typeName = SessionTypeQualityResolver.ClassifyType(league, eventTitle);

        if (typeName == null)
            return null;

        // Case-insensitive lookup so a UI-sent key never misses on casing.
        foreach (var entry in map)
        {
            if (string.Equals(entry.Key, typeName, StringComparison.OrdinalIgnoreCase))
            {
                return entry.Value;
            }
        }

        return null;
    }

    public static int EffectiveDays(League league, string? eventTitle) =>
        Math.Max(0, Resolve(league, eventTitle) ?? league.RetentionDays);

    /// <summary>
    /// Turns blank or an empty object into null. Rejects JSON that is not an
    /// object of type name to integer, and rejects negative values.
    /// </summary>
    public static bool TryNormalize(string? raw, out string? normalized, out string? error)
    {
        normalized = null;
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
            return true;

        var trimmed = raw.Trim();
        if (trimmed == "{}")
            return true;

        Dictionary<string, int>? map;
        try
        {
            map = JsonSerializer.Deserialize<Dictionary<string, int>>(trimmed);
        }
        catch (JsonException)
        {
            error = "sessionTypeRetentionDays must be a JSON object of type name to integer days";
            return false;
        }

        if (map == null)
            return true;

        foreach (var entry in map)
        {
            if (entry.Value < 0)
            {
                error = "sessionTypeRetentionDays must not contain negative values";
                return false;
            }
        }

        normalized = trimmed;
        return true;
    }
}

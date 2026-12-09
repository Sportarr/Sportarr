using System.Text.RegularExpressions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Helpers;

public enum PartIdentityKind
{
    NotApplicable,
    ContextUnavailable,
    ExplicitPart,
    ExplicitFullEvent,
    UnsupportedExplicitPart,
    InferredPart,
    Unlabelled,
    CompleteEventLabel,
    UnsupportedLabel,
    Ambiguous
}

public sealed record PartIdentityResolution(PartIdentityKind Kind, EventPartInfo? Part = null);

public static class PartIdentityResolver
{
    private enum LabelScope { Any, Wwe, AewOrRoh, One }

    private sealed record Label(string Text, string[] Names, LabelScope Scope = LabelScope.Any)
    {
        public string[] Words { get; } = WordsIn(Text);
    }

    private sealed record LabelMatch(Label Label, int Start, int End);

    private static readonly Label[] Labels =
    {
        new("early prelims", new[] { "Early Prelims" }),
        new("early prelim", new[] { "Early Prelims" }),
        new("early preliminary", new[] { "Early Prelims" }),
        new("prelims", new[] { "Prelims" }),
        new("prelim", new[] { "Prelims" }),
        new("preliminary", new[] { "Prelims" }),
        new("main card", new[] { "Main Card", "Main Show" }),
        new("main show", new[] { "Main Show", "Main Card" }),
        new("post show", new[] { "Post Show" }),
        new("countdown", new[] { "Countdown" }),
        new("pre show", new[] { "Countdown" }),
        new("zero hour", new[] { "Countdown" }, LabelScope.AewOrRoh),
        new("buy in", new[] { "Countdown" }, LabelScope.AewOrRoh),
        new("kick off", new[] { "Countdown" }, LabelScope.Wwe),
        new("kickoff", new[] { "Countdown" }, LabelScope.Wwe),
        new("lead card", new[] { "Prelims" }, LabelScope.One)
    };

    // Weak aliases the detector names parts by too, but a bare token in a title
    // is not enough to infer the part identity of a file. They are recognized
    // only when listing every part a release names, which is what the
    // accept-any-monitored-part toggle reads. 'ppv' and 'mc' are left out:
    // both appear in titles whose strongest label is a pre-show part.
    private static readonly Label[] WeakLabels =
    {
        new("main event", new[] { "Main Card", "Main Show" }),
        new("undercard", new[] { "Prelims" })
    };

    private static readonly string[][] CompleteLabels = new[]
    {
        "full event", "complete event", "full card", "complete card", "full show", "complete show",
        "fullevent", "completeevent", "fullcard", "completecard"
    }.Select(WordsIn).ToArray();

    public static bool PartNamesMatch(string? left, string? right) =>
        EventPartDetector.PartNamesMatch(left, right);

    public static bool HasNamedPartLabel(string? sourceFileName)
    {
        var words = WordsIn(Basename(sourceFileName));
        return Labels.Any(label => FindStarts(words, label.Words).Any());
    }

    /// <summary>
    /// Distinct part names (e.g. "Prelims", "Main Card") that a release or file name
    /// names, honouring the same longest-label-wins rule and event-type definitions as
    /// the part analysis above. Returns an empty list when the text names no part.
    /// </summary>
    public static IReadOnlyList<string> NamedPartNames(
        string? source, string? sport, string? eventTitle, string? leagueName)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(sport) ||
            !EventPartDetector.IsFightingSport(sport))
            return [];

        var definitions = EventPartDetector.GetSegmentDefinitions(sport, eventTitle, leagueName)
            .Where(d => d.PartNumber > 0)
            .ToArray();
        if (definitions.Length == 0)
            return [];

        var words = WordsIn(source);
        if (words.Length == 0)
            return [];
        if (CompleteLabels.Any(label => FindStarts(words, label).Any()))
            return [];

        var matches = Labels.Concat(WeakLabels).SelectMany(label => FindStarts(words, label.Words)
            .Select(start => new LabelMatch(label, start, start + label.Words.Length)))
            .ToArray();

        // A longer label owns its words, even when the event supports both labels.
        var independent = matches.Where(match => !matches.Any(other =>
            other.Start <= match.Start && other.End >= match.End &&
            other.End - other.Start > match.End - match.Start)).ToArray();

        var names = new List<string>();
        foreach (var match in independent)
        {
            var definition = Allows(match.Label.Scope, leagueName ?? "")
                ? match.Label.Names.Select(name => definitions.FirstOrDefault(d => d.Name == name))
                    .FirstOrDefault(d => d != null)
                : null;
            if (definition != null &&
                !names.Any(n => string.Equals(n, definition.Name, StringComparison.OrdinalIgnoreCase)))
                names.Add(definition.Name);
        }
        return names;
    }

    /// <summary>
    /// The part a release fills when the accept-any-monitored-part toggle is on.
    /// A requested part the release matches is returned as-is. Otherwise every part
    /// is treated as monitored when the event and league leave monitored parts unset:
    /// the detected part when it exists, otherwise the first named part. With a
    /// monitored set, the detected part when monitored, otherwise the first monitored
    /// named part. Null when nothing monitored is named; the requested part falls back
    /// only when the caller allows it.
    /// </summary>
    public static string? MonitoredPartFill(Event? evt, string? releaseTitle, string? detected, string? requestedPart, bool fallbackToRequest)
    {
        if (evt == null || string.IsNullOrWhiteSpace(releaseTitle))
            return null;
        var sport = evt.Sport ?? string.Empty;
        var leagueName = evt.League?.Name;
        var named = NamedPartNames(releaseTitle, sport, evt.Title, leagueName);
        if (!string.IsNullOrEmpty(requestedPart) &&
            (EventPartDetector.PartNamesMatch(detected, requestedPart) ||
             named.Any(name => EventPartDetector.PartNamesMatch(name, requestedPart))))
            return requestedPart;
        var monitoredParts = evt.MonitoredParts ?? evt.League?.MonitoredParts;
        if (string.IsNullOrWhiteSpace(monitoredParts))
            return detected ?? named.FirstOrDefault() ?? (fallbackToRequest ? requestedPart : null);
        var monitored = monitoredParts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (detected != null && EventPartDetector.IsMonitored(monitored, detected))
            return detected;
        return named.FirstOrDefault(name => EventPartDetector.IsMonitored(monitored, name))
            ?? (fallbackToRequest ? requestedPart : null);
    }

    public static PartIdentityResolution Resolve(
        string? requestedPart,
        string? releaseTitle,
        string? sourceFileName,
        string? sport,
        string? eventTitle,
        string? leagueName,
        bool enableMultiPartEpisodes,
        bool isPack = false)
    {
        if (!enableMultiPartEpisodes || !EventPartDetector.IsFightingSport(sport ?? string.Empty))
            return new(PartIdentityKind.NotApplicable);

        if (string.IsNullOrWhiteSpace(eventTitle) || string.IsNullOrWhiteSpace(leagueName))
            return new(PartIdentityKind.ContextUnavailable);

        if (!EventPartDetector.EventUsesMultiPart(eventTitle, sport!, leagueName))
            return new(PartIdentityKind.NotApplicable);

        var definitions = EventPartDetector.GetSegmentDefinitions(sport!, eventTitle, leagueName)
            .Where(d => d.PartNumber > 0)
            .ToArray();
        if (definitions.Length == 0)
            return new(PartIdentityKind.NotApplicable);

        if (!string.IsNullOrWhiteSpace(requestedPart))
        {
            var normalized = string.Join(' ', WordsIn(requestedPart));
            if (normalized == "full event")
                return new(PartIdentityKind.ExplicitFullEvent);

            // Main Card and Main Show are one segment. Use the name this event defines.
            normalized = string.Join(' ', WordsIn(
                EventPartDetector.CanonicalPartName(requestedPart, definitions)));

            var requested = definitions.FirstOrDefault(d =>
                string.Join(' ', WordsIn(d.Name)) == normalized);
            return requested == null
                ? new(PartIdentityKind.UnsupportedExplicitPart)
                : new(PartIdentityKind.ExplicitPart, ToPartInfo(requested));
        }

        var fromFile = Analyze(Basename(sourceFileName), definitions, leagueName);
        if (isPack)
            return fromFile;

        var fromRelease = Analyze(releaseTitle, definitions, leagueName);
        if (fromRelease.Kind == PartIdentityKind.Unlabelled)
            return fromFile;
        if (fromRelease.Kind != PartIdentityKind.InferredPart)
            return fromRelease;

        if (fromFile.Kind == PartIdentityKind.Unlabelled)
            return fromRelease;
        if (fromFile.Kind == PartIdentityKind.InferredPart &&
            fromFile.Part!.SegmentName == fromRelease.Part!.SegmentName)
            return fromRelease;

        return new(PartIdentityKind.Ambiguous);
    }

    private static PartIdentityResolution Analyze(
        string? value, SegmentDefinition[] definitions, string leagueName)
    {
        var words = WordsIn(value);
        if (CompleteLabels.Any(label => FindStarts(words, label).Any()))
            return new(PartIdentityKind.CompleteEventLabel);

        var matches = Labels.SelectMany(label => FindStarts(words, label.Words)
            .Select(start => new LabelMatch(label, start, start + label.Words.Length)))
            .ToArray();

        // A longer label owns its words, even if this event does not support it.
        var independent = matches.Where(match => !matches.Any(other =>
            other.Start <= match.Start && other.End >= match.End &&
            other.End - other.Start > match.End - match.Start)).ToArray();
        if (independent.Length == 0)
            return new(PartIdentityKind.Unlabelled);

        var resolved = new List<SegmentDefinition>();
        var unsupported = false;
        foreach (var match in independent)
        {
            var definition = Allows(match.Label.Scope, leagueName)
                ? match.Label.Names.Select(name => definitions.FirstOrDefault(d => d.Name == name))
                    .FirstOrDefault(d => d != null)
                : null;
            if (definition == null)
                unsupported = true;
            else
                resolved.Add(definition);
        }

        var distinct = resolved.DistinctBy(d => d.PartNumber).ToArray();
        if (distinct.Length > 1 || (unsupported && distinct.Length > 0))
            return new(PartIdentityKind.Ambiguous);
        if (unsupported)
            return new(PartIdentityKind.UnsupportedLabel);
        return new(PartIdentityKind.InferredPart, ToPartInfo(distinct.Single()));
    }

    private static bool Allows(LabelScope scope, string leagueName)
    {
        var promotion = EventPartDetector.DetectWrestlingPromotion(leagueName);
        return scope switch
        {
            LabelScope.Any => true,
            LabelScope.Wwe => promotion == EventPartDetector.WrestlingPromotion.Wwe,
            LabelScope.AewOrRoh => promotion is EventPartDetector.WrestlingPromotion.Aew
                or EventPartDetector.WrestlingPromotion.Roh,
            LabelScope.One => leagueName.Equals("ONE", StringComparison.OrdinalIgnoreCase)
                || leagueName.Contains("ONE Championship", StringComparison.OrdinalIgnoreCase)
                || leagueName.Contains("ONE FC", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static IEnumerable<int> FindStarts(string[] words, string[] label)
    {
        for (var start = 0; start <= words.Length - label.Length; start++)
        {
            if (label.Select((word, offset) => word == words[start + offset]).All(equal => equal))
                yield return start;
        }
    }

    private static string[] WordsIn(string? value) => Regex.Matches(value ?? string.Empty, @"[\p{L}\p{N}]+")
        .Select(match => match.Value.ToLowerInvariant()).ToArray();

    private static string? Basename(string? filename)
    {
        if (filename == null)
            return null;
        return filename.Replace('\\', '/').Split('/').Last();
    }

    private static EventPartInfo ToPartInfo(SegmentDefinition definition) => new()
    {
        SegmentName = definition.Name,
        PartNumber = definition.PartNumber,
        PartSuffix = $"pt{definition.PartNumber}",
        SportCategory = "Fighting"
    };
}

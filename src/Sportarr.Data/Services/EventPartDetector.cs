using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Sportarr.Api.Models;

namespace Sportarr.Api.Services;

/// <summary>
/// Detects multi-part episodes for sports events
/// - Combat sports: Early Prelims, Prelims, Main Card, Post Show
/// Maps segments to Plex-compatible part numbers (pt1, pt2, pt3...)
///
/// NOTE: Motorsports do NOT use multi-part episodes. Each session (Practice, Qualifying, Race)
/// comes from Sportarr API as a separate event with its own ID, so they are individual episodes.
///
/// EVENT TYPE DETECTION:
/// UFC events have different structures based on event type:
/// - PPV (UFC 310, etc.): Early Prelims, Prelims, Main Card, Post Show
/// - Fight Night: Prelims, Main Card only (no Early Prelims)
/// - Fight Night releases typically use base name for Main Card (no "Main Card" label)
/// </summary>
public class EventPartDetector
{
    private readonly ILogger<EventPartDetector> _logger;

    private static readonly ConcurrentDictionary<(string Pattern, RegexOptions Options, string Culture), Regex>
        MotorsportRegexCache = new();

    private static bool IsMotorsportMatch(string input, string pattern, RegexOptions options = RegexOptions.None)
    {
        var key = (pattern, options, CultureInfo.CurrentCulture.Name);
        return MotorsportRegexCache.GetOrAdd(key,
            static entry => new Regex(entry.Pattern, entry.Options)).IsMatch(input);
    }

    /// <summary>
    /// UFC event types with different part structures
    /// </summary>
    public enum UfcEventType
    {
        /// <summary>Pay-Per-View events (UFC 310, etc.) - Full card structure</summary>
        PPV,
        /// <summary>Fight Night events - No Early Prelims, base name = Main Card</summary>
        FightNight,
        /// <summary>Contender Series (DWCS) - No parts, single episode per event</summary>
        ContenderSeries,
        /// <summary>Unknown/other UFC event type</summary>
        Other
    }

    public enum WweEventType
    {
        /// <summary>Premium Live Events (WrestleMania, Royal Rumble, etc.) - Countdown + Main Show</summary>
        PLE,
        /// <summary>Weekly shows (Raw, SmackDown, NXT, Main Event, Evolve) - Single episode</summary>
        Weekly,
        /// <summary>NXT special events (TakeOver, Deadline, Stand & Deliver) - Countdown + Main Show</summary>
        NxtSpecial,
        /// <summary>Saturday Night's Main Event specials - Single episode</summary>
        SNME,
        /// <summary>Unknown/other WWE event type</summary>
        Other
    }

    public enum AewEventType
    {
        /// <summary>AEW PPV (Revolution, Forbidden Door, All In, etc.) - Zero Hour + Main Show</summary>
        PPV,
        /// <summary>Weekly shows (Dynamite, Rampage, Collision) - Single episode</summary>
        Weekly,
        /// <summary>TV specials (Battle of the Belts, Anniversary, Title Tuesday) - Single episode</summary>
        Special,
        /// <summary>Unknown/other AEW event type</summary>
        Other
    }

    public enum RohEventType
    {
        /// <summary>ROH PPV (Death Before Dishonor, Final Battle, etc.) - Zero Hour + Main Show</summary>
        PPV,
        /// <summary>Weekly shows (ROH on HonorClub) - Single episode</summary>
        Weekly,
        /// <summary>Unknown/other ROH event type</summary>
        Other
    }

    /// <summary>Wrestling promotion identity for per-promotion event-type dispatch.</summary>
    public enum WrestlingPromotion
    {
        Wwe,
        Aew,
        Roh,
        Other
    }

    public enum OneEventType
    {
        /// <summary>Numbered events (ONE 170, ONE 171) - Lead Card + Main Card</summary>
        Numbered,
        /// <summary>Fight Night events (ONE Fight Night 26) - Lead Card + Main Card</summary>
        FightNight,
        /// <summary>Friday Fights / Lumpinee (ONE Friday Fights 145) - Single card, no parts</summary>
        FridayFights,
        /// <summary>Unknown/other ONE event type</summary>
        Other
    }

    // Fight card segment patterns (in priority order - most specific first to prevent mismatches)
    // These patterns are used to detect which part of a fight card a release contains
    // IMPORTANT: Patterns are tried in order, so "Early Prelims" must come before "Prelims"
    // NOTE: "Full Event" is NOT in this list - it's the default when no part is detected
    private static readonly List<CardSegment> FightingSegments = new()
    {
        new CardSegment("Early Prelims", 1, new[]
        {
            @"\b early [\s._-]* prelims? \b",       // "Early Prelims", "Early Prelim"
            @"\b early [\s._-]* preliminary \b",    // "Early Preliminary" (some releases use this format, e.g., "early.preliminary")
            @"\b early [\s._-]* card \b",           // "Early Card"
            @"\b ep \b",                             // "EP" abbreviation (common in some release groups)
        }),
        new CardSegment("Prelims", 2, new[]
        {
            // Negative lookbehind to exclude "Early Prelims/Preliminary", negative lookahead to exclude "Prelims Main"
            @"(?<! early [\s._-]*) \b prelims? \b (?![\s._-]* (main|ppv))",   // "Prelims", "Prelim" (but not "Early Prelims" or "Prelims Main")
            @"(?<! early [\s._-]*) \b preliminary \b",                         // "Preliminary" (full word, but not "Early Preliminary")
            @"\b prelim [\s._-]* card \b",                                     // "Prelim Card"
            @"\b undercard \b",                                                 // "Undercard" (some releases use this)
        }),
        new CardSegment("Main Card", 3, new[]
        {
            @"\b main [\s._-]* card \b",        // "Main Card"
            @"\b main [\s._-]* event \b",       // "Main Event"
            @"\b ppv \b",                        // "PPV" (pay-per-view)
            @"\b main [\s._-]* show \b",        // "Main Show"
            @"\b mc \b",                         // "MC" abbreviation
        }),
        new CardSegment("Post Show", 4, new[]
        {
            @"\b post [\s._-]* (show|fight|event) \b",  // "Post Show", "Post Fight", "Post Event"
            @"\b post [\s._-]* fight [\s._-]* show \b", // "Post Fight Show"
        }),

    };

    // Fight Night segments - subset of full segments (no Early Prelims)
    // Part numbers adjusted: Prelims=1, Main Card=2
    private static readonly List<CardSegment> FightNightSegments = new()
    {
        new CardSegment("Prelims", 1, new[]
        {
            @"(?<! early [\s._-]*) \b prelims? \b (?![\s._-]* (main|ppv))",
            @"(?<! early [\s._-]*) \b preliminary \b",  // "Preliminary" (full word)
            @"\b prelim [\s._-]* card \b",
            @"\b undercard \b",
        }),
        new CardSegment("Main Card", 2, new[]
        {
            @"\b main [\s._-]* card \b",
            @"\b main [\s._-]* event \b",
            @"\b ppv \b",
            @"\b main [\s._-]* show \b",
            @"\b mc \b",
        }),
    };

    // AEW PPV segments - mirror WWE PLE structure but with AEW's "Zero Hour"
    // / "Buy-In" pre-show naming. ROH PPVs follow the same 2-part pattern.
    private static readonly List<CardSegment> AewPpvSegments = new()
    {
        new CardSegment("Countdown", 1, new[]
        {
            @"\b zero [\s._-]* hour \b",            // "Zero Hour" (current branding)
            @"\b buy [\s._-]* in \b",                // "Buy-In" (legacy AEW pre-show)
            @"\b countdown \b",                      // Generic "Countdown" (shared with WWE PLE conventions)
            @"\b pre [\s._-]* show \b",              // "Pre-Show"
        }),
        new CardSegment("Main Show", 2, new[]
        {
            @"\b main [\s._-]* show \b",
            @"\b main [\s._-]* event \b",
            @"\b main [\s._-]* card \b",
            @"\b ppv \b",
        }),
    };

    // WWE PLE segments - simpler than UFC: just Countdown (pre-show) + Main Show
    // Night 1/Night 2 are separate events in the database, not parts
    private static readonly List<CardSegment> WwePleSegments = new()
    {
        new CardSegment("Countdown", 1, new[]
        {
            @"\b countdown \b",                     // "Countdown" (2024+ branding)
            @"\b kick [\s._-]* off \b",             // "Kickoff" (2013-2023 branding)
            @"\b pre [\s._-]* show \b",             // "Pre-Show", "Pre Show" (original branding)
        }),
        new CardSegment("Main Show", 2, new[]
        {
            @"\b main [\s._-]* show \b",            // "Main Show"
            @"\b main [\s._-]* event \b",           // "Main Event"
            @"\b main [\s._-]* card \b",            // "Main Card"
            @"\b ppv \b",                            // "PPV" (pay-per-view = the main show)
        }),
    };

    // ONE Championship segments - same 2-part structure as UFC Fight Nights
    // Lead Card (prelims) + Main Card. Friday Fights have no parts.
    private static readonly List<CardSegment> OneSegments = new()
    {
        new CardSegment("Prelims", 1, new[]
        {
            @"\b lead [\s._-]* card \b",            // "Lead Card" (ONE's preferred term)
            @"(?<! early [\s._-]*) \b prelims? \b (?![\s._-]* (main|ppv))",
            @"(?<! early [\s._-]*) \b preliminary \b",
            @"\b undercard \b",
        }),
        new CardSegment("Main Card", 2, new[]
        {
            @"\b main [\s._-]* card \b",
            @"\b main [\s._-]* event \b",
        }),
    };

    /// <summary>
    /// Special segment name for full/complete events (no part detected or user selected full event)
    /// This is NOT a multi-part segment - it represents the complete event in one file
    /// </summary>
    public const string FullEventSegmentName = "Full Event";

    /// <summary>
    /// Segment name for the optional post-event show (part 4 on UFC PPV cards).
    /// It is a bonus segment that is rarely released, so it must never block an
    /// event from being considered fully downloaded - otherwise a card whose actual
    /// fights (Early Prelims/Prelims/Main Card) are all present would sit in Wanted
    /// forever waiting on a Post Show that never appears.
    /// </summary>
    public const string PostShowSegmentName = "Post Show";

    /// <summary>
    /// Check if a part name represents a full event (no part)
    /// "Full Event" should be treated as null/no part in the database
    /// </summary>
    public static bool IsFullEvent(string? partName)
    {
        return string.IsNullOrEmpty(partName) ||
               partName.Equals(FullEventSegmentName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when the monitored parts of an event are only "Full Event".
    /// The event value overrides the league value. Such an event keeps one
    /// whole file and never splits into parts.
    /// </summary>
    public static bool IsFullEventOnly(string? eventMonitoredParts, string? leagueMonitoredParts)
    {
        var effective = eventMonitoredParts ?? leagueMonitoredParts;
        return effective != null
            && effective.Trim().Equals(FullEventSegmentName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when an event splits into parts. The multi-part setting must be
    /// on, and the event must not be set to "Full Event".
    /// </summary>
    public static bool UsesParts(bool enableMultiPartEpisodes, string? eventMonitoredParts, string? leagueMonitoredParts)
        => enableMultiPartEpisodes && !IsFullEventOnly(eventMonitoredParts, leagueMonitoredParts);

    /// <inheritdoc cref="UsesParts(bool, string?, string?)"/>
    public static bool UsesParts(bool enableMultiPartEpisodes, Event evt, League? league = null)
        => UsesParts(enableMultiPartEpisodes, evt.MonitoredParts, (league ?? evt.League)?.MonitoredParts);

    /// <summary>
    /// True when a file holds the whole event, not one part. The file editor
    /// can store the name "Full Event", so that name counts as whole too.
    /// </summary>
    public static bool IsWholeEventFile(EventFile file) =>
        (file.PartNumber is null or 0) && IsFullEvent(file.PartName);

    /// <summary>
    /// The PartsBeforeFullEvent value that stands for null (all parts).
    /// </summary>
    public const string AllPartsMarker = "*";

    /// <summary>
    /// A monitored-parts value and the value kept to undo "Full Event".
    /// </summary>
    public readonly record struct MonitoredPartsChange(string? MonitoredParts, string? PartsBeforeFullEvent);

    /// <summary>
    /// Change a monitored-parts value. Turning "Full Event" on keeps the earlier
    /// value. A restore request while "Full Event" is on brings that value back.
    /// Without a kept value, the requested value applies. Any other change
    /// forgets the kept value. A monitoring toggle (keepEarlierValue) is not a
    /// parts choice, so it keeps the kept value.
    /// </summary>
    public static MonitoredPartsChange ChangeMonitoredParts(
        string? current, string? partsBeforeFullEvent, string? requested, bool restorePrevious = false,
        bool keepEarlierValue = false)
    {
        var currentIsFullEvent = IsFullEventOnly(current, null);
        if (keepEarlierValue)
        {
            // A monitoring toggle keeps an event's own "Full Event" choice.
            if (currentIsFullEvent)
                return new(FullEventSegmentName, partsBeforeFullEvent);
            return IsFullEventOnly(requested, null) && !currentIsFullEvent && partsBeforeFullEvent == null
                ? new(FullEventSegmentName, current ?? AllPartsMarker)
                : new(requested, partsBeforeFullEvent);
        }

        if (restorePrevious && currentIsFullEvent && partsBeforeFullEvent != null)
            return new(DecodePartsBeforeFullEvent(partsBeforeFullEvent), null);

        if (IsFullEventOnly(requested, null))
        {
            // The stored value is always written as "Full Event".
            return currentIsFullEvent
                ? new(FullEventSegmentName, partsBeforeFullEvent)
                : new(FullEventSegmentName, current ?? AllPartsMarker);
        }

        return new(requested, null);
    }

    /// <summary>
    /// The monitored-parts value a kept PartsBeforeFullEvent value stands for.
    /// </summary>
    public static string? DecodePartsBeforeFullEvent(string partsBeforeFullEvent) =>
        partsBeforeFullEvent == AllPartsMarker ? null : partsBeforeFullEvent;

    /// <summary>
    /// True when two monitored-parts values name the same parts in any order.
    /// Null (all parts) only matches null.
    /// </summary>
    public static bool SameMonitoredParts(string? left, string? right)
    {
        if (left == null || right == null)
            return left == null && right == null;
        static HashSet<string> Names(string value) => value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Names(left).SetEquals(Names(right));
    }

    // Motorsport session types by league
    // These are used to filter which sessions a user wants to monitor
    // Each session is a separate event from Sportarr API (not multi-part episodes)
    private static readonly Dictionary<string, List<MotorsportSessionType>> MotorsportSessionsByLeague = new()
    {
        // Formula 1 sessions - F1 has a well-defined session structure
        // IMPORTANT: Most specific patterns MUST come first (first match wins)
        // Patterns support numeric (practice 1, fp1) and word-based (practice one) variations
        // Note: filenames like "practice.one" are converted to "practice one" before matching
        ["Formula 1"] = new List<MotorsportSessionType>
        {
            // Pre-season testing (most specific first - "Testing 2 Day 3" before "Testing 1 Day 1")
            // Matches: "Testing 2 Day 3", "Test Two Day Three", "Test.Two.Day.Three", etc.
            new("Testing 2 Day 3", new[] { @"\btest(ing)?\s*(2|two)[\s._-]*(day\s*)?(3|three)\b" }),
            new("Testing 2 Day 2", new[] { @"\btest(ing)?\s*(2|two)[\s._-]*(day\s*)?(2|two)\b" }),
            new("Testing 2 Day 1", new[] { @"\btest(ing)?\s*(2|two)[\s._-]*(day\s*)?(1|one)\b" }),
            new("Testing 1 Day 3", new[] { @"\btest(ing)?\s*(1|one)[\s._-]*(day\s*)?(3|three)\b" }),
            new("Testing 1 Day 2", new[] { @"\btest(ing)?\s*(1|one)[\s._-]*(day\s*)?(2|two)\b" }),
            new("Testing 1 Day 1", new[] { @"\btest(ing)?\s*(1|one)[\s._-]*(day\s*)?(1|one)\b" }),
            // Practice sessions (most specific first — bare "Practice" falls through to Practice 1)
            new("Practice 3", new[] { @"\b(free\s*)?practice\s*(3|three)\b", @"\bfp3\b" }),
            new("Practice 2", new[] { @"\b(free\s*)?practice\s*(2|two)\b", @"\bfp2\b" }),
            new("Practice 1", new[] { @"\b(free\s*)?practice\s*(1|one)?\b", @"\bfp1\b" }),  // Catches bare "Practice"
            // Sprint Qualifying MUST come before both Sprint and Qualifying
            new("Sprint Qualifying", new[] { @"\bsprint\s*(shootout|qualifying|quali)\b", @"\bsq\b", @"\bshootout\b" }),
            new("Sprint", new[] { @"(?<!qualifying\s)(?<!quali\s)(?<!shootout\s)\bsprint\b(?!\s*(shootout|qualifying|quali))" }),
            // Qualifying with negative lookbehind to exclude "Sprint Qualifying"
            new("Qualifying", new[] { @"(?<!sprint[\s._-]?)\b(shootout|qualifying|quali)\b(?!\s*(sprint))" }),
            // Race: "grand prix" and "gp" appear in ALL F1 releases — lookahead rejects when session keyword follows
            new("Race", new[] { @"(?<!practice\s)(?<!sprint\s)(?<!qualifying\s)(?<!quali\s)(?<!shootout\s)\brace\b", @"\bgrand\s*prix\b(?!.*(practice|qualifying|quali|sprint|shootout|fp[123]|warm\s*up))", @"\bgp\b(?!\s*of\b)(?!.*(practice|qualifying|quali|sprint|shootout|fp[123]|warm\s*up))" }),
        },

        // F1 Academy — same session structure as Formula 1 but separate league (TheSportsDB league 5382)
        // Needed as its own entry because GetMotorsportSessionTypes uses leagueName.Contains(kvp.Key)
        ["F1 Academy"] = new List<MotorsportSessionType>
        {
            // Practice sessions (most specific first — bare "Practice" falls through to Practice 1)
            new("Practice 3", new[] { @"\b(free\s*)?practice\s*(3|three)\b", @"\bfp3\b" }),
            new("Practice 2", new[] { @"\b(free\s*)?practice\s*(2|two)\b", @"\bfp2\b" }),
            new("Practice 1", new[] { @"\b(free\s*)?practice\s*(1|one)?\b", @"\bfp1\b" }),
            new("Qualifying", new[] { @"(?<!sprint[\s._-]?)\b(shootout|qualifying|quali)\b(?!\s*(sprint))" }),
            new("Race", new[] { @"(?<!practice\s)(?<!sprint\s)(?<!qualifying\s)(?<!quali\s)(?<!shootout\s)\brace\b", @"\bgrand\s*prix\b(?!.*(practice|qualifying|quali|sprint|shootout|fp[123]|warm\s*up))", @"\bgp\b(?!\s*of\b)(?!.*(practice|qualifying|quali|sprint|shootout|fp[123]|warm\s*up))" }),
        },

        // British Superbike — a round runs two or three numbered races over the
        // weekend, so the numbered entries must come before the bare Race one
        // or every race matches the first event of the round. Keyed on the
        // words the league name can carry, since the lookup below is a
        // Contains test and the metadata source uses the sponsored name.
        ["British Superbike"] = new List<MotorsportSessionType>
        {
            new("Practice 3", new[] { @"\b(free\s*)?practice\s*(3|three)\b", @"\bfp3\b" }),
            new("Practice 2", new[] { @"\b(free\s*)?practice\s*(2|two)\b", @"\bfp2\b" }),
            new("Practice 1", new[] { @"\b(free\s*)?practice\s*(1|one)?\b", @"\bfp1\b" }),
            new("Warm Up", new[] { @"\bwarm\s*up\b" }),
            new("Sprint", new[] { @"(?<!qualifying\s)(?<!quali\s)\bsprint\b(?!\s*(qualifying|quali))" }),
            new("Qualifying", new[] { @"(?<!sprint[\s._-]?)\b(shootout|qualif(ying|ier)|quali)\b(?!\s*(sprint))" }),
            // Numbered races first. The ordinal must follow "race" so that
            // whole-day coverage ("Day One") never claims a single race.
            new("Race 1", new[] { @"\brace\s*(1|one)\b" }),
            new("Race 2", new[] { @"\brace\s*(2|two)\b" }),
            new("Race 3", new[] { @"\brace\s*(3|three)\b" }),
            new("Race", new[] { @"(?<!practice\s)(?<!sprint\s)(?<!qualifying\s)(?<!quali\s)(?<!shootout\s)\brace\b" }),
        },

        // MotoGP sessions - Similar structure to F1 but with different terminology
        // IMPORTANT: Most specific patterns MUST come first (first match wins)
        // MotoGP has separate Qualifying 1 and Qualifying 2 events
        ["MotoGP"] = new List<MotorsportSessionType>
        {
            // Shakedown tests (most specific first - before generic "Test")
            new("Shakedown Test 1", new[] { @"\bshakedown[\s._-]*test[\s._-]*(1|one)\b", @"\bshakedown[\s._-]*day[\s._-]*(1|one)\b" }),
            new("Shakedown Test 2", new[] { @"\bshakedown[\s._-]*test[\s._-]*(2|two)\b", @"\bshakedown[\s._-]*day[\s._-]*(2|two)\b" }),
            new("Shakedown Test 3", new[] { @"\bshakedown[\s._-]*test[\s._-]*(3|three)\b", @"\bshakedown[\s._-]*day[\s._-]*(3|three)\b" }),
            // Generic tests (with negative lookbehind for "shakedown")
            new("Test 1", new[] { @"(?<!shakedown[\s._-]?)(?<!pre[\s._-]?season[\s._-]?)\btest[\s._-]*(1|one)\b", @"\btest[\s._-]*day[\s._-]*(1|one)\b", @"\btest[\s._-]*pt[\s._-]*1\b" }),
            new("Test 2", new[] { @"(?<!shakedown[\s._-]?)(?<!pre[\s._-]?season[\s._-]?)\btest[\s._-]*(2|two)\b", @"\btest[\s._-]*day[\s._-]*(2|two)\b", @"\btest[\s._-]*pt[\s._-]*2\b" }),
            new("Test 3", new[] { @"(?<!shakedown[\s._-]?)(?<!pre[\s._-]?season[\s._-]?)\btest[\s._-]*(3|three)\b", @"\btest[\s._-]*day[\s._-]*(3|three)\b", @"\btest[\s._-]*pt[\s._-]*3\b" }),
            // MotoGP runs a Practice session apart from FP1
            new("Practice 3", new[] { @"\b(free\s*)?practice\s*(3|three)\b", @"\bfp3\b" }),
            new("Practice 2", new[] { @"\b(free\s*)?practice\s*(2|two)\b", @"\bfp2\b" }),
            new("Practice 1", new[] { @"\b(free\s*)?practice\s*(1|one)\b", @"\bfree\s*practice\b", @"\bfp1\b" }),
            new("Practice", new[] { @"\bpractice\b" }),
            new("Warm Up", new[] { @"\bwarm\s*up\b" }),
            // Sprint MUST come before Qualifying (Sprint already has negative lookahead)
            new("Sprint", new[] { @"(?<!qualifying\s)(?<!quali\s)\bsprint\b(?!\s*(qualifying|quali))" }),
            // Qualifying 1/2 (specific before catch-all) — covers "qualifying", "qualifier", "quali" variants
            new("Qualifying 1", new[] { @"(?<!sprint[\s._-]?)\bqualif(ying|ier)\s*(1|one)\b", @"(?<!sprint[\s._-]?)\bqualif(ying|ier)[\s._-]*pt[\s._-]*1\b", @"(?<!sprint[\s._-]?)\bqualif(ying|ier)[\s._-]*day[\s._-]*(1|one)\b", @"\bq1\b" }),
            new("Qualifying 2", new[] { @"(?<!sprint[\s._-]?)\bqualif(ying|ier)\s*(2|two)\b", @"(?<!sprint[\s._-]?)\bqualif(ying|ier)[\s._-]*pt[\s._-]*2\b", @"(?<!sprint[\s._-]?)\bqualif(ying|ier)[\s._-]*day[\s._-]*(2|two)\b", @"\bq2\b" }),
            // Catch-all Qualifying for combined Q1+Q2 releases (mismatches both Q1/Q2 events → hard rejected)
            new("Qualifying", new[] { @"(?<!sprint[\s._-]?)\bqualif(ying|ier)\b", @"(?<!sprint[\s._-]?)\bquali\b" }),
            // Race: lookaheads prevent "Grand Prix Practice" from matching as Race
            new("Race", new[] { @"(?<!practice\s)(?<!sprint\s)(?<!qualifying\s)(?<!quali\s)(?<!shootout\s)\brace\b", @"\bgrand\s*prix\b(?!.*(practice|qualifying|quali|sprint|shootout|fp[123]|warm\s*up))", @"\bgp\b(?!\s*of\b)(?!.*(practice|qualifying|quali|sprint|shootout|fp[123]|warm\s*up))" }),
        },

        // IndyCar names no session for its race. Every other session appends
        // one to the event's own name, so the weekend reads
        // "Firestone Grand Prix of St. Petersburg Practice 1", then
        // "... Qualifying", then plain "Firestone Grand Prix of St.
        // Petersburg" for the race itself. That is the opposite of Formula 1,
        // where the race names itself and the sessions are the exception, so
        // there is no pattern here that recognises a race. It is read as
        // whatever is left, through MotorsportDefaultSessionByLeague below.
        //
        // Patterns come from the 2026 calendar. The Indianapolis 500 is the
        // outlier: practices run past number three, qualifying runs over three
        // rounds, and Fast Friday is its own thing.
        ["IndyCar"] = new List<MotorsportSessionType>
        {
            new("Practice 1", new[] { @"\bpractice\s*(1|one)\b" }),
            new("Practice 2", new[] { @"\bpractice\s*(2|two)\b" }),
            new("Practice 3", new[] { @"\bpractice\s*(3|three)\b" }),
            // Indianapolis 500 qualifying weekend, before the general
            // "practice" catch-all so it is not swallowed by it.
            new("Fast Friday", new[] { @"\bfast\s*friday\b" }),
            // Anything else calling itself practice: the bare word, the
            // numbers above three that only the Indianapolis 500 runs, and
            // "Final Practice" with it. A release saying "Final Practice" is
            // read as plain practice, so a label of its own would reject it.
            new("Practice", new[] { @"\bpractice\b" }),
            // The Indianapolis 500 runs three rounds of qualifying, but a
            // release naming a round is read as plain qualifying by the
            // filename parser, so keeping the rounds apart here would reject
            // the very release that belongs to the event.
            new("Qualifying", new[] { @"\bqualif(ying|ications?|ier)?\b", @"\bquali\b" }),
            new("Warm Up", new[] { @"\bwarm\s*up\b" }),
            // Milwaukee runs two races on one weekend, written "Race #1".
            // They share one label for the same reason as qualifying above.
            new("Race", new[] { @"\brace\b" }),
        },

        // WEC. Sessions name themselves and the race does not, the same shape
        // as IndyCar, so the race is read as whatever is left. Qualifying and
        // Hyperpole are run per class ("Qualifying - LMGT3"), which is a
        // different axis from the session and is not split out here.
        ["WEC"] = new List<MotorsportSessionType>
        {
            new("Practice 1", new[] { @"\b(free\s*)?practice\s*(1|one)\b", @"\bfp1\b" }),
            new("Practice 2", new[] { @"\b(free\s*)?practice\s*(2|two)\b", @"\bfp2\b" }),
            new("Practice 3", new[] { @"\b(free\s*)?practice\s*(3|three)\b", @"\bfp3\b" }),
            // Hyperpole is WEC's pole shootout. It comes before qualifying
            // because an event can be titled "Hyperpole Qualifying".
            new("Hyperpole", new[] { @"\bhyperpole\b" }),
            new("Qualifying", new[] { @"\bqualif(ying|ier)?\b", @"\bquali\b" }),
            // Listed so the selector can offer it. WEC titles never carry the
            // word, so it is the default below that actually reads a race.
            new("Race", new[] { @"\brace\b" }),
        },

        // Formula E. Sessions name themselves; the race is the E Prix itself,
        // so it is read as whatever is left. The note left in 2025 that this
        // series published nothing but races no longer holds: the calendar
        // carries free practice and qualifying for every round.
        ["Formula E"] = new List<MotorsportSessionType>
        {
            new("Practice 1", new[] { @"\b(free\s*)?practice\s*(1|one)\b", @"\bfp1\b" }),
            new("Practice 2", new[] { @"\b(free\s*)?practice\s*(2|two)\b", @"\bfp2\b" }),
            new("Practice 3", new[] { @"\b(free\s*)?practice\s*(3|three)\b", @"\bfp3\b" }),
            new("Practice", new[] { @"\bpractice\b" }),
            // "Duels" was the name for the knockout rounds in earlier seasons.
            new("Qualifying", new[] { @"\bqualif(ying|ier)?\b", @"\bquali\b", @"\bduels?\b" }),
            // Listed so the selector can offer it. The race is the E Prix
            // itself, which the default below reads.
            new("Race", new[] { @"\brace\b" }),
        },

        // NASCAR support sessions name themselves, while the race uses its
        // sponsor title. The default below identifies that unnamed race.
        ["NASCAR"] = new List<MotorsportSessionType>
        {
            new("Practice 2", new[] { @"\b(final\s*|free\s*)?practice\s*(2|two)\b", @"\bfp2\b" }),
            new("Practice 1", new[] { @"\b(final\s*|free\s*)?practice\s*(1|one)?\b", @"\bfp1\b" }),
            new("Qualifying", new[] { @"\bqualif(ying|ier)?\b", @"\bquali\b" }),
            new("Race", new[] { @"\brace\b" }),
        },

        // Supercars. Every event names a session, so nothing is left for a
        // race to be read from and there is no default below. Races are
        // numbered across the whole season and reach the forties, so they
        // share one label rather than becoming forty entries in the selector.
        ["Supercars"] = new List<MotorsportSessionType>
        {
            new("Practice 1", new[] { @"\bpractice\s*(1|one)\b" }),
            new("Practice 2", new[] { @"\bpractice\s*(2|two)\b" }),
            new("Practice 3", new[] { @"\bpractice\s*(3|three)\b" }),
            new("Practice", new[] { @"\bpractice\b" }),
            // The top ten shootout is Supercars' pole session, and "shootout"
            // is the word the release parser reads it by. It comes before
            // qualifying so the shootout is not read as ordinary qualifying.
            new("Shootout", new[] { @"\bshootout\b", @"\btop\s*(10|ten)\b" }),
            new("Qualifying", new[] { @"\bqualif(ying|ier)?\b", @"\bquali\b" }),
            new("Warm Up", new[] { @"\bwarm\s*up\b" }),
            new("Race", new[] { @"\brace\b" }),
        },

        // World Supersport. A round is one practice, a Superpole and two
        // races, and every event names its session. The two races share one
        // label because a release naming a race number is read as a plain
        // race, so splitting them would reject the release that belongs here.
        ["WorldSSP"] = new List<MotorsportSessionType>
        {
            new("Practice", new[] { @"\b(free\s*)?practice\b" }),
            // Superpole is this series' qualifying session.
            new("Superpole", new[] { @"\bsuperpole\b" }),
            new("Warm Up", new[] { @"\bwarm\s*up\b" }),
            new("Race", new[] { @"\brace\b" }),
        },
    };

    public EventPartDetector(ILogger<EventPartDetector> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Detect UFC event type from event title
    /// - ContenderSeries: "Dana White's Contender Series", "DWCS" - single episode, no parts
    /// - PPV: "UFC 310", "UFC 309", etc. (numbered PPV events)
    /// - Fight Night: "UFC Fight Night 262", "UFC Fight Night: Name vs Name", a TUF finale, etc.
    /// - Other: Any other UFC-related event
    /// </summary>
    public static UfcEventType DetectUfcEventType(string? eventTitle)
    {
        if (string.IsNullOrEmpty(eventTitle))
            return UfcEventType.Other;

        // Clean title: replace dots, underscores, dashes with spaces for pattern matching
        var title = eventTitle.Replace('.', ' ').Replace('_', ' ').Replace('-', ' ').ToUpperInvariant();

        // Check for Contender Series first (single episode, no parts)
        if (Regex.IsMatch(title, @"\bCONTENDER\s*SERIES\b", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(title, @"\bDWCS\b", RegexOptions.IgnoreCase))
            return UfcEventType.ContenderSeries;

        // Check for Fight Night (more specific than PPV)
        if (Regex.IsMatch(title, @"\bUFC\s*FIGHT\s*NIGHT\b", RegexOptions.IgnoreCase))
            return UfcEventType.FightNight;

        // An Ultimate Fighter finale is a fight card, so the monitor filter
        // groups it with Fight Night. A weekly episode of the show is not.
        if (IsTufFinale(title))
            return UfcEventType.FightNight;

        // Check for numbered PPV events (UFC 310, UFC 309, etc.)
        if (Regex.IsMatch(title, @"\bUFC\s*\d{1,3}\b", RegexOptions.IgnoreCase))
            return UfcEventType.PPV;

        // Check for UFC on ESPN/ABC/Fox events (these are typically like Fight Nights)
        if (Regex.IsMatch(title, @"\bUFC\s+ON\s+(ESPN|ABC|FOX)\b", RegexOptions.IgnoreCase))
            return UfcEventType.FightNight;

        return UfcEventType.Other;
    }

    // A TUF finale, such as "The Ultimate Fighter 28 Finale". An episode
    // tag such as S28E14 marks a weekly show, even a season finale.
    private static bool IsTufFinale(string? eventTitle)
    {
        if (string.IsNullOrEmpty(eventTitle))
            return false;
        var title = eventTitle.Replace('.', ' ').Replace('_', ' ').Replace('-', ' ');
        return Regex.IsMatch(title, @"\b(ULTIMATE\s*FIGHTER|TUF)\b.*\bFINALE\b", RegexOptions.IgnoreCase) &&
               !Regex.IsMatch(title, @"\bS\d+\s*E\d+\b", RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// Detect WWE event type from event title
    /// </summary>
    public static WweEventType DetectWweEventType(string? eventTitle)
    {
        if (string.IsNullOrEmpty(eventTitle))
            return WweEventType.Other;

        var title = eventTitle.Replace('.', ' ').Replace('_', ' ').Replace('-', ' ');

        // Weekly shows
        if (Regex.IsMatch(title, @"\b(Raw|Monday\s+Night\s+Raw)\b", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(title, @"\b(SmackDown|Friday\s+Night\s+SmackDown)\b", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(title, @"\bNXT\b(?!\s*(TakeOver|Deadline|Stand|Battleground|Heatwave|Halloween|No\s+Mercy|Vengeance))", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(title, @"\bMain\s+Event\b", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(title, @"\bEvolve\b", RegexOptions.IgnoreCase))
            return WweEventType.Weekly;

        // Saturday Night's Main Event
        if (Regex.IsMatch(title, @"\bSaturday\s+Night.*Main\s+Event\b", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(title, @"\bSNME\b", RegexOptions.IgnoreCase))
            return WweEventType.SNME;

        // NXT specials
        if (Regex.IsMatch(title, @"\bNXT\s+(TakeOver|Deadline|Stand\s+(&|and)\s+Deliver|Battleground|Heatwave|Halloween\s+Havoc|No\s+Mercy|Vengeance\s+Day)\b", RegexOptions.IgnoreCase))
            return WweEventType.NxtSpecial;

        // Default to PLE for any other WWE event (WrestleMania, Royal Rumble, etc.)
        return WweEventType.PLE;
    }

    /// <summary>
    /// Detect ONE Championship event type from event title
    /// </summary>
    public static OneEventType DetectOneEventType(string? eventTitle)
    {
        if (string.IsNullOrEmpty(eventTitle))
            return OneEventType.Other;

        var title = eventTitle.Replace('.', ' ').Replace('_', ' ').Replace('-', ' ');

        // Friday Fights / Lumpinee (single card, no parts)
        if (Regex.IsMatch(title, @"\bFriday\s+Fights?\b", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(title, @"\bLumpinee\b", RegexOptions.IgnoreCase))
            return OneEventType.FridayFights;

        // Fight Night
        if (Regex.IsMatch(title, @"\bONE\s+Fight\s+Night\b", RegexOptions.IgnoreCase))
            return OneEventType.FightNight;

        // Numbered events (ONE 170, ONE Championship 171)
        if (Regex.IsMatch(title, @"\bONE\s+\d{1,3}\b", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(title, @"\bONE\s+Championship\s+\d{1,3}\b", RegexOptions.IgnoreCase))
            return OneEventType.Numbered;

        return OneEventType.Other;
    }

    /// <summary>
    /// Check if this is a Fight Night style event (base name = Main Card, unmarked releases assumed Main Card)
    /// </summary>
    public static bool IsFightNightStyleEvent(string? eventTitle, string? leagueName)
    {
        // UFC Fight Night. A TUF finale counts as Fight Night for monitoring,
        // but its card had early prelims, so it keeps the full card parts.
        if (DetectUfcEventType(eventTitle) == UfcEventType.FightNight && !IsTufFinale(eventTitle))
            return true;

        // ONE Championship numbered and Fight Night events (2-part: Lead Card + Main Card)
        if (IsOneChampionship(leagueName))
        {
            var oneType = DetectOneEventType(eventTitle);
            return oneType == OneEventType.Numbered || oneType == OneEventType.FightNight;
        }

        // Wrestling PPVs (2-part: pre-show + main show, unmarked = main show)
        switch (DetectWrestlingPromotion(leagueName))
        {
            case WrestlingPromotion.Wwe:
                var wweType = DetectWweEventType(eventTitle);
                return wweType == WweEventType.PLE || wweType == WweEventType.NxtSpecial;
            case WrestlingPromotion.Aew:
                return DetectAewEventType(eventTitle) == AewEventType.PPV;
            case WrestlingPromotion.Roh:
                return DetectRohEventType(eventTitle) == RohEventType.PPV;
        }

        return false;
    }

    /// <summary>Check if league is any tracked wrestling promotion</summary>
    private static bool IsWrestling(string? leagueName)
    {
        return DetectWrestlingPromotion(leagueName) != WrestlingPromotion.Other;
    }

    /// <summary>
    /// Identify which wrestling promotion a league belongs to so the
    /// event-type lists, regex detectors, and multi-part segment maps can
    /// dispatch off the right brand. Each promotion has its own show
    /// names — AEW Dynamite is not WWE Raw, ROH Final Battle is not WWE
    /// WrestleMania — and routing a non-WWE event through WWE's regex
    /// silently mis-categorises everything as a "PLE".
    /// </summary>
    public static WrestlingPromotion DetectWrestlingPromotion(string? leagueName)
    {
        if (string.IsNullOrEmpty(leagueName)) return WrestlingPromotion.Other;
        // Check ROH before AEW: "Ring of Honor" leagues sometimes carry
        // the parent company name. Specific brand wins over the umbrella.
        if (leagueName.Contains("Ring of Honor", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(leagueName, @"\bROH\b", RegexOptions.IgnoreCase))
            return WrestlingPromotion.Roh;
        if (leagueName.Contains("AEW", StringComparison.OrdinalIgnoreCase) ||
            leagueName.Contains("All Elite Wrestling", StringComparison.OrdinalIgnoreCase))
            return WrestlingPromotion.Aew;
        if (leagueName.Contains("WWE", StringComparison.OrdinalIgnoreCase) ||
            leagueName.Contains("World Wrestling Entertainment", StringComparison.OrdinalIgnoreCase))
            return WrestlingPromotion.Wwe;
        return WrestlingPromotion.Other;
    }

    /// <summary>
    /// Detect AEW event type from event title. AEW PPVs use named brands
    /// (Revolution, Double or Nothing, etc.); weekly shows are Dynamite /
    /// Rampage / Collision; specials are Battle of the Belts and themed
    /// Dynamite episodes (Anniversary, Holiday Bash, Title Tuesday).
    /// </summary>
    public static AewEventType DetectAewEventType(string? eventTitle)
    {
        if (string.IsNullOrEmpty(eventTitle))
            return AewEventType.Other;

        var title = eventTitle.Replace('.', ' ').Replace('_', ' ').Replace('-', ' ');

        // Weekly shows
        if (Regex.IsMatch(title, @"\b(Dynamite|Rampage|Collision)\b", RegexOptions.IgnoreCase))
            return AewEventType.Weekly;

        // Specials — themed weekly episodes + Battle of the Belts
        if (Regex.IsMatch(title, @"\bBattle\s+of\s+the\s+Belts\b", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(title, @"\bAnniversary\b", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(title, @"\bHoliday\s+Bash\b", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(title, @"\bTitle\s+Tuesday\b", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(title, @"\bNew\s+Year.?s\s+Smash\b", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(title, @"\bWinter\s+Is\s+Coming\b", RegexOptions.IgnoreCase))
            return AewEventType.Special;

        // PPVs — named brands. Grand Slam is grouped with PPVs even though
        // it sometimes ships as a Dynamite/Collision special, because
        // release groups treat it as a PPV in their naming convention.
        if (Regex.IsMatch(title, @"\b(Revolution|Double\s+or\s+Nothing|Forbidden\s+Door|All\s+In|All\s+Out|Full\s+Gear|WrestleDream|Worlds\s+End|Grand\s+Slam)\b", RegexOptions.IgnoreCase))
            return AewEventType.PPV;

        return AewEventType.Other;
    }

    /// <summary>
    /// Detect ROH event type from event title. ROH PPVs are named brands
    /// (Death Before Dishonor, Final Battle, etc.); weekly content airs
    /// as "ROH on HonorClub".
    /// </summary>
    public static RohEventType DetectRohEventType(string? eventTitle)
    {
        if (string.IsNullOrEmpty(eventTitle))
            return RohEventType.Other;

        var title = eventTitle.Replace('.', ' ').Replace('_', ' ').Replace('-', ' ');

        if (Regex.IsMatch(title, @"\bROH\s+on\s+HonorClub\b", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(title, @"\bHonorClub\b", RegexOptions.IgnoreCase))
            return RohEventType.Weekly;

        if (Regex.IsMatch(title, @"\b(Death\s+Before\s+Dishonor|Final\s+Battle|Supercard\s+of\s+Honor|Best\s+in\s+the\s+World)\b", RegexOptions.IgnoreCase))
            return RohEventType.PPV;

        return RohEventType.Other;
    }

    /// <summary>Check if league is ONE Championship</summary>
    private static bool IsOneChampionship(string? leagueName)
    {
        if (string.IsNullOrEmpty(leagueName)) return false;
        return string.Equals(leagueName, "ONE", StringComparison.OrdinalIgnoreCase) ||
               leagueName.Contains("ONE Championship", StringComparison.OrdinalIgnoreCase) ||
               leagueName.Contains("ONE FC", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Check if this is a Contender Series style event (no parts - single episode)
    /// DWCS episodes are released as single files, not split into prelims/main card
    /// </summary>
    public static bool IsContenderSeriesStyleEvent(string? eventTitle, string? leagueName)
    {
        return DetectUfcEventType(eventTitle) == UfcEventType.ContenderSeries;
    }

    /// <summary>
    /// Check if this event type uses multi-part episodes
    /// Returns false for Contender Series (single episode) and non-fighting sports
    /// </summary>
    public static bool EventUsesMultiPart(string? eventTitle, string sport, string? leagueName = null)
    {
        // Non-fighting sports don't use multi-part
        if (!IsFightingSport(sport))
            return false;

        if (leagueName?.Equals("ACA", StringComparison.OrdinalIgnoreCase) == true)
            return false;

        // UFC Contender Series: single episode, no parts
        if (DetectUfcEventType(eventTitle) == UfcEventType.ContenderSeries)
            return false;

        // Wrestling — only multi-show PPV/PLE events use parts; weekly
        // shows and TV specials are single episodes. Dispatch per
        // promotion so AEW Dynamite isn't accidentally treated as a PLE.
        switch (DetectWrestlingPromotion(leagueName))
        {
            case WrestlingPromotion.Wwe:
                var wweType = DetectWweEventType(eventTitle);
                return wweType == WweEventType.PLE || wweType == WweEventType.NxtSpecial;
            case WrestlingPromotion.Aew:
                return DetectAewEventType(eventTitle) == AewEventType.PPV;
            case WrestlingPromotion.Roh:
                return DetectRohEventType(eventTitle) == RohEventType.PPV;
        }

        // ONE Friday Fights: single card, no parts
        if (IsOneChampionship(leagueName))
        {
            return DetectOneEventType(eventTitle) != OneEventType.FridayFights;
        }

        return true;
    }

    /// <summary>
    /// Detect segment/session from filename or title
    /// Returns null if no segment detected or not a multi-part sport
    /// Note: Only fighting sports use multi-part episodes. Motorsports are individual events.
    /// </summary>
    public EventPartInfo? DetectPart(string filename, string sport, string? eventTitle = null, string? leagueName = null)
    {
        // Only fighting sports use multi-part episodes
        // Motorsports do NOT use multi-part - each session is a separate event from Sportarr API
        if (!IsFightingSport(sport))
        {
            return null;
        }

        var cleanFilename = CleanFilename(filename);

        // Determine which segment list to use based on event type and league
        var segments = GetSegmentsForEventType(eventTitle, leagueName);

        // Try to match each fighting segment pattern
        foreach (var segment in segments)
        {
            foreach (var pattern in segment.Patterns)
            {
                // Use IgnorePatternWhitespace to allow readable regex patterns with spaces/comments
                if (Regex.IsMatch(cleanFilename, pattern, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace))
                {
                    _logger.LogDebug("[Part Detector] Detected Fighting '{SegmentName}' (pt{PartNumber}) in: {Filename}",
                        segment.Name, segment.PartNumber, filename);

                    return new EventPartInfo
                    {
                        PartNumber = segment.PartNumber,
                        SegmentName = segment.Name,
                        PartSuffix = $"pt{segment.PartNumber}",
                        SportCategory = "Fighting"
                    };
                }
            }
        }

        // No segment detected
        return null;
    }

    /// <summary>
    /// Overload for backward compatibility
    /// </summary>
    public EventPartInfo? DetectPart(string filename, string sport)
    {
        return DetectPart(filename, sport, null);
    }

    /// <summary>
    /// Get the appropriate segment list based on event type and league
    /// </summary>
    private static List<CardSegment> GetSegmentsForEventType(string? eventTitle, string? leagueName = null)
    {
        if (leagueName?.Equals("ACA", StringComparison.OrdinalIgnoreCase) == true)
            return new List<CardSegment>();

        // Wrestling segments — dispatch per promotion so AEW/ROH don't
        // route through WWE's WweEventType detector and default to PLE.
        switch (DetectWrestlingPromotion(leagueName))
        {
            case WrestlingPromotion.Wwe:
                var wweType = DetectWweEventType(eventTitle);
                return wweType switch
                {
                    WweEventType.PLE => WwePleSegments,
                    WweEventType.NxtSpecial => WwePleSegments, // Same structure: Countdown + Main Show
                    _ => new List<CardSegment>() // Weekly, SNME = no parts
                };
            case WrestlingPromotion.Aew:
                return DetectAewEventType(eventTitle) == AewEventType.PPV
                    ? AewPpvSegments
                    : new List<CardSegment>();
            case WrestlingPromotion.Roh:
                return DetectRohEventType(eventTitle) == RohEventType.PPV
                    ? AewPpvSegments // ROH PPVs follow the same 2-part shape as AEW
                    : new List<CardSegment>();
        }

        // ONE Championship segments
        if (IsOneChampionship(leagueName))
        {
            var oneType = DetectOneEventType(eventTitle);
            return oneType switch
            {
                OneEventType.Numbered => OneSegments,
                OneEventType.FightNight => OneSegments,
                _ => new List<CardSegment>() // Friday Fights = no parts
            };
        }

        // UFC segments (default for other fighting sports)
        var ufcType = DetectUfcEventType(eventTitle);
        if (IsTufFinale(eventTitle))
            return FightingSegments;
        return ufcType switch
        {
            UfcEventType.ContenderSeries => new List<CardSegment>(),
            UfcEventType.FightNight => FightNightSegments,
            _ => FightingSegments
        };
    }

    /// <summary>
    /// Get available segments for a sport type (for UI display)
    /// Only fighting sports have segments - motorsports are individual events
    /// Includes "Full Event" as the first option for files containing the complete event
    /// </summary>
    public static List<string> GetAvailableSegments(string sport, string? eventTitle = null, string? leagueName = null)
    {
        if (IsFightingSport(sport))
        {
            var segments = GetSegmentsForEventType(eventTitle, leagueName);
            var result = new List<string> { FullEventSegmentName };
            result.AddRange(segments.Select(s => s.Name));
            return result;
        }
        return new List<string>();
    }

    /// <summary>
    /// Gets the main segment name for an event. It uses "Main Card" or "Main Show"
    /// when defined. It falls back to the highest-numbered segment for custom
    /// definitions. An unlabelled fighting release maps to this part. Returns null
    /// for sports without multi-part episodes.
    /// </summary>
    public static string? GetMainPartName(string sport, string? eventTitle = null, string? leagueName = null)
    {
        if (!IsFightingSport(sport))
            return null;

        var segments = GetSegmentsForEventType(eventTitle, leagueName);
        return segments.FirstOrDefault(segment =>
                segment.Name is "Main Card" or "Main Show")?.Name
            ?? segments.OrderByDescending(segment => segment.PartNumber).FirstOrDefault()?.Name;
    }

    /// <summary>
    /// Get segment definitions for a sport type (for API responses)
    /// Only fighting sports have segment definitions - motorsports are individual events
    /// Includes "Full Event" with PartNumber=0 as the first option
    /// </summary>
    public static List<SegmentDefinition> GetSegmentDefinitions(string sport, string? eventTitle = null, string? leagueName = null)
    {
        if (IsFightingSport(sport))
        {
            // Get the appropriate segments based on event type and league
            var segments = GetSegmentsForEventType(eventTitle, leagueName);

            // Include "Full Event" as first option (part number 0 = no part, complete event)
            var definitions = new List<SegmentDefinition>
            {
                new SegmentDefinition { Name = FullEventSegmentName, PartNumber = 0 }
            };
            definitions.AddRange(segments.Select(s => new SegmentDefinition
            {
                Name = s.Name,
                PartNumber = s.PartNumber
            }));
            return definitions;
        }

        // Motorsports and other sports don't use multi-part episodes
        return new List<SegmentDefinition>();
    }

    /// <summary>
    /// Find the part number that goes with a part name.
    ///
    /// A caller that supplies a part name but no number gets the number from
    /// here. The number orders the parts of an event, and an integration that
    /// keeps one record per part uses it to tell the parts apart. Two parts
    /// with no number look like the same part.
    /// </summary>
    /// <param name="partName">Part name, for example "Prelims".</param>
    /// <param name="sport">Event sport.</param>
    /// <param name="eventTitle">Event title (drives PPV vs Fight Night part sets).</param>
    /// <param name="leagueName">Owning league name.</param>
    /// <returns>The part number, or null when the name matches no segment.</returns>
    public static int? ResolvePartNumber(string? partName, string sport, string? eventTitle = null,
        string? leagueName = null)
    {
        if (string.IsNullOrWhiteSpace(partName) || IsFullEvent(partName))
            return null;

        var definitions = GetSegmentDefinitions(sport, eventTitle, leagueName);
        var canonical = CanonicalPartName(partName, definitions);
        var match = definitions
            .FirstOrDefault(s => s.Name.Equals(canonical, StringComparison.OrdinalIgnoreCase));

        return match?.PartNumber;
    }

    /// <summary>
    /// True when two part names mean the same segment. Main Card and Main Show
    /// are the same segment, named for fighting and for wrestling. Main Event
    /// is a different part name and does not match either.
    /// </summary>
    public static bool PartNamesMatch(string? left, string? right)
    {
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return true;
        return IsMainSegmentName(left) && IsMainSegmentName(right);
    }

    private static bool IsMainSegmentName(string? name) =>
        string.Equals(name, "Main Card", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "Main Show", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when a requested part name asks for the main segment of an event.
    /// An unlabelled release counts as the main segment, so it may satisfy
    /// such a request.
    /// </summary>
    public static bool IsMainPartRequest(string? partName) =>
        partName != null && partName.Trim().ToLowerInvariant()
            is "main card" or "main show" or "main event" or "main";

    /// <summary>
    /// True when the monitored part names include the part. A Main Card entry
    /// also covers Main Show, because the part selector lists the fighting
    /// names for every combat league.
    /// </summary>
    public static bool IsMonitored(IEnumerable<string> monitoredPartNames, string partName) =>
        monitoredPartNames.Any(name => PartNamesMatch(name, partName));

    /// <summary>
    /// Map a requested part name to the name this event defines. A request for
    /// Main Card on a wrestling show becomes Main Show, and the other way round.
    /// Any other name is returned unchanged.
    /// </summary>
    public static string? CanonicalPartName(string? requested, IEnumerable<SegmentDefinition> definitions)
    {
        if (string.IsNullOrWhiteSpace(requested) || !IsMainSegmentName(requested.Trim()))
            return requested;

        var defined = definitions.Where(d => d.PartNumber > 0).Select(d => d.Name).ToList();
        if (defined.Any(n => n.Equals(requested.Trim(), StringComparison.OrdinalIgnoreCase)))
            return defined.First(n => n.Equals(requested.Trim(), StringComparison.OrdinalIgnoreCase));

        return defined.FirstOrDefault(IsMainSegmentName) ?? requested;
    }

    public static string? CanonicalPartName(string? requested, string? sport, string? eventTitle,
        string? leagueName)
    {
        if (string.IsNullOrWhiteSpace(requested) || string.IsNullOrWhiteSpace(sport))
            return requested;
        return CanonicalPartName(requested, GetSegmentDefinitions(sport, eventTitle, leagueName));
    }

    /// <summary>
    /// Determine whether every monitored part of an event now has a file, i.e. the
    /// event is fully satisfied and can safely leave the Wanted / backlog / RSS search
    /// lists. This is what the event-level <c>HasFile</c> flag should reflect.
    ///
    /// When multi-part episodes are disabled, the sport is not a fighting sport, or the
    /// event type defines no segments, this collapses to the historical "has any file"
    /// behaviour - so turning the optional multi-part setting off changes nothing.
    /// For fighting events with the setting on it requires every monitored segment
    /// (Early Prelims / Prelims / Main Card, ...) to have a file, so importing a single
    /// part no longer marks the whole event complete. A whole-event file (no part
    /// number) satisfies everything, and the optional "Post Show" never blocks
    /// completion.
    /// </summary>
    /// <param name="sport">Event sport.</param>
    /// <param name="eventTitle">Event title (drives PPV vs Fight Night part sets).</param>
    /// <param name="leagueName">Owning league name.</param>
    /// <param name="eventMonitoredParts">Event-level MonitoredParts (null = inherit league).</param>
    /// <param name="leagueMonitoredParts">League-level MonitoredParts fallback.</param>
    /// <param name="presentPartNumbers">PartNumber of every EventFile that exists on disk (null for a full-event file).</param>
    /// <param name="enableMultiPartEpisodes">The EnableMultiPartEpisodes config flag.</param>
    public static bool AreAllMonitoredPartsPresent(
        string? sport,
        string? eventTitle,
        string? leagueName,
        string? eventMonitoredParts,
        string? leagueMonitoredParts,
        IReadOnlyCollection<int?> presentPartNumbers,
        bool enableMultiPartEpisodes)
    {
        bool HasAnyFile() => presentPartNumbers.Count > 0;

        // Optional feature off, a "Full Event" event, or a sport that never splits into parts: one file is enough.
        if (!UsesParts(enableMultiPartEpisodes, eventMonitoredParts, leagueMonitoredParts)
            || !IsFightingSport(sport ?? string.Empty))
            return HasAnyFile();

        var parts = GetSegmentDefinitions(sport ?? "Fighting", eventTitle, leagueName)
            .Where(s => s.PartNumber > 0)
            .ToList();

        // Event type defines no segments (e.g. Contender Series, weekly wrestling): single file.
        if (parts.Count == 0)
            return HasAnyFile();

        // A whole-event file (grabbed as one complete card, no part number) satisfies everything.
        if (presentPartNumbers.Any(n => n is null or 0))
            return true;

        // Resolve monitored parts: event overrides league; null = all parts monitored.
        var effectiveMonitoredParts = eventMonitoredParts ?? leagueMonitoredParts;
        var monitoredPartNames = effectiveMonitoredParts == null
            ? null
            : effectiveMonitoredParts.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Required = monitored parts, minus the optional Post Show (see PostShowSegmentName).
        var required = parts
            .Where(p => monitoredPartNames == null || IsMonitored(monitoredPartNames, p.Name))
            .Where(p => !p.Name.Equals(PostShowSegmentName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        // Nothing required (no parts monitored, or only Post Show): any file satisfies.
        if (required.Count == 0)
            return HasAnyFile();

        return required.All(p => presentPartNumbers.Any(n => n == p.PartNumber));
    }

    public static bool AreAllMonitoredPartsPresent(Event evt, bool enableMultiPartEpisodes, League? leagueOverride = null)
    {
        var league = leagueOverride ?? evt.League;
        var presentParts = evt.Files.Where(f => f.Exists && !f.IsParked).Select(f => f.PartNumber).ToArray();
        return AreAllMonitoredPartsPresent(evt.Sport, evt.Title, league?.Name,
            evt.MonitoredParts, league?.MonitoredParts, presentParts, enableMultiPartEpisodes);
    }

    /// <summary>
    /// Check if this is a fighting sport that uses multi-part episodes
    /// </summary>
    public static bool IsFightingSport(string sport)
    {
        if (string.IsNullOrEmpty(sport))
            return false;

        return FightingSportNames.Any(s => sport.Equals(s, StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<string> FightingSportNames { get; } = Array.AsReadOnly(new[]
        {
            "Fighting",
            "Combat",  // hub canonical name — TheSportsDB labels the same sport "Fighting"
            "MMA",
            "Boxing",
            "Kickboxing",
            "Muay Thai",
            "Wrestling"
        });

    // Generational suffixes that trail a fighter's name; the token before
    // them is the actual surname ("Roy Jones Jr" -> "Jones").
    private static readonly HashSet<string> NameSuffixTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "jr", "jr.", "sr", "sr.", "ii", "iii", "iv", "v"
    };

    /// <summary>
    /// Extract each fighter's surname from a matchup-style event title.
    /// Boxing/MMA events are titled with full names ("Fabio Wardley vs Daniel
    /// Dubois") but releases almost never carry first names
    /// ("Boxing.2026.05.09.Wardley.vs.Dubois...") - the surnames are the only
    /// stable identifiers between the two, used both to build search queries
    /// and to score releases against the event. Handles card prefixes ("UFC
    /// 300: Alex Pereira vs Jamahal Hill" -> Pereira/Hill), "vs." spellings,
    /// and generational suffixes ("Roy Jones Jr" -> Jones). Returns false for
    /// titles that aren't a two-sided matchup.
    /// </summary>
    public static bool TryExtractFighterSurnames(string? eventTitle, out string surnameA, out string surnameB)
    {
        surnameA = string.Empty;
        surnameB = string.Empty;
        if (string.IsNullOrWhiteSpace(eventTitle))
            return false;

        var sides = Regex.Split(eventTitle, @"\s+vs\.?\s+", RegexOptions.IgnoreCase);
        if (sides.Length != 2)
            return false;

        // Side B may trail card decorations ("... vs Dubois - Main Card",
        // "... vs Hill (PPV)"); cut at the first separator.
        var sideB = Regex.Split(sides[1], @"\s+-\s+|\s*\(")[0];

        var a = LastNameToken(sides[0]);
        var b = LastNameToken(sideB);
        if (a == null || b == null)
            return false;

        // "UFC 75 Champion vs Champion" names no fighters. A second side with a
        // given name, as in "Wanderlei Silva vs Thiago Silva", names one.
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase) && !sideB.Trim().Contains(' '))
            return false;

        surnameA = a;
        surnameB = b;
        return true;
    }

    /// <summary>
    /// Last name-like token of a fighter string, skipping generational
    /// suffixes. Null when nothing usable remains (e.g. the side is only
    /// digits or punctuation).
    /// </summary>
    private static string? LastNameToken(string side)
    {
        var tokens = Regex.Matches(side, @"[\p{L}][\p{L}'\-]*")
            .Select(m => m.Value)
            .ToList();

        for (var i = tokens.Count - 1; i >= 0; i--)
        {
            if (NameSuffixTokens.Contains(tokens[i]))
                continue;
            // Two letters is a legitimate surname minimum ("Ng", "Oh"); a
            // single letter is initials/noise.
            if (tokens[i].Length >= 2)
                return tokens[i];
        }

        return null;
    }

    /// <summary>
    /// Check if this is a motorsport
    /// Note: Motorsports do NOT use multi-part episodes. Each session (Practice, Qualifying, Race)
    /// comes from Sportarr API as a separate event with its own ID.
    /// </summary>
    public static bool IsMotorsport(string sport)
    {
        if (string.IsNullOrEmpty(sport))
            return false;

        var motorsports = new[]
        {
            "Motorsport",
            "Racing",
            "Formula 1",
            "F1",
            "F1 Academy",
            "NASCAR",
            "IndyCar",
            "MotoGP",
            "WEC",
            "Formula E",
            "Rally",
            "WRC",
            "DTM",
            "Super GT",
            "IMSA",
            "V8 Supercars",
            "Supercars",
            "Le Mans"
        };

        return motorsports.Any(s => sport.Contains(s, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// What a plain event name means for a league that does not name its main
    /// session.
    ///
    /// IndyCar calls the race after the event itself and appends a word only
    /// for the other sessions, so a race matches nothing. An undetected
    /// session is monitored whatever the user picked, so without this,
    /// choosing "Qualifying" still brought in every race and the setting
    /// looked ignored.
    ///
    /// Deliberately not a catch-all pattern in the table above:
    /// DetectMotorsportSessionFromFilename sweeps every league's patterns, so
    /// one there would answer for releases of other sports as well.
    /// </summary>
    private static readonly Dictionary<string, string> MotorsportDefaultSessionByLeague =
        new(StringComparer.OrdinalIgnoreCase)
    {
        ["IndyCar"] = "Race",
        ["WEC"] = "Race",
        ["Formula E"] = "Race",
        ["NASCAR"] = "Race",
    };

    /// <summary>
    /// True when an event of the league that names no session is the race.
    /// These leagues hold one event for each Grand Prix. MotoGP is one, and
    /// so is each league with a default session above.
    /// </summary>
    public static bool ReadsUnnamedEventAsRace(string? leagueName) =>
        !string.IsNullOrWhiteSpace(leagueName) &&
        (leagueName.Contains("MotoGP", StringComparison.OrdinalIgnoreCase) ||
         MotorsportDefaultSessionByLeague.Keys.Any(key => leagueName.Contains(key, StringComparison.OrdinalIgnoreCase)));

    // A test day is a session of its own. The session tables read it only
    // with a day or a number in a fixed place, so most names miss it.
    private static readonly Regex TestingSessionPattern = new(
        @"\b(?:test(?:s|ing)?|shakedown)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>True when a file name names a test day or a shakedown.</summary>
    public static bool NamesTestingSession(string? title) =>
        !string.IsNullOrWhiteSpace(title) && TestingSessionPattern.IsMatch(Regex.Replace(title, @"[._-]+", " "));

    // The words of a programme about a weekend. Such a file is no session
    // and no race, even when it also names one, as in "Race Press Conference".
    // This is the one list of these words. Highlights are not in it, because
    // a league can take a highlights file as its race.
    private static readonly Regex NonSessionShowPattern = new(
        @"\b(?:best\s+of|press\s+conference|talk\s+show|after\s+the\s+flag|preview|review|magazine|notebook|documentary|behind\s+the\s+scenes|paddock\s+pass|grid\s+walk|podium\s+ceremony)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>True when a file name names a show about a weekend, not a session of it.</summary>
    public static bool NamesNonSessionShow(string? title) =>
        !string.IsNullOrWhiteSpace(title) && NonSessionShowPattern.IsMatch(Regex.Replace(title, @"[._-]+", " "));

    private static readonly Regex WorldSuperbikeSuperpoleRacePattern = new(
        @"\bsuperpole[\s._-]+race\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex WorldSuperbikeNumberedRacePattern = new(
        @"\brace[\s._-]*(?<number>1|2|3|one|two|three)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex WorldSuperbikeSuperpolePattern = new(
        @"\bsuperpole\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex IndyCarFinalPracticePattern = new(
        @"\bfinal[\s._-]+practice\b|\bfp\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex NumberedPracticePattern = new(
        @"\b(?:(?:free[\s._-]*)?practice|fp)[\s._-]*(?<number>\d{1,2})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Some uploaders put the race of the round after the session, as in "Quali2"
    // or "Quali.2". The number is one digit from 1 to 3 and must stand alone, so "1080p" and "2026" do not count.
    // The pattern lives here, not in the session table, so no other series reads it.
    public static readonly Regex SupercarsGluedSessionPattern = new(
        @"\b(?:(?<qualifying>qualif(?:ying|ier)?|qual[iy])|(?<shootout>shootout))[\s._-]*(?<race>[1-3])\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SupercarsShootoutWord = new(
        @"\bshootout\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Without a round the number cannot be mapped to a race, so it is not read.
    private static readonly Regex SupercarsRoundPattern = new(
        @"\b(?:Round|R)[\s._-]*0*[1-9][0-9]?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string? DetectMotorsportSessionIdentity(
        string title,
        string? leagueName,
        bool releaseTitle)
    {
        var normalizedTitle = Regex.Replace(title, @"[._-]+", " ");

        var numberedPractice = NumberedPracticePattern.Match(normalizedTitle);
        if (numberedPractice.Success &&
            int.TryParse(numberedPractice.Groups["number"].Value, out var practiceNumber) &&
            practiceNumber > 0)
        {
            return $"Practice {practiceNumber}";
        }

        if (IsWorldSuperbikeLeague(leagueName))
            return DetectWorldSuperbikeSession(normalizedTitle);

        if (leagueName?.Contains("IndyCar", StringComparison.OrdinalIgnoreCase) == true &&
            IndyCarFinalPracticePattern.IsMatch(normalizedTitle))
        {
            return "Final Practice";
        }

        if (leagueName?.Contains("Supercars", StringComparison.OrdinalIgnoreCase) == true)
        {
            var glued = SupercarsGluedSessionPattern.Match(normalizedTitle);
            // A title that names both sessions is the shootout, as "Quali 2 Top 10 Shootout".
            if (glued.Success && SupercarsRoundPattern.IsMatch(normalizedTitle))
                return glued.Groups["shootout"].Success || SupercarsShootoutWord.IsMatch(normalizedTitle) ? "Shootout" : "Qualifying";
        }

        var session = releaseTitle
            ? DetectMotorsportSessionFromFilename(normalizedTitle, leagueName)
            : DetectMotorsportSessionType(normalizedTitle, leagueName ?? "");

        if (leagueName?.Contains("Supercars", StringComparison.OrdinalIgnoreCase) == true &&
            session != null && Regex.IsMatch(session, @"^Race\s+\d+$", RegexOptions.IgnoreCase))
        {
            return "Race";
        }

        return session;
    }

    public static string? DetectWorldSuperbikeSession(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;

        var cleaned = Regex.Replace(title, @"[._-]+", " ");

        if (WorldSuperbikeSuperpoleRacePattern.IsMatch(cleaned))
            return "Superpole Race";

        var numberedRace = WorldSuperbikeNumberedRacePattern.Match(cleaned);
        if (numberedRace.Success)
        {
            var number = numberedRace.Groups["number"].Value.ToLowerInvariant() switch
            {
                "one" => "1",
                "two" => "2",
                "three" => "3",
                var value => value,
            };
            return $"Race {number}";
        }

        if (WorldSuperbikeSuperpolePattern.IsMatch(cleaned))
            return "Superpole";

        if (Regex.IsMatch(cleaned, @"\bfp\s*3\b|\b(?:free\s+)?practice\s*(?:3|three)\b", RegexOptions.IgnoreCase))
            return "Practice 3";
        if (Regex.IsMatch(cleaned, @"\bfp\s*2\b|\b(?:free\s+)?practice\s*(?:2|two)\b", RegexOptions.IgnoreCase))
            return "Practice 2";
        if (Regex.IsMatch(cleaned, @"\bfp\s*1\b|\b(?:free\s+)?practice\s*(?:1|one)?\b", RegexOptions.IgnoreCase))
            return "Practice 1";
        if (Regex.IsMatch(cleaned, @"\bwarm\s*up\b", RegexOptions.IgnoreCase))
            return "Warm Up";
        if (Regex.IsMatch(cleaned, @"\brace\b", RegexOptions.IgnoreCase))
            return "Race";

        return null;
    }

    public static bool IsWorldSuperbikeLeague(string? leagueName)
    {
        if (string.IsNullOrWhiteSpace(leagueName)) return false;

        var normalized = leagueName.Trim();
        return normalized.Equals("SBK", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("WSBK", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("World Superbike", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("Superbike World", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("WorldSBK", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Get available session types for a motorsport league
    /// Currently supports Formula 1 and MotoGP - returns empty list for other motorsports
    /// </summary>
    /// <param name="leagueName">The league name (e.g., "Formula 1 World Championship", "MotoGP")</param>
    /// <returns>List of session type names available for the league, or empty list if not supported</returns>
    public static List<string> GetMotorsportSessionTypes(string leagueName)
    {
        if (string.IsNullOrEmpty(leagueName))
            return new List<string>();

        // Try to find a matching league with session type definitions
        foreach (var kvp in MotorsportSessionsByLeague)
        {
            if (leagueName.Contains(kvp.Key, StringComparison.OrdinalIgnoreCase))
            {
                return kvp.Value.Select(s => s.Name).ToList();
            }
        }

        // Return empty list for motorsports without session type definitions
        // This will hide the session type selector in the UI
        return new List<string>();
    }

    /// <summary>
    /// Detect the session type from an event title for motorsports
    /// Currently supports Formula 1 and MotoGP
    /// </summary>
    /// <param name="eventTitle">The event title (e.g., "Monaco Grand Prix - Free Practice 1")</param>
    /// <param name="leagueName">The league name (e.g., "Formula 1 World Championship", "MotoGP")</param>
    /// <returns>The detected session type name, or null if not detected or league not supported</returns>
    public static string? DetectMotorsportSessionType(string eventTitle, string leagueName)
    {
        if (string.IsNullOrEmpty(eventTitle))
            return null;

        var cleanTitle = eventTitle.ToLowerInvariant();
        List<MotorsportSessionType>? sessions = null;
        string? matchedLeagueKey = null;

        // Find the appropriate session definitions for this league
        foreach (var kvp in MotorsportSessionsByLeague)
        {
            if (leagueName?.Contains(kvp.Key, StringComparison.OrdinalIgnoreCase) == true)
            {
                sessions = kvp.Value;
                matchedLeagueKey = kvp.Key;
                break;
            }
        }

        // If no session definitions for this league, can't detect session type
        if (sessions == null)
            return null;

        // Try to match each session pattern
        foreach (var session in sessions)
        {
            foreach (var pattern in session.Patterns)
            {
                if (IsMotorsportMatch(cleanTitle, pattern, RegexOptions.IgnoreCase))
                {
                    return session.Name;
                }
            }
        }

        // Nothing named a session. For a league whose main session goes
        // unnamed, that silence is the answer.
        if (matchedLeagueKey != null
            && MotorsportDefaultSessionByLeague.TryGetValue(matchedLeagueKey, out var fallback))
        {
            return fallback;
        }

        return null;
    }

    // -----------------------------------------------------------------------
    // Non-English motorsport session vocabulary.
    //
    // The per-league tables above (MotorsportSessionsByLeague) are English-only,
    // but release groups in other markets name sessions in their own language —
    // e.g. French "Essais libres" = Free Practice, "Essais qualificatifs" =
    // Qualifying, "La Course" = Race. Without these, a French release parses to
    // an unknown session and the matcher falls back to permissive behaviour,
    // letting it land on the wrong event.
    //
    // Both release matchers use this table. Order is most specific first.
    // A distinct session name keeps a grid show separate from qualifying.
    // To add a language, append its rows here — no other code changes needed.
    // -----------------------------------------------------------------------
    private static readonly (string Session, Regex Pattern)[] MultilingualSessionPatterns = new[]
    {
        // --- French (fr) ---
        ("Practice 3",        new Regex(@"\bessais\s*libres?\s*(3|trois)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Practice 2",        new Regex(@"\bessais\s*libres?\s*(2|deux)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Practice 1",        new Regex(@"\bessais\s*libres?\s*(1|une?)?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)), // bare "essais libres" -> Practice 1
        ("Sprint Qualifying", new Regex(@"\b(?:essais\s*qualificatifs?|qualifications?)\s*sprint\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Sprint",            new Regex(@"\bcourse\s*sprint\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Qualifying",        new Regex(@"\b(?:essais\s*qualificatifs?|qualifications?|qualifs?)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Grid Show",         new Regex(@"\bla\s+grille\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Practice",          new Regex(@"\bessais\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Race",              new Regex(@"(?<!road\s+)(?<!street\s+)(?<!race\s+)\b(?:la\s+)?course\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        // --- Russian (ru) ---
        // Гран-при (Grand Prix) is the event name, not a session word. It is
        // deliberately absent from the rows below: a title that names no
        // session must not detect one from it.
        ("Practice 3",        new Regex(@"\bпрактика\s*3\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Practice 2",        new Regex(@"\bпрактика\s*2\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Practice 1",        new Regex(@"\bпрактика\s*1\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Sprint Qualifying", new Regex(@"\bспринт\s*квалификация\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Sprint",            new Regex(@"\bспринт\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Qualifying",        new Regex(@"\bквалификация\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Practice",          new Regex(@"\bпрактика\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)), // bare "практика" -> Practice, normalized to Practice 1
        ("Race",              new Regex(@"\bгонка\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        // --- add other languages (it, es, ...) below ---
    };

    // German session words, as Sky Deutschland names them. Two rows name a
    // sprint session and always apply. The other rows apply only when the
    // name holds no English session word, so "Race Training Day" stays a
    // race. A bare "Training" is a generic practice. It matches no
    // numbered practice session.
    //
    // DetectMotorsportSessionFromFilename reads these rows. ReleaseEvaluator
    // also sends event titles there to cap the size of a qualifying file.
    // Only "Qualifikation" gives a qualifying session, and an English event
    // title never holds it. The scorer reads these rows for release names
    // only. Search queries do not use them.
    private static readonly (string Session, Regex Pattern)[] GermanSprintSessionPatterns =
    {
        ("Sprint Qualifying", new Regex(@"\bsprint\s*qualifikation\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Sprint",            new Regex(@"\bsprint\s*rennen\b|\bsprintrennen\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
    };

    private static readonly (string Session, Regex Pattern)[] GermanSessionPatterns =
    {
        ("Practice 3", new Regex(GermanNumberedTraining("3|drei"), RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Practice 2", new Regex(GermanNumberedTraining("2|zwei"), RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Practice 1", new Regex(GermanNumberedTraining("1|eins"), RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Qualifying", new Regex(@"\bqualifikation\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Training",   new Regex(@"\b(?:freies\s*)?training\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("Race",       new Regex(@"\brennen\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
    };

    private static readonly Regex EnglishSessionWord = new(
        @"\b(?:race|sprint|qualifying|qualifyers?|qualifiers?|quali|q[123]|practice|fp[123]|shootout|warm\s*up|warmup|superpole)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // "3. Freies Training", "Freies Training 3" and "Training 3". A number
    // that belongs to a round, a stage or "Formel 1" is not a practice number.
    private static string GermanNumberedTraining(string number) =>
        $@"(?<!\b(?:round|runde|rd|r|lauf|stage|etappe|wp|ss|formel|formula)\s*)\b(?:{number})\s*(?:freies\s*)?training\b|\b(?:freies\s*)?training\s*(?:{number})\b";

    /// <summary>
    /// Detect a motorsport session from German words in a release or file
    /// name. Input should already be lower-cased with separators collapsed
    /// to spaces. Returns a canonical session name, or null.
    /// </summary>
    public static string? DetectGermanSession(string cleanedTitle)
    {
        if (string.IsNullOrEmpty(cleanedTitle))
            return null;

        foreach (var (session, pattern) in GermanSprintSessionPatterns)
        {
            if (pattern.IsMatch(cleanedTitle))
                return session;
        }

        if (EnglishSessionWord.IsMatch(cleanedTitle))
            return null;

        foreach (var (session, pattern) in GermanSessionPatterns)
        {
            if (pattern.IsMatch(cleanedTitle))
                return session;
        }

        return null;
    }

    /// <summary>
    /// Detect a motorsport session from non-English vocabulary (French, etc.).
    /// Input should already be lower-cased with separators collapsed to spaces.
    /// Returns a canonical session name matching the English tables, or null.
    /// Shared by both matchers so a language is defined in exactly one place.
    /// </summary>
    public static string? DetectMultilingualSession(string cleanedTitle)
    {
        if (string.IsNullOrEmpty(cleanedTitle))
            return null;

        foreach (var (session, pattern) in MultilingualSessionPatterns)
        {
            if (pattern.IsMatch(cleanedTitle))
                return session;
        }

        return null;
    }

    /// <summary>
    /// Detect the session type from a release filename for motorsports.
    /// Uses the same patterns as DetectMotorsportSessionType but works on filenames.
    /// This is used for release matching to ensure FP1 releases match FP1 events.
    /// </summary>
    /// <param name="filename">The release filename (e.g., "Formula1.2025.Abu.Dhabi.FP1.1080p-GROUP")</param>
    /// <param name="leagueName">The league name when the caller knows it</param>
    /// <returns>The detected session type name, or null if not detected</returns>
    public static string? DetectMotorsportSessionFromFilename(string filename, string? leagueName = null)
    {
        if (string.IsNullOrEmpty(filename))
            return null;

        // Clean the filename for matching (replace dots/underscores with spaces)
        var cleanFilename = filename.Replace('.', ' ').Replace('_', ' ').Replace('-', ' ').ToLowerInvariant();

        // Gear Up is the MotoGP pre-show. The file name parser reads it the same way.
        if (IsMotorsportMatch(cleanFilename, @"\bgear[\s\-_.]*up\b", RegexOptions.IgnoreCase))
            return "Pre-Show";

        // Exclude bonus/recap content and partial-day splits from session detection
        // e.g., "Ted's Sprint Race Notebook" contains "Sprint" but is NOT a Sprint session
        // e.g., "Test Two Day Two Morning" is a partial file — prefer full-day releases
        if (IsMotorsportMatch(cleanFilename, @"\b(notebook|ted'?s|highlights|review|analysis|preview|magazine|morning|afternoon)\b", RegexOptions.IgnoreCase))
            return null;

        var multilingualSession = DetectMultilingualSession(cleanFilename) ?? DetectGermanSession(cleanFilename);
        if (multilingualSession != null)
            return multilingualSession;

        List<MotorsportSessionType>? leagueSessions = null;
        if (!string.IsNullOrWhiteSpace(leagueName))
        {
            leagueSessions = MotorsportSessionsByLeague
                .FirstOrDefault(kvp => leagueName.Contains(kvp.Key, StringComparison.OrdinalIgnoreCase))
                .Value;
        }

        var sessions = leagueSessions ?? MotorsportSessionsByLeague.SelectMany(kvp => kvp.Value);
        foreach (var session in sessions)
        {
            foreach (var pattern in session.Patterns)
            {
                if (IsMotorsportMatch(cleanFilename, pattern, RegexOptions.IgnoreCase))
                {
                    return session.Name;
                }
            }
        }

        if (leagueSessions != null)
        {
            foreach (var session in MotorsportSessionsByLeague.SelectMany(kvp => kvp.Value))
            {
                foreach (var pattern in session.Patterns)
                {
                    if (IsMotorsportMatch(cleanFilename, pattern, RegexOptions.IgnoreCase))
                    {
                        return session.Name;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Normalize a motorsport session name to a canonical form for comparison.
    /// Maps variations like "Free Practice 1", "Practice 1", "FP1" all to "Practice 1".
    /// </summary>
    public static string? NormalizeMotorsportSession(string? sessionName)
    {
        if (string.IsNullOrEmpty(sessionName))
            return null;

        var lower = sessionName.ToLowerInvariant().Trim();

        // F1 Pre-season testing (most specific first) — matches "Testing 2 Day 3", "Test Two Day Three", etc.
        if (IsMotorsportMatch(lower, @"test(ing)?\s*(2|two).*(day\s*)?(3|three)")) return "Testing 2 Day 3";
        if (IsMotorsportMatch(lower, @"test(ing)?\s*(2|two).*(day\s*)?(2|two)")) return "Testing 2 Day 2";
        if (IsMotorsportMatch(lower, @"test(ing)?\s*(2|two).*(day\s*)?(1|one)")) return "Testing 2 Day 1";
        if (IsMotorsportMatch(lower, @"test(ing)?\s*(1|one).*(day\s*)?(3|three)")) return "Testing 1 Day 3";
        if (IsMotorsportMatch(lower, @"test(ing)?\s*(1|one).*(day\s*)?(2|two)")) return "Testing 1 Day 2";
        if (IsMotorsportMatch(lower, @"test(ing)?\s*(1|one).*(day\s*)?(1|one)")) return "Testing 1 Day 1";

        // MotoGP Shakedown tests (before generic tests)
        if (lower.Contains("shakedown") && IsMotorsportMatch(lower, @"(test|day)\s*(3|three)")) return "Shakedown Test 3";
        if (lower.Contains("shakedown") && IsMotorsportMatch(lower, @"(test|day)\s*(2|two)")) return "Shakedown Test 2";
        if (lower.Contains("shakedown") && IsMotorsportMatch(lower, @"(test|day)\s*(1|one)")) return "Shakedown Test 1";

        // Generic tests
        if (!lower.Contains("shakedown") && IsMotorsportMatch(lower, @"\btest\s*(3|three)\b")) return "Test 3";
        if (!lower.Contains("shakedown") && IsMotorsportMatch(lower, @"\btest\s*(2|two)\b")) return "Test 2";
        if (!lower.Contains("shakedown") && IsMotorsportMatch(lower, @"\btest\s*(1|one)\b")) return "Test 1";

        // Practice sessions - most specific first, a bare "practice" is its own session
        if (lower.Contains("practice 3") || lower.Contains("practice three") || lower.Contains("fp3") || lower.Contains("free practice 3"))
            return "Practice 3";
        if (lower.Contains("practice 2") || lower.Contains("practice two") || lower.Contains("fp2") || lower.Contains("free practice 2"))
            return "Practice 2";
        if (lower.Contains("practice 1") || lower.Contains("practice one") || lower.Contains("fp1") || lower.Contains("free practice 1"))
            return "Practice 1";
        if (lower == "free practice")
            return "Practice 1";
        if (lower == "practice")
            return "Practice";

        // Sprint sessions (Sprint Qualifying MUST come before Sprint and Qualifying)
        if (lower.Contains("sprint qualifying") || lower.Contains("sprint shootout") || lower.Contains("sprint quali"))
            return "Sprint Qualifying";
        // Bare "shootout" (without "sprint" prefix) was F1's 2023-2024 name for Sprint Qualifying
        if (lower == "shootout" || (lower.Contains("shootout") && !lower.Contains("sprint")))
            return "Sprint Qualifying";
        if (lower.Contains("sprint") && !lower.Contains("qualifying") && !lower.Contains("shootout") && !lower.Contains("quali"))
            return "Sprint";

        // Qualifying with number (specific before catch-all)
        if (IsMotorsportMatch(lower, @"qualif(ying|ier)\s*(1|one)") || lower == "q1")
            return "Qualifying 1";
        if (IsMotorsportMatch(lower, @"qualif(ying|ier)\s*(2|two)") || lower == "q2")
            return "Qualifying 2";

        // Qualifying catch-all (for combined Q1+Q2 releases or F1 single qualifying)
        if (lower.Contains("qualifying") || lower.Contains("qualifier") || lower.Contains("quali"))
            return "Qualifying";

        // Warm up
        if (lower.Contains("warm up") || lower.Contains("warmup"))
            return "Warm Up";

        // Race (includes F1 "Grand Prix" and Formula E "E-Prix")
        if (lower.Contains("race") || lower.Contains("grand prix") || lower == "gp" ||
            lower.Contains("e-prix") || lower.Contains("eprix") || lower.Contains("e prix"))
            return "Race";

        return sessionName; // Return as-is if no normalization needed
    }

    /// <summary>
    /// Check if an event matches the monitored session types for a motorsport league
    /// </summary>
    /// <param name="eventTitle">The event title</param>
    /// <param name="leagueName">The league name</param>
    /// <param name="monitoredSessionTypes">Comma-separated list of monitored session types
    /// - null = all sessions monitored (default, no explicit selection)
    /// - "" (empty) = NO sessions monitored (user explicitly deselected all)
    /// - "Race,Qualifying" = only those session types monitored
    /// </param>
    /// <returns>True if the event should be monitored</returns>
    public static bool IsMotorsportSessionMonitored(string eventTitle, string leagueName, string? monitoredSessionTypes)
    {
        // null = no filter applied, monitor all sessions (default behavior)
        if (monitoredSessionTypes == null)
            return true;

        // Empty string = user explicitly selected NO session types, monitor nothing
        if (monitoredSessionTypes == "")
            return false;

        var detectedSession = DetectMotorsportSessionType(eventTitle, leagueName);

        // If we can't detect the session type, don't filter it out (be permissive)
        if (string.IsNullOrEmpty(detectedSession))
            return true;

        var monitoredList = monitoredSessionTypes.Split(',')
            .Select(s => s.Trim())
            .Where(s => !string.IsNullOrEmpty(s))
            .ToList();

        // If the list is empty after parsing (edge case), monitor nothing
        if (monitoredList.Count == 0)
            return false;

        return monitoredList.Contains(detectedSession, StringComparer.OrdinalIgnoreCase);
    }

    #region UFC Event Type Filtering

    /// <summary>
    /// Event type definition for UFC-style fighting leagues
    /// Used by the API to return available event types for UI selection
    /// </summary>
    public class FightingEventTypeDefinition
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string[] Examples { get; set; } = Array.Empty<string>();
    }

    /// <summary>
    /// Event type definitions for UFC leagues
    /// PPV = numbered events (UFC 310, 311, etc.) with full card structure
    /// FightNight = UFC Fight Night events with 2-part structure
    /// ContenderSeries = DWCS events, single episode
    /// </summary>
    public static readonly List<FightingEventTypeDefinition> UfcEventTypes = new()
    {
        new() { Id = "PPV", DisplayName = "UFC Numbered Event (PPV)", Examples = new[] { "UFC 310", "UFC 311" } },
        new() { Id = "FightNight", DisplayName = "UFC Fight Night", Examples = new[] { "UFC Fight Night", "UFC on ESPN", "TUF Finale" } },
        new() { Id = "ContenderSeries", DisplayName = "Dana White's Contender Series", Examples = new[] { "DWCS", "Contender Series" } },
    };

    public static readonly List<FightingEventTypeDefinition> WweEventTypes = new()
    {
        new() { Id = "PLE", DisplayName = "Premium Live Event (PLE)", Examples = new[] { "WrestleMania", "Royal Rumble", "SummerSlam" } },
        new() { Id = "Weekly", DisplayName = "Weekly Show", Examples = new[] { "Raw", "SmackDown", "NXT", "Main Event" } },
        new() { Id = "NxtSpecial", DisplayName = "NXT Special Event", Examples = new[] { "NXT TakeOver", "NXT Deadline", "NXT Stand & Deliver" } },
        new() { Id = "SNME", DisplayName = "Saturday Night's Main Event", Examples = new[] { "SNME" } },
    };

    public static readonly List<FightingEventTypeDefinition> AewEventTypes = new()
    {
        new() { Id = "PPV", DisplayName = "Pay-Per-View", Examples = new[] { "Revolution", "Double or Nothing", "Forbidden Door", "All In", "All Out", "Full Gear", "WrestleDream", "Worlds End" } },
        new() { Id = "Weekly", DisplayName = "Weekly Show", Examples = new[] { "Dynamite", "Rampage", "Collision" } },
        new() { Id = "Special", DisplayName = "TV Special", Examples = new[] { "Battle of the Belts", "Anniversary", "Title Tuesday", "Holiday Bash" } },
    };

    public static readonly List<FightingEventTypeDefinition> RohEventTypes = new()
    {
        new() { Id = "PPV", DisplayName = "Pay-Per-View", Examples = new[] { "Death Before Dishonor", "Final Battle", "Supercard of Honor", "Best in the World" } },
        new() { Id = "Weekly", DisplayName = "Weekly Show", Examples = new[] { "ROH on HonorClub" } },
    };

    public static readonly List<FightingEventTypeDefinition> OneEventTypes = new()
    {
        new() { Id = "Numbered", DisplayName = "ONE Numbered Event", Examples = new[] { "ONE 170", "ONE 171" } },
        new() { Id = "FightNight", DisplayName = "ONE Fight Night", Examples = new[] { "ONE Fight Night 26", "ONE Fight Night 27" } },
        new() { Id = "FridayFights", DisplayName = "ONE Friday Fights", Examples = new[] { "ONE Friday Fights 145", "ONE Lumpinee" } },
    };

    /// <summary>
    /// Get available event types for a fighting league.
    /// Supports UFC, WWE, and ONE Championship.
    /// </summary>
    public static List<FightingEventTypeDefinition> GetFightingEventTypes(string leagueName)
    {
        if (string.IsNullOrEmpty(leagueName))
            return new List<FightingEventTypeDefinition>();

        if (leagueName.Contains("UFC", StringComparison.OrdinalIgnoreCase) ||
            leagueName.Contains("Ultimate Fighting", StringComparison.OrdinalIgnoreCase))
            return UfcEventTypes;

        switch (DetectWrestlingPromotion(leagueName))
        {
            case WrestlingPromotion.Wwe:
                return WweEventTypes;
            case WrestlingPromotion.Aew:
                return AewEventTypes;
            case WrestlingPromotion.Roh:
                return RohEventTypes;
            case WrestlingPromotion.Other:
                // Fall through to ONE / unknown handling below for non-WWE/AEW/ROH
                // leagues that still match the broader IsWrestling regex (none today,
                // but kept as an extension point for NJPW / TNA / etc.).
                break;
        }

        if (IsOneChampionship(leagueName))
            return OneEventTypes;

        return new List<FightingEventTypeDefinition>();
    }

    /// <summary>
    /// Check if a fighting event should be monitored based on its event type.
    /// Detects the event type based on league (UFC, WWE, ONE) and checks against the monitored list.
    /// </summary>
    /// <param name="eventTitle">The event title (e.g., "UFC 310", "WWE Raw")</param>
    /// <param name="monitoredEventTypes">Comma-separated list of monitored event types</param>
    /// <param name="leagueName">Optional league name for WWE/ONE detection</param>
    public static bool IsFightingEventTypeMonitored(string eventTitle, string? monitoredEventTypes, string? leagueName = null)
    {
        // null = no filter applied, monitor all event types (default behavior)
        if (monitoredEventTypes == null)
            return true;

        // Empty string = user explicitly selected NO event types, monitor nothing
        if (monitoredEventTypes == "")
            return false;

        // Detect event type based on league — dispatch per wrestling
        // promotion so AEW and ROH events get classified by their own
        // detectors, not by WWE's regex.
        var detectedType = DetectFightingEventTypeName(eventTitle, leagueName);
        if (detectedType.Length == 0)
        {
            return true; // Unknown = permissive
        }

        var monitoredList = monitoredEventTypes.Split(',')
            .Select(s => s.Trim())
            .Where(s => !string.IsNullOrEmpty(s))
            .ToList();

        if (monitoredList.Count == 0)
            return false;

        return monitoredList.Contains(detectedType, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The detected fighting event type name for a title within its league's
    /// taxonomy ("Ppv", "FightNight", "Weekly", ...), or empty when the title
    /// doesn't classify. Shared by the monitored event-type filter and the
    /// {EventType} search template token.
    /// </summary>
    public static string DetectFightingEventTypeName(string eventTitle, string? leagueName = null)
    {
        switch (DetectWrestlingPromotion(leagueName))
        {
            case WrestlingPromotion.Wwe:
                var wweType = DetectWweEventType(eventTitle);
                return wweType == WweEventType.Other ? "" : wweType.ToString();
            case WrestlingPromotion.Aew:
                var aewType = DetectAewEventType(eventTitle);
                return aewType == AewEventType.Other ? "" : aewType.ToString();
            case WrestlingPromotion.Roh:
                var rohType = DetectRohEventType(eventTitle);
                return rohType == RohEventType.Other ? "" : rohType.ToString();
            default:
                if (IsOneChampionship(leagueName))
                {
                    var oneType = DetectOneEventType(eventTitle);
                    return oneType == OneEventType.Other ? "" : oneType.ToString();
                }
                var ufcType = DetectUfcEventType(eventTitle);
                return ufcType == UfcEventType.Other ? "" : ufcType.ToString();
        }
    }

    #endregion

    /// <summary>
    /// Check if sport uses multi-part episodes
    /// Only fighting sports use multi-part episodes (Early Prelims, Prelims, Main Card, Post Show)
    /// Motorsports do NOT use multi-part - each session is a separate event from Sportarr API
    /// </summary>
    public static bool UsesMultiPartEpisodes(string sport)
    {
        // Only fighting sports use multi-part episodes
        return IsFightingSport(sport);
    }

    // Trailing session designators on motorsport event titles, as the hub
    // spells them ("Mexico City Grand Prix Practice 3", "Monaco Grand
    // Prix - Qualifying", "MXGP of Portugal Race 2"). Stripped repeatedly
    // so compound suffixes like "Qualifying Race" collapse too. Anchored to
    // the END of the title so a race whose proper name contains one of
    // these words mid-title is left alone.
    private static readonly Regex WeekendSessionSuffix = new(
        @"[\s._-]*\b(free\s+practice(\s*\d)?|practice(\s*\d)?|fp[1-3]|sprint(\s+(qualifying|shootout))?|qualifying(\s*\d)?|quali|shootout|warm\s*up|race(\s*\d)?|session|testing(\s*\d)?(\s*day\s*\d)?|test(\s*\d)?(\s*day\s*\d)?|day\s*\d|q[1-3])\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The weekend (parent event) portion of a motorsport session title:
    /// "Mexico City Grand Prix Practice 3" and "Mexico City Grand Prix
    /// Qualifying" both become "Mexico City Grand Prix", so every session
    /// of the same weekend can share one folder. Titles without a
    /// recognized trailing session designator (team sports, fight cards)
    /// come back unchanged, and stripping never returns an empty string.
    /// </summary>
    public static string GetMotorsportWeekendTitle(string? eventTitle)
    {
        if (string.IsNullOrWhiteSpace(eventTitle))
        {
            return eventTitle ?? "";
        }

        var current = eventTitle.Trim();
        while (true)
        {
            var stripped = WeekendSessionSuffix.Replace(current, "").Trim();
            if (stripped.Length == 0 || stripped == current)
            {
                return current;
            }
            current = stripped;
        }
    }

    /// <summary>
    /// Clean filename for pattern matching
    /// </summary>
    private static string CleanFilename(string filename)
    {
        // Remove extension
        var nameWithoutExt = Path.GetFileNameWithoutExtension(filename);

        // Replace dots, underscores with spaces for easier matching
        return nameWithoutExt.Replace('.', ' ').Replace('_', ' ').Replace('-', ' ');
    }
}

/// <summary>
/// Represents a fight card segment
/// </summary>
public class CardSegment
{
    public string Name { get; set; }
    public int PartNumber { get; set; }
    public string[] Patterns { get; set; }

    public CardSegment(string name, int partNumber, string[] patterns)
    {
        Name = name;
        PartNumber = partNumber;
        Patterns = patterns;
    }
}

/// <summary>
/// Information about a detected event part
/// </summary>
public class EventPartInfo
{
    /// <summary>
    /// Part number (1, 2, 3, 4...)
    /// </summary>
    public int PartNumber { get; set; }

    /// <summary>
    /// Segment name (Early Prelims, Prelims, Main Card, Post Show for Fighting)
    /// </summary>
    public string SegmentName { get; set; } = string.Empty;

    /// <summary>
    /// Plex-compatible part suffix (pt1, pt2, pt3...)
    /// </summary>
    public string PartSuffix { get; set; } = string.Empty;

    /// <summary>
    /// Sport category (Fighting)
    /// </summary>
    public string SportCategory { get; set; } = string.Empty;
}

/// <summary>
/// Segment definition for API responses
/// </summary>
public class SegmentDefinition
{
    public string Name { get; set; } = string.Empty;
    public int PartNumber { get; set; }
}

/// <summary>
/// Represents a motorsport session type with patterns to detect it in event titles
/// </summary>
public class MotorsportSessionType
{
    public string Name { get; set; }
    public string[] Patterns { get; set; }

    public MotorsportSessionType(string name, string[] patterns)
    {
        Name = name;
        Patterns = patterns;
    }
}

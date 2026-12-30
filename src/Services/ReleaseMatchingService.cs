using System.Text.RegularExpressions;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;

namespace Sportarr.Api.Services;

/// <summary>
/// Validates that search results actually match the requested event so we
/// don't download wrong content.
///
/// This is critical for sports content where:
/// - Team names may match multiple events
/// - Event numbers (UFC 299, etc.) must match exactly
/// - Dates should be close to event date
/// - Wrong parts (Prelims vs Main Card) should be rejected
/// </summary>
public class ReleaseMatchingService
{
    private readonly ILogger<ReleaseMatchingService> _logger;
    private readonly SportsFileNameParser _sportsParser;
    private readonly EventPartDetector _partDetector;

    private static readonly Regex TeamGameNumberPattern = new(
        @"(?<![\p{L}\p{M}\p{N}])game[\s._-]*(?<number>0*[1-9][0-9]{0,2})(?![\p{L}\p{M}\p{N}])" +
        @"(?:[\s._]*(?:[-/&+]|and)[\s._]*(?<number>0*[1-9][0-9]{0,2})(?![\p{L}\p{M}\p{N}]))*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TeamGameDateMonthPattern = new(
        @"^[.\s_-](?<month>[0-9]{2})(?=[.\s_-]|$)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TeamGameGroupBoundaryPattern = new(
        @"(?:^|[\s._-])(?:[xh][\s._-]?26[45]|hevc|av1|vp9|(?:720|1080|2160)[pi])[\s._-]*[-\[]$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // An event season written as a split-season span, e.g. "2025-2026" or "2024/25".
    private static readonly Regex EventSplitSeasonPattern = new(
        @"^\s*(?<startYear>\d{4})\s*[-/]\s*(?<endYear>\d{2}|\d{4})\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Minimum confidence score to consider a release a valid match
    // Must have positive evidence (event number, team names, organization, etc.)
    // Starting at 0 means releases with no matching evidence won't pass
    public const int MinimumMatchConfidence = 60;

    // Common words to ignore in title matching (includes team separators like "vs", "@")
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "vs", "versus", "v", "@", "at", "in", "on", "for", "to", "and", "of",
        "1080p", "720p", "2160p", "4k", "uhd", "hd", "sd", "480p", "360p",
        "web-dl", "webdl", "webrip", "bluray", "blu-ray", "hdtv", "dvdrip", "bdrip",
        "x264", "x265", "hevc", "h264", "h265", "aac", "dts", "ac3", "atmos",
        "proper", "repack", "internal", "limited", "extended", "uncut",
        "ppv", "event", "full", "complete", "live"
    };

    private static readonly Regex AthleticsFinalPattern = new(
        @"(?<![\p{L}\p{M}\p{N}])final(?![\p{L}\p{M}\p{N}])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PreviewContentPattern = new(
        @"(?<![\p{L}\p{M}\p{N}])preview(?![\p{L}\p{M}\p{N}])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PreviewReleaseGroupSuffixPattern = new(
        @"(?:^|[\s._-])(?:[xh][._ -]?26[45]|hevc|av1|vp9)-[\p{L}\p{M}\p{N}][\p{L}\p{M}\p{N}._-]*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PreviewRenewedTechnicalSuffixPattern = new(
        @"(?=(?:^|[\s._-])(?:480|576|720|1080|2160)p[\s._-]+(?:web[\s._-]?dl|webrip|hdtv|bluray|bdrip|dvdrip)[\s._-]+(?:[xh][._ -]?26[45]|hevc|av1|vp9)-[\p{L}\p{M}\p{N}][\p{L}\p{M}\p{N}._-]*$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex WrestlingPackageLabelPattern = new(
        @"(?<![\p{L}\p{M}\p{N}])(?:zero[\s._-]*hour|buy[\s._-]*in|countdown|kick[\s._-]*off|pre[\s._-]*show|post[\s._-]*show)(?![\p{L}\p{M}\p{N}])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Non-event content patterns to reject (press conferences, interviews, build-up
    // shows, etc.), plus shortened cuts of the event itself (condensed games,
    // All-22 coaches film). Neither may fill or upgrade a full-event want.
    // Pre-compiled so DetectNonEventContent doesn't re-parse them on every release.
    private static readonly Regex[] NonEventContentPatterns = new[]
    {
        new Regex(@"\bpress[\s\.\-_]*conf", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),           // press conference, press.conf, pressconf
        new Regex(@"(?<![0-9A-Za-z])driver(?:s['’]?|['’]s)?[\s._-]*conference(?![0-9A-Za-z])", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new Regex(@"\binterview", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),                      // interview, interviews
        new Regex(@"\bbuild[\s\.\-_]*up", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),              // build up, build-up, buildup
        new Regex(@"\bpre[\s\.\-_]*show", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),              // pre show, pre-show, preshow
        new Regex(@"\bpost[\s\.\-_]*show", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),             // post show, post-show, postshow
        new Regex(@"\bpre[\s\.\-_]*\w+[\s\.\-_]*show", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), // pre-qualifying-show
        new Regex(@"\bpost[\s\.\-_]*\w+[\s\.\-_]*show", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),// post-sprint-show
        new Regex(@"\bpost[\s\.\-_]*fight", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),            // post fight, post-fight, postfight
        new Regex(@"\bpost[\s\.\-_]*race", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),             // post race, post-race, postrace
        new Regex(@"\b(?:the[\s\.\-_]*)?f1[\s\.\-_]+show\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), // The F1 Show
        new Regex(@"\bpost[\s\.\-_]*match", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),            // post match, post-match, postmatch
        new Regex(@"\bpre[\s\.\-_]*match", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),             // pre match, pre-match, prematch
        new Regex(@"\bhalf[\s\.\-_]*time[\s\.\-_]*show", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), // halftime show
        new Regex(@"\b(?:1st|first|2nd|second)[\s\.\-_]*half\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), // partial match
        new Regex(@"\bwarm[\s\.\-_]*up\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),             // warm up (F1 pre-show)
        new Regex(@"\bweekend[\s\.\-_]*warm[\s\.\-_]*up", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), // weekend warm up (Sky F1)
        new Regex(@"\bted'?s?[\s\.\-_]*\w*[\s\.\-_]*notebook", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), // Ted's Notebook
        new Regex(@"\bted[\s\.\-_]*kravitz", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),           // Ted Kravitz (Sky F1 presenter)
        new Regex(@"\b\w+[\s\.\-_]*notebook", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),          // Any Notebook
        new Regex(@"\bpaddock[\s\.\-_]*uncut", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),         // Paddock Uncut
        new Regex(@"\bchequered[\s\.\-_]*flag", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),        // Chequered Flag
        new Regex(@"\bfull[\s\.\-_]*weekend", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),          // Full Weekend compilations
        new Regex(@"\bweigh[\s\.\-_]*in", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),              // weigh in
        new Regex(@"\bfaceoff", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),                        // faceoff
        new Regex(@"\bface[\s\.\-_]*off", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),              // face off
        new Regex(@"\bembedded", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),                       // UFC Embedded
        new Regex(@"\bcountdown", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),                      // countdown shows
        new Regex(@"\bhighlights?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),                  // highlights
        new Regex(@"\breview\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),                       // review
        new Regex(@"\brecap\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),                        // recap
        new Regex(@"\banalysis\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),                     // analysis
        new Regex(@"\bbreakdown\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),                    // breakdown
        new Regex(@"\bpodcast\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),                      // podcast
        new Regex(@"\bdocumentary\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),                  // documentary
        new Regex(@"\bbehind[\s\.\-_]*the[\s\.\-_]*scenes", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), // behind the scenes
        new Regex(@"\bfeaturette\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),                   // featurette
        new Regex(@"\bpromo\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),                        // promo
        new Regex(@"\btrailer\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),                      // trailer
        new Regex(@"\blaunch\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),                       // launch
        new Regex(@"\btest[\s\.\-_]*upload\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),       // tracker test upload
        // Shortened cuts of the actual event. These ARE the event's content, but a
        // 40-minute condensed edit must never satisfy - or worse, quality-upgrade
        // and delete - a full-game want just because its resolution is higher.
        new Regex(@"\bcondensed", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),                      // condensed, condensed game
        new Regex(@"\ball[\s\.\-_]*22\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),              // All-22, All.22 coaches film
        new Regex(@"\bcoach(?:'?s|es)?[\s\.\-_]*(?:film|tape|cam)", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), // coaches film/tape/cam
    };

    private static readonly Regex _warmUpShowQualifierPattern = new(
        @"\bweekend[\s\._-]*warm[\s\._-]*up\b|\bwarm[\s\._-]*up[\s\._-]*(?:show|weekend)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Pre-season test detection — fires inside per-event ValidateRelease loop.
    private static readonly Regex _preSeasonTestRegex = new(
        @"\bpre[\s\.\-_]*season[\s\.\-_]*test",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _testDayRegex = new(
        @"\btest[\s\.\-_]*day\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Event-number patterns (UFC/Bellator/PFL/ONE/WrestleMania/SuperBowl/Week/Round/Matchday)
    // used inside fighting-event identity checks. Each is a separate compiled instance so
    // ExtractEventNumber / ExtractRoundNumber can iterate over them without re-parsing.
    private static readonly Regex _eventRaceNumberPattern =
        new(@"\bRace\s*(\d{1,3})\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // One file can hold two races, and its title says so ("Races 26 and 27").
    private static readonly Regex _releaseRaceNumberPattern =
        new(@"\bRaces?\s*(\d{1,3})(?:\s*(?:and|&|\+|,)\s*(\d{1,3}))?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _releaseRoundTokenPattern =
        new(@"\b(?:round|rd)\s*\.?\s*\d{1,2}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _teamScheduleRoundPattern =
        new(@"\b(?:week|wk|round|matchday)[\s\.\-]*(\d{1,3})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _teamScheduleRoundRangeTailPattern =
        new(@"^[\s._–-]*(?:-|–|to|thru|through)[\s._–-]*(?:(?:week|wk|round|rd|matchday)[\s._–-]*)?(\d{1,3})(?![A-Za-z0-9])(?![-./]\d{1,2}[-./]\d{2,4})(?![.,]\d{1,3}(?![0-9pi]|bit\b))",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _teamScheduleCountAfterRangePattern =
        new(@"^[\s._-]*(?:games?|of|parts?|files?|hours?|hrs?|minutes?|mins?|days?|jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:t|tember)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)(?![A-Za-z0-9])", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly string[] _fusedTeamConnectors = ["vs", "at", "v", "x"];
    private static readonly Regex[] _eventNumberPatterns = new[]
    {
        new Regex(@"UFC[\s\.\-]+(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new Regex(@"Bellator[\s\.\-]+(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new Regex(@"PFL[\s\.\-]+(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new Regex(@"ONE[\s\.\-]+(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new Regex(@"UFC[\s\.\-]+Fight[\s\.\-]+Night[\s\.\-]+(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new Regex(@"Fight[\s\.\-]+Night[\s\.\-]+(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
    };

    private static readonly Regex[] _eventOrderPatterns = new[]
    {
        new Regex(@"WrestleMania[\s\.\-]+(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new Regex(@"Super[\s\.\-]+Bowl[\s\.\-]+([LXVI]+|\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
    };

    // A week, round or matchday number places an event in its season. Every
    // series has a Round 4, so this number does not say which series it is.
    private static readonly Regex[] _slotOrderPatterns = new[]
    {
        new Regex(@"Week[\s\.\-]+(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new Regex(@"Round[\s\.\-]+(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new Regex(@"Matchday[\s\.\-]+(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
    };

    private static readonly Regex _seriesEpisodeTokenRegex = new(
        @"(?<![A-Za-z0-9])S\d{1,4}[EW]\d{1,3}(?![0-9])", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _labelWordRegex = new(@"[A-Za-z][A-Za-z0-9']*", RegexOptions.Compiled);

    private static readonly Regex[] _roundNumberPatterns = new[]
    {
        new Regex(@"(?<![0-9A-Za-z])Round[\s\._\-]*(\d+)(?![0-9A-Za-z])", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new Regex(@"(?<![0-9A-Za-z])Rd[\s\._\-]*(\d+)(?![0-9A-Za-z])", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        // German release names write "Runde 5" (issue #443).
        new Regex(@"(?<![0-9A-Za-z])Runde[\s\._\-]*(\d+)(?![0-9A-Za-z])", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        // Russian release names write "Этап 21" for round 21.
        new Regex(@"(?<![\p{L}\p{N}])Этап[\s\._\-]*(\d+)(?![\p{L}\p{N}])", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new Regex(@"(?<![0-9A-Za-z])R(\d{1,2})(?![0-9A-Za-z])", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        // Year X can identify rounds outside Formula 1. Check explicit tokens first.
        new Regex(@"(?<![0-9A-Za-z])20[12]\dx(\d{1,2})(?![0-9A-Za-z])", RegexOptions.Compiled | RegexOptions.IgnoreCase), // 2026x02
    };

    // A year index with up to three digits ("2026x109"). Some groups number
    // every session of the season. No season has 100 rounds, so the round
    // pattern above keeps its two-digit limit. This pattern only finds the
    // token.
    private static readonly Regex _yearIndexPattern = new(
        @"(?<![0-9A-Za-z])20[12]\dx\d{1,3}(?![0-9A-Za-z])", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex _splitSeparatorsRegex = new(
        @"[\s\.\-_]+",
        RegexOptions.Compiled);

    private static readonly Regex _dayNumberRegex = new(
        @"\bday\s*(\d+)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ReleaseStagePattern = new(
        @"\bstage\s*(\d{1,3})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex RallyStagePattern = new(
        @"\b(?:ss|stage)\s*(\d{1,3})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex WomensCategoryPattern = new(
        @"\b(?:women|womens|female|femmes?)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex GolfNumberedRoundPattern = new(
        @"\bround\s*(?<round>[1-4])\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex GolfOrdinalRoundPattern = new(
        @"\b(?<round>[1-4])\s+round\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex GolfNamedRoundPattern = new(
        @"\b(?<round>first|second|third|fourth|final)\s+round\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex StandaloneYearPattern = new(
        @"(?<!\d)(?<year>(?:19|20)\d{2})(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Bounded cache for the dynamic `\b{Regex.Escape(name)}\b` lookups that
    // happen inside ContainsTeamName and AliasMatchesRelease. Team and league
    // alternate-name lists rarely exceed a few hundred unique tokens across
    // an entire library, so the cap is generous but guards against unbounded
    // growth on weird input. Concurrent because the matcher runs in parallel
    // across indexers.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> _wordBoundaryCache
        = new(StringComparer.OrdinalIgnoreCase);
    private const int WordBoundaryCacheMax = 4096;

    private static Regex GetWordBoundaryRegex(string token)
    {
        if (_wordBoundaryCache.TryGetValue(token, out var cached)) return cached;

        var fresh = new Regex(
            $@"\b{Regex.Escape(token)}\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Best-effort cache add — under contention the same regex might be
        // built twice. That's fine; only one ends up in the dictionary and
        // GC reclaims the loser.
        if (_wordBoundaryCache.Count < WordBoundaryCacheMax)
        {
            _wordBoundaryCache.TryAdd(token, fresh);
        }
        return fresh;
    }

    // Cache these pure results because RSS sync checks each title many times.
    // Preserve case because NormalizeTitle does not fold it.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _normalizeTitleCache
        = new(StringComparer.Ordinal);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> _nonEventContentCache
        = new(StringComparer.Ordinal);
    private const int TitleCacheMax = 16384;
    private static int _normalizeTitleCacheClearing;
    private static int _nonEventContentCacheClearing;

    // Clear each cache at the cap to limit memory use.
    private static void AddBounded<TValue>(
        System.Collections.Concurrent.ConcurrentDictionary<string, TValue> cache, string key, TValue value,
        ref int clearing)
    {
        if (cache.Count >= TitleCacheMax && System.Threading.Interlocked.CompareExchange(ref clearing, 1, 0) == 0)
        {
            try
            {
                if (cache.Count >= TitleCacheMax)
                    cache.Clear();
            }
            finally
            {
                System.Threading.Volatile.Write(ref clearing, 0);
            }
        }
        cache.TryAdd(key, value);
    }

    // Team name variations are now in TeamNameVariationData.cs (shared with ReleaseMatchScorer)

    public ReleaseMatchingService(
        ILogger<ReleaseMatchingService> logger,
        SportsFileNameParser sportsParser,
        EventPartDetector partDetector)
    {
        _logger = logger;
        _sportsParser = sportsParser;
        _partDetector = partDetector;
    }

    /// <summary>
    /// Validate that a release actually matches the requested event.
    /// Returns a match result with confidence score and any rejection reasons.
    /// </summary>
    /// <param name="release">The release to validate</param>
    /// <param name="evt">The event to match against</param>
    /// <param name="requestedPart">Optional specific part requested (e.g., "Main Card", "Prelims")</param>
    /// <param name="enableMultiPartEpisodes">Whether multi-part episodes are enabled. When false, rejects releases with detected parts (Main Card, Prelims, etc.)</param>
    /// <param name="preParsed">Optional pre-parsed result for the release. Callers that match a single release against many events
    /// (RssSync.FindMatchingEvent and similar) should parse once outside the per-event loop and pass the result here so this method
    /// doesn't re-run the sports-pattern regex chain on every iteration. When null, this method parses internally — preserves the
    /// behavior of one-off callers that aren't in a hot loop.</param>
    /// <summary>
    /// Parse a release title via the underlying sports filename parser.
    /// Exposed so callers that match a single release against many
    /// events (e.g. RssSync.FindMatchingEvent) can parse once outside
    /// the per-event loop and pass the result into ValidateRelease.
    /// </summary>
    public SportsParseResult ParseRelease(string releaseTitle)
        => _sportsParser.Parse(releaseTitle);

    /// <summary>
    /// True when a release names any part that matches the requested part or a
    /// monitored part. Used only when the accept-any-monitored-part setting is on.
    /// </summary>
    private static bool NamesAnyMonitoredPart(string? releaseTitle, Event evt, string requestedPart)
    {
        var named = Helpers.PartIdentityResolver.NamedPartNames(releaseTitle, evt.Sport, evt.Title, evt.League?.Name);
        if (named.Any(name => EventPartDetector.PartNamesMatch(name, requestedPart)))
            return true;
        // Null/empty monitored parts means every part is monitored.
        var monitoredParts = evt.MonitoredParts ?? evt.League?.MonitoredParts;
        if (string.IsNullOrWhiteSpace(monitoredParts))
            return named.Count > 0;
        var monitored = monitoredParts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return named.Any(name => EventPartDetector.IsMonitored(monitored, name));
    }

    /// <summary>
    /// Look up the per-indexer EarlyReleaseLimit (days) for a given release.
    /// Returns null if the release has no indexer id, the lookup is missing,
    /// or the indexer doesn't have a limit configured. Callers thread the dict
    /// through from a single DB read per search batch.
    /// </summary>
    public static int? ResolveEarlyReleaseLimit(
        ReleaseSearchResult release,
        IReadOnlyDictionary<int, int?>? earlyReleaseLimitsByIndexer)
    {
        if (earlyReleaseLimitsByIndexer is null || !release.IndexerId.HasValue)
            return null;
        return earlyReleaseLimitsByIndexer.TryGetValue(release.IndexerId.Value, out var limit) ? limit : null;
    }

    public ReleaseMatchResult ValidateRelease(
        ReleaseSearchResult release,
        Event evt,
        string? requestedPart = null,
        bool enableMultiPartEpisodes = true,
        SportsParseResult? preParsed = null,
        int? earlyReleaseLimitDays = null,
        IReadOnlyList<int>? roundRaceNumbers = null,
        IReadOnlyCollection<League>? knownLeagues = null,
        IReadOnlyCollection<Event>? datePeers = null,
        bool acceptAnyMonitoredPart = false)
    {
        var result = new ReleaseMatchResult
        {
            ReleaseName = release.Title,
            EventTitle = evt.Title
        };
        var formulaOne = evt.League?.Name.Contains("Formula 1", StringComparison.OrdinalIgnoreCase) == true;
        var ambiguousFormulaOneYearX = formulaOne &&
            _yearIndexPattern.IsMatch(release.Title) &&
            !_roundNumberPatterns.Take(_roundNumberPatterns.Length - 1)
                .Any(pattern => pattern.IsMatch(release.Title));

        // These lines run once per candidate release per event. At Debug they
        // buried every other subsystem and rotated support logs away in
        // minutes, so they stay at Trace.
        _logger.LogTrace("[Release Matching] Validating: '{Release}' against event '{Event}'",
            release.Title, evt.Title);

        // VALIDATION 0: Reject non-event content (press conferences, interviews, etc.)
        // This must be checked FIRST before any other validation.
        // Exception: Highlights releases are allowed through when the league
        // opts in (League.AllowHighlights) — short-format sports like sumo
        // ship each day as a multi-hour Live cut and a short Highlights cut,
        // and some users specifically want the highlights.
        var nonEventContent = IsPreviewContent(release.Title) && !PreviewContentPattern.IsMatch(evt.Title)
            ? "Preview"
            : DetectNonEventContent(release.Title);
        if (nonEventContent != null)
        {
            var detectedRequestedPart = enableMultiPartEpisodes && !string.IsNullOrWhiteSpace(requestedPart)
                ? _partDetector.DetectPart(release.Title, evt.Sport ?? "Fighting", evt.Title, evt.League?.Name)
                : null;
            var isWrestlingPackageLabel = nonEventContent is "Pre-show" or "Countdown Show" or "Post-event Show";
            var remainingNonEventContent = isWrestlingPackageLabel
                ? DetectNonEventContent(WrestlingPackageLabelPattern.Replace(release.Title, " "))
                : nonEventContent;
            var selectedWrestlingPackage = isWrestlingPackageLabel &&
                remainingNonEventContent == null &&
                EventPartDetector.DetectWrestlingPromotion(evt.League?.Name) !=
                    EventPartDetector.WrestlingPromotion.Other &&
                detectedRequestedPart != null &&
                EventPartDetector.PartNamesMatch(detectedRequestedPart.SegmentName, requestedPart) &&
                SearchNormalizationService.EvaluateCombatIdentity(
                    release.Title,
                    evt.Title ?? string.Empty,
                    evt.League?.Name,
                    evt.Sport,
                    requestedPart,
                    enableMultiPartEpisodes) == CombatIdentityMatch.Match;
            var highlightsAllowed =
                string.Equals(nonEventContent, "Highlights", StringComparison.OrdinalIgnoreCase)
                && (evt.League?.AllowHighlights ?? false);
            var scheduledWarmUp =
                string.Equals(nonEventContent, "Warm-up Show", StringComparison.OrdinalIgnoreCase) &&
                EventPartDetector.DetectMotorsportSessionIdentity(
                    evt.Title, evt.League?.Name, releaseTitle: false) == "Warm Up" &&
                EventPartDetector.DetectMotorsportSessionIdentity(
                    release.Title, evt.League?.Name, releaseTitle: true) == "Warm Up" &&
                !_warmUpShowQualifierPattern.IsMatch(release.Title);

            if (highlightsAllowed || selectedWrestlingPackage || scheduledWarmUp)
            {
                _logger.LogTrace("[Release Matching] Allowing selected package for '{Event}': '{Release}'",
                    evt.Title, release.Title);
            }
            else
            {
                result.Confidence = 0;
                result.IsHardRejection = true;
                result.Rejections.Add($"Non-event content detected: {nonEventContent}");
                _logger.LogTrace("[Release Matching] Hard rejection: non-event content '{ContentType}' detected in '{Release}'",
                    nonEventContent, release.Title);
                return result;
            }
        }

        // VALIDATION 0b: Reject releases posted more than seven days before an event.
        // A positive indexer limit can tighten this cutoff.
        //
        // Normalise both sides to UTC instants before comparing. release.PublishDate
        // comes off indexer feeds as DateTimeKind.Utc, but evt.EventDate is hydrated
        // by EventDateConverter via DateTime.TryParse, which strips +00:00 offsets
        // into DateTimeKind.Local under the container's clock. C# DateTime ordering
        // compares raw ticks across mixed kinds without TZ conversion, so a late-
        // Eastern event whose UTC instant rolls into the next day would compare
        // against a UTC publishDate by raw clock-time, letting genuine pre-event
        // scene fakes slip through (or rejecting legitimate releases) depending on
        // which side of the timezone offset the cutoff happened to fall.
        if (release.PublishDate != default && evt.EventDate != default)
        {
            const int defaultEarlyReleaseLimitDays = 7;
            var effectiveEarlyReleaseLimitDays = earlyReleaseLimitDays is > 0
                ? Math.Min(earlyReleaseLimitDays.Value, defaultEarlyReleaseLimitDays)
                : defaultEarlyReleaseLimitDays;
            var publishUtc = release.PublishDate.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(release.PublishDate, DateTimeKind.Utc)
                : release.PublishDate.ToUniversalTime();
            var eventUtc = evt.EventDate.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(evt.EventDate, DateTimeKind.Utc)
                : evt.EventDate.ToUniversalTime();
            var publishCutoff = eventUtc.AddDays(-effectiveEarlyReleaseLimitDays);
            if (publishUtc < publishCutoff)
            {
                result.Confidence -= 100;
                result.IsHardRejection = true;
                result.Rejections.Add($"Release posted {(eventUtc - publishUtc).TotalHours:F1}h before event aired, exceeds {effectiveEarlyReleaseLimitDays}d early-release limit");
                // Matches the log level used by every other Hard rejection
                // branch in this method — the rejection is the matcher
                // doing its job, not an operator-actionable event, and
                // an RSS poll can fire this dozens of times per minute
                // when an indexer publishes old back-catalogue content
                // alongside fresh releases.
                _logger.LogDebug(
                    "[Release Matching] Hard rejection: pre-event release '{Release}' posted {PubDate} for event {EventDate} (limit {Limit}d)",
                    release.Title, publishUtc, eventUtc, effectiveEarlyReleaseLimitDays);
                return result;
            }
        }

        // Parse the release title using sports-specific parser. Hot-loop
        // callers pass a pre-parsed result via preParsed so the same
        // release title isn't re-parsed once per monitored event.
        var parseResult = preParsed ?? _sportsParser.Parse(release.Title);

        // AUTHORITATIVE ID TOKEN (docs/RELEASE_NAMING.md): a release tagged
        // sportarr-ev-XXXXXXX in its name, or carrying a "sportarrid"
        // torznab/newznab attribute from the indexer, names its event
        // exactly. When the tagged id matches this event's canonical id,
        // that IS the match - no fuzzy team/date/round arithmetic can
        // improve on it. When it names a DIFFERENT event, this release is
        // definitively not for this event, regardless of how similar the
        // titles read. A token that doesn't correspond to this event's id
        // because the local event has no canonical id (legacy row) falls
        // through to normal fuzzy matching. The in-name token wins over the
        // indexer attribute when both are present.
        var releaseTokenId = parseResult.SportarrEventId ?? release.SportarrEventId;
        if (!string.IsNullOrEmpty(releaseTokenId) &&
            !string.IsNullOrEmpty(evt.ExternalId) &&
            evt.ExternalId.StartsWith("ev-", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(evt.ExternalId, releaseTokenId, StringComparison.OrdinalIgnoreCase))
            {
                result.Confidence = 100;
                result.IsMatch = true;
                result.MatchReasons.Add($"Sportarr id token match ({releaseTokenId})");
                _logger.LogTrace("[Release Matching] Id token match: '{Release}' is tagged {Token} = event '{Event}'",
                    release.Title, releaseTokenId, evt.Title);
                return result;
            }

            result.Confidence = 0;
            result.IsHardRejection = true;
            result.Rejections.Add($"Release is tagged for a different event ({releaseTokenId}, this event is {evt.ExternalId})");
            _logger.LogTrace("[Release Matching] Id token mismatch: '{Release}' is tagged {Token}, event '{Event}' is {EventId}",
                release.Title, releaseTokenId, evt.Title, evt.ExternalId);
            return result;
        }

        // League id token (pack releases): a league id alone can't confirm a
        // specific event - the pack's season/date text still has to do that -
        // so a MATCHING league only records a reason and falls through to
        // fuzzy scoring. But a pack tagged for a DIFFERENT league is
        // definitively not this event's pack, however similar the names read
        // (World Cup vs World Snooker being the canonical confusion).
        var releaseLeagueId = parseResult.SportarrLeagueId ?? release.SportarrLeagueId;
        if (!string.IsNullOrEmpty(releaseLeagueId) &&
            !string.IsNullOrEmpty(evt.League?.ExternalId) &&
            evt.League.ExternalId.StartsWith("lg-", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(evt.League.ExternalId, releaseLeagueId, StringComparison.OrdinalIgnoreCase))
            {
                result.MatchReasons.Add($"Sportarr league id token match ({releaseLeagueId})");
            }
            else
            {
                result.Confidence = 0;
                result.IsHardRejection = true;
                result.Rejections.Add($"Release is tagged for a different league ({releaseLeagueId}, this league is {evt.League.ExternalId})");
                _logger.LogTrace("[Release Matching] League id token mismatch: '{Release}' is tagged {Token}, league '{League}' is {LeagueId}",
                    release.Title, releaseLeagueId, evt.League.Name, evt.League.ExternalId);
                return result;
            }
        }

        var motoGpIdentity = MotoGpGrandPrixIdentity.Evaluate(
            release.Title, evt, ExtractRoundNumber(release.Title), parseResult.EventDate);
        if (motoGpIdentity is MotoGpGrandPrixMatch.Conflict or MotoGpGrandPrixMatch.Insufficient)
        {
            result.Confidence = 0;
            result.IsHardRejection = true;
            result.Rejections.Add(motoGpIdentity == MotoGpGrandPrixMatch.Conflict
                ? "Location mismatch: release names a different MotoGP Grand Prix"
                : "Release does not identify the selected MotoGP Grand Prix");
            return result;
        }
        if (motoGpIdentity == MotoGpGrandPrixMatch.Location)
        {
            result.Confidence += 25;
            result.MatchReasons.Add("MotoGP Grand Prix location matches");
        }

        // Normalize titles for comparison (includes diacritic removal)
        var normalizedRelease = NormalizeTitle(release.Title);
        var normalizedEvent = NormalizeTitle(evt.Title);

        // Determine if this is a team sport event using string fields (always available, unlike navigation properties)
        var isTeamSport = !string.IsNullOrEmpty(evt.HomeTeamName) && !string.IsNullOrEmpty(evt.AwayTeamName);
        var isChineseCbaSeasonPack = release.IsPack && LeagueReleaseNamePolicy.IsChineseCbaSeasonPack(evt);
        var hasChineseCbaSeasonPackIdentity = isChineseCbaSeasonPack &&
            LeagueReleaseNamePolicy.HasChineseCbaSeasonPackIdentity(release.Title, evt);
        if (isChineseCbaSeasonPack && !hasChineseCbaSeasonPackIdentity)
        {
            result.Confidence = 0;
            result.IsHardRejection = true;
            result.Rejections.Add("Release league or season conflicts with the selected season pack");
            return result;
        }
        if (CricketRugbyReleaseNamePolicy.HasIdentityConflict(release.Title, evt))
        {
            result.Confidence = 0;
            result.IsHardRejection = true;
            result.Rejections.Add("Release competition or match identity conflicts with the event");
            return result;
        }
        if (LeagueReleaseNamePolicy.HasIdentityConflict(release.Title, evt))
        {
            result.Confidence = 0;
            result.IsHardRejection = true;
            result.Rejections.Add("Release competition or stage conflicts with the event");
            return result;
        }
        if (LeagueReleaseNamePolicy.HasUnresolvedSupercarsRaceIdentity(release.Title, evt) &&
            roundRaceNumbers is not { Count: > 0 })
        {
            result.Rejections.Add("Supercars race number is relative to its round and needs the round schedule");
            return result;
        }
        if (LeagueReleaseNamePolicy.EvaluateSupercarsRoundRaceIdentity(
                release.Title, evt, roundRaceNumbers) == false)
        {
            result.Confidence = 0;
            result.IsHardRejection = true;
            result.Rejections.Add("Supercars race number does not match the event's race in this round");
            return result;
        }
        if (CricketRugbyReleaseNamePolicy.HasStrongEventIdentity(release.Title, evt))
        {
            result.Confidence += 20;
            result.MatchReasons.Add("Competition and participant identity match");
        }
        var hasLeagueReleaseIdentity = LeagueReleaseNamePolicy.HasStrongEventIdentity(release.Title, evt) ||
            hasChineseCbaSeasonPackIdentity;
        var hasExactTeamGameIdentity = LeagueReleaseNamePolicy.HasExactTeamGameIdentity(release.Title, evt);
        if (hasLeagueReleaseIdentity)
        {
            result.Confidence += evt.League?.Name.Contains("World Snooker", StringComparison.OrdinalIgnoreCase) == true
                ? 31
                : LeagueReleaseNamePolicy.UsesCompleteCatalogIdentity(evt) ? 50 : 25;
            result.MatchReasons.Add("Competition and event identity match");
        }
        var isFighting = EventPartDetector.IsFightingSport(evt.Sport ?? "");
        var combatIdentity = isFighting
            ? SearchNormalizationService.EvaluateCombatIdentity(
                release.Title,
                evt.Title ?? string.Empty,
                evt.League?.Name,
                evt.Sport,
                requestedPart,
                enableMultiPartEpisodes)
            : CombatIdentityMatch.Unknown;
        var isTennis = string.Equals(evt.Sport, "Tennis", StringComparison.OrdinalIgnoreCase);
        var isCycling = string.Equals(evt.Sport, "Cycling", StringComparison.OrdinalIgnoreCase);
        var isGolf = string.Equals(evt.Sport, "Golf", StringComparison.OrdinalIgnoreCase);
        var isNascarCup = evt.League?.Name.Contains("NASCAR Cup", StringComparison.OrdinalIgnoreCase) == true;
        var isNascarNonCup = !isNascarCup &&
            evt.League?.Name.Contains("NASCAR", StringComparison.OrdinalIgnoreCase) == true;
        var isWrc = evt.League?.Name.Contains("WRC", StringComparison.OrdinalIgnoreCase) == true ||
                    evt.League?.Name.Contains("World Rally", StringComparison.OrdinalIgnoreCase) == true;
        var isWorldSuperbike = EventPartDetector.IsWorldSuperbikeLeague(evt.League?.Name);
        var isLeMans24 = evt.League?.Name.Contains("WEC", StringComparison.OrdinalIgnoreCase) == true &&
                         Regex.IsMatch(normalizedEvent, @"\b24\s+hours\s+of\s+le\s+mans\b", RegexOptions.IgnoreCase);
        var nascarLocationDateIdentity = isNascarCup &&
            SearchNormalizationService.HasExactDateAndLocationMatch(
                release.Title,
                evt.Venue,
                evt.Location,
                parseResult.EventDate,
                (evt.BroadcastDate ?? evt.EventDate).Date);
        var nascarNonCupLocationDateIdentity = isNascarNonCup &&
            SearchNormalizationService.HasExactDateAndLocationMatch(
                release.Title,
                evt.Venue,
                evt.Location,
                parseResult.EventDate,
                (evt.BroadcastDate ?? evt.EventDate).Date) &&
            SearchNormalizationService.HasMatchingNascarSeries(release.Title, evt.League?.Name) &&
            !SearchNormalizationService.HasConflictingNascarSession(
                release.Title, evt.Title ?? string.Empty);
        var nascarExactNonCupTitle = isNascarNonCup &&
            ContainsWholeWord(normalizedRelease, normalizedEvent);
        var nascarNamedIdentity = isNascarCup &&
            (normalizedRelease.Contains(normalizedEvent, StringComparison.OrdinalIgnoreCase) ||
             nascarLocationDateIdentity) || nascarExactNonCupTitle || nascarNonCupLocationDateIdentity;
        var nascarReleaseRound = isNascarCup || isNascarNonCup ? ExtractRoundNumber(release.Title) : null;
        var nascarEventRound = (isNascarCup || isNascarNonCup) &&
            int.TryParse(evt.Round, out var parsedNascarEventRound)
            ? parsedNascarEventRound
            : (int?)null;
        var nascarRoundIdentity = nascarReleaseRound.HasValue &&
                                  nascarEventRound.HasValue &&
                                  nascarReleaseRound == nascarEventRound;
        var nascarSessionConflict = (isNascarCup || isNascarNonCup) &&
            SearchNormalizationService.HasConflictingNascarSession(
                release.Title, evt.Title ?? string.Empty);
        var nascarSessionMatch = (isNascarCup || isNascarNonCup) &&
            SearchNormalizationService.HasMatchingNascarSession(
                release.Title, evt.Title ?? string.Empty);

        if (SearchNormalizationService.HasConflictingNascarSeries(
                release.Title, evt.Title ?? string.Empty, evt.League?.Name))
        {
            result.Confidence = 0;
            result.IsHardRejection = true;
            result.Rejections.Add("NASCAR release is from another series");
            return result;
        }

        if ((isNascarCup || isNascarNonCup) && SearchNormalizationService.HasConflictingNascarRaceDistance(
                release.Title, evt.Title ?? string.Empty))
        {
            result.Confidence = 0;
            result.IsHardRejection = true;
            result.Rejections.Add("NASCAR race distance does not match the event");
            return result;
        }

        if ((isNascarCup || isNascarNonCup) &&
            !nascarNamedIdentity && !nascarRoundIdentity && !nascarSessionConflict)
        {
            result.Confidence = 0;
            result.IsHardRejection = true;
            result.Rejections.Add("NASCAR release does not identify the selected race");
            return result;
        }

        if (isWrc)
        {
            var eventStage = ExtractRallyStageNumber(normalizedEvent);
            var releaseStage = ExtractRallyStageNumber(normalizedRelease);
            if (eventStage.HasValue && releaseStage != eventStage)
            {
                result.Confidence = 0;
                result.IsHardRejection = true;
                result.Rejections.Add(releaseStage.HasValue
                    ? $"Rally stage mismatch: release is Stage {releaseStage}, event is Stage {eventStage}"
                    : $"Rally stage missing: event is Stage {eventStage}");
                return result;
            }

            if (!eventStage.HasValue && releaseStage.HasValue)
            {
                result.Confidence = 0;
                result.IsHardRejection = true;
                result.Rejections.Add("Rally stage release cannot satisfy a full rally event");
                return result;
            }

            if (eventStage.HasValue &&
                !SearchNormalizationService.HasRallyIdentityMatch(release.Title, evt.Title ?? string.Empty))
            {
                result.Confidence = 0;
                result.IsHardRejection = true;
                result.Rejections.Add("Rally release does not identify the selected rally");
                return result;
            }

            if (eventStage.HasValue)
            {
                result.Confidence += 30;
                result.MatchReasons.Add($"Rally stage matches: Stage {eventStage}");
            }
        }

        if (isLeMans24 && HasStrongIndividualTitleIdentity(normalizedRelease, normalizedEvent))
        {
            result.Confidence += 30;
            result.MatchReasons.Add("Named endurance race matches");
        }

        if (nascarLocationDateIdentity || nascarNonCupLocationDateIdentity)
        {
            result.Confidence += 30;
            result.MatchReasons.Add("NASCAR venue and date match");
        }

        if (nascarExactNonCupTitle &&
            parseResult.EventDate?.Date == (evt.BroadcastDate ?? evt.EventDate).Date &&
            SearchNormalizationService.HasMatchingNascarSeries(release.Title, evt.League?.Name))
        {
            result.Confidence += 20;
            result.MatchReasons.Add("Named NASCAR race and series match");
        }

        var isTeamPack = isTeamSport && PackImportBoundary.IsPackRelease(release.Title, release.IsPack,
            release.SportarrLeagueId, release.SportarrEventId);
        if (isTeamSport)
        {
            var releaseRoundMatch = _teamScheduleRoundPattern.Match(release.Title);
            var hasExactPreseasonDate = SearchNormalizationService.HasExactDatedPreseasonIdentity(
                release.Title, parseResult.EventDate, evt);
            if (releaseRoundMatch.Success &&
                int.TryParse(releaseRoundMatch.Groups[1].Value, out var scheduleRound) &&
                int.TryParse(evt.Round, out var eventRound) &&
                scheduleRound != eventRound &&
                !(isTeamPack && TeamScheduleRoundRangeIncludesEvent(release.Title, releaseRoundMatch,
                    scheduleRound, eventRound)) &&
                !(eventRound == 500 && hasExactPreseasonDate))
            {
                result.Confidence = 0;
                result.IsHardRejection = true;
                result.Rejections.Add($"Round mismatch: release is round {scheduleRound}, event is round {eventRound}");
                return result;
            }
        }

        if (isTeamSport && !isTeamPack)
        {
            var releaseGames = ExtractTeamGameNumbers(release.Title, stripReleaseGroup: true, parseResult.EventDate);
            if (releaseGames.Count > 0)
            {
                var eventGames = ExtractTeamGameNumbers(evt.Title, stripReleaseGroup: false);
                var conflictingGame = eventGames.Count == 1 && !releaseGames.SetEquals(eventGames);
                var unidentifiedGame = !parseResult.EventDate.HasValue &&
                    !hasExactTeamGameIdentity &&
                    !releaseGames.SetEquals(eventGames);
                if (releaseGames.Count > 1 || conflictingGame || unidentifiedGame)
                {
                    result.Confidence = 0;
                    result.IsHardRejection = true;
                    result.Rejections.Add(conflictingGame
                        ? "Game number conflicts with the event title"
                        : "Game identity is ambiguous: release needs a date or matching game number in the event title");
                    return result;
                }
            }
        }

        // Location variation matching is ONLY useful for non-team sports (F1, UFC, etc.)
        // where the event title contains location names (e.g., "Mexico Grand Prix" vs "Mexican Grand Prix")
        // For team sports, city names like "Los Angeles" trigger location aliases ("LA") inappropriately,
        // which can boost confidence for wrong team matchups
        if (!isTeamSport)
        {
            var isLocationVariationMatch = SearchNormalizationService.IsReleaseMatch(release.Title, evt.Title);
            if (isLocationVariationMatch && !normalizedRelease.Contains(normalizedEvent, StringComparison.OrdinalIgnoreCase))
            {
                result.Confidence += 15;
                result.MatchReasons.Add("Location/naming variation match");
                _logger.LogTrace("[Release Matching] Location variation match: release uses alternate location name");
            }
        }

        // VALIDATION 0: Contender Series season and week. Its releases carry no
        // card number or year, so "S10W04" is what names the event.
        var contenderWeek = ReleaseMatchScorer.ContenderSeriesWeekMatches(normalizedRelease, normalizedEvent);
        if (contenderWeek == false)
        {
            result.Confidence = 0;
            result.IsHardRejection = true;
            result.Rejections.Add("Contender Series season or week differs from the event");
            return result;
        }
        if (contenderWeek == true)
        {
            result.Confidence += 60;
            result.MatchReasons.Add("Contender Series season and week match");
        }

        // VALIDATION 1: Event number match (UFC 299, Bellator 300, etc.)
        var eventNumberMatch = ValidateEventNumber(release.Title, evt);
        if (eventNumberMatch.HasValue)
        {
            if (eventNumberMatch.Value)
            {
                result.Confidence += 40;
                result.MatchReasons.Add(IsSlotNumbered(evt.Title) || IsSlotNumbered(release.Title)
                    ? "Week or round number matches"
                    : "Event number matches");
            }
            else
            {
                result.Confidence -= 50;
                result.Rejections.Add("Event number mismatch");
                _logger.LogTrace("[Release Matching] Event number mismatch for '{Release}'", release.Title);
            }
        }

        // VALIDATION 1b: Fighting event-type match (UFC PPV vs UFC Fight Night, etc.)
        // Numbered fighting events from different sub-categories share a number space.
        // "UFC Fight Night 50" matches "UFC 50" PPV under VALIDATION 1 because both
        // extract 50 — but they are entirely different events from different decades
        // (Fight Night 50 = 2014, UFC 50 = 2004). Ditto WWE PLE vs Weekly show, ONE
        // Numbered vs ONE Fight Night vs Friday Fights. Hard-reject when the release
        // and event are confidently classified into different sub-categories within
        // the same league family.
        if (isFighting)
        {
            var leagueName = evt.League?.Name ?? evt.Title;
            string? releaseSubcategory = null;
            string? eventSubcategory = null;

            if (leagueName.Contains("UFC", StringComparison.OrdinalIgnoreCase) ||
                leagueName.Contains("Ultimate Fighting", StringComparison.OrdinalIgnoreCase))
            {
                var rt = EventPartDetector.DetectUfcEventType(release.Title);
                var et = EventPartDetector.DetectUfcEventType(evt.Title);
                if (rt != EventPartDetector.UfcEventType.Other && et != EventPartDetector.UfcEventType.Other)
                {
                    releaseSubcategory = $"UFC.{rt}";
                    eventSubcategory = $"UFC.{et}";
                }
            }
            else if (leagueName.Contains("WWE", StringComparison.OrdinalIgnoreCase) ||
                     leagueName.Contains("AEW", StringComparison.OrdinalIgnoreCase) ||
                     leagueName.Contains("Wrestling", StringComparison.OrdinalIgnoreCase))
            {
                var rt = EventPartDetector.DetectWweEventType(release.Title);
                var et = EventPartDetector.DetectWweEventType(evt.Title);
                if (rt != EventPartDetector.WweEventType.Other && et != EventPartDetector.WweEventType.Other)
                {
                    releaseSubcategory = $"WWE.{rt}";
                    eventSubcategory = $"WWE.{et}";
                }
            }
            else if (string.Equals(leagueName, "ONE", StringComparison.OrdinalIgnoreCase) ||
                     leagueName.Contains("ONE Championship", StringComparison.OrdinalIgnoreCase) ||
                     leagueName.Contains("ONE FC", StringComparison.OrdinalIgnoreCase))
            {
                var rt = EventPartDetector.DetectOneEventType(release.Title);
                var et = EventPartDetector.DetectOneEventType(evt.Title);
                if (rt != EventPartDetector.OneEventType.Other && et != EventPartDetector.OneEventType.Other)
                {
                    releaseSubcategory = $"ONE.{rt}";
                    eventSubcategory = $"ONE.{et}";
                }
            }

            if (releaseSubcategory != null && eventSubcategory != null && releaseSubcategory != eventSubcategory)
            {
                result.Confidence -= 100;
                result.IsHardRejection = true;
                result.Rejections.Add($"Event type mismatch: release is {releaseSubcategory}, event is {eventSubcategory}");
                _logger.LogTrace("[Release Matching] Hard rejection: event type mismatch ({ReleaseType} vs {EventType}): '{Release}'",
                    releaseSubcategory, eventSubcategory, release.Title);
            }
        }

        // VALIDATION 2: Team names match (for team sports)
        // Uses string fields (HomeTeamName/AwayTeamName) which are always available,
        // unlike navigation properties (HomeTeam/AwayTeam) which require .Include() and
        // were missing in RssSyncService — causing team validation to be completely bypassed during RSS sync
        if (isTeamSport)
        {
            if (evt.League != null &&
                FootballReleaseNamePolicy.NamesDifferentCompetition(release.Title, evt.League.Name))
            {
                result.Confidence -= 100;
                result.IsHardRejection = true;
                result.Rejections.Add("Different competition found in release");
            }

            if (evt.League != null &&
                FootballReleaseNamePolicy.IsEnglishWomensSuperLeague(evt.League.Name) &&
                !TitleNamesLeague(release.Title, evt.League) &&
                !(ContainsCanonicalTeamOrUserAlias(normalizedRelease, evt.HomeTeamName!, evt.HomeTeam) &&
                  ContainsCanonicalTeamOrUserAlias(normalizedRelease, evt.AwayTeamName!, evt.AwayTeam)))
            {
                result.Confidence -= 100;
                result.IsHardRejection = true;
                result.Rejections.Add("Women's league identity not found in release");
            }

            var (titleHomeName, titleAwayName) = ResolveTitleTeamAliases(evt);
            var codeEvidence = TeamCodeEvidence.Evaluate(
                release.Title,
                evt,
                CodeLeagueReader.GetSportPrefix(evt),
                CodeLeagueReader.DetectSportPrefix(release.Title),
                TeamCodeEvidence.IsTiedToEvent(release.Title, evt, parseResult.EventDate));
            var teamMatch = hasLeagueReleaseIdentity
                ? 2
                : ValidateTeamNames(
                    release.Title,
                    evt.HomeTeamName!,
                    evt.AwayTeamName!,
                    evt.HomeTeam,
                    evt.AwayTeam,
                    evt.League,
                    knownLeagues,
                    titleHomeName,
                    titleAwayName,
                    parseResult.EventDate.HasValue,
                    codeEvidence);
            if (teamMatch >= 2)
            {
                result.Confidence += 35;
                result.MatchReasons.Add("Both team names found");
            }
            else if (teamMatch == 1)
            {
                // A non-Latin title (e.g. Russian trackers naming a World Cup
                // game "Швейцария - Колумбия") is a special case: our team
                // dictionary is Latin, so matching only one side usually means
                // the other side is our team written in a language we have no
                // alias for, NOT a different matchup. We can't read the
                // unmatched foreign token to tell which, so treat it like
                // "teams not confirmed" (soft, kept out of auto-grab) instead
                // of hard-rejecting it as the wrong game.
                // ɏ is the end of Latin Extended-B; letters beyond it are
                // Cyrillic, Greek, CJK, Arabic, etc. Accented Latin (é, ñ) stays
                // below it and does not count as non-Latin.
                var titleHasNonLatinScript = release.Title.Any(c => c > 'ɏ' && char.IsLetter(c));
                if (titleHasNonLatinScript)
                {
                    result.Confidence -= 20;
                    result.Rejections.Add("Could not confirm both teams in a non-Latin release title - add team aliases in that language for automatic matching");
                    _logger.LogTrace("[Release Matching] Non-Latin title, only 1 of 2 teams recognized in '{Release}' for event '{Event}' (soft)",
                        release.Title, evt.Title);
                }
                else
                {
                    // Latin title: only ONE team matches - this is likely a
                    // DIFFERENT game (e.g. wanting "Pistons vs Nuggets" but
                    // finding "Knicks vs Nuggets"). Hard reject.
                    result.Confidence -= 100;
                    result.IsHardRejection = true;
                    result.Rejections.Add("Only one team name found - likely a different matchup");
                    _logger.LogTrace("[Release Matching] Hard rejection: only 1 of 2 teams found in '{Release}' for event '{Event}'",
                        release.Title, evt.Title);
                }
            }
            else
            {
                result.Confidence -= 20;
                result.Rejections.Add("Team names not found in release");
            }
        }

        // VALIDATION 2b: Fighter surnames match (boxing/MMA matchup-titled events).
        // Fight releases almost never carry first names - the event is titled
        // "Fabio Wardley vs Daniel Dubois" but the release is
        // "Boxing.2026.05.09.Wardley.vs.Dubois..." - so without surname-level
        // matching a correct release earns nothing from the fighters and stalls
        // below the confidence threshold on generic signals alone. Mirrors the
        // team-sport both-names bonus, but a single-surname hit is NOT treated
        // as a wrong-matchup rejection: unlike team sports, many legitimate
        // fight releases name only the card ("UFC 299"), which the event-number
        // validation already covers.
        if (isFighting && !isTeamSport
            && EventPartDetector.TryExtractFighterSurnames(evt.Title, out var fighterA, out var fighterB))
        {
            var foundA = ContainsWholeWord(normalizedRelease, NormalizeTitle(fighterA));
            var foundB = ContainsWholeWord(normalizedRelease, NormalizeTitle(fighterB));
            if (foundA && foundB)
            {
                result.Confidence += 35;
                result.MatchReasons.Add("Both fighter surnames found");
            }
            else if (foundA || foundB)
            {
                result.Confidence += 10;
                result.MatchReasons.Add("One fighter surname found");
            }
        }

        if (combatIdentity == CombatIdentityMatch.Mismatch && !hasLeagueReleaseIdentity)
        {
            result.Confidence -= 100;
            result.IsHardRejection = true;
            result.Rejections.Add("Combat event identity conflicts with the selected event");
        }
        else if (combatIdentity == CombatIdentityMatch.Match)
        {
            result.Confidence += 40;
            result.MatchReasons.Add("Combat event identity matches");
        }

        if (isTennis)
        {
            var tennisIdentity = SearchNormalizationService.EvaluateTennisIdentity(
                release.Title, evt.Title ?? string.Empty);
            if (tennisIdentity == TennisIdentityMatch.Match)
            {
                result.Confidence += 35;
                result.MatchReasons.Add("Both participant names and tournament found");
            }
            else if (tennisIdentity == TennisIdentityMatch.TournamentMismatch)
            {
                result.Confidence -= 100;
                result.IsHardRejection = true;
                result.Rejections.Add("Tennis tournament does not match event");
            }
            else if (tennisIdentity == TennisIdentityMatch.ParticipantMismatch)
            {
                result.Confidence -= 100;
                result.IsHardRejection = true;
                result.Rejections.Add("Only one participant name found");
            }
        }

        if (isCycling)
        {
            if (SearchNormalizationService.HasCyclingCategoryConflict(
                    release.Title, evt.Title, evt.League?.Name, evt.Sport))
            {
                result.Confidence -= 100;
                result.IsHardRejection = true;
                result.Rejections.Add("Cycling category does not match event league");
            }

            var eventStage = EventQueryService.ExtractStageNumber(evt.Title);
            var releaseStage = ExtractReleaseStageNumber(normalizedRelease);
            if (eventStage.HasValue && releaseStage.HasValue)
            {
                var raceTitle = Regex.Replace(
                    EventQueryService.StripStageFromTitle(evt.Title),
                    @"(?<=[\p{Ll}])(?=[\p{Lu}])",
                    " ");
                var raceIdentityMatches = HasStrongIndividualTitleIdentity(
                    normalizedRelease,
                    NormalizeTitle(raceTitle));
                if (eventStage == releaseStage && raceIdentityMatches)
                {
                    result.Confidence += 35;
                    result.MatchReasons.Add($"Race title and stage match: Stage {eventStage}");
                }
                else if (eventStage != releaseStage)
                {
                    result.Confidence -= 100;
                    result.IsHardRejection = true;
                    result.Rejections.Add($"Stage mismatch: release is Stage {releaseStage}, event is Stage {eventStage}");
                }
                else
                {
                    result.Confidence -= 100;
                    result.IsHardRejection = true;
                    result.Rejections.Add("Cycling race does not match event");
                }
            }
            else if (!eventStage.HasValue && HasStrongIndividualTitleIdentity(normalizedRelease, normalizedEvent))
            {
                result.Confidence += 40;
                result.MatchReasons.Add("Race title matches");
            }
        }

        if (SearchNormalizationService.HasParticipantCategoryConflict(release.Title, evt))
        {
            result.Confidence = 0;
            result.IsHardRejection = true;
            result.Rejections.Add("Participant category does not match event");
            return result;
        }

        // VALIDATION 3: Date/Year proximity
        // First check full date if available, then fall back to year-only check
        _logger.LogTrace("[Release Matching] Date validation for '{Release}': EventDate={EventDate}, EventYear={EventYear}",
            release.Title,
            parseResult.EventDate?.ToString("yyyy-MM-dd") ?? "null",
            parseResult.EventYear?.ToString() ?? "null");

        if (!hasChineseCbaSeasonPackIdentity && parseResult.EventDate.HasValue)
        {
            // Compare DATE parts only (not DateTime with time-of-day components). Use the
            // broadcast-local date when available so an end-of-day Eastern broadcast stored as
            // e.g. 2026-01-01T01:00Z (UTC) is compared against a release titled "AEW.2025.12.31"
            // by its true broadcast date (2025-12-31), not the UTC-rolled-over Jan 1.
            var eventDate = (evt.BroadcastDate ?? evt.EventDate.Date).Date;
            var isAthleticsFinal = !release.IsPack &&
                string.Equals(evt.Sport, "Athletics", StringComparison.OrdinalIgnoreCase) &&
                AthleticsFinalPattern.IsMatch(evt.Title ?? "");
            var daysDiff = Math.Abs((eventDate - parseResult.EventDate.Value.Date).TotalDays);
            var requiresExactCombatDate = SearchNormalizationService.RequiresExactCombatDate(
                evt.Title ?? string.Empty, evt.League?.Name, evt.Sport);
            _logger.LogTrace("[Release Matching] Date comparison: release={ReleaseDate}, event={EventDate}, diff={Days} days",
                parseResult.EventDate.Value.ToString("yyyy-MM-dd"), eventDate.ToString("yyyy-MM-dd"), daysDiff);

            var allowsObservedDateDrift = LeagueReleaseNamePolicy.AllowsObservedDateDrift(
                release.Title, evt, parseResult.EventDate.Value);
            var matchesAnotherTeamEvent = isTeamSport && daysDiff > 0 &&
                DateMatchesAnotherTeamEvent(evt, parseResult.EventDate.Value.Date, datePeers);
            if (daysDiff == 0 ||
                SearchNormalizationService.HasDayMonthDateToken(release.Title, eventDate) ||
                allowsObservedDateDrift && !matchesAnotherTeamEvent)
            {
                result.Confidence += 25;
                result.MatchReasons.Add(allowsObservedDateDrift && daysDiff > 0
                    ? "Date matches observed league release window"
                    : "Date matches exactly");
            }
            else if (!requiresExactCombatDate &&
                     daysDiff <= 1 && (!isTeamSport || evt.BroadcastDate == null || !evt.BroadcastDateVerified))
            {
                // One day of grace absorbs the UTC-vs-venue rollover, but
                // only while the event's broadcast-local date is unknown.
                // With a broadcast date in hand the rollover is already
                // absorbed, and for team sports the neighboring day is the
                // neighboring GAME: an MLB series plays daily, so a one-day
                // window hands over yesterday's matchup between the same
                // two teams as today's.
                if (matchesAnotherTeamEvent)
                {
                    result.Confidence -= 100;
                    result.IsHardRejection = true;
                    result.Rejections.Add("Date matches another game between these teams");
                }
                else
                {
                    result.Confidence += 25;
                    result.MatchReasons.Add("Date within 1 day (timezone rollover)");
                }
            }
            else if (!requiresExactCombatDate && !isTeamSport && !isAthleticsFinal && daysDiff <= 3)
            {
                // The 3-day grace only applies to non-team events (weekly
                // shows, cards whose broadcast date drifts from the listed
                // date). Team sports cannot afford it: playoff series games
                // between the SAME two teams run every 2-3 days (Finals
                // Game 4 on June 10, Game 5 on June 13), so a 3-day window
                // lets every neighboring game of the series through.
                result.Confidence += 15;
                result.MatchReasons.Add($"Date within {daysDiff:F0} days");
            }
            else
            {
                // Date is off — this is a different event/episode
                // WWE Raw from March 9 is NOT the same as Raw from March 2
                // NBA Finals Game 4 (June 10) is NOT Game 5 (June 13)
                result.Confidence -= 100;
                result.IsHardRejection = true;
                result.Rejections.Add($"Date mismatch: release is {parseResult.EventDate.Value:yyyy-MM-dd}, event is {eventDate:yyyy-MM-dd} ({daysDiff:F0} days off)");
                _logger.LogTrace("[Release Matching] Hard rejection: date mismatch ({ReleaseDate} vs {EventDate}, {Days} days): '{Release}'",
                    parseResult.EventDate.Value.ToString("yyyy-MM-dd"), eventDate.ToString("yyyy-MM-dd"), daysDiff, release.Title);
            }
        }
        else if (!hasChineseCbaSeasonPackIdentity && parseResult.EventYear.HasValue)
        {
            // Year-only validation for releases like "Formula1.2015.Abu.Dhabi.Grand.Prix"
            // CRITICAL for F1/motorsport where releases have year but not full date.
            // Use broadcast year so late-Eastern NYE airings line up with the
            // year tag scene release groups stamped on them.
            var eventYear = (evt.BroadcastDate ?? evt.EventDate).Year;
            var releaseYear = parseResult.EventYear.Value;
            var releaseYearEnd = parseResult.SeasonYearEnd;

            // Check if event year falls within the season span (e.g., NFL 2025-2026 covers events in both 2025 and 2026)
            var yearMatches = releaseYear == eventYear ||
                CricketRugbyReleaseNamePolicy.HasSplitSeasonYearMatch(release.Title, evt) ||
                hasLeagueReleaseIdentity && LeagueReleaseNamePolicy.HasMatchingEHFSeasonEpisode(release.Title, evt);
            if (!yearMatches && releaseYearEnd.HasValue)
            {
                // Season span detected (e.g., "2025-2026") - check if event year is within the span
                yearMatches = eventYear >= releaseYear && eventYear <= releaseYearEnd.Value;
            }

            // An explicit split season on the event ("2025-2026") that differs
            // from the release's season span is a different season, even when
            // the release start year equals the event year.
            var splitSeasonConflict = false;
            if (releaseYearEnd.HasValue)
            {
                var eventSeasonMatch = EventSplitSeasonPattern.Match(evt.Season ?? string.Empty);
                if (eventSeasonMatch.Success)
                {
                    var eventSeasonStart = int.Parse(eventSeasonMatch.Groups["startYear"].Value);
                    var eventSeasonEndText = eventSeasonMatch.Groups["endYear"].Value;
                    var eventSeasonEnd = eventSeasonEndText.Length == 2
                        ? eventSeasonStart / 100 * 100 + int.Parse(eventSeasonEndText)
                        : int.Parse(eventSeasonEndText);
                    if (releaseYear != eventSeasonStart || releaseYearEnd.Value != eventSeasonEnd)
                    {
                        splitSeasonConflict = yearMatches;
                        yearMatches = false;
                    }
                }
            }

            if (yearMatches)
            {
                result.Confidence += 20;
                if (releaseYearEnd.HasValue && releaseYear != eventYear)
                {
                    result.MatchReasons.Add($"Year matches season span ({releaseYear}-{releaseYearEnd})");
                }
                else
                {
                    result.MatchReasons.Add($"Year matches ({releaseYear})");
                }
            }
            else
            {
                // Wrong year - hard rejection for motorsport/recurring events
                // A 2015 Abu Dhabi GP release is NOT the same as a 2024 Abu Dhabi GP
                result.Confidence -= 100;
                result.IsHardRejection = true;
                if (splitSeasonConflict)
                {
                    result.Rejections.Add($"Season mismatch: release is {releaseYear}-{releaseYearEnd}, event season is {evt.Season}");
                    _logger.LogTrace("[Release Matching] Hard rejection: season mismatch (release {ReleaseSeason} vs event season {EventSeason}): '{Release}'",
                        $"{releaseYear}-{releaseYearEnd}", evt.Season, release.Title);
                }
                else
                {
                    var yearDisplay = releaseYearEnd.HasValue ? $"{releaseYear}-{releaseYearEnd}" : releaseYear.ToString();
                    result.Rejections.Add($"Year mismatch: release is {yearDisplay}, event is {eventYear}");
                    _logger.LogTrace("[Release Matching] Hard rejection: year mismatch ({ReleaseYear} vs {EventYear}): '{Release}'",
                        yearDisplay, eventYear, release.Title);
                }
            }
        }
        else if ((isTennis || isCycling || isGolf) &&
                 TryExtractStandaloneYear(release.Title, out var explicitReleaseYear))
        {
            var eventYear = (evt.BroadcastDate ?? evt.EventDate).Year;
            if (explicitReleaseYear == eventYear)
            {
                result.Confidence += 20;
                result.MatchReasons.Add($"Year matches ({explicitReleaseYear})");
            }
            else
            {
                result.Confidence -= 100;
                result.IsHardRejection = true;
                result.Rejections.Add($"Year mismatch: release is {explicitReleaseYear}, event is {eventYear}");
            }
        }
        else
        {
            // No date/year found in release. This is concerning for team sports
            // with dated filenames, but the matcher is called per (release ×
            // event) pair — emitting a warning here means a single
            // un-parseable release name shows up once per monitored event,
            // which on a backlogged setup with thousands of monitored events
            // floods the log file with N copies of the same warning. Log at
            // Debug instead so per-comparison output stays out of Info, and
            // rely on `[SportsFileNameParser]` warnings (which fire once per
            // parse, not once per match) to surface genuinely malformed input.
            _logger.LogTrace("[Release Matching] No date/year extracted from release: '{Release}' - date validation skipped",
                release.Title);
        }

        // VALIDATION 4: League/Organization match
        // Match against the league's canonical name and any of its
        // alternate names — release groups frequently use the
        // sponsor-branded form (e.g. release titled "Gallagher
        // Premiership..." for a league whose canonical name is
        // "English Prem Rugby"). League.AlternateName carries the
        // upstream API's strLeagueAlternate, which is comma-separated.
        if (parseResult.Organization != null && evt.League != null)
        {
            var leagueAliases = new List<string> { evt.League.Name };
            if (!string.IsNullOrEmpty(evt.League.AlternateName))
            {
                leagueAliases.AddRange(SplitAliases(evt.League.AlternateName));
            }

            var matched = leagueAliases.Any(alias =>
                alias.Contains(parseResult.Organization, StringComparison.OrdinalIgnoreCase) ||
                parseResult.Organization.Contains(alias, StringComparison.OrdinalIgnoreCase));

            if (matched)
            {
                result.Confidence += 15;
                result.MatchReasons.Add("League/organization matches");
            }
        }

        // VALIDATION 5: Part validation (for multi-part events and fighting sports)
        // Check if this is a fighting sport where parts matter
        var isFightingSport = EventPartDetector.IsFightingSport(evt.Sport ?? "");

        if (isFightingSport)
        {
            var detectedPart = _partDetector.DetectPart(release.Title, evt.Sport ?? "Fighting", evt.Title, evt.League?.Name);

            if (!enableMultiPartEpisodes)
            {
                // Multi-part DISABLED: Only accept full event files (no part detected)
                if (detectedPart != null)
                {
                    // This is a part file (Main Card, Prelims, PPV, etc.) - reject it
                    result.Confidence -= 100;
                    result.Rejections.Add($"Multi-part disabled: rejecting part file '{detectedPart.SegmentName}' (only full event files accepted)");
                    result.IsHardRejection = true;
                    _logger.LogTrace("[Release Matching] Hard rejection: multi-part disabled but release has part '{Part}': '{Release}'",
                        detectedPart.SegmentName, release.Title);
                }
                else
                {
                    // No part detected - this is likely a full event file, which is what we want
                    result.Confidence += 10;
                    result.MatchReasons.Add("Full event file (no part detected)");
                }
            }
            else if (!string.IsNullOrEmpty(requestedPart))
            {
                // Multi-part ENABLED and specific part requested
                if (detectedPart != null)
                {
                    if (EventPartDetector.PartNamesMatch(detectedPart.SegmentName, requestedPart))
                    {
                        result.Confidence += 20;
                        result.MatchReasons.Add($"Part matches: {requestedPart}");
                    }
                    else if (acceptAnyMonitoredPart && NamesAnyMonitoredPart(release.Title, evt, requestedPart))
                    {
                        result.Confidence += 20;
                        result.MatchReasons.Add($"Part matches: {requestedPart} (named part)");
                    }
                    else
                    {
                        result.Confidence -= 100; // Hard rejection for wrong part
                        result.Rejections.Add($"Wrong part: expected '{requestedPart}', found '{detectedPart.SegmentName}'");
                        result.IsHardRejection = true;
                    }
                }
                else
                {
                    // No part detected in release title.
                    // Pre-shows (Prelims, Early Prelims, Countdown, Zero Hour) are almost
                    // always explicitly labeled in releases; an unlabeled release is almost
                    // always the main show. Accept unlabeled releases when the user requested
                    // any "main" part name (Main Card for fighting, Main Show for wrestling,
                    // Main Event for boxing/PPVs), reject otherwise.
                    if (EventPartDetector.IsMainPartRequest(requestedPart))
                    {
                        result.Confidence += 10;
                        result.MatchReasons.Add($"Unmarked release (likely {requestedPart})");
                        _logger.LogTrace("[Release Matching] Accepting unmarked release as {Part} candidate: '{Release}'",
                            requestedPart, release.Title);
                    }
                    else
                    {
                        // Searching for Prelims/Early Prelims/Countdown but release has no part indicator
                        // This is almost certainly the main show, not the pre-show we want
                        result.Confidence -= 100;
                        result.Rejections.Add($"Requested part '{requestedPart}' but release has no part detected (likely main show)");
                        result.IsHardRejection = true;
                        _logger.LogTrace("[Release Matching] Hard rejection: requested part '{Part}' but no part detected in '{Release}'",
                            requestedPart, release.Title);
                    }
                }
            }
            // else: Multi-part enabled but no specific part requested - accept any (parts or full event)
        }

        // VALIDATION 5b: Cross-sport detection
        // Prevent releases from completely different sports from matching
        // e.g., Olympic Snowboard Qualifying should NOT match F1 Qualifying
        var differentSport = DetectDifferentSport(release.Title, evt);
        if (differentSport != null)
        {
            result.Confidence -= 100;
            result.IsHardRejection = true;
            result.Rejections.Add($"Different sport detected in release: {differentSport}");
            _logger.LogTrace("[Release Matching] Hard rejection: different sport '{Sport}' detected in '{Release}' for event '{Event}'",
                differentSport, release.Title, evt.Title);
            return result;
        }

        // VALIDATION 6: Motorsport session type validation
        // For motorsport events, each session (FP1, FP2, Qualifying, Race) is a separate event
        // We need to ensure "FP1" releases match "Free Practice 1" events, not "Race" events
        var isMotorsport = EventPartDetector.IsMotorsport(evt.Sport ?? "");
        // A country-only F1 release carries its round only in the year-x token.
        var sharedCountry = formulaOne ? GetSharedCountryOnly(normalizedRelease) : null;
        int? releaseRound = null;
        if (isMotorsport)
        {
            // Detect session type from both event title and release filename
            var eventSession = EventPartDetector.DetectMotorsportSessionIdentity(
                evt.Title ?? string.Empty, evt.League?.Name, releaseTitle: false);
            var releaseSession = EventPartDetector.DetectMotorsportSessionIdentity(
                release.Title, evt.League?.Name, releaseTitle: true);

            _logger.LogTrace("[Release Matching] Motorsport session validation: event='{EventSession}', release='{ReleaseSession}'",
                eventSession ?? "unknown", releaseSession ?? "unknown");

            if (eventSession != null && releaseSession != null)
            {
                // Normalize both session names for comparison
                var normalizedEventSession = isWorldSuperbike
                    ? eventSession
                    : EventPartDetector.NormalizeMotorsportSession(eventSession);
                var normalizedReleaseSession = isWorldSuperbike
                    ? releaseSession
                    : EventPartDetector.NormalizeMotorsportSession(releaseSession);

                if (normalizedEventSession == normalizedReleaseSession && !nascarSessionConflict)
                {
                    result.Confidence += 25;
                    result.MatchReasons.Add($"Session type matches: {normalizedEventSession}");
                }
                else if (nascarSessionMatch)
                {
                    result.Confidence += 25;
                    result.MatchReasons.Add("NASCAR session identity matches");
                }
                else
                {
                    // Wrong session type - hard rejection
                    // FP1 release should NOT match Race event
                    result.Confidence -= 100;
                    result.Rejections.Add($"Session mismatch: release is '{normalizedReleaseSession}', event is '{normalizedEventSession}'");
                    result.IsHardRejection = true;
                    _logger.LogTrace("[Release Matching] Hard rejection: session mismatch ({ReleaseSession} vs {EventSession}): '{Release}'",
                        normalizedReleaseSession, normalizedEventSession, release.Title);
                }
            }
            else if (eventSession != null && releaseSession == null)
            {
                // Event has a specific session but release doesn't indicate one
                // This could be acceptable for "Race" events where releases might just say "Grand Prix"
                // but for practice/qualifying, the release should indicate the session
                var normalizedEventSession = EventPartDetector.NormalizeMotorsportSession(eventSession);
                if (nascarSessionConflict)
                {
                    result.Confidence -= 100;
                    result.Rejections.Add("NASCAR release does not name the selected support session");
                    result.IsHardRejection = true;
                }
                else if (normalizedEventSession == "Race")
                {
                    // Race events can accept releases without explicit session indicator
                    result.Confidence += 5;
                    result.MatchReasons.Add("Assumed Race session (no session indicator in release)");
                }
                else
                {
                    // For practice/qualifying, we need explicit session in release
                    result.Confidence -= evt.League?.Name.Contains("WEC", StringComparison.OrdinalIgnoreCase) == true
                        ? 100
                        : 30;
                    result.Rejections.Add($"Event is '{normalizedEventSession}' but release has no session indicator");
                    if (evt.League?.Name.Contains("WEC", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        result.IsHardRejection = true;
                    }
                }
            }

            // VALIDATION 6b: Motorsport round number validation
            // For motorsport events, Round 20 release should NOT match Round 22 event
            // Extract round from release title and compare to event's Round field
            // F1 uploader numbers do not reliably identify championship rounds.
            releaseRound = ExtractRoundNumber(release.Title, includeYearX: !formulaOne);
            if (releaseRound == null && sharedCountry != null)
            {
                // A country-only release has no explicit round token. Read the
                // round from the year-x token, dropping season-wide indices such
                // as 2026x98, which are not rounds.
                var yearXRound = ExtractRoundNumber(release.Title, includeYearX: true);
                if (yearXRound.HasValue && yearXRound.Value <= MaxFormulaOneRound)
                    releaseRound = yearXRound.Value;
            }
            var eventRound = !string.IsNullOrEmpty(evt.Round) ? ExtractRoundNumber($"Round {evt.Round}") : null;

            if (releaseRound.HasValue && eventRound.HasValue)
            {
                // Pre-season testing: indexers use Round 0 but Sportarr API uses Round 500
                var roundsMatch = releaseRound.Value == eventRound.Value ||
                    (releaseRound.Value == 0 && eventRound.Value == 500) ||
                    (releaseRound.Value == 500 && eventRound.Value == 0);

                if (roundsMatch)
                {
                    result.Confidence += 25;
                    result.MatchReasons.Add($"Round number matches: Round {releaseRound}");
                }
                else if (nascarNamedIdentity)
                {
                    result.Confidence += 25;
                    result.MatchReasons.Add("Named NASCAR event matches despite metadata round drift");
                }
                else
                {
                    // Wrong round number - hard rejection
                    // Round 20 release should NOT match Round 22 event
                    result.Confidence -= 100;
                    result.Rejections.Add($"Round mismatch: release is Round {releaseRound}, event is Round {eventRound}");
                    result.IsHardRejection = true;
                    _logger.LogTrace("[Release Matching] Hard rejection: round mismatch (Round {ReleaseRound} vs Round {EventRound}): '{Release}'",
                        releaseRound, eventRound, release.Title);
                }
            }

            // VALIDATION 6d: the race number, for a series that runs several
            // races in a round. Round 9 of a Supercars season holds races 26,
            // 27 and 28, and without this every one of them matched the other
            // two: the round, the year, the venue and the session all agree,
            // and only the race number tells them apart.
            //
            // Releases count races two ways. "Supercars 2025 Race 25 Ipswich"
            // counts across the season, the way the library does. "Supercars
            // 2026 Round09 Ipswich Race 3" counts inside the round, so its
            // number means nothing without knowing which races that round
            // holds; roundRaceNumbers carries them when the caller knows.
            var eventRace = ExtractRaceNumber(evt.Title);
            if (eventRace.HasValue)
            {
                var releaseRaces = ExtractReleaseRaceNumbers(release.Title, out var countedInsideRound);

                if (releaseRaces.Count > 0 && !countedInsideRound)
                {
                    if (releaseRaces.Contains(eventRace.Value))
                    {
                        result.Confidence += 25;
                        result.MatchReasons.Add($"Race number matches: Race {eventRace.Value}");
                    }
                    else
                    {
                        result.Confidence -= 100;
                        result.Rejections.Add(
                            $"Race mismatch: release is Race {string.Join(" and ", releaseRaces)}, event is Race {eventRace.Value}");
                        result.IsHardRejection = true;
                        _logger.LogTrace("[Release Matching] Hard rejection: race mismatch: '{Release}' -> '{Event}'",
                            release.Title, evt.Title);
                    }
                }
                else if (releaseRaces.Count == 1 && countedInsideRound && roundRaceNumbers is { Count: > 0 })
                {
                    var ordered = roundRaceNumbers.OrderBy(n => n).ToList();
                    var index = releaseRaces[0];
                    var expected = index >= 1 && index <= ordered.Count ? ordered[index - 1] : (int?)null;

                    if (expected == eventRace.Value)
                    {
                        result.Confidence += 25;
                        result.MatchReasons.Add($"Race number matches: race {index} of the round is Race {eventRace.Value}");
                    }
                    else if (expected.HasValue)
                    {
                        result.Confidence -= 100;
                        result.Rejections.Add(
                            $"Race mismatch: release is race {index} of the round (Race {expected}), event is Race {eventRace.Value}");
                        result.IsHardRejection = true;
                        _logger.LogTrace("[Release Matching] Hard rejection: race-in-round mismatch: '{Release}' -> '{Event}'",
                            release.Title, evt.Title);
                    }
                }
            }
        }

        // VALIDATION 6c: Motorsport location mismatch detection
        // If event title contains a known location (e.g., "Australian"), reject releases
        // containing a DIFFERENT known location (e.g., "Thailand")
        if (isMotorsport && motoGpIdentity == MotoGpGrandPrixMatch.NotApplicable)
        {
            // A shared country does not say which of its races a release is.
            // The round number fixes the event, so the location check does not.
            var roundIdentifiesRace = sharedCountry != null &&
                result.MatchReasons.Contains($"Round number matches: Round {releaseRound}") &&
                EventIsInCountry(normalizedEvent, sharedCountry);

            var conflictingLocation = DetectConflictingLocation(release.Title, evt.Title, out var namesEventLocation);
            if (conflictingLocation != null && !roundIdentifiesRace)
            {
                result.Confidence -= 100;
                result.IsHardRejection = true;
                result.Rejections.Add($"Location mismatch: release contains '{conflictingLocation.Value.ReleaseLocation}' but event is '{conflictingLocation.Value.EventLocation}'");
                _logger.LogTrace("[Release Matching] Hard rejection: location mismatch ({ReleaseLocation} vs {EventLocation}): '{Release}'",
                    conflictingLocation.Value.ReleaseLocation, conflictingLocation.Value.EventLocation, release.Title);
            }
            else if (namesEventLocation &&
                     !result.MatchReasons.Any(r => r.StartsWith("Location/naming variation match", StringComparison.Ordinal)))
            {
                // A local or foreign name of the event location, such as
                // "Brasilien", earns the credit that an English place word
                // earns from the variation match (issue #443).
                result.Confidence += 10;
                result.MatchReasons.Add("Release names the event location");
            }

            if (ambiguousFormulaOneYearX && !result.IsHardRejection && !roundIdentifiesRace)
            {
                var selectedRace = GetPrimaryMotorsportLocation(normalizedEvent);
                var namedRace = GetPrimaryMotorsportLocation(normalizedRelease, releaseTitle: true);
                if (selectedRace != null && namedRace != null &&
                    !HasMotorsportLocation(normalizedRelease, selectedRace))
                {
                    result.Confidence -= 100;
                    result.IsHardRejection = true;
                    result.Rejections.Add($"Location mismatch: release names '{namedRace}' but event is '{selectedRace}'");
                }
            }
        }

        // VALIDATION 6d: Day/session number validation for multi-day events
        // "Day 2" or "Day Two" release should NOT match "Day 1" event (and vice versa)
        var releaseDayNumber = ExtractDayNumber(normalizedRelease);
        var eventDayNumber = ExtractDayNumber(normalizedEvent);
        if (isGolf)
        {
            releaseDayNumber ??= ExtractGolfRoundNumber(normalizedRelease);
            eventDayNumber ??= ExtractGolfRoundNumber(normalizedEvent);
        }
        if (releaseDayNumber.HasValue && eventDayNumber.HasValue && releaseDayNumber != eventDayNumber)
        {
            result.Confidence -= 100;
            result.IsHardRejection = true;
            result.Rejections.Add($"Day mismatch: release is Day {releaseDayNumber}, event is Day {eventDayNumber}");
            _logger.LogTrace("[Release Matching] Hard rejection: day mismatch (Day {ReleaseDay} vs Day {EventDay}): '{Release}'",
                releaseDayNumber, eventDayNumber, release.Title);
        }
        else if (releaseDayNumber.HasValue && !eventDayNumber.HasValue && !hasLeagueReleaseIdentity)
        {
            // Release specifies a day but event doesn't — penalize but don't hard-reject
            result.Confidence -= 20;
            result.Rejections.Add($"Release specifies Day {releaseDayNumber} but event has no day indicator");
        }
        else if (isGolf && releaseDayNumber.HasValue && releaseDayNumber == eventDayNumber)
        {
            result.Confidence += 25;
            result.MatchReasons.Add($"Golf round matches: Round {eventDayNumber}");
        }

        if (isGolf && GolfTournamentIdentityMatches(normalizedRelease, normalizedEvent))
        {
            result.Confidence += 20;
            result.MatchReasons.Add("Tournament title matches");
        }
        else if (isGolf && releaseDayNumber.HasValue && HasKnownGolfTournamentIdentity(normalizedEvent))
        {
            result.Confidence -= 100;
            result.IsHardRejection = true;
            result.Rejections.Add("Golf tournament does not match event");
        }

        // VALIDATION 6e: Motorsport pre-season testing vs race weekend mismatch
        // "Bahrain Pre Season Testing Day One" should NOT match "Bahrain Grand Prix"
        if (isMotorsport)
        {
            var releaseIsTest = _preSeasonTestRegex.IsMatch(normalizedRelease) ||
                                _testDayRegex.IsMatch(normalizedRelease);
            var eventIsTest = _preSeasonTestRegex.IsMatch(normalizedEvent) ||
                              _testDayRegex.IsMatch(normalizedEvent);

            if (releaseIsTest != eventIsTest)
            {
                result.Confidence -= 100;
                result.IsHardRejection = true;
                result.Rejections.Add(releaseIsTest
                    ? "Release is pre-season testing but event is a race weekend"
                    : "Release is a race weekend but event is pre-season testing");
                _logger.LogTrace("[Release Matching] Hard rejection: pre-season testing vs race weekend mismatch: '{Release}' vs '{Event}'",
                    release.Title, evt.Title);
            }
        }

        // VALIDATION 7: Word overlap between titles
        var wordOverlap = CalculateWordOverlap(normalizedRelease, normalizedEvent);
        result.Confidence += (int)(wordOverlap * 20);

        // VALIDATION 8: Check for conflicting event identifiers
        // e.g., searching for "UFC 299" but finding "UFC 298" in the release
        var conflictingEvent = CheckForConflictingEvent(release.Title, evt);
        if (conflictingEvent != null)
        {
            result.Confidence -= 80;
            result.Rejections.Add($"Contains conflicting event identifier: {conflictingEvent}");
            result.IsHardRejection = true;
        }

        // INSUFFICIENT-EVIDENCE GUARD (all sports)
        // A release identified only by year / season-episode (and/or league
        // name) does not reliably identify a SPECIFIC event. Indexers number
        // releases off IMDB / TheTVDB, whose season+episode numbering does NOT
        // match Sportarr's per-event numbering, so an SxxxxExx- or year-only
        // match can land on the wrong event (e.g. a bare "Formula1 S2026E38"
        // grabbed for the wrong Grand Prix). Require at least one event-level
        // signal: a matched date, teams, round, session, location, event
        // number, part, or a strong overlap with the event's own title words.
        if (!result.IsHardRejection)
        {
            string[] seasonLevelReasons =
            {
                "Year matches",
                "League/organization matches",
                "Assumed Race session",
                "Full event file",
            };
            bool hasEventLevelReason = result.MatchReasons.Any(r =>
                !seasonLevelReasons.Any(w => r.StartsWith(w, StringComparison.OrdinalIgnoreCase)) &&
                !(ambiguousFormulaOneYearX && r.StartsWith("Session type matches", StringComparison.OrdinalIgnoreCase)));

            // Strong title overlap: the event's own distinctive (non-numeric)
            // words appear in the release. Covers tournament/individual sports
            // identified by title alone (e.g. "Wimbledon Final") that carry no
            // date/round/team/session token. Numeric tokens (years, S/E digits)
            // are excluded so they can't stand in as evidence.
            var eventWords = ExtractSignificantWords(normalizedEvent)
                .Where(w => !w.All(char.IsDigit)).ToHashSet();
            var releaseWords = ExtractSignificantWords(normalizedRelease)
                .Where(w => !w.All(char.IsDigit)).ToHashSet();
            int sharedEventWords = eventWords.Count(w => releaseWords.Contains(w));
            bool strongTitleMatch = eventWords.Count > 0 &&
                (sharedEventWords >= 2 || (double)sharedEventWords / eventWords.Count >= 0.6);

            bool sharedLocation = ambiguousFormulaOneYearX &&
                HasSharedMotorsportLocation(normalizedRelease, normalizedEvent);

            if (!hasEventLevelReason && !strongTitleMatch && !sharedLocation)
            {
                result.Confidence -= 100;
                result.IsHardRejection = true;
                result.Rejections.Add(
                    "Insufficient evidence: release identified only by year/season-episode, which does not map to Sportarr's event numbering");
                _logger.LogTrace("[Release Matching] Hard rejection: insufficient event-level evidence (year/SxxxxExx only) for '{Release}' -> '{Event}'",
                    release.Title, evt.Title);
            }
        }

        // FINAL GATE (part 2): league identity. Year, round, session, part,
        // and date agreement are SLOT signals — every series running the
        // same weekend format has a Round 2 Race in 2026 — so none of them
        // says WHICH series a release belongs to. Identity must come from
        // the league's name/alias in the title, the event's own distinctive
        // words (teams, fighters, GP location), or an explicit token/number
        // match. Without this, '2026 AMA Motocross Rd 2 Hangtown Race Day'
        // matched 'Chinese Grand Prix - Race' (F1 Round 2) at 72% and was
        // grabbed as a quality upgrade.
        if (!result.IsHardRejection && evt.League != null)
        {
            string[] identityReasons =
            {
                "Sportarr league id token match",
                "Location/naming variation match",
                "Event number matches",
                "Both team names found",
                "Both fighter surnames found",
                "One fighter surname found",
                "Combat event identity matches",
                "Exact fighter matchup matches",
                "League/organization matches",
                "Contender Series season and week match",
            };
            bool hasIdentityReason = hasLeagueReleaseIdentity || result.MatchReasons.Any(r =>
                identityReasons.Any(w => r.StartsWith(w, StringComparison.OrdinalIgnoreCase)));

            // Identity comes from the league's name/alias in the title or the
            // event's own distinctive words. Shared with the import-side gate in
            // LibraryImportService.CalculateMatchConfidence via
            // TitleHasLeagueIdentity so the two cannot drift apart.
            if (!hasIdentityReason &&
                !TitleHasLeagueIdentity(release.Title, evt.Title, evt.League))
            {
                result.Confidence -= 100;
                result.IsHardRejection = true;
                result.Rejections.Add(
                    $"No league identity: release names neither '{evt.League.Name}' nor anything from the event title");
                _logger.LogTrace("[Release Matching] Hard rejection: no league identity for '{Release}' -> '{Event}' (league '{League}')",
                    release.Title, evt.Title, evt.League.Name);
            }
        }

        // FINAL GATE (part 3): series label. A TV-style name puts its series
        // before the SxxEyy or SxxWyy token. If that label names neither the
        // league nor the event, the release is from another show. "The Great
        // Food Truck Race 2010 S11E05 Belgian Waffles" matched the 2010 Belgian
        // Grand Prix race. Team sports skip this gate, because broadcast shows
        // name the teams. A one-word label can be an abbreviation that the
        // league record does not carry, such as WEC.
        if (!result.IsHardRejection && evt.League != null && !isTeamSport && !hasLeagueReleaseIdentity)
        {
            var episodeToken = _seriesEpisodeTokenRegex.Match(release.Title);
            if (episodeToken.Success && episodeToken.Index > 0)
            {
                var label = release.Title[..episodeToken.Index];
                var labelWords = _labelWordRegex.Matches(label).Count;
                if (labelWords > 1 &&
                    !TitleHasLeagueIdentity(label, evt.Title, evt.League) &&
                    !LabelSharesLeagueWord(label, evt.League))
                {
                    result.Confidence -= 100;
                    result.IsHardRejection = true;
                    result.Rejections.Add(
                        $"Series label '{label.Trim(' ', '.', '-', '_')}' names neither '{evt.League.Name}' nor the event");
                    _logger.LogTrace("[Release Matching] Hard rejection: series label of '{Release}' names neither league '{League}' nor '{Event}'",
                        release.Title, evt.League.Name, evt.Title);
                }
            }
        }

        // Clamp confidence to 0-100
        result.Confidence = Math.Clamp(result.Confidence, 0, 100);

        // Determine if this is a valid match
        // Must have: sufficient confidence AND at least one positive match reason AND no hard rejections
        result.IsMatch = result.Confidence >= MinimumMatchConfidence &&
                         result.MatchReasons.Count > 0 &&
                         !result.IsHardRejection;

        // Per-comparison summary fires once per (release × event) — on a
        // backlogged setup that is N×M lines per RSS sync. Demoted to Debug
        // because it's diagnostic detail, not a meaningful state change.
        // Production users have hung containers when this was logged at Info
        // (50MB/min of log spam, file rotator can't keep up, eventual
        // deadlock). The per-grab summary upstream still logs which release
        // ultimately won at Info, which is the actually-meaningful event.
        _logger.LogTrace("[Release Matching] '{Release}' -> Event '{Event}': Confidence {Confidence}%, Match: {IsMatch}, Reasons: [{Reasons}], Rejections: [{Rejections}]",
            release.Title, evt.Title, result.Confidence, result.IsMatch,
            string.Join(", ", result.MatchReasons),
            string.Join(", ", result.Rejections));

        return result;
    }

    internal static bool DateMatchesAnotherTeamEvent(
        Event evt,
        DateTime releaseDate,
        IReadOnlyCollection<Event>? datePeers)
    {
        if (datePeers == null || datePeers.Count == 0)
            return false;

        return datePeers.Any(peer =>
            !IsSameEvent(evt, peer)
            && IsSameEventLeague(evt, peer)
            && IsSameTeamPair(evt, peer)
            && IsPlausibleEventDate(peer, releaseDate));
    }

    internal static bool IsSameEvent(Event left, Event right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left.Id != 0 && right.Id != 0)
            return left.Id == right.Id;
        return !string.IsNullOrWhiteSpace(left.ExternalId)
            && !string.IsNullOrWhiteSpace(right.ExternalId)
            && left.ExternalId.Equals(right.ExternalId, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsSameEventLeague(Event left, Event right)
    {
        if (left.LeagueId.HasValue && right.LeagueId.HasValue)
            return left.LeagueId == right.LeagueId;
        if (left.League != null && right.League != null)
            return IsSameLeague(left.League, right.League);
        return LeagueSportRules.AreEquivalentSports(left.Sport, right.Sport);
    }

    internal static bool IsSameTeamPair(Event left, Event right)
    {
        if (left.HomeTeamId.HasValue && left.AwayTeamId.HasValue
            && right.HomeTeamId.HasValue && right.AwayTeamId.HasValue)
        {
            return (left.HomeTeamId == right.HomeTeamId && left.AwayTeamId == right.AwayTeamId)
                || (left.HomeTeamId == right.AwayTeamId && left.AwayTeamId == right.HomeTeamId);
        }

        var leftHome = NormalizeTitle(left.HomeTeamName ?? left.HomeTeam?.Name ?? "");
        var leftAway = NormalizeTitle(left.AwayTeamName ?? left.AwayTeam?.Name ?? "");
        var rightHome = NormalizeTitle(right.HomeTeamName ?? right.HomeTeam?.Name ?? "");
        var rightAway = NormalizeTitle(right.AwayTeamName ?? right.AwayTeam?.Name ?? "");
        if (string.IsNullOrWhiteSpace(leftHome) || string.IsNullOrWhiteSpace(leftAway)
            || string.IsNullOrWhiteSpace(rightHome) || string.IsNullOrWhiteSpace(rightAway))
        {
            return false;
        }

        return (leftHome.Equals(rightHome, StringComparison.OrdinalIgnoreCase)
                && leftAway.Equals(rightAway, StringComparison.OrdinalIgnoreCase))
            || (leftHome.Equals(rightAway, StringComparison.OrdinalIgnoreCase)
                && leftAway.Equals(rightHome, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsPlausibleEventDate(Event evt, DateTime releaseDate)
    {
        var eventDate = (evt.BroadcastDate ?? evt.EventDate.Date).Date;
        var daysDiff = Math.Abs((eventDate - releaseDate).TotalDays);
        return daysDiff == 0
            || (daysDiff <= 1 && (!evt.BroadcastDate.HasValue || !evt.BroadcastDateVerified));
    }

    /// <summary>
    /// Filter a list of releases to only include valid matches for the event.
    /// Returns releases sorted by match confidence.
    /// </summary>
    /// <param name="releases">List of releases to filter</param>
    /// <param name="evt">The event to match against</param>
    /// <param name="requestedPart">Optional specific part requested</param>
    /// <param name="enableMultiPartEpisodes">Whether multi-part episodes are enabled</param>
    public List<(ReleaseSearchResult Release, ReleaseMatchResult Match)> FilterValidReleases(
        List<ReleaseSearchResult> releases, Event evt, string? requestedPart = null, bool enableMultiPartEpisodes = true,
        IReadOnlyDictionary<int, int?>? earlyReleaseLimitsByIndexer = null,
        IReadOnlyCollection<League>? knownLeagues = null,
        IReadOnlyList<int>? roundRaceNumbers = null)
    {
        var validReleases = new List<(ReleaseSearchResult, ReleaseMatchResult)>();

        foreach (var release in releases)
        {
            var limit = ResolveEarlyReleaseLimit(release, earlyReleaseLimitsByIndexer);
            var matchResult = ValidateRelease(release, evt, requestedPart, enableMultiPartEpisodes,
                earlyReleaseLimitDays: limit, roundRaceNumbers: roundRaceNumbers,
                knownLeagues: knownLeagues);

            if (matchResult.IsMatch)
            {
                validReleases.Add((release, matchResult));
            }
            else
            {
                _logger.LogTrace("[Release Matching] Filtered out: '{Release}' (Confidence: {Confidence}%, Rejections: {Rejections})",
                    release.Title, matchResult.Confidence, string.Join("; ", matchResult.Rejections));
            }
        }

        // Sort by confidence (highest first)
        return validReleases
            .OrderByDescending(x => x.Item2.Confidence)
            .ThenByDescending(x => x.Item1.Score)
            .ToList();
    }

    private static HashSet<int> ExtractTeamGameNumbers(string title, bool stripReleaseGroup, DateTime? parsedDate = null)
    {
        if (stripReleaseGroup && ReleaseGroupParser.Parse(title) is { } group)
        {
            // A release group cannot identify a scheduled game.
            var groupStart = title.LastIndexOf(group, StringComparison.OrdinalIgnoreCase);
            if (groupStart >= 0 && TeamGameGroupBoundaryPattern.IsMatch(title[..groupStart]))
                title = title[..groupStart];
        }

        var numbers = new HashSet<int>();
        foreach (Match match in TeamGameNumberPattern.Matches(title))
        {
            var captures = match.Groups["number"].Captures;
            var dateEnd = -1;
            for (var index = 0; index < captures.Count; index++)
            {
                var capture = captures[index];
                if (capture.Index < dateEnd) continue;
                var number = int.Parse(capture.Value);
                if (index > 0 && parsedDate.HasValue && capture.Length == 2 && number == parsedDate.Value.Day)
                {
                    // A parsed day-month date can follow the game number with a dash.
                    var month = TeamGameDateMonthPattern.Match(title[(capture.Index + capture.Length)..]);
                    if (month.Success && int.Parse(month.Groups["month"].Value) == parsedDate.Value.Month)
                    {
                        dateEnd = capture.Index + capture.Length + month.Length;
                        continue;
                    }
                }
                numbers.Add(number);
            }
        }
        return numbers;
    }

    /// <summary>
    /// Validate event number in release title matches expected event.
    /// Returns null if no event number pattern detected.
    /// </summary>
    private bool? ValidateEventNumber(string releaseTitle, Event evt)
    {
        // Extract event numbers from both titles
        var releaseNumber = ExtractEventNumber(releaseTitle);
        var eventNumber = ExtractEventNumber(evt.Title);

        if (releaseNumber == null || eventNumber == null)
        {
            return null; // Can't compare
        }

        return releaseNumber == eventNumber;
    }

    /// <summary>
    /// Extract event number from title (e.g., "299" from "UFC 299")
    /// </summary>
    private int? ExtractEventNumber(string title)
    {
        // Try the numbered-fight patterns first (UFC 299, Bellator 300 …) then
        // the season-ordinal patterns (WrestleMania, SuperBowl, Week, Round,
        // Matchday). The arrays live up top as pre-compiled regex so this
        // function doesn't re-parse on every release the matcher scans.
        foreach (var pattern in _eventNumberPatterns)
        {
            var match = pattern.Match(title);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var number))
                return number;
        }
        foreach (var pattern in _eventOrderPatterns.Concat(_slotOrderPatterns))
        {
            var match = pattern.Match(title);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var number))
                return number;
            // Roman numeral conversion for Super Bowl would go here if needed.
        }
        return null;
    }

    // A label can give part of the league name, such as "FIA WEC" for the FIA
    // World Endurance Championship. Words like "cup" or "series" do not count.
    private static bool LabelSharesLeagueWord(string label, League league)
    {
        var labelWords = ExtractSignificantWords(NormalizeTitle(label));
        return LeagueAliases(league)
            .SelectMany(alias => ExtractSignificantWords(NormalizeTitle(alias)))
            .Any(w => !w.All(char.IsDigit) && !GenericEventWords.Contains(w) && labelWords.Contains(w));
    }

    private static bool IsSlotNumbered(string title) =>
        !_eventNumberPatterns.Concat(_eventOrderPatterns).Any(p => p.IsMatch(title)) &&
        _slotOrderPatterns.Any(p => p.IsMatch(title));

    /// <summary>
    /// Extract round number from title (e.g., "Round 22", "Round22", "Rd 22")
    /// Used for motorsport validation to ensure Round 20 release doesn't match Round 22 event
    /// </summary>
    /// <summary>
    /// The race number an event title carries ("... - Race 25"). The library
    /// counts races across the season, so this is a season number.
    /// </summary>
    /// <summary>The race number an event title carries. Public so a caller can
    /// gather a round's races before it asks for a match.</summary>
    public static int? RaceNumberInTitle(string? title) => ExtractRaceNumber(title);

    public static List<int> RaceNumbersInTitles(IEnumerable<string?> titles) => titles
        .Select(RaceNumberInTitle)
        .Where(number => number.HasValue)
        .Select(number => number!.Value)
        .Distinct()
        .OrderBy(number => number)
        .ToList();

    private static int? ExtractRaceNumber(string? title)
    {
        if (string.IsNullOrEmpty(title)) return null;
        var match = _eventRaceNumberPattern.Match(title);
        return match.Success && int.TryParse(match.Groups[1].Value, out var race) ? race : null;
    }

    /// <summary>
    /// The race numbers a release title carries, and whether they count inside
    /// the round rather than across the season. A release naming a round counts
    /// inside it ("Round09 ... Race 3"), one that names no round counts across
    /// the season ("2025 Race 25"). One file can hold two races ("Race 23 and
    /// 24"), so this returns every number it finds.
    /// </summary>
    private static List<int> ExtractReleaseRaceNumbers(string title, out bool countedInsideRound)
    {
        countedInsideRound = false;
        var races = new List<int>();
        if (string.IsNullOrEmpty(title)) return races;

        var match = _releaseRaceNumberPattern.Match(title);
        if (!match.Success) return races;

        if (int.TryParse(match.Groups[1].Value, out var first)) races.Add(first);
        if (match.Groups[2].Success && int.TryParse(match.Groups[2].Value, out var second)) races.Add(second);

        countedInsideRound = _releaseRoundTokenPattern.IsMatch(title);
        return races;
    }

    private int? ExtractRoundNumber(string title, bool includeYearX = true)
    {
        var patternCount = includeYearX ? _roundNumberPatterns.Length : _roundNumberPatterns.Length - 1;
        for (var index = 0; index < patternCount; index++)
        {
            var match = _roundNumberPatterns[index].Match(title);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var roundNum))
            {
                return roundNum;
            }
        }
        return null;
    }

    private static bool TeamScheduleRoundRangeIncludesEvent(string title, Match firstRound,
        int startRound, int eventRound)
    {
        var tail = title[(firstRound.Index + firstRound.Length)..];
        var range = _teamScheduleRoundRangeTailPattern.Match(tail);
        if (!range.Success || !int.TryParse(range.Groups[1].Value, out var endRound) || endRound < startRound)
            return false;
        if (_teamScheduleCountAfterRangePattern.IsMatch(tail[range.Length..]))
            return false;

        // A week followed by a game count is still one week.
        if (firstRound.Value.StartsWith("Week", StringComparison.OrdinalIgnoreCase) &&
            PackWeekParser.SingleWeek(title).HasValue)
            return false;

        return eventRound >= startRound && eventRound <= endRound;
    }

    /// <summary>
    /// Count how many team names appear in the release title.
    /// Returns 0, 1, or 2.
    /// Uses string fields (always available) with optional Team navigation properties for ShortName access.
    /// </summary>
    private int ValidateTeamNames(
        string releaseTitle,
        string homeTeamName,
        string awayTeamName,
        Team? homeTeam = null,
        Team? awayTeam = null,
        League? league = null,
        IReadOnlyCollection<League>? knownLeagues = null,
        string? titleHomeName = null,
        string? titleAwayName = null,
        bool releaseHasDate = false,
        TeamCodeEvidence.Result codeEvidence = default)
    {
        var normalizedRelease = NormalizeTitle(releaseTitle);

        // A short code such as "TOR" or "BOS" belongs to a team in several
        // leagues. When the title names another league and not this one, the
        // code says nothing about this event.
        var trustShortCodes = !TitleNamesOtherLeague(releaseTitle, league, knownLeagues);
        var homeMatches = ContainsTeamName(normalizedRelease, homeTeamName, homeTeam, releaseTitle, trustShortCodes) ||
            (!string.IsNullOrWhiteSpace(titleHomeName) && ContainsTeamName(normalizedRelease, titleHomeName, homeTeam, releaseTitle, trustShortCodes));
        var awayMatches = ContainsTeamName(normalizedRelease, awayTeamName, awayTeam, releaseTitle, trustShortCodes) ||
            (!string.IsNullOrWhiteSpace(titleAwayName) && ContainsTeamName(normalizedRelease, titleAwayName, awayTeam, releaseTitle, trustShortCodes));

        if (league != null && TitleNamesLeague(releaseTitle, league))
        {
            var baseHome = FootballReleaseNamePolicy.BaseParticipantName(titleHomeName ?? homeTeamName, league.Name);
            var baseAway = FootballReleaseNamePolicy.BaseParticipantName(titleAwayName ?? awayTeamName, league.Name);
            if (!homeMatches && !baseHome.Equals(titleHomeName ?? homeTeamName, StringComparison.OrdinalIgnoreCase))
                homeMatches = ContainsTeamName(normalizedRelease, baseHome, homeTeam, releaseTitle, trustShortCodes);
            if (!awayMatches && !baseAway.Equals(titleAwayName ?? awayTeamName, StringComparison.OrdinalIgnoreCase))
                awayMatches = ContainsTeamName(normalizedRelease, baseAway, awayTeam, releaseTitle, trustShortCodes);
        }

        // Official codes of the major US leagues name the opponents of
        // followed teams, which the app holds no code for. The code is only
        // taken with three proofs: the title names this league, the title
        // carries a date (the date check then compares it with the event),
        // and the code stands as an upper-case token. Both teams still have
        // to be found, which the caller checks.
        if (trustShortCodes && releaseHasDate && (!homeMatches || !awayMatches)
            && league != null && TitleNamesLeagueOrItsMajorLeague(releaseTitle, league))
        {
            homeMatches = homeMatches || ContainsOfficialTeamCode(releaseTitle, titleHomeName ?? homeTeamName)
                || ContainsOfficialTeamCode(releaseTitle, homeTeamName);
            awayMatches = awayMatches || ContainsOfficialTeamCode(releaseTitle, titleAwayName ?? awayTeamName)
                || ContainsOfficialTeamCode(releaseTitle, awayTeamName);
        }

        // The scorer's code proof: unique codes face each other in the
        // matchup, and a date or match number ties the title to this event.
        if (trustShortCodes)
        {
            homeMatches |= codeEvidence.HomeByCode;
            awayMatches |= codeEvidence.AwayByCode;
        }

        var normalizedHomeTeam = NormalizeTitle(homeTeamName);
        var normalizedAwayTeam = NormalizeTitle(awayTeamName);
        var homeVariantMatches = !homeMatches
            && TeamNameMatcher.ContainsRegularPluralVariant(normalizedRelease, normalizedHomeTeam);
        var awayVariantMatches = !awayMatches
            && TeamNameMatcher.ContainsRegularPluralVariant(normalizedRelease, normalizedAwayTeam);
        if ((homeVariantMatches || awayVariantMatches) && AllowsRegularPluralTeamMatch(
            releaseTitle,
            normalizedRelease,
            league,
            knownLeagues,
            normalizedHomeTeam,
            normalizedAwayTeam))
        {
            homeMatches |= homeVariantMatches;
            awayMatches |= awayVariantMatches;
        }

        return (homeMatches ? 1 : 0) + (awayMatches ? 1 : 0);
    }

    internal static bool AllowsRegularPluralTeamMatch(
        string releaseTitle,
        string normalizedRelease,
        League? eventLeague,
        IReadOnlyCollection<League>? knownLeagues,
        string normalizedHomeTeam,
        string normalizedAwayTeam)
    {
        if (string.IsNullOrWhiteSpace(normalizedHomeTeam) || string.IsNullOrWhiteSpace(normalizedAwayTeam))
            return false;

        // Missing library context cannot prove that a league token is absent.
        if (eventLeague == null || knownLeagues == null || knownLeagues.Count == 0)
            return false;

        var titleNamesOtherLeague = knownLeagues.Any(league =>
            !IsSameLeague(league, eventLeague) && TitleNamesLeague(releaseTitle, league));
        if (titleNamesOtherLeague)
            return false;

        return TeamNameMatcher.AllowsRegularPluralVariant(
            normalizedRelease,
            TitleNamesLeague(releaseTitle, eventLeague),
            normalizedHomeTeam,
            normalizedAwayTeam);
    }

    private static bool IsSameLeague(League left, League right)
    {
        if (left.Id != 0 && right.Id != 0)
            return left.Id == right.Id;

        if (!string.IsNullOrWhiteSpace(left.ExternalId) && !string.IsNullOrWhiteSpace(right.ExternalId))
            return left.ExternalId.Equals(right.ExternalId, StringComparison.OrdinalIgnoreCase);

        return left.Name.Equals(right.Name, StringComparison.OrdinalIgnoreCase)
            && LeagueSportRules.AreEquivalentSports(left.Sport, right.Sport);
    }

    private (string? HomeAlias, string? AwayAlias) ResolveTitleTeamAliases(Event evt)
    {
        if (string.IsNullOrWhiteSpace(evt.Title)) return (null, null);

        var titleTeams = Regex.Split(evt.Title, @"\s+vs\.?\s+", RegexOptions.IgnoreCase)
            .Select(name => name.Trim())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToArray();
        if (titleTeams.Length != 2) return (null, null);

        var first = NormalizeTitle(titleTeams[0]);
        var second = NormalizeTitle(titleTeams[1]);
        var alignedEvidence =
            (ContainsTeamName(first, evt.HomeTeamName!, evt.HomeTeam, titleTeams[0]) ? 1 : 0) +
            (ContainsTeamName(second, evt.AwayTeamName!, evt.AwayTeam, titleTeams[1]) ? 1 : 0);
        var reversedEvidence =
            (ContainsTeamName(first, evt.AwayTeamName!, evt.AwayTeam, titleTeams[0]) ? 1 : 0) +
            (ContainsTeamName(second, evt.HomeTeamName!, evt.HomeTeam, titleTeams[1]) ? 1 : 0);

        if (alignedEvidence == reversedEvidence) return (null, null);
        return alignedEvidence > reversedEvidence
            ? (titleTeams[0], titleTeams[1])
            : (titleTeams[1], titleTeams[0]);
    }

    /// <summary>
    /// Check if release title contains a team name, its abbreviation, or any known variation.
    /// Uses the team name string (always available) with optional Team nav property for ShortName.
    /// Checks against TeamNameVariationData for comprehensive abbreviation/nickname coverage.
    /// </summary>
    private bool ContainsTeamName(
        string normalizedRelease,
        string teamName,
        Team? team,
        string rawRelease,
        bool trustShortCodes = true)
    {
        var normalizedName = NormalizeTitle(teamName);

        // Check full team name (e.g., "Los Angeles Clippers")
        if (normalizedName.Length <= 4
            ? ContainsTeamAlias(normalizedRelease, rawRelease, teamName)
            : normalizedRelease.Contains(normalizedName, StringComparison.OrdinalIgnoreCase))
            return true;

        // Check short name from database if Team navigation property is loaded (e.g., "LAC")
        if (team != null && !string.IsNullOrEmpty(team.ShortName) &&
            (trustShortCodes || !IsShortCode(team.ShortName)) &&
            ContainsTeamAlias(normalizedRelease, rawRelease, team.ShortName))
            return true;

        // Check upstream-API alternate names (TheSportsDB strAlternate). For
        // teams whose canonical name is league-suffixed ("Chiefs Super Rugby")
        // the alternates often contain the bare scene-name ("Chiefs"), which
        // is what release groups actually use. Comma-separated; pipe and
        // slash separators show up occasionally in TSDB.
        if (team != null && !string.IsNullOrEmpty(team.AlternateName))
        {
            foreach (var alt in SplitAliases(team.AlternateName))
            {
                if (alt.Length < 2) continue;
                if (!trustShortCodes && IsShortCode(alt)) continue;
                if (ContainsTeamAlias(normalizedRelease, rawRelease, alt))
                    return true;
            }
        }

        // League-suffix-strip fallback. For traveling-circuit / branded
        // leagues the TSDB team name is "<Team> <League>" (e.g. "Chiefs
        // Super Rugby", "Crusaders Super Rugby", "Otago Highlanders" with
        // "Otago" being the regional prefix) but scene releases use the
        // bare team token. Strip any of the known suffixes we recognize
        // and check the remainder. See LeagueNameSuffixStripper for the
        // suffix list.
        var stripped = LeagueNameSuffixStripper.StripKnownSuffixes(teamName);
        if (stripped != null && stripped.Length >= 3 &&
            !stripped.Equals(teamName, StringComparison.OrdinalIgnoreCase))
        {
            if (normalizedRelease.Contains(NormalizeTitle(stripped), StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // National-team sport-suffix strip. TheSportsDB disambiguates non-football
        // national teams by appending the sport ("Italy Rugby", "Scotland Rugby",
        // "Italy Basketball") while release titles use the bare country ("Italy -
        // Scotland"). Strip that suffix - the team's own sport when known, else any
        // recognized sport - and check the remainder. Fallback only: the full name was
        // already checked above, and ValidateTeamNames still requires BOTH teams to
        // appear, so a lone country match cannot pass on its own.
        var sportStripped = LeagueNameSuffixStripper.StripNationalTeamSportSuffix(teamName, team?.Sport);
        if (sportStripped != null && sportStripped.Length >= 3 &&
            !sportStripped.Equals(teamName, StringComparison.OrdinalIgnoreCase))
        {
            if (normalizedRelease.Contains(NormalizeTitle(sportStripped), StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // Club-suffix strip. TheSportsDB canonical names for club sides are
        // frequently "<Place> Football Club" (all 18 AFL clubs, many soccer
        // sides) while releases use the bare club name ("Hawthorn Football
        // Club" vs "AFL 2026 Round 7 Hawthorn v ..."). Safe under the
        // both-teams-required rule: a bare place name alone can never match
        // a release by itself.
        var clubStripped = Regex.Replace(teamName, @"\s+(football club|cricket club|afc|fc)$", "",
            RegexOptions.IgnoreCase).Trim();
        if (clubStripped.Length >= 3 &&
            !clubStripped.Equals(teamName, StringComparison.OrdinalIgnoreCase))
        {
            if (normalizedRelease.Contains(NormalizeTitle(clubStripped), StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // User-defined aliases: the local, sync-safe list a user can edit per
        // team when release groups use names none of the upstream data has
        // ("GWS" for Greater Western Sydney, "ManCity", historical names).
        // Checked exactly like the upstream alternates above.
        if (team != null && !string.IsNullOrEmpty(team.UserAliases))
        {
            foreach (var alias in SplitAliases(team.UserAliases))
            {
                if (alias.Length < 2) continue;
                if (ContainsTeamAlias(normalizedRelease, rawRelease, alias))
                    return true;
            }
        }

        // Check team name variations (abbreviations, nicknames, alternate forms)
        // e.g., "LA Clippers" for "Los Angeles Clippers", "OKC" for "Oklahoma City Thunder"
        foreach (var (canonicalName, variations) in TeamNameVariationData.Variations)
        {
            // Check if this dictionary entry matches the team we're looking for
            if (normalizedName.Contains(NormalizeTitle(canonicalName), StringComparison.OrdinalIgnoreCase) ||
                NormalizeTitle(canonicalName).Contains(normalizedName, StringComparison.OrdinalIgnoreCase))
            {
                // This team matches - check if any variation appears in release
                foreach (var variation in variations)
                {
                    if (!trustShortCodes && IsShortCode(variation)) continue;
                    if (ContainsTeamAlias(normalizedRelease, rawRelease, variation))
                        return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// A short code is one upper-case word of two to four letters, such as "OKC" or "PHI".
    /// Nicknames like "Heat" are not codes, so the check never removes them.
    /// </summary>
    internal static bool IsShortCode(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length is >= 2 and <= 4 && trimmed.All(char.IsLetter) && trimmed.All(char.IsUpper);
    }

    private static readonly string[] MajorLeagueTokens = { "NBA", "NFL", "NHL", "MLB", "WNBA" };

    // Reads the league keys that the team code proof needs. The scorer holds no state.
    private static readonly ReleaseMatchScorer CodeLeagueReader = new();

    /// <summary>
    /// True when the title names a league other than the event league and does
    /// not name the event league. The known leagues come from the caller. The
    /// major US league names are always checked, because those leagues share
    /// many team codes. A league whose name holds the other name as whole words
    /// is not another league ("NBA" and "NBA Cup", "MLB" and "MLB Spring Training").
    /// </summary>
    private static bool TitleNamesOtherLeague(
        string releaseTitle,
        League? eventLeague,
        IReadOnlyCollection<League>? knownLeagues)
    {
        if (eventLeague == null) return false;
        if (TitleNamesLeague(releaseTitle, eventLeague)) return false;

        var eventLeagueName = NormalizeTitle(eventLeague.Name ?? string.Empty);

        if (knownLeagues != null &&
            knownLeagues.Any(other => !IsSameLeague(other, eventLeague)
                && !LeagueNamesOverlap(eventLeagueName, NormalizeTitle(other.Name ?? string.Empty))
                && TitleNamesLeague(releaseTitle, other)))
            return true;

        var normalizedTitle = NormalizeTitle(releaseTitle);
        return MajorLeagueTokens.Any(token =>
            !ContainsWholeWord(eventLeagueName, token) && ContainsWholeWord(normalizedTitle, token));
    }

    /// <summary>
    /// True when the title names the league, or names the major league whose
    /// name the league carries ("NBA" for "NBA Summer League").
    /// </summary>
    private static bool TitleNamesLeagueOrItsMajorLeague(string releaseTitle, League league)
    {
        if (TitleNamesLeague(releaseTitle, league)) return true;

        var leagueName = NormalizeTitle(league.Name ?? string.Empty);
        var normalizedTitle = NormalizeTitle(releaseTitle);
        return MajorLeagueTokens.Any(token =>
            ContainsWholeWord(leagueName, token) && ContainsWholeWord(normalizedTitle, token));
    }

    // One league name that starts with the other, such as "NBA Cup" and "NBA".
    // A name that only holds the other inside it ("Russian Premier League")
    // is a different league.
    private static bool LeagueNamesOverlap(string normalizedLeft, string normalizedRight)
    {
        if (normalizedLeft.Length == 0 || normalizedRight.Length == 0) return false;
        return StartsWithWholeWord(normalizedLeft, normalizedRight) || StartsWithWholeWord(normalizedRight, normalizedLeft);
    }

    private static bool StartsWithWholeWord(string text, string prefix) =>
        text.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
        text.StartsWith(prefix + " ", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the title carries an official code of the team as an upper-case
    /// token. Upper case keeps plain words such as "was", "car" or "min" from
    /// counting as a team.
    /// </summary>
    private static bool ContainsOfficialTeamCode(string rawRelease, string teamName) =>
        TeamCodeEvidence.ContainsOfficialCode(rawRelease, teamName);

    private static bool ContainsTeamAlias(string normalizedRelease, string? rawRelease, string alias)
    {
        var normalized = NormalizeTitle(alias);
        if (normalized.Length == 0) return false;

        // Keep spelled number words separate from dates and week numbers.
        var isNumberWord = normalized.All(char.IsDigit) && alias.Any(char.IsLetter);
        if (!isNumberWord && GetWordBoundaryRegex(normalized).IsMatch(normalizedRelease))
            return true;

        if (rawRelease == null) return false;
        if (isNumberWord && ContainsRawWholeAlias(rawRelease, alias))
            return true;

        var spelled = alias.Trim();
        if (spelled.Length < 2 || !spelled.All(char.IsLetter))
            return false;

        for (var offset = 0; offset < rawRelease.Length;)
        {
            var index = rawRelease.IndexOf(spelled, offset, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;
            var end = index + spelled.Length;
            var leftBoundary = index == 0 || !char.IsLetterOrDigit(rawRelease[index - 1]);
            var rightBoundary = end == rawRelease.Length || !char.IsLetterOrDigit(rawRelease[end]);
            if (leftBoundary && HasFusedConnectorAfter(rawRelease, end) ||
                rightBoundary && HasFusedConnectorBefore(rawRelease, index))
                return true;
            offset = index + 1;
        }

        return false;
    }

    private static bool ContainsRawWholeAlias(string title, string alias)
    {
        for (var offset = 0; offset < title.Length;)
        {
            var index = title.IndexOf(alias, offset, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;
            var end = index + alias.Length;
            if ((index == 0 || !char.IsLetterOrDigit(title[index - 1])) &&
                (end == title.Length || !char.IsLetterOrDigit(title[end])) &&
                !IsScheduleRoundLabelBefore(title, index))
                return true;
            offset = index + 1;
        }

        return false;
    }

    private static bool IsScheduleRoundLabelBefore(string title, int start)
    {
        var cursor = start - 1;
        while (cursor >= 0 && !char.IsLetterOrDigit(title[cursor])) cursor--;
        var end = cursor + 1;
        while (cursor >= 0 && char.IsLetter(title[cursor])) cursor--;
        var label = title.AsSpan(cursor + 1, end - cursor - 1);
        return label.Equals("week".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
               label.Equals("wk".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
               label.Equals("round".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
               label.Equals("rd".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
               label.Equals("matchday".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
               label.Equals("game".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
               label.Equals("match".AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasFusedConnectorAfter(string title, int end)
    {
        foreach (var connector in _fusedTeamConnectors)
        {
            if (end + connector.Length < title.Length &&
                title.AsSpan(end, connector.Length).Equals(connector.AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                char.IsAsciiLetterLower(title[end + connector.Length - 1]) &&
                char.IsAsciiLetterUpper(title[end + connector.Length]))
                return true;
        }

        return false;
    }

    private static bool HasFusedConnectorBefore(string title, int start)
    {
        foreach (var connector in _fusedTeamConnectors)
        {
            var connectorStart = start - connector.Length;
            if (connectorStart > 0 &&
                title.AsSpan(connectorStart, connector.Length).Equals(connector.AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                char.IsAsciiLetterLower(title[start - 1]) &&
                char.IsAsciiLetterUpper(title[start]) &&
                char.IsLetter(title[connectorStart - 1]))
                return true;
        }

        return false;
    }

    private static bool ContainsCanonicalTeamOrUserAlias(
        string normalizedRelease,
        string teamName,
        Team? team)
    {
        if (ContainsWholeWord(normalizedRelease, NormalizeTitle(teamName)))
            return true;

        if (team == null || string.IsNullOrWhiteSpace(team.UserAliases))
            return false;

        return SplitAliases(team.UserAliases)
            .Select(NormalizeTitle)
            .Any(alias => ContainsWholeWord(normalizedRelease, alias));
    }

    /// <summary>
    /// Split a comma/pipe/slash-separated alternate-name string into
    /// individual aliases. TheSportsDB's strAlternate / strLeagueAlternate
    /// uses commas in most cases but historical data has pipes and slashes
    /// too, so we handle all three.
    /// </summary>
    private static IEnumerable<string> SplitAliases(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) yield break;
        foreach (var part in raw.Split(new[] { ',', '|', '/' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!string.IsNullOrWhiteSpace(part))
                yield return part;
        }
    }

    /// <summary>
    /// Calculate word overlap between two titles (0.0 to 1.0)
    /// </summary>
    private double CalculateWordOverlap(string title1, string title2)
    {
        var words1 = ExtractSignificantWords(title1);
        var words2 = ExtractSignificantWords(title2);

        if (words1.Count == 0 || words2.Count == 0)
        {
            return 0;
        }

        var intersection = words1.Intersect(words2, StringComparer.OrdinalIgnoreCase).Count();
        var union = words1.Union(words2, StringComparer.OrdinalIgnoreCase).Count();

        return union > 0 ? (double)intersection / union : 0;
    }

    /// <summary>
    /// Extract significant words (excluding stop words) from a title
    /// Normalizes word numbers to digits for proper matching (Three -> 3)
    /// </summary>
    private static HashSet<string> ExtractSignificantWords(string title)
    {
        // First convert word numbers to digits
        var normalizedTitle = ConvertWordNumbersToDigits(title);

        var words = _splitSeparatorsRegex.Split(normalizedTitle)
            .Where(w => w.Length > 0 && !StopWords.Contains(w))
            .Select(w => w.ToLowerInvariant())
            .ToHashSet();

        return words;
    }

    /// <summary>
    /// Check if release contains a conflicting event identifier.
    /// e.g., searching for "UFC 299" but release contains "UFC 298"
    /// </summary>
    private string? CheckForConflictingEvent(string releaseTitle, Event evt)
    {
        // Extract the event's main identifier
        var eventNumber = ExtractEventNumber(evt.Title);
        if (eventNumber == null) return null;

        // Find all event numbers in the release
        var releaseNumbers = ExtractAllEventNumbers(releaseTitle);

        foreach (var num in releaseNumbers)
        {
            if (num != eventNumber)
            {
                // Different number found - this might be a different event
                return $"Event #{num} (expected #{eventNumber})";
            }
        }

        return null;
    }

    /// <summary>
    /// Extract all event numbers found in a title
    /// </summary>
    private List<int> ExtractAllEventNumbers(string title)
    {
        var numbers = new List<int>();
        foreach (var pattern in _eventNumberPatterns)
        {
            var matches = pattern.Matches(title);
            foreach (Match match in matches)
            {
                if (int.TryParse(match.Groups[1].Value, out var num))
                {
                    numbers.Add(num);
                }
            }
        }

        return numbers;
    }

    /// <summary>
    /// Normalize a title for comparison.
    /// Removes quality markers, release group, standardizes separators, and removes diacritics.
    /// </summary>
    /// <summary>
    /// Format words shared across whole sports. They describe a slot in a
    /// weekend/season (which session, which stage), never which series or
    /// matchup, so they carry no identity for the league gate.
    /// </summary>
    private static readonly HashSet<string> GenericEventWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "race", "races", "racing", "qualifying", "quali", "sprint", "shootout",
        "practice", "free", "session", "sessions", "warm", "warmup",
        "grand", "prix", "gp", "round", "rd", "stage", "lap", "laps",
        "game", "games", "match", "matches", "week", "matchday",
        "day", "night", "show", "final", "finals", "semifinal", "semifinals",
        "quarterfinal", "quarterfinals", "playoff", "playoffs",
        "cup", "series", "championship", "league", "season", "test", "testing",
    };

    /// <summary>
    /// Whether a release title names the event's league: canonical name, any
    /// alternate name, or a generated abbreviation ("Formula 1" → F1). Long
    /// aliases match inside the separator-collapsed title so fused forms like
    /// "Formula1" land; short aliases (F1, NBA) must sit on word boundaries
    /// or they'd match inside unrelated words ("sunbaked" contains "nba").
    /// </summary>
    public static bool TitleNamesLeague(string releaseTitle, League league)
    {
        if (string.IsNullOrWhiteSpace(releaseTitle) || league == null) return false;

        var normalizedTitle = NormalizeTitle(releaseTitle);
        var compactTitle = RemoveSeparators(normalizedTitle);

        foreach (var alias in LeagueAliases(league))
        {
            var normalizedAlias = NormalizeTitle(alias);
            if (string.IsNullOrWhiteSpace(normalizedAlias)) continue;

            var compactAlias = RemoveSeparators(normalizedAlias);
            if (compactAlias.Length >= 5 &&
                compactTitle.Contains(compactAlias, StringComparison.OrdinalIgnoreCase))
                return true;

            if (ContainsWholeWord(normalizedTitle, normalizedAlias))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Whether a library filename's series label (the text ahead of its
    /// SxxxxExx token, e.g. "V8 Supercars" in "V8 Supercars - S2026E19 - …")
    /// names the given league. Matches when the label's words are a subset of
    /// a league alias's words or one side contains the other in compact form.
    /// A label naming a DIFFERENT series must fail here — an agreeing episode
    /// number means nothing across leagues (every motorsport league has an
    /// episode 19).
    /// </summary>
    /// <summary>
    /// True when <paramref name="title"/> carries identity for an event in
    /// <paramref name="league"/> — i.e. it either names the league (or one of its
    /// aliases) or shares a distinctive word with the event's own title.
    ///
    /// Distinctive words are the event title minus format words shared across
    /// whole sports ("Race", "Qualifying", "Grand Prix"). What survives
    /// ("Chinese", "Hangtown", team names) actually identifies the event, whereas
    /// round / session / year agreement are SLOT signals — every series running
    /// the same weekend format has a Round 2 Race in 2026.
    ///
    /// Shared by the grab-side gate in ValidateRelease and the import-side gate in
    /// LibraryImportService.CalculateMatchConfidence so the two cannot drift apart.
    /// </summary>
    public static bool TitleHasLeagueIdentity(string title, string eventTitle, League league)
    {
        if (string.IsNullOrWhiteSpace(title) || league == null) return false;
        if (TitleNamesLeague(title, league)) return true;
        // The Russian sport name is the league's name in the language these
        // releases are titled in.
        if (WinterSportsNames.ReleaseLeagueKey(title) is { } winterSport &&
            LeagueReleaseNamePolicy.LeagueKey(league.Name) == winterSport) return true;
        if (string.IsNullOrWhiteSpace(eventTitle)) return false;

        var normalizedTitle = NormalizeTitle(title);
        return ExtractSignificantWords(NormalizeTitle(eventTitle))
            .Where(w => !w.All(char.IsDigit) && !GenericEventWords.Contains(w))
            .Any(w => ContainsWholeWord(normalizedTitle, w));
    }

    public static bool SeriesLabelMatchesLeague(string seriesLabel, League league)
    {
        if (string.IsNullOrWhiteSpace(seriesLabel) || league == null) return false;

        var normalizedLabel = NormalizeTitle(seriesLabel);
        if (string.IsNullOrWhiteSpace(normalizedLabel)) return false;
        var compactLabel = RemoveSeparators(normalizedLabel);
        var labelWords = normalizedLabel
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var alias in LeagueAliases(league))
        {
            var normalizedAlias = NormalizeTitle(alias);
            if (string.IsNullOrWhiteSpace(normalizedAlias)) continue;

            var compactAlias = RemoveSeparators(normalizedAlias);
            if (compactLabel.Equals(compactAlias, StringComparison.OrdinalIgnoreCase))
                return true;
            if (compactAlias.Length >= 5 && compactLabel.Contains(compactAlias, StringComparison.OrdinalIgnoreCase))
                return true;
            if (compactLabel.Length >= 5 && compactAlias.Contains(compactLabel, StringComparison.OrdinalIgnoreCase))
                return true;

            // Word-subset: "V8 Supercars" ⊆ "Australian V8 Supercars".
            // Requiring EVERY label word keeps siblings apart ("Formula 2"
            // is not a subset of "Formula 1").
            var aliasWords = normalizedAlias
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (labelWords.Count > 0 && labelWords.All(aliasWords.Contains))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Strict form of <see cref="SeriesLabelMatchesLeague"/>. The label must
    /// equal one alias of the league after normalisation. Containment and
    /// word-subset matches do not count.
    /// </summary>
    public static bool SeriesLabelEqualsLeagueAlias(string seriesLabel, League league)
    {
        if (string.IsNullOrWhiteSpace(seriesLabel) || league == null) return false;

        var compactLabel = RemoveSeparators(NormalizeTitle(seriesLabel));
        if (string.IsNullOrEmpty(compactLabel)) return false;

        return LeagueAliases(league)
            .Select(alias => RemoveSeparators(NormalizeTitle(alias)))
            .Any(alias => compactLabel.Equals(alias, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The league's name, its alternate names and its known short forms.
    /// </summary>
    internal static IEnumerable<string> LeagueNameAliases(League league) => LeagueAliases(league);

    private static IEnumerable<string> LeagueAliases(League league)
    {
        yield return league.Name;
        if (!string.IsNullOrEmpty(league.AlternateName))
        {
            foreach (var alias in SplitAliases(league.AlternateName))
                yield return alias;
        }

        foreach (var alias in FootballReleaseNamePolicy.LeagueAliases(league))
            yield return alias;

        // "<Word> <number>" series conventionally abbreviate to first letter
        // + number (Formula 1 → F1). Generated so leagues whose upstream
        // record carries no alternate names still match the common form.
        var abbrev = Regex.Match(league.Name ?? "", @"^([A-Za-z])[A-Za-z]*\s+(\d+)$");
        if (abbrev.Success)
            yield return abbrev.Groups[1].Value + abbrev.Groups[2].Value;

        // German releases call Formula 1 "Formel 1" and Formula E "Formel E"
        // (issue #443).
        var formula = Regex.Match(league.Name ?? "", @"^Formula\s+(\d+|E)$", RegexOptions.IgnoreCase);
        if (formula.Success)
            yield return "Formel " + formula.Groups[1].Value;
    }

    public static string NormalizeTitle(string title)
    {
        if (_normalizeTitleCache.TryGetValue(title, out var cached))
            return cached;

        var normalized = NormalizeTitleUncached(title);
        AddBounded(_normalizeTitleCache, title, normalized, ref _normalizeTitleCacheClearing);
        return normalized;
    }

    internal static string NormalizeTitleUncached(string title)
    {
        // Pre-compiled regex hot path. The matcher runs NormalizeTitle inside
        // ContainsTeamName, which itself runs inside the per-event / per-release
        // loop of RssSyncService — at scale that's millions of normalize calls
        // per cycle. Calling the static Regex.Replace(string,string,string,options)
        // overload at every call site re-parses the pattern through the global
        // 15-entry RegexCache and never compiles, so each call rebuilds the
        // automaton. Switching these five patterns and the fifteen ConvertWord-
        // NumbersToDigits patterns to private static readonly compiled fields
        // gives a >100× speedup on full RSS sync passes (managed-dump capture
        // pinned the freeze to this hot loop).
        var normalized = _releaseGroupSuffixRegex.Replace(title, "");
        normalized = _qualitySourceMarkersRegex.Replace(normalized, "");
        normalized = _yearParenRegex.Replace(normalized, "");
        normalized = _separatorsRegex.Replace(normalized, " ");

        // Convert word numbers to digits (for F1 "Free Practice Three" vs "Free Practice 3")
        normalized = ConvertWordNumbersToDigits(normalized);

        // Remove diacritics (São Paulo → Sao Paulo, München → Munchen)
        normalized = SearchNormalizationService.RemoveDiacritics(normalized);

        // Collapse extra whitespace
        normalized = _whitespaceRegex.Replace(normalized, " ").Trim();

        return normalized;
    }

    /// <summary>
    /// Case-insensitive whole-word containment on normalized (separator-collapsed)
    /// text. Word boundaries keep a surname like "Ng" from matching inside
    /// "boxing" - a plain Contains would.
    /// </summary>
    private static bool ContainsWholeWord(string normalizedText, string word)
    {
        if (string.IsNullOrWhiteSpace(word)) return false;
        return Regex.IsMatch(normalizedText, $@"\b{Regex.Escape(word)}\b", RegexOptions.IgnoreCase);
    }

    // A competition or session word after the last dash is part of the
    // name, not a release group: "Hungarian-Race", "Japanese-GP".
    private static readonly Regex _releaseGroupSuffixRegex = new(
        @"-(?!(?:gp|grand|prix|race|sprint|qualifying|quali|practice|fp[1-3]|q[1-3]|shootout|rennen|qualifikation|training)$)[A-Za-z0-9]+$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex _qualitySourceMarkersRegex = new(
        @"\b(2160p|1080p|720p|480p|4K|UHD|BluRay|Blu-Ray|WEB-DL|WEBRip|HDTV|DVDRip|x264|x265|HEVC|H\.?264|H\.?265|AAC|DTS|AC3|ATMOS)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex _yearParenRegex = new(
        @"[\(\[]?\d{4}[\)\]]?",
        RegexOptions.Compiled);

    private static readonly Regex _separatorsRegex = new(
        @"[\.\-_]+",
        RegexOptions.Compiled);

    private static readonly Regex _whitespaceRegex = new(
        @"\s+",
        RegexOptions.Compiled);

    /// <summary>
    /// Word-to-digit substitutions paired with a pre-compiled regex per word.
    /// Building the regex once at class-load time (instead of in the per-call
    /// loop below) is the single biggest perf win in the matcher — see the
    /// note on NormalizeTitle for the dump-capture context.
    /// </summary>
    private static readonly (Regex Pattern, string Replacement)[] _wordNumberPatterns = new[]
    {
        (new Regex(@"\bone\b",    RegexOptions.Compiled | RegexOptions.IgnoreCase), "1"),
        (new Regex(@"\btwo\b",    RegexOptions.Compiled | RegexOptions.IgnoreCase), "2"),
        (new Regex(@"\bthree\b",  RegexOptions.Compiled | RegexOptions.IgnoreCase), "3"),
        (new Regex(@"\bfour\b",   RegexOptions.Compiled | RegexOptions.IgnoreCase), "4"),
        (new Regex(@"\bfive\b",   RegexOptions.Compiled | RegexOptions.IgnoreCase), "5"),
        (new Regex(@"\bsix\b",    RegexOptions.Compiled | RegexOptions.IgnoreCase), "6"),
        (new Regex(@"\bseven\b",  RegexOptions.Compiled | RegexOptions.IgnoreCase), "7"),
        (new Regex(@"\beight\b",  RegexOptions.Compiled | RegexOptions.IgnoreCase), "8"),
        (new Regex(@"\bnine\b",   RegexOptions.Compiled | RegexOptions.IgnoreCase), "9"),
        (new Regex(@"\bten\b",    RegexOptions.Compiled | RegexOptions.IgnoreCase), "10"),
        (new Regex(@"\bfirst\b",  RegexOptions.Compiled | RegexOptions.IgnoreCase), "1"),
        (new Regex(@"\bsecond\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "2"),
        (new Regex(@"\bthird\b",  RegexOptions.Compiled | RegexOptions.IgnoreCase), "3"),
        (new Regex(@"\bfourth\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "4"),
        (new Regex(@"\bfifth\b",  RegexOptions.Compiled | RegexOptions.IgnoreCase), "5"),
    };

    /// <summary>
    /// Convert word numbers (one, two, three, first, second, third) to digits
    /// using the pre-compiled per-word regex table above. Allows
    /// "Free Practice Three" to match "Free Practice 3".
    /// </summary>
    private static string ConvertWordNumbersToDigits(string text)
    {
        foreach (var (pattern, replacement) in _wordNumberPatterns)
        {
            text = pattern.Replace(text, replacement);
        }
        return text;
    }

    private static bool IsPreviewContent(string releaseTitle)
    {
        // A group after a codec must not declare the program type.
        // Keep earlier title tokens even when the reported group says Preview.
        var groupSuffix = PreviewReleaseGroupSuffixPattern.Match(releaseTitle);
        var contentEnd = groupSuffix.Success ? groupSuffix.Index : releaseTitle.Length;
        if (groupSuffix.Success)
        {
            // A new technical segment separates title content from the final group.
            // A codec token alone can still belong to the first group.
            foreach (Match technicalSuffix in PreviewRenewedTechnicalSuffixPattern.Matches(releaseTitle))
            {
                if (technicalSuffix.Index > contentEnd)
                    contentEnd = technicalSuffix.Index;
            }
        }
        return PreviewContentPattern.IsMatch(releaseTitle[..contentEnd]);
    }

    /// <summary>
    /// Detect if a release is non-event content (press conference, interview, etc.)
    /// Returns the type of non-event content detected, or null if it appears to be actual event content.
    /// </summary>
    private static string? DetectNonEventContent(string releaseTitle)
    {
        if (_nonEventContentCache.TryGetValue(releaseTitle, out var cached))
            return cached;

        var detected = DetectNonEventContentUncached(releaseTitle);
        AddBounded(_nonEventContentCache, releaseTitle, detected, ref _nonEventContentCacheClearing);
        return detected;
    }

    internal static string? DetectNonEventContentUncached(string releaseTitle)
    {
        var searchableTitle = releaseTitle.Replace('_', ' ');
        foreach (var pattern in NonEventContentPatterns)
        {
            var match = pattern.Match(searchableTitle);
            if (match.Success)
            {
                // Return a human-readable description of what was detected
                var detected = match.Value.ToLowerInvariant();

                // Map to friendly names
                if (detected.Contains("press") && detected.Contains("conf"))
                    return "Press Conference";
                if (detected.Contains("driver") && detected.Contains("conference"))
                    return "Drivers Conference";
                if (detected.Contains("interview"))
                    return "Interview";
                if (detected.Contains("build") && detected.Contains("up"))
                    return "Build-up Show";
                if (detected.Contains("pre") && detected.Contains("show"))
                    return "Pre-show";
                if (detected.Contains("post"))
                    return "Post-event Show";
                if (detected.Contains("f1") && detected.Contains("show"))
                    return "F1 Show";
                if (detected.Contains("weigh") && detected.Contains("in"))
                    return "Weigh-in";
                if (detected.Contains("face") && detected.Contains("off"))
                    return "Face-off";
                if (detected.Contains("embedded"))
                    return "Embedded Series";
                if (detected.Contains("countdown"))
                    return "Countdown Show";
                if (detected.Contains("highlight"))
                    return "Highlights";
                if (detected.Contains("review"))
                    return "Review";
                if (detected.Contains("recap"))
                    return "Recap";
                if (detected.Contains("analysis"))
                    return "Analysis";
                if (detected.Contains("breakdown"))
                    return "Breakdown";
                if (detected.Contains("podcast"))
                    return "Podcast";
                if (detected.Contains("documentary"))
                    return "Documentary";
                if (detected.Contains("behind"))
                    return "Behind the Scenes";
                if (detected.Contains("featurette"))
                    return "Featurette";
                if (detected.Contains("promo"))
                    return "Promo";
                if (detected.Contains("trailer"))
                    return "Trailer";
                if (detected.Contains("warm") && detected.Contains("up"))
                    return "Warm-up Show";
                if (detected.Contains("notebook") || detected.Contains("kravitz"))
                    return "Ted's Notebook";
                if (detected.Contains("paddock") && detected.Contains("uncut"))
                    return "Paddock Uncut";
                if (detected.Contains("chequered") && detected.Contains("flag"))
                    return "Chequered Flag";
                if (detected.Contains("full") && detected.Contains("weekend"))
                    return "Full Weekend Compilation";
                if (detected.Contains("launch"))
                    return "Car/Season Launch";
                if (detected.Contains("test") && detected.Contains("upload"))
                    return "Tracker test upload";
                if (detected.Contains("condensed"))
                    return "Condensed cut (not the full event)";
                if (detected.Contains("22"))
                    return "All-22 coaches film (not the broadcast)";
                if (detected.Contains("coach"))
                    return "Coaches film (not the broadcast)";

                return detected; // Fallback to matched text
            }
        }

        return null; // No non-event content detected
    }

    /// <summary>
    /// Known sport identifiers that indicate a release belongs to a specific sport.
    /// Maps pattern to sport category. Used to detect cross-sport mismatches.
    /// </summary>
    private static readonly (Regex Pattern, string Sport)[] SportIdentifiers = new[]
    {
        // Motorsport series - CRITICAL: prevents cross-series matching (MotoGP vs F1, Moto3 vs F1, etc.)
        // Check more specific patterns first (Moto3 before MotoGP, F3 before F1).
        // All compiled — DetectDifferentSport iterates this every per-release scan.
        (new Regex(@"\bmoto[\.\-\s]*3\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Moto3"),
        (new Regex(@"\bmoto[\.\-\s]*2\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Moto2"),
        (new Regex(@"\bmoto[\.\-\s]*gp\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "MotoGP"),
        (new Regex(@"\b(?:formula|formel)[\.\-\s]*1[\.\-\s]*academy\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "F1 Academy"),
        (new Regex(@"\bf1[\.\-\s]*academy\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "F1 Academy"),
        (new Regex(@"\b(?:formula|formel)[\.\-\s]*e\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "FormulaE"),
        (new Regex(@"\b(?:formula|formel)[\.\-\s]*3\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Formula3"),
        (new Regex(@"\b(?:formula|formel)[\.\-\s]*2\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Formula2"),
        (new Regex(@"\b(?:formula|formel)[\.\-\s]*1\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Formula1"),
        (new Regex(@"\bf1[\.\b]", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Formula1"),
        (new Regex(@"\bf2[\.\b]", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Formula2"),
        (new Regex(@"\bf3[\.\b]", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Formula3"),
        (new Regex(@"\bindycar\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "IndyCar"),
        (new Regex(@"\bnascar\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "NASCAR"),
        (new Regex(@"\bwsbk\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "WSBK"),
        (new Regex(@"\bsuperbike", RegexOptions.Compiled | RegexOptions.IgnoreCase), "WSBK"),
        // TheSportsDB names the World Superbike league literally "SBK", and
        // some release groups use the bare SBK tag too. Same series family
        // as WSBK, so either spelling on either side must line up.
        (new Regex(@"\bsbk\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "WSBK"),
        (new Regex(@"\bwrc\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "WRC"),
        (new Regex(@"\bworld[\.\-\s]*rally\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "WRC"),
        (new Regex(@"\bwec\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "WEC"),
        (new Regex(@"\bworld[\.\-\s]*endurance\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "WEC"),
        // One-make / support series that share F1 race weekends, circuits and
        // dates. CRITICAL: these are NOT Formula 1 — without them a release like
        // "PorscheSupercup.La.Course.GP.Monaco" matches the F1 Monaco GP. \bporsche
        // (no trailing boundary) catches the joined "PorscheSupercup" token.
        (new Regex(@"\bporsche", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Porsche"),
        (new Regex(@"\bcarrera[\.\-\s]*cup\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Carrera Cup"),
        (new Regex(@"\bferrari[\.\-\s]*challenge\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Ferrari Challenge"),
        // Series that share round-number/session vocabulary with F1/MotoGP
        // weekends. A '2026 AMA Motocross Rd 2 ... Race Day' release matched
        // an F1 'Chinese Grand Prix - Race' (Round 2) purely on
        // year+round+session agreement and was auto-grabbed as an upgrade.
        (new Regex(@"\bmotocross\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Motocross"),
        (new Regex(@"\bsupercross\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Motocross"),
        (new Regex(@"\bmxgp\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "MXGP"),
        (new Regex(@"\bsupercars?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Supercars"),
        (new Regex(@"\bv8s?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Supercars"),
        (new Regex(@"\bdtm\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "DTM"),
        (new Regex(@"\bimsa\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "IMSA"),
        (new Regex(@"\bbtcc\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "BTCC"),
        (new Regex(@"\bmotoamerica\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "MotoAmerica"),
        (new Regex(@"\brallycross\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Rallycross"),

        // Olympics
        (new Regex(@"\bolympic", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Olympics"),
        (new Regex(@"\bolympiad", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Olympics"),
        (new Regex(@"\bwinter[\s\.\-_]*games\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Olympics"),
        (new Regex(@"\bsummer[\s\.\-_]*games\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Olympics"),

        // Winter sports
        (new Regex(@"\bsnowboard", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Snowboard"),
        (new Regex(@"\bski[\s\.\-_]*jump", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Ski Jumping"),
        (new Regex(@"\bcross[\s\.\-_]*country[\s\.\-_]*ski", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Cross-Country Skiing"),
        (new Regex(@"\balpine[\s\.\-_]*ski", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Alpine Skiing"),
        (new Regex(@"\bbiathlon\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Biathlon"),
        (new Regex(@"\bbobsled\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Bobsled"),
        (new Regex(@"\bbobsleigh\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Bobsled"),
        (new Regex(@"\bluge\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Luge"),
        (new Regex(@"\bcurling\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Curling"),
        (new Regex(@"\bfigure[\s\.\-_]*skat", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Figure Skating"),
        (new Regex(@"\bspeed[\s\.\-_]*skat", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Speed Skating"),
        (new Regex(@"\bice[\s\.\-_]*hockey\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Ice Hockey"),

        // Other sports that could have "qualifying" or similar session keywords
        (new Regex(@"\btennis\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Tennis"),
        (new Regex(@"\bgolf\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Golf"),
        (new Regex(@"\bcricket\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Cricket"),
        (new Regex(@"\brugby\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Rugby"),
        (new Regex(@"\bswimming\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Swimming"),
        (new Regex(@"\bathletics\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Athletics"),
        (new Regex(@"\bgymnastics\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Gymnastics"),
        (new Regex(@"\bwrestling\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Wrestling"),
        (new Regex(@"\bfencing\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Fencing"),
        (new Regex(@"\barchery\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Archery"),
        (new Regex(@"\bsailing\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Sailing"),
        (new Regex(@"\browing\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Rowing"),
        (new Regex(@"\bdiving\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Diving"),
        (new Regex(@"\bsurfing\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Surfing"),
        (new Regex(@"\bskateboard", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Skateboarding"),
    };

    /// <summary>
    /// Detect if a release belongs to a completely different sport than the event.
    /// Returns the detected sport name if a mismatch is found, null otherwise.
    ///
    /// This prevents cross-sport false positives where shared terminology (like "Qualifying")
    /// causes releases from one sport to match events from another.
    /// e.g., "Olympics.Snowboard.Qualifying" should NOT match "F1 Australian GP Qualifying"
    /// </summary>
    private string? DetectDifferentSport(string releaseTitle, Event evt)
    {
        // Build a set of sport identifiers that belong to the event's sport/league
        // We don't want to reject releases that match the event's own sport
        var eventSport = evt.Sport?.ToLowerInvariant() ?? "";
        var eventLeague = evt.League?.Name?.ToLowerInvariant() ?? "";
        var eventTitle = evt.Title?.ToLowerInvariant() ?? "";

        // Underscore is a WORD character, so the \b anchors every SportIdentifier
        // relies on never fire beside one: `\bformula[\.\-\s]*e\b` does not match
        // "…__Formula_E_2026_Round_15_Tokyo_Race…". Indexers that repackage NZBs
        // emit exactly that shape, and such a release reached an F1 event in
        // production — the outer NZB name began with the token "Formula1", which
        // satisfies TitleNamesLeague's compact-alias check, so the league-identity
        // gate vouched for it while its actual content was Formula E. This guard
        // was the only layer that could reject it, and it was the layer that could
        // not see the name.
        //
        // Mapping '_' to '.' restores the boundaries for all ~40 patterns at once,
        // rather than rewriting each one. '.' is already an accepted separator in
        // every pattern's character class, so this changes nothing else.
        var normalizedTitle = releaseTitle.Replace('_', '.');

        // Where in the title a series has already been recognised as the
        // event's own. The list runs most specific first, and a later, broader
        // pattern can match the very same characters: "F1.Academy" is correctly
        // read as F1 Academy and then the bare F1 pattern fires on the same
        // "F1", so a perfectly good F1 Academy release was rejected as being
        // Formula 1. A match that overlaps ground already accounted for is the
        // same token seen again, not a second series.
        var accountedFor = new List<(int Start, int End)>();

        foreach (var (pattern, sport) in SportIdentifiers)
        {
            // Every occurrence, not just the first. A title can name the
            // event's own series and a different one, and the broad pattern's
            // first hit often sits inside the specific token ("F1" inside
            // "F1.Academy"). Judging that one hit alone and moving on left the
            // standalone token later in the name unexamined, so a cross-series
            // bundle passed.
            var matches = pattern.Matches(normalizedTitle);
            if (matches.Count == 0) continue;

            var sportLower = sport.ToLowerInvariant();
            if (LeagueReleaseNamePolicy.AllowsCrossSportLabel(releaseTitle, evt, sport))
            {
                continue;
            }

            // Does this identifier describe the event's own series? All four
            // tests below decide that for the pattern as a whole, so they are
            // asked once rather than per occurrence.
            var belongsToEvent =
                // Named directly by the event's sport, league or title.
                eventSport.Contains(sportLower)
                || eventLeague.Contains(sportLower)
                || eventTitle.Contains(sportLower)
                // Or the reverse: the pattern matches the event's own context.
                || pattern.IsMatch(eventSport)
                || pattern.IsMatch(eventLeague)
                // Sibling-alias hatch: a series can have several spellings
                // (WSBK releases vs the "SBK" league name TheSportsDB uses).
                // If ANY pattern mapping to the same series matches the event's
                // own sport, league or title, the release is that event's
                // series, not a mismatch. The single matched pattern cannot
                // see its own aliases.
                || SportIdentifiers.Any(si => si.Sport == sport &&
                        (si.Pattern.IsMatch(eventSport) || si.Pattern.IsMatch(eventLeague) || si.Pattern.IsMatch(eventTitle)))
                // Separator-insensitive fallback: fused labels like "Formula1"
                // (kept distinct internally) never literally appear in a real
                // league name like "Formula 1" with its space, so a bare "F1"
                // release abbreviation had no escape hatch above and was hard
                // rejected against its own league.
                || RemoveSeparators(eventSport).Contains(RemoveSeparators(sportLower))
                || RemoveSeparators(eventLeague).Contains(RemoveSeparators(sportLower))
                || RemoveSeparators(eventTitle).Contains(RemoveSeparators(sportLower));

            if (belongsToEvent)
            {
                // Every occurrence is this event's own series, so a broader
                // pattern firing on the same characters later is that same
                // token seen again rather than a second series.
                foreach (System.Text.RegularExpressions.Match m in matches)
                {
                    accountedFor.Add((m.Index, m.Index + m.Length));
                }
                continue;
            }

            // A different series. Any occurrence standing on ground no more
            // specific pattern claimed is a real mismatch.
            foreach (System.Text.RegularExpressions.Match m in matches)
            {
                var start = m.Index;
                var end = start + m.Length;
                if (accountedFor.Any(span => start < span.End && span.Start < end))
                {
                    continue;
                }

                return sport;
            }
        }

        return null;
    }

    private static string RemoveSeparators(string s) => Regex.Replace(s, @"[\s\.\-]", "");

    /// <summary>
    /// Known motorsport locations — used to detect when a release contains a different
    /// Grand Prix location than the event being searched for.
    /// Key: canonical name, Value: aliases/demonyms that also identify this location.
    /// </summary>
    private static readonly Dictionary<string, HashSet<string>> MotorsportLocations = new(StringComparer.OrdinalIgnoreCase)
    {
        { "Australia", new(StringComparer.OrdinalIgnoreCase) { "Australian", "Melbourne", "Albert Park", "Australien", "Australie" } },
        { "Bahrain", new(StringComparer.OrdinalIgnoreCase) { "Bahraini", "Sakhir", "Bahrein", "Barein" } },
        { "Saudi Arabia", new(StringComparer.OrdinalIgnoreCase) { "Saudi", "Jeddah", "Saudi Arabien", "Arabie Saoudite", "Arabia Saudita", "Arabia Saudi" } },
        { "Japan", new(StringComparer.OrdinalIgnoreCase) { "Japanese", "Suzuka", "Japon", "Giappone", "Japao" } },
        { "China", new(StringComparer.OrdinalIgnoreCase) { "Chinese", "Shanghai", "Chine", "Cina" } },
        { "Miami", new(StringComparer.OrdinalIgnoreCase) { "Miami Gardens" } },
        { "Emilia Romagna", new(StringComparer.OrdinalIgnoreCase) { "Imola", "San Marino" } },
        { "Monaco", new(StringComparer.OrdinalIgnoreCase) { "Monte Carlo", "Monegasque" } },
        { "Spain", new(StringComparer.OrdinalIgnoreCase) { "Spanish", "Barcelona", "Catalunya", "Catalonia", "Catalan", "Espagne", "Catalogne", "Spanien", "Spagna", "Espana", "Espanha" } },
        { "Canada", new(StringComparer.OrdinalIgnoreCase) { "Canadian", "Montreal", "Kanada" } },
        { "Austria", new(StringComparer.OrdinalIgnoreCase) { "Austrian", "Spielberg", "Red Bull Ring", "Autriche", "Oesterreich", "Osterreich" } },
        { "Britain", new(StringComparer.OrdinalIgnoreCase) { "British", "Silverstone", "UK", "Great Britain", "United Kingdom", "Grande Bretagne", "Angleterre", "Grossbritannien", "Gran Bretagna", "Gran Bretana", "Gra Bretanha", "Reino Unido" } },
        { "United Kingdom", new(StringComparer.OrdinalIgnoreCase) { "British", "Britain", "Silverstone", "UK", "Great Britain", "Grande Bretagne", "Angleterre", "Grossbritannien", "Gran Bretagna", "Gran Bretana", "Gra Bretanha", "Reino Unido" } },
        { "Hungary", new(StringComparer.OrdinalIgnoreCase) { "Hungarian", "Budapest", "Hungaroring", "Hongrie", "Balaton Park", "Ungarn", "Ungheria", "Hungria" } },
        { "Belgium", new(StringComparer.OrdinalIgnoreCase) { "Belgian", "Spa", "Spa-Francorchamps", "Belgique", "Belgien", "Belgio", "Belgica" } },
        { "Netherlands", new(StringComparer.OrdinalIgnoreCase) { "Dutch", "Zandvoort", "Assen", "Pays Bas", "Niederlande", "Olanda", "Paesi Bassi", "Paises Bajos", "Holland", "Holanda", "Paises Baixos" } },
        { "Italy", new(StringComparer.OrdinalIgnoreCase) { "Italian", "Monza", "Mugello", "Italie", "Italien", "Italia" } },
        { "Azerbaijan", new(StringComparer.OrdinalIgnoreCase) { "Azerbaijani", "Baku", "Aserbaidschan", "Azerbaidjan", "Azerbaigian", "Azerbaiyan", "Azerbaijao" } },
        { "Singapore", new(StringComparer.OrdinalIgnoreCase) { "Singaporean", "Marina Bay", "Singapur", "Singapour", "Cingapura" } },
        { "United States", new(StringComparer.OrdinalIgnoreCase) { "USA", "US", "American", "America", "Americas", "Circuit of the Americas", "COTA", "Austin", "Texas", "Etats Unis", "Vereinigte Staaten", "Stati Uniti", "Estados Unidos" } },
        { "Mexico", new(StringComparer.OrdinalIgnoreCase) { "Mexican", "Mexico City", "Mexique", "Mexiko", "Messico" } },
        { "Brazil", new(StringComparer.OrdinalIgnoreCase) { "Brazilian", "Sao Paulo", "Interlagos", "Bresil", "Brasilien", "Brasil", "Brasile", "San Paolo" } },
        { "Las Vegas", new(StringComparer.OrdinalIgnoreCase) { "Vegas" } },
        { "Qatar", new(StringComparer.OrdinalIgnoreCase) { "Qatari", "Lusail", "Katar", "Catar" } },
        { "Abu Dhabi", new(StringComparer.OrdinalIgnoreCase) { "AbuDhabi", "Yas Marina", "UAE", "Vereinigte Arabische Emirate", "Emirats Arabes Unis", "Abou Dhabi", "Abu Dabi", "Emiratos Arabes Unidos", "Emirados Arabes Unidos" } },
        { "Thailand", new(StringComparer.OrdinalIgnoreCase) { "Thai", "Buriram", "Chang", "Tailandia" } },
        { "Malaysia", new(StringComparer.OrdinalIgnoreCase) { "Malaysian", "Sepang", "Malaisie", "Malasia" } },
        { "Argentina", new(StringComparer.OrdinalIgnoreCase) { "Argentine", "Argentinian", "Termas", "Argentinien" } },
        { "Portugal", new(StringComparer.OrdinalIgnoreCase) { "Portuguese", "Portimao", "Algarve" } },
        { "France", new(StringComparer.OrdinalIgnoreCase) { "French", "Le Mans", "Paul Ricard", "Frankreich", "Francia", "Franca" } },
        { "Germany", new(StringComparer.OrdinalIgnoreCase) { "German", "Sachsenring", "Hockenheim", "Nurburgring", "Allemagne", "Deutschland", "Germania", "Alemania", "Alemanha" } },
        { "India", new(StringComparer.OrdinalIgnoreCase) { "Indian" } },
        { "South Africa", new(StringComparer.OrdinalIgnoreCase) { "South African", "Kyalami", "Sudafrica", "Africa do Sul" } },
        { "Korea", new(StringComparer.OrdinalIgnoreCase) { "Korean", "Yeongam", "Corea", "Coreia" } },
        { "Russia", new(StringComparer.OrdinalIgnoreCase) { "Russian", "Sochi", "Rusia" } },
        { "Turkey", new(StringComparer.OrdinalIgnoreCase) { "Turkish", "Istanbul", "Turkei", "Turquie", "Turchia", "Turquia" } },
        { "Vietnam", new(StringComparer.OrdinalIgnoreCase) { "Vietnamese", "Hanoi" } },
        { "Macau", new(StringComparer.OrdinalIgnoreCase) { "Macanese" } },
        { "Indonesia", new(StringComparer.OrdinalIgnoreCase) { "Indonesian", "Mandalika", "Indonesien" } },
        { "New Zealand", new(StringComparer.OrdinalIgnoreCase) { "New Zealander" } },
        { "Sweden", new(StringComparer.OrdinalIgnoreCase) { "Swedish" } },
        { "Finland", new(StringComparer.OrdinalIgnoreCase) { "Finnish" } },
        { "Chile", new(StringComparer.OrdinalIgnoreCase) { "Chilean", "Santiago" } },
        { "Uruguay", new(StringComparer.OrdinalIgnoreCase) { "Uruguayan" } },
        { "Colombia", new(StringComparer.OrdinalIgnoreCase) { "Colombian" } },
        { "Morocco", new(StringComparer.OrdinalIgnoreCase) { "Moroccan", "Marrakech" } },
    };

    // A country that hosts more than one Grand Prix does not say which of its
    // races a release is; the round number decides.
    private static readonly Dictionary<string, string> SharedCountryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["United States"] = "United States",
        ["USA"] = "United States",
        ["America"] = "United States",
        ["American"] = "United States",
        ["Etats Unis"] = "United States",
        ["Vereinigte Staaten"] = "United States",
        ["Stati Uniti"] = "United States",
        ["Estados Unidos"] = "United States",
        ["Italy"] = "Italy",
        ["Italian"] = "Italy",
        ["Italie"] = "Italy",
        ["Italien"] = "Italy",
        ["Italia"] = "Italy",
    };

    // Groups that number every session write "2026x98". No season has 30 rounds.
    private const int MaxFormulaOneRound = 30;

    // These place names are also broadcaster names: "Sky Sport Italia",
    // "Sky Deutschland", "DAZN Espana", "ESPN Brasil". Such a name counts as
    // a place only after a race name, as in "GP Italia" or "Grosser Preis
    // von Deutschland". Elsewhere it counts for nothing (issue #443).
    internal static readonly HashSet<string> BroadcasterPlaceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Italia", "Deutschland", "Espana", "Brasil"
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> _broadcasterPlaceRegexCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static Regex BroadcasterPlaceRegex(string name) => _broadcasterPlaceRegexCache.GetOrAdd(name, n => new Regex(
        $@"\b(?:gp|gran\s+premio|gran\s+premi|grand\s+prix|grosser\s+preis|grande\s+premio)(?:\s+(?:de|do|da|di|del|della|du|von|of|d))?[\s']+{Regex.Escape(n)}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase));

    internal static System.Text.RegularExpressions.Match? FindBroadcasterPlace(string normalizedTitle, string name)
    {
        var match = BroadcasterPlaceRegex(name).Match(normalizedTitle);
        return match.Success ? match : null;
    }

    /// <summary>
    /// Parent-child location relationships. A release containing both "USA" and "Las Vegas"
    /// is NOT conflicting — Las Vegas is in the USA. From community PR #43.
    /// </summary>
    private static readonly Dictionary<string, HashSet<string>> LocationHierarchy = new(StringComparer.OrdinalIgnoreCase)
    {
        { "United States", new(StringComparer.OrdinalIgnoreCase) { "Las Vegas", "Miami", "Austin", "COTA", "Texas" } },
        { "Italy", new(StringComparer.OrdinalIgnoreCase) { "Emilia Romagna", "Monza", "Imola", "Mugello" } },
        { "Britain", new(StringComparer.OrdinalIgnoreCase) { "Silverstone" } },
        { "United Kingdom", new(StringComparer.OrdinalIgnoreCase) { "Silverstone" } },
        { "Spain", new(StringComparer.OrdinalIgnoreCase) { "Barcelona", "Catalunya" } },
        { "France", new(StringComparer.OrdinalIgnoreCase) { "Le Mans", "Paul Ricard" } },
        { "Germany", new(StringComparer.OrdinalIgnoreCase) { "Sachsenring", "Hockenheim", "Nurburgring" } },
        { "Australia", new(StringComparer.OrdinalIgnoreCase) { "Melbourne", "Albert Park", "Phillip Island" } },
        { "Japan", new(StringComparer.OrdinalIgnoreCase) { "Suzuka" } },
        { "Saudi Arabia", new(StringComparer.OrdinalIgnoreCase) { "Jeddah" } },
        { "Qatar", new(StringComparer.OrdinalIgnoreCase) { "Lusail" } },
        { "Abu Dhabi", new(StringComparer.OrdinalIgnoreCase) { "Yas Marina" } },
        { "Malaysia", new(StringComparer.OrdinalIgnoreCase) { "Sepang" } },
        { "Thailand", new(StringComparer.OrdinalIgnoreCase) { "Buriram", "Chang" } },
        { "Netherlands", new(StringComparer.OrdinalIgnoreCase) { "Zandvoort", "Assen" } },
    };

    // A child is a race of its own when it is a race name, or another
    // race's alias such as Imola. Britain and United Kingdom share
    // Silverstone, so an alias of another country does not count.
    private static bool IsRaceOfItsOwn(string child, string parent) =>
        GetOwnRace(child, parent) != null;

    // The country a country-only release names, or null when the release names
    // a race of its own. Lengthy non-shared names (Las Vegas, Miami, Austin,
    // COTA, Monza, Imola, Brazil) are races, not the country alone.
    private static string? GetSharedCountryOnly(string normalizedRelease)
    {
        foreach (var (name, country) in SharedCountryNames)
        {
            if (!NamesPlace(normalizedRelease, name)) continue;

            foreach (var (location, aliases) in MotorsportLocations)
            {
                foreach (var other in aliases.Append(location))
                {
                    if (other.Length > 2 && !SharedCountryNames.ContainsKey(other) &&
                        NamesPlace(normalizedRelease, other))
                        return null;
                }
            }

            return country;
        }

        return null;
    }

    // True when the event names the country itself, or one of its circuits.
    private static bool EventIsInCountry(string normalizedEvent, string country)
    {
        if (HasMotorsportLocation(normalizedEvent, country)) return true;
        if (!LocationHierarchy.TryGetValue(country, out var children)) return false;

        foreach (var child in children)
        {
            var race = GetOwnRace(child, country);
            if (race != null && HasMotorsportLocation(normalizedEvent, race)) return true;
            if (HasMotorsportLocation(normalizedEvent, child)) return true;
        }

        return false;
    }

    private static string? GetOwnRace(string child, string parent)
    {
        if (MotorsportLocations.ContainsKey(child))
            return child;

        return MotorsportLocations.FirstOrDefault(location =>
            !location.Key.Equals(parent, StringComparison.OrdinalIgnoreCase) &&
            !LocationHierarchy.ContainsKey(location.Key) &&
            location.Value.Contains(child)).Key;
    }

    private static string? FindOtherRaceInCountry(
        string normalizedRelease,
        HashSet<string> eventLocations,
        HashSet<string> expandedLocations)
    {
        foreach (var (parent, children) in LocationHierarchy)
        {
            if (!eventLocations.Contains(parent)) continue;
            foreach (var child in children)
            {
                // Imola is an alias of Emilia Romagna. Check that race and all its aliases.
                var race = GetOwnRace(child, parent);
                if (race == null) continue;

                if (!expandedLocations.Contains(race) && HasMotorsportLocation(normalizedRelease, race))
                    return race;
            }
        }

        return null;
    }

    private static bool HasSharedMotorsportLocation(string normalizedRelease, string normalizedEvent)
    {
        var selectedRace = GetPrimaryMotorsportLocation(normalizedEvent);
        return selectedRace != null && HasMotorsportLocation(normalizedRelease, selectedRace);
    }

    private static bool HasMotorsportLocation(string normalizedTitle, string location)
    {
        // A location child such as Monza or Austin is an alias, not a key.
        // Match the child itself when it has no entry.
        var aliases = MotorsportLocations.TryGetValue(location, out var found)
            ? found
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = aliases.Append(location);
        return names.Any(name => !SearchNormalizationService.SceneLanguageTags.Contains(name) &&
            (BroadcasterPlaceNames.Contains(name)
                ? FindBroadcasterPlace(normalizedTitle, name) != null
                : GetWordBoundaryRegex(name).IsMatch(normalizedTitle)));
    }

    private static string? GetPrimaryMotorsportLocation(string normalizedTitle, bool releaseTitle = false)
    {
        string? firstLocation = null;
        var firstIndex = int.MaxValue;
        foreach (var (location, aliases) in MotorsportLocations)
        {
            var names = aliases.Append(location);
            foreach (var name in names)
            {
                var match = releaseTitle
                    ? FindPlaceName(normalizedTitle, name)
                    : GetWordBoundaryRegex(name).Match(normalizedTitle);
                if (match is not { Success: true } || match.Index >= firstIndex)
                    continue;

                firstLocation = location;
                firstIndex = match.Index;
            }
        }

        return firstLocation;
    }

    // A language tag such as "GERMAN" in "Rennen.GERMAN.1080p" is not a
    // place, so this skips it (issue #443). Use it on release titles only.
    // An event title such as "French Round" names a place.
    private static System.Text.RegularExpressions.Match? FindPlaceName(string normalizedTitle, string name)
    {
        if (BroadcasterPlaceNames.Contains(name))
            return FindBroadcasterPlace(normalizedTitle, name);

        foreach (System.Text.RegularExpressions.Match match in GetWordBoundaryRegex(name).Matches(normalizedTitle))
        {
            if (!LanguageDetector.IsLanguageTag(normalizedTitle, match.Index, match.Length))
                return match;
        }

        return null;
    }

    private static bool NamesPlace(string normalizedTitle, string name) =>
        FindPlaceName(normalizedTitle, name) != null;

    /// <summary>
    /// Detect if a release title contains a different motorsport location than the event.
    /// Returns the conflicting locations, or null if no conflict detected.
    /// Handles parent-child hierarchy (e.g., "USA Las Vegas" is NOT conflicting with "Las Vegas" event).
    /// </summary>
    private (string EventLocation, string ReleaseLocation)? DetectConflictingLocation(
        string releaseTitle, string eventTitle, out bool namesEventLocation)
    {
        namesEventLocation = false;
        var normalizedRelease = NormalizeTitle(releaseTitle);
        var normalizedEvent = NormalizeTitle(eventTitle);

        // Build the set of locations that the EVENT refers to (including hierarchy relatives)
        var eventLocations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (location, aliases) in MotorsportLocations)
        {
            // Match whole words only. "US" is inside "Australian" and "Houston".
            if (GetWordBoundaryRegex(location).IsMatch(normalizedEvent) ||
                aliases.Any(a => GetWordBoundaryRegex(a).IsMatch(normalizedEvent)))
            {
                eventLocations.Add(location);
                foreach (var alias in aliases)
                    eventLocations.Add(alias);
            }
        }

        if (eventLocations.Count == 0) return null; // Can't determine event location

        // Expand with parent-child hierarchy (PR #43 logic).
        //
        // A venue implies its country, so a release naming the country is
        // compatible with an event at one of its circuits. The other direction
        // is not symmetric, and treating it as though it were let a release
        // for one race pass as another: the United States holds three separate
        // Grands Prix, so a Miami event picked up Las Vegas through their
        // shared parent and a Las Vegas release sailed through validation for
        // the Miami race. Italy is the same story with Monza and Imola.
        //
        // A country therefore only inherits the children that are not races in
        // their own right. "Silverstone" and "Suzuka" are just names for the
        // British and Japanese races; "Miami", "Las Vegas" and "Emilia
        // Romagna" (Imola) are races of their own and are never inherited.
        //
        // The same rule applies upward. Such a race does not imply its
        // country, because the country name is also the name of another race.
        // "United States Grand Prix" is Austin, not Miami (issue #419).
        foreach (var (parent, children) in LocationHierarchy)
        {
            if (children.Any(c => eventLocations.Contains(c) && !IsRaceOfItsOwn(c, parent)))
                eventLocations.Add(parent);
        }

        foreach (var (parent, children) in LocationHierarchy)
        {
            if (!eventLocations.Contains(parent)) continue;
            foreach (var child in children)
            {
                if (IsRaceOfItsOwn(child, parent)) continue;
                eventLocations.Add(child);
            }
        }

        // Also add aliases of any newly-added locations
        var expandedLocations = new HashSet<string>(eventLocations, StringComparer.OrdinalIgnoreCase);
        foreach (var loc in eventLocations)
        {
            if (MotorsportLocations.TryGetValue(loc, out var aliases))
                foreach (var alias in aliases)
                    expandedLocations.Add(alias);
        }

        // Find the primary event location name for error messages
        string eventLocationName = eventLocations.FirstOrDefault() ?? "Unknown";

        // A release that names another race in the event's country is for
        // that race, even when it also names the country. "USA Miami" is not
        // the United States Grand Prix (issue #419).
        var otherRaceInCountry = FindOtherRaceInCountry(normalizedRelease, eventLocations, expandedLocations);
        if (otherRaceInCountry != null)
            return (eventLocationName, otherRaceInCountry);

        // If the release names the event's OWN location it is for this event, so
        // do not hard-reject it just because some other location-like word also
        // appears. The common offender is a scene language tag: a German-dubbed
        // release like "...GP.Monaco.Rennen.GERMAN.1080p" carries the "German"
        // demonym, which aliases to Germany, and was rejected for the Monaco GP
        // even though it clearly says "Monaco". A genuinely wrong-race release
        // (e.g. "German GP" for a Monaco event) does NOT contain the event
        // location, so it still falls through to the conflict check below.
        //
        // Evidence built ONLY from a demonym that doubles as a scene language
        // tag is weak: for a France event, "[FRENCH] ... Grand Prix De Hongrie"
        // matches "French" purely as the audio language. Weak evidence still
        // protects the release from rejection, but only while no competing
        // location is named - when the release also names a DIFFERENT known
        // location (Hongrie -> Hungary), the concrete location outranks the
        // language tag and the conflict check below runs (issue #156).
        //
        // A name that is also a broadcaster name counts only after a race
        // name, as in "GP Italia" (see BroadcasterPlaceNames).
        bool releaseNamesEventLocationStrongly = expandedLocations.Any(loc =>
            loc.Length > 2
            && !SearchNormalizationService.SceneLanguageTags.Contains(loc)
            && (BroadcasterPlaceNames.Contains(loc)
                ? FindBroadcasterPlace(normalizedRelease, loc) != null
                : GetWordBoundaryRegex(loc).IsMatch(normalizedRelease)));
        namesEventLocation = releaseNamesEventLocationStrongly;
        if (releaseNamesEventLocationStrongly)
            return null;

        // Check if release contains a DIFFERENT location
        foreach (var (location, aliases) in MotorsportLocations)
        {
            if (expandedLocations.Contains(location)) continue; // Compatible with event location

            // Check if release contains this different location
            bool releaseHasThisLocation =
                NamesPlace(normalizedRelease, location) ||
                aliases.Any(a => a.Length > 2 && NamesPlace(normalizedRelease, a));

            if (releaseHasThisLocation)
            {
                return (eventLocationName, location);
            }
        }

        return null;
    }

    private static int? ExtractReleaseStageNumber(string title)
    {
        var match = ReleaseStagePattern.Match(title);
        return match.Success && int.TryParse(match.Groups[1].Value, out var stage) ? stage : null;
    }

    private static int? ExtractRallyStageNumber(string title)
    {
        var match = RallyStagePattern.Match(title);
        return match.Success && int.TryParse(match.Groups[1].Value, out var stage) ? stage : null;
    }

    private static bool TryExtractStandaloneYear(string title, out int year)
    {
        year = 0;
        var match = StandaloneYearPattern.Match(title);
        return match.Success && int.TryParse(match.Groups["year"].Value, out year);
    }

    private static bool HasStrongIndividualTitleIdentity(string releaseTitle, string eventTitle)
    {
        var eventWords = Regex.Matches(eventTitle, @"[\p{L}\p{M}\p{N}]+")
            .Select(match => CanonicalIndividualWord(match.Value))
            .Where(word => word.Length > 1 && !word.All(char.IsDigit) &&
                !StopWords.Contains(word) && !GenericEventWords.Contains(word))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var releaseWords = Regex.Matches(releaseTitle, @"[\p{L}\p{M}\p{N}]+")
            .Select(match => CanonicalIndividualWord(match.Value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return eventWords.Length >= 2 && eventWords.All(releaseWords.Contains);
    }

    private static string CanonicalIndividualWord(string word) => word.ToLowerInvariant() switch
    {
        "womens" or "female" or "femme" or "femmes" => "women",
        "mens" or "male" or "homme" or "hommes" => "men",
        _ => word.ToLowerInvariant()
    };

    private static int? ExtractGolfRoundNumber(string title)
    {
        var numeric = GolfNumberedRoundPattern.Match(title);
        if (numeric.Success && int.TryParse(numeric.Groups["round"].Value, out var round)) return round;

        var ordinal = GolfOrdinalRoundPattern.Match(title);
        if (ordinal.Success && int.TryParse(ordinal.Groups["round"].Value, out round)) return round;

        var named = GolfNamedRoundPattern.Match(title);
        if (!named.Success) return null;
        return named.Groups["round"].Value.ToLowerInvariant() switch
        {
            "first" => 1,
            "second" => 2,
            "third" => 3,
            "fourth" or "final" => 4,
            _ => null
        };
    }

    private static bool GolfTournamentIdentityMatches(string releaseTitle, string eventTitle)
    {
        if (Regex.IsMatch(eventTitle, @"\bmasters\s+tournament\b", RegexOptions.IgnoreCase))
        {
            return Regex.IsMatch(releaseTitle,
                @"\b(?:the\s+)?augusta\s+masters\b|\bthe\s+masters\b|\bmasters\s+tournament\b",
                RegexOptions.IgnoreCase);
        }

        if (Regex.IsMatch(eventTitle, @"\bkpmg\b.*\bwomens?\b.*\bpga\s+championship\b", RegexOptions.IgnoreCase))
        {
            return Regex.IsMatch(releaseTitle, @"\bkpmg\b.*\bwomens?\b.*\bpga\s+championship\b", RegexOptions.IgnoreCase);
        }

        if (Regex.IsMatch(eventTitle, @"\bu\s+s\s+womens?\s+open\b", RegexOptions.IgnoreCase))
        {
            return Regex.IsMatch(releaseTitle, @"\bu\s+s\s+womens?\s+open\b", RegexOptions.IgnoreCase);
        }

        if (Regex.IsMatch(eventTitle, @"\bamundi\b.*\bevian\b", RegexOptions.IgnoreCase))
        {
            return Regex.IsMatch(releaseTitle, @"\b(?:amundi\b.*)?\bevian\s+championship\b", RegexOptions.IgnoreCase);
        }

        if (Regex.IsMatch(eventTitle, @"\bthe\s+open\s+championship\b", RegexOptions.IgnoreCase))
        {
            return Regex.IsMatch(releaseTitle, @"\bthe\s+open(?:\s+championship)?\b", RegexOptions.IgnoreCase);
        }

        if (Regex.IsMatch(eventTitle, @"\bpga\s+championship\b", RegexOptions.IgnoreCase))
        {
            return GolfPgaDivision(eventTitle) == GolfPgaDivision(releaseTitle) &&
                Regex.IsMatch(releaseTitle, @"\b(?:us\s*)?pga\s+championship\b", RegexOptions.IgnoreCase);
        }

        return false;
    }

    private static int GolfPgaDivision(string title)
    {
        if (WomensCategoryPattern.IsMatch(title) ||
            Regex.IsMatch(title, @"\b(?:kpmg|lpga)\b", RegexOptions.IgnoreCase))
        {
            return 1;
        }

        return Regex.IsMatch(title,
            @"\b(?:senior|seniors|pga\s+tour\s+champions)\b",
            RegexOptions.IgnoreCase) ? 2 : 0;
    }

    private static bool HasKnownGolfTournamentIdentity(string eventTitle) =>
        Regex.IsMatch(eventTitle,
            @"\b(?:masters\s+tournament|kpmg|u\s+s\s+womens?\s+open|amundi|the\s+open\s+championship|pga\s+championship)\b",
            RegexOptions.IgnoreCase);

    /// <summary>
    /// Extract day number from a title (e.g., "Day 1", "Day Two", "Day.2").
    /// Used to reject "Day 2" releases when searching for "Day 1" events.
    /// NormalizeTitle already converts word numbers to digits.
    /// </summary>
    private static int? ExtractDayNumber(string normalizedTitle)
    {
        var match = _dayNumberRegex.Match(normalizedTitle);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var dayNum))
        {
            return dayNum;
        }
        return null;
    }
}

/// <summary>
/// Result of validating a release against an event
/// </summary>
public class ReleaseMatchResult
{
    public string ReleaseName { get; set; } = "";
    public string EventTitle { get; set; } = "";
    public int Confidence { get; set; } = 0; // Start at zero - must earn confidence through positive matches
    public bool IsMatch { get; set; }
    public bool IsHardRejection { get; set; }
    public List<string> MatchReasons { get; set; } = new();
    public List<string> Rejections { get; set; } = new();
}

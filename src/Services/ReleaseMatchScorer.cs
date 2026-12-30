using System.Text.RegularExpressions;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;

namespace Sportarr.Api.Services;

/// <summary>
/// Service for calculating match scores between releases and events.
/// Used by both ReleaseCacheService (cached releases) and IndexerSearchService (live searches).
///
/// Scoring is used for RANKING results, not rejecting them. Only clear mismatches
/// (wrong year, wrong teams, wrong session type) cause rejection.
///
/// Scoring system (0-100):
/// - Year match: 15 points (required - 0 if mismatch)
/// - League name match: 10-20 points (dynamic matching against event's league)
/// - Sport prefix match: 15 points (bonus for known sports, not required)
/// - Round number match: +25 points (motorsport)
/// - Location match: 0-25 points (motorsport)
/// - Team match: 0-40 points (team sports)
/// - Date match: 0-20 points (team sports)
/// - Fighting event match: 0-40 points (UFC/boxing)
/// </summary>
public class ReleaseMatchScorer
{
    // Minimum match score threshold for a release to be considered a match
    // Lower threshold allows more results through - scoring is for ranking, not rejection
    public const int MinimumMatchScore = 15;

    // Minimum match score for auto-grab (higher threshold for automatic downloads)
    public const int AutoGrabMatchScore = 50;

    /// <summary>
    /// Location hierarchy mapping parent locations (countries) to their child locations (cities/circuits).
    /// Used to prevent false positives when releases contain both country and city/circuit names.
    /// Example: "Formula.1.2024.USA.Las.Vegas.Grand.Prix" should match "Las Vegas Grand Prix"
    /// because Las Vegas is within USA - they're not conflicting locations.
    /// </summary>
    private static readonly Dictionary<string, HashSet<string>> LocationHierarchy = new(StringComparer.OrdinalIgnoreCase)
    {
        // USA circuits (F1, IndyCar, NASCAR, MotoGP)
        { "USA", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Las Vegas", "Vegas", "Miami", "Miami Gardens", "Austin", "COTA", "Circuit of the Americas",
              "Indianapolis", "Indy", "Daytona", "Laguna Seca", "Road America", "Watkins Glen", "Road Atlanta", "Portland" } },
        { "United States", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Las Vegas", "Vegas", "Miami", "Miami Gardens", "Austin", "COTA", "Circuit of the Americas",
              "Indianapolis", "Indy", "Daytona", "Laguna Seca", "Road America", "Watkins Glen", "Road Atlanta", "Portland" } },

        // Italy circuits (F1, MotoGP)
        { "Italy", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Emilia Romagna", "Monza", "Imola", "Mugello", "Misano", "San Marino" } },
        { "Italian", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Emilia Romagna", "Monza", "Imola", "Mugello", "Misano", "San Marino" } },

        // Britain/UK circuits (F1, MotoGP, WEC)
        { "Britain", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Silverstone", "Brands Hatch", "Donington", "London", "ExCeL" } },
        { "British", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Silverstone", "Brands Hatch", "Donington", "London", "ExCeL" } },
        { "UK", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Silverstone", "Brands Hatch", "Donington", "London", "ExCeL" } },
        { "Great Britain", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Silverstone", "Brands Hatch", "Donington", "London", "ExCeL" } },
        // The metadata source names this round "United Kingdom" while
        // releases say "Great Britain", so the event's own location has to
        // be a key too, the same way USA and United States both are above.
        { "United Kingdom", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Silverstone", "Brands Hatch", "Donington", "London", "ExCeL" } },

        // Spain circuits (F1, MotoGP)
        { "Spain", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Barcelona", "Catalunya", "Jerez", "Valencia", "Aragon", "Motorland" } },
        { "Spanish", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Barcelona", "Catalunya", "Jerez", "Valencia", "Aragon", "Motorland" } },

        // Japan circuits (F1, MotoGP, WEC)
        { "Japan", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Suzuka", "Motegi", "Twin Ring", "Fuji", "Tokyo" } },
        { "Japanese", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Suzuka", "Motegi", "Twin Ring", "Fuji", "Tokyo" } },

        // Australia circuits (F1, MotoGP)
        { "Australia", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Melbourne", "Albert Park", "Phillip Island" } },
        { "Australian", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Melbourne", "Albert Park", "Phillip Island" } },

        // China circuits (F1)
        { "China", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Shanghai", "Sanya", "Haitang Bay" } },
        { "Chinese", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Shanghai", "Sanya", "Haitang Bay" } },

        // Brazil circuits (F1, MotoGP)
        { "Brazil", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Interlagos", "Sao Paulo" } },
        { "Brazilian", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Interlagos", "Sao Paulo" } },

        // Mexico circuits (F1)
        { "Mexico", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Mexico City" } },
        { "Mexican", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Mexico City" } },

        // Belgium circuits (F1, WEC)
        { "Belgium", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Spa", "Spa-Francorchamps" } },
        { "Belgian", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Spa", "Spa-Francorchamps" } },

        // Netherlands circuits (F1)
        { "Netherlands", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Zandvoort" } },
        { "Dutch", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Zandvoort" } },

        // Hungary circuits (F1)
        { "Hungary", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Budapest", "Hungaroring" } },
        { "Hungarian", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Budapest", "Hungaroring" } },

        // Austria circuits (F1, MotoGP)
        { "Austria", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Spielberg", "Red Bull Ring" } },
        { "Austrian", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Spielberg", "Red Bull Ring" } },

        // Canada circuits (F1)
        { "Canada", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Montreal" } },
        { "Canadian", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Montreal" } },

        // Singapore circuits (F1)
        { "Singapore", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Marina Bay" } },

        // Qatar circuits (F1, MotoGP)
        { "Qatar", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Lusail" } },
        { "Qatari", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Lusail" } },

        // Bahrain circuits (F1)
        { "Bahrain", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Sakhir" } },
        { "Bahraini", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Sakhir" } },

        // Saudi Arabia circuits (F1)
        { "Saudi Arabia", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Jeddah", "Diriyah" } },
        { "Saudi", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Jeddah", "Diriyah" } },

        // UAE circuits (F1)
        { "UAE", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Abu Dhabi", "Yas Marina" } },
        { "United Arab Emirates", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Abu Dhabi", "Yas Marina" } },

        // Azerbaijan circuits (F1)
        { "Azerbaijan", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Baku" } },
        { "Azerbaijani", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Baku" } },

        // Monaco (city-state, no parent but include alias)
        { "Monaco", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Monte Carlo" } },
        { "Monegasque", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Monte Carlo" } },

        // Portugal circuits (MotoGP)
        { "Portugal", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Portimao", "Algarve" } },
        { "Portuguese", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Portimao", "Algarve" } },

        // France circuits (MotoGP, WEC)
        { "France", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Le Mans", "Paul Ricard" } },
        { "French", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Le Mans", "Paul Ricard" } },

        // Germany circuits (MotoGP)
        { "Germany", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Sachsenring", "Hockenheim", "Nurburgring", "Berlin" } },
        { "German", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Sachsenring", "Hockenheim", "Nurburgring", "Berlin" } },

        // Argentina circuits (MotoGP)
        { "Argentina", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Termas de Rio Hondo" } },

        // Malaysia circuits (MotoGP)
        { "Malaysia", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Sepang" } },
        { "Malaysian", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Sepang" } },

        // Thailand circuits (MotoGP)
        { "Thailand", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Buriram", "Chang" } },
        { "Thai", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Buriram", "Chang" } },

        // Indonesia circuits (MotoGP)
        { "Indonesia", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Mandalika", "Lombok", "Jakarta" } },
        { "Indonesian", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Mandalika", "Lombok", "Jakarta" } },

        // India circuits (MotoGP)
        { "India", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Buddh" } },
        { "Indian", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Buddh" } },

        // Kazakhstan circuits (MotoGP)
        { "Kazakhstan", new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Sokol" } },
    };

    // Distinct CIRCUITS in countries that host more than one race in a season, so
    // the country-level location check can't tell them apart (F1: USA has Miami,
    // Austin and Las Vegas; Spain has Barcelona and Madrid; Italy has Monza and
    // Imola - plus MotoGP's extra Spanish/Italian rounds). Each inner array is one
    // circuit and lists only its STABLE city/circuit aliases. Deliberately NO
    // country demonyms ("Spanish", "Italian", "United States") and NO bare country
    // names: a demonym like "Spanish GP" maps to a DIFFERENT circuit over time
    // (Barcelona pre-2026, Madrid from 2026), so hardcoding it would break older
    // seasons. Instead the event's actual circuit comes from its own Venue/Location
    // (see GetLocationMatchScore), which is era-correct by definition; these groups
    // only collapse alias spellings (Austin == COTA, Barcelona == Catalunya) so a
    // release's city and the event's venue line up. Word-boundary matched.
    private static readonly string[][] MotorsportRaceGroups = new[]
    {
        // United States
        new[] { "miami", "miami gardens" },
        new[] { "austin", "cota", "circuit of the americas" },
        new[] { "las vegas", "vegas" },
        // Spain
        new[] { "barcelona", "catalunya", "montmelo" },
        new[] { "madrid", "madring" },
        new[] { "jerez" },
        new[] { "valencia", "ricardo tormo" },
        new[] { "aragon", "motorland" },
        // Italy
        new[] { "monza" },
        new[] { "imola" },
        new[] { "mugello" },
        new[] { "misano" },
    };

    // Compiled hot-path regexes. Every CalculateMatchScoreInternal call walks at
    // least four or five of these per release, and a search may evaluate thousands
    // of releases. Pre-compiling once avoids re-parsing the same patterns on every
    // scoring pass.
    private static readonly Regex _titleRoundRegex = new(@"(?:Round|(?<!\p{L})(?:MW|GW|R|W)|Week)\.?\s*(\d{1,2})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _yearRegex = new(@"\b((?:19[3-9]\d|20\d\d))\b", RegexOptions.Compiled);
    private static readonly Regex _motoGpSeasonYearRegex = new(
        @"(?<![A-Za-z0-9])S(20\d{2})E\d+\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex _parseRoundRegex = new(@"(?:Round|Runde|Этап|(?<!\p{L})(?:MW|GW|R|W)|Week)[\.\s]*(\d{1,2})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _gameNumberRegex = new(@"\bGame[\.\s_-]*(\d{1,2})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _isoDateRegex = new(@"(?<!\d)((?:19[3-9]\d|20\d\d))[._/\-\s](0?[1-9]|1[0-2])[._/\-\s](0?[1-9]|[12]\d|3[01])(?!\d)", RegexOptions.Compiled);
    private static readonly Regex _euroDateRegex = new(@"(?<!\d)(\d{1,2})[._/\-\s](\d{1,2})[._/\-\s]((?:19[3-9]\d|20\d\d))(?!\d)", RegexOptions.Compiled);
    private static readonly Regex _shortEuroDateRegex = new(@"(?<!\d)(\d{2})[._/\-\s](\d{2})[._/\-\s](\d{2})(?![\p{L}\p{M}\p{N}]|:\d{2})", RegexOptions.Compiled);
    private static readonly Regex _compactIsoDateRegex = new(@"(?<!\d)((?:19[3-9]\d|20\d\d))(\d{2})(\d{2})(?!\d)", RegexOptions.Compiled);

    // DetectSportPrefix patterns - hit per release in the parse pass.
    private static readonly Regex _formula3WordRegex = new(@"\b(?:FORMULA|FORMEL)[\.\-\s]*3\b", RegexOptions.Compiled);
    private static readonly Regex _formula3ShortRegex = new(@"\bF3\b", RegexOptions.Compiled);
    private static readonly Regex _formula2WordRegex = new(@"\b(?:FORMULA|FORMEL)[\.\-\s]*2\b", RegexOptions.Compiled);
    private static readonly Regex _formula2ShortRegex = new(@"\bF2\b", RegexOptions.Compiled);
    private static readonly Regex _formula1ShortRegex = new(@"\bF1\b", RegexOptions.Compiled);
    // German release names: "Formel.1", "Formel.E".
    private static readonly Regex _formel1Regex = new(@"\bFORMEL[\.\-\s]*1\b", RegexOptions.Compiled);
    private static readonly Regex _formelWordRegex = new(@"\bformel\b", RegexOptions.Compiled);
    private static readonly Regex _formelERegex = new(@"\bFORMEL[\.\-\s]*E\b", RegexOptions.Compiled);
    private static readonly Regex _moto3Regex = new(@"\bMOTO[\.\-\s]*3\b", RegexOptions.Compiled);
    private static readonly Regex _moto2Regex = new(@"\bMOTO[\.\-\s]*2\b", RegexOptions.Compiled);

    // Motorsport session-type detection - per-event hot path inside GetSessionTypeMatchScore.
    private static readonly Regex _f1ShowRegex = new(@"\b(?:the[\s\-_.]*)?f1[\s\-_.]+show\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _preRaceRegex = new(@"\b(pre[\s\-_.]*race|build[\s\-_.]*up|grid[\s\-_.]*walk)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _postRaceRegex = new(@"\b(post[\s\-_.]*race|race[\s\-_.]*analysis|podium)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _practiceRegex = new(@"\b(fp[123]|free\s*practice|practice\s*[123]?)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _sprintQualifyingRegex = new(@"\b(sprint\s*(qualifying|qualifyers?|qualifiers?|shootout|quali)|sq\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _sprintRegex = new(@"\bsprint\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _qualifyingExcludeSprintRegex = new(@"\b(qualifying|qualifyers?|qualifiers?|shootout|quali)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _qualifyingRegex = new(@"(?<!sprint\s*)\b(qualifying|qualifyers?|qualifiers?|quali\b|q[123]\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _eventRaceRegex = new(@"\bRace\s*(\d{1,3})\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _releaseRaceRegex = new(@"\bRace\s*(\d{1,3})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _raceRegex = new(@"\b(race|main\s*race|full\s*event)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _anySessionIndicatorRegex = new(
        @"\b(fp[123]|free\s*practice|practice|qualifying|qualifyers?|qualifiers?|quali|q[123]|sprint|shootout|full\s*event|pre[\s\-_.]*race|post[\s\-_.]*race|build[\s\-_.]*up|grid[\s\-_.]*walk|podium|race[\s\-_.]*analysis)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _rallyStageRegex = new(
        @"\b(?:ss|stage)\s*(\d{1,3})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex _dayMonthRegex = new(
        @"(?<![\p{L}\p{M}\p{N}])(?<day>0?[1-9]|[12]\d|3[01])[\s._/-]+(?<month>0?[1-9]|1[0-2])(?![\p{L}\p{M}\p{N}])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex _audioChannelPrefixRegex = new(
        @"(?:^|[\s._-])(?:AAC|AC3|E[\s._-]*AC[\s._-]*3|DDP?|TRUEHD|ATMOS|DTS(?:[\s._-]+HD)?(?:[\s._-]+MA)?|FLAC|MP3|OPUS)[\s._-]*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex _mastersTournamentRegex = new(
        @"\bmasters\s+tournament\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex _augustaMastersReleaseRegex = new(
        @"\b(?:the\s+)?augusta\s+masters\b|\bthe\s+masters\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Fighting-event identity regexes - hit per release for UFC/Bellator/PFL events.
    // Season 10 events are titled "... season 10 Week 1" and its releases are
    // named "UFC Tuesday Night Contender Series S10W01", so both sides accept
    // "week"/W beside "episode"/E.
    private static readonly Regex _dwcsEventRegex = new(@"(?:dana\s*white|dwcs|contender\s*series).*?(?:s(\d+)\s*[ew](\d+)|season\s*(\d+).*?(?:episode|week|ep)\s*(\d+))", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _dwcsReleaseRegex = new(@"(?:dana\s*white|dwcs|contender\s*series).*?s(\d+)\s*[ew](\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Whether a Contender Series release names the event's season and week.
    /// Null when either title is not a Contender Series title. Both titles
    /// must have their separators replaced by spaces.
    /// </summary>
    internal static bool? ContenderSeriesWeekMatches(string normalizedRelease, string normalizedEvent)
    {
        var eventMatch = _dwcsEventRegex.Match(normalizedEvent);
        var releaseMatch = _dwcsReleaseRegex.Match(normalizedRelease);
        if (!eventMatch.Success || !releaseMatch.Success ||
            !int.TryParse(eventMatch.Groups[1].Success ? eventMatch.Groups[1].Value : eventMatch.Groups[3].Value, out var eventSeason) ||
            !int.TryParse(eventMatch.Groups[2].Success ? eventMatch.Groups[2].Value : eventMatch.Groups[4].Value, out var eventWeek) ||
            !int.TryParse(releaseMatch.Groups[1].Value, out var releaseSeason) ||
            !int.TryParse(releaseMatch.Groups[2].Value, out var releaseWeek))
            return null;

        return releaseSeason == eventSeason && releaseWeek == eventWeek;
    }
    // Event number after the org keyword. The number can sit a few words after the
    // org ("UFC Freedom 250", "UFC on ESPN 50"), so allow a short run of non-digits
    // in between. Capped at 1-3 digits with a trailing boundary so it never latches
    // onto a 4-digit year ("UFC 2026") or a resolution tag ("1080p", "4K").
    private static readonly Regex _fightingNumberRegex = new(@"\b(?:ufc|bellator|pfl)\b[^\d]{0,25}?(\d{1,3})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // ONE card numbers need the number to sit directly after the promotion
    // name, with only its own show words between ("ONE 172", "ONE Fight
    // Night 46", "ONE Championship Friday Fights 95"). The loose gap the
    // other promotions allow would let any title beginning with the word
    // "one" donate an unrelated number ("One Piece Episode 46").
    private static readonly Regex _oneCardNumberRegex = new(
        @"\bone(?:[\s._:-]+(?:championship|fc))?(?:[\s._:-]+(?:fight[\s._:-]*night|friday[\s._:-]*fights|on[\s._:-]+prime[\s._:-]*video))?[\s._:-]+(\d{1,3})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // ONE Championship needs its own name test. "One" is a plain English word
    // that many real leagues carry (One Day International Series, Japan Rugby
    // League One, USL League One, several English Division One tiers), so the
    // word alone never identifies the fighting promotion. A league is ONE when
    // it is named exactly "ONE" or pairs the word with the promotion's own
    // suffix; a release qualifies only with that suffix or "Fight Night".
    private static readonly Regex _oneLeagueRegex = new(@"^\s*one\s*(?:championship|fc)?\s*$|\bone\s+(?:championship|fc)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _oneReleaseRegex = new(
        @"\bone[\s._-]+(?:championship|fc)\b|\bone[\s._-]+(?:fight[\s._-]*night|friday[\s._-]*fights|samurai)[\s._-]+\d{1,3}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _fightNightRegex = new(@"fight\s*night", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex _vsFightersRegex = new(@"[:\s]([a-z]+)\s*(?:vs|v)\s*([a-z]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Round-number extraction (e.g. "Round 19" -> 19) - hit per event evaluated.
    private static readonly Regex _digitsRegex = new(@"(\d+)", RegexOptions.Compiled);

    // NormalizeTitle is the hottest call site - invoked once per release and several
    // times per evaluated event. Pre-compile both replacements.
    private static readonly Regex _normalizeSeparatorsRegex = new(@"[\.\-_]", RegexOptions.Compiled);
    private static readonly Regex _normalizeWhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    // Bounded cache for the dynamic `\b{Regex.Escape(name)}\b` patterns built inside
    // CheckTeamAbbreviation. Many releases share the same team variations, so caching
    // amortizes the per-variation Regex compile across the search.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> _wordBoundaryCache =
        new(StringComparer.OrdinalIgnoreCase);
    private const int WordBoundaryCacheMax = 4096;

    private static Regex GetWordBoundaryRegex(string token)
    {
        if (_wordBoundaryCache.TryGetValue(token, out var cached))
            return cached;
        var fresh = new Regex($@"\b{Regex.Escape(token)}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        if (_wordBoundaryCache.Count < WordBoundaryCacheMax)
            _wordBoundaryCache.TryAdd(token, fresh);
        return fresh;
    }

    /// <summary>
    /// Whole-word containment check for motorsport location / alias detection.
    /// Plain String.Contains let short circuit aliases match INSIDE unrelated
    /// words: Belgium's "Spa" inside "Spain"/"Spanish", and Britain's "UK" inside
    /// "Suzuka". That false-flagged the correct race as a different location and
    /// hard-rejected it (score 0). The token is normalized the same way as the
    /// haystack so multi-word aliases ("Red Bull Ring") still line up.
    /// </summary>
    private bool ContainsLocationWord(string normalizedHaystack, string token)
    {
        var normalizedToken = NormalizeTitle(token);
        if (string.IsNullOrEmpty(normalizedToken)) return false;
        return GetWordBoundaryRegex(normalizedToken).IsMatch(normalizedHaystack);
    }

    // A language tag such as "GERMAN" in "Rennen.GERMAN.1080p" is not a
    // place, so it does not count (issue #443). Only release titles carry
    // language tags. An event title such as "French Round" names a place.
    private bool ContainsReleaseLocationWord(string normalizedRelease, string token)
    {
        var normalizedToken = NormalizeTitle(token);
        if (string.IsNullOrEmpty(normalizedToken)) return false;

        // "Italia" in "Sky Sport Italia" names a broadcaster. Such a name
        // counts only after a race name, as in "GP Italia".
        if (ReleaseMatchingService.BroadcasterPlaceNames.Contains(normalizedToken))
            return ReleaseMatchingService.FindBroadcasterPlace(normalizedRelease, normalizedToken) != null;

        foreach (System.Text.RegularExpressions.Match match in GetWordBoundaryRegex(normalizedToken).Matches(normalizedRelease))
        {
            if (!LanguageDetector.IsLanguageTag(normalizedRelease, match.Index, match.Length))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Identify which same-country distinct-race groups a title belongs to (see
    /// MotorsportRaceGroups). Returns the set of matching group indices; empty
    /// when the title names no multi-race-country circuit (the common case).
    /// </summary>
    private HashSet<int> GetMotorsportRaceGroups(string normalizedText)
    {
        var groups = new HashSet<int>();
        for (int i = 0; i < MotorsportRaceGroups.Length; i++)
        {
            foreach (var token in MotorsportRaceGroups[i])
            {
                if (ContainsLocationWord(normalizedText, token))
                {
                    groups.Add(i);
                    break;
                }
            }
        }
        return groups;
    }

    /// <summary>
    /// Calculate match score for a release against an event.
    /// Returns 0-100, higher is better.
    /// </summary>
    public int CalculateMatchScore(
        string releaseTitle,
        Event evt,
        IReadOnlyCollection<League>? knownLeagues = null,
        string? requestedPart = null,
        bool enableMultiPartEpisodes = true,
        IReadOnlyList<int>? roundRaceNumbers = null,
        NascarVenueMatchContext? venueContext = null,
        string? sportarrEventId = null)
    {
        var parsed = ParseReleaseTitle(releaseTitle);
        return CalculateMatchScoreInternal(
            releaseTitle, parsed, evt, knownLeagues, requestedPart, enableMultiPartEpisodes,
            roundRaceNumbers, venueContext, sportarrEventId);
    }

    /// <summary>
    /// Calculate match score with pre-parsed release metadata (for cached releases).
    /// </summary>
    public int CalculateMatchScore(string releaseTitle, int? year, int? month, int? day,
        int? roundNumber, string? sportPrefix, Event evt,
        IReadOnlyCollection<League>? knownLeagues = null,
        IReadOnlyList<int>? roundRaceNumbers = null,
        NascarVenueMatchContext? venueContext = null,
        string? sportarrEventId = null)
    {
        var parsed = new ParsedRelease
        {
            Year = year,
            Month = month,
            Day = day,
            RoundNumber = roundNumber,
            SportPrefix = sportPrefix
        };
        return CalculateMatchScoreInternal(
            releaseTitle, parsed, evt, knownLeagues, roundRaceNumbers: roundRaceNumbers,
            venueContext: venueContext, sportarrEventId: sportarrEventId);
    }

    private int CalculateMatchScoreInternal(
        string releaseTitle,
        ParsedRelease parsed,
        Event evt,
        IReadOnlyCollection<League>? knownLeagues,
        string? requestedPart = null,
        bool enableMultiPartEpisodes = true,
        IReadOnlyList<int>? roundRaceNumbers = null,
        NascarVenueMatchContext? venueContext = null,
        string? sportarrEventId = null)
    {
        var releaseEventId = SportarrIdToken.ExtractEventId(releaseTitle) ?? sportarrEventId;
        if (!string.IsNullOrEmpty(releaseEventId) &&
            evt.ExternalId?.StartsWith("ev-", StringComparison.OrdinalIgnoreCase) == true)
            return string.Equals(releaseEventId, evt.ExternalId, StringComparison.OrdinalIgnoreCase) ? 100 : 0;

        var score = 0;
        var eventSportPrefix = GetSportPrefix(evt);
        var isCombatEvent = EventPartDetector.IsFightingSport(evt.Sport ?? string.Empty);
        // Use the broadcast-local year so end-of-year shows (AEW Dec 31 8pm
        // Eastern = Jan 1 UTC) match releases titled with the broadcast year.
        var eventYear = (evt.BroadcastDate ?? evt.EventDate.Date).Year;
        int? releaseYear = parsed.Year;
        if (eventSportPrefix == "MotoGP" && !releaseYear.HasValue)
        {
            var seasonToken = _motoGpSeasonYearRegex.Match(releaseTitle);
            if (seasonToken.Success)
                releaseYear = int.Parse(seasonToken.Groups[1].Value);
        }
        var ehfSeasonStartMatches = parsed.Year.HasValue && parsed.Year != eventYear &&
            LeagueReleaseNamePolicy.HasMatchingEHFSeasonStartIdentity(releaseTitle, evt, parsed.Year.Value);

        // === REQUIRED CRITERIA (score 0 if these don't match) ===

        // Year must match - this is required
        if (releaseYear.HasValue && releaseYear != eventYear &&
            !CricketRugbyReleaseNamePolicy.HasSplitSeasonYearMatch(releaseTitle, evt) &&
            !ehfSeasonStartMatches)
            return 0;

        var motoGpIdentity = MotoGpGrandPrixIdentity.Evaluate(
            releaseTitle, evt, parsed.RoundNumber, BuildParsedDate(parsed, eventYear));
        if (motoGpIdentity is MotoGpGrandPrixMatch.Conflict or MotoGpGrandPrixMatch.Insufficient)
            return 0;

        // Cross-sport detection - reject releases from completely different sports
        // e.g., Olympic Snowboard Qualifying should NOT match F1 Qualifying
        if (ContainsDifferentSport(releaseTitle, evt))
            return 0;

        if (CricketRugbyReleaseNamePolicy.HasIdentityConflict(releaseTitle, evt))
            return 0;
        if (LeagueReleaseNamePolicy.HasIdentityConflict(releaseTitle, evt))
            return 0;
        if (SearchNormalizationService.HasCyclingCategoryConflict(
                releaseTitle, evt.Title ?? string.Empty, evt.League?.Name, evt.Sport))
            return 0;
        if (SearchNormalizationService.HasParticipantCategoryConflict(releaseTitle, evt))
            return 0;
        var supercarsRoundRaceIdentity = LeagueReleaseNamePolicy.EvaluateSupercarsRoundRaceIdentity(
            releaseTitle, evt, roundRaceNumbers);
        if (supercarsRoundRaceIdentity == false)
            return 0;
        if (LeagueReleaseNamePolicy.HasUnresolvedSupercarsRaceIdentity(releaseTitle, evt))
        {
            if (supercarsRoundRaceIdentity != true) return 0;
        }

        var normalizedReleaseTitle = NormalizeTitle(releaseTitle);
        var normalizedEventTitle = NormalizeTitle(evt.Title ?? "");

        // A release can name the teams by short codes ("MI vs CSK"). A code
        // counts only with a date or a match number of this event. It gives
        // the team checks the same weight as a known abbreviation, never the
        // weight of a full name. A code of another team of the league in the
        // matchup is a different game.
        var codeReleaseDate = BuildParsedDate(parsed, eventYear) ??
            SportsFileNameParser.ParseMonthFirstWrittenDate(releaseTitle) ??
            ExtractDayMonthDate(releaseTitle, eventYear, ignoreAmbiguousHyphenatedPair: true);
        var teamCodes = TeamCodeEvidence.Evaluate(
            releaseTitle, evt, eventSportPrefix, parsed.SportPrefix,
            TeamCodeEvidence.IsTiedToEvent(releaseTitle, evt, codeReleaseDate),
            teamName => CheckTeamMatch(normalizedReleaseTitle, teamName).hasMatch);
        if (teamCodes.Vetoed)
            return 0;

        if (CricketRugbyReleaseNamePolicy.HasStrongEventIdentity(teamCodes.ExpandedTitle ?? releaseTitle, evt))
            score += 20;
        var hasLeagueReleaseIdentity = LeagueReleaseNamePolicy.HasStrongEventIdentity(releaseTitle, evt);
        if (hasLeagueReleaseIdentity)
            score += 20;
        if (hasLeagueReleaseIdentity &&
            (evt.League?.Name.Contains("World Snooker", StringComparison.OrdinalIgnoreCase) == true ||
             evt.League?.Name.Equals("Formula E", StringComparison.OrdinalIgnoreCase) == true ||
             LeagueReleaseNamePolicy.UsesCompleteCatalogIdentity(evt)))
            return AutoGrabMatchScore + 20;
        var tennisIdentity = string.Equals(evt.Sport, "Tennis", StringComparison.OrdinalIgnoreCase)
            ? SearchNormalizationService.EvaluateTennisIdentity(releaseTitle, evt.Title ?? string.Empty)
            : TennisIdentityMatch.Unknown;
        if (tennisIdentity is TennisIdentityMatch.ParticipantMismatch or TennisIdentityMatch.TournamentMismatch)
            return 0;

        var isNascarCup = eventSportPrefix == "NASCAR" &&
            evt.League?.Name.Contains("NASCAR Cup", StringComparison.OrdinalIgnoreCase) == true;
        var nascarNamedIdentity = isNascarCup && normalizedReleaseTitle.Contains(
            normalizedEventTitle, StringComparison.OrdinalIgnoreCase);
        var nascarReleaseRound = isNascarCup
            ? parsed.RoundNumber ?? ExtractReleaseRoundNumber(normalizedReleaseTitle)
            : null;
        var nascarRoundIdentity = isNascarCup &&
            nascarReleaseRound.HasValue &&
            int.TryParse(evt.Round, out var parsedNascarEventRound) &&
            nascarReleaseRound == parsedNascarEventRound;
        var nascarReleaseDate = isNascarCup
            ? BuildParsedDate(parsed, eventYear) ?? ExtractDayMonthDate(releaseTitle, eventYear)
            : null;
        var nascarVenueIdentity = isNascarCup &&
            SearchNormalizationService.HasExactDateAndLocationMatch(
                releaseTitle,
                evt.Venue,
                evt.Location,
                nascarReleaseDate,
                (evt.BroadcastDate ?? evt.EventDate).Date);

        if (SearchNormalizationService.HasConflictingNascarSeries(
                releaseTitle, evt.Title ?? string.Empty, evt.League?.Name))
        {
            return 0;
        }

        if (isNascarCup &&
            SearchNormalizationService.HasConflictingNascarSession(releaseTitle, evt.Title ?? string.Empty))
        {
            return 0;
        }

        if (isNascarCup && SearchNormalizationService.HasConflictingNascarRaceDistance(
                releaseTitle, evt.Title ?? string.Empty))
        {
            return 0;
        }

        if (isNascarCup && !nascarNamedIdentity && !nascarRoundIdentity && !nascarVenueIdentity)
        {
            return 0;
        }

        if (eventSportPrefix == "WRC")
        {
            var eventStage = ExtractRallyStageNumber(normalizedEventTitle);
            var releaseStage = ExtractRallyStageNumber(normalizedReleaseTitle);
            if (eventStage.HasValue && releaseStage != eventStage)
                return 0;
            if (!eventStage.HasValue && releaseStage.HasValue)
                return 0;
            if (eventStage.HasValue &&
                !SearchNormalizationService.HasRallyIdentityMatch(releaseTitle, evt.Title ?? string.Empty))
                return 0;
        }

        // A named team league is definitive even when team metadata is incomplete.
        // Do not let a shared city or nickname bridge different competitions.
        if (IsTeamSport(eventSportPrefix) && IsTeamSport(parsed.SportPrefix) &&
            HasExplicitTeamLeagueToken(releaseTitle, parsed.SportPrefix!) &&
            !string.Equals(eventSportPrefix, parsed.SportPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        // === SCORING CRITERIA ===

        // Base score for matching year (if year info exists)
        if (releaseYear.HasValue && (releaseYear == eventYear ||
            CricketRugbyReleaseNamePolicy.HasSplitSeasonYearMatch(releaseTitle, evt) ||
            ehfSeasonStartMatches))
            score += 15;

        // Dynamic league name matching - works with ANY sport (AMA Motocross, WRC, Tennis, etc.)
        // Matches release against event's actual league name from the database
        if (evt.League != null && !string.IsNullOrEmpty(evt.League.Name))
        {
            var leagueWords = evt.League.Name
                .Split(new[] { ' ', '-', '_' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(w => w.Length > 2 && !IsCommonWord(w))
                .ToList();

            if (leagueWords.Count > 0)
            {
                // German releases write "Formel" for "Formula" (issue #443).
                var normalizedRelease = _formelWordRegex.Replace(NormalizeTitle(releaseTitle), "formula");
                var matchedWords = leagueWords.Count(w =>
                    normalizedRelease.Contains(w.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase));

                var matchRatio = (double)matchedWords / leagueWords.Count;

                if (matchRatio >= 0.5) // At least half the league name words match
                    score += 20; // Strong league match bonus
                else if (matchedWords > 0)
                    score += 10; // Partial league match bonus
            }
        }

        // Event title matching - critical for sports where the release title mirrors the
        // event title rather than team/league/round metadata (e.g. golf "The Masters Round 1",
        // tennis "Wimbledon Final", snooker "World Championship Final").
        // This is the primary identity signal for individual/tournament-format sports that
        // do not have team or motorsport-style matchers below.
        score += GetEventTitleMatchScore(releaseTitle, evt.Title);
        if (tennisIdentity == TennisIdentityMatch.Match)
            score += 20;
        if (string.Equals(evt.Sport, "Golf", StringComparison.OrdinalIgnoreCase) &&
            _mastersTournamentRegex.IsMatch(normalizedEventTitle) &&
            _augustaMastersReleaseRegex.IsMatch(normalizedReleaseTitle))
        {
            score += 15;
        }

        // Sport prefix match for motorsport - HARD REJECT if different motorsport series detected
        // This prevents Formula E releases from matching Formula 1 events (both have similar structure)
        // For non-motorsport, sport prefix is a bonus only
        if (IsMotorsport(eventSportPrefix) && !string.IsNullOrEmpty(parsed.SportPrefix) && IsMotorsport(parsed.SportPrefix))
        {
            if (!parsed.SportPrefix.Equals(eventSportPrefix, StringComparison.OrdinalIgnoreCase))
            {
                // Different motorsport series (e.g., FormulaE vs Formula1) - wrong race/series
                return 0;
            }
            // Same motorsport series - give bonus points
            score += 15;
        }
        else if (!string.IsNullOrEmpty(parsed.SportPrefix) && !string.IsNullOrEmpty(eventSportPrefix) &&
            parsed.SportPrefix.Equals(eventSportPrefix, StringComparison.OrdinalIgnoreCase))
        {
            // Non-motorsport: Same sport prefix bonus
            score += 15;
        }

        // Round number match.
        const int MaxRealisticRoundNumber = 50;
        // Fighting events ignore the Round FIELD here. It counts the
        // league's chronological card position (a DWCS "season 10 Week 1"
        // event syncs under UFC with Round 31), which never appears in a
        // release name - a W01 token would hard-reject its own event
        // before the fighting matcher below could identify it. A week in
        // the event TITLE is real identity and stays comparable, so a
        // wrong-week release still hard-rejects.
        var eventRound = !isCombatEvent && !IsFightingSport(eventSportPrefix) && !string.IsNullOrEmpty(evt.Round)
            ? ExtractRoundNumber(evt.Round)
            : null;
        if (!eventRound.HasValue && !string.IsNullOrEmpty(evt.Title))
        {
            var titleRoundMatch = _titleRoundRegex.Match(evt.Title);
            if (titleRoundMatch.Success && int.TryParse(titleRoundMatch.Groups[1].Value, out var titleRound))
                eventRound = titleRound;
        }
        if (eventRound.HasValue && parsed.RoundNumber.HasValue)
        {
            var eventDate = (evt.BroadcastDate ?? evt.EventDate.Date).Date;
            var parsedDate = BuildParsedDate(parsed, eventDate.Year);
            var hasExactPreseasonDate = eventRound == 500 &&
                SearchNormalizationService.HasExactDatedPreseasonIdentity(releaseTitle, parsedDate, evt);
            var roundsMatch = parsed.RoundNumber == eventRound ||
                (parsed.RoundNumber == 0 && eventRound == 500) ||
                (parsed.RoundNumber == 500 && eventRound == 0) ||
                hasExactPreseasonDate;
            if (roundsMatch)
                score += IsRoundBasedSport(eventSportPrefix) ? 25 : 15;
            else if (nascarNamedIdentity)
                score += 25;
            else if (eventRound == 500 || parsed.RoundNumber == 500 ||
                     eventRound <= MaxRealisticRoundNumber && parsed.RoundNumber <= MaxRealisticRoundNumber)
                return 0; // Real round mismatch (Round 19 != Round 22, Masters R1 != R2)
        }

        // A race number, for a series whose event titles carry one ("... -
        // Race 25"). A round can hold three races that agree on everything
        // else, so without this the three score the same and the wrong one
        // can win. Only a release that counts races the same way is compared:
        // one that names a round counts inside the round instead, and its
        // number means nothing here (see ReleaseMatchingService, which has
        // the round's races and can resolve it).
        var eventRaceNumber = ExtractTitleRaceNumber(evt.Title);
        if (eventRaceNumber.HasValue && !parsed.RoundNumber.HasValue)
        {
            var releaseRace = ExtractTitleRaceNumber(releaseTitle, anywhere: true);
            if (releaseRace.HasValue)
            {
                if (releaseRace.Value == eventRaceNumber.Value)
                    score += 25;
                else
                    return 0; // Race 24 is not Race 25
            }
        }

        // NOTE: ParsedRelease.GameNumber ("Game 6" in
        // "NHL SC 2026 Round 1 Game 6") is intentionally NOT
        // compared against Event.EpisodeNumber here. They use
        // different schemes: release filenames count games
        // within a playoff series (1-7), while Event.EpisodeNumber
        // is Sportarr's chronological position-within-season
        // counter (often 80+ for a mid-season game). A hard
        // compare would falsely reject every series-format
        // release. The data is parsed and retained on
        // ParsedRelease for future use once a real
        // game-within-series field exists on Event - until then,
        // year + date + team matching carry the wrong-game
        // disambiguation.

        // Location matching (for motorsport)
        // CRITICAL: Location matching can return negative scores for wrong locations
        // This prevents "Qatar Grand Prix" from matching "Brazil Grand Prix" releases
        if (IsMotorsport(eventSportPrefix))
        {
            var locationScore = motoGpIdentity switch
            {
                MotoGpGrandPrixMatch.Location => 25,
                MotoGpGrandPrixMatch.RoundOrDate => 0,
                _ => GetLocationMatchScore(releaseTitle, evt, venueContext)
            };
            if (locationScore < 0)
                return 0; // Wrong location - reject immediately
            score += locationScore; // 0-25 points for matching locations

            // Session type matching (for motorsport)
            // CRITICAL: Ensures Race searches don't show Practice/Qualifying results
            // This prevents "Abu Dhabi Grand Prix" (Race) from matching "Abu Dhabi GP FP1"
            var sessionScore = GetSessionTypeMatchScore(
                releaseTitle, evt.Title ?? string.Empty, evt.League?.Name, eventSportPrefix);
            if (sessionScore < 0)
                return 0; // Wrong session type - reject immediately
            score += sessionScore; // 0-15 points for matching session type
        }

        // Team name matching (for team sports)
        // CRITICAL: Team matching can return negative scores for wrong games/non-games
        // These negative scores should cause immediate rejection (return 0)
        if (IsTeamSport(eventSportPrefix))
        {
            var hasExactCatalogPair = eventSportPrefix == "CanadianTeamCompetition" &&
                    LeagueReleaseNamePolicy.HasExactCanadianTeamPair(releaseTitle, evt) ||
                eventSportPrefix == "ChampionsHockeyLeague" &&
                    LeagueReleaseNamePolicy.HasExactChampionsHockeyLeagueTeamPair(releaseTitle, evt);
            var teamScore = hasExactCatalogPair
                    ? 40
                    : GetTeamMatchScore(releaseTitle, evt, knownLeagues, teamCodes);
            if (teamScore < 0)
                return 0; // Wrong game or not a game at all - reject immediately
            score += teamScore; // 0-40 points for matching teams
        }

        // Date matching (for team sports with specific dates)
        // CRITICAL: a definite different date is a wrong-event signal, the same
        // way a wrong team or a wrong fighter is, so it rejects rather than
        // scoring low. Any fixture with both teams known is date-told:
        // the prefix list alone left every league outside it (NRL, AFL,
        // Bundesliga) with no date check at all, while the validation
        // service applies one to every sport.
        if (IsDateBasedSport(eventSportPrefix)
            || (evt.HomeTeamId.HasValue && evt.AwayTeamId.HasValue))
        {
            var dateScore = GetDateMatchScore(releaseTitle, parsed, evt);
            if (dateScore < 0)
                return 0; // A different day between the same teams is a different game
            score += dateScore; // 0-20 points
        }

        var combatIdentity = SearchNormalizationService.EvaluateCombatIdentity(
            releaseTitle,
            evt.Title ?? string.Empty,
            evt.League?.Name,
            evt.Sport,
            requestedPart,
            enableMultiPartEpisodes);
        if (combatIdentity == CombatIdentityMatch.Mismatch && !hasLeagueReleaseIdentity)
            return 0;
        if (isCombatEvent)
        {
            var combatReleaseDate = BuildParsedDate(parsed, eventYear) ??
                                    ExtractDayMonthDate(releaseTitle, eventYear);
            if (combatReleaseDate.HasValue)
            {
                var eventDate = (evt.BroadcastDate ?? evt.EventDate).Date;
                var daysDifference = Math.Abs((combatReleaseDate.Value.Date - eventDate).TotalDays);
                var requiresExactDate = SearchNormalizationService.RequiresExactCombatDate(
                    evt.Title ?? string.Empty, evt.League?.Name, evt.Sport);
                if ((requiresExactDate && daysDifference != 0) ||
                    (daysDifference > 3 &&
                     !SearchNormalizationService.HasDayMonthDateToken(releaseTitle, eventDate)))
                {
                    return 0;
                }
            }
        }

        // Fighting event matching (UFC number, fighters)
        // CRITICAL: Fighting matching can return negative scores for wrong events
        if (isCombatEvent || IsFightingSport(eventSportPrefix))
        {
            var fightScore = GetFightingEventMatchScore(releaseTitle, evt.Title);
            if (fightScore < 0 && combatIdentity != CombatIdentityMatch.Match && !hasLeagueReleaseIdentity)
                return 0; // Wrong event - reject immediately
            if (fightScore > 0)
                score += fightScore; // 0-40 points for matching events
        }

        if (combatIdentity == CombatIdentityMatch.Match)
            score += 25;

        // Ensure score is within bounds (0-100)
        return Math.Clamp(score, 0, 100);
    }

    /// <summary>
    /// Parse a release title to extract structured metadata.
    /// </summary>
    public ParsedRelease ParseReleaseTitle(string title)
    {
        var parsed = new ParsedRelease();

        // Extract year (4 digits, 2020+)
        var yearMatch = _yearRegex.Match(title);
        if (yearMatch.Success)
            parsed.Year = int.Parse(yearMatch.Groups[1].Value);

        // Extract round/week number
        var roundMatch = _parseRoundRegex.Match(title);
        if (roundMatch.Success)
            parsed.RoundNumber = int.Parse(roundMatch.Groups[1].Value);

        // Extract game number for series-format playoff releases
        // ("NHL SC 2026 Round 1 Game 6 ..."). When both this and the
        // event's stored EpisodeNumber are present, mismatch is a
        // reliable wrong-game signal independent of any round-number
        // scheme conflict.
        var gameMatch = _gameNumberRegex.Match(title);
        if (gameMatch.Success && int.TryParse(gameMatch.Groups[1].Value, out var gameNum))
            parsed.GameNumber = gameNum;

        // Extract date. Two formats encountered in the wild:
        //   YYYY.MM.DD / YYYY-MM-DD  - canonical scene order, US-style trackers
        //   DD.MM.YYYY / DD-MM-YYYY  - European trackers (720pier, sports-EU)
        // Prefer YYYY-first when both could match; fall through to DD-first if
        // it didn't. Without DD-first the date is silently dropped on releases
        // like "NHL SC 2026 / Round 1 / Game 6 / 30.04.2026 / ..." and the
        // matcher can't bonus the day, hurting overall score.
        var dateMatch = _isoDateRegex.Match(title);
        if (!dateMatch.Success)
        {
            dateMatch = _compactIsoDateRegex.Match(title);
        }
        if (dateMatch.Success)
        {
            parsed.Year = int.Parse(dateMatch.Groups[1].Value);
            parsed.Month = int.Parse(dateMatch.Groups[2].Value);
            parsed.Day = int.Parse(dateMatch.Groups[3].Value);
        }
        else if (SearchNormalizationService.ParseCoupangMonthFirstDate(title) is DateTime coupangDate)
        {
            parsed.Year = coupangDate.Year;
            parsed.Month = coupangDate.Month;
            parsed.Day = coupangDate.Day;
        }
        else
        {
            // DD.MM.YYYY / DD-MM-YYYY. Day must be 01-31, month 01-12 — if a
            // string happens to look numeric but isn't a valid date the
            // capture will fail validation in GetDateMatchScore (try/catch
            // around new DateTime(...)).
            var euroDateMatch = _euroDateRegex.Match(title);
            var parsedEuroDate = false;
            if (euroDateMatch.Success
                && int.TryParse(euroDateMatch.Groups[1].Value, out var euroDay)
                && int.TryParse(euroDateMatch.Groups[2].Value, out var euroMonth))
            {
                if (euroMonth > 12 && euroDay <= 12)
                {
                    (euroDay, euroMonth) = (euroMonth, euroDay);
                }

                if (euroDay is >= 1 and <= 31 && euroMonth is >= 1 and <= 12)
                {
                    parsed.Year = int.Parse(euroDateMatch.Groups[3].Value);
                    parsed.Month = euroMonth;
                    parsed.Day = euroDay;
                    parsedEuroDate = true;
                }
            }

            if (!parsedEuroDate)
            {
                var shortDateMatch = _shortEuroDateRegex.Match(title);
                if (shortDateMatch.Success
                    && int.TryParse(shortDateMatch.Groups[1].Value, out var shortDay)
                    && int.TryParse(shortDateMatch.Groups[2].Value, out var shortMonth)
                    && shortDay is >= 1 and <= 31
                    && shortMonth is >= 1 and <= 12)
                {
                    var shortYear = int.Parse(shortDateMatch.Groups[3].Value);
                    parsed.Year = shortYear >= 50 ? 1900 + shortYear : 2000 + shortYear;
                    parsed.Month = shortMonth;
                    parsed.Day = shortDay;
                }
            }
        }

        // Detect sport prefix
        parsed.SportPrefix = DetectSportPrefix(title);

        return parsed;
    }

    /// <summary>
    /// Detect the sport/league prefix from a title.
    /// </summary>
    public string? DetectSportPrefix(string title)
    {
        var normalized = title.ToUpperInvariant();

        // Common motorsport prefixes
        // IMPORTANT: Check Formula E BEFORE Formula 1 to avoid false matches
        // "Formula.E" must be detected before "F1" substring matching
        // IMPORTANT: Check Moto2/Moto3 BEFORE MotoGP to avoid "MOTO" prefix confusion
        // IMPORTANT: Check F2/F3 BEFORE F1 to avoid false "F" prefix matches
        if (normalized.Contains("FORMULA.E") || normalized.Contains("FORMULAE") ||
            normalized.Contains("FORMULA E") || normalized.Contains("FE.") ||
            _formelERegex.IsMatch(normalized))
            return "FormulaE";
        if (_formula3WordRegex.IsMatch(normalized) || normalized.Contains("F3.") ||
            _formula3ShortRegex.IsMatch(normalized))
            return "Formula3";
        if (_formula2WordRegex.IsMatch(normalized) || normalized.Contains("F2.") ||
            _formula2ShortRegex.IsMatch(normalized))
            return "Formula2";
        if (normalized.Contains("FORMULA1") || normalized.Contains("FORMULA.1") || normalized.Contains("F1.") ||
            _formula1ShortRegex.IsMatch(normalized) || _formel1Regex.IsMatch(normalized))
            return "Formula1";
        if (_moto3Regex.IsMatch(normalized))
            return "Moto3";
        if (_moto2Regex.IsMatch(normalized))
            return "Moto2";
        if (normalized.Contains("MOTOGP") || normalized.Contains("MOTO.GP") || normalized.Contains("MOTO GP"))
            return "MotoGP";
        if (normalized.Contains("INDYCAR"))
            return "IndyCar";
        if (normalized.Contains("NASCAR"))
            return "NASCAR";
        if (normalized.Contains("WEC") || normalized.Contains("WORLD.ENDURANCE"))
            return "WEC";
        if (normalized.Contains("WSBK") || normalized.Contains("SUPERBIKE") ||
            System.Text.RegularExpressions.Regex.IsMatch(normalized, @"\bSBK\b"))
            return "WSBK";
        if (normalized.Contains("WRC") || normalized.Contains("WORLD.RALLY"))
            return "WRC";

        // Fighting sports
        if (normalized.Contains("UFC"))
            return "UFC";
        if (_oneReleaseRegex.IsMatch(normalized))
            return "ONE";
        if (normalized.Contains("BELLATOR"))
            return "Bellator";
        if (normalized.Contains("PFL"))
            return "PFL";
        if (normalized.Contains("BOXING") || normalized.Contains("DAZN"))
            return "Boxing";
        if (normalized.Contains("WWE"))
            return "WWE";

        // Team sports
        if (normalized.Contains("NFL") && !normalized.Contains("UEFA"))
            return "NFL";
        if (CricketRugbyReleaseNamePolicy.ReleaseLeagueKey(title) is { } cricketRugbyLeague)
            return cricketRugbyLeague;
        if (LeagueReleaseNamePolicy.ReleaseLeagueKey(title) is { } priorityLeague)
            return priorityLeague;
        if (BasketballLeagueIdentity.Detect(title) is { } basketballLeague)
            return basketballLeague;
        if (normalized.Contains("NHL"))
            return "NHL";
        if (normalized.Contains("MLB"))
            return "MLB";
        if (normalized.Contains("MLS"))
            return "MLS";
        if (normalized.Contains("EPL") || normalized.Contains("PREMIER.LEAGUE") || normalized.Contains("PREMIER LEAGUE"))
            return "EPL";
        if (normalized.Contains("CHAMPIONS.LEAGUE") || normalized.Contains("CHAMPIONS LEAGUE") || normalized.Contains("UCL"))
            return "UCL";
        if (normalized.Contains("LA.LIGA") || normalized.Contains("LA LIGA") || normalized.Contains("LALIGA"))
            return "LaLiga";

        return null;
    }

    /// <summary>
    /// Get the sport prefix for one event. A league can hold the games of
    /// two sides, so the teams can change the prefix.
    /// </summary>
    public string? GetSportPrefix(Event evt) =>
        CricketRugbyReleaseNamePolicy.EventLeagueKey(evt) == "WNRL"
            ? "WNRL"
            : GetSportPrefix(evt.League?.Name, evt.Sport);

    /// <summary>
    /// Get the sport prefix for an event.
    /// </summary>
    public string? GetSportPrefix(string? leagueName, string? sport)
    {
        if (!string.IsNullOrEmpty(leagueName))
        {
            var upper = leagueName.ToUpperInvariant();
            // IMPORTANT: Check Formula E BEFORE Formula 1 to avoid false matches
            // IMPORTANT: Check F2/F3 BEFORE F1, Moto2/Moto3 BEFORE MotoGP
            if (upper.Contains("FORMULA E") || upper.Contains("FORMULAE"))
                return "FormulaE";
            if (upper.Contains("FORMULA 3") || upper.Contains("F3"))
                return "Formula3";
            if (upper.Contains("FORMULA 2") || upper.Contains("F2"))
                return "Formula2";
            if (upper.Contains("FORMULA 1") || upper.Contains("F1"))
                return "Formula1";
            if (upper.Contains("MOTO3"))
                return "Moto3";
            if (upper.Contains("MOTO2"))
                return "Moto2";
            if (upper.Contains("MOTOGP") || upper.Contains("MOTO GP"))
                return "MotoGP";
            if (upper.Contains("SUPERBIKE") || upper.Contains("WSBK") ||
                System.Text.RegularExpressions.Regex.IsMatch(upper, @"\bSBK\b"))
                return "WSBK";
            if (upper.Contains("WORLD RALLY") || upper.Contains("WRC"))
                return "WRC";
            if (upper.Contains("INDYCAR"))
                return "IndyCar";
            if (upper.Contains("NASCAR"))
                return "NASCAR";
            if (upper.Contains("WEC") || upper.Contains("WORLD ENDURANCE"))
                return "WEC";
            if (upper.Contains("UFC"))
                return "UFC";
            if (_oneLeagueRegex.IsMatch(leagueName))
                return "ONE";
            if (upper == "PFL" || upper.Contains("PROFESSIONAL FIGHTERS LEAGUE"))
                return "PFL";
            if (upper.Contains("BOXING"))
                return "Boxing";
            if (upper.Contains("WWE"))
                return "WWE";
            if (upper.Contains("AEW") || upper.Contains("ALL ELITE WRESTLING"))
                return "AEW";
            if (upper.Contains("NFL"))
                return "NFL";
            if (CricketRugbyReleaseNamePolicy.LeagueKey(leagueName) is { } cricketRugbyLeague)
                return cricketRugbyLeague;
            if (LeagueReleaseNamePolicy.LeagueKey(leagueName) is { } priorityLeague)
                return priorityLeague;
            if (BasketballLeagueIdentity.Detect(leagueName) is { } basketballLeague)
                return basketballLeague;
            if (upper.Contains("NHL"))
                return "NHL";
            if (upper.Contains("MLB"))
                return "MLB";
            if (upper.Contains("PREMIER LEAGUE") || upper.Contains("EPL"))
                return "EPL";
            if (upper.Contains("CHAMPIONS LEAGUE") || upper.Contains("UCL"))
                return "UCL";
            if (upper.Contains("LA LIGA") || upper.Contains("LALIGA"))
                return "LaLiga";
            if (upper.Contains("MLS"))
                return "MLS";
        }

        return DetectSportPrefix(sport ?? "");
    }

    #region Scoring Helper Methods

    /// <summary>
    /// Score how well a release title matches the event's own title (0-30 points).
    /// Used for sports where the release name mirrors the event name directly
    /// (golf majors, tennis grand slams, snooker championships, etc.) and there's
    /// no team/motorsport/fighting matcher to provide identity signal.
    /// </summary>
    private int GetEventTitleMatchScore(string releaseTitle, string? eventTitle)
    {
        if (string.IsNullOrWhiteSpace(eventTitle)) return 0;

        var titleWords = NormalizeTitle(eventTitle)
            .Split(new[] { ' ', '-', '_' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 2 && !IsCommonWord(w) && !IsEventStageWord(w))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (titleWords.Count == 0) return 0;

        var normalizedRelease = NormalizeTitle(releaseTitle);
        var matchedWords = titleWords.Count(w =>
            normalizedRelease.Contains(w.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase));

        if (matchedWords == 0) return 0;

        var matchRatio = (double)matchedWords / titleWords.Count;
        if (matchRatio >= 0.75) return 30; // Full or near-full title match
        if (matchRatio >= 0.5) return 20;  // Strong partial match
        return 10;                          // Weak partial match
    }

    /// <summary>
    /// Generic event-stage words that describe round/phase rather than identity.
    /// Filtered when extracting identity words from event titles so a release
    /// missing "Round" or "Final" still scores via the tournament name.
    /// </summary>
    private bool IsEventStageWord(string word)
    {
        var stageWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "round", "final", "finals", "semifinal", "semifinals", "semi", "semis",
            "quarterfinal", "quarterfinals", "quarter", "quarters",
            "stage", "session", "day", "week", "qualifying", "qualifier",
            "practice", "preliminary", "prelim", "prelims"
        };
        return stageWords.Contains(word);
    }

    /// <summary>
    /// Get location match score (-50 to 25 points).
    /// Returns NEGATIVE score if release contains a DIFFERENT known motorsport location.
    /// This prevents "Qatar Grand Prix" from matching "Brazil Grand Prix Sprint" releases.
    /// </summary>
    private int GetLocationMatchScore(string releaseTitle, Event evt, NascarVenueMatchContext? venueContext)
    {
        var eventTitle = evt.Title ?? "";
        var normalizedRelease = NormalizeTitle(LanguageDetector.RemoveGroupAfterLanguage(releaseTitle));
        var normalizedEvent = NormalizeTitle(eventTitle);
        var useNascarVenues = venueContext != null &&
            evt.League?.Name.StartsWith("NASCAR Cup", StringComparison.OrdinalIgnoreCase) == true;

        if (useNascarVenues)
        {
            var nascarScore = GetNascarLocationScore(releaseTitle, evt, venueContext!);
            if (nascarScore != 0)
                return nascarScore;
        }

        // SAME-COUNTRY DISTINCT-CIRCUIT resolution, using the event's own circuit.
        // Countries can host several races in one season (USA: Miami/Austin/Vegas;
        // Spain: Barcelona/Madrid; Italy: Monza/Imola), which the country-level
        // check below can't tell apart. We take the event's real circuit from its
        // Venue/Location (era-correct: Barcelona for a 2015 Spanish GP, Madrid for a
        // 2026 one - no hardcoded guess), plus its title, and compare against the
        // circuit named in the release. This ONLY engages when the RELEASE names a
        // specific circuit; a broad/demonym release ("Spanish GP", "Spain") names no
        // circuit and falls through to the country-level match, so it still matches.
        var releaseCircuits = GetMotorsportRaceGroups(normalizedRelease);
        if (releaseCircuits.Count > 0)
        {
            var eventCircuits = GetMotorsportRaceGroups(
                NormalizeTitle($"{eventTitle} {evt.Venue} {evt.Location}"));
            if (eventCircuits.Count > 0)
            {
                // Release names a circuit and we know the event's circuit. If they
                // disagree it's the wrong race; if they agree it's a strong, definite
                // location match (so the correctly-named file is never ranked below a
                // broadly-named one).
                return releaseCircuits.Overlaps(eventCircuits) ? 25 : -50;
            }
        }

        // CRITICAL: ALWAYS check for conflicting locations FIRST
        // Even if "Sprint" matches, "Brazil Sprint" should NOT match "Qatar Sprint"
        var differentLocationFound = useNascarVenues
            ? null
            : CheckForDifferentLocation(normalizedRelease, normalizedEvent);
        if (differentLocationFound != null)
        {
            // Release has a different location - this is the wrong race
            return -50;
        }

        // Now check if the event location matches the release
        var locationTerms = SearchNormalizationService.ExtractKeyTerms(eventTitle);
        var matchedTerms = 0;
        var totalTerms = 0;

        foreach (var term in locationTerms)
        {
            if (IsCommonWord(term) || term.Length <= 2)
                continue;

            // Skip common motorsport terms that aren't location-specific
            if (IsMotorsportCommonTerm(term))
                continue;

            totalTerms++;

            // Direct match
            if (normalizedRelease.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                matchedTerms++;
                continue;
            }

            // Check aliases
            var variations = SearchNormalizationService.GenerateSearchVariations(term);
            foreach (var variation in variations)
            {
                var normalizedVariation = NormalizeTitle(variation);
                if (normalizedRelease.Contains(normalizedVariation, StringComparison.OrdinalIgnoreCase))
                {
                    matchedTerms++;
                    break;
                }
            }
        }

        // If we matched location terms, return positive score
        if (matchedTerms > 0)
        {
            var percentage = (double)matchedTerms / Math.Max(totalTerms, 1);
            return (int)(percentage * 25);
        }

        // No location terms to match, give partial credit
        if (totalTerms == 0) return 10;

        // Location not matched but no conflicting location found - neutral
        return 0;
    }

    internal int GetNascarLocationScore(string releaseTitle, Event evt, NascarVenueMatchContext venueContext)
    {
        var venueMatch = venueContext.Evaluate(releaseTitle, evt.Venue);
        if (venueMatch == NascarVenueMatch.Conflict)
            return -50;

        if (CheckForDifferentLocation(NormalizeTitle(releaseTitle),
            NormalizeTitle($"{evt.Title} {evt.Venue} {evt.Location}"),
            checkAllLocations: true, requireKnownEventLocation: true) != null)
            return -50;

        return venueMatch == NascarVenueMatch.Match ? 25 : 0;
    }

    /// <summary>
    /// Get session type match score for motorsport events (-50 to 15 points).
    /// Returns NEGATIVE score if release has a DIFFERENT session type than the event.
    /// This prevents "Abu Dhabi Grand Prix" (Race) from matching "Abu Dhabi GP FP1" (Practice).
    ///
    /// Session types (in order of race weekend):
    /// - Practice: FP1, FP2, FP3, Free Practice, Practice
    /// - Sprint Qualifying: Sprint Qualifying, Sprint Shootout, SQ
    /// - Sprint: Sprint (but NOT Sprint Qualifying/Shootout)
    /// - Qualifying: Qualifying, Q1, Q2, Q3 (but NOT Sprint Qualifying)
    /// - Race: Race, Grand Prix, Main Race (with no other session type indicator)
    /// </summary>
    private int GetSessionTypeMatchScore(
        string releaseTitle,
        string eventTitle,
        string? leagueName,
        string? eventSportPrefix)
    {
        if (eventSportPrefix is "WSBK" or "WEC" or "MotoGP" ||
            (eventSportPrefix == "IndyCar" &&
             EventPartDetector.DetectMotorsportSessionIdentity(
                 eventTitle, leagueName, releaseTitle: false) == "Final Practice"))
        {
            var detailedEvent = EventPartDetector.DetectMotorsportSessionIdentity(
                eventTitle, leagueName, releaseTitle: false);
            var detailedRelease = EventPartDetector.DetectMotorsportSessionIdentity(
                releaseTitle, leagueName, releaseTitle: true);
            if (detailedEvent == null) return 0;
            if (detailedRelease == null)
                return detailedEvent == "Race" ? 5 : -50;
            return string.Equals(detailedEvent, detailedRelease, StringComparison.OrdinalIgnoreCase)
                ? 15
                : -50;
        }

        var normalizedRelease = NormalizeTitle(releaseTitle);
        var normalizedEvent = NormalizeTitle(eventTitle);

        // Detect what session type the EVENT is expecting
        var eventSessionType = DetectSessionType(normalizedEvent);

        // Detect what session type the RELEASE indicates
        var releaseSessionType = DetectSessionType(normalizedRelease, releaseTitle: true);

        // If event has no specific session type (generic "Grand Prix"), allow anything
        if (eventSessionType == MotorsportSessionType.Unknown)
            return 0;

        // If release has no specific session type, it's ambiguous - allow with small bonus
        if (releaseSessionType == MotorsportSessionType.Unknown)
            return 5;

        // If session types match exactly, good bonus
        if (eventSessionType == releaseSessionType)
            return 15;

        // Session types don't match - reject
        return -50;
    }

    /// <summary>
    /// Motorsport session types in chronological order during a race weekend.
    /// </summary>
    private enum MotorsportSessionType
    {
        Unknown,        // Can't determine, or generic event
        Ancillary,      // Studio and race-weekend coverage
        Practice,       // FP1, FP2, FP3, Free Practice
        SprintQualifying, // Sprint Qualifying, Sprint Shootout
        Sprint,         // Sprint race (not qualifying)
        Qualifying,     // Regular qualifying (not sprint)
        Race            // Main race / Grand Prix
    }

    /// <summary>
    /// Detect the session type from a title string.
    /// Order of checking matters - more specific patterns first!
    /// </summary>
    private MotorsportSessionType DetectSessionType(string normalizedTitle, bool releaseTitle = false)
    {
        if (_f1ShowRegex.IsMatch(normalizedTitle))
            return MotorsportSessionType.Ancillary;

        // Check for PRE-RACE and POST-RACE shows FIRST (must come before Race check)
        // These are NOT the actual race - they're coverage/analysis shows
        // Patterns: "Pre-Race", "Pre Race Show", "Post-Race", "Post Race Analysis", "Grid Walk", "Build Up", "Podium"
        if (_preRaceRegex.IsMatch(normalizedTitle))
            return MotorsportSessionType.Practice; // Treat as non-race content
        if (_postRaceRegex.IsMatch(normalizedTitle))
            return MotorsportSessionType.Practice; // Treat as non-race content

        // German session words name the session in a release name only.
        // An English event title never changes meaning here (issue #443).
        if (releaseTitle)
        {
            var german = EventPartDetector.DetectGermanSession(normalizedTitle);
            if (german != null)
                return CoarseSessionType(german);
        }

        // Check for PRACTICE sessions first (FP1, FP2, FP3, Free Practice, Practice)
        if (_practiceRegex.IsMatch(normalizedTitle))
            return MotorsportSessionType.Practice;

        // Check for SPRINT QUALIFYING / SPRINT SHOOTOUT (must check BEFORE plain "sprint")
        // Matches: "Sprint Qualifying", "Sprint Qualifiers", "Sprint Shootout", "SprintQualifying", "SQ"
        if (_sprintQualifyingRegex.IsMatch(normalizedTitle))
            return MotorsportSessionType.SprintQualifying;

        // Check for SPRINT RACE (only "sprint" without "qualifying" or "shootout")
        // Must come AFTER sprint qualifying check
        if (_sprintRegex.IsMatch(normalizedTitle) &&
            !_qualifyingExcludeSprintRegex.IsMatch(normalizedTitle))
            return MotorsportSessionType.Sprint;

        // Check for REGULAR QUALIFYING (not sprint qualifying)
        // Matches: "Qualifying", "Qualifyers", "Qualifiers", "Q1", "Q2", "Q3", "Quali"
        // Must NOT have "sprint" before it
        if (_qualifyingRegex.IsMatch(normalizedTitle) &&
            !normalizedTitle.Contains("sprint", StringComparison.OrdinalIgnoreCase))
            return MotorsportSessionType.Qualifying;

        // Check for RACE - explicit race indicators
        // "Race", "Main Race", "Full Event", "Grand Prix" without other session indicators
        if (_raceRegex.IsMatch(normalizedTitle) ||
            (normalizedTitle.Contains("grand prix", StringComparison.OrdinalIgnoreCase) &&
             !HasAnySessionIndicator(normalizedTitle)))
            return MotorsportSessionType.Race;

        // If title has "Grand Prix" but no session indicator, it's likely the race
        if (normalizedTitle.Contains("grand prix", StringComparison.OrdinalIgnoreCase) ||
            normalizedTitle.Contains("gp", StringComparison.OrdinalIgnoreCase))
        {
            // But only if there's no other session indicator
            if (!HasAnySessionIndicator(normalizedTitle))
                return MotorsportSessionType.Race;
        }

        // Non-English session vocabulary (French, etc.) lives in EventPartDetector
        // so both matchers share one table. Map its canonical session name onto
        // this scorer's coarse enum.
        var multilingual = EventPartDetector.DetectMultilingualSession(normalizedTitle);
        if (multilingual != null)
            return CoarseSessionType(multilingual);

        return MotorsportSessionType.Unknown;
    }

    // Maps a canonical session name from EventPartDetector onto this
    // scorer's coarse enum.
    private static MotorsportSessionType CoarseSessionType(string session)
    {
        if (session.StartsWith("Practice", StringComparison.OrdinalIgnoreCase) ||
            session.Equals("Training", StringComparison.OrdinalIgnoreCase))
            return MotorsportSessionType.Practice;
        if (session.Equals("Sprint Qualifying", StringComparison.OrdinalIgnoreCase))
            return MotorsportSessionType.SprintQualifying;
        if (session.StartsWith("Sprint", StringComparison.OrdinalIgnoreCase))
            return MotorsportSessionType.Sprint;
        if (session.Equals("Qualifying", StringComparison.OrdinalIgnoreCase))
            return MotorsportSessionType.Qualifying;
        if (session.Equals("Race", StringComparison.OrdinalIgnoreCase))
            return MotorsportSessionType.Race;
        return MotorsportSessionType.Unknown;
    }

    /// <summary>
    /// Check if a title has ANY session type indicator.
    /// Used to determine if "Grand Prix" alone means "Race" or is ambiguous.
    /// </summary>
    private bool HasAnySessionIndicator(string normalizedTitle)
    {
        return _anySessionIndicatorRegex.IsMatch(normalizedTitle);
    }

    /// <summary>
    /// Check if a term is a common motorsport term that shouldn't count for location matching.
    /// These terms appear in all races and don't indicate a specific location.
    /// </summary>
    private bool IsMotorsportCommonTerm(string term)
    {
        var commonTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "grand", "prix", "sprint", "race", "qualifying", "practice", "fp1", "fp2", "fp3",
            "shootout", "main", "pre", "post", "round", "season", "championship",
            "f1tv", "sky", "espn", "web", "dl", "hdtv", "webrip"
        };
        return commonTerms.Contains(term);
    }

    /// <summary>
    /// Check if a release contains a DIFFERENT known motorsport location than the event.
    /// Returns the conflicting location name if found, null otherwise.
    ///
    /// IMPORTANT: This method now handles location hierarchies to prevent false positives.
    /// For example, "Formula.1.2024.USA.Las.Vegas.Grand.Prix" matching "Las Vegas Grand Prix"
    /// is valid because Las Vegas is within USA - they're not conflicting locations.
    /// </summary>
    private string? CheckForDifferentLocation(
        string normalizedRelease, string normalizedEvent, bool checkAllLocations = false,
        bool requireKnownEventLocation = false)
    {
        // Known motorsport locations and their variations
        // These are locations that appear in F1, MotoGP, and other motorsport releases
        var motorsportLocations = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "Qatar", new[] { "Lusail", "Qatari", "Katar", "Catar" } },
            { "Brazil", new[] { "Brazilian", "Interlagos", "Sao Paulo", "Bresil", "Brasilien", "Brasil", "Brasile", "San Paolo" } },
            { "Mexico", new[] { "Mexican", "Mexico City", "Mexique", "Mexiko", "Messico" } },
            { "China", new[] { "Chinese", "Shanghai", "Sanya", "Haitang Bay", "Chine", "Cina" } },
            { "USA", new[] { "United States", "American", "COTA", "Austin", "Circuit of the Americas", "Portland", "Etats Unis", "Vereinigte Staaten", "Stati Uniti", "Estados Unidos" } },
            { "Las Vegas", new[] { "Vegas" } },
            { "Miami", new[] { "Miami Gardens" } },
            { "Abu Dhabi", new[] { "AbuDhabi", "Yas Marina", "UAE", "Vereinigte Arabische Emirate", "Emirats Arabes Unis", "Abou Dhabi", "Abu Dabi", "Emiratos Arabes Unidos", "Emirados Arabes Unidos" } },
            { "Monaco", new[] { "Monte Carlo", "Monegasque" } },
            { "Austria", new[] { "Austrian", "Spielberg", "Red Bull Ring", "Autriche", "Oesterreich", "Osterreich" } },
            { "Britain", new[] { "British", "Silverstone", "UK", "Great Britain", "United Kingdom", "London", "ExCeL", "Grande Bretagne", "Grossbritannien", "Gran Bretagna", "Gran Bretana", "Gra Bretanha", "Reino Unido" } },
            { "United Kingdom", new[] { "British", "Britain", "Silverstone", "UK", "Great Britain", "London", "ExCeL", "Grande Bretagne", "Grossbritannien", "Gran Bretagna", "Gran Bretana", "Gra Bretanha", "Reino Unido" } },
            { "Italy", new[] { "Italian", "Monza", "Imola", "Mugello", "Misano", "Italie", "Italien", "Italia" } },
            { "Belgium", new[] { "Belgian", "Spa", "Spa-Francorchamps", "Belgique", "Belgien", "Belgio", "Belgica" } },
            { "Japan", new[] { "Japanese", "Suzuka", "Motegi", "Fuji", "Tokyo", "Japon", "Giappone", "Japao" } },
            { "Singapore", new[] { "Singaporean", "Marina Bay", "Singapur", "Singapour", "Cingapura" } },
            { "Australia", new[] { "Australian", "Melbourne", "Albert Park", "Phillip Island", "Australien", "Australie" } },
            { "Canada", new[] { "Canadian", "Montreal", "Kanada" } },
            { "Azerbaijan", new[] { "Azerbaijani", "Baku", "Aserbaidschan", "Azerbaidjan", "Azerbaigian", "Azerbaiyan", "Azerbaijao" } },
            { "Saudi Arabia", new[] { "Saudi", "Jeddah", "Diriyah", "Saudi Arabien", "Arabie Saoudite", "Arabia Saudita", "Arabia Saudi" } },
            { "Netherlands", new[] { "Dutch", "Zandvoort", "Pays Bas", "Niederlande", "Olanda", "Paesi Bassi", "Paises Bajos", "Holland", "Holanda", "Paises Baixos" } },
            { "Hungary", new[] { "Hungarian", "Budapest", "Hungaroring", "Hongrie", "Ungarn", "Ungheria", "Hungria" } },
            { "Spain", new[] { "Spanish", "Barcelona", "Catalunya", "Jerez", "Valencia", "Aragon", "Espagne", "Spanien", "Spagna", "Espana", "Espanha" } },
            { "Bahrain", new[] { "Bahraini", "Sakhir", "Bahrein", "Barein" } },
            { "Emilia Romagna", new[] { "Emilia-Romagna", "San Marino" } },
            { "Portugal", new[] { "Portuguese", "Portimao", "Algarve" } },
            { "France", new[] { "French", "Le Mans", "Paul Ricard", "Frankreich", "Francia", "Franca" } },
            { "Germany", new[] { "German", "Sachsenring", "Hockenheim", "Nurburgring", "Berlin", "Allemagne", "Deutschland", "Germania", "Alemania", "Alemanha" } },
            { "Malaysia", new[] { "Malaysian", "Sepang", "Malaisie", "Malasia" } },
            { "Thailand", new[] { "Thai", "Buriram", "Chang", "Tailandia" } },
            { "Indonesia", new[] { "Indonesian", "Mandalika", "Lombok", "Jakarta", "Indonesien" } },
            { "India", new[] { "Indian", "Buddh" } },
            { "Argentina", new[] { "Termas de Rio Hondo" } },
            { "Kazakhstan", new[] { "Sokol" } },
        };

        // Find which location is in the EVENT (so we can exclude it from the wrong-location check)
        var eventLocations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (location, aliases) in motorsportLocations)
        {
            if (ContainsLocationWord(normalizedEvent, location))
            {
                eventLocations.Add(location);
                continue;
            }
            foreach (var alias in aliases)
            {
                if (ContainsLocationWord(normalizedEvent, alias))
                {
                    eventLocations.Add(location);
                    break;
                }
            }
        }

        if (requireKnownEventLocation && eventLocations.Count == 0)
            return null;

        // Also find parent locations for any event locations using the hierarchy
        // e.g., if event is "Las Vegas Grand Prix", also add "USA" as a valid parent
        var eventParentLocations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var eventLoc in eventLocations)
        {
            foreach (var (parentLoc, childLocs) in LocationHierarchy)
            {
                if (childLocs.Contains(eventLoc))
                {
                    eventParentLocations.Add(parentLoc);
                }
            }
        }

        // If the release names the event's own location it is for this event;
        // skip the wrong-location check so a scene language tag that doubles as a
        // demonym ("GERMAN" -> Germany, "FRENCH" -> France) cannot flag a false
        // conflict on a release that clearly names the correct circuit/country.
        if (!checkAllLocations)
        {
            foreach (var eventLoc in eventLocations)
            {
                if (ContainsReleaseLocationWord(normalizedRelease, eventLoc))
                    return null;
                if (motorsportLocations.TryGetValue(eventLoc, out var eventLocAliases)
                    && eventLocAliases.Any(a => ContainsReleaseLocationWord(normalizedRelease, a)))
                    return null;
            }
        }

        // Now check if release contains a DIFFERENT location
        foreach (var (location, aliases) in motorsportLocations)
        {
            // Skip if this location is the event's location
            if (eventLocations.Contains(location))
                continue;

            // Skip if this location is a PARENT of the event's location
            // e.g., release has "USA" and event is "Las Vegas" - that's valid!
            if (eventParentLocations.Contains(location))
                continue;

            // Skip if this location is a CHILD of any event location
            // e.g., release has "Las Vegas" and event is for USA (general)
            bool isChildOfEventLocation = false;
            foreach (var eventLoc in eventLocations)
            {
                if (LocationHierarchy.TryGetValue(eventLoc, out var children) && children.Contains(location))
                {
                    isChildOfEventLocation = true;
                    break;
                }
            }
            if (isChildOfEventLocation)
                continue;

            // Check if this different location appears in the release
            if (ContainsReleaseLocationWord(normalizedRelease, location))
            {
                // Before flagging as conflict, check if this release location is a PARENT
                // of any event location in the hierarchy
                if (LocationHierarchy.TryGetValue(location, out var childLocations))
                {
                    bool hasChildInEvent = eventLocations.Any(el => childLocations.Contains(el));
                    if (hasChildInEvent)
                        continue; // Parent location in release with child in event - valid!
                }

                return location;
            }

            foreach (var alias in aliases)
            {
                if (checkAllLocations && SearchNormalizationService.SceneLanguageTags.Contains(alias))
                    continue;
                if (ContainsReleaseLocationWord(normalizedRelease, alias))
                {
                    // Same check for aliases
                    if (LocationHierarchy.TryGetValue(location, out var childLocations))
                    {
                        bool hasChildInEvent = eventLocations.Any(el => childLocations.Contains(el));
                        if (hasChildInEvent)
                            continue;
                    }

                    return $"{location} ({alias})";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Get team match score (-100 to 40 points).
    /// Returns negative score if both teams don't match (to reject wrong games).
    /// CRITICAL: For "Team A vs Team B" events, BOTH teams must be present in the release.
    /// </summary>
    private int GetTeamMatchScore(
        string releaseTitle,
        Event evt,
        IReadOnlyCollection<League>? knownLeagues,
        TeamCodeEvidence.Result teamCodes)
    {
        var normalizedRelease = NormalizeTitle(releaseTitle);
        var homeScore = 0;
        var awayScore = 0;
        var homeHasMatch = false;
        var awayHasMatch = false;

        // Check home team (20 points max)
        if (!string.IsNullOrEmpty(evt.HomeTeamName))
        {
            var (hasMatch, score) = CheckTeamMatch(normalizedRelease, evt.HomeTeamName);
            homeHasMatch = hasMatch;
            homeScore = score;
        }

        // Check away team (20 points max)
        if (!string.IsNullOrEmpty(evt.AwayTeamName))
        {
            var (hasMatch, score) = CheckTeamMatch(normalizedRelease, evt.AwayTeamName);
            awayHasMatch = hasMatch;
            awayScore = score;
        }

        (bool hasMatch, int score) homeVariantMatch = !homeHasMatch && !string.IsNullOrEmpty(evt.HomeTeamName)
            ? CheckRegularPluralTeamMatch(normalizedRelease, evt.HomeTeamName)
            : (false, 0);
        (bool hasMatch, int score) awayVariantMatch = !awayHasMatch && !string.IsNullOrEmpty(evt.AwayTeamName)
            ? CheckRegularPluralTeamMatch(normalizedRelease, evt.AwayTeamName)
            : (false, 0);
        if ((homeVariantMatch.hasMatch || awayVariantMatch.hasMatch) && ReleaseMatchingService.AllowsRegularPluralTeamMatch(
            releaseTitle,
            normalizedRelease,
            evt.League,
            knownLeagues,
            NormalizeTitle(evt.HomeTeamName ?? ""),
            NormalizeTitle(evt.AwayTeamName ?? "")))
        {
            if (homeVariantMatch.hasMatch)
                (homeHasMatch, homeScore) = homeVariantMatch;
            if (awayVariantMatch.hasMatch)
                (awayHasMatch, awayScore) = awayVariantMatch;
        }

        // The user's own team aliases name the team as well as its main name (Sportarr#523).
        if (!homeHasMatch && NamesTeamByUserAlias(normalizedRelease, evt.HomeTeam, evt.AwayTeam, evt.AwayTeamName))
            (homeHasMatch, homeScore) = (true, 20);
        if (!awayHasMatch && NamesTeamByUserAlias(normalizedRelease, evt.AwayTeam, evt.HomeTeam, evt.HomeTeamName))
            (awayHasMatch, awayScore) = (true, 20);

        // A team code in the matchup scores like a known abbreviation.
        if (!homeHasMatch && teamCodes.HomeByCode)
            (homeHasMatch, homeScore) = (true, 15);
        if (!awayHasMatch && teamCodes.AwayByCode)
            (awayHasMatch, awayScore) = (true, 15);

        // Check if this looks like a game release (has "vs", "@", "at", or team matchup indicators)
        var looksLikeGame = normalizedRelease.Contains(" vs ") ||
                           normalizedRelease.Contains(".vs.") ||
                           normalizedRelease.Contains(" at ") ||
                           normalizedRelease.Contains(".at.") ||
                           normalizedRelease.Contains(" @ ");

        // Determine if we have both teams in the event
        var hasBothTeams = !string.IsNullOrEmpty(evt.HomeTeamName) && !string.IsNullOrEmpty(evt.AwayTeamName);
        var hasAnyTeamInfo = !string.IsNullOrEmpty(evt.HomeTeamName) || !string.IsNullOrEmpty(evt.AwayTeamName);

        // CRITICAL: For "Team A vs Team B" events with BOTH teams defined, BOTH must match
        // This prevents "Chiefs vs Broncos" from matching "Texans vs Chiefs" (only one team matches)
        if (hasBothTeams)
        {
            if (!homeHasMatch && !awayHasMatch)
            {
                // Neither team matches at all
                if (!looksLikeGame)
                {
                    // Documentary, highlight show, etc. (e.g., "NFL.Turning.Point", "NFL.PrimeTime")
                    return -100;
                }
                return -50; // Different game entirely
            }
            else if (!homeHasMatch || !awayHasMatch)
            {
                // Only ONE team matches - this is a DIFFERENT game
                // e.g., searching "Chiefs vs Broncos" but found "Texans vs Chiefs"
                return -40; // Strong penalty - wrong matchup
            }
            // Both teams match - fall through to return combined score
        }
        else if (hasAnyTeamInfo && !homeHasMatch && !awayHasMatch)
        {
            // Only one team defined in event, but it doesn't match
            if (!looksLikeGame)
            {
                return -100; // Not even a game
            }
            return -50; // Different game
        }

        return homeScore + awayScore;
    }

    /// <summary>
    /// Get date match score (0-20 points).
    /// Uses constructed-date comparison with ±1 day tolerance to handle the common case where
    /// a late-evening US game stored in UTC lands on the next calendar day but indexer releases
    /// are titled with the venue-local date (e.g. event at 2026-02-27 03:00 UTC, release "... 2026 02 26 ...").
    /// </summary>
    /// <summary>
    /// Returned when the release names a day that is not this fixture's. The
    /// caller rejects on any negative, exactly as it does for a wrong team.
    /// </summary>
    private const int WrongDate = -100;

    private int GetDateMatchScore(string releaseTitle, ParsedRelease parsed, Event evt)
    {
        var score = 0;
        var eventDate = (evt.BroadcastDate ?? evt.EventDate.Date).Date;
        var releaseDate = BuildParsedDate(parsed, eventDate.Year) ??
            SportsFileNameParser.ParseMonthFirstWrittenDate(releaseTitle) ??
            ExtractDayMonthDate(releaseTitle, eventDate.Year, ignoreAmbiguousHyphenatedPair: true);

        // Month match (10 points) - kept as-is; works correctly for all cases within the same month.
        if (releaseDate.HasValue && releaseDate.Value.Month == eventDate.Month)
            score += 10;

        // Day match (up to 10 points) with ±1 day tolerance for UTC/venue-local day rollover.
        if (releaseDate.HasValue)
        {
            var diffDays = Math.Abs((releaseDate.Value - eventDate).TotalDays);
            var allowsObservedDateDrift = LeagueReleaseNamePolicy.AllowsObservedDateDrift(
                releaseTitle, evt, releaseDate.Value);
            if (diffDays == 0)
            {
                score += 10;                  // exact day
            }
            else if (diffDays <= 1 && (allowsObservedDateDrift ||
                !(evt.BroadcastDate.HasValue && evt.BroadcastDateVerified && evt.HomeTeamId.HasValue && evt.AwayTeamId.HasValue)))
            {
                // Off-by-one absorbs the UTC-vs-venue rollover, but only
                // while the broadcast-local date is unknown. With it in
                // hand and both teams known, the neighboring day is the
                // neighboring game of a series that can play daily.
                score += 8;
            }
            else if (evt.HomeTeamId.HasValue && evt.AwayTeamId.HasValue)
            {
                // Both teams are known, so the day is what tells one
                // fixture from another. The same two teams meet again on
                // the next day of an MLB series and repeatedly through an
                // NBA or NHL season, and the team score alone carries a
                // release well past the auto-grab threshold, so a five
                // point deduction never stopped the wrong game being
                // grabbed and imported as this one.
                return WrongDate;
            }
            else
            {
                // No teams to anchor the fixture. A multi-day event can
                // legitimately carry a date away from the row's own, so
                // this stays a nudge rather than a rejection.
                score -= 5;
            }
        }

        return Math.Max(0, score);
    }

    /// <summary>
    /// Get fighting event match score (-50 to 40 points).
    /// Handles: UFC PPV (UFC 299), Fight Nights, Dana White's Contender Series (DWCS), etc.
    /// </summary>
    private int GetFightingEventMatchScore(string releaseTitle, string eventTitle)
    {
        var normalizedRelease = NormalizeTitle(releaseTitle);
        var normalizedEvent = NormalizeTitle(eventTitle);
        var score = 0;
        var hasEventIdentifier = false;
        // Tracks whether the release matched something event-specific (the event
        // number, a headliner fighter, or a distinctive title word) rather than
        // just the org and year. Used by the relevance floor at the bottom.
        var releaseMatchedIdentity = false;

        // === DANA WHITE'S CONTENDER SERIES (DWCS) - Season/Episode based ===
        // Event title: "Dana White's Contender Series S07E01" or "DWCS Season 7 Episode 1"
        // Release title: "UFC.Dana.Whites.Contender.Series.S07E01" or "DWCS.S07E01"
        var dwcsEventMatch = _dwcsEventRegex.Match(normalizedEvent);
        if (dwcsEventMatch.Success)
        {
            hasEventIdentifier = true;
            // Compare as numbers. The event says "season 10 Week 1" while the
            // release says "S10W01", so a string compare of "1" against "01"
            // called every correct release the wrong episode.
            var eventSeason = int.Parse(dwcsEventMatch.Groups[1].Success ? dwcsEventMatch.Groups[1].Value : dwcsEventMatch.Groups[3].Value);
            var eventEpisode = int.Parse(dwcsEventMatch.Groups[2].Success ? dwcsEventMatch.Groups[2].Value : dwcsEventMatch.Groups[4].Value);

            // Check if release has matching season/episode
            var dwcsReleaseMatch = _dwcsReleaseRegex.Match(normalizedRelease);
            if (dwcsReleaseMatch.Success)
            {
                var releaseSeason = int.Parse(dwcsReleaseMatch.Groups[1].Value);
                var releaseEpisode = int.Parse(dwcsReleaseMatch.Groups[2].Value);

                if (releaseSeason == eventSeason && releaseEpisode == eventEpisode)
                {
                    score += 30; // Strong match - correct season and episode
                    releaseMatchedIdentity = true;
                }
                else if (releaseSeason == eventSeason)
                    score -= 20; // Same season but wrong episode
                else
                    score -= 30; // Wrong season entirely
            }
            else
            {
                // Event is DWCS but release doesn't look like DWCS
                return -50;
            }
        }

        // === UFC PPV / Fight Night - Number based ===
        // Event: "UFC 299" or "UFC Fight Night 240"
        // Release: "UFC.299.Main.Card" or "UFC.Fight.Night.240"
        var eventNumberMatch = MatchFightingCardNumber(normalizedEvent);
        if (eventNumberMatch.Success && !hasEventIdentifier)
        {
            hasEventIdentifier = true;
            var eventNumber = eventNumberMatch.Groups[1].Value;

            // Check if event is specifically a "Fight Night" vs PPV
            var eventIsFightNight = _fightNightRegex.IsMatch(normalizedEvent);

            var releaseNumberMatch = MatchFightingCardNumber(normalizedRelease);
            if (releaseNumberMatch.Success)
            {
                var releaseNumber = releaseNumberMatch.Groups[1].Value;
                var releaseIsFightNight = _fightNightRegex.IsMatch(normalizedRelease);

                if (releaseNumber == eventNumber)
                {
                    // Numbers match - but verify Fight Night vs PPV type matches
                    releaseMatchedIdentity = true;
                    if (eventIsFightNight == releaseIsFightNight)
                        score += 25; // Perfect match
                    else
                        score += 15; // Number matches but type differs (could still be correct)
                }
                else
                {
                    // Wrong event number - a different card. e.g. searching "UFC 250"
                    // and getting "Road to UFC 5" (number 5) or a different week's
                    // "UFC 318". The number is the strongest identity signal, so reject.
                    return -50;
                }
            }
            // else: the release carries no number of its own. Don't reject outright —
            // it may be named by its headliners instead ("UFC.Topuria.vs.Gaethje").
            // Let the fighter / distinctive-word matching below decide, backed by the
            // relevance floor.
        }

        // === Fighter name matching (for events named by headliners) ===
        // Event: "UFC Fight Night: Covington vs Buckley"
        // Release: "UFC.Fight.Night.Covington.vs.Buckley"
        var vsMatch = _vsFightersRegex.Match(normalizedEvent);
        if (vsMatch.Success)
        {
            var fighter1 = vsMatch.Groups[1].Value.ToLowerInvariant();
            var fighter2 = vsMatch.Groups[2].Value.ToLowerInvariant();

            var hasFighter1 = normalizedRelease.Contains(fighter1, StringComparison.OrdinalIgnoreCase);
            var hasFighter2 = normalizedRelease.Contains(fighter2, StringComparison.OrdinalIgnoreCase);

            if (hasFighter1 && hasFighter2)
            {
                score += 15; // Both fighters match
                releaseMatchedIdentity = true;
            }
            else if (hasFighter1 || hasFighter2)
            {
                score += 5; // One fighter matches (might be on the card)
                releaseMatchedIdentity = true;
            }
        }

        // === Generic term matching (fallback for non-standard naming) ===
        var eventWords = normalizedEvent.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 3 && !IsCommonWord(w) && !IsFightingCommonWord(w))
            .ToList();

        if (eventWords.Count > 0)
        {
            var matchCount = eventWords.Count(w => normalizedRelease.Contains(w, StringComparison.OrdinalIgnoreCase));
            if (matchCount > 0)
            {
                releaseMatchedIdentity = true;
                if (score == 0)
                    score += (int)(10.0 * matchCount / eventWords.Count);
            }
        }

        // === Relevance floor ===
        // If the event has a usable identity (a number, headliner fighters, or
        // distinctive title words) but the release matched NONE of it, the release
        // only shares the org and the year - a different event. Reject it. This is
        // what stops a broad fallback query like "UFC 2026" from grabbing unrelated
        // cards (e.g. "Road to UFC 5 EP02") for "UFC Freedom 250 Topuria vs Gaethje".
        var eventHasIdentity = hasEventIdentifier || vsMatch.Success || eventWords.Count > 0;
        if (eventHasIdentity && !releaseMatchedIdentity)
            return -50;

        return score;
    }

    /// <summary>
    /// Find the card number in a fighting title. The named promotions win,
    /// so a title that merely opens with the word "one" cannot donate its
    /// number to a UFC, Bellator, or PFL release.
    /// </summary>
    private static Match MatchFightingCardNumber(string normalizedTitle)
    {
        var match = _fightingNumberRegex.Match(normalizedTitle);
        return match.Success ? match : _oneCardNumberRegex.Match(normalizedTitle);
    }

    /// <summary>
    /// Check if a word is common in fighting sports (shouldn't be used for matching).
    /// </summary>
    private bool IsFightingCommonWord(string word)
    {
        var fightingCommon = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ufc", "bellator", "pfl", "boxing", "mma", "fight", "night", "card",
            "main", "prelims", "preliminary", "early", "dana", "white", "contender", "series"
        };
        return fightingCommon.Contains(word);
    }

    /// <summary>
    /// Extract round number from round string (e.g., "Round 19" -> 19).
    /// </summary>
    /// <summary>
    /// The race number in a title. An event title carries it at the end
    /// ("... - Race 25"); a release carries it anywhere.
    /// </summary>
    private static int? ExtractTitleRaceNumber(string? title, bool anywhere = false)
    {
        if (string.IsNullOrEmpty(title)) return null;
        var match = (anywhere ? _releaseRaceRegex : _eventRaceRegex).Match(title);
        return match.Success && int.TryParse(match.Groups[1].Value, out var race) ? race : null;
    }

    private static int? ExtractRallyStageNumber(string title)
    {
        var match = _rallyStageRegex.Match(title);
        return match.Success && int.TryParse(match.Groups[1].Value, out var stage) ? stage : null;
    }

    private static DateTime? BuildParsedDate(ParsedRelease parsed, int fallbackYear)
    {
        if (!parsed.Month.HasValue || !parsed.Day.HasValue) return null;

        var year = parsed.Year ?? fallbackYear;
        try
        {
            return new DateTime(year, parsed.Month.Value, parsed.Day.Value);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static DateTime? ExtractDayMonthDate(string title, int year,
        bool ignoreAmbiguousHyphenatedPair = false)
    {
        var searchableTitle = SearchNormalizationService.PrepareReleaseIdentityTitle(title);
        var gameNumber = _gameNumberRegex.Match(searchableTitle);
        for (var match = _dayMonthRegex.Match(searchableTitle); match.Success;
             match = _dayMonthRegex.Match(searchableTitle, match.Index + 1))
        {
            if (gameNumber.Success && match.Groups["day"].Index == gameNumber.Groups[1].Index)
            {
                continue;
            }

            if (_audioChannelPrefixRegex.IsMatch(searchableTitle[..match.Index]))
            {
                continue;
            }

            if (!int.TryParse(match.Groups["day"].Value, out var day) ||
                !int.TryParse(match.Groups["month"].Value, out var month) ||
                day > DateTime.DaysInMonth(year, month))
            {
                continue;
            }

            // An unpadded hyphen pair can be a game score.
            // Do not reject a fixture on that token alone.
            if (ignoreAmbiguousHyphenatedPair && match.Value.Contains('-') &&
                (match.Groups["day"].Length < 2 || match.Groups["month"].Length < 2))
            {
                continue;
            }

            return new DateTime(year, month, day);
        }

        return null;
    }

    private int? ExtractRoundNumber(string round)
    {
        var match = _digitsRegex.Match(round);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var roundNum))
            return roundNum;
        return null;
    }

    private static int? ExtractReleaseRoundNumber(string title)
    {
        var match = _parseRoundRegex.Match(title);
        return match.Success && int.TryParse(match.Groups[1].Value, out var round)
            ? round
            : null;
    }

    #endregion

    #region Sport Type Helpers

    private bool IsRoundBasedSport(string? sportPrefix)
    {
        if (string.IsNullOrEmpty(sportPrefix)) return false;
        return sportPrefix is "Formula1" or "Formula2" or "Formula3" or "FormulaE"
            or "MotoGP" or "Moto2" or "Moto3"
            or "IndyCar" or "NASCAR" or "WEC" or "WSBK" or "WRC";
    }

    private bool IsDateBasedSport(string? sportPrefix)
    {
        if (string.IsNullOrEmpty(sportPrefix)) return false;
        return sportPrefix is "NFL" or "NBA" or "WNBA" or "NHL" or "MLB" or "MLS" or "EPL" or "UCL" or "LaLiga" or
            "IPL" or "BBL" or "SixNations" or "RugbyChampionship" or "NRL" or "WNRL";
    }

    private bool IsMotorsport(string? sportPrefix)
    {
        if (string.IsNullOrEmpty(sportPrefix)) return false;
        return sportPrefix is "Formula1" or "Formula2" or "Formula3" or "FormulaE"
            or "MotoGP" or "Moto2" or "Moto3"
            or "IndyCar" or "NASCAR" or "WEC" or "WSBK" or "WRC";
    }

    private static bool HasExplicitTeamLeagueToken(string title, string sportPrefix) =>
        sportPrefix is "NBA" or "WNBA"
            ? BasketballLeagueIdentity.Detect(title) == sportPrefix
            : Regex.IsMatch(title, $@"(?<![A-Za-z0-9]){Regex.Escape(sportPrefix)}(?![A-Za-z0-9])", RegexOptions.IgnoreCase);

    private bool IsTeamSport(string? sportPrefix)
    {
        if (string.IsNullOrEmpty(sportPrefix)) return false;
        return sportPrefix is "NFL" or "NBA" or "WNBA" or "NHL" or "MLB" or "MLS" or "EPL" or "UCL" or "LaLiga" or
            "CanadianTeamCompetition" or "ChampionsHockeyLeague";
    }

    private bool IsFightingSport(string? sportPrefix)
    {
        if (string.IsNullOrEmpty(sportPrefix)) return false;
        return sportPrefix is "UFC" or "Bellator" or "PFL" or "Boxing" or "WWE" or "AEW" or "ONE";
    }

    #endregion

    #region Utility Methods

    private string NormalizeTitle(string title)
    {
        if (string.IsNullOrEmpty(title)) return "";

        // Remove diacritics
        var normalized = SearchNormalizationService.RemoveDiacritics(title);

        // Replace common separators with spaces
        normalized = _normalizeSeparatorsRegex.Replace(normalized, " ");

        // Collapse multiple spaces
        normalized = _normalizeWhitespaceRegex.Replace(normalized, " ");

        return normalized.Trim().ToLowerInvariant();
    }

    private bool IsCommonWord(string word)
    {
        var commonWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "the", "a", "an", "of", "at", "in", "on", "for", "to", "and", "or",
            "vs", "versus", "grand", "prix", "race", "match", "game", "event"
        };
        return commonWords.Contains(word);
    }

    /// <summary>
    /// Whether one of the team's user aliases stands in the title as whole words.
    /// The team code check handles a short Latin alias (under four characters),
    /// because it can be an ordinary word. Other scripts often name a team in two
    /// or three characters, so those count from two. The check first removes any
    /// longer name of the other team that contains the alias, so that one name in
    /// the title cannot stand for both teams.
    /// </summary>
    private bool NamesTeamByUserAlias(string normalizedRelease, Team? team, Team? other, string? otherName)
    {
        var otherNames = TeamCodeEvidence.SplitAliases(other?.UserAliases)
            .Append(otherName ?? "")
            .Select(NormalizeTitle)
            .ToList();

        return TeamCodeEvidence.SplitAliases(team?.UserAliases)
            .Select(NormalizeTitle)
            .Where(alias => alias.Length >= (alias.All(char.IsAscii) ? 4 : 2))
            .Any(alias => GetWordBoundaryRegex(alias).IsMatch(otherNames
                .Where(name => name.Length > alias.Length && name.Contains(alias))
                .Aggregate(normalizedRelease, (title, name) => title.Replace(name, " "))));
    }

    /// <summary>
    /// Check if a team name matches in a release title.
    /// Returns (hasMatch, score) where hasMatch requires MAJORITY of significant words to match.
    /// This prevents "New Orleans Saints" from matching "New York Jets" just because "New" matches.
    ///
    /// Matching rules:
    /// 1. Team nickname (last word, e.g., "Saints", "Dolphins", "Jets") MUST match
    /// 2. OR at least 50% of all significant words must match
    /// 3. Single common city prefix words (New, Los, San) don't count as matches alone
    /// </summary>
    private (bool hasMatch, int score) CheckTeamMatch(string normalizedRelease, string teamName)
    {
        var teamWords = NormalizeTitle(teamName)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 2 && !IsCommonWord(w))
            .ToList();

        if (teamWords.Count == 0)
            return CheckTeamAbbreviation(normalizedRelease, teamName);

        // Common city prefix words that shouldn't count as a match alone
        var cityPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "new", "los", "san", "las", "st", "saint"
        };

        var matchedWords = teamWords
            .Where(w => normalizedRelease.Contains(w, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matchedWords.Count == 0)
        {
            // No word matches - try abbreviation/variation fallback (e.g., "OKC" for "Oklahoma City Thunder")
            return CheckTeamAbbreviation(normalizedRelease, teamName);
        }

        // Get the team nickname (typically the last word - "Saints", "Dolphins", "Jets", "Chiefs")
        var teamNickname = teamWords.Last();
        var nicknameMatches = normalizedRelease.Contains(teamNickname, StringComparison.OrdinalIgnoreCase);

        // Calculate match percentage
        var matchPercentage = (double)matchedWords.Count / teamWords.Count;

        // Determine if this is a real match:
        // 1. Team nickname must match, OR
        // 2. At least 50% of significant words must match
        // 3. But if ONLY city prefix words match (like just "New"), it's NOT a match
        var onlyCityPrefixesMatch = matchedWords.All(w => cityPrefixes.Contains(w));

        bool hasMatch;
        if (onlyCityPrefixesMatch)
        {
            // Only matched words like "New", "Los", "San" - not a real team match
            // Try abbreviation fallback before giving up
            return CheckTeamAbbreviation(normalizedRelease, teamName);
        }
        else if (nicknameMatches)
        {
            // Nickname matches - definitely the right team
            hasMatch = true;
        }
        else if (matchPercentage >= 0.5)
        {
            // At least half the significant words match
            hasMatch = true;
        }
        else
        {
            // Not enough evidence from word matching - try abbreviation fallback
            var abbrevResult = CheckTeamAbbreviation(normalizedRelease, teamName);
            if (abbrevResult.hasMatch)
                return abbrevResult;
            hasMatch = false;
        }

        // Score based on match percentage (max 20 points)
        var score = hasMatch ? (int)(20.0 * matchPercentage) : 0;

        return (hasMatch, score);
    }

    private (bool hasMatch, int score) CheckRegularPluralTeamMatch(string normalizedRelease, string teamName)
    {
        var teamWords = NormalizeTitle(teamName)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 2 && !IsCommonWord(w))
            .ToList();

        if (teamWords.Count == 0
            || !TeamNameMatcher.ContainsRegularPluralVariant(normalizedRelease, teamWords[^1]))
        {
            return (false, 0);
        }

        var matchedWordCount = teamWords
            .Take(teamWords.Count - 1)
            .Count(w => normalizedRelease.Contains(w, StringComparison.OrdinalIgnoreCase)) + 1;
        return (true, (int)(20.0 * matchedWordCount / teamWords.Count));
    }

    /// <summary>
    /// Fallback team matching using abbreviations and variations from TeamNameVariationData.
    /// Catches abbreviation-only releases like "OKC vs LAL" that word matching would miss.
    /// Returns a slightly lower score (15) since abbreviation matches are less certain than full word matches.
    /// </summary>
    private (bool hasMatch, int score) CheckTeamAbbreviation(string normalizedRelease, string teamName)
    {
        var normalizedTeam = NormalizeTitle(teamName);

        foreach (var (canonicalName, variations) in TeamNameVariationData.Variations)
        {
            var normalizedCanonical = NormalizeTitle(canonicalName);
            if (normalizedTeam.Contains(normalizedCanonical, StringComparison.OrdinalIgnoreCase) ||
                normalizedCanonical.Contains(normalizedTeam, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var variation in variations)
                {
                    var normalizedVariation = NormalizeTitle(variation);
                    if (GetWordBoundaryRegex(normalizedVariation).IsMatch(normalizedRelease))
                        return (true, 15);
                }
            }
        }

        return (false, 0);
    }

    /// <summary>
    /// Known sport identifiers that indicate a release belongs to a specific sport.
    /// Used to detect cross-sport mismatches and prevent false positives.
    /// </summary>
    private static readonly (Regex Pattern, string Sport)[] CrossSportIdentifiers = new[]
    {
        // Motorsport series - CRITICAL: prevents cross-series matching (MotoGP vs F1, Moto3 vs F1, etc.)
        // Check more specific patterns first (Moto3 before MotoGP, F3 before F1)
        (new Regex(@"\bmoto[\.\-\s]*3\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Moto3"),
        (new Regex(@"\bmoto[\.\-\s]*2\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Moto2"),
        (new Regex(@"\bmoto[\.\-\s]*gp\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "MotoGP"),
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

        // Olympics
        (new Regex(@"\bolympic", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Olympics"),
        (new Regex(@"\bolympiad", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Olympics"),
        (new Regex(@"\bwinter[\s\.\-_]*games\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Olympics"),
        (new Regex(@"\bsummer[\s\.\-_]*games\b", RegexOptions.Compiled | RegexOptions.IgnoreCase), "Olympics"),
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
    /// Check if a release title contains sport identifiers from a completely different sport than the event.
    /// Returns true if a cross-sport mismatch is detected.
    /// </summary>
    private bool ContainsDifferentSport(string releaseTitle, Event evt)
    {
        var eventSport = evt.Sport?.ToLowerInvariant() ?? "";
        var eventLeague = evt.League?.Name?.ToLowerInvariant() ?? "";
        var eventTitle = evt.Title?.ToLowerInvariant() ?? "";

        foreach (var (pattern, sport) in CrossSportIdentifiers)
        {
            if (pattern.IsMatch(releaseTitle))
            {
                var sportLower = sport.ToLowerInvariant();
                if (LeagueReleaseNamePolicy.AllowsCrossSportLabel(releaseTitle, evt, sport))
                {
                    continue;
                }
                if (sport == "WSBK" &&
                    Regex.IsMatch(eventLeague, @"\b(?:wsbk|sbk|world\s*superbike|worldsbk)\b",
                        RegexOptions.IgnoreCase))
                {
                    continue;
                }
                if (eventSport.Contains(sportLower) || eventLeague.Contains(sportLower) || eventTitle.Contains(sportLower))
                    continue;

                if (pattern.IsMatch(eventSport) || pattern.IsMatch(eventLeague))
                    continue;

                // Separator-insensitive fallback: fused labels like "Formula1"/"Formula2"/
                // "Formula3" (kept distinct internally) never literally appear in a real
                // league name like "Formula 1" (with a space), so a bare "F1" release
                // abbreviation had no escape hatch above and was hard rejected against its
                // own league.
                var sportCompact = RemoveSeparators(sportLower);
                if (RemoveSeparators(eventSport).Contains(sportCompact) || RemoveSeparators(eventLeague).Contains(sportCompact) || RemoveSeparators(eventTitle).Contains(sportCompact))
                    continue;

                return true;
            }
        }

        return false;
    }

    private static string RemoveSeparators(string s) => Regex.Replace(s, @"[\s\.\-]", "");

    #endregion

    /// <summary>
    /// Parsed release metadata from title.
    /// </summary>
    public class ParsedRelease
    {
        public int? Year { get; set; }
        public int? Month { get; set; }
        public int? Day { get; set; }
        public int? RoundNumber { get; set; }
        /// <summary>
        /// Game number within a playoff series ("Game 6" in
        /// "NHL SC 2026 Round 1 Game 6"). Compared against
        /// Event.EpisodeNumber for series-format sports as a hard
        /// disambiguator that doesn't depend on the round-number
        /// scheme matching across release and event.
        /// </summary>
        public int? GameNumber { get; set; }
        public string? SportPrefix { get; set; }
    }
}

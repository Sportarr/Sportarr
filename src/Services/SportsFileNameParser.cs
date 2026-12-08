using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Sportarr.Api.Services;

/// <summary>
/// Sports-specific filename parser for extracting event information from common sports file naming conventions.
/// Handles UFC, WWE, NFL, NBA, Soccer, and other sports-specific patterns.
/// </summary>
public class SportsFileNameParser
{
    /// <summary>
    /// Cap on how long one pattern may spend on one title. Several team
    /// patterns end in a group like (?:[A-Za-z]+[\.\-\s]*)+? whose inner part
    /// can match the same run of letters many different ways, so a title that
    /// never satisfies the lookahead after it makes the engine try every
    /// division of that run. Release titles come from indexers and are not
    /// ours to trust, and Parse runs on every one of them inside the RSS loop,
    /// so a single crafted title could hold a worker indefinitely. A title
    /// that hits this cap is skipped instead.
    /// </summary>
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(250);

    private readonly ILogger<SportsFileNameParser> _logger;

    // The patterns that Parse tries. Only a test gives another list.
    private readonly IReadOnlyList<SportsPattern> _patterns;

    // Memoization cache. Parse() is deterministic on its input and is
    // hit inside hot loops — RssSyncService.FindMatchingEvent calls
    // ValidateRelease once per monitored event, and each ValidateRelease
    // call re-parses the same release title. Without this cache an RSS
    // poll over N events × M releases re-runs the regex chain N×M
    // times for SAME inputs. Bounded so memory doesn't drift up
    // forever; clear-and-reset when full (~5k entries comfortably
    // covers an hour of RSS feeds for a normal install).
    private const int _parseCacheCapacity = 5000;
    private static readonly ConcurrentDictionary<string, SportsParseResult> _parseCache = new();

    // Library names from another database: "Formula 1 - S2024E10 - Round 1: Bahrain (Race)",
    // "MotoGP - S2024E12 - Qatar Airways Grand Prix of Qatar MotoGP Free Practice Nr. 1".
    // The episode number is not Sportarr's. The title must carry the match.
    // This field comes before SportsPatterns, because static fields start in text order.
    private static readonly SportsPattern LibraryNamePattern = new()
    {
        Sport = "Motorsport",
        Organization = "Formula 1",
        Pattern = new Regex(@"^(?<org>Formula[\.\-\s]*1|F1|MotoGP)\s*-\s*S\d{2,4}E\d{1,4}\s*-\s*(?:Round\s*(?<round>\d+)\s*:\s*)?(?<name>.+?)\s*(?:\((?<session>[^)]+)\))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
        OrganizationExtractor = LibraryNameOrganization,
        TitleBuilder = LibraryNameTitle,
        RoundExtractor = (match) => match.Groups["round"].Success && int.TryParse(match.Groups["round"].Value, out var r) ? r : (int?)null,
        LocationExtractor = (match) => LibraryNameLocation(match.Groups["name"].Value),
        SessionExtractor = LibraryNameSession
    };

    // Sports-specific naming patterns
    private static readonly List<SportsPattern> SportsPatterns = new()
    {
        // UFC patterns: UFC.299.2024.PPV.1080p, UFC.Fight.Night.230.2024.1080p
        new SportsPattern
        {
            Sport = "Fighting",
            Organization = "UFC",
            Pattern = new Regex(@"UFC[\.\-\s]+(?<number>\d+)[\.\-\s]+(?<year>\d{4})[\.\-\s]*(?:PPV)?", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"UFC {match.Groups["number"].Value}"
        },
        new SportsPattern
        {
            Sport = "Fighting",
            Organization = "UFC",
            Pattern = new Regex(@"UFC[\.\-\s]+Fight[\.\-\s]+Night[\.\-\s]+(?<number>\d+)(?<tail>.*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            // The fighters name the card. The hub titles many cards by the
            // fighters only, so a title without them meets the wrong card.
            TitleBuilder = (match) => $"UFC Fight Night {match.Groups["number"].Value}{FightNightFighters(match.Groups["tail"].Value)}"
        },
        // UFC with names: UFC.299.OMalley.vs.Vera.2
        new SportsPattern
        {
            Sport = "Fighting",
            Organization = "UFC",
            // A fighter name can hold an accented letter, as in Procházka. A
            // decomposed accent is a separate mark, so the groups take marks too.
            Pattern = new Regex(@"UFC[\.\-\s]+(?<number>\d+)[\.\-\s]+(?<fighter1>[\p{L}\p{M}]+)[\.\-\s]+vs?[\.\-\s]+(?<fighter2>[\p{L}\p{M}]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"UFC {match.Groups["number"].Value}: {match.Groups["fighter1"].Value} vs {match.Groups["fighter2"].Value}"
        },

        // Bellator patterns: Bellator.300.2024.1080p
        new SportsPattern
        {
            Sport = "Fighting",
            Organization = "Bellator",
            Pattern = new Regex(@"Bellator[\.\-\s]+(?<number>\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"Bellator {match.Groups["number"].Value}"
        },

        // PFL patterns: PFL.2024.Season.Week.1
        new SportsPattern
        {
            Sport = "Fighting",
            Organization = "PFL",
            Pattern = new Regex(@"PFL[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:Season[\.\-\s]+)?(?:Week[\.\-\s]+)?(?<number>\d+)?", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => match.Groups["number"].Success ? $"PFL {match.Groups["year"].Value} Week {match.Groups["number"].Value}" : $"PFL {match.Groups["year"].Value}"
        },

        // ONE Championship patterns: ONE.Championship.X.2024
        new SportsPattern
        {
            Sport = "Fighting",
            Organization = "ONE Championship",
            // Anchored, unlike the promotion patterns above it. Those all
            // demand a number or a fixed phrase after the name, but this one
            // accepts any word, so unanchored it matched the tail of an
            // unrelated word: "Silverstone Race" and "Race One" both scored
            // 90% as ONE Championship, which sent MotoGP and BSB releases
            // down the fighting path. A real release leads with the promotion.
            Pattern = new Regex(@"^ONE[\.\-\s]+(?:Championship[\.\-\s]+)?(?<name>[A-Za-z]+[\.\-\s]*[A-Za-z]*)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"ONE Championship: {match.Groups["name"].Value.Replace(".", " ").Trim()}"
        },

        // Boxing patterns: Boxing.Canelo.vs.Bivol.2024
        new SportsPattern
        {
            Sport = "Fighting",
            Organization = "Boxing",
            Pattern = new Regex(@"Boxing[\.\-\s]+(?<fighter1>[A-Za-z]+)[\.\-\s]+vs?[\.\-\s]+(?<fighter2>[A-Za-z]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{match.Groups["fighter1"].Value} vs {match.Groups["fighter2"].Value}"
        },

        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "Supercars",
            Pattern = new Regex(
                @"^Supercars?[^0-9]*(?<year>20\d{2})[\.\-\s]+(?:Round|R)[\.\-\s]*0*(?<round>[1-9][0-9]?)[\.\-\s]+(?<event>.+?)(?=[\.\-\s]+(?:2160p|1080p|720p|480p|4K|UHD|WEB|HDTV|BluRay)\b|$)",
                RegexOptions.IgnoreCase | RegexOptions.Compiled,
                PatternTimeout),
            TitleBuilder = match =>
                $"Supercars {match.Groups["year"].Value} Round{int.Parse(match.Groups["round"].Value):D2} " +
                Regex.Replace(match.Groups["event"].Value, @"[\.\-_]+", " ").Trim(),
            RoundExtractor = match => int.Parse(match.Groups["round"].Value)
        },

        new SportsPattern
        {
            Sport = "Cycling",
            Organization = "UCI World Tour",
            Pattern = new Regex(
                @"^Cycling[\.\-\s]+UCI[\.\-\s]+World[\.\-\s]+Tour[\.\-\s]+(?<year>20\d{2})[\.\-\s]+(?<event>.+?)(?=[\.\-\s]+(?:2160p|1080p|720p|480p|4K|UHD|WEB|HDTV|BluRay)\b|$)",
                RegexOptions.IgnoreCase | RegexOptions.Compiled,
                PatternTimeout),
            TitleBuilder = match => Regex.Replace(match.Groups["event"].Value, @"[\.\-_]+", " ").Trim()
        },

        new SportsPattern
        {
            Sport = "Gaelic",
            Organization = "All-Ireland Senior Football Championship",
            Pattern = new Regex(
                @"^(?<year>20\d{2})\s+GAA\s+Football\s+All\s+Ireland\s+Senior\s+Championship(?:\s+(?:Final|Semi\s+Final))?\s+(?<team1>.+?)\s+vs\s+(?<team2>.+?)(?=\s+(?:\(?RTE\d*\)?|2160p|1080p|720p|480p|4K|UHD|WEB|HDTV|BluRay)\b|$)",
                RegexOptions.IgnoreCase | RegexOptions.Compiled,
                PatternTimeout),
            TitleBuilder = match => $"{CleanTeamName(match.Groups["team1"].Value)} vs {CleanTeamName(match.Groups["team2"].Value)}"
        },

        new SportsPattern
        {
            Sport = "Handball",
            Organization = "EHF Champions League",
            Pattern = new Regex(
                @"^(?:Handball\s+)?EHF\s+Champions(?:h(?:ip)?)?\s+League\s+(?<year>20\d{2})\s+(?<team1>.+?)\s+vs\s+(?<team2>.+?)\s+(?<day>0?[1-9]|[12][0-9]|3[01])\s+(?<month>0?[1-9]|1[0-2])",
                RegexOptions.IgnoreCase | RegexOptions.Compiled,
                PatternTimeout),
            TitleBuilder = match => $"{CleanTeamName(match.Groups["team1"].Value)} vs {CleanTeamName(match.Groups["team2"].Value)}"
        },

        new SportsPattern
        {
            Sport = "Wintersports",
            Organization = "World Mens Curling Championship",
            Pattern = new Regex(
                @"^Curling\s+World\s+Championships?(?:\s+Final)?\s+(?<year>20\d{2})(?:\s+(?:Semi\s+Final|Round\s+Robin|RR))?\s+(?<team1>.+?)\s+vs\s+(?<team2>.+?)(?:\s+(?:Round\s+Robin|RR))?\s+(?<day>0?[1-9]|[12][0-9]|3[01])\s+(?<month>0?[1-9]|1[0-2])",
                RegexOptions.IgnoreCase | RegexOptions.Compiled,
                PatternTimeout),
            TitleBuilder = match => $"{CleanTeamName(match.Groups["team1"].Value)} vs {CleanTeamName(match.Groups["team2"].Value)}"
        },

        new SportsPattern
        {
            Sport = "Cricket",
            Organization = "Australian Big Bash League",
            Pattern = new Regex(
                @"^(?<event>(?:M(?<round>\d{1,3})|Final)[\.\-\s]+.+?[\.\-\s]+BBL[\.\-\s]+(?<year>20\d{2})(?:[\.\-\s]+\d{2})?.*?)(?=[\.\-\s]+(?:2160p|1080p|720p|480p|4K|UHD|WEB|HDTV|BluRay)\b|$)",
                RegexOptions.IgnoreCase | RegexOptions.Compiled,
                PatternTimeout),
            TitleBuilder = match => Regex.Replace(match.Groups["event"].Value, @"[\.\-_]+", " ").Trim(),
            RoundExtractor = match => int.TryParse(match.Groups["round"].Value, out var round) ? round : null
        },

        // WWE patterns: WWE.Raw.2024.01.15, WWE.SmackDown.2024.01.12, WWE.NXT.2024.01.16
        new SportsPattern
        {
            Sport = "Wrestling",
            Organization = "WWE",
            Pattern = new Regex(@"WWE[\.\-\s]+(?<show>Raw|SmackDown|NXT|Main[\.\-\s]*Event)[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?<month>\d{2})[\.\-\s]+(?<day>\d{2})", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"WWE {match.Groups["show"].Value.Replace(".", " ")} {match.Groups["year"].Value}-{match.Groups["month"].Value}-{match.Groups["day"].Value}"
        },
        // WWE PPV: WWE.WrestleMania.40.2024
        new SportsPattern
        {
            Sport = "Wrestling",
            Organization = "WWE",
            Pattern = new Regex(@"WWE[\.\-\s]+(?<ppv>WrestleMania|Royal[\.\-\s]*Rumble|SummerSlam|Survivor[\.\-\s]*Series|Money[\.\-\s]*in[\.\-\s]*the[\.\-\s]*Bank|Hell[\.\-\s]*in[\.\-\s]*a[\.\-\s]*Cell|Elimination[\.\-\s]*Chamber|Backlash|Clash[\.\-\s]*at[\.\-\s]*the[\.\-\s]*Castle|Night[\.\-\s]*of[\.\-\s]*Champions)[\.\-\s]*(?<number>\d*)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => match.Groups["number"].Success && match.Groups["number"].Value.Length > 0
                ? $"WWE {match.Groups["ppv"].Value.Replace(".", " ")} {match.Groups["number"].Value}"
                : $"WWE {match.Groups["ppv"].Value.Replace(".", " ")}"
        },

        // AEW patterns: AEW.Dynamite.2024.01.17, AEW.Collision.2024.01.13
        new SportsPattern
        {
            Sport = "Wrestling",
            Organization = "AEW",
            Pattern = new Regex(@"AEW[\.\-\s]+(?<show>Dynamite|Rampage|Collision|Dark|Elevation)[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?<month>\d{2})[\.\-\s]+(?<day>\d{2})", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"AEW {match.Groups["show"].Value} {match.Groups["year"].Value}-{match.Groups["month"].Value}-{match.Groups["day"].Value}"
        },
        // AEW PPV: AEW.All.Out.2024
        new SportsPattern
        {
            Sport = "Wrestling",
            Organization = "AEW",
            Pattern = new Regex(@"AEW[\.\-\s]+(?<ppv>Double[\.\-\s]*or[\.\-\s]*Nothing|All[\.\-\s]*Out|All[\.\-\s]*In|Full[\.\-\s]*Gear|Revolution|Dynasty|Forbidden[\.\-\s]*Door|Worlds[\.\-\s]*End)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"AEW {match.Groups["ppv"].Value.Replace(".", " ")}"
        },

        // NFL patterns: NFL.2024.Week.10.Patriots.vs.Jets or NFL.2024.Week.10.Kansas.City.Chiefs.vs.Tampa.Bay.Buccaneers
        // Team names can be 1-3 words (e.g., "Patriots", "Green Bay Packers", "Kansas City Chiefs")
        new SportsPattern
        {
            Sport = "American Football",
            Organization = "NFL",
            Pattern = new Regex(@"NFL[\.\-\s]+(?<year>\d{4})[\.\-\s]+Week[\.\-\s]+(?<week>\d+)[\.\-\s]+(?<team1>(?:[A-Za-z]+[\.\-\s]+){1,3})(?:vs?|@)[\.\-\s]+(?<team2>(?:[A-Za-z]+[\.\-\s]*)+?)(?=[\.\-\s]+\d{3,4}p|[\.\-\s]+(?:WEB|HDTV|BluRay)|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"NFL Week {match.Groups["week"].Value}: {CleanTeamName(match.Groups["team1"].Value)} vs {CleanTeamName(match.Groups["team2"].Value)}"
        },
        new SportsPattern
        {
            Sport = "American Football",
            Organization = "NFL",
            Pattern = new Regex(@"NFL[\.\-\s]+Super[\.\-\s]+Bowl[\.\-\s]+(?<number>[LXVI]+|\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"NFL Super Bowl {match.Groups["number"].Value}"
        },

        // NBA patterns: NBA.2024.01.15.Lakers.vs.Celtics or NBA.2024.03.12.Indiana.Pacers.Vs.Oklahoma.City.Thunder
        // Team names can be 1-3 words (e.g., "Lakers", "Trail Blazers", "Oklahoma City Thunder")
        new SportsPattern
        {
            Sport = "Basketball",
            Organization = "NBA",
            Pattern = new Regex(@"NBA[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?<month>\d{2})[\.\-\s]+(?<day>\d{2})[\.\-\s]+(?<team1>(?:[A-Za-z]+[\.\-\s]+){1,3})(?:vs?|@)[\.\-\s]+(?<team2>(?:[A-Za-z]+[\.\-\s]*)+?)(?=[\.\-\s]+\d{3,4}p|[\.\-\s]+(?:WEB|HDTV|BluRay)|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"NBA {match.Groups["year"].Value}-{match.Groups["month"].Value}-{match.Groups["day"].Value}: {CleanTeamName(match.Groups["team1"].Value)} vs {CleanTeamName(match.Groups["team2"].Value)}"
        },
        new SportsPattern
        {
            Sport = "Basketball",
            Organization = "NBA",
            Pattern = new Regex(@"NBA[\.\-\s]+(?<team1>(?:[A-Za-z]+[\.\-\s]+){1,3})(?:vs?|@)[\.\-\s]+(?<team2>(?:[A-Za-z]+[\.\-\s]+){1,3})(?<year>\d{4})[\.\-\s]+(?<month>\d{2})[\.\-\s]+(?<day>\d{2})", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"NBA {match.Groups["year"].Value}-{match.Groups["month"].Value}-{match.Groups["day"].Value}: {CleanTeamName(match.Groups["team1"].Value)} vs {CleanTeamName(match.Groups["team2"].Value)}"
        },

        // NHL patterns: NHL.2024.01.15.Bruins.vs.Canadiens or NHL.2024.01.15.Tampa.Bay.Lightning.vs.Toronto.Maple.Leafs
        // Team names can be 1-3 words
        new SportsPattern
        {
            Sport = "Ice Hockey",
            Organization = "NHL",
            Pattern = new Regex(@"NHL[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?<month>\d{2})[\.\-\s]+(?<day>\d{2})[\.\-\s]+(?<team1>(?:[A-Za-z]+[\.\-\s]+){1,3})(?:vs?|@)[\.\-\s]+(?<team2>(?:[A-Za-z]+[\.\-\s]*)+?)(?=[\.\-\s]+\d{3,4}p|[\.\-\s]+(?:WEB|HDTV|BluRay)|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"NHL {match.Groups["year"].Value}-{match.Groups["month"].Value}-{match.Groups["day"].Value}: {CleanTeamName(match.Groups["team1"].Value)} vs {CleanTeamName(match.Groups["team2"].Value)}"
        },

        // MLB patterns: MLB.2024.04.15.Yankees.vs.Red.Sox
        new SportsPattern
        {
            Sport = "Baseball",
            Organization = "MLB",
            // A club name runs to three words (Boston Red Sox, Toronto Blue
            // Jays). Capped at two, those names failed this pattern and the
            // file fell to the generic parser, whose title carried the raw
            // dotted name and matched nothing. The second club has no "vs"
            // to end it, so it ends at one of the thirty club nicknames. A
            // name outside that list grows a word at a time until a quality,
            // source, broadcaster or event id token follows, the boundary
            // the NBA and NHL patterns use, and takes up to three words when
            // none is in reach.
            Pattern = new Regex(@"MLB[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?<month>\d{2})[\.\-\s]+(?<day>\d{2})[\.\-\s]+(?<team1>[A-Za-z]+(?:[\.\-\s]+(?!(?:vs?|@)\b)[A-Za-z]+){0,2})[\.\-\s]+(?:vs?|@)[\.\-\s]+(?:(?<team2>(?:[A-Za-z]+[\.\-\s]+){0,2}?(?:Angels|Astros|Athletics|Jays|Braves|Brewers|Cardinals|Cubs|Diamondbacks|Dbacks|Dodgers|Giants|Guardians|Mariners|Marlins|Mets|Nationals|Nats|Orioles|Padres|Phillies|Pirates|Rangers|Rays|Reds|Sox|Rockies|Royals|Tigers|Twins|Yankees))\b|(?<team2>(?:[A-Za-z]+[\.\-\s]*){1,3}?)(?=[\.\-\s]*(?:\d{3,4}p|WEB|HDTV|BluRay|ESPN|FOX|FS1|MASN|NESN|SNY|TSN|MLBTV|MLB|TV|PROPER|REPACK|iNTERNAL|ev-\d)|$)|(?<team2>(?:[A-Za-z]+[\.\-\s]*){1,3}))", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"MLB {match.Groups["year"].Value}-{match.Groups["month"].Value}-{match.Groups["day"].Value}: {CleanTeamName(match.Groups["team1"].Value)} vs {CleanTeamName(match.Groups["team2"].Value)}"
        },

        // Soccer/Football patterns
        new SportsPattern
        {
            Sport = "Soccer",
            Organization = "American Major League Soccer",
            Pattern = new Regex(
                @"^(?:MLS|(?:American[\.\-\s]+)?Major[\.\-\s]+League[\.\-\s]+Soccer)[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?<month>\d{2})[\.\-\s]+(?<day>\d{2})[\.\-\s]+(?<team1>.+?)[\.\s]+vs\.?[\.\s]+(?<team2>.+?)(?=[\.\-\s]+(?:(?:2160|1080|720|480)p(?:\d{2,3}(?:fps)?)?|4K|UHD|XviD|WEB(?:Rip|-DL)?|HDTV|BluRay|FS1|PROPER|REPACK|iNTERNAL|[hx]\.?26[45])\b|$)",
                RegexOptions.IgnoreCase | RegexOptions.Compiled,
                PatternTimeout),
            TitleBuilder = match =>
                $"{CleanTeamName(match.Groups["team1"].Value)} vs {CleanTeamName(match.Groups["team2"].Value)}"
        },
        // Premier League: EPL.2024.Matchday.20.Arsenal.vs.Liverpool
        new SportsPattern
        {
            Sport = "Soccer",
            Organization = "Premier League",
            Pattern = new Regex(@"(?:EPL|Premier[\.\-\s]*League)[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:Matchday|Week|Round)[\.\-\s]+(?<round>\d+)[\.\-\s]+(?<team1>[A-Za-z]+(?:[\.\-\s]+[A-Za-z]+)?)[\.\-\s]+(?:vs?|@)[\.\-\s]+(?<team2>[A-Za-z]+(?:[\.\-\s]+[A-Za-z]+)?)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"Premier League Matchday {match.Groups["round"].Value}: {match.Groups["team1"].Value.Replace(".", " ")} vs {match.Groups["team2"].Value.Replace(".", " ")}"
        },
        // Champions League: UCL.2024.Round.of.16.Real.Madrid.vs.Liverpool
        new SportsPattern
        {
            Sport = "Soccer",
            Organization = "Champions League",
            Pattern = new Regex(@"(?:UCL|UEFA[\.\-\s]*Champions[\.\-\s]*League)[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?<round>[A-Za-z]+[\.\-\s]+(?:of[\.\-\s]+)?\d*|Group[\.\-\s]+[A-H]|Final|Semi[\.\-\s]*Final|Quarter[\.\-\s]*Final)[\.\-\s]+(?<team1>[A-Za-z]+(?:[\.\-\s]+[A-Za-z]+)?)[\.\-\s]+(?:vs?|@)[\.\-\s]+(?<team2>[A-Za-z]+(?:[\.\-\s]+[A-Za-z]+)?)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"Champions League {match.Groups["round"].Value.Replace(".", " ")}: {match.Groups["team1"].Value.Replace(".", " ")} vs {match.Groups["team2"].Value.Replace(".", " ")}"
        },
        new SportsPattern
        {
            Sport = "Soccer",
            Organization = "NWSL",
            Pattern = new Regex(
                @"^NWSL[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?<month>\d{2})[\.\-\s]+(?<day>\d{2})[\.\-\s]+(?<team1>.+?)[\.\s]+vs\.?[\.\s]+(?<team2>.+?)(?=[\.\-\s]+(?:2160p|1080p|720p|480p|XviD|WEB|HDTV|BluRay)\b|$)",
                RegexOptions.IgnoreCase | RegexOptions.Compiled,
                PatternTimeout),
            TitleBuilder = match =>
                $"{CleanTeamName(match.Groups["team1"].Value)} vs {CleanTeamName(match.Groups["team2"].Value)}"
        },
        // Generic soccer: Soccer.Team1.vs.Team2.2024.01.15
        new SportsPattern
        {
            Sport = "Soccer",
            Organization = null,
            Pattern = new Regex(@"(?:Soccer|Football)[\.\-\s]+(?<team1>[A-Za-z]+(?:[\.\-\s]+[A-Za-z]+)?)[\.\-\s]+(?:vs?|@)[\.\-\s]+(?<team2>[A-Za-z]+(?:[\.\-\s]+[A-Za-z]+)?)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{match.Groups["team1"].Value.Replace(".", " ")} vs {match.Groups["team2"].Value.Replace(".", " ")}"
        },

        // BTCC: BTCC.2026.Round03.Donington.Park.Race.Three
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "BTCC",
            Pattern = new Regex(@"^BTCC[\.\-\s]+(?<year>\d{4})[\.\-\s]+Round[\.\-\s]*0*(?<round>\d{1,2})[\.\-\s]+(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z0-9]+)*?)(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|DD[25P]|ITVX|Multi|English)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = match => CleanLocationName(match.Groups["name"].Value),
            RoundExtractor = match => int.TryParse(match.Groups["round"].Value, out var round) ? round : null,
            SessionExtractor = match => DetectMotorsportSession(match.Groups["name"].Value)
        },

        // MUST come before the release patterns below. They need a year after the series name.
        LibraryNamePattern,

        // F1 Academy: F1.Academy.2026.China.Grand.Prix.Practice, Formula1.Academy.2026.Round03.Miami
        // MUST come before F1 pattern to prevent F1 Academy releases matching as Formula 1
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "F1 Academy",
            Pattern = new Regex(@"(?:F1[\.\-\s]*Academy|Formula[\.\-\s]*1[\.\-\s]*Academy|Formula[\.\-\s]*One[\.\-\s]*Academy|\bFormel[\.\-\s]*1[\.\-\s]*Academy)[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:Round[\.\-\s]*(?<round>\d+)[\.\-\s]*)?(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z]+)*?)(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|DD[25P]|SKY|F1TV|F1LIVE|STAR|ESPN|TSN|Multi|English|French|German)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => match.Groups["round"].Success
                ? $"F1 Academy {match.Groups["year"].Value} Round {match.Groups["round"].Value}: {match.Groups["name"].Value.Replace(".", " ")} GP"
                : $"F1 Academy {match.Groups["year"].Value} {match.Groups["name"].Value.Replace(".", " ")} GP",
            RoundExtractor = (match) => match.Groups["round"].Success && int.TryParse(match.Groups["round"].Value, out var r) ? r : (int?)null,
            SessionExtractor = (match) => DetectMotorsportSession(match.Groups["name"].Value)
        },

        // F1/Motorsport patterns: F1.2024.Round.05.Chinese.GP, Formula.1.2024.Monaco.Grand.Prix, Formula1.2025.Round08.Monaco
        // Name capture grabs all words until quality/source markers (SKY, F1TV, 1080p, WEB, etc.)
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "Formula 1",
            Pattern = new Regex(@"(?:F1|Formula[\.\-\s]*1|Formula[\.\-\s]*One|\bFormel[\.\-\s]*1)[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:Round[\.\-\s]*(?<round>\d+)[\.\-\s]*)?(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z]+)*?)(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|DD[25P]|SKY|F1TV|F1LIVE|STAR|ESPN|TSN|Multi|English|French|German)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => match.Groups["round"].Success
                ? $"F1 {match.Groups["year"].Value} Round {match.Groups["round"].Value}: {match.Groups["name"].Value.Replace(".", " ")} GP"
                : $"F1 {match.Groups["year"].Value} {match.Groups["name"].Value.Replace(".", " ")} GP",
            RoundExtractor = (match) => match.Groups["round"].Success && int.TryParse(match.Groups["round"].Value, out var r) ? r : (int?)null,
            LocationExtractor = (match) => CleanLocationName(match.Groups["name"].Value),
            SessionExtractor = (match) => DetectMotorsportSession(match.Groups["name"].Value)
        },

        // NASCAR patterns: NASCAR.2024.Daytona.500
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "NASCAR",
            Pattern = new Regex(@"NASCAR[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z0-9]+)*?)(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|SKY|Multi|English)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"NASCAR {match.Groups["year"].Value} {match.Groups["name"].Value.Replace(".", " ")}",
            SessionExtractor = (match) => DetectMotorsportSession(match.Groups["name"].Value)
        },

        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "AMA Supercross",
            Pattern = new Regex(@"^(?<year>\d{4})[\.\-\s]+AMA[\.\-\s]+Supercross[\.\-\s]+(?:Round|Rd|R)[\.\-\s]*0*(?<round>\d{1,2})[\.\-\s]+(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z0-9]+)*?)(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|DD[25P]|Multi|English)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = match => CleanLocationName(match.Groups["name"].Value),
            RoundExtractor = match => int.TryParse(match.Groups["round"].Value, out var round) ? round : null,
            LocationExtractor = match => CleanLocationName(match.Groups["name"].Value)
        },

        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "IMSA SportsCar Championship",
            Pattern = new Regex(@"^IMSA(?:[\.\-\s]+SportsCar[\.\-\s]+Championship)?[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:Round|R)[\.\-\s]*0*(?<round>\d+)[\.\-\s]+(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z0-9]+)*?)(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|DD[25P]|Multi|English)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = match => CleanLocationName(match.Groups["name"].Value),
            RoundExtractor = match => int.TryParse(match.Groups["round"].Value, out var round) ? round : null,
            LocationExtractor = match => CleanLocationName(match.Groups["name"].Value),
            SessionExtractor = match => DetectMotorsportSession(match.Groups["name"].Value)
        },

        // Formula E: formula.e.2026.round.03.miami.e.prix, Formula.E.2026.Round04.Jeddah.E.Prix
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "Formula E",
            Pattern = new Regex(@"(?:Formula|\bFormel)[\.\-\s]+E[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:Round[\.\-\s]*(?<round>\d+)[\.\-\s]*)?(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z]+)*?)[\.\-\s]+E[\.\-\s]+Prix", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{CleanLocationName(match.Groups["name"].Value)} E Prix",
            RoundExtractor = (match) => match.Groups["round"].Success && int.TryParse(match.Groups["round"].Value, out var r) ? r : (int?)null,
            LocationExtractor = (match) => CleanLocationName(match.Groups["name"].Value),
            SessionExtractor = (match) => DetectMotorsportSession(match.Groups["name"].Value)
        },
        // Formula E without "E Prix" suffix: Formula.E.2026.Round03.Miami.Race
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "Formula E",
            Pattern = new Regex(@"(?:Formula|\bFormel)[\.\-\s]+E[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:Round[\.\-\s]*(?<round>\d+)[\.\-\s]*)?(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z0-9]+)*?)(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|SKY|Multi|English)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{CleanLocationName(match.Groups["name"].Value)} E Prix",
            RoundExtractor = (match) => match.Groups["round"].Success && int.TryParse(match.Groups["round"].Value, out var r) ? r : (int?)null,
            LocationExtractor = (match) => CleanLocationName(match.Groups["name"].Value),
            SessionExtractor = (match) => DetectMotorsportSession(match.Groups["name"].Value)
        },

        // MotoGP: MotoGP.2026.Thailand.Race.1080p, MotoGP.2025.Round01.Qatar.Qualifying, MotoGP.2025.Round.01.Qatar
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "MotoGP",
            Pattern = new Regex(@"MotoGP[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:Round[\.\-\s]*(?<round>\d+)[\.\-\s]*)?(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z0-9]+)*?)(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|SKY|Multi|English)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{CleanLocationName(match.Groups["name"].Value)} Grand Prix",
            RoundExtractor = (match) => match.Groups["round"].Success && int.TryParse(match.Groups["round"].Value, out var r) ? r : (int?)null,
            LocationExtractor = (match) => CleanLocationName(match.Groups["name"].Value),
            SessionExtractor = (match) => DetectMotorsportSession(match.Groups["name"].Value)
        },

        // British Superbike: BSB.2026.Round01.Oulton.Park.Race.One
        // Placed before the Moto patterns because nothing else claims BSB.
        // Round counts run past nine, so the round group takes one or two
        // digits and tolerates the padded Round01 form releases use.
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "BSB",
            Pattern = new Regex(@"\bBSB[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:Round[\.\-\s]*(?<round>\d{1,2})[\.\-\s]*)?(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z0-9]+)*?)(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|DD[25P]|TNT|SKY|Multi|English)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => match.Groups["round"].Success
                ? $"BSB {match.Groups["year"].Value} Round {match.Groups["round"].Value}: {CleanLocationName(match.Groups["name"].Value)}"
                : $"BSB {match.Groups["year"].Value} {CleanLocationName(match.Groups["name"].Value)}",
            RoundExtractor = (match) => match.Groups["round"].Success && int.TryParse(match.Groups["round"].Value, out var r) ? r : (int?)null,
            LocationExtractor = (match) => CleanLocationName(match.Groups["name"].Value),
            SessionExtractor = (match) => DetectMotorsportSession(match.Groups["name"].Value)
        },

        // Moto2: Moto2.2026.Round04.Jeddah.Race, Moto2.2026.Thailand
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "Moto2",
            Pattern = new Regex(@"Moto2[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:Round[\.\-\s]*(?<round>\d+)[\.\-\s]*)?(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z0-9]+)*?)(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|SKY|Multi|English)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{CleanLocationName(match.Groups["name"].Value)} Grand Prix",
            RoundExtractor = (match) => match.Groups["round"].Success && int.TryParse(match.Groups["round"].Value, out var r) ? r : (int?)null,
            LocationExtractor = (match) => CleanLocationName(match.Groups["name"].Value),
            SessionExtractor = (match) => DetectMotorsportSession(match.Groups["name"].Value)
        },

        // Moto3: Moto3.2026.Round04.Jeddah.Race
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "Moto3",
            Pattern = new Regex(@"Moto3[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:Round[\.\-\s]*(?<round>\d+)[\.\-\s]*)?(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z0-9]+)*?)(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|SKY|Multi|English)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{CleanLocationName(match.Groups["name"].Value)} Grand Prix",
            RoundExtractor = (match) => match.Groups["round"].Success && int.TryParse(match.Groups["round"].Value, out var r) ? r : (int?)null,
            LocationExtractor = (match) => CleanLocationName(match.Groups["name"].Value),
            SessionExtractor = (match) => DetectMotorsportSession(match.Groups["name"].Value)
        },

        // Formula 2: Formula.2.2026.Round03.Bahrain.Sprint or F2.2026.Round.03.Bahrain
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "Formula 2",
            Pattern = new Regex(@"(?:Formula[\.\-\s]+2|\bFormel[\.\-\s]+2|F2)[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:Round[\.\-\s]*(?<round>\d+)[\.\-\s]*)?(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z0-9]+)*?)(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|SKY|Multi|English)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{CleanLocationName(match.Groups["name"].Value)} Grand Prix",
            RoundExtractor = (match) => match.Groups["round"].Success && int.TryParse(match.Groups["round"].Value, out var r) ? r : (int?)null,
            LocationExtractor = (match) => CleanLocationName(match.Groups["name"].Value),
            SessionExtractor = (match) => DetectMotorsportSession(match.Groups["name"].Value)
        },

        // Formula 3: Formula.3.2026.Round03.Bahrain.Sprint or F3.2026.Round.03.Bahrain
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "Formula 3",
            Pattern = new Regex(@"(?:Formula[\.\-\s]+3|\bFormel[\.\-\s]+3|F3)[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:Round[\.\-\s]*(?<round>\d+)[\.\-\s]*)?(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z0-9]+)*?)(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|SKY|Multi|English)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{CleanLocationName(match.Groups["name"].Value)} Grand Prix",
            RoundExtractor = (match) => match.Groups["round"].Success && int.TryParse(match.Groups["round"].Value, out var r) ? r : (int?)null,
            LocationExtractor = (match) => CleanLocationName(match.Groups["name"].Value),
            SessionExtractor = (match) => DetectMotorsportSession(match.Groups["name"].Value)
        },

        // IndyCar: IndyCar.Series.2025.Round03.Long.Beach.Qualifying, IndyCar.2026.Round.03.Long.Beach
        // Pattern A: handles Series/NTT prefix, Round or Race keyword
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "IndyCar",
            Pattern = new Regex(@"IndyCar[\.\-\s]+(?:(?:Series|NTT)[\.\-\s]+)*(?<year>\d{4})[\.\-\s]+(?:(?:Round|Race)[\.\-\s]*(?<round>\d+)[\.\-\s]*)?(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z0-9]+)*?)(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|SKY|Multi|English)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{CleanLocationName(match.Groups["name"].Value)}",
            RoundExtractor = (match) => match.Groups["round"].Success && int.TryParse(match.Groups["round"].Value, out var r) ? r : (int?)null,
            LocationExtractor = (match) => CleanLocationName(match.Groups["name"].Value),
            SessionExtractor = (match) => DetectMotorsportSession(match.Groups["name"].Value)
        },
        // IndyCar Pattern B: "IndyCar NTT 2025 Iowa Race 12 07" — race number comes after location
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "IndyCar",
            Pattern = new Regex(@"IndyCar[\.\-\s]+(?:NTT[\.\-\s]+)?(?<year>\d{4})[\.\-\s]+(?<location>[A-Za-z]+(?:[\.\-\s]+[A-Za-z]+)?)[\.\-\s]+Race[\.\-\s]*(?<round>\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{CleanLocationName(match.Groups["location"].Value)}",
            RoundExtractor = (match) => match.Groups["round"].Success && int.TryParse(match.Groups["round"].Value, out var r) ? r : (int?)null,
            LocationExtractor = (match) => CleanLocationName(match.Groups["location"].Value),
            SessionExtractor = (_) => "Race"
        },

        // WSBK (World Superbike): WSBK.2026.Round03.Phillip.Island.Race
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "WSBK",
            Pattern = new Regex(@"WSBK[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:Round[\.\-\s]*(?<round>\d+)[\.\-\s]*)?(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z0-9]+)*?)(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|SKY|Multi|English)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{CleanLocationName(match.Groups["name"].Value)}",
            RoundExtractor = (match) => match.Groups["round"].Success && int.TryParse(match.Groups["round"].Value, out var r) ? r : (int?)null,
            LocationExtractor = (match) => CleanLocationName(match.Groups["name"].Value),
            SessionExtractor = (match) => DetectMotorsportSession(match.Groups["name"].Value)
        },

        // WRC (World Rally Championship): WRC.2026.Round03.Monte.Carlo
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "WRC",
            Pattern = new Regex(@"WRC[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:Round[\.\-\s]*(?<round>\d+)[\.\-\s]*)?(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z0-9]+)*?)(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|SKY|Multi|English)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"Rally {CleanLocationName(match.Groups["name"].Value)}",
            RoundExtractor = (match) => match.Groups["round"].Success && int.TryParse(match.Groups["round"].Value, out var r) ? r : (int?)null,
            LocationExtractor = (match) => CleanLocationName(match.Groups["name"].Value),
            SessionExtractor = (match) => DetectMotorsportSession(match.Groups["name"].Value)
        },

        // WRC rally-name-first, with an optional special stage:
        // WRC.Rallye.Monte-Carlo.2026.SS5. TheSportsDB lists each stage as
        // its own event named "WRC <rally> SS<n>" (issue #102).
        new SportsPattern
        {
            Sport = "Motorsport",
            Organization = "WRC",
            Pattern = new Regex(@"WRC[\.\-\s]+(?<name>[A-Za-z]+(?:[\.\-\s]+[A-Za-z]+)*?)[\.\-\s]+(?<year>\d{4})(?:[\.\-\s]+SS(?<stage>\d{1,2}))?(?=[\.\-\s]+(?:\d{3,4}p|WEB|HDTV|BluRay|BDRip|[hx]\.?26[45]|HEVC|AAC|DTS|SKY|Multi|English)\b|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => match.Groups["stage"].Success
                ? $"WRC {CleanLocationName(match.Groups["name"].Value)} SS{int.Parse(match.Groups["stage"].Value)}"
                : $"WRC {CleanLocationName(match.Groups["name"].Value)}",
            LocationExtractor = (match) => CleanLocationName(match.Groups["name"].Value)
        },

        // NFL alternate formats: DD-MM-YYYY date, Playoffs/Divisional context words
        // Handles: "NFL 17-01-2026 AFC Divisional Buffalo Bills vs Denver Broncos"
        new SportsPattern
        {
            Sport = "American Football",
            Organization = "NFL",
            Pattern = new Regex(@"NFL[\.\-\s]+(?<day>\d{2})[\.\-\s]+(?<month>\d{2})[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:(?:AFC|NFC|Super[\.\-\s]+Bowl|Divisional|Wild[\.\-\s]+Card|Playoffs?|Championship|Condensed[\.\-\s]+Game)[\.\-\s]+)*(?<team1>(?:[A-Za-z]+[\.\-\s]+){1,3})(?:vs?\.?|@)[\.\-\s]+(?<team2>(?:[A-Za-z]+[\.\-\s]*)+?)(?=[\.\-\s]+\d{3,4}p|[\.\-\s]+(?:WEB|HDTV|BluRay)|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{CleanTeamName(match.Groups["team1"].Value)} vs {CleanTeamName(match.Groups["team2"].Value)}"
        },
        // Handles: "NFL Playoffs 2026 Steelers vs Texans Condensed Game 12 01"
        new SportsPattern
        {
            Sport = "American Football",
            Organization = "NFL",
            Pattern = new Regex(@"NFL[\.\-\s]+(?:Playoffs?|Wild[\.\-\s]+Card|Divisional|Championship|Super[\.\-\s]+Bowl)[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?<team1>(?:[A-Za-z]+[\.\-\s]+){1,3})(?:vs?\.?|@)[\.\-\s]+(?<team2>(?:[A-Za-z]+[\.\-\s]*)+?)(?=[\.\-\s]+\d{3,4}p|[\.\-\s]+(?:WEB|HDTV|BluRay|Condensed)|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{CleanTeamName(match.Groups["team1"].Value)} vs {CleanTeamName(match.Groups["team2"].Value)}"
        },

        // NBA alternate formats: RS notation, season spans, DD MM date, YYYYMMDD compact
        // Handles: "NBA RS 2026 Charlotte Hornets vs Denver Nuggets 18 01"
        //          "NBA 2025 2026 RS 15 01 2026 OKC @ Houston Rockets"
        //          "NNBA RS 2026 Boston Celtics vs Atlanta Hawks 17 01" (typo prefix)
        new SportsPattern
        {
            Sport = "Basketball",
            Organization = "NBA",
            Pattern = new Regex(@"N+BA[\.\-\s]+(?:\d{4}[\.\-\s]+)?(?:RS|PS|PO)?[\.\-\s]*(?<year>\d{4})[\.\-\s]+(?<team1>(?:[A-Za-z]+[\.\-\s]+){1,3})(?:vs?\.?|@)[\.\-\s]+(?<team2>(?:[A-Za-z]+[\.\-\s]*)+?)(?=[\.\-\s]+\d{1,2}[\.\-\s]+\d{1,2}[\s\.\-]|[\.\-\s]+\d{3,4}p|[\.\-\s]+(?:WEB|HDTV|BluRay)|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{CleanTeamName(match.Groups["team1"].Value)} vs {CleanTeamName(match.Groups["team2"].Value)}"
        },
        // Handles: "NBA_20260119_UTA @ SAS_1080p60" (YYYYMMDD compact + abbreviations)
        new SportsPattern
        {
            Sport = "Basketball",
            Organization = "NBA",
            Pattern = new Regex(@"NBA[\.\-\s_]+(?<year>\d{4})(?<month>\d{2})(?<day>\d{2})[\.\-\s_]+(?<team1>[A-Za-z]{2,4})[\s_]*(?:@|vs?)[\s_]*(?<team2>[A-Za-z]{2,4})", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{match.Groups["team1"].Value.ToUpper()} vs {match.Groups["team2"].Value.ToUpper()}"
        },

        // NHL alternate formats: DD-MM-YYYY, RS notation, no "vs" separator
        // Handles: "NHL 20-01-2026 RS Ottawa Senators vs. Columbus Blue Jackets"
        //          "NHL 15-01-2026 RS Calgary Flames vs. Chicago Blackhawks"
        new SportsPattern
        {
            Sport = "Ice Hockey",
            Organization = "NHL",
            Pattern = new Regex(@"NHL[\.\-\s]+(?:RS|PS|PO)?[\.\-\s]*(?<day>\d{2})[\.\-\s]+(?<month>\d{2})[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?<team1>(?:[A-Za-z]+\.?[\.\-\s]+){1,3})(?:vs?\.?|@)[\.\-\s]+(?<team2>(?:[A-Za-z]+\.?[\.\-\s]*)+?)(?=[\.\-\s]+\d{3,4}p|[\.\-\s]+(?:WEB|HDTV|BluRay|720|1080)|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{CleanTeamName(match.Groups["team1"].Value)} vs {CleanTeamName(match.Groups["team2"].Value)}"
        },
        // Handles: "NHL RS 2026 Columbus Blue Jackets Pittsburgh Penguins 17 01" (no vs separator)
        new SportsPattern
        {
            Sport = "Ice Hockey",
            Organization = "NHL",
            Pattern = new Regex(@"NHL[\.\-\s]+(?:RS|PS|PO)[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?<team1>(?:[A-Za-z]+[\.\-\s]+){1,4}?)(?<team2>(?:[A-Za-z]+[\.\-\s]+){1,3})(?<day>\d{2})[\.\-\s]+(?<month>\d{2})", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{CleanTeamName(match.Groups["team1"].Value)} vs {CleanTeamName(match.Groups["team2"].Value)}"
        },
        // Handles: "NHL-2026-01-06_FLA@TOR_TNT" (compact date + abbreviations)
        new SportsPattern
        {
            Sport = "Ice Hockey",
            Organization = "NHL",
            Pattern = new Regex(@"NHL[\.\-\s_]+(?<year>\d{4})[\.\-\s_]+(?<month>\d{2})[\.\-\s_]+(?<day>\d{2})[\.\-\s_]+(?<team1>[A-Za-z]{2,4})[\s_]*@[\s_]*(?<team2>[A-Za-z]{2,4})", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => $"{match.Groups["team1"].Value.ToUpper()} vs {match.Groups["team2"].Value.ToUpper()}"
        },

        // Tennis patterns: Tennis.Australian.Open.2024.Final
        new SportsPattern
        {
            Sport = "Tennis",
            Organization = null,
            Pattern = new Regex(@"Tennis[\.\-\s]+(?<tournament>Australian[\.\-\s]+Open|French[\.\-\s]+Open|Wimbledon|US[\.\-\s]+Open|ATP[\.\-\s]+\d+)[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?<round>Final|Semi[\.\-\s]*Final|Quarter[\.\-\s]*Final|Round[\.\-\s]+\d+)?", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => match.Groups["round"].Success
                ? $"{match.Groups["tournament"].Value.Replace(".", " ")} {match.Groups["year"].Value} {match.Groups["round"].Value.Replace(".", " ")}"
                : $"{match.Groups["tournament"].Value.Replace(".", " ")} {match.Groups["year"].Value}"
        },

        // Golf patterns: Golf.PGA.Masters.2024.Round.4
        new SportsPattern
        {
            Sport = "Golf",
            Organization = "PGA",
            Pattern = new Regex(@"Golf[\.\-\s]+(?:PGA[\.\-\s]+)?(?<tournament>Masters|US[\.\-\s]+Open|Open[\.\-\s]+Championship|PGA[\.\-\s]+Championship|Ryder[\.\-\s]+Cup)[\.\-\s]+(?<year>\d{4})[\.\-\s]+(?:Round[\.\-\s]+(?<round>\d+))?", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout),
            TitleBuilder = (match) => match.Groups["round"].Success
                ? $"{match.Groups["tournament"].Value.Replace(".", " ")} {match.Groups["year"].Value} Round {match.Groups["round"].Value}"
                : $"{match.Groups["tournament"].Value.Replace(".", " ")} {match.Groups["year"].Value}"
        }
    };

    // Date extraction patterns
    // The separator run is captured once and back-referenced, so all three fields
    // must be joined by the SAME separator. Without that, the class matched
    // independently at each position and a title carrying both a season year and a
    // date -- "MLB_2026__05.08.2026__Red_Sox_vs_Athletics", which CleanFilename
    // turns into "MLB 2026  05.08.2026  ..." -- anchored on the LEADING SEASON YEAR
    // ("2026" + "  ") and then consumed "05" and "08" out of the real date.
    //
    // When the stolen pair was day-first with a day of 13-31 the resulting
    // DateTime threw and the swap-retry below recovered it, so that half looked
    // fine. When the day was 1-12 it produced a VALID BUT WRONG date -- 5 Aug read
    // as 8 May -- and returned it silently, with no exception and no log line at
    // any level. A wrong date is worse than no date here: it drives the +/-3-day
    // hard rejection in ReleaseMatchingService, so the correct release gets
    // rejected for its own event and the event stays missing.
    //
    // Requiring separator consistency makes that match impossible, and the
    // DayFirstDatePattern fallback below then reads "05.08.2026" correctly.
    /// <summary>
    /// Whether a four-digit number can be the year of a sports release. Guards
    /// against event names that carry a number of their own, such as the
    /// Bathurst 1000 or the Daytona 500.
    /// </summary>
    private static bool IsPlausibleReleaseYear(int year) =>
        year >= 1950 && year <= DateTime.UtcNow.Year + 2;

    private static bool IsDateApartFromSeasonSpan(Match seasonSpan, Match dayFirstDate)
    {
        var overlaps = dayFirstDate.Index < seasonSpan.Index + seasonSpan.Length &&
            seasonSpan.Index < dayFirstDate.Index + dayFirstDate.Length;
        if (overlaps ||
            !int.TryParse(seasonSpan.Groups["startYear"].Value, out var startYear) ||
            !int.TryParse(seasonSpan.Groups["endYear"].Value, out var endYear) ||
            !int.TryParse(dayFirstDate.Groups["year"].Value, out var dateYear))
        {
            return false;
        }

        if (endYear < 100)
        {
            endYear = (startYear / 100) * 100 + endYear;
        }
        return dateYear >= startYear && dateYear <= endYear;
    }

    private static void ApplySeasonSpan(SportsParseResult result, Match seasonSpan)
    {
        var startYear = int.Parse(seasonSpan.Groups["startYear"].Value);
        var endYear = int.Parse(seasonSpan.Groups["endYear"].Value);
        if (endYear < 100)
        {
            endYear = (startYear / 100) * 100 + endYear;
        }
        result.EventYear = startYear;
        result.SeasonYearEnd = endYear;
    }

    // A day-first range dates the release to its last day. Keep the range only
    // when the title carries no season span, or the range lies inside one.
    // The span regex can also match inside the range ("2026-21" within
    // "18.11.2026-21.11.2026"), so only a span that sits clear of the range is
    // applied; the first non-overlapping span whose years contain the range
    // wins. When a span exists but the range does not lie inside it, the range
    // is dropped so the season-span block below applies the span, matching
    // the single-date rule.
    private static bool AcceptDayFirstDateRange(string cleanName, SportsParseResult result)
    {
        Match rangeMatch;
        MatchCollection spans;
        try
        {
            rangeMatch = DayFirstDateRangePattern.Match(cleanName);
            spans = SeasonSpanPattern.Matches(cleanName);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
        if (!rangeMatch.Success ||
            !int.TryParse(rangeMatch.Groups["y1"].Value, out var rangeStartYear) ||
            !int.TryParse(rangeMatch.Groups["y2"].Value, out var rangeEndYear))
        {
            return true;
        }

        var hasNonOverlappingSpan = false;
        foreach (Match span in spans)
        {
            var overlaps = rangeMatch.Index < span.Index + span.Length &&
                span.Index < rangeMatch.Index + rangeMatch.Length;
            if (overlaps)
            {
                continue;
            }
            hasNonOverlappingSpan = true;

            if (!int.TryParse(span.Groups["startYear"].Value, out var startYear) ||
                !int.TryParse(span.Groups["endYear"].Value, out var endYear))
            {
                continue;
            }
            if (endYear < 100)
            {
                endYear = (startYear / 100) * 100 + endYear;
            }
            if (rangeStartYear < startYear || rangeEndYear > endYear)
            {
                continue;
            }

            ApplySeasonSpan(result, span);
            return true;
        }

        return !hasNonOverlappingSpan;
    }

    private static readonly Regex DatePattern = new(
        @"(?<!\d)(?<year>\d{4})(?<sep>[\.\-/\s]+)(?<month>\d{1,2})\k<sep>(?<day>\d{1,2})(?!\d)",
        RegexOptions.Compiled);
    private static readonly Regex CompactDatePattern = new(
        @"(?<!\d)(?<year>20[12]\d)(?<month>\d{2})(?<day>\d{2})(?!\d)",
        RegexOptions.Compiled);
    // European day-first dating ("Spain vs Argentina 19.07.2026"). Only
    // consulted when the year-first pattern found nothing; the lookarounds
    // keep the two-digit groups from binding inside longer digit runs.
    private static readonly Regex DayFirstDatePattern = new(
        @"(?<!\d)(?<day>\d{1,2})[\.\-/\s](?<month>\d{1,2})[\.\-/\s](?<year>20[12]\d)(?!\d)",
        RegexOptions.Compiled);
    // European day-first date range ("18.11.2026-21.11.2026"). The weekend it
    // names is the race weekend, not a season span.
    private static readonly Regex DayFirstDateRangePattern = new(
        @"(?<!\d)(?<d1>\d{1,2})\.(?<m1>\d{1,2})\.(?<y1>20[12]\d)\s*-\s*(?<d2>\d{1,2})\.(?<m2>\d{1,2})\.(?<y2>20[12]\d)(?!\d)",
        RegexOptions.Compiled, PatternTimeout);
    private static readonly Regex WrittenMonthDatePattern = new(
        @"(?<![\p{L}\p{N}])(?<day>0?[1-9]|[12]\d|3[01])[\s._-]+(?<month>Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:t(?:ember)?)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)[\s._-]+(?<year>20[12]\d)(?!\d)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        PatternTimeout);
    private static readonly Regex MonthFirstWrittenDatePattern = new(
        @"(?<![\p{L}\p{N}])(?<month>Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:t(?:ember)?)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)[\s._-]+(?<day>0?[1-9]|[12]\d|3[01])[\s._,-]+(?<year>20[12]\d)(?!\d)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        PatternTimeout);

    internal static DateTime? ParseMonthFirstWrittenDate(string title)
    {
        Match match;
        try
        {
            match = MonthFirstWrittenDatePattern.Match(title);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        if (!match.Success || !int.TryParse(match.Groups["year"].Value, out var year) ||
            !IsPlausibleReleaseYear(year))
            return null;

        return DateTime.TryParseExact(
            $"{NormalizeWrittenMonth(match.Groups["month"].Value)} {match.Groups["day"].Value} {year}",
            ["MMM d yyyy", "MMMM d yyyy"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date)
            ? date
            : null;
    }

    internal static DateTime? ParseWrittenMonthDate(string title)
    {
        try
        {
            var match = WrittenMonthDatePattern.Match(title);
            if (match.Success && int.TryParse(match.Groups["year"].Value, out var year) &&
                IsPlausibleReleaseYear(year) && DateTime.TryParseExact(
                    $"{match.Groups["day"].Value} {NormalizeWrittenMonth(match.Groups["month"].Value)} {year}",
                    ["d MMMM yyyy", "d MMM yyyy"], CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date))
            {
                return date;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        return ParseMonthFirstWrittenDate(title);
    }

    private static string NormalizeWrittenMonth(string month) =>
        month.Equals("Sept", StringComparison.OrdinalIgnoreCase) ? "Sep" : month;

    // True when the day-first match sits inside a date range. A date that
    // belongs to a range is part of the weekend the range names, not the
    // event date.
    private static bool DayFirstMatchesInsideRange(Match dayFirstMatch, string cleanName)
    {
        if (!dayFirstMatch.Success)
        {
            return false;
        }
        Match rangeMatch;
        try
        {
            rangeMatch = DayFirstDateRangePattern.Match(cleanName);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
        return rangeMatch.Success &&
            dayFirstMatch.Index < rangeMatch.Index + rangeMatch.Length &&
            rangeMatch.Index < dayFirstMatch.Index + dayFirstMatch.Length;
    }

    // The first day-first date that sits outside the range: an explicit date
    // wins over the weekend the range names. Falls back to the first
    // overall match when the title carries no date outside the range.
    private static Match FirstDayFirstMatchOutsideRange(string cleanName)
    {
        Match rangeMatch;
        try
        {
            rangeMatch = DayFirstDateRangePattern.Match(cleanName);
        }
        catch (RegexMatchTimeoutException)
        {
            return DayFirstDatePattern.Match(cleanName);
        }

        if (!rangeMatch.Success)
        {
            return DayFirstDatePattern.Match(cleanName);
        }

        foreach (Match match in DayFirstDatePattern.Matches(cleanName))
        {
            var overlapsRange = match.Index < rangeMatch.Index + rangeMatch.Length &&
                rangeMatch.Index < match.Index + match.Length;
            if (!overlapsRange)
            {
                return match;
            }
        }

        return DayFirstDatePattern.Match(cleanName);
    }

    // The first season span that sits clear of the range. A span that
    // matches inside the range ("2026-21" within "18.11.2026-21.11.2026")
    // is noise, not a season.
    private static Match FirstSeasonSpanOutsideRange(string cleanName)
    {
        Match rangeMatch;
        try
        {
            rangeMatch = DayFirstDateRangePattern.Match(cleanName);
        }
        catch (RegexMatchTimeoutException)
        {
            return SeasonSpanPattern.Match(cleanName);
        }

        foreach (Match span in SeasonSpanPattern.Matches(cleanName))
        {
            var overlaps = rangeMatch.Success &&
                span.Index < rangeMatch.Index + rangeMatch.Length &&
                rangeMatch.Index < span.Index + span.Length;
            if (!overlaps)
            {
                return span;
            }
        }

        return Match.Empty;
    }

    // True when a day-first date sits outside the range. An explicit date
    // wins over the weekend rule: a title that names one day names that day.
    private static bool HasDayFirstDateOutsideRange(string cleanName)
    {
        Match rangeMatch;
        try
        {
            rangeMatch = DayFirstDateRangePattern.Match(cleanName);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
        if (!rangeMatch.Success)
        {
            return false;
        }
        foreach (Match match in DayFirstDatePattern.Matches(cleanName))
        {
            var overlapsRange = match.Index < rangeMatch.Index + rangeMatch.Length &&
                rangeMatch.Index < match.Index + match.Length;
            if (!overlapsRange)
            {
                return true;
            }
        }
        return false;
    }

    // A year that sits outside the range is the title's own signal; a year
    // inside the range belongs to the range. When the title carries no year
    // outside the range, the range's last day is the event.
    private static int? ExplicitYearOutsideRange(string cleanName)
    {
        Match rangeMatch;
        try
        {
            rangeMatch = DayFirstDateRangePattern.Match(cleanName);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        foreach (Match yearMatch in YearOnlyPattern.Matches(cleanName))
        {
            var overlapsRange = rangeMatch.Success &&
                yearMatch.Index < rangeMatch.Index + rangeMatch.Length &&
                rangeMatch.Index < yearMatch.Index + yearMatch.Length;
            if (!overlapsRange && int.TryParse(yearMatch.Groups["year"].Value, out var year))
            {
                return year;
            }
        }

        return null;
    }

    // The last day of a short weekend range is race day. Up to four days
    // covers a practice-Thu to race-Mon weekend; a longer range falls through
    // to the existing year/span logic, so a mid-range event stays inside the
    // matcher's grace or the pre-existing fallback.
    internal static DateTime? ParseDayFirstDateRange(string title)
    {
        Match match;
        try
        {
            match = DayFirstDateRangePattern.Match(title);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        if (!match.Success
            || !int.TryParse(match.Groups["d1"].Value, out var d1)
            || !int.TryParse(match.Groups["m1"].Value, out var m1)
            || !int.TryParse(match.Groups["y1"].Value, out var y1)
            || !int.TryParse(match.Groups["d2"].Value, out var d2)
            || !int.TryParse(match.Groups["m2"].Value, out var m2)
            || !int.TryParse(match.Groups["y2"].Value, out var y2)
            || !IsPlausibleReleaseYear(y1)
            || !IsPlausibleReleaseYear(y2))
            return null;

        DateTime start, end;
        try
        {
            start = new DateTime(y1, m1, d1);
            end = new DateTime(y2, m2, d2);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }

        if (end < start || (end - start).TotalDays > 4)
            return null;

        return end;
    }
    // Trailing day-month pair with the year elsewhere in the title
    // ("NBA Finals 2026 Knicks vs Spurs Game 5 13 06 1080p..."). The pair is
    // only trusted when it sits directly before the quality/source token (or
    // the end of the name) - that position is where date stamps live in this
    // release style, while pairs elsewhere ("Round 13 06 Austria") are noise.
    // Ignore the final pair inside a three-part slash date.
    private static readonly Regex TrailingDayMonthPattern = new(
        @"(?<!\d)(?<!\d{2}/)(?<day>\d{2})[\.\s_/-](?<month>\d{2})(?=[\.\s_-]+(?:\d{3,4}p|WEB|HDTV|SDTV|Blu|x26[45]|[Hh]\.?26[45])|[\.\s_-]*$)",
        RegexOptions.Compiled);
    private static readonly Regex ShortYearDayFirstDatePattern = new(
        @"(?<!\d)(?<day>\d{2})[\.\s_-](?<month>\d{2})[\.\s_-](?<year>\d{2})(?=[\.\s_-]+(?:\d{3,4}p|WEB|HDTV|SDTV|Blu|x26[45]|[Hh]\.?26[45])|[\.\s_-]*$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex YearOnlyPattern = new(@"\b(?<year>20[12]\d)\b", RegexOptions.Compiled);
    // Season span pattern for multi-year seasons: "2025-2026", "2025/2026", "2025-26"
    // (hyphen/slash separator, full or short end year), or "2025.2026" (dot separator,
    // the dominant scene-release convention - e.g. "NBA.2025.2026.Team.Vs.Team...").
    // The dot branch requires a FULL 4-digit end year (never the 2-digit short form):
    // a 2-digit "12"/"25" after a dot is indistinguishable from a month/day token in a
    // plain "2026.12.25" date, and DatePattern above already claims genuine dates first,
    // so this only needs to disambiguate true season-span titles from that risk.
    private static readonly Regex SeasonSpanPattern = new(
        @"\b(?<startYear>20[12]\d)(?:[\-/](?<endYear>20[12]\d|[12]\d)|\.(?<endYear>20[12]\d))\b",
        RegexOptions.Compiled);
    // TV-style season-episode marker where the year is encoded as the
    // season number (e.g. "S2026E34"). YearOnlyPattern misses this because
    // the surrounding 'S' and 'E' are word characters, so the \b boundary
    // never fires. Sports releases use this format heavily -- F1 races,
    // motorsport seasons, every sport that maps year -> season number --
    // and without pulling the year out, match confidence caps below the
    // threshold and RSS sync silently drops the release.
    private static readonly Regex SeasonEpisodeYearPattern = new(@"[Ss](?<year>20[12]\d)[Ee]\d+", RegexOptions.Compiled);
    // {Year}x{Number} season marker. The season is the year, and a number
    // follows the 'x'. One feed writes the round ("2026x02" is round 2).
    // Another feed writes a season-wide session index ("2026x109" is the
    // 109th session of 2026). The pattern accepts one to three digits. A
    // four-digit number is a resolution. YearOnlyPattern misses this marker
    // because the 'x' is a word character, so the \b after the year never
    // fires. Without the year, the release loses the year-match bonus and
    // RSS sync drops it. The parser takes only the year. The number is not
    // surfaced, as the extraction site below explains.
    private static readonly Regex SeasonRoundYearPattern = new(@"\b(?<year>20[12]\d)x\d{1,3}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // This pattern reads a Formula 1 name with a year index, such as
    // "Formula.1.2026x109.Brazil.Race". An "R14" round token can follow the
    // index. The name group holds the words after them.
    private static readonly Regex FormulaOneYearIndexName = new(
        @"^(?:F1|Formula[\.\-\s]*1|Formula[\.\-\s]*One|\bFormel[\.\-\s]*1)[\.\-\s]+20[12]\dx\d{1,3}[\.\-\s]+(?:(?:Round|Rd|R)[\.\-\s]*\d{1,2}[\.\-\s]+)?(?<name>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout);

    // The place ends at a session word, a show word or a release tag.
    private static readonly Regex YearIndexPlaceEnd = new(
        @"(?<![A-Za-z0-9])(?:race|sprint|qualifying|quali|shootout|(?:free\s+)?practice|fp\d|warm\s*up|pre|post|test(?:ing)?|" +
        @"show|notebook|highlights|" +
        MediaFileParser.QualityTokens + "|" + MediaFileParser.GenericQualityTokens + "|" + MediaFileParser.SourceTokens +
        @"|[xh]\s?26[45]|hevc|avc|av1|aac|ddp?\d*|eac3|atmos|english|german|french|multi|f1tv|f1live|sky\w*|ss|hlg|hdr|dv)(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout);

    // "SpanishGP" and "Monaco Grand Prix" name the place with a suffix.
    private static readonly Regex GrandPrixSuffix = new(@"\s*(?:\bGrand\s+Prix|GP)$", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout);

    public SportsFileNameParser(ILogger<SportsFileNameParser> logger)
    {
        _logger = logger;
        _patterns = SportsPatterns;
    }

    /// <summary>
    /// A parser that tries only the given patterns. Tests use it. Its
    /// results do not go into the shared cache, because they differ from
    /// the results of the full list.
    /// </summary>
    internal SportsFileNameParser(ILogger<SportsFileNameParser> logger, IReadOnlyList<SportsPattern> patterns)
    {
        _logger = logger;
        _patterns = patterns;
    }

    /// <summary>The patterns of a normal parser, in the order that Parse tries them.</summary>
    internal static IReadOnlyList<SportsPattern> DefaultPatterns => SportsPatterns;

    /// <summary>True for the pattern that reads library names, such as "Formula 1 - S2024E10 - ...".</summary>
    internal static bool IsLibraryNamePattern(SportsPattern pattern) => ReferenceEquals(pattern, LibraryNamePattern);

    private bool UsesSharedCache => ReferenceEquals(_patterns, SportsPatterns);

    /// <summary>
    /// Parse a sports filename to extract structured information
    /// </summary>
    public SportsParseResult Parse(string filename)
    {
        // Hot-path memoization. Parse(x) is deterministic; the same
        // release title coming through RssSync's per-event loop only
        // needs to run the regex chain once. Returns the cached result
        // by reference — callers that mutate the returned object would
        // pollute the cache, so SportsParseResult should stay
        // effectively read-only at use sites (which it is today).
        if (filename != null && UsesSharedCache && _parseCache.TryGetValue(filename, out var cached))
        {
            return cached;
        }

        _logger.LogDebug("Parsing sports filename: {Filename}", filename);

        var result = new SportsParseResult
        {
            OriginalFilename = filename ?? string.Empty
        };

        // Sportarr id tokens (sportarr-ev-2336155, see docs/RELEASE_NAMING.md)
        // are the authoritative match signal when present. Extract them first,
        // then strip them so the token digits can never confuse the date,
        // year, or round extraction below.
        result.SportarrEventId = Helpers.SportarrIdToken.ExtractEventId(filename);
        result.SportarrLeagueId = Helpers.SportarrIdToken.ExtractLeagueId(filename);
        var tokenFreeName = (result.SportarrEventId != null || result.SportarrLeagueId != null) && filename != null
            ? Helpers.SportarrIdToken.Strip(filename)
            : filename;

        // Clean the filename (remove extension, replace dots/underscores with spaces for processing)
        var cleanName = CleanFilename(tokenFreeName);

        // Try each sports pattern
        foreach (var pattern in _patterns)
        {
            Match match;
            try
            {
                match = pattern.Pattern.Match(cleanName);
            }
            catch (RegexMatchTimeoutException)
            {
                _logger.LogWarning("[Sports Parser] Pattern for {Org} gave up on '{Title}'; skipping it",
                    pattern.Organization, cleanName);
                continue;
            }

            if (match.Success)
            {
                // The extractors run their own patterns, which can time out
                // too. Read every field first, so a pattern that gives up
                // leaves nothing in the result.
                string? organization, eventTitle, location = null, session = null;
                int? roundNumber = null;
                try
                {
                    organization = pattern.OrganizationExtractor?.Invoke(match) ?? pattern.Organization;
                    eventTitle = pattern.TitleBuilder(match);
                    if (pattern.RoundExtractor != null)
                        roundNumber = pattern.RoundExtractor(match);
                    if (pattern.LocationExtractor != null)
                        location = pattern.LocationExtractor(match);
                    if (pattern.SessionExtractor != null)
                        session = pattern.SessionExtractor(match);
                }
                catch (RegexMatchTimeoutException)
                {
                    _logger.LogWarning("[Sports Parser] Pattern for {Org} gave up reading '{Title}'; skipping it",
                        pattern.Organization, cleanName);
                    continue;
                }

                result.Sport = pattern.Sport;
                result.Organization = organization;
                result.EventTitle = eventTitle;
                result.MatchedPattern = pattern.Pattern.ToString();
                result.Confidence = 90; // High confidence for pattern match
                result.RoundNumber = roundNumber;
                result.Location = location;
                result.Session = session;

                // Debug-level on purpose. This line fires once per Parse()
                // call, and Parse() is hit inside hot loops — RssSyncService
                // re-parses every release once per monitored event in
                // ValidateRelease, so a single RSS poll over N events × M
                // releases produces N×M identical INFO lines for the same
                // release title. With a few hundred monitored events that
                // floods the log sink badly enough to make the container
                // unresponsive over hours (the file sink buffer outpaces
                // the writer and threads back up). Keep the data available
                // at Debug level for when someone is actually diagnosing
                // pattern matching, but don't ship it at INFO.
                _logger.LogDebug("Matched sports pattern: {Sport}/{Org} - {Title} (Round: {Round}, Location: {Location}, Session: {Session})",
                    result.Sport, result.Organization, result.EventTitle, result.RoundNumber?.ToString() ?? "N/A", result.Location ?? "N/A", result.Session ?? "N/A");
                break;
            }
        }

        // If no pattern matched, try generic organization extraction. Done
        // before the date rules, so the range rule can read Sport.
        if (string.IsNullOrEmpty(result.EventTitle))
        {
            result = ExtractGenericInfo(cleanName, result);
        }

        // Extract date from filename. Every candidate is tried, not just the
        // first: an event or club name can hold a four-digit number of its own
        // ("Bathurst 1000 12 10", "CSKA 1948"), and the real date often sits
        // further along the name. The first candidate that reads as a real
        // date wins.
        foreach (Match dateMatch in DatePattern.Matches(cleanName))
        {
            if (int.TryParse(dateMatch.Groups["year"].Value, out var year) &&
                int.TryParse(dateMatch.Groups["month"].Value, out var month) &&
                int.TryParse(dateMatch.Groups["day"].Value, out var day) &&
                // An event name can hold a four-digit number that is not a year.
                // "Supercars 2024 Race 20 Bathurst 1000 13 10" read 1000 as the
                // year, failed on month 13, retried swapped as 1000-10-13, and
                // hard-rejected every Bathurst release as 374,009 days out. A
                // number that cannot be a year leaves the date to the patterns
                // below, which read the trailing pair and take the year from
                // elsewhere in the name.
                IsPlausibleReleaseYear(year))
            {
                try
                {
                    result.EventDate = new DateTime(year, month, day);
                    _logger.LogDebug("[SportsFileNameParser] Extracted date {Date} from '{Filename}'",
                        result.EventDate.Value.ToString("yyyy-MM-dd"), filename);
                }
                catch (ArgumentOutOfRangeException)
                {
                    // Some feeds order the trailing pair day-first ("EPL 2017 15 01"
                    // is 15 January 2017). Retry swapped before giving up.
                    if (day >= 1 && day <= 12 && month >= 1 && month <= 31)
                    {
                        try
                        {
                            result.EventDate = new DateTime(year, day, month);
                            _logger.LogDebug("[SportsFileNameParser] Extracted day-first date {Date} from '{Filename}'",
                                result.EventDate.Value.ToString("yyyy-MM-dd"), filename);
                        }
                        catch (ArgumentOutOfRangeException)
                        {
                            // fall through to the year salvage below
                        }
                    }

                    // Even when the day/month pair is garbage, the year is
                    // still a usable signal. Losing it entirely let a
                    // 2017-stamped release match a current-season fixture:
                    // this branch used to swallow the exception AND skip the
                    // year-only extraction (it only runs when no date pattern
                    // matched), so validation saw no date and no year at all.
                    if (result.EventDate == null && year >= 1900 && year <= 2100)
                    {
                        result.EventYear = year;
                        _logger.LogDebug("[SportsFileNameParser] Invalid date {Year}-{Month}-{Day} in '{Filename}'; keeping year {Year} for validation",
                            year, month, day, filename, year);
                    }
                }
            }

            if (result.EventDate != null) break;
        }

        if (result.EventDate == null &&
            CompactDatePattern.Match(cleanName) is { Success: true } compactMatch &&
            int.TryParse(compactMatch.Groups["year"].Value, out var compactYear) &&
            int.TryParse(compactMatch.Groups["month"].Value, out var compactMonth) &&
            int.TryParse(compactMatch.Groups["day"].Value, out var compactDay))
        {
            try
            {
                result.EventDate = new DateTime(compactYear, compactMonth, compactDay);
            }
            catch (ArgumentOutOfRangeException)
            {
                result.EventYear = compactYear;
            }
        }

        if (result.EventDate == null &&
            ShortYearDayFirstDatePattern.Match(cleanName) is { Success: true } shortDateMatch &&
            int.TryParse(shortDateMatch.Groups["year"].Value, out var shortYear) &&
            int.TryParse(shortDateMatch.Groups["month"].Value, out var shortMonth) &&
            int.TryParse(shortDateMatch.Groups["day"].Value, out var shortDay))
        {
            shortYear += shortYear >= 50 ? 1900 : 2000;
            try
            {
                result.EventDate = new DateTime(shortYear, shortMonth, shortDay);
            }
            catch (ArgumentOutOfRangeException)
            {
                result.EventYear = shortYear;
            }
        }

        if (result.EventDate == null)
        {
            Match? writtenDateMatch = null;
            try
            {
                writtenDateMatch = WrittenMonthDatePattern.Match(cleanName);
            }
            catch (RegexMatchTimeoutException)
            {
                _logger.LogWarning("[Sports Parser] Written date match timed out for '{Title}'", cleanName);
            }

            if (writtenDateMatch is { Success: true } &&
                int.TryParse(writtenDateMatch.Groups["year"].Value, out var writtenYear) &&
                IsPlausibleReleaseYear(writtenYear) &&
                DateTime.TryParseExact(
                    $"{writtenDateMatch.Groups["day"].Value} {NormalizeWrittenMonth(writtenDateMatch.Groups["month"].Value)} {writtenYear}",
                    ["d MMMM yyyy", "d MMM yyyy"], CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var writtenDate))
            {
                result.EventDate = writtenDate;
            }
        }

        result.EventDate ??= ParseMonthFirstWrittenDate(cleanName);
        result.EventDate ??= SearchNormalizationService.ParseCoupangMonthFirstDate(cleanName);

        // The day-first range rule dates a release to the last day of a
        // race weekend, so it only applies to motorsport titles: other sports
        // keep their own dating. An explicit day-first date outside the
        // range wins over the weekend.
        var isMotorsport = string.Equals(result.Sport, "Motorsport", StringComparison.OrdinalIgnoreCase);
        if (result.EventDate == null && isMotorsport &&
            ParseDayFirstDateRange(cleanName) is { } dayFirstRangeEnd &&
            !HasDayFirstDateOutsideRange(cleanName))
        {
            if (AcceptDayFirstDateRange(cleanName, result))
            {
                result.EventDate = dayFirstRangeEnd;
                // A span the range lies inside was applied above and carries
                // the year. Otherwise keep the title's explicit year, or the
                // range end year when the title carries none, so year-only
                // validation keeps its signal.
                if (result.EventYear == null)
                {
                    result.EventYear = ExplicitYearOutsideRange(cleanName) ?? dayFirstRangeEnd.Year;
                }
                _logger.LogDebug("[SportsFileNameParser] Extracted date range ending {Date} from '{Filename}'",
                    dayFirstRangeEnd.ToString("yyyy-MM-dd"), filename);
            }
        }

        if (result.EventDate == null)
        {
            // Prefer season spans over ambiguous dot dates. A slash date after
            // a season span is an explicit event date and must take precedence.
            // The range-aware reads below apply to motorsport titles only:
            // other sports keep the previous first-match behavior.
            var seasonSpanMatch = isMotorsport ? FirstSeasonSpanOutsideRange(cleanName) : SeasonSpanPattern.Match(cleanName);
            var dayFirstMatch = isMotorsport ? FirstDayFirstMatchOutsideRange(cleanName) : DayFirstDatePattern.Match(cleanName);
            // A day-first date that sits inside a date range belongs to the
            // weekend the range names, not the event: "Formula 1 2026
            // [01.03.2026-30.11.2026]" has no single event date, even though
            // the range itself was rejected as too long.
            var dayFirstInsideRange = isMotorsport && DayFirstMatchesInsideRange(dayFirstMatch, cleanName);
            var hasExplicitSlashDate = dayFirstMatch.Success && dayFirstMatch.Value.Contains('/');
            // A full day-first date that sits apart from the season span and
            // falls inside it is the game date, not a misread of the span:
            // "NBA 2026-2027 / RS / 20.10.2026 / 76ers @ Knicks". Dropping it
            // left year-only validation, which passes every meeting of the
            // same two teams that season.
            var hasSeasonDate = seasonSpanMatch.Success && dayFirstMatch.Success &&
                IsDateApartFromSeasonSpan(seasonSpanMatch, dayFirstMatch);
            if ((!seasonSpanMatch.Success || hasExplicitSlashDate || hasSeasonDate) &&
                !dayFirstInsideRange &&
                dayFirstMatch.Success &&
                int.TryParse(dayFirstMatch.Groups["day"].Value, out var dfDay) &&
                int.TryParse(dayFirstMatch.Groups["month"].Value, out var dfMonth) &&
                int.TryParse(dayFirstMatch.Groups["year"].Value, out var dfYear))
            {
                // Day-first European dating ("19.07.2026"). When the pair is
                // ambiguous (both <= 12) day-first wins - that IS this
                // pattern's convention. A first group over 12 with a small
                // second group is the American mm.dd order leaking in; swap.
                if (dfMonth > 12 && dfDay <= 12)
                {
                    (dfDay, dfMonth) = (dfMonth, dfDay);
                }
                try
                {
                    result.EventDate = new DateTime(dfYear, dfMonth, dfDay);
                    _logger.LogDebug("[SportsFileNameParser] Extracted day-first date {Date} from '{Filename}'",
                        result.EventDate.Value.ToString("yyyy-MM-dd"), filename);
                    if (hasSeasonDate)
                    {
                        ApplySeasonSpan(result, seasonSpanMatch);
                    }
                }
                catch (ArgumentOutOfRangeException)
                {
                    // An impossible date such as 31.02.2026 keeps the span.
                    if (hasSeasonDate)
                    {
                        ApplySeasonSpan(result, seasonSpanMatch);
                    }
                    else
                    {
                        result.EventYear = dfYear;
                    }
                }
            }
            else if (seasonSpanMatch.Success && int.TryParse(seasonSpanMatch.Groups["startYear"].Value, out var startYear))
            {
                result.EventYear = startYear;

                // Parse end year - handle both full year (2026) and short year (26)
                var endYearStr = seasonSpanMatch.Groups["endYear"].Value;
                if (int.TryParse(endYearStr, out var endYearParsed))
                {
                    // If it's a 2-digit year, convert to full year based on start year century
                    if (endYearParsed < 100)
                    {
                        endYearParsed = (startYear / 100) * 100 + endYearParsed;
                    }
                    result.SeasonYearEnd = endYearParsed;
                }

                _logger.LogDebug("[SportsFileNameParser] Extracted season span {StartYear}-{EndYear} from '{Filename}'",
                    startYear, result.SeasonYearEnd ?? startYear, filename);
            }
            else
            {
                // Try year-only extraction
                var yearMatch = YearOnlyPattern.Match(cleanName);
                if (yearMatch.Success && int.TryParse(yearMatch.Groups["year"].Value, out var year))
                {
                    result.EventYear = year;
                    _logger.LogDebug("[SportsFileNameParser] Extracted year-only {Year} from '{Filename}'",
                        year, filename);
                }
                else
                {
                    // Fallback: try the TV-style SyyyyExx marker. Scene
                    // releases for sports frequently encode the year as the
                    // season number (Formula1.S2026E34, NBA.S2025E14, etc.)
                    // and YearOnlyPattern misses it because the surrounding
                    // S/E are word characters that suppress the \b boundary.
                    var seMatch = SeasonEpisodeYearPattern.Match(cleanName);
                    if (seMatch.Success && int.TryParse(seMatch.Groups["year"].Value, out var seYear))
                    {
                        result.EventYear = seYear;
                        if (Regex.IsMatch(cleanName, @"\bEHF[\s._-]+Champions[\s._-]+League\b",
                                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                            result.SeasonYearEnd = seYear + 1;
                        _logger.LogDebug("[SportsFileNameParser] Extracted year {Year} from SxxxxExx marker in '{Filename}'",
                            seYear, filename);
                    }
                    else
                    {
                        // Fallback: {Year}x{Number} season marker (e.g.
                        // "2026x02" or "2026x109"). The 'x' joining the year and number is a
                        // word character, so neither YearOnlyPattern nor the
                        // SxxxxExx marker above can pull the year out. Surface
                        // only the year -- that earns the year-match bonus and
                        // lifts the release over the confidence threshold.
                        //
                        // The round is deliberately NOT written to RoundNumber
                        // here. ReleaseMatchingService reads it straight off the
                        // title for its round-mismatch guard, compared against
                        // Event.Round. Surfacing it via SportsParseResult would
                        // also feed LibraryImportService, which compares the
                        // round against the cumulative Event.EpisodeNumber
                        // (round 2 spans E10-E16 for motorsport) and would
                        // wrongly penalise the correct event.
                        var xYearMatch = SeasonRoundYearPattern.Match(cleanName);
                        if (xYearMatch.Success && int.TryParse(xYearMatch.Groups["year"].Value, out var xYear))
                        {
                            result.EventYear = xYear;
                            _logger.LogDebug("[SportsFileNameParser] Extracted year {Year} from YYYYxNN marker in '{Filename}'",
                                xYear, filename);
                        }
                        else
                        {
                            _logger.LogDebug("[SportsFileNameParser] No date/year found in '{Filename}' (cleanName: '{CleanName}')",
                                filename, cleanName);
                        }
                    }
                }
            }
        }

        // Salvage a trailing day-month stamp when the year sits elsewhere in
        // the title. Sportscult-style names ("NBA Finals 2026 New York Knicks
        // vs San Antonio Spurs Game 5 13 06 1080pEN60fps ABC") carry a full
        // date, but neither adjacent-date pattern can bind it because the
        // year is detached. Without this, every game of a playoff series
        // parses identically (both teams + year) and the matcher cannot tell
        // Game 5 from Game 4. Day-first is the convention for this style;
        // a first group over 12 with a small second group is the American
        // order leaking in, so swap.
        if (result.EventDate == null && result.EventYear.HasValue)
        {
            var trailingMatch = TrailingDayMonthPattern.Match(cleanName);
            // Slash pairs are ambiguous outside the observed Confederations Cup release style.
            var slashPairAllowed = !trailingMatch.Value.Contains('/') ||
                Regex.IsMatch(cleanName, @"\bConfederations?[\.\s_-]+Cup\b",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (trailingMatch.Success &&
                slashPairAllowed &&
                int.TryParse(trailingMatch.Groups["day"].Value, out var tDay) &&
                int.TryParse(trailingMatch.Groups["month"].Value, out var tMonth))
            {
                if (tMonth > 12 && tDay <= 12)
                {
                    (tDay, tMonth) = (tMonth, tDay);
                }

                if (tMonth is >= 1 and <= 12 && tDay is >= 1 and <= 31)
                {
                    // Cross-year seasons: a span like "2025-2026" leaves
                    // EventYear at the start year, but Jan-Jun fixtures belong
                    // to the end-year half of the season.
                    var tYear = result.EventYear.Value;
                    if (result.SeasonYearEnd.HasValue && tMonth <= 6)
                    {
                        tYear = result.SeasonYearEnd.Value;
                    }

                    try
                    {
                        result.EventDate = new DateTime(tYear, tMonth, tDay);
                        _logger.LogDebug("[SportsFileNameParser] Extracted trailing day-month date {Date} from '{Filename}'",
                            result.EventDate.Value.ToString("yyyy-MM-dd"), filename);
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                        // Impossible pair (e.g. 31 02) - keep the year-only signal.
                    }
                }
            }
        }

        if (result.MatchedPattern == null &&
            string.Equals(result.Organization, "Formula 1", StringComparison.Ordinal))
        {
            ReadFormulaOneYearIndexName(cleanName, result);
        }

        // Memoize. Bounded by clear-when-full (cheap and good enough for
        // a parse cache; we don't need LRU semantics here — parse
        // results are tiny and the working set turns over with each
        // RSS poll cycle).
        if (filename != null && UsesSharedCache)
        {
            if (_parseCache.Count >= _parseCacheCapacity)
            {
                _parseCache.Clear();
            }
            _parseCache.TryAdd(filename, result);
        }

        return result;
    }

    /// <summary>
    /// Reads the place and the session from a Formula 1 name with a year
    /// index, such as "Formula.1.2026x109.Brazil.Race". The index is not a
    /// round, so the round stays empty. The title stays the generic title.
    /// </summary>
    private void ReadFormulaOneYearIndexName(string cleanName, SportsParseResult result)
    {
        try
        {
            var match = FormulaOneYearIndexName.Match(cleanName);
            if (!match.Success) return;

            var name = Regex.Replace(match.Groups["name"].Value, @"[\.\-\s]+", " ", RegexOptions.None, PatternTimeout).Trim();
            var place = YearIndexPlaceEnd.Split(name, 2)[0].Trim();
            place = GrandPrixSuffix.Replace(place, string.Empty).Trim();

            result.Location = place.Length > 0 ? place : null;
            result.Session = DetectMotorsportSession(name);
        }
        catch (RegexMatchTimeoutException)
        {
            _logger.LogWarning("[Sports Parser] Year index read gave up on '{Title}'", cleanName);
        }
    }

    /// <summary>
    /// Attempt to extract organization and event info from generic filenames
    /// </summary>
    private SportsParseResult ExtractGenericInfo(string cleanName, SportsParseResult result)
    {
        // Try to extract known organization prefixes
        var orgPatterns = new Dictionary<string, (string Sport, string Org)>
        {
            { @"^IPL[\.\-\s]", ("Cricket", "Indian Premier League") },
            { @"^WPL[\.\-\s]", ("Cricket", "Women's Premier League") },
            { @"^BBL(?=20\d{2})", ("Cricket", "Australian Big Bash League") },
            { @"^NRL[\.\-\s]", ("Rugby", "Australian National Rugby League") },
            { @"^URC[\.\-\s]", ("Rugby", "United Rugby Championship") },
            { @"^Rugby[\.\-\s]+Championship[\.\-\s]", ("Rugby", "Rugby Championship") },
            { @"^Six[\.\-\s]+Nations(?:[\.\-\s]+Rugby)?[\.\-\s]", ("Rugby", "Six Nations Championship") },
            { @"^AFL[\.\-\s]", ("Australian Football", "Australian AFL") },
            { @"^Euro[\.\-\s]*League[\.\-\s]", ("Basketball", "EuroLeague Basketball") },
            { @"^NCAAF[\.\-\s]", ("Football", "NCAA Division 1") },
            { @"^NCAAM[\.\-\s]", ("Basketball", "NCAA Division I Basketball Mens") },
            { @"^NCAA[\.\-\s]+Baseball[\.\-\s]", ("Baseball", "NCAA Baseball") },
            { @"^World[\.\-\s]+Snooker[\.\-\s]", ("Snooker", "World Snooker") },
            { @"^Snooker[\.\-\s]", ("Snooker", "World Snooker") },
            { @"^PDC[\.\-\s]", ("Darts", "PDC Darts") },
            { @"^IMSA[\.\-\s]+SportsCar[\.\-\s]+Championship[\.\-\s]", ("Motorsport", "IMSA SportsCar Championship") },
            { @"^Supercars?[\.\-\s]", ("Motorsport", "Supercars") },
            { @"^BTCC[\.\-\s]", ("Motorsport", "BTCC") },
            { @"^BKFC[\.\-\s]", ("Fighting", "BKFC") },
            { @"^UFC[\.\-\s]", ("Fighting", "UFC") },
            { @"^Bellator[\.\-\s]", ("Fighting", "Bellator") },
            { @"^PFL[\.\-\s]", ("Fighting", "PFL") },
            { @"^ONE[\.\-\s]", ("Fighting", "ONE Championship") },
            { @"^WWE[\.\-\s]", ("Wrestling", "WWE") },
            { @"^AEW[\.\-\s]", ("Wrestling", "AEW") },
            { @"^NFL[\.\-\s]", ("American Football", "NFL") },
            { @"^NBA[\.\-\s]", ("Basketball", "NBA") },
            { @"^NHL[\.\-\s]", ("Ice Hockey", "NHL") },
            { @"^MLB[\.\-\s]", ("Baseball", "MLB") },
            { @"^(?:EPL|Premier[\.\-\s]*League)[\.\-\s]", ("Soccer", "Premier League") },
            { @"^(?:UCL|Champions[\.\-\s]*League)[\.\-\s]", ("Soccer", "Champions League") },
            { @"^(?:F1[\.\-\s]*Academy|(?:Formula|Formel)[\.\-\s]*(?:1|One)[\.\-\s]*Academy)[\.\-\s]", ("Motorsport", "F1 Academy") },
            { @"^(?:F1|Formula[\.\-\s]*1|Formula[\.\-\s]*One|Formel[\.\-\s]*1)[\.\-\s]", ("Motorsport", "Formula 1") },
            { @"^(?:Formula|Formel)[\.\-\s]*E[\.\-\s]", ("Motorsport", "Formula E") },
            { @"^NASCAR[\.\-\s]", ("Motorsport", "NASCAR") },
            { @"^MotoGP[\.\-\s]", ("Motorsport", "MotoGP") },
            { @"^Moto2[\.\-\s]", ("Motorsport", "Moto2") },
            { @"^Moto3[\.\-\s]", ("Motorsport", "Moto3") },
            { @"^MotoE[\.\-\s]", ("Motorsport", "MotoE") },
            { @"^(?:Formula[\.\-\s]+2|Formel[\.\-\s]+2|F2)[\.\-\s]", ("Motorsport", "Formula 2") },
            { @"^(?:Formula[\.\-\s]+3|Formel[\.\-\s]+3|F3)[\.\-\s]", ("Motorsport", "Formula 3") },
            { @"^IndyCar[\.\-\s]", ("Motorsport", "IndyCar") },
            { @"^WSBK[\.\-\s]", ("Motorsport", "WSBK") },
            { @"^(?:WorldSSP|World[\.\-\s]*Supersport)[\.\-\s]", ("Motorsport", "WorldSSP") },
            { @"^(?:MVP[\.\-\s]*MMA)[\.\-\s]", ("Fighting", "MVP MMA") },
            { @"^WRC[\.\-\s]", ("Motorsport", "WRC") },
            { @"^DTM[\.\-\s]", ("Motorsport", "DTM") },
        };

        foreach (var (pattern, info) in orgPatterns)
        {
            var match = Regex.Match(cleanName, pattern, RegexOptions.IgnoreCase);
            if (match.Success)
            {
                result.Sport = info.Sport;
                result.Organization = info.Org;
                result.Confidence = 60; // Medium confidence for org-only match

                // Extract remaining text as potential event title
                var remaining = cleanName.Substring(match.Length).Trim();
                // Remove quality/source markers
                remaining = Regex.Replace(remaining, @"\b(2160p|1080p|720p|480p|4K|BluRay|WEB-DL|WEBRip|HDTV|x264|x265|HEVC)\b.*$", "", RegexOptions.IgnoreCase).Trim();
                // Drop the season/episode code. It names the file, never the
                // event, and it kept a title like "MLB - S2026E135 - Giants vs
                // Astros -" from matching the event it belongs to.
                remaining = Regex.Replace(remaining, @"\bS\d{2,4}\s*E\d{1,4}\b", " ", RegexOptions.IgnoreCase);
                // Trim the separators the removals leave behind.
                remaining = Regex.Replace(remaining, @"[\s\.\-_]{2,}", " ");
                remaining = remaining.Trim(' ', '.', '-', '_');

                if (!string.IsNullOrEmpty(remaining))
                {
                    result.EventTitle = $"{info.Org} {remaining}";
                }
                break;
            }
        }

        return result;
    }

    private string CleanFilename(string filename)
    {
        // Remove file extension
        var extensions = new[] { ".mkv", ".mp4", ".avi", ".m4v", ".ts", ".wmv", ".mov" };
        foreach (var ext in extensions)
        {
            if (filename.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                filename = filename[..^ext.Length];
                break;
            }
        }

        // Replace dots with spaces for matching, but preserve the original for pattern matching
        return filename.Replace('_', ' ');
    }

    /// <summary>
    /// Clean team name extracted from regex - remove trailing separators and normalize
    /// </summary>
    private static readonly Regex FightNightTailEnd = new(
        @"\s-\s|[\[\(\{]|\b(?:\d{3,4}p|(?:19|20)\d{2}|WEB(?:[\s-]?(?:DL|Rip))?|HDTV|PPV|x26[45]|h26[45]|Prelims|Early\s+Prelims|Main\s+Card)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout);

    private static readonly Regex FightNightVersus = new(
        @"\b(?:vs?|versus)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout);

    /// <summary>
    /// The fighter pair after a Fight Night number, with a space before it.
    /// Empty when the rest of the name holds no pair.
    /// </summary>
    private static string FightNightFighters(string tail)
    {
        var text = Regex.Replace(tail, @"[._]+", " ", RegexOptions.None, PatternTimeout);
        text = FightNightTailEnd.Split(text)[0].Trim(' ', '-');
        text = Regex.Replace(text, @"\s+", " ", RegexOptions.None, PatternTimeout);
        return FightNightVersus.IsMatch(text) ? " " + text : "";
    }

    private static string CleanTeamName(string teamName)
    {
        // Remove trailing dots, dashes, spaces
        return Regex.Replace(teamName.Trim(), @"[\.\-\s]+$", "").Replace('.', ' ').Replace('-', ' ').Trim();
    }

    /// <summary>
    /// Clean location/venue name extracted from regex
    /// </summary>
    private static string CleanLocationName(string location)
    {
        return Regex.Replace(location.Trim(), @"[\.\-\s]+$", "").Replace('.', ' ').Replace('-', ' ').Trim();
    }

    // A MotoGP library also holds the sessions of the support classes.
    private static readonly Regex SupportClass = new(@"\bMoto(?<class>[23])\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout);
    // The class name ends the Grand Prix name and starts the session.
    private static readonly Regex MotoGpClassTail = new(@"\s*\bMoto(?:GP|2|3)\b(?<session>.*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout);
    private static readonly Regex TestingName = new(@"\btest(?:ing)?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout);
    // "Grand Prix of Qatar", "Grande Prémio Tissot de Portugal": the place follows the last joining word.
    private static readonly Regex PlaceAfterJoiningWord = new(@"^.*\b(?:of(?:\s+the)?|de|di|del|von)\s+(?<place>\S.*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout);
    // What follows the Grand Prix name: a " - ", a session word or a quality word.
    private static readonly Regex GrandPrixNameEnd = new(
        @"\s+-\s+|(?<![A-Za-z0-9])(?:race|sprint|qualifying|quali|(?:free\s+)?practice|fp\d|warm\s*up|" +
        MediaFileParser.QualityTokens + "|" + MediaFileParser.SourceTokens + @")(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout);
    // "Monster Energy British Grand Prix": the place is the word before Grand Prix.
    private static readonly Regex PlaceBeforeGrandPrix = new(@"(?<place>\S+)\s+Grand\s+Prix\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, PatternTimeout);

    private static bool IsMotoGpLibraryName(Match match) =>
        match.Groups["org"].Value.Equals("MotoGP", StringComparison.OrdinalIgnoreCase);

    private static string? SupportClassOf(Match match)
    {
        if (!IsMotoGpLibraryName(match)) return null;
        var supportClass = SupportClass.Match(match.Groups["name"].Value);
        return supportClass.Success ? $"Moto{supportClass.Groups["class"].Value}" : null;
    }

    private static string LibraryNameOrganization(Match match) =>
        IsMotoGpLibraryName(match) ? SupportClassOf(match) ?? "MotoGP" : "Formula 1";

    private static string LibraryNameTitle(Match match)
    {
        var title = match.Groups["name"].Value;
        if (match.Groups["session"].Success)
            title += " " + match.Groups["session"].Value;
        return Regex.Replace(title.Replace('.', ' ').Replace('-', ' '), @"\s{2,}", " ").Trim();
    }

    /// <summary>
    /// The place a library name gives, such as "Bahrain" or "Qatar".
    /// Null for a testing day, which names no Grand Prix.
    /// </summary>
    internal static string? LibraryNameLocation(string name)
    {
        var grandPrix = MotoGpClassTail.Replace(name, string.Empty).Trim();
        if (grandPrix.Length == 0 || TestingName.IsMatch(grandPrix)) return null;

        // The Grand Prix name ends at the first " - ", session word or
        // quality word. Without the cut, "Qatar Race WEBDL 1080p" is the
        // place, and its "Race" agrees with every race event.
        grandPrix = GrandPrixNameEnd.Split(grandPrix, 2)[0].Trim();
        if (grandPrix.Length == 0) return null;

        var afterJoiningWord = PlaceAfterJoiningWord.Match(grandPrix);
        if (afterJoiningWord.Success) return CleanLocationName(afterJoiningWord.Groups["place"].Value);

        var beforeGrandPrix = PlaceBeforeGrandPrix.Match(grandPrix);
        if (beforeGrandPrix.Success) return CleanLocationName(beforeGrandPrix.Groups["place"].Value);

        return CleanLocationName(grandPrix);
    }

    private static string? LibraryNameSession(Match match)
    {
        // A Moto2 or Moto3 session is not a session of the MotoGP event.
        if (SupportClassOf(match) != null) return null;
        if (match.Groups["session"].Success)
            return DetectMotorsportSession(match.Groups["session"].Value);

        var name = match.Groups["name"].Value;
        if (!IsMotoGpLibraryName(match)) return DetectMotorsportSession(name);

        // Read the session after the class only. "Grand Prix" in the event
        // name would otherwise read as the race.
        var tail = MotoGpClassTail.Match(name);
        return tail.Success ? DetectMotorsportSession(tail.Groups["session"].Value) : null;
    }

    /// <summary>
    /// Detect motorsport session type from the captured name/location string.
    /// Looks for keywords like Race, Qualifying, Sprint, Practice, FP1-3, Warm Up.
    /// Returns null if no session detected (location-only string).
    /// </summary>
    internal static string? DetectMotorsportSession(string nameValue)
    {
        if (string.IsNullOrWhiteSpace(nameValue)) return null;

        var cleaned = nameValue.Replace('.', ' ').Replace('-', ' ').Trim();
        var lower = cleaned.ToLowerInvariant();

        // A "Post Race Show" or a "Pre Race Show" is a studio show, not the
        // race. Without this check the word "race" reads it as the race.
        // The words are listed, so "Preview Show" and the historic
        // "Pre-Qualifying" session are not affected.
        if (Regex.IsMatch(lower, @"\b(?:pre|post)\s+(?:race|qualifying|quali|sprint|match|event)\s+show\b|\b(?:pre|post)\s+race\b"))
            return null;

        // Order matters: check more specific patterns first
        // Library names number sessions as "Nr. 1". A MotoGP weekend holds both
        // Free Practice and Practice, so the two stay apart.
        var numbered = Regex.Match(lower, @"\b(?<free>free\s+)?practice\s+nr\.?\s*(?<number>\d)\b");
        if (numbered.Success)
            return (numbered.Groups["free"].Success ? "Free Practice " : "Practice ") + numbered.Groups["number"].Value;
        // Practice (most specific first — bare "practice" falls through to Practice 1)
        // Accept word ordinals too ("Practice Three") so the import-side label matches the
        // EventPartDetector match gate, which already handles (3|three). Without this a
        // word-form release parses to "Practice 1" here and is mis-imported. (issue #136/#168)
        if (Regex.IsMatch(lower, @"\bpractice\s*(3|three)\b|\bfp3\b")) return "Practice 3";
        if (Regex.IsMatch(lower, @"\bpractice\s*(2|two)\b|\bfp2\b")) return "Practice 2";
        if (Regex.IsMatch(lower, @"\bpractice\s*(1|one)\b|\bfp1\b")) return "Practice 1";
        if (Regex.IsMatch(lower, @"\bpractice\b|\bfree\s+practice\b")) return "Practice 1";
        // Sprint sessions
        if (Regex.IsMatch(lower, @"\bsprint\s+qualifying\b")) return "Sprint Qualifying";
        // F1 named the 2023 session Sprint Shootout. Its events keep that name.
        if (Regex.IsMatch(lower, @"\bsprint\s+shootout\b")) return "Sprint Shootout";
        if (Regex.IsMatch(lower, @"\bsprint\s+race\b")) return "Sprint Race";
        if (Regex.IsMatch(lower, @"\bsprint\b")) return "Sprint";
        // Bare "shootout" (without "sprint") was F1's 2023-2024 name for Sprint Qualifying
        if (Regex.IsMatch(lower, @"\bshootout\b")) return "Sprint Qualifying";
        if (Regex.IsMatch(lower, @"\bqualifying\b|\bquali\b")) return "Qualifying";
        if (Regex.IsMatch(lower, @"\bwarm\s*up\b")) return "Warm Up";
        // Pre-show programmes that are not race sessions (e.g. MotoGP "Gear Up" show)
        if (Regex.IsMatch(lower, @"\bgear[\s\-_.]*up\b")) return "Pre-Show";
        // Numbered races, before the bare Race check. Superbike rounds run two
        // full races on the same weekend, so a release that only resolves to
        // "Race" can be imported against the wrong one. The ordinal has to
        // follow the word race: "Day One" is whole-day coverage, not race one.
        if (Regex.IsMatch(lower, @"\brace\s*(1|one)\b")) return "Race 1";
        if (Regex.IsMatch(lower, @"\brace\s*(2|two)\b")) return "Race 2";
        // Race — grand prix/gp safe here because practice/qualifying/sprint already matched above
        if (Regex.IsMatch(lower, @"\brace\b|\bgrand\s*prix\b|\bgp\b(?!\s*of)")) return "Race";
        if (Regex.IsMatch(lower, @"\bpre\s*season\s+test")) return "Pre-Season Testing";

        return null;
    }
}

/// <summary>
/// Pattern definition for matching sports filenames
/// </summary>
public class SportsPattern
{
    public required string Sport { get; set; }
    public string? Organization { get; set; }
    public required Regex Pattern { get; set; }
    public required Func<Match, string> TitleBuilder { get; set; }
    /// <summary>Optional: extracts the round number from the match (for motorsport).</summary>
    public Func<Match, int?>? RoundExtractor { get; set; }
    /// <summary>Optional: extracts the location/venue name from the match.</summary>
    public Func<Match, string?>? LocationExtractor { get; set; }
    /// <summary>Optional: extracts the session type from the match (Race, Qualifying, Sprint, etc.).</summary>
    public Func<Match, string?>? SessionExtractor { get; set; }
    /// <summary>Optional: reads the organization from the match. Null keeps <see cref="Organization"/>.</summary>
    public Func<Match, string?>? OrganizationExtractor { get; set; }
}

/// <summary>
/// Result of parsing a sports filename
/// </summary>
public class SportsParseResult
{
    public required string OriginalFilename { get; set; }
    public string? EventTitle { get; set; }
    public string? Sport { get; set; }
    public string? Organization { get; set; }
    public DateTime? EventDate { get; set; }
    public int? EventYear { get; set; }
    /// <summary>
    /// End year for season spans (e.g., 2026 for "2025-2026" season).
    /// When set, the release should match events where EventYear falls within [EventYear, SeasonYearEnd].
    /// </summary>
    public int? SeasonYearEnd { get; set; }
    /// <summary>
    /// Round number for motorsport and other round-based sports.
    /// Treated like S/E numbers — if present, used as the primary matching criterion against EpisodeNumber.
    /// </summary>
    public int? RoundNumber { get; set; }
    /// <summary>
    /// Location/venue extracted from the filename (e.g., "Jeddah", "Miami", "Thailand").
    /// Used as a tiebreaker when round number alone is insufficient.
    /// </summary>
    public string? Location { get; set; }
    /// <summary>
    /// Session type for motorsport (Race, Qualifying, Sprint, Practice 1, etc.).
    /// Used to disambiguate events sharing the same round number.
    /// </summary>
    public string? Session { get; set; }
    /// <summary>
    /// Canonical event id ("ev-2336155") extracted from a release naming
    /// standard token (sportarr-ev-2336155). Authoritative when present -
    /// matchers compare it against Event.ExternalId and skip fuzzy logic.
    /// </summary>
    public string? SportarrEventId { get; set; }
    /// <summary>
    /// Canonical league id ("lg-000123") from a pack release token.
    /// </summary>
    public string? SportarrLeagueId { get; set; }
    public int Confidence { get; set; } // 0-100
    public string? MatchedPattern { get; set; }
}

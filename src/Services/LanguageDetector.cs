using System.Text.RegularExpressions;

namespace Sportarr.Api.Services;

/// <summary>
/// Detects language from release titles via pattern matching on common
/// scene tags (e.g. "FR", "FRENCH", "MULTI", "DUAL").
/// </summary>
public static class LanguageDetector
{
    // Language detection patterns - order matters (more specific first)
    private static readonly (string Language, Regex Pattern)[] LanguagePatterns = new[]
    {
        // Multi-language indicators
        ("Multi", new Regex(@"\b(MULTI|MULTi|MULTILANG|MULTiLANG)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        // Note: "DL" alone is too ambiguous - matches WEB-DL. Only match explicit dual audio patterns.
        ("Dual Audio", new Regex(@"\b(DUAL[\.\-\s]?AUDIO|DUAL[\.\-\s]?LANG|DualAudio)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),

        // Specific languages (alphabetical, with common scene naming patterns).
        //
        // Bare two-letter codes are gone, for the same reason "DE" and "DL"
        // already were. Every one of them collides with something that turns up
        // in a sports title: "NO" and "IT" and "HE" and "HI" are ordinary
        // English words, "PL" is the Premier League, "AR" and "ID" and "CN" are
        // team and identifier abbreviations. A release tagged with none of them
        // was being assigned a language it does not have, which then rejected a
        // perfectly good release or picked the wrong one. The three-letter and
        // spelled-out forms are what release groups actually use.
        ("Arabic", new Regex(@"\b(ARABIC|ARA)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Chinese", new Regex(@"\b(CHINESE|CHI|MANDARIN|CANTONESE)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Czech", new Regex(@"\b(CZECH|CZE)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Danish", new Regex(@"\b(DANISH|DAN)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Dutch", new Regex(@"\b(DUTCH|NLD|FLEMISH)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Finnish", new Regex(@"\b(FINNISH|FIN)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("French", new Regex(@"\b(FRENCH|FRE|TRUEFRENCH|VFF|VFQ|VF2|VOSTFR)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        // Note: Removed "DL" - too ambiguous, conflicts with WEB-DL.
        // Note: Removed bare "DE" - collides with the French word "de" in
        // titles like "Tour De France". Real German scene tags are GERMAN/GER/DEUTSCH.
        ("German", new Regex(@"\b(GERMAN|GER|DEUTSCH)\b(?![\.\-]?SUB)", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Greek", new Regex(@"\b(GREEK|GRE)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Hebrew", new Regex(@"\b(HEBREW|HEB)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Hindi", new Regex(@"\b(HINDI|HIN)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Hungarian", new Regex(@"\b(HUNGARIAN|HUN)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Indonesian", new Regex(@"\b(INDONESIAN|IND)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Italian", new Regex(@"\b(ITALIAN|ITA)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Japanese", new Regex(@"\b(JAPANESE|JAP|JPN)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Korean", new Regex(@"\b(KOREAN|KOR)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Norwegian", new Regex(@"\b(NORWEGIAN|NOR)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Persian", new Regex(@"\b(PERSIAN|PER|FARSI)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Polish", new Regex(@"\b(POLISH|POL)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Portuguese", new Regex(@"\b(PORTUGUESE|POR|PTBR|PT-BR)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Romanian", new Regex(@"\b(ROMANIAN|ROM)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Russian", new Regex(@"\b(RUSSIAN|RUS)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Spanish", new Regex(@"\b(SPANISH|SPA|ESP|LATINO|CASTELLANO|LATAM)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Swedish", new Regex(@"\b(SWEDISH|SWE|SV)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Tamil", new Regex(@"\b(TAMIL|TAM|TA)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Telugu", new Regex(@"\b(TELUGU|TEL|TE)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Thai", new Regex(@"\b(THAI|THA|TH)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Turkish", new Regex(@"\b(TURKISH|TUR|TR)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Ukrainian", new Regex(@"\b(UKRAINIAN|UKR|UK)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Vietnamese", new Regex(@"\b(VIETNAMESE|VIE|VI)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),

        // English should be detected but only if explicitly mentioned
        // Most English releases don't say "English" - they're assumed English by default
        ("English", new Regex(@"\b(ENGLISH|ENG|EN)\b(?![\.\-]?SUB)", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
    };

    // Words that turn a nationality into the name of a competition rather
    // than a language tag: "Spanish Grand Prix", "French Open", "Italian GP".
    private static readonly Regex EventContextAfterLanguage = new Regex(
        @"^[\.\-\s_]*(GRAND[\.\-\s_]*PRIX|GP|OPEN|CUP|MASTERS|DERBY|LEAGUE|CHAMPIONSHIP|CLASSIC|SUPER[\.\-\s_]*CUP|TOUR)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Spelled-out language names. Many of them are also nationality words,
    // so a location table can hold the same word.
    private static readonly HashSet<string> LanguageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Arabic", "Chinese", "Czech", "Danish", "Dutch", "English", "Finnish",
        "Flemish", "French", "German", "Deutsch", "Greek", "Hebrew", "Hindi",
        "Hungarian", "Indonesian", "Italian", "Japanese", "Korean", "Norwegian",
        "Persian", "Polish", "Portuguese", "Romanian", "Russian", "Spanish",
        "Swedish", "Thai", "Turkish", "Ukrainian", "Vietnamese"
    };

    // Words that follow a language tag in a release name: resolution,
    // source, codec, audio, dub and subtitle marks, and language codes.
    // Broadcaster names are not here. "Hungarian.Sky.Race" names a place.
    private static readonly HashSet<string> ReleaseTrailerWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "web", "webrip", "webdl", "dl", "hdtv", "pdtv", "sdtv", "dsr", "hdrip",
        "bluray", "blu", "bdrip", "brrip", "dvdrip", "dvd", "uhd", "fhd", "hd",
        "sd", "hdr", "sdr", "dv", "4k", "x264", "x265", "h264", "h265", "h",
        "x", "hevc", "avc", "xvid", "aac", "ac3", "eac3", "dd", "ddp", "dts",
        "truehd", "atmos", "mp3", "mp4", "mkv", "ts", "ws", "dubbed", "dub",
        "subbed", "sub", "subs", "multi", "dual", "audio", "proper", "repack",
        "internal", "readnfo", "complete", "ger", "eng", "fre", "fr", "ita",
        "spa", "esp", "nld", "pol", "por", "rus", "jpn", "chi", "kor", "hun",
        "tur", "dan", "fin", "swe", "nor", "cze", "vff", "vfq", "vostfr",
        "truefrench", "latino", "castellano", "hdr10", "hdr10plus", "ac3d",
        "dtsd", "dvbrip", "dvb", "satrip", "ml", "amzn", "webhd",
        "hdtvrip", "ddp5", "dd5", "remux", "uncut", "doku", "dubbing"
    };

    // Resolution, frame rate and codec forms with a number in them.
    private static readonly Regex ReleaseTrailerPattern = new Regex(
        @"^(\d{3,4}[pi]|\d{2,3}fps|\d{1,2}bit|[hx]26[45]|ddp?\d*|e?ac3|aac\d*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NextWord = new Regex(
        @"\G[^A-Za-z0-9]*([A-Za-z0-9]+)", RegexOptions.Compiled);

    // A release group that follows a language tag: "GERMAN-GROUP". A
    // competition or session word is not a group: "Japanese-GP".
    private static readonly Regex GroupAfterLanguage = new Regex(
        $@"(?<=\b(?:{string.Join("|", LanguageNames)}))-(?!(?:gp|grand|prix|race|sprint|qualifying|quali|practice|fp[1-3]|q[1-3]|shootout|rennen|qualifikation|training|course|gara|carrera|corrida)$)[A-Za-z0-9]+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Tells if the word at this position of a release title is a language
    /// tag. A language name is a tag only at the end of the title, or when
    /// a release trailer word follows it. "Rennen.GERMAN.1080p" is a tag.
    /// "German.Grand.Prix" and "Hungarian.Free.Practice" name a place.
    /// </summary>
    internal static bool IsLanguageTag(string title, int index, int length)
    {
        if (!LanguageNames.Contains(title.Substring(index, length)))
            return false;

        var next = NextWord.Match(title, index + length);
        if (!next.Success)
            return true;

        var word = next.Groups[1].Value;
        return ReleaseTrailerWords.Contains(word) ||
               ReleaseTrailerPattern.IsMatch(word) ||
               LanguageNames.Contains(word);
    }

    /// <summary>
    /// Removes a release group that follows a language tag, so that the tag
    /// ends the title. Normalizers that turn "-" into a space lose the
    /// group mark otherwise.
    /// </summary>
    internal static string RemoveGroupAfterLanguage(string title) =>
        GroupAfterLanguage.Replace(title, "");

    // Subtitle-only indicators (these should not be treated as audio language)
    private static readonly Regex SubtitleOnlyPattern = new Regex(
        @"\b(SUBBED|SUB|SUBS|SUBTITLED|VOSTFR|HARDSUB|SOFTSUB|[\w]+[\.\-]SUB)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Languages by the numeric id custom formats use, the same list the TRaSH
    /// guides publish. The v3 API returns this list too.
    /// </summary>
    internal static readonly (int Id, string Name)[] CustomFormatLanguages =
    {
        (0, "Unknown"),
        (1, "English"),
        (2, "French"),
        (3, "Spanish"),
        (4, "German"),
        (5, "Italian"),
        (6, "Danish"),
        (7, "Dutch"),
        (8, "Japanese"),
        (9, "Icelandic"),
        (10, "Chinese"),
        (11, "Russian"),
        (12, "Polish"),
        (13, "Vietnamese"),
        (14, "Swedish"),
        (15, "Norwegian"),
        (16, "Finnish"),
        (17, "Turkish"),
        (18, "Portuguese"),
        (19, "Flemish"),
        (20, "Greek"),
        (21, "Korean"),
        (22, "Hungarian"),
        (23, "Hebrew"),
        (24, "Lithuanian"),
        (25, "Czech"),
        (26, "Arabic"),
        (27, "Hindi"),
        (28, "Bulgarian"),
        (29, "Malayalam"),
        (30, "Ukrainian"),
        (31, "Slovak"),
        (32, "Thai"),
        (33, "Portuguese (Brazil)"),
        (34, "Spanish (Latino)"),
        (35, "Romanian"),
        (36, "Latvian"),
        (37, "Persian"),
        (38, "Catalan"),
        (39, "Croatian"),
        (40, "Serbian"),
        (41, "Bosnian"),
        (42, "Estonian"),
        (43, "Tamil"),
        (44, "Indonesian"),
        (45, "Macedonian"),
        (46, "Slovenian"),
        (-2, "Original"),
    };

    /// <summary>
    /// The language that <see cref="DetectLanguage"/> reports for a custom
    /// format id. Grab-time and rename-time evaluation both use this.
    /// </summary>
    public static string? NameForCustomFormatId(int id) => id switch
    {
        -2 => "English", // Original language. For sports that is English.
        0 => "English",  // Unknown, treated as English.
        // Titles do not tell these variants apart from the main language.
        19 => "Dutch",
        33 => "Portuguese",
        34 => "Spanish",
        _ => CustomFormatLanguages.FirstOrDefault(l => l.Id == id).Name
    };

    /// <summary>
    /// Detect language from a release title.
    /// Returns null if no language detected (assume English for unmarked releases).
    /// </summary>
    public static string? DetectLanguage(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;

        // Check for subtitle-only indicators first
        // If the language appears only as a subtitle indicator, don't return it as the main language
        var hasSubIndicator = SubtitleOnlyPattern.IsMatch(title);

        foreach (var (language, pattern) in LanguagePatterns)
        {
            if (pattern.IsMatch(title))
            {
                // For non-English languages, check if it's subtitle-only
                if (language != "English" && language != "Multi" && language != "Dual Audio")
                {
                    // If subtitle indicator present, check if this language appears as subtitle
                    // e.g., "Movie.Name.1080p.GER.SUBS" should not be marked as German
                    // Every occurrence is judged on its own. Looking at the
                    // first alone lost a bare GERMAN tag at the end of a
                    // title that opened with "German Cup", and nationality
                    // plus competition word is common in sports titles.
                    var bareTag = false;
                    foreach (Match match in pattern.Matches(title))
                    {
                        var afterMatch = title.Substring(match.Index + match.Length);
                        // If SUB/SUBS immediately follows, it's subtitle-only
                        if (Regex.IsMatch(afterMatch, @"^[\.\-\s]*(SUB|SUBS)\b", RegexOptions.IgnoreCase))
                        {
                            continue;
                        }

                        // A nationality naming the event is not an audio
                        // tag. The Spanish Grand Prix, the French Open and
                        // the Italian GP were all scored as non-English
                        // releases, so English-targeting formats missed
                        // them and language penalties fired.
                        if (EventContextAfterLanguage.IsMatch(afterMatch))
                        {
                            continue;
                        }

                        bareTag = true;
                        break;
                    }

                    if (!bareTag)
                    {
                        continue;
                    }
                }

                return language;
            }
        }

        // No explicit language found - default to English.
        // Most releases without explicit language tags are English.
        return "English";
    }

    /// <summary>
    /// Detect all languages mentioned in a release title.
    /// Useful for multi-language releases.
    /// </summary>
    public static List<string> DetectAllLanguages(string title)
    {
        var languages = new List<string>();

        if (string.IsNullOrWhiteSpace(title))
            return languages;

        foreach (var (language, pattern) in LanguagePatterns)
        {
            if (pattern.IsMatch(title))
            {
                // Skip duplicate language categories
                if (language == "Dual Audio" && languages.Contains("Multi"))
                    continue;

                languages.Add(language);
            }
        }

        return languages;
    }
}

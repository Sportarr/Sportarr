using System.Text;
using System.Text.RegularExpressions;

namespace Sportarr.Api.Helpers;

/// <summary>
/// Russian names of the winter World Cup disciplines. Russian trackers title
/// these races in Russian, so the search and the matcher need the Russian
/// words beside the English ones.
/// </summary>
public static class WinterSportsNames
{
    private static readonly Regex BiathlonPattern = Build(@"\bБиатлон\b");
    private static readonly Regex AlpinePattern = Build(@"\bГорные[\s._-]*лыжи\b");
    private static readonly Regex CrossCountryPattern = Build(@"\bЛыжные[\s._-]*гонки\b");
    private static readonly Regex JumpingPattern = Build(@"\bПрыжки\b");
    private static readonly Regex WorldCupPattern = Build(@"\bКубок[\s._-]*мира\b|\bWorld[\s._-]*Cup\b");
    private static readonly Regex MensPattern = Build(@"\bМужчины\b");
    private static readonly Regex WomensPattern = Build(@"\bЖенщины\b");

    // The English alpine form stays with IsAlpineRelease in
    // LeagueReleaseNamePolicy, so only the three other leagues are read here.
    private static readonly Regex EnglishBiathlonPattern = Build(@"\bBiathlon\b");
    private static readonly Regex EnglishCrossCountryPattern = Build(@"\bCross[\s._-]*Country\b");
    private static readonly Regex EnglishJumpingPattern = Build(@"\bSki[\s._-]*Jump(?:ing)?\b");

    // "4x6km" reads as one value, so a 4x6 relay and a 6km + 7.5km relay of
    // the same day stay two different races.
    private static readonly Regex DistancePattern =
        Build(@"(?<!\w)(?<value>\d+[xх]\d+(?:[.,]\d+)?|\d+(?:[.,]\d+)?)\s*(?:км|km)\b");
    private static readonly Regex HillSizePattern = Build(@"\bHS[\s._-]*(?<value>\d{2,3})\b");

    // "Кубок мира 2026-27. 3-й этап" is a season span and a stage ordinal,
    // not a date. The lookbehind keeps the tail of a season span ("27") from
    // reading as a day, and the kilometre unit keeps "7.5 км" a distance.
    private static readonly Regex DayMonthPattern = Build(
        @"(?<![0-9._/-])(?<day>0?[1-9]|[12][0-9]|3[01])[\s._/-]+(?<month>0?[1-9]|1[0-2])(?![0-9])(?!\s*(?:км|km)\b)");

    // A year-first date ("2017.12.13") is invisible to DayMonthPattern:
    // every part of it sits behind a dot or a digit. It is its own shape.
    private static readonly Regex YearFirstDayMonthPattern = Build(
        @"(?<![\d._/-])(?<year>(?:19|20)\d{2})[\s._/-]+(?<month>0?[1-9]|1[0-2])[\s._/-]+(?<day>0?[1-9]|[12][0-9]|3[01])(?![\d])(?!\s*(?:км|km)\b)");

    // A season span names two years, with a two- or four-digit tail: "2026-27",
    // "2026/27" and "2026-2027" all name the 2026/27 season. A stage ordinal
    // ("3-й этап") and a distance are not years.
    private static readonly Regex SeasonSpanPattern = Build(
        @"(?<!\d)(?<start>(?:19|20)\d{2})\s*[-/]\s*(?<end>\d{2}|\d{4})(?!\d)");
    // A 19xx/20xx run beside a resolution digit is a pixel count:
    // "1920x1080", "2048x858" and "1080x1920" name no season year.
    private static readonly Regex YearWordPattern = Build(
        @"(?<!\d)(?<!\d\s*[xх*]\s*)(?:19|20)\d{2}(?!\d)(?!\s*[xх*]\s*\d)");

    // "3-й этап" is the stage ordinal, the Russian form of the event's round.
    private static readonly Regex StageOrdinalPattern = Build(
        @"(?<!\d)(?<stage>\d{1,2})\s*-?\s*й\s+этап");

    // Championships, Continental Cup, Junior and Summer Grand Prix circuits
    // share the sport prefix with the four World Cup leagues.
    private static readonly Regex OtherSeriesPattern = Build(
        @"\bChampionship|\bContinental\b|\bJunior\b|\bSummer[\s._-]*Grand[\s._-]*Prix");

    // The Annecy biathlon stage runs from Le Grand-Bornand, and the hub
    // titles the city in four spellings. The stage is one venue, so every
    // spelling of it, with or without the article, carries the same three
    // Russian forms.
    private static readonly string[] AnnecyStageForms =
        { "Анси", "Гран-Борнан", "Ле-Гран-Борнан" };

    // The venues of the four World Cup circuits in the forms the Russian
    // titles write them; a venue can hold more than one accepted spelling.
    // A venue with no listed form is unknown to the guard: absence from a
    // title proves nothing.
    private static readonly Dictionary<string, string[]> VenueForms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Madonna di Campiglio"] = new[] { "Мадонна-ди-Кампильо" },
        ["St. Moritz"] = new[] { "Санкт-Мориц" },
        ["Annecy"] = AnnecyStageForms,
        ["Le Grand-Bornand"] = AnnecyStageForms,
        ["Le Grand Bornand"] = AnnecyStageForms,
        ["Annecy-Le Grand-Bornand"] = AnnecyStageForms,
        ["Annecy-Le Grand Bornand"] = AnnecyStageForms,
        ["Grand-Bornand"] = AnnecyStageForms,
        ["Grand Bornand"] = AnnecyStageForms,
        ["Davos"] = new[] { "Давос" },
        ["Engelberg"] = new[] { "Энгельберг" },
        ["Courchevel"] = new[] { "Куршевель" },
        ["Val di Fassa"] = new[] { "Валь-ди-Фасса" },
        ["Val d'Isere"] = new[] { "Валь-д'Изер", "Валь-д-Изер", "Вал-д-Изер" },
        ["Alta Badia"] = new[] { "Альта-Бадия" },
        ["Kitzbuhel"] = new[] { "Кицбюэль", "Китцбюэль" },
        ["Bormio"] = new[] { "Бормио" },
        ["Kvitfjell"] = new[] { "Квитфьелль" },
        ["Ruhpolding"] = new[] { "Рупольдинг" },
        ["Pokljuka"] = new[] { "Поклюка" },
        ["Hochfilzen"] = new[] { "Хохфильцен" },
        ["Oberhof"] = new[] { "Оберхоф" },
        ["Kontiolahti"] = new[] { "Контиолахти", "Контиоляхти" },
        ["Titisee-Neustadt"] = new[] { "Титизе-Нойштадт" },
        ["Planica"] = new[] { "Планица" },
    };

    // The venue forms and keys folded once, at startup, so the venue guard
    // folds the title once and tests every cached form against it. The
    // folded form set names the venue: entries that share a form are two
    // spellings of one venue, not two venues.
    private static readonly (string[] PaddedFoldedForms, string PaddedFoldedKey, HashSet<string> FoldedForms)[] FoldedVenues =
        VenueForms.Select(entry => (
            entry.Value.Select(form => $" {Fold(form)} ").ToArray(),
            $" {Fold(entry.Key)} ",
            entry.Value.Select(Fold).ToHashSet(StringComparer.Ordinal))).ToArray();

    // "St." abbreviates "Saint" in venue names, so the key word "st" reads
    // as "saint": "Saint Moritz" resolves like "St. Moritz".
    private static readonly Dictionary<string, string> WordAbbreviations = new(StringComparer.Ordinal)
    {
        ["st"] = "saint",
    };

    // Longest phrases come first. "Гигантский слалом" has to win over
    // "Слалом" and "Командный спринт" over "Спринт". The Single words are
    // read before "Relay": the hub holds "Mixed Relay" and "Single Mixed
    // Relay" on one day, and the Single word is the only thing that tells
    // them apart.
    private static readonly (Regex Pattern, string[] Tokens)[] WordTable =
    {
        (Build(@"\bГигантский[\s._-]*Слалом\b|\bGiant[\s._-]*Slalom\b"), new[] { "Giant Slalom" }),
        (Build(@"\bКомандный[\s._-]*Спринт\b|\bTeam[\s._-]*Sprint\b"), new[] { "Team Sprint" }),
        (Build(@"\bГонка[\s._-]*Преследования\b|\bPursuit\b"), new[] { "Pursuit" }),
        (Build(@"\bИндивидуальные[\s._-]*Соревнования\b|\bИндивидуальная[\s._-]*Гонка\b|\bIndividual\b"), new[] { "Individual" }),
        (Build(@"\bСкоростной[\s._-]*Спуск\b|\bDownhill\b"), new[] { "Downhill" }),
        (Build(@"\bКлассический[\s._-]*Стиль\b|\bClassic\b"), new[] { "Classic" }),
        (Build(@"\bСвободный[\s._-]*Стиль\b|\bFree\b"), new[] { "Free" }),
        (Build(@"\bМасс[\s._-]*Старт\b|\bMass[\s._-]*Start\b"), new[] { "Mass Start" }),
        (Build(@"\bСупер[\s._-]*Гигант\b|\bSuper[\s._-]*G\b"), new[] { "Super G" }),
        (Build(@"\bКвалификация\b|\bQualification\b"), new[] { "Qualification" }),
        (Build(@"\bSingle[\s._-]*Mixed\b|\bОдиночная\b"), new[] { "Single" }),
        // "Сингл-микст" is the race itself, not a modifier, so it reads as
        // both words of the single mixed relay.
        (Build(@"\bСингл[\s._-]*Микст\b"), new[] { "Single", "Relay" }),
        (Build(@"\bЭстафета\b|\bRelay\b"), new[] { "Relay" }),
        (Build(@"\bСпринт\b|\bSprint\b"), new[] { "Sprint" }),
        (Build(@"\bСлалом\b|\bSlalom\b"), new[] { "Slalom" }),
        (Build(@"\bФиналы?\b|\bFinals?\b"), new[] { "Final" }),
    };

    // Session words name a stage of a race day, not a place: "Qualifying -
    // Hochfilzen" and "Practice - Planica" title the session first. The
    // WordTable words are format words beside these.
    private static readonly Regex SessionWordPattern = Build(
        @"\bQualifying\b|\bHeats?\b|\bPractice\b|\bRuns?\b|\bTeam\b|\bTraining\b");

    private static readonly Regex LargeHillPattern = Build(@"\bLarge[\s._-]*Hill\b");
    private static readonly Regex NormalHillPattern = Build(@"\bNormal[\s._-]*Hill\b");

    /// <summary>
    /// True when the league name names one of the four World Cup leagues.
    /// The sport prefix alone is not enough: "FIS Ski Jumping World
    /// Championships" and "FIS Alpine Ski World Championships" share the
    /// prefix but are not World Cup leagues.
    /// </summary>
    public static bool IsWorldCupLeague(string? leagueName) =>
        !string.IsNullOrWhiteSpace(leagueName) &&
        leagueName.Contains("World Cup", StringComparison.OrdinalIgnoreCase) &&
        !OtherSeriesPattern.IsMatch(leagueName);

    /// <summary>
    /// The query a Russian tracker answers for one World Cup league, or null
    /// when the league is not one of the four.
    /// </summary>
    public static string? SearchQuery(string? leagueName)
    {
        if (string.IsNullOrWhiteSpace(leagueName)) return null;
        if (!IsWorldCupLeague(leagueName)) return null;
        if (leagueName.Contains("FIS Alpine Ski", StringComparison.OrdinalIgnoreCase)) return "Горные лыжи Кубок мира";
        if (leagueName.Contains("FIS Cross-Country Ski", StringComparison.OrdinalIgnoreCase)) return "Лыжные гонки Кубок мира";
        if (leagueName.Contains("FIS Ski Jumping", StringComparison.OrdinalIgnoreCase)) return "Прыжки с трамплина";
        if (leagueName.Contains("Biathlon World Cup", StringComparison.OrdinalIgnoreCase)) return "Биатлон Кубок мира";
        return null;
    }

    /// <summary>
    /// The league key the sport name in the title names, or null.
    /// "Прыжки" also reads the full "Прыжки на лыжах с трамплина".
    /// </summary>
    public static string? ReleaseLeagueKey(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        if (BiathlonPattern.IsMatch(title)) return "BiathlonWorldCup";
        if (AlpinePattern.IsMatch(title)) return "FISAlpine";
        if (CrossCountryPattern.IsMatch(title)) return "FISCrossCountry";
        if (JumpingPattern.IsMatch(title)) return "FISSkiJumping";
        if (EnglishBiathlonPattern.IsMatch(title)) return "BiathlonWorldCup";
        if (EnglishCrossCountryPattern.IsMatch(title)) return "FISCrossCountry";
        if (EnglishJumpingPattern.IsMatch(title)) return "FISSkiJumping";
        return null;
    }

    public static bool IsRelease(string? title) => ReleaseLeagueKey(title) != null;

    public static bool IsWorldCup(string? title) =>
        !string.IsNullOrWhiteSpace(title) && WorldCupPattern.IsMatch(title);

    /// <summary>
    /// Мужчины / Женщины as Men / Women. Null when both appear. One upload
    /// can hold the men's and the women's race, and neither word alone picks
    /// one of them.
    /// </summary>
    public static string? Gender(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var hasMen = MensPattern.IsMatch(title);
        var hasWomen = WomensPattern.IsMatch(title);
        if (hasMen && hasWomen) return null;
        if (hasMen) return "Men";
        if (hasWomen) return "Women";
        return null;
    }

    /// <summary>
    /// Race distances as "15", "12.5" or "4x6". Two events of the same sport,
    /// gender and date can differ only by the distance, so the conflict check
    /// compares them when both sides state one.
    /// </summary>
    public static HashSet<string> Distances(string? title) => Extract(DistancePattern, title);

    /// <summary>
    /// Hill sizes as "140" from "HS 140".
    /// </summary>
    public static HashSet<string> HillSizes(string? title) => Extract(HillSizePattern, title);

    /// <summary>
    /// The hill class a title names, read from "Large Hill" / "Normal Hill"
    /// or from an HS number. 120 m and up is a large hill, below that a
    /// normal hill. Two events of one day can differ only by the class.
    /// </summary>
    public static string? HillClass(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        if (LargeHillPattern.IsMatch(title)) return "Large";
        if (NormalHillPattern.IsMatch(title)) return "Normal";
        var sizes = HillSizes(title);
        if (sizes.Count == 0) return null;
        return sizes.Any(size => int.TryParse(size, out var metres) && metres >= 120) ? "Large" : "Normal";
    }

    /// <summary>
    /// True when the title carries a day and month, day-first or
    /// year-first, with or without the year: "23.12.2026", "23.12" or
    /// "2026.12.23".
    /// </summary>
    public static bool NamesDayAndMonth(string? title) =>
        !string.IsNullOrWhiteSpace(title) &&
        (DayMonthPattern.IsMatch(title) || YearFirstDayMonthPattern.IsMatch(title));

    /// <summary>
    /// The years the title's season or year words name. "2026-27" and
    /// "2026/27" name both ends of the span, "2026" names one year. Empty
    /// when the title names no year.
    /// </summary>
    public static HashSet<int> SeasonYears(string? title)
    {
        var years = new HashSet<int>();
        if (string.IsNullOrWhiteSpace(title)) return years;
        foreach (Match match in SeasonSpanPattern.Matches(title))
        {
            years.Add(int.Parse(match.Groups["start"].Value));
            var end = int.Parse(match.Groups["end"].Value);
            years.Add(end < 100 ? 2000 + end : end);
        }
        foreach (Match match in YearWordPattern.Matches(title))
            years.Add(int.Parse(match.Value));
        return years;
    }

    /// <summary>
    /// True when the title's season span is not the season of the event
    /// date. A span names its head year's autumn and its tail year's
    /// spring, so "2025-26" is not the season of a December 2026 race.
    /// </summary>
    public static bool SeasonSpanOfAnotherSeason(string? title, DateTime eventDate)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        var seasonHead = eventDate.Month >= 7 ? eventDate.Year : eventDate.Year - 1;
        foreach (Match match in SeasonSpanPattern.Matches(title))
            if (int.Parse(match.Groups["start"].Value) != seasonHead) return true;
        return false;
    }

    /// <summary>
    /// The stage ordinal the title names, "3" from "3-й этап". Null when the
    /// title names no stage.
    /// </summary>
    public static int? StageOrdinal(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var match = StageOrdinalPattern.Match(title);
        return match.Success ? int.Parse(match.Groups["stage"].Value) : null;
    }

    /// <summary>
    /// The accepted Russian forms of the venue, empty when the table lists
    /// no form for it. The lookup ignores case, diacritics and a country
    /// suffix, with or without a comma: "Kitzbühel", "davos, switzerland",
    /// "Davos Switzerland" and "Saint Moritz" resolve like "Kitzbuhel",
    /// "Davos" and "St. Moritz".
    /// </summary>
    public static string[] VenueForm(string? location)
    {
        if (string.IsNullOrWhiteSpace(location)) return Array.Empty<string>();
        var trimmed = location.Trim();
        if (VenueForms.TryGetValue(trimmed, out var exact)) return exact;
        // A Location can carry a country suffix after a comma.
        foreach (var part in trimmed.Split(','))
        {
            var partTrimmed = part.Trim();
            if (partTrimmed.Length == 0) continue;
            if (VenueForms.TryGetValue(partTrimmed, out var byPart)) return byPart;
            var folded = Fold(partTrimmed);
            if (folded.Length == 0) continue;
            foreach (var (key, forms) in VenueForms)
                if (Fold(key) == folded) return forms;
        }
        // A country suffix without a comma, or an abbreviated key word:
        // "Davos Switzerland" and "Saint Moritz" read as "Davos" and
        // "St. Moritz". A key resolves when every word of it reads as a
        // word of the location, equal or through WordAbbreviations.
        var words = Fold(trimmed).Split(' ');
        foreach (var (key, forms) in VenueForms)
        {
            var keyWords = Fold(key).Split(' ');
            if (keyWords.All(word => words.Any(w => w == word ||
                WordAbbreviations.TryGetValue(word, out var expansion) &&
                w.StartsWith(expansion, StringComparison.Ordinal))))
                return forms;
        }
        return Array.Empty<string>();
    }

    /// <summary>
    /// True when the title names any of the venue's accepted Russian forms.
    /// </summary>
    public static bool NamesVenueForm(string title, string[] forms)
    {
        var folded = $" {Fold(title)} ";
        return forms.Any(form => folded.Contains($" {Fold(form)} "));
    }

    /// <summary>
    /// True when the title names a listed venue other than the event's own:
    /// a Russian form of one, or the English venue name of one. Every
    /// spelling of the event's venue is the venue itself, so an entry that
    /// carries a form the event's own forms also carry is not counted as a
    /// different venue. The title is folded once for the check.
    /// </summary>
    public static bool NamesAnotherVenue(string title, string[] ownForms)
    {
        var folded = $" {Fold(title)} ";
        var ownFolded = ownForms.Select(Fold).ToHashSet(StringComparer.Ordinal);
        if (ownFolded.Count > 0 && ownFolded.Any(form => folded.Contains($" {form} ")))
            return false;
        foreach (var (paddedForms, paddedKey, entryForms) in FoldedVenues)
        {
            if (entryForms.Overlaps(ownFolded)) continue;
            if (paddedForms.Any(form => folded.Contains(form))) return true;
            if (folded.Contains(paddedKey)) return true;
        }
        return false;
    }

    /// <summary>
    /// Discipline and format words as the shared tokens an English event
    /// title and a Russian release title both map onto.
    /// </summary>
    public static HashSet<string> CanonicalWords(string? title)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(title)) return tokens;
        var taken = new List<(int Start, int End)>();
        foreach (var (pattern, entries) in WordTable)
        {
            foreach (Match match in pattern.Matches(title))
            {
                if (taken.Any(span => match.Index < span.End && span.Start < match.Index + match.Length))
                    continue;
                taken.Add((match.Index, match.Index + match.Length));
                foreach (var token in entries)
                    tokens.Add(token);
            }
        }
        return tokens;
    }

    /// <summary>
    /// True when the title reads as a session or format word rather than a
    /// place: "Qualifying", "Heat", "Practice", "Run", "Team", "Training",
    /// or one of the discipline words of the table.
    /// </summary>
    public static bool NamesSessionOrFormatWord(string? title) =>
        !string.IsNullOrWhiteSpace(title) &&
        (SessionWordPattern.IsMatch(title) || CanonicalWords(title).Count > 0);

    private static HashSet<string> Extract(Regex pattern, string? title)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(title)) return values;
        foreach (Match match in pattern.Matches(title))
            // The hub writes "4x7.5km" with a Latin x and a dot; a Russian
            // title writes "4х7,5 км" with a Cyrillic х and a comma. All of
            // them fold onto one value, or the distance guard rejects the
            // release of the very race it names.
            values.Add(match.Groups["value"].Value
                .Replace(',', '.')
                .Replace('х', 'x')
                .Replace('Х', 'x')
                .Replace('X', 'x'));
        return values;
    }

    // Decompose first and drop the marks, so a diacritic folds onto its
    // base letter: "üh" reads as "uh".
    private static string Fold(string value)
    {
        var withoutMarks = Regex.Replace(
            value.Normalize(NormalizationForm.FormD), @"\p{M}+", string.Empty);
        return Regex.Replace(withoutMarks.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ").Trim();
    }

    private static Regex Build(string pattern) =>
        new(pattern, RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
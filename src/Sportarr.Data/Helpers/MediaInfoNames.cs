namespace Sportarr.Api.Helpers;

/// <summary>
/// The names that the integration API uses for codecs and languages.
///
/// A file record can get its codec from the probe, from a release name or
/// from a file name, and each source spells the same codec its own way
/// ("h264", "x264", "AVC"). These methods give one spelling for each codec,
/// so a consumer gets the same value whatever the source was. The values are
/// the ones that docs/development/integration-api.md lists.
/// </summary>
public static class MediaInfoNames
{
    /// <summary>
    /// The video codec name, from a probe codec name or a release token.
    /// Returns null for an empty value. Returns an unknown value unchanged.
    /// </summary>
    public static string? VideoCodec(string? value)
    {
        if (IsEmpty(value)) return null;
        var trimmed = value.Trim();
        var key = trimmed.ToUpperInvariant().Replace(" ", "").Replace(".", "").Replace("-", "");
        return key switch
        {
            "X264" or "H264" or "AVC" or "AVC1" => "H.264",
            "X265" or "H265" or "HEVC" or "HVC1" or "HEV1" => "HEVC",
            "AV1" => "AV1",
            "VP8" => "VP8",
            "VP9" => "VP9",
            "MPEG2" or "MPEG2VIDEO" => "MPEG-2",
            "MPEG4" or "XVID" or "DIVX" => "MPEG-4",
            "VC1" or "WVC1" => "VC-1",
            _ => trimmed
        };
    }

    /// <summary>
    /// The audio codec name, from a probe codec name or a release token.
    /// Returns null for an empty value. Returns an unknown value unchanged.
    /// </summary>
    public static string? AudioCodec(string? value)
    {
        if (IsEmpty(value)) return null;
        var trimmed = value.Trim();
        var key = trimmed.ToUpperInvariant().Replace(" ", "").Replace(".", "").Replace("-", "");
        // A release token can carry the channel count, as in "DD5.1" or "AAC2.0".
        if (key.EndsWith("51") || key.EndsWith("71") || key.EndsWith("20"))
        {
            var stem = key[..^2];
            if (stem is "AAC" or "DD" or "DDP" or "DD+" or "AC3" or "EAC3" or "DTS" or "TRUEHD" or "FLAC" or "OPUS")
                key = stem;
        }
        if (key.StartsWith("PCM")) return "PCM";
        if (key.StartsWith("DTS") || key == "DCA") return "DTS";
        return key switch
        {
            "AAC" => "AAC",
            "AC3" or "DD" => "AC-3",
            "EAC3" or "DDP" or "DD+" => "E-AC-3",
            "TRUEHD" or "TRUEHDATMOS" => "TrueHD",
            "DDPATMOS" or "EAC3ATMOS" => "E-AC-3",
            "FLAC" => "FLAC",
            "MP3" => "MP3",
            "MP2" => "MP2",
            "OPUS" => "Opus",
            "VORBIS" => "Vorbis",
            _ => trimmed
        };
    }

    // Sources write "Unknown" when they have no value. That is not a codec.
    private static bool IsEmpty([System.Diagnostics.CodeAnalysis.NotNullWhen(false)] string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim().Equals("Unknown", StringComparison.OrdinalIgnoreCase);

    // ISO 639-2 terminology code, ISO 639-2 bibliographic code when it is
    // different, ISO 639-1 code, English name.
    private static readonly (string Code3, string? Code3B, string? Code2, string Name)[] Languages =
    {
        ("afr", null, "af", "Afrikaans"),
        ("amh", null, "am", "Amharic"),
        ("ara", null, "ar", "Arabic"),
        ("aze", null, "az", "Azerbaijani"),
        ("ben", null, "bn", "Bengali"),
        ("bos", null, "bs", "Bosnian"),
        ("bul", null, "bg", "Bulgarian"),
        ("cat", null, "ca", "Catalan"),
        ("ces", "cze", "cs", "Czech"),
        ("cym", "wel", "cy", "Welsh"),
        ("dan", null, "da", "Danish"),
        ("deu", "ger", "de", "German"),
        ("ell", "gre", "el", "Greek"),
        ("eng", null, "en", "English"),
        ("est", null, "et", "Estonian"),
        ("eus", "baq", "eu", "Basque"),
        ("fas", "per", "fa", "Persian"),
        ("fil", null, null, "Filipino"),
        ("fin", null, "fi", "Finnish"),
        ("fra", "fre", "fr", "French"),
        ("gle", null, "ga", "Irish"),
        ("glg", null, "gl", "Galician"),
        ("guj", null, "gu", "Gujarati"),
        ("heb", null, "he", "Hebrew"),
        ("hin", null, "hi", "Hindi"),
        ("hrv", null, "hr", "Croatian"),
        ("hun", null, "hu", "Hungarian"),
        ("hye", "arm", "hy", "Armenian"),
        ("ind", null, "id", "Indonesian"),
        ("isl", "ice", "is", "Icelandic"),
        ("ita", null, "it", "Italian"),
        ("jpn", null, "ja", "Japanese"),
        ("kan", null, "kn", "Kannada"),
        ("kat", "geo", "ka", "Georgian"),
        ("kaz", null, "kk", "Kazakh"),
        ("khm", null, "km", "Khmer"),
        ("kor", null, "ko", "Korean"),
        ("lav", null, "lv", "Latvian"),
        ("lit", null, "lt", "Lithuanian"),
        ("mal", null, "ml", "Malayalam"),
        ("mar", null, "mr", "Marathi"),
        ("mkd", "mac", "mk", "Macedonian"),
        ("mlt", null, "mt", "Maltese"),
        ("mon", null, "mn", "Mongolian"),
        ("msa", "may", "ms", "Malay"),
        ("nep", null, "ne", "Nepali"),
        ("nld", "dut", "nl", "Dutch"),
        ("nob", null, "nb", "Norwegian Bokmål"),
        ("nno", null, "nn", "Norwegian Nynorsk"),
        ("nor", null, "no", "Norwegian"),
        ("pan", null, "pa", "Panjabi"),
        ("pol", null, "pl", "Polish"),
        ("por", null, "pt", "Portuguese"),
        ("ron", "rum", "ro", "Romanian"),
        ("rus", null, "ru", "Russian"),
        ("sin", null, "si", "Sinhala"),
        ("slk", "slo", "sk", "Slovak"),
        ("slv", null, "sl", "Slovenian"),
        ("spa", null, "es", "Spanish"),
        ("sqi", "alb", "sq", "Albanian"),
        ("srp", null, "sr", "Serbian"),
        ("swa", null, "sw", "Swahili"),
        ("swe", null, "sv", "Swedish"),
        ("tam", null, "ta", "Tamil"),
        ("tel", null, "te", "Telugu"),
        ("tgl", null, "tl", "Tagalog"),
        ("tha", null, "th", "Thai"),
        ("tur", null, "tr", "Turkish"),
        ("ukr", null, "uk", "Ukrainian"),
        ("urd", null, "ur", "Urdu"),
        ("uzb", null, "uz", "Uzbek"),
        ("vie", null, "vi", "Vietnamese"),
        ("zho", "chi", "zh", "Chinese"),
        ("zul", null, "zu", "Zulu"),
    };

    private static readonly Dictionary<string, string> NameByCode = BuildNameByCode();

    private static Dictionary<string, string> BuildNameByCode()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (code3, code3B, code2, name) in Languages)
        {
            map[code3] = name;
            if (code3B != null) map[code3B] = name;
            if (code2 != null) map[code2] = name;
        }
        return map;
    }

    /// <summary>
    /// The English name of a language code from a track tag, such as "eng"
    /// or "en". A name, or a code that is not in the table, is returned
    /// unchanged. "und" and empty values return null.
    /// </summary>
    public static string? LanguageName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Equals("und", StringComparison.OrdinalIgnoreCase)) return null;
        // A tag can carry a region, as in "en-US" or "pt-BR".
        var dash = trimmed.IndexOfAny(new[] { '-', '_' });
        var code = dash > 0 ? trimmed[..dash] : trimmed;
        return NameByCode.TryGetValue(code, out var name) ? name : trimmed;
    }

    /// <summary>
    /// The English names of a list of language values, without empty values
    /// or repeats, in the order given.
    /// </summary>
    public static List<string> LanguageNames(IEnumerable<string>? values)
    {
        var result = new List<string>();
        if (values == null) return result;
        foreach (var value in values)
        {
            var name = LanguageName(value);
            if (name != null && !result.Contains(name, StringComparer.OrdinalIgnoreCase))
                result.Add(name);
        }
        return result;
    }
}

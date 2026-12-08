using System.Text.RegularExpressions;
using Sportarr.Api.Helpers;
using Sportarr.Api.Models;

namespace Sportarr.Api.Services;

/// <summary>
/// Parses media file names to extract quality, resolution, codecs, etc.
/// </summary>
public class MediaFileParser
{
    private readonly ILogger<MediaFileParser> _logger;
    private readonly MediaFileInspector? _inspector;

    // Quality patterns
    // Every token is fenced by letter/digit boundaries. Without them "HD"
    // matches inside "HDTV" and "TS" matches inside team names like "Patriots"
    // and "Nets", so an ordinary broadcast is filed as a camcorder rip.
    private const string TokenStart = @"(?<![A-Za-z0-9])";
    private const string TokenEnd = @"(?![A-Za-z0-9])";

    // Named resolutions are searched on their own first. A generic "HD" or
    // "SD" sits earlier in a name like "Event.HDTV.1080p" and would otherwise
    // win on position and report the release as plain HD.
    // FileStemNormalizer uses these token lists too. The hub keeps a copy
    // in backend/app/utils/file_stem.py. Change all three together.
    internal const string QualityTokens = @"2160p|1080p|720p|480p|360p|4K|UHD";
    internal const string GenericQualityTokens = @"HD|SD";
    internal const string SourceTokens = @"BluRay|Blu-Ray|BDREMUX|BD|WEB-DL|WEBDL|WEBRip|WEB|HDTV|PDTV|DVDRip|DVD|Telecine|HDCAM|CAM|TELESYNC|TS";
    internal const string VideoCodecTokens = @"x265|x264|h[\.\s]?265|h[\.\s]?264|HEVC|AVC|XviD|DivX|VP9|AV1";
    internal const string AudioCodecTokens = @"AAC(?:[\s\.]2[\s\.]0)?|AC3|E[\-\s]?AC[\-\s]?3|DDP|DD(?:[\s\.]5[\s\.]1)?|TrueHD|Atmos|DTS(?:[\s\-]HD)?(?:[\s\-]MA)?|FLAC|MP3|Opus";
    internal const string ProperRepackTokens = @"PROPER|REPACK";
    internal const string EditionTokens = @"EXTENDED|UNRATED|DIRECTORS?\.?\s*CUT|THEATRICAL|REMASTERED|IMAX|CRITERION";
    internal const string LanguageTokens = @"MULTI|MULTiSUBS|DUAL|DUBBED|SUBBED|GERMAN|FRENCH|SPANISH|ITALIAN|JAPANESE|KOREAN|CHINESE";

    private static readonly Regex QualityPattern = new(
        TokenStart + @"(?<quality>" + QualityTokens + ")" + TokenEnd,
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GenericQualityPattern = new(
        TokenStart + @"(?<quality>" + GenericQualityTokens + ")" + TokenEnd,
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SourcePattern = new(
        TokenStart + @"(?<source>" + SourceTokens + ")" + TokenEnd,
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VideoCodecPattern = new(@"(?<codec>" + VideoCodecTokens + ")", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AudioCodecPattern = new(@"(?<audio>" + AudioCodecTokens + ")", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ProperRepackPattern = new(@"\b(?<proper>" + ProperRepackTokens + @")\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // REAL only counts as a proper-marker when fully uppercase (scene
    // convention). A case-insensitive match flags every file containing
    // "Real" (Real Madrid, Real Sociedad, Real Salt Lake...) as a PROPER.
    private static readonly Regex RealProperPattern = new(@"\bREAL\b", RegexOptions.Compiled);
    private static readonly Regex EditionPattern = new(@"(?<edition>" + EditionTokens + ")", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LanguagePattern = new(@"(?<lang>" + LanguageTokens + ")", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Date patterns
    private static readonly Regex DatePattern = new(@"(?<year>\d{4})[-.]?(?<month>\d{2})[-.]?(?<day>\d{2})", RegexOptions.Compiled);

    public MediaFileParser(ILogger<MediaFileParser> logger, MediaFileInspector? inspector = null)
    {
        _logger = logger;
        _inspector = inspector;
    }

    /// <summary>
    /// Read only the Sportarr id in the file's embedded SPORTARR tag. The
    /// file name is not read. Returns null when there is no tag or no probe.
    /// </summary>
    public async Task<string?> ReadEmbeddedSportarrIdAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (_inspector == null || string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            return null;
        var probed = await _inspector.InspectAsync(filePath, cancellationToken);
        return string.IsNullOrEmpty(probed?.SportarrId) ? null : probed.SportarrId;
    }

    /// <summary>
    /// Parse a filename and augment with ffprobe inspection of the file's
    /// actual binary metadata. ffprobe always runs
    /// when a real on-disk path is supplied, not just as a fallback when
    /// filename parsing came up short. The merge logic only fills fields the
    /// filename left null, so an informative release name still wins for
    /// Resolution / Source while ffprobe fills the codec and audio-language
    /// tags that release names rarely include.
    /// </summary>
    public async Task<ParsedFileInfo> ParseWithInspectionAsync(
        string filename,
        string? filePath,
        CancellationToken cancellationToken = default)
    {
        var parsed = Parse(filename);

        if (_inspector == null || string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            return parsed;

        var probed = await _inspector.InspectAsync(filePath, cancellationToken);
        if (probed == null) return parsed;

        parsed.MediaProbed = true;
        parsed.FileAudioCodec = probed.FileAudioCodec;

        var augmented = false;
        if (string.IsNullOrEmpty(parsed.Resolution) && !string.IsNullOrEmpty(probed.Resolution))
        {
            parsed.Resolution = probed.Resolution;
            augmented = true;
        }
        if (string.IsNullOrEmpty(parsed.Source) && !string.IsNullOrEmpty(probed.Source))
        {
            parsed.Source = probed.Source;
            augmented = true;
        }
        if (string.IsNullOrEmpty(parsed.VideoCodec) && !string.IsNullOrEmpty(probed.VideoCodec))
            parsed.VideoCodec = probed.VideoCodec;
        if (string.IsNullOrEmpty(parsed.AudioCodec) && !string.IsNullOrEmpty(probed.AudioCodec))
            parsed.AudioCodec = probed.AudioCodec;
        parsed.Duration = probed.Duration;

        // Embedded SPORTARR tag (docs/RELEASE_NAMING.md): the id lives in the
        // file itself, so it survives renames that destroy every filename
        // signal. A token in the name still wins when both are present -
        // the name is what the user or renamer last touched deliberately.
        if (!string.IsNullOrEmpty(probed.SportarrId))
        {
            if (parsed.SportarrEventId == null &&
                probed.SportarrId.StartsWith("ev-", StringComparison.Ordinal))
            {
                parsed.SportarrEventId = probed.SportarrId;
                _logger.LogInformation("[MediaInfo] Embedded sportarr id tag {Id} found in '{File}'",
                    probed.SportarrId, Path.GetFileName(filePath));
            }
            else if (parsed.SportarrLeagueId == null &&
                     probed.SportarrId.StartsWith("lg-", StringComparison.Ordinal))
            {
                parsed.SportarrLeagueId = probed.SportarrId;
            }
        }

        // ffprobe also gives us the audio-stream language tags. Surface them
        // separately on ParsedFileInfo so the import flow can pre-fill the
        // Languages chip-list in the metadata editor.
        if (probed.Languages != null && probed.Languages.Count > 0)
        {
            foreach (var lang in probed.Languages)
            {
                if (!string.IsNullOrWhiteSpace(lang) &&
                    !parsed.DetectedLanguages.Contains(lang, StringComparer.OrdinalIgnoreCase))
                {
                    parsed.DetectedLanguages.Add(lang);
                }
            }
        }

        if (augmented)
        {
            parsed.Quality = BuildQualityFromParts(parsed.Resolution, parsed.Source);
            _logger.LogInformation("[MediaInfo] ffprobe augmented '{File}' -> Resolution={Res}, Source={Src}, VideoCodec={VC}",
                Path.GetFileName(filePath), parsed.Resolution ?? "?", parsed.Source ?? "?", parsed.VideoCodec ?? "?");
        }

        return parsed;
    }

    /// <summary>
    /// Parse a filename or release title to extract metadata.
    /// Two-tier resolution/source detection: this class's regex first, then the
    /// richer QualityParser as a fallback. The fallback is what catches
    /// dimension-form ("1920x1080"), bracketed ("[4K]"), and source variants
    /// (BDRip, BRRip, AHDTV-via-HDTV, brand-tagged WEB-DL like "Amazon.WEB").
    /// </summary>
    public ParsedFileInfo Parse(string filename)
    {
        // Remove actual file extensions (.mkv, .mp4, etc.) but preserve release names
        var originalName = filename;
        string? capturedExtension = null;
        var knownExtensions = new[] { ".mkv", ".mp4", ".avi", ".m4v", ".ts", ".m2ts", ".mts", ".wmv", ".mpg", ".mpeg", ".iso", ".bdmv", ".img", ".vob", ".flv" };
        foreach (var ext in knownExtensions)
        {
            if (filename.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                capturedExtension = ext;
                originalName = filename.Substring(0, filename.Length - ext.Length);
                break;
            }
        }

        // Sportarr id tokens are matching metadata, not media info. Surface
        // them, then strip before anything else derives from the name:
        // DatePattern has no word boundaries, so an 8+ digit id would
        // otherwise parse as a date, and the digits would pollute the
        // extracted title on the fuzzy path.
        var sportarrEventId = SportarrIdToken.ExtractEventId(originalName);
        var sportarrLeagueId = SportarrIdToken.ExtractLeagueId(originalName);
        originalName = SportarrIdToken.Strip(originalName).Trim();

        // Clean filename for other patterns
        var cleanName = CleanFilename(originalName);

        var resolution = ExtractResolution(cleanName);
        var source = ExtractSource(cleanName);

        // Fallback tier 1: when this class's regex came up empty, ask the richer
        // QualityParser to take a swing. Only fills in values that are missing,
        // so existing test contracts (uppercase resolution, normalized source
        // names) are preserved for filenames the primary regex already handles.
        if (resolution == null || source == null)
        {
            var fallback = QualityParser.ParseQuality(cleanName);
            resolution ??= MapResolutionToVerbose(fallback.Quality.Resolution);
            source ??= MapSourceToVerbose(fallback.Quality.Source);
        }

        // Fallback tier 2: extension hint. Catches .ts (RAWHD), .iso/.bdmv (BluRay
        // 1080p), and legacy SD containers when the filename body has no usable
        // tokens. Skipped if either dimension is already known to avoid overwriting
        // a strong filename signal with a weaker container hint.
        if ((resolution == null || source == null) && capturedExtension != null)
        {
            var extQuality = QualityParser.ParseQualityFromExtension(capturedExtension);
            if (extQuality.Id != 0) // not Unknown
            {
                resolution ??= MapResolutionToVerbose(extQuality.Resolution);
                source ??= MapSourceToVerbose(extQuality.Source);
            }
        }

        var releaseGroup = ReleaseGroupParser.Parse(originalName);
        var parsed = new ParsedFileInfo
        {
            EventTitle = ExtractEventTitle(cleanName, releaseGroup),
            Quality = BuildQualityFromParts(resolution, source),
            ReleaseGroup = releaseGroup,
            Resolution = resolution,
            VideoCodec = ExtractVideoCodec(cleanName),
            AudioCodec = ExtractAudioCodec(cleanName),
            Source = source,
            AirDate = ExtractAirDate(originalName), // Use original for date parsing
            Edition = ExtractEdition(cleanName),
            Language = ExtractLanguage(cleanName),
            IsProperOrRepack = ProperRepackPattern.IsMatch(cleanName) || RealProperPattern.IsMatch(cleanName),
            SportarrEventId = sportarrEventId,
            SportarrLeagueId = sportarrLeagueId
        };

        _logger.LogDebug("Parsed '{Filename}': Title='{Title}', Quality='{Quality}', Group='{Group}'",
            filename, parsed.EventTitle, parsed.Quality, parsed.ReleaseGroup);

        return parsed;
    }

    private static string? BuildQualityFromParts(string? resolution, string? source)
    {
        if (!string.IsNullOrEmpty(resolution) && !string.IsNullOrEmpty(source))
            return $"{resolution} {source}";
        if (!string.IsNullOrEmpty(resolution))
            return resolution;
        if (!string.IsNullOrEmpty(source))
            return source;
        return null;
    }

    private static string? MapResolutionToVerbose(QualityParser.Resolution res)
    {
        return res switch
        {
            QualityParser.Resolution.R2160p => "2160P",
            QualityParser.Resolution.R1080p => "1080P",
            QualityParser.Resolution.R720p => "720P",
            QualityParser.Resolution.R576p => "576P",
            QualityParser.Resolution.R540p => "540P",
            QualityParser.Resolution.R480p => "480P",
            QualityParser.Resolution.R360p => "360P",
            _ => null
        };
    }

    private static string? MapSourceToVerbose(QualityParser.QualitySource src)
    {
        return src switch
        {
            QualityParser.QualitySource.Bluray or QualityParser.QualitySource.BlurayRaw => "BLURAY",
            QualityParser.QualitySource.Web => "WEBDL",
            QualityParser.QualitySource.WebRip => "WEBRip",
            QualityParser.QualitySource.Television or QualityParser.QualitySource.IPTV => "HDTV",
            QualityParser.QualitySource.TelevisionRaw => "RAWHD",
            QualityParser.QualitySource.DVD => "DVDRIP",
            _ => null
        };
    }

    /// <summary>
    /// Build quality string from parsed information
    /// </summary>
    public string BuildQualityString(ParsedFileInfo parsed)
    {
        var parts = new List<string>();

        if (!string.IsNullOrEmpty(parsed.Resolution))
            parts.Add(parsed.Resolution);
        if (!string.IsNullOrEmpty(parsed.Source))
            parts.Add(parsed.Source);
        if (!string.IsNullOrEmpty(parsed.VideoCodec))
            parts.Add(parsed.VideoCodec);
        if (!string.IsNullOrEmpty(parsed.AudioCodec))
            parts.Add(parsed.AudioCodec);
        if (parsed.IsProperOrRepack)
            parts.Add("PROPER");

        return parts.Any() ? string.Join(" ", parts) : "Unknown";
    }

    private string CleanFilename(string filename)
    {
        // filename at this point already has extension removed (from Parse method)
        // Replace dots and underscores with spaces
        var name = filename.Replace('.', ' ').Replace('_', ' ');

        return name;
    }

    /// <summary>
    /// The "Team vs Team" text between a date and the first quality, source
    /// or proper marker, or null when the text after the date is not a
    /// fixture. A trailing release group is not part of the fixture.
    /// </summary>
    private static string? FixtureAfterDate(string afterDate, string? releaseGroup)
    {
        var markers = new[]
            {
                QualityPattern.Match(afterDate),
                SourcePattern.Match(afterDate),
                ProperRepackPattern.Match(afterDate),
            }
            .Where(match => match.Success)
            .ToList();
        var fixtureEnd = markers.Select(match => match.Index).DefaultIfEmpty(afterDate.Length).Min();
        if (releaseGroup != null)
        {
            var dashedGroup = $"-{releaseGroup}";
            var bracketedGroup = $"[{releaseGroup}]";
            // With no marker before it, "-Germain" in "Paris Saint-Germain"
            // is part of a team name, not a release group.
            var groupStart = afterDate.Length - dashedGroup.Length;
            var dashJoinsWords = markers.Count == 0 && groupStart > 0 && char.IsLetter(afterDate[groupStart - 1]);
            if (afterDate.EndsWith(dashedGroup, StringComparison.OrdinalIgnoreCase) && !dashJoinsWords)
                fixtureEnd = Math.Min(fixtureEnd, groupStart);
            if (afterDate.EndsWith(bracketedGroup, StringComparison.OrdinalIgnoreCase))
                fixtureEnd = Math.Min(fixtureEnd, afterDate.Length - bracketedGroup.Length);
        }
        var fixture = afterDate[..fixtureEnd].Trim(' ', '.', '-', '_');
        return HasFixtureSeparator(fixture) ? fixture : null;
    }

    private static bool HasFixtureSeparator(string text) =>
        Regex.IsMatch(text, @"\s(?:vs?\.?|@)\s",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));

    private static readonly Regex EditionAfterDatePattern = new(
        @"^(EXTENDED|UNRATED|DIRECTORS?|THEATRICAL|REMASTERED|IMAX)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private string ExtractEventTitle(string cleanName, string? releaseGroup)
    {
        // Try to extract title before metadata markers
        // Keep fixture names after full dates.
        var fullDateMatch = Regex.Match(cleanName, @"\b\d{4}\s+\d{2}\s+\d{2}\b");
        if (fullDateMatch.Success)
        {
            // Check what comes after the date
            var afterDate = cleanName.Substring(fullDateMatch.Index + fullDateMatch.Length).TrimStart();

            // If an edition marker follows the date, the date is metadata (not part of title)
            var editionAfterDate = EditionAfterDatePattern.Match(afterDate);
            if (editionAfterDate.Success)
            {
                // Date is metadata, stop before the date
                return cleanName.Substring(0, fullDateMatch.Index).Trim();
            }

            // If quality/source marker follows the date, include date in title
            var qualityAfterDate = Regex.Match(afterDate, @"^(2160p|1080p|720p|480p|360p|4K|UHD|BluRay|WEB-DL|WEBRip|HDTV|DVDRip)\b", RegexOptions.IgnoreCase);
            if (qualityAfterDate.Success)
            {
                // Include date in title
                return cleanName.Substring(0, fullDateMatch.Index + fullDateMatch.Length).Trim();
            }

            if (FixtureAfterDate(afterDate, releaseGroup) is { } fixture)
            {
                return fixture;
            }
        }

        // A hyphen date ("2021-09-11") needs its own check. Read as plain text,
        // the year marker below cuts the title at the date and drops the teams.
        // This only applies when the text before the date holds no fixture.
        var hyphenDateMatch = Regex.Match(cleanName, @"\b\d{4}-\d{2}-\d{2}\b");
        if (hyphenDateMatch.Success)
        {
            var beforeDate = cleanName.Substring(0, hyphenDateMatch.Index);
            var afterHyphenDate = cleanName.Substring(hyphenDateMatch.Index + hyphenDateMatch.Length).TrimStart();
            var nextDate = Regex.Match(afterHyphenDate, @"\b\d{4}-\d{2}-\d{2}\b");
            if (nextDate.Success)
            {
                afterHyphenDate = afterHyphenDate.Substring(0, nextDate.Index);
            }
            if (!HasFixtureSeparator(beforeDate) &&
                !EditionAfterDatePattern.IsMatch(afterHyphenDate) &&
                FixtureAfterDate(afterHyphenDate, releaseGroup) is { } hyphenFixture)
            {
                return hyphenFixture;
            }
        }

        // For non-date filenames, find the first metadata marker
        var markers = new[] {
            @"\b(19\d{2}|20\d{2})\b",                          // Year (2024) - without preceding date
            @"\b(EXTENDED|UNRATED|DIRECTORS?|THEATRICAL|REMASTERED|IMAX)\b", // Edition markers
            @"\b(2160p|1080p|720p|480p|360p|4K|UHD)\b",        // Quality markers
            @"\b(BluRay|WEB-DL|WEBRip|HDTV|DVDRip)\b"          // Source markers
        };

        foreach (var marker in markers)
        {
            var match = Regex.Match(cleanName, marker, RegexOptions.IgnoreCase);
            if (match.Success)
            {
                return cleanName.Substring(0, match.Index).Trim();
            }
        }

        return cleanName.Trim();
    }

    private string? ExtractResolution(string cleanName)
    {
        var match = QualityPattern.Match(cleanName);
        if (match.Success)
        {
            return match.Groups["quality"].Value.ToUpper();
        }

        var generic = GenericQualityPattern.Match(cleanName);
        return generic.Success ? generic.Groups["quality"].Value.ToUpper() : null;
    }

    private string? ExtractSource(string cleanName)
    {
        var match = SourcePattern.Match(cleanName);
        if (!match.Success) return null;

        var source = match.Groups["source"].Value.ToUpper();

        // Normalize source names
        source = source.Replace("BLU-RAY", "BLURAY")
                      .Replace("WEB-DL", "WEBDL")
                      .Replace("WEBRIP", "WEBRip");

        return source;
    }

    private string? ExtractVideoCodec(string cleanName)
    {
        var match = VideoCodecPattern.Match(cleanName);
        if (!match.Success) return null;

        var codec = match.Groups["codec"].Value.ToUpper().Replace(" ", "");

        // Normalize codec names (after removing spaces from h 265 -> h265)
        if (codec.Contains("265") || codec == "HEVC" || codec == "H265")
            return "x265";
        if (codec.Contains("264") || codec == "AVC" || codec == "H264")
            return "x264";

        return codec;
    }

    private string? ExtractAudioCodec(string cleanName)
    {
        var match = AudioCodecPattern.Match(cleanName);
        if (!match.Success) return null;

        var audio = match.Groups["audio"].Value.ToUpper();

        // Normalize audio codec names
        // Remove version numbers (AAC2.0 -> AAC, DD5.1 -> DD, with dots or spaces)
        audio = Regex.Replace(audio, @"(?:[\s\.]2[\s\.]0|[\s\.]5[\s\.]1)$", "");

        // Normalize DTS variants - DTS-HD MA and DTS-HD should both become DTS-HD
        audio = Regex.Replace(audio, @"DTS[\s\-]HD[\s\-]MA", "DTS-HD", RegexOptions.IgnoreCase);
        audio = audio.Replace("DTS HD", "DTS-HD");

        // Normalize E-AC-3 variants (including space-separated from cleaning)
        audio = audio.Replace("EAC3", "E-AC-3")
                    .Replace("EAC-3", "E-AC-3")
                    .Replace("EAC 3", "E-AC-3")
                    .Replace("E AC 3", "E-AC-3")
                    .Replace("E-AC 3", "E-AC-3")
                    .Replace("E AC-3", "E-AC-3");

        return audio;
    }

    private string? ExtractEdition(string cleanName)
    {
        var match = EditionPattern.Match(cleanName);
        if (!match.Success) return null;

        var edition = match.Groups["edition"].Value.ToUpper();
        // Normalize "DIRECTORS CUT" or "DIRECTORS.CUT" to just "DIRECTORS"
        if (edition.Contains("DIRECTOR"))
            return "DIRECTORS";

        return edition;
    }

    private string? ExtractLanguage(string cleanName)
    {
        var match = LanguagePattern.Match(cleanName);
        return match.Success ? match.Groups["lang"].Value : null;
    }

    private DateTime? ExtractAirDate(string cleanName)
    {
        // Only a full date (YYYY-MM-DD or YYYY.MM.DD) is an air date.
        // A year alone is not. A 1 January date from it made the library
        // scan's date gate refuse every event outside January.
        var dateMatch = DatePattern.Match(cleanName);
        if (dateMatch.Success)
        {
            if (DateTime.TryParse($"{dateMatch.Groups["year"].Value}-{dateMatch.Groups["month"].Value}-{dateMatch.Groups["day"].Value}",
                out var fullDate))
            {
                return fullDate;
            }
        }

        return null;
    }
}

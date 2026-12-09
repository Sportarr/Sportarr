using Sportarr.Api.Helpers;
using Sportarr.Api.Models;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sportarr.Api.Services;

/// <summary>
/// Evaluates releases against quality profiles and custom formats.
/// Uses robust quality parsing with comprehensive pattern detection.
///
/// Sportarr ranking priority (Quality Trumps All):
/// 1. Quality (profile position)
/// 2. Custom Format Score
/// 3. Seeders (for torrents)
/// 4. Size (proximity to preferred size)
///
/// Size validation uses per-quality definitions:
/// - MinSize/MaxSize/PreferredSize are in MB per minute of runtime
/// - For sports events, default runtime is ~180 minutes (3 hours)
/// - Releases outside min/max are rejected
/// - Size score is calculated based on proximity to preferred size
/// </summary>
public class ReleaseEvaluator
{
    private readonly ILogger<ReleaseEvaluator> _logger;
    private readonly EventPartDetector _partDetector;
    private readonly CustomFormatMatchCache _cfCache;

    /// <summary>
    /// Default runtime for sports events in minutes (3 hours)
    /// Used when event duration is unknown
    /// </summary>
    public const int DefaultSportsRuntimeMinutes = 180;

    private const int MotorsportQualifyingSizeRuntimeMinutes = 60;

    /// <summary>
    /// Highlights-tagged release titles (mirrors the release matcher's
    /// non-event pattern). Used to skip runtime-based size checks when a
    /// league opts into highlights, since those assume full-event length.
    /// </summary>
    private static readonly Regex HighlightsPattern = new(@"\bhighlights?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Chunk size in MB for rounding size comparisons.
    /// This prevents minor size differences from affecting selection.
    /// </summary>
    private const double SizeComparisonChunkMB = 200.0;

    private const string QualityNotWantedSuffix = " is not wanted in quality profile";
    private const string BelowMinimumFormatScorePrefix = "Custom format score ";

    private static string QualityNotWantedRejection(string quality) => $"Quality {quality}{QualityNotWantedSuffix}";

    private static string BelowMinimumFormatScoreRejection(int score, int minimum) =>
        $"{BelowMinimumFormatScorePrefix}{score} is below minimum {minimum}";

    /// <summary>
    /// Whether a rejection comes from the quality profile's allowed
    /// qualities or minimum custom format score, the two gates source
    /// precedence lifts.
    /// </summary>
    public static bool IsQualityProfileRejection(string rejection) =>
        (rejection.StartsWith("Quality ", StringComparison.Ordinal) && rejection.EndsWith(QualityNotWantedSuffix, StringComparison.Ordinal))
        || System.Text.RegularExpressions.Regex.IsMatch(rejection,
            @"^Custom format score -?\d+ is below minimum -?\d+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public ReleaseEvaluator(ILogger<ReleaseEvaluator> logger, EventPartDetector partDetector, CustomFormatMatchCache cfCache)
    {
        _logger = logger;
        _partDetector = partDetector;
        _cfCache = cfCache;
    }

    /// <summary>
    /// True when a release title names any part that matches the requested part
    /// or a monitored part. Used only when the "accept any monitored part"
    /// setting is on: a release that names 'Prelims & Main Card' still names
    /// the requested Prelims part, or a part the event monitors.
    /// </summary>
    private static bool ReleaseNamesAnyMonitoredPart(string? releaseTitle, string? sport, string? eventTitle,
        string? leagueName, string requestedPart, string? monitoredParts)
    {
        var named = Helpers.PartIdentityResolver.NamedPartNames(releaseTitle, sport, eventTitle, leagueName);
        if (named.Any(name => EventPartDetector.PartNamesMatch(name, requestedPart)))
            return true;
        // Null/empty monitored parts means every part is monitored.
        if (string.IsNullOrWhiteSpace(monitoredParts))
            return named.Count > 0;
        var monitored = monitoredParts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return named.Any(name => EventPartDetector.IsMonitored(monitored, name));
    }

    /// <summary>
    /// Evaluate a release against a quality profile
    /// </summary>
    /// <param name="release">The release to evaluate</param>
    /// <param name="profile">Quality profile to evaluate against</param>
    /// <param name="customFormats">Optional custom formats to apply</param>
    /// <param name="qualityDefinitions">Quality definitions for size limits</param>
    /// <param name="requestedPart">Optional specific part requested (e.g., "Main Card", "Prelims")</param>
    /// <param name="sport">Sport type for part detection</param>
    /// <param name="enableMultiPartEpisodes">Whether multi-part episodes are enabled. When false, rejects releases with detected parts.</param>
    /// <param name="eventTitle">Optional event title for event-type-specific part handling (e.g., Fight Night vs PPV)</param>
    /// <param name="runtimeMinutes">Event runtime in minutes (defaults to 180 for sports events)</param>
    /// <param name="isPack">Whether this is a weekly pack search (relaxes size/format validation)</param>
    /// <param name="isSizeExemptPack">Whether passive acquisition identified a pack that only bypasses single-event size limits</param>
    /// <param name="monitoredParts">Event's monitored parts (comma-separated), used to accept a release that names any of them when the accept-any-monitored-part setting is on</param>
    /// <param name="acceptAnyMonitoredPart">Whether the accept-any-monitored-part setting is on</param>
    public ReleaseEvaluation EvaluateRelease(
        ReleaseSearchResult release,
        QualityProfile? profile,
        List<CustomFormat>? customFormats = null,
        List<QualityDefinition>? qualityDefinitions = null,
        string? requestedPart = null,
        string? sport = null,
        bool enableMultiPartEpisodes = true,
        string? eventTitle = null,
        int? runtimeMinutes = null,
        bool isPack = false,
        bool allowHighlights = false,
        bool isSizeExemptPack = false,
        string? leagueName = null,
        string? monitoredParts = null,
        bool acceptAnyMonitoredPart = false)
    {
        var evaluation = new ReleaseEvaluation();
        var configuredSizeRuntimeMinutes = Math.Max(1, runtimeMinutes ?? DefaultSportsRuntimeMinutes);
        var minimumSizeRuntimeMinutes = ResolveMinimumSizeRuntimeMinutes(
            sport, eventTitle, configuredSizeRuntimeMinutes);

        // Parse quality from title using robust quality parser
        var qualityModel = QualityParser.ParseQuality(release.Title);
        evaluation.Quality = qualityModel.QualityName;

        // Calculate base quality score from profile or defaults
        evaluation.QualityScore = CalculateQualityScore(qualityModel.Quality, profile);

        // PART VALIDATION: For multi-part episodes (Fighting sports), validate release matches requested part
        var isFightingSport = EventPartDetector.IsFightingSport(sport ?? "");

        if (isFightingSport)
        {
            var detectedPart = _partDetector.DetectPart(
                release.Title, sport ?? "Fighting", eventTitle, leagueName);

            if (!enableMultiPartEpisodes)
            {
                // Multi-part DISABLED: Only accept full event files (no part detected)
                if (detectedPart != null)
                {
                    // This is a part file (Main Card, Prelims, PPV, etc.) - reject it
                    evaluation.Rejections.Add($"Multi-part disabled: rejecting part file '{detectedPart.SegmentName}' (only full event files accepted)");
                    evaluation.Approved = false;
                    _logger.LogInformation("[Release Evaluator] {Title} - REJECTED: Multi-part disabled but release has part '{Part}'",
                        release.Title, detectedPart.SegmentName);
                    return evaluation;
                }
                else
                {
                    // No part detected - this is likely a full event file, which is what we want
                    _logger.LogDebug("[Release Evaluator] {Title} - Full event file accepted (multi-part disabled)", release.Title);
                }
            }
            else if (!string.IsNullOrEmpty(requestedPart))
            {
                // Multi-part ENABLED and specific part requested
                if (detectedPart == null)
                {
                    // No part detected in release title.
                    // Pre-shows (Prelims, Early Prelims, Countdown, Zero Hour) are almost
                    // always explicitly labeled. Accept unlabeled releases when the user
                    // requested any "main" part name (Main Card for fighting, Main Show for
                    // wrestling, Main Event for boxing/PPVs).
                    if (EventPartDetector.IsMainPartRequest(requestedPart))
                    {
                        _logger.LogDebug("[Release Evaluator] {Title} - Unmarked release accepted as {Part} candidate",
                            release.Title, requestedPart);
                    }
                    else
                    {
                        evaluation.Rejections.Add($"Requested part '{requestedPart}' but release has no part detected (likely main show)");
                        evaluation.Approved = false;
                        _logger.LogInformation("[Release Evaluator] {Title} - REJECTED: Requested '{RequestedPart}' but no part detected",
                            release.Title, requestedPart);
                        return evaluation;
                    }
                }
                else if (!EventPartDetector.PartNamesMatch(detectedPart.SegmentName, requestedPart) &&
                    !(acceptAnyMonitoredPart && ReleaseNamesAnyMonitoredPart(release.Title, sport, eventTitle, leagueName, requestedPart, monitoredParts)))
                {
                    evaluation.Rejections.Add($"Wrong part: requested '{requestedPart}' but release contains '{detectedPart.SegmentName}'");
                    evaluation.Approved = false;
                    _logger.LogInformation("[Release Evaluator] {Title} - REJECTED: Requested '{RequestedPart}' but detected '{DetectedPart}'",
                        release.Title, requestedPart, detectedPart.SegmentName);
                    return evaluation;
                }
                else
                {
                    _logger.LogDebug("[Release Evaluator] {Title} - Part match confirmed: {Part}", release.Title, detectedPart.SegmentName);
                }
            }
            // else: Multi-part enabled but no specific part requested - accept any (parts or full event)
        }

        // Check quality profile
        if (profile != null && !string.IsNullOrEmpty(evaluation.Quality) && evaluation.Quality != "Unknown")
        {
            var isAllowed = IsQualityAllowed(qualityModel.Quality, profile);

            if (!isAllowed)
            {
                _logger.LogInformation("[Release Evaluator] {Title} - REJECTED: Quality '{Quality}' is not allowed by profile '{Profile}'",
                    release.Title, evaluation.Quality, profile.Name);
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("[Release Evaluator] Profile '{Profile}' allows: [{AllowedItems}]",
                        profile.Name, string.Join(", ", profile.Items.Where(q => q.Allowed).Select(q => q.Name)));
                }
                evaluation.Rejections.Add(QualityNotWantedRejection(evaluation.Quality));
            }
        }

        // Check file size limits using per-quality definitions
        // Size limits are defined in MB per minute of runtime
        // SKIP size validation for weekly packs - they contain multiple events so will always be large
        if (isPack || isSizeExemptPack)
        {
            _logger.LogDebug("[Release Evaluator] {Title} - Skipping size validation (weekly pack)", release.Title);
        }
        else if (allowHighlights && HighlightsPattern.IsMatch(release.Title))
        {
            // Highlights run a fraction of the event's length, so a
            // MB-per-minute floor computed from full-event runtime would
            // reject every one of them. Leagues that opt into highlights
            // skip the size gates for highlights-tagged releases.
            _logger.LogDebug("[Release Evaluator] {Title} - Skipping size validation (highlights release, league allows highlights)", release.Title);
        }
        else if (release.Size > 0 && qualityDefinitions != null && qualityDefinitions.Any())
        {
            var sizeRejection = ValidateSizeAgainstQualityDefinition(
                release,
                qualityModel.Quality,
                qualityDefinitions,
                minimumSizeRuntimeMinutes,
                configuredSizeRuntimeMinutes);

            if (sizeRejection != null)
            {
                evaluation.Rejections.Add(sizeRejection);
            }

            // Calculate size score for tiebreaking (proximity to preferred size)
            evaluation.SizeScore = CalculateSizeScore(
                release.Size,
                qualityModel.Quality,
                qualityDefinitions,
                configuredSizeRuntimeMinutes);
        }
        else if (profile != null && release.Size > 0)
        {
            // Fallback to profile-level size limits if no quality definitions
            var sizeMB = release.Size / (1024.0 * 1024.0);

            if (profile.MaxSize.HasValue && sizeMB > profile.MaxSize.Value)
            {
                evaluation.Rejections.Add($"Size {sizeMB:F1}MB exceeds maximum {profile.MaxSize.Value}MB");
            }
            else if (profile.MinSize.HasValue && sizeMB < profile.MinSize.Value)
            {
                evaluation.Rejections.Add($"Size {sizeMB:F1}MB is below minimum {profile.MinSize.Value}MB");
            }
        }

        // Evaluate custom formats
        if (customFormats != null && customFormats.Any())
        {
            var formatEval = EvaluateCustomFormats(release, customFormats, profile, isPack);
            evaluation.MatchedFormats = formatEval.MatchedFormats;
            evaluation.CustomFormatScore = formatEval.TotalScore;
        }

        // Check minimum custom format score (releases below this are rejected)
        // Skip this check for weekly packs - they often have different naming conventions
        if (!isPack && profile != null && profile.MinFormatScore.HasValue &&
            evaluation.CustomFormatScore < profile.MinFormatScore.Value)
        {
            evaluation.Rejections.Add(BelowMinimumFormatScoreRejection(evaluation.CustomFormatScore, profile.MinFormatScore.Value));
        }

        // Check seeders for torrents
        if (release.Seeders.HasValue && release.Seeders.Value == 0)
        {
            evaluation.Rejections.Add("No seeders available");
        }

        // Calculate total score for display purposes
        // Note: Sportarr compares Quality and CF Score separately in priority order
        // (Quality trumps CF score - see IndexerSearchService sorting)
        // This combined score is for UI display/reference only
        evaluation.TotalScore = evaluation.QualityScore + evaluation.CustomFormatScore;

        // Approved must reflect the rejection list: a caller that gates on
        // it alone (rather than re-checking Rejections) must never auto-grab
        // a rejected release. Manual search still SHOWS rejected releases -
        // the UI lists them with their rejection reasons and lets the user
        // download anyway; that display choice doesn't belong in this flag.
        evaluation.Approved = !evaluation.Rejections.Any();

        _logger.LogDebug(
            "[Release Evaluator] {Title} - Quality: {Quality} ({QScore}), CF Score: {CScore}, Total: {Total}",
            release.Title, evaluation.Quality, evaluation.QualityScore,
            evaluation.CustomFormatScore, evaluation.TotalScore);

        return evaluation;
    }

    private static int ResolveMinimumSizeRuntimeMinutes(
        string? sport,
        string? eventTitle,
        int configuredRuntimeMinutes)
    {
        if (!EventPartDetector.IsMotorsport(sport ?? "") || string.IsNullOrWhiteSpace(eventTitle))
            return configuredRuntimeMinutes;

        var session = EventPartDetector.DetectMotorsportSessionFromFilename(eventTitle);
        return session is "Qualifying" or "Qualifying 1" or "Qualifying 2" or "Sprint Qualifying"
            ? Math.Min(configuredRuntimeMinutes, MotorsportQualifyingSizeRuntimeMinutes)
            : configuredRuntimeMinutes;
    }

    /// <summary>
    /// Calculate the configured quality profile rank.
    /// Fall back to deterministic scoring when no profile is available.
    /// </summary>
    private static int CalculateQualityScore(QualityParser.QualityDefinition quality, QualityProfile? profile)
    {
        return profile?.Items?.Count > 0
            ? Helpers.QualityProfileRanker.GetRank(profile, quality.Name)
            : CalculateQualityScoreFromDefinition(quality);
    }

    /// <summary>
    /// Deterministic quality score from a QualityDefinition.
    /// Resolution is the primary factor, source is the secondary factor.
    /// </summary>
    public static int CalculateQualityScoreFromDefinition(QualityParser.QualityDefinition quality)
    {
        var score = quality.Resolution switch
        {
            QualityParser.Resolution.R2160p => 600,
            QualityParser.Resolution.R1080p => 500,
            QualityParser.Resolution.R720p => 400,
            QualityParser.Resolution.R576p => 300,
            QualityParser.Resolution.R540p => 250,
            QualityParser.Resolution.R480p => 200,
            QualityParser.Resolution.R360p => 100,
            _ => 0
        };

        score += quality.Source switch
        {
            QualityParser.QualitySource.BlurayRaw => 50,  // Remux
            QualityParser.QualitySource.Bluray => 40,
            QualityParser.QualitySource.Web => 30,
            QualityParser.QualitySource.WebRip => 25,
            QualityParser.QualitySource.Television => 20,
            QualityParser.QualitySource.DVD => 10,
            _ => 0
        };

        return score;
    }

    /// <summary>
    /// Calculate quality score from a quality name string.
    /// Public API for use by other services (DVR integration, upgrade checks, etc.)
    /// </summary>
    public static int CalculateQualityScoreFromName(string? qualityName)
    {
        if (string.IsNullOrEmpty(qualityName)) return 0;
        var qualityModel = QualityParser.ParseQuality(qualityName);
        return CalculateQualityScoreFromDefinition(qualityModel.Quality);
    }

    /// <summary>
    /// Calculate quality score for a quality name string (public API for DVR integration)
    /// </summary>
    public int CalculateQualityScore(string qualityName, QualityProfile? profile)
    {
        return CalculateQualityScoreFromName(qualityName);
    }

    /// <summary>
    /// Calculate custom format score for a synthetic title (public API for DVR integration).
    /// Only evaluates ReleaseTitleSpecification specs since synthetic titles don't have
    /// language, indexer, or other metadata that other spec types need.
    /// </summary>
    public int CalculateCustomFormatScore(string syntheticTitle, QualityProfile? profile, List<CustomFormat>? customFormats)
    {
        if (profile == null || profile.FormatItems == null || !profile.FormatItems.Any())
            return 0;

        if (customFormats == null || !customFormats.Any())
            return 0;

        var totalScore = 0;

        // Sum the profile's score for every custom format that matches the title.
        foreach (var format in customFormats)
        {
            if (!DoesFormatMatchTitle(format, syntheticTitle))
                continue;

            var formatItem = profile.FormatItems?.FirstOrDefault(f => f.FormatId == format.Id);
            if (formatItem != null)
            {
                totalScore += formatItem.Score;
            }
        }

        return totalScore;
    }

    /// <summary>
    /// Whether a custom format matches a release title. A format matches only if it
    /// has at least one ReleaseTitleSpecification and all of its title specs pass
    /// (honoring Negate/Required). Formats whose Required specs can't be evaluated
    /// from a title string alone (e.g. language) do not match.
    /// </summary>
    private static bool DoesFormatMatchTitle(CustomFormat format, string title)
    {
        if (format.Specifications == null || !format.Specifications.Any())
            return false;

        var hasAnyTitleSpec = false;
        var allTitleSpecsMatch = true;

        foreach (var spec in format.Specifications)
        {
            if (spec.Implementation == "ReleaseTitleSpecification")
            {
                hasAnyTitleSpec = true;
                var matches = MatchesTitleSpecification(spec, title);
                if (spec.Negate)
                    matches = !matches;
                if (spec.Required && !matches)
                    return false;
                if (!matches)
                    allTitleSpecsMatch = false;
            }
            else if (spec.Required)
            {
                // A Required non-title spec (e.g. language) can't be satisfied from a title string.
                return false;
            }
            // Non-required, non-title specs are ignored - we can't evaluate them from a title.
        }

        return hasAnyTitleSpec && allTitleSpecsMatch;
    }

    /// <summary>
    /// The custom formats that match a title and the profile's score for each,
    /// ordered by absolute score. Backs the profile preview so a user can see how a
    /// profile would score a release, from a title string alone - no file involved.
    /// </summary>
    public List<(string Name, int Score)> GetMatchedFormats(string title, QualityProfile? profile, List<CustomFormat>? customFormats)
    {
        var matched = new List<(string, int)>();
        if (profile?.FormatItems == null || customFormats == null)
            return matched;

        foreach (var format in customFormats)
        {
            if (!DoesFormatMatchTitle(format, title))
                continue;

            var formatItem = profile.FormatItems.FirstOrDefault(f => f.FormatId == format.Id);
            if (formatItem != null && formatItem.Score != 0)
                matched.Add((format.Name, formatItem.Score));
        }

        return matched.OrderByDescending(m => Math.Abs(m.Item2)).ToList();
    }

    /// <summary>
    /// Match a ReleaseTitleSpecification against a title using regex
    /// </summary>
    private static bool MatchesTitleSpecification(FormatSpecification spec, string title)
    {
        if (string.IsNullOrEmpty(title))
            return false;

        // Get the regex pattern from Fields dictionary
        if (!spec.Fields.TryGetValue("value", out var valueObj))
            return false;

        var pattern = valueObj?.ToString();
        if (string.IsNullOrEmpty(pattern))
            return false;

        try
        {
            return Regex.IsMatch(title, pattern, RegexOptions.IgnoreCase);
        }
        catch
        {
            // If regex fails, fall back to contains check
            return title.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Check if quality matches a quality profile item (including groups)
    /// Uses QualityParser for robust matching
    /// </summary>
    private bool MatchesQualityItem(QualityParser.QualityDefinition quality, QualityItem item)
    {
        // If this item is a group, check if quality matches any child item
        if (item.IsGroup && item.Items != null)
        {
            foreach (var childItem in item.Items)
            {
                if (MatchesQualityItem(quality, childItem))
                {
                    return true;
                }
            }
        }

        // Use QualityParser's matching logic
        return QualityParser.MatchesProfileItem(quality, item.Name);
    }

    /// <summary>
    /// Check if quality is allowed in profile (handles quality groups).
    /// Public because the quality-profile preview endpoint applies the same
    /// gate to its sample releases - a preview that shows "grab" for a
    /// resolution the profile rejects is lying to the user.
    /// </summary>
    public bool IsQualityAllowed(QualityParser.QualityDefinition quality, QualityProfile profile)
    {
        if (!profile.Items.Any())
            return true;

        // Check if any allowed item matches
        foreach (var item in profile.Items)
        {
            if (!item.Allowed)
                continue;

            // If it's a group, check all children
            if (item.IsGroup && item.Items != null)
            {
                foreach (var childItem in item.Items)
                {
                    // For groups, the group's Allowed state controls all children
                    if (MatchesQualityItem(quality, childItem))
                    {
                        _logger.LogDebug("[Release Evaluator] Quality '{Quality}' allowed via group '{Group}' -> '{Child}'",
                            quality.Name, item.Name, childItem.Name);
                        return true;
                    }
                }

                // Also check if quality matches the group itself (for WEB groups, etc.)
                if (QualityParser.MatchesProfileItem(quality, item.Name))
                {
                    _logger.LogDebug("[Release Evaluator] Quality '{Quality}' allowed via group '{Group}'",
                        quality.Name, item.Name);
                    return true;
                }
            }

            // Direct match
            if (MatchesQualityItem(quality, item))
            {
                _logger.LogDebug("[Release Evaluator] Quality '{Quality}' allowed via profile item '{Item}'",
                    quality.Name, item.Name);
                return true;
            }
        }

        _logger.LogDebug("[Release Evaluator] Quality '{Quality}' (source: {Source}, resolution: {Resolution}) not found in allowed items",
            quality.Name, quality.Source, quality.Resolution);
        return false;
    }

    /// <summary>
    /// Evaluate which custom formats match this release.
    /// Uses caching to avoid expensive regex evaluation on repeated searches.
    ///
    /// Cache strategy:
    /// - Cache which formats MATCH (expensive regex work)
    /// - Look up SCORES at runtime (cheap dictionary lookup, profile-dependent)
    /// </summary>
    /// <param name="isPack">For weekly packs, skip penalty formats like No-RlsGroup</param>
    private (List<MatchedFormat> MatchedFormats, int TotalScore) EvaluateCustomFormats(
        ReleaseSearchResult release,
        List<CustomFormat> allFormats,
        QualityProfile? profile,
        bool isPack = false)
    {
        // Try to get cached format matches first (avoids expensive regex evaluation)
        var evidenceFingerprint = CustomFormatMatchCache.CreateEvidenceFingerprint(release);
        var cached = _cfCache.TryGetCached(release.Title, evidenceFingerprint);
        if (cached != null)
        {
            // Cache hit! Just look up scores (fast dictionary lookup)
            return _cfCache.CalculateScores(cached, profile, isPack);
        }

        // Cache miss - need to evaluate formats (expensive regex work)
        var matchedFormats = new List<MatchedFormat>();
        var matchedFormatInfo = new List<(int FormatId, string FormatName)>();
        var totalScore = 0;

        // Log profile FormatItems status for debugging
        if (profile != null)
        {
            _logger.LogDebug("[Release Evaluator] Profile '{ProfileName}' has {FormatItemCount} FormatItems configured",
                profile.Name, profile.FormatItems?.Count ?? 0);
        }

        // For weekly packs, identify penalty formats to skip (they use different naming conventions)
        var packSkipPatterns = new[] { "no-rlsgroup", "no-releasegroup", "no-group", "unknown-group" };

        foreach (var format in allFormats)
        {
            if (DoesFormatMatch(release, format))
            {
                // Track matched format for caching (stores ID and name)
                matchedFormatInfo.Add((format.Id, format.Name));

                // Get score for this format from profile's FormatItems.
                // Scores must be explicitly configured per profile.
                var formatItem = profile?.FormatItems?.FirstOrDefault(fi => fi.FormatId == format.Id);
                var formatScore = formatItem?.Score ?? 0;

                // For weekly packs, skip penalty formats that don't apply (e.g., No-RlsGroup)
                // Pack releases often have different naming conventions
                if (isPack && formatScore < 0)
                {
                    var formatNameLower = format.Name.ToLowerInvariant().Replace(" ", "").Replace("-", "");
                    if (packSkipPatterns.Any(p => formatNameLower.Contains(p.Replace("-", ""))))
                    {
                        _logger.LogDebug("[Release Evaluator] Skipping penalty format '{Format}' for weekly pack: {Title}",
                            format.Name, release.Title);
                        continue;
                    }
                }

                // Log significant scores (positive bonuses or negative penalties)
                if (formatScore >= 100 || formatScore <= -100)
                {
                    _logger.LogInformation("[Release Evaluator] Format '{Format}' matched with significant score {Score} for '{ReleaseTitle}'",
                        format.Name, formatScore, release.Title);
                }

                matchedFormats.Add(new MatchedFormat
                {
                    Name = format.Name,
                    Score = formatScore
                });

                totalScore += formatScore;
            }
        }

        // Cache the format matches for future searches (only caches which formats matched, not scores)
        _cfCache.Store(release.Title, matchedFormatInfo, evidenceFingerprint);

        // Log total score summary for releases with significant negative scores
        if (totalScore <= -1000 && matchedFormats.Any())
        {
            var negativeFormats = matchedFormats.Where(m => m.Score < 0).OrderBy(m => m.Score).ToList();
            _logger.LogWarning("[Release Evaluator] LARGE NEGATIVE SCORE ({Score}) for '{Title}'. " +
                "Negative formats: {NegativeFormats}",
                totalScore, release.Title,
                string.Join(", ", negativeFormats.Select(m => $"{m.Name}({m.Score})")));
        }

        return (matchedFormats, totalScore);
    }

    /// <summary>
    /// Check if a custom format matches a release. TRaSH formats are
    /// written against these semantics:
    ///   1. Evaluate ALL specifications (apply negate flag)
    ///   2. Every Required specification must match
    ///   3. Specifications of the same type are alternatives; different types
    ///      are cumulative. Each implementation group needs at least one match.
    ///
    /// The grouping is what makes a web tier mean "(any of these release
    /// groups) AND (source is WEBDL or WEBRIP)". Treating every non-required
    /// spec as one flat OR made the two source specs satisfy the whole
    /// format, so every WEB release matched every tier regardless of its
    /// release group.
    ///
    /// A gate-style format still works. SDR with 2160p (required), HDR
    /// formats (negate, non-required) and SDR (non-required) matches 2160p
    /// content that either lacks HDR markers or names SDR, because the two
    /// non-required specs share one implementation group.
    /// </summary>
    private bool DoesFormatMatch(ReleaseSearchResult release, CustomFormat format)
    {
        if (!format.Specifications.Any())
        {
            return false; // Empty format matches nothing
        }

        // Evaluate all specifications
        var specResults = format.Specifications.Select(spec => new
        {
            Spec = spec,
            Matched = EvaluateSpecification(release, spec)
        }).ToList();

        // Rule 1: If ANY required specification fails, format doesn't match
        var failedRequired = specResults.Where(r => r.Spec.Required && !r.Matched).ToList();
        if (failedRequired.Any())
        {
            _logger.LogDebug("[Custom Format] '{Format}' - REJECTED: Required spec(s) failed: {FailedSpecs}",
                format.Name, string.Join(", ", failedRequired.Select(r => r.Spec.Name)));
            return false;
        }

        // Rule 2: every implementation group needs at least one matching spec.
        foreach (var group in specResults.GroupBy(r => NormalizeImplementation(r.Spec.Implementation)))
        {
            if (!group.Any(r => r.Matched))
            {
                _logger.LogDebug("[Custom Format] '{Format}' - REJECTED: No {Implementation} specification matched ({Count} alternatives)",
                    format.Name, group.Key, group.Count());
                return false;
            }
        }

        var passedSpecs = specResults.Where(r => r.Matched).Select(r => r.Spec.Name).ToList();
        _logger.LogDebug("[Custom Format] '{Format}' - MATCHED via specs: {PassedSpecs}",
            format.Name, string.Join(", ", passedSpecs));
        return true;
    }

    /// <summary>
    /// Normalize implementation names to handle both full and short forms
    /// e.g., "ReleaseTitleSpecification" -> "ReleaseTitle"
    /// </summary>
    private string NormalizeImplementation(string implementation)
    {
        // Strip "Specification" suffix if present (imported JSON may use full names)
        if (implementation.EndsWith("Specification", StringComparison.OrdinalIgnoreCase))
        {
            return implementation[..^"Specification".Length];
        }
        return implementation;
    }

    /// <summary>
    /// Evaluate a single specification against a release
    /// Returns the match result BEFORE applying negate (negate is applied inside)
    /// </summary>
    private bool EvaluateSpecification(ReleaseSearchResult release, FormatSpecification spec)
    {
        var normalizedImpl = NormalizeImplementation(spec.Implementation);
        bool matches = normalizedImpl switch
        {
            "ReleaseTitle" => EvaluateReleaseTitleSpec(release, spec),
            "Source" => EvaluateSourceSpec(release, spec),
            "Resolution" => EvaluateResolutionSpec(release, spec),
            "ReleaseGroup" => EvaluateReleaseGroupSpec(release, spec),
            "Language" => EvaluateLanguageSpec(release, spec),
            "Size" => EvaluateSizeSpec(release, spec),
            "QualityModifier" => EvaluateQualityModifierSpec(release, spec),
            "IndexerFlag" => EvaluateIndexerFlagSpec(release, spec),
            "ReleaseType" => EvaluateReleaseTypeSpec(release, spec),
            _ => false
        };

        // Apply negate (the specification-level inversion flag)
        return spec.Negate ? !matches : matches;
    }

    /// <summary>
    /// Evaluate ReleaseTitle specification (regex match against release title)
    /// </summary>
    private bool EvaluateReleaseTitleSpec(ReleaseSearchResult release, FormatSpecification spec)
    {
        var pattern = GetFieldValue(spec, "value");
        if (string.IsNullOrEmpty(pattern))
            return false;

        try
        {
            return Regex.IsMatch(release.Title, pattern, RegexOptions.IgnoreCase);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Custom Format] Invalid regex in spec '{Name}': {Pattern}", spec.Name, pattern);
            return false;
        }
    }

    /// <summary>
    /// Evaluate Source specification (matches media source).
    /// Source enum values (TRaSH Guides custom-format format):
    ///   0 = Unknown, 1 = Television, 2 = TelevisionRaw, 3 = WEBDL, 4 = WEBRip,
    ///   5 = DVD, 6 = Bluray, 7 = BlurayRaw (Remux)
    /// </summary>
    private bool EvaluateSourceSpec(ReleaseSearchResult release, FormatSpecification spec)
    {
        var value = GetFieldValue(spec, "value");
        if (string.IsNullOrEmpty(value))
            return false;

        var qualityModel = QualityParser.ParseQuality(release.Title);
        var detectedSource = qualityModel.Quality.Source;

        if (detectedSource == QualityParser.QualitySource.Unknown)
            return false;

        // Handle numeric IDs (TRaSH format) or string names
        if (int.TryParse(value, out var sourceId))
        {
            // Map source IDs to QualitySource enum
            // These IDs match TRaSH Guides custom format specifications
            var expectedSource = sourceId switch
            {
                1 => QualityParser.QualitySource.Television,  // Television (HDTV/SDTV)
                2 => QualityParser.QualitySource.Television,  // TelevisionRaw
                3 => QualityParser.QualitySource.Web,         // WEBDL
                4 => QualityParser.QualitySource.WebRip,      // WEBRip
                5 => QualityParser.QualitySource.DVD,         // DVD
                6 => QualityParser.QualitySource.Bluray,      // Bluray
                7 => QualityParser.QualitySource.BlurayRaw,   // BlurayRaw (Remux)
                _ => (QualityParser.QualitySource?)null
            };
            return expectedSource.HasValue && detectedSource == expectedSource.Value;
        }

        // String name matching
        var normalizedValue = value.ToLowerInvariant().Replace("-", "").Replace(" ", "");
        return normalizedValue switch
        {
            "dvd" => detectedSource == QualityParser.QualitySource.DVD,
            "sdtv" or "hdtv" or "television" or "tv" => detectedSource == QualityParser.QualitySource.Television,
            "webrip" => detectedSource == QualityParser.QualitySource.WebRip,
            "webdl" or "web" => detectedSource == QualityParser.QualitySource.Web,
            "bluray" => detectedSource == QualityParser.QualitySource.Bluray,
            "remux" or "blurayraw" => detectedSource == QualityParser.QualitySource.BlurayRaw,
            _ => false
        };
    }

    /// <summary>
    /// Evaluate Resolution specification.
    /// TRaSH custom formats use actual resolution values (360, 480, 540, 576,
    /// 720, 1080, 2160) not sequential IDs.
    /// </summary>
    private bool EvaluateResolutionSpec(ReleaseSearchResult release, FormatSpecification spec)
    {
        var value = GetFieldValue(spec, "value");
        if (string.IsNullOrEmpty(value))
            return false;

        var qualityModel = QualityParser.ParseQuality(release.Title);
        var detectedResolution = qualityModel.Quality.Resolution;

        if (detectedResolution == QualityParser.Resolution.Unknown)
            return false;

        // Handle numeric values (TRaSH format uses actual resolution values like 2160, 1080, etc.)
        if (int.TryParse(value, out var resolutionValue))
        {
            // Map resolution values to Resolution enum
            // TRaSH Guides use actual resolution values (e.g., 2160 for 4K, 1080 for Full HD)
            var expectedResolution = resolutionValue switch
            {
                360 => QualityParser.Resolution.R360p,
                480 => QualityParser.Resolution.R480p,
                540 => QualityParser.Resolution.R540p,
                576 => QualityParser.Resolution.R576p,
                720 => QualityParser.Resolution.R720p,
                1080 => QualityParser.Resolution.R1080p,
                2160 => QualityParser.Resolution.R2160p,
                _ => (QualityParser.Resolution?)null
            };
            return expectedResolution.HasValue && detectedResolution == expectedResolution.Value;
        }

        // String name matching (e.g., "1080p", "4k", "UHD")
        var normalizedValue = value.ToLowerInvariant().Replace("p", "");
        return normalizedValue switch
        {
            "360" => detectedResolution == QualityParser.Resolution.R360p,
            "480" => detectedResolution == QualityParser.Resolution.R480p,
            "540" => detectedResolution == QualityParser.Resolution.R540p,
            "576" => detectedResolution == QualityParser.Resolution.R576p,
            "720" => detectedResolution == QualityParser.Resolution.R720p,
            "1080" => detectedResolution == QualityParser.Resolution.R1080p,
            "2160" or "4k" or "uhd" => detectedResolution == QualityParser.Resolution.R2160p,
            _ => false
        };
    }

    /// <summary>
    /// Evaluate ReleaseGroup specification (regex match against detected release group)
    /// </summary>
    private bool EvaluateReleaseGroupSpec(ReleaseSearchResult release, FormatSpecification spec)
    {
        var pattern = GetFieldValue(spec, "value");
        if (string.IsNullOrEmpty(pattern))
            return false;

        var releaseGroup = ReleaseGroupParser.Parse(release.Title);
        if (releaseGroup == null) return false;

        try
        {
            return Regex.IsMatch(releaseGroup, pattern, RegexOptions.IgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Evaluate Language specification.
    /// Multi-language releases (MULTI) are treated as including English since
    /// they typically do, so MULTI releases are not penalized for language
    /// custom formats.
    /// </summary>
    private bool EvaluateLanguageSpec(ReleaseSearchResult release, FormatSpecification spec)
    {
        var value = GetFieldValue(spec, "value");
        if (string.IsNullOrEmpty(value))
            return false;

        // Use LanguageDetector which defaults to English when no explicit language tag found.
        // Unmarked releases are assumed English.
        var detectedLanguage = LanguageDetector.DetectLanguage(release.Title);

        // Multi-language releases are treated as satisfying English/Original language requirements
        // MULTI releases typically include English and other languages
        // Dual Audio releases also typically include English
        var isMultiLanguage = detectedLanguage == "Multi" || detectedLanguage == "Dual Audio";

        // Handle numeric IDs (TRaSH format) or language names
        if (int.TryParse(value, out var langId))
        {
            // Map language IDs to language names
            // Special IDs: -2 = Original (series original language), -1 = Any, 0 = Unknown
            // For sports content, "Original" is always English
            var targetLanguage = langId switch
            {
                -2 => "English", // Original language - for sports, this is always English
                -1 => detectedLanguage, // Any language - always matches
                0 => "English", // Unknown - treat as English (safe default)
                1 => "English",
                2 => "French",
                3 => "Spanish",
                4 => "German",
                5 => "Italian",
                8 => "Japanese",
                10 => "Russian",
                11 => "Portuguese",
                12 => "Dutch",
                13 => "Swedish",
                14 => "Norwegian",
                15 => "Danish",
                16 => "Finnish",
                17 => "Turkish",
                18 => "Greek",
                19 => "Korean",
                20 => "Hungarian",
                21 => "Hebrew",
                22 => "Lithuanian",
                23 => "Czech",
                24 => "Hindi",
                25 => "Romanian",
                26 => "Thai",
                27 => "Bulgarian",
                28 => "Polish",
                29 => "Chinese",
                30 => "Vietnamese",
                31 => "Arabic",
                32 => "Ukrainian",
                33 => "Persian",
                34 => "Bengali",
                35 => "Slovak",
                36 => "Latvian",
                37 => "Indonesian",
                38 => "Catalan",
                39 => "Bosnian",
                _ => null
            };

            if (targetLanguage == null)
                return false;

            // Multi-language releases satisfy English/Original language requirements
            // They typically include English plus other languages
            if (isMultiLanguage && (targetLanguage == "English" || langId == -2 || langId == -1))
            {
                _logger.LogDebug("[Language Spec] Multi-language release satisfies '{Target}' requirement", targetLanguage);
                return true;
            }

            // Per-indexer Multi Languages: when the indexer declares which
            // languages its MULTI releases carry, the spec matches any of
            // those declared languages.
            if (isMultiLanguage && release.MultiLanguageNames is { Count: > 0 } &&
                release.MultiLanguageNames.Any(l => string.Equals(l, targetLanguage, StringComparison.OrdinalIgnoreCase)))
            {
                _logger.LogDebug("[Language Spec] Multi-language release carries '{Target}' per indexer Multi Languages", targetLanguage);
                return true;
            }

            // Compare detected language with target
            return string.Equals(detectedLanguage, targetLanguage, StringComparison.OrdinalIgnoreCase);
        }

        // Direct language name comparison
        // Multi-language releases satisfy English requirements
        if (isMultiLanguage && value.Equals("English", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("[Language Spec] Multi-language release satisfies 'English' requirement");
            return true;
        }

        // Per-indexer Multi Languages, name-valued specs.
        if (isMultiLanguage && release.MultiLanguageNames is { Count: > 0 } &&
            release.MultiLanguageNames.Any(l => string.Equals(l, value, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return string.Equals(detectedLanguage, value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Evaluate Size specification
    /// </summary>
    private bool EvaluateSizeSpec(ReleaseSearchResult release, FormatSpecification spec)
    {
        if (release.Size <= 0)
            return false;

        var sizeGB = release.Size / (1024.0 * 1024.0 * 1024.0);

        var minValue = GetFieldNumeric(spec, "min");
        var maxValue = GetFieldNumeric(spec, "max");

        if (minValue.HasValue && sizeGB < minValue.Value)
            return false;
        if (maxValue.HasValue && sizeGB > maxValue.Value)
            return false;

        return minValue.HasValue || maxValue.HasValue;
    }

    /// <summary>
    /// Evaluate QualityModifier specification (Remux, Proper, Repack, etc.)
    /// </summary>
    private bool EvaluateQualityModifierSpec(ReleaseSearchResult release, FormatSpecification spec)
    {
        var value = GetFieldValue(spec, "value");
        if (string.IsNullOrEmpty(value))
            return false;

        var title = release.Title;

        // Handle numeric IDs or string names
        if (int.TryParse(value, out var modifierId))
        {
            // The ids follow the enum these formats are exported with:
            // 0 none, 1 regional, 2 screener, 3 raw HD, 4 disc, 5 remux.
            // The old table paired the numbers with a different list
            // entirely, so an imported remux condition matched the word
            // "Regional" and scored the wrong releases at both ends.
            var pattern = modifierId switch
            {
                1 => @"\bRegional\b",
                2 => @"\b(Screener|SCR|DVDSCR|BDSCR)\b",
                3 => @"\bRaw[-_. ]?HD\b",
                4 => @"\b(BR[-_. ]?DISK|COMPLETE[-_. ]BLURAY|BD(25|50|66|100))\b",
                5 => @"\bRemux\b",
                _ => null
            };

            if (pattern == null)
                return false;

            return Regex.IsMatch(title, pattern, RegexOptions.IgnoreCase);
        }

        // Direct string match
        return Regex.IsMatch(title, $@"\b{Regex.Escape(value)}\b", RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// Evaluate IndexerFlag specification
    /// </summary>
    private bool EvaluateIndexerFlagSpec(ReleaseSearchResult release, FormatSpecification spec)
    {
        // IndexerFlag requires metadata from the indexer that may not be available
        // For now, check common flags that might be in the title
        var value = GetFieldValue(spec, "value");
        if (string.IsNullOrEmpty(value))
            return false;

        // Check if release has indexer flags
        if (release.IndexerFlags == null)
            return false;

        // Handle numeric IDs
        if (int.TryParse(value, out var flagId))
        {
            var flagName = flagId switch
            {
                1 => "freeleech",
                2 => "halfleech",
                4 => "doubleupload",
                8 => "internal",
                16 => "scene",
                32 => "freeleech75",
                64 => "freeleech25",
                _ => null
            };

            if (flagName == null)
                return false;

            return release.IndexerFlags.Contains(flagName, StringComparison.OrdinalIgnoreCase);
        }

        return release.IndexerFlags.Contains(value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Evaluate ReleaseType specification (single event vs. multi-event pack)
    /// </summary>
    private bool EvaluateReleaseTypeSpec(ReleaseSearchResult release, FormatSpecification spec)
    {
        var value = GetFieldValue(spec, "value");
        if (string.IsNullOrEmpty(value))
            return false;

        if (!Enum.TryParse<ReleaseType>(value, ignoreCase: true, out var expectedType))
            return false;

        var detected = ReleaseTypeDetector.Detect(release.Title, release.SportarrLeagueId, release.SportarrEventId);
        return detected == expectedType;
    }

    /// <summary>
    /// Get string field value from specification
    /// </summary>
    private string? GetFieldValue(FormatSpecification spec, string fieldName)
    {
        if (!spec.Fields.TryGetValue(fieldName, out var value))
            return null;

        return value switch
        {
            string s => s,
            JsonElement je when je.ValueKind == JsonValueKind.String => je.GetString(),
            JsonElement je when je.ValueKind == JsonValueKind.Number => je.GetInt32().ToString(),
            _ => value?.ToString()
        };
    }

    /// <summary>
    /// Get numeric field value from specification
    /// </summary>
    private double? GetFieldNumeric(FormatSpecification spec, string fieldName)
    {
        if (!spec.Fields.TryGetValue(fieldName, out var value))
            return null;

        return value switch
        {
            double d => d,
            int i => i,
            float f => f,
            decimal dec => (double)dec,
            JsonElement je when je.ValueKind == JsonValueKind.Number => je.GetDouble(),
            string s when double.TryParse(s, out var parsed) => parsed,
            _ => null
        };
    }

    #region Size Validation

    /// <summary>
    /// Validate release size against quality definition limits.
    /// Returns rejection message if size is outside limits, null if valid.
    ///
    /// Size limits in QualityDefinition are in MB per minute of runtime.
    /// Example: MinSize=15 MB/min for a 180-minute event = 2700 MB minimum
    /// </summary>
    private string? ValidateSizeAgainstQualityDefinition(
        ReleaseSearchResult release,
        QualityParser.QualityDefinition quality,
        List<QualityDefinition> qualityDefinitions,
        int minimumRuntimeMinutes,
        int maximumRuntimeMinutes)
    {
        var qualityDef = FindMatchingQualityDefinition(quality, qualityDefinitions);
        if (qualityDef == null)
        {
            // No quality definition found for this quality - skip size validation
            _logger.LogDebug("[Size Validation] No quality definition found for '{Quality}', skipping size check", quality.Name);
            return null;
        }

        var sizeMB = release.Size / (1024.0 * 1024.0);
        var sizeGB = sizeMB / 1024.0;

        // Calculate size limits based on runtime
        // QualityDefinition stores MB per minute
        var minSizeMB = (double)qualityDef.MinSize * minimumRuntimeMinutes;
        var maxSizeMB = qualityDef.MaxSize.HasValue ? (double)qualityDef.MaxSize.Value * maximumRuntimeMinutes : (double?)null;

        // Check minimum size
        if (sizeMB < minSizeMB)
        {
            var minSizeGB = minSizeMB / 1024.0;
            _logger.LogInformation("[Size Validation] REJECTED: {Title} - Size {SizeGB:F2}GB below minimum {MinGB:F2}GB for {Quality} (runtime: {Runtime}min)",
                release.Title, sizeGB, minSizeGB, qualityDef.Title, minimumRuntimeMinutes);
            return $"Size {sizeGB:F2}GB is below minimum {minSizeGB:F2}GB for {qualityDef.Title} ({qualityDef.MinSize}MB/min × {minimumRuntimeMinutes}min runtime)";
        }

        // Check maximum size (if defined)
        if (maxSizeMB.HasValue && sizeMB > maxSizeMB.Value)
        {
            var maxSizeGB = maxSizeMB.Value / 1024.0;
            _logger.LogInformation("[Size Validation] REJECTED: {Title} - Size {SizeGB:F2}GB exceeds maximum {MaxGB:F2}GB for {Quality} (runtime: {Runtime}min)",
                release.Title, sizeGB, maxSizeGB, qualityDef.Title, maximumRuntimeMinutes);
            return $"Size {sizeGB:F2}GB exceeds maximum {maxSizeGB:F2}GB for {qualityDef.Title} ({qualityDef.MaxSize}MB/min × {maximumRuntimeMinutes}min runtime)";
        }

        _logger.LogDebug("[Size Validation] {Title} - Size {SizeGB:F2}GB is within limits for {Quality} (min: {MinGB:F2}GB, max: {MaxGB}GB)",
            release.Title, sizeGB, qualityDef.Title, minSizeMB / 1024.0,
            maxSizeMB.HasValue ? $"{maxSizeMB.Value / 1024.0:F2}" : "unlimited");

        return null;
    }

    /// <summary>
    /// Calculate size score for tiebreaking.
    ///
    /// When PreferredSize is set:
    ///   - Score = negative absolute distance from preferred size (closer = higher score)
    ///   - Rounded to 200MB chunks to prevent minor differences from affecting selection
    ///
    /// When PreferredSize is not set (unlimited):
    ///   - Score = file size in 200MB chunks (larger = higher score, i.e., prefer larger)
    /// </summary>
    private long CalculateSizeScore(
        long sizeBytes,
        QualityParser.QualityDefinition quality,
        List<QualityDefinition> qualityDefinitions,
        int runtimeMinutes)
    {
        var qualityDef = FindMatchingQualityDefinition(quality, qualityDefinitions);
        var sizeMB = sizeBytes / (1024.0 * 1024.0);

        // Round to 200MB chunks
        var roundedSizeMB = Math.Round(sizeMB / SizeComparisonChunkMB) * SizeComparisonChunkMB;

        if (qualityDef != null && qualityDef.PreferredSize > 0)
        {
            // Calculate preferred size in MB based on runtime
            var preferredSizeMB = (double)qualityDef.PreferredSize * runtimeMinutes;

            // Score is negative distance from preferred (closer = higher score, i.e., less negative)
            var distanceFromPreferred = Math.Abs(roundedSizeMB - preferredSizeMB);
            var roundedDistance = Math.Round(distanceFromPreferred / SizeComparisonChunkMB) * SizeComparisonChunkMB;

            // Return negative distance so higher (less negative) = better
            var score = (long)(-roundedDistance);

            _logger.LogDebug("[Size Score] {Quality} - Size: {SizeMB:F0}MB, Preferred: {PreferredMB:F0}MB, Distance: {Distance:F0}MB, Score: {Score}",
                quality.Name, sizeMB, preferredSizeMB, roundedDistance, score);

            return score;
        }
        else
        {
            // No preferred size - prefer larger files
            var score = (long)roundedSizeMB;

            _logger.LogDebug("[Size Score] {Quality} - Size: {SizeMB:F0}MB (no preferred), Score: {Score} (prefer larger)",
                quality.Name, sizeMB, score);

            return score;
        }
    }

    /// <summary>
    /// Find the matching QualityDefinition for a parsed quality.
    /// Maps quality name/source/resolution to the seeded quality definitions.
    /// </summary>
    private QualityDefinition? FindMatchingQualityDefinition(
        QualityParser.QualityDefinition quality,
        List<QualityDefinition> qualityDefinitions)
    {
        // Build quality name from source and resolution
        var qualityName = quality.Name;

        // Try exact match first
        var exactMatch = qualityDefinitions.FirstOrDefault(qd =>
            qd.Title.Equals(qualityName, StringComparison.OrdinalIgnoreCase));
        if (exactMatch != null)
            return exactMatch;

        // Try matching by building the quality string.
        // Format: "{Source}-{Resolution}" e.g., "WEBDL-1080p", "Bluray-720p"
        var sourceStr = quality.Source switch
        {
            QualityParser.QualitySource.Television => "HDTV",
            QualityParser.QualitySource.Web => "WEBDL",
            QualityParser.QualitySource.WebRip => "WEBRip",
            QualityParser.QualitySource.Bluray => "Bluray",
            QualityParser.QualitySource.BlurayRaw => "Bluray",
            QualityParser.QualitySource.DVD => "DVD",
            _ => null
        };

        var resolutionStr = quality.Resolution switch
        {
            QualityParser.Resolution.R2160p => "2160p",
            QualityParser.Resolution.R1080p => "1080p",
            QualityParser.Resolution.R720p => "720p",
            QualityParser.Resolution.R576p => "576p",
            QualityParser.Resolution.R540p => "540p",
            QualityParser.Resolution.R480p => "480p",
            QualityParser.Resolution.R360p => "360p",
            _ => null
        };

        if (sourceStr != null && resolutionStr != null)
        {
            var composedName = $"{sourceStr}-{resolutionStr}";
            var composedMatch = qualityDefinitions.FirstOrDefault(qd =>
                qd.Title.Equals(composedName, StringComparison.OrdinalIgnoreCase));
            if (composedMatch != null)
                return composedMatch;

            // Try with Remux suffix for BlurayRaw
            if (quality.Source == QualityParser.QualitySource.BlurayRaw)
            {
                var remuxName = $"Bluray-{resolutionStr} Remux";
                var remuxMatch = qualityDefinitions.FirstOrDefault(qd =>
                    qd.Title.Equals(remuxName, StringComparison.OrdinalIgnoreCase));
                if (remuxMatch != null)
                    return remuxMatch;
            }
        }

        // Fallback: try to match by resolution only
        if (resolutionStr != null)
        {
            var resMatch = qualityDefinitions.FirstOrDefault(qd =>
                qd.Title.Contains(resolutionStr, StringComparison.OrdinalIgnoreCase));
            if (resMatch != null)
                return resMatch;
        }

        // Last resort: return Unknown quality definition
        return qualityDefinitions.FirstOrDefault(qd =>
            qd.Title.Equals("Unknown", StringComparison.OrdinalIgnoreCase));
    }

    #endregion
}

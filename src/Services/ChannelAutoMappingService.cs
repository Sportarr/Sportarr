using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Sportarr.Api.Data;
using Sportarr.Api.Models;
using Sportarr.Api.Helpers;

namespace Sportarr.Api.Services;

/// <summary>
/// Service for automatically mapping IPTV channels to leagues based on channel names
/// and network detection. Also handles quality-based channel selection for DVR recordings.
/// </summary>
public class ChannelAutoMappingService
{
    private readonly ILogger<ChannelAutoMappingService> _logger;
    private readonly SportarrDbContext _db;

    public ChannelAutoMappingService(
        ILogger<ChannelAutoMappingService> logger,
        SportarrDbContext db)
    {
        _logger = logger;
        _db = db;
    }

    // ============================================================================
    // Network Detection Patterns
    // Maps channel name patterns to network identifiers
    // ============================================================================

    private static readonly List<NetworkPattern> NetworkPatterns = new()
    {
        // US Networks
        new("ESPN", new[] { "espn", "espn+", "espn2", "espnu", "espnews", "espn deportes" }),
        new("ESPN_PLUS", new[] { "espn+" }),
        new("FOX_SPORTS", new[] { "fox sports", "fs1", "fs2", "fox soccer", "fox deportes", "fox sports 1", "fox sports 2" }),
        new("NBC_SPORTS", new[] { "nbc sports", "nbcsn", "nbc sport" }),
        new("CBS_SPORTS", new[] { "cbs sports", "cbs sport" }),
        new("TNT_SPORTS", new[] { "tnt sports", "tnt" }),
        new("TBS", new[] { "tbs" }),
        new("ABC", new[] { "abc" }),
        new("NBC", new[] { "nbc" }),
        new("CBS", new[] { "cbs" }),
        new("FOX", new[] { "fox" }),
        new("NFL_NETWORK", new[] { "nfl network", "nfl red zone", "nfl redzone" }),
        new("NBA_TV", new[] { "nba tv", "nba league pass" }),
        new("MLB_NETWORK", new[] { "mlb network", "mlb extra innings" }),
        new("NHL_NETWORK", new[] { "nhl network", "nhl center ice" }),
        new("GOLF_CHANNEL", new[] { "golf channel", "golf" }),
        new("TENNIS_CHANNEL", new[] { "tennis channel" }),
        new("FIGHT_NETWORK", new[] { "fight network", "ufc fight pass" }),
        new("PEACOCK", new[] { "peacock" }),
        new("PARAMOUNT_PLUS", new[] { "paramount+", "paramount plus" }),
        new("AMAZON_PRIME", new[] { "prime video", "amazon prime" }),
        new("APPLE_TV", new[] { "apple tv+", "apple tv" }),

        // UK Networks
        new("SKY_SPORTS", new[] { "sky sports", "sky sport", "sky sp" }),
        new("BT_SPORT", new[] { "bt sport", "bt sports", "tnt sports uk" }),
        new("TNT_SPORTS_UK", new[] { "tnt sports uk" }),
        new("BBC_SPORT", new[] { "bbc sport", "bbc one", "bbc two" }),
        new("ITV_SPORT", new[] { "itv sport", "itv" }),
        new("PREMIER_SPORTS", new[] { "premier sports" }),

        // European Networks
        new("DAZN", new[] { "dazn" }),
        new("EUROSPORT", new[] { "eurosport", "euro sport" }),
        new("BEIN_SPORTS", new[] { "bein", "bein sports", "bein sport" }),
        new("MOVISTAR", new[] { "movistar", "movistar+" }),
        new("CANAL_PLUS", new[] { "canal+", "canal plus", "canal +" }),
        new("SKY_ITALIA", new[] { "sky sport italia", "sky calcio" }),
        new("ELEVEN_SPORTS", new[] { "eleven sports", "eleven sport" }),
        new("VIAPLAY", new[] { "viaplay", "via play" }),

        // Australian/NZ Networks
        new("FOX_SPORTS_AU", new[] { "fox sports au", "fox sports australia", "foxtel" }),
        new("OPTUS_SPORT", new[] { "optus sport" }),
        new("STAN_SPORT", new[] { "stan sport" }),
        new("KAYO", new[] { "kayo" }),
        new("SKY_SPORT_NZ", new[] { "sky sport nz", "sky sports nz" }),

        // Canadian Networks
        new("TSN", new[] { "tsn" }),
        new("SPORTSNET", new[] { "sportsnet", "sn" }),

        // South American Networks
        new("ESPN_LATAM", new[] { "espn latam", "espn sur", "espn argentina", "espn mexico" }),
        new("FOX_SPORTS_LATAM", new[] { "fox sports latam", "fox sports mexico" }),

        // Asian Networks
        new("STAR_SPORTS", new[] { "star sports" }),
        new("SUPERSPORT", new[] { "supersport" }),
        new("ASTRO", new[] { "astro supersport", "astro" }),

        // PPV/Premium
        new("PPV", new[] { "ppv", "pay per view", "pay-per-view" }),
        new("UFC", new[] { "ufc" }),
        new("WWE", new[] { "wwe network", "wwe" }),
        new("BOXING", new[] { "showtime boxing", "hbo boxing", "dazn boxing" }),
    };

    // ============================================================================
    // Network to League Mappings
    // Maps networks to the leagues they typically broadcast
    // ============================================================================

    private static readonly Dictionary<string, List<string>> NetworkLeagueMappings = new()
    {
        // ESPN broadcasts
        ["ESPN"] = new() { "NFL", "NBA", "MLB", "NHL", "MLS", "UFC", "College Football", "College Basketball", "Premier League", "La Liga", "Bundesliga", "Serie A", "Formula 1", "NASCAR", "PGA Tour", "Wimbledon", "US Open" },
        ["ESPN_PLUS"] = new() { "UFC", "MLB", "NHL", "MLS", "La Liga", "Bundesliga", "Serie A", "Eredivisie", "FA Cup", "EFL Championship", "PFL", "Bellator" },

        // Fox Sports broadcasts
        ["FOX_SPORTS"] = new() { "NFL", "MLB", "NASCAR", "UFC", "Premier League", "Bundesliga", "CONCACAF Champions League", "Copa America", "FIFA World Cup", "FIFA World Cup Qualifiers", "US Open Cup" },

        // NBC Sports broadcasts
        ["NBC_SPORTS"] = new() { "NFL", "Premier League", "NHL", "NASCAR", "IndyCar", "Tour de France", "Olympics" },

        // CBS Sports broadcasts
        ["CBS_SPORTS"] = new() { "NFL", "NCAA Tournament", "SEC Football", "UEFA Champions League", "UEFA Europa League", "Serie A", "NWSL", "PGA Tour", "Masters" },

        // TNT Sports broadcasts
        ["TNT_SPORTS"] = new() { "NBA", "NHL", "MLB", "UEFA Champions League", "UEFA Europa League", "AEW" },
        ["TNT_SPORTS_UK"] = new() { "Premier League", "UEFA Champions League", "UEFA Europa League", "Boxing", "UFC", "MotoGP" },

        // League-specific networks
        ["NFL_NETWORK"] = new() { "NFL" },
        ["NBA_TV"] = new() { "NBA", "NBA G League", "WNBA" },
        ["MLB_NETWORK"] = new() { "MLB" },
        ["NHL_NETWORK"] = new() { "NHL" },
        ["GOLF_CHANNEL"] = new() { "PGA Tour", "LPGA", "European Tour", "Ryder Cup", "US Open Golf", "The Open Championship", "PGA Championship", "Masters" },
        ["TENNIS_CHANNEL"] = new() { "ATP Tour", "WTA Tour", "Australian Open", "French Open", "Wimbledon", "US Open Tennis" },

        // UK Networks
        ["SKY_SPORTS"] = new() { "Premier League", "EFL Championship", "Scottish Premiership", "Formula 1", "Golf", "Boxing", "Cricket", "NBA", "NFL", "Darts", "WWE", "La Liga" },
        ["BT_SPORT"] = new() { "Premier League", "UEFA Champions League", "UEFA Europa League", "Ligue 1", "Bundesliga", "MotoGP", "UFC", "WWE", "Boxing" },
        ["BBC_SPORT"] = new() { "Premier League", "FA Cup", "Wimbledon", "Olympics", "Six Nations", "Formula 1" },

        // European Networks
        ["DAZN"] = new() { "NFL", "MLB", "Serie A", "La Liga", "Ligue 1", "J1 League", "Boxing", "MMA", "Bellator", "Matchroom Boxing" },
        ["EUROSPORT"] = new() { "Tennis", "Cycling", "Snooker", "Olympics", "Winter Sports", "Tour de France" },
        ["BEIN_SPORTS"] = new() { "La Liga", "Ligue 1", "Serie A", "Premier League", "Bundesliga", "Turkish Super Lig", "AFC Champions League" },
        ["CANAL_PLUS"] = new() { "Ligue 1", "Premier League", "Top 14", "Formula 1", "MotoGP" },
        ["MOVISTAR"] = new() { "La Liga", "UEFA Champions League", "MotoGP", "Formula 1", "Cycling" },
        ["ELEVEN_SPORTS"] = new() { "La Liga", "Serie A", "Bundesliga", "Formula 1", "NASCAR" },

        // Australian Networks
        ["FOX_SPORTS_AU"] = new() { "AFL", "NRL", "A-League", "Cricket", "Supercars", "Formula 1", "UFC" },
        ["OPTUS_SPORT"] = new() { "Premier League", "UEFA Champions League", "UEFA Europa League", "J1 League", "K League" },
        ["KAYO"] = new() { "AFL", "NRL", "A-League", "Cricket", "NBA", "NFL", "Formula 1", "MotoGP" },

        // Canadian Networks
        ["TSN"] = new() { "NHL", "CFL", "NBA", "MLB", "MLS", "Premier League", "Curling", "Tennis" },
        ["SPORTSNET"] = new() { "NHL", "MLB", "NBA", "Premier League", "WWE" },

        // Latin American Networks
        ["ESPN_LATAM"] = new() { "NFL", "NBA", "MLB", "UFC", "Liga MX", "Copa Libertadores", "Copa America", "Formula 1" },
        ["FOX_SPORTS_LATAM"] = new() { "Liga MX", "Copa Libertadores", "Formula 1", "UFC", "NFL" },

        // Asian Networks
        ["STAR_SPORTS"] = new() { "IPL", "Cricket", "Premier League", "La Liga", "Bundesliga", "Kabaddi", "Hockey India League" },
        ["SUPERSPORT"] = new() { "Premier League", "La Liga", "Serie A", "Rugby", "Cricket", "PSL" },

        // Fighting Sports
        ["FIGHT_NETWORK"] = new() { "UFC", "Bellator", "ONE Championship", "Boxing", "MMA", "Kickboxing" },
        ["UFC"] = new() { "UFC" },
        ["WWE"] = new() { "WWE" },
        ["BOXING"] = new() { "Boxing", "WBC", "WBA", "IBF", "WBO" },
        ["PPV"] = new() { "UFC", "Boxing", "WWE", "AEW" },

        // Streaming
        ["PEACOCK"] = new() { "Premier League", "NFL", "WWE", "Olympics", "Golf", "Cycling" },
        ["PARAMOUNT_PLUS"] = new() { "UEFA Champions League", "UEFA Europa League", "Serie A", "NFL", "NWSL", "NCAA" },
        ["AMAZON_PRIME"] = new() { "Premier League", "NFL", "Tennis", "Ligue 1" },
        ["APPLE_TV"] = new() { "MLS", "MLB" },
    };

    // ============================================================================
    // Quality Detection from Channel Names
    // ============================================================================

    /// <summary>
    /// Detected quality information for a channel
    /// </summary>
    public record ChannelQuality(int Height, string Label, int Score)
    {
        public static ChannelQuality Unknown => new(0, "Unknown", 0);
        public static ChannelQuality SD => new(480, "SD", 100);
        public static ChannelQuality HD => new(720, "HD", 200);
        public static ChannelQuality FHD => new(1080, "FHD", 300);
        public static ChannelQuality UHD => new(2160, "4K", 400);
    }

    private static readonly List<(Regex Pattern, ChannelQuality Quality)> QualityPatterns = new()
    {
        // 4K/UHD patterns
        (new Regex(@"\b4k\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), ChannelQuality.UHD),
        (new Regex(@"\buhd\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), ChannelQuality.UHD),
        (new Regex(@"\b2160p?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), ChannelQuality.UHD),
        (new Regex(@"\bultra\s*hd\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), ChannelQuality.UHD),

        // 1080p/FHD patterns
        (new Regex(@"\bfhd\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), ChannelQuality.FHD),
        (new Regex(@"\b1080[pi]?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), ChannelQuality.FHD),
        (new Regex(@"\bfull\s*hd\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), ChannelQuality.FHD),

        // 720p/HD patterns
        (new Regex(@"\b720p?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), ChannelQuality.HD),
        (new Regex(@"\bhd\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), ChannelQuality.HD),

        // SD patterns
        (new Regex(@"\bsd\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), ChannelQuality.SD),
        (new Regex(@"\b480[pi]?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), ChannelQuality.SD),
        (new Regex(@"\b576[pi]?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), ChannelQuality.SD),
    };

    // ============================================================================
    // Auto-Mapping Methods
    // ============================================================================

    /// <summary>
    /// Automatically map all unmapped sports channels to leagues based on detected networks.
    /// Returns the number of new mappings created.
    /// </summary>
    public async Task<AutoMappingResult> AutoMapAllChannelsAsync()
    {
        _logger.LogInformation("[AutoMapping] Starting automatic channel-to-league mapping");

        var result = new AutoMappingResult();

        // Get all enabled channels - we'll check if they're sports-related by network detection
        // Not just IsSportsChannel, as that only catches obvious sports keywords
        var channels = await _db.IptvChannels
            .Include(c => c.LeagueMappings)
            .Include(c => c.Source)
            .Where(c => c.IsEnabled && c.Source != null && c.Source.IsActive)
            .ToListAsync();

        _logger.LogDebug("[AutoMapping] Found {Count} enabled channels to process", channels.Count);

        // Get all leagues in the database
        var leagues = await _db.Leagues.ToListAsync();

        if (leagues.Count == 0)
        {
            _logger.LogWarning("[AutoMapping] No leagues found in database. Add leagues first before auto-mapping channels.");
            return result;
        }

        _logger.LogDebug("[AutoMapping] Found {Count} leagues in database", leagues.Count);

        var leaguesByName = leagues
            .GroupBy(l => NormalizeLeagueName(l.Name))
            .ToDictionary(g => g.Key, g => g.First());

        // Also index by common alternate names
        var leagueNameIndex = new LeagueNameIndex();
        foreach (var league in leagues)
        {
            // Add normalized name
            leagueNameIndex.Claim(NormalizeLeagueName(league.Name), league, ClaimStrength.Exact);

            // Add common abbreviations
            AddLeagueAbbreviations(leagueNameIndex, league);
        }

        var leagueAltNames = leagueNameIndex.Build(_logger);

        _logger.LogDebug("[AutoMapping] Indexed {Count} league name variations", leagueAltNames.Count);

        // EPG-driven candidates, computed league-side in one pass. The
        // per-channel EPG signal below only BOOSTS leagues that already
        // scored from the channel's name, which means providers with
        // opaque channel names can never map at all, even when the
        // guide is full of the league's events. This inverts the loop:
        // find every channel whose guide names the league's competition
        // or upcoming events, then seed those as candidates.
        var epgSeeds = await BuildEpgLeagueSeedsAsync(leagues);
        var broadcastSeeds = await BuildBroadcastLeagueSeedsAsync(leagues, channels);
        _logger.LogDebug("[AutoMapping] EPG evidence seeds cover {Count} channels", epgSeeds.Count);

        var networksDetectedCount = 0;
        var alreadyMappedCount = 0;

        foreach (var channel in channels)
        {
            try
            {
                // Check if channel has any network match
                var detectedNetworks = DetectNetworks(channel.Name, channel.Group);
                if (detectedNetworks.Count > 0)
                {
                    networksDetectedCount++;
                }

                var mappingsCreated = await AutoMapChannelAsync(channel, leagueAltNames, leagues, epgSeeds, broadcastSeeds);
                result.ChannelsProcessed++;
                result.MappingsCreated += mappingsCreated;

                if (mappingsCreated == 0 && channel.LeagueMappings?.Count > 0)
                {
                    alreadyMappedCount++;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[AutoMapping] Error mapping channel {ChannelId}: {ChannelName}",
                    channel.Id, channel.Name);
                result.Errors++;
            }
        }

        _logger.LogDebug("[AutoMapping] Detected networks in {NetworksDetected} channels, {AlreadyMapped} already had mappings",
            networksDetectedCount, alreadyMappedCount);

        await _db.SaveChangesAsync();

        _logger.LogInformation("[AutoMapping] Complete. Processed {Channels} channels, created {Mappings} mappings, {Errors} errors",
            result.ChannelsProcessed, result.MappingsCreated, result.Errors);

        return result;
    }

    // ============================================================================
    // Multi-signal mapping scorer (Phase 1)
    //
    // The auto-mapper used to operate on a single signal: do any of the
    // hardcoded NetworkPatterns keywords appear in the channel name? If
    // yes, map the channel to every league that network is supposed to
    // broadcast. Binary, brittle, and easy to fool — a channel named
    // "ESPN HD Comedy" would map to NFL/NBA/MLB just because "espn" hit.
    //
    // Phase 1 stacks multiple weighted signals and produces a 0-100
    // confidence score per (channel, league) pair:
    //
    //   - Network keyword match     up to 30 pts (legacy signal)
    //   - tvg-id contains league    up to 15 pts
    //   - Direct league name in
    //     the channel name          up to 35 pts (strongest)
    //   - Country match             up to 10 pts (tiebreaker)
    //   - EPG programming evidence  up to 25 pts (channel's recent EPG
    //                                            has programs matching
    //                                            the league/sport)
    //
    // Mappings below MIN_CONFIDENCE_FOR_MAPPING are dropped. Mappings
    // flagged IsManual (admin overrides) are NEVER touched by the
    // auto-mapper — they survive every re-run. Existing auto-mapped
    // rows get their Confidence + MappingSignals refreshed on each run
    // so the explain endpoint always shows the current reasoning.
    // ============================================================================

    /// <summary>One contributing signal in a mapping decision. Stored as
    /// JSON on ChannelLeagueMapping.MappingSignals so the explain
    /// endpoint can show admins why a mapping exists.</summary>
    private record MappingSignal(string Kind, int Score, string? Detail);

    private const int MIN_CONFIDENCE_FOR_MAPPING = 50;
    private const int W_NETWORK_KEYWORD = 30;
    private const int W_TVG_ID_MATCH = 15;
    private const int W_NAME_DIRECT_LEAGUE = 35;
    private const int W_COUNTRY_MATCH = 10;
    private const int W_EPG_PROGRAMMING = 25;
    // EPG-seeded league evidence: programs on the channel's guide naming the
    // league's competition or its upcoming events. Per-hit score with a cap
    // that clears MIN_CONFIDENCE_FOR_MAPPING on its own at 5+ hits, because
    // this is the one signal available for providers whose channel names
    // carry no meaning at all ("UK (MAX 013)", "US (Peacock 047)").
    private const int W_EPG_SEED_PER_HIT = 10;
    private const int W_EPG_SEED_CAP = 60;
    private const int W_BROADCAST_FIRST_EVENT = 50;
    private const int W_BROADCAST_EVENT_CAP = 65;

    private record BroadcastObservation(string EventKey, int LeagueId, string Name);
    private record BroadcastEvidence(int EventCount, string Names);

    private async Task<Dictionary<int, Dictionary<int, BroadcastEvidence>>> BuildBroadcastLeagueSeedsAsync(
        List<League> leagues, List<IptvChannel> channels)
    {
        var now = DateTime.UtcNow;
        var windowStart = now.AddDays(-7);
        var windowEnd = now.AddDays(14);
        var leagueIds = leagues.Select(league => league.Id).ToList();
        var events = await _db.Events.AsNoTracking()
            .Where(evt => evt.LeagueId != null && leagueIds.Contains(evt.LeagueId.Value) &&
                evt.EventDate >= windowStart && evt.EventDate <= windowEnd &&
                evt.Broadcast != null && evt.Broadcast != "")
            .Select(evt => new { evt.Id, evt.ExternalId, evt.LeagueId, evt.Broadcast })
            .ToListAsync();

        var byName = new Dictionary<string, List<BroadcastObservation>>(StringComparer.Ordinal);
        foreach (var evt in events)
        {
            var eventKey = string.IsNullOrEmpty(evt.ExternalId) ? $"local:{evt.Id}" : evt.ExternalId;
            foreach (var name in evt.Broadcast!.Split(new[] { '/', ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var key = NormalizeBroadcasterName(name);
                if (key.Length == 0) continue;
                if (!byName.TryGetValue(key, out var observations))
                    byName[key] = observations = new List<BroadcastObservation>();
                observations.Add(new BroadcastObservation(eventKey, evt.LeagueId!.Value, name.Trim()));
            }
        }

        var seeds = new Dictionary<int, Dictionary<int, BroadcastEvidence>>();
        foreach (var channel in channels)
        {
            var matches = new[] { channel.Name, channel.TvgName }
                .Select(NormalizeBroadcasterName)
                .Where(key => key.Length > 0)
                .Distinct()
                .Where(byName.ContainsKey)
                .SelectMany(key => byName[key])
                .GroupBy(observation => observation.LeagueId)
                .ToDictionary(group => group.Key, group => new BroadcastEvidence(
                    group.Select(observation => observation.EventKey).Distinct().Count(),
                    string.Join(" / ", group.Select(observation => observation.Name).Distinct(StringComparer.OrdinalIgnoreCase))));
            if (matches.Count > 0) seeds[channel.Id] = matches;
        }
        return seeds;
    }

    private static string NormalizeBroadcasterName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        value = value.Trim().ToLowerInvariant();
        value = Regex.Replace(value, @"^(?:\[(?:us|usa|uk|gb|ca|au|nz|ie|de|fr|es|it)\]|(?:us|usa|uk|gb|ca|au|nz|ie|de|fr|es|it)\s*[:|])\s*", "");
        // Remove presentation labels without merging numbered or premium channels.
        string previous;
        do
        {
            previous = value;
            value = Regex.Replace(value, @"(?:[\s|:_-]+|\[|\()(?:sd|hd|fhd|uhd|4k|720p|1080p|1080i|2160p|hevc|h264|h265|50fps|60fps)(?:\]|\))?\s*$", "").Trim();
        } while (value != previous);
        var key = Regex.Replace(value, @"[^\p{L}\p{Nd}+]+", "");
        return key.Length < 3 || key is "sports" or "sport" or "live" or "channel" or "network" or "ppv" or "unknown" or "tba" or "tbd"
            ? string.Empty : key;
    }

    /// <summary>
    /// Auto-map a single channel to leagues using stacked signals.
    /// Returns the number of NEW mappings created (existing auto-mapped
    /// rows are refreshed in place and don't count). Manual mappings
    /// are skipped — IsManual=true is an admin lock that survives.
    /// </summary>
    /// <summary>
    /// Build per-channel EPG evidence for every league: how many guide
    /// programs within ±7 days name the league (or its alternate names) or
    /// the competition its upcoming events belong to. EPG listings name the
    /// competition ("Tour de France"), not the sanctioning body ("UCI
    /// World Tour"), so event titles - with trailing stage/round/day
    /// numbering stripped - are the tokens that actually land.
    /// Returned as tvg-id → (league id → program hits).
    /// </summary>
    internal async Task<Dictionary<string, Dictionary<int, int>>> BuildEpgLeagueSeedsAsync(List<League> leagues)
    {
        var seeds = new Dictionary<string, Dictionary<int, int>>(StringComparer.OrdinalIgnoreCase);
        var windowStart = DateTime.UtcNow.AddDays(-7);
        var windowEnd = DateTime.UtcNow.AddDays(7);

        foreach (var league in leagues)
        {
            var tokens = new List<string>();
            void AddToken(string? raw)
            {
                var t = raw?.Trim().ToLowerInvariant();
                // Length floor keeps short names ("UCI") from substring-
                // matching inside unrelated words via LIKE.
                if (!string.IsNullOrEmpty(t) && t.Length >= 4 && !tokens.Contains(t))
                    tokens.Add(t);
            }

            AddToken(NormalizeLeagueName(league.Name));
            if (!string.IsNullOrEmpty(league.AlternateName))
            {
                foreach (var alt in league.AlternateName.Split(new[] { ',', '|', '/' }, StringSplitOptions.RemoveEmptyEntries))
                    AddToken(alt);
            }

            var eventTitles = await _db.Events
                .Where(e => e.LeagueId == league.Id && e.EventDate >= windowStart && e.EventDate <= windowEnd)
                .Select(e => e.Title)
                .Distinct()
                .Take(200)
                .ToListAsync();
            foreach (var title in eventTitles)
                AddToken(StripEventNumberingSuffix(title));

            if (tokens.Count == 0) continue;

            var hitsByChannel = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var token in tokens.Take(24))
            {
                var rows = await _db.EpgPrograms
                    .Where(p => p.StartTime >= windowStart && p.StartTime <= windowEnd)
                    .Where(p => p.Title.ToLower().Contains(token))
                    .GroupBy(p => p.ChannelId)
                    .Select(g => new { g.Key, Count = g.Count() })
                    .ToListAsync();
                foreach (var row in rows)
                    hitsByChannel[row.Key] = hitsByChannel.GetValueOrDefault(row.Key) + row.Count;
            }

            foreach (var (tvgId, hits) in hitsByChannel)
            {
                if (!seeds.TryGetValue(tvgId, out var perLeague))
                    seeds[tvgId] = perLeague = new Dictionary<int, int>();
                perLeague[league.Id] = Math.Max(perLeague.GetValueOrDefault(league.Id), hits);
            }
        }

        return seeds;
    }

    /// <summary>
    /// Strip the per-event numbering tail from an event title so what
    /// remains is the competition name EPG listings actually use:
    /// "Tour de France Stage 11" → "Tour de France".
    /// </summary>
    internal static string StripEventNumberingSuffix(string title)
    {
        var stripped = Regex.Replace(
            title ?? "",
            @"\s*[-–:]?\s*(stage|etape|étape|round|day|game|race|week|matchday|prologue)\s*\d+.*$",
            "",
            RegexOptions.IgnoreCase);
        return stripped.Trim(' ', '-', '–', ':');
    }

    private async Task<int> AutoMapChannelAsync(IptvChannel channel, Dictionary<string, League> leaguesByName,
        IReadOnlyCollection<League> allLeagues,
        Dictionary<string, Dictionary<int, int>>? epgSeeds = null,
        Dictionary<int, Dictionary<int, BroadcastEvidence>>? broadcastSeeds = null)
    {
        // Manual mappings stay put. Collect their league_ids so we
        // skip them entirely below — even if the auto-mapper would
        // independently arrive at the same conclusion, the admin's
        // version wins (and might have a Confidence we shouldn't
        // overwrite).
        var existingMappings = channel.LeagueMappings ?? new List<ChannelLeagueMapping>();
        // A row with no mapping signals and no auto-map timestamp can only
        // have come from the manual mapping endpoint - installs that saved
        // manual rows before the endpoint set IsManual would otherwise have
        // them deleted below as unjustifiable auto rows.
        // A preferred channel the user chose stays too. Without evidence the
        // sweep would drop the row, and the user's choice with it.
        var manualLeagueIds = existingMappings
            .Where(m => m.IsManual || m.PreferredSetByUser || m.Priority < 0 || (m.MappingSignals == null && m.LastAutoMapped == null))
            .Select(m => m.LeagueId)
            .ToHashSet();

        // Build per-league score buckets so each signal contributes
        // independently and the explain UI can show the breakdown.
        var scores = new Dictionary<int, (int Score, List<MappingSignal> Signals)>();
        void AddScore(int leagueId, int delta, string kind, string? detail = null)
        {
            if (!scores.TryGetValue(leagueId, out var cur))
                cur = (0, new List<MappingSignal>());
            cur.Score += delta;
            cur.Signals.Add(new MappingSignal(kind, delta, detail));
            scores[leagueId] = cur;
        }

        // The candidate set is every league, not the name index.
        // A name key claimed by two leagues at equal strength is dropped
        // from that index on purpose, because it cannot resolve to one
        // league. Deriving the candidates from it as well meant a league
        // whose every key was contested disappeared from the EPG, country
        // and direct-name signals too, so none of its channels could ever
        // be mapped by anything.
        var leaguesById = allLeagues.DistinctBy(l => l.Id).ToDictionary(l => l.Id);
        var leaguesList = leaguesById.Values.ToList();

        if (broadcastSeeds != null && broadcastSeeds.TryGetValue(channel.Id, out var broadcastLeagues))
        {
            foreach (var (leagueId, evidence) in broadcastLeagues)
            {
                AddScore(leagueId, Math.Min(W_BROADCAST_EVENT_CAP, W_BROADCAST_FIRST_EVENT + (evidence.EventCount - 1) * 5),
                    "event_broadcasts", $"{evidence.EventCount} recent or upcoming events list {evidence.Names}");
            }
        }

        // Signal 0 — EPG evidence seeds (league-side scan). Runs FIRST so
        // channels whose provider names carry no meaning ("UK (MAX 013)")
        // can still become candidates; every later signal stacks on top,
        // and the existing per-channel EPG boost still elaborates.
        if (epgSeeds != null && !string.IsNullOrWhiteSpace(channel.TvgId) &&
            epgSeeds.TryGetValue(channel.TvgId, out var seededLeagueHits))
        {
            foreach (var (seedLeagueId, hits) in seededLeagueHits)
            {
                if (!leaguesById.ContainsKey(seedLeagueId)) continue;
                AddScore(seedLeagueId, Math.Min(W_EPG_SEED_CAP, hits * W_EPG_SEED_PER_HIT), "epg_events",
                    $"{hits} guide programs name this league's competition or events");
            }
        }

        // Signal 1 — network keyword match (legacy path, kept for back-
        // compat). Detects which broadcasters a channel name implies
        // and credits every league that network broadcasts.
        var detectedNetworks = DetectNetworks(channel.Name, channel.Group);
        foreach (var network in detectedNetworks)
        {
            if (!NetworkLeagueMappings.TryGetValue(network, out var networkLeagueNames)) continue;
            foreach (var lname in networkLeagueNames)
            {
                if (!leaguesByName.TryGetValue(NormalizeLeagueName(lname), out var league)) continue;
                AddScore(league.Id, W_NETWORK_KEYWORD, "network_keyword", network);
            }
        }

        // Signal 2 — tvg-id contains a league hint. tvg-ids like
        // "NBATV.us" / "SkySportsPremierLeague.uk" carry strong league
        // intent. Same idea applies to the upstream IptvOrgId when set
        // by the iptv-org sync.
        var tvgIdSources = new[] { channel.TvgId, channel.TvgName, channel.IptvOrgId }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.ToLowerInvariant())
            .ToList();
        if (tvgIdSources.Count > 0)
        {
            foreach (var league in leaguesList)
            {
                var token = NormalizeLeagueName(league.Name);
                if (string.IsNullOrEmpty(token) || token.Length < 3) continue;
                if (tvgIdSources.Any(s => StartsAtWordBoundary(s, token)))
                {
                    AddScore(league.Id, W_TVG_ID_MATCH, "tvg_id", string.Join(", ", tvgIdSources.Where(s => StartsAtWordBoundary(s, token))));
                }
            }
        }

        // Signal 3 — direct league name in the channel name itself.
        // "NBA TV", "NFL Network", "PGA Tour Live" — these are
        // unambiguous and outweigh every other signal because they
        // bypass any guesswork about what the network broadcasts.
        var channelNameLower = (channel.Name ?? "").ToLowerInvariant();
        foreach (var league in leaguesList)
        {
            var token = NormalizeLeagueName(league.Name);
            if (string.IsNullOrEmpty(token) || token.Length < 3) continue;
            if (StartsAtWordBoundary(channelNameLower, token))
            {
                AddScore(league.Id, W_NAME_DIRECT_LEAGUE, "name_contains_league", $"\"{league.Name}\" in channel name");
            }
        }

        // Signal 4 — country tiebreaker. Only applies to leagues that
        // already scored on another signal: by itself, country alone
        // is far too broad to imply a specific league.
        if (!string.IsNullOrEmpty(channel.Country))
        {
            foreach (var leagueId in scores.Keys.ToList())
            {
                if (!leaguesById.TryGetValue(leagueId, out var league)) continue;
                if (!string.IsNullOrEmpty(league.Country) &&
                    string.Equals(channel.Country, league.Country, StringComparison.OrdinalIgnoreCase))
                {
                    AddScore(leagueId, W_COUNTRY_MATCH, "country", $"{channel.Country} ↔ {league.Country}");
                }
            }
        }

        // Signal 5 — EPG programming evidence. If we have EPG data for
        // this channel (matched via TvgId) and recent programs mention
        // the league or its sport, that's the strongest "this channel
        // ACTUALLY broadcasts this league" signal available. We compute
        // this lazily and only for channels that already have at least
        // one weaker signal — running an EPG query for every channel
        // would balloon the auto-map runtime.
        if (scores.Count > 0 && !string.IsNullOrWhiteSpace(channel.TvgId))
        {
            var sevenDaysAgo = DateTime.UtcNow.AddDays(-7);
            var sevenDaysAhead = DateTime.UtcNow.AddDays(7);
            var recentPrograms = await _db.EpgPrograms
                .Where(p => p.ChannelId == channel.TvgId)
                .Where(p => p.StartTime >= sevenDaysAgo && p.StartTime <= sevenDaysAhead)
                .Select(p => new { p.Title, p.Description, p.Category })
                .ToListAsync();

            if (recentPrograms.Count > 0)
            {
                foreach (var leagueId in scores.Keys.ToList())
                {
                    if (!leaguesById.TryGetValue(leagueId, out var league)) continue;
                    var leagueToken = NormalizeLeagueName(league.Name);
                    var sportToken = (league.Sport ?? "").ToLowerInvariant();
                    if (string.IsNullOrEmpty(leagueToken)) continue;

                    var matchingPrograms = recentPrograms.Count(p =>
                    {
                        var hay = ((p.Title ?? "") + " " + (p.Description ?? "") + " " + (p.Category ?? ""))
                            .ToLowerInvariant();
                        return (leagueToken.Length >= 3 && StartsAtWordBoundary(hay, leagueToken)) ||
                               (!string.IsNullOrEmpty(sportToken) && sportToken.Length >= 4 && StartsAtWordBoundary(hay, sportToken));
                    });
                    if (matchingPrograms > 0)
                    {
                        // Sliding score: 1 hit ≈ 5pts, capped at W_EPG_PROGRAMMING.
                        var score = Math.Min(W_EPG_PROGRAMMING, matchingPrograms * 5);
                        AddScore(leagueId, score, "epg_programming",
                            $"{matchingPrograms} / {recentPrograms.Count} EPG programs match league or sport");
                    }
                }
            }
        }

        // Promote / refresh / drop based on the final scores. Manual
        // mappings are untouched in any branch.
        var channelQuality = EffectiveQuality(channel);
        int newlyCreated = 0;
        var allLeagueIds = scores.Keys.Concat(existingMappings.Select(m => m.LeagueId)).Distinct().ToList();

        foreach (var leagueId in allLeagueIds)
        {
            if (manualLeagueIds.Contains(leagueId)) continue;

            var existing = existingMappings.FirstOrDefault(m => m.LeagueId == leagueId);
            scores.TryGetValue(leagueId, out var scored);
            var clampedScore = Math.Clamp(scored.Score, 0, 100);

            if (clampedScore < MIN_CONFIDENCE_FOR_MAPPING)
            {
                // Below threshold AND the row was auto-mapped — drop
                // it so a previously-wrong mapping doesn't linger
                // after the EPG / tvg-id evidence stops supporting it.
                if (existing != null && !existing.IsManual)
                {
                    _db.ChannelLeagueMappings.Remove(existing);
                    _logger.LogDebug("[AutoMapping] Dropped low-confidence auto mapping channel={Channel} league={LeagueId} score={Score}",
                        channel.Name, leagueId, clampedScore);
                }
                continue;
            }

            var signalsJson = JsonSerializer.Serialize(scored.Signals ?? new List<MappingSignal>());
            if (existing == null)
            {
                _db.ChannelLeagueMappings.Add(new ChannelLeagueMapping
                {
                    ChannelId = channel.Id,
                    LeagueId = leagueId,
                    IsPreferred = false,
                    Priority = channelQuality.Score,
                    Confidence = clampedScore,
                    MappingSignals = signalsJson,
                    LastAutoMapped = DateTime.UtcNow,
                    IsManual = false,
                });
                newlyCreated++;
                _logger.LogDebug("[AutoMapping] Mapped '{Channel}' -> league {LeagueId} conf={Conf} signals={Count}",
                    channel.Name, leagueId, clampedScore, scored.Signals?.Count ?? 0);
            }
            else if (!existing.IsManual)
            {
                // Refresh the auto-mapped row's score + signals so the
                // explain endpoint always reflects the current evidence.
                existing.Confidence = clampedScore;
                existing.MappingSignals = signalsJson;
                existing.LastAutoMapped = DateTime.UtcNow;
                // Don't downgrade Priority — admin may have re-ordered it.
                if (existing.Priority < channelQuality.Score)
                {
                    existing.Priority = channelQuality.Score;
                }
            }
        }

        return newlyCreated;
    }

    /// <summary>
    /// Detect which TV networks/broadcasters a channel belongs to based on name patterns.
    /// </summary>
    private List<string> DetectNetworks(string channelName, string? channelGroup)
    {
        var detected = new List<string>();
        var searchText = $"{channelName} {channelGroup}".ToLowerInvariant();

        foreach (var pattern in NetworkPatterns)
        {
            foreach (var keyword in pattern.Keywords)
            {
                // Word boundary, same as the name signals. "wnba tv"
                // contains "nba tv", and the network score this fed was
                // enough to map a channel to the league it merely contains.
                if (StartsAtWordBoundary(searchText, keyword))
                {
                    if (!detected.Contains(pattern.NetworkId))
                    {
                        detected.Add(pattern.NetworkId);
                    }
                    break; // One match per network is enough
                }
            }
        }

        return detected;
    }

    /// <summary>
    /// Detect the quality/resolution of a channel from its name.
    /// </summary>
    public ChannelQuality DetectChannelQuality(string channelName)
    {
        foreach (var (pattern, quality) in QualityPatterns)
        {
            if (pattern.IsMatch(channelName))
            {
                return quality;
            }
        }

        // Default to HD if no quality marker found (most IPTV channels are HD)
        return ChannelQuality.HD;
    }

    /// <summary>
    /// The quality one channel contributes to a ranking. A manual
    /// override or a finished recording's measurement replaces the
    /// name score; the label follows a manual override.
    /// </summary>
    private ChannelQuality EffectiveQuality(IptvChannel channel)
    {
        var fromName = DetectChannelQuality(channel.Name);
        return fromName with
        {
            Score = ChannelQualityRank.Score(channel, fromName.Score),
            Label = channel.QualityScoreIsManual && !string.IsNullOrEmpty(channel.DetectedQuality)
                ? channel.DetectedQuality
                : fromName.Label,
        };
    }

    // ============================================================================
    // Best Quality Channel Selection
    // ============================================================================

    /// <summary>
    /// Get the best quality channel for a league for DVR recording.
    /// Considers channel quality, status, and priority.
    /// </summary>
    public async Task<IptvChannel?> GetBestChannelForLeagueAsync(int leagueId, IReadOnlySet<int>? excluded = null)
    {
        var mappings = await _db.ChannelLeagueMappings
            .Where(m => m.LeagueId == leagueId && m.Priority >= 0)
            .Include(m => m.Channel)
            .ThenInclude(c => c!.Source)
            .ToListAsync();

        if (mappings.Count == 0)
            return null;

        // Score each channel and select the best
        // An excluded channel, such as a slot named for another match, is
        // passed over, so the next mapping gets its turn.
        var scoredChannels = mappings
            .Where(m => m.Channel != null && m.Channel.IsEnabled && m.Channel.Source?.IsActive == true)
            .Where(m => excluded?.Contains(m.ChannelId) != true)
            .Select(m => new
            {
                Mapping = m,
                Channel = m.Channel!,
                Quality = EffectiveQuality(m.Channel!),
                StatusScore = GetStatusScore(m.Channel!.Status)
            })
            .OrderByDescending(x => ChannelHealth.Rank(x.Channel.Status)) // Dead channels last
            .ThenByDescending(x => x.Mapping.IsPreferred) // Then preferred channels
            .ThenByDescending(x => x.Quality.Score) // Then by quality
            .ThenByDescending(x => x.StatusScore) // Then by online status
            .ThenByDescending(x => x.Mapping.Priority) // Then by mapping priority
            .ToList();

        var best = scoredChannels.FirstOrDefault();

        if (best != null)
        {
            _logger.LogDebug("[AutoMapping] Best channel for league {LeagueId}: {Channel} ({Quality}, Status: {Status})",
                leagueId, best.Channel.Name, best.Quality.Label, best.Channel.Status);
        }

        return best?.Channel;
    }

    /// <summary>
    /// Get all channels for a league ordered by quality (best first).
    /// </summary>
    public async Task<List<(IptvChannel Channel, ChannelQuality Quality)>> GetChannelsForLeagueByQualityAsync(int leagueId)
    {
        var mappings = await _db.ChannelLeagueMappings
            .Where(m => m.LeagueId == leagueId && m.Priority >= 0)
            .Include(m => m.Channel)
            .ThenInclude(c => c!.Source)
            .ToListAsync();

        return mappings
            .Where(m => m.Channel != null && m.Channel.IsEnabled && m.Channel.Source?.IsActive == true)
            .Select(m => (m.Channel!, EffectiveQuality(m.Channel!)))
            .OrderByDescending(x => ChannelHealth.Rank(x.Item1.Status))
            .ThenByDescending(x => x.Item2.Score)
            .ThenByDescending(x => GetStatusScore(x.Item1.Status))
            .ToList();
    }

    // The preferred pick counts guide programmes from two weeks back to two
    // weeks ahead. Past programmes count while the guide still keeps them.
    internal static readonly TimeSpan PreferredGuideWindow = TimeSpan.FromDays(14);

    // Team names come from events in a wider window. A league between rounds
    // then still has its teams.
    private static readonly TimeSpan PreferredTeamWindow = TimeSpan.FromDays(90);

    /// <summary>
    /// What one league's preferred pick did.
    /// </summary>
    public enum PreferredPickOutcome
    {
        /// <summary>The league has no usable channel.</summary>
        NoChannel,
        /// <summary>The user set the preferred channel by hand. The league stays as it is.</summary>
        KeptHandSet,
        /// <summary>The league has a preferred channel from the ranking.</summary>
        Picked
    }

    /// <summary>
    /// A mapped channel with the evidence that ranks it.
    /// </summary>
    internal sealed record PreferredCandidate(
        ChannelLeagueMapping Mapping, ChannelQuality Quality, int GuideMatches);

    /// <summary>
    /// Update the preferred channel for one league.
    /// </summary>
    public async Task<bool> UpdatePreferredChannelForLeagueAsync(int leagueId)
    {
        var mappings = await _db.ChannelLeagueMappings
            .Where(m => m.LeagueId == leagueId && m.Priority >= 0)
            .Include(m => m.Channel)
            .ThenInclude(c => c!.Source)
            .ToListAsync();
        var league = await _db.Leagues
            .Where(l => l.Id == leagueId)
            .Select(l => new { l.Name, l.AlternateName, l.Sport })
            .FirstOrDefaultAsync();
        var guide = await PreferredGuide.CreateAsync(_db, DateTime.UtcNow);

        var outcome = await PickPreferredChannelAsync(
            leagueId, league?.Name, league?.AlternateName, league?.Sport, mappings, guide);
        return outcome == PreferredPickOutcome.Picked;
    }

    /// <summary>
    /// Update preferred channels for all leagues that have channel mappings.
    /// A league whose preferred channel the user set by hand stays as it is.
    /// </summary>
    public async Task<int> UpdateAllPreferredChannelsAsync()
    {
        var mappings = await _db.ChannelLeagueMappings
            .Where(m => m.Priority >= 0)
            .Include(m => m.Channel)
            .ThenInclude(c => c!.Source)
            .ToListAsync();
        var leagueIds = mappings.Select(m => m.LeagueId).Distinct().ToList();
        var leagues = await _db.Leagues
            .Where(l => leagueIds.Contains(l.Id))
            .Select(l => new { l.Id, l.Name, l.AlternateName, l.Sport })
            .ToDictionaryAsync(l => l.Id);
        var guide = await PreferredGuide.CreateAsync(_db, DateTime.UtcNow);

        var updated = 0;
        var kept = 0;
        foreach (var group in mappings.GroupBy(m => m.LeagueId).OrderBy(g => g.Key))
        {
            leagues.TryGetValue(group.Key, out var league);
            var outcome = await PickPreferredChannelAsync(
                group.Key, league?.Name, league?.AlternateName, league?.Sport, group.ToList(), guide);
            if (outcome == PreferredPickOutcome.Picked) updated++;
            if (outcome == PreferredPickOutcome.KeptHandSet) kept++;
        }

        _logger.LogInformation(
            "[AutoMapping] Updated preferred channels for {Count} leagues. Kept {Kept} leagues with a preferred channel set by hand",
            updated, kept);
        return updated;
    }

    private async Task<PreferredPickOutcome> PickPreferredChannelAsync(
        int leagueId, string? leagueName, string? alternateName, string? sport,
        List<ChannelLeagueMapping> mappings, PreferredGuide guide)
    {
        if (mappings.Count == 0)
            return PreferredPickOutcome.NoChannel;

        // The user chose this preferred channel, so the league stays as it is.
        // A lock on the mapping alone does not count. The lock keeps the
        // mapping, not the preferred mark.
        var handSet = mappings.FirstOrDefault(m => m.IsPreferred && m.PreferredSetByUser);
        if (handSet != null)
        {
            _logger.LogInformation(
                "[AutoMapping] Skipped league {LeagueId} ({League}). Preferred channel {Channel} stays because the user chose it",
                leagueId, leagueName, handSet.Channel?.Name);
            return PreferredPickOutcome.KeptHandSet;
        }

        var usable = mappings
            .Where(m => m.Channel != null && m.Channel.IsEnabled && m.Channel.Source?.IsActive == true)
            .ToList();
        if (usable.Count == 0)
            return PreferredPickOutcome.NoChannel;

        var matcher = await GuideMatcherForLeagueAsync(leagueId, leagueName, alternateName, sport, guide.Now);
        await guide.LoadAsync(usable.Select(m => m.Channel!.TvgId));

        var candidates = usable
            .Select(m => new PreferredCandidate(
                m,
                EffectiveQuality(m.Channel!),
                guide.CountMatches(m.Channel!.TvgId, matcher)))
            .ToList();
        var ranked = RankPreferredCandidates(candidates);
        var best = ranked[0];

        foreach (var c in ranked)
        {
            _logger.LogDebug(
                "[AutoMapping] League {LeagueId} candidate {Channel}. Status {Status}, guide matches {GuideMatches}, confidence {Confidence}, quality {Quality}",
                leagueId, c.Mapping.Channel!.Name, c.Mapping.Channel.Status, c.GuideMatches, c.Mapping.Confidence, c.Quality.Label);
        }

        var previous = mappings.Where(m => m.IsPreferred && m.ChannelId != best.Mapping.ChannelId).ToList();
        var transaction = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync()
            : null;
        try
        {
            // Clear the old preferred row in its own save. The database
            // allows one preferred row per league and checks each update.
            if (previous.Count > 0)
            {
                foreach (var mapping in previous)
                {
                    mapping.IsPreferred = false;
                    mapping.PreferredSetByUser = false;
                }
                await _db.SaveChangesAsync();
            }

            foreach (var mapping in mappings)
            {
                mapping.IsPreferred = mapping.ChannelId == best.Mapping.ChannelId;
                // This pick is automatic, so the next run can replace it.
                mapping.PreferredSetByUser = false;
                mapping.Priority = mapping.Channel != null
                    ? EffectiveQuality(mapping.Channel).Score
                    : DetectChannelQuality(string.Empty).Score;
            }
            await _db.SaveChangesAsync();

            if (transaction != null)
                await transaction.CommitAsync();
        }
        finally
        {
            if (transaction != null)
                await transaction.DisposeAsync();
        }

        _logger.LogInformation(
            "[AutoMapping] Updated preferred channel for league {LeagueId} ({League}): {Channel}. Guide matches {GuideMatches}, confidence {Confidence}, quality {Quality}, status {Status}",
            leagueId, leagueName, best.Mapping.Channel!.Name, best.GuideMatches,
            best.Mapping.Confidence, best.Quality.Label, best.Mapping.Channel.Status);

        return PreferredPickOutcome.Picked;
    }

    /// <summary>
    /// Ranks the channels of one league, best first. A dead channel goes
    /// last. Then more guide matches win, then higher mapping confidence,
    /// then better quality. The lowest channel id breaks a full tie, so the
    /// pick does not change from run to run.
    /// </summary>
    internal static List<PreferredCandidate> RankPreferredCandidates(IEnumerable<PreferredCandidate> candidates) =>
        candidates
            .OrderByDescending(c => ChannelHealth.Rank(c.Mapping.Channel!.Status))
            .ThenByDescending(c => c.GuideMatches)
            .ThenByDescending(c => c.Mapping.Confidence)
            .ThenByDescending(c => c.Quality.Score)
            .ThenBy(c => c.Mapping.ChannelId)
            .ToList();

    /// <summary>
    /// Builds the rule that decides if a guide programme shows a league.
    /// A team league uses the names of its teams, the same as the event
    /// match does. Any other league uses its name.
    /// </summary>
    private async Task<PreferredLeagueMatcher> GuideMatcherForLeagueAsync(
        int leagueId, string? leagueName, string? alternateName, string? sport, DateTime now)
    {
        var from = now - PreferredTeamWindow;
        var to = now + PreferredTeamWindow;
        var teams = await _db.Events
            .Where(e => e.LeagueId == leagueId && e.EventDate >= from && e.EventDate <= to)
            .Where(e => e.HomeTeamName != null && e.HomeTeamName != "" && e.AwayTeamName != null && e.AwayTeamName != "")
            .Select(e => new { e.HomeTeamName, e.AwayTeamName })
            .Distinct()
            .OrderBy(e => e.HomeTeamName)
            .ThenBy(e => e.AwayTeamName)
            .Take(1000)
            .ToListAsync();

        var teamTerms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var team in teams)
        {
            if (EventChannelResolverService.TeamSearchTerm(team.HomeTeamName) is { } home) teamTerms.Add(home);
            if (EventChannelResolverService.TeamSearchTerm(team.AwayTeamName) is { } away) teamTerms.Add(away);
        }

        var (words, forms) = string.IsNullOrWhiteSpace(leagueName)
            ? (new List<string>(), new List<string>())
            : EventChannelResolverService.LeagueNameTerms(leagueName, alternateName);

        return new PreferredLeagueMatcher(
            teamTerms.Select(GuideTerm.Of).ToList(),
            words.Select(GuideTerm.Of).ToList(),
            forms.Select(GuideTerm.Of).ToList(),
            EventChannelResolverService.SportTerms(sport).Select(GuideTerm.Of).ToList());
    }

    /// <summary>
    /// A search term in the form the guide text uses. A one-word term is
    /// found in the word set. A longer term is found in the text.
    /// </summary>
    internal sealed record GuideTerm(string Text, string Padded, bool IsPhrase)
    {
        public static GuideTerm Of(string term)
        {
            var padded = EventChannelResolverService.PaddedTerm(term);
            var text = padded.Trim(' ');
            return new GuideTerm(text, padded, text.Contains(' '));
        }
    }

    /// <summary>
    /// The text of one guide programme, made once and searched many times.
    /// The title is kept apart, because a sport word counts only there.
    /// </summary>
    internal sealed class GuideText
    {
        private readonly string _padded;
        private readonly HashSet<string> _words;
        private readonly string _titlePadded;
        private readonly HashSet<string> _titleWords;

        public GuideText(string title, string? category)
        {
            _titlePadded = EventChannelResolverService.SearchText(title);
            _titleWords = Words(_titlePadded);
            _padded = string.IsNullOrWhiteSpace(category)
                ? _titlePadded
                : EventChannelResolverService.SearchText($"{title} {category}");
            _words = ReferenceEquals(_padded, _titlePadded) ? _titleWords : Words(_padded);
        }

        private static HashSet<string> Words(string padded) =>
            padded.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

        public bool Has(GuideTerm term) => term.IsPhrase
            ? _padded.Contains(term.Padded, StringComparison.Ordinal)
            : _words.Contains(term.Text);

        public bool TitleHas(GuideTerm term) => term.IsPhrase
            ? _titlePadded.Contains(term.Padded, StringComparison.Ordinal)
            : _titleWords.Contains(term.Text);
    }

    /// <summary>
    /// Decides if a guide programme shows a league.
    /// </summary>
    internal sealed class PreferredLeagueMatcher
    {
        private readonly List<GuideTerm> _teams;
        private readonly List<GuideTerm> _words;
        private readonly List<GuideTerm> _forms;
        private readonly List<GuideTerm> _sport;

        public PreferredLeagueMatcher(List<GuideTerm> teams, List<GuideTerm> words, List<GuideTerm> forms, List<GuideTerm> sport)
        {
            _teams = teams;
            _words = words;
            _forms = forms;
            _sport = sport;
        }

        public bool IsEmpty => _teams.Count == 0 && _words.Count == 0 && _forms.Count == 0;

        /// <summary>
        /// A team league needs two of its teams, or one team plus the league
        /// name or the full sport name in the title. One team name alone is weak,
        /// because "Canterbury" and "Chiefs" each name teams in several sports.
        /// Any other league needs its name.
        /// </summary>
        public bool Matches(GuideText text)
        {
            if (_teams.Count == 0) return NamesLeague(text);

            var teams = 0;
            foreach (var team in _teams)
            {
                if (!text.Has(team)) continue;
                if (++teams >= 2) return true;
            }
            if (teams == 0) return false;
            return NamesLeague(text) || (_sport.Count > 0 && _sport.All(text.TitleHas));
        }

        /// <summary>
        /// A full series name or short form names the league on its own.
        /// Otherwise every useful word of the league name must be there.
        /// One word of a longer name, such as "british", names other things too.
        /// </summary>
        private bool NamesLeague(GuideText text) =>
            _forms.Any(text.Has) || (_words.Count > 0 && _words.All(text.Has));
    }

    /// <summary>
    /// Guide programmes for the preferred pick, loaded once per tvg-id and
    /// shared by every league in a run.
    /// </summary>
    internal sealed class PreferredGuide
    {
        private readonly SportarrDbContext _db;
        private readonly Dictionary<int, int> _sourcePriorities;
        private readonly Dictionary<string, List<GuideText>> _textByTvgId = new(StringComparer.Ordinal);

        public DateTime Now { get; }

        private PreferredGuide(SportarrDbContext db, Dictionary<int, int> sourcePriorities, DateTime now)
        {
            _db = db;
            _sourcePriorities = sourcePriorities;
            Now = now;
        }

        public static async Task<PreferredGuide> CreateAsync(SportarrDbContext db, DateTime now)
        {
            var priorities = await db.EpgSources.ToDictionaryAsync(s => s.Id, s => s.Priority);
            return new PreferredGuide(db, priorities, now);
        }

        /// <summary>
        /// Loads the programmes of the tvg-ids that are not loaded yet, in one query.
        /// </summary>
        public async Task LoadAsync(IEnumerable<string?> tvgIds)
        {
            var missing = tvgIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .Distinct(StringComparer.Ordinal)
                .Where(id => !_textByTvgId.ContainsKey(id))
                .ToList();
            if (missing.Count == 0) return;

            var from = Now - PreferredGuideWindow;
            var to = Now + PreferredGuideWindow;
            // The title and category name the league or the teams. A
            // description also names them in previews and news, so it is
            // left out.
            var rows = await _db.EpgPrograms
                .AsNoTracking()
                .Where(p => missing.Contains(p.ChannelId) && p.StartTime >= from && p.StartTime <= to)
                .Select(p => new { p.ChannelId, p.EpgSourceId, p.Title, p.Category })
                .ToListAsync();

            foreach (var id in missing)
                _textByTvgId[id] = new List<GuideText>();

            // Several guide sources can carry the same channel. Only the
            // preferred source counts, so one programme counts once. The
            // event match uses the same rule.
            foreach (var group in rows.GroupBy(r => r.ChannelId, StringComparer.Ordinal))
            {
                var source = group
                    .Select(r => r.EpgSourceId)
                    .Distinct()
                    .OrderBy(id => _sourcePriorities.GetValueOrDefault(id, int.MaxValue))
                    .ThenBy(id => id)
                    .First();
                if (!_textByTvgId.TryGetValue(group.Key, out var texts)) continue;
                texts.AddRange(group
                    .Where(r => r.EpgSourceId == source)
                    .Select(r => new GuideText(r.Title, r.Category)));
            }
        }

        /// <summary>
        /// How many programmes on the tvg-id show the league.
        /// </summary>
        public int CountMatches(string? tvgId, PreferredLeagueMatcher matcher)
        {
            if (matcher.IsEmpty || string.IsNullOrWhiteSpace(tvgId)) return 0;
            if (!_textByTvgId.TryGetValue(tvgId, out var texts)) return 0;
            var count = 0;
            foreach (var text in texts)
            {
                if (matcher.Matches(text)) count++;
            }
            return count;
        }
    }

    // ============================================================================
    // Helper Methods
    // ============================================================================

    private static int GetStatusScore(IptvChannelStatus status)
    {
        return status switch
        {
            IptvChannelStatus.Online => 100,
            IptvChannelStatus.Unknown => 50,
            IptvChannelStatus.Offline => 10,
            IptvChannelStatus.Error => 0,
            _ => 50
        };
    }

    private static string NormalizeLeagueName(string name)
    {
        if (string.IsNullOrEmpty(name))
            return string.Empty;

        return name
            .ToLowerInvariant()
            .Replace("the ", "")
            .Replace(".", "")
            .Replace("-", " ")
            .Replace("_", " ")
            .Trim();
    }

    /// <summary>
    /// How firmly a league claims a lookup key. An exact name or abbreviation
    /// match is a strong claim and beats a claim made by mere containment, so
    /// "NBA" keeps the "nba" key even though "NBA G League" also contains it.
    /// Two claims of equal strength from different leagues make the key
    /// ambiguous, and an ambiguous key is dropped rather than handed to
    /// whichever league happened to be indexed last.
    /// </summary>
    private enum ClaimStrength
    {
        Contains = 0,
        Exact = 1,
    }

    /// <summary>
    /// Builds the league lookup, keeping the strongest claim on each key and
    /// discarding keys that two different leagues claim equally. Plain
    /// assignment let the last league indexed take a shared key, so one real
    /// league vanished from the lookup while its name evidence was credited to
    /// another, and a channel could be mapped to a competition it never
    /// carries.
    /// </summary>
    private sealed class LeagueNameIndex
    {
        private readonly Dictionary<string, (League League, ClaimStrength Strength)> _claims = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _ambiguous = new(StringComparer.OrdinalIgnoreCase);

        public void Claim(string key, League league, ClaimStrength strength)
        {
            if (string.IsNullOrWhiteSpace(key)) return;

            if (!_claims.TryGetValue(key, out var held))
            {
                _claims[key] = (league, strength);
                return;
            }

            if (held.League.Id == league.Id)
            {
                if (strength > held.Strength) _claims[key] = (league, strength);
                return;
            }

            if (strength > held.Strength)
            {
                _claims[key] = (league, strength);
                _ambiguous.Remove(key);
                return;
            }

            if (strength == held.Strength)
            {
                _ambiguous.Add(key);
            }
        }

        public Dictionary<string, League> Build(ILogger logger)
        {
            foreach (var key in _ambiguous)
            {
                _claims.Remove(key);
            }

            if (_ambiguous.Count > 0)
            {
                logger.LogDebug("[AutoMapping] {Count} league name key(s) claimed by more than one league and left unmapped: {Keys}",
                    _ambiguous.Count, string.Join(", ", _ambiguous.Take(10)));
            }

            return _claims.ToDictionary(kv => kv.Key, kv => kv.Value.League, StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void AddLeagueAbbreviations(LeagueNameIndex index, League league)
    {
        var name = league.Name.ToUpperInvariant();

        // Common abbreviation mappings
        var abbreviations = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["NFL"] = new[] { "national football league" },
            ["NBA"] = new[] { "national basketball association" },
            ["MLB"] = new[] { "major league baseball" },
            ["NHL"] = new[] { "national hockey league" },
            ["MLS"] = new[] { "major league soccer" },
            ["UFC"] = new[] { "ultimate fighting championship" },
            ["WWE"] = new[] { "world wrestling entertainment" },
            ["AEW"] = new[] { "all elite wrestling" },
            ["F1"] = new[] { "formula 1", "formula one" },
            ["EPL"] = new[] { "english premier league", "premier league" },
            ["UCL"] = new[] { "uefa champions league", "champions league" },
            ["UEL"] = new[] { "uefa europa league", "europa league" },
            ["PGA"] = new[] { "pga tour" },
            ["ATP"] = new[] { "atp tour" },
            ["WTA"] = new[] { "wta tour" },
            ["IPL"] = new[] { "indian premier league" },
            ["PSL"] = new[] { "pakistan super league" },
            ["BBL"] = new[] { "big bash league" },
            ["NRL"] = new[] { "national rugby league" },
            ["AFL"] = new[] { "australian football league" },
            ["CFL"] = new[] { "canadian football league" },
        };

        foreach (var (abbrev, fullNames) in abbreviations)
        {
            // Whole word, not substring. "WNBA" and "NBA G League" both
            // contained "NBA", so both claimed the NBA key and a channel named
            // for one competition was mapped to another.
            var namesTheAbbreviation = ContainsWholeWord(name, abbrev);
            var isExactlyThisLeague =
                league.Name.Equals(abbrev, StringComparison.OrdinalIgnoreCase) ||
                fullNames.Any(fn => league.Name.Equals(fn, StringComparison.OrdinalIgnoreCase));

            if (!namesTheAbbreviation && !isExactlyThisLeague)
            {
                continue;
            }

            var strength = isExactlyThisLeague ? ClaimStrength.Exact : ClaimStrength.Contains;

            index.Claim(abbrev.ToLowerInvariant(), league, strength);
            foreach (var fn in fullNames)
            {
                index.Claim(fn, league, strength);
            }
        }

        // Add the exact name
        index.Claim(league.Name.ToLowerInvariant(), league, ClaimStrength.Exact);
    }

    /// <summary>
    /// True when the haystack contains the term as a whole word.
    /// </summary>
    private static bool ContainsWholeWord(string haystack, string term)
    {
        return Regex.IsMatch(haystack, $@"\b{Regex.Escape(term)}\b", RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// True when the haystack contains the term starting on a word boundary.
    /// </summary>
    /// <remarks>
    /// Plain containment let a channel score for a league whose name it merely
    /// contains, so "WNBA TV" was mapped to the NBA. The end of the term is
    /// deliberately left open, because a tvg-id runs its words together and
    /// "nbatv.us" is a real NBA channel.
    /// </remarks>
    private static bool StartsAtWordBoundary(string haystack, string term)
    {
        if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(term)) return false;
        return Regex.IsMatch(haystack, $@"\b{Regex.Escape(term)}", RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// Get detected networks for a channel (for display purposes).
    /// </summary>
    public List<string> GetDetectedNetworksForChannel(string channelName, string? channelGroup)
    {
        return DetectNetworks(channelName, channelGroup);
    }

    /// <summary>
    /// Get leagues that a network typically broadcasts.
    /// </summary>
    public List<string> GetLeaguesForNetwork(string networkId)
    {
        return NetworkLeagueMappings.TryGetValue(networkId, out var leagues) ? leagues : new List<string>();
    }
}

/// <summary>
/// Pattern for matching network names in channel names
/// </summary>
public record NetworkPattern(string NetworkId, string[] Keywords);

/// <summary>
/// Result of auto-mapping operation
/// </summary>
public class AutoMappingResult
{
    public int ChannelsProcessed { get; set; }
    public int MappingsCreated { get; set; }
    public int Errors { get; set; }
}

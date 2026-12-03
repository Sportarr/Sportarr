using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Services.Interfaces;

/// <summary>
/// Interface for indexer search operations.
/// Provides unified search across all configured indexers.
/// </summary>
public interface IIndexerSearchService
{
    /// <summary>
    /// Search all enabled indexers for releases
    /// </summary>
    /// <param name="query">Search query</param>
    /// <param name="maxResultsPerIndexer">Maximum results per indexer</param>
    /// <param name="qualityProfileId">Quality profile for filtering</param>
    /// <param name="requestedPart">For multi-part episodes, the specific part</param>
    /// <param name="sport">Sport type for part validation</param>
    /// <param name="enableMultiPartEpisodes">Whether multi-part episodes are enabled</param>
    /// <param name="eventTitle">Optional event title for event-type-specific handling</param>
    /// <param name="sportarrId">Canonical "ev-"/"lg-" id of the searched event or league, sent to indexers whose caps advertise the sportarrid param (docs/RELEASE_NAMING.md)</param>
    Task<List<ReleaseSearchResult>> SearchAllIndexersAsync(
        string query,
        int maxResultsPerIndexer = 10000,
        int? qualityProfileId = null,
        string? requestedPart = null,
        string? sport = null,
        bool enableMultiPartEpisodes = true,
        string? eventTitle = null,
        List<int>? leagueTags = null,
        List<SkippedIndexer>? skippedIndexers = null,
        bool allowHighlights = false,
        string? sportarrId = null,
        bool useCategoryFilter = true,
        bool interactiveSearch = true,
        string? leagueName = null);

    Task<SearchOperationOutcome> SearchAllIndexersDetailedAsync(
        string query,
        int maxResultsPerIndexer = 10000,
        int? qualityProfileId = null,
        string? requestedPart = null,
        string? sport = null,
        bool enableMultiPartEpisodes = true,
        string? eventTitle = null,
        List<int>? leagueTags = null,
        List<SkippedIndexer>? skippedIndexers = null,
        bool allowHighlights = false,
        string? sportarrId = null,
        bool useCategoryFilter = true,
        bool interactiveSearch = true,
        bool forceRefresh = false,
        bool cacheSuccessfulSources = false,
        string? leagueName = null,
        string? monitoredParts = null);

    /// <summary>
    /// Search a single indexer
    /// </summary>
    Task<List<ReleaseSearchResult>> SearchIndexerAsync(Indexer indexer, string query, int maxResults = 10000, string? sportarrId = null, bool useCategoryFilter = true);

    Task<IndexerSearchOutcome> SearchIndexerDetailedAsync(Indexer indexer, string query, int maxResults = 10000, string? sportarrId = null, bool useCategoryFilter = true);

    /// <summary>
    /// Select the best release from search results
    /// </summary>
    ReleaseSearchResult? SelectBestRelease(List<ReleaseSearchResult> results, QualityProfile qualityProfile);

    /// <summary>
    /// Test connection to an indexer
    /// </summary>
    Task<bool> TestIndexerAsync(Indexer indexer);

    /// <summary>
    /// Fetch RSS feeds from all RSS-enabled indexers
    /// </summary>
    Task<List<ReleaseSearchResult>> FetchAllRssFeedsAsync(int maxReleasesPerIndexer = 500);
}

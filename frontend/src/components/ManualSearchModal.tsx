import { Fragment, useState, useEffect, useMemo, useRef } from 'react';
import { toast } from 'sonner';
import { Dialog, Transition } from '@headlessui/react';
import { PortalTooltip } from './PortalTooltip';
import {
  XMarkIcon,
  MagnifyingGlassIcon,
  ArrowDownTrayIcon,
  ExclamationTriangleIcon,
  NoSymbolIcon,
  ArrowPathRoundedSquareIcon,
  ArrowPathIcon,
  ChevronUpIcon,
  ChevronDownIcon,
  FunnelIcon,
  TrashIcon,
  InformationCircleIcon,
  CloudArrowDownIcon,
  CheckCircleIcon,
  ArchiveBoxIcon,
} from '@heroicons/react/24/outline';
import LastSearchLine from './LastSearchLine';
import { useEventSearchHistory } from '../api/searchHistory';
import { apiPost, apiGet, apiDelete } from '../utils/api';
import { FULL_EVENT_PART } from '../utils/leagueSportRules';
import { videoCodecKey } from '../utils/videoCodec';
import { safeExternalUrl } from '../utils/request';

interface ExistingPartFile {
  partName?: string;
  quality?: string;
  qualityScore?: number;
  customFormatScore?: number;
  codec?: string;
  source?: string;
  originalTitle?: string;
}

interface ManualSearchModalProps {
  isOpen: boolean;
  onClose: () => void;
  eventId: number;
  eventTitle: string;
  part?: string;
  existingFiles?: ExistingPartFile[];
  // Search the whole event. An unlabelled pick is filed as the whole event.
  wholeEvent?: boolean;
}

interface MatchedFormat {
  name: string;
  score: number;
}

interface ReleaseSearchResult {
  title: string;
  guid: string;
  downloadUrl: string;
  infoUrl?: string | null;
  indexer: string;
  indexerFlags?: string[];
  size: number;
  publishDate: string;
  seeders: number | null;
  leechers: number | null;
  quality: string | null;
  codec?: string | null;
  source?: string | null;
  language?: string | null;
  score: number;
  approved: boolean;
  rejections: string[];
  matchedFormats: MatchedFormat[];
  qualityScore: number;
  customFormatScore: number;
  isBlocklisted?: boolean;
  blocklistReason?: string;
  protocol?: 'torrent' | 'usenet';
  isPack?: boolean;
}

interface QueueItem {
  id: number;
  eventId: number;
  title: string;
  status: string;
}

type SkipCategory =
  | 'TemporarilyDisabled'
  | 'RateLimited'
  | 'QueryLimit'
  | 'Disabled'
  | 'NoDownloadClient'
  | 'TagMismatch'
  | 'Other';

interface SkippedIndexer {
  indexerId: number;
  name: string;
  reason: string;
  category: SkipCategory;
}

interface HistoryItem {
  id: number;
  type: 'import' | 'grabbed' | 'completed' | 'failed' | 'warning' | 'blocklist' | 'deleted';
  sourcePath: string;
  destinationPath?: string;
  quality?: string;
  size?: number;
  decision: string;
  warnings: string[];
  errors: string[];
  date: string;
  indexer?: string;
  torrentHash?: string;
  part?: string;
}

type SortDirection = 'asc' | 'desc';
type SortField = 'score' | 'quality' | 'source' | 'age' | 'title' | 'indexer' | 'size' | 'peers' | 'language' | 'warnings';
type TabType = 'search' | 'history';

export default function ManualSearchModal({
  isOpen,
  onClose,
  eventId,
  eventTitle,
  part,
  existingFiles,
  wholeEvent = false,
}: ManualSearchModalProps) {
  const [activeTab, setActiveTab] = useState<TabType>('search');
  const [isSearching, setIsSearching] = useState(false);
  const [isSearchingPack, setIsSearchingPack] = useState(false);
  const [searchResults, setSearchResults] = useState<ReleaseSearchResult[]>([]);
  const [searchError, setSearchError] = useState<string | null>(null);
  const [skippedIndexers, setSkippedIndexers] = useState<SkippedIndexer[]>([]);
  const [hasSearched, setHasSearched] = useState(false);
  const [isResettingBackoffs, setIsResettingBackoffs] = useState(false);
  const [downloadingIndex, setDownloadingIndex] = useState<number | null>(null);
  const [blocklistConfirm, setBlocklistConfirm] = useState<{ index: number; result: ReleaseSearchResult } | null>(null);
  const [sortField, setSortField] = useState<SortField>('score');
  const [sortDirection, setSortDirection] = useState<SortDirection>('desc');
  const [hasExistingFile, setHasExistingFile] = useState(false);
  const [queueItems, setQueueItems] = useState<QueueItem[]>([]);
  const [showFilters, setShowFilters] = useState(false);
  const [hideRejected, setHideRejected] = useState(true); // Default: hide rejected results
  // The newest search for the part this window is for. Without a part,
  // the newest search of the event.
  const { data: eventSearches } = useEventSearchHistory(eventId, isOpen);
  const lastSearch = eventSearches?.find((record) => !part || (record.part ?? '') === part);
  const filterDropdownRef = useRef<HTMLDivElement>(null);

  // Custom search state
  const [customQuery, setCustomQuery] = useState<string>('');
  const [showCustomSearch, setShowCustomSearch] = useState(false);

  // History state
  const [history, setHistory] = useState<HistoryItem[]>([]);
  const [isLoadingHistory, setIsLoadingHistory] = useState(false);
  const [markFailedConfirm, setMarkFailedConfirm] = useState<HistoryItem | null>(null);

  // Clear search results and auto-start search when the modal opens
  // Every open targets one event and one part. Indexer searches take tens of
  // seconds, so a response can arrive after the user has closed the modal and
  // reopened it on another event. Each open takes the next number and a
  // response only writes state while its number is still current, otherwise
  // one event's releases appear under another and a grab there attaches the
  // wrong release to the current event.
  const requestGeneration = useRef(0);

  useEffect(() => {
    if (isOpen) {
      requestGeneration.current += 1;
      setSearchResults([]);
      setSearchError(null);
      setSkippedIndexers([]);
      setHasSearched(false);
      // A pack search still in flight from the previous open never clears
      // its flag once the generation moves on, and the stuck flag disabled
      // every search button until a reload.
      setIsSearchingPack(false);
      setDownloadingIndex(null);
      setBlocklistConfirm(null);
      setActiveTab('search');
      setShowFilters(false);
      checkExistingFileAndQueue();
      loadHistory();
      // Auto-start search when the modal opens
      handleSearchOnOpen();
    }
  }, [isOpen, eventId, part]);

  // Close filter dropdown when clicking outside
  useEffect(() => {
    const handleClickOutside = (event: MouseEvent) => {
      if (filterDropdownRef.current && !filterDropdownRef.current.contains(event.target as Node)) {
        setShowFilters(false);
      }
    };

    if (showFilters) {
      document.addEventListener('mousedown', handleClickOutside);
    }

    return () => {
      document.removeEventListener('mousedown', handleClickOutside);
    };
  }, [showFilters]);

  // Parse the manual-search endpoint response. The endpoint returns
  // { results, skipped } but we defensively handle a plain array in case an
  // older cached response shape reaches the client.
  const parseSearchResponse = (data: unknown): { results: ReleaseSearchResult[]; skipped: SkippedIndexer[] } => {
    if (Array.isArray(data)) {
      return { results: data as ReleaseSearchResult[], skipped: [] };
    }
    const obj = (data || {}) as { results?: ReleaseSearchResult[]; skipped?: SkippedIndexer[] };
    return {
      results: obj.results || [],
      skipped: obj.skipped || [],
    };
  };

  // Separate function for auto-search to avoid dependency issues
  const handleSearchOnOpen = async () => {
    const generation = requestGeneration.current;

    setIsSearching(true);
    setSearchError(null);

    try {
      const endpoint = `/api/event/${eventId}/search`;
      const response = await apiPost(endpoint, { part });
      const data = await response.json();
      if (generation !== requestGeneration.current) return;
      const { results, skipped } = parseSearchResponse(data);
      setSearchResults(results);
      setSkippedIndexers(skipped);
    } catch (error) {
      console.error('Search failed:', error);
      if (generation !== requestGeneration.current) return;
      setSearchError('Failed to search indexers. Please try again.');
    } finally {
      if (generation === requestGeneration.current) {
        setHasSearched(true);
        setIsSearching(false);
      }
    }
  };

  // Reset all indexer backoffs via the existing /api/indexer/clearratelimits
  // endpoint, then immediately re-run the search.
  const handleResetBackoffs = async () => {
    setIsResettingBackoffs(true);
    try {
      const res = await apiPost('/api/indexer/clearratelimits', {});
      const data = await res.json();
      const cleared = data?.cleared ?? 0;
      toast.success(`Reset backoffs for ${cleared} indexer${cleared === 1 ? '' : 's'}`);
      await handleSearchOnOpen();
    } catch (e) {
      console.error('Failed to reset indexer backoffs:', e);
      toast.error('Failed to reset indexer backoffs');
    } finally {
      setIsResettingBackoffs(false);
    }
  };

  // Check if there's an existing file or queue item for this event/part
  const checkExistingFileAndQueue = async () => {
    try {
      const hasFiles = existingFiles && existingFiles.length > 0;
      const hasCurrentPartFile = part
        ? existingFiles?.some(f => f.partName === part)
        : hasFiles;
      setHasExistingFile(!!hasCurrentPartFile);

      const generation = requestGeneration.current;
      const queueResponse = await apiGet('/api/queue');
      if (queueResponse.ok) {
        const queue = await queueResponse.json();
        if (generation !== requestGeneration.current) return;
        const relevantItems = queue.filter((item: QueueItem) => item.eventId === eventId);
        setQueueItems(relevantItems);
      }
    } catch (error) {
      console.error('Failed to check existing files/queue:', error);
    }
  };

  // Load history for this event (filtered by part if specified)
  const loadHistory = async () => {
    const generation = requestGeneration.current;
    setIsLoadingHistory(true);
    try {
      // Include part parameter if searching for a specific part of a multi-part event
      const url = part
        ? `/api/event/${eventId}/history?part=${encodeURIComponent(part)}`
        : `/api/event/${eventId}/history`;
      const response = await apiGet(url);
      if (response.ok) {
        const data = await response.json();
        if (generation !== requestGeneration.current) return;
        setHistory(data);
      }
    } catch (error) {
      console.error('Failed to load history:', error);
    } finally {
      if (generation === requestGeneration.current) {
        setIsLoadingHistory(false);
      }
    }
  };

  const formatFileSize = (bytes?: number) => {
    if (!bytes) return 'N/A';
    const gb = bytes / (1024 * 1024 * 1024);
    if (gb >= 1) return `${gb.toFixed(2)} GiB`;
    const mb = bytes / (1024 * 1024);
    return `${mb.toFixed(1)} MiB`;
  };

  const formatAge = (publishDate: string) => {
    const now = new Date();
    const published = new Date(publishDate);
    const diffMs = now.getTime() - published.getTime();
    const diffDays = Math.floor(diffMs / (1000 * 60 * 60 * 24));

    if (diffDays === 0) return 'Today';
    if (diffDays === 1) return '1 day';
    return `${diffDays} days`;
  };

  const formatDateTime = (dateString: string) => {
    const date = new Date(dateString);
    return date.toLocaleDateString('en-US', {
      month: 'short',
      day: 'numeric',
      year: 'numeric',
      hour: 'numeric',
      minute: '2-digit',
      hour12: true
    });
  };

  const handleSearch = async (forceRefresh: boolean = false, useCustomQuery: boolean = false) => {
    const generation = requestGeneration.current;
    setIsSearching(true);
    setSearchError(null);
    setSearchResults([]);
    setSkippedIndexers([]);

    try {
      const endpoint = `/api/event/${eventId}/search`;
      const payload: { part?: string; forceRefresh?: boolean; customQuery?: string } = { part, forceRefresh };

      // If custom query is enabled and provided, include it in the request
      if (useCustomQuery && customQuery.trim()) {
        payload.customQuery = customQuery.trim();
      }

      const response = await apiPost(endpoint, payload);
      const data = await response.json();
      if (generation !== requestGeneration.current) return;
      const { results, skipped } = parseSearchResponse(data);
      setSearchResults(results);
      setSkippedIndexers(skipped);
    } catch (error) {
      console.error('Search failed:', error);
      if (generation !== requestGeneration.current) return;
      setSearchError('Failed to search indexers. Please try again.');
    } finally {
      if (generation === requestGeneration.current) {
        setHasSearched(true);
        setIsSearching(false);
      }
    }
  };

  // Search for week packs (e.g., NFL-2025-Week15) that contain this event
  const handleSearchPack = async () => {
    const generation = requestGeneration.current;
    setIsSearchingPack(true);
    setSearchError(null);
    setSearchResults([]);
    setSkippedIndexers([]);

    try {
      const endpoint = `/api/event/${eventId}/search-pack`;
      const response = await apiPost(endpoint, {});

      if (!response.ok) {
        const errorData = await response.json();
        throw new Error(errorData.message || 'Pack search failed');
      }

      const data = await response.json();
      if (generation !== requestGeneration.current) return;
      const { results, skipped } = parseSearchResponse(data);
      setSearchResults(results);
      setSkippedIndexers(skipped);

      if (results.length === 0 && skipped.length === 0) {
        setSearchError('No week packs found. This event may not be part of a weekly schedule (e.g., NFL/NBA/NHL week).');
      }
    } catch (error) {
      console.error('Pack search failed:', error);
      if (generation !== requestGeneration.current) return;
      const errorMessage = error instanceof Error ? error.message : 'Failed to search for week packs. Please try again.';
      setSearchError(errorMessage);
    } finally {
      if (generation === requestGeneration.current) {
        setHasSearched(true);
        setIsSearchingPack(false);
      }
    }
  };

  const handleDownloadClick = (release: ReleaseSearchResult, index: number, isOverride: boolean = false) => {
    if (release.isBlocklisted) {
      setBlocklistConfirm({ index, result: release });
      return;
    }
    handleDownload(release, index, isOverride);
  };

  const handleDownload = async (release: ReleaseSearchResult, index: number, isOverride: boolean = false) => {
    setBlocklistConfirm(null);
    setDownloadingIndex(index);
    setSearchError(null);

    try {
      if (isOverride && queueItems.length > 0) {
        for (const item of queueItems) {
          try {
            await apiDelete(`/api/queue/${item.id}?removalMethod=removeFromClient&blocklistAction=none`);
          } catch (e) {
            console.warn('Failed to remove queue item:', e);
          }
        }
      }

      const response = await apiPost('/api/release/grab', {
        ...release,
        // The server keeps a part label in the title and files the rest as the whole event.
        wholeEvent: wholeEvent || undefined,
        eventId: eventId,
        overrideBlocklist: release.isBlocklisted,
        replaceExisting: isOverride,
        // The server stores a pick by hand only for this list.
        pickedFrom: 'manualSearch',
      });

      if (!response.ok) {
        const errorData = await response.json();
        throw new Error(errorData.message || 'Download failed');
      }

      const result = await response.json();
      console.log('Download started:', result);
      // Status shown in sidebar FooterStatusBar and EventStatusBadge - no need for toast here
      onClose();
    } catch (error) {
      console.error('Download failed:', error);
      const errorMessage = error instanceof Error ? error.message : 'Failed to start download. Please try again.';
      setSearchError(errorMessage);
    } finally {
      setDownloadingIndex(null);
    }
  };

  // Mark as failed - adds to blocklist and optionally searches for replacement
  const handleMarkAsFailed = async (item: HistoryItem, searchForReplacement: boolean) => {
    try {
      const action = searchForReplacement ? 'blocklistAndSearch' : 'blocklistOnly';
      const response = await apiDelete(`/api/history/${item.id}?blocklistAction=${action}`);

      if (response.ok) {
        toast.success('Marked as Failed', {
          description: searchForReplacement
            ? 'Release blocklisted and searching for replacement...'
            : 'Release added to blocklist.',
        });
        loadHistory();
        checkExistingFileAndQueue();
      } else {
        toast.error('Failed', { description: 'Could not mark release as failed.' });
      }
    } catch (error) {
      console.error('Mark as failed error:', error);
      toast.error('Error', { description: 'Failed to mark release as failed.' });
    } finally {
      setMarkFailedConfirm(null);
    }
  };

  const getSearchTitle = () => {
    const label = part ?? (wholeEvent ? FULL_EVENT_PART : undefined);
    return label ? `${eventTitle} (${label})` : eventTitle;
  };

  const extractResolution = (quality: string | undefined | null): string | null => {
    if (!quality) return null;
    const match = quality.match(/\b(2160p|1080p|720p|480p|360p)\b/i);
    return match ? match[1].toLowerCase() : null;
  };

  // Get the quality group for a source/resolution combination
  // e.g., "WEBDL" with "1080p" -> "WEB 1080p"
  // e.g., "WEBRip" with "1080p" -> "WEB 1080p"
  const getQualityGroup = (source: string | undefined | null, resolution: string | null): string | null => {
    if (!source || !resolution) return null;
    const sourceLower = source.toLowerCase().replace(/-/g, '').replace(/ /g, '');

    // WEB group (includes WEBDL, WEBRip, WEB-DL, etc.)
    if (sourceLower.includes('web')) {
      return `WEB ${resolution}`;
    }
    // HDTV group
    if (sourceLower.includes('hdtv')) {
      return `HDTV ${resolution}`;
    }
    // Bluray group
    if (sourceLower.includes('blu') || sourceLower.includes('bray')) {
      return `Bluray ${resolution}`;
    }
    // DVD group
    if (sourceLower.includes('dvd')) {
      return `DVD`;
    }
    return null;
  };

  const getReleaseMismatchWarnings = (release: ReleaseSearchResult): string[] => {
    if (!part || !existingFiles || existingFiles.length === 0) return [];

    const otherPartFiles = existingFiles.filter(f => f.partName && f.partName !== part);
    if (otherPartFiles.length === 0) return [];

    const warnings: string[] = [];
    const referenceFile = otherPartFiles[0];

    // Extract resolutions
    const fileResolution = extractResolution(referenceFile.quality);
    const releaseResolution = extractResolution(release.quality);

    // Check resolution mismatch
    if (fileResolution && releaseResolution && fileResolution !== releaseResolution) {
      warnings.push(`Different resolution than ${referenceFile.partName}: ${fileResolution}`);
    }

    // A file record says "H.264" where a release says "x264". Compare the
    // codec, not the spelling.
    if (referenceFile.codec && release.codec &&
        videoCodecKey(referenceFile.codec) !== videoCodecKey(release.codec)) {
      warnings.push(`Different codec than ${referenceFile.partName}: ${referenceFile.codec}`);
    }

    // Check quality group mismatch instead of exact source match
    // This treats WEBDL and WEBRip as equivalent (both in "WEB" group)
    const fileQualityGroup = getQualityGroup(referenceFile.source, fileResolution);
    const releaseQualityGroup = getQualityGroup(release.source, releaseResolution);

    if (fileQualityGroup && releaseQualityGroup && fileQualityGroup !== releaseQualityGroup) {
      warnings.push(`Different source than ${referenceFile.partName}: ${fileQualityGroup}`);
    }

    return warnings;
  };

  // Filter out "Not X" language formats - they're useless to show
  // Matches: "Not French", "Not English", "Not Original", etc.
  const getFilteredFormats = (formats: MatchedFormat[] | undefined) => {
    if (!formats) return [];
    return formats.filter(f => {
      const nameLower = f.name.toLowerCase();
      // Filter out any format starting with "not" (case-insensitive)
      // This handles "Not French", "Not English", "Not Original", etc.
      return !nameLower.startsWith('not ') && !nameLower.startsWith('not-');
    });
  };

  // Get the existing file for comparison (matching the current part or single file)
  const getCurrentExistingFile = useMemo((): ExistingPartFile | null => {
    if (!existingFiles || existingFiles.length === 0) return null;

    if (part) {
      // Multi-part: find file matching the current part
      return existingFiles.find(f => f.partName === part) || null;
    } else {
      // Single file: return the first file
      return existingFiles[0] || null;
    }
  }, [existingFiles, part]);

  // Check if a release title matches the existing downloaded file's original title
  // This identifies which search result is the one the user previously grabbed
  const isExistingDownloadedRelease = (releaseTitle: string): boolean => {
    if (!getCurrentExistingFile?.originalTitle) return false;

    // Normalize both titles for comparison (remove dots, dashes, underscores, lowercase)
    const normalize = (s: string) => s.toLowerCase().replace(/[.\-_]/g, ' ').replace(/\s+/g, ' ').trim();
    const releaseNormalized = normalize(releaseTitle);
    const existingNormalized = normalize(getCurrentExistingFile.originalTitle);

    // Check if one contains the other (allows for minor differences in naming)
    return releaseNormalized === existingNormalized ||
           releaseNormalized.includes(existingNormalized) ||
           existingNormalized.includes(releaseNormalized);
  };

  // Get score comparison info for a release vs existing file
  const getScoreComparison = (release: ReleaseSearchResult): {
    existingIsBetter: boolean;
    difference: number;
    existingScore: number;
    releaseScore: number;
  } | null => {
    if (!getCurrentExistingFile) return null;

    const existingCfScore = getCurrentExistingFile.customFormatScore ?? 0;
    const releaseCfScore = release.customFormatScore ?? 0;
    const difference = releaseCfScore - existingCfScore;

    return {
      existingIsBetter: existingCfScore > releaseCfScore,
      difference,
      existingScore: existingCfScore,
      releaseScore: releaseCfScore,
    };
  };

  const getAllRejections = (result: ReleaseSearchResult): string[] => {
    const rejections = [...(result.rejections || [])];

    if (result.customFormatScore < 0) {
      // Filter out "Not X" formats from rejection message
      const negativeFormats = result.matchedFormats
        ?.filter(f => f.score < 0 && !f.name.toLowerCase().startsWith('not '))
        .map(f => f.name)
        .join(', ');
      if (negativeFormats) {
        rejections.push(`Custom Formats ${negativeFormats} have score ${result.customFormatScore} below minimum`);
      }
    }

    return rejections;
  };

  const getProtocol = (result: ReleaseSearchResult): 'torrent' | 'usenet' => {
    // Check explicit protocol from backend (case-insensitive)
    if (result.protocol) {
      const proto = result.protocol.toLowerCase();
      if (proto === 'torrent' || proto.includes('torrent')) return 'torrent';
      if (proto === 'usenet' || proto.includes('usenet') || proto === 'nzb') return 'usenet';
    }
    // Fallback: If has seeders/leechers data, it's a torrent
    if (result.seeders !== null || result.leechers !== null) return 'torrent';
    // Fallback: Check indexer name
    if (result.indexer?.toLowerCase().includes('nzb')) return 'usenet';
    return 'usenet';
  };

  // Get resolution rank for sorting (higher = better quality)
  const getResolutionRank = (quality: string | null | undefined): number => {
    if (!quality) return 0;
    const q = quality.toLowerCase();
    if (q.includes('2160p') || q.includes('4k')) return 4;
    if (q.includes('1080p')) return 3;
    if (q.includes('720p')) return 2;
    if (q.includes('480p')) return 1;
    return 0;
  };

  // Get source rank for sorting (higher = better source)
  const getSourceRank = (source: string | null | undefined): number => {
    if (!source) return 0;
    // Normalize: lowercase and remove hyphens/spaces for consistent matching
    const s = source.toLowerCase().replace(/-/g, '').replace(/ /g, '');
    if (s.includes('remux')) return 7;
    if (s.includes('bluray') || s.includes('bray')) return 6;
    if (s.includes('webdl')) return 5;
    if (s.includes('webrip')) return 4;
    if (s.includes('web')) return 3; // Generic WEB after specific WEB types
    if (s.includes('hdtv')) return 2;
    if (s.includes('dvd')) return 1;
    return 0;
  };

  // Parse age from publishDate for sorting
  const getAgeInDays = (publishDate: string | null | undefined): number => {
    if (!publishDate) return Infinity;
    const date = new Date(publishDate);
    const now = new Date();
    return Math.floor((now.getTime() - date.getTime()) / (1000 * 60 * 60 * 24));
  };

  // Get warning count for a release
  const getWarningCount = (release: ReleaseSearchResult): number => {
    let count = release.rejections?.length ?? 0;
    if (release.isBlocklisted) count++;
    count += getReleaseMismatchWarnings(release).length;
    return count;
  };

  // Filter results based on hideRejected toggle
  const filteredResults = useMemo(() => {
    if (!hideRejected) return searchResults;

    return searchResults.filter(result => {
      // Check for any rejections
      const rejections = getAllRejections(result);
      if (rejections.length > 0) return false;
      if (result.isBlocklisted) return false;
      return true;
    });
  }, [searchResults, hideRejected]);

  // Count of hidden rejected results
  const hiddenRejectedCount = useMemo(() => {
    if (!hideRejected) return 0;
    return searchResults.length - filteredResults.length;
  }, [searchResults, filteredResults, hideRejected]);

  const sortedResults = useMemo(() => {
    return [...filteredResults].sort((a, b) => {
      let comparison = 0;

      switch (sortField) {
        case 'score': {
          // Score column shows Custom Format Score only
          const cfScoreA = typeof a.customFormatScore === 'number' ? a.customFormatScore : 0;
          const cfScoreB = typeof b.customFormatScore === 'number' ? b.customFormatScore : 0;
          comparison = cfScoreA - cfScoreB;
          break;
        }
        case 'quality': {
          // Quality column sorts by qualityScore (quality rank from profile)
          // This determines the quality tier ranking, not just resolution
          const qualScoreA = typeof a.qualityScore === 'number' ? a.qualityScore : 0;
          const qualScoreB = typeof b.qualityScore === 'number' ? b.qualityScore : 0;

          if (qualScoreA !== qualScoreB) {
            comparison = qualScoreA - qualScoreB;
          } else {
            // Tiebreaker: Resolution rank
            const resA = getResolutionRank(a.quality);
            const resB = getResolutionRank(b.quality);
            if (resA !== resB) {
              comparison = resA - resB;
            } else {
              // Tiebreaker: Source rank
              comparison = getSourceRank(a.source) - getSourceRank(b.source);
            }
          }
          break;
        }
        case 'source': {
          // Better source = higher rank, ascending comparison
          comparison = getSourceRank(a.source) - getSourceRank(b.source);
          break;
        }
        case 'age': {
          // Lower age (days) = newer, ascending comparison
          comparison = getAgeInDays(a.publishDate) - getAgeInDays(b.publishDate);
          break;
        }
        case 'title': {
          // Alphabetical, ascending comparison
          comparison = (a.title || '').localeCompare(b.title || '');
          break;
        }
        case 'indexer': {
          // Alphabetical, ascending comparison
          comparison = (a.indexer || '').localeCompare(b.indexer || '');
          break;
        }
        case 'size': {
          // Larger size = higher value, ascending comparison
          comparison = (a.size ?? 0) - (b.size ?? 0);
          break;
        }
        case 'peers': {
          // More peers = higher value, ascending comparison
          const peersA = (a.seeders ?? 0) + (a.leechers ?? 0);
          const peersB = (b.seeders ?? 0) + (b.leechers ?? 0);
          comparison = peersA - peersB;
          break;
        }
        case 'language': {
          // Alphabetical, ascending comparison
          comparison = (a.language || 'Unknown').localeCompare(b.language || 'Unknown');
          break;
        }
        case 'warnings': {
          // Fewer warnings = better, ascending comparison (fewer warnings = lower number)
          comparison = getWarningCount(a) - getWarningCount(b);
          break;
        }
      }

      // Apply sort direction: desc means flip the comparison (higher values first)
      // comparison < 0 means a < b (a comes first in ascending)
      // For descending, we want b < a (higher values first), so we negate
      return sortDirection === 'desc' ? -comparison : comparison;
    });
  }, [filteredResults, sortField, sortDirection, existingFiles, part]);

  const handleSort = (field: SortField) => {
    if (sortField === field) {
      // Toggle direction if same field
      setSortDirection(prev => prev === 'desc' ? 'asc' : 'desc');
    } else {
      // New field, default to descending
      setSortField(field);
      setSortDirection('desc');
    }
  };

  // Get icon for history item type
  const getHistoryIcon = (type: string) => {
    switch (type) {
      case 'grabbed':
        // Cloud with down arrow - currently being downloaded/grabbed from indexer
        return <CloudArrowDownIcon className="w-4 h-4 text-blue-400" title="Grabbed" />;
      case 'import':
      case 'completed':
        // Download/import complete - file was successfully downloaded and imported
        return <ArrowDownTrayIcon className="w-4 h-4 text-green-400" title="Imported" />;
      case 'failed':
        return <XMarkIcon className="w-4 h-4 text-red-400" title="Failed" />;
      case 'warning':
        return <ExclamationTriangleIcon className="w-4 h-4 text-yellow-400" title="Warning" />;
      case 'blocklist':
        return <NoSymbolIcon className="w-4 h-4 text-orange-400" title="Blocklisted" />;
      case 'deleted':
        // Trash icon for deleted files
        return <TrashIcon className="w-4 h-4 text-gray-400" title="Deleted" />;
      default:
        return <InformationCircleIcon className="w-4 h-4 text-gray-400" />;
    }
  };

  return (
    <Transition
      appear
      show={isOpen}
      as={Fragment}
      unmount={true}
      afterLeave={() => {
        document.querySelectorAll('[inert]').forEach((el) => {
          el.removeAttribute('inert');
        });
      }}
    >
      <Dialog as="div" className="relative z-50" onClose={onClose}>
        <Transition.Child
          as={Fragment}
          enter="ease-out duration-300"
          enterFrom="opacity-0"
          enterTo="opacity-100"
          leave="ease-in duration-200"
          leaveFrom="opacity-100"
          leaveTo="opacity-0"
        >
          <div className="fixed inset-0 bg-black/80" />
        </Transition.Child>

        <div className="fixed inset-0 overflow-hidden">
          <div className="flex min-h-full items-center justify-center p-2">
            <Transition.Child
              as={Fragment}
              enter="ease-out duration-300"
              enterFrom="opacity-0 scale-95"
              enterTo="opacity-100 scale-100"
              leave="ease-in duration-200"
              leaveFrom="opacity-100 scale-100"
              leaveTo="opacity-0 scale-95"
            >
              <Dialog.Panel className="w-[98vw] max-w-none mx-2 md:mx-4 transform max-h-[calc(100vh-1rem)] overflow-y-auto rounded-lg bg-gradient-to-br from-gray-900 to-black border border-red-900/30 shadow-2xl transition-all">
                {/* Header with Tabs */}
                <div className="relative bg-gradient-to-r from-gray-900 via-red-950/20 to-gray-900 border-b border-red-900/30">
                  <div className="px-3 md:px-6 py-3 md:py-4 flex items-center justify-between">
                    <div className="min-w-0 flex-1 mr-2">
                      <h2 className="text-base md:text-xl font-bold text-white truncate">{getSearchTitle()}</h2>
                    </div>
                    <button
                      onClick={onClose}
                      className="p-1.5 md:p-2 rounded-lg bg-black/50 hover:bg-black/70 transition-colors flex-shrink-0"
                    >
                      <XMarkIcon className="w-5 h-5 md:w-6 md:h-6 text-white" />
                    </button>
                  </div>

                  {/* Tabs */}
                  <div className="px-3 md:px-6 flex gap-1">
                    <button
                      onClick={() => setActiveTab('search')}
                      className={`px-3 md:px-4 py-1.5 md:py-2 text-xs md:text-sm font-medium rounded-t-lg transition-colors ${
                        activeTab === 'search'
                          ? 'bg-gray-800 text-white border-t border-l border-r border-gray-700'
                          : 'text-gray-400 hover:text-white hover:bg-gray-800/50'
                      }`}
                    >
                      Search
                    </button>
                    <button
                      onClick={() => setActiveTab('history')}
                      className={`px-3 md:px-4 py-1.5 md:py-2 text-xs md:text-sm font-medium rounded-t-lg transition-colors ${
                        activeTab === 'history'
                          ? 'bg-gray-800 text-white border-t border-l border-r border-gray-700'
                          : 'text-gray-400 hover:text-white hover:bg-gray-800/50'
                      }`}
                    >
                      History
                    </button>
                  </div>
                </div>

                {/* Search Tab Content */}
                {activeTab === 'search' && (
                  <>
                    {/* Search Controls */}
                    <div className="px-3 md:px-6 py-2 md:py-3 border-b border-gray-800 flex flex-col gap-2">
                      <div className="flex flex-col sm:flex-row sm:items-center justify-between gap-2">
                        {lastSearch ? (
                          <div className="min-w-0 sm:max-w-[60%]">
                            <LastSearchLine record={lastSearch} eventTitle={eventTitle} />
                          </div>
                        ) : (
                          <p className="text-gray-400 text-xs md:text-sm hidden sm:block">
                            Search indexers for available releases
                          </p>
                        )}
                        <div className="flex items-center gap-2">
                        <div className="relative" ref={filterDropdownRef}>
                          <button
                            onClick={() => setShowFilters(!showFilters)}
                            className={`px-2 md:px-3 py-1 md:py-1.5 ${hideRejected ? 'bg-green-800 hover:bg-green-700' : 'bg-gray-800 hover:bg-gray-700'} text-gray-300 rounded transition-colors flex items-center gap-1 md:gap-1.5 text-xs md:text-sm`}
                          >
                            <FunnelIcon className="w-3.5 h-3.5 md:w-4 md:h-4" />
                            Filter
                            {hideRejected && <span className="text-green-400 text-[10px]">•</span>}
                          </button>
                          {/* Filter Dropdown */}
                          {showFilters && (
                            <div className="absolute top-full left-0 mt-1 w-56 bg-gray-900 border border-gray-700 rounded-lg shadow-xl z-50">
                              <div className="p-2">
                                <label className="flex items-center gap-2 cursor-pointer hover:bg-gray-800 p-2 rounded transition-colors">
                                  <input
                                    type="checkbox"
                                    checked={hideRejected}
                                    onChange={(e) => setHideRejected(e.target.checked)}
                                    className="w-4 h-4 rounded border-gray-600 bg-gray-700 text-green-500 focus:ring-green-500 focus:ring-offset-gray-900"
                                  />
                                  <div className="flex flex-col">
                                    <span className="text-white text-sm">Hide Rejected</span>
                                    <span className="text-gray-500 text-xs">Hide results with rejections or blocklist</span>
                                  </div>
                                </label>
                              </div>
                              {hiddenRejectedCount > 0 && (
                                <div className="px-3 py-2 border-t border-gray-700">
                                  <span className="text-gray-500 text-xs">
                                    {hiddenRejectedCount} rejected result{hiddenRejectedCount !== 1 ? 's' : ''} hidden
                                  </span>
                                </div>
                              )}
                            </div>
                          )}
                        </div>
                        <button
                          onClick={handleSearchPack}
                          disabled={isSearching || isSearchingPack}
                          className="px-3 md:px-4 py-1 md:py-1.5 bg-purple-600 hover:bg-purple-700 disabled:bg-gray-600 text-white rounded transition-colors flex items-center gap-1.5 md:gap-2 text-xs md:text-sm"
                          title="Search for week packs (e.g., NFL-2025-Week15) containing this event"
                        >
                          {isSearchingPack ? (
                            <>
                              <div className="animate-spin rounded-full h-3.5 w-3.5 md:h-4 md:w-4 border-b-2 border-white"></div>
                              <span className="hidden sm:inline">Searching...</span>
                            </>
                          ) : (
                            <>
                              <ArchiveBoxIcon className="w-3.5 h-3.5 md:w-4 md:h-4" />
                              <span className="hidden sm:inline">Search Weekly Pack</span>
                              <span className="sm:hidden">Pack</span>
                            </>
                          )}
                        </button>
                        <button
                          onClick={() => handleSearch(false)}
                          disabled={isSearching || isSearchingPack}
                          className="px-3 md:px-4 py-1 md:py-1.5 bg-red-600 hover:bg-red-700 disabled:bg-gray-600 text-white rounded transition-colors flex items-center gap-1.5 md:gap-2 text-xs md:text-sm"
                          title="Search indexers (uses cached results if available)"
                        >
                          {isSearching ? (
                            <>
                              <div className="animate-spin rounded-full h-3.5 w-3.5 md:h-4 md:w-4 border-b-2 border-white"></div>
                              <span className="hidden sm:inline">Searching...</span>
                            </>
                          ) : (
                            <>
                              <MagnifyingGlassIcon className="w-3.5 h-3.5 md:w-4 md:h-4" />
                              <span className="hidden sm:inline">Search</span>
                              <span className="sm:hidden">Search</span>
                            </>
                          )}
                        </button>
                        <button
                          onClick={() => handleSearch(true)}
                          disabled={isSearching || isSearchingPack}
                          className="px-2 md:px-3 py-1 md:py-1.5 bg-blue-600 hover:bg-blue-700 disabled:bg-gray-600 text-white rounded transition-colors flex items-center gap-1 md:gap-1.5 text-xs md:text-sm"
                          title="Force refresh - bypass cache and query indexers directly"
                        >
                          <ArrowPathIcon className="w-3.5 h-3.5 md:w-4 md:h-4" />
                          <span className="hidden sm:inline">Refresh</span>
                        </button>
                        <button
                          onClick={() => setShowCustomSearch(!showCustomSearch)}
                          className={`px-2 md:px-3 py-1 md:py-1.5 ${showCustomSearch ? 'bg-yellow-600 hover:bg-yellow-700' : 'bg-gray-700 hover:bg-gray-600'} text-white rounded transition-colors flex items-center gap-1 md:gap-1.5 text-xs md:text-sm`}
                          title="Enter a custom search query instead of using the auto-generated query"
                        >
                          <MagnifyingGlassIcon className="w-3.5 h-3.5 md:w-4 md:h-4" />
                          <span className="hidden sm:inline">Custom</span>
                        </button>
                        </div>
                      </div>

                      {/* Custom Search Input */}
                      {showCustomSearch && (
                        <div className="flex items-center gap-2 mt-1">
                          <div className="flex-1 relative">
                            <input
                              type="text"
                              value={customQuery}
                              onChange={(e) => setCustomQuery(e.target.value)}
                              onKeyDown={(e) => {
                                if (e.key === 'Enter' && customQuery.trim()) {
                                  handleSearch(true, true);
                                }
                              }}
                              placeholder="Enter custom search query (e.g., UFC.300, NFL.2025.Week.15, Lakers.vs.Celtics)"
                              className="w-full px-3 py-1.5 bg-gray-800 border border-gray-700 rounded text-white text-sm placeholder-gray-500 focus:outline-none focus:border-yellow-600 focus:ring-1 focus:ring-yellow-600"
                            />
                            {customQuery && (
                              <button
                                onClick={() => setCustomQuery('')}
                                className="absolute right-2 top-1/2 -translate-y-1/2 text-gray-500 hover:text-white"
                              >
                                <XMarkIcon className="w-4 h-4" />
                              </button>
                            )}
                          </div>
                          <button
                            onClick={() => handleSearch(true, true)}
                            disabled={isSearching || isSearchingPack || !customQuery.trim()}
                            className="px-3 md:px-4 py-1.5 bg-yellow-600 hover:bg-yellow-700 disabled:bg-gray-600 disabled:cursor-not-allowed text-white rounded transition-colors flex items-center gap-1.5 text-xs md:text-sm whitespace-nowrap"
                            title="Search indexers using your custom query"
                          >
                            {isSearching ? (
                              <div className="animate-spin rounded-full h-3.5 w-3.5 border-b-2 border-white"></div>
                            ) : (
                              <MagnifyingGlassIcon className="w-3.5 h-3.5" />
                            )}
                            <span>Search Custom</span>
                          </button>
                        </div>
                      )}
                    </div>

                    {/* Error Message */}
                    {searchError && (
                      <div className="mx-6 mt-3 bg-red-900/20 border border-red-600/50 rounded-lg p-3">
                        <p className="text-red-400 text-sm">{searchError}</p>
                      </div>
                    )}

                    {/* Partial-skip banner: some indexers were skipped but we still got results */}
                    {searchResults.length > 0 && skippedIndexers.length > 0 && (
                      <IndexerSkipBanner
                        skipped={skippedIndexers}
                        onReset={handleResetBackoffs}
                        isResetting={isResettingBackoffs}
                      />
                    )}

                    {/* Results Count */}
                    {searchResults.length > 0 && (
                      <div className="px-6 py-2 text-gray-400 text-sm flex items-center gap-2">
                        <span>Found {sortedResults.length} releases</span>
                        {hiddenRejectedCount > 0 && (
                          <span className="text-gray-500 text-xs">
                            ({hiddenRejectedCount} rejected hidden)
                          </span>
                        )}
                      </div>
                    )}

                    {/* Content - Table Layout. The 11-column release table
                        sums to ~900 px and never fits on a phone-width
                        viewport, so overflow-x-auto lets the user scroll
                        sideways to reach Quality / CF / Rejections /
                        Actions. Title and Source remain on the left edge
                        when the user scrolls right, which is enough
                        anchor information to stay oriented. */}
                    <div className="max-h-[65vh] overflow-auto">
                      {isSearching ? (
                        <div className="p-8 text-center">
                          <div className="animate-spin rounded-full h-12 w-12 border-b-2 border-red-600 mx-auto mb-4"></div>
                          <p className="text-gray-400">Searching indexers for releases...</p>
                        </div>
                      ) : sortedResults.length > 0 ? (
                        <table className="w-full text-xs">
                          <thead className="bg-gray-900/80 sticky top-0 z-10">
                            <tr className="border-b border-gray-800">
                              <th
                                className="text-left py-1.5 px-2 text-gray-400 font-medium w-[52px] cursor-pointer hover:text-white transition-colors select-none"
                                onClick={() => handleSort('source')}
                                title="Sort by source type"
                              >
                                <div className="flex items-center gap-0.5">
                                  <span>Source</span>
                                  {sortField === 'source' && (sortDirection === 'desc' ? <ChevronDownIcon className="w-3 h-3" /> : <ChevronUpIcon className="w-3 h-3" />)}
                                </div>
                              </th>
                              <th
                                className="text-left py-1.5 px-2 text-gray-400 font-medium w-[60px] cursor-pointer hover:text-white transition-colors select-none"
                                onClick={() => handleSort('age')}
                                title="Sort by age"
                              >
                                <div className="flex items-center gap-0.5">
                                  <span>Age</span>
                                  {sortField === 'age' && (sortDirection === 'desc' ? <ChevronDownIcon className="w-3 h-3" /> : <ChevronUpIcon className="w-3 h-3" />)}
                                </div>
                              </th>
                              <th
                                className="text-left py-1.5 px-2 text-gray-400 font-medium min-w-[150px] cursor-pointer hover:text-white transition-colors select-none"
                                onClick={() => handleSort('title')}
                                title="Sort by title"
                              >
                                <div className="flex items-center gap-0.5">
                                  <span>Title</span>
                                  {sortField === 'title' && (sortDirection === 'desc' ? <ChevronDownIcon className="w-3 h-3" /> : <ChevronUpIcon className="w-3 h-3" />)}
                                </div>
                              </th>
                              <th
                                className="text-left py-1.5 px-2 text-gray-400 font-medium w-[100px] cursor-pointer hover:text-white transition-colors select-none"
                                onClick={() => handleSort('indexer')}
                                title="Sort by indexer"
                              >
                                <div className="flex items-center gap-0.5">
                                  <span>Indexer</span>
                                  {sortField === 'indexer' && (sortDirection === 'desc' ? <ChevronDownIcon className="w-3 h-3" /> : <ChevronUpIcon className="w-3 h-3" />)}
                                </div>
                              </th>
                              <th
                                className="text-left py-1.5 px-2 text-gray-400 font-medium w-[60px] cursor-pointer hover:text-white transition-colors select-none"
                                onClick={() => handleSort('size')}
                                title="Sort by size"
                              >
                                <div className="flex items-center gap-0.5">
                                  <span>Size</span>
                                  {sortField === 'size' && (sortDirection === 'desc' ? <ChevronDownIcon className="w-3 h-3" /> : <ChevronUpIcon className="w-3 h-3" />)}
                                </div>
                              </th>
                              <th
                                className="text-left py-1.5 px-2 text-gray-400 font-medium w-[70px] cursor-pointer hover:text-white transition-colors select-none"
                                onClick={() => handleSort('peers')}
                                title="Sort by peers (seeders + leechers)"
                              >
                                <div className="flex items-center gap-0.5">
                                  <span>Peers</span>
                                  {sortField === 'peers' && (sortDirection === 'desc' ? <ChevronDownIcon className="w-3 h-3" /> : <ChevronUpIcon className="w-3 h-3" />)}
                                </div>
                              </th>
                              <th
                                className="text-left py-1.5 pl-4 pr-2 text-gray-400 font-medium w-[80px] cursor-pointer hover:text-white transition-colors select-none"
                                onClick={() => handleSort('language')}
                                title="Sort by language"
                              >
                                <div className="flex items-center gap-0.5">
                                  <span>Language</span>
                                  {sortField === 'language' && (sortDirection === 'desc' ? <ChevronDownIcon className="w-3 h-3" /> : <ChevronUpIcon className="w-3 h-3" />)}
                                </div>
                              </th>
                              <th
                                className="text-left py-1.5 px-2 text-gray-400 font-medium w-[120px] cursor-pointer hover:text-white transition-colors select-none"
                                onClick={() => handleSort('quality')}
                                title="Sort by quality/resolution"
                              >
                                <div className="flex items-center gap-0.5">
                                  <span>Quality</span>
                                  {sortField === 'quality' && (sortDirection === 'desc' ? <ChevronDownIcon className="w-3 h-3" /> : <ChevronUpIcon className="w-3 h-3" />)}
                                </div>
                              </th>
                              <th
                                className="text-center py-1.5 px-2 text-gray-400 font-medium w-[50px] cursor-pointer hover:text-white transition-colors select-none"
                                onClick={() => handleSort('score')}
                                title="Sort by Custom Format score"
                              >
                                <div className="flex items-center justify-center gap-0.5">
                                  <span>CF</span>
                                  {sortField === 'score' && (sortDirection === 'desc' ? <ChevronDownIcon className="w-3 h-3" /> : <ChevronUpIcon className="w-3 h-3" />)}
                                </div>
                              </th>
                              <th
                                className="text-center py-1.5 px-2 text-gray-400 font-medium w-[80px] cursor-pointer hover:text-white transition-colors select-none"
                                onClick={() => handleSort('warnings')}
                                title="Sort by rejections"
                              >
                                <div className="flex items-center justify-center gap-0.5">
                                  <span>Rejections</span>
                                  {sortField === 'warnings' && (sortDirection === 'desc' ? <ChevronDownIcon className="w-3 h-3" /> : <ChevronUpIcon className="w-3 h-3" />)}
                                </div>
                              </th>
                              <th className="text-right py-1.5 px-2 text-gray-400 font-medium w-[70px]">Actions</th>
                            </tr>
                          </thead>
                          <tbody>
                            {sortedResults.map((result, index) => {
                              const protocol = getProtocol(result);
                              const rejections = getAllRejections(result);
                              const mismatchWarnings = getReleaseMismatchWarnings(result);
                              const hasWarnings = rejections.length > 0 || result.isBlocklisted;
                              const showOverride = hasExistingFile || queueItems.length > 0;
                              const isDownloaded = isExistingDownloadedRelease(result.title);
                              const scoreComparison = getScoreComparison(result);

                              return (
                                <tr
                                  key={index}
                                  className={`border-b border-gray-800/50 hover:bg-gray-800/30 transition-colors ${
                                    isDownloaded ? 'bg-gray-700/40' :
                                    result.isBlocklisted ? 'bg-orange-900/10' : ''
                                  }`}
                                >
                                  <td className="py-1 px-2">
                                    <span className={`px-1 py-0.5 text-[10px] font-semibold rounded ${
                                      protocol === 'torrent'
                                        ? 'bg-green-900/50 text-green-400'
                                        : 'bg-blue-900/50 text-blue-400'
                                    }`}>
                                      {protocol === 'torrent' ? 'torrent' : 'nzb'}
                                    </span>
                                  </td>
                                  <td className="py-1 px-2 text-gray-400 whitespace-nowrap">
                                    {formatAge(result.publishDate)}
                                  </td>
                                  <td className="py-1 px-2" style={{ maxWidth: '300px' }}>
                                    <div className="flex items-start gap-1">
                                      {isDownloaded && (
                                        <span className="px-1 py-0.5 bg-gray-600 text-gray-300 text-[9px] font-bold rounded flex-shrink-0" title="This is your currently downloaded file">
                                          DOWNLOADED
                                        </span>
                                      )}
                                      {result.isPack && (
                                        <span className="px-1 py-0.5 bg-purple-600 text-white text-[9px] font-bold rounded flex-shrink-0">
                                          PACK
                                        </span>
                                      )}
                                      {result.isBlocklisted && (
                                        <NoSymbolIcon className="w-3 h-3 text-orange-400 flex-shrink-0 mt-0.5" />
                                      )}
                                      {safeExternalUrl(result.infoUrl) ? (
                                        /* Link to the release's details page on the indexer.
                                           stopPropagation so opening the page
                                           never triggers row actions. */
                                        <a
                                          href={safeExternalUrl(result.infoUrl) ?? undefined}
                                          target="_blank"
                                          rel="noopener noreferrer"
                                          onClick={(e) => e.stopPropagation()}
                                          className={`truncate hover:underline ${isDownloaded ? 'text-gray-400' : result.isBlocklisted ? 'text-orange-300' : 'text-white'}`}
                                          title={`${result.title}\nOpen on ${result.indexer}`}
                                        >
                                          {result.title}
                                        </a>
                                      ) : (
                                        <span
                                          className={`truncate ${isDownloaded ? 'text-gray-400' : result.isBlocklisted ? 'text-orange-300' : 'text-white'}`}
                                          title={result.title}
                                        >
                                          {result.title}
                                        </span>
                                      )}
                                      {/* The Actions column sits off-screen to the right on phone-width
                                          viewports and horizontal scroll inside a modal is unreliable on
                                          touch devices, so mobile gets its own always-visible download
                                          button right next to the title instead of depending on it. */}
                                      <button
                                        onClick={() => handleDownloadClick(result, index, false)}
                                        disabled={downloadingIndex !== null}
                                        className="sm:hidden ml-auto flex-shrink-0 p-1 bg-gray-700 hover:bg-gray-600 disabled:bg-gray-800 disabled:cursor-not-allowed text-white rounded transition-colors"
                                        title="Download"
                                      >
                                        {downloadingIndex === index ? (
                                          <div className="animate-spin rounded-full h-3.5 w-3.5 border-b-2 border-white"></div>
                                        ) : (
                                          <ArrowDownTrayIcon className="w-3.5 h-3.5" />
                                        )}
                                      </button>
                                    </div>
                                  </td>
                                  <td className="py-1 px-2 overflow-hidden">
                                    <span className="text-gray-300 truncate block" title={result.indexer}>
                                      {result.indexer}
                                    </span>
                                  </td>
                                  <td className="py-1 px-2 text-gray-400 whitespace-nowrap">
                                    {formatFileSize(result.size)}
                                  </td>
                                  <td className="py-1 px-2">
                                    {protocol === 'torrent' && result.seeders !== null ? (
                                      <span className="whitespace-nowrap">
                                        <span className="text-green-400">↑{result.seeders}</span>
                                        {result.leechers !== null && (
                                          <span className="text-red-400 ml-1">↓{result.leechers}</span>
                                        )}
                                      </span>
                                    ) : (
                                      <span className="text-gray-600">-</span>
                                    )}
                                  </td>
                                  <td className="py-1 pl-4 pr-2">
                                    <span className="px-1 py-0.5 bg-gray-700 text-gray-300 text-[10px] rounded whitespace-nowrap">
                                      {result.language || 'English'}
                                    </span>
                                  </td>
                                  <td className="py-1 px-2">
                                    <div className="flex flex-col">
                                      <span className="px-1 py-0.5 bg-blue-900/50 text-blue-400 text-[10px] rounded inline-block w-fit whitespace-nowrap">
                                        {result.quality || 'Unknown'}
                                      </span>
                                      {mismatchWarnings.length > 0 && (
                                        <PortalTooltip
                                          preferTop={index >= sortedResults.length / 2}
                                          className="w-64 p-2 text-left"
                                          content={
                                            <>
                                              <p className="text-orange-400 text-[10px] font-semibold mb-1">Quality Mismatch:</p>
                                              {mismatchWarnings.map((w, i) => (
                                                <p key={i} className="text-gray-400 text-[10px]">• {w}</p>
                                              ))}
                                            </>
                                          }
                                        >
                                          <div className="flex items-center gap-0.5 mt-0.5">
                                            <ExclamationTriangleIcon className="w-3 h-3 text-orange-400 flex-shrink-0 cursor-help" />
                                            <span className="text-[9px] text-orange-400 truncate max-w-[90px]">
                                              {mismatchWarnings.length === 1 ? mismatchWarnings[0].split(':')[0] : `${mismatchWarnings.length} warnings`}
                                            </span>
                                          </div>
                                        </PortalTooltip>
                                      )}
                                    </div>
                                  </td>
                                  <td className="py-1 px-2 text-center">
                                    {(getFilteredFormats(result.matchedFormats).length > 0 || scoreComparison) ? (
                                      <PortalTooltip
                                        preferTop={index >= sortedResults.length / 2}
                                        content={
                                          <>
                                            {/* Show existing file comparison first */}
                                            {scoreComparison && (
                                              <div className="mb-1.5 pb-1.5 border-b border-gray-700">
                                                <p className="text-gray-400 text-[9px] font-semibold mb-0.5">
                                                  Existing file: <span className={scoreComparison.existingScore >= 0 ? 'text-green-400' : 'text-red-400'}>
                                                    {scoreComparison.existingScore > 0 ? '+' : ''}{scoreComparison.existingScore}
                                                  </span>
                                                </p>
                                                {isDownloaded ? (
                                                  <p className="text-gray-500 text-[8px]">This is your downloaded release</p>
                                                ) : (
                                                  <p className={`text-[8px] ${
                                                    scoreComparison.difference > 0 ? 'text-green-400' :
                                                    scoreComparison.difference < 0 ? 'text-red-400' :
                                                    'text-gray-500'
                                                  }`}>
                                                    {scoreComparison.difference > 0 ? `+${scoreComparison.difference} upgrade` :
                                                     scoreComparison.difference < 0 ? `${scoreComparison.difference} downgrade` :
                                                     'Same score'}
                                                  </p>
                                                )}
                                              </div>
                                            )}
                                            {/* Show matched custom formats */}
                                            {getFilteredFormats(result.matchedFormats).length > 0 && (
                                              <div className="flex flex-wrap gap-0.5 max-w-[200px]">
                                                {getFilteredFormats(result.matchedFormats).map((format, fIdx) => (
                                                  <span
                                                    key={fIdx}
                                                    className={`px-1 py-0.5 text-[9px] rounded whitespace-nowrap ${
                                                      format.score > 0
                                                        ? 'bg-green-900/50 text-green-400'
                                                        : format.score < 0
                                                        ? 'bg-red-900/50 text-red-400'
                                                        : 'bg-gray-700 text-gray-300'
                                                    }`}
                                                  >
                                                    {format.name}
                                                  </span>
                                                ))}
                                              </div>
                                            )}
                                          </>
                                        }
                                      >
                                        <div className="flex items-center justify-center gap-0.5 cursor-help">
                                          <span
                                            className={`font-bold text-xs ${
                                              result.customFormatScore > 0 ? 'text-green-400' :
                                              result.customFormatScore < 0 ? 'text-red-400' :
                                              'text-gray-400'
                                            }`}
                                          >
                                            {result.customFormatScore > 0 ? '+' : ''}{result.customFormatScore}
                                          </span>
                                          {/* Score comparison indicator vs existing file */}
                                          {scoreComparison && !isDownloaded && (
                                            <span
                                              className={`text-[9px] font-semibold ${
                                                scoreComparison.difference > 0 ? 'text-green-400' :
                                                scoreComparison.difference < 0 ? 'text-red-400' :
                                                'text-gray-500'
                                              }`}
                                            >
                                              {scoreComparison.difference > 0 ? '↑' :
                                               scoreComparison.difference < 0 ? '↓' : '='}
                                            </span>
                                          )}
                                        </div>
                                      </PortalTooltip>
                                    ) : (
                                      <div className="flex items-center justify-center gap-0.5">
                                        <span
                                          className={`font-bold text-xs ${
                                            result.customFormatScore > 0 ? 'text-green-400' :
                                            result.customFormatScore < 0 ? 'text-red-400' :
                                            'text-gray-400'
                                          }`}
                                        >
                                          {result.customFormatScore > 0 ? '+' : ''}{result.customFormatScore}
                                        </span>
                                      </div>
                                    )}
                                  </td>
                                  <td className="py-1 px-2 text-center">
                                    {hasWarnings ? (
                                      <PortalTooltip
                                        preferTop={index >= sortedResults.length / 2}
                                        className="w-64 p-2 text-left"
                                        content={
                                          <>
                                            {result.isBlocklisted && (
                                              <div className="mb-1.5">
                                                <p className="text-orange-400 text-[10px] font-semibold">Blocklisted</p>
                                                {result.blocklistReason && (
                                                  <p className="text-gray-400 text-[10px]">{result.blocklistReason}</p>
                                                )}
                                              </div>
                                            )}
                                            {rejections.length > 0 && (
                                              <div>
                                                <p className="text-red-400 text-[10px] font-semibold mb-0.5">Rejections:</p>
                                                {rejections.map((r, i) => (
                                                  <p key={i} className="text-gray-400 text-[10px]">• {r}</p>
                                                ))}
                                              </div>
                                            )}
                                          </>
                                        }
                                      >
                                        <ExclamationTriangleIcon
                                          className={`w-3.5 h-3.5 mx-auto cursor-help ${
                                            result.isBlocklisted ? 'text-orange-400' : 'text-red-400'
                                          }`}
                                        />
                                      </PortalTooltip>
                                    ) : (
                                      <span className="text-gray-700">-</span>
                                    )}
                                  </td>
                                  <td className="py-1 px-2">
                                    <div className="flex items-center justify-end gap-0.5">
                                      <button
                                        onClick={() => handleDownloadClick(result, index, false)}
                                        disabled={downloadingIndex !== null}
                                        className="p-1 bg-gray-700 hover:bg-gray-600 disabled:bg-gray-800 disabled:cursor-not-allowed text-white rounded transition-colors"
                                        title="Download"
                                      >
                                        {downloadingIndex === index ? (
                                          <div className="animate-spin rounded-full h-3.5 w-3.5 border-b-2 border-white"></div>
                                        ) : (
                                          <ArrowDownTrayIcon className="w-3.5 h-3.5" />
                                        )}
                                      </button>
                                      {showOverride && (
                                        <button
                                          onClick={() => handleDownloadClick(result, index, true)}
                                          disabled={downloadingIndex !== null}
                                          className="p-1 bg-orange-700 hover:bg-orange-600 disabled:bg-gray-800 disabled:cursor-not-allowed text-white rounded transition-colors"
                                          title={queueItems.length > 0 ? "Replace queued download" : "Replace existing file"}
                                        >
                                          <ArrowPathRoundedSquareIcon className="w-3.5 h-3.5" />
                                        </button>
                                      )}
                                    </div>
                                  </td>
                                </tr>
                              );
                            })}
                          </tbody>
                        </table>
                      ) : !hasSearched ? (
                        <div className="p-8 text-center">
                          <MagnifyingGlassIcon className="w-16 h-16 text-gray-600 mx-auto mb-4" />
                          <p className="text-gray-400 mb-2">No search performed yet</p>
                          <p className="text-gray-500 text-sm">
                            Click "Search Indexers" to manually search for releases
                          </p>
                        </div>
                      ) : skippedIndexers.length > 0 ? (
                        <IndexerSkipPanel
                          skipped={skippedIndexers}
                          onReset={handleResetBackoffs}
                          isResetting={isResettingBackoffs}
                        />
                      ) : (
                        <div className="p-8 text-center">
                          <MagnifyingGlassIcon className="w-16 h-16 text-gray-600 mx-auto mb-4" />
                          <p className="text-gray-400 mb-2">No releases found for this event</p>
                          <p className="text-gray-500 text-sm">
                            All indexers returned zero results for the generated search queries.
                          </p>
                        </div>
                      )}
                    </div>
                  </>
                )}

                {/* History Tab Content */}
                {activeTab === 'history' && (
                  <div className="max-h-[65vh] overflow-y-auto">
                    {isLoadingHistory ? (
                      <div className="p-8 text-center">
                        <div className="animate-spin rounded-full h-12 w-12 border-b-2 border-red-600 mx-auto mb-4"></div>
                        <p className="text-gray-400">Loading history...</p>
                      </div>
                    ) : history.length > 0 ? (
                      <table className="w-full text-xs">
                        <thead className="bg-gray-900/80 sticky top-0 z-10">
                          <tr className="border-b border-gray-800">
                            <th className="text-left py-1.5 px-2 text-gray-400 font-medium w-[28px]"></th>
                            <th className="text-left py-1.5 px-2 text-gray-400 font-medium min-w-[150px]">Source Title</th>
                            {/* Show Part column when not filtered by part (viewing whole event history) */}
                            {!part && history.some(h => h.part) && (
                              <th className="text-left py-1.5 px-2 text-gray-400 font-medium w-[80px]">Part</th>
                            )}
                            <th className="text-left py-1.5 px-2 text-gray-400 font-medium w-[70px]">Language</th>
                            <th className="text-left py-1.5 px-2 text-gray-400 font-medium w-[90px]">Quality</th>
                            <th className="text-left py-1.5 px-2 text-gray-400 font-medium w-[140px]">Date</th>
                            <th className="text-right py-1.5 px-2 text-gray-400 font-medium w-[60px]">Actions</th>
                          </tr>
                        </thead>
                        <tbody>
                          {history.map((item) => (
                            <tr key={`${item.type}-${item.id}`} className="border-b border-gray-800/50 hover:bg-gray-800/30 transition-colors">
                              <td className="py-1 px-2">
                                {getHistoryIcon(item.type)}
                              </td>
                              <td className="py-1 px-2" style={{ maxWidth: '300px' }}>
                                <div className="flex flex-col">
                                  <span className="text-white truncate" title={item.sourcePath}>
                                    {item.sourcePath}
                                  </span>
                                  {item.destinationPath && (
                                    <span className="text-gray-500 text-[10px] truncate" title={item.destinationPath}>
                                      → {item.destinationPath}
                                    </span>
                                  )}
                                </div>
                              </td>
                              {/* Show Part column when not filtered by part */}
                              {!part && history.some(h => h.part) && (
                                <td className="py-1 px-2">
                                  {item.part ? (
                                    <span className="px-1 py-0.5 bg-purple-900/50 text-purple-400 text-[10px] rounded whitespace-nowrap">
                                      {item.part}
                                    </span>
                                  ) : (
                                    <span className="text-gray-600">-</span>
                                  )}
                                </td>
                              )}
                              <td className="py-1 px-2">
                                <span className="px-1 py-0.5 bg-gray-700 text-gray-300 text-[10px] rounded whitespace-nowrap">
                                  English
                                </span>
                              </td>
                              <td className="py-1 px-2">
                                {item.quality ? (
                                  <span className="px-1 py-0.5 bg-blue-900/50 text-blue-400 text-[10px] rounded whitespace-nowrap">
                                    {item.quality}
                                  </span>
                                ) : (
                                  <span className="text-gray-600">-</span>
                                )}
                              </td>
                              <td className="py-1 px-2 text-gray-400 whitespace-nowrap">
                                {formatDateTime(item.date)}
                              </td>
                              <td className="py-1 px-2">
                                <div className="flex items-center justify-end gap-0.5">
                                  {/* Info tooltip */}
                                  {(item.errors.length > 0 || item.warnings.length > 0) && (
                                    <div className="relative group">
                                      <InformationCircleIcon className="w-3.5 h-3.5 text-gray-500 cursor-help" />
                                      <div className="absolute right-0 top-5 z-50 hidden group-hover:block w-56 p-1.5 bg-gray-900 border border-gray-700 rounded-lg shadow-xl text-left">
                                        {item.errors.map((e, i) => (
                                          <p key={i} className="text-red-400 text-[10px]">• {e}</p>
                                        ))}
                                        {item.warnings.map((w, i) => (
                                          <p key={i} className="text-yellow-400 text-[10px]">• {w}</p>
                                        ))}
                                      </div>
                                    </div>
                                  )}
                                  {/* Mark as Failed (only for grabbed items - items still downloading) */}
                                  {item.type === 'grabbed' && (
                                    <button
                                      onClick={() => setMarkFailedConfirm(item)}
                                      className="p-1 text-gray-500 hover:text-red-400 hover:bg-gray-800 rounded transition-colors"
                                      title="Mark as Failed"
                                    >
                                      <XMarkIcon className="w-3.5 h-3.5" />
                                    </button>
                                  )}
                                </div>
                              </td>
                            </tr>
                          ))}
                        </tbody>
                      </table>
                    ) : (
                      <div className="p-8 text-center">
                        <InformationCircleIcon className="w-16 h-16 text-gray-600 mx-auto mb-4" />
                        <p className="text-gray-400 mb-2">No history for this event</p>
                        <p className="text-gray-500 text-sm">
                          Download history will appear here after grabbing releases
                        </p>
                      </div>
                    )}
                  </div>
                )}

                {/* Footer */}
                <div className="px-6 py-3 bg-gray-900/50 border-t border-red-900/30 flex justify-end">
                  <button
                    onClick={onClose}
                    className="px-4 py-2 bg-gray-700 hover:bg-gray-600 text-white rounded-lg transition-colors text-sm"
                  >
                    Close
                  </button>
                </div>
              </Dialog.Panel>
            </Transition.Child>
          </div>
        </div>
      </Dialog>

      {/* Blocklist Override Confirmation Dialog */}
      {blocklistConfirm && (
        <div className="fixed inset-0 bg-black bg-opacity-75 flex items-center justify-center z-[60] p-4">
          <div className="bg-gradient-to-br from-gray-900 to-black border border-orange-700 rounded-lg max-w-lg w-full p-6">
            <div className="flex items-start gap-3 mb-4">
              <NoSymbolIcon className="w-8 h-8 text-orange-400 flex-shrink-0" />
              <div>
                <h3 className="text-xl font-bold text-white">Download Blocklisted Release?</h3>
                <p className="text-orange-400 text-sm mt-1">This release has been blocklisted</p>
              </div>
            </div>

            <div className="bg-orange-900/20 border border-orange-600/30 rounded-lg p-4 mb-4">
              <p className="text-white font-medium text-sm truncate mb-2" title={blocklistConfirm.result.title}>
                {blocklistConfirm.result.title}
              </p>
              {blocklistConfirm.result.blocklistReason && (
                <p className="text-orange-300 text-sm">
                  <span className="text-gray-400">Reason: </span>
                  {blocklistConfirm.result.blocklistReason}
                </p>
              )}
            </div>

            <p className="text-gray-300 text-sm mb-6">
              This release was previously blocklisted. Are you sure you want to download it anyway?
              This will override the blocklist for this download only.
            </p>

            <div className="flex justify-end gap-3">
              <button
                onClick={() => setBlocklistConfirm(null)}
                className="px-4 py-2 bg-gray-700 hover:bg-gray-600 text-white rounded-lg transition-colors"
              >
                Cancel
              </button>
              <button
                onClick={() => handleDownload(blocklistConfirm.result, blocklistConfirm.index)}
                className="px-4 py-2 bg-orange-600 hover:bg-orange-700 text-white rounded-lg transition-colors flex items-center gap-2"
              >
                <ArrowDownTrayIcon className="w-4 h-4" />
                Download Anyway
              </button>
            </div>
          </div>
        </div>
      )}

      {/* Mark as Failed Confirmation Dialog */}
      {markFailedConfirm && (
        <div className="fixed inset-0 bg-black bg-opacity-75 flex items-center justify-center z-[60] p-4">
          <div className="bg-gradient-to-br from-gray-900 to-black border border-red-700 rounded-lg max-w-lg w-full p-6">
            <div className="flex items-start gap-3 mb-4">
              <TrashIcon className="w-8 h-8 text-red-400 flex-shrink-0" />
              <div>
                <h3 className="text-xl font-bold text-white">Mark as Failed?</h3>
                <p className="text-red-400 text-sm mt-1">This will blocklist the release</p>
              </div>
            </div>

            <div className="bg-red-900/20 border border-red-600/30 rounded-lg p-4 mb-4">
              <p className="text-white font-medium text-sm truncate" title={markFailedConfirm.sourcePath}>
                {markFailedConfirm.sourcePath}
              </p>
            </div>

            <p className="text-gray-300 text-sm mb-6">
              This will add the release to the blocklist so it won't be downloaded again.
              Would you like to search for a replacement?
            </p>

            <div className="flex justify-end gap-3">
              <button
                onClick={() => setMarkFailedConfirm(null)}
                className="px-4 py-2 bg-gray-700 hover:bg-gray-600 text-white rounded-lg transition-colors"
              >
                Cancel
              </button>
              <button
                onClick={() => handleMarkAsFailed(markFailedConfirm, false)}
                className="px-4 py-2 bg-gray-600 hover:bg-gray-500 text-white rounded-lg transition-colors"
              >
                Blocklist Only
              </button>
              <button
                onClick={() => handleMarkAsFailed(markFailedConfirm, true)}
                className="px-4 py-2 bg-red-600 hover:bg-red-700 text-white rounded-lg transition-colors flex items-center gap-2"
              >
                <MagnifyingGlassIcon className="w-4 h-4" />
                Blocklist & Search
              </button>
            </div>
          </div>
        </div>
      )}
    </Transition>
  );
}

// Category labels displayed in the skip UI
const SKIP_CATEGORY_LABELS: Record<SkipCategory, string> = {
  TemporarilyDisabled: 'temporarily disabled after repeated failures',
  RateLimited: 'rate limited',
  QueryLimit: 'query limit reached',
  Disabled: 'disabled in settings',
  NoDownloadClient: 'no matching download client',
  TagMismatch: 'excluded by league tags',
  Other: 'unavailable',
};

// Categories the "Reset Indexer Backoffs" button can actually unblock
const RESETTABLE_CATEGORIES: SkipCategory[] = ['TemporarilyDisabled', 'RateLimited', 'QueryLimit'];

function groupSkipsByCategory(skipped: SkippedIndexer[]) {
  const groups = new Map<SkipCategory, SkippedIndexer[]>();
  for (const s of skipped) {
    const arr = groups.get(s.category) ?? [];
    arr.push(s);
    groups.set(s.category, arr);
  }
  return groups;
}

// Full diagnostic panel shown when a search has been run but zero results were
// returned because all (or enough) indexers were skipped.
function IndexerSkipPanel({
  skipped,
  onReset,
  isResetting,
}: {
  skipped: SkippedIndexer[];
  onReset: () => void;
  isResetting: boolean;
}) {
  const groups = groupSkipsByCategory(skipped);
  const canReset = skipped.some((s) => RESETTABLE_CATEGORIES.includes(s.category));

  return (
    <div className="p-6">
      <div className="flex items-start gap-3 mb-4">
        <ExclamationTriangleIcon className="w-6 h-6 text-amber-400 flex-shrink-0 mt-0.5" />
        <div>
          <h3 className="text-white font-medium mb-1">No releases found — all indexers were skipped</h3>
          <p className="text-gray-400 text-sm">
            Every configured indexer was unavailable for this search. See the breakdown below.
          </p>
        </div>
      </div>

      <div className="space-y-3 mb-5">
        {Array.from(groups.entries()).map(([category, indexers]) => (
          <div key={category} className="bg-gray-900/40 border border-gray-800 rounded-lg p-3">
            <p className="text-sm text-gray-300 mb-2">
              <span className="font-medium">{indexers.length}</span> indexer
              {indexers.length === 1 ? '' : 's'} {SKIP_CATEGORY_LABELS[category]}
            </p>
            <ul className="text-xs text-gray-500 space-y-0.5 ml-2">
              {indexers.map((i) => (
                <li key={i.indexerId}>
                  <span className="text-gray-400">{i.name}</span>
                  <span className="text-gray-600"> — {i.reason}</span>
                </li>
              ))}
            </ul>
          </div>
        ))}
      </div>

      {canReset ? (
        <div className="flex items-center gap-3">
          <button
            type="button"
            onClick={onReset}
            disabled={isResetting}
            className="inline-flex items-center gap-2 px-4 py-2 bg-red-600 hover:bg-red-700 disabled:bg-gray-700 disabled:cursor-not-allowed text-white text-sm rounded-lg transition-colors"
          >
            <ArrowPathIcon className={`w-4 h-4 ${isResetting ? 'animate-spin' : ''}`} />
            {isResetting ? 'Resetting…' : 'Reset Indexer Backoffs & Retry'}
          </button>
          <p className="text-xs text-gray-500">
            Clears all failure counters and immediately re-runs the search.
          </p>
        </div>
      ) : (
        <p className="text-xs text-gray-500">
          Resetting backoffs will not help — check your download client configuration and league tag settings.
        </p>
      )}
    </div>
  );
}

// Compact amber banner shown above the results table when SOME indexers
// were skipped but the search still returned results.
function IndexerSkipBanner({
  skipped,
  onReset,
  isResetting,
}: {
  skipped: SkippedIndexer[];
  onReset: () => void;
  isResetting: boolean;
}) {
  const [expanded, setExpanded] = useState(false);
  const canReset = skipped.some((s) => RESETTABLE_CATEGORIES.includes(s.category));

  return (
    <div className="mx-6 mt-3 bg-amber-900/20 border border-amber-600/40 rounded-lg p-3">
      <div className="flex items-center justify-between gap-3">
        <div className="flex items-center gap-2 text-sm text-amber-300">
          <ExclamationTriangleIcon className="w-4 h-4 flex-shrink-0" />
          <span>
            {skipped.length} indexer{skipped.length === 1 ? '' : 's'} skipped — some releases may be missing
          </span>
        </div>
        <div className="flex items-center gap-2">
          <button
            type="button"
            onClick={() => setExpanded((v) => !v)}
            className="text-xs text-amber-300 hover:text-amber-200 underline"
          >
            {expanded ? 'Hide' : 'Details'}
          </button>
          {canReset && (
            <button
              type="button"
              onClick={onReset}
              disabled={isResetting}
              className="inline-flex items-center gap-1.5 px-2.5 py-1 bg-amber-700 hover:bg-amber-600 disabled:bg-gray-700 disabled:cursor-not-allowed text-white text-xs rounded transition-colors"
            >
              <ArrowPathIcon className={`w-3 h-3 ${isResetting ? 'animate-spin' : ''}`} />
              {isResetting ? 'Resetting…' : 'Reset & Retry'}
            </button>
          )}
        </div>
      </div>
      {expanded && (
        <ul className="mt-2 pt-2 border-t border-amber-600/20 text-xs text-amber-200/80 space-y-0.5">
          {skipped.map((s) => (
            <li key={s.indexerId}>
              <span className="font-medium">{s.name}</span>
              <span className="text-amber-200/50"> — {s.reason}</span>
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}

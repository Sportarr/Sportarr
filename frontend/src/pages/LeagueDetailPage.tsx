import { useParams, useNavigate, useLocation } from 'react-router-dom';
import { useQueries, useQuery, useMutation, useQueryClient } from '@tanstack/react-query';
import { ArrowLeftIcon, MagnifyingGlassIcon, ChevronDownIcon, ChevronRightIcon, UserIcon, ArrowPathIcon, UsersIcon, TrashIcon, FilmIcon, FolderOpenIcon, ExclamationTriangleIcon, SignalIcon, VideoCameraIcon, TagIcon, EllipsisHorizontalIcon } from '@heroicons/react/24/outline';
import { CheckCircleIcon, CheckIcon } from '@heroicons/react/24/solid';
import { useState, useEffect, useRef, useMemo } from 'react';
import apiClient from '../api/client';
import { toast } from 'sonner';
import ManualSearchModal from '../components/ManualSearchModal';
import SeasonSearchModal from '../components/SeasonSearchModal';
import AddLeagueModal from '../components/AddLeagueModal';
import EventFileDetailModal from '../components/EventFileDetailModal';
import LastSearchLine from '../components/LastSearchLine';
import { needsAttention, newestCompletion, useLatestSearches } from '../api/searchHistory';
import LeagueFilesModal from '../components/LeagueFilesModal';
import TeamAliasesModal from '../components/TeamAliasesModal';
import EventStatusBadge from '../components/EventStatusBadge';
import { getEventLifecycle } from '../utils/eventStatus';
import ManualImportModal from '../components/ManualImportModal';
import RefreshScopeModal, { type RefreshScope } from '../components/RefreshScopeModal';
import { useSearchQueueStatus, useDownloadQueue, useTasks } from '../api/hooks';
import { useUISettings } from '../hooks/useUISettings';
import { useCompactView } from '../hooks/useCompactView';
import { formatDateInTimezone, formatEventDate } from '../utils/timezone';
import { getRefetchIntervalWithBackoff } from '../utils/queryBackoff';
import { describeEmptyLeague, findLastLeagueSync, isLeagueSyncActive } from '../utils/leagueEmptyState';
import { PAGE_PADDING, BUTTON_PRIMARY, BUTTON_SECONDARY, BUTTON_SUCCESS, BUTTON_INFO, BUTTON_DESTRUCTIVE } from '../utils/designTokens';

// The three league header buttons share one grid cell each, so they stay the
// same size. A phone gets a smaller label and tighter padding rather than a
// row that runs off the card.
const HEADER_ACTION = 'w-full min-w-0 max-sm:gap-1 max-sm:px-1.5 max-sm:text-[11px]';
import { FULL_EVENT_PART, fileCountLabel, isFightingSport, isFullEventOnly, isTeamlessSport, partsValueLeavingFullEvent, usesFightingEventTypes } from '../utils/leagueSportRules';

// Type for the league prop passed to AddLeagueModal
interface ModalLeagueData {
  idLeague: string;
  strLeague: string;
  strSport: string;
  strSportFormat?: string | null;
  strCountry?: string;
  strLeagueAlternate?: string;
  strDescriptionEN?: string;
  strBadge?: string;
  strLogo?: string;
  strBanner?: string;
  strPoster?: string;
  strWebsite?: string;
  intFormedYear?: string;
}

interface MonitoredTeamInfo {
  id: number;
  leagueId: number;
  teamId: number;
  monitored: boolean;
  added: string;
  team?: {
    id: number;
    externalId?: string;
    name: string;
    shortName?: string;
    badgeUrl?: string;
  };
}

interface LeagueDetail {
  id: number;
  externalId?: string;
  name: string;
  sport: string;
  sportFormat?: string | null;
  country?: string;
  description?: string;
  monitored: boolean;
  enableDvr?: boolean;
  keepAllEvents?: boolean;
  monitorType?: string;
  qualityProfileId?: number;
  rootFolderId?: number | null;
  searchForMissingEvents?: boolean;
  searchForCutoffUnmetEvents?: boolean;
  monitoredParts?: string;
  monitoredSessionTypes?: string;
  monitoredEventTypes?: string;
  // "desc" starts at the newest event, "asc" at episode one.
  eventSortOrder?: string;
  logoUrl?: string;
  bannerUrl?: string;
  posterUrl?: string;
  website?: string;
  formedYear?: number;
  added: string;
  lastUpdate?: string;
  eventCount: number;
  monitoredEventCount: number;
  fileCount: number;
  monitoredTeams?: MonitoredTeamInfo[];
  tags?: number[];
}

interface EventFile {
  id: number;
  eventId: number;
  filePath: string;
  size: number;
  quality?: string;
  qualityScore?: number;
  customFormatScore?: number;
  codec?: string;
  source?: string;
  partName?: string;
  partNumber?: number;
  added: string;
  exists: boolean;
  originalTitle?: string;
  isParked?: boolean; // Hidden from the media server in a .sportarr-parked folder
}

// Part-level status for multi-part episodes (fighting sports)
interface PartStatus {
  partName: string;
  partNumber: number;
  monitored: boolean;
  downloaded: boolean;
  file?: EventFile;
}

/**
 * An event still. Loads lazily, because a season can hold a thousand rows and
 * every one of them asking for its picture at once is tens of megabytes the
 * reader cannot even see yet. A broken image falls back to the placeholder,
 * which used to hide itself and leave an empty slot.
 */
function EventThumb({
  src,
  className,
  iconClass,
}: {
  src?: string | null;
  className: string;
  iconClass: string;
}) {
  // Step down on failure: the small copy, then the full still, then the
  // placeholder. A hub that has no /static/thumbs route just falls through.
  const [step, setStep] = useState(0);
  // A new url deserves a fresh run at the small copy. Without this an event
  // whose art arrives later stays a placeholder, because the step counter was
  // still parked past the end of the previous url's list.
  useEffect(() => { setStep(0); }, [src]);
  const small = src?.includes('/static/images/')
    ? src.replace('/static/images/', '/static/thumbs/')
    : null;
  const sources = [small, src].filter((u): u is string => Boolean(u));
  const failed = step >= sources.length;

  if (!src || failed) {
    return (
      <div className={`${className} flex flex-shrink-0 items-center justify-center rounded bg-gray-800`}>
        <FilmIcon className={`${iconClass} text-gray-600`} />
      </div>
    );
  }

  return (
    <img
      src={sources[step]}
      alt=""
      loading="lazy"
      decoding="async"
      onError={() => setStep((previous) => previous + 1)}
      className={`${className} flex-shrink-0 rounded bg-gray-800 object-cover`}
    />
  );
}

// About a minute of three-second polls. Long enough to cover a slow first
// sync, short enough that an empty league settles instead of spinning.
const EMPTY_LEAGUE_POLLS = 20;

interface LeagueSeasonRow {
  season: string;
  eventCount: number;
  monitoredCount: number;
  fileCount: number;
  cancelledCount: number;
  firstEventDate: string;
  lastEventDate: string;
}

interface LeagueSeasonSummary {
  totalEvents: number;
  seasons: LeagueSeasonRow[];
}

interface EventDetail {
  id: number;
  externalId?: string;
  title: string;
  sport: string;
  sportFormat?: string | null;
  leagueId?: number;
  leagueName?: string;
  homeTeamId?: number;
  homeTeamName?: string;
  awayTeamId?: number;
  awayTeamName?: string;
  season?: string;
  seasonNumber?: number;
  episodeNumber?: number;
  round?: string;
  eventDate: string;
  broadcastDate?: string | null;
  venue?: string;
  location?: string;
  broadcast?: string;
  monitored: boolean;
  monitoredParts?: string;
  hasFile: boolean;
  filePath?: string;
  fileSize?: number;
  quality?: string;
  qualityProfileId?: number;
  images: string[];
  thumbUrl?: string;
  added: string;
  lastUpdate?: string;
  homeScore?: string;
  awayScore?: string;
  status?: string;
  files?: EventFile[];
  partStatuses?: PartStatus[]; // Event-specific parts (e.g., Fight Night has only Prelims + Main Card)
  eventTypeHasParts?: boolean | null; // False for event types without parts (e.g., Contender Series)
  eventTypePartNames?: string[] | null; // Part names this event type defines, in part order
}


interface QualityProfile {
  id: number;
  name: string;
}

interface DvrChannel {
  channel: {
    id: number;
    name: string;
    logoUrl?: string;
    status: string;
    detectedQuality?: string;
  };
  quality: string;
  qualityScore: number;
  isPreferred: boolean;
}

// Fuzzy matching helper - lenient matching that allows partial word matches
function fuzzyMatch(text: string, search: string): boolean {
  if (!search.trim()) return true;

  const textLower = text.toLowerCase();
  const searchLower = search.toLowerCase().trim();

  // Direct substring match (most lenient)
  if (textLower.includes(searchLower)) return true;

  // Split search into words and check if all words appear somewhere
  const searchWords = searchLower.split(/\s+/).filter(w => w.length > 0);
  if (searchWords.length === 0) return true;

  // Check if each search word is contained in the text (fuzzy word match)
  const allWordsMatch = searchWords.every(word => {
    // Allow partial word matching - if the word is at least 2 chars
    if (word.length >= 2) {
      return textLower.includes(word);
    }
    return true; // Skip single char words
  });

  if (allWordsMatch) return true;

  // Character-based fuzzy matching - check if search chars appear in order (with gaps allowed)
  let searchIndex = 0;
  for (let i = 0; i < textLower.length && searchIndex < searchLower.length; i++) {
    if (textLower[i] === searchLower[searchIndex]) {
      searchIndex++;
    }
  }
  // If we matched at least 70% of the search characters in sequence, it's a match
  return searchIndex >= searchLower.length * 0.7;
}

export default function LeagueDetailPage() {
  const { id } = useParams<{ id: string }>();
  const navigate = useNavigate();
  const location = useLocation();
  const queryClient = useQueryClient();
  const { timezone } = useUISettings();
  const compactView = useCompactView();
  const [manualSearchModal, setManualSearchModal] = useState<{ isOpen: boolean; eventId: number; eventTitle: string; part?: string; existingFiles?: EventFile[]; wholeEvent?: boolean }>({
    isOpen: false,
    eventId: 0,
    eventTitle: '',
  });
  const [fileDetailModal, setFileDetailModal] = useState<{ isOpen: boolean; eventId: number; eventTitle: string; files: EventFile[]; isFightingSport: boolean }>({
    isOpen: false,
    eventId: 0,
    eventTitle: '',
    files: [],
    isFightingSport: false,
  });
  const [showTeamAliasesModal, setShowTeamAliasesModal] = useState(false);
  const [leagueFilesModal, setLeagueFilesModal] = useState<{ isOpen: boolean; season?: string }>({
    isOpen: false,
  });
  const [seasonSearchModal, setSeasonSearchModal] = useState<{ isOpen: boolean; season: string }>({
    isOpen: false,
    season: '',
  });
  const [isEditTeamsModalOpen, setIsEditTeamsModalOpen] = useState(false);
  const [isRefreshScopeModalOpen, setIsRefreshScopeModalOpen] = useState(false);
  const [showDeleteConfirm, setShowDeleteConfirm] = useState(false);
  const [leagueMenuOpen, setLeagueMenuOpen] = useState(false);
  const [deleteLeagueFolder, setDeleteLeagueFolder] = useState(false);
  const [revealedScores, setRevealedScores] = useState<Set<number>>(new Set());
  // Move league modal state. Lives at the page level so the existing
  // page query / refetchOnSettle pattern can drive it.
  const [showMoveModal, setShowMoveModal] = useState(false);
  const [moveTargetRootId, setMoveTargetRootId] = useState<number | null>(null);
  const [moveFiles, setMoveFiles] = useState(true);
  const [isMoving, setIsMoving] = useState(false);
  const [moveError, setMoveError] = useState<string | null>(null);

  // CRITICAL: Store stable modal data in refs to prevent modal unmounting during query refetch
  // When queryClient.invalidateQueries runs, the league data might briefly become undefined,
  // which would unmount the modal BEFORE the Transition can clean up, leaving inert attributes
  const editModalDataRef = useRef<{ league: ModalLeagueData; leagueId: number } | null>(null);
  const deleteModalDataRef = useRef<{ name: string; eventCount: number } | null>(null);

  // Track which seasons are expanded (default: none - user manually expands)
  const [expandedSeasons, setExpandedSeasons] = useState<Set<string>>(new Set());

  // Deep-history leagues carry decades of catalog seasons; old ones the user
  // never touched are hidden behind a "Show all seasons" toggle (see
  // visibleSeasons below).
  const [showAllSeasons, setShowAllSeasons] = useState(false);

  // Toggle for showing cancelled / postponed events in the season list.
  // Default off because for the typical admin a cancelled game is noise -- it
  // never broadcasts, there's nothing to record, and including it inflates
  // the per-season visual scope without giving the admin anything to act on.
  // Owners who actually want to audit cancellations flip the toggle and the
  // list re-renders to include them, badged distinctly.
  const [showCancelled, setShowCancelled] = useState(false);
  // Reveals events the league's own monitoring choices hide: sessions the
  // user does not follow, and games without a followed team. Needed to find
  // a one-off event and monitor it by hand.
  // Held locally so the list reorders on click, then saved to the league so it
  // survives a reload and follows the user to another browser.
  const [sortOldestFirst, setSortOldestFirst] = useState(false);
  const [dvrChannelSearch, setDvrChannelSearch] = useState('');
  const [descriptionExpanded, setDescriptionExpanded] = useState(false);
  const [isDescClamped, setIsDescClamped] = useState(false);
  const descRef = useRef<HTMLParagraphElement>(null);

  // Fetch config to check if multi-part episodes are enabled
  const { data: config } = useQuery({
    queryKey: ['config'],
    queryFn: async () => {
      const response = await apiClient.get<{ enableMultiPartEpisodes: boolean }>('/config');
      return response.data;
    },
  });

  // Shares the footer's 3-second task poll (same query key, no extra
  // requests). While any league sync task is running — initial add
  // population, Quick Sync, Deep Sync — the league/events queries below
  // poll so new seasons and events stream onto the page as the sync
  // writes them, instead of requiring a manual page reload to see data
  // that already finished loading.
  const { data: backgroundTasks } = useTasks(10);
  const leagueSyncActive = (backgroundTasks ?? []).some(
    (t) => t.commandName === 'RefreshLeague' && (t.status === 'Running' || t.status === 'Queued')
  );

  // Fetch league details
  const { data: league, isLoading, error } = useQuery({
    queryKey: ['league', id],
    queryFn: async () => {
      const response = await apiClient.get<LeagueDetail>(`/leagues/${id}`);
      return response.data;
    },
    refetchInterval: (query) => (
      leagueSyncActive
        ? getRefetchIntervalWithBackoff(5000, query.state.fetchFailureCount)
        : false
    ),
  });

  // Adopt the league's saved order once it arrives. Keyed on the league id so
  // switching leagues picks up that league's choice.
  useEffect(() => {
    if (league) setSortOldestFirst(league.eventSortOrder === 'asc');
  }, [league?.id, league?.eventSortOrder]);

  const toggleSortOrder = async () => {
    const next = !sortOldestFirst;
    setSortOldestFirst(next);
    try {
      await apiClient.put(`/leagues/${id}`, { eventSortOrder: next ? 'asc' : 'desc' });
      queryClient.setQueryData<LeagueDetail>(['league', id], prev =>
        prev ? { ...prev, eventSortOrder: next ? 'asc' : 'desc' } : prev);
    } catch {
      // Put the switch back so it never claims a preference that was not saved.
      setSortOldestFirst(!next);
    }
  };

  useEffect(() => {
    const el = descRef.current;
    if (el && !descriptionExpanded) {
      setIsDescClamped(el.scrollHeight > el.clientHeight);
    }
  }, [league?.description, descriptionExpanded]);

  // Season summaries, not every event. The page shows collapsed seasons
  // until one is opened, and a league with thousands of events answered
  // megabytes for a list that only needs counts.
  const { data: seasonSummary, isLoading: eventsLoading, isError: seasonsFailed } = useQuery({
    queryKey: ['league-seasons', id],
    queryFn: async () => {
      const response = await apiClient.get<LeagueSeasonSummary>(
        `/leagues/${id}/seasons`);
      return response.data;
    },
    enabled: !!id,
    refetchInterval: (query) => {
      // Poll while a league sync task is active so seasons/events stream
      // onto the page as they're written. The old gate only polled while
      // the list was EMPTY, so the first season to land froze the page
      // until a manual reload even though the sync kept writing.
      if (leagueSyncActive) {
        return getRefetchIntervalWithBackoff(3000, query.state.fetchFailureCount);
      }
      // Also poll while empty, to cover the gap between page load and the
      // initial-add task appearing in the task list. Give up after a minute:
      // a league that genuinely holds no events used to poll for ever and sit
      // on "Syncing events" that would never finish.
      const data = query.state.data;
      const stillWaitingToStart = query.state.dataUpdateCount <= EMPTY_LEAGUE_POLLS;
      return (!data || data.seasons.length === 0) && stillWaitingToStart
        ? getRefetchIntervalWithBackoff(3000, query.state.fetchFailureCount)
        : false;
    },
  });

  // A new league gets about a minute for its first sync task to appear. After
  // that an empty list is an answer, not a wait. The timer restarts when the
  // user moves to another league.
  const [firstSyncGraceOver, setFirstSyncGraceOver] = useState(false);
  useEffect(() => {
    setFirstSyncGraceOver(false);
    const timer = setTimeout(() => setFirstSyncGraceOver(true), EMPTY_LEAGUE_POLLS * 3000);
    return () => clearTimeout(timer);
  }, [id]);

  // Deep link from the calendar: /leagues/:id?event=<id> expands that
  // event's season, scrolls its row into view, and pulses a highlight so
  // the click lands on the exact event instead of the top of the league.
  const [highlightedEventId, setHighlightedEventId] = useState<number | null>(null);
  const seasonRows = seasonSummary?.seasons ?? [];
  const totalEventCount = seasonSummary?.totalEvents ?? 0;

  // Events arrive a season at a time, when that season is opened. useQueries
  // keeps the hook order stable whatever is expanded.
  const expandedSeasonList = useMemo(() => [...expandedSeasons], [expandedSeasons]);
  const seasonEventQueries = useQueries({
    queries: expandedSeasonList.map((season) => ({
      queryKey: ['league-season-events', id, season],
      queryFn: async () => {
        const response = await apiClient.get<EventDetail[]>(
          `/leagues/${id}/events?season=${encodeURIComponent(season)}`);
        return response.data;
      },
      enabled: !!id,
      refetchInterval: leagueSyncActive ? 3000 : (false as const),
    })),
  });

  const eventsBySeason = useMemo(() => {
    const map: Record<string, EventDetail[]> = {};
    expandedSeasonList.forEach((season, index) => {
      map[season] = seasonEventQueries[index]?.data ?? [];
    });
    return map;
  }, [expandedSeasonList, seasonEventQueries]);

  const loadingSeasons = useMemo(() => {
    const set = new Set<string>();
    expandedSeasonList.forEach((season, index) => {
      if (seasonEventQueries[index]?.isLoading) set.add(season);
    });
    return set;
  }, [expandedSeasonList, seasonEventQueries]);

  const deepLinkedEventRef = useRef<string | null>(null);
  const deepLinkParam = new URLSearchParams(location.search).get('event');

  // The deep link names one event, so ask for that one rather than the
  // league's whole list just to learn which season holds it.
  const { data: deepLinkedEvent } = useQuery({
    queryKey: ['event', deepLinkParam],
    queryFn: async () => {
      const response = await apiClient.get<EventDetail>(`/events/${deepLinkParam}`);
      return response.data;
    },
    enabled: !!deepLinkParam,
  });

  useEffect(() => {
    const param = deepLinkParam;
    if (!param || !deepLinkedEvent) return;
    if (deepLinkedEventRef.current === param) return;
    const target = deepLinkedEvent;
    deepLinkedEventRef.current = param;

    const season = target.season || 'Unknown';
    setExpandedSeasons(prev => {
      const next = new Set(prev);
      next.add(season);
      return next;
    });

    // Old seasons with no library activity hide behind "Show all seasons"
    // (mirrors the defaultVisibleSeasons filter, which is computed after
    // the loading returns and can't be referenced from up here).
    const startYear = parseInt(season.split('-')[0]);
    const summaryRow = seasonRows.find(row => row.season === season);
    const seasonHasActivity = (summaryRow?.monitoredCount ?? 0) > 0 || (summaryRow?.fileCount ?? 0) > 0;
    if (!Number.isNaN(startYear) && startYear < new Date().getFullYear() - 5 && !seasonHasActivity) {
      setShowAllSeasons(true);
    }

    const status = target.status?.toUpperCase();
    if (status === 'CANCELLED' || status === 'CANCELED' || status === 'POSTPONED') {
      setShowCancelled(true);
    }

    setHighlightedEventId(target.id);
    const clear = window.setTimeout(() => setHighlightedEventId(null), 4000);
    return () => window.clearTimeout(clear);
  }, [deepLinkParam, deepLinkedEvent, seasonRows]);

  // Scroll only once the row exists. The season's events arrive on their own
  // query, so a fixed delay after expanding raced it and simply missed on a
  // slow fetch, with nothing to try again.
  useEffect(() => {
    if (highlightedEventId == null) return;
    let attempts = 0;
    const findRow = () => {
      const row = document.getElementById(`event-row-${highlightedEventId}`);
      if (row) {
        row.scrollIntoView({ behavior: 'smooth', block: 'center' });
        window.clearInterval(timer);
        return;
      }
      // Give up after about three seconds rather than spin for ever.
      if (++attempts > 30) window.clearInterval(timer);
    };
    const timer = window.setInterval(findRow, 100);
    findRow();
    return () => window.clearInterval(timer);
  }, [highlightedEventId]);

  // Fetch quality profiles
  const { data: qualityProfiles = [] } = useQuery({
    queryKey: ['quality-profiles'],
    queryFn: async () => {
      const response = await apiClient.get<QualityProfile[]>('/qualityprofile');
      return response.data;
    },
  });

  // Fetch root folders for the Move League modal. Same shape as
  // AddLeagueModal so the user picks from the same list.
  const { data: rootFolders = [] } = useQuery({
    queryKey: ['root-folders'],
    queryFn: async () => {
      const response = await apiClient.get<Array<{ id: number; path: string; accessible: boolean; freeSpace: number; totalSpace: number }>>('/rootfolder');
      return response.data;
    },
    staleTime: 60_000,
  });

  // Check if IPTV sources exist (to conditionally show DVR section)
  const { data: iptvSourcesExist = false } = useQuery({
    queryKey: ['iptv-sources-exist'],
    queryFn: async () => {
      const response = await apiClient.get<{ id: number }[]>('/iptv/sources');
      return Array.isArray(response.data) && response.data.length > 0;
    },
    staleTime: 60000, // Cache for 1 minute
  });

  // Fetch DVR channels for this league (only if IPTV sources exist)
  const { data: dvrChannels = [], isLoading: dvrChannelsLoading } = useQuery({
    queryKey: ['dvr-channels', id],
    queryFn: async () => {
      const response = await apiClient.get<DvrChannel[]>(`/iptv/leagues/${id}/channels-by-quality`);
      return response.data;
    },
    enabled: !!id && iptvSourcesExist,
  });

  // Memoized filtered DVR channels for instant search results
  const filteredDvrChannels = useMemo(() => {
    return dvrChannels.filter((c) => fuzzyMatch(c.channel.name, dvrChannelSearch));
  }, [dvrChannels, dvrChannelSearch]);

  // Fetch search queue and download queue status for real-time progress display
  const { data: searchQueue } = useSearchQueueStatus();

  // The last search result for each loaded event that still has no file.
  const missingEventIds = useMemo(
    () => Object.values(eventsBySeason).flat().filter((event) => !event.hasFile).map((event) => event.id),
    [eventsBySeason]);
  const { data: latestSearches } = useLatestSearches(missingEventIds, true, newestCompletion(searchQueue));

  const { data: downloadQueue } = useDownloadQueue();

  // Track locally pending searches for immediate UI feedback on rapid clicks
  const [pendingSearches, setPendingSearches] = useState<{ eventId: number; part?: string; queuedAt: number }[]>([]);

  // Loading states for league and season auto search buttons
  const [isLeagueSearching, setIsLeagueSearching] = useState(false);
  const [isScanningFiles, setIsScanningFiles] = useState(false);
  const [scanResults, setScanResults] = useState<{ id: number; title: string; filePath: string; size: number; quality?: string; suggestedEventId?: number; suggestedEventTitle?: string; suggestedLeague?: string; suggestionConfidence: number; part?: string }[] | null>(null);
  const [importModalPendingImport, setImportModalPendingImport] = useState<{ id: number; title: string; filePath: string; size: number; quality?: string; qualityScore: number; suggestedEventId?: number; suggestionConfidence: number; detected: string } | null>(null);
  const [searchingSeasons, setSearchingSeasons] = useState<Set<string>>(new Set());

  // Track previous download queue to detect completed imports
  const prevDownloadQueueRef = useRef<typeof downloadQueue>(undefined);

  // Helper to check if an event/part has a search in progress
  const getSearchStatus = useMemo(() => {
    return (eventId: number, part?: string): 'idle' | 'queued' | 'searching' => {
      // Check local pending first (immediate feedback)
      if (pendingSearches.some((p) => p.eventId === eventId && p.part === part)) {
        return 'queued';
      }
      // Check server-side queue
      if (searchQueue) {
        const matchFn = (s: { eventId: number; part: string | null }) => {
          if (s.eventId !== eventId) return false;
          if (part) return s.part === part;
          return !s.part;
        };
        if (searchQueue.activeSearches?.some(matchFn)) {
          return 'searching';
        }
        if (searchQueue.pendingSearches?.some(matchFn)) {
          return 'queued';
        }
      }
      return 'idle';
    };
  }, [pendingSearches, searchQueue]);

  // Clean up stale pending searches (older than 10 seconds or confirmed by server)
  useEffect(() => {
    const interval = setInterval(() => {
      const now = Date.now();
      setPendingSearches((prev) =>
        prev.filter((p) => {
          // Remove if older than 10 seconds
          if (now - p.queuedAt > 10000) return false;
          // Remove if server has confirmed (in pending or active)
          if (searchQueue) {
            const matchFn = (s: { eventId: number; part: string | null }) => {
              if (s.eventId !== p.eventId) return false;
              if (p.part) return s.part === p.part;
              return !s.part;
            };
            const inPending = searchQueue.pendingSearches?.some(matchFn);
            const inActive = searchQueue.activeSearches?.some(matchFn);
            if (inPending || inActive) return false;
          }
          return true;
        })
      );
    }, 1000);
    return () => clearInterval(interval);
  }, [searchQueue]);

  // Detect when imports complete and refresh event data to show quality/CF score
  useEffect(() => {
    if (!downloadQueue || !prevDownloadQueueRef.current) {
      prevDownloadQueueRef.current = downloadQueue;
      return;
    }

    const prevQueue = prevDownloadQueueRef.current;
    const currentQueue = downloadQueue;

    // Find items that were in "Imported" status (7) in prev queue but are now gone
    // OR items that just transitioned to status 7
    const completedImports = prevQueue.filter((prevItem) => {
      // Item was importing/imported and is now gone from queue
      if (prevItem.status === 6 || prevItem.status === 7) {
        const stillInQueue = currentQueue.some((curr) => curr.id === prevItem.id);
        if (!stillInQueue) return true;
      }
      return false;
    });

    // Also check for items that just became imported
    const newlyImported = currentQueue.filter((currItem) => {
      if (currItem.status === 7) {
        const prevItem = prevQueue.find((p) => p.id === currItem.id);
        // Was not imported before, or didn't exist
        if (!prevItem || prevItem.status !== 7) return true;
      }
      return false;
    });

    const allCompleted = [...completedImports, ...newlyImported];

    // If any imports completed for events in this league, refresh the event data
    if (allCompleted.length > 0 && id) {
      // Delay slightly to ensure backend has updated
      setTimeout(() => {
        queryClient.refetchQueries({ queryKey: ['league-season-events', id] });
        queryClient.refetchQueries({ queryKey: ['league-seasons', id] });
        queryClient.refetchQueries({ queryKey: ['league', id] });
      }, 500);
    }

    prevDownloadQueueRef.current = downloadQueue;
  }, [downloadQueue, id, queryClient]);

  // Toggle event monitoring
  const toggleMonitorMutation = useMutation({
    mutationFn: async ({ eventId, monitored, monitoredParts }: { eventId: number; monitored: boolean; monitoredParts?: string | null }) => {
      // When monitoring is toggled, also update parts:
      // - If monitored ON: Use league default parts
      // - If monitored OFF: Clear all parts (null)
      const response = await apiClient.put(`/events/${eventId}`, {
        monitored,
        monitoredParts: monitored ? monitoredParts : null
      });
      return response.data;
    },
    onSuccess: (updated, { eventId, monitored }) => {
      // Patch only the toggled event in the cache instead of refetching the
      // whole league-events list. On leagues with tens of thousands of events
      // a full refetch + re-render took 15-20s per click (#148); a targeted
      // cache update is instant.
      // The list is cached per 'show every event' state, so an exact two-part
      // key matches no cached query and the toggle only appears after a
      // refresh. setQueriesData matches by prefix and patches every variant.
      queryClient.setQueriesData<EventDetail[]>({ queryKey: ['league-season-events', id] }, (prev) =>
        prev?.map((e) =>
          e.id === eventId
            ? { ...e, monitored, monitoredParts: monitored ? (updated?.monitoredParts ?? e.monitoredParts) : undefined }
            : e
        )
      );
      // Keep the league header's monitored count in sync without refetching
      // every event for the league.
      queryClient.setQueryData<LeagueDetail>(['league', id], (prev) =>
        prev
          ? { ...prev, monitoredEventCount: Math.max(0, (prev.monitoredEventCount ?? 0) + (monitored ? 1 : -1)) }
          : prev
      );
      // The season row shows its own monitored count. Patching only the event
      // list left that header stale until the page was reloaded, and a season
      // toggled while collapsed never corrected itself at all. The summary is
      // small, so refetching it is cheaper than mirroring the count by hand.
      queryClient.invalidateQueries({ queryKey: ['league-seasons', id] });
      // Refresh the leagues-list stats in the background; don't block the click.
      queryClient.invalidateQueries({ queryKey: ['leagues'] });
      toast.success('Event updated');
    },
    onError: () => {
      toast.error('Failed to update event');
    },
  });

  // Update event quality profile
  const updateQualityMutation = useMutation({
    mutationFn: async ({ eventId, qualityProfileId }: { eventId: number; qualityProfileId: number | null }) => {
      const response = await apiClient.put(`/events/${eventId}`, { qualityProfileId });
      return response.data;
    },
    onSuccess: (_updated, { eventId, qualityProfileId }) => {
      // Same as the monitor toggle: patch the single event rather than
      // refetching every event in the league (#148).
      queryClient.setQueriesData<EventDetail[]>({ queryKey: ['league-season-events', id] }, (prev) =>
        prev?.map((e) =>
          e.id === eventId ? { ...e, qualityProfileId: qualityProfileId ?? undefined } : e
        )
      );
      toast.success('Quality profile updated');
    },
    onError: () => {
      toast.error('Failed to update quality profile');
    },
  });

  // Set preferred DVR channel for this league
  const setPreferredChannelMutation = useMutation({
    mutationFn: async (channelId: number | null) => {
      const response = await apiClient.post(`/iptv/leagues/${id}/preferred-channel`, { channelId });
      return response.data;
    },
    onSuccess: async (data) => {
      await queryClient.refetchQueries({ queryKey: ['dvr-channels', id] });
      toast.success(data.message || 'Preferred channel updated');
    },
    onError: () => {
      toast.error('Failed to update preferred channel');
    },
  });

  // Toggle automatic DVR scheduling for this league (independent from monitored)
  const toggleLeagueDvrMutation = useMutation({
    mutationFn: async (enableDvr: boolean) => {
      const response = await apiClient.put(`/leagues/${id}`, { enableDvr });
      return response.data;
    },
    onSuccess: async () => {
      await queryClient.refetchQueries({ queryKey: ['league', id] });
      toast.success('League DVR scheduling updated');
    },
    onError: () => {
      toast.error('Failed to update league DVR scheduling');
    },
  });

  // Toggle league monitoring (monitors/unmonitors all events based on league settings)
  const toggleLeagueMonitorMutation = useMutation({
    mutationFn: async (monitored: boolean) => {
      const response = await apiClient.put(`/leagues/${id}`, { monitored });
      return response.data;
    },
    onSuccess: async () => {
      // Refetch all relevant data - backend updates all events when league monitored status changes
      await queryClient.refetchQueries({ queryKey: ['league', id] });
      await queryClient.refetchQueries({ queryKey: ['league-season-events', id] });
      await queryClient.refetchQueries({ queryKey: ['league-seasons', id] }); // Events are updated by backend
      await queryClient.refetchQueries({ queryKey: ['leagues'] });
      toast.success('League monitoring updated');
    },
    onError: () => {
      toast.error('Failed to update league monitoring');
    },
  });

  // Update league settings (monitor type, quality profile, search options, monitored parts, session types, event types)
  const updateLeagueSettingsMutation = useMutation({
    mutationFn: async (settings: {
      monitorType?: string;
      qualityProfileId?: number | null;
      searchForMissingEvents?: boolean;
      searchForCutoffUnmetEvents?: boolean;
      monitoredParts?: string | null;
      applyMonitoredPartsToEvents?: boolean;
      monitoredSessionTypes?: string | null;
      monitoredEventTypes?: string | null;
      monitoredTeamIds?: string[];
      tags?: number[];
      searchQueryTemplate?: string | null;
      monitorFinals?: boolean;
      specialEventsMonitorType?: string;
      monitorPlayoffs?: boolean;
      monitorPreseason?: boolean;
      finalTeamMode?: string;
      playoffTeamMode?: string;
      preseasonTeamMode?: string;
      retentionDays?: number;
      allowHighlights?: boolean;
      sessionTypeQualityProfiles?: string | null;
      keepAllEvents?: boolean;
      monitoredFacets?: string | null;
      sessionTypeRetentionDays?: string | null;
      automaticMissingEnabled?: boolean;
      automaticMissingMaxAgeDays?: number;
      automaticUpgradeEnabled?: boolean;
      automaticUpgradeMaxAgeDays?: number;
      priority?: number;
    }) => {
      const sport = league?.sport ?? '';
      const name = league?.name ?? '';
      // Fighting leagues that monitor by event type (UFC, WWE, ONE) hide the team
      // picker, so they must be treated as teamless when computing `monitored` —
      // otherwise an empty monitoredTeamIds array forces the league off and
      // overrides the user's event-type selection.
      const treatAsTeamless = sport ? (isTeamlessSport(sport, name, league?.sportFormat) || usesFightingEventTypes(sport, name)) : false;

      // Build the payload - only include monitored if monitoredTeamIds was explicitly provided
      // This prevents inline settings changes (like monitorType dropdown) from accidentally
      // resetting the monitored status
      const payload: Record<string, unknown> = { ...settings };
      delete payload.monitoredTeamIds; // Remove from settings payload - handled separately

      // Only recalculate monitored if monitoredTeamIds was explicitly provided (from edit modal)
      if (settings.monitoredTeamIds !== undefined) {
        payload.monitored = treatAsTeamless ? true : (settings.monitoredTeamIds.length > 0);
      }

      // Update league settings
      const response = await apiClient.put(`/leagues/${id}`, payload);

      // Update monitored teams (skip for leagues without team selection)
      if (!treatAsTeamless && settings.monitoredTeamIds !== undefined) {
        await apiClient.put(`/leagues/${id}/teams`, {
          monitoredTeamIds: settings.monitoredTeamIds.length > 0 ? settings.monitoredTeamIds : null,
        });
      }

      return response.data;
    },
    onSuccess: async (_data, variables) => {
      // Use refetchQueries to immediately fetch fresh data before closing modal
      // This ensures UI shows updated part statuses without requiring page refresh
      await queryClient.refetchQueries({ queryKey: ['league', id] });
      await queryClient.refetchQueries({ queryKey: ['league-season-events', id] });
      await queryClient.refetchQueries({ queryKey: ['league-seasons', id] });
      await queryClient.refetchQueries({ queryKey: ['leagues'] });

      // Close modal if this was triggered from the edit modal (team changes)
      if (variables.monitoredTeamIds !== undefined) {
        closeEditModal();
        toast.success('League settings updated');
      }
    },
    onError: () => {
      toast.error('Failed to update league settings');
      queryClient.invalidateQueries({ queryKey: ['league', id] });
    },
  });

  // Delete league
  const deleteLeagueMutation = useMutation({
    mutationFn: async (deleteFiles: boolean) => {
      const response = await apiClient.delete(`/leagues/${id}`, {
        params: { deleteFiles }
      });
      return response.data;
    },
    onSuccess: async () => {
      toast.success('League deleted successfully');
      // Invalidate queries before navigating to ensure /leagues page is updated
      await queryClient.invalidateQueries({ queryKey: ['leagues'] });
      navigate('/leagues');
    },
    onError: (error: any) => {
      const errorMessage = error.response?.data?.error || 'Failed to delete league';
      toast.error(errorMessage);
    },
  });


  // Update event monitored parts (for fighting sports multi-part episodes)
  const updateEventPartsMutation = useMutation({
    mutationFn: async ({ eventId, monitoredParts, restorePrevious }: { eventId: number; monitoredParts: string | null; restorePrevious?: boolean }) => {
      const response = await apiClient.put(`/events/${eventId}/parts`, { monitoredParts, restorePrevious });
      return response.data;
    },
    onSuccess: async () => {
      // Use refetchQueries for immediate UI update of part status checkboxes
      await queryClient.refetchQueries({ queryKey: ['league-season-events', id] });
      await queryClient.refetchQueries({ queryKey: ['league-seasons', id] });
      await queryClient.refetchQueries({ queryKey: ['league', id] });
      toast.success('Event parts updated');
    },
    onError: () => {
      toast.error('Failed to update event parts');
    },
  });

  // Delete a specific file for an event (for part files)
  const deleteEventFileMutation = useMutation({
    mutationFn: async ({ eventId, fileId }: { eventId: number; fileId: number }) => {
      const response = await apiClient.delete(`/events/${eventId}/files/${fileId}`);
      return response.data;
    },
    onSuccess: async (data) => {
      await queryClient.refetchQueries({ queryKey: ['league-season-events', id] });
      await queryClient.refetchQueries({ queryKey: ['league-seasons', id] });
      await queryClient.refetchQueries({ queryKey: ['league', id] });
      await queryClient.refetchQueries({ queryKey: ['leagues'] });
      toast.success(data.message || 'File deleted');
    },
    onError: (error: any) => {
      toast.error(error.response?.data?.detail || 'Failed to delete file');
    },
  });

  // Toggle season monitoring (bulk update all events in a season)
  const toggleSeasonMutation = useMutation({
    mutationFn: async ({ leagueId, season, monitored }: { leagueId: number; season: string; monitored: boolean }) => {
      const response = await apiClient.put(`/leagues/${leagueId}/seasons/${season}/toggle`, { monitored });
      return response.data;
    },
    onSuccess: async (data) => {
      // Use refetchQueries for immediate UI update
      await queryClient.refetchQueries({ queryKey: ['league-season-events', id] });
      await queryClient.refetchQueries({ queryKey: ['league-seasons', id] });
      await queryClient.refetchQueries({ queryKey: ['league', id] });
      toast.success(data.message || 'Season monitoring updated');
    },
    onError: () => {
      toast.error('Failed to toggle season monitoring');
    },
  });


  const handleEditLeagueSettings = (
    league: any,
    monitoredTeamIds: string[],
    monitorType: string,
    qualityProfileId: number | null,
    searchForMissingEvents: boolean,
    searchForCutoffUnmetEvents: boolean,
    monitoredParts: string | null,
    applyMonitoredPartsToEvents: boolean,
    monitoredSessionTypes: string | null,
    monitoredEventTypes: string | null,
    searchQueryTemplate: string | null,
    tags: number[],
    // Edit modal hides the root-folder picker (changing root requires
    // moving files; that's the move-league flow scheduled for the next
    // phase). Param is accepted to keep the modal's onAdd signature
    // stable but ignored here.
    _rootFolderId: number | null,
    monitorFinals: boolean,
    specialEventsMonitorType: string,
    monitorPlayoffs: boolean,
    monitorPreseason: boolean,
    finalTeamMode: string,
    playoffTeamMode: string,
    preseasonTeamMode: string,
    retentionDays: number,
    allowHighlights: boolean,
    sessionTypeQualityProfiles: string | null,
    _enableDvr?: boolean,
    keepAllEvents?: boolean,
    monitoredFacets?: string | null,
    sessionTypeRetentionDays?: string | null,
    automaticMissingEnabled?: boolean,
    automaticMissingMaxAgeDays?: number,
    automaticUpgradeEnabled?: boolean,
    automaticUpgradeMaxAgeDays?: number,
    priority?: number,
  ) => {
    void _rootFolderId;
    void league;
    void _enableDvr;
    updateLeagueSettingsMutation.mutate({
      monitoredTeamIds,
      monitorType,
      qualityProfileId,
      searchForMissingEvents,
      searchForCutoffUnmetEvents,
      monitoredParts,
      applyMonitoredPartsToEvents,
      monitoredSessionTypes,
      monitoredEventTypes,
      searchQueryTemplate,
      tags,
      monitorFinals,
      specialEventsMonitorType,
      monitorPlayoffs,
      monitorPreseason,
      finalTeamMode,
      playoffTeamMode,
      preseasonTeamMode,
      retentionDays,
      allowHighlights,
      sessionTypeQualityProfiles,
      keepAllEvents,
      monitoredFacets,
      sessionTypeRetentionDays,
      automaticMissingEnabled,
      automaticMissingMaxAgeDays,
      automaticUpgradeEnabled,
      automaticUpgradeMaxAgeDays,
      priority,
    });
  };

  // Helper to open edit modal with stable data stored in ref
  // This prevents modal unmounting when query data changes during refetch
  const openEditModal = () => {
    if (league && league.externalId) {
      editModalDataRef.current = {
        league: {
          idLeague: league.externalId,
          strLeague: league.name,
          strSport: league.sport,
          strSportFormat: league.sportFormat,
          strCountry: league.country,
          strLeagueAlternate: undefined,
          strDescriptionEN: league.description,
          strBadge: league.logoUrl,
          strLogo: league.logoUrl,
          strBanner: league.bannerUrl,
          strPoster: league.posterUrl,
          strWebsite: league.website,
          intFormedYear: league.formedYear?.toString(),
        },
        leagueId: league.id,
      };
      setIsEditTeamsModalOpen(true);
    }
  };

  // Helper to close edit modal and clean up ref
  const closeEditModal = () => {
    setIsEditTeamsModalOpen(false);
    // Clear ref after modal transition completes
    setTimeout(() => {
      editModalDataRef.current = null;
    }, 300);
  };

  // Helper to open delete confirmation with stable data
  // Everything the header used to show as its own button. Delete is not here:
  // it sits below a divider in its own destructive styling, so it cannot be
  // hit while reaching for Move.
  const openDeleteConfirm = () => {
    if (league) {
      deleteModalDataRef.current = {
        name: league.name,
        eventCount: league.eventCount,
      };
      setShowDeleteConfirm(true);
    }
  };

  // Helper to close delete confirmation and clean up ref
  const closeDeleteConfirm = () => {
    setShowDeleteConfirm(false);
    setDeleteLeagueFolder(false);
    setTimeout(() => {
      deleteModalDataRef.current = null;
    }, 300);
  };

  // Move League: PUT /api/leagues/{id}/move with the picked rootFolderId
  // and the moveFiles flag. The endpoint either succeeds (200), reports a
  // conflict on collision (409), or surfaces a 4xx with a message we just
  // forward to the user.
  const openMoveModal = () => {
    if (!league) return;
    setMoveError(null);
    setMoveFiles(true);
    setMoveTargetRootId(
      // Prefer the league's current binding so the dropdown opens on the
      // existing folder; otherwise default to the first accessible root.
      league.rootFolderId
        ?? rootFolders.find((rf) => rf.accessible)?.id
        ?? null
    );
    setShowMoveModal(true);
  };

  const closeMoveModal = () => {
    if (isMoving) return;
    setShowMoveModal(false);
    setMoveError(null);
  };

  const submitMove = async () => {
    if (!league || moveTargetRootId == null) return;
    setIsMoving(true);
    setMoveError(null);
    try {
      const response = await apiClient.put(`/leagues/${league.id}/move`, {
        rootFolderId: moveTargetRootId,
        moveFiles,
      });
      const data = response.data as { filesMoved?: number; oldPath?: string; newPath?: string };
      const moved = data?.filesMoved ?? 0;
      toast.success(
        moved > 0
          ? `Moved ${moved} file${moved === 1 ? '' : 's'} → ${data.newPath ?? 'new root folder'}`
          : 'League root folder updated.'
      );
      setShowMoveModal(false);
      await queryClient.invalidateQueries({ queryKey: ['league', id] });
      await queryClient.invalidateQueries({ queryKey: ['root-folders'] });
    } catch (err: unknown) {
      const error = err as { response?: { data?: { error?: string } } };
      setMoveError(error?.response?.data?.error ?? 'Move failed. Check the server logs for details.');
    } finally {
      setIsMoving(false);
    }
  };

  // Reorganize-and-move: when the regular move was rejected because
  // the league's files live under multiple root folders, the user can
  // run this action to consolidate every file under the picked target
  // root before the move proceeds. The backend also updates the
  // league's root binding, so afterwards the league is fully on the
  // target root with no follow-up needed.
  const submitReorganize = async () => {
    if (!league || moveTargetRootId == null) return;
    setIsMoving(true);
    setMoveError(null);
    try {
      const response = await apiClient.post(`/leagues/${league.id}/reorganize`, {
        rootFolderId: moveTargetRootId,
      });
      const data = response.data as { filesMoved?: number; newPath?: string; message?: string };
      const moved = data?.filesMoved ?? 0;
      toast.success(
        moved > 0
          ? `Reorganized ${moved} file${moved === 1 ? '' : 's'} → ${data.newPath ?? 'target root'}`
          : data?.message ?? 'League root folder updated.'
      );
      setShowMoveModal(false);
      await queryClient.invalidateQueries({ queryKey: ['league', id] });
      await queryClient.invalidateQueries({ queryKey: ['root-folders'] });
    } catch (err: unknown) {
      const error = err as { response?: { data?: { error?: string } } };
      setMoveError(error?.response?.data?.error ?? 'Reorganize failed. Check the server logs for details.');
    } finally {
      setIsMoving(false);
    }
  };

  // Show the "Reorganize and move" button when the most recent move
  // attempt was blocked because files span multiple root folders.
  // We match on the marker phrase from the backend message rather
  // than wiring a separate status code, which keeps the contract
  // permissive for future error wording tweaks.
  const canReorganize = !!moveError && /spread across multiple root folders/i.test(moveError);

  const handleManualSearch = (eventId: number, eventTitle: string, part?: string, existingFiles?: EventFile[], wholeEvent = false) => {
    setManualSearchModal({
      isOpen: true,
      eventId,
      eventTitle,
      part,
      existingFiles,
      wholeEvent,
    });
  };

  const handleAutomaticSearch = async (eventId: number, eventTitle: string, qualityProfileId?: number, part?: string) => {
    const status = getSearchStatus(eventId, part);

    // If already searching or queued, show feedback but don't re-queue
    if (status === 'searching') {
      toast.info('Search in progress', {
        description: `Already searching for "${eventTitle}"${part ? ` (${part})` : ''}`,
      });
      return;
    }

    if (status === 'queued') {
      toast.info('Search already queued', {
        description: `"${eventTitle}"${part ? ` (${part})` : ''} is waiting in queue`,
      });
      return;
    }

    // Add to local pending immediately for instant UI feedback
    setPendingSearches((prev) => [...prev, { eventId, part, queuedAt: Date.now() }]);

    try {
      // Status shown in sidebar FooterStatusBar - no need for toast here
      const response = await apiClient.post(`/event/${eventId}/automatic-search`, { qualityProfileId, part });

      if (!response.data.success) {
        // Remove from local pending on error
        setPendingSearches((prev) => prev.filter((p) => !(p.eventId === eventId && p.part === part)));
        toast.error('Automatic search failed', {
          description: response.data.message || 'Failed to queue automatic search',
        });
      }
      // Success - local pending will be cleaned up when server confirms
    } catch (error) {
      // Remove from local pending on error
      setPendingSearches((prev) => prev.filter((p) => !(p.eventId === eventId && p.part === part)));
      console.error('Automatic search error:', error);
      toast.error('Automatic search failed', {
        description: 'Failed to start automatic search. Please try again.',
      });
    }
  };

  const handleLeagueAutomaticSearch = async () => {
    if (!id || isLeagueSearching) return;

    setIsLeagueSearching(true);
    try {
      // Status shown in sidebar FooterStatusBar - no need for toast here
      const response = await apiClient.post(`/league/${id}/automatic-search`);

      if (response.data.success) {
        // Refresh league data to update counts
        queryClient.invalidateQueries({ queryKey: ['league', id] });
      } else {
        toast.error('League search failed', {
          description: response.data.message || 'Failed to queue league search',
        });
      }
    } catch (error) {
      console.error('League search error:', error);
      toast.error('League search failed', {
        description: 'Failed to start league search. Please try again.',
      });
    } finally {
      setIsLeagueSearching(false);
    }
  };

  const handleScanFiles = async () => {
    if (!id) return;
    setIsScanningFiles(true);
    try {
      const response = await apiClient.post(`/leagues/${id}/scan`);
      const data = response.data;
      if (data.discoveredCount > 0) {
        setScanResults(data.files);
        toast.success(`Found ${data.discoveredCount} new file${data.discoveredCount !== 1 ? 's' : ''}`);
      } else {
        toast.info('No new files found in league folder');
      }
    } catch (err: unknown) {
      const error = err as { response?: { data?: { error?: string } } };
      toast.error(error?.response?.data?.error || 'Failed to scan files');
    } finally {
      setIsScanningFiles(false);
    }
  };

  const leagueMenuActions = [
    {
      key: 'sync',
      label: 'Sync',
      icon: ArrowPathIcon,
      onSelect: () => setIsRefreshScopeModalOpen(true),
      hint: 'Sync events from Sportarr API',
    },
    {
      key: 'scan',
      label: isScanningFiles ? 'Scanning...' : 'Scan Files',
      icon: FolderOpenIcon,
      onSelect: handleScanFiles,
      disabled: isScanningFiles,
      hint: 'Scan root folders for new files',
    },
    ...(league && league.fileCount > 0
      ? [{
          key: 'files',
          label: `All Files (${league.fileCount})`,
          icon: FolderOpenIcon,
          onSelect: () => setLeagueFilesModal({ isOpen: true }),
          hint: 'View all downloaded files for this league',
        }]
      : []),
    {
      key: 'edit',
      label: 'Edit',
      icon: UsersIcon,
      onSelect: openEditModal,
      hint: 'Edit monitored teams and monitoring settings',
    },
    {
      key: 'aliases',
      label: 'Aliases',
      icon: TagIcon,
      onSelect: () => setShowTeamAliasesModal(true),
      hint: 'Add the team names your release groups use so releases match and download automatically',
    },
    {
      key: 'move',
      label: 'Move',
      icon: FolderOpenIcon,
      onSelect: openMoveModal,
      disabled: rootFolders.length === 0,
      hint: "Move this league's media folder to a different root folder",
    },
  ];

  const handleSeasonSearch = async (season: string) => {
    if (!league?.id || searchingSeasons.has(season)) return;

    setSearchingSeasons(prev => new Set(prev).add(season));
    try {
      const response = await apiClient.post(`/leagues/${league.id}/seasons/${season}/automatic-search`);

      if (response.data.success) {
        toast.success('Season search queued', {
          description: response.data.message || `Queued searches for all monitored events in ${season}`
        });
        // Refetch for immediate UI update
        await queryClient.refetchQueries({ queryKey: ['league-season-events', id] });
      await queryClient.refetchQueries({ queryKey: ['league-seasons', id] });
        await queryClient.refetchQueries({ queryKey: ['league', id] });
      } else {
        toast.error('Season search failed', {
          description: response.data.message || 'Failed to queue season search'
        });
      }
    } catch (error) {
      console.error('Season search error:', error);
      toast.error('Season search failed', {
        description: 'Failed to start season search. Please try again.'
      });
    } finally {
      setSearchingSeasons(prev => {
        const next = new Set(prev);
        next.delete(season);
        return next;
      });
    }
  };

  const handleRefreshEvents = async (scope: RefreshScope = 'current') => {
    if (!id) return;
    setIsRefreshScopeModalOpen(false);

    try {
      // Refresh runs as a background task now — the endpoint returns
      // a queued task id, and FooterStatusBar (bottom-left) tracks it
      // through to completion. Toast just acknowledges the queue;
      // detailed per-season progress lives on the task row and the
      // footer renders it.
      const response = await apiClient.post(`/leagues/${id}/refresh-events`, { scope });

      if (response.data.queued) {
        const scopeLabel = scope === 'full' ? 'Deep Sync (all seasons)' : 'Quick Sync';
        toast.info('Sync queued', {
          description: `${league?.name}: ${scopeLabel}. Progress in the status bar (bottom-left).`,
        });

        // Invalidate eagerly so once the task finishes the page picks up
        // the new data. The polling on /api/task will trigger a re-render
        // of the footer; this just makes sure the cached league data
        // gets retried.
        queryClient.invalidateQueries({ queryKey: ['league', id] });
        queryClient.invalidateQueries({ queryKey: ['league-season-events', id] });
            queryClient.invalidateQueries({ queryKey: ['league-seasons', id] });
        queryClient.invalidateQueries({ queryKey: ['leagues'] });
      } else {
        toast.error('Failed to queue sync', {
          description: response.data.message || 'Could not queue refresh task',
        });
      }
    } catch (error: unknown) {
      // 429 cooldown gate from the backend — surface the retry-after.
      const axiosErr = error as { response?: { status?: number; data?: { error?: string; retryAfterSeconds?: number } } };
      if (axiosErr.response?.status === 429) {
        toast.warning('Sync on cooldown', {
          description: axiosErr.response.data?.error || 'Try again shortly.',
        });
      } else {
        console.error('Refresh events error:', error);
        toast.error('Failed to queue sync', {
          description: 'An error occurred while queueing the refresh task.',
        });
      }
    }
  };

  if (isLoading) {
    return (
      <div className="flex items-center justify-center min-h-screen">
        <div className="animate-spin rounded-full h-12 w-12 border-b-2 border-red-600"></div>
      </div>
    );
  }

  if (error || !league) {
    return (
      <div className={PAGE_PADDING}>
        <button
          onClick={() => navigate('/leagues')}
          className="flex items-center gap-2 text-gray-400 hover:text-white mb-4 transition-colors"
        >
          <ArrowLeftIcon className="w-5 h-5" />
          Back to Leagues
        </button>
        <div className="text-center py-12">
          <p className="text-red-500 text-xl mb-4">League not found</p>
          <button
            onClick={() => navigate('/leagues')}
            className="px-4 py-2 bg-red-600 text-white rounded-lg hover:bg-red-700"
          >
            Go to Leagues
          </button>
        </div>
      </div>
    );
  }

  // Group events by season. Cancelled / postponed events are filtered out
  // when the showCancelled toggle is off (default). The hub already excludes
  // cancelled rows from the Plex episode-number sequence so the numbering
  // stays correct whether the toggle is on or off -- this filter only
  // controls the visual list.
  const isHiddenStatus = (status: string | null | undefined): boolean => {
    if (showCancelled) return false;
    const s = (status || '').toUpperCase();
    return s === 'CANCELLED' || s === 'CANCELED' || s === 'POSTPONED';
  };
  const groupedEvents = Object.values(eventsBySeason).flat().reduce((acc, event) => {
    if (isHiddenStatus(event.status)) return acc;
    const season = event.season || 'Unknown';
    if (!acc[season]) {
      acc[season] = [];
    }
    acc[season].push(event);
    return acc;
  }, {} as Record<string, EventDetail[]>);

  // Sort events within each season by DATE descending (newest first), with
  // episode number only as a same-date tiebreaker. This matches the
  // sportarr-hub browse page: events sit in chronological order regardless of
  // whether they carry an episode number, so postponed / cancelled events
  // (which have no episode number) are interleaved at their real date instead
  // of being dumped at the bottom below episode 1.
  //
  // The league can flip this to ascending, which starts the list at episode
  // one and reads down to the newest. Only the direction changes: date stays
  // the key, so a postponed game still lands on the day it was played.
  Object.keys(groupedEvents).forEach(season => {
    groupedEvents[season].sort((a, b) => {
      const dateB = new Date(b.eventDate).getTime();
      const dateA = new Date(a.eventDate).getTime();
      if (dateB !== dateA) return sortOldestFirst ? dateA - dateB : dateB - dateA;
      // Same date: episode number as a stable tiebreaker, same direction.
      const epA = a.episodeNumber ?? 0;
      const epB = b.episodeNumber ?? 0;
      return sortOldestFirst ? epA - epB : epB - epA;
    });
  });

  // Sort seasons newest first. The list comes from the summary, so every
  // season is listed whether or not its events have been loaded yet.
  const sortedSeasons = seasonRows.map(row => row.season).sort((a, b) => {
    // Handle 'Unknown' season
    if (a === 'Unknown') return 1;
    if (b === 'Unknown') return -1;
    // Sort numerically for years (handle multi-year seasons like "2024-2025")
    const yearA = parseInt(a.split('-')[0]);
    const yearB = parseInt(b.split('-')[0]);
    return yearB - yearA;
  });

  // Declutter deep-history leagues: hide old seasons the user never touched.
  // A season stays visible by default when any of these hold:
  // - it's one of the 5 newest (a league whose last season is years old still
  //   shows something)
  // - it started within the last 5 years
  // - it contains files or monitored events (hiding those would read as data
  //   loss)
  // - it's the 'Unknown' bucket (only present when it has events)
  // Everything else sits behind the "Show all seasons" toggle.
  const currentYear = new Date().getFullYear();
  const defaultVisibleSeasons = sortedSeasons.filter((season, index) => {
    if (season === 'Unknown') return true;
    if (index < 5) return true;
    const startYear = parseInt(season.split('-')[0]);
    if (!Number.isNaN(startYear) && startYear >= currentYear - 5) return true;
    const row = seasonRows.find(r => r.season === season);
    return (row?.monitoredCount ?? 0) > 0 || (row?.fileCount ?? 0) > 0;
  });
  const hiddenSeasonCount = sortedSeasons.length - defaultVisibleSeasons.length;
  const visibleSeasons = showAllSeasons ? sortedSeasons : defaultVisibleSeasons;

  // Toggle season expansion
  const toggleSeason = (season: string) => {
    setExpandedSeasons(prev => {
      const newSet = new Set(prev);
      if (newSet.has(season)) {
        newSet.delete(season);
      } else {
        newSet.add(season);
      }
      return newSet;
    });
  };

  // Helper to format file size
  const formatFileSize = (bytes: number): string => {
    if (bytes === 0) return '0 B';
    const k = 1024;
    const sizes = ['B', 'KB', 'MB', 'GB', 'TB'];
    const i = Math.floor(Math.log(bytes) / Math.log(k));
    return parseFloat((bytes / Math.pow(k, i)).toFixed(1)) + ' ' + sizes[i];
  };

  // Multi-part episode segments for Fighting sports
  // Fallback parts if event doesn't have partStatuses (backward compatibility)
  const defaultFightCardParts: { name: string; label: string }[] = [
    { name: 'Early Prelims', label: 'Early Prelims' },
    { name: 'Prelims', label: 'Prelims' },
    { name: 'Main Card', label: 'Main Card' },
    { name: 'Post Show', label: 'Post Show' },
  ];

  // Get parts for an event - uses event-specific partStatuses from API (which is event-type-aware)
  // e.g., Fight Night events only get Prelims + Main Card, PPV gets all 4 parts
  // DWCS/Contender Series: partStatuses is an empty array (no multi-part)
  // C# nullable serialization can hand us `null` (not `undefined`) when the
  // event hasn't had its parts computed yet (new ingests, sport-mapping
  // gaps, etc.); guarding only on `!== undefined` let null slip through
  // and crashed the season-expand render with "Cannot read properties of
  // null (reading 'length')". Both helpers now treat null and undefined
  // the same way — fall back to the default parts list.
  const getEventParts = (event: EventDetail): { name: string; label: string }[] => {
    if (event.partStatuses != null) {
      return event.partStatuses.map((ps: PartStatus) => ({ name: ps.partName, label: ps.partName }));
    }
    return defaultFightCardParts;
  };

  // Check if event uses multi-part episodes
  // Returns false for DWCS/Contender Series (partStatuses is empty array)
  const eventHasMultiPart = (event: EventDetail): boolean => {
    if (event.partStatuses != null && event.partStatuses.length === 0) {
      return false;
    }
    return true;
  };

  // An event set to Full Event keeps one file. It shows like an event with no
  // parts, plus a toggle to go back to parts.
  const isFullEventEvent = (event: EventDetail): boolean =>
    !!config?.enableMultiPartEpisodes && isFightingSport(event.sport) &&
    isFullEventOnly(event.monitoredParts ?? league?.monitoredParts);

  // Part rows show only for a multi-part event that is not set to Full Event.
  const eventShowsParts = (event: EventDetail): boolean =>
    !!config?.enableMultiPartEpisodes && isFightingSport(event.sport) &&
    eventHasMultiPart(event) && !isFullEventEvent(event);

  // The switch back to parts shows only when the event type has parts.
  const showsFullEventToggle = (event: EventDetail): boolean =>
    isFullEventEvent(event) && event.eventTypeHasParts !== false;

  const setFullEvent = (event: EventDetail, fullEvent: boolean) => {
    updateEventPartsMutation.mutate({
      eventId: event.id,
      // The server restores the earlier parts. This value applies only when none are kept.
      monitoredParts: fullEvent ? FULL_EVENT_PART : partsValueLeavingFullEvent(league?.monitoredParts, event.sport, event.eventTypePartNames),
      restorePrevious: !fullEvent,
    });
  };

  // Helper to extract resolution from a quality string (e.g., "1080p WEB h264" -> "1080p")
  const extractResolution = (quality: string | undefined | null): string | null => {
    if (!quality) return null;
    const match = quality.match(/\b(2160p|1080p|720p|480p|360p)\b/i);
    return match ? match[1].toLowerCase() : null;
  };

  // Helper to check for part file mismatches (quality/codec/source consistency)
  const getPartMismatchWarnings = (files: EventFile[] | undefined): string[] => {
    if (!files || files.length < 2) return [];

    const existingFiles = files.filter(f => f.exists && f.partName);
    if (existingFiles.length < 2) return [];

    const warnings: string[] = [];
    const firstFile = existingFiles[0];
    const firstResolution = extractResolution(firstFile.quality);

    // Check each subsequent file against the first one
    for (let i = 1; i < existingFiles.length; i++) {
      const file = existingFiles[i];
      const fileResolution = extractResolution(file.quality);

      // Check resolution mismatch (extracted from quality string)
      if (firstResolution && fileResolution && firstResolution !== fileResolution) {
        warnings.push(`Resolution mismatch: ${firstFile.partName} (${firstResolution}) vs ${file.partName} (${fileResolution})`);
      }

      // Check codec mismatch
      if (firstFile.codec && file.codec && firstFile.codec !== file.codec) {
        warnings.push(`Codec mismatch: ${firstFile.partName} (${firstFile.codec}) vs ${file.partName} (${file.codec})`);
      }

      // Check source mismatch
      if (firstFile.source && file.source && firstFile.source !== file.source) {
        warnings.push(`Source mismatch: ${firstFile.partName} (${firstFile.source}) vs ${file.partName} (${file.source})`);
      }
    }

    return warnings;
  };

  return (
    <div className={PAGE_PADDING}>
      {/* Back Button */}
        <button
          onClick={() => navigate('/leagues')}
          className="flex items-center gap-2 text-gray-400 hover:text-white mb-4 md:mb-6 transition-colors text-sm md:text-base"
        >
          <ArrowLeftIcon className="w-4 h-4 md:w-5 md:h-5" />
          Back to Leagues
        </button>

        {/* League Header */}
        <div className="bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg mb-4 md:mb-8">
          {/* Banner/Logo */}
          {(league.bannerUrl || league.logoUrl || league.posterUrl) && (
            <div className="relative h-40 md:h-64 overflow-hidden rounded-t-lg bg-gray-800">
              <img
                src={league.bannerUrl || league.logoUrl || league.posterUrl}
                alt={league.name}
                className="w-full h-full object-cover"
              />
              <div className="absolute inset-0 bg-gradient-to-t from-black via-black/50 to-transparent"></div>
            </div>
          )}

          <div className="p-4 md:p-6">
            {/* Action buttons row */}
            <div className="relative mb-3 grid grid-cols-3 items-center gap-2">
              <button
                onClick={() => toggleLeagueMonitorMutation.mutate(!league.monitored)}
                disabled={toggleLeagueMonitorMutation.isPending}
                className={`${league.monitored ? BUTTON_SUCCESS : BUTTON_SECONDARY} ${HEADER_ACTION}`}
                title="Toggle league monitoring"
              >
                <span className="truncate">{league.monitored ? 'Monitored' : 'Not Monitored'}</span>
              </button>
              <button
                onClick={handleLeagueAutomaticSearch}
                disabled={isLeagueSearching}
                className={`${BUTTON_PRIMARY} ${HEADER_ACTION}`}
                title="Search all monitored events for missing files and quality upgrades"
              >
                {isLeagueSearching ? (
                  <ArrowPathIcon className="h-4 w-4 animate-spin" />
                ) : (
                  <MagnifyingGlassIcon className="h-4 w-4" />
                )}
                <span className="truncate">
                  {isLeagueSearching ? 'Searching...' : 'Search'}
                  <span className="hidden sm:inline"> League</span>
                </span>
              </button>

              {/* Everything else lives behind one control. Nine buttons of equal
                  weight said nothing about which two people actually use, and
                  on a phone they filled four rows. */}
              <button
                onClick={() => setLeagueMenuOpen(open => !open)}
                className={`${BUTTON_SECONDARY} ${HEADER_ACTION}`}
                aria-haspopup="menu"
                aria-expanded={leagueMenuOpen}
                title="More league actions"
              >
                <EllipsisHorizontalIcon className="h-4 w-4 flex-shrink-0" />
                <span className="truncate">More</span>
              </button>

              {leagueMenuOpen && (
                <>
                  {/* Tap anywhere else to dismiss. */}
                  <div
                    className="fixed inset-0 z-40"
                    onClick={() => setLeagueMenuOpen(false)}
                    aria-hidden="true"
                  />
                  <div className="absolute right-0 top-full z-50 mt-2 w-64 animate-pill-down">
                    <div
                      role="menu"
                      className="max-h-[75dvh] overflow-y-auto rounded-2xl border-2 border-red-900/70 bg-gradient-to-b from-gray-900 to-black shadow-2xl shadow-black/40"
                    >
                      {leagueMenuActions.map(({ key, label, icon: Icon, onSelect, disabled, hint }) => (
                        <button
                          key={key}
                          role="menuitem"
                          disabled={disabled}
                          onClick={() => { setLeagueMenuOpen(false); onSelect(); }}
                          className="flex w-full items-center gap-3 border-b border-gray-800/60 px-5 py-3 text-left text-sm font-medium text-gray-200 last:border-b-0 hover:bg-red-900/20 hover:text-white disabled:cursor-not-allowed disabled:opacity-40"
                          title={hint}
                        >
                          <Icon className="h-4 w-4 flex-shrink-0" />
                          {label}
                        </button>
                      ))}
                      <button
                        role="menuitem"
                        onClick={() => { setLeagueMenuOpen(false); openDeleteConfirm(); }}
                        disabled={deleteLeagueMutation.isPending}
                        className="flex w-full items-center gap-3 border-t border-red-900/40 px-5 py-3 text-left text-sm font-medium text-red-400 hover:bg-red-900/30 hover:text-red-300 disabled:cursor-not-allowed disabled:opacity-40"
                        title="Remove league from library"
                      >
                        <TrashIcon className="h-4 w-4 flex-shrink-0" />
                        {deleteLeagueMutation.isPending ? 'Deleting...' : 'Delete'}
                      </button>
                    </div>
                  </div>
                </>
              )}
            </div>

            {/* Title + Sport Badge inline */}
            <div className="flex flex-wrap items-center gap-2 md:gap-3 mb-1">
              <h1 className="text-2xl font-bold text-white md:text-3xl">{league.name}</h1>
              <span className="px-2 py-0.5 bg-red-600/20 text-red-400 text-xs rounded font-medium">
                {league.sport}
              </span>
            </div>

            {/* Country / Year */}
            {(league.country || league.formedYear) && (
              <div className="flex flex-wrap items-center gap-3 text-gray-400 text-xs mb-2">
                {league.country && <span>{league.country}</span>}
                {league.formedYear && <span>Est. {league.formedYear}</span>}
              </div>
            )}

            {league.description && (
              <div className="mt-2">
                <p ref={descRef} className={`text-gray-400 text-sm leading-relaxed ${descriptionExpanded ? '' : 'line-clamp-5'}`}>
                  {league.description}
                </p>
                {(isDescClamped || descriptionExpanded) && (
                  <button
                    onClick={() => setDescriptionExpanded(!descriptionExpanded)}
                    className="text-xs text-red-400 hover:text-red-300 mt-1 transition-colors"
                  >
                    {descriptionExpanded ? 'Show less' : 'Show more'}
                  </button>
                )}
              </div>
            )}

            <div className="flex flex-wrap items-center gap-4 mt-4">
              {league.website && (
                <a
                  href={league.website.startsWith('http://') || league.website.startsWith('https://')
                    ? league.website
                    : `https://${league.website}`}
                  target="_blank"
                  rel="noopener noreferrer"
                  className="inline-flex items-center gap-2 text-red-400 hover:text-red-300 transition-colors"
                >
                  Visit Official Website →
                </a>
              )}
              {/* Search-with-go redirects straight to the article when the name
                  (or a redirect for it, e.g. "NFL") matches exactly - works for
                  every league with no stored data required */}
              <a
                href={`https://en.wikipedia.org/wiki/Special:Search?search=${encodeURIComponent(league.name)}&go=Go`}
                target="_blank"
                rel="noopener noreferrer"
                className="inline-flex items-center gap-2 text-red-400 hover:text-red-300 transition-colors"
              >
                Wikipedia →
              </a>
            </div>


            {/* DVR Channel Preference - Only show if IPTV sources are configured */}
            {iptvSourcesExist && (
              <div className="mt-4 md:mt-6 pt-4 md:pt-6 border-t border-red-900/30">
                <div className="flex items-center justify-between mb-3 md:mb-4">
                  <div className="flex items-center gap-2">
                    <VideoCameraIcon className="w-4 h-4 md:w-5 md:h-5 text-red-400" />
                    <h3 className="text-xs md:text-sm font-semibold text-white">DVR Channel Preference</h3>
                  </div>
                  {dvrChannels.length > 0 && (
                    <span className="text-xs text-gray-500">
                      {dvrChannelSearch && filteredDvrChannels.length !== dvrChannels.length
                        ? `${filteredDvrChannels.length} of ${dvrChannels.length}`
                        : dvrChannels.length} channel{(dvrChannelSearch ? filteredDvrChannels.length : dvrChannels.length) !== 1 ? 's' : ''}
                    </span>
                  )}
                </div>

                {/* Per-league opt-out from the DVR auto-scheduler. Without this,
                    the scheduler can resolve a channel through EPG/broadcaster
                    matching even when no channel is mapped, so unmapping alone
                    doesn't keep a league off IPTV. */}
                <label className="flex items-start space-x-3 cursor-pointer mb-3 md:mb-4">
                  <input
                    type="checkbox"
                    checked={league?.enableDvr ?? true}
                    onChange={(e) => toggleLeagueDvrMutation.mutate(e.target.checked)}
                    disabled={toggleLeagueDvrMutation.isPending}
                    className="mt-1 w-5 h-5 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                  />
                  <div>
                    <span className="text-xs md:text-sm font-medium text-white">Automatic DVR scheduling</span>
                    <p className="text-xs text-gray-400 mt-1">
                      Let the auto-scheduler resolve a channel and record this league's events.
                      Turn off to keep this league on indexer downloads only. Manual recordings still work.
                    </p>
                  </div>
                </label>

                {dvrChannelsLoading ? (
                  <div className="text-sm text-gray-400">Loading channels...</div>
                ) : dvrChannels.length === 0 ? (
                  <div className="bg-gray-800/50 border border-gray-700 rounded-lg p-3">
                    <p className="text-xs text-gray-400">No channels mapped to this league. Map channels in Settings → IPTV Channels.</p>
                  </div>
                ) : (
                  <div className="space-y-2">
                    {/* Search input for channels */}
                    <div className="relative">
                      <MagnifyingGlassIcon className="absolute left-2 top-1/2 -translate-y-1/2 w-4 h-4 text-gray-500" />
                      <input
                        type="text"
                        placeholder="Search channels..."
                        value={dvrChannelSearch}
                        onChange={(e) => setDvrChannelSearch(e.target.value)}
                        className="w-full pl-8 pr-3 py-1.5 bg-black border border-gray-700 rounded text-white text-xs placeholder-gray-500 focus:outline-none focus:border-red-600 focus:ring-1 focus:ring-red-600"
                      />
                    </div>

                    {/* Auto-select option */}
                    <button
                      onClick={() => setPreferredChannelMutation.mutate(null)}
                      disabled={setPreferredChannelMutation.isPending}
                      className={`w-full flex items-center gap-2 p-2 rounded-lg border transition-colors ${
                        !dvrChannels.some(c => c.isPreferred)
                          ? 'bg-red-950/30 border-red-900/50 ring-1 ring-red-600'
                          : 'bg-gray-800/50 border-gray-700 hover:border-gray-600'
                      }`}
                    >
                      <SignalIcon className="w-4 h-4 text-gray-400" />
                      <div className="flex-1 text-left">
                        <div className="text-xs font-medium text-white">Auto-select best quality</div>
                      </div>
                      {!dvrChannels.some(c => c.isPreferred) && (
                        <CheckCircleIcon className="w-4 h-4 text-green-500" />
                      )}
                    </button>

                    {/* Scrollable channel list */}
                    <div className="max-h-48 overflow-y-auto space-y-1.5 pr-1">
                      {filteredDvrChannels.map((dvrChannel) => (
                        <button
                          key={dvrChannel.channel.id}
                          onClick={() => setPreferredChannelMutation.mutate(dvrChannel.channel.id)}
                          disabled={setPreferredChannelMutation.isPending}
                          className={`w-full flex items-center gap-2 p-2 rounded-lg border transition-colors ${
                            dvrChannel.isPreferred
                              ? 'bg-red-950/30 border-red-900/50 ring-1 ring-red-600'
                              : 'bg-gray-800/50 border-gray-700 hover:border-gray-600'
                          }`}
                        >
                          {dvrChannel.channel.logoUrl ? (
                            <img
                              src={dvrChannel.channel.logoUrl}
                              alt={dvrChannel.channel.name}
                              className="w-6 h-6 rounded object-contain bg-gray-800 flex-shrink-0"
                              onError={(e) => {
                                (e.target as HTMLImageElement).style.display = 'none';
                              }}
                            />
                          ) : (
                            <div className="w-6 h-6 rounded bg-gray-800 flex items-center justify-center flex-shrink-0">
                              <SignalIcon className="w-3 h-3 text-gray-600" />
                            </div>
                          )}
                          <div className="flex-1 text-left min-w-0">
                            <div className="text-xs font-medium text-white truncate">{dvrChannel.channel.name}</div>
                          </div>
                          <div className="flex items-center gap-1 flex-shrink-0">
                            <span className={`px-1 py-0.5 text-[10px] rounded ${
                              dvrChannel.quality === '4K' ? 'bg-purple-900/30 text-purple-400' :
                              dvrChannel.quality === 'FHD' ? 'bg-blue-900/30 text-blue-400' :
                              dvrChannel.quality === 'HD' ? 'bg-green-900/30 text-green-400' :
                              'bg-yellow-900/30 text-yellow-400'
                            }`}>
                              {dvrChannel.quality}
                            </span>
                            {dvrChannel.isPreferred && (
                              <CheckCircleIcon className="w-4 h-4 text-green-500" />
                            )}
                          </div>
                        </button>
                      ))}
                      {dvrChannelSearch && filteredDvrChannels.length === 0 && (
                        <div className="text-xs text-gray-500 text-center py-2">No matching channels</div>
                      )}
                    </div>
                  </div>
                )}
              </div>
            )}
          </div>
        </div>

        {/* Stats */}
        <div className="grid grid-cols-3 gap-2 mb-4">
          <div className="bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg px-3 py-2 flex items-center gap-3">
            <div>
              <div className="text-gray-400 text-xs font-medium">Total Events</div>
              <div className="text-2xl font-bold text-white">{league.eventCount}</div>
            </div>
          </div>
          <div className="bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg px-3 py-2 flex items-center gap-3">
            <div>
              <div className="text-gray-400 text-xs font-medium">Monitored</div>
              <div className="text-2xl font-bold text-green-400">{league.monitoredEventCount}</div>
            </div>
          </div>
          <div className="bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg px-3 py-2 flex items-center gap-3">
            <div>
              <div className="text-gray-400 text-xs font-medium">Downloaded</div>
              <div className="text-2xl font-bold text-blue-400">{league.fileCount}</div>
            </div>
          </div>
        </div>

        {/* Events Section */}
        <div className="bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg overflow-hidden">
          <div className="p-4 md:p-6 border-b border-red-900/30">
            <h2 className="text-xl md:text-2xl font-bold text-white">Events</h2>
            {/* The stat card above counts what the library stores. This
                line counts what passes the league's own filters, across
                every season. Both numbers are shown when they differ, or
                one looks like the other one is wrong. It does not count
                what is on screen: collapsed seasons and the cancelled
                toggle change the rows, not this. */}
            <p className="text-gray-400 text-xs md:text-sm mt-1">
              {league.eventCount > totalEventCount ? (
                <>
                  {totalEventCount.toLocaleString()} of {league.eventCount.toLocaleString()} stored events match what you follow
                </>
              ) : (
                <>
                  {totalEventCount.toLocaleString()} event{totalEventCount !== 1 ? 's' : ''} in this league
                </>
              )}
            </p>

            {/* Show-cancelled toggle. Hidden by default because cancelled
                / postponed games are noise for the day-to-day admin --
                they never broadcast, nothing to record. Flip on to audit. */}
            {(() => {
              const hiddenCount = seasonRows.reduce((sum, row) => sum + row.cancelledCount, 0);
              if (hiddenCount === 0) return null;
              return (
                <label className="inline-flex items-center gap-2 mt-2 text-xs text-gray-400 cursor-pointer select-none">
                  <input
                    type="checkbox"
                    checked={showCancelled}
                    onChange={(e) => setShowCancelled(e.target.checked)}
                    className="rounded text-red-600 focus:ring-red-500 bg-gray-800 border-gray-600"
                  />
                  Show cancelled / postponed
                  <span className="text-gray-500">
                    ({hiddenCount} hidden)
                  </span>
                </label>
              );
            })()}

            <label className="flex items-center gap-2 mt-2 text-xs text-gray-400 cursor-pointer select-none">
              <input
                type="checkbox"
                checked={sortOldestFirst}
                onChange={toggleSortOrder}
                className="rounded text-red-600 focus:ring-red-500 bg-gray-800 border-gray-600"
              />
              Oldest first
              <span className="text-gray-500">
                (start each season at episode one)
              </span>
            </label>
          </div>

          {eventsLoading ? (
            <div className="p-12 text-center">
              <div className="animate-spin rounded-full h-12 w-12 border-b-2 border-red-600 mx-auto mb-4"></div>
              <p className="text-gray-400">Loading events...</p>
            </div>
          ) : sortedSeasons.length === 0 ? (
            (() => {
              const view = describeEmptyLeague({
                seasonsFailed,
                syncActive: isLeagueSyncActive(backgroundTasks, league.id),
                // Only a league added in the last two minutes can still be
                // waiting for its first sync to start.
                stillWaitingForFirstSync: !firstSyncGraceOver && Date.now() - Date.parse(league.added) < 120_000,
                waitingForTasks: backgroundTasks === undefined && !firstSyncGraceOver,
                storedEventCount: league.eventCount,
                followsTeams: (league.monitoredTeams?.length ?? 0) > 0,
                lastSync: findLastLeagueSync(backgroundTasks, league.id),
              });
              if (view.kind === 'syncing') {
                return (
                  <div className="p-12 text-center">
                    <div className="animate-spin rounded-full h-8 w-8 border-b-2 border-red-600 mx-auto mb-4"></div>
                    <p className="text-gray-400 mb-2">Syncing events from Sportarr...</p>
                    <p className="text-gray-500 text-sm">This may take a moment for leagues with many seasons</p>
                  </div>
                );
              }
              return (
                <div className="p-12 text-center">
                  {view.kind === 'loadFailed' && (
                    <>
                      <p className="text-gray-300 mb-2">Sportarr could not load the list of seasons.</p>
                      <p className="text-gray-500 text-sm">Reload the page to try again. If it keeps happening, check the logs.</p>
                    </>
                  )}
                  {view.kind === 'hiddenByFilters' && (
                    <>
                      <p className="text-gray-300 mb-2">
                        This league has {view.storedCount.toLocaleString()} stored event{view.storedCount !== 1 ? 's' : ''}, but none match what you follow.
                      </p>
                      <p className="text-gray-500 text-sm">Change the teams you follow, or turn on Show all events in the league settings.</p>
                    </>
                  )}
                  {view.kind === 'syncFailed' && (
                    <>
                      <p className="text-gray-300 mb-2">The last sync did not finish, so there are no events yet.</p>
                      {view.detail && <p className="text-gray-500 text-sm mb-1">Reason: {view.detail}</p>}
                      <p className="text-gray-500 text-sm">Choose Sync from the league menu to try again.</p>
                    </>
                  )}
                  {view.kind === 'noEvents' && (
                    <>
                      <p className="text-gray-300 mb-2">There are no events for this league yet.</p>
                      <p className="text-gray-500 text-sm mb-1">
                        {view.followsTeams
                          ? 'Sportarr has none from the hub, or none that involve the teams you follow.'
                          : 'Sportarr has none from the hub for this league yet.'}
                        {' '}Choose Sync from the league menu to check again later.
                      </p>
                      {view.detail && <p className="text-gray-500 text-sm">Last sync: {view.detail}</p>}
                    </>
                  )}
                </div>
              );
            })()
          ) : (
            <div>
              {/* Old seasons nobody has touched are hidden, and this says so
                  before the list rather than under it. A season drops out of
                  the list when nothing in it is monitored and it holds no
                  files, which reads as a missing season unless the page says
                  otherwise. */}
              {hiddenSeasonCount > 0 && (
                <p className="px-4 py-2 text-xs text-gray-400 border-b border-red-900/30">
                  {showAllSeasons ? (
                    <>
                      Showing every season.{' '}
                      <button
                        type="button"
                        onClick={() => setShowAllSeasons(false)}
                        className="text-red-400 underline underline-offset-2 hover:text-red-300"
                      >
                        Hide the {hiddenSeasonCount} older {hiddenSeasonCount === 1 ? 'one' : 'ones'}
                      </button>
                    </>
                  ) : (
                    <>
                      {hiddenSeasonCount} older {hiddenSeasonCount === 1 ? 'season is' : 'seasons are'} hidden, with nothing monitored and no files.{' '}
                      <button
                        type="button"
                        onClick={() => setShowAllSeasons(true)}
                        className="text-red-400 underline underline-offset-2 hover:text-red-300"
                      >
                        Show {hiddenSeasonCount === 1 ? 'it' : 'them'}
                      </button>
                    </>
                  )}
                </p>
              )}

              {/* Season Groups */}
              {visibleSeasons.map(season => {
                const seasonEvents = groupedEvents[season] ?? [];
                const isExpanded = expandedSeasons.has(season);
                const summaryRow = seasonRows.find(row => row.season === season);
                const seasonIsLoading = loadingSeasons.has(season);
                // Counts come from the summary so a collapsed season still
                // says what it holds. An open season prefers its own rows,
                // which stay right the moment something is toggled.
                const monitoredCount = isExpanded && !seasonIsLoading
                  ? seasonEvents.filter(e => e.monitored).length
                  : (summaryRow?.monitoredCount ?? 0);
                const hasFileCount = isExpanded && !seasonIsLoading
                  ? seasonEvents.filter(e => e.hasFile).length
                  : (summaryRow?.fileCount ?? 0);
                const seasonEventCount = isExpanded && !seasonIsLoading
                  ? seasonEvents.length
                  : (summaryRow?.eventCount ?? 0);

                return (
                  <div key={season} className="border-b border-red-900/30 last:border-b-0">
                    {/* Season Header Row */}
                    {compactView ? (
                      /* Compact: single inline row with title + actions.
                          Wraps to two rows on mobile (title row, then
                          actions row) so the Quality select doesn't
                          squeeze the Season title into two-character-wide
                          column. flex-nowrap kicks back in at sm where
                          there's enough horizontal space for everything. */
                      <div className="flex flex-wrap sm:flex-nowrap items-center gap-x-2 gap-y-1.5 px-4 py-2 hover:bg-gray-800/30 transition-colors">
                        {/* Monitor Toggle */}
                        <button
                          onClick={(e) => {
                            e.stopPropagation();
                            toggleSeasonMutation.mutate({
                              leagueId: Number(id),
                              season,
                              monitored: monitoredCount === 0
                            });
                          }}
                          className="focus:outline-none focus:ring-2 focus:ring-red-500 rounded flex-shrink-0"
                          disabled={toggleSeasonMutation.isPending}
                          title={monitoredCount > 0 ? "Unmonitor all events in this season" : "Monitor all events in this season"}
                        >
                          {monitoredCount > 0 ? (
                            <CheckCircleIcon className="w-4 h-4 text-green-500" />
                          ) : (
                            <div className="w-4 h-4 rounded-full border-2 border-gray-600" />
                          )}
                        </button>

                        {/* Expand/Collapse + Title — flex-1 so title takes
                            the rest of the first row on mobile (where
                            actions wrap below) and shares space with
                            actions on desktop. whitespace-nowrap on the
                            title prevents "Season 2026" from breaking into
                            two lines when the column is narrow. */}
                        <button
                          onClick={() => toggleSeason(season)}
                          className="flex items-center gap-1.5 flex-1 min-w-0 text-left"
                        >
                          {isExpanded ? (
                            <ChevronDownIcon className="w-3.5 h-3.5 text-gray-400 flex-shrink-0" />
                          ) : (
                            <ChevronRightIcon className="w-3.5 h-3.5 text-gray-400 flex-shrink-0" />
                          )}
                          <span className="text-sm font-semibold text-white whitespace-nowrap">
                            {season === 'Unknown' ? 'No Season Info' : `Season ${season}`}
                          </span>
                          <span className="text-xs text-gray-500 ml-1 truncate">
                            {seasonEventCount} event{seasonEventCount !== 1 ? 's' : ''}
                            {monitoredCount > 0 && ` • ${monitoredCount} monitored`}
                            {hasFileCount > 0 && ` • ${hasFileCount} downloaded`}
                          </span>
                        </button>

                        {/* Inline Actions — basis-full on mobile pushes them
                            to a second row under the title; auto on sm+. */}
                        <div className="flex items-center gap-1.5 basis-full sm:basis-auto sm:flex-shrink-0 justify-end">
                          {/* Quality Profile */}
                          <select
                            value={league?.qualityProfileId || ''}
                            onChange={(e) => updateLeagueSettingsMutation.mutate({
                              qualityProfileId: e.target.value ? parseInt(e.target.value) : null
                            })}
                            disabled={updateLeagueSettingsMutation.isPending}
                            className="px-2 py-1 bg-gray-800 border border-gray-700 text-gray-200 text-xs rounded focus:outline-none focus:ring-2 focus:ring-red-500"
                            onClick={(e) => e.stopPropagation()}
                          >
                            <option value="">No Quality Profile</option>
                            {qualityProfiles.map(profile => (
                              <option key={profile.id} value={profile.id}>
                                {profile.name}
                              </option>
                            ))}
                          </select>

                          {/* Manual Search — bigger tap target on mobile
                              (p-2 + w-4 icons) so it clears the 40 px
                              minimum for touch UI; collapses to the dense
                              p-1.5 desktop sizing on sm+. */}
                          <button
                            onClick={(e) => {
                              e.stopPropagation();
                              setSeasonSearchModal({ isOpen: true, season });
                            }}
                            className="p-2 sm:p-1.5 bg-gray-700 hover:bg-gray-600 text-white rounded transition-colors"
                            title="Manual Search - Browse and select releases for all events in this season"
                          >
                            <UserIcon className="w-4 h-4 sm:w-3.5 sm:h-3.5" />
                          </button>

                          {/* Auto Search */}
                          <button
                            onClick={(e) => { e.stopPropagation(); handleSeasonSearch(season); }}
                            disabled={searchingSeasons.has(season)}
                            className="p-2 sm:p-1.5 bg-red-600 hover:bg-red-700 disabled:bg-red-600/50 disabled:cursor-not-allowed text-white rounded transition-colors"
                            title="Automatic Search - Search for all monitored events in this season"
                          >
                            {searchingSeasons.has(season)
                              ? <ArrowPathIcon className="w-4 h-4 sm:w-3.5 sm:h-3.5 animate-spin" />
                              : <MagnifyingGlassIcon className="w-4 h-4 sm:w-3.5 sm:h-3.5" />}
                          </button>

                          {/* Files */}
                          {hasFileCount > 0 && (
                            <button
                              onClick={(e) => {
                                e.stopPropagation();
                                setLeagueFilesModal({ isOpen: true, season });
                              }}
                              className="p-2 sm:p-1.5 bg-gray-700 hover:bg-gray-600 text-white rounded transition-colors flex items-center gap-1"
                              title={`View all downloaded files for ${season}`}
                            >
                              <FolderOpenIcon className="w-4 h-4 sm:w-3.5 sm:h-3.5" />
                              <span className="text-xs">{hasFileCount}</span>
                            </button>
                          )}
                        </div>
                      </div>
                    ) : (
                      /* Spacious: original two-row layout */
                      <div className="p-4 md:p-6 hover:bg-gray-800/30 transition-colors md:flex md:items-center md:gap-4">
                        <div className="flex items-center gap-2 md:gap-4 flex-1">
                          {/* Season Monitor Toggle */}
                          <button
                            onClick={(e) => {
                              e.stopPropagation();
                              toggleSeasonMutation.mutate({
                                leagueId: Number(id),
                                season,
                                monitored: monitoredCount === 0
                              });
                            }}
                            className="focus:outline-none focus:ring-2 focus:ring-red-500 rounded flex-shrink-0"
                            disabled={toggleSeasonMutation.isPending}
                            title={monitoredCount > 0 ? "Unmonitor all events in this season" : "Monitor all events in this season"}
                          >
                            {monitoredCount > 0 ? (
                              <CheckCircleIcon className="w-5 h-5 md:w-6 md:h-6 text-green-500" />
                            ) : (
                              <div className="w-5 h-5 md:w-6 md:h-6 rounded-full border-2 border-gray-600" />
                            )}
                          </button>

                          {/* Season Title */}
                          <button
                            onClick={() => toggleSeason(season)}
                            className="flex items-center gap-2 flex-1 text-left"
                          >
                            {isExpanded ? (
                              <ChevronDownIcon className="w-4 h-4 md:w-5 md:h-5 text-gray-400" />
                            ) : (
                              <ChevronRightIcon className="w-4 h-4 md:w-5 md:h-5 text-gray-400" />
                            )}
                            <div>
                              <h3 className="text-base md:text-xl font-bold text-white">
                                {season === 'Unknown' ? 'No Season Info' : `Season ${season}`}
                              </h3>
                              <p className="text-xs md:text-sm text-gray-400 mt-0.5 md:mt-1">
                                {seasonEventCount} event{seasonEventCount !== 1 ? 's' : ''}
                                {monitoredCount > 0 && ` • ${monitoredCount} monitored`}
                                {hasFileCount > 0 && ` • ${hasFileCount} downloaded`}
                              </p>
                            </div>
                          </button>
                        </div>

                        {/* Season Actions Row */}
                        <div className="flex flex-wrap items-center gap-2 md:gap-3 mt-3 md:mt-0 ml-7 md:ml-0 flex-shrink-0">
                          {/* Season Quality Profile */}
                          <select
                            value={league?.qualityProfileId || ''}
                            onChange={(e) => updateLeagueSettingsMutation.mutate({
                              qualityProfileId: e.target.value ? parseInt(e.target.value) : null
                            })}
                            disabled={updateLeagueSettingsMutation.isPending}
                            className="px-2 md:px-3 py-1 md:py-1.5 bg-gray-800 border border-gray-700 text-gray-200 text-xs md:text-sm rounded focus:outline-none focus:ring-2 focus:ring-red-500"
                            onClick={(e) => e.stopPropagation()}
                          >
                            <option value="">No Quality Profile</option>
                            {qualityProfiles.map(profile => (
                              <option key={profile.id} value={profile.id}>
                                {profile.name}
                              </option>
                            ))}
                          </select>

                          {/* Season Manual Search */}
                          <button
                            onClick={(e) => {
                              e.stopPropagation();
                              setSeasonSearchModal({ isOpen: true, season });
                            }}
                            className="px-2 md:px-4 py-1 md:py-1.5 bg-gray-700 hover:bg-gray-600 text-white text-xs md:text-sm font-medium rounded transition-colors flex items-center gap-1 md:gap-2"
                            title="Manual Search - Browse and select releases for all events in this season"
                          >
                            <UserIcon className="w-3.5 h-3.5 md:w-4 md:h-4" />
                            <span className="hidden sm:inline">Manual Search</span>
                            <span className="sm:hidden">Manual</span>
                          </button>

                          {/* Season Auto Search */}
                          <button
                            onClick={(e) => { e.stopPropagation(); handleSeasonSearch(season); }}
                            disabled={searchingSeasons.has(season)}
                            className="px-2 md:px-4 py-1 md:py-1.5 bg-red-600 hover:bg-red-700 disabled:bg-red-600/50 disabled:cursor-not-allowed text-white text-xs md:text-sm font-medium rounded transition-colors flex items-center gap-1 md:gap-2"
                            title="Automatic Search - Search for all monitored events in this season"
                          >
                            {searchingSeasons.has(season) ? (
                              <ArrowPathIcon className="w-3.5 h-3.5 md:w-4 md:h-4 animate-spin" />
                            ) : (
                              <MagnifyingGlassIcon className="w-3.5 h-3.5 md:w-4 md:h-4" />
                            )}
                            <span className="hidden sm:inline">{searchingSeasons.has(season) ? 'Searching...' : 'Auto Search'}</span>
                            <span className="sm:hidden">{searchingSeasons.has(season) ? '...' : 'Auto'}</span>
                          </button>

                          {/* Season Files Button */}
                          {hasFileCount > 0 && (
                            <button
                              onClick={(e) => {
                                e.stopPropagation();
                                setLeagueFilesModal({ isOpen: true, season });
                              }}
                              className="px-2 md:px-4 py-1 md:py-1.5 bg-gray-700 hover:bg-gray-600 text-white text-xs md:text-sm font-medium rounded transition-colors flex items-center gap-1 md:gap-2"
                              title={`View all downloaded files for ${season}`}
                            >
                              <FolderOpenIcon className="w-3.5 h-3.5 md:w-4 md:h-4" />
                              <span className="hidden sm:inline">Files</span> ({hasFileCount})
                            </button>
                          )}
                        </div>
                      </div>
                    )}

                    {/* Season Events */}
                    {isExpanded && seasonIsLoading && (
                      <div className="px-4 py-3 text-sm text-gray-400">
                        Loading {seasonEventCount} event{seasonEventCount !== 1 ? 's' : ''}...
                      </div>
                    )}
                    {isExpanded && !seasonIsLoading && compactView && (
                      <div>
                        {/* Column Headers - hidden on mobile because the row
                            wraps into two lines below sm width and the
                            single-row header would no longer align. */}
                        <div className="hidden xl:flex items-center gap-2 px-4 py-1.5 text-xs text-gray-500 uppercase tracking-wider bg-gray-800/50 border-b border-red-900/20">
                          <div className="w-5 flex-shrink-0" />
                          <div className="w-20 flex-shrink-0">#</div>
                          <div className="flex-1">Title</div>
                          <div className="w-24 flex-shrink-0">Status</div>
                          <div className="w-28 flex-shrink-0">Date</div>
                          <div className="w-36 flex-shrink-0">Quality</div>
                          <div className="w-20 flex-shrink-0 text-right">Actions</div>
                        </div>
                        {/* Compact Event Rows */}
                        <div className="divide-y divide-red-900/20">
                          {seasonEvents.map(event => {
                            const hasFile = event.hasFile;
                            const lifecycle = getEventLifecycle({ status: event.status, eventDate: event.eventDate, hasFile });
                            const isCancelled = lifecycle === 'cancelled';
                            const isPostponed = lifecycle === 'postponed';
                            const isCompleted = lifecycle === 'completed';
                            const isLive = lifecycle === 'live';
                            const hasParts = eventShowsParts(event);
                            const showFullEventToggle = showsFullEventToggle(event);
                            const lastSearch = hasFile ? undefined : latestSearches?.[event.id];
                            const lifecycleBadge = isLive ? (
                              <span className="px-1.5 py-0.5 rounded bg-green-600/20 text-green-400 text-xs">Live</span>
                            ) : isCompleted ? (
                              <span className="px-1.5 py-0.5 rounded bg-blue-600/20 text-blue-400 text-xs">Completed</span>
                            ) : (
                              <span className="px-1.5 py-0.5 rounded bg-gray-600/20 text-gray-400 text-xs">Not Started</span>
                            );

                            return (
                              <div
                                key={event.id}
                                id={`event-row-${event.id}`}
                                className={highlightedEventId === event.id ? 'rounded bg-red-900/30 ring-1 ring-red-500/60 transition-colors duration-700' : 'transition-colors duration-700'}
                              >
                                {/* Responsive compact row.
                                    Desktop (sm+): single horizontal line with
                                    fixed-width columns aligned to the header.
                                    Mobile (< sm): wraps after the Status badge
                                    into a second line so the date, quality
                                    select, and action buttons stay reachable
                                    without horizontal scrolling. The zero-
                                    height spacer with basis-full + sm:hidden
                                    forces the wrap break only on mobile. */}
                                <div className="flex flex-wrap items-center gap-x-2 gap-y-1 px-4 py-1.5 hover:bg-gray-800/50 transition-colors text-sm xl:flex-nowrap">
                                  {/* Monitor Toggle */}
                                  <button
                                    onClick={() => toggleMonitorMutation.mutate({
                                      eventId: event.id,
                                      monitored: !event.monitored,
                                      monitoredParts: league?.monitoredParts
                                    })}
                                    className="focus:outline-none flex-shrink-0"
                                    disabled={toggleMonitorMutation.isPending}
                                    title={event.monitored ? 'Monitored, click to unmonitor' : 'Unmonitored, click to monitor'}
                                  >
                                    {event.monitored ? (
                                      <CheckCircleIcon className="w-4 h-4 text-green-500" />
                                    ) : (
                                      <div className="w-4 h-4 rounded-full border-2 border-gray-600" />
                                    )}
                                  </button>

                                  {/* Episode Code */}
                                  <span className="w-20 text-xs font-mono text-blue-400 flex-shrink-0">
                                    {event.seasonNumber && event.episodeNumber
                                      ? `S${event.seasonNumber}E${String(event.episodeNumber).padStart(2, '0')}`
                                      : ''}
                                  </span>

                                  {/* Thumbnail - prefer the 16:9 event still over
                                      the poster: posters are 2:3 and crop badly
                                      in a wide slot, and TSDB has a thumb for
                                      almost every event */}
                                  <EventThumb
                                    src={event.thumbUrl || event.images?.[0]}
                                    className="w-10 h-6"
                                    iconClass="w-3.5 h-3.5"
                                  />

                                  {/* Title — flex-1 with min-w-0 so truncation
                                      kicks in instead of forcing the row to
                                      overflow on narrow viewports */}
                                  <span className="flex-1 truncate text-white xl:min-w-[10rem]">{event.title}</span>

                                  {/* Status — moved up next to title so on
                                      mobile it stays on the first line and
                                      the user sees the at-a-glance state
                                      without having to scroll or wrap. */}
                                  <div className="flex-shrink-0 xl:w-24">
                                    {hasFile ? (
                                      <button
                                        onClick={() => setFileDetailModal({
                                          isOpen: true,
                                          eventId: event.id,
                                          eventTitle: event.title,
                                          files: event.files || [],
                                          isFightingSport: isFightingSport(event.sport),
                                        })}
                                        className="px-1.5 py-0.5 bg-green-600 hover:bg-green-700 text-white text-xs rounded transition-colors inline-flex items-center gap-1"
                                        title="Click to view files"
                                      >
                                        <FilmIcon className="w-3 h-3" />
                                        {fileCountLabel(event.files)}
                                      </button>
                                    ) : isCancelled ? (
                                      <span className="px-1.5 py-0.5 rounded bg-red-600/20 text-red-400 text-xs line-through" title="This event was cancelled and will not occur.">Cancelled</span>
                                    ) : isPostponed ? (
                                      <span className="px-1.5 py-0.5 rounded bg-yellow-600/20 text-yellow-400 text-xs" title="This event has been postponed.">Postponed</span>
                                    ) : !hasParts ? (
                                      <EventStatusBadge
                                        eventId={event.id}
                                        searchQueue={searchQueue}
                                        downloadQueue={downloadQueue}
                                        // A Full Event event shows its stage while nothing is in progress.
                                        fallback={isFullEventEvent(event) ? lifecycleBadge : undefined}
                                      />
                                    ) : lifecycleBadge}
                                  </div>

                                  {/* Mobile wrap break — zero-height spacer
                                      that pushes Date/Quality/Actions to a
                                      second visual line on mobile. Removed
                                      on sm+ so the row stays single-line
                                      and aligns with the header above. */}
                                  <div className="basis-full h-0 xl:hidden" aria-hidden="true" />

                                  {/* Date — desktop fixed col, mobile shrinks
                                      to its content (left-aligned with the
                                      indent of the second line). */}
                                  <span className="text-xs text-gray-400 xl:w-28 xl:flex-shrink-0">
                                    {formatEventDate(event, timezone, {
                                      month: 'short',
                                      day: 'numeric',
                                      year: 'numeric'
                                    })}
                                  </span>

                                  {/* Quality Profile — takes the remaining
                                      space on mobile (flex-1) so the select
                                      is wide enough to read; fixed 144px on
                                      desktop to keep header alignment. */}
                                  <div className="min-w-0 max-w-[16rem] flex-1 xl:max-w-none xl:flex-none xl:w-36">
                                    <select
                                      value={event.qualityProfileId || league?.qualityProfileId || ''}
                                      onChange={(e) => updateQualityMutation.mutate({
                                        eventId: event.id,
                                        qualityProfileId: e.target.value ? Number(e.target.value) : null
                                      })}
                                      className="w-full px-1.5 py-0.5 bg-gray-800 border border-gray-700 text-gray-200 text-xs rounded focus:outline-none focus:ring-1 focus:ring-red-500"
                                      disabled={updateQualityMutation.isPending}
                                    >
                                      <option value="">
                                        {league?.qualityProfileId
                                          ? `${Array.isArray(qualityProfiles) ? qualityProfiles.find(p => p.id === league.qualityProfileId)?.name || '?' : '?'}`
                                          : 'None'}
                                      </option>
                                      {Array.isArray(qualityProfiles) && qualityProfiles.map(profile => (
                                        <option key={profile.id} value={profile.id}>
                                          {profile.name}
                                          {event.qualityProfileId === profile.id && ' (Custom)'}
                                        </option>
                                      ))}
                                    </select>
                                  </div>

                                  {/* Actions — bigger tap targets on mobile
                                      (p-2 + bordered backgrounds + w-4
                                      icons) so the touch hitbox clears the
                                      ~40 px minimum. Desktop keeps the
                                      dense p-1 hover-only style so the
                                      compact table layout doesn't grow. */}
                                  {!hasParts && (
                                    <div className="flex items-center justify-end gap-1.5 xl:gap-1 flex-shrink-0 xl:w-20">
                                      <button
                                        onClick={() => handleManualSearch(event.id, event.title, undefined, event.files)}
                                        className="p-2 sm:p-1 bg-gray-700 sm:bg-transparent text-white sm:text-gray-400 hover:bg-gray-600 sm:hover:bg-gray-700 sm:hover:text-white rounded transition-colors"
                                        title="Manual Search"
                                      >
                                        <UserIcon className="w-4 h-4 sm:w-3.5 sm:h-3.5" />
                                      </button>
                                      <button
                                        onClick={() => handleAutomaticSearch(event.id, event.title, event.qualityProfileId || league?.qualityProfileId)}
                                        disabled={getSearchStatus(event.id) !== 'idle'}
                                        className="p-2 sm:p-1 bg-red-600 sm:bg-transparent text-white sm:text-gray-400 hover:bg-red-700 sm:hover:bg-red-600/10 sm:hover:text-red-400 rounded transition-colors disabled:opacity-50"
                                        title="Auto Search"
                                      >
                                        {getSearchStatus(event.id) !== 'idle' ? (
                                          <ArrowPathIcon className="w-4 h-4 sm:w-3.5 sm:h-3.5 animate-spin" />
                                        ) : (
                                          <MagnifyingGlassIcon className="w-4 h-4 sm:w-3.5 sm:h-3.5" />
                                        )}
                                      </button>
                                    </div>
                                  )}
                                  {hasParts && <div className="hidden sm:block sm:w-20 sm:flex-shrink-0" />}
                                </div>

                                {!isCancelled && !isPostponed && needsAttention(lastSearch) && (
                                  <div className="px-4 pb-1.5 pl-10 sm:pl-44">
                                    <LastSearchLine record={lastSearch} eventTitle={event.title} />
                                  </div>
                                )}

                                {/* Compact Multi-Part - Single horizontal row with all parts inline */}
                                {hasParts && (
                                  <div className="flex flex-wrap items-center gap-3 px-4 py-1 pl-12 bg-gray-900/30 border-t border-red-900/10 text-xs">
                                    {/* The Full Event row. A search without a part lists releases of the whole card. */}
                                    <div className="flex items-center gap-1">
                                      <button
                                        onClick={() => setFullEvent(event, true)}
                                        className="focus:outline-none flex-shrink-0 p-1 sm:p-0 -ml-1 sm:ml-0"
                                        disabled={updateEventPartsMutation.isPending}
                                        title="Click to download the whole card as one file. This clears the part choices."
                                      >
                                        <div className="w-4 h-4 sm:w-3.5 sm:h-3.5 rounded-full border-2 border-gray-600" />
                                      </button>
                                      <span className="text-gray-300">Full Event</span>
                                      <button
                                        // Compare against full-event files only. A part file is not the same release.
                                        onClick={() => handleManualSearch(event.id, event.title, undefined, event.files?.filter(f => !f.partName), true)}
                                        className="p-1.5 sm:p-0.5 bg-gray-700 sm:bg-transparent text-white sm:text-gray-500 hover:bg-gray-600 sm:hover:bg-transparent sm:hover:text-white rounded transition-colors"
                                        title="Manual Search Full Event"
                                      >
                                        <UserIcon className="w-3.5 h-3.5 sm:w-3 sm:h-3" />
                                      </button>
                                      <button
                                        onClick={() => handleAutomaticSearch(event.id, event.title, event.qualityProfileId || league?.qualityProfileId, FULL_EVENT_PART)}
                                        disabled={getSearchStatus(event.id, FULL_EVENT_PART) !== 'idle'}
                                        className="p-1.5 sm:p-0.5 bg-red-600 sm:bg-transparent text-white sm:text-gray-500 hover:bg-red-700 sm:hover:bg-transparent sm:hover:text-red-400 rounded transition-colors disabled:opacity-50"
                                        title="Auto Search Full Event"
                                      >
                                        {getSearchStatus(event.id, FULL_EVENT_PART) !== 'idle' ? (
                                          <ArrowPathIcon className="w-3.5 h-3.5 sm:w-3 sm:h-3 animate-spin" />
                                        ) : (
                                          <MagnifyingGlassIcon className="w-3.5 h-3.5 sm:w-3 sm:h-3" />
                                        )}
                                      </button>
                                    </div>
                                    {getEventParts(event).map((part) => {
                                      const monitoredParts = event.monitoredParts !== null && event.monitoredParts !== undefined
                                        ? event.monitoredParts
                                        : (league?.monitoredParts ?? null);
                                      const isAllPartsMonitored = monitoredParts === null || monitoredParts === undefined;
                                      const partsArray = monitoredParts ? monitoredParts.split(',').map((p: string) => p.trim()).filter(Boolean) : [];
                                      const partStatus = event.partStatuses?.find(ps => ps.partName === part.name);
                                      const isPartMonitored = partStatus?.monitored ?? (event.monitored && (isAllPartsMonitored || partsArray.includes(part.name)));
                                      const partFile = partStatus?.file ?? event.files?.find(f => f.partName === part.name && f.exists);

                                      return (
                                        <div key={part.name} className="flex items-center gap-1">
                                          {/* Part Monitor Toggle */}
                                          <button
                                            onClick={() => {
                                              let newParts: string[];
                                              const eventParts = getEventParts(event);
                                              if (isPartMonitored) {
                                                if (isAllPartsMonitored) {
                                                  newParts = eventParts.map(p => p.name).filter(name => name !== part.name);
                                                } else {
                                                  newParts = partsArray.filter((p: string) => p !== part.name);
                                                }
                                              } else {
                                                newParts = [...partsArray, part.name];
                                              }
                                              const allPartNames = eventParts.map(p => p.name);
                                              const allPartsSelected = newParts.length === allPartNames.length &&
                                                allPartNames.every(name => newParts.includes(name));
                                              updateEventPartsMutation.mutate({
                                                eventId: event.id,
                                                monitoredParts: allPartsSelected ? null : (newParts.length > 0 ? newParts.join(',') : '')
                                              });
                                            }}
                                            className="focus:outline-none flex-shrink-0 p-1 sm:p-0 -ml-1 sm:ml-0"
                                            disabled={updateEventPartsMutation.isPending}
                                            title={isPartMonitored ? `${part.label}: Monitored, click to unmonitor` : `${part.label}: Unmonitored, click to monitor`}
                                          >
                                            {isPartMonitored ? (
                                              <CheckCircleIcon className="w-4 h-4 sm:w-3.5 sm:h-3.5 text-green-500" />
                                            ) : (
                                              <div className="w-4 h-4 sm:w-3.5 sm:h-3.5 rounded-full border-2 border-gray-600" />
                                            )}
                                          </button>

                                          {/* Part Name */}
                                          <span className={`${isPartMonitored ? 'text-gray-300' : 'text-gray-500'}`}>
                                            {part.label}
                                          </span>

                                          {/* Part file indicator */}
                                          {partFile && (
                                            <FilmIcon className="w-3 h-3 text-green-500" />
                                          )}

                                          {/* Part Search Actions — bigger on
                                              mobile (p-1.5 + bordered bg)
                                              so per-part search/auto-search
                                              is reachable without zooming. */}
                                          <button
                                            onClick={() => handleManualSearch(event.id, event.title, part.name, event.files)}
                                            className="p-1.5 sm:p-0.5 bg-gray-700 sm:bg-transparent text-white sm:text-gray-500 hover:bg-gray-600 sm:hover:bg-transparent sm:hover:text-white rounded transition-colors"
                                            title={`Manual Search ${part.label}`}
                                          >
                                            <UserIcon className="w-3.5 h-3.5 sm:w-3 sm:h-3" />
                                          </button>
                                          <button
                                            onClick={() => handleAutomaticSearch(event.id, event.title, event.qualityProfileId || league?.qualityProfileId, part.name)}
                                            disabled={getSearchStatus(event.id, part.name) !== 'idle'}
                                            className="p-1.5 sm:p-0.5 bg-red-600 sm:bg-transparent text-white sm:text-gray-500 hover:bg-red-700 sm:hover:bg-transparent sm:hover:text-red-400 rounded transition-colors disabled:opacity-50"
                                            title={`Auto Search ${part.label}`}
                                          >
                                            {getSearchStatus(event.id, part.name) !== 'idle' ? (
                                              <ArrowPathIcon className="w-3.5 h-3.5 sm:w-3 sm:h-3 animate-spin" />
                                            ) : (
                                              <MagnifyingGlassIcon className="w-3.5 h-3.5 sm:w-3 sm:h-3" />
                                            )}
                                          </button>
                                        </div>
                                      );
                                    })}
                                  </div>
                                )}

                                {/* This event is one file. The toggle goes back to parts. */}
                                {showFullEventToggle && (
                                  <div className="flex flex-wrap items-center gap-3 px-4 py-1 pl-12 bg-gray-900/30 border-t border-red-900/10 text-xs">
                                    <div className="flex items-center gap-2">
                                      <button
                                        onClick={() => setFullEvent(event, false)}
                                        className="focus:outline-none flex-shrink-0 p-1 sm:p-0 -ml-1 sm:ml-0"
                                        disabled={updateEventPartsMutation.isPending}
                                        title="Click to go back to parts. Your earlier part choices come back."
                                      >
                                        <CheckCircleIcon className="w-4 h-4 sm:w-3.5 sm:h-3.5 text-green-500" />
                                      </button>
                                      <span className="text-gray-300">Full Event</span>
                                      <span className="text-gray-600" aria-hidden="true">•</span>
                                      <span className="text-gray-500">Whole card as one file, not as parts</span>
                                    </div>
                                  </div>
                                )}
                              </div>
                            );
                          })}
                        </div>
                      </div>
                    )}

                    {/* Season Events - Spacious View */}
                    {isExpanded && !seasonIsLoading && !compactView && (
                      <div className="divide-y divide-red-900/30">
                        {seasonEvents.map(event => {
                const hasFile = event.hasFile;
                const eventDate = new Date(event.eventDate);
                const isPast = eventDate < new Date();
                const cardLifecycle = getEventLifecycle({ status: event.status, eventDate: event.eventDate, hasFile });
                const lastSearch = hasFile || cardLifecycle === 'cancelled' || cardLifecycle === 'postponed'
                  ? undefined : latestSearches?.[event.id];

                return (
                  <div
                    key={event.id}
                    id={`event-row-${event.id}`}
                    className={`hover:bg-gray-800/50 transition-colors ${highlightedEventId === event.id ? 'bg-red-900/30 ring-1 ring-red-500/60' : ''}`}
                  >
                    {/* Event Row */}
                    <div className="p-3 md:p-4 md:flex md:flex-wrap md:items-start md:gap-4">
                      <div className="min-w-0 flex-1 md:basis-80">
                      {/* Event Header */}
                      <div className="flex items-center gap-2 md:gap-4">
                        {/* Monitor Toggle */}
                        <button
                          onClick={() => toggleMonitorMutation.mutate({
                            eventId: event.id,
                            monitored: !event.monitored,
                            monitoredParts: league?.monitoredParts
                          })}
                          className="focus:outline-none focus:ring-2 focus:ring-red-500 rounded flex-shrink-0"
                          disabled={toggleMonitorMutation.isPending}
                          title={event.monitored ? 'Monitored, click to unmonitor' : 'Unmonitored, click to monitor'}
                        >
                          {event.monitored ? (
                            <CheckCircleIcon className="w-5 h-5 md:w-6 md:h-6 text-green-500" />
                          ) : (
                            <div className="w-5 h-5 md:w-6 md:h-6 rounded-full border-2 border-gray-600" />
                          )}
                        </button>

                        {/* Event Thumbnail - prefer the 16:9 event still over the
                            poster so nothing gets cropped; TSDB carries a thumb
                            for almost every event while posters are sparser */}
                        <EventThumb
                          src={event.thumbUrl || event.images?.[0]}
                          className="w-16 h-9 md:w-[4.9rem] md:h-11"
                          iconClass="w-5 h-5 md:w-6 md:h-6"
                        />

                        {/* Event Title */}
                        <div className="flex-1 min-w-0">
                          <h3 className="text-sm md:text-lg font-semibold text-white truncate">
                            {event.title}
                          </h3>
                        </div>

                        {/* Event Status Badge - Shows search/download/import progress */}
                        {/* Show for non-fighting sports, OR fighting sports without multi-part (e.g., DWCS) */}
                        {/* Shows even when hasFile=true for upgrade scenarios */}
                        {!eventShowsParts(event) && (
                          <EventStatusBadge
                            eventId={event.id}
                            searchQueue={searchQueue}
                            downloadQueue={downloadQueue}
                          />
                        )}

                        {/* File Status Badge - Click to view/manage files */}
                        {/* Only show if there's no active status (status badge takes priority during search/download) */}
                        {hasFile && (
                          <button
                            onClick={() => setFileDetailModal({
                              isOpen: true,
                              eventId: event.id,
                              eventTitle: event.title,
                              files: event.files || [],
                              isFightingSport: isFightingSport(event.sport),
                            })}
                            className="px-3 py-1 bg-green-600 hover:bg-green-700 text-white text-xs font-semibold rounded transition-colors flex items-center gap-1.5"
                            title="Click to view and manage downloaded files"
                          >
                            <FilmIcon className="w-3.5 h-3.5" />
                            {fileCountLabel(event.files)}
                          </button>
                        )}
                      </div>

                      {/* Event Details */}
                      <div className="ml-7 md:ml-10 mt-2 space-y-1">
                        <div className="flex flex-wrap items-center gap-2 md:gap-3 text-xs md:text-sm text-gray-400">
                          <span>{formatEventDate(event, timezone, {
                            year: 'numeric',
                            month: 'short',
                            day: 'numeric'
                          })}</span>

                          {/* Season/Episode Number (Plex format) */}
                          {event.seasonNumber && event.episodeNumber && (
                            <span className="px-2 py-0.5 bg-blue-600/20 text-blue-400 rounded font-mono">
                              S{event.seasonNumber}E{String(event.episodeNumber).padStart(2, '0')}
                            </span>
                          )}

                          {/* Status badge - the clock fills in what the status has not caught up with */}
                          {(() => {
                            const lifecycle = getEventLifecycle({ status: event.status, eventDate: event.eventDate, hasFile: event.hasFile });
                            const isCancelled = lifecycle === 'cancelled';
                            const isPostponed = lifecycle === 'postponed';
                            const isCompleted = lifecycle === 'completed';
                            const isLive = lifecycle === 'live';
                            const isNotStarted = lifecycle === 'upcoming';

                            if (isCancelled) {
                              return (
                                <span className="px-2 py-0.5 rounded bg-red-600/20 text-red-400 line-through" title="Cancelled — this event will not occur.">
                                  Cancelled
                                </span>
                              );
                            } else if (isPostponed) {
                              return (
                                <span className="px-2 py-0.5 rounded bg-yellow-600/20 text-yellow-400" title="Postponed — event has been delayed.">
                                  Postponed
                                </span>
                              );
                            } else if (isCompleted) {
                              return (
                                <span className="px-2 py-0.5 rounded bg-blue-600/20 text-blue-400">
                                  Completed
                                </span>
                              );
                            } else if (isLive) {
                              return (
                                <span className="px-2 py-0.5 rounded bg-green-600/20 text-green-400">
                                  Live
                                </span>
                              );
                            } else if (isNotStarted) {
                              return (
                                <span className="px-2 py-0.5 rounded bg-gray-600/20 text-gray-400">
                                  Not Started
                                </span>
                              );
                            } else if (event.status) {
                              return (
                                <span className="px-2 py-0.5 rounded bg-gray-600/20 text-gray-400">
                                  {event.status}
                                </span>
                              );
                            }
                            return null;
                          })()}
                        </div>

                        {needsAttention(lastSearch) && (
                          <LastSearchLine record={lastSearch} eventTitle={event.title} />
                        )}

                        {/* Team Names */}
                        {event.homeTeamName && event.awayTeamName && (
                          <div className="text-xs md:text-sm text-gray-300">
                            {event.homeTeamName} vs {event.awayTeamName}
                            {event.homeScore !== undefined && event.awayScore !== undefined && (
                              <span
                                className="ml-2 text-gray-400 cursor-pointer select-none inline-block transition-all duration-200"
                                style={{ filter: revealedScores.has(event.id) ? 'none' : 'blur(5px)' }}
                                onClick={(e) => {
                                  e.stopPropagation();
                                  setRevealedScores(prev => {
                                    const next = new Set(prev);
                                    if (next.has(event.id)) {
                                      next.delete(event.id);
                                    } else {
                                      next.add(event.id);
                                    }
                                    return next;
                                  });
                                }}
                                title={revealedScores.has(event.id) ? 'Click to hide score' : 'Click to reveal score'}
                              >
                                ({event.homeScore} - {event.awayScore})
                              </span>
                            )}
                          </div>
                        )}

                        {event.venue && (
                          <div className="text-xs md:text-sm text-gray-400 hidden sm:block">
                            {event.venue}
                            {event.location && `, ${event.location}`}
                          </div>
                        )}
                      </div>
                      </div>{/* end flex-1 wrapper */}

                      {/* Event Actions */}
                      <div className="flex flex-wrap items-center gap-2 md:gap-3 mt-3 md:mt-0 ml-7 md:ml-0 flex-shrink-0">
                            {/* Quality Profile Dropdown */}
                            <div className="flex-1 max-w-[150px] md:max-w-xs">
                              <select
                                value={event.qualityProfileId || league?.qualityProfileId || ''}
                                onChange={(e) => updateQualityMutation.mutate({
                                  eventId: event.id,
                                  qualityProfileId: e.target.value ? Number(e.target.value) : null
                                })}
                                className="w-full px-2 md:px-3 py-1 md:py-1.5 bg-gray-800 border border-gray-700 text-gray-200 text-xs md:text-sm rounded focus:outline-none focus:ring-2 focus:ring-red-500"
                                disabled={updateQualityMutation.isPending}
                              >
                                <option value="">
                                  {league?.qualityProfileId
                                    ? `League (${Array.isArray(qualityProfiles) ? qualityProfiles.find(p => p.id === league.qualityProfileId)?.name || '?' : '?'})`
                                    : 'No Profile'}
                                </option>
                                {Array.isArray(qualityProfiles) && qualityProfiles.map(profile => (
                                  <option key={profile.id} value={profile.id}>
                                    {profile.name}
                                    {event.qualityProfileId === profile.id && ' (Custom)'}
                                  </option>
                                ))}
                              </select>
                            </div>

                            {/* Search Buttons - Hidden for fighting sports with multi-part episodes (show per-part buttons instead) */}
                            {/* Show for non-fighting sports, OR fighting sports without multi-part (e.g., DWCS/Contender Series) */}
                            {!eventShowsParts(event) && (
                              <>
                                <button
                                  onClick={() => handleManualSearch(event.id, event.title, undefined, event.files)}
                                  className="px-2 md:px-4 py-1 md:py-1.5 bg-gray-700 hover:bg-gray-600 text-white text-xs md:text-sm font-medium rounded transition-colors flex items-center gap-1 md:gap-2"
                                  title="Manual Search - Browse and select from available releases"
                                >
                                  <UserIcon className="w-3.5 h-3.5 md:w-4 md:h-4" />
                                  <span className="hidden sm:inline">Manual</span>
                                </button>

                                <button
                                  onClick={() => handleAutomaticSearch(event.id, event.title, event.qualityProfileId || league?.qualityProfileId)}
                                  disabled={getSearchStatus(event.id) !== 'idle'}
                                  className="px-2 md:px-4 py-1 md:py-1.5 bg-red-600 hover:bg-red-700 disabled:bg-red-600/50 disabled:cursor-not-allowed text-white text-xs md:text-sm font-medium rounded transition-colors flex items-center gap-1 md:gap-2"
                                  title="Search for monitored event"
                                >
                                  {getSearchStatus(event.id) !== 'idle' ? (
                                    <ArrowPathIcon className="w-3.5 h-3.5 md:w-4 md:h-4 animate-spin" />
                                  ) : (
                                    <MagnifyingGlassIcon className="w-3.5 h-3.5 md:w-4 md:h-4" />
                                  )}
                                  <span className="hidden sm:inline">{getSearchStatus(event.id) !== 'idle' ? '...' : 'Auto'}</span>
                                </button>
                              </>
                            )}
                          </div>

                          {/* Fight Card Parts (for fighting sports with multi-part episodes enabled) */}
                          {/* DWCS/Contender Series events don't have parts - eventHasMultiPart returns false for them */}
                          {eventShowsParts(event) && (
                            <div className="mt-3 space-y-2 ml-7 md:ml-10 md:mt-4 md:basis-full md:space-y-3">
                              {/* The Full Event row. A search without a part lists releases of the whole card. */}
                              <div className="flex flex-wrap items-center gap-2 md:gap-3">
                                <button
                                  onClick={() => setFullEvent(event, true)}
                                  className="focus:outline-none focus:ring-2 focus:ring-red-500 rounded flex-shrink-0"
                                  disabled={updateEventPartsMutation.isPending}
                                  title="Click to download the whole card as one file. This clears the part choices."
                                >
                                  <div className="w-4 h-4 md:w-5 md:h-5 rounded-full border-2 border-gray-600" />
                                </button>
                                <div className="flex-1 flex flex-wrap items-center gap-1 md:gap-2 min-w-0">
                                  <span className="text-xs md:text-sm font-medium text-white">Full Event</span>
                                </div>
                                <button
                                  // Compare against full-event files only. A part file is not the same release.
                                  onClick={() => handleManualSearch(event.id, event.title, undefined, event.files?.filter(f => !f.partName), true)}
                                  className="px-2 md:px-4 py-1 md:py-1.5 bg-gray-700 hover:bg-gray-600 text-white text-xs md:text-sm font-medium rounded transition-colors flex items-center gap-1 md:gap-2"
                                  title="Manual Search - Browse and select releases of the full event"
                                >
                                  <UserIcon className="w-3.5 h-3.5 md:w-4 md:h-4" />
                                  <span className="hidden sm:inline">Manual</span>
                                </button>
                                <button
                                  onClick={() => handleAutomaticSearch(event.id, event.title, event.qualityProfileId || league?.qualityProfileId, FULL_EVENT_PART)}
                                  disabled={getSearchStatus(event.id, FULL_EVENT_PART) !== 'idle'}
                                  className="px-2 md:px-4 py-1 md:py-1.5 bg-red-600 hover:bg-red-700 disabled:bg-red-600/50 disabled:cursor-not-allowed text-white text-xs md:text-sm font-medium rounded transition-colors flex items-center gap-1 md:gap-2"
                                  title="Search for the whole card as one file"
                                >
                                  {getSearchStatus(event.id, FULL_EVENT_PART) !== 'idle' ? (
                                    <ArrowPathIcon className="w-3.5 h-3.5 md:w-4 md:h-4 animate-spin" />
                                  ) : (
                                    <MagnifyingGlassIcon className="w-3.5 h-3.5 md:w-4 md:h-4" />
                                  )}
                                  <span className="hidden sm:inline">{getSearchStatus(event.id, FULL_EVENT_PART) !== 'idle' ? '...' : 'Auto'}</span>
                                </button>
                              </div>
                              {getEventParts(event).map((part) => {
                                // monitoredParts values:
                                // - null/undefined = ALL parts monitored (default)
                                // - '' (empty string) = NO parts monitored
                                // - 'Part1,Part2' = specific parts monitored
                                // Use event's setting if set, otherwise fall back to league's setting
                                const monitoredParts = event.monitoredParts !== null && event.monitoredParts !== undefined
                                  ? event.monitoredParts
                                  : (league?.monitoredParts ?? null);
                                // Only null/undefined means all parts - empty string means NONE
                                const isAllPartsMonitored = monitoredParts === null || monitoredParts === undefined;
                                const partsArray = monitoredParts ? monitoredParts.split(',').map((p: string) => p.trim()).filter(Boolean) : [];

                                // Find part status from backend (pre-computed with correct monitoring state)
                                const partStatus = event.partStatuses?.find(ps => ps.partName === part.name);

                                // Use backend's pre-computed monitoring status which correctly handles:
                                // - If event is unmonitored, all parts are unmonitored
                                // - If event is monitored, respects monitoredParts selection
                                // Fallback to client-side calculation only if partStatuses unavailable
                                const isPartMonitored = partStatus?.monitored ?? (event.monitored && (isAllPartsMonitored || partsArray.includes(part.name)));

                                // Find if this part has a downloaded file
                                const partFile = partStatus?.file ?? event.files?.find(f => f.partName === part.name && f.exists);

                                return (
                                  <div key={part.name} className="flex flex-wrap items-center gap-2 md:gap-3">
                                    {/* Part Monitor Toggle */}
                                    <button
                                      onClick={() => {
                                        let newParts: string[];
                                        const eventParts = getEventParts(event);
                                        if (isPartMonitored) {
                                          // Unmonitoring a part
                                          if (isAllPartsMonitored) {
                                            // Currently all parts are monitored (null) - need to explicitly list the OTHER parts
                                            newParts = eventParts.map(p => p.name).filter(name => name !== part.name);
                                          } else {
                                            // Remove this part from the existing list
                                            newParts = partsArray.filter((p: string) => p !== part.name);
                                          }
                                        } else {
                                          // Monitoring a part - add it to the list
                                          newParts = [...partsArray, part.name];
                                        }
                                        // When all parts are selected, send null (means "all parts")
                                        // When no parts are selected, send '' (empty string means "no parts")
                                        // When some parts selected, send comma-separated list
                                        const allPartNames = eventParts.map(p => p.name);
                                        const allPartsSelected = newParts.length === allPartNames.length &&
                                          allPartNames.every(name => newParts.includes(name));

                                        updateEventPartsMutation.mutate({
                                          eventId: event.id,
                                          monitoredParts: allPartsSelected ? null : (newParts.length > 0 ? newParts.join(',') : '')
                                        });
                                      }}
                                      className="focus:outline-none focus:ring-2 focus:ring-red-500 rounded flex-shrink-0"
                                      disabled={updateEventPartsMutation.isPending}
                                      title={isPartMonitored ? `${part.label}: Monitored, click to unmonitor` : `${part.label}: Unmonitored, click to monitor`}
                                    >
                                      {isPartMonitored ? (
                                        <CheckCircleIcon className="w-4 h-4 md:w-5 md:h-5 text-green-500" />
                                      ) : (
                                        <div className="w-4 h-4 md:w-5 md:h-5 rounded-full border-2 border-gray-600" />
                                      )}
                                    </button>

                                    {/* Part Name and File/Status Display */}
                                    <div className="flex-1 flex flex-wrap items-center gap-1 md:gap-2 min-w-0">
                                      <span className={`text-xs md:text-sm font-medium ${isPartMonitored ? 'text-white' : 'text-gray-500'}`}>
                                        {part.label}
                                      </span>
                                      {/* Show file info if downloaded, otherwise show status badge for search/download progress */}
                                      {partFile ? (
                                        <span className="text-xs text-gray-400 flex items-center gap-1 md:gap-1.5">
                                          <FilmIcon className="w-3 h-3 md:w-3.5 md:h-3.5 text-green-500" />
                                          {partFile.quality && <span className="text-blue-400 hidden sm:inline">{partFile.quality}</span>}
                                          <span className="hidden sm:inline">({formatFileSize(partFile.size)})</span>
                                          {partFile.customFormatScore !== undefined && partFile.customFormatScore !== 0 && (
                                            <span className={`px-1 md:px-1.5 py-0.5 rounded text-xs font-medium hidden md:inline ${
                                              partFile.customFormatScore > 0
                                                ? 'bg-green-900/40 text-green-400'
                                                : 'bg-red-900/40 text-red-400'
                                            }`}>
                                              CF: {partFile.customFormatScore > 0 ? '+' : ''}{partFile.customFormatScore}
                                            </span>
                                          )}
                                        </span>
                                      ) : (
                                        <EventStatusBadge
                                          eventId={event.id}
                                          part={part.name}
                                          searchQueue={searchQueue}
                                          downloadQueue={downloadQueue}
                                        />
                                      )}
                                    </div>

                                    {/* Delete Part File Button (if file exists) */}
                                    {partFile && (
                                      <button
                                        onClick={() => {
                                          if (confirm(`Delete the downloaded file for ${part.label}? This cannot be undone.`)) {
                                            deleteEventFileMutation.mutate({
                                              eventId: event.id,
                                              fileId: partFile.id
                                            });
                                          }
                                        }}
                                        className="p-1 md:p-1.5 text-gray-400 hover:text-red-400 hover:bg-red-600/10 rounded transition-colors"
                                        disabled={deleteEventFileMutation.isPending}
                                        title={`Delete ${part.label} file`}
                                      >
                                        <TrashIcon className="w-3.5 h-3.5 md:w-4 md:h-4" />
                                      </button>
                                    )}

                                    {/* Part Manual Search */}
                                    <button
                                      onClick={() => handleManualSearch(event.id, event.title, part.name, event.files)}
                                      className="px-2 md:px-4 py-1 md:py-1.5 bg-gray-700 hover:bg-gray-600 text-white text-xs md:text-sm font-medium rounded transition-colors flex items-center gap-1 md:gap-2"
                                      title={`Manual Search - Browse and select ${part.label} releases`}
                                    >
                                      <UserIcon className="w-3.5 h-3.5 md:w-4 md:h-4" />
                                      <span className="hidden sm:inline">Manual</span>
                                    </button>

                                    {/* Part Auto Search */}
                                    <button
                                      onClick={() => handleAutomaticSearch(event.id, event.title, event.qualityProfileId || league?.qualityProfileId, part.name)}
                                      disabled={getSearchStatus(event.id, part.name) !== 'idle'}
                                      className="px-2 md:px-4 py-1 md:py-1.5 bg-red-600 hover:bg-red-700 disabled:bg-red-600/50 disabled:cursor-not-allowed text-white text-xs md:text-sm font-medium rounded transition-colors flex items-center gap-1 md:gap-2"
                                      title={`Search for monitored ${part.label}`}
                                    >
                                      {getSearchStatus(event.id, part.name) !== 'idle' ? (
                                        <ArrowPathIcon className="w-3.5 h-3.5 md:w-4 md:h-4 animate-spin" />
                                      ) : (
                                        <MagnifyingGlassIcon className="w-3.5 h-3.5 md:w-4 md:h-4" />
                                      )}
                                      <span className="hidden sm:inline">{getSearchStatus(event.id, part.name) !== 'idle' ? '...' : 'Auto'}</span>
                                    </button>
                                  </div>
                                );
                              })}

                              {/* Part Mismatch Warning */}
                              {(() => {
                                const warnings = getPartMismatchWarnings(event.files);
                                if (warnings.length === 0) return null;
                                return (
                                  <div className="mt-3 p-3 bg-yellow-900/20 border border-yellow-600/30 rounded-lg">
                                    <div className="flex items-start gap-2">
                                      <ExclamationTriangleIcon className="w-5 h-5 text-yellow-500 flex-shrink-0 mt-0.5" />
                                      <div>
                                        <p className="text-yellow-400 text-sm font-medium mb-1">
                                          Part files may not play back-to-back correctly in Plex
                                        </p>
                                        <ul className="text-yellow-300/80 text-xs space-y-0.5">
                                          {warnings.map((warning, idx) => (
                                            <li key={idx}>• {warning}</li>
                                          ))}
                                        </ul>
                                        <p className="text-yellow-300/60 text-xs mt-2">
                                          For seamless playback, all parts should have the same quality, codec, and source.
                                        </p>
                                      </div>
                                    </div>
                                  </div>
                                );
                              })()}
                            </div>
                          )}

                          {/* This event is one file. The toggle goes back to parts. */}
                          {showsFullEventToggle(event) && (
                            <div className="mt-3 ml-7 md:ml-10 md:mt-4 md:basis-full">
                              <div className="flex flex-wrap items-center gap-2 md:gap-3">
                                <button
                                  onClick={() => setFullEvent(event, false)}
                                  className="focus:outline-none focus:ring-2 focus:ring-red-500 rounded flex-shrink-0"
                                  disabled={updateEventPartsMutation.isPending}
                                  title="Click to go back to parts. Your earlier part choices come back."
                                >
                                  <CheckCircleIcon className="w-4 h-4 md:w-5 md:h-5 text-green-500" />
                                </button>
                                <div className="flex-1 flex flex-wrap items-center gap-1 md:gap-2 min-w-0">
                                  <span className="text-xs md:text-sm font-medium text-white">Full Event</span>
                                  <span className="text-xs text-gray-600" aria-hidden="true">•</span>
                                  <span className="text-xs text-gray-400">Whole card as one file, not as parts</span>
                                </div>
                              </div>
                            </div>
                          )}
                      </div>
                    </div>
                );
              })}
                      </div>
                    )}
                  </div>
                );
              })}

            </div>
          )}
        </div>

      {/* Manual Search Modal */}
      <ManualSearchModal
        isOpen={manualSearchModal.isOpen}
        onClose={() => setManualSearchModal({ ...manualSearchModal, isOpen: false })}
        eventId={manualSearchModal.eventId}
        eventTitle={manualSearchModal.eventTitle}
        part={manualSearchModal.part}
        existingFiles={manualSearchModal.existingFiles}
        wholeEvent={manualSearchModal.wholeEvent}
      />

      {/* Event File Detail Modal */}
      <EventFileDetailModal
        isOpen={fileDetailModal.isOpen}
        onClose={() => setFileDetailModal({ ...fileDetailModal, isOpen: false })}
        eventId={fileDetailModal.eventId}
        eventTitle={fileDetailModal.eventTitle}
        files={fileDetailModal.files}
        leagueId={id}
        isFightingSport={fileDetailModal.isFightingSport}
      />

      {/* League Files Modal - View all files for league or season */}
      {league && (
        <LeagueFilesModal
          isOpen={leagueFilesModal.isOpen}
          onClose={() => setLeagueFilesModal({ isOpen: false })}
          leagueId={league.id}
          leagueName={league.name}
          season={leagueFilesModal.season}
        />
      )}

      {/* Team Aliases Modal */}
      {league && (
        <TeamAliasesModal
          isOpen={showTeamAliasesModal}
          onClose={() => setShowTeamAliasesModal(false)}
          leagueId={league.id}
          leagueName={league.name}
        />
      )}

      {/* Season Search Modal */}
      {league && (
        <SeasonSearchModal
          isOpen={seasonSearchModal.isOpen}
          onClose={() => setSeasonSearchModal({ isOpen: false, season: '' })}
          leagueId={league.id}
          leagueName={league.name}
          season={seasonSearchModal.season}
          qualityProfileId={league.qualityProfileId}
        />
      )}

      {/* Scan Results Modal */}
      {scanResults && (
        <div className="fixed inset-0 bg-black/70 flex items-center justify-center z-50">
          <div className="bg-gray-900 border border-red-900/50 rounded-lg max-w-4xl w-full mx-4 shadow-2xl max-h-[80vh] flex flex-col">
            <div className="p-4 border-b border-red-900/30 flex items-center justify-between">
              <div>
                <h3 className="text-lg font-semibold text-white">Scan Results</h3>
                <p className="text-sm text-gray-400">{scanResults.length} file{scanResults.length !== 1 ? 's' : ''} discovered</p>
              </div>
              <button
                onClick={() => setScanResults(null)}
                className="text-gray-400 hover:text-white transition-colors"
              >
                <span className="text-xl">&times;</span>
              </button>
            </div>
            <div className="overflow-y-auto flex-1 divide-y divide-red-900/20">
              {scanResults.map((file) => (
                <div key={file.id} className="p-3 hover:bg-gray-800/50 transition-colors">
                  <div className="flex items-center justify-between gap-3">
                    <div className="flex-1 min-w-0">
                      <p className="text-sm text-white truncate">{file.title}</p>
                      <div className="flex items-center gap-2 mt-1 text-xs text-gray-400">
                        {file.quality && (
                          <span className="px-1.5 py-0.5 bg-blue-600/20 text-blue-400 rounded">{file.quality}</span>
                        )}
                        <span>{(file.size / (1024 * 1024 * 1024)).toFixed(2)} GB</span>
                        {file.suggestedEventTitle && (
                          <>
                            <span className="text-gray-600">→</span>
                            <span className={file.suggestionConfidence >= 70 ? 'text-green-400' : file.suggestionConfidence >= 40 ? 'text-yellow-400' : 'text-orange-400'}>
                              {file.suggestedEventTitle} ({Math.min(file.suggestionConfidence, 100)}%)
                            </span>
                          </>
                        )}
                        {!file.suggestedEventTitle && (
                          <span className="text-orange-400">No match found</span>
                        )}
                      </div>
                    </div>
                    <button
                      onClick={() => setImportModalPendingImport({
                        id: file.id,
                        title: file.title,
                        filePath: file.filePath,
                        size: file.size,
                        quality: file.quality,
                        qualityScore: 0,
                        suggestedEventId: file.suggestedEventId,
                        suggestionConfidence: file.suggestionConfidence,
                        detected: new Date().toISOString(),
                      })}
                      className="px-3 py-1.5 bg-green-600 hover:bg-green-700 text-white text-xs font-medium rounded transition-colors flex-shrink-0"
                    >
                      Import
                    </button>
                  </div>
                </div>
              ))}
            </div>
            <div className="p-3 border-t border-red-900/30 flex justify-end">
              <button
                onClick={() => setScanResults(null)}
                className="px-4 py-2 bg-gray-700 hover:bg-gray-600 text-white text-sm font-medium rounded transition-colors"
              >
                Close
              </button>
            </div>
          </div>
        </div>
      )}

      {/* Manual Import Modal (for scan results approval) */}
      {importModalPendingImport && (
        <ManualImportModal
          pendingImport={importModalPendingImport}
          onClose={() => setImportModalPendingImport(null)}
          onSuccess={() => {
            setImportModalPendingImport(null);
            // Remove the imported file from scan results
            setScanResults(prev => prev ? prev.filter(f => f.id !== importModalPendingImport.id) : null);
            // Refresh league data to show updated file status
            queryClient.invalidateQueries({ queryKey: ['league', id] });
            queryClient.invalidateQueries({ queryKey: ['league-season-events', id] });
            queryClient.invalidateQueries({ queryKey: ['league-seasons', id] });
          }}
        />
      )}

      {/* Edit Teams Modal - Always rendered, uses show prop for proper transition cleanup */}
      <AddLeagueModal
        league={editModalDataRef.current?.league || null}
        isOpen={isEditTeamsModalOpen}
        onClose={closeEditModal}
        onAdd={handleEditLeagueSettings}
        isAdding={updateLeagueSettingsMutation.isPending}
        editMode={true}
        leagueId={editModalDataRef.current?.leagueId || null}
      />

      {/* Refresh Scope Modal - asks user whether to refresh current or all seasons */}
      <RefreshScopeModal
        isOpen={isRefreshScopeModalOpen}
        onClose={() => setIsRefreshScopeModalOpen(false)}
        onConfirm={handleRefreshEvents}
        leagueName={league?.name}
      />

      {/* Delete Confirmation Modal */}
      {showDeleteConfirm && deleteModalDataRef.current && (
        <div className="fixed inset-0 bg-black/70 flex items-center justify-center z-50">
          <div className="bg-gray-900 border border-red-900/50 rounded-lg p-6 max-w-lg w-full mx-4 shadow-2xl">
            <h2 className="text-xl font-bold text-white mb-4">Remove League from Sportarr?</h2>

            <p className="text-gray-400 mb-4">
              This will remove <span className="text-white font-medium">"{deleteModalDataRef.current.name}"</span>
              {deleteModalDataRef.current.eventCount > 0 && (
                <> and all <span className="text-white font-medium">{deleteModalDataRef.current.eventCount}</span> event{deleteModalDataRef.current.eventCount !== 1 ? 's' : ''}</>
              )} from Sportarr's library.
            </p>

            <p className="text-gray-500 text-sm mb-4">
              By default, your downloaded files will remain on disk.
            </p>

            {/* Delete folder checkbox */}
            <label className="flex items-start gap-3 mb-6 cursor-pointer group">
              <div className="relative flex items-center">
                <input
                  type="checkbox"
                  checked={deleteLeagueFolder}
                  onChange={(e) => setDeleteLeagueFolder(e.target.checked)}
                  className="sr-only"
                />
                <div className={`w-5 h-5 rounded border-2 flex items-center justify-center transition-colors ${
                  deleteLeagueFolder
                    ? 'bg-red-600 border-red-600'
                    : 'border-gray-500 group-hover:border-gray-400'
                }`}>
                  {deleteLeagueFolder && (
                    <CheckIcon className="h-3 w-3 text-white" />
                  )}
                </div>
              </div>
              <div>
                <span className="text-white font-medium">Also delete league folder and all files</span>
                <p className="text-gray-500 text-sm">This will permanently delete all media files for this league from disk.</p>
              </div>
            </label>

            {/* Warning for delete files */}
            {deleteLeagueFolder && (
              <div className="bg-red-900/30 border border-red-600/50 rounded-lg p-3 mb-4">
                <p className="text-red-400 text-sm">
                  <strong>Warning:</strong> This action cannot be undone. All media files in the league folder will be permanently deleted.
                </p>
              </div>
            )}

            {/* Dialog buttons */}
            <div className="flex justify-end gap-3">
              <button
                onClick={closeDeleteConfirm}
                disabled={deleteLeagueMutation.isPending}
                className="px-4 py-2 bg-gray-700 text-white rounded-lg hover:bg-gray-600 font-semibold transition-colors disabled:opacity-50"
              >
                Cancel
              </button>
              <button
                onClick={() => {
                  deleteLeagueMutation.mutate(deleteLeagueFolder);
                }}
                disabled={deleteLeagueMutation.isPending}
                className="px-4 py-2 bg-red-600 text-white rounded-lg hover:bg-red-700 font-semibold transition-colors disabled:opacity-50"
              >
                {deleteLeagueMutation.isPending ? 'Removing...' : (deleteLeagueFolder ? 'Remove & Delete Files' : 'Remove League')}
              </button>
            </div>
          </div>
        </div>
      )}

      {/* Move League Modal */}
      {showMoveModal && league && (
        <div className="fixed inset-0 bg-black/70 flex items-center justify-center z-50">
          <div className="bg-gray-900 border border-red-900/50 rounded-lg p-6 max-w-lg w-full mx-4 shadow-2xl">
            <h2 className="text-xl font-bold text-white mb-4">Move League to a Different Root Folder</h2>
            <p className="text-gray-400 mb-4">
              Choose where <span className="text-white font-medium">"{league.name}"</span> should live going forward. New events imported into this league will be placed under the selected root folder.
            </p>

            <label className="block text-sm font-medium text-gray-300 mb-2">Target Root Folder</label>
            <select
              value={moveTargetRootId ?? ''}
              onChange={(e) => setMoveTargetRootId(e.target.value ? parseInt(e.target.value) : null)}
              disabled={isMoving}
              className="w-full px-3 py-2 mb-4 bg-black border border-red-900/30 rounded-lg text-white focus:outline-none focus:border-red-600 focus:ring-1 focus:ring-red-600 disabled:opacity-50"
            >
              <option value="">Select a root folder…</option>
              {rootFolders.map(rf => {
                const freeGiB = rf.freeSpace > 0 ? (rf.freeSpace / (1024 ** 3)).toFixed(1) : '?';
                const status = rf.accessible ? '' : ' (inaccessible)';
                const current = rf.id === league.rootFolderId ? ' • current' : '';
                return (
                  <option key={rf.id} value={rf.id} disabled={!rf.accessible}>
                    {rf.path} — {freeGiB} GiB free{status}{current}
                  </option>
                );
              })}
            </select>

            <label className="flex items-start gap-3 mb-4 cursor-pointer group">
              <div className="relative flex items-center">
                <input
                  type="checkbox"
                  checked={moveFiles}
                  onChange={(e) => setMoveFiles(e.target.checked)}
                  disabled={isMoving}
                  className="sr-only"
                />
                <div className={`w-5 h-5 rounded border-2 flex items-center justify-center transition-colors ${
                  moveFiles
                    ? 'bg-red-600 border-red-600'
                    : 'border-gray-500 group-hover:border-gray-400'
                }`}>
                  {moveFiles && <CheckIcon className="h-3 w-3 text-white" />}
                </div>
              </div>
              <div>
                <span className="text-white font-medium">Move existing files to the new folder</span>
                <p className="text-gray-500 text-sm">
                  When checked, the league's on-disk media folder is moved to the new root and every file path is updated. When unchecked, only the binding changes — existing files stay where they are and you take responsibility for relocating them manually.
                </p>
              </div>
            </label>

            {moveError && (
              <div className="bg-red-900/30 border border-red-600/50 rounded-lg p-3 mb-4">
                <p className="text-red-400 text-sm whitespace-pre-wrap">{moveError}</p>
              </div>
            )}

            <div className="flex justify-end gap-3">
              <button
                onClick={closeMoveModal}
                disabled={isMoving}
                className="px-4 py-2 bg-gray-700 text-white rounded-lg hover:bg-gray-600 font-semibold transition-colors disabled:opacity-50"
              >
                Cancel
              </button>
              {canReorganize && (
                <button
                  onClick={submitReorganize}
                  disabled={isMoving || moveTargetRootId == null}
                  className="px-4 py-2 bg-amber-600 text-white rounded-lg hover:bg-amber-700 font-semibold transition-colors disabled:opacity-50"
                  title="Move every file that currently lives outside the target root onto the target, preserving each file's relative path under its current root."
                >
                  {isMoving ? 'Reorganizing…' : 'Reorganize and Move'}
                </button>
              )}
              <button
                onClick={submitMove}
                disabled={isMoving || moveTargetRootId == null || moveTargetRootId === league.rootFolderId}
                className="px-4 py-2 bg-red-600 text-white rounded-lg hover:bg-red-700 font-semibold transition-colors disabled:opacity-50"
              >
                {isMoving ? 'Moving…' : (moveFiles ? 'Move League & Files' : 'Update Binding')}
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  );
}

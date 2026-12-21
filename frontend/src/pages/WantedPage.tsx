import React, { useState, useEffect, useCallback } from 'react';
import { toast } from 'sonner';
import {
  MagnifyingGlassIcon,
  ExclamationCircleIcon,
  ClockIcon,
  UserIcon,
  QueueListIcon,
  EyeIcon,
  EyeSlashIcon,
} from '@heroicons/react/24/outline';
import CompactTableFrame from '../components/CompactTableFrame';
import PageHeader from '../components/PageHeader';
import PageShell from '../components/PageShell';
import SegmentedTabs from '../components/SegmentedTabs';
import SortableFilterableHeader from '../components/SortableFilterableHeader';
import ColumnPicker from '../components/ColumnPicker';
import { useCompactView } from '../hooks/useCompactView';
import { useTableSortFilter, applyTableSortFilter } from '../hooks/useTableSortFilter';
import { useColumnVisibility } from '../hooks/useColumnVisibility';
import ManualSearchModal from '../components/ManualSearchModal';
import LastSearchLine from '../components/LastSearchLine';
import { needsAttention, newestCompletion, useLatestSearches } from '../api/searchHistory';
import { useSearchQueueStatus } from '../api/hooks';
import { apiGet, apiPost, apiPut } from '../utils/api';
import { formatTimeInTimezone, dayDifferenceInTimezone } from '../utils/timezone';
import { useUISettings } from '../hooks/useUISettings';
import { BADGE_AMBER, BADGE_BLUE, BUTTON_BASE, BUTTON_ICON_INFO, BUTTON_ICON_SECONDARY, BUTTON_ICON_WARNING, BUTTON_SECONDARY, TABLE_ROW_HOVER } from '../utils/designTokens';

type TabType = 'missing' | 'cutoff-unmet';

interface Event {
  id: number;
  title: string;
  sport: string;
  leagueId?: number;
  leagueName?: string;
  homeTeamId?: number;
  homeTeamName?: string;
  awayTeamId?: number;
  awayTeamName?: string;
  season?: string;
  round?: string;
  eventDate: string;
  broadcastDate?: string | null;
  venue?: string;
  location?: string;
  broadcast?: string;
  monitored: boolean;
  hasFile: boolean;
  filePath?: string;
  quality?: string;
  qualityProfileId?: number;
  images: string[];
  added: string;
  lastUpdate?: string;
  homeScore?: string;
  awayScore?: string;
  status?: string;
  // True when the event lost a DVR stream slot to a higher-priority
  // recording and the backlog search still owes it a search (#504).
  preemptedSearchPending?: boolean;
}

interface WantedResponse {
  events: Event[];
  page: number;
  pageSize: number;
  totalRecords: number;
}

// Track locally queued searches (before server confirms)
interface PendingSearch {
  eventId: number;
  queuedAt: number;
}

type WantedColumnKey =
  | 'monitored'
  | 'title'
  | 'league'
  | 'sport'
  | 'date'
  | 'relative'
  | 'quality'
  | 'status'
  | 'actions';

interface WantedPageProps {
  /** Render bare content (no PageShell/PageHeader) for embedding in Activity. */
  embedded?: boolean;
  /** Pin to one tab and hide the internal tab strip (the host page has its own tabs). */
  fixedTab?: TabType;
}

const WantedPage: React.FC<WantedPageProps> = ({ embedded = false, fixedTab }) => {
  const [activeTab, setActiveTab] = useState<TabType>(fixedTab ?? 'missing');
  const [missingEvents, setMissingEvents] = useState<Event[]>([]);
  const [cutoffUnmetEvents, setCutoffUnmetEvents] = useState<Event[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [currentPage, setCurrentPage] = useState(1);
  const [totalRecords, setTotalRecords] = useState(0);

  // Hosts render one instance per pinned tab (with distinct keys), but if an
  // instance ever survives a fixedTab change, follow the prop instead of
  // showing the previous tab's data.
  useEffect(() => {
    if (fixedTab) {
      setActiveTab(fixedTab);
      setCurrentPage(1);
    }
  }, [fixedTab]);
  const { timezone } = useUISettings();
  const compactView = useCompactView();

  const missingSortFilter = useTableSortFilter('eventDate');
  const cutoffSortFilter = useTableSortFilter('eventDate');
  const { sortCol, sortDir, colFilters, activeFilterCol, handleColSort, onFilterChange, onFilterToggle } =
    activeTab === 'missing' ? missingSortFilter : cutoffSortFilter;

  // Column visibility for compact table — title, date, status, actions always shown.
  const { isVisible, toggleCol } = useColumnVisibility<WantedColumnKey>(
    'wanted-col-visibility',
    { monitored: true, title: true, league: true, sport: true, date: true, relative: true, quality: true, status: true, actions: true },
    ['title', 'date', 'status', 'actions']
  );
  const pageSize = 20;

  // Manual search modal state
  const [manualSearchModal, setManualSearchModal] = useState<{
    isOpen: boolean;
    eventId: number;
    eventTitle: string;
  }>({
    isOpen: false,
    eventId: 0,
    eventTitle: '',
  });

  // Track locally pending searches (for immediate UI feedback)
  const [pendingSearches, setPendingSearches] = useState<PendingSearch[]>([]);

  // Get server-side search queue status
  const { data: searchQueue } = useSearchQueueStatus();
  const shownEvents = activeTab === 'missing' ? missingEvents : cutoffUnmetEvents;
  const { data: latestSearches } = useLatestSearches(
    shownEvents.map((event) => event.id), true, newestCompletion(searchQueue));

  const totalPages = Math.ceil(totalRecords / pageSize);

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
            const inPending = searchQueue.pendingSearches?.some((s) => s.eventId === p.eventId);
            const inActive = searchQueue.activeSearches?.some((s) => s.eventId === p.eventId);
            if (inPending || inActive) return false;
          }
          return true;
        })
      );
    }, 1000);
    return () => clearInterval(interval);
  }, [searchQueue]);

  useEffect(() => {
    fetchWantedEvents();
  }, [activeTab, currentPage]);

  // Only the newest request is allowed to write to the page. Switching tab or
  // page quickly let an older response land last, so one tab's rows and record
  // count were shown under the other's heading and page number, which could
  // also disable Search All on a count that belonged elsewhere.
  const fetchSeq = React.useRef(0);

  const fetchWantedEvents = async () => {
    const seq = ++fetchSeq.current;
    const requestedTab = activeTab;
    const requestedPage = currentPage;

    setLoading(true);
    setError(null);
    try {
      const endpoint =
        requestedTab === 'missing'
          ? `/api/wanted/missing?page=${requestedPage}&pageSize=${pageSize}`
          : `/api/wanted/cutoff-unmet?page=${requestedPage}&pageSize=${pageSize}`;

      const response = await apiGet(endpoint);
      if (!response.ok) throw new Error('Failed to fetch wanted events');
      const data: WantedResponse = await response.json();
      if (seq !== fetchSeq.current) return;

      // Landing past the end of a set that has since shrunk showed an empty
      // list saying there was nothing wanted, with no pager to get back to
      // the rows that are still there.
      const lastPage = Math.max(1, Math.ceil(data.totalRecords / pageSize));
      if (data.events.length === 0 && data.totalRecords > 0 && requestedPage > lastPage) {
        setTotalRecords(data.totalRecords);
        setCurrentPage(lastPage);
        return;
      }

      if (requestedTab === 'missing') {
        setMissingEvents(data.events);
      } else {
        setCutoffUnmetEvents(data.events);
      }
      setTotalRecords(data.totalRecords);
    } catch (err) {
      if (seq !== fetchSeq.current) return;
      setError(err instanceof Error ? err.message : 'An error occurred');
    } finally {
      if (seq === fetchSeq.current) setLoading(false);
    }
  };

  // Check if an event has a search in progress (local pending, server pending, or active)
  const getSearchStatus = useCallback(
    (eventId: number): 'idle' | 'queued' | 'searching' => {
      // Check local pending first (immediate feedback)
      if (pendingSearches.some((p) => p.eventId === eventId)) {
        return 'queued';
      }
      // Check server-side queue
      if (searchQueue) {
        if (searchQueue.activeSearches?.some((s) => s.eventId === eventId)) {
          return 'searching';
        }
        if (searchQueue.pendingSearches?.some((s) => s.eventId === eventId)) {
          return 'queued';
        }
      }
      return 'idle';
    },
    [pendingSearches, searchQueue]
  );

  const handleSearch = async (eventId: number, eventTitle: string) => {
    const status = getSearchStatus(eventId);

    // If already searching or queued, show feedback but don't re-queue
    if (status === 'searching') {
      toast.info('Search in progress', {
        description: `Already searching for "${eventTitle}"`,
      });
      return;
    }

    if (status === 'queued') {
      toast.info('Search already queued', {
        description: `"${eventTitle}" is waiting in queue`,
      });
      return;
    }

    // Add to local pending immediately for instant UI feedback
    setPendingSearches((prev) => [...prev, { eventId, queuedAt: Date.now() }]);

    try {
      // Use search queue API so search appears in sidebar widget
      const response = await apiPost('/api/search/queue', { eventId });
      if (!response.ok) {
        // Remove from local pending on error
        setPendingSearches((prev) => prev.filter((p) => p.eventId !== eventId));
        throw new Error('Failed to trigger search');
      }
      // Success - local pending will be cleaned up when server confirms
      toast.success('Search Queued', {
        description: 'Search added to queue. Check sidebar for progress.',
      });
    } catch (err) {
      // Remove from local pending on error
      setPendingSearches((prev) => prev.filter((p) => p.eventId !== eventId));
      toast.error('Search Failed', {
        description: err instanceof Error ? err.message : 'Failed to queue search.',
      });
    }
  };

  const handleManualSearch = (eventId: number, eventTitle: string) => {
    setManualSearchModal({
      isOpen: true,
      eventId,
      eventTitle,
    });
  };

  const [searchingAll, setSearchingAll] = useState(false);

  // Queue a search for everything on the active tab, server-side (covers the
  // whole wanted set, not just the loaded page).
  const handleSearchAll = async () => {
    if (searchingAll || totalRecords === 0) return;
    const label = activeTab === 'missing' ? 'missing event' : 'cutoff unmet event';
    if (!window.confirm(`Queue a search for all ${totalRecords} ${label}${totalRecords !== 1 ? 's' : ''}? Searches run one at a time through the queue.`)) {
      return;
    }
    setSearchingAll(true);
    try {
      const url = activeTab === 'missing'
        ? '/api/wanted/missing/search-all'
        : '/api/wanted/cutoff-unmet/search-all';
      const response = await apiPost(url, {});
      if (!response.ok) throw new Error('Failed to queue searches');
      const result = await response.json();
      const skippedBits: string[] = [];
      if (result.skippedAlreadyQueued > 0) skippedBits.push(`${result.skippedAlreadyQueued} already queued`);
      if (result.skippedUnsearchable > 0) skippedBits.push(`${result.skippedUnsearchable} postponed/cancelled`);
      toast.success(`Queued ${result.queued} search${result.queued !== 1 ? 'es' : ''}`, {
        description: skippedBits.length > 0 ? `Skipped: ${skippedBits.join(', ')}.` : 'Check the sidebar for progress.',
      });
    } catch (err) {
      toast.error('Search All Failed', {
        description: err instanceof Error ? err.message : 'Failed to queue searches.',
      });
    } finally {
      setSearchingAll(false);
    }
  };

  const handleToggleMonitored = async (event: Event) => {
    try {
      const response = await apiPut(`/api/events/${event.id}`, { monitored: !event.monitored });
      if (!response.ok) throw new Error('Failed to update event');
      toast.success('Event Updated', {
        description: `${event.title} is now ${!event.monitored ? 'monitored' : 'unmonitored'}.`,
      });
      fetchWantedEvents();
    } catch (err) {
      toast.error('Update Failed', {
        description: err instanceof Error ? err.message : 'Failed to update event.',
      });
    }
  };

  const formatRelativeTime = (dateString: string) => {
    // parseAsUtc handles timestamps with or without timezone info. The old
    // naive `+ 'Z'` append produced "...ZZ" (an Invalid Date) once the API
    // started returning proper UTC timestamps, which rendered every row's
    // countdown as "In NaN days".
    // Counted in the same timezone the row's date is rendered in. Using the
    // browser's own clock here meant an event shown as one day could be
    // labelled as the next.
    const diffDays = dayDifferenceInTimezone(dateString, timezone);

    if (diffDays < 0) {
      return `${Math.abs(diffDays)} days ago`;
    } else if (diffDays === 0) {
      return 'Today';
    } else if (diffDays === 1) {
      return 'Tomorrow';
    } else {
      return `In ${diffDays} days`;
    }
  };

  const renderCompactTable = (events: Event[]) => {
    if (events.length === 0) {
      return (
        <div className="text-center py-12 text-gray-400">
          <ExclamationCircleIcon className="w-12 h-12 mx-auto mb-3 opacity-50" />
          <p>
            {activeTab === 'missing'
              ? 'No missing events! All monitored events have files.'
              : 'No events below quality cutoff! All files meet your quality standards.'}
          </p>
        </div>
      );
    }

    const tableData = applyTableSortFilter(events, colFilters, sortCol, sortDir, (col, item) => {
      switch (col) {
        case 'title': return String(item.title || '');
        case 'leagueName': return String(item.leagueName || '');
        case 'sport': return String(item.sport || '');
        case 'eventDate': return String(item.eventDate || '');
        default: return '';
      }
    });

    const colDefs = [
      { key: 'monitored', label: 'Monitored' },
      { key: 'title', label: 'Event', alwaysVisible: true },
      { key: 'league', label: 'League' },
      { key: 'sport', label: 'Sport' },
      { key: 'date', label: 'Date', alwaysVisible: true },
      { key: 'relative', label: 'Relative' },
      ...(activeTab === 'cutoff-unmet' ? [{ key: 'quality', label: 'Quality' }] : []),
      { key: 'status', label: 'Status', alwaysVisible: true },
      { key: 'actions', label: 'Actions', alwaysVisible: true },
    ];

    return (
      <CompactTableFrame
        controls={
          <ColumnPicker
            columns={colDefs}
            isVisible={isVisible as (col: string) => boolean}
            onToggle={toggleCol as (col: string) => void}
          />
        }
      >
          <thead>
            <tr className="text-xs text-gray-400 uppercase text-left border-b border-gray-700 bg-gray-950 sticky top-0">
              {isVisible('monitored') && <th className="px-2 py-1.5 w-10">Mon</th>}
              <SortableFilterableHeader col="title" label="Event" sortCol={sortCol} sortDir={sortDir} onSort={handleColSort} colFilters={colFilters} activeFilterCol={activeFilterCol} onFilterChange={onFilterChange} onFilterToggle={onFilterToggle} className="px-2 py-1.5" />
              {isVisible('league') && <SortableFilterableHeader col="leagueName" label="League" sortCol={sortCol} sortDir={sortDir} onSort={handleColSort} colFilters={colFilters} activeFilterCol={activeFilterCol} onFilterChange={onFilterChange} onFilterToggle={onFilterToggle} className="px-2 py-1.5" />}
              {isVisible('sport') && <SortableFilterableHeader col="sport" label="Sport" sortCol={sortCol} sortDir={sortDir} onSort={handleColSort} colFilters={colFilters} activeFilterCol={activeFilterCol} onFilterChange={onFilterChange} onFilterToggle={onFilterToggle} className="px-2 py-1.5" />}
              <SortableFilterableHeader col="eventDate" label="Date" sortCol={sortCol} sortDir={sortDir} onSort={handleColSort} colFilters={colFilters} activeFilterCol={activeFilterCol} onFilterChange={onFilterChange} onFilterToggle={onFilterToggle} className="px-2 py-1.5" />
              {isVisible('relative') && <th className="px-2 py-1.5">Relative</th>}
              {isVisible('quality') && activeTab === 'cutoff-unmet' && <th className="px-2 py-1.5">Quality</th>}
              <th className="px-2 py-1.5">Status</th>
              <th className="px-2 py-1.5 text-right">Actions</th>
            </tr>
          </thead>
          <tbody className="divide-y divide-gray-700">
            {tableData.map((event) => {
              const searchStatus = getSearchStatus(event.id);
              const lastSearch = latestSearches?.[event.id];

              return (
                <tr key={event.id} className={TABLE_ROW_HOVER}>
                  {isVisible('monitored') && (
                    <td className="px-2 py-1.5 text-center">
                      <button
                        onClick={() => handleToggleMonitored(event)}
                        className={`${BUTTON_BASE} ${
                          event.monitored
                            ? 'bg-green-900/30 text-green-400 hover:bg-green-900/50'
                            : 'bg-gray-700 text-gray-400 hover:bg-gray-600'
                        }`}
                        title={event.monitored ? 'Unmonitor' : 'Monitor'}
                      >
                        {event.monitored ? <EyeIcon className="w-4 h-4" /> : <EyeSlashIcon className="w-4 h-4" />}
                      </button>
                    </td>
                  )}
                  <td className="px-3 py-1.5 font-medium text-white truncate">
                    <span className="inline-flex items-center gap-2 max-w-full">
                      <span className="truncate">{event.title}</span>
                      {event.preemptedSearchPending && (
                        <span
                          className="px-1.5 py-0.5 bg-purple-900/30 text-purple-400 text-xs rounded flex-shrink-0"
                          title="Lost a stream slot to a higher-priority recording. The backlog search looks for it once it has aired."
                        >
                          Preempted
                        </span>
                      )}
                    </span>
                  </td>
                  {isVisible('league') && (
                    <td className="px-2 py-1.5">
                      {event.leagueName ? (
                        <span className="px-2 py-0.5 bg-blue-900/30 text-blue-400 text-xs rounded whitespace-nowrap">
                          {event.leagueName}
                        </span>
                      ) : '—'}
                    </td>
                  )}
                  {isVisible('sport') && (
                    <td className="px-2 py-1.5">
                      <span className="px-2 py-0.5 bg-red-600/20 text-red-400 text-xs rounded whitespace-nowrap">
                        {event.sport}
                      </span>
                    </td>
                  )}

                  <td className="px-2 py-1.5 text-xs text-gray-400 whitespace-nowrap">
                    {formatTimeInTimezone(event.eventDate, timezone, {
                      month: 'short',
                      day: 'numeric',
                      hour: '2-digit',
                      minute: '2-digit',
                    })}
                  </td>
                  {isVisible('relative') && (
                    <td className="px-2 py-1.5 text-xs text-gray-400 whitespace-nowrap">
                      {formatRelativeTime(event.eventDate)}
                    </td>
                  )}
                  {isVisible('quality') && activeTab === 'cutoff-unmet' && (
                    <td className="px-2 py-1.5">
                      {event.quality ? <span className={BADGE_AMBER}>{event.quality}</span> : '—'}
                    </td>
                  )}
                  <td className="px-2 py-1.5">
                    {searchStatus === 'queued' && (
                      <span className={`${BADGE_AMBER} flex items-center gap-1 w-fit`}>
                        <QueueListIcon className="w-3 h-3" />
                        Queued
                      </span>
                    )}
                    {searchStatus === 'searching' && (
                      <span className={`${BADGE_BLUE} flex items-center gap-1 w-fit`}>
                        <MagnifyingGlassIcon className="w-3 h-3 animate-spin" />
                        Searching
                      </span>
                    )}
                    {searchStatus === 'idle' && (needsAttention(lastSearch)
                      ? <LastSearchLine record={lastSearch} eventTitle={event.title} compact />
                      : '—')}
                  </td>
                  <td className="px-2 py-1.5 text-right">
                    <div className="flex items-center justify-end gap-1">
                      <button
                        onClick={() => handleManualSearch(event.id, event.title)}
                        className={BUTTON_ICON_SECONDARY}
                        title="Manual Search"
                      >
                        <UserIcon className="w-4 h-4" />
                      </button>
                      <button
                        onClick={() => handleSearch(event.id, event.title)}
                        disabled={searchStatus !== 'idle'}
                        className={searchStatus === 'queued' ? BUTTON_ICON_WARNING : BUTTON_ICON_INFO}
                        title={
                          searchStatus === 'idle'
                            ? 'Auto Search'
                            : searchStatus === 'queued'
                              ? 'Search queued'
                              : 'Search in progress'
                        }
                      >
                        <MagnifyingGlassIcon className="w-4 h-4" />
                      </button>
                    </div>
                  </td>
                </tr>
              );
            })}
          </tbody>
      </CompactTableFrame>
    );
  };

  const renderEventCard = (event: Event) => {
    const isPastEvent = new Date(event.eventDate) < new Date();
    const matchup =
      event.homeTeamName && event.awayTeamName
        ? `${event.homeTeamName} vs ${event.awayTeamName}`
        : null;
    const searchStatus = getSearchStatus(event.id);
    const lastSearch = latestSearches?.[event.id];

    return (
      <div
        key={event.id}
        className="bg-gray-800 rounded-lg p-4 hover:bg-gray-750 transition-colors border border-gray-700"
      >
        <div className="flex items-start justify-between">
          <div className="flex-1">
            <div className="flex flex-wrap items-center gap-3 mb-2">
              <h3 className="text-lg font-semibold text-white">{event.title}</h3>
              {event.leagueName && (
                <span className="px-2 py-1 bg-blue-900/30 text-blue-400 text-xs rounded">
                  {event.leagueName}
                </span>
              )}
              <span className="px-2 py-1 bg-red-600/20 text-red-400 text-xs rounded">
                {event.sport}
              </span>
              {isPastEvent && (
                <span className="px-2 py-1 bg-red-900/30 text-red-400 text-xs rounded flex items-center gap-1">
                  <ClockIcon className="w-3 h-3" />
                  Past Event
                </span>
              )}
              {event.preemptedSearchPending && (
                <span
                  className="px-2 py-1 bg-purple-900/30 text-purple-400 text-xs rounded"
                  title="Lost a stream slot to a higher-priority recording. The backlog search looks for it once it has aired."
                >
                  Preempted
                </span>
              )}
              {/* Search status indicator */}
              {searchStatus === 'queued' && (
                <span className="px-2 py-1 bg-yellow-900/30 text-yellow-400 text-xs rounded flex items-center gap-1 animate-pulse">
                  <QueueListIcon className="w-3 h-3" />
                  Queued
                </span>
              )}
              {searchStatus === 'searching' && (
                <span className="px-2 py-1 bg-blue-900/30 text-blue-400 text-xs rounded flex items-center gap-1">
                  <MagnifyingGlassIcon className="w-3 h-3 animate-spin" />
                  Searching...
                </span>
              )}
            </div>

            {matchup && (
              <p className="text-sm text-gray-400 mb-2">
                {matchup}
                {event.round && ` - ${event.round}`}
              </p>
            )}

            <div className="flex items-center gap-4 text-sm text-gray-500">
              <span>{formatTimeInTimezone(event.eventDate, timezone, {
                  year: 'numeric',
                  month: 'short',
                  day: 'numeric',
                  hour: '2-digit',
                  minute: '2-digit'
                })}</span>
              <span className="text-gray-600">•</span>
              <span className={isPastEvent ? 'text-red-400' : 'text-blue-400'}>
                {formatRelativeTime(event.eventDate)}
              </span>
              {event.location && (
                <>
                  <span className="text-gray-600">•</span>
                  <span>{event.location}</span>
                </>
              )}
            </div>

            {activeTab === 'cutoff-unmet' && event.quality && (
              <div className="mt-2">
                <span className="text-xs text-yellow-400">
                  Current Quality: {event.quality} (Below cutoff)
                </span>
              </div>
            )}

            {searchStatus === 'idle' && needsAttention(lastSearch) && (
              <div className="mt-2">
                <LastSearchLine record={lastSearch} eventTitle={event.title} />
              </div>
            )}
          </div>

          <div className="flex items-center gap-2 ml-4">
            <button
              onClick={() => handleToggleMonitored(event)}
              className={`px-3 py-1 rounded text-sm transition-colors ${
                event.monitored
                  ? 'bg-green-900/30 text-green-400 hover:bg-green-900/50'
                  : 'bg-gray-700 text-gray-400 hover:bg-gray-600'
              }`}
            >
              {event.monitored ? 'Monitored' : 'Unmonitored'}
            </button>
            {/* Manual Search Button */}
            <button
              onClick={() => handleManualSearch(event.id, event.title)}
              className={BUTTON_ICON_SECONDARY}
              title="Manual Search - Browse and select from available releases"
            >
              <UserIcon className="w-5 h-5" />
            </button>
            {/* Auto Search Button */}
            <button
              onClick={() => handleSearch(event.id, event.title)}
              disabled={searchStatus !== 'idle'}
              className={searchStatus === 'queued' ? BUTTON_ICON_WARNING : BUTTON_ICON_INFO}
              title={
                searchStatus === 'idle'
                  ? 'Auto Search - Queue automatic search for event'
                  : searchStatus === 'queued'
                    ? 'Search queued - waiting to start'
                    : 'Search in progress'
              }
            >
              {searchStatus === 'searching' ? (
                <MagnifyingGlassIcon className="w-5 h-5 animate-spin" />
              ) : searchStatus === 'queued' ? (
                <QueueListIcon className="w-5 h-5" />
              ) : (
                <MagnifyingGlassIcon className="w-5 h-5" />
              )}
            </button>
          </div>
        </div>
      </div>
    );
  };

  const renderPagination = () => {
    if (totalPages <= 1) return null;

    return (
      <div className="flex items-center justify-between mt-6">
        <div className="text-sm text-gray-400">
          Showing {(currentPage - 1) * pageSize + 1} to{' '}
          {Math.min(currentPage * pageSize, totalRecords)} of {totalRecords} events
        </div>
        <div className="flex gap-2">
          <button
            onClick={() => setCurrentPage((p) => Math.max(1, p - 1))}
            disabled={currentPage === 1}
            className={BUTTON_SECONDARY}
          >
            Previous
          </button>
          <span className="px-3 py-1 bg-gray-800 text-white rounded">
            Page {currentPage} of {totalPages}
          </span>
          <button
            onClick={() => setCurrentPage((p) => Math.min(totalPages, p + 1))}
            disabled={currentPage === totalPages}
            className={BUTTON_SECONDARY}
          >
            Next
          </button>
        </div>
      </div>
    );
  };

  const searchAllButton = (
    <button
      onClick={handleSearchAll}
      disabled={searchingAll || totalRecords === 0}
      className="flex items-center rounded-lg bg-red-600 px-4 py-2 text-white transition-colors hover:bg-red-700 disabled:opacity-50 disabled:cursor-not-allowed"
    >
      <MagnifyingGlassIcon className={`w-5 h-5 mr-2 ${searchingAll ? 'animate-pulse' : ''}`} />
      {searchingAll ? 'Queueing...' : 'Search All'}
    </button>
  );

  const body = (
    <>
      {!embedded && (
        <PageHeader
          title="Wanted"
          subtitle="Events that are monitored but missing files or below quality cutoff"
          actions={searchAllButton}
        />
      )}

      {/* Tabs - hidden when the host page pins one (its own tabs take over) */}
      {!fixedTab && (
        <SegmentedTabs
          items={[
            { key: 'missing', label: 'Missing', badge: activeTab === 'missing' ? totalRecords : '...' },
            { key: 'cutoff-unmet', label: 'Cutoff Unmet', badge: activeTab === 'cutoff-unmet' ? totalRecords : '...' },
          ]}
          value={activeTab}
          onChange={(tab) => {
            setActiveTab(tab);
            setCurrentPage(1);
          }}
        />
      )}
      {embedded && (
        <div className="mb-4 flex justify-end">{searchAllButton}</div>
      )}

      {/* Info Box */}
      <div className="mb-6 p-4 bg-blue-900/20 border border-blue-800 rounded-lg">
        <div className="flex items-start gap-3">
          <ExclamationCircleIcon className="w-5 h-5 text-blue-400 flex-shrink-0 mt-0.5" />
          <div className="text-sm text-gray-300">
            {activeTab === 'missing' ? (
              <>
                <strong className="text-white">Missing Events:</strong> These are monitored events
                that don't have any files yet. Click the search icon to automatically search, or
                the person icon to manually browse and select releases.
              </>
            ) : (
              <>
                <strong className="text-white">Cutoff Unmet:</strong> These events have files, but
                the quality is below your configured cutoff. Sportarr will continue searching for
                better quality releases to upgrade them.
              </>
            )}
          </div>
        </div>
      </div>

      {/* Content */}
      {loading ? (
        <div className="flex items-center justify-center py-12">
          <div className="animate-spin rounded-full h-8 w-8 border-b-2 border-blue-400"></div>
          <span className="ml-3 text-gray-400">Loading wanted events...</span>
        </div>
      ) : error ? (
        <div className="bg-red-900/20 border border-red-800 rounded-lg p-4">
          <p className="text-red-400">Error: {error}</p>
        </div>
      ) : (
        <>
          {compactView ? (
            <>
              {activeTab === 'missing' && renderCompactTable(missingEvents)}
              {activeTab === 'cutoff-unmet' && renderCompactTable(cutoffUnmetEvents)}
            </>
          ) : (
            <>
              {activeTab === 'missing' && (
                <div className="space-y-3">
                  {missingEvents.length === 0 ? (
                    <div className="text-center py-12 text-gray-400">
                      <ExclamationCircleIcon className="w-12 h-12 mx-auto mb-3 opacity-50" />
                      <p>No missing events! All monitored events have files.</p>
                    </div>
                  ) : (
                    missingEvents.map(renderEventCard)
                  )}
                </div>
              )}

              {activeTab === 'cutoff-unmet' && (
                <div className="space-y-3">
                  {cutoffUnmetEvents.length === 0 ? (
                    <div className="text-center py-12 text-gray-400">
                      <ExclamationCircleIcon className="w-12 h-12 mx-auto mb-3 opacity-50" />
                      <p>No events below quality cutoff! All files meet your quality standards.</p>
                    </div>
                  ) : (
                    cutoffUnmetEvents.map(renderEventCard)
                  )}
                </div>
              )}
            </>
          )}

          {renderPagination()}
        </>
      )}

      {/* Manual Search Modal */}
      <ManualSearchModal
        isOpen={manualSearchModal.isOpen}
        onClose={() => setManualSearchModal({ ...manualSearchModal, isOpen: false })}
        eventId={manualSearchModal.eventId}
        eventTitle={manualSearchModal.eventTitle}
      />
    </>
  );

  return embedded ? body : <PageShell>{body}</PageShell>;
};

export default WantedPage;

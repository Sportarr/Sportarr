import { useState, useEffect, useMemo, useRef, Fragment } from 'react';
import { toast } from 'sonner';
import { Dialog, Transition } from '@headlessui/react';
import { MagnifyingGlassIcon, XMarkIcon, CheckIcon, ChevronDownIcon } from '@heroicons/react/24/outline';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { apiDelete, apiGet, apiPost } from '../utils/api';
import { BUTTON_PRIMARY, BUTTON_SECONDARY } from '../utils/designTokens';
import {
  isFightingSport,
  isMotorsport,
  isTeamlessSport,
  usesFightingEventTypes,
  getPartOptions,
  FULL_EVENT_PART,
  isFullEventOnly,
  monitoredPartsValue,
  togglePartChoice,
} from '../utils/leagueSportRules';
import ConfirmationModal from './ConfirmationModal';
import EventFacetPicker from './EventFacetPicker';
import AcquisitionPolicyFields, { type AcquisitionPolicyValues } from './AcquisitionPolicyFields';
import {
  describeFacetSelection,
  parseFacetRules,
  serializeFacetRules,
  type FacetRule,
  type FacetSchema,
} from '../utils/eventFacets';
import TagSelector from './TagSelector';
import { isOlderGroupForcedOpen, partitionTeamsByRecency } from '../utils/teamRecency';

interface Team {
  idTeam: string;
  strTeam: string;
  strTeamBadge?: string;
  strTeamShort?: string;
}

interface League {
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

interface QualityProfile {
  id: number;
  name: string;
}

interface RootFolder {
  id: number;
  path: string;
  accessible: boolean;
  freeSpace: number;
  totalSpace: number;
  defaultQualityProfileId?: number | null;
  defaultDownloadClientCategory?: string | null;
}

// A keep-days entry keeps its key only for a non-empty, non-negative number.
function parseKeepDaysInput(value: string): number | null {
  if (value.trim() === '') return null;
  const days = parseInt(value, 10);
  if (Number.isNaN(days) || days < 0) return null;
  return days;
}

interface AddLeagueModalProps {
  league: League | null;
  isOpen: boolean;
  onClose: () => void;
  onAdd: (
    league: League,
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
    rootFolderId: number | null,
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
    enableDvr: boolean,
    keepAllEvents: boolean,
    monitoredFacets: string | null,
    sessionTypeRetentionDays: string | null,
    automaticMissingEnabled: boolean,
    automaticMissingMaxAgeDays: number,
    automaticUpgradeEnabled: boolean,
    automaticUpgradeMaxAgeDays: number,
    priority?: number
  ) => void;
  isAdding: boolean;
  editMode?: boolean;
  leagueId?: number | null;
}

// Sport-classification helpers live in utils/leagueSportRules so the modal's
// display logic and the league pages' save logic share one source of truth.

export default function AddLeagueModal({ league, isOpen, onClose, onAdd, isAdding, editMode = false, leagueId }: AddLeagueModalProps) {
  const [selectedTeamIds, setSelectedTeamIds] = useState<Set<string>>(new Set());
  const [selectAll, setSelectAll] = useState(false);
  const [monitorType, setMonitorType] = useState('All');
  const [finalTeamMode, setFinalTeamMode] = useState('Off');
  // How far back the special-event toggles reach. New leagues follow the
  // league default rather than quietly meaning every season ever played.
  const [specialEventsMonitorType, setSpecialEventsMonitorType] = useState('Future');
  const [playoffTeamMode, setPlayoffTeamMode] = useState('Off');
  const [preseasonTeamMode, setPreseasonTeamMode] = useState('Off');
  const monitorFinals = finalTeamMode === 'AllTeams';
  const monitorPlayoffs = playoffTeamMode === 'AllTeams';
  const monitorPreseason = preseasonTeamMode === 'AllTeams';
  const [keepAllEvents, setKeepAllEvents] = useState(false);
  const [allowHighlights, setAllowHighlights] = useState(false);
  // Add-only (#204): whether the DVR auto-scheduler may touch this league at
  // all, including its EPG/broadcaster-matching fallback. Editing an
  // existing league's setting happens on the league detail page's own DVR
  // toggle, which is the source of truth once added - this only sets the
  // starting value so users who already know they want a league on
  // indexers-only don't have to visit a second screen right after adding it.
  const [enableDvr, setEnableDvr] = useState(true);
  const [qualityProfileId, setQualityProfileId] = useState<number | null>(null);
  const [retentionDays, setRetentionDays] = useState(0);
  // Recording priority rank for DVR stream-slot conflicts (issue #504).
  // Edit-only: a new league starts at the default 0 like every other rank.
  const [leaguePriority, setLeaguePriority] = useState(0);
  // Per-league automatic acquisition windows (issue #281). Defaults keep
  // the pre-window behaviour: enabled, unlimited.
  const [acquisitionPolicy, setAcquisitionPolicy] = useState<AcquisitionPolicyValues>({
    missingEnabled: true,
    missingMaxAgeDays: 0,
    upgradeEnabled: true,
    upgradeMaxAgeDays: 0,
  });
  const [rootFolderId, setRootFolderId] = useState<number | null>(null);
  const [searchForMissingEvents, setSearchForMissingEvents] = useState(false);
  const [searchForCutoffUnmetEvents, setSearchForCutoffUnmetEvents] = useState(false);
  // For fighting sports: default to all parts selected
  const [monitoredParts, setMonitoredParts] = useState<Set<string>>(new Set());
  const [applyMonitoredPartsToEvents] = useState(true);
  // For motorsports: session types to monitor (default to all selected)
  // Note: selectAllSessionTypes starts false to match empty Set, will be set true when availableSessionTypes loads
  const [monitoredSessionTypes, setMonitoredSessionTypes] = useState<Set<string>>(new Set());
  const [selectAllSessionTypes, setSelectAllSessionTypes] = useState(false);
  // For UFC-style fighting leagues: event types to monitor (PPV, Fight Night, DWCS)
  const [monitoredEventTypes, setMonitoredEventTypes] = useState<Set<string>>(new Set());
  const [selectAllEventTypes, setSelectAllEventTypes] = useState(false);
  // For leagues with event facets (gender, discipline). null = all events.
  const [monitoredFacets, setMonitoredFacets] = useState<FacetRule[] | null>(null);
  // Optional quality profile per session/event type (type name -> profile id).
  // Types without an entry use the league's quality profile. For multi-part
  // fight cards the profile applies to the whole event, so every part of a
  // mapped PPV grabs at the same profile.
  const [sessionTypeQualityProfiles, setSessionTypeQualityProfiles] = useState<Record<string, number>>({});
  // Per-type retention overrides. A missing key means "use the league
  // window", 0 means keep forever, N means N days.
  const [sessionTypeRetentionDays, setSessionTypeRetentionDays] = useState<Record<string, number>>({});
  const setTypeRetentionDays = (typeName: string, days: number | null) => {
    setSessionTypeRetentionDays(prev => {
      const next = { ...prev };
      if (days == null) delete next[typeName];
      else next[typeName] = days;
      return next;
    });
  };
  const setTypeQualityProfile = (typeName: string, profileId: number) => {
    setSessionTypeQualityProfiles(prev => {
      const next = { ...prev };
      if (profileId > 0) next[typeName] = profileId;
      else delete next[typeName];
      return next;
    });
  };
  // Custom search query template
  const [searchQueryTemplate, setSearchQueryTemplate] = useState('');
  const [searchTemplatePreview, setSearchTemplatePreview] = useState<{ template: string; samples: { eventTitle: string; eventDate: string; generatedQuery: string; generatedQueries?: string[] }[] } | null>(null);
  const [isLoadingPreview, setIsLoadingPreview] = useState(false);
  const searchTemplateInputRef = useRef<HTMLTextAreaElement>(null);
  // Tags
  const [selectedTags, setSelectedTags] = useState<number[]>([]);

  // enable team based filtering on league add --> teams to monitor
  const [searchQuery, setSearchQuery] = useState('');
  const [showEarlierTeams, setShowEarlierTeams] = useState(false);

  // Track initialization state to prevent re-initialization when queries complete
  // or other dependencies change. We track separately for teams and settings.
  // Store the data version (using a key that changes when data changes) to detect when fresh data arrives
  const initializedTeamsRef = useRef<boolean>(false);
  const initializedSettingsRef = useRef<boolean>(false);
  // Track which version of existingLeague data we've initialized from
  // This allows us to re-initialize when fresh data arrives after save
  const initializedDataVersionRef = useRef<string | null>(null);

  // Fetch teams for the league when modal opens (not for motorsports)
  const { data: teamsResponse, isLoading: isLoadingTeams } = useQuery({
    queryKey: ['league-team-selection', league?.idLeague],
    queryFn: async () => {
      if (!league?.idLeague) return null;
      const response = await apiGet(`/api/leagues/external/${league.idLeague}/team-selection`);
      if (!response.ok) throw new Error('Failed to fetch teams');
      return response.json();
    },
    enabled: isOpen && !!league && !isTeamlessSport(league.strSport, league.strLeague, league.strSportFormat),
    staleTime: 5 * 60 * 1000,
  });

  const teams: Team[] = teamsResponse?.teams || [];
  const recentTeamIds: string[] = teamsResponse?.recentTeamIds || [];

  // Fetch quality profiles
  const { data: qualityProfiles = [] } = useQuery({
    queryKey: ['quality-profiles'],
    queryFn: async () => {
      const response = await apiGet('/api/qualityprofile');
      if (!response.ok) throw new Error('Failed to fetch quality profiles');
      return response.json() as Promise<QualityProfile[]>;
    },
    staleTime: 5 * 60 * 1000,
  });

  // Fetch root folders. Used to populate the Root Folder dropdown so the
  // user picks where this league's media will live up front rather than
  // letting the importer pick "the disk with the most free space" on each
  // event (which scattered a single league across roots).
  const { data: rootFolders = [] } = useQuery({
    queryKey: ['root-folders'],
    queryFn: async () => {
      const response = await apiGet('/api/rootfolder');
      if (!response.ok) throw new Error('Failed to fetch root folders');
      return response.json() as Promise<RootFolder[]>;
    },
    staleTime: 60 * 1000,
  });

  // Fetch config to check if multi-part episodes are enabled
  const { data: config } = useQuery({
    queryKey: ['config'],
    queryFn: async () => {
      const response = await apiGet('/api/config');
      if (!response.ok) throw new Error('Failed to fetch config');
      return response.json() as Promise<{ enableMultiPartEpisodes: boolean }>;
    },
  });

  // Fetch motorsport session types for the league
  const { data: sessionTypesResponse, isPending: sessionTypesPending } = useQuery({
    queryKey: ['motorsport-session-types', league?.strLeague],
    queryFn: async () => {
      if (!league?.strLeague) return [];
      const response = await apiGet(`/api/motorsport/session-types?leagueName=${encodeURIComponent(league.strLeague)}`);
      if (!response.ok) throw new Error('Failed to fetch session types');
      return response.json() as Promise<string[]>;
    },
    enabled: isOpen && !!league && isMotorsport(league.strSport),
    staleTime: 5 * 60 * 1000,
  });

  const availableSessionTypes: string[] = sessionTypesResponse || [];

  // Fetch fighting event types for UFC-style leagues (PPV, Fight Night, DWCS)
  const { data: eventTypesResponse, isPending: eventTypesPending } = useQuery({
    queryKey: ['fighting-event-types', league?.strLeague],
    queryFn: async () => {
      if (!league?.strLeague) return [];
      const response = await apiGet(`/api/fighting/event-types?leagueName=${encodeURIComponent(league.strLeague)}`);
      if (!response.ok) throw new Error('Failed to fetch event types');
      return response.json() as Promise<{ id: string; displayName: string; examples: string[] }[]>;
    },
    enabled: isOpen && !!league && usesFightingEventTypes(league.strSport, league.strLeague),
    staleTime: 5 * 60 * 1000,
  });

  const availableEventTypes = eventTypesResponse || [];

  // Facet schema (gender, discipline, ...). 204 means the league has none.
  const { data: facetSchema, isPending: facetSchemaPending } = useQuery({
    queryKey: ['league-facets', league?.strSport, league?.strLeague, league?.idLeague],
    queryFn: async () => {
      if (!league) return null;
      const query = new URLSearchParams({ sport: league.strSport, leagueName: league.strLeague });
      if (league.idLeague) query.set('externalId', league.idLeague);
      const response = await apiGet(`/api/leagues/facets?${query}`);
      if (!response.ok) throw new Error('Failed to fetch event filters');
      if (response.status === 204) return null;
      return response.json() as Promise<FacetSchema>;
    },
    enabled: isOpen && !!league,
    staleTime: 5 * 60 * 1000,
  });

  // Fetch existing league settings if in edit mode
  // IMPORTANT: Use string for query key to match LeagueDetailPage's useParams (which returns strings)
  // This ensures refetchQueries from parent components will refresh this data
  const leagueIdStr = leagueId?.toString();
  const { data: existingLeague } = useQuery({
    queryKey: ['league', leagueIdStr],
    queryFn: async () => {
      if (!leagueId) return null;
      const response = await apiGet(`/api/leagues/${leagueId}`);
      if (!response.ok) throw new Error('Failed to fetch league');
      return response.json();
    },
    enabled: isOpen && editMode && !!leagueId,
    refetchOnMount: 'always',
  });

  // Events the league holds but would not add today. Only asked for in edit
  // mode, and only used to offer the clean-up when there is something to
  // remove.
  const queryClient = useQueryClient();
  const [confirmingCleanup, setConfirmingCleanup] = useState(false);
  const [cleaningUp, setCleaningUp] = useState(false);
  const { data: unfollowed, refetch: refetchUnfollowed } = useQuery<{
    total: number;
    removable: number;
    keptManuallyMonitored: number;
    keptWithFiles: number;
    keptBusy: number;
    keptLocalOnly: number;
    signature: string;
  } | null>({
    queryKey: ['league-unfollowed-events', leagueIdStr],
    queryFn: async () => {
      if (!leagueId) return null;
      const response = await apiGet(`/api/leagues/${leagueId}/unfollowed-events`);
      if (!response.ok) throw new Error('Failed to count unfollowed events');
      return response.json();
    },
    enabled: isOpen && editMode && !!leagueId,
    refetchOnMount: 'always',
  });

  const removableCount = unfollowed?.removable ?? 0;

  // The confirmation lives outside the dialog's transition so it can sit on
  // top of it, which also means closing the dialog does not unmount it.
  useEffect(() => {
    if (!isOpen) {
      setConfirmingCleanup(false);
      setCleaningUp(false);
    }
  }, [isOpen]);

  // The count and the removal both read the saved league, so the offer only
  // stands while the dialog agrees with it. Editing the teams or the setting
  // hides it until the change is saved and the count is asked for again.
  const savedTeamIds = useMemo(
    () => new Set<string>(
      (existingLeague?.monitoredTeams ?? [])
        .filter((lt: { monitored: boolean }) => lt.monitored)
        .map((lt: { team?: { externalId?: string } }) => lt.team?.externalId)
        .filter((id: string | undefined): id is string => !!id),
    ),
    [existingLeague],
  );
  const cleanupOfferStands =
    editMode &&
    !isAdding &&
    !keepAllEvents &&
    existingLeague?.keepAllEvents === false &&
    (existingLeague?.finalTeamMode ?? (existingLeague?.monitorFinals ? 'AllTeams' : 'Off')) === finalTeamMode &&
    (existingLeague?.playoffTeamMode ?? (existingLeague?.monitorPlayoffs ? 'AllTeams' : 'Off')) === playoffTeamMode &&
    (existingLeague?.preseasonTeamMode ?? (existingLeague?.monitorPreseason ? 'AllTeams' : 'Off')) === preseasonTeamMode &&
    selectedTeamIds.size === savedTeamIds.size &&
    [...selectedTeamIds].every((id) => savedTeamIds.has(id));

  const cleanupMessage = [
    `This removes ${removableCount.toLocaleString()} ${removableCount === 1 ? 'game' : 'games'} that are not part of what you follow.`,
    (unfollowed?.keptManuallyMonitored ?? 0) > 0
      ? `${unfollowed!.keptManuallyMonitored.toLocaleString()} stay because you monitored them yourself.`
      : '',
    (unfollowed?.keptWithFiles ?? 0) > 0
      ? `${unfollowed!.keptWithFiles.toLocaleString()} stay because they hold files.`
      : '',
    (unfollowed?.keptBusy ?? 0) > 0
      ? `${unfollowed!.keptBusy.toLocaleString()} stay because they are downloading or have a recording scheduled.`
      : '',
    (unfollowed?.keptLocalOnly ?? 0) > 0
      ? `${unfollowed!.keptLocalOnly.toLocaleString()} stay because they were added here rather than fetched.`
      : '',
    'They come back if you turn this setting on again and run a deep sync.',
  ].filter(Boolean).join(' ');

  const handleCleanup = async () => {
    if (!leagueId) return;
    setCleaningUp(true);
    try {
      const response = await apiDelete(
        `/api/leagues/${leagueId}/unfollowed-events?signature=${encodeURIComponent(unfollowed?.signature ?? '')}`,
      );
      if (response.status === 409) {
        const conflict = await response.json().catch(() => null);
        toast.error(conflict?.error ?? 'The league changed. Reopen the dialog.');
        return;
      }
      if (!response.ok) throw new Error('Clean-up failed');
      const result = await response.json();
      toast.success(`Removed ${result.removed.toLocaleString()} ${result.removed === 1 ? 'game' : 'games'}`);
    } catch {
      toast.error('Could not remove the games');
    } finally {
      setCleaningUp(false);
      setConfirmingCleanup(false);
      // Runs either way, because a refused removal still means the counts
      // on screen are older than the league.
      void refetchUnfollowed();
      queryClient.invalidateQueries({ queryKey: ['league', leagueIdStr] });
      queryClient.invalidateQueries({ queryKey: ['league-season-events', leagueIdStr], refetchType: 'all' });
      queryClient.invalidateQueries({ queryKey: ['league-seasons', leagueIdStr], refetchType: 'all' });
      queryClient.invalidateQueries({ queryKey: ['leagues'] });
    }
  };

  // The initialization effect waits for these same queries, so until they
  // land the settings state is still the empty placeholder. Submitting in
  // that window saved "monitor nothing" for a motorsport or fighting league.
  // Edit mode has the same window. Its initialisation waits on the stored
  // league and on these lists too, and an Update in that window saved the
  // placeholder state over the stored configuration. The gate is on the
  // data being present, not on the query being pending: a fetch that errors
  // stops being pending too, and the effect never runs without data.
  const settingsNotReady = !!league && (
    (editMode && !existingLeague) ||
    (isMotorsport(league.strSport) && sessionTypesPending) ||
    (usesFightingEventTypes(league.strSport, league.strLeague) && eventTypesPending) ||
    (isOpen && facetSchemaPending)
  );

  // Real-time filtering based on search query and selected team
  const filteredTeams = useMemo(() => {
    let filtered = teams;

    // Filter by search query, keeping previously selected teams in view
    if (searchQuery.trim()) {
      const query = searchQuery.toLowerCase();
      filtered = filtered.filter(team =>
        team.strTeam.toLowerCase().includes(query) ||
        team.strTeamShort?.toLowerCase().includes(query) ||
        selectedTeamIds.has(team.idTeam)
      );
    }
    return filtered;
  }, [teams, searchQuery, selectedTeamIds]);
  const teamGroups = useMemo(() => partitionTeamsByRecency(teams, recentTeamIds), [teams, recentTeamIds]);
  const filteredGroups = useMemo(
    () => partitionTeamsByRecency(filteredTeams, recentTeamIds),
    [filteredTeams, recentTeamIds]
  );
  const hasEarlierTeams = teamGroups.earlier.length > 0;
  const earlierSelected = teamGroups.earlier.some(team => selectedTeamIds.has(team.idTeam));
  const earlierForcedOpen = isOlderGroupForcedOpen(searchQuery, earlierSelected, selectAll);
  const earlierOpen = showEarlierTeams || earlierForcedOpen;

  // Load existing monitored teams when in edit mode (not for motorsports)
  // Only load once when existingLeague first becomes available
  useEffect(() => {
    if (editMode && isOpen && existingLeague && existingLeague.monitoredTeams && teams.length > 0 && league && !isMotorsport(league.strSport)) {
      // Only initialize teams once per modal open
      if (initializedTeamsRef.current) {
        return;
      }
      initializedTeamsRef.current = true;

      const monitoredExternalIds = existingLeague.monitoredTeams
        .filter((mt: any) => mt.monitored && mt.team)
        .map((mt: any) => mt.team.externalId);
      setSelectedTeamIds(new Set(monitoredExternalIds));
      setSelectAll(monitoredExternalIds.length === teams.length);
    }
  }, [editMode, isOpen, existingLeague, teams, league]);

  // Load existing monitoring settings when in edit mode
  // Re-initialize when fresh data arrives (detected by comparing data version)
  useEffect(() => {
    if (editMode && isOpen && existingLeague && league?.strSport) {
      // Create a version key from the data that changes when saved
      // Include key fields that can be modified to detect data changes
      // Also include availableSessionTypes.length and availableEventTypes.length to re-run when types load
      const dataVersion = JSON.stringify({
        id: existingLeague.id,
        monitorType: existingLeague.monitorType,
        qualityProfileId: existingLeague.qualityProfileId,
        retentionDays: existingLeague.retentionDays,
        priority: existingLeague.priority,
        automaticMissingEnabled: existingLeague.automaticMissingEnabled,
        automaticMissingMaxAgeDays: existingLeague.automaticMissingMaxAgeDays,
        automaticUpgradeEnabled: existingLeague.automaticUpgradeEnabled,
        automaticUpgradeMaxAgeDays: existingLeague.automaticUpgradeMaxAgeDays,
        monitoredParts: existingLeague.monitoredParts,
        monitoredSessionTypes: existingLeague.monitoredSessionTypes,
        monitoredEventTypes: existingLeague.monitoredEventTypes,
        monitoredFacets: existingLeague.monitoredFacets,
        searchForMissingEvents: existingLeague.searchForMissingEvents,
        searchForCutoffUnmetEvents: existingLeague.searchForCutoffUnmetEvents,
        monitorFinals: existingLeague.monitorFinals,
        specialEventsMonitorType: existingLeague.specialEventsMonitorType,
        monitorPlayoffs: existingLeague.monitorPlayoffs,
        monitorPreseason: existingLeague.monitorPreseason,
        finalTeamMode: existingLeague.finalTeamMode,
        playoffTeamMode: existingLeague.playoffTeamMode,
        preseasonTeamMode: existingLeague.preseasonTeamMode,
        keepAllEvents: existingLeague.keepAllEvents,
        allowHighlights: existingLeague.allowHighlights,
        searchQueryTemplate: existingLeague.searchQueryTemplate,
        sessionTypeQualityProfiles: existingLeague.sessionTypeQualityProfiles,
        sessionTypeRetentionDays: existingLeague.sessionTypeRetentionDays,
        tags: existingLeague.tags,
        availableSessionTypesCount: availableSessionTypes.length, // Include to re-run when session types load
        availableEventTypesCount: availableEventTypes.length, // Include to re-run when event types load
      });

      // Only skip if we've already initialized with THIS EXACT data version
      if (initializedSettingsRef.current && initializedDataVersionRef.current === dataVersion) {
        return;
      }
      initializedSettingsRef.current = true;
      initializedDataVersionRef.current = dataVersion;

      setMonitorType(existingLeague.monitorType || 'All');
      setQualityProfileId(existingLeague.qualityProfileId || null);
      setRetentionDays(existingLeague.retentionDays || 0);
      setLeaguePriority(existingLeague.priority ?? 0);
      // A league saved before the windows existed reports the defaults,
      // which is what it was doing: enabled, unlimited.
      setAcquisitionPolicy({
        missingEnabled: existingLeague.automaticMissingEnabled ?? true,
        missingMaxAgeDays: existingLeague.automaticMissingMaxAgeDays ?? 0,
        upgradeEnabled: existingLeague.automaticUpgradeEnabled ?? true,
        upgradeMaxAgeDays: existingLeague.automaticUpgradeMaxAgeDays ?? 0,
      });
      setRootFolderId(existingLeague.rootFolderId ?? null);
      setSearchForMissingEvents(existingLeague.searchForMissingEvents || false);
      setSearchForCutoffUnmetEvents(existingLeague.searchForCutoffUnmetEvents || false);
      setFinalTeamMode(existingLeague.finalTeamMode ?? (existingLeague.monitorFinals ? 'AllTeams' : 'Off'));
      // A league saved before this setting existed reports All, which is what
      // it was doing, so it stays as it was until changed here.
      setSpecialEventsMonitorType(existingLeague.specialEventsMonitorType || 'All');
      setPlayoffTeamMode(existingLeague.playoffTeamMode ?? (existingLeague.monitorPlayoffs ? 'AllTeams' : 'Off'));
      setPreseasonTeamMode(existingLeague.preseasonTeamMode ?? (existingLeague.monitorPreseason ? 'AllTeams' : 'Off'));
      setKeepAllEvents(existingLeague.keepAllEvents || false);
      setAllowHighlights(existingLeague.allowHighlights || false);
      setSearchQueryTemplate(existingLeague.searchQueryTemplate || '');
      setSearchTemplatePreview(null);
      setSelectedTags(existingLeague.tags || []);
      setMonitoredFacets(parseFacetRules(existingLeague.monitoredFacets));

      // Load monitored parts (only for fighting sports)
      // null = all parts monitored (default)
      // "" (empty string) = no parts monitored
      // "Part1,Part2" = specific parts monitored
      if (isFightingSport(league.strSport)) {
        const availableParts = getPartOptions(league.strSport);
        if (isFullEventOnly(existingLeague.monitoredParts)) {
          // Full Event = one whole file, no parts
          setMonitoredParts(new Set([FULL_EVENT_PART]));
        } else if (existingLeague.monitoredParts === null || existingLeague.monitoredParts === undefined) {
          // null = all parts selected (default)
          setMonitoredParts(new Set(availableParts));
        } else if (existingLeague.monitoredParts === '') {
          // Empty string = no parts selected
          setMonitoredParts(new Set());
        } else {
          // Specific parts string
          const parts = existingLeague.monitoredParts.split(',').filter((p: string) => p.trim());
          setMonitoredParts(new Set(parts));
        }
      }

      // Load monitored session types (only for motorsports with F1-style sessions)
      // null = all sessions monitored (default)
      // "" (empty string) = no sessions monitored
      // "Race,Qualifying" = specific sessions monitored
      if (isMotorsport(league.strSport) && availableSessionTypes.length > 0) {
        if (existingLeague.monitoredSessionTypes === null || existingLeague.monitoredSessionTypes === undefined) {
          // null = all sessions monitored (default)
          setMonitoredSessionTypes(new Set(availableSessionTypes));
          setSelectAllSessionTypes(true);
        } else if (existingLeague.monitoredSessionTypes === '') {
          // Empty string = no sessions selected
          setMonitoredSessionTypes(new Set());
          setSelectAllSessionTypes(false);
        } else {
          // Specific session types are selected
          const sessionTypes = existingLeague.monitoredSessionTypes.split(',').filter((s: string) => s.trim());
          setMonitoredSessionTypes(new Set(sessionTypes));
          setSelectAllSessionTypes(sessionTypes.length === availableSessionTypes.length);
        }
      }

      // Load monitored event types (only for UFC-style fighting leagues)
      // null = all event types monitored (default)
      // "" (empty string) = no event types monitored
      // "PPV,FightNight" = specific event types monitored
      if (usesFightingEventTypes(league.strSport, league.strLeague) && availableEventTypes.length > 0) {
        if (existingLeague.monitoredEventTypes === null || existingLeague.monitoredEventTypes === undefined) {
          // null = all event types monitored (default)
          setMonitoredEventTypes(new Set(availableEventTypes.map((et: { id: string }) => et.id)));
          setSelectAllEventTypes(true);
        } else if (existingLeague.monitoredEventTypes === '') {
          // Empty string = no event types selected
          setMonitoredEventTypes(new Set());
          setSelectAllEventTypes(false);
        } else {
          // Specific event types are selected
          const eventTypes = existingLeague.monitoredEventTypes.split(',').filter((s: string) => s.trim());
          setMonitoredEventTypes(new Set(eventTypes));
          setSelectAllEventTypes(eventTypes.length === availableEventTypes.length);
        }
      }

      // Per-type quality overrides (stored as a JSON map)
      try {
        const parsed = existingLeague.sessionTypeQualityProfiles
          ? JSON.parse(existingLeague.sessionTypeQualityProfiles)
          : {};
        setSessionTypeQualityProfiles(parsed && typeof parsed === 'object' ? parsed : {});
      } catch {
        setSessionTypeQualityProfiles({});
      }

      // Per-type retention overrides (stored as a JSON map)
      try {
        const parsed = existingLeague.sessionTypeRetentionDays
          ? JSON.parse(existingLeague.sessionTypeRetentionDays)
          : {};
        setSessionTypeRetentionDays(parsed && typeof parsed === 'object' ? parsed : {});
      } catch {
        setSessionTypeRetentionDays({});
      }
    }
  }, [editMode, isOpen, existingLeague, league?.strSport, league?.strLeague, availableSessionTypes, availableEventTypes]);

  // Reset selection when modal opens with a NEW league (but NOT in edit mode)
  // Use ref to track initialization, preventing re-initialization when async queries complete
  useEffect(() => {
    // Only initialize for add mode (not edit mode) when modal is open
    if (!editMode && isOpen && league?.idLeague) {
      // The session and event type defaults come from their own queries. This
      // effect runs once and then guards itself, so running before those
      // arrive left both sets empty for good, and handleAdd saves an empty set
      // as "monitor nothing" once the lists have loaded. A motorsport or
      // fighting league added that way synced no events at all. Wait for a
      // query still in flight rather than initialising without it.
      const waitingForSessionTypes = isMotorsport(league.strSport) && sessionTypesPending;
      const waitingForEventTypes =
        usesFightingEventTypes(league.strSport, league.strLeague) && eventTypesPending;

      if (waitingForSessionTypes || waitingForEventTypes) {
        return;
      }

      // Check if we've already initialized (use settingsRef for add mode too)
      if (initializedSettingsRef.current) {
        return; // Already initialized, don't reset state
      }

      // Mark as initialized
      initializedSettingsRef.current = true;

      // Reset state for new league
      setSelectedTeamIds(new Set());
      setSelectAll(false);
      setSearchQuery('');
      setMonitorType('Future');
      setFinalTeamMode('Off');
      setPlayoffTeamMode('Off');
      setPreseasonTeamMode('Off');
      setQualityProfileId(qualityProfiles.length > 0 ? qualityProfiles[0].id : null);
      setRetentionDays(0);
      setLeaguePriority(0);
      setAcquisitionPolicy({
        missingEnabled: true,
        missingMaxAgeDays: 0,
        upgradeEnabled: true,
        upgradeMaxAgeDays: 0,
      });
      // Default to the most-free-space accessible root folder so single-root
      // setups don't require a click and multi-root setups still surface a
      // sensible pre-selection.
      const accessibleRoots = rootFolders.filter(rf => rf.accessible);
      const bestRoot = accessibleRoots.slice().sort((a, b) => b.freeSpace - a.freeSpace)[0];
      setRootFolderId(bestRoot ? bestRoot.id : null);
      setSearchForMissingEvents(false);
      setSearchForCutoffUnmetEvents(false);
      setSearchQueryTemplate('');
      setSearchTemplatePreview(null);
      setSelectedTags([]);
      setSessionTypeQualityProfiles({});
      setSessionTypeRetentionDays({});
      setMonitoredFacets(null);

      // For fighting sports: default to all parts selected
      // Other sports (including motorsports) don't use parts
      if (isFightingSport(league.strSport)) {
        const defaultParts = getPartOptions(league.strSport);
        setMonitoredParts(new Set(defaultParts));
      } else {
        setMonitoredParts(new Set());
      }

      // For motorsports: default to all session types selected
      if (isMotorsport(league.strSport) && availableSessionTypes.length > 0) {
        setMonitoredSessionTypes(new Set(availableSessionTypes));
        setSelectAllSessionTypes(true);
      } else {
        setMonitoredSessionTypes(new Set());
        setSelectAllSessionTypes(false);
      }

      // For UFC-style fighting leagues: default to all event types selected
      if (usesFightingEventTypes(league.strSport, league.strLeague) && availableEventTypes.length > 0) {
        setMonitoredEventTypes(new Set(availableEventTypes.map((et: { id: string }) => et.id)));
        setSelectAllEventTypes(true);
      } else {
        setMonitoredEventTypes(new Set());
        setSelectAllEventTypes(false);
      }
    }
  }, [league?.idLeague, league?.strSport, league?.strLeague, editMode, isOpen, qualityProfiles, rootFolders, availableSessionTypes, availableEventTypes, sessionTypesPending, eventTypesPending]);

  // Clear initialization tracking when modal closes
  useEffect(() => {
    if (!isOpen) {
      initializedTeamsRef.current = false;
      initializedSettingsRef.current = false;
      initializedDataVersionRef.current = null;
      setShowEarlierTeams(false);
    }
  }, [isOpen]);

  const handleTeamToggle = (teamId: string) => {
    setSelectedTeamIds(prev => {
      const newSet = new Set(prev);
      if (newSet.has(teamId)) {
        newSet.delete(teamId);
      } else {
        newSet.add(teamId);
      }
      return newSet;
    });
  };

  const handleSelectAll = () => {
    if (selectAll) {
      setSelectedTeamIds(new Set());
      setSelectAll(false);
    } else {
      setSelectedTeamIds(new Set(teams.map(t => t.idTeam)));
      setSelectAll(true);
    }
  };

  const renderTeamButton = (team: Team) => {
    const isSelected = selectedTeamIds.has(team.idTeam);
    return (
      <button
        key={team.idTeam}
        type="button"
        onClick={() => handleTeamToggle(team.idTeam)}
        className={`flex min-h-11 items-center gap-3 rounded-lg border p-3 text-left transition-all ${
          isSelected ? 'border-red-600 bg-red-600/20' : 'border-gray-700 bg-black/30 hover:border-gray-600'
        }`}
      >
        {team.strTeamBadge && <img src={team.strTeamBadge} alt="" className="h-10 w-10 flex-none object-contain" />}
        <div className="min-w-0 flex-1">
          <div className="font-medium text-white">{team.strTeam}</div>
          {team.strTeamShort && <div className="text-xs text-gray-400">{team.strTeamShort}</div>}
        </div>
        <div className={`flex h-5 w-5 flex-none items-center justify-center rounded border-2 ${
          isSelected ? 'border-red-600 bg-red-600' : 'border-gray-600'
        }`}>
          {isSelected && <CheckIcon className="h-4 w-4 text-white" />}
        </div>
      </button>
    );
  };

  const handlePartToggle = (part: string) => {
    setMonitoredParts(prev => {
      // Full Event is exclusive. Unticking it brings back the earlier part
      // choices. Saving them unchanged also restores each event's own parts.
      const availableParts = league?.strSport ? getPartOptions(league.strSport) : [];
      const next = togglePartChoice(prev, part, availableParts, existingLeague?.partsBeforeFullEvent);
      return next;
    });
  };

  const handleSessionTypeToggle = (sessionType: string) => {
    setMonitoredSessionTypes(prev => {
      const newSet = new Set(prev);
      if (newSet.has(sessionType)) {
        newSet.delete(sessionType);
      } else {
        newSet.add(sessionType);
      }
      setSelectAllSessionTypes(newSet.size === availableSessionTypes.length);
      return newSet;
    });
  };

  const handleSelectAllSessionTypes = () => {
    if (selectAllSessionTypes) {
      setMonitoredSessionTypes(new Set());
      setSelectAllSessionTypes(false);
    } else {
      setMonitoredSessionTypes(new Set(availableSessionTypes));
      setSelectAllSessionTypes(true);
    }
  };

  const handleEventTypeToggle = (eventTypeId: string) => {
    setMonitoredEventTypes(prev => {
      const newSet = new Set(prev);
      if (newSet.has(eventTypeId)) {
        newSet.delete(eventTypeId);
      } else {
        newSet.add(eventTypeId);
      }
      setSelectAllEventTypes(newSet.size === availableEventTypes.length);
      return newSet;
    });
  };

  const handleSelectAllEventTypes = () => {
    if (selectAllEventTypes) {
      setMonitoredEventTypes(new Set());
      setSelectAllEventTypes(false);
    } else {
      setMonitoredEventTypes(new Set(availableEventTypes.map(et => et.id)));
      setSelectAllEventTypes(true);
    }
  };

  const handleAdd = () => {
    if (!league) return;

    const monitoredTeamIds = Array.from(selectedTeamIds);
    const availableParts = getPartOptions(league.strSport);

    // Only fighting sports use multi-part episodes
    // Motorsports do NOT use multi-part - each session is a separate event from Sportarr API
    // null = all parts monitored, "" = no parts monitored, "Part1,Part2" = specific parts
    let partsString: string | null = null;
    if (config?.enableMultiPartEpisodes && isFightingSport(league.strSport)) {
      partsString = monitoredPartsValue(monitoredParts, availableParts);
    }

    // For motorsports: session types to monitor
    // null = all sessions monitored, "" = no sessions monitored, "Race,Qualifying" = specific sessions
    let sessionTypesString: string | null = null;
    if (isMotorsport(league.strSport) && availableSessionTypes.length > 0) {
      if (monitoredSessionTypes.size === availableSessionTypes.length) {
        sessionTypesString = null; // All selected = null (monitor all)
      } else if (monitoredSessionTypes.size === 0) {
        sessionTypesString = ''; // None selected = empty string (monitor none)
      } else {
        sessionTypesString = Array.from(monitoredSessionTypes).join(','); // Specific sessions
      }
    }

    // For UFC-style fighting leagues: event types to monitor (PPV, Fight Night, DWCS)
    // null = all event types monitored, "" = no event types monitored, "PPV,FightNight" = specific types
    let eventTypesString: string | null = null;
    if (usesFightingEventTypes(league.strSport, league.strLeague) && availableEventTypes.length > 0) {
      if (monitoredEventTypes.size === availableEventTypes.length) {
        eventTypesString = null; // All selected = null (monitor all)
      } else if (monitoredEventTypes.size === 0) {
        eventTypesString = ''; // None selected = empty string (monitor none)
      } else {
        eventTypesString = Array.from(monitoredEventTypes).join(','); // Specific event types
      }
    }

    // Per-type quality overrides: keep only entries for types that are still
    // monitored (a deselected type never syncs, so its override is stale).
    const activeTypeKeys = new Set<string>([
      ...Array.from(monitoredSessionTypes),
      ...Array.from(monitoredEventTypes),
    ]);
    const prunedOverrides = Object.fromEntries(
      Object.entries(sessionTypeQualityProfiles).filter(([k, v]) => activeTypeKeys.has(k) && v > 0)
    );
    const sessionTypeQualityString = Object.keys(prunedOverrides).length > 0
      ? JSON.stringify(prunedOverrides)
      : null;
    // Keep entries for types that are no longer monitored (a deselected type
    // may come back), so this is not pruned like the quality map.
    const sessionTypeRetentionString = Object.keys(sessionTypeRetentionDays).length > 0
      ? JSON.stringify(sessionTypeRetentionDays)
      : null;

    onAdd(
      league,
      monitoredTeamIds,
      monitorType,
      qualityProfileId,
      searchForMissingEvents,
      searchForCutoffUnmetEvents,
      partsString,
      applyMonitoredPartsToEvents,
      sessionTypesString,
      eventTypesString,
      searchQueryTemplate.trim() || null,
      selectedTags,
      rootFolderId,
      monitorFinals,
      specialEventsMonitorType,
      monitorPlayoffs,
      monitorPreseason,
      finalTeamMode,
      playoffTeamMode,
      preseasonTeamMode,
      retentionDays,
      allowHighlights,
      sessionTypeQualityString,
      enableDvr,
      keepAllEvents,
      // A league without facets keeps what it has stored.
      facetSchema ? serializeFacetRules(monitoredFacets) : (existingLeague?.monitoredFacets ?? null),
      sessionTypeRetentionString,
      acquisitionPolicy.missingEnabled,
      acquisitionPolicy.missingMaxAgeDays,
      acquisitionPolicy.upgradeEnabled,
      acquisitionPolicy.upgradeMaxAgeDays,
      leaguePriority
    );
  };

  const searchTokens = [
    { token: '{League}', description: 'League name' },
    { token: '{Year}', description: 'Event year' },
    { token: '{Month}', description: 'Month (2 digits)' },
    { token: '{Day}', description: 'Day (2 digits)' },
    { token: '{Round}', description: 'Round number (zero-padded, e.g., 01)' },
    { token: '{Round:0}', description: 'Round number (no padding, e.g., 1)' },
    { token: '{Stage}', description: 'Stage number of a stage race (no padding, e.g. 16); empty when the title names no stage' },
    { token: '{Stage:00}', description: 'Stage number, zero-padded (e.g., 16 becomes 16, 1 becomes 01)' },
    { token: '{Week}', description: 'Week number' },
    { token: '{EventTitle}', description: 'Event title (raw)' },
    { token: '{EventName}', description: 'Event title with fighter matchup or stage number stripped (e.g. "Tour de France")' },
    { token: '{HomeTeam}', description: 'Home team' },
    { token: '{AwayTeam}', description: 'Away team' },
    { token: '{v}', description: 'Separator spelled with a single v' },
    { token: '{vs}', description: 'Separator spelled vs' },
    { token: '{Season}', description: 'Season' },
    { token: '{Part}', description: 'Part being searched (Prelims, Main Card); empty for whole-event searches' },
    { token: '{EventType}', description: 'Detected event type (PPV, Fight Night, Contender Series, Weekly)' },
  ];

  const insertToken = (token: string) => {
    const input = searchTemplateInputRef.current;
    if (input) {
      const start = input.selectionStart ?? searchQueryTemplate.length;
      const end = input.selectionEnd ?? searchQueryTemplate.length;
      const newValue = searchQueryTemplate.slice(0, start) + token + searchQueryTemplate.slice(end);
      setSearchQueryTemplate(newValue);
      // Restore cursor after React re-render
      requestAnimationFrame(() => {
        input.focus();
        const cursorPos = start + token.length;
        input.setSelectionRange(cursorPos, cursorPos);
      });
    } else {
      setSearchQueryTemplate(prev => prev + token);
    }
  };

  const loadSearchTemplatePreview = async () => {
    if (!leagueId) return;
    setIsLoadingPreview(true);
    try {
      const response = await apiPost(`/api/leagues/${leagueId}/search-template-preview`, {
        template: searchQueryTemplate.trim() || null,
      });
      if (response.ok) {
        setSearchTemplatePreview(await response.json());
      }
    } catch {
      // Preview is best-effort
    } finally {
      setIsLoadingPreview(false);
    }
  };

  // Calculate derived values only when league exists
  const selectedCount = selectedTeamIds.size;
  const logoUrl = league?.strBadge || league?.strLogo;
  const availableParts = league ? getPartOptions(league.strSport) : [];
  // Full Event and the parts exclude each other. Lock the side that cannot apply.
  const fullEventChosen = monitoredParts.has(FULL_EVENT_PART);
  const fullEventLocked = !fullEventChosen &&
    availableParts.some(part => monitoredParts.has(part));
  const selectedSessionTypesCount = monitoredSessionTypes.size;

  // Per-type quality dropdowns name the profile the league default resolves
  // to, so users never have to scroll down to the League Quality Profile
  // field to know what "default" means.
  const leagueProfileName = qualityProfiles.find(p => p.id === qualityProfileId)?.name;
  const leagueDefaultLabel = leagueProfileName ? `League default (${leagueProfileName})` : 'League default';
  const selectedEventTypesCount = monitoredEventTypes.size;
  // Show team selection for leagues with meaningful team data
  // Skip for: Motorsport (no home/away teams), Darts (individual players), Climbing (individual climbers), Gambling (individual poker players), Badminton/Table Tennis/Snooker (individual racket/cue players), individual Tennis (ATP, WTA), and UFC-style fighting leagues (use event types instead)
  const showTeamSelection = league ? !isTeamlessSport(league.strSport, league.strLeague, league.strSportFormat) && !usesFightingEventTypes(league.strSport, league.strLeague) : false;
  // Only fighting sports use multi-part episodes
  const showPartsSelection = config?.enableMultiPartEpisodes && league && isFightingSport(league.strSport);
  // Show session type selection for motorsports
  const showSessionTypeSelection = league && isMotorsport(league.strSport) && availableSessionTypes.length > 0;
  // Show event type selection for UFC-style fighting leagues
  const showEventTypeSelection = league && usesFightingEventTypes(league.strSport, league.strLeague) && availableEventTypes.length > 0;

  // Always render Transition to ensure cleanup callback runs
  // Use isOpen AND league existence to control visibility
  return (
    <>
    <Transition
      appear
      show={isOpen && !!league}
      as={Fragment}
      unmount={true}
      afterLeave={() => {
        // Safety net: remove any lingering inert attributes
        document.querySelectorAll('[inert]').forEach((el) => {
          el.removeAttribute('inert');
        });
      }}
    >
      <Dialog as="div" className="relative z-[60]" onClose={onClose}>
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

        {/* The panel scrolls, not this container. Headless UI closes the
            dialog when a pointerdown lands outside the panel, and Firefox
            sends one for the container's own scrollbar. Scrolling here let a
            drag on that scrollbar shut the modal before the user could save. */}
        <div className="fixed inset-0 overflow-hidden">
          <div className="flex min-h-full items-center justify-center p-4 text-center">
            <Transition.Child
              as={Fragment}
              enter="ease-out duration-300"
              enterFrom="opacity-0 scale-95"
              enterTo="opacity-100 scale-100"
              leave="ease-in duration-200"
              leaveFrom="opacity-100 scale-100"
              leaveTo="opacity-0 scale-95"
            >
              <Dialog.Panel className="w-full max-w-4xl mx-2 md:mx-4 transform max-h-[calc(100dvh-2rem)] overflow-y-auto rounded-lg bg-gradient-to-br from-gray-900 to-black border border-red-900/30 text-left align-middle shadow-xl transition-all">
                {/* Header */}
                <div className="border-b border-red-900/30 p-4 md:p-6">
                  <div className="flex items-start justify-between">
                    <div className="flex items-center gap-3 md:gap-4 min-w-0 flex-1">
                      {logoUrl && (
                        <img
                          src={logoUrl}
                          alt={league?.strLeague || 'League'}
                          className="w-10 h-10 md:w-16 md:h-16 object-contain flex-shrink-0"
                        />
                      )}
                      <div className="min-w-0">
                        <Dialog.Title as="h3" className="text-lg md:text-2xl font-bold text-white truncate">
                          {editMode ? 'Edit ' : 'Add '}{league?.strLeague || ''}
                        </Dialog.Title>
                        <div className="flex flex-wrap items-center gap-2 mt-1">
                          <span className="px-2 py-0.5 md:py-1 bg-red-600/20 text-red-400 text-xs rounded font-medium">
                            {league?.strSport || ''}
                          </span>
                          {league?.strCountry && (
                            <span className="text-xs md:text-sm text-gray-400">{league.strCountry}</span>
                          )}
                        </div>
                      </div>
                    </div>
                    <button
                      onClick={onClose}
                      className="text-gray-400 hover:text-white transition-colors flex-shrink-0 ml-2"
                    >
                      <XMarkIcon className="w-5 h-5 md:w-6 md:h-6" />
                    </button>
                  </div>
                </div>

                {/* Team Selection (for non-motorsport leagues) */}
                {showTeamSelection && (
                  <div className="p-4 md:p-6">
                    <div className="mb-3 md:mb-4">
                      <h4 className="text-base md:text-lg font-semibold text-white mb-1 md:mb-2">
                        Select Teams to Monitor
                      </h4>
                      <p className="text-xs md:text-sm text-gray-400">
                        Choose which teams you want to follow. Only events involving selected teams will be synced.
                        {teams.length > 0 && selectedCount === 0 && (
                          <span className="text-yellow-500"> No teams selected = league will not be monitored.</span>
                        )}
                        {teams.length === 0 && !isLoadingTeams && (
                          <span className="text-green-400"> No team data available - all events will be monitored.</span>
                        )}
                      </p>
                    </div>

                    {/* Loading State */}
                    {isLoadingTeams && (
                      <div className="flex flex-col items-center justify-center py-12">
                        <div className="animate-spin rounded-full h-12 w-12 border-b-2 border-red-600 mb-4"></div>
                        <p className="text-gray-400">Loading teams...</p>
                      </div>
                    )}

                    {/* Teams List */}
                    {!isLoadingTeams && teams.length > 0 && (
                      <>
                        {/* Select All */}
                        <div className="mb-4 p-3 bg-black/50 rounded-lg border border-red-900/20">
                          <button
                            onClick={handleSelectAll}
                            className="flex items-center justify-between w-full text-left"
                          >
                            <span className="font-medium text-white">
                              {selectAll ? 'Deselect All' : 'Select All'} ({teams.length} teams)
                            </span>
                            <div className={`w-5 h-5 rounded border-2 flex items-center justify-center transition-colors ${
                              selectAll ? 'bg-red-600 border-red-600' : 'border-gray-600'
                            }`}>
                              {selectAll && <CheckIcon className="w-4 h-4 text-white" />}
                            </div>
                          </button>
                        </div>

                        {teams.length >= 25 && (
                          <div className="mb-4">
                            <div className="relative">
                              <MagnifyingGlassIcon className="absolute left-3 top-1/2 -translate-y-1/2 w-5 h-5 text-gray-500" />
                              <input
                                type="text"
                                value={searchQuery}
                                onChange={(e) => setSearchQuery(e.target.value)}
                                placeholder="Filter Teams (e.g. Kansas City, Detroit, Liverpool)..."
                                className="w-full pl-10 pr-4 py-3 bg-black border border-red-900/30 rounded-lg text-white placeholder-gray-500 focus:outline-none focus:border-red-600 focus:ring-1 focus:ring-red-600"
                              />
                            </div>
                          </div>
                        )}

                        {hasEarlierTeams && (
                          <div className="mb-3">
                            <div className="font-semibold text-white">Recent teams ({filteredGroups.recent.length})</div>
                            <div className="text-xs text-gray-400">Teams in the three newest seasons with events.</div>
                          </div>
                        )}
                        <div className="grid max-h-96 grid-cols-1 gap-3 overflow-y-auto md:grid-cols-2">
                          {filteredGroups.recent.map(renderTeamButton)}
                        </div>
                        {hasEarlierTeams && (
                          <div className="mt-4">
                            {earlierForcedOpen ? (
                              <div className="font-semibold text-white">Older teams ({filteredGroups.earlier.length})</div>
                            ) : (
                              <button
                                type="button"
                                onClick={() => setShowEarlierTeams(!showEarlierTeams)}
                                aria-expanded={earlierOpen}
                                className={`${BUTTON_SECONDARY} w-full gap-2`}
                              >
                                <span>Older teams ({filteredGroups.earlier.length})</span>
                                <ChevronDownIcon className={`h-4 w-4 transition-transform ${earlierOpen ? 'rotate-180' : ''}`} />
                              </button>
                            )}
                            {earlierOpen && (
                              <div className="mt-3 grid max-h-96 grid-cols-1 gap-3 overflow-y-auto md:grid-cols-2">
                                {filteredGroups.earlier.map(renderTeamButton)}
                              </div>
                            )}
                          </div>
                        )}

                        <div className="mt-4 p-3 bg-black/50 rounded-lg border border-red-900/20 space-y-3">
                          <div>
                            <div className="text-sm font-semibold text-white">Special events</div>
                            <div className="text-xs text-gray-400 mt-1">
                              Choose which teams to follow for each part of the season. Off keeps the games in the schedule but does not monitor them.
                            </div>
                          </div>
                          <label className="block text-sm font-medium text-white">
                            Finals and championships
                            <select value={finalTeamMode} onChange={(e) => setFinalTeamMode(e.target.value)} className="mt-2 w-full rounded-lg border border-gray-700 bg-gray-800 px-4 py-2 text-white focus:border-red-600 focus:outline-none focus:ring-1 focus:ring-red-500">
                              <option value="Off">Off</option><option value="SelectedTeams">Selected teams</option><option value="AllTeams">All teams</option>
                            </select>
                          </label>
                          <label className="block text-sm font-medium text-white">
                            Postseason
                            <select value={playoffTeamMode} onChange={(e) => setPlayoffTeamMode(e.target.value)} className="mt-2 w-full rounded-lg border border-gray-700 bg-gray-800 px-4 py-2 text-white focus:border-red-600 focus:outline-none focus:ring-1 focus:ring-red-500">
                              <option value="Off">Off</option><option value="SelectedTeams">Selected teams</option><option value="AllTeams">All teams</option>
                            </select>
                          </label>
                          <label className="block text-sm font-medium text-white">
                            Preseason
                            <select value={preseasonTeamMode} onChange={(e) => setPreseasonTeamMode(e.target.value)} className="mt-2 w-full rounded-lg border border-gray-700 bg-gray-800 px-4 py-2 text-white focus:border-red-600 focus:outline-none focus:ring-1 focus:ring-red-500">
                              <option value="Off">Off</option><option value="SelectedTeams">Selected teams</option><option value="AllTeams">All teams</option>
                            </select>
                          </label>


                          {/* How far back the toggles above reach. Without
                              this they silently meant every season the league
                              has ever had, so switching on finals brought back
                              a championship from decades ago. */}
                          {(finalTeamMode !== 'Off' || playoffTeamMode !== 'Off' || preseasonTeamMode !== 'Off') && (
                            <div className="p-3 rounded-lg bg-gray-800">
                              <label className="block text-sm font-medium text-white mb-1">
                                Monitor those special events from
                              </label>
                              <div className="text-xs text-gray-400 mb-2">
                                How far back this reaches. It does not change which of your teams' games are monitored.
                              </div>
                              <select
                                value={specialEventsMonitorType}
                                onChange={(e) => setSpecialEventsMonitorType(e.target.value)}
                                className="w-full px-3 py-2 bg-black border border-red-900/30 rounded-lg text-white focus:outline-none focus:border-red-600 focus:ring-1 focus:ring-red-600"
                              >
                                <option value="All">Every season (including seasons long finished)</option>
                                <option value="Future">Future only (events that haven't happened yet)</option>
                                <option value="CurrentSeason">Current season only</option>
                                <option value="LatestSeason">Latest season only</option>
                                <option value="NextSeason">Next season only</option>
                                <option value="Recent">Recent (last 30 days)</option>
                              </select>
                            </div>
                          )}
                        </div>

                        <div className="mt-4 space-y-3 rounded-lg border border-red-900/20 bg-black/50 p-3">
                          <div>
                            <div className="text-sm font-semibold text-white">League event visibility</div>
                            <p id="league-event-visibility-description" className="mt-1 text-xs text-gray-400">
                              Store and show events outside your selected teams. These extra events stay unmonitored and use database space.
                            </p>
                          </div>
                          <label className="flex min-h-11 items-center gap-3 py-3 cursor-pointer text-sm font-medium text-white">
                            <input
                              type="checkbox"
                              aria-describedby="league-event-visibility-description"
                              checked={keepAllEvents}
                              onChange={(e) => setKeepAllEvents(e.target.checked)}
                              className="w-5 h-5 bg-black border-2 border-gray-600 rounded text-red-600 focus:ring-red-600 focus:ring-offset-0 focus:ring-2"
                            />
                            Show all events
                          </label>
                          {/* Turning the setting off stops new games being
                              stored but leaves the ones already here, so the
                              way out sits with the setting that put them
                              there. Shown only when there is something to
                              remove. */}
                          {cleanupOfferStands && removableCount > 0 && (
                            <p className="text-xs text-gray-400">
                              {removableCount.toLocaleString()} stored {removableCount === 1 ? 'game is' : 'games are'} not part of what you follow.{' '}
                              <button
                                type="button"
                                onClick={() => setConfirmingCleanup(true)}
                                className="text-red-400 underline underline-offset-2 hover:text-red-300"
                              >
                                Remove them
                              </button>
                            </p>
                          )}
                        </div>
                      </>
                    )}

                    {/* No Teams */}
                    {!isLoadingTeams && teams.length === 0 && (
                      <div className="text-center py-12">
                        <p className="text-gray-400">
                          No teams found for this league. All events will be monitored.
                        </p>
                      </div>
                    )}
                  </div>
                )}

                {/* Session Type Selection (for Motorsports) */}
                {showSessionTypeSelection && (
                  <div className="p-6">
                    <div className="mb-4">
                      <h4 className="text-lg font-semibold text-white mb-2">
                        Select Session Types to Monitor
                      </h4>
                      <p className="text-sm text-gray-400">
                        Choose which types of sessions you want to monitor. Each session is a separate event.
                        {selectedSessionTypesCount === 0 && (
                          <span className="text-yellow-500"> No sessions selected = none will be monitored.</span>
                        )}
                      </p>
                    </div>

                    {/* Select All */}
                    <div className="mb-4 p-3 bg-black/50 rounded-lg border border-red-900/20">
                      <button
                        onClick={handleSelectAllSessionTypes}
                        className="flex items-center justify-between w-full text-left"
                      >
                        <span className="font-medium text-white">
                          {selectAllSessionTypes ? 'Deselect All' : 'Select All'} ({availableSessionTypes.length} session types)
                        </span>
                        <div className={`w-5 h-5 rounded border-2 flex items-center justify-center transition-colors ${
                          selectAllSessionTypes ? 'bg-red-600 border-red-600' : 'border-gray-600'
                        }`}>
                          {selectAllSessionTypes && <CheckIcon className="w-4 h-4 text-white" />}
                        </div>
                      </button>
                    </div>

                    {/* Session Type Grid */}
                    <div className="grid grid-cols-1 md:grid-cols-2 gap-3">
                      {availableSessionTypes.map((sessionType) => {
                        const isSelected = monitoredSessionTypes.has(sessionType);
                        return (
                          <div
                            key={sessionType}
                            className={`p-3 rounded-lg border transition-all ${
                              isSelected
                                ? 'bg-red-600/20 border-red-600'
                                : 'bg-black/30 border-gray-700 hover:border-gray-600'
                            }`}
                          >
                            <button
                              onClick={() => handleSessionTypeToggle(sessionType)}
                              className="flex w-full items-center gap-3 text-left"
                            >
                              <div className="flex-1">
                                <div className="font-medium text-white">{sessionType}</div>
                              </div>
                              <div className={`w-5 h-5 rounded border-2 flex items-center justify-center transition-colors ${
                                isSelected ? 'bg-red-600 border-red-600' : 'border-gray-600'
                              }`}>
                                {isSelected && <CheckIcon className="w-4 h-4 text-white" />}
                              </div>
                            </button>
                            <div className="mt-2 flex items-center gap-2">
                              <span className="text-xs text-gray-400">Keep (days)</span>
                              <input
                                type="number"
                                min="0"
                                placeholder="League default"
                                value={sessionTypeRetentionDays[sessionType] ?? ''}
                                onChange={(e) => setTypeRetentionDays(sessionType, parseKeepDaysInput(e.target.value))}
                                onClick={(e) => e.stopPropagation()}
                                className="w-24 min-w-0 rounded-lg border border-gray-700 bg-gray-800 px-2 py-1.5 text-sm text-white focus:border-red-600 focus:outline-none"
                              />
                            </div>
                            {isSelected && (
                              <div className="mt-2 flex items-center gap-2">
                                <span className="text-xs text-gray-400">Quality</span>
                                <select
                                  value={sessionTypeQualityProfiles[sessionType] ?? 0}
                                  onChange={(e) => setTypeQualityProfile(sessionType, parseInt(e.target.value, 10))}
                                  className="flex-1 min-w-0 rounded-lg border border-gray-700 bg-gray-800 px-2 py-1.5 text-sm text-white focus:border-red-600 focus:outline-none"
                                >
                                  <option value={0}>{leagueDefaultLabel}</option>
                                  {qualityProfiles.map((profile) => (
                                    <option key={profile.id} value={profile.id}>{profile.name}</option>
                                  ))}
                                </select>
                              </div>
                            )}
                          </div>
                        );
                      })}
                    </div>
                  </div>
                )}

                {/* Event filters by facet, for example gender and discipline */}
                {facetSchema && (
                  <div className="p-6">
                    <div className="mb-4">
                      <h4 className="text-lg font-semibold text-white mb-2">
                        Choose Events to Monitor
                      </h4>
                      <p className="text-sm text-gray-400">
                        Pick the {facetSchema.dimensions.map(d => d.label.toLowerCase()).join(' and ')} you want.
                      </p>
                    </div>
                    <EventFacetPicker
                      schema={facetSchema}
                      value={monitoredFacets}
                      onChange={setMonitoredFacets}
                      editMode={editMode}
                    />
                  </div>
                )}

                {/* Event Type Selection (per-promotion fighting leagues) */}
                {showEventTypeSelection && (
                  <div className="p-6">
                    <div className="mb-4">
                      <h4 className="text-lg font-semibold text-white mb-2">
                        Select Event Types to Monitor
                      </h4>
                      <p className="text-sm text-gray-400">
                        Choose which types of {league?.strLeague ?? 'these'} events you want to monitor.
                        {selectedEventTypesCount === 0 && (
                          <span className="text-yellow-500"> No event types selected = no events will be monitored.</span>
                        )}
                      </p>
                    </div>

                    {/* Select All */}
                    <div className="mb-4 p-3 bg-black/50 rounded-lg border border-red-900/20">
                      <button
                        onClick={handleSelectAllEventTypes}
                        className="flex items-center justify-between w-full text-left"
                      >
                        <span className="font-medium text-white">
                          {selectAllEventTypes ? 'Deselect All' : 'Select All'} ({availableEventTypes.length} event types)
                        </span>
                        <div className={`w-5 h-5 rounded border-2 flex items-center justify-center transition-colors ${
                          selectAllEventTypes ? 'bg-red-600 border-red-600' : 'border-gray-600'
                        }`}>
                          {selectAllEventTypes && <CheckIcon className="w-4 h-4 text-white" />}
                        </div>
                      </button>
                    </div>

                    {/* Event Type Grid */}
                    <div className="grid grid-cols-1 gap-3">
                      {availableEventTypes.map((eventType) => {
                        const isSelected = monitoredEventTypes.has(eventType.id);
                        return (
                          <div
                            key={eventType.id}
                            className={`p-3 rounded-lg border transition-all ${
                              isSelected
                                ? 'bg-red-600/20 border-red-600'
                                : 'bg-black/30 border-gray-700 hover:border-gray-600'
                            }`}
                          >
                            <button
                              onClick={() => handleEventTypeToggle(eventType.id)}
                              className="flex w-full items-center gap-3 text-left"
                            >
                              <div className="flex-1">
                                <div className="font-medium text-white">{eventType.displayName}</div>
                                <div className="text-xs text-gray-400">e.g., {eventType.examples.join(', ')}</div>
                              </div>
                              <div className={`w-5 h-5 rounded border-2 flex items-center justify-center transition-colors ${
                                isSelected ? 'bg-red-600 border-red-600' : 'border-gray-600'
                              }`}>
                                {isSelected && <CheckIcon className="w-4 h-4 text-white" />}
                              </div>
                            </button>
                            <div className="mt-2 flex items-center gap-2">
                              <span className="text-xs text-gray-400">Keep (days)</span>
                              <input
                                type="number"
                                min="0"
                                placeholder="League default"
                                value={sessionTypeRetentionDays[eventType.id] ?? ''}
                                onChange={(e) => setTypeRetentionDays(eventType.id, parseKeepDaysInput(e.target.value))}
                                onClick={(e) => e.stopPropagation()}
                                className="w-24 min-w-0 rounded-lg border border-gray-700 bg-gray-800 px-2 py-1.5 text-sm text-white focus:border-red-600 focus:outline-none"
                              />
                            </div>
                            {isSelected && (
                              <div className="mt-2 flex items-center gap-2">
                                <span className="text-xs text-gray-400">Quality</span>
                                <select
                                  value={sessionTypeQualityProfiles[eventType.id] ?? 0}
                                  onChange={(e) => setTypeQualityProfile(eventType.id, parseInt(e.target.value, 10))}
                                  className="flex-1 min-w-0 rounded-lg border border-gray-700 bg-gray-800 px-2 py-1.5 text-sm text-white focus:border-red-600 focus:outline-none"
                                >
                                  <option value={0}>{leagueDefaultLabel}</option>
                                  {qualityProfiles.map((profile) => (
                                    <option key={profile.id} value={profile.id}>{profile.name}</option>
                                  ))}
                                </select>
                                {/* All parts of a multi-part card follow the event's profile,
                                    so prelims and main card always land at the same quality. */}
                              </div>
                            )}
                          </div>
                        );
                      })}
                    </div>
                  </div>
                )}

                {/* Monitoring Options */}
                <div className="px-6 pb-6 border-t border-red-900/20 pt-6">
                  <h4 className="text-lg font-semibold text-white mb-4">
                    Monitoring Options
                  </h4>

                  {/* Monitor Type */}
                  <div className="mb-4">
                    <label className="block text-sm font-medium text-gray-300 mb-2">
                      Monitor Events
                    </label>
                    <select
                      value={monitorType}
                      onChange={(e) => {
                        const value = e.target.value;
                        setMonitorType(value);
                        // Specials Only monitors nothing until at least one
                        // special-event toggle is on; default to finals +
                        // playoffs so the selection does something immediately.
                        if (value === 'SpecialsOnly' && finalTeamMode === 'Off' && playoffTeamMode === 'Off' && preseasonTeamMode === 'Off') {
                          setFinalTeamMode('AllTeams');
                          setPlayoffTeamMode('AllTeams');
                        }
                      }}
                      className="w-full px-3 py-2 bg-black border border-red-900/30 rounded-lg text-white focus:outline-none focus:border-red-600 focus:ring-1 focus:ring-red-600"
                    >
                      <option value="All">All Events (past, present, and future)</option>
                      <option value="Future">Future Events (events that haven't occurred yet)</option>
                      <option value="CurrentSeason">Current Season Only</option>
                      <option value="LatestSeason">Latest Season Only</option>
                      <option value="NextSeason">Next Season Only</option>
                      <option value="Recent">Recent Events (last 30 days)</option>
                      <option value="SpecialsOnly">Special Events Only (finals / playoffs / preseason)</option>
                      <option value="None">None (manual monitoring only)</option>
                    </select>
                    {monitorType === 'Future' && (
                      <p className="text-xs text-gray-400 mt-2">
                        Events added while upcoming stay monitored after they air. Unmonitor an event to stop future downloads for it.
                      </p>
                    )}
                    {monitorType === 'SpecialsOnly' && (
                      <p className="text-xs text-gray-400 mt-2">
                        Monitors only special events across all seasons, using the Special events
                        toggles (finals, playoffs, preseason). Great for collecting every
                        championship game without following the whole league.
                      </p>
                    )}
                    {monitorType === 'LatestSeason' && (
                      <p className="text-xs text-gray-400 mt-2">
                        Monitors the most recent season with real event data. Unlike "Current
                        Season Only", this stays on last season during an off-season gap instead
                        of switching to an empty upcoming season the moment the calendar year rolls
                        over.
                      </p>
                    )}
                  </div>

                  {/* Allow Highlights */}
                  <div className="mb-4">
                    <label className="flex items-center gap-3 cursor-pointer">
                      <input
                        type="checkbox"
                        checked={allowHighlights}
                        onChange={(e) => setAllowHighlights(e.target.checked)}
                        className="w-5 h-5 bg-black border-2 border-gray-600 rounded text-red-600 focus:ring-red-600 focus:ring-offset-0 focus:ring-2"
                      />
                      <div>
                        <div className="text-sm font-medium text-white">Allow highlights releases</div>
                        <div className="text-xs text-gray-400">
                          Grab releases tagged Highlights, skipping the full-event size checks for them.
                          Useful for sports like sumo where each day ships as a multi-hour Live cut and a short Highlights cut.
                        </div>
                      </div>
                    </label>
                  </div>

                  {/* Enable IPTV DVR — add-only, see enableDvr state comment.
                      Editing this after add happens on the league page's own
                      DVR section. */}
                  {!editMode && (
                    <div className="mb-4">
                      <label className="flex items-center gap-3 cursor-pointer">
                        <input
                          type="checkbox"
                          checked={enableDvr}
                          onChange={(e) => setEnableDvr(e.target.checked)}
                          className="w-5 h-5 bg-black border-2 border-gray-600 rounded text-red-600 focus:ring-red-600 focus:ring-offset-0 focus:ring-2"
                        />
                        <div>
                          <div className="text-sm font-medium text-white">Enable IPTV DVR</div>
                          <div className="text-xs text-gray-400">
                            Allow the DVR auto-scheduler to resolve channels and record this league's
                            events, including through EPG/broadcaster matching with no channel manually
                            mapped. Turn off to keep this league on indexer downloads only - it stays
                            monitored either way. Editable later from the league page.
                          </div>
                        </div>
                      </label>
                    </div>
                  )}

                  {/* Monitor Parts (Fighting Sports - shown in monitoring options) */}
                  {showPartsSelection && (
                    <div className="mb-4">
                      <label className="block text-sm font-medium text-gray-300 mb-2">
                        Monitor Parts
                      </label>
                      <div className="space-y-2">
                        {availableParts.map((part) => (
                          <label
                            key={part}
                            className={`flex items-center gap-3 ${fullEventChosen ? 'cursor-not-allowed opacity-50' : 'cursor-pointer'}`}
                            title={fullEventChosen ? 'Turn off Full Event to choose parts' : undefined}
                          >
                            <input
                              type="checkbox"
                              checked={monitoredParts.has(part)}
                              disabled={fullEventChosen}
                              onChange={() => handlePartToggle(part)}
                              className="w-5 h-5 bg-black border-2 border-gray-600 rounded text-red-600 focus:ring-red-600 focus:ring-offset-0 focus:ring-2"
                            />
                            <span className="text-sm text-white">{part}</span>
                          </label>
                        ))}
                        <label
                          className={`flex items-start gap-3 ${fullEventLocked ? 'cursor-not-allowed opacity-50' : 'cursor-pointer'}`}
                          title={fullEventLocked ? 'Untick every part to choose Full Event' : undefined}
                        >
                          <input
                            type="checkbox"
                            checked={monitoredParts.has(FULL_EVENT_PART)}
                            disabled={fullEventLocked}
                            onChange={() => handlePartToggle(FULL_EVENT_PART)}
                            className="shrink-0 w-5 h-5 bg-black border-2 border-gray-600 rounded text-red-600 focus:ring-red-600 focus:ring-offset-0 focus:ring-2"
                          />
                          <span className="text-sm text-white">
                            {FULL_EVENT_PART}
                            <span className="ml-2 text-xs text-gray-400">
                              Downloads the whole card as one file, not as parts. Turn it off to get your part choices back.
                            </span>
                          </span>
                        </label>
                      </div>
                      <p className="text-xs text-gray-400 mt-2">
                        Select which parts of fight cards to monitor. Unselected parts will not be searched.
                        {editMode && ' Changes will apply to all existing events in this league.'}
                      </p>
                    </div>
                  )}

                  {/* Root Folder — surfaced only on add. Editing the root
                      after add is a destructive operation (it'd require
                      moving files), which is tracked separately under the
                      "move league" workflow and isn't wired up here yet. */}
                  {!editMode && (
                    <div className="mb-4">
                      <label className="block text-sm font-medium text-gray-300 mb-2">
                        Root Folder
                      </label>
                      {rootFolders.length === 0 ? (
                        <div className="px-3 py-2 bg-black border border-yellow-700/50 rounded-lg text-yellow-300 text-sm">
                          No root folders configured. Add one under Settings &rarr; Media Management before adding leagues.
                        </div>
                      ) : (
                        <>
                          <select
                            value={rootFolderId ?? ''}
                            onChange={(e) => {
                              const newRootId = e.target.value ? parseInt(e.target.value) : null;
                              setRootFolderId(newRootId);
                              // Cascade per-root defaults (Phase 4): if the
                              // selected root has a pinned Quality Profile,
                              // adopt it. The user can still override
                              // manually after — we only auto-apply when
                              // the root actually has a default to give.
                              if (newRootId != null) {
                                const picked = rootFolders.find(rf => rf.id === newRootId);
                                if (picked?.defaultQualityProfileId != null) {
                                  setQualityProfileId(picked.defaultQualityProfileId);
                                }
                              }
                            }}
                            className="w-full px-3 py-2 bg-black border border-red-900/30 rounded-lg text-white focus:outline-none focus:border-red-600 focus:ring-1 focus:ring-red-600"
                          >
                            {rootFolders.map(rf => {
                              const freeGiB = rf.freeSpace > 0 ? (rf.freeSpace / (1024 ** 3)).toFixed(1) : '?';
                              const status = rf.accessible ? '' : ' (inaccessible)';
                              return (
                                <option key={rf.id} value={rf.id} disabled={!rf.accessible}>
                                  {rf.path} — {freeGiB} GiB free{status}
                                </option>
                              );
                            })}
                          </select>
                          <p className="text-xs text-gray-400 mt-2">
                            All events for this league will be imported under this folder.
                            {(() => {
                              const r = rootFolders.find(rf => rf.id === rootFolderId);
                              const hints: string[] = [];
                              if (r?.defaultQualityProfileId != null) {
                                const p = qualityProfiles.find(qp => qp.id === r.defaultQualityProfileId);
                                if (p) hints.push(`default profile: ${p.name}`);
                              }
                              if (r?.defaultDownloadClientCategory) {
                                hints.push(`download category: ${r.defaultDownloadClientCategory}`);
                              }
                              return hints.length > 0 ? ` (${hints.join(' · ')})` : '';
                            })()}
                          </p>
                        </>
                      )}
                    </div>
                  )}

                  {/* League Quality Profile */}
                  <div className="mb-4">
                    <label className="block text-sm font-medium text-gray-300 mb-2">
                      League Quality Profile
                    </label>
                    <select
                      value={qualityProfileId || ''}
                      onChange={(e) => setQualityProfileId(e.target.value ? parseInt(e.target.value) : null)}
                      className="w-full px-3 py-2 bg-black border border-red-900/30 rounded-lg text-white focus:outline-none focus:border-red-600 focus:ring-1 focus:ring-red-600"
                    >
                      <option value="">No Quality Profile</option>
                      {qualityProfiles.map(profile => (
                        <option key={profile.id} value={profile.id}>
                          {profile.name}
                        </option>
                      ))}
                    </select>
                    <p className="text-xs text-gray-400 mt-2">
                      Used for every event unless a session or event type above overrides it with
                      its own quality.{editMode && ' Changes will apply to all events in this league.'}
                    </p>
                  </div>

                  {/* Event Retention */}
                  <div className="mb-4">
                    <label className="block text-sm font-medium text-gray-300 mb-2">
                      Delete Events After
                    </label>
                    <div className="flex items-center gap-2">
                      <input
                        type="number"
                        min={0}
                        value={retentionDays}
                        onChange={(e) => setRetentionDays(Math.max(0, Number(e.target.value) || 0))}
                        className="w-28 px-3 py-2 bg-black border border-red-900/30 rounded-lg text-white focus:outline-none focus:border-red-600 focus:ring-1 focus:ring-red-600"
                      />
                      <span className="text-sm text-gray-400">days after the event airs (0 = keep forever)</span>
                    </div>
                    <p className="text-xs text-gray-400 mt-2">
                      Checked once a day. Events past this age are unmonitored and their files deleted,
                      using the recycle bin when one is configured.
                    </p>
                  </div>

                  {/* Automatic Acquisition Windows (issue #281) */}
                  <AcquisitionPolicyFields
                    missingEnabled={acquisitionPolicy.missingEnabled}
                    missingMaxAgeDays={acquisitionPolicy.missingMaxAgeDays}
                    upgradeEnabled={acquisitionPolicy.upgradeEnabled}
                    upgradeMaxAgeDays={acquisitionPolicy.upgradeMaxAgeDays}
                    onValuesChange={setAcquisitionPolicy}
                  />

                  {/* Recording Priority (issue #504), edit-only */}
                  {editMode && (
                    <div className="mb-4">
                      <label className="block text-sm font-medium text-gray-300 mb-2">
                        Recording Priority
                      </label>
                      <div className="flex items-center gap-2">
                        <input
                          type="number"
                          min={0}
                          max={100}
                          value={leaguePriority}
                          onChange={(e) => setLeaguePriority(Math.max(0, Math.min(100, Number(e.target.value) || 0)))}
                          className="w-28 px-3 py-2 bg-black border border-red-900/30 rounded-lg text-white focus:outline-none focus:border-red-600 focus:ring-1 focus:ring-red-600"
                        />
                        <span className="text-sm text-gray-400">0-100, higher wins</span>
                      </div>
                      <p className="text-xs text-gray-400 mt-2">
                        Used when the DVR conflict policy is Preempt. An event's rank is the
                        highest of its home team, away team and this league, and the
                        lowest-ranked overlapping recording gives up its stream slot.
                      </p>
                    </div>
                  )}

                  {/* Search Options */}
                  <div className="space-y-3">
                    <label className="flex items-center gap-3 cursor-pointer">
                      <input
                        type="checkbox"
                        checked={searchForMissingEvents}
                        onChange={(e) => setSearchForMissingEvents(e.target.checked)}
                        className="w-5 h-5 bg-black border-2 border-gray-600 rounded text-red-600 focus:ring-red-600 focus:ring-offset-0 focus:ring-2"
                      />
                      <div>
                        <div className="text-sm font-medium text-white">Search for missing events on add/update</div>
                        <div className="text-xs text-gray-400">Automatically search when league is added or settings change</div>
                      </div>
                    </label>

                    <label className="flex items-center gap-3 cursor-pointer">
                      <input
                        type="checkbox"
                        checked={searchForCutoffUnmetEvents}
                        onChange={(e) => setSearchForCutoffUnmetEvents(e.target.checked)}
                        className="w-5 h-5 bg-black border-2 border-gray-600 rounded text-red-600 focus:ring-red-600 focus:ring-offset-0 focus:ring-2"
                      />
                      <div>
                        <div className="text-sm font-medium text-white">Search for upgrades on add/update</div>
                        <div className="text-xs text-gray-400">Search for quality upgrades when league is added or settings change</div>
                      </div>
                    </label>
                    <p className="text-xs text-gray-400">
                      These options only start searches when you add or update this league. Other automatic searches, RSS feeds, and pushed releases can still upgrade monitored events. Turn off upgrades in the quality profile to stop automatic replacements.
                    </p>
                  </div>

                  {/* Custom Search Query Template */}
                  <div className="mt-6 pt-4 border-t border-red-900/20">
                    <label className="block text-sm font-medium text-gray-300 mb-1">
                      Custom Search Query Template
                    </label>
                    <p className="text-xs text-gray-500 mb-2">
                      Override the default search query pattern. Leave blank to use the built-in query logic.
                      Put one template per line to cover release groups that name events differently. Every line is
                      searched and the results are combined, starting with the first.
                    </p>
                    <div className="flex gap-2">
                      <textarea
                        ref={searchTemplateInputRef}
                        rows={Math.min(6, Math.max(2, searchQueryTemplate.split('\n').length + 1))}
                        value={searchQueryTemplate}
                        onChange={(e) => { setSearchQueryTemplate(e.target.value); setSearchTemplatePreview(null); }}
                        placeholder={'One template per line, e.g.\n{League} {Year} {Month} {Day}\n{League} {Year} {HomeTeam} {v} {AwayTeam}\n{League} {Year} {HomeTeam} {vs} {AwayTeam}'}
                        className="flex-1 px-3 py-2 bg-black border border-red-900/30 rounded-lg text-white placeholder-gray-600 text-sm focus:outline-none focus:border-red-600 focus:ring-1 focus:ring-red-600 font-mono resize-y"
                      />
                      {editMode && leagueId && (
                        <button
                          type="button"
                          onClick={loadSearchTemplatePreview}
                          disabled={isLoadingPreview}
                          className="px-3 py-2 bg-gray-700 hover:bg-gray-600 text-white text-xs font-medium rounded-lg transition-colors disabled:opacity-50"
                        >
                          {isLoadingPreview ? 'Loading...' : 'Preview'}
                        </button>
                      )}
                    </div>

                    {/* Clickable Token Buttons */}
                    <div className="mt-2">
                      <label className="block text-xs text-gray-500 mb-1.5">Available Tokens (click to insert)</label>
                      <div className="flex flex-wrap gap-1">
                        {searchTokens.map((t) => (
                          <button
                            key={t.token}
                            type="button"
                            onClick={() => insertToken(t.token)}
                            className="px-2 py-1 bg-gray-800 hover:bg-gray-700 text-white text-xs rounded transition-colors"
                            title={t.description}
                          >
                            {t.token}
                          </button>
                        ))}
                      </div>
                    </div>

                    {/* Preview Results */}
                    {searchTemplatePreview && (
                      <div className="mt-3 bg-gray-800/50 border border-gray-700 rounded-lg p-3">
                        <div className="text-xs font-medium text-gray-400 mb-2">
                          Preview ({(() => {
                            if (searchTemplatePreview.template === '(default)') return 'Using default query generation';
                            const lines = searchTemplatePreview.template.split('\n').filter(l => l.trim());
                            return lines.length > 1 ? `${lines.length} templates` : `Template: ${lines[0] ?? ''}`;
                          })()})
                        </div>
                        {searchTemplatePreview.samples.length === 0 ? (
                          <p className="text-xs text-gray-500">No events found to preview</p>
                        ) : (
                          <div className="space-y-1.5">
                            {searchTemplatePreview.samples.map((sample, idx) => (
                              <div key={idx} className="text-xs">
                                <div className="text-gray-400">{sample.eventTitle} ({sample.eventDate})</div>
                                {(sample.generatedQueries && sample.generatedQueries.length > 0 ? sample.generatedQueries : [sample.generatedQuery]).map((q, qi) => (
                                  <div key={qi} className="text-green-400 font-mono">&#x2192; {q}</div>
                                ))}
                              </div>
                            ))}
                          </div>
                        )}
                      </div>
                    )}
                  </div>

                  {/* Tags */}
                  <div className="mt-4">
                    <TagSelector
                      selectedTags={selectedTags}
                      onChange={setSelectedTags}
                      label="Tags"
                      helpText="Assign tags to control which indexers are used for this league."
                    />
                  </div>
                </div>

                {/* Footer */}
                <div className="border-t border-red-900/30 p-6 bg-black/30">
                  <div className="flex items-center justify-between">
                    <div className="text-sm text-gray-400">
                      {showSessionTypeSelection ? (
                        selectedSessionTypesCount > 0 ? (
                          <span>
                            <span className="font-semibold text-white">{selectedSessionTypesCount}</span> session type{selectedSessionTypesCount !== 1 ? 's' : ''} selected
                          </span>
                        ) : (
                          <span className="text-yellow-500">No session types selected - no events will be monitored</span>
                        )
                      ) : facetSchema ? (
                        <span className={monitoredFacets?.length === 0 ? 'text-yellow-500' : undefined}>
                          {describeFacetSelection(facetSchema, monitoredFacets)}
                        </span>
                      ) : showTeamSelection ? (
                        teams.length === 0 ? (
                          <span>All events will be monitored (no team data available)</span>
                        ) : selectedCount > 0 ? (
                          <span>
                            <span className="font-semibold text-white">{selectedCount}</span> team{selectedCount !== 1 ? 's' : ''} selected
                          </span>
                        ) : (
                          <span className="text-yellow-500">No teams selected - league will not be monitored</span>
                        )
                      ) : (
                        <span>All events will be monitored</span>
                      )}
                    </div>
                    <div className="flex gap-3">
                      <button
                        onClick={onClose}
                        disabled={isAdding}
                        className={BUTTON_SECONDARY}
                      >
                        Cancel
                      </button>
                      <button
                        onClick={handleAdd}
                        disabled={isAdding || (showTeamSelection && isLoadingTeams) || settingsNotReady}
                        className={BUTTON_PRIMARY}
                      >
                        {isAdding ? (editMode ? 'Updating...' : 'Adding...') : (editMode ? 'Update' : 'Add to Library')}
                      </button>
                    </div>
                  </div>
                </div>
              </Dialog.Panel>
            </Transition.Child>
          </div>
        </div>
      </Dialog>
      </Transition>

      <ConfirmationModal
        isOpen={confirmingCleanup && cleanupOfferStands}
        onClose={() => setConfirmingCleanup(false)}
        onConfirm={() => void handleCleanup()}
        title="Remove the games you do not follow"
        message={cleanupMessage}
        confirmText={cleaningUp ? 'Removing...' : `Remove ${removableCount.toLocaleString()} ${removableCount === 1 ? 'game' : 'games'}`}
        isLoading={cleaningUp}
      />
    </>
  );
}

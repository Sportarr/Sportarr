import { useState, useEffect, useRef } from 'react';
import { PlusIcon, PencilIcon, TrashIcon, CheckCircleIcon, XCircleIcon, ArrowDownTrayIcon, XMarkIcon, ExclamationTriangleIcon } from '@heroicons/react/24/outline';
import { toast } from 'sonner';
import apiClient from '../../api/client';
import { apiGet, apiPut } from '../../utils/api';
import { runSettingsSave } from '../../hooks/useSettings';
import SettingsHeader from '../../components/SettingsHeader';
import { useUnsavedChanges } from '../../hooks/useUnsavedChanges';
import TagSelector from '../../components/TagSelector';

interface DownloadClientsSettingsProps {
  showAdvanced?: boolean;
}

interface DownloadClient {
  id: number;
  name: string;
  type: number; // Backend uses enum: QBittorrent=0, Transmission=1, Deluge=2, RTorrent=3, UTorrent=4, Sabnzbd=5, NzbGet=6
  host: string;
  port: number;
  username?: string;
  password?: string;
  apiKey?: string;
  urlBase?: string; // URL base path (e.g., "/sabnzbd" for SABnzbd, "" for root)
  category: string;
  postImportCategory?: string; // Category to move downloads to after import
  directory?: string; // Override download directory
  useSsl: boolean;
  disableSslCertificateValidation?: boolean;
  enabled: boolean;
  priority: number;
  sequentialDownload?: boolean; // Download pieces in order (useful for debrid services like Decypharr)
  firstAndLastFirst?: boolean; // Prioritize first and last pieces (for quick video preview)
  initialState?: number; // Initial state when torrent is added: 0=Started, 1=ForceStarted, 2=Stopped
  recentPriority?: number; // Queue priority for events aired in the last 14 days - scale depends on client type, see QUEUE_PRIORITY_OPTIONS
  olderPriority?: number; // Queue priority for events older than 14 days - scale depends on client type, see QUEUE_PRIORITY_OPTIONS
  removeCompletedDownloads?: boolean; // Remove successful downloads from client after import (per-client setting)
  removeFailedDownloads?: boolean; // Remove failed downloads from client
  preserveOnReplacement?: boolean; // Keep the original download in the client when RSS replaces it (per-client setting)
  postImportMode?: number; // How imports transfer files: 0=Auto (seeding-aware), 1=Copy, 2=Hardlink, 3=Symlink, 4=Move
  // Blackhole client settings (TorrentBlackhole/UsenetBlackhole only)
  blackholeFolder?: string; // Where grabbed .torrent/.nzb files are written
  watchFolder?: string; // Where the external downloader drops finished downloads
  saveMagnetFiles?: boolean; // Write .magnet files for magnet-only releases
  readOnly?: boolean; // Import by copy/hardlink, never delete watch folder contents
  tags?: number[];
  created?: string;
  lastModified?: string;
}

interface RemotePathMapping {
  id: number;
  host: string;
  remotePath: string;
  localPath: string;
}

// Map frontend template names to backend type enums
const clientTypeMap: Record<string, number> = {
  'qBittorrent': 0,
  'Transmission': 1,
  // Vuze speaks the Transmission RPC API, so it is a Transmission-type client.
  // Without this it fell through to 0 (qBittorrent) and never worked.
  'Vuze': 1,
  'Deluge': 2,
  'rTorrent': 3,
  'uTorrent': 4,
  'SABnzbd': 5,
  'NZBGet': 6,
  'Decypharr': 7,
  'DecypharrUsenet': 8,
  'NZBdav': 9,
  'TorrentBlackhole': 10,
  'UsenetBlackhole': 11,
  'Aria2': 12,
  'SynologyDownloadStation': 13,
  'SynologyDownloadStationUsenet': 14
};

const clientTypeNameMap: Record<number, string> = {
  0: 'qBittorrent',
  1: 'Transmission',
  2: 'Deluge',
  3: 'rTorrent',
  4: 'uTorrent',
  5: 'SABnzbd',
  6: 'NZBGet',
  7: 'Decypharr',
  8: 'DecypharrUsenet',
  9: 'NZBdav',
  10: 'TorrentBlackhole',
  11: 'UsenetBlackhole',
  12: 'Aria2',
  13: 'SynologyDownloadStation',
  14: 'SynologyDownloadStationUsenet'
};

// Blackhole clients have no API connection - they exchange files via folders
const isBlackholeType = (type: number | undefined): boolean => type === 10 || type === 11;

// Determine protocol based on type
const getProtocol = (type: number): 'usenet' | 'torrent' => {
  const protocol = (type === 5 || type === 6 || type === 8 || type === 9 || type === 11 || type === 14) ? 'usenet' : 'torrent';
  return protocol;
};

type ClientTemplate = {
  name: string;
  implementation: string;
  protocol: 'usenet' | 'torrent';
  description: string;
  defaultPort: number;
  fields: string[];
};

// Queue priority scale by client implementation - mirrors each client's real
// API (see DownloadClientService.ApplyQueuePriorityAsync on the backend).
// qBittorrent/Deluge/Transmission/Vuze only expose "move to top of queue vs
// leave it wherever it landed"; rTorrent and the usenet clients have their
// own graded scales.
const QUEUE_PRIORITY_OPTIONS: Record<string, { value: number; label: string }[]> = {
  qBittorrent: [{ value: 0, label: 'Last' }, { value: 1, label: 'First' }],
  Deluge: [{ value: 0, label: 'Last' }, { value: 1, label: 'First' }],
  Transmission: [{ value: 0, label: 'Last' }, { value: 1, label: 'First' }],
  Vuze: [{ value: 0, label: 'Last' }, { value: 1, label: 'First' }],
  rTorrent: [
    { value: 0, label: 'Very Low' },
    { value: 1, label: 'Low' },
    { value: 2, label: 'Normal' },
    { value: 3, label: 'High' }
  ],
  SABnzbd: [
    { value: -100, label: 'Default' },
    { value: -2, label: 'Paused' },
    { value: -1, label: 'Low' },
    { value: 0, label: 'Normal' },
    { value: 1, label: 'High' },
    { value: 2, label: 'Force' }
  ],
  NZBGet: [
    { value: -100, label: 'Very Low' },
    { value: -50, label: 'Low' },
    { value: 0, label: 'Normal' },
    { value: 50, label: 'High' },
    { value: 100, label: 'Very High' },
    { value: 900, label: 'Force' }
  ]
};

const downloadClientTemplates: ClientTemplate[] = [
  {
    name: 'SABnzbd',
    implementation: 'SABnzbd',
    protocol: 'usenet',
    description: 'Open source binary newsreader',
    defaultPort: 8080,
    fields: ['host', 'port', 'useSsl', 'urlBase', 'apiKey', 'username', 'password', 'category', 'directory', 'recentPriority', 'olderPriority', 'removeCompletedDownloads', 'removeFailedDownloads']
  },
  {
    name: 'NZBGet',
    implementation: 'NZBGet',
    protocol: 'usenet',
    description: 'Efficient Usenet downloader',
    defaultPort: 6789,
    fields: ['host', 'port', 'useSsl', 'urlBase', 'username', 'password', 'category', 'recentPriority', 'olderPriority', 'removeCompletedDownloads', 'removeFailedDownloads']
  },
  {
    name: 'qBittorrent',
    implementation: 'qBittorrent',
    protocol: 'torrent',
    description: 'Free and reliable torrent client',
    defaultPort: 8080,
    fields: ['host', 'port', 'useSsl', 'urlBase', 'apiKey', 'username', 'password', 'category', 'directory', 'postImportCategory', 'recentPriority', 'olderPriority', 'initialState', 'sequentialOrder', 'firstAndLast', 'removeCompletedDownloads', 'removeFailedDownloads', 'preserveOnReplacement']
  },
  {
    name: 'Transmission',
    implementation: 'Transmission',
    protocol: 'torrent',
    description: 'Fast and easy torrent client',
    defaultPort: 9091,
    fields: ['host', 'port', 'useSsl', 'urlBase', 'username', 'password', 'category', 'directory', 'postImportCategory', 'recentPriority', 'olderPriority', 'initialState', 'removeCompletedDownloads', 'removeFailedDownloads', 'preserveOnReplacement']
  },
  {
    name: 'Deluge',
    implementation: 'Deluge',
    protocol: 'torrent',
    description: 'Lightweight torrent client',
    defaultPort: 8112,
    fields: ['host', 'port', 'useSsl', 'urlBase', 'password', 'category', 'directory', 'postImportCategory', 'recentPriority', 'olderPriority', 'initialState', 'removeCompletedDownloads', 'removeFailedDownloads', 'preserveOnReplacement']
  },
  {
    name: 'rTorrent',
    implementation: 'rTorrent',
    protocol: 'torrent',
    description: 'Command-line torrent client',
    defaultPort: 8080,
    fields: ['host', 'port', 'useSsl', 'urlBase', 'username', 'password', 'category', 'directory', 'postImportCategory', 'recentPriority', 'olderPriority', 'initialState', 'removeCompletedDownloads', 'removeFailedDownloads', 'preserveOnReplacement']
  },
  {
    name: 'Vuze',
    implementation: 'Vuze',
    protocol: 'torrent',
    description: 'Feature-rich torrent client',
    defaultPort: 9091,
    fields: ['host', 'port', 'useSsl', 'urlBase', 'username', 'password', 'category', 'directory', 'postImportCategory', 'recentPriority', 'olderPriority', 'removeCompletedDownloads', 'removeFailedDownloads', 'preserveOnReplacement']
  },
  {
    name: 'Aria2',
    implementation: 'Aria2',
    protocol: 'torrent',
    description: 'Lightweight, JSON-RPC controlled download utility',
    defaultPort: 6800,
    fields: ['host', 'port', 'useSsl', 'urlBase', 'apiKey', 'category', 'directory', 'initialState', 'removeCompletedDownloads', 'removeFailedDownloads']
  },
  {
    name: 'Synology Download Station',
    implementation: 'SynologyDownloadStation',
    protocol: 'torrent',
    description: 'Torrent downloads via a Synology NAS',
    defaultPort: 5000,
    fields: ['host', 'port', 'useSsl', 'urlBase', 'username', 'password', 'category', 'directory', 'removeCompletedDownloads', 'removeFailedDownloads']
  },
  {
    name: 'Synology Download Station (Usenet)',
    implementation: 'SynologyDownloadStationUsenet',
    protocol: 'usenet',
    description: 'NZB downloads via a Synology NAS',
    defaultPort: 5000,
    fields: ['host', 'port', 'useSsl', 'urlBase', 'username', 'password', 'category', 'directory', 'removeCompletedDownloads', 'removeFailedDownloads']
  },
  {
    name: 'Decypharr',
    implementation: 'Decypharr',
    protocol: 'torrent',
    description: 'Debrid download client (Real-Debrid, Torbox, etc.)',
    defaultPort: 8282,
    fields: ['host', 'port', 'useSsl', 'urlBase', 'sportarrUrl', 'sportarrApiKey', 'category', 'directory', 'sequentialOrder', 'firstAndLast']
  },
  {
    name: 'DecypharrUsenet',
    implementation: 'DecypharrUsenet',
    protocol: 'usenet',
    description: 'Debrid download client for usenet (experimental - requires Decypharr usenet branch)',
    defaultPort: 8282,
    fields: ['host', 'port', 'useSsl', 'urlBase', 'sportarrUrl', 'sportarrApiKey', 'category', 'directory', 'sequentialOrder', 'firstAndLast']
  },
  {
    name: 'NZBdav',
    implementation: 'NZBdav',
    protocol: 'usenet',
    description: 'Usenet streaming via WebDAV (SABnzbd-compatible API)',
    defaultPort: 3000,
    fields: ['host', 'port', 'useSsl', 'urlBase', 'apiKey', 'category', 'directory']
  },
  {
    name: 'Torrent Blackhole',
    implementation: 'TorrentBlackhole',
    protocol: 'torrent',
    description: 'Saves .torrent files to a folder for an external downloader and imports from a watch folder',
    defaultPort: 0,
    fields: ['torrentFolder', 'watchFolder', 'saveMagnetFiles', 'readOnly']
  },
  {
    name: 'Usenet Blackhole',
    implementation: 'UsenetBlackhole',
    protocol: 'usenet',
    description: 'Saves .nzb files to a folder for an external downloader and imports from a watch folder',
    defaultPort: 0,
    fields: ['nzbFolder', 'watchFolder', 'readOnly']
  }
];

export default function DownloadClientsSettings({ showAdvanced = false }: DownloadClientsSettingsProps) {
  const [downloadClients, setDownloadClients] = useState<DownloadClient[]>([]);
  const [showAddModal, setShowAddModal] = useState(false);
  const [editingClient, setEditingClient] = useState<DownloadClient | null>(null);
  const [showDeleteConfirm, setShowDeleteConfirm] = useState<number | null>(null);
  const [selectedTemplate, setSelectedTemplate] = useState<ClientTemplate | null>(null);
  const [isLoading, setIsLoading] = useState(false);
  const [testResult, setTestResult] = useState<{ success: boolean; message: string } | null>(null);

  // Remote Path Mappings state
  const [pathMappings, setPathMappings] = useState<RemotePathMapping[]>([]);
  const [showPathMappingModal, setShowPathMappingModal] = useState(false);
  const [editingPathMapping, setEditingPathMapping] = useState<RemotePathMapping | null>(null);
  const [showDeletePathMappingConfirm, setShowDeletePathMappingConfirm] = useState<number | null>(null);
  const [pathMappingForm, setPathMappingForm] = useState({ host: '', remotePath: '', localPath: '' });

  // Load download clients and settings on mount
  useEffect(() => {
    loadDownloadClients();
    loadSettings();
    loadPathMappings();
  }, []);

  const loadDownloadClients = async () => {
    try {
      setIsLoading(true);
      const response = await apiClient.get('/downloadclient');
      setDownloadClients(response.data);
    } catch (error) {
      console.error('Failed to load download clients:', error);
    } finally {
      setIsLoading(false);
    }
  };

  const loadSettings = async () => {
    try {
      const response = await apiGet('/api/settings');
      if (response.ok) {
        const data = await response.json();

        const loadedSettings = {
          enableCompletedDownloadHandling: data.enableCompletedDownloadHandling ?? true,
          removeCompletedDownloadsGlobal: data.removeCompletedDownloads ?? true,
          checkForFinishedDownloads: data.checkForFinishedDownloadInterval ?? 1,
          redownloadFailedEvents: data.redownloadFailedDownloads ?? true,
          redownloadFailedFromInteractiveSearch: data.redownloadFailedFromInteractiveSearch ?? true,
          stalledDownloadTimeoutMinutes: data.stalledDownloadTimeoutMinutes ?? 60,
          removeFailedDownloadsGlobal: data.removeFailedDownloads ?? true,
          maxDownloadQueueSize: data.maxDownloadQueueSize ?? -1,
          searchSleepDuration: data.searchSleepDuration ?? 900,
          backlogSearchEnabled: data.backlogSearchEnabled ?? true,
          backlogSearchIntervalMinutes: data.backlogSearchIntervalMinutes ?? 360,
          backlogSearchMaxConcurrent: data.backlogSearchMaxConcurrent ?? 3,
          backlogSearchMaxAgeDays: data.backlogSearchMaxAgeDays ?? 365,
          autoSearchRetryBackoffMinutes: data.autoSearchRetryBackoffMinutes ?? '30,60,120,240,480',
          downloadMonitorPollSeconds: data.downloadMonitorPollSeconds ?? 30,
          diskScanIntervalMinutes: data.diskScanIntervalMinutes ?? 720
        };

        setEnableCompletedDownloadHandling(loadedSettings.enableCompletedDownloadHandling);
        setRemoveCompletedDownloadsGlobal(loadedSettings.removeCompletedDownloadsGlobal);
        setCheckForFinishedDownloads(loadedSettings.checkForFinishedDownloads);
        setRedownloadFailedEvents(loadedSettings.redownloadFailedEvents);
        setRedownloadFailedFromInteractiveSearch(loadedSettings.redownloadFailedFromInteractiveSearch);
        setStalledDownloadTimeoutMinutes(loadedSettings.stalledDownloadTimeoutMinutes);
        setRemoveFailedDownloadsGlobal(loadedSettings.removeFailedDownloadsGlobal);
        setMaxDownloadQueueSize(loadedSettings.maxDownloadQueueSize);
        setSearchSleepDuration(loadedSettings.searchSleepDuration);
        setBacklogSearchEnabled(loadedSettings.backlogSearchEnabled);
        setBacklogSearchIntervalMinutes(loadedSettings.backlogSearchIntervalMinutes);
        setBacklogSearchMaxConcurrent(loadedSettings.backlogSearchMaxConcurrent);
        setBacklogSearchMaxAgeDays(loadedSettings.backlogSearchMaxAgeDays);
        setAutoSearchRetryBackoffMinutes(loadedSettings.autoSearchRetryBackoffMinutes);
        setDownloadMonitorPollSeconds(loadedSettings.downloadMonitorPollSeconds);
        setDiskScanIntervalMinutes(loadedSettings.diskScanIntervalMinutes);

        initialSettings.current = loadedSettings;
        setHasUnsavedChanges(false);
      }
    } catch (error) {
      console.error('Failed to load settings:', error);
    }
  };

  const handleSaveSettings = async () => {
    setSaving(true);
    try {
      // Read and write inside the shared chain, so a save from another
      // settings page cannot slip between this read and this write and be
      // put back as it was.
      await runSettingsSave(async () => {
      const response = await apiGet('/api/settings');
      if (!response.ok) throw new Error('Failed to fetch current settings');

      const currentSettings = await response.json();

      // Update with new values
      const updatedSettings = {
        ...currentSettings,
        enableCompletedDownloadHandling,
        removeCompletedDownloads: removeCompletedDownloadsGlobal,
        checkForFinishedDownloadInterval: checkForFinishedDownloads,
        redownloadFailedDownloads: redownloadFailedEvents,
        redownloadFailedFromInteractiveSearch,
        stalledDownloadTimeoutMinutes,
        removeFailedDownloads: removeFailedDownloadsGlobal,
        maxDownloadQueueSize,
        searchSleepDuration,
        backlogSearchEnabled,
        backlogSearchIntervalMinutes: Math.max(15, backlogSearchIntervalMinutes),
        backlogSearchMaxConcurrent: Math.max(1, backlogSearchMaxConcurrent),
        backlogSearchMaxAgeDays: Math.max(0, backlogSearchMaxAgeDays),
        autoSearchRetryBackoffMinutes,
        downloadMonitorPollSeconds: Math.max(5, downloadMonitorPollSeconds),
        diskScanIntervalMinutes: Math.max(5, diskScanIntervalMinutes),
      };

      return apiPut('/api/settings', updatedSettings);
      });

      // Update initial settings and reset unsaved changes flag
      initialSettings.current = {
        enableCompletedDownloadHandling,
        removeCompletedDownloadsGlobal,
        checkForFinishedDownloads,
        removeFailedDownloadsGlobal,
        redownloadFailedEvents,
        redownloadFailedFromInteractiveSearch,
        stalledDownloadTimeoutMinutes,
        maxDownloadQueueSize,
        searchSleepDuration,
        backlogSearchEnabled,
        backlogSearchIntervalMinutes,
        backlogSearchMaxConcurrent,
        backlogSearchMaxAgeDays,
        autoSearchRetryBackoffMinutes,
        downloadMonitorPollSeconds,
        diskScanIntervalMinutes
      };
      setHasUnsavedChanges(false);
    } catch (error) {
      console.error('Failed to save settings:', error);
      toast.error('Save Failed', {
        description: 'Failed to save settings. Please try again.',
      });
    } finally {
      setSaving(false);
    }
  };

  // Completed Download Handling
  const [enableCompletedDownloadHandling, setEnableCompletedDownloadHandling] = useState(true);
  const [removeCompletedDownloadsGlobal, setRemoveCompletedDownloadsGlobal] = useState(true);
  const [checkForFinishedDownloads, setCheckForFinishedDownloads] = useState(1);

  // Failed Download Handling
  const [removeFailedDownloadsGlobal, setRemoveFailedDownloadsGlobal] = useState(true);
  const [redownloadFailedEvents, setRedownloadFailedEvents] = useState(true);
  const [redownloadFailedFromInteractiveSearch, setRedownloadFailedFromInteractiveSearch] = useState(true);
  const [stalledDownloadTimeoutMinutes, setStalledDownloadTimeoutMinutes] = useState(60);

  // Search Queue Management (pause searches at a queue threshold)
  const [maxDownloadQueueSize, setMaxDownloadQueueSize] = useState(-1); // -1 = no limit
  const [searchSleepDuration, setSearchSleepDuration] = useState(900); // seconds

  // Backlog search pass tuning
  const [backlogSearchEnabled, setBacklogSearchEnabled] = useState(true);
  const [backlogSearchIntervalMinutes, setBacklogSearchIntervalMinutes] = useState(360);
  const [backlogSearchMaxConcurrent, setBacklogSearchMaxConcurrent] = useState(3);
  const [backlogSearchMaxAgeDays, setBacklogSearchMaxAgeDays] = useState(365);
  const [autoSearchRetryBackoffMinutes, setAutoSearchRetryBackoffMinutes] = useState("30,60,120,240,480");

  // Background service cadence knobs
  const [downloadMonitorPollSeconds, setDownloadMonitorPollSeconds] = useState(30);
  const [diskScanIntervalMinutes, setDiskScanIntervalMinutes] = useState(720);

  // Save state
  const [saving, setSaving] = useState(false);
  const [hasUnsavedChanges, setHasUnsavedChanges] = useState(false);
  const initialSettings = useRef<{
    enableCompletedDownloadHandling: boolean;
    removeCompletedDownloadsGlobal: boolean;
    checkForFinishedDownloads: number;
    removeFailedDownloadsGlobal: boolean;
    redownloadFailedEvents: boolean;
    redownloadFailedFromInteractiveSearch: boolean;
    stalledDownloadTimeoutMinutes: number;
    maxDownloadQueueSize: number;
    searchSleepDuration: number;
    backlogSearchEnabled: boolean;
    backlogSearchIntervalMinutes: number;
    backlogSearchMaxConcurrent: number;
    backlogSearchMaxAgeDays: number;
    autoSearchRetryBackoffMinutes: string;
    downloadMonitorPollSeconds: number;
    diskScanIntervalMinutes: number;
  } | null>(null);
  const { blockNavigation } = useUnsavedChanges(hasUnsavedChanges);

  // Detect changes
  useEffect(() => {
    if (!initialSettings.current) return;
    const currentSettings = {
      enableCompletedDownloadHandling,
      removeCompletedDownloadsGlobal,
      checkForFinishedDownloads,
      removeFailedDownloadsGlobal,
      redownloadFailedEvents,
      redownloadFailedFromInteractiveSearch,
      maxDownloadQueueSize,
      searchSleepDuration,
      backlogSearchEnabled,
      backlogSearchIntervalMinutes,
      backlogSearchMaxConcurrent,
      backlogSearchMaxAgeDays,
      autoSearchRetryBackoffMinutes,
      downloadMonitorPollSeconds,
      diskScanIntervalMinutes
    };
    const hasChanges = JSON.stringify(currentSettings) !== JSON.stringify(initialSettings.current);
    setHasUnsavedChanges(hasChanges);
  }, [enableCompletedDownloadHandling, removeCompletedDownloadsGlobal, checkForFinishedDownloads,
      removeFailedDownloadsGlobal, redownloadFailedEvents, redownloadFailedFromInteractiveSearch,
      maxDownloadQueueSize, searchSleepDuration,
      backlogSearchEnabled, backlogSearchIntervalMinutes, backlogSearchMaxConcurrent,
      backlogSearchMaxAgeDays, autoSearchRetryBackoffMinutes,
      downloadMonitorPollSeconds, diskScanIntervalMinutes]);

  // Note: In-app navigation blocking would require React Router's unstable_useBlocker
  // For now, we only block browser refresh/close via the useUnsavedChanges hook

  // Form state
  const [formData, setFormData] = useState<Partial<DownloadClient>>({
    enabled: true,
    priority: 1,
    useSsl: false,
    disableSslCertificateValidation: false,
    category: 'sportarr',
    type: 0,
    name: '',
    host: 'localhost',
    port: 8080,
    tags: []
  });

  const handleSelectTemplate = (template: ClientTemplate) => {
    setSelectedTemplate(template);
    setTestResult(null);
    const type = clientTypeMap[template.implementation] ?? 0;
    setFormData({
      name: template.name,
      type,
      enabled: true,
      priority: 1,
      // Blackhole clients have no connection; host/port are placeholders that
      // satisfy the save validation and the backend's required host field.
      host: 'localhost',
      port: template.defaultPort,
      useSsl: false,
      disableSslCertificateValidation: false,
      username: '',
      password: '',
      apiKey: '',
      category: 'sportarr',
      removeCompletedDownloads: true,
      removeFailedDownloads: true,
      postImportMode: 0,
      blackholeFolder: '',
      watchFolder: '',
      saveMagnetFiles: false,
      readOnly: isBlackholeType(type), // Read Only defaults on so seeds are never moved
      tags: []
    });
  };

  const handleFormChange = (field: keyof DownloadClient, value: any) => {
    // Auto-strip protocol from host field (users commonly paste full URLs like http://192.168.1.5)
    // If they paste https://, also enable UseSsl so the secure intent is preserved
    if (field === 'host' && typeof value === 'string') {
      const hadHttps = /^https:\/\//i.test(value);
      const hadHttp = /^http:\/\//i.test(value);
      value = value.replace(/^https?:\/\//i, '').replace(/\/+$/, '').replace(/:[\d]+$/, '');
      if (hadHttps) {
        setFormData(prev => ({ ...prev, host: value, useSsl: true }));
        return;
      }
      if (hadHttp) {
        setFormData(prev => ({ ...prev, host: value, useSsl: false }));
        return;
      }
    }
    setFormData(prev => ({ ...prev, [field]: value }));
  };

  const handleSaveClient = async () => {
    if (!formData.name) {
      return;
    }
    if (isBlackholeType(formData.type)) {
      if (!formData.blackholeFolder || !formData.watchFolder) {
        setTestResult({ success: false, message: 'Both folders are required for a blackhole client' });
        return;
      }
    } else if (!formData.host) {
      return;
    }

    try {
      setIsLoading(true);
      if (editingClient) {
        // Update existing
        await apiClient.put(`/downloadclient/${editingClient.id}`, formData);
      } else {
        // Add new
        await apiClient.post('/downloadclient', formData);
      }

      // Reload clients from database
      await loadDownloadClients();

      // Reset
      setShowAddModal(false);
      setEditingClient(null);
      setSelectedTemplate(null);
      setTestResult(null);
      setFormData({
        enabled: true,
        priority: 1,
        useSsl: false,
        category: 'sportarr',
        type: 0,
        name: '',
        host: 'localhost',
        port: 8080,
        tags: []
      });
    } catch (error) {
      toast.error('Save Failed', {
        description: 'Failed to save download client. Please try again.',
      });
    } finally {
      setIsLoading(false);
    }
  };

  const handleEditClient = (client: DownloadClient) => {
    setEditingClient(client);
    setFormData(client);
    setTestResult(null);
    const clientName = clientTypeNameMap[client.type];
    const template = downloadClientTemplates.find(t => t.implementation === clientName);
    setSelectedTemplate(template || null);
    setShowAddModal(true);
  };

  const handleDeleteClient = async (id: number) => {
    try {
      setIsLoading(true);
      await apiClient.delete(`/downloadclient/${id}`);
      await loadDownloadClients();
      setShowDeleteConfirm(null);
    } catch (error) {
      console.error('Failed to delete download client:', error);
      toast.error('Delete Failed', {
        description: 'Failed to delete download client. Please try again.',
      });
    } finally {
      setIsLoading(false);
    }
  };

  // Track which client is being tested (for loading indicator in list)
  const [testingClientId, setTestingClientId] = useState<number | null>(null);

  const handleTestClient = async (client: DownloadClient | Partial<DownloadClient>, showToast = false) => {
    try {
      setIsLoading(true);
      if ('id' in client && client.id) {
        setTestingClientId(client.id);
      }
      setTestResult(null);
      const response = await apiClient.post('/downloadclient/test', client);
      const result = { success: response.data.success, message: response.data.message || 'Connection successful!' };
      setTestResult(result);

      // Show toast if testing from the list (not in modal)
      if (showToast) {
        if (result.success) {
          toast.success('Connection Test Passed', {
            description: result.message,
          });
        } else {
          toast.error('Connection Test Failed', {
            description: result.message,
          });
        }
      }
    } catch (error: any) {
      const result = { success: false, message: error.response?.data?.message || 'Connection test failed!' };
      setTestResult(result);

      // Show toast if testing from the list (not in modal)
      if (showToast) {
        toast.error('Connection Test Failed', {
          description: result.message,
        });
      }
    } finally {
      setIsLoading(false);
      setTestingClientId(null);
    }
  };

  const handleCancelEdit = () => {
    setShowAddModal(false);
    setEditingClient(null);
    setSelectedTemplate(null);
    setTestResult(null);
    setFormData({
      enabled: true,
      priority: 1,
      useSsl: false,
      category: 'sportarr',
      type: 0,
      name: '',
      host: 'localhost',
      port: 8080,
      tags: []
    });
  };

  // Remote Path Mapping Functions
  const loadPathMappings = async () => {
    try {
      const response = await apiClient.get('/remotepathmapping');
      setPathMappings(response.data);
    } catch (error) {
      console.error('Failed to load path mappings:', error);
    }
  };

  const handleAddPathMapping = () => {
    setEditingPathMapping(null);
    setPathMappingForm({ host: '', remotePath: '', localPath: '' });
    setShowPathMappingModal(true);
  };

  const handleEditPathMapping = (mapping: RemotePathMapping) => {
    setEditingPathMapping(mapping);
    setPathMappingForm({
      host: mapping.host,
      remotePath: mapping.remotePath,
      localPath: mapping.localPath
    });
    setShowPathMappingModal(true);
  };

  const handleSavePathMapping = async () => {
    try {
      setIsLoading(true);
      if (editingPathMapping) {
        // Update existing
        await apiClient.put(`/remotepathmapping/${editingPathMapping.id}`, pathMappingForm);
      } else {
        // Create new
        await apiClient.post('/remotepathmapping', pathMappingForm);
      }
      await loadPathMappings();
      setShowPathMappingModal(false);
      setPathMappingForm({ host: '', remotePath: '', localPath: '' });
    } catch (error) {
      console.error('Failed to save path mapping:', error);
      toast.error('Save Failed', {
        description: 'Failed to save path mapping. Please try again.',
      });
    } finally {
      setIsLoading(false);
    }
  };

  const handleDeletePathMapping = async (id: number) => {
    try {
      await apiClient.delete(`/remotepathmapping/${id}`);
      await loadPathMappings();
      setShowDeletePathMappingConfirm(null);
    } catch (error) {
      console.error('Failed to delete path mapping:', error);
      toast.error('Delete Failed', {
        description: 'Failed to delete path mapping. Please try again.',
      });
    }
  };

  return (
    <div>
      <SettingsHeader
        title="Download Clients"
        subtitle="Configure download clients for Usenet and torrent downloads"
        onSave={handleSaveSettings}
        isSaving={saving}
        hasUnsavedChanges={hasUnsavedChanges}
        saveButtonText="Save Changes"
      />

      <div className="max-w-6xl mx-auto px-6">

      {/* Info Box */}
      <div className="mb-8 bg-blue-950/30 border border-blue-900/50 rounded-lg p-6">
        <div className="flex items-start">
          <ArrowDownTrayIcon className="w-6 h-6 text-blue-400 mr-3 flex-shrink-0 mt-0.5" />
          <div>
            <h3 className="text-lg font-semibold text-white mb-2">About Download Clients</h3>
            <ul className="space-y-2 text-sm text-gray-300">
              <li className="flex items-start">
                <span className="text-red-400 mr-2">•</span>
                <span>
                  <strong>Usenet Clients:</strong> SABnzbd, NZBGet
                </span>
              </li>
              <li className="flex items-start">
                <span className="text-red-400 mr-2">•</span>
                <span>
                  <strong>Torrent Clients:</strong> qBittorrent, Transmission, Deluge, rTorrent
                </span>
              </li>
              <li className="flex items-start">
                <span className="text-red-400 mr-2">•</span>
                <span>
                  <strong>Debrid/Proxy:</strong> Decypharr (supports both torrents and usenet)
                </span>
              </li>
              <li className="flex items-start">
                <span className="text-red-400 mr-2">•</span>
                <span>
                  <strong>Priority:</strong> Lower priority clients are used as fallback
                </span>
              </li>
              <li className="flex items-start">
                <span className="text-red-400 mr-2">•</span>
                <span>
                  Use <strong>categories</strong> to organize downloads and allow proper hardlinking
                </span>
              </li>
            </ul>
          </div>
        </div>
      </div>

      {/* Download Clients List */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <div className="flex items-center justify-between mb-6">
          <h3 className="text-xl font-semibold text-white">Your Download Clients</h3>
          <button
            onClick={() => setShowAddModal(true)}
            className="flex items-center px-4 py-2 bg-red-600 hover:bg-red-700 text-white rounded-lg transition-colors"
          >
            <PlusIcon className="w-4 h-4 mr-2" />
            Add Download Client
          </button>
        </div>

        <div className="space-y-3">
          {downloadClients.map((client) => (
            <div
              key={client.id}
              className="group bg-black/30 border border-gray-800 hover:border-red-900/50 rounded-lg p-4 transition-all"
            >
              <div className="flex flex-wrap items-start justify-between gap-y-2">
                <div className="flex items-start space-x-4 flex-1">
                  {/* Status Icon */}
                  <div className="mt-1">
                    {client.enabled ? (
                      <CheckCircleIcon className="w-6 h-6 text-green-500" />
                    ) : (
                      <XCircleIcon className="w-6 h-6 text-gray-500" />
                    )}
                  </div>

                  {/* Client Info */}
                  <div className="flex-1">
                    <div className="flex items-center space-x-3 mb-2">
                      <h4 className="text-lg font-semibold text-white">{client.name}</h4>
                      <span
                        className={`px-2 py-0.5 text-xs rounded ${
                          getProtocol(client.type) === 'usenet'
                            ? 'bg-blue-900/30 text-blue-400'
                            : 'bg-green-900/30 text-green-400'
                        }`}
                      >
                        {getProtocol(client.type).toUpperCase()}
                      </span>
                      <span className="px-2 py-0.5 bg-gray-800 text-gray-400 text-xs rounded">
                        Priority: {client.priority}
                      </span>
                    </div>

                    <div className="space-y-1 text-sm text-gray-400">
                      <p>
                        <span className="text-gray-500">Implementation:</span>{' '}
                        <span className="text-white">{clientTypeNameMap[client.type]}</span>
                      </p>
                      <p>
                        <span className="text-gray-500">{isBlackholeType(client.type) ? 'Folder:' : 'Host:'}</span>{' '}
                        <span className="text-white">
                          {isBlackholeType(client.type)
                            ? (client.blackholeFolder || 'not set')
                            : `${client.host}:${client.port}`}
                        </span>
                      </p>
                      {client.category && (
                        <p>
                          <span className="text-gray-500">Category:</span>{' '}
                          <span className="text-white">{client.category}</span>
                        </p>
                      )}
                    </div>
                  </div>
                </div>

                {/* Actions */}
                <div className="flex items-center space-x-2 ml-auto">
                  <button
                    onClick={() => handleTestClient(client, true)}
                    disabled={testingClientId === client.id}
                    className="p-2 text-gray-400 hover:text-white hover:bg-gray-800 rounded transition-colors disabled:opacity-50 disabled:cursor-not-allowed"
                    title="Test Connection"
                  >
                    {testingClientId === client.id ? (
                      <svg className="w-5 h-5 animate-spin" xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24">
                        <circle className="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" strokeWidth="4"></circle>
                        <path className="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4zm2 5.291A7.962 7.962 0 014 12H0c0 3.042 1.135 5.824 3 7.938l3-2.647z"></path>
                      </svg>
                    ) : (
                      <CheckCircleIcon className="w-5 h-5" />
                    )}
                  </button>
                  <button
                    onClick={() => handleEditClient(client)}
                    className="p-2 text-gray-400 hover:text-white hover:bg-gray-800 rounded transition-colors"
                    title="Edit"
                  >
                    <PencilIcon className="w-5 h-5" />
                  </button>
                  <button
                    onClick={() => setShowDeleteConfirm(client.id)}
                    className="p-2 text-gray-400 hover:text-red-400 hover:bg-red-950/30 rounded transition-colors"
                    title="Delete"
                  >
                    <TrashIcon className="w-5 h-5" />
                  </button>
                </div>
              </div>
            </div>
          ))}
        </div>

        {downloadClients.length === 0 && (
          <div className="text-center py-12">
            <ArrowDownTrayIcon className="w-16 h-16 text-gray-700 mx-auto mb-4" />
            <p className="text-gray-500 mb-2">No download clients configured</p>
            <p className="text-sm text-gray-400 mb-4">
              Add at least one download client to download combat sports events
            </p>
          </div>
        )}
      </div>

      {/* Auto Import */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <h3 className="text-xl font-semibold text-white mb-4">Auto Import</h3>

        <div className="space-y-4">
          <label className="flex items-start space-x-3 cursor-pointer">
            <input
              type="checkbox"
              checked={enableCompletedDownloadHandling}
              onChange={(e) => setEnableCompletedDownloadHandling(e.target.checked)}
              className="mt-1 w-5 h-5 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
            />
            <div>
              <span className="text-white font-medium">Enable Auto Import</span>
              <p className="text-sm text-gray-400 mt-1">
                Automatically detect and import completed downloads from download clients.
                When disabled, downloads must be manually imported.
              </p>
            </div>
          </label>

          {enableCompletedDownloadHandling && (
            <>
              <div className="p-3 bg-blue-900/20 border border-blue-700/30 rounded-lg">
                <p className="text-sm text-blue-300">
                  <strong>Remove from client after import</strong> is configured per download client.
                  Edit each download client to enable or disable removal after import.
                </p>
              </div>

              <div>
                <label className="block text-white font-medium mb-2">
                  Check For Finished Downloads Interval
                </label>
                <div className="flex items-center space-x-2">
                  <input
                    type="number"
                    value={checkForFinishedDownloads}
                    onChange={(e) => setCheckForFinishedDownloads(Number(e.target.value))}
                    className="w-32 px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                    min="1"
                  />
                  <span className="text-gray-400">minute(s)</span>
                </div>
                <p className="text-sm text-gray-400 mt-1">
                  How often Sportarr will check download clients for completed downloads
                </p>
              </div>
            </>
          )}
        </div>
      </div>

      {/* Failed Download Handling */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <h3 className="text-xl font-semibold text-white mb-4">Failed Download Handling</h3>

        <div className="space-y-4">
          <label className="flex items-start space-x-3 cursor-pointer">
            <input
              type="checkbox"
              checked={redownloadFailedEvents}
              onChange={(e) => setRedownloadFailedEvents(e.target.checked)}
              className="mt-1 w-5 h-5 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
            />
            <div>
              <span className="text-white font-medium">Redownload</span>
              <p className="text-sm text-gray-400 mt-1">
                Automatically search for and attempt to download a different release
              </p>
            </div>
          </label>

          <label className="flex items-start space-x-3 cursor-pointer">
            <input
              type="checkbox"
              checked={redownloadFailedFromInteractiveSearch}
              onChange={(e) => setRedownloadFailedFromInteractiveSearch(e.target.checked)}
              className="mt-1 w-5 h-5 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
            />
            <div>
              <span className="text-white font-medium">Redownload Failed from Interactive Search</span>
              <p className="text-sm text-gray-400 mt-1">
                Automatically search for a replacement when a manually selected release fails
              </p>
            </div>
          </label>

          <div>
            <label className="block text-white font-medium mb-2">Stalled Download Timeout (Minutes)</label>
            <input
              type="number"
              min={0}
              max={1440}
              value={stalledDownloadTimeoutMinutes}
              onChange={(e) => setStalledDownloadTimeoutMinutes(parseInt(e.target.value) || 0)}
              className="w-full max-w-xs px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
            />
            <p className="text-sm text-gray-400 mt-1">
              Torrents with no download progress for this long are failed, blocklisted, and re-searched. 0 disables.
            </p>
          </div>

          <div className="p-3 bg-blue-900/20 border border-blue-700/30 rounded-lg">
            <p className="text-sm text-blue-300">
              <strong>Remove Failed Downloads</strong> is configured per download client.
              Edit each download client to enable or disable removal of failed downloads.
            </p>
          </div>
        </div>
      </div>

      {/* Search Queue Management */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <h3 className="text-xl font-semibold text-white mb-4">Search Queue Management</h3>
        <p className="text-sm text-gray-400 mb-4">
          Control automatic searching behavior when your download queue is busy. Prevents overwhelming indexers and download clients.
        </p>

        <div className="space-y-4">
          <div>
            <label className="block text-white font-medium mb-2">
              Maximum Download Queue Size
            </label>
            <div className="flex items-center space-x-2">
              <input
                type="number"
                value={maxDownloadQueueSize}
                onChange={(e) => setMaxDownloadQueueSize(Number(e.target.value))}
                className="w-32 px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                min="-1"
              />
              <span className="text-gray-400">items</span>
            </div>
            <p className="text-xs text-gray-500 mt-1">
              Pause automatic searches when download queue exceeds this size. Set to -1 to disable (no limit).
            </p>
          </div>

          <div className="border-t border-gray-800 pt-4 mt-4">
            <h4 className="text-white font-medium mb-1">Backlog Search</h4>
            <p className="text-xs text-gray-500 mb-4">
              Periodic pass that searches for missing/monitored events outside the normal RSS
              and interactive search paths.
            </p>

            <label className="flex items-start space-x-3 cursor-pointer mb-4">
              <input
                type="checkbox"
                checked={backlogSearchEnabled}
                onChange={(e) => setBacklogSearchEnabled(e.target.checked)}
                className="mt-1 w-5 h-5 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
              />
              <div>
                <span className="text-white font-medium">Enable Backlog Search</span>
                <p className="text-sm text-gray-400 mt-1">
                  Periodically search for missing monitored events in the background.
                </p>
              </div>
            </label>

            {backlogSearchEnabled && (
              <div className="space-y-4">
                <div>
                  <label className="block text-white font-medium mb-2">Backlog Search Interval</label>
                  <div className="flex items-center space-x-2">
                    <input
                      type="number"
                      value={backlogSearchIntervalMinutes}
                      onChange={(e) => setBacklogSearchIntervalMinutes(Number(e.target.value))}
                      className="w-32 px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                      min="15"
                    />
                    <span className="text-gray-400">minutes</span>
                  </div>
                  <p className="text-xs text-gray-500 mt-1">
                    Time between backlog search passes. Minimum 15 minutes.
                  </p>
                </div>

                <div>
                  <label className="block text-white font-medium mb-2">Backlog Search Max Concurrent</label>
                  <input
                    type="number"
                    value={backlogSearchMaxConcurrent}
                    onChange={(e) => setBacklogSearchMaxConcurrent(Number(e.target.value))}
                    className="w-32 px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                    min="1"
                  />
                  <p className="text-xs text-gray-500 mt-1">
                    Maximum events searched concurrently during a backlog pass, so indexers aren't hammered.
                  </p>
                </div>

                <div>
                  <label className="block text-white font-medium mb-2">Backlog Search Max Age</label>
                  <div className="flex items-center space-x-2">
                    <input
                      type="number"
                      value={backlogSearchMaxAgeDays}
                      onChange={(e) => setBacklogSearchMaxAgeDays(Number(e.target.value))}
                      className="w-32 px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                      min="0"
                    />
                    <span className="text-gray-400">days</span>
                  </div>
                  <p className="text-xs text-gray-500 mt-1">
                    Skip events older than this on a backlog pass. Set to 0 for no cap.
                  </p>
                </div>
              </div>
            )}

            <div className="mt-4">
              <label className="block text-white font-medium mb-2">Automatic Search Retry Backoff</label>
              <input
                type="text"
                value={autoSearchRetryBackoffMinutes}
                onChange={(e) => setAutoSearchRetryBackoffMinutes(e.target.value)}
                placeholder="30,60,120,240,480"
                className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
              />
              <p className="text-xs text-gray-500 mt-1">
                Comma-separated minutes to wait before retrying a recently-failed download, one value
                per retry attempt (the last value repeats for further retries). Applies to automatic
                and backlog search.
              </p>
            </div>
          </div>

          <div className="border-t border-gray-800 pt-4 mt-4">
            <h4 className="text-white font-medium mb-1">Background Service Intervals</h4>
            <p className="text-xs text-gray-500 mb-4">
              How often unrelated background services poll or scan. Both take effect within a couple
              minutes of saving, no restart needed.
            </p>

            <div className="space-y-4">
              <div>
                <label className="block text-white font-medium mb-2">Download Monitor Poll Interval</label>
                <div className="flex items-center space-x-2">
                  <input
                    type="number"
                    value={downloadMonitorPollSeconds}
                    onChange={(e) => setDownloadMonitorPollSeconds(Number(e.target.value))}
                    className="w-32 px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                    min="5"
                  />
                  <span className="text-gray-400">seconds</span>
                </div>
                <p className="text-xs text-gray-500 mt-1">
                  How often to poll every configured download client for progress and completed downloads.
                  Widen this if a debrid service or download client has tight API rate limits.
                </p>
              </div>

              <div>
                <label className="block text-white font-medium mb-2">Disk Scan Interval</label>
                <div className="flex items-center space-x-2">
                  <input
                    type="number"
                    value={diskScanIntervalMinutes}
                    onChange={(e) => setDiskScanIntervalMinutes(Number(e.target.value))}
                    className="w-32 px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                    min="5"
                  />
                  <span className="text-gray-400">minutes</span>
                </div>
                <p className="text-xs text-gray-500 mt-1">
                  How often to walk every root folder to verify files still exist and discover new ones
                  dropped in outside the import flow. Widen this for slow network storage (NFS/SMB) with
                  many root folders. A manual scan can still be triggered on demand regardless.
                </p>
              </div>
            </div>
          </div>

        </div>
      </div>

      {/* Remote Path Mappings */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <div className="flex items-center justify-between mb-4">
          <div>
            <h3 className="text-xl font-semibold text-white">Remote Path Mappings</h3>
            <p className="text-sm text-gray-400 mt-1">
              Map download client paths to Sportarr paths (required for Docker/remote clients)
            </p>
          </div>
            <button
              onClick={handleAddPathMapping}
              className="flex items-center px-4 py-2 bg-red-600 hover:bg-red-700 text-white rounded-lg transition-colors text-sm"
            >
              <PlusIcon className="w-4 h-4 mr-2" />
              Add Mapping
            </button>
          </div>

          {pathMappings.length > 0 ? (
            <div className="space-y-3">
              {pathMappings.map((mapping) => (
                <div
                  key={mapping.id}
                  className="bg-gray-900/50 border border-gray-800 rounded-lg p-4 hover:border-gray-700 transition-colors"
                >
                  <div className="flex flex-wrap items-start justify-between gap-y-2">
                    <div className="flex-1 space-y-2">
                      <div className="grid grid-cols-3 gap-4 text-sm">
                        <div>
                          <span className="text-gray-500">Host:</span>
                          <p className="text-white mt-1">{mapping.host}</p>
                        </div>
                        <div>
                          <span className="text-gray-500">Remote Path:</span>
                          <p className="text-white mt-1 font-mono text-xs break-all">
                            {mapping.remotePath}
                          </p>
                        </div>
                        <div>
                          <span className="text-gray-500">Local Path:</span>
                          <p className="text-white mt-1 font-mono text-xs break-all">
                            {mapping.localPath}
                          </p>
                        </div>
                      </div>
                    </div>

                    {/* Actions */}
                    <div className="flex items-center space-x-2 ml-auto">
                      <button
                        onClick={() => handleEditPathMapping(mapping)}
                        className="p-2 text-gray-400 hover:text-white hover:bg-gray-800 rounded transition-colors"
                        title="Edit"
                      >
                        <PencilIcon className="w-5 h-5" />
                      </button>
                      <button
                        onClick={() => setShowDeletePathMappingConfirm(mapping.id)}
                        className="p-2 text-gray-400 hover:text-red-400 hover:bg-red-950/30 rounded transition-colors"
                        title="Delete"
                      >
                        <TrashIcon className="w-5 h-5" />
                      </button>
                    </div>
                  </div>
                </div>
              ))}
            </div>
          ) : (
            <div className="text-center py-8 text-gray-500">
              <p>No remote path mappings configured</p>
              <p className="text-sm mt-2">Only needed if download client is on a different system or in Docker</p>
            </div>
          )}
      </div>

      {/* Add/Edit Download Client Modal */}
      {showAddModal && (
        <div className="fixed inset-0 bg-black/80 backdrop-blur-sm z-50 flex items-center justify-center p-4 overflow-y-auto">
          <div className="bg-gradient-to-br from-gray-900 to-black border border-red-900/50 rounded-lg p-6 max-w-4xl w-full my-8">
            <div className="flex items-center justify-between mb-6">
              <h3 className="text-2xl font-bold text-white">
                {editingClient ? `Edit ${editingClient.name}` : 'Add Download Client'}
              </h3>
              <button
                onClick={handleCancelEdit}
                className="p-2 text-gray-400 hover:text-white hover:bg-gray-800 rounded transition-colors"
              >
                <XMarkIcon className="w-6 h-6" />
              </button>
            </div>

            {!selectedTemplate && !editingClient ? (
              <>
                <p className="text-gray-400 mb-6">Select a download client type to configure</p>
                <div className="grid grid-cols-1 md:grid-cols-2 gap-3 max-h-96 overflow-y-auto">
                  {downloadClientTemplates.map((template) => (
                    <button
                      key={template.implementation}
                      onClick={() => handleSelectTemplate(template)}
                      className="flex items-start p-4 bg-black/30 border border-gray-800 hover:border-red-600 rounded-lg transition-all text-left group"
                    >
                      <div className="flex-1">
                        <div className="flex items-center space-x-2 mb-1">
                          <h4 className="text-white font-semibold">{template.name}</h4>
                          <span
                            className={`px-2 py-0.5 text-xs rounded ${
                              template.protocol === 'usenet'
                                ? 'bg-blue-900/30 text-blue-400'
                                : 'bg-green-900/30 text-green-400'
                            }`}
                          >
                            {template.protocol.toUpperCase()}
                          </span>
                        </div>
                        <p className="text-sm text-gray-400">{template.description}</p>
                      </div>
                      <PlusIcon className="w-5 h-5 text-gray-400 group-hover:text-red-400 transition-colors" />
                    </button>
                  ))}
                </div>
              </>
            ) : (
              <>
                <div className="max-h-[60vh] overflow-y-auto pr-2 space-y-6">
                  {/* Basic Settings */}
                  <div>
                    <label className="block text-sm font-medium text-gray-300 mb-2">Name *</label>
                    <input
                      type="text"
                      value={formData.name || ''}
                      onChange={(e) => handleFormChange('name', e.target.value)}
                      className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                      placeholder="My Download Client"
                    />
                  </div>

                  <label className="flex items-center space-x-3 cursor-pointer">
                    <input
                      type="checkbox"
                      checked={formData.enabled || false}
                      onChange={(e) => handleFormChange('enabled', e.target.checked)}
                      className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                    />
                    <span className="text-sm font-medium text-gray-300">Enable this download client</span>
                  </label>

                  {/* Folder Settings (blackhole clients exchange files via folders instead of an API) */}
                  {isBlackholeType(formData.type) && (
                    <div className="space-y-4">
                      <h4 className="text-lg font-semibold text-white">Folders</h4>

                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">
                          {formData.type === 11 ? 'Nzb Folder *' : 'Torrent Folder *'}
                        </label>
                        <input
                          type="text"
                          value={formData.blackholeFolder || ''}
                          onChange={(e) => handleFormChange('blackholeFolder', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600 font-mono text-sm"
                          placeholder={formData.type === 11 ? '/downloads/nzb' : '/downloads/torrents'}
                        />
                        <p className="text-xs text-gray-500 mt-1">
                          Folder in which Sportarr will store the {formData.type === 11 ? '.nzb' : '.torrent'} file
                        </p>
                      </div>

                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Watch Folder *</label>
                        <input
                          type="text"
                          value={formData.watchFolder || ''}
                          onChange={(e) => handleFormChange('watchFolder', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600 font-mono text-sm"
                          placeholder="/downloads/complete"
                        />
                        <p className="text-xs text-gray-500 mt-1">
                          Folder from which Sportarr should import completed downloads
                        </p>
                      </div>

                      {selectedTemplate?.fields.includes('saveMagnetFiles') && (
                        <label className="flex items-center space-x-3 cursor-pointer">
                          <input
                            type="checkbox"
                            checked={formData.saveMagnetFiles || false}
                            onChange={(e) => handleFormChange('saveMagnetFiles', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <div>
                            <span className="text-sm font-medium text-gray-300">Save Magnet Files</span>
                            <p className="text-xs text-gray-500 mt-1">
                              Save a .magnet file when a release only offers a magnet link. Requires an external
                              downloader that watches for .magnet files.
                            </p>
                          </div>
                        </label>
                      )}

                      <label className="flex items-center space-x-3 cursor-pointer">
                        <input
                          type="checkbox"
                          checked={formData.readOnly ?? true}
                          onChange={(e) => handleFormChange('readOnly', e.target.checked)}
                          className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                        />
                        <div>
                          <span className="text-sm font-medium text-gray-300">Read Only</span>
                          <p className="text-xs text-gray-500 mt-1">
                            Import by copying (or hardlinking, per your File Management settings) instead of moving,
                            and never delete anything from the watch folder. Keeps torrents seeding in the external client.
                          </p>
                        </div>
                      </label>
                    </div>
                  )}

                  {/* Connection Settings */}
                  {!isBlackholeType(formData.type) && (
                  <>
                  <div className="space-y-4">
                    <h4 className="text-lg font-semibold text-white">Connection</h4>

                    <div className="grid grid-cols-1 sm:grid-cols-2 gap-4">
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Host *</label>
                        <input
                          type="text"
                          value={formData.host || ''}
                          onChange={(e) => handleFormChange('host', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="e.g. 192.168.1.5 or my-server"
                        />
                        <p className="text-xs text-gray-500 mt-1">Hostname or IP address only (no http://)</p>
                      </div>

                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Port *</label>
                        <input
                          type="number"
                          value={formData.port || ''}
                          onChange={(e) => handleFormChange('port', parseInt(e.target.value))}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="8080"
                        />
                      </div>
                    </div>

                    <label className="flex items-center space-x-3 cursor-pointer">
                      <input
                        type="checkbox"
                        checked={formData.useSsl || false}
                        onChange={(e) => handleFormChange('useSsl', e.target.checked)}
                        className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                      />
                      <span className="text-sm font-medium text-gray-300">Use SSL</span>
                    </label>

                    {formData.useSsl && (
                      <label className="flex items-center space-x-3 cursor-pointer">
                        <input
                          type="checkbox"
                          checked={formData.disableSslCertificateValidation || false}
                          onChange={(e) => handleFormChange('disableSslCertificateValidation', e.target.checked)}
                          className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                        />
                        <div>
                          <span className="text-sm font-medium text-gray-300">Disable SSL Certificate Validation</span>
                          <p className="text-xs text-gray-500 mt-1">
                            Allows connections with self-signed certificates. Only enable this for local networks.
                          </p>
                        </div>
                      </label>
                    )}

                    {selectedTemplate?.fields.includes('urlBase') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">
                          {selectedTemplate.name === 'rTorrent' ? 'XML-RPC Path' : 'URL Base'}
                        </label>
                        <input
                          type="text"
                          value={formData.urlBase || ''}
                          onChange={(e) => handleFormChange('urlBase', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder={
                            selectedTemplate.name === 'SABnzbd' ? 'Leave empty for default (root)' :
                            selectedTemplate.name === 'NZBGet' ? 'Leave empty for default (root)' :
                            selectedTemplate.name === 'Transmission' ? '/transmission' :
                            selectedTemplate.name === 'Deluge' ? 'Leave empty for default (root)' :
                            selectedTemplate.name === 'rTorrent' ? '/RPC2 or /rutorrent/RPC2' :
                            selectedTemplate.name === 'qBittorrent' ? 'Leave empty for default (root)' :
                            selectedTemplate.name === 'DecypharrUsenet' ? '/sabnzbd' :
                            selectedTemplate.name === 'Decypharr' ? 'Leave empty for default (root)' :
                            ''
                          }
                        />
                        <p className="text-xs text-gray-500 mt-1">
                          {selectedTemplate.name === 'SABnzbd' && 'URL base configured in SABnzbd. Default is root (leave empty). Use /sabnzbd only if configured in SABnzbd settings.'}
                          {selectedTemplate.name === 'NZBGet' && 'URL base for NZBGet web interface. Default is root (leave empty). Use /nzbget only if configured in NZBGet settings.'}
                          {selectedTemplate.name === 'qBittorrent' && 'URL path prefix for qBittorrent Web UI. Default is root (leave empty). Set only if configured in qBittorrent settings.'}
                          {selectedTemplate.name === 'Transmission' && 'RPC URL path for Transmission. Default is /transmission. Leave empty only if you changed it in Transmission settings.'}
                          {selectedTemplate.name === 'Deluge' && 'Base URL for Deluge web interface. Default is root (leave empty). Use /deluge only if configured in Deluge settings.'}
                          {selectedTemplate.name === 'rTorrent' && 'Enter the path only, not the full URL. Paths ending in /RPC2 or /xmlrpc are used as entered. Other paths get /RPC2 added. Leave empty to use /rutorrent/RPC2.'}
                          {selectedTemplate.name === 'Vuze' && 'URL base for Vuze web interface. Default is root (leave empty).'}
                          {selectedTemplate.name === 'Decypharr' && 'URL base for Decypharr. Default is root (leave empty unless behind a reverse proxy).'}
                          {selectedTemplate.name === 'DecypharrUsenet' && 'URL base for Decypharr usenet mode. Typically /sabnzbd since Decypharr emulates the SABnzbd API.'}
                        </p>
                      </div>
                    )}
                  </div>

                  {/* Authentication */}
                  <div className="space-y-4">
                    <h4 className="text-lg font-semibold text-white">Authentication</h4>

                    {selectedTemplate?.fields.includes('apiKey') && (
                      <div>
                        {/* qBittorrent's API key (5.2+) is OPTIONAL - it
                            replaces username/password Bearer-style. Every
                            other client that shows this field (SABnzbd,
                            NZBdav) requires it. */}
                        <label className="block text-sm font-medium text-gray-300 mb-2">
                          API Key {selectedTemplate?.implementation === 'qBittorrent'
                            ? '(optional)'
                            : (editingClient ? '' : '*')}
                        </label>
                        <input
                          type="password"
                          value={formData.apiKey || ''}
                          onChange={(e) => handleFormChange('apiKey', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder={editingClient ? "Leave blank to keep existing API key" : "Enter API key"}
                        />
                        {selectedTemplate?.implementation === 'qBittorrent' ? (
                          <p className="text-xs text-gray-500 mt-1">
                            qBittorrent 5.2+ only. Generate it under qBittorrent's Web UI &rarr; API Key.
                            Leave blank to use username/password instead.
                          </p>
                        ) : editingClient && (
                          <p className="text-xs text-gray-500 mt-1">
                            Leave blank to keep the existing API key, or enter a new one to update it
                          </p>
                        )}
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('username') && (
                      <div className="grid grid-cols-1 sm:grid-cols-2 gap-4">
                        <div>
                          <label className="block text-sm font-medium text-gray-300 mb-2">Username</label>
                          <input
                            type="text"
                            value={formData.username || ''}
                            onChange={(e) => handleFormChange('username', e.target.value)}
                            className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                            placeholder="username"
                          />
                        </div>

                        <div>
                          <label className="block text-sm font-medium text-gray-300 mb-2">Password</label>
                          <input
                            type="password"
                            value={formData.password || ''}
                            onChange={(e) => handleFormChange('password', e.target.value)}
                            className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                            placeholder={editingClient ? "Leave blank to keep existing" : "password"}
                          />
                        </div>
                      </div>
                    )}

                    {/* Password-only field (for clients like Deluge that don't use username) */}
                    {selectedTemplate?.fields.includes('password') && !selectedTemplate?.fields.includes('username') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Password</label>
                        <input
                          type="password"
                          value={formData.password || ''}
                          onChange={(e) => handleFormChange('password', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder={editingClient ? "Leave blank to keep existing" : "password"}
                        />
                        <p className="text-xs text-gray-500 mt-1">
                          {selectedTemplate.name === 'Deluge' && 'Deluge web interface password (configured in Deluge preferences)'}
                        </p>
                      </div>
                    )}

                    {/* Decypharr-specific fields (callback configuration) */}
                    {selectedTemplate?.fields.includes('sportarrUrl') && (
                      <div className="grid grid-cols-1 gap-4">
                        <div>
                          <label className="block text-sm font-medium text-gray-300 mb-2">
                            Sportarr URL
                            <span className="text-red-500 ml-1">*</span>
                          </label>
                          <input
                            type="text"
                            value={formData.username || ''}
                            onChange={(e) => handleFormChange('username', e.target.value)}
                            className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                            placeholder="http://sportarr:1867"
                          />
                          <p className="text-xs text-gray-500 mt-1">
                            Full URL to your Sportarr instance (used by Decypharr for callbacks). Must include http:// or https://
                          </p>
                        </div>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('sportarrApiKey') && (
                      <div className="grid grid-cols-1 gap-4">
                        <div>
                          <label className="block text-sm font-medium text-gray-300 mb-2">
                            Sportarr API Key
                            <span className="text-red-500 ml-1">*</span>
                          </label>
                          <input
                            type="password"
                            value={formData.password || ''}
                            onChange={(e) => handleFormChange('password', e.target.value)}
                            className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                            placeholder={editingClient ? "Leave blank to keep existing" : "Your Sportarr API key"}
                          />
                          <p className="text-xs text-gray-500 mt-1">
                            Found in Sportarr Settings → General → Security → API Key. Required for Decypharr callbacks.
                          </p>
                        </div>
                      </div>
                    )}
                  </div>
                  </>
                  )}

                  {/* Category (not applicable to blackhole clients - no API to categorize in) */}
                  {!isBlackholeType(formData.type) && (
                  <div className="space-y-4">
                    <h4 className="text-lg font-semibold text-white">Category</h4>

                    <div>
                      <label className="block text-sm font-medium text-gray-300 mb-2">Category</label>
                      <input
                        type="text"
                        value={formData.category || ''}
                        onChange={(e) => handleFormChange('category', e.target.value)}
                        className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                        placeholder="sportarr"
                      />
                      <p className="text-xs text-gray-500 mt-1">
                        Category for downloads (creates subdirectory in download client)
                      </p>
                    </div>

                    {/* Post-Import Category (for torrent clients) */}
                    {selectedTemplate?.fields.includes('postImportCategory') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Post-Import Category</label>
                        <input
                          type="text"
                          value={formData.postImportCategory || ''}
                          onChange={(e) => handleFormChange('postImportCategory', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="sportarr-imported"
                        />
                        <p className="text-xs text-gray-500 mt-1">
                          Category to move downloads to after successful import. Leave empty to keep original category.
                          Useful for automated torrent management (e.g., move imported files to different storage tier).
                        </p>
                      </div>
                    )}

                    {/* Download Directory Override */}
                    {selectedTemplate?.fields.includes('directory') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">
                          Download Directory
                        </label>
                        <input
                          type="text"
                          value={formData.directory || ''}
                          onChange={(e) => handleFormChange('directory', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600 font-mono text-sm"
                          placeholder="/downloads/sports or C:\Downloads\Sports"
                        />
                        <p className="text-xs text-gray-500 mt-1">
                          Override the download client's default save directory for Sportarr downloads.
                          Leave empty to use the download client's configured default directory.
                        </p>
                      </div>
                    )}
                  </div>
                  )}

                  {/* Tags */}
                  <div className="space-y-4">
                    <h4 className="text-lg font-semibold text-white">Tags</h4>
                    <TagSelector
                      selectedTags={formData.tags || []}
                      onChange={(tags) => setFormData(prev => ({...prev, tags}))}
                      label=""
                      helpText="Only use this download client for leagues with matching tags (empty = all leagues)"
                    />
                  </div>

                  {/* Priority */}
                  <div className="space-y-4">
                    <h4 className="text-lg font-semibold text-white">Priority</h4>

                    <div>
                      <label className="block text-sm font-medium text-gray-300 mb-2">Client Priority</label>
                      <input
                        type="number"
                        value={formData.priority || 1}
                        onChange={(e) => handleFormChange('priority', parseInt(e.target.value))}
                        min="1"
                        max="50"
                        className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                      />
                      <p className="text-xs text-gray-500 mt-1">
                        Priority when choosing between download clients (1-50, lower is higher priority)
                      </p>
                    </div>
                  </div>

                  {/* Recent/Older Event Queue Priority */}
                  {selectedTemplate?.fields.includes('recentPriority') && (() => {
                    const priorityOptions = QUEUE_PRIORITY_OPTIONS[selectedTemplate.implementation] ?? QUEUE_PRIORITY_OPTIONS.qBittorrent;
                    return (
                      <div className="space-y-4">
                        <h4 className="text-lg font-semibold text-white">Queue Priority</h4>
                        <p className="text-sm text-gray-400 mb-2">
                          Where a grab lands in the client's download queue. "Recent" means the event
                          aired within the last 14 days; anything older uses the second setting.
                        </p>

                        <div>
                          <label className="block text-sm font-medium text-gray-300 mb-2">Recent Events</label>
                          <select
                            value={formData.recentPriority ?? 0}
                            onChange={(e) => handleFormChange('recentPriority', parseInt(e.target.value))}
                            className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          >
                            {priorityOptions.map(opt => (
                              <option key={opt.value} value={opt.value}>{opt.label}</option>
                            ))}
                          </select>
                        </div>

                        <div>
                          <label className="block text-sm font-medium text-gray-300 mb-2">Older Events</label>
                          <select
                            value={formData.olderPriority ?? 0}
                            onChange={(e) => handleFormChange('olderPriority', parseInt(e.target.value))}
                            className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          >
                            {priorityOptions.map(opt => (
                              <option key={opt.value} value={opt.value}>{opt.label}</option>
                            ))}
                          </select>
                        </div>
                      </div>
                    );
                  })()}

                  {/* Initial State (torrent clients only) */}
                  {selectedTemplate?.fields.includes('initialState') && (
                    <div className="space-y-4">
                      <h4 className="text-lg font-semibold text-white">Initial Torrent State</h4>

                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">State When Added</label>
                        <select
                          value={formData.initialState ?? 0}
                          onChange={(e) => handleFormChange('initialState', parseInt(e.target.value))}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                        >
                          <option value={0}>Start Downloading</option>
                          <option value={1}>Force Start</option>
                          <option value={2}>Add Paused</option>
                        </select>
                        <p className="text-xs text-gray-500 mt-1">
                          Start Downloading: Normal behavior, torrent starts based on queue rules.
                          Force Start: Bypasses queue limits to start downloading immediately.
                          Add Paused: Torrent is added but not started, allowing you to review before downloading.
                        </p>
                      </div>
                    </div>
                  )}

                  {/* Sequential Download (qBittorrent only) */}
                  {selectedTemplate?.fields.includes('sequentialOrder') && (
                    <div className="space-y-4">
                      <h4 className="text-lg font-semibold text-white">Download Options</h4>
                      <p className="text-sm text-gray-400 mb-2">
                        These options control how torrent pieces are downloaded.
                      </p>

                      <label className="flex items-start space-x-3 cursor-pointer">
                        <input
                          type="checkbox"
                          checked={formData.sequentialDownload || false}
                          onChange={(e) => handleFormChange('sequentialDownload', e.target.checked)}
                          className="mt-1 w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                        />
                        <div>
                          <span className="text-white font-medium">Sequential Download</span>
                          <p className="text-xs text-gray-500 mt-0.5">
                            Download pieces in order (first to last). Useful for streaming while downloading.
                          </p>
                          <p className="flex items-start gap-1.5 text-xs text-yellow-500 mt-1">
                            <ExclamationTriangleIcon className="mt-0.5 h-3.5 w-3.5 flex-shrink-0" />
                            <span><strong>Decypharr users:</strong> Leave this DISABLED. Enabling causes Decypharr to download full files instead of creating symlinks, which fills up /storage/symlinks and breaks functionality.</span>
                          </p>
                        </div>
                      </label>

                      <label className="flex items-start space-x-3 cursor-pointer">
                        <input
                          type="checkbox"
                          checked={formData.firstAndLastFirst || false}
                          onChange={(e) => handleFormChange('firstAndLastFirst', e.target.checked)}
                          className="mt-1 w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                        />
                        <div>
                          <span className="text-white font-medium">First and Last Pieces First</span>
                          <p className="text-xs text-gray-500 mt-0.5">
                            Prioritize first and last pieces for quick video preview while downloading.
                          </p>
                        </div>
                      </label>
                    </div>
                  )}

                  {/* Completed Download Handling (per client) */}
                  {selectedTemplate?.fields.includes('removeCompletedDownloads') && (
                    <div className="space-y-4">
                      <h4 className="text-lg font-semibold text-white">Completed Download Handling</h4>
                      <p className="text-sm text-gray-400 mb-2">
                        Control what happens to downloads after they are imported. This allows different behavior for Usenet vs Torrent clients.
                      </p>

                      <label className="flex items-start space-x-3 cursor-pointer">
                        <input
                          type="checkbox"
                          checked={formData.removeCompletedDownloads ?? true}
                          onChange={(e) => handleFormChange('removeCompletedDownloads', e.target.checked)}
                          className="mt-1 w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                        />
                        <div>
                          <span className="text-white font-medium">Remove Completed Downloads</span>
                          <p className="text-xs text-gray-500 mt-0.5">
                            Remove the completed job and its source files after import.
                            {getProtocol(formData.type as number) === 'torrent' && (
                              <span className="text-yellow-500 ml-1">
                                For torrents, removal waits until the client stops the job and a configured indexer seed goal is met.
                                With no goal or while all goals remain unmet, Sportarr leaves the torrent in the client.
                                {(formData.type === 3 || formData.type === 12) && (
                                  <span className="block mt-1">
                                    This client does not report when a job was added. Sportarr can remove it only if it has stopped by import time.
                                  </span>
                                )}
                              </span>
                            )}
                          </p>
                        </div>
                      </label>

                      <label className="flex items-start space-x-3 cursor-pointer">
                        <input
                          type="checkbox"
                          checked={formData.removeFailedDownloads ?? true}
                          onChange={(e) => handleFormChange('removeFailedDownloads', e.target.checked)}
                          className="mt-1 w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                        />
                        <div>
                          <span className="text-white font-medium">Remove Failed Downloads</span>
                          <p className="text-xs text-gray-500 mt-0.5">
                            Remove failed downloads from the download client history.
                          </p>
                        </div>
                      </label>

                      {selectedTemplate?.fields.includes('preserveOnReplacement') && (
                        <label className="flex items-start space-x-3 cursor-pointer">
                          <input
                            type="checkbox"
                            checked={formData.preserveOnReplacement ?? false}
                            onChange={(e) => handleFormChange('preserveOnReplacement', e.target.checked)}
                            className="mt-1 w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <div>
                            <span className="text-white font-medium">Keep Download When Replaced</span>
                            <p className="text-xs text-gray-500 mt-0.5">
                              When RSS replaces a downloading job with a better release, the original stays in the client for seeding instead of being deleted. Sportarr stops tracking it.
                            </p>
                          </div>
                        </label>
                      )}

                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Post-Import Behavior</label>
                        <select
                          value={formData.postImportMode ?? 0}
                          onChange={(e) => handleFormChange('postImportMode', parseInt(e.target.value))}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                        >
                          <option value={0}>Auto (recommended)</option>
                          <option value={1}>Copy</option>
                          <option value={2}>Hardlink/Copy</option>
                          <option value={4}>Move</option>
                        </select>
                        <p className="text-xs text-gray-500 mt-1">
                          Auto: hardlink (or copy) torrent files so the original stays available to the client. Usenet files move unless Copy Files is enabled.
                          Copy and Hardlink/Copy always leave the original in place for this client.
                          Move always relocates the file and frees the source. Hardlinks require the download and library
                          folders to be on the same filesystem and fall back to a copy when a link cannot be created.
                        </p>
                      </div>
                    </div>
                  )}
                </div>

                {/* Test Result Display */}
                {testResult && (
                  <div className={`mt-4 p-4 rounded-lg border ${
                    testResult.success
                      ? 'bg-green-950/30 border-green-900/50'
                      : 'bg-red-950/30 border-red-900/50'
                  }`}>
                    <div className="flex items-center space-x-2">
                      {testResult.success ? (
                        <CheckCircleIcon className="w-5 h-5 text-green-400" />
                      ) : (
                        <XCircleIcon className="w-5 h-5 text-red-400" />
                      )}
                      <span className={testResult.success ? 'text-green-300' : 'text-red-300'}>
                        {testResult.message}
                      </span>
                    </div>
                  </div>
                )}

                <div className="mt-6 pt-6 border-t border-gray-800 flex items-center justify-end space-x-3">
                  <button
                    onClick={handleCancelEdit}
                    className="px-4 py-2 bg-gray-800 hover:bg-gray-700 text-white rounded-lg transition-colors"
                    disabled={isLoading}
                  >
                    Cancel
                  </button>
                  <button
                    onClick={() => handleTestClient(formData)}
                    className="px-4 py-2 bg-blue-600 hover:bg-blue-700 text-white rounded-lg transition-colors disabled:opacity-50 disabled:cursor-not-allowed"
                    disabled={isLoading}
                  >
                    {isLoading ? 'Testing...' : 'Test'}
                  </button>
                  <button
                    onClick={handleSaveClient}
                    className="px-4 py-2 bg-red-600 hover:bg-red-700 text-white rounded-lg transition-colors disabled:opacity-50 disabled:cursor-not-allowed"
                    disabled={isLoading}
                  >
                    {isLoading ? 'Saving...' : 'Save'}
                  </button>
                </div>
              </>
            )}
          </div>
        </div>
      )}

      {/* Delete Confirmation Modal */}
      {showDeleteConfirm !== null && (
        <div className="fixed inset-0 bg-black/80 backdrop-blur-sm z-50 flex items-center justify-center p-4">
          <div className="bg-gradient-to-br from-gray-900 to-black border border-red-900/50 rounded-lg p-6 max-w-md w-full">
            <h3 className="text-2xl font-bold text-white mb-4">Delete Download Client?</h3>
            <p className="text-gray-400 mb-6">
              Are you sure you want to delete this download client? This action cannot be undone.
            </p>
            <div className="flex items-center justify-end space-x-3">
              <button
                onClick={() => setShowDeleteConfirm(null)}
                className="px-4 py-2 bg-gray-800 hover:bg-gray-700 text-white rounded-lg transition-colors"
              >
                Cancel
              </button>
              <button
                onClick={() => handleDeleteClient(showDeleteConfirm)}
                className="px-4 py-2 bg-red-600 hover:bg-red-700 text-white rounded-lg transition-colors"
              >
                Delete
              </button>
            </div>
          </div>
        </div>
      )}

      {/* Add/Edit Remote Path Mapping Modal */}
      {showPathMappingModal && (
        <div className="fixed inset-0 bg-black/80 backdrop-blur-sm z-50 flex items-center justify-center p-4">
          <div className="bg-gradient-to-br from-gray-900 to-black border border-red-900/50 rounded-lg p-6 max-w-2xl w-full">
            <h3 className="text-2xl font-bold text-white mb-6">
              {editingPathMapping ? 'Edit Remote Path Mapping' : 'Add Remote Path Mapping'}
            </h3>

            <div className="space-y-4 mb-6">
              {/* Info Box */}
              <div className="bg-blue-950/30 border border-blue-900/50 rounded-lg p-4">
                <p className="text-sm text-blue-300">
                  <strong>When to use:</strong> If your download client is on a different machine or in Docker,
                  the paths it reports may not match where Sportarr can access them. This mapping translates
                  the download client's path to the path Sportarr should use.
                </p>
                <p className="text-sm text-blue-300 mt-2">
                  <strong>Example:</strong> Download client reports <code className="bg-blue-900/30 px-1 rounded">/downloads/complete/</code>
                  but Sportarr accesses it at <code className="bg-blue-900/30 px-1 rounded">\\192.168.1.100\downloads\complete\</code>
                </p>
              </div>

              {/* Host */}
              <div>
                <label className="block text-white font-medium mb-2">
                  Host
                  <span className="text-red-500 ml-1">*</span>
                </label>
                <input
                  type="text"
                  value={pathMappingForm.host}
                  onChange={(e) => setPathMappingForm({ ...pathMappingForm, host: e.target.value })}
                  placeholder="localhost, 192.168.1.100, or download-client-hostname"
                  className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                />
                <p className="text-sm text-gray-400 mt-1">
                  Download client host name or IP address (must match the download client's configured host)
                </p>
              </div>

              {/* Remote Path */}
              <div>
                <label className="block text-white font-medium mb-2">
                  Remote Path
                  <span className="text-red-500 ml-1">*</span>
                </label>
                <input
                  type="text"
                  value={pathMappingForm.remotePath}
                  onChange={(e) => setPathMappingForm({ ...pathMappingForm, remotePath: e.target.value })}
                  placeholder="/downloads/complete/sportarr/ or C:\Downloads\Complete\Sportarr\"
                  className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600 font-mono text-sm"
                />
                <p className="text-sm text-gray-400 mt-1">
                  Path as reported by the download client (use forward slashes for Linux/Docker paths)
                </p>
              </div>

              {/* Local Path */}
              <div>
                <label className="block text-white font-medium mb-2">
                  Local Path
                  <span className="text-red-500 ml-1">*</span>
                </label>
                <input
                  type="text"
                  value={pathMappingForm.localPath}
                  onChange={(e) => setPathMappingForm({ ...pathMappingForm, localPath: e.target.value })}
                  placeholder="\\192.168.1.100\downloads\complete\sportarr\ or /mnt/downloads/complete/sportarr/"
                  className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600 font-mono text-sm"
                />
                <p className="text-sm text-gray-400 mt-1">
                  Path that Sportarr should use to access the same location
                </p>
              </div>
            </div>

            <div className="flex items-center justify-end space-x-3">
              <button
                onClick={() => setShowPathMappingModal(false)}
                className="px-4 py-2 bg-gray-800 hover:bg-gray-700 text-white rounded-lg transition-colors"
              >
                Cancel
              </button>
              <button
                onClick={handleSavePathMapping}
                className="px-4 py-2 bg-red-600 hover:bg-red-700 text-white rounded-lg transition-colors disabled:opacity-50 disabled:cursor-not-allowed"
                disabled={!pathMappingForm.host || !pathMappingForm.remotePath || !pathMappingForm.localPath}
              >
                Save
              </button>
            </div>
          </div>
        </div>
      )}

      {/* Delete Path Mapping Confirmation Modal */}
      {showDeletePathMappingConfirm !== null && (
        <div className="fixed inset-0 bg-black/80 backdrop-blur-sm z-50 flex items-center justify-center p-4">
          <div className="bg-gradient-to-br from-gray-900 to-black border border-red-900/50 rounded-lg p-6 max-w-md w-full">
            <h3 className="text-2xl font-bold text-white mb-4">Delete Path Mapping?</h3>
            <p className="text-gray-400 mb-6">
              Are you sure you want to delete this remote path mapping? This action cannot be undone.
            </p>
            <div className="flex items-center justify-end space-x-3">
              <button
                onClick={() => setShowDeletePathMappingConfirm(null)}
                className="px-4 py-2 bg-gray-800 hover:bg-gray-700 text-white rounded-lg transition-colors"
              >
                Cancel
              </button>
              <button
                onClick={() => handleDeletePathMapping(showDeletePathMappingConfirm)}
                className="px-4 py-2 bg-red-600 hover:bg-red-700 text-white rounded-lg transition-colors"
              >
                Delete
              </button>
            </div>
          </div>
        </div>
      )}

      </div>
    </div>
  );
}

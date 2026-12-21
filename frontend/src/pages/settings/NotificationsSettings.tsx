import { useState, useEffect } from 'react';
import { PlusIcon, PencilIcon, TrashIcon, BellIcon, XMarkIcon, CheckCircleIcon } from '@heroicons/react/24/outline';
import { apiGet, apiPost, apiPut, apiDelete } from '../../utils/api';
import SettingsHeader from '../../components/SettingsHeader';
import TagSelector from '../../components/TagSelector';
import { BADGE_BLUE } from '../../utils/designTokens';

interface NotificationsSettingsProps {
  showAdvanced?: boolean;
}

interface Notification {
  id: number;
  name: string;
  implementation: string;
  enabled: boolean;
  // Triggers
  onGrab?: boolean;
  onDownload?: boolean;
  onRecordingStarted?: boolean;
  onRecordingCompleted?: boolean;
  onRecordingFailed?: boolean;
  onEventUnrecorded?: boolean;
  onEpgSyncCompleted?: boolean;
  onUpgrade?: boolean;
  onRename?: boolean;
  onHealthIssue?: boolean;
  onHealthRestored?: boolean;
  onApplicationUpdate?: boolean;
  onEventAdded?: boolean;
  onEventDelete?: boolean;
  onEventFileDelete?: boolean;
  onEventFileDeleteForUpgrade?: boolean;
  onManualInteractionRequired?: boolean;
  // Common fields
  webhook?: string;
  method?: string;
  password?: string;
  headers?: string;
  _headerPairs?: string;  // UI-only state for preserving empty header rows (not saved to backend)
  apiKey?: string;
  token?: string;
  chatId?: string;
  scriptPath?: string;
  arguments?: string;
  serverUrl?: string;
  configKey?: string;
  appriseUrls?: string;
  // ntfy-specific fields
  ntfyServerUrl?: string;
  ntfyTopic?: string;
  ntfyAccessToken?: string;
  ntfyPriority?: string;
  ntfyTags?: string;
  ntfyClickUrl?: string;
  // Gotify-specific fields
  gotifyServerUrl?: string;
  gotifyAppToken?: string;
  gotifyPriority?: number;
  // Join-specific fields
  joinApiKey?: string;
  joinDeviceId?: string;
  // Mattermost-specific field (reuses username, channel)
  mattermostWebhook?: string;
  // Pushbullet-specific fields
  pushbulletApiKey?: string;
  pushbulletDeviceIden?: string;
  // SimplePush-specific field
  simplePushApiKey?: string;
  channel?: string;
  username?: string;
  server?: string;
  port?: number;
  useSsl?: boolean;
  from?: string;
  to?: string;
  subject?: string;
  // Pushover-specific fields
  userKey?: string;        // Pushover User Key (required)
  apiToken?: string;       // Pushover Application API Token (required)
  devices?: string;        // Pushover device name(s) - comma separated (optional)
  priority?: number;       // Pushover priority: -2 to 2 (optional, default 0)
  sound?: string;          // Pushover notification sound (optional)
  retry?: number;          // Emergency priority retry interval in seconds (required for priority=2)
  expire?: number;         // Emergency priority expiration in seconds (required for priority=2)
  // Media server-specific fields (Plex, Jellyfin, Emby)
  host?: string;           // Media server host URL
  updateLibrary?: boolean; // Trigger library refresh on import
  usePartialScan?: boolean; // Use partial scan vs full library scan
  librarySectionId?: string; // Specific library section to update
  librarySectionName?: string; // Display name of selected library
  pathMapFrom?: string;    // Path mapping: Sportarr path
  pathMapTo?: string;      // Path mapping: Media server path
  // Kodi-specific fields
  kodiPort?: number;       // Kodi JSON-RPC port (default 8080)
  kodiUrlBase?: string;    // Kodi JSON-RPC path (default /jsonrpc)
  displayTime?: number;    // Kodi GUI notification display time, seconds
  notify?: boolean;        // Show a GUI notification popup in Kodi
  cleanLibrary?: boolean;  // Run VideoLibrary.Clean after update (whole-library, Kodi has no path-scoped clean)
  alwaysUpdate?: boolean;  // Skip the "is a video playing" check before scanning/cleaning
  // Advanced
  includeHealthWarnings?: boolean;
  tags?: number[];
}

// Config fields are everything except the base notification fields
type NotificationConfig = Omit<Notification, 'id' | 'name' | 'implementation' | 'enabled'>;

type NotificationTemplate = {
  name: string;
  implementation: string;
  description: string;
  icon: string;
  fields: string[];
};

const notificationTemplates: NotificationTemplate[] = [
  {
    name: 'Discord',
    implementation: 'Discord',
    description: 'Send notifications via Discord webhook',
    icon: '💬',
    fields: ['webhook', 'username', 'onGrab', 'onDownload', 'onUpgrade', 'onHealthIssue', 'onApplicationUpdate', 'onRecordingStarted', 'onRecordingCompleted', 'onRecordingFailed', 'onEventUnrecorded']
  },
  {
    name: 'Telegram',
    implementation: 'Telegram',
    description: 'Send notifications via Telegram bot',
    icon: '✈️',
    fields: ['token', 'chatId', 'onGrab', 'onDownload', 'onUpgrade', 'onHealthIssue', 'onApplicationUpdate', 'onRecordingStarted', 'onRecordingCompleted', 'onRecordingFailed', 'onEventUnrecorded']
  },
  {
    name: 'Email (SMTP)',
    implementation: 'Email',
    description: 'Send notifications via email',
    icon: '📧',
    fields: ['server', 'port', 'useSsl', 'username', 'password', 'from', 'to', 'subject', 'onGrab', 'onDownload', 'onUpgrade', 'onHealthIssue', 'onApplicationUpdate', 'onRecordingStarted', 'onRecordingCompleted', 'onRecordingFailed', 'onEventUnrecorded']
  },
  {
    name: 'Webhook',
    implementation: 'Webhook',
    description: 'Send JSON notifications to a custom URL (works with media-automation tools like Autoscan)',
    icon: '🔗',
    fields: ['webhook', 'method', 'username', 'password', 'headers', 'onGrab', 'onDownload', 'onUpgrade', 'onRename', 'onEventAdded', 'onEventDelete', 'onEventFileDelete', 'onEventFileDeleteForUpgrade', 'onHealthIssue', 'onHealthRestored', 'onApplicationUpdate', 'onManualInteractionRequired', 'onRecordingStarted', 'onRecordingCompleted', 'onRecordingFailed', 'onEventUnrecorded', 'onEpgSyncCompleted']
  },
  {
    name: 'Notifiarr',
    implementation: 'Notifiarr',
    description: 'Send events directly to notifiarr.com for Discord notifications, no separate client needed',
    icon: '🔔',
    fields: ['apiKey', 'onGrab', 'onDownload', 'onUpgrade', 'onRename', 'onEventAdded', 'onEventDelete', 'onEventFileDelete', 'onEventFileDeleteForUpgrade', 'onHealthIssue', 'onHealthRestored', 'onApplicationUpdate', 'onManualInteractionRequired', 'onRecordingStarted', 'onRecordingCompleted', 'onRecordingFailed', 'onEventUnrecorded']
  },
  {
    name: 'Pushover',
    implementation: 'Pushover',
    description: 'Send push notifications via Pushover',
    icon: '📱',
    fields: ['userKey', 'apiToken', 'devices', 'priority', 'sound', 'retry', 'expire', 'onGrab', 'onDownload', 'onUpgrade', 'onHealthIssue', 'onApplicationUpdate', 'onRecordingStarted', 'onRecordingCompleted', 'onRecordingFailed', 'onEventUnrecorded']
  },
  {
    name: 'Slack',
    implementation: 'Slack',
    description: 'Send notifications to Slack channel',
    icon: '💼',
    fields: ['webhook', 'username', 'channel', 'onGrab', 'onDownload', 'onUpgrade', 'onHealthIssue', 'onApplicationUpdate', 'onRecordingStarted', 'onRecordingCompleted', 'onRecordingFailed', 'onEventUnrecorded']
  },
  {
    name: 'Apprise',
    implementation: 'Apprise',
    description: 'Send notifications through an Apprise API server (80+ services)',
    icon: '📡',
    fields: ['serverUrl', 'configKey', 'appriseUrls', 'onGrab', 'onDownload', 'onUpgrade', 'onRename', 'onEventAdded', 'onEventDelete', 'onHealthIssue', 'onHealthRestored', 'onApplicationUpdate', 'onManualInteractionRequired', 'onRecordingStarted', 'onRecordingCompleted', 'onRecordingFailed', 'onEventUnrecorded']
  },
  {
    name: 'ntfy',
    implementation: 'Ntfy',
    description: 'Push notifications via ntfy.sh or a self-hosted ntfy server',
    icon: '📣',
    fields: ['ntfyServerUrl', 'ntfyTopic', 'ntfyAccessToken', 'username', 'password', 'ntfyPriority', 'ntfyTags', 'ntfyClickUrl', 'onGrab', 'onDownload', 'onUpgrade', 'onRename', 'onEventAdded', 'onEventDelete', 'onHealthIssue', 'onHealthRestored', 'onApplicationUpdate', 'onManualInteractionRequired', 'onRecordingStarted', 'onRecordingCompleted', 'onRecordingFailed', 'onEventUnrecorded']
  },
  {
    name: 'Gotify',
    implementation: 'Gotify',
    description: 'Push notifications via a self-hosted Gotify server',
    icon: '📮',
    fields: ['gotifyServerUrl', 'gotifyAppToken', 'gotifyPriority', 'onGrab', 'onDownload', 'onUpgrade', 'onRename', 'onEventAdded', 'onEventDelete', 'onHealthIssue', 'onHealthRestored', 'onApplicationUpdate', 'onManualInteractionRequired', 'onRecordingStarted', 'onRecordingCompleted', 'onRecordingFailed', 'onEventUnrecorded']
  },
  {
    name: 'Join',
    implementation: 'Join',
    description: 'Push notifications to Android devices via Join (joaoapps)',
    icon: '📱',
    fields: ['joinApiKey', 'joinDeviceId', 'onGrab', 'onDownload', 'onUpgrade', 'onHealthIssue', 'onApplicationUpdate', 'onRecordingStarted', 'onRecordingCompleted', 'onRecordingFailed', 'onEventUnrecorded']
  },
  {
    name: 'Mattermost',
    implementation: 'Mattermost',
    description: 'Send notifications to a self-hosted Mattermost channel',
    icon: '💠',
    fields: ['mattermostWebhook', 'username', 'channel', 'onGrab', 'onDownload', 'onUpgrade', 'onHealthIssue', 'onApplicationUpdate', 'onRecordingStarted', 'onRecordingCompleted', 'onRecordingFailed', 'onEventUnrecorded']
  },
  {
    name: 'Pushbullet',
    implementation: 'Pushbullet',
    description: 'Push notifications via Pushbullet',
    icon: '🚀',
    fields: ['pushbulletApiKey', 'pushbulletDeviceIden', 'onGrab', 'onDownload', 'onUpgrade', 'onHealthIssue', 'onApplicationUpdate', 'onRecordingStarted', 'onRecordingCompleted', 'onRecordingFailed', 'onEventUnrecorded']
  },
  {
    name: 'SimplePush',
    implementation: 'SimplePush',
    description: 'Push notifications via SimplePush',
    icon: '✉️',
    fields: ['simplePushApiKey', 'onGrab', 'onDownload', 'onUpgrade', 'onHealthIssue', 'onApplicationUpdate', 'onRecordingStarted', 'onRecordingCompleted', 'onRecordingFailed', 'onEventUnrecorded']
  },
  {
    name: 'Custom Script',
    implementation: 'CustomScript',
    description: 'Run a script on events with details passed as SPORTARR_* environment variables',
    icon: '📜',
    fields: ['scriptPath', 'arguments', 'onGrab', 'onDownload', 'onUpgrade', 'onRename', 'onEventAdded', 'onEventDelete', 'onEventFileDelete', 'onEventFileDeleteForUpgrade', 'onHealthIssue', 'onHealthRestored', 'onApplicationUpdate', 'onManualInteractionRequired', 'onRecordingStarted', 'onRecordingCompleted', 'onRecordingFailed', 'onEventUnrecorded', 'onEpgSyncCompleted']
  },
  // Media Server Connections
  {
    name: 'Plex Media Server',
    implementation: 'Plex',
    description: 'Refresh Plex library when files are imported or deleted',
    icon: '🎬',
    fields: ['host', 'apiKey', 'updateLibrary', 'usePartialScan', 'pathMapFrom', 'pathMapTo', 'onDownload', 'onUpgrade', 'onRename', 'onEventFileDelete']
  },
  {
    name: 'Jellyfin',
    implementation: 'Jellyfin',
    description: 'Refresh Jellyfin library when files are imported or deleted',
    icon: '🎞️',
    fields: ['host', 'apiKey', 'updateLibrary', 'usePartialScan', 'pathMapFrom', 'pathMapTo', 'onDownload', 'onUpgrade', 'onRename', 'onEventFileDelete']
  },
  {
    name: 'Emby',
    implementation: 'Emby',
    description: 'Refresh Emby library when files are imported or deleted',
    icon: '📺',
    fields: ['host', 'apiKey', 'updateLibrary', 'usePartialScan', 'pathMapFrom', 'pathMapTo', 'onDownload', 'onUpgrade', 'onRename', 'onEventFileDelete']
  },
  {
    name: 'Kodi (XBMC)',
    implementation: 'Kodi',
    description: 'GUI notifications and library refresh via JSON-RPC. Kodi reads local NFO files natively, no plugin needed.',
    icon: '🎯',
    fields: ['host', 'username', 'password', 'pathMapFrom', 'pathMapTo', 'onGrab', 'onDownload', 'onUpgrade', 'onRename', 'onEventFileDelete', 'onEventFileDeleteForUpgrade', 'onHealthIssue', 'onHealthRestored', 'onApplicationUpdate', 'onManualInteractionRequired', 'onRecordingStarted', 'onRecordingCompleted', 'onRecordingFailed', 'onEventUnrecorded']
  }
];

export default function NotificationsSettings({ showAdvanced = false }: NotificationsSettingsProps) {
  const [notifications, setNotifications] = useState<Notification[]>([]);
  const [loading, setLoading] = useState(true);
  const [showAddModal, setShowAddModal] = useState(false);
  const [editingNotification, setEditingNotification] = useState<Notification | null>(null);
  const [showDeleteConfirm, setShowDeleteConfirm] = useState<number | null>(null);
  const [selectedTemplate, setSelectedTemplate] = useState<NotificationTemplate | null>(null);

  // Load notifications from API on mount
  useEffect(() => {
    fetchNotifications();
  }, []);

  const fetchNotifications = async () => {
    try {
      const response = await apiGet('/api/notification');
      if (response.ok) {
        const data = await response.json();
        // Parse configJson for each notification
        const parsedNotifications = data.map((n: any) => ({
          ...n,
          ...(n.configJson ? JSON.parse(n.configJson) : {})
        }));
        setNotifications(parsedNotifications);
      }
    } catch (error) {
      console.error('Failed to fetch notifications:', error);
    } finally {
      setLoading(false);
    }
  };

  // Form state
  const [formData, setFormData] = useState<Partial<Notification>>({
    enabled: true,
    onGrab: true,
    onDownload: true,
    onUpgrade: false,
    onRename: false,
    onHealthIssue: true,
    onApplicationUpdate: false,
    onRecordingCompleted: true,
    onRecordingFailed: true,
    onEventUnrecorded: false,
    onRecordingStarted: false,
    onEpgSyncCompleted: false,
    includeHealthWarnings: false,
    useSsl: true,
    port: 587,
    // Pushover defaults
    priority: 0,
    sound: 'pushover',
    retry: 60,
    expire: 3600,
    tags: []
  });

  const isMediaServer = (implementation?: string) =>
    implementation === 'Plex' || implementation === 'Jellyfin' || implementation === 'Emby';

  const handleSelectTemplate = (template: NotificationTemplate) => {
    setSelectedTemplate(template);
    setFormData({
      name: template.name,
      implementation: template.implementation,
      enabled: true,
      // Media server connections exist to refresh the library, so those
      // toggles start ON. Without explicit values the saved config used to
      // omit them and the refresh never fired (issue #21).
      updateLibrary: isMediaServer(template.implementation) || template.implementation === 'Kodi' ? true : undefined,
      usePartialScan: isMediaServer(template.implementation) ? true : undefined,
      onGrab: true,
      onDownload: true,
      onUpgrade: template.implementation === 'Kodi' ? true : false,
      onRename: template.implementation === 'Kodi' ? true : false,
      onHealthIssue: true,
      onApplicationUpdate: false,
      onRecordingCompleted: true,
      onRecordingFailed: true,
      // A media-server template has no toggle; a hidden true there
      // would rescan its whole library on every unrecorded warning.
      onEventUnrecorded: template.fields.includes('onEventUnrecorded'),
      onRecordingStarted: false,
      onEpgSyncCompleted: false,
      onEventFileDelete: template.implementation === 'Kodi' ? true : undefined,
      includeHealthWarnings: false,
      useSsl: template.implementation === 'Email',
      port: template.implementation === 'Email' ? 587 : undefined,
      // Pushover defaults
      priority: template.implementation === 'Pushover' ? 0 : undefined,
      sound: template.implementation === 'Pushover' ? 'pushover' : undefined,
      retry: template.implementation === 'Pushover' ? 60 : undefined,
      expire: template.implementation === 'Pushover' ? 3600 : undefined,
      // Kodi defaults
      kodiPort: template.implementation === 'Kodi' ? 8080 : undefined,
      kodiUrlBase: template.implementation === 'Kodi' ? '/jsonrpc' : undefined,
      displayTime: template.implementation === 'Kodi' ? 5 : undefined,
      notify: template.implementation === 'Kodi' ? true : undefined,
      cleanLibrary: template.implementation === 'Kodi' ? false : undefined,
      alwaysUpdate: template.implementation === 'Kodi' ? false : undefined,
      tags: []
    });
  };

  const handleFormChange = (field: keyof Notification, value: any) => {
    setFormData(prev => ({ ...prev, [field]: value }));
  };

  const handleSaveNotification = async () => {
    if (!formData.name) {
      return;
    }

    try {
      // Separate API fields from config fields
      const { id, name, implementation, enabled, tags, ...config } = formData as Partial<Notification>;
      const { _headerPairs, ...cleanConfig } = config as any;
      const notificationConfig: NotificationConfig = cleanConfig;

      const payload = {
        name: name || '',
        implementation: implementation || '',
        enabled: enabled ?? true,
        tags: tags || [],
        configJson: JSON.stringify(notificationConfig)
      };

      if (editingNotification) {
        // Update existing
        const response = await apiPut(`/api/notification/${editingNotification.id}`, {
          ...payload,
          id: editingNotification.id,
        });

        if (response.ok) {
          await fetchNotifications();
        } else {
          return;
        }
      } else {
        // Add new
        const response = await apiPost('/api/notification', payload);

        if (response.ok) {
          await fetchNotifications();
        } else {
          return;
        }
      }

      // Reset
      setShowAddModal(false);
      setEditingNotification(null);
      setSelectedTemplate(null);
      setFormData({
        enabled: true,
        onGrab: true,
        onDownload: true,
        onUpgrade: false,
        onRename: false,
        onHealthIssue: true,
        onApplicationUpdate: false,
        onRecordingCompleted: true,
        onRecordingFailed: true,
        onEventUnrecorded: false,
        onRecordingStarted: false,
        onEpgSyncCompleted: false,
        includeHealthWarnings: false,
        tags: []
      });
    } catch (error) {
      console.error('Failed to save notification:', error);
    }
  };

  const handleEditNotification = (notification: Notification) => {
    setEditingNotification(notification);
    setFormData(notification);
    setTestResult(null);
    const template = notificationTemplates.find(t => t.implementation === notification.implementation);
    setSelectedTemplate(template || null);
    setShowAddModal(true);
  };

  const handleDeleteNotification = async (id: number) => {
    try {
      const response = await apiDelete(`/api/notification/${id}`);

      if (response.ok) {
        await fetchNotifications();
        setShowDeleteConfirm(null);
      }
    } catch (error) {
      console.error('Failed to delete notification:', error);
    }
  };

  const [testing, setTesting] = useState(false);
  const [testResult, setTestResult] = useState<{ success: boolean; message: string } | null>(null);

  const handleTestNotification = async (notification: Partial<Notification>, fromForm = false) => {
    setTesting(true);
    setTestResult(null);

    try {
      // Separate API fields from config fields
      const { id, name, implementation, enabled, ...config } = notification;

      const payload = {
        id: id || 0,
        name: name || '',
        implementation: implementation || '',
        enabled: enabled ?? true,
        configJson: JSON.stringify(config)
      };

      const response = id && !fromForm
        ? await apiPost(`/api/notification/${id}/test`, {})
        : await apiPost('/api/notification/test', payload);

      const data = await response.json();

      if (response.ok) {
        setTestResult({ success: true, message: data.message || 'Notification sent successfully!' });
      } else {
        setTestResult({ success: false, message: data.message || 'Failed to send notification' });
      }
    } catch (error: any) {
      setTestResult({ success: false, message: error.message || 'Error testing notification' });
    } finally {
      setTesting(false);
    }
  };

  const handleCancelEdit = () => {
    setShowAddModal(false);
    setEditingNotification(null);
    setSelectedTemplate(null);
    setTestResult(null);
    setFormData({
      enabled: true,
      onGrab: true,
      onDownload: true,
      onUpgrade: false,
      onRename: false,
      onHealthIssue: true,
      onApplicationUpdate: false,
      onRecordingCompleted: true,
      onRecordingFailed: true,
      onEventUnrecorded: false,
      onRecordingStarted: false,
      onEpgSyncCompleted: false,
      includeHealthWarnings: false,
      tags: []
    });
  };

  return (
    <div>
      <SettingsHeader
        title="Connect (Notifications)"
        subtitle="Configure notifications and connections to other services"
        showSaveButton={false}
      />

      <div className="max-w-6xl mx-auto px-6">

      {/* Info Box */}
      <div className="mb-8 bg-blue-950/30 border border-blue-900/50 rounded-lg p-6">
        <div className="flex items-start">
          <BellIcon className="w-6 h-6 text-blue-400 mr-3 flex-shrink-0 mt-0.5" />
          <div>
            <h3 className="text-lg font-semibold text-white mb-2">About Notifications</h3>
            <ul className="space-y-2 text-sm text-gray-300">
              <li className="flex items-start">
                <span className="text-red-400 mr-2">•</span>
                <span>
                  <strong>On Grab:</strong> Notification sent when an event is grabbed for download
                </span>
              </li>
              <li className="flex items-start">
                <span className="text-red-400 mr-2">•</span>
                <span>
                  <strong>On File Import:</strong> Notification sent when an event file is imported
                </span>
              </li>
              <li className="flex items-start">
                <span className="text-red-400 mr-2">•</span>
                <span>
                  <strong>On Upgrade:</strong> Notification sent when a better quality version is downloaded
                </span>
              </li>
              <li className="flex items-start">
                <span className="text-red-400 mr-2">•</span>
                <span>
                  <strong>On Health Issue:</strong> Notification sent for system health warnings/errors
                </span>
              </li>
            </ul>
          </div>
        </div>
      </div>

      {/* Notifications List */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <div className="flex items-center justify-between mb-6">
          <h3 className="text-xl font-semibold text-white">Your Notifications</h3>
          <button
            onClick={() => { setTestResult(null); setShowAddModal(true); }}
            className="flex items-center px-4 py-2 bg-red-600 hover:bg-red-700 text-white rounded-lg transition-colors"
          >
            <PlusIcon className="w-4 h-4 mr-2" />
            Add Notification
          </button>
        </div>

        <div className="space-y-3">
          {notifications.map((notification) => (
            <div
              key={notification.id}
              className="group bg-black/30 border border-gray-800 hover:border-red-900/50 rounded-lg p-4 transition-all"
            >
              <div className="flex items-start justify-between">
                <div className="flex items-start space-x-4 flex-1">
                  {/* Status Icon */}
                  <div className="mt-1">
                    {notification.enabled ? (
                      <CheckCircleIcon className="w-6 h-6 text-green-500" />
                    ) : (
                      <XMarkIcon className="w-6 h-6 text-gray-500" />
                    )}
                  </div>

                  {/* Notification Info */}
                  <div className="flex-1">
                    <div className="flex items-center space-x-3 mb-2">
                      <h4 className="text-lg font-semibold text-white">{notification.name}</h4>
                      <span className="px-2 py-0.5 bg-purple-900/30 text-purple-400 text-xs rounded">
                        {notification.implementation}
                      </span>
                    </div>

                    <div className="flex flex-wrap gap-2 text-xs">
                      {notification.onGrab && (
                        <span className="px-2 py-1 bg-blue-900/30 text-blue-400 rounded">On Grab</span>
                      )}
                      {notification.onDownload && (
                        <span className="px-2 py-1 bg-green-900/30 text-green-400 rounded">On File Import</span>
                      )}
                      {notification.onUpgrade && (
                        <span className="px-2 py-1 bg-yellow-900/30 text-yellow-400 rounded">On Upgrade</span>
                      )}
                      {notification.onRename && (
                        <span className="px-2 py-1 bg-purple-900/30 text-purple-400 rounded">On Rename</span>
                      )}
                      {notification.onEventFileDelete && (
                        <span className="px-2 py-1 bg-rose-900/30 text-rose-400 rounded">On Delete</span>
                      )}
                      {notification.onHealthIssue && (
                        <span className="px-2 py-1 bg-red-900/30 text-red-400 rounded">Health Issues</span>
                      )}
                      {notification.onApplicationUpdate && (
                        <span className="px-2 py-1 bg-cyan-900/30 text-cyan-400 rounded">App Updates</span>
                      )}
                      {notification.onEpgSyncCompleted && (
                        <span className={BADGE_BLUE}>EPG Sync</span>
                      )}
                      {notification.onEventUnrecorded && (
                        <span className={BADGE_BLUE}>Event Unrecorded</span>
                      )}
                    </div>
                  </div>
                </div>

                {/* Actions */}
                <div className="flex items-center space-x-2 ml-4">
                  <button
                    onClick={() => handleTestNotification(notification)}
                    className="p-2 text-gray-400 hover:text-white hover:bg-gray-800 rounded transition-colors"
                    title="Test"
                  >
                    <BellIcon className="w-5 h-5" />
                  </button>
                  <button
                    onClick={() => handleEditNotification(notification)}
                    className="p-2 text-gray-400 hover:text-white hover:bg-gray-800 rounded transition-colors"
                    title="Edit"
                  >
                    <PencilIcon className="w-5 h-5" />
                  </button>
                  <button
                    onClick={() => setShowDeleteConfirm(notification.id)}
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

        {notifications.length === 0 && (
          <div className="text-center py-12">
            <BellIcon className="w-16 h-16 text-gray-700 mx-auto mb-4" />
            <p className="text-gray-500 mb-2">No notifications configured</p>
            <p className="text-sm text-gray-400 mb-4">
              Add notification connections to get alerts about downloads and system events
            </p>
          </div>
        )}
      </div>

      {/* Add/Edit Notification Modal */}
      {showAddModal && (
        <div className="fixed inset-0 bg-black/80 backdrop-blur-sm z-50 flex items-center justify-center p-4 overflow-y-auto">
          <div className="bg-gradient-to-br from-gray-900 to-black border border-red-900/50 rounded-lg p-6 max-w-4xl w-full my-8">
            <div className="flex items-center justify-between mb-6">
              <h3 className="text-2xl font-bold text-white">
                {editingNotification ? `Edit ${editingNotification.name}` : 'Add Notification'}
              </h3>
              <button
                onClick={handleCancelEdit}
                className="p-2 text-gray-400 hover:text-white hover:bg-gray-800 rounded transition-colors"
              >
                <XMarkIcon className="w-6 h-6" />
              </button>
            </div>

            {!selectedTemplate && !editingNotification ? (
              <>
                <p className="text-gray-400 mb-6">Select a notification service to configure</p>
                <div className="grid grid-cols-1 md:grid-cols-2 gap-3 max-h-96 overflow-y-auto">
                  {notificationTemplates.map((template) => (
                    <button
                      key={template.implementation}
                      onClick={() => handleSelectTemplate(template)}
                      className="flex items-start p-4 bg-black/30 border border-gray-800 hover:border-red-600 rounded-lg transition-all text-left group"
                    >
                      <div className="text-3xl mr-4">{template.icon}</div>
                      <div className="flex-1">
                        <h4 className="text-white font-semibold mb-1">{template.name}</h4>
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
                      placeholder="My Notification"
                    />
                  </div>

                  <label className="flex items-center space-x-3 cursor-pointer">
                    <input
                      type="checkbox"
                      checked={formData.enabled || false}
                      onChange={(e) => handleFormChange('enabled', e.target.checked)}
                      className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                    />
                    <span className="text-sm font-medium text-gray-300">Enable this notification</span>
                  </label>

                  {/* Connection Settings */}
                  <div className="space-y-4">
                    <h4 className="text-lg font-semibold text-white">Connection</h4>

                    {selectedTemplate?.fields.includes('webhook') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Webhook URL *</label>
                        <input
                          type="url"
                          value={formData.webhook || ''}
                          onChange={(e) => handleFormChange('webhook', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="https://discord.com/api/webhooks/..."
                        />
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('username') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Username</label>
                        <input
                          type="text"
                          value={formData.username || ''}
                          onChange={(e) => handleFormChange('username', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder=""
                        />
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('method') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Method</label>
                        <select
                          value={formData.method || 'POST'}
                          onChange={(e) => handleFormChange('method', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                        >
                          <option value="POST">POST</option>
                          <option value="PUT">PUT</option>
                        </select>
                        <p className="text-xs text-gray-500 mt-1">Which HTTP method to use to submit to the Webservice</p>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('password') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Password</label>
                        <input
                          type="password"
                          value={formData.password || ''}
                          onChange={(e) => handleFormChange('password', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder=""
                        />
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('headers') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Headers</label>
                        {(() => {
                          // Parse headers: stored as array of [key, value] pairs to preserve empty rows
                          // On save, the configJson serialization handles it; backend parses as object
                          let headerPairs: { key: string; value: string }[] = [];
                          try {
                            const raw = formData.headers;
                            if (raw) {
                              const parsed = JSON.parse(raw);
                              if (Array.isArray(parsed)) {
                                headerPairs = parsed.map((p: any) => ({ key: p.key || '', value: p.value || '' }));
                              } else {
                                headerPairs = Object.entries(parsed).map(([k, v]) => ({ key: k, value: String(v) }));
                              }
                            }
                          } catch { /* ignore parse errors */ }
                          if (headerPairs.length === 0) headerPairs.push({ key: '', value: '' });

                          const updateHeaders = (pairs: { key: string; value: string }[]) => {
                            // Store as object (only non-empty keys) for backend compatibility
                            const obj: Record<string, string> = {};
                            pairs.forEach(p => { if (p.key.trim()) obj[p.key.trim()] = p.value; });
                            // But also store the raw pairs array so empty rows persist in the UI
                            // Use a wrapper format the backend can parse
                            handleFormChange('headers', JSON.stringify(obj));
                            // Store raw pairs separately for UI state
                            handleFormChange('_headerPairs', JSON.stringify(pairs));
                          };

                          // Prefer raw pairs from UI state if available
                          let displayPairs = headerPairs;
                          try {
                            const rawPairs = (formData as any)._headerPairs;
                            if (rawPairs) {
                              displayPairs = JSON.parse(rawPairs);
                            }
                          } catch { /* use headerPairs */ }
                          if (displayPairs.length === 0) displayPairs = [{ key: '', value: '' }];

                          return (
                            <div className="space-y-2">
                              {displayPairs.map((pair: { key: string; value: string }, idx: number) => (
                                <div key={idx} className="flex gap-2">
                                  <input
                                    type="text"
                                    value={pair.key}
                                    onChange={(e) => {
                                      const updated = [...displayPairs];
                                      updated[idx] = { ...updated[idx], key: e.target.value };
                                      updateHeaders(updated);
                                    }}
                                    className="flex-1 px-3 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600 text-sm"
                                    placeholder="Key"
                                  />
                                  <input
                                    type="password"
                                    value={pair.value}
                                    onChange={(e) => {
                                      const updated = [...displayPairs];
                                      updated[idx] = { ...updated[idx], value: e.target.value };
                                      updateHeaders(updated);
                                    }}
                                    className="flex-1 px-3 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600 text-sm"
                                    placeholder="Value"
                                  />
                                  <button
                                    type="button"
                                    onClick={() => {
                                      const updated = displayPairs.filter((_: any, i: number) => i !== idx);
                                      updateHeaders(updated.length > 0 ? updated : [{ key: '', value: '' }]);
                                    }}
                                    className="px-2 py-2 text-gray-400 hover:text-red-400 transition-colors"
                                  >
                                    <XMarkIcon className="w-4 h-4" />
                                  </button>
                                </div>
                              ))}
                              <button
                                type="button"
                                onClick={() => {
                                  const updated = [...displayPairs, { key: '', value: '' }];
                                  updateHeaders(updated);
                                }}
                                className="text-sm text-blue-400 hover:text-blue-300"
                              >
                                + Add Header
                              </button>
                            </div>
                          );
                        })()}
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('token') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Bot Token *</label>
                        <input
                          type="password"
                          value={formData.token || ''}
                          onChange={(e) => handleFormChange('token', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="Your bot token"
                        />
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('chatId') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Chat ID *</label>
                        <input
                          type="text"
                          value={formData.chatId || ''}
                          onChange={(e) => handleFormChange('chatId', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="123456789"
                        />
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('serverUrl') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Apprise Server URL *</label>
                        <input
                          type="text"
                          value={formData.serverUrl || ''}
                          onChange={(e) => handleFormChange('serverUrl', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="http://apprise:8000"
                        />
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('configKey') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Configuration Key</label>
                        <input
                          type="text"
                          value={formData.configKey || ''}
                          onChange={(e) => handleFormChange('configKey', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="Optional stored-config key on the Apprise server"
                        />
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('appriseUrls') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Notification URLs</label>
                        <input
                          type="text"
                          value={formData.appriseUrls || ''}
                          onChange={(e) => handleFormChange('appriseUrls', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="discord://webhook_id/token, mailto://user:pass@host (optional with a config key)"
                        />
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('ntfyServerUrl') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">ntfy Server URL</label>
                        <input
                          type="text"
                          value={formData.ntfyServerUrl || ''}
                          onChange={(e) => handleFormChange('ntfyServerUrl', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="https://ntfy.sh"
                        />
                        <p className="text-xs text-gray-500 mt-1">Leave empty for ntfy.sh, or point at your self-hosted server</p>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('ntfyTopic') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Topic *</label>
                        <input
                          type="text"
                          value={formData.ntfyTopic || ''}
                          onChange={(e) => handleFormChange('ntfyTopic', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="sportarr"
                        />
                        <p className="text-xs text-gray-500 mt-1">Anyone who knows the topic name can subscribe on a public server, so treat it like a password</p>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('ntfyAccessToken') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Access Token</label>
                        <input
                          type="password"
                          value={formData.ntfyAccessToken || ''}
                          onChange={(e) => handleFormChange('ntfyAccessToken', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="tk_..."
                        />
                        <p className="text-xs text-gray-500 mt-1">Optional. Takes precedence over username/password when both are set</p>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('ntfyPriority') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Priority</label>
                        <select
                          value={formData.ntfyPriority || ''}
                          onChange={(e) => handleFormChange('ntfyPriority', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                        >
                          <option value="">Server default</option>
                          <option value="5">Max (urgent)</option>
                          <option value="4">High</option>
                          <option value="3">Default</option>
                          <option value="2">Low</option>
                          <option value="1">Min</option>
                        </select>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('ntfyTags') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Tags</label>
                        <input
                          type="text"
                          value={formData.ntfyTags || ''}
                          onChange={(e) => handleFormChange('ntfyTags', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="trophy,tv"
                        />
                        <p className="text-xs text-gray-500 mt-1">Optional comma-separated ntfy tags; emoji shortcodes become icons</p>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('ntfyClickUrl') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Click URL</label>
                        <input
                          type="text"
                          value={formData.ntfyClickUrl || ''}
                          onChange={(e) => handleFormChange('ntfyClickUrl', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="https://sportarr.example.com/activity"
                        />
                        <p className="text-xs text-gray-500 mt-1">Optional URL opened when tapping the notification</p>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('gotifyServerUrl') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Server URL *</label>
                        <input
                          type="text"
                          value={formData.gotifyServerUrl || ''}
                          onChange={(e) => handleFormChange('gotifyServerUrl', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="https://gotify.example.com"
                        />
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('gotifyAppToken') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">App Token *</label>
                        <input
                          type="password"
                          value={formData.gotifyAppToken || ''}
                          onChange={(e) => handleFormChange('gotifyAppToken', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                        />
                        <p className="text-xs text-gray-500 mt-1">Created under Apps in your Gotify server</p>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('gotifyPriority') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Priority</label>
                        <input
                          type="number"
                          min={0}
                          max={10}
                          value={formData.gotifyPriority ?? 5}
                          onChange={(e) => handleFormChange('gotifyPriority', parseInt(e.target.value))}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                        />
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('joinApiKey') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">API Key *</label>
                        <input
                          type="password"
                          value={formData.joinApiKey || ''}
                          onChange={(e) => handleFormChange('joinApiKey', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                        />
                        <p className="text-xs text-gray-500 mt-1">From the Join app's API settings</p>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('joinDeviceId') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Device ID</label>
                        <input
                          type="text"
                          value={formData.joinDeviceId || ''}
                          onChange={(e) => handleFormChange('joinDeviceId', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                        />
                        <p className="text-xs text-gray-500 mt-1">Leave blank to send to all of your devices</p>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('mattermostWebhook') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Webhook URL *</label>
                        <input
                          type="text"
                          value={formData.mattermostWebhook || ''}
                          onChange={(e) => handleFormChange('mattermostWebhook', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="https://mattermost.example.com/hooks/xxxxxxxx"
                        />
                        <p className="text-xs text-gray-500 mt-1">Incoming webhook URL from your Mattermost integration settings</p>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('pushbulletApiKey') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">API Key *</label>
                        <input
                          type="password"
                          value={formData.pushbulletApiKey || ''}
                          onChange={(e) => handleFormChange('pushbulletApiKey', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                        />
                        <p className="text-xs text-gray-500 mt-1">Access Token from your Pushbullet account settings</p>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('pushbulletDeviceIden') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Device</label>
                        <input
                          type="text"
                          value={formData.pushbulletDeviceIden || ''}
                          onChange={(e) => handleFormChange('pushbulletDeviceIden', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                        />
                        <p className="text-xs text-gray-500 mt-1">Optional device_iden to target one device. Leave blank to push to all devices.</p>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('simplePushApiKey') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">API Key *</label>
                        <input
                          type="password"
                          value={formData.simplePushApiKey || ''}
                          onChange={(e) => handleFormChange('simplePushApiKey', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                        />
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('scriptPath') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Script Path *</label>
                        <input
                          type="text"
                          value={formData.scriptPath || ''}
                          onChange={(e) => handleFormChange('scriptPath', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="/config/scripts/on-event.sh"
                        />
                        <p className="text-xs text-gray-500 mt-1">
                          Details arrive as SPORTARR_EVENT_TYPE, SPORTARR_TITLE, SPORTARR_MESSAGE plus per-event SPORTARR_* variables
                        </p>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('arguments') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Arguments</label>
                        <input
                          type="text"
                          value={formData.arguments || ''}
                          onChange={(e) => handleFormChange('arguments', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="Optional space-separated arguments"
                        />
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('apiKey') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">API Key *</label>
                        <input
                          type="password"
                          value={formData.apiKey || ''}
                          onChange={(e) => handleFormChange('apiKey', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="Your API key"
                        />
                        {selectedTemplate?.implementation === 'Notifiarr' && (
                          <p className="mt-1 text-xs text-gray-500">
                            Use the Sportarr integration API key from your Notifiarr profile, not your account key.
                          </p>
                        )}
                      </div>
                    )}

                    {/* Pushover-specific fields */}
                    {selectedTemplate?.fields.includes('userKey') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">User Key *</label>
                        <input
                          type="text"
                          value={formData.userKey || ''}
                          onChange={(e) => handleFormChange('userKey', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="Your Pushover User Key (from pushover.net dashboard)"
                        />
                        <p className="text-xs text-gray-500 mt-1">Found on your Pushover dashboard at pushover.net</p>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('apiToken') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">API Token *</label>
                        <input
                          type="password"
                          value={formData.apiToken || ''}
                          onChange={(e) => handleFormChange('apiToken', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="Your Pushover Application API Token"
                        />
                        <p className="text-xs text-gray-500 mt-1">Create an application at pushover.net/apps to get an API token</p>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('devices') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Devices</label>
                        <input
                          type="text"
                          value={formData.devices || ''}
                          onChange={(e) => handleFormChange('devices', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="Leave empty for all devices, or comma-separate device names"
                        />
                        <p className="text-xs text-gray-500 mt-1">Optional: Target specific devices by name (comma-separated)</p>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('priority') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Priority</label>
                        <select
                          value={formData.priority ?? 0}
                          onChange={(e) => handleFormChange('priority', parseInt(e.target.value))}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                        >
                          <option value={-2}>Lowest (no sound/vibration)</option>
                          <option value={-1}>Low (quiet hours respected)</option>
                          <option value={0}>Normal</option>
                          <option value={1}>High (bypasses quiet hours)</option>
                          <option value={2}>Emergency (requires acknowledgment)</option>
                        </select>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('sound') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Sound</label>
                        <select
                          value={formData.sound || 'pushover'}
                          onChange={(e) => handleFormChange('sound', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                        >
                          <option value="pushover">Pushover (default)</option>
                          <option value="bike">Bike</option>
                          <option value="bugle">Bugle</option>
                          <option value="cashregister">Cash Register</option>
                          <option value="classical">Classical</option>
                          <option value="cosmic">Cosmic</option>
                          <option value="falling">Falling</option>
                          <option value="gamelan">Gamelan</option>
                          <option value="incoming">Incoming</option>
                          <option value="intermission">Intermission</option>
                          <option value="magic">Magic</option>
                          <option value="mechanical">Mechanical</option>
                          <option value="pianobar">Piano Bar</option>
                          <option value="siren">Siren</option>
                          <option value="spacealarm">Space Alarm</option>
                          <option value="tugboat">Tugboat</option>
                          <option value="alien">Alien Alarm (long)</option>
                          <option value="climb">Climb (long)</option>
                          <option value="persistent">Persistent (long)</option>
                          <option value="echo">Pushover Echo (long)</option>
                          <option value="updown">Up Down (long)</option>
                          <option value="vibrate">Vibrate Only</option>
                          <option value="none">None (silent)</option>
                        </select>
                      </div>
                    )}

                    {/* Emergency priority requires retry and expire */}
                    {selectedTemplate?.fields.includes('retry') && formData.priority === 2 && (
                      <div className="grid grid-cols-1 sm:grid-cols-2 gap-4">
                        <div>
                          <label className="block text-sm font-medium text-gray-300 mb-2">Retry (seconds) *</label>
                          <input
                            type="number"
                            value={formData.retry || 60}
                            onChange={(e) => handleFormChange('retry', parseInt(e.target.value))}
                            min={30}
                            className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                            placeholder="60"
                          />
                          <p className="text-xs text-gray-500 mt-1">How often to retry (min 30 seconds)</p>
                        </div>
                        <div>
                          <label className="block text-sm font-medium text-gray-300 mb-2">Expire (seconds) *</label>
                          <input
                            type="number"
                            value={formData.expire || 3600}
                            onChange={(e) => handleFormChange('expire', parseInt(e.target.value))}
                            max={10800}
                            className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                            placeholder="3600"
                          />
                          <p className="text-xs text-gray-500 mt-1">Stop retrying after (max 3 hours)</p>
                        </div>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('server') && (
                      <div className="grid grid-cols-1 sm:grid-cols-3 gap-4">
                        <div className="col-span-2">
                          <label className="block text-sm font-medium text-gray-300 mb-2">SMTP Server *</label>
                          <input
                            type="text"
                            value={formData.server || ''}
                            onChange={(e) => handleFormChange('server', e.target.value)}
                            className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                            placeholder="smtp.gmail.com"
                          />
                        </div>

                        <div>
                          <label className="block text-sm font-medium text-gray-300 mb-2">Port *</label>
                          <input
                            type="number"
                            value={formData.port || ''}
                            onChange={(e) => handleFormChange('port', parseInt(e.target.value))}
                            className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                            placeholder="587"
                          />
                        </div>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('from') && (
                      <div className="grid grid-cols-1 sm:grid-cols-2 gap-4">
                        <div>
                          <label className="block text-sm font-medium text-gray-300 mb-2">From *</label>
                          <input
                            type="email"
                            value={formData.from || ''}
                            onChange={(e) => handleFormChange('from', e.target.value)}
                            className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                            placeholder="sportarr@example.com"
                          />
                        </div>

                        <div>
                          <label className="block text-sm font-medium text-gray-300 mb-2">To *</label>
                          <input
                            type="email"
                            value={formData.to || ''}
                            onChange={(e) => handleFormChange('to', e.target.value)}
                            className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                            placeholder="you@example.com"
                          />
                        </div>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('channel') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Channel</label>
                        <input
                          type="text"
                          value={formData.channel || ''}
                          onChange={(e) => handleFormChange('channel', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder="#general"
                        />
                      </div>
                    )}

                    {/* Media Server Fields (Plex, Jellyfin, Emby, Kodi) */}
                    {selectedTemplate?.fields.includes('host') && (
                      <div>
                        <label className="block text-sm font-medium text-gray-300 mb-2">Host *</label>
                        <input
                          type="text"
                          value={formData.host || ''}
                          onChange={(e) => handleFormChange('host', e.target.value)}
                          className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          placeholder={
                            selectedTemplate?.implementation === 'Plex' ? 'http://localhost:32400'
                            : selectedTemplate?.implementation === 'Kodi' ? 'localhost or 192.168.1.50'
                            : 'http://localhost:8096'
                          }
                        />
                        <p className="text-xs text-gray-500 mt-1">
                          {selectedTemplate?.implementation === 'Plex'
                            ? 'Plex server URL (usually http://localhost:32400 or your server IP)'
                            : selectedTemplate?.implementation === 'Kodi'
                            ? "Kodi's hostname or IP address, without a scheme or port (those are set below)."
                            : `${selectedTemplate?.implementation} server URL (usually http://localhost:8096)`
                          }
                        </p>
                      </div>
                    )}

                    {selectedTemplate?.implementation === 'Kodi' && (
                      <div className="space-y-4">
                        <div className="grid grid-cols-1 sm:grid-cols-2 gap-4">
                          <div>
                            <label className="block text-sm font-medium text-gray-300 mb-2">Port</label>
                            <input
                              type="number"
                              value={formData.kodiPort ?? 8080}
                              onChange={(e) => handleFormChange('kodiPort', parseInt(e.target.value))}
                              className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                              placeholder="8080"
                            />
                          </div>
                          <div>
                            <label className="block text-sm font-medium text-gray-300 mb-2">URL Base</label>
                            <input
                              type="text"
                              value={formData.kodiUrlBase ?? '/jsonrpc'}
                              onChange={(e) => handleFormChange('kodiUrlBase', e.target.value)}
                              className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                              placeholder="/jsonrpc"
                            />
                          </div>
                        </div>
                        <p className="text-xs text-gray-500 -mt-2">
                          In Kodi, go to Settings &gt; Services &gt; Control and turn on "Allow remote control via HTTP" - otherwise Kodi won't respond here.
                        </p>

                        <div>
                          <label className="block text-sm font-medium text-gray-300 mb-2">Notification Display Time (seconds)</label>
                          <input
                            type="number"
                            min={2}
                            value={formData.displayTime ?? 5}
                            onChange={(e) => handleFormChange('displayTime', parseInt(e.target.value))}
                            className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                          />
                        </div>

                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.useSsl ?? false}
                            onChange={(e) => handleFormChange('useSsl', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <div>
                            <span className="text-sm font-medium text-gray-300">Use SSL</span>
                            <p className="text-xs text-gray-500">Kodi's built-in webserver rarely speaks HTTPS directly - only enable this if something is proxying it.</p>
                          </div>
                        </label>

                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.notify ?? true}
                            onChange={(e) => handleFormChange('notify', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <div>
                            <span className="text-sm font-medium text-gray-300">GUI Notification</span>
                            <p className="text-xs text-gray-500">Show a popup on screen in Kodi</p>
                          </div>
                        </label>

                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.updateLibrary ?? true}
                            onChange={(e) => handleFormChange('updateLibrary', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <div>
                            <span className="text-sm font-medium text-gray-300">Update Library</span>
                            <p className="text-xs text-gray-500">Scan the affected folder in Kodi when files are imported</p>
                          </div>
                        </label>

                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.cleanLibrary ?? false}
                            onChange={(e) => handleFormChange('cleanLibrary', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <div>
                            <span className="text-sm font-medium text-gray-300">Clean Library</span>
                            <p className="text-xs text-gray-500">Kodi has no way to clean just one folder - this always sweeps your whole library, so it can be slow</p>
                          </div>
                        </label>

                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.alwaysUpdate ?? false}
                            onChange={(e) => handleFormChange('alwaysUpdate', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <div>
                            <span className="text-sm font-medium text-gray-300">Always Update</span>
                            <p className="text-xs text-gray-500">By default Sportarr skips the scan/clean while something is playing in Kodi - turn this on to update anyway</p>
                          </div>
                        </label>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('updateLibrary') && (
                      <div className="space-y-4">
                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.updateLibrary ?? true}
                            onChange={(e) => handleFormChange('updateLibrary', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <div>
                            <span className="text-sm font-medium text-gray-300">Update Library</span>
                            <p className="text-xs text-gray-500">Trigger library refresh when files are imported</p>
                          </div>
                        </label>

                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.usePartialScan ?? true}
                            onChange={(e) => handleFormChange('usePartialScan', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <div>
                            <span className="text-sm font-medium text-gray-300">Use Partial Scan</span>
                            <p className="text-xs text-gray-500">Only scan the specific folder (faster). Disable to scan entire library.</p>
                          </div>
                        </label>
                      </div>
                    )}

                    {selectedTemplate?.fields.includes('pathMapFrom') && (
                      <div className="space-y-3">
                        <p className="text-xs text-gray-400">
                          Path mapping (optional). Only needed when {selectedTemplate?.implementation} sees your
                          media at a different path than Sportarr does (e.g. different Docker volume mounts).
                          Leave both empty when the paths match.
                        </p>
                        <div>
                          <label className="block text-sm font-medium text-gray-300 mb-2">Path Map From (Sportarr path)</label>
                          <input
                            type="text"
                            value={formData.pathMapFrom || ''}
                            onChange={(e) => handleFormChange('pathMapFrom', e.target.value)}
                            className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                            placeholder="/Data/Media/Sports"
                          />
                          <p className="text-xs text-gray-500 mt-1">The library path as Sportarr sees it (where it imports files).</p>
                        </div>
                        <div>
                          <label className="block text-sm font-medium text-gray-300 mb-2">Path Map To ({selectedTemplate?.implementation} path)</label>
                          <input
                            type="text"
                            value={formData.pathMapTo || ''}
                            onChange={(e) => handleFormChange('pathMapTo', e.target.value)}
                            className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                            placeholder="/media/Sports"
                          />
                          <p className="text-xs text-gray-500 mt-1">The same library path as {selectedTemplate?.implementation} sees it.</p>
                        </div>
                      </div>
                    )}
                  </div>

                  {/* Triggers */}
                  <div className="space-y-4">
                    <h4 className="text-lg font-semibold text-white">Notification Triggers</h4>

                    <div className="grid grid-cols-1 sm:grid-cols-2 gap-3">
                      <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                        <input
                          type="checkbox"
                          checked={formData.onGrab || false}
                          onChange={(e) => handleFormChange('onGrab', e.target.checked)}
                          className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                        />
                        <span className="text-sm font-medium text-gray-300">On Grab</span>
                      </label>

                      <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                        <input
                          type="checkbox"
                          checked={formData.onDownload || false}
                          onChange={(e) => handleFormChange('onDownload', e.target.checked)}
                          className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                        />
                        <span className="text-sm font-medium text-gray-300">On File Import</span>
                      </label>

                      <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                        <input
                          type="checkbox"
                          checked={formData.onUpgrade || false}
                          onChange={(e) => handleFormChange('onUpgrade', e.target.checked)}
                          className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                        />
                        <span className="text-sm font-medium text-gray-300">On Upgrade</span>
                      </label>

                      {selectedTemplate?.fields.includes('onRename') && (
                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.onRename || false}
                            onChange={(e) => handleFormChange('onRename', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <span className="text-sm font-medium text-gray-300">On Rename</span>
                        </label>
                      )}

                      <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                        <input
                          type="checkbox"
                          checked={formData.onHealthIssue || false}
                          onChange={(e) => handleFormChange('onHealthIssue', e.target.checked)}
                          className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                        />
                        <span className="text-sm font-medium text-gray-300">On Health Issue</span>
                      </label>

                      <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                        <input
                          type="checkbox"
                          checked={formData.onApplicationUpdate || false}
                          onChange={(e) => handleFormChange('onApplicationUpdate', e.target.checked)}
                          className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                        />
                        <span className="text-sm font-medium text-gray-300">On App Update</span>
                      </label>

                      {selectedTemplate?.fields.includes('onRecordingStarted') && (
                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.onRecordingStarted || false}
                            onChange={(e) => handleFormChange('onRecordingStarted', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <span className="text-sm font-medium text-gray-300">On Recording Started</span>
                        </label>
                      )}

                      {selectedTemplate?.fields.includes('onRecordingCompleted') && (
                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.onRecordingCompleted || false}
                            onChange={(e) => handleFormChange('onRecordingCompleted', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <span className="text-sm font-medium text-gray-300">On Recording Complete</span>
                        </label>
                      )}

                      {selectedTemplate?.fields.includes('onRecordingFailed') && (
                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.onRecordingFailed || false}
                            onChange={(e) => handleFormChange('onRecordingFailed', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <span className="text-sm font-medium text-gray-300">On Recording Failed</span>
                        </label>
                      )}

                      {selectedTemplate?.fields.includes('onEventUnrecorded') && (
                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.onEventUnrecorded || false}
                            onChange={(e) => handleFormChange('onEventUnrecorded', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <span className="text-sm font-medium text-gray-300">On Event Unrecorded</span>
                        </label>
                      )}

                      {selectedTemplate?.fields.includes('onEpgSyncCompleted') && (
                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.onEpgSyncCompleted || false}
                            onChange={(e) => handleFormChange('onEpgSyncCompleted', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <span className="text-sm font-medium text-gray-300">On EPG Sync Complete</span>
                        </label>
                      )}

                      {selectedTemplate?.fields.includes('onEventAdded') && (
                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.onEventAdded || false}
                            onChange={(e) => handleFormChange('onEventAdded', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <span className="text-sm font-medium text-gray-300">On Event Added</span>
                        </label>
                      )}

                      {selectedTemplate?.fields.includes('onEventDelete') && (
                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.onEventDelete || false}
                            onChange={(e) => handleFormChange('onEventDelete', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <span className="text-sm font-medium text-gray-300">On Event Delete</span>
                        </label>
                      )}

                      {selectedTemplate?.fields.includes('onEventFileDelete') && (
                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.onEventFileDelete || false}
                            onChange={(e) => handleFormChange('onEventFileDelete', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <span className="text-sm font-medium text-gray-300">On Event File Delete</span>
                        </label>
                      )}

                      {selectedTemplate?.fields.includes('onEventFileDeleteForUpgrade') && (
                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.onEventFileDeleteForUpgrade || false}
                            onChange={(e) => handleFormChange('onEventFileDeleteForUpgrade', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <span className="text-sm font-medium text-gray-300">On Event File Delete For Upgrade</span>
                        </label>
                      )}

                      {selectedTemplate?.fields.includes('onHealthRestored') && (
                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.onHealthRestored || false}
                            onChange={(e) => handleFormChange('onHealthRestored', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <span className="text-sm font-medium text-gray-300">On Health Restored</span>
                        </label>
                      )}

                      {selectedTemplate?.fields.includes('onManualInteractionRequired') && (
                        <label className="flex items-center space-x-3 cursor-pointer p-3 bg-black/30 rounded-lg hover:bg-black/50 transition-colors">
                          <input
                            type="checkbox"
                            checked={formData.onManualInteractionRequired || false}
                            onChange={(e) => handleFormChange('onManualInteractionRequired', e.target.checked)}
                            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                          />
                          <span className="text-sm font-medium text-gray-300">On Manual Interaction Required</span>
                        </label>
                      )}
                    </div>
                  </div>
                </div>

                {/* Tags */}
                <div className="space-y-4 mt-6">
                  <h4 className="text-lg font-semibold text-white">Tags</h4>
                  <TagSelector
                    selectedTags={formData.tags || []}
                    onChange={(tags) => setFormData(prev => ({...prev, tags}))}
                    label=""
                    helpText="Only send notifications for leagues with matching tags (empty = all leagues)"
                  />
                </div>

                {/* Test Result */}
                {testResult && (
                  <div className={`mt-4 p-3 rounded-lg ${testResult.success ? 'bg-green-900/30 border border-green-700 text-green-400' : 'bg-red-900/30 border border-red-700 text-red-400'}`}>
                    <div className="flex items-center">
                      {testResult.success ? (
                        <CheckCircleIcon className="w-5 h-5 mr-2" />
                      ) : (
                        <XMarkIcon className="w-5 h-5 mr-2" />
                      )}
                      <span>{testResult.message}</span>
                    </div>
                  </div>
                )}

                <div className="mt-6 pt-6 border-t border-gray-800 flex items-center justify-end space-x-3">
                  <button
                    onClick={handleCancelEdit}
                    className="px-4 py-2 bg-gray-800 hover:bg-gray-700 text-white rounded-lg transition-colors"
                  >
                    Cancel
                  </button>
                  <button
                    onClick={() => handleTestNotification(formData as Notification, true)}
                    disabled={testing}
                    className="px-4 py-2 bg-blue-600 hover:bg-blue-700 disabled:opacity-50 disabled:cursor-not-allowed text-white rounded-lg transition-colors flex items-center"
                  >
                    {testing ? (
                      <>
                        <svg className="animate-spin -ml-1 mr-2 h-4 w-4 text-white" xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24">
                          <circle className="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" strokeWidth="4"></circle>
                          <path className="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4zm2 5.291A7.962 7.962 0 014 12H0c0 3.042 1.135 5.824 3 7.938l3-2.647z"></path>
                        </svg>
                        Testing...
                      </>
                    ) : 'Test'}
                  </button>
                  <button
                    onClick={handleSaveNotification}
                    className="px-4 py-2 bg-red-600 hover:bg-red-700 text-white rounded-lg transition-colors"
                  >
                    Save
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
            <h3 className="text-2xl font-bold text-white mb-4">Delete Notification?</h3>
            <p className="text-gray-400 mb-6">
              Are you sure you want to delete this notification connection? This action cannot be undone.
            </p>
            <div className="flex items-center justify-end space-x-3">
              <button
                onClick={() => setShowDeleteConfirm(null)}
                className="px-4 py-2 bg-gray-800 hover:bg-gray-700 text-white rounded-lg transition-colors"
              >
                Cancel
              </button>
              <button
                onClick={() => handleDeleteNotification(showDeleteConfirm)}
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

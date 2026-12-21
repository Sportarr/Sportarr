import { useState, useEffect, useRef } from 'react';
import { useNavigate } from 'react-router-dom';
import { ServerIcon, ShieldCheckIcon, FolderArrowDownIcon, ArrowPathIcon, ChartBarIcon, DocumentDuplicateIcon, CheckIcon, TvIcon, ArrowDownTrayIcon, LinkIcon, ClipboardDocumentIcon } from '@heroicons/react/24/outline';
import { toast } from 'sonner';
import { apiGet, apiPost, apiPut, apiDelete } from '../../utils/api';
import { runSettingsSave } from '../../hooks/useSettings';
import SettingsHeader from '../../components/SettingsHeader';
import { useUnsavedChanges } from '../../hooks/useUnsavedChanges';
import {
  DOCKER_UPDATE_TEXT,
  SCRIPT_UPDATE_TEXT,
  installBlockReason,
  isCancelled,
  isNewFailure,
  lastResultText,
  updateView,
  type UpdateStatus,
} from './updateMechanismPresentation';

interface GeneralSettingsProps {
  showAdvanced?: boolean;
}

// Settings interfaces matching backend models
interface HostSettings {
  bindAddress: string;
  port: number;
  urlBase: string;
  instanceName: string;
  launchBrowser: boolean;
  enableSsl: boolean;
  sslPort: number;
  sslCertPath: string;
  sslCertPassword: string;
}

interface SecuritySettings {
  authenticationMethod: string;
  authenticationRequired: string;
  username: string;
  password: string;
  apiKey: string;
  certificateValidation: string;
  trustedProxies?: string;
}

interface ProxySettings {
  useProxy: boolean;
  proxyType: string;
  proxyHostname: string;
  proxyPort: number;
  proxyUsername: string;
  proxyPassword: string;
  proxyBypassFilter: string;
  proxyBypassLocalAddresses: boolean;
}

interface LoggingSettings {
  logLevel: string;
}

interface AnalyticsSettings {
  sendAnonymousUsageData: boolean;
}

interface BackupSettings {
  backupFolder: string;
  backupInterval: number;
  backupRetention: number;
}

// Only branch and automaticUpdates are settings. The server finds the rest
// and ignores them on a save. v4.1.12 called the tick "automatic", and the
// server ignores that name, so this page must not send it.
interface UpdateSettings {
  branch: string;
  automaticUpdates: boolean;
  mechanism: string;
  automaticAvailable: boolean;
  automaticUnavailableReason: string | null;
  scriptPath: string | null;
}

const UPDATE_POLL_INTERVAL_MS = 3000;
const UPDATE_WAIT_LIMIT_MS = 20 * 60 * 1000;

export default function GeneralSettings({ showAdvanced = false }: GeneralSettingsProps) {
  const navigate = useNavigate();
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const [apiKeyCopied, setApiKeyCopied] = useState(false);
  const [peerNote, setPeerNote] = useState<string | null>(null);
  const [loadFailed, setLoadFailed] = useState(false);
  const [hasUnsavedChanges, setHasUnsavedChanges] = useState(false);

  // Track initial values to detect changes
  const initialValues = useRef<any>(null);

  // Use unsaved changes hook
  const { blockNavigation } = useUnsavedChanges(hasUnsavedChanges);

  // Host Settings
  const [hostSettings, setHostSettings] = useState<HostSettings>({
    bindAddress: '*',
    port: 1867,
    urlBase: '',
    instanceName: 'Sportarr',
    launchBrowser: false,
    enableSsl: false,
    sslPort: 1868,
    sslCertPath: '',
    sslCertPassword: '',
  });

  // Security Settings
  const [securitySettings, setSecuritySettings] = useState<SecuritySettings>({
    authenticationMethod: 'none',
    authenticationRequired: 'disabledforlocaladdresses',
    username: '',
    password: '',
    apiKey: '',
    certificateValidation: 'enabled',
    trustedProxies: '',
  });

  // Proxy Settings
  const [proxySettings, setProxySettings] = useState<ProxySettings>({
    useProxy: false,
    proxyType: 'http',
    proxyHostname: '',
    proxyPort: 8080,
    proxyUsername: '',
    proxyPassword: '',
    proxyBypassFilter: '',
    proxyBypassLocalAddresses: true,
  });

  // Logging Settings
  const [loggingSettings, setLoggingSettings] = useState<LoggingSettings>({
    logLevel: 'info',
  });

  // Analytics Settings
  const [analyticsSettings, setAnalyticsSettings] = useState<AnalyticsSettings>({
    sendAnonymousUsageData: true,
  });

  // Backup Settings
  const [backupSettings, setBackupSettings] = useState<BackupSettings>({
    backupFolder: '',
    backupInterval: 7,
    backupRetention: 28,
  });

  // Update Settings
  const [updateSettings, setUpdateSettings] = useState<UpdateSettings>({
    branch: 'main',
    automaticUpdates: false,
    mechanism: 'docker',
    automaticAvailable: false,
    automaticUnavailableReason: null,
    scriptPath: null,
  });
  // The tick as the server stored it. A blocked install compares with it.
  const [savedAutomaticUpdates, setSavedAutomaticUpdates] = useState(false);

  // Version and built-in update state from the server
  const [updateStatus, setUpdateStatus] = useState<UpdateStatus | null>(null);
  const [installingUpdate, setInstallingUpdate] = useState(false);
  const [installError, setInstallError] = useState<string | null>(null);
  const updatePollTimer = useRef<number | null>(null);

  useEffect(() => () => {
    if (updatePollTimer.current !== null) window.clearInterval(updatePollTimer.current);
  }, []);

  const loadUpdateStatus = async () => {
    try {
      const response = await apiGet('/api/update/status');
      if (response.ok) {
        setUpdateStatus(await response.json());
      }
    } catch (error) {
      console.error('Failed to load update status:', error);
    }
  };

  const installUpdate = async () => {
    setInstallingUpdate(true);
    setInstallError(null);
    try {
      const response = await apiPost('/api/update/install', {});
      const data = await response.json().catch(() => ({}));
      if (response.ok) {
        toast.success('Installing Update', { description: data.message, duration: 10000 });
        if (updateStatus) {
          waitForNewVersion(updateStatus.currentVersion, updateStatus.lastResult?.time ?? null);
        }
      } else {
        setInstallError(data.error || 'The update could not be installed.');
        setInstallingUpdate(false);
        loadUpdateStatus();
      }
    } catch (error) {
      console.error('Failed to install update:', error);
      setInstallError('The update could not be installed.');
      setInstallingUpdate(false);
    }
  };

  // Sportarr restarts during the update. Ask for the version until it
  // changes, then load the page again so it uses the new version.
  const waitForNewVersion = (oldVersion: string, failureTimeBefore: string | null) => {
    const startedAt = Date.now();
    if (updatePollTimer.current !== null) window.clearInterval(updatePollTimer.current);
    const timer = window.setInterval(async () => {
      if (Date.now() - startedAt > UPDATE_WAIT_LIMIT_MS) {
        window.clearInterval(timer);
        setInstallingUpdate(false);
        setInstallError('Sportarr did not come back with a new version. Check the health page and logs/update.log.');
        return;
      }
      try {
        const response = await apiGet('/api/update/status');
        if (!response.ok) return;
        const status: UpdateStatus = await response.json();
        if (status.currentVersion !== oldVersion) {
          window.clearInterval(timer);
          window.location.reload();
          return;
        }
        // A rollback brings back the old version with a new failure.
        if (isNewFailure(status, failureTimeBefore) && status.lastResult) {
          window.clearInterval(timer);
          setUpdateStatus(status);
          setInstallingUpdate(false);
          setInstallError(null);
        }
      } catch {
        // Sportarr is restarting.
      }
    }, UPDATE_POLL_INTERVAL_MS);
    updatePollTimer.current = timer;
  };

  // Load settings from API on mount
  useEffect(() => {
    loadSettings();
    loadUpdateStatus();
  }, []);

  // Detect changes by comparing current values with initial values
  useEffect(() => {
    if (!initialValues.current) return;

    const currentSettings = {
      host: hostSettings,
      security: securitySettings,
      proxy: proxySettings,
      logging: loggingSettings,
      analytics: analyticsSettings,
      backup: backupSettings,
      update: updateSettings,
    };

    const hasChanges = JSON.stringify(currentSettings) !== JSON.stringify(initialValues.current);
    setHasUnsavedChanges(hasChanges);
  }, [hostSettings, securitySettings, proxySettings, loggingSettings, analyticsSettings, backupSettings, updateSettings]);

  // A failed load leaves every field on its hardcoded default, which for
  // security means authentication off and a blank API key. Saving that would
  // overwrite a working configuration, so a failure is recorded and Save is
  // held until the real values arrive.
  const loadSettings = async () => {
    setLoadFailed(false);
    try {
      const response = await apiGet('/api/settings');
      if (!response.ok) {
        setLoadFailed(true);
        return;
      }
      {
        const data = await response.json();

        const loadedSettings = {
          host: data.hostSettings ? JSON.parse(data.hostSettings) : null,
          security: data.securitySettings ? JSON.parse(data.securitySettings) : null,
          proxy: data.proxySettings ? JSON.parse(data.proxySettings) : null,
          logging: data.loggingSettings ? JSON.parse(data.loggingSettings) : null,
          analytics: data.analyticsSettings ? JSON.parse(data.analyticsSettings) : null,
          backup: data.backupSettings ? JSON.parse(data.backupSettings) : null,
          update: data.updateSettings ? JSON.parse(data.updateSettings) : null,
        };
        // Parse each settings category from JSON
        if (loadedSettings.host) {
          setHostSettings(loadedSettings.host);
        }
        if (loadedSettings.security) {
          setSecuritySettings(loadedSettings.security);
        }
        if (loadedSettings.proxy) {
          setProxySettings(loadedSettings.proxy);
        }
        if (loadedSettings.logging) {
          setLoggingSettings(loadedSettings.logging);
        }
        if (loadedSettings.analytics) {
          setAnalyticsSettings(loadedSettings.analytics);
        }
        if (loadedSettings.backup) {
          setBackupSettings(loadedSettings.backup);
        }
        if (loadedSettings.update) {
          setUpdateSettings(loadedSettings.update);
          setSavedAutomaticUpdates(loadedSettings.update.automaticUpdates === true);
        }

        // Store initial values for change detection
        initialValues.current = loadedSettings;
        setHasUnsavedChanges(false);
      }
    } catch (error) {
      console.error('Failed to load settings:', error);
      setLoadFailed(true);
    } finally {
      setLoading(false);
    }
  };

  const handleSave = async () => {
    // Nothing was ever loaded, so the form holds defaults, not the user's
    // settings. Writing them would disable authentication and clear the API
    // key.
    if (!initialValues.current) {
      toast.error('Settings Not Loaded', {
        description: 'Current settings could not be read. Reload the page before saving.',
      });
      return;
    }

    // Validate credentials when enabling Forms or Basic authentication
    if (securitySettings.authenticationMethod === 'forms' || securitySettings.authenticationMethod === 'basic') {
      // Check if this is a new auth setup (no existing credentials) or user is changing password
      const needsCredentials = !initialValues.current?.security?.username ||
                               initialValues.current?.security?.authenticationMethod === 'none' ||
                               initialValues.current?.security?.authenticationMethod === 'external';

      if (needsCredentials) {
        // First time enabling auth - require both username and password
        if (!securitySettings.username || securitySettings.username.trim().length === 0) {
          toast.error('Username Required', {
            description: 'Please enter a username before enabling authentication.',
          });
          return;
        }
        if (!securitySettings.password || securitySettings.password.trim().length < 6) {
          toast.error('Password Required', {
            description: 'Please enter a password (minimum 6 characters) before enabling authentication.',
          });
          return;
        }
      } else {
        // Existing auth - username is required, password is optional (to keep existing)
        if (!securitySettings.username || securitySettings.username.trim().length === 0) {
          toast.error('Username Required', {
            description: 'Username cannot be empty.',
          });
          return;
        }
        // If user entered a new password, validate minimum length
        if (securitySettings.password && securitySettings.password.trim().length > 0 && securitySettings.password.trim().length < 6) {
          toast.error('Password Too Short', {
            description: 'Password must be at least 6 characters.',
          });
          return;
        }
      }
    }

    setSaving(true);
    try {
      // Read and write inside the shared chain, so a save from another
      // settings page cannot slip between this read and this write and be
      // put back as it was.
      const saveResponse = await runSettingsSave(async () => {
        const response = await apiGet('/api/settings');
        if (!response.ok) throw new Error('Failed to fetch current settings');

        const currentSettings = await response.json();

        const updatedSettings = {
          ...currentSettings,
          hostSettings: JSON.stringify(hostSettings),
          securitySettings: JSON.stringify(securitySettings),
          proxySettings: JSON.stringify(proxySettings),
          loggingSettings: JSON.stringify(loggingSettings),
          analyticsSettings: JSON.stringify(analyticsSettings),
          backupSettings: JSON.stringify(backupSettings),
          updateSettings: JSON.stringify(updateSettings),
        };

        return apiPut('/api/settings', updatedSettings);
      });

      if (!saveResponse.ok) {
        // Handle validation errors from backend
        try {
          const errorData = await saveResponse.json();
          toast.error('Save Failed', {
            description: errorData.error || 'Failed to save settings.',
          });
        } catch {
          toast.error('Save Failed', {
            description: 'Failed to save settings. Please try again.',
          });
        }
        return;
      }

      // Reset unsaved changes flag after successful save
      setSavedAutomaticUpdates(updateSettings.automaticUpdates);
      initialValues.current = {
        host: hostSettings,
        security: securitySettings,
        proxy: proxySettings,
        logging: loggingSettings,
        analytics: analyticsSettings,
        backup: backupSettings,
        update: updateSettings,
      };
      setHasUnsavedChanges(false);
      loadUpdateStatus();

      toast.success('Settings Saved', {
        description: 'Your settings have been saved successfully.',
      });
    } catch (error) {
      console.error('Failed to save settings:', error);
      toast.error('Save Failed', {
        description: 'Failed to save settings. Please try again.',
      });
    } finally {
      setSaving(false);
    }
  };

  // Behind a reverse proxy the server sees the proxy, so its address is
  // the one to trust. A direct connection shows the browser's own address,
  // and trusting that would lock the browser out.
  const fillConnectionAddress = async () => {
    setPeerNote(null);
    try {
      const response = await apiGet('/api/settings/connection-peer');
      if (!response.ok) throw new Error('The address could not be read.');
      const { address, forwarded } = await response.json();
      if (!address) throw new Error('The address could not be read.');
      if (!forwarded) {
        setPeerNote('Open this page through your proxy, then try again.');
        return;
      }
      setSecuritySettings(prev => {
        const current = (prev.trustedProxies ?? '').trim();
        const entries = current.split(/[\s,;]+/).filter(Boolean);
        if (entries.includes(address)) return prev;
        return { ...prev, trustedProxies: current ? `${current}, ${address}` : address };
      });
    } catch (err) {
      toast.error('Address Not Read', {
        description: err instanceof Error ? err.message : 'The address could not be read.',
      });
    }
  };

  const copyApiKey = async () => {
    try {
      if (!securitySettings.apiKey) {
        console.error('No API key to copy');
        return;
      }

      // Try modern Clipboard API first (requires HTTPS or localhost)
      if (navigator.clipboard && navigator.clipboard.writeText) {
        try {
          await navigator.clipboard.writeText(securitySettings.apiKey);
          setApiKeyCopied(true);
          setTimeout(() => setApiKeyCopied(false), 2000);
          return;
        } catch (clipboardErr) {
          console.warn('Clipboard API failed, trying fallback:', clipboardErr);
        }
      }

      // Fallback to older method (works on HTTP)
      const textArea = document.createElement('textarea');
      textArea.value = securitySettings.apiKey;
      textArea.style.position = 'fixed';
      textArea.style.left = '-999999px';
      textArea.style.top = '-999999px';
      document.body.appendChild(textArea);
      textArea.focus();
      textArea.select();

      try {
        const successful = document.execCommand('copy');
        if (successful) {
          setApiKeyCopied(true);
          setTimeout(() => setApiKeyCopied(false), 2000);
        } else {
          console.error('Fallback copy command failed');
        }
      } catch (fallbackErr) {
        console.error('Fallback copy failed:', fallbackErr);
      } finally {
        document.body.removeChild(textArea);
      }
    } catch (err) {
      console.error('Failed to copy API key:', err);
    }
  };

  const regenerateApiKey = async () => {
    if (!confirm('Are you sure you want to regenerate the API key? All connected applications (Prowlarr, download clients, etc.) will need to be updated with the new key.')) {
      return;
    }

    try {
      const response = await apiPost('/api/settings/apikey/regenerate', {});
      if (response.ok) {
        const data = await response.json();
        setSecuritySettings(prev => ({ ...prev, apiKey: data.apiKey }));
        toast.success('API Key Regenerated', {
          description: 'Update all connected applications with the new key.',
          duration: 10000,
        });
      } else {
        toast.error('Regeneration Failed', {
          description: 'Failed to regenerate API key. Please try again.',
        });
      }
    } catch (err) {
      console.error('Failed to regenerate API key:', err);
      toast.error('Regeneration Failed', {
        description: err instanceof Error ? err.message : 'An unexpected error occurred.',
      });
    }
  };


  if (loading) {
    return (
      <div className="max-w-4xl mx-auto">
        <div className="mb-8">
          <h2 className="text-3xl font-bold text-white mb-2">General</h2>
          <p className="text-gray-400">General application settings</p>
        </div>
        <div className="text-center py-12">
          <p className="text-gray-500">Loading settings...</p>
        </div>
      </div>
    );
  }

  // Note: In-app navigation blocking would require React Router's unstable_useBlocker
  // For now, we only block browser refresh/close via the useUnsavedChanges hook

  // The server finds how this install updates. The status call checks
  // this computer again, so its answer wins over the settings answer. That
  // way a stale reason never sits next to a fresh status.
  const statusKnowsAvailability = updateStatus?.automaticAvailable !== undefined;
  const view = updateView({
    mechanism: updateStatus?.mechanism ?? updateSettings.mechanism,
    automaticAvailable: statusKnowsAvailability ? updateStatus?.automaticAvailable : updateSettings.automaticAvailable,
  });
  const automaticReason = statusKnowsAvailability
    ? updateStatus?.automaticUnavailableReason ?? null
    : updateSettings.automaticUnavailableReason;
  // On a blocked install the box stays clickable while the saved tick is
  // on, so that the user can turn it off, and on again until the save.
  const automaticDisabled = view === 'blocked' && !savedAutomaticUpdates;

  return (
    <div>
      <SettingsHeader
        title="General"
        subtitle="General application settings"
        onSave={handleSave}
        isSaving={saving}
        saveDisabled={loadFailed}
        hasUnsavedChanges={hasUnsavedChanges}
        saveButtonText={saving ? 'Saving...' : 'Save Changes'}
      />

      <div className="max-w-6xl mx-auto px-6">

      {loadFailed && (
        <div className="mb-8 rounded-lg border border-red-700 bg-red-950/50 p-4">
          <p className="text-white font-semibold">Settings could not be loaded</p>
          <p className="text-gray-300 text-sm mt-1">
            The fields below show defaults, not your saved settings. Saving is
            blocked so your configuration is not overwritten.
          </p>
          <button
            onClick={loadSettings}
            className="mt-3 px-4 py-2 bg-red-600 hover:bg-red-700 text-white rounded-lg transition-colors text-sm"
          >
            Try Again
          </button>
        </div>
      )}

      {/* Host */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <div className="flex items-center mb-4">
          <ServerIcon className="w-6 h-6 text-red-400 mr-3" />
          <h3 className="text-xl font-semibold text-white">Host</h3>
        </div>

        <div className="space-y-4">
          <div className="grid grid-cols-1 sm:grid-cols-2 gap-4">
            <div>
              <label className="block text-white font-medium mb-2">Bind Address</label>
              <input
                type="text"
                value={hostSettings.bindAddress}
                onChange={(e) => setHostSettings(prev => ({ ...prev, bindAddress: e.target.value }))}
                className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                placeholder="*"
              />
              <p className="text-xs text-gray-500 mt-1">
                * = all interfaces, localhost = local only
              </p>
            </div>

            <div>
              <label className="block text-white font-medium mb-2">Port Number</label>
              <input
                type="number"
                value={hostSettings.port}
                onChange={(e) => setHostSettings(prev => ({ ...prev, port: Number(e.target.value) }))}
                className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
              />
              <p className="text-xs text-gray-500 mt-1">
                Restart required to apply
              </p>
            </div>
          </div>

          <div>
            <label className="block text-white font-medium mb-2">URL Base</label>
            <input
              type="text"
              value={hostSettings.urlBase}
              onChange={(e) => setHostSettings(prev => ({ ...prev, urlBase: e.target.value }))}
              className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
              placeholder="/sportarr"
            />
            <p className="text-xs text-gray-500 mt-1">
              For reverse proxy support (e.g. serving Sportarr under /sportarr). Leave empty if not using a reverse proxy. Requires a restart to apply, and the proxy must forward the full path including the base (do not strip it).
            </p>
          </div>

          <div>
            <label className="block text-white font-medium mb-2">Instance Name</label>
            <input
              type="text"
              value={hostSettings.instanceName}
              onChange={(e) => setHostSettings(prev => ({ ...prev, instanceName: e.target.value }))}
              className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
            />
            <p className="text-xs text-gray-500 mt-1">
              Instance name in browser tab and notifications
            </p>
          </div>

          <label className="flex items-start space-x-3 cursor-pointer">
            <input
              type="checkbox"
              checked={hostSettings.launchBrowser}
              onChange={(e) => setHostSettings(prev => ({ ...prev, launchBrowser: e.target.checked }))}
              className="mt-1 w-5 h-5 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
            />
            <div>
              <span className="text-white font-medium">Launch Browser on Startup</span>
              <p className="text-sm text-gray-400 mt-1">
                Automatically open web browser when Sportarr starts (useful for desktop installations)
              </p>
            </div>
          </label>

          {showAdvanced && (
            <>
              <label className="flex items-start space-x-3 cursor-pointer">
                <input
                  type="checkbox"
                  checked={hostSettings.enableSsl}
                  onChange={(e) => setHostSettings(prev => ({ ...prev, enableSsl: e.target.checked }))}
                  className="mt-1 w-5 h-5 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                />
                <div>
                  <span className="text-white font-medium">Enable SSL</span>
                  <p className="text-sm text-gray-400 mt-1">
                    Requires restart. Use SSL to access Sportarr (https://)
                  </p>
                  <span className="inline-block mt-1 px-2 py-0.5 bg-yellow-900/30 text-yellow-400 text-xs rounded">
                    Advanced
                  </span>
                </div>
              </label>

              {hostSettings.enableSsl && (
                <div className="ml-8 space-y-4 p-4 bg-black/30 rounded-lg">
                  <div>
                    <label className="block text-white font-medium mb-2">SSL Port</label>
                    <input
                      type="number"
                      value={hostSettings.sslPort}
                      onChange={(e) => setHostSettings(prev => ({ ...prev, sslPort: Number(e.target.value) }))}
                      className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                    />
                  </div>

                  <div>
                    <label className="block text-white font-medium mb-2">SSL Certificate Path</label>
                    <input
                      type="text"
                      value={hostSettings.sslCertPath}
                      onChange={(e) => setHostSettings(prev => ({ ...prev, sslCertPath: e.target.value }))}
                      className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                      placeholder="/path/to/cert.pfx"
                    />
                  </div>

                  <div>
                    <label className="block text-white font-medium mb-2">SSL Certificate Password</label>
                    <input
                      type="password"
                      value={hostSettings.sslCertPassword}
                      onChange={(e) => setHostSettings(prev => ({ ...prev, sslCertPassword: e.target.value }))}
                      className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                    />
                  </div>
                </div>
              )}
            </>
          )}
        </div>
      </div>

      {/* Security */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <div className="flex items-center mb-4">
          <ShieldCheckIcon className="w-6 h-6 text-red-400 mr-3" />
          <h3 className="text-xl font-semibold text-white">Security</h3>
        </div>

        <div className="space-y-4">
          {securitySettings.authenticationMethod === 'external' ? (
            <div className="p-4 bg-green-900/20 border border-green-900/30 rounded-lg">
              <p className="text-green-300 text-sm">
                <strong>External authentication enabled.</strong> Authentication is handled by your reverse proxy (Authelia, Authentik, oauth-proxy, etc.). Username and password are not required.
              </p>
            </div>
          ) : securitySettings.authenticationMethod === 'none' ? (
            <div className="p-4 bg-yellow-900/20 border border-yellow-900/30 rounded-lg">
              <p className="text-yellow-300 text-sm">
                <strong>Authentication disabled.</strong> Anyone can access Sportarr without credentials. Only use this on trusted networks.
              </p>
            </div>
          ) : (
            <div className="p-4 bg-blue-900/20 border border-blue-900/30 rounded-lg">
              <p className="text-blue-300 text-sm">
                <strong>Authentication is required.</strong> Change your username and password below, then save. You'll need to login again with the new credentials.
              </p>
            </div>
          )}

          {(securitySettings.authenticationMethod === 'forms' || securitySettings.authenticationMethod === 'basic') && (
          <div className="grid grid-cols-1 sm:grid-cols-2 gap-4">
            <div>
              <label className="block text-white font-medium mb-2">Username</label>
              <input
                type="text"
                value={securitySettings.username}
                onChange={(e) => setSecuritySettings(prev => ({ ...prev, username: e.target.value }))}
                className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                autoComplete="username"
                placeholder="Enter new username"
              />
              <p className="text-xs text-gray-500 mt-1">
                Current username will be replaced when you save
              </p>
            </div>

            <div>
              <label className="block text-white font-medium mb-2">Password</label>
              <input
                type="password"
                value={securitySettings.password}
                onChange={(e) => setSecuritySettings(prev => ({ ...prev, password: e.target.value }))}
                className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                autoComplete="new-password"
                placeholder="Enter new password (min 6 chars)"
              />
              <p className="text-xs text-gray-500 mt-1">
                Leave blank to keep current password
              </p>
            </div>
          </div>
          )}

          <div>
            <label className="block text-white font-medium mb-2">API Key</label>
            <div className="flex flex-wrap items-center gap-2">
              <input
                type="text"
                value={securitySettings.apiKey}
                readOnly
                className="min-w-[200px] flex-1 px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none font-mono text-sm"
              />
              <button
                onClick={copyApiKey}
                className="px-4 py-2 bg-gray-700 hover:bg-gray-600 text-white rounded-lg transition-colors flex items-center space-x-2"
                title="Copy API Key"
              >
                {apiKeyCopied ? (
                  <>
                    <CheckIcon className="w-5 h-5" />
                    <span>Copied!</span>
                  </>
                ) : (
                  <>
                    <DocumentDuplicateIcon className="w-5 h-5" />
                    <span>Copy</span>
                  </>
                )}
              </button>
              <button
                onClick={regenerateApiKey}
                className="px-4 py-2 bg-red-600 hover:bg-red-700 text-white rounded-lg transition-colors"
              >
                Regenerate
              </button>
            </div>
            <p className="text-xs text-gray-500 mt-2">
              Used by apps and scripts to access Sportarr API. After regenerating, update all connected applications (Prowlarr, download clients, etc.) with the new key.
            </p>
          </div>

          <div>
            <label htmlFor="authentication-method" className="block text-white font-medium mb-2">Authentication Method</label>
            <select
              id="authentication-method"
              value={securitySettings.authenticationMethod}
              onChange={(e) => setSecuritySettings(prev => ({ ...prev, authenticationMethod: e.target.value }))}
              className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
            >
              <option value="forms">Forms (Login Page)</option>
              <option value="basic">Basic (Browser Popup)</option>
              <option value="external">External (Authelia/Authentik/oauth-proxy)</option>
              <option value="none">None (Disabled)</option>
            </select>
            <p className="text-xs text-gray-500 mt-1">
              {securitySettings.authenticationMethod === 'external'
                ? 'Trusts reverse proxy for authentication. Use with Authelia, Authentik, oauth-proxy, etc.'
                : securitySettings.authenticationMethod === 'none'
                ? 'Warning: No authentication required. Only use on trusted networks.'
                : 'Username and password are required for Forms and Basic authentication.'}
            </p>
          </div>

          {securitySettings.authenticationMethod === 'external' && (
            <div>
              <label htmlFor="trusted-proxies" className="block text-white font-medium mb-2">Trusted proxies</label>
              <textarea
                id="trusted-proxies"
                rows={2}
                value={securitySettings.trustedProxies ?? ''}
                onChange={(e) => setSecuritySettings(prev => ({ ...prev, trustedProxies: e.target.value }))}
                className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600 font-mono text-sm"
                placeholder="172.18.0.2, 10.0.0.0/24"
              />
              <div className="flex flex-wrap items-center justify-between gap-2 mt-1">
                <p className="text-xs text-gray-500">
                  Addresses of your reverse proxy. Sign-in headers from any other address are ignored.
                </p>
                <button
                  type="button"
                  onClick={fillConnectionAddress}
                  className="px-3 py-1 bg-gray-700 hover:bg-gray-600 text-white text-xs rounded-lg transition-colors"
                >
                  Use this connection's address
                </button>
              </div>
              {peerNote && <p className="text-xs text-yellow-400 mt-1">{peerNote}</p>}
              <p className="text-xs text-gray-500 mt-1">
                Your proxy must remove these headers from client requests: X-Forwarded-User, X-Auth-Request-User, Remote-User, X-Authentik-Username, X-Remote-User, X-WebAuth-User
              </p>
            </div>
          )}

          {/* Authentication Required - only show when auth method is forms or basic */}
          {(securitySettings.authenticationMethod === 'forms' || securitySettings.authenticationMethod === 'basic') && (
            <div>
              <label className="block text-white font-medium mb-2">Authentication Required</label>
              <select
                value={securitySettings.authenticationRequired?.toLowerCase()}
                onChange={(e) => setSecuritySettings(prev => ({ ...prev, authenticationRequired: e.target.value }))}
                className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
              >
                <option value="enabled">Enabled (Always Required)</option>
                <option value="disabledforlocaladdresses">Disabled for Local Addresses</option>
              </select>
              <p className="text-xs text-gray-500 mt-1">
                {securitySettings.authenticationRequired?.toLowerCase() === 'enabled'
                  ? 'Authentication is required for all connections, including local network.'
                  : 'Authentication is only required for external connections. Local network (192.168.x.x, 10.x.x.x, localhost) can access without login.'}
              </p>
            </div>
          )}

          {showAdvanced && (
            <div>
              <label className="block text-white font-medium mb-2">Certificate Validation</label>
              <select
                value={securitySettings.certificateValidation?.toLowerCase()}
                onChange={(e) => setSecuritySettings(prev => ({ ...prev, certificateValidation: e.target.value }))}
                className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
              >
                <option value="enabled">Enabled</option>
                <option value="disabledforlocaladdresses">Disabled For Local Addresses</option>
                <option value="disabled">Disabled</option>
              </select>
              <p className="text-xs text-gray-500 mt-1">
                Change how strict HTTPS certificate validation is
              </p>
              <span className="inline-block mt-1 px-2 py-0.5 bg-yellow-900/30 text-yellow-400 text-xs rounded">
                Advanced
              </span>
            </div>
          )}
        </div>
      </div>

      {/* Proxy */}
      {showAdvanced && (
        <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-yellow-900/30 rounded-lg p-6">
          <h3 className="text-xl font-semibold text-white mb-4">
            Proxy Settings
            <span className="ml-2 px-2 py-0.5 bg-yellow-900/30 text-yellow-400 text-xs rounded">
              Advanced
            </span>
          </h3>

          <div className="space-y-4">
            <label className="flex items-start space-x-3 cursor-pointer">
              <input
                type="checkbox"
                checked={proxySettings.useProxy}
                onChange={(e) => setProxySettings(prev => ({ ...prev, useProxy: e.target.checked }))}
                className="mt-1 w-5 h-5 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
              />
              <div>
                <span className="text-white font-medium">Use Proxy</span>
                <p className="text-sm text-gray-400 mt-1">
                  Route requests through a proxy server
                </p>
              </div>
            </label>

            {proxySettings.useProxy && (
              <div className="ml-8 space-y-4 p-4 bg-black/30 rounded-lg">
                <div>
                  <label className="block text-white font-medium mb-2">Proxy Type</label>
                  <select
                    value={proxySettings.proxyType}
                    onChange={(e) => setProxySettings(prev => ({ ...prev, proxyType: e.target.value }))}
                    className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                  >
                    <option value="http">HTTP(S)</option>
                    <option value="socks4">SOCKS4</option>
                    <option value="socks5">SOCKS5</option>
                  </select>
                </div>

                <div className="grid grid-cols-1 sm:grid-cols-3 gap-4">
                  <div className="col-span-2">
                    <label className="block text-white font-medium mb-2">Hostname</label>
                    <input
                      type="text"
                      value={proxySettings.proxyHostname}
                      onChange={(e) => setProxySettings(prev => ({ ...prev, proxyHostname: e.target.value }))}
                      className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                      placeholder="proxy.example.com"
                    />
                  </div>

                  <div>
                    <label className="block text-white font-medium mb-2">Port</label>
                    <input
                      type="number"
                      value={proxySettings.proxyPort}
                      onChange={(e) => setProxySettings(prev => ({ ...prev, proxyPort: Number(e.target.value) }))}
                      className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                    />
                  </div>
                </div>

                <div className="grid grid-cols-1 sm:grid-cols-2 gap-4">
                  <div>
                    <label className="block text-white font-medium mb-2">Username</label>
                    <input
                      type="text"
                      value={proxySettings.proxyUsername}
                      onChange={(e) => setProxySettings(prev => ({ ...prev, proxyUsername: e.target.value }))}
                      className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                      placeholder="Optional"
                    />
                  </div>

                  <div>
                    <label className="block text-white font-medium mb-2">Password</label>
                    <input
                      type="password"
                      value={proxySettings.proxyPassword}
                      onChange={(e) => setProxySettings(prev => ({ ...prev, proxyPassword: e.target.value }))}
                      className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                      placeholder="Optional"
                    />
                  </div>
                </div>

                <div>
                  <label className="block text-white font-medium mb-2">Ignored Addresses</label>
                  <input
                    type="text"
                    value={proxySettings.proxyBypassFilter}
                    onChange={(e) => setProxySettings(prev => ({ ...prev, proxyBypassFilter: e.target.value }))}
                    className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                    placeholder="localhost,127.0.0.1"
                  />
                  <p className="text-xs text-gray-500 mt-1">
                    Comma separated list of addresses that bypass the proxy
                  </p>
                </div>

                <label className="flex items-center space-x-3 cursor-pointer">
                  <input
                    type="checkbox"
                    checked={proxySettings.proxyBypassLocalAddresses}
                    onChange={(e) => setProxySettings(prev => ({ ...prev, proxyBypassLocalAddresses: e.target.checked }))}
                    className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                  />
                  <span className="text-sm text-gray-300">Bypass Proxy for Local Addresses</span>
                </label>
              </div>
            )}
          </div>
        </div>
      )}

      {/* Logging */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <h3 className="text-xl font-semibold text-white mb-4">Logging</h3>

        <div>
          <label className="block text-white font-medium mb-2">Log Level</label>
          <select
            value={loggingSettings.logLevel}
            onChange={(e) => setLoggingSettings(prev => ({ ...prev, logLevel: e.target.value }))}
            className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
          >
            <option value="trace">Trace</option>
            <option value="debug">Debug</option>
            <option value="info">Info</option>
            <option value="warn">Warn</option>
            <option value="error">Error</option>
          </select>
          <p className="text-xs text-gray-500 mt-1">
            Trace/Debug logs should only be enabled when troubleshooting issues
          </p>
        </div>
      </div>

      {/* Analytics */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <div className="flex items-center mb-4">
          <ChartBarIcon className="w-6 h-6 text-red-400 mr-3" />
          <h3 className="text-xl font-semibold text-white">Analytics</h3>
        </div>

        <label className="flex items-start space-x-3 cursor-pointer">
          <input
            type="checkbox"
            checked={analyticsSettings.sendAnonymousUsageData}
            onChange={(e) => setAnalyticsSettings(prev => ({ ...prev, sendAnonymousUsageData: e.target.checked }))}
            className="mt-1 w-5 h-5 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
          />
          <div>
            <span className="text-white font-medium">Send Anonymous Usage Data</span>
            <p className="text-sm text-gray-400 mt-1">
              Help make imports and searches better for everyone. Sportarr shares anonymous match
              data, like team aliases you add, release names it can't place, and the events you
              pick for your files. In return, Library Import gets matches other users have agreed
              on. Nothing that identifies you or your server is sent.{' '}
              <a href="https://wiki.sportarr.net/features/anonymous-usage-data/" target="_blank" rel="noopener noreferrer" className="text-blue-400 hover:text-blue-300">See exactly what is sent</a>.
            </p>
          </div>
        </label>
      </div>

      {/* Backups */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <div className="flex items-center mb-4">
          <FolderArrowDownIcon className="w-6 h-6 text-red-400 mr-3" />
          <h3 className="text-xl font-semibold text-white">Backups</h3>
        </div>

        <div className="space-y-4">
          <div>
            <label className="block text-white font-medium mb-2">Backup Folder</label>
            <input
              type="text"
              value={backupSettings.backupFolder}
              onChange={(e) => setBackupSettings(prev => ({ ...prev, backupFolder: e.target.value }))}
              className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
              placeholder="/config/backups"
            />
            <p className="text-xs text-gray-500 mt-1">
              Folder to store backup files (relative to AppData directory)
            </p>
          </div>

          <div className="grid grid-cols-1 sm:grid-cols-2 gap-4">
            <div>
              <label className="block text-white font-medium mb-2">Backup Interval</label>
              <div className="flex items-center space-x-2">
                <input
                  type="number"
                  value={backupSettings.backupInterval}
                  onChange={(e) => setBackupSettings(prev => ({ ...prev, backupInterval: Number(e.target.value) }))}
                  className="w-32 px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                  min="1"
                />
                <span className="text-gray-400">days</span>
              </div>
            </div>

            <div>
              <label className="block text-white font-medium mb-2">Backup Retention</label>
              <div className="flex items-center space-x-2">
                <input
                  type="number"
                  value={backupSettings.backupRetention}
                  onChange={(e) => setBackupSettings(prev => ({ ...prev, backupRetention: Number(e.target.value) }))}
                  className="w-32 px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                  min="1"
                />
                <span className="text-gray-400">days</span>
              </div>
            </div>
          </div>
        </div>
      </div>

      {/* Media Server Agents */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <div className="flex items-center mb-4">
          <TvIcon className="w-6 h-6 text-red-400 mr-3" />
          <h3 className="text-xl font-semibold text-white">Media Server Agents</h3>
        </div>

        <p className="text-gray-400 text-sm mb-4">
          Download metadata agents for your media server. These agents fetch sports metadata (posters, banners, descriptions) from sportarr.net.
          Kodi is the exception - it reads files Sportarr writes directly (see Settings → Local Metadata), no agent required unless you want dynamic lookups instead.
        </p>

        <div className="grid grid-cols-1 md:grid-cols-2 xl:grid-cols-4 gap-4">
          {/* Plex - New Custom Provider */}
          <div className="p-4 bg-black/30 rounded-lg border border-gray-800 flex flex-col">
            <div className="flex items-center justify-between mb-2">
              <span className="text-white font-medium">Plex</span>
              <span className="text-xs bg-green-600/20 text-green-400 px-2 py-0.5 rounded">Recommended</span>
            </div>
            <p className="text-gray-400 text-xs mb-2">
              <strong className="text-gray-300">Custom Metadata Provider</strong> (Plex 1.43.0+)
            </p>
            <div className="flex items-center gap-2 mb-3">
              <code className="flex-1 text-xs bg-gray-800 text-gray-300 px-2 py-1.5 rounded overflow-x-auto">
                https://sportarr.net/plex
              </code>
              <button
                type="button"
                onClick={async () => {
                  try {
                    await navigator.clipboard.writeText('https://sportarr.net/plex');
                    toast.success('Provider URL copied to clipboard');
                  } catch {
                    // Fallback for older browsers or non-HTTPS
                    const textArea = document.createElement('textarea');
                    textArea.value = 'https://sportarr.net/plex';
                    document.body.appendChild(textArea);
                    textArea.select();
                    document.execCommand('copy');
                    document.body.removeChild(textArea);
                    toast.success('Provider URL copied to clipboard');
                  }
                }}
                className="p-1.5 bg-gray-700 hover:bg-gray-600 text-gray-300 rounded transition-colors"
                title="Copy URL"
              >
                <ClipboardDocumentIcon className="w-4 h-4" />
              </button>
            </div>
            <div className="text-gray-400 text-xs mb-3 space-y-1 flex-1">
              <p><strong className="text-gray-300">Setup:</strong></p>
              <p>1. Settings → Metadata Agents → + Add Provider</p>
              <p>2. Paste URL above → + Add Agent → Name it → Save</p>
              <p>3. Restart Plex</p>
              <p>4. Create TV Shows library with Sportarr agent</p>
            </div>
            <details className="text-xs mt-auto">
              <summary className="text-gray-500 cursor-pointer hover:text-gray-400 mb-2">
                Legacy agent for older Plex versions
              </summary>
              <p className="text-gray-500 mb-2">
                For Plex versions before 1.43.0, download and install the legacy bundle agent.
              </p>
              <a
                href="https://github.com/Sportarr/Sportarr/releases/latest"
                target="_blank"
                rel="noopener noreferrer"
                className="inline-flex items-center px-2 py-1 bg-gray-700 hover:bg-gray-600 text-gray-300 text-xs rounded transition-colors w-fit"
              >
                <ArrowDownTrayIcon className="w-3 h-3 mr-1" />
                Download Legacy Agent
              </a>
            </details>
          </div>

          {/* Jellyfin Agent */}
          <div className="p-4 bg-black/30 rounded-lg border border-gray-800 flex flex-col">
            <div className="flex items-center justify-between mb-2">
              <span className="text-white font-medium">Jellyfin</span>
            </div>
            <p className="text-gray-400 text-xs mb-2">
              <strong className="text-gray-300">Plugin Repository</strong> (Recommended)
            </p>
            <div className="flex items-center gap-2 mb-3">
              <code className="flex-1 text-xs bg-gray-800 text-gray-300 px-2 py-1.5 rounded overflow-hidden text-ellipsis whitespace-nowrap" title="https://raw.githubusercontent.com/sportarr/Sportarr/main/agents/jellyfin/manifest.json">
                https://raw.githubusercontent.com/sportarr/Sportarr/main/agents/jellyfin/manifest.json
              </code>
              <button
                type="button"
                onClick={async () => {
                  try {
                    await navigator.clipboard.writeText('https://raw.githubusercontent.com/sportarr/Sportarr/main/agents/jellyfin/manifest.json');
                    toast.success('Repository URL copied to clipboard');
                  } catch {
                    const textArea = document.createElement('textarea');
                    textArea.value = 'https://raw.githubusercontent.com/sportarr/Sportarr/main/agents/jellyfin/manifest.json';
                    document.body.appendChild(textArea);
                    textArea.select();
                    document.execCommand('copy');
                    document.body.removeChild(textArea);
                    toast.success('Repository URL copied to clipboard');
                  }
                }}
                className="p-1.5 bg-gray-700 hover:bg-gray-600 text-gray-300 rounded transition-colors flex-shrink-0"
                title="Copy URL"
              >
                <ClipboardDocumentIcon className="w-4 h-4" />
              </button>
            </div>
            <div className="text-gray-400 text-xs mb-3 space-y-1 flex-1">
              <p><strong className="text-gray-300">Setup:</strong></p>
              <p>1. Dashboard → Plugins → Repositories → Add</p>
              <p>2. Name: <code className="bg-gray-800 px-1 rounded">Sportarr</code></p>
              <p>3. Paste URL above → Save</p>
              <p>4. Catalog → Metadata → Install Sportarr → Restart Jellyfin</p>
            </div>
            <a
              href="https://github.com/Sportarr/Sportarr/releases/latest"
              target="_blank"
              rel="noopener noreferrer"
              className="inline-flex items-center px-3 py-2 bg-purple-600 hover:bg-purple-700 text-white text-sm rounded-lg transition-colors w-fit mt-auto"
            >
              <ArrowDownTrayIcon className="w-4 h-4 mr-2" />
              Download Jellyfin Plugin
            </a>
          </div>

          {/* Emby Agent */}
          <div className="p-4 bg-black/30 rounded-lg border border-gray-800 flex flex-col">
            <div className="flex items-center justify-between mb-2">
              <span className="text-white font-medium">Emby</span>
            </div>
            <p className="text-gray-400 text-xs mb-3">
              Install the Sportarr plugin for automatic sports metadata.
            </p>
            <div className="text-gray-400 text-xs mb-3 space-y-1 flex-1">
              <p><strong className="text-gray-300">Setup:</strong></p>
              <p>1. Download and extract the plugin ZIP</p>
              <p>2. Copy the DLL to your Emby plugins directory</p>
              <p>3. Restart Emby</p>
              <p>4. Create a Shows library and enable Sportarr metadata</p>
            </div>
            <a
              href="https://github.com/Sportarr/Sportarr/releases/latest"
              target="_blank"
              rel="noopener noreferrer"
              className="inline-flex items-center px-3 py-2 bg-green-600 hover:bg-green-700 text-white text-sm rounded-lg transition-colors w-fit mt-auto"
            >
              <ArrowDownTrayIcon className="w-4 h-4 mr-2" />
              Download Emby Plugin
            </a>
          </div>

          {/* Kodi Addon */}
          <div className="p-4 bg-black/30 rounded-lg border border-gray-800 flex flex-col">
            <div className="flex items-center justify-between mb-2">
              <span className="text-white font-medium">Kodi</span>
            </div>
            <p className="text-gray-400 text-xs mb-2">
              <strong className="text-gray-300">Optional</strong> - Kodi reads local .nfo files natively, see Local Metadata below
            </p>
            <div className="flex items-center gap-2 mb-3">
              <code className="flex-1 text-xs bg-gray-800 text-gray-300 px-2 py-1.5 rounded overflow-hidden text-ellipsis whitespace-nowrap" title="https://raw.githubusercontent.com/Sportarr/Sportarr/main/agents/kodi/repo/">
                https://raw.githubusercontent.com/Sportarr/Sportarr/main/agents/kodi/repo/
              </code>
              <button
                type="button"
                onClick={async () => {
                  const url = 'https://raw.githubusercontent.com/Sportarr/Sportarr/main/agents/kodi/repo/';
                  try {
                    await navigator.clipboard.writeText(url);
                    toast.success('Repository URL copied to clipboard');
                  } catch {
                    const textArea = document.createElement('textarea');
                    textArea.value = url;
                    document.body.appendChild(textArea);
                    textArea.select();
                    document.execCommand('copy');
                    document.body.removeChild(textArea);
                    toast.success('Repository URL copied to clipboard');
                  }
                }}
                className="p-1.5 bg-gray-700 hover:bg-gray-600 text-gray-300 rounded transition-colors flex-shrink-0"
                title="Copy URL"
              >
                <ClipboardDocumentIcon className="w-4 h-4" />
              </button>
            </div>
            <div className="text-gray-400 text-xs mb-3 space-y-1 flex-1">
              <p><strong className="text-gray-300">Setup:</strong></p>
              <p>1. File manager → Add source → paste URL above</p>
              <p>2. Install from zip → repository.sportarr</p>
              <p>3. Install from repository → Sportarr → the scraper addon</p>
              <p>4. Addon settings: set Server URL and Season year</p>
            </div>
            <a
              href="https://github.com/Sportarr/Sportarr/releases/latest"
              target="_blank"
              rel="noopener noreferrer"
              className="inline-flex items-center px-3 py-2 bg-blue-600 hover:bg-blue-700 text-white text-sm rounded-lg transition-colors w-fit mt-auto"
            >
              <ArrowDownTrayIcon className="w-4 h-4 mr-2" />
              Download Kodi Addon
            </a>
          </div>

          <div className="p-4 bg-black/30 rounded-lg border border-gray-800 flex flex-col">
            <div className="flex items-center justify-between mb-2">
              <span className="text-white font-medium">Silo</span>
            </div>
            <p className="text-gray-400 text-xs mb-3">
              Install the Sportarr plugin for automatic sports metadata in Silo.
            </p>
            <div className="text-gray-400 text-xs mb-3 space-y-1 flex-1">
              <p><strong className="text-gray-300">Setup:</strong></p>
              <p>1. Silo admin → Plugins → Catalog → install "Sportarr" (or upload the release file on the Catalog tab)</p>
              <p>2. Enable the Sportarr metadata provider (it ships disabled); add your API key if your self-hosted instance protects images</p>
              <p>3. Set the Sportarr base URL if you do not use https://sportarr.net</p>
              <p>4. Create a TV Shows library that uses Sportarr metadata</p>
            </div>
            <a
              href="https://github.com/Silo-Server/silo-plugin-metadata-sportarr/releases/latest"
              target="_blank"
              rel="noopener noreferrer"
              className="inline-flex items-center px-3 py-2 bg-teal-600 hover:bg-teal-700 text-white text-sm rounded-lg transition-colors w-fit mt-auto"
            >
              <ArrowDownTrayIcon className="w-4 h-4 mr-2" />
              Download Silo Plugin
            </a>
          </div>
        </div>

        <p className="text-gray-500 text-xs mt-4">
          Plugin downloads come from the latest GitHub release of the respective repository: <a href="https://github.com/Sportarr/Sportarr/releases/latest" target="_blank" rel="noopener noreferrer" className="text-blue-400 hover:text-blue-300">Sportarr</a> for Plex, Jellyfin, Emby and Kodi, <a href="https://github.com/Silo-Server/silo-plugin-metadata-sportarr/releases/latest" target="_blank" rel="noopener noreferrer" className="text-blue-400 hover:text-blue-300">Silo-Server</a> for Silo.
        </p>
      </div>

      {/* Updates */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <div className="flex items-center mb-4">
          <ArrowPathIcon className="w-6 h-6 text-red-400 mr-3" />
          <h3 className="text-xl font-semibold text-white">Updates</h3>
        </div>

        <div className="space-y-4">
          <div>
            <label className="block text-white font-medium mb-2">Branch</label>
            <select
              value={updateSettings.branch}
              onChange={(e) => setUpdateSettings(prev => ({ ...prev, branch: e.target.value }))}
              className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
            >
              <option value="main">Main (Stable)</option>
              <option value="develop">Develop (Beta)</option>
            </select>
            <p className="text-xs text-gray-500 mt-1">
              Branch to receive updates from
            </p>
          </div>

          {view !== 'docker' && (
            <label className={`flex items-start space-x-3 ${automaticDisabled ? 'cursor-not-allowed opacity-50' : 'cursor-pointer'}`}>
              <input
                type="checkbox"
                checked={updateSettings.automaticUpdates}
                disabled={automaticDisabled}
                onChange={(e) => setUpdateSettings(prev => ({ ...prev, automaticUpdates: e.target.checked }))}
                className="mt-1 w-5 h-5 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600 disabled:cursor-not-allowed"
              />
              <div>
                <span className="text-white font-medium">Automatic Updates</span>
                <p className="text-sm text-gray-400 mt-1">
                  {view === 'script'
                    ? `Runs ${updateSettings.scriptPath ?? 'your update script'} when a new version is out.`
                    : 'Install new versions on their own, at a quiet moment.'}
                </p>
              </div>
            </label>
          )}

          <div className="pt-4 border-t border-gray-800">
            {updateStatus?.lastResult && !installError && (
              <p
                role={isCancelled(updateStatus.lastResult) ? 'status' : 'alert'}
                className={`text-sm mb-2 ${isCancelled(updateStatus.lastResult) ? 'text-amber-400' : 'text-red-400'}`}
              >
                {lastResultText(updateStatus.lastResult, updateSettings.automaticUpdates)}
              </p>
            )}
            {updateStatus && (
              <p className="text-sm text-gray-300">
                <span className="text-gray-400">Current version:</span> {updateStatus.currentVersion}
                {updateStatus.latestVersion && (
                  <>
                    <span className="text-gray-600 mx-2">|</span>
                    <span className="text-gray-400">Latest version:</span> {updateStatus.latestVersion}
                  </>
                )}
              </p>
            )}
            {view === 'docker' && <p className="text-sm text-gray-400 mt-2">{DOCKER_UPDATE_TEXT}</p>}
            {view === 'script' && <p className="text-sm text-gray-400 mt-2">{SCRIPT_UPDATE_TEXT}</p>}
            {view === 'blocked' && automaticReason && (
              <p className="text-sm text-amber-400 mt-2">{automaticReason}</p>
            )}
            {(view === 'native' || view === 'blocked') && (
              <div className="mt-3 flex flex-col sm:flex-row sm:items-center gap-3">
                <button
                  type="button"
                  onClick={installUpdate}
                  disabled={view === 'blocked' || installingUpdate || installBlockReason(updateStatus) !== null}
                  className="px-4 py-2 bg-red-600 hover:bg-red-700 text-white rounded-lg transition-colors disabled:opacity-50 disabled:cursor-not-allowed"
                >
                  {installingUpdate ? 'Installing...' : 'Install update'}
                </button>
                {installingUpdate && (
                  <p className="text-sm text-gray-400">Sportarr restarts when the update is installed. This page reloads then.</p>
                )}
                {/* A blocked install already shows its reason above. */}
                {!installingUpdate && (installError ?? (view === 'native' ? installBlockReason(updateStatus) : null)) && (
                  <p role={installError ? 'alert' : undefined} className={`text-sm ${installError ? 'text-red-400' : 'text-gray-400'}`}>
                    {installError ?? installBlockReason(updateStatus)}
                  </p>
                )}
              </div>
            )}
          </div>
        </div>
      </div>

      </div>
    </div>
  );
}

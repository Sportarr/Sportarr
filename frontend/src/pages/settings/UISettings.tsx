import { useState, useEffect, useRef } from 'react';
import { PaintBrushIcon, CalendarIcon, EyeIcon, GlobeAltIcon } from '@heroicons/react/24/outline';
import { useQueryClient } from '@tanstack/react-query';
import { toast } from 'sonner';
import { apiGet, apiPut } from '../../utils/api';
import SettingsHeader from '../../components/SettingsHeader';
import { useUnsavedChanges } from '../../hooks/useUnsavedChanges';
import { applyTheme, type ThemeChoice } from '../../hooks/useTheme';
import { UI_SETTINGS_QUERY_KEY, type UISettings } from '../../hooks/useUISettings';
import { setGlobalBackoffCap } from '../../utils/queryBackoff';

interface TimezoneInfo {
  id: string;
  displayName: string;
  standardName: string;
  baseUtcOffset: number;
}

interface UISettingsProps {
  showAdvanced?: boolean;
}

interface UISettingsData {
  // Calendar
  firstDayOfWeek: string;
  // Style
  theme: string;
  // Display
  eventViewMode: string;
  // Network
  queryBackoffCapMs: number;
  // Timezone
  timeZone: string;
  // No code reads the values below, so the page has no control for them.
  // The server stores them and a save replaces all of them. The page sends
  // back the values that it loaded.
  calendarWeekColumnHeader: string;
  shortDateFormat: string;
  longDateFormat: string;
  timeFormat: string;
  showRelativeDates: boolean;
  enableColorImpairedMode: boolean;
  uiLanguage: string;
  showUnknownLeagueItems: boolean;
  showEventPath: boolean;
}

const DEFAULT_SETTINGS: UISettingsData = {
  // Calendar
  firstDayOfWeek: 'sunday',
  // Style
  theme: 'auto',
  // Display
  eventViewMode: 'auto',
  // Network
  queryBackoffCapMs: 120000,
  // Timezone
  timeZone: '',
  // Stored values with no control
  calendarWeekColumnHeader: 'ddd M/D',
  shortDateFormat: 'MMM D YYYY',
  longDateFormat: 'dddd, MMMM D YYYY',
  timeFormat: 'h:mm A',
  showRelativeDates: true,
  enableColorImpairedMode: false,
  uiLanguage: 'en',
  showUnknownLeagueItems: false,
  showEventPath: false,
};

// The server refuses a save when one of these values is empty or longer
// than its limit. The page has no control to repair such a value, so it
// uses the default instead.
const HIDDEN_TEXT_LIMITS = {
  calendarWeekColumnHeader: 50,
  shortDateFormat: 50,
  longDateFormat: 50,
  timeFormat: 50,
  uiLanguage: 20,
} as const;

function withValidHiddenText(stored: Partial<UISettingsData>): Partial<UISettingsData> {
  const repaired = { ...stored };
  for (const key of Object.keys(HIDDEN_TEXT_LIMITS) as (keyof typeof HIDDEN_TEXT_LIMITS)[]) {
    const value = stored[key];
    if (typeof value !== 'string' || value.trim() === '' || value.length > HIDDEN_TEXT_LIMITS[key]) {
      repaired[key] = DEFAULT_SETTINGS[key];
    }
  }
  return repaired;
}

export default function UISettings({ showAdvanced: propShowAdvanced = false }: UISettingsProps) {
  // Show Advanced toggle - persisted per page to localStorage
  const [showAdvanced, setShowAdvanced] = useState(() => {
    const saved = localStorage.getItem('sportarr-showAdvanced-ui');
    return saved === 'true' || propShowAdvanced;
  });
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const [hasUnsavedChanges, setHasUnsavedChanges] = useState(false);
  const initialSettings = useRef<UISettingsData | null>(null);
  useUnsavedChanges(hasUnsavedChanges);
  const queryClient = useQueryClient();
  const [timezones, setTimezones] = useState<TimezoneInfo[]>([]);
  const [systemTimezone, setSystemTimezone] = useState<string>('');
  const [settings, setSettings] = useState<UISettingsData>(DEFAULT_SETTINGS);
  const [loadFailed, setLoadFailed] = useState(false);

  // Persist showAdvanced to localStorage when changed
  useEffect(() => {
    localStorage.setItem('sportarr-showAdvanced-ui', showAdvanced.toString());
  }, [showAdvanced]);

  // Load settings from API on mount
  useEffect(() => {
    loadSettings();
    loadTimezones();
  }, []);

  const loadTimezones = async () => {
    try {
      const response = await apiGet('/api/system/timezones');
      if (response.ok) {
        const data = await response.json();
        setTimezones(data.timezones || []);
        setSystemTimezone(data.currentTimeZone || '');
      }
    } catch (error) {
      console.error('Failed to load timezones:', error);
    }
  };

  // After a failed load the page holds defaults, and a save would write
  // them over every stored value. The failure is recorded and Save stays
  // off until a load succeeds.
  const loadSettings = async () => {
    setLoadFailed(false);
    try {
      const response = await apiGet('/api/settings');
      if (!response.ok) {
        setLoadFailed(true);
        return;
      }
      const data = await response.json();
      if (data.uiSettings) {
        const parsed = withValidHiddenText(JSON.parse(data.uiSettings));
        setSettings(prev => ({ ...prev, ...parsed }));
        initialSettings.current = { ...settings, ...parsed };
        setHasUnsavedChanges(false);
      }
    } catch (error) {
      console.error('Failed to load UI settings:', error);
      setLoadFailed(true);
    } finally {
      setLoading(false);
    }
  };

  // Detect changes
  useEffect(() => {
    if (!initialSettings.current) return;
    const hasChanges = JSON.stringify(settings) !== JSON.stringify(initialSettings.current);
    setHasUnsavedChanges(hasChanges);
  }, [settings]);

  // Note: In-app navigation blocking would require React Router's unstable_useBlocker
  // For now, we only block browser refresh/close via the useUnsavedChanges hook

  const handleSave = async () => {
    // Nothing was loaded, so the page holds defaults, not the stored values.
    if (!initialSettings.current) {
      toast.error('Settings Not Loaded', {
        description: 'Current settings could not be read. Reload the page before saving.',
      });
      return;
    }

    setSaving(true);
    try {
      // Send only the interface preferences. Reading the whole settings object
      // and putting all of it back overwrote anything another page had saved
      // in between with the copy read moments earlier.
      const saveResponse = await apiPut('/api/settings/ui', settings);

      if (saveResponse.ok) {
        initialSettings.current = settings;
        setHasUnsavedChanges(false);
        setGlobalBackoffCap(settings.queryBackoffCapMs);
        // Merged onto what is cached rather than replacing it. Written as a
        // fresh object this dropped the theme, and the hook that follows the
        // system theme in auto mode stops listening once it reads none.
        queryClient.setQueryData<UISettings>(UI_SETTINGS_QUERY_KEY, (prev) => ({
          ...prev,
          timeZone: settings.timeZone,
          eventViewMode: settings.eventViewMode,
          queryBackoffCapMs: settings.queryBackoffCapMs,
          theme: settings.theme,
        }));
      } else {
        // A refused save names the value that the server did not accept.
        const problem = await saveResponse.json().catch(() => null);
        const reasons = problem?.errors ? Object.values(problem.errors).flat() : [];
        toast.error('Save Failed', {
          description: typeof reasons[0] === 'string' ? reasons[0] : 'Failed to save UI settings.',
        });
      }
    } catch (error) {
      console.error('Failed to save UI settings:', error);
      toast.error('Save Failed', {
        description: 'Failed to save UI settings. Please try again.',
      });
    } finally {
      setSaving(false);
    }
  };

  const updateSetting = <K extends keyof UISettingsData>(key: K, value: UISettingsData[K]) => {
    setSettings(prev => ({ ...prev, [key]: value }));
    // The theme applies as soon as it is picked, so the choice is visible
    // before saving rather than after a reload.
    // Preview only. The saved choice is what gets remembered.
    if (key === 'theme') applyTheme(value as ThemeChoice);
  };

  if (loading) {
    return (
      <div className="max-w-4xl mx-auto">
        <div className="mb-8">
          <h2 className="text-3xl font-bold text-white mb-2">UI</h2>
          <p className="text-gray-400">User interface preferences and customization</p>
        </div>
        <div className="text-center py-12">
          <p className="text-gray-500">Loading UI settings...</p>
        </div>
      </div>
    );
  }

  return (
    <div>
      <SettingsHeader
        title="UI"
        subtitle="User interface preferences and customization"
        onSave={handleSave}
        isSaving={saving}
        saveDisabled={loadFailed}
        hasUnsavedChanges={hasUnsavedChanges}
        saveButtonText="Save Changes"
      >
        <label className="flex items-center space-x-2 cursor-pointer text-sm text-gray-300">
          <input
            type="checkbox"
            checked={showAdvanced}
            onChange={(e) => setShowAdvanced(e.target.checked)}
            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600 focus:ring-offset-gray-900"
          />
          <span>Show Advanced</span>
        </label>
      </SettingsHeader>

      <div className="max-w-4xl mx-auto px-6">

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

      {/* Calendar */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <div className="flex items-center mb-4">
          <CalendarIcon className="w-6 h-6 text-red-400 mr-3" />
          <h3 className="text-xl font-semibold text-white">Calendar</h3>
        </div>

        <div className="space-y-4">
          <div>
            <label className="block text-white font-medium mb-2">First Day of Week</label>
            <select
              value={settings.firstDayOfWeek}
              onChange={(e) => updateSetting('firstDayOfWeek', e.target.value)}
              className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
            >
              <option value="sunday">Sunday</option>
              <option value="monday">Monday</option>
            </select>
          </div>
        </div>
      </div>

      {/* Timezone */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <div className="flex items-center mb-4">
          <GlobeAltIcon className="w-6 h-6 text-red-400 mr-3" />
          <h3 className="text-xl font-semibold text-white">Timezone</h3>
        </div>

        <div className="space-y-4">
          <div>
            <label className="block text-white font-medium mb-2">Timezone</label>
            <select
              value={settings.timeZone}
              onChange={(e) => updateSetting('timeZone', e.target.value)}
              className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
            >
              <option value="">System Timezone ({systemTimezone || 'detecting...'})</option>
              {timezones.map((tz) => (
                <option key={tz.id} value={tz.id}>
                  {tz.displayName}
                </option>
              ))}
            </select>
            <p className="text-xs text-gray-500 mt-1">
              Timezone used for displaying event times in the calendar and schedule. Leave as "System Timezone" to use the server's timezone.
            </p>
            <div className="mt-2 p-3 bg-blue-950/30 border border-blue-900/50 rounded-lg">
              <p className="text-sm text-blue-300">
                <strong>Note:</strong> This setting controls how times are displayed in Sportarr. For Docker users, you can also set the TZ environment variable (e.g., TZ=America/New_York) in your container configuration.
              </p>
            </div>
          </div>
        </div>
      </div>

      {/* Style */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <div className="flex items-center mb-4">
          <PaintBrushIcon className="w-6 h-6 text-red-400 mr-3" />
          <h3 className="text-xl font-semibold text-white">Style</h3>
        </div>

        <div className="space-y-4">
          <div>
            <label className="block text-white font-medium mb-2">Theme</label>
            <select
              value={settings.theme}
              onChange={(e) => updateSetting('theme', e.target.value)}
              className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
            >
              <option value="auto">Auto (Follow System)</option>
              <option value="light">Light</option>
              <option value="dark">Dark</option>
            </select>
            <p className="text-xs text-gray-500 mt-1">
              Sportarr will match your system theme in auto mode
            </p>
          </div>
        </div>
      </div>

      {/* Display */}
      <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <div className="flex items-center mb-4">
          <EyeIcon className="w-6 h-6 text-red-400 mr-3" />
          <h3 className="text-xl font-semibold text-white">Display</h3>
        </div>

        <div className="space-y-4">
          <div>
            <label className="block text-white font-medium mb-2">Event View Mode</label>
            <select
              value={settings.eventViewMode}
              onChange={(e) => updateSetting('eventViewMode', e.target.value)}
              className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
            >
              <option value="auto">Auto (Spacious on wide screens, compact on narrow)</option>
              <option value="compact">Compact (Table rows)</option>
              <option value="spacious">Spacious (Cards)</option>
            </select>
            <p className="text-xs text-gray-500 mt-1">
              How events are displayed on league detail pages. Compact fits more events on screen using table rows. Auto switches based on screen width.
            </p>
          </div>
        </div>
      </div>

      {/* Advanced Network */}
      {showAdvanced && (
        <div className="mb-8 bg-gradient-to-br from-gray-900 to-black border border-yellow-900/30 rounded-lg p-6">
          <h3 className="text-xl font-semibold text-white mb-4">
            Network
            <span className="ml-2 px-2 py-0.5 bg-yellow-900/30 text-yellow-400 text-xs rounded">
              Advanced
            </span>
          </h3>

          <div>
            <label className="block text-white font-medium mb-2">Retry/Poll Backoff Cap (seconds)</label>
            <input
              type="number"
              min={1}
              max={600}
              step={1}
              value={Math.round(settings.queryBackoffCapMs / 1000)}
              onChange={(e) => {
                const parsedSeconds = Number.parseInt(e.target.value, 10);
                const safeSeconds = Number.isFinite(parsedSeconds) ? parsedSeconds : 120;
                const clampedSeconds = Math.min(Math.max(safeSeconds, 1), 600);
                updateSetting('queryBackoffCapMs', clampedSeconds * 1000);
              }}
              className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
            />
            <p className="text-xs text-gray-500 mt-1">
              Maximum delay used by exponential backoff for API retries and auto-refresh polling when requests are failing.
            </p>
          </div>
        </div>
      )}

      </div>
    </div>
  );
}

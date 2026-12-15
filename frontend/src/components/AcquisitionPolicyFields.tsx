// Per-league automatic acquisition windows (issue #281). Shared by the add
// league modal and the league detail editor so both save the same fields.
// The windows gate automatic acquisition only: manual search, manual grabs
// and manual DVR are the user's own actions and always work. No file is
// deleted and monitoring is untouched by any of these values.

export interface AcquisitionPolicyValues {
  missingEnabled: boolean;
  missingMaxAgeDays: number;
  upgradeEnabled: boolean;
  upgradeMaxAgeDays: number;
}

interface AcquisitionPolicyFieldsProps extends AcquisitionPolicyValues {
  onValuesChange: (values: AcquisitionPolicyValues) => void;
}

// The preset fills both windows once. After that the two inputs are
// independent: editing one never moves the other, and the preset is not a
// limit baked into the values.
const RECENT_14_DAYS = 14;

const INPUT_CLASS =
  'w-28 px-3 py-2 bg-black border border-red-900/30 rounded-lg text-white focus:outline-none focus:border-red-600 focus:ring-1 focus:ring-red-600';

export default function AcquisitionPolicyFields({
  missingEnabled,
  missingMaxAgeDays,
  upgradeEnabled,
  upgradeMaxAgeDays,
  onValuesChange,
}: AcquisitionPolicyFieldsProps) {
  const update = (patch: Partial<AcquisitionPolicyValues>) =>
    onValuesChange({ missingEnabled, missingMaxAgeDays, upgradeEnabled, upgradeMaxAgeDays, ...patch });

  const applyRecent14DaysPreset = () =>
    update({ missingMaxAgeDays: RECENT_14_DAYS, upgradeMaxAgeDays: RECENT_14_DAYS });

  return (
    <div className="mb-4" data-testid="acquisition-policy-fields">
      <div className="flex items-center justify-between gap-2 mb-2">
        <label className="block text-sm font-medium text-gray-300">
          Automatic Acquisition Windows
        </label>
        <button
          type="button"
          onClick={applyRecent14DaysPreset}
          className="px-3 py-1.5 bg-gray-700 hover:bg-gray-600 text-white text-xs font-medium rounded-lg transition-colors"
        >
          Recent 14 Days
        </button>
      </div>

      <div className="space-y-3">
        <label className="flex items-center gap-3 cursor-pointer">
          <input
            type="checkbox"
            checked={missingEnabled}
            onChange={(e) => update({ missingEnabled: e.target.checked })}
            className="w-5 h-5 bg-black border-2 border-gray-600 rounded text-red-600 focus:ring-red-600 focus:ring-offset-0 focus:ring-2"
          />
          <div>
            <div className="text-sm font-medium text-white">Automatic missing downloads</div>
            <div className="text-xs text-gray-400">Searches, RSS, pushed releases and backlog may acquire events that have no file yet</div>
          </div>
        </label>

        <div className="flex items-center gap-2">
          <input
            type="number"
            min={0}
            aria-label="Missing downloads window in days"
            value={missingMaxAgeDays}
            onChange={(e) => update({ missingMaxAgeDays: Math.max(0, Number(e.target.value) || 0) })}
            className={INPUT_CLASS}
          />
          <span className="text-sm text-gray-400">days old or newer (0 = unlimited)</span>
        </div>

        <label className="flex items-center gap-3 cursor-pointer">
          <input
            type="checkbox"
            checked={upgradeEnabled}
            onChange={(e) => update({ upgradeEnabled: e.target.checked })}
            className="w-5 h-5 bg-black border-2 border-gray-600 rounded text-red-600 focus:ring-red-600 focus:ring-offset-0 focus:ring-2"
          />
          <div>
            <div className="text-sm font-medium text-white">Automatic upgrade downloads</div>
            <div className="text-xs text-gray-400">Searches, RSS, pushed releases, backlog and automatic DVR may replace the file an event already has</div>
          </div>
        </label>

        <div className="flex items-center gap-2">
          <input
            type="number"
            min={0}
            aria-label="Upgrade window in days"
            value={upgradeMaxAgeDays}
            onChange={(e) => update({ upgradeMaxAgeDays: Math.max(0, Number(e.target.value) || 0) })}
            className={INPUT_CLASS}
          />
          <span className="text-sm text-gray-400">days old or newer (0 = unlimited)</span>
        </div>
      </div>

      <p className="text-xs text-gray-400 mt-2">
        These windows measure event age and stop automatic acquisition of older events.
        The age is checked when the automatic action runs, and an event exactly at the cutoff is still eligible.
        Manual search, manual grabs, regrab and manual DVR are your own actions and bypass the windows.
        No files are deleted and monitoring is unchanged.
      </p>
    </div>
  );
}

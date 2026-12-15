import { describe, it, expect, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import AcquisitionPolicyFields, { type AcquisitionPolicyValues } from '../AcquisitionPolicyFields';

const DEFAULTS: AcquisitionPolicyValues = {
  missingEnabled: true,
  missingMaxAgeDays: 0,
  upgradeEnabled: true,
  upgradeMaxAgeDays: 0,
};

function setup(values: AcquisitionPolicyValues = DEFAULTS) {
  const onValuesChange = vi.fn<(values: AcquisitionPolicyValues) => void>();
  const view = render(
    <AcquisitionPolicyFields {...values} onValuesChange={onValuesChange} />
  );
  return { onValuesChange, ...view };
}

describe('AcquisitionPolicyFields', () => {
  it('applies the Recent 14 Days preset to both windows', () => {
    const { onValuesChange } = setup();

    fireEvent.click(screen.getByRole('button', { name: 'Recent 14 Days' }));

    expect(onValuesChange).toHaveBeenCalledWith({
      missingEnabled: true,
      missingMaxAgeDays: 14,
      upgradeEnabled: true,
      upgradeMaxAgeDays: 14,
    });
  });

  it('keeps the two windows independent after the preset', () => {
    const preset = setup();
    fireEvent.click(screen.getByRole('button', { name: 'Recent 14 Days' }));

    // The parent stores 14 in both. Editing the missing window to 45
    // leaves the upgrade window at 14: the preset applied once and the
    // values are editable, not a hardcoded limit.
    const afterPreset: AcquisitionPolicyValues = {
      missingEnabled: true,
      missingMaxAgeDays: 14,
      upgradeEnabled: true,
      upgradeMaxAgeDays: 14,
    };
    preset.rerender(<AcquisitionPolicyFields {...afterPreset} onValuesChange={preset.onValuesChange} />);
    fireEvent.change(screen.getByLabelText('Missing downloads window in days'), { target: { value: '45' } });

    expect(preset.onValuesChange).toHaveBeenLastCalledWith({
      missingEnabled: true,
      missingMaxAgeDays: 45,
      upgradeEnabled: true,
      upgradeMaxAgeDays: 14,
    });

    preset.rerender(
      <AcquisitionPolicyFields
        missingEnabled
        missingMaxAgeDays={45}
        upgradeEnabled
        upgradeMaxAgeDays={14}
        onValuesChange={preset.onValuesChange}
      />
    );
    expect(screen.getByLabelText('Missing downloads window in days')).toHaveValue(45);
    expect(screen.getByLabelText('Upgrade window in days')).toHaveValue(14);
  });

  it('toggles each switch on its own', () => {
    const { onValuesChange, rerender } = setup();

    fireEvent.click(screen.getAllByRole('checkbox')[0]);
    expect(onValuesChange).toHaveBeenLastCalledWith({
      missingEnabled: false,
      missingMaxAgeDays: 0,
      upgradeEnabled: true,
      upgradeMaxAgeDays: 0,
    });

    // The parent stores the toggle, then the other switch turns on its own.
    rerender(
      <AcquisitionPolicyFields
        missingEnabled={false}
        missingMaxAgeDays={0}
        upgradeEnabled
        upgradeMaxAgeDays={0}
        onValuesChange={onValuesChange}
      />
    );
    fireEvent.click(screen.getAllByRole('checkbox')[1]);
    expect(onValuesChange).toHaveBeenLastCalledWith({
      missingEnabled: false,
      missingMaxAgeDays: 0,
      upgradeEnabled: false,
      upgradeMaxAgeDays: 0,
    });
  });

  it('clamps a negative window to zero', () => {
    const { onValuesChange } = setup({ ...DEFAULTS, missingMaxAgeDays: 14 });

    fireEvent.change(screen.getByLabelText('Missing downloads window in days'), { target: { value: '-5' } });

    expect(onValuesChange).toHaveBeenCalledWith({
      missingEnabled: true,
      missingMaxAgeDays: 0,
      upgradeEnabled: true,
      upgradeMaxAgeDays: 0,
    });
  });

  it('says plainly that no files are deleted and monitoring is unchanged', () => {
    setup();

    expect(screen.getByText(/No files are deleted and monitoring is unchanged\./)).toBeInTheDocument();
  });
});

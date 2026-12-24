import { beforeEach, describe, expect, it, vi } from 'vitest';
import { screen } from '@testing-library/react';
import { toast } from 'sonner';
import { renderWithProviders, userEvent } from '../../../test/test-utils';
import { apiGet, apiPut } from '../../../utils/api';
import UISettings from '../UISettings';

vi.mock('../../../utils/api', () => ({
  apiGet: vi.fn(),
  apiPut: vi.fn(),
}));

vi.mock('sonner', () => ({
  toast: { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() },
}));

const timezonesAnswer = { ok: true, json: async () => ({ timezones: [], currentTimeZone: 'UTC' }) } as Response;

const settingsAnswer = {
  ok: true,
  json: async () => ({
    uiSettings: JSON.stringify({
      firstDayOfWeek: 'sunday',
      theme: 'dark',
      eventViewMode: 'auto',
      timeZone: '',
      queryBackoffCapMs: 120000,
    }),
  }),
} as Response;

// Each entry answers one request for the settings, in order.
function mockSettingsRequests(...answers: (Response | Promise<Response>)[]) {
  let request = 0;
  vi.mocked(apiGet).mockImplementation(async (url: string) => {
    if (url === '/api/system/timezones') return timezonesAnswer;
    const answer = answers[Math.min(request, answers.length - 1)];
    request += 1;
    return answer;
  });
}

const saveButton = async () => (await screen.findAllByRole('button', { name: 'Save Changes' }))[0];

describe('UI settings save', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    localStorage.clear();
  });

  it('shows the reason when the server refuses a save', async () => {
    const user = userEvent.setup();
    mockSettingsRequests(settingsAnswer);
    vi.mocked(apiPut).mockResolvedValue({
      ok: false,
      json: async () => ({ errors: { TimeZone: ['Time zone must be empty or a known IANA time zone id.'] } }),
    } as Response);
    renderWithProviders(<UISettings />);
    await screen.findByText('First Day of Week');

    await user.click(await saveButton());

    await vi.waitFor(() =>
      expect(toast.error).toHaveBeenCalledWith('Save Failed', {
        description: 'Time zone must be empty or a known IANA time zone id.',
      })
    );
  });

  it('shows a plain message when a failed save gives no reason', async () => {
    const user = userEvent.setup();
    mockSettingsRequests(settingsAnswer);
    vi.mocked(apiPut).mockResolvedValue({
      ok: false,
      json: async () => {
        throw new Error('not JSON');
      },
    } as unknown as Response);
    renderWithProviders(<UISettings />);
    await screen.findByText('First Day of Week');

    await user.click(await saveButton());

    await vi.waitFor(() =>
      expect(toast.error).toHaveBeenCalledWith('Save Failed', { description: 'Failed to save UI settings.' })
    );
  });

  it('keeps Save off until the settings load', async () => {
    const user = userEvent.setup();
    mockSettingsRequests({ ok: false } as Response, settingsAnswer);
    renderWithProviders(<UISettings />);

    expect(await screen.findByText('Settings could not be loaded')).toBeInTheDocument();
    expect(await saveButton()).toBeDisabled();

    await user.click(screen.getByRole('button', { name: 'Try Again' }));

    await vi.waitFor(() => expect(screen.queryByText('Settings could not be loaded')).not.toBeInTheDocument());
    await vi.waitFor(async () => expect(await saveButton()).toBeEnabled());
    expect(apiPut).not.toHaveBeenCalled();
  });

  it('does not save while a second load is still pending', async () => {
    const user = userEvent.setup();
    let finishSecondLoad!: (answer: Response) => void;
    const secondLoad = new Promise<Response>((resolve) => {
      finishSecondLoad = resolve;
    });
    mockSettingsRequests({ ok: false } as Response, secondLoad);
    renderWithProviders(<UISettings />);
    await user.click(await screen.findByRole('button', { name: 'Try Again' }));

    await user.click(await saveButton());

    expect(apiPut).not.toHaveBeenCalled();
    expect(toast.error).toHaveBeenCalledWith('Settings Not Loaded', {
      description: 'Current settings could not be read. Reload the page before saving.',
    });
    finishSecondLoad(settingsAnswer);
  });
});

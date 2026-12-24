import { beforeEach, describe, expect, it, vi } from 'vitest';
import { screen } from '@testing-library/react';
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

// The server stores these values, and no code reads them.
const STORED_WITHOUT_CONTROL = {
  calendarWeekColumnHeader: 'ddd D/M',
  shortDateFormat: 'YYYY-MM-DD',
  longDateFormat: 'D MMMM YYYY',
  timeFormat: 'HH:mm',
  showRelativeDates: false,
  enableColorImpairedMode: true,
  uiLanguage: 'de',
  showUnknownLeagueItems: true,
  showEventPath: true,
};

function mockServer(stored: Record<string, unknown> = {}) {
  vi.mocked(apiGet).mockImplementation(async (url: string) => {
    if (url === '/api/system/timezones') {
      return { ok: true, json: async () => ({ timezones: [], currentTimeZone: 'UTC' }) } as Response;
    }
    return {
      ok: true,
      json: async () => ({
        uiSettings: JSON.stringify({
          firstDayOfWeek: 'sunday',
          theme: 'dark',
          eventViewMode: 'auto',
          timeZone: '',
          queryBackoffCapMs: 120000,
          ...STORED_WITHOUT_CONTROL,
          ...stored,
        }),
      }),
    } as Response;
  });
}

async function changeFirstDayAndSave(user: ReturnType<typeof userEvent.setup>) {
  await user.selectOptions(await screen.findByDisplayValue('Sunday'), 'monday');
  await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);
  await vi.waitFor(() => expect(apiPut).toHaveBeenCalled());
  return vi.mocked(apiPut).mock.calls[0];
}

describe('UI settings with no control', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    localStorage.clear();
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({ success: true }) } as Response);
  });

  it('shows a control only for a setting that has an effect', async () => {
    const user = userEvent.setup();
    mockServer();
    renderWithProviders(<UISettings />);

    expect(await screen.findByText('First Day of Week')).toBeInTheDocument();
    expect(screen.getByText('Theme')).toBeInTheDocument();
    expect(screen.getByText('Event View Mode')).toBeInTheDocument();
    await user.click(screen.getByLabelText('Show Advanced'));
    expect(screen.getByText('Retry/Poll Backoff Cap (seconds)')).toBeInTheDocument();

    for (const label of [
      'Week Column Header',
      'Short Date Format',
      'Long Date Format',
      'Time Format',
      'Show Relative Dates',
      'Enable Color-Impaired Mode',
      'UI Language',
      'Show Unknown League Items',
      'Show Event Path',
      'Date/Time Format Tokens',
    ]) {
      expect(screen.queryByText(label)).not.toBeInTheDocument();
    }
  });

  it('sends the stored values back unchanged on a save', async () => {
    const user = userEvent.setup();
    mockServer();
    renderWithProviders(<UISettings />);

    const [url, body] = await changeFirstDayAndSave(user);

    expect(url).toBe('/api/settings/ui');
    expect(body).toMatchObject({ firstDayOfWeek: 'monday', ...STORED_WITHOUT_CONTROL });
  });

  it('sends the default for a stored value that the server would refuse', async () => {
    const user = userEvent.setup();
    mockServer({ calendarWeekColumnHeader: '', timeFormat: '   ', uiLanguage: 'x'.repeat(21) });
    renderWithProviders(<UISettings />);

    const [, body] = await changeFirstDayAndSave(user);

    expect(body).toMatchObject({
      ...STORED_WITHOUT_CONTROL,
      calendarWeekColumnHeader: 'ddd M/D',
      timeFormat: 'h:mm A',
      uiLanguage: 'en',
    });
  });

  it('keeps a stored value that is exactly as long as the server allows', async () => {
    const user = userEvent.setup();
    const atTheLimit = { shortDateFormat: 'D'.repeat(50), uiLanguage: 'x'.repeat(20) };
    mockServer(atTheLimit);
    renderWithProviders(<UISettings />);

    const [, body] = await changeFirstDayAndSave(user);

    expect(body).toMatchObject(atTheLimit);
  });
});

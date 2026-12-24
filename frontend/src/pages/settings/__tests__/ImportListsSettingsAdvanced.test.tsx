import { beforeEach, describe, expect, it, vi } from 'vitest';
import { screen } from '@testing-library/react';
import { renderWithProviders, userEvent } from '../../../test/test-utils';
import { apiGet, apiPost } from '../../../utils/api';
import ImportListsSettings from '../ImportListsSettings';

vi.mock('../../../utils/api', () => ({
  apiGet: vi.fn(),
  apiPost: vi.fn(),
  apiPut: vi.fn(),
  apiDelete: vi.fn(),
}));

const API_KEY = 'API Key (Optional)';
const MINIMUM_DAYS = 'Minimum Days Before Event';
const LEAGUE_FILTER = 'League/Organization Filter (Optional)';

const CUSTOM_API = '1';
const SPORTARR_LIST = '6';

function mockServer() {
  vi.mocked(apiGet).mockImplementation(async (url: string) => {
    const answers: Record<string, unknown> = {
      '/api/importlist': [],
      '/api/qualityprofile': [{ id: 1, name: 'HD' }],
      '/api/rootfolder': [{ path: '/data' }],
      '/api/tag': [],
    };
    return { ok: true, json: async () => answers[url] ?? [] } as Response;
  });
}

type User = ReturnType<typeof userEvent.setup>;

// The form covers the page header in the app, so the toggle is set first.
async function openForm(user: User, { advanced }: { advanced: boolean }) {
  renderWithProviders(<ImportListsSettings />);
  const add = await screen.findByRole('button', { name: 'Add Import List' });
  if (advanced) await user.click(screen.getByLabelText('Show Advanced'));
  await user.click(add);
  expect(screen.getByText('Quality Profile *')).toBeInTheDocument();
}

const pickListType = (user: User, value: string) =>
  user.selectOptions(screen.getByDisplayValue(/^RSS Feed/), value);

describe('Import list advanced fields', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    localStorage.clear();
    mockServer();
  });

  it('stay hidden while Show Advanced is off', async () => {
    const user = userEvent.setup();
    await openForm(user, { advanced: false });

    await pickListType(user, CUSTOM_API);

    for (const field of [API_KEY, MINIMUM_DAYS, LEAGUE_FILTER]) {
      expect(screen.queryByText(field)).not.toBeInTheDocument();
    }
  });

  it('show the two filters, and no API key, for a feed list', async () => {
    const user = userEvent.setup();
    await openForm(user, { advanced: true });

    expect(screen.getByText(MINIMUM_DAYS)).toBeInTheDocument();
    expect(screen.getByText(LEAGUE_FILTER)).toBeInTheDocument();
    expect(screen.queryByText(API_KEY)).not.toBeInTheDocument();
  });

  it('show the API key for a Custom API list', async () => {
    const user = userEvent.setup();
    await openForm(user, { advanced: true });

    await pickListType(user, CUSTOM_API);

    expect(screen.getByText(API_KEY)).toBeInTheDocument();
    expect(screen.getByText(MINIMUM_DAYS)).toBeInTheDocument();
    expect(screen.getByText(LEAGUE_FILTER)).toBeInTheDocument();
  });

  it('show nothing for a Sportarr List, which uses none of them', async () => {
    const user = userEvent.setup();
    await openForm(user, { advanced: true });

    await pickListType(user, SPORTARR_LIST);

    for (const field of [API_KEY, MINIMUM_DAYS, LEAGUE_FILTER]) {
      expect(screen.queryByText(field)).not.toBeInTheDocument();
    }
  });

  it('are sent when the list is saved', async () => {
    const user = userEvent.setup();
    vi.mocked(apiPost).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
    await openForm(user, { advanced: true });

    await pickListType(user, CUSTOM_API);
    await user.type(screen.getByPlaceholderText('e.g., Motorsport Schedule, Football Events'), 'Fights');
    await user.type(screen.getByPlaceholderText('https://example.com/events.rss'), 'https://lists.test/events.json');
    await user.type(screen.getByPlaceholderText('API key if required'), 'list-key');
    await user.type(screen.getByPlaceholderText('e.g., UFC, PFL'), 'UFC');
    const minimumDays = screen.getByDisplayValue('0');
    await user.clear(minimumDays);
    await user.type(minimumDays, '3');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await vi.waitFor(() => expect(apiPost).toHaveBeenCalled());
    const [url, body] = vi.mocked(apiPost).mock.calls[0];
    expect(url).toBe('/api/importlist');
    expect(body).toMatchObject({
      listType: 1,
      apiKey: 'list-key',
      minimumDaysBeforeEvent: 3,
      leagueFilter: 'UFC',
    });
  });

  it('keep the Show Advanced choice for the next visit', async () => {
    const user = userEvent.setup();
    const firstVisit = renderWithProviders(<ImportListsSettings />);
    await user.click(await screen.findByLabelText('Show Advanced'));
    firstVisit.unmount();

    renderWithProviders(<ImportListsSettings />);

    expect(await screen.findByLabelText('Show Advanced')).toBeChecked();
  });
});

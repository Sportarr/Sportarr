import { beforeEach, describe, expect, it, vi } from 'vitest';
import { screen } from '@testing-library/react';
import { renderWithProviders, userEvent } from '../../../test/test-utils';
import { apiGet, apiPost, apiPut } from '../../../utils/api';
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

function mockServer(lists: unknown[] = []) {
  vi.mocked(apiGet).mockImplementation(async (url: string) => {
    const answers: Record<string, unknown> = {
      '/api/importlist': lists,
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

const storedList = (over: Record<string, unknown>) => ({
  id: 7,
  name: 'Fights',
  enabled: true,
  listType: 1,
  url: 'https://lists.test/events.json',
  apiKey: 'stored-key',
  qualityProfileId: 1,
  rootFolderPath: '/data',
  monitorEvents: true,
  searchOnAdd: false,
  tags: [],
  minimumDaysBeforeEvent: 0,
  ...over,
});

async function openEditForm(user: User, list: unknown, { advanced }: { advanced: boolean }) {
  mockServer([list]);
  vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
  renderWithProviders(<ImportListsSettings />);
  const edit = await screen.findByTitle('Edit');
  if (advanced) await user.click(screen.getByLabelText('Show Advanced'));
  await user.click(edit);
  expect(screen.getByRole('heading', { name: 'Edit Import List' })).toBeInTheDocument();
}

// Save stays off until the list has a name and an address.
async function nameTheList(user: User) {
  await user.type(screen.getByPlaceholderText('e.g., Motorsport Schedule, Football Events'), 'Fights');
  await user.type(screen.getByPlaceholderText('https://example.com/events.rss'), 'https://lists.test/events.json');
}

const savedList = async () => {
  await vi.waitFor(() => expect(apiPut).toHaveBeenCalled());
  const [url, body] = vi.mocked(apiPut).mock.calls[0];
  expect(url).toBe('/api/importlist/7');
  return body as Record<string, unknown>;
};

describe('Import list API key', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    localStorage.clear();
    mockServer();
  });

  it('is not saved with a list type that does not use it', async () => {
    const user = userEvent.setup();
    vi.mocked(apiPost).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
    await openForm(user, { advanced: true });

    await nameTheList(user);
    await pickListType(user, CUSTOM_API);
    await user.type(screen.getByPlaceholderText('API key if required'), 'typed-key');
    await user.selectOptions(screen.getByDisplayValue(/^Custom API/), '2');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await vi.waitFor(() => expect(apiPost).toHaveBeenCalled());
    const body = vi.mocked(apiPost).mock.calls[0][1] as Record<string, unknown>;
    expect(body.listType).toBe(2);
    expect(body.apiKey).toBeUndefined();
  });

  it('comes back when the type returns to Custom API before the save', async () => {
    const user = userEvent.setup();
    vi.mocked(apiPost).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
    await openForm(user, { advanced: true });

    await nameTheList(user);
    await pickListType(user, CUSTOM_API);
    await user.type(screen.getByPlaceholderText('API key if required'), 'typed-key');
    await user.selectOptions(screen.getByDisplayValue(/^Custom API/), '2');
    await user.selectOptions(screen.getByDisplayValue(/^Calendar\/iCal/), CUSTOM_API);

    expect(screen.getByPlaceholderText('API key if required')).toHaveValue('typed-key');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(apiPost).toHaveBeenCalled());
    expect(vi.mocked(apiPost).mock.calls[0][1]).toMatchObject({ listType: 1, apiKey: 'typed-key' });
  });

  it('shows the stored key when a Custom API list is edited', async () => {
    const user = userEvent.setup();
    await openEditForm(user, storedList({}), { advanced: true });

    expect(screen.getByPlaceholderText('API key if required')).toHaveValue('stored-key');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    expect(await savedList()).toMatchObject({ listType: 1, apiKey: 'stored-key' });
  });

  it('stays stored when a Custom API list is edited with Show Advanced off', async () => {
    const user = userEvent.setup();
    await openEditForm(user, storedList({}), { advanced: false });

    expect(screen.queryByText(API_KEY)).not.toBeInTheDocument();
    await user.clear(screen.getByDisplayValue('Fights'));
    await user.type(screen.getByPlaceholderText('e.g., Motorsport Schedule, Football Events'), 'Cards');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    expect(await savedList()).toMatchObject({ name: 'Cards', listType: 1, apiKey: 'stored-key' });
  });

  it('is dropped when a stored list of another type is saved', async () => {
    const user = userEvent.setup();
    await openEditForm(user, storedList({ listType: 6, apiKey: 'left-over-key' }), { advanced: true });

    for (const field of [API_KEY, MINIMUM_DAYS, LEAGUE_FILTER]) {
      expect(screen.queryByText(field)).not.toBeInTheDocument();
    }
    await user.click(screen.getByRole('button', { name: 'Save' }));

    const body = await savedList();
    expect(body.listType).toBe(6);
    expect(body.apiKey).toBeUndefined();
  });
});

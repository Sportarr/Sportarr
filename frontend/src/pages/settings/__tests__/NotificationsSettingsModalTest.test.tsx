import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, screen, waitFor, within } from '@testing-library/react';
import { renderWithProviders, userEvent } from '../../../test/test-utils';
import NotificationsSettings from '../NotificationsSettings';

const api = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn(), put: vi.fn(), del: vi.fn() }));

vi.mock('../../../utils/api', () => ({
  apiGet: api.get,
  apiPost: api.post,
  apiPut: api.put,
  apiDelete: api.del,
}));

const jfRow = {
  id: 7,
  name: 'Jellyfin',
  implementation: 'Jellyfin',
  enabled: true,
  onGrab: true,
  configJson: JSON.stringify({ host: 'http://192.168.1.10:8096', apiKey: 'jfkey' }),
};

const embyRow = {
  id: 8,
  name: 'Emby',
  implementation: 'Emby',
  enabled: true,
  onGrab: true,
  configJson: JSON.stringify({ host: 'http://192.168.1.20:8096', apiKey: 'embykey' }),
};

const connected = { success: true, message: 'Connected to Jellyfin (v10.10)' };

function response(body: unknown) {
  return { ok: true, json: async () => body };
}

// Let every pending promise (apiPost, response.json, setState) settle inside act.
async function flush() {
  await act(async () => {
    await new Promise((resolve) => setTimeout(resolve, 0));
  });
}

function modal() {
  const heading = screen.getByRole('heading', { name: /^Edit / });
  const root = heading.closest('div.fixed') as HTMLElement | null;
  if (!root) throw new Error('modal root not found');
  return root;
}

beforeEach(() => {
  api.get.mockReset().mockImplementation(async (url: string) =>
    response(url === '/api/notification' ? [jfRow, embyRow] : [])
  );
  api.post.mockReset().mockResolvedValue(response({ success: true, message: 'ok' }));
  api.put.mockReset().mockResolvedValue(response({}));
  api.del.mockReset().mockResolvedValue(response({}));
});

describe('notification modal testing', () => {
  it('tests the edited host before saving', async () => {
    const user = userEvent.setup();
    renderWithProviders(<NotificationsSettings />);
    await screen.findByRole('heading', { level: 4, name: 'Jellyfin' });

    await user.click(screen.getAllByTitle('Edit')[0]);
    const host = await screen.findByPlaceholderText('http://localhost:8096');
    await user.clear(host);
    await user.type(host, 'http://192.168.1.99:8096');

    await user.click(within(modal()).getByText('Test'));
    await waitFor(() => expect(api.post).toHaveBeenCalledWith('/api/notification/test', expect.anything()));

    const call = api.post.mock.calls.find((c) => c[0] === '/api/notification/test');
    expect(call).toBeDefined();
    expect(JSON.parse(call![1].configJson).host).toBe('http://192.168.1.99:8096');
    expect(api.post).not.toHaveBeenCalledWith('/api/notification/7/test', {});
    await flush();
  });

  it('a prior list test shows no message in the edit dialog', async () => {
    api.post.mockResolvedValue(response(connected));
    const user = userEvent.setup();
    renderWithProviders(<NotificationsSettings />);
    await screen.findByRole('heading', { level: 4, name: 'Jellyfin' });

    await user.click(screen.getAllByTitle('Test')[0]);
    await waitFor(() => expect(api.post).toHaveBeenCalledWith('/api/notification/7/test', {}));
    await flush();

    await user.click(screen.getAllByTitle('Edit')[1]);
    expect(screen.queryByText(connected.message)).toBeNull();
  });

  it('a prior list test shows no message in the add dialog', async () => {
    api.post.mockResolvedValue(response(connected));
    const user = userEvent.setup();
    renderWithProviders(<NotificationsSettings />);
    await screen.findByRole('heading', { level: 4, name: 'Jellyfin' });

    await user.click(screen.getAllByTitle('Test')[0]);
    await waitFor(() => expect(api.post).toHaveBeenCalledWith('/api/notification/7/test', {}));
    await flush();

    await user.click(screen.getByRole('button', { name: /Add Notification/i }));
    await user.click(screen.getByRole('button', { name: /Jellyfin/ }));
    expect(screen.queryByText(connected.message)).toBeNull();
  });

  it('list bell still tests the saved row', async () => {
    const user = userEvent.setup();
    renderWithProviders(<NotificationsSettings />);
    await screen.findByRole('heading', { level: 4, name: 'Jellyfin' });

    await user.click(screen.getAllByTitle('Test')[0]);
    await waitFor(() => expect(api.post).toHaveBeenCalledWith('/api/notification/7/test', {}));
    await flush();
  });
});
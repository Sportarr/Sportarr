import { beforeEach, describe, expect, it, vi } from 'vitest';
import { screen } from '@testing-library/react';
import { toast } from 'sonner';
import { renderWithProviders, userEvent } from '../../../test/test-utils';
import { apiGet, apiPut } from '../../../utils/api';
import GeneralSettings from '../GeneralSettings';

vi.mock('../../../utils/api', () => ({
  apiGet: vi.fn(),
  apiPost: vi.fn(),
  apiPut: vi.fn(),
  apiDelete: vi.fn(),
}));

vi.mock('sonner', () => ({
  toast: { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() },
}));

const REQUIRED_ERROR = 'Trusted proxies is required for External authentication. Enter the address of your reverse proxy.';

function mockServer(security: Record<string, unknown>, forwarded = true) {
  vi.mocked(apiGet).mockImplementation(async (url: string) => {
    if (url === '/api/settings/connection-peer') {
      return { ok: true, json: async () => ({ address: '172.18.0.2', forwarded }) } as Response;
    }
    if (url === '/api/update/status') {
      return { ok: false, json: async () => ({}) } as Response;
    }
    return {
      ok: true,
      json: async () => ({
        securitySettings: JSON.stringify({
          authenticationMethod: 'none',
          authenticationRequired: 'disabledforlocaladdresses',
          username: '',
          password: '',
          apiKey: 'key',
          certificateValidation: 'enabled',
          trustedProxies: '',
          ...security,
        }),
      }),
    } as Response;
  });
}

describe('Trusted proxies', () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it('shows the field only for External authentication', async () => {
    const user = userEvent.setup();
    mockServer({});
    renderWithProviders(<GeneralSettings />);

    const method = await screen.findByRole('combobox', { name: /Authentication Method/ });
    expect(screen.queryByLabelText('Trusted proxies')).not.toBeInTheDocument();

    await user.selectOptions(method, 'external');

    expect(screen.getByLabelText('Trusted proxies')).toBeInTheDocument();
    expect(screen.getByText('Addresses of your reverse proxy. Sign-in headers from any other address are ignored.')).toBeInTheDocument();
    expect(screen.getByText(/Your proxy must remove these headers from client requests: X-Forwarded-User, X-Auth-Request-User, Remote-User, X-Authentik-Username, X-Remote-User, X-WebAuth-User/)).toBeInTheDocument();
  });

  it('does not fill in a direct connection and says to use the proxy', async () => {
    const user = userEvent.setup();
    mockServer({ authenticationMethod: 'external', trustedProxies: '' }, false);
    renderWithProviders(<GeneralSettings />);

    const field = await screen.findByLabelText('Trusted proxies');
    await user.click(screen.getByRole('button', { name: "Use this connection's address" }));

    expect(await screen.findByText('Open this page through your proxy, then try again.')).toBeInTheDocument();
    expect(field).toHaveValue('');
  });

  it('fills in the address of this connection and sends it on save', async () => {
    const user = userEvent.setup();
    mockServer({ authenticationMethod: 'external', trustedProxies: '10.0.0.5' });
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({ success: true }) } as Response);
    renderWithProviders(<GeneralSettings />);

    const field = await screen.findByLabelText('Trusted proxies');
    await user.click(screen.getByRole('button', { name: "Use this connection's address" }));
    await vi.waitFor(() => expect(field).toHaveValue('10.0.0.5, 172.18.0.2'));

    // A second click adds nothing.
    await user.click(screen.getByRole('button', { name: "Use this connection's address" }));
    const peerCalls = () => vi.mocked(apiGet).mock.calls.filter(([url]) => url === '/api/settings/connection-peer').length;
    await vi.waitFor(() => expect(peerCalls()).toBe(2));
    await vi.waitFor(() => expect(field).toHaveValue('10.0.0.5, 172.18.0.2'));

    await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);
    await vi.waitFor(() => expect(apiPut).toHaveBeenCalled());
    const body = vi.mocked(apiPut).mock.calls[0][1] as { securitySettings: string };
    expect(JSON.parse(body.securitySettings).trustedProxies).toBe('10.0.0.5, 172.18.0.2');
  });

  it('shows the server error when External is saved with no trusted proxies', async () => {
    const user = userEvent.setup();
    mockServer({});
    vi.mocked(apiPut).mockResolvedValue({ ok: false, json: async () => ({ error: REQUIRED_ERROR }) } as Response);
    renderWithProviders(<GeneralSettings />);

    await user.selectOptions(await screen.findByRole('combobox', { name: /Authentication Method/ }), 'external');
    await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);

    await vi.waitFor(() => expect(toast.error).toHaveBeenCalledWith('Save Failed', { description: REQUIRED_ERROR }));
  });
});

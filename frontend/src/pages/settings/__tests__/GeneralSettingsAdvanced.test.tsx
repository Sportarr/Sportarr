import { beforeEach, describe, expect, it, vi } from 'vitest';
import { screen } from '@testing-library/react';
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

// The server sends this text in place of a stored password.
const MASKED = '••••••••';

// The server stores the SSL and proxy values, and no code reads them.
const HOST = {
  bindAddress: '*',
  port: 1867,
  urlBase: '',
  instanceName: 'Sportarr',
  enableSsl: true,
  sslPort: 9443,
  sslCertPath: '/config/cert.pfx',
  sslCertPassword: MASKED,
};

const PROXY = {
  useProxy: true,
  proxyType: 'socks5',
  proxyHostname: 'proxy.lan',
  proxyPort: 1080,
  proxyUsername: 'user',
  proxyPassword: MASKED,
  proxyBypassFilter: '*.lan',
  proxyBypassLocalAddresses: false,
};

function mockServer() {
  vi.mocked(apiGet).mockImplementation(async (url: string) => {
    if (url === '/api/update/status') {
      return { ok: false, json: async () => ({}) } as Response;
    }
    return {
      ok: true,
      json: async () => ({
        hostSettings: JSON.stringify(HOST),
        securitySettings: JSON.stringify({
          authenticationMethod: 'none',
          authenticationRequired: 'disabledforlocaladdresses',
          username: '',
          password: '',
          apiKey: 'key',
          certificateValidation: 'enabled',
          trustedProxies: '',
        }),
        proxySettings: JSON.stringify(PROXY),
      }),
    } as Response;
  });
}

describe('General settings advanced view', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    localStorage.clear();
  });

  it('shows Certificate Validation only while Show Advanced is on', async () => {
    const user = userEvent.setup();
    mockServer();
    renderWithProviders(<GeneralSettings />);

    expect(await screen.findByText('Instance Name')).toBeInTheDocument();
    expect(screen.queryByText('Certificate Validation')).not.toBeInTheDocument();

    await user.click(screen.getByLabelText('Show Advanced'));
    expect(screen.getByText('Certificate Validation')).toBeInTheDocument();

    await user.click(screen.getByLabelText('Show Advanced'));
    expect(screen.queryByText('Certificate Validation')).not.toBeInTheDocument();
  });

  it('keeps the Show Advanced choice for the next visit', async () => {
    const user = userEvent.setup();
    mockServer();
    const firstVisit = renderWithProviders(<GeneralSettings />);
    await screen.findByText('Instance Name');
    await user.click(screen.getByLabelText('Show Advanced'));
    firstVisit.unmount();

    renderWithProviders(<GeneralSettings />);

    expect(await screen.findByText('Certificate Validation')).toBeInTheDocument();
    expect(screen.getByLabelText('Show Advanced')).toBeChecked();
  });

  it('sends a new Certificate Validation choice on a save', async () => {
    const user = userEvent.setup();
    mockServer();
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({ success: true }) } as Response);
    renderWithProviders(<GeneralSettings />);

    await screen.findByText('Instance Name');
    await user.click(screen.getByLabelText('Show Advanced'));
    await user.selectOptions(screen.getByDisplayValue('Enabled'), 'disabledforlocaladdresses');
    await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);

    await vi.waitFor(() => expect(apiPut).toHaveBeenCalled());
    const body = vi.mocked(apiPut).mock.calls[0][1] as { securitySettings: string };
    expect(JSON.parse(body.securitySettings).certificateValidation).toBe('disabledforlocaladdresses');
  });

  it('shows no SSL or proxy control', async () => {
    const user = userEvent.setup();
    mockServer();
    renderWithProviders(<GeneralSettings />);

    await screen.findByText('Instance Name');
    await user.click(screen.getByLabelText('Show Advanced'));
    expect(screen.getByText('Certificate Validation')).toBeInTheDocument();

    for (const label of [
      'Enable SSL',
      'SSL Port',
      'SSL Certificate Path',
      'SSL Certificate Password',
      'Proxy Settings',
      'Use Proxy',
      'Proxy Type',
      'Ignored Addresses',
      'Bypass Proxy for Local Addresses',
    ]) {
      expect(screen.queryByText(label)).not.toBeInTheDocument();
    }
  });

  it('shows no Launch Browser control', async () => {
    mockServer();
    renderWithProviders(<GeneralSettings />);

    expect(await screen.findByText('Instance Name')).toBeInTheDocument();
    expect(screen.queryByText('Launch Browser on Startup')).not.toBeInTheDocument();
  });

  it('sends the stored SSL and proxy values back unchanged on a save', async () => {
    const user = userEvent.setup();
    mockServer();
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({ success: true }) } as Response);
    renderWithProviders(<GeneralSettings />);

    const instanceName = await screen.findByDisplayValue('Sportarr');
    await user.clear(instanceName);
    await user.type(instanceName, 'Den');
    await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);

    await vi.waitFor(() => expect(apiPut).toHaveBeenCalled());
    const [url, body] = vi.mocked(apiPut).mock.calls[0] as [string, { hostSettings: string; proxySettings: string }];
    expect(url).toBe('/api/settings');
    expect(JSON.parse(body.hostSettings)).toEqual({ ...HOST, instanceName: 'Den' });
    expect(JSON.parse(body.proxySettings)).toEqual(PROXY);
  });
});

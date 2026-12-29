import { beforeEach, describe, expect, it, vi } from 'vitest';
import { screen, waitFor } from '@testing-library/react';
import { toast } from 'sonner';
import { renderWithProviders, userEvent } from '../../../test/test-utils';
import { apiGet, apiPost, apiPut } from '../../../utils/api';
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

const SSO = {
  providerType: 'oidc',
  providerName: 'Authentik',
  issuer: 'https://id.test/',
  authorizeUrl: '',
  tokenUrl: '',
  userInfoUrl: '',
  idField: 'id',
  scopes: '',
  clientId: 'sportarr',
  clientSecret: '••••••••',
  appUrl: 'https://sportarr.example.com',
  allowPassword: false,
  accounts: [{ providerKey: 'https://id.test/', subject: 'subject-jane', label: 'Jane Example' }],
  testId: null,
  passwordSet: false,
};

function mockServer(security: Record<string, unknown>) {
  vi.mocked(apiGet).mockImplementation(async (url: string) => {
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

describe('single sign-on on the general settings page', () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it('offers the method and shows its section only for it', async () => {
    const user = userEvent.setup();
    mockServer({});
    renderWithProviders(<GeneralSettings />);

    const method = await screen.findByRole('combobox', { name: /Authentication Method/ });
    expect(screen.queryByLabelText('Issuer address')).not.toBeInTheDocument();

    await user.selectOptions(method, 'sso');

    expect(screen.getByRole('option', { name: 'Single sign-on' })).toBeInTheDocument();
    expect(screen.getByLabelText('Issuer address')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Sign in to test' })).toBeInTheDocument();
    expect(screen.getByText(/Only the accounts on the list below get in/)).toBeInTheDocument();
    // The rule for local addresses belongs to Forms and Basic.
    expect(screen.queryByText('Authentication Required')).not.toBeInTheDocument();

    await user.selectOptions(method, 'forms');

    expect(screen.queryByLabelText('Issuer address')).not.toBeInTheDocument();
  });

  it('lets no test of a section that went away start a sign-in', async () => {
    const user = userEvent.setup();
    mockServer({ authenticationMethod: 'sso', sso: SSO });
    const readSettings = vi.mocked(apiGet).getMockImplementation() as (url: string) => Promise<Response>;
    vi.mocked(apiGet).mockImplementation(async (url: string) =>
      url.startsWith('/api/settings/sso/test')
        ? ({ ok: true, status: 200, json: async () => ({ status: 'pending' }) } as Response)
        : readSettings(url),
    );
    const tabs: { opener: unknown; location: { href: string }; close: ReturnType<typeof vi.fn> }[] = [];
    const open = vi.spyOn(window, 'open').mockImplementation(() => {
      const tab = { opener: window as unknown, location: { href: 'about:blank' }, close: vi.fn() };
      tabs.push(tab);
      return tab as unknown as Window;
    });
    // The server prepares the first test slowly.
    let prepareFirst: (response: Response) => void = () => {};
    vi.mocked(apiPost)
      .mockImplementationOnce(() => new Promise<Response>(resolve => { prepareFirst = resolve; }))
      .mockResolvedValueOnce({ ok: true, json: async () => ({ testId: 'test-new', startUrl: '/start-new' }) } as Response);

    try {
      renderWithProviders(<GeneralSettings />);
      const method = await screen.findByRole('combobox', { name: /Authentication Method/ });
      await screen.findByLabelText('Issuer address');

      await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
      // Another method takes the section away, and single sign-on brings a new one.
      await user.selectOptions(method, 'forms');
      await user.selectOptions(method, 'sso');
      await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
      await waitFor(() => expect(tabs[1].location.href).toBe('/start-new'));
      prepareFirst({ ok: true, json: async () => ({ testId: 'test-old', startUrl: '/start-old' }) } as Response);
      await new Promise(resolve => setTimeout(resolve, 1800));

      // A sign-in from the old tab would put its cookie in the place of the cookie of the new test.
      expect(tabs[0].location.href).toBe('about:blank');
      expect(tabs[0].close).toHaveBeenCalled();
      expect(tabs[1].close).not.toHaveBeenCalled();
      const asked = vi.mocked(apiGet).mock.calls.map(call => String(call[0])).filter(url => url.startsWith('/api/settings/sso/test'));
      expect(asked.length).toBeGreaterThan(0);
      expect(asked.every(url => url.includes('test-new'))).toBe(true);
    } finally {
      open.mockRestore();
    }
  }, 10000);

  it('shows the stored values with the masked secret and the accounts', async () => {
    mockServer({ authenticationMethod: 'sso', sso: SSO });
    renderWithProviders(<GeneralSettings />);

    expect(await screen.findByLabelText('Issuer address')).toHaveValue('https://id.test/');
    expect(screen.getByLabelText('Provider name')).toHaveValue('Authentik');
    expect(screen.getByLabelText('Client secret')).toHaveValue('••••••••');
    expect(screen.getByText('Jane Example')).toBeInTheDocument();
    expect(screen.getByText('https://sportarr.example.com/api/auth/sso/callback')).toBeInTheDocument();
  });

  it('sends only the account of the test after a test sign-in with another provider', async () => {
    const user = userEvent.setup();
    mockServer({ authenticationMethod: 'sso', sso: SSO });
    const readSettings = vi.mocked(apiGet).getMockImplementation() as (url: string) => Promise<Response>;
    const there = { providerKey: 'https://new.test/', subject: 'subject-jane', label: 'Jane Example' };
    vi.mocked(apiGet).mockImplementation(async (url: string) =>
      url.startsWith('/api/settings/sso/test')
        ? ({ ok: true, status: 200, json: async () => ({ status: 'passed', ...there }) } as Response)
        : readSettings(url),
    );
    vi.mocked(apiPost).mockResolvedValue({ ok: true, json: async () => ({ testId: 'test-new', startUrl: '/start' }) } as Response);
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
    const open = vi
      .spyOn(window, 'open')
      .mockReturnValue({ opener: window, location: { href: 'about:blank' }, close: vi.fn() } as unknown as Window);

    try {
      renderWithProviders(<GeneralSettings />);
      const issuer = await screen.findByLabelText('Issuer address');
      await user.clear(issuer);
      await user.type(issuer, 'https://new.test/');
      await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
      expect(await screen.findByText('Signed in as Jane Example. Save to keep this.', {}, { timeout: 6000 })).toBeInTheDocument();
      await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);

      await waitFor(() => expect(apiPut).toHaveBeenCalled());
      const body = vi.mocked(apiPut).mock.calls[0][1] as { securitySettings: string };
      const sent = JSON.parse(body.securitySettings);
      // The stored account belongs to the provider from before. The server
      // refuses a save whose list names it.
      expect(sent.sso.issuer).toBe('https://new.test/');
      expect(sent.sso.testId).toBe('test-new');
      expect(sent.sso.accounts).toEqual([{ ...there, unsaved: true }]);
    } finally {
      open.mockRestore();
    }
  }, 10000);

  // The Certificate Validation list has no label that points at it.
  const certificateValidation = () =>
    screen.getByText('Certificate Validation').parentElement!.querySelector('select') as HTMLSelectElement;

  it('takes a passed test away when Certificate Validation changes', async () => {
    const user = userEvent.setup();
    localStorage.setItem('sportarr-showAdvanced-general', 'true');
    mockServer({ authenticationMethod: 'sso', sso: SSO });
    const readSettings = vi.mocked(apiGet).getMockImplementation() as (url: string) => Promise<Response>;
    const bob = { providerKey: 'https://id.test/', subject: 'subject-bob', label: 'Bob Example' };
    vi.mocked(apiGet).mockImplementation(async (url: string) =>
      url.startsWith('/api/settings/sso/test')
        ? ({ ok: true, status: 200, json: async () => ({ status: 'passed', ...bob }) } as Response)
        : readSettings(url),
    );
    vi.mocked(apiPost).mockResolvedValue({ ok: true, json: async () => ({ testId: 'test-bob', startUrl: '/start' }) } as Response);
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
    const open = vi
      .spyOn(window, 'open')
      .mockReturnValue({ opener: window, location: { href: 'about:blank' }, close: vi.fn() } as unknown as Window);

    try {
      renderWithProviders(<GeneralSettings />);
      await screen.findByLabelText('Issuer address');
      await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
      expect(await screen.findByText('Signed in as Bob Example. Save to keep this.', {}, { timeout: 6000 })).toBeInTheDocument();

      // The test ran with the value "enabled". The server refuses a save with another value.
      await user.selectOptions(certificateValidation(), 'disabled');

      expect(screen.queryByText('Signed in as Bob Example. Save to keep this.')).not.toBeInTheDocument();
      expect(screen.queryByText('Bob Example')).not.toBeInTheDocument();
      expect(screen.getByText('Jane Example')).toBeInTheDocument();
      await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);
      await waitFor(() => expect(apiPut).toHaveBeenCalled());
      const body = vi.mocked(apiPut).mock.calls[0][1] as { securitySettings: string };
      const sent = JSON.parse(body.securitySettings);
      expect(sent.certificateValidation).toBe('disabled');
      expect(sent.sso.testId).toBeNull();
      expect(sent.sso.accounts).toEqual(SSO.accounts);
    } finally {
      open.mockRestore();
      localStorage.removeItem('sportarr-showAdvanced-general');
    }
  }, 10000);

  it('brings the stored accounts back when Certificate Validation changes after a test with another provider', async () => {
    const user = userEvent.setup();
    localStorage.setItem('sportarr-showAdvanced-general', 'true');
    mockServer({ authenticationMethod: 'sso', sso: SSO });
    const readSettings = vi.mocked(apiGet).getMockImplementation() as (url: string) => Promise<Response>;
    const there = { providerKey: 'https://new.test/', subject: 'subject-jane', label: 'Jane Example' };
    vi.mocked(apiGet).mockImplementation(async (url: string) =>
      url.startsWith('/api/settings/sso/test')
        ? ({ ok: true, status: 200, json: async () => ({ status: 'passed', ...there }) } as Response)
        : readSettings(url),
    );
    vi.mocked(apiPost).mockResolvedValue({ ok: true, json: async () => ({ testId: 'test-new', startUrl: '/start' }) } as Response);
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
    const open = vi
      .spyOn(window, 'open')
      .mockReturnValue({ opener: window, location: { href: 'about:blank' }, close: vi.fn() } as unknown as Window);

    try {
      renderWithProviders(<GeneralSettings />);
      const issuer = await screen.findByLabelText('Issuer address');
      await user.clear(issuer);
      await user.type(issuer, 'https://new.test/');
      await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
      expect(await screen.findByText('Signed in as Jane Example. Save to keep this.', {}, { timeout: 6000 })).toBeInTheDocument();

      // The test does not count any more, so the page does not know the provider of the values.
      await user.selectOptions(certificateValidation(), 'disabled');

      expect(screen.queryByText('Signed in as Jane Example. Save to keep this.')).not.toBeInTheDocument();
      await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);
      await waitFor(() => expect(apiPut).toHaveBeenCalled());
      const body = vi.mocked(apiPut).mock.calls[0][1] as { securitySettings: string };
      const sent = JSON.parse(body.securitySettings);
      expect(sent.sso.testId).toBeNull();
      expect(sent.sso.accounts).toEqual(SSO.accounts);
      expect(sent.sso.otherProviderAccounts ?? []).toEqual([]);
    } finally {
      open.mockRestore();
      localStorage.removeItem('sportarr-showAdvanced-general');
    }
  }, 10000);

  it('lets no test that still runs count after Certificate Validation changed', async () => {
    const user = userEvent.setup();
    localStorage.setItem('sportarr-showAdvanced-general', 'true');
    mockServer({ authenticationMethod: 'sso', sso: SSO });
    const readSettings = vi.mocked(apiGet).getMockImplementation() as (url: string) => Promise<Response>;
    const bob = { providerKey: 'https://id.test/', subject: 'subject-bob', label: 'Bob Example' };
    let result: Record<string, unknown> = { status: 'pending' };
    vi.mocked(apiGet).mockImplementation(async (url: string) =>
      url.startsWith('/api/settings/sso/test')
        ? ({ ok: true, status: 200, json: async () => result } as Response)
        : readSettings(url),
    );
    vi.mocked(apiPost).mockResolvedValue({ ok: true, json: async () => ({ testId: 'test-bob', startUrl: '/start' }) } as Response);
    const close = vi.fn();
    const open = vi
      .spyOn(window, 'open')
      .mockReturnValue({ opener: window, location: { href: 'about:blank' }, close } as unknown as Window);

    try {
      renderWithProviders(<GeneralSettings />);
      await screen.findByLabelText('Issuer address');
      await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
      await waitFor(() => expect(apiGet).toHaveBeenCalledWith('/api/settings/sso/test?id=test-bob'), { timeout: 6000 });

      await user.selectOptions(certificateValidation(), 'disabled');
      // The person signs in at the provider only now, in the tab of the test from before.
      result = { status: 'passed', ...bob };
      await new Promise(resolve => setTimeout(resolve, 1800));

      expect(close).toHaveBeenCalled();
      expect(screen.queryByText('Signed in as Bob Example. Save to keep this.')).not.toBeInTheDocument();
      expect(screen.queryByText('Bob Example')).not.toBeInTheDocument();
      expect(screen.queryByText(/Waiting for the sign-in in the new tab/)).not.toBeInTheDocument();
    } finally {
      open.mockRestore();
      localStorage.removeItem('sportarr-showAdvanced-general');
    }
  }, 12000);

  const sentSecurity = () =>
    JSON.parse((vi.mocked(apiPut).mock.calls[0][1] as { securitySettings: string }).securitySettings);

  it('sends no username or password that went out of sight with the box', async () => {
    const user = userEvent.setup();
    mockServer({ authenticationMethod: 'sso', username: 'owner', sso: { ...SSO, allowPassword: true, passwordSet: true } });
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
    renderWithProviders(<GeneralSettings />);

    // The person types another name and a password, and then turns the second way in off.
    const username = await screen.findByLabelText('Username');
    await user.clear(username);
    await user.type(username, 'somebody');
    await user.type(screen.getByLabelText('Password'), 'abc');
    await user.click(screen.getByRole('checkbox', { name: 'Also allow the username and password' }));
    expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();
    await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);

    await waitFor(() => expect(apiPut).toHaveBeenCalled());
    const sent = sentSecurity();
    expect(sent.sso.allowPassword).toBe(false);
    // The server stores what it gets. It would refuse "abc" for its length, in a field that nobody sees.
    expect(sent.username).toBe('owner');
    expect(sent.password).toBe('');
  });

  it('sends the username and the password while the box is on', async () => {
    const user = userEvent.setup();
    mockServer({ authenticationMethod: 'sso', username: 'owner', sso: SSO });
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
    renderWithProviders(<GeneralSettings />);

    await user.click(await screen.findByRole('checkbox', { name: 'Also allow the username and password' }));
    expect(screen.getByText(/A password that was set before does not carry over/)).toBeInTheDocument();
    const username = screen.getByLabelText('Username');
    expect(username).toHaveValue('owner');
    await user.clear(username);
    await user.type(username, 'somebody');
    await user.type(screen.getByLabelText('Password'), 'correct horse');
    await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);

    await waitFor(() => expect(apiPut).toHaveBeenCalled());
    const sent = sentSecurity();
    expect(sent.sso.allowPassword).toBe(true);
    expect(sent.username).toBe('somebody');
    expect(sent.password).toBe('correct horse');
  });

  it('asks for a new password when a password method follows single sign-on that did not use the password', async () => {
    const user = userEvent.setup();
    // A password is stored from before single sign-on. It was never the second way in.
    mockServer({ authenticationMethod: 'sso', username: 'owner', sso: SSO });
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
    renderWithProviders(<GeneralSettings />);
    const method = await screen.findByRole('combobox', { name: /Authentication Method/ });
    await screen.findByLabelText('Issuer address');

    await user.selectOptions(method, 'forms');
    await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);

    // The save would sign everybody out and leave a password that the person may not have any more.
    await waitFor(() => expect(toast.error).toHaveBeenCalledWith('Password Required', expect.anything()));
    expect(apiPut).not.toHaveBeenCalled();

    await user.type(screen.getByPlaceholderText('Enter new password (min 6 chars)'), 'correct horse');
    await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);

    await waitFor(() => expect(apiPut).toHaveBeenCalled());
    const sent = sentSecurity();
    expect(sent.authenticationMethod).toBe('forms');
    expect(sent.username).toBe('owner');
    expect(sent.password).toBe('correct horse');
  });

  it('keeps the password for a password method when it was the second way in', async () => {
    const user = userEvent.setup();
    mockServer({ authenticationMethod: 'sso', username: 'owner', sso: { ...SSO, allowPassword: true, passwordSet: true } });
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
    renderWithProviders(<GeneralSettings />);
    const method = await screen.findByRole('combobox', { name: /Authentication Method/ });
    await screen.findByLabelText('Issuer address');

    await user.selectOptions(method, 'forms');
    await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);

    await waitFor(() => expect(apiPut).toHaveBeenCalled());
    expect(toast.error).not.toHaveBeenCalled();
    const sent = sentSecurity();
    expect(sent.authenticationMethod).toBe('forms');
    expect(sent.username).toBe('owner');
    expect(sent.password).toBe('');
  });

  it('sends the block on a save and then reads the saved values again', async () => {
    const user = userEvent.setup();
    mockServer({ authenticationMethod: 'sso', sso: SSO });
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
    renderWithProviders(<GeneralSettings />);

    const name = await screen.findByLabelText('Provider name');
    await user.clear(name);
    await user.type(name, 'Home ID');
    const readsBefore = vi.mocked(apiGet).mock.calls.filter(call => call[0] === '/api/settings').length;
    // The header has one save button for a wide window and one for a phone.
    await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);

    await waitFor(() => expect(apiPut).toHaveBeenCalled());
    const body = vi.mocked(apiPut).mock.calls[0][1] as { securitySettings: string };
    const sent = JSON.parse(body.securitySettings);
    expect(sent.authenticationMethod).toBe('sso');
    expect(sent.sso.providerName).toBe('Home ID');
    expect(sent.sso.clientSecret).toBe('••••••••');
    expect(sent.sso.accounts).toEqual(SSO.accounts);

    // One read inside the save, and one after it for the saved values.
    await waitFor(() =>
      expect(vi.mocked(apiGet).mock.calls.filter(call => call[0] === '/api/settings').length).toBe(readsBefore + 2),
    );
  });
});

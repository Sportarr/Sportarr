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

const DIR = 'ldap://dir.test/dc=example,dc=com#entryuuid';

const LDAP = {
  host: 'dir.test',
  port: 636,
  encryption: 'ldaps',
  bindDn: '',
  bindPassword: '••••••••',
  baseDn: 'dc=example,dc=com',
  userFilter: '(uid={username})',
  idAttribute: 'entryUUID',
  allowPassword: false,
  accounts: [{ providerKey: DIR, subject: 'uuid-jane', label: 'jane' }],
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

const sentSecurity = () =>
  JSON.parse((vi.mocked(apiPut).mock.calls[0][1] as { securitySettings: string }).securitySettings);

describe('LDAP on the general settings page', () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it('offers the method and shows its section only for it', async () => {
    const user = userEvent.setup();
    mockServer({});
    renderWithProviders(<GeneralSettings />);

    const method = await screen.findByRole('combobox', { name: /Authentication Method/ });
    expect(screen.queryByLabelText('Server address')).not.toBeInTheDocument();

    await user.selectOptions(method, 'ldap');

    expect(screen.getByRole('option', { name: 'LDAP' })).toBeInTheDocument();
    expect(screen.getByLabelText('Server address')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Test sign-in' })).toBeInTheDocument();
    expect(screen.getByText(/Only the accounts on the list below get in/)).toBeInTheDocument();
    // The rule for local addresses belongs to Forms and Basic.
    expect(screen.queryByText('Authentication Required')).not.toBeInTheDocument();

    await user.selectOptions(method, 'forms');

    expect(screen.queryByLabelText('Server address')).not.toBeInTheDocument();
  });

  it('sends the ldap block with the test id on a save', async () => {
    const user = userEvent.setup();
    mockServer({ authenticationMethod: 'ldap', ldap: LDAP });
    const bob = { providerKey: DIR, subject: 'uuid-bob', label: 'bob' };
    vi.mocked(apiPost).mockResolvedValue({ ok: true, json: async () => ({ testId: 'test-1', ...bob }) } as Response);
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
    renderWithProviders(<GeneralSettings />);

    const host = await screen.findByLabelText('Server address');
    await user.clear(host);
    await user.type(host, 'other.test');
    // The test area holds the username and the password of the test.
    await user.type(screen.getByLabelText('Username'), 'bob');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Test sign-in' }));
    expect(await screen.findByText('Signed in as bob. Save to keep this.')).toBeInTheDocument();
    await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);

    await waitFor(() => expect(apiPut).toHaveBeenCalled());
    const sent = sentSecurity();
    expect(sent.ldap.host).toBe('other.test');
    expect(sent.ldap.testId).toBe('test-1');
    // The mask of the bind password goes back, and the server keeps the stored one.
    expect(sent.ldap.bindPassword).toBe('••••••••');
    // The stored account stays and the account of the test is not saved yet.
    expect(sent.ldap.accounts).toEqual([LDAP.accounts[0], { ...bob, unsaved: true }]);
  });

  it('sends no username or password that went out of sight with the box', async () => {
    const user = userEvent.setup();
    mockServer({ authenticationMethod: 'ldap', username: 'owner', ldap: { ...LDAP, allowPassword: true, passwordSet: true } });
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
    renderWithProviders(<GeneralSettings />);

    // The person types another name and a password, and then turns the second
    // way in off.
    const localUsername = await screen.findByLabelText('Local username');
    await user.clear(localUsername);
    await user.type(localUsername, 'somebody');
    await user.type(screen.getByLabelText('Local password'), 'abc');
    await user.click(screen.getByRole('checkbox', { name: 'Also allow the local username and password' }));
    expect(screen.queryByLabelText('Local username')).not.toBeInTheDocument();
    await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);

    await waitFor(() => expect(apiPut).toHaveBeenCalled());
    const sent = sentSecurity();
    expect(sent.ldap.allowPassword).toBe(false);
    // The server stores what it gets. It would refuse "abc" for its length, in a field that nobody sees.
    expect(sent.username).toBe('owner');
    expect(sent.password).toBe('');
  });

  // The Certificate Validation list has no label that points at it.
  const certificateValidation = () =>
    screen.getByText('Certificate Validation').parentElement!.querySelector('select') as HTMLSelectElement;

  it('takes a passed test away when Certificate Validation changes', async () => {
    const user = userEvent.setup();
    localStorage.setItem('sportarr-showAdvanced-general', 'true');
    mockServer({ authenticationMethod: 'ldap', ldap: LDAP });
    const bob = { providerKey: DIR, subject: 'uuid-bob', label: 'bob' };
    vi.mocked(apiPost).mockResolvedValue({ ok: true, json: async () => ({ testId: 'test-2', ...bob }) } as Response);
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);

    try {
      renderWithProviders(<GeneralSettings />);
      await screen.findByLabelText('Server address');
      await user.type(screen.getByLabelText('Username'), 'bob');
      await user.type(screen.getByLabelText('Password'), 'secret');
      await user.click(screen.getByRole('button', { name: 'Test sign-in' }));
      expect(await screen.findByText('Signed in as bob. Save to keep this.')).toBeInTheDocument();

      // The test ran with the value "enabled". The server refuses a save with another value.
      await user.selectOptions(certificateValidation(), 'disabled');

      expect(screen.queryByText('Signed in as bob. Save to keep this.')).not.toBeInTheDocument();
      expect(screen.queryByText('bob')).not.toBeInTheDocument();
      expect(screen.getByText('jane')).toBeInTheDocument();
      await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);
      await waitFor(() => expect(apiPut).toHaveBeenCalled());
      const sent = sentSecurity();
      expect(sent.certificateValidation).toBe('disabled');
      expect(sent.ldap.testId).toBeNull();
      expect(sent.ldap.accounts).toEqual(LDAP.accounts);
    } finally {
      localStorage.removeItem('sportarr-showAdvanced-general');
    }
  }, 10000);

  it('asks for a new password when a password method follows LDAP that did not use the password', async () => {
    const user = userEvent.setup();
    // A password is stored from before LDAP. It was never the second way in.
    mockServer({ authenticationMethod: 'ldap', username: 'owner', ldap: LDAP });
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
    renderWithProviders(<GeneralSettings />);
    const method = await screen.findByRole('combobox', { name: /Authentication Method/ });
    await screen.findByLabelText('Server address');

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
    mockServer({ authenticationMethod: 'ldap', username: 'owner', ldap: { ...LDAP, allowPassword: true, passwordSet: true } });
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
    renderWithProviders(<GeneralSettings />);
    const method = await screen.findByRole('combobox', { name: /Authentication Method/ });
    await screen.findByLabelText('Server address');

    await user.selectOptions(method, 'forms');
    await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);

    await waitFor(() => expect(apiPut).toHaveBeenCalled());
    expect(toast.error).not.toHaveBeenCalled();
    const sent = sentSecurity();
    expect(sent.authenticationMethod).toBe('forms');
    expect(sent.username).toBe('owner');
    expect(sent.password).toBe('');
  });

  it('reads the saved values again after a save with LDAP', async () => {
    const user = userEvent.setup();
    mockServer({ authenticationMethod: 'ldap', ldap: LDAP });
    vi.mocked(apiPut).mockResolvedValue({ ok: true, json: async () => ({}) } as Response);
    renderWithProviders(<GeneralSettings />);

    const host = await screen.findByLabelText('Server address');
    await user.clear(host);
    await user.type(host, 'other.test');
    const readsBefore = vi.mocked(apiGet).mock.calls.filter(call => call[0] === '/api/settings').length;
    // The header has one save button for a wide window and one for a phone.
    await user.click((await screen.findAllByRole('button', { name: 'Save Changes' }))[0]);

    await waitFor(() => expect(apiPut).toHaveBeenCalled());
    // One read inside the save, and one after it for the saved values.
    await waitFor(() =>
      expect(vi.mocked(apiGet).mock.calls.filter(call => call[0] === '/api/settings').length).toBe(readsBefore + 2),
    );
  });
});
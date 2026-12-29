import { useState } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { apiGet, apiPost } from '../../utils/api';
import SingleSignOnSettings from '../SingleSignOnSettings';
import { EMPTY_SSO_SETTINGS, browserAppUrl, type SsoSettings } from '../../utils/singleSignOn';

vi.mock('../../utils/api', () => ({
  apiGet: vi.fn(),
  apiPost: vi.fn(),
}));

const JANE = { providerKey: 'https://id.test/', subject: 'subject-jane', label: 'Jane Example' };

let latest: SsoSettings;

function Harness({ initial }: { initial: Partial<SsoSettings> }) {
  const [value, setValue] = useState<SsoSettings>({ ...EMPTY_SSO_SETTINGS, ...initial });
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  latest = value;
  return (
    <SingleSignOnSettings
      value={value}
      onChange={setValue}
      certificateValidation="disabledforlocaladdresses"
      username={username}
      password={password}
      onUsernameChange={setUsername}
      onPasswordChange={setPassword}
    />
  );
}

interface FakeTab {
  opener: unknown;
  location: { href: string };
  close: ReturnType<typeof vi.fn>;
}

function openTab(): FakeTab {
  const tab: FakeTab = { opener: window, location: { href: 'about:blank' }, close: vi.fn() };
  vi.spyOn(window, 'open').mockReturnValue(tab as unknown as Window);
  return tab;
}

// Each call of window.open gets a tab of its own.
function openTabs(): FakeTab[] {
  const tabs: FakeTab[] = [];
  vi.spyOn(window, 'open').mockImplementation(() => {
    const tab: FakeTab = { opener: window, location: { href: 'about:blank' }, close: vi.fn() };
    tabs.push(tab);
    return tab as unknown as Window;
  });
  return tabs;
}

function answer(ok: boolean, body: unknown): Response {
  return { ok, json: async () => body } as Response;
}

// The server prepares the first test slowly. The test decides when its answer comes.
function slowFirstPreparation(): { end: (late: 'prepared' | 'refused' | 'lost') => void } {
  let resolve: (response: Response) => void = () => {};
  let reject: (reason: Error) => void = () => {};
  vi.mocked(apiPost).mockImplementationOnce(
    () =>
      new Promise<Response>((onResolve, onReject) => {
        resolve = onResolve;
        reject = onReject;
      }),
  );
  return {
    end: late => {
      if (late === 'prepared') resolve(answer(true, { testId: 'test-old', startUrl: '/start-old' }));
      else if (late === 'refused') resolve(answer(false, { error: 'Client ID is required.' }));
      else reject(new Error('The connection broke.'));
    },
  };
}

describe('single sign-on settings', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.restoreAllMocks();
    window.Sportarr = { ...(window.Sportarr ?? {}), urlBase: '' } as typeof window.Sportarr;
  });

  it('asks for one issuer address for OpenID Connect and for three addresses for OAuth2', async () => {
    const user = userEvent.setup();
    render(<Harness initial={{}} />);

    expect(screen.getByLabelText('Issuer address')).toBeInTheDocument();
    expect(screen.queryByLabelText('Token address')).not.toBeInTheDocument();

    await user.selectOptions(screen.getByLabelText('Provider type'), 'oauth2');

    expect(screen.queryByLabelText('Issuer address')).not.toBeInTheDocument();
    expect(screen.getByLabelText('Authorize address')).toBeInTheDocument();
    expect(screen.getByLabelText('Token address')).toBeInTheDocument();
    expect(screen.getByLabelText('User info address')).toBeInTheDocument();
    expect(screen.getByLabelText('ID field')).toHaveValue('id');
    expect(screen.getByLabelText('Scopes')).toBeInTheDocument();
    expect(latest.providerType).toBe('oauth2');
  });

  it('shows the redirect address of this browser with the URL base', () => {
    window.Sportarr = { ...(window.Sportarr ?? {}), urlBase: '/sportarr' } as typeof window.Sportarr;
    render(<Harness initial={{}} />);

    expect(screen.getByText(`${window.location.origin}/sportarr/api/auth/sso/callback`)).toBeInTheDocument();
    expect(screen.getByText('Register this address with the provider.')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: "Use this browser's address" })).not.toBeInTheDocument();
  });

  it('shows the stored address on another address and takes the address of this browser on request', async () => {
    const user = userEvent.setup();
    render(<Harness initial={{ appUrl: 'https://sportarr.example.com', testId: 'old-test' }} />);

    expect(screen.getByText('https://sportarr.example.com/api/auth/sso/callback')).toBeInTheDocument();
    expect(screen.getByText(/This page is open on another address/)).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: "Use this browser's address" }));

    expect(latest.appUrl).toBe(browserAppUrl());
    expect(latest.testId).toBeNull();
    expect(screen.getByText(`${browserAppUrl()}/api/auth/sso/callback`)).toBeInTheDocument();
  });

  it('runs a test sign-in in a new tab and adds the account that signed in', async () => {
    const user = userEvent.setup();
    const tab = openTab();
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-1', startUrl: '/api/auth/sso/start?test=test-1' }));
    vi.mocked(apiGet)
      .mockResolvedValueOnce(answer(true, { status: 'pending' }))
      .mockResolvedValue(answer(true, { status: 'passed', ...JANE }));
    render(<Harness initial={{ issuer: 'https://id.test/', clientId: 'sportarr', clientSecret: 's3cret' }} />);

    await user.click(screen.getByRole('button', { name: 'Sign in to test' }));

    expect(window.open).toHaveBeenCalledWith('about:blank', '_blank');
    await waitFor(() => expect(tab.location.href).toBe('/api/auth/sso/start?test=test-1'));
    expect(tab.opener).toBeNull();
    expect(apiPost).toHaveBeenCalledWith('/api/settings/sso/test', {
      sso: expect.objectContaining({ issuer: 'https://id.test/', clientSecret: 's3cret', appUrl: browserAppUrl() }),
      certificateValidation: 'disabledforlocaladdresses',
      freshSignIn: false,
    });
    // The button stays in use, so the person can start again after a closed tab.
    expect(screen.getByText(/Waiting for the sign-in in the new tab/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Sign in to test' })).toBeEnabled();

    expect(await screen.findByText('Signed in as Jane Example. Save to keep this.', {}, { timeout: 6000 })).toBeInTheDocument();
    expect(apiGet).toHaveBeenCalledWith('/api/settings/sso/test?id=test-1');
    expect(latest.testId).toBe('test-1');
    expect(latest.appUrl).toBe(browserAppUrl());
    expect(latest.accounts).toEqual([{ ...JANE, unsaved: true }]);
    expect(screen.getByText('subject-jane')).toBeInTheDocument();
  }, 10000);

  it('asks for a fresh sign-in when the list holds an account, and keeps one account that is not saved', async () => {
    const user = userEvent.setup();
    openTab();
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-2', startUrl: '/start' }));
    vi.mocked(apiGet).mockResolvedValue(
      answer(true, { status: 'passed', providerKey: 'https://id.test/', subject: 'subject-bob', label: 'Bob Example' }),
    );
    render(
      <Harness
        initial={{
          accounts: [JANE, { providerKey: 'https://id.test/', subject: 'subject-carol', label: 'Carol', unsaved: true }],
        }}
      />,
    );

    await user.click(screen.getByRole('button', { name: 'Sign in to test' }));

    expect(await screen.findByText('Signed in as Bob Example. Save to keep this.', {}, { timeout: 6000 })).toBeInTheDocument();
    expect(vi.mocked(apiPost).mock.calls[0][1]).toMatchObject({ freshSignIn: true });
    expect(latest.accounts.map(account => account.subject)).toEqual(['subject-jane', 'subject-bob']);
    expect(latest.accounts[0].unsaved).toBeUndefined();
    expect(latest.accounts[1].unsaved).toBe(true);
  }, 10000);

  it('shows why a test sign-in failed and adds no account', async () => {
    const user = userEvent.setup();
    openTab();
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-3', startUrl: '/start' }));
    vi.mocked(apiGet).mockResolvedValue(
      answer(true, { status: 'failed', error: 'The provider refused the token request (invalid_client).' }),
    );
    render(<Harness initial={{}} />);

    await user.click(screen.getByRole('button', { name: 'Sign in to test' }));

    expect(
      await screen.findByText('The provider refused the token request (invalid_client).', {}, { timeout: 6000 }),
    ).toBeInTheDocument();
    expect(latest.accounts).toEqual([]);
    expect(latest.testId).toBeNull();
    expect(screen.getByRole('button', { name: 'Sign in to test' })).toBeEnabled();
  }, 10000);

  it('lets a new test start while one waits, and takes no answer of the old one', async () => {
    const user = userEvent.setup();
    openTab();
    vi.mocked(apiPost)
      .mockResolvedValueOnce(answer(true, { testId: 'test-old', startUrl: '/start-old' }))
      .mockResolvedValueOnce(answer(true, { testId: 'test-new', startUrl: '/start-new' }));
    // The provider showed an error of its own for the first test, so it never ends.
    vi.mocked(apiGet).mockImplementation(async url =>
      String(url).includes('test-old')
        ? answer(true, { status: 'pending' })
        : answer(true, { status: 'passed', ...JANE }),
    );
    render(<Harness initial={{}} />);

    await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
    await waitFor(() => expect(apiGet).toHaveBeenCalledWith('/api/settings/sso/test?id=test-old'), { timeout: 6000 });
    await user.click(screen.getByRole('button', { name: 'Sign in to test' }));

    expect(await screen.findByText('Signed in as Jane Example. Save to keep this.', {}, { timeout: 6000 })).toBeInTheDocument();
    expect(latest.testId).toBe('test-new');
    const callsBefore = vi.mocked(apiGet).mock.calls.filter(call => String(call[0]).includes('test-old')).length;
    await new Promise(resolve => setTimeout(resolve, 1800));
    expect(vi.mocked(apiGet).mock.calls.filter(call => String(call[0]).includes('test-old')).length).toBe(callsBefore);
  }, 15000);

  it.each(['prepared', 'refused', 'lost'] as const)(
    'starts no sign-in for a test that is %s after a newer test began',
    async late => {
      const user = userEvent.setup();
      const tabs = openTabs();
      const first = slowFirstPreparation();
      vi.mocked(apiPost).mockResolvedValueOnce(answer(true, { testId: 'test-new', startUrl: '/start-new' }));
      vi.mocked(apiGet).mockResolvedValue(answer(true, { status: 'pending' }));
      render(<Harness initial={{}} />);

      await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
      await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
      await waitFor(() => expect(tabs[1].location.href).toBe('/start-new'));
      // The answer for the first test comes now, after the tab of the second one went to the provider.
      first.end(late);
      await new Promise(resolve => setTimeout(resolve, 1800));

      // A sign-in from the old tab would put its cookie in the place of the cookie of the new test.
      expect(tabs[0].location.href).toBe('about:blank');
      expect(tabs[0].close).toHaveBeenCalled();
      expect(tabs[1].close).not.toHaveBeenCalled();
      expect(apiGet).toHaveBeenCalled();
      expect(vi.mocked(apiGet).mock.calls.every(call => String(call[0]).includes('test-new'))).toBe(true);
      expect(screen.getByText(/Waiting for the sign-in in the new tab/)).toBeInTheDocument();
      expect(screen.queryByText('Client ID is required.')).not.toBeInTheDocument();
      expect(screen.queryByText('The test sign-in could not start.')).not.toBeInTheDocument();
    },
    10000,
  );

  it('starts no sign-in when a tested value changes while the server prepares the test', async () => {
    const user = userEvent.setup();
    const tabs = openTabs();
    const first = slowFirstPreparation();
    render(<Harness initial={{ issuer: 'https://id.test/', clientId: 'sportarr' }} />);

    await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
    await user.type(screen.getByLabelText('Client ID'), 'x');
    first.end('prepared');
    await new Promise(resolve => setTimeout(resolve, 1800));

    expect(tabs[0].location.href).toBe('about:blank');
    expect(tabs[0].close).toHaveBeenCalled();
    expect(apiGet).not.toHaveBeenCalled();
    expect(screen.queryByText(/Waiting for the sign-in in the new tab/)).not.toBeInTheDocument();
    expect(latest.testId).toBeNull();
  }, 10000);

  it.each(['prepared', 'refused', 'lost'] as const)(
    'starts no sign-in for a test that is %s after the section went away',
    async late => {
      const user = userEvent.setup();
      const tabs = openTabs();
      const first = slowFirstPreparation();
      const onChange = vi.fn();
      const { unmount } = render(
        <SingleSignOnSettings
          value={{ ...EMPTY_SSO_SETTINGS }}
          onChange={onChange}
          certificateValidation="enabled"
          username=""
          password=""
          onUsernameChange={() => {}}
          onPasswordChange={() => {}}
        />,
      );

      await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
      // Another method is chosen, and the page takes the section away.
      unmount();
      first.end(late);
      await new Promise(resolve => setTimeout(resolve, 1800));

      expect(tabs[0].location.href).toBe('about:blank');
      expect(tabs[0].close).toHaveBeenCalled();
      expect(apiGet).not.toHaveBeenCalled();
      expect(onChange).not.toHaveBeenCalled();
    },
    10000,
  );

  it('takes no answer of a test after the section went away', async () => {
    const user = userEvent.setup();
    const tabs = openTabs();
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-gone', startUrl: '/start' }));
    // The answers to the questions about the test come late.
    const waiting: ((response: Response) => void)[] = [];
    vi.mocked(apiGet).mockImplementation(() => new Promise<Response>(resolve => waiting.push(resolve)));
    const onChange = vi.fn();
    const { unmount } = render(
      <SingleSignOnSettings
        value={{ ...EMPTY_SSO_SETTINGS }}
        onChange={onChange}
        certificateValidation="enabled"
        username=""
        password=""
        onUsernameChange={() => {}}
        onPasswordChange={() => {}}
      />,
    );
    await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
    await waitFor(() => expect(waiting.length).toBeGreaterThan(0), { timeout: 6000 });

    unmount();
    const asked = waiting.length;
    waiting.forEach(resolve => resolve(answer(true, { status: 'passed', ...JANE })));
    await new Promise(resolve => setTimeout(resolve, 1800));

    expect(onChange).not.toHaveBeenCalled();
    expect(tabs[0].close).toHaveBeenCalled();
    expect(waiting.length).toBe(asked);
  }, 12000);

  it('closes the tab of a test that waits at the provider when a newer test starts', async () => {
    const user = userEvent.setup();
    const tabs = openTabs();
    vi.mocked(apiPost)
      .mockResolvedValueOnce(answer(true, { testId: 'test-old', startUrl: '/start-old' }))
      .mockResolvedValueOnce(answer(true, { testId: 'test-new', startUrl: '/start-new' }));
    vi.mocked(apiGet).mockResolvedValue(answer(true, { status: 'pending' }));
    render(<Harness initial={{}} />);

    await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
    await waitFor(() => expect(tabs[0].location.href).toBe('/start-old'));
    expect(tabs[0].close).not.toHaveBeenCalled();
    await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
    await waitFor(() => expect(tabs[1].location.href).toBe('/start-new'));

    expect(tabs[0].close).toHaveBeenCalled();
    expect(tabs[1].close).not.toHaveBeenCalled();
  });

  it('closes the tab of a test that waits at the provider when a tested value changes', async () => {
    const user = userEvent.setup();
    const tabs = openTabs();
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-old', startUrl: '/start-old' }));
    vi.mocked(apiGet).mockResolvedValue(answer(true, { status: 'pending' }));
    render(<Harness initial={{ issuer: 'https://id.test/', clientId: 'sportarr' }} />);

    await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
    await waitFor(() => expect(tabs[0].location.href).toBe('/start-old'));
    // The button name is not a value that the test proves.
    await user.type(screen.getByLabelText('Provider name'), 'H');
    expect(tabs[0].close).not.toHaveBeenCalled();

    await user.type(screen.getByLabelText('Client ID'), 'x');

    expect(tabs[0].close).toHaveBeenCalled();
    expect(screen.queryByText(/Waiting for the sign-in in the new tab/)).not.toBeInTheDocument();
  });

  it('stops and says so when the server does not know the test any more', async () => {
    const user = userEvent.setup();
    openTab();
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-gone', startUrl: '/start' }));
    vi.mocked(apiGet).mockResolvedValue({ ok: false, status: 404, json: async () => ({ error: 'unknown' }) } as Response);
    render(<Harness initial={{}} />);

    await user.click(screen.getByRole('button', { name: 'Sign in to test' }));

    expect(
      await screen.findByText('The test sign-in is not known any more. Start it again.', {}, { timeout: 6000 }),
    ).toBeInTheDocument();
    const calls = vi.mocked(apiGet).mock.calls.length;
    await new Promise(resolve => setTimeout(resolve, 1800));
    expect(vi.mocked(apiGet).mock.calls.length).toBe(calls);
  }, 10000);

  it('takes the line of a passed test away after the save', async () => {
    // The page reads the saved values after a save. They hold no test id.
    function SavingHarness() {
      const [value, setValue] = useState<SsoSettings>({ ...EMPTY_SSO_SETTINGS });
      return (
        <>
          <SingleSignOnSettings
            value={value}
            onChange={setValue}
            certificateValidation="enabled"
            username=""
            password=""
            onUsernameChange={() => {}}
            onPasswordChange={() => {}}
          />
          <button type="button" onClick={() => setValue(current => ({ ...current, testId: undefined }))}>
            Read the saved values
          </button>
        </>
      );
    }

    const user = userEvent.setup();
    openTab();
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-5', startUrl: '/start' }));
    vi.mocked(apiGet).mockResolvedValue(answer(true, { status: 'passed', ...JANE }));
    render(<SavingHarness />);
    await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
    expect(await screen.findByText('Signed in as Jane Example. Save to keep this.', {}, { timeout: 6000 })).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Read the saved values' }));

    expect(screen.queryByText('Signed in as Jane Example. Save to keep this.')).not.toBeInTheDocument();
    expect(screen.getByText('subject-jane')).toBeInTheDocument();
  }, 10000);

  it('takes the result of a test away when a tested value changes', async () => {
    const user = userEvent.setup();
    openTab();
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-6', startUrl: '/start' }));
    vi.mocked(apiGet).mockResolvedValue(answer(true, { status: 'passed', ...JANE }));
    render(<Harness initial={{ issuer: 'https://id.test/', clientId: 'sportarr' }} />);
    await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
    expect(await screen.findByText('Signed in as Jane Example. Save to keep this.', {}, { timeout: 6000 })).toBeInTheDocument();

    // The button name is not a value that the test proves.
    await user.type(screen.getByLabelText('Provider name'), 'Home');
    expect(latest.testId).toBe('test-6');
    expect(screen.getByText('Signed in as Jane Example. Save to keep this.')).toBeInTheDocument();

    await user.type(screen.getByLabelText('Client ID'), 'x');

    expect(screen.queryByText('Signed in as Jane Example. Save to keep this.')).not.toBeInTheDocument();
    expect(latest.testId).toBeNull();
    expect(latest.accounts).toEqual([]);
    expect(latest.clientId).toBe('sportarrx');
  }, 10000);

  it('keeps a saved account when a tested value changes', async () => {
    const user = userEvent.setup();
    render(<Harness initial={{ issuer: 'https://id.test/', accounts: [JANE], testId: 'old-test' }} />);

    await user.type(screen.getByLabelText('Client ID'), 'x');

    expect(latest.testId).toBeNull();
    expect(latest.accounts).toEqual([JANE]);
  });

  // The values on the page name another provider than the stored one. The
  // server refuses a save whose list names an account of another provider.
  describe('a test sign-in with another provider than the stored one', () => {
    const BOB = { providerKey: 'https://id.test/', subject: 'subject-bob', label: 'Bob Example' };
    // The same person at the new provider, with the same id as at the old one.
    const JANE_THERE = { providerKey: 'https://new.test/', subject: 'subject-jane', label: 'Jane Example' };

    async function testAtTheNewProvider(user: ReturnType<typeof userEvent.setup>) {
      openTab();
      vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-new', startUrl: '/start' }));
      vi.mocked(apiGet).mockResolvedValue(answer(true, { status: 'passed', ...JANE_THERE }));
      render(<Harness initial={{ issuer: 'https://id.test/', clientId: 'sportarr', accounts: [JANE, BOB] }} />);
      await user.clear(screen.getByLabelText('Issuer address'));
      await user.type(screen.getByLabelText('Issuer address'), 'https://new.test/');
      // Until a test passes, the page cannot know that this is another provider.
      expect(latest.accounts).toEqual([JANE, BOB]);
      await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
      expect(await screen.findByText('Signed in as Jane Example. Save to keep this.', {}, { timeout: 6000 })).toBeInTheDocument();
    }

    it('leaves only the account of the test on the list', async () => {
      const user = userEvent.setup();

      await testAtTheNewProvider(user);

      expect(latest.accounts).toEqual([{ ...JANE_THERE, unsaved: true }]);
      expect(latest.testId).toBe('test-new');
      expect(screen.getAllByText('subject-jane')).toHaveLength(1);
      expect(screen.queryByText('Bob Example')).not.toBeInTheDocument();
      expect(screen.queryByRole('button', { name: 'Remove Bob Example' })).not.toBeInTheDocument();
    }, 10000);

    it('brings the saved accounts back when a tested value changes after it', async () => {
      const user = userEvent.setup();
      await testAtTheNewProvider(user);

      await user.clear(screen.getByLabelText('Issuer address'));
      await user.type(screen.getByLabelText('Issuer address'), 'https://id.test/');

      // The values are the stored ones again, and so is the list. A save then needs no test.
      expect(latest.testId).toBeNull();
      expect(latest.accounts).toEqual([JANE, BOB]);
      expect(latest.otherProviderAccounts ?? []).toEqual([]);
      expect(screen.getByText('Bob Example')).toBeInTheDocument();
    }, 15000);

    it('keeps them off the list over a second test at the new provider', async () => {
      const user = userEvent.setup();
      await testAtTheNewProvider(user);
      const carol = { providerKey: 'https://new.test/', subject: 'subject-carol', label: 'Carol Example' };
      vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-carol', startUrl: '/start' }));
      vi.mocked(apiGet).mockResolvedValue(answer(true, { status: 'passed', ...carol }));

      await user.click(screen.getByRole('button', { name: 'Sign in to test' }));

      expect(await screen.findByText('Signed in as Carol Example. Save to keep this.', {}, { timeout: 6000 })).toBeInTheDocument();
      expect(latest.accounts).toEqual([{ ...carol, unsaved: true }]);
      expect(screen.queryByText('Bob Example')).not.toBeInTheDocument();
      // They are not lost. A change of a tested value still brings both back.
      await user.type(screen.getByLabelText('Client ID'), 'x');
      expect(latest.accounts).toEqual([JANE, BOB]);
    }, 15000);

    it('keeps them aside when the account of the test is removed, and brings them back after that', async () => {
      const user = userEvent.setup();
      await testAtTheNewProvider(user);

      await user.click(screen.getByRole('button', { name: 'Remove Jane Example' }));

      // The list is empty. The server refuses a save with it, because the account of the test must be on it.
      expect(latest.accounts).toEqual([]);
      expect(latest.otherProviderAccounts).toEqual([JANE, BOB]);
      expect(latest.testId).toBe('test-new');

      await user.type(screen.getByLabelText('Client ID'), 'x');

      expect(latest.accounts).toEqual([JANE, BOB]);
      expect(latest.otherProviderAccounts ?? []).toEqual([]);
    }, 15000);

    it('keeps a saved account of the tested provider on the list', async () => {
      const user = userEvent.setup();
      openTab();
      vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-same', startUrl: '/start' }));
      vi.mocked(apiGet).mockResolvedValue(answer(true, { status: 'passed', ...BOB }));
      render(<Harness initial={{ issuer: 'https://id.test/', clientId: 'sportarr', accounts: [JANE, BOB] }} />);
      // The client secret changes. The provider stays the same one.
      await user.type(screen.getByLabelText('Client secret'), 'new-secret');

      await user.click(screen.getByRole('button', { name: 'Sign in to test' }));

      expect(await screen.findByText('Signed in as Bob Example. Save to keep this.', {}, { timeout: 6000 })).toBeInTheDocument();
      expect(latest.accounts).toEqual([JANE, { ...BOB, unsaved: false }]);
      expect(latest.otherProviderAccounts ?? []).toEqual([]);
    }, 10000);
  });

  it('takes no answer of a test that ran with another address', async () => {
    const user = userEvent.setup();
    openTab();
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-7', startUrl: '/start' }));
    let passed = false;
    vi.mocked(apiGet).mockImplementation(async () =>
      answer(true, passed ? { status: 'passed', ...JANE } : { status: 'pending' }),
    );
    render(<Harness initial={{ appUrl: 'https://sportarr.example.com' }} />);
    await user.click(screen.getByRole('button', { name: 'Sign in to test' }));
    await waitFor(() => expect(apiGet).toHaveBeenCalled(), { timeout: 6000 });

    // The test runs with the stored address. The person now takes the address of this browser.
    await user.click(screen.getByRole('button', { name: "Use this browser's address" }));
    passed = true;
    await new Promise(resolve => setTimeout(resolve, 1800));

    expect(latest.appUrl).toBe(browserAppUrl());
    expect(latest.testId).toBeNull();
    expect(latest.accounts).toEqual([]);
    expect(screen.queryByText(/Signed in as/)).not.toBeInTheDocument();
  }, 10000);

  it('says so when the address works only on this computer', () => {
    render(<Harness initial={{ appUrl: 'http://localhost:1867' }} />);

    expect(screen.getByText(/This address works only on this computer/)).toBeInTheDocument();
  });

  it.each(['https://sportarr.example.com', 'http://192.168.1.5:1867/sportarr', 'http://localhost.example.com'])(
    'has no such note for the address %s',
    appUrl => {
      render(<Harness initial={{ appUrl }} />);

      expect(screen.queryByText(/This address works only on this computer/)).not.toBeInTheDocument();
    },
  );

  it('closes the tab and shows the reason when the server does not prepare the test', async () => {
    const user = userEvent.setup();
    const tab = openTab();
    vi.mocked(apiPost).mockResolvedValue(answer(false, { error: 'Client ID is required.' }));
    render(<Harness initial={{}} />);

    await user.click(screen.getByRole('button', { name: 'Sign in to test' }));

    expect(await screen.findByText('Client ID is required.')).toBeInTheDocument();
    expect(tab.close).toHaveBeenCalled();
    expect(apiGet).not.toHaveBeenCalled();
  });

  it('says so when the browser blocks the new tab', async () => {
    const user = userEvent.setup();
    vi.spyOn(window, 'open').mockReturnValue(null);
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-4', startUrl: '/start' }));
    render(<Harness initial={{}} />);

    await user.click(screen.getByRole('button', { name: 'Sign in to test' }));

    expect(await screen.findByText(/The browser did not open a new tab/)).toBeInTheDocument();
    expect(apiGet).not.toHaveBeenCalled();
  });

  it('removes an account from the list', async () => {
    const user = userEvent.setup();
    render(
      <Harness initial={{ accounts: [JANE, { providerKey: 'https://id.test/', subject: 'subject-bob', label: 'Bob Example' }] }} />,
    );

    await user.click(screen.getByRole('button', { name: 'Remove Bob Example' }));

    expect(latest.accounts).toEqual([JANE]);
    expect(screen.queryByText('Bob Example')).not.toBeInTheDocument();
  });

  it('says that no account is on the list yet', () => {
    render(<Harness initial={{}} />);

    expect(screen.getByText('None yet. A test sign-in adds the account that signed in.')).toBeInTheDocument();
  });

  it('warns about a provider address in plain http', async () => {
    const user = userEvent.setup();
    render(<Harness initial={{ issuer: 'https://id.test/' }} />);
    expect(screen.queryByText(/plain http/)).not.toBeInTheDocument();

    await user.clear(screen.getByLabelText('Issuer address'));
    await user.type(screen.getByLabelText('Issuer address'), 'http://192.168.1.20:9000/');

    expect(screen.getByText(/This address is plain http/)).toBeInTheDocument();
  });

  it('shows the username and the password only when they are allowed', async () => {
    const user = userEvent.setup();
    render(<Harness initial={{ passwordSet: true }} />);
    expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();

    await user.click(screen.getByRole('checkbox', { name: 'Also allow the username and password' }));

    expect(latest.allowPassword).toBe(true);
    expect(screen.getByLabelText('Username')).toBeInTheDocument();
    expect(screen.getByLabelText('Password')).toHaveAttribute('placeholder', 'Leave blank to keep the current password');
    // The stored password is the second way in already, so the page asks for nothing.
    expect(screen.queryByText(/does not carry over/)).not.toBeInTheDocument();
  });

  it('asks for a username and a password when the stored password is not the second way in', async () => {
    const user = userEvent.setup();
    // The server says so for a password from before single sign-on, and for an install with no password.
    render(<Harness initial={{ passwordSet: false }} />);

    await user.click(screen.getByRole('checkbox', { name: 'Also allow the username and password' }));

    expect(screen.getByLabelText('Password')).toHaveAttribute('placeholder', 'At least 6 characters');
    expect(
      screen.getByText('Enter a username and a password. A password that was set before does not carry over.'),
    ).toBeInTheDocument();

    await user.click(screen.getByRole('checkbox', { name: 'Also allow the username and password' }));

    expect(screen.queryByText(/does not carry over/)).not.toBeInTheDocument();
  });
});

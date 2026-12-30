import { useState } from 'react';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { afterEach, describe, expect, it, vi } from 'vitest';
import LoginPage from '../../pages/LoginPage';
import { AuthProvider, useAuth } from '../AuthContext';

vi.mock('../../api/client', () => ({ primeApiKey: vi.fn(), clearPrimedApiKey: vi.fn() }));

function Probe() {
  const { isLoading, isAuthDisabled, isExternalAuth } = useAuth();
  if (isLoading) return <p>loading</p>;
  return <p>{`disabled=${isAuthDisabled} external=${isExternalAuth}`}</p>;
}

function SsoProbe() {
  const { isLoading, isAuthenticated, isSingleSignOn, ssoProviderName, ssoPasswordAllowed } = useAuth();
  if (isLoading) return <p>loading</p>;
  return <p>{`in=${isAuthenticated} sso=${isSingleSignOn} name=${ssoProviderName} password=${ssoPasswordAllowed}`}</p>;
}

function SignOutButton() {
  const { logout } = useAuth();
  return (
    <button type="button" onClick={() => void logout()}>
      Sign Out
    </button>
  );
}

// The app with its real login page. The answer of the auth check can change
// while the page is open, a test can hold an answer back, and the server
// can give no answer at all. A sign-out can fail with a status or with no
// answer.
interface Answers {
  check: Record<string, unknown>;
  hold?: Promise<void>;
  down?: boolean;
  signOut?: 'status 502' | 'no answer';
}

function renderAppWithCheck(answers: Answers) {
  const fetched = vi.fn(async (url: string) => {
    if (String(url).includes('/api/logout')) {
      if (answers.signOut === 'no answer') throw new TypeError('Failed to fetch');
      return { ok: answers.signOut !== 'status 502', status: answers.signOut === 'status 502' ? 502 : 200, json: async () => ({}) };
    }

    if (!String(url).includes('/api/auth/check')) return { ok: true, json: async () => ({}) };
    await answers.hold;
    if (answers.down) throw new TypeError('Failed to fetch');
    return { ok: true, json: async () => answers.check };
  });
  vi.stubGlobal('fetch', fetched);
  vi.spyOn(console, 'log').mockImplementation(() => {});
  render(
    <MemoryRouter initialEntries={['/leagues']}>
      <AuthProvider>
        <Routes>
          <Route path="/login" element={<LoginPage />} />
          <Route path="/leagues" element={<SignOutButton />} />
        </Routes>
      </AuthProvider>
    </MemoryRouter>,
  );
  return fetched;
}

function renderWithCheck(answer: Record<string, unknown>) {
  vi.stubGlobal('fetch', vi.fn(async () => ({ ok: true, json: async () => answer })));
  vi.spyOn(console, 'log').mockImplementation(() => {});
  render(
    <MemoryRouter initialEntries={['/leagues']}>
      <AuthProvider>
        <Probe />
        <SsoProbe />
      </AuthProvider>
    </MemoryRouter>
  );
}

describe('sign-in state from the auth check', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it('knows when a reverse proxy handles sign-in', async () => {
    renderWithCheck({ authenticated: true, authMethod: 'external' });

    expect(await screen.findByText('disabled=false external=true')).toBeInTheDocument();
  });

  it('does not take a Sportarr session for a reverse proxy', async () => {
    renderWithCheck({ authenticated: true, username: 'review' });

    expect(await screen.findByText('disabled=false external=false')).toBeInTheDocument();
  });

  it('does not take sign-in off for a reverse proxy', async () => {
    renderWithCheck({ authenticated: true, authDisabled: true });

    expect(await screen.findByText('disabled=true external=false')).toBeInTheDocument();
  });

  it('knows the button name and the password flag of single sign-on before sign-in', async () => {
    renderWithCheck({ authenticated: false, authMethod: 'sso', ssoProviderName: 'Authentik', ssoPasswordAllowed: true });

    expect(await screen.findByText('in=false sso=true name=Authentik password=true')).toBeInTheDocument();
    expect(screen.getByText('disabled=false external=false')).toBeInTheDocument();
  });

  it('takes the password as not allowed when the answer does not say so', async () => {
    renderWithCheck({ authenticated: false, authMethod: 'sso', ssoProviderName: 42 });

    expect(await screen.findByText('in=false sso=true name= password=false')).toBeInTheDocument();
  });

  it('does not take another method for single sign-on', async () => {
    renderWithCheck({ authenticated: false });

    expect(await screen.findByText('in=false sso=false name= password=false')).toBeInTheDocument();
  });

  it('shows the password form after a sign-out when the method changed away from single sign-on', async () => {
    const user = userEvent.setup();
    const answers = {
      check: { authenticated: true, authMethod: 'sso', ssoProviderName: 'Home ID', ssoPasswordAllowed: false } as Record<string, unknown>,
    };
    renderAppWithCheck(answers);
    const signOut = await screen.findByRole('button', { name: 'Sign Out' });

    // A save on the settings page chose the password method. No reload came after it.
    answers.check = { authenticated: false };
    let answer: () => void = () => {};
    (answers as { hold?: Promise<void> }).hold = new Promise<void>(resolve => { answer = resolve; });
    await user.click(signOut);

    // The login page is there, and the server has not said the method yet.
    // The button of the method from before must not show in that time.
    expect(await screen.findByRole('heading', { name: 'Sign In' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Sign in with Home ID' })).not.toBeInTheDocument();
    expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();

    answer();

    expect(await screen.findByLabelText('Username')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Sign in with Home ID' })).not.toBeInTheDocument();
  });

  it('shows the sign-in button after a sign-out when the method changed to single sign-on', async () => {
    const user = userEvent.setup();
    const answers = { check: { authenticated: true } as Record<string, unknown> };
    renderAppWithCheck(answers);
    const signOut = await screen.findByRole('button', { name: 'Sign Out' });

    answers.check = { authenticated: false, authMethod: 'sso', ssoProviderName: 'Home ID', ssoPasswordAllowed: false };
    await user.click(signOut);

    expect(await screen.findByRole('button', { name: 'Sign in with Home ID' })).toBeInTheDocument();
    // The server would refuse the password, so the page must not offer the form.
    expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();
  });

  it.each(['no answer', 'an error'])('does not count as signed in after a sign-out when the check gets %s', async failure => {
    const user = userEvent.setup();
    let signedOut = false;
    vi.stubGlobal(
      'fetch',
      vi.fn(async (url: string) => {
        if (!String(url).includes('/api/auth/check')) return { ok: true, json: async () => ({}) };
        if (!signedOut) return { ok: true, json: async () => ({ authenticated: true, username: 'owner' }) };
        if (failure === 'no answer') throw new TypeError('Failed to fetch');
        return { ok: false, status: 502, json: async () => ({}) };
      }),
    );
    vi.spyOn(console, 'log').mockImplementation(() => {});
    vi.spyOn(console, 'error').mockImplementation(() => {});
    render(
      <MemoryRouter initialEntries={['/leagues']}>
        <AuthProvider>
          <Probe />
          <SsoProbe />
          <SignOutButton />
        </AuthProvider>
      </MemoryRouter>,
    );
    expect(await screen.findByText('in=true sso=false name= password=false')).toBeInTheDocument();

    signedOut = true;
    await user.click(screen.getByRole('button', { name: 'Sign Out' }));

    // With no answer, a first page load takes the install for one with no sign-in. A sign-out must not.
    expect(await screen.findByText('in=false sso=false name= password=false')).toBeInTheDocument();
    expect(screen.getByText('disabled=false external=false')).toBeInTheDocument();
  });

  it('offers a new try after a sign-out with no answer, and shows the sign-in button when the answer comes', async () => {
    const user = userEvent.setup();
    const answers: { check: Record<string, unknown>; down?: boolean } = {
      check: { authenticated: true, authMethod: 'sso', ssoProviderName: 'Home ID', ssoPasswordAllowed: false },
    };
    renderAppWithCheck(answers);
    vi.spyOn(console, 'error').mockImplementation(() => {});
    const signOut = await screen.findByRole('button', { name: 'Sign Out' });

    // The server is down at the moment of the sign-out.
    answers.down = true;
    answers.check = { authenticated: false, authMethod: 'sso', ssoProviderName: 'Home ID', ssoPasswordAllowed: false };
    await user.click(signOut);

    // The page must not guess. A password form would be a form that the server refuses.
    expect(await screen.findByRole('alert')).toHaveTextContent('This page could not find out how you sign in');
    expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Sign in with Home ID' })).not.toBeInTheDocument();

    // The new try gets no answer either. Nothing changes.
    await user.click(screen.getByRole('button', { name: 'Try again' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('This page could not find out how you sign in');
    expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();

    // The server is back.
    answers.down = false;
    await user.click(screen.getByRole('button', { name: 'Try again' }));

    expect(await screen.findByRole('button', { name: 'Sign in with Home ID' })).toBeInTheDocument();
    expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Try again' })).not.toBeInTheDocument();
  });

  it('offers a new try when the server says that it could not read its sign-in settings', async () => {
    const user = userEvent.setup();
    const answers: Answers = {
      check: { authenticated: true, authMethod: 'sso', ssoProviderName: 'Home ID', ssoPasswordAllowed: false },
    };
    renderAppWithCheck(answers);
    const signOut = await screen.findByRole('button', { name: 'Sign Out' });

    // The server answers, but its read of the settings failed. It then knows no method.
    answers.check = { authenticated: false, unavailable: true };
    await user.click(signOut);

    expect(await screen.findByRole('alert')).toHaveTextContent('This page could not find out how you sign in');
    expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();

    answers.check = { authenticated: false, authMethod: 'sso', ssoProviderName: 'Home ID', ssoPasswordAllowed: false };
    await user.click(screen.getByRole('button', { name: 'Try again' }));

    expect(await screen.findByRole('button', { name: 'Sign in with Home ID' })).toBeInTheDocument();
    expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it('holds the sign-in controls back on a first page load when the server could not read its settings', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => ({ ok: true, json: async () => ({ authenticated: false, unavailable: true }) })));
    vi.spyOn(console, 'log').mockImplementation(() => {});
    render(
      <MemoryRouter initialEntries={['/login']}>
        <AuthProvider>
          <Routes>
            <Route path="/login" element={<LoginPage />} />
          </Routes>
        </AuthProvider>
      </MemoryRouter>,
    );

    expect(await screen.findByRole('alert')).toHaveTextContent('This page could not find out how you sign in');
    expect(screen.getByRole('button', { name: 'Try again' })).toBeInTheDocument();
    expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();
  });

  it.each(['status 502', 'no answer'] as const)('does not go back into the app when the sign-out fails with %s', async failure => {
    const user = userEvent.setup();
    // The session is still good, because the sign-out never reached the server.
    const answers: Answers = { check: { authenticated: true, username: 'owner' }, signOut: failure };
    const fetched = renderAppWithCheck(answers);
    vi.spyOn(console, 'error').mockImplementation(() => {});
    const signOut = await screen.findByRole('button', { name: 'Sign Out' });
    const checksBefore = fetched.mock.calls.filter(call => String(call[0]).includes('/api/auth/check')).length;

    await user.click(signOut);

    expect(await screen.findByRole('alert')).toHaveTextContent('The sign-out did not reach Sportarr');
    // A check now would find the session and take the browser back in.
    expect(fetched.mock.calls.filter(call => String(call[0]).includes('/api/auth/check')).length).toBe(checksBefore);
    expect(screen.queryByRole('button', { name: 'Sign Out' })).not.toBeInTheDocument();
    expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();

    // The new try reaches the server. The session ends, and the check says how to sign in.
    answers.signOut = undefined;
    answers.check = { authenticated: false };
    await user.click(screen.getByRole('button', { name: 'Try again' }));

    expect(await screen.findByLabelText('Username')).toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it.each(['status 502', 'no answer'] as const)(
    'holds the sign-in controls back on a first page load of the login page when the check fails with %s',
    async failure => {
      const user = userEvent.setup();
      let down = true;
      vi.stubGlobal(
        'fetch',
        vi.fn(async (url: string) => {
          if (!String(url).includes('/api/auth/check')) return { ok: true, json: async () => ({}) };
          if (!down) {
            return { ok: true, json: async () => ({ authenticated: false, authMethod: 'sso', ssoProviderName: 'Home ID', ssoPasswordAllowed: false }) };
          }

          if (failure === 'no answer') throw new TypeError('Failed to fetch');
          return { ok: false, status: 502, json: async () => ({}) };
        }),
      );
      vi.spyOn(console, 'log').mockImplementation(() => {});
      vi.spyOn(console, 'error').mockImplementation(() => {});
      render(
        <MemoryRouter initialEntries={['/login']}>
          <AuthProvider>
            <Routes>
              <Route path="/login" element={<LoginPage />} />
            </Routes>
          </AuthProvider>
        </MemoryRouter>,
      );

      // The page does not know the method. A password form would be the wrong form for single sign-on only.
      expect(await screen.findByRole('alert')).toHaveTextContent('This page could not find out how you sign in');
      expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();

      down = false;
      await user.click(screen.getByRole('button', { name: 'Try again' }));

      expect(await screen.findByRole('button', { name: 'Sign in with Home ID' })).toBeInTheDocument();
      expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();
      expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    },
  );

  it.each(['status 502', 'no answer'] as const)('lets the pages of the app go on as before when the first check fails with %s', async failure => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => {
        if (failure === 'no answer') throw new TypeError('Failed to fetch');
        return { ok: false, status: 502, json: async () => ({}) };
      }),
    );
    vi.spyOn(console, 'log').mockImplementation(() => {});
    vi.spyOn(console, 'error').mockImplementation(() => {});
    render(
      <MemoryRouter initialEntries={['/leagues']}>
        <AuthProvider>
          <Probe />
          <SsoProbe />
        </AuthProvider>
      </MemoryRouter>,
    );

    // The app takes an install with no answer for one with no sign-in, as it did before.
    expect(await screen.findByText('disabled=true external=false')).toBeInTheDocument();
    expect(screen.getByText('in=true sso=false name= password=false')).toBeInTheDocument();
  });
});

describe('the sign-in with the message of the server', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  function LdapProbe() {
    const { loginWithMessage, isLdap } = useAuth();
    const [answer, setAnswer] = useState('none');
    return (
      <div>
        <p>{`ldap=${isLdap}`}</p>
        <button
          type="button"
          onClick={() => {
            void loginWithMessage('owner', 'secret', false).then(result => setAnswer(JSON.stringify(result)));
          }}
        >
          Sign in
        </button>
        <p>{answer}</p>
      </div>
    );
  }

  function renderProbe(check: Record<string, unknown>, login: () => Response) {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (url: string) => {
        if (String(url).includes('/api/auth/check')) return { ok: true, json: async () => check };
        return login();
      }),
    );
    vi.spyOn(console, 'log').mockImplementation(() => {});
    render(
      <MemoryRouter initialEntries={['/leagues']}>
        <AuthProvider>
          <LdapProbe />
        </AuthProvider>
      </MemoryRouter>,
    );
  }

  it('knows the ldap method from the check and takes a good sign-in', async () => {
    const user = userEvent.setup();
    renderProbe(
      { authenticated: false, authMethod: 'ldap' },
      () => ({ ok: true, json: async () => ({ success: true }) }) as Response,
    );

    expect(await screen.findByText('ldap=true')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Sign in' }));

    expect(await screen.findByText('{"success":true}')).toBeInTheDocument();
  });

  it('has no message for a wrong password', async () => {
    const user = userEvent.setup();
    renderProbe(
      { authenticated: false, authMethod: 'ldap' },
      () => ({ ok: false, status: 401, json: async () => ({}) }) as Response,
    );

    await user.click(screen.getByRole('button', { name: 'Sign in' }));

    expect(await screen.findByText('{"success":false}')).toBeInTheDocument();
  });

  it('takes the error text of a 503 as the message', async () => {
    const user = userEvent.setup();
    renderProbe(
      { authenticated: false, authMethod: 'ldap' },
      () =>
        ({
          ok: false,
          status: 503,
          json: async () => ({ error: 'The directory server did not answer. Try again in a moment.' }),
        }) as Response,
    );

    await user.click(screen.getByRole('button', { name: 'Sign in' }));

    expect(
      await screen.findByText(
        '{"success":false,"message":"The directory server did not answer. Try again in a moment."}',
      ),
    ).toBeInTheDocument();
  });
});

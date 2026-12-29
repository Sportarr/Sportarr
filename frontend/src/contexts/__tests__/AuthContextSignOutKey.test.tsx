import { useState } from 'react';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { BrowserRouter, Route, Routes, useNavigate } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import apiClient, { clearPrimedApiKey } from '../../api/client';
import ProtectedRoute from '../../components/ProtectedRoute';
import LoginPage from '../../pages/LoginPage';
import { AuthProvider, useAuth } from '../AuthContext';

// The real API client with its real handling of the API key. Only the
// network is made up. A sign-out takes the key away from the page, and
// the page must have it again when the server lets the browser in with no
// sign-in.
const KEY = 'key-of-the-install';

function Leagues() {
  const { logout } = useAuth();
  const [answer, setAnswer] = useState('not asked');
  const load = async () => {
    try {
      await apiClient.get('/leagues');
      setAnswer('leagues loaded');
    } catch {
      setAnswer('leagues refused');
    }
  };
  return (
    <>
      <button type="button" onClick={() => void logout()}>
        Sign Out
      </button>
      <button type="button" onClick={() => void load()}>
        Load leagues
      </button>
      <p>{answer}</p>
    </>
  );
}

// Stands for the Back button of the browser on the login page.
function BackIntoTheApp() {
  const navigate = useNavigate();
  return (
    <button type="button" onClick={() => navigate('/leagues')}>
      Back into the app
    </button>
  );
}

// Stands for a link to another page of the app.
function OpenTheCalendar() {
  const navigate = useNavigate();
  return (
    <button type="button" onClick={() => navigate('/calendar')}>
      Open the calendar
    </button>
  );
}

function answer(body: unknown) {
  return { ok: true, status: 200, headers: new Headers({ 'content-type': 'application/json' }), json: async () => body };
}

describe('the API key of the page after a sign-out', () => {
  let check: Record<string, unknown>;
  let signOutFails = false;
  // A test can hold the answer of one auth check back, and say how that check ends.
  let heldCheck: Promise<void> | undefined;
  let heldCheckEnds: 'signed in' | 'status 502' | 'no answer' = 'signed in';
  // A test can hold the answer of one sign-out back. That sign-out then fails.
  let heldSignOut: Promise<void> | undefined;
  // A test can hold one read of the API key back.
  let heldKeyRead: Promise<void> | undefined;
  // A test can make the server refuse the reads of the API key.
  let keyReadFails = false;
  // How many answers that a test held back have gone out since. A test
  // waits for this before it says what the late answer did not change.
  let lateAnswers = 0;
  const sentKeys: string[] = [];
  const adapter = apiClient.defaults.adapter;
  const fetched = vi.fn(async (url: string, init?: RequestInit) => {
    const path = String(url);
    if (path.includes('/api/logout')) {
      const held = heldSignOut;
      heldSignOut = undefined;
      if (held) {
        await held;
        lateAnswers += 1;
        return { ...answer({}), ok: false, status: 502 };
      }

      return signOutFails ? { ...answer({}), ok: false, status: 502 } : answer({});
    }

    // The password sign-in. The server takes every password in these tests.
    if (path.includes('/api/login')) return answer({ success: true });

    if (path.includes('/api/auth/check')) {
      const held = heldCheck;
      heldCheck = undefined;
      const body = check;
      if (held) {
        await held;
        lateAnswers += 1;
        if (heldCheckEnds === 'no answer') throw new TypeError('Failed to fetch');
        if (heldCheckEnds === 'status 502') return { ...answer({}), ok: false, status: 502 };
      }

      return answer(body);
    }

    // The server gives the key only to a browser that the check lets in.
    if (path.includes('/initialize.json')) {
      const held = heldKeyRead;
      heldKeyRead = undefined;
      // A real request ends with an error when the page gives it up.
      const givenUp = new Promise<never>((_, reject) => {
        init?.signal?.addEventListener('abort', () => reject(new DOMException('The read was given up.', 'AbortError')));
      });
      await Promise.race([held, givenUp]);
      if (held) lateAnswers += 1;
      if (keyReadFails) return { ...answer({}), ok: false, status: 500 };
      return answer({ apiKey: check.authenticated === true ? KEY : '' });
    }

    return answer({});
  });

  beforeEach(() => {
    window.history.pushState({}, '', '/leagues');
    signOutFails = false;
    heldCheck = undefined;
    heldCheckEnds = 'signed in';
    heldSignOut = undefined;
    heldKeyRead = undefined;
    keyReadFails = false;
    lateAnswers = 0;
    window.Sportarr = { apiRoot: '/api', apiKey: KEY, urlBase: '', version: 'test' };
    sentKeys.length = 0;
    fetched.mockClear();
    vi.spyOn(console, 'log').mockImplementation(() => {});
    vi.stubGlobal('fetch', fetched);
    // The API answers only to the key, as the server does for every method.
    apiClient.defaults.adapter = async config => {
      const key = String(config.headers['X-Api-Key'] ?? '');
      sentKeys.push(key);
      if (key !== KEY) throw new Error('Request failed with status code 401');
      return { data: [], status: 200, statusText: 'OK', headers: { 'content-type': 'application/json' }, config };
    };
  });

  afterEach(() => {
    // The client keeps a read of the key that is still on its way. A test
    // that held one back for good must not leave it to the next test.
    clearPrimedApiKey();
    apiClient.defaults.adapter = adapter;
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  function renderApp() {
    render(
      <BrowserRouter>
        <AuthProvider>
          <BackIntoTheApp />
          <Routes>
            <Route path="/login" element={<LoginPage />} />
            <Route path="/leagues" element={<Leagues />} />
          </Routes>
        </AuthProvider>
      </BrowserRouter>,
    );
  }

  it('is there again when the method changed to no sign-in before the sign-out', async () => {
    const user = userEvent.setup();
    check = { authenticated: true, authMethod: 'sso', ssoProviderName: 'Home ID', ssoPasswordAllowed: false };
    renderApp();
    await user.click(await screen.findByRole('button', { name: 'Load leagues' }));
    expect(await screen.findByText('leagues loaded')).toBeInTheDocument();

    // A save on the settings page chose no sign-in. No reload came after it.
    check = { authenticated: true, authDisabled: true };
    await user.click(screen.getByRole('button', { name: 'Sign Out' }));

    // The server needs no sign-in, so the app shows again. Its requests need the key.
    await user.click(await screen.findByRole('button', { name: 'Load leagues' }));
    expect(await screen.findByText('leagues loaded')).toBeInTheDocument();
    expect(sentKeys).toEqual([KEY, KEY]);
    expect(window.location.pathname).toBe('/leagues');
  });

  it('stays away when the sign-out did not reach the server, although the session is still good', async () => {
    const user = userEvent.setup();
    check = { authenticated: true, username: 'owner' };
    renderApp();
    await screen.findByRole('button', { name: 'Sign Out' });
    vi.spyOn(console, 'error').mockImplementation(() => {});

    signOutFails = true;
    await user.click(screen.getByRole('button', { name: 'Sign Out' }));

    // The person asked for a sign-out. The page must not take the browser back in by itself.
    expect(await screen.findByRole('alert')).toHaveTextContent('The sign-out did not reach Sportarr');
    expect(window.location.pathname).toBe('/login');
    expect(window.Sportarr.apiKey).toBe('');
    expect(fetched.mock.calls.some(call => String(call[0]).includes('/initialize.json'))).toBe(false);
  });

  it.each(['signed in', 'status 502', 'no answer'] as const)(
    'stays away when a check from before the failed sign-out ends after it with %s',
    async ending => {
      const user = userEvent.setup();
      // The check that starts with the page is slow. The app is in use while it is on its way.
      let endTheCheck: () => void = () => {};
      heldCheck = new Promise<void>(resolve => {
        endTheCheck = resolve;
      });
      heldCheckEnds = ending;
      check = { authenticated: true, username: 'owner' };
      renderApp();
      vi.spyOn(console, 'error').mockImplementation(() => {});

      signOutFails = true;
      await user.click(await screen.findByRole('button', { name: 'Sign Out' }));
      expect(await screen.findByRole('alert')).toHaveTextContent('The sign-out did not reach Sportarr');

      // The old check ends now. Whatever it says, it must not undo what the sign-out left.
      endTheCheck();
      await afterTheLateAnswer();

      expect(screen.getByRole('alert')).toHaveTextContent('The sign-out did not reach Sportarr');
      expect(screen.queryByRole('button', { name: 'Sign Out' })).not.toBeInTheDocument();
      expect(window.location.pathname).toBe('/login');
      expect(window.Sportarr.apiKey).toBe('');
      expect(fetched.mock.calls.some(call => String(call[0]).includes('/initialize.json'))).toBe(false);
    },
  );

  it('stays away when a read of the key from before the failed sign-out ends after it', async () => {
    const user = userEvent.setup();
    // The page opens on the login page with a good session. The check says
    // so, and the read of the key that follows it is slow.
    window.history.pushState({}, '', '/login');
    window.Sportarr.apiKey = '';
    let endTheKeyRead: () => void = () => {};
    heldKeyRead = new Promise<void>(resolve => {
      endTheKeyRead = resolve;
    });
    check = { authenticated: true, username: 'owner' };
    renderApp();
    vi.spyOn(console, 'error').mockImplementation(() => {});

    // The person does not wait and goes back into the app, then signs out. The sign-out fails.
    await user.click(await screen.findByRole('button', { name: 'Back into the app' }));
    signOutFails = true;
    await user.click(await screen.findByRole('button', { name: 'Sign Out' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('The sign-out did not reach Sportarr');

    // The old read ends now. The check that waited for it must not move the browser into the app.
    endTheKeyRead();
    await afterTheLateAnswer();

    expect(screen.getByRole('alert')).toHaveTextContent('The sign-out did not reach Sportarr');
    expect(screen.queryByRole('button', { name: 'Sign Out' })).not.toBeInTheDocument();
    expect(window.location.pathname).toBe('/login');
    expect(window.Sportarr.apiKey).toBe('');
  });

  it('takes the result of the newer sign-out when two were asked for', async () => {
    const user = userEvent.setup();
    check = { authenticated: true, username: 'owner' };
    renderApp();
    const signOut = await screen.findByRole('button', { name: 'Sign Out' });
    vi.spyOn(console, 'error').mockImplementation(() => {});
    // The first sign-out is slow and fails in the end. The person presses the button again, and that one works.
    let endTheFirst: () => void = () => {};
    heldSignOut = new Promise<void>(resolve => {
      endTheFirst = resolve;
    });

    await user.click(signOut);
    check = { authenticated: false };
    await user.click(signOut);
    expect(await screen.findByLabelText('Username')).toBeInTheDocument();

    endTheFirst();
    await afterTheLateAnswer();

    // The late failure of the first one must not put its notice over the login form.
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(screen.getByLabelText('Username')).toBeInTheDocument();

    // It must not hold later checks back either. The newer sign-out worked.
    const checks = asked('/api/auth/check');
    await user.click(screen.getByRole('button', { name: 'Back into the app' }));
    await waitFor(() => expect(asked('/api/auth/check')).toBe(checks + 1));
  });

  // The app guards its pages. With the guard, the Back button on the login
  // page takes the browser to an app page, and the guard sends it straight
  // to the login page again.
  function renderGuardedApp() {
    render(
      <BrowserRouter>
        <AuthProvider>
          <BackIntoTheApp />
          <OpenTheCalendar />
          <Routes>
            <Route path="/login" element={<LoginPage />} />
            <Route
              path="/leagues"
              element={
                <ProtectedRoute>
                  <Leagues />
                </ProtectedRoute>
              }
            />
            <Route path="/calendar" element={<p>the calendar</p>} />
          </Routes>
        </AuthProvider>
      </BrowserRouter>,
    );
  }

  const asked = (path: string) => fetched.mock.calls.filter(call => String(call[0]).includes(path)).length;

  // Waits until the answer that a test held back has gone out, and then
  // for the page to act on it. Without the first wait, a slow machine
  // could look at the page before the late answer arrived.
  async function afterTheLateAnswer() {
    await waitFor(() => expect(lateAnswers).toBe(1));
    await new Promise(resolve => setTimeout(resolve, 200));
  }

  it('stays away after a failed sign-out when the person goes back, although the session is still good', async () => {
    const user = userEvent.setup();
    check = { authenticated: true, username: 'owner' };
    renderGuardedApp();
    await screen.findByRole('button', { name: 'Sign Out' });
    vi.spyOn(console, 'error').mockImplementation(() => {});
    signOutFails = true;
    await user.click(screen.getByRole('button', { name: 'Sign Out' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('The sign-out did not reach Sportarr');
    const checksBefore = asked('/api/auth/check');

    // The Back button. A check now would find the good session, give the key back and move into the app.
    await user.click(screen.getByRole('button', { name: 'Back into the app' }));
    await new Promise(resolve => setTimeout(resolve, 200));

    expect(screen.getByRole('alert')).toHaveTextContent('The sign-out did not reach Sportarr');
    expect(screen.queryByRole('button', { name: 'Sign Out' })).not.toBeInTheDocument();
    expect(window.location.pathname).toBe('/login');
    expect(window.Sportarr.apiKey).toBe('');
    expect(asked('/api/auth/check')).toBe(checksBefore);
    expect(asked('/initialize.json')).toBe(0);

    // "Try again" still sends the sign-out. A sign-out that works ends the hold.
    signOutFails = false;
    check = { authenticated: false };
    await user.click(screen.getByRole('button', { name: 'Try again' }));
    expect(await screen.findByLabelText('Username')).toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(asked('/api/logout')).toBe(2);

    // From here on a check counts again.
    const checksAfter = asked('/api/auth/check');
    await user.click(screen.getByRole('button', { name: 'Back into the app' }));
    await waitFor(() => expect(asked('/api/auth/check')).toBe(checksAfter + 1));
    expect(await screen.findByLabelText('Username')).toBeInTheDocument();
  });

  it('keeps the notice of a failed sign-out when the person goes back and the server gives no answer', async () => {
    const user = userEvent.setup();
    check = { authenticated: true, username: 'owner' };
    renderGuardedApp();
    await screen.findByRole('button', { name: 'Sign Out' });
    vi.spyOn(console, 'error').mockImplementation(() => {});
    signOutFails = true;
    await user.click(screen.getByRole('button', { name: 'Sign Out' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('The sign-out did not reach Sportarr');

    // A check that failed here would put the other notice in its place.
    // "Try again" would then ask for the method and not send the sign-out.
    let endTheCheck: () => void = () => {};
    heldCheck = new Promise<void>(resolve => {
      endTheCheck = resolve;
    });
    heldCheckEnds = 'no answer';
    await user.click(screen.getByRole('button', { name: 'Back into the app' }));
    endTheCheck();
    await new Promise(resolve => setTimeout(resolve, 200));

    expect(screen.getByRole('alert')).toHaveTextContent('The sign-out did not reach Sportarr');
    // No check started, so the answer that was held back is still unused. The check after the sign-out gets a plain one.
    heldCheck = undefined;
    signOutFails = false;
    check = { authenticated: false };
    await user.click(screen.getByRole('button', { name: 'Try again' }));
    expect(await screen.findByLabelText('Username')).toBeInTheDocument();
    expect(asked('/api/logout')).toBe(2);
  });

  it('shows no sign-in control to a signed-in browser while its key is read', async () => {
    window.history.pushState({}, '', '/login');
    window.Sportarr.apiKey = '';
    let endTheKeyRead: () => void = () => {};
    heldKeyRead = new Promise<void>(resolve => {
      endTheKeyRead = resolve;
    });
    check = { authenticated: true, username: 'owner' };
    renderGuardedApp();

    await waitFor(() => expect(asked('/initialize.json')).toBe(1));
    await new Promise(resolve => setTimeout(resolve, 100));
    // The check said "signed in". A password form here would be for nobody.
    expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();

    endTheKeyRead();
    expect(await screen.findByRole('button', { name: 'Sign Out' })).toBeInTheDocument();
    expect(window.location.pathname).toBe('/leagues');
    expect(window.Sportarr.apiKey).toBe(KEY);
  });

  it('goes on into the app when the read of the key fails', async () => {
    window.history.pushState({}, '', '/login');
    window.Sportarr.apiKey = '';
    keyReadFails = true;
    check = { authenticated: true, username: 'owner' };
    vi.spyOn(console, 'error').mockImplementation(() => {});
    renderGuardedApp();

    // The browser is signed in. The app asks for the key again with its first request.
    expect(await screen.findByRole('button', { name: 'Sign Out' })).toBeInTheDocument();
    expect(window.location.pathname).toBe('/leagues');
    expect(window.Sportarr.apiKey).toBe('');
  });

  it('goes on into the app when the read of the key gets no answer in 10 seconds, and reads it with the next request', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime });
    vi.spyOn(console, 'error').mockImplementation(() => {});
    try {
      window.history.pushState({}, '', '/login');
      window.Sportarr.apiKey = '';
      // The server never answers this read.
      heldKeyRead = new Promise<void>(() => {});
      check = { authenticated: true, username: 'owner' };
      renderGuardedApp();
      await waitFor(() => expect(asked('/initialize.json')).toBe(1));
      // The clock of the test also moves with real time. The two looks are
      // 5 seconds away from the limit, so a slow machine does not change
      // what they see.
      await vi.advanceTimersByTimeAsync(5000);
      expect(screen.queryByRole('button', { name: 'Sign Out' })).not.toBeInTheDocument();
      expect(window.location.pathname).toBe('/login');

      await vi.advanceTimersByTimeAsync(10000);

      // Without an end of the wait, the login page would show no control for good.
      expect(await screen.findByRole('button', { name: 'Sign Out' })).toBeInTheDocument();
      expect(window.location.pathname).toBe('/leagues');

      // The read that got no answer is gone. The first request of the app starts a new one, and the server answers it.
      await user.click(screen.getByRole('button', { name: 'Load leagues' }));
      expect(await screen.findByText('leagues loaded')).toBeInTheDocument();
      expect(asked('/initialize.json')).toBe(2);
      expect(sentKeys).toEqual([KEY]);
    } finally {
      vi.useRealTimers();
    }
  });

  it('takes a password sign-in as good when the read of the key fails after it', async () => {
    const user = userEvent.setup();
    window.history.pushState({}, '', '/login');
    window.Sportarr.apiKey = '';
    check = { authenticated: false };
    vi.spyOn(console, 'error').mockImplementation(() => {});
    renderGuardedApp();
    await user.type(await screen.findByLabelText('Username'), 'owner');
    await user.type(screen.getByLabelText('Password'), 'correct horse battery');

    // The server takes the password and makes the session. The read of the key that follows fails.
    check = { authenticated: true, username: 'owner' };
    keyReadFails = true;
    await user.click(screen.getByRole('button', { name: 'Sign In' }));

    // "Invalid username or password" here would be wrong. The browser is signed in.
    expect(await screen.findByRole('button', { name: 'Sign Out' })).toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(window.location.pathname).toBe('/leagues');
    expect(asked('/api/login')).toBe(1);

    // The first request of the app reads the key again.
    keyReadFails = false;
    await user.click(screen.getByRole('button', { name: 'Load leagues' }));
    expect(await screen.findByText('leagues loaded')).toBeInTheDocument();
    expect(sentKeys).toEqual([KEY]);
  });

  it('leaves the browser where the person went while the key was read', async () => {
    const user = userEvent.setup();
    // The login page sends a signed-in browser on to the leagues.
    window.history.pushState({}, '', '/login');
    window.Sportarr.apiKey = '';
    let endTheKeyRead: () => void = () => {};
    heldKeyRead = new Promise<void>(resolve => {
      endTheKeyRead = resolve;
    });
    check = { authenticated: true, username: 'owner' };
    renderGuardedApp();
    await waitFor(() => expect(asked('/initialize.json')).toBe(1));

    // The person does not wait and opens another page.
    await user.click(screen.getByRole('button', { name: 'Open the calendar' }));
    expect(await screen.findByText('the calendar')).toBeInTheDocument();
    endTheKeyRead();
    await afterTheLateAnswer();

    // The old check saw the login page before its wait. It must not send the browser on from there now.
    expect(window.location.pathname).toBe('/calendar');
    expect(screen.getByText('the calendar')).toBeInTheDocument();
  });

  it('stays away when the server still asks for a sign-in', async () => {
    const user = userEvent.setup();
    check = { authenticated: true, authMethod: 'sso', ssoProviderName: 'Home ID', ssoPasswordAllowed: false };
    renderApp();
    await screen.findByRole('button', { name: 'Sign Out' });

    check = { authenticated: false };
    await user.click(screen.getByRole('button', { name: 'Sign Out' }));

    expect(await screen.findByLabelText('Username')).toBeInTheDocument();
    expect(window.Sportarr.apiKey).toBe('');
    expect(fetched.mock.calls.some(call => String(call[0]).includes('/initialize.json'))).toBe(false);
    await expect(apiClient.get('/leagues')).rejects.toThrow();
    expect(sentKeys).toEqual(['']);
  });
});

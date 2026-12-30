import { createContext, useContext, useState, useEffect, useRef, useCallback } from 'react';
import type { ReactNode } from 'react';
import { useNavigate, useLocation } from 'react-router-dom';
import { createRequestUrl } from '../utils/request';
import { primeApiKey, clearPrimedApiKey } from '../api/client';

export type SignInHold = 'none' | 'method-unknown' | 'sign-out-failed';

// How long the auth check waits for the server.
const AUTH_WAIT_MS = 10000;

interface AuthState {
  isAuthenticated: boolean;
  isAuthRequired: boolean;
  isAuthDisabled: boolean;
  // A reverse proxy signs the user in. Sportarr has no session to end.
  isExternalAuth: boolean;
  // Single sign-on is the method. The login page then shows one button.
  isSingleSignOn: boolean;
  ssoProviderName: string;
  // The username and password also sign in beside single sign-on.
  ssoPasswordAllowed: boolean;
  // LDAP is the method. The login page then shows the password form, and
  // the directory accounts sign in with it.
  isLdap: boolean;
  // Why the login page holds its sign-in controls back and offers a new try.
  //   method-unknown   the server could not say how this install signs in
  //   sign-out-failed  the sign-out did not reach the server, so the
  //                    session of this browser can still be there
  signInHold: SignInHold;
  isLoading: boolean;
}

interface AuthContextType extends AuthState {
  login: (username: string, password: string, rememberMe: boolean) => Promise<boolean>;
  // The sign-in with the answer of the server. The message holds the error
  // text of a 503 answer, for a directory server that did not answer.
  loginWithMessage: (username: string, password: string, rememberMe: boolean) => Promise<{ success: boolean; message?: string }>;
  logout: () => Promise<void>;
  // Asks the server for the sign-in method again, for a browser that is signed out.
  retrySignInMethod: () => Promise<void>;
  // Resolves to false when the server gave no usable answer.
  checkAuth: () => Promise<boolean>;
}

const AuthContext = createContext<AuthContextType | undefined>(undefined);

// Initial state: loading=true prevents any routing decisions until auth is checked
const initialAuthState: AuthState = {
  isAuthenticated: false,
  isAuthRequired: false,
  isAuthDisabled: false, // Changed to false - safer default while loading
  isExternalAuth: false,
  isSingleSignOn: false,
  ssoProviderName: '',
  ssoPasswordAllowed: false,
  isLdap: false,
  signInHold: 'none',
  isLoading: true,
};

function normalizeAppPath(path: string): string {
  const urlBase = window.Sportarr?.urlBase || '';
  if (!path) {
    return '/leagues';
  }

  // The router adds the base itself, so it has to come off here. Matching only
  // on a trailing slash missed the base on its own, which is exactly what a
  // return to the application root looks like, and the router then added it a
  // second time and landed on /sportarr/sportarr with no route behind it.
  if (urlBase && path === urlBase) {
    return '/';
  }

  if (urlBase && path.startsWith(urlBase + '/')) {
    return path.slice(urlBase.length) || '/';
  }

  return path.startsWith('/') ? path : `/${path}`;
}

// The path of the browser without the URL base, so "/login" compares right
// under any base. window.location.pathname includes the base.
function currentAppPath(): string {
  const urlBase = window.Sportarr?.urlBase || '';
  return window.location.pathname.startsWith(urlBase)
    ? window.location.pathname.slice(urlBase.length) || '/'
    : window.location.pathname;
}

export function AuthProvider({ children }: { children: ReactNode }) {
  // Use a single state object to ensure atomic updates and prevent flash
  const [authState, setAuthState] = useState<AuthState>(initialAuthState);
  const navigate = useNavigate();
  const location = useLocation();
  const hasCheckedAuth = useRef(false);
  const lastPathRef = useRef(location.pathname);
  // Counts the sign-outs. A check that started before a sign-out is out of
  // date when its answer comes. It must not change the state, give the API
  // key back or move the browser. Without this, a check that was still on
  // its way could take a browser back into the app after a sign-out.
  const authRun = useRef(0);
  // True from a sign-out that did not reach the server until a sign-out
  // works. The session of this browser can still be good in that time. A
  // check would find it and take the browser back into the app, for
  // example after the Back button. So no check counts while this is set.
  const signOutFailed = useRef(false);

  const runAuthCheck = useCallback(async (): Promise<'answered' | 'failed' | 'superseded'> => {
    const run = authRun.current;
    const superseded = () => authRun.current !== run || signOutFailed.current;
    if (superseded()) return 'superseded';
    try {
      console.log('[AUTH] Checking authentication status...');

      // Add timeout to prevent infinite loading on slow/mobile networks
      const controller = new AbortController();
      const timeoutId = setTimeout(() => controller.abort(), AUTH_WAIT_MS);

      const response = await fetch(createRequestUrl('/api/auth/check'), {
        signal: controller.signal,
      });
      clearTimeout(timeoutId);
      console.log('[AUTH] Current path:', currentAppPath());

      if (response.ok) {
        const data = await response.json();
        if (superseded()) return 'superseded';
        console.log('[AUTH] Auth check response:', data);

        // The server could not read its sign-in settings. It answers "not
        // signed in" and says that it does not know the method.
        if (data.unavailable === true) {
          setAuthState({
            isAuthenticated: false,
            isAuthDisabled: false,
            isAuthRequired: true,
            isExternalAuth: false,
            isSingleSignOn: false,
            ssoProviderName: '',
            ssoPasswordAllowed: false,
            isLdap: false,
            signInHold: 'method-unknown',
            isLoading: false,
          });
          return 'failed';
        }

        // Calculate all state values first
        const authenticated = data.authenticated === true;
        const authDisabled = data.authDisabled === true;
        const authRequired = !authDisabled && !authenticated;

        if (authenticated && currentAppPath() === '/login') {
          // A sign-out took the API key of this page away, and it stopped
          // the page from asking for the key by itself. A browser that is
          // in without a sign-in, because the method changed in the
          // meantime, needs the key back before it leaves the login page.
          // The state changes only after this read. Until then the login
          // page shows no sign-in control to a browser that is signed in.
          // The client ends a read that gets no answer after 10 seconds.
          // The browser then goes on without the key, and the first
          // request of the app starts a new read.
          try {
            await primeApiKey();
          } catch (error) {
            console.error('[AUTH] Failed to read the API key:', error);
          }

          // The read of the key takes time. A sign-out can have started in it.
          if (superseded()) return 'superseded';
        }

        // Update all state atomically in a single setState call
        // This prevents any intermediate state that could cause a flash
        setAuthState({
          isAuthenticated: authenticated,
          isAuthDisabled: authDisabled,
          isAuthRequired: authRequired,
          isExternalAuth: data.authMethod === 'external',
          isSingleSignOn: data.authMethod === 'sso',
          ssoProviderName: typeof data.ssoProviderName === 'string' ? data.ssoProviderName : '',
          ssoPasswordAllowed: data.ssoPasswordAllowed === true,
          isLdap: data.authMethod === 'ldap',
          signInHold: 'none',
          isLoading: false,
        });

        // If on login page and authenticated, redirect to returnUrl or main app
        // This is the ONLY navigation we do - ProtectedRoute handles redirects TO login
        // The path is read again here. The person can have left the login
        // page while the key was read, and stays where they went.
        if (authenticated && currentAppPath() === '/login') {
          const searchParams = new URLSearchParams(window.location.search);
          const returnUrl = normalizeAppPath(searchParams.get('returnUrl') || '/leagues');
          console.log('[AUTH] Already authenticated on login page, redirecting to:', returnUrl);
          navigate(returnUrl, { replace: true });
        }

        return 'answered';
      } else {
        if (superseded()) return 'superseded';
        // Error - assume auth disabled to avoid blocking
        // The pages of the app go on as before. The login page does not
        // know the method on this guess, so it holds its sign-in controls
        // back and offers a new try. A password form here was the wrong
        // form for an install with single sign-on only.
        console.error('[AUTH] Auth check failed with status:', response.status);
        setAuthState({
          isAuthenticated: true,
          isAuthDisabled: true,
          isAuthRequired: false,
          isExternalAuth: false,
          isSingleSignOn: false,
          ssoProviderName: '',
          ssoPasswordAllowed: false,
          isLdap: false,
          signInHold: 'method-unknown',
          isLoading: false,
        });
        return 'failed';
      }
    } catch (error) {
      if (superseded()) return 'superseded';
      // Network error or timeout - assume auth disabled to avoid blocking
      if (error instanceof Error && error.name === 'AbortError') {
        console.error('[AUTH] Auth check timed out after 10 seconds');
      } else {
        console.error('[AUTH] Failed to check authentication:', error);
      }
      setAuthState({
        isAuthenticated: true,
        isAuthDisabled: true,
        isAuthRequired: false,
        isExternalAuth: false,
        isSingleSignOn: false,
        ssoProviderName: '',
        ssoPasswordAllowed: false,
        isLdap: false,
        signInHold: 'method-unknown',
        isLoading: false,
      });
      return 'failed';
    }
  }, [navigate]);

  const checkAuth = useCallback(async () => (await runAuthCheck()) === 'answered', [runAuthCheck]);

  // Initial auth check on mount only
  useEffect(() => {
    if (!hasCheckedAuth.current) {
      console.log('[AUTH] AuthContext mounted, checking auth once');
      hasCheckedAuth.current = true;
      checkAuth();
    }
  }, [checkAuth]);

  // Re-check only when navigating to protected routes from login
  useEffect(() => {
    const previousPath = lastPathRef.current;
    lastPathRef.current = location.pathname;

    // Only re-check when leaving login page (user just authenticated)
    if (previousPath === '/login' && location.pathname !== '/login') {
      console.log('[AUTH] Navigated away from login page, re-checking');
      checkAuth();
    }
  }, [location.pathname, checkAuth]);

  // The sign-in of the login page. The message holds the error text of the
  // server when it answers 503, for a directory server that did not answer.
  const loginWithMessage = async (
    username: string,
    password: string,
    rememberMe: boolean,
  ): Promise<{ success: boolean; message?: string }> => {
    try {
      const response = await fetch(createRequestUrl('/api/login'), {
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
        },
        body: JSON.stringify({ username, password, rememberMe }),
      });

      if (response.ok) {
        const data = await response.json();
        if (data.success) {
          // Prime API key immediately after login to avoid first-page 401 race
          // before a hard reload or auth re-check updates in-memory window.Sportarr.
          // The session exists from here on. A read of the key that fails,
          // or that the client ends after 10 seconds, must not make the
          // sign-in look refused. The first request of the app reads the
          // key again.
          try {
            await primeApiKey();
          } catch (error) {
            console.error('[AUTH] Failed to read the API key:', error);
          }
          setAuthState(prev => ({ ...prev, isAuthenticated: true }));
          return { success: true };
        }
      } else if (response.status === 503) {
        // The directory server did not answer. The server sends its one
        // sentence, and the login page shows it.
        const data = await response.json().catch(() => ({}));
        if (typeof data.error === 'string' && data.error !== '') {
          return { success: false, message: data.error };
        }
      }
      return { success: false };
    } catch (error) {
      console.error('Login failed:', error);
      return { success: false };
    }
  };

  const login = async (username: string, password: string, rememberMe: boolean): Promise<boolean> =>
    (await loginWithMessage(username, password, rememberMe)).success;

  // Asks the server how a signed-out browser signs in. The method can have
  // changed since the last check, for example by a save on the settings
  // page, and the login page takes its button and its form from the check.
  const retrySignInMethod = async () => {
    setAuthState(prev => ({ ...prev, isAuthenticated: false, isLoading: true }));
    if ((await runAuthCheck()) === 'failed') {
      // The server gave no answer. The check then takes the install for
      // one with no sign-in, which fits a first page load. A browser that
      // signed out must not count as signed in on a guess, and the login
      // page must not show the controls of a method that it only assumes.
      setAuthState(prev => ({
        ...prev,
        isAuthenticated: false,
        isAuthDisabled: false,
        isAuthRequired: true,
        signInHold: 'method-unknown',
        isLoading: false,
      }));
    }
  };

  const logout = async () => {
    // A check that is still on its way is out of date from here on.
    const run = ++authRun.current;
    let ended = false;
    try {
      const response = await fetch(createRequestUrl('/api/logout'), { method: 'POST', credentials: 'include' });
      ended = response.ok;
    } catch (error) {
      console.error('Logout failed:', error);
    }

    // A newer sign-out has started. It decides what the page shows.
    if (authRun.current !== run) return;
    signOutFailed.current = !ended;
    clearPrimedApiKey();
    navigate('/login');
    if (!ended) {
      // The session can still be there. The auth check would find it and
      // take the browser back into the app, as if nobody had asked for a
      // sign-out. So the login page says what happened and offers the
      // sign-out again. No check counts until a sign-out works.
      setAuthState(prev => ({
        ...prev,
        isAuthenticated: false,
        isAuthDisabled: false,
        isAuthRequired: true,
        signInHold: 'sign-out-failed',
        isLoading: false,
      }));
      return;
    }

    await retrySignInMethod();
  };

  return (
    <AuthContext.Provider
      value={{
        ...authState,
        login,
        loginWithMessage,
        logout,
        retrySignInMethod,
        checkAuth,
      }}
    >
      {children}
    </AuthContext.Provider>
  );
}

export function useAuth() {
  const context = useContext(AuthContext);
  if (context === undefined) {
    throw new Error('useAuth must be used within an AuthProvider');
  }
  return context;
}

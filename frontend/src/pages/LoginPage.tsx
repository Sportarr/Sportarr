import { useState } from 'react';
import { useNavigate, useSearchParams } from 'react-router-dom';
import { LockClosedIcon } from '@heroicons/react/24/outline';
import { useAuth } from '../contexts/AuthContext';
import { createRequestUrl } from '../utils/request';
import { BUTTON_PRIMARY } from '../utils/designTokens';

// The server sends the browser back here with one of these codes when a
// single sign-on did not end in a session.
const SSO_ERRORS: Record<string, string> = {
  canceled: 'Sign-in was canceled.',
  not_allowed: 'This account may not use this Sportarr.',
  expired: 'The sign-in ran out of time, or it was started in another browser. Try again.',
  provider_unreachable: 'The sign-in provider did not answer. Try again in a moment.',
  provider_refused: 'The sign-in provider refused the sign-in.',
  provider_answer: 'The answer of the sign-in provider did not pass the checks.',
  not_configured: 'Single sign-on is not set up completely.',
  busy: 'Too many sign-ins are in progress. Try again in a few minutes.',
};

function normalizeAppPath(path: string): string {
  const urlBase = window.Sportarr?.urlBase || '';
  if (!path) {
    return '/leagues';
  }

  // The router adds the base itself, so it has to come off here. Matching
  // only on a trailing slash missed the base on its own, which is exactly what
  // a return to the application root looks like, and the router then added it
  // a second time and landed on /sportarr/sportarr with no route behind it.
  if (urlBase && path === urlBase) {
    return '/';
  }

  if (urlBase && path.startsWith(urlBase + '/')) {
    return path.slice(urlBase.length) || '/';
  }

  return path.startsWith('/') ? path : `/${path}`;
}

export default function LoginPage() {
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [rememberMe, setRememberMe] = useState(false);
  const [error, setError] = useState('');
  const [loading, setLoading] = useState(false);
  const [retrying, setRetrying] = useState(false);
  const navigate = useNavigate();
  const [searchParams] = useSearchParams();
  const { loginWithMessage, logout, isLoading, signInHold, retrySignInMethod, isSingleSignOn, isLdap, ssoProviderName,
    ssoPasswordAllowed } = useAuth();
  const returnUrl = searchParams.get('returnUrl') || '/leagues';
  const ssoErrorCode = searchParams.get('error');
  // The code comes from the address bar. Only a code of the list gets a
  // text. A name that every object has, such as "constructor", must not
  // find one.
  const knownSsoError = ssoErrorCode !== null && Object.prototype.hasOwnProperty.call(SSO_ERRORS, ssoErrorCode);
  const ssoError = isSingleSignOn && ssoErrorCode ? (knownSsoError ? SSO_ERRORS[ssoErrorCode] : 'Sign-in failed.') : '';
  // The page learns the sign-in method from the server. Until that answer
  // is there, it shows neither the button nor the form, because the wrong
  // one of the two could show. When the server could not say the method,
  // or when a sign-out did not reach it, the page says so and offers a new
  // try.
  const methodKnown = !isLoading && signInHold === 'none';
  const showSingleSignOn = methodKnown && isSingleSignOn;
  const showPasswordForm = methodKnown && (!isSingleSignOn || ssoPasswordAllowed);

  // A new try can take as long as the server needs to answer. The button
  // is off for that time, so one press starts one try.
  const tryAgain = async () => {
    setRetrying(true);
    try {
      await (signInHold === 'sign-out-failed' ? logout() : retrySignInMethod());
    } finally {
      setRetrying(false);
    }
  };

  // A full page load, because the server answers with a redirect to the provider.
  const startSingleSignOn = () => {
    window.location.assign(
      `${createRequestUrl('/api/auth/sso/start')}?returnUrl=${encodeURIComponent(normalizeAppPath(returnUrl))}`,
    );
  };

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    setError('');
    setLoading(true);

    try {
      const result = await loginWithMessage(username, password, rememberMe);
      if (result.success) {
        // Login successful, redirect with router-aware path so basename/urlBase is preserved.
        navigate(normalizeAppPath(returnUrl), { replace: true });
      } else {
        // The server sent its one sentence with a 503, for a directory
        // server that did not answer. Else the answer is a wrong password.
        setError(result.message || 'Invalid username or password');
      }
    } catch (error) {
      setError('An error occurred. Please try again.');
    } finally {
      setLoading(false);
    }
  };

  return (
    <div className="min-h-screen bg-gradient-to-br from-gray-900 via-black to-gray-900 flex items-center justify-center p-4">
      <div className="max-w-md w-full">
        {/* Logo/Header */}
        <div className="text-center mb-8">
          <h1 className="text-5xl font-bold text-white mb-2">Sportarr</h1>
          <p className="text-gray-400">Universal Sports PVR</p>
        </div>

        {/* Login Form */}
        <div className="bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-8 shadow-2xl">
          <div className="flex items-center justify-center mb-6">
            <div className="p-3 bg-red-900/30 rounded-full">
              <LockClosedIcon className="w-8 h-8 text-red-500" />
            </div>
          </div>

          <h2 className="text-2xl font-bold text-white text-center mb-6">Sign In</h2>

          {(error || ssoError) && (
            <div role="alert" className="mb-4 p-3 bg-red-900/30 border border-red-900/50 rounded-lg text-red-400 text-sm">
              {error || ssoError}
            </div>
          )}

          {!isLoading && signInHold !== 'none' && (
            <div>
              <div role="alert" className="mb-4 p-3 bg-red-900/30 border border-red-900/50 rounded-lg text-red-400 text-sm">
                {signInHold === 'sign-out-failed'
                  ? 'The sign-out did not reach Sportarr, so this browser can still be signed in. Try again.'
                  : 'This page could not find out how you sign in. Try again in a moment.'}
              </div>
              <button
                type="button"
                onClick={() => void tryAgain()}
                disabled={retrying}
                className={`${BUTTON_PRIMARY} w-full py-3 text-base`}
              >
                Try again
              </button>
            </div>
          )}

          {showSingleSignOn && (
            <div className={showPasswordForm ? 'mb-6 border-b border-gray-800 pb-6' : ''}>
              <button type="button" onClick={startSingleSignOn} className={`${BUTTON_PRIMARY} w-full py-3 text-base`}>
                {ssoProviderName ? `Sign in with ${ssoProviderName}` : 'Sign in'}
              </button>
            </div>
          )}

          {showPasswordForm && (
          <form onSubmit={handleSubmit} className="space-y-4">
            <div>
              <label htmlFor="username" className="block text-sm font-medium text-gray-300 mb-2">
                Username
              </label>
              <input
                id="username"
                type="text"
                value={username}
                onChange={(e) => setUsername(e.target.value)}
                required
                autoComplete="username"
                className="w-full px-4 py-3 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600 transition-colors"
                placeholder="Enter your username"
              />
            </div>

            <div>
              <label htmlFor="password" className="block text-sm font-medium text-gray-300 mb-2">
                Password
              </label>
              <input
                id="password"
                type="password"
                value={password}
                onChange={(e) => setPassword(e.target.value)}
                required
                autoComplete="current-password"
                className="w-full px-4 py-3 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600 transition-colors"
                placeholder="Enter your password"
              />
            </div>

            <div className="flex items-center">
              <input
                id="remember-me"
                type="checkbox"
                checked={rememberMe}
                onChange={(e) => setRememberMe(e.target.checked)}
                className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
              />
              <label htmlFor="remember-me" className="ml-2 text-sm text-gray-400">
                Remember me for 30 days
              </label>
            </div>

            <button
              type="submit"
              disabled={loading}
              className="w-full px-6 py-3 bg-gradient-to-r from-red-600 to-red-700 hover:from-red-700 hover:to-red-800 text-white font-semibold rounded-lg shadow-lg transform transition hover:scale-105 disabled:opacity-50 disabled:cursor-not-allowed disabled:transform-none"
            >
              {loading ? 'Signing in...' : 'Sign In'}
            </button>
          </form>
          )}

          {methodKnown && !isSingleSignOn && (
          <div className="mt-6 pt-6 border-t border-gray-800">
            <p className="text-xs text-gray-500 text-center">
              Secure login powered by Sportarr authentication
            </p>
          </div>
          )}
        </div>

        {/* Help Text */}
        <div className="mt-6 text-center">
          {showSingleSignOn && (
            <p className="text-sm text-gray-400">
              If single sign-on fails and no password works, stop Sportarr, set AuthenticationMethod to None in
              config.xml and start it again.
            </p>
          )}
          {methodKnown && isLdap && (
            <p className="text-sm text-gray-400">
              If the directory server is down and no password works, stop Sportarr, set AuthenticationMethod to None
              in config.xml and start it again.
            </p>
          )}
          {methodKnown && !isSingleSignOn && !isLdap && (
            <p className="text-sm text-gray-400">
              Default credentials can be configured in Settings → General → Security
            </p>
          )}
        </div>
      </div>
    </div>
  );
}

import { useEffect, useRef, useState } from 'react';
import { CheckCircleIcon, ExclamationTriangleIcon, XMarkIcon } from '@heroicons/react/24/outline';
import { apiGet, apiPost } from '../utils/api';
import { BUTTON_ICON_SECONDARY, BUTTON_SECONDARY, COMPACT_LIST_FRAME, NAMING_GUIDANCE } from '../utils/designTokens';
import { browserAppUrl, withoutTest, type SsoAccount, type SsoSettings } from '../utils/singleSignOn';

const CALLBACK_PATH = '/api/auth/sso/callback';
const POLL_INTERVAL_MS = 1500;
const POLL_LIMIT_MS = 10 * 60 * 1000;

// The values that a test sign-in proves. A change of one of them needs a new test.
const PROVEN_BY_TEST: (keyof SsoSettings)[] = [
  'providerType',
  'issuer',
  'authorizeUrl',
  'tokenUrl',
  'userInfoUrl',
  'idField',
  'scopes',
  'clientId',
  'clientSecret',
  'appUrl',
];

// An address on this computer itself. No other device can open it.
const THIS_COMPUTER = /^https?:\/\/(localhost|127(\.\d{1,3}){3}|\[::1\])(:\d+)?(\/|$)/i;

const INPUT =
  'w-full rounded-lg border border-gray-700 bg-gray-800 px-4 py-2 text-white focus:border-red-600 focus:outline-none focus:ring-1 focus:ring-red-500';
const LABEL = 'block text-white font-medium mb-2';
const HELP = 'text-xs text-gray-500 mt-1';

interface Props {
  value: SsoSettings;
  onChange: (next: SsoSettings) => void;
  // The Certificate Validation value on the page, saved or not. A test runs with it.
  certificateValidation: string;
  username: string;
  password: string;
  onUsernameChange: (value: string) => void;
  onPasswordChange: (value: string) => void;
}

type TestState =
  | { kind: 'idle' }
  | { kind: 'running' }
  | { kind: 'passed'; label: string }
  | { kind: 'failed'; reason: string };

export default function SingleSignOnSettings({
  value,
  onChange,
  certificateValidation,
  username,
  password,
  onUsernameChange,
  onPasswordChange,
}: Props) {
  const [test, setTest] = useState<TestState>({ kind: 'idle' });
  const [copied, setCopied] = useState(false);
  const pollTimer = useRef<number | null>(null);
  // The tab of the newest test. A newer test, or a change of a tested
  // value, closes it, so an old tab cannot end a sign-in that does not count.
  const testTab = useRef<Window | null>(null);
  // Counts the tests that this page started. An answer for an earlier test
  // can still arrive after a new one has started, and it must not count.
  const testRun = useRef(0);
  // The newest value, for the result of a test that ends later.
  const latest = useRef(value);
  latest.current = value;

  useEffect(() => () => {
    // The section goes away, for example when another method is chosen. A
    // test that still runs must not start a sign-in or change the values
    // after that. A section that comes back starts with tests of its own.
    testRun.current += 1;
    if (pollTimer.current !== null) window.clearInterval(pollTimer.current);
    testTab.current?.close();
  }, []);

  const stopPolling = () => {
    if (pollTimer.current !== null) {
      window.clearInterval(pollTimer.current);
      pollTimer.current = null;
    }
  };

  const closeTestTab = () => {
    testTab.current?.close();
    testTab.current = null;
  };

  const set = (patch: Partial<SsoSettings>) => {
    const needsNewTest = PROVEN_BY_TEST.some(key => key in patch && patch[key] !== value[key]);
    if (!needsNewTest) {
      onChange({ ...value, ...patch });
      return;
    }

    // The test proved the old values. Its result and its account do not
    // count for the new ones, and an answer that is still on its way must
    // not put them back.
    testRun.current += 1;
    stopPolling();
    closeTestTab();
    setTest({ kind: 'idle' });
    const next = withoutTest(value);
    onChange({ ...next, ...patch, testId: null, accounts: next.accounts });
  };

  const isOidc = value.providerType !== 'oauth2';
  const here = browserAppUrl();
  const appUrl = value.appUrl || here;
  const onOtherAddress = Boolean(value.appUrl) && value.appUrl !== here;
  const providerAddresses = isOidc ? [value.issuer] : [value.authorizeUrl, value.tokenUrl, value.userInfoUrl];
  const usesPlainHttp = providerAddresses.some(address => address.trim().toLowerCase().startsWith('http://'));

  const copyRedirectAddress = async () => {
    try {
      await navigator.clipboard.writeText(`${appUrl}${CALLBACK_PATH}`);
      setCopied(true);
      window.setTimeout(() => setCopied(false), 2000);
    } catch {
      // The address is on the page. The person can select it by hand.
    }
  };

  const startTest = async () => {
    stopPolling();
    closeTestTab();
    const run = ++testRun.current;
    // A browser lets a page open a tab only during the click. The tab opens
    // empty now and gets its address when the server has prepared the test.
    const tab = window.open('about:blank', '_blank');
    if (tab) tab.opener = null;
    testTab.current = tab;
    setTest({ kind: 'running' });

    const sent: SsoSettings = { ...value, appUrl };
    try {
      const response = await apiPost('/api/settings/sso/test', {
        sso: sent,
        certificateValidation,
        freshSignIn: value.accounts.length > 0,
      });
      const data = await response.json().catch(() => ({}));
      // A newer test, or a change of a tested value, took the place of this
      // test while the server prepared it. Its tab must not go to the
      // provider, because its cookie would replace the cookie of the newer
      // test.
      if (testRun.current !== run) {
        tab?.close();
        return;
      }
      if (!response.ok) {
        tab?.close();
        setTest({ kind: 'failed', reason: data.error || 'The test sign-in could not start.' });
        return;
      }

      if (tab) {
        tab.location.href = data.startUrl;
      } else {
        setTest({ kind: 'failed', reason: 'The browser did not open a new tab. Allow pop-ups for this page, then try again.' });
        return;
      }

      const startedAt = Date.now();
      pollTimer.current = window.setInterval(async () => {
        if (Date.now() - startedAt > POLL_LIMIT_MS) {
          stopPolling();
          setTest({ kind: 'failed', reason: 'The test sign-in ran out of time. Start it again.' });
          return;
        }
        try {
          const poll = await apiGet(`/api/settings/sso/test?id=${encodeURIComponent(data.testId)}`);
          if (testRun.current !== run) return;
          if (poll.status === 404) {
            // The server does not know the test any more, for example after a restart.
            stopPolling();
            setTest({ kind: 'failed', reason: 'The test sign-in is not known any more. Start it again.' });
            return;
          }
          if (!poll.ok) return;
          const result = await poll.json();
          if (testRun.current !== run || result.status === 'pending') return;
          stopPolling();
          if (result.status !== 'passed') {
            setTest({
              kind: 'failed',
              reason: result.error || 'The test sign-in ran out of time. Start it again.',
            });
            return;
          }

          // The tested account joins the accounts that the server already
          // has for the tested provider. An account of an earlier test that
          // was not saved goes, because a save takes one tested account.
          // A saved account of another provider cannot sign in after the
          // save, and the server refuses a save that names it. So it leaves
          // the list for as long as this test counts.
          const current = latest.current;
          const saved = [
            ...current.accounts.filter(account => !account.unsaved),
            ...(current.otherProviderAccounts ?? []),
          ];
          const isTested = (account: SsoAccount) =>
            account.providerKey === result.providerKey && account.subject === result.subject;
          const tested: SsoAccount = {
            providerKey: result.providerKey,
            subject: result.subject,
            label: result.label,
            unsaved: !saved.some(isTested),
          };
          onChange({
            ...current,
            appUrl: sent.appUrl,
            accounts: [
              ...saved.filter(account => account.providerKey === result.providerKey && !isTested(account)),
              tested,
            ],
            otherProviderAccounts: saved.filter(account => account.providerKey !== result.providerKey),
            testId: data.testId,
          });
          setTest({ kind: 'passed', label: result.label });
        } catch {
          // The next round asks again.
        }
      }, POLL_INTERVAL_MS);
    } catch {
      tab?.close();
      if (testRun.current === run) {
        setTest({ kind: 'failed', reason: 'The test sign-in could not start.' });
      }
    }
  };

  return (
    <div className="space-y-4 rounded-lg border border-gray-800 bg-black/30 p-4">
      <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
        <div>
          <label htmlFor="sso-provider-type" className={LABEL}>Provider type</label>
          <select
            id="sso-provider-type"
            value={isOidc ? 'oidc' : 'oauth2'}
            onChange={e => set({ providerType: e.target.value })}
            className={INPUT}
          >
            <option value="oidc">OpenID Connect</option>
            <option value="oauth2">OAuth2</option>
          </select>
        </div>
        <div>
          <label htmlFor="sso-provider-name" className={LABEL}>Provider name</label>
          <input
            id="sso-provider-name"
            type="text"
            value={value.providerName}
            maxLength={50}
            onChange={e => set({ providerName: e.target.value })}
            className={INPUT}
          />
          <p className={HELP}>The text on the sign-in button.</p>
        </div>
      </div>

      {isOidc ? (
        <div>
          <label htmlFor="sso-issuer" className={LABEL}>Issuer address</label>
          <input
            id="sso-issuer"
            type="url"
            value={value.issuer}
            onChange={e => set({ issuer: e.target.value })}
            className={INPUT}
            placeholder="https://auth.example.com/application/o/sportarr/"
          />
          <p className={HELP}>Enter it exactly as the provider shows it, with or without the slash at the end.</p>
        </div>
      ) : (
        <>
          <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
            <div>
              <label htmlFor="sso-authorize-url" className={LABEL}>Authorize address</label>
              <input
                id="sso-authorize-url"
                type="url"
                value={value.authorizeUrl}
                onChange={e => set({ authorizeUrl: e.target.value })}
                className={INPUT}
              />
            </div>
            <div>
              <label htmlFor="sso-token-url" className={LABEL}>Token address</label>
              <input
                id="sso-token-url"
                type="url"
                value={value.tokenUrl}
                onChange={e => set({ tokenUrl: e.target.value })}
                className={INPUT}
              />
            </div>
            <div>
              <label htmlFor="sso-user-info-url" className={LABEL}>User info address</label>
              <input
                id="sso-user-info-url"
                type="url"
                value={value.userInfoUrl}
                onChange={e => set({ userInfoUrl: e.target.value })}
                className={INPUT}
              />
            </div>
            <div>
              <label htmlFor="sso-id-field" className={LABEL}>ID field</label>
              <input
                id="sso-id-field"
                type="text"
                value={value.idField}
                onChange={e => set({ idField: e.target.value })}
                className={INPUT}
              />
              <p className={HELP}>
                The field of the user info answer that names the account. Use one that the person cannot change at the
                provider.
              </p>
            </div>
          </div>
          <div>
            <label htmlFor="sso-scopes" className={LABEL}>Scopes</label>
            <input
              id="sso-scopes"
              type="text"
              value={value.scopes}
              onChange={e => set({ scopes: e.target.value })}
              className={INPUT}
            />
            <p className={HELP}>Scope names with a space between them. Leave empty when the provider needs none.</p>
          </div>
        </>
      )}

      {usesPlainHttp && (
        <div className={NAMING_GUIDANCE}>
          <ExclamationTriangleIcon className="mt-0.5 h-4 w-4 flex-shrink-0" />
          <p>
            This address is plain http. The client secret and the sign-in travel with no encryption. Use it only for a
            provider on your own network.
          </p>
        </div>
      )}

      <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
        <div>
          <label htmlFor="sso-client-id" className={LABEL}>Client ID</label>
          <input
            id="sso-client-id"
            type="text"
            value={value.clientId}
            onChange={e => set({ clientId: e.target.value })}
            className={INPUT}
            autoComplete="off"
          />
        </div>
        <div>
          <label htmlFor="sso-client-secret" className={LABEL}>Client secret</label>
          <input
            id="sso-client-secret"
            type="password"
            value={value.clientSecret}
            onChange={e => set({ clientSecret: e.target.value })}
            className={INPUT}
            autoComplete="new-password"
          />
        </div>
      </div>

      <div>
        <p className={LABEL}>Redirect address</p>
        <div className="flex flex-wrap items-center gap-2">
          <code className="min-w-0 flex-1 break-all rounded-lg border border-gray-700 bg-gray-800 px-4 py-2 font-mono text-sm text-white">
            {`${appUrl}${CALLBACK_PATH}`}
          </code>
          <button type="button" onClick={copyRedirectAddress} className={BUTTON_SECONDARY}>
            {copied ? 'Copied' : 'Copy'}
          </button>
        </div>
        <p className={HELP}>Register this address with the provider.</p>
        {THIS_COMPUTER.test(appUrl) && (
          <p className="mt-2 text-xs text-amber-400">
            This address works only on this computer. To sign in from other devices, open Sportarr on the address that
            they use, then test again.
          </p>
        )}
        {onOtherAddress && (
          <div className="mt-2 flex flex-wrap items-center justify-between gap-2">
            <p className="text-xs text-amber-400">
              This page is open on another address ({here}). Single sign-on uses the address above.
            </p>
            <button type="button" onClick={() => set({ appUrl: here, testId: null })} className={BUTTON_SECONDARY}>
              Use this browser's address
            </button>
          </div>
        )}
      </div>

      <div>
        <div className="flex flex-wrap items-center gap-3">
          {/* The button stays in use while a test waits. The provider can
              show an error of its own and never send the browser back. */}
          <button type="button" onClick={startTest} className={BUTTON_SECONDARY}>
            Sign in to test
          </button>
          {/* The line goes away with the save, which takes the test id out of the values. */}
          {test.kind === 'passed' && value.testId && (
            <p className="flex items-center gap-1.5 text-sm text-green-400">
              <CheckCircleIcon className="h-5 w-5 flex-shrink-0" />
              Signed in as {test.label}. Save to keep this.
            </p>
          )}
        </div>
        {test.kind === 'running' && (
          <p className="mt-2 text-sm text-gray-400">
            Waiting for the sign-in in the new tab. If you closed that tab, start the test again.
          </p>
        )}
        {test.kind === 'failed' && <p className="mt-2 text-sm text-red-400">{test.reason}</p>}
        <p className={HELP}>
          The provider opens in a new tab. A change of these values is saved only after a test sign-in with the same
          values has passed.
        </p>
      </div>

      <div>
        <p className={LABEL}>Accounts that may sign in</p>
        {value.accounts.length === 0 ? (
          <p className="text-sm text-gray-400">None yet. A test sign-in adds the account that signed in.</p>
        ) : (
          <ul className={COMPACT_LIST_FRAME}>
            {value.accounts.map(account => (
              <li key={`${account.providerKey}\n${account.subject}`} className="flex items-center justify-between gap-3 px-3 py-2">
                <div className="min-w-0">
                  <p className="truncate text-sm text-white">{account.label || account.subject}</p>
                  <p className="truncate text-xs text-gray-500">{account.subject}</p>
                </div>
                <button
                  type="button"
                  aria-label={`Remove ${account.label || account.subject}`}
                  onClick={() =>
                    set({
                      accounts: value.accounts.filter(
                        other => !(other.providerKey === account.providerKey && other.subject === account.subject),
                      ),
                    })
                  }
                  className={BUTTON_ICON_SECONDARY}
                >
                  <XMarkIcon className="h-4 w-4" />
                </button>
              </li>
            ))}
          </ul>
        )}
        <p className={HELP}>Only these accounts get in. To add one more, sign in to test with that account.</p>
      </div>

      <div>
        <label className="flex cursor-pointer items-center gap-2 text-sm text-white">
          <input
            type="checkbox"
            checked={value.allowPassword}
            onChange={e => set({ allowPassword: e.target.checked })}
            className="h-4 w-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
          />
          Also allow the username and password
        </label>
        <p className={HELP}>
          A second way in for when the provider is down. With this off, the only way back in is a change of config.xml.
        </p>
        {value.allowPassword && (
          <div className="mt-3 grid grid-cols-1 gap-4 sm:grid-cols-2">
            <div>
              <label htmlFor="sso-username" className={LABEL}>Username</label>
              <input
                id="sso-username"
                type="text"
                value={username}
                onChange={e => onUsernameChange(e.target.value)}
                className={INPUT}
                autoComplete="username"
              />
            </div>
            <div>
              <label htmlFor="sso-password" className={LABEL}>Password</label>
              <input
                id="sso-password"
                type="password"
                value={password}
                onChange={e => onPasswordChange(e.target.value)}
                className={INPUT}
                autoComplete="new-password"
                placeholder={value.passwordSet ? 'Leave blank to keep the current password' : 'At least 6 characters'}
              />
            </div>
            {!value.passwordSet && (
              <p className="text-xs text-gray-500 sm:col-span-2">
                Enter a username and a password. A password that was set before does not carry over.
              </p>
            )}
          </div>
        )}
      </div>
    </div>
  );
}

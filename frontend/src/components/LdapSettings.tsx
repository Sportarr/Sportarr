import { useEffect, useRef, useState } from 'react';
import { CheckCircleIcon, ExclamationTriangleIcon, XMarkIcon } from '@heroicons/react/24/outline';
import { apiPost } from '../utils/api';
import { BUTTON_ICON_SECONDARY, BUTTON_SECONDARY, COMPACT_LIST_FRAME, NAMING_GUIDANCE } from '../utils/designTokens';
import type { SsoAccount } from '../utils/singleSignOn';
import { withoutLdapTest, type LdapSettings as LdapSettingsBlock } from '../utils/ldap';

// The values that a test sign-in proves. A change of one of them needs a new test.
const PROVEN_BY_TEST: (keyof LdapSettingsBlock)[] = [
  'host',
  'port',
  'encryption',
  'bindDn',
  'bindPassword',
  'baseDn',
  'userFilter',
  'idAttribute',
];

const INPUT =
  'w-full rounded-lg border border-gray-700 bg-gray-800 px-4 py-2 text-white focus:border-red-600 focus:outline-none focus:ring-1 focus:ring-red-500';
const LABEL = 'block text-white font-medium mb-2';
const HELP = 'text-xs text-gray-500 mt-1';

interface Props {
  value: LdapSettingsBlock;
  onChange: (next: LdapSettingsBlock) => void;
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

export default function LdapSettings({
  value,
  onChange,
  certificateValidation,
  username,
  password,
  onUsernameChange,
  onPasswordChange,
}: Props) {
  const [test, setTest] = useState<TestState>({ kind: 'idle' });
  // The username and the password of the test sign-in. They stay on the page
  // only, never in the value. The password goes after the answer.
  const [testUsername, setTestUsername] = useState('');
  const [testPassword, setTestPassword] = useState('');
  // Counts the tests that this page started. An answer for an earlier test
  // can still arrive after a change of a proven value, and it must not count.
  const testRun = useRef(0);
  // The newest value, for the result of a test that ends later.
  const latest = useRef(value);
  latest.current = value;

  useEffect(() => () => {
    // The section goes away, for example when another method is chosen. An
    // answer that is still on its way must not change the values after that.
    testRun.current += 1;
  }, []);

  const set = (patch: Partial<LdapSettingsBlock>) => {
    const needsNewTest = PROVEN_BY_TEST.some(key => key in patch && patch[key] !== value[key]);
    if (!needsNewTest) {
      onChange({ ...value, ...patch });
      return;
    }

    // The test proved the old values. Its result and its account do not
    // count for the new ones, and an answer that is still on its way must
    // not put them back. The password of the test goes with the reset, so
    // a later answer of the earlier test cannot leave it in the field.
    testRun.current += 1;
    setTest({ kind: 'idle' });
    setTestPassword('');
    onChange({ ...withoutLdapTest(value), ...patch });
  };

  const startTest = async () => {
    const run = ++testRun.current;
    setTest({ kind: 'running' });
    try {
      const response = await apiPost('/api/settings/ldap/test', {
        ldap: value,
        certificateValidation,
        username: testUsername,
        password: testPassword,
      });
      const data = await response.json().catch(() => ({}));
      // A change of a proven value took the place of this test while the
      // server answered. Its result must not count.
      if (testRun.current !== run) return;
      // The password of the test is not kept. It goes after the answer.
      setTestPassword('');
      if (!response.ok) {
        setTest({ kind: 'failed', reason: data.error || 'The test sign-in failed.' });
        return;
      }

      // The list holds the accounts of one directory. The tested account
      // joins the accounts of the directory of the test. An account of
      // another directory cannot sign in after a save, and the server
      // refuses a save that names it, so it leaves the list at this moment.
      const current = latest.current;
      // A save takes one tested account, so the unsaved accounts of earlier
      // tests do not join the new list.
      const saved = current.accounts.filter(account => !account.unsaved);
      const isTested = (account: SsoAccount) =>
        account.providerKey === data.providerKey && account.subject === data.subject;
      const tested: SsoAccount = {
        providerKey: data.providerKey,
        subject: data.subject,
        label: data.label,
        unsaved: !saved.some(isTested),
      };
      onChange({
        ...current,
        accounts: [
          ...saved.filter(account => account.providerKey === data.providerKey && !isTested(account)),
          tested,
        ],
        testId: data.testId,
      });
      setTest({ kind: 'passed', label: data.label });
    } catch {
      if (testRun.current === run) {
        setTestPassword('');
        setTest({ kind: 'failed', reason: 'The test sign-in could not run. Try again.' });
      }
    }
  };

  return (
    <div className="space-y-4 rounded-lg border border-gray-800 bg-black/30 p-4">
      <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
        <div>
          <label htmlFor="ldap-host" className={LABEL}>Server address</label>
          <input
            id="ldap-host"
            type="text"
            value={value.host}
            onChange={e => set({ host: e.target.value })}
            className={INPUT}
            placeholder="dir.example.com"
            autoComplete="off"
          />
          <p className={HELP}>The name or the address of the directory server. No scheme in front of it.</p>
        </div>
        <div>
          <label htmlFor="ldap-port" className={LABEL}>Port</label>
          <input
            id="ldap-port"
            type="number"
            value={value.port}
            onChange={e => set({ port: Number(e.target.value) })}
            className={INPUT}
          />
          <p className={HELP}>636 for LDAPS. 389 for StartTLS or no encryption.</p>
        </div>
      </div>

      <div>
        <label htmlFor="ldap-encryption" className={LABEL}>Encryption</label>
        <select
          id="ldap-encryption"
          value={value.encryption}
          onChange={e => set({ encryption: e.target.value })}
          className={INPUT}
        >
          <option value="ldaps">LDAPS</option>
          <option value="starttls">StartTLS</option>
          <option value="none">None</option>
        </select>
        <p className={HELP}>LDAPS wraps the whole connection in TLS. StartTLS starts TLS after a plain connection.</p>
      </div>

      {value.encryption === 'none' && (
        <div className={NAMING_GUIDANCE}>
          <ExclamationTriangleIcon className="mt-0.5 h-4 w-4 flex-shrink-0" />
          <p>
            This connection has no encryption. The passwords travel as plain text. Use it only for a server on your own
            network.
          </p>
        </div>
      )}

      <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
        <div>
          <label htmlFor="ldap-bind-dn" className={LABEL}>Bind DN</label>
          <input
            id="ldap-bind-dn"
            type="text"
            value={value.bindDn}
            onChange={e => set({ bindDn: e.target.value })}
            className={INPUT}
            placeholder="CN=reader,dc=example,dc=com"
            autoComplete="off"
          />
          <p className={HELP}>An account that may search the directory. Leave it and the bind password empty for an anonymous search.</p>
        </div>
        <div>
          <label htmlFor="ldap-bind-password" className={LABEL}>Bind password</label>
          <input
            id="ldap-bind-password"
            type="password"
            value={value.bindPassword}
            onChange={e => set({ bindPassword: e.target.value })}
            className={INPUT}
            autoComplete="new-password"
          />
          <p className={HELP}>The password of the bind account.</p>
        </div>
      </div>

      <div>
        <label htmlFor="ldap-base-dn" className={LABEL}>Base DN</label>
        <input
          id="ldap-base-dn"
          type="text"
          value={value.baseDn}
          onChange={e => set({ baseDn: e.target.value })}
          className={INPUT}
          placeholder="dc=example,dc=com"
          autoComplete="off"
        />
        <p className={HELP}>The part of the directory tree the search starts at.</p>
      </div>

      <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
        <div>
          <label htmlFor="ldap-user-filter" className={LABEL}>User filter</label>
          <input
            id="ldap-user-filter"
            type="text"
            value={value.userFilter}
            onChange={e => set({ userFilter: e.target.value })}
            className={INPUT}
          />
          <p className={HELP}>
            The filter that finds the account. {'{username}'} takes the typed name.
          </p>
        </div>
        <div>
          <label htmlFor="ldap-id-attribute" className={LABEL}>ID attribute</label>
          <input
            id="ldap-id-attribute"
            type="text"
            value={value.idAttribute}
            onChange={e => set({ idAttribute: e.target.value })}
            className={INPUT}
          />
          <p className={HELP}>The attribute that names the account for good. entryUUID works on most servers.</p>
        </div>
      </div>

      <div>
        <p className={LABEL}>Test sign-in</p>
        <p className={`${HELP} mb-2`}>
          Enter the username and the password of a directory account. A passed test puts that account on the list. The
          test does not store the password.
        </p>
        <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
          <div>
            <label htmlFor="ldap-test-username" className={LABEL}>Username</label>
            <input
              id="ldap-test-username"
              type="text"
              value={testUsername}
              onChange={e => setTestUsername(e.target.value)}
              className={INPUT}
              autoComplete="off"
            />
          </div>
          <div>
            <label htmlFor="ldap-test-password" className={LABEL}>Password</label>
            <input
              id="ldap-test-password"
              type="password"
              value={testPassword}
              onChange={e => setTestPassword(e.target.value)}
              className={INPUT}
              autoComplete="off"
            />
          </div>
        </div>
        <div className="mt-3 flex flex-wrap items-center gap-3">
          {/* One press starts one test. A change of a proven value frees the
              button again, and a late answer of the earlier test does not
              count. */}
          <button type="button" onClick={startTest} disabled={test.kind === 'running'} className={BUTTON_SECONDARY}>
            Test sign-in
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
          <p className="mt-2 text-sm text-gray-400">Waiting for the directory server to answer.</p>
        )}
        {test.kind === 'failed' && <p className="mt-2 text-sm text-red-400">{test.reason}</p>}
        <p className={HELP}>
          A change of these values is saved only after a test sign-in with the same values has passed.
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
        <p className={HELP}>Only these accounts get in. To add one more, test with that account.</p>
      </div>

      <div>
        <label className="flex cursor-pointer items-center gap-2 text-sm text-white">
          <input
            type="checkbox"
            checked={value.allowPassword}
            onChange={e => set({ allowPassword: e.target.checked })}
            className="h-4 w-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
          />
          Also allow the local username and password
        </label>
        <p className={HELP}>
          A second way in for when the directory server is down. With this off, the only way back in is a change of
          config.xml.
        </p>
        {value.allowPassword && (
          <div className="mt-3 grid grid-cols-1 gap-4 sm:grid-cols-2">
            <div>
              <label htmlFor="ldap-local-username" className={LABEL}>Local username</label>
              <input
                id="ldap-local-username"
                type="text"
                value={username}
                onChange={e => onUsernameChange(e.target.value)}
                className={INPUT}
                autoComplete="username"
              />
            </div>
            <div>
              <label htmlFor="ldap-local-password" className={LABEL}>Local password</label>
              <input
                id="ldap-local-password"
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
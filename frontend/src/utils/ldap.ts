// The types and helpers of the LDAP settings.

import type { SsoAccount } from './singleSignOn';

// The LDAP block of the security settings. The server masks the bind
// password, and it keeps the stored password when the mask comes back.
export interface LdapSettings {
  host: string;
  port: number;
  // One of 'ldaps', 'starttls' and 'none'.
  encryption: string;
  // The account that may search. Both bind fields empty means anonymous.
  bindDn: string;
  bindPassword: string;
  baseDn: string;
  // The filter that finds the account. It holds {username} at least one time.
  userFilter: string;
  // The attribute whose value names the account for good.
  idAttribute: string;
  allowPassword: boolean;
  accounts: SsoAccount[];
  // The passed test sign-in that proves the values on a save.
  testId?: string | null;
  // From the server. True when the local username and password are the
  // second way in now, so a save can keep the stored password.
  passwordSet?: boolean;
}

export const EMPTY_LDAP_SETTINGS: LdapSettings = {
  host: '',
  port: 636,
  encryption: 'ldaps',
  bindDn: '',
  bindPassword: '',
  baseDn: '',
  userFilter: '(uid={username})',
  idAttribute: 'entryUUID',
  allowPassword: false,
  accounts: [],
  testId: null,
  passwordSet: false,
};

// The values without the test sign-in that proved them. The accounts of
// that test go, because a change of a proven value needs a new test and
// a save takes one tested account.
export function withoutLdapTest(value: LdapSettings): LdapSettings {
  return {
    ...value,
    testId: null,
    accounts: value.accounts.filter(account => !account.unsaved),
  };
}
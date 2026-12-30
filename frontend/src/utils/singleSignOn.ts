// The types and helpers of the single sign-on settings.

export interface SsoAccount {
  providerKey: string;
  subject: string;
  label: string;
  // Set on the page for the account of a test sign-in that is not saved yet.
  unsaved?: boolean;
}

// The single sign-on block of the security settings. The server masks the
// client secret, and it keeps the stored secret when the mask comes back.
export interface SsoSettings {
  providerType: string;
  providerName: string;
  issuer: string;
  authorizeUrl: string;
  tokenUrl: string;
  userInfoUrl: string;
  idField: string;
  scopes: string;
  clientId: string;
  clientSecret: string;
  appUrl: string;
  allowPassword: boolean;
  accounts: SsoAccount[];
  // Set on the page only. The saved accounts of another provider than the
  // one of the passed test. They cannot sign in after the save, so they are
  // off the list while that test counts. They come back when a tested
  // value changes.
  otherProviderAccounts?: SsoAccount[];
  // The passed test sign-in that proves the values on a save.
  testId?: string | null;
  // From the server. True when the username and password are the second
  // way in now, so a save can keep the stored password.
  passwordSet?: boolean;
}

export const EMPTY_SSO_SETTINGS: SsoSettings = {
  providerType: 'oidc',
  providerName: '',
  issuer: '',
  authorizeUrl: '',
  tokenUrl: '',
  userInfoUrl: '',
  idField: 'id',
  scopes: '',
  clientId: '',
  clientSecret: '',
  appUrl: '',
  allowPassword: false,
  accounts: [],
  testId: null,
  passwordSet: false,
};

// The values without the test sign-in that proved them. The account of
// that test goes. The page does not know the provider of the values any
// more, so every saved account shows again.
export function withoutTest(value: SsoSettings): SsoSettings {
  const { otherProviderAccounts = [], ...rest } = value;
  return {
    ...rest,
    testId: null,
    accounts: [...rest.accounts.filter(account => !account.unsaved), ...otherProviderAccounts],
  };
}

// The security settings as a save sends them. While single sign-on or LDAP is
// the method and the box that allows the username and password is off, the
// page does not show those fields. A value that the person typed before the
// fields went away must not be saved out of sight. So the save sends the
// stored username and no password.
export function withoutHiddenCredentials<
  T extends {
    authenticationMethod: string;
    username: string;
    password: string;
    sso?: { allowPassword?: boolean };
    ldap?: { allowPassword?: boolean };
  },
>(security: T, storedUsername: string): T {
  if (security.authenticationMethod !== 'sso' && security.authenticationMethod !== 'ldap') return security;
  const block = security.authenticationMethod === 'sso' ? security.sso : security.ldap;
  if (block?.allowPassword) return security;
  return { ...security, username: storedUsername, password: '' };
}

// The address of this page's Sportarr, as the browser sees it.
export function browserAppUrl(): string {
  return `${window.location.origin}${window.Sportarr?.urlBase || ''}`.replace(/\/+$/, '');
}

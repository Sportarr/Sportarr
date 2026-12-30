import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import LoginPage from '../LoginPage';

const auth = {
  login: vi.fn(),
  loginWithMessage: vi.fn(),
  logout: vi.fn(),
  retrySignInMethod: vi.fn(),
  isLoading: false,
  signInHold: 'none' as 'none' | 'method-unknown' | 'sign-out-failed',
  isSingleSignOn: false,
  isLdap: true,
  ssoProviderName: '',
  ssoPasswordAllowed: false,
};

vi.mock('../../contexts/AuthContext', () => ({
  useAuth: () => auth,
}));

function renderAt(path: string) {
  render(
    <MemoryRouter initialEntries={[path]}>
      <LoginPage />
    </MemoryRouter>,
  );
}

describe('the login page with LDAP', () => {
  beforeEach(() => {
    auth.login.mockClear();
    auth.loginWithMessage.mockReset();
    auth.logout.mockClear();
    auth.retrySignInMethod.mockClear();
    auth.isLoading = false;
    auth.signInHold = 'none';
    auth.isSingleSignOn = false;
    auth.isLdap = true;
    auth.ssoProviderName = '';
    auth.ssoPasswordAllowed = false;
    window.Sportarr = { ...(window.Sportarr ?? {}), urlBase: '' } as typeof window.Sportarr;
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('shows the password form and the help text', () => {
    renderAt('/login');

    expect(screen.getByLabelText('Username')).toBeInTheDocument();
    expect(screen.getByLabelText('Password')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Sign In' })).toBeInTheDocument();
    expect(screen.getByText(/If the directory server is down and no password works/)).toBeInTheDocument();
    expect(screen.getByText(/set AuthenticationMethod to None in\s+config.xml/)).toBeInTheDocument();
    // The default credentials note belongs to the password methods of Forms.
    expect(screen.queryByText(/Default credentials/)).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Sign in with/ })).not.toBeInTheDocument();
  });

  it('shows the sentence of the server when the sign-in fails with one', async () => {
    const user = userEvent.setup();
    auth.loginWithMessage.mockResolvedValue({
      success: false,
      message: 'The directory server did not answer. Try again in a moment.',
    });
    renderAt('/login');

    await user.type(screen.getByLabelText('Username'), 'jane');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Sign In' }));

    expect(await screen.findByRole('alert')).toHaveTextContent(
      'The directory server did not answer. Try again in a moment.',
    );
    expect(auth.loginWithMessage).toHaveBeenCalledWith('jane', 'secret', false);
  });

  it('shows the wrong password text when the answer has no message', async () => {
    const user = userEvent.setup();
    auth.loginWithMessage.mockResolvedValue({ success: false });
    renderAt('/login');

    await user.type(screen.getByLabelText('Username'), 'jane');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Sign In' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('Invalid username or password');
  });
});
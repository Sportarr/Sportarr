import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import LoginPage from '../LoginPage';

const auth = {
  login: vi.fn(),
  logout: vi.fn(),
  retrySignInMethod: vi.fn(),
  isLoading: false,
  signInHold: 'none' as 'none' | 'method-unknown' | 'sign-out-failed',
  isSingleSignOn: true,
  ssoProviderName: 'Authentik',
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

describe('the login page with single sign-on', () => {
  const assign = vi.fn();

  beforeEach(() => {
    auth.retrySignInMethod.mockClear();
    auth.logout.mockClear();
    auth.isLoading = false;
    auth.signInHold = 'none';
    auth.isSingleSignOn = true;
    auth.ssoProviderName = 'Authentik';
    auth.ssoPasswordAllowed = false;
    assign.mockClear();
    vi.stubGlobal('location', { ...window.location, assign });
    window.Sportarr = { ...(window.Sportarr ?? {}), urlBase: '' } as typeof window.Sportarr;
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('shows one button with the name of the provider and no password form', () => {
    renderAt('/login');

    expect(screen.getByRole('button', { name: 'Sign in with Authentik' })).toBeInTheDocument();
    expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();
    expect(screen.queryByLabelText('Password')).not.toBeInTheDocument();
    expect(screen.getByText(/set AuthenticationMethod to None in\s+config.xml/)).toBeInTheDocument();
    expect(screen.queryByText(/Default credentials/)).not.toBeInTheDocument();
  });

  it('sends the browser to the start route with the page to return to', async () => {
    const user = userEvent.setup();
    renderAt('/login?returnUrl=%2Fleagues%2F12');

    await user.click(screen.getByRole('button', { name: 'Sign in with Authentik' }));

    expect(assign).toHaveBeenCalledWith('/api/auth/sso/start?returnUrl=%2Fleagues%2F12');
  });

  it('puts the URL base in front of the start route and takes it off the return path', async () => {
    const user = userEvent.setup();
    window.Sportarr = { ...(window.Sportarr ?? {}), urlBase: '/sportarr' } as typeof window.Sportarr;
    renderAt('/login?returnUrl=%2Fsportarr%2Fcalendar');

    await user.click(screen.getByRole('button', { name: 'Sign in with Authentik' }));

    expect(assign).toHaveBeenCalledWith('/sportarr/api/auth/sso/start?returnUrl=%2Fcalendar');
  });

  it('shows the password form under the button when the password is allowed', () => {
    auth.ssoPasswordAllowed = true;
    renderAt('/login');

    expect(screen.getByRole('button', { name: 'Sign in with Authentik' })).toBeInTheDocument();
    expect(screen.getByLabelText('Username')).toBeInTheDocument();
    expect(screen.getByLabelText('Password')).toBeInTheDocument();
  });

  it.each([
    ['canceled', 'Sign-in was canceled.'],
    ['not_allowed', 'This account may not use this Sportarr.'],
    ['expired', 'The sign-in ran out of time, or it was started in another browser. Try again.'],
    ['provider_unreachable', 'The sign-in provider did not answer. Try again in a moment.'],
    ['provider_refused', 'The sign-in provider refused the sign-in.'],
    ['provider_answer', 'The answer of the sign-in provider did not pass the checks.'],
    ['not_configured', 'Single sign-on is not set up completely.'],
    ['busy', 'Too many sign-ins are in progress. Try again in a few minutes.'],
    ['something_new', 'Sign-in failed.'],
    ['<script>alert(1)</script>', 'Sign-in failed.'],
    // Names that every object has. They are not codes of the list.
    ['__proto__', 'Sign-in failed.'],
    ['constructor', 'Sign-in failed.'],
    ['toString', 'Sign-in failed.'],
  ])('shows a fixed text for the error code %s', (code, text) => {
    renderAt(`/login?error=${encodeURIComponent(code)}`);

    expect(screen.getByRole('alert')).toHaveTextContent(text);
  });

  it.each([true, false])('shows neither the button nor the form until the server has said the method (single sign-on %s)', sso => {
    // The values of an earlier answer can still be there, for example after a sign-out.
    auth.isLoading = true;
    auth.isSingleSignOn = sso;
    renderAt('/login');

    expect(screen.queryByRole('button', { name: /Sign in/i })).not.toBeInTheDocument();
    expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();
    expect(screen.queryByText(/Default credentials/)).not.toBeInTheDocument();
    expect(screen.queryByText(/set AuthenticationMethod to None/)).not.toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Sign In' })).toBeInTheDocument();
  });

  it.each([true, false])('says so and offers a new try when the method is not known (single sign-on %s)', async sso => {
    const user = userEvent.setup();
    auth.signInHold = 'method-unknown';
    auth.isSingleSignOn = sso;
    renderAt('/login');

    expect(screen.getByRole('alert')).toHaveTextContent('This page could not find out how you sign in. Try again in a moment.');
    expect(screen.queryByRole('button', { name: /Sign in/i })).not.toBeInTheDocument();
    expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();
    expect(screen.queryByText(/Default credentials/)).not.toBeInTheDocument();
    expect(screen.queryByText(/set AuthenticationMethod to None/)).not.toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Try again' }));

    expect(auth.retrySignInMethod).toHaveBeenCalledTimes(1);
    expect(auth.logout).not.toHaveBeenCalled();
  });

  it.each([true, false])('says so and offers the sign-out again when it did not reach the server (single sign-on %s)', async sso => {
    const user = userEvent.setup();
    auth.signInHold = 'sign-out-failed';
    auth.isSingleSignOn = sso;
    renderAt('/login');

    expect(screen.getByRole('alert')).toHaveTextContent(
      'The sign-out did not reach Sportarr, so this browser can still be signed in. Try again.',
    );
    // A sign-in control here would hide that the old session can still be there.
    expect(screen.queryByRole('button', { name: /Sign in/i })).not.toBeInTheDocument();
    expect(screen.queryByLabelText('Username')).not.toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Try again' }));

    expect(auth.logout).toHaveBeenCalledTimes(1);
    expect(auth.retrySignInMethod).not.toHaveBeenCalled();
  });

  it('takes one press of Try again at a time', async () => {
    const user = userEvent.setup();
    auth.signInHold = 'sign-out-failed';
    // The sign-out is on its way for as long as the test holds it.
    let end: () => void = () => {};
    auth.logout.mockImplementation(() => new Promise<void>(resolve => { end = resolve; }));
    renderAt('/login');

    await user.click(screen.getByRole('button', { name: 'Try again' }));

    expect(screen.getByRole('button', { name: 'Try again' })).toBeDisabled();
    await user.click(screen.getByRole('button', { name: 'Try again' }));
    expect(auth.logout).toHaveBeenCalledTimes(1);

    end();
    await waitFor(() => expect(screen.getByRole('button', { name: 'Try again' })).toBeEnabled());
    auth.logout.mockReset();
  });

  it.each(['method-unknown', 'sign-out-failed'] as const)('shows no notice for %s while an answer is on its way', hold => {
    auth.signInHold = hold;
    auth.isLoading = true;
    renderAt('/login');

    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Try again' })).not.toBeInTheDocument();
  });

  it('shows a plain button when the provider has no name', () => {
    auth.ssoProviderName = '';
    renderAt('/login');

    expect(screen.getByRole('button', { name: 'Sign in' })).toBeInTheDocument();
  });

  it('is the password page as before for another method', () => {
    auth.isSingleSignOn = false;
    renderAt('/login?error=not_allowed');

    expect(screen.queryByRole('button', { name: /Sign in with/ })).not.toBeInTheDocument();
    expect(screen.getByLabelText('Username')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Sign In' })).toBeInTheDocument();
    expect(screen.getByText(/Default credentials can be configured/)).toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });
});

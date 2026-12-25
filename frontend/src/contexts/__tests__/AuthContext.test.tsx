import { render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider, useAuth } from '../AuthContext';

vi.mock('../../api/client', () => ({ primeApiKey: vi.fn(), clearPrimedApiKey: vi.fn() }));

function Probe() {
  const { isLoading, isAuthDisabled, isExternalAuth } = useAuth();
  if (isLoading) return <p>loading</p>;
  return <p>{`disabled=${isAuthDisabled} external=${isExternalAuth}`}</p>;
}

function renderWithCheck(answer: Record<string, unknown>) {
  vi.stubGlobal('fetch', vi.fn(async () => ({ ok: true, json: async () => answer })));
  vi.spyOn(console, 'log').mockImplementation(() => {});
  render(
    <MemoryRouter initialEntries={['/leagues']}>
      <AuthProvider>
        <Probe />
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
});

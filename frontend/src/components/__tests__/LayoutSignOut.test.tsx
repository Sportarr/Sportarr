import { fireEvent, screen, within } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { renderWithProviders } from '../../test/test-utils';
import { apiGet } from '../../utils/api';
import Layout from '../Layout';

const auth = vi.hoisted(() => ({ isAuthDisabled: false, isExternalAuth: false, logout: vi.fn() }));

vi.mock('../../api/hooks', () => ({
  useSystemStatus: () => ({ data: undefined }),
  useSystemHealth: () => ({ data: [] }),
  useActivityCounts: () => ({ data: undefined }),
}));
vi.mock('../../hooks/useNavTarget', () => ({
  useNavTarget: () => '/leagues',
  setNavTarget: vi.fn(),
  setNavTargetFromClick: vi.fn(),
}));
vi.mock('../../hooks/useTheme', () => ({ useResolvedTheme: () => 'dark' }));
vi.mock('../../hooks/useCompactView', () => ({ useIsDesktopLayout: () => false }));
vi.mock('../../contexts/AuthContext', () => ({ useAuth: () => auth }));
vi.mock('../../utils/api', () => ({ apiGet: vi.fn(), apiPost: vi.fn() }));
vi.mock('../NavIcon', () => ({ default: () => null }));
vi.mock('../MobileTabBar', () => ({ default: () => null }));
vi.mock('../FooterStatusBar', () => ({ default: () => null }));
vi.mock('../OnboardingWizard', () => ({ default: () => null }));

// The settings menu holds buttons. The sidebar holds links to the same
// pages, so a button with this name is always the first row of the menu.
const menuRow = () => screen.queryByRole('button', { name: 'Media Management' });

const openMenu = () => {
  fireEvent.click(screen.getByTitle('Settings'));
  return within(menuRow()!.parentElement!);
};

const sidebar = () => within(document.querySelector('aside')!);

describe('sign out', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    localStorage.clear();
    auth.isAuthDisabled = false;
    auth.isExternalAuth = false;
    vi.mocked(apiGet).mockResolvedValue({ ok: false } as never);
  });

  it('is the last row of the settings menu when sign-in is on', () => {
    renderWithProviders(<Layout />);

    const rows = openMenu().getAllByRole('button');

    expect(rows[rows.length - 1]).toHaveAccessibleName('Sign Out');
    expect(sidebar().getByRole('button', { name: 'Sign Out' })).toBeInTheDocument();
  });

  it('signs out from the settings menu and closes it', () => {
    renderWithProviders(<Layout />);

    fireEvent.click(openMenu().getByRole('button', { name: 'Sign Out' }));

    expect(auth.logout).toHaveBeenCalledTimes(1);
    expect(menuRow()).not.toBeInTheDocument();
  });

  it('is in neither place when sign-in is off', () => {
    auth.isAuthDisabled = true;
    renderWithProviders(<Layout />);

    const menu = openMenu();

    expect(menu.getByRole('button', { name: 'Tags' })).toBeInTheDocument();
    expect(menu.queryByRole('button', { name: 'Sign Out' })).not.toBeInTheDocument();
    expect(sidebar().queryByRole('button', { name: 'Sign Out' })).not.toBeInTheDocument();
  });

  it('is in neither place when a reverse proxy handles sign-in', () => {
    auth.isExternalAuth = true;
    renderWithProviders(<Layout />);

    const menu = openMenu();

    expect(menu.getByRole('button', { name: 'Tags' })).toBeInTheDocument();
    expect(menu.queryByRole('button', { name: 'Sign Out' })).not.toBeInTheDocument();
    expect(sidebar().queryByRole('button', { name: 'Sign Out' })).not.toBeInTheDocument();
  });
});

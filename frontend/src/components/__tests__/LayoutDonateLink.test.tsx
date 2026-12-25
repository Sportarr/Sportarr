import { within } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { renderWithProviders } from '../../test/test-utils';
import { apiGet } from '../../utils/api';
import Layout from '../Layout';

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
vi.mock('../../hooks/useCompactView', () => ({ useIsDesktopLayout: () => true }));
vi.mock('../../contexts/AuthContext', () => ({
  useAuth: () => ({ isAuthDisabled: true, isExternalAuth: false, logout: vi.fn() }),
}));
vi.mock('../../utils/api', () => ({ apiGet: vi.fn(), apiPost: vi.fn() }));
vi.mock('../NavIcon', () => ({ default: () => null }));
vi.mock('../MobileTabBar', () => ({ default: () => null }));
vi.mock('../FooterStatusBar', () => ({ default: () => null }));
vi.mock('../OnboardingWizard', () => ({ default: () => null }));

const sidebar = () => within(document.querySelector('aside')!);

describe('donate link', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    localStorage.clear();
    vi.mocked(apiGet).mockResolvedValue({ ok: false } as never);
  });

  it('opens the donate page of sportarr.net in a new tab', () => {
    renderWithProviders(<Layout />);

    const link = sidebar().getByRole('link', { name: 'Donate to Sportarr' });

    expect(link).toHaveAttribute('href', 'https://sportarr.net/donate');
    expect(link).toHaveAttribute('target', '_blank');
    expect(link).toHaveAttribute('rel', 'noopener noreferrer');
  });

  it('sits beside the Discord link at the foot of the sidebar', () => {
    renderWithProviders(<Layout />);

    const donate = sidebar().getByRole('link', { name: 'Donate to Sportarr' });
    const discord = sidebar().getByTitle('Join our Discord server for support');

    expect(donate.parentElement).toBe(discord.parentElement);
    expect(donate.nextElementSibling).toBe(discord);
  });
});

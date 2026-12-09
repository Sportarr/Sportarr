import { beforeEach, describe, expect, it, vi } from 'vitest';
import { screen } from '@testing-library/react';
import { renderWithProviders, userEvent } from '../../test/test-utils';
import AddLeagueModal from '../AddLeagueModal';
import MobileTabBar from '../MobileTabBar';

const transport = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn(), delete: vi.fn() }));
vi.mock('../../utils/api', () => ({
  apiGet: transport.get,
  apiPost: transport.post,
  apiDelete: transport.delete,
}));
vi.mock('../../api/hooks', () => ({
  useActivityCounts: () => ({ data: undefined }),
}));
vi.mock('../../hooks/useNavTarget', () => ({
  useNavTarget: () => '/leagues',
  setNavTarget: vi.fn(),
  setNavTargetFromClick: vi.fn(),
}));
vi.mock('../NavIcon', () => ({ default: () => null }));

const LEAGUE = { idLeague: '123', strLeague: 'Test League', strSport: 'Soccer' };
const TEAMS = [{ idTeam: 't1', strTeam: 'Team One' }];
const EXISTING_LEAGUE = {
  id: 42,
  keepAllEvents: false,
  monitorFinals: false,
  monitorPlayoffs: false,
  monitorPreseason: false,
  finalTeamMode: 'Off',
  playoffTeamMode: 'Off',
  preseasonTeamMode: 'Off',
  monitoredTeams: [],
};
const UNFOLLOWED = {
  total: 5,
  removable: 5,
  keptManuallyMonitored: 0,
  keptWithFiles: 0,
  keptBusy: 0,
  keptLocalOnly: 0,
  signature: 'sig',
};

function classOf(element: Element | null): string {
  return element?.getAttribute('class') ?? '';
}

function parseZIndex(className: string): number {
  const match = className.match(/z-\[(\d+)\]|z-(\d+)/);
  return match ? parseInt(match[1] ?? match[2], 10) : 0;
}

// Walks from the footer button up through the panel to the modal root.
function modalRoot(button: HTMLElement): HTMLElement {
  const panel = button.closest('.overflow-y-auto');
  const root = panel?.closest('.relative');
  if (!panel || !root) throw new Error('panel or modal root not found');
  return root as HTMLElement;
}

function mockApi({ existingLeague }: { existingLeague?: unknown } = {}) {
  transport.get.mockReset().mockImplementation(async (path: string) => {
    if (path.startsWith('/api/leagues/external/')) {
      return { ok: true, status: 200, json: async () => ({ teams: TEAMS, recentTeamIds: [] }) };
    }
    if (path === '/api/qualityprofile') return { ok: true, status: 200, json: async () => [] };
    if (path === '/api/rootfolder') return { ok: true, status: 200, json: async () => [] };
    if (path === '/api/config') return { ok: true, status: 200, json: async () => ({ enableMultiPartEpisodes: false }) };
    if (path.startsWith('/api/leagues/facets')) return { ok: true, status: 204, json: async () => null };
    if (path === '/api/leagues/42' && existingLeague) return { ok: true, status: 200, json: async () => existingLeague };
    if (path === '/api/leagues/42/unfollowed-events') return { ok: true, status: 200, json: async () => UNFOLLOWED };
    throw new Error(`Unexpected request: ${path}`);
  });
}

describe('AddLeagueModal layout on iPad', () => {
  beforeEach(() => {
    mockApi();
  });

  it('caps the panel to the real visible viewport', async () => {
    renderWithProviders(
      <AddLeagueModal league={LEAGUE} isOpen onClose={() => {}} onAdd={() => {}} isAdding={false} />
    );

    const button = await screen.findByRole('button', { name: 'Add to Library' });
    const panel = button.closest('.overflow-y-auto');

    expect(classOf(panel)).toContain('100dvh');
  });

  it('paints the modal above the bottom tab bar', async () => {
    renderWithProviders(
      <>
        <MobileTabBar />
        <AddLeagueModal league={LEAGUE} isOpen onClose={() => {}} onAdd={() => {}} isAdding={false} />
      </>
    );

    const nav = screen.getByRole('navigation');
    const button = await screen.findByRole('button', { name: 'Add to Library' });

    expect(parseZIndex(classOf(modalRoot(button)))).toBeGreaterThan(parseZIndex(classOf(nav)));
  });

  it('keeps the cleanup confirmation above the league modal', async () => {
    mockApi({ existingLeague: EXISTING_LEAGUE });
    const user = userEvent.setup();
    renderWithProviders(
      <AddLeagueModal league={LEAGUE} isOpen onClose={() => {}} onAdd={() => {}} isAdding={false} editMode leagueId={42} />
    );

    await user.click(await screen.findByRole('button', { name: 'Remove them' }));

    const [title] = await screen.findAllByText('Remove the games you do not follow');
    const confirmation = document.querySelector('.relative.z-\\[70\\]');
    const modal = document.querySelector('.relative.z-\\[60\\]');

    expect(confirmation).not.toBeNull();
    expect(modal).not.toBeNull();
    expect(confirmation!.contains(title)).toBe(true);
    expect(parseZIndex(classOf(confirmation))).toBeGreaterThan(parseZIndex(classOf(modal)));

    const confirmationPanel = confirmation && (confirmation as HTMLElement).querySelector('.overflow-y-auto');
    expect(classOf(confirmationPanel as Element | null)).toContain('100dvh');
  });
});

import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import ProfilesSettings from '../settings/ProfilesSettings';

const api = vi.hoisted(() => ({ get: vi.fn() }));
vi.mock('../../utils/api', () => ({
  apiGet: api.get,
  apiPut: vi.fn(),
  apiPost: vi.fn(),
  apiDelete: vi.fn(),
}));

const profile = (over: Record<string, unknown>) => ({
  id: 1,
  name: 'Any',
  isDefault: true,
  upgradesAllowed: true,
  cutoffQuality: 8,
  items: [{ name: 'HDTV-1080p', quality: 8, id: 8, allowed: true }],
  formatItems: [],
  formatScoreIncrement: 1,
  ...over,
});

const renderWith = (profiles: unknown[]) => {
  api.get.mockImplementation(async (path: string) => ({
    ok: true,
    json: async () => (path === '/api/qualityprofile' ? profiles : []),
  }));
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <QueryClientProvider client={client}>
      <ProfilesSettings />
    </QueryClientProvider>
  );
};

const scoreOf = async (name: string) => {
  const card = (await screen.findByRole('heading', { name })).closest('.group') as HTMLElement;
  return Array.from(card.querySelectorAll('span'))
    .find((s) => s.textContent === 'Format Score:')!.parentElement!;
};

describe('quality profile format score', () => {
  beforeEach(() => {
    api.get.mockReset();
  });

  it('shows the minimum score and the upgrade target of each profile', async () => {
    renderWith([
      profile({ id: 1, name: 'Scored', minFormatScore: 100, cutoffFormatScore: 2500 }),
      profile({ id: 2, name: 'Other', isDefault: false, minFormatScore: -50, cutoffFormatScore: 0 }),
    ]);

    expect((await scoreOf('Scored')).textContent).toBe('Format Score: 100 minimum, upgrades until 2500');
    expect((await scoreOf('Other')).textContent).toBe('Format Score: -50 minimum, upgrades until 0');
  });

  it('shows a minimum of 0 and no target for a profile that stores neither value', async () => {
    renderWith([profile({ name: 'Bare', minFormatScore: null, cutoffFormatScore: null })]);

    expect((await scoreOf('Bare')).textContent).toBe('Format Score: 0 minimum');
  });

  it('shows no target for a profile that does not allow upgrades', async () => {
    renderWith([profile({ name: 'Fixed', upgradesAllowed: false, minFormatScore: 0, cutoffFormatScore: 10000 })]);

    expect((await scoreOf('Fixed')).textContent).toBe('Format Score: 0 minimum');
  });

  it('shows no target for a profile that has no quality cutoff', async () => {
    renderWith([profile({ name: 'Open', cutoffQuality: null, minFormatScore: 0, cutoffFormatScore: 10000 })]);

    expect((await scoreOf('Open')).textContent).toBe('Format Score: 0 minimum');
  });
});

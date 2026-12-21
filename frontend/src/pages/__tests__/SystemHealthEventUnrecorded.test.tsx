import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import SystemHealthPage from '../SystemHealthPage';

const transport = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn() }));
vi.mock('../../api/client', () => ({ default: transport }));

// Issue #507. The unrecorded-event warning carries its own health type,
// 24. The merge with the #506 type 23 must keep both labels: "Event
// Unrecorded" and "EPG Guide".
let client: QueryClient;

beforeEach(() => {
  transport.get.mockReset().mockImplementation(async (path: string) => {
    if (path === '/system/health') {
      return {
        data: [
          {
            type: 23,
            level: 2,
            message: "EPG guide 'Merged Guide' did not sync",
            details: 'Failed to fetch EPG.',
            checkedAt: '2026-12-21T08:00:00Z',
          },
          {
            type: 24,
            level: 2,
            message: 'Monitored events are starting with no recording scheduled',
            details:
              '1 event(s) starting within 6 hour(s): Everton vs Liverpool (English Premier League, 2026-12-19 15:00 UTC): No channel found',
            checkedAt: '2026-12-21T08:00:00Z',
          },
        ],
      };
    }
    throw new Error(`Unexpected request: ${path}`);
  });
  transport.post.mockReset().mockResolvedValue({ data: {} });
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
});

afterEach(() => client.clear());

it('labels the unrecorded warning and keeps the EPG label', async () => {
  render(
    <QueryClientProvider client={client}>
      <MemoryRouter>
        <SystemHealthPage />
      </MemoryRouter>
    </QueryClientProvider>,
  );

  expect(await screen.findByText('Monitored events are starting with no recording scheduled')).toBeInTheDocument();
  expect(screen.getByText('Event Unrecorded')).toBeInTheDocument();
  expect(screen.getByText('EPG Guide')).toBeInTheDocument();
  expect(screen.getByText(/Everton vs Liverpool/)).toBeInTheDocument();
});

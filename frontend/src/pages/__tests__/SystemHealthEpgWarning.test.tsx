import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import SystemHealthPage from '../SystemHealthPage';

const transport = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn() }));
vi.mock('../../api/client', () => ({ default: transport }));

// Issue #506. A guide source that stopped syncing carries its own health
// type, 23, so the page must label it "EPG Guide" instead of the generic
// "System".
let client: QueryClient;

beforeEach(() => {
  transport.get.mockReset().mockImplementation(async (path: string) => {
    if (path === '/system/health') {
      return {
        data: [{
          type: 23,
          level: 2,
          message: "EPG guide 'Merged Guide' did not sync",
          details: 'Failed to fetch EPG: The EPG guide is larger than the 512 MB download limit.',
          checkedAt: '2026-12-21T08:00:00Z',
        }],
      };
    }
    throw new Error(`Unexpected request: ${path}`);
  });
  transport.post.mockReset().mockResolvedValue({ data: {} });
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
});

afterEach(() => client.clear());

it('shows the EPG warning under its own name', async () => {
  render(
    <QueryClientProvider client={client}>
      <MemoryRouter>
        <SystemHealthPage />
      </MemoryRouter>
    </QueryClientProvider>,
  );

  expect(await screen.findByText("EPG guide 'Merged Guide' did not sync")).toBeInTheDocument();
  expect(screen.getByText('EPG Guide')).toBeInTheDocument();
});
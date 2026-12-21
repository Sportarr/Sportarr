import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import SystemHealthPage from '../SystemHealthPage';

const transport = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn() }));
vi.mock('../../api/client', () => ({ default: transport }));

// The warning now carries its own type, 22, so the page must not offer the
// orphaned-events "Show events" or "Fix all" buttons under it.
const missingFilesFixture = [
  {
    fileId: 7,
    eventId: 3,
    title: 'Hull City vs Everton',
    eventDate: '2026-12-16T19:45:00Z',
    filePath: '/data/library/Hull City/hull-everton-part2.mkv',
    missingSince: '2026-12-19T08:00:00Z',
    leagueId: 5,
    league: 'EFL Championship',
  },
];

let client: QueryClient;

beforeEach(() => {
  transport.get.mockReset().mockImplementation(async (path: string) => {
    if (path === '/system/health' || path === '/system/health?recheck=true') {
      return {
        data: [{
          type: 22,
          level: 2,
          message: '1 imported file(s) are no longer on disk',
          checkedAt: '2026-12-20T16:00:00Z',
        }],
      };
    }
    if (path === '/system/health/orphaned-events?missing=true') {
      return { data: missingFilesFixture };
    }
    throw new Error(`Unexpected request: ${path}`);
  });
  transport.post.mockReset().mockResolvedValue({ data: {} });
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
});

afterEach(() => client.clear());

function renderPage() {
  return render(
    <QueryClientProvider client={client}>
      <MemoryRouter>
        <SystemHealthPage />
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

const healthFixture = [{
  type: 22,
  level: 2,
  message: '1 imported file(s) are no longer on disk',
  checkedAt: '2026-12-20T16:00:00Z',
}];

function mockTransport(missingFiles: unknown[], message = healthFixture[0].message) {
  transport.get.mockImplementation(async (path: string) => {
    if (path === '/system/health' || path === '/system/health?recheck=true') {
      return { data: [{ ...healthFixture[0], message }] };
    }
    if (path === '/system/health/orphaned-events?missing=true') {
      return { data: missingFiles };
    }
    throw new Error(`Unexpected request: ${path}`);
  });
}

it('lists the missing files under their own type, with no Fix all button', async () => {
  renderPage();

  expect(await screen.findByText('1 imported file(s) are no longer on disk')).toBeInTheDocument();
  expect(screen.getByText('Missing Files')).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Fix all' })).not.toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Show events' })).not.toBeInTheDocument();

  await userEvent.setup().click(screen.getByRole('button', { name: 'Show files' }));

  expect(await screen.findByText('Hull City vs Everton')).toBeInTheDocument();
  expect(screen.getByText('/data/library/Hull City/hull-everton-part2.mkv')).toBeInTheDocument();
  expect(screen.getByText(/missing since/)).toBeInTheDocument();
  expect(screen.getByRole('link', { name: 'EFL Championship' })).toBeInTheDocument();
});

it('shows the empty-state text and toggles Hide files', async () => {
  mockTransport([]);
  renderPage();
  const user = userEvent.setup();

  await user.click(await screen.findByRole('button', { name: 'Show files' }));

  expect(await screen.findByText('No missing files found. Refresh the health checks.')).toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Hide files' })).toBeInTheDocument();

  await user.click(screen.getByRole('button', { name: 'Hide files' }));

  expect(screen.queryByText('No missing files found. Refresh the health checks.')).not.toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Show files' })).toBeInTheDocument();
});

it('refetches the list after Refresh, so a restored file drops off', async () => {
  const restored = missingFilesFixture[0];
  const remaining = {
    fileId: 8,
    eventId: 4,
    title: 'Fulham vs Arsenal',
    eventDate: '2026-12-17T20:00:00Z',
    filePath: '/data/library/Fulham/fulham-arsenal.mkv',
    missingSince: '2026-12-19T09:00:00Z',
  };
  let userRestored = false;
  transport.get.mockImplementation(async (path: string) => {
    if (path === '/system/health' || path === '/system/health?recheck=true') {
      return { data: [{ ...healthFixture[0], message: userRestored
        ? '1 imported file(s) are no longer on disk'
        : '2 imported file(s) are no longer on disk' }] };
    }
    if (path === '/system/health/orphaned-events?missing=true') {
      return { data: userRestored ? [remaining] : [restored, remaining] };
    }
    throw new Error(`Unexpected request: ${path}`);
  });
  renderPage();
  const user = userEvent.setup();

  expect(await screen.findByText('2 imported file(s) are no longer on disk')).toBeInTheDocument();
  await user.click(screen.getByRole('button', { name: 'Show files' }));
  expect(await screen.findByText(restored.title)).toBeInTheDocument();

  // The user puts the first file back and the Refresh recheck resets its row.
  userRestored = true;
  await user.click(screen.getByRole('button', { name: 'Refresh' }));
  expect(await screen.findByText('1 imported file(s) are no longer on disk')).toBeInTheDocument();
  // Refresh asks for the disk recheck; the banner's plain poll stays plain.
  expect(transport.get.mock.calls.some(([path]) => path === '/system/health?recheck=true')).toBe(true);

  await user.click(screen.getByRole('button', { name: 'Show files' }));

  expect(await screen.findByText(remaining.title)).toBeInTheDocument();
  expect(screen.queryByText(restored.title)).not.toBeInTheDocument();
});

it('dismisses a warning on the plain health path, never the disk recheck', async () => {
  renderPage();
  const user = userEvent.setup();

  await user.click(await screen.findByRole('button', { name: 'Dismiss' }));

  // The dismissal refetches the plain path; only the Refresh button asks
  // the backend to re-read the disk.
  await waitFor(() => expect(
    transport.get.mock.calls.filter(([path]) => path === '/system/health')).toHaveLength(2));
  expect(transport.get.mock.calls.some(([path]) => path === '/system/health?recheck=true')).toBe(false);
});

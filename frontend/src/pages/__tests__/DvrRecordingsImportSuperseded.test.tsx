import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { toast } from 'sonner';
import DvrRecordingsSettings from '../settings/DvrRecordingsSettings';

const transport = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn() }));
vi.mock('../../api/client', () => ({ default: transport }));
vi.mock('../../utils/api', () => ({ apiGet: vi.fn(), apiPost: vi.fn(), apiPut: vi.fn(), apiDelete: vi.fn() }));
vi.mock('sonner', () => ({ toast: { success: vi.fn(), error: vi.fn() } }));

const tail = {
  id: 44, eventId: 7, eventTitle: 'Fixture', channelId: 1, channelName: 'Fixture FHD',
  scheduledStart: '2026-12-19T16:20:00Z', scheduledEnd: '2026-12-19T19:40:00Z',
  actualStart: '2026-12-19T19:07:56Z', actualEnd: '2026-12-19T19:34:51Z',
  status: 'Completed', outputPath: '/dvr/44.ts', prePadding: 5, postPadding: 30,
  createdAt: '2026-12-19T16:20:00Z', quality: 'HDTV-1080p',
};
const stats = {
  totalRecordings: 1, scheduledCount: 0, recordingCount: 0, completedCount: 1,
  importedCount: 0, importingCount: 0, failedCount: 0, cancelledCount: 0,
  ignoredCount: 0, totalStorageUsed: 0,
};
const supersededMessage =
  'Recording 37 (2h 42m) covers more of this window than recording 44 (27m) and was imported instead';

describe('DVR manual import after a fallback rotation', () => {
  beforeEach(() => {
    transport.get.mockReset();
    transport.post.mockReset();
    vi.mocked(toast.success).mockReset();
    vi.mocked(toast.error).mockReset();
    transport.get.mockImplementation(async (path: string) => {
      if (path === '/dvr/recordings') return { data: [tail] };
      if (path === '/dvr/stats') return { data: stats };
      if (path === '/iptv/channels') return { data: [] };
      if (path === '/dvr/recordings/failed-captures') return { data: [] };
      if (path === '/dvr/ffmpeg/status') return { data: { available: true } };
      throw new Error('Unconfigured page request ' + path);
    });
  });

  it('names the recording imported instead of claiming the tail was imported', async () => {
    transport.post.mockResolvedValue({ data: { success: true, superseded: true, message: supersededMessage } });
    const user = userEvent.setup();
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <DvrRecordingsSettings />
        </MemoryRouter>
      </QueryClientProvider>
    );

    await user.click(await screen.findByRole('button', { name: /^Completed/ }));
    await user.click(await screen.findByTitle('Import to Library'));

    await waitFor(() => expect(transport.post).toHaveBeenCalledWith('/dvr/recordings/44/import'));
    await waitFor(() => expect(toast.success).toHaveBeenCalledWith('Longer Recording Imported Instead', {
      description: supersededMessage,
    }));
    expect(toast.success).not.toHaveBeenCalledWith('Recording Imported', expect.anything());
  });
});

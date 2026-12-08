import { describe, it, expect, vi, beforeEach } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { renderWithProviders } from '../../test/test-utils';
import AddLeagueModal from '../AddLeagueModal';
import { apiGet } from '../../utils/api';

vi.mock('../../utils/api', () => ({
  apiGet: vi.fn(),
  apiPost: vi.fn(),
  apiPut: vi.fn(),
  apiDelete: vi.fn(),
}));

const mockApiGet = vi.mocked(apiGet);

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const league = {
  idLeague: '1206',
  strLeague: 'Formula 1',
  strSport: 'Motorsport',
};

describe('AddLeagueModal keep-days input', () => {
  beforeEach(() => {
    mockApiGet.mockImplementation(async (url: string) => {
      if (url.includes('/session-types')) return json(['Practice 1', 'Qualifying', 'Race', 'Sprint']);
      if (url.includes('/facets')) return new Response(null, { status: 204 });
      if (url.includes('/qualityprofile')) return json([]);
      if (url.includes('/rootfolder')) return json([]);
      if (url.includes('/config')) return json({ enableMultiPartEpisodes: false });
      if (url.includes('/tag')) return json([]);
      throw new Error(`unexpected url ${url}`);
    });
  });

  it('saves blank for rejected values instead of mapping them to 0', async () => {
    const onAdd = vi.fn<(...args: unknown[]) => void>();
    renderWithProviders(
      <AddLeagueModal league={league} isOpen={true} onClose={() => {}} onAdd={onAdd} isAdding={false} />
    );

    const keepInputs = await screen.findAllByPlaceholderText('League default');
    expect(keepInputs).toHaveLength(4);

    fireEvent.change(keepInputs[0], { target: { value: '-5' } });
    fireEvent.change(keepInputs[1], { target: { value: 'abc' } });
    fireEvent.change(keepInputs[2], { target: { value: '0' } });
    fireEvent.change(keepInputs[3], { target: { value: '14' } });

    fireEvent.click(screen.getByRole('button', { name: 'Add to Library' }));

    await waitFor(() => expect(onAdd).toHaveBeenCalledTimes(1));
    const payload = onAdd.mock.calls[0][26];
    expect(JSON.parse(payload as string)).toEqual({ Race: 0, Sprint: 14 });
  });
});

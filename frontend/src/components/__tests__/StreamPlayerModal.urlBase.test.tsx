import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import StreamPlayerModal from '../StreamPlayerModal';

// hls.js, mpegts.js and the API client are stubbed: the tests only need
// the modal to mount, render its header buttons and reach player init.
const { mpegtsCreatePlayer } = vi.hoisted(() => ({ mpegtsCreatePlayer: vi.fn() }));

vi.mock('hls.js', () => ({ default: { isSupported: () => false } }));

vi.mock('mpegts.js', () => ({
  default: {
    isSupported: () => true,
    Events: {
      ERROR: 'error',
      LOADING_COMPLETE: 'loadingComplete',
      MEDIA_INFO: 'mediaInfo',
      STATISTICS_INFO: 'statisticsInfo',
      METADATA_ARRIVED: 'metadataArrived',
    },
    createPlayer: mpegtsCreatePlayer,
  },
}));

vi.mock('../../api/client', () => ({ default: { get: vi.fn(), post: vi.fn() } }));

describe('StreamPlayerModal under a UrlBase', () => {
  const originalSportarr = window.Sportarr;
  const originalPath = window.location.pathname;

  const renderModal = (streamUrl = 'https://provider.example/live.mp4') => {
    const onClose = vi.fn();
    render(
      <StreamPlayerModal
        isOpen
        onClose={onClose}
        streamUrl={streamUrl}
        channelId={5}
        channelName="Test"
      />,
    );
    return onClose;
  };

  beforeEach(() => {
    window.Sportarr = { apiRoot: '', apiKey: '', urlBase: '/sportarr', version: 'test' };
    mpegtsCreatePlayer.mockReset();
    mpegtsCreatePlayer.mockReturnValue({
      on: vi.fn(),
      attachMediaElement: vi.fn(),
      load: vi.fn(),
      play: vi.fn(),
      destroy: vi.fn(),
    });
    vi.spyOn(window, 'open').mockImplementation(() => null);
  });

  afterEach(() => {
    window.history.pushState({}, '', originalPath);
    window.Sportarr = originalSportarr;
    vi.restoreAllMocks();
  });

  it('opens the watch page under the UrlBase and closes the modal', () => {
    const onClose = renderModal();

    fireEvent.click(screen.getByTitle('Open in new tab (p)'));

    expect(window.open).toHaveBeenCalledTimes(1);
    expect(window.open).toHaveBeenCalledWith('/sportarr/iptv/watch/5', '_blank', 'noopener,noreferrer');
    expect(onClose).toHaveBeenCalled();
  });

  it('hides the pop-out button on the watch page under the UrlBase', () => {
    window.history.pushState({}, '', '/sportarr/iptv/watch/5');
    renderModal();

    expect(screen.queryByTitle('Open in new tab (p)')).toBeNull();
  });

  it('hands the player the channel proxy URL under the UrlBase', async () => {
    renderModal('http://provider.example/live.ts');

    await waitFor(() => expect(mpegtsCreatePlayer).toHaveBeenCalledTimes(1));

    expect(mpegtsCreatePlayer).toHaveBeenCalledWith(
      expect.objectContaining({ url: `${window.location.origin}/sportarr/api/iptv/stream/5` }),
      expect.anything(),
    );
  });
});
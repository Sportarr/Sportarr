import { describe, expect, it } from 'vitest';
import {
  buildAbsoluteStreamUrl,
  detectStreamType,
  getFfmpegStartPath,
  getHlsPlaybackConfig,
  getAutomaticPlaybackRecovery,
  isPlaybackGenerationCurrent,
  isExpiredProxyTokenError,
  allowProxyTokenReload,
  MAX_PROXY_TOKEN_RELOADS,
  PROXY_TOKEN_RELOAD_WINDOW_MS,
} from './streamPlaybackConfig';

describe('buildAbsoluteStreamUrl', () => {
  it('prefixes the channel proxy path with the UrlBase', () => {
    expect(buildAbsoluteStreamUrl('/api/iptv/stream/24', '/sportarr', 'http://host:8989'))
      .toBe('http://host:8989/sportarr/api/iptv/stream/24');
  });

  it('prefixes the FFmpeg playlist path with the UrlBase', () => {
    expect(buildAbsoluteStreamUrl('/api/v1/stream/7/playlist.m3u8', '/sportarr', 'http://host:8989'))
      .toBe('http://host:8989/sportarr/api/v1/stream/7/playlist.m3u8');
  });

  it('passes absolute URLs through', () => {
    expect(buildAbsoluteStreamUrl('https://provider.example/live.m3u8', '/sportarr', 'http://host:8989'))
      .toBe('https://provider.example/live.m3u8');
  });

  it('keeps the root form for an empty UrlBase', () => {
    expect(buildAbsoluteStreamUrl('/api/iptv/stream/24', '', 'http://host:8989'))
      .toBe('http://host:8989/api/iptv/stream/24');
  });
});

describe('detectStreamType', () => {
  it('uses HLS playback for extensionless provider streams', () => {
    expect(detectStreamType('https://provider.example/live/user/token/200163456'))
      .toBe('hls');
  });

  it('builds explicit FFmpeg normalization requests', () => {
    expect(getFfmpegStartPath(24, false)).toBe('/v1/stream/24/start?normalize=false');
    expect(getFfmpegStartPath(24, true)).toBe('/v1/stream/24/start?normalize=true');
  });

  it('exposes bounded live playback profiles for runtime tuning', () => {
    const lowLatency = getHlsPlaybackConfig('low-latency');
    expect(lowLatency).toMatchObject({
      lowLatencyMode: true,
      liveSyncDuration: 3,
      liveMaxLatencyDuration: 10,
      maxBufferLength: 12,
      maxMaxBufferLength: 30,
    });
    expect(lowLatency.fragLoadPolicy.default.errorRetry).toMatchObject({
      maxNumRetry: 4,
      retryDelayMs: 750,
    });
    expect(getHlsPlaybackConfig('balanced')).toMatchObject({
      lowLatencyMode: false,
      liveSyncDuration: 6,
      liveMaxLatencyDuration: 20,
      maxBufferLength: 30,
      maxMaxBufferLength: 120,
    });
    expect(getHlsPlaybackConfig('resilient')).toMatchObject({
      liveSyncDuration: 12,
      liveMaxLatencyDuration: 40,
      maxBufferLength: 60,
      maxMaxBufferLength: 180,
    });
  });

  it('returns independent retry policies for each player instance', () => {
    const first = getHlsPlaybackConfig('balanced');
    const second = getHlsPlaybackConfig('balanced');

    first.fragLoadPolicy.default.errorRetry.maxNumRetry = 99;

    expect(second.fragLoadPolicy.default.errorRetry.maxNumRetry).toBe(6);
  });

  it('rejects stale playback completions after cleanup or a newer generation', () => {
    expect(isPlaybackGenerationCurrent(4, 4, false)).toBe(true);
    expect(isPlaybackGenerationCurrent(4, 5, false)).toBe(false);
    expect(isPlaybackGenerationCurrent(4, 4, true)).toBe(false);
  });

  it('uses one bounded stream-copy fallback without enabling normalization', () => {
    expect(getAutomaticPlaybackRecovery('proxy', 0)).toEqual({
      mode: 'ffmpeg',
      normalize: false,
    });
    expect(getAutomaticPlaybackRecovery('proxy', 1)).toBeNull();
    expect(getAutomaticPlaybackRecovery('ffmpeg', 0)).toBeNull();
    expect(getAutomaticPlaybackRecovery('direct', 0)).toBeNull();
  });
});

describe('isExpiredProxyTokenError', () => {
  const tokenUrl = 'http://host:1867/api/iptv/stream/url?t=abc&channelId=4';

  it('matches a fatal 404 for a proxy token URL', () => {
    expect(isExpiredProxyTokenError({ fatal: true, response: { code: 404 }, url: tokenUrl })).toBe(true);
    expect(isExpiredProxyTokenError({ fatal: true, response: { code: 404 }, frag: { url: tokenUrl } })).toBe(true);
    expect(isExpiredProxyTokenError({ fatal: true, response: { code: 404 }, context: { url: tokenUrl } })).toBe(true);
  });

  it('ignores other errors', () => {
    expect(isExpiredProxyTokenError({ fatal: false, response: { code: 404 }, url: tokenUrl })).toBe(false);
    expect(isExpiredProxyTokenError({ fatal: true, response: { code: 502 }, url: tokenUrl })).toBe(false);
    expect(isExpiredProxyTokenError({ fatal: true, response: { code: 404 }, url: 'http://host/api/iptv/stream/4' })).toBe(false);
  });
});

describe('allowProxyTokenReload', () => {
  it('allows a few reloads per minute', () => {
    const history: number[] = [];
    for (let i = 0; i < MAX_PROXY_TOKEN_RELOADS; i += 1) {
      expect(allowProxyTokenReload(history, 1_000 + i)).toBe(true);
    }
    expect(allowProxyTokenReload(history, 2_000)).toBe(false);
    expect(allowProxyTokenReload(history, 1_000 + PROXY_TOKEN_RELOAD_WINDOW_MS)).toBe(true);
  });
});

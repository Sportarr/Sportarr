export type HlsPlaybackProfile = 'low-latency' | 'balanced' | 'resilient';

export type StreamType = 'hls' | 'mpegts' | 'native' | 'unknown';
export type PlaybackMode = 'proxy' | 'direct' | 'ffmpeg';

export interface AutomaticPlaybackRecovery {
  mode: PlaybackMode;
  normalize: false;
}

interface HlsRetryConfig {
  maxNumRetry: number;
  retryDelayMs: number;
  maxRetryDelayMs: number;
}

interface HlsLoadPolicy {
  default: {
    maxTimeToFirstByteMs: number;
    maxLoadTimeMs: number;
    timeoutRetry: HlsRetryConfig;
    errorRetry: HlsRetryConfig;
  };
}

export interface HlsPlaybackConfig {
  backBufferLength: number;
  maxBufferLength: number;
  maxMaxBufferLength: number;
  maxBufferSize: number;
  maxBufferHole: number;
  highBufferWatchdogPeriod: number;
  liveSyncDuration: number;
  liveMaxLatencyDuration: number;
  lowLatencyMode: boolean;
  manifestLoadPolicy: HlsLoadPolicy;
  playlistLoadPolicy: HlsLoadPolicy;
  fragLoadPolicy: HlsLoadPolicy;
}

function createLoadPolicy(timeout: number, maxNumRetry: number, retryDelayMs: number): HlsLoadPolicy {
  const retry = {
    maxNumRetry,
    retryDelayMs,
    maxRetryDelayMs: retryDelayMs * 8,
  };

  return {
    default: {
      maxTimeToFirstByteMs: timeout,
      maxLoadTimeMs: timeout,
      timeoutRetry: { ...retry },
      errorRetry: { ...retry },
    },
  };
}

const HLS_PLAYBACK_CONFIGS: Record<HlsPlaybackProfile, HlsPlaybackConfig> = {
  'low-latency': {
    backBufferLength: 15,
    maxBufferLength: 12,
    maxMaxBufferLength: 30,
    maxBufferSize: 30 * 1000 * 1000,
    maxBufferHole: 0.5,
    highBufferWatchdogPeriod: 2,
    liveSyncDuration: 3,
    liveMaxLatencyDuration: 10,
    lowLatencyMode: true,
    manifestLoadPolicy: createLoadPolicy(10_000, 3, 750),
    playlistLoadPolicy: createLoadPolicy(10_000, 3, 750),
    fragLoadPolicy: createLoadPolicy(15_000, 4, 750),
  },
  balanced: {
    backBufferLength: 30,
    maxBufferLength: 30,
    maxMaxBufferLength: 120,
    maxBufferSize: 60 * 1000 * 1000,
    maxBufferHole: 1.0,
    highBufferWatchdogPeriod: 3,
    liveSyncDuration: 6,
    liveMaxLatencyDuration: 20,
    lowLatencyMode: false,
    manifestLoadPolicy: createLoadPolicy(20_000, 4, 1_000),
    playlistLoadPolicy: createLoadPolicy(20_000, 4, 1_000),
    fragLoadPolicy: createLoadPolicy(30_000, 6, 1_000),
  },
  resilient: {
    backBufferLength: 60,
    maxBufferLength: 60,
    maxMaxBufferLength: 180,
    maxBufferSize: 100 * 1000 * 1000,
    maxBufferHole: 1.5,
    highBufferWatchdogPeriod: 5,
    liveSyncDuration: 12,
    liveMaxLatencyDuration: 40,
    lowLatencyMode: false,
    manifestLoadPolicy: createLoadPolicy(30_000, 6, 1_500),
    playlistLoadPolicy: createLoadPolicy(30_000, 6, 1_500),
    fragLoadPolicy: createLoadPolicy(45_000, 8, 1_500),
  },
};

export function getHlsPlaybackConfig(profile: HlsPlaybackProfile): HlsPlaybackConfig {
  const config = HLS_PLAYBACK_CONFIGS[profile];
  const cloneLoadPolicy = (policy: HlsLoadPolicy): HlsLoadPolicy => ({
    default: {
      ...policy.default,
      timeoutRetry: { ...policy.default.timeoutRetry },
      errorRetry: { ...policy.default.errorRetry },
    },
  });

  return {
    ...config,
    manifestLoadPolicy: cloneLoadPolicy(config.manifestLoadPolicy),
    playlistLoadPolicy: cloneLoadPolicy(config.playlistLoadPolicy),
    fragLoadPolicy: cloneLoadPolicy(config.fragLoadPolicy),
  };
}

export function isPlaybackGenerationCurrent(
  generation: number,
  currentGeneration: number,
  cancelled: boolean,
): boolean {
  return !cancelled && generation === currentGeneration;
}

export function getAutomaticPlaybackRecovery(
  mode: PlaybackMode,
  automaticFallbackCount: number,
): AutomaticPlaybackRecovery | null {
  if (mode !== 'proxy' || automaticFallbackCount > 0) return null;
  return { mode: 'ffmpeg', normalize: false };
}

export function detectStreamType(url: string): StreamType {
  const lowerUrl = url.toLowerCase();

  if (lowerUrl.includes('.m3u8') || lowerUrl.includes('m3u8')) {
    return 'hls';
  }

  if (lowerUrl.includes('.ts') || lowerUrl.includes('/ts/') || lowerUrl.includes('mpegts')) {
    return 'mpegts';
  }

  if (lowerUrl.includes('.flv')) {
    return 'mpegts';
  }

  if (lowerUrl.includes('.mp4') || lowerUrl.includes('.webm') || lowerUrl.includes('.ogg')) {
    return 'native';
  }

  return 'hls';
}

export function getFfmpegStartPath(channelId: number, normalize: boolean): string {
  return `/v1/stream/${channelId}/start?normalize=${normalize}`;
}

export function buildAbsoluteStreamUrl(path: string, urlBase: string, origin: string): string {
  if (path.startsWith('http://') || path.startsWith('https://')) {
    return path;
  }
  const normalizedPath = path.startsWith('/') ? path : `/${path}`;
  return `${origin}${urlBase}${normalizedPath}`;
}

export interface HlsLoadErrorInfo {
  fatal?: boolean;
  response?: { code?: number };
  url?: string;
  context?: { url?: string } | null;
  frag?: { url?: string } | null;
}

const PROXY_TOKEN_PATH = '/api/iptv/stream/url?t=';

// The server forgets a playlist token after some idle time and answers 404.
// A retry of the same token URL cannot work, so the player must load the
// channel playlist again to get new tokens.
export function isExpiredProxyTokenError(data: HlsLoadErrorInfo): boolean {
  if (!data.fatal || data.response?.code !== 404) return false;
  const url = data.url || data.context?.url || data.frag?.url || '';
  return url.includes(PROXY_TOKEN_PATH);
}

export const MAX_PROXY_TOKEN_RELOADS = 3;
export const PROXY_TOKEN_RELOAD_WINDOW_MS = 60_000;

// Records a reload and returns false when the window is already full.
// The limit stops a loop when the channel playlist itself keeps failing.
export function allowProxyTokenReload(history: number[], now: number): boolean {
  while (history.length > 0 && now - history[0] >= PROXY_TOKEN_RELOAD_WINDOW_MS) {
    history.shift();
  }
  if (history.length >= MAX_PROXY_TOKEN_RELOADS) return false;
  history.push(now);
  return true;
}

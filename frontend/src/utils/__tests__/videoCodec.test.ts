import { describe, expect, it } from 'vitest';
import { videoCodecKey } from '../videoCodec';

describe('videoCodecKey', () => {
  it('gives one key for each spelling of a codec', () => {
    expect(videoCodecKey('x264')).toBe(videoCodecKey('H.264'));
    expect(videoCodecKey('AVC')).toBe(videoCodecKey('h264'));
    expect(videoCodecKey('x265')).toBe(videoCodecKey('HEVC'));
    expect(videoCodecKey('MPEG2')).toBe(videoCodecKey('MPEG-2'));
    expect(videoCodecKey('XviD')).toBe(videoCodecKey('MPEG-4'));
    expect(videoCodecKey('VC1')).toBe(videoCodecKey('VC-1'));
  });

  it('keeps different codecs apart', () => {
    expect(videoCodecKey('H.264')).not.toBe(videoCodecKey('HEVC'));
    expect(videoCodecKey('AV1')).not.toBe(videoCodecKey('VP9'));
    expect(videoCodecKey('x264 10bit')).not.toBe(videoCodecKey('x264'));
  });
});

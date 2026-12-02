/**
 * One key for each video codec, so "x264", "H.264" and "AVC" compare equal.
 * The server uses the same groups. An unknown value keys as itself.
 */
export function videoCodecKey(codec: string): string {
  const key = codec.trim().toUpperCase().replace(/[\s.\-]/g, '');
  switch (key) {
    case 'X264':
    case 'H264':
    case 'AVC':
    case 'AVC1':
      return 'h264';
    case 'X265':
    case 'H265':
    case 'HEVC':
    case 'HVC1':
    case 'HEV1':
      return 'hevc';
    case 'MPEG2':
    case 'MPEG2VIDEO':
      return 'mpeg2';
    case 'MPEG4':
    case 'XVID':
    case 'DIVX':
      return 'mpeg4';
    case 'VC1':
    case 'WVC1':
      return 'vc1';
    default:
      return key.toLowerCase();
  }
}

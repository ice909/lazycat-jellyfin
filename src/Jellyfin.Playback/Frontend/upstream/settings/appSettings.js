// Playback host preferences consumed by the unmodified upstream browser profile.
export default {
  enableDts: () => false,
  enableTrueHd: () => false,
  enableHi10p: () => false,
  alwaysRemuxFlac: () => false,
  alwaysRemuxMp3: () => false,
  disableVbrAudio: () => true,
  get: key => key === 'subtitleburnin' ? 'onlyimageformats' : undefined
};

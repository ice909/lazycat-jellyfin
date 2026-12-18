// Mirrors Jellyfin htmlMediaHelper's recovery order, with per-instance retry bounds.
export function createHlsRecovery(hls, fallback, now = () => performance.now()) {
  let mediaAttempt = 0;
  let networkAttempt = 0;
  let lastMedia = -Infinity;
  return data => {
    if (!data.fatal) return;
    if (data.type === 'networkError') {
      const status = data.response?.code;
      if ((status >= 400) || status === 0 || networkAttempt++ >= 2) { fallback(); return; }
      hls.startLoad();
    } else if (data.type === 'mediaError') {
      if (now() - lastMedia > 3000) mediaAttempt = 0;
      lastMedia = now();
      if (mediaAttempt === 0) { mediaAttempt++; hls.recoverMediaError(); }
      else if (mediaAttempt === 1) { mediaAttempt++; hls.swapAudioCodec(); hls.recoverMediaError(); }
      else fallback();
    } else fallback();
  };
}

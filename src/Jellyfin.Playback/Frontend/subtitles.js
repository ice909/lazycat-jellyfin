// Native text tracks must be explicitly enabled; `default` alone is a browser preference.
export function createSubtitleController(player, report) {
  let generation = 0;
  let objectUrl;
  let abort;
  function clear() {
    generation++;
    abort?.abort();
    for (const track of player.textTracks) track.mode = 'disabled';
    for (const element of player.querySelectorAll('track')) element.remove();
    if (objectUrl) URL.revokeObjectURL(objectUrl);
    objectUrl = undefined;
  }
  async function select(session, index) {
    clear();
    if (index == null || index < 0) return;
    const ticket = generation;
    abort = new AbortController();
    try {
      report('正在加载字幕…');
      const response = await fetch(`/api/playback/sessions/${session.sessionId}/subtitles/${index}.vtt`, { signal: abort.signal, cache: 'no-store' });
      if (!response.ok) {
        let code; try { code = (await response.json()).code; } catch {}
        throw new Error(code || `字幕加载失败 ${response.status}`);
      }
      const vtt = await response.text();
      if (ticket !== generation) return;
      objectUrl = URL.createObjectURL(new Blob([vtt], { type: 'text/vtt' }));
      const element = document.createElement('track');
      element.kind = 'subtitles'; element.label = session.tracks.find(t => t.index === index)?.displayTitle || '字幕';
      element.default = true; element.src = objectUrl;
      element.addEventListener('load', () => {
        if (ticket !== generation) return;
        element.track.mode = 'showing';
        report(element.track.cues?.length ? '字幕已开启' : '当前时间之后没有字幕内容。');
      }, { once: true });
      element.addEventListener('error', () => { if (ticket === generation) report('字幕解析失败，请选择其他轨道。'); }, { once: true });
      player.append(element);
      element.track.mode = 'showing';
    } catch (error) {
      if (error.name !== 'AbortError' && ticket === generation) report(`字幕不可用：${error.message}`);
    }
  }
  return { select, clear };
}

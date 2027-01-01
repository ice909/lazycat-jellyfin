import Hls from 'hls.js';
import buildDeviceProfile from './upstream/browserDeviceProfile.js';
import { normalizeSelection, isPickerMessage } from './file-selection.js';
import { mountVideoOsd } from './video-osd.js';
import { SeekState, canSeekLocally } from './seek-state.js';
import { createHlsRecovery } from './hls-recovery.js';
import { createSubtitleController } from './subtitles.js';

const $ = id => document.getElementById(id);
const player = $('player');
let user;
let selection;
let session;
let hls;
let heartbeat;
let attempts = 0;
let generation = 0;
let switching = false;
let offset = 0;
let lastProgress = 0;
let pendingSeek;
let activePicker;
let seekTimer;
const seekState = new SeekState();
const subtitles = createSubtitleController(player, message);
const osd = mountVideoOsd({ player, container: $('player-container'), getSession: () => session, getPosition: position, seek: seekTo, settings: $('settings-dialog') });

// The official element checks a field in event.data; enforce actual browser source/origin first.
window.addEventListener('message', event => {
  if (['init', 'close', 'submit'].includes(event.data?.type) && !isPickerMessage(event, activePicker, location.origin)) {
    event.stopImmediatePropagation();
  }
}, true);

function message(text) { $('status').textContent = text; }
async function api(path, init = {}) {
  const response = await fetch(`/api/playback${path}`, {
    ...init,
    headers: { 'Content-Type': 'application/json', ...init.headers },
    signal: AbortSignal.timeout(60000)
  });
  if (!response.headers.get('content-type')?.includes('application/json') && response.status !== 204) {
    throw new Error('登录可能已失效，请刷新页面。');
  }
  const body = response.status === 204 ? null : await response.json();
  if (!response.ok) {
    const descriptions = { source_not_found: '文件不存在或挂载已断开，请重新选择文件。', source_permission_denied: '当前用户没有读取该文件的权限。', source_symlink_not_allowed: '文件经过了尚未支持的链接路径，请从网盘原始目录重新选择。', source_outside_root: '文件不在当前用户授权的目录中。', source_root_unavailable: '媒体目录尚未挂载，请检查网盘连接。' };
    throw new Error(descriptions[body?.code] || body?.code || `请求失败 ${response.status}`);
  }
  return body;
}

function profile() {
  const value = buildDeviceProfile({ enablePgsRender: false, audioChannels: 2 });
  // This host currently delivers TS HLS. Keep upstream codec constraints, restrict output choices.
  value.TranscodingProfiles = value.TranscodingProfiles.filter(p => p.Protocol?.toLowerCase() === 'hls' && p.Container === 'ts');
  for (const p of value.TranscodingProfiles) {
    if (p.Type === 'Video') p.VideoCodec = 'h264';
    p.AudioCodec = 'aac';
    p.MaxAudioChannels = '2';
  }
  value.SubtitleProfiles = [{ Format: 'vtt', Method: 'External' }];
  return value;
}

function actualPosition() { return offset + (Number.isFinite(player.currentTime) ? player.currentTime : 0); }
function position() { return seekState.position(actualPosition()); }
function progressKey() { return `playback:${user}:${selection?.realPath || selection?.filename}`; }
function saveProgress(keepalive = false) {
  if (!session || switching) return Promise.resolve();
  const seconds = Math.min(position(), session.durationSeconds);
  localStorage.setItem(progressKey(), String(seconds));
  return fetch(`/api/playback/sessions/${session.sessionId}/progress`, {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ positionSeconds: seconds }), keepalive
  }).catch(() => {});
}
async function seekTo(seconds) {
  if (!session || !Number.isFinite(seconds)) return;
  seconds = Math.max(0, Math.min(seconds, Math.max(0, session.durationSeconds - 0.1)));
  seekState.request(seconds);
  osd.update(); osd.show();
  if (switching) { pendingSeek = seconds; return; }
  // Dynamic VOD HLS exposes the full movie timeline; seeking fetches target segments on demand.
  if (session.mode === 'DirectPlay' || hls || canSeekLocally(player.seekable, seconds - offset)) {
    player.currentTime = seconds - offset;
    return;
  }
  // Collapse rapid clicks before doing expensive server-side repositioning.
  clearTimeout(seekTimer);
  seekTimer = setTimeout(() => void play(seekState.position(seconds), attempts > 0, true), 180);
}

async function stop() {
  const saving = saveProgress();
  generation++;
  clearTimeout(seekTimer);
  subtitles.clear();
  clearInterval(heartbeat);
  hls?.destroy(); hls = null;
  player.pause();
  player.removeAttribute('src'); player.load();
  const old = session; session = null;
  $('timeline').disabled = true;
  pendingSeek = undefined;
  seekState.reset();
  await saving;
  if (old) await api(`/sessions/${old.sessionId}`, { method: 'DELETE' }).catch(() => {});
}

async function play(startSeconds = 0, retry = false, seeking = false) {
  if (!selection || switching) return;
  switching = true;
  seekState.request(startSeconds);
  osd.update();
  const old = session;
  const playbackRate = player.playbackRate;
  const remainPaused = !!old && player.paused;
  const ticket = ++generation;
  $('choose').disabled = true;
  message(seeking ? '正在跳转…' : old ? '正在切换播放设置…' : '正在准备媒体…');
  try {
    const created = await api(seeking && old ? `/sessions/${old.sessionId}/seek` : '/sessions', {
      method: 'POST',
      body: JSON.stringify(seeking && old ? { positionSeconds: startSeconds } : {
        file: selection, deviceProfile: profile(), startSeconds, replacesSessionId: old?.sessionId,
        audioStreamIndex: $('audio').value === '' ? null : Number($('audio').value),
        subtitleStreamIndex: Number($('subtitle').value || -1),
        maxBitrate: Number($('quality').value),
        disableDirectPlay: retry, disableVideoCopy: retry && attempts > 1
      })
    });
    if (ticket !== generation) {
      await api(`/sessions/${created.sessionId}`, { method: 'DELETE' });
      return;
    }
    player.pause();
    hls?.destroy(); hls = null;
    player.removeAttribute('src');
    player.load();
    player.playbackRate = playbackRate;
    session = created;
    offset = 0;
    $('timeline').max = String(created.durationSeconds);
    $('timeline').value = String(startSeconds);
    $('timeline').disabled = false;
    osd.update(); osd.show();
    $('title').textContent = created.name;
    message(`${({ DirectPlay: '直接播放', Remux: '重封装', AudioTranscode: '音频转码', VideoTranscode: '视频转码' })[created.mode]}${created.videoEncoder && created.videoEncoder !== 'copy' ? ' · ' + created.videoEncoder : ''} · ${created.reasons}`);
    tracks(created);
    subtitles.clear();
    if (created.mode !== 'DirectPlay' && Hls.isSupported()) {
      // Dynamic VOD HLS spans 0..durationSeconds; startPosition jumps straight to the resumed timestamp.
      hls = new Hls({ startPosition: startSeconds, maxBufferLength: 30, backBufferLength: 60 });
      hls.loadSource(created.url); hls.attachMedia(player);
      const recover = createHlsRecovery(hls, () => void fallback());
      hls.on(Hls.Events.ERROR, (_event, data) => { if (ticket === generation) recover(data); });
    } else {
      player.src = created.url;
    }
    void subtitles.select(created, Number($('subtitle').value));
    if ((created.mode === 'DirectPlay' || !Hls.isSupported()) && startSeconds > 0) {
      player.addEventListener('loadedmetadata', () => { player.currentTime = startSeconds; }, { once: true });
    }
    clearInterval(heartbeat);
    heartbeat = setInterval(() => {
      if (session) api(`/sessions/${session.sessionId}/heartbeat`, { method: 'POST' }).catch(error => message(error.message));
    }, 25000);
    if (old && old.sessionId !== created.sessionId) await api(`/sessions/${old.sessionId}`, { method: 'DELETE' }).catch(() => {});
    if (!remainPaused) player.play().catch(() => message('媒体已准备好，点击播放即可。'));
  } catch (error) { seekState.reset(); osd.update(); message(`无法播放：${error.message}`); }
  finally {
    switching = false; $('choose').disabled = false;
    if (pendingSeek !== undefined && session) { const target = pendingSeek; pendingSeek = undefined; void seekTo(target); }
  }
}

function tracks(current) {
  for (const [id, type, defaultText, selected] of [
    ['audio', 'Audio', '默认音轨', current.audioIndex],
    ['subtitle', 'Subtitle', '关闭字幕', current.subtitleIndex]
  ]) {
    const list = $(id); list.replaceChildren(new Option(defaultText, id === 'audio' ? '' : '-1'));
    for (const t of current.tracks.filter(t => t.type === type)) {
      const option = new Option(t.displayTitle || `${t.codec} ${t.language || ''}`, String(t.index));
      option.disabled = type === 'Subtitle' && !t.isTextSubtitleStream;
      list.add(option);
    }
    if (selected != null) list.value = String(selected);
  }
}

async function fallback() {
  if (!session || switching) return;
  if (attempts >= 2) { message('当前媒体播放失败，已停止自动回退。'); await stop(); return; }
  attempts++;
  await play(position(), true);
}
player.addEventListener('error', () => void fallback());
// Ignore old stream timeupdate/emptied events until the replacement actually plays.
for (const event of ['playing', 'seeked']) player.addEventListener(event, () => {
  if (!switching && pendingSeek === undefined) seekState.settle(actualPosition());
  osd.update();
});
player.addEventListener('timeupdate', () => {
  if (!session) return;
  if (!switching && pendingSeek === undefined && player.readyState >= 3 && !player.seeking && !player.paused) seekState.settle(actualPosition());
  osd.update();
  if (Date.now() - lastProgress < 5000) return;
  lastProgress = Date.now();
  void saveProgress();
});
player.addEventListener('pause', () => void saveProgress());
player.addEventListener('ended', () => void saveProgress());
$('stop').onclick = () => void stop().then(() => message('已停止播放。'));
for (const id of ['audio', 'subtitle', 'quality']) $(id).onchange = () => { attempts = 0; void play(position()); };
$('seek').onclick = () => void seekTo(Number($('seek-time').value));
$('choose').onclick = async () => {
  try {
    if (!customElements.get('lzc-file-picker')) await import('@lazycatcloud/lzc-file-pickers');
  } catch {
    message('无法加载懒猫文件选择器，请刷新重试。');
    return;
  }
  const picker = document.createElement('lzc-file-picker');
  activePicker = picker;
  Object.assign(picker, { type: 'file', accept: 'video/*,audio/*', multiple: false, choiceFileOnly: true, isModal: false, title: '选择音视频文件' });
  picker.addEventListener('close', () => { $('picker-dialog').close(); $('picker-host').replaceChildren(); });
  picker.addEventListener('submit', async event => {
    let file;
    try { file = normalizeSelection(event.detail); } catch (error) { message(error.message); return; }
    $('picker-dialog').close();
    $('picker-host').replaceChildren();
    await stop();
    selection = file;
    $('audio').replaceChildren(new Option('默认音轨', ''));
    $('subtitle').replaceChildren(new Option('关闭字幕', '-1'));
    attempts = 0;
    let saved = Number(localStorage.getItem(progressKey()) || 0);
    try { saved = (await api('/progress/resolve', { method: 'POST', body: JSON.stringify(selection) })).positionSeconds; }
    catch { /* Local progress remains available if the progress service is temporarily unavailable. */ }
    await play(Number.isFinite(saved) ? saved : 0);
  });
  $('picker-host').replaceChildren(picker); $('picker-dialog').showModal();
};
window.addEventListener('pagehide', () => {
  // Let the heartbeat timeout reclaim the session after progress has been delivered.
  void saveProgress(true);
});
api('/me').then(me => { user = me.user; $('user').textContent = user; return api('/capabilities'); })
  .then(() => { $('choose').disabled = false; message('选择懒猫网盘中的文件开始播放。'); })
  .catch(error => message(error.message));

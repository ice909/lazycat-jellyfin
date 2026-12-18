import Hls from 'hls.js';
import buildDeviceProfile from './upstream/browserDeviceProfile.js';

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
  if (!response.ok) throw new Error(body?.code || `请求失败 ${response.status}`);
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

function position() { return offset + (Number.isFinite(player.currentTime) ? player.currentTime : 0); }
function progressKey() { return `playback:${user}:${selection?.realPath || selection?.filename}`; }

async function stop() {
  generation++;
  clearInterval(heartbeat);
  hls?.destroy(); hls = null;
  player.pause();
  player.removeAttribute('src'); player.load();
  const old = session; session = null;
  if (old) await api(`/sessions/${old.sessionId}`, { method: 'DELETE' }).catch(() => {});
}

async function play(startSeconds = 0, retry = false) {
  if (!selection || switching) return;
  switching = true;
  const old = session;
  const ticket = ++generation;
  $('choose').disabled = true;
  message('正在探测媒体并选择播放方式…');
  try {
    const created = await api('/sessions', {
      method: 'POST',
      body: JSON.stringify({
        file: selection, deviceProfile: profile(), startSeconds,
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
    session = created;
    offset = created.mode === 'DirectPlay' ? 0 : startSeconds;
    $('title').textContent = created.name;
    message(`${({ DirectPlay: '直接播放', Remux: '重封装', AudioTranscode: '音频转码', VideoTranscode: '视频转码' })[created.mode]} · ${created.reasons}`);
    tracks(created);
    for (const track of player.querySelectorAll('track')) track.remove();
    if (created.subtitleIndex >= 0) {
      const track = document.createElement('track');
      track.kind = 'subtitles'; track.label = '字幕'; track.default = true;
      track.src = `/api/playback/sessions/${created.sessionId}/subtitles/${created.subtitleIndex}.vtt`;
      player.append(track);
    }
    if (created.mode !== 'DirectPlay' && Hls.isSupported()) {
      hls = new Hls();
      hls.loadSource(created.url); hls.attachMedia(player);
      hls.on(Hls.Events.ERROR, (_event, data) => { if (data.fatal && ticket === generation) void fallback(); });
    } else {
      player.src = created.url;
    }
    if (created.mode === 'DirectPlay' && startSeconds > 0) {
      player.addEventListener('loadedmetadata', () => { player.currentTime = startSeconds; }, { once: true });
    }
    clearInterval(heartbeat);
    heartbeat = setInterval(() => {
      if (session) api(`/sessions/${session.sessionId}/heartbeat`, { method: 'POST' }).catch(error => message(error.message));
    }, 25000);
    if (old) await api(`/sessions/${old.sessionId}`, { method: 'DELETE' }).catch(() => {});
    player.play().catch(() => message('媒体已准备好，点击播放即可。'));
  } catch (error) { message(`无法播放：${error.message}`); }
  finally { switching = false; $('choose').disabled = false; }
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
player.addEventListener('timeupdate', () => {
  if (!session || Date.now() - lastProgress < 5000) return;
  lastProgress = Date.now();
  localStorage.setItem(progressKey(), String(position()));
});
$('stop').onclick = () => void stop().then(() => message('已停止播放。'));
for (const id of ['audio', 'subtitle', 'quality']) $(id).onchange = () => { attempts = 0; void play(position()); };
$('seek').onclick = () => { const value = Number($('seek-time').value); if (value >= 0 && session) void play(value); };
$('choose').onclick = async () => {
  try {
    await import('@lazycatcloud/lzc-file-pickers');
  } catch {
    message('无法加载懒猫文件选择器，请刷新重试。');
    return;
  }
  const picker = document.createElement('lzc-file-picker');
  Object.assign(picker, { type: 'file', accept: 'video/*,audio/*', multiple: false, choiceFileOnly: true, isModal: false, title: '选择音视频文件' });
  picker.addEventListener('close', () => { $('picker-dialog').close(); $('picker-host').replaceChildren(); });
  picker.addEventListener('submit', async event => {
    let files = event.detail?.[0];
    if (typeof files === 'string') { try { files = JSON.parse(files); } catch { message('文件选择结果格式不正确。'); return; } }
    const file = Array.isArray(files) ? files[0] : files;
    if (!file || typeof file.filename !== 'string' || file.type === 'directory') { message('请选择音视频文件。'); return; }
    $('picker-dialog').close();
    $('picker-host').replaceChildren();
    await stop();
    selection = { filename: file.filename, realPath: file.realPath, owner: file.owner, webdavUrl: file.webdavUrl };
    $('audio').replaceChildren(new Option('默认音轨', ''));
    $('subtitle').replaceChildren(new Option('关闭字幕', '-1'));
    attempts = 0;
    const saved = Number(localStorage.getItem(progressKey()) || 0);
    await play(Number.isFinite(saved) ? saved : 0);
  });
  $('picker-host').replaceChildren(picker); $('picker-dialog').showModal();
};
window.addEventListener('pagehide', () => {
  if (session) fetch(`/api/playback/sessions/${session.sessionId}`, { method: 'DELETE', keepalive: true });
});
api('/me').then(me => { user = me.user; $('user').textContent = user; return api('/capabilities'); })
  .then(() => { $('choose').disabled = false; message('选择懒猫网盘中的文件开始播放。'); })
  .catch(error => message(error.message));

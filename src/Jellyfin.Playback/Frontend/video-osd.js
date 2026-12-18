import template from './upstream/video-osd.html';

// Host adapter for Jellyfin Web's OSD template. Media library/account actions remain hidden.
export function mountVideoOsd({ player, container, getSession, getPosition, seek, settings }) {
  const labels = { Rewind: '后退 10 秒', FastForward: '前进 10 秒', Subtitles: '字幕', Audio: '音轨', Settings: '播放设置', Mute: '静音', Fullscreen: '全屏', PictureInPicture: '画中画' };
  const host = document.createElement('div');
  host.innerHTML = template.replace(/${(w+)}/g, (_match, key) => labels[key] || key);
  const view = host.firstElementChild;
  container.append(view);
  const $ = selector => view.querySelector(selector);
  for (const [selector, icon] of Object.entries({ '.btnRewind': 'replay_10', '.btnFastForward': 'forward_10', '.btnSubtitles': 'closed_caption', '.btnAudio': 'audiotrack', '.btnVideoOsdSettings': 'settings', '.btnFullscreen': 'fullscreen', '.btnPip': 'picture_in_picture_alt' })) {
    $(selector).querySelector('span').textContent = icon;
  }
  const timeline = $('.osdPositionSlider');
  timeline.id = 'timeline'; timeline.disabled = true; timeline.max = '0'; timeline.step = '0.1';
  $('.osdPositionText').id = 'position-text';
  $('.osdDurationText').id = 'duration-text';
  let dragging = false;
  let idle;
  const time = value => {
    const total = Math.max(0, Math.floor(value || 0));
    return total >= 3600 ? `${Math.floor(total / 3600)}:${String(Math.floor(total / 60 % 60)).padStart(2, '0')}:${String(total % 60).padStart(2, '0')}` : `${Math.floor(total / 60)}:${String(total % 60).padStart(2, '0')}`;
  };
  const show = () => {
    clearTimeout(idle); container.classList.remove('osd-hidden');
    if (!player.paused) idle = setTimeout(() => {
      if (!dragging && !view.contains(document.activeElement) && !settings.open) container.classList.add('osd-hidden');
    }, 3000);
  };
  const update = () => {
    const session = getSession();
    timeline.disabled = !session;
    timeline.max = String(session?.durationSeconds || 0);
    if (!dragging) { timeline.value = String(getPosition()); $('.osdPositionText').textContent = time(getPosition()); }
    $('.osdDurationText').textContent = time(session?.durationSeconds);
    $('.osdTitle').textContent = session?.name || '选择媒体文件开始播放';
    $('.btnPause span').textContent = player.paused ? 'play_arrow' : 'pause';
    $('.btnPause').setAttribute('aria-label', player.paused ? '播放' : '暂停');
    $('.buttonMute span').textContent = player.muted || !player.volume ? 'volume_off' : 'volume_up';
    $('.osdVolumeSlider').value = String(player.muted ? 0 : player.volume * 100);
  };
  timeline.addEventListener('input', () => { dragging = true; $('.osdPositionText').textContent = time(Number(timeline.value)); show(); });
  timeline.addEventListener('change', () => { dragging = false; void seek(Number(timeline.value)); });
  const toggle = () => { if (getSession()) player.paused ? player.play().catch(() => {}) : player.pause(); show(); };
  $('.btnPause').onclick = toggle;
  player.onclick = toggle;
  $('.btnRewind').onclick = () => void seek(getPosition() - 10);
  $('.btnFastForward').onclick = () => void seek(getPosition() + 10);
  $('.buttonMute').onclick = () => { player.muted = !player.muted; };
  $('.osdVolumeSlider').oninput = event => { player.volume = Number(event.target.value) / 100; player.muted = false; };
  for (const selector of ['.btnSubtitles', '.btnAudio', '.btnVideoOsdSettings']) {
    $(selector).classList.remove('hide');
    $(selector).onclick = () => { settings.showModal(); show(); };
  }
  $('.btnFullscreen').classList.remove('hide');
  $('.btnFullscreen').onclick = () => {
    if (document.fullscreenElement) void document.exitFullscreen();
    else if (container.requestFullscreen) void container.requestFullscreen();
    else player.webkitEnterFullscreen?.();
  };
  if (document.pictureInPictureEnabled) {
    $('.btnPip').classList.remove('hide');
    $('.btnPip').onclick = () => void (document.pictureInPictureElement ? document.exitPictureInPicture() : player.requestPictureInPicture()).catch(() => {});
  }
  container.tabIndex = 0;
  container.addEventListener('keydown', event => {
    if (['INPUT', 'SELECT', 'BUTTON'].includes(event.target.tagName)) return;
    const key = event.key.toLowerCase();
    if ([' ', 'k', 'arrowleft', 'arrowright', 'j', 'l', 'm', 'f'].includes(key)) event.preventDefault();
    if (key === ' ' || key === 'k') toggle();
    if (key === 'arrowleft' || key === 'j') void seek(getPosition() - 10);
    if (key === 'arrowright' || key === 'l') void seek(getPosition() + 10);
    if (key === 'm') player.muted = !player.muted;
    if (key === 'f') $('.btnFullscreen').click();
    show();
  });
  for (const event of ['timeupdate', 'loadedmetadata', 'play', 'pause', 'volumechange', 'emptied']) player.addEventListener(event, () => { update(); if (event === 'pause' || event === 'play') show(); });
  container.addEventListener('pointermove', show);
  container.addEventListener('focusin', show);
  container.addEventListener('pointerdown', show);
  update();
  return { update, show };
}

// Usage: node video-osd.browser.mjs /path/to/playwright/index.mjs [development-service-url]
import assert from 'node:assert/strict';
import { pathToFileURL } from 'node:url';
const { chromium } = await import(pathToFileURL(process.argv[2]));
const browser = await chromium.launch({
  headless: true,
  executablePath: process.env.CHROMIUM_PATH || undefined,
  args: ['--no-sandbox']
});
try {
  const page = await browser.newPage({ viewport: { width: 1280, height: 1000 } });
  const errors = [];
  const requests = [];
  const seeks = [];
  page.on('pageerror', error => errors.push(error.message));
  // FilePicker needs platform gRPC. Substitute only its selection event for this local UI test.
  await page.addInitScript(() => customElements.define('lzc-file-picker', class extends HTMLElement {}));
  await page.route('**/api/playback/sessions', async route => {
    const request = route.request().postDataJSON();
    requests.push(request);
    if (requests.length > 1) await new Promise(resolve => setTimeout(resolve, 500));
    await route.fulfill({ json: { sessionId: `mock-${requests.length}`, name: 'Full movie', durationSeconds: 6975, startSeconds: request.startSeconds, mode: 'VideoTranscode', reasons: 'VideoCodecNotSupported', url: '/mock.m3u8', tracks: [{index:1,type:'Audio',displayTitle:'日语 DTS'},{index:2,type:'Audio',displayTitle:'国语 AAC'},{index:3,type:'Subtitle',displayTitle:'中文 SRT',isTextSubtitleStream:true}], audioIndex:request.audioStreamIndex ?? 1, subtitleIndex:request.subtitleStreamIndex ?? -1 } });
  });
  await page.route('**/api/playback/progress/resolve', route => route.fulfill({ json: { positionSeconds: 1191 } }));
  await page.route('**/api/playback/sessions/*/subtitles/*.vtt', route => route.fulfill({ contentType: 'text/vtt', body: 'WEBVTT\n\n00:00:00.000 --> 00:00:10.000\n字幕回归测试\n\n' }));
  await page.route('**/api/playback/sessions/*/seek', async route => {
    const request = route.request().postDataJSON();
    seeks.push(request);
    await new Promise(resolve => setTimeout(resolve, 500));
    await route.fulfill({ json: { sessionId: 'mock-1', name: 'Full movie', durationSeconds: 6975, startSeconds: request.positionSeconds, mode: 'VideoTranscode', reasons: 'VideoCodecNotSupported', url: '/mock.m3u8', tracks: [{index:1,type:'Audio',displayTitle:'日语 DTS'},{index:2,type:'Audio',displayTitle:'国语 AAC'},{index:3,type:'Subtitle',displayTitle:'中文 SRT',isTextSubtitleStream:true}], audioIndex:1, subtitleIndex:-1 } });
  });
  await page.route('**/mock.m3u8', route => route.fulfill({ contentType: 'application/vnd.apple.mpegurl', body: '#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:0\n' }));
  await page.goto(process.argv[3] || 'http://127.0.0.1:18098');
  await page.waitForFunction(() => !document.querySelector('#choose').disabled);
  await page.click('#choose');
  await page.evaluate(() => document.querySelector('lzc-file-picker').dispatchEvent(new CustomEvent('submit', { detail: [[{ filename: 'sample.mp4' }]] })));
  await page.waitForFunction(() => document.querySelector('.osdPositionText').textContent === '19:51');
  assert.equal(await page.locator('.osdDurationText').textContent(), '1:56:15');
  assert.equal(await page.locator('video').getAttribute('controls'), null);
  assert.equal(await page.locator('.osdPositionSlider').count(), 1);
  await page.click('.btnFastForward');
  await page.waitForFunction(() => document.querySelector('.osdPositionText').textContent === '20:01');
  await page.evaluate(() => { const video = document.querySelector('video'); video.dispatchEvent(new Event('timeupdate')); video.dispatchEvent(new Event('emptied')); });
  assert.equal(await page.locator('.osdPositionText').textContent(), '20:01');
  await page.click('.btnFastForward');
  await page.waitForFunction(() => document.querySelector('.osdPositionText').textContent === '20:11');
  await page.waitForTimeout(1200);
  assert.equal(seeks.at(-1).positionSeconds, 1211);
  assert.equal(requests.length, 1);
  assert.equal(await page.locator('.osdPositionText').textContent(), '20:11');
  await page.locator('#timeline').evaluate(element => { element.value = '3600'; element.dispatchEvent(new Event('input')); element.dispatchEvent(new Event('change')); });
  await page.waitForFunction(() => document.querySelector('.osdPositionText').textContent === '1:00:00');
  await page.waitForTimeout(250);
  assert.equal(seeks.at(-1).positionSeconds, 3600);
  await page.waitForTimeout(650);
  await page.click('.btnVideoOsdSettings');
  await page.getByRole('menuitemradio', { name: /播放速度/ }).click();
  await page.getByRole('menuitemradio', { name: '1.5×', exact: true }).click();
  assert.equal(await page.locator('video').evaluate(element => element.playbackRate), 1.5);
  await page.click('.btnAudio');
  await page.getByRole('menuitemradio', { name: '国语 AAC', exact: true }).click();
  await page.waitForFunction(() => document.querySelector('#audio').value === '2');
  assert.equal(requests.at(-1).audioStreamIndex, 2);
  await page.waitForTimeout(650);
  await page.click('.btnSubtitles');
  await page.getByRole('menuitemradio', { name: '中文 SRT', exact: true }).click();
  await page.waitForFunction(() => document.querySelector('#subtitle').value === '3');
  assert.equal(requests.at(-1).subtitleStreamIndex, 3);
  await page.waitForTimeout(650);
  await page.waitForFunction(() => [...document.querySelector('video').textTracks].some(track => track.mode === 'showing' && track.cues?.length === 1));
  await page.click('.btnVideoOsdSettings');
  await page.getByRole('menuitemradio', { name: /画质/ }).click();
  await page.getByRole('menuitemradio', { name: '8 Mbps', exact: true }).click();
  await page.waitForFunction(() => document.querySelector('#quality').value === '8000000');
  assert.equal(requests.at(-1).maxBitrate, 8000000);
  assert.deepEqual(errors, []);
  console.log('Timeline, seek, separate audio/subtitle menus, speed and quality selection: passed');
} finally { await browser.close(); }

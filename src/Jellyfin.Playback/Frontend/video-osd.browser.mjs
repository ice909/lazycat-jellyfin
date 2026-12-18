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
  page.on('pageerror', error => errors.push(error.message));
  // FilePicker needs platform gRPC. Substitute only its selection event for this local UI test.
  await page.addInitScript(() => customElements.define('lzc-file-picker', class extends HTMLElement {}));
  await page.route('**/api/playback/sessions', async route => {
    const request = route.request().postDataJSON();
    requests.push(request);
    await route.fulfill({ json: { sessionId: `mock-${requests.length}`, name: 'Full movie', durationSeconds: 6975, startSeconds: request.startSeconds, mode: 'VideoTranscode', reasons: 'VideoCodecNotSupported', url: '/mock.m3u8', tracks: [], subtitleIndex: -1 } });
  });
  await page.route('**/api/playback/progress/resolve', route => route.fulfill({ json: { positionSeconds: 1191 } }));
  await page.route('**/mock.m3u8', route => route.fulfill({ contentType: 'application/vnd.apple.mpegurl', body: '#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:0\n' }));
  await page.goto(process.argv[3] || 'http://127.0.0.1:18098');
  await page.waitForFunction(() => !document.querySelector('#choose').disabled);
  await page.click('#choose');
  await page.evaluate(() => document.querySelector('lzc-file-picker').dispatchEvent(new CustomEvent('submit', { detail: [[{ filename: 'sample.mp4' }]] })));
  await page.waitForFunction(() => document.querySelector('.osdPositionText').textContent === '19:51');
  assert.equal(await page.locator('.osdDurationText').textContent(), '1:56:15');
  assert.equal(await page.locator('video').getAttribute('controls'), null);
  assert.equal(await page.locator('.osdPositionSlider').count(), 1);
  await page.locator('#timeline').evaluate(element => { element.value = '3600'; element.dispatchEvent(new Event('input')); element.dispatchEvent(new Event('change')); });
  await page.waitForFunction(() => document.querySelector('.osdPositionText').textContent === '1:00:00');
  assert.equal(requests.at(-1).startSeconds, 3600);
  await page.click('.btnVideoOsdSettings');
  assert.equal(await page.locator('#settings-dialog').evaluate(element => element.open), true);
  assert.deepEqual(errors, []);
  console.log('Single full-movie timeline, offset, seek restart, settings and no native controls: passed');
} finally { await browser.close(); }

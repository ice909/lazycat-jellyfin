import test from 'node:test';
import assert from 'node:assert/strict';
import { normalizeSelection, isPickerMessage } from './file-selection.js';

test('official event retains path, owner and URL without decoding them', () => {
  const file = { filename: '/中文%20movie.mkv', realPath: '/lzcapp/media/movie.mkv', owner: 'alice', webdavUrl: 'https://file.example/files/home/movie.mkv' };
  assert.deepEqual(normalizeSelection([[file]]), file);
  assert.deepEqual(normalizeSelection([JSON.stringify([file])]), file);
});
test('directories and malformed path fields are rejected', () => {
  assert.throws(() => normalizeSelection([[{ filename: '/folder', type: 'directory' }]]));
  assert.throws(() => normalizeSelection([[{ filename: '/movie', owner: {} }]]));
  assert.throws(() => normalizeSelection([]));
});
test('only the actual picker frame may deliver messages', () => {
  const contentWindow = {};
  const picker = { shadowRoot: { querySelector: () => ({ src: 'https://file.box.heiyu.space/#/filepicker2', contentWindow }) } };
  const event = { source: contentWindow, origin: 'https://file.box.heiyu.space', data: { type: 'submit', origin: 'https://player.box.heiyu.space' } };
  assert.equal(isPickerMessage(event, picker, event.data.origin), true);
  assert.equal(isPickerMessage({ ...event, source: {} }, picker, event.data.origin), false);
  assert.equal(isPickerMessage({ ...event, origin: 'https://attacker.example' }, picker, event.data.origin), false);
});

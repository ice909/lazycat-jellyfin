import test from 'node:test';
import assert from 'node:assert/strict';
import { SeekState, canSeekLocally } from './seek-state.js';

test('old time updates cannot rewind a requested target', () => {
  const state = new SeekState();
  state.request(120);
  assert.equal(state.position(100), 120);
  assert.equal(state.position(0), 120);
  state.settle(100);
  assert.equal(state.position(100), 120);
  state.settle(120.2);
  assert.equal(state.position(121), 121);
});
test('successive forward commands accumulate from pending position', () => {
  const state = new SeekState();
  state.request(state.position(100) + 10);
  state.request(state.position(100) + 10);
  assert.equal(state.position(100), 120);
});
test('local seek stays within available media ranges', () => {
  const ranges = { length: 1, start: () => 0, end: () => 32 };
  assert.equal(canSeekLocally(ranges, 20), true);
  assert.equal(canSeekLocally(ranges, -10), false);
  assert.equal(canSeekLocally(ranges, 90), false);
});

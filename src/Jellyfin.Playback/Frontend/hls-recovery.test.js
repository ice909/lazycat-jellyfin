import test from 'node:test';
import assert from 'node:assert/strict';
import { createHlsRecovery } from './hls-recovery.js';

function harness() {
  const calls = [];
  const recover = createHlsRecovery({ startLoad: () => calls.push('load'), recoverMediaError: () => calls.push('recover'), swapAudioCodec: () => calls.push('swap') }, () => calls.push('fallback'), () => 1000);
  return { calls, recover };
}
test('decoder recovery precedes audio swap and final fallback', () => {
  const { calls, recover } = harness();
  for (let i = 0; i < 3; i++) recover({ fatal: true, type: 'mediaError' });
  assert.deepEqual(calls, ['recover', 'swap', 'recover', 'fallback']);
});
test('transient network recovery is bounded and HTTP failures do not loop', () => {
  const { calls, recover } = harness();
  for (let i = 0; i < 3; i++) recover({ fatal: true, type: 'networkError' });
  recover({ fatal: true, type: 'networkError', response: { code: 403 } });
  assert.deepEqual(calls, ['load', 'load', 'fallback', 'fallback']);
});

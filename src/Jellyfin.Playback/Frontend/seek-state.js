// A requested position remains authoritative while an old stream is being replaced.
export class SeekState {
  target;
  request(seconds) { this.target = seconds; }
  position(actual) { return this.target ?? actual; }
  settle(actual) {
    if (this.target !== undefined && Math.abs(actual - this.target) < 1.5) this.target = undefined;
  }
  reset() { this.target = undefined; }
}

export function canSeekLocally(ranges, seconds) {
  for (let i = 0; i < ranges.length; i++) {
    if (seconds >= ranges.start(i) && seconds <= ranges.end(i) - 0.1) return true;
  }
  return false;
}

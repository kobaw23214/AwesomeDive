// VAD alone cannot tell a reflected voice from a second speaker. Learn an
// upper speech level only from turns that never overlap local playback.
// A jump to that level during an utterance can signal double talk even if
// Silero never returns to silence. This hint can only interrupt, not act.
export class NearSpeech {
  private voiceLevel = 0;
  private levels: number[] = [];
  private playing = false;
  private age = Infinity;
  private tail = 0;
  private overlap = false;
  private heard = false;
  private framesFromRise = 0;

  // Only exploratory previews start at the near-field onset. Endpoint
  // candidates and the final decode always retain the complete recording.
  preview(samples: Float32Array) {
    if (!this.heard) return samples;
    return samples.slice(Math.max(0, samples.length - (this.framesFromRise + 6) * 512));
  }
  private id = 0;
  private raised = 0;
  private peak = 0;
  private previous = 0;
  private earlier = 0;

  playback(active: boolean) {
    this.playing = active;
    this.age = 0;
    this.tail = active ? 0 : 24; // 768 ms including the browser's output buffer.
    if (this.id) this.overlap = true;
  }

  reset() {
    this.id = this.raised = this.peak = this.voiceLevel = 0;
    this.levels = [];
  }

  push(frame: Float32Array, probability: number, onset?: number, ended = false) {
    this.age++;
    if (this.tail) this.tail--;
    if (onset) {
      this.id = onset;
      this.heard = false;
      this.raised = this.peak = this.previous = this.earlier = 0;
      this.levels = [];
      this.overlap = this.playing || this.tail > 0;
    }
    if (!this.id) return;
    if (ended) {
      if (!this.overlap && this.levels.length >= 8) {
        const sorted = this.levels.sort((a, b) => a - b);
        const reference = sorted[Math.floor(sorted.length * 0.9)];
        this.voiceLevel = this.voiceLevel ? this.voiceLevel * 0.4 + reference * 0.6 : reference;
      }
      this.id = 0;
      this.levels = [];
      return;
    }
    if (this.heard) { this.framesFromRise++; return; }
    let sum = 0;
    for (let i = 0; i < frame.length; i++) sum += frame[i] ** 2;
    const level = Math.sqrt(sum / frame.length);
    if (!this.overlap) {
      if (probability >= 0.5) this.levels.push(level);
      return;
    }
    if (!this.voiceLevel) return;
    // Ignore the initial speaker attack. Require sustained near-field
    // speech louder than both the learned reference and preceding leakage.
    // Delay the leakage estimate by two frames. Otherwise the first weak
    // syllable of an interruption can raise the bar for the next syllable.
    this.peak = Math.max(this.peak * 0.97, this.earlier);
    this.earlier = this.previous;
    this.previous = level;
    if ((!this.playing || this.age >= 11) && probability >= 0.45 &&
        level >= Math.max(0.009, this.voiceLevel * 0.81, this.peak * 1.38)) {
      if (++this.raised >= 2) {
        this.framesFromRise = 0;
        this.heard = true;
        return this.id;
      }
    } else {
      this.raised = 0;
    }
  }
}

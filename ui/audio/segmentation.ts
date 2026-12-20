// Silero receives consecutive 32 ms frames at 16 kHz. Keep the untrimmed
// audio so that very short commands still include their initial consonant.
export type SpeechEvent =
  | { type: "speech"; id: number; level?: number }
  | { type: "partial" | "final"; id: number; samples: Float32Array; endpoint?: number };

// A local hint can change how long to wait. It cannot complete an utterance.
// At 32 ms per frame these are 384, 1152, 1408 and 1600 ms of quiet.
export type EndpointHint = "control" | "unfinished";
const maxSpokenFrames = 28 * 16000 / 512;
const onsetGuard = 3;
const tailFrames = { control: 12, ordinary: 36, clauses: 44, unfinished: 50 } as const;

export class SpeechSegments {
  private id = 0;
  private frames: Float32Array[] = [];
  private active = false;
  private next = 0;
  private voicedStart = 0;
  private quiet = 0;
  private endpoint?: number;
  private noiseFloor = 0;
  private gap = 0;
  private hint?: EndpointHint;
  private rising = false;
  private guardUntil = 0;

  // Decoding is asynchronous. Even within the same sentence, a hint
  // for the previous pause must not speed up or delay the next one.
  hintEndpoint(id: number, endpoint: number, hint: EndpointHint) {
    if (this.active && this.id === id && this.endpoint !== undefined && this.endpoint === endpoint &&
        (hint === "control" || hint === "unfinished")) this.hint = hint;
  }

  reset() {
    this.active = false;
    this.frames = [];
    this.quiet = this.gap = this.guardUntil = this.noiseFloor = 0;
    this.hint = undefined;
    this.rising = false;
    this.endpoint = undefined;
  }

  private level(frame: Float32Array) {
    let energy = 0;
    for (const sample of frame) energy += sample * sample;
    return Math.sqrt(energy / frame.length);
  }

  push(frame: Float32Array, speaking: boolean, probability?: number): SpeechEvent | undefined {
    if (frame.length !== 512) throw new Error("incomplete-audio");
    this.frames.push(frame);
    if (!this.active) {
      if (!speaking) {
        if (this.frames.length > 8) this.frames.shift();
        return;
      }
      this.active = true;
      this.voicedStart = this.frames.length;
      this.next = this.voicedStart + 7;
      const level = Math.max(...this.frames.slice(-4).map(f => this.level(f)));
      return { type: "speech", id: ++this.id, level };
    }
    const length = this.frames.length;
    const quietFrame = probability !== undefined && probability < 0.35;
    // Count through the last voiced frame, including internal pauses but
    // excluding pre-roll and the current quiet tail. Never split at the cap.
    const elapsed = length - this.voicedStart + 1;
    const voiced = probability === undefined ? speaking : !quietFrame;
    if ((voiced && elapsed > maxSpokenFrames) ||
        elapsed > maxSpokenFrames + tailFrames.unfinished + onsetGuard) throw new Error("speech-too-long");
    if (quietFrame) {
      this.quiet++;
      const level = this.level(frame);
      // Begin ASR during Silero's silence hold. The result stays provisional
      // until an independent final event for this exact endpoint.
      if (this.quiet === 3 && speaking && probability < 0.22) {
        this.endpoint = length;
        this.noiseFloor = level;
        return this.audio("partial");
      }
      // VAD needs two more frames to re-enter speech. A rise just before
      // the deadline must hold the boundary and invalidate any shortcut.
      const rising = probability >= 0.22 || this.quiet > 3 && level > Math.max(0.003, 2 * this.noiseFloor);
      if (rising) {
        if (!this.rising) this.guardUntil = length + onsetGuard;
        this.endpoint = undefined;
        this.hint = undefined;
      }
      this.rising = rising;
    } else {
      this.gap = Math.max(this.gap, this.quiet);
      this.quiet = this.guardUntil = this.noiseFloor = 0;
      this.rising = false;
      this.endpoint = undefined;
      this.hint = undefined;
    }
    if (!speaking) {
      const hold = this.hint ? tailFrames[this.hint] : this.gap >= 5 ? tailFrames.clauses : tailFrames.ordinary;
      // Isolated noise must not extend the tail indefinitely.
      const guard = length < this.guardUntil && this.quiet < hold + onsetGuard;
      if (probability !== undefined && (this.quiet < hold || guard)) return;
      const event = this.audio("final");
      this.reset();
      return event;
    }
    if (length < this.next || (probability !== undefined && probability < 0.35)) return;
    return this.audio("partial");
  }

  private audio(type: "partial" | "final"): SpeechEvent {
    // Bound cumulative work on long phrases. An endpoint preview also
    // counts so resuming mid-clause doesn't trigger back-to-back decodes.
    this.next = this.frames.length + Math.min(48, 15 + Math.floor(this.frames.length / 5));
    const samples = new Float32Array(this.frames.length * 512);
    this.frames.forEach((f, i) => samples.set(f, i * 512));
    return { type, id: this.id, samples, endpoint: this.endpoint };
  }
}

export interface CaptureCallbacks {
  recognize: (samples: Float32Array) => Promise<string>;
  onSpeech: (id: number, level?: number) => void;
  onPartial: (text: string, id: number, endpoint?: number) => void;
  onFinal: (text: string, id: number) => void;
  onError: (error: Error) => void;
}

// One decode at a time. Replace queued previews, and never let a stale
// "continue" finish after another interruption or a mute.
export function speechQueue(callbacks: CaptureCallbacks) {
  let active: number | undefined;
  let pending: Exclude<SpeechEvent, { type: "speech" }> | undefined;
  let decoding = false;
  let generation = 0;
  let ended = false;
  let candidate: { endpoint: number; text: string } | undefined;

  function reset() {
    generation++;
    active = undefined;
    pending = undefined;
    ended = false;
    candidate = undefined;
  }
  async function decode() {
    if (decoding) return;
    decoding = true;
    try {
      while (pending) {
        const { type, samples, id, endpoint } = pending;
        pending = undefined;
        // Only a matching final event can promote a provisional decode.
        // A queued final outranks any preview that hasn't started yet.
        const cached = type === "final" && endpoint && candidate?.endpoint === endpoint ? candidate.text : "";
        const epoch = generation;
        let text: string;
        try {
          text = cached || (await callbacks.recognize(samples)).trim();
        } catch (error) {
          if (epoch !== generation) continue;
          throw error;
        }
        if (epoch !== generation || active !== id) continue;
        if (type === "final") {
          reset();
          callbacks.onFinal(text, id);
        } else {
          candidate = endpoint && text ? { endpoint, text } : undefined;
          if (text && !ended) {
            if (endpoint) callbacks.onPartial(text, id, endpoint);
            else callbacks.onPartial(text, id);
          }
        }
      }
    } catch (error) {
      reset();
      callbacks.onError(error instanceof Error ? error : new Error("recognition-failed"));
    } finally {
      decoding = false;
    }
  }
  function push(event: SpeechEvent) {
    if (event.type === "speech") {
      reset();
      active = event.id;
      if (event.level === undefined) callbacks.onSpeech(event.id);
      else callbacks.onSpeech(event.id, event.level);
    } else if (active === event.id && !ended) {
      ended = event.type === "final";
      pending = event;
      void decode();
    }
  }
  return { push, reset };
}

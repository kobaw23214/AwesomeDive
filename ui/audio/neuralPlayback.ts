import { sentences, type PlaybackState } from "./playback";

export const voices = ["serena", "vivian", "uncle_fu", "dylan", "eric"] as const;
export const styles = ["natural", "warm", "bright", "calm"] as const;
export type Preset = { voice: typeof voices[number]; style: typeof styles[number]; rate: number };

const sampleRate = 24000;

// A standalone number or Latin label loses the language cues present in
// adjacent prose. Keep it with the words around it if they are already queued.
// Never delay a live first sentence or exceed the renderer's text budget.
type Phrase = {text: string; owner?: number; onAudible?: () => void};
function nextSentence(queue: Phrase[]) {
  const first = queue.shift()!;
  let text = first.text;
  const fragment = (s: string) => s.length <= 48 && /^[\p{Script=Latin}\d\p{P}\p{S}\s]+$/u.test(s);
  while (queue.length && queue[0].owner === first.owner && text.length + queue[0].text.length + 1 <= 112) {
    const next = queue[0].text;
    if (!(fragment(text) && /\p{Script=Han}/u.test(next) || fragment(next) && /\p{Script=Han}/u.test(text))) break;
    text += " " + queue.shift()!.text;
  }
  return { text, onAudible: first.onAudible };
}

// Pass the first decodable sample straight through. Keep only the last
// byte of a split PCM16-LE sample between adjacent packets.
export async function* pcmFrames(body: ReadableStream<Uint8Array>, signal: AbortSignal) {
  const reader = body.getReader();
  const abort = () => { void reader.cancel().catch(() => {}); };
  signal.addEventListener("abort", abort, { once: true });
  let pending = new Uint8Array(0);
  let received = false;
  try {
    for (;;) {
      signal.throwIfAborted();
      const { value, done } = await reader.read();
      signal.throwIfAborted();
      if (value?.length) {
        const joined = new Uint8Array(pending.byteLength + value.byteLength);
        joined.set(pending);
        joined.set(value, pending.length);
        pending = joined;
      }
      if (done && (pending.length % 2 || (!received && !pending.length))) throw new Error("incomplete-speech");
      if (pending.length >= 2) {
        const n = Math.floor(pending.length / 2);
        const buf = new DataView(pending.buffer);
        const samples = new Float32Array(n);
        for (let i = 0; i < n; i++) samples[i] = buf.getInt16(i * 2, true) / 32768;
        pending = pending.slice(n * 2);
        received = true;
        yield samples;
      }
      if (done) return;
    }
  } finally {
    signal.removeEventListener("abort", abort);
    abort();
    reader.releaseLock();
  }
}

// All clips are presented on one hardware timeline. Insert a small initial
// lead and adapt it to observed jitter. Never pad adjacent packets, alter
// pitch or speed, or mistake silence inside the original PCM for a stall.
export class Playout {
  private lead = .028;
  private end = 0;

  reset() { this.end = 0; }

  schedule(now: number, duration: number) {
    const previous = this.end;
    const starved = previous > 0 && previous < now;
    if (starved) {
      // Millisecond-scale jitter can be absorbed on the next burst. Adding
      // seconds after a GPU stall cannot make slower-than-real-time PCM keep up.
      this.lead = Math.min(.145, Math.max(this.lead * 1.25, now - previous + .018));
    }
    const at = !previous ? now + this.lead
      : starved ? now + (now - previous > .25 ? .018 : this.lead)
      : previous;
    if (previous && previous - now > .16) this.lead = Math.max(.020, this.lead * .90);
    this.end = at + duration;
    return { at, until: this.end, gap: starved ? (at - previous) * 1000 : 0 };
  }

  // A new sentence can arrive as soon as the preceding one is enqueued.
  get scheduledThrough() { return this.end; }
}

// Translate a Web Audio time to the browser's performance timeline. Prefer
// the output timestamp over the rendering clock, which runs ahead of sound.
export function presentation(ctx: AudioContext, seconds: number) {
  const now = performance.now();
  const stamp = ctx.getOutputTimestamp?.();
  if (stamp?.performanceTime && stamp.contextTime !== undefined &&
      now - stamp.performanceTime >= -10 && now - stamp.performanceTime < 500 && Math.abs(ctx.currentTime - stamp.contextTime) < 1) {
    return stamp.performanceTime + (seconds - stamp.contextTime) * 1000;
  }
  return now + (seconds - ctx.currentTime + (ctx.baseLatency || 0) + (ctx.outputLatency || 0)) * 1000;
}

export type Timing = (event: "audio" | "finish" | "underrun" | "stream" | "buffered", value: number) => void;

// A short scheduling lead can absorb IPC jitter, but cannot fix sustained
// inference slower than real time. Decide per phrase, using the first packet
// (including prefill) plus observed delivery of earlier packets. If the
// renderer clearly falls behind, keep receiving in the background and play
// one uninterrupted phrase. Only this phrase is held; there is no audio cache.
export class Delivery {
  private slow = false;
  async *phrase(body: ReadableStream<Uint8Array> & {fromApi?: () => boolean}, signal: AbortSignal, requested: number, timing?: Timing) {
    const held: Float32Array[] = [];
    let start: number | undefined;
    let buffered = false;
    let total = 0;
    for await (const samples of pcmFrames(body, signal)) {
      const now = performance.now();
      if (start === undefined) {
        start = now;
        const latency = now - requested;
        const firstLength = samples.length * 1000 / sampleRate;
        // Recover on a sufficiently fast next phrase, even after a cold load.
        // A TLS record can be a tiny fragment of the first inference block.
        // For a remote stream, only buffer after observing actual starvation.
        buffered = (!body.fromApi?.() || this.slow)
          && latency > Math.max(250, firstLength * (this.slow ? .88 : 1.35));
        timing?.(buffered ? "buffered" : "stream", now);
      } else if (now - start > 120 && total >= sampleRate * .06) {
        // The first block is already available. Compare subsequent wait time
        // with the amount that could have played while waiting.
        this.slow = now - start > total * 1000 / sampleRate;
      }
      total += samples.length;
      if (buffered) held.push(samples);
      else yield samples;
    }
    signal.throwIfAborted();
    if (held.length) {
      const phrase = new Float32Array(total);
      let offset = 0;
      for (const samples of held) {
        phrase.set(samples, offset);
        offset += samples.length;
      }
      yield phrase;
    }
  }
}

export function createNeuralPlayback(
  onState: (value: PlaybackState) => void, onChunk: (text: string) => void,
  preset: Preset, render: (text: string, preset: Preset, signal: AbortSignal) => Promise<ReadableStream<Uint8Array>>,
  timing?: Timing,
) {
  // A reply can schedule multiple synthesis requests. Never let a later settings edit
  // affect the next packet of the same reply. The renderer owns time stretch.
  const settings = Object.freeze({ ...preset });
  let context: AudioContext | undefined;
  let closed = false;
  let active: AbortController | undefined;
  const sources = new Set<AudioBufferSourceNode>();
  const marks = new Set<ReturnType<typeof setTimeout>>();
  let state: PlaybackState = "ready";
  function report(value: PlaybackState) {
    state = value;
    if (!closed) onState(value);
  }
  let queue: Phrase[] = [];
  let pumping = false;
  const clock = new Playout();
  const delivery = new Delivery();
  let sounded = false;
  let delivered = 0;
  function cancel() {
    queue = [];
    pumping = false;
    clock.reset();
    const request = active;
    active = undefined;
    request?.abort();
    for (const timer of marks) clearTimeout(timer);
    marks.clear();
    for (const source of sources) {
      source.onended = null;
      try { source.stop(); } catch { /* already ended */ }
      source.disconnect();
    }
    sources.clear();
  }
  function interrupt() {
    cancel();
    if (state === "talking" || state === "loading") report("ready");
  }
  function ensureContext() {
    context ??= new AudioContext({ latencyHint: "interactive" });
    return context;
  }
  function when(request: AbortController, time: number, fn: () => void) {
    const remaining = time - performance.now();
    if (remaining <= 0) {
      if (active === request) fn();
      return;
    }
    const timer = setTimeout(() => {
      marks.delete(timer);
      if (active === request) fn();
    }, Math.ceil(remaining));
    marks.add(timer);
  }

  async function play(request: AbortController) {
    const ctx = ensureContext();
    const { signal } = request;

    const complete = () => {
      if (!pumping && !sources.size && active === request) {
        active = undefined;
        if (sounded) timing?.("finish", delivered);
        report(sounded ? "ready" : "error");
      }
    };
    if (ctx.state !== "running") {
      let timer: ReturnType<typeof setTimeout> | undefined;
      try {
        await Promise.race([ctx.resume(), new Promise((_, reject) => {
          timer = setTimeout(() => reject(new Error("audio-locked")), 4000);
        })]);
      } finally { clearTimeout(timer); }
    }
    // Synchronous appends from one text delta share one microtask.
    await Promise.resolve();
    signal.throwIfAborted();
    while (queue.length) {
      const { text, onAudible } = nextSentence(queue);
      signal.throwIfAborted();
      const requested = performance.now();
      const body = await render(text, settings, signal);
      let first = true;
      for await (const samples of delivery.phrase(body, signal, requested, timing)) {
        signal.throwIfAborted();
        const buffer = ctx.createBuffer(1, samples.length, sampleRate);
        buffer.getChannelData(0).set(samples);
        const source = ctx.createBufferSource();
        source.buffer = buffer;
        source.connect(ctx.destination);
        sources.add(source);
        const {at, gap} = clock.schedule(ctx.currentTime, buffer.duration);
        const start = presentation(ctx, at);
        const end = start + buffer.duration * 1000;
        source.onended = () => {
          source.disconnect();
          // The end callback can run before output latency has drained.
          // Only the final source of a completed request is a finish event.
          when(request, end, () => {
            sources.delete(source);
            delivered = Math.max(delivered, end);
            if (!sources.size && pumping && state === "talking") report("loading");
            complete();
          });
        };
        source.start(at);
        if (gap > 0 && sounded) timing?.("underrun", gap);
        if (first || gap > 0 || !sounded || state !== "talking") {
          // Match the renderer's -60 dBFS threshold. A leading block can
          // contain just silence; it has a duration but is not a first sound.
          const index = samples.findIndex(v => Math.abs(v) >= .001);
          if (index >= 0) {
            const audible = start + 1000 * index / sampleRate;
            const notify = first;
            first = false;
            when(request, audible, () => {
              if (!sounded) { sounded = true; timing?.("audio", audible); }
              if (state !== "talking") report("talking");
              if (active === request && notify) {
                onChunk(text);
                onAudible?.();
              }
            });
          }
        }
      }
      signal.throwIfAborted();
      // Bound scheduled audio even on very long replies. Do not issue a
      // chain of requests for text the user may never want to hear.
      const next = clock.scheduledThrough;
      if (next - ctx.currentTime > 9) {
        await new Promise<void>(resolve => {
          const done = () => {
            clearTimeout(timer);
            signal.removeEventListener("abort", done);
            resolve();
          };
          const timer = setTimeout(done, (next - ctx.currentTime - 9) * 1000);
          signal.addEventListener("abort", done, { once: true });
        });
      }
    }
    signal.throwIfAborted();
    pumping = false;
    complete();
  }
  function append(text: string, preview = false, owner?: number, onAudible?: () => void) {
    if (closed || state === "unavailable") return;
    queue.push(...(preview ? [text] : sentences(text)).map(text => ({ text, owner, onAudible })));
    if (pumping || !queue.length) return;
    if (!active) {
      clock.reset();
      sounded = false;
      delivered = 0;
    }
    const request = active ??= new AbortController();
    pumping = true;
    if (state !== "talking") report("loading");
    if (active !== request || closed) return;
    void play(request).catch(() => {
      if (active !== request) return;
      cancel();
      report("error");
    });
  }
  report(typeof AudioContext === "function" ? "ready" : "unavailable");
  return {
    append,
    unlock() { if (state !== "unavailable") void ensureContext().resume().catch(() => {}); },
    say(text: string, preview = false) {
      cancel();
      append(text, preview);
    },
    interrupt,
    close() {
      closed = true;
      cancel();
      void context?.close().catch(() => {});
      context = undefined;
    },
  };
}

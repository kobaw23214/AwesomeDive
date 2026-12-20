import { describe, expect, it, vi } from "vitest";
import { SpeechSegments, speechQueue } from "./segmentation";

const frame = (value = 0) => new Float32Array(512).fill(value);

describe("voice boundaries", () => {
  it("keeps 256 ms of pre-roll, including a short single-syllable command", () => {
    const s = new SpeechSegments();
    for (let i = 1; i <= 30; i++) expect(s.push(frame(i), false)).toBeUndefined();
    expect(s.push(frame(31), true)).toEqual({ type: "speech", id: 1, level: 31 });
    const end = s.push(frame(32), false);
    expect(end?.type).toBe("final");
    if (end?.type !== "final") throw new Error();
    expect(end.samples.length).toBe(512 * 10);
    expect(end.samples[0]).toBe(23);
    expect(end.samples[end.samples.length - 1]).toBe(32);
    for (let i = 0; i < 60; i++) expect(s.push(frame(), false)).toBeUndefined();
    expect(s.push(frame(), true)).toEqual({ type: "speech", id: 2, level: 0 });
  });

  it("produces cumulative previews but only one final for an extended utterance", () => {
    const s = new SpeechSegments();
    let length = 0;
    let previews = 0;
    expect(s.push(frame(), true)).toEqual({ type: "speech", id: 1, level: 0 });
    for (let i = 1; i < 540; i++) {
      const event = s.push(frame(), true);
      if (!event) continue;
      if (event.type !== "partial") throw new Error("premature command");
      expect(event.samples.length).toBeGreaterThan(length);
      length = event.samples.length;
      previews++;
    }
    expect(previews).toBeGreaterThan(10);
    expect(s.push(frame(), false)).toMatchObject({ type: "final", id: 1 });
    expect(s.push(frame(), false)).toBeUndefined();
  });

  it("exposes the maximum RMS of the most recent four frames only", () => {
    const s = new SpeechSegments();
    s.push(frame(1), false);
    const spike = frame();
    spike.fill(0.5, 0, 128);
    s.push(spike, false);
    s.push(frame(0.125), false);
    s.push(frame(0.0625), false);
    expect(s.push(frame(0.125), true)).toEqual({ type: "speech", id: 1, level: 0.25 });
  });

  it("keeps the first preview quick and probes a quiet tail only once", () => {
    const s = new SpeechSegments();
    s.push(frame(1), true, 1);
    for (let i = 0; i < 6; i++) expect(s.push(frame(1), true, 1)).toBeUndefined();
    expect(s.push(frame(1), true, 1)?.type).toBe("partial");
    for (let i = 0; i < 10; i++) s.push(frame(1), true, 1);
    for (let i = 0; i < 10; i++) {
      const event = s.push(frame(), true, 0.02);
      if (i === 2) expect(event).toMatchObject({type: "partial", endpoint: 21});
      else expect(event).toBeUndefined();
    }
    expect(s.push(frame(2), true, 1)).toBeUndefined();
    const end = s.push(frame(), false);
    if (end?.type !== "final") throw new Error();
    expect(end.endpoint).toBeUndefined();
    expect(end.samples.length).toBe(512 * 30);
    expect(end.samples[28 * 512]).toBe(2);
  });

  it.each([[16, 36], [40, 36], [80, 36]])("extends the quiet tail for %i frames of speech to %i frames", (len, hold) => {
    const s = new SpeechSegments();
    for (let i = 0; i < len; ++i) s.push(frame(1), true, 0.99);
    for (let i = 1; i < hold; ++i) expect(s.push(frame(), i <= 10, 0.01)?.type).not.toBe("final");
    expect(s.push(frame(), false, 0.01)).toMatchObject({ type: "final", endpoint: len + 3 });
  });

  it("joins a restarted clause before Silero re-enters speech and invalidates the old endpoint", () => {
    const s = new SpeechSegments();
    for (let i = 0; i < 48; ++i) s.push(frame(1), true, 0.9);
    for (let i = 0; i < 15; ++i) expect(s.push(frame(), i < 10, 0.01)?.type).not.toBe("final");
    expect(s.push(frame(2), false, 0.9)).toBeUndefined();
    for (let i = 0; i < 20; ++i) expect(s.push(frame(2), true, 0.9)?.type).not.toBe("speech");
    for (let i = 0; i < 43; ++i) expect(s.push(frame(), i < 10, 0.01)?.type).not.toBe("final");
    const end = s.push(frame(), false, 0.01);
    if (end?.type !== "final") throw new Error("missing end");
    expect(end.id).toBe(1);
    expect(end.endpoint).toBe(87);
    expect(end.samples[64 * 512]).toBe(2);
  });

  it("rejects candidate reuse if energy rises despite a low model probability", () => {
    const s = new SpeechSegments();
    for (let i = 0; i < 16; ++i) s.push(frame(1), true, 0.99);
    for (let i = 0; i < 35; ++i) s.push(frame(i === 4 ? 0.1 : 0), i < 10, 0.01);
    const end = s.push(frame(), false, 0.01);
    if (end?.type !== "final") throw new Error("missing end");
    expect(end.endpoint).toBeUndefined();
  });

  it("never dispatches truncated audio on a discontinuity, reset or length limit", () => {
    const s = new SpeechSegments();
    s.push(frame(), true);
    expect(() => s.push(new Float32Array(256), true)).toThrow("incomplete-audio");
    s.reset();
    expect(s.push(frame(), false)).toBeUndefined();
    expect(s.push(frame(), true)).toEqual({ type: "speech", id: 2, level: 0 });
    expect(() => {
      for (let i = 0; i < 900; i++) {
        if (s.push(frame(), true)?.type === "final") throw new Error("premature command");
      }
    }).toThrow("speech-too-long");
  });
});

function fixture() {
  const pending: ((value: string) => void)[] = [];
  const callbacks = {
    recognize: vi.fn((_samples: Float32Array) => new Promise<string>(resolve => pending.push(resolve))),
    onSpeech: vi.fn(), onFinal: vi.fn(), onPartial: vi.fn(), onError: vi.fn(),
  };
  const queue = speechQueue(callbacks);
  const send = (type: "partial" | "final", id: number, sequence = 0) =>
    queue.push({ type, id, samples: frame(sequence) });
  return { ...callbacks, ...queue, send, finish: (text: string) => pending.shift()!(text) };
}

describe("local preview queue", () => {
  it.each([false, true])("uses a matching speech endpoint only after final confirmation (late %s)", async late => {
    const q = fixture();
    q.push({ type: "speech", id: 1, level: 0.5 });
    expect(q.onSpeech).toHaveBeenCalledWith(1, 0.5);
    q.push({ type: "partial", id: 1, endpoint: 17, samples: frame() });
    if (!late) {
      q.finish("暂停");
      await Promise.resolve();
      expect(q.onPartial).toHaveBeenCalledWith("暂停", 1, 17);
    }
    expect(q.onFinal).not.toHaveBeenCalled();
    q.push({ type: "final", id: 1, endpoint: 17, samples: frame() });
    if (late) q.finish("暂停");
    await Promise.resolve();
    expect(q.onFinal).toHaveBeenCalledExactlyOnceWith("暂停", 1);
    expect(q.recognize).toHaveBeenCalledOnce();
  });

  it("never promotes a superseded continue, even while it is still decoding", async () => {
    const q = fixture();
    q.push({ type: "speech", id: 1 });
    q.push({ type: "partial", id: 1, endpoint: 22, samples: frame() });
    q.push({ type: "final", id: 1, endpoint: 47, samples: frame() });
    q.finish("继续");
    await Promise.resolve();
    expect(q.onFinal).not.toHaveBeenCalled();
    expect(q.onPartial).not.toHaveBeenCalled();
    expect(q.recognize).toHaveBeenCalledTimes(2);
    q.finish("继续之前不要点");
    await Promise.resolve();
    expect(q.onFinal).toHaveBeenCalledExactlyOnceWith("继续之前不要点", 1);
  });

  it("does not carry a candidate across mute or a new utterance with the same endpoint", async () => {
    const q = fixture();
    q.push({ type: "speech", id: 1 });
    q.push({ type: "partial", id: 1, endpoint: 20, samples: frame() });
    q.finish("继续");
    await Promise.resolve();
    q.reset();
    q.push({ type: "speech", id: 2 });
    q.push({ type: "final", id: 2, endpoint: 20, samples: frame() });
    q.finish("暂停");
    await Promise.resolve();
    expect(q.onFinal).toHaveBeenCalledExactlyOnceWith("暂停", 2);
  });

  it("coalesces queued previews, suppresses late captions, and emits one final", async () => {
    const q = fixture();
    q.push({ type: "speech", id: 1 });
    q.send("partial", 1, 1);
    q.send("partial", 1, 2);
    q.send("partial", 1, 3);
    q.finish(" 改搜 ");
    await Promise.resolve();
    expect(q.onPartial).toHaveBeenCalledWith("改搜", 1);
    expect(q.recognize.mock.calls.map(([samples]) => samples[0])).toEqual([1, 3]);
    q.send("partial", 1, 4);
    q.send("final", 1, 5);
    q.send("final", 1, 6);
    q.finish("改搜纪录");
    await Promise.resolve();
    expect(q.onPartial).toHaveBeenCalledTimes(1);
    expect(q.recognize.mock.calls.map(([samples]) => samples[0])).toEqual([1, 3, 5]);
    q.finish("改搜纪录片");
    await Promise.resolve();
    expect(q.onFinal).toHaveBeenCalledExactlyOnceWith("改搜纪录片", 1);
  });

  it("interrupts immediately even during a slow decode, dropping an obsolete continue", async () => {
    const q = fixture();
    q.push({ type: "speech", id: 1 });
    q.send("final", 1);
    q.push({ type: "speech", id: 2 });
    expect(q.onSpeech).toHaveBeenLastCalledWith(2);
    q.send("final", 2);
    q.finish("继续");
    await Promise.resolve();
    expect(q.onFinal).not.toHaveBeenCalled();
    q.finish("停");
    await Promise.resolve();
    expect(q.onFinal).toHaveBeenCalledExactlyOnceWith("停", 2);
  });

  it("invalidates in-flight commands on mute and never submits a failed decode", async () => {
    const q = fixture();
    q.push({ type: "speech", id: 1 });
    q.send("final", 1);
    q.reset();
    q.finish("继续");
    await Promise.resolve();
    q.recognize.mockRejectedValueOnce(new Error("decode failed"));
    q.push({ type: "speech", id: 2 });
    q.send("final", 2);
    await Promise.resolve();
    expect(q.onFinal).not.toHaveBeenCalled();
    expect(q.onError).toHaveBeenCalledExactlyOnceWith(expect.any(Error));
  });
});

describe("pause-aware endpoints", () => {
  function start(n = 20) {
    const s = new SpeechSegments();
    for (let i = 0; i < n; ++i) s.push(frame(0.1), true, 0.99);
    for (let i = 0; i < 3; ++i) s.push(frame(), true, 0.01);
    return s;
  }
  it.each([["control", 12], ["unfinished", 50]] as const)("applies a %s hint only to the matching endpoint", (hint, hold) => {
    const s = start();
    s.hintEndpoint(1, 23, hint);
    for (let i = 4; i < hold; i++) expect(s.push(frame(), i <= 10, 0.01)).toBeUndefined();
    expect(s.push(frame(), false, 0.01)).toMatchObject({ type: "final", id: 1, endpoint: 23 });
  });

  it("rejects an old pause from this same sentence and the prior generation", () => {
    const s = start();
    s.hintEndpoint(1, 23, "control");
    for (let i = 0; i < 6; ++i) s.push(frame(), true, 0.01);
    for (let i = 0; i < 10; ++i) s.push(frame(0.2), true, 0.9);
    for (let i = 0; i < 3; ++i) s.push(frame(), true, 0.01);
    s.hintEndpoint(1, 23, "control");
    s.hintEndpoint(2, 42, "control");
    for (let i = 4; i < 44; i++) expect(s.push(frame(), i <= 10, 0.01)).toBeUndefined();
    expect(s.push(frame(), false, 0.01)).toMatchObject({ type: "final", id: 1, endpoint: 42 });
    s.reset();
    for (let i = 0; i < 20; i++) s.push(frame(0.1), true, 0.95);
    for (let i = 0; i < 3; ++i) s.push(frame(), true, 0.01);
    s.hintEndpoint(1, 23, "control");
    for (let i = 4; i < 36; i++) expect(s.push(frame(), i <= 10, 0.01)).toBeUndefined();
    expect(s.push(frame(), false, 0.01)).toMatchObject({ type: "final", id: 2 });
  });

  it.each([[0.04, 0.01], [0, 0.28]])("holds a rising onset at the boundary (level %s, p %s)", (level, probability) => {
    const s = start();
    for (let i = 4; i < 36; ++i) s.push(frame(), i <= 10, 0.01);
    expect(s.push(frame(level), false, probability)).toBeUndefined();
    expect(s.push(frame(level), false, 0.9)).toBeUndefined();
    expect(s.push(frame(0.2), true, 0.9)?.type).not.toBe("speech");
    for (let i = 1; i < 44; i++) expect(s.push(frame(), i <= 10, 0.01)?.type).not.toBe("final");
    expect(s.push(frame(), false, 0.01)).toMatchObject({ type: "final", id: 1, endpoint: 61 });
  });

  it("does not treat trailing silence or pre-roll as a 28-second monologue", () => {
    const s = new SpeechSegments();
    for (let i = 0; i < 8; ++i) s.push(frame(), false, 0.01);
    for (let i = 0; i < 875; ++i) s.push(frame(0.1), true, 1);
    for (let i = 1; i < 36; ++i) expect(s.push(frame(), i <= 10, 0.01)?.type).not.toBe("final");
    expect(s.push(frame(), false, 0.01)).toMatchObject({ type: "final", id: 1 });
  });

  it("merges 看一下, an 800ms pause, and C盘有什么？ into one complete decode", async () => {
    const s = new SpeechSegments();
    const final = vi.fn(), partial = vi.fn();
    const q = speechQueue({
      onSpeech: vi.fn(), onError: vi.fn(), onFinal: final,
      onPartial(text, id, endpoint) {
        partial(text);
        if (endpoint && text === "看一下") s.hintEndpoint(id, endpoint, "unfinished");
      },
      async recognize(samples) {
        const first = samples.some(x => x === 1), second = samples.some(x => x === 2);
        return first && second ? "看一下C盘有什么？" : first ? "看一下" : "C盘有什么？";
      },
    });
    async function phrase(count: number, level: number, vadTail = 10) {
      for (let i = 0; i < count; i++) {
        const event = s.push(frame(level), level > 0 || i < vadTail, level ? 0.97 : 0.01);
        if (event) q.push(event);
        await Promise.resolve();
      }
    }
    await phrase(18, 1);
    await phrase(25, 0);
    expect(partial).toHaveBeenCalledWith("看一下");
    expect(final).not.toHaveBeenCalled();
    await phrase(20, 2);
    await phrase(43, 0);
    expect(final).not.toHaveBeenCalled();
    await phrase(1, 0, 0);
    expect(final).toHaveBeenCalledExactlyOnceWith("看一下C盘有什么？", 1);
  });
});

it("drops a failed stale decode without cancelling the new utterance", async () => {
  const q = fixture();
  let fail!: (err: Error) => void;
  q.recognize.mockImplementationOnce(() => new Promise<string>((_, reject) => { fail = reject; }));
  q.push({ type: "speech", id: 1 });
  q.push({ type: "partial", id: 1, endpoint: 10, samples: frame() });
  q.reset();
  q.push({ type: "speech", id: 2 });
  q.send("final", 2);
  fail(new Error("cancelled"));
  await Promise.resolve();
  q.finish("继续之前不要点");
  await Promise.resolve();
  expect(q.onError).not.toHaveBeenCalled();
  expect(q.onFinal).toHaveBeenCalledExactlyOnceWith("继续之前不要点", 2);
});

it("invalidates a fast endpoint on a last-frame energy rise", () => {
  const s = new SpeechSegments();
  for (let i = 0; i < 20; i++) s.push(frame(0.1), true, 0.99);
  for (let i = 1; i <= 11; i++) s.push(frame(), i < 10, 0.01);
  s.hintEndpoint(1, 23, "control");
  expect(s.push(frame(0.04), false, 0.18)).toBeUndefined();
  s.hintEndpoint(1, 23, "control");
  for (let i = 13; i < 36; i++) expect(s.push(frame(), false, 0.01)).toBeUndefined();
  const end = s.push(frame(), false, 0.01);
  expect(end).toMatchObject({ type: "final", id: 1, endpoint: undefined });
});

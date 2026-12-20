import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createRecognizer } from "./recognizer";

class LocalWorker {
  static instance: LocalWorker | undefined;
  onmessage?: (message: { data: unknown }) => void;
  postMessage = vi.fn();
  terminate = vi.fn();
  emit(data: unknown) { this.onmessage?.({ data }); }
  constructor(readonly url: string) { LocalWorker.instance = this; }
}

beforeEach(() => {
  LocalWorker.instance = undefined;
  vi.stubGlobal("Worker", LocalWorker);
  vi.useFakeTimers();
});
afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe("Dive local recognizer", () => {
  it("starts only for a live session and cancels initialization without leaking the worker", async () => {
    const session = new AbortController();
    session.abort();
    await expect(createRecognizer(session.signal, vi.fn())).rejects.toMatchObject({ name: "AbortError" });
    expect(LocalWorker.instance).toBeUndefined();

    const next = new AbortController();
    const loading = createRecognizer(next.signal, vi.fn());
    next.abort();
    await expect(loading).rejects.toMatchObject({ name: "AbortError" });
    expect(LocalWorker.instance!.terminate).toHaveBeenCalledOnce();
    expect(vi.getTimerCount()).toBe(0);
  });

  it("reports progress and transfers only the selected span without detaching the utterance", async () => {
    const progress = vi.fn();
    const session = new AbortController();
    const ready = createRecognizer(session.signal, progress);
    const worker = LocalWorker.instance!;
    expect(worker.url).toBe("/dive-asr/recognizer.js");
    worker.emit({ kind: "progress", ratio: 0.8 });
    worker.emit({ kind: "ready" });
    const engine = await ready;
    expect(progress.mock.calls).toEqual([[0.8], [1]]);
    const audio = Float32Array.of(0.25, 0.5, 0.75);
    const result = engine.recognize(audio.subarray(0, 2));
    const [{ id, samples }, transfer] = worker.postMessage.mock.calls[0]!;
    expect(samples).toEqual(Float32Array.of(0.25, 0.5));
    expect(transfer[0]).toBe(samples.buffer);
    expect(transfer[0]).not.toBe(audio.buffer);
    expect(transfer[0].byteLength).toBe(8);
    worker.emit({ kind: "result", id: id + 1, text: "stale" });
    worker.emit({ kind: "result", id, text: "停。" });
    await expect(result).resolves.toBe("停。");
    engine.close();
    session.abort();
    expect(worker.terminate).toHaveBeenCalledOnce();
    expect(vi.getTimerCount()).toBe(0);
  });

  it("rejects an invalid package before recognition", async () => {
    const ready = createRecognizer(new AbortController().signal, vi.fn());
    const worker = LocalWorker.instance!;
    worker.emit({ kind: "error", reason: "ASR_INTEGRITY" });
    await expect(ready).rejects.toThrow("ASR_INTEGRITY");
    expect(worker.terminate).toHaveBeenCalledOnce();
  });

  it("discards results after an abort and rejects any new request", async () => {
    const session = new AbortController();
    const ready = createRecognizer(session.signal, vi.fn());
    const worker = LocalWorker.instance!;
    worker.emit({ kind: "ready" });
    const engine = await ready;
    const pending = engine.recognize(new Float32Array(4096));
    session.abort();
    worker.emit({ kind: "result", id: 1, text: "继续" });
    await expect(pending).rejects.toMatchObject({ name: "AbortError" });
    await expect(engine.recognize(new Float32Array(4096))).rejects.toMatchObject({ name: "AbortError" });
    expect(worker.postMessage).toHaveBeenCalledOnce();
    expect(vi.getTimerCount()).toBe(0);
  });

  it("terminates a stuck decoder without accepting a late result", async () => {
    const ready = createRecognizer(new AbortController().signal, vi.fn());
    const worker = LocalWorker.instance!;
    worker.emit({ kind: "ready" });
    const engine = await ready;
    const pending = engine.recognize(new Float32Array(4096));
    vi.advanceTimersByTime(20_001);
    await expect(pending).rejects.toThrow("ASR_DECODE_TIMEOUT");
    expect(worker.terminate).toHaveBeenCalledOnce();
  });
});

it.each([
  ["en", false, ""], ["en", true, "?lang=zh"], ["zh-CN", false, "?lang=zh"],
] as const)("selects the expected worker language for %s (sample %s)", async (lang, sample, suffix) => {
  vi.stubGlobal("document", { documentElement: { lang } });
  const session = new AbortController();
  const ready = createRecognizer(session.signal, vi.fn(), sample);
  expect(LocalWorker.instance!.url).toBe("/dive-asr/recognizer.js" + suffix);
  session.abort();
  await expect(ready).rejects.toMatchObject({ name: "AbortError" });
});

import { afterEach, describe, expect, it, vi } from "vitest";
import { endpointHint, startCapture } from "./capture";

afterEach(() => vi.unstubAllGlobals());

function harness() {
  const track = { stop: vi.fn(), enabled: true, onended: () => {}, onmute: () => {} };
  const stream = { getTracks: () => [track], getAudioTracks: () => [track] };
  const getUserMedia = vi.fn(async () => stream);
  const abort = new AbortController();
  const close = vi.fn(async () => {});
  const terminate = vi.fn();
  const callbacks = { onSpeech: vi.fn(), onPartial: vi.fn(), onFinal: vi.fn(), onError: vi.fn(),
    recognize: vi.fn(async () => "继续") };
  const worker = { onmessage: (_: { data: unknown }) => {}, onerror: () => {},
    terminate, postMessage: () => worker.onmessage({ data: { type: "ready" } }) };
  const port = { postMessage: vi.fn(), close: vi.fn() };
  vi.stubGlobal("navigator", { mediaDevices: { getUserMedia } });
  vi.stubGlobal("AudioContext", class {
    close = close;
    audioWorklet = { addModule: async () => {} };
    resume = async () => {};
    createMediaStreamSource = () => ({ connect: vi.fn(), disconnect: vi.fn() });
  });
  vi.stubGlobal("Worker", class { constructor() { return worker; } });
  vi.stubGlobal("MessageChannel", class { port1 = {}; port2 = {}; });
  vi.stubGlobal("AudioWorkletNode", class {
    port = port;
    connect = vi.fn();
    disconnect = vi.fn();
  });
  const begin = () => startCapture(abort.signal, callbacks);
  return { callbacks, begin, abort, track, port, stream, getUserMedia, worker, close, terminate };
}

describe("Dive audio lifecycle", () => {
  it("runs a supplied clip stream without requesting a physical microphone", async () => {
    const h = harness();
    const capture = await startCapture(h.abort.signal, h.callbacks, undefined, h.stream as unknown as MediaStream);
    expect(h.getUserMedia).not.toHaveBeenCalled();
    h.abort.abort();
    capture.close();
    expect(h.track.stop).toHaveBeenCalledOnce();
    expect(h.terminate).toHaveBeenCalledOnce();
    expect(h.close).toHaveBeenCalledOnce();
  });

  it("stops a late microphone stream if the user exits while permission is pending", async () => {
    const h = harness();
    let grant!: () => void;
    h.getUserMedia.mockImplementation(() => new Promise(resolve => { grant = () => resolve(h.stream); }));
    const started = h.begin();
    h.abort.abort();
    await expect(started).rejects.toMatchObject({ name: "AbortError" });
    grant();
    await Promise.resolve();
    expect(h.track.stop).toHaveBeenCalledOnce();
    expect(h.terminate).toHaveBeenCalledOnce();
    expect(h.close).toHaveBeenCalledOnce();
    expect(h.callbacks.onError).not.toHaveBeenCalled();
  });

  it("cleans up the worker and audio context when permission is refused", async () => {
    const h = harness();
    h.getUserMedia.mockRejectedValueOnce(new DOMException("", "NotAllowedError"));
    await expect(h.begin()).rejects.toMatchObject({ name: "NotAllowedError" });
    expect(h.terminate).toHaveBeenCalledOnce();
    expect(h.close).toHaveBeenCalledOnce();
  });

  it("mutes the track, rejects queued audio from before unmuting and invalidates late results on close", async () => {
    const h = harness();
    const capture = await h.begin();
    const emit = (type: string, generation: number, id: number) =>
      h.worker.onmessage({ data: { type, generation, id, samples: new Float32Array(512) } });
    emit("speech", 0, 1);
    emit("final", 0, 1);
    capture.mute(true);
    expect(h.track.enabled).toBe(false);
    emit("speech", 0, 2);
    capture.mute(false);
    expect(h.track.enabled).toBe(true);
    expect(h.port.postMessage).toHaveBeenLastCalledWith({ generation: 2, muted: false });
    emit("speech", 0, 3);
    emit("speech", 2, 4);
    await Promise.resolve();
    expect(h.callbacks.onSpeech.mock.calls).toEqual([[1], [4]]);
    expect(h.callbacks.onFinal).not.toHaveBeenCalled();
    emit("final", 2, 4);
    capture.close();
    h.abort.abort();
    await Promise.resolve();
    expect(h.callbacks.onFinal).not.toHaveBeenCalled();
    expect(h.track.stop).toHaveBeenCalledOnce();
    expect(h.port.close).toHaveBeenCalledOnce();
    expect(h.terminate).toHaveBeenCalledOnce();
  });

  it.each(["lost-track", "vad-error", "muted-track"])("stops all inputs on %s", async cause => {
    const h = harness();
    await h.begin();
    if (cause === "lost-track") h.track.onended();
    else if (cause === "muted-track") h.track.onmute();
    else h.worker.onerror();
    expect(h.track.stop).toHaveBeenCalledOnce();
    expect(h.callbacks.onError).toHaveBeenCalledOnce();
    expect(h.terminate).toHaveBeenCalledOnce();
    expect(h.close).toHaveBeenCalledOnce();
  });
});

it("requests echo cancellation without raising speaker leakage between turns", async () => {
  const h = harness();
  const capture = await h.begin();
  expect(h.getUserMedia).toHaveBeenCalledWith({ audio: {
    echoCancellation: true, noiseSuppression: true, channelCount: 1, autoGainControl: false,
  } });
  capture.close();
});

describe("local endpoint hints", () => {
  it.each(["停", "暂停", "请暂停操作", "停止任务", "停止播报", "退出吧。", "退出 Dive 模式。", "你直接退出代务吧。", "不是不是，你直接退出吧。", "不是你直接退出代务吧。", "Stop.", "Pause."])(
    "accelerates only a complete stop-like phrase: %s", text => expect(endpointHint(text)).toBe("control"));
  it.each(["看一下", "麻烦你帮我看一下。", "打开", "我想", "然后", "改为", "Please check"])(
    "waits for an unfinished object: %s", text => expect(endpointHint(text)).toBe("unfinished"));
  it.each(["继续", "继续任务。", "改成暂停", "停止吗？", "为什么要退出", "“暂停”", "不要退出", "暂停是什么意思", "退出全屏", "看一下C盘有什么？", "Should I stop?"])(
    "never accelerates %s", text => expect(endpointHint(text)).not.toBe("control"));

  it("sends only the type and bound identities to VAD and never submits a preview", async () => {
    const h = harness();
    const capture = await h.begin();
    const posted = vi.spyOn(h.worker, "postMessage");
    h.callbacks.recognize.mockResolvedValue("帮我看一下。");
    const emit = (type: string, id: number) =>
      h.worker.onmessage({ data: { type, id, endpoint: 18, generation: 0, samples: new Float32Array(512) } });
    emit("speech", 1);
    emit("partial", 1);
    await Promise.resolve();
    expect(posted).toHaveBeenCalledExactlyOnceWith({ type: "endpoint", generation: 0, endpoint: 18, id: 1, hint: "unfinished" });
    expect(h.callbacks.onFinal).not.toHaveBeenCalled();
    emit("speech", 2);
    emit("partial", 2);
    capture.mute(true);
    capture.mute(false);
    await Promise.resolve();
    expect(posted).toHaveBeenCalledOnce();
    capture.close();
  });
});

it("doesn't send an endpoint hint or a final for playback echo", async () => {
  const h = harness();
  const capture = await startCapture(h.abort.signal, h.callbacks, { references: () => ["正在说暂停。"], task: () => 1 });
  const posted = vi.spyOn(h.worker, "postMessage");
  h.callbacks.recognize.mockResolvedValue("暂停");
  const emit = (type: string) => h.worker.onmessage({ data: { type, id: 1, endpoint: 8, generation: 0, samples: new Float32Array(512) } });
  emit("speech");
  emit("partial");
  await Promise.resolve();
  emit("final");
  await Promise.resolve();
  expect(posted).not.toHaveBeenCalled();
  expect(h.callbacks.onFinal).not.toHaveBeenCalled();
  expect(h.callbacks.onPartial).not.toHaveBeenCalled();
  capture.close();
});

it("a typed correction retires an in-flight voice decode and all remaining frames of that utterance", async () => {
  const h = harness();
  const capture = await h.begin();
  const emit = (type: string, id: number, generation = 0) =>
    h.worker.onmessage({ data: { type, generation, id, samples: new Float32Array(512) } });
  emit("speech", 1);
  emit("partial", 1);
  capture.discardUtterance();
  emit("final", 1);
  await Promise.resolve();
  expect(h.callbacks.onFinal).not.toHaveBeenCalled();
  expect(h.callbacks.onPartial).not.toHaveBeenCalled();
  emit("speech", 2, 1);
  emit("final", 2, 1);
  capture.discardUtterance();
  await Promise.resolve();
  expect(h.callbacks.onFinal).not.toHaveBeenCalled();
  emit("speech", 3, 2);
  emit("final", 3, 2);
  await Promise.resolve();
  expect(h.callbacks.onFinal.mock.calls).toEqual([["继续", 3]]);
  capture.close();
});

it("ignores an entire pre-stop utterance still queued in the VAD worker", async () => {
  const h = harness();
  const capture = await h.begin();
  const emit = (type: string, id: number, generation: number) =>
    h.worker.onmessage({ data: { type, generation, id, samples: new Float32Array(512) } });
  capture.discardUtterance();
  expect(h.port.postMessage).toHaveBeenLastCalledWith({ generation: 1, discard: true });
  emit("speech", 1, 0);
  emit("partial", 1, 0);
  emit("final", 1, 1);
  await Promise.resolve();
  expect(h.callbacks.onSpeech).not.toHaveBeenCalled();
  expect(h.callbacks.recognize).not.toHaveBeenCalled();
  emit("speech", 2, 1);
  emit("final", 2, 1);
  await Promise.resolve();
  expect(h.callbacks.onFinal.mock.calls).toEqual([["继续", 2]]);
  capture.close();
});

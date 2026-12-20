import { echoGate, type EchoContext } from "./echo";
import workletURL from "./capture.worklet.js?url&no-inline";
import { speechQueue, type CaptureCallbacks, type EndpointHint, type SpeechEvent } from "./segmentation";

// This runs after echo filtering. Only a whole stop-like command can
// shorten the hold. Resume, edits and questions use the ordinary delay.
export function endpointHint(raw: string): EndpointHint | undefined {
  const text = raw.normalize("NFKC").toLowerCase().trim().replace(/[。.!！,，、;；\s]+$/u, "");
  if (!text || text.length > 160 || /[?？“”「」『』"'‘’]|(?:吗|嗎|么|呢)$/u.test(text)) return;
  const zh = text.replace(/[,，、\s]+/g, "");
  if (/^(?:(?:不是){1,2})?你直接退出(?:dive|dive模式|代务|戴夫|对话)?吧?$/u.test(zh) ||
      /^(?:请|請|先|请先|你先)?(?:停|等一下|等等|停一下|先别动|打住|别说了|取消任务|(?:停止|暂停|暫停)(?:一下|任务|操作|对话|播报)?|退出(?:dive|dive模式|代务|戴夫|对话)?|(?:关闭|结束)(?:对话|语音模式|dive模式))吧?$/u.test(zh) ||
      /^(?:please )?(?:stop|pause|cancel the task|exit(?: dive)?|stop speaking)$/i.test(text)) return "control";
  if (/(?:看一下|看下|看看|帮我|幫我|请你|麻烦你|麻煩你|我想|打开|打開|查看|查一下|找一下|输入|輸入|点击|點擊|搜索|搜尋|然后|然後|接着|再把|改为|改成|换成|把|那个|这个|那個|這個)$/u.test(zh) ||
      /\b(?:look at|show me|open|check|search for|switch to|and then|change to)$/i.test(text)) return "unfinished";
}

export interface Capture {
  mute: (value: boolean) => void;
  playback: (active: boolean) => void;
  discardUtterance: () => void;
  close: () => void;
}

export async function startCapture(signal: AbortSignal, callbacks: CaptureCallbacks, echo?: EchoContext, synthetic?: MediaStream): Promise<Capture> {
  signal.throwIfAborted();
  if ((!synthetic && !navigator.mediaDevices?.getUserMedia) || typeof AudioWorkletNode !== "function") {
    throw new DOMException("microphone-unavailable", "NotSupportedError");
  }
  const context = new AudioContext({ latencyHint: "interactive" });
  let stream: MediaStream | undefined;
  let source: MediaStreamAudioSourceNode | undefined;
  let node: AudioWorkletNode | undefined;
  let worker: Worker | undefined;
  let muted = false;
  let closed = false;
  let generation = 0;
  let failStartup: ((err: Error) => void) | undefined;
  const gate = echo && echoGate(echo, id => callbacks.onSpeech(id));
  const queue = speechQueue({
    ...callbacks, onError: fail,
    onPartial(raw, id, endpoint) {
      const text = gate ? gate.text(raw, id, false) : raw;
      if (text === undefined || closed || muted) return;
      const hint = endpoint && endpointHint(text);
      // No transcript or audio is returned to the VAD worker.
      if (hint) worker?.postMessage({ type: "endpoint", generation, id, endpoint, hint });
      callbacks.onPartial(text, id);
    },
    ...(gate ? {
      onSpeech: gate.begin,
      onFinal(raw: string, id: number) {
        const text = gate.text(raw, id, true);
        if (text !== undefined) callbacks.onFinal(text, id);
      },
    } : {}),
  });

  // Invalidate the pending ASR decode and any unpromoted echo candidate.
  // Do not reset VAD mid-utterance: its tail must never become a new command.
  function resetRecognition() {
    gate?.reset();
    queue.reset();
  }
  function discardUtterance() {
    resetRecognition();
    // speech/partial/final could all still be waiting in the worker queue.
    // Mark the boundary in the same FIFO as the microphone's samples.
    if (!closed && node) node.port.postMessage({ generation: ++generation, discard: true });
  }
  function close() {
    if (closed) return;
    closed = true;
    signal.removeEventListener("abort", close);
    resetRecognition();
    stream?.getTracks().forEach(track => track.stop());
    source?.disconnect();
    node?.disconnect();
    node?.port.close();
    worker?.terminate();
    void context.close().catch(() => {});
    failStartup?.(new DOMException("capture-cancelled", "AbortError"));
  }
  function fail(error: Error) {
    if (closed) return;
    const starting = !!failStartup;
    failStartup?.(error);
    close();
    if (!starting) callbacks.onError(error);
  }
  function mute(value: boolean) {
    if (closed || value === muted) return;
    muted = value;
    resetRecognition();
    stream?.getAudioTracks().forEach(track => { track.enabled = !muted; });
    node?.port.postMessage({ generation: ++generation, muted });
  }

  signal.addEventListener("abort", close, { once: true });
  try {
    const cancelled = new Promise<never>((_, reject) => { failStartup = reject; });
    const channel = new MessageChannel();
    worker = new Worker(new URL("./capture.worker.ts", import.meta.url), { type: "module" });
    worker.onerror = worker.onmessageerror = () => fail(new Error("vad-failed"));
    const ready = new Promise<void>(resolve => {
      worker!.onmessage = ({ data }: MessageEvent<{ type: "ready" } | { type: "error"; error: string } |
        (SpeechEvent | { type: "near"; id: number }) & { generation: number }>) => {
        if (closed) return;
        if (data.type === "ready") resolve();
        else if (data.type === "error") fail(new Error(data.error));
        else if (!muted && generation === data.generation) {
          if (data.type === "near") gate?.near(data.id);
          else queue.push(data);
        }
      };
    });
    worker.postMessage(channel.port1, [channel.port1]);
    // Automatic gain can raise quiet speaker leakage to near-field levels
    // between turns. Keep the input gain stable for the speech estimator.
    const microphone = (synthetic ? Promise.resolve(synthetic) : navigator.mediaDevices.getUserMedia({
      audio: { channelCount: 1, echoCancellation: true, noiseSuppression: true, autoGainControl: false },
    })).then(input => {
      if (closed) {
        input.getTracks().forEach(track => track.stop());
        return;
      }
      stream = input;
      for (const track of input.getAudioTracks()) {
        track.onended = () => fail(new Error("microphone-ended"));
        track.onmute = () => { if (!muted) fail(new Error("microphone-interrupted")); };
      }
    });
    const worklet = context.audioWorklet.addModule(workletURL).catch(() => { throw new Error("worklet-load"); });
    await Promise.race([cancelled, Promise.all([ready, microphone, worklet, context.resume()])]);
    signal.throwIfAborted();
    source = context.createMediaStreamSource(stream!);
    node = new AudioWorkletNode(context, "dive-capture", { channelCount: 1, channelCountMode: "explicit" });
    node.onprocessorerror = () => fail(new Error("capture-failed"));
    source.connect(node);
    node.connect(context.destination); // The worklet never writes to its output.
    node.port.postMessage({ generation, muted, channel: channel.port2 }, [channel.port2]);
    context.onstatechange = () => {
      if (context.state !== "running") fail(new Error("microphone-interrupted"));
    };
    failStartup = undefined;
    return { mute, close, discardUtterance, playback(active) { if (!closed) worker?.postMessage({ playback: active }); } };
  } catch (error) {
    failStartup = undefined;
    close();
    throw error;
  }
}

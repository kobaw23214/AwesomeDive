import { copy } from "./locale";
import { createRecognizer } from "./recognizer";
import { startCapture, type Capture } from "./capture";
import { createNeuralPlayback, type Preset, type Timing } from "./neuralPlayback";
import { sentences, type PlaybackState } from "./playback";
import { synthesize, call } from "./native";

const preview = () => copy("好，先停在这里。你慢慢看，想继续了就告诉我。", "Take your time. Let me know when you are ready to continue.");
const delay = (n: number) => new Promise<void>(resolve => setTimeout(resolve, n));

export function createVoice(send: (kind: string, text: string) => void) {
  let player: ReturnType<typeof createNeuralPlayback> | undefined;
  let capture: Capture | undefined;
  let warningTimer: ReturnType<typeof setTimeout> | undefined;
  let spoken: {turn: number; index: number} | undefined;
  let watchdog: AbortController | undefined;
  // Device identifiers and microphone samples never leave this component.
  // On an observed route change, stop the current playback and prevent
  // automatic synthesis of later deltas until the user opts back in.
  function watchDevices() {
    if (watchdog || !navigator.mediaDevices) return;
    const owner = watchdog = new AbortController();
    navigator.mediaDevices.addEventListener?.("devicechange", () => {
      if (owner.signal.aborted || qa) return;
      silence();
      if (capture && !muted) {
        send("recover", copy("音频设备发生变化，请确认输入设备后再开麦。", "Audio device changed. Check your input device before turning the mic back on."));
        disposeInput();
      }
      send("route-change", copy("音频设备已变化，已停止播报。请确认设备后手动开启。", "Audio device changed. Playback stopped. Check the device before turning playback back on."));
    }, { signal: owner.signal });
  }
  let source: AbortController | undefined;
  let playback: PlaybackState = "ready";
  let recent: string[] = [];
  let tail = 0;
  const streams = new Map<number, string[] | null>();
  let previewing = false;
  // A step is the sole content of an interruptible playback. Never put a
  // real reply behind it, or retire a reply when narration is switched off.
  let stepOwner: number | undefined;
  let expected: number | undefined;
  let delayed: { id: number; text: string } | undefined;
  let nextPreset: Preset | undefined;
  let muted = false;
  let lastError: string | undefined;
  type Check = {
    modes: Set<string>; id: string; mark: (name: string, gap?: number) => Promise<void>;
    end: number; asr?: number; played?: number; done?: number;
    failed?: boolean; finished?: boolean; gaps: number; stalled: number;
  };
  let qa: Check | undefined;
  // Playback reports timestamps on the output clock. Send receipts directly
  // from the event, not from the UI refresh or the self-test wait loop.
  const timing: Timing = (kind, value) => {
    if (kind === "buffered" || kind === "stream") send("mode", kind);
    const run = qa;
    if (!run || run.failed || !run.asr) return;
    if (kind === "buffered" || kind === "stream") {
      run.modes.add(kind);
    } else if (kind === "audio") {
      if (run.played !== undefined) return;
      run.played = value;
    } else if (kind === "finish") {
      if (!run.played || run.done !== undefined) return;
      run.done = value;
    } else {
      run.gaps++;
      run.stalled += value;
    }
    void run.mark(kind, kind === "underrun" ? Math.round(value) : undefined).then(() => {
      if (kind === "finish") run.finished = true;
    }).catch(() => { run.failed = true; });
  };
  const talking = () => playback === "talking";
  function state(value: PlaybackState) {
    if (talking() && value !== "talking") tail = performance.now() + 750;
    if (value === "talking" && performance.now() > tail) recent = [];
    if (!["loading", "talking"].includes(value)) {
      spoken = undefined;
      stepOwner = undefined;
    }
    playback = value;
    capture?.playback(talking());
    if (qa && (value === "error" || value === "unavailable")) qa.failed = true;
    if (value === "error" || value === "unavailable") {
      lastError = copy("语音播报失败，请检查播报服务设置和音频设备。", "Playback failed. Check your speech service settings and audio device.");
      for (const id of streams.keys()) streams.set(id, null);
      send("warning", lastError);
    }
    if (!["loading","talking"].includes(value)) previewing = false;
    if (value === "ready" || value === "error") send("mode", "");
    send("play", value);
  }
  function silence() {
    if (!qa && !previewing && spoken && (talking() || playback === "loading")) {
      send("bookmark", JSON.stringify(spoken));
    }
    spoken = undefined;
    stepOwner = undefined;
    previewing = false;
    delayed = undefined;
    if (expected !== undefined) streams.set(expected, null);
    expected = undefined;
    player?.interrupt();
    for (const id of streams.keys()) streams.set(id, null);
  }
  function configure(preset: Preset) {
    watchDevices();
    // Pin voice, speed and style through the whole audible reply.
    if (!previewing && (talking() || playback === "loading" || (expected !== undefined && streams.has(expected)))) {
      nextPreset = preset;
      return;
    }
    nextPreset = undefined;
    silence();
    player?.close();
    lastError = undefined;
    player = createNeuralPlayback(state, text => { recent = [...recent.slice(-1), text]; }, preset, synthesize, timing);
    player.unlock();
  }
  function ensurePreset() {
    if (nextPreset && !talking() && playback !== "loading") configure(nextPreset);
  }
  function expect(id: number) {
    if (previewing) silence();
    cancelStep();
    ensurePreset();
    streams.clear(); // a superseded dialogue may never have a final event
    expected = id;
  }
  // A requested progress hint is ephemeral and has no transcript turn.
  // Do not delay a real answer or play a backlog of outdated step reports.
  function step(turn: number, text: string) {
    if (!player || previewing || qa || expected !== undefined || talking() || playback === "loading" || !text.trim()) return;
    stepOwner = turn;
    player.append(text);
  }
  function cancelStep(turn?: number) {
    if (stepOwner === undefined || (turn !== undefined && turn !== stepOwner)) return;
    stepOwner = undefined;
    player?.interrupt();
  }
  function finishTurn(turn: number) {
    if (expected !== turn) return;
    expected = undefined;
    if (delayed) enqueue(delayed.id, delayed.text, true);
    delayed = undefined;
  }
  function quiet(turn: number) {
    cancelStep(turn);
    streams.delete(turn);
    if (delayed?.id === turn) delayed = undefined;
    // A quiet answer still retires the expectation for its own turn. An
    // unrelated answer waiting for that turn must not be silenced or lost.
    finishTurn(turn);
  }
  function say(turn: number, text: string, final: boolean) {
    if (previewing) silence();
    cancelStep();
    if (expected !== undefined && expected !== turn) {
      if (final) delayed = {id: turn, text};
      return;
    }
    if (expected === undefined) ensurePreset();
    enqueue(turn, text, final);
    if (final) finishTurn(turn);
  }
  function enqueue(turn: number, text: string, final: boolean) {
    const sent = streams.get(turn);
    if (final) streams.delete(turn);
    if (!player || sent === null) return;
    if (lastError && sent) return;
    lastError = undefined;
    const parts = sentences(text);
    if (!final && !/[。！？；.!?;]$/u.test(parts[parts.length - 1] || "")) parts.pop();
    if (sent?.some((s, i) => parts[i] !== s)) {
      if (!final) streams.set(turn, null);
      return;
    }
    queueParts(turn, parts, sent?.length ?? 0);
    if (!final) streams.set(turn, parts);
  }
  // Bookmarks point to the beginning of a phrase that reached the output
  // clock, not the next queued packet or the end of the written answer.
  function queueParts(turn: number, parts: string[], start: number) {
    for (let index = start; index < parts.length; index++) {
      player?.append(parts[index], true, turn, () => { spoken = {turn, index}; });
    }
  }
  function readOn(turn: number, index: number, text: string) {
    const parts = sentences(text);
    if (!player || qa || index < 0 || index >= parts.length) return;
    silence();
    ensurePreset();
    queueParts(turn, parts, index);
  }
  function demo() {
    silence();
    previewing = true;
    send("preview","");
    player?.say(preview(), true);
  }
  function discardUtterance() {
    if (qa) return;
    clearTimeout(warningTimer);
    capture?.discardUtterance();
  }
  function disposeInput() {
    clearTimeout(warningTimer);
    source?.abort();
    capture = source = undefined;
    muted = false;
    send("partial", "");
    send("mic", "off");
  }
  function close() {
    qa = undefined;
    watchdog?.abort();
    watchdog = undefined;
    spoken = undefined;
    disposeInput();
    player?.close();
    player = undefined;
    expected = delayed = nextPreset = undefined;
    streams.clear();
    recent = [];
    tail = 0;
    state("ready");
  }
  function mute() {
    if (qa) return;
    if (!capture) return disposeInput();
    clearTimeout(warningTimer);
    muted = true;
    capture.mute(true);
    send("partial", "");
    send("mic", "off");
  }

  async function listen(test = false) {
    if (source) {
      if (!test && capture && muted) {
        muted = false;
        capture.mute(false);
        send("mic", "listening");
      }
      return;
    }
    watchDevices();
    const owner = source = new AbortController();
    const { signal } = owner;
    send("mic", "loading");
    let latest = 0;
    async function fail(reason: unknown) {
      if (signal.aborted || source !== owner) return;
      const message = test
        ? copy("语音自测已停止，请检查本机语音资源、模型和网络连接。", "Voice test stopped. Check the local speech files, model and network connection.")
        : reason instanceof DOMException && reason.name === "NotAllowedError"
        ? copy("未获麦克风授权，仍可使用文字。需要语音时请在 Windows 允许麦克风。", "Microphone access denied. You can still type or enable microphone access in Windows.")
        : reason instanceof Error && reason.message === "speech-too-long"
        ? copy("连续语音超过 28 秒，未发送。请核对已识别的部分，补完后再发。", "Speech exceeded 28 seconds and was not sent. Review the transcript and finish it before sending.")
        : reason instanceof Error && ["microphone-ended","microphone-interrupted"].includes(reason.message)
        ? copy("麦克风已断开或输入中断，未发送当前语句。请核对设备或改用文字。", "The microphone disconnected or stopped receiving audio. Nothing was sent. Check the device or type instead.")
        : reason instanceof Error && /^(?:ASR_|vad-|worklet-)/.test(reason.message)
        ? copy("本机语音识别资源未就绪，仍可使用文字。", "Local speech recognition files are not ready. You can still type.")
        : copy("无法使用语音输入，请检查麦克风和离线语音资源。仍可输入文字。", "Voice input is unavailable. Check the microphone and offline speech files. You can still type.");
      const current = qa;
      if (!test) send("recover", message);
      qa = undefined;
      disposeInput();
      if (test) {
        await current?.mark("error").catch(() => {});
        send("checked", message);
      }
    }
    try {
      // Synthetic and real sources pass through the identical segmentation,
      // local ASR and echo pipeline. Self-check never falls back to a mic.
      const input = test ? new AudioContext({ sampleRate: 48000 }) : undefined;
      const mic = input?.createMediaStreamDestination();
      if (input && mic) {
        const silence = input.createConstantSource();
        silence.offset.value = 0;
        silence.connect(mic);
        silence.start();
        signal.addEventListener("abort", () => {
          mic.stream.getTracks().forEach(t => t.stop());
          void input.close().catch(() => {});
        }, { once: true });
        await input.resume();
      }
      if (test && !mic) throw new Error("missing test stream");
      const recognizer = await createRecognizer(signal, ratio => {
        if (!signal.aborted) send("progress", String(Math.min(100, Math.round(ratio * 100))));
      }, test);
      signal.throwIfAborted();
      const audio = await startCapture(signal, {
        recognize: samples => recognizer.recognize(samples),
        onSpeech(id) {
          if (signal.aborted || muted) return;
          latest = id;
          if (!test) {
            silence();
            send("speech-start", "");
            clearTimeout(warningTimer);
            warningTimer = setTimeout(() => {
              if (!signal.aborted && !muted && latest === id) send("speech-long", copy("语音快到 28 秒了，请在说完本句后停顿。", "Approaching 28 seconds. Pause after this sentence."));
            }, 22000);
          }
          send("partial", "");
        },
        onPartial(text, id) {
          if (!signal.aborted && !muted && id === latest) send("partial", text);
        },
        onFinal(text, id) {
          if (signal.aborted || muted || id !== latest) return;
          latest = 0;
          clearTimeout(warningTimer);
          send("partial", "");
          if (test) {
            const run = qa;
            if (!run || run.asr || !run.end || !/^[三3]加[五5]等于几$/u.test(text.normalize("NFKC").replace(/[\s\p{P}]+/gu, ""))) {
              void fail("transcript");
              return;
            }
            run.asr = performance.now();
            void run.mark("asr").then(() => {
              if (run === qa && !signal.aborted) send("submit", text);
            }).catch(fail);
          } else if (text.trim()) send("submit", text.trim());
        },
        onError: fail,
      }, {
        references: () => talking() || performance.now() < tail ? recent : [],
        task: () => signal.aborted ? 1 : 0,
      }, mic?.stream);
      if (signal.aborted) { audio.close(); return; }
      capture = audio;
      capture.playback(talking());
      send("mic", "listening");
      if (input && mic) {
        const response = await fetch("/dive-asr/check.wav", { mode: "same-origin", signal });
        if (!response.ok) throw new Error("clip");
        const clip = await input.decodeAudioData(await response.arrayBuffer());
        if (!clip.duration || clip.duration > 10) throw new Error("clip");
        for (const id of ["1", "2", "3"]) {
          signal.throwIfAborted();
          const run: Check = { id, end: 0, gaps: 0, stalled: 0, modes: new Set(),
            mark: async (name, gap) => { await call("LocalMark", id, name, ...(gap === undefined ? [] : [gap])); },
          };
          qa = run;
          await run.mark("ready");
          signal.throwIfAborted();
          const source = input.createBufferSource();
          source.buffer = clip;
          source.connect(mic);
          const ended = new Promise<void>(resolve => {
            source.onended = () => resolve();
            signal.addEventListener("abort", () => resolve(), { once: true });
          });
          source.start();
          await run.mark("start");
          await ended;
          signal.throwIfAborted();
          run.end = performance.now();
          await run.mark("end");
          while (!run.finished) {
            signal.throwIfAborted();
            if (run.failed || performance.now() - run.end > 180_000 || (!run.asr && performance.now() - run.end > 15_000)) throw new Error("check");
            await delay(40);
          }
          if (!run.asr || !run.played || !run.done || run.failed) throw new Error("incomplete");
          send("timing", [id, Math.round(run.asr-run.end), Math.round(run.played-run.end), Math.round(run.done-run.end), run.gaps, Math.round(run.stalled), [...run.modes].join("+")].join(","));
          qa = undefined;
          if (id !== "3") await delay(850);
        }
        if (!signal.aborted) send("checked", "");
      }
    } catch (reason) { await fail(reason); }
  }
  return { configure, demo, listen, mute, close, silence, step, cancelStep, quiet, say, expect, readOn, discardUtterance,
    failed: () => { if (qa) qa.failed = true; },
  };
}

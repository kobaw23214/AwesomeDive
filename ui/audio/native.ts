import { copy } from "./locale";
// The renderer and API credentials live outside the WebView. No URL or model
// path from a transcript, model reply or DOM event is accepted as media.
import type { Preset } from "./neuralPlayback";

type Native = {
  core: { invoke: (route: string, message: object) => Promise<unknown> };
  event: { listen: (event: string, f: (ev: {payload: any}) => void) => Promise<() => void> };
};
declare global { interface Window { __TAURI__?: Native } }

// Tauri offloads commands to a thread pool. Preserve utterance and consent
// order, including a standby that arrives during a previous classification.
// The host returns as soon as it has dispatched, without awaiting inference.
let commands: Promise<void> = Promise.resolve();
// A voice result can still be queued behind a previous native call.
// Drop only voice work that has not crossed the bridge.
let voiceGeneration = 0;
export function retireVoice() { voiceGeneration++; }
export function call(method: string, ...args: unknown[]) {
  if (!window.__TAURI__) return Promise.reject(copy("请在 AwesomeDive 应用中打开", "Open this in the AwesomeDive app."));
  const queued = voiceGeneration;
  const send = () => {
    if (method === "LocalSubmit" && args[1] === "voice" && queued !== voiceGeneration) return Promise.resolve(null);
    return window.__TAURI__!.core.invoke("bridge", { method, args });
  };
  if (!["LocalStart","LocalSubmit","LocalControl","LocalStop","LocalMark"].includes(method)) return send();
  const result = commands.then(send);
  commands = result.then(() => {}, () => {});
  return result;
}
export type Packet = {id: string; pcm?: string; done?: boolean; error?: string; backend?: string};
const streams = new Map<string, (msg: Packet) => void>();
export function receivePacket(message: Packet) { streams.get(message?.id)?.(message); }

export async function synthesize(text: string, settings: Preset, signal: AbortSignal) {
  const id = crypto.randomUUID().replaceAll("-", "");
  signal.throwIfAborted();
  let cleanup: (() => void) | undefined;
  let api = false;
  const stream = new ReadableStream<Uint8Array>({
    start(c) {
      let timeout: ReturnType<typeof setTimeout>;
      // One IPC packet is one slice of original 24 kHz PCM. Admit each
      // immediately; never retain completed speech or wait for the final packet.
      let size = 0;
      let accepting = true;
      let cancelled = false;
      const requestCancel = () => { void call("LocalCancelSpeech", id).catch(() => {}); };
      const stop = (cancel: boolean) => {
        if (!streams.delete(id)) return;
        signal.removeEventListener("abort", abort);
        clearTimeout(timeout);
        if (cancel) {
          cancelled = true;
          // Tauri can reorder concurrent invocations. Cancel this one id
          // after the host has registered it, even if audio was muted earlier.
          if (!accepting) requestCancel();
        }
      };
      const fail = () => {
        if (streams.has(id)) {
          stop(true);
          c.error(new Error("speech-renderer"));
        }
      };
      const abort = () => { stop(true); c.error(signal.reason); };
      cleanup = () => stop(true);
      streams.set(id, msg => {
        if (msg.error) return fail();
        if (msg.pcm) {
          if (typeof msg.pcm !== "string" || msg.pcm.length > 8_000_000) return fail();
          try {
            const raw = atob(msg.pcm);
            size += raw.length;
            if (size > 24_000 * 2 * 120) return fail();
            if (msg.backend === "api") api = true;
            c.enqueue(Uint8Array.from(raw, x => x.charCodeAt(0)));
          } catch { return fail(); }
        }
        if (msg.done) {
          if (!size || size % 2) return fail();
          stop(false);
          c.close();
        }
      });
      signal.addEventListener("abort", abort, { once: true });
      timeout = setTimeout(fail, 180_000);
      void call("LocalSpeak", id, { ...settings, text: text.replace(/[\p{C}\p{Z}]+/gu, " ").trim() }).then(() => {
        accepting = false;
        if (cancelled) requestCancel();
      }, fail);
    },
    cancel() { cleanup?.(); },
  });
  return Object.assign(stream, { fromApi: () => api });
}

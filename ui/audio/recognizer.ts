/**
 * One worker owns one offline model. The microphone owner supplies a complete
 * 16 kHz mono segment or a disposable preview, never an audio URL.
 */
export interface Recognizer {
  recognize(samples: Float32Array): Promise<string>;
  close(): void;
}

type Reply =
  | { kind: "progress"; ratio: number }
  | { kind: "ready" }
  | { kind: "result"; id: number; text: string }
  | { kind: "error"; reason: string };

export function createRecognizer(signal: AbortSignal, onProgress: (ratio: number) => void, mandarinSample = false): Promise<Recognizer> {
  return new Promise((resolve, reject) => {
    const canceled = new DOMException("Dive ASR closed", "AbortError");
    if (signal.aborted) return reject(canceled);
    // The built-in speech test always plays a known Mandarin recording.
    const zh = mandarinSample || (typeof document !== "undefined" && /^zh/i.test(document.documentElement.lang));
    const worker = new Worker("/dive-asr/recognizer.js" + (zh ? "?lang=zh" : ""), { name: "pogo-dive-asr" });
    let closed = false;
    let id = 0;
    const pending = new Map<number, {
      resolve: (text: string) => void;
      reject: (error: Error) => void;
      timer: ReturnType<typeof setTimeout>;
    }>();
    const startup = setTimeout(() => fail(new Error("ASR_LOAD_TIMEOUT")), 180_000);

    function close() { fail(canceled); }
    function fail(error: Error) {
      if (closed) return;
      closed = true;
      clearTimeout(startup);
      signal.removeEventListener("abort", close);
      worker.terminate();
      reject(error);
      for (const item of pending.values()) {
        clearTimeout(item.timer);
        item.reject(error);
      }
      pending.clear();
    }

    function recognize(samples: Float32Array): Promise<string> {
      if (closed) return Promise.reject(canceled);
      if (!samples.length) return Promise.resolve("");
      return new Promise((res, rej) => {
        const request = ++id;
        const timer = setTimeout(() => fail(new Error("ASR_DECODE_TIMEOUT")), 20_000);
        pending.set(request, { resolve: res, reject: rej, timer });
        // Previews may share their backing storage with the current utterance.
        // Keep it available to the caller and transfer only the requested span.
        const copy = samples.slice();
        worker.postMessage({ id: request, samples: copy }, [copy.buffer]);
      });
    }

    signal.addEventListener("abort", close, { once: true });
    worker.onmessage = ({ data }: MessageEvent<Reply>) => {
      if (closed) return;
      switch (data.kind) {
        case "progress": onProgress(data.ratio); break;
        case "ready":
          clearTimeout(startup);
          onProgress(1);
          resolve({ recognize, close });
          break;
        case "result": {
          const item = pending.get(data.id);
          if (!item) return;
          pending.delete(data.id);
          clearTimeout(item.timer);
          item.resolve(data.text);
          break;
        }
        case "error": fail(new Error(data.reason)); break;
      }
    };
    worker.onerror = worker.onmessageerror = () => fail(new Error("ASR_WORKER"));
  });
}

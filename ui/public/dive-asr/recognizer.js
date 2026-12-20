// Classic worker for the upstream Emscripten build. No code from the microphone
// runs here. The only downloads are versioned, same-origin recognition assets.
"use strict";

const base = "/dive-asr/v2.0.4/";
const stem = base + "sherpa-onnx-wasm-main-vad-asr";
const modelSize = 240193589;
const modelHash = "TAY6pK8hWwK2wSfzt76K6EBf8ShaGBF+dG9KvlPls74=";

function fail(reason) {
  self.postMessage({ kind: "error", reason });
}

async function readModel(response) {
  if (!response.ok || !response.body) throw new Error("ASR_LOAD");
  const reader = response.body.getReader();
  const bytes = new Uint8Array(modelSize);
  let offset = 0;
  let lastPercent = 0;
  for (;;) {
    const { value, done } = await reader.read();
    if (done) break;
    if (offset + value.byteLength > modelSize) throw new Error("ASR_INTEGRITY");
    bytes.set(value, offset);
    offset += value.byteLength;
    const percent = Math.floor(95 * offset / modelSize);
    if (percent > lastPercent) {
      lastPercent = percent;
      self.postMessage({ kind: "progress", ratio: percent / 100 });
    }
  }
  if (offset !== modelSize) throw new Error("ASR_INTEGRITY");
  const hash = new Uint8Array(await crypto.subtle.digest("SHA-256", bytes));
  if (btoa(String.fromCharCode(...hash)) !== modelHash) throw new Error("ASR_INTEGRITY");
  return bytes.buffer;
}

async function loadModel() {
  const url = stem + ".data";
  // The .data file can exceed the HTTP cache's single-resource limit. The
  // Cache API is optional (e.g. storage quota or private browsing).
  let cache;
  try {
    cache = await caches.open("pogo-dive-asr");
    const saved = await cache.match(url);
    if (saved) return await readModel(saved);
  } catch {
    if (cache) await cache.delete(url).catch(() => {});
  }
  const data = await readModel(await fetch(url, { mode: "same-origin", cache: "no-store" }));
  if (cache) {
    try { await cache.put(url, new Response(data)); } catch { /* Keep using the verified in-memory copy. */ }
  }
  return data;
}

function init() {
  const OfflineRecognizer = self[Symbol.for("sherpaOnnx.OfflineRecognizer")];
  const recognizer = new OfflineRecognizer({
    modelConfig: {
      tokens: "./tokens.txt", numThreads: 1, debug: 0,
      senseVoice: { model: "./sense-voice.onnx", language: new URL(self.location.href).searchParams.get("lang") === "zh" ? "zh" : "auto", useInverseTextNormalization: 1 },
    },
  }, self.Module);
  // The recognizer now owns the weights. Release the 240 MB Emscripten
  // staging package instead of retaining a second copy while listening.
  delete self.Module.getPreloadedPackage;
  for (const path of ["/sense-voice.onnx", "/silero_vad.onnx", "/tokens.txt"]) self.Module.FS_unlink(path);
  self.onmessage = ({ data: { id, samples } }) => {
    const stream = recognizer.createStream();
    try {
      stream.acceptWaveform(16000, samples);
      recognizer.decode(stream);
      const text = recognizer.getResult(stream).text.replace(/<\|[^|]*\|>/g, "").trim();
      self.postMessage({ kind: "result", id, text });
    } catch {
      fail("ASR_DECODE");
    } finally {
      stream.free();
    }
  };
  self.postMessage({ kind: "ready" });
}

async function start() {
  const [data, wasm] = await Promise.all([
    loadModel(),
    fetch(stem + ".wasm", {
      mode: "same-origin", integrity: "sha256-vNtPOTU3hfGEjNjPSlzWrabLAX7WoUK0QvNNFv4LMq0=",
    }).then(response => {
      if (!response.ok) throw new Error("ASR_LOAD");
      return response.arrayBuffer();
    }),
  ]);
  self.Module = {
    getPreloadedPackage: () => data,
    wasmBinary: wasm,
    onRuntimeInitialized: init,
    onAbort: () => fail("ASR_RUNTIME"),
  };
  importScripts(base + "sherpa-onnx-asr.js", stem + ".js");
}

self.addEventListener("unhandledrejection", () => fail("ASR_RUNTIME"));
start().catch(error => fail(error.message === "ASR_INTEGRITY" ? "ASR_INTEGRITY" : "ASR_LOAD"));

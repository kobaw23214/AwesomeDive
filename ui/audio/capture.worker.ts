import init, { FluidVad, VadOptions } from "@fluidinference/fluidvad/dist/fluidvad.js";
import wasm from "@fluidinference/fluidvad/dist/fluidvad_bg.wasm?url";
import { NearSpeech } from "./nearSpeech";
import { SpeechSegments } from "./segmentation";

// Keep VAD off both the page and ASR threads. The audio port preserves mute
// boundaries in the same FIFO as the audio frames.
async function prepare(channel: MessagePort) {
  await init({ module_or_path: wasm });
  const options = new VadOptions();
  options.minSpeechDuration = 0.055;
  // SpeechSegments extends this lower bound for pauses between clauses.
  options.minSilenceDuration = 0.32;
  options.maxSpeechDuration = Infinity;
  options.speechPadding = 0;
  const vad = new FluidVad(options);
  const segments = new SpeechSegments();
  const near = new NearSpeech();
  let generation = 0;
  self.onmessage = ({ data }) => {
    if (typeof data?.playback === "boolean") near.playback(data.playback);
    if (data?.type === "endpoint" && data.generation === generation) {
      segments.hintEndpoint(data.id, data.endpoint, data.hint);
    }
  };
  channel.onmessage = ({ data }) => {
    if (data.error) {
      self.postMessage({ type: "error", error: data.error });
      return;
    }
    if (data.generation !== undefined) {
      generation = data.generation;
      // The remainder keeps its old utterance id, so it cannot start
      // another command after a keyboard edit or a stop.
      if (data.discard) return;
      near.reset();
      segments.reset();
      vad.reset();
      return;
    }
    try {
      for (const event of vad.push(data)) event.free();
      const event = segments.push(data, vad.isSpeaking, vad.lastProbability);
      const id = near.push(data, vad.lastProbability, event?.type === "speech" ? event.id : undefined, event?.type === "final");
      if (id) self.postMessage({ type: "near", generation, id });
      if (!event) return;
      if (event.type === "partial" && !event.endpoint) event.samples = near.preview(event.samples);
      const transfer = event.type === "speech" ? [] : [event.samples.buffer];
      self.postMessage({ generation, ...event }, { transfer });
    } catch (error) {
      channel.close();
      self.postMessage({ type: "error", error: error instanceof Error ? error.message : "vad-failed" });
    }
  };
  self.postMessage({ type: "ready" });
}
self.onmessage = ({ data }: MessageEvent<MessagePort>) => {
  void prepare(data).catch(() => self.postMessage({ type: "error", error: "vad-failed" }));
};

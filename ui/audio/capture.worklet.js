// The browser mixes to mono before this node. Integrate across fractional
// input samples using integer ticks so 44.1 and 48 kHz clocks don't drift.
// No recognition, network or microphone playback in the rendering thread.
class DiveCapture extends AudioWorkletProcessor {
  constructor() {
    super();
    this.muted = true;
    this.port.onmessage = ({ data }) => {
      if (data.discard) {
        // Keep the physical capture and resampler continuous.
        this.channel.postMessage(data);
        return;
      }
      if (data.channel) this.channel = data.channel;
      this.muted = data.muted;
      this.frame = new Float32Array(512);
      this.offset = this.sum = this.ticks = 0;
      this.expected = undefined;
      this.channel.postMessage({ generation: data.generation });
    };
  }

  process(inputs) {
    if (this.muted) return true;
    const input = inputs[0][0];
    if (this.expected !== undefined && (!input || this.expected !== currentFrame)) {
      this.channel.postMessage({ error: "incomplete-audio" });
      return false;
    }
    if (!input) return true;
    this.expected = currentFrame + input.length;
    for (let i = 0; i < input.length; i++) {
      let left = 16000;
      while (left > 0) {
        const ticks = Math.min(left, sampleRate - this.ticks);
        this.sum += input[i] * ticks;
        this.ticks += ticks;
        left -= ticks;
        if (this.ticks === sampleRate) {
          this.frame[this.offset++] = this.sum / sampleRate;
          this.ticks = this.sum = 0;
          if (this.offset === this.frame.length) {
            this.channel.postMessage(this.frame, [this.frame.buffer]);
            this.frame = new Float32Array(512);
            this.offset = 0;
          }
        }
      }
    }
    return true;
  }
}
registerProcessor("dive-capture", DiveCapture);

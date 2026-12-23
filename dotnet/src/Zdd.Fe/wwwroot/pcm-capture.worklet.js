// Mic capture worklet: Float32 input -> PCM16 little-endian mono @ 24 kHz, posted as 40 ms (960 sample) frames.
// Resamples linearly when the AudioContext does not run at 24 kHz.
const TARGET_RATE = 24000;
const FRAME_SAMPLES = 960;

class PcmCaptureProcessor extends AudioWorkletProcessor {
  constructor() {
    super();
    this.step = sampleRate / TARGET_RATE; // input samples consumed per output sample
    this.pos = 0; // next output position relative to the current block start, in [-1, length)
    this.prev = 0; // last input sample of the previous block (for interpolation across blocks)
    this.frame = new Int16Array(FRAME_SAMPLES);
    this.filled = 0;
  }

  process(inputs) {
    const channel = inputs[0] && inputs[0][0];
    if (channel && channel.length > 0) {
      if (this.step === 1) {
        this.copy(channel);
      } else {
        this.resample(channel);
      }
    }
    return true;
  }

  copy(input) {
    for (let i = 0; i < input.length; i++) {
      this.push(input[i]);
    }
  }

  resample(input) {
    const last = input.length - 1;
    while (this.pos < last) {
      const idx = Math.floor(this.pos);
      const frac = this.pos - idx;
      const s0 = idx < 0 ? this.prev : input[idx];
      const s1 = input[idx + 1];
      this.push(s0 + (s1 - s0) * frac);
      this.pos += this.step;
    }
    this.pos -= input.length;
    this.prev = input[last];
  }

  push(sample) {
    const s = sample < -1 ? -1 : sample > 1 ? 1 : sample;
    this.frame[this.filled++] = s < 0 ? s * 0x8000 : s * 0x7fff;
    if (this.filled === FRAME_SAMPLES) {
      this.port.postMessage(this.frame.buffer, [this.frame.buffer]);
      this.frame = new Int16Array(FRAME_SAMPLES);
      this.filled = 0;
    }
  }
}

registerProcessor('pcm-capture', PcmCaptureProcessor);

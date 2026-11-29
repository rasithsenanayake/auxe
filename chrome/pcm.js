class PcmOutput extends AudioWorkletProcessor {
  constructor() {
    super();
    this.samples = new Int16Array(2048);
    this.offset = 0;
    this.port.onmessage = ({ data }) => {
      this.capture = data;
      this.offset = 0;
    };
  }

  process([input], [output]) {
    const [left, right = left] = input;
    if (!left) return true;
    output[0].set(left);
    output[1].set(right);
    if (!this.capture) return true;
    for (let frame = 0; frame < left.length; frame++) {
      this.samples[this.offset++] = Math.max(-1, Math.min(1, left[frame])) * 32767;
      this.samples[this.offset++] = Math.max(-1, Math.min(1, right[frame])) * 32767;
      if (this.offset === this.samples.length) {
        this.port.postMessage(this.samples);
        this.offset = 0;
      }
    }
    return true;
  }
}

registerProcessor("auxe-pcm", PcmOutput);

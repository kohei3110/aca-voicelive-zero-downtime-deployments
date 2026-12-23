(() => {
  const probe = window.__scaleInProbe = { samples: [], errors: [] };
  const meters = [];
  const connect = AudioNode.prototype.connect;
  const tap = (node) => {
    const ctx = node.context;
    const analyser = ctx.createAnalyser();
    analyser.fftSize = 1024;
    const sink = ctx.createGain();
    sink.gain.value = 0;
    connect.call(node, analyser);
    connect.call(analyser, sink);
    connect.call(sink, ctx.destination);
    meters.push({ ctx, analyser, values: new Float32Array(analyser.fftSize) });
  };
  AudioNode.prototype.connect = function (destination, ...args) {
    if (destination instanceof AudioDestinationNode) tap(this);
    return connect.call(this, destination, ...args);
  };
  const descriptor = Object.getOwnPropertyDescriptor(HTMLMediaElement.prototype, 'srcObject');
  Object.defineProperty(HTMLMediaElement.prototype, 'srcObject', {
    ...descriptor,
    set(stream) {
      descriptor.set.call(this, stream);
      if (this.id !== 'remote-audio' || !stream) return;
      try {
        const ctx = new AudioContext();
        const source = ctx.createMediaStreamSource(stream);
        tap(source);
        ctx.resume().catch(err => probe.errors.push(String(err)));
      } catch (err) {
        probe.errors.push(String(err));
      }
    },
  });
  setInterval(() => {
    const state = window.__zdd?.state;
    if (!state || state.status === 'idle') return;
    let rms = 0;
    for (const meter of meters) {
      if (meter.ctx.state !== 'running') continue;
      meter.analyser.getFloatTimeDomainData(meter.values);
      rms = Math.max(rms, Math.sqrt(meter.values.reduce((sum, v) => sum + v * v, 0) / meter.values.length));
    }
    probe.samples.push({
      at: Date.now(), rms, status: state.status, replica: state.replica,
      revision: state.revision, migrations: state.migrations, reconnects: state.reconnects,
      bytes: state.audioBytesReceived, partial: Boolean(state.partialAssistant),
    });
  }, 100);
})();

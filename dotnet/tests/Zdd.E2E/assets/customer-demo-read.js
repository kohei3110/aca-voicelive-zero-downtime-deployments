(() => {
  const seen = new WeakSet();
  let answers = 0, cursor = 0, lastNonSilentAt = 0;
  window.__readCustomerDemo = () => {
    const state = window.__zdd.state, probe = window.__scaleInProbe;
    const samples = probe.samples.slice(cursor);
    cursor = probe.samples.length;
    const assistant = window.__zdd.transcripts.filter(t => t.role === 'assistant');
    // The FE retains only 500 transcripts; array length is not a lifetime response counter.
    for (const entry of assistant) {
      if (seen.has(entry)) continue;
      seen.add(entry);
      answers++;
    }
    lastNonSilentAt = Math.max(lastNonSilentAt, ...samples.filter(x => x.rms > 0.001).map(x => x.at));
    return {
      ...state, answers,
      lastUser: window.__zdd.transcripts.filter(t => t.role === 'user').at(-1)?.text || '',
      lastAssistant: assistant.at(-1)?.text || '',
      lastNonSilentAt,
      nonConnectedSample: samples.some(x => x.status !== 'connected'),
      probeErrors: probe.errors,
    };
  };
})();

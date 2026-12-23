const assert = require("node:assert/strict");
const {readFileSync} = require("node:fs");
const {test} = require("node:test");
const vm = require("node:vm");

const html = readFileSync(new URL("../../demo.html", `file://${__filename}`), "utf8");
const script = [...html.matchAll(/<script>([\s\S]*?)<\/script>/g)].at(-1)[1];
const tick = () => new Promise(resolve => setImmediate(resolve));

function browser({rate = 24000, getUserMedia} = {}) {
  const elements = new Map(), sent = [], tracks = [], contexts = [];
  function element() {
    return {
      children: [], textContent: "", value: "",
      setAttribute() {},
      append(...items) { this.children.push(...items); },
      prepend(item) { this.children.unshift(item); },
      replaceChildren() { this.children = []; },
    };
  }
  function track() {
    const value = {stopped: false, stop() { this.stopped = true; }};
    tracks.push(value);
    return value;
  }
  const stream = () => {
    const microphone = track();
    return {getTracks: () => [microphone]};
  };
  const node = () => ({connect() {}, disconnect() { this.disconnected = true; }});
  class AudioContext {
    constructor() {
      this.sampleRate = rate;
      this.state = "running";
      contexts.push(this);
    }
    async resume() {}
    async close() { this.state = "closed"; }
    createMediaStreamSource() { return node(); }
    createScriptProcessor(size) { return {...node(), size}; }
    createGain() { return {...node(), gain: {value: 1}}; }
    createBuffer(_channels, size) { return {getChannelData: () => new Float32Array(size)}; }
    createBufferSource() {
      return {...node(), start() {}, stop() { this.stopped = true; this.onended?.(); }};
    }
  }
  class WebSocket {
    static OPEN = 1;
    constructor() { this.readyState = 0; }
    send(value) { sent.push(JSON.parse(value)); }
    close() { this.readyState = 3; this.onclose?.(); }
  }
  const context = vm.createContext({
    AudioContext, WebSocket, Float32Array, Uint8Array, Int16Array, ArrayBuffer, DataView,
    document: {
      getElementById(id) {
        if (!elements.has(id)) elements.set(id, element());
        return elements.get(id);
      },
      querySelectorAll: () => [],
      createElement: element,
      createTextNode: text => text,
    },
    navigator: {mediaDevices: {getUserMedia: getUserMedia || (async () => stream())}},
    location: {protocol: "https:", host: "demo.example"},
    crypto: {randomUUID: () => "test-session"},
    fetch: async () => ({ok: false}),
    setTimeout, clearTimeout, btoa, atob,
  });
  vm.runInContext(script, context);
  const read = expression => vm.runInContext(expression, context);
  const message = (connection, value) => connection.onmessage({data: JSON.stringify(value)});
  async function open() {
    await elements.get("connect").onclick();
    const connection = read("socket");
    connection.readyState = WebSocket.OPEN;
    return connection;
  }
  async function connect() {
    const connection = await open();
    await message(connection, {type: "relay.ready"});
    return connection;
  }
  function feed(ms, amplitude) {
    const recording = read("recorder");
    assert.ok(recording, "microphone must be active");
    const samples = new Float32Array(recording.node.size).fill(amplitude);
    for (let elapsed = 0; elapsed < ms; elapsed += samples.length * 1000 / rate) {
      recording.node.onaudioprocess({inputBuffer: {getChannelData: () => samples}});
    }
  }
  return {elements, sent, tracks, contexts, stream, read, open, connect, message, feed};
}

test("relay readiness starts hands-free VAD; silence and short noise do not send", async () => {
  const ui = browser();
  const connection = await ui.open();
  await ui.message(connection, {type: "front.ready", revision: "front-v1"});
  assert.equal(ui.read("recorder"), null);
  assert.equal(ui.elements.get("record").disabled, true);
  await ui.message(connection, {type: "relay.ready"});
  assert.equal(ui.tracks.length, 1);
  ui.feed(2000, 0.005);
  ui.feed(40, 0.1);
  ui.feed(1000, 0);
  assert.equal(ui.sent.length, 0);
  assert.ok(ui.read("recorder.prefixSamples") < 24000 * 0.3 + 1024);
  ui.feed(300, 0.1);
  ui.feed(400, 0);
  assert.equal(ui.sent.length, 0, "a short pause must not end the utterance");
  ui.feed(210, 0);
  assert.equal(ui.sent.length, 1);
  assert.equal(ui.sent[0].type, "audio");
  const pcm = Buffer.from(ui.sent[0].audio, "base64");
  assert.equal(pcm.length % 2, 0);
  assert.equal(pcm.readInt16LE(0), 0, "pre-roll must retain the start of the utterance");
  assert.ok([...pcm].some(value => value !== 0));
  assert.equal(ui.read("busy"), true);
});

test("input waits for actual playback completion, then resumes without a button", async () => {
  const ui = browser();
  const connection = await ui.connect();
  ui.feed(300, 0.1);
  ui.feed(650, 0);
  ui.feed(1000, 0.1);
  assert.equal(ui.sent.length, 1, "input while awaiting a response must be ignored");
  const response = ui.message(connection, {
    type: "audio_response", input_transcript: "hello", text: "hi",
    audio: "AQACAA==", sample_rate: 24000,
  });
  await tick();
  assert.ok(ui.read("playbackSource"));
  assert.equal(ui.read("busy"), true);
  ui.feed(1000, 0.1);
  ui.feed(650, 0);
  assert.equal(ui.sent.length, 1, "speaker audio must not become a new utterance");
  ui.read("playbackSource").onended();
  await response;
  assert.equal(ui.read("busy"), false);
  ui.feed(300, 0.1);
  ui.feed(650, 0);
  assert.equal(ui.sent.length, 2);
});

test("continuous speech is capped at ten seconds and resampled to PCM16 / 24 kHz", async () => {
  const ui = browser({rate: 48000});
  await ui.connect();
  ui.feed(11000, 0.1);
  assert.equal(ui.sent.length, 1);
  const pcm = Buffer.from(ui.sent[0].audio, "base64");
  assert.equal(pcm.length, 24000 * 2 * 10);
  assert.equal(pcm.readInt16LE(0), Math.round(new Float32Array([0.1])[0] * 32767));
});

test("muting discards unfinished speech, releases the mic, and permits re-enabling", async () => {
  const ui = browser();
  await ui.connect();
  const recording = ui.read("recorder");
  ui.feed(300, 0.1);
  await ui.elements.get("record").onclick();
  assert.equal(ui.sent.length, 0);
  assert.equal(ui.read("recorder"), null);
  assert.equal(ui.tracks[0].stopped, true);
  assert.equal(recording.context.state, "closed");
  assert.equal(recording.node.onaudioprocess, null);
  assert.equal(recording.silent.disconnected, true);
  await ui.elements.get("record").onclick();
  ui.feed(1000, 0);
  assert.equal(ui.sent.length, 0, "unfinished speech must not survive unmuting");
  ui.feed(300, 0.1);
  ui.feed(650, 0);
  assert.equal(ui.sent.length, 1);
});

test("permission denial is visible and text input remains usable", async () => {
  const ui = browser({getUserMedia: async () => { throw new Error("Permission denied"); }});
  await ui.connect();
  assert.equal(ui.read("recorder"), null);
  assert.equal(ui.elements.get("message").disabled, false);
  assert.equal(ui.elements.get("record").disabled, false);
  assert.ok(ui.elements.get("events").children.some(item =>
    item.children.some(text => typeof text === "string" && text.includes("Permission denied"))));
  ui.elements.get("message").value = "hello";
  ui.elements.get("messageForm").onsubmit({preventDefault() {}});
  assert.deepEqual(ui.sent, [{type: "say", text: "hello"}]);
});

test("a late microphone permission result cannot reopen a disconnected session", async () => {
  let grant;
  const ui = browser({getUserMedia: () => new Promise(resolve => { grant = resolve; })});
  const connection = await ui.open();
  const starting = ui.message(connection, {type: "relay.ready"});
  await tick();
  connection.close();
  grant(ui.stream());
  await starting;
  assert.equal(ui.read("recorder"), null);
  assert.equal(ui.read("socket"), null);
  assert.equal(ui.read("microphoneStarting"), false);
  assert.equal(ui.tracks[0].stopped, true);
});

test("disconnect stops playback and recording without submitting unfinished audio", async () => {
  const ui = browser();
  const connection = await ui.connect();
  const response = ui.message(connection, {
    type: "audio_response", text: "hi", audio: "AQACAA==", sample_rate: 24000,
  });
  await tick();
  const output = ui.read("playbackSource");
  await ui.elements.get("disconnect").onclick();
  await response;
  assert.equal(output.stopped, true);
  assert.equal(ui.tracks[0].stopped, true);
  assert.equal(ui.read("socket"), null);
  assert.equal(ui.read("recorder"), null);
  assert.equal(ui.sent.length, 0);
});

test("release comparison distinguishes a live conversation from a sampled request", async () => {
  const ui = browser();
  const state = {
    release: "v2", revision: "front-v2", summary_implemented: true,
    entitled: true, summary_flag: true, summary_available: true,
    tenant_id: "tenant-a", configuration_applied_at: "2026-12-09T00:00:00Z",
    refresh_interval_seconds: 5, summary_failure: false, app_failure: false,
    last_refresh_error: null,
  };
  ui.read("renderState")({...state, revision: "front-v1", release: "v1"});
  const connection = await ui.open();
  await ui.message(connection, {type: "front.ready", revision: "front-v1"});
  await ui.message(connection, {type: "relay.ready"});
  assert.match(ui.elements.get("routeObservation").textContent, /同じリビジョン/);
  ui.read("renderState")(state);
  assert.equal(ui.elements.get("socketRevision").textContent, "front-v1");
  assert.equal(ui.elements.get("revision").textContent, "front-v2");
  assert.match(ui.elements.get("routeObservation").textContent, /別のリビジョン/);
  assert.equal(ui.elements.get("implemented").textContent, "実装あり");
  assert.equal(ui.elements.get("flag").textContent, "公開 ON");
  assert.equal(ui.elements.get("availability").textContent, "利用可能");
  ui.read("clearState")();
  assert.match(ui.elements.get("routeObservation").textContent, /比較できません/);
  assert.equal(ui.elements.get("availability").textContent, "取得できていません");
  assert.equal(ui.elements.get("summarize").disabled, true);
  connection.close();
  assert.equal(ui.elements.get("socketRevision").textContent, "—");
  assert.equal(ui.elements.get("conversationRoute").textContent, "未接続");
});

test("summary explanation respects implementation, contract and flag independently", () => {
  const ui = browser();
  const state = {
    release: "v2", revision: "front-v2", summary_implemented: true,
    entitled: true, summary_flag: true, summary_available: true,
    tenant_id: "tenant-a", configuration_applied_at: "2026-12-09T00:00:00Z",
    refresh_interval_seconds: 5, summary_failure: false, app_failure: false,
    last_refresh_error: null,
  };
  ui.read("renderState")({...state, summary_implemented: false, summary_available: false});
  assert.equal(ui.elements.get("implemented").textContent, "実装なし");
  assert.match(ui.elements.get("summaryReason").textContent, /v1/);
  ui.read("renderState")({...state, entitled: false, summary_available: false});
  assert.equal(ui.elements.get("entitlement").textContent, "契約なし");
  assert.match(ui.elements.get("summaryReason").textContent, /契約がない/);
  ui.read("renderState")({...state, summary_flag: false, summary_available: false});
  assert.equal(ui.elements.get("flag").textContent, "公開 OFF");
  assert.match(ui.elements.get("summaryReason").textContent, /まだ公開されていません/);
});

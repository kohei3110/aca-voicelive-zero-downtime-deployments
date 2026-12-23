// Voice Live zero-downtime release demo — browser client (single module; no build step).
//
// Sections: constants / helpers / store / BFF client / audio engine / sessions (base, WebSocket, WebRTC) / UI / bootstrap.
// Kept as one file on purpose: static assets are cached for a few minutes, so splitting modules could mix versions.

// ---------------------------------------------------------------------------
// Constants
// ---------------------------------------------------------------------------

const SAMPLE_RATE = 24000;
const WORKLET_URL = new URL('./pcm-capture.worklet.js', import.meta.url).href;
const MIC_CONSTRAINTS = { audio: { channelCount: 1, echoCancellation: true, noiseSuppression: true } };

const MAX_EVENTS = 200;
const MAX_TRANSCRIPTS = 500;
const LOCAL_ECHO_WINDOW_MS = 3000;

const HTTP_TIMEOUT_MS = 15000;
const PING_INTERVAL_MS = 5000;
const SOCKET_LIVENESS_TIMEOUT_MS = 15000;
const READY_TIMEOUT_MS = 15000;
const MIGRATION_OPEN_TIMEOUT_MS = 10000;
const RING_MAX_FRAMES = 50; // ~2 s of 40 ms mic frames
const OLD_SOCKET_CLOSE_DELAY_MS = 500;
const PLAYBACK_LEAD_S = 0.05;

const RECONNECT_MIN_MS = 500;
const RECONNECT_MAX_MS = 8000;
const RECONNECT_GIVE_UP_MS = 60000;

const ICE_GATHER_TIMEOUT_MS = 3000;
const RTC_CONNECT_TIMEOUT_MS = 15000;
const DATA_CHANNEL_OPEN_TIMEOUT_MS = 10000;
const STATS_INTERVAL_MS = 1000;
const HEARTBEAT_INTERVAL_MS = 10000;
const FAREWELL_TIMEOUT_MS = 5000; // final heartbeat / hangup on Stop
const MAX_PENDING_ITEMS = 200;
const MIGRATION_IDLE_WAIT_MS = 8000; // how long the live call may stay busy before we switch anyway
const MIGRATION_DEADLINE_MARGIN_MS = 1500;
const PLAYBACK_CONFIRM_TIMEOUT_MS = 3000;

const PATTERNS = {
  p1: { ws: true, description: 'WebSocket 3段中継: ブラウザ → BFF → BE → Voice Live' },
  p2: { ws: true, description: 'BFFがVoice Live接続を保持する WebSocket 構成' },
  p3a: { ws: false, description: 'WebRTC直結 (HTTPシグナリングのみ)' },
  p3b: { ws: false, description: 'WebRTC直結 + sideband制御WebSocket (BE)' },
  p4: { ws: false, description: 'p3b + sideband付け替え (BE入れ替え時も通話を継続)' },
};

const TOKEN_STORAGE_KEY = 'zdd.demoToken';

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

function errorMessage(err) {
  return err instanceof Error ? err.message : String(err);
}

function clip(text, max = 120) {
  const value = String(text ?? '');
  return value.length > max ? `${value.slice(0, max)}…` : value;
}

function safeJson(value) {
  try {
    return JSON.stringify(value) ?? '';
  } catch {
    return '';
  }
}

function parseJson(raw) {
  try {
    const value = JSON.parse(raw);
    return value !== null && typeof value === 'object' ? value : null;
  } catch {
    return null;
  }
}

function withTimeout(promise, ms, message) {
  let id;
  const timeout = new Promise((_, reject) => {
    id = setTimeout(() => reject(new Error(message)), ms);
  });
  return Promise.race([promise, timeout]).finally(() => clearTimeout(id));
}

function bytesToBase64(bytes) {
  const CHUNK = 0x8000;
  let binary = '';
  for (let i = 0; i < bytes.length; i += CHUNK) {
    binary += String.fromCharCode.apply(null, bytes.subarray(i, i + CHUNK));
  }
  return btoa(binary);
}

function base64ToBytes(base64) {
  const binary = atob(base64);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) {
    bytes[i] = binary.charCodeAt(i);
  }
  return bytes;
}

function stopStream(stream) {
  for (const track of stream.getTracks()) {
    track.stop();
  }
}

function generateConversationId() {
  const prefix = config.conversationIdPrefix === 'cx-' ? 'cx-' : 'c-';
  return prefix + crypto.randomUUID().replaceAll('-', '');
}

function isWebRtcPattern(pattern) {
  return !PATTERNS[pattern].ws;
}

// ---------------------------------------------------------------------------
// Store: observable state, event log, transcripts (all exposed through window.__zdd)
// ---------------------------------------------------------------------------

const INITIAL_STATE = Object.freeze({
  status: 'idle', // idle | connecting | connected | reconnecting | stopped | error
  ready: false,
  pattern: 'p1',
  conversationId: '',
  generation: 0,
  revision: '',
  replica: '',
  callId: '',
  expiresAt: '',
  migrations: 0,
  migrationInProgress: false,
  switchGapMs: null,
  reconnects: 0,
  restoredItems: 0,
  audioBytesReceived: 0,
  partialAssistant: '',
  lastError: '',
  heartbeats: 0, // successful heartbeats (WebRTC patterns)
  lastHeartbeatAt: null, // epoch ms
  lastMigrateReason: '',
});

const state = { ...INITIAL_STATE };
const events = []; // {t: epoch ms, type, summary}
const transcripts = []; // {role: 'user' | 'assistant', text, ...}
const eventCounts = {};
const recentLocalTexts = [];
const listeners = new Map();

function subscribe(name, fn) {
  if (!listeners.has(name)) listeners.set(name, new Set());
  listeners.get(name).add(fn);
}

function notify(name, ...args) {
  for (const fn of listeners.get(name) ?? []) {
    try {
      fn(...args);
    } catch (err) {
      console.error(`listener for "${name}" failed`, err);
    }
  }
}

function patchState(patch) {
  Object.assign(state, patch);
  notify('state');
}

function resetState(overrides) {
  Object.assign(state, INITIAL_STATE, overrides);
  notify('state');
}

function logEvent(type, summary = '') {
  const entry = { t: Date.now(), type, summary: String(summary) };
  events.push(entry);
  if (events.length > MAX_EVENTS) evictOldestEvent();
  eventCounts[type] = (eventCounts[type] ?? 0) + 1;
  notify('event', entry);
}

// Periodic heartbeats go first so a long call cannot push the rare, interesting events out of the log.
function evictOldestEvent() {
  const index = events.findIndex((e) => e.type === 'heartbeat');
  events.splice(index >= 0 ? index : 0, 1);
}

function addTranscript(role, text, extra = {}) {
  const clean = String(text ?? '').trim();
  if (!clean) return;
  const entry = { role, text: clean, ...extra };
  transcripts.push(entry);
  if (transcripts.length > MAX_TRANSCRIPTS) transcripts.splice(0, transcripts.length - MAX_TRANSCRIPTS);
  notify('transcript', entry);
}

// Typed text is shown immediately; a server echo of the same text (transcript.user) must not add a duplicate line.
function addLocalUserText(text) {
  recentLocalTexts.push({ text: text.trim(), at: Date.now() });
  if (recentLocalTexts.length > 10) recentLocalTexts.shift();
  addTranscript('user', text, { local: true });
}

// Returns false when the text was only the echo of something typed locally.
function addUserTranscript(text, seq) {
  const clean = String(text ?? '').trim();
  const now = Date.now();
  const index = recentLocalTexts.findIndex((e) => e.text === clean && now - e.at < LOCAL_ECHO_WINDOW_MS);
  if (index >= 0) {
    recentLocalTexts.splice(index, 1);
    return false;
  }
  addTranscript('user', clean, { seq });
  return true;
}

function clearTranscripts() {
  transcripts.length = 0;
  recentLocalTexts.length = 0;
  notify('transcripts-cleared');
}

function isQuietType(type) {
  return type === 'audio' || type === 'pong' || type.endsWith('.delta');
}

// Summaries are whitelisted per type so tickets / resume tokens / audio payloads never reach the log.
function summarize(msg) {
  switch (msg.type) {
    case 'session.ready':
      return `generation=${msg.generation} revision=${msg.revision} replica=${msg.replica} restored=${msg.restoredItems ?? 0}`;
    case 'session.migrating':
      return `reason=${msg.reason} deadlineMs=${msg.deadlineMs}`;
    case 'tool.call':
      return `${msg.name} ${clip(safeJson(msg.args))}`;
    case 'tool.result':
      return `${msg.name} ${clip(safeJson(msg.result))}`;
    case 'error':
      return `${msg.code ?? msg.error?.code ?? ''} ${msg.message ?? msg.error?.message ?? ''}`.trim();
    default:
      return clip(msg.text ?? msg.transcript ?? '');
  }
}

function logIncoming(msg) {
  const type = typeof msg.type === 'string' ? msg.type : 'unknown';
  if (!isQuietType(type)) logEvent(type, summarize(msg));
}

// ---------------------------------------------------------------------------
// BFF client
// ---------------------------------------------------------------------------

class AuthError extends Error {}

class HttpResponseError extends Error {
  constructor(message, status, retryAfterMs = null) {
    super(message);
    this.status = status;
    this.retryAfterMs = retryAfterMs;
  }
}

// The server no longer knows the call (404) or reports it as closed.
class CallEndedError extends Error {}

async function fetchWithTimeout(url, init, timeoutMs, what) {
  const controller = new AbortController();
  const id = setTimeout(() => controller.abort(), timeoutMs);
  try {
    return await fetch(url, { ...init, signal: controller.signal });
  } catch (err) {
    if (err?.name === 'AbortError') throw new Error(`${what}: ${timeoutMs}ms 以内に応答がありません`);
    throw err;
  } finally {
    clearTimeout(id);
  }
}

function checkResponse(res, what) {
  if (res.status === 401 || res.status === 403) {
    throw new AuthError(`${what}: 認証に失敗しました (HTTP ${res.status})。デモトークンを確認してください`);
  }
  if (!res.ok) {
    const retryAfterMs = parseRetryAfter(res.headers.get('Retry-After'));
    const hint = retryAfterMs === null ? '' : `。Retry-After を尊重し、${Math.ceil(retryAfterMs / 1000)}秒後に再試行してください`;
    throw new HttpResponseError(`${what}: HTTP ${res.status}${hint}`, res.status, retryAfterMs);
  }
}

function parseRetryAfter(value) {
  if (!value) return null;
  const seconds = Number(value);
  if (Number.isFinite(seconds)) return Math.max(0, seconds * 1000);
  const date = Date.parse(value);
  return Number.isNaN(date) ? null : Math.max(0, date - Date.now());
}

async function fetchWithRateLimitRetry(fetchFn) {
  const started = Date.now();
  let lastRateLimit = null;
  for (let attempt = 0; ; attempt++) {
    const remaining = 30000 - (Date.now() - started);
    if (remaining <= 0) return lastRateLimit;
    const res = await fetchFn(remaining);
    if (res.status !== 429) return res;
    lastRateLimit = res;
    const requestedDelay = parseRetryAfter(res.headers.get('Retry-After')) ?? (attempt + 1) * 1000;
    const budgetRemaining = 30000 - (Date.now() - started);
    if (attempt >= 2 || requestedDelay > budgetRemaining) return res;
    await new Promise(resolve => setTimeout(resolve, requestedDelay));
  }
}

function bearer(token) {
  return { Authorization: `Bearer ${token}` };
}

function resolveBase(bffBaseUrl) {
  return (bffBaseUrl || location.origin).replace(/\/+$/, '');
}

function toWebSocketBase(base) {
  return base.replace(/^http/i, 'ws'); // http -> ws, https -> wss
}

async function requestTicket({ base, token, pattern, conversationId }) {
  const body = { pattern };
  if (conversationId) body.conversationId = conversationId;
  const res = await fetchWithTimeout(
    `${base}/api/tickets`,
    { method: 'POST', headers: { ...bearer(token), 'Content-Type': 'application/json' }, body: JSON.stringify(body) },
    HTTP_TIMEOUT_MS,
    'ticket',
  );
  checkResponse(res, 'ticket');
  const data = await res.json();
  if (!data?.ticket) throw new Error('ticket: 応答に ticket が含まれていません');
  return data;
}

function readServerHeaders(res) {
  const headerMap = {
    'X-Conversation-Id': 'conversationId',
    'X-Call-Id': 'callId',
    'X-Revision': 'revision',
    'X-Replica': 'replica',
    'X-Expires-At': 'expiresAt',
  };
  const info = {};
  for (const [header, key] of Object.entries(headerMap)) {
    const value = res.headers.get(header);
    if (value) info[key] = value;
  }
  return info;
}

function backoffDelay(attempt) {
  const base = Math.min(RECONNECT_MAX_MS, RECONNECT_MIN_MS * 2 ** attempt);
  return Math.min(RECONNECT_MAX_MS, Math.round(base * (0.75 + Math.random() * 0.5)));
}

// Resolves 'ok' | 'gave-up' | 'stopped'; rethrows AuthError (retrying cannot fix a bad token).
async function retryWithBackoff({ attemptFn, isStopped, delay, onRetry }) {
  const startedAt = performance.now();
  let serverDelay = null;
  for (let attempt = 0; !isStopped(); attempt++) {
    const remaining = RECONNECT_GIVE_UP_MS - (performance.now() - startedAt);
    if (remaining <= 0) return 'gave-up';
    if (serverDelay !== null && serverDelay > remaining) throw new HttpResponseError('再接続先から Retry-After が指定されたため、自動再試行を停止しました', 429, serverDelay);
    await delay(Math.min(serverDelay ?? backoffDelay(attempt), remaining));
    serverDelay = null;
    if (isStopped()) break;
    try {
      await attemptFn();
      return 'ok';
    } catch (err) {
      if (err instanceof AuthError) throw err;
      onRetry(err);
      if (err instanceof HttpResponseError && err.status === 429 && err.retryAfterMs !== null)
        serverDelay = err.retryAfterMs;
    }
  }
  return 'stopped';
}

// ---------------------------------------------------------------------------
// Audio engine (WebSocket patterns): mic capture -> PCM16 frames, PCM16 playback with barge-in
// ---------------------------------------------------------------------------

const UNLOCK_EVENTS = ['pointerdown', 'keydown'];

class AudioEngine {
  constructor({ onFrame, onInfo }) {
    this.onFrame = onFrame;
    this.onInfo = onInfo;
    this.ctx = null;
    this.master = null;
    this.mic = null; // { stream, source, node, sink }
    this.micWanted = false;
    this.reconciling = false;
    this.closed = false;
    this.sources = new Set();
    this.nextStartTime = 0;
    this.unlockHandler = null;
  }

  // Call synchronously from the Start click so the AudioContext is allowed to run.
  init() {
    if (this.ctx) return;
    try {
      this.ctx = new AudioContext({ sampleRate: SAMPLE_RATE, latencyHint: 'interactive' });
    } catch (err) {
      this.onInfo('audio.context', `24kHz指定を使えないため既定レートで動作します (${errorMessage(err)})`);
      this.ctx = new AudioContext({ latencyHint: 'interactive' });
    }
    this.master = this.ctx.createGain();
    this.master.connect(this.ctx.destination);
    this.ctx.onstatechange = () => this.handleStateChange();
    this.unlockIfSuspended();
  }

  handleStateChange() {
    this.onInfo('audio.state', `${this.ctx.state} (sampleRate=${this.ctx.sampleRate})`);
    if (this.ctx.state === 'running') this.disarmUnlock();
  }

  unlockIfSuspended() {
    if (this.ctx.state === 'running') return;
    this.ctx.resume().catch(() => {});
    if (this.unlockHandler) return;
    this.onInfo('audio.state', 'AudioContext が suspended です。ページをクリックすると有効になります');
    this.unlockHandler = () => this.ctx?.resume().catch(() => {});
    for (const type of UNLOCK_EVENTS) document.addEventListener(type, this.unlockHandler, true);
  }

  disarmUnlock() {
    if (!this.unlockHandler) return;
    for (const type of UNLOCK_EVENTS) document.removeEventListener(type, this.unlockHandler, true);
    this.unlockHandler = null;
  }

  // Mic on/off can be toggled while running; reconcile() converges on the latest wish even if toggled mid-open.
  setMic(enabled) {
    this.micWanted = enabled;
    return this.reconcileMic();
  }

  async reconcileMic() {
    if (this.reconciling) return;
    this.reconciling = true;
    try {
      while (!this.closed && this.micWanted !== Boolean(this.mic)) {
        if (this.micWanted) {
          await this.openMic();
        } else {
          this.closeMic();
        }
      }
    } finally {
      this.reconciling = false;
    }
  }

  async openMic() {
    const stream = await navigator.mediaDevices.getUserMedia(MIC_CONSTRAINTS);
    try {
      await this.ctx.audioWorklet.addModule(WORKLET_URL);
    } catch (err) {
      stopStream(stream);
      throw err;
    }
    if (this.closed || !this.micWanted) {
      stopStream(stream);
      return;
    }
    const source = this.ctx.createMediaStreamSource(stream);
    const node = new AudioWorkletNode(this.ctx, 'pcm-capture', {
      numberOfInputs: 1,
      numberOfOutputs: 1,
      outputChannelCount: [1],
    });
    const sink = this.ctx.createGain(); // muted sink keeps the worklet pulled by the graph
    sink.gain.value = 0;
    node.port.onmessage = (ev) => this.onFrame(bytesToBase64(new Uint8Array(ev.data)));
    source.connect(node);
    node.connect(sink);
    sink.connect(this.ctx.destination);
    this.mic = { stream, source, node, sink };
    this.onInfo('mic.on', `sampleRate=${this.ctx.sampleRate}`);
  }

  closeMic() {
    const mic = this.mic;
    if (!mic) return;
    this.mic = null;
    mic.node.port.onmessage = null;
    mic.source.disconnect();
    mic.node.disconnect();
    mic.sink.disconnect();
    stopStream(mic.stream);
    this.onInfo('mic.off', '');
  }

  // Returns the number of PCM bytes received (even when playback is skipped).
  play(base64) {
    const bytes = base64ToBytes(base64);
    const sampleCount = bytes.length >> 1;
    if (sampleCount === 0 || this.closed) return 0;
    if (this.ctx.state !== 'running') return sampleCount * 2; // suspended: drop instead of queueing unbounded audio
    const view = new DataView(bytes.buffer);
    const samples = new Float32Array(sampleCount);
    for (let i = 0; i < sampleCount; i++) {
      samples[i] = view.getInt16(i * 2, true) / 32768;
    }
    this.schedule(samples);
    return sampleCount * 2;
  }

  schedule(samples) {
    const buffer = this.ctx.createBuffer(1, samples.length, SAMPLE_RATE);
    buffer.copyToChannel(samples, 0);
    const source = this.ctx.createBufferSource();
    source.buffer = buffer;
    source.connect(this.master);
    const startAt = Math.max(this.nextStartTime, this.ctx.currentTime + PLAYBACK_LEAD_S);
    source.start(startAt);
    this.nextStartTime = startAt + buffer.duration;
    this.sources.add(source);
    source.onended = () => this.sources.delete(source);
  }

  // Barge-in: drop everything queued or playing.
  flushPlayback() {
    for (const source of this.sources) {
      source.onended = null;
      try {
        source.stop();
      } catch {
        // already stopped
      }
    }
    this.sources.clear();
    this.nextStartTime = 0;
  }

  close() {
    if (this.closed) return;
    this.closed = true;
    this.micWanted = false;
    this.closeMic();
    this.flushPlayback();
    this.disarmUnlock();
    if (this.ctx) {
      this.ctx.onstatechange = null;
      this.ctx.close().catch(() => {});
    }
  }
}

// ---------------------------------------------------------------------------
// Session base: stop / fail / tracked timers / reconnect orchestration
// ---------------------------------------------------------------------------

class BaseSession {
  constructor() {
    this.stopped = false;
    this.reconnecting = false;
    this.timeouts = new Set();
    this.intervals = new Set();
  }

  setTimer(fn, ms) {
    const id = setTimeout(() => {
      this.timeouts.delete(id);
      fn();
    }, ms);
    this.timeouts.add(id);
    return id;
  }

  delay(ms) {
    return new Promise((resolve) => this.setTimer(resolve, ms));
  }

  setRepeating(fn, ms) {
    const id = setInterval(fn, ms);
    this.intervals.add(id);
    return id;
  }

  clearTimer(id) {
    clearTimeout(id);
    this.timeouts.delete(id);
  }

  clearRepeating(id) {
    clearInterval(id);
    this.intervals.delete(id);
  }

  clearTimers() {
    for (const id of this.timeouts) clearTimeout(id);
    for (const id of this.intervals) clearInterval(id);
    this.timeouts.clear();
    this.intervals.clear();
  }

  shutdown() {
    this.stopped = true;
    this.clearTimers();
    this.releaseResources();
  }

  stop() {
    if (!this.stopped) this.shutdown();
    patchState({ status: 'stopped', ready: false, migrationInProgress: false, partialAssistant: '' });
    logEvent('session.stopped');
  }

  fail(err) {
    if (this.stopped) return;
    const message = errorMessage(err);
    this.shutdown();
    patchState({ status: 'error', ready: false, migrationInProgress: false, lastError: message });
    logEvent('error', message);
  }

  noteError(message) {
    patchState({ lastError: message });
  }

  beginReconnect(why, attemptFn) {
    if (this.stopped || this.reconnecting) return;
    this.reconnecting = true;
    patchState({ ready: false, status: 'reconnecting', migrationInProgress: false });
    logEvent('reconnect.start', why);
    this.runReconnect(attemptFn).finally(() => {
      this.reconnecting = false;
    });
  }

  async runReconnect(attemptFn) {
    try {
      const outcome = await retryWithBackoff({
        attemptFn,
        isStopped: () => this.stopped,
        delay: (ms) => this.delay(ms),
        onRetry: (err) => logEvent('reconnect.retry', errorMessage(err)),
      });
      if (outcome === 'ok') {
        patchState({ reconnects: state.reconnects + 1 });
        logEvent('reconnect.ok', `reconnects=${state.reconnects}`);
      } else if (outcome === 'gave-up') {
        this.fail(new Error('再接続に失敗しました (60秒で断念)'));
      }
    } catch (err) {
      this.fail(err);
    }
  }

  releaseResources() {}
}

// ---------------------------------------------------------------------------
// WebSocket patterns (p1 / p2)
// ---------------------------------------------------------------------------

class SocketLink {
  constructor(url, label, { onFrame, onClose }) {
    this.label = label;
    this.retired = false; // retired links are ignored (already replaced, or being torn down)
    this.ready = new Promise((resolve, reject) => {
      this.settleReady = { resolve, reject };
    });
    this.ready.catch(() => {}); // callers that never await it must not trigger unhandled rejections
    this.ws = new WebSocket(url);
    this.ws.onmessage = (ev) => this.handleMessage(ev, onFrame);
    this.ws.onerror = () => {}; // details are not exposed; onclose reports the failure
    this.ws.onclose = (ev) => {
      this.settleReady.reject(new Error(`WebSocket(${label}) が session.ready 前に閉じました (code ${ev.code})`));
      onClose(this, ev);
    };
  }

  handleMessage(ev, onFrame) {
    const msg = typeof ev.data === 'string' ? parseJson(ev.data) : null;
    if (!msg) return;
    if (msg.type === 'session.ready') this.settleReady.resolve(msg);
    onFrame(this, msg);
  }

  get isOpen() {
    return this.ws.readyState === WebSocket.OPEN;
  }

  send(frame) {
    if (!this.isOpen) return false;
    this.ws.send(JSON.stringify(frame));
    return true;
  }

  close(code = 1000, reason = '') {
    try {
      this.ws.close(code, reason);
    } catch {
      // already closing
    }
  }
}

class WsSession extends BaseSession {
  constructor({ base, token, pattern, conversationId, mic }) {
    super();
    this.base = base;
    this.token = token;
    this.pattern = pattern;
    this.conversationId = conversationId;
    this.micEnabled = mic;
    this.audio = new AudioEngine({
      onFrame: (data) => this.onMicFrame(data),
      onInfo: (type, summary) => logEvent(type, summary),
    });
    this.links = new Set();
    this.active = null;
    this.migration = null; // { t0, link }
    this.ring = [];
    this.lastAudioSentAt = null;
    this.gapProbe = null;
    this.pendingText = new Map();
    this.lastPongAt = Date.now();
  }

  async start() {
    patchState({ status: 'connecting', ready: false, lastError: '' });
    this.audio.init();
    this.setRepeating(() => {
      const link = this.active;
      if (!link || this.reconnecting) return;
      if (Date.now() - this.lastPongAt > SOCKET_LIVENESS_TIMEOUT_MS) {
        link.retired = true;
        link.close();
        this.handleConnectionLost('server heartbeat timed out');
      } else link.send({ type: 'ping' });
    }, PING_INTERVAL_MS);
    if (this.micEnabled) this.setMic(true);
    try {
      await this.connectOnce();
      return true;
    } catch (err) {
      if (!this.stopped) this.fail(err);
      return false;
    }
  }

  setMic(enabled) {
    this.micEnabled = enabled;
    this.audio.setMic(enabled).catch((err) => {
      if (this.stopped) return;
      logEvent('mic.error', errorMessage(err));
      this.noteError(`マイクを利用できません: ${errorMessage(err)}`);
    });
  }

  sendText(text) {
    const link = this.active;
    const eventId = crypto.randomUUID();
    if (!link || !link.send({ type: 'text', text, eventId })) {
      logEvent('text.error', '接続中のソケットがありません');
      return false;
    }
    this.pendingText.set(eventId, text);
    addLocalUserText(text);
    return true;
  }

  releaseResources() {
    this.migration = null;
    this.ring.length = 0;
    this.active = null;
    for (const link of this.links) {
      link.retired = true;
      link.close();
    }
    this.links.clear();
    this.audio.close();
  }

  // ----- connection -----

  wsUrl(param, value) {
    return `${toWebSocketBase(this.base)}/${this.pattern}/ws?${param}=${encodeURIComponent(value)}`;
  }

  openLink(url, label) {
    const link = new SocketLink(url, label, {
      onFrame: (l, msg) => this.onFrame(l, msg),
      onClose: (l, ev) => this.onLinkClose(l, ev),
    });
    this.links.add(link);
    logEvent('ws.open', `${label} /${this.pattern}/ws`);
    return link;
  }

  // Ticket -> WebSocket -> session.ready -> active. Used for the first connection and for every reconnect.
  async connectOnce() {
    const ticket = await requestTicket(this);
    if (this.stopped) throw new Error('接続が中断されました');
    if (ticket.conversationId) this.conversationId = ticket.conversationId;
    const link = this.openLink(this.wsUrl('ticket', ticket.ticket), 'S');
    try {
      const ready = await withTimeout(link.ready, READY_TIMEOUT_MS, 'session.ready がタイムアウトしました');
      if (this.stopped) throw new Error('接続が中断されました');
      this.active = link;
      this.applyReady(ready);
    } catch (err) {
      link.retired = true;
      link.close();
      throw err;
    }
  }

  applyReady(msg) {
    logIncoming(msg);
    patchState({
      ready: true,
      status: 'connected',
      generation: msg.generation ?? state.generation,
      revision: msg.revision ?? '',
      replica: msg.replica ?? '',
      expiresAt: msg.expiresAt ?? '',
      restoredItems: msg.restoredItems ?? 0,
      conversationId: msg.conversationId || this.conversationId,
    });
    if (msg.conversationId) this.conversationId = msg.conversationId;
    this.lastPongAt = Date.now();
    for (const [eventId, text] of this.pendingText)
      this.active?.send({ type: 'text', eventId, text });
  }

  onLinkClose(link, ev) {
    this.links.delete(link);
    if (this.stopped || link.retired || link !== this.active) return; // pending links report through link.ready
    logEvent('ws.close', `code=${ev.code} reason=${ev.reason || '-'}`);
    if (this.migration) {
      // The new socket may still take over; its outcome decides (see runMigration / failMigration).
      this.active = null;
      patchState({ ready: false, status: 'reconnecting' });
      return;
    }
    this.handleConnectionLost(`socket closed (code ${ev.code})`);
  }

  handleConnectionLost(why) {
    this.cancelMigration();
    this.active = null;
    this.beginReconnect(why, () => this.connectOnce());
  }

  // ----- incoming frames -----

  onFrame(link, msg) {
    if (this.stopped || link.retired) return;
    if (link !== this.active) {
      // Frames from a not-yet-active socket are ignored; only errors are surfaced.
      if (msg.type === 'error') logIncoming(msg);
      return;
    }
    this.handleActiveFrame(msg);
  }

  handleActiveFrame(msg) {
    if (msg.type === 'session.ready') {
      this.applyReady(msg);
      return;
    }
    logIncoming(msg);
    switch (msg.type) {
      case 'pong':
        this.lastPongAt = Date.now();
        break;
      case 'input.saved':
        this.pendingText.delete(msg.eventId);
        logEvent('input.saved', `seq=${msg.seq}`);
        break;
      case 'speech.started':
        this.audio.flushPlayback(); // barge-in
        break;
      case 'transcript.user':
        addUserTranscript(msg.text, msg.seq);
        break;
      case 'transcript.assistant':
        patchState({ partialAssistant: '' });
        addTranscript('assistant', msg.text, { seq: msg.seq });
        break;
      case 'transcript.assistant.delta':
        patchState({ partialAssistant: state.partialAssistant + String(msg.text ?? '') });
        break;
      case 'audio':
        this.playAudio(msg.data);
        break;
      case 'response.done':
        patchState({ partialAssistant: '' });
        break;
      case 'session.migrating':
        this.beginMigration(msg);
        break;
      case 'error':
        this.noteError(`${msg.code ?? 'error'}: ${msg.message ?? ''}`);
        break;
      default:
        break; // speech.stopped / tool.* / pong are log-only
    }
  }

  playAudio(data) {
    if (typeof data !== 'string' || data.length === 0) return;
    const received = this.audio.play(data);
    patchState({ audioBytesReceived: state.audioBytesReceived + received });
  }

  // ----- mic frames -----

  onMicFrame(data) {
    if (this.stopped) return;
    if (this.migration) this.bufferFrame(data);
    if (this.active) this.sendAudioFrame(this.active, data);
  }

  bufferFrame(data) {
    this.ring.push(data);
    if (this.ring.length > RING_MAX_FRAMES) this.ring.shift();
  }

  sendAudioFrame(link, data) {
    if (!link.send({ type: 'audio', data })) return;
    const now = performance.now();
    if (this.gapProbe && link === this.active) {
      patchState({ switchGapMs: Math.round(now - this.gapProbe.lastSentToA) });
      this.gapProbe = null;
    }
    this.lastAudioSentAt = now;
  }

  // ----- make-before-break migration -----

  beginMigration(msg) {
    if (this.migration) {
      logEvent('migration.ignored', '移行はすでに進行中です');
      return;
    }
    if (!msg.resumeToken) {
      logEvent('migration.failed', 'resumeToken がありません');
      return;
    }
    this.ring.length = 0;
    const link = this.openLink(this.wsUrl('resume', msg.resumeToken), 'B');
    const migration = { t0: performance.now(), link };
    this.migration = migration;
    patchState({ migrationInProgress: true });
    this.runMigration(migration);
  }

  async runMigration(migration) {
    const { link } = migration;
    try {
      const ready = await withTimeout(link.ready, MIGRATION_OPEN_TIMEOUT_MS, '新しいソケットが10秒以内に session.ready を返しませんでした');
      if (this.migration !== migration || this.stopped) {
        link.retired = true;
        link.close();
        return;
      }
      this.completeSwitch(migration, ready);
    } catch (err) {
      this.failMigration(migration, err);
    }
  }

  completeSwitch(migration, readyMsg) {
    const { link: next, t0 } = migration;
    const previous = this.active; // null when A already closed on its own
    this.gapProbe = this.lastAudioSentAt === null ? null : { lastSentToA: this.lastAudioSentAt };
    this.active = next;
    this.migration = null; // from here on live frames go straight to B
    this.flushRing(next);
    this.applyReady(readyMsg);
    patchState({ migrations: state.migrations + 1, migrationInProgress: false });
    logEvent('migration.done', `prepMs=${Math.round(performance.now() - t0)} generation=${state.generation}`);
    if (previous) this.retire(previous);
  }

  flushRing(link) {
    const frames = this.ring.splice(0, this.ring.length);
    for (const data of frames) this.sendAudioFrame(link, data);
  }

  retire(previous) {
    previous.retired = true; // ignore anything else A sends from now on
    previous.send({ type: 'switch.complete' });
    this.setTimer(() => previous.close(1000, 'switched'), OLD_SOCKET_CLOSE_DELAY_MS);
  }

  failMigration(migration, err) {
    if (this.migration !== migration) return;
    logEvent('migration.failed', errorMessage(err));
    this.cancelMigration();
    if (!this.active) this.handleConnectionLost('migration failed after the old socket closed');
  }

  cancelMigration() {
    const migration = this.migration;
    if (!migration) return;
    this.migration = null;
    this.ring.length = 0;
    migration.link.retired = true;
    migration.link.close();
    patchState({ migrationInProgress: false });
  }
}

// ---------------------------------------------------------------------------
// WebRTC patterns (p3a / p3b / p4)
// ---------------------------------------------------------------------------

function waitForIceGathering(pc, timeoutMs) {
  if (pc.iceGatheringState === 'complete') return Promise.resolve();
  return new Promise((resolve) => {
    const onChange = () => {
      if (pc.iceGatheringState === 'complete') done();
    };
    const timer = setTimeout(() => done(), timeoutMs);
    const done = () => {
      clearTimeout(timer);
      pc.removeEventListener('icegatheringstatechange', onChange);
      resolve();
    };
    pc.addEventListener('icegatheringstatechange', onChange);
  });
}

function waitForConnected(pc, timeoutMs) {
  return new Promise((resolve, reject) => {
    const check = () => {
      if (pc.connectionState === 'connected') {
        cleanup();
        resolve();
      } else if (pc.connectionState === 'failed' || pc.connectionState === 'closed') {
        cleanup();
        reject(new Error(`WebRTC接続が ${pc.connectionState} になりました`));
      }
    };
    const timer = setTimeout(() => {
      cleanup();
      reject(new Error('WebRTC接続がタイムアウトしました'));
    }, timeoutMs);
    const cleanup = () => {
      clearTimeout(timer);
      pc.removeEventListener('connectionstatechange', check);
    };
    pc.addEventListener('connectionstatechange', check);
    check();
  });
}

function normalizeHistory(items) {
  if (!Array.isArray(items)) return [];
  return items
    .filter((i) => i && (i.role === 'user' || i.role === 'assistant') && typeof i.text === 'string' && i.text.trim() !== '')
    .sort((a, b) => (a.seq ?? 0) - (b.seq ?? 0));
}

function callInfoPatch(info) {
  const patch = {
    callId: info.callId ?? '',
    revision: info.revision ?? '',
    replica: info.replica ?? '',
    expiresAt: info.expiresAt ?? '',
  };
  if (info.conversationId) patch.conversationId = info.conversationId;
  return patch;
}

// One RTCPeerConnection (+ its data channel and mic track). A call is carried by the "main" peer;
// during a migration a second "standby" peer is prepared next to it.
class RtcPeer {
  constructor(label) {
    this.label = label; // 'main' | 'standby'
    this.closed = false;
    this.pc = null;
    this.dc = null;
    this.dcOpen = null;
    this.micStream = null;
    this.micTrack = null;
    this.remoteStream = null;
    this.info = {}; // X-* headers of the offer response
    this.failed = false;
    this.userSpeaking = false;
    this.responding = false;
    this.lastBytes = 0;
    this.restoredItems = 0;
    this.historyReady = Promise.resolve(); // settles once the saved conversation history is available
    this.controlEvents = [];
    this.controlBusy = false;
  }

  get callId() {
    return this.info.callId ?? '';
  }

  isIdle() {
    return !this.userSpeaking && !this.responding;
  }

  close() {
    if (this.closed) return;
    this.closed = true;
    const { pc, dc } = this;
    if (dc) {
      dc.onopen = dc.onmessage = dc.onclose = dc.onerror = null;
      dc.close();
    }
    if (pc) {
      pc.ontrack = null;
      pc.onconnectionstatechange = null;
      pc.close();
    }
    if (this.micStream) stopStream(this.micStream);
    this.micStream = null;
    this.micTrack = null;
    this.remoteStream = null;
  }
}

class RtcSession extends BaseSession {
  constructor({ base, token, pattern, conversationId, mic, audioElement }) {
    super();
    this.base = base;
    this.token = token;
    this.pattern = pattern;
    this.conversationId = conversationId;
    this.micEnabled = mic;
    this.audioElement = audioElement;
    this.active = null; // the RtcPeer carrying the live call
    this.migration = null; // { peer, reason, startedAt, deadlineMs } while a standby peer is being prepared
    this.idleWaiter = null;
    this.statsId = null;
    this.bytesCarried = 0; // audio bytes of peers already closed, so audioBytesReceived never goes backwards
    this.heartbeatId = null;
    this.heartbeatBusy = false;
    this.pendingItems = []; // finalized utterances the server has not acknowledged yet
  }

  async start() {
    patchState({ status: 'connecting', ready: false, generation: 1, lastError: '' });
    try {
      await this.connectAndWait({ resume: false });
      return true;
    } catch (err) {
      if (!this.stopped) this.fail(err);
      return false;
    }
  }

  async connectAndWait({ resume }) {
    this.retirePeer(this.active);
    const mic = this.micEnabled ? await this.acquireMic() : null;
    if (this.stopped) {
      if (mic) stopStream(mic.stream);
      throw new Error('接続が中断されました');
    }
    const peer = this.buildPeer('main', mic);
    this.active = peer;
    const history = this.fetchHistory();
    history.catch(() => {}); // consumed later by restoreHistory; a failed negotiation must not leave it unhandled
    await this.negotiate(peer, { resume });
    patchState(callInfoPatch(peer.info));
    peer.historyReady = this.restoreHistory(peer, history);
    await waitForConnected(peer.pc, RTC_CONNECT_TIMEOUT_MS);
    await peer.historyReady;
  }

  setMic(enabled) {
    this.micEnabled = enabled;
    const track = this.active?.micTrack;
    if (track) {
      track.enabled = enabled;
    } else if (enabled) {
      logEvent('mic.info', 'この通話ではマイクなしで開始したため、Stop → Start で有効になります');
    }
  }

  // Voice Live ignores client events on the data channel, so typed text cannot reach the model over WebRTC.
  async sendText() {
    this.noteError('WebRTC パターンではテキスト入力を使えません (データチャネルはサーバー→クライアント方向のみ)');
    return false;
  }

  // Stop: final heartbeat (flushes buffered utterances) and hangup run in the background; the returned promise settles after them.
  stop() {
    const farewell = this.stopped ? null : this.captureFarewell();
    super.stop();
    return farewell ? this.sayGoodbye(farewell) : Promise.resolve();
  }

  releaseResources() {
    const migration = this.migration;
    this.migration = null;
    migration?.peer?.close();
    this.idleWaiter?.finish('stopped');
    this.retirePeer(this.active);
  }

  assertLive(peer) {
    if (this.stopped || peer.closed) throw new Error('接続が中断されました');
  }

  // Closes a peer, remembers its audio byte count, and detaches the speaker if it was playing it.
  retirePeer(peer) {
    if (!peer) return;
    this.carryBytes(peer);
    if (this.audioElement.srcObject && this.audioElement.srcObject === peer.remoteStream) this.audioElement.srcObject = null;
    peer.close();
    if (this.active === peer) this.active = null;
  }

  carryBytes(peer) {
    this.bytesCarried += peer.lastBytes;
    peer.lastBytes = 0;
  }

  // ----- connection -----

  // `mic` is { stream, track } or null; without a track an audio transceiver is still needed to receive the reply.
  buildPeer(label, mic) {
    const peer = new RtcPeer(label);
    const pc = new RTCPeerConnection();
    peer.pc = pc;
    pc.ontrack = (ev) => this.onRemoteTrack(peer, ev);
    pc.onconnectionstatechange = () => this.onConnectionState(peer);
    this.openDataChannel(peer); // must exist before the offer so the SDP carries the data section
    if (mic) {
      peer.micStream = mic.stream;
      peer.micTrack = mic.track;
      pc.addTrack(mic.track, mic.stream);
    } else {
      pc.addTransceiver('audio', { direction: 'sendrecv' });
    }
    return peer;
  }

  async negotiate(peer, { resume }) {
    const { pc } = peer;
    await pc.setLocalDescription(await pc.createOffer());
    await waitForIceGathering(pc, ICE_GATHER_TIMEOUT_MS);
    this.assertLive(peer);
    const answerSdp = await this.exchangeSdp(peer, resume);
    await pc.setRemoteDescription({ type: 'answer', sdp: answerSdp });
  }

  async exchangeSdp(peer, resume) {
    const query = `conversationId=${encodeURIComponent(this.conversationId)}${resume ? '&resume=1' : ''}`;
    const res = await fetchWithRateLimitRetry(remainingMs => fetchWithTimeout(
      `${this.base}/${this.pattern}/offer?${query}`,
      { method: 'POST', headers: { ...bearer(this.token), 'Content-Type': 'application/sdp' }, body: peer.pc.localDescription.sdp },
      Math.min(HTTP_TIMEOUT_MS, remainingMs),
      'offer',
    ));
    this.assertLive(peer);
    checkResponse(res, 'offer');
    const info = readServerHeaders(res);
    peer.info = info;
    if (info.conversationId) this.conversationId = info.conversationId;
    const suffix = peer.label === 'standby' ? ' (standby)' : resume ? ' (resume)' : '';
    logEvent('rtc.answer', `call=${info.callId ?? '-'} revision=${info.revision ?? '-'} replica=${info.replica ?? '-'}${suffix}`);
    const answerSdp = await res.text();
    this.assertLive(peer);
    return answerSdp;
  }

  async acquireMic() {
    try {
      const stream = await navigator.mediaDevices.getUserMedia(MIC_CONSTRAINTS);
      const track = stream.getAudioTracks()[0];
      if (!track) {
        stopStream(stream);
        return null;
      }
      return { stream, track };
    } catch (err) {
      logEvent('mic.error', errorMessage(err));
      this.noteError(`マイクを利用できません: ${errorMessage(err)}`);
      return null;
    }
  }

  // The standby mic is a clone of the live track (same capture device). It stays muted until the switch so
  // Voice Live never hears the same speech on two calls.
  cloneMic(peer) {
    const track = peer.micTrack?.clone();
    if (!track) return null;
    track.enabled = false;
    return { stream: new MediaStream([track]), track };
  }

  openDataChannel(peer) {
    const dc = peer.pc.createDataChannel('voice-live-events');
    peer.dc = dc;
    peer.dcOpen = new Promise((resolve) => {
      dc.onopen = () => {
        logEvent('dc.open', peer.label === 'standby' ? `${dc.label} (standby)` : dc.label);
        resolve();
      };
    });
    dc.onmessage = (ev) => this.onDataMessage(peer, ev.data);
    dc.onclose = () => logEvent('dc.close');
    dc.onerror = () => logEvent('dc.error');
  }

  // ----- conversation history -----

  // Resolves to the stored items; only a missing conversation (404) means there is no history.
  async fetchHistory() {
    const url = `${this.base}/api/conversations/${encodeURIComponent(this.conversationId)}`;
    try {
      const res = await fetchWithTimeout(url, { headers: bearer(this.token) }, HTTP_TIMEOUT_MS, 'history');
      if (res.status === 404) return [];
      checkResponse(res, 'history');
      const data = await res.json();
      return normalizeHistory(data?.items);
    } catch (err) {
      if (err instanceof AuthError) throw err;
      logEvent('history.error', errorMessage(err));
      throw err;
    }
  }

  // p3a has no server-side session: the browser replays the history into the new call.
  // p3b/p4 inject it on the server, so the client only reports the count.
  // The data channel carries server→client events only (client events are ignored by Voice Live), so the server restores
  // the history: p3b replays it over the sideband WebSocket, p3a writes it into the session instructions.
  async restoreHistory(peer, historyPromise) {
    try {
      const items = await historyPromise;
      peer.restoredItems = items.length;
      if (peer === this.active) patchState({ restoredItems: items.length });
      if (items.length > 0) logEvent('history.restore', `items=${items.length} by=server`);
    } catch (err) {
      if (err instanceof AuthError) this.fail(err);
      else if (!this.stopped && !peer.closed) logEvent('history.error', errorMessage(err));
      throw err;
    }
  }

  // ----- peer events -----

  onRemoteTrack(peer, ev) {
    peer.remoteStream = ev.streams[0] ?? new MediaStream([ev.track]);
    logEvent('rtc.track', peer === this.active ? ev.track.kind : `${ev.track.kind} (standby)`);
    if (peer === this.active) this.attachRemote(peer);
  }

  attachRemote(peer, gapStartedAt = null) {
    if (this.audioElement.srcObject !== peer.remoteStream) this.audioElement.srcObject = peer.remoteStream;
    const started = this.playRemote();
    if (gapStartedAt !== null) this.measureSwitchGap(gapStartedAt, started);
  }

  // Resolves true once playback started, false if the browser refused or the element was reset.
  playRemote() {
    return this.audioElement.play().then(
      () => true,
      (err) => {
        if (err?.name === 'NotAllowedError') {
          logEvent('audio.blocked', '自動再生が拒否されました。ページをクリックすると再生されます');
          document.addEventListener('pointerdown', () => this.audioElement.play().catch(() => {}), { once: true });
        }
        return false;
      },
    );
  }

  // switchGapMs: from detaching the old stream (srcObject swap) until the new stream is playing.
  measureSwitchGap(startedAt, playStarted) {
    const audio = this.audioElement;
    let timer = null;
    const finish = (note) => {
      if (timer === null) return;
      this.clearTimer(timer);
      timer = null;
      audio.removeEventListener('playing', onPlaying);
      if (this.stopped) return;
      patchState({ switchGapMs: Math.round(performance.now() - startedAt) });
      if (note) logEvent('migration.gap', note);
    };
    const onPlaying = () => finish();
    timer = this.setTimer(() => finish('再生開始を確認できないため打ち切りました'), PLAYBACK_CONFIRM_TIMEOUT_MS);
    audio.addEventListener('playing', onPlaying);
    playStarted.then((ok) => finish(ok ? '' : '再生開始を確認できませんでした'));
  }

  onConnectionState(peer) {
    if (this.stopped || peer !== this.active) return;
    const connectionState = peer.pc.connectionState;
    logEvent('rtc.state', connectionState);
    if (connectionState === 'connected') {
      peer.failed = false;
      patchState({ ready: true, status: 'connected' });
      this.startStats(peer);
      this.startHeartbeat();
    } else if (connectionState === 'disconnected') {
      if (!this.migration) patchState({ ready: false, status: 'reconnecting' });
      this.setTimer(() => {
        if (!this.stopped && peer === this.active && peer.pc.connectionState === 'disconnected')
          this.onActiveFailed(peer);
      }, RTC_CONNECT_TIMEOUT_MS);
    } else if (connectionState === 'failed') {
      this.onActiveFailed(peer);
    }
  }

  onActiveFailed(peer) {
    peer.failed = true;
    this.notifyActivity(peer);
    if (this.migration) {
      // The standby may still take over; failMigration falls back to reconnecting if it cannot.
      patchState({ ready: false });
      return;
    }
    this.beginReconnect('WebRTC接続が失敗しました', () => this.connectAndWait({ resume: true }));
  }

  startStats(peer) {
    if (this.statsId !== null) this.clearRepeating(this.statsId);
    this.statsId = this.setRepeating(() => this.pollStats(peer), STATS_INTERVAL_MS);
  }

  async pollStats(peer) {
    if (this.stopped || peer !== this.active) return;
    try {
      const report = await peer.pc.getStats();
      let bytes = 0;
      report.forEach((stat) => {
        if (stat.type === 'inbound-rtp' && stat.kind === 'audio') bytes += stat.bytesReceived ?? 0;
      });
      if (peer !== this.active) return;
      peer.lastBytes = bytes;
      const total = this.bytesCarried + bytes;
      if (total !== state.audioBytesReceived) patchState({ audioBytesReceived: total });
    } catch {
      // the peer connection was closed while polling
    }
  }

  // Realtime-style JSON events from the 'voice-live-events' data channel.
  onDataMessage(peer, raw) {
    const msg = typeof raw === 'string' ? parseJson(raw) : null;
    if (peer !== this.active) {
      // The standby only reports problems; its other events must not be mixed into the live call.
      if (msg?.type === 'error') logEvent('dc.standby.error', summarize(msg));
      return;
    }
    if (!msg) {
      logEvent('dc.raw', clip(raw));
      return;
    }
    logIncoming(msg);
    this.trackActivity(peer, msg.type);
    if (this.pattern !== 'p3a') {
      if (msg.type === 'response.created' || msg.type === 'response.done') {
        peer.controlEvents.push({
          eventId: msg.event_id || crypto.randomUUID(),
          type: msg.type,
          completedCallIds: (msg.response?.output || [])
            .filter((item) => item.type === 'function_call' && item.call_id).map((item) => item.call_id),
        });
      } else if (msg.type === 'conversation.item.created' && msg.item?.type === 'function_call_output' && msg.item.call_id) {
        peer.controlEvents.push({ eventId: msg.event_id || crypto.randomUUID(), type: 'tool.output.created', callId: msg.item.call_id });
      }
      this.flushControlEvents(peer);
    }
    this.handleLiveEvent(msg);
  }

  async flushControlEvents(peer) {
    if (peer.closed || peer.controlBusy || !peer.callId || !peer.controlEvents.length) return;
    if (peer.controlEvents.length > MAX_PENDING_ITEMS) {
      this.fail(new Error('制御イベントをサーバーへ中継できません。通話を再接続してください。'));
      return;
    }
    peer.controlBusy = true;
    try {
      while (!peer.closed && peer.controlEvents.length) {
        const batch = peer.controlEvents.slice(0, 64);
        const res = await fetchWithTimeout(`${this.base}/api/calls/${encodeURIComponent(peer.callId)}/events`, {
          method: 'POST', headers: { ...bearer(this.token), 'Content-Type': 'application/json' },
          body: JSON.stringify(batch),
        }, HTTP_TIMEOUT_MS, 'control events');
        checkResponse(res, 'control events');
        peer.controlEvents.splice(0, batch.length);
      }
    } catch (err) {
      if (!peer.closed && !this.stopped) {
        logEvent('control.relay.error', errorMessage(err));
        this.setTimer(() => this.flushControlEvents(peer), 1000);
      }
    } finally { peer.controlBusy = false; }
  }

  handleLiveEvent(msg) {
    switch (msg.type) {
      case 'conversation.item.input_audio_transcription.completed':
        this.onUserTranscript(msg.transcript);
        break;
      case 'response.audio_transcript.done':
      case 'response.output_audio_transcript.done':
        patchState({ partialAssistant: '' });
        addTranscript('assistant', msg.transcript);
        this.queueItem('assistant', msg.transcript);
        break;
      case 'response.audio_transcript.delta':
      case 'response.output_audio_transcript.delta':
        patchState({ partialAssistant: state.partialAssistant + String(msg.delta ?? '') });
        break;
      case 'response.done':
        patchState({ partialAssistant: '' });
        break;
      case 'response.function_call_arguments.done':
        logEvent('tool.call(dc)', `${msg.name ?? msg.call_id ?? ''} ${clip(msg.arguments)}`.trim());
        break;
      case 'error':
        this.noteError(`${msg.error?.code ?? 'error'}: ${msg.error?.message ?? msg.message ?? ''}`);
        break;
      default:
        break;
    }
  }

  onUserTranscript(text) {
    const clean = String(text ?? '').trim();
    if (clean && addUserTranscript(clean)) this.queueItem('user', clean);
  }

  // ----- heartbeat -----

  queueItem(role, text) {
    const clean = String(text ?? '').trim();
    if (!clean) return;
    const item = { role, text: clean, eventId: crypto.randomUUID() };
    this.pendingItems.push(item);
    this.checkPendingLimit();
    this.migration?.late.push(item);
  }

  checkPendingLimit() {
    if (this.pendingItems.length > MAX_PENDING_ITEMS)
      this.fail(new Error('未保存の会話が上限を超えました。履歴が保存されていない可能性があります。'));
  }

  startHeartbeat() {
    if (this.heartbeatId !== null) return;
    this.heartbeatId = this.setRepeating(() => this.heartbeatTick(), HEARTBEAT_INTERVAL_MS);
  }

  isCurrentCall(callId) {
    return this.active?.callId === callId;
  }

  async postHeartbeat(callId, items, timeoutMs) {
    const res = await fetchWithTimeout(
      `${this.base}/api/calls/${encodeURIComponent(callId)}/heartbeat`,
      { method: 'POST', headers: { ...bearer(this.token), 'Content-Type': 'application/json' }, body: JSON.stringify({ items }) },
      timeoutMs,
      'heartbeat',
    );
    if (res.status === 404) throw new CallEndedError('通話がサーバーの台帳に見つかりません (heartbeat 404)');
    checkResponse(res, 'heartbeat');
    return res;
  }

  async heartbeatTick() {
    const peer = this.active;
    if (this.stopped || this.heartbeatBusy || !peer || !state.ready || !peer.callId) return;
    const callId = peer.callId;
    const items = this.pendingItems.splice(0);
    this.heartbeatBusy = true;
    try {
      const res = await this.postHeartbeat(callId, items, HTTP_TIMEOUT_MS);
      const reply = await res.json().catch(() => ({})); // the items were accepted even if the body is unreadable
      this.onHeartbeatReply(callId, items, reply ?? {});
    } catch (err) {
      this.onHeartbeatError(callId, items, err);
    } finally {
      this.heartbeatBusy = false;
    }
  }

  onHeartbeatReply(callId, items, reply) {
    if (this.stopped) return;
    if (reply.state === 'closed') {
      if (this.isCurrentCall(callId)) this.fail(new CallEndedError('サーバーが通話を終了しました (state: closed)'));
      return;
    }
    patchState({ heartbeats: state.heartbeats + 1, lastHeartbeatAt: Date.now() });
    logEvent('heartbeat', `items=${items.length} state=${reply.state ?? '-'} migrate=${reply.migrate === true}`);
    if (reply.migrate === true && this.isCurrentCall(callId)) this.beginMigration(reply);
  }

  onHeartbeatError(callId, items, err) {
    if (this.stopped) return;
    if (err instanceof AuthError || (err instanceof CallEndedError && this.isCurrentCall(callId))) {
      this.fail(err);
      return;
    }
    this.pendingItems.unshift(...items); // keep the utterances for the next heartbeat
    this.checkPendingLimit();
    logEvent('heartbeat.error', errorMessage(err));
  }

  // ----- stop: final heartbeat + hangup -----

  captureFarewell() {
    return {
      callId: this.active?.callId ?? '',
      standbyCallId: this.migration?.peer?.callId ?? '',
      items: this.pendingItems.splice(0),
    };
  }

  async sayGoodbye({ callId, standbyCallId, items }) {
    if (callId) {
      try {
        await this.postHeartbeat(callId, items, FAREWELL_TIMEOUT_MS);
        logEvent('heartbeat', `final items=${items.length}`);
      } catch (err) {
        logEvent('heartbeat.error', `final: ${errorMessage(err)}`);
      }
      await this.postHangup(callId);
    }
    if (standbyCallId) await this.postHangup(standbyCallId);
  }

  // Failures are only logged: the server expires calls without heartbeats anyway.
  async postHangup(callId) {
    try {
      const res = await fetchWithTimeout(
        `${this.base}/api/calls/${encodeURIComponent(callId)}/hangup`,
        { method: 'POST', headers: bearer(this.token) },
        FAREWELL_TIMEOUT_MS,
        'hangup',
      );
      logEvent('hangup', `call=${callId} status=${res.status}`);
    } catch (err) {
      logEvent('hangup.error', errorMessage(err));
    }
  }

  // ----- idle tracking (a migration prefers to switch while nobody is talking) -----

  trackActivity(peer, type) {
    switch (type) {
      case 'input_audio_buffer.speech_started':
        peer.userSpeaking = true;
        break;
      case 'input_audio_buffer.speech_stopped':
        peer.userSpeaking = false;
        break;
      case 'response.created':
        peer.responding = true;
        break;
      case 'response.done':
        peer.responding = false;
        break;
      default:
        return;
    }
    this.notifyActivity(peer);
  }

  notifyActivity(peer) {
    const waiter = this.idleWaiter;
    if (!waiter || waiter.peer !== peer) return;
    if (peer.isIdle()) waiter.finish('idle');
    else if (peer.failed) waiter.finish('failed');
  }

  // Resolves 'idle' | 'failed' | 'timeout' | 'stopped' | 'skipped'.
  waitForIdle(peer, maxMs) {
    if (peer.isIdle()) return Promise.resolve('idle');
    if (peer.failed || maxMs <= 0) return Promise.resolve('skipped');
    return new Promise((resolve) => {
      const finish = (outcome) => {
        if (this.idleWaiter?.finish !== finish) return;
        this.idleWaiter = null;
        this.clearTimer(timer);
        resolve(outcome);
      };
      const timer = this.setTimer(() => finish('timeout'), maxMs);
      this.idleWaiter = { peer, finish };
    });
  }

  // ----- make-before-break migration (heartbeat said migrate:true) -----

  beginMigration(reply) {
    if (this.stopped || this.migration || this.reconnecting || !state.ready || !this.active) return;
    const reason = String(reply.reason ?? 'unknown');
    const deadlineSeconds = Number(reply.deadlineSeconds);
    const migration = {
      peer: null,
      reason,
      startedAt: performance.now(),
      deadlineMs: deadlineSeconds > 0 ? deadlineSeconds * 1000 : null,
      late: [...this.pendingItems], // utterances the server's history (fetched for the standby) cannot contain yet
    };
    this.migration = migration;
    patchState({ migrationInProgress: true, lastMigrateReason: reason });
    logEvent('migration.start', `reason=${reason} deadlineSeconds=${reply.deadlineSeconds ?? '-'}`);
    this.runMigration(migration);
  }

  async runMigration(migration) {
    try {
      await this.prepareStandby(migration);
      const idle = await this.waitForIdleWindow(migration);
      this.injectLateItems(migration);
      this.completeSwitch(migration, idle);
    } catch (err) {
      this.failMigration(migration, err);
    }
  }

  // Utterances that finished after the standby offer cannot be injected (the data channel ignores client events).
  injectLateItems(migration) {
    if (migration.late.length > 0) logEvent('migration.late-dropped', `items=${migration.late.length}`);
  }

  assertMigrationLive(migration) {
    if (this.stopped || this.migration !== migration || migration.peer.closed) throw new Error('移行が中断されました');
  }

  async prepareStandby(migration) {
    const mic = this.cloneMic(this.active);
    const peer = this.buildPeer('standby', mic);
    migration.peer = peer;
    if (!this.heartbeatBusy) await this.heartbeatTick(); // the offer builds the new call's history from the server-side record
    migration.late.length = 0;
    const history = this.fetchHistory();
    history.catch(() => {});
    await this.negotiate(peer, { resume: true });
    peer.historyReady = this.restoreHistory(peer, history);
    await waitForConnected(peer.pc, RTC_CONNECT_TIMEOUT_MS);
    await peer.historyReady;
    this.assertMigrationLive(migration);
    if (!peer.remoteStream) throw new Error('新しい通話の音声トラックを受信できていません');
    logEvent('migration.ready', `call=${peer.callId || '-'} revision=${peer.info.revision ?? '-'} replica=${peer.info.replica ?? '-'}`);
  }

  idleWaitMs(migration) {
    if (migration.deadlineMs === null) return MIGRATION_IDLE_WAIT_MS;
    const remaining = migration.deadlineMs - (performance.now() - migration.startedAt) - MIGRATION_DEADLINE_MARGIN_MS;
    return Math.max(0, Math.min(MIGRATION_IDLE_WAIT_MS, remaining));
  }

  async waitForIdleWindow(migration) {
    const waitStartedAt = performance.now();
    const outcome = await this.waitForIdle(this.active, this.idleWaitMs(migration));
    this.assertMigrationLive(migration);
    return `${outcome} after ${Math.round(performance.now() - waitStartedAt)}ms`;
  }

  completeSwitch(migration, idle) {
    const next = migration.peer;
    const previous = this.active;
    this.assertMigrationLive(migration);
    if (next.pc.connectionState !== 'connected') throw new Error('新しい通話の接続が維持されていません');

    const gapStartedAt = performance.now();
    this.attachRemote(next, gapStartedAt); // first, so the speaker is without sound for as short as possible
    this.active = next;
    this.migration = null;
    if (next.micTrack) next.micTrack.enabled = this.micEnabled;
    this.carryBytes(previous);
    this.startStats(next);
    if (next.info.conversationId) this.conversationId = next.info.conversationId;
    patchState({
      ...callInfoPatch(next.info),
      generation: state.generation + 1,
      migrations: state.migrations + 1,
      restoredItems: next.restoredItems,
      migrationInProgress: false,
      ready: true,
      status: 'connected',
    });
    logEvent('migration.switched', `call=${next.callId || '-'} revision=${next.info.revision ?? '-'} replica=${next.info.replica ?? '-'} idle=${idle}`);

    const previousCallId = previous.callId;
    previous.close();
    if (previousCallId && previousCallId !== next.callId) this.postHangup(previousCallId);
    logEvent('migration.done', `generation=${state.generation} totalMs=${Math.round(performance.now() - migration.startedAt)}`);
  }

  failMigration(migration, err) {
    if (this.migration !== migration) return; // cancelled by Stop or superseded
    this.migration = null;
    migration.peer?.close();
    patchState({ migrationInProgress: false });
    if (err instanceof AuthError) {
      this.fail(err);
      return;
    }
    logEvent('migration.failed', errorMessage(err)); // the live call stays; the next heartbeat may ask again
    if (this.active?.failed) this.beginReconnect('移行に失敗し、現在の通話も切断されています', () => this.connectAndWait({ resume: true }));
  }
}

// ---------------------------------------------------------------------------
// UI
// ---------------------------------------------------------------------------

const $ = (id) => document.getElementById(id);
const el = {};
let config = { bffBaseUrl: '', feVersion: 'dev', revision: 'local' };
let session = null;
let startSeq = 0; // bumped by every start()/stop() so a start() waiting for the previous farewell can tell it was superseded
let farewell = Promise.resolve();
let lastConversationId = null;
let pendingText = null;
let selectedHistory = null;
let historyCursor = null;
let historyRequest = 0;
let historyLoading = false;

const FIELD_KEYS = [
  'status', 'pattern', 'conversationId', 'generation', 'revision', 'replica', 'expiresAt', 'migrations',
  'switchGapMs', 'reconnects', 'restoredItems', 'callId', 'audioBytesReceived', 'lastError',
];
const fieldEls = {};

function bindElements() {
  Object.assign(el, {
    token: $('token'),
    pattern: $('pattern'),
    patternDesc: $('pattern-desc'),
    conversationId: $('conversation-id'),
    mic: $('mic'),
    start: $('start'),
    stop: $('stop'),
    newConversation: $('new-conversation'),
    transcript: $('transcript'),
    partial: $('partial'),
    textForm: $('text-form'),
    textInput: $('text-input'),
    send: $('send'),
    eventLog: $('event-log'),
    remoteAudio: $('remote-audio'),
    historyRefresh: $('history-refresh'),
    historyMessage: $('history-message'),
    historyList: $('history-list'),
    historyOlder: $('history-older'),
    historyResume: $('history-resume'),
    savedConversation: $('saved-conversation'),
    savedTranscript: $('saved-transcript'),
  });
  for (const key of FIELD_KEYS) {
    fieldEls[key] = document.querySelector(`[data-testid="${key}"]`);
  }
}

function isRunning() {
  return state.status === 'connecting' || state.status === 'connected' || state.status === 'reconnecting';
}

function setText(node, text) {
  if (node.textContent !== text) node.textContent = text;
}

function formatField(value) {
  return value === null || value === undefined || value === '' ? '-' : String(value);
}

function renderStatus() {
  for (const key of FIELD_KEYS) {
    setText(fieldEls[key], formatField(state[key]));
  }
  fieldEls.status.dataset.status = state.status;
}

function renderControls() {
  const running = isRunning();
  el.start.disabled = running;
  el.stop.disabled = !running;
  el.token.disabled = running;
  el.pattern.disabled = running;
  el.conversationId.disabled = running;
  el.historyResume.disabled = running || !selectedHistory || historyLoading;
  el.historyOlder.disabled = !historyCursor || historyLoading;
  const rtc = (state.pattern || el.pattern.value).startsWith('p3') || (state.pattern || el.pattern.value) === 'p4';
  el.send.disabled = !state.ready || rtc;
  el.textInput.disabled = rtc;
  el.textInput.placeholder = rtc ? 'WebRTC パターンでは音声のみ (テキスト入力は不可)' : 'テキストを入力して送信 (マイクなしでも可)';
  if (running && state.conversationId && el.conversationId.value !== state.conversationId) {
    el.conversationId.value = state.conversationId;
  }
  const partial = state.partialAssistant;
  el.partial.hidden = partial === '';
  setText(el.partial, partial === '' ? '' : `アシスタント: ${partial}…`);
}

function render() {
  renderStatus();
  renderControls();
}

function formatTime(epochMs) {
  const d = new Date(epochMs);
  const pad = (n, width = 2) => String(n).padStart(width, '0');
  return `${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}.${pad(d.getMilliseconds(), 3)}`;
}

function appendEventRow(entry) {
  if (entry.type === 'heartbeat') return; // periodic noise; still available in window.__zdd.events
  const row = document.createElement('div');
  row.className = entry.type === 'error' || entry.type.endsWith('.failed') || entry.type.endsWith('.error') ? 'row err' : 'row';
  const time = document.createElement('span');
  time.className = 'time';
  time.textContent = formatTime(entry.t);
  const type = document.createElement('span');
  type.className = 'type';
  type.textContent = ` ${entry.type}`;
  row.append(time, type, document.createTextNode(entry.summary ? ` ${entry.summary}` : ''));
  const log = el.eventLog;
  const atBottom = log.scrollHeight - log.scrollTop - log.clientHeight < 24;
  log.append(row);
  while (log.childElementCount > MAX_EVENTS) log.firstElementChild.remove();
  if (atBottom) log.scrollTop = log.scrollHeight;
}

function appendTranscriptRow(entry) {
  const row = document.createElement('div');
  row.className = `line ${entry.role}`;
  const role = document.createElement('span');
  role.className = 'role';
  role.textContent = entry.role === 'user' ? 'あなた' : 'アシスタント';
  const text = document.createElement('span');
  text.className = 'text';
  text.textContent = entry.text;
  row.append(role, text);
  el.transcript.append(row);
  while (el.transcript.childElementCount > MAX_TRANSCRIPTS) el.transcript.firstElementChild.remove();
  el.transcript.scrollTop = el.transcript.scrollHeight;
}

function showPatternDescription() {
  setText(el.patternDesc, PATTERNS[el.pattern.value]?.description ?? '');
}

function rememberToken() {
  try {
    sessionStorage.setItem(TOKEN_STORAGE_KEY, el.token.value);
  } catch {
    // storage may be unavailable (privacy mode); the token then lives only in the input
  }
}

function restoreToken() {
  try {
    el.token.value = sessionStorage.getItem(TOKEN_STORAGE_KEY) ?? '';
  } catch {
    el.token.value = '';
  }
}

// ---------------------------------------------------------------------------
// Actions (also exposed as window.__zdd)
// ---------------------------------------------------------------------------

async function loadConfig() {
  try {
    const res = await fetch('/config.json', { cache: 'no-store' });
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    config = { ...config, ...(await res.json()) };
  } catch (err) {
    logEvent('config.error', `/config.json を読み込めませんでした: ${errorMessage(err)}`);
  }
  setText(document.querySelector('[data-testid="fe-version"]'), config.feVersion);
  setText(document.querySelector('[data-testid="fe-revision"]'), config.revision);
  logEvent('config', `bff=${config.bffBaseUrl || '(same origin)'} fe=${config.feVersion} revision=${config.revision}`);
}

function applyOptions(opts) {
  if (opts.pattern !== undefined) {
    if (!Object.hasOwn(PATTERNS, opts.pattern)) throw new Error(`未対応のパターンです: ${opts.pattern}`);
    el.pattern.value = opts.pattern;
    showPatternDescription();
  }
  if (opts.token !== undefined) {
    el.token.value = String(opts.token);
    rememberToken();
  }
  if (opts.conversationId != null) el.conversationId.value = String(opts.conversationId);
  if (opts.mic !== undefined) el.mic.checked = Boolean(opts.mic);
  if (opts.text !== undefined) pendingText = String(opts.text);
  if (!isRunning()) patchState({ pattern: el.pattern.value, conversationId: el.conversationId.value });
}

function readSettings() {
  const conversationId = el.conversationId.value.trim() || generateConversationId();
  el.conversationId.value = conversationId;
  return { pattern: el.pattern.value, token: el.token.value.trim(), conversationId, mic: el.mic.checked };
}

async function start(opts = {}) {
  const seq = ++startSeq;
  await configReady;
  if (isRunning()) stopSession();
  await farewell; // the previous call's final heartbeat must land before a new session reads its history
  if (seq !== startSeq) return false; // Stop or a newer start() superseded this one
  if (isRunning()) stopSession();
  applyOptions(opts);
  const settings = readSettings();
  if (settings.conversationId !== lastConversationId) clearTranscripts();
  lastConversationId = settings.conversationId;
  resetState({ pattern: settings.pattern, conversationId: settings.conversationId, status: 'connecting' });
  const common = {
    base: resolveBase(config.bffBaseUrl),
    token: settings.token,
    pattern: settings.pattern,
    conversationId: settings.conversationId,
    mic: settings.mic,
  };
  session = isWebRtcPattern(settings.pattern)
    ? new RtcSession({ ...common, audioElement: el.remoteAudio })
    : new WsSession(common);
  logEvent('session.start', `${settings.pattern} ${settings.conversationId} mic=${settings.mic}`);
  return session.start();
}

function stopSession() {
  if (!session) return;
  farewell = Promise.all([farewell, session.stop()]).then(() => {});
  session = null;
}

// Resolves once the server has been told goodbye (WebRTC patterns: final heartbeat + hangup).
function stop() {
  startSeq++;
  stopSession();
  return farewell;
}

async function sendText(text) {
  const value = String(text ?? '').trim();
  if (!value) return false;
  if (!session || !state.ready) {
    logEvent('text.error', '接続していないため送信できません');
    return false;
  }
  return session.sendText(value);
}

async function newConversation() {
  await configReady;
  const wasRunning = isRunning();
  const id = generateConversationId();
  el.conversationId.value = id;
  patchState({ conversationId: id });
  clearTranscripts();
  if (wasRunning) {
    stop();
    await start();
  }
  return id;
}

async function loadConversationList() {
  const request = ++historyRequest;
  historyLoading = true;
  selectedHistory = null;
  historyCursor = null;
  el.historyList.replaceChildren();
  el.savedTranscript.replaceChildren();
  setText(el.savedConversation, '一覧から会話を選択してください。');
  setText(el.historyMessage, '読み込み中…');
  renderControls();
  try {
    const res = await fetchWithTimeout(`${resolveBase(config.bffBaseUrl)}/api/conversations`,
      { headers: bearer(el.token.value.trim()), cache: 'no-store' }, HTTP_TIMEOUT_MS, '会話一覧');
    checkResponse(res, '会話一覧');
    const data = await res.json();
    if (request !== historyRequest) return;
    for (const conversation of data.conversations) {
      const button = document.createElement('button');
      button.type = 'button';
      button.dataset.conversationId = conversation.conversationId;
      const date = conversation.updatedAt ? new Date(conversation.updatedAt).toLocaleString('ja-JP') : '日時なし';
      button.textContent = `${conversation.conversationId} — ${date}`;
      button.addEventListener('click', () => loadSavedHistory(conversation.conversationId));
      el.historyList.append(button);
    }
    setText(el.historyMessage, data.conversations.length ? `${data.conversations.length}件` : '保存済みの会話はありません。');
  } catch (err) {
    if (request === historyRequest) setText(el.historyMessage, errorMessage(err));
  } finally {
    if (request === historyRequest) { historyLoading = false; renderControls(); }
  }
}

async function loadSavedHistory(id, before = null) {
  const request = ++historyRequest;
  historyLoading = true;
  if (before === null) {
    selectedHistory = null;
    historyCursor = null;
    el.savedTranscript.replaceChildren();
    setText(el.savedConversation, `${id} を読み込み中…`);
  }
  setText(el.historyMessage, '読み込み中…');
  renderControls();
  try {
    const query = before === null ? '' : `?before=${encodeURIComponent(before)}`;
    const url = `${resolveBase(config.bffBaseUrl)}/api/conversations/${encodeURIComponent(id)}/history${query}`;
    const res = await fetchWithTimeout(url, { headers: bearer(el.token.value.trim()), cache: 'no-store' }, HTTP_TIMEOUT_MS, '会話履歴');
    checkResponse(res, '会話履歴');
    const data = await res.json();
    if (request !== historyRequest) return;
    const fragment = document.createDocumentFragment();
    for (const item of data.items) {
      const row = document.createElement('div');
      row.className = `line ${item.role === 'user' ? 'user' : 'assistant'}`;
      const role = document.createElement('span');
      role.className = 'role';
      role.textContent = item.role === 'user' ? 'あなた' : 'アシスタント';
      const body = document.createElement('div');
      const time = document.createElement('div');
      time.className = 'time';
      time.textContent = new Date(item.timestamp).toLocaleString('ja-JP');
      const text = document.createElement('div');
      text.className = 'text';
      text.textContent = item.text;
      body.append(time, text);
      row.append(role, body);
      fragment.append(row);
    }
    el.savedTranscript.prepend(fragment);
    if (before === null) el.savedTranscript.scrollTop = el.savedTranscript.scrollHeight;
    selectedHistory = id;
    historyCursor = data.nextBefore;
    setText(el.savedConversation, `${id}${data.items.length ? '' : ' — 保存された発話はありません。'}`);
    setText(el.historyMessage, '');
  } catch (err) {
    if (request === historyRequest) setText(el.historyMessage, errorMessage(err));
  } finally {
    if (request === historyRequest) { historyLoading = false; renderControls(); }
  }
}

// ---------------------------------------------------------------------------
// Bootstrap
// ---------------------------------------------------------------------------

function bindUi() {
  restoreToken();
  el.conversationId.value = '';
  patchState({ conversationId: el.conversationId.value, pattern: el.pattern.value });
  showPatternDescription();

  el.token.addEventListener('input', rememberToken);
  el.pattern.addEventListener('change', () => {
    showPatternDescription();
    if (!isRunning()) patchState({ pattern: el.pattern.value });
  });
  el.start.addEventListener('click', () => {
    start().catch((err) => logEvent('error', errorMessage(err)));
  });
  el.stop.addEventListener('click', stop);
  el.newConversation.addEventListener('click', () => {
    newConversation().catch((err) => logEvent('error', errorMessage(err)));
  });
  el.historyRefresh.addEventListener('click', () => loadConversationList());
  el.historyOlder.addEventListener('click', () => loadSavedHistory(selectedHistory, historyCursor));
  el.historyResume.addEventListener('click', () => {
    if (!selectedHistory || isRunning()) return;
    el.conversationId.value = selectedHistory;
    start().catch((err) => logEvent('error', errorMessage(err)));
  });
  el.mic.addEventListener('change', () => session?.setMic(el.mic.checked));
  el.textForm.addEventListener('submit', async (ev) => {
    ev.preventDefault();
    if (await sendText(el.textInput.value)) el.textInput.value = '';
  });

  subscribe('state', () => {
    render();
    if (state.ready && pendingText !== null) {
      const text = pendingText;
      pendingText = null;
      setTimeout(() => sendText(text), 0);
    }
  });
  subscribe('event', appendEventRow);
  subscribe('transcript', appendTranscriptRow);
  subscribe('transcripts-cleared', () => el.transcript.replaceChildren());
  render();
}

function applyQueryParams() {
  const params = new URLSearchParams(location.search);
  const opts = {};
  const pattern = params.get('pattern');
  if (pattern && Object.hasOwn(PATTERNS, pattern)) opts.pattern = pattern;
  if (params.has('token')) opts.token = params.get('token');
  if (params.get('conversationId')) opts.conversationId = params.get('conversationId');
  if (params.has('mic')) opts.mic = !['0', 'false', 'off', 'no'].includes(params.get('mic').toLowerCase());
  if (params.has('text')) opts.text = params.get('text');
  applyOptions(opts);
  if (params.has('token')) stripTokenFromUrl(params);
  if (params.get('auto') === '1') el.start.click();
}

function stripTokenFromUrl(params) {
  params.delete('token');
  const query = params.toString();
  history.replaceState(null, '', `${location.pathname}${query ? `?${query}` : ''}${location.hash}`);
}

const configReady = loadConfig();

bindElements();
bindUi();

window.__zdd = {
  state,
  events,
  transcripts,
  eventCounts,
  get config() {
    return config;
  },
  start,
  stop,
  sendText,
  newConversation,
};

configReady.then(() => {
  if (!el.conversationId.value) el.conversationId.value = generateConversationId();
  patchState({ conversationId: el.conversationId.value });
  applyQueryParams();
});

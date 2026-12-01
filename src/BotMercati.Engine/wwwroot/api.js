// HTTP client, status cache, event bus and SSE client. Only defines exports: no DOM access at top level.
import { toast, openModal } from './ui.js';

export class ApiError extends Error {
  constructor(status, code, message, body) {
    super(message);
    this.name = 'ApiError';
    this.status = status; this.code = code; this.body = body;
  }
}

export function token() {
  try { return document.querySelector('meta[name="bm-token"]')?.getAttribute('content') ?? ''; } catch { return ''; }
}
export const backoffMs = n => [1000, 2000, 5000][Math.min(n, 2)];
const withToken = (path, t) => (t ? `${path}${path.includes('?') ? '&' : '?'}token=${encodeURIComponent(t)}` : path);
export const streamUrl = t => withToken('/api/stream', t);
export const downloadUrl = (path, t = token()) => withToken(path, t);

// ---- 401 handling ----
function reloadOnce() {
  try {
    const last = Number(sessionStorage.getItem('bm.reloadAt') ?? 0);
    if (Date.now() - last < 15000) return;
    sessionStorage.setItem('bm.reloadAt', String(Date.now()));
  } catch { /* storage unavailable: reload anyway */ }
  location.reload();
}
let loginOpen = false;
async function askLogin() {
  if (loginOpen) return;
  loginOpen = true;
  try {
    let error = '';
    for (;;) {
      const r = await openModal({
        title: 'Accesso a Bot Mercati', error,
        fields: [{ name: 'password', label: 'Password', type: 'password', autocomplete: 'current-password' }],
        actions: [{ id: 'ok', label: 'Accedi', kind: 'primary' }],
      });
      if (!r) { error = ''; continue; }
      try { await request('POST', '/api/login', { password: r.values.password }, { quiet: true, noAuthHandling: true }); location.reload(); return; }
      catch (e) { error = e.message; }
    }
  } finally { loginOpen = false; }
}

// ---- request ----
export async function request(method, path, body, { timeoutMs = 30000, quiet = false, signal, contentType, noAuthHandling = false } = {}) {
  const headers = { Accept: 'application/json' };
  const t = token();
  if (t) headers['X-BM-Token'] = t;
  let payload;
  if (body !== undefined && body !== null && method !== 'GET' && method !== 'HEAD') {
    if (typeof Blob !== 'undefined' && body instanceof Blob) { payload = body; if (contentType) headers['Content-Type'] = contentType; }
    else { payload = JSON.stringify(body); headers['Content-Type'] = 'application/json'; }
  }
  const timeout = AbortSignal.timeout(timeoutMs);
  const sig = signal ? AbortSignal.any([timeout, signal]) : timeout;
  let res; let text = '';
  try { res = await fetch(path, { method, headers, body: payload, signal: sig }); text = await res.text(); }   // a lost body is a timeout/offline error, never a success
  catch (e) {
    if (signal?.aborted) throw new ApiError(0, 'aborted', 'Richiesta annullata.');
    const err = timeout.aborted
      ? new ApiError(0, 'timeout', `Il motore non risponde (${Math.round(timeoutMs / 1000)} s).`)
      : new ApiError(0, 'offline', 'Motore non raggiungibile.');
    if (!quiet) toast(err.message, 'error');
    throw err;
  }
  let data = null;
  if (text) { try { data = JSON.parse(text); } catch { data = null; } }
  if (res.ok) return data;
  const err = new ApiError(res.status, data?.error ?? 'error', data?.message ?? `Errore ${res.status}`, data);
  if (res.status === 401 && err.code === 'unauthorized' && !noAuthHandling) {
    if (t) reloadOnce(); else askLogin();
    throw err;
  }
  if (!quiet) toast(err.message, 'error');
  throw err;
}
export const get = (path, opts) => request('GET', path, undefined, opts);
export const post = (path, body, opts) => request('POST', path, body, opts);
export const put = (path, body, opts) => request('PUT', path, body, opts);
export const patch = (path, body, opts) => request('PATCH', path, body, opts);
export const postRaw = (path, blob, contentType, opts) => request('POST', path, blob, { ...opts, contentType });

// ---- protected routes ----
async function askPassword({ title = 'Conferma con la password', text, confirmLabel = 'Conferma' }, error) {
  const r = await openModal({
    title, text, error,
    fields: [{ name: 'password', label: 'Password', type: 'password', autocomplete: 'current-password' }],
    actions: [{ id: 'cancel', label: 'Annulla', kind: 'ghost', cancel: true }, { id: 'ok', label: confirmLabel, kind: 'primary' }],
  });
  return r ? r.values.password : null;
}
async function askNewPassword({ title, text } = {}) {
  const r = await openModal({
    title: title ?? "Imposta la password dell'app",
    text: [text, "Prima imposta la password dell'app: serve per le operazioni protette (chiavi, limiti di rischio, modalità REALE). Almeno 8 caratteri."].filter(Boolean).join(' '),
    fields: [
      { name: 'p1', label: 'Nuova password', type: 'password', autocomplete: 'new-password' },
      { name: 'p2', label: 'Ripeti password', type: 'password', autocomplete: 'new-password' },
    ],
    validate: v => (v.p1.length < 8 ? 'Almeno 8 caratteri.' : v.p1 !== v.p2 ? 'Le password non coincidono.' : null),
    actions: [{ id: 'cancel', label: 'Annulla', kind: 'ghost', cancel: true }, { id: 'ok', label: 'Imposta password', kind: 'primary' }],
  });
  return r ? r.values.p1 : null;
}
export async function secured(method, path, body, opts = {}) {
  let sec;
  try { sec = await get('/api/settings/security', { quiet: true }); }
  catch (e) { if (e.code !== 'unauthorized' && e.code !== 'aborted' && !opts.quiet) toast(e.message, 'error'); throw e; }
  let password;
  if (!sec?.passwordSet) {
    password = await askNewPassword(opts);
    if (password === null) return null;
    await put('/api/settings/security', { newPassword: password, lanEnabled: !!sec?.lanEnabled }, { quiet: !!opts.quiet });
  } else {
    password = await askPassword(opts, '');
    if (password === null) return null;
  }
  for (;;) {
    try { return await request(method, path, { ...(body ?? {}), [opts.passwordField ?? 'password']: password }, { quiet: true }); }
    catch (e) {
      if (e.code === 'wrong_password') {
        password = await askPassword(opts, 'Password errata.');
        if (password === null) return null;
        continue;
      }
      if (e.code !== 'unauthorized' && !opts.quiet) toast(e.message, 'error');   // quiet: the caller shows the message itself (Task 25)
      throw e;
    }
  }
}

// ---- status cache and events ----
let status = null;
export const currentStatus = () => status;
/** Final review M21: what a STOP that timed out (or was aborted) means, from the status read afterwards. */
export const stopFailureText = s => (s && s.running === false
  ? 'Bot fermato; annullamento degli ordini in corso'
  : "Motore non raggiungibile: STOP non inviato. Riprova, oppure usa l'icona nella tray o /stop su Telegram.");
const listeners = new Map();
function emit(evt, data) { for (const fn of [...(listeners.get(evt) ?? [])]) { try { fn(data); } catch (e) { console.error(e); } } }
export function on(evt, fn, signal) {
  if (signal?.aborted) return () => {};
  let set = listeners.get(evt);
  if (!set) listeners.set(evt, set = new Set());
  set.add(fn);
  const off = () => set.delete(fn);
  signal?.addEventListener('abort', off, { once: true });
  return off;
}
export async function refreshStatus() {
  const s = await get('/api/status', { quiet: true });
  status = s; emit('status', s);
  return s;
}

const SSE_EVENTS = ['status', 'quote', 'alert', 'journal', 'order', 'suggestion'];
let started = false;
export function startStream() {
  if (started) return; started = true;
  let attempt = 0; let opened = 0;
  const connect = () => {
    const es = new EventSource(streamUrl(token()));
    es.addEventListener('open', () => {
      attempt = 0; opened++;
      emit('connection', { up: true });
      if (opened > 1) emit('reconnect');
    });
    es.addEventListener('error', () => {
      es.close();
      emit('connection', { up: false });
      const n = attempt++;
      setTimeout(async () => {
        if (n >= 1) { try { await refreshStatus(); } catch { /* a 401 reloads the page, the rest is retried below */ } }
        connect();
      }, backoffMs(n));
    });
    for (const evt of SSE_EVENTS) {
      es.addEventListener(evt, e => {
        let data; try { data = JSON.parse(e.data); } catch { return; }
        if (evt === 'status') status = data;
        emit(evt, data);
      });
    }
  };
  connect();
}

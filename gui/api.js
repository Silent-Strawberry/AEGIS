// Client HTTP del server locale di AEGIS (`aegis server`), mercato attivo e lavori in background.
// Solo export: nessun accesso al DOM al livello del modulo.
import { toast } from './ui.js';

export class ApiError extends Error {
  constructor(status, message) { super(message); this.name = 'ApiError'; this.status = status; }
}

export async function request(method, path, body, { timeoutMs = 180000, quiet = false, signal } = {}) {
  const headers = { Accept: 'application/json', 'X-AEGIS-Token': document.querySelector('meta[name="aegis-token"]')?.getAttribute('content') ?? '' };
  let payload;
  if (body !== undefined && method !== 'GET') { payload = JSON.stringify(body); headers['Content-Type'] = 'application/json'; }
  const timeout = AbortSignal.timeout(timeoutMs);
  const sig = signal ? AbortSignal.any([timeout, signal]) : timeout;
  let res; let text = '';
  try { res = await fetch(path, { method, headers, body: payload, signal: sig }); text = await res.text(); }
  catch {
    if (signal?.aborted) { const e = new ApiError(0, 'Richiesta annullata.'); e.code = 'aborted'; throw e; }
    const err = new ApiError(0, timeout.aborted ? `AEGIS non risponde (${Math.round(timeoutMs / 1000)} s).` : 'AEGIS non raggiungibile.');
    if (!quiet) toast(err.message, 'error');
    throw err;
  }
  let data = null;
  if (text) { try { data = JSON.parse(text); } catch { data = null; } }
  if (res.ok) return data;
  const err = new ApiError(res.status, data?.message ?? `Errore ${res.status}`);
  if (!quiet) toast(err.message, 'error');
  throw err;
}
export const get = (path, opts) => request('GET', path, undefined, opts);
export const post = (path, body, opts) => request('POST', path, body ?? {}, opts);

// ---- eventi ----
const listeners = new Map();
export function on(evt, fn, signal) {
  if (signal?.aborted) return () => {};
  let set = listeners.get(evt);
  if (!set) listeners.set(evt, set = new Set());
  set.add(fn);
  const off = () => set.delete(fn);
  signal?.addEventListener('abort', off, { once: true });
  return off;
}
export function emit(evt, data) { for (const fn of [...(listeners.get(evt) ?? [])]) { try { fn(data); } catch (e) { console.error(e); } } }

// ---- mercato attivo (file di configurazione), ricordato tra un avvio e l'altro ----
let markets = [];
let current = '';
try { current = localStorage.getItem('aegis.mercato') ?? ''; } catch { /* storage non disponibile */ }
export const marketList = () => markets;
export const market = () => current;
export const marketName = () => markets.find(m => m.file === current)?.nome ?? current;
export async function loadMarkets() {
  const r = await get('/api/mercati');
  markets = r?.mercati ?? [];
  if (!markets.some(m => m.file === current)) current = markets[0]?.file ?? '';
  return markets;
}
export function setMarket(file) {
  if (file === current) return;
  current = file;
  try { localStorage.setItem('aegis.mercato', file); } catch { /* storage non disponibile */ }
  emit('market', file);
}
export const withMarket = p => `${p}${p.includes('?') ? '&' : '?'}m=${encodeURIComponent(current)}`;

// ---- lavori: comandi lunghi eseguiti dal server come processi separati ----
const sleep = ms => new Promise(r => setTimeout(r, ms));
export async function startJob(cmd, args = []) {
  const r = await post('/api/lavoro', { m: current, cmd, args });
  emit('job', { id: r.id });
  return r.id;
}
/** Segue un lavoro fino alla fine; onUpdate riceve lo stato completo (output compreso). null se la vista e' stata chiusa. */
export async function watchJob(id, onUpdate, signal) {
  for (;;) {
    if (signal?.aborted) return null;
    let j;
    try { j = await get(`/api/lavoro?id=${id}`, { quiet: true, timeoutMs: 15000, signal }); }
    catch (err) {
      if (signal?.aborted || err?.code === 'aborted') return null;
      if (err instanceof ApiError && err.status >= 400 && err.status < 500) return null;
      await sleep(1500);
      continue;
    }
    if (signal?.aborted) return null;
    onUpdate?.(j);
    if (!j.inCorso) { emit('jobDone', j); return j; }
    await sleep(700);
  }
}
export const stopJob = id => post(`/api/lavoro/stop?id=${id}`);

// ---- modalita' generale SIMULAZIONE / REALE (salvata dal server: vale anche per il bot) ----
let mode = 'simulazione';
export const currentMode = () => mode;
export const isReal = () => mode === 'reale';
export function syncMode(next) {
  const norm = next === 'reale' ? 'reale' : 'simulazione';
  if (norm !== mode) {
    mode = norm;
    emit('mode', mode);
  }
}
export async function loadMode() {
  try { const r = await get('/api/modo', { quiet: true }); mode = r?.modo === 'reale' ? 'reale' : 'simulazione'; } catch { /* resta in simulazione */ }
  return mode;
}
export async function changeMode(m) {
  const r = await post('/api/modo', { modo: m });
  mode = r?.modo === 'reale' ? 'reale' : 'simulazione';
  emit('mode', mode);
  return mode;
}
/** Nome leggibile di un file di mercato (es. aegis_europa.toml -> Europa). */
export const nameOf = file => markets.find(m => m.file === file)?.nome ?? file;

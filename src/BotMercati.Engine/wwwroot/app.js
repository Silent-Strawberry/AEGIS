// Application shell: rail, router, topbar, banners, live column, log panel. The only module with top-level side effects.
import { get, post, secured, on, refreshStatus, currentStatus, startStream, stopFailureText } from './api.js';
import { h, toast, confirmModal, setStale } from './ui.js';
import { icon } from './icons.js';
import * as fmt from './format.js';

const $ = id => document.getElementById(id);
const NAV = [
  ['pannello', 'Pannello', 'gauge'], ['crypto', 'Crypto', 'bitcoin'], ['azioni', 'Azioni', 'line-chart'], ['simulazioni', 'Simulazioni', 'flask'],
  ['stime', 'Stime', 'compass'], ['diario', 'Diario', 'book'], ['impostazioni', 'Impostazioni', 'settings'],
];
const state = { sseDown: false, quotes: new Map(), fearGreed: null };

// ---------------- rail and router ----------------
const view = $('view');
const titleEl = h('h1', { text: '' });
for (const [name, title, ic] of NAV) {
  $('nav').append(h('a', { attrs: { href: `#/${name}`, title, 'aria-label': title }, dataset: { view: name } }, icon(ic, 22)));
}
let viewAbort = null; let navToken = 0;
// Riprova after a failed dynamic import: the browser keeps the failed module under its URL, so the retry (and every later visit
// of that view) asks for a fresh URL ./views/x.js?r=<n>.
const viewUrls = new Map(); let importRetry = 0;
const viewUrl = name => viewUrls.get(name) ?? `./views/${name}.js`;
function retryView(name) { viewUrls.set(name, `./views/${name}.js?r=${++importRetry}`); route(); }
async function route() {
  const name = location.hash.replace(/^#\/?/, '').split('/')[0];
  if (!NAV.some(n => n[0] === name)) { location.replace('#/pannello'); return; }
  const mine = ++navToken;
  viewAbort?.abort();
  viewAbort = new AbortController();
  view.replaceChildren();
  for (const a of $('nav').children) {
    const active = a.dataset.view === name;
    a.classList.toggle('active', active);
    if (active) a.setAttribute('aria-current', 'page'); else a.removeAttribute('aria-current');
  }
  // the header follows the target view even when its module fails to load
  const navTitle = NAV.find(n => n[0] === name)[1];
  titleEl.textContent = navTitle;
  document.title = `${navTitle} · Bot Mercati`;
  try {
    const mod = await import(viewUrl(name));
    if (mine !== navToken) return;
    titleEl.textContent = mod.title;
    document.title = `${mod.title} · Bot Mercati`;
    await mod.mount(view, { signal: viewAbort.signal });
  } catch (e) {
    if (mine !== navToken) return;
    console.error(e);
    view.replaceChildren(h('div', { class: 'error-box' }, 'Impossibile caricare la vista. Riprova.',
      h('button', { class: 'btn btn-ghost', attrs: { type: 'button' }, text: 'Riprova', on: { click: () => retryView(name) } })));
  }
}
window.addEventListener('hashchange', route);

// ---------------- topbar ----------------
// Mode switch (user request 2026-12-01): SIMULAZIONE | REALE. It never activates REALE by itself: towards REALE it opens the
// Crypto view, where the requirements and the protected activation (password + ATTIVA) are; towards SIMULAZIONE it asks first.
const modeSwitch = h('button', { class: 'mode-switch', attrs: { id: 'mode-switch', type: 'button', role: 'switch', 'aria-checked': 'false', title: 'Modalità' }, on: { click: onModeSwitch } },
  h('span', { class: 'mode-opt mode-opt-paper', text: 'SIMULAZIONE' }), h('span', { class: 'mode-track' }, h('span', { class: 'mode-knob' })), h('span', { class: 'mode-opt mode-opt-live', text: 'REALE' }));
const marketPills = [['borsaItaliana', 'Milano'], ['nyse', 'NYSE'], ['crypto', 'Crypto']].map(([key, name]) => {
  const dot = h('span', { class: 'dot' });
  return { key, el: h('span', { class: 'pill', attrs: { title: '' } }, dot, name), dot };
});
const lastUpdate = h('span', { class: 'last-update', attrs: { id: 'last-update' }, text: 'Dati —' });
const botToggle = h('button', { class: 'btn btn-primary', attrs: { id: 'bot-toggle', type: 'button' }, text: 'Avvia bot', on: { click: onBotToggle } });
const logToggle = h('button', { class: 'btn btn-ghost', attrs: { type: 'button' }, on: { click: () => toggleLog() } }, icon('terminal', 16), 'Log');
const liveToggle = h('button', { class: 'btn btn-ghost btn-live-toggle', attrs: { type: 'button' }, on: { click: () => document.body.classList.toggle('live-open') } }, icon('panel-right', 16), 'Mercato');
$('topbar').append(titleEl, modeSwitch, h('div', { class: 'markets' }, marketPills.map(p => p.el)), lastUpdate, botToggle, logToggle, liveToggle);

function staleQuotes() { return [...state.quotes.values()].filter(q => q.stale && q.asOf); }

function renderTopbar() {
  const s = currentStatus();
  if (s) {
    const live = s.mode === 'live';
    modeSwitch.setAttribute('aria-checked', String(live));
    modeSwitch.title = live ? 'Modalità REALE: clic per tornare alla SIMULAZIONE' : 'SIMULAZIONE: clic per i requisiti della modalità REALE';
    $('watermark').textContent = live ? 'REALE' : 'SIMULAZIONE';
    document.body.classList.toggle('mode-paper', !live);
    document.body.classList.toggle('mode-live', live);
    for (const p of marketPills) {
      const phase = s.markets?.[p.key];
      p.dot.className = `dot ${fmt.phaseTone(phase)}`;
      p.el.title = fmt.label('phase', phase);
    }
    lastUpdate.textContent = `Dati ${fmt.time(s.lastDataAt)}`;
    lastUpdate.title = fmt.ago(s.lastDataAt);
    botToggle.textContent = s.running ? 'Stop bot' : 'Avvia bot';
    botToggle.className = `btn ${s.running ? 'btn-danger' : 'btn-primary'}`;
  }
  setStale(lastUpdate, staleQuotes().length > 0);    // P64: follows the per-quote flags of the server
}

// ---------------- STOP and bot toggle ----------------
async function stopFlow() {
  const yes = await confirmModal({
    danger: true, confirmLabel: 'STOP', title: 'STOP: fermare il bot?',
    text: "Il bot si ferma e annulla gli ordini di ingresso e di presa di profitto ancora aperti. Gli stop di emergenza restano sull'exchange e le posizioni non vengono vendute. Per ripartire premi Avvia bot.",
  });
  if (!yes) return;
  try {
    await post('/api/bot/stop', undefined, { timeoutMs: 10000, quiet: true });
    toast('Bot fermato.', 'success');
    refreshStatus().catch(() => {});
  } catch {
    // final review M21: a timeout may only mean the cancels are slow; the status says whether the bot stopped
    let s = null;
    try { s = await refreshStatus(); } catch { /* the engine is not reachable */ }
    toast(stopFailureText(s), s?.running === false ? 'warn' : 'error');
  }
}
async function onBotToggle() {
  let s = currentStatus();
  if (!s) { try { s = await refreshStatus(); } catch { /* handled below */ } }
  if (!s) { toast('Stato del motore non disponibile, riprova', 'warn'); return; }   // never start without knowing the mode
  if (s.running) { await stopFlow(); return; }
  if (s.mode === 'live' && !(await confirmModal({ title: 'Avviare il bot?', text: "Avviare il bot in modalità REALE? Invierà ordini veri sull'exchange.", confirmLabel: 'Avvia' }))) return;
  try { await post('/api/bot/start'); await refreshStatus(); } catch { /* post toasts its own error; a failed refresh is retried by the poll */ }
}
async function onModeSwitch() {
  let s = currentStatus();
  if (!s) { try { s = await refreshStatus(); } catch { /* handled below */ } }
  if (!s) { toast('Stato del motore non disponibile, riprova', 'warn'); return; }
  if (s.mode === 'live') {
    if (!(await confirmModal({ title: 'Tornare alla SIMULAZIONE?', text: "Il bot si ferma; gli stop di emergenza restano sull'exchange.", confirmLabel: 'Torna alla SIMULAZIONE', danger: true }))) return;
    try { await post('/api/crypto/mode', { mode: 'paper' }); await refreshStatus(); } catch { /* post toasts its own error */ }
    return;
  }
  location.hash = '#/crypto';
  toast('Per passare alla modalità REALE servono i requisiti nella scheda Modalità della vista Crypto.', 'info');
}

// ---------------- banners ----------------
let bannerSig = '';
function renderBanners() {
  const s = currentStatus(); const list = [];
  if (s?.halted) {
    list.push({ cls: 'banner-danger', text: `Bot bloccato: ${s.haltReason ?? '—'}. Nuovi ingressi sospesi; stop e stop di emergenza restano attivi.`, action: 'unhalt' });
  }
  if (s?.stocksHalted) {   // final review F23: the stock budget's own halt
    list.push({ cls: 'banner-danger', text: `Azioni: blocco di rischio: ${s.stocksHaltReason ?? '—'}. Nuovi acquisti non suggeriti; le vendite restano.`, action: 'unhalt' });
  }
  if (s?.anomalyPauseUntil && Date.parse(s.anomalyPauseUntil) > Date.now()) {
    list.push({ cls: 'banner-warn', text: `Prezzi anomali: nuove decisioni sospese fino alle ${fmt.time(s.anomalyPauseUntil)}.` });
  }
  if (s) {
    if (s.lastDataAt === null || s.lastDataAt === undefined) list.push({ cls: 'banner-warn', text: 'Dati di mercato non ancora disponibili.' });
    else {
      const stale = staleQuotes();
      if (stale.length) {
        const oldest = stale.map(q => q.asOf).reduce((a, b) => (Date.parse(b) < Date.parse(a) ? b : a));
        list.push({ cls: 'banner-warn', text: `Dati non aggiornati dalle ${fmt.time(oldest)}: nessun ordine verrà inviato finché non tornano.` });
      }
    }
  }
  if (state.sseDown) list.push({ cls: 'banner-danger', text: 'Connessione con il motore persa: riprovo…' });
  const sig = JSON.stringify(list);
  if (sig === bannerSig) return;
  bannerSig = sig;
  $('banners').replaceChildren(...list.map(b => h('div', { class: `banner ${b.cls}`, attrs: { role: 'status' } },
    h('span', { text: b.text }),
    b.action === 'unhalt' ? h('button', { class: 'btn btn-ghost', attrs: { type: 'button' }, text: 'Sblocca', on: { click: unhalt } }) : null)));
}
async function unhalt() {
  try {
    const r = await secured('POST', '/api/bot/unhalt', {}, { title: 'Sbloccare il bot?', text: 'Il bot potrà di nuovo aprire posizioni.' });
    if (r !== null) await refreshStatus();
  } catch { /* secured already toasted the error (401 unauthorized is handled by the reload or login flow) */ }
}
function rerender() { renderTopbar(); renderBanners(); }

// ---------------- live column ----------------
const live = $('live');
const liveList = h('div', { class: 'live-list' });
const fgRow = h('div', { class: 'live-fg num', dataset: { live: '' } });
live.append(h('h2', { class: 'live-title', text: 'MERCATO LIVE' }), liveList, fgRow);

const rows = new Map();   // symbol -> { el, name, priceEl, changeEl, noteEl }

function rowFor(q) {
  let r = rows.get(q.symbol);
  if (!r) {
    const name = h('span', { class: 'live-name' });
    const priceEl = h('span', { class: 'live-price num' });
    const changeEl = h('span', { class: 'num' });
    const noteEl = h('span', { class: 'muted' });
    r = { el: h('div', { class: 'live-row', dataset: { live: '' } }, name, priceEl, h('div', { class: 'live-sub' }, changeEl, noteEl)), name, priceEl, changeEl, noteEl };
    rows.set(q.symbol, r);
  }
  return r;
}
function paintRow(q) {
  const r = rowFor(q);
  r.name.textContent = q.displayName || q.symbol;
  r.priceEl.textContent = fmt.price(q.symbol, q.last);
  const c = q.changePct24h;
  r.changeEl.textContent = typeof c === 'number' ? `${c > 0 ? '▲' : c < 0 ? '▼' : ''} ${fmt.pctSigned(c)}`.trim() : '—';
  r.changeEl.className = `num ${fmt.tone(c)}`;
  r.noteEl.textContent = /\.mi$/i.test(q.symbol) ? 'ritardo ~15 min' : '';
  setStale(r.el, q.stale);
}
function renderLive() {
  const quotes = [...state.quotes.values()];
  if (!quotes.length) liveList.replaceChildren(h('div', { class: 'empty', text: 'Nessun titolo in osservazione.' }));
  else { for (const q of quotes) paintRow(q); liveList.replaceChildren(...quotes.map(q => rows.get(q.symbol).el)); }
  const fg = state.fearGreed;
  const has = fg && fg.asOf && typeof fg.value === 'number';
  fgRow.textContent = `Fear & Greed ${has ? fg.value : '—'} · ${has ? fg.label ?? '—' : '—'}`;
  setStale(fgRow, !has || fg.stale);
}
async function loadHud() {
  try {
    const hud = await get('/api/hud', { quiet: true });
    const next = new Map();
    for (const q of hud?.quotes ?? []) next.set(q.symbol, q);
    for (const sym of [...rows.keys()]) if (!next.has(sym)) rows.delete(sym);
    state.quotes = next; state.fearGreed = hud?.fearGreed ?? null;
    renderLive(); rerender();
  } catch { /* offline: the connection banner explains it */ }
}
on('quote', q => {
  if (!q?.symbol) return;
  const known = state.quotes.get(q.symbol);
  // P46: merge by symbol, SSE quotes carry no spark and never clear one
  state.quotes.set(q.symbol, known ? { ...known, displayName: q.displayName ?? known.displayName, market: q.market ?? known.market, last: q.last, changePct24h: q.changePct24h, asOf: q.asOf, stale: q.stale } : q);
  if (known) { paintRow(state.quotes.get(q.symbol)); } else renderLive();
  rerender();
});

// ---------------- log panel ----------------
const logPanel = $('log-panel');
const logLines = h('div', { class: 'log-lines' });
const seen = new Set();
logPanel.append(
  h('div', { class: 'log-head' }, h('span', { text: 'Log' }),
    h('button', { class: 'btn btn-ghost', attrs: { type: 'button', 'aria-label': 'Chiudi log' }, on: { click: () => toggleLog(false) } }, icon('x', 16))),
  logLines);
function toggleLog(open) {
  logPanel.hidden = open === undefined ? !logPanel.hidden : !open;
  if (!logPanel.hidden) logLines.scrollTop = logLines.scrollHeight;
}
function addLogLine(e) {
  const jid = e?.id !== undefined && e.id !== null ? String(e.id) : null;
  if (jid !== null) { if (seen.has(jid)) return; seen.add(jid); }
  const atBottom = logLines.scrollHeight - logLines.scrollTop - logLines.clientHeight < 8;
  const cls = e.kind === 'alert' ? 'warn' : e.kind === 'halt' || e.kind === 'stop' ? 'loss' : '';
  logLines.append(h('div', { class: `log-line ${cls}`, dataset: jid !== null ? { jid } : undefined },
    h('span', { class: 'log-time', text: fmt.time(e.time) }), h('span', { class: 'log-kind', text: fmt.label('journalKind', e.kind) }),
    h('span', { text: e.symbol ?? '' }), h('span', { text: e.message ?? '' })));
  while (logLines.children.length > 200) {    // the id set shrinks with the 200-line cap
    const old = logLines.firstElementChild;
    if (old.dataset.jid !== undefined) seen.delete(old.dataset.jid);
    old.remove();
  }
  if (atBottom) logLines.scrollTop = logLines.scrollHeight;
}
async function loadLog() {
  try {
    const list = await get('/api/journal?limit=50', { quiet: true });
    logLines.replaceChildren(); seen.clear();
    for (const e of [...(list ?? [])].reverse()) addLogLine(e);
  } catch { /* offline */ }
}
on('journal', addLogLine);

document.addEventListener('keydown', e => {
  if (e.key !== 'Escape' || $('modal').open) return;    // with a modal open, Escape closes only the modal (its own cancel handler)
  if (!logPanel.hidden) toggleLog(false);
  document.body.classList.remove('live-open');
});

// ---------------- boot ----------------
on('status', rerender);
on('connection', c => { state.sseDown = !c.up; document.body.classList.toggle('sse-down', state.sseDown); rerender(); });
on('reconnect', () => { loadHud(); loadLog(); refreshStatus().catch(() => {}); });   // final review M25: a status missed while offline
$('banners').setAttribute('aria-live', 'polite');
refreshStatus().catch(() => {});
startStream();
loadHud(); loadLog();
setInterval(loadHud, 60000);
setInterval(() => refreshStatus().catch(() => {}), 30000);
route();

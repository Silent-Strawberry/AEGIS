// Guscio dell'app (stesso schema di BotMercati): barra laterale, router, barra in alto con l'interruttore
// SIMULAZIONE / REALE, il cambio di mercato e il tasto MERCATO che apre la colonna del mercato live.
// Unico modulo con effetti al caricamento.
import { get, loadMarkets, marketList, market, marketName, setMarket, on, withMarket, startJob, watchJob, loadMode, changeMode, currentMode, isReal } from './api.js';
import { h, toast, confirmModal } from './ui.js';
import { icon } from './icons.js';
import { date, num, pctSigned, tone, time } from './format.js';
import { money } from './console.js';

const $ = id => document.getElementById(id);
// [vista, titolo, icona, solo in simulazione]
const NAV = [
  ['panoramica', 'Panoramica', 'gauge'],
  ['azioni', 'Azioni USA ed Europa', 'landmark'],
  ['crypto', 'Crypto', 'bitcoin'],
  ['simulazioni', 'Impostazioni simulazioni', 'flask', true],
  ['conti', 'Impostazioni conti', 'wallet'],
  ['pannello', 'Paper trading', 'book'],
  ['segnali', 'Segnali e stime', 'compass'],
  ['analizza', 'Analizza un titolo', 'search'],
  ['laboratorio', 'Backtest e verifiche', 'line-chart'],
  ['impostazioni', 'Impostazioni', 'settings'],
  ['guida', 'Guida', 'help-circle'],
];
// vecchi indirizzi delle viste rinominate
const OLD = { controllo: 'panoramica', simulazione: 'simulazioni', reale: 'conti', strumenti: 'impostazioni' };
const visible = () => NAV.filter(n => !n[3] || !isReal());

// ---------------- barra laterale e router ----------------
const view = $('view');
const titleEl = h('h1', { text: '' });
function renderNav() {
  $('nav').replaceChildren(...visible().map(([name, title, ic]) => h('a', { attrs: { href: `#/${name}`, title, 'aria-label': title }, dataset: { view: name } }, icon(ic, 22))));
  markActive();
}
function current() { return location.hash.replace(/^#\/?/, '').split('/')[0]; }
function markActive() {
  const name = current();
  for (const a of $('nav').querySelectorAll('a[data-view]')) {
    const active = a.dataset.view === name;
    a.classList.toggle('active', active);
    if (active) a.setAttribute('aria-current', 'page'); else a.removeAttribute('aria-current');
  }
}
let viewAbort = null; let navToken = 0;
async function route() {
  let name = current();
  if (OLD[name]) { location.replace(`#/${OLD[name]}`); return; }
  if (!visible().some(n => n[0] === name)) { location.replace('#/panoramica'); return; }
  const mine = ++navToken;
  viewAbort?.abort();
  viewAbort = new AbortController();
  view.replaceChildren();
  view.scrollTop = 0;
  markActive();
  renderMarkets();
  const navTitle = NAV.find(n => n[0] === name)[1];
  titleEl.textContent = navTitle;
  document.title = `${navTitle} · AEGIS ${marketName()}`;
  try {
    const mod = await import(`./views/${name}.js`);
    if (mine !== navToken) return;
    await mod.mount(view, { signal: viewAbort.signal });
  } catch (e) {
    if (mine !== navToken) return;
    console.error(e);
    view.replaceChildren(h('div', { class: 'error-box' }, 'Impossibile caricare la vista. Riprova.',
      h('button', { class: 'btn btn-ghost', attrs: { type: 'button' }, text: 'Riprova', on: { click: () => route() } })));
  }
}
window.addEventListener('hashchange', route);

// ---------------- interruttore SIMULAZIONE / REALE ----------------
const modeSwitch = h('button', { class: 'mode-switch', attrs: { type: 'button', role: 'switch', 'aria-label': 'Modalità: SIMULAZIONE o REALE' }, on: { click: toggleMode } },
  h('span', { class: 'mode-opt-paper', text: 'SIMULAZIONE' }), h('span', { class: 'mode-track' }, h('span', { class: 'mode-knob' })), h('span', { class: 'mode-opt-live', text: 'REALE' }));
function paintMode() {
  const real = isReal();
  for (const el of [document.documentElement, document.body]) {
    el.classList.toggle('mode-paper', !real);
    el.classList.toggle('mode-live', real);
  }
  modeSwitch.setAttribute('aria-checked', String(real));
  modeSwitch.title = real ? 'REALE: gli ordini approvati nei conti attivi partono davvero. Clic per tornare in SIMULAZIONE.' : 'SIMULAZIONE: nessun ordine reale. Clic per passare a REALE.';
  $('watermark').textContent = real ? 'REALE' : 'SIMULAZIONE';
}
async function toggleMode() {
  const toReal = !isReal();
  if (toReal && !(await confirmModal({
    title: 'Passare alla modalità REALE?',
    text: "In REALE il bot prepara gli ordini per i conti reali che hai attivato in Impostazioni conti (richiede la tua approvazione, oppure li invia in automatico se hai abilitato l'Auto-esecuzione sul conto). Senza conti attivi non succede nulla. La pagina Impostazioni simulazioni si nasconde finché non torni in SIMULAZIONE.",
    confirmLabel: 'Passa a REALE', danger: true,
  }))) return;
  modeSwitch.disabled = true;
  try {
    await changeMode(toReal ? 'reale' : 'simulazione');
    toast(toReal ? 'Modalità REALE attiva.' : 'Modalità SIMULAZIONE attiva: nessun ordine reale.', toReal ? 'warn' : 'success');
  } catch { /* errore gia' mostrato */ }
  finally {
    modeSwitch.disabled = false;
  }
}

// ---------------- barra in alto ----------------
const marketSwitch = h('div', { class: 'market-switch', attrs: { role: 'radiogroup', 'aria-label': 'Mercato' } });
const regimePill = h('span', { class: 'pill', attrs: { title: 'Regime di mercato' } }, h('span', { class: 'dot muted' }), 'Regime —');
const kairaPill = h('button', {
  class: 'pill pill-ai',
  attrs: { type: 'button', title: 'Stato KAIRA AI Mind (clicca per aprire in Panoramica)' },
  on: {
    click: () => {
      if (current() !== 'panoramica') location.hash = '#/panoramica';
      setTimeout(() => document.getElementById('kaira-card')?.scrollIntoView({ behavior: 'smooth', block: 'start' }), 150);
    },
  },
}, icon('brain', 14), 'KAIRA: —');
const lastUpdate = h('span', { class: 'last-update', text: 'Dati —' });
const updateBtn = h('button', { class: 'btn btn-ghost', attrs: { type: 'button', title: 'Scarica gli ultimi prezzi del mercato scelto' }, on: { click: updateData } }, icon('refresh', 16), 'Aggiorna dati');
const logToggle = h('button', { class: 'btn btn-ghost', attrs: { type: 'button' }, on: { click: () => toggleLog() } }, icon('terminal', 16), 'Attività');
const liveBtn = h('button', { class: 'btn btn-market', attrs: { type: 'button', 'aria-controls': 'live', title: 'Apri o chiudi la colonna del mercato live' }, on: { click: () => toggleLive() } }, icon('panel-right', 16), 'MERCATO');
$('topbar').append(titleEl, modeSwitch, marketSwitch, regimePill, kairaPill, lastUpdate, h('span', { class: 'spacer' }), updateBtn, logToggle, liveBtn);

// Crypto mostra solo il mercato crypto, Azioni solo USA ed Europa: le altre pagine li mostrano tutti.
function marketsForView() {
  const all = marketList(); const crypto = m => /crypto/i.test(m.file);
  const v = current();
  if (v === 'crypto') return all.filter(crypto);
  if (v === 'azioni') return all.filter(m => !crypto(m));
  return all;
}
function renderMarkets() {
  const list = marketsForView();
  marketSwitch.hidden = list.length < 1;
  marketSwitch.replaceChildren(...list.map(m => h('button', {
    class: m.file === market() ? 'active' : '', attrs: { type: 'button', role: 'radio', 'aria-checked': String(m.file === market()), title: m.file }, text: m.nome.toUpperCase(),
    on: { click: () => setMarket(m.file) },
  })));
}

let infoToken = 0;
async function loadMarketInfo() {
  const mine = ++infoToken;
  lastUpdate.textContent = 'Dati: carico…';
  try {
    const d = await get(withMarket('/api/mercato'), { quiet: true });
    if (mine !== infoToken) return;
    lastUpdate.textContent = `Dati al ${date(d.datiAl)}`;
    const tn = /RISK-ON/.test(d.regime) ? 'gain' : /NEUTRALE/.test(d.regime) ? 'warn' : 'loss';
    regimePill.replaceChildren(h('span', { class: `dot ${tn === 'loss' ? '' : tn}` }), `Regime ${d.regime.split(' ')[0]}`);
    regimePill.title = `Regime composito ${d.regime} (score ${num(d.regimeScore, 2)}) · lento ${d.regimeLento} · VIX ${num(d.vix, 1)}`;
    renderBanners(d);
  } catch (e) {
    if (mine !== infoToken) return;
    lastUpdate.textContent = 'Dati non disponibili';
    renderBanners(null, e.message);
  }
}

function renderBanners(d, error) {
  const list = [];
  if (error) list.push(['banner-danger', `Dati di mercato non disponibili: ${error}`]);
  if (d?.crashGuard) list.push(['banner-danger', 'CRASH GUARD ATTIVO: crollo rapido del mercato, esposizione ridotta finché il mercato non rimbalza.']);
  if (d?.datiAl) {
    const days = (Date.now() - Date.parse(d.datiAl)) / 86400000;
    if (days > 4) list.push(['banner-warn', `Gli ultimi dati sono del ${date(d.datiAl)}: premi "Aggiorna dati".`]);
  }
  $('banners').replaceChildren(...list.map(([cls, text]) => h('div', { class: `banner ${cls}`, attrs: { role: 'status' } }, h('span', { text }))));
}

async function updateData() {
  updateBtn.disabled = true;
  try {
    const id = await startJob('aggiorna');
    toast(`Aggiornamento dei dati ${marketName()} avviato.`, 'info');
    const j = await watchJob(id);
    toast(j?.codice === 0 ? 'Dati aggiornati.' : 'Aggiornamento terminato con errori: vedi Attività.', j?.codice === 0 ? 'success' : 'error');
    loadMarketInfo(); route();
  } catch { /* l'errore e' gia' stato mostrato */ }
  finally { updateBtn.disabled = false; }
}

// ---------------- colonna MERCATO LIVE ----------------
const live = $('live');
let liveTimer = null;
let liveAbort = null;
function toggleLive(open) {
  const isOpen = open === undefined ? !document.body.classList.contains('live-open') : open;
  document.body.classList.toggle('live-open', isOpen);
  liveBtn.classList.toggle('active', isOpen);
  liveBtn.setAttribute('aria-expanded', String(isOpen));
  try { localStorage.setItem('aegis.live', isOpen ? '1' : '0'); } catch { /* storage non disponibile */ }
  clearInterval(liveTimer);
  if (!isOpen) { liveAbort?.abort(); liveAbort = null; }
  if (isOpen) { loadLive(); liveTimer = setInterval(() => { if (!document.hidden) loadLive(); }, 30000); }
}
function quoteRow(r, cur) {
  const v = r.variazione;
  const price = typeof r.prezzo === 'number' ? (cur ? money(r.prezzo, cur) : num(r.prezzo, r.prezzo < 10 ? 4 : 2)) : '—';
  return h('div', { class: 'live-row' },
    h('span', { class: 'live-name', attrs: { title: r.simbolo } }, h('span', { class: `dot ${r.aperto === true ? 'gain' : 'muted'}`, attrs: { title: r.aperto === true ? 'mercato aperto' : 'mercato chiuso' } }), r.nome),
    h('span', { class: 'live-price num', text: price }),
    h('span', { class: 'live-sub' }, h('span', { text: r.nome === r.simbolo ? (r.valuta ?? '') : r.simbolo }),
      h('span', { class: `num ${tone(v)}`, text: typeof v === 'number' ? pctSigned(v, 2) : '—' })));
}
async function loadLive() {
  liveAbort?.abort();
  liveAbort = new AbortController();
  const sig = liveAbort.signal;
  if (!live.childElementCount) live.append(h('div', { class: 'loading' }, h('span', { class: 'spinner' }), 'Caricamento…'));
  let d;
  try { d = await get('/api/mercatolive', { quiet: true, timeoutMs: 60000, signal: sig }); }
  catch (e) { if (sig.aborted || e?.code === 'aborted') return; live.replaceChildren(h('h2', { class: 'live-title', text: 'MERCATO LIVE' }), h('div', { class: 'empty', text: 'Prezzi live non disponibili.' })); return; }
  if (sig.aborted) return;
  const parts = [h('div', { class: 'live-head' }, h('h2', { class: 'live-title', text: 'MERCATO LIVE' }),
    h('button', { class: 'btn btn-ghost', attrs: { type: 'button', 'aria-label': 'Chiudi' }, on: { click: () => toggleLive(false) } }, icon('x', 14)))];
  parts.push(h('div', { class: 'live-section' }, h('div', { class: 'section-title', text: 'Indici e riferimenti' }), d.indici.map(r => quoteRow(r))));
  for (const m of d.mercati ?? []) {
    if (!m.posizioni?.length) continue;
    parts.push(h('div', { class: 'live-section' }, h('div', { class: 'section-title', text: `Posizioni del bot · ${m.nome}` }), m.posizioni.map(r => quoteRow(r))));
  }
  const fg = d.fearGreed;
  if (fg) {
    const step = Math.max(0, Math.min(100, Math.round(fg.valore / 10) * 10));
    parts.push(h('div', { class: 'live-fg' }, h('div', { class: 'section-title', text: 'Crypto Fear & Greed' }),
      h('div', { text: `${num(fg.valore, 0)} su 100 · ${fg.etichetta}` }), h('div', { class: 'fg-bar' }, h('span', { class: `fg-knob p${step}` })),
      h('div', { class: 'hint', text: 'Sotto 25 paura estrema (spesso vicino ai minimi), sopra 75 avidità estrema (euforia).' })));
  }
  const fx = d.eurUsd;
  if (fx && typeof fx.usdPerEur === 'number') {
    parts.push(h('div', { class: 'live-section' }, h('div', { class: 'section-title', text: 'Cambio Ufficiale BCE' }),
      h('div', { class: 'live-row' },
        h('span', { class: 'live-name', text: 'EUR / USD' }),
        h('span', { class: 'live-price num', text: num(fx.usdPerEur, 4) }),
        h('span', { class: 'live-sub muted', text: fx.asOf ? `del ${fx.asOf}` : (fx.fonte ?? 'BCE') }))));
  }
  parts.push(h('div', { class: 'live-time', text: `Aggiornato alle ${time(d.ora * 1000)} · ogni 30 s · fonte Yahoo Finance (ritardo possibile)` }));
  live.replaceChildren(...parts);
}

// ---------------- pannello attivita' (lavori del server) ----------------
const logPanel = $('log-panel');
const logLines = h('div', { class: 'log-lines job-list' });
logPanel.append(
  h('div', { class: 'log-head' }, h('span', { text: 'Attività' }),
    h('button', { class: 'btn btn-ghost', attrs: { type: 'button', 'aria-label': 'Chiudi' }, on: { click: () => toggleLog(false) } }, icon('x', 16))),
  logLines);
function toggleLog(open) {
  logPanel.hidden = open === undefined ? !logPanel.hidden : !open;
  if (!logPanel.hidden) loadJobs();
}
async function loadJobs() {
  try {
    const r = await get('/api/lavori', { quiet: true });
    const list = r?.lavori ?? [];
    if (!list.length) { logLines.replaceChildren(h('div', { class: 'empty', text: 'Nessuna attività in questa sessione.' })); return; }
    logLines.replaceChildren(...list.map(j => h('div', { class: `log-line ${j.inCorso ? 'warn' : j.codice === 0 ? '' : 'loss'}` },
      h('span', { class: 'log-time', text: j.inCorso ? 'in corso' : j.codice === 0 ? 'ok' : 'errore' }),
      h('span', { class: 'log-kind', text: `${num(j.secondi, 0)} s` }),
      h('span', { text: `${j.comando}  (${j.mercato})` }))));
  } catch { /* server non raggiungibile */ }
}
on('job', () => { if (!logPanel.hidden) loadJobs(); });
on('jobDone', () => { if (!logPanel.hidden) loadJobs(); });
setInterval(() => { if (!logPanel.hidden) loadJobs(); }, 3000);
document.addEventListener('keydown', e => { if (e.key === 'Escape' && !$('modal').open) toggleLog(false); });

async function refreshKairaPill() {
  try {
    const k = await get('/api/kaira/status?probe=1', { quiet: true, timeoutMs: 4000 });
    const st = k?.status ?? {};
    const on = Boolean(k?.enabled);
    const online = Boolean(st.online && st.canChat);
    const cls = !on ? '' : online ? 'gain' : 'warn';
    const lbl = !on ? 'KAIRA: OFF' : k?.running ? 'KAIRA: ANALISI...' : online ? `KAIRA: ONLINE` : 'KAIRA: OFFLINE';
    kairaPill.className = `pill pill-ai ${cls}`.trim();
    kairaPill.replaceChildren(icon('brain', 14), lbl);
    kairaPill.title = online
      ? `KAIRA AI online (${st.activeModel || 'modello locale'}) · ${k?.config?.baseUrl || ''}`
      : (st.error || 'KAIRA AI offline su 127.0.0.1:8765 — clicca per dettagli');
  } catch { /* non bloccante */ }
}

// ---------------- avvio ----------------
on('market', () => { renderMarkets(); loadMarketInfo(); route(); });
on('mode', () => { paintMode(); renderNav(); route(); });
paintMode();
(async () => {
  await loadMode();
  paintMode();
  renderNav();
  try { await loadMarkets(); } catch { /* il messaggio e' gia' stato mostrato */ }
  renderMarkets();
  route();
  loadMarketInfo();
  refreshKairaPill();
  setInterval(() => { if (!document.hidden) refreshKairaPill(); }, 45000);
  let liveOpen = true;
  try { liveOpen = localStorage.getItem('aegis.live') !== '0'; } catch { /* storage non disponibile */ }
  toggleLive(liveOpen && window.innerWidth >= 1100);
})();
void currentMode;

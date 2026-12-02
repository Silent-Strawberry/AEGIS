// Guscio dell'app (stesso schema di BotMercati): barra laterale, router, barra in alto con il cambio di mercato,
// avvisi e pannello delle attivita'. Unico modulo con effetti al caricamento.
import { get, loadMarkets, marketList, market, marketName, setMarket, on, withMarket, startJob, watchJob } from './api.js';
import { h, toast } from './ui.js';
import { icon } from './icons.js';
import { date, num } from './format.js';

const $ = id => document.getElementById(id);
const NAV = [
  ['controllo', 'Controllo bot', 'gauge'], ['simulazione', 'Simulazione che impara', 'flask'], ['reale', 'Conto reale', 'wallet'], ['pannello', 'Paper trading', 'book'],
  ['segnali', 'Segnali', 'compass'], ['analizza', 'Analizza un titolo', 'line-chart'], ['laboratorio', 'Backtest e verifiche', 'terminal'],
  ['strumenti', 'Strumenti', 'settings'],
];

// ---------------- barra laterale e router ----------------
const view = $('view');
const titleEl = h('h1', { text: '' });
for (const [name, title, ic] of NAV) {
  $('nav').append(h('a', { attrs: { href: `#/${name}`, title, 'aria-label': title }, dataset: { view: name } }, icon(ic, 22)));
}
// categoria Crypto: passa al mercato crypto e apre il controllo del bot
const cryptoLink = h('a', { class: 'rail-crypto', attrs: { href: '#/controllo', title: 'Crypto', 'aria-label': 'Crypto' }, on: { click: e => {
  const c = marketList().find(m => /crypto/i.test(m.file));
  if (c) { e.preventDefault(); setMarket(c.file); location.hash = '#/controllo'; }
} } }, icon('bitcoin', 22));
$('nav').append(h('div', { class: 'rail-sep' }), cryptoLink);
let viewAbort = null; let navToken = 0;
async function route() {
  const name = location.hash.replace(/^#\/?/, '').split('/')[0];
  if (!NAV.some(n => n[0] === name)) { location.replace('#/controllo'); return; }
  const mine = ++navToken;
  viewAbort?.abort();
  viewAbort = new AbortController();
  view.replaceChildren();
  for (const a of $('nav').querySelectorAll('a[data-view]')) {
    const active = a.dataset.view === name;
    a.classList.toggle('active', active);
    if (active) a.setAttribute('aria-current', 'page'); else a.removeAttribute('aria-current');
  }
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

// ---------------- barra in alto ----------------
const marketSwitch = h('div', { class: 'market-switch', attrs: { role: 'radiogroup', 'aria-label': 'Mercato' } });
const regimePill = h('span', { class: 'pill', attrs: { title: 'Regime di mercato' } }, h('span', { class: 'dot muted' }), 'Regime —');
const lastUpdate = h('span', { class: 'last-update', text: 'Dati —' });
const updateBtn = h('button', { class: 'btn btn-primary', attrs: { type: 'button' }, on: { click: updateData } }, icon('refresh', 16), 'Aggiorna dati');
const logToggle = h('button', { class: 'btn btn-ghost', attrs: { type: 'button' }, on: { click: () => toggleLog() } }, icon('terminal', 16), 'Attività');
$('topbar').append(titleEl, marketSwitch, regimePill, lastUpdate, updateBtn, logToggle);

function renderMarkets() {
  cryptoLink.classList.toggle('active', /crypto/i.test(market()));
  marketSwitch.replaceChildren(...marketList().map(m => h('button', {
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
    const tone = /RISK-ON/.test(d.regime) ? 'gain' : /NEUTRALE/.test(d.regime) ? 'warn' : 'loss';
    regimePill.replaceChildren(h('span', { class: `dot ${tone === 'loss' ? '' : tone}` }), `Regime ${d.regime.split(' ')[0]}`);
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

// ---------------- avvio ----------------
on('market', () => { renderMarkets(); loadMarketInfo(); route(); });
(async () => {
  try { await loadMarkets(); } catch { /* il messaggio e' gia' stato mostrato */ }
  renderMarkets();
  route();
  loadMarketInfo();
})();

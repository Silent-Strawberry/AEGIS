// Pannello: KPIs, price grid with sparklines, alerts and the last journal rows.
import { get, on } from '../api.js';
import { h, card, loadInto, setStale } from '../ui.js';
import { icon } from '../icons.js';
import { sparkline, autoRedraw } from '../charts.js';
import { eur, eurSigned, pctSigned, price, time, dateTime, label, tone, todayRome, TAX_NOTE } from '../format.js';

export const title = 'Pannello';

const REFRESH_MS = 30000;
const JOURNAL_ROWS = 10;
const MAX_ALERTS = 30;
const ALERT_TONE = { danger: 'loss', warn: 'warn', info: 'muted' };

function kpi(name) {
  const value = h('div', { class: 'kpi-value' });
  const sub = h('div', { class: 'kpi-sub' });
  const note = h('div', { class: 'hint' });
  return { value, sub, note, el: h('div', { class: 'kpi', dataset: { live: '' } }, h('div', { class: 'kpi-label', text: name }), value, sub, note) };
}
const arrow = c => (typeof c === 'number' ? (c > 0 ? '▲ ' : c < 0 ? '▼ ' : '') : '');

export async function mount(root, { signal } = {}) {
  const year = todayRome().slice(0, 4);
  const kpis = {
    total: kpi('Valore portafoglio'), today: kpi('P&L oggi'), pnl: kpi('P&L totale'), cash: kpi('Liquidità'), tax: kpi(`Tasse stimate ${year}`),
  };
  kpis.today.sub.textContent = 'solo crypto';
  kpis.tax.note.textContent = TAX_NOTE;
  const kpiRow = h('div', { class: 'grid-kpi' }, Object.values(kpis).map(k => k.el));

  const grid = h('div', { class: 'quote-grid' });
  const tiles = new Map();   // symbol -> tile
  const alertsCard = card('Avvisi');
  const journalCard = card('Diario (ultime righe)', { actions: h('a', { attrs: { href: '#/diario' }, text: 'Apri il diario' }) });

  let alerts = [];
  let journal = []; let journalReady = false;

  // ---- KPIs ----
  function paintKpis(hud) {
    const p = hud?.portfolio ?? {};
    kpis.total.value.textContent = eur(p.totalEur);
    kpis.total.sub.textContent = `Crypto ${eur(p.cryptoEur)} · Azioni ${eur(p.stocksEur)}`;
    kpis.today.value.textContent = eurSigned(p.pnlTodayEur);
    kpis.today.value.className = `kpi-value ${tone(p.pnlTodayEur)}`;
    kpis.pnl.value.textContent = eurSigned(p.pnlTotalEur);
    kpis.pnl.value.className = `kpi-value ${tone(p.pnlTotalEur)}`;
    kpis.cash.value.textContent = eur(p.cashEur);
    kpis.tax.value.textContent = eur(hud?.taxYear?.taxEur);
    kpis.tax.sub.textContent = `Da accantonare ${eur(hud?.taxYear?.setAsideEur)}`;
  }

  // ---- tiles ----
  function makeTile(symbol) {
    const ac = new AbortController();
    const sig = signal ? AbortSignal.any([signal, ac.signal]) : ac.signal;
    const t = { symbol, ac, base: [], last: null };
    t.name = h('span', { class: 'quote-name' });
    t.price = h('div', { class: 'quote-price num' });
    t.change = h('div', { class: 'num' });
    t.note = h('div', { class: 'hint' });
    t.canvas = h('canvas', { class: 'spark', attrs: { 'aria-hidden': 'true' } });
    t.el = h('a', { class: 'quote-tile', attrs: { href: '#/stime', title: 'Apri le stime' }, dataset: { live: '' } },
      h('div', { class: 'quote-head' }, t.name, h('span', { class: 'muted quote-symbol', text: symbol })), t.price, t.change, t.note, t.canvas);
    t.sig = sig;
    return t;
  }
  const sparkValues = t => [...t.base, ...(typeof t.last === 'number' ? [t.last] : [])];
  function paintTile(t, q) {
    t.name.textContent = q.displayName || q.symbol;
    t.price.textContent = price(q.symbol, q.last);
    t.change.textContent = typeof q.changePct24h === 'number' ? `${arrow(q.changePct24h)}${pctSigned(q.changePct24h)}` : '—';
    t.change.className = `num ${tone(q.changePct24h)}`;
    t.note.textContent = [`agg. ${time(q.asOf)}`, /\.mi$/i.test(q.symbol) ? 'ritardo ~15 min' : null].filter(Boolean).join(' · ');
    setStale(t.el, q.stale === true);   // P64: the server's flag only
    t.last = q.last;
  }
  function paintQuotes(quotes) {
    const list = quotes ?? [];
    const seen = new Set(list.map(q => q.symbol));
    for (const [s, t] of tiles) if (!seen.has(s)) { t.ac.abort(); tiles.delete(s); }
    const fresh = [];
    for (const q of list) {
      let t = tiles.get(q.symbol);
      if (!t) { tiles.set(q.symbol, t = makeTile(q.symbol)); fresh.push(t); }
      t.base = Array.isArray(q.spark) ? q.spark : [];
      paintTile(t, q);
    }
    if (!list.length) grid.replaceChildren(h('div', { class: 'empty', text: 'Nessun titolo in osservazione: aggiungi una watchlist in Crypto o Azioni.' }));
    else grid.replaceChildren(...list.map(q => tiles.get(q.symbol).el));
    for (const t of fresh) t.redraw = autoRedraw(t.canvas, () => sparkline(t.canvas, sparkValues(t)), t.sig);   // after attaching: the size comes from the layout
    for (const t of tiles.values()) t.redraw?.();
  }

  // ---- alerts ----
  function paintAlerts() {
    alertsCard.body.replaceChildren(alerts.length
      ? h('ul', { class: 'alert-list' }, alerts.map(a => {
        const text = a.link && /^#\//.test(a.link) ? h('a', { attrs: { href: a.link }, text: a.text }) : h('span', { text: a.text });
        return h('li', { class: `alert-row ${ALERT_TONE[a.level] ?? 'muted'}` }, icon('alert-triangle', 18), text);
      }))
      : h('div', { class: 'empty', text: 'Nessun avviso.' }));
  }
  function mergeAlerts(fromHud) {
    const ids = new Set(fromHud.map(a => a.id));
    const kept = alerts.filter(a => typeof a.id === 'string' && a.id.startsWith('j') && !ids.has(a.id));   // journal alerts arrive only by SSE
    alerts = [...fromHud, ...kept].slice(0, MAX_ALERTS);
  }

  // ---- journal ----
  function journalNode() {
    return h('ul', { class: 'journal-list' }, journal.map(e => h('li', { class: 'journal-row' },
      h('span', { class: 'muted num', text: dateTime(e.time) }),
      h('span', { class: 'journal-kind', text: label('journalKind', e.kind) }),
      e.symbol ? h('span', { class: 'journal-symbol', text: e.symbol }) : null,
      h('span', { class: 'journal-msg', text: e.message ?? '' }))));
  }
  const paintJournal = () => journalCard.body.replaceChildren(journal.length ? journalNode() : h('div', { class: 'empty', text: 'Il diario è vuoto.' }));
  const loadJournal = async () => {
    journal = (await get(`/api/journal?limit=${JOURNAL_ROWS}`, { quiet: true, signal })) ?? [];
    journalReady = true;
    return journal;
  };

  // ---- refresh ----
  function apply(hud) {
    paintKpis(hud); paintQuotes(hud?.quotes); mergeAlerts(hud?.alerts ?? []); paintAlerts();
  }
  async function refresh() {
    try { apply(await get('/api/hud', { quiet: true, signal })); } catch { /* keep what is shown: the connection banner explains it */ }
    try { await loadJournal(); paintJournal(); } catch { /* idem */ }
  }
  const timer = setInterval(refresh, REFRESH_MS);
  signal?.addEventListener('abort', () => clearInterval(timer), { once: true });
  on('reconnect', refresh, signal);

  on('quote', q => {
    const t = q && tiles.get(q.symbol); if (!t) return;
    paintTile(t, { ...q, displayName: q.displayName ?? t.name.textContent });   // P46: the sparkline keeps its history, only its last point changes
    t.redraw?.();
  }, signal);
  on('alert', a => {
    if (!a || typeof a.id !== 'string') return;
    alerts = [a, ...alerts.filter(x => x.id !== a.id)].slice(0, MAX_ALERTS);
    paintAlerts();
  }, signal);
  on('journal', e => {
    if (!e || !journalReady) return;
    journal = [e, ...journal.filter(x => x.id !== e.id)].slice(0, JOURNAL_ROWS);
    paintJournal();
  }, signal);

  const content = h('div', { class: 'pannello' });
  root.append(content);
  await loadInto(content, () => get('/api/hud', { quiet: true, signal }), hud => {
    apply(hud);
    loadInto(journalCard.body, loadJournal, journalNode, { signal, isEmpty: d => d.length === 0, emptyText: 'Il diario è vuoto.' }).catch(() => {});
    return [kpiRow, grid, alertsCard.el, journalCard.el];
  }, { signal });
  for (const t of tiles.values()) t.redraw?.();   // the tiles are attached only once render has returned
}

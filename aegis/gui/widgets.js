// Componenti condivisi dalle viste di AEGIS: riquadro descrittivo, indicatori, stime per titolo (come le
// "Stime" di BotMercati) e diario con filtri, dettagli ed esportazione CSV (come il "Diario" di BotMercati).
import { h, card, field, select, textInput, btn } from './ui.js';
import { rangeBar, autoRedraw, lineChart } from './charts.js';
import { get } from './api.js';
import { num, pct, pctSigned, tone, date, dateTime, time, ESTIMATES_BANNER } from './format.js';
import { money } from './console.js';

/** Riquadro descrittivo in cima a una pagina: titolo, paragrafi e un elenco puntato facoltativo. */
export function desc(title, paragraphs = [], bullets = []) {
  return h('section', { class: 'desc', attrs: { role: 'note' } }, h('h2', { text: title }),
    paragraphs.map(p => h('p', { text: p })), bullets.length ? h('ul', null, bullets.map(b => h('li', { text: b }))) : null);
}

export function kpi(label, value, sub, cls = '') {
  return h('div', { class: 'kpi' }, h('div', { class: 'kpi-label', text: label }), h('div', { class: `kpi-value ${cls}`.trim(), text: value }), sub ? h('div', { class: 'kpi-sub', text: sub }) : null);
}

export const css = n => getComputedStyle(document.documentElement).getPropertyValue(n).trim();

// ---------------------------------------------------------------- stime

const LIGHT = { green: 'Trend favorevole', yellow: 'Segnali misti', red: 'Trend sfavorevole' };
const MOMENTUM = [['1 mese', 'mom1m'], ['3 mesi', 'mom3m'], ['6 mesi', 'mom6m'], ['12 mesi', 'mom12m']];

export function trendText(e) {
  if (typeof e?.sopraMedia200 !== 'boolean') return 'Media a 200 sedute: dati insufficienti';
  return `${e.sopraMedia200 ? 'Sopra' : 'Sotto'} la media a 200 sedute, pendenza 20 sedute ${pctSigned(e.pendenzaMedia200)}`;
}

function rangeBlock(name, range, last, cur, signal) {
  const canvas = h('canvas', { class: 'range', attrs: { 'aria-hidden': 'true' } });
  const r = { low95: range?.low95, low68: range?.low68, high68: range?.high68, high95: range?.high95 };
  autoRedraw(canvas, () => rangeBar(canvas, r, last), signal);
  const p = v => money(v, cur, v < 10 ? 4 : 2);
  return h('div', { class: 'range-block' },
    h('div', { class: 'range-title', text: `${name} · probabilità di rialzo ${pct(range?.pSu, 0)}` }), canvas,
    h('div', { class: 'hint num', text: `68%: ${p(range?.low68)} – ${p(range?.high68)} · 95%: ${p(range?.low95)} – ${p(range?.high95)}` }));
}

export function estimateCard(e, cur, signal) {
  const light = h('span', { class: 'light-chip' }, h('span', { class: `light light-${e.luce}` }), LIGHT[e.luce] ?? '—');
  const c = card(e.simbolo, { actions: light, cls: 'estimate' });
  const p = v => money(v, cur, v < 10 ? 4 : 2);
  c.body.append(
    h('div', { class: 'estimate-price num', text: p(e.ultimo) }),
    h('div', { class: 'hint', text: `chiusura del ${date(e.data)}` }),
    h('div', { text: trendText(e) }),
    h('div', { class: 'momentum chips' }, MOMENTUM.map(([name, key]) => h('span', { class: 'chip' }, `${name} `, h('span', { class: `num ${tone(e[key])}`, text: pctSigned(e[key]) })))),
    h('ul', { class: 'indicators' }, [
      `RSI 14 ${num(e.rsi14, 0)}`, `ATR ${pct(e.atrPct)}`, `Volatilità annua ${pct(e.volAnnua)}`, `Dal massimo di 1 anno ${pct(e.dalMassimo)}`,
      `52 settimane ${p(e.min52)} – ${p(e.max52)}`, `P(su) del modello ${pct(e.pSu, 0)} · P(batte la mediana) ${pct(e.pRel, 0)}`,
    ].map(t => h('li', { class: 'num', text: t }))),
    rangeBlock('Tra 1 settimana', e.settimana, e.ultimo, cur, signal),
    rangeBlock('Tra 1 mese', e.mese, e.ultimo, cur, signal),
    ...(e.spiegazioni?.length ? [h('ul', { class: 'explanations' }, e.spiegazioni.map(t => h('li', { text: t })))] : []));
  return c.el;
}

/** Sezione completa delle stime: banner, elenco dei titoli mancanti e griglia delle schede. */
export function estimatesView(d, signal) {
  const cur = d.mercato?.valuta ?? 'EUR';
  return [
    h('div', { class: 'banner banner-info', attrs: { role: 'note' }, text: `${ESTIMATES_BANNER} Fasce di prezzo lognormali con la volatilità recente e il drift prudente del modello: il 68% delle volte il prezzo è finito nella fascia stretta, il 95% in quella larga.` }),
    d.mancanti?.length ? h('div', { class: 'hint missing', text: `Dati insufficienti per: ${d.mancanti.join(', ')}` }) : null,
    d.stime?.length ? h('div', { class: 'estimate-grid' }, d.stime.map(e => estimateCard(e, cur, signal))) : h('div', { class: 'empty', text: 'Nessun titolo da stimare.' }),
  ];
}

// ---------------------------------------------------------------- diario

const PAGE = 200;

function csvCell(v) {
  const s = v === null || v === undefined ? '' : String(v);
  return /[;"\n]/.test(s) ? `"${s.replace(/"/g, '""')}"` : s;
}
/** Scarica righe come CSV con separatore ; (si apre direttamente in Excel). */
export function downloadCsv(filename, header, rows) {
  const txt = '﻿' + [header, ...rows].map(r => r.map(csvCell).join(';')).join('\r\n');
  const url = URL.createObjectURL(new Blob([txt], { type: 'text/csv;charset=utf-8' }));
  const a = h('a', { attrs: { href: url, download: filename } });
  document.body.append(a); a.click(); a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 5000);
}

/**
 * Diario con filtri (Tipo, Dal, Al, Simbolo), tabella con "Dettagli" chiusi, "Carica altri" ed esportazione CSV.
 * entries: [{ id, time (ms o data AAAA-MM-GG), kind, kindLabel, cls, market, symbol, message, details: {chiave: valore} }]
 */
export function journal(title, entries, { kinds, filename = 'diario-aegis.csv', emptyText = 'Nessuna voce per questi filtri.', showMarket = true } = {}) {
  const f = { kind: '', from: '', to: '', sym: '' };
  let limit = PAGE;
  const open = new Set();
  const kindSel = select([{ value: '', label: 'Tutti' }, ...kinds.map(([v, l]) => ({ value: v, label: l }))], '');
  const fromIn = textInput({ type: 'date' }); const toIn = textInput({ type: 'date' });
  const symIn = textInput({ placeholder: 'es. ENI.MI' });
  const err = h('div', { class: 'loss' });
  const listBox = h('div');
  const day = e => (typeof e.time === 'number' ? new Date(e.time).toISOString().slice(0, 10) : String(e.time).slice(0, 10));
  const filtered = () => entries.filter(e => (!f.kind || e.kind === f.kind) && (!f.from || day(e) >= f.from) && (!f.to || day(e) <= f.to)
    && (!f.sym || (e.symbol ?? '').toUpperCase().includes(f.sym)));
  const when = e => (typeof e.time === 'number' ? dateTime(e.time) : date(e.time));
  function rowFor(e) {
    let details = null;
    const lines = Object.entries(e.details ?? {}).filter(([, v]) => v !== null && v !== undefined && v !== '');
    if (lines.length) {
      details = h('details', { class: 'journal-details' }, h('summary', { text: 'Dettagli' }), h('ul', { class: 'journal-data' }, lines.map(([k, v]) => h('li', { text: `${k}: ${v}` }))));
      details.open = open.has(e.id);
      details.addEventListener('toggle', () => { if (details.open) open.add(e.id); else open.delete(e.id); });
    }
    return h('tr', null, h('td', { class: 'num', text: when(e) }), h('td', null, h('span', { class: `act-kind ${e.cls ?? ''}`, text: e.kindLabel ?? e.kind })),
      showMarket ? h('td', { text: e.market || '—' }) : null, h('td', { text: e.symbol || '—' }),
      h('td', { class: 'journal-msg' }, h('div', { text: e.message }), details));
  }
  function paint() {
    const rows = filtered();
    if (!rows.length) { listBox.replaceChildren(h('div', { class: 'empty', text: emptyText })); return; }
    const shown = rows.slice(0, limit);
    listBox.replaceChildren(
      h('div', { class: 'hint', text: `${rows.length} voci${rows.length > shown.length ? `, mostrate le prime ${shown.length}` : ''}` }),
      h('div', { class: 'table-wrap' }, h('table', { class: 'table' },
        h('thead', null, h('tr', null, ['Data', 'Tipo', showMarket ? 'Mercato' : null, 'Simbolo', 'Messaggio'].filter(Boolean).map(t => h('th', { text: t })))),
        h('tbody', null, shown.map(rowFor)))),
      ...(rows.length > shown.length ? [h('div', { class: 'form-actions' }, btn('Carica altri', () => { limit += PAGE; paint(); }))] : []));
  }
  const apply = btn('Applica', () => {
    if (fromIn.value && toIn.value && fromIn.value > toIn.value) { err.textContent = 'La data iniziale non può seguire quella finale.'; return; }
    err.textContent = '';
    Object.assign(f, { kind: kindSel.value, from: fromIn.value, to: toIn.value, sym: symIn.value.trim().toUpperCase() });
    limit = PAGE; paint();
  }, 'btn-primary');
  symIn.addEventListener('keydown', e => { if (e.key === 'Enter') apply.click(); });
  const exportBtn = btn('Esporta CSV', () => downloadCsv(filename, ['Data', 'Tipo', 'Mercato', 'Simbolo', 'Messaggio', 'Dettagli'],
    filtered().map(e => [when(e), e.kindLabel ?? e.kind, e.market ?? '', e.symbol ?? '', e.message, Object.entries(e.details ?? {}).map(([k, v]) => `${k}: ${v}`).join(' | ')])), 'btn-ghost');
  const c = card(title);
  c.body.append(
    h('div', { class: 'filters' }, field('Tipo', kindSel), field('Dal', fromIn), field('Al', toIn), field('Simbolo', symIn), apply, exportBtn),
    err, h('div', { class: 'hint', text: 'Esporta CSV salva le voci filtrate: separatore ; e codifica UTF-8, si apre direttamente in Excel.' }), listBox);
  paint();
  return { el: c.el, update(next) { entries = next; paint(); } };
}

// eventi del bot (registro del server) -> voci del diario
export const BOT_KINDS = [
  ['acquisto', 'ACQUISTO', 'gain'], ['vendita', 'VENDITA', 'loss'], ['studio', 'STUDIO', 'warn'], ['ciclo', 'CICLO', 'muted'], ['avvio', 'AVVIO', 'gain'],
  ['pausa', 'PAUSA', 'warn'], ['kill', 'KILL-SWITCH', 'loss'], ['spike', 'SPIKE MERCATO', 'loss'], ['ai', 'KAIRA AI', ''], ['reale', 'CONTO REALE', 'warn'], ['modo', 'MODALITÀ', 'warn'], ['config', 'IMPOSTAZIONI', 'muted'],
  ['info', 'INFO', 'muted'], ['errore', 'ERRORE', 'loss'],
];
export function botEntries(events, nameOf) {
  return (events ?? []).map((e, i) => {
    const k = BOT_KINDS.find(x => x[0] === e.tipo);
    const sym = /(ACQUISTO|VENDITA) (\S+)/.exec(e.testo)?.[2] ?? '';
    return { id: `${e.t}-${i}`, time: e.t * 1000, kind: e.tipo, kindLabel: k?.[1] ?? e.tipo.toUpperCase(), cls: k?.[2] ?? 'muted', market: e.mercato ? nameOf(e.mercato) : '', symbol: sym, message: e.testo };
  });
}

// ---------------------------------------------------------------- grafici con periodo LIVE / D / W / M / Y

export const PERIODS = [
  ['live', 'LIVE', "In diretta: l'ultima seduta a barre di 5 minuti, aggiornata ogni minuto"],
  ['d', 'D', 'Giorno: un punto per ogni seduta'],
  ['w', 'W', 'Settimana: un punto per settimana (chiusura del venerdì)'],
  ['m', 'M', 'Mese: un punto per mese (chiusura di fine mese)'],
  ['y', 'Y', 'Anno: un punto per anno (chiusura di fine anno)'],
];

function bucketOf(day, period) {
  if (period === 'm') return day.slice(0, 7);
  if (period === 'y') return day.slice(0, 4);
  const t = Date.parse(`${day}T00:00:00Z`);
  return new Date(t - ((new Date(t).getUTCDay() + 6) % 7) * 86400000).toISOString().slice(0, 10); // lunedì della settimana
}

/** Riduce una serie giornaliera [{data: 'AAAA-MM-GG', ...}] a un punto per settimana, mese o anno (l'ultimo del periodo). */
export function resample(points, period) {
  if (period === 'd' || points.length < 2) return points;
  const out = [points[0]];
  for (let i = 1; i < points.length; i++) {
    const last = i === points.length - 1;
    if (last || bucketOf(points[i].data, period) !== bucketOf(points[i + 1].data, period)) out.push(points[i]);
  }
  return out;
}

const X_FORMAT = {
  live: v => time(v).slice(0, 5),
  d: date,
  w: v => `sett. ${date(v)}`,
  m: v => (typeof v === 'string' ? `${v.slice(5, 7)}/${v.slice(0, 4)}` : date(v)),
  y: v => (typeof v === 'string' ? v.slice(0, 4) : date(v)),
};

/**
 * Grafico della curva del capitale con i pulsanti LIVE / D / W / M / Y.
 * points: [{ data, aegis, benchmark }] giornalieri; live: (signal) => Promise<{ punti: [{t, aegis, benchmark}], nota }> oppure null.
 * Il periodo scelto resta memorizzato per ogni grafico (id).
 */
export function periodChart({ id, points = [], cur = 'EUR', botLabel = 'Bot', benchLabel = 'Indice', live = null, signal, ariaLabel }) {
  const key = `aegis.periodo.${id}`;
  let period = 'd';
  try { period = localStorage.getItem(key) ?? 'd'; } catch { /* storage non disponibile */ }
  if (!PERIODS.some(p => p[0] === period)) period = 'd';
  let liveData = null; let liveErr = ''; let timer = null; let liveCtl = null;
  const canvas = h('canvas', { class: 'chart', attrs: { role: 'img', 'aria-label': ariaLabel ?? `Curva del capitale: ${botLabel} e ${benchLabel}` } });
  const note = h('div', { class: 'hint chart-note' });
  const bar = h('div', { class: 'period-switch', attrs: { role: 'radiogroup', 'aria-label': 'Periodo del grafico' } });
  const paintBar = () => {
    bar.replaceChildren(...PERIODS.map(([p, label, help]) => h('button', {
      class: `${p === period ? 'active' : ''} ${p === 'live' ? 'p-live' : ''}`.trim(),
      attrs: { type: 'button', role: 'radio', 'aria-checked': String(p === period), title: help }, text: label,
      on: { click: () => setPeriod(p) },
    })));
  };
  const draw = () => {
    const c = name => css(name);
    if (period === 'live') {
      if (!live) { note.textContent = 'Dati in diretta non disponibili per questo grafico.'; lineChart(canvas, { times: [], series: [] }); return; }
      if (!liveData) { note.textContent = liveErr || 'Carico i prezzi in diretta…'; lineChart(canvas, { times: [], series: [] }); return; }
      const pts = liveData.punti ?? [];
      note.textContent = pts.length ? liveData.nota ?? '' : 'Nessun prezzo in diretta disponibile in questo momento.';
      lineChart(canvas, {
        times: pts.map(p => p.t * 1000), xFormat: X_FORMAT.live, yFormat: v => money(v, cur, 0),
        series: [{ label: botLabel, values: pts.map(p => p.aegis), color: c('--accent') }, { label: benchLabel, values: pts.map(p => p.benchmark), color: c('--text-3'), dashed: true }],
      });
      return;
    }
    const pts = resample(points, period);
    note.textContent = PERIODS.find(p => p[0] === period)[2] + (pts.length ? ` · ${num(pts.length, 0)} punti` : '');
    lineChart(canvas, {
      times: pts.map(p => p.data), xFormat: X_FORMAT[period], yFormat: v => money(v, cur, 0),
      series: [{ label: botLabel, values: pts.map(p => p.aegis), color: c('--accent') }, { label: benchLabel, values: pts.map(p => p.benchmark), color: c('--text-3'), dashed: true }],
    });
  };
  async function loadLive() {
    if (!live || signal?.aborted) return;
    liveCtl?.abort(); liveCtl = new AbortController();
    const onAbort = () => liveCtl?.abort();
    signal?.addEventListener('abort', onAbort, { once: true });
    try { liveData = await live(liveCtl.signal); liveErr = ''; } catch (e) { if (liveCtl.signal.aborted) return; liveErr = `Prezzi in diretta non disponibili: ${e.message ?? e}`; }
    finally { signal?.removeEventListener('abort', onAbort); }
    if (period === 'live') draw();
  }
  function setPeriod(p) {
    if (signal?.aborted) return;
    period = p;
    try { localStorage.setItem(key, p); } catch { /* storage non disponibile */ }
    paintBar();
    clearInterval(timer); timer = null;
    if (p === 'live') { loadLive(); timer = setInterval(loadLive, 60000); }
    draw();
  }
  signal?.addEventListener('abort', () => { clearInterval(timer); liveCtl?.abort(); }, { once: true });
  paintBar();
  const el = h('div', { class: 'period-chart' }, h('div', { class: 'period-head' }, bar, note), h('div', { class: 'chart-wrap' }, canvas));
  queueMicrotask(() => { if (signal?.aborted) return; autoRedraw(canvas, draw, signal); setPeriod(period); });
  return {
    el,
    update(next, o = {}) {
      points = next ?? [];
      if (o.cur) cur = o.cur;
      if (o.botLabel) botLabel = o.botLabel;
      if (o.benchLabel) benchLabel = o.benchLabel;
      if (period !== 'live') draw(); else loadLive();
    },
  };
}

/**
 * Sorgente LIVE per un portafoglio: posizioni [{titolo, valore}] e liquidità nella valuta del conto, valore alla chiusura
 * precedente = base. Restituisce la funzione da passare a periodChart({ live }).
 */
export function portfolioLive(file, getPortfolio) {
  return async signal => {
    const pf = await getPortfolio(signal);
    if (!pf || !(pf.base > 0)) throw new Error('nessun portafoglio da seguire');
    const pesi = pf.posizioni.filter(p => p.valore > 0).map(p => `${p.titolo}:${(p.valore / pf.base).toFixed(6)}`).join(',');
    const cassa = Math.max(0, Math.min(1, (pf.liquidita ?? 0) / pf.base));
    const d = await get(`/api/intraday?m=${encodeURIComponent(file)}&pesi=${encodeURIComponent(pesi)}&cassa=${cassa.toFixed(6)}`, { quiet: true, signal, timeoutMs: 60000 });
    const punti = (d.punti ?? []).map(p => ({ t: p.t, aegis: p.valore * pf.base, benchmark: typeof p.indice === 'number' ? p.indice * pf.base : null }));
    const last = d.punti?.length ? d.punti[d.punti.length - 1].t * 1000 : null;
    const parts = [d.aperto ? 'Mercato aperto: aggiornamento ogni minuto' : 'Mercato chiuso: ultima seduta', last ? `ultimo prezzo ${dateTime(last)}` : '',
      pf.nota ?? 'entrambe le linee partono dal valore alla chiusura precedente', d.mancanti?.length ? `senza prezzi live: ${d.mancanti.join(', ')}` : ''];
    return { punti, nota: parts.filter(Boolean).join(' · ') };
  };
}

/** Portafoglio del bot che impara (rapporto di /api/simulazione) per la sorgente LIVE. */
export function simPortfolio(rep) {
  if (!rep?.posizioni) return null;
  return { posizioni: rep.posizioni.map(p => ({ titolo: p.titolo, valore: p.valore ?? p.azioni * p.ultimo })), liquidita: rep.liquidita, base: rep.valore };
}

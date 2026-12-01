// Diario: the journal with filters, live append over SSE and CSV export.
import { get, on, downloadUrl } from '../api.js';
import { h, card, loadInto, field, select, textInput } from '../ui.js';
import { date, time, label, romeMidnightUtc, qty, DASH } from '../format.js';

export const title = 'Diario';

const PAGE = 200; const MAX = 2000;
const KINDS = ['decision', 'order', 'fill', 'halt', 'mode', 'stop', 'config', 'suggestion', 'alert', 'restart', 'manual'];

/** Filters -> request path. Days are Rome days: `from` is that day's Rome midnight, `to` the Rome midnight after the day. */
export function journalQuery({ kind, from, to, limit }) {
  const q = new URLSearchParams();
  if (from) q.set('from', romeMidnightUtc(from));
  if (to) {
    const [y, m, d] = to.split('-').map(Number);
    q.set('to', romeMidnightUtc(new Date(Date.UTC(y, m - 1, d + 1)).toISOString().slice(0, 10)));
  }
  if (kind) q.set('kind', kind);
  if (limit) q.set('limit', String(limit));
  return `/api/journal?${q}`;
}

/** U9: "Carica altri" only when the last page request came back full (live SSE rows do not count). */
export const hasMore = (lastCount, limit, max = MAX) => lastCount >= limit && limit < max;

/** U9: an entry's `data` as "chiave: valore" lines for its Dettagli box. Fix round 1 (4f): numbers in it-IT, booleans sì/no, null —; nested values stay JSON. */
const dataValue = v => (v === null || v === undefined ? DASH
  : typeof v === 'number' ? qty(v)
    : typeof v === 'boolean' ? (v ? 'sì' : 'no')
      : typeof v === 'object' ? JSON.stringify(v) : String(v));
export function dataLines(data) {
  if (data === null || data === undefined) return [];
  if (typeof data !== 'object' || Array.isArray(data)) return [dataValue(data)];
  return Object.entries(data).map(([k, v]) => `${k}: ${dataValue(v)}`);
}

export async function mount(root, { signal } = {}) {
  const filters = { kind: '', from: '', to: '' };
  let limit = PAGE;
  let entries = []; let lastCount = 0;   // lastCount: rows the server returned for the last page request
  const open = new Set();                // ids whose Dettagli are open, kept across repaints

  const kindSel = select([{ value: '', label: 'Tutti' }, ...KINDS.map(k => ({ value: k, label: label('journalKind', k) }))], '');
  const fromIn = textInput({ type: 'date' }); const toIn = textInput({ type: 'date' });
  const err = h('div', { class: 'loss' });
  const apply = h('button', { class: 'btn btn-primary', attrs: { type: 'button' }, text: 'Applica', on: { click: () => {
    if (fromIn.value && toIn.value && fromIn.value > toIn.value) { err.textContent = 'La data iniziale non può seguire quella finale.'; return; }
    err.textContent = '';
    Object.assign(filters, { kind: kindSel.value, from: fromIn.value, to: toIn.value });
    limit = PAGE; load();
  } } });
  const exportLink = h('a', { class: 'btn', attrs: { href: downloadUrl('/api/journal.csv'), download: 'diario-bot-mercati.csv' }, text: 'Esporta CSV (tutto il diario)' });
  const filterCard = card('Filtri');
  filterCard.body.append(
    h('div', { class: 'form-grid' }, field('Tipo', kindSel), field('Dal', fromIn), field('Al', toIn)),
    err,
    h('div', { class: 'form-actions' }, apply, exportLink),
    h('div', { class: 'hint', text: 'Separatore ; e codifica UTF-8: si apre direttamente in Excel.' }));
  const listCard = card('Voci');
  const listBox = h('div');
  listCard.body.append(listBox);
  root.append(filterCard.el, listCard.el);

  // U9: `data` sits under the message in a closed <details> ("Dettagli"), never as raw JSON in the row
  function rowFor(e) {
    let details = null;
    if (e.data !== null && e.data !== undefined) {
      details = h('details', { class: 'journal-details' }, h('summary', { text: 'Dettagli' }),
        h('ul', { class: 'journal-data' }, dataLines(e.data).map(t => h('li', { text: t }))));
      details.open = open.has(e.id);
      details.addEventListener('toggle', () => { if (details.open) open.add(e.id); else open.delete(e.id); });
    }
    return h('tr', null,
      h('td', { text: `${date(e.time)} ${time(e.time)}` }), h('td', { text: label('journalKind', e.kind) }),
      h('td', { text: e.market ? label('market', e.market) : '—' }), h('td', { text: e.symbol ?? '—' }),
      h('td', { class: 'journal-msg' }, h('div', { text: e.message }), details));
  }
  function paint() {
    if (!entries.length) return h('div', { class: 'empty', text: 'Nessuna voce per questi filtri.' });
    const more = hasMore(lastCount, limit)
      ? h('div', { class: 'form-actions' }, h('button', { class: 'btn', attrs: { type: 'button' }, text: 'Carica altri', on: { click: () => { limit = Math.min(MAX, limit + PAGE); load(); } } }))
      : null;
    return h('div', null,
      h('div', { class: 'table-wrap' }, h('table', { class: 'table' },
        h('thead', null, h('tr', null, ['Data', 'Tipo', 'Mercato', 'Simbolo', 'Messaggio'].map(t => h('th', { text: t })))),
        h('tbody', null, entries.map(rowFor)))),
      more);
  }
  const load = () => loadInto(listBox, () => get(journalQuery({ ...filters, limit }), { quiet: true, signal }), rows => {
    entries = rows ?? []; lastCount = entries.length;
    return paint();
  }, { signal });

  // live append: only while the range is open-ended and the kind matches
  on('journal', e => {
    if (!e || filters.to || (filters.kind && e.kind !== filters.kind) || entries.some(x => x.id === e.id)) return;
    if (filters.from && Date.parse(e.time) < Date.parse(romeMidnightUtc(filters.from))) return;
    if (!listBox.querySelector('.table')  && !listBox.querySelector('.empty')) return;   // still loading
    entries = [e, ...entries].slice(0, MAX);
    listBox.replaceChildren(paint());
  }, signal);

  await load();
}

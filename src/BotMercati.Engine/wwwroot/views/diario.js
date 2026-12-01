// Diario: the journal with filters, live append over SSE and CSV export.
import { get, on, downloadUrl } from '../api.js';
import { h, card, loadInto, field, select, textInput } from '../ui.js';
import { date, time, label, romeMidnightUtc } from '../format.js';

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

export async function mount(root, { signal } = {}) {
  const filters = { kind: '', from: '', to: '' };
  let limit = PAGE;
  let entries = [];
  const open = new Set();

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

  function rowsFor(e) {
    const hasData = e.data !== null && e.data !== undefined;
    const tr = h('tr', { class: hasData ? 'clickable' : '', attrs: hasData ? { tabindex: 0, 'aria-expanded': String(open.has(e.id)) } : {} },
      h('td', { text: `${date(e.time)} ${time(e.time)}` }), h('td', { text: label('journalKind', e.kind) }),
      h('td', { text: e.market ? label('market', e.market) : '—' }), h('td', { text: e.symbol ?? '—' }), h('td', { class: 'journal-msg', text: e.message }));
    const out = [tr];
    if (hasData) {
      const pre = h('pre', { class: 'journal-data', text: JSON.stringify(e.data, null, 2) });
      const detail = h('tr', { class: 'journal-detail' }, h('td', { attrs: { colspan: 5 } }, pre));
      detail.hidden = !open.has(e.id);
      const toggle = () => { if (open.has(e.id)) open.delete(e.id); else open.add(e.id); detail.hidden = !open.has(e.id); tr.setAttribute('aria-expanded', String(open.has(e.id))); };
      tr.addEventListener('click', toggle);
      tr.addEventListener('keydown', ev => { if (ev.key === 'Enter' || ev.key === ' ') { ev.preventDefault(); toggle(); } });
      out.push(detail);
    }
    return out;
  }
  function paint() {
    if (!entries.length) return h('div', { class: 'empty', text: 'Nessuna voce per questi filtri.' });
    const more = entries.length >= limit && limit < MAX
      ? h('div', { class: 'form-actions' }, h('button', { class: 'btn', attrs: { type: 'button' }, text: 'Carica altri', on: { click: () => { limit = Math.min(MAX, limit + PAGE); load(); } } }))
      : null;
    return h('div', null,
      h('div', { class: 'table-wrap' }, h('table', { class: 'table' },
        h('thead', null, h('tr', null, ['Data', 'Tipo', 'Mercato', 'Simbolo', 'Messaggio'].map(t => h('th', { text: t })))),
        h('tbody', null, entries.map(rowsFor)))),
      more);
  }
  const load = () => loadInto(listBox, () => get(journalQuery({ ...filters, limit }), { quiet: true, signal }), rows => { entries = rows ?? []; return paint(); }, { signal });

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

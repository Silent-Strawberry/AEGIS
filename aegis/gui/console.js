// Componenti di AEGIS: riquadro con l'output di un comando e formattazione degli importi nella valuta del mercato.
import { h, card, btn } from './ui.js';
import { startJob, watchJob, stopJob } from './api.js';
import { num } from './format.js';

const nfCache = new Map();
/** Importo nella valuta del mercato (EUR per l'Europa, USD per gli USA). */
export function money(v, cur = 'EUR', d = 2) {
  if (typeof v !== 'number' || !Number.isFinite(v)) return '—';
  const c = String(cur || 'EUR').trim().toUpperCase();
  const key = `${c}|${d}`;
  let f = nfCache.get(key);
  if (f === undefined) {
    if (/^[A-Z]{3}$/.test(c)) {
      try {
        f = new Intl.NumberFormat('it-IT', { style: 'currency', currency: c, minimumFractionDigits: d, maximumFractionDigits: d });
      } catch {
        f = null;
      }
    } else {
      f = null;
    }
    nfCache.set(key, f);
  }
  return f ? f.format(v) : `${num(v, d)} ${c}`;
}

/** Riquadro che esegue un comando di AEGIS come lavoro e ne mostra l'output man mano. */
export function jobConsole(title, { emptyText = 'Nessun comando eseguito.' } = {}) {
  const status = h('div', { class: 'job-status' });
  const pre = h('pre', { class: 'console', text: emptyText });
  let cur = null;
  const stopBtn = btn('Interrompi', () => { if (cur) stopJob(cur).catch(() => {}); }, 'btn-ghost');
  stopBtn.hidden = true;
  const c = card(title, { actions: stopBtn });
  c.body.append(status, pre);
  async function run(cmd, args = [], signal) {
    const label = `aegis ${[cmd, ...args].join(' ')}`;
    pre.textContent = '';
    const text = h('span', { text: `${label} …` });
    status.replaceChildren(h('span', { class: 'spinner' }), text);
    let id;
    try { id = await startJob(cmd, args); }
    catch (e) { status.replaceChildren(h('span', { class: 'loss', text: e.message })); return null; }
    cur = id; stopBtn.hidden = false;
    const j = await watchJob(id, s => {
      const atBottom = pre.scrollHeight - pre.scrollTop - pre.clientHeight < 24;
      pre.textContent = s.output || '…';
      if (atBottom) pre.scrollTop = pre.scrollHeight;
      if (s.inCorso) text.textContent = `${label} · ${num(s.secondi, 0)} s`;
    }, signal);
    cur = null; stopBtn.hidden = true;
    if (j) {
      const ok = j.codice === 0;
      status.replaceChildren(h('span', { class: ok ? 'gain' : 'loss', text: ok ? `Completato in ${num(j.secondi, 1)} s` : `Terminato con errori (codice ${j.codice ?? '—'})` }));
    }
    return j;
  }
  return { el: c.el, run, pre };
}

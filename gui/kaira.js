// Helper condivisi GUI per KAIRA AI Mind: progresso live con annullamento esplicito,
// render Post-Mortem (simulazioni/backtest) e modale di override manuale per VETO-AI.
import { get, post } from './api.js';
import { h, card, btn, openModal, toast } from './ui.js';
import { num } from './format.js';

export function formatTtl(sec) {
  const s = Math.max(0, Math.round(Number(sec) || 0));
  if (s < 60) return '< 1 min';
  const m = Math.floor(s / 60);
  if (m < 60) return `${m} min`;
  const hh = Math.floor(m / 60);
  const mm = m % 60;
  return mm ? `${hh}h ${mm}m` : `${hh}h`;
}

function phaseLabel(p) {
  if (!p || !p.active) return 'In attesa…';
  if (p.phase === 'cancelling') return 'Annullamento in corso…';
  if (p.phase === 'web_search') return p.current_query ? `Ricerca web: ${p.current_query}` : 'Ricerca web in corso…';
  if (p.phase === 'generating') return `Generazione risposta (${p.chars_received || 0} char)…`;
  return 'Connessione a KAIRA…';
}

export async function runKairaRequest({ url, body, mountBox, title = 'KAIRA AI Mind', signal } = {}) {
  const ac = new AbortController();
  const onParentAbort = () => ac.abort();
  signal?.addEventListener('abort', onParentAbort, { once: true });

  const statusLine = h('span', { text: 'Connessione a KAIRA…' });
  const metaLine = h('div', { class: 'hint', text: 'In attesa di risposta…' });
  let cancelling = false;
  const cancelBtn = btn('Annulla', async () => {
    if (cancelling) return;
    cancelling = true;
    cancelBtn.disabled = true;
    statusLine.textContent = 'Annullamento in corso…';
    try { await post('/api/kaira/cancel', {}); } catch { /* best-effort */ }
    ac.abort();
  }, 'btn-ghost');

  if (mountBox) {
    const c = card(title, { actions: [cancelBtn] });
    c.body.append(
      h('div', { class: 'loading' }, h('span', { class: 'spinner' }), statusLine),
      metaLine,
    );
    mountBox.replaceChildren(c.el);
  }

  const startedAt = Date.now();
  const pollTimer = setInterval(async () => {
    if (ac.signal.aborted) return;
    try {
      const p = await get('/api/kaira/progress', { quiet: true, signal: ac.signal, timeoutMs: 2500 });
      if (ac.signal.aborted || !p) return;
      const elapsed = p.active && typeof p.elapsed_s === 'number'
        ? p.elapsed_s
        : Math.round((Date.now() - startedAt) / 1000);
      statusLine.textContent = phaseLabel(p);
      const bits = [`${elapsed}s`];
      if (p.node_name) bits.push(`Nodo: ${p.node_name}${p.node_local === true ? ' (locale)' : p.node_local === false ? ' (remoto)' : ''}`);
      if (typeof p.tok_s === 'number' && p.tok_s > 0) bits.push(`${num(p.tok_s, 1)} tok/s`);
      if ((p.web_queries ?? []).length) bits.push(`${p.web_queries.length} query web`);
      metaLine.textContent = bits.join(' · ');
    } catch { /* polling non bloccante */ }
  }, 1000);

  try {
    const res = await post(url, body, { signal: ac.signal, timeoutMs: 240000 });
    return res;
  } catch (e) {
    if (cancelling) {
      return { ok: false, cancelled: true, error: 'Analisi annullata dall\'utente.' };
    }
    throw e;
  } finally {
    clearInterval(pollTimer);
    signal?.removeEventListener('abort', onParentAbort);
  }
}

export function renderPostMortem(titleText, pm) {
  const verdict = (pm?.verdict || 'DISCRETO').toUpperCase();
  const cls = verdict === 'SOLIDO' ? 'gain' : verdict === 'CRITICO' || verdict === 'FRAGILE' ? 'loss' : 'warn';
  const c = card(`${titleText} · ${verdict} (${Math.round((pm?.confidence ?? 0.5) * 100)}%)`);
  const listOrEmpty = (arr, emptyTxt, itemCls = '') => (
    Array.isArray(arr) && arr.length
      ? h('ul', { class: 'plain-list' }, arr.map(t => h('li', { class: itemCls, text: t })))
      : h('div', { class: 'hint', text: emptyTxt })
  );
  const metaBits = [
    pm?.model || 'KAIRA',
    `${num(pm?.elapsed_s ?? 0, 1)} s`,
  ];
  if (pm?.tok_s) metaBits.push(`${num(pm.tok_s, 1)} tok/s`);
  if (pm?.node_name) metaBits.push(`Nodo ${pm.node_name}`);
  c.body.append(
    h('div', { class: 'kaira-head' },
      h('span', { class: `pill ${cls}`, text: `Verdetto: ${verdict}` }),
      h('span', { class: 'hint num', text: metaBits.join(' · ') })),
    h('div', { class: 'kaira-briefing', text: pm?.executive_briefing || '' }),
    h('div', { class: 'two-col' },
      h('div', null, h('h4', { class: 'sub-title', text: 'Punti di forza' }), listOrEmpty(pm?.strengths, 'Nessun punto evidenziato.', 'gain')),
      h('div', null, h('h4', { class: 'sub-title', text: 'Punti deboli & rischi' }), listOrEmpty(pm?.weaknesses, 'Nessuna debolezza critica.', 'warn'))),
    h('div', { class: 'two-col' },
      h('div', null, h('h4', { class: 'sub-title', text: 'Osservazioni sui regimi' }), listOrEmpty(pm?.regime_observations, '—')),
      h('div', null, h('h4', { class: 'sub-title', text: 'Azioni consigliate' }), listOrEmpty(pm?.action_items, '—'))),
    (pm?.risk_warnings?.length) ? h('div', { class: 'hint warn', text: `Avvisi: ${pm.risk_warnings.join(' · ')}` }) : null,
  );
  return c.el;
}

export async function promptVetoOverride({ marketFile, symbol, thesis, onDone }) {
  const r = await openModal({
    title: `Sblocca VETO-AI su ${symbol}`,
    text: `KAIRA aveva bloccato gli acquisti su ${symbol}: "${thesis || 'rischio elevato segnalato'}".\nInserisci un motivo tracciato per sbloccare il veto su questo mercato (le vendite non sono mai bloccate).`,
    fields: [
      { name: 'motivo', label: 'Motivo override manuale (min 3 caratteri)', value: '', placeholder: 'es. Falso positivo / notizia gia rientrata' },
    ],
    validate: v => (String(v.motivo || '').trim().length < 3 ? 'Inserisci almeno 3 caratteri di motivazione.' : null),
    actions: [
      { id: 'cancel', label: 'Annulla', kind: 'ghost', cancel: true },
      { id: 'ok', label: 'Conferma Override', kind: 'danger' },
    ],
  });
  if (!r) return false;
  await post('/api/kaira/veto/override', {
    m: marketFile,
    simbolo: symbol,
    motivo: r.values.motivo.trim(),
  });
  toast(`VETO-AI sbloccato su ${symbol}.`, 'warn');
  if (typeof onDone === 'function') await onDone();
  return true;
}

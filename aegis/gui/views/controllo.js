// Controllo del bot (come la dashboard di aegis-trader): stato, avvio e pausa, kill-switch, valori live,
// curva, posizioni con prezzi in diretta e registro degli eventi. Il bot opera SOLO in simulazione.
import { get, post, withMarket, market, marketName, setMarket } from '../api.js';
import { h, card, table, btn, openModal, confirmModal, toast } from '../ui.js';
import { lineChart, autoRedraw } from '../charts.js';
import { pct, pctSigned, num, date, dateTime, tone } from '../format.js';
import { money } from '../console.js';

export const title = 'Controllo bot';

const KIND = { avvio: ['AVVIO', 'gain'], pausa: ['PAUSA', 'warn'], kill: ['KILL-SWITCH', 'loss'], ciclo: ['CICLO', 'muted'], acquisto: ['ACQUISTO', 'gain'], vendita: ['VENDITA', 'loss'], studio: ['STUDIO', 'warn'], info: ['INFO', 'muted'], errore: ['ERRORE', 'loss'] };

function kpi(label) {
  const value = h('div', { class: 'kpi-value', text: '—' });
  const sub = h('div', { class: 'kpi-sub' });
  return { value, sub, el: h('div', { class: 'kpi' }, h('div', { class: 'kpi-label', text: label }), value, sub) };
}

export async function mount(root, { signal } = {}) {
  // ---- barra di controllo ----
  const statusPill = h('span', { class: 'pill', text: 'IN PAUSA' });
  const nextPill = h('span', { class: 'pill', text: '' });
  const marketsPill = h('span', { class: 'pill', text: '' });
  const startBtn = btn('Avvia bot', onStart, 'btn-primary');
  const pauseBtn = btn('Metti in pausa', onPause, 'btn-ghost');
  const cycleBtn = btn('Aggiorna ora', onCycle, 'btn-ghost');
  const killBtn = btn('Kill-Switch', onKill, 'btn-danger');
  const control = h('section', { class: 'card control-bar' },
    h('div', { class: 'control-row' },
      h('span', { class: 'pill pill-paper', text: 'SIMULAZIONE' }), statusPill, nextPill, marketsPill, h('a', { class: 'pill', attrs: { href: '#/reale' }, text: 'Conto reale →' }),
      h('div', { class: 'control-actions' }, startBtn, pauseBtn, cycleBtn, killBtn)),
    h('div', { class: 'hint', text: "Ad ogni ciclo il bot aggiorna i dati, fa avanzare la simulazione che impara (ristudia il mercato quando un periodo finisce) e registra le operazioni qui sotto. Se hai attivato il Conto reale, prepara anche gli ordini per il conto vero: partono solo quando li approvi tu." }));

  // ---- indicatori ----
  const k = { val: kpi('Valore (prezzi live)'), tot: kpi('Guadagno totale'), today: kpi('Oggi'), cash: kpi('Liquidità'), dd: kpi('Calo massimo'), idx: kpi('Indice') };
  const kpis = h('div', { class: 'grid-kpi' }, Object.values(k).map(x => x.el));

  const chartCard = card('Curva del capitale: bot contro indice');
  const canvas = h('canvas', { class: 'chart' });
  chartCard.body.append(h('div', { class: 'chart-wrap' }, canvas), h('div', { class: 'legend' }, h('span', null, h('i', { class: 'l-aegis' }), 'Bot AEGIS (netto di costi e tasse)'), h('span', null, h('i', { class: 'l-bench' }), 'Indice compra e tieni')));
  const posCard = card('Posizioni (prezzi in diretta)');
  const logCard = card('Registro eventi');
  const logBox = h('div', { class: 'activity-log' });
  logCard.body.append(logBox);
  const empty = h('div');
  root.append(control, empty, kpis, chartCard.el, h('div', { class: 'two-col' }, posCard.el, logCard.el));

  let rep = null; let bot = null;

  function paintBot() {
    if (!bot) return;
    const running = bot.inEsecuzione;
    statusPill.textContent = bot.inCiclo ? 'CICLO IN CORSO' : running ? 'IN ESECUZIONE' : 'IN PAUSA';
    statusPill.className = `pill ${bot.inCiclo ? 'pill-paper' : running ? 'pill-run' : ''}`;
    nextPill.hidden = !running;
    if (running) nextPill.textContent = bot.prossimoCicloTraSecondi === null || bot.prossimoCicloTraSecondi === undefined ? 'prossimo ciclo: ora' : `prossimo ciclo tra ${Math.ceil(bot.prossimoCicloTraSecondi / 60)} min`;
    const managed = (bot.tuttiMercati ?? []).filter(m => m.gestito).map(m => m.nome);
    marketsPill.textContent = managed.length ? `Mercati: ${managed.join(', ')}` : 'Nessun mercato gestito';
    startBtn.hidden = running; pauseBtn.hidden = !running;
    logBox.replaceChildren(...(bot.eventi?.length ? bot.eventi.map(e => {
      const [lab, cls] = KIND[e.tipo] ?? [e.tipo.toUpperCase(), 'muted'];
      return h('div', { class: 'act-row' }, h('span', { class: 'act-time num', text: dateTime(e.t * 1000) }), h('span', { class: `act-kind ${cls}`, text: lab }),
        h('span', { class: 'act-market', text: e.mercato ? (bot.tuttiMercati.find(m => m.file === e.mercato)?.nome ?? e.mercato) : '' }), h('span', { class: 'act-msg', text: e.testo }));
    }) : [h('div', { class: 'empty', text: 'Nessun evento: avvia il bot.' })]));
  }

  async function loadBot() {
    try { bot = await get('/api/bot', { quiet: true, signal }); paintBot(); } catch { /* offline */ }
  }

  async function loadRep() {
    try { rep = await get(withMarket('/api/simulazione'), { quiet: true, signal }); } catch { rep = null; }
    const has = rep && rep.attiva !== false && rep.curva;
    empty.replaceChildren(has ? '' : h('section', { class: 'card big-empty' },
      h('h2', { text: `Il bot non ha ancora una simulazione per ${marketName()}` }),
      h('p', { text: 'Avviala nella vista Simulazione: il bot parte senza sapere niente, studia il mercato solo sul passato e impara periodo dopo periodo. Poi qui lo controlli in diretta.' }),
      h('a', { class: 'btn btn-primary', attrs: { href: '#/simulazione' }, text: 'Vai alla Simulazione' })));
    kpis.hidden = !has; chartCard.el.hidden = !has; posCard.el.hidden = !has;
    if (!has) return;
    const cur = rep.valuta;
    k.dd.value.textContent = pct(rep.maxDrawdown, 1); k.dd.value.className = 'kpi-value loss'; k.dd.sub.textContent = `peggior calo ${date(rep.peggiorCalo?.da)} → ${date(rep.peggiorCalo?.a)}`;
    k.idx.value.textContent = pctSigned(rep.indiceRendimento, 1); k.idx.value.className = `kpi-value ${tone(rep.indiceRendimento)}`; k.idx.sub.textContent = `${rep.benchmark} dal ${date(rep.inizio)}`;
    const css = n => getComputedStyle(document.documentElement).getPropertyValue(n).trim();
    autoRedraw(canvas, () => lineChart(canvas, {
      times: rep.curva.map(p => p.data),
      series: [{ label: 'Bot', values: rep.curva.map(p => p.aegis), color: css('--accent') }, { label: rep.benchmark, values: rep.curva.map(p => p.benchmark), color: css('--text-3'), dashed: true }],
      yFormat: v => money(v, cur, 0),
    }), signal);
    paintValues(null);
  }

  function paintValues(live) {
    if (!rep?.curva) return;
    const cur = rep.valuta;
    const v = live?.valoreLive ?? rep.valore;
    k.val.value.textContent = money(v, cur);
    k.val.sub.textContent = live?.prezziLive ? `prezzi live su ${live.prezziLive} titoli · chiusura ${money(live.valoreChiusura, cur)}` : `alla chiusura del ${date(rep.fine)}`;
    const tot = v - rep.capitale;
    k.tot.value.textContent = money(tot, cur); k.tot.value.className = `kpi-value ${tone(tot)}`; k.tot.sub.textContent = `${pctSigned(tot / rep.capitale, 2)} da ${money(rep.capitale, cur, 0)}`;
    const today = live?.pnlOggi;
    k.today.value.textContent = today === undefined || today === null ? '—' : money(today, cur); k.today.value.className = `kpi-value ${tone(today)}`; k.today.sub.textContent = 'variazione delle posizioni rispetto a ieri';
    k.cash.value.textContent = money(rep.liquidita, cur); k.cash.sub.textContent = `${pct(rep.liquidita / v, 1)} del capitale`;
    const rows = live?.posizioni ?? rep.posizioni.map(p => ({ ...p, chiusura: p.ultimo, live: p.ultimo, variazioneOggi: null, inDiretta: false }));
    posCard.body.replaceChildren(table([
      { label: 'Titolo', value: p => p.titolo },
      { label: 'Quantità', num: true, value: p => num(p.azioni, p.azioni < 10 ? 4 : 2) },
      { label: 'Prezzo medio', num: true, value: p => money(p.prezzoMedio, cur) },
      { label: 'Live', num: true, value: p => h('span', { class: p.inDiretta ? '' : 'muted', text: money(p.live, cur) }) },
      { label: 'Oggi', num: true, value: p => (p.variazioneOggi === null || p.variazioneOggi === undefined ? '—' : h('span', { class: tone(p.variazioneOggi), text: pctSigned(p.variazioneOggi, 2) })) },
      { label: 'Valore', num: true, value: p => money(p.valore, cur) },
      { label: 'Guadagno', num: true, value: p => h('span', { class: tone(p.pnl), text: pctSigned(p.pnl, 1) }) },
    ], rows, { emptyText: 'Nessuna posizione: il bot è tutto in liquidità.' }));
  }

  async function loadLive() {
    if (!rep?.curva || document.hidden) return;
    try { paintValues(await get(withMarket('/api/live'), { quiet: true, signal, timeoutMs: 60000 })); } catch { /* prezzi live non disponibili */ }
  }

  async function onStart() {
    const all = bot?.tuttiMercati ?? [];
    const withSim = all.filter(m => m.simulazione);
    if (!withSim.length) { toast('Avvia prima una simulazione nella vista Simulazione.', 'warn'); location.hash = '#/simulazione'; return; }
    const r = await openModal({
      title: 'Avviare il bot (in simulazione)?',
      text: `Il bot gestirà: ${withSim.map(m => m.nome).join(', ')}. Ad ogni ciclo aggiorna i dati e fa avanzare la simulazione. Nessun ordine reale.`,
      fields: [{ name: 'intervallo', label: 'Un ciclo ogni (minuti)', value: String(bot?.intervalloMinuti ?? 30) }],
      validate: v => (!(Number(v.intervallo) >= 5) ? 'Almeno 5 minuti.' : null),
      actions: [{ id: 'cancel', label: 'Annulla', kind: 'ghost', cancel: true }, { id: 'ok', label: 'Avvia', kind: 'primary' }],
    });
    if (!r) return;
    try { await post('/api/bot/avvia', { mercati: withSim.map(m => m.file), intervallo: Number(r.values.intervallo) }); toast('Bot avviato in simulazione.', 'success'); loadBot(); } catch { /* errore mostrato */ }
  }
  async function onPause() { try { await post('/api/bot/pausa'); loadBot(); } catch { /* errore mostrato */ } }
  async function onCycle() { try { await post('/api/bot/ciclo'); toast('Ciclo avviato: dati e simulazione in aggiornamento.', 'info'); loadBot(); } catch { /* errore mostrato */ } }
  async function onKill() {
    if (!(await confirmModal({ title: 'KILL-SWITCH', text: 'Ferma subito il bot e interrompe i comandi in corso. Le posizioni simulate restano come sono.', confirmLabel: 'Ferma tutto', danger: true }))) return;
    try { await post('/api/bot/kill'); toast('Bot fermato.', 'warn'); loadBot(); } catch { /* errore mostrato */ }
  }

  await Promise.all([loadBot(), loadRep()]);
  loadLive();
  let lastCycle = bot?.ultimoCiclo;
  const t1 = setInterval(async () => {
    await loadBot();
    if (bot?.ultimoCiclo !== lastCycle) { lastCycle = bot?.ultimoCiclo; await loadRep(); loadLive(); }
  }, 5000);
  const t2 = setInterval(loadLive, 60000);
  signal?.addEventListener('abort', () => { clearInterval(t1); clearInterval(t2); }, { once: true });
  void market; void setMarket;
}

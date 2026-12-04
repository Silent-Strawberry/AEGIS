// Backtest e verifiche (come le "Simulazioni" di BotMercati): modulo del backtest, risultati con grafico,
// statistiche contro l'indice, rendimenti per anno e operazioni, storico dei backtest; poi Monte Carlo,
// qualita' del modello e verifiche automatiche.
import { get, marketName, market } from '../api.js';
import { h, card, tabs, field, textInput, btn, table, loadInto, toast } from '../ui.js';
import { lineChart, autoRedraw } from '../charts.js';
import { jobConsole, money } from '../console.js';
import { num, pct, pctSigned, date, dateTime, tone } from '../format.js';
import { desc, kpi, css, downloadCsv } from '../widgets.js';

export const title = 'Backtest e verifiche';

const TRADES_SHOWN = 200;

export async function mount(root, { signal } = {}) {
  root.append(desc(`Backtest e verifiche · ${marketName()}`, [
    'Il backtest rigioca il bot sul passato, giorno per giorno, come se fosse stato acceso dalla data che scegli: compra e vende all\'apertura successiva al segnale, paga commissioni, slippage e le tasse italiane (con lo zainetto delle minusvalenze), e confronta il risultato con il semplice "compra e tieni" dell\'indice.',
    'Attenzione: i parametri del bot sono stati calibrati anche su una parte di questi anni, quindi il backtest sul periodo intero è ottimistico. La stima onesta è quella fuori campione della calibrazione walk-forward e della simulazione che impara.',
  ], [
    'Backtest: scegli date e capitale e premi Avvia. Vedrai rendimento annuo (CAGR), calo massimo (drawdown), Sharpe, operazioni vincenti, la curva contro l\'indice, i rendimenti anno per anno e tutte le operazioni, esportabili in CSV.',
    'Storico: ogni backtest viene salvato (ultimi 30); clicca una riga per riaprirne i risultati.',
    'Monte Carlo: rimescola a blocchi i rendimenti fuori campione per stimare scenario cattivo, mediano e buono e la probabilità di perdere o di grossi cali.',
    'Modello: misura quanto il modello probabilistico distingue i titoli che salgono da quelli che scendono (AUC, Brier, information coefficient, calibrazione).',
    'Verifiche: test automatici su mercati sintetici che controllano che il bot non sbirci il futuro, che le protezioni funzionino nei crolli e che i conti tornino.',
  ]));
  const body = h('div');
  let active = 'backtest';
  try { active = sessionStorage.getItem('aegis.sim') ?? 'backtest'; } catch { /* storage non disponibile */ }
  const show = id => {
    active = id;
    try { sessionStorage.setItem('aegis.sim', id); } catch { /* storage non disponibile */ }
    body.replaceChildren(...PANES[id]());
  };

  const PANES = {
    backtest() {
      const da = textInput({ type: 'date', value: '' });
      const a = textInput({ type: 'date', value: '' });
      const cap = textInput({ placeholder: 'quello della configurazione', inputmode: 'decimal' });
      const err = h('div', { class: 'loss' });
      const runner = jobConsole('Output del comando', { emptyText: 'Premi "Avvia backtest".' });
      const out = h('details', { class: 'journal-details' }, h('summary', { text: 'Output completo del comando (peggiori cali, contributi per titolo)' }), runner.el);
      const resultCard = card('Risultati');
      const resultBody = h('div', null, h('div', { class: 'empty', text: 'Lancia un backtest o aprine uno dallo Storico.' }));
      resultCard.body.append(resultBody);
      const historyCard = card('Storico');
      const historyBody = h('div');
      historyCard.body.append(historyBody);
      let gen = 0;
      let chartAbort = null;

      function showResult(r) {
        chartAbort?.abort();
        chartAbort = new AbortController();
        const sig = AbortSignal.any([signal, chartAbort.signal].filter(Boolean));
        const cur = r.valuta ?? 'EUR';
        const s = r.aegis ?? {}; const b = r.indice ?? {};
        const canvas = h('canvas', { class: 'chart', attrs: { role: 'img', 'aria-label': 'Curva del capitale: AEGIS e indice' } });
        const rows = [
          ['Rendimento annuo (CAGR)', x => pctSigned(x.cagr, 1)], ['Rendimento totale', x => pctSigned(x.rendimento, 1)], ['Massimo drawdown', x => pct(x.maxDrawdown, 1)],
          ['Sharpe', x => num(x.sharpe, 2)], ['Sortino', x => num(x.sortino, 2)], ['Volatilità annua', x => pct(x.volatilita, 1)],
          ['Operazioni vincenti', x => (x.operazioni ? pct(x.vincenti, 0) : '—')], ['Numero di operazioni', x => (x.operazioni ? num(x.operazioni, 0) : '—')],
          ['Esposizione media', x => (x.esposizione ? pct(x.esposizione, 0) : '—')], ['Capitale finale', x => money(x.finale, cur)],
        ];
        const trades = r.operazioni ?? [];
        let all = false;
        const tradesBox = h('div');
        const paintTrades = () => {
          const shown = all ? trades : trades.slice(0, TRADES_SHOWN);
          tradesBox.replaceChildren(table([
            { label: 'Data', value: t => date(t.data) }, { label: 'Titolo', value: t => t.titolo },
            { label: 'Lato', value: t => h('span', { class: t.lato === 'ACQUISTO' ? 'gain' : 'loss', text: t.lato }) },
            { label: 'Quantità', num: true, value: t => num(t.quantita, t.quantita < 10 ? 4 : 2) }, { label: 'Prezzo', num: true, value: t => money(t.prezzo, cur, t.prezzo < 10 ? 4 : 2) },
            { label: 'Commissione', num: true, value: t => money(t.commissione, cur) }, { label: 'Tasse', num: true, value: t => (t.tasse ? money(t.tasse, cur) : '—') },
            { label: 'Risultato', num: true, value: t => (t.pnl === null || t.pnl === undefined ? '—' : h('span', { class: tone(t.pnl), text: money(t.pnl, cur) })) },
            { label: 'Motivo', value: t => t.motivo },
          ], shown, { emptyText: 'Nessuna operazione.' }));
          const actions = h('div', { class: 'form-actions' },
            !all && trades.length > TRADES_SHOWN ? btn(`Mostra tutte (${num(trades.length, 0)})`, () => { all = true; paintTrades(); }) : null,
            trades.length ? btn('Esporta CSV', () => downloadCsv(`backtest-${r.id}.csv`, ['Data', 'Titolo', 'Lato', 'Quantita', 'Prezzo', 'Commissione', 'Tasse', 'Risultato', 'Motivo'],
              trades.map(t => [t.data, t.titolo, t.lato, num(t.quantita, 4), num(t.prezzo, 4), num(t.commissione, 2), num(t.tasse ?? 0, 2), t.pnl === null || t.pnl === undefined ? '' : num(t.pnl, 2), t.motivo])), 'btn-ghost') : null);
          tradesBox.append(actions);
        };
        paintTrades();
        resultBody.replaceChildren(
          h('div', { class: 'hint', text: `${r.mercato} · dal ${date(r.da)} al ${date(r.a)} · capitale ${money(r.capitale, cur, 0)} · eseguito il ${dateTime(r.creato * 1000)}` }),
          h('div', { class: 'grid-kpi' }, kpi('Rendimento annuo (CAGR)', pctSigned(s.cagr, 1), `indice ${pctSigned(b.cagr, 1)} lordo, ${pctSigned(r.indiceNettoCagr, 1)} netto`, tone(s.cagr - (r.indiceNettoCagr ?? b.cagr))),
            kpi('Massimo drawdown', pct(s.maxDrawdown, 1), `indice ${pct(b.maxDrawdown, 1)}`, 'loss'), kpi('Sharpe', num(s.sharpe, 2), `indice ${num(b.sharpe, 2)}`),
            kpi('Operazioni vincenti', pct(s.vincenti, 0), `${num(s.operazioni, 0)} operazioni chiuse`), kpi('Capitale finale', money(s.finale, cur, 0), `indice ${money(b.finale, cur, 0)}`)),
          h('div', { class: 'chart-wrap' }, canvas),
          h('div', { class: 'legend' }, h('span', null, h('i', { class: 'l-aegis' }), 'AEGIS (netto di costi e tasse)'), h('span', null, h('i', { class: 'l-bench' }), `${r.benchmark} compra e tieni (lordo)`)),
          table([{ label: '', value: x => x[0] }, { label: 'AEGIS', num: true, value: x => x[1](s) }, { label: `Indice ${r.benchmark}`, num: true, value: x => x[1](b) }], rows),
          h('p', null, `Commissioni ${money(r.commissioni, cur)} · tasse pagate ${money(r.tasse, cur)} · ribilanciamenti ${num(r.ribilanciamenti, 0)}`, h('span', { class: 'hint', text: ' Stima, da verificare con un commercialista.' })),
          h('h4', { class: 'sub-title', text: 'Rendimenti per anno' }),
          table([{ label: 'Anno', value: y => String(y.anno) }, { label: 'AEGIS', num: true, value: y => h('span', { class: tone(y.aegis), text: pctSigned(y.aegis, 1) }) },
            { label: 'Indice', num: true, value: y => (typeof y.indice === 'number' ? h('span', { class: tone(y.indice), text: pctSigned(y.indice, 1) }) : '—') },
            { label: 'Differenza', num: true, value: y => (typeof y.indice === 'number' ? h('span', { class: tone(y.aegis - y.indice), text: pctSigned(y.aegis - y.indice, 1) }) : '—') }], [...(r.annuali ?? [])].reverse()),
          h('h4', { class: 'sub-title', text: `Operazioni (${num(trades.length, 0)}, dalle più recenti)` }), tradesBox);
        const pts = r.curva ?? [];
        autoRedraw(canvas, () => lineChart(canvas, {
          times: pts.map(p => p.data),
          series: [{ label: 'AEGIS', values: pts.map(p => p.aegis), color: css('--accent') }, { label: 'Indice', values: pts.map(p => p.benchmark), color: css('--text-3'), dashed: true }],
          yFormat: v => money(v, cur, 0),
        }), sig);
      }

      const loadHistory = () => loadInto(historyBody, () => get('/api/backtest/storico', { quiet: true, signal }), d => {
        const rows = d.storico ?? [];
        const t = table([
          { label: 'Eseguito', value: r => dateTime(r.creato * 1000) }, { label: 'Mercato', value: r => r.mercato },
          { label: 'Periodo', value: r => `${date(r.da)} → ${date(r.a)}` }, { label: 'Capitale', num: true, value: r => money(r.capitale, r.valuta, 0) },
          { label: 'CAGR', num: true, value: r => h('span', { class: tone(r.aegis?.cagr), text: pctSigned(r.aegis?.cagr, 1) }) },
          { label: 'Indice', num: true, value: r => pctSigned(r.indice?.cagr, 1) }, { label: 'Max DD', num: true, value: r => pct(r.aegis?.maxDrawdown, 1) },
        ], rows, { emptyText: 'Nessun backtest ancora: lanciane uno qui sopra.' });
        t.querySelectorAll?.('tbody tr').forEach((tr, i) => {
          tr.classList.add('clickable'); tr.tabIndex = 0;
          const open = async () => {
            const mine = ++gen;
            try { const r = await get(`/api/backtest/apri?id=${encodeURIComponent(rows[i].id)}`, { quiet: true, signal }); if (mine === gen) { showResult(r); resultCard.el.scrollIntoView?.({ block: 'nearest' }); } }
            catch (e) { if (e.code !== 'aborted') toast(e.message, 'error'); }
          };
          tr.addEventListener('click', open);
          tr.addEventListener('keydown', ev => { if (ev.key === 'Enter') { ev.preventDefault(); open(); } });
        });
        return t;
      }, { signal });

      const go = async () => {
        err.textContent = '';
        if (da.value && a.value && da.value >= a.value) { err.textContent = 'La data iniziale deve precedere quella finale.'; return; }
        const c = cap.value.trim().replace(/\s/g, '');
        if (c && !/^[\d.,]+$/.test(c)) { err.textContent = 'Capitale non valido.'; return; }
        const args = [];
        if (da.value) args.push('--da', da.value);
        if (a.value) args.push('--a', a.value);
        if (c) args.push('--capitale', c);
        runBtn.disabled = true; runBtn.replaceChildren(h('span', { class: 'spinner' }), ' Calcolo in corso…');
        const mine = ++gen;
        try {
          const j = await runner.run('backtest', args, signal);
          if (j?.codice !== 0) { out.open = true; return; }
          const r = await get('/api/backtest', { signal, quiet: true }).catch(() => null);
          if (r?.aegis && mine === gen) { showResult(r); resultCard.el.scrollIntoView?.({ block: 'nearest' }); }
          loadHistory();
        } finally { runBtn.disabled = false; runBtn.textContent = 'Avvia backtest'; }
      };
      const runBtn = btn('Avvia backtest', go, 'btn-primary');
      const form = card(`Backtest · ${marketName()}`);
      form.body.append(
        h('div', { class: 'form-grid' }, field('Dal', da, 'Vuoto = inizio della configurazione.'), field('Al', a, 'Vuoto = fino all\'ultimo dato.'), field('Capitale iniziale', cap, `Valuta del mercato ${market()}.`)),
        err, h('div', { class: 'form-actions' }, runBtn),
        h('div', { class: 'hint', text: 'Universo, costi e tasse sono quelli del mercato scelto in alto (modificabili in Impostazioni). Usa sempre i parametri calibrati e l\'ensemble.' }));
      get('/api/backtest', { quiet: true, signal }).then(r => { if (r?.aegis) showResult(r); }).catch(() => {});
      loadHistory();
      return [form.el, resultCard.el, historyCard.el, out];
    },
    montecarlo() {
      const anni = textInput({ value: '1', inputmode: 'numeric' });
      const percorsi = textInput({ value: '5000', inputmode: 'numeric' });
      const runner = jobConsole('Distribuzione dei risultati futuri', { emptyText: "Monte Carlo a blocchi sui rendimenti FUORI CAMPIONE dell'ultima calibrazione:\nscenario cattivo (P5), mediano e buono (P95), probabilità di perdita e di cali oltre il 20% e il 35%." });
      const go = () => runner.run('montecarlo', ['--anni', anni.value.trim() || '1', '--percorsi', percorsi.value.trim() || '5000'], signal);
      return [h('div', { class: 'inline-form' }, field('Anni', anni), field('Percorsi', percorsi), btn('Simula', go, 'btn-primary')), runner.el];
    },
    modello() {
      const runner = jobConsole('Qualità del modello probabilistico', { emptyText: "Misura fuori campione del modello: AUC, Brier, information coefficient, calibrazione per decile\ne rendimento del quintile migliore contro il peggiore." });
      return [h('div', { class: 'inline-form' }, btn('Misura il modello', () => runner.run('modello', [], signal), 'btn-primary')), runner.el];
    },
    verifica() {
      const runner = jobConsole('Verifiche automatiche', { emptyText: "Test su mercati sintetici: nessun look-ahead, protezioni nei crolli, nessun vantaggio fittizio sul rumore,\ninvarianti contabili e capacità di sfruttare un momentum reale." });
      return [h('div', { class: 'inline-form' }, btn('Esegui le verifiche', () => runner.run('verifica', [], signal), 'btn-primary')), runner.el];
    },
  };
  root.append(tabs([
    { id: 'backtest', label: 'Backtest' }, { id: 'montecarlo', label: 'Monte Carlo' }, { id: 'modello', label: 'Modello' }, { id: 'verifica', label: 'Verifiche' },
  ], PANES[active] ? active : 'backtest', show), body);
  show(PANES[active] ? active : 'backtest');
}

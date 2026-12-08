// Backtest e verifiche (come le "Simulazioni" di BotMercati): modulo del backtest, risultati con grafico,
// statistiche contro l'indice, rendimenti per anno e operazioni, storico dei backtest; poi Monte Carlo,
// qualita' del modello e verifiche automatiche.
import { get, marketName, market } from '../api.js';
import { h, card, tabs, field, textInput, btn, table, loadInto, toast, checkbox } from '../ui.js';
import { jobConsole, money } from '../console.js';
import { num, pct, pctSigned, date, dateTime, tone, parseNumber } from '../format.js';
import { desc, kpi, downloadCsv, periodChart, portfolioLive } from '../widgets.js';
import { runKairaRequest, renderPostMortem } from '../kaira.js';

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
  let paneAbort = null;
  signal?.addEventListener('abort', () => paneAbort?.abort(), { once: true });
  const show = id => {
    paneAbort?.abort();
    paneAbort = new AbortController();
    const paneSig = AbortSignal.any([signal, paneAbort.signal].filter(Boolean));
    active = id;
    try { sessionStorage.setItem('aegis.sim', id); } catch { /* storage non disponibile */ }
    body.replaceChildren(...PANES[id](paneSig));
  };

  const PANES = {
    backtest(paneSig) {
      const signal = paneSig;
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
      const compareBox = h('div');
      historyCard.body.append(compareBox, historyBody);
      let gen = 0;
      let chartAbort = null;
      let currentResult = null;

      function showCompare(a, b) {
        if (!a || !b) { compareBox.replaceChildren(); return; }
        const sa = a.aegis ?? {}; const sb = b.aegis ?? {};
        const curA = a.valuta ?? 'EUR';
        const diffCell = (va, vb, fmt, higherBetter = true) => {
          if (typeof va !== 'number' || typeof vb !== 'number') return '—';
          const d = va - vb;
          const cls = Math.abs(d) < 1e-9 ? '' : ((higherBetter ? d > 0 : d < 0) ? 'gain' : 'loss');
          return h('span', { class: cls, text: `${d >= 0 ? '+' : ''}${fmt(d)}` });
        };
        const cmpRows = [
          ['Rendimento annuo (CAGR)', pctSigned(sa.cagr, 1), pctSigned(sb.cagr, 1), diffCell(sa.cagr, sb.cagr, x => `${(x * 100).toFixed(1)}%`, true)],
          ['Massimo drawdown', pct(sa.maxDrawdown, 1), pct(sb.maxDrawdown, 1), diffCell(sa.maxDrawdown, sb.maxDrawdown, x => `${(x * 100).toFixed(1)}%`, true)],
          ['Sharpe Ratio', num(sa.sharpe, 2), num(sb.sharpe, 2), diffCell(sa.sharpe, sb.sharpe, x => x.toFixed(2), true)],
          ['Probabilistic Sharpe (PSR)', typeof sa.psr === 'number' ? pct(sa.psr, 1) : '—', typeof sb.psr === 'number' ? pct(sb.psr, 1) : '—', diffCell(sa.psr, sb.psr, x => `${(x * 100).toFixed(1)}%`, true)],
          ['Calmar Ratio', typeof sa.calmar === 'number' ? num(sa.calmar, 2) : '—', typeof sb.calmar === 'number' ? num(sb.calmar, 2) : '—', diffCell(sa.calmar, sb.calmar, x => x.toFixed(2), true)],
          ['Volatilità annua', pct(sa.volatilita, 1), pct(sb.volatilita, 1), diffCell(sa.volatilita, sb.volatilita, x => `${(x * 100).toFixed(1)}%`, false)],
          ['Tasse pagate', money(a.tasse, curA, 0), money(b.tasse, b.valuta ?? curA, 0), diffCell(a.tasse, b.tasse, x => x.toFixed(0), false)],
          ['Operazioni chiuse', num(sa.operazioni, 0), num(sb.operazioni, 0), diffCell(sa.operazioni, sb.operazioni, x => x.toFixed(0), false)],
        ];
        compareBox.replaceChildren(
          h('div', { class: 'banner' },
            h('div', null,
              h('strong', { text: `Confronto A vs B` }),
              h('div', { class: 'hint', text: `A (aperto): ${a.mercato} ${date(a.da)}→${date(a.a)} (${changesText(a)})` }),
              h('div', { class: 'hint', text: `B (storico): ${b.mercato} ${date(b.da)}→${date(b.a)} (${changesText(b)})` })),
            btn('Chiudi confronto', () => compareBox.replaceChildren(), 'btn-ghost')),
          table([
            { label: 'Metrica', value: x => x[0] },
            { label: 'A (aperto)', num: true, value: x => x[1] },
            { label: 'B (confronto)', num: true, value: x => x[2] },
            { label: 'Delta (A − B)', num: true, value: x => x[3] },
          ], cmpRows));
      }

      function showResult(r) {
        currentResult = r;
        compareBox.replaceChildren();
        chartAbort?.abort();
        chartAbort = new AbortController();
        const sig = AbortSignal.any([signal, chartAbort.signal].filter(Boolean));
        const cur = r.valuta ?? 'EUR';
        const s = r.aegis ?? {}; const b = r.indice ?? {};
        const pc = periodChart({ id: 'backtest', points: r.curva ?? [], cur, botLabel: 'AEGIS', benchLabel: r.benchmark, signal: sig, ariaLabel: 'Curva del capitale: AEGIS e indice',
          live: portfolioLive(r.mercato, async ls => {
            // LIVE: il portafoglio che il modello tiene oggi, scalato al capitale finale del test
            const g = await get(`/api/segnali?m=${encodeURIComponent(r.mercato)}`, { quiet: true, signal: ls, timeoutMs: 120000 });
            const base = s.finale;
            return { posizioni: (g.posizioni ?? []).map(p => ({ titolo: p.titolo, valore: p.peso * base })), liquidita: (g.liquidita ?? 0) * base, base,
              nota: 'portafoglio attuale del modello scalato al capitale finale del test' };
          }) });
        const rows = [
          ['Rendimento annuo (CAGR)', x => pctSigned(x.cagr, 1)], ['Rendimento totale', x => pctSigned(x.rendimento, 1)], ['Massimo drawdown', x => pct(x.maxDrawdown, 1)],
          ['Sharpe', x => num(x.sharpe, 2)], ['Probabilistic Sharpe (PSR > 0)', x => (typeof x.psr === 'number' ? `${pct(x.psr, 1)}${x.minTrackAnni > 0 ? ` (MinTRL ${num(x.minTrackAnni, 1)}a)` : ''}` : '—')], ['Sortino', x => num(x.sortino, 2)], ['Calmar', x => (typeof x.calmar === 'number' ? num(x.calmar, 2) : '—')],
          ['Volatilità annua', x => pct(x.volatilita, 1)],
          ['Ulcer Index (dolore drawdown)', x => (typeof x.ulcerIndex === 'number' ? pct(x.ulcerIndex, 2) : '—')],
          ['Drawdown medio / Tempo underwater', x => (typeof x.drawdownMedio === 'number' ? `${pct(x.drawdownMedio, 1)} / ${pct(x.tempoUnderwater, 0)}` : '—')],
          ['Martin Ratio (CAGR / Ulcer)', x => (typeof x.martinRatio === 'number' ? num(x.martinRatio, 2) : '—')],
          ['Omega Ratio (soglia 0%)', x => (x.omega === '∞' ? '∞' : typeof x.omega === 'number' ? num(x.omega, 2) : '—')],
          ['Tail Ratio (P95 / |P05|)', x => (typeof x.tailRatio === 'number' ? num(x.tailRatio, 2) : '—')],
          ['VaR / CVaR 95% (giornaliero)', x => (typeof x.var95 === 'number' ? `${pct(x.var95, 2)} / ${pct(x.cvar95, 2)}` : '—')],
          ['Recovery Factor', x => (typeof x.recoveryFactor === 'number' ? num(x.recoveryFactor, 2) : '—')],
          ['Operazioni vincenti', x => (x.operazioni ? pct(x.vincenti, 0) : '—')], ['Numero di operazioni', x => (x.operazioni ? num(x.operazioni, 0) : '—')],
          ['Profit Factor / Payoff Ratio', x => (x.operazioni && (x.profitFactor === '∞' || typeof x.profitFactor === 'number') ? `${x.profitFactor === '∞' ? '∞' : num(x.profitFactor, 2)} / ${typeof x.payoffRatio === 'number' ? num(x.payoffRatio, 2) : '—'}` : '—')],
          ['Expectancy media per trade', x => (x.operazioni && typeof x.expectancy === 'number' ? pctSigned(x.expectancy, 2) : '—')],
          ['Serie max vincenti / perdenti', x => (x.operazioni && typeof x.maxConsecWins === 'number' ? `${x.maxConsecWins} / ${x.maxConsecLosses}` : '—')],
          ['Mesi positivi (miglior / peggior)', x => (typeof x.mesiPositivi === 'number' ? `${pct(x.mesiPositivi, 0)} (${pctSigned(x.migliorMese, 1)} / ${pctSigned(x.peggiorMese, 1)})` : '—')],
          ['Esposizione media', x => (x.esposizione ? pct(x.esposizione, 0) : '—')], ['Capitale finale', x => money(x.finale, cur)],
        ];
        const vs = r.vsIndice;
        const vsBox = vs && typeof vs.beta === 'number'
          ? [
            h('h4', { class: 'sub-title', text: `Confronto relativo all'indice (${r.benchmark})` }),
            h('div', { class: 'grid-kpi' },
              kpi('Alpha annuo (Jensen)', pctSigned(vs.alpha, 1), 'rendimento extra oltre il beta', tone(vs.alpha)),
              kpi('Beta / Correlazione', `${num(vs.beta, 2)} / ${num(vs.correlazione, 2)}`, 'sensibilità al mercato'),
              kpi('Information Ratio', num(vs.informationRatio, 2), `tracking error ${pct(vs.trackingError, 1)}`),
              kpi('Up / Down Capture', `${pct(vs.upCapture, 0)} / ${pct(vs.downCapture, 0)}`, 'Down < 100% = difensivo', vs.downCapture < 1 ? 'gain' : 'warn')),
          ]
          : [];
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
        const monthlyBox = (() => {
          const list = r.mensili ?? [];
          if (!list.length) return [];
          const months = ['Gen', 'Feb', 'Mar', 'Apr', 'Mag', 'Giu', 'Lug', 'Ago', 'Set', 'Ott', 'Nov', 'Dic'];
          const byYear = new Map();
          for (const it of list) {
            if (!byYear.has(it.anno)) byYear.set(it.anno, new Array(12).fill(null));
            if (it.mese >= 1 && it.mese <= 12) byYear.get(it.anno)[it.mese - 1] = it.aegis;
          }
          const annMap = new Map((r.annuali ?? []).map(x => [x.anno, x.aegis]));
          const years = [...byYear.keys()].sort((a, b) => b - a);
          const cellStyle = v => {
            if (typeof v !== 'number') return '';
            const a = Math.min(0.42, Math.abs(v) * 2.8 + 0.06);
            return `background:${v >= 0 ? `rgba(46,204,113,${a.toFixed(2)})` : `rgba(231,76,60,${a.toFixed(2)})`};border-radius:4px;padding:2px 5px;display:inline-block;min-width:44px;text-align:right;`;
          };
          const cols = [
            { label: 'Anno', value: y => String(y) },
            ...months.map((lab, idx) => ({
              label: lab,
              num: true,
              value: y => {
                const v = byYear.get(y)[idx];
                return typeof v === 'number'
                  ? h('span', { attrs: { style: cellStyle(v) }, text: pctSigned(v, 1) })
                  : h('span', { class: 'muted', text: '—' });
              },
            })),
            {
              label: 'Totale',
              num: true,
              value: y => {
                const v = annMap.get(y);
                return typeof v === 'number' ? h('strong', { class: tone(v), text: pctSigned(v, 1) }) : '—';
              },
            },
          ];
          return [h('h4', { class: 'sub-title', text: 'Heatmap mensile dei rendimenti (AEGIS)' }), table(cols, years)];
        })();
        const exportTearsheet = () => {
          const lines = [
            `# Tearsheet Backtest AEGIS — ${r.mercato}`,
            `- Periodo: ${r.da} -> ${r.a} | Capitale: ${money(r.capitale, cur, 0)} | Benchmark: ${r.benchmark}`,
            `- ${changesText(r)}`,
            '',
            '| Metrica | AEGIS | Indice |',
            '|---|---:|---:|',
            ...rows.map(x => `| ${x[0]} | ${x[1](s)} | ${x[1](b)} |`),
          ];
          if (vs && typeof vs.beta === 'number') {
            lines.push('', '## Confronto relativo all\'indice',
              `- Alpha annuo: ${pctSigned(vs.alpha, 1)} | Beta: ${num(vs.beta, 2)} | Correlazione: ${num(vs.correlazione, 2)}`,
              `- Information Ratio: ${num(vs.informationRatio, 2)} | Up Capture: ${pct(vs.upCapture, 0)} | Down Capture: ${pct(vs.downCapture, 0)}`);
          }
          if (r.rolling12m && r.rolling12m.finestre > 0) {
            const rl = r.rolling12m;
            lines.push('', '## Consistenza Rolling 12 mesi (252 sedute)',
              `- Finestre positive (Sharpe > 0): ${pct(rl.pctPositivi, 0)} | Sharpe > 1: ${pct(rl.pctSopra1, 0)}`,
              `- Sharpe mediano 12m: ${num(rl.sharpeMediano, 2)} (range ${num(rl.sharpeMin, 2)} .. ${num(rl.sharpeMax, 2)}) | Volatilità media 12m: ${pct(rl.volMedia, 1)}`);
          }
          lines.push('', `Commissioni: ${money(r.commissioni, cur)} | Tasse: ${money(r.tasse, cur)} | Ribilanciamenti: ${num(r.ribilanciamenti, 0)}`);
          const blob = new Blob([lines.join('\n')], { type: 'text/markdown;charset=utf-8' });
          const a = document.createElement('a');
          a.href = URL.createObjectURL(blob);
          a.download = `tearsheet-${r.id ?? 'aegis'}.md`;
          a.click();
          setTimeout(() => URL.revokeObjectURL(a.href), 1500);
        };
        const rl = r.rolling12m;
        const rollBox = rl && rl.finestre > 0
          ? [
            h('h4', { class: 'sub-title', text: `Consistenza Rolling 12 mesi (${num(rl.finestre, 0)} finestre mobili)` }),
            h('div', { class: 'grid-kpi' },
              kpi('Finestre con Sharpe > 0', pct(rl.pctPositivi, 0), 'stabilità temporale', rl.pctPositivi >= 0.7 ? 'gain' : ''),
              kpi('Finestre con Sharpe > 1', pct(rl.pctSopra1, 0), 'fasi ad alta efficienza', rl.pctSopra1 >= 0.4 ? 'gain' : ''),
              kpi('Sharpe mediano 12m', num(rl.sharpeMediano, 2), `min ${num(rl.sharpeMin, 2)} · max ${num(rl.sharpeMax, 2)}`),
              kpi('Volatilità media 12m', pct(rl.volMedia, 1), 'media rolling annualizzata')),
          ]
          : [];
        const attr = r.attribuzione;
        const attrBox = attr && ((attr.migliori?.length ?? 0) > 0 || (attr.peggiori?.length ?? 0) > 0)
          ? [
            h('h4', { class: 'sub-title', text: 'Attribuzione P&L per titolo (Top 5 contributori vs detrattori)' }),
            h('div', { class: 'two-col' },
              table([
                { label: 'Migliori titoli', value: x => x.titolo },
                { label: 'P&L netto', num: true, value: x => h('span', { class: 'gain', text: money(x.pnl, cur, 0) }) },
                { label: 'Trade', num: true, value: x => String(x.operazioni) },
                { label: 'Win %', num: true, value: x => pct(x.vincenti, 0) },
              ], attr.migliori ?? [], { emptyText: 'Nessun contributore positivo.' }),
              table([
                { label: 'Peggiori titoli', value: x => x.titolo },
                { label: 'P&L netto', num: true, value: x => h('span', { class: 'loss', text: money(x.pnl, cur, 0) }) },
                { label: 'Trade', num: true, value: x => String(x.operazioni) },
                { label: 'Win %', num: true, value: x => pct(x.vincenti, 0) },
              ], attr.peggiori ?? [], { emptyText: 'Nessun detrattore negativo.' })),
          ]
          : [];
        const pmBox = h('div');
        const askPostMortem = async () => {
          try {
            const res = await runKairaRequest({
              url: '/api/kaira/postmortem',
              body: { tipo: 'backtest', m: r.mercato, id: r.id || '' },
              mountBox: pmBox,
              title: `Diagnosi Post-Mortem Backtest · ${r.mercato}`,
              signal: sig,
            });
            if (sig?.aborted) return;
            if (!res?.ok) {
              pmBox.replaceChildren(h('div', { class: res?.cancelled ? 'banner banner-info' : 'error-box', text: res?.error || 'KAIRA non disponibile.' }));
              return;
            }
            pmBox.replaceChildren(renderPostMortem(`Post-Mortem Backtest · ${r.mercato}`, res.postmortem));
          } catch (e) {
            if (e?.code !== 'aborted') pmBox.replaceChildren(h('div', { class: 'error-box', text: e.message || 'Errore KAIRA.' }));
          }
        };
        resultBody.replaceChildren(
          h('div', { class: 'hint', text: `${r.mercato} · dal ${date(r.da)} al ${date(r.a)} · capitale ${money(r.capitale, cur, 0)} · eseguito il ${dateTime(r.creato * 1000)}` }),
          h('div', { class: 'hint', text: changesText(r) }),
          h('div', { class: 'form-actions' },
            btn('Esporta Tearsheet (.md)', exportTearsheet, 'btn-ghost'),
            btn('Chiedi a KAIRA (Post-Mortem)', askPostMortem, 'btn-ghost')),
          pmBox,
          h('div', { class: 'grid-kpi' }, kpi('Rendimento annuo (CAGR)', pctSigned(s.cagr, 1), `indice ${pctSigned(b.cagr, 1)} lordo, ${pctSigned(r.indiceNettoCagr, 1)} netto`, tone(s.cagr - (r.indiceNettoCagr ?? b.cagr))),
            kpi('Massimo drawdown', pct(s.maxDrawdown, 1), `indice ${pct(b.maxDrawdown, 1)}`, 'loss'), kpi('Sharpe', num(s.sharpe, 2), `indice ${num(b.sharpe, 2)}`),
            kpi('Operazioni vincenti', pct(s.vincenti, 0), `${num(s.operazioni, 0)} operazioni chiuse`), kpi('Capitale finale', money(s.finale, cur, 0), `indice ${money(b.finale, cur, 0)}`)),
          pc.el,
          h('div', { class: 'legend' }, h('span', null, h('i', { class: 'l-aegis' }), 'AEGIS (netto di costi e tasse)'), h('span', null, h('i', { class: 'l-bench' }), `${r.benchmark} compra e tieni (lordo)`)),
          table([{ label: '', value: x => x[0] }, { label: 'AEGIS', num: true, value: x => x[1](s) }, { label: `Indice ${r.benchmark}`, num: true, value: x => x[1](b) }], rows),
          ...vsBox,
          ...rollBox,
          h('p', null, `Commissioni ${money(r.commissioni, cur)} · tasse pagate ${money(r.tasse, cur)} · ribilanciamenti ${num(r.ribilanciamenti, 0)}${typeof r.turnoverAnnuo === 'number' ? ` · turnover ${num(r.turnoverAnnuo, 1)}×/anno · attrito costi+tasse ${pct(r.attritoAnnuo, 1)}/anno` : ''}`, h('span', { class: 'hint', text: ' Stima, da verificare con un commercialista.' })),
          ...monthlyBox,
          ...attrBox,
          h('h4', { class: 'sub-title', text: 'Rendimenti per anno' }),
          table([{ label: 'Anno', value: y => String(y.anno) }, { label: 'AEGIS', num: true, value: y => h('span', { class: tone(y.aegis), text: pctSigned(y.aegis, 1) }) },
            { label: 'Indice', num: true, value: y => (typeof y.indice === 'number' ? h('span', { class: tone(y.indice), text: pctSigned(y.indice, 1) }) : '—') },
            { label: 'Differenza', num: true, value: y => (typeof y.indice === 'number' ? h('span', { class: tone(y.aegis - y.indice), text: pctSigned(y.aegis - y.indice, 1) }) : '—') }], [...(r.annuali ?? [])].reverse()),
          h('h4', { class: 'sub-title', text: `Operazioni (${num(trades.length, 0)}, dalle più recenti)` }), tradesBox);
      }

      const loadHistory = () => loadInto(historyBody, () => get('/api/backtest/storico', { quiet: true, signal }), d => {
        const rows = d.storico ?? [];
        const t = table([
          { label: 'Eseguito', value: r => dateTime(r.creato * 1000) }, { label: 'Mercato', value: r => r.mercato },
          { label: 'Periodo', value: r => `${date(r.da)} → ${date(r.a)}` }, { label: 'Capitale', num: true, value: r => money(r.capitale, r.valuta, 0) },
          { label: 'CAGR', num: true, value: r => h('span', { class: tone(r.aegis?.cagr), text: pctSigned(r.aegis?.cagr, 1) }) },
          { label: 'Indice', num: true, value: r => pctSigned(r.indice?.cagr, 1) }, { label: 'Max DD', num: true, value: r => pct(r.aegis?.maxDrawdown, 1) },
          { label: '', value: r => btn('Confronta', ev => { ev.stopPropagation(); if (!currentResult) { toast('Apri prima un backtest da confrontare.', 'error'); return; } showCompare(currentResult, r); compareBox.scrollIntoView?.({ block: 'nearest' }); }, 'btn-ghost') },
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
        const ov = settings.args();
        if (ov.error) { err.textContent = ov.error; settings.el.open = true; return; }
        args.push(...ov.args);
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
      const settings = testSettings(signal);
      const form = card(`Backtest · ${marketName()}`);
      form.body.append(
        h('div', { class: 'form-grid' }, field('Dal', da, 'Vuoto = inizio della configurazione.'), field('Al', a, 'Vuoto = fino all\'ultimo dato.'), field('Capitale iniziale', cap, `Valuta del mercato ${market()}.`)),
        settings.el,
        err, h('div', { class: 'form-actions' }, runBtn),
        h('div', { class: 'hint', text: 'Le impostazioni del test valgono solo per questo backtest: la configurazione del bot, il paper trading e la simulazione non cambiano. Per cambiarle in modo permanente usa Impostazioni.' }));
      get('/api/backtest', { quiet: true, signal }).then(r => { if (r?.aegis) showResult(r); }).catch(() => {});
      loadHistory();
      return [form.el, resultCard.el, historyCard.el, out];
    },
    montecarlo(paneSig) {
      const signal = paneSig;
      const anni = textInput({ value: '1', inputmode: 'numeric' });
      const percorsi = textInput({ value: '5000', inputmode: 'numeric' });
      const runner = jobConsole('Distribuzione dei risultati futuri', { emptyText: "Monte Carlo a blocchi sui rendimenti FUORI CAMPIONE dell'ultima calibrazione:\nscenario cattivo (P5), mediano e buono (P95), probabilità di perdita e di cali oltre il 20% e il 35%." });
      const go = () => runner.run('montecarlo', ['--anni', anni.value.trim() || '1', '--percorsi', percorsi.value.trim() || '5000'], signal);
      return [h('div', { class: 'inline-form' }, field('Anni', anni), field('Percorsi', percorsi), btn('Simula', go, 'btn-primary')), runner.el];
    },
    modello(paneSig) {
      const signal = paneSig;
      const runner = jobConsole('Qualità del modello probabilistico', { emptyText: "Misura fuori campione del modello: AUC, Brier, information coefficient, calibrazione per decile\ne rendimento del quintile migliore contro il peggiore." });
      return [h('div', { class: 'inline-form' }, btn('Misura il modello', () => runner.run('modello', [], signal), 'btn-primary')), runner.el];
    },
    verifica(paneSig) {
      const signal = paneSig;
      const runner = jobConsole('Verifiche automatiche', { emptyText: "Test su mercati sintetici: nessun look-ahead, protezioni nei crolli, nessun vantaggio fittizio sul rumore,\ninvarianti contabili e capacità di sfruttare un momentum reale." });
      return [h('div', { class: 'inline-form' }, btn('Esegui le verifiche', () => runner.run('verifica', [], signal), 'btn-primary')), runner.el];
    },
  };
  root.append(tabs([
    { id: 'backtest', label: 'Backtest' }, { id: 'montecarlo', label: 'Monte Carlo' }, { id: 'modello', label: 'Modello' }, { id: 'verifica', label: 'Verifiche' },
  ], PANES[active] ? active : 'backtest', show), body);
  show(PANES[active] ? active : 'backtest');
}

// ---------------------------------------------------------------- impostazioni del test

// [prefisso, campo, etichetta, tipo (int | num | pct | bool), spiegazione]
const TEST_GROUPS = [
  ['Strategia: quali titoli e quanto', 'La scelta dei titoli e la dimensione delle posizioni.', [
    ['p.', 'top_n', 'Titoli in portafoglio', 'int', 'Quanti titoli tiene al massimo.'],
    ['p.', 'rebalance_days', 'Ribilancia ogni (sedute)', 'int', '21 sedute ≈ un mese.'],
    ['p.', 'hold_buffer', 'Margine di tenuta', 'num', 'Un titolo resta finché è entro titoli × margine in classifica: più alto = meno vendite.'],
    ['p.', 'max_weight', 'Peso massimo per titolo', 'pct', 'Quota massima del conto su un solo titolo.'],
    ['p.', 'max_exposure', 'Esposizione massima', 'pct', 'Quota massima investita (il resto resta liquido).'],
    ['p.', 'target_vol', 'Volatilità obiettivo', 'pct', 'Riduce l\'esposizione quando il mercato oscilla troppo (0 = spento).'],
    ['p.', 'trend_filter', 'Compra solo sopra la media a 200 sedute', 'bool', 'Evita i titoli in trend ribassista.'],
    ['p.', 'min_confirm', 'Conferme minime per entrare (su 7)', 'int', 'Segnali indipendenti che devono essere d\'accordo (0 = nessun filtro).'],
    ['p.', 'core_weight', 'Quota fissa nell\'indice', 'pct', 'Parte del conto sempre nell\'indice (core-satellite).'],
    ['p.', 'min_trade_frac', 'Variazione minima per operare', 'pct', 'Sotto questa quota del conto non ribilancia (meno commissioni).'],
    ['p.', 'hrp_blend', 'Quota pesatura HRP (Risk Parity gerarchico)', 'pct', '0% = pesi classici AEGIS, 100% = HRP su matrice di covarianza a 120 sedute (stile PyPortfolioOpt).'],
    ['p.', 'min_dollar_vol', 'Liquidità minima giornaliera (Close × Volume)', 'num', 'Media 20 sedute minima per nuove entrate (stile Freqtrade/LEAN, 0 = spento).'],
    ['p.', 'max_ext_sma200', 'Estensione massima sopra SMA200 (anti-euforia)', 'pct', 'Evita nuove entrate su titoli già saliti oltre +X% sopra la SMA200 (stile Buffett/Marks, 0 = spento).'],
  ]],
  ['Protezioni', 'Come il bot si difende da cali e crolli.', [
    ['p.', 'use_regime', 'Riduci l\'esposizione con il regime di mercato', 'bool', ''],
    ['p.', 'exp_neutral', 'Esposizione con regime NEUTRALE', 'pct', ''],
    ['p.', 'exp_risk_off', 'Esposizione con regime RISK-OFF', 'pct', ''],
    ['p.', 'exp_crisis', 'Esposizione con regime CRISI', 'pct', ''],
    ['p.', 'crash_guard', 'Crash guard', 'bool', 'Difesa rapida dai crolli improvvisi.'],
    ['p.', 'crash_drop', 'Crollo dell\'indice in 10 sedute che fa scattare il crash guard', 'pct', ''],
    ['p.', 'crash_expo', 'Esposizione durante il crollo', 'pct', ''],
    ['p.', 'atr_stop_mult', 'Trailing stop (multipli di ATR)', 'num', 'Vende se il prezzo scende di k volte la volatilità dal massimo (0 = spento).'],
    ['p.', 'cat_stop', 'Stop anti-catastrofe', 'pct', 'Vende se il titolo perde questa quota sotto il prezzo medio (0 = spento).'],
    ['p.', 'breakeven_trigger', 'Trailing Breakeven Stop (soglia guadagno)', 'pct', 'Quando un titolo raggiunge +X%, alza lo stop almeno in pari (0 = spento).'],
    ['p.', 'vol_spike_cut', 'Freno Spike Volatilità (vol 10g / 60g)', 'num', 'Se la volatilità a 10g dell\'indice supera K× quella a 60g dimezza l\'esposizione (0 = spento).'],
    ['p.', 'stop_cooldown_days', 'Cooldown post-stop (sedute)', 'int', 'Blocca il riacquisto di un titolo uscito per stop per N sedute (stile Freqtrade, 0 = solo il giorno dello stop).'],
    ['p.', 'stoploss_guard_n', 'StoplossGuard globale (stop in 20 sedute)', 'int', 'Se scattano almeno N stop in 20 sedute, dimezza l\'esposizione per 10 sedute (stile Freqtrade, 0 = spento).'],
    ['p.', 'dd_brake', 'Freno sul calo del conto', 'pct', 'Oltre questo calo dal massimo l\'esposizione si dimezza (0 = spento).'],
    ['p.', 'safe_haven', 'Usa i beni rifugio', 'bool', 'Parcheggia la liquidità nei rifugi con trend positivo.'],
    ['p.', 'safe_haven_max', 'Quota massima nei rifugi', 'pct', ''],
  ]],
  ['Costi', 'Commissioni e slippage applicati a ogni operazione.', [
    ['c.', 'commission_pct', 'Commissione', 'pct', 'Percentuale sul controvalore.'],
    ['c.', 'commission_min', 'Commissione minima', 'num', 'Nella valuta del mercato.'],
    ['c.', 'commission_max', 'Commissione massima', 'num', '0 = nessun tetto.'],
    ['c.', 'slippage_bps', 'Slippage (punti base)', 'num', '5 = 0,05% di prezzo peggiore a ogni esecuzione.'],
    ['c.', 'whole_shares', 'Solo azioni intere', 'bool', 'Spento = quote frazionarie (crypto, alcuni broker).'],
  ]],
  ['Tasse', 'Fisco italiano con zainetto delle minusvalenze.', [
    ['t.', 'enabled', 'Applica le tasse', 'bool', ''],
    ['t.', 'rate', 'Aliquota sulle plusvalenze', 'pct', '26% in Italia, 33% per le crypto.'],
    ['t.', 'dividend_rate', 'Aliquota sui dividendi', 'pct', ''],
  ]],
];
const SECTION = { 'p.': 'params', 'c.': 'costi', 't.': 'tasse' };
const LABELS = Object.fromEntries(TEST_GROUPS.flatMap(g => g[2]).map(f => [f[0] + f[1], f[2]]));

const itNum = v => String(Number(v.toFixed(4))).replace('.', ',');
function readNum(text) {
  const s = String(text).trim().replace(/\s|%/g, '');
  if (!s) return null;
  const p = parseNumber(s);
  if (p !== null) return p;
  // Fallback per formato decimale con punto (es. "2.5")
  const n = Number(s);
  return Number.isFinite(n) ? n : NaN;
}
function showValue(type, v) {
  if (type === 'bool') return v ? 'sì' : 'no';
  if (type === 'pct') return `${itNum(v * 100)}%`;
  return itNum(v);
}

/** Riassunto delle impostazioni modificate in un risultato salvato. */
function changesText(r) {
  const m = Object.entries(r.modifiche ?? {}).filter(([k]) => k !== 'ensemble');
  const parts = m.map(([k, v]) => {
    const f = TEST_GROUPS.flatMap(g => g[2]).find(x => x[0] + x[1] === k);
    return `${LABELS[k] ?? k} ${f ? showValue(f[3], v) : v}`;
  });
  if (r.ensemble === false) parts.push('senza ensemble');
  return parts.length ? `Impostazioni modificate: ${parts.join(' · ')}` : 'Impostazioni del bot, senza modifiche.';
}

function testSettings(signal) {
  const el = h('details', { class: 'test-settings', attrs: { open: '' } }, h('summary', { text: 'Impostazioni del test (strategia, protezioni, costi, tasse)' }));
  const body = h('div', null, h('div', { class: 'hint', text: 'Carico le impostazioni del bot…' }));
  el.append(body);
  let base = null; const inputs = [];
  let ens = null;
  get(`/api/backtest/impostazioni?m=${encodeURIComponent(market())}`, { quiet: true, signal }).then(d => {
    base = d;
    const groups = TEST_GROUPS.map(([title, help, fields], gi) => {
      const grid = h('div', { class: 'form-grid' });
      for (const [pre, key, label, type, hint] of fields) {
        const def = d[SECTION[pre]]?.[key];
        if (def === undefined) continue;
        let control;
        if (type === 'bool') { control = checkbox(label, def); grid.append(h('div', { class: 'field' }, control, hint ? h('span', { class: 'hint', text: hint }) : null)); }
        else {
          control = textInput({ value: type === 'pct' ? itNum(def * 100) : itNum(def), inputmode: 'decimal' });
          grid.append(field(type === 'pct' ? `${label} (%)` : label, control, `${hint ? `${hint} ` : ''}Bot: ${showValue(type, def)}.`.trim()));
        }
        inputs.push({ pre, key, label, type, def, control, shown: type === 'bool' ? null : readNum(control.value) });
      }
      return h('details', { class: 'settings-group', attrs: gi === 0 ? { open: '' } : {} }, h('summary', { text: title }), h('p', { class: 'muted', text: help }), grid);
    });
    ens = checkbox(`Usa l'ensemble come il bot (${d.ensemble} set di parametri in più)`, true);
    body.replaceChildren(
      h('p', { class: 'muted', text: 'Partono dai valori del bot per questo mercato. Cambia quello che vuoi provare: il test userà i nuovi valori, il bot no. Con l\'ensemble acceso le modifiche alla strategia valgono per tutti i set di parametri.' }),
      ...groups, h('div', { class: 'field' }, ens, h('span', { class: 'hint', text: 'Spento = solo il set di parametri principale (più veloce, di solito meno stabile).' })),
      h('div', { class: 'form-actions' }, btn('Ripristina i valori del bot', () => {
        for (const i of inputs) { if (i.type === 'bool') i.control.input.checked = !!i.def; else i.control.value = i.type === 'pct' ? itNum(i.def * 100) : itNum(i.def); }
        ens.input.checked = true;
      }, 'btn-ghost')));
  }).catch(e => { body.replaceChildren(h('div', { class: 'error-box', text: `Impostazioni non disponibili: ${e.message ?? e}` })); });

  /** Opzioni da passare al comando backtest: solo i valori diversi da quelli del bot. */
  function args() {
    if (!base) return { args: [] };
    const out = [];
    for (const i of inputs) {
      if (i.type === 'bool') { const v = i.control.input.checked; if (v !== !!i.def) out.push(`--${i.pre}${i.key}`, v ? 'si' : 'no'); continue; }
      const n = readNum(i.control.value);
      if (n === null) return { error: `${i.label}: inserisci un valore.` };
      if (Number.isNaN(n) || n < 0) return { error: `${i.label}: valore non valido.` };
      if (i.type === 'int' && !Number.isInteger(n)) return { error: `${i.label}: serve un numero intero.` };
      if (i.type === 'pct' && n > 100) return { error: `${i.label}: al massimo 100%.` };
      if (Math.abs(n - i.shown) < 1e-12) continue; // non toccato: resta il valore esatto del bot (anche oltre i 4 decimali mostrati)
      const v = i.type === 'pct' ? Number((n / 100).toFixed(10)) : n;
      out.push(`--${i.pre}${i.key}`, String(v));
    }
    if (ens && !ens.input.checked) out.push('--ensemble', 'no');
    return { args: out };
  }
  return { el, args };
}

// Laboratorio: backtest con grafico, Monte Carlo, qualita' del modello e verifiche automatiche.
import { get } from '../api.js';
import { h, card, tabs, field, textInput, btn } from '../ui.js';
import { lineChart, autoRedraw } from '../charts.js';
import { jobConsole } from '../console.js';
import { num } from '../format.js';

export const title = 'Backtest e verifiche';

export async function mount(root, { signal } = {}) {
  const body = h('div');
  let active = 'backtest';
  try { active = sessionStorage.getItem('aegis.sim') ?? 'backtest'; } catch { /* storage non disponibile */ }
  const show = id => {
    active = id;
    try { sessionStorage.setItem('aegis.sim', id); } catch { /* storage non disponibile */ }
    body.replaceChildren(...PANES[id]());
  };
  const css = n => getComputedStyle(document.documentElement).getPropertyValue(n).trim();

  const PANES = {
    backtest() {
      const da = textInput({ placeholder: 'inizio predefinito', value: '' });
      const a = textInput({ placeholder: 'fino a oggi', value: '' });
      const cap = textInput({ placeholder: 'quello della configurazione', inputmode: 'decimal' });
      const runner = jobConsole('Risultato del backtest', { emptyText: "Simulazione storica con costi, slippage e tasse italiane (zainetto compreso).\nSi ferma qui solo il risultato: i dettagli finiscono anche in risultati/backtest_equity.csv." });
      const chart = card('Andamento del backtest');
      const canvas = h('canvas', { class: 'chart' });
      chart.body.append(h('div', { class: 'chart-wrap' }, canvas), h('div', { class: 'legend' }, h('span', null, h('i', { class: 'l-aegis' }), 'AEGIS (netto)'), h('span', null, h('i', { class: 'l-bench' }), 'Indice compra e tieni (lordo)')));
      chart.el.hidden = true;
      const go = async () => {
        const args = [];
        if (da.value.trim()) args.push('--da', da.value.trim());
        if (a.value.trim()) args.push('--a', a.value.trim());
        if (cap.value.trim()) args.push('--capitale', cap.value.trim().replace(/\s/g, ''));
        chart.el.hidden = true;
        const j = await runner.run('backtest', args, signal);
        if (j?.codice !== 0) return;
        const d = await get('/api/backtest', { signal, quiet: true }).catch(() => null);
        if (!d?.punti?.length) return;
        chart.el.hidden = false;
        autoRedraw(canvas, () => lineChart(canvas, {
          times: d.punti.map(p => p.data),
          series: [
            { label: 'AEGIS', values: d.punti.map(p => p.aegis), color: css('--accent') },
            { label: 'Indice', values: d.punti.map(p => p.benchmark), color: css('--text-3'), dashed: true },
          ],
          yFormat: v => num(v, 0),
        }), signal);
      };
      return [h('div', { class: 'inline-form' }, field('Dal giorno (AAAA-MM-GG)', da), field('Al giorno (AAAA-MM-GG)', a), field('Capitale', cap), btn('Avvia backtest', go, 'btn-primary')), chart.el, runner.el];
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
  ], active, show), body);
  show(PANES[active] ? active : 'backtest');
}

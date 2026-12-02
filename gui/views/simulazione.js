// Simulazione che impara: il bot parte senza sapere niente, ogni periodo ristudia il mercato usando solo il
// passato, ricalibra e continua a investire; poi studia i propri errori.
import { get, withMarket, marketName } from '../api.js';
import { h, card, loadInto, table, field, textInput, select, btn, confirmModal, toast } from '../ui.js';
import { lineChart, autoRedraw } from '../charts.js';
import { pct, pctSigned, num, date, tone } from '../format.js';
import { money, jobConsole } from '../console.js';

export const title = 'Simulazione che impara';

function kpi(label, value, sub, cls = '') {
  return h('div', { class: 'kpi' }, h('div', { class: 'kpi-label', text: label }), h('div', { class: `kpi-value ${cls}`.trim(), text: value }), sub ? h('div', { class: 'kpi-sub', text: sub }) : null);
}

export async function mount(root, { signal } = {}) {
  const box = h('div');
  const runner = jobConsole('Studio in corso', { emptyText: '' });
  runner.el.hidden = true;
  root.append(box, runner.el);
  const load = () => loadInto(box, () => get(withMarket('/api/simulazione'), { signal }), d => render(d), { signal });

  async function run(args, msg) {
    runner.el.hidden = false;
    runner.el.scrollIntoView({ behavior: 'smooth', block: 'start' });
    const j = await runner.run('simula', args, signal);
    if (j?.codice === 0) { toast(msg, 'success'); load(); }
  }

  function startForm(d, restart) {
    const da = textInput({ placeholder: 'automatica (dopo gli anni di studio iniziali)' });
    const cap = textInput({ value: String(d?.capitale ?? d?.capitalePredefinito ?? 10000), inputmode: 'decimal' });
    const mesi = select([{ value: '6', label: 'ogni 6 mesi' }, { value: '12', label: 'ogni 12 mesi' }, { value: '24', label: 'ogni 24 mesi (come il walk-forward validato)' }], String(d?.mesiPerPeriodo ?? 24));
    const prove = select([{ value: '300', label: 'rapido (300 prove)' }, { value: '1000', label: 'normale (1000 prove)' }, { value: '2000', label: 'accurato (2000 prove, come la calibrazione)' }], '2000');
    const go = async () => {
      if (restart && !(await confirmModal({ title: 'Ricominciare da capo?', text: 'La simulazione attuale e tutto ciò che il bot ha imparato verranno sostituiti.', confirmLabel: 'Ricomincia', danger: true }))) return;
      const args = ['--capitale', cap.value.trim().replace(/\s/g, '') || '10000', '--mesi', mesi.value, '--prove', prove.value];
      if (da.value.trim()) args.push('--da', da.value.trim());
      run(args, 'Simulazione pronta.');
    };
    const c = card(restart ? 'Ricomincia la simulazione' : `Avvia la simulazione che impara (${marketName()})`);
    c.body.append(...[
      restart ? null : h('p', { class: 'muted', text: "Il bot parte da una data del passato senza conoscere il futuro. Ogni periodo ristudia il mercato usando solo i dati già visti (calibra i parametri come fa `calibra`), poi investe con quello che ha imparato, senza vendere tutto tra un periodo e l'altro. Alla fine confronta le sue previsioni con quello che è successo davvero. Quando arrivano dati nuovi continua da solo (Controllo bot)." }),
      h('div', { class: 'form-grid' }, field('Data di inizio (AAAA-MM-GG)', da), field('Capitale', cap), field('Ristudia il mercato', mesi), field('Accuratezza dello studio', prove)),
      h('div', { class: 'form-actions' }, btn(restart ? 'Ricomincia' : 'Avvia la simulazione', go, restart ? 'btn-danger' : 'btn-primary')),
      h('div', { class: 'hint', text: 'Studi più frequenti seguono prima i cambiamenti del mercato ma rischiano di inseguire il rumore: nelle prove su asus-rog i periodi lunghi sono stati più stabili.' })].filter(Boolean));
    return c.el;
  }

  function render(d) {
    if (d.attiva === false || !d.curva) return startForm(d, false);
    const cur = d.valuta;
    const out = [h('div', { class: 'grid-kpi' },
      kpi('Valore del conto', money(d.valore, cur), `partito da ${money(d.capitale, cur, 0)} il ${date(d.inizio)}`),
      kpi('Rendimento annuo', pctSigned(d.cagr, 1), `indice ${d.benchmark}: ${pctSigned(d.indiceCagr, 1)} l'anno (lordo)`, tone(d.cagr - d.indiceCagr)),
      kpi('Rendimento totale', pctSigned(d.rendimento, 1), `indice ${pctSigned(d.indiceRendimento, 1)}`, tone(d.rendimento)),
      kpi('Calo massimo', pct(d.maxDrawdown, 1), `indice ${pct(d.indiceMaxDrawdown, 1)}`, 'loss'),
      kpi('Studi fatti', String(d.studi), d.prossimoStudioTraSedute !== null && d.prossimoStudioTraSedute !== undefined ? `prossimo tra circa ${d.prossimoStudioTraSedute} sedute` : `uno ogni ${d.mesiPerPeriodo} mesi`),
      kpi('Costi e tasse', money(d.commissioni + d.tasse, cur), `commissioni ${money(d.commissioni, cur)} · tasse ${money(d.tasse, cur)}`))];

    const chart = card(`Curva del conto dal ${date(d.inizio)} al ${date(d.fine)}`, { actions: [btn('Continua sui dati nuovi', () => run(['--continua'], 'Simulazione aggiornata.'), 'btn-primary')] });
    const canvas = h('canvas', { class: 'chart' });
    chart.body.append(h('div', { class: 'chart-wrap' }, canvas), h('div', { class: 'legend' }, h('span', null, h('i', { class: 'l-aegis' }), 'Bot che impara (netto)'), h('span', null, h('i', { class: 'l-bench' }), `${d.benchmark} compra e tieni (lordo)`)));
    const css = n => getComputedStyle(document.documentElement).getPropertyValue(n).trim();
    queueMicrotask(() => autoRedraw(canvas, () => lineChart(canvas, {
      times: d.curva.map(p => p.data),
      series: [{ label: 'Bot', values: d.curva.map(p => p.aegis), color: css('--accent') }, { label: d.benchmark, values: d.curva.map(p => p.benchmark), color: css('--text-3'), dashed: true }],
      yFormat: v => money(v, cur, 0),
    }), signal));

    const learned = card('Come ha imparato, periodo per periodo');
    learned.body.append(table([
      { label: 'Periodo', value: p => `${date(p.da)} → ${date(p.a)}` },
      { label: 'Bot', num: true, value: p => h('span', { class: tone(p.rendimento), text: pctSigned(p.rendimento, 1) }) },
      { label: 'Indice', num: true, value: p => h('span', { class: tone(p.indice), text: pctSigned(p.indice, 1) }) },
      { label: 'Previsioni giuste', num: true, value: p => (p.previsioniGiuste === null || p.previsioniGiuste === undefined ? '—' : `${pct(p.previsioniGiuste, 0)} di ${num(p.previsioniVerificate, 0)}`) },
      { label: 'Vendite in utile', num: true, value: p => (p.vendite ? `${p.venditeInProfitto}/${p.vendite}` : '—') },
      { label: 'Cosa ha imparato', value: p => (p.cambiamenti ?? []).join('; ') },
    ], d.periodi, { rowClass: p => (p.rendimento < p.indice ? 'warn' : '') }));
    learned.body.append(h('div', { class: 'hint', text: "Previsioni giuste = quante volte la probabilità di rialzo stimata dal modello (sopra o sotto il 50%) ha indovinato la direzione a 63 sedute. Le righe arancioni sono i periodi in cui il bot ha reso meno dell'indice." }));

    const errors = card('Come sbaglia');
    const n = d.periodi.length;
    errors.body.append(
      h('ul', { class: 'plain-list' },
        h('li', { text: `Periodi sotto l'indice: ${d.periodiSottoIndice} su ${n}.` }),
        h('li', { text: `Peggior calo: ${pct(d.peggiorCalo?.valore, 1)} dal ${date(d.peggiorCalo?.da)} al ${date(d.peggiorCalo?.a)}.` }),
        h('li', { text: `Previsioni del modello: in media ${pct(avg(d.periodi.map(p => p.previsioniGiuste)), 0)} giuste (il 50% sarebbe il caso).` })),
      h('h4', { class: 'sub-title', text: 'Operazioni peggiori' }),
      table([
        { label: 'Chiusa il', value: t => date(t.data) }, { label: 'Titolo', value: t => t.titolo },
        { label: 'Risultato', num: true, value: t => h('span', { class: 'loss', text: pctSigned(t.rendimento, 1) }) },
        { label: 'Tenuta', num: true, value: t => `${t.giorni} sedute` }, { label: 'Motivo della vendita', value: t => t.motivo },
      ], d.peggiori),
      h('h4', { class: 'sub-title', text: 'Operazioni migliori' }),
      table([
        { label: 'Chiusa il', value: t => date(t.data) }, { label: 'Titolo', value: t => t.titolo },
        { label: 'Risultato', num: true, value: t => h('span', { class: 'gain', text: pctSigned(t.rendimento, 1) }) },
        { label: 'Tenuta', num: true, value: t => `${t.giorni} sedute` }, { label: 'Motivo della vendita', value: t => t.motivo },
      ], d.migliori));

    const pos = card(`Posizioni attuali (${d.posizioni.length})`);
    pos.body.append(table([
      { label: 'Titolo', value: p => p.titolo }, { label: 'Quantità', num: true, value: p => num(p.azioni, p.azioni < 10 ? 4 : 2) },
      { label: 'Prezzo medio', num: true, value: p => money(p.prezzoMedio, cur) }, { label: 'Ultimo', num: true, value: p => money(p.ultimo, cur) },
      { label: 'Valore', num: true, value: p => money(p.valore, cur) }, { label: 'Guadagno', num: true, value: p => h('span', { class: tone(p.pnl), text: pctSigned(p.pnl, 1) }) },
    ], d.posizioni, { emptyText: 'Tutto in liquidità.' }));
    out.push(chart.el, learned.el, h('div', { class: 'two-col' }, errors.el, pos.el), startForm(d, true));
    return out;
  }

  await load();
}

function avg(xs) {
  const v = xs.filter(x => typeof x === 'number' && Number.isFinite(x));
  return v.length ? v.reduce((a, b) => a + b, 0) / v.length : null;
}

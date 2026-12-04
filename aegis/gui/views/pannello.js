// Paper trading: valore, confronto con l'indice, posizioni, ordini per la prossima apertura e operazioni.
import { get, withMarket, marketName } from '../api.js';
import { h, card, loadInto, table, btn, openModal, toast } from '../ui.js';
import { lineChart, autoRedraw } from '../charts.js';
import { pct, pctSigned, num, qty, date, tone } from '../format.js';
import { money, jobConsole } from '../console.js';
import { desc, journal, css as cssVar } from '../widgets.js';

export const title = 'Paper trading';

function kpi(label, value, sub, cls = '') {
  return h('div', { class: 'kpi' }, h('div', { class: 'kpi-label', text: label }), h('div', { class: `kpi-value ${cls}`.trim(), text: value }), sub ? h('div', { class: 'kpi-sub', text: sub }) : null);
}

export async function mount(root, { signal } = {}) {
  const box = h('div');
  const runner = jobConsole('Avvio del paper trading');
  runner.el.hidden = true;
  root.append(desc(`Paper trading · ${marketName()}`, [
    "Il paper trading segue il bot giorno per giorno con soldi finti, dalla data che scegli in poi, con lo stesso motore e gli stessi parametri del backtest (congelati all'avvio). Serve a vedere come si comporterebbe il bot da oggi, senza rischiare denaro.",
    'Le Voci in fondo sono il diario di tutte le operazioni: filtrale per tipo, date o titolo, apri i Dettagli di ogni voce o esportale in CSV.',
  ]), box, runner.el);
  const load = () => loadInto(box, () => get(withMarket('/api/paper'), { signal }), d => render(d), { signal });

  async function startPaper(defCapital) {
    const today = new Date().toISOString().slice(0, 10);
    const r = await openModal({
      title: `Nuovo paper trading ${marketName()}`,
      text: "Il paper trading simula il bot giorno per giorno con soldi finti, dalla data scelta in poi, con gli stessi parametri del backtest. Se ne esiste già uno per questo mercato viene sostituito.",
      fields: [
        { name: 'capitale', label: 'Capitale iniziale', value: String(defCapital ?? 10000), autocomplete: 'off' },
        { name: 'da', label: 'Data di inizio (AAAA-MM-GG, vuoto = oggi)', value: '', placeholder: today },
      ],
      validate: v => (!/^[\d.,]+$/.test(v.capitale.trim()) ? 'Capitale non valido.' : v.da && !/^\d{4}-\d{2}-\d{2}$/.test(v.da.trim()) ? 'Data non valida.' : null),
      actions: [{ id: 'cancel', label: 'Annulla', kind: 'ghost', cancel: true }, { id: 'ok', label: 'Avvia', kind: 'primary' }],
    });
    if (!r) return;
    const args = ['avvia', '--capitale', r.values.capitale.trim()];
    if (r.values.da.trim()) args.push('--da', r.values.da.trim());
    runner.el.hidden = false;
    const j = await runner.run('paper', args, signal);
    if (j?.codice === 0) { toast('Paper trading avviato.', 'success'); load(); }
  }

  function render(d) {
    if (!d.attivo) {
      return h('section', { class: 'card big-empty' },
        h('h2', { text: `Nessun paper trading attivo per ${marketName()}` }),
        h('p', { text: 'Avvialo per seguire il bot dal vivo senza rischiare denaro: ogni giorno vedrai posizioni, guadagni e gli ordini da eseguire alla prossima apertura.' }),
        btn('Avvia il paper trading', () => startPaper(d.capitalePredefinito), 'btn-primary'));
    }
    const cur = d.mercato?.valuta ?? 'EUR';
    if (d.inAttesa) {
      return h('section', { class: 'card big-empty' }, h('h2', { text: `Paper trading dal ${date(d.inizio)}` }),
        h('p', { text: 'Non ci sono ancora sedute dopo la data di inizio: premi "Aggiorna dati" dopo la prossima chiusura.' }));
    }
    const out = [];
    const diff = d.benchmarkRendimento === null || d.benchmarkRendimento === undefined ? null : d.rendimento - d.benchmarkRendimento;
    out.push(h('div', { class: 'grid-kpi' },
      kpi('Valore attuale', money(d.valore, cur), `capitale iniziale ${money(d.capitale, cur, 0)}`),
      kpi('Rendimento', pctSigned(d.rendimento, 2), `dal ${date(d.inizio)} al ${date(d.fine)}`, tone(d.rendimento)),
      kpi(`Indice ${d.mercato?.benchmark ?? ''}`, pctSigned(d.benchmarkRendimento, 2), diff === null ? '' : `AEGIS ${pctSigned(diff, 2)} rispetto all'indice`, tone(d.benchmarkRendimento)),
      kpi('Liquidità', money(d.liquidita, cur), `${pct(d.liquidita / d.valore, 1)} del portafoglio`),
      kpi('Calo massimo', d.maxDrawdown === null || d.maxDrawdown === undefined ? '—' : pct(d.maxDrawdown, 1), 'dal picco precedente', 'loss'),
      kpi('Costi e tasse', money(d.commissioni + d.tasse, cur), `commissioni ${money(d.commissioni, cur)} · tasse ${money(d.tasse, cur)} · zainetto ${money(d.zainetto, cur)}`)));

    // grafico
    const chart = card('Andamento: AEGIS contro l\'indice');
    const canvas = h('canvas', { class: 'chart' });
    chart.body.append(h('div', { class: 'chart-wrap' }, canvas),
      h('div', { class: 'legend' }, h('span', null, h('i', { class: 'l-aegis' }), 'AEGIS (netto di costi e tasse)'), h('span', null, h('i', { class: 'l-bench' }), `${d.mercato?.benchmark ?? 'Indice'} compra e tieni`)));
    out.push(chart.el);
    const css = cssVar;
    queueMicrotask(() => autoRedraw(canvas, () => lineChart(canvas, {
      times: d.curva.map(p => p.data),
      series: [
        { label: 'AEGIS', values: d.curva.map(p => p.aegis), color: css('--accent') },
        { label: d.mercato?.benchmark ?? 'Indice', values: d.curva.map(p => p.benchmark), color: css('--text-3'), dashed: true },
      ],
      yFormat: v => money(v, cur, 0),
    }), signal));

    // ordini per domani
    const orders = card('Ordini per la prossima apertura');
    orders.body.append(table([
      { label: 'Azione', value: o => h('span', { class: o.lato === 'COMPRA' ? 'gain' : 'loss', text: o.lato }) },
      { label: 'Titolo', value: o => o.titolo },
      { label: 'Azioni', num: true, value: o => `~${qty(o.azioni)}` },
      { label: 'Obiettivo', num: true, value: o => num(o.obiettivo, 0) },
      { label: 'Valore', num: true, value: o => money(o.valore, cur) },
      { label: 'Peso', num: true, value: o => pct(o.peso, 1) },
      { label: 'Motivo', value: o => o.motivo + (o.rinviato ? ' (rinviato: manca la quotazione)' : '') },
    ], d.ordini, { emptyText: 'Nessun ordine: il portafoglio resta così alla prossima apertura.' }));

    // posizioni
    const pos = card(`Posizioni (${d.posizioni.length})`);
    pos.body.append(table([
      { label: 'Titolo', value: p => p.titolo },
      { label: 'Azioni', num: true, value: p => qty(p.azioni) },
      { label: 'Prezzo medio', num: true, value: p => money(p.prezzoMedio, cur) },
      { label: 'Ultimo', num: true, value: p => money(p.ultimo, cur) },
      { label: 'Valore', num: true, value: p => money(p.valore, cur) },
      { label: 'Peso', num: true, value: p => pct(p.peso, 1) },
      { label: 'Guadagno', num: true, value: p => h('span', { class: tone(p.pnl), text: pctSigned(p.pnl, 2) }) },
      { label: 'Stop', num: true, value: p => (p.stop ? money(p.stop, cur) : '—') },
    ], d.posizioni, { emptyText: 'Nessuna posizione aperta.' }));
    out.push(orders.el, pos.el);

    // voci: diario delle operazioni e degli ordini in attesa (come il Diario di BotMercati)
    const entries = [
      ...d.ordini.map((o, i) => ({ id: `o${i}`, time: d.fine, kind: 'ordine', kindLabel: 'ORDINE', cls: 'warn', symbol: o.titolo,
        message: `${o.lato} ~${qty(o.azioni)} ${o.titolo} alla prossima apertura (${money(o.valore, cur)})`,
        details: { 'Peso obiettivo': pct(o.peso, 1), 'Azioni obiettivo': qty(o.obiettivo), Motivo: o.motivo, Rinviato: o.rinviato ? 'sì, manca la quotazione' : 'no' } })),
      ...d.operazioni.map((o, i) => ({ id: `t${i}`, time: o.data, kind: o.lato === 'ACQUISTO' ? 'acquisto' : 'vendita', kindLabel: o.lato, cls: o.lato === 'ACQUISTO' ? 'gain' : 'loss', symbol: o.titolo,
        message: `${o.lato} ${qty(o.azioni)} ${o.titolo} a ${money(o.prezzo, cur)}${o.pnl === null || o.pnl === undefined ? '' : `, risultato ${money(o.pnl, cur)}`}`,
        details: { Quantità: qty(o.azioni), Prezzo: money(o.prezzo, cur), Commissione: money(o.commissione, cur), Tasse: o.tasse ? money(o.tasse, cur) : null,
          Guadagno: o.pnl === null || o.pnl === undefined ? null : money(o.pnl, cur), Motivo: o.motivo } })),
    ];
    const voci = journal(`Voci (${d.operazioni.length} operazioni${d.vendite ? `, vendite in profitto ${d.venditeInProfitto} su ${d.vendite}` : ''})`, entries,
      { kinds: [['acquisto', 'Acquisto'], ['vendita', 'Vendita'], ['ordine', 'Ordine in attesa']], filename: `paper-trading-${marketName().toLowerCase()}.csv`, showMarket: false, emptyText: 'Nessuna voce per questi filtri.' });
    out.push(voci.el);
    out.push(h('div', { class: 'hint' }, "Prezzi e azioni come li mostra il broker. Il paper trading rigioca ogni volta la simulazione dal giorno d'inizio con lo stesso motore del backtest e i parametri congelati all'avvio."),
      h('div', { class: 'form-actions' }, btn('Nuovo paper trading', () => startPaper(d.capitale), 'btn-ghost')));
    return out;
  }

  await load();
}

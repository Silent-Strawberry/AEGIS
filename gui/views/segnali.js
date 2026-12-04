// Segnali e stime: il portafoglio del modello oggi, riscalato sul capitale scelto, gli ordini per la prossima apertura
// e le stime statistiche per titolo (fasce di prezzo a 1 settimana e 1 mese, come le "Stime" di BotMercati).
import { get, withMarket, marketName } from '../api.js';
import { h, card, loadInto, table, field, textInput, btn } from '../ui.js';
import { pct, pctSigned, num, qty, tone } from '../format.js';
import { money } from '../console.js';
import { desc, estimatesView } from '../widgets.js';

export const title = 'Segnali e stime';

export async function mount(root, { signal } = {}) {
  let capital = '';
  try { capital = localStorage.getItem('aegis.capitale') ?? ''; } catch { /* storage non disponibile */ }
  const capInput = textInput({ value: capital, placeholder: 'quello della configurazione', inputmode: 'decimal' });
  const box = h('div');
  const go = () => {
    const c = capInput.value.trim();
    try { localStorage.setItem('aegis.capitale', c); } catch { /* storage non disponibile */ }
    const q = c ? `/api/segnali?capitale=${encodeURIComponent(c)}` : '/api/segnali';
    return loadInto(box, () => get(withMarket(q), { signal }), d => render(d), { signal });
  };
  capInput.addEventListener('keydown', e => { if (e.key === 'Enter') go(); });

  // ---- stime per titolo ----
  const estCard = card('Stime per titolo');
  const estBox = h('div');
  const symIn = textInput({ placeholder: 'vuoto = titoli in portafoglio e del modello', autocomplete: 'off' });
  symIn.setAttribute('list', 'aegis-simboli');
  const list = h('datalist', { attrs: { id: 'aegis-simboli' } });
  const goEst = () => {
    const syms = symIn.value.split(/[\s,;]+/).map(x => x.trim().toUpperCase()).filter(Boolean).join(',');
    return loadInto(estBox, () => get(withMarket(`/api/stime${syms ? `?simboli=${encodeURIComponent(syms)}` : ''}`), { signal, timeoutMs: 120000 }), d => {
      if (!list.childElementCount) list.append(...(d.disponibili ?? []).map(x => h('option', { attrs: { value: x } })));
      return estimatesView(d, signal);
    }, { signal });
  };
  symIn.addEventListener('keydown', e => { if (e.key === 'Enter') goEst(); });
  estCard.body.append(h('div', { class: 'inline-form' }, field('Titoli (separati da virgola)', symIn), list, btn('Calcola le stime', goEst, 'btn-primary')), estBox);

  root.append(desc(`Segnali e stime · ${marketName()}`, [
    "Segnali: il portafoglio che il modello terrebbe oggi, riscalato sul tuo capitale, e gli ordini che il backtest eseguirebbe alla prossima apertura. Per ogni titolo vedi la probabilità di rialzo stimata, quante conferme indipendenti ha e gli stop di protezione.",
    'Stime: per ogni titolo trend, momentum a 1, 3, 6 e 12 mesi, RSI, volatilità, distanza dai massimi e la fascia in cui il prezzo è finito di solito dopo 1 settimana e dopo 1 mese. Sono statistiche sul passato, non previsioni.',
  ]), h('div', { class: 'inline-form' }, field('Il tuo capitale', capInput), btn('Calcola', go, 'btn-primary')), box, estCard.el);

  function render(d) {
    const cur = d.mercato?.valuta ?? 'EUR';
    const m = d.mercato ?? {};
    const reg = /RISK-ON/.test(m.regime) ? 'gain' : /NEUTRALE/.test(m.regime) ? 'warn' : 'loss';
    const out = [h('div', { class: 'chip-row' },
      h('span', { class: `chip ${reg}`, text: `Regime ${m.regime ?? '—'} (score ${num(m.regimeScore, 2)})` }),
      h('span', { class: 'chip', text: `Regime lento ${m.benchmark}: ${m.regimeLento ?? '—'}` }),
      h('span', { class: 'chip', text: `Breadth ${pct(m.breadth, 0)}` }),
      h('span', { class: 'chip', text: `VIX ${num(m.vix, 1)}` }),
      m.crashGuard ? h('span', { class: 'chip loss', text: 'CRASH GUARD ATTIVO' }) : null,
      h('span', { class: 'chip', text: `Investito ${pct(d.investito, 0)} · liquidità ${pct(d.liquidita, 0)}` }))];

    const orders = card('Ordini per la prossima apertura');
    orders.body.append(d.ordini.length ? table([
      { label: 'Azione', value: o => h('span', { class: o.lato === 'COMPRA' ? 'gain' : 'loss', text: o.lato }) },
      { label: 'Titolo', value: o => o.titolo },
      { label: 'Azioni', num: true, value: o => `~${qty(o.azioni)}` },
      { label: 'Importo', num: true, value: o => money(o.valore, cur) },
      { label: 'Peso obiettivo', num: true, value: o => pct(o.pesoObiettivo, 1) },
      { label: 'Motivo', value: o => o.motivo + (o.rinviato ? ' (rinviato)' : '') },
    ], d.ordini) : h('div', { class: 'empty', text: `Nessun ordine domani. Prossimo ribilanciamento tra circa ${d.prossimoRibilanciamento} sedute (prima se scatta uno stop, il crash guard o un cambio di regime).` }));

    const pos = card(`Portafoglio del modello su ${money(d.capitale, cur, 0)}`);
    pos.body.append(table([
      { label: 'Titolo', value: p => p.titolo },
      { label: 'Peso', num: true, value: p => pct(p.peso, 1) },
      { label: 'Valore', num: true, value: p => money(p.valore, cur) },
      { label: 'Azioni', num: true, value: p => qty(p.azioni) },
      { label: 'Prezzo', num: true, value: p => money(p.prezzo, cur) },
      { label: 'Stop', num: true, value: p => (p.stop ? money(p.stop, cur) : '—') },
      { label: 'Guadagno', num: true, value: p => h('span', { class: tone(p.guadagno), text: pctSigned(p.guadagno, 1) }) },
      { label: 'P(su)', num: true, value: p => pct(p.pSu, 0) },
      { label: 'P(batte mediana)', num: true, value: p => pct(p.pRel, 0) },
      { label: 'Conferme', num: true, value: p => `${p.conferme}/${p.confermeMax}` },
    ], d.posizioni, { emptyText: 'Il modello oggi non ha posizioni.' }));
    pos.body.append(h('div', { class: 'hint', text: `P(su) = probabilità stimata di rialzo a ${d.orizzonte} sedute; P(batte mediana) = di fare meglio della metà dei titoli; Conferme = segnali indipendenti concordi. Portafoglio = media di ${d.ensemble} set di parametri calibrati.` }));

    const prot = card('Protezioni attive');
    prot.body.append(d.protezioni.length ? h('ul', { class: 'plain-list' }, d.protezioni.map(t => h('li', { text: t }))) : h('div', { class: 'empty', text: 'Nessuna protezione sul singolo titolo nel set principale.' }));
    const groups = card('Gruppi di titoli che si muovono insieme');
    groups.body.append(d.gruppi.length ? table([
      { label: 'Peso', num: true, value: g => pct(g.peso, 1) },
      { label: 'Titoli', value: g => g.titoli.join(', ') },
      { label: 'Slancio 6 mesi', num: true, value: g => h('span', { class: tone(g.slancio6m), text: pctSigned(g.slancio6m, 1) }) },
      { label: 'Tetto', num: true, value: g => (g.tetto ? pct(g.tetto, 0) : '—') },
    ], d.gruppi) : h('div', { class: 'empty', text: 'Nessun gruppo con più di un titolo.' }));

    out.push(orders.el, pos.el, h('div', { class: 'two-col' }, prot.el, groups.el),
      h('div', { class: 'hint', text: 'Gli ordini sono quelli che il backtest eseguirebbe alla prossima apertura. Per seguirli nel tempo usa il paper trading.' }));
    return out;
  }

  await go();
  goEst();
}

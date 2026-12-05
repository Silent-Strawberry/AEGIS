// Azioni USA ed Europa: solo i mercati azionari, uno sotto l'altro. Per ciascuno: regime, conto simulato del
// bot contro l'indice, posizioni con i prezzi in diretta e gli ordini che il modello farebbe alla prossima apertura.
import { get, marketList, market, setMarket } from '../api.js';
import { h, card, table, loadInto } from '../ui.js';
import { pct, pctSigned, num, date, tone, qty } from '../format.js';
import { money } from '../console.js';
import { desc, kpi } from '../widgets.js';

export const title = 'Azioni USA ed Europa';

const isCrypto = m => /crypto/i.test(m.file);
const q = (path, file) => `${path}?m=${encodeURIComponent(file)}`;

/** Riepilogo di un mercato: regime, conto del bot, posizioni live e ordini del modello. */
export function marketSummary(m, signal, { showOrders = true } = {}) {
  const box = h('div');
  loadInto(box, async () => {
    const [mk, rep, live, sig] = await Promise.allSettled([
      get(q('/api/mercato', m.file), { quiet: true, signal }),
      get(q('/api/simulazione', m.file), { quiet: true, signal }),
      get(q('/api/live', m.file), { quiet: true, signal, timeoutMs: 60000 }),
      showOrders ? get(q('/api/segnali', m.file), { quiet: true, signal }) : Promise.resolve(null),
    ]);
    const v = r => (r.status === 'fulfilled' ? r.value : null);
    if (mk.status === 'rejected' && rep.status === 'rejected') throw mk.reason;
    return { mk: v(mk), rep: v(rep), live: v(live), sig: v(sig) };
  }, ({ mk, rep, live, sig }) => {
    const out = [];
    const has = rep && rep.attiva !== false && rep.curva;
    const cur = rep?.valuta ?? mk?.valuta ?? 'EUR';
    if (mk) {
      const reg = /RISK-ON/.test(mk.regime) ? 'gain' : /NEUTRALE/.test(mk.regime) ? 'warn' : 'loss';
      out.push(h('div', { class: 'chip-row' },
        h('span', { class: `chip ${reg}`, text: `Regime ${mk.regime}` }), h('span', { class: 'chip', text: `Indice ${mk.benchmark}: ${mk.regimeLento}` }),
        h('span', { class: 'chip', text: `Titoli in salita ${pct(mk.breadth, 0)}` }), h('span', { class: 'chip', text: `VIX ${num(mk.vix, 1)}` }),
        h('span', { class: 'chip', text: `Dati al ${date(mk.datiAl)}` }), mk.crashGuard ? h('span', { class: 'chip loss', text: 'CRASH GUARD ATTIVO' }) : null));
    }
    if (has) {
      const value = live?.valoreLive ?? rep.valore;
      out.push(h('div', { class: 'grid-kpi' },
        kpi('Conto del bot (simulato)', money(value, cur), live?.prezziLive ? `prezzi live su ${live.prezziLive} titoli` : `alla chiusura del ${date(rep.fine)}`),
        kpi('Rendimento annuo', pctSigned(rep.cagr, 1), `indice ${pctSigned(rep.indiceCagr, 1)} l'anno`, tone(rep.cagr - rep.indiceCagr)),
        kpi('Oggi', live?.pnlOggi === undefined || live?.pnlOggi === null ? '—' : money(live.pnlOggi, cur), 'variazione delle posizioni', tone(live?.pnlOggi)),
        kpi('Liquidità', money(rep.liquidita, cur), `${pct(value > 0 ? rep.liquidita / value : 0, 0)} del conto`)));
      const rows = live?.posizioni ?? rep.posizioni.map(p => ({ ...p, live: p.ultimo, variazioneOggi: null, inDiretta: false }));
      out.push(h('h4', { class: 'sub-title', text: `Posizioni del bot (${rows.length})` }), table([
        { label: 'Titolo', value: p => p.titolo },
        { label: 'Quantità', num: true, value: p => qty(p.azioni) },
        { label: 'Prezzo medio', num: true, value: p => money(p.prezzoMedio, cur) },
        { label: 'Live', num: true, value: p => h('span', { class: p.inDiretta ? '' : 'muted', text: money(p.live, cur) }) },
        { label: 'Oggi', num: true, value: p => (typeof p.variazioneOggi === 'number' ? h('span', { class: tone(p.variazioneOggi), text: pctSigned(p.variazioneOggi, 2) }) : '—') },
        { label: 'Valore', num: true, value: p => money(p.valore, cur) },
        { label: 'Guadagno', num: true, value: p => h('span', { class: tone(p.pnl), text: pctSigned(p.pnl, 1) }) },
      ], rows, { emptyText: 'Nessuna posizione: il bot è tutto in liquidità.' }));
    } else {
      out.push(h('div', { class: 'empty', text: `Nessuna simulazione per ${m.nome}: avviala in Impostazioni simulazioni (modalità SIMULAZIONE).` }));
    }
    if (sig) {
      out.push(h('h4', { class: 'sub-title', text: 'Ordini del modello per la prossima apertura' }), sig.ordini?.length ? table([
        { label: 'Azione', value: o => h('span', { class: o.lato === 'COMPRA' ? 'gain' : 'loss', text: o.lato }) },
        { label: 'Titolo', value: o => o.titolo },
        { label: 'Peso obiettivo', num: true, value: o => pct(o.pesoObiettivo, 1) },
        { label: 'Importo', num: true, value: o => money(o.valore, cur) },
        { label: 'Motivo', value: o => o.motivo + (o.rinviato ? ' (rinviato)' : '') },
      ], sig.ordini) : h('div', { class: 'hint', text: `Nessun ordine alla prossima apertura: prossimo ribilanciamento tra circa ${sig.prossimoRibilanciamento} sedute.` }));
    }
    out.push(h('div', { class: 'form-actions' },
      h('a', { class: 'btn btn-ghost', attrs: { href: '#/segnali' }, on: { click: () => setMarket(m.file) }, text: 'Segnali e stime' }),
      h('a', { class: 'btn btn-ghost', attrs: { href: '#/pannello' }, on: { click: () => setMarket(m.file) }, text: 'Paper trading' }),
      h('a', { class: 'btn btn-ghost', attrs: { href: '#/laboratorio' }, on: { click: () => setMarket(m.file) }, text: 'Backtest' })));
    return out;
  }, { signal });
  return box;
}

export async function mount(root, { signal } = {}) {
  const stocks = marketList().filter(m => !isCrypto(m));
  // il mercato in alto segue la pagina: qui solo mercati azionari
  if (/crypto/i.test(market()) && stocks.length) { setMarket(stocks[0].file); return; }
  root.append(desc('Azioni: mercato USA e mercato europeo', [
    'Questa categoria raccoglie solo i mercati azionari: le azioni e gli ETF americani (in dollari) e quelli europei e italiani (in euro). Le crypto hanno una pagina a parte.',
    'Per ogni mercato vedi la fase del mercato, il conto del bot che impara rispetto all\'indice, le posizioni con i prezzi in diretta e gli ordini che il modello farebbe alla prossima apertura. I pulsanti in fondo aprono le pagine di dettaglio su quel mercato.',
  ], ['Regime: la fase del mercato stimata da trend, ampiezza e volatilità (RISK-ON rialzista, NEUTRALE, RISK-OFF difensivo, CRISI).',
    'Titoli in salita: quota dei titoli sopra la propria media di lungo periodo.',
    'I prezzi live arrivano da Yahoo Finance e possono avere qualche minuto di ritardo.']));
  for (const m of stocks) {
    const c = card(m.nome === 'USA' ? 'Mercato USA (dollari)' : `Mercato ${m.nome} (euro)`, { cls: 'market-card' });
    c.body.append(marketSummary(m, signal));
    root.append(c.el);
  }
  if (!stocks.length) root.append(h('div', { class: 'empty', text: 'Nessun mercato azionario configurato.' }));
}

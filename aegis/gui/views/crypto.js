// Crypto: pagina dedicata al mercato delle criptovalute (in euro): sentimento (Fear & Greed), prezzi live delle
// monete seguite, conto del bot che impara, posizioni e stime statistiche delle monete in portafoglio.
import { get, marketList, market, setMarket } from '../api.js';
import { h, card, table, loadInto } from '../ui.js';
import { num, pctSigned, tone, time } from '../format.js';
import { desc, estimatesView } from '../widgets.js';
import { marketSummary } from './azioni.js';

export const title = 'Crypto';

export async function mount(root, { signal } = {}) {
  const m = marketList().find(x => /crypto/i.test(x.file));
  if (!m) { root.append(h('div', { class: 'empty', text: 'Nessun mercato crypto configurato (manca aegis_crypto.toml).' })); return; }
  if (market() !== m.file) { setMarket(m.file); return; }
  root.append(desc('Crypto: solo criptovalute', [
    'Il mercato crypto è aperto sempre, anche nel fine settimana: AEGIS lo studia sui prezzi giornalieri in euro (il fine settimana viene unito al lunedì) e investe con quote frazionarie, con le tasse italiane sulle crypto (33%).',
    'Le crypto si muovono molto di più delle azioni: guadagni e cali del 50% in pochi mesi sono normali. Il bot riduce l\'esposizione quando il mercato gira al ribasso, ma non può evitare i crolli improvvisi.',
  ], ['Fear & Greed: un indice da 0 a 100 del sentimento del mercato crypto. Valori bassi (paura) sono spesso vicini ai minimi, valori alti (avidità) all\'euforia.',
    'Il conto reale per le crypto è Bitvavo: si collega in Impostazioni conti.']));

  const top = h('div', { class: 'two-col' });
  const fgCard = card('Sentimento del mercato');
  const fgBox = h('div');
  fgCard.body.append(fgBox);
  const quotesCard = card('Prezzi live delle monete seguite');
  const quotesBox = h('div');
  quotesCard.body.append(quotesBox);
  top.append(fgCard.el, quotesCard.el);
  const botCard = card('Il bot sulle crypto', { cls: 'market-card' });
  botCard.body.append(marketSummary(m, signal));
  const estCard = card('Stime delle monete in portafoglio');
  const estBox = h('div');
  estCard.body.append(estBox);
  root.append(top, botCard.el, estCard.el);

  loadInto(fgBox, () => get('/api/mercatolive', { quiet: true, signal, timeoutMs: 60000 }), d => {
    const fg = d.fearGreed;
    const ref = (d.indici ?? []).filter(r => /BTC|ETH/.test(r.simbolo));
    const step = fg ? Math.max(0, Math.min(100, Math.round(fg.valore / 10) * 10)) : 0;
    return [
      fg ? h('div', null, h('div', { class: 'kpi-value', text: `${num(fg.valore, 0)} / 100` }), h('div', { class: 'kpi-sub', text: fg.etichetta }),
        h('div', { class: 'fg-bar' }, h('span', { class: `fg-knob p${step}` }))) : h('div', { class: 'empty', text: 'Fear & Greed non disponibile.' }),
      table([
        { label: 'Moneta', value: r => r.nome },
        { label: 'Prezzo', num: true, value: r => (typeof r.prezzo === 'number' ? `${num(r.prezzo, 2)} ${r.valuta ?? ''}` : '—') },
        { label: '24 ore', num: true, value: r => (typeof r.variazione === 'number' ? h('span', { class: tone(r.variazione), text: pctSigned(r.variazione, 2) }) : '—') },
      ], ref),
      h('div', { class: 'hint', text: 'Fonte: alternative.me (Fear & Greed) e Yahoo Finance.' }),
    ];
  }, { signal });

  loadInto(quotesBox, () => get(`/api/quotazioni?m=${encodeURIComponent(m.file)}`, { quiet: true, signal, timeoutMs: 60000 }), d => [
    table([
      { label: 'Moneta', value: r => r.simbolo.replace('-USD', '').replace('-EUR', '') },
      { label: 'Prezzo', num: true, value: r => (typeof r.prezzo === 'number' ? `${num(r.prezzo, r.prezzo < 1 ? 4 : 2)} ${r.valuta ?? ''}` : '—') },
      { label: '24 ore', num: true, value: r => (typeof r.variazione === 'number' ? h('span', { class: tone(r.variazione), text: pctSigned(r.variazione, 2) }) : '—') },
    ], [...d.quotazioni].sort((a, b) => (b.variazione ?? -9) - (a.variazione ?? -9)), { emptyText: 'Prezzi non disponibili.' }),
    h('div', { class: 'hint', text: `Aggiornati alle ${time(d.ora * 1000)}. I prezzi delle monete sono quotati in dollari su Yahoo; il bot li converte in euro.` }),
  ], { signal });

  loadInto(estBox, () => get(`/api/stime?m=${encodeURIComponent(m.file)}`, { quiet: true, signal, timeoutMs: 120000 }), d => estimatesView(d, signal), { signal });
}

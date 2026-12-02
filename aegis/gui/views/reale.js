// Conto reale: il conto vero (Alpaca o Bitvavo) copia il portafoglio del bot che impara.
// Il bot PROPONE gli ordini; partono solo quelli che approvi qui. Le chiavi API restano su questo PC, cifrate.
import { get, post, withMarket, market, marketName } from '../api.js';
import { h, card, loadInto, table, field, textInput, select, btn, openModal, confirmModal, toast } from '../ui.js';
import { num, dateTime, pct } from '../format.js';
import { money } from '../console.js';

export const title = 'Conto reale';

const LINKS = { alpaca_paper: 'https://app.alpaca.markets/paper/dashboard/overview', alpaca_live: 'https://app.alpaca.markets', bitvavo: 'https://account.bitvavo.com/user/api', ibkr: 'https://www.interactivebrokers.com/campus/ibkr-api-page/cpapi-v1/' };

export async function mount(root, { signal } = {}) {
  const box = h('div');
  root.append(box);
  const load = () => loadInto(box, () => get(withMarket('/api/reale'), { signal, timeoutMs: 60000 }), d => render(d), { signal });

  function render(d) {
    if (!d.brokers.length) {
      return h('section', { class: 'card big-empty' }, h('h2', { text: `Nessun conto reale collegabile per ${marketName()}` }),
        h('p', { text: 'Il conto reale è disponibile per USA (Alpaca), Europa (Interactive Brokers) e Crypto (Bitvavo).' }));
    }
    const out = [];
    const b = d.brokers.find(x => x.id === d.broker) ?? d.brokers[0];
    const cur = b.valuta;

    // ---- banner di stato ----
    out.push(h('div', { class: `banner ${d.attivo ? (d.soldiVeri ? 'banner-danger' : 'banner-warn') : 'banner-info'}` },
      h('span', { text: d.attivo
        ? (d.soldiVeri ? `MODALITÀ REALE ATTIVA su ${b.nome}: gli ordini che approvi usano soldi veri.` : `Modalità reale attiva sul conto di prova ${b.nome}: nessun soldo vero.`)
        : 'Modalità reale disattivata: il bot lavora solo in simulazione. Nessun ordine può essere inviato.' })));

    // ---- collegamento ----
    const conn = card('Collegamento al conto');
    const brokerSel = select(d.brokers.map(x => ({ value: x.id, label: `${x.nome}${x.haChiavi ? ' ✓' : ''}` })), b.id);
    const budget = textInput({ value: d.budget ? String(d.budget) : '', placeholder: 'tutto il conto', inputmode: 'decimal' });
    const keyIn = textInput({ type: 'password', placeholder: 'API key', autocomplete: 'off' });
    const secIn = textInput({ type: 'password', placeholder: 'API secret', autocomplete: 'off' });
    // Element.append scriverebbe "null" per i blocchi assenti: si passano solo quelli presenti
    conn.body.append(...[
      h('div', { class: 'form-grid' }, field('Conto', brokerSel), field(`Budget massimo per il bot (${cur})`, budget, 'Il bot non userà mai più di questo importo sul conto.')),
      h('div', { class: 'form-actions' }, btn('Salva impostazioni', async () => {
        const v = budget.value.trim() ? Number(budget.value.trim().replace(/\./g, '').replace(',', '.')) : 0;
        if (!(v >= 0)) { toast('Budget non valido.', 'warn'); return; }
        try { await post('/api/reale/impostazioni', { m: market(), broker: brokerSel.value, budget: v }); toast('Impostazioni salvate.', 'success'); load(); } catch { /* errore mostrato */ }
      }, 'btn-ghost')),
      b.id === 'ibkr' ? ibkrSteps() : null,
      b.id === 'ibkr' ? null : h('h4', { class: 'sub-title', text: `Chiavi API di ${b.nome}` }),
      b.id === 'ibkr' ? null : h('p', { class: 'muted' }, b.haChiavi ? 'Chiavi inserite: sono salvate solo su questo PC, cifrate con la protezione di Windows. ' : 'Crea le chiavi nel sito del broker (permessi: lettura e trading, MAI prelievo) e incollale qui. ',
        h('a', { attrs: { href: LINKS[b.id], target: '_blank', rel: 'noopener' }, text: 'Apri il sito del broker' })),
      b.id === 'ibkr' ? null : h('div', { class: 'form-grid' }, field('API key', keyIn), field('API secret', secIn)),
      b.id === 'ibkr' ? h('div', { class: 'form-actions' }, btn('Prova il collegamento', () => load(), 'btn-primary')) : h('div', { class: 'form-actions' },
        btn(b.haChiavi ? 'Sostituisci e prova' : 'Salva e prova', async () => {
          try {
            const r = await post('/api/reale/chiavi', { broker: b.id, chiave: keyIn.value, segreto: secIn.value }, { timeoutMs: 60000 });
            keyIn.value = ''; secIn.value = '';
            toast(r.ok ? `Collegato: valore del conto ${money(r.valore, r.valuta)}.` : `Chiavi salvate ma il broker risponde: ${r.errore}`, r.ok ? 'success' : 'error');
            load();
          } catch { /* errore mostrato */ }
        }, 'btn-primary'),
        b.haChiavi ? btn('Elimina le chiavi', async () => {
          if (!(await confirmModal({ title: 'Eliminare le chiavi?', text: 'AEGIS non potrà più leggere il conto né inviare ordini finché non le reinserisci.', confirmLabel: 'Elimina', danger: true }))) return;
          try { await post('/api/reale/chiavi/elimina', { broker: b.id }); load(); } catch { /* errore mostrato */ }
        }, 'btn-ghost') : null)].filter(Boolean));

    function ibkrSteps() {
      return h('div', null,
        h('h4', { class: 'sub-title', text: 'Collegamento a Interactive Brokers (senza chiavi API)' }),
        h('ol', { class: 'plain-list' },
          h('li', null, 'Scarica il ', h('a', { attrs: { href: LINKS.ibkr, target: '_blank', rel: 'noopener' }, text: 'Client Portal Gateway' }), " di Interactive Brokers (serve Java) e scompattalo."),
          h('li', { text: 'Avvialo: nella sua cartella esegui  bin\\run.bat root\\conf.yaml' }),
          h('li', { text: "Apri https://localhost:5000 nel browser ed esegui l'accesso: con il nome utente del conto PAPER provi senza soldi veri, con quello reale usi il conto vero." }),
          h('li', { text: "Torna qui e premi «Prova il collegamento». Il Gateway deve restare aperto mentre AEGIS lavora; se la sessione scade, ripeti l'accesso." })),
        h('p', { class: 'hint', text: "Sulle azioni europee gli ordini sono in azioni intere e partono solo sopra i 100 € (le commissioni minime di IBKR renderebbero sconvenienti gli ordini più piccoli). I prezzi in franchi o sterline sono convertiti in euro." }));
    }
    out.push(conn.el);

    // ---- stato del conto ----
    const acct = card('Il conto vero');
    if (!d.conto) acct.body.append(h('div', { class: 'empty', text: 'Inserisci le chiavi per vedere il conto.' }));
    else if (!d.conto.ok) acct.body.append(h('div', { class: 'error-box', text: d.conto.errore }));
    else {
      acct.body.append(h('div', { class: 'grid-kpi' },
        h('div', { class: 'kpi' }, h('div', { class: 'kpi-label', text: 'Valore del conto' }), h('div', { class: 'kpi-value', text: money(d.conto.valore, d.conto.valuta) }), h('div', { class: 'kpi-sub', text: d.conto.stato })),
        h('div', { class: 'kpi' }, h('div', { class: 'kpi-label', text: 'Liquidità' }), h('div', { class: 'kpi-value', text: money(d.conto.liquidita, d.conto.valuta) })),
        h('div', { class: 'kpi' }, h('div', { class: 'kpi-label', text: 'Mercato' }), h('div', { class: 'kpi-value', text: d.conto.mercatoAperto === false ? 'chiuso' : 'aperto' }), h('div', { class: 'kpi-sub', text: d.conto.mercatoAperto === false ? 'gli ordini partono alla prossima apertura' : '' }))),
        table([
          { label: 'Titolo', value: p => p.titolo }, { label: 'Quantità', num: true, value: p => num(p.quantita, p.quantita < 10 ? 6 : 2) },
          { label: 'Prezzo', num: true, value: p => money(p.prezzo, d.conto.valuta) }, { label: 'Valore', num: true, value: p => money(p.valore, d.conto.valuta) },
        ], d.conto.posizioni, { emptyText: 'Nessuna posizione sul conto.' }));
    }
    out.push(acct.el);

    // ---- modalita' ----
    const mode = card('Modalità');
    mode.body.append(h('p', { class: 'muted', text: d.soldiVeri
      ? 'Con la modalità reale attiva il bot, dopo ogni ciclo, prepara gli ordini per allineare il conto vero al suo portafoglio. Nessun ordine parte senza la tua approvazione qui sotto.'
      : 'Conto di prova: puoi provare tutto il percorso (ordini, esecuzioni, posizioni) senza soldi veri. È il passo consigliato prima del conto reale.' }),
      h('div', { class: 'form-actions' },
        d.attivo
          ? btn('Disattiva la modalità reale', async () => { try { await post('/api/reale/modalita', { m: market(), attivo: false }); load(); } catch { /* errore mostrato */ } }, 'btn-ghost')
          : btn(d.soldiVeri ? 'Attiva la modalità REALE (soldi veri)' : 'Attiva sul conto di prova', async () => {
            let conferma = '';
            if (d.soldiVeri) {
              const r = await openModal({
                title: 'Attivare la modalità REALE?', text: `Gli ordini che approverai su ${b.nome} useranno soldi veri, fino al budget impostato. Puoi perdere denaro: i risultati passati e simulati non garantiscono quelli futuri. Scrivi ATTIVA per confermare.`,
                fields: [{ name: 'conferma', label: 'Scrivi ATTIVA', autocomplete: 'off' }],
                validate: v => (v.conferma !== 'ATTIVA' ? 'Scrivi ATTIVA in maiuscolo.' : null),
                actions: [{ id: 'cancel', label: 'Annulla', kind: 'ghost', cancel: true }, { id: 'ok', label: 'Attiva', kind: 'danger' }],
              });
              if (!r) return;
              conferma = r.values.conferma;
            }
            try { await post('/api/reale/modalita', { m: market(), attivo: true, conferma }); toast('Modalità reale attivata.', 'warn'); load(); } catch { /* errore mostrato */ }
          }, d.soldiVeri ? 'btn-danger' : 'btn-primary'),
        btn('Kill-Switch del conto', async () => {
          if (!(await confirmModal({ title: 'Kill-Switch del conto reale', text: 'Disattiva la modalità reale, annulla tutti gli ordini aperti presso il broker e cancella le proposte. Le posizioni restano come sono.', confirmLabel: 'Ferma tutto', danger: true }))) return;
          try { const r = await post('/api/reale/kill', { m: market() }); toast(r.messaggio, 'warn'); load(); } catch { /* errore mostrato */ }
        }, 'btn-danger')));
    out.push(mode.el);

    // ---- ordini da approvare ----
    const prop = card(`Ordini da approvare (${d.proposte.length})`, { actions: [btn('Calcola gli ordini', async () => {
      try { const r = await post('/api/reale/proponi', { m: market() }, { timeoutMs: 90000 }); toast(r.proposte ? `${r.proposte} ordini proposti.` : 'Il conto è già allineato al bot.', 'info'); load(); } catch { /* errore mostrato */ }
    }, 'btn-ghost')] });
    if (!d.simulazione) prop.body.append(h('div', { class: 'empty', text: 'Avvia prima la simulazione che impara per questo mercato: il conto reale ne copia il portafoglio.' }));
    const checks = new Map();
    prop.body.append(table([
      { label: '', value: o => { const c = h('input', { attrs: { type: 'checkbox' } }); c.checked = o.lato === 'COMPRA' || o.lato === 'VENDI'; c.disabled = !(o.lato === 'COMPRA' || o.lato === 'VENDI'); checks.set(o.id, c); return c; } },
      { label: 'Azione', value: o => h('span', { class: o.lato === 'COMPRA' ? 'gain' : o.lato === 'VENDI' ? 'loss' : 'warn', text: o.lato }) },
      { label: 'Titolo', value: o => o.titolo },
      { label: 'Importo', num: true, value: o => money(o.importo, cur) },
      { label: 'Quantità', num: true, value: o => num(o.quantita, o.quantita < 10 ? 6 : 2) },
      { label: 'Prezzo', num: true, value: o => (o.prezzo ? money(o.prezzo, cur) : '—') },
      { label: 'Peso obiettivo', num: true, value: o => pct(o.peso_obiettivo, 1) },
      { label: 'Motivo', value: o => o.motivo },
    ], d.proposte, { emptyText: 'Nessun ordine in attesa.' }));
    const selected = () => [...checks].filter(([, c]) => c.checked && !c.disabled).map(([id]) => id);
    if (d.proposte.length) {
      prop.body.append(h('div', { class: 'form-actions' },
        btn('Approva e invia i selezionati', async () => {
          const ids = selected();
          if (!ids.length) { toast('Nessun ordine selezionato.', 'warn'); return; }
          const tot = d.proposte.filter(o => ids.includes(o.id)).reduce((a, o) => a + o.importo, 0);
          if (!(await confirmModal({ title: d.soldiVeri ? 'Inviare ordini con SOLDI VERI?' : 'Inviare gli ordini al conto di prova?', text: `${ids.length} ordini a mercato su ${b.nome}, per circa ${money(tot, cur)} in totale. Il prezzo finale può differire da quello mostrato.`, confirmLabel: 'Invia', danger: d.soldiVeri }))) return;
          try {
            const r = await post('/api/reale/approva', { m: market(), ids }, { timeoutMs: 120000 });
            toast(`${r.inviati} ordini inviati${r.errori.length ? `, ${r.errori.length} errori: ${r.errori.join('; ')}` : ''}.`, r.errori.length ? 'error' : 'success');
            load();
          } catch { /* errore mostrato */ }
        }, d.soldiVeri ? 'btn-danger' : 'btn-primary'),
        btn('Rifiuta i selezionati', async () => { try { await post('/api/reale/rifiuta', { m: market(), ids: selected() }); load(); } catch { /* errore mostrato */ } }, 'btn-ghost')));
    }
    out.push(prop.el);

    const hist = card('Storico degli ordini inviati');
    hist.body.append(table([
      { label: 'Quando', value: r => dateTime(r.t * 1000) }, { label: 'Conto', value: r => r.broker },
      { label: 'Azione', value: r => r.lato }, { label: 'Titolo', value: r => r.titolo },
      { label: 'Importo', num: true, value: r => money(r.importo, cur) },
      { label: 'Esito', value: r => h('span', { class: r.esito === 'INVIATO' ? 'gain' : 'loss', text: r.esito }) }, { label: 'Dettaglio', value: r => r.dettaglio },
    ], d.storico, { emptyText: 'Nessun ordine inviato.' }));
    out.push(hist.el, h('div', { class: 'hint', text: "AEGIS è uno strumento di analisi statistica, non consulenza finanziaria. Gli ordini sono a mercato: il prezzo eseguito può differire da quello mostrato. Inizia con il conto di prova e con un budget piccolo." }));
    return out;
  }

  await load();
}

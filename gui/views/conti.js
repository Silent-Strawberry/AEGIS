// Impostazioni conti: tutti i conti reali, divisi per mercato (USA: Alpaca, Europa: Interactive Brokers, Crypto:
// Bitvavo), con le spiegazioni. Il conto vero copia il portafoglio del bot che impara: il bot PROPONE gli ordini
// e partono solo quelli che approvi, e solo in modalita' REALE. Le chiavi API restano su questo PC, cifrate.
import { get, post, marketList, market, isReal } from '../api.js';
import { h, card, loadInto, table, field, textInput, select, btn, openModal, confirmModal, toast, tabs } from '../ui.js';
import { num, dateTime, pct, pctSigned, parseNumber, inputNumber } from '../format.js';
import { money } from '../console.js';
import { desc, downloadCsv } from '../widgets.js';

export const title = 'Impostazioni conti';

const LINKS = { alpaca_paper: 'https://app.alpaca.markets/paper/dashboard/overview', alpaca_live: 'https://app.alpaca.markets', bitvavo: 'https://account.bitvavo.com/user/api', ibkr: 'https://www.interactivebrokers.com/campus/ibkr-api-page/cpapi-v1/' };

const BROKER_TEXT = {
  alpaca_paper: ['Alpaca paper è il conto di prova di Alpaca: soldi finti, prezzi e ordini veri del mercato americano. È il modo più sicuro per provare tutto il percorso (proposte, approvazione, esecuzione, posizioni) prima di usare soldi veri.',
    'Le chiavi del conto paper si creano nella dashboard paper di Alpaca (Generate API keys) e sono diverse da quelle del conto reale.'],
  alpaca_live: ['Alpaca reale: broker americano online per azioni ed ETF USA, con quote frazionarie e API pensate per i programmi automatici. Gli importi sono in dollari.',
    'Serve un conto Alpaca verificato e finanziato. Crea le chiavi API del conto reale (non quelle paper) e incollale qui sotto.'],
  ibkr: ['Interactive Brokers dà accesso alle borse europee (Milano, Xetra, Euronext, Svizzera e altre). Non usa chiavi API: AEGIS parla con il Client Portal Gateway, un piccolo programma di IBKR che gira sul tuo PC dopo che hai fatto tu l\'accesso.',
    'IBKR ha commissioni minime per ordine: per questo AEGIS propone solo ordini sopra i 100 € e in azioni intere. I titoli in franchi o sterline sono convertiti in euro.'],
  bitvavo: ['Bitvavo è un exchange europeo di criptovalute in euro. AEGIS legge saldo e prezzi e invia ordini a mercato in euro sulle coppie …-EUR.',
    'Crea una chiave API dalle impostazioni del tuo account Bitvavo con i permessi "Visualizza" e "Fai trading". Non dare mai il permesso di prelievo.'],
};
const MARKET_TEXT = {
  usa: 'Azioni ed ETF americani in dollari. Conto consigliato per iniziare: Alpaca paper (soldi finti), poi Alpaca reale.',
  europa: 'Azioni ed ETF europei e italiani in euro, tramite Interactive Brokers. Puoi provare con il conto paper di IBKR facendo l\'accesso al Gateway con l\'utente paper.',
  crypto: 'Criptovalute in euro su Bitvavo. Le crypto sono molto volatili: usa un budget piccolo.',
};
const keyOf = file => (/crypto/i.test(file) ? 'crypto' : /europa/i.test(file) ? 'europa' : 'usa');

export async function mount(root, { signal } = {}) {
  const real = isReal();
  root.append(desc('Impostazioni conti: collega i tuoi conti reali', [
    'Qui colleghi un conto vero per ogni mercato. Il conto copia il portafoglio del bot che impara: dopo ogni ciclo AEGIS calcola gli ordini che servono per allineare il conto al bot e te li PROPONE. Un ordine parte solo se lo approvi tu, e solo con l\'interruttore in alto su REALE.',
    real ? 'Sei in modalità REALE: gli ordini approvati partono davvero.' : 'Sei in modalità SIMULAZIONE: puoi collegare i conti e vedere le proposte, ma nessun ordine può essere inviato finché non passi a REALE.',
  ], [
    'Passi consigliati: 1) collega il conto di prova (paper), 2) imposta budget e limiti, 3) attiva il conto, 4) passa a REALE e approva i primi ordini, 5) solo dopo qualche settimana passa al conto con soldi veri.',
    'Budget massimo: AEGIS non userà mai più di questo importo sul conto; i titoli che non fanno parte del mercato del bot non vengono mai toccati.',
    'Le chiavi API sono cifrate con la protezione dati di Windows e restano solo su questo PC (non finiscono nel repository né in nessun file del progetto).',
    'Tasse: con un broker estero di norma sei in regime dichiarativo (dichiari tu plusvalenze e conti esteri): verifica con un commercialista.',
  ]));

  const files = marketList();
  let active = files.some(m => m.file === market()) ? market() : files[0]?.file;
  const body = h('div');
  root.append(tabs(files.map(m => ({ id: m.file, label: `${m.nome.toUpperCase()}` })), active, id => { active = id; show(); }), body);
  const show = () => {
    const m = files.find(x => x.file === active);
    if (!m) {
      body.replaceChildren(h('div', { class: 'empty', text: 'Nessun mercato configurato.' }));
      return;
    }
    body.replaceChildren(h('div', { class: 'hint', text: MARKET_TEXT[keyOf(active)] ?? '' }), marketAccounts(m));
  };

  function marketAccounts(m) {
    const box = h('div');
    const file = m.file;
    const load = () => loadInto(box, () => get(`/api/reale?m=${encodeURIComponent(file)}`, { signal, timeoutMs: 60000 }), d => render(d), { signal });

    function render(d) {
      if (!d.brokers.length) {
        return h('section', { class: 'card big-empty' }, h('h2', { text: `Nessun conto reale collegabile per ${m.nome}` }),
          h('p', { text: 'Il conto reale è disponibile per USA (Alpaca), Europa (Interactive Brokers) e Crypto (Bitvavo).' }));
      }
      const out = [];
      const b = d.brokers.find(x => x.id === d.broker) ?? d.brokers[0];
      const cur = b.valuta;

      out.push(h('div', { class: `banner ${d.attivo ? (d.soldiVeri ? 'banner-danger' : 'banner-warn') : 'banner-info'}` },
        h('span', { text: d.attivo
          ? (d.soldiVeri ? `Conto ${b.nome} ATTIVO con soldi veri${real ? '' : ' (nessun ordine finché sei in SIMULAZIONE)'}.` : `Conto di prova ${b.nome} attivo: nessun soldo vero.`)
          : `Conto di ${m.nome} non attivo: il bot non prepara ordini per questo mercato.` })));

      if (d.notaCalendario) {
        out.push(h('div', { class: `hint ${d.giornoFestivo ? 'warn' : ''}`, text: `Calendario: ${d.notaCalendario}.` }));
      }

      // ---- pre-flight self-test ----
      const pfBox = h('div');
      const pf = card('Diagnostica pre-trading (Self-Test)', {
        actions: [
          btn('Esegui controllo pre-trading', async () => {
            try {
              const r = await get(`/api/reale/salute?m=${encodeURIComponent(file)}`, { signal });
              const cls = s => (s === 'ok' ? 'gain' : s === 'warn' ? 'warn' : 'loss');
              pfBox.replaceChildren(table([
                { label: 'Controllo', value: x => x.nome },
                { label: 'Esito', value: x => h('span', { class: cls(x.stato), text: x.stato.toUpperCase() }) },
                { label: 'Dettaglio', value: x => x.dettaglio },
              ], r.controlli ?? []));
              toast(r.ok ? `Controllo superato (${r.avvisi} avvisi).` : `Trovati ${r.errori} problemi bloccanti.`, r.ok ? 'success' : 'error');
            } catch { /* errore mostrato */ }
          }, 'btn-ghost'),
          btn('Test notifiche', async () => {
            try {
              const r = await post('/api/notifiche/test', { m: file });
              toast(r.messaggio, 'success');
            } catch { /* errore mostrato */ }
          }, 'btn-ghost'),
        ],
      });
      pfBox.append(h('div', { class: 'hint', text: 'Verifica in 1 clic: modalità, calendario seduta, freschezza dati (Stale Guard), chiavi/Gateway, limiti di rischio e notifiche.' }));
      pf.body.append(pfBox);
      out.push(pf.el);

      // ---- collegamento ----
      const isConnected = Boolean(d.conto?.ok);
      const hasConnError = Boolean(d.conto && !d.conto.ok);
      const connPill = isConnected
        ? h('span', { class: 'pill pill-run' }, h('span', { class: 'dot gain' }), 'COLLEGATO')
        : hasConnError
          ? h('span', { class: 'pill pill-conn-err' }, h('span', { class: 'dot loss' }), 'NON COLLEGATO (errore)')
          : h('span', { class: 'pill' }, h('span', { class: 'dot muted' }), 'NON COLLEGATO');
      const connBanner = isConnected
        ? h('div', { class: 'banner banner-ok' }, h('span', {
          text: `Conto collegato a ${b.nome} · Valore ${money(d.conto.valore, d.conto.valuta)} · Liquidità ${money(d.conto.liquidita, d.conto.valuta)}${d.conto.stato ? ` · Stato: ${d.conto.stato}` : ''}`,
        }))
        : hasConnError
          ? h('div', { class: `banner ${b.id === 'ibkr' ? 'banner-warn' : 'banner-danger'}` }, h('span', {
            text: `Conto NON collegato (${b.nome}): ${d.conto.errore}`,
          }))
          : h('div', { class: 'banner banner-info' }, h('span', {
            text: `Conto NON collegato: ${b.id === 'ibkr' ? 'avvia il Client Portal Gateway ed esegui l\'accesso su https://localhost:5000.' : 'inserisci API key e API secret qui sotto e premi «Salva e prova».'}`,
          }));
      const conn = card(`Collegamento · ${m.nome}`, { cls: 'broker-card', actions: [connPill] });
      const brokerSel = select(d.brokers.map(x => {
        const suffix = x.id === b.id
          ? (isConnected ? ' — collegato ✓' : hasConnError ? ' — errore ✖' : ' — non collegato')
          : (x.haChiavi ? ' (chiavi salvate)' : ' (non collegato)');
        return { value: x.id, label: `${x.nome}${suffix}` };
      }), b.id);
      brokerSel.addEventListener('change', async () => {
        try { await post('/api/reale/impostazioni', { m: file, broker: brokerSel.value, budget: d.budget ?? 0 }); load(); } catch { /* errore mostrato */ }
      });
      const keyIn = textInput({ type: 'password', placeholder: 'API key', autocomplete: 'off' });
      const secIn = textInput({ type: 'password', placeholder: 'API secret', autocomplete: 'off' });
      conn.body.append(...[
        connBanner,
        field('Conto', brokerSel, 'Cambiando conto la modalità reale di questo mercato va riattivata.'),
        h('div', { class: 'desc' }, (BROKER_TEXT[b.id] ?? []).map(t => h('p', { text: t }))),
        b.id === 'ibkr' ? ibkrSteps() : h('h4', { class: 'sub-title', text: `Chiavi API di ${b.nome}` }),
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
          b.haChiavi ? btn('Verifica collegamento', () => load(), 'btn-ghost') : null,
          b.haChiavi ? btn('Elimina le chiavi', async () => {
            if (!(await confirmModal({ title: 'Eliminare le chiavi?', text: 'AEGIS non potrà più leggere il conto né inviare ordini finché non le reinserisci.', confirmLabel: 'Elimina', danger: true }))) return;
            try { await post('/api/reale/chiavi/elimina', { broker: b.id }); load(); } catch { /* errore mostrato */ }
          }, 'btn-ghost') : null)].filter(Boolean));

      function ibkrSteps() {
        return h('div', null,
          h('h4', { class: 'sub-title', text: 'Collegamento a Interactive Brokers (senza chiavi API)' }),
          h('ol', { class: 'steps' },
            h('li', null, 'Scarica il ', h('a', { attrs: { href: LINKS.ibkr, target: '_blank', rel: 'noopener' }, text: 'Client Portal Gateway' }), ' di Interactive Brokers (serve Java) e scompattalo.'),
            h('li', { text: 'Avvialo: nella sua cartella esegui  bin\\run.bat root\\conf.yaml' }),
            h('li', { text: "Apri https://localhost:5000 nel browser ed esegui l'accesso: con il nome utente del conto PAPER provi senza soldi veri, con quello reale usi il conto vero." }),
            h('li', { text: "Torna qui e premi «Prova il collegamento». Il Gateway deve restare aperto mentre AEGIS lavora; se la sessione scade, ripeti l'accesso." })));
      }
      out.push(conn.el);

      // ---- budget e limiti ----
      const lim = card('Budget, limiti di rischio ed esecuzione');
      const budget = textInput({ value: d.budget ? inputNumber(d.budget, 2) : '', placeholder: 'tutto il conto', inputmode: 'decimal' });
      const maxOrd = textInput({ value: d.maxOrdine ? inputNumber(d.maxOrdine, 2) : '', placeholder: 'nessun limite', inputmode: 'decimal' });
      const maxDay = textInput({ value: d.maxOrdiniGiorno ? String(d.maxOrdiniGiorno) : '', placeholder: 'nessun limite', inputmode: 'numeric' });
      const collar = textInput({ value: d.limitCollarBps ? inputNumber(d.limitCollarBps, 2) : '', placeholder: '0 = mercato (es. 35 = ±0,35%)', inputmode: 'decimal' });
      const dupWin = textInput({ value: d.duplicateWindowSec !== undefined ? String(d.duplicateWindowSec) : '300', placeholder: '300s (0 = spento)', inputmode: 'numeric' });
      const fatFinger = textInput({ value: d.maxPriceDevPct !== undefined ? inputNumber(Math.round(d.maxPriceDevPct * 1000) / 10, 2) : '8', placeholder: '8% (0 = spento)', inputmode: 'decimal' });
      const staleDays = textInput({ value: d.maxDataAgeDays !== undefined ? String(d.maxDataAgeDays) : '5', placeholder: '5 giorni (0 = spento)', inputmode: 'numeric' });
      const dailyLoss = textInput({ value: d.maxDailyLossPct !== undefined ? inputNumber(Math.round(d.maxDailyLossPct * 1000) / 10, 2) : '5', placeholder: '5% (0 = spento)', inputmode: 'decimal' });
      const n = el => { const t = el.value.trim(); if (!t) return 0; const v = parseNumber(t); return v === null ? Number.NaN : v; };
      lim.body.append(
        h('div', { class: 'form-grid' },
          field(`Budget massimo per il bot (${cur})`, budget, 'Il bot non userà mai più di questo importo sul conto.'),
          field(`Importo massimo per ordine (${cur})`, maxOrd, 'Gli ordini più grandi vengono rifiutati invece di partire.'),
          field('Ordini massimi al giorno', maxDay, 'Oltre questo numero gli ordini del giorno vengono rifiutati.'),
          field('Collar ordine Limit (punti base)', collar, '0 = ordine a mercato. Es. 35 = ordine Limit ±0,35% dal prezzo di riferimento (protegge dallo slippage).'),
          field('Anti-duplicato ordini (secondi)', dupWin, 'Blocca l\'invio duplicato dello stesso ordine entro N secondi (default 300s).'),
          field('Guardia Fat-Finger (deviazione max %)', fatFinger, 'Blocca una proposta se il prezzo broker diverge oltre ±X% dal riferimento (default 8%, 0 = spento).'),
          field('Stale Data Guard (età max dati, giorni)', staleDays, 'Blocca nuove proposte se l\'ultimo dato storico è più vecchio di N giorni (default 5g, 0 = spento).'),
          field('Circuit Breaker perdita giornaliera (%)', dailyLoss, 'Blocca nuovi acquisti se il conto perde oltre -X% nella giornata (default 5%, 0 = spento).')),
        h('div', { class: 'form-actions' }, btn('Salva i limiti', async () => {
          const v = { budget: n(budget), maxOrdine: n(maxOrd), maxOrdiniGiorno: n(maxDay), limitCollarBps: n(collar), duplicateWindowSec: n(dupWin), maxPriceDevPct: n(fatFinger) / 100, maxDataAgeDays: n(staleDays), maxDailyLossPct: n(dailyLoss) / 100 };
          if (![v.budget, v.maxOrdine, v.maxOrdiniGiorno, v.limitCollarBps, v.duplicateWindowSec, v.maxPriceDevPct, v.maxDataAgeDays, v.maxDailyLossPct].every(x => Number.isFinite(x) && x >= 0)) { toast('Valori non validi.', 'warn'); return; }
          try { await post('/api/impostazioni', { m: file, sezione: 'limiti', valori: v }); toast('Limiti salvati.', 'success'); load(); } catch { /* errore mostrato */ }
        }, 'btn-primary')));
      out.push(lim.el);

      // ---- stato del conto ----
      const acct = card('Il conto vero');
      if (!d.conto) acct.body.append(h('div', { class: 'empty', text: b.id === 'ibkr' ? 'Avvia il Gateway e premi «Prova il collegamento».' : 'Inserisci le chiavi per vedere il conto.' }));
      else if (!d.conto.ok && b.id === 'ibkr') {
        // Gateway spento o senza accesso: non è un errore di AEGIS, è il passo che manca
        acct.body.append(h('div', { class: 'banner banner-warn' }, h('span', { text: d.conto.errore })),
          h('p', { class: 'muted', text: 'Il resto della pagina (budget, limiti, attivazione e proposte) funziona anche senza Gateway: il conto vero si legge solo quando il Gateway è acceso e hai fatto l\'accesso. Segui i passi in «Collegamento» qui sopra.' }),
          h('div', { class: 'form-actions' }, btn('Prova il collegamento', () => load(), 'btn-primary')));
      } else if (!d.conto.ok) acct.body.append(h('div', { class: 'error-box', text: d.conto.errore }));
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

      // ---- riconciliazione portafoglio (reale vs modello) ----
      if (d.riconciliazione && Array.isArray(d.riconciliazione.voci)) {
        const rc = d.riconciliazione;
        const rec = card('Riconciliazione portafoglio (Reale vs Modello)');
        const stateCls = s => (s === 'OK' ? 'gain' : s === 'FUORI_UNIVERSO' ? 'muted' : s === 'DRIFT' ? 'warn' : 'loss');
        rec.body.append(
          h('div', { class: 'grid-kpi' },
            h('div', { class: 'kpi' }, h('div', { class: 'kpi-label', text: 'Capitale gestito' }), h('div', { class: 'kpi-value', text: money(rc.capitale_gestito, cur) })),
            h('div', { class: 'kpi' }, h('div', { class: 'kpi-label', text: 'Drift totale L1' }), h('div', { class: 'kpi-value', text: pct(rc.drift_totale_l1, 1) }), h('div', { class: 'kpi-sub', text: 'somma scostamenti pesi' })),
            h('div', { class: 'kpi' }, h('div', { class: 'kpi-label', text: 'Disallineamenti' }), h('div', { class: `kpi-value ${rc.disallineamenti ? 'warn' : 'gain'}`, text: String(rc.disallineamenti) }), h('div', { class: 'kpi-sub', text: 'posizioni da riallineare' }))),
          table([
            { label: 'Titolo', value: v => v.titolo },
            { label: 'Peso obiettivo', num: true, value: v => pct(v.peso_obiettivo, 1) },
            { label: 'Peso reale', num: true, value: v => pct(v.peso_reale, 1) },
            { label: 'Drift', num: true, value: v => h('span', { class: Math.abs(v.drift) > 0.02 ? 'warn' : 'muted', text: pct(v.drift, 1) }) },
            { label: 'Valore reale', num: true, value: v => money(v.valore_reale, cur) },
            { label: 'Stato', value: v => h('span', { class: stateCls(v.stato), text: v.stato }) },
          ], rc.voci, { emptyText: 'Nessuna posizione da riconciliare.' }));
        out.push(rec.el);
      }

      // ---- attivazione ----
      const mode = card('Attivazione del conto');
      mode.body.append(h('p', { class: 'muted', text: d.soldiVeri
        ? 'Con il conto attivo il bot, dopo ogni ciclo, prepara gli ordini per allineare il conto vero al suo portafoglio. Nessun ordine parte senza la tua approvazione qui sotto, e solo in modalità REALE.'
        : 'Conto di prova: puoi provare tutto il percorso (ordini, esecuzioni, posizioni) senza soldi veri. È il passo consigliato prima del conto reale.' }),
      h('div', { class: 'form-actions' },
        d.attivo
          ? btn('Disattiva il conto', async () => { try { await post('/api/reale/modalita', { m: file, attivo: false }); load(); } catch { /* errore mostrato */ } }, 'btn-ghost')
          : btn(d.soldiVeri ? 'Attiva il conto (SOLDI VERI)' : 'Attiva il conto di prova', async () => {
            let conferma = false;
            if (d.soldiVeri) {
              const r = await openModal({
                title: 'Sei sicuro?',
                text: `Vuoi attivare il conto con soldi veri su ${b.nome}? Gli ordini che approverai useranno soldi veri fino al budget impostato. I risultati passati e simulati non garantiscono quelli futuri.`,
                actions: [{ id: 'cancel', label: 'No', kind: 'ghost', cancel: true }, { id: 'ok', label: 'Sì', kind: 'danger' }],
              });
              if (!r) return;
              conferma = true;
            }
            try { await post('/api/reale/modalita', { m: file, attivo: true, conferma }); toast('Conto attivato.', 'warn'); load(); } catch { /* errore mostrato */ }
          }, d.soldiVeri ? 'btn-danger' : 'btn-primary'),
        btn('Kill-Switch del conto', async () => {
          if (!(await confirmModal({ title: 'Kill-Switch del conto reale', text: 'Disattiva il conto, annulla tutti gli ordini aperti presso il broker e cancella le proposte. Le posizioni restano come sono.', confirmLabel: 'Ferma tutto', danger: true }))) return;
          try { const r = await post('/api/reale/kill', { m: file }); toast(r.messaggio, 'warn'); load(); } catch { /* errore mostrato */ }
        }, 'btn-danger')));
      out.push(mode.el);

      // ---- ordini da approvare ----
      const prop = card(`Ordini da approvare (${d.proposte.length})`, { actions: [btn('Calcola gli ordini', async () => {
        try { const r = await post('/api/reale/proponi', { m: file }, { timeoutMs: 90000 }); toast(r.proposte ? `${r.proposte} ordini proposti.` : 'Il conto è già allineato al bot.', 'info'); load(); } catch { /* errore mostrato */ }
      }, 'btn-ghost')] });
      const radarBanner = h('div');
      prop.body.append(radarBanner);
      if (d.proposte.length) {
        Promise.all([
          get(`/api/news-radar?m=${encodeURIComponent(file)}`, { quiet: true, signal, timeoutMs: 25000 }).catch(() => null),
          get(`/api/earnings?m=${encodeURIComponent(file)}`, { quiet: true, signal, timeoutMs: 15000 }).catch(() => null),
        ]).then(([rd, er]) => {
          if (signal?.aborted) return;
          const propSyms = new Set(d.proposte.map(p => p.titolo));
          const hits = (rd?.spike ?? []).filter(sp => propSyms.has(sp.titolo) || sp.titolo === '^VIX' || sp.severita === 'CRITICA');
          const vetoes = (rd?.kairaVeti ?? []).filter(v => propSyms.has(v.symbol));
          const earnHits = (er?.earnings ?? []).filter(e => e.giorni <= 7 && propSyms.has(e.titolo));
          const banners = [];
          if (rd && (rd.tensione >= 50 || hits.length)) {
            const detail = hits.map(sp => `${sp.nome ?? sp.titolo} (${pctSigned(sp.variazioneOggi, 1)})`).join(', ');
            banners.push(h('div', { class: `banner ${rd.tensione >= 75 ? 'banner-danger' : 'banner-warn'}` },
              h('span', { text: `AI & Spike Shield (${rd.stato} · ${rd.tensione}/100): ${detail ? `${detail}. ` : ''}${rd.suggerimento}` })));
          }
          if (vetoes.length) {
            banners.push(h('div', { class: 'banner banner-danger' },
              h('span', { text: `VETO KAIRA AI attivo su proposte: ${vetoes.map(v => `${v.symbol} (${v.thesis || 'rischio grave'})`).join(' · ')}` })));
          }
          if (earnHits.length) {
            banners.push(h('div', { class: 'banner banner-warn' },
              h('span', { text: `Earnings Risk Radar (≤7g): ${earnHits.map(e => `${e.titolo} tra ${e.giorni}g (${e.data})`).join(', ')} — rischio gap overnight.` })));
          }
          radarBanner.replaceChildren(...banners);
        });
      }
      if (!d.simulazione) prop.body.append(h('div', { class: 'empty', text: 'Avvia prima la simulazione che impara per questo mercato: il conto reale ne copia il portafoglio.' }));
      if (d.proposte.length && d.riepilogoProposte) {
        const rp = d.riepilogoProposte;
        prop.body.append(h('div', { class: 'hint', text: `Riepilogo proposte: vendite ${money(rp.vendite, cur)} · acquisti ${money(rp.acquisti, cur)} · commissioni stimate ${money(rp.commissioniStimate, cur)}.` }));
      }
      const ttl = d.propostaTtlSec ?? 3600;
      const nowSec = Math.floor(Date.now() / 1000);
      const isExpired = o => o.creata > 0 && (nowSec - o.creata) > ttl;
      const checks = new Map();
      prop.body.append(table([
        { label: '', value: o => { const exp = isExpired(o); const c = h('input', { attrs: { type: 'checkbox', 'aria-label': `Seleziona ${o.titolo}` } }); c.checked = !exp && (o.lato === 'COMPRA' || o.lato === 'VENDI'); c.disabled = exp || !(o.lato === 'COMPRA' || o.lato === 'VENDI'); checks.set(o.id, c); return c; } },
        { label: 'Azione', value: o => h('span', { class: isExpired(o) ? 'muted' : o.lato === 'COMPRA' ? 'gain' : (o.lato === 'VENDI' || o.lato === 'FAT-FINGER' || o.lato === 'CIRCUIT-BREAKER') ? 'loss' : 'warn', text: o.lato }) },
        { label: 'Titolo', value: o => o.titolo },
        { label: 'Importo', num: true, value: o => money(o.importo, cur) },
        { label: 'Quantità', num: true, value: o => num(o.quantita, o.quantita < 10 ? 6 : 2) },
        { label: 'Prezzo', num: true, value: o => (o.prezzo ? money(o.prezzo, cur) : '—') },
        { label: 'Peso obiettivo', num: true, value: o => pct(o.peso_obiettivo, 1) },
        { label: 'Motivo', value: o => (isExpired(o) ? h('span', { class: 'loss', text: `SCADUTA (> ${Math.round(ttl / 60)} min) — rigenera le proposte` }) : o.motivo) },
      ], d.proposte, { emptyText: 'Nessun ordine in attesa.' }));
      const selected = () => [...checks].filter(([, c]) => c.checked && !c.disabled).map(([id]) => id);
      if (d.proposte.length) {
        const send = btn('Approva e invia i selezionati', async () => {
          const ids = selected();
          if (!ids.length) { toast('Nessun ordine selezionato.', 'warn'); return; }
          const tot = d.proposte.filter(o => ids.includes(o.id)).reduce((a, o) => a + o.importo, 0);
          const modeLabel = d.limitCollarBps > 0 ? `ordini Limit (collar ±${num(d.limitCollarBps / 100, 2)}%)` : 'ordini a mercato';
          if (!(await confirmModal({ title: d.soldiVeri ? 'Inviare ordini con SOLDI VERI?' : 'Inviare gli ordini al conto di prova?', text: `${ids.length} ${modeLabel} su ${b.nome}, per circa ${money(tot, cur)} in totale. Il prezzo finale può differire da quello mostrato.`, confirmLabel: 'Invia', danger: d.soldiVeri }))) return;
          try {
            const r = await post('/api/reale/approva', { m: file, ids }, { timeoutMs: 120000 });
            toast(`${r.inviati} ordini inviati${r.errori.length ? `, ${r.errori.length} non inviati: ${r.errori.join('; ')}` : ''}.`, r.errori.length ? 'error' : 'success');
            load();
          } catch { /* errore mostrato */ }
        }, d.soldiVeri ? 'btn-danger' : 'btn-primary');
        send.disabled = !real;
        prop.body.append(h('div', { class: 'form-actions' }, send,
          btn('Rifiuta i selezionati', async () => { try { await post('/api/reale/rifiuta', { m: file, ids: selected() }); load(); } catch { /* errore mostrato */ } }, 'btn-ghost')),
        ...(real ? [] : [h('div', { class: 'hint warn', text: 'Per inviare gli ordini passa a REALE con l\'interruttore in alto.' })]));
      }
      out.push(prop.el);

      const hist = card('Storico degli ordini inviati', {
        actions: d.storico?.length ? [btn('Esporta CSV', () => {
          downloadCsv(`ordini-reali-${m.nome.toLowerCase()}.csv`,
            ['Quando', 'Conto', 'Azione', 'Titolo', 'Importo', 'Quantita', 'Esito', 'Dettaglio'],
            d.storico.map(r => [new Date(r.t * 1000).toISOString(), r.broker, r.lato, r.titolo, r.importo, r.quantita, r.esito, r.dettaglio]));
        }, 'btn-ghost')] : undefined,
      });
      hist.body.append(table([
        { label: 'Quando', value: r => dateTime(r.t * 1000) }, { label: 'Conto', value: r => r.broker },
        { label: 'Azione', value: r => r.lato }, { label: 'Titolo', value: r => r.titolo },
        { label: 'Importo', num: true, value: r => money(r.importo, cur) },
        { label: 'Esito', value: r => h('span', { class: r.esito === 'INVIATO' ? 'gain' : 'loss', text: r.esito }) }, { label: 'Dettaglio', value: r => r.dettaglio },
      ], d.storico, { emptyText: 'Nessun ordine inviato.' }));
      const execHint = d.limitCollarBps > 0
        ? `Gli ordini sono Limit con collar ±${num(d.limitCollarBps / 100, 2)}% (possono restare ineseguiti se il prezzo corre oltre il limite).`
        : 'Gli ordini sono a mercato: il prezzo eseguito può differire da quello mostrato.';
      out.push(hist.el, h('div', { class: 'hint', text: `AEGIS è uno strumento di analisi statistica, non consulenza finanziaria. ${execHint} Inizia con il conto di prova e con un budget piccolo.` }));
      return out;
    }

    load();
    return box;
  }

  show();
}

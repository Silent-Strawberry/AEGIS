// Impostazioni conti: tutti i conti reali, divisi per mercato (USA: Alpaca, Europa: Interactive Brokers, Crypto:
// Bitvavo), con le spiegazioni. Il conto vero copia il portafoglio del bot che impara: il bot PROPONE gli ordini
// e partono solo quelli che approvi, e solo in modalita' REALE. Le chiavi API restano su questo PC, cifrate.
import { get, post, marketList, market, isReal } from '../api.js';
import { h, card, loadInto, table, field, textInput, select, checkbox, btn, openModal, confirmModal, toast, tabs } from '../ui.js';
import { num, dateTime, pct, pctSigned, parseNumber, inputNumber } from '../format.js';
import { money } from '../console.js';
import { desc, downloadCsv } from '../widgets.js';
import { promptVetoOverride } from '../kaira.js';

export const title = 'Impostazioni conti';

const LINKS = {
  alpaca_paper: 'https://app.alpaca.markets/paper/dashboard/overview',
  alpaca_live: 'https://app.alpaca.markets',
  trading212_demo_us: 'https://www.trading212.com',
  trading212_live_us: 'https://www.trading212.com',
  tradier_sandbox: 'https://developer.tradier.com/',
  tradier_live: 'https://dash.tradier.com/',
  ibkr_us: 'https://www.interactivebrokers.com/campus/ibkr-api-page/cpapi-v1/',
  ibkr: 'https://www.interactivebrokers.com/campus/ibkr-api-page/cpapi-v1/',
  trading212_demo: 'https://www.trading212.com',
  trading212_live: 'https://www.trading212.com',
  bitvavo: 'https://account.bitvavo.com/user/api',
  binance_testnet: 'https://testnet.binance.vision/',
  binance: 'https://www.binance.com/en/my/settings/api-management',
  kraken: 'https://pro.kraken.com/app/settings/api',
};

const BROKER_TEXT = {
  alpaca_paper: ['Alpaca paper è il conto di prova di Alpaca: soldi finti, prezzi e ordini veri del mercato americano. È il modo più sicuro per provare tutto il percorso prima di usare soldi veri.',
    'Le chiavi del conto paper si creano nella dashboard paper di Alpaca (Generate API keys) e sono diverse da quelle del conto reale.'],
  alpaca_live: ['Alpaca reale: broker americano online per azioni ed ETF USA, con quote frazionarie e API pensate per i programmi automatici. Gli importi sono in dollari.',
    'Serve un conto Alpaca verificato e finanziato. Crea le chiavi API del conto reale (non quelle paper) e incollale qui sotto.'],
  trading212_demo_us: ['Trading 212 Demo USA (Practice): conto di prova gratuito di Trading 212 su azioni ed ETF americani con ordini frazionari.',
    'Genera API Key e API Secret dalle impostazioni API del tuo account Trading 212 in modalità Practice/Demo (permessi: Account, Portfolio, Orders).'],
  trading212_live_us: ['Trading 212 Reale USA (Invest): conto reale Trading 212 Invest per azioni ed ETF americani con ordini frazionari.',
    'Genera API Key e API Secret dalle impostazioni API del conto Live Invest (solo permessi lettura e ordini, MAI prelievo).'],
  tradier_sandbox: ['Tradier Sandbox USA: ambiente di prova ufficiale di Tradier per azioni ed ETF USA in dollari (azioni intere).',
    'Inserisci il tuo Account ID nel primo campo e il Sandbox Access Token nel secondo campo.'],
  tradier_live: ['Tradier Reale USA: broker americano regolamentato con API REST dirette per azioni ed ETF USA (azioni intere).',
    'Inserisci il tuo Account ID nel primo campo e il tuo Access Token reale nel secondo campo.'],
  ibkr_us: ['Interactive Brokers USA: dà accesso a NYSE/NASDAQ in dollari tramite il Client Portal Gateway locale.',
    'Avvia il Gateway sul tuo PC, accedi su https://localhost:5000 (utente Paper o Reale) e torna qui per verificare il collegamento.'],
  ibkr: ['Interactive Brokers Europa: dà accesso alle borse europee (Milano, Xetra, Euronext, Svizzera, Londra). Non usa chiavi API: AEGIS parla con il Client Portal Gateway locale dopo il tuo accesso.',
    'IBKR ha commissioni minime per ordine: per questo AEGIS propone solo ordini sopra i 100 € e in azioni intere. I titoli in franchi o sterline sono convertiti in euro.'],
  trading212_demo: ['Trading 212 Demo Europa (Practice): conto di prova gratuito per provare azioni ed ETF europei con API ufficiali Trading 212 senza soldi veri.',
    'Nell’app Trading 212 passa al conto Practice, vai su Impostazioni → API (Beta) e crea API Key + API Secret.'],
  trading212_live: ['Trading 212 Reale Europa (Invest): conto reale Trading 212 Invest per azioni ed ETF europei.',
    'Crea API Key e API Secret dalle impostazioni API del tuo conto Invest (abilita lettura, portafoglio e ordini; disabilita eventuali altri permessi).'],
  bitvavo: ['Bitvavo è un exchange europeo di criptovalute in euro. AEGIS legge saldo e prezzi e invia ordini sulle coppie …-EUR.',
    'Crea una chiave API dalle impostazioni del tuo account Bitvavo con i permessi "Visualizza" e "Fai trading". Non dare mai il permesso di prelievo.'],
  binance_testnet: ['Binance Spot Testnet: ambiente di prova gratuito ufficiale di Binance (soldi finti in USDT) per testare ordini crypto reali via API.',
    'Accedi a testnet.binance.vision con GitHub, genera HMAC_SHA256 API Key e Secret Key e incollale qui sotto.'],
  binance: ['Binance Spot (EUR): uno dei principali exchange crypto al mondo con coppie dirette in euro (BTCEUR, ETHEUR, SOLEUR...).',
    'Crea una chiave API in Binance → API Management abilitando SOLO "Enable Reading" e "Enable Spot & Margin Trading". Non abilitare MAI i prelievi.'],
  kraken: ['Kraken (EUR): exchange crypto storico molto affidabile con coppie in euro (XBTEUR, ETHEUR, SOLEUR...).',
    'Crea una API Key in Kraken Pro abilitando Query Funds, Query Open Orders & Trades e Create & Modify Orders (MAI Withdraw Funds).'],
};
const MARKET_TEXT = {
  usa: 'Azioni ed ETF americani in dollari. Puoi scegliere tra: Alpaca (Paper o Reale), Trading 212 (Demo o Reale), Tradier (Sandbox o Reale) o Interactive Brokers USA.',
  europa: 'Azioni ed ETF europei e italiani in euro. Puoi scegliere tra: Interactive Brokers (Paper o Reale via Gateway) oppure Trading 212 (Demo o Reale via API).',
  crypto: 'Criptovalute. Puoi scegliere tra: Bitvavo (EUR), Binance Testnet (prova gratuita), Binance Spot (EUR) oppure Kraken (EUR).',
};
const keyOf = file => (/crypto/i.test(file) ? 'crypto' : /europa/i.test(file) ? 'europa' : 'usa');

export async function mount(root, { signal } = {}) {
  const real = isReal();
  root.append(desc('Impostazioni conti: collega più account per ogni mercato', [
    'Qui colleghi uno o più account broker indipendenti per ogni mercato (es. conto principale, conto test, broker diversi). Ogni account ha chiavi API cifrate, budget, limiti e auto-esecuzione separati e copia il portafoglio del bot che impara.',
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
  let tabCtrl = null;
  signal?.addEventListener('abort', () => tabCtrl?.abort(), { once: true });
  root.append(tabs(files.map(m => ({ id: m.file, label: `${m.nome.toUpperCase()}` })), active, id => { active = id; show(); }), body);
  const show = () => {
    tabCtrl?.abort();
    tabCtrl = new AbortController();
    const tabSignal = tabCtrl.signal;
    const m = files.find(x => x.file === active);
    if (!m) {
      body.replaceChildren(h('div', { class: 'empty', text: 'Nessun mercato configurato.' }));
      return;
    }
    body.replaceChildren(h('div', { class: 'hint', text: MARKET_TEXT[keyOf(active)] ?? '' }), marketAccounts(m, tabSignal));
  };

  function marketAccounts(m, tabSignal) {
    const box = h('div');
    const file = m.file;
    const storageKey = `aegis.acct.${file}`;
    let activeAcct = sessionStorage.getItem(storageKey) || '';
    const load = () => {
      const qs = `m=${encodeURIComponent(file)}${activeAcct ? `&a=${encodeURIComponent(activeAcct)}` : ''}`;
      return loadInto(box, () => get(`/api/reale?${qs}`, { signal: tabSignal, timeoutMs: 60000 }), d => render(d), { signal: tabSignal });
    };

    function render(d) {
      if (!d.brokers.length) {
        return h('section', { class: 'card big-empty' }, h('h2', { text: `Nessun conto reale collegabile per ${m.nome}` }),
          h('p', { text: 'Il conto reale è disponibile per USA (Alpaca, Trading 212, Tradier, IBKR), Europa (IBKR, Trading 212) e Crypto (Bitvavo, Binance, Kraken).' }));
      }
      const acctId = d.accountId || 'default';
      activeAcct = acctId;
      sessionStorage.setItem(storageKey, acctId);
      const acctNome = d.accountNome || 'Principale';
      let busy = false;
      const runBusy = async (el, fn) => {
        if (busy) return;
        busy = true;
        if (el) el.disabled = true;
        try { await fn(); }
        finally {
          busy = false;
          if (el) el.disabled = false;
        }
      };
      const out = [];
      const b = d.brokers.find(x => x.id === d.broker) ?? d.brokers[0];
      const cur = b.valuta;
      const accounts = Array.isArray(d.accounts) && d.accounts.length
        ? d.accounts
        : [{ id: activeAcct, nome: acctNome, broker: b.id, brokerNome: b.nome, attivo: d.attivo, autoEsegui: d.autoEsegui, haChiavi: b.haChiavi, proposte: d.proposte?.length ?? 0 }];

      // ---- selettore account del portafoglio ----
      const acctCard = card(`Account di ${m.nome} (${accounts.length})`, {
        actions: [
          btn('+ Aggiungi account', async () => {
            const brokerPick = select(d.brokers.map(x => ({ value: x.id, label: x.nome })), b.id);
            const r = await openModal({
              title: `Nuovo account per ${m.nome}`,
              text: 'Ogni account ha credenziali API cifrate, budget, limiti, proposte e auto-esecuzione indipendenti.',
              fields: [{ name: 'nome', label: 'Nome account', value: '', placeholder: 'es. Conto 100€, Alpaca Live, Bitvavo Test' }],
              body: field('Sito / Broker iniziale', brokerPick),
              validate: v => (!String(v.nome || '').trim() ? 'Inserisci un nome per il nuovo account.' : null),
              actions: [{ id: 'cancel', label: 'Annulla', kind: 'ghost', cancel: true }, { id: 'ok', label: 'Crea account', kind: 'primary' }],
            });
            if (!r) return;
            try {
              const res = await post('/api/reale/account/aggiungi', { m: file, nome: r.values.nome.trim(), broker: brokerPick.value });
              activeAcct = res.account.id;
              sessionStorage.setItem(storageKey, activeAcct);
              toast(`Account "${res.account.nome}" creato.`, 'success');
              load();
            } catch { /* errore mostrato */ }
          }, 'btn-primary'),
          btn('Rinomina', async () => {
            const r = await openModal({
              title: 'Rinomina account',
              fields: [{ name: 'nome', label: 'Nuovo nome account', value: acctNome, placeholder: 'Nome account' }],
              validate: v => (!String(v.nome || '').trim() ? 'Inserisci un nome valido.' : null),
              actions: [{ id: 'cancel', label: 'Annulla', kind: 'ghost', cancel: true }, { id: 'ok', label: 'Salva', kind: 'primary' }],
            });
            if (!r) return;
            try {
              await post('/api/reale/account/rinomina', { m: file, account: acctId, nome: r.values.nome.trim() });
              toast('Account rinominato.', 'success');
              load();
            } catch { /* errore mostrato */ }
          }, 'btn-ghost'),
          accounts.length > 1 ? btn('Elimina', async () => {
            if (d.attivo) {
              toast('Disattiva prima questo account in "Attivazione del conto" prima di eliminarlo.', 'warn');
              return;
            }
            if (!(await confirmModal({
              title: `Eliminare l'account "${acctNome}"?`,
              text: 'Verranno rimossi stato, storico locale e chiavi API cifrate associate a questo account su questo mercato.',
              confirmLabel: 'Elimina account',
              danger: true,
            }))) return;
            try {
              await post('/api/reale/account/elimina', { m: file, account: acctId });
              activeAcct = '';
              sessionStorage.removeItem(storageKey);
              toast(`Account "${acctNome}" eliminato.`, 'info');
              load();
            } catch { /* errore mostrato */ }
          }, 'btn-ghost') : null,
        ].filter(Boolean),
      });
      acctCard.body.append(h('div', { class: 'chip-row' },
        ...accounts.map(a => {
          const isSel = a.id === acctId;
          const badge = a.attivo ? (a.autoEsegui ? ' · ATTIVO/AUTO' : ' · ATTIVO') : (a.haChiavi && a.broker !== 'ibkr' && a.broker !== 'ibkr_us' ? ' ✓' : '');
          const propTag = a.proposte ? ` (${a.proposte})` : '';
          return h('button', {
            class: `chip ${isSel ? (a.attivo ? 'gain' : 'warn') : ''}`.trim(),
            attrs: { type: 'button' },
            text: `${a.nome} · ${a.brokerNome || a.broker}${badge}${propTag}`,
            on: {
              click: () => {
                if (a.id === activeAcct) return;
                activeAcct = a.id;
                sessionStorage.setItem(storageKey, activeAcct);
                load();
              },
            },
          });
        })));
      out.push(acctCard.el);

      out.push(h('div', { class: `banner ${d.attivo ? (d.soldiVeri ? 'banner-danger' : 'banner-warn') : 'banner-info'}` },
        h('span', { text: d.attivo
          ? (d.soldiVeri
            ? `[${acctNome}] Conto ${b.nome} ATTIVO con soldi veri${d.autoEsegui ? ' · AUTO-ESECUZIONE ATTIVA (senza approvazione manuale)' : ''}${real ? '' : ' (nessun ordine finché sei in SIMULAZIONE)'}.`
            : `[${acctNome}] Conto di prova ${b.nome} attivo${d.autoEsegui ? ' · AUTO-ESECUZIONE ATTIVA' : ''}: nessun soldo vero.`)
          : `[${acctNome}] Account di ${m.nome} non attivo: il bot non prepara ordini per questo account.` })));

      if (d.notaCalendario) {
        out.push(h('div', { class: `hint ${d.giornoFestivo ? 'warn' : ''}`, text: `Calendario: ${d.notaCalendario}.` }));
      }

      // ---- pre-flight self-test ----
      const pfBox = h('div');
      const pf = card('Diagnostica pre-trading (Self-Test)', {
        actions: [
          btn('Esegui controllo pre-trading', async () => {
            try {
              const r = await get(`/api/reale/salute?m=${encodeURIComponent(file)}&a=${encodeURIComponent(acctId)}`, { signal: tabSignal });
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
      const isIbkr = b.id === 'ibkr' || b.id === 'ibkr_us';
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
          ? h('div', { class: `banner ${isIbkr ? 'banner-warn' : 'banner-danger'}` }, h('span', {
            text: `Conto NON collegato (${b.nome}): ${d.conto.errore}`,
          }))
          : h('div', { class: 'banner banner-info' }, h('span', {
            text: `Conto NON collegato: ${isIbkr ? 'avvia il Client Portal Gateway ed esegui l\'accesso su https://localhost:5000.' : 'inserisci API key e API secret qui sotto e premi «Salva e prova».'}`,
          }));
      const isTradier = b.id === 'tradier_sandbox' || b.id === 'tradier_live';
      const cred1Label = isTradier ? 'Account ID' : 'API key';
      const cred2Label = isTradier ? 'Access Token' : 'API secret';
      const conn = card(`Collegamento · ${m.nome} — ${acctNome}`, { cls: 'broker-card', actions: [connPill] });
      const switchBroker = async nextId => {
        if (nextId === b.id) return;
        try { await post('/api/reale/impostazioni', { m: file, account: acctId, broker: nextId }); load(); } catch { /* errore mostrato */ }
      };
      const siteChips = h('div', { class: 'chip-row' },
        h('span', { class: 'hint', text: 'Siti disponibili:' }),
        ...d.brokers.map(x => h('button', {
          class: `chip ${x.id === b.id ? (isConnected ? 'gain' : 'warn') : ''}`.trim(),
          attrs: { type: 'button' },
          text: `${x.nome}${x.haChiavi && x.id !== 'ibkr' && x.id !== 'ibkr_us' ? ' ✓' : ''}`,
          on: { click: () => switchBroker(x.id) },
        })));
      const brokerSel = select(d.brokers.map(x => {
        const suffix = x.id === b.id
          ? (isConnected ? ' — collegato ✓' : hasConnError ? ' — errore ✖' : ' — non collegato')
          : (x.haChiavi && x.id !== 'ibkr' && x.id !== 'ibkr_us' ? ' (chiavi salvate)' : ' (non collegato)');
        return { value: x.id, label: `${x.nome}${suffix}` };
      }), b.id);
      brokerSel.addEventListener('change', () => switchBroker(brokerSel.value));
      const keyIn = textInput({ type: isTradier ? 'text' : 'password', placeholder: cred1Label, autocomplete: 'off' });
      const secIn = textInput({ type: 'password', placeholder: cred2Label, autocomplete: 'off' });
      conn.body.append(...[
        connBanner,
        siteChips,
        field('Sito / Broker scelto', brokerSel, 'Cambiando sito la modalità reale di questo mercato va riattivata.'),
        h('div', { class: 'desc' }, (BROKER_TEXT[b.id] ?? []).map(t => h('p', { text: t }))),
        isIbkr ? ibkrSteps() : h('h4', { class: 'sub-title', text: `Credenziali di ${b.nome}` }),
        isIbkr ? null : h('p', { class: 'muted' }, b.haChiavi ? 'Credenziali inserite: sono salvate solo su questo PC, cifrate con la protezione di Windows. ' : 'Crea le credenziali nel sito del broker (permessi: lettura e trading, MAI prelievo) e incollale qui. ',
          h('a', { attrs: { href: LINKS[b.id], target: '_blank', rel: 'noopener' }, text: 'Apri il sito del broker' })),
        isIbkr ? null : h('div', { class: 'form-grid' }, field(cred1Label, keyIn), field(cred2Label, secIn)),
        isIbkr ? h('div', { class: 'form-actions' }, btn('Prova il collegamento', () => load(), 'btn-primary')) : h('div', { class: 'form-actions' },
          btn(b.haChiavi ? 'Sostituisci e prova' : 'Salva e prova', ev => runBusy(ev.currentTarget, async () => {
            try {
              const r = await post('/api/reale/chiavi', { m: file, account: acctId, broker: b.id, chiave: keyIn.value, segreto: secIn.value }, { timeoutMs: 60000 });
              keyIn.value = ''; secIn.value = '';
              toast(r.ok ? `Collegato: valore del conto ${money(r.valore, r.valuta)}.` : `Credenziali salvate ma il broker risponde: ${r.errore}`, r.ok ? 'success' : 'error');
              load();
            } catch { /* errore mostrato */ }
          }), 'btn-primary'),
          b.haChiavi ? btn('Verifica collegamento', () => load(), 'btn-ghost') : null,
          b.haChiavi ? btn('Elimina le chiavi', ev => runBusy(ev.currentTarget, async () => {
            if (!(await confirmModal({ title: `Eliminare le chiavi di "${acctNome}"?`, text: `AEGIS non potrà più leggere l'account "${acctNome}" né inviare ordini su ${b.nome} finché non reinserisci le chiavi.`, confirmLabel: 'Elimina', danger: true }))) return;
            try { await post('/api/reale/chiavi/elimina', { m: file, account: acctId, broker: b.id }); load(); } catch { /* errore mostrato */ }
          }), 'btn-ghost') : null)].filter(Boolean));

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
      const autoLim = checkbox('Adatta automaticamente il budget al capitale del conto', Boolean(d.autoLimiti));
      const autoBudgetPct = textInput({ value: d.autoBudgetPct !== undefined ? inputNumber(Math.round(d.autoBudgetPct * 1000) / 10, 1) : '100', placeholder: '100', inputmode: 'decimal' });
      const autoMaxOrdPct = textInput({ value: d.autoMaxOrdinePct ? inputNumber(Math.round(d.autoMaxOrdinePct * 1000) / 10, 1) : '', placeholder: '0 = illimitato (fino al budget)', inputmode: 'decimal' });
      const budget = textInput({ value: d.budget ? inputNumber(d.budget, 2) : '', placeholder: '0 = tutto il conto', inputmode: 'decimal' });
      const maxOrd = textInput({ value: d.maxOrdine ? inputNumber(d.maxOrdine, 2) : '', placeholder: '0 = illimitato', inputmode: 'decimal' });
      const maxDay = textInput({ value: d.maxOrdiniGiorno ? String(d.maxOrdiniGiorno) : '', placeholder: '0 = illimitato', inputmode: 'numeric' });
      const syncAutoFields = () => {
        const on = autoLim.input.checked;
        budget.disabled = on; maxOrd.disabled = on;
        autoBudgetPct.disabled = !on; autoMaxOrdPct.disabled = !on;
      };
      autoLim.input.addEventListener('change', syncAutoFields);
      syncAutoFields();
      const collar = textInput({ value: d.limitCollarBps ? inputNumber(d.limitCollarBps, 2) : '', placeholder: '0 = mercato (es. 35 = ±0,35%)', inputmode: 'decimal' });
      const dupWin = textInput({ value: d.duplicateWindowSec !== undefined ? String(d.duplicateWindowSec) : '300', placeholder: '300s (0 = spento)', inputmode: 'numeric' });
      const fatFinger = textInput({ value: d.maxPriceDevPct !== undefined ? inputNumber(Math.round(d.maxPriceDevPct * 1000) / 10, 2) : '8', placeholder: '8% (0 = spento)', inputmode: 'decimal' });
      const staleDays = textInput({ value: d.maxDataAgeDays !== undefined ? String(d.maxDataAgeDays) : '5', placeholder: '5 giorni (0 = spento)', inputmode: 'numeric' });
      const dailyLoss = textInput({ value: d.maxDailyLossPct !== undefined ? inputNumber(Math.round(d.maxDailyLossPct * 1000) / 10, 2) : '5', placeholder: '5% (0 = spento)', inputmode: 'decimal' });
      const n = el => { const t = el.value.trim(); if (!t) return 0; const v = parseNumber(t); return v === null ? Number.NaN : v; };
      lim.body.append(
        autoLim,
        h('div', { class: 'hint', text: 'Con il budget automatico attivo, AEGIS adegua il capitale gestibile al saldo reale del conto a ogni aggiornamento e ciclo del bot (anche in caso di depositi, prelievi o guadagni/perdite), senza imporre tetti artificiali al numero di ordini.' }),
        h('div', { class: 'form-grid' },
          field('Quota capitale usabile dal bot (%)', autoBudgetPct, 'Percentuale del valore del conto assegnata al bot (5%–100%, default 100%).'),
          field('Max per singolo ordine (% del budget)', autoMaxOrdPct, '0 = illimitato (fino al budget, consigliato). Oppure tra 5% e 100%.'),
          field(`Budget massimo per il bot (${cur})`, budget, '0 = tutto il conto disponibile. Se impostato, il bot non userà più di questo importo.'),
          field(`Importo massimo per ordine (${cur})`, maxOrd, '0 = illimitato (nessun limite oltre al budget).'),
          field('Ordini massimi al giorno', maxDay, '0 = illimitato (nessun limite giornaliero al numero di ordini).'),
          field('Collar ordine Limit (punti base)', collar, '0 = ordine a mercato. Es. 35 = ordine Limit ±0,35% dal prezzo di riferimento (protegge dallo slippage).'),
          field('Anti-duplicato ordini (secondi)', dupWin, 'Blocca l\'invio duplicato dello stesso ordine entro N secondi (default 300s, 0 = spento).'),
          field('Guardia Fat-Finger (deviazione max %)', fatFinger, 'Blocca una proposta se il prezzo broker diverge oltre ±X% dal riferimento (default 8%, 0 = spento).'),
          field('Stale Data Guard (età max dati, giorni)', staleDays, 'Blocca nuove proposte se l\'ultimo dato storico è più vecchio di N giorni (default 5g, 0 = spento).'),
          field('Circuit Breaker perdita giornaliera (%)', dailyLoss, 'Blocca nuovi acquisti se il conto perde oltre -X% nella giornata (default 5%, 0 = spento).')),
        h('div', { class: 'form-actions' }, btn('Salva i limiti', ev => runBusy(ev.currentTarget, async () => {
          const v = {
            autoLimiti: autoLim.input.checked,
            autoBudgetPct: n(autoBudgetPct) / 100,
            autoMaxOrdinePct: n(autoMaxOrdPct) / 100,
            budget: n(budget), maxOrdine: n(maxOrd), maxOrdiniGiorno: n(maxDay),
            limitCollarBps: n(collar), duplicateWindowSec: n(dupWin), maxPriceDevPct: n(fatFinger) / 100,
            maxDataAgeDays: n(staleDays), maxDailyLossPct: n(dailyLoss) / 100,
          };
          if (![v.budget, v.maxOrdine, v.maxOrdiniGiorno, v.limitCollarBps, v.duplicateWindowSec, v.maxPriceDevPct, v.maxDataAgeDays, v.maxDailyLossPct].every(x => Number.isFinite(x) && x >= 0)) { toast('Valori non validi.', 'warn'); return; }
          if (v.autoLimiti && (!(v.autoBudgetPct >= 0.05 && v.autoBudgetPct <= 1.0) || !(v.autoMaxOrdinePct === 0 || (v.autoMaxOrdinePct >= 0.05 && v.autoMaxOrdinePct <= 1.0)))) {
            toast('La quota capitale deve essere 5%–100% e il max ordine deve essere 0 (illimitato) oppure 5%–100%.', 'warn');
            return;
          }
          try { await post('/api/impostazioni', { m: file, account: acctId, sezione: 'limiti', valori: v }); toast('Limiti salvati.', 'success'); load(); } catch { /* errore mostrato */ }
        }), 'btn-primary')));
      out.push(lim.el);

      // ---- stato del conto ----
      const acct = card('Il conto vero');
      if (!d.conto) acct.body.append(h('div', { class: 'empty', text: isIbkr ? 'Avvia il Gateway e premi «Prova il collegamento».' : 'Inserisci le credenziali per vedere il conto.' }));
      else if (!d.conto.ok && isIbkr) {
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
      mode.body.append(
        h('p', { class: 'muted', text: d.soldiVeri
          ? 'Con il conto attivo il bot, dopo ogni ciclo, prepara gli ordini per allineare il conto vero al suo portafoglio. Di default richiede la tua approvazione qui sotto; puoi abilitare qui sotto l\'auto-esecuzione automatica (solo in modalità REALE, sempre protetta dai limiti di rischio).'
          : 'Conto di prova: puoi provare tutto il percorso (ordini, esecuzioni, posizioni, e anche l\'auto-esecuzione automatica) senza soldi veri. È il passo consigliato prima del conto reale.' }),
        h('div', { class: 'hint', text: `Modalità invio ordini: ${d.autoEsegui ? 'AUTOMATICA (senza approvazione manuale a ogni ciclo del bot)' : 'MANUALE (richiede la tua approvazione)'}.` }),
        h('div', { class: 'form-actions' },
          d.attivo
            ? btn('Disattiva il conto', async () => { try { await post('/api/reale/modalita', { m: file, account: acctId, attivo: false }); load(); } catch { /* errore mostrato */ } }, 'btn-ghost')
            : btn(d.soldiVeri ? 'Attiva il conto (SOLDI VERI)' : 'Attiva il conto di prova', async () => {
              let conferma = false;
              if (d.soldiVeri) {
                const r = await openModal({
                  title: 'Sei sicuro?',
                  text: `Vuoi attivare l'account "${acctNome}" con soldi veri su ${b.nome}? Gli ordini che approverai (o in auto-esecuzione se la attivi) useranno soldi veri fino al budget impostato. I risultati passati e simulati non garantiscono quelli futuri.`,
                  actions: [{ id: 'cancel', label: 'No', kind: 'ghost', cancel: true }, { id: 'ok', label: 'Sì', kind: 'danger' }],
                });
                if (!r) return;
                conferma = true;
              }
              try { await post('/api/reale/modalita', { m: file, account: acctId, attivo: true, conferma }); toast('Conto attivato.', 'warn'); load(); } catch { /* errore mostrato */ }
            }, d.soldiVeri ? 'btn-danger' : 'btn-primary'),
          d.attivo && d.autoEsegui
            ? btn('Disattiva auto-esecuzione', async () => {
              try { await post('/api/reale/auto', { m: file, account: acctId, autoEsegui: false }); toast('Auto-esecuzione disattivata: torna approvazione manuale.', 'info'); load(); } catch { /* errore mostrato */ }
            }, 'btn-ghost')
            : (d.attivo ? btn('Attiva auto-esecuzione (senza approvazione)', async () => {
              if (d.soldiVeri) {
                const bTxt = d.budget > 0 ? money(d.budget, cur) : 'tutto il conto';
                const moTxt = d.maxOrdine > 0 ? money(d.maxOrdine, cur) : 'illimitato';
                const mdTxt = d.maxOrdiniGiorno > 0 ? `${d.maxOrdiniGiorno} ordini/giorno` : 'illimitato';
                const r = await openModal({
                  title: `Attivare AUTO-ESECUZIONE con SOLDI VERI su ${b.nome} (${acctNome})?`,
                  text: `A ogni ciclo del bot (quando AEGIS è in REALE), gli ordini validi partiranno AUTOMATICAMENTE senza chiederti conferma.\n\nLimiti attivi: Budget ${bTxt}, Max ordine ${moTxt}, Max/giorno: ${mdTxt}.\nProtezioni sempre attive: Fat-Finger (±${num((d.maxPriceDevPct ?? 0.08) * 100, 1)}%), Anti-duplicato (${d.duplicateWindowSec}s), VETO-AI, Circuit Breaker giornaliero (-${num((d.maxDailyLossPct ?? 0.05) * 100, 1)}%), Radar Shock ≥ 75 e Kill-Switch.`,
                  fields: [{ name: 'conf', label: 'Scrivi AUTO per confermare', value: '', placeholder: 'AUTO' }],
                  validate: v => (String(v.conf || '').trim().toUpperCase() !== 'AUTO' ? 'Scrivi esattamente AUTO per confermare.' : null),
                  actions: [{ id: 'cancel', label: 'Annulla', kind: 'ghost', cancel: true }, { id: 'ok', label: 'Attiva AUTO-ESECUZIONE', kind: 'danger' }],
                });
                if (!r) return;
                try { await post('/api/reale/auto', { m: file, account: acctId, autoEsegui: true, conferma: 'AUTO' }); toast('Auto-esecuzione attivata.', 'warn'); load(); } catch { /* errore mostrato */ }
              } else {
                if (!(await confirmModal({
                  title: `Attivare auto-esecuzione su ${b.nome} (${acctNome})?`,
                  text: 'A ogni ciclo del bot (in modalità REALE), gli ordini sul conto di prova partiranno automaticamente senza approvazione manuale. Tutti i guard di sicurezza restano attivi.',
                  confirmLabel: 'Attiva AUTO',
                }))) return;
                try { await post('/api/reale/auto', { m: file, account: acctId, autoEsegui: true, conferma: true }); toast('Auto-esecuzione attivata sul conto di prova.', 'success'); load(); } catch { /* errore mostrato */ }
              }
            }, d.soldiVeri ? 'btn-danger' : 'btn-primary') : null),
          btn('Kill-Switch del conto', ev => runBusy(ev.currentTarget, async () => {
            if (!(await confirmModal({ title: `Kill-Switch account "${acctNome}"`, text: 'Disattiva questo account, spegne l\'auto-esecuzione, annulla tutti gli ordini aperti presso il broker e cancella le proposte. Le posizioni restano come sono.', confirmLabel: 'Ferma tutto', danger: true }))) return;
            try { const r = await post('/api/reale/kill', { m: file, account: acctId }); toast(r.messaggio, 'warn'); load(); } catch { /* errore mostrato */ }
          }), 'btn-danger')));
      out.push(mode.el);

      // ---- ordini da approvare ----
      const prop = card(`Ordini da approvare (${d.proposte.length})`, { actions: [btn('Calcola gli ordini', ev => runBusy(ev.currentTarget, async () => {
        try { const r = await post('/api/reale/proponi', { m: file, account: acctId }, { timeoutMs: 90000 }); toast(r.proposte ? `${r.proposte} ordini proposti.` : 'Il conto è già allineato al bot.', 'info'); load(); } catch { /* errore mostrato */ }
      }), 'btn-ghost')] });
      if (d.autoEsegui) {
        prop.body.append(h('div', { class: 'hint warn', text: 'Auto-esecuzione attiva: gli ordini validi partono automaticamente a ogni ciclo del bot; qui compaiono solo proposte bloccate (VETO-AI / Fat-Finger / Circuit-Breaker / Shock) o calcolate manualmente.' }));
      }
      const radarBanner = h('div');
      prop.body.append(radarBanner);
      if (d.proposte.length) {
        Promise.all([
          get(`/api/news-radar?m=${encodeURIComponent(file)}`, { quiet: true, signal: tabSignal, timeoutMs: 25000 }).catch(() => null),
          get(`/api/earnings?m=${encodeURIComponent(file)}`, { quiet: true, signal: tabSignal, timeoutMs: 15000 }).catch(() => null),
        ]).then(([rd, er]) => {
          if (tabSignal?.aborted) return;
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
        { label: 'Azione', value: o => h('span', { class: isExpired(o) ? 'muted' : o.lato === 'COMPRA' ? 'gain' : (o.lato === 'VENDI' || o.lato === 'VETO-AI' || o.lato === 'FAT-FINGER' || o.lato === 'CIRCUIT-BREAKER') ? 'loss' : 'warn', text: o.lato }) },
        { label: 'Titolo', value: o => o.titolo },
        { label: 'Importo', num: true, value: o => money(o.importo, cur) },
        { label: 'Quantità', num: true, value: o => num(o.quantita, o.quantita < 10 ? 6 : 2) },
        { label: 'Prezzo', num: true, value: o => (o.prezzo ? money(o.prezzo, cur) : '—') },
        { label: 'Peso obiettivo', num: true, value: o => pct(o.peso_obiettivo, 1) },
        { label: 'Motivo', value: o => (isExpired(o)
          ? h('span', { class: 'loss', text: `SCADUTA (> ${Math.round(ttl / 60)} min) — rigenera le proposte` })
          : o.lato === 'VETO-AI'
            ? h('div', { class: 'inline-row' },
                h('span', { text: o.motivo }),
                btn('Sblocca veto', () => { promptVetoOverride({ marketFile: file, symbol: o.titolo, thesis: o.motivo, onDone: load }).catch(() => {}); }, 'btn-ghost'))
            : o.motivo) },
      ], d.proposte, { emptyText: 'Nessun ordine in attesa.' }));
      const selected = () => [...checks].filter(([, c]) => c.checked && !c.disabled).map(([id]) => id);
      const nonSendIds = d.proposte.filter(o => isExpired(o) || !(o.lato === 'COMPRA' || o.lato === 'VENDI')).map(o => o.id);
      if (d.proposte.length) {
        const send = btn('Approva e invia i selezionati', ev => runBusy(ev.currentTarget, async () => {
          const ids = selected();
          if (!ids.length) { toast('Nessun ordine selezionato.', 'warn'); return; }
          const tot = d.proposte.filter(o => ids.includes(o.id)).reduce((a, o) => a + o.importo, 0);
          const modeLabel = d.limitCollarBps > 0 ? `ordini Limit (collar ±${num(d.limitCollarBps / 100, 2)}%)` : 'ordini a mercato';
          if (!(await confirmModal({ title: d.soldiVeri ? `Inviare ordini con SOLDI VERI [${acctNome}]?` : `Inviare gli ordini al conto di prova [${acctNome}]?`, text: `${ids.length} ${modeLabel} sull'account "${acctNome}" (${b.nome}), per circa ${money(tot, cur)} in totale. Il prezzo finale può differire da quello mostrato.`, confirmLabel: 'Invia', danger: d.soldiVeri }))) return;
          try {
            const r = await post('/api/reale/approva', { m: file, account: acctId, ids }, { timeoutMs: 120000 });
            toast(`${r.inviati} ordini inviati${r.errori.length ? `, ${r.errori.length} non inviati: ${r.errori.join('; ')}` : ''}.`, r.errori.length ? 'error' : 'success');
            load();
          } catch { /* errore mostrato */ }
        }), d.soldiVeri ? 'btn-danger' : 'btn-primary');
        send.disabled = !real;
        prop.body.append(h('div', { class: 'form-actions' }, send,
          btn('Rifiuta i selezionati', ev => runBusy(ev.currentTarget, async () => {
            const ids = selected();
            if (!ids.length) { toast('Nessun ordine selezionato.', 'warn'); return; }
            try { await post('/api/reale/rifiuta', { m: file, account: acctId, ids }); load(); } catch { /* errore mostrato */ }
          }), 'btn-ghost'),
          nonSendIds.length ? btn(`Pulisci scadute/bloccate (${nonSendIds.length})`, ev => runBusy(ev.currentTarget, async () => {
            try { await post('/api/reale/rifiuta', { m: file, account: acctId, ids: nonSendIds }); load(); } catch { /* errore mostrato */ }
          }), 'btn-ghost') : null),
        ...(real ? [] : [h('div', { class: 'hint warn', text: 'Per inviare gli ordini passa a REALE con l\'interruttore in alto.' })]));
      }
      out.push(prop.el);

      const hist = card('Storico degli ordini inviati', {
        actions: d.storico?.length ? [btn('Esporta CSV', () => {
          downloadCsv(`ordini-reali-${m.nome.toLowerCase()}-${acctId}.csv`,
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

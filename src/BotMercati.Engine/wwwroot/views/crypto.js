// Crypto: mode and REALE gate, exchange connection, budget/watchlist/strategy/holdings, balances, positions, orders.
import { get, post, secured, on, refreshStatus, currentStatus } from '../api.js';
import { h, card, loadInto, table, field, textInput, select, checkbox, tabs, openModal, confirmModal, toast, errorList } from '../ui.js';
import { strategyEditor, symbolChips, italianizeServerMessage } from '../strategy.js';
import { eur, eurSigned, num, qty, price, dateTime, label, tone, inputNumber, parseNumber } from '../format.js';

export const title = 'Crypto';

const MICA_NOTE = 'Verifica la licenza MiCA nel registro ESMA prima di depositare fondi.';
const NO_STOP_LIMIT = 'Senza stop-limit gli stop di emergenza non sono possibili: le posizioni sono protette solo mentre NERV è acceso.';
const EXCHANGE_CHANGE_NOTE = ' Cambiare exchange azzera la SIMULAZIONE (saldo, ordini e posizioni simulate) e il conteggio dei 7 giorni riparte.';
const mark = ok => (ok ? '✔' : '✖');

// REALE activation errors (Task 21 codes)
export function modeErrorText(e) {
  if (e?.code === 'confirm_required') return 'Scrivi ATTIVA in maiuscolo.';
  if (e?.code === 'wrong_password') return 'Password errata.';
  if (e?.code === 'live_not_allowed') {
    const failing = (e.body?.checks ?? []).filter(c => !c.ok).map(c => c.label);
    return `Requisiti non soddisfatti:${failing.length ? ' ' + failing.join(', ') : ''}`;
  }
  return e?.message ?? 'Errore.';
}

/** Final review F12: why "Rimuovi stop di emergenza" is disabled (a running REALE cycle would place them again), or null. */
export const removeStopsBlock = s => (s?.running && s?.mode === 'live' ? 'Ferma il bot prima di rimuovere gli stop di emergenza.' : null);

/** Final review F13: the emergency-stop cell: "non piazzato" (danger) when REALE has none on the exchange. */
export const emergencyStopCell = r => (r.emergencyStopPlaced === false ? { text: 'non piazzato', cls: 'loss' }
  : r.emergencyStopPrice == null ? null : { text: null, cls: '' });

export async function mount(root, { signal } = {}) {
  const opts = { quiet: true, signal };
  const modeCard = card('Modalità');
  const connCard = card('Connessione');
  const rulesCard = card('Budget, watchlist e strategia');
  const balancesCard = card('Saldi');
  const removeBtn = h('button', { class: 'btn btn-danger', attrs: { type: 'button' }, text: 'Rimuovi stop di emergenza', on: { click: () => removeStops() } });
  const removeWhy = h('span', { class: 'hint' });
  const syncRemove = s => { const why = removeStopsBlock(s); removeBtn.disabled = !!why; removeBtn.title = why ?? ''; removeWhy.textContent = why ?? ''; };
  const positionsCard = card('Posizioni', { actions: h('span', null, removeWhy, removeBtn) });
  const ordersCard = card('Ordini');
  const ordersBody = h('div');
  const ordersTabs = tabs([{ id: 'open', label: 'Aperti' }, { id: 'closed', label: 'Chiusi' }], 'open', id => { orderState = id; loadOrders(); });
  let orderState = 'open';
  ordersCard.body.append(ordersTabs, ordersBody);
  root.append(modeCard.el, connCard.el, rulesCard.el, balancesCard.el, positionsCard.el, ordersCard.el);

  // ---------------- modalità ----------------
  let shownMode = null;
  async function activateLive() {
    let error = ''; let typed = '';
    for (;;) {
      const r = await openModal({
        title: 'Attivare la modalità REALE?',
        text: "Il bot invierà ordini veri sull'exchange con i tuoi soldi, entro il budget e i limiti impostati. Il bot non preleva mai fondi. Dopo l'attivazione il bot resta fermo finché non premi Avvia bot.",
        error,
        fields: [
          { name: 'confirm', label: 'Scrivi ATTIVA per confermare', value: typed },
          { name: 'password', label: "Password dell'app", type: 'password', autocomplete: 'current-password' },
        ],
        validate: v => (v.confirm !== 'ATTIVA' ? 'Scrivi ATTIVA in maiuscolo.' : null),
        actions: [{ id: 'cancel', label: 'Annulla', kind: 'ghost', cancel: true }, { id: 'ok', label: 'Attiva modalità REALE', kind: 'danger' }],
      });
      if (!r) return;
      typed = r.values.confirm;
      try {
        await post('/api/crypto/mode', { mode: 'live', confirm: r.values.confirm, password: r.values.password }, { quiet: true });
        toast('Modalità REALE attivata: il bot è fermo, premi Avvia bot per iniziare.', 'warn');
        await refreshStatus().catch(() => {});   // the card reads the cached status: refresh it first
        loadMode();
        return;
      } catch (e) {
        if (e.code === 'unauthorized' || e.code === 'aborted') return;
        error = modeErrorText(e);
      }
    }
  }
  async function backToPaper() {
    if (!(await confirmModal({ title: 'Tornare alla SIMULAZIONE?', text: "Il bot si ferma; gli stop di emergenza restano sull'exchange.", confirmLabel: 'Torna alla SIMULAZIONE', danger: true }))) return;
    try { await post('/api/crypto/mode', { mode: 'paper' }); await refreshStatus().catch(() => {}); loadMode(); } catch { /* post toasted the error */ }
  }
  const loadMode = () => loadInto(modeCard.body, async () => {
    const s = currentStatus() ?? await refreshStatus();
    return { mode: s.mode, elig: s.mode === 'live' ? null : await get('/api/crypto/live-eligibility', opts) };
  }, d => {
    shownMode = d.mode;
    if (d.mode === 'live') {
      return [h('div', { class: 'banner banner-danger', attrs: { role: 'alert' }, text: 'Modalità REALE attiva: gli ordini sono veri.' }),
        h('div', { class: 'form-actions' }, h('button', { class: 'btn', attrs: { type: 'button' }, text: 'Torna alla SIMULAZIONE', on: { click: backToPaper } }))];
    }
    const btn = h('button', { class: 'btn btn-primary', attrs: { type: 'button' }, text: 'Attiva modalità REALE', on: { click: activateLive } });
    btn.disabled = !d.elig.eligible;
    return [
      h('p', { class: 'hint', text: 'SIMULAZIONE: nessun ordine vero. Per passare alla modalità REALE servono tutti i requisiti qui sotto.' }),
      h('ul', { class: 'checklist' }, d.elig.checks.map(c => h('li', { class: `check-row ${c.ok ? 'gain' : 'loss'}` },
        h('span', { class: 'check-mark', text: mark(c.ok) }), h('span', { class: 'check-label', text: c.label }), h('span', { class: 'muted', text: c.detail ?? '' })))),
      h('div', { class: 'form-actions' }, btn),
    ];
  }, { signal });
  on('status', s => { if (shownMode !== null && s?.mode !== shownMode) loadMode(); }, signal);

  // ---------------- connessione ----------------
  function capabilityRows(caps) {
    if (!caps) return h('div', { class: 'hint', text: 'Capacità dell\'exchange non ancora verificate: premi Test.' });
    return h('ul', { class: 'cap-list' }, [
      ['ID ordine del cliente', caps.clientOrderId], ['Ordini stop-limit (stop di emergenza)', caps.stopLimit], ['Coppie in EUR', caps.eurPairs], [null, caps.maxCandlesPerRequest], ['Storico dei propri eseguiti', caps.fetchMyTrades],
    ].map(([name, ok]) => (name === null
      ? h('li', { class: 'muted', text: `Candele per richiesta: ${num(ok, 0)}` })
      : h('li', { class: ok ? 'gain' : 'loss' }, `${mark(ok)} ${name}`))));
  }
  const loadConnection = () => loadInto(connCard.body, async () => {
    const [exchanges, conn] = await Promise.all([get('/api/crypto/exchanges', opts), get('/api/crypto/connection', opts)]);
    return { exchanges, conn };
  }, ({ exchanges, conn }) => {
    let test = null;
    const sel = select(exchanges.map(x => ({ value: x.id, label: x.name + (x.micaAuthorizedHint ? '' : ' — non autorizzato in Italia') })), conn.exchangeId);
    const note = h('div', { class: 'hint' });
    const paintNote = () => { note.textContent = exchanges.find(x => x.id === sel.value)?.note ?? ''; };
    sel.addEventListener('change', paintNote); paintNote();
    const apiKey = textInput({ placeholder: conn.apiKeyLast4 ? `impostata (…${conn.apiKeyLast4})` : 'non impostata', autocomplete: 'new-password' });
    const secret = textInput({ type: 'password', placeholder: conn.secretSet ? 'impostato' : 'non impostato', autocomplete: 'new-password' });
    const pass = textInput({ type: 'password', placeholder: conn.passphraseSet ? 'impostata' : 'non impostata', autocomplete: 'new-password' });
    const ack = checkbox('La chiave NON ha il permesso di prelievo', conn.noWithdrawAck);
    const result = h('div');
    const errBox = h('div');

    function paintResult() {
      const caps = test?.capabilities ?? conn.capabilities;
      const skew = test?.serverTimeSkewMs;
      result.replaceChildren(h('div', { class: 'test-result' },
        test ? h('div', { class: test.ok ? 'gain' : 'loss' }, `${mark(test.ok)} ${test.message}`) : null,
        typeof skew === 'number' ? h('div', { class: Math.abs(skew) > 5000 ? 'loss' : 'muted', text: `Scarto orologio ${num(skew, 0)} ms` }) : null,
        test?.balancesPreview?.length ? h('ul', { class: 'cap-list' }, test.balancesPreview.map(p => h('li', { class: 'num', text: `${p.asset} ${qty(p.total)}` }))) : null,
        capabilityRows(caps),
        caps && !caps.stopLimit ? h('div', { class: 'warn', text: NO_STOP_LIMIT }) : null,
        conn.lastTestAt ? h('div', { class: 'muted', text: `Ultimo test: ${dateTime(conn.lastTestAt)} ${mark(conn.lastTestOk)}` }) : null));
    }
    paintResult();

    async function runTest() {
      testBtn.disabled = true;
      try {
        test = await post('/api/crypto/connection/test', undefined, { timeoutMs: 60000, quiet: true, signal });
        conn.lastTestOk = test.ok; conn.lastTestAt = new Date().toISOString();
        if (test.capabilities) conn.capabilities = test.capabilities;
        paintResult();
        loadBalances(); loadMode();
      } catch (e) { if (e.code !== 'aborted') toast(e.message, 'error'); }
      finally { testBtn.disabled = false; }
    }
    async function saveKeys() {
      errBox.replaceChildren();
      const key = apiKey.value.trim(); const sec = secret.value.trim();
      if (!key || !sec) { errBox.append(errorList(['Inserisci chiave e segreto.'])); return; }
      const changing = sel.value !== conn.exchangeId;
      const body = { exchangeId: sel.value, apiKey: key, secret: sec, passphrase: pass.value.trim() || null, noWithdrawAck: ack.input.checked };
      try {
        const res = await secured('PUT', '/api/crypto/connection', body, {
          title: 'Salvare le chiavi API?', text: 'Le chiavi vengono cifrate su questo PC e non sono mai mostrate.' + (changing ? EXCHANGE_CHANGE_NOTE : ''),
        });
        if (res === null) return;
        toast('Chiavi salvate.', 'success');
        reloadAll();
      } catch { /* secured toasted the server message (P55: a 422 shows its own text) */ }
      finally { apiKey.value = ''; secret.value = ''; pass.value = ''; }
    }
    const testBtn = h('button', { class: 'btn', attrs: { type: 'button' }, text: 'Test', on: { click: runTest } });
    return [
      h('div', { class: 'form-grid' },
        field('Exchange', sel, undefined),
        field('Chiave API', apiKey), field('Segreto', secret), field('Passphrase (solo se l\'exchange la richiede)', pass)),
      note, h('div', { class: 'hint', text: MICA_NOTE }),
      h('div', { class: 'form-actions' }, ack,
        h('div', { class: 'hint', text: 'Crea la chiave con soli permessi di lettura e trading. Per cambiare questa conferma reinserisci le chiavi.' })),
      errBox,
      h('div', { class: 'form-actions' }, h('button', { class: 'btn btn-primary', attrs: { type: 'button' }, text: 'Salva chiavi', on: { click: saveKeys } }), testBtn),
      result,
    ];
  }, { signal });

  // ---------------- budget, watchlist, strategia, monete assegnate ----------------
  const loadRules = () => loadInto(rulesCard.body, () => get('/api/crypto/settings', opts), s => {
    const budget = textInput({ value: inputNumber(s.budgetEur, 2), inputmode: 'decimal' });
    const chips = symbolChips({ market: 'crypto', initial: s.watchlist ?? [], placeholder: 'BTC/EUR' });
    const editor = strategyEditor(s.strategy, { market: 'crypto' });
    const holdRows = [];
    const holdBody = h('tbody');
    function addHolding(asset = '', quantity = '', cost = '') {
      const r = { asset: textInput({ value: asset, placeholder: 'BTC' }), qty: textInput({ value: quantity, inputmode: 'decimal' }), cost: textInput({ value: cost, inputmode: 'decimal' }) };
      r.asset.setAttribute('aria-label', 'Moneta'); r.qty.setAttribute('aria-label', 'Quantità'); r.cost.setAttribute('aria-label', 'Costo unitario (€)');
      r.warn = h('div', { class: 'warn', text: "Costo zero = tasse sull'intero incasso" });
      const paintWarn = () => { r.warn.hidden = parseNumber(r.cost.value) !== 0; };
      r.cost.addEventListener('input', paintWarn); paintWarn();
      r.el = h('tr', null, h('td', null, r.asset), h('td', null, r.qty), h('td', null, r.cost, r.warn),
        h('td', null, h('button', { class: 'btn btn-ghost', attrs: { type: 'button', 'aria-label': 'Rimuovi riga' }, text: '×', on: { click: () => { holdRows.splice(holdRows.indexOf(r), 1); r.el.remove(); } } })));
      holdRows.push(r); holdBody.append(r.el);
    }
    for (const x of s.assignedHoldings ?? []) addHolding(x.asset, inputNumber(x.quantity, 8), inputNumber(x.unitCostEur, 8));
    const errBox = h('div');

    async function save() {
      errBox.replaceChildren();
      const errors = [];
      const b = parseNumber(budget.value);
      if (b === null || b < 0) errors.push('Budget del bot: numero maggiore o uguale a 0');
      const wl = chips.read(); errors.push(...wl.errors);
      const st = editor.read(); errors.push(...st.errors);
      const holdings = [];
      holdRows.forEach((r, i) => {
        const asset = r.asset.value.trim().toUpperCase();
        if (!asset && !r.qty.value.trim() && !r.cost.value.trim()) return;
        const q = parseNumber(r.qty.value); const c = parseNumber(r.cost.value);
        if (!/^[A-Z0-9]{2,10}$/.test(asset) || asset === 'EUR') errors.push(`Moneta assegnata ${i + 1}: simbolo non valido, es. BTC`);
        else if (q === null || q <= 0) errors.push(`${asset}: quantità maggiore di 0`);
        else if (c === null || c < 0) errors.push(`${asset}: costo unitario maggiore o uguale a 0`);
        else if (holdings.some(x => x.asset === asset)) errors.push(`${asset}: moneta ripetuta`);
        else holdings.push({ asset, quantity: q, unitCostEur: c });
      });
      if (errors.length) { errBox.append(errorList(errors)); return; }
      try {
        const res = await secured('PUT', '/api/crypto/settings', { budgetEur: b, watchlist: wl.symbols, strategy: st.value, assignedHoldings: holdings }, {
          title: 'Salvare le regole crypto?', text: 'Cambiare strategia o limiti fa ripartire il conteggio dei 7 giorni di SIMULAZIONE.', quiet: true,
        });
        if (res === null) return;
        for (const w of res.warnings ?? []) toast(w, 'warn');
        toast('Regole crypto salvate.', 'success');
        loadRules(); loadPositions(); loadBalances(); loadMode();
      } catch (e) {
        if (e.code === 'unauthorized' || e.code === 'aborted') return;
        const msg = italianizeServerMessage(e.message);
        errBox.append(errorList([msg])); toast(msg, 'error');
      }
    }
    return [
      h('div', { class: 'form-grid' }, field('Budget del bot (€)', budget, 'Il bot usa solo questo budget. Le monete già sull\'exchange non vengono toccate se non le assegni qui sotto.')),
      h('h4', { class: 'sub-title', text: 'Watchlist' }), chips.el,
      h('h4', { class: 'sub-title', text: 'Strategia' }), editor.el,
      h('h4', { class: 'sub-title', text: 'Monete assegnate al bot' }),
      h('div', { class: 'table-wrap' }, h('table', { class: 'table' },
        h('thead', null, h('tr', null, ['Moneta', 'Quantità', 'Costo unitario (€)', ''].map(t => h('th', { text: t })))), holdBody)),
      h('div', { class: 'form-actions' }, h('button', { class: 'btn', attrs: { type: 'button' }, text: 'Aggiungi riga', on: { click: () => addHolding() } })),
      errBox,
      h('div', { class: 'form-actions' }, h('button', { class: 'btn btn-primary', attrs: { type: 'button' }, text: 'Salva', on: { click: save } })),
    ];
  }, { signal });

  // ---------------- saldi ----------------
  const loadBalances = () => loadInto(balancesCard.body, () => get('/api/crypto/balances', opts), d => [
    d.message ? h('div', { class: 'warn', text: d.message }) : null,
    d.items?.length
      ? table([
        { label: 'Asset', value: r => r.asset },
        { label: 'Quantità', num: true, value: r => qty(r.total) },
        { label: 'Valore', num: true, value: r => eur(r.eurValue) },
      ], d.items)
      : (d.message ? null : h('div', { class: 'empty', text: "Nessun saldo: collega l'exchange e premi Test." })),
    d.asOf ? h('div', { class: 'hint', text: `Aggiornato ${dateTime(d.asOf)}` }) : null,
  ], { signal });

  // ---------------- posizioni ----------------
  async function removeStops() {
    try {
      const r = await secured('POST', '/api/bot/remove-emergency-stops', {}, {
        title: 'Rimuovere gli stop di emergenza?', text: "Le posizioni resteranno senza protezione sull'exchange quando NERV è spento.",
      });
      if (r === null) return;
      toast(`${num(r.cancelled, 0)} stop di emergenza rimossi.`);
      loadPositions();
    } catch { /* secured toasted the error */ }
  }
  const loadPositions = () => loadInto(positionsCard.body, () => get('/api/crypto/positions', opts), rows => table([
    { label: 'Simbolo', value: r => h('span', null, r.symbol, r.isPaper ? h('span', { class: 'badge', text: 'SIM' }) : null) },
    { label: 'Quantità', num: true, value: r => qty(r.quantity) },
    { label: 'Prezzo medio', num: true, value: r => price(r.symbol, r.averageEntryPrice) },
    { label: 'Ultimo', num: true, value: r => price(r.symbol, r.last) },
    { label: 'Valore', num: true, value: r => eur(r.valueEur) },
    { label: 'P&L', num: true, value: r => h('span', { class: tone(r.pnlEur), text: eurSigned(r.pnlEur) }) },
    { label: 'Stop', num: true, value: r => (r.stopPrice == null ? null : price(r.symbol, r.stopPrice)) },
    { label: 'Stop di emergenza', num: true, value: r => { const c = emergencyStopCell(r); return c == null ? null : c.text ? h('span', { class: c.cls, text: c.text }) : price(r.symbol, r.emergencyStopPrice); } },
    { label: 'Strategia', value: r => label('strategy', r.strategyId) },
  ], rows, { rowClass: r => (r.stale ? 'stale' : '') }), { signal, isEmpty: d => !d?.length, emptyText: 'Nessuna posizione aperta.' });   // final review M22

  // ---------------- ordini ----------------
  const loadOrders = () => loadInto(ordersBody, () => get(`/api/crypto/orders?state=${orderState}`, opts), rows => table([
    { label: 'Creato', value: r => dateTime(r.createdAt) },
    { label: 'Simbolo', value: r => r.symbol },
    { label: 'Lato', value: r => label('side', r.side) },
    { label: 'Quantità', num: true, value: r => qty(r.quantity) },
    { label: 'Limite', num: true, value: r => price(r.symbol, r.limitPrice) },
    { label: 'Stop', num: true, value: r => (r.stopPrice == null ? null : price(r.symbol, r.stopPrice)) },
    { label: 'Scopo', value: r => label('purpose', r.purpose) },
    { label: 'Motivo', value: r => r.reason },
    { label: 'Stato', value: r => label('orderState', r.state) },
    { label: 'SIM', value: r => (r.isPaper ? h('span', { class: 'badge', text: 'SIM' }) : '') },
  ], rows), { signal, isEmpty: d => !d?.length, emptyText: 'Nessun ordine.' });

  let timer = null;
  on('order', () => {
    clearTimeout(timer);
    timer = setTimeout(() => { loadOrders(); loadPositions(); loadBalances(); }, 1000);
  }, signal);
  signal?.addEventListener('abort', () => clearTimeout(timer), { once: true });

  on('status', s => syncRemove(s), signal);
  syncRemove(currentStatus());
  on('reconnect', () => { loadMode(); loadBalances(); loadPositions(); loadOrders(); }, signal);
  function reloadAll() { loadMode(); loadConnection(); loadRules(); loadBalances(); loadPositions(); loadOrders(); }
  await Promise.all([loadMode(), loadConnection(), loadRules(), loadBalances(), loadPositions(), loadOrders()]);
}

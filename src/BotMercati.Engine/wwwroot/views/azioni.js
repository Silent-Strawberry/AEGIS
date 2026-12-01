// Azioni: suggested orders (executed by hand at the broker), portfolio, CSV import, rules, notifications, calendar.
import { get, post, put, patch, postRaw, secured, on, request } from '../api.js';
import { h, card, loadInto, table, field, textInput, select, checkbox, tabs, openModal, confirmModal, toast, errorList } from '../ui.js';
import { strategyEditor, symbolChips, parseSymbols, italianizeServerMessage } from '../strategy.js';
import { eur, eurSigned, qty, price, num, date, dateTime, time, label, tone, phaseTone, inputNumber, parseNumber, todayRome, romeMidnightUtc, currencyOf, isStale, TAX_NOTE } from '../format.js';

export const title = 'Azioni';

const STALE_SEC = 1200;
const mark = ok => (ok ? '✔' : '✖');
const norm = s => (s ?? '').trim().toLowerCase();
const DELAYED = s => /\.mi$/i.test(s);
const TELEGRAM_STEPS = [
  'In Telegram apri @BotFather, invia /newbot e scegli un nome; il nome utente deve finire con "bot".',
  'BotFather risponde con il token (es. 123456789:AA…): incollalo in "Token del bot".',
  'Apri la chat con il tuo nuovo bot e premi Avvia.',
  'Per il chat id scrivi a @userinfobot: risponde con il tuo "Id" (un numero). Incollalo in "Chat id".',
  'Salva e premi "Invia prova": deve arrivare "Test Bot Mercati: notifiche Telegram attive."',
  'Il bot risponde solo a questa chat. Comandi: /stato e /stop; sugli ordini suggeriti trovi i pulsanti Eseguito e Ignora. La modalità REALE e i limiti non si cambiano da Telegram.',
];

/** Final review F20: the suggestion tabs (Scaduti can still be confirmed for 7 days). */
export const SUGGESTION_TABS = [{ id: 'pending', label: 'In attesa' }, { id: 'executed', label: 'Eseguiti' }, { id: 'expired', label: 'Scaduti' }, { id: 'ignored', label: 'Ignorati' }];
/** Final review M20: the price field names the instrument's currency. */
export const priceLabel = symbol => `Prezzo (${currencyOf(symbol) === 'EUR' ? '€' : 'USD'})`;
/** Final review residual R2: the import reads every price as euro, so the hint says so (a USD broker export must be converted first). */
export const CSV_HINT = 'Formato: Simbolo;Quantità;Prezzo medio (€);Data;Commissioni (€). Data e Commissioni sono facoltative; i prezzi in dollari vanno convertiti in euro prima dell\'importazione. '
  + 'Con il separatore ; numeri all\'italiana come 1.234,56; con il separatore , numeri semplici senza punti delle migliaia (1234.56).';
/** Final review M20/F21: the execution day as an instant (12:00 in Rome); today → null (the engine uses now, or the validity end of an expired order). */
export function executedAtFor(day, today = todayRome()) {
  if (!day || day === today) return null;
  return new Date(Date.parse(romeMidnightUtc(day)) + 12 * 3600 * 1000).toISOString();
}

export async function mount(root, { signal } = {}) {
  const opts = { quiet: true, signal };
  const sugCard = card('Ordini suggeriti');
  const pfCard = card('Portafoglio');
  const rulesCard = card('Regole azioni');
  const notifyCard = card('Notifiche');
  const calCard = card('Borsa e calendario');
  root.append(sugCard.el, pfCard.el, rulesCard.el, notifyCard.el, calCard.el);

  // ---------------- ordini suggeriti ----------------
  let sugState = 'pending';
  const sugBody = h('div');
  const sugTabs = tabs(SUGGESTION_TABS, 'pending', id => { sugState = id; loadSuggestions(); });
  sugCard.body.append(sugTabs, sugBody);
  const SUG_EMPTY = { pending: 'Nessun ordine in attesa.', executed: 'Nessun ordine eseguito.', expired: 'Nessun ordine scaduto.', ignored: 'Nessun ordine ignorato.' };

  function afterAnswerError(e) {
    // returns true when the flow is over (the list is reloaded)
    if (e.status === 409) { toast(e.code === 'expired' ? e.message : e.code === 'not_executed' ? e.message : 'Ordine già confermato o ignorato.', 'warn'); loadSuggestions(); return true; }
    if (e.status === 404) { toast(e.message, 'error'); loadSuggestions(); return true; }
    return false;
  }
  // final review F20/F21/M20: one modal for executing (also an expired order) and for correcting an executed one
  async function execution(s, { correct = false } = {}) {
    let error = '';
    const day = s.executedAt ? todayRome(Date.parse(s.executedAt)) : (s.state === 'expired' ? todayRome(Date.parse(s.validUntil)) : todayRome());
    let v = correct
      ? { price: inputNumber(s.executedPrice), quantity: inputNumber(s.executedQuantity, 8), fees: inputNumber(s.executedFeesEur, 2), day }
      : { price: inputNumber(s.limitPrice), quantity: inputNumber(s.quantity, 8), fees: inputNumber(s.feeEstimateEur, 2), day };
    for (;;) {
      const r = await openModal({
        title: correct ? 'Correggi esecuzione' : 'Conferma esecuzione sul broker',
        text: `${label('side', s.side)} ${s.symbol}: ${correct ? 'inserisci i valori corretti dell\'esecuzione.' : 'inserisci i valori reali dell\'esecuzione.'}`, error,
        fields: [{ name: 'price', label: priceLabel(s.symbol), value: v.price }, { name: 'quantity', label: 'Quantità', value: v.quantity },
          { name: 'fees', label: 'Commissioni (€)', value: v.fees }, { name: 'day', label: 'Data esecuzione', type: 'date', value: v.day }],
        validate: x => {
          const p = parseNumber(x.price); const q = parseNumber(x.quantity); const f = parseNumber(x.fees);
          if (p === null || p <= 0) return 'Prezzo non valido.';
          if (q === null || q <= 0) return 'Quantità non valida.';
          if (f === null || f < 0) return 'Commissioni non valide.';
          if (!x.day) return 'Data di esecuzione mancante.';
          return null;
        },
      });
      if (!r) return;
      v = { price: r.values.price, quantity: r.values.quantity, fees: r.values.fees, day: r.values.day };
      const body = { price: parseNumber(v.price), quantity: parseNumber(v.quantity), feesEur: parseNumber(v.fees) };
      const at = executedAtFor(v.day);
      if (at) body.executedAt = at;
      try {
        await post(`/api/stocks/suggestions/${s.id}/${correct ? 'correct' : 'executed'}`, body, { quiet: true });
        toast(correct ? 'Esecuzione corretta.' : 'Esecuzione registrata.', 'success');
        loadSuggestions(); loadPortfolio();
        return;
      } catch (e) {
        if (e.code === 'unauthorized' || e.code === 'aborted') return;
        if (afterAnswerError(e)) return;
        error = e.message;
      }
    }
  }
  const markExecuted = s => execution(s);
  async function ignore(s) {
    if (!(await confirmModal({ title: 'Ignora ordine', text: 'Ignorare questo ordine suggerito?', confirmLabel: 'Ignora' }))) return;
    try { await post(`/api/stocks/suggestions/${s.id}/ignore`, undefined, { quiet: true }); loadSuggestions(); }
    catch (e) { if (e.code === 'unauthorized' || e.code === 'aborted') return; if (!afterAnswerError(e)) toast(e.message, 'error'); }
  }
  const loadSuggestions = () => loadInto(sugBody, () => get(`/api/stocks/suggestions?state=${sugState}`, opts), rows => {
    const now = Date.now();
    const expired = r => r.state === 'pending' && Date.parse(r.validUntil) < now;
    const cols = [
      { label: 'Creato', value: r => dateTime(r.createdAt) },
      { label: 'Titolo', value: r => r.symbol },
      { label: 'Lato', value: r => label('side', r.side) },
      { label: 'Quantità', num: true, value: r => qty(r.quantity) },
      { label: 'Prezzo limite', num: true, value: r => price(r.symbol, r.limitPrice) },
      { label: 'Stop da impostare sul broker', num: true, value: r => (r.brokerStopPrice == null ? null : price(r.symbol, r.brokerStopPrice)) },
      { label: 'Valido fino a', value: r => h('span', null, dateTime(r.validUntil), expired(r) ? ' scaduto' : '') },
      { label: 'Motivo', value: r => r.reason },
      { label: 'Tasse stimate', num: true, value: r => eur(r.taxEstimateEur) },
      { label: 'Commissioni stimate', num: true, value: r => eur(r.feeEstimateEur) },
      // final review M22: only a pending order's data can be stale; an answered one keeps the time it was made with
      { label: 'Dato delle', value: r => h('span', { class: r.state === 'pending' && isStale(r.dataAsOf, STALE_SEC) ? 'stale' : '', text: time(r.dataAsOf) }) },
    ];
    if (sugState === 'executed') {   // final review F21: what was recorded, and its correction
      cols.push({ label: 'Eseguito a', num: true, value: r => price(r.symbol, r.executedPrice) },
        { label: 'Quantità eseguita', num: true, value: r => qty(r.executedQuantity) },
        { label: 'Commissioni', num: true, value: r => eur(r.executedFeesEur) },
        { label: 'Data esecuzione', value: r => dateTime(r.executedAt) },
        { label: '', value: r => h('button', { class: 'btn btn-ghost', attrs: { type: 'button' }, text: 'Correggi', on: { click: () => execution(r, { correct: true }) } }) });
    }
    if (sugState === 'pending') {
      cols.push({ label: '', value: r => h('div', { class: 'row-actions' },
        h('button', { class: 'btn btn-primary', attrs: { type: 'button' }, text: 'Eseguito', on: { click: () => markExecuted(r) } }),
        h('button', { class: 'btn btn-ghost', attrs: { type: 'button' }, text: 'Ignora', on: { click: () => ignore(r) } })) });
    }
    if (sugState === 'expired') {   // final review F20: a sale made before the close and confirmed later
      cols.push({ label: '', value: r => h('button', { class: 'btn btn-primary', attrs: { type: 'button' }, text: 'Eseguito', on: { click: () => markExecuted(r) } }) });
    }
    return [table(cols, rows, { rowClass: r => (expired(r) ? 'muted' : '') }), h('div', { class: 'hint', text: `Tasse stimate: ${TAX_NOTE}` })];
  }, { signal, isEmpty: d => !d?.length, emptyText: SUG_EMPTY[sugState] });
  on('suggestion', s => {
    loadSuggestions();   // final review F20/F21: expiries, answers and corrections move rows between tabs
    if (s?.state === 'pending') toast(`Nuovo ordine suggerito: ${label('side', s.side)} ${s.symbol}`);
  }, signal);

  // ---------------- portafoglio ----------------
  const pfTable = h('div');
  const importBox = h('div');
  async function toggleManaged(p, cb) {
    if (cb.checked && !(await confirmModal({ title: 'Gestita dal bot', text: `Il bot potrà suggerire vendite (stop, prese di profitto) per ${p.symbol}.`, confirmLabel: 'Attiva' }))) { cb.checked = false; return; }
    const wanted = cb.checked;
    cb.disabled = true;
    try { await patch(`/api/stocks/portfolio/${p.id}`, { managedByBot: wanted }); p.managedByBot = wanted; }
    catch { cb.checked = !wanted; }
    finally { cb.disabled = false; }
  }
  const loadPortfolio = () => loadInto(pfTable, () => get('/api/stocks/portfolio', opts), rows => table([
    { label: 'Titolo', value: r => r.symbol },
    { label: 'Quantità', num: true, value: r => qty(r.quantity) },
    { label: 'Costo medio', num: true, value: r => eur(r.averageCostEur) },
    { label: 'Ultimo', num: true, value: r => price(r.symbol, r.last) },
    { label: 'Valore', num: true, value: r => eur(r.valueEur) },
    { label: 'P&L', num: true, value: r => h('span', { class: tone(r.pnlEur), text: eurSigned(r.pnlEur) }) },
    { label: 'Gestita dal bot', value: r => {
      const cb = h('input', { attrs: { type: 'checkbox', 'aria-label': `Gestita dal bot: ${r.symbol}` } });
      cb.checked = !!r.managedByBot;
      cb.addEventListener('change', () => toggleManaged(r, cb));
      return cb;
    } },
    { label: 'Dato delle', value: r => (r.asOf ? `${time(r.asOf)}${DELAYED(r.symbol) ? ' · ritardo ~15 min' : ''}` : null) },
    { label: '', value: r => h('div', { class: 'row-actions' },   // final review F22
      h('button', { class: 'btn btn-ghost', attrs: { type: 'button' }, text: 'Modifica', on: { click: () => editHolding(r) } }),
      h('button', { class: 'btn btn-ghost', attrs: { type: 'button' }, text: 'Registra vendita', on: { click: () => recordSale(r) } }),
      h('button', { class: 'btn btn-ghost', attrs: { type: 'button' }, text: 'Rimuovi', on: { click: () => removeHolding(r) } })) },
  ], rows, { rowClass: r => (r.stale ? 'stale' : '') }), { signal, isEmpty: d => !d?.length, emptyText: 'Nessuna posizione: aggiungila a mano o importa un CSV.' });

  // ---------------- final review F22: edit, sale, removal ----------------
  async function editHolding(p) {
    let error = '';
    let v = { quantity: inputNumber(p.quantity, 8), cost: inputNumber(p.averageCostEur, 4), day: todayRome() };
    for (;;) {
      const r = await openModal({
        title: `Modifica ${p.symbol}`, text: 'Quantità e prezzo medio in euro come risultano al broker; le tasse useranno questi valori.', error,
        fields: [{ name: 'quantity', label: 'Quantità', value: v.quantity }, { name: 'cost', label: 'Prezzo medio (€)', value: v.cost }],
        validate: x => {
          const q = parseNumber(x.quantity); const c = parseNumber(x.cost);
          if (q === null || q <= 0) return 'Quantità non valida.';
          if (c === null || c < 0) return 'Prezzo medio non valido.';
          return null;
        },
      });
      if (!r) return;
      v = { ...v, quantity: r.values.quantity, cost: r.values.cost };
      try {
        await patch(`/api/stocks/portfolio/${p.id}`, { quantity: parseNumber(v.quantity), averageCostEur: parseNumber(v.cost) }, { quiet: true });
        toast(`${p.symbol} aggiornato.`, 'success'); loadPortfolio(); return;
      } catch (e) { if (e.code === 'unauthorized' || e.code === 'aborted') return; error = e.message; }
    }
  }
  async function recordSale(p) {
    let error = '';
    let v = { quantity: inputNumber(p.quantity, 8), price: '', fees: '0', day: todayRome() };
    for (;;) {
      const r = await openModal({
        title: `Registra vendita di ${p.symbol}`, text: 'Una vendita fatta al broker fuori dagli ordini suggeriti: il bot calcola plusvalenza e tasse.', error,
        fields: [{ name: 'quantity', label: 'Quantità venduta', value: v.quantity }, { name: 'price', label: priceLabel(p.symbol), value: v.price },
          { name: 'fees', label: 'Commissioni (€)', value: v.fees }, { name: 'day', label: 'Data', type: 'date', value: v.day }],
        validate: x => {
          const q = parseNumber(x.quantity); const pr = parseNumber(x.price); const f = parseNumber(x.fees);
          if (q === null || q <= 0) return 'Quantità non valida.';
          if (pr === null || pr <= 0) return 'Prezzo non valido.';
          if (f === null || f < 0) return 'Commissioni non valide.';
          if (!x.day) return 'Data mancante.';
          return null;
        },
      });
      if (!r) return;
      v = { quantity: r.values.quantity, price: r.values.price, fees: r.values.fees, day: r.values.day };
      try {
        await post(`/api/stocks/portfolio/${p.id}/sale`, { quantity: parseNumber(v.quantity), price: parseNumber(v.price), feesEur: parseNumber(v.fees), date: v.day }, { quiet: true });
        toast('Vendita registrata.', 'success'); loadPortfolio(); return;
      } catch (e) { if (e.code === 'unauthorized' || e.code === 'aborted') return; error = e.message; }
    }
  }
  async function removeHolding(p) {
    if (!(await confirmModal({ title: `Rimuovere ${p.symbol}?`, text: 'La posizione esce dal portafoglio del bot (non vende nulla al broker). Per una vendita usa "Registra vendita".', confirmLabel: 'Rimuovi' }))) return;
    try { await request('DELETE', `/api/stocks/portfolio/${p.id}`, undefined, { quiet: true }); toast(`${p.symbol} rimosso.`, 'success'); loadPortfolio(); }
    catch (e) { if (e.code !== 'unauthorized' && e.code !== 'aborted') toast(e.message, 'error'); }
  }

  const f = { symbol: textInput({ placeholder: 'ENI.MI' }), quantity: textInput({ inputmode: 'decimal' }), cost: textInput({ inputmode: 'decimal' }),
    date: textInput({ type: 'date', value: todayRome() }), fees: textInput({ inputmode: 'decimal', value: '0' }) };
  const addErr = h('div');
  async function addHolding() {
    addErr.replaceChildren();
    const errors = [];
    const sym = parseSymbols(f.symbol.value, 'stock');
    if (sym.errors.length) errors.push(...sym.errors); else if (sym.symbols.length !== 1) errors.push('Titolo: indica un solo simbolo, es. ENI.MI');
    const q = parseNumber(f.quantity.value); const c = parseNumber(f.cost.value); const fees = parseNumber(f.fees.value);
    if (q === null || q <= 0) errors.push('Quantità: numero maggiore di 0');
    if (c === null || c < 0) errors.push('Prezzo medio (€): numero maggiore o uguale a 0');
    if (!f.date.value) errors.push('Data: obbligatoria');
    if (fees === null || fees < 0) errors.push('Commissioni (€): numero maggiore o uguale a 0');
    if (errors.length) { addErr.append(errorList(errors)); return; }
    try {
      await post('/api/stocks/portfolio', { symbol: sym.symbols[0], quantity: q, unitCostEur: c, date: f.date.value, feesEur: fees }, { signal });   // a 422 (e.g. another "Gestita dal bot" flag) is toasted
      toast(`${sym.symbols[0]} aggiunto al portafoglio.`, 'success');
      f.symbol.value = ''; f.quantity.value = ''; f.cost.value = ''; f.fees.value = '0';
      loadPortfolio();
    } catch { /* toasted by post */ }
  }
  const fileIn = h('input', { attrs: { type: 'file', accept: '.csv,text/csv', 'aria-label': 'File CSV' } });
  const importMode = select([{ value: 'add', label: 'Aggiungi alle posizioni' }, { value: 'snapshot', label: 'Sostituisci con il file (posizioni importate da CSV)' }], 'add');
  async function importCsv() {
    const file = fileIn.files?.[0];
    if (!file) { toast('Scegli un file CSV.', 'warn'); return; }
    try {
      const r = await postRaw(`/api/stocks/portfolio/import?mode=${importMode.value}`, file, 'text/csv', { timeoutMs: 120000, signal });
      importBox.replaceChildren(h('div', null,
        h('div', { class: r.errors?.length ? 'warn' : 'gain', text: `Importati ${num(r.imported, 0)} titoli.` }),
        ...(r.warnings ?? []).map(w => h('div', { class: 'warn', text: w })),
        r.errors?.length ? table([{ label: 'Riga', num: true, value: e => num(e.row, 0) }, { label: 'Problema', value: e => e.message }], r.errors) : null));
      fileIn.value = '';
      loadPortfolio();
    } catch { /* toasted by postRaw */ }
  }
  pfCard.body.append(
    pfTable,
    h('div', { class: 'hint', text: 'Le posizioni aggiunte o importate sono solo monitorate finché non attivi "Gestita dal bot".' }),
    h('h4', { class: 'sub-title', text: 'Aggiungi a mano' }),
    h('div', { class: 'form-grid' }, field('Titolo', f.symbol), field('Quantità', f.quantity), field('Prezzo medio (€)', f.cost), field('Data', f.date), field('Commissioni (€)', f.fees)),
    addErr, h('div', { class: 'form-actions' }, h('button', { class: 'btn', attrs: { type: 'button' }, text: 'Aggiungi', on: { click: addHolding } })),
    h('h4', { class: 'sub-title', text: 'Importa CSV' }),
    h('div', { class: 'hint', text: CSV_HINT }),
    h('div', { class: 'hint', text: 'Esempio: ENI.MI;1.200;13,456;15/03/2025;2,95' }),
    h('div', { class: 'form-actions' }, fileIn, importMode, h('button', { class: 'btn', attrs: { type: 'button' }, text: 'Importa CSV', on: { click: importCsv } })),
    importBox);

  // ---------------- regole azioni ----------------
  const loadRules = () => loadInto(rulesCard.body, () => get('/api/stocks/settings', opts), s => {
    const budget = textInput({ value: inputNumber(s.budgetEur, 2), inputmode: 'decimal' });
    const cats = s.taxCategories ?? {};
    const pick = cat => Object.entries(cats).filter(([, v]) => v === cat).map(([k]) => k);
    const watch = symbolChips({ market: 'stock', initial: s.watchlist ?? [], placeholder: 'ENI.MI' });
    const funds = symbolChips({ market: 'stock', initial: pick('fund'), placeholder: 'es. SWDA.MI' });
    const bonds = symbolChips({ market: 'stock', initial: pick('govBond'), placeholder: 'es. BTP.MI' });
    const editor = strategyEditor(s.strategy, { market: 'stock' });
    const regime = select(['amministrato', 'dichiarativo'].map(v => ({ value: v, label: label('regime', v) })), s.regime);
    const errBox = h('div');
    async function save() {
      errBox.replaceChildren();
      const errors = [];
      const b = parseNumber(budget.value);
      if (b === null || b < 0) errors.push('Budget del bot: numero maggiore o uguale a 0');
      const w = watch.read(); const fd = funds.read(); const bd = bonds.read(); const st = editor.read();
      errors.push(...w.errors, ...fd.errors, ...bd.errors, ...st.errors);
      for (const x of fd.symbols) if (bd.symbols.includes(x)) errors.push(`${x}: non può essere sia ETF o fondo sia Titolo di Stato`);
      if (errors.length) { errBox.append(errorList(errors)); return; }
      const taxCategories = {};
      for (const x of fd.symbols) taxCategories[x] = 'fund';
      for (const x of bd.symbols) taxCategories[x] = 'govBond';
      try {
        const res = await secured('PUT', '/api/stocks/settings', { budgetEur: b, watchlist: w.symbols, strategy: st.value, regime: regime.value, taxCategories },
          { title: 'Salvare le regole azioni?', quiet: true });
        if (res === null) return;
        toast('Regole azioni salvate.', 'success');
        for (const x of res.warnings ?? []) toast(x, 'warn');   // final review F15
        loadRules();
      } catch (e) {
        if (e.code === 'unauthorized' || e.code === 'aborted') return;
        const msg = italianizeServerMessage(e.message);
        errBox.append(errorList([msg])); toast(msg, 'error');
      }
    }
    return [
      h('div', { class: 'form-grid' }, field('Budget del bot (€)', budget), field('Regime fiscale', regime)),
      h('h4', { class: 'sub-title', text: 'Watchlist' }), watch.el,
      h('h4', { class: 'sub-title', text: 'ETF e fondi (guadagni = redditi di capitale)' }), funds.el,
      h('h4', { class: 'sub-title', text: 'Titoli di Stato (12,5%)' }), bonds.el,
      h('div', { class: 'hint', text: 'I simboli in nessuno dei due elenchi sono trattati come azioni (strumenti finanziari, 26%).' }),
      h('h4', { class: 'sub-title', text: 'Strategia' }), editor.el,
      errBox,
      h('div', { class: 'form-actions' }, h('button', { class: 'btn btn-primary', attrs: { type: 'button' }, text: 'Salva', on: { click: save } })),
    ];
  }, { signal });

  // ---------------- notifiche ----------------
  const loadNotify = () => loadInto(notifyCard.body, () => get('/api/notify', opts), n => {
    const t = n.telegram ?? {}; const m = n.email ?? {};
    const tgOn = checkbox('Attiva', t.enabled);
    const chat = textInput({ value: t.chatId ?? '' });
    const token = textInput({ type: 'password', placeholder: t.tokenSet ? 'impostato' : 'non impostato', autocomplete: 'new-password' });
    const mailOn = checkbox('Attiva', m.enabled);
    const host = textInput({ value: m.host ?? '' });
    const port = textInput({ value: String(m.port ?? 587), inputmode: 'numeric' });
    const user = textInput({ value: m.user ?? '' });
    const to = textInput({ value: m.to ?? '' });
    const smtpPw = textInput({ type: 'password', placeholder: m.passwordSet ? 'impostato' : 'non impostato', autocomplete: 'new-password' });
    const errBox = h('div'); const testBox = h('div');

    async function saveNotify() {
      errBox.replaceChildren();
      const p = parseNumber(port.value);
      if (p === null || !Number.isInteger(p) || p < 1 || p > 65535) { errBox.append(errorList(['Porta: intero da 1 a 65535'])); return; }
      const body = {
        telegram: { enabled: tgOn.input.checked, chatId: chat.value.trim() },
        email: { enabled: mailOn.input.checked, host: host.value.trim(), port: p, user: user.value.trim(), to: to.value.trim() },
        telegramToken: token.value.trim() || null, smtpPassword: smtpPw.value || null,
      };
      // the server also wants the app password when a stored SMTP password would be pointed at another server or user (R5)
      const retarget = m.passwordSet && (norm(host.value) !== norm(m.host) || norm(user.value) !== norm(m.user));
      try {
        if (body.telegramToken !== null || body.smtpPassword !== null || retarget) {
          const res = await secured('PUT', '/api/notify', body, {
            title: 'Salvare le notifiche?', text: retarget && body.smtpPassword === null ? 'Cambiando server o utente la password SMTP salvata richiede la conferma con la password dell\'app.' : 'Token e password vengono cifrati su questo PC e non sono mai mostrati.',
          });
          if (res === null) return;
        } else await put('/api/notify', body);
        toast('Notifiche salvate.', 'success');
        loadNotify();
      } catch { /* the helpers toasted the message */ }
    }
    async function removeSecret(name, ask, done) {
      try {
        const res = await secured('PUT', '/api/notify', { [name]: '' }, { title: ask });
        if (res === null) return;
        toast(done);
        loadNotify();
      } catch { /* toasted */ }
    }
    async function sendTest() {
      testBox.replaceChildren(h('div', { class: 'loading' }, h('span', { class: 'spinner' }), 'Invio…'));
      try {
        const r = await post('/api/notify/test', undefined, { timeoutMs: 60000, signal });
        testBox.replaceChildren(
          h('div', { class: r.telegram.ok ? 'gain' : 'warn', text: `Telegram: ${mark(r.telegram.ok)} ${r.telegram.message}` }),
          h('div', { class: r.email.ok ? 'gain' : 'warn', text: `Email: ${mark(r.email.ok)} ${r.email.message}` }));
      } catch { testBox.replaceChildren(); }
    }
    return [
      h('h4', { class: 'sub-title', text: 'Telegram' }),
      h('div', { class: 'form-grid' }, tgOn, field('Chat id', chat), field('Token del bot', token)),
      h('div', { class: 'form-actions' }, h('button', { class: 'btn btn-ghost', text: 'Rimuovi token', attrs: { type: 'button', disabled: !t.tokenSet }, on: { click: () => removeSecret('telegramToken', 'Rimuovere il token Telegram?', 'Token Telegram rimosso.') } })),
      h('h4', { class: 'sub-title', text: 'Email' }),
      h('div', { class: 'form-grid' }, mailOn, field('Server SMTP', host), field('Porta', port), field('Utente', user), field('Destinatario', to), field('Password SMTP', smtpPw)),
      h('div', { class: 'hint', text: 'Per Gmail serve una "password per le app".' }),
      h('div', { class: 'form-actions' }, h('button', { class: 'btn btn-ghost', text: 'Rimuovi password', attrs: { type: 'button', disabled: !m.passwordSet }, on: { click: () => removeSecret('smtpPassword', 'Rimuovere la password SMTP?', 'Password SMTP rimossa.') } })),
      errBox,
      h('div', { class: 'form-actions' },
        h('button', { class: 'btn btn-primary', attrs: { type: 'button' }, text: 'Salva', on: { click: saveNotify } }),
        h('button', { class: 'btn', attrs: { type: 'button' }, text: 'Invia prova', on: { click: sendTest } })),
      h('div', { class: 'hint', text: 'La prova usa le impostazioni salvate.' }),
      testBox,
      h('details', { class: 'help' }, h('summary', { text: 'Come configurare Telegram' }), h('ol', null, TELEGRAM_STEPS.map(x => h('li', { text: x })))),
    ];
  }, { signal });

  // ---------------- borsa e calendario ----------------
  const loadCalendar = () => loadInto(calCard.body, () => get('/api/stocks/calendar', opts), c => {
    const today = todayRome();
    const venue = (name, v) => h('div', { class: 'venue' },
      h('div', { class: 'venue-head' }, h('strong', { text: name }),
        h('span', { class: 'pill' }, h('span', { class: `dot ${phaseTone(v.phase)}` }), label('phase', v.phase))),
      h('div', { text: `Prossima apertura ${dateTime(v.nextOpen)}` }),
      h('div', { class: 'muted', text: `Prossime festività: ${(v.holidays ?? []).filter(d => d >= today).slice(0, 5).map(date).join(', ') || '—'}` }));
    return [
      h('div', { class: 'venues' }, venue('Borsa Italiana', c.borsaItaliana), venue('NYSE', c.nyse)),
      h('div', { text: `Ultimo giorno per vendere con regolamento nel ${today.slice(0, 4)}: Milano ${date(c.lastMilanTradeDateThisYear)}, NYSE ${date(c.lastNyseTradeDateThisYear)}` }),
      h('div', { class: 'hint', text: 'Milano: dati in ritardo di ~15 min.' }),
    ];
  }, { signal });

  on('reconnect', () => { loadSuggestions(); loadPortfolio(); loadCalendar(); }, signal);
  await Promise.all([loadSuggestions(), loadPortfolio(), loadRules(), loadNotify(), loadCalendar()]);
}

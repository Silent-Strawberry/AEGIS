// Simulazioni: backtest form and results, Storico, paper trading.
import { get, post, secured, on, refreshStatus, currentStatus } from '../api.js';
import { h, btn, card, loadInto, table, field, textInput, checkbox, toast, errorList } from '../ui.js';
import { strategyEditor, parseSymbols, symbolTokens, italianizeServerMessage } from '../strategy.js';
import { autoRedraw, equityChart } from '../charts.js';
import { eur, num, pct, qty, price, date, dateTime, label, todayRome, parseNumber, toFraction, TAX_NOTE } from '../format.js';

export const title = 'Simulazioni';

const TRADES_SHOWN = 200;
const MAX_YEARS = 15;

/** P48: the Verifica marker comes from the shown result, never from the form. */
export function splitIndexOf(r) {
  if (r?.outOfSample && typeof r.inSampleFraction === 'number' && r.inSampleFraction < 1 && Array.isArray(r.equity)) return Math.floor(r.equity.length * r.inSampleFraction);
  return undefined;
}
/** The market of the typed symbols (U12: the strategy.js tokenizer): crypto only when every symbol is a …/EUR pair. */
export function marketOf(text) {
  const tokens = symbolTokens(text);
  return tokens.length && tokens.every(t => t.endsWith('/EUR')) ? 'crypto' : 'stock';
}
/** A 'YYYY-MM-DD' day moved by n years; 29 February becomes 28 February, as .NET AddYears does. */
export function addYears(day, n) {
  const [y, m, d] = day.split('-').map(Number);
  const last = new Date(Date.UTC(y + n, m, 0)).getUTCDate();
  return new Date(Date.UTC(y + n, m - 1, Math.min(d, last))).toISOString().slice(0, 10);
}
/**
 * U11, fix round 1 (4e): the simulated exchange's EUR balance from /api/crypto/balances: null (shown as —) only when the call
 * failed or the exchange could not be read (`message`); a missing EUR row is 0.
 */
export function paperEurBalance(balances) {
  if (!balances || balances.message) return null;
  const total = (balances.items ?? []).find(b => b.asset === 'EUR')?.total;
  return typeof total === 'number' ? total : 0;
}
/** U7: the server's date rules, checked before sending, with its Italian messages. Days are 'YYYY-MM-DD', `today` in Rome. */
export function backtestDateErrors(from, to, today) {
  if (!from || !to || from >= to) return ['La data iniziale deve precedere quella finale.'];
  const errors = [];
  if (to > today) errors.push('La data finale non può essere nel futuro.');
  if (from < addYears(to, -MAX_YEARS)) errors.push(`Il periodo può essere al massimo di ${MAX_YEARS} anni.`);
  return errors;
}

export async function mount(root, { signal } = {}) {
  const opts = { quiet: true, signal };
  const formCard = card('Backtest');
  const resultCard = card('Risultati');
  const historyCard = card('Storico');
  const paperCard = card('Paper trading');
  root.append(formCard.el, resultCard.el, historyCard.el, paperCard.el);

  // ---------------- risultati ----------------
  let chartAbort = null;
  let resultGen = 0;   // U7: the newest backtest or Storico load wins; a late one never overwrites it
  const resultBody = h('div', null, h('div', { class: 'empty', text: 'Lancia un backtest o aprine uno dallo Storico.' }));
  resultCard.body.append(resultBody);

  function showResult(r) {
    chartAbort?.abort();
    chartAbort = new AbortController();
    const sig = signal ? AbortSignal.any([signal, chartAbort.signal]) : chartAbort.signal;
    const s = r.stats ?? {}; const bh = r.buyAndHoldStats ?? {}; const oos = r.outOfSample ?? null;
    const kpi = (name, value) => h('div', { class: 'kpi' }, h('div', { class: 'kpi-label', text: name }), h('div', { class: 'kpi-value', text: value }));
    const canvas = h('canvas', { class: 'chart', attrs: { role: 'img', 'aria-label': 'Curva del capitale: strategia e compra e tieni' } });
    const wrap = h('div', { class: 'chart-wrap' }, canvas);
    const legend = h('div', { class: 'chart-legend hint' },
      h('span', { class: 'legend-item' }, h('span', { class: 'legend-swatch legend-strategy' }), 'Strategia'),
      h('span', { class: 'legend-item' }, h('span', { class: 'legend-swatch legend-bh' }), 'Compra e tieni (senza tasse)'));
    const statRows = [
      ['CAGR', x => pct(x.cagr)], ['Massimo drawdown', x => pct(x.maxDrawdown)], ['Sharpe', x => num(x.sharpe, 2)], ['Operazioni vincenti', x => pct(x.winRate, 0)],
      ['Esposizione media', x => pct(x.exposure, 0)], ['Numero di operazioni', x => num(x.tradeCount, 0)], ['Capitale finale', x => eur(x.finalEquity)],
    ];
    const cols = [{ label: 'Strategia', num: true, value: row => row[1](s) }, { label: 'Compra e tieni (senza tasse)', num: true, value: row => row[1](bh) }];
    if (oos) cols.push({ label: 'Periodo di verifica', num: true, value: row => row[1](oos) });
    const statsTable = table([{ label: '', value: row => row[0] }, ...cols], statRows);

    const trades = r.trades ?? [];
    let all = false;
    const tradesBox = h('div');
    const paintTrades = () => {
      const shown = all ? trades : trades.slice(0, TRADES_SHOWN);
      tradesBox.replaceChildren(table([
        { label: 'Data', value: t => date(t.time) }, { label: 'Simbolo', value: t => t.symbol }, { label: 'Lato', value: t => label('side', t.side) },
        { label: 'Quantità', num: true, value: t => qty(t.quantity) }, { label: 'Prezzo', num: true, value: t => price(t.symbol, t.price) },
        { label: 'Commissione', num: true, value: t => eur(t.fee) }, { label: 'Tasse', num: true, value: t => eur(t.taxEur) }, { label: 'Motivo', value: t => t.reason },
      ], shown, { emptyText: 'Nessuna operazione.' }));
      if (!all && trades.length > TRADES_SHOWN) tradesBox.append(h('div', { class: 'form-actions' }, btn(`Mostra tutte (${num(trades.length, 0)})`, () => { all = true; paintTrades(); })));
    };
    paintTrades();

    resultBody.replaceChildren(
      h('div', { class: 'grid-kpi' }, kpi('Rendimento annuo (CAGR)', pct(s.cagr)), kpi('Massimo drawdown', pct(s.maxDrawdown)), kpi('Sharpe', num(s.sharpe, 2)),
        kpi('Operazioni vincenti', pct(s.winRate, 0)), kpi('Capitale finale', eur(s.finalEquity))),
      wrap, legend,
      statsTable,
      ...(r.warnings ?? []).map(w => h('div', { class: 'banner banner-warn', text: w })),
      h('p', null, `Tasse pagate: ${eur(r.taxesPaidEur)}`, h('span', { class: 'hint', text: ` ${TAX_NOTE}` })),
      h('h4', { class: 'sub-title', text: 'Operazioni' }), tradesBox);
    // the canvas is attached before the first lineChart call (its tooltip lives in canvas.parentElement)
    const points = r.equity ?? [];
    const split = splitIndexOf(r);
    autoRedraw(canvas, () => equityChart(canvas, points, { splitIndex: split }), sig);
  }

  // ---------------- form ----------------
  const errBox = h('div');
  const loadForm = () => loadInto(formCard.body, () => get('/api/crypto/settings', opts), s => {
    const today = todayRome();
    const symbolsIn = textInput({ value: (s.watchlist ?? []).join(', ') });
    const fromIn = textInput({ type: 'date', value: addYears(today, -3) });
    const toIn = textInput({ type: 'date', value: today });
    fromIn.max = today; toIn.max = today;                                // U7: no future dates in the pickers
    const market = () => marketOf(symbolsIn.value);                      // U7: rebalance targets are checked against the symbols' market
    let editor = strategyEditor(s.strategy, { market });
    const editorBox = h('div', null, editor.el);
    const resetStrategy = async () => {
      try { const cur = await get('/api/crypto/settings', opts); editor = strategyEditor(cur.strategy, { market }); editorBox.replaceChildren(editor.el); }
      catch (e) { if (e.code !== 'aborted') toast(e.message, 'error'); }
    };
    const capital = textInput({ value: '10.000', inputmode: 'decimal' });
    const fee = textInput({ value: '0,25', inputmode: 'decimal' });
    const slip = textInput({ value: '0,1', inputmode: 'decimal' });
    const taxes = checkbox('Applica le tasse italiane', true);
    const regime = h('select', null, ['dichiarativo', 'amministrato'].map(v => h('option', { attrs: { value: v }, text: label('regime', v) })));
    const regimeFor = () => { regime.value = market() === 'crypto' ? 'dichiarativo' : 'amministrato'; };
    regimeFor();
    symbolsIn.addEventListener('change', regimeFor);
    const split = checkbox('Dividi in periodo di prova (70%) e di verifica (30%)', true);
    const run = h('button', { class: 'btn btn-primary', attrs: { type: 'button' }, text: 'Avvia backtest' });

    async function start() {
      errBox.replaceChildren();
      const errors = [];
      const parsed = parseSymbols(symbolsIn.value, market());
      errors.push(...parsed.errors);
      if (!parsed.errors.length && (parsed.symbols.length < 1 || parsed.symbols.length > 10)) errors.push('Da 1 a 10 simboli.');
      errors.push(...backtestDateErrors(fromIn.value, toIn.value, todayRome()));
      const cap = parseNumber(capital.value);
      if (cap === null || !(cap > 0)) errors.push('Capitale iniziale (€): numero maggiore di 0');
      const f = parseNumber(fee.value); const sl = parseNumber(slip.value);
      if (f === null || f < 0 || f >= 100) errors.push('Commissioni (%): valore da 0 a 99,99');
      if (sl === null || sl < 0 || sl >= 100) errors.push('Slippage (%): valore da 0 a 99,99');
      const st = editor.read(); errors.push(...st.errors);
      if (errors.length) { errBox.append(errorList(errors)); return; }
      const fraction = split.input.checked ? 0.7 : 1.0;
      run.disabled = true; run.replaceChildren(h('span', { class: 'spinner' }), ' Calcolo in corso…');
      const gen = ++resultGen;
      try {
        const r = await post('/api/sim/backtest', {
          symbols: parsed.symbols, from: fromIn.value, to: toIn.value, strategy: st.value, initialCapitalEur: cap, feeRate: toFraction(f), slippageRate: toFraction(sl),
          applyTaxes: taxes.input.checked, regime: regime.value, inSampleFraction: fraction,
        }, { timeoutMs: 180000, quiet: true, signal });
        if (gen === resultGen) { showResult(r); resultCard.el.scrollIntoView?.({ block: 'nearest' }); }
        loadHistory();
      } catch (e) {
        if (e.code === 'unauthorized' || e.code === 'aborted') return;
        const msg = italianizeServerMessage(e.message);                   // U7: C# field names in a 422 become the form's labels
        errBox.append(errorList([msg])); toast(msg, 'error');
      } finally { run.disabled = false; run.textContent = 'Avvia backtest'; }
    }
    run.addEventListener('click', start);
    return [
      h('div', { class: 'form-grid' },
        field('Simboli', symbolsIn, 'Es. BTC/EUR, ETH/EUR oppure ENI.MI, AAPL (da 1 a 10).'), field('Dal', fromIn), field('Al', toIn),
        field('Capitale iniziale (€)', capital), field('Commissioni (%)', fee, 'Bitvavo, commissione base taker.'), field('Slippage (%)', slip),
        field('Regime', regime)),
      h('h4', { class: 'sub-title', text: 'Strategia' }), editorBox,
      h('div', { class: 'form-actions' }, btn('Usa la strategia crypto attuale', resetStrategy)),
      h('div', { class: 'form-actions' }, taxes, split),
      errBox,
      h('div', { class: 'form-actions' }, run),
    ];
  }, { signal });

  // ---------------- storico ----------------
  const loadHistory = () => loadInto(historyCard.body, () => get('/api/sim/backtests', opts), rows => {
    const t = table([
      { label: 'Data', value: r => dateTime(r.createdAt) },
      { label: 'Simboli', value: r => (r.symbols ?? []).join(', ') },
      { label: 'Strategia', value: r => label('strategy', r.strategyKind) },
      { label: 'CAGR', num: true, value: r => pct(r.cagr) },
      { label: 'Max DD', num: true, value: r => pct(r.maxDrawdown) },
    ], rows);
    t.querySelectorAll('tbody tr').forEach((tr, i) => {
      tr.classList.add('clickable'); tr.tabIndex = 0;
      const open = async () => {
        const gen = ++resultGen;
        try {
          const r = await get(`/api/sim/backtests/${rows[i].id}`, opts);
          if (gen !== resultGen) return;
          showResult(r); resultCard.el.scrollIntoView?.({ block: 'nearest' });
        } catch (e) { if (e.code !== 'aborted') toast(e.message, 'error'); }
      };
      tr.addEventListener('click', open);
      tr.addEventListener('keydown', ev => { if (ev.key === 'Enter') { ev.preventDefault(); open(); } });
    });
    return t;
  }, { signal, isEmpty: d => !d?.length, emptyText: 'Nessun backtest ancora: lanciane uno qui sopra.' });

  // ---------------- paper trading ----------------
  // the reset form stays put; the info above it reloads on reconnect and when the SSE status changes mode, bot or engine start (U7)
  const paperInfo = h('div');
  const initial = textInput({ value: '10.000', inputmode: 'decimal' });
  const resetErr = h('div', { class: 'loss' });
  async function reset() {
    resetErr.textContent = '';
    const v = parseNumber(initial.value);
    if (v === null || !(v > 0)) { resetErr.textContent = 'Saldo virtuale iniziale (€): numero maggiore di 0'; return; }
    try {
      const res = await secured('POST', '/api/sim/paper/reset', { initialEur: v }, {
        title: 'Azzerare la simulazione?', text: 'Saldo, ordini e posizioni simulate vengono cancellati. Il conteggio dei 7 giorni riparte.', quiet: true,
      });
      if (res === null) return;
      toast('Simulazione azzerata.', 'success');
      await refreshStatus().catch(() => {});
      loadPaper();
    } catch (e) {
      if (e.code === 'unauthorized' || e.code === 'aborted') return;
      resetErr.textContent = e.message; toast(e.message, 'error');
    }
  }
  paperCard.body.append(paperInfo,
    h('div', { class: 'form-grid' }, field('Saldo virtuale iniziale (€)', initial)),
    resetErr,
    h('div', { class: 'form-actions' }, btn('Azzera simulazione', reset, 'btn-danger')));
  let shown = null; let failed = false;   // fix round 1 (4d): after a failed load, the next status event or reconnect retries
  const loadPaper = () => loadInto(paperInfo, async () => {
    failed = false;
    try {
      const status = currentStatus() ?? await refreshStatus();
      const paper = status?.mode !== 'live';
      const [hud, elig, balances] = await Promise.all([get('/api/hud', opts), get('/api/crypto/live-eligibility', opts),
        paper ? get('/api/crypto/balances', opts).catch(e => { if (e.code === 'aborted') throw e; return null; }) : null]);   // U11: '—' when unavailable
      return { status, hud, elig, balances };
    } catch (e) { if (e?.code !== 'aborted') failed = true; throw e; }
  }, ({ status, hud, elig, balances }) => {
    shown = status;
    const live = status?.mode === 'live';
    const days = (elig?.checks ?? []).find(c => c.id === 'paper7d');
    const eurBalance = paperEurBalance(balances);
    return [
      h('div', { class: 'inline-row' },
        h('span', { class: `pill ${live ? 'pill-live' : 'pill-paper'}`, text: live ? 'REALE' : 'SIMULAZIONE' }),
        h('span', { text: `Bot ${status?.running ? 'in funzione' : 'fermo'} · motore avviato il ${dateTime(status?.startedAt)}` })),
      // U11: the bot's own (budget) equity and the simulated exchange's EUR balance are two different figures
      live ? null : h('div', { text: `Patrimonio del bot (budget): ${eur(hud?.portfolio?.cryptoEur)}` }),
      live ? null : h('div', { text: `Saldo virtuale dell'exchange simulato: ${eur(eurBalance)}` }),
      h('div', { text: `Giorni di SIMULAZIONE validi per la modalità REALE: ${days?.detail ?? '—'}` }),
    ];
  }, { signal });
  on('reconnect', () => loadPaper(), signal);
  on('status', s => {
    if (!s) return;
    if (failed || (shown && (s.mode !== shown.mode || s.running !== shown.running || s.startedAt !== shown.startedAt))) loadPaper();
  }, signal);

  await Promise.all([loadForm(), loadHistory(), loadPaper()]);
}

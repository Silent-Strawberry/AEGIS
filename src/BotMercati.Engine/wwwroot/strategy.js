// Strategy editor: field <-> StrategyConfig conversion, validation and the form. Pure functions first, DOM only inside functions.
import { h, field, select, textInput } from './ui.js';
import { inputNumber, parseNumber, label, toPercent, toFraction } from './format.js';

export const TREND_DEFAULTS = {
  smaLong: 200, smaShort: 50, rsiPeriod: 14, rsiMaxEntry: 75, atrPeriod: 14, atrStopMultiplier: 3, momentumLookback: 126,
  riskPerTrade: 0.01, maxPositionWeight: 0.10, belowSmaSellFraction: 0.5, takeProfitR: [2, 3], takeProfitFraction: 1 / 3, emergencyStopFactor: 2,
};
export const TP_FRACTION_LABEL = 'Frazione venduta a ogni presa di profitto';
const TP_R_LABEL = 'Prese di profitto (R)';
const TP_R_ERROR = 'Prese di profitto (R): fino a 3 numeri crescenti, es. 2; 3';
const FRACTIONS = [['1/2', 0.5], ['1/3', 1 / 3], ['1/4', 0.25]];
const KINDS = ['trend', 'pac', 'rebalance'];

// pct fields are shown x100 and sent /100; ranges are inclusive
export const TREND_FIELDS = [
  { key: 'smaLong', label: 'Media lunga (giorni)', type: 'int', min: 20, max: 400 },
  { key: 'smaShort', label: 'Media corta (giorni)', type: 'int', min: 5, max: 200 },
  { key: 'rsiPeriod', label: 'Periodo RSI', type: 'int', min: 2, max: 50 },
  { key: 'rsiMaxEntry', label: 'RSI massimo per entrare', type: 'num', min: 50, max: 100 },
  { key: 'atrPeriod', label: 'Periodo ATR', type: 'int', min: 2, max: 50 },
  { key: 'atrStopMultiplier', label: 'Stop a k × ATR', type: 'num', min: 1, max: 10 },
  { key: 'momentumLookback', label: 'Momentum (giorni di Borsa)', type: 'int', min: 20, max: 300 },
  { key: 'riskPerTrade', label: 'Rischio per operazione (% del budget)', type: 'pct', min: 0.1, max: 5 },
  { key: 'maxPositionWeight', label: 'Peso massimo per posizione (%)', type: 'pct', min: 1, max: 100 },
  { key: 'belowSmaSellFraction', label: 'Vendita sotto la media lunga (% della posizione)', type: 'pct', min: 0, max: 100 },
  { key: 'emergencyStopFactor', label: 'Stop di emergenza (× distanza stop)', type: 'num', min: 1.5, max: 5 },
];
const PAC_AMOUNT_LABEL = 'Importo PAC (€)';
const PAC_DAYS_LABEL = 'Ogni quanti giorni';
const ABS_BAND_LABEL = 'Banda assoluta (punti %)';
const REL_BAND_LABEL = 'Banda relativa (%)';

const rangeError = (d) => `${d.label}: ${d.type === 'int' ? 'intero' : 'valore'} da ${inputNumber(d.min)} a ${inputNumber(d.max)}`;
const near = (a, b) => Math.abs(a - b) < 1e-9;

// ---------------- server -> fields ----------------
export function strategyToFields(cfg) {
  // P65: the server stores an explicit default object (takeProfitR null, 28-digit fraction): overlay only its non-null members
  const t = { ...TREND_DEFAULTS };
  if (cfg?.trend) for (const [k, v] of Object.entries(cfg.trend)) if (v !== null && v !== undefined && Object.hasOwn(TREND_DEFAULTS, k)) t[k] = v;
  const trend = {};
  for (const d of TREND_FIELDS) trend[d.key] = inputNumber(d.type === 'pct' ? toPercent(t[d.key]) : t[d.key]);
  trend.takeProfitR = (Array.isArray(t.takeProfitR) && t.takeProfitR.length ? t.takeProfitR : TREND_DEFAULTS.takeProfitR).map(x => inputNumber(x)).join('; ');
  trend.takeProfitFraction = (FRACTIONS.find(([, v]) => near(v, Number(t.takeProfitFraction))) ?? FRACTIONS[1])[0];
  const pac = { amountEur: inputNumber(cfg?.pac?.amountEur ?? 100, 2), everyDays: inputNumber(cfg?.pac?.everyDays ?? 30, 0) };
  const rb = cfg?.rebalance;
  const rebalance = {
    weights: Object.entries(rb?.targetWeights ?? {}).map(([symbol, w]) => ({ symbol, weight: inputNumber(toPercent(w)) })),
    absoluteBand: inputNumber(toPercent(rb?.absoluteBand ?? 0.05)),
    relativeBand: inputNumber(toPercent(rb?.relativeBand ?? 0.25)),
  };
  return { trend, pac, rebalance };
}

// ---------------- fields -> StrategyConfig ----------------
function parseTakeProfit(text) {
  const parts = String(text ?? '').split(';').map(s => s.trim()).filter(Boolean);
  if (!parts.length || parts.length > 3) return null;
  const nums = parts.map(parseNumber);
  if (nums.some(n => n === null || n <= 0)) return null;
  for (let i = 1; i < nums.length; i++) if (nums[i] <= nums[i - 1]) return null;
  return nums;
}
function trendFromFields(f) {
  const errors = []; const out = {};
  for (const d of TREND_FIELDS) {
    const n = parseNumber(f?.[d.key]);
    const ok = n !== null && n >= d.min && n <= d.max && (d.type !== 'int' || Number.isInteger(n));
    if (ok) out[d.key] = d.type === 'pct' ? toFraction(n) : n; else errors.push(rangeError(d));
  }
  const tp = parseTakeProfit(f?.takeProfitR);
  if (!tp) errors.push(TP_R_ERROR);
  const frac = FRACTIONS.find(([k]) => k === f?.takeProfitFraction);
  if (!frac) errors.push(`${TP_FRACTION_LABEL}: scegli 1/2, 1/3 o 1/4`);
  if (out.smaLong !== undefined && out.smaShort !== undefined && out.smaShort >= out.smaLong) errors.push('La media corta deve essere minore della media lunga');
  if (errors.length) return { value: null, errors };
  const value = { ...out, takeProfitR: tp, takeProfitFraction: frac[1] };
  // untouched (semantically equal to the defaults) -> null: the server default and its ParamsHash are used
  const isDefault = TREND_FIELDS.every(d => near(value[d.key], TREND_DEFAULTS[d.key]))
    && tp.length === TREND_DEFAULTS.takeProfitR.length && tp.every((x, i) => near(x, TREND_DEFAULTS.takeProfitR[i])) && near(frac[1], TREND_DEFAULTS.takeProfitFraction);
  return { value: isDefault ? null : value, errors: [] };
}
function pacFromFields(f) {
  const errors = [];
  const amount = parseNumber(f?.amountEur); const days = parseNumber(f?.everyDays);
  if (amount === null || amount <= 0) errors.push('Importo PAC: deve essere maggiore di 0');
  if (days === null || !Number.isInteger(days) || days < 1 || days > 365) errors.push(`${PAC_DAYS_LABEL}: intero da 1 a 365`);
  return errors.length ? { value: null, errors } : { value: { amountEur: amount, everyDays: days }, errors: [] };
}
function rebalanceFromFields(f, market) {
  const errors = []; const target = {}; let sum = 0; let rowErrors = false;
  (f?.weights ?? []).forEach((r, i) => {
    const symbol = String(r?.symbol ?? '').trim().toUpperCase();
    const w = parseNumber(r?.weight);
    if (!symbol && !String(r?.weight ?? '').trim()) return;           // a fully blank row is ignored
    if (!symbol || w === null || w <= 0) { errors.push(`Riga ${i + 1}: simbolo e peso maggiore di 0`); rowErrors = true; return; }
    if (market) {
      const p = parseSymbols(symbol, market);
      if (p.errors.length || p.symbols.length !== 1) { errors.push(`Riga ${i + 1}: ${p.errors[0] ?? 'simbolo non valido'}`); rowErrors = true; return; }
    }
    if (Object.hasOwn(target, symbol)) { errors.push(`Riga ${i + 1}: simbolo ripetuto`); rowErrors = true; return; }
    target[symbol] = toFraction(w); sum += w;
  });
  if (!rowErrors && Math.abs(sum - 100) > 0.01) errors.push(`I pesi devono sommare 100% (ora ${inputNumber(sum)}%)`);
  const bands = [[f?.absoluteBand, ABS_BAND_LABEL, 0.01, 50], [f?.relativeBand, REL_BAND_LABEL, 0.01, 100]].map(([text, lbl, min, max]) => {
    const n = parseNumber(text);
    if (n === null || n < min || n > max) { errors.push(`${lbl}: valore da ${inputNumber(min)} a ${inputNumber(max)}`); return null; }
    return toFraction(n);
  });
  if (errors.length) return { value: null, errors };
  return { value: { targetWeights: target, absoluteBand: bands[0], relativeBand: bands[1] }, errors: [] };
}
export function fieldsToStrategy(kind, fields, market) {
  if (kind === 'trend') {
    const r = trendFromFields(fields?.trend);
    return r.errors.length ? { value: null, errors: r.errors } : { value: { kind, trend: r.value, pac: null, rebalance: null }, errors: [] };
  }
  if (kind === 'pac') {
    const r = pacFromFields(fields?.pac);
    return r.errors.length ? { value: null, errors: r.errors } : { value: { kind, trend: null, pac: r.value, rebalance: null }, errors: [] };
  }
  if (kind === 'rebalance') {
    const r = rebalanceFromFields(fields?.rebalance, market);
    return r.errors.length ? { value: null, errors: r.errors } : { value: { kind, trend: null, pac: null, rebalance: r.value }, errors: [] };
  }
  return { value: null, errors: ['Strategia non valida'] };
}

// ---------------- symbols ----------------
const CRYPTO_RE = /^[A-Z0-9]{2,10}\/EUR$/;
const STOCK_RE = /^[A-Z0-9][A-Z0-9.-]{0,14}$/;
/** The symbols typed in a free-text field: split on blanks, commas and semicolons, upper-cased, empty tokens dropped. */
export function symbolTokens(text) {
  return String(text ?? '').split(/[\s,;]+/).map(s => s.trim().toUpperCase()).filter(Boolean);
}
export function parseSymbols(text, market) {
  const symbols = []; const errors = [];
  for (const s of symbolTokens(text)) {
    if (symbols.includes(s) || errors.some(e => e.startsWith(s + ':'))) continue;
    if (market === 'crypto') {
      if (CRYPTO_RE.test(s)) symbols.push(s); else errors.push(`${s}: solo coppie in EUR, es. BTC/EUR`);
    } else if (STOCK_RE.test(s)) symbols.push(s); else errors.push(`${s}: simbolo non valido, es. ENI.MI o AAPL`);
  }
  return { symbols, errors };
}

// ---------------- 422 messages: C# property names -> Italian labels (P77) ----------------
const SERVER_NAMES = {
  SmaLong: 'Media lunga (giorni)', SmaShort: 'Media corta (giorni)', RsiPeriod: 'Periodo RSI', RsiMaxEntry: 'RSI massimo per entrare', AtrPeriod: 'Periodo ATR',
  AtrStopMultiplier: 'Stop a k × ATR', MomentumLookback: 'Momentum (giorni di Borsa)', RiskPerTrade: 'Rischio per operazione (% del budget)',
  MaxPositionWeight: 'Peso massimo per posizione (%)', BelowSmaSellFraction: 'Vendita sotto la media lunga (% della posizione)',
  EmergencyStopFactor: 'Stop di emergenza (× distanza stop)', TakeProfitR: TP_R_LABEL, TakeProfitFraction: TP_FRACTION_LABEL,
  AmountEur: PAC_AMOUNT_LABEL, EveryDays: PAC_DAYS_LABEL, TargetWeights: 'Pesi', AbsoluteBand: ABS_BAND_LABEL, RelativeBand: REL_BAND_LABEL,
};
const SERVER_NAMES_RE = new RegExp(`\\b(${Object.keys(SERVER_NAMES).join('|')})\\b`, 'g');
export function italianizeServerMessage(message) {
  return String(message ?? '').replace(SERVER_NAMES_RE, m => SERVER_NAMES[m]);
}

// ---------------- watchlist chips ----------------
export function symbolChips({ market, initial = [], placeholder = '' } = {}) {
  let symbols = [...initial];
  const chips = h('div', { class: 'chips' });
  const problems = h('div', { class: 'loss chip-errors' });
  const input = textInput({ placeholder });
  const paint = () => {
    chips.replaceChildren(...symbols.map(s => h('span', { class: 'chip' }, s,
      h('button', { class: 'chip-x', attrs: { type: 'button', 'aria-label': `Rimuovi ${s}` }, text: '×', on: { click: () => { symbols = symbols.filter(x => x !== s); paint(); } } }))));
    if (!symbols.length) chips.replaceChildren(h('span', { class: 'muted', text: 'Nessun simbolo.' }));
  };
  const add = () => {
    const r = parseSymbols(input.value, market);
    for (const s of r.symbols) if (!symbols.includes(s)) symbols.push(s);
    problems.replaceChildren(...r.errors.map(e => h('div', { text: e })));
    if (!r.errors.length) input.value = '';
    paint();
    return r.errors;
  };
  input.addEventListener('keydown', e => { if (e.key === 'Enter') { e.preventDefault(); add(); } });
  paint();
  const el = h('div', { class: 'symbol-chips' }, chips,
    h('div', { class: 'inline-row' }, input, h('button', { class: 'btn', attrs: { type: 'button' }, text: 'Aggiungi', on: { click: add } })), problems);
  // a symbol typed but not yet added is added by read()
  return { el, read: () => { const errors = input.value.trim() ? add() : []; return { symbols: [...symbols], errors }; } };
}

// ---------------- editor ----------------
/** `market`: 'crypto' | 'stock', or a function returning it at read time (a form whose symbols decide the market). */
export function strategyEditor(cfg, { market } = {}) {
  const f = strategyToFields(cfg);
  let kind = KINDS.includes(cfg?.kind) ? cfg.kind : 'trend';
  const input = value => textInput({ value, inputmode: 'decimal' });

  const trendIn = {};
  const trendEl = h('div', { class: 'form-grid' }, TREND_FIELDS.map(d => field(d.label, trendIn[d.key] = input(f.trend[d.key]))));
  trendIn.takeProfitR = textInput({ value: f.trend.takeProfitR });
  trendIn.takeProfitFraction = select(FRACTIONS.map(([k]) => ({ value: k, label: k })), f.trend.takeProfitFraction);
  trendEl.append(field(TP_R_LABEL, trendIn.takeProfitR), field(TP_FRACTION_LABEL, trendIn.takeProfitFraction));

  const pacIn = { amountEur: input(f.pac.amountEur), everyDays: input(f.pac.everyDays) };
  const pacEl = h('div', { class: 'form-grid' }, field(PAC_AMOUNT_LABEL, pacIn.amountEur), field(PAC_DAYS_LABEL, pacIn.everyDays));

  const rows = [];
  const rowsBox = h('div', { class: 'rb-rows' });
  const addRow = (symbol = '', weight = '') => {
    const r = { symbol: textInput({ value: symbol, placeholder: 'Simbolo' }), weight: input(weight) };
    r.symbol.setAttribute('aria-label', 'Simbolo');
    r.weight.setAttribute('aria-label', 'Peso (%)');
    r.weight.placeholder = 'Peso (%)';
    r.el = h('div', { class: 'inline-row' }, r.symbol, r.weight,
      h('button', { class: 'btn btn-ghost', attrs: { type: 'button' }, text: 'Rimuovi riga', on: { click: () => { rows.splice(rows.indexOf(r), 1); r.el.remove(); } } }));
    rows.push(r); rowsBox.append(r.el);
  };
  f.rebalance.weights.forEach(w => addRow(w.symbol, w.weight));
  const rbIn = { absoluteBand: input(f.rebalance.absoluteBand), relativeBand: input(f.rebalance.relativeBand) };
  const rbEl = h('div', null, rowsBox,
    h('div', { class: 'form-actions' }, h('button', { class: 'btn', attrs: { type: 'button' }, text: 'Aggiungi riga', on: { click: () => addRow() } })),
    h('div', { class: 'form-grid' }, field(ABS_BAND_LABEL, rbIn.absoluteBand), field(REL_BAND_LABEL, rbIn.relativeBand)));

  const groups = { trend: trendEl, pac: pacEl, rebalance: rbEl };
  const paint = () => { for (const k of KINDS) groups[k].hidden = k !== kind; };
  const kindSel = select(KINDS.map(k => ({ value: k, label: label('strategy', k) })), kind);
  kindSel.addEventListener('change', () => { kind = kindSel.value; paint(); });
  paint();

  const el = h('div', { class: 'strategy-editor' }, field('Strategia', kindSel), trendEl, pacEl, rbEl,
    h('div', { class: 'hint', text: 'Una sola strategia per asset. Per la modalità REALE serve un backtest con la stessa strategia e gli stessi parametri.' }));
  const read = () => fieldsToStrategy(kind, {
    trend: Object.fromEntries(Object.entries(trendIn).map(([k, i]) => [k, i.value])),
    pac: { amountEur: pacIn.amountEur.value, everyDays: pacIn.everyDays.value },
    rebalance: { weights: rows.map(r => ({ symbol: r.symbol.value, weight: r.weight.value })), absoluteBand: rbIn.absoluteBand.value, relativeBand: rbIn.relativeBand.value },
  }, typeof market === 'function' ? market() : market);
  return { el, read };
}

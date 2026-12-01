// Italian (it-IT) formatting helpers. Pure: no imports, no DOM.
export const DASH = '—';
export const TAX_NOTE = 'Stima, da verificare con un commercialista.';
export const ESTIMATES_BANNER = 'Stime statistiche basate sul passato, non previsioni.';

const ok = v => typeof v === 'number' && Number.isFinite(v);
const NBSP = String.fromCodePoint(0xa0), NNBSP = String.fromCodePoint(0x202f);   // written as code points: invisible characters stay reviewable
const fixSpaces = s => s.split(NNBSP).join(NBSP).split(' ').join(NBSP);
const TRIM_RE = new RegExp(`^[ 	${NBSP}${NNBSP}]+|[ 	${NBSP}${NNBSP}]+$`, 'g');

const cache = new Map();
function nf(opts) {
  const key = JSON.stringify(opts);
  let f = cache.get(key);
  if (!f) { f = new Intl.NumberFormat('it-IT', { useGrouping: 'always', ...opts }); cache.set(key, f); }
  return f;
}
const fmt = (v, opts) => (ok(v) ? fixSpaces(nf(opts).format(v)) : DASH);

export const eur = (v, d = 2) => fmt(v, { style: 'currency', currency: 'EUR', minimumFractionDigits: d, maximumFractionDigits: d });
export const eurSigned = (v, d = 2) => fmt(v, { style: 'currency', currency: 'EUR', minimumFractionDigits: d, maximumFractionDigits: d, signDisplay: 'exceptZero' });
export const num = (v, d = 2) => fmt(v, { minimumFractionDigits: d, maximumFractionDigits: d });
export const qty = v => fmt(v, { minimumFractionDigits: 0, maximumFractionDigits: 8 });
export const pct = (v, d = 1) => fmt(v, { style: 'percent', minimumFractionDigits: d, maximumFractionDigits: d });
export const pctSigned = (v, d = 1) => fmt(v, { style: 'percent', minimumFractionDigits: d, maximumFractionDigits: d, signDisplay: 'exceptZero' });
// form fields show percents, the API takes fractions (0,5 % <-> 0.005)
export const toPercent = v => Math.round(v * 100 * 1e8) / 1e8;       // fraction -> percent without float noise
export const toFraction = n => Number((n / 100).toFixed(10));        // percent -> fraction
export function inputNumber(v, maxD = 4) {
  return ok(v) ? fixSpaces(nf({ minimumFractionDigits: 0, maximumFractionDigits: maxD }).format(v)) : '';
}
/** The currency of a symbol's prices: crypto /EUR and Milan .MI in EUR, US stocks in USD. */
export function currencyOf(symbol) {
  const s = String(symbol ?? '').toLowerCase();
  return s.endsWith('/eur') || s.endsWith('.mi') ? 'EUR' : 'USD';
}
export function price(symbol, v) {
  const currency = currencyOf(symbol);
  // final review M23: below 1 the significant digits count (0,00001234 € stays readable), up to 8 decimals
  if (ok(v) && v !== 0 && Math.abs(v) < 1) return fmt(v, { style: 'currency', currency, maximumSignificantDigits: 4, maximumFractionDigits: 8 });
  return fmt(v, { style: 'currency', currency, minimumFractionDigits: 2, maximumFractionDigits: 2 });
}

// ---- dates (Europe/Rome) ----
const dtf = new Intl.DateTimeFormat('it-IT', {
  timeZone: 'Europe/Rome', hourCycle: 'h23', year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit',
});
const DAY_ONLY = /^(\d{4})-(\d{2})-(\d{2})$/;
function toMs(v) {
  if (v === null || v === undefined || v === '') return null;
  const t = typeof v === 'number' ? v : Date.parse(v);
  return Number.isFinite(t) ? t : null;
}
function parts(ms) {
  const p = {};
  for (const x of dtf.formatToParts(new Date(ms))) p[x.type] = x.value;
  return p;
}
export function dateTime(v) {
  const t = toMs(v); if (t === null) return DASH;
  const p = parts(t); return `${p.day}/${p.month}/${p.year} ${p.hour}:${p.minute}`;
}
export function time(v) {
  const t = toMs(v); if (t === null) return DASH;
  const p = parts(t); return `${p.hour}:${p.minute}:${p.second}`;
}
export function date(v) {
  if (typeof v === 'string') { const m = DAY_ONLY.exec(v); if (m) return `${m[3]}/${m[2]}/${m[1]}`; }
  const t = toMs(v); if (t === null) return DASH;
  const p = parts(t); return `${p.day}/${p.month}/${p.year}`;
}
export function todayRome(nowMs = Date.now()) {
  const p = parts(nowMs); return `${p.year}-${p.month}-${p.day}`;
}
export function romeMidnightUtc(day) {
  const m = DAY_ONLY.exec(day); if (!m) throw new Error('data non valida: ' + day);
  const offset = t => { const p = parts(t); return Date.UTC(+p.year, +p.month - 1, +p.day, +p.hour, +p.minute, +p.second) - t; };
  const guess = Date.UTC(+m[1], +m[2] - 1, +m[3]);
  return new Date(guess - offset(guess - offset(guess))).toISOString();
}
export function ago(v, nowMs = Date.now()) {
  const t = toMs(v); if (t === null) return DASH;
  const s = (nowMs - t) / 1000;
  if (s < 60) return 'adesso';
  if (s < 3600) return `${Math.floor(s / 60)} min fa`;
  if (s < 86400) return `${Math.floor(s / 3600)} h fa`;
  return dateTime(t);
}
export function isStale(asOf, maxAgeSec, nowMs = Date.now()) {
  const t = toMs(asOf); if (t === null) return true;
  return nowMs - t > maxAgeSec * 1000;
}

// ---- parsing: same rule as ItalianNumber.TryParseDecimal ----
// final review F18: the first group of a thousands-grouped number is never zero ("0.123" is rejected, not read as 123)
const NUMBER_RE = /^[+-]?(?:[1-9][0-9]{0,2}(?:\.[0-9]{3})+|[0-9]+)(?:,[0-9]+)?$/;
export function parseNumber(text) {
  if (text === null || text === undefined) return null;
  const s = String(text).replace(/€/g, '').replace(TRIM_RE, '');
  if (!NUMBER_RE.test(s)) return null;
  const n = Number(s.replace(/\./g, '').replace(',', '.'));
  return Number.isFinite(n) ? n : null;
}

// ---- tones and labels ----
export const tone = v => (ok(v) ? (v > 0 ? 'gain' : v < 0 ? 'loss' : '') : '');
export const phaseTone = p => (p === 'continuous' || p === 'open24h' ? 'gain' : p === 'closed' ? 'muted' : 'warn');

const LABELS = {
  phase: { closed: 'CHIUSA', openingAuction: 'ASTA DI APERTURA', continuous: 'APERTA', closingAuction: 'ASTA DI CHIUSURA', afterHours: 'DOPO CHIUSURA', preMarket: 'PRE-APERTURA', open24h: '24/7' },
  side: { buy: 'Acquisto', sell: 'Vendita' },
  purpose: { entry: 'Ingresso', takeProfit: 'Presa di profitto', stopExit: 'Uscita da stop', emergencyStop: 'Stop di emergenza', rebalance: 'Ribilanciamento', pac: 'PAC', manual: 'Manuale' },
  orderState: { pending: 'In attesa', open: 'Aperto', partiallyFilled: 'Parziale', filled: 'Eseguito', cancelled: 'Annullato', rejected: 'Rifiutato' },
  journalKind: { decision: 'Decisione', order: 'Ordine', fill: 'Eseguito', halt: 'Blocco', mode: 'Modalità', stop: 'STOP', config: 'Configurazione', suggestion: 'Ordine suggerito', alert: 'Avviso', restart: 'Riavvio', manual: 'Azione manuale' },
  suggestionState: { pending: 'In attesa', executed: 'Eseguito', ignored: 'Ignorato', expired: 'Scaduto' },
  light: { green: 'Trend favorevole', yellow: 'Segnali misti', red: 'Trend sfavorevole' },
  basket: { financial: 'Finanziario', crypto: 'Crypto' },
  regime: { amministrato: 'Amministrato (costo medio ponderato)', dichiarativo: 'Dichiarativo (LIFO)' },
  market: { crypto: 'Crypto', stock: 'Azioni' },
  strategy: { trend: 'Trend + ATR', pac: 'Accumulo (PAC)', rebalance: 'Ribilanciamento' },
};
export function label(group, value) {
  if (value === null || value === undefined) return DASH;
  const g = LABELS[group];
  return g && Object.hasOwn(g, value) ? g[value] : String(value);
}

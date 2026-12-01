// Stime: statistical estimates per symbol (past-based, never forecasts).
import { get } from '../api.js';
import { h, card, loadInto } from '../ui.js';
import { rangeBar, autoRedraw } from '../charts.js';
import { num, pct, pctSigned, price, tone, label, ESTIMATES_BANNER } from '../format.js';

export const title = 'Stime';

const MOMENTUM = [['1 mese', 'mom1m'], ['3 mesi', 'mom3m'], ['6 mesi', 'mom6m'], ['12 mesi', 'mom12m']];

/** E2: `aboveSma200` is null with fewer than 200 candles; then the slope is unknown too. */
export function trendText(e) {
  if (typeof e?.aboveSma200 !== 'boolean') return 'Media a 200 giorni: dati insufficienti';
  return `${e.aboveSma200 ? 'Sopra' : 'Sotto'} la media a 200 giorni, pendenza 20 g ${pctSigned(e.sma200Slope20d)}`;
}

export async function mount(root, { signal } = {}) {
  // the banner is the first child, rendered before loading and kept through errors
  const banner = h('div', { class: 'banner banner-info', attrs: { role: 'note' }, text: ESTIMATES_BANNER });
  const content = h('div', { class: 'stime' });
  root.append(banner, content);

  async function loader() {
    const opts = { quiet: true, signal };
    const results = await Promise.allSettled([get('/api/crypto/settings', opts), get('/api/stocks/settings', opts), get('/api/stocks/portfolio', opts)]);
    if (results.every(r => r.status === 'rejected')) throw results[0].reason;
    const [crypto, stocks, portfolio] = results.map(r => (r.status === 'fulfilled' ? r.value : null));
    const symbols = [...new Set([...(crypto?.watchlist ?? []), ...(stocks?.watchlist ?? []), ...(portfolio ?? []).map(p => p.symbol)]
      .filter(s => typeof s === 'string' && s))];
    if (!symbols.length) return { symbols, estimates: [], crypto: null, stale: new Set() };
    const [est, hud] = await Promise.all([
      get('/api/estimates?symbols=' + encodeURIComponent(symbols.join(',')), { timeoutMs: 60000, quiet: true, signal }),   // U4: the error box reports it once
      get('/api/hud', opts).catch(() => null),
    ]);
    const stale = new Set((hud?.quotes ?? []).filter(q => q.stale).map(q => q.symbol));
    return { symbols, estimates: est?.estimates ?? [], crypto: est?.crypto ?? null, stale };
  }

  function rangeBlock(symbol, name, range, last) {
    const canvas = h('canvas', { class: 'range', attrs: { 'aria-hidden': 'true' } });
    autoRedraw(canvas, () => rangeBar(canvas, range, last), signal);
    const p = v => price(symbol, v);
    return h('div', { class: 'range-block' },
      h('div', { class: 'range-title', text: name }), canvas,
      h('div', { class: 'hint num', text: `68%: ${p(range?.low68)} – ${p(range?.high68)} · 95%: ${p(range?.low95)} – ${p(range?.high95)}` }));
  }

  function estimateCard(e, stale) {
    const light = h('span', { class: 'light-chip' }, h('span', { class: `light light-${e.light}` }), label('light', e.light));
    const c = card(e.symbol, { actions: light, cls: stale.has(e.symbol) ? 'estimate stale' : 'estimate' });
    c.body.append(
      h('div', { class: 'estimate-price num', text: price(e.symbol, e.last) }),
      h('div', { text: trendText(e) }),
      h('div', { class: 'momentum' }, MOMENTUM.map(([name, key]) => h('span', { class: 'chip' }, `${name} `, h('span', { class: `num ${tone(e[key])}`, text: pctSigned(e[key]) })))),
      h('ul', { class: 'indicators' }, [
        `RSI 14 ${num(e.rsi14, 0)}`, `ATR ${pct(e.atrPct)}`, `Volatilità annua ${pct(e.annualVol)}`, `Dal massimo ${pct(e.drawdownFromMax)}`,
        `52 settimane ${price(e.symbol, e.low52w)} – ${price(e.symbol, e.high52w)}`,
      ].map(t => h('li', { class: 'num', text: t }))),
      rangeBlock(e.symbol, 'Tra 1 settimana', e.week, e.last),
      rangeBlock(e.symbol, 'Tra 1 mese', e.month, e.last),
      e.explanations?.length ? h('ul', { class: 'explanations' }, e.explanations.map(t => h('li', { text: t }))) : null);
    return c.el;
  }

  function cryptoCard(ctx) {
    const c = card('Crypto: contesto di mercato');
    const fg = `Fear & Greed: ${typeof ctx?.fearGreed === 'number' ? num(ctx.fearGreed, 0) : '—'} (${ctx?.fearGreedLabel ?? '—'})`;
    const halving = `Halving: ${num(ctx?.monthsSinceHalving, 0)} mesi dall'ultimo (aprile 2024), circa ${num(ctx?.monthsToNextHalving, 0)} mesi al prossimo (atteso ~aprile 2028)`;
    c.body.append(h('div', { text: fg }), h('div', { text: halving }), h('div', { text: `Funding rate: ${pctSigned(ctx?.fundingRate, 3)}` }));
    return c.el;
  }

  await loadInto(content, loader, d => {
    const have = new Set(d.estimates.map(e => e.symbol));
    const missing = d.symbols.filter(s => !have.has(s));
    const hasCrypto = d.symbols.some(s => s.toUpperCase().endsWith('/EUR'));
    return [
      missing.length ? h('div', { class: 'hint missing', text: `Dati insufficienti per: ${missing.join(', ')}` }) : null,
      hasCrypto ? cryptoCard(d.crypto) : null,
      h('div', { class: 'estimate-grid' }, d.estimates.map(e => estimateCard(e, d.stale))),
    ];
  }, { signal, isEmpty: d => d.symbols.length === 0, emptyText: 'Nessun simbolo da stimare: aggiungi una watchlist in Crypto o Azioni.' });
}

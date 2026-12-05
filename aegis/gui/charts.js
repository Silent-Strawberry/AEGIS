// Canvas charts, no libraries. Only defines exports: no DOM access at top level.
// Sizes come from CSS classes (clientWidth/clientHeight), never from inline styles. Colours are read from the CSS tokens at draw time.
import { eur, num, date } from './format.js';

const fin = v => typeof v === 'number' && Number.isFinite(v);

// ---- pure helpers ----
/** Runs of consecutive finite values, as arrays of indexes. */
export function segments(values) {
  const out = []; let run = null;
  values.forEach((v, i) => {
    if (fin(v)) { if (!run) out.push(run = []); run.push(i); } else run = null;
  });
  return out;
}
/** Finite min/max over several series. A flat series is padded by 1 % (by 1 at 0). null when there is no finite value. */
export function extent(seriesList) {
  let min = Infinity; let max = -Infinity;
  for (const s of seriesList) for (const v of s) if (fin(v)) { if (v < min) min = v; if (v > max) max = v; }
  if (min === Infinity) return null;
  if (min === max) {
    const pad = min === 0 ? 1 : Math.abs(min) * 0.01;
    return { min: min - pad, max: max + pad };
  }
  return { min, max };
}
export function linear([d0, d1], [r0, r1]) {
  const span = d1 - d0;
  return v => (span === 0 ? (r0 + r1) / 2 : r0 + ((v - d0) / span) * (r1 - r0));
}
/** x positions of the 95 % and 68 % bands and of the last price; the domain always contains the last price. null on any non-finite input. */
export function rangeLayout(range, last, width, inset = 0) {
  if (!range || ![range.low95, range.low68, range.high68, range.high95, last, width].every(fin)) return null;
  const lo = Math.min(range.low95, last); const hi = Math.max(range.high95, last);
  const x = linear([lo, hi], [inset, width - inset]);
  return { x95a: x(range.low95), x68a: x(range.low68), x68b: x(range.high68), x95b: x(range.high95), xLast: x(last) };
}

// ---- canvas plumbing ----
const css = name => getComputedStyle(document.documentElement).getPropertyValue(name).trim() || '#888';
function rgba(hex, a) {
  const m = /^#([0-9a-f]{6})$/i.exec(hex);
  if (!m) return hex;
  const n = parseInt(m[1], 16);
  return `rgba(${n >> 16}, ${(n >> 8) & 255}, ${n & 255}, ${a})`;
}
/** Sizes the backing store to the CSS size times devicePixelRatio and returns a context drawing in CSS pixels. */
export function setupCanvas(canvas) {
  const width = canvas.clientWidth; const height = canvas.clientHeight;
  const dpr = window.devicePixelRatio || 1;
  canvas.width = Math.round(width * dpr);
  canvas.height = Math.round(height * dpr);
  const ctx = canvas.getContext('2d');
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, width, height);
  return { ctx, width, height };
}
/** Calls draw() now, on every resize and on every devicePixelRatio change, until signal aborts. Returns the redraw function. */
export function autoRedraw(canvas, draw, signal) {
  if (signal?.aborted) return () => {};
  const redraw = () => { if (!signal?.aborted && canvas.isConnected !== false) draw(); };
  let ro = null; let mq = null;
  const watchDpr = () => {
    if (typeof window === 'undefined') return;
    mq?.removeEventListener('change', onDpr);
    mq = window.matchMedia(`(resolution: ${window.devicePixelRatio || 1}dppx)`);
    mq.addEventListener('change', onDpr);
  };
  const onDpr = () => { redraw(); watchDpr(); };
  if (typeof ResizeObserver !== 'undefined') { ro = new ResizeObserver(redraw); ro.observe(canvas); }
  if (typeof window !== 'undefined' && typeof window.matchMedia === 'function') watchDpr();
  signal?.addEventListener('abort', () => { ro?.disconnect(); mq?.removeEventListener('change', onDpr); }, { once: true });
  redraw();
  return redraw;
}

function strokeRuns(ctx, values, xAt, yAt, color, widthPx, dashed) {
  ctx.strokeStyle = color; ctx.fillStyle = color; ctx.lineWidth = widthPx; ctx.lineJoin = 'round';
  ctx.setLineDash(dashed ? [4, 4] : []);
  for (const run of segments(values)) {
    if (run.length === 1) {
      ctx.beginPath(); ctx.arc(xAt(run[0]), yAt(values[run[0]]), 1, 0, Math.PI * 2); ctx.fill();
      continue;
    }
    ctx.beginPath();
    run.forEach((i, k) => (k === 0 ? ctx.moveTo(xAt(i), yAt(values[i])) : ctx.lineTo(xAt(i), yAt(values[i]))));
    ctx.stroke();
  }
  ctx.setLineDash([]);
}

// ---- renderers ----
export function sparkline(canvas, values) {
  const { ctx, width, height } = setupCanvas(canvas);
  const pts = (values ?? []).filter(fin);
  if ((values ?? []).length < 2 || pts.length < 2) return;
  const e = extent([values]);
  const first = pts[0]; const last = pts[pts.length - 1];
  const pad = 2;
  const x = linear([0, values.length - 1], [pad, width - pad]);
  const y = linear([e.min, e.max], [height - pad, pad]);
  strokeRuns(ctx, values, x, y, css(last >= first ? '--gain' : '--loss'), 1.5, false);
}

export function rangeBar(canvas, range, last) {
  const { ctx, width, height } = setupCanvas(canvas);
  const inset = 4;
  const l = rangeLayout(range, last, width, inset);
  if (!l) return;
  const indigo = css('--indigo');
  const bandH = Math.min(10, height - 4); const top = (height - bandH) / 2;
  ctx.fillStyle = rgba(indigo, 0.35);
  ctx.fillRect(l.x95a, top, l.x95b - l.x95a, bandH);
  ctx.fillStyle = indigo;
  ctx.fillRect(l.x68a, top, l.x68b - l.x68a, bandH);
  ctx.fillStyle = css('--text');
  ctx.fillRect(l.xLast - 1, 1, 2, height - 2);
}

const lineState = new WeakMap();
export function lineChart(canvas, opts) {
  let st = lineState.get(canvas);
  if (!st) {
    st = { hover: -1, layout: null, tip: null };
    lineState.set(canvas, st);
    canvas.addEventListener('mousemove', ev => {
      const s = lineState.get(canvas); if (!s.layout) return;
      const r = canvas.getBoundingClientRect();
      const px = ev.clientX - r.left;
      const n = s.opts.times.length;
      const i = n < 2 ? 0 : Math.round(((px - s.layout.left) / (s.layout.right - s.layout.left)) * (n - 1));
      s.hover = Math.max(0, Math.min(n - 1, i));
      s.tipPos = { x: px, y: ev.clientY - r.top };
      lineChart(canvas, s.opts);
    });
    canvas.addEventListener('mouseleave', () => {
      const s = lineState.get(canvas); s.hover = -1;
      if (s.tip) s.tip.hidden = true;
      lineChart(canvas, s.opts);
    });
  }
  st.opts = opts;
  const { times, series, yFormat = v => num(v), splitIndex, xFormat = date } = opts;
  const { ctx, width, height } = setupCanvas(canvas);
  const e = extent(series.map(s => s.values));
  st.layout = null;
  if (!e || times.length < 1) return;
  const left = 64; const right = width - 8; const top = 8; const bottom = height - 20;
  st.layout = { left, right };
  const n = times.length;
  const x = i => (n < 2 ? (left + right) / 2 : left + (i / (n - 1)) * (right - left));
  const y = linear([e.min, e.max], [bottom, top]);
  ctx.font = '11px ' + (getComputedStyle(document.body).fontFamily || 'sans-serif');
  ctx.lineWidth = 1; ctx.setLineDash([]);
  ctx.textBaseline = 'middle'; ctx.textAlign = 'right';
  for (let k = 0; k < 4; k++) {
    const v = e.min + ((e.max - e.min) * k) / 3; const py = Math.round(y(v)) + 0.5;
    ctx.strokeStyle = css('--border'); ctx.beginPath(); ctx.moveTo(left, py); ctx.lineTo(right, py); ctx.stroke();
    ctx.fillStyle = css('--text-3'); ctx.fillText(yFormat(v), left - 6, py);
  }
  ctx.textBaseline = 'alphabetic'; ctx.fillStyle = css('--text-3');
  ctx.textAlign = 'left'; ctx.fillText(xFormat(times[0]), left, height - 5);
  ctx.textAlign = 'right'; if (n > 1) ctx.fillText(xFormat(times[n - 1]), right, height - 5);
  if (Number.isInteger(splitIndex) && splitIndex >= 0 && splitIndex < n) {
    const sx = Math.round(x(splitIndex)) + 0.5;
    ctx.strokeStyle = css('--warn'); ctx.setLineDash([4, 4]);
    ctx.beginPath(); ctx.moveTo(sx, top); ctx.lineTo(sx, bottom); ctx.stroke(); ctx.setLineDash([]);
    ctx.fillStyle = css('--warn'); ctx.textAlign = 'left'; ctx.fillText('Verifica', sx + 4, top + 10);
  }
  for (const s of series) strokeRuns(ctx, s.values, x, y, s.color, 2, s.dashed);
  // hover: crosshair and tooltip. The tooltip lives in canvas.parentElement: re-appended when the first call came before the
  // canvas was attached, or after its wrapper was rebuilt.
  if (!st.tip) {
    st.tip = document.createElement('div');
    st.tip.className = 'chart-tip'; st.tip.hidden = true;
  }
  if (!st.tip.isConnected || st.tip.parentElement !== canvas.parentElement) canvas.parentElement?.append(st.tip);
  if (st.hover >= 0 && st.hover < n) {
    const hx = Math.round(x(st.hover)) + 0.5;
    ctx.strokeStyle = css('--border-strong'); ctx.beginPath(); ctx.moveTo(hx, top); ctx.lineTo(hx, bottom); ctx.stroke();
    st.tip.replaceChildren(
      Object.assign(document.createElement('div'), { textContent: xFormat(times[st.hover]) }),
      ...series.map(s => Object.assign(document.createElement('div'), { textContent: `${s.label}: ${fin(s.values[st.hover]) ? yFormat(s.values[st.hover]) : '—'}` })));
    st.tip.hidden = false;
    st.tip.style.left = `${Math.min(st.tipPos.x + 12, Math.max(0, width - 170))}px`;
    st.tip.style.top = `${Math.max(0, st.tipPos.y - 8)}px`;
  } else st.tip.hidden = true;
}

/** points: [{ time, equity, buyAndHold }] as returned by /api/sim/backtest. */
export function equityChart(canvas, points, { splitIndex } = {}) {
  const num = v => (fin(Number(v)) && v !== null ? Number(v) : null);
  lineChart(canvas, {
    times: points.map(p => p.time),
    series: [
      { label: 'Strategia', values: points.map(p => num(p.equity)), color: css('--accent') },
      { label: 'Compra e tieni (senza tasse)', values: points.map(p => num(p.buyAndHold)), color: css('--text-3'), dashed: true },
    ],
    yFormat: v => eur(v, 0),
    splitIndex,
  });
}

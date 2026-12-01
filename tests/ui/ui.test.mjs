import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

// Minimal DOM, just enough for h() and loadInto().
class FakeNode {
  constructor(tag) { this.tag = tag; this.children = []; this.listeners = {}; this.dataset = {}; this.classList = { toggle() {} }; }
  setAttribute() {}
  addEventListener(t, fn) { (this.listeners[t] ??= []).push(fn); }
  append(...c) { this.children.push(...c); }
  replaceChildren(...c) { this.children = [...c]; }
  removeChild(c) { this.children = this.children.filter(x => x !== c); }
  get childNodes() { return this.children; }
  set textContent(v) { this.children = [{ text: String(v) }]; }
  get text() { return this.children.map(c => c.text ?? c.text).join(''); }
}
globalThis.document = { createElement: t => new FakeNode(t), createTextNode: s => ({ text: s }) };
const { loadInto, btn } = await import('../../src/BotMercati.Engine/wwwroot/ui.js');
const { on } = await import('../../src/BotMercati.Engine/wwwroot/api.js');

const flat = n => (n.text !== undefined && !n.children ? n.text : (n.children ?? []).map(flat).join('|'));
const find = (n, pred) => (pred(n) ? n : (n.children ?? []).map(c => find(c, pred)).find(Boolean));

test('loadInto: null, undefined and false from render are not rendered as text; strings and nodes are', async () => {
  for (const out of [null, undefined, false]) {
    const t = new FakeNode('div');
    await loadInto(t, async () => ({ x: 1 }), () => out);
    assert.equal(t.children.length, 0, String(out));
  }
  const t = new FakeNode('div');
  await loadInto(t, async () => 1, () => ['ciao', null, false, new FakeNode('b')]);
  assert.equal(t.children.length, 2);
});

test('loadInto: a throwing render shows the error box with Riprova, and Riprova retries without an unhandled rejection', async () => {
  let calls = 0; const t = new FakeNode('div');
  const rejections = []; const onRej = e => rejections.push(e); process.on('unhandledRejection', onRej);
  await loadInto(t, async () => 1, () => { calls++; throw new Error('boom'); });
  assert.match(flat(t), /Impossibile caricare: boom/);
  const btn = find(t, n => n.listeners?.click);
  assert.ok(btn, 'Riprova button');
  btn.listeners.click[0]();
  await new Promise(r => setTimeout(r, 20));
  assert.equal(calls, 2);
  assert.match(flat(t), /Impossibile caricare: boom/);
  process.off('unhandledRejection', onRej);
  assert.deepEqual(rejections, []);
});

test('on(): an already aborted signal never adds the listener', () => {
  const ac = new AbortController(); ac.abort();
  const off = on('status', () => assert.fail('must not run'), ac.signal);
  assert.equal(typeof off, 'function');
});

test('css: the Mercato button is hidden by default and shown only below 1100 px (rule order and specificity)', () => {
  const css = readFileSync(new URL('../../src/BotMercati.Engine/wwwroot/app.css', import.meta.url), 'utf8');
  const hide = css.indexOf('.btn.btn-live-toggle { display: none; }');
  const btn = css.indexOf('.btn { display: inline-flex;');
  const media = css.indexOf('@media (max-width: 1099px) { .btn.btn-live-toggle { display: inline-flex; }');
  assert.ok(hide >= 0 && btn >= 0 && media > hide, 'rules present');
  assert.ok(!/^\.btn-live-toggle \{/m.test(css), 'no single-class rule that .btn would override');
  assert.match(css, /@media \(max-width: 1099px\) \{.*\.topbar \.markets \{ display: none; \}/);
});

test('loadInto: a result from an older load of the same target is dropped', async () => {
  const t = new FakeNode('div');
  let release; const slow = new Promise(r => { release = r; });
  const first = loadInto(t, () => slow, d => `vecchio ${d}`);
  await loadInto(t, async () => 'nuovo', d => `nuovo ${d}`);
  release('x'); await first;
  assert.match(flat(t), /nuovo nuovo/);
  assert.doesNotMatch(flat(t), /vecchio/);
});

const tick = () => new Promise(r => setTimeout(r, 0));
const gate = () => { let open; const p = new Promise(r => { open = r; }); return [p, open]; };

test('loadInto: an async render that fills the target itself leaves no late output after a newer load has rendered (U12)', async () => {
  const t = new FakeNode('div');
  const [held, release] = gate();
  const first = loadInto(t, async () => 'a', async (d, target) => { target.append(new FakeNode('vecchio-1')); await held; target.append(new FakeNode('vecchio-2')); });
  await tick();                                                                     // the first load is inside its render
  let calls = 0;
  await loadInto(t, async () => 'b', (d, target) => { calls++; target.append(new FakeNode('nuovo')); });
  release(); await first;
  assert.equal(calls, 1);
  assert.deepEqual(t.children.map(c => c.tag), ['nuovo']);
});

test('loadInto: late output while the newer load is still fetching is removed; the newer result then shows alone (U12)', async () => {
  const t = new FakeNode('div');
  const [heldOld, releaseOld] = gate(); const [heldNew, releaseNew] = gate();
  let oldRenders = 0;
  const first = loadInto(t, async () => 'a', async (d, target) => { oldRenders++; await heldOld; target.append(new FakeNode('vecchio')); });
  await tick();
  const second = loadInto(t, () => heldNew, () => new FakeNode('nuovo'));
  releaseOld(); await first;
  assert.equal(oldRenders, 1);
  assert.deepEqual(t.children.map(c => c.className), ['loading']);                   // only the newer load's spinner
  releaseNew('x'); await second;
  assert.deepEqual(t.children.map(c => c.tag), ['nuovo']);
  const third = new FakeNode('div');                                                 // an outdated fetch never reaches its render
  const [slow, done] = gate(); let rendered = 0;
  const stale = loadInto(third, () => slow, () => { rendered++; return 'vecchio'; });
  await loadInto(third, async () => 1, async () => { await tick(); return new FakeNode('async'); });   // an async render that returns its node
  done('x'); await stale;
  assert.equal(rendered, 0);
  assert.deepEqual(third.children.map(c => c.tag), ['async']);
});

test('btn: one shared button helper (U12)', () => {
  const fn = () => {};
  const b = btn('Salva', fn, 'btn-primary');
  assert.equal(b.tag, 'button'); assert.equal(b.className, 'btn btn-primary'); assert.equal(b.listeners.click[0], fn); assert.equal(flat(b), 'Salva');
  assert.equal(btn('Annulla', fn).className, 'btn');
});

test('css: the sticky Stime banner is opaque, with the tint as an image layer (U3)', () => {
  const css = readFileSync(new URL('../../src/BotMercati.Engine/wwwroot/app.css', import.meta.url), 'utf8');
  const rule = /\.view > \.banner-info \{([^}]*)\}/.exec(css)?.[1] ?? '';
  assert.match(rule, /position: sticky/); assert.match(rule, /background-color: var\(--bg-1\)/); assert.match(rule, /background-image: linear-gradient\(/);
});

test('loadInto: an outdated run that fails before render never removes what the view wrote itself (fix round 1)', async () => {
  const t = new FakeNode('div');
  let fail; const slow = new Promise((_, reject) => { fail = reject; });
  const first = loadInto(t, () => slow, () => 'vecchio');
  await loadInto(t, async () => 'b', () => new FakeNode('nuovo'));
  t.replaceChildren(new FakeNode('ridisegno'));                                      // the view repaints the target itself (Diario SSE)
  fail(new Error('timeout')); await first;
  assert.deepEqual(t.children.map(c => c.tag), ['ridisegno']);
});

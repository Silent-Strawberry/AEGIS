// UI helpers. Only defines exports: no DOM access at top level.
// Server text always goes in as text nodes. Never sets an inline style attribute (CSP).

export function h(tag, props, ...children) {
  const el = document.createElement(tag);
  if (props) {
    if (props.class) el.className = props.class;
    if (props.text !== undefined && props.text !== null) el.textContent = props.text;
    if (props.attrs) for (const [k, v] of Object.entries(props.attrs)) if (v !== null && v !== undefined && v !== false) el.setAttribute(k, v === true ? '' : String(v));
    if (props.dataset) for (const [k, v] of Object.entries(props.dataset)) el.dataset[k] = String(v);
    if (props.on) for (const [k, fn] of Object.entries(props.on)) el.addEventListener(k, fn);
  }
  appendAll(el, children);
  return el;
}
function appendAll(el, children) {
  for (const c of children) {
    if (c === null || c === undefined || c === false) continue;
    if (Array.isArray(c)) appendAll(el, c);
    else if (typeof c === 'string' || typeof c === 'number') el.append(document.createTextNode(String(c)));
    else el.append(c);
  }
}

// ---- toasts ----
export function toast(text, level = 'info') {
  const box = document.getElementById('toasts'); if (!box) return;
  while (box.children.length >= 4) box.firstElementChild.remove();
  const el = h('div', { class: `toast toast-${level}`, attrs: { role: level === 'error' ? 'alert' : 'status' }, text });
  const close = () => { clearTimeout(timer); el.remove(); };
  const timer = setTimeout(close, level === 'error' ? 8000 : 5000);
  el.addEventListener('click', close);
  box.append(el);
}

// ---- modal ----
let closeCurrent = null;
export function openModal({ title, text, body, fields = [], actions, validate, error } = {}) {
  const dlg = document.getElementById('modal');
  if (closeCurrent) closeCurrent(null);
  const acts = actions ?? [{ id: 'cancel', label: 'Annulla', kind: 'ghost', cancel: true }, { id: 'ok', label: 'Conferma', kind: 'primary' }];
  return new Promise(resolve => {
    const inputs = new Map();
    const errBox = h('div', { class: 'modal-error', attrs: { role: 'alert' }, text: error ?? '' });
    errBox.hidden = !error;
    const showError = msg => { errBox.textContent = msg ?? ''; errBox.hidden = !msg; };
    const values = () => Object.fromEntries([...inputs].map(([k, i]) => [k, i.value]));
    const rows = fields.map(f => {
      const input = h('input', { attrs: { type: f.type ?? 'text', name: f.name, value: f.value ?? '', placeholder: f.placeholder, autocomplete: f.autocomplete ?? 'off' } });
      inputs.set(f.name, input);
      return h('label', { class: 'field' }, h('span', { text: f.label }), input);
    });
    let done = false;
    const finish = result => {
      if (done) return; done = true;
      for (const [k, i] of inputs) if (i.type === 'password') i.value = '';
      closeCurrent = null;
      if (dlg.open) dlg.close();
      dlg.replaceChildren();
      resolve(result);
    };
    closeCurrent = finish;
    const run = a => {
      if (a.cancel) return finish(null);
      const v = values();
      const msg = validate ? validate(v, a.id) : null;
      if (msg) { showError(msg); return; }
      finish({ action: a.id, values: v });
    };
    const buttons = acts.map(a => h('button', {
      class: `btn btn-${a.kind ?? 'ghost'}`, attrs: { type: 'button' }, text: a.label, on: { click: () => run(a) },
    }));
    const primary = acts.find(a => !a.cancel && a.kind !== 'ghost') ?? acts.find(a => !a.cancel);
    const form = h('form', { class: 'modal-form', attrs: { method: 'dialog', novalidate: true }, on: { submit: e => { e.preventDefault(); if (primary) run(primary); } } },
      h('h2', { class: 'modal-title', text: title ?? '' }),
      text ? h('p', { class: 'modal-text', text }) : null,
      body ?? null,
      rows, errBox,
      h('div', { class: 'modal-actions' }, buttons));
    dlg.replaceChildren(form);
    dlg.oncancel = e => { e.preventDefault(); finish(null); };
    dlg.showModal();
    // without fields a confirm modal starts on its cancel button, so a stray Enter never confirms
    (inputs.values().next().value ?? buttons[Math.max(0, acts.findIndex(a => a.cancel))] ?? buttons[0])?.focus();
  });
}
export async function confirmModal({ title, text, confirmLabel = 'Conferma', danger = false } = {}) {
  const r = await openModal({
    title, text,
    actions: [{ id: 'cancel', label: 'Annulla', kind: 'ghost', cancel: true }, { id: 'ok', label: confirmLabel, kind: danger ? 'danger' : 'primary' }],
  });
  return r?.action === 'ok';
}

// ---- building blocks ----
export function card(title, { actions, cls } = {}) {
  const body = h('div', { class: 'card-body' });
  const head = h('div', { class: 'card-head' }, h('h3', { class: 'card-title', text: title }), actions ? h('div', { class: 'card-actions' }, actions) : null);
  return { el: h('section', { class: `card${cls ? ' ' + cls : ''}` }, head, body), body };
}

export function btn(text, onClick, cls = '') {
  return h('button', { class: `btn ${cls}`.trim(), attrs: { type: 'button' }, text, on: { click: onClick } });
}

// Per target: the newest load's generation and the nodes it put there (null while its render runs). A result from an older
// load is dropped (tab switches, reloads), and anything an older async render writes after a newer load took over is removed.
// loadInto manages only what its own runs write: content a view writes into the target outside it (e.g. the Diario's SSE
// repaint) is never cleaned by it. The one exception is the instant an outdated run that entered render resolves: nodes the
// newest load does not own are then taken for that render's late output.
const loads = new WeakMap();
export async function loadInto(target, fetcher, render, { isEmpty, emptyText = 'Nessun dato.', signal } = {}) {
  // Contract: render(data, target) either returns a Node / string / array (appended; null, undefined and false are skipped)
  // or returns nothing and fills target itself (it may be async). A throw from fetcher or render shows the error box with Riprova.
  const run = async () => {
    const gen = (loads.get(target)?.gen ?? 0) + 1;
    loads.set(target, { gen, owned: null });
    const outdated = () => loads.get(target)?.gen !== gen;
    let rendering = false;                           // only a run that entered render can leave late output
    const show = (...nodes) => { target.replaceChildren(...nodes); claim(); };
    const claim = () => { if (!outdated()) loads.get(target).owned = new Set(target.childNodes); };
    // late output: nodes an outdated render added. Only when the newest load is not inside its own render (owned == null).
    const dropLate = () => {
      const owned = rendering ? loads.get(target)?.owned : null;
      if (owned) for (const n of [...target.childNodes]) if (!owned.has(n)) target.removeChild(n);
    };
    show(h('div', { class: 'loading' }, h('span', { class: 'spinner' }), 'Caricamento…'));
    try {
      let data;
      try { data = await fetcher(); }
      catch (e) {
        if (signal?.aborted || e?.code === 'aborted' || e?.name === 'AbortError') return;
        throw e;
      }
      if (signal?.aborted || outdated()) return;
      const empty = isEmpty ? isEmpty(data) : data === null || data === undefined;
      if (empty) { show(h('div', { class: 'empty', text: emptyText })); return; }
      target.replaceChildren();
      loads.get(target).owned = null;                // rendering: its nodes are not known until it returns
      if (signal?.aborted || outdated()) return;     // the generation is checked right before render…
      rendering = true;
      const out = await render(data, target);
      if (signal?.aborted || outdated()) { dropLate(); return; }   // …and right after it
      appendAll(target, [out]);
      claim();
    } catch (e) {
      if (signal?.aborted || outdated()) { dropLate(); return; }
      show(h('div', { class: 'error-box' }, `Impossibile caricare: ${e?.message ?? e}`,
        h('button', { class: 'btn btn-ghost', attrs: { type: 'button' }, text: 'Riprova', on: { click: () => { run().catch(() => {}); } } })));
    }
  };
  await run();
}

export function table(columns, rows, { emptyText = 'Nessun dato.', rowClass } = {}) {
  if (!rows || !rows.length) return h('div', { class: 'empty', text: emptyText });
  const head = h('tr', null, columns.map(c => h('th', { class: c.num ? 'num' : '', text: c.label })));
  const bodyRows = rows.map(r => h('tr', { class: rowClass ? rowClass(r) ?? '' : '' },
    columns.map(c => { const v = c.value(r); return h('td', { class: c.num ? 'num' : '' }, v === null || v === undefined ? '—' : v); })));
  return h('div', { class: 'table-wrap' }, h('table', { class: 'table' }, h('thead', null, head), h('tbody', null, bodyRows)));
}

export function field(label, control, hint) {
  return h('label', { class: 'field' }, h('span', { class: 'field-label', text: label }), control, hint ? h('span', { class: 'hint', text: hint }) : null);
}
export function textInput({ type = 'text', value = '', placeholder, name, id, autocomplete = 'off', inputmode, on } = {}) {
  return h('input', { attrs: { type, value, placeholder, name, id, autocomplete, inputmode }, on });
}
export function select(options, value) {
  const el = h('select', null, options.map(o => {
    const opt = typeof o === 'string' ? { value: o, label: o } : o;
    return h('option', { attrs: { value: opt.value }, text: opt.label });
  }));
  if (value !== undefined) el.value = value;
  return el;
}
export function checkbox(label, checked = false) {
  const input = h('input', { attrs: { type: 'checkbox' } });
  input.checked = !!checked;
  const el = h('label', { class: 'check' }, input, h('span', { text: label }));
  el.input = input;
  return el;
}
export function tabs(items, active, onChange) {
  const el = h('div', { class: 'tabs', attrs: { role: 'tablist' } });
  const paint = id => {
    for (const b of el.children) { const on = b.dataset.id === id; b.classList.toggle('active', on); b.setAttribute('aria-selected', String(on)); }
  };
  for (const it of items) {
    el.append(h('button', {
      class: 'tab', attrs: { type: 'button', role: 'tab' }, dataset: { id: it.id }, text: it.label,
      on: { click: () => { paint(it.id); onChange?.(it.id); } },
    }));
  }
  paint(active);
  return el;
}
export function setStale(el, stale) { el.classList.toggle('stale', !!stale); return el; }
export function errorList(messages) {
  if (!messages || !messages.length) return null;
  return h('ul', { class: 'error-list' }, messages.map(m => h('li', { text: m })));
}

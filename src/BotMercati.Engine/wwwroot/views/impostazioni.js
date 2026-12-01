// Impostazioni: risk limits, tax settings and summary, security, autostart (read-only), backup, about.
import { get, post, put, secured, currentStatus } from '../api.js';
import { h, btn, card, loadInto, table, field, textInput, select, checkbox, confirmModal, toast, errorList } from '../ui.js';
import { eur, date, dateTime, label, inputNumber, parseNumber, todayRome, toPercent, toFraction, DASH, TAX_NOTE } from '../format.js';

export const title = 'Impostazioni';

// ---------------- risk limits ----------------
export const RISK_DEFAULTS = {
  maxPositionWeight: 0.10, maxCryptoShareOfWealth: 0.20, maxOrderEur: 500, maxOrdersPerDay: 10, dailyLossLimit: 0.03, maxDrawdown: 0.15,
  maxLimitOffset: 0.005, maxSpread: 0.01, anomalyMovePct: 0.08, anomalyWindowMinutes: 5, anomalyPauseMinutes: 30, maxDataAgeSeconds: 120, maxClockSkewMs: 5000,
};
// pct fields are shown x100 and sent /100; ranges are inclusive
export const RISK_FIELDS = [
  { key: 'maxPositionWeight', label: 'Peso massimo per posizione (% del budget)', type: 'pct', min: 1, max: 100 },
  { key: 'maxCryptoShareOfWealth', label: 'Tetto crypto sul patrimonio dichiarato (%, solo avviso)', type: 'pct', min: 1, max: 100 },
  { key: 'maxOrderEur', label: 'Importo massimo per ordine (€)', type: 'num', min: 1, max: 1000000 },
  { key: 'maxOrdersPerDay', label: 'Ordini massimi al giorno', type: 'int', min: 1, max: 100 },
  { key: 'dailyLossLimit', label: 'Perdita giornaliera massima (% del budget)', type: 'pct', min: 0.1, max: 50 },
  { key: 'maxDrawdown', label: 'Drawdown massimo (% del budget)', type: 'pct', min: 1, max: 90 },
  { key: 'maxLimitOffset', label: 'Scostamento massimo del prezzo limite (%)', type: 'pct', min: 0.01, max: 5 },
  { key: 'maxSpread', label: 'Spread massimo (%)', type: 'pct', min: 0.01, max: 10 },
  { key: 'anomalyMovePct', label: 'Movimento anomalo (%)', type: 'pct', min: 1, max: 50 },
  { key: 'anomalyWindowMinutes', label: 'Finestra del movimento anomalo (minuti)', type: 'int', min: 1, max: 60 },
  { key: 'anomalyPauseMinutes', label: 'Pausa dopo un movimento anomalo (minuti)', type: 'int', min: 1, max: 1440 },
  { key: 'maxDataAgeSeconds', label: 'Età massima dei dati crypto (secondi)', type: 'int', min: 10, max: 3600 },
  { key: 'maxClockSkewMs', label: "Sfasamento massimo dell'orologio (ms)", type: 'int', min: 100, max: 60000 },
];
export function riskToForm(limits) {
  const out = {};
  for (const f of RISK_FIELDS) {
    const v = limits?.[f.key];
    out[f.key] = inputNumber(f.type === 'pct' && typeof v === 'number' ? toPercent(v) : v, 4);
  }
  return out;
}
export function formToRisk(fields) {
  const value = {}; const errors = [];
  for (const f of RISK_FIELDS) {
    const n = parseNumber(fields?.[f.key]);
    if (n === null) { errors.push(`${f.label}: valore non valido`); continue; }
    if (f.type === 'int' && !Number.isInteger(n)) { errors.push(`${f.label}: intero da ${inputNumber(f.min)} a ${inputNumber(f.max)}`); continue; }
    if (n < f.min || n > f.max) {
      errors.push(`${f.label}: ${f.type === 'int' ? 'intero' : 'valore'} da ${inputNumber(f.min)} a ${inputNumber(f.max)}`);
      continue;
    }
    value[f.key] = f.type === 'pct' ? toFraction(n) : n;
  }
  return { value: errors.length ? null : value, errors };
}

// ---------------- opening losses ----------------
export const FIRST_CRYPTO_LOSS_YEAR = 2023;
export const EXPIRED_LOSS = 'scaduta (non più utilizzabile)';
/** U8: stored losses past their last usable year (realized + 4) are shown read-only and left out of the save. */
export function splitExpiredLosses(losses, currentYear) {
  const active = []; const expired = [];
  for (const l of losses ?? []) (Number.isInteger(l?.yearRealized) && l.yearRealized + 4 < currentYear ? expired : active).push(l);
  return { active, expired };
}
export function lossesFromForm(rows, currentYear) {
  const value = []; const errors = [];
  (rows ?? []).forEach((r, i) => {
    const n = i + 1;
    const year = parseNumber(r.yearRealized);
    const amount = parseNumber(r.remainingEur);
    if (year === null || !Number.isInteger(year)) errors.push(`Riga ${n}: anno non valido`);
    else if (year > currentYear) errors.push(`Riga ${n}: anno nel futuro`);
    else if (r.basket === 'crypto' && year < FIRST_CRYPTO_LOSS_YEAR) errors.push(`Riga ${n}: le minusvalenze crypto valgono solo dal ${FIRST_CRYPTO_LOSS_YEAR}`);
    else if (year + 4 < currentYear) errors.push(`Riga ${n}: minusvalenza scaduta (utilizzabile fino al ${year + 4})`);
    else if (amount === null || !(amount > 0)) errors.push(`Riga ${n}: importo non valido`);
    else value.push({ basket: r.basket, yearRealized: year, remainingEur: amount });
  });
  return { value, errors };
}

// ---------------- security and autostart texts ----------------
const AUTOSTART = { notRegistered: 'non registrata', disabled: 'disattivata', ready: 'pronta', running: 'in esecuzione', unknown: 'sconosciuto' };
export const AUTOSTART_STATES = token => (Object.hasOwn(AUTOSTART, token) ? AUTOSTART[token] : AUTOSTART.unknown);
// final review F27: success, running, queued, stopped by the user: not a failure
const RUN_OK = new Set(['0x0', '0x41301', '0x41325', '0x41306']);
/** The failed last run of the scheduled task, or '' (0x8007052E: the stored Windows password no longer works). */
export function lastRunFailure(result) {
  if (!result || RUN_OK.has(result)) return '';
  return `Ultimo avvio dell'attività non riuscito (codice ${result})${result === '0x8007052E' ? ': password di Windows cambiata? Riesegui install.ps1.' : '.'}`;
}
export function securityError(e) {
  if (e?.code === 'wrong_password') return 'Password attuale errata.';
  if (e?.code === 'password_too_short') return 'Almeno 8 caratteri.';
  return e?.message ?? 'Errore.';
}

const LAN_MODAL = {
  title: "Attivare l'accesso da rete?",
  text: "La pagina sarà raggiungibile dagli altri dispositivi della rete con la password dell'app. Senza HTTPS la password viaggia in chiaro: senza HTTPS usa una VPN per collegarti da fuori casa.",
};
const mark = ok => (ok ? '✔' : '✖');
/**
 * Fix round 1 (4c): where the interface answers. `sec` is the /api/settings/security payload (null when it could not be read).
 * LAN access is configured there and applies from the next engine start.
 */
export function addressText(port, sec) {
  const local = `127.0.0.1:${Number.isInteger(port) ? port : DASH}`;
  if (!sec) return `Interfaccia su ${local}.`;
  if (sec.lanEnabled) {
    return `Interfaccia raggiungibile dalla rete su http://<nome-del-PC>:${Number.isInteger(sec.lanPort) ? sec.lanPort : DASH} e da questo PC su ${local} (l'accesso da rete vale dal prossimo riavvio del motore).`;
  }
  return `Interfaccia solo locale su ${local} finché non attivi l'accesso da rete.`;
}
/** E4: the backup folder inside the engine's data folder (EnginePaths.Backups). */
export const backupFolderOf = dataFolder => (dataFolder ? `${dataFolder.replace(/[\\/]+$/, '')}\\backups` : DASH);

export async function mount(root, { signal } = {}) {
  const opts = { quiet: true, signal };
  const riskCard = card('Limiti di rischio');
  const taxCard = card('Fisco');
  const summaryCard = card('Riepilogo fiscale');
  const secCard = card('Sicurezza');
  const autoCard = card('Avvio automatico');
  const backupCard = card('Backup');
  const aboutCard = card('Informazioni');
  root.append(riskCard.el, taxCard.el, summaryCard.el, secCard.el, autoCard.el, backupCard.el, aboutCard.el);

  // ---------------- limiti di rischio ----------------
  const loadRisk = () => loadInto(riskCard.body, () => get('/api/settings/risk', opts), limits => {
    const inputs = {};
    const form = riskToForm(limits);
    const grid = h('div', { class: 'form-grid' }, RISK_FIELDS.map(f => field(f.label, inputs[f.key] = textInput({ value: form[f.key], inputmode: 'decimal' }))));
    const errBox = h('div');
    const paint = values => { for (const f of RISK_FIELDS) inputs[f.key].value = values[f.key]; errBox.replaceChildren(); };
    async function save() {
      errBox.replaceChildren();
      const r = formToRisk(Object.fromEntries(RISK_FIELDS.map(f => [f.key, inputs[f.key].value])));
      if (r.errors.length) { errBox.append(errorList(r.errors)); return; }
      try {
        const res = await secured('PUT', '/api/settings/risk', r.value, {
          title: 'Salvare i limiti di rischio?', text: 'Cambiare i limiti fa ripartire il conteggio dei 7 giorni di SIMULAZIONE richiesti per la modalità REALE.', quiet: true,
        });
        if (res === null) return;
        toast('Limiti di rischio salvati.', 'success');
        loadRisk();
      } catch (e) {
        if (e.code === 'unauthorized' || e.code === 'aborted') return;
        errBox.append(errorList([e.message])); toast(e.message, 'error');
      }
    }
    return [grid, errBox,
      h('div', { class: 'form-actions' }, btn('Salva', save, 'btn-primary'), btn('Ripristina valori prudenti', () => paint(riskToForm(RISK_DEFAULTS)), 'btn-ghost'))];
  }, { signal });

  // ---------------- fisco ----------------
  const currentYear = () => Number(todayRome().slice(0, 4));
  const loadTax = () => loadInto(taxCard.body, () => get('/api/settings/tax', opts), t => {
    const regimeOptions = ['amministrato', 'dichiarativo'].map(v => ({ value: v, label: label('regime', v) }));
    const cryptoRegime = select(regimeOptions, t.cryptoRegime);
    const stocksRegime = select(regimeOptions, t.stocksRegime);
    const wealth = textInput({ value: inputNumber(t.declaredWealthEur, 2), inputmode: 'decimal' });
    const rows = []; const body = h('tbody');
    function addRow(loss = { basket: 'financial', yearRealized: '', remainingEur: '' }) {
      const r = {
        basket: select([{ value: 'financial', label: label('basket', 'financial') }, { value: 'crypto', label: label('basket', 'crypto') }], loss.basket),
        year: textInput({ value: String(loss.yearRealized ?? ''), inputmode: 'numeric' }),
        amount: textInput({ value: typeof loss.remainingEur === 'number' ? inputNumber(loss.remainingEur, 2) : String(loss.remainingEur ?? ''), inputmode: 'decimal' }),
        until: h('span', { class: 'muted' }),
      };
      r.basket.setAttribute('aria-label', 'Cesto'); r.year.setAttribute('aria-label', 'Anno'); r.amount.setAttribute('aria-label', 'Importo residuo (€)');
      const paintUntil = () => { const y = parseNumber(r.year.value); r.until.textContent = y !== null && Number.isInteger(y) ? `Utilizzabile fino al 31/12/${y + 4}` : '—'; };
      r.year.addEventListener('input', paintUntil); paintUntil();
      r.el = h('tr', null, h('td', null, r.basket), h('td', null, r.year), h('td', null, r.amount), h('td', null, r.until),
        h('td', null, h('button', { class: 'btn btn-ghost', attrs: { type: 'button', 'aria-label': 'Rimuovi riga' }, text: '×', on: { click: () => { rows.splice(rows.indexOf(r), 1); r.el.remove(); } } })));
      rows.push(r); body.append(r.el);
    }
    const { active, expired } = splitExpiredLosses(t.openingLosses, currentYear());
    for (const l of active) addRow(l);
    // U8: expired rows are read-only, never validated or sent: the next save removes them
    const expiredRows = expired.map(l => h('tr', { class: 'muted' },
      h('td', { text: label('basket', l.basket) }), h('td', { class: 'num', text: String(l.yearRealized) }), h('td', { class: 'num', text: eur(l.remainingEur) }),
      h('td', { class: 'warn', text: EXPIRED_LOSS }), h('td')));
    const expiredNote = expired.length
      ? h('div', { class: 'warn', text: `Le minusvalenze scadute (${expired.length}) non vengono salvate: al prossimo salvataggio saranno rimosse.` })
      : null;
    const errBox = h('div');
    async function save() {
      errBox.replaceChildren();
      const errors = [];
      const w = wealth.value.trim() === '' ? 0 : parseNumber(wealth.value);
      if (w === null || w < 0) errors.push('Patrimonio totale dichiarato (€): numero maggiore o uguale a 0');
      const l = lossesFromForm(rows.map(r => ({ basket: r.basket.value, yearRealized: r.year.value, remainingEur: r.amount.value })), currentYear());
      errors.push(...l.errors);
      if (errors.length) { errBox.append(errorList(errors)); return; }
      try {
        const res = await secured('PUT', '/api/settings/tax', {
          cryptoRegime: cryptoRegime.value, stocksRegime: stocksRegime.value, openingLosses: l.value, declaredWealthEur: w,
        }, { title: 'Salvare le impostazioni fiscali?', quiet: true });
        if (res === null) return;
        toast('Impostazioni fiscali salvate.', 'success');
        loadTax(); loadSummary();
      } catch (e) {
        if (e.code === 'unauthorized' || e.code === 'aborted') return;
        errBox.append(errorList([e.message])); toast(e.message, 'error');
      }
    }
    return [
      h('div', { class: 'form-grid' }, field('Regime fiscale Crypto', cryptoRegime), field('Regime fiscale Azioni', stocksRegime),
        field('Patrimonio totale dichiarato (€)', wealth, "Serve per l'avviso del tetto crypto (20%).")),
      h('h4', { class: 'sub-title', text: 'Minusvalenze iniziali (zainetto)' }),
      h('div', { class: 'table-wrap' }, h('table', { class: 'table' },
        h('thead', null, h('tr', null, ['Cesto', 'Anno', 'Importo residuo (€)', '', ''].map(x => h('th', { text: x })))), body,
        expiredRows.length ? h('tbody', null, expiredRows) : null)),
      expiredNote,
      h('div', { class: 'form-actions' }, btn('Aggiungi riga', () => addRow())),
      errBox, h('div', { class: 'hint', text: TAX_NOTE }),
      h('div', { class: 'form-actions' }, btn('Salva', save, 'btn-primary')),
    ];
  }, { signal });

  // ---------------- riepilogo fiscale ----------------
  const thisYear = currentYear();
  let summaryYear = thisYear;
  const yearSel = select([thisYear, thisYear - 1].map(y => ({ value: String(y), label: String(y) })), String(thisYear));
  yearSel.setAttribute('aria-label', 'Anno');
  yearSel.addEventListener('change', () => { summaryYear = Number(yearSel.value); loadSummary(); });
  const summaryBody = h('div');
  summaryCard.body.append(field('Anno', yearSel), summaryBody);
  const figure = (name, value) => h('div', { class: 'kpi' }, h('div', { class: 'kpi-label', text: name }), h('div', { class: 'kpi-value', text: eur(value) }), h('div', { class: 'kpi-sub', text: TAX_NOTE }));
  const loadSummary = () => loadInto(summaryBody, () => get(`/api/tax/summary?year=${summaryYear}`, opts), s => {
    const expiring = new Set((s.expiringThisYear ?? []).map(l => `${l.basket}|${l.yearRealized}`));
    const notes = [...(s.notes ?? [])]; if (!notes.includes(TAX_NOTE)) notes.push(TAX_NOTE);
    return [
      h('div', { class: 'grid-kpi' }, figure('Imposte stimate', s.taxEur), figure('Da accantonare', s.setAsideEur),
        figure('Bollo 0,2% stimato', s.stampDutyEstimateEur), figure('Imposta crypto 0,2% (IC) stimata', s.cryptoIcEstimateEur)),
      h('h4', { class: 'sub-title', text: 'Minusvalenze riportabili' }),
      table([
        { label: 'Cesto', value: l => label('basket', l.basket) },
        { label: 'Anno', num: true, value: l => String(l.yearRealized) },
        { label: 'Residuo', num: true, value: l => eur(l.remainingEur) },
        { label: 'Utilizzabile fino al', value: l => h('span', null, `31/12/${l.yearRealized + 4}`, expiring.has(`${l.basket}|${l.yearRealized}`) ? ` · scade il 31/12/${s.year}` : '') },
      ], s.losses ?? [], { emptyText: 'Nessuna minusvalenza riportabile.', rowClass: l => (expiring.has(`${l.basket}|${l.yearRealized}`) ? 'warn' : '') }),
      h('p', { class: 'hint', text: `Ultimo giorno per vendere con regolamento nel ${s.year}: Borsa Italiana ${date(s.lastMilanTradeDate)}, NYSE ${date(s.lastNyseTradeDate)}, crypto 31/12 entro le 23:00 UTC (mezzanotte a Roma).` }),
      h('ul', { class: 'hint note-list' }, notes.map(n => h('li', { text: n }))),
    ];
  }, { signal });

  // ---------------- sicurezza ----------------
  const loadSecurity = () => loadInto(secCard.body, () => get('/api/settings/security', opts), sec => {
    const current = textInput({ type: 'password', autocomplete: 'current-password' });
    const p1 = textInput({ type: 'password', autocomplete: 'new-password' });
    const p2 = textInput({ type: 'password', autocomplete: 'new-password' });
    const errBox = h('div', { class: 'loss' });
    const showErr = m => { errBox.textContent = m ?? ''; };
    async function savePassword() {
      showErr('');
      if (p1.value.length < 8) { showErr('Almeno 8 caratteri.'); return; }
      if (p1.value !== p2.value) { showErr('Le password non coincidono.'); return; }
      if (sec.passwordSet && !current.value) { showErr('Inserisci la password attuale.'); return; }
      try {
        const body = { newPassword: p1.value, lanEnabled: !!sec.lanEnabled };
        if (sec.passwordSet) body.currentPassword = current.value;
        await put('/api/settings/security', body, { quiet: true, signal });
        current.value = ''; p1.value = ''; p2.value = '';
        toast('Password salvata.', 'success');
        loadSecurity();
      } catch (e) { if (e.code !== 'aborted') showErr(securityError(e)); }
    }
    const lan = checkbox('Accesso da rete (telefono, altri PC)', sec.lanEnabled);
    lan.input.disabled = !sec.passwordSet;
    const lanErr = h('div', { class: 'loss' });
    lan.input.addEventListener('change', async () => {
      const wanted = lan.input.checked;
      lanErr.textContent = '';
      lan.input.disabled = true;
      try {
        let res;
        if (wanted) {
          if (!(await confirmModal({ ...LAN_MODAL, confirmLabel: 'Attiva' }))) { lan.input.checked = false; return; }
          res = await secured('PUT', '/api/settings/security', { lanEnabled: true }, {
            passwordField: 'currentPassword', title: "Attivare l'accesso da rete?", text: "Conferma con la password dell'app.", quiet: true,
          });
          if (res === null) { lan.input.checked = false; return; }
        } else {
          res = await put('/api/settings/security', { lanEnabled: false }, { quiet: true, signal });
        }
        toast(res?.message ?? 'Riavvia il motore per applicare', 'warn');
        loadSecurity(); loadAbout();
      } catch (e) {
        lan.input.checked = !wanted;
        if (e.code !== 'unauthorized' && e.code !== 'aborted') { lanErr.textContent = securityError(e); toast(securityError(e), 'error'); }
      } finally { lan.input.disabled = !sec.passwordSet; }
    });
    return [
      h('h4', { class: 'sub-title', text: "Password dell'app" }),
      h('div', { class: 'form-grid' },
        sec.passwordSet ? field('Password attuale', current) : null, field('Nuova password', p1, 'Almeno 8 caratteri.'), field('Ripeti', p2)),
      errBox,
      h('div', { class: 'form-actions' }, btn(sec.passwordSet ? 'Cambia password' : 'Imposta password', savePassword, 'btn-primary')),
      h('h4', { class: 'sub-title', text: 'Accesso da rete' }),
      lan, sec.passwordSet ? null : h('div', { class: 'hint', text: 'Imposta prima una password.' }), lanErr,
      h('div', { class: 'hint', text: `Indirizzo: http://<nome-del-PC>:${sec.lanPort} · Si applica al prossimo riavvio del motore.` }),
    ];
  }, { signal });

  // ---------------- avvio automatico (sola lettura) ----------------
  const loadAutostart = () => loadInto(autoCard.body, () => get('/api/settings/autostart', opts), a => [
    h('div', null, `Attività pianificata "BotMercati Engine": ${a.taskRegistered ? 'registrata' : 'non registrata'} `,
      h('span', { class: a.taskRegistered ? 'gain' : 'loss', text: mark(a.taskRegistered) }),
      ` · stato ${AUTOSTART_STATES(a.taskState)} · ultimo avvio ${dateTime(a.lastRunAt)}`),
    lastRunFailure(a.lastResult) ? h('div', { class: 'loss', text: lastRunFailure(a.lastResult) }) : null,
    h('div', null, `Finestra all'accesso: ${a.desktopAtLogon ? 'sì' : 'no'}`),
    h('div', { class: 'hint', text: 'Si configura con install.ps1.' }),
  ], { signal });

  // ---------------- backup ----------------
  async function backupNow() {
    try {
      const r = await post('/api/settings/backup', undefined, { quiet: true, signal });
      toast(`Backup creato: ${r?.file ?? '—'}`, 'success');
    } catch (e) { if (e.code !== 'aborted') toast(e.message, 'error'); }
  }
  const backupHint = h('div', { class: 'hint', text: `Cartella: ${DASH} (ultimi 14 giornalieri).` });
  backupCard.body.append(h('div', { class: 'form-actions' }, btn('Crea backup ora', backupNow)), backupHint);

  // ---------------- informazioni ----------------
  // E4: the engine's real loopback port and data folder (from /api/status), also used by the Backup hint
  const loadAbout = () => loadInto(aboutCard.body, async () => {
    const [s, sec] = await Promise.all([currentStatus() ?? get('/api/status', opts),
      get('/api/settings/security', opts).catch(e => { if (e.code === 'aborted') throw e; return null; })]);
    return { s, sec };
  }, ({ s, sec }) => {
    backupHint.textContent = `Cartella: ${backupFolderOf(s.dataFolder)} (ultimi 14 giornalieri).`;
    return [
      h('div', { class: 'kpi-value', text: `Bot Mercati ${s.version ?? DASH}` }),
      h('div', { class: 'hint', text: addressText(s.port, sec) }),
      h('div', { class: 'hint', text: `Cartella dei dati: ${s.dataFolder || DASH}` }),
    ];
  }, { signal });

  await Promise.all([loadRisk(), loadTax(), loadSummary(), loadSecurity(), loadAutostart(), loadAbout()]);
}

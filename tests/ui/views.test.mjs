import test from 'node:test';
import assert from 'node:assert/strict';
import { RISK_DEFAULTS, riskToForm, formToRisk, lossesFromForm, AUTOSTART_STATES, securityError, splitExpiredLosses, EXPIRED_LOSS, backupFolderOf, addressText, lastRunFailure }
  from '../../src/BotMercati.Engine/wwwroot/views/impostazioni.js';
import { journalQuery, hasMore, dataLines } from '../../src/BotMercati.Engine/wwwroot/views/diario.js';
import { splitIndexOf, marketOf, addYears, backtestDateErrors, paperEurBalance } from '../../src/BotMercati.Engine/wwwroot/views/simulazioni.js';
import { sortAlerts } from '../../src/BotMercati.Engine/wwwroot/views/pannello.js';
import { trendText } from '../../src/BotMercati.Engine/wwwroot/views/stime.js';
test('final review F27: a failed last run of the scheduled task is shown', () => {
  for (const ok of [null, undefined, '', '0x0', '0x41301', '0x41325', '0x41306']) assert.equal(lastRunFailure(ok), '', String(ok));
  assert.equal(lastRunFailure('0x8007052E'), 'Ultimo avvio dell\'attività non riuscito (codice 0x8007052E): password di Windows cambiata? Riesegui install.ps1.');
  assert.equal(lastRunFailure('0x1'), 'Ultimo avvio dell\'attività non riuscito (codice 0x1).');
});
test('risk limits convert between fractions and the percent form', () => {
  assert.deepEqual(RISK_DEFAULTS, { maxPositionWeight: 0.10, maxCryptoShareOfWealth: 0.20, maxOrderEur: 500, maxOrdersPerDay: 10, dailyLossLimit: 0.03, maxDrawdown: 0.15,
    maxLimitOffset: 0.005, maxSpread: 0.01, anomalyMovePct: 0.08, anomalyWindowMinutes: 5, anomalyPauseMinutes: 30, maxDataAgeSeconds: 120, maxClockSkewMs: 5000 });
  const f = riskToForm(RISK_DEFAULTS);
  assert.equal(f.maxPositionWeight, '10'); assert.equal(f.maxLimitOffset, '0,5'); assert.equal(f.maxOrderEur, '500'); assert.equal(f.maxClockSkewMs, '5.000');
  assert.deepEqual(formToRisk(f), { value: { ...RISK_DEFAULTS }, errors: [] });
  assert.deepEqual(formToRisk({ ...f, maxOrderEur: 'abc', maxOrdersPerDay: '2,5' }).errors,
    ['Importo massimo per ordine (€): valore non valido', 'Ordini massimi al giorno: intero da 1 a 100']);
  assert.equal(formToRisk({ ...f, dailyLossLimit: '12,5' }).value.dailyLossLimit, 0.125);
});
test('opening losses: crypto only from 2023, usable until year + 4, positive amounts', () => {
  const r = lossesFromForm([{ basket: 'financial', yearRealized: '2022', remainingEur: '1.234,50' }, { basket: 'crypto', yearRealized: '2022', remainingEur: '100' },
    { basket: 'financial', yearRealized: '2021', remainingEur: '5' }, { basket: 'crypto', yearRealized: '2024', remainingEur: '0' }], 2026);
  assert.deepEqual(r.errors, ['Riga 2: le minusvalenze crypto valgono solo dal 2023', 'Riga 3: minusvalenza scaduta (utilizzabile fino al 2025)', 'Riga 4: importo non valido']);
  assert.deepEqual(r.value, [{ basket: 'financial', yearRealized: 2022, remainingEur: 1234.5 }]);
});
test('journal filters become a Rome-midnight UTC query', () => {
  assert.equal(journalQuery({ kind: 'order', from: '2026-11-30', to: '2026-11-30', limit: 200 }),
    '/api/journal?from=2026-11-29T23%3A00%3A00.000Z&to=2026-11-30T23%3A00%3A00.000Z&kind=order&limit=200');
  assert.equal(journalQuery({ kind: '', from: '', to: '', limit: 200 }), '/api/journal?limit=200');
  assert.equal(journalQuery({ kind: '', from: '', to: '2026-12-31', limit: 400 }), '/api/journal?to=2026-12-31T23%3A00%3A00.000Z&limit=400');
});
test('the Verifica marker comes from the shown result (P48)', () => {
  const eq = Array.from({ length: 10 }, () => ({}));
  assert.equal(splitIndexOf({ outOfSample: {}, inSampleFraction: 0.7, equity: eq }), 7);
  assert.equal(splitIndexOf({ outOfSample: null, inSampleFraction: 0.7, equity: eq }), undefined);
  assert.equal(splitIndexOf({ outOfSample: {}, inSampleFraction: 1, equity: eq }), undefined);
  assert.equal(splitIndexOf({ outOfSample: {}, equity: eq }), undefined);
});
test('autostart tokens are shown in Italian (P47) and security errors map to messages', () => {
  assert.deepEqual(['notRegistered', 'disabled', 'ready', 'running', 'unknown', 'altro'].map(AUTOSTART_STATES),
    ['non registrata', 'disattivata', 'pronta', 'in esecuzione', 'sconosciuto', 'sconosciuto']);
  assert.equal(securityError({ code: 'wrong_password', message: 'x' }), 'Password attuale errata.');
  assert.equal(securityError({ code: 'password_too_short', message: 'x' }), 'Almeno 8 caratteri.');
  assert.equal(securityError({ code: 'password_not_set', message: 'Imposta la password' }), 'Imposta la password');
});
test('Pannello alerts: newest first by first sight; a refetch keeps known alerts and SSE journal alerts in place (U6)', () => {
  const seen = new Map(); const ids = l => l.map(a => a.id);
  const A = { id: 'pending-suggestions' }, B = { id: 'year-end' }, C = { id: 'stale:BTC/EUR' }, J = { id: 'j42' };
  assert.deepEqual(ids(sortAlerts([A, B], seen, 1)), ['pending-suggestions', 'year-end']);                 // first load: server order
  assert.deepEqual(ids(sortAlerts([J, A, B], seen, 2)), ['j42', 'pending-suggestions', 'year-end']);       // an SSE journal alert goes on top
  assert.deepEqual(ids(sortAlerts([B, A, C, J], seen, 3)), ['stale:BTC/EUR', 'j42', 'pending-suggestions', 'year-end']);   // refetch: reordered by the server, C new
  sortAlerts([A, J], seen, 4);
  assert.deepEqual([...seen.keys()].sort(), ['j42', 'pending-suggestions']);                               // gone alerts are forgotten
  assert.deepEqual(ids(sortAlerts([B, A, J], seen, 5)), ['year-end', 'j42', 'pending-suggestions']);       // and are new when they come back
});
test('Stime trend line: a null aboveSma200 means insufficient data (E2)', () => {
  assert.equal(trendText({ aboveSma200: null, sma200Slope20d: null }), 'Media a 200 giorni: dati insufficienti');
  assert.equal(trendText({ aboveSma200: true, sma200Slope20d: 0.012 }), 'Sopra la media a 200 giorni, pendenza 20 g +1,2%');
  assert.equal(trendText({ aboveSma200: false, sma200Slope20d: -0.003 }), 'Sotto la media a 200 giorni, pendenza 20 g -0,3%');
});
test('Simulazioni: the server date rules are checked before sending; market from the shared tokenizer (U7, U12)', () => {
  const today = '2026-12-01';
  assert.deepEqual(backtestDateErrors('2023-12-01', '2026-12-01', today), []);
  assert.deepEqual(backtestDateErrors('2026-12-01', '2026-12-01', today), ['La data iniziale deve precedere quella finale.']);
  assert.deepEqual(backtestDateErrors('', '2026-11-30', today), ['La data iniziale deve precedere quella finale.']);
  assert.deepEqual(backtestDateErrors('2026-01-01', '2026-12-02', today), ['La data finale non può essere nel futuro.']);
  assert.deepEqual(backtestDateErrors('2011-11-30', '2026-11-30', today), []);                                // exactly 15 years
  assert.deepEqual(backtestDateErrors('2011-11-29', '2026-11-30', today), ['Il periodo può essere al massimo di 15 anni.']);
  assert.deepEqual(backtestDateErrors('2010-01-01', '2026-12-31', today), ['La data finale non può essere nel futuro.', 'Il periodo può essere al massimo di 15 anni.']);
  assert.equal(addYears('2026-12-01', -3), '2023-12-01'); assert.equal(addYears('2024-02-29', -3), '2021-02-28'); assert.equal(addYears('2028-02-29', -15), '2013-02-28');
  assert.equal(marketOf(' btc/eur; eth/eur '), 'crypto'); assert.equal(marketOf('BTC/EUR ENI.MI'), 'stock'); assert.equal(marketOf(''), 'stock');
});
test('Fisco: expired stored losses are split off and never validated or sent (U8); backup folder from the data folder (E4)', () => {
  const losses = [{ basket: 'financial', yearRealized: 2021, remainingEur: 5 }, { basket: 'crypto', yearRealized: 2023, remainingEur: 10 }, { basket: 'financial', yearRealized: 2022, remainingEur: 7 }];
  const { active, expired } = splitExpiredLosses(losses, 2026);
  assert.deepEqual(expired, [losses[0]]); assert.deepEqual(active, [losses[1], losses[2]]);
  assert.deepEqual(lossesFromForm(active.map(l => ({ basket: l.basket, yearRealized: String(l.yearRealized), remainingEur: String(l.remainingEur) })), 2026),
    { value: [losses[1], losses[2]], errors: [] });
  assert.equal(EXPIRED_LOSS, 'scaduta (non più utilizzabile)');
  assert.equal(backupFolderOf('C:\\Users\\SHC\\AppData\\Local\\BotMercati\\data'), 'C:\\Users\\SHC\\AppData\\Local\\BotMercati\\data\\backups');
  assert.equal(backupFolderOf('D:\\bm\\data\\'), 'D:\\bm\\data\\backups'); assert.equal(backupFolderOf(undefined), '—');
});
test('Diario: "Carica altri" follows the last page count; data as key: value lines (U9)', () => {
  assert.equal(hasMore(200, 200), true); assert.equal(hasMore(150, 200), false); assert.equal(hasMore(2000, 2000), false);
  // fix round 1 (4f): it-IT numbers, sì/no, — for null; nested values stay JSON
  assert.deepEqual(dataLines({ clientOrderId: 'abc', qty: 0.5, equityEur: 10234.5, ok: true, previousClean: false, nested: { a: 1 }, none: null }),
    ['clientOrderId: abc', 'qty: 0,5', 'equityEur: 10.234,5', 'ok: sì', 'previousClean: no', 'nested: {"a":1}', 'none: —']);
  assert.deepEqual(dataLines([1, 2]), ['[1,2]']); assert.deepEqual(dataLines(1500), ['1.500']); assert.deepEqual(dataLines(null), []);
});
test('Informazioni: the address follows the LAN setting (fix round 1, 4c)', () => {
  assert.equal(addressText(8790, { lanEnabled: false, lanPort: 8791 }), "Interfaccia solo locale su 127.0.0.1:8790 finché non attivi l'accesso da rete.");
  assert.equal(addressText(8795, { lanEnabled: true, lanPort: 8791 }),
    "Interfaccia raggiungibile dalla rete su http://<nome-del-PC>:8791 e da questo PC su 127.0.0.1:8795 (l'accesso da rete vale dal prossimo riavvio del motore).");
  assert.equal(addressText(8790, null), 'Interfaccia su 127.0.0.1:8790.');
  assert.equal(addressText(undefined, { lanEnabled: false }), "Interfaccia solo locale su 127.0.0.1:— finché non attivi l'accesso da rete.");
});
test('paper card EUR balance: 0 without an EUR row, — only when the call failed (fix round 1, 4e)', () => {
  assert.equal(paperEurBalance({ asOf: null, items: [{ asset: 'BTC', total: 1 }, { asset: 'EUR', total: 10000 }] }), 10000);
  assert.equal(paperEurBalance({ asOf: null, items: [{ asset: 'BTC', total: 1 }] }), 0);
  assert.equal(paperEurBalance({ asOf: null, items: [] }), 0);
  assert.equal(paperEurBalance(null), null);
  assert.equal(paperEurBalance({ asOf: null, items: [], message: 'exchange non raggiungibile' }), null);
});

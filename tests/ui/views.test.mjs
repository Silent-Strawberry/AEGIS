import test from 'node:test';
import assert from 'node:assert/strict';
import { RISK_DEFAULTS, riskToForm, formToRisk, lossesFromForm, AUTOSTART_STATES, securityError } from '../../src/BotMercati.Engine/wwwroot/views/impostazioni.js';
import { journalQuery } from '../../src/BotMercati.Engine/wwwroot/views/diario.js';
import { splitIndexOf } from '../../src/BotMercati.Engine/wwwroot/views/simulazioni.js';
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

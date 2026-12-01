import test from 'node:test';
import assert from 'node:assert/strict';
import * as f from '../../src/BotMercati.Engine/wwwroot/format.js';
const NB = String.fromCodePoint(0xa0);
test('money, numbers and percent: it-IT with grouping, dash for missing', () => {
  assert.equal(f.eur(1234.56), `1.234,56${NB}€`); assert.equal(f.eur(-3.2), `-3,20${NB}€`); assert.equal(f.eur(1234567.891), `1.234.567,89${NB}€`);
  for (const v of [null, undefined, NaN, Infinity]) assert.equal(f.eur(v), '—');
  assert.equal(f.eurSigned(12.3), `+12,30${NB}€`); assert.equal(f.eurSigned(0), `0,00${NB}€`);
  assert.equal(f.num(1234.5, 2), '1.234,50'); assert.equal(f.qty(0.00012345), '0,00012345'); assert.equal(f.qty(1200), '1.200');
  assert.equal(f.pct(0.1234), '12,3%'); assert.equal(f.pct(-0.05, 2), '-5,00%'); assert.equal(f.pctSigned(0.0234), '+2,3%'); assert.equal(f.pct(null), '—');
  assert.equal(f.inputNumber(0.005 * 100), '0,5'); assert.equal(f.inputNumber(0.07 * 100), '7'); assert.equal(f.inputNumber(1500), '1.500'); assert.equal(f.inputNumber(null), '');
});
test('price: currency and decimals from the symbol', () => {
  assert.equal(f.price('ENI.MI', 13.456), `13,46${NB}€`); assert.equal(f.price('BTC/EUR', 81234.5), `81.234,50${NB}€`);
  assert.equal(f.price('ADA/EUR', 0.512345), `0,5123${NB}€`); assert.equal(f.price('AAPL', 1182.5), `1.182,50${NB}USD`); assert.equal(f.price('AAPL', null), '—');
  assert.equal(f.price('SHIB/EUR', 0.00001234), `0,00001234${NB}€`); assert.equal(f.price('ADA/EUR', 0.5), `0,5${NB}€`);   // final review M23
  assert.equal(f.price('BTC/EUR', 0), `0,00${NB}€`);
});
test('dates are shown and computed in Europe/Rome', () => {
  assert.equal(f.dateTime('2026-11-30T09:00:00Z'), '30/11/2026 10:00'); assert.equal(f.dateTime('2026-07-01T22:30:00Z'), '02/07/2026 00:30');
  assert.equal(f.time('2026-11-30T23:05:09Z'), '00:05:09'); assert.equal(f.dateTime(null), '—');
  assert.equal(f.date('2026-12-31'), '31/12/2026'); assert.equal(f.date('2026-12-31T23:30:00Z'), '01/01/2027');
  assert.equal(f.todayRome(Date.parse('2026-12-31T23:30:00Z')), '2027-01-01');
  assert.equal(f.romeMidnightUtc('2026-11-30'), '2026-11-29T23:00:00.000Z'); assert.equal(f.romeMidnightUtc('2026-07-01'), '2026-06-30T22:00:00.000Z');
  assert.equal(f.romeMidnightUtc('2026-03-29'), '2026-03-28T23:00:00.000Z'); assert.equal(f.romeMidnightUtc('2026-10-25'), '2026-10-24T22:00:00.000Z');  // DST switch days
});
test('ago and staleness', () => {
  const now = Date.parse('2026-11-30T09:02:30Z');
  assert.equal(f.ago('2026-11-30T09:02:00Z', now), 'adesso'); assert.equal(f.ago('2026-11-30T09:00:00Z', now), '2 min fa');
  assert.equal(f.ago('2026-11-30T06:00:00Z', now), '3 h fa'); assert.equal(f.ago('2026-11-28T09:00:00Z', now), '28/11/2026 10:00'); assert.equal(f.ago(null, now), '—');
  assert.equal(f.isStale('2026-11-30T09:00:29Z', 120, now), true); assert.equal(f.isStale('2026-11-30T09:00:31Z', 120, now), false); assert.equal(f.isStale(null, 120, now), true);
});
test('parseNumber accepts the same Italian input as ItalianNumber.TryParseDecimal', () => {
  for (const [t, v] of [['1.234,56', 1234.56], ['0,5', 0.5], ['€ 12', 12], ['-3,2', -3.2], [' 1.000 ', 1000], ['12 €', 12], ['1234,5', 1234.5], ['1.234.567,891', 1234567.891]])
    assert.equal(f.parseNumber(t), v, t);
  for (const t of [null, '', '   ', 'abc', '€', '1,2,3', '12.5', '1.23,4', '1,234.56', '12a']) assert.equal(f.parseNumber(t), null, String(t));
  // final review F18: a leading zero group is never a thousands group (0.123 is not 123)
  for (const t of ['0.123', '0.500', '00.123', '0.005', '-0.123,5']) assert.equal(f.parseNumber(t), null, t);
  assert.equal(f.parseNumber('1.234,56'), 1234.56);
});
test('labels, tones and fixed copy', () => {
  assert.equal(f.label('phase', 'continuous'), 'APERTA'); assert.equal(f.label('phase', 'open24h'), '24/7'); assert.equal(f.label('purpose', 'emergencyStop'), 'Stop di emergenza');
  assert.equal(f.label('journalKind', 'fill'), 'Eseguito'); assert.equal(f.label('phase', 'boh'), 'boh'); assert.equal(f.label('side', null), '—');
  assert.deepEqual(['continuous', 'openingAuction', 'closed'].map(p => f.phaseTone(p)), ['gain', 'warn', 'muted']);
  assert.deepEqual([1, -0.5, 0, null].map(v => f.tone(v)), ['gain', 'loss', '', '']);
  assert.equal(f.TAX_NOTE, 'Stima, da verificare con un commercialista.'); assert.equal(f.ESTIMATES_BANNER, 'Stime statistiche basate sul passato, non previsioni.');
});
test('percent <-> fraction helpers shared by the forms (U12)', () => {
  assert.equal(f.toPercent(0.005), 0.5); assert.equal(f.toPercent(0.07), 7); assert.equal(f.toPercent(1 / 3), 33.33333333);
  assert.equal(f.toFraction(0.5), 0.005); assert.equal(f.toFraction(12.5), 0.125); assert.equal(f.toFraction(7), 0.07);
});

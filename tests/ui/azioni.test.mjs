import test from 'node:test';
import assert from 'node:assert/strict';
import { SUGGESTION_TABS, priceLabel, executedAtFor } from '../../src/BotMercati.Engine/wwwroot/views/azioni.js';
import { label, currencyOf } from '../../src/BotMercati.Engine/wwwroot/format.js';
test('final review F20: a Scaduti tab between Eseguiti and Ignorati, labelled Scaduto', () => {
  assert.deepEqual(SUGGESTION_TABS.map(t => t.id), ['pending', 'executed', 'expired', 'ignored']);
  assert.equal(SUGGESTION_TABS[2].label, 'Scaduti');
  assert.equal(label('suggestionState', 'expired'), 'Scaduto');
});
test('final review M20: the price field names the currency; the execution day becomes 12:00 in Rome', () => {
  assert.equal(priceLabel('ENI.MI'), 'Prezzo (€)'); assert.equal(priceLabel('AAPL'), 'Prezzo (USD)');
  assert.equal(currencyOf('BTC/EUR'), 'EUR'); assert.equal(currencyOf('msft'), 'USD');
  assert.equal(executedAtFor('2026-12-01', '2026-12-01'), null);
  assert.equal(executedAtFor('2026-11-30', '2026-12-01'), '2026-11-30T11:00:00.000Z');
  assert.equal(executedAtFor('2026-07-01', '2026-12-01'), '2026-07-01T10:00:00.000Z');
  assert.equal(executedAtFor('', '2026-12-01'), null);
});

import test from 'node:test';
import assert from 'node:assert/strict';
import { backoffMs, streamUrl, downloadUrl, stopFailureText } from '../../src/BotMercati.Engine/wwwroot/api.js';
test('final review M21: a STOP that timed out on a stopped bot says the cancels are still running', () => {
  assert.equal(stopFailureText({ running: false }), 'Bot fermato; annullamento degli ordini in corso');
  assert.match(stopFailureText({ running: true }), /^Motore non raggiungibile: STOP non inviato/);
  assert.match(stopFailureText(null), /^Motore non raggiungibile: STOP non inviato/);
});
test('SSE reconnects after 1, 2, 5 s, then every 5 s', () => assert.deepEqual([0, 1, 2, 3, 10].map(n => backoffMs(n)), [1000, 2000, 5000, 5000, 5000]));
test('token goes in the query only for EventSource and downloads, and only when present', () => {
  assert.equal(streamUrl('ab12'), '/api/stream?token=ab12'); assert.equal(streamUrl(''), '/api/stream');
  assert.equal(downloadUrl('/api/journal.csv', 'ab12'), '/api/journal.csv?token=ab12'); assert.equal(downloadUrl('/api/journal.csv', ''), '/api/journal.csv');
});

import test from 'node:test';
import assert from 'node:assert/strict';
import { backoffMs, streamUrl, downloadUrl } from '../../src/BotMercati.Engine/wwwroot/api.js';
test('SSE reconnects after 1, 2, 5 s, then every 5 s', () => assert.deepEqual([0, 1, 2, 3, 10].map(n => backoffMs(n)), [1000, 2000, 5000, 5000, 5000]));
test('token goes in the query only for EventSource and downloads, and only when present', () => {
  assert.equal(streamUrl('ab12'), '/api/stream?token=ab12'); assert.equal(streamUrl(''), '/api/stream');
  assert.equal(downloadUrl('/api/journal.csv', 'ab12'), '/api/journal.csv?token=ab12'); assert.equal(downloadUrl('/api/journal.csv', ''), '/api/journal.csv');
});

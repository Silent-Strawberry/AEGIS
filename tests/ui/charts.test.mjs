import test from 'node:test';
import assert from 'node:assert/strict';
import { segments, extent, linear, rangeLayout } from '../../src/BotMercati.Engine/wwwroot/charts.js';
test('segments break lines at null and NaN', () => {
  assert.deepEqual(segments([1, null, 2, 3, NaN, 4]), [[0], [2, 3], [5]]); assert.deepEqual(segments([null, null]), []);
});
test('extent ignores gaps and pads a flat series', () => {
  assert.deepEqual(extent([[1, null, 3], [2, NaN]]), { min: 1, max: 3 }); assert.deepEqual(extent([[5, 5]]), { min: 4.95, max: 5.05 });
  assert.deepEqual(extent([[0]]), { min: -1, max: 1 }); assert.equal(extent([[null], []]), null);
});
test('linear maps domain to range, inverted y included', () => {
  assert.equal(linear([0, 10], [100, 0])(5), 50); assert.equal(linear([90, 110], [0, 200])(95), 50);
});
test('rangeLayout places the 95% and 68% bands and the last price', () => {
  const r = { low95: 90, low68: 95, high68: 105, high95: 110 };
  assert.deepEqual(rangeLayout(r, 100, 200), { x95a: 0, x68a: 50, x68b: 150, x95b: 200, xLast: 100 });
  assert.deepEqual(rangeLayout(r, 120, 300), { x95a: 0, x68a: 50, x68b: 150, x95b: 200, xLast: 300 });
  assert.equal(rangeLayout({ ...r, low68: null }, 100, 200), null);
});
test('linear on a zero-span domain maps to the middle; rangeLayout with low95 == high95 == last is centred (M10)', () => {
  assert.equal(linear([5, 5], [0, 100])(5), 50); assert.equal(linear([5, 5], [0, 100])(7), 50);
  const flat = { low95: 100, low68: 100, high68: 100, high95: 100 };
  const mid = { x95a: 100, x68a: 100, x68b: 100, x95b: 100, xLast: 100 };
  assert.deepEqual(rangeLayout(flat, 100, 200), mid); assert.deepEqual(rangeLayout(flat, 100, 200, 4), mid);
});

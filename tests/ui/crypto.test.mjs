import test from 'node:test';
import assert from 'node:assert/strict';
import { modeErrorText, removeStopsBlock, emergencyStopCell } from '../../src/BotMercati.Engine/wwwroot/views/crypto.js';
const err = (status, code, message, body) => ({ status, code, message, body });
test('final review F12/F13: stop removal blocked while running in REALE; a missing REALE stop reads non piazzato', () => {
  assert.equal(removeStopsBlock({ running: true, mode: 'live' }), 'Ferma il bot prima di rimuovere gli stop di emergenza.');
  assert.equal(removeStopsBlock({ running: false, mode: 'live' }), null);
  assert.equal(removeStopsBlock({ running: true, mode: 'paper' }), null);
  assert.equal(removeStopsBlock(null), null);
  assert.deepEqual(emergencyStopCell({ emergencyStopPlaced: false, emergencyStopPrice: null }), { text: 'non piazzato', cls: 'loss' });
  assert.deepEqual(emergencyStopCell({ emergencyStopPlaced: true, emergencyStopPrice: 82 }), { text: null, cls: '' });
  assert.equal(emergencyStopCell({ emergencyStopPlaced: null, emergencyStopPrice: null }), null);
});
test('modeErrorText branches on the error code; other 422 messages are shown as sent', () => {
  assert.equal(modeErrorText(err(400, 'confirm_required', 'x')), 'Scrivi ATTIVA in maiuscolo.');
  assert.equal(modeErrorText(err(401, 'wrong_password', 'x')), 'Password errata.');
  assert.equal(modeErrorText(err(422, 'live_not_allowed', 'x', { checks: [{ ok: true, label: 'A' }, { ok: false, label: 'B' }, { ok: false, label: 'C' }] })), 'Requisiti non soddisfatti: B, C');
  assert.equal(modeErrorText(err(422, 'invalid_request', 'Richiesta non valida')), 'Richiesta non valida');
  assert.equal(modeErrorText(err(409, 'password_not_set', 'Imposta la password')), 'Imposta la password');
});

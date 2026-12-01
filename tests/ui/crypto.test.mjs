import test from 'node:test';
import assert from 'node:assert/strict';
import { modeErrorText } from '../../src/BotMercati.Engine/wwwroot/views/crypto.js';
const err = (status, code, message, body) => ({ status, code, message, body });
test('modeErrorText branches on the error code; other 422 messages are shown as sent', () => {
  assert.equal(modeErrorText(err(400, 'confirm_required', 'x')), 'Scrivi ATTIVA in maiuscolo.');
  assert.equal(modeErrorText(err(401, 'wrong_password', 'x')), 'Password errata.');
  assert.equal(modeErrorText(err(422, 'live_not_allowed', 'x', { checks: [{ ok: true, label: 'A' }, { ok: false, label: 'B' }, { ok: false, label: 'C' }] })), 'Requisiti non soddisfatti: B, C');
  assert.equal(modeErrorText(err(422, 'invalid_request', 'Richiesta non valida')), 'Richiesta non valida');
  assert.equal(modeErrorText(err(409, 'password_not_set', 'Imposta la password')), 'Imposta la password');
});

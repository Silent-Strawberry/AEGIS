import test from 'node:test';
import assert from 'node:assert/strict';
import { strategyToFields, fieldsToStrategy, parseSymbols, symbolTokens, italianizeServerMessage } from '../../src/BotMercati.Engine/wwwroot/strategy.js';
const DEF = { kind: 'trend', trend: null, pac: null, rebalance: null };
test('untouched trend defaults are sent as null so the server default (and its ParamsHash) is used', () => {
  const f = strategyToFields(DEF);
  assert.equal(f.trend.riskPerTrade, '1'); assert.equal(f.trend.maxPositionWeight, '10'); assert.equal(f.trend.takeProfitR, '2; 3'); assert.equal(f.trend.takeProfitFraction, '1/3');
  assert.deepEqual(fieldsToStrategy('trend', f), { value: DEF, errors: [] });
  const SERVER_DEF = { kind: 'trend', trend: { smaLong: 200, smaShort: 50, rsiPeriod: 14, rsiMaxEntry: 75, atrPeriod: 14, atrStopMultiplier: 3, momentumLookback: 126, riskPerTrade: 0.01, maxPositionWeight: 0.10, belowSmaSellFraction: 0.5, takeProfitR: null, takeProfitFraction: 0.3333333333333333, emergencyStopFactor: 2 }, pac: null, rebalance: null };
  assert.deepEqual(strategyToFields(SERVER_DEF).trend, f.trend);
  assert.deepEqual(fieldsToStrategy('trend', strategyToFields(SERVER_DEF)), { value: DEF, errors: [] });
});
test('edited trend params become an explicit object with fractions', () => {
  const f = strategyToFields(DEF); f.trend.riskPerTrade = '2'; f.trend.takeProfitR = '1,5; 3';
  const { value, errors } = fieldsToStrategy('trend', f);
  assert.deepEqual(errors, []); assert.equal(value.trend.riskPerTrade, 0.02); assert.deepEqual(value.trend.takeProfitR, [1.5, 3]);
  assert.equal(value.trend.smaLong, 200); assert.equal(value.trend.maxPositionWeight, 0.1); assert.equal(value.trend.takeProfitFraction, 1 / 3);
  assert.deepEqual(strategyToFields(value).trend, f.trend);
  f.trend.smaLong = '40'; f.trend.rsiPeriod = '1,5';
  assert.deepEqual(fieldsToStrategy('trend', f).errors, ['Periodo RSI: intero da 2 a 50', 'La media corta deve essere minore della media lunga']);
});
test('pac and rebalance validate', () => {
  assert.deepEqual(fieldsToStrategy('pac', { pac: { amountEur: '1.000', everyDays: '30' } }).value, { kind: 'pac', trend: null, pac: { amountEur: 1000, everyDays: 30 }, rebalance: null });
  assert.deepEqual(fieldsToStrategy('pac', { pac: { amountEur: '0', everyDays: '0' } }).errors, ['Importo PAC: deve essere maggiore di 0', 'Ogni quanti giorni: intero da 1 a 365']);
  const rb = { weights: [{ symbol: 'btc/eur', weight: '60' }, { symbol: 'ETH/EUR', weight: '40' }], absoluteBand: '5', relativeBand: '25' };
  assert.deepEqual(fieldsToStrategy('rebalance', { rebalance: rb }).value.rebalance, { targetWeights: { 'BTC/EUR': 0.6, 'ETH/EUR': 0.4 }, absoluteBand: 0.05, relativeBand: 0.25 });
  assert.deepEqual(fieldsToStrategy('rebalance', { rebalance: { ...rb, weights: [{ symbol: 'BTC/EUR', weight: '70' }] } }).errors, ['I pesi devono sommare 100% (ora 70%)']);
  // P77: bands are validated after the weight errors
  {
  const rb = { weights: [{ symbol: 'BTC/EUR', weight: '100' }], absoluteBand: '0', relativeBand: '101' };
  assert.deepEqual(fieldsToStrategy('rebalance', { rebalance: rb }).errors, ['Banda assoluta (punti %): valore da 0,01 a 50', 'Banda relativa (%): valore da 0,01 a 100']);
  assert.deepEqual(fieldsToStrategy('rebalance', { rebalance: { ...rb, weights: [{ symbol: 'BTC/EUR', weight: '70' }], absoluteBand: '50', relativeBand: '100' } }).errors, ['I pesi devono sommare 100% (ora 70%)']);
  }
});
test('parseSymbols normalizes, dedupes and validates per market', () => {
  assert.deepEqual(parseSymbols(' btc/eur, ETH/EUR ;btc/eur ', 'crypto'), { symbols: ['BTC/EUR', 'ETH/EUR'], errors: [] });
  assert.deepEqual(parseSymbols('BTC/USDT', 'crypto').errors, ['BTC/USDT: solo coppie in EUR, es. BTC/EUR']);
  assert.deepEqual(parseSymbols('eni.mi aapl', 'stock'), { symbols: ['ENI.MI', 'AAPL'], errors: [] });
  // P77: C# property names in 422 messages become Italian labels, whole words only
  assert.equal(italianizeServerMessage('SmaShort must be less than SmaLong.'), 'Media corta (giorni) must be less than Media lunga (giorni).');
  assert.equal(italianizeServerMessage('TakeProfitR e TakeProfitFraction'), 'Prese di profitto (R) e Frazione venduta a ogni presa di profitto');
  assert.equal(italianizeServerMessage('MySmaLong SmaLongX Foo'), 'MySmaLong SmaLongX Foo');
});
test('P65 fraction mapping, semantic defaults and stock symbol errors', () => {
  const withFraction = v => strategyToFields({ kind: 'trend', trend: { takeProfitFraction: v, takeProfitR: null }, pac: null, rebalance: null }).trend.takeProfitFraction;
  assert.equal(withFraction(0.5), '1/2'); assert.equal(withFraction(0.25), '1/4'); assert.equal(withFraction(0.3333333333333333), '1/3');
  const f = strategyToFields(DEF); f.trend.maxPositionWeight = '10,0'; f.trend.takeProfitR = '2;3'; f.trend.riskPerTrade = '1,00';
  assert.deepEqual(fieldsToStrategy('trend', f), { value: DEF, errors: [] });
  assert.deepEqual(parseSymbols('ENI MI,@@', 'stock').errors, ['@@: simbolo non valido, es. ENI.MI o AAPL']);
  assert.deepEqual(parseSymbols('-X', 'stock').errors, ['-X: simbolo non valido, es. ENI.MI o AAPL']);
});
test('rebalance targets are validated per market', () => {
  const rb = symbol => ({ weights: [{ symbol, weight: '100' }], absoluteBand: '5', relativeBand: '25' });
  assert.deepEqual(fieldsToStrategy('rebalance', { rebalance: rb('BTC/USDT') }, 'crypto').errors, ['Riga 1: BTC/USDT: solo coppie in EUR, es. BTC/EUR']);
  assert.deepEqual(fieldsToStrategy('rebalance', { rebalance: rb('ENI.MI') }, 'crypto').errors, ['Riga 1: ENI.MI: solo coppie in EUR, es. BTC/EUR']);
  assert.deepEqual(fieldsToStrategy('rebalance', { rebalance: rb('btc/eur') }, 'crypto').errors, []);
  assert.deepEqual(fieldsToStrategy('rebalance', { rebalance: rb('BTC/EUR') }, 'stock').errors, ['Riga 1: BTC/EUR: simbolo non valido, es. ENI.MI o AAPL']);
  assert.deepEqual(fieldsToStrategy('rebalance', { rebalance: rb('eni.mi') }, 'stock').value.rebalance.targetWeights, { 'ENI.MI': 1 });
});
test('symbolTokens is the one tokenizer of the symbol fields (U12)', () => {
  assert.deepEqual(symbolTokens(' btc/eur, ETH/EUR ;;  eni.mi\n'), ['BTC/EUR', 'ETH/EUR', 'ENI.MI']);
  assert.deepEqual(symbolTokens(null), []); assert.deepEqual(symbolTokens(' , ; '), []);
});

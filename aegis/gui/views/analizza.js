// Analisi statistica e probabilistica di un titolo (comando `aegis analizza`).
import { h, field, textInput, btn } from '../ui.js';
import { market } from '../api.js';
import { jobConsole } from '../console.js';

export const title = 'Analizza un titolo';

const EXAMPLES = { 'aegis.toml': ['AAPL', 'MSFT', 'NVDA', 'SPY'], 'aegis_europa.toml': ['ENI.MI', 'ASML.AS', 'SAP.DE', 'MC.PA'], 'aegis_crypto.toml': ['BTC-USD', 'ETH-USD', 'SOL-USD', 'XRP-USD'] };

export async function mount(root, { signal } = {}) {
  const input = textInput({ placeholder: 'es. AAPL, ENI.MI, ASML.AS' });
  const runner = jobConsole('Analisi', { emptyText: "Scrivi il simbolo Yahoo Finance di un titolo e premi Analizza.\n\nVedrai: trend e momentum, volatilità, VaR e CVaR, P(su), drift e Kelly, intervalli di prezzo previsti\na 1 settimana, 1 mese, 3 mesi e 1 anno, e la probabilità di toccare prima il target o lo stop." });
  const go = () => {
    const s = input.value.trim().toUpperCase();
    if (!s) { input.focus(); return; }
    runner.run('analizza', [s], signal);
  };
  input.addEventListener('keydown', e => { if (e.key === 'Enter') go(); });
  const ex = EXAMPLES[market()] ?? [];
  root.append(
    h('div', { class: 'inline-form' }, field('Titolo', input), btn('Analizza', go, 'btn-primary'),
      ex.length ? h('div', { class: 'chip-row' }, ex.map(s => h('button', { class: 'chip', attrs: { type: 'button' }, text: s, on: { click: () => { input.value = s; go(); } } }))) : null),
    runner.el,
    h('div', { class: 'hint', text: "Un titolo fuori dall'universo del mercato viene scaricato e aggiunto solo per questa analisi." }));
  input.focus();
}

// Analisi statistica e probabilistica di un titolo (comando `aegis analizza`).
import { h, field, textInput, btn } from '../ui.js';
import { get, withMarket, market } from '../api.js';
import { jobConsole } from '../console.js';
import { desc } from '../widgets.js';

export const title = 'Analizza un titolo';

const EXAMPLES = { 'aegis.toml': ['AAPL', 'MSFT', 'NVDA', 'SPY'], 'aegis_europa.toml': ['ENI.MI', 'ASML.AS', 'SAP.DE', 'MC.PA'], 'aegis_crypto.toml': ['BTC-USD', 'ETH-USD', 'SOL-USD', 'XRP-USD'] };

export async function mount(root, { signal } = {}) {
  const input = textInput({ placeholder: 'es. AAPL, ENI.MI, ASML.AS' });
  const runner = jobConsole('Analisi', { emptyText: "Scrivi il simbolo Yahoo Finance di un titolo e premi Analizza.\n\nVedrai: trend e momentum, Checklist dei Maestri (Minervini Stage 2, Buffett/Munger, VCP, Position Sizing 1% Risk, Trappole),\nvolatilità, VaR e CVaR, P(su), drift e Kelly, intervalli di prezzo previsti e probabilità target contro stop." });
  const go = () => {
    const s = input.value.trim().toUpperCase();
    if (!s) { input.focus(); return; }
    runner.run('analizza', [s], signal);
  };
  input.addEventListener('keydown', e => { if (e.key === 'Enter') go(); });
  const ex = EXAMPLES[market()] ?? [];
  const leadersRow = h('div', { class: 'chip-row' });
  get(withMarket('/api/screener'), { quiet: true, signal, timeoutMs: 60000 }).then(d => {
    const top = (d?.leader ?? []).slice(0, 6);
    if (!top.length) return;
    leadersRow.replaceChildren(
      h('span', { class: 'hint', text: 'Top Leader Stage 2 di oggi:' }),
      ...top.map(r => h('button', {
        class: 'chip gain',
        attrs: { type: 'button', title: `Minervini ${r.minervini}/5 · Buffett ${r.buffett}/3 · VCP ${typeof r.vcpRatio === 'number' ? r.vcpRatio.toFixed(2) : '—'}` },
        text: `${r.titolo}${r.vcpReady ? '*' : ''}`,
        on: { click: () => { input.value = r.titolo; go(); } },
      })),
    );
  }).catch(() => {});
  root.append(
    desc('Analizza un titolo: cosa ottieni', [
      "Scrivi il simbolo di un titolo, di un ETF o di una crypto nel formato di Yahoo Finance e AEGIS ne fa un'analisi statistica e probabilistica completa sui prezzi giornalieri rettificati per dividendi e split. Funziona anche per titoli fuori dall'universo del bot: vengono scaricati e aggiunti solo per questa analisi.",
      "Formati dei simboli: azioni USA senza suffisso (AAPL, MSFT), Borsa di Milano con .MI (ENI.MI, ISP.MI), Xetra con .DE (SAP.DE), Parigi con .PA (MC.PA), Amsterdam con .AS (ASML.AS), crypto con -USD (BTC-USD).",
    ], [
      'Regime di mercato: la fase in cui si trova il mercato (rialzista, neutrale, difensiva o di crisi), con ampiezza e VIX.',
      "Trend e momentum: distanza dalla media a 200 sedute, rendimenti a 1, 3, 6 e 12 mesi, forza del trend (R2 ed efficiency ratio), RSI e distanza dai massimi dell'ultimo anno.",
      'Checklist dei Maestri & Trappole: punteggio Minervini Stage 2 (0-5), Qualità Buffett/Munger (0-3), setup VCP (contrazione volatilità 10g/60g), Position Sizing con rischio 1% (stop 2×ATR) e rilevazione automatica di Red Flags (Falling Knife, Euforia, Whipsaw, Volatilità estrema).',
      'Rischio: volatilità annua stimata (media tra EWMA e 60 sedute), ATR, VaR e CVaR al 95% su un giorno, cioè quanto si può perdere in una giornata storta e in media nelle peggiori.',
      'Modello probabilistico: probabilità di rialzo a 63 sedute e di fare meglio della metà dei titoli, misurate fuori campione; drift prudente e frazione di Kelly come tetto teorico.',
      'Intervalli di prezzo: dove potrebbe trovarsi il prezzo tra 1 settimana, 1 mese, 3 mesi e 1 anno (percentili 5, 25, 50, 75 e 95).',
      'Target contro stop: la probabilità di toccare prima un obiettivo di guadagno o lo stop di protezione, per rapporti rischio/rendimento 1, 2 e 3.',
      'Sono stime sul passato con un modello lognormale: non sono previsioni né consigli di investimento.',
    ]),
    h('div', { class: 'inline-form' }, field('Titolo', input), btn('Analizza', go, 'btn-primary'),
      ex.length ? h('div', { class: 'chip-row' }, ex.map(s => h('button', { class: 'chip', attrs: { type: 'button' }, text: s, on: { click: () => { input.value = s; go(); } } }))) : null),
    leadersRow,
    runner.el,
    h('div', { class: 'hint', text: "Un titolo fuori dall'universo del mercato viene scaricato e aggiunto solo per questa analisi." }));
  input.focus();
}

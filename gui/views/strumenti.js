// Strumenti: aggiornamento dei dati, calibrazione dei parametri e guida dei comandi.
import { get, marketName, market } from '../api.js';
import { h, card, field, textInput, btn, confirmModal } from '../ui.js';
import { jobConsole } from '../console.js';

export const title = 'Strumenti';

export async function mount(root, { signal } = {}) {
  const runner = jobConsole('Output', { emptyText: 'Scegli un\'operazione qui sopra.' });

  const data = card('Dati di mercato');
  data.body.append(
    h('p', { class: 'muted', text: 'Scarica da Yahoo Finance lo storico giornaliero di tutti i titoli del mercato attivo, rettificato per dividendi e split. Si usa la cache locale nella cartella data.' }),
    btn('Aggiorna i dati', () => runner.run('aggiorna', [], signal), 'btn-primary'));

  const prove = textInput({ value: '2000', inputmode: 'numeric' });
  const seme = textInput({ value: '1', inputmode: 'numeric' });
  const cal = card('Calibrazione dei parametri');
  cal.body.append(
    h('p', { class: 'muted', text: `Cerca i parametri migliori in walk-forward (ogni finestra di test usa solo i dati precedenti) e li salva in ${market()}, scrivendo anche il report dei risultati. Anni di training ed ensemble sono quelli del file di configurazione. Richiede da qualche minuto a molto di più: puoi continuare a usare le altre viste.` }),
    h('div', { class: 'inline-form' }, field('Prove per finestra', prove), field('Seme', seme),
      btn('Avvia la calibrazione', async () => {
        const ok = await confirmModal({ title: `Calibrare ${marketName()}?`, text: `I parametri di ${market()} verranno sostituiti da quelli nuovi. Il paper trading già avviato non cambia: usa i parametri congelati al suo avvio.`, confirmLabel: 'Calibra' });
        if (ok) runner.run('calibra', ['--prove', prove.value.trim() || '2000', '--seme', seme.value.trim() || '1'], signal);
      }, 'btn-primary')));

  const guide = card('Guida dei comandi (riga di comando)');
  const pre = h('pre', { class: 'console', text: 'Carico…' });
  guide.body.append(pre);
  get('/api/guida', { quiet: true, signal }).then(r => { pre.textContent = r?.testo?.trim() ?? ''; }).catch(() => { pre.textContent = 'Guida non disponibile.'; });

  root.append(h('div', { class: 'two-col' }, data.el, cal.el), h('div', { class: 'hint', text: ' ' }), runner.el, guide.el,
    h('div', { class: 'hint', text: 'AVVERTENZA: AEGIS è uno strumento di analisi statistica, non consulenza finanziaria. I rendimenti passati o simulati non garantiscono quelli futuri.' }));
}

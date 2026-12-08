// Impostazioni simulazioni (visibile solo in modalita' SIMULAZIONE): avvio e modifica delle simulazioni che
// imparano per ogni mercato, impostazioni del bot automatico, cosa ha imparato, i suoi errori e le posizioni attuali.
import { get, post, withMarket, marketName, marketList, market, setMarket } from '../api.js';
import { h, card, loadInto, table, field, textInput, select, btn, confirmModal, toast, checkbox } from '../ui.js';
import { pct, pctSigned, num, date, tone, qty, inputNumber, parseNumber } from '../format.js';
import { money, jobConsole } from '../console.js';
import { desc, kpi, downloadCsv, periodChart, portfolioLive, simPortfolio } from '../widgets.js';
import { runKairaRequest, renderPostMortem } from '../kaira.js';

export const title = 'Impostazioni simulazioni';

export async function mount(root, { signal } = {}) {
  root.append(desc('Impostazioni simulazioni', [
    'Qui avvii, cambi e controlli le simulazioni che imparano: il bot parte da una data del passato senza conoscere il futuro, ogni periodo ristudia il mercato usando solo i dati già visti e poi investe con soldi finti. Alla fine di ogni periodo confronta le sue previsioni con quello che è successo davvero e corregge i parametri.',
    'Questa pagina è visibile solo in modalità SIMULAZIONE: in REALE il bot continua a far avanzare le simulazioni, ma non le puoi ricominciare per non cambiare il portafoglio che i conti reali copiano.',
  ], ['Panoramica dei mercati: lo stato della simulazione di ogni mercato; "Apri" mostra i dettagli qui sotto.',
    'Bot automatico: quali mercati segue e ogni quanto aggiorna dati e simulazioni.',
    'Cosa ha imparato, come sbaglia e posizioni attuali: il diario degli studi, i periodi andati peggio dell\'indice, le operazioni peggiori e migliori, il portafoglio con i prezzi in diretta.']));

  // ---- panoramica dei mercati e bot automatico ----
  const overview = card('Panoramica delle simulazioni');
  const ovBox = h('div');
  overview.body.append(ovBox);
  const botCard = card('Bot automatico');
  const botBox = h('div');
  botCard.body.append(botBox);
  const box = h('div');
  const runner = jobConsole('Studio in corso', { emptyText: '' });
  runner.el.hidden = true;
  root.append(h('div', { class: 'two-col' }, overview.el, botCard.el), h('div', { class: 'section-title', text: `Dettagli: ${marketName()}` }), box, runner.el);

  loadInto(ovBox, async () => Promise.all(marketList().map(async m => {
    try { return { m, r: await get(`/api/simulazione?m=${encodeURIComponent(m.file)}`, { quiet: true, signal }) }; } catch { return { m, r: null }; }
  })), rows => table([
    { label: 'Mercato', value: x => h('span', { class: x.m.file === market() ? 'gain' : '', text: x.m.nome }) },
    { label: 'Stato', value: x => (x.r && x.r.attiva !== false && x.r.curva ? `dal ${date(x.r.inizio)}` : 'non avviata') },
    { label: 'Valore', num: true, value: x => (x.r?.curva ? money(x.r.valore, x.r.valuta, 0) : '—') },
    { label: 'Annuo', num: true, value: x => (x.r?.curva ? h('span', { class: tone(x.r.cagr - x.r.indiceCagr), text: pctSigned(x.r.cagr, 1) }) : '—') },
    { label: 'Indice', num: true, value: x => (x.r?.curva ? pctSigned(x.r.indiceCagr, 1) : '—') },
    { label: 'Studi', num: true, value: x => (x.r?.curva ? String(x.r.studi) : '—') },
    { label: '', value: x => (x.m.file === market() ? h('span', { class: 'muted', text: 'aperta' }) : btn('Apri', () => setMarket(x.m.file), 'btn-ghost')) },
  ], rows), { signal });

  const loadBot = () => loadInto(botBox, () => get('/api/bot', { quiet: true, signal }), b => {
    const checks = (b.tuttiMercati ?? []).map(m => {
      const c = checkbox(`${m.nome}${m.simulazione ? '' : ' (nessuna simulazione)'}`, m.gestito || (!b.inEsecuzione && m.simulazione));
      c.input.disabled = !m.simulazione;
      c.file = m.file;
      return c;
    });
    const every = select([['1', '1 minuto'], ['5', '5 minuti'], ['15', '15 minuti'], ['30', '30 minuti'], ['60', '1 ora'], ['240', '4 ore'], ['1440', '1 giorno']].map(([v, l]) => ({ value: v, label: l })), String(b.intervalloMinuti ?? 30));
    const start = async () => {
      const files = checks.filter(c => c.input.checked && !c.input.disabled).map(c => c.file);
      if (!files.length) { toast('Scegli almeno un mercato con una simulazione avviata.', 'warn'); return; }
      try { await post('/api/bot/avvia', { mercati: files, intervallo: Number(every.value) }); toast(b.inEsecuzione ? 'Impostazioni del bot aggiornate.' : 'Bot avviato in simulazione.', 'success'); loadBot(); } catch { /* errore mostrato */ }
    };
    return [
      h('div', { class: 'inline-row' }, h('span', { class: `pill ${b.inEsecuzione ? 'pill-run' : ''}`, text: b.inEsecuzione ? 'IN ESECUZIONE' : 'IN PAUSA' }),
        b.ultimoCiclo ? h('span', { class: 'hint', text: `ultimo ciclo ${new Date(b.ultimoCiclo * 1000).toLocaleString('it-IT')}` }) : null),
      h('h4', { class: 'sub-title', text: 'Mercati seguiti dal bot' }), h('div', { class: 'chip-row' }, checks),
      field('Un ciclo ogni', every, 'A ogni ciclo: aggiorna i dati, fa avanzare la simulazione e registra le operazioni nel diario.'),
      h('div', { class: 'form-actions' }, btn(b.inEsecuzione ? 'Applica e continua' : 'Avvia il bot', start, 'btn-primary'),
        b.inEsecuzione ? btn('Metti in pausa', async () => { try { await post('/api/bot/pausa'); loadBot(); } catch { /* errore mostrato */ } }, 'btn-ghost') : null,
        btn('Fai un ciclo ora', async () => { try { await post('/api/bot/ciclo'); toast('Ciclo avviato.', 'info'); } catch { /* errore mostrato */ } }, 'btn-ghost')),
    ];
  }, { signal });
  loadBot();

  const load = () => loadInto(box, () => get(withMarket('/api/simulazione'), { signal }), d => render(d), { signal });

  async function run(args, msg) {
    runner.el.hidden = false;
    runner.el.scrollIntoView({ behavior: 'smooth', block: 'start' });
    const j = await runner.run('simula', args, signal);
    if (j?.codice === 0) { toast(msg, 'success'); load(); }
  }

  function startForm(d, restart) {
    const da = textInput({ placeholder: 'automatica (dopo gli anni di studio iniziali)' });
    const cap = textInput({ value: inputNumber(d?.capitale ?? d?.capitalePredefinito ?? 10000, 2), inputmode: 'decimal' });
    const mesi = select([{ value: '6', label: 'ogni 6 mesi' }, { value: '12', label: 'ogni 12 mesi' }, { value: '24', label: 'ogni 24 mesi (come il walk-forward validato)' }], String(d?.mesiPerPeriodo ?? 24));
    const prove = select([{ value: '300', label: 'rapido (300 prove)' }, { value: '1000', label: 'normale (1000 prove)' }, { value: '2000', label: 'accurato (2000 prove, come la calibrazione)' }], '2000');
    const go = async () => {
      const capParsed = parseNumber(cap.value.trim());
      if (capParsed === null || !(capParsed > 0)) {
        toast('Capitale non valido (inserisci un importo positivo).', 'warn');
        return;
      }
      const daVal = da.value.trim();
      if (daVal && !/^\d{4}-\d{2}-\d{2}$/.test(daVal)) {
        toast('Data di inizio non valida (usa AAAA-MM-GG).', 'warn');
        return;
      }
      if (restart && !(await confirmModal({ title: 'Cambiare la simulazione?', text: 'La simulazione attuale e tutto ciò che il bot ha imparato su questo mercato verranno sostituiti da una nuova simulazione con queste impostazioni.', confirmLabel: 'Ricomincia', danger: true }))) return;
      const args = ['--capitale', String(capParsed), '--mesi', mesi.value, '--prove', prove.value];
      if (daVal) args.push('--da', daVal);
      run(args, 'Simulazione pronta.');
    };
    const c = card(restart ? 'Cambia la simulazione (ricomincia con nuove impostazioni)' : `Avvia la simulazione che impara (${marketName()})`);
    c.body.append(...[
      restart ? null : h('p', { class: 'muted', text: "Il bot parte da una data del passato senza conoscere il futuro. Ogni periodo ristudia il mercato usando solo i dati già visti (calibra i parametri come fa `calibra`), poi investe con quello che ha imparato, senza vendere tutto tra un periodo e l'altro. Quando arrivano dati nuovi continua da solo (bot automatico)." }),
      h('div', { class: 'form-grid' }, field('Data di inizio (AAAA-MM-GG)', da), field('Capitale', cap), field('Ristudia il mercato', mesi), field('Accuratezza dello studio', prove)),
      h('div', { class: 'form-actions' }, btn(restart ? 'Ricomincia' : 'Avvia la simulazione', go, restart ? 'btn-danger' : 'btn-primary')),
      h('div', { class: 'hint', text: 'Studi più frequenti seguono prima i cambiamenti del mercato ma rischiano di inseguire il rumore: nelle prove i periodi lunghi sono stati più stabili.' })].filter(Boolean));
    return c.el;
  }

  function render(d) {
    if (d.attiva === false || !d.curva) return startForm(d, false);
    const cur = d.valuta;
    const out = [h('div', { class: 'grid-kpi' },
      kpi('Valore del conto', money(d.valore, cur), `partito da ${money(d.capitale, cur, 0)} il ${date(d.inizio)}`),
      kpi('Rendimento annuo', pctSigned(d.cagr, 1), `indice ${d.benchmark}: ${pctSigned(d.indiceCagr, 1)} l'anno (lordo)`, tone(d.cagr - d.indiceCagr)),
      kpi('Rendimento totale', pctSigned(d.rendimento, 1), `indice ${pctSigned(d.indiceRendimento, 1)}`, tone(d.rendimento)),
      kpi('Calo massimo', pct(d.maxDrawdown, 1), `indice ${pct(d.indiceMaxDrawdown, 1)}`, 'loss'),
      kpi('Studi fatti', String(d.studi), d.prossimoStudioTraSedute !== null && d.prossimoStudioTraSedute !== undefined ? `prossimo tra circa ${d.prossimoStudioTraSedute} sedute` : `uno ogni ${d.mesiPerPeriodo} mesi`),
      kpi('Costi e tasse', money(d.commissioni + d.tasse, cur), `commissioni ${money(d.commissioni, cur)} · tasse ${money(d.tasse, cur)}`))];

    const pmBox = h('div');
    const askPostMortem = async () => {
      try {
        const res = await runKairaRequest({
          url: '/api/kaira/postmortem',
          body: { tipo: 'simulazione', m: market() },
          mountBox: pmBox,
          title: `Diagnosi Post-Mortem Simulazione · ${marketName()}`,
          signal,
        });
        if (signal?.aborted) return;
        if (!res?.ok) {
          pmBox.replaceChildren(h('div', { class: res?.cancelled ? 'banner banner-info' : 'error-box', text: res?.error || 'KAIRA non disponibile.' }));
          return;
        }
        pmBox.replaceChildren(renderPostMortem(`Post-Mortem Simulazione · ${marketName()}`, res.postmortem));
      } catch (e) {
        if (e?.code !== 'aborted') pmBox.replaceChildren(h('div', { class: 'error-box', text: e.message || 'Errore KAIRA.' }));
      }
    };
    const chart = card(`Curva del conto dal ${date(d.inizio)} al ${date(d.fine)}`, {
      actions: [
        btn('Chiedi a KAIRA (Post-Mortem)', askPostMortem, 'btn-ghost'),
        btn('Continua sui dati nuovi', () => run(['--continua'], 'Simulazione aggiornata.'), 'btn-primary'),
      ],
    });
    const pc = periodChart({ id: 'simulazioni', points: d.curva, cur, botLabel: 'Bot', benchLabel: d.benchmark, signal, live: portfolioLive(market(), async () => simPortfolio(d)) });
    chart.body.append(pc.el, h('div', { class: 'legend' }, h('span', null, h('i', { class: 'l-aegis' }), 'Bot che impara (netto)'), h('span', null, h('i', { class: 'l-bench' }), `${d.benchmark} compra e tieni (lordo)`)));

    const learned = card('Cosa ha imparato, periodo per periodo');
    learned.body.append(table([
      { label: 'Periodo', value: p => `${date(p.da)} → ${date(p.a)}` },
      { label: 'Bot', num: true, value: p => h('span', { class: tone(p.rendimento), text: pctSigned(p.rendimento, 1) }) },
      { label: 'Indice', num: true, value: p => h('span', { class: tone(p.indice), text: pctSigned(p.indice, 1) }) },
      { label: 'Previsioni giuste', num: true, value: p => (p.previsioniGiuste === null || p.previsioniGiuste === undefined ? '—' : `${pct(p.previsioniGiuste, 0)} di ${num(p.previsioniVerificate, 0)}`) },
      { label: 'Vendite in utile', num: true, value: p => (p.vendite ? `${p.venditeInProfitto}/${p.vendite}` : '—') },
      { label: 'Cosa ha imparato', value: p => (p.cambiamenti ?? []).join('; ') },
    ], d.periodi, { rowClass: p => (p.rendimento < p.indice ? 'warn' : '') }));
    learned.body.append(h('div', { class: 'hint', text: "Previsioni giuste = quante volte la probabilità di rialzo stimata dal modello (sopra o sotto il 50%) ha indovinato la direzione a 63 sedute. Le righe arancioni sono i periodi in cui il bot ha reso meno dell'indice." }));

    const errors = card('Gli sbagli che fa');
    const n = d.periodi.length;
    errors.body.append(
      h('ul', { class: 'plain-list' },
        h('li', { text: `Periodi sotto l'indice: ${d.periodiSottoIndice} su ${n}.` }),
        h('li', { text: `Peggior calo: ${pct(d.peggiorCalo?.valore, 1)} dal ${date(d.peggiorCalo?.da)} al ${date(d.peggiorCalo?.a)}.` }),
        h('li', { text: `Previsioni del modello: in media ${pct(avg(d.periodi.map(p => p.previsioniGiuste)), 0)} giuste (il 50% sarebbe il caso).` })),
      h('h4', { class: 'sub-title', text: 'Operazioni peggiori' }),
      table([
        { label: 'Chiusa il', value: t => date(t.data) }, { label: 'Titolo', value: t => t.titolo },
        { label: 'Risultato', num: true, value: t => h('span', { class: 'loss', text: pctSigned(t.rendimento, 1) }) },
        { label: 'Tenuta', num: true, value: t => `${t.giorni} sedute` }, { label: 'Motivo della vendita', value: t => t.motivo },
      ], d.peggiori),
      h('h4', { class: 'sub-title', text: 'Operazioni migliori' }),
      table([
        { label: 'Chiusa il', value: t => date(t.data) }, { label: 'Titolo', value: t => t.titolo },
        { label: 'Risultato', num: true, value: t => h('span', { class: 'gain', text: pctSigned(t.rendimento, 1) }) },
        { label: 'Tenuta', num: true, value: t => `${t.giorni} sedute` }, { label: 'Motivo della vendita', value: t => t.motivo },
      ], d.migliori));

    const pos = card(`Posizioni attuali di mercato (${d.posizioni.length})`, {
      actions: d.posizioni.length ? [btn('Esporta posizioni CSV', () => {
        downloadCsv(`simulazione-posizioni-${marketName().toLowerCase()}.csv`,
          ['Titolo', 'Quantita', 'PrezzoMedio', 'Ultimo', 'Valore', 'GuadagnoPct'],
          d.posizioni.map(p => [p.titolo, p.azioni, p.prezzoMedio, p.ultimo, p.valore, (p.pnl ?? 0) * 100]));
      }, 'btn-ghost')] : undefined,
    });
    const posBox = h('div');
    pos.body.append(posBox);
    const paintPos = live => {
      const rows = live?.posizioni ?? d.posizioni.map(p => ({ ...p, live: p.ultimo, variazioneOggi: null, inDiretta: false }));
      posBox.replaceChildren(table([
        { label: 'Titolo', value: p => p.titolo }, { label: 'Quantità', num: true, value: p => qty(p.azioni) },
        { label: 'Prezzo medio', num: true, value: p => money(p.prezzoMedio, cur) },
        { label: 'Live', num: true, value: p => h('span', { class: p.inDiretta ? '' : 'muted', text: money(p.live, cur) }) },
        { label: 'Oggi', num: true, value: p => (typeof p.variazioneOggi === 'number' ? h('span', { class: tone(p.variazioneOggi), text: pctSigned(p.variazioneOggi, 2) }) : '—') },
        { label: 'Valore', num: true, value: p => money(p.valore, cur) }, { label: 'Guadagno', num: true, value: p => h('span', { class: tone(p.pnl), text: pctSigned(p.pnl, 1) }) },
      ], rows, { emptyText: 'Tutto in liquidità.' }),
      h('div', { class: 'hint', text: live?.prezziLive ? `Prezzi live su ${live.prezziLive} titoli (Yahoo Finance).` : `Prezzi alla chiusura del ${date(d.fine)}.` }));
    };
    paintPos(null);
    get(withMarket('/api/live'), { quiet: true, signal, timeoutMs: 60000 }).then(paintPos).catch(() => {});
    out.push(chart.el, pmBox, learned.el, h('div', { class: 'two-col' }, errors.el, pos.el), startForm(d, true));
    return out;
  }

  await load();
}

function avg(xs) {
  const v = xs.filter(x => typeof x === 'number' && Number.isFinite(x));
  return v.length ? v.reduce((a, b) => a + b, 0) / v.length : null;
}

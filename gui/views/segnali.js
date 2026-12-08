// Segnali e stime: il portafoglio del modello oggi, riscalato sul capitale scelto, gli ordini per la prossima apertura
// e le stime statistiche per titolo (fasce di prezzo a 1 settimana e 1 mese, come le "Stime" di BotMercati).
import { get, post, withMarket, market, marketName } from '../api.js';
import { h, card, loadInto, table, field, textInput, btn, toast } from '../ui.js';
import { pct, pctSigned, num, qty, tone, parseNumber } from '../format.js';
import { money } from '../console.js';
import { desc, kpi, estimatesView, downloadCsv } from '../widgets.js';
import { promptVetoOverride, formatTtl } from '../kaira.js';

export const title = 'Segnali e stime';

export async function mount(root, { signal } = {}) {
  let capital = '';
  try { capital = localStorage.getItem('aegis.capitale') ?? ''; } catch { /* storage non disponibile */ }
  const capInput = textInput({ value: capital, placeholder: 'quello della configurazione', inputmode: 'decimal' });
  const box = h('div');
  const go = () => {
    const c = capInput.value.trim();
    if (c) {
      const parsed = parseNumber(c);
      if (parsed === null || !(parsed > 0)) {
        box.replaceChildren(h('div', { class: 'error-box', text: 'Capitale non valido: inserisci un importo positivo.' }));
        return Promise.resolve();
      }
    }
    try { localStorage.setItem('aegis.capitale', c); } catch { /* storage non disponibile */ }
    const q = c ? `/api/segnali?capitale=${encodeURIComponent(c)}` : '/api/segnali';
    return loadInto(box, () => get(withMarket(q), { signal }), d => render(d), { signal });
  };
  capInput.addEventListener('keydown', e => { if (e.key === 'Enter') go(); });

  // ---- stime per titolo ----
  const estCard = card('Stime per titolo');
  const estBox = h('div');
  const symIn = textInput({ placeholder: 'vuoto = titoli in portafoglio e del modello', autocomplete: 'off' });
  symIn.setAttribute('list', 'aegis-simboli');
  const list = h('datalist', { attrs: { id: 'aegis-simboli' } });
  const goEst = () => {
    const syms = symIn.value.split(/[\s,;]+/).map(x => x.trim().toUpperCase()).filter(Boolean).join(',');
    return loadInto(estBox, () => get(withMarket(`/api/stime${syms ? `?simboli=${encodeURIComponent(syms)}` : ''}`), { signal, timeoutMs: 120000 }), d => {
      if (!list.childElementCount) list.append(...(d.disponibili ?? []).map(x => h('option', { attrs: { value: x } })));
      return estimatesView(d, signal);
    }, { signal });
  };
  symIn.addEventListener('keydown', e => { if (e.key === 'Enter') goEst(); });
  estCard.body.append(h('div', { class: 'inline-form' }, field('Titoli (separati da virgola)', symIn), list, btn('Calcola le stime', goEst, 'btn-primary')), estBox);

  // ---- screener leader & trappole ----
  const scrCard = card('Screener Maestri: Leader Stage 2 / VCP e Trappole');
  const scrBox = h('div');
  const goScr = () => loadInto(scrBox, () => get(withMarket('/api/screener'), { signal, timeoutMs: 120000 }), d => {
    const cur = d.valuta ?? 'EUR';
    const leadT = table([
      { label: 'Titolo', value: x => x.titolo },
      { label: 'Prezzo', num: true, value: x => money(x.prezzo, cur) },
      { label: 'Minervini', num: true, value: x => h('span', { class: 'gain', text: `${x.minervini}/5` }) },
      { label: 'Buffett', num: true, value: x => `${x.buffett}/3` },
      { label: 'VCP', num: true, value: x => (x.vcpReady ? h('span', { class: 'gain', text: `${num(x.vcpRatio, 2)} ✓` }) : num(x.vcpRatio, 2)) },
      { label: 'Mom 6m', num: true, value: x => h('span', { class: tone(x.mom6), text: pctSigned(x.mom6, 1) }) },
      { label: 'P(rel)', num: true, value: x => pct(x.pRel, 0) },
    ], d.leader ?? [], { emptyText: 'Nessun titolo Stage 2 pulito (≥4/5 senza trappole) oggi.' });
    const trapT = table([
      { label: 'Titolo', value: x => x.titolo },
      { label: 'DD 52s', num: true, value: x => h('span', { class: 'loss', text: pct(x.dd52, 1) }) },
      { label: 'Avvisi', num: true, value: x => String(x.nTrappole) },
      { label: 'Trappola principale', value: x => x.primaTrappola },
    ], d.trappole ?? [], { emptyText: 'Nessuna trappola rilevata.' });
    return h('div', null,
      h('div', { class: 'two-col' },
        h('div', null, h('h4', { class: 'sub-title', text: 'Top Leader (Stage 2, senza trappole)' }), leadT),
        h('div', null, h('h4', { class: 'sub-title', text: 'Titoli con Trappole / Red Flags' }), trapT)),
      (d.leader?.length ? h('div', { class: 'form-actions' }, btn('Esporta Leader CSV', () => downloadCsv('aegis-screener-leader.csv',
        ['Titolo', 'Prezzo', 'Minervini', 'Buffett', 'VCP', 'VCP_Pronto', 'Mom6m', 'P_rel'],
        (d.leader ?? []).map(x => [x.titolo, num(x.prezzo, 2), `${x.minervini}/5`, `${x.buffett}/3`, num(x.vcpRatio, 2), x.vcpReady ? 'SI' : 'NO', pctSigned(x.mom6, 1), pct(x.pRel, 0)])), 'btn-ghost')) : null));
  }, { signal });
  scrCard.body.append(scrBox);

  // ---- copia strategie migliori trader (portafogli modello) ----
  const guruCard = card('Copia Strategie dei Migliori Trader (Portafogli Modello)');
  const guruBox = h('div');
  const goGuru = () => loadInto(guruBox, () => get(withMarket('/api/maestri'), { signal, timeoutMs: 120000 }), d => {
    const cur = d.valuta ?? 'EUR';
    const list = d.strategie ?? [];
    if (!list.length) return h('div', { class: 'empty', text: 'Nessuna strategia disponibile.' });
    let selId = list[0].id;
    const detail = h('div');
    const chips = h('div', { class: 'chip-row' });
    const paint = () => {
      const g = list.find(x => x.id === selId) ?? list[0];
      chips.replaceChildren(...list.map(x => h('button', {
        class: `chip ${x.id === g.id ? 'gain' : ''}`,
        attrs: { type: 'button' },
        text: `${x.guru} (${x.titoli.length})`,
        on: { click: () => { selId = x.id; paint(); } },
      })));
      const pCap = parseNumber(capInput.value || '');
      const cap = (pCap !== null && pCap > 0) ? pCap : 10000;
      detail.replaceChildren(
        h('p', { class: 'muted', text: `${g.stile} — ${g.regole} · Liquidità: ${pct(g.liquidita, 0)} (simulazione/studio, dati al ${d.data}).` }),
        table([
          { label: 'Titolo', value: x => x.titolo },
          { label: 'Peso', num: true, value: x => pct(x.peso, 1) },
          { label: `Importo su ${money(cap, cur, 0)}`, num: true, value: x => money(x.peso * cap, cur, 0) },
          { label: 'Prezzo', num: true, value: x => money(x.prezzo, cur) },
          { label: 'Stop 2×ATR', num: true, value: x => (x.stop2Atr ? money(x.stop2Atr, cur) : '—') },
          { label: 'Criterio', value: x => x.nota },
        ], g.titoli, { emptyText: 'Nessun titolo soddisfa le regole oggi: 100% Liquidità / Difesa.' }),
      );
    };
    paint();
    return h('div', null, chips, detail);
  }, { signal });
  guruCard.body.append(guruBox);

  root.append(desc(`Segnali e stime · ${marketName()}`, [
    "Segnali: il portafoglio che il modello terrebbe oggi, riscalato sul tuo capitale, e gli ordini che il backtest eseguirebbe alla prossima apertura. Per ogni titolo vedi la probabilità di rialzo stimata, quante conferme indipendenti ha e gli stop di protezione.",
    'Stime: per ogni titolo trend, momentum a 1, 3, 6 e 12 mesi, RSI, volatilità, distanza dai massimi e la fascia in cui il prezzo è finito di solito dopo 1 settimana e dopo 1 mese. Sono statistiche sul passato, non previsioni.',
  ]), h('div', { class: 'inline-form' }, field('Il tuo capitale', capInput), btn('Calcola', go, 'btn-primary')), box, guruCard.el, scrCard.el, estCard.el);

  function render(d) {
    const cur = d.mercato?.valuta ?? 'EUR';
    const m = d.mercato ?? {};
    const reg = /RISK-ON/.test(m.regime) ? 'gain' : /NEUTRALE/.test(m.regime) ? 'warn' : 'loss';
    const out = [h('div', { class: 'chip-row' },
      h('span', { class: `chip ${reg}`, text: `Regime ${m.regime ?? '—'} (score ${num(m.regimeScore, 2)})` }),
      h('span', { class: 'chip', text: `Regime lento ${m.benchmark}: ${m.regimeLento ?? '—'}` }),
      h('span', { class: 'chip', text: `Breadth ${pct(m.breadth, 0)}` }),
      h('span', { class: 'chip', text: `VIX ${num(m.vix, 1)}` }),
      m.crashGuard ? h('span', { class: 'chip loss', text: 'CRASH GUARD ATTIVO' }) : null,
      h('span', { class: 'chip', text: `Investito ${pct(d.investito, 0)} · liquidità ${pct(d.liquidita, 0)}` }))];

    const orders = card('Ordini per la prossima apertura');
    orders.body.append(d.ordini.length ? table([
      { label: 'Azione', value: o => (o.vetoAi
        ? h('span', { class: 'loss', text: `${o.lato} · VETO-AI` })
        : h('span', { class: o.lato === 'COMPRA' ? 'gain' : 'loss', text: o.lato })) },
      { label: 'Titolo', value: o => o.titolo },
      { label: 'Azioni', num: true, value: o => `~${qty(o.azioni)}` },
      { label: 'Importo', num: true, value: o => money(o.valore, cur) },
      { label: 'Peso obiettivo', num: true, value: o => pct(o.pesoObiettivo, 1) },
      { label: 'Motivo', value: o => (o.vetoAi
        ? `${o.motivo} · VETO KAIRA (${formatTtl(o.vetoAi.ttlRemainingSeconds)}): ${o.vetoAi.thesis || 'rischio grave'}`
        : o.motivo + (o.rinviato ? ' (rinviato)' : '')) },
    ], d.ordini) : h('div', { class: 'empty', text: `Nessun ordine domani. Prossimo ribilanciamento tra circa ${d.prossimoRibilanciamento} sedute (prima se scatta uno stop, il crash guard o un cambio di regime).` }));

    const vetiList = d.kairaVeti ?? [];
    const vetoCard = vetiList.length ? card(`Veti KAIRA AI su ${marketName()} (${vetiList.length})`) : null;
    if (vetoCard) {
      vetoCard.body.append(
        table([
          { label: 'Titolo', value: v => v.symbol },
          { label: 'Stato', value: v => h('span', { class: v.overridden ? 'warn' : 'loss', text: v.overridden ? 'SBLOCCATO (OVERRIDE)' : 'VETO-AI ATTIVO' }) },
          { label: 'TTL', num: true, value: v => formatTtl(v.ttlRemainingSeconds) },
          { label: 'Motivazione / Tesi', value: v => (v.overridden ? `${v.thesis || ''} · Override: ${v.overrideReason || ''}` : (v.thesis || '—')) },
          { label: 'Azione', value: v => (v.overridden
            ? btn('Ripristina veto', async () => {
                try { await post('/api/kaira/veto/restore', { m: market(), simbolo: v.symbol }); toast(`VETO-AI ripristinato su ${v.symbol}.`, 'info'); go(); } catch { /* mostrato */ }
              }, 'btn-ghost')
            : btn('Sblocca veto (Override)', () => promptVetoOverride({ marketFile: market(), symbol: v.symbol, thesis: v.thesis, onDone: go }), 'btn-ghost')) },
        ], vetiList),
        h('div', { class: 'hint', text: 'I veti AI bloccano solo nuovi acquisti (`COMPRA` -> `VETO-AI`), mai le vendite. Gli sblocchi manuali sono registrati nel diario e nell\'audit.' }),
      );
    }

    const auditWrap = h('div', null, h('div', { class: 'hint', text: 'Apri per caricare lo storico dei veti AI e il rendimento ex-post (+5g / +20g).' }));
    const auditDetails = h('details', { class: 'journal-details' },
      h('summary', { text: 'Audit storico efficacia VETO-AI' }),
      auditWrap);
    auditDetails.addEventListener('toggle', () => {
      if (!auditDetails.open || auditDetails.dataset.loaded) return;
      auditDetails.dataset.loaded = '1';
      loadInto(auditWrap, () => get(withMarket('/api/kaira/veto-audit'), { quiet: true, signal }), au => {
        const sm = au.summary ?? {};
        const rows = au.entries ?? [];
        return [
          h('div', { class: 'hint', text: `Totale veti: ${sm.total ?? 0} · Sbloccati: ${sm.overridden ?? 0} · Utili a +5g: ${typeof sm.helpful5dPct === 'number' ? pct(sm.helpful5dPct, 0) : '—'} (media ${typeof sm.avgRet5d === 'number' ? pctSigned(sm.avgRet5d, 1) : '—'}) · Utili a +20g: ${typeof sm.helpful20dPct === 'number' ? pct(sm.helpful20dPct, 0) : '—'}` }),
          table([
            { label: 'Data', value: x => x.issued_date },
            { label: 'Titolo', value: x => x.symbol },
            { label: 'Prezzo veto', num: true, value: x => (typeof x.price_at_veto === 'number' ? money(x.price_at_veto, cur) : '—') },
            { label: '+5g', num: true, value: x => (typeof x.ret_5d === 'number' ? h('span', { class: tone(x.ret_5d), text: pctSigned(x.ret_5d, 1) }) : '—') },
            { label: '+20g', num: true, value: x => (typeof x.ret_20d === 'number' ? h('span', { class: tone(x.ret_20d), text: pctSigned(x.ret_20d, 1) }) : '—') },
            { label: 'Esito / Tesi', value: x => (x.overridden ? `[OVERRIDE: ${x.override_reason || ''}] ` : '') + (x.thesis || '—') },
          ], rows, { emptyText: 'Nessun veto AI registrato nello storico per questo mercato.' }),
        ];
      }, { signal });
    });

    const pos = card(`Portafoglio del modello su ${money(d.capitale, cur, 0)}`);
    pos.body.append(table([
      { label: 'Titolo', value: p => p.titolo },
      { label: 'Peso', num: true, value: p => pct(p.peso, 1) },
      { label: 'Valore', num: true, value: p => money(p.valore, cur) },
      { label: 'Azioni', num: true, value: p => qty(p.azioni) },
      { label: 'Prezzo', num: true, value: p => money(p.prezzo, cur) },
      { label: 'Stop', num: true, value: p => (p.stop ? money(p.stop, cur) : '—') },
      { label: 'Guadagno', num: true, value: p => h('span', { class: tone(p.guadagno), text: pctSigned(p.guadagno, 1) }) },
      { label: 'P(su)', num: true, value: p => pct(p.pSu, 0) },
      { label: 'P(batte mediana)', num: true, value: p => pct(p.pRel, 0) },
      { label: 'Conferme', num: true, value: p => `${p.conferme}/${p.confermeMax}` },
    ], d.posizioni, { emptyText: 'Il modello oggi non ha posizioni.' }));
    pos.body.append(h('div', { class: 'hint', text: `P(su) = probabilità stimata di rialzo a ${d.orizzonte} sedute; P(batte mediana) = di fare meglio della metà dei titoli; Conferme = segnali indipendenti concordi. Portafoglio = media di ${d.ensemble} set di parametri calibrati.` }));

    const prot = card('Protezioni attive');
    prot.body.append(d.protezioni.length ? h('ul', { class: 'plain-list' }, d.protezioni.map(t => h('li', { text: t }))) : h('div', { class: 'empty', text: 'Nessuna protezione sul singolo titolo nel set principale.' }));
    const groups = card('Gruppi di titoli che si muovono insieme');
    groups.body.append(d.gruppi.length ? table([
      { label: 'Peso', num: true, value: g => pct(g.peso, 1) },
      { label: 'Titoli', value: g => g.titoli.join(', ') },
      { label: 'Slancio 6 mesi', num: true, value: g => h('span', { class: tone(g.slancio6m), text: pctSigned(g.slancio6m, 1) }) },
      { label: 'Tetto', num: true, value: g => (g.tetto ? pct(g.tetto, 0) : '—') },
    ], d.gruppi) : h('div', { class: 'empty', text: 'Nessun gruppo con più di un titolo.' }));

    const mi = d.saluteMercato;
    const ph = d.rischioPortafoglio;
    const healthCards = [];
    if (mi && mi.attivi > 0) {
      const mc = card('Salute interna del mercato (Breadth & Stage 2)');
      if (mi.divergenza) {
        mc.body.append(h('div', { class: 'banner banner-warn' }, h('span', { text: mi.diagnosi })));
      } else {
        mc.body.append(h('p', { class: 'muted', text: mi.diagnosi }));
      }
      mc.body.append(table([
        { label: 'Indicatore interno', value: x => x[0] },
        { label: 'Valore', num: true, value: x => x[1] },
      ], [
        ['Titoli sopra SMA200 (trend lungo)', pct(mi.sopraSma200, 0)],
        ['Leader in Minervini Stage 2 (≥4/5)', pct(mi.stage2, 0)],
        ['Entro -5% dai massimi 52 settimane', pct(mi.vicinoMax52s, 0)],
        ['In forte calo (> -30% dai massimi)', pct(mi.drawdownForte, 0)],
        ['In trappola Falling Knife', pct(mi.fallingKnife, 0)],
      ]));
      healthCards.push(mc.el);
    }
    if (ph) {
      const pc = card(`Rischio & diversificazione portafoglio (${ph.giudizio})`);
      pc.body.append(table([
        { label: 'Metrica di rischio (120 sedute)', value: x => x[0] },
        { label: 'Valore', num: true, value: x => x[1] },
      ], [
        ['Posizioni / Titoli effettivi (HHI)', `${ph.posizioni} / ${num(ph.titoliEffettivi, 1)}`],
        ['Correlazione media tra titoli', ph.posizioni > 1 ? num(ph.correlazioneMedia, 2) : '—'],
        ['Beta stimato vs indice', typeof ph.beta === 'number' ? num(ph.beta, 2) : '—'],
        ['Volatilità annua stimata portafoglio', pct(ph.volatilitaStimata, 1)],
        ['VaR 95% stimato (1 giorno)', pct(ph.var95Giorno, 2)],
        ['Open Risk (se scattassero tutti gli stop)', ph.posizioniConStop > 0 ? `${money(-ph.rischioStopAperti, cur)} (${pct(-ph.rischioStopPct, 1)} su ${ph.posizioniConStop} pos.)` : 'nessuno stop attivo'],
      ]), h('div', { class: 'hint', text: 'Dalio: correlazione media < 0,35 = ottima diversificazione; ≥ 0,55 = rischio concentrazione.' }));
      if (Array.isArray(ph.scenariStress) && ph.scenariStress.length) {
        pc.body.append(h('h4', { class: 'sub-title', text: 'Stress test istantaneo (simulazione shock indice)' }),
          table([
            { label: 'Scenario', value: x => x.scenario },
            { label: 'Impatto %', num: true, value: x => h('span', { class: tone(x.impattoPct), text: pctSigned(x.impattoPct, 1) }) },
            { label: `Impatto (${cur})`, num: true, value: x => h('span', { class: tone(x.impattoImporto), text: money(x.impattoImporto, cur, 0) }) },
          ], ph.scenariStress));
      }
      healthCards.push(pc.el);
    }

    const dq = d.auditDati;
    const dqBanner = dq && ((dq.fermi?.length ?? 0) > 0 || (dq.saltiAnomali?.length ?? 0) > 0)
      ? [h('div', { class: 'banner banner-warn' }, h('span', { text: `Audit dati (${dq.totaleTitoli} titoli): ${dq.fermi?.length ? `fermi >10g: ${dq.fermi.join(', ')}` : ''}${dq.fermi?.length && dq.saltiAnomali?.length ? ' · ' : ''}${dq.saltiAnomali?.length ? `salti anomali ultimo anno: ${dq.saltiAnomali.join(', ')}` : ''}.` }))]
      : [];

    const fl = d.fiscoLatente;
    const taxBox = [];
    if (fl && fl.attivo) {
      const tc = card(`Stima fiscale Italia & Tax-Loss Harvesting (aliquota ${pct(fl.aliquota, 0)})`);
      tc.body.append(
        h('div', { class: 'grid-kpi' },
          kpi('Plusvalenze latenti', money(fl.plusLatenti, cur, 0), 'posizioni in guadagno', fl.plusLatenti > 0 ? 'gain' : ''),
          kpi('Minusvalenze latenti', money(fl.minusLatenti, cur, 0), 'posizioni in perdita', fl.minusLatenti < 0 ? 'loss' : ''),
          kpi('Zainetto fiscale residuo', money(fl.zainetto, cur, 0), 'compensabile entro 4 anni'),
          kpi('Imposta stimata oggi', money(fl.impostaStimataOggi, cur, 0), 'se liquidassi tutto ora')));
      if (Array.isArray(fl.candidatiTlh) && fl.candidatiTlh.length) {
        tc.body.append(
          h('h4', { class: 'sub-title', text: 'Candidati Tax-Loss Harvesting (perdita latente ≥ 5%)' }),
          table([
            { label: 'Titolo', value: x => x.titolo },
            { label: 'Perdita %', num: true, value: x => h('span', { class: 'loss', text: pctSigned(x.perditaPct, 1) }) },
            { label: 'Perdita latente', num: true, value: x => h('span', { class: 'loss', text: money(x.perditaImporto, cur, 0) }) },
            { label: 'Credito fiscale potenziale', num: true, value: x => h('span', { class: 'gain', text: money(x.risparmioFiscale, cur, 0) }) },
          ], fl.candidatiTlh));
      }
      tc.body.append(h('div', { class: 'hint', text: 'Stima indicativa (cesti fiscali separati in Italia: azioni/ETC 26%, titoli di Stato 12,5%, crypto 33% dal 2026; ETF armonizzati non compensano minusvalenze con redditi di capitale). Verificare sempre con un commercialista.' }));
      taxBox.push(tc.el);
    }

    out.push(...dqBanner, ...(vetoCard ? [vetoCard.el] : []), orders.el, auditDetails, pos.el, ...(healthCards.length ? [h('div', { class: 'two-col' }, ...healthCards)] : []), ...taxBox, h('div', { class: 'two-col' }, prot.el, groups.el),
      h('div', { class: 'hint', text: 'Gli ordini sono quelli che il backtest eseguirebbe alla prossima apertura. Per seguirli nel tempo usa il paper trading.' }));
    return out;
  }

  await go();
  goGuru();
  goScr();
  goEst();
}

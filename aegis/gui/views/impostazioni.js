// Impostazioni (ex Strumenti), con le sezioni dell'Impostazioni di BotMercati tranne la password dell'app:
// capitale e costi, fisco, riepilogo fiscale, limiti di rischio, sicurezza, avvio automatico, backup,
// dati di mercato, calibrazione, guida dei comandi e informazioni.
import { get, post, marketName, market, marketList, withMarket } from '../api.js';
import { h, card, field, textInput, btn, confirmModal, loadInto, table, checkbox, toast, errorList } from '../ui.js';
import { num, date, inputNumber, parseNumber, TAX_NOTE } from '../format.js';
import { jobConsole, money } from '../console.js';
import { desc } from '../widgets.js';

export const title = 'Impostazioni';

export async function mount(root, { signal } = {}) {
  const opts = { quiet: true, signal };
  root.append(desc('Impostazioni', [
    `Le impostazioni di capitale, costi, fisco e protezioni valgono per il mercato scelto in alto (${marketName()}): cambia mercato per modificare gli altri. Sono salvate nel suo file di configurazione (${market()}) e valgono da subito per backtest, segnali, paper trading nuovi e simulazioni.`,
    'Le protezioni del bot (stop, crash guard, freno sul calo) le sceglie la calibrazione; i limiti dei conti reali (budget, importo massimo per ordine, ordini al giorno) si cambiano in Impostazioni conti.',
  ]));
  const capCard = card(`Capitale e costi del broker · ${marketName()}`);
  const taxCard = card(`Fisco · ${marketName()}`);
  const sumCard = card('Riepilogo fiscale delle simulazioni');
  const riskCard = card(`Limiti di rischio · ${marketName()}`);
  const secCard = card('Sicurezza');
  const autoCard = card('Avvio automatico');
  const backupCard = card('Backup');
  const kairaCard = card('KAIRA AI Mind (LLM Locale / OpenAI-compatibile)');
  const aboutCard = card('Informazioni');
  const runner = jobConsole('Output', { emptyText: 'Scegli un\'operazione qui sopra.' });
  const dataCard = card('Dati di mercato');
  const calCard = card('Calibrazione dei parametri');
  const guide = card('Guida dei comandi (riga di comando)');
  root.append(h('div', { class: 'two-col' }, capCard.el, taxCard.el), h('div', { class: 'two-col' }, riskCard.el, sumCard.el),
    h('div', { class: 'two-col' }, dataCard.el, calCard.el), runner.el, kairaCard.el,
    h('div', { class: 'two-col' }, secCard.el, autoCard.el), h('div', { class: 'two-col' }, backupCard.el, aboutCard.el), guide.el,
    h('div', { class: 'hint', text: 'AVVERTENZA: AEGIS è uno strumento di analisi statistica, non consulenza finanziaria. I rendimenti passati o simulati non garantiscono quelli futuri.' }));

  const save = async (sezione, valori, okText, { reload = true } = {}) => {
    try {
      await post('/api/impostazioni', { m: market(), sezione, valori });
      if (okText) toast(okText, 'success');
      if (reload) load();
      return true;
    } catch { return false; }
  };
  const numOf = (el, label, errors, k = 1) => { const v = parseNumber(el.value); if (v === null) { errors.push(`${label}: valore non valido`); return 0; } return v * k; };

  const load = () => loadInto(capCard.body, () => get(withMarket('/api/impostazioni'), opts), s => {
    const cur = s.valuta;
    // ---- capitale e costi ----
    const capital = textInput({ value: inputNumber(s.capitale, 2), inputmode: 'decimal' });
    const cPct = textInput({ value: inputNumber(s.costi.commissionePct * 100, 4), inputmode: 'decimal' });
    const cMin = textInput({ value: inputNumber(s.costi.commissioneMin, 2), inputmode: 'decimal' });
    const cMax = textInput({ value: inputNumber(s.costi.commissioneMax, 2), inputmode: 'decimal' });
    const slip = textInput({ value: inputNumber(s.costi.slippageBps, 2), inputmode: 'decimal' });
    const capErr = h('div');
    const saveCap = async () => {
      capErr.replaceChildren();
      const e = [];
      const c = numOf(capital, 'Capitale', e);
      const v = { commissionePct: numOf(cPct, 'Commissione', e, 0.01), commissioneMin: numOf(cMin, 'Commissione minima', e), commissioneMax: numOf(cMax, 'Commissione massima', e), slippageBps: numOf(slip, 'Slippage', e) };
      if (e.length) { capErr.append(errorList(e)); return; }
      if (await save('capitale', { capitale: c }, '', { reload: false })) {
        await save('costi', v, 'Capitale e costi salvati.');
      }
    };
    capCard.body.append(
      h('div', { class: 'form-grid' }, field(`Capitale predefinito (${cur})`, capital, 'Usato da backtest, segnali e nuove simulazioni se non ne indichi un altro.'),
        field('Commissione (% dell\'importo)', cPct, 'Es. 0,19 per lo 0,19%.'), field(`Commissione minima (${cur})`, cMin), field(`Commissione massima (${cur})`, cMax, '0 = nessun massimo.'),
        field('Slippage (punti base)', slip, 'Differenza media tra prezzo atteso ed eseguito: 5 = 0,05%.')),
      h('div', { class: 'hint', text: s.costi.azioniIntere ? 'Questo mercato compra solo azioni intere (come fanno i broker sulle azioni europee).' : 'Questo mercato usa quote frazionarie.' }),
      capErr, h('div', { class: 'form-actions' }, btn('Salva', saveCap, 'btn-primary')));

    // ---- fisco ----
    const on = checkbox('Applica le tasse italiane', s.tasse.attive);
    const rate = textInput({ value: inputNumber(s.tasse.aliquota * 100, 2), inputmode: 'decimal' });
    const div = textInput({ value: inputNumber(s.tasse.aliquotaDividendi * 100, 2), inputmode: 'decimal' });
    const taxErr = h('div');
    taxCard.body.replaceChildren(
      on, h('div', { class: 'form-grid' }, field('Aliquota sulle plusvalenze (%)', rate, '26% azioni ed ETF, 33% crypto dal 2026.'), field('Aliquota sui dividendi (%)', div, '26%; per i titoli USA con ritenuta del 15% circa 37%.')),
      h('div', { class: 'hint', text: `Zainetto fiscale: le minusvalenze compensano le plusvalenze per ${s.tasse.anniZainetto} anni oltre quello di realizzo. Le plusvalenze degli ETF sono redditi di capitale: non si compensano con lo zainetto.` }),
      taxErr, h('div', { class: 'hint', text: TAX_NOTE }),
      h('div', { class: 'form-actions' }, btn('Salva', async () => {
        taxErr.replaceChildren();
        const e = [];
        const v = { attive: on.input.checked, aliquota: numOf(rate, 'Aliquota', e, 0.01), aliquotaDividendi: numOf(div, 'Aliquota dividendi', e, 0.01) };
        if (e.length) { taxErr.append(errorList(e)); return; }
        save('tasse', v, 'Impostazioni fiscali salvate.');
      }, 'btn-primary')));

    // ---- limiti di rischio ----
    const accts = Array.isArray(s.limitiTutti) && s.limitiTutti.length ? s.limitiTutti : (s.limiti?.broker ? [{ nome: 'Principale', ...s.limiti }] : []);
    riskCard.body.replaceChildren(
      h('h4', { class: 'sub-title', text: 'Protezioni del bot (scelte dalla calibrazione)' }),
      h('ul', { class: 'plain-list' }, s.protezioni.map(t => h('li', { text: t }))),
      h('h4', { class: 'sub-title', text: 'Limiti dei conti reali' }),
      ...(accts.length ? accts.map(l => h('div', null,
        h('div', { class: 'hint', text: `${l.nome || 'Account'} · ${l.broker || '—'}${l.attivo ? (l.autoEsegui ? ' (ATTIVO · AUTO)' : ' (ATTIVO)') : ' (non attivo)'}${l.autoLimiti ? ` · budget AUTO (${Math.round((l.autoBudgetPct ?? 1) * 100)}% / ${l.autoMaxOrdinePct > 0 ? `max ord ${Math.round(l.autoMaxOrdinePct * 100)}%` : 'max ord illimitato'})` : ''}` }),
        h('dl', { class: 'kv' },
          h('dt', { text: 'Budget massimo' }), h('dd', { text: l.budget ? money(l.budget, cur) : 'tutto il conto' }),
          h('dt', { text: 'Importo massimo per ordine' }), h('dd', { text: l.maxOrdine ? money(l.maxOrdine, cur) : 'illimitato' }),
          h('dt', { text: 'Ordini massimi al giorno' }), h('dd', { text: l.maxOrdiniGiorno ? String(l.maxOrdiniGiorno) : 'illimitato' }),
          h('dt', { text: 'Collar ordine Limit' }), h('dd', { text: l.limitCollarBps ? `±${num(l.limitCollarBps / 100, 2)}%` : 'a mercato' }),
          h('dt', { text: 'Anti-duplicato' }), h('dd', { text: l.duplicateWindowSec ? `${l.duplicateWindowSec} s` : 'spento' }),
          h('dt', { text: 'Guardia Fat-Finger' }), h('dd', { text: l.maxPriceDevPct ? `±${num(l.maxPriceDevPct * 100, 1)}%` : 'spenta' }),
          h('dt', { text: 'Stale Data Guard' }), h('dd', { text: l.maxDataAgeDays ? `${l.maxDataAgeDays} giorni` : 'spenta' }),
          h('dt', { text: 'Circuit Breaker giornaliero' }), h('dd', { text: l.maxDailyLossPct ? `-${num(l.maxDailyLossPct * 100, 1)}%` : 'spento' }))))
        : [h('div', { class: 'hint', text: 'Nessun conto reale per questo mercato.' })]),
      h('div', { class: 'form-actions' }, h('a', { class: 'btn btn-ghost', attrs: { href: '#/conti' }, text: 'Cambia i limiti in Impostazioni conti' })));
    return [];
  }, { signal });

  // ---- riepilogo fiscale (dalle simulazioni di tutti i mercati) ----
  loadInto(sumCard.body, () => Promise.all(marketList().map(async m => {
    try { return { m, s: await get(`/api/impostazioni?m=${encodeURIComponent(m.file)}`, opts) }; } catch { return { m, s: null }; }
  })), rows => [
    table([
      { label: 'Mercato', value: r => r.m.nome },
      { label: 'Periodo', value: r => (r.s?.fisco ? `${date(r.s.fisco.inizio)} → ${date(r.s.fisco.fine)}` : 'nessuna simulazione') },
      { label: 'Tasse pagate', num: true, value: r => (r.s?.fisco ? money(r.s.fisco.tasse, r.s.fisco.valuta) : '—') },
      { label: 'Commissioni', num: true, value: r => (r.s?.fisco ? money(r.s.fisco.commissioni, r.s.fisco.valuta) : '—') },
      { label: 'Zainetto residuo', num: true, value: r => (r.s?.fisco?.zainetto !== undefined && r.s?.fisco?.zainetto !== null ? money(r.s.fisco.zainetto, r.s.fisco.valuta) : '—') },
    ], rows),
    h('div', { class: 'hint', text: `Valori della simulazione che impara (soldi finti), utili per capire quanto pesano tasse e costi sul rendimento. ${TAX_NOTE}` }),
  ], { signal });

  // ---- dati e calibrazione ----
  dataCard.body.append(
    h('p', { class: 'muted', text: 'Scarica da Yahoo Finance lo storico giornaliero di tutti i titoli del mercato attivo, rettificato per dividendi e split. Si usa la cache locale nella cartella data.' }),
    btn('Aggiorna i dati', () => runner.run('aggiorna', [], signal), 'btn-primary'));
  const prove = textInput({ value: '2000', inputmode: 'numeric' });
  const seme = textInput({ value: '1', inputmode: 'numeric' });
  calCard.body.append(
    h('p', { class: 'muted', text: `Cerca i parametri migliori in walk-forward (ogni finestra di test usa solo i dati precedenti) e li salva in ${market()}. Richiede da qualche minuto a molto di più: puoi continuare a usare le altre viste.` }),
    h('div', { class: 'inline-form' }, field('Prove per finestra', prove), field('Seme', seme),
      btn('Avvia la calibrazione', async () => {
        const pVal = parseNumber(prove.value.trim());
        const sVal = parseNumber(seme.value.trim());
        if (pVal === null || !Number.isInteger(pVal) || pVal < 100) {
          toast('Prove per finestra: inserisci un numero intero >= 100.', 'warn');
          return;
        }
        if (sVal === null || !Number.isInteger(sVal) || sVal < 0) {
          toast('Seme: inserisci un numero intero >= 0.', 'warn');
          return;
        }
        const ok = await confirmModal({ title: `Calibrare ${marketName()}?`, text: `I parametri di ${market()} verranno sostituiti da quelli nuovi. Il paper trading già avviato non cambia: usa i parametri congelati al suo avvio.`, confirmLabel: 'Calibra' });
        if (ok) runner.run('calibra', ['--prove', String(pVal), '--seme', String(sVal)], signal);
      }, 'btn-primary')));

  // ---- sicurezza, avvio automatico, backup, informazioni ----
  const loadInfo = () => loadInto(aboutCard.body, () => get('/api/info', opts), i => {
    secCard.body.replaceChildren(
      h('ul', { class: 'plain-list' },
        h('li', { text: i.tailscaleUrl
          ? `AEGIS risponde localmente (http://127.0.0.1:${i.porta}) e sulla tua rete Tailscale (${i.tailscaleUrl}): la LAN locale resta chiusa.`
          : `AEGIS risponde solo da questo PC (http://127.0.0.1:${i.porta}): nessun altro dispositivo della rete può collegarsi.` }),
        h('li', { text: 'Ogni comando della pagina richiede il codice segreto della sessione, che cambia a ogni avvio: un altro sito aperto nel browser non può comandare AEGIS.' }),
        h('li', { text: `Le chiavi API dei broker sono cifrate con la protezione dati di Windows, legate al tuo utente, in ${i.chiavi}.` }),
        h('li', { text: 'Gli ordini reali partono solo in modalità REALE, con il conto attivato e dopo la tua approvazione; il Kill-Switch annulla gli ordini aperti.' })),
      h('div', { class: 'hint', text: "Non c'è una password dell'app: chi usa questo utente di Windows può aprire AEGIS. Blocca il PC quando ti allontani." }),
      h('div', { class: 'form-actions' },
        btn('Verifica salute configurazione', async () => {
          try {
            const r = await get(withMarket('/api/reale/salute'), { signal });
            toast(r.ok ? `Configurazione OK (${r.controlli?.length ?? 0} controlli, ${r.avvisi} avvisi).` : `Trovati ${r.errori} problemi bloccanti.`, r.ok ? 'success' : 'error');
          } catch { /* errore mostrato */ }
        }, 'btn-ghost'),
        btn('Test notifiche esterne', async () => {
          try {
            const r = await post('/api/notifiche/test', { m: market() });
            toast(r.messaggio, 'success');
          } catch { /* errore mostrato */ }
        }, 'btn-ghost')));
    autoCard.body.replaceChildren(
      h('dl', { class: 'kv' },
        h('dt', { text: 'Collegamento sul desktop' }), h('dd', null, h('span', { class: i.collegamentoDesktop ? 'gain' : 'loss', text: i.collegamentoDesktop ? '✔ presente' : '✖ assente' })),
        h('dt', { text: "Avvio all'accesso a Windows" }), h('dd', null, h('span', { class: i.avvioAutomatico ? 'gain' : 'muted', text: i.avvioAutomatico ? '✔ attivo' : 'non attivo' }))),
      h('div', { class: 'hint', text: "Per aprire AEGIS all'accesso: premi Win+R, scrivi shell:startup e copia lì il collegamento AEGIS del desktop. Il bot riparte in pausa: avvialo dalla Panoramica." }));
    backupCard.body.replaceChildren(
      h('p', { class: 'muted', text: 'Copia configurazioni, simulazioni, paper trading, stato dei conti reali e risultati in una cartella con data e ora. Le chiavi API non vengono copiate (sono cifrate per questo utente di Windows). Si tengono gli ultimi 14 backup.' }),
      h('div', { class: 'form-actions' }, btn('Crea backup ora', async () => {
        try { const r = await post('/api/backup'); toast(`Backup creato: ${r.file} file in ${r.cartella}`, 'success'); loadInfo(); } catch { /* errore mostrato */ }
      }, 'btn-primary')),
      i.backup.length ? h('div', { class: 'hint', text: `Backup presenti (${i.backup.length}): ${i.backup.slice(0, 5).join(', ')}${i.backup.length > 5 ? ', …' : ''} · cartella ${i.cartella}\\backup` }) : h('div', { class: 'hint', text: 'Nessun backup ancora.' }));
    return [
      h('div', { class: 'kpi-value', text: `AEGIS ${i.versione}` }),
      h('dl', { class: 'kv' },
        h('dt', { text: 'Modalità' }), h('dd', { text: i.modo === 'reale' ? 'REALE' : 'SIMULAZIONE' }),
        h('dt', { text: 'Indirizzo' }), h('dd', { text: `http://127.0.0.1:${i.porta}` }),
        ...(i.tailscaleUrl ? [h('dt', { text: 'Accesso Tailscale' }), h('dd', { text: i.tailscaleUrl })] : []),
        h('dt', { text: 'Cartella dei dati' }), h('dd', { text: i.cartella }),
        h('dt', { text: 'Mercati' }), h('dd', { text: marketList().map(m => `${m.nome} (${m.file})`).join(', ') })),
    ];
  }, { signal });

  const loadKairaSettings = () => loadInto(kairaCard.body, () => get(withMarket('/api/kaira/status'), opts), k => {
    const c = k.config ?? {};
    const st = k.status ?? {};
    const en = checkbox('Abilita KAIRA AI Mind', Boolean(c.enabled));
    const web = checkbox('Abilita Ricerca Web (web_search)', Boolean(c.webSearch));
    const auto = checkbox('Analisi automatica nel ciclo del bot', Boolean(c.autoInBotCycle));
    const urlIn = textInput({ value: c.baseUrl || 'http://127.0.0.1:8765' });
    const fbIn = textInput({ value: c.engineFallbackUrl || 'http://127.0.0.1:8766' });
    const modIn = textInput({ value: c.model || '', placeholder: 'automatico per KAIRA / nome modello per OpenAI-compat' });
    const keyIn = textInput({ type: 'password', placeholder: c.hasApiKey ? '•••••••• (gia configurata)' : 'opzionale (solo per API esterne)' });
    const effIn = textInput({ value: String(c.effort ?? 30), inputmode: 'numeric' });
    const toIn = textInput({ value: String(c.timeoutSeconds ?? 120), inputmode: 'numeric' });
    const intIn = textInput({ value: String(c.minIntervalSeconds ?? 900), inputmode: 'numeric' });
    const nodesIn = textInput({ value: Array.isArray(c.clusterNodes) ? c.clusterNodes.join(', ') : '', placeholder: 'es. kay, local (vuoto = automatico)' });
    const memIdIn = textInput({ value: c.defaultMemoryId || '', placeholder: 'opzionale: ID memoria KAIRA' });
    const memPartIn = textInput({ value: c.defaultMemoryPart || '', placeholder: 'opzionale: sezione memoria' });
    const memBrowseBox = h('div');
    const backoffTxt = k.backoffRemainingSeconds > 0 ? ` · pausa errori: ${k.backoffRemainingSeconds}s` : '';
    const extraTxt = st.online ? `${st.engineKind ? ` · ${st.engineKind}` : ''}${st.ctx ? ` · ctx ${st.ctx}` : ''}${st.webSearchReady ? ' · Web Search OK' : ''}` : '';
    return [
      h('div', { class: 'hint', text: `Stato attuale: ${st.online ? `ONLINE (${st.activeModel || st.engineState}${extraTxt})` : `OFFLINE (${st.engineState || 'IDLE'})`}${backoffTxt}` }),
      h('div', { class: 'hint', text: 'Sicurezza: KAIRA opera solo in lettura/consulenza (mai esecuzione ordini, workspace/file/tool disattivati). I veti AI bloccano solo nuovi acquisti, mai le vendite.' }),
      h('div', { class: 'inline-form' }, en, web, auto),
      h('div', { class: 'form-grid' },
        field('URL Host KAIRA / LLM', urlIn),
        field('URL Fallback Engine', fbIn),
        field('Modello', modIn),
        field('API Key (opzionale)', keyIn),
        field('Effort KAIRA (10-100)', effIn),
        field('Timeout lettura (s)', toIn),
        field('Intervallo auto-analisi (s)', intIn),
        field('Nodi Cluster KAIRA (separati da virgola)', nodesIn, Array.isArray(st.clusterNodeNames) && st.clusterNodeNames.length ? `Rilevati: ${st.clusterNodeNames.join(', ')}` : 'Vuoto = instradamento predefinito KAIRA.'),
        field('Memoria KAIRA default (ID)', memIdIn),
        field('Sezione memoria (part)', memPartIn)),
      h('div', { class: 'form-actions' },
        btn('Salva configurazione AI', async () => {
          try {
            await post('/api/kaira/config', {
              enabled: en.input.checked,
              webSearch: web.input.checked,
              autoInBotCycle: auto.input.checked,
              baseUrl: urlIn.value.trim(),
              engineFallbackUrl: fbIn.value.trim(),
              model: modIn.value.trim(),
              ...(keyIn.value.trim() ? { apiKey: keyIn.value.trim() } : {}),
              effort: Number(effIn.value) || 30,
              timeoutSeconds: Number(toIn.value) || 120,
              minIntervalSeconds: Number(intIn.value) || 900,
              clusterNodes: nodesIn.value.trim(),
              defaultMemoryId: memIdIn.value.trim(),
              defaultMemoryPart: memPartIn.value.trim(),
            });
            keyIn.value = '';
            toast('Configurazione KAIRA AI salvata.', 'success');
            loadKairaSettings();
          } catch { /* errore mostrato */ }
        }, 'btn-primary'),
        btn('Verifica connessione', async () => {
          try {
            const r = await get('/api/kaira/status?probe=1', opts);
            const s = r.status ?? {};
            toast(s.online ? `KAIRA ONLINE: ${s.activeModel || s.engineState}` : (s.error || 'KAIRA offline.'), s.online ? 'success' : 'warn');
            loadKairaSettings();
          } catch { /* errore mostrato */ }
        }, 'btn-ghost'),
        btn('Esplora Memorie & Ricerche KAIRA', async () => {
          memBrowseBox.replaceChildren(h('div', { class: 'loading' }, h('span', { class: 'spinner' }), 'Lettura memorie e ricerche da KAIRA…'));
          try {
            const [mRes, rRes] = await Promise.all([
              get('/api/kaira/memories', { quiet: true, signal, timeoutMs: 6000 }),
              get('/api/kaira/research', { quiet: true, signal, timeoutMs: 6000 }),
            ]);
            const mems = mRes?.items ?? [];
            const ress = rRes?.items ?? [];
            memBrowseBox.replaceChildren(
              h('div', { class: 'two-col' },
                h('div', null,
                  h('h4', { class: 'sub-title', text: `Memorie KAIRA (${mems.length})` }),
                  table([
                    { label: 'ID', value: x => x.id || x.name || '—' },
                    { label: 'Titolo', value: x => x.title || x.label || x.id || '—' },
                    { label: '', value: x => btn('Usa', () => { memIdIn.value = x.id || x.name || ''; toast('ID memoria impostato: premi Salva configurazione AI.', 'info'); }, 'btn-ghost') },
                  ], mems, { emptyText: 'Nessuna memoria salvata.' })),
                h('div', null,
                  h('h4', { class: 'sub-title', text: `Sessioni Ricerca KAIRA (${ress.length})` }),
                  table([
                    { label: 'Titolo / Query', value: x => x.title || x.query || x.topic || x.id || '—' },
                    { label: 'Stato', value: x => x.status || x.state || '—' },
                  ], ress, { emptyText: 'Nessuna ricerca trovata.' }))),
            );
          } catch (e) {
            memBrowseBox.replaceChildren(h('div', { class: 'error-box', text: e.message || 'Impossibile leggere memorie/ricerche da KAIRA.' }));
          }
        }, 'btn-ghost'),
        c.hasApiKey ? btn('Rimuovi API Key', async () => {
          try { await post('/api/kaira/config', { clearApiKey: true }); toast('API Key rimossa.', 'info'); loadKairaSettings(); } catch { /* errore mostrato */ }
        }, 'btn-ghost') : null),
      memBrowseBox,
    ];
  }, { signal });

  const pre = h('pre', { class: 'console', text: 'Carico…' });
  guide.body.append(pre);
  get('/api/guida', opts).then(r => { pre.textContent = r?.testo?.trim() ?? ''; }).catch(() => { pre.textContent = 'Guida non disponibile.'; });

  await Promise.all([load(), loadInfo(), loadKairaSettings()]);
}

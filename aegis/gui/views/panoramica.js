// Panoramica (ex Controllo bot, come la dashboard di aegis-trader): stato e comandi del bot, avvisi, notizie
// in tempo reale, valori live, curva, posizioni e diario del mercato con tutte le azioni del bot.
import { get, post, withMarket, market, marketName, isReal, nameOf, marketList, syncMode } from '../api.js';
import { h, card, table, btn, textInput, checkbox, field, openModal, confirmModal, toast } from '../ui.js';
import { pct, pctSigned, num, date, dateTime, tone, qty } from '../format.js';
import { icon } from '../icons.js';
import { money } from '../console.js';
import { desc, journal, botEntries, BOT_KINDS, periodChart, portfolioLive, simPortfolio, downloadCsv } from '../widgets.js';
import { runKairaRequest } from '../kaira.js';

export const title = 'Panoramica';

function kpiBox(label) {
  const value = h('div', { class: 'kpi-value', text: '—' });
  const sub = h('div', { class: 'kpi-sub' });
  return { value, sub, el: h('div', { class: 'kpi' }, h('div', { class: 'kpi-label', text: label }), value, sub) };
}

export async function mount(root, { signal } = {}) {
  const real = isReal();
  root.append(desc(`Panoramica · ${marketName()}`, [
    real
      ? "Sei in modalità REALE: il bot continua a studiare il mercato in simulazione e, per i conti reali attivi in Impostazioni conti, prepara gli ordini da approvare (o li invia automaticamente solo sugli account con Auto-esecuzione attiva)."
      : "Sei in modalità SIMULAZIONE: il bot investe soldi finti seguendo il mercato vero, impara dai suoi errori e non tocca nessun conto reale.",
    'Qui trovi in un colpo d\'occhio lo stato del bot, gli avvisi importanti, le notizie di mercato in tempo reale e il diario con tutto quello che il bot ha fatto.',
  ]));

  // ---- barra di controllo ----
  const statusPill = h('span', { class: 'pill', text: 'IN PAUSA' });
  const nextPill = h('span', { class: 'pill', text: '' });
  const marketsPill = h('span', { class: 'pill', text: '' });
  const startBtn = btn('Avvia bot', onStart, 'btn-primary');
  const pauseBtn = btn('Metti in pausa', onPause, 'btn-ghost');
  const cycleBtn = btn('Aggiorna ora', onCycle, 'btn-ghost');
  const killBtn = btn('Kill-Switch', onKill, 'btn-danger');
  const control = h('section', { class: 'card control-bar' },
    h('div', { class: 'control-row' },
      h('span', { class: `pill ${real ? 'pill-live' : 'pill-paper'}`, text: real ? 'REALE' : 'SIMULAZIONE' }), statusPill, nextPill, marketsPill,
      h('div', { class: 'control-actions' }, startBtn, pauseBtn, cycleBtn, killBtn)),
    h('div', { class: 'hint', text: "Ad ogni ciclo il bot aggiorna i dati, fa avanzare la simulazione che impara (ristudia il mercato quando un periodo finisce) e registra le operazioni nel diario qui sotto. In REALE prepara anche gli ordini per i conti attivi: partono solo quando li approvi." }));

  // ---- avvisi e notizie ----
  const alertsCard = card('Avvisi', { actions: [icon('bell', 16)] });
  const alertsBox = h('div');
  alertsCard.body.append(alertsBox);
  const newsCard = card(`Radar News & Spike di Mercato · ${marketName()}`, { actions: [btn('Aggiorna', () => loadNews(), 'btn-ghost')] });
  const newsBox = h('div');
  newsCard.body.append(newsBox);

  // ---- KAIRA AI Mind ----
  const kairaStatusPill = h('span', { class: 'pill', text: 'KAIRA: —' });
  const kairaProbeBtn = btn('Verifica KAIRA', () => loadKaira(true, true), 'btn-ghost');
  const kairaAnalyzeBtn = btn('Analizza Mercati (Web)', () => runKaira(null, null), 'btn-primary');
  const kairaCfgBtn = btn('Configura AI', openKairaConfigModal, 'btn-ghost');
  const kairaCard = card('KAIRA AI Mind · Analisi AI & Web Search', {
    actions: [kairaStatusPill, kairaProbeBtn, kairaAnalyzeBtn, kairaCfgBtn],
  });
  kairaCard.el.id = 'kaira-card';
  const kairaSub = h('div', { class: 'hint', text: 'Collegamento AI locale (http://127.0.0.1:8765) o endpoint OpenAI-compatibile.' });
  const kairaSymIn = textInput({ placeholder: 'Titolo opzionale (es. NVDA, ENI.MI)' });
  const kairaQIn = textInput({ placeholder: 'Domanda per KAIRA (es. rischi macro o trimestrali oggi?)' });
  const kairaWebChk = checkbox('Ricerca Web', true);
  const kairaAskBtn = btn('Chiedi a KAIRA', () => {
    const sym = kairaSymIn.value.trim().toUpperCase() || null;
    const q = kairaQIn.value.trim() || null;
    runKaira(sym, q);
  }, 'btn-ghost');
  const kairaForm = h('form', {
    class: 'inline-form',
    on: { submit: ev => { ev.preventDefault(); kairaAskBtn.click(); } },
  }, field('Titolo', kairaSymIn), field('Domanda per KAIRA', kairaQIn), kairaWebChk, kairaAskBtn);
  const kairaBody = h('div');
  kairaCard.body.append(kairaSub, kairaForm, kairaBody);

  // ---- indicatori, curva, posizioni ----
  const k = { val: kpiBox('Valore (prezzi live)'), tot: kpiBox('Guadagno totale'), today: kpiBox('Oggi'), cash: kpiBox('Liquidità'), dd: kpiBox('Calo massimo'), idx: kpiBox('Indice') };
  const kpis = h('div', { class: 'grid-kpi' }, Object.values(k).map(x => x.el));
  const chartCard = card('Curva del capitale: bot contro indice');
  const chart = periodChart({ id: 'panoramica', botLabel: 'Bot', signal,
    live: portfolioLive(market(), async s => simPortfolio(rep ?? await get(withMarket('/api/simulazione'), { quiet: true, signal: s }))) });
  chartCard.body.append(chart.el, h('div', { class: 'legend' }, h('span', null, h('i', { class: 'l-aegis' }), 'Bot AEGIS (netto di costi e tasse)'), h('span', null, h('i', { class: 'l-bench' }), 'Indice compra e tieni')));
  const posCard = card('Posizioni attuali (prezzi in diretta)');
  const empty = h('div');
  const realBox = h('div');
  const globalBox = h('div', null, h('div', { class: 'hint', text: 'Premi «Carica quadro» per confrontare Europa, USA e Crypto in un colpo d\'occhio (regime, Stage 2, Falling Knife e Top Leader VCP).' }));
  const globalCard = card('Quadro sinottico multi-mercato (Europa · USA · Crypto)', {
    actions: [btn('Carica quadro', async () => {
      try {
        const g = await get('/api/stato-globale', { signal, timeoutMs: 90000 });
        const rows = g.mercati ?? [];
        globalBox.replaceChildren(table([
          { label: 'Mercato', value: x => x.mercato },
          { label: 'Dati al', value: x => date(x.data) },
          { label: 'Regime', value: x => h('span', { class: /RISK-ON/.test(x.regime) ? 'gain' : /NEUTRALE/.test(x.regime) ? 'warn' : 'loss', text: x.regime }) },
          { label: 'Sopra SMA200', num: true, value: x => pct(x.sma200, 0) },
          { label: 'Stage 2', num: true, value: x => pct(x.stage2, 0) },
          { label: 'Falling Knife', num: true, value: x => pct(x.fallingKnife, 0) },
          { label: 'Divergenza', value: x => (x.divergenza ? h('span', { class: 'warn', text: 'SI!' }) : 'no') },
          { label: 'Top Leader (* = VCP)', value: x => ((x.topLeader ?? []).length ? x.topLeader.join(', ') : '—') },
        ], rows),
        rows.length ? h('div', { class: 'form-actions' }, btn('Esporta CSV', () => downloadCsv('aegis-quadro-multimercato.csv',
          ['Mercato', 'Data', 'Regime', 'SopraSMA200', 'Stage2', 'FallingKnife', 'Divergenza', 'TopLeader'],
          rows.map(x => [x.mercato, x.data, x.regime, pct(x.sma200, 0), pct(x.stage2, 0), pct(x.fallingKnife, 0), x.divergenza ? 'SI' : 'NO', (x.topLeader ?? []).join(' ')])), 'btn-ghost')) : null);
      } catch { /* errore mostrato */ }
    }, 'btn-ghost')],
  });
  globalCard.body.append(globalBox);

  // ---- cross-check tra mercati (Intermarket John Murphy) ----
  const ccBox = h('div', null, h('div', { class: 'hint', text: 'Premi «Esegui Cross-Check» per analizzare correlazioni a 60 sedute, rotazione di capitale 1M/3M e divergenze inter-mercato tra Europa, USA, Crypto e VIX.' }));
  const ccCard = card('Cross-Check tra Mercati (Analisi Intermarket)', {
    actions: [btn('Esegui Cross-Check', async () => {
      try {
        const c = await get('/api/crosscheck', { signal, timeoutMs: 90000 });
        const sigs = (c.segnali ?? []).map(s => h('div', { class: `banner ${/DIVERGENZA|VIX/.test(s) ? 'banner-warn' : 'banner-info'}` }, h('span', { text: s })));
        ccBox.replaceChildren(
          h('div', { class: 'hint', text: `Mercato più forte a 3 mesi: ${c.leader3m ?? '—'}${typeof c.vix === 'number' ? ` · VIX attuale: ${num(c.vix, 1)}` : ''}` }),
          ...sigs,
          h('div', { class: 'two-col' },
            table([
              { label: 'Mercato', value: x => `${x.mercato} (${x.benchmark})` },
              { label: 'Regime', value: x => x.regime },
              { label: '1 mese', num: true, value: x => h('span', { class: tone(x.ret1m), text: pctSigned(x.ret1m, 1) }) },
              { label: '3 mesi', num: true, value: x => h('span', { class: tone(x.ret3m), text: pctSigned(x.ret3m, 1) }) },
              { label: 'vs SMA200', num: true, value: x => h('span', { class: tone(x.distSma200), text: pctSigned(x.distSma200, 1) }) },
            ], c.mercati ?? []),
            table([
              { label: 'Coppia mercati', value: x => x.coppia },
              { label: 'Correlazione 60g', num: true, value: x => h('span', { class: x.correlazione60g > 0.7 ? 'warn' : 'gain', text: num(x.correlazione60g, 2) }) },
              { label: 'Sedute comuni', num: true, value: x => String(x.sedute) },
            ], c.correlazioni ?? [], { emptyText: 'Dati insufficienti per la correlazione.' })),
        );
      } catch { /* errore mostrato */ }
    }, 'btn-ghost')],
  });
  ccCard.body.append(ccBox);

  const diary = journal('Diario del mercato: tutte le azioni del bot', [], { kinds: BOT_KINDS.map(x => [x[0], x[1]]), filename: 'diario-bot-aegis.csv', emptyText: 'Nessuna azione registrata: avvia il bot.' });
  root.append(control, realBox, globalCard.el, ccCard.el, kairaCard.el, h('div', { class: 'two-col' }, alertsCard.el, newsCard.el), empty, kpis, chartCard.el, posCard.el, diary.el);

  let rep = null; let bot = null; let liveData = null; let mkt = null; let realState = null; let radarData = null; let kairaData = null; let earningsData = null;

  function paintBot() {
    if (!bot) return;
    const running = bot.inEsecuzione;
    statusPill.textContent = bot.inCiclo ? 'CICLO IN CORSO' : running ? 'IN ESECUZIONE' : 'IN PAUSA';
    statusPill.className = `pill ${bot.inCiclo ? 'pill-paper' : running ? 'pill-run' : ''}`;
    nextPill.hidden = !running;
    if (running) nextPill.textContent = bot.prossimoCicloTraSecondi === null || bot.prossimoCicloTraSecondi === undefined ? 'prossimo ciclo: ora' : `prossimo ciclo tra ${Math.ceil(bot.prossimoCicloTraSecondi / 60)} min`;
    const managed = (bot.tuttiMercati ?? []).filter(m => m.gestito).map(m => m.nome);
    marketsPill.textContent = managed.length ? `Mercati: ${managed.join(', ')}` : 'Nessun mercato gestito';
    startBtn.hidden = running; pauseBtn.hidden = !running;
    diary.update(botEntries(bot.eventi, nameOf));
  }

  // ---- avvisi: calcolati da stato del mercato, bot, posizioni e conti ----
  function paintAlerts() {
    const list = [];
    const add = (cls, ic, text, when) => list.push({ cls, ic, text, when });
    if (mkt?.crashGuard) add('loss', 'alert-triangle', 'CRASH GUARD ATTIVO: il mercato è crollato rapidamente, il bot ha ridotto l\'esposizione.');
    if (/CRISI|RISK-OFF/.test(mkt?.regime ?? '')) add('warn', 'alert-triangle', `Regime di mercato ${mkt.regime}: il bot investe meno del solito per proteggere il capitale.`);
    if (mkt?.datiAl && (Date.now() - Date.parse(mkt.datiAl)) / 86400000 > 4) add('warn', 'refresh', `I dati di ${marketName()} sono fermi al ${date(mkt.datiAl)}: premi "Aggiorna dati".`);
    if (bot && !bot.inEsecuzione) add('info', 'info', 'Il bot è in pausa: premi "Avvia bot" per farlo lavorare in automatico.');
    const dayAgo = Date.now() / 1000 - 86400;
    for (const e of (bot?.eventi ?? []).filter(x => x.t > dayAgo && (x.tipo === 'errore' || x.tipo === 'kill')).slice(0, 4)) add('loss', 'alert-triangle', `${e.mercato ? nameOf(e.mercato) + ': ' : ''}${e.testo}`, e.t * 1000);
    for (const e of (bot?.eventi ?? []).filter(x => x.t > dayAgo && x.tipo === 'studio').slice(0, 2)) add('info', 'flask', e.testo, e.t * 1000);
    for (const p of liveData?.posizioni ?? []) {
      if (typeof p.variazioneOggi === 'number' && Math.abs(p.variazioneOggi) >= 0.04) add(p.variazioneOggi > 0 ? 'gain' : 'warn', 'line-chart', `${p.titolo} ${pctSigned(p.variazioneOggi, 1)} oggi.`);
      if (typeof p.pnl === 'number' && p.pnl <= -0.15) add('loss', 'alert-triangle', `${p.titolo} perde il ${pct(-p.pnl, 0)} dal prezzo di carico: vicino agli stop di protezione.`);
    }
    if (rep?.curva?.length) {
      const vals = rep.curva.map(x => x.aegis);
      const dd = vals[vals.length - 1] / Math.max(...vals) - 1;
      if (dd <= -0.1) add('warn', 'alert-triangle', `Il conto simulato è ${pct(-dd, 1)} sotto il suo massimo.`);
    }
    if (realState?.proposteCount) add('warn', 'wallet', `${realState.proposteCount} ordini del conto reale aspettano la tua approvazione in Impostazioni conti.`);
    if (real && realState && !realState.attivo) add('info', 'wallet', `Modalità REALE, ma nessun account reale di ${marketName()} è attivo: nessun ordine verrà preparato.`);
    if (radarData?.tensione >= 50) add('loss', 'alert-triangle', `Radar ${radarData.stato} (${radarData.tensione}/100): ${radarData.suggerimento}`);
    for (const v of (radarData?.kairaVeti ?? []).slice(0, 3)) {
      add('loss', 'alert-triangle', `VETO KAIRA AI su ${v.symbol}: ${v.thesis || 'rischio elevato segnalato'}`);
    }
    const heldSyms = new Set((liveData?.posizioni ?? rep?.posizioni ?? []).map(p => p.titolo));
    for (const er of (earningsData?.earnings ?? []).filter(e => e.giorni <= 7 && (!heldSyms.size || heldSyms.has(e.titolo))).slice(0, 3)) {
      add('warn', 'bell', `Trimestrale imminente: ${er.titolo} tra ${er.giorni}g (${er.data})`);
    }
    for (const sp of (radarData?.spike ?? []).slice(0, 3)) {
      add(sp.severita === 'CRITICA' ? 'loss' : 'warn', 'line-chart', `${sp.verdetto}${sp.newsCorrelata ? ` — "${sp.newsCorrelata}"` : ''}`);
    }
    const order = { loss: 0, warn: 1, gain: 2, info: 3 };
    list.sort((a, b) => order[a.cls] - order[b.cls]);
    alertsBox.replaceChildren(...(list.length ? list.map(a => h('div', { class: `alert-row ${a.cls}` }, icon(a.ic, 16),
      h('div', null, h('div', { class: 'alert-text', text: a.text }), a.when ? h('div', { class: 'alert-time', text: dateTime(a.when) }) : null)))
      : [h('div', { class: 'empty', text: 'Nessun avviso: tutto tranquillo.' })]));
  }

  let newsFilter = 'all';
  async function loadNews() {
    newsBox.replaceChildren(h('div', { class: 'loading' }, h('span', { class: 'spinner' }), 'Scansione radar e notizie…'));
    try {
      const d = await get(withMarket('/api/news-radar'), { quiet: true, signal, timeoutMs: 30000 }).catch(async () => {
        const fb = await get(withMarket('/api/news'), { quiet: true, signal, timeoutMs: 30000 });
        return { tensione: 0, stato: 'CALMO', sentimentMedio: 0, suggerimento: '', spike: [], notizie: fb.notizie ?? [] };
      });
      if (signal?.aborted) return;
      radarData = d;
      paintAlerts();
      const allItems = (d.notizie ?? []).map(n => ({ ...n, ts: Date.parse(n.data ?? '') || 0 })).sort((a, b) => b.ts - a.ts);
      const ten = d.tensione ?? 0;
      const tCls = ten >= 75 ? 't-crit' : ten >= 50 ? 't-high' : ten >= 25 ? 't-warn' : 't-calm';
      const stCls = ten >= 75 ? 'loss' : ten >= 50 ? 'warn' : ten >= 25 ? 'warn' : 'gain';
      const head = h('div', { class: 'radar-head' },
        h('span', { class: `pill ${stCls}`, text: `${d.stato ?? 'CALMO'} · ${ten}/100` }),
        h('div', { class: 'tension-wrap' },
          h('div', { class: 'tension-bar' }, h('div', { class: `tension-fill ${tCls}`, attrs: { style: `width:${Math.min(100, Math.max(4, ten))}%` } })),
          h('span', { class: 'hint num', text: `Sentiment ${pctSigned(d.sentimentMedio ?? 0, 0)}` })));
      const hintBar = d.suggerimento ? h('div', { class: `hint ${ten >= 50 ? 'warn' : ''}`, text: d.suggerimento }) : null;
      const spikeBlock = (d.spike?.length) ? table([
        { label: 'Titolo', value: s => s.nome ?? s.titolo },
        { label: 'Oggi', num: true, value: s => h('span', { class: tone(s.variazioneOggi), text: pctSigned(s.variazioneOggi, 1) }) },
        { label: 'Allerta', value: s => h('span', { class: s.severita === 'CRITICA' ? 'loss' : 'warn', text: s.severita }) },
        { label: 'Possibile causa', value: s => (s.newsCorrelata && s.newsLink ? h('a', { attrs: { href: s.newsLink, target: '_blank', rel: 'noopener noreferrer' }, text: s.newsCorrelata }) : s.verdetto) },
      ], d.spike) : null;

      const CAT_LABELS = { SHOCK_CRASH: ['SHOCK', 'tag-crit'], MACRO_TASSI: ['MACRO', 'tag-macro'], UTILI_EARNINGS: ['UTILI', 'tag-earn'], M_AND_A: ['M&A', 'tag-earn'], RALLY_SPIKE: ['RALLY', 'tag-rally'], GENERALE: ['NEWS', 'tag-muted'] };
      const FILTERS = [['all', 'Tutte'], ['crit', 'Critiche/Alte'], ['macro', 'Macro/Tassi'], ['earn', 'Utili & M&A'], ['rally', 'Rally'], ['tech', 'Tech/AI'], ['energia', 'Energia'], ['ipo', 'IPO/Startup']];
      const chips = h('div', { class: 'chip-row' });
      const listWrap = h('div');
      const paintFeed = () => {
        chips.replaceChildren(...FILTERS.map(([id, lab]) => h('button', {
          class: `chip ${newsFilter === id ? 'gain' : ''}`, attrs: { type: 'button' }, text: lab,
          on: { click: () => { newsFilter = id; paintFeed(); } },
        })));
        const filtered = allItems.filter(n => {
          if (newsFilter === 'crit') return n.severita === 'CRITICA' || n.severita === 'ALTA';
          if (newsFilter === 'macro') return n.categoria === 'MACRO_TASSI';
          if (newsFilter === 'earn') return n.categoria === 'UTILI_EARNINGS' || n.categoria === 'M_AND_A';
          if (newsFilter === 'rally') return n.categoria === 'RALLY_SPIKE';
          if (newsFilter === 'tech') return n.tema === 'TECH_AI' || n.tema === 'INNOVAZIONE';
          if (newsFilter === 'energia') return n.tema === 'ENERGIA';
          if (newsFilter === 'ipo') return n.tema === 'STARTUP_IPO';
          return true;
        }).slice(0, 25);
        listWrap.replaceChildren(filtered.length ? h('ul', { class: 'news-list' }, filtered.map(n => {
          const [cLab, cCls] = CAT_LABELS[n.categoria] ?? ['NEWS', 'tag-muted'];
          const sevTag = (n.severita === 'CRITICA' || n.severita === 'ALTA') ? h('span', { class: `tag ${n.severita === 'CRITICA' ? 'tag-crit' : 'tag-high'}`, text: n.severita }) : null;
          const vetoTag = n.vetoBuy ? h('span', { class: 'tag tag-crit', text: 'VETO' }) : null;
          const symTags = (n.titoliCorrelati ?? []).slice(0, 2).map(s => h('span', { class: 'tag', text: s }));
          return h('li', { class: 'news-item' },
            h('div', { class: 'news-head' },
              h('a', { attrs: { href: n.link, target: '_blank', rel: 'noopener noreferrer' }, text: n.titolo }),
              h('div', { class: 'news-tags' }, h('span', { class: `tag ${cCls}`, text: cLab }), sevTag, vetoTag, ...symTags)),
            h('div', { class: 'news-meta', text: `${n.fonte || 'fonte sconosciuta'}${n.tema ? ' · ' + n.tema : ''}${n.ts ? ' · ' + dateTime(n.ts) : ''}` }));
        })) : h('div', { class: 'empty', text: 'Nessuna notizia per questo filtro.' }));
      };
      paintFeed();
      const earnStrip = (earningsData?.earnings?.length)
        ? h('div', { class: 'hint warn', text: `Earnings Risk Radar (≤30g): ${earningsData.earnings.slice(0, 5).map(e => `${e.titolo} (${e.giorni}g)`).join(', ')}` })
        : null;
      newsBox.replaceChildren(...[head, hintBar, earnStrip, spikeBlock, chips, listWrap, h('div', { class: 'hint', text: 'Radar News & Spike (Google News + quote live). Aggiornamento automatico ogni 5 minuti.' })].filter(Boolean));
    } catch (e) {
      if (e?.code === 'aborted') return;
      newsBox.replaceChildren(h('div', { class: 'empty', text: `Notizie non disponibili: ${e.message}` }));
    }
  }

  async function loadBot() {
    try {
      bot = await get('/api/bot', { quiet: true, signal });
      if (bot?.modo) syncMode(bot.modo);
      paintBot();
      paintAlerts();
    } catch { /* offline */ }
  }
  async function loadMkt() {
    try { mkt = await get(withMarket('/api/mercato'), { quiet: true, signal }); paintAlerts(); } catch { /* mostrato nella barra in alto */ }
  }
  async function loadReal() {
    if (!real) { realBox.replaceChildren(); return; }
    // in REALE: stato di tutti gli account configurati su ogni mercato
    try {
      const resp = await get('/api/reale/tutti', { quiet: true, signal, timeoutMs: 60000 });
      const rows = resp.conti ?? [];
      const curRows = rows.filter(r => r.file === market());
      realState = {
        attivo: curRows.some(r => r.attivo),
        proposteCount: curRows.reduce((s, r) => s + (r.proposte ?? 0), 0),
      };
      const c = card('Conti reali');
      c.body.append(table([
        { label: 'Mercato', value: r => r.mercato },
        { label: 'Account', value: r => r.nome },
        { label: 'Broker', value: r => r.brokerNome ?? r.broker ?? '—' },
        { label: 'Stato', value: r => h('span', { class: r.attivo ? (r.soldiVeri ? 'loss' : 'warn') : 'muted', text: r.attivo ? `${r.soldiVeri ? 'ATTIVO (soldi veri)' : 'ATTIVO (conto di prova)'}${r.autoEsegui ? ' · AUTO' : ''}` : 'non attivo' }) },
        { label: 'Valore', num: true, value: r => (r.conto?.ok ? money(r.conto.valore, r.conto.valuta) : r.conto?.errore ? 'errore' : '—') },
        { label: 'Ordini da approvare', num: true, value: r => String(r.proposte ?? 0) },
      ], rows));
      c.body.append(h('div', { class: 'form-actions' }, h('a', { class: 'btn btn-primary', attrs: { href: '#/conti' }, text: 'Vai a Impostazioni conti' })));
      realBox.replaceChildren(c.el);
      paintAlerts();
    } catch (e) {
      if (e?.code === 'aborted' || signal?.aborted) return;
      const c = card('Conti reali');
      c.body.append(h('div', { class: 'banner banner-warn' }, h('span', { text: `Impossibile aggiornare i conti reali: ${e?.message ?? e}` })));
      realBox.replaceChildren(c.el);
    }
  }

  async function loadRep() {
    try { rep = await get(withMarket('/api/simulazione'), { quiet: true, signal }); } catch { rep = null; }
    const has = rep && rep.attiva !== false && rep.curva;
    empty.replaceChildren(has ? '' : h('section', { class: 'card big-empty' },
      h('h2', { text: `Il bot non ha ancora una simulazione per ${marketName()}` }),
      h('p', { text: real ? 'Torna in SIMULAZIONE con l\'interruttore in alto e avviala in Impostazioni simulazioni: il bot parte senza sapere niente, studia il mercato solo sul passato e impara periodo dopo periodo.' : 'Avviala in Impostazioni simulazioni: il bot parte senza sapere niente, studia il mercato solo sul passato e impara periodo dopo periodo. Poi qui lo controlli in diretta.' }),
      real ? null : h('a', { class: 'btn btn-primary', attrs: { href: '#/simulazioni' }, text: 'Vai a Impostazioni simulazioni' })));
    kpis.hidden = !has; chartCard.el.hidden = !has; posCard.el.hidden = !has;
    paintAlerts();
    if (!has) return;
    const cur = rep.valuta;
    k.dd.value.textContent = pct(rep.maxDrawdown, 1); k.dd.value.className = 'kpi-value loss'; k.dd.sub.textContent = `peggior calo ${date(rep.peggiorCalo?.da)} → ${date(rep.peggiorCalo?.a)}`;
    k.idx.value.textContent = pctSigned(rep.indiceRendimento, 1); k.idx.value.className = `kpi-value ${tone(rep.indiceRendimento)}`; k.idx.sub.textContent = `${rep.benchmark} dal ${date(rep.inizio)}`;
    chart.update(rep.curva, { cur, benchLabel: rep.benchmark });
    paintValues(null);
  }

  function paintValues(live) {
    if (!rep?.curva) return;
    const cur = rep.valuta;
    const v = live?.valoreLive ?? rep.valore;
    k.val.value.textContent = money(v, cur);
    k.val.sub.textContent = live?.prezziLive ? `prezzi live su ${live.prezziLive} titoli · chiusura ${money(live.valoreChiusura, cur)}` : `alla chiusura del ${date(rep.fine)}`;
    const tot = v - rep.capitale;
    k.tot.value.textContent = money(tot, cur); k.tot.value.className = `kpi-value ${tone(tot)}`; k.tot.sub.textContent = `${pctSigned(tot / rep.capitale, 2)} da ${money(rep.capitale, cur, 0)}`;
    const today = live?.pnlOggi;
    k.today.value.textContent = today === undefined || today === null ? '—' : money(today, cur); k.today.value.className = `kpi-value ${tone(today)}`; k.today.sub.textContent = 'variazione delle posizioni rispetto a ieri';
    k.cash.value.textContent = money(rep.liquidita, cur); k.cash.sub.textContent = `${pct(rep.liquidita / v, 1)} del capitale`;
    const rows = live?.posizioni ?? rep.posizioni.map(p => ({ ...p, chiusura: p.ultimo, live: p.ultimo, variazioneOggi: null, inDiretta: false }));
    posCard.body.replaceChildren(table([
      { label: 'Titolo', value: p => p.titolo },
      { label: 'Quantità', num: true, value: p => qty(p.azioni) },
      { label: 'Prezzo medio', num: true, value: p => money(p.prezzoMedio, cur) },
      { label: 'Live', num: true, value: p => h('span', { class: p.inDiretta ? '' : 'muted', text: money(p.live, cur) }) },
      { label: 'Oggi', num: true, value: p => (p.variazioneOggi === null || p.variazioneOggi === undefined ? '—' : h('span', { class: tone(p.variazioneOggi), text: pctSigned(p.variazioneOggi, 2) })) },
      { label: 'Valore', num: true, value: p => money(p.valore, cur) },
      { label: 'Guadagno', num: true, value: p => h('span', { class: tone(p.pnl), text: pctSigned(p.pnl, 1) }) },
    ], rows, { emptyText: 'Nessuna posizione: il bot è tutto in liquidità.' }));
  }

  async function loadLive() {
    if (!rep?.curva || document.hidden) return;
    try { liveData = await get(withMarket('/api/live'), { quiet: true, signal, timeoutMs: 60000 }); paintValues(liveData); paintAlerts(); } catch { /* prezzi live non disponibili */ }
  }

  async function onStart() {
    const all = bot?.tuttiMercati ?? [];
    const withSim = all.filter(m => m.simulazione);
    if (!withSim.length) { toast('Avvia prima una simulazione in Impostazioni simulazioni.', 'warn'); if (!real) location.hash = '#/simulazioni'; return; }
    const r = await openModal({
      title: real ? 'Avviare il bot?' : 'Avviare il bot (in simulazione)?',
      text: `Il bot gestirà: ${withSim.map(m => m.nome).join(', ')}. Ad ogni ciclo aggiorna i dati e fa avanzare la simulazione.${real ? ' Per i conti reali attivi prepara gli ordini, che partono solo se li approvi.' : ' Nessun ordine reale.'}`,
      fields: [{ name: 'intervallo', label: 'Un ciclo ogni (minuti)', value: String(bot?.intervalloMinuti ?? 30) }],
      validate: v => (!(Number(v.intervallo) >= 1) ? 'Almeno 1 minuto.' : null),
      actions: [{ id: 'cancel', label: 'Annulla', kind: 'ghost', cancel: true }, { id: 'ok', label: 'Avvia', kind: 'primary' }],
    });
    if (!r) return;
    try { await post('/api/bot/avvia', { mercati: withSim.map(m => m.file), intervallo: Number(r.values.intervallo) }); toast('Bot avviato.', 'success'); loadBot(); } catch { /* errore mostrato */ }
  }
  async function onPause() { try { await post('/api/bot/pausa'); loadBot(); } catch { /* errore mostrato */ } }
  async function onCycle() { try { await post('/api/bot/ciclo'); toast('Ciclo avviato: dati e simulazione in aggiornamento.', 'info'); loadBot(); } catch { /* errore mostrato */ } }
  async function onKill() {
    if (!(await confirmModal({ title: 'KILL-SWITCH', text: 'Ferma subito il bot e interrompe i comandi in corso. Le posizioni simulate restano come sono; per i conti reali attivi annulla anche gli ordini aperti.', confirmLabel: 'Ferma tutto', danger: true }))) return;
    try { await post('/api/bot/kill'); syncMode('simulazione'); toast('Bot fermato.', 'warn'); loadBot(); loadReal(); } catch { /* errore mostrato */ }
  }

  function paintKaira() {
    const k = kairaData;
    if (!k) return;
    const st = k.status ?? {};
    const cfg = k.config ?? {};
    const on = Boolean(k.enabled);
    const online = Boolean(st.online && st.canChat);
    kairaStatusPill.textContent = !on ? 'KAIRA: OFF' : k.running ? 'ANALISI IN CORSO' : online ? 'ONLINE' : 'OFFLINE';
    kairaStatusPill.className = `pill ${!on ? '' : online ? 'gain' : 'warn'}`.trim();
    kairaSub.textContent = `Host: ${cfg.baseUrl || 'http://127.0.0.1:8765'} · Modello: ${st.activeModel || 'non rilevato'} · Web Search: ${cfg.webSearch ? 'ON' : 'OFF'} · Auto-ciclo: ${cfg.autoInBotCycle ? 'ON' : 'OFF'} · Analisi salvate: ${k.historyCount || 0}`;
    if (k.config && typeof k.config.webSearch === 'boolean' && !kairaBody.dataset.initWeb) {
      kairaWebChk.input.checked = k.config.webSearch;
      kairaBody.dataset.initWeb = '1';
    }
    const ins = k.latestInsight;
    const parts = [];
    if (k.lastError) parts.push(h('div', { class: 'banner banner-warn' }, h('span', { text: `Avviso KAIRA: ${k.lastError}` })));
    if (!ins) {
      parts.push(h('div', { class: 'empty', text: online
        ? 'KAIRA è online. Premi «Analizza Mercati (Web)» o fai una domanda specifica qui sopra.'
        : 'KAIRA locale non è ancora attivo su 127.0.0.1:8765 (o endpoint AI configurato). Avvia KAIRA oppure configura un endpoint OpenAI-compatibile.' }));
      kairaBody.replaceChildren(...parts);
      return;
    }
    const stanceCls = ins.market_stance === 'BULLISH' ? 'gain' : ins.market_stance === 'BEARISH' ? 'loss' : 'warn';
    const safeSources = (ins.sources ?? []).filter(src => /^https?:\/\//i.test(src.url ?? ''));
    const syms = ins.symbol_insights ?? [];
    parts.push(
      h('div', { class: 'kaira-head' },
        h('span', { class: `pill ${stanceCls}`, text: `${ins.market_stance || 'NEUTRAL'} · ${Math.round((ins.confidence ?? 0.5) * 100)}%` }),
        h('span', { class: 'pill', text: `Regime: ${ins.regime_hint || '—'}` }),
        h('span', { class: 'hint num', text: `${ins.model || 'KAIRA'} · ${num(ins.elapsed_s ?? 0, 1)} s${ins.tok_s ? ` · ${num(ins.tok_s, 1)} tok/s` : ''}${ins.node_name ? ` · Nodo ${ins.node_name}` : ''}${ins.web_used ? ' · Web Search' : ''}` })),
      h('div', { class: 'kaira-briefing', text: ins.executive_briefing || '' }),
      h('div', { class: 'two-col' },
        h('div', null, h('h4', { class: 'sub-title', text: 'Catalizzatori Macro & Settore' }),
          (ins.macro_catalysts?.length) ? h('ul', { class: 'plain-list' }, ins.macro_catalysts.map(c => h('li', { text: c }))) : h('div', { class: 'hint', text: 'Nessun catalizzatore segnalato.' })),
        h('div', null, h('h4', { class: 'sub-title', text: 'Avvisi di Rischio' }),
          (ins.risk_warnings?.length) ? h('ul', { class: 'plain-list' }, ins.risk_warnings.map(w => h('li', { class: 'warn', text: w }))) : h('div', { class: 'hint gain', text: 'Nessun rischio critico segnalato.' }))),
    );
    if (syms.length) {
      parts.push(h('div', { class: 'kaira-sym-grid' }, syms.map(s => h('div', { class: `kaira-sym-card ${s.veto_buy ? 'veto' : ''}` },
        h('div', { class: 'kaira-sym-head' },
          h('span', { text: `${s.symbol} · ${s.bias}${s.veto_buy ? ' [VETO]' : ''}` }),
          h('span', { class: `num ${s.score >= 0 ? 'gain' : 'loss'}`, text: pctSigned(s.score ?? 0, 2) })),
        h('div', { class: 'hint', text: s.thesis || '' })))));
    }
    if (ins.web_queries?.length) {
      parts.push(h('div', { class: 'hint', text: `Query web: ${ins.web_queries.join(' · ')}` }));
    }
    if (safeSources.length) {
      parts.push(h('div', { class: 'kaira-sources' }, safeSources.map(src =>
        h('a', { class: 'kaira-source-link', attrs: { href: src.url, target: '_blank', rel: 'noopener noreferrer' }, text: src.title || src.url }))));
    }
    if ((k.history ?? []).length > 1) {
      parts.push(h('details', { class: 'journal-details' },
        h('summary', { text: `Cronologia analisi recenti (${k.history.length})` }),
        h('ul', { class: 'journal-data' }, k.history.slice(1).map(hi => h('li', { text: `[${hi.market_stance}] ${hi.executive_briefing}` })))));
    }
    kairaBody.replaceChildren(...parts);
  }

  async function loadKaira(probe = false, notify = false) {
    try {
      const q = withMarket('/api/kaira/status') + (probe ? '&probe=1' : '');
      kairaData = await get(q, { quiet: true, signal, timeoutMs: 6000 });
      if (signal?.aborted) return;
      paintKaira();
      if (notify) {
        const st = kairaData?.status ?? {};
        toast(st.online ? `KAIRA online (${st.activeModel || st.engineState}).` : (st.error || 'KAIRA offline.'), st.online ? 'success' : 'warn');
      }
    } catch { /* non bloccante */ }
  }

  async function runKaira(sym, question) {
    kairaAnalyzeBtn.disabled = true; kairaAskBtn.disabled = true;
    kairaAnalyzeBtn.textContent = 'Analisi KAIRA...';
    try {
      const res = await runKairaRequest({
        url: '/api/kaira/analyze',
        body: { m: market(), simbolo: sym, domanda: question, web: kairaWebChk.input.checked },
        mountBox: kairaBody,
        title: `KAIRA AI Mind · ${marketName()}`,
        signal,
      });
      if (res?.ok) {
        toast(`KAIRA completato (${res.insight?.market_stance || 'OK'} · ${num(res.insight?.elapsed_s ?? 0, 1)}s).`, 'success');
        await loadKaira(false, false);
        loadBot();
      } else {
        toast(res?.error || 'KAIRA non disponibile.', res?.cancelled ? 'info' : 'error');
        await loadKaira(false, false);
      }
    } catch { /* errore mostrato */ }
    finally {
      kairaAnalyzeBtn.disabled = false; kairaAskBtn.disabled = false;
      kairaAnalyzeBtn.textContent = 'Analizza Mercati (Web)';
    }
  }

  async function openKairaConfigModal() {
    const cfg = kairaData?.config ?? {};
    const r = await openModal({
      title: 'Configura KAIRA AI Mind',
      text: 'Collega KAIRA locale (127.0.0.1:8765) oppure un server OpenAI-compatibile (Ollama/LM Studio/vLLM).',
      fields: [
        { name: 'enabled', label: 'Abilitato (true/false)', value: String(cfg.enabled ?? true) },
        { name: 'baseUrl', label: 'URL Host AI', value: cfg.baseUrl || 'http://127.0.0.1:8765' },
        { name: 'engineFallbackUrl', label: 'URL Fallback Engine', value: cfg.engineFallbackUrl || 'http://127.0.0.1:8766' },
        { name: 'model', label: 'Modello (opzionale per OpenAI-compat)', value: cfg.model || '' },
        { name: 'effort', label: 'Effort KAIRA (10-100)', value: String(cfg.effort ?? 30) },
        { name: 'timeoutSeconds', label: 'Timeout (secondi)', value: String(cfg.timeoutSeconds ?? 120) },
      ],
      actions: [{ id: 'cancel', label: 'Annulla', kind: 'ghost', cancel: true }, { id: 'ok', label: 'Salva', kind: 'primary' }],
    });
    if (!r) return;
    try {
      await post('/api/kaira/config', {
        enabled: String(r.values.enabled).trim().toLowerCase() === 'true',
        baseUrl: r.values.baseUrl.trim(),
        engineFallbackUrl: r.values.engineFallbackUrl.trim(),
        model: r.values.model.trim(),
        effort: Number(r.values.effort) || 30,
        timeoutSeconds: Number(r.values.timeoutSeconds) || 120,
      });
      toast('Configurazione KAIRA salvata.', 'success');
      loadKaira(true, false);
    } catch { /* errore mostrato */ }
  }

  async function loadEarnings() {
    try {
      earningsData = await get(withMarket('/api/earnings'), { quiet: true, signal, timeoutMs: 20000 });
      paintAlerts();
    } catch { /* non bloccante */ }
  }

  await Promise.all([loadBot(), loadRep(), loadMkt()]);
  if (signal?.aborted) return;
  loadLive(); loadNews(); loadReal(); loadKaira(false, false); loadEarnings();
  let lastCycle = bot?.ultimoCiclo;
  let polling = false;
  const t1 = setInterval(async () => {
    if (signal?.aborted || polling) return;
    polling = true;
    try {
      await loadBot();
      if (signal?.aborted) return;
      if (bot?.ultimoCiclo !== lastCycle) {
        lastCycle = bot?.ultimoCiclo;
        await loadRep();
        if (!signal?.aborted) { loadLive(); loadReal(); }
      }
    } finally { polling = false; }
  }, 5000);
  const t2 = setInterval(() => { if (!signal?.aborted) loadLive(); }, 60000);
  const t3 = setInterval(() => { if (!signal?.aborted && !document.hidden) loadNews(); }, 300000);
  signal?.addEventListener('abort', () => { clearInterval(t1); clearInterval(t2); clearInterval(t3); }, { once: true });
}

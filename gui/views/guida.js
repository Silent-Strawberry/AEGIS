// Guida completa di AEGIS: capitoli operativi su tutte le azioni, parametri e impostazioni,
// cosa puo' cambiare, differenza esplicita tra modalita' SIMULAZIONE e REALE, e ricerca live.
import { get, isReal } from '../api.js';
import { h, card, textInput, btn } from '../ui.js';
import { icon } from '../icons.js';
import { desc } from '../widgets.js';

export const title = 'Guida';

const norm = s => String(s ?? '')
  .normalize('NFD')
  .replace(/[\u0300-\u036f]/g, '')
  .toLowerCase();

const CHAPTERS = [
  {
    id: 'controllo',
    title: '1. Modalità Generale, Avvio del Bot e Controlli Principali',
    summary: 'Come si comanda il bot dalla barra in alto e dalla Panoramica, e cosa succede in SIMULAZIONE rispetto a REALE.',
    items: [
      {
        name: 'Interruttore SIMULAZIONE / REALE',
        mode: 'both',
        route: '#/panoramica',
        keywords: 'modalita switch simulazione reale interruttore',
        how: 'È l’interruttore globale nella barra in alto. Determina se AEGIS può preparare e inviare ordini verso conti broker veri oppure se deve limitarsi esclusivamente a simulazioni e paper trading.',
        changes: 'Spostandolo su REALE, sblocca l’invio degli ordini approvati sui conti reali attivi e nasconde la scheda Impostazioni simulazioni finché non torni in SIMULAZIONE.',
        sim: 'Nessun ordine reale viene preparato né inviato. Anche se hai collegato un conto in Impostazioni conti, il bot non tocca i broker veri.',
        real: 'Dopo ogni ciclo il bot confronta il portafoglio simulato con il conto reale attivo e prepara le proposte in Impostazioni conti (che partono solo dopo tua approvazione).',
      },
      {
        name: 'Avvia bot / Metti in pausa / Aggiorna ora',
        mode: 'both',
        route: '#/panoramica',
        keywords: 'avvia pausa ciclo aggiorna bot intervallo minuti',
        how: 'Avvia o ferma il ciclo automatico periodico (es. ogni 30 minuti) sui mercati che hanno una simulazione attiva. «Aggiorna ora» forza un ciclo immediato senza attendere il timer.',
        changes: 'Un intervallo più breve (es. 15 min) aggiorna più spesso prezzi live, Radar News, KAIRA AI e proposte; un intervallo più lungo riduce il traffico di rete.',
        sim: 'Ad ogni ciclo scarica i prezzi aggiornati, fa avanzare la simulazione che impara, aggiorna il Radar News & Spike e registra tutto nel Diario.',
        real: 'Esegue tutto ciò che fa in SIMULAZIONE e, al termine del ciclo, ricalcola anche le proposte di riallineamento per i conti reali attivi.',
      },
      {
        name: 'Aggiorna dati (Storico Yahoo Finance)',
        mode: 'both',
        route: '#/impostazioni',
        keywords: 'aggiorna dati yahoo finance storico prezzi cache',
        how: 'Scarica le barre giornaliere rettificate per dividendi e split per tutti i simboli del mercato selezionato e le salva nella cartella locale data/.',
        changes: 'Mantiene fresco lo storico su cui si basano segnali, backtest e Stale Data Guard. Se i dati restano fermi oltre la soglia configurata, i conti reali bloccano nuovi acquisti.',
        sim: 'Aggiorna la base dati locale per backtest, segnali, paper trading e simulazioni.',
        real: 'Fondamentale per la Stale Data Guard: se i dati sono più vecchi del limite (default 5 giorni), AEGIS rifiuta di proporre nuovi ordini reali.',
      },
      {
        name: 'Kill-Switch (Globale e per Conto Reale)',
        mode: 'both',
        route: '#/panoramica',
        keywords: 'kill switch emergenza ferma annulla ordini',
        how: 'Pulsante rosso di emergenza. Il Kill-Switch globale ferma il bot, interrompe i lavori in corso, rimette l’app in SIMULAZIONE e invoca il kill su tutti i conti reali collegati.',
        changes: 'Blocca istantaneamente qualsiasi operatività automatica e annulla tutti gli ordini aperti ancora in attesa sul broker. Le posizioni già comprate restano invariate (non vende al buio).',
        sim: 'Mette in pausa il bot, interrompe eventuali job in esecuzione e registra l’evento nel diario.',
        real: 'Disattiva i conti reali, annulla tutti gli ordini aperti su Alpaca/IBKR/Bitvavo, svuota le proposte pendenti e forza il ritorno globale in SIMULAZIONE.',
      },
    ],
  },
  {
    id: 'apprendimento',
    title: '2. Apprendimento, Simulazioni, Paper Trading e Verifiche',
    summary: 'Come AEGIS studia il mercato sul solo passato, verifica di non barare e genera segnali operativi.',
    items: [
      {
        name: 'Simulazione che impara (aegis simula)',
        mode: 'sim',
        route: '#/simulazioni',
        keywords: 'simula impara apprendimento walk forward errori',
        how: 'Parte da zero senza conoscere il futuro: ogni N mesi studia solo i dati passati disponibili fino a quella data, calibra i parametri migliori e investe nel periodo successivo; poi analizza i propri errori.',
        changes: 'Cambia dinamicamente il portafoglio obiettivo seguito dal bot. Più prove per finestra aumentano la qualità della ricerca ma richiedono più tempo CPU.',
        sim: 'È il cuore simulato di AEGIS: produce la curva del capitale, gli obiettivi e il diario di studio con soldi finti.',
        real: 'Non tocca direttamente i soldi veri, ma il conto reale copia i pesi obiettivo prodotti proprio da questa simulazione (quindi va sempre tenuta attiva).',
      },
      {
        name: 'Paper Trading (parametri congelati)',
        mode: 'sim',
        route: '#/pannello',
        keywords: 'paper trading congelati prova presente',
        how: 'Avvia un conto virtuale nel presente congelando i parametri attuali del file di configurazione, così puoi verificare sul mercato vero di oggi come si comporta giorno dopo giorno.',
        changes: 'I cambi futuri ai parametri in Impostazioni o dopo nuove calibrazioni NON modificano un paper trading già avviato (resta coerente con il suo test).',
        sim: 'Simula acquisti, vendite, costi, slippage e tasse reali su un portafoglio virtuale separato e verificabile.',
        real: 'Non interagisce con i broker reali (per provare le API vere con soldi finti usa Alpaca Paper / IBKR Paper in Impostazioni conti).',
      },
      {
        name: 'Backtest e Verifiche (PSR, MinTRL, Rolling Sharpe, A vs B)',
        mode: 'both',
        route: '#/laboratorio',
        keywords: 'backtest psr mintrl rolling sharpe verifica look ahead',
        how: 'Simula l’intera storia disponibile del mercato applicando costi, slippage e tasse italiane, calcolando metriche istituzionali (PSR, MinTRL 95%, P&L per titolo, Rolling Sharpe 12m) e confronti A vs B.',
        changes: 'Non modifica i parametri salvati finché non li salvi tu; serve a validare se una strategia è statisticamente solida prima di fidarti.',
        sim: 'Ti permette di testare varianti e controllare che `verifica` passi 6/6 (zero look-ahead e zero vantaggio su rumore casuale).',
        real: 'È la tua bussola per decidere su quali mercati e con quali protezioni ha senso attivare un conto reale.',
      },
      {
        name: 'Calibrazione Walk-Forward (calibra)',
        mode: 'sim',
        route: '#/impostazioni',
        keywords: 'calibra walk forward ottimizza parametri esplora nuove',
        how: 'Cerca i parametri ottimali su finestre storiche rolling out-of-sample (senza usare il futuro) e aggiorna i parametri del file `.toml` del mercato scelto.',
        changes: 'Sostituisce stop, pesi, filtri regime e protezioni del mercato selezionato. Con `--esplora-nuove` include anche HRP, cooldown post-stop e StoplossGuard.',
        sim: 'Aggiorna i parametri usati da backtest, segnali e nuove simulazioni.',
        real: 'Indirettamente cambia i segnali futuri solo se riavvii/aggiorni la simulazione che il conto reale copia; il paper trading congelato non cambia.',
      },
      {
        name: 'Segnali, Stime, Analisi Titolo & Tax-Loss Harvesting',
        mode: 'both',
        route: '#/segnali',
        keywords: 'segnali stime analizza minervini buffett vcp tax loss harvesting minusvalenze',
        how: 'Mostra il portafoglio consigliato per la prossima seduta, la Checklist dei Maestri (Minervini Stage 2, Buffett/Munger, VCP), Position Sizing a rischio 1%, trappole (Falling Knife, Euforia) e stime lognormali 68%/95%.',
        changes: 'In Segnali puoi inserire un capitale personalizzato e consultare lo Zainetto Fiscale Advisor (titoli in perdita latente vendibili a fine anno per generare minusvalenze compensabili).',
        sim: 'Strumento informativo e di verifica statistica sui dati di mercato aggiornati.',
        real: 'Ti aiuta a verificare i motivi di ogni acquisto/vendita prima di approvare gli ordini in Impostazioni conti.',
      },
    ],
  },
  {
    id: 'protezioni',
    title: '3. Strategia, Regime di Mercato e Protezioni del Motore',
    summary: 'Tutti i meccanismi quantitativi che regolano esposizione, rotazione dei titoli e taglio delle perdite.',
    items: [
      {
        name: 'Regime di Mercato, Quadro Sinottico & Cross-Check Intermarket',
        mode: 'both',
        route: '#/panoramica',
        keywords: 'regime risk on risk off crisi vix breadth murphy crosscheck',
        how: 'Classifica il mercato in RISK-ON, NEUTRALE, RISK-OFF o CRISI combinando trend dell’indice, ampiezza (breadth sopra SMA200), VIX e divergenze inter-mercato tra Europa, USA e Crypto.',
        changes: 'Al peggiorare del regime, riduce automaticamente l’esposizione azionaria target (`exp_neutral`, `exp_risk_off`, `exp_crisis`), tenendo più liquidità.',
        sim: 'Scala i pesi del portafoglio simulato durante le fasi difensive o di crisi.',
        real: 'Il ridimensionamento dei pesi si riflette direttamente nelle proposte di vendita/riduzione sul conto reale.',
      },
      {
        name: 'Stop Anti-Catastrofe (cat_stop) & Trailing Stop ATR (atr_stop_mult)',
        mode: 'both',
        route: '#/laboratorio',
        keywords: 'stop loss cat_stop atr_stop_mult trailing protezione',
        how: 'cat_stop taglia una posizione se scende oltre una percentuale fissa dal prezzo medio di carico. atr_stop_mult segue il prezzo al rialzo fissando uno stop dinamico a N × ATR14 dal massimo raggiunto.',
        changes: 'Stop più stretti riducono la perdita sul singolo errore ma aumentano il rischio di essere buttati fuori dal rumore normale del mercato.',
        sim: 'Chiude la posizione in simulazione al superamento della soglia di stop.',
        real: 'Quando la simulazione chiude il titolo, il conto reale propone la VENDITA totale di quella posizione.',
      },
      {
        name: 'Blocco Guadagni (lock_trigger / lock_trail) & Trailing Breakeven',
        mode: 'both',
        route: '#/laboratorio',
        keywords: 'lock trigger trail breakeven guadagni profitto',
        how: 'Quando un titolo raggiunge +lock_trigger (es. +15%), attiva un trailing stretto (-lock_trail dal picco). Con breakeven_trigger (>0), dopo +X% sposta lo stop minimo al prezzo di carico (in pari).',
        changes: 'Protegge i profitti già accumulati evitando che un trade molto positivo si trasformi in una perdita.',
        sim: 'Applica le regole di uscita protettiva sulle posizioni simulate.',
        real: 'Genera la proposta di vendita non appena il modello esce dalla posizione.',
      },
      {
        name: 'Crash Guard, Freno Drawdown (dd_brake) & Freno Volatilità (vol_spike_cut)',
        mode: 'both',
        route: '#/laboratorio',
        keywords: 'crash guard dd_brake vol_spike_cut crollo drawdown volatilita',
        how: 'Crash Guard taglia l’esposizione se l’indice crolla rapidamente in 10 sedute; dd_brake dimezza l’esposizione oltre un certo drawdown del portafoglio; vol_spike_cut riduce il rischio se la volatilità a 10g esplode rispetto a 60g.',
        changes: 'Riduce drasticamente i cali nei crolli improvvisi; in cambio può perdere parte del primo rimbalzo finché il mercato non si stabilizza.',
        sim: 'Mostra il banner CRASH GUARD ATTIVO e riduce i pesi target.',
        real: 'Riduce gli acquisti e propone alleggerimenti per proteggere il capitale reale.',
      },
      {
        name: 'Limiti Portafoglio, HRP Blend, Cooldown & StoplossGuard',
        mode: 'both',
        route: '#/laboratorio',
        keywords: 'top_n max_weight max_exposure hrp_blend cooldown stoploss_guard',
        how: 'top_n fissa il numero massimo di titoli, max_weight e max_exposure i tetti di peso/esposizione. hrp_blend (>0) fonde pesi risk-parity gerarchici; stop_cooldown_days e stoploss_guard_n mettono in pausa dopo stop ravvicinati.',
        changes: 'Modifica la concentrazione del portafoglio e la frequenza con cui il bot rientra dopo una serie negativa.',
        sim: 'Determina la ripartizione esatta dei pesi tra i titoli selezionati.',
        real: 'Determina gli importi proporzionali delle proposte di acquisto sul broker.',
      },
    ],
  },
  {
    id: 'conti',
    title: '4. Conti Reali, Broker e Sicurezza degli Ordini',
    summary: 'Tutte le barriere fisiche che impediscono al bot di inviare ordini non voluti o errati sul tuo conto broker.',
    items: [
      {
        name: 'Collegamento Broker & Chiavi API cifrate DPAPI',
        mode: 'real',
        route: '#/conti',
        keywords: 'alpaca trading 212 tradier ibkr interactive brokers bitvavo binance testnet kraken chiavi api dpapi cifrate',
        how: 'Ogni mercato offre più scelte: USA (Alpaca Paper/Live, Trading 212 Demo/Live, Tradier Sandbox/Live, IBKR USA), Europa (Interactive Brokers Gateway, Trading 212 Demo/Live) e Crypto (Bitvavo, Binance Testnet, Binance Spot, Kraken). Le credenziali sono cifrate con Windows DPAPI.',
        changes: 'Senza chiavi/Gateway validi non è possibile leggere il saldo né inviare ordini. Le chiavi non vengono mai incluse nei backup né in git.',
        sim: 'Puoi collegare e testare i conti anche restando in SIMULAZIONE (in lettura), senza rischio di inviare ordini.',
        real: 'Permette di leggere il portafoglio reale, calcolare le differenze rispetto al bot e inviare gli ordini approvati.',
      },
      {
        name: 'Attivazione Conto & Approvazione Manuale Ordini',
        mode: 'real',
        route: '#/conti',
        keywords: 'attiva sei sicuro si no approva rifiuta proposte scadenza 60 minuti ordini',
        how: 'Per i conti con soldi veri è richiesta la conferma esplicita nella finestra «Sei sicuro? Sì / No». Ogni ordine proposto ha una validità di 60 minuti e resta fermo finché non clicchi «Approva e invia i selezionati».',
        changes: 'Se una proposta supera i 60 minuti viene marcata SCADUTA e disabilitata: va rigenerata con «Calcola gli ordini» per avere prezzi aggiornati.',
        sim: 'Il pulsante «Approva e invia» resta disabilitato finché l’interruttore globale è su SIMULAZIONE.',
        real: 'Nessun ordine parte automaticamente: sei sempre tu a selezionare, confermare e inviare gli ordini proposti.',
      },
      {
        name: 'Budget Massimo (controllo cumulativo fail-closed)',
        mode: 'real',
        route: '#/conti',
        keywords: 'budget massimo capitale gestito fail closed',
        how: 'Imposta il tetto massimo di capitale (nella valuta del conto) che AEGIS può gestire su quel mercato. 0 = tutto il conto disponibile.',
        changes: 'AEGIS somma il valore già investito nei titoli dell’universo + i nuovi acquisti: se il conto è oltre budget blocca nuovi acquisti. I titoli fuori universo non vengono mai toccati.',
        sim: 'Non influisce sulle simulazioni locali (che usano il Capitale delle Impostazioni).',
        real: 'Fail-closed: se in fase di approvazione non riesce a leggere il saldo dal broker per verificare il budget, blocca tutti gli acquisti.',
      },
      {
        name: 'Importo Massimo per Ordine & Ordini Massimi al Giorno',
        mode: 'real',
        route: '#/conti',
        keywords: 'maxOrdine maxOrdiniGiorno limite ordini giorno',
        how: 'Con 0 (default) sono illimitati: nessun tetto artificiale sul numero di ordini al giorno o sull’importo del singolo ordine oltre al budget. Puoi comunque inserire un tetto numerico se desideri limitarli manualmente.',
        changes: 'Con 0 il bot può eseguire tutti gli ordini profittevoli permessi dal capitale; se imposti un valore > 0, gli ordini oltre soglia vengono rifiutati al momento dell’invio.',
        sim: 'Non limita i trade del backtest/simulazione.',
        real: 'Qualsiasi ordine che supera i limiti configurati viene rifiutato al momento dell’invio.',
      },
      {
        name: 'Collar Ordine Limit (limitCollarBps) vs Ordini a Mercato',
        mode: 'real',
        route: '#/conti',
        keywords: 'collar limit bps slippage mercato alpaca ibkr bitvavo',
        how: 'Con 0 invia ordini a mercato. Con un valore > 0 (es. 35 bps = ±0,35%) invia ordini Limit calcolati attorno al prezzo live (arrotondati per difetto sulle vendite, convertiti in EUR/nativa su IBKR anche per titoli LSE GBX).',
        changes: 'Protegge dallo slippage improvviso su book sottili, al costo di poter lasciare l’ordine ineseguito se il prezzo scappa oltre il collar.',
        sim: 'Il simulatore usa lo slippage medio impostato in Impostazioni → Costi.',
        real: 'Cambia il tipo di ordine effettivamente inviato alle API di Alpaca, IBKR o Bitvavo.',
      },
      {
        name: 'Guardia Fat-Finger, Anti-Duplicato & Stale Data Guard',
        mode: 'real',
        route: '#/conti',
        keywords: 'fat finger anti duplicato stale data guard prezzo deviazione',
        how: 'Fat-Finger (default ±8%) blocca ordini se il prezzo live diverge troppo dal riferimento modello (sia in proposta sia al momento dell’invio). Anti-duplicato (300s) evita doppi invii identici. Stale Data Guard (5g) blocca proposte con dati storici vecchi.',
        changes: 'Protegge da glitch nei feed prezzi, doppi clic accidentali e decisioni basate su grafici non aggiornati.',
        sim: 'Non applicato alle simulazioni storiche.',
        real: 'Blocca automaticamente la singola proposta anomala segnalandola in rosso in Impostazioni conti.',
      },
      {
        name: 'Circuit Breaker Perdita Giornaliera (maxDailyLossPct)',
        mode: 'real',
        route: '#/conti',
        keywords: 'circuit breaker perdita giornaliera fail closed',
        how: 'Registra l’equity del conto a inizio giornata e blocca tutti i nuovi acquisti (marcati CIRCUIT-BREAKER) se il conto perde oltre -X% nella giornata (default 5%).',
        changes: 'Ferma l’emorragia in giornate di panico estremo; le vendite protettive restano invece consentite.',
        sim: 'Non interviene sulle simulazioni.',
        real: 'Fail-closed: se al momento di approvare un acquisto il broker non risponde per verificare l’equity live, l’acquisto viene bloccato.',
      },
      {
        name: 'Diagnostica Pre-Trading (Self-Test) & Riconciliazione Portafoglio',
        mode: 'real',
        route: '#/conti',
        keywords: 'diagnostica self test riconciliazione drift calendario',
        how: 'Il Self-Test controlla in 1 clic modalità, calendario borsa, freschezza dati, chiavi/Gateway, limiti e notifiche. La Riconciliazione mostra peso obiettivo vs peso reale, Drift L1 totale e disallineamenti.',
        changes: 'Permette di verificare prima di operare che ogni controllo di sicurezza sia verde e quanto il conto reale disti dal portafoglio ideale del bot.',
        sim: 'Puoi eseguire il Self-Test in qualsiasi momento senza inviare ordini.',
        real: 'Consigliato prima di ogni sessione operativa per verificare Gateway IBKR, chiavi e drift.',
      },
    ],
  },
  {
    id: 'ai',
    title: '5. KAIRA AI Mind, Radar News & Spike e Trimestrali',
    summary: 'Intelligenza artificiale locale con ricerca web, monitoraggio live di notizie/spike di prezzo e calendario utili.',
    items: [
      {
        name: 'KAIRA AI Mind (Analisi AI & Ricerca Web)',
        mode: 'both',
        route: '#/panoramica',
        keywords: 'kaira ai mind llm ollama openai web search analisi domanda',
        how: 'Collega AEGIS a KAIRA locale (http://127.0.0.1:8765, con fallback :8766 o server OpenAI-compatibili come Ollama/LM Studio/vLLM). Invia contesto macro, posizioni e news, esegue web_search e produce briefing, stance, confidenza e insight per titolo.',
        changes: 'Puoi attivare l’analisi automatica nel ciclo del bot, cambiare URL/modello/effort/timeout oppure interrogare manualmente un singolo titolo nella vista Analizza un titolo.',
        sim: 'Arricchisce Panoramica, Analizza e Diario (voce KAIRA AI) senza alterare i parametri matematici dei backtest v15.',
        real: 'Se KAIRA segnala stance BEARISH o un VETO BUY invia una notifica e mostra il banner di blocco preventivo prima della tua approvazione ordini.',
      },
      {
        name: 'VETO BUY & Banner AI & Spike Shield',
        mode: 'both',
        route: '#/conti',
        keywords: 'veto buy ai spike shield alert rischio frode',
        how: 'Sia KAIRA AI (su rischi gravi come frodi, indagini SEC, diluizioni, ban export, tagli guidance) sia il Radar News critico possono attivare un VETO su un simbolo (valido per il TTL configurato, default 60 min).',
        changes: 'Evidenzia in rosso i titoli a rischio in Panoramica, negli Avvisi e direttamente sopra la tabella degli ordini da approvare.',
        sim: 'Mostra gli avvisi di rischio negli Avvisi di Panoramica e nel feed notizie.',
        real: 'Nella vista Impostazioni conti accende un banner rosso «VETO KAIRA AI» se una delle tue proposte di acquisto riguarda un titolo sotto veto.',
      },
      {
        name: 'Radar News & Spike di Mercato (Tensione 0–100)',
        mode: 'both',
        route: '#/panoramica',
        keywords: 'radar news spike tensione vix categorie temi sentiment',
        how: 'Analizza i feed RSS finanziari (Google News IT + feed USA), classifica le notizie per categoria (SHOCK, MACRO, UTILI, M&A, RALLY) e tema (Tech/AI, Energia, IPO/Startup) gestendo le negazioni e correla ogni movimento intraday anomalo su titoli, benchmark o VIX.',
        changes: 'Calcola l’Indice di Tensione 0–100. Oltre 50 segnala Allerta Spike e sopra 75 Shock Critico, generando avvisi nel diario e notifiche esterne.',
        sim: 'Mostra tensione, spike correlati e notizie filtrabili in Panoramica.',
        real: 'Avvisa in tempo reale prima dell’approvazione ordini se il mercato o un titolo proposto sta avendo uno spike anomalo.',
      },
      {
        name: 'Earnings Risk Radar & Cambio Ufficiale BCE EUR/USD',
        mode: 'both',
        route: '#/panoramica',
        keywords: 'earnings trimestrali bce cambio eur usd gap',
        how: 'Earnings Risk Radar individua le trimestrali in arrivo entro 30 giorni sulle azioni in portafoglio/universo. Il feed BCE recupera il cambio ufficiale EUR/USD (cache 6h) nella colonna MERCATO LIVE.',
        changes: 'Ti avvisa con anticipo (specie entro ≤7 giorni) del rischio di gap overnight dovuti alla pubblicazione degli utili.',
        sim: 'Mostra le trimestrali imminenti nel Radar e negli Avvisi di Panoramica.',
        real: 'In Impostazioni conti mostra un avviso giallo se stai per approvare un ordine su un titolo con trimestrale entro 7 giorni.',
      },
    ],
  },
  {
    id: 'impostazioni',
    title: '6. Capitale, Costi Broker, Fisco Italiano 2026, Notifiche e Backup',
    summary: 'Parametri contabili reali, tassazione italiana, notifiche Telegram/Discord e salvataggio sicuro dello stato.',
    items: [
      {
        name: 'Capitale Predefinito, Commissioni Broker & Slippage',
        mode: 'both',
        route: '#/impostazioni',
        keywords: 'capitale commissioni slippage costi azioni intere',
        how: 'Imposta per ogni mercato il capitale base delle simulazioni e i costi reali (commissione %, minimo, massimo, slippage in bps). Le azioni europee usano quote intere come i broker tradizionali.',
        changes: 'Cambiare costi e capitale modifica immediatamente i rendimenti netti di backtest, stime sizing e nuove simulazioni/paper.',
        sim: 'Applica questi costi realistici ad ogni acquisto/vendita simulato.',
        real: 'Sul conto reale i costi effettivi sono applicati direttamente dal tuo broker; tenerli allineati qui evita che il bot faccia operazioni antieconomiche.',
      },
      {
        name: 'Fisco Italiano 2026 & Zainetto Fiscale',
        mode: 'both',
        route: '#/impostazioni',
        keywords: 'fisco tasse 26 33 12.5 zainetto minusvalenze dividendi',
        how: 'Simula la tassazione italiana reale: 26% su azioni/ETF/dividendi (con ritenuta estera USA), 33% sulle crypto dal 2026, cesti separati e compensazione minusvalenze nello zainetto per 4 anni (esclusi redditi di capitale degli ETF).',
        changes: 'Disattivando le tasse vedi i rendimenti lordi; lasciandole attive vedi i rendimenti netti reali confrontabili con un investimento italiano in regime dichiarativo.',
        sim: 'Sottrae le tasse reali dal capitale simulato e mostra il riepilogo fiscale per mercato.',
        real: 'Sul conto reale (broker esteri) la dichiarazione fiscale resta a tuo carico con commercialista; AEGIS ti fornisce l’export CSV degli ordini.',
      },
      {
        name: 'Notifiche Esterne (Telegram / Discord / Webhook)',
        mode: 'both',
        route: '#/impostazioni',
        keywords: 'notifiche telegram discord webhook avvisi',
        how: 'Configurabili tramite `notifiche_aegis.json` (ignorato da git) e verificabili con «Test notifiche esterne». Supportano avvisi per proposte, Kill-Switch, Crash Guard, spike Radar, errori, studi e allerte KAIRA AI.',
        changes: 'Permette di ricevere avvisi immediati sullo smartphone senza tenere aperto il browser sul PC.',
        sim: 'Invia notifiche su nuovi studi completati, Crash Guard e spike di mercato.',
        real: 'Invia notifiche critiche appena ci sono nuovi ordini reali da approvare, scatta il Kill-Switch o arriva un’allerta KAIRA AI.',
      },
      {
        name: 'Backup Locale & Avvio Automatico Windows',
        mode: 'both',
        route: '#/impostazioni',
        keywords: 'backup ripristino startup avvio automatico',
        how: 'Crea una copia istantanea nella cartella `backup/` di configurazioni `.toml`, simulazioni, paper trading, stato conti reali e risultati (mantiene gli ultimi 14 backup).',
        changes: 'Le chiavi API cifrate NON vengono copiate nel backup per sicurezza. All’avvio di Windows AEGIS riparte sempre in pausa.',
        sim: 'Salva in sicurezza lo storico delle simulazioni e dei paper trading.',
        real: 'Salva anche lo storico ordini e i limiti dei conti reali (ma per sicurezza al riavvio il bot resta in pausa finché non lo avvii tu).',
      },
    ],
  },
];

export async function mount(root, { signal } = {}) {
  const real = isReal();
  root.append(desc('Guida completa di AEGIS', [
    'Qui trovi la spiegazione di ogni capitolo, pulsante, protezione e opzione di AEGIS: come funziona, cosa cambia quando lo modifichi e cosa fa esattamente in modalità SIMULAZIONE rispetto alla modalità REALE.',
    real
      ? 'Stato attuale dell’app: sei in modalità REALE (gli ordini approvati nei conti attivi partono davvero). Usa la ricerca qui sotto per verificare qualsiasi limite o protezione.'
      : 'Stato attuale dell’app: sei in modalità SIMULAZIONE (nessun ordine reale può partire). È l’ambiente ideale per studiare le funzioni prima di passare al conto paper o reale.',
  ]));

  const searchIn = textInput({
    type: 'search',
    placeholder: 'Cerca nella guida (es. stop, KAIRA, budget, Alpaca, tasse, kill-switch, simulazione)...',
    attrs: { 'aria-label': 'Cerca nella guida' },
  });
  searchIn.className = 'guide-search';
  const clearBtn = btn('Pulisci', () => { searchIn.value = ''; paint(); searchIn.focus(); }, 'btn-ghost');
  const countEl = h('span', { class: 'hint guide-count' });

  let modeFilter = 'all';
  const MODES = [['all', 'Tutte'], ['sim', 'Solo SIMULAZIONE'], ['real', 'Solo REALE'], ['both', 'Entrambe']];
  const modeChips = h('div', { class: 'chip-row' });

  const tocBox = h('div', { class: 'guide-toc' });
  const listBox = h('div', { class: 'guide-list' });
  const openState = new Map(CHAPTERS.map((ch, idx) => [ch.id, idx === 0]));

  const expandAll = (open) => {
    for (const ch of CHAPTERS) openState.set(ch.id, open);
    for (const d of listBox.querySelectorAll('details.guide-chapter')) d.open = open;
  };

  const toolbar = h('section', { class: 'card guide-toolbar' },
    h('div', { class: 'guide-search-row' },
      searchIn,
      clearBtn,
      btn('Espandi tutto', () => expandAll(true), 'btn-ghost'),
      btn('Comprimi tutto', () => expandAll(false), 'btn-ghost')),
    h('div', { class: 'guide-filter-row' }, modeChips, countEl),
    tocBox);

  function renderModeChips() {
    modeChips.replaceChildren(...MODES.map(([id, lab]) => h('button', {
      class: `chip ${modeFilter === id ? (id === 'sim' ? 'warn' : id === 'real' ? 'loss' : 'gain') : ''}`.trim(),
      attrs: { type: 'button' },
      text: lab,
      on: { click: () => { modeFilter = id; renderModeChips(); paint(); } },
    })));
  }

  function renderToc() {
    tocBox.replaceChildren(
      h('span', { class: 'hint', text: 'Capitoli:' }),
      ...CHAPTERS.map(ch => h('button', {
        class: 'chip',
        attrs: { type: 'button' },
        text: ch.title.split('.')[0] + '. ' + ch.title.split('. ')[1].split(',')[0],
        on: {
          click: () => {
            openState.set(ch.id, true);
            const det = document.getElementById(`guide-ch-${ch.id}`);
            if (det) {
              det.open = true;
              det.scrollIntoView({ behavior: 'smooth', block: 'start' });
            }
          },
        },
      })),
    );
  }

  function itemNode(it) {
    const modeLabel = it.mode === 'sim' ? 'SOLO SIMULAZIONE' : it.mode === 'real' ? 'SOLO REALE' : 'SIMULAZIONE + REALE';
    const modeCls = it.mode === 'sim' ? 'pill-paper' : it.mode === 'real' ? 'pill-live' : 'pill-run';
    return h('article', { class: 'guide-item' },
      h('div', { class: 'guide-item-head' },
        h('h3', { text: it.name }),
        h('div', { class: 'guide-item-actions' },
          h('span', { class: `pill ${modeCls}`, text: modeLabel }),
          it.route ? h('a', { class: 'btn btn-ghost', attrs: { href: it.route }, text: 'Apri vista →' }) : null)),
      h('p', { class: 'guide-how', text: it.how }),
      h('div', { class: 'guide-change' },
        h('strong', { text: 'Cosa può cambiare: ' }),
        it.changes),
      h('div', { class: 'guide-split' },
        h('div', { class: 'guide-box guide-box-sim' },
          h('div', { class: 'guide-box-title', text: 'In SIMULAZIONE' }),
          h('p', { text: it.sim })),
        h('div', { class: 'guide-box guide-box-live' },
          h('div', { class: 'guide-box-title', text: 'In REALE' }),
          h('p', { text: it.real }))));
  }

  function paint() {
    const q = norm(searchIn.value.trim());
    const terms = q ? q.split(/\s+/).filter(Boolean) : [];
    let shownItems = 0;
    let shownChapters = 0;
    const nodes = [];

    for (const ch of CHAPTERS) {
      const chText = norm(`${ch.title} ${ch.summary}`);
      const matched = ch.items.filter(it => {
        if (modeFilter !== 'all' && it.mode !== modeFilter) return false;
        if (!terms.length) return true;
        const hay = `${chText} ${norm(it.name)} ${norm(it.keywords)} ${norm(it.how)} ${norm(it.changes)} ${norm(it.sim)} ${norm(it.real)}`;
        return terms.every(t => hay.includes(t));
      });
      if (!matched.length) continue;
      shownChapters++;
      shownItems += matched.length;
      const det = h('details', {
        class: 'card guide-chapter',
        attrs: { id: `guide-ch-${ch.id}`, open: terms.length ? true : Boolean(openState.get(ch.id)) },
        on: { toggle: e => { if (!terms.length) openState.set(ch.id, e.currentTarget.open); } },
      },
      h('summary', null,
        h('span', { class: 'guide-ch-title', text: ch.title }),
        h('span', { class: 'pill', text: `${matched.length} ${matched.length === 1 ? 'voce' : 'voci'}` })),
      h('p', { class: 'guide-chapter-desc', text: ch.summary }),
      h('div', { class: 'guide-items' }, matched.map(itemNode)));
      nodes.push(det);
    }

    countEl.textContent = shownItems
      ? `Mostrate ${shownItems} voci in ${shownChapters} ${shownChapters === 1 ? 'capitolo' : 'capitoli'}`
      : 'Nessuna voce trovata';

    if (!nodes.length) {
      listBox.replaceChildren(h('div', { class: 'card big-empty' },
        h('h2', { text: 'Nessun risultato trovato nella guida' }),
        h('p', { text: 'Prova a cercare un altro termine (es. stop, KAIRA, Alpaca, budget, tasse, simulazione) oppure azzera i filtri.' }),
        btn('Mostra tutta la guida', () => { searchIn.value = ''; modeFilter = 'all'; renderModeChips(); paint(); }, 'btn-primary')));
      return;
    }
    listBox.replaceChildren(...nodes);
  }

  // ---- riferimento CLI opzionale in fondo ----
  const cliPre = h('pre', { class: 'console', text: 'Caricamento riferimento comandi…' });
  const cliCard = card('Riferimento rapido riga di comando (CLI)', { actions: [icon('help-circle', 16)] });
  const cliDet = h('details', { class: 'journal-details' },
    h('summary', { text: 'Mostra tutti i comandi e flag di aegis.exe (CLI)' }),
    cliPre);
  cliCard.body.append(cliDet);
  get('/api/guida', { quiet: true, signal }).then(r => {
    cliPre.textContent = r?.testo?.trim() ?? 'Guida CLI non disponibile.';
  }).catch(() => { cliPre.textContent = 'Guida CLI non disponibile.'; });

  searchIn.addEventListener('input', paint);
  renderModeChips();
  renderToc();
  paint();

  root.append(toolbar, listBox, cliCard.el);
}

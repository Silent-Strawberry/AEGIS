# AEGIS

AEGIS è un bot quantitativo per azioni ed ETF scritto in **Rust**. Nasce dalla fusione, con riscrittura completa, dei due bot presenti in `FILE BOT`:

- **aegis-trader** (Python): da qui vengono il regime di mercato (SPY/VIX/breadth), il ranking momentum multi-fattore, il "Kelly bayesiano" e il Monte Carlo;
- **BotMercati** (C#): da qui vengono il modello di esecuzione corretto (segnale alla chiusura, esecuzione all'apertura successiva, stop sul minimo), la fiscalità italiana con zainetto, la strategia TrendATR e lo stimatore statistico dei prezzi.

> **AVVERTENZA.** AEGIS è uno strumento di analisi statistica, non consulenza finanziaria. I rendimenti simulati non garantiscono quelli futuri. Prima di usare denaro reale, fai almeno qualche mese di `paper trading`.

---

## Avvio rapido

**Con l'interfaccia grafica (consigliato).** Il collegamento **AEGIS** sul desktop apre `app\AEGIS.Desktop.exe`: una finestra con la stessa grafica di BotMercati (tema scuro, barra laterale, schede, grafici) che avvia da sola il motore di AEGIS e lo chiude quando la chiudi.
Ogni pagina si apre con un riquadro che spiega a cosa serve e come leggerla.
- **Panoramica** (come la dashboard di aegis-trader): **Avvia bot / Metti in pausa / Aggiorna ora / Kill-Switch**, stato e prossimo ciclo, **avvisi** (crash guard, regime, dati vecchi, bot in pausa, errori, grandi movimenti, posizioni in forte perdita, proposte reali in attesa), **notizie in tempo reale** (Google News, Wall Street, Piazza Affari e borse europee, crypto), indicatori, curva del capitale, posizioni con prezzi in diretta e il **diario del mercato** con tutte le azioni del bot (filtri per tipo, date e simbolo, dettagli, esportazione CSV).
- **Grafici**: ogni grafico ha i pulsanti **LIVE / D / W / M / Y**. LIVE mostra l'ultima seduta a barre di 5 minuti con i prezzi in diretta (aggiornata ogni minuto, bot e indice partono dal valore della chiusura precedente); D, W, M e Y mostrano un punto per giorno, settimana, mese o anno. La scelta resta memorizzata per ogni grafico.
- **Azioni USA ed Europa**: solo i mercati azionari (in alto si sceglie solo tra USA ed EUROPA; nella pagina Crypto solo CRYPTO), con regime, conto del bot contro l'indice, posizioni live e ordini del modello per la prossima apertura. **Crypto**: pagina a parte con indice Fear & Greed, quotazioni dell'universo, conto del bot e stime.
- **Impostazioni simulazioni** (visibile solo in modalità SIMULAZIONE): avvia o riavvia la simulazione che impara per ogni mercato, bot automatico (mercati e intervallo), **cosa ha imparato**, **gli sbagli che fa** e **posizioni attuali di mercato** con i prezzi live.
- **Impostazioni conti**: collega i conti veri divisi per mercato (**Alpaca** per le azioni USA, **Interactive Brokers** per le azioni europee, **Bitvavo** per le crypto), con le spiegazioni passo per passo, il **budget e i limiti di rischio** (massimo per ordine, ordini al giorno), lo stato del conto, le proposte da approvare e lo storico.
- **Paper trading** con la lista **Voci** (ordini e operazioni con filtri ed esportazione, come il Diario di BotMercati), **Segnali e stime** (le Stime di BotMercati: semaforo, trend, momentum, fasce di prezzo a 1 settimana e 1 mese), **Analizza un titolo**, **Backtest e verifiche** (backtest con date, capitale e **impostazioni del test**: strategia, protezioni, costi, tasse ed ensemble modificabili solo per quel test, senza toccare il bot; indicatori, curva, rendimenti annui, operazioni esportabili, **storico dei backtest**, Monte Carlo, qualità del modello, test automatici) e **Impostazioni** (capitale e costi, fisco, limiti di rischio, riepilogo fiscale, dati, calibrazione, sicurezza, avvio automatico, **backup**, informazioni e guida).
- In alto: lo switch **SIMULAZIONE / REALE** (con la scritta in trasparenza sullo sfondo; in simulazione l'interfaccia è **arancio**, in reale **viola**), cambio mercato **USA / CRYPTO / EUROPA**, regime di mercato, **Aggiorna dati**, il pannello **Attività** con i comandi in corso e il tasto **MERCATO**, che apre o chiude in ogni pagina la colonna del **mercato live** (indici, cambi, oro, VIX, posizioni del bot per mercato, Fear & Greed; si aggiorna ogni 30 secondi).
- **Modalità.** In SIMULAZIONE il bot non prepara mai ordini veri. Solo in REALE (si passa con una conferma) il bot, dopo ogni ciclo, prepara le proposte per i conti collegati e attivi, e solo in REALE si possono inviare. La scelta resta in `aegis_modo.json` ed è scritta nel diario.

I comandi lunghi girano in background come processi separati: puoi cambiare vista mentre finiscono e fermarli con **Interrompi**. Il motore ascolta solo su `127.0.0.1` (porta 8791), quindi non è raggiungibile da altri computer. Senza il Runtime WebView2 (già presente in Windows 10/11 aggiornati) l'interfaccia si apre nel browser predefinito. In alternativa: `aegis server --apri`.

Per ricompilare la finestra serve il .NET 8 SDK: `dotnet publish desktop -c Release -o app`.

### Conto reale (Alpaca, Interactive Brokers e Bitvavo)

1. **Chiavi API.** Le crei nel sito del broker (permessi di lettura e trading, **mai di prelievo**) e le incolli nella pagina Impostazioni conti. Restano solo su questo PC, in `%LOCALAPPDATA%\AEGIS\chiavi.bin`, cifrate con la protezione dati di Windows (DPAPI) legata al tuo utente; non finiscono mai nel repo né nei file di AEGIS.
2. **Conto e budget.** USA → Alpaca (prima il **conto di prova**, poi quello reale); Europa → Interactive Brokers; Crypto → Bitvavo. Il budget massimo limita il capitale che il bot può usare; puoi fissare anche un **massimo per ordine** e un **numero massimo di ordini al giorno** (gli ordini oltre i limiti sono rifiutati); i titoli del conto che non fanno parte dell'universo di AEGIS **non vengono mai toccati**.
3. **Modalità reale.** Serve lo switch in alto su REALE; poi ogni conto va attivato a mano; per i conti con soldi veri devi scrivere **ATTIVA**. Cambiando conto si disattiva da sola.
4. **Ordini da approvare.** Dopo ogni ciclo del bot (o con *Calcola gli ordini*) AEGIS confronta il conto vero con il portafoglio obiettivo del bot che impara e propone gli ordini: prima le vendite, poi gli acquisti, ignorando le differenze sotto l'1% del capitale. Selezioni quelli che vuoi e confermi: solo allora partono, a mercato (acquisti per importo, anche frazionari; vendite per quantità). Esiti e dettagli restano nello storico e nel registro eventi.
5. **Kill-Switch.** Disattiva la modalità reale, annulla tutti gli ordini aperti presso il broker e cancella le proposte; il kill-switch del bot fa lo stesso su tutti i conti attivi.

**Interactive Brokers (azioni europee).** Non usa chiavi API: si avvia il **Client Portal Gateway** ufficiale di IBKR (serve Java: `bin\run.bat root\conf.yaml`), si accede su `https://localhost:5000` e AEGIS gli parla in locale. Con il nome utente del conto **paper** si prova senza soldi veri (il conto appare come `DU…`). Il certificato autofirmato del Gateway è accettato **solo** se il server è questo PC. AEGIS cerca il contratto giusto per ogni borsa (Borsa Italiana, Xetra, Euronext Parigi/Amsterdam/Bruxelles, Madrid, Svizzera…) e lo ricorda in `ibkr_conid.json`. Gli ordini sono in **azioni intere** e solo sopra i 100 € (per le commissioni minime); prezzi e posizioni in franchi o sterline sono convertiti in euro; gli avvisi di conferma di IBKR vengono accettati perché l'ordine l'hai già approvato in AEGIS, e restano nello storico. Il bot tiene viva la sessione del Gateway; se scade, ripeti l'accesso. Se il Gateway è spento AEGIS se ne accorge in meno di un secondo e la pagina Impostazioni conti → Europa lo dice, mentre budget, limiti e proposte restano utilizzabili.

**Sicurezza.** Il motore ascolta solo su 127.0.0.1 e accetta comandi solo con il codice segreto della sessione scritto nella pagina di AEGIS: una pagina web di un altro sito aperta nel browser non può inviare ordini. Le richieste con un host diverso da 127.0.0.1/localhost sono rifiutate.

**Cosa è stato verificato e cosa no.** Sono verificati con test automatici: il calcolo degli ordini (universo, budget, uscite totali, ordine vendite/acquisti, prezzi mancanti), la firma HMAC-SHA256 di Bitvavo (vettore di prova standard), la conversione dei simboli, i blocchi (ATTIVA, modalità disattivata, codice di sessione, host). Il percorso Interactive Brokers è stato provato contro un **finto Gateway** locale (certificato autofirmato, login mancante, lettura del conto con titoli in euro e dollari, calcolo degli ordini, conferma degli avvisi, kill-switch). **Non è stato possibile provare ordini veri**: il primo collaudo va fatto da te sui **conti paper** di Alpaca e di Interactive Brokers, che non usano soldi veri.

### Il bot che impara (simulazione)

`aegis simula [--da AAAA-MM-GG] [--capitale X] [--mesi 24] [--prove 2000]` crea un conto simulato che avanza nel tempo:
1. alla prima data studia il mercato usando solo il passato (la stessa ricerca dei parametri di `calibra`, con l'ensemble);
2. investe con quello che ha imparato, giorno per giorno, con costi, tasse e zainetto;
3. ogni `--mesi` mesi ristudia il mercato, sempre solo sul passato, e cambia strategia se ha imparato qualcosa di meglio, **senza vendere tutto**;
4. alla fine studia i propri errori: periodi in cui ha reso meno dell'indice, quante previsioni di rialzo del modello si sono avverate, il calo peggiore, le operazioni peggiori e migliori, e cosa ha cambiato a ogni studio.

Lo stato (le date e i parametri imparati) resta in `simulazione_<mercato>.json`: con `aegis simula --continua`, che il bot esegue da solo a ogni ciclo, il conto avanza sui dati nuovi e ristudia il mercato quando un periodo finisce. È una simulazione onesta "in avanti": a nessuna data usa informazioni del futuro.

**Con il menu testuale.** Fai doppio clic su `aegis.exe`. Si apre una finestra con un menu numerato (con `I` apri anche l'interfaccia grafica):
- `1` segnali, `2` paper trading, `3` analisi di un titolo;
- `4` backtest, `5` Monte Carlo, `6` qualità del modello, `7` verifica automatica;
- `8` aggiorna i dati, `9` nuovo paper trading, `10` calibrazione.

Con `M` passi da un mercato all'altro (USA / Crypto / Europa, cioè `aegis.toml` / `aegis_crypto.toml` / `aegis_europa.toml`). Con `C` scrivi un comando libero. Un errore non chiude la finestra.

**Da PowerShell, dentro la cartella AEGIS:**

```powershell
.\aegis.exe aggiorna
```
```powershell
.\aegis.exe segnali --capitale 10000
```
```powershell
.\aegis.exe analizza AAPL
```

Per l'universo **Italia + Europa in euro** aggiungi `--config aegis_europa.toml` a ogni comando:

```powershell
.\aegis.exe aggiorna --config aegis_europa.toml
```
```powershell
.\aegis.exe segnali --config aegis_europa.toml --capitale 10000
```

Per ricompilare dal sorgente: `cargo build --release` (l'eseguibile finisce in `target\release\aegis.exe`).

## Comandi

| Comando | Cosa fa |
|---|---|
| `aggiorna` | Scarica e aggiorna lo storico giornaliero da Yahoo Finance, con cache CSV in `data/`. I prezzi sono rettificati per dividendi e split. |
| `segnali [--capitale X]` | Portafoglio **reale del modello** (lo stesso stato del backtest: posizioni, stop, guadagni latenti, conferme) riscalato sul tuo capitale, ordini per la prossima apertura, gruppi/settori con il loro tetto e protezioni attive. Accetta importi all'italiana (`10.000`). |
| `analizza <TITOLO>` | Analisi completa di un titolo. Vedi il dettaglio sotto. |
| `backtest [--da] [--a] [--capitale]` | Simulazione storica con costi e tasse italiane. Include lo **studio degli errori**: i cali peggiori, con date, confronto con il benchmark e titoli in portafoglio all'inizio del calo. Salva i CSV in `risultati/`. |
| `calibra [--prove N] [--dd 0.40] [--consistenza 0] [--anni-training 6] [--ensemble 10] [--seme 1]` | Calibrazione walk-forward dei parametri. Salva nel file di configurazione usato e scrive il report (`RISULTATI.md` per `aegis.toml`, `RISULTATI_europa.md` per `aegis_europa.toml`). |
| `modello` | Qualità out-of-sample del modello probabilistico (AUC, Brier, IC, calibrazione). |
| `montecarlo [--anni N] [--percorsi N]` | Distribuzione dei risultati possibili (block bootstrap), costruita sui rendimenti **fuori campione** dell'ultima calibrazione. |
| `paper avvia [--capitale X] [--da DATA]` / `paper stato` | Paper trading. |
| `verifica` | Test automatici su mercati sintetici. |

Opzioni globali: `--config file.toml` e `--offline` (usa solo la cache).

`analizza` mostra:
- trend e momentum;
- volatilità EWMA, VaR e CVaR;
- P(su) e P(batte la mediana);
- drift stimato e Kelly;
- intervalli di prezzo previsti a 1 settimana, 1 mese, 3 mesi e 1 anno;
- probabilità di toccare prima il target o lo stop (formula di barriera del moto browniano con drift);
- statistiche storiche condizionate allo stato attuale.

`paper` non tiene uno stato fragile: ad ogni `stato` rigioca la simulazione dal giorno di inizio con lo **stesso identico motore** del backtest, usando i parametri congelati in `paper.json` (con `aegis_europa.toml` il file è `paper_aegis_europa.json`: i due paper trading restano separati). Mostra posizioni, P&L, tasse, zainetto e gli **ordini da eseguire alla prossima apertura**. Lancialo dopo la chiusura dei mercati (dopo le 22:20 ora italiana per gli USA).

---

## Come ragiona AEGIS

### 1. Dati

Yahoo Finance, chart API v8. Prezzi OHLC rettificati con `adjclose`, quindi i rendimenti sono total return e includono i dividendi. La barra della seduta in corso viene scartata finché il mercato non ha chiuso da 20 minuti.

**Conversione valutaria.** Con `base_currency = "EUR"` tutti i prezzi vengono convertiti in euro con i cambi storici giornalieri di Yahoo (`EURUSD=X`, `EURCHF=X`, …). Rendimenti, momentum, volatilità e tasse riflettono così l'esperienza reale di un investitore in euro, compreso il rischio di cambio.
- La valuta di ogni titolo è dedotta dal suffisso: `.MI .PA .DE .AS .MC …` → EUR, `.SW` → CHF, `.L` → pence GBP, nessun suffisso → USD.
- Si può forzare per singolo simbolo in `[universe.currencies]`.
- Le sedute senza un cambio disponibile (più vecchio di 10 giorni) vengono scartate. Il VIX non viene convertito.

### 2. Feature

Ci sono 17 feature causali per titolo: il valore al giorno *t* usa solo dati fino a *t*.
- **Momentum**: 12-1 mesi, 6 mesi, 3 mesi, 1 mese, 1 settimana.
- **Trend**: distanza dalla SMA200; R² del trend log-lineare su 126 giorni; efficiency ratio di Kaufman.
- **Altri**: RSI, z-score, drawdown dal massimo a 52 settimane, volume relativo, MACD, EMA20/50, ATR%, volatilità a 60 giorni.

Ogni feature è trasformata in z-score cross-sezionale.

### 3. Regime di mercato

**Regime composito** (da aegis-trader). Combina:
- SPY rispetto alla SMA200 e EMA20 rispetto a EMA50;
- volatilità realizzata;
- VIX;
- breadth (quota di titoli sopra la EMA50).

Gli stati sono RISK-ON, NEUTRALE, RISK-OFF e CRISI, ciascuno con la propria esposizione massima.

**Regime lento**: SPY sopra o sotto la SMA200, con un'isteresi dell'1%. Dà meno falsi segnali. Il calibratore sceglie quale dei due regimi usare.

### 4. Modello probabilistico

Il modello è addestrato **online in walk-forward**: al giorno *t* impara solo dagli esempi il cui esito era già noto a *t*. Ogni probabilità è quindi out-of-sample.

- **P(rel)**: probabilità di battere la mediana dell'universo nei prossimi 63 giorni. È una regressione logistica (AdaGrad, L2) sulle feature.
  - IC medio +0,05 (t-stat 2,4); il quintile migliore batte il peggiore di circa 3% a trimestre.
  - Il livello di volatilità è escluso dagli input, per non imparare l'artefatto "più volatile = meglio" tipico degli universi scelti a posteriori.
- **P(su)**: probabilità di rendimento positivo. È uno stimatore Beta-binomiale delle frequenze per 48 stati: trend × momentum × regime × terzile di volatilità.
  - Ha shrinkage bayesiano e memoria esponenziale di circa 10 anni.
  - La logistica usata in precedenza per P(su) aveva AUC 0,49 ed è stata scartata.
  - **Limite onesto:** a 63 giorni la direzione di un singolo titolo è quasi imprevedibile. Lo "stato" mostra anzi un leggero effetto di inversione (AUC sotto 0,5). Per questo lo shrinkage è forte (prior 5000) e P(su) resta vicino alla frequenza storica dei rialzi (circa 60%). P(su) serve per le analisi e per il drift stimato, **non** per le decisioni di trading, che usano P(rel).

### 5. Selezione con verifica incrociata

Lo score è una combinazione pesata di:
- momentum 12-1, 6 e 3 mesi;
- reversal a 1 mese;
- qualità del trend;
- bassa volatilità;
- modello P(rel).

La selezione aggiunge:
- **Verifica incrociata.** Per aprire una **nuova** posizione servono almeno *k* conferme indipendenti su 7: trend lungo (sopra SMA200), momentum 6 mesi positivo, forza relativa a 3 mesi contro il benchmark, modello P(rel) > 50%, EMA20 > EMA50, MACD positivo, trend "pulito" (efficiency ratio ≥ 0,25). Lo score somma i fattori in modo compensativo; le conferme invece richiedono che siano d'accordo.
- **Filtro trend** opzionale (prezzo sopra la SMA200).
- **Isteresi** sui titoli già posseduti, che riduce il turnover.
- **Tenuta fiscalmente consapevole.** Un titolo in forte guadagno latente viene tenuto più a lungo, perché venderlo farebbe pagare subito il 26%.

### 6. Pesi, convinzione e concentrazione

- **Pesi** proporzionali a `exp(score) / volatilità^k`, con un tetto per titolo, un target di volatilità del portafoglio e l'esposizione consentita dal regime.
- **Convinzione.** Più conferme indipendenti significano una posizione più grande.
- **Scalare i guadagni (pyramiding).** I titoli già in forte guadagno e ancora selezionati ricevono più capitale.
- **Curva dei profitti.** Se l'equity della strategia scende sotto la sua media mobile, l'esposizione si riduce subito; risale al ribilanciamento successivo.
- **Dual momentum della strategia.** AEGIS confronta il proprio rendimento con quello dell'indice sugli ultimi 3, 6 o 12 mesi. Se la selezione dei titoli sta rendendo meno dell'indice, sposta parte del capitale sull'indice, perché le fasi in cui il momentum sui singoli titoli non funziona durano mesi. Riprende il capitale quando la selezione torna avanti.
- **Gruppi e settori con tetto dinamico.** Ogni titolo viene assegnato all'ETF settoriale con cui si muove di più negli ultimi 120 giorni (XLK, XLF, XLE…); senza ETF settoriali, come in Europa, si usa la correlazione a coppie. Ogni gruppo ha un tetto che **si adatta al mercato**: sale se il gruppo ha più slancio del resto dell'universo e se il clima generale (trend, VIX, ampiezza) è positivo, scende nel caso opposto. Quando un gruppo è pieno entrano i migliori titoli di altri gruppi.
  - Questa logica nasce dallo studio degli errori: tutti i cali peggiori degli USA (2004, 2006, 2018, 2024–25, 2026) avevano il portafoglio concentrato nella tecnologia.
  - Per l'Europa ho provato anche gli ETF settoriali STOXX 600: fuori campione rendevano meno del raggruppamento a coppie (10,3% contro 11,6% in media), quindi `aegis_europa.toml` usa `sectors = []`. Negli USA con e senza settori il risultato è pari entro il rumore; i settori restano perché limitano la concentrazione nel tech.
- **Opzionali**: una quota "core" fissa nell'indice, il riempimento con l'indice della parte non assegnata, beni rifugio (Bund, titoli di Stato, oro) per la quota non investita.

### 7. Protezione del portafoglio

| Protezione | Come funziona |
|---|---|
| **Crash guard** (sempre attivo) | Se il benchmark perde il 12% in 10 sedute l'esposizione scende al 20% **subito**, senza aspettare il ribilanciamento; si rientra appena il rendimento a 10 sedute torna positivo. È una regola fissa, non calibrata: in Europa il training non contiene crolli prima del 2020, quindi il calibratore non potrebbe valutarla e la spegnerebbe. Nel 2020 ha portato il drawdown europeo da -36% a -16%, con un rendimento perfino migliore grazie al rientro rapido. |
| **Regime di mercato** | Esposizione ridotta in fase RISK-OFF o CRISI (regime composito o lento). |
| **Stop anti-catastrofe** | Vende se il titolo scende di una certa percentuale (12–45%) sotto il prezzo medio di carico. |
| **Blocco guadagni** | Dopo un forte rialzo si attiva un trailing largo dal massimo, che protegge il profitto. |
| **Freno sul drawdown** | Oltre una soglia di perdita dal massimo l'esposizione si dimezza, con controllo anche giornaliero. |
| **Target di volatilità** | L'esposizione cala quando la volatilità stimata del portafoglio sale. |

Il trigger del crash guard sul VIX è stato scartato. Nei test dava troppi falsi allarmi (2011, 2015, 2018, 2022) e costava circa 3 punti di rendimento annuo.

### 8. Entrata rapida su breakout

Tra un ribilanciamento e l'altro AEGIS controlla ogni giorno i titoli che **rompono i massimi a 20 o 55 sedute con volume in aumento**, hanno uno score almeno pari all'ultimo titolo selezionato e almeno 4 conferme su 7. Li compra subito, senza aspettare il ribilanciamento, con una quota fissa e un numero massimo di entrate. La liquidità viene dalla cassa o, se manca, dalla quota nell'indice. Non entra mai durante un crollo.

### 9. Ensemble

Il portafoglio è la **media dei portafogli di 10 set di parametri** calibrati. Le quote sotto il 3% vengono consolidate. Rispetto a un singolo "ottimo", l'ensemble riduce molto la varianza dovuta alla scelta dei parametri.

### 10. Esecuzione simulata

- Ordini decisi alla chiusura ed eseguiti all'**apertura successiva**, con slippage.
- Stop controllati sul **minimo** del giorno; in caso di gap ribassista l'esecuzione avviene all'apertura. Un titolo uscito per stop non viene ricomprato il giorno dopo.
- Azioni intere. Commissioni 0,19% con minimo 1,5 € e massimo 18 €.
- **Tasse italiane**:
  - 26% sulle plusvalenze, con zainetto delle minusvalenze per 4 anni;
  - le plusvalenze da ETF non sono compensabili con lo zainetto;
  - **26% sui dividendi**, ricavati dal rapporto `adjclose/close` di Yahoo. Il dividendo lordo reinvestito entra nel costo fiscale, così non viene tassato una seconda volta alla vendita.
- Un titolo che oggi non ha quotazione (festività locale, dato mancante) non viene venduto per "assenza".

### 11. Calibrazione

- **Ricerca casuale parallela** su circa 40 parametri, con verifica di robustezza sui parametri "vicini".
- **Bagging dell'universo.** I candidati migliori vengono rivalutati su 3 sotto-universi casuali, ciascuno con il 70% dei titoli. Vincono i parametri che funzionano su molti titoli, non grazie a pochi titoli fortunati.
- **Walk-forward onesto.**
  - Per ogni biennio di test i parametri sono scelti solo con i dati precedenti.
  - I parametri già salvati e i default **non** entrano tra i candidati del walk-forward, perché sarebbero stati scelti guardando anche il futuro.
  - A fine di ogni finestra AEGIS viene **liquidato**, pagando tasse sulle plusvalenze latenti e costi d'uscita.
  - Il benchmark è un compra-e-tieni continuo, tassato una sola volta alla fine. Il confronto è quindi prudente per AEGIS.
- **Durata**: circa 1–2 minuti per configurazione con 2000 prove per finestra.

---

## Risultati (dati fino al 30/11/2026, capitale 10.000)

Tutti i numeri sono **fuori campione (walk-forward)** e al netto di commissioni, tasse sulle plusvalenze, tasse sui dividendi e tasse sulle plusvalenze latenti a fine di ogni finestra di test. Il benchmark è un compra-e-tieni continuo, tassato una volta alla fine. Ogni configurazione è stata calibrata con 2 semi diversi: i due valori indicano quanto il risultato dipende dal caso.

### Europa e Italia in euro (`aegis_europa.toml`): la configurazione consigliata

Walk-forward 2013–2026, 7 finestre di 2 anni (versione v15: ensemble di 5 set di parametri, scelto con 5 semi, vedi sotto):

| | AEGIS | STOXX Europe 600 (EXSA.DE) |
|---|---|---|
| Rendimento annuo (seme 1 / seme 2) | **+11,0% / +10,6%** (media di 5 semi 11,1%, minimo 10,1%) | +8,2% lordo / **+7,1% netto tasse** |
| Sharpe | 0,70 / 0,69 | 0,57 |
| Max drawdown | **-29% / -25%** | -36% |

Il dettaglio per finestra è in `RISULTATI_europa.md`. Circa 1–2 punti dipendono dalla soglia del crash guard, scelta conoscendo i crolli passati: la **stima prudente è circa +9% l'anno** (+8,7% con il crash guard scelto anch'esso fuori campione) (vedi "Due limiti segnalati dalla revisione").

**Controllo anti-survivorship.** Ho tolto i 6 titoli con il rendimento totale più alto 2009–2026, scelti in modo oggettivo dai dati: ASML +6.807%, Rheinmetall +3.284%, Recordati, Airbus, Hermès, Allianz. AEGIS fa ancora **+8,1% / +9,7%** (media di 5 semi 9,3%) contro +7,1% netto del benchmark, con drawdown -28% / -28% contro -36%.

**Lettura.** In Europa il vantaggio regge ai controlli, a circa +1,0–4,0 punti l'anno sul benchmark netto, con drawdown inferiore di 6–11 punti. Il momentum europeo è storicamente più forte, il benchmark è più debole e l'universo contiene veri disastri (Monte Paschi -100%, Saipem -89%), quindi il survivorship bias pesa meno. **Rischio a confronto con il mercato** (Monte Carlo sui rendimenti fuori campione, 5000 percorsi):

| | AEGIS | STOXX Europe 600 |
|---|---|---|
| Probabilità di perdita su 1 anno | 24,6% | 26,6% |
| Probabilità di perdita su 3 anni | 14,2% | 16,7% |
| Rendimento mediano annuo | +11,7% | +9,2% |
| Calo massimo nel peggior 5% dei casi | -27,8% | -31,3% |
| Probabilità di un calo oltre il 35% | 0,8% | 3,6% |

La probabilità di chiudere un anno in perdita (circa 1 su 4) è una proprietà delle azioni: il mercato stesso ce l'ha uguale. AEGIS ha code di rischio più leggere e rende di più.

**Paper trading validato.** Il paper trading avviato al 2 gennaio 2024 e il backtest sullo stesso periodo coincidono al centesimo (verificato di nuovo con la v14): valore finale 16.773,66 €, commissioni 197,43 €, tasse 1.972,67 €. Quello che il paper trading mostrerà dal vivo è esattamente ciò che è stato testato. Questo periodo però cade dentro la calibrazione finale, quindi per una prova davvero "futura" lascia girare il paper trading da oggi.

### Ottimizzazione dedicata all'Europa (v15)

Griglia di impostazioni della calibrazione provata su asus-rog. Regola: una modifica entra solo se migliora **sia** l'Europa **sia** il controllo senza i 6 titoli migliori. Media di 3 semi, poi conferma con 5 semi:

| Variante (walk-forward) | Europa | Controllo |
|---|---|---|
| Base v14 (ensemble 10, training 4 anni, 2000 prove), 5 semi | 10,5% | 8,9% |
| **Ensemble di 5 set di parametri, 5 semi** | **11,1%** | **9,3%** |
| Training 3 anni / 5 anni | 9,7% / 8,6% | 8,8% / 7,3% |
| Finestre di test di 1 anno | 8,2% | 8,6% |
| Ensemble 20 | 10,2% | 8,9% |
| 5000 prove per finestra | 9,9% | 9,8% |
| Senza bagging / bagging 6 | 9,7% / 9,3% | 9,3% / 8,3% |
| Consistenza 0,5 | 11,0% | 8,4% |
| Ensemble 5 + consistenza 0,5, 5 semi | 10,9% | 8,4% |
| Ensemble 5 + 5000 prove | 10,3% | 8,9% |

Solo l'ensemble di 5 migliora entrambi, con meno variabilità tra semi: il peggiore dei 5 semi passa da 8,9% a 10,1%. Le altre varianti migliorano un universo e peggiorano l'altro, quindi non sono state adottate. Ora `aegis_europa.toml` contiene `training_years = 4` e `ensemble_size = 5`, e `calibra` (anche dal menu) usa questi valori in automatico.

### Aggiornamento del 02/12/2026: dati nuovi, azioni intere reali, simulazione che impara

Con i dati scaricati il 02/12/2026 (fattori di rettifica per seduta, quindi azioni intere calcolate sul prezzo davvero quotato) il walk-forward europeo con **10.000 €** fa **+8,9% / +9,5% / +10,1%** (3 semi, media 9,5%) contro +8,3% lordo e **+7,2% netto** dell'indice; senza i 6 titoli migliori 8,2% / 9,6% / 8,2%. Con **100.000 €** il seme 1 sale da 8,9% a **+10,4%**. La differenza è un costo reale dei conti piccoli: azioni intere di titoli cari (Hermès supera i 2.000 € ad azione) e commissioni minime impediscono di dare a ogni titolo il peso giusto. Con un conto piccolo conviene un broker con commissione fissa bassa o con azioni frazionate.

**Simulazione che impara** (dati al 02/12/2026, 2000 prove, studio ogni 24 mesi, 10.000 €):

| Mercato | Bot che impara | Indice (lordo) | Calo massimo bot / indice |
|---|---|---|---|
| Europa (dal 06/2013, 3 semi) | **+8,5% / +11,4% / +11,0%** (media 10,3%) | +8,3% (+7,2% netto) | -31% / -36% |
| Europa senza i 6 titoli migliori (3 semi) | +12,8% / +12,1% / +11,8% | +6,9% (periodo più breve) | -26% / -36% |
| USA (dal 01/2009, universo con survivorship) | +19,3% l'anno | +13,8% (SPY) | -25% / -34% |
| Crypto (dal 11/2019, studio ogni 12 mesi) | +21,8% l'anno | +35,4% (Bitcoin; +29,0% netto tasse 33%) | -46% / -74% |

**Ogni quanti mesi ristudiare** (Europa, media di 3 semi; tra parentesi il controllo senza i 6 titoli migliori): ogni 6 mesi 9,2% (8,1%), ogni 12 mesi 9,8% (9,8%) ma molto variabile da un seme all'altro (6,6–13,7%), **ogni 24 mesi 10,3% (12,2%)**. Ristudiare troppo spesso insegue il rumore: con pochi dati nuovi i parametri cambiano molto da uno studio all'altro (per esempio da 12 a 4 titoli e ritorno) e il bot paga commissioni e tasse per cambiare idea. Per questo il valore predefinito è 24 mesi; per le crypto, con uno storico breve, 12 mesi.

### Crypto (`aegis_crypto.toml`)

30 cripto in euro, comprese alcune un tempo tra le prime e poi crollate (EOS, NEO, DASH, WAVES, IOTA, BAT…) per non premiare solo i sopravvissuti. Il bot opera dal lunedì al venerdì: le barre del weekend confluiscono nel lunedì (rendimento, massimo e minimo), così le statistiche annuali restano su 252 sedute e gli stop sono valutati in modo prudente. Tassazione italiana delle cripto-attività al **33%** (dal 2026), commissione da exchange 0,15% senza minimo, quote frazionarie. **Solo simulazione**: AEGIS non si collega a nessun exchange.

| Crypto, walk-forward 2019–2026 | AEGIS | Bitcoin compra e tieni |
|---|---|---|
| Rendimento annuo | +12,5% (simulazione che impara con studio annuale: +21,8%) | +35,4% lordo / **+29,0% netto tasse** |
| Calo massimo | **-51%** | -74% |

**Lettura onesta.** Sulle crypto AEGIS dimezza quasi i crolli ma **non batte il Bitcoin**: in questo periodo il Bitcoin ha battuto quasi tutte le altre monete, e una strategia che le ruota paga commissioni e tasse a ogni cambio. Serve come strumento di studio e di controllo del rischio, non come promessa di battere il Bitcoin.

### USA (`aegis.toml`)

| Universo (walk-forward 2009–2026) | AEGIS (seme 1 / seme 2) | SPY netto tasse | Drawdown AEGIS / SPY |
|---|---|---|---|
| Predefinito: 48 titoli e ETF (**con survivorship bias**) | +18,7% / +19,3% | +12,2% | -26% / -27% vs -34% |
| Bilanciato: senza 6 super-vincitori, con 13 ex-giganti caduti | +8,9% / +8,3% | +12,2% | -25% / -27% vs -34% |

### ⚠️ Lettura onesta: il survivorship bias

L'universo predefinito USA contiene i **vincitori di oggi** (NVDA, AMD, AVGO, META, NFLX, TSLA…). Una strategia momentum su questo universo "sa" in anticipo quali titoli sono sopravvissuti e cresciuti, quindi il +17/24% è gonfiato dal senno di poi.

Sull'universo bilanciato AEGIS resta **sotto l'S&P 500 di 3–4 punti l'anno** al netto del fisco italiano, con un drawdown leggermente inferiore.

Il divario non dipende da un parametro mal tarato. Su quattro versioni del sistema provate apposta per chiuderlo, i risultati medi oscillano tra +8,1% e +9,8%, sempre sotto il 12,0% dell'indice:
- con i settori (v7);
- senza i settori (v9);
- con il dual momentum (v10);
- con il bagging dell'universo. Senza costi né tasse lo batterebbe, ma per un investitore italiano gli attriti pesano molto:
- ogni vendita in guadagno paga subito il 26%, mentre chi compra e tiene rinvia le tasse;
- sugli ETF le plusvalenze non si compensano con le minusvalenze.

Sugli ETF settoriali da soli la rotazione rende ancora meno.

**Conclusione.** Per le azioni USA un ETF sull'S&P 500 tenuto a lungo resta difficile da battere dopo le tasse italiane. AEGIS dà valore soprattutto in Europa e come strumento di analisi e controllo del rischio. Nessuna calibrazione può garantire "il massimo guadagno nel minor tempo": chi promette il contrario sta facendo overfitting.

### Criteri di successo e stato attuale

| Criterio misurabile | Europa | USA bilanciato |
|---|---|---|
| Rendimento fuori campione sopra il benchmark netto, su entrambi i semi | ✅ +11,2/+10,7% vs +7,1% (+8,8/+8,7% anche col crash guard fuori campione) | ❌ +8,9/+8,3% vs +12,2% |
| Vale anche senza i titoli più fortunati (controllo survivorship) | ✅ +8,4/+9,3% vs +7,1% | ❌ (vedi riga sopra) |
| Calo massimo inferiore al benchmark | ✅ -31/-26% vs -36% | ✅ -25/-27% vs -34% |
| Code di rischio migliori del mercato (Monte Carlo) | ✅ calo oltre 35%: 0,9% vs 3,6% | — |
| Nessun look-ahead, invarianti contabili, protezioni efficaci nei crolli | ✅ | ✅ |
| Paper trading identico al backtest | ✅ al centesimo | ✅ stesso motore |
| Prova dal vivo in avanti (paper trading) | ⏳ avviata il 30/11/2026 (`paper_aegis_europa.json`): servono mesi di dati nuovi | ⏳ avviata (`paper.json`) |

Per l'Europa tutti i criteri verificabili oggi sono soddisfatti. Per gli USA bilanciati no, e la causa è stata verificata (sotto).

### Da dove nasce il divario USA: verifica con e senza attriti

*Le prove di questa sezione e delle due successive sono state fatte con la v12–v13, prima dell'ultima revisione dei bug: i valori assoluti sono di quella versione, le conclusioni restano valide.*

Ho calibrato in walk-forward gli USA bilanciati togliendo un attrito alla volta (2 semi ciascuno, calcoli eseguiti su asus-rog):

| USA bilanciato | AEGIS | Indice | Differenza media |
|---|---|---|---|
| Tasse 26% + commissioni banca (0,19%, min 1,5 €) | 9,1% / 7,2% | 12,0% netto | -3,9 |
| Tasse 26% + commissione fissa 1 € | 10,1% / 8,3% | 12,0% netto | -2,9 |
| Senza tasse, commissioni banca | 13,2% / 10,5% | 14,3% | -2,4 |
| **Senza alcun attrito** | **16,5% / 12,1%** | 14,3% | **+0,0, con drawdown -27% contro -34%** |

**Conclusione verificata.** Sugli USA bilanciati, prima dei costi, la selezione di AEGIS rende quanto l'indice ma con molto meno rischio (Sharpe 0,98/0,80 contro 0,81). Le tasse italiane sulle vendite in guadagno costano circa 2,5–3 punti l'anno, perché chi compra e tiene rinvia le tasse; le commissioni da 0,5 a 2,5 punti, secondo il broker.

Siccome la parte attiva non batte l'indice prima dei costi, nessuna combinazione con l'indice può batterlo dopo i costi. Lì il valore di AEGIS è la **riduzione del rischio**, non il rendimento. In Europa invece la selezione batte nettamente l'indice e il vantaggio sopravvive a tasse e costi.

### Il broker conta: commissione fissa da 1 € contro 0,19%

| Universo | Commissioni 0,19% (min 1,5 €) | **Commissione fissa 1 €** | Benchmark netto |
|---|---|---|---|
| Europa | 12,1% / 12,2% | **12,2% / 12,9%** | 6,7% |
| Europa controllo | 8,5% / 9,5% | **11,1% / 8,2%** | 6,7% |
| USA (con survivorship) | 21,1% / 20,7% | **20,8% / 25,3%** | 12,0% |
| USA bilanciato | 9,1% / 7,2% | **10,1% / 8,3%** | 12,0% |

Con un broker a commissione fissa bassa AEGIS migliora ovunque, da +0,4 a +2,2 punti medi.

### Altre prove fatte per chiudere il divario e ridurre il rischio (tutte su asus-rog)

| Prova | Esito | Decisione |
|---|---|---|
| Momentum del settore (Moskowitz-Grinblatt) + vicinanza ai massimi a 52 settimane (George-Hwang) | USA bilanciato da 8,1% a 9,2% medio con drawdown migliore, ma ancora sotto l'indice; peggio in Europa e USA; in media 12,2% contro 12,6% | Fattori disponibili nel codice (`w_ind`, `w_high`) ma non adottati nelle configurazioni |
| Profilo prudente: drawdown tollerato 20% in calibrazione | Europa 6,5% / 5,1%, calo -25% / -22% | Scartato: rende meno del benchmark |
| Profilo prudente: drawdown tollerato 25% | Europa 7,5% / 9,9%, calo -30% / -23% | Scartato: peggiore del profilo attuale |
| Aziende medie USA (73 titoli tipo S&P MidCap 400, benchmark MDY) | 2,6% / 4,1% contro 10,6% netto | Non conclusiva: un elenco di aziende medie *di oggi* esclude i titoli saliti tra le grandi, cioè proprio quelli che il momentum compra (bias opposto a quello dei vincitori di oggi). Una prova corretta richiede gli elenchi storici dei componenti degli indici, non disponibili gratis |
| Europa ampliata a 142 titoli (+ Germania, Francia, Olanda, Spagna, Belgio, Nordici e Regno Unito, con titoli in forte calo) | 9,7% / 11,0% contro 12,1% / 12,2% dell'universo attuale; controllo senza i 6 migliori 9,2% / 8,9% contro 8,5% / 9,5% | Scartata: più rumore e rischio di cambio (sterline, corone), nessun vantaggio |
| "Indice protetto": solo S&P 500 / STOXX 600 con crash guard, regime e beni rifugio | USA 7,6% / 7,0% contro 12,0%; Europa 6,1% / 4,5% contro 6,7%; calo -23/-25% contro -34/-36% | Scartato: ogni uscita fa pagare subito le tasse e perde il rimbalzo, circa -4 punti l'anno |
| Vendita fiscale delle perdite (v14, `calibra --perdite-fiscali`): vendi e ricompra i titoli in perdita per mettere la minusvalenza nello zainetto (in Italia non c'è la regola "wash sale") | USA bilanciato 8,6% → 8,7%; Europa controllo 8,8% → 9,3%; ma Europa 11,0% → 10,3% e USA 19,0% → 16,7% (medie di 2 semi) | Non adottata: è solo un rinvio delle tasse, quasi annullato da commissioni e costo fiscale più basso. Funzione disponibile (`harvest_loss`), spenta di default |

Stringere la tolleranza in calibrazione non riduce davvero il calo fuori campione e dimezza il rendimento. Per un rischio più basso conviene investire in AEGIS solo una parte del capitale e tenere il resto in liquidità o obbligazioni: rischio e rendimento si riducono in proporzione, senza peggiorare la strategia. Per usare questa tariffa imposta in `[costs]`: `commission_pct = 0.0`, `commission_min = 1.0`, `commission_max = 1.0`, poi lancia `aegis calibra`. La configurazione predefinita resta prudente, allo 0,19%.

### Come sono cambiati i risultati durante il lavoro

Ogni ciclo è stato misurato sugli stessi 4 universi con 2 semi:
- **v2 → v3, bagging dell'universo**: migliorati tutti e 4 gli universi.
- **v4 → v5, crash guard fisso sul calo del benchmark**: migliorati tutti e 4; drawdown europeo da -38% a -29%.
- **v6–v7, correzione dei bug trovati dai revisori**: i numeri sono diventati più onesti (tasse sulle plusvalenze latenti, niente leakage) senza peggiorare l'Europa.
- **v8–v9, settori**: ETF settoriali europei scartati perché peggioravano; settori USA neutri, tenuti per controllare la concentrazione.
- **v10, dual momentum della strategia**: in Europa da 11,6% a 12,2% medio, con drawdown da circa -30% a -27%; negli USA variabilità fra semi molto più bassa; sugli USA bilanciati nessun miglioramento.
- **v14, seconda revisione indipendente (17 bug corretti)**: Europa da 12,2% a 11,0% medio, USA da 20,9% a 19,0%, benchmark netto da 6,7% a 7,1% (Europa) e da 12,0% a 12,2% (USA). Circa 0,7 punti del calo europeo sono onestà contabile: prima la tassa sui dividendi poteva mandare la cassa sotto zero, cioè un prestito gratuito mai restituito. Il resto rientra nella variabilità della calibrazione (circa 1–2 punti fra un seme e l'altro). Il benchmark sale perché i suoi dividendi erano tassati due volte. Ogni correzione discutibile è stata misurata fuori campione con e senza (ablazione su asus-rog): la mediana corretta del modello vale +0,6 punti in Europa e +0,5 negli USA, e la nuova soglia delle entrate rapide +0,5 negli USA. Sono state tenute tutte.

Le funzioni nuove sono state tenute solo dove la calibrazione fuori campione le premiava. Il trigger VIX, che peggiorava i risultati, è stato rimosso.

---

## Bug dei bot originali corretti in AEGIS

| Bug originale | Correzione in AEGIS |
|---|---|
| aegis-trader eseguiva gli ordini alla stessa chiusura del segnale (look-ahead) | Esecuzione all'apertura successiva; test automatico che troncando il futuro le decisioni passate restano identiche |
| aegis-trader usava dati sintetici silenziosi se il download falliva, anche in live | Nessun dato sintetico: in caso di errore usa la cache reale o si ferma |
| aegis-trader: backtest e live diversi (smoothing del regime, cooldown, tenuta minima) | Un solo motore per backtest, calibrazione e paper |
| aegis-trader: il moltiplicatore di CRISI 0,20 veniva portato a 0,50 | Esposizione di crisi applicata davvero (e calibrata) |
| aegis-trader: aggiungendo a una posizione si abbassava il trailing stop | Lo stop non viene mai abbassato |
| aegis-trader: Sortino, profit factor e CAGR errati; Monte Carlo i.i.d. su P&L a capitale fisso | Formule corrette; block bootstrap stazionario dei rendimenti giornalieri |
| aegis-trader: il riattivamento del kill switch gonfiava il picco | Nessun kill switch artificiale; il drawdown è controllato da regime e calibrazione |
| aegis-trader: barra live parziale usata per i segnali | Barra della seduta in corso scartata |
| BotMercati: prezzi non rettificati (i dividendi distorcevano SMA e stop) | Prezzi rettificati per dividendi e split |
| BotMercati: backtest senza compounding, con tetto ordini live di 500 € e halt permanente | Capitale che si capitalizza, nessun tetto artificiale, nessun halt permanente |
| BotMercati: buy & hold di confronto senza tasse né azioni intere | Benchmark con commissioni e CAGR netto tasse mostrato a parte |
| BotMercati: crash con ATR = 0 | Calcoli protetti (ATR = 0, volumi nulli, NaN) |
| BotMercati: calendario festività fisso fino al 2027 | Il calendario è quello reale dei dati di mercato |

### Bug di AEGIS trovati con simulazioni e revisione indipendente del codice, tutti corretti

| Bug | Effetto | Correzione |
|---|---|---|
| Walk-forward con candidati già calibrati su tutta la storia | Risultati "fuori campione" gonfiati dalla seconda calibrazione in poi | I parametri salvati e i default non entrano più tra i candidati del walk-forward |
| Plusvalenze latenti mai tassate a fine finestra | Vantaggio fittizio fino a circa 2 punti l'anno contro il benchmark tassato | Liquidazione con tasse e costi a fine finestra; benchmark compra-e-tieni continuo tassato una volta |
| Cambi con date spostate di un giorno in estate (ora legale) | Look-ahead di un giorno sul cambio per metà anno | Data di seduta robusta all'ora legale |
| Dividendi tassati due volte | Rendimenti sottostimati | Dividendo lordo nel costo fiscale |
| Titolo senza quotazione venduto e ricomprato | Doppie commissioni e tasse anticipate | Senza barra il titolo viene tenuto |
| Stop seguito da riacquisto il giorno dopo | Whipsaw e costi doppi | Blocco del titolo anche nel giorno di ribilanciamento |
| Tetto al 50% nell'ensemble sui pesi normalizzati | Esposizione dimezzata di nascosto in fase difensiva | Rimosso |
| Buffer del modello sfasato di un giorno | Feature del giorno t-H-1 con etichetta da t-H | Allineato |
| `segnali` diverso dal motore | Ordini diversi da quelli del backtest | `segnali` ora deriva dal motore |
| Configurazione con errori sostituita dai default | `calibra` poteva sovrascrivere l'universo dell'utente | Errore esplicito, nessuna modifica |
| `--capitale 10.000` letto come 10 € | Importi sbagliati | Numeri in formato italiano |
| Cache scritta in seduta considerata valida la sera | Segnali sulla chiusura di ieri | Cache valida al massimo 1 ora |
| Trigger VIX del crash guard | Falsi allarmi, circa -3 punti l'anno | Solo calo del benchmark del 12% in 10 sedute |
| Tassa sui dividendi pagata anche senza liquidità | Cassa negativa mai restituita: un prestito gratuito, circa +0,7 punti l'anno finti in Europa | Se la liquidità non basta si cede la parte mancante della posizione |
| Dividendi del benchmark tassati due volte (alla data di stacco e di nuovo alla vendita) | Benchmark netto sottostimato di 0,1–0,3 punti l'anno | Il dividendo netto reinvestito entra nel costo fiscale |
| Ensemble: il peso dei titoli scartati ridistribuito a tutti in proporzione | Un titolo poteva superare il tetto individuale e di gruppo, fino al doppio | Nessun titolo supera il peso massimo datogli da un membro; l'eccesso resta liquidità |
| Peggioramento del regime che aumentava anche le posizioni sotto obiettivo | Più esposizione proprio quando il mercato peggiora | Un peggioramento può solo ridurre; si ricompra solo all'uscita dal crash guard |
| Soglia delle entrate rapide confrontata con score su scale diverse | Entrate rapide troppo rare o troppo frequenti a seconda dell'ensemble | Soglia calcolata con gli stessi pesi dei candidati |
| Volatilità mai usata negli stati di P(su) (input sempre a zero) | 48 stati ridotti di fatto a 16 | Z-score della volatilità calcolato a parte per gli stati |
| Etichetta "batte la mediana" con la mediana alta | Meno della metà dei campioni positivi, P(rel) spostata verso il basso | Mediana vera |
| Base GBP con titoli in pence | Tutti i titoli di Londra scartati senza avviso | Solo conversione pence → sterline |
| Valuta dedotta solo dal suffisso del simbolo | ETF di Londra in dollari trattati come pence, borse non elencate trattate come USD | Valuta dichiarata da Yahoo, salvata nella cache; suffissi aggiunti per Australia, Sudafrica, India, Corea, ecc. |
| Cache scaricata in seduta valida dopo la chiusura | Segnali della sera sulla chiusura di ieri | La cache scade alla chiusura + 20 minuti |
| Cambio di oggi scartato come "barra parziale" | Ultima seduta convertita col cambio di ieri, diversamente dai test | I cambi tengono la barra di oggi |
| Dividendo perso se la barra dello stacco era incompleta | Tassa sul dividendo mai applicata | Il dividendo passa alla barra valida successiva |
| Barre iniziali senza adjclose non rettificate | Falso crollo di prezzo all'inizio dello storico | Rettificate con il primo fattore valido |
| Cache con 6 decimali | Risultati diversi tra dati appena scaricati e dati dalla cache | Precisione piena |
| Zainetto mostrato con le perdite scadute | Credito fiscale sovrastimato nel report | Solo le perdite ancora utilizzabili |
| Verifica sintetica "momentum" annualizzata con 365 giorni contro 252 | Vantaggio gonfiato di circa il 45% | Stessa annualizzazione per strategia e confronto |
| Monte Carlo: overflow nei build di debug e crash senza dati del benchmark | Crash | Calcolo con overflow controllato; dati mancanti → statistiche vuote |

**Due limiti segnalati dalla revisione, ora risolti o misurati:**
- **Prezzi rettificati (risolto).** Prima azioni intere e commissioni minime erano calcolate su prezzi rettificati per i dividendi, che cambiano a ogni nuovo stacco. Il paper trading poteva quindi riarrotondare acquisti passati, e prezzo medio e stop mostrati non coincidevano con la quotazione del broker. Ora la cache salva per ogni seduta il fattore di rettifica: azioni intere, ordini, prezzo medio e stop usano il prezzo realmente quotato. L'effetto sui rendimenti è trascurabile (Europa in-sample da +9,40% a +9,44%).
- **Soglie del crash guard scelte guardando tutta la storia (misurato).** Il crash guard (calo del benchmark del 12% in 10 sedute, esposizione 20%) è stato scelto anche guardando i crolli del 2008 e del 2020. Per misurare quanto conta questa scelta, `calibra` accetta `--crash-calo` e `--crash-esposizione`. Walk-forward completo con 5 varianti, media di 2 semi, su asus-rog:

| Crash guard | Europa | USA bilanciato |
|---|---|---|
| **Standard: calo 12%, esposizione 20%** | **11,0%** | 8,6% |
| Spento | 6,7% | 7,5% |
| Calo 8% | 9,2% | 8,7% |
| Calo 18% | 7,4% | 8,6% |
| Esposizione 0% | 9,7% | 7,9% |
| Esposizione 50% | 9,6% | 9,0% |
| *Benchmark netto* | *7,1%* | *12,2%* |

**Lettura.** Il crash guard è essenziale: spento, l'Europa perde 4 punti l'anno. La soglia standard però è la migliore del suo intorno, quindi circa 1–2 punti del risultato europeo vengono dall'averla scelta conoscendo i crolli passati. Una **stima prudente per l'Europa è circa +9% l'anno**, cioè la media delle varianti attive: resta sopra il benchmark netto (+7,1%) in 4 varianti su 5. Sugli USA bilanciati la scelta non cambia la conclusione. Anche la colonna "Param. default" dei report è in-sample.

**Prova del tutto fuori campione (`calibra --crash-calibrato`).** Qui anche il crash guard (acceso o spento, soglia, esposizione) viene scelto in ogni finestra usando solo i dati precedenti:

| | AEGIS (seme 1 / seme 2) | Benchmark netto |
|---|---|---|
| Europa | **+8,8% / +8,7%**, calo -30% / -34% | +7,1%, calo -36% |
| Europa senza i 6 titoli migliori | +7,6% / +8,4%, calo -38% | +7,1% |
| USA (con survivorship) | +18,1% / +19,0% | +12,2% |
| USA bilanciato | +8,6% / +8,0% | +12,2% |

È la stima più onesta disponibile: in Europa AEGIS batte l'indice di circa **1,5 punti l'anno**, non di 4. Le configurazioni salvate tengono comunque il crash guard standard, che nelle crisi vere ha ridotto il calo più delle soglie trovate dai training brevi.

## Verifiche automatiche (`aegis verifica`, `cargo test`)

- **Nessun look-ahead**: troncando il futuro, equity e probabilità passate restano identiche, con differenza 0.
- **Tutte le funzioni avanzate attive insieme** (conferme, stop, blocco guadagni, pyramiding, curva profitti, entrate rapide, gruppi): ancora nessun look-ahead e invarianti rispettati. Le funzioni scattano davvero: oltre 130 entrate rapide e oltre 220 uscite da stop nella simulazione.
- **Crollo di mercato forzato** (circa -50%): le protezioni dimezzano il drawdown, -27% contro -54% senza protezioni.
- **Rumore puro**: su 8 mercati casuali senza vantaggio sfruttabile, AEGIS non "inventa" profitti (circa -6% l'anno rispetto all'indice, cioè costi e prudenza).
- **Momentum reale**: su mercati sintetici con momentum persistente, AEGIS lo individua (AUC 0,62) e lo sfrutta (oltre +20% l'anno rispetto a equal-weight).
- **Invarianti contabili**: cassa mai negativa, equity finita, esposizione mai sopra il 100%.
- Più 25 test unitari su indicatori, fiscalità, metriche, probabilità, modello, conversione valutaria, date con ora legale, dividendi e formato dei numeri.
- Le verifiche passano anche con i parametri europei (`aegis verifica --config aegis_europa.toml`).

## Personalizzazione

Tutto è nei file di configurazione: universo, valuta base, costi, tasse, capitale e parametri. Ci sono due configurazioni pronte:
- `aegis.toml`: USA, in dollari;
- `aegis_europa.toml`: Italia + Europa, in euro.

Per creare un universo proprio:

```toml
base_currency = "EUR"          # converte tutto in euro ("" = nessuna conversione)

[universe]
symbols = ["ETFMIB.MI", "ENI.MI", "ENEL.MI", "ISP.MI", "UCG.MI", "NESN.SW", "AAPL"]
etf = ["ETFMIB.MI"]
safe_haven = ["EXHA.DE"]
benchmark = "ETFMIB.MI"         # meglio un ETF (con dividendi) che un indice di prezzo
vix = "^VIX"

[universe.currencies]           # solo se il suffisso non basta
"^STOXX50E" = "EUR"
```

Dopo aver cambiato l'universo lancia `aegis aggiorna` e poi `aegis calibra`.

Se usi `--offline` senza aver mai scaricato i cambi necessari, AEGIS si ferma con un errore chiaro: lancia prima `aegis aggiorna`.

## Struttura del codice (`src/`)

| File | Contenuto |
|---|---|
| `data.rs` | Download Yahoo, cache CSV, rettifica, scarto della barra parziale |
| `fx.rs` | Valuta per suffisso, cambi storici, conversione nella valuta base |
| `indicators.rs` | SMA, EMA, RSI, ATR, ADX, MACD, efficiency ratio, R² del trend, Donchian, volatilità, z-score |
| `panel.rs` | Allineamento dei titoli, feature, regime, z-score cross-sezionali |
| `model.rs` | Logistica online P(rel), stimatore bayesiano P(su), diagnostica out-of-sample |
| `engine.rs` | Motore di simulazione: ordini, stop, tasse e zainetto, ensemble, core, rifugi + opt-in HRP (`hrp_blend`), cooldown post-stop, StoplossGuard, filtro liquidità e anti-estensione |
| `optimize.rs` | Ricerca dei parametri, robustezza sui vicini, walk-forward (`--esplora-nuove` opzionale) |
| `prob.rs` | Normale e inversa, lognormale, probabilità di barriera, volatilità EWMA |
| `montecarlo.rs` | Block bootstrap stazionario |
| `analysis.rs` | Comandi `analizza`, `segnali` e `stato`: Checklist dei Maestri (Minervini Stage 2, Buffett/Munger, VCP, Red Flags), Position Sizer 1%, Market Internals, Portfolio Health (Beta/HHI/Stress Test), Screener e Audit Qualità Dati |
| `paper.rs` | Paper trading deterministico |
| `stress.rs` | Mercati sintetici e verifiche anti-lookahead |
| `metrics.rs` | Tearsheet istituzionale: CAGR, Sharpe, Sortino, Calmar, Ulcer Index, Martin Ratio, Omega, Tail Ratio, VaR/CVaR 95%, Recovery Factor, Expectancy, Payoff, serie consecutive, heatmap mensile, drawdown medio/underwater e `vs_benchmark` (Alpha/Beta/IR/Capture) |
| `learn.rs` | Simulazione che impara: studi successivi solo sul passato, parametri che cambiano nel tempo, studio degli errori |
| `broker.rs` | Connettori Alpaca, Interactive Brokers (Client Portal Gateway) e Bitvavo (ordini Market e Limit con collar di slippage); chiavi API cifrate con DPAPI |
| `live.rs` | Conto reale: ordini proposti, approvazione, budget, anti-duplicato 300s, Fat-Finger Guard (±8%), Stale Data Guard (5g), calendario festività, riconciliazione portafoglio, pre-flight self-test, kill-switch |
| `notify.rs` | Notifiche esterne opt-in (Webhook JSON / Discord / Telegram, configurabili in `notifiche_aegis.json` gitignored) |
| `bot.rs` | Bot in esecuzione continua (in simulazione): cicli, registro eventi, prezzi live |
| `server.rs` | Comando `server`: interfaccia grafica locale (`gui/`), API JSON (`/api/screener`, `/api/maestri`, `/api/crosscheck`, `/api/stato-globale`, `/api/reale/salute`, `/api/notifiche`) e comandi in background |
| `gui_api.rs` | Dati per l'interfaccia: modalità SIMULAZIONE/REALE, stime per titolo con Checklist Maestri e Position Sizing, mercato live, notizie RSS, impostazioni, backup, storico backtest |

### Documentazione di approfondimento (`docs/`)
- `docs/CATALOGO_FUNZIONALITA_BOT.md`: censimento ordinato per priorità (P0–P4) di 12+ repository open-source di trading azioni/crypto con descrizioni dettagliate e validazione walk-forward su `asus-rog`.
- `docs/GUIDA_MAESTRI_TRAPPOLE_SEGNALI.md`: principi quantitativi dei grandi investitori/trader (Buffett, Munger, Minervini, Tudor Jones, Druckenmiller, Livermore, Simons, Thorp, Dalio, Marks, Turtle Traders), le 12 trappole mortali del trading e la lettura dei segnali di mercato in AEGIS.
- `docs/BIBLIOTECA_ECONOMIA_GURU_CROSSMARKET.md`: studio di 12 testi fondamentali di economia/trading quantitativo, blog di ricerca (`Quantpedia`, `Alpha Architect`, `AQR`), i 5 portafogli modello «Copia Strategie dei Maestri» (`/api/maestri`) e l'Analisi Intermarket di John Murphy (`/api/crosscheck`).

Fuori da `src/`: `gui/` contiene la pagina web (stile, componenti, grafici e formattazione presi da BotMercati, viste di AEGIS) e `desktop/` la finestra Windows (WinForms + WebView2, sul modello di BotMercati.Desktop).

### Icona dell'eseguibile

<img src="assets/aegis_256.png" width="96" alt="Icona di AEGIS">

`aegis.exe` ha la sua icona: la "A" di AEGIS nello stesso stile di BotMercati (cornice a gradiente indaco → viola → ciano, fondo quasi nero, puntino ciano). Nelle proprietà del file compaiono anche nome, descrizione e versione.
- `make_icon.ps1` genera `assets/aegis.ico` (16, 32, 48 e 256 px) e l'anteprima `assets/aegis_256.png`.
- `aegis.rc` e `build.rs` incorporano icona e informazioni di versione a ogni `cargo build`.

Se Esplora risorse mostra ancora l'icona generica, è la sua cache: basta riavviare Esplora risorse o rinominare il file.

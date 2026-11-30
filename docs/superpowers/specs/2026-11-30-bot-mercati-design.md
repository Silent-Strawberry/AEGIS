# Bot Mercati — Documento di progetto

Data: 30/11/2026 · Destinazione: PC **NERV** (Windows 10 Pro 22H2) · Costruito dalla sessione "azioni nerv" in `C:\Users\SHC\Desktop\azioni nerv\BotMercati\`

## 1. Intento e perché

L'utente (persona fisica residente in Italia) vuole un **bot di mercato che giri 24/7 su NERV** come **applicazione Windows (.exe)**, ispirata al suo programma KAIRA. Il bot deve:

- mostrare in un **pannello (HUD)** tutti i valori di mercato utili e lo stato del bot;
- **giocare sul mercato crypto via API** dell'exchange (prima in simulazione, poi con soldi veri solo se l'utente lo attiva);
- per le **azioni**, dato che il broker italiano dell'utente **non ha API**, calcolare i segnali e **mandare un avviso** (Telegram/email) con l'ordine pronto; l'utente lo esegue a mano sul broker e conferma nel bot;
- avere pagine di **simulazione** (prova sul passato e simulazione in tempo reale con soldi finti);
- avere una pagina di **stime di mercato** (statistiche, non previsioni);
- applicare le regole emerse dalla ricerca su "cosa considerare quando si vende" (fisco italiano 2026, rischio, ordini, psicologia).

L'utente parla di risultati, non di tecnologia: le scelte tecniche qui sotto sono **decisioni del progettista**, segnate come tali.

## 2. Obiettivi

- **G1 Pannello/HUD**: prezzi live crypto e azioni, portafoglio, P&L, tasse stimate, stato mercati, sentiment, avvisi e scadenze.
- **G2 Crypto**: collegamento a un exchange tramite chiavi API (libreria CCXT), saldi, regole, ordini automatici in simulazione o reali.
- **G3 Azioni**: lista titoli (Borsa Italiana `.MI` e USA), segnali, ordini suggeriti con prezzo limite, avviso Telegram/email, conferma manuale dell'esecuzione, portafoglio inserito a mano o importato da CSV.
- **G4 Simulazioni**: backtest su dati storici con commissioni e tasse italiane, confronto con "compra e tieni"; paper trading in tempo reale.
- **G5 Stime di mercato**: trend, momentum, volatilità, forbice di prezzo probabile a 1 settimana e 1 mese, sentiment e ciclo crypto, con spiegazioni in italiano.
- **G6 Regole integrate**: limiti di rischio, stop basati sulla volatilità, vendite a scaglioni, ordini con limite, niente leva, blocco su perdita giornaliera, motore fiscale italiano, calendari di Borsa, diario delle decisioni.
- **G7 Applicazione desktop stile KAIRA**: .exe con icona nella tray, finestra propria, avvio automatico all'accensione anche senza login, watchdog.
- **G8 Sicurezza**: chiavi cifrate, interfaccia solo locale per default, accesso da rete opzionale con password.

## 3. Non obiettivi

- **Niente automazione dei siti web dei broker** (login e clic simulati): bloccata dalla verifica in due passaggi (PSD2), vietata dai termini d'uso, rischio blocco del conto. Scartata con l'utente.
- Niente leva, margine, derivati, vendite allo scoperto.
- **Il bot non preleva né sposta mai fondi** fuori dall'exchange.
- Nessuna "previsione" di prezzo presentata come certa; nessun modello AI predittivo.
- Nessuna compilazione della dichiarazione dei redditi: solo stime e promemoria fiscali.
- Un solo utente. Interfaccia solo in italiano.
- Nessuna integrazione con KAIRA (programmi separati).

## 4. Anti-obiettivi (fallimento anche se "funziona")

- Un **ordine reale partito senza che l'utente abbia attivato esplicitamente la modalità reale**.
- Chiavi API visibili nell'interfaccia, nei log, nella rete o nel JSON di configurazione.
- **Fallimenti silenziosi**: il bot si ferma (riavvio di Windows, crash, dati non aggiornati) e nessuno lo sa.
- Ordini basati su dati vecchi, orologio sfasato o prezzi anomali (flash crash).
- Conflitti con KAIRA (porte, mutex, cartelle).
- Calcoli fiscali presentati come certi quando la norma è incerta.

## 5. Vincoli

**NERV** (dall'analisi in sola lettura del 30/11/2026, dettaglio in `Desktop\azioni nerv\KAIRA-analisi.md`):
- Windows 10 Pro 22H2 x64, i7-7700K, 32 GB RAM, UPS (~58 min, ibernazione al 5%).
- .NET SDK 8.0.428 + runtime 8.0.34; Git 2.56.1; Visual Studio 2022 (MSVC); WebView2 Runtime presente; **Edge non installato** (browser predefinito Brave); niente Node, niente Docker; Python 3.14 presente ma non usato da questo progetto.
- Antivirus ESET (possibili falsi positivi su exe non firmati).
- Windows Update riavvia circa una volta al mese; **accesso automatico disattivato**; 13 spegnimenti non puliti (Kernel-Power 41) in 90 giorni; NTP sincronizza solo periodicamente.
- **Riservati a KAIRA**: porte 8765, 8766, 8769, 8770, 8779, 47420; mutex `KAIRA.Desktop.Singleton`; cartella `%LOCALAPPDATA%\KAIRA`.

**Mercati e norme** (ricerca del 30/11/2026, parte fiscale verificata su fonti ufficiali):
- Aliquote: azioni/obbligazioni societarie/ETF/ETC/certificati **26%**; titoli di Stato e white list **12,5%** (26% sul 48,08%); **crypto 33%** sui realizzi dal 1/1/2026 (26% fino al 2025); **EMT in euro conformi MiCA 26%**; ETP su crypto 26% (cesto finanziario).
- Crypto: niente franchigia (abolita); tassabili crypto→euro, pagamenti, crypto→NFT, **crypto→EMT (USDC, EURC)**; USDT incerto → trattato come tassabile; crypto→crypto stessa funzione non tassabile (costo trasferito); **commissioni crypto non deducibili**; costo non documentato = zero; perdite per furto/hack non deducibili.
- Compensazione: **cesti separati** (crypto solo con crypto; finanziari tra loro; partecipazioni qualificate a parte); **guadagni su ETF/fondi = redditi di capitale, non compensabili**; perdite su ETF compensabili; minusvalenze valide anno + 4; in **regime amministrato** la perdita compensa solo i guadagni **successivi** e lo zainetto è per intermediario/intestazione.
- Metodo di costo: **amministrato = costo medio ponderato**; **dichiarativo = LIFO** (titoli e crypto); ETF/fondi sempre costo medio.
- Tobin tax 0,2% su acquisti di azioni italiane > 500 mln (saldo netto giornaliero); dividendi USA 37,1% con W-8BEN; bollo 0,2% sul dossier italiano; IC 0,2% sulle crypto; IVAFE 0,2% su titoli esteri.
- Plusvalenze su titoli in valuta calcolate in euro ai cambi delle date di acquisto e vendita.
- Fine anno: molti broker contano la **data di regolamento** (T+2 UE, T+1 USA; UE passa a T+1 l'11/10/2027). Borsa Italiana chiusa 24, 25, 31/12/2026.
- MiCA: dal 1/7/2026 in Italia operano solo CASP autorizzati (registro ESMA). Binance non autorizzata.
- Dati azioni: Yahoo Finance (non ufficiale, Milano in ritardo ~15 min, limiti di frequenza).

## 6. Approcci considerati (deciso)

| Tema | Opzioni | Scelta | Perché |
|---|---|---|---|
| Linguaggio/struttura | **C# .NET 8 come KAIRA** · Python (FastAPI + PyInstaller) · nuova vista dentro KAIRA | **C# .NET 8** (decisione del progettista, accettata dall'utente) | Stessa architettura, stile e componenti di KAIRA; .NET 8 già su NERV; CCXT ufficiale esiste per C#; exe .NET meno soggetti a falsi positivi ESET di PyInstaller; un bot 24/7 non va mescolato con un assistente che si apre e chiude. |
| Accesso ai broker | API · automazione del sito web | **API per crypto; avvisi + conferma manuale per le azioni** | Scelta dell'utente dopo aver visto i limiti (2FA, termini d'uso). |
| Dove si costruisce | Su NERV dalla sessione "azioni nerv" · nel cloud + GitHub | **Su NERV** | Scelta dell'utente: niente trasferimenti, test reali su Windows. |
| Finestra | WebView2 incorporato · Brave `--app` · browser predefinito | **WebView2 incorporato**, ripiego su browser predefinito | Edge assente; WebView2 Runtime presente. |

## 7. Architettura (decisione del progettista)

Una soluzione `BotMercati.sln` con quattro progetti:

1. **`BotMercati.Core`** (class library `net8.0`, multipiattaforma, senza I/O di rete): modelli, indicatori, strategie, gestione del rischio, motore fiscale, backtester, stime, calendari di Borsa. Tutto testabile in modo puro.
2. **`BotMercati.Engine`** (console/background `net8.0-windows` o `net8.0`): il motore 24/7.
   - Server Kestrel minimal API su **`127.0.0.1:8790`** che serve l'interfaccia (`wwwroot`) e REST JSON + **SSE** per gli aggiornamenti live (stesso schema di KAIRA: REST + EventSource con riconnessione 1/2/5 s).
   - Scheduler del bot, adattatori dati e exchange (CCXT), notifiche, database.
   - Modalità `--headless` (avviato dall'attività pianificata, nessuna finestra) e `--selftest`.
   - Istanza singola con mutex `Global\BotMercati.Engine` + porta occupata.
3. **`BotMercati.Desktop`** (`WinExe`, `net8.0-windows`, WinForms + WebView2): l'.exe che l'utente apre.
   - Icona nella tray (Apri, Avvia bot, Ferma bot, Esci) con tooltip di stato e fumetti di avviso, come KAIRA.
   - Finestra con WebView2 che punta all'engine; se l'engine non risponde lo avvia; watchdog che lo riavvia con attese crescenti (1, 2, 5, 30 s, poi ogni 60 s).
   - Chiudere la finestra lascia tutto acceso (tray); "Esci" chiude solo la finestra/tray, **non ferma l'engine** se gira come attività pianificata (chiede conferma per fermarlo).
   - Mutex `BotMercati.Desktop.Singleton`.
4. **`BotMercati.Tests`** (xUnit): test di Core ed Engine.

**Avvio 24/7** (risolve accesso automatico disattivato e riavvii mensili):
- Attività pianificata **"BotMercati Engine"** al **avvio del sistema**, "esegui indipendentemente dall'accesso dell'utente" con l'account dell'utente (password chiesta una volta all'installazione, serve anche per DPAPI), riavvio in caso di errore ogni 1 minuto, nessun limite di durata.
- Desktop all'accesso (chiave `HKCU\...\Run`) → si aggancia all'engine già acceso.
- Dopo ogni avvio dell'engine: **riconciliazione** con l'exchange (ordini aperti, saldi, eseguiti recenti) prima di qualunque nuovo ordine; avviso Telegram "Bot riavviato alle HH:MM, causa: …".

**Porte**: 8790 (UI/API). Nessuna porta di KAIRA.

**Dati e cartelle**:
- Programma: `%LOCALAPPDATA%\BotMercati\app\`; dati: `%LOCALAPPDATA%\BotMercati\data\`.
- `config.json` con scrittura atomica (.tmp → move con retry) e backup della versione precedente, come KAIRA.
- Segreti (chiavi API, token Telegram, password SMTP) in `secrets.bin` cifrato con **DPAPI CurrentUser**, mai nel JSON, mai restituiti all'interfaccia (solo "impostata/non impostata" e ultime 4 cifre).
- Database **SQLite** (`botmercati.db`, Microsoft.Data.Sqlite): strumenti, candele in cache, ordini, eseguiti, lotti/posizioni, eventi fiscali, minusvalenze (zainetto), diario, avvisi, backtest, ordini suggeriti azioni. Backup giornaliero (ultimi 14).
- Log con rotazione (dimensione massima configurabile) e **filtro che oscura i segreti**.

## 8. Fonti dati (decisione del progettista)

- **Crypto**: CCXT C# (NuGet `ccxt`). Dati pubblici (ticker, candele, order book, ora del server) senza chiavi; dati privati con chiavi. Elenco exchange proposto in interfaccia: quelli comuni in UE (Kraken, Coinbase, Bitstamp, Bitvavo, Bitpanda/One Trading, OKX…) con promemoria "verifica la licenza MiCA nel registro ESMA". Binance segnata come non autorizzata in Italia.
- **Sentiment**: Fear & Greed da `api.alternative.me/fng/`.
- **Funding rate** (facoltativo): dati pubblici di un exchange con perpetual tramite CCXT; se non disponibile mostra "—".
- **Azioni**: Yahoo Finance chart API (HTTP, cache e limite di frequenza, intervallo minimo 60 s per simbolo); ripiego su Stooq (CSV giornaliero) per lo storico. Indicare sempre "ritardo ~15 min" per Milano.
- **Cambi**: tassi di riferimento BCE giornalieri per convertire in euro operazioni in USD.
- **Calendari**: festività e orari di Borsa Italiana (Euronext Milan: asta apertura 7:30-9:00, continua 9:00-17:30, asta chiusura 17:30-17:35) e NYSE (15:30-22:00 ora italiana, con le settimane di sfasamento dell'ora legale), tabelle 2026-2027 incluse nel codice e modificabili.
- Ogni dato ha un timestamp: oltre una soglia diventa "vecchio" (attenuato in UI, `—` se assente) e **blocca gli ordini** che ne dipendono.

## 9. Logica del bot

### 9.1 Ciclo
- Crypto: aggiornamento ticker ogni 15-30 s, decisioni sulla chiusura della candela del timeframe scelto (default 1 h), 24/7.
- Azioni: aggiornamento ogni 1-5 min solo a mercato aperto; decisioni a orari fissi (es. 9:30 e 17:00) evitando i primi 15 minuti dopo l'apertura.

### 9.2 Indicatori (Core)
SMA 50/200, EMA, RSI 14, ATR 14, momentum 1/3/6/12 mesi, volatilità annualizzata, drawdown dal massimo, distanza dai massimi/minimi a 52 settimane, volume medio.

### 9.3 Strategie (configurabili, preset "Prudente")
1. **Trend + ATR**: acquisto se prezzo > SMA200 e momentum 6 mesi > 0 e RSI < 75; uscita con trailing stop a k×ATR (default 3) o chiusura sotto SMA200 (vendita parziale, es. metà).
2. **Ribilanciamento**: pesi obiettivo con bande 5 punti assoluti o 25% relativo (regola 5/25), controllo periodico.
3. **Accumulo (PAC)**: acquisti di importo fisso a cadenza fissa.

**Regole di uscita valide per ogni posizione**: stop iniziale a k×ATR; trailing stop; prese di profitto a scaglioni (es. 1/3 a +2R, 1/3 a +3R, resto con trailing); taglio al peso massimo; revisione obbligatoria (avviso) a −20% e −35%.

### 9.4 Gestore del rischio (controlli prima di ogni ordine, tutti con default prudenti modificabili)
- Peso massimo per singola posizione (default 10%) e per tutte le crypto (default 20% del patrimonio dichiarato).
- Importo massimo per ordine (default 500 €) e numero massimo di ordini al giorno.
- **Limite di perdita giornaliera** (default 3% del capitale del bot) e **drawdown massimo** (default 15%) → blocco automatico fino a sblocco manuale.
- Solo ordini **con limite** ("limite eseguibile": prezzo poco sotto il bid in vendita / sopra l'ask in acquisto, scostamento massimo configurabile, default 0,5%).
- Spread massimo e profondità minima del book; salta l'ordine se il mercato è troppo sottile.
- Guardia contro prezzi anomali: se il prezzo si muove più di X% (default 8%) in pochi minuti, sospende le nuove decisioni per N minuti.
- Dati vecchi o orologio sfasato oltre 5 s rispetto all'exchange → nessun ordine.
- Niente leva; solo coppie contro EUR per default (le coppie contro stablecoin generano un evento fiscale e sono disattivate salvo scelta esplicita).
- Ogni ordine ha un ID client univoco (idempotenza dopo riavvii).

### 9.5 Modalità
- **SIMULAZIONE** (default, per ogni exchange): esecuzione simulata nel paper engine; badge e filigrana ambra "SIMULAZIONE" come in KAIRA.
- **REALE** (solo crypto): attivabile solo se (a) il test delle chiavi è riuscito, (b) l'utente ha spuntato "la chiave NON ha il permesso di prelievo", (c) ha completato almeno una simulazione, (d) scrive `ATTIVA` e la password dell'app. Badge rosso "REALE". Disattivabile con un clic.
- **STOP** sempre visibile (come KAIRA): ferma il bot e **annulla gli ordini aperti** del bot sull'exchange; non vende le posizioni. Per ripartire serve un'azione esplicita.

### 9.6 Azioni (broker senza API)
- Il segnale crea un **ordine suggerito**: titolo, acquisto/vendita, quantità, prezzo limite, validità, motivo, stima delle tasse e delle commissioni.
- Avviso via **Telegram** (bot token + chat id dell'utente) e/o **email SMTP**; la UI mostra gli ordini in attesa.
- L'utente lo esegue sul broker e nella UI preme **Eseguito** (inserendo prezzo, quantità e commissioni reali) oppure **Ignora**. Solo allora il portafoglio azioni si aggiorna.
- Avvisi sensibili all'orario: niente ordini suggeriti a mercato chiuso (vengono preparati per l'apertura), avviso se mancano meno di 30 minuti alla chiusura.
- Portafoglio azioni: inserimento manuale e importazione CSV (formato documentato nell'app). Regime predefinito: **amministrato, costo medio ponderato** (broker italiano).

### 9.7 Diario
Ogni decisione del bot e ogni azione manuale (attivazioni, STOP, conferme, modifiche alle regole) viene registrata con data, motivo, dati usati e risultato. Esportabile in CSV.

## 10. Motore fiscale italiano (Core)

- Aliquote per categoria e per **data di realizzo** (crypto 26% fino al 31/12/2025, 33% dal 1/1/2026; EMT in euro 26%); tabella modificabile per future leggi di bilancio.
- Metodo di costo per conto: costo medio ponderato (amministrato; ETF sempre) o LIFO (dichiarativo). Crypto su exchange estero = dichiarativo/LIFO per default.
- Cesti separati: finanziari "redditi diversi", redditi di capitale (guadagni ETF/fondi, dividendi: non compensano), crypto.
- **Zainetto**: minusvalenze per anno e cesto, con scadenza (anno + 4) e avvisi; in amministrato la compensazione segue l'ordine cronologico (perdita compensa solo guadagni successivi).
- Commissioni: deducibili per i titoli, **non** per le crypto.
- Conversione in euro ai cambi BCE delle date di acquisto e vendita.
- Promemoria di fine anno: ultimo giorno utile per avere il regolamento nell'anno (T+2 UE, T+1 USA, crypto fino al 31/12 con attenzione all'UTC).
- In dichiarativo: importo **da accantonare** per le tasse dell'anno.
- Stime annue di bollo 0,2% (azioni) e IC 0,2% (crypto).
- Ogni numero fiscale in UI porta la nota "stima, da verificare con un commercialista" e i punti incerti (USDT, data esecuzione vs regolamento) sono segnalati come tali.

## 11. Simulazioni

- **Backtest**: asset (uno o più), periodo, timeframe, strategia e parametri, capitale, commissioni e slippage configurabili, tasse sì/no. Risultati: curva del capitale vs compra e tieni, rendimento annuo composto, massimo drawdown, Sharpe, percentuale di operazioni vincenti, esposizione media, tasse pagate, elenco operazioni. Opzione di divisione in periodo di prova / periodo di verifica e avviso sul rischio di "ottimizzare sul passato".
- **Paper trading in tempo reale**: stesso motore del bot con esecuzione simulata (ordine con limite eseguito quando il prezzo lo attraversa), saldo virtuale iniziale, azzeramento. Usa le stesse regole di rischio della modalità reale.

## 12. Stime di mercato

Per ogni asset seguito: stato del trend (sopra/sotto SMA200 e pendenza), momentum 1/3/6/12 mesi, RSI, ATR%, volatilità annualizzata, **forbice di prezzo probabile a 1 settimana e 1 mese** al 68% e al 95% (modello log-normale sulla volatilità storica), drawdown dal massimo, distanza dai massimi/minimi a 52 settimane. Crypto in più: Fear & Greed, posizione nel ciclo dell'halving (ultimo aprile 2024, prossimo atteso ~aprile 2028), funding rate se disponibile. Un "semaforo" riassuntivo con spiegazione in parole semplici. Banner fisso: *"Stime statistiche basate sul passato, non previsioni."*

## 13. Interfaccia (stile KAIRA)

**Stile** (dal CSS di KAIRA, `src/ui/app.css:82-136`): solo tema scuro; sfondi `#050507 / #0b0b0f / #121218 / #181822 / #1d1d2a`; bordi `#222230 / #2d2d40`; testo `#f4f4f5 / #d4d4d8 / #a1a1aa`; accento viola `#8b5cf6` (chiaro `#a78bfa`); indaco `#6366f1`; ciano `#06b6d4`; **guadagno `#10b981`**, **simulazione/avviso `#f59e0b`**, **perdita/STOP/reale `#f43f5e`**; gradiente marchio `#4f46e5 → #9333ea → #22d3ee`. Font di sistema: Segoe UI Variable Text/Display, numeri in Cascadia Mono con cifre tabulari. Raggi 6/8/12/16 px, bordi 1 px, transizioni 0,12-0,15 s disattivate con prefers-reduced-motion. Icone SVG inline stile Lucide. Grafici su canvas senza librerie. JavaScript vanilla, nessuna libreria esterna, CSP `default-src 'self'`.

**Layout**: barra laterale 64 px | contenuto | colonna "Mercato live" 320 px (si sovrappone sotto i 1100 px). Barra superiore 56 px con: titolo vista, pillola modalità (SIMULAZIONE ambra / REALE rosso), pillole stato mercati (Milano, NYSE, Crypto 24/7), ultimo aggiornamento, Avvia/Ferma bot. **STOP rosso sempre visibile** in fondo alla barra laterale.

**Viste** (barra laterale):
1. **Pannello** — KPI (valore portafoglio, P&L oggi e totale, liquidità, tasse stimate anno), griglia prezzi con mini-grafici, avvisi (ordini azioni da confermare, scadenze fiscali, blocchi di rischio, dati vecchi), coda del diario.
2. **Crypto** — Connessione (exchange, chiave, segreto, passphrase se serve, Test, checklist permessi, promemoria MiCA, interruttore modalità), Saldi, Watchlist, Regole, Ordini aperti ed eseguiti.
3. **Azioni** — Notifiche (Telegram/email con pulsante di prova), Watchlist, Portafoglio (manuale e CSV), Ordini suggeriti (in attesa / eseguiti / ignorati), stato Borsa e calendario.
4. **Simulazioni** — Backtest (modulo + risultati con grafici) e Paper trading.
5. **Stime** — schede per asset con forbice di prezzo e semaforo.
6. **Diario** — elenco filtrabile, esportazione CSV.
7. **Impostazioni** — limiti di rischio, fisco (regime per conto, zainetto iniziale), sicurezza (password, accesso da rete), avvio automatico (stato dell'attività pianificata), backup, informazioni.

Overlay come KAIRA: pannello Log dal basso, un modale riusato per le conferme, toast (max 4), banner per blocchi e dati vecchi.

**Schizzo del Pannello**
```
┌──┬──────────────────────────────────────────────────────┬──────────────┐
│K │ Pannello   [SIMULAZIONE] Milano●APERTA NYSE○ Crypto● │ MERCATO LIVE │
│▣ ├──────────────────────────────────────────────────────┤ BTC  xx € ▲  │
│₿ │ PORTAFOGLIO xx €  OGGI +xx €  LIQUIDITÀ xx €  TASSE  │ ETH  xx € ▼  │
│▤ │ ┌griglia prezzi + mini grafici────────────────────┐  │ ENI  xx € ▲  │
│⚗ │ └─────────────────────────────────────────────────┘  │ F&G  22      │
│◔ │ AVVISI: ⚠ 2 ordini azioni da confermare              │ Halving +31m │
│☰ │         ⚠ minusvalenze 2022 scadono il 31/12        │              │
│⚙ │ DIARIO (ultime righe)                                │              │
│■ │                                                      │              │
│STOP                                                     │              │
└──┴──────────────────────────────────────────────────────┴──────────────┘
```

## 14. Sicurezza

- Solo `127.0.0.1` per default. Token di sessione nel `<meta>` e header `X-BM-Token`, controllo di Host e Origin, CSP rigida (come KAIRA).
- **Accesso da rete** (telefono/altri PC) disattivato per default; se attivato: password dell'app (hash PBKDF2), cookie HttpOnly, limite tentativi di login, avviso che senza HTTPS conviene una VPN.
- Password dell'app richiesta anche per attivare la modalità reale e per modificare chiavi e limiti di rischio.
- Chiavi API e altri segreti: DPAPI CurrentUser, mai in chiaro su disco, nei log o nelle risposte HTTP.
- Telegram: il bot risponde solo alla chat id configurata.

## 15. Costruzione, installazione, test

- Repository git in `C:\Users\SHC\Desktop\azioni nerv\BotMercati\`.
- `build.ps1`: `dotnet test`, poi `dotnet publish` **self-contained win-x64** di Engine e Desktop in `dist\BotMercati\`.
- `install.ps1` (amministratore): copia in `%LOCALAPPDATA%\BotMercati\app`, crea collegamento sul Desktop e nel menu Start, registra l'attività pianificata (chiede la password dell'utente), aggiunge l'avvio del Desktop all'accesso. `uninstall.ps1` annulla tutto **senza cancellare i dati** salvo richiesta.
- Icona in stile KAIRA (cornice nel gradiente del marchio, fondo `#050507`, simbolo candela/grafico, punto ciano).
- `BotMercati.Engine.exe --selftest`: verifica config, DPAPI, database, porta, raggiungibilità delle fonti dati, ora dell'exchange.
- Test automatici xUnit su indicatori, strategie, rischio, motore fiscale (casi d'esempio della ricerca: LIFO vs costo medio, ETF non compensabili, cesti separati, ordine cronologico in amministrato, scadenza zainetto, aliquota per data), backtester, calendari, paper engine; test dell'API dell'engine con un exchange finto.
- Prima dell'uso reale: almeno una simulazione completa; la checklist di attivazione la impone.
- Operazioni che cambiano il sistema di NERV (attività pianificata, chiave Run, installazione) si fanno **solo con il consenso dell'utente** nella sessione "azioni nerv".

## 16. Lasciato al costruttore

Struttura interna del codice e nomi; schema dettagliato del database; aspetto preciso di ogni pagina entro lo stile descritto; disegno dei grafici canvas; valori di default delle strategie entro gli intervalli indicati; scelta dei pacchetti NuGet di supporto (oltre a `ccxt`, `Microsoft.Web.WebView2`, `Microsoft.Data.Sqlite`, xUnit); formato esatto del CSV di importazione; testi dei messaggi Telegram; ordine di costruzione delle parti.

## 17. Decisioni prese dopo la revisione del costruttore (decisioni del progettista)

Queste regole **prevalgono** su eventuali letture diverse delle sezioni precedenti.

1. **Su quali soldi agisce il bot.**
   - Crypto: il bot opera **solo su un budget del bot** in euro fissato dall'utente nella pagina Crypto (default 0 € finché non lo imposta). Le monete già presenti sull'exchange **non vengono toccate** a meno che l'utente non le assegni esplicitamente al bot (con costo d'acquisto inserito o importato dallo storico dell'exchange; se manca, avviso "costo zero = tasse sull'intero incasso").
   - Azioni: ogni posizione ha un flag **"gestita dal bot"**. Le posizioni importate da CSV sono per default **solo monitorate** (stime, avvisi di revisione a −20%/−35%, scadenze fiscali), senza ordini suggeriti di vendita. Le regole di uscita valgono solo per le posizioni gestite dal bot.
   - Tutti i limiti percentuali (10% per posizione, perdita giornaliera 3%, drawdown 15%) si misurano sul **budget del bot** di quel mercato (crypto e azioni hanno budget separati). Il tetto crypto 20% si misura sul **patrimonio totale dichiarato** in Impostazioni ed è solo un avviso. Il tetto di 500 € è per singolo ordine, in euro.
2. **Timeframe.** Gli indicatori di trend (SMA 50/200, RSI 14, ATR 14, momentum) si calcolano su **candele giornaliere**. Il timeframe orario serve solo come frequenza di controllo per stop e prese di profitto. Obiettivo: poche operazioni (tasse 33% e commissioni crypto non deducibili).
3. **Strategie.** **Una sola strategia per asset**, che "possiede" la posizione. Le regole di uscita della 9.3 valgono solo per la strategia **Trend + ATR**. Le posizioni **PAC** escono solo per ribilanciamento o a mano. Il **ribilanciamento** lavora separatamente su crypto (ordini automatici) e su azioni (ordini suggeriti); non mescola i due mercati.
4. **Stop.**
   - Il bot sorveglia gli stop sul **prezzo live** (non solo a chiusura candela) e, quando scattano, invia un **ordine con limite eseguibile**.
   - In più, per proteggere le posizioni quando NERV è spento o riavvia, per ogni posizione reale piazza sull'exchange uno **stop di emergenza** (stop-limit) a distanza più ampia (default 2× la distanza dello stop normale), se l'exchange lo supporta; altrimenti lo segnala in UI.
   - Il pulsante **STOP** annulla gli ordini di ingresso e di presa di profitto ma **lascia gli stop di emergenza**; un secondo pulsante esplicito (con conferma) li rimuove.
   - Azioni: l'ordine suggerito di acquisto include anche il **prezzo di stop consigliato da impostare sul broker**; gli avvisi su dati ritardati riportano sempre l'orario del dato.
5. **Exchange.** **Un exchange collegato alla volta** nella prima versione (struttura del codice pronta per più exchange). L'adattatore è generico via CCXT e deve verificare a runtime le capacità dell'exchange (ID ordine del cliente, stop-limit, coppie EUR, profondità dello storico) mostrando in UI cosa manca. Lo storico per i backtest si scarica a pagine e si salva nel database (es. Kraken restituisce solo le ultime 720 candele per richiesta: per i backtest lunghi si usano candele giornaliere). La modalità reale si collauda sull'exchange che l'utente sceglierà.
6. **Telegram a due vie, con poteri limitati.** Comandi accettati solo dalla chat id configurata: `/stato`, `/stop` (fermare è sempre consentito), pulsanti **Eseguito** (al prezzo suggerito, correggibile poi in UI) e **Ignora** sugli ordini suggeriti delle azioni. **Non** si possono attivare la modalità reale, sbloccare un blocco di rischio né cambiare limiti da Telegram.
7. **Simulazione e sblocco del reale.** Il paper trading **è** la modalità SIMULAZIONE dell'exchange collegato (un solo portafoglio per exchange). I backtest sono separati e non toccano portafogli. Per attivare REALE servono: almeno **un backtest** della strategia scelta e almeno **7 giorni di SIMULAZIONE** con la stessa strategia e gli stessi limiti, oltre alle condizioni della 9.5.

## 18. Domande aperte per l'utente (non bloccanti)

- ~~Quale exchange crypto usi o vuoi aprire?~~ Deciso (30/11/2026, dopo confronto verificato su registro ESMA, listini e documentazione API): **Bitvavo** come exchange di riferimento (default) per sviluppo, simulazione e collaudo della modalità reale; **OKX UE** (CCXT `myokx`) seconda scelta; Kraken e Coinbase selezionabili. Motivi: MiCA AFM 26/06/2025 passaportata in Italia; commissioni base ~0,15% maker / 0,25% taker (fonti terze concordi, pagina ufficiale non raggiungibile); book BTC-EUR più liquido misurato (~36 M EUR/24h); stop-loss-limit come ordine normale che resta sull'exchange a PC spento; storico daily BTC-EUR dal 08/03/2019; chiavi con permessi View/Trade/Withdraw separati e whitelist IP; SEPA gratuito.
- **Conseguenze tecniche (prevalgono sul piano dove diverso):**
  1. `ClientOrderIds.For(...)` restituisce un **UUID deterministico** (formato 8-4-4-4-12, derivato da SHA-256), non `bm-…`: Bitvavo lo richiede UUID; per OKX l'adattatore toglie i trattini (32 caratteri alfanumerici); Kraken accetta UUID; Coinbase lo passa come `params["client_order_id"]`.
  2. Su tutti gli exchange l'unicità del client id vale solo tra ordini **aperti**: prima di ripetere un invio il bot cerca l'ordine per client id (aperti **e** chiusi) e lo ripete solo se non esiste.
  3. Bitvavo: impostare `options["operatorId"]` (obbligatorio); `fetchMyTrades` richiede il simbolo; **non usare `cancelOrdersAfter`** (cancellerebbe gli stop di emergenza a PC spento); lo stop blocca il saldo (niente OCO).
  4. OKX: gli stop sono "algo order", visibili/cancellabili in CCXT solo con `params["trigger"]=true`; chiavi senza IP vincolato cancellate dopo 14 giorni di inattività; fill via API solo 3 mesi (archiviarli in locale).
  5. Kraken: OHLC via API max 720 candele (per backtest lunghi usare un'altra fonte).
  6. Dati per i backtest: storico daily dell'exchange se sufficiente, altrimenti candele pubbliche di un altro exchange (es. Coinbase BTC-EUR dal 2015) senza conto.

## 19. Decisioni del progettista da far notare all'utente

- C# .NET 8 come KAIRA invece di Python.
- Engine e finestra separati: l'engine gira come attività pianificata all'avvio di Windows (serve la tua password di Windows una volta all'installazione).
- Porta 8790; interfaccia solo sul PC finché non attivi l'accesso da rete.
- Limiti di rischio iniziali: 10% per posizione, 20% crypto totale, 500 € per ordine, −3% al giorno, −15% massimo → blocco.
- Solo coppie contro euro per default (le stablecoin sono un evento fiscale).
- Telegram come canale principale di avviso, email come alternativa.
- Dati azioni da Yahoo Finance (gratis, ritardati ~15 min su Milano).

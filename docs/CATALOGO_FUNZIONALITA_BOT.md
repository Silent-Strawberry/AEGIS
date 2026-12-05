# Catalogo Ordinato delle Funzionalità dai Migliori Bot di Trading Open-Source (Azioni & Crypto)

> **Scopo del documento.** Censimento ragionato dei principali repository open-source di trading algoritmico (azionario, multi-asset, crypto e quantitative analytics), confrontati con lo stato attuale di **AEGIS** (v15, Rust).  
> Ogni funzionalità utile mancante è classificata per **area tematica** e **priorità operativa (P0–P4)**, con **descrizione dettagliata**, stato di integrazione e vincoli di verifica (walk-forward out-of-sample sui 4 universi × ≥2 semi e fiscalità italiana reale: 26% azioni/ETF, 12,5% titoli di Stato, 33% crypto dal 2026, minusvalenze 4 anni).

---

## 1. Repository Open-Source Analizzati

| # | Repository | Classi di Asset | Linguaggio | Punti di Forza Principali |
|---|---|---|---|---|
| 1 | **`nautechsystems/nautilus_trader`** | Azioni, ETF, FX, Futures, Crypto | **Rust** (core) + Python | Parità deterministica backtest↔live, OMS, riconciliazione portafoglio, guardie pre-trade e idempotenza ordini |
| 2 | **`barter-rs/barter-rs`** | Crypto (CEX/DEX) | **100% Rust** | Architettura modulare a crate (`barter-data`, `barter-execution`), WebSocket a bassa latenza, zero Python |
| 3 | **`QuantConnect/Lean`** | Azioni, Opzioni, Futures, FX, Crypto | C# / Python | Gestione corporate actions (split, dividendi, delisting), modelli slippage/fill realistici, broker multi-asset |
| 4 | **`freqtrade/freqtrade`** | Crypto (Spot & Futures) | Python | Protezioni modulari (`CooldownPeriod`, `StoplossGuard`, `MaxDrawdown`, `LowProfitPairs`), Pairlist/Blacklist, Telegram & Webhook, FreqAI |
| 5 | **`jesse-ai/jesse`** | Crypto | Python | Backtest pulito, metriche avanzate (expectancy, serie consecutive, payoff), gestione multi-timeframe |
| 6 | **`hummingbot/hummingbot`** | Crypto (CEX & DEX) | Python / Cython | Order-book execution, limit orders con spread control, arbitraggio/funding rate harvesting, market making |
| 7 | **`Lumiwealth/lumibot`** | Azioni, Opzioni, Crypto, FX | Python | Astrazione broker unificata (Alpaca, IBKR, crypto), ordini limit/bracket, calendario sedute di borsa |
| 8 | **`ranaroussi/quantstats`** & **`pyfolio`** | Multi-asset (Analitica) | Python | Tearsheet istituzionali completi: Ulcer Index, Martin Ratio, Omega, Tail Ratio, VaR/CVaR, Alpha/Beta/Capture, heatmap mensile |
| 9 | **`PyPortfolioOpt`** & **`Riskfolio-Lib`** | Azioni / Portafogli | Python | Hierarchical Risk Parity (HRP), Black-Litterman, shrinkage covarianza Ledoit-Wolf, ottimizzazione CVaR |
| 10 | **`polakowo/vectorbt`** & **`backtrader`** | Multi-asset | Python | Sweep parametrici rapidi, analisi di sensibilità, simulazione ordini condizionati (OCO/bracket) |
| 11 | **`microsoft/qlib`** | Azioni (Quant AI) | Python | Pipeline feature causali cross-sezionali, turnover penalty, valutazione IC/RankIC |
| 12 | **`Drakkar-Software/OctoBot`** | Crypto | Python | Notifiche multicanale, profili preconfigurati, modalità ibrida DCA/trend |

---

## 2. Legenda Stati e Criterio di Ordinamento

Le funzionalità sono ordinate per **impatto su sicurezza e qualità decisionale**, separando nettamente ciò che migliora l'infrastruttura (applicabile subito senza alterare i benchmark v14/v15) da ciò che modifica i segnali di trading (che richiede **obbligatoriamente** verifica walk-forward out-of-sample su `asus-rog`):

- **`[IMPLEMENTATO ORA]`** — Aggiunto al codice Rust di AEGIS con test unitari, retrocompatibile e senza impattare i rendimenti validati v14/v15.
- **`[GIÀ IN AEGIS]`** — Già presente e validato in AEGIS (elencato solo dove serve chiarire la copertura).
- **`[DA VALIDARE WF]`** — Funzionalità di strategia/rischio da testare in walk-forward sui 4 universi × ≥2 semi su `asus-rog` prima di abilitarla di default.
- **`[ROADMAP]`** — Estensione architetturale/broker pianificata (da implementare dopo i test paper su Alpaca/IBKR).

---

## 3. Area 1 — Sicurezza Operativa, Pre-Trade Risk & Esecuzione Broker (Priorità P0)

### 1.1 Guardia Anti-Duplicato / Idempotenza Ordini `[IMPLEMENTATO ORA]`
- **Origine:** `NautilusTrader`, `QuantConnect LEAN`
- **Dove in AEGIS:** `src/live.rs` (`LiveState::duplicate_window_sec`, `is_duplicate_recent`)
- **Descrizione dettagliata:** Impedisce di inviare due volte lo stesso ordine (stesso broker, lato `COMPRA`/`VENDI` e simbolo) all'interno di una finestra temporale configurabile (default **300 secondi / 5 minuti**; `0` per disattivare). Protegge da doppi clic nell'interfaccia, ritentativi HTTP o lag del broker. Se rilevato un duplicato, l'ordine viene marcato `RIFIUTATO` nello storico con motivazione esplicita.

### 1.2 Riconciliazione Portafoglio (Reale vs Obiettivo) `[IMPLEMENTATO ORA]`
- **Origine:** `NautilusTrader`, `QuantConnect LEAN`
- **Dove in AEGIS:** `src/live.rs` (`reconcile`, `ReconcileReport`, `ReconcileItem`, esposto in `live::status()` sotto `"riconciliazione"`)
- **Descrizione dettagliata:** Confronta in tempo reale le posizioni presenti sul conto broker con il portafoglio obiettivo calcolato dal bot, producendo:
  - `capitale_gestito` (cassa + titoli in universo, limitato al `budget`);
  - `drift_totale_l1` (somma degli scostamenti assoluti di peso);
  - `disallineamenti` (conteggio delle posizioni fuori soglia);
  - stato per singolo titolo: `OK`, `DRIFT` (scostamento >2%), `MANCANTE` (peso obiettivo >1% ma non in portafoglio), `IN_USCITA` (in universo ma peso obiettivo 0%), `FUORI_UNIVERSO` (posizioni personali dell'utente che AEGIS non tocca mai).

### 1.3 Ordini Limit con Collar di Slippage (al posto di soli Market Order) `[IMPLEMENTATO ORA]`
- **Origine:** `Hummingbot`, `NautilusTrader`, `LumiBot`
- **Dove in AEGIS:** `src/broker.rs` (`collar_limit_price`, `build_alpaca_order`, `build_bitvavo_order`, `build_ibkr_order`), `src/live.rs` (`limit_collar_bps`), `gui/views/conti.js`
- **Descrizione dettagliata:** Aggiunta opzione `limit_collar_bps` configurabile in *Impostazioni conti* (`0` = ordine a mercato classico; es. `35` = ordine Limit a `+0,35%` in acquisto / `-0,35%` in vendita rispetto al prezzo di riferimento) su tutti e 3 i broker (Alpaca `limit`, IBKR `LMT` con arrotondamento al centesimo, Bitvavo `limit` GTC). Riduce il rischio di slippage anomalo su mid-cap europee e crypto. *Verificato con unit test; da collaudare sui conti paper Alpaca e IBKR.*

### 1.4 Guardia "Fat-Finger" su Deviazione Prezzo & Freschezza Dati `[IMPLEMENTATO ORA]`
- **Origine:** `NautilusTrader`, `QuantConnect LEAN`
- **Dove in AEGIS:** `src/live.rs` (`max_price_dev_pct`, `max_data_age_days`, `check_price_deviation`, `check_data_freshness`), `src/gui_api.rs`, `gui/views/conti.js`
- **Descrizione dettagliata:**
  1. **Fat-Finger Guard (`max_price_dev_pct`, default `8%`, `0` = spento):** se il prezzo live del broker diverge oltre ±X% rispetto all'ultimo prezzo noto dal modello, la proposta viene bloccata come `FAT-FINGER` (non selezionabile per l'invio).
  2. **Stale Data Guard (`max_data_age_days`, default `5` giorni, `0` = spento):** blocca la generazione di nuove proposte se l'ultimo dato della simulazione è più vecchio di `N` giorni di calendario. Verificato con unit test e API HTTP.

### 1.5 Gestione Calendario Sedute & Festività di Borsa `[ROADMAP]`
- **Origine:** `QuantConnect LEAN`, `LumiBot`
- **Dove in AEGIS:** `src/bot.rs`, `src/live.rs`
- **Descrizione dettagliata:** Riconoscimento esplicito delle festività e delle mezze giornate (NYSE/NASDAQ per USA, Xetra/Borsa Italiana/Euronext per Europa), così da non generare proposte o avvisi di dati mancanti nei giorni di chiusura di borsa.

---

## 4. Area 2 — Analitica Istituzionale & Tearsheet (Priorità P1)

### 2.1 Suite Metriche Istituzionali di Rischio e Distribuzione `[IMPLEMENTATO ORA]`
- **Origine:** `QuantStats`, `PyFolio`, `Jesse`
- **Dove in AEGIS:** `src/metrics.rs` (`Metrics`), `src/main.rs` (tabella CLI + JSON backtest per GUI e storico)
- **Descrizione dettagliata:** Estende il set di metriche base (`CAGR`, `Sharpe`, `Sortino`, `Calmar`, `MaxDD`) con indicatori istituzionali che non assumono rendimenti gaussiani:
  - **Ulcer Index (`ulcer_index`):** radice quadratica media dei drawdown percentuali dal picco ($\sqrt{\frac{1}{n}\sum dd_i^2}$); misura sia la profondità sia la durata del "dolore" subito dall'investitore.
  - **Martin Ratio / UPI (`martin_ratio`):** `CAGR / Ulcer Index`, alternativa più severa allo Sharpe per strategie con drawdown prolungati.
  - **Omega Ratio (`omega`):** rapporto tra somma dei guadagni e somma delle perdite rispetto alla soglia 0%, sensibile all'intera distribuzione (code e asimmetria).
  - **Tail Ratio (`tail_ratio`):** `95° percentile / |5° percentile|` dei rendimenti giornalieri (`>1` indica code positive più ampie delle code negative).
  - **VaR 95% e CVaR 95% di Portafoglio (`var_95`, `cvar_95`):** perdita giornaliera al 5° percentile e perdita media nel peggior 5% delle sedute (Expected Shortfall).
  - **Recovery Factor (`recovery_factor`):** `Rendimento totale / |Max Drawdown|`.
  - **Skewness & Excess Kurtosis (`skewness`, `kurtosis`):** misurano asimmetria e presenza di "code grasse" (rischio cigno nero).

### 2.2 Statistiche Operative sui Trade (Expectancy, Payoff, Streak) `[IMPLEMENTATO ORA]`
- **Origine:** `Jesse`, `Freqtrade`, `QuantStats`
- **Dove in AEGIS:** `src/metrics.rs` (`add_trades`), `src/main.rs` (JSON backtest)
- **Descrizione dettagliata:**
  - **Payoff Ratio (`payoff_ratio`):** guadagno medio % diviso perdita media % (`avg_win / |avg_loss|`).
  - **Expectancy (`expectancy`):** valore atteso % per singola operazione chiusa (`win_rate * avg_win + (1 - win_rate) * avg_loss`).
  - **Max Consecutive Wins / Losses (`max_consec_wins`, `max_consec_losses`):** serie massima di trade vincenti e perdenti consecutivi, cruciale per valutare la sostenibilità psicologica della strategia.

### 2.3 Metriche Relative al Benchmark (Alpha, Beta, IR, Up/Down Capture) `[IMPLEMENTATO ORA]`
- **Origine:** `PyFolio`, `QuantStats`, `QuantConnect LEAN`
- **Dove in AEGIS:** `src/metrics.rs` (`BenchmarkStats`, `vs_benchmark`), `src/main.rs` (`"vsIndice"` nel JSON backtest)
- **Descrizione dettagliata:** Confronta la serie giornaliera di AEGIS con il benchmark (`SPY`, `EXSA.DE`, `BTC-USD`):
  - **Beta** e **Correlazione** verso il mercato;
  - **Alpha annualizzato** (Jensen);
  - **Tracking Error** e **Information Ratio** (rendimento attivo annualizzato diviso tracking error);
  - **Up Capture Ratio** e **Down Capture Ratio** (quanto AEGIS cattura dei rialzi vs dei ribassi del mercato: un Down Capture `< 1.0` certifica la natura difensiva).

### 2.4 Heatmap Mensile dei Rendimenti in GUI `[IMPLEMENTATO ORA]`
- **Origine:** `QuantStats`, `PyFolio`
- **Dove in AEGIS:** `src/metrics.rs` (`Metrics::monthly`), `src/main.rs` (`"mensili"` nel JSON backtest), `gui/views/laboratorio.js`
- **Descrizione dettagliata:** Tabella Anno × Mese (Gen–Dic + Totale Anno) con celle colorate in verde/rosso proporzionalmente al rendimento nella pagina *Backtest e verifiche*.

---

## 5. Area 3 — Osservabilità, Alerting & Automazione (Priorità P1)

### 3.1 Notifiche Esterne Opt-In (Webhook JSON / Discord / Telegram) `[IMPLEMENTATO ORA]`
- **Origine:** `Freqtrade`, `OctoBot`, `Hummingbot`
- **Dove in AEGIS:** `src/notify.rs`, collegato in `src/live.rs` (`propose`, `kill`), ignorato in `.gitignore` (`notifiche_aegis.json`)
- **Descrizione dettagliata:** Permette di ricevere avvisi immediati fuori dal browser quando:
  - il bot prepara nuove proposte reali da approvare (`on_proposals`);
  - viene attivato il Kill-Switch (`on_kill_switch`, bypassa sempre il rate-limit);
  - scatta il Crash Guard (`on_crash_guard`);
  - si verifica un errore di ciclo/broker (`on_errors`) o termina un nuovo studio (`on_study`).
  - **Sicurezza:** completamente **spento di default**. Si attiva solo creando il file locale `notifiche_aegis.json` (escluso da git). Timeout HTTP breve (4s) e rate-limit anti-spam (`min_interval_sec`), così da non bloccare mai il ciclo operativo.

#### Esempio di `notifiche_aegis.json` (opzionale, solo locale)
```json
{
  "enabled": true,
  "webhook_url": "https://discord.com/api/webhooks/...",
  "telegram_token": "",
  "telegram_chat_id": "",
  "min_interval_sec": 60,
  "on_proposals": true,
  "on_kill_switch": true,
  "on_crash_guard": true,
  "on_errors": true,
  "on_study": false
}
```

---

## 6. Area 4 — Gestione Rischio, Protezioni Dinamiche & Universo (Priorità P2)

### 4.1 Blacklist Esplicita Titoli nell'Universo `[IMPLEMENTATO ORA]`
- **Origine:** `Freqtrade` (`StaticPairList` / `Blacklist`)
- **Dove in AEGIS:** `src/config.rs` (`Universe::blacklist`, `Universe::active_symbols()`)
- **Descrizione dettagliata:** Consente di escludere rapidamente uno o più simboli (es. titolo sotto OPA, sospeso, in ristrutturazione o prossimo al delisting) aggiungendoli a `blacklist = ["SIMBOLO"]` nella sezione `[universe]` del file `.toml`, senza dover modificare o perdere la lista storica principale dell'universo.

### 4.2 Protezioni Modulari stile Freqtrade (`CooldownPeriod`, `StoplossGuard`, `LowProfitPairs`) `[COOLDOWN & STOPLOSSGUARD IMPLEMENTATI OPT-IN — VALIDATI WF]`
- **Origine:** `Freqtrade`
- **Dove in AEGIS:** `src/engine.rs` (`stop_cooldown_days`, `stoploss_guard_n`), `src/config.rs`, `src/optimize.rs` (`--esplora-nuove`), `gui/views/laboratorio.js`
- **Descrizione dettagliata:**
  - **Cooldown configurabile post-stop (`stop_cooldown_days`) `[IMPLEMENTATO OPT-IN]`:** blocca il riacquisto di un titolo uscito per stop-loss per `N` sedute (default `0`).
  - **StoplossGuard globale (`stoploss_guard_n`) `[IMPLEMENTATO OPT-IN]`:** se scattano `≥ N` stop-loss nelle ultime 20 sedute, dimezza l'esposizione per 10 sedute (default `0`). Verificato in `aegis verifica` (zero look-ahead).
  - **LowProfitPairs `[ROADMAP]`:** blocco temporaneo sui titoli che hanno generato perdite ripetute negli ultimi `M` mesi.

### 4.3 Filtro Liquidità / Volume Minimo Dinamico (Pairlist Filter) `[IMPLEMENTATO OPT-IN]`
- **Origine:** `Freqtrade` (`VolumePairList`), `QuantConnect LEAN` (`CoarseUniverseSelection`)
- **Dove in AEGIS:** `src/panel.rs` (`dollar_vol20` causale), `src/engine.rs` (`min_dollar_vol`), `gui/views/laboratorio.js`
- **Descrizione dettagliata:** Esclude dalle nuove entrate i titoli la cui media a 20 sedute del controvalore giornaliero (`Close × Volume`) è sotto `min_dollar_vol` (default `0` = spento). Verificato in `aegis verifica` (zero look-ahead).

---

## 7. Area 5 — Ottimizzazione Portafoglio, Strategie Azioni & Crypto (Priorità P3–P4)

### 5.1 Hierarchical Risk Parity (HRP) & Covariance Shrinkage `[IMPLEMENTATO OPT-IN — DA VALIDARE WF]`
- **Origine:** `PyPortfolioOpt`, `Riskfolio-Lib`
- **Dove in AEGIS:** `src/engine.rs` (`hrp_weights_from_cov`, `hrp_weights_panel`, parametro `hrp_blend`), `src/config.rs`, `gui/views/laboratorio.js`
- **Descrizione dettagliata:** Implementato il calcolo **HRP** completo (López de Prado 2016: matrice delle distanze $d_{ij} = \sqrt{0.5(1 - \rho_{ij})}$, clustering gerarchico single-linkage, ordinamento quasi-diagonale e bisezione ricorsiva a varianza inversa su finestra 120 sedute) con blending opt-in `hrp_blend ∈ [0.0, 1.0]` (default `0.0` = pesi classici v15). Verificato con unit test di diversificazione su coppie correlate.

### 5.2 Filtro Eventi Societari / Earnings Guard (Azioni) `[ROADMAP]`
- **Origine:** `QuantConnect LEAN`, `LumiBot`
- **Dove in AEGIS:** `src/data.rs`, `src/live.rs`
- **Descrizione dettagliata:** Evita di aprire nuove posizioni (o segnala un avviso in *Impostazioni conti*) nei 2 giorni precedenti la pubblicazione delle trimestrali (rischio gap overnight ±15%).

### 5.3 Strategie Dedicated Crypto (al posto del solo Momentum Equity adattato) `[DA VALIDARE WF]`
- **Origine:** `Freqtrade`, `Jesse`, `Hummingbot`
- **Dove in AEGIS:** `aegis_crypto.toml`, `src/engine.rs`
- **Descrizione dettagliata:** Dai benchmark v14/v15 risulta che la strategia azionaria adattata alle crypto (`aegis_crypto.toml`) fa ~12,5% WF contro ~29% netto di BTC buy-and-hold (complice l'aliquota italiana 2026 al **33%** e l'alta correlazione tra altcoin). Dai bot crypto open-source emergono 3 migliorie mirate da testare in WF:
  1. **Regime BTC-centrico + Dominance / Breadth 24/7:** allocare su altcoin solo quando BTC è sopra SMA200 *e* la forza relativa altcoin/BTC è positiva; altrimenti restare su BTC o EUR/stablecoin.
  2. **Volatility Breakout / Donchian Trend-Following lento** (stile Jesse) con ribilanciamento meno frequente per minimizzare il 33% di tasse sulle rotazioni intermedie.
  3. **DCA Dinamico basato su Fear & Greed / Drawdown BTC** (stile OctoBot) come opzione alternativa per accumulo a bassa rotazione fiscale.

---

## 8. Validazione Walk-Forward su `asus-rog` (4 Universi × 2 Semi, 2000 Prove)

Confronto out-of-sample (05/12/2026) tra baseline v15 (`v16base`) e ricerca estesa `--esplora-nuove` (`v16extra`: `hrp_blend`, `stop_cooldown_days`, `stoploss_guard_n`):

| Universo (media 2 semi) | Baseline v15 | Con `--esplora-nuove` | Esito |
|---|---|---|---|
| **Europa** (`eu`, bench netto `+7,21%`) | CAGR `+9,86%`, Sharpe `0,64`, DD `-28,4%` | CAGR `+9,85%`, Sharpe `0,65`, DD **`-26,4%`** | Pari CAGR, **-2,0 pt DD** |
| **Europa controllo** (`eu_ctrl`) | CAGR `+9,08%`, Sharpe `0,62`, DD `-29,5%` | CAGR `+9,13%`, Sharpe `0,64`, DD **`-26,1%`** | Pari CAGR, **-3,4 pt DD** |
| **USA default** (`main`, bench netto `+12,26%`) | CAGR `+17,26%`, Sharpe `0,87`, DD `-27,8%` | CAGR `+16,61%`, Sharpe `0,85`, DD `-28,4%` | Leggermente inferiore (-0,65 pt) |
| **USA bilanciato** (`bias`) | CAGR `+8,58%`, Sharpe `0,60`, DD `-24,9%` | CAGR `+8,41%`, Sharpe `0,60`, DD `-24,3%` | Quasi pari (-0,17 pt CAGR, -0,6 pt DD) |

**Conclusione:** tutti i nuovi parametri restano **opt-in (default `0`, v15 invariata)**; `--esplora-nuove` resta disponibile per profili difensivi su Europa interessati a ridurre il drawdown di 2–3 punti a parità di CAGR.

---

## 9. Riepilogo Rapido: Cosa è già Pronto vs Prossimi Passi

| Priorità | Elemento | Stato | Azione / Verifica |
|---|---|---|---|
| **P0** | Guardia anti-duplicato ordini (`src/live.rs`) | `[IMPLEMENTATO ORA]` | Testato con `cargo test` |
| **P0** | Riconciliazione portafoglio reale vs modello (`src/live.rs`) | `[IMPLEMENTATO ORA]` | Testato con `cargo test`, esposto in `/api/reale` |
| **P1** | Metriche tearsheet istituzionali + Alpha/Beta/Capture (`src/metrics.rs`) | `[IMPLEMENTATO ORA]` | Testato con `cargo test`, incluso in CLI e JSON GUI |
| **P1** | Notifiche esterne opt-in Webhook/Discord/Telegram (`src/notify.rs`) | `[IMPLEMENTATO ORA]` | Testato con `cargo test`, spento di default |
| **P2** | Blacklist simboli in `[universe]` (`src/config.rs`) | `[IMPLEMENTATO ORA]` | Retrocompatibile con tutti i `.toml` |
| **P0** | Ordini Limit con collar (`src/broker.rs`, `src/live.rs`, GUI) | `[IMPLEMENTATO ORA]` | Testato con `cargo test`; pronto per paper Alpaca & IBKR |
| **P1** | GUI: metriche istituzionali + `vsIndice` + tabella riconciliazione | `[IMPLEMENTATO ORA]` | Integrato in `laboratorio.js` e `conti.js` |
| **P2–P3** | `stop_cooldown_days` (Freqtrade) + `hrp_blend` (PyPortfolioOpt) | `[IMPLEMENTATO OPT-IN]` | Default 0 (v15 intatta); benchmarkato su backtest/WF |
| **P4** | Strategie Crypto dedicate (33% fisco) & StoplossGuard globale | `[DA VALIDARE WF]` | Da calibrare su `asus-rog` (4 universi × ≥2 semi) |

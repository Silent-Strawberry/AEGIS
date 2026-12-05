# Biblioteca di Economia, Blog Quantitativi, Strategie dei Guru e Cross-Check Intermarket

> **Scopo.** Raccolta strutturata dei migliori libri di economia/finanza/trading quantitativo, dei principali blog di ricerca, dei piani operativi storici vincenti e dell'analisi **Intermarket (John Murphy)**, tradotti direttamente nei moduli **Copia Strategie dei Maestri (`/api/maestri`)** e **Cross-Check tra Mercati (`/api/crosscheck`)** di AEGIS.

---

## 1. I Libri Fondamentali di Economia, Finanza e Trading Quantitativo

| Autore | Libro | Principio Chiave Azionabile | Traduzione in AEGIS |
|---|---|---|---|
| **Benjamin Graham** | *The Intelligent Investor* | Margine di sicurezza, Mr. Market come servitore emotivo | Esecuzione sistematica senza emozioni, difesa drawdown |
| **Warren Buffett & Charlie Munger** | *Lettere agli Azionisti* / *Poor Charlie's Almanack* | Qualità/Moat, basso turnover, differimento fiscale | `tax_hold`, `hold_buffer`, Portafoglio Modello **Buffett/Munger Quality** |
| **Ernest Chan** | *Quantitative Trading* / *Algorithmic Trading* | Costi/slippage reali, trappole backtest, data hygiene | `costs`, `stress.rs`, `data_quality_audit` |
| **Robert Carver** | *Systematic Trading* | Volatility targeting, diversificazione multi-regola, zero overfitting | `target_vol`, ensemble multi-parametro, `hrp_blend` |
| **Andreas Clenow** | *Stocks on the Move* / *Following the Trend* | Momentum azionario pesato per `R²` del trend + filtro indice SMA200 | `R2_126`, `w_quality`, `regime_slow` |
| **Gary Antonacci** | *Dual Momentum Investing* | Momentum relativo + filtro assoluto (se negativo → rifugio/cash) | `rel_lookback`, `safe_haven`, Portafoglio Modello **Dual Momentum** |
| **Mark Minervini** | *Trade Like a Stock Market Wizard* | **Stage 2 Trend Template** + **VCP** (contrazione volatilità) | `masters_checklist`, `vcp_ratio`, Portafoglio Modello **Minervini** |
| **William O'Neil** | *How to Make Money in Stocks* | **CAN SLIM**: leadership di settore, nuovi massimi, direzione mercato (`M`) | `w_ind`, `w_high`, `MarketInternals`, Screener Leader |
| **Ray Dalio** | *Principles* / *All Weather* | Bilanciamento del rischio tra regimi macro, decorrelazione (*Holy Grail*) | **HRP** (`hrp_blend`), `PortfolioHealth` (HHI/Correlazione), Portafoglio **Dalio** |
| **Howard Marks** | *The Most Important Thing* / *Mastering the Market Cycle* | Pendolo del sentiment, controllo del rischio di coda, secondo livello di pensiero | `cvar_95`, `tail_ratio`, `max_ext_sma200`, `Fear & Greed` |
| **John Murphy** | *Intermarket Analysis* | Nessun mercato vive isolato: legami Azioni ↔ Bond ↔ Dollaro ↔ VIX ↔ Crypto | Modulo **Cross-Check tra Mercati (`/api/crosscheck`)** |
| **Marcos López de Prado** | *Advances in Financial Machine Learning* | **HRP** (dendrogramma senza inversione covarianza), validazione out-of-sample rigorosa | `hrp_weights_from_cov`, walk-forward + bagging |

---

## 2. I Migliori Blog e Fonti di Ricerca Quantitativa

1. **Quantpedia (`quantpedia.com`):** enciclopedia di strategie accademiche tradotte in regole testabili (momentum, quality, seasonality, volatility targeting).
2. **Alpha Architect (`alphaarchitect.com`):** ricerca applicata su *Quantitative Value*, *Quantitative Momentum*, finanza comportamentale e impatto fiscale reale.
3. **AQR Insights (`aqr.com/Insights`):** studi istituzionali di Cliff Asness & co. su *Quality Minus Junk (QMJ)*, *Time Series Momentum*, *Risk Parity* e costi di turnover.
4. **Ernest Chan Blog & Robot Wealth:** focus pratico su errori di backtest, slippage, regimi e gestione del rischio retail.

---

## 3. I 5 Piani Operativi Vincenti Replicati in AEGIS («Copia Strategie dei Maestri»)

Nella sezione **Copia Strategie dei Migliori Trader** (`GET /api/maestri`, visibile in *Segnali e stime*), AEGIS applica in tempo reale sui dati del mercato attivo **5 portafogli modello quantitativi** (a scopo di studio, confronto e ispirazione — sempre in sola analisi/simulazione):

1. **Warren Buffett / Charlie Munger (Quality Compounder):** seleziona titoli sopra SMA200 con `Buffett ≥ 2/3` (`R² ≥ 0,40`, volatilità `≤ 35%`, drawdown 52s `≥ -25%`) e zero trappole, pesati inversamente alla volatilità. Ideale per minimizzare turnover e tasse italiane (26%).
2. **Mark Minervini (Stage 2 Leader + VCP):** seleziona solo leader in `Stage 2 (≥ 4/5)` senza trappole, privilegiando i setup con contrazione di volatilità (`VCP < 0,75`).
3. **Gary Antonacci (Dual Momentum):** sceglie i top 5 per momentum composito `12-1m + 6m` che rispettano il filtro assoluto (`mom 6m > 0` e sopra SMA200); se il mercato è negativo, segnala `100% Liquidità / Rifugio`.
4. **Ray Dalio (Risk Parity / HRP):** seleziona fino a 8 titoli sani sopra SMA200 e li pesa tramite **Hierarchical Risk Parity (HRP)** sulla matrice di covarianza a 120 sedute, massimizzando la decorrelazione.
5. **Turtle Traders (Donchian Breakout + Sizing ATR):** seleziona titoli sopra SMA200 vicini (entro `-3%`) ai massimi a 20 o 55 sedute (`hi20`/`hi55`), pesati inversamente all'ATR (`1 / ATR%`).

---

## 4. Analisi Intermarket (Cross-Check tra Mercati — John Murphy)

Nessun mercato si muove nel vuoto. Il nuovo modulo **Cross-Check tra Mercati** (`GET /api/crosscheck`, visibile in *Panoramica*) incrocia automaticamente **Europa (`EXSA.DE`)**, **USA (`SPY`)**, **Crypto (`BTC-USD`)** e **VIX**:

- **Rotazione di Capitale (1M e 3M):** confronta i rendimenti dei 3 benchmark per individuare dove stanno ruotando i flussi istituzionali (es. rotazione difensiva/geografica da USA verso Europa).
- **Correlazioni Rolling (60 sedute):** misura la correlazione reale su date comuni tra `Europa ↔ USA`, `USA ↔ Crypto` ed `Europa ↔ Crypto`. Quando la correlazione sale verso `> 0,75`, il rischio sistemico è elevato (diversificazione geografica ridotta).
- **Segnali Intermarket & Divergenze:**
  - *Risk-On Globale:* tutti i mercati sopra SMA200, VIX < 20.
  - *Divergenza Liquidità (Crypto in CRISI + Azionario in tenuta):* la liquidità speculativa si sta drenando prima dagli asset ad alto beta (Crypto), campanello d'allarme per l'azionario growth.
  - *Rotazione Geografica (es. Europa RISK-ON vs USA RISK-OFF):* preferenza relativa per il mercato con regime e breadth più sani.

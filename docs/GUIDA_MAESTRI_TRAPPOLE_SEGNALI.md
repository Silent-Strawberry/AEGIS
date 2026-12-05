# Guida Operativa: I Maestri del Trading, le Trappole da Evitare e i Segnali di Mercato in AEGIS

> **Scopo.** Sintesi ragionata e quantitativa delle migliori pratiche di **Warren Buffett, Charlie Munger, Mark Minervini, Paul Tudor Jones, Stanley Druckenmiller, Jesse Livermore, Jim Simons, Ed Thorp, Ray Dalio, Howard Marks e Richard Dennis (Turtle Traders)**, mappata direttamente sui meccanismi e sugli indicatori reali di **AEGIS**.

---

## 1. I Principi dei Grandi Investitori e Trader (Tradotti in Regole Oggettive)

| Maestro | Filosofia Centrale | Traduzione Quantitativa | Come vive in AEGIS |
|---|---|---|---|
| **Warren Buffett & Charlie Munger** | *Regola #1: mai perdere soldi.* Qualità/Moat, margine di sicurezza, basso turnover per non regalare interessi composti al fisco | Quality Factor (trend regolare con alto `R²`, bassa volatilità, drawdown contenuto), bassa rotazione e tenuta fiscale | `tax_hold` (tenuta fiscalmente consapevole), `hold_buffer`, `w_quality`, `w_low_vol`, **Checklist Buffett/Munger** in `analizza` e *Segnali e stime* |
| **Mark Minervini & Stan Weinstein** | Comprare solo leader istituzionali in **Stage 2** (trend rialzista confermato) | **Stage 2 Trend Template**: `Prezzo > SMA200`, `SMA200 in salita`, `EMA20 > EMA50`, prezzo entro `-25%` dal max 52 settimane, forza relativa 6m positiva | **Score Minervini Stage 2 (0–5)** in `analizza` e *Segnali e stime*, `trend_filter`, `min_confirm`, `w_high` |
| **Paul Tudor Jones** | Difesa assoluta del capitale e asimmetria rischio/rendimento | **Regola della SMA200** (mai restare esposti al 100% sotto la media a 200 giorni), stop rigidi | `regime_slow` (benchmark vs SMA200), `cat_stop`, `atr_stop_mult`, `crash_guard` |
| **Stanley Druckenmiller & Jesse Livermore** | *Mai mediare al ribasso.* Tagliare le perdite presto, scalare sui vincitori | Pyramiding solo su posizioni in profitto e ancora forti; blocco su titoli in caduta libera | `pyr_trigger` / `pyr_boost`, **Red Flag Falling Knife** in `analizza` e *Segnali e stime* |
| **Jim Simons (Renaissance) & Ed Thorp** | Vantaggi statistici deboli ma persistenti, diversificazione, Kelly frazionario, zero overfitting | Regressione logistica online out-of-sample, walk-forward + bagging, Kelly dimezzato, costi/slippage reali | `model.rs` (`P(rel)`), `optimize.rs` (walk-forward + bagging), `prob.rs` (mezza Kelly), `stress.rs` (`aegis verifica`) |
| **Ray Dalio & Howard Marks** | Decorrelazione (*Holy Grail*), controllo del rischio di coda e del pendolo del sentiment | Risk Parity / **Hierarchical Risk Parity (HRP)**, limiti di concentrazione per cluster/settore, controllo CVaR | `hrp_blend` (HRP su covarianza 120g), `cluster_cap_*`, `cvar_95` e `ulcer_index` in `metrics.rs` |
| **Richard Dennis (Turtle Traders)** | Breakout oggettivi con volume e position sizing normalizzato per volatilità | Breakout Donchian 20/55 sedute con volume relativo > 1,3×, pesi inversi alla volatilità (`vol_power`), stop su ATR | `fast_entry` (`hi20`/`hi55`), `vol_power`, `atr_stop_mult` |

---

## 2. Le 12 Trappole Mortali del Trading (e come AEGIS le Neutralizza)

1. **Disposition Effect (vendere presto i vincitori e tenere i perdenti)**
   - *La trappola:* la psicologia umana spinge a incassare piccoli guadagni per paura e a tenere titoli in perdita sperando che "tornino in pari".
   - *Difesa AEGIS:* esecuzione sistematica con isteresi (`hold_buffer`), `tax_hold` sui vincitori, `lock_trail` e stop oggettivi (`cat_stop`/`atr_stop_mult`).
2. **Falling Knife & Mediare al Ribasso**
   - *La trappola:* comprare un titolo che ha perso il 40% "perché ormai è a sconto", finendo intrappolati in un crollo strutturale (es. MPS, Saipem).
   - *Difesa AEGIS:* `trend_filter` (solo sopra SMA200) + **Red Flag `FALLING KNIFE / VALUE TRAP`** automatica su ogni titolo sotto SMA200 con drawdown > -30% e momentum negativo.
3. **Value Trap**
   - *La trappola:* titoli apparentemente economici ma con business in declino cronico.
   - *Difesa AEGIS:* combinazione di momentum multi-orizzonte (`12-1m`, `6m`, `3m`) + qualità del trend (`R²`, `ER20`).
4. **Comprare sull'Euforia (Estensione Parabolica)**
   - *La trappola:* entrare su un titolo già salito in verticale (+40%/+60% sopra la SMA200, RSI > 75) proprio prima del rientro verso la media.
   - *Difesa AEGIS:* **Red Flag `EUFORIA / ESTENSIONE`** + nuovo parametro opt-in **`max_ext_sma200`** (blocca nuove entrate sopra +X% dalla SMA200) + `w_rev_1m` (leggero reversal a 1 mese).
5. **Whipsaw nei Mercati Laterali**
   - *La trappola:* continui falsi breakout che bruciano capitale in stop-loss e commissioni.
   - *Difesa AEGIS:* Efficiency Ratio di Kaufman (`ER20`), `stop_cooldown_days` (opt-in), `stoploss_guard_n` (opt-in) e **Red Flag `WHIPSAW / TREND SPORCO`** quando `ER20 < 0,15`.
6. **Overtrading & Erosione Fiscale (Fisco Italiano 26% / 33%)**
   - *La trappola:* ruotare troppo spesso paga commissioni e anticipa il 26% (azioni/ETF) o il **33% (crypto dal 2026)**, distruggendo l'interesse composto.
   - *Difesa AEGIS:* ribilanciamento periodico, `hold_buffer`, `min_trade_frac`, `tax_hold`, `resize_held` e simulazione fiscale reale con zainetto 4 anni.
7. **Overfitting & Data Snooping**
   - *La trappola:* trovare parametri "perfetti" sul passato che crollano il giorno dopo in reale.
   - *Difesa AEGIS:* walk-forward rigoroso su finestre biennali, bagging su 3 sotto-universi casuali al 70%, verifica sui parametri vicini, ensemble di 5–10 set e controllo su universi alternativi × ≥2 semi.
8. **Survivorship Bias**
   - *La trappola:* testare solo sui vincitori di oggi (es. NVDA, ASML) ignorando i titoli falliti o delistati.
   - *Difesa AEGIS:* validazione obbligatoria sugli universi di controllo (es. Europa senza top 6 vincitori, USA bilanciato) + shrinkage bayesiano del drift in `analysis.rs`.
9. **Look-Ahead Bias**
   - *La trappola:* usare informazioni future (es. chiusura di oggi per comprare all'apertura di oggi, o split futuri).
   - *Difesa AEGIS:* segnale alla chiusura → esecuzione all'apertura successiva, stop sul minimo giornaliero, test automatico `aegis verifica` (troncamento futuro → `diff equity 0.0e0`).
10. **Concentrazione Nascosta (Falsa Diversificazione)**
    - *La trappola:* avere 8 titoli in portafoglio che sono tutti semiconduttori/tech e crollano insieme.
    - *Difesa AEGIS:* clustering dinamico per settori/correlazione a 120 giorni (`cluster_cap_*`), tetto `max_weight` e opzione **HRP (`hrp_blend`)**.
11. **Trappole di Liquidità & Slippage sui Market Order**
    - *La trappola:* mandare ordini a mercato su mid-cap poco liquide o altcoin subendo esecuzioni lontane dal prezzo visto.
    - *Difesa AEGIS:* ordini **Limit con collar di slippage** (`limit_collar_bps`), **Fat-Finger Guard** (`±8%`), **filtro liquidità dinamico** (`min_dollar_vol`).
12. **Rischio di Coda / Black Swan (Cigno Nero)**
    - *La trappola:* affidarsi solo a media e varianza (Sharpe) ignorando crolli rapidi stile marzo 2020.
    - *Difesa AEGIS:* **Crash Guard** fisso (`-12%` in 10 sedute → esposizione 20%), beni rifugio, metriche di coda (**CVaR 95%**, **Tail Ratio**, **Ulcer Index**, **Omega Ratio**) e **Kill-Switch** immediato.

---

## 3. Segnali di Mercato & Andamento: Come Leggere il Polso del Mercato

1. **Regime Strutturale (`SMA200` + `EMA20/50` sull'indice):** finché l'indice (`EXSA.DE` / `SPY` / `BTC-USD`) è sopra la SMA200, il vento è a favore (*Paul Tudor Jones*). Sotto la SMA200 la priorità passa da "guadagnare" a "sopravvivere".
2. **Market Breadth (`% titoli sopra EMA50`):** misura la salute interna del mercato. Se l'indice sale ma la breadth scende sotto il 40–45%, il rialzo è trainato da pochissimi titoli (fragilità strutturale).
3. **Volatilità Implicita (`VIX`) & Realizzata:** picchi improvvisi indicano panico; in AEGIS il VIX concorre al regime composito (mentre come trigger isolato del crash guard è stato scartato perché generava falsi allarmi costosi).
4. **Leadership & Vicinanza ai Massimi 52 Settimane:** i veri leader di mercato mantengono forza relativa superiore al benchmark e restano entro il 15–25% dai massimi annuali (*Minervini*).
5. **Sentiment Crypto (`Fear & Greed`) & Regime BTC:** nel mercato crypto la correlazione nei ribassi converge verso 1; se BTC è in `CRISI` / sotto SMA200 e la breadth è < 20%, la difesa primaria è la liquidità in EUR.

---

## 4. Miglioramenti Aggiunti in AEGIS da Questo Studio

- **Checklist dei Maestri (`masters_checklist`)** in `src/analysis.rs`, CLI `aegis analizza <TITOLO>` e GUI *Segnali e stime*: calcola per ogni titolo **Minervini Stage 2 (0–5)**, **Qualità Buffett/Munger (0–3)**, **VCP (`vol 10g/60g`)**, **Position Sizer 1% Risk (stop 2×ATR)**, **Trend Guard Tudor Jones** e i **Red Flags automatici** (Falling Knife, Euforia/Estensione, Whipsaw, Volatilità estrema, Basso edge).
- **Screener Maestri (`GET /api/screener`)** + **Salute Interna del Mercato (`MarketInternals`)** + **Rischio & Diversificazione Portafoglio (`PortfolioHealth`, Beta, Open Stop Risk, Stress Test -10%/-20%/-35%/+15%)** + **Audit Qualità Dati** in *Segnali e stime* e in `aegis segnali`.
- **Quadro Sinottico Multi-Mercato (`aegis stato`)**: panoramica immediata in 1 comando di Europa, USA e Crypto (regime, % SMA200, % Stage 2, % Falling Knife, divergenze e Top 3 Leader VCP).
- **Filtro Anti-Estensione (`max_ext_sma200`, opt-in, default `0.0`)** in `src/config.rs` / `src/engine.rs` / `gui/views/laboratorio.js`: blocca le nuove entrate sui titoli estesi oltre `+X%` sopra la SMA200 (verificato in `aegis verifica` con zero look-ahead).

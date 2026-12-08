//! Configurazione di AEGIS: universo titoli, costi, tasse e parametri della strategia.
//! Tutto e' serializzabile in `aegis.toml`; i valori mancanti prendono i default calibrati.

use serde::{Deserialize, Serialize};
use std::path::Path;

/// Parametri della strategia (quelli che l'ottimizzatore calibra).
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
#[serde(default)]
pub struct Params {
    /// Numero di titoli in portafoglio.
    pub top_n: usize,
    /// Ogni quanti giorni di borsa ribilanciare.
    pub rebalance_days: usize,
    /// Isteresi: un titolo gia' in portafoglio resta finche' il suo rank <= top_n * hold_buffer.
    pub hold_buffer: f64,

    // --- pesi dei fattori nello score composito (z-score cross-sezionali) ---
    pub w_mom_12_1: f64,
    pub w_mom_6: f64,
    pub w_mom_3: f64,
    /// Reversal di breve (rendimento 1 mese, peso tipicamente negativo).
    pub w_rev_1m: f64,
    /// Qualita' del trend: R^2 della regressione log-prezzo e efficiency ratio.
    pub w_quality: f64,
    /// Bassa volatilita' (peso positivo = preferisce titoli meno volatili).
    pub w_low_vol: f64,
    /// Peso del modello probabilistico (regressione logistica online).
    pub w_model: f64,
    /// Momentum del settore (0 = non usato).
    pub w_ind: f64,
    /// Vicinanza al massimo a 52 settimane (0 = non usato).
    pub w_high: f64,

    /// Richiede prezzo > SMA200 per entrare.
    pub trend_filter: bool,
    /// Score composito minimo per entrare.
    pub min_score: f64,

    /// 0 = pesi uguali, 1 = pesi inversamente proporzionali alla volatilita'.
    pub vol_power: f64,
    /// Esponente sullo score (0 = ignora lo score nel peso).
    pub score_power: f64,
    pub max_weight: f64,
    /// Volatilita' annua obiettivo del portafoglio (0 = disattivato).
    pub target_vol: f64,
    pub max_exposure: f64,

    // --- regime di mercato ---
    pub use_regime: bool,
    pub exp_neutral: f64,
    pub exp_risk_off: f64,
    pub exp_crisis: f64,
    /// Ribilancia subito se il regime peggiora (invece di aspettare il ribilanciamento).
    pub regime_trigger: bool,

    // --- uscite ---
    /// Trailing stop = massimo dall'ingresso - k * ATR14 (0 = disattivato).
    pub atr_stop_mult: f64,
    /// Freno drawdown: se il drawdown supera questa soglia l'esposizione si dimezza (0 = off).
    pub dd_brake: f64,

    /// Parcheggia la quota non investita nei beni rifugio con trend positivo.
    pub safe_haven: bool,
    pub safe_haven_max: f64,
    /// Regime "lento": solo benchmark sopra/sotto SMA200 (con isteresi 1%) invece del composito.
    pub regime_slow: bool,
    /// Quota del capitale non assegnato ai titoli scelti che va nell'indice di riferimento
    /// (core) invece che in liquidita' (0 = tutto liquidita', 1 = tutto indice).
    pub core_fill: f64,
    /// Quota fissa del portafoglio nell'indice (core-satellite): riduce turnover e tasse.
    pub core_weight: f64,
    /// Se falso, le posizioni gia' aperte e ancora selezionate non vengono ridimensionate
    /// (meno operazioni, meno commissioni e meno plusvalenze realizzate).
    pub resize_held: bool,
    /// Tenuta fiscalmente consapevole: allarga l'isteresi dei titoli in forte guadagno
    /// latente (venderli farebbe pagare subito il 26%). 0 = disattivato.
    pub tax_hold: f64,
    /// Correlazione (120 sedute) oltre la quale due titoli sono nello stesso gruppo.
    /// >= 1 disattiva i gruppi (nessun limite di concentrazione).
    pub cluster_corr: f64,
    /// Tetto base di un gruppo correlato (frazione del portafoglio).
    pub cluster_cap_base: f64,
    /// Quanto lo slancio relativo del gruppo alza (o abbassa) il suo tetto.
    pub cluster_cap_mom: f64,
    /// Quanto il sentimento di mercato (punteggio di regime) alza o abbassa il tetto.
    pub cluster_cap_sent: f64,

    // --- verifica incrociata e convinzione ---
    /// Conferme indipendenti minime (su 7) per aprire una nuova posizione (0 = nessun filtro).
    pub min_confirm: usize,
    /// Quanto il numero di conferme ingrandisce/rimpicciolisce la posizione (0 = off).
    pub conv_k: f64,

    // --- protezione ---
    /// Stop "anti-catastrofe": vende se il prezzo scende di questa frazione sotto il prezzo medio (0 = off).
    pub cat_stop: f64,
    /// Blocco guadagni: dopo un rialzo di questa frazione si attiva un trailing largo (0 = off).
    pub lock_trigger: f64,
    /// Distanza del trailing di blocco guadagni dal massimo raggiunto.
    pub lock_trail: f64,
    /// Freno drawdown controllato ogni giorno (non solo ai ribilanciamenti).
    pub dd_daily: bool,

    // --- scalare i guadagni ---
    /// Pyramiding: guadagno latente oltre il quale un titolo riceve piu' peso (0 = off).
    pub pyr_trigger: f64,
    pub pyr_boost: f64,
    /// Vendita fiscale delle perdite (tax-loss harvesting): se un titolo perde piu' di questa
    /// quota rispetto al costo fiscale, si vende e si ricompra subito per mettere la minusvalenza
    /// nello zainetto. In Italia non esiste la regola "wash sale". 0 = spento.
    pub harvest_loss: f64,
    /// Curva dei profitti: media mobile (sedute) dell'equity; sotto la media l'esposizione cala (0 = off).
    pub eq_curve_ma: usize,
    pub eq_curve_cut: f64,

    // --- entrata rapida su breakout ---
    pub fast_entry: bool,
    /// Breakout sui massimi di 20 o 55 sedute.
    pub fast_breakout: usize,
    /// Volume relativo minimo nel giorno del breakout (1.5 = +50% sulla media).
    pub fast_relvol: f64,
    /// Peso di ogni entrata rapida.
    pub fast_w: f64,
    /// Numero massimo di entrate rapide tra due ribilanciamenti.
    pub fast_max: usize,

    // --- crash guard: difesa rapida dai crolli improvvisi (es. marzo 2020) ---
    pub crash_guard: bool,
    /// Scatta se il benchmark perde piu' di questa frazione in 10 sedute...
    pub crash_drop: f64,
    /// ...oppure se il VIX supera questo livello (99 = trigger VIX disattivato: nei test causava
    /// troppi falsi allarmi, es. 2011, 2015, 2018, e costava ~3 punti di rendimento annuo).
    pub crash_vix: f64,
    /// Esposizione massima durante il crollo (moltiplicatore).
    pub crash_expo: f64,

    // --- dual momentum della strategia: selezione titoli contro indice ---
    /// Finestra (sedute) su cui confrontare il rendimento della strategia con l'indice (0 = off).
    pub rel_lookback: usize,
    /// Quota del portafoglio titoli spostata sull'indice quando la selezione rende meno dell'indice.
    pub rel_core: f64,

    /// Variazione minima (frazione del capitale) per eseguire un ribilanciamento parziale.
    pub min_trade_frac: f64,
    /// Cooldown post-stop (sedute di borsa, stile Freqtrade CooldownPeriod): blocca il riacquisto
    /// di un titolo uscito per stop-loss per N sedute (0 = solo il giorno dello stop, default v15).
    pub stop_cooldown_days: usize,
    /// Quota di blending con Hierarchical Risk Parity (HRP, stile PyPortfolioOpt / Riskfolio-Lib):
    /// 0.0 = pesi classici AEGIS (default v15), 1.0 = 100% HRP su covarianza a 120 sedute.
    pub hrp_blend: f64,
    /// StoplossGuard globale (stile Freqtrade): se scattano >= N stop-loss nelle ultime 20 sedute,
    /// l'esposizione massima viene dimezzata per 10 sedute (0 = spento, default v15).
    pub stoploss_guard_n: usize,
    /// Filtro liquidita' minimo dinamico (controvalore medio giornaliero Close*Volume su 20 sedute,
    /// stile Freqtrade VolumePairList / LEAN): esclude titoli meno liquidi dalle nuove entrate (0 = spento).
    pub min_dollar_vol: f64,
    /// Filtro Anti-Estensione (stile Buffett / Howard Marks / Minervini): evita nuove entrate su titoli
    /// gia' saliti oltre +X% sopra la propria SMA200 (es. 0.45 = +45%, 0 = spento, default v15).
    pub max_ext_sma200: f64,
    /// Trailing Breakeven Stop: quando il guadagno latente raggiunge questa soglia (es. 0.10 = +10%),
    /// alza lo stop almeno al prezzo medio di carico (0 = spento).
    pub breakeven_trigger: f64,
    /// Volatility Spike Brake (Vol-of-Vol): se la volatilita' 10g del benchmark supera Kx quella a 60g,
    /// dimezza l'esposizione in anticipo sui crolli (0 = spento).
    pub vol_spike_cut: f64,
}

impl Default for Params {
    fn default() -> Self {
        // Valori calibrati con walk-forward (vedi RISULTATI.md). Sovrascrivibili da aegis.toml.
        Params {
            top_n: 6,
            rebalance_days: 10,
            hold_buffer: 1.6,
            w_mom_12_1: 1.0,
            w_mom_6: 0.6,
            w_mom_3: 0.4,
            w_rev_1m: -0.2,
            w_quality: 0.4,
            w_low_vol: 0.1,
            w_model: 0.6,
            w_ind: 0.0,
            w_high: 0.0,
            trend_filter: true,
            min_score: 0.0,
            vol_power: 0.5,
            score_power: 0.5,
            max_weight: 0.25,
            target_vol: 0.22,
            max_exposure: 1.0,
            use_regime: true,
            exp_neutral: 0.9,
            exp_risk_off: 0.5,
            exp_crisis: 0.2,
            regime_trigger: true,
            atr_stop_mult: 0.0,
            dd_brake: 0.0,
            safe_haven: true,
            safe_haven_max: 0.5,
            regime_slow: false,
            core_fill: 1.0,
            core_weight: 0.0,
            resize_held: true,
            tax_hold: 0.0,
            cluster_corr: 0.7,
            cluster_cap_base: 0.4,
            cluster_cap_mom: 0.8,
            cluster_cap_sent: 0.5,
            min_confirm: 0,
            conv_k: 0.0,
            cat_stop: 0.0,
            lock_trigger: 0.0,
            lock_trail: 0.25,
            dd_daily: false,
            pyr_trigger: 0.0,
            pyr_boost: 0.5,
            harvest_loss: 0.0,
            eq_curve_ma: 0,
            eq_curve_cut: 0.6,
            fast_entry: false,
            fast_breakout: 55,
            fast_relvol: 1.3,
            fast_w: 0.10,
            fast_max: 2,
            crash_guard: true,
            crash_drop: 0.12,
            crash_vix: 99.0,
            crash_expo: 0.2,
            rel_lookback: 0,
            rel_core: 0.5,
            min_trade_frac: 0.02,
            stop_cooldown_days: 0,
            hrp_blend: 0.0,
            stoploss_guard_n: 0,
            min_dollar_vol: 0.0,
            max_ext_sma200: 0.0,
            breakeven_trigger: 0.0,
            vol_spike_cut: 0.0,
        }
    }
}

fn clamp_finite(v: f64, lo: f64, hi: f64, def: f64) -> f64 {
    if v.is_finite() { v.clamp(lo, hi) } else { def }
}

impl Params {
    /// Corregge valori fuori range o non finiti (difesa da config scritte a mano).
    pub fn sanitize(&mut self) {
        let d = Params::default();
        self.top_n = self.top_n.clamp(1, 40);
        self.rebalance_days = self.rebalance_days.clamp(1, 126);
        self.hold_buffer = clamp_finite(self.hold_buffer, 1.0, 5.0, d.hold_buffer);
        self.vol_power = clamp_finite(self.vol_power, 0.0, 2.0, d.vol_power);
        self.score_power = clamp_finite(self.score_power, 0.0, 3.0, d.score_power);
        self.max_weight = clamp_finite(self.max_weight, 0.02, 1.0, d.max_weight);
        self.target_vol = clamp_finite(self.target_vol, 0.0, 1.0, d.target_vol);
        self.max_exposure = clamp_finite(self.max_exposure, 0.0, 1.0, d.max_exposure);
        self.exp_neutral = clamp_finite(self.exp_neutral, 0.0, 1.0, d.exp_neutral);
        self.exp_risk_off = clamp_finite(self.exp_risk_off, 0.0, 1.0, d.exp_risk_off);
        self.exp_crisis = clamp_finite(self.exp_crisis, 0.0, 1.0, d.exp_crisis);
        self.atr_stop_mult = clamp_finite(self.atr_stop_mult, 0.0, 20.0, d.atr_stop_mult);
        self.dd_brake = clamp_finite(self.dd_brake, 0.0, 0.9, d.dd_brake);
        self.safe_haven_max = clamp_finite(self.safe_haven_max, 0.0, 1.0, d.safe_haven_max);
        self.core_fill = clamp_finite(self.core_fill, 0.0, 1.0, d.core_fill);
        self.core_weight = clamp_finite(self.core_weight, 0.0, 0.95, d.core_weight);
        self.tax_hold = clamp_finite(self.tax_hold, 0.0, 5.0, d.tax_hold);
        self.harvest_loss = clamp_finite(self.harvest_loss, 0.0, 0.9, d.harvest_loss);
        self.min_score = clamp_finite(self.min_score, -10.0, 10.0, d.min_score);
        for (w, dw) in [
            (&mut self.w_mom_12_1, d.w_mom_12_1),
            (&mut self.w_mom_6, d.w_mom_6),
            (&mut self.w_mom_3, d.w_mom_3),
            (&mut self.w_rev_1m, d.w_rev_1m),
            (&mut self.w_quality, d.w_quality),
            (&mut self.w_low_vol, d.w_low_vol),
            (&mut self.w_model, d.w_model),
            (&mut self.w_ind, d.w_ind),
            (&mut self.w_high, d.w_high),
        ] {
            *w = clamp_finite(*w, -5.0, 5.0, dw);
        }
        self.cluster_corr = clamp_finite(self.cluster_corr, 0.2, 1.0, d.cluster_corr);
        self.cluster_cap_base = clamp_finite(self.cluster_cap_base, 0.1, 1.0, d.cluster_cap_base);
        self.cluster_cap_mom = clamp_finite(self.cluster_cap_mom, 0.0, 3.0, d.cluster_cap_mom);
        self.cluster_cap_sent = clamp_finite(self.cluster_cap_sent, 0.0, 1.5, d.cluster_cap_sent);
        self.min_confirm = self.min_confirm.min(7);
        self.conv_k = clamp_finite(self.conv_k, 0.0, 3.0, d.conv_k);
        self.cat_stop = clamp_finite(self.cat_stop, 0.0, 0.9, d.cat_stop);
        self.lock_trigger = clamp_finite(self.lock_trigger, 0.0, 5.0, d.lock_trigger);
        self.lock_trail = clamp_finite(self.lock_trail, 0.03, 0.9, d.lock_trail);
        self.pyr_trigger = clamp_finite(self.pyr_trigger, 0.0, 5.0, d.pyr_trigger);
        self.pyr_boost = clamp_finite(self.pyr_boost, 0.0, 3.0, d.pyr_boost);
        self.eq_curve_ma = self.eq_curve_ma.min(400);
        self.eq_curve_cut = clamp_finite(self.eq_curve_cut, 0.0, 1.0, d.eq_curve_cut);
        self.fast_breakout = if self.fast_breakout <= 30 { 20 } else { 55 };
        self.fast_relvol = clamp_finite(self.fast_relvol, 0.5, 10.0, d.fast_relvol);
        self.fast_w = clamp_finite(self.fast_w, 0.01, 0.5, d.fast_w);
        self.fast_max = self.fast_max.min(10);
        self.crash_drop = clamp_finite(self.crash_drop, 0.02, 0.5, d.crash_drop);
        self.crash_vix = clamp_finite(self.crash_vix, 15.0, 100.0, d.crash_vix);
        self.crash_expo = clamp_finite(self.crash_expo, 0.0, 1.0, d.crash_expo);
        self.rel_lookback = self.rel_lookback.min(504);
        self.rel_core = clamp_finite(self.rel_core, 0.0, 1.0, d.rel_core);
        self.min_trade_frac = clamp_finite(self.min_trade_frac, 0.0, 0.5, d.min_trade_frac);
        self.stop_cooldown_days = self.stop_cooldown_days.min(126);
        self.hrp_blend = clamp_finite(self.hrp_blend, 0.0, 1.0, d.hrp_blend);
        self.stoploss_guard_n = self.stoploss_guard_n.min(20);
        self.min_dollar_vol = if self.min_dollar_vol.is_finite() { self.min_dollar_vol.max(0.0) } else { 0.0 };
        self.max_ext_sma200 = clamp_finite(self.max_ext_sma200, 0.0, 5.0, d.max_ext_sma200);
        self.breakeven_trigger = clamp_finite(self.breakeven_trigger, 0.0, 2.0, d.breakeven_trigger);
        self.vol_spike_cut = clamp_finite(self.vol_spike_cut, 0.0, 5.0, d.vol_spike_cut);
    }
}

/// Costi di esecuzione (default: profilo tipico broker italiano, es. 0,19% min 1,5 max 18).
#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(default)]
pub struct Costs {
    pub commission_pct: f64,
    pub commission_min: f64,
    pub commission_max: f64,
    pub slippage_bps: f64,
    /// Solo azioni intere (realistico per piccoli capitali).
    pub whole_shares: bool,
    /// Controvalore minimo per singolo ordine di acquisto o ribilanciamento parziale (0 = disattivato).
    /// Le uscite totali e gli stop di protezione restano sempre consentiti.
    #[serde(default)]
    pub min_order_value: f64,
}

impl Default for Costs {
    fn default() -> Self {
        Costs { commission_pct: 0.0019, commission_min: 1.5, commission_max: 18.0, slippage_bps: 5.0, whole_shares: true, min_order_value: 0.0 }
    }
}

impl Costs {
    pub fn fee(&self, notional: f64) -> f64 {
        if notional <= 0.0 {
            return 0.0;
        }
        let f = (notional * self.commission_pct).max(self.commission_min);
        if self.commission_max > 0.0 { f.min(self.commission_max) } else { f }
    }
}

/// Fiscalita' italiana (regime amministrato): 26% sulle plusvalenze, zainetto fiscale
/// per le minusvalenze (valido 4 anni oltre quello di realizzo). Le plusvalenze degli
/// ETF sono redditi di capitale: NON compensabili con lo zainetto (le loro minus si'').
#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(default)]
pub struct Tax {
    pub enabled: bool,
    pub rate: f64,
    pub loss_carry_years: i32,
    /// Aliquota effettiva sui dividendi (26% Italia; per titoli USA con ritenuta 15% sarebbe ~37%).
    pub dividend_rate: f64,
}

impl Default for Tax {
    fn default() -> Self {
        Tax { enabled: true, rate: 0.26, loss_carry_years: 4, dividend_rate: 0.26 }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(default)]
pub struct Universe {
    /// Titoli negoziabili dalla strategia principale (azioni ed ETF).
    pub symbols: Vec<String>,
    /// Quali dei simboli sono ETF (tassazione diversa).
    pub etf: Vec<String>,
    /// Beni rifugio usati quando il regime e' difensivo.
    pub safe_haven: Vec<String>,
    /// Indice di riferimento per il regime di mercato e il confronto.
    pub benchmark: String,
    /// Indice di volatilita' (opzionale, vuoto per disattivare). Non viene convertito di valuta.
    pub vix: String,
    /// Valuta di quotazione per simboli il cui suffisso non basta (es. {"^STOXX50E" = "EUR"}).
    pub currencies: std::collections::HashMap<String, String>,
    /// ETF settoriali usati per raggruppare i titoli per settore (controllo della concentrazione).
    /// Ogni titolo va nel settore con cui e' piu' correlato negli ultimi 120 giorni.
    /// Vuoto (o ETF assenti dall'universo) = raggruppamento per correlazione a coppie.
    pub sectors: Vec<String>,
    /// Blacklist esplicita di simboli esclusi temporaneamente (stile Freqtrade Pairlist):
    /// utile per titoli sotto OPA, delisting o eventi straordinari senza riscrivere l'universo.
    #[serde(default)]
    pub blacklist: Vec<String>,
}

impl Universe {
    /// Restituisce i simboli negoziabili filtrati dalla blacklist (confronto case-insensitive).
    pub fn active_symbols(&self) -> Vec<String> {
        if self.blacklist.is_empty() {
            return self.symbols.clone();
        }
        let bl: std::collections::HashSet<String> = self.blacklist.iter().map(|s| s.trim().to_uppercase()).collect();
        self.symbols.iter().filter(|s| !bl.contains(&s.trim().to_uppercase())).cloned().collect()
    }
}

impl Default for Universe {
    fn default() -> Self {
        let s = |v: &[&str]| v.iter().map(|x| x.to_string()).collect::<Vec<_>>();
        Universe {
            symbols: s(&[
                "SPY", "QQQ", "IWM", "DIA", "XLK", "XLF", "XLE", "XLV", "XLY", "XLP", "XLI", "XLU", "XLB", "SMH",
                "EFA", "EEM", "AAPL", "MSFT", "NVDA", "AMZN", "GOOGL", "META", "TSLA", "AVGO", "JPM", "V", "MA",
                "UNH", "LLY", "COST", "HD", "PG", "KO", "PEP", "XOM", "CVX", "NFLX", "AMD", "ADBE", "CRM", "ORCL",
                "WMT", "JNJ", "MRK", "ABBV", "CAT", "GE", "BRK-B",
            ]),
            etf: s(&[
                "SPY", "QQQ", "IWM", "DIA", "XLK", "XLF", "XLE", "XLV", "XLY", "XLP", "XLI", "XLU", "XLB", "SMH",
                "EFA", "EEM", "TLT", "IEF", "GLD",
            ]),
            safe_haven: s(&["TLT", "IEF", "GLD"]),
            benchmark: "SPY".into(),
            vix: "^VIX".into(),
            currencies: Default::default(),
            sectors: s(&["XLK", "XLF", "XLE", "XLV", "XLY", "XLP", "XLI", "XLU", "XLB"]),
            blacklist: Vec::new(),
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(default)]
pub struct Settings {
    pub capital: f64,
    pub data_dir: String,
    pub cache_hours: u64,
    /// Orizzonte (giorni di borsa) su cui il modello stima le probabilita'.
    pub model_horizon: usize,
    pub model_lr: f64,
    pub model_l2: f64,
    /// Data di inizio dei backtest (YYYY-MM-DD).
    pub backtest_start: String,
    /// Valuta base del portafoglio ("EUR", "USD"...). Vuoto = nessuna conversione
    /// (ogni titolo resta nella sua valuta: non mescolare valute diverse).
    pub base_currency: String,
    /// Anni di training di ogni finestra del walk-forward in `calibra` (Europa validata con 4).
    pub training_years: usize,
    /// Set di parametri dell'ensemble scelti da `calibra` (Europa validata con 5).
    pub ensemble_size: usize,
    /// Mercati aperti 7 giorni su 7 (crypto): il bot opera dal lunedi' al venerdi' e le barre del
    /// weekend confluiscono nel lunedi' (rendimento, massimo e minimo), cosi' restano 252 sedute l'anno.
    pub weekdays_only: bool,
    pub universe: Universe,
    pub costs: Costs,
    pub tax: Tax,
    pub params: Params,
    /// Altri set di parametri dell'ensemble (calibrati da `aegis calibra`).
    pub ensemble: Vec<Params>,
}

impl Costs {
    /// Quantita' da mostrare all'utente: intere per le azioni, frazionarie (6 decimali) per le crypto.
    pub fn shown_qty(&self, q: f64) -> f64 {
        if self.whole_shares { q.floor() } else { (q * 1e6).floor() / 1e6 }
    }
}

impl Default for Settings {
    fn default() -> Self {
        Settings {
            capital: 10_000.0,
            data_dir: "data".into(),
            cache_hours: 12,
            model_horizon: 63,
            model_lr: 0.001,
            model_l2: 1e-4,
            backtest_start: "2003-01-01".into(),
            base_currency: String::new(),
            training_years: 6,
            ensemble_size: 10,
            weekdays_only: false,
            universe: Universe::default(),
            costs: Costs::default(),
            tax: Tax::default(),
            params: Params::default(),
            ensemble: Vec::new(),
        }
    }
}

impl Settings {
    /// Carica la configurazione. Se il file manca o contiene errori si FERMA (fail-closed): continuare con i
    /// default farebbe girare (e salvare sopra il file) un universo diverso da quello dell'utente.
    pub fn load(path: &Path) -> Result<Settings, String> {
        let txt = std::fs::read_to_string(path)
            .map_err(|e| format!("impossibile leggere {}: {e}", path.display()))?;
        let mut s = toml::from_str::<Settings>(&txt)
            .map_err(|e| format!("errore in {}:\n{e}\nCorreggi il file (nessuna modifica e' stata fatta).", path.display()))?;
        s.params.sanitize();
        for e in s.ensemble.iter_mut() {
            e.sanitize();
        }
        s.model_horizon = s.model_horizon.clamp(2, 126);
        if !(s.capital.is_finite() && s.capital > 0.0) {
            s.capital = 10_000.0;
        }
        Ok(s)
    }

    pub fn save(&self, path: &Path) -> Result<(), String> {
        let txt = toml::to_string_pretty(self).map_err(|e| e.to_string())?;
        let header = "# Configurazione AEGIS. I parametri in [params] sono quelli calibrati da `aegis calibra`.\n\n";
        std::fs::write(path, format!("{header}{txt}")).map_err(|e| e.to_string())
    }

    /// Verifica la coerenza logica della configurazione e restituisce eventuali avvisi/problemi.
    pub fn validate(&self) -> Vec<String> {
        let mut issues = Vec::new();
        if !self.capital.is_finite() || self.capital < 100.0 {
            issues.push(format!("Capitale iniziale troppo basso o non valido ({:.2})", self.capital));
        }
        if self.universe.benchmark.trim().is_empty() {
            issues.push("Benchmark mancante in [universe]".into());
        }
        let active = self.universe.active_symbols();
        if active.is_empty() {
            issues.push("Nessun titolo attivo nell'universo (tutti esclusi o lista vuota)".into());
        }
        let mut seen = std::collections::HashSet::new();
        let mut dups = Vec::new();
        for s in &self.universe.symbols {
            let k = s.trim().to_uppercase();
            if !seen.insert(k.clone()) {
                dups.push(k);
            }
        }
        if !dups.is_empty() {
            issues.push(format!("Simboli duplicati in [universe.symbols]: {}", dups.join(", ")));
        }
        if self.tax.enabled && !(0.0..=0.50).contains(&self.tax.rate) {
            issues.push(format!("Aliquota fiscale fuori range (0-50%): {:.1}%", self.tax.rate * 100.0));
        }
        if self.tax.enabled && !(0.0..=0.60).contains(&self.tax.dividend_rate) {
            issues.push(format!("Aliquota dividendi fuori range (0-60%): {:.1}%", self.tax.dividend_rate * 100.0));
        }
        if self.tax.loss_carry_years < 0 || self.tax.loss_carry_years > 20 {
            issues.push(format!("Anni zainetto minusvalenze fuori range (0-20): {}", self.tax.loss_carry_years));
        }
        if !self.costs.commission_pct.is_finite() || !(0.0..=0.10).contains(&self.costs.commission_pct) {
            issues.push(format!("Commissione percentuale non valida ({})", self.costs.commission_pct));
        }
        if !self.costs.commission_min.is_finite() || self.costs.commission_min < 0.0 || !self.costs.commission_max.is_finite() || self.costs.commission_max < 0.0 {
            issues.push("Commissioni min/max non valide".into());
        } else if self.costs.commission_max > 0.0 && self.costs.commission_min > self.costs.commission_max {
            issues.push(format!("Commissione minima ({}) supera la massima ({})", self.costs.commission_min, self.costs.commission_max));
        }
        if !self.costs.slippage_bps.is_finite() || !(0.0..10_000.0).contains(&self.costs.slippage_bps) {
            issues.push(format!("Slippage bps fuori range (0-9999): {}", self.costs.slippage_bps));
        }
        if !self.costs.min_order_value.is_finite() || self.costs.min_order_value < 0.0 {
            issues.push(format!("Valore minimo ordine non valido ({})", self.costs.min_order_value));
        }
        if self.training_years == 0 || self.ensemble_size == 0 {
            issues.push("training_years ed ensemble_size devono essere >= 1".into());
        }
        issues
    }

    /// Tutti i simboli da scaricare (esclude i simboli in `universe.blacklist`).
    pub fn all_symbols(&self) -> Vec<String> {
        let mut v = self.universe.active_symbols();
        // gli ETF settoriali servono anche se non negoziabili: sono il riferimento dei gruppi
        for s in self.universe.safe_haven.iter().chain([&self.universe.benchmark, &self.universe.vix]).chain(self.universe.sectors.iter()) {
            if !s.is_empty() && !v.contains(s) {
                v.push(s.clone());
            }
        }
        v
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn fee_bounds() {
        let c = Costs::default();
        assert_eq!(c.fee(100.0), 1.5);
        assert!((c.fee(5000.0) - 9.5).abs() < 1e-9);
        assert_eq!(c.fee(100_000.0), 18.0);
        assert_eq!(c.fee(0.0), 0.0);
    }
    #[test]
    fn toml_roundtrip() {
        let s = Settings::default();
        let t = toml::to_string_pretty(&s).unwrap();
        let back: Settings = toml::from_str(&t).unwrap();
        assert_eq!(back.params, s.params);
    }
    #[test]
    fn blacklist_filters_case_insensitively() {
        let mut u = Universe::default();
        u.symbols = vec!["AAPL".into(), "MSFT".into(), "NVDA".into()];
        u.blacklist = vec!["msft".into()];
        assert_eq!(u.active_symbols(), vec!["AAPL".to_string(), "NVDA".to_string()]);
    }
    #[test]
    fn settings_validate_catches_duplicates_and_bad_tax() {
        let mut s = Settings::default();
        assert!(s.validate().is_empty());
        s.universe.symbols.push("AAPL".into());
        s.tax.rate = 0.80;
        let issues = s.validate();
        assert!(issues.iter().any(|x| x.contains("duplicati")));
        assert!(issues.iter().any(|x| x.contains("Aliquota")));
    }

    #[test]
    fn min_order_value_defaults_to_zero_and_rejects_negative() {
        let s: Settings = toml::from_str("").unwrap();
        assert_eq!(s.costs.min_order_value, 0.0);
        assert!(s.validate().is_empty());
        let mut bad = Settings::default();
        bad.costs.min_order_value = -5.0;
        assert!(bad.validate().iter().any(|x| x.contains("minimo ordine")));
    }

    #[test]
    fn load_missing_file_fails_closed() {
        let missing = std::env::temp_dir().join(format!("aegis_missing_cfg_{}.toml", std::process::id()));
        let _ = std::fs::remove_file(&missing);
        assert!(Settings::load(&missing).is_err());
    }
}

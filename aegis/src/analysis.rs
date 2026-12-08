//! Analisi statistica di un titolo e segnali operativi per la prossima seduta.

use crate::config::Settings;
use crate::data::day_to_date;
use crate::engine::{regime_exposure, score};
use crate::panel::{f, Panel};
use crate::prob::*;

pub fn pct(x: f64) -> String {
    if x.is_finite() { format!("{:+.2}%", x * 100.0) } else { "n/d".into() }
}

/// Quantita' leggibile: senza decimali se intera, altrimenti fino a 6 decimali.
pub fn fmt_qty(q: f64) -> String {
    if (q - q.round()).abs() < 1e-9 { format!("{:.0}", q) } else { format!("{:.6}", q).trim_end_matches('0').to_string() }
}

pub fn pctu(x: f64) -> String {
    if x.is_finite() { format!("{:.1}%", x * 100.0) } else { "n/d".into() }
}

/// Ultimo indice con barra per il titolo.
fn last_bar(pn: &Panel, s: usize) -> Option<usize> {
    (0..pn.n_days()).rev().find(|&t| pn.has_bar(s, t))
}

pub struct SymStats {
    pub sigma: f64,
    pub nu: f64,
    pub p_abs: f64,
    pub p_rel: f64,
}

pub fn sym_stats(pn: &Panel, st: &Settings, s: usize, t: usize) -> SymStats {
    let closes: Vec<f64> = (0..=t).filter(|&k| pn.has_bar(s, k)).map(|k| pn.close[s][k]).collect();
    let tail = &closes[closes.len().saturating_sub(300)..];
    let ew = ewma_vol(tail, 0.94);
    let r60 = pn.feat[s][t][f::VOL60].exp();
    let sigma = match (ew.is_finite(), r60.is_finite()) {
        (true, true) => 0.5 * ew + 0.5 * r60,
        (true, false) => ew,
        (false, true) => r60,
        _ => 0.3,
    };
    let p_abs = pn.p_abs[s][t];
    // Shrinkage bayesiano 50/50 verso un drift prudente di lungo periodo (5% log annuo):
    // le frequenze storiche vengono da titoli "sopravvissuti" e sarebbero troppo ottimistiche.
    let nu = 0.5 * implied_log_drift(p_abs, sigma, st.model_horizon) + 0.5 * 0.05;
    SymStats { sigma, nu, p_abs, p_rel: pn.p_rel[s][t] }
}

/// Checklist quantitativa dei Maestri (Minervini Stage 2, Buffett/Munger Qualita', Tudor Jones SMA200)
/// e rilevatore automatico di trappole ("Red Flags") su un singolo titolo (100% causale).
#[derive(Clone, Debug)]
pub struct MastersCheck {
    /// Punteggio Minervini Stage 2 Trend Template (0..=5).
    pub minervini_score: u8,
    /// Punteggio Qualita' & Stabilita' stile Buffett/Munger (0..=3).
    pub buffett_quality: u8,
    /// Regola Paul Tudor Jones: prezzo sopra SMA200.
    pub tudor_above_sma200: bool,
    /// Rapporto volatilita' 10g / 60g (VCP di Mark Minervini: < 0.75 = contrazione di volatilita').
    pub vcp_ratio: f64,
    /// Vero se il titolo e' in Stage 2 (>=4/5) con contrazione di volatilita' (setup VCP).
    pub vcp_ready: bool,
    /// Trappole / Red Flags rilevate automaticamente sul titolo.
    pub traps: Vec<String>,
}

pub fn masters_checklist(pn: &Panel, st: &Settings, s: usize, t: usize) -> MastersCheck {
    let fe = &pn.feat[s][t];
    let ss = sym_stats(pn, st, s, t);
    let trend200 = fe[f::TREND200];
    let mom6 = fe[f::MOM_6];
    let ema_gap = fe[f::EMA_GAP];
    let dd52 = fe[f::DD252];
    let r2 = fe[f::R2_126];
    let er20 = fe[f::ER20];
    let rsi = fe[f::RSI14];

    // Pendenza SMA200 sulle ultime 20 sedute
    let sma_rising = if t >= 20 && pn.sma200[s][t].is_finite() && pn.sma200[s][t - 20].is_finite() {
        pn.sma200[s][t] > pn.sma200[s][t - 20]
    } else {
        false
    };

    let tudor_above_sma200 = trend200.is_finite() && trend200 > 0.0;

    // 1) Minervini Stage 2 Trend Template (0..=5)
    let mut minervini_score = 0u8;
    if tudor_above_sma200 { minervini_score += 1; }
    if sma_rising { minervini_score += 1; }
    if ema_gap.is_finite() && ema_gap > 0.0 { minervini_score += 1; }
    if dd52.is_finite() && dd52 >= -0.25 { minervini_score += 1; }
    if mom6.is_finite() && mom6 > 0.0 { minervini_score += 1; }

    // 2) Buffett/Munger Quality & Stability proxy (0..=3)
    let mut buffett_quality = 0u8;
    if r2.is_finite() && r2 >= 0.40 { buffett_quality += 1; }
    if ss.sigma.is_finite() && ss.sigma <= 0.35 { buffett_quality += 1; }
    if dd52.is_finite() && dd52 >= -0.25 { buffett_quality += 1; }

    // 2b) VCP (Volatility Contraction Pattern di Mark Minervini): vol 10g / vol 60g
    let vcp_ratio = {
        let mut r10 = Vec::with_capacity(10);
        for d in t.saturating_sub(9)..=t {
            if d > 0 && pn.has_bar(s, d) && pn.has_bar(s, d - 1) && pn.close[s][d - 1] > 0.0 {
                r10.push(pn.close[s][d] / pn.close[s][d - 1] - 1.0);
            }
        }
        let v60 = fe[f::VOL60].exp();
        if r10.len() >= 6 && v60.is_finite() && v60 > 1e-6 {
            let m = r10.iter().sum::<f64>() / r10.len() as f64;
            let sd10 = (r10.iter().map(|x| (x - m).powi(2)).sum::<f64>() / (r10.len() - 1) as f64).sqrt() * 252f64.sqrt();
            sd10 / v60
        } else {
            1.0
        }
    };
    let vcp_ready = minervini_score >= 4 && vcp_ratio < 0.75;

    // 3) Rilevatore automatico trappole (Red Flags)
    let mut traps = Vec::new();
    if !tudor_above_sma200 && dd52.is_finite() && dd52 < -0.30 && mom6.is_finite() && mom6 < 0.0 {
        traps.push("FALLING KNIFE / VALUE TRAP: sotto SMA200, oltre -30% dai massimi e momentum negativo (Livermore/Tudor Jones: mai mediare al ribasso).".into());
    }
    if (trend200.is_finite() && trend200 > 0.35) || (rsi.is_finite() && rsi >= 75.0) {
        traps.push(format!(
            "EUFORIA / ESTENSIONE: distanza SMA200 {} e RSI {:.0} (Buffett/Marks: rischio rientro verso la media).",
            pct(trend200),
            if rsi.is_finite() { rsi } else { 0.0 }
        ));
    }
    if er20.is_finite() && er20 < 0.15 {
        traps.push(format!("WHIPSAW / TREND SPORCO: Efficiency Ratio {:.2} < 0.15 (mercato laterale, alto rischio falsi segnali).", er20));
    }
    if ss.sigma.is_finite() && ss.sigma > 0.60 {
        traps.push(format!("VOLATILITA' ESTREMA: {} annua (Thorp/Dalio: ridurre la taglia con Kelly frazionario).", pctu(ss.sigma)));
    }
    if ss.p_rel.is_finite() && ss.p_rel < 0.45 {
        traps.push(format!("BASSO EDGE STATISTICO: P(batte mediana) {} < 45% (Simons: nessun vantaggio atteso).", pctu(ss.p_rel)));
    }

    MastersCheck { minervini_score, buffett_quality, tudor_above_sma200, vcp_ratio, vcp_ready, traps }
}

/// Riga dello screener quantitativo (Leader Stage 2 / Buffett / VCP vs Trappole).
#[derive(Clone, Debug)]
pub struct ScreenerRow {
    pub symbol: String,
    pub price: f64,
    pub minervini: u8,
    pub buffett: u8,
    pub vcp_ratio: f64,
    pub vcp_ready: bool,
    pub mom6: f64,
    pub dd52: f64,
    pub p_rel: f64,
    pub n_traps: usize,
    pub first_trap: String,
}

/// Scansiona l'intero universo tradabile e restituisce `(top_leaders, trapped)` ordinati per qualita'.
pub fn universe_screener(pn: &Panel, st: &Settings, t: usize) -> (Vec<ScreenerRow>, Vec<ScreenerRow>) {
    let mut leaders = Vec::new();
    let mut trapped = Vec::new();
    for s in 0..pn.n_sym() {
        if !pn.tradable[s] || pn.is_haven[s] || !pn.feat_valid(s, t) {
            continue;
        }
        let fe = &pn.feat[s][t];
        let mc = masters_checklist(pn, st, s, t);
        let row = ScreenerRow {
            symbol: pn.syms[s].clone(),
            price: pn.quoted(s, t, pn.last[s][t]),
            minervini: mc.minervini_score,
            buffett: mc.buffett_quality,
            vcp_ratio: mc.vcp_ratio,
            vcp_ready: mc.vcp_ready,
            mom6: fe[f::MOM_6],
            dd52: fe[f::DD252],
            p_rel: pn.p_rel[s][t],
            n_traps: mc.traps.len(),
            first_trap: mc.traps.first().cloned().unwrap_or_default(),
        };
        if row.n_traps == 0 && row.minervini >= 4 {
            leaders.push(row);
        } else if row.n_traps > 0 {
            trapped.push(row);
        }
    }
    leaders.sort_by(|a, b| {
        b.vcp_ready
            .cmp(&a.vcp_ready)
            .then(b.minervini.cmp(&a.minervini))
            .then(b.buffett.cmp(&a.buffett))
            .then(b.mom6.total_cmp(&a.mom6))
    });
    trapped.sort_by(|a, b| b.n_traps.cmp(&a.n_traps).then(a.dd52.total_cmp(&b.dd52)));
    leaders.truncate(12);
    trapped.truncate(12);
    (leaders, trapped)
}

/// Salute interna del mercato (Market Internals: Breadth SMA200, Leadership 52s, Stage 2, Divergenze).
#[derive(Clone, Debug, Default)]
pub struct MarketInternals {
    pub n_active: usize,
    pub pct_above_sma200: f64,
    pub pct_near_high: f64,
    pub pct_deep_dd: f64,
    pub pct_stage2: f64,
    pub pct_falling_knife: f64,
    pub breadth_divergence: bool,
    pub diagnosis: String,
}

pub fn market_internals(pn: &Panel, st: &Settings, t: usize) -> MarketInternals {
    let mut n = 0usize;
    let (mut above200, mut near_hi, mut deep_dd, mut stage2, mut fk) = (0usize, 0usize, 0usize, 0usize, 0usize);
    for s in 0..pn.n_sym() {
        if !pn.tradable[s] || pn.is_haven[s] || !pn.feat_valid(s, t) {
            continue;
        }
        n += 1;
        let fe = &pn.feat[s][t];
        if fe[f::TREND200].is_finite() && fe[f::TREND200] > 0.0 {
            above200 += 1;
        }
        if fe[f::DD252].is_finite() && fe[f::DD252] >= -0.05 {
            near_hi += 1;
        }
        if fe[f::DD252].is_finite() && fe[f::DD252] < -0.30 {
            deep_dd += 1;
        }
        let mc = masters_checklist(pn, st, s, t);
        if mc.minervini_score >= 4 {
            stage2 += 1;
        }
        if !mc.tudor_above_sma200 && fe[f::DD252].is_finite() && fe[f::DD252] < -0.30 && fe[f::MOM_6].is_finite() && fe[f::MOM_6] < 0.0 {
            fk += 1;
        }
    }
    if n == 0 {
        return MarketInternals::default();
    }
    let nf = n as f64;
    let pct_above_sma200 = above200 as f64 / nf;
    let pct_near_high = near_hi as f64 / nf;
    let pct_deep_dd = deep_dd as f64 / nf;
    let pct_stage2 = stage2 as f64 / nf;
    let pct_falling_knife = fk as f64 / nf;
    let bench_above = pn.bench.map(|b| pn.feat[b][t][f::TREND200] > 0.0).unwrap_or(false);
    let br = pn.breadth[t];
    let breadth_divergence = bench_above && ((br.is_finite() && br < 0.45) || pct_above_sma200 < 0.45);
    let diagnosis = if breadth_divergence {
        "DIVERGENZA INTERNA: l'indice è sopra SMA200 ma meno del 45% dei titoli partecipa al rialzo (mercato trainato da pochi titoli, prudenza).".into()
    } else if pct_stage2 >= 0.45 && pct_above_sma200 >= 0.60 {
        "Mercato internamente sano: ampia partecipazione sopra SMA200 e forte quota di leader in Minervini Stage 2.".into()
    } else if pct_falling_knife >= 0.30 || pct_above_sma200 < 0.35 {
        "Mercato internamente debole: maggioranza dei titoli sotto SMA200 o in forte drawdown, priorità alla difesa del capitale.".into()
    } else {
        "Mercato selettivo/misto: partecipazione moderata, fondamentale filtrare solo i titoli con trend pulito e conferme.".into()
    };
    MarketInternals {
        n_active: n,
        pct_above_sma200,
        pct_near_high,
        pct_deep_dd,
        pct_stage2,
        pct_falling_knife,
        breadth_divergence,
        diagnosis,
    }
}

/// Diagnostica di rischio e diversificazione del portafoglio attuale (stile Ray Dalio / Ed Thorp).
#[derive(Clone, Debug, Default)]
pub struct PortfolioHealth {
    pub n_positions: usize,
    /// Numero effettivo di titoli (1 / somma dei pesi normalizzati al quadrato).
    pub effective_n: f64,
    /// Correlazione media a coppie sulle ultime 120 sedute tra le posizioni aperte.
    pub avg_corr: f64,
    /// Volatilita' annua stimata del portafoglio (dalla matrice di covarianza a 120 sedute).
    pub est_vol_ann: f64,
    /// VaR giornaliero parametrico al 95% stimato sulla quota investita.
    pub est_var95_1d: f64,
    /// Beta del portafoglio attuale rispetto al benchmark (120 sedute).
    pub beta_bench: f64,
    pub grade: String,
}

pub fn portfolio_health(pn: &Panel, t: usize, weights: &[(usize, f64)]) -> PortfolioHealth {
    let active: Vec<(usize, f64)> = weights.iter().copied().filter(|x| x.1 > 1e-6).collect();
    let n = active.len();
    if n == 0 {
        return PortfolioHealth { grade: "LIQUIDO".into(), ..Default::default() };
    }
    let tot_w: f64 = active.iter().map(|x| x.1).sum();
    let hhi: f64 = active.iter().map(|x| (x.1 / tot_w).powi(2)).sum();
    let effective_n = if hhi > 1e-12 { 1.0 / hhi } else { n as f64 };

    let start = t.saturating_sub(120).max(1);
    let mut rets: Vec<Vec<f64>> = vec![Vec::new(); n];
    for d in start..=t {
        if active.iter().all(|&(s, _)| pn.has_bar(s, d) && pn.has_bar(s, d - 1) && pn.close[s][d - 1] > 0.0) {
            for (k, &(s, _)) in active.iter().enumerate() {
                rets[k].push(pn.close[s][d] / pn.close[s][d - 1] - 1.0);
            }
        }
    }
    let m = rets.first().map(|v| v.len()).unwrap_or(0);
    let (mut avg_corr, mut var_p) = (0.0, 0.0);
    if m >= 15 {
        let means: Vec<f64> = rets.iter().map(|r| r.iter().sum::<f64>() / m as f64).collect();
        let mut cov = vec![vec![0.0; n]; n];
        for i in 0..n {
            for j in i..n {
                let c = (0..m).map(|k| (rets[i][k] - means[i]) * (rets[j][k] - means[j])).sum::<f64>() / (m - 1) as f64;
                cov[i][j] = c;
                cov[j][i] = c;
            }
        }
        let mut pairs = 0usize;
        for i in 0..n {
            for j in 0..n {
                var_p += active[i].1 * active[j].1 * cov[i][j];
                if j > i && cov[i][i] > 1e-12 && cov[j][j] > 1e-12 {
                    avg_corr += (cov[i][j] / (cov[i][i] * cov[j][j]).sqrt()).clamp(-1.0, 1.0);
                    pairs += 1;
                }
            }
        }
        if pairs > 0 {
            avg_corr /= pairs as f64;
        }
    }
    let est_vol_ann = var_p.max(0.0).sqrt() * 252f64.sqrt();
    let est_var95_1d = -1.64485 * var_p.max(0.0).sqrt();
    // Beta del portafoglio rispetto al benchmark sulle ultime 120 sedute
    let mut beta_bench = 0.0;
    if let Some(b) = pn.bench {
        let mut rp = Vec::new();
        let mut rb = Vec::new();
        for d in start..=t {
            if pn.has_bar(b, d) && pn.has_bar(b, d - 1) && pn.close[b][d - 1] > 0.0
                && active.iter().all(|&(s, _)| pn.has_bar(s, d) && pn.has_bar(s, d - 1) && pn.close[s][d - 1] > 0.0)
            {
                let r_port: f64 = active.iter().map(|&(s, w)| w * (pn.close[s][d] / pn.close[s][d - 1] - 1.0)).sum();
                rp.push(r_port);
                rb.push(pn.close[b][d] / pn.close[b][d - 1] - 1.0);
            }
        }
        if rp.len() >= 15 {
            let mp = rp.iter().sum::<f64>() / rp.len() as f64;
            let mb = rb.iter().sum::<f64>() / rb.len() as f64;
            let cov_pb: f64 = rp.iter().zip(&rb).map(|(x, y)| (x - mp) * (y - mb)).sum();
            let var_b: f64 = rb.iter().map(|y| (y - mb).powi(2)).sum();
            if var_b > 1e-12 {
                beta_bench = cov_pb / var_b;
            }
        }
    }
    let grade = if n == 1 {
        "SINGOLO TITOLO"
    } else if avg_corr < 0.35 && effective_n >= 3.0 {
        "OTTIMA"
    } else if avg_corr < 0.55 {
        "BUONA"
    } else {
        "CONCENTRATA"
    };
    PortfolioHealth { n_positions: n, effective_n, avg_corr, est_vol_ann, est_var95_1d, beta_bench, grade: grade.into() }
}

/// Scenario di stress istantaneo sul portafoglio attuale (stile Dalio / Marks).
#[derive(Clone, Debug)]
pub struct StressScenario {
    pub label: &'static str,
    pub bench_shock: f64,
    pub port_impact_pct: f64,
    pub port_impact_amt: f64,
}

/// Calcolatore Position Sizing basato su volatilita' ATR (Paul Tudor Jones / Van Tharp / Turtle Traders).
#[derive(Clone, Debug, Default)]
pub struct PositionSizeGuide {
    pub stop_price: f64,
    pub stop_dist_pct: f64,
    pub shares: f64,
    pub notional: f64,
    pub weight: f64,
}

/// Calcola quante azioni/quote comprare per rischiare al massimo `risk_pct` (es. 0.01 = 1%) con stop a 2*ATR14,
/// limitando comunque il peso massimo al 25% del capitale. Supporta sia azioni intere sia quote frazionarie (crypto).
pub fn position_sizing_guide(price: f64, atr: f64, capital: f64, risk_pct: f64, whole_shares: bool) -> PositionSizeGuide {
    if !(price.is_finite() && price > 0.0 && atr.is_finite() && atr > 0.0 && capital > 0.0 && risk_pct > 0.0) {
        return PositionSizeGuide::default();
    }
    let risk_per_share = (2.0 * atr).min(price * 0.50);
    let stop_price = (price - risk_per_share).max(0.0);
    let stop_dist_pct = risk_per_share / price;
    let risk_budget = capital * risk_pct;
    let max_notional = capital * 0.25;
    let raw_shares = (risk_budget / risk_per_share).min(max_notional / price);
    let shares = if whole_shares { raw_shares.floor() } else { (raw_shares * 1e6).floor() / 1e6 };
    let notional = shares * price;
    let weight = notional / capital;
    PositionSizeGuide { stop_price, stop_dist_pct, shares, notional, weight }
}

/// Voce di un portafoglio modello "Copia Strategia di un Maestro".
#[derive(Clone, Debug)]
pub struct GuruPick {
    pub symbol: String,
    pub weight: f64,
    pub price: f64,
    pub stop_2atr: f64,
    pub note: String,
}

#[derive(Clone, Debug)]
pub struct GuruPortfolio {
    pub id: &'static str,
    pub guru: &'static str,
    pub style: &'static str,
    pub rule_summary: &'static str,
    pub cash_pct: f64,
    pub picks: Vec<GuruPick>,
}

/// Genera 5 portafogli modello quantitativi ispirati ai migliori investitori/trader della storia
/// (Buffett/Munger, Minervini, Antonacci Dual Momentum, Ray Dalio HRP, Turtle Traders) sui dati reali a `t`.
pub fn copy_trader_portfolios(pn: &Panel, st: &Settings, t: usize) -> Vec<GuruPortfolio> {
    let mut active: Vec<usize> = (0..pn.n_sym())
        .filter(|&s| pn.tradable[s] && !pn.is_haven[s] && pn.feat_valid(s, t))
        .collect();
    active.sort();

    let stop_of = |s: usize| -> f64 {
        let px = pn.quoted(s, t, pn.last[s][t]);
        let atr = pn.quoted(s, t, pn.atr[s][t]);
        if atr.is_finite() && atr > 0.0 { (px - 2.0 * atr).max(0.0) } else { 0.0 }
    };

    // 1. Warren Buffett / Charlie Munger (Quality Compounder)
    let mut buf_cands: Vec<(usize, u8, f64, f64)> = Vec::new();
    for &s in &active {
        let mc = masters_checklist(pn, st, s, t);
        let ss = sym_stats(pn, st, s, t);
        if mc.tudor_above_sma200 && mc.buffett_quality >= 2 && mc.traps.is_empty() && ss.sigma.is_finite() && ss.sigma > 0.01 {
            buf_cands.push((s, mc.buffett_quality, pn.feat[s][t][f::R2_126], ss.sigma));
        }
    }
    buf_cands.sort_by(|a, b| b.1.cmp(&a.1).then(b.2.total_cmp(&a.2)));
    buf_cands.truncate(6);
    let inv_sum: f64 = buf_cands.iter().map(|x| 1.0 / x.3).sum();
    let buf_picks: Vec<GuruPick> = buf_cands
        .iter()
        .map(|&(s, bq, r2, sig)| GuruPick {
            symbol: pn.syms[s].clone(),
            weight: if inv_sum > 0.0 { (1.0 / sig) / inv_sum } else { 0.0 },
            price: pn.quoted(s, t, pn.last[s][t]),
            stop_2atr: stop_of(s),
            note: format!("Qualita' {bq}/3 · R2 {r2:.2} · vol {:.0}%", sig * 100.0),
        })
        .collect();

    // 2. Mark Minervini (Stage 2 Leader + VCP)
    let mut min_cands: Vec<(usize, MastersCheck, f64)> = Vec::new();
    for &s in &active {
        let mc = masters_checklist(pn, st, s, t);
        if mc.minervini_score >= 4 && mc.traps.is_empty() {
            min_cands.push((s, mc, pn.feat[s][t][f::MOM_6]));
        }
    }
    min_cands.sort_by(|a, b| {
        b.1.vcp_ready
            .cmp(&a.1.vcp_ready)
            .then(b.1.minervini_score.cmp(&a.1.minervini_score))
            .then(b.2.total_cmp(&a.2))
    });
    min_cands.truncate(5);
    let mw = if min_cands.is_empty() { 0.0 } else { 1.0 / min_cands.len() as f64 };
    let min_picks: Vec<GuruPick> = min_cands
        .iter()
        .map(|(s, mc, m6)| GuruPick {
            symbol: pn.syms[*s].clone(),
            weight: mw,
            price: pn.quoted(*s, t, pn.last[*s][t]),
            stop_2atr: stop_of(*s),
            note: format!("Stage 2 {}/5 · VCP {:.2}{} · mom6m {}", mc.minervini_score, mc.vcp_ratio, if mc.vcp_ready { "*" } else { "" }, pct(*m6)),
        })
        .collect();

    // 3. Gary Antonacci (Dual Momentum: relativo + assoluto)
    let mut dm_cands: Vec<(usize, f64, f64)> = Vec::new();
    for &s in &active {
        let fe = &pn.feat[s][t];
        let m12 = fe[f::MOM_12_1];
        let m6 = fe[f::MOM_6];
        if fe[f::TREND200] > 0.0 && m6.is_finite() && m6 > 0.0 && m12.is_finite() && m12 > 0.0 {
            dm_cands.push((s, 0.5 * m12 + 0.5 * m6, m6));
        }
    }
    dm_cands.sort_by(|a, b| b.1.total_cmp(&a.1));
    dm_cands.truncate(5);
    let dw = if dm_cands.is_empty() { 0.0 } else { 1.0 / dm_cands.len() as f64 };
    let dm_picks: Vec<GuruPick> = dm_cands
        .iter()
        .map(|&(s, sc, m6)| GuruPick {
            symbol: pn.syms[s].clone(),
            weight: dw,
            price: pn.quoted(s, t, pn.last[s][t]),
            stop_2atr: stop_of(s),
            note: format!("Dual Mom {} (6m {})", pct(sc), pct(m6)),
        })
        .collect();

    // 4. Ray Dalio (Risk Parity / HRP sui migliori titoli sani sopra SMA200)
    let mut dal_cands: Vec<(usize, f64)> = active
        .iter()
        .copied()
        .filter(|&s| pn.feat[s][t][f::TREND200] > 0.0 && pn.feat[s][t][f::MOM_6] > 0.0)
        .map(|s| (s, pn.feat[s][t][f::R2_126].max(0.0) + pn.feat[s][t][f::MOM_6]))
        .collect();
    dal_cands.sort_by(|a, b| b.1.total_cmp(&a.1));
    dal_cands.truncate(8);
    let dal_syms: Vec<usize> = dal_cands.iter().map(|x| x.0).collect();
    let dal_w = if dal_syms.len() >= 2 {
        let start = t.saturating_sub(120).max(1);
        let n = dal_syms.len();
        let mut rets: Vec<Vec<f64>> = vec![Vec::new(); n];
        for d in start..=t {
            if dal_syms.iter().all(|&s| pn.has_bar(s, d) && pn.has_bar(s, d - 1) && pn.close[s][d - 1] > 0.0) {
                for (k, &s) in dal_syms.iter().enumerate() {
                    rets[k].push(pn.close[s][d] / pn.close[s][d - 1] - 1.0);
                }
            }
        }
        let m = rets.first().map(|v| v.len()).unwrap_or(0);
        if m >= 15 {
            let (cov, _delta) = crate::engine::ledoit_wolf_cov(&rets);
            crate::engine::hrp_weights_from_cov(&cov)
        } else {
            vec![1.0 / n as f64; n]
        }
    } else if dal_syms.len() == 1 {
        vec![1.0]
    } else {
        vec![]
    };
    let dal_picks: Vec<GuruPick> = dal_syms
        .iter()
        .zip(&dal_w)
        .map(|(&s, &w)| GuruPick {
            symbol: pn.syms[s].clone(),
            weight: w,
            price: pn.quoted(s, t, pn.last[s][t]),
            stop_2atr: stop_of(s),
            note: format!("Peso HRP (covarianza 120g): {:.1}%", w * 100.0),
        })
        .collect();

    // 5. Turtle Traders (Breakout Donchian 20/55g + sizing inverso ATR)
    let mut tur_cands: Vec<(usize, f64, f64)> = Vec::new();
    for &s in &active {
        let px = pn.last[s][t];
        let h20 = pn.hi20[s][t];
        let h55 = pn.hi55[s][t];
        let atr_p = pn.feat[s][t][f::ATR_PCT];
        if pn.feat[s][t][f::TREND200] > 0.0 && px.is_finite() && atr_p.is_finite() && atr_p > 0.002 {
            let near20 = h20.is_finite() && px >= h20 * 0.97;
            let near55 = h55.is_finite() && px >= h55 * 0.97;
            if near20 || near55 {
                let dist = if h55.is_finite() && h55 > 0.0 { px / h55 - 1.0 } else { 0.0 };
                tur_cands.push((s, dist, atr_p));
            }
        }
    }
    tur_cands.sort_by(|a, b| b.1.total_cmp(&a.1));
    tur_cands.truncate(5);
    let atr_inv: f64 = tur_cands.iter().map(|x| 1.0 / x.2).sum();
    let tur_picks: Vec<GuruPick> = tur_cands
        .iter()
        .map(|&(s, dist, ap)| GuruPick {
            symbol: pn.syms[s].clone(),
            weight: if atr_inv > 0.0 { (1.0 / ap) / atr_inv } else { 0.0 },
            price: pn.quoted(s, t, pn.last[s][t]),
            stop_2atr: stop_of(s),
            note: format!("Breakout 55g {} · ATR {:.1}%", pct(dist), ap * 100.0),
        })
        .collect();

    let mk = |id, guru, style, rule_summary, picks: Vec<GuruPick>| {
        let sum_w: f64 = picks.iter().map(|x| x.weight).sum();
        GuruPortfolio { id, guru, style, rule_summary, cash_pct: (1.0 - sum_w).clamp(0.0, 1.0), picks }
    };
    vec![
        mk("buffett", "Warren Buffett & Charlie Munger", "Quality Compounder", "Sopra SMA200, Qualità ≥ 2/3 (R² alto, bassa volatilità, DD contenuto), zero trappole, pesi 1/vol.", buf_picks),
        mk("minervini", "Mark Minervini", "Stage 2 Leader + VCP", "Trend Template Stage 2 ≥ 4/5, zero trappole, priorità a contrazione volatilità VCP < 0,75.", min_picks),
        mk("antonacci", "Gary Antonacci", "Dual Momentum", "Top 5 momentum 12-1m + 6m con filtro assoluto positivo sopra SMA200 (altrimenti 100% cash/rifugio).", dm_picks),
        mk("dalio", "Ray Dalio", "Risk Parity (HRP)", "Titoli sani sopra SMA200 pesati con Hierarchical Risk Parity sulla matrice di covarianza a 120 sedute.", dal_picks),
        mk("turtles", "Turtle Traders (R. Dennis)", "Donchian Breakout", "Breakout vicino ai massimi a 20/55 sedute sopra SMA200, sizing inverso all'ATR e stop 2×ATR.", tur_picks),
    ]
}

/// Correlazione di Pearson tra due serie giornaliere (mappa giorno -> rendimento) sulle date comuni.
pub fn series_corr_on_common_days(a: &[(i64, f64)], b: &[(i64, f64)], max_days: usize) -> Option<(f64, usize)> {
    let map_b: std::collections::HashMap<i64, f64> = b.iter().copied().filter(|x| x.1.is_finite()).collect();
    let mut pairs: Vec<(f64, f64)> = a
        .iter()
        .filter(|x| x.1.is_finite())
        .filter_map(|&(d, ra)| map_b.get(&d).map(|&rb| (ra, rb)))
        .collect();
    if pairs.len() > max_days {
        pairs = pairs[pairs.len() - max_days..].to_vec();
    }
    let n = pairs.len();
    if n < 15 {
        return None;
    }
    let ma = pairs.iter().map(|x| x.0).sum::<f64>() / n as f64;
    let mb = pairs.iter().map(|x| x.1).sum::<f64>() / n as f64;
    let mut cov = 0.0;
    let mut va = 0.0;
    let mut vb = 0.0;
    for (x, y) in pairs {
        cov += (x - ma) * (y - mb);
        va += (x - ma).powi(2);
        vb += (y - mb).powi(2);
    }
    if !(va.is_finite() && vb.is_finite() && va > 1e-18 && vb > 1e-18) {
        return None;
    }
    let c = (cov / (va * vb).sqrt()).clamp(-1.0, 1.0);
    c.is_finite().then_some((c, n))
}

/// Audit qualita' dati del pannello (stile QuantConnect LEAN): rileva titoli fermi/sospesi
/// (nessuna barra negli ultimi 10 giorni del pannello) e salti giornalieri anomali (>45% su azioni).
#[derive(Clone, Debug, Default)]
pub struct DataQualityReport {
    pub n_symbols: usize,
    pub stale_symbols: Vec<String>,
    pub spike_symbols: Vec<String>,
}

pub fn data_quality_audit(pn: &Panel, is_crypto: bool) -> DataQualityReport {
    let tn = pn.n_days();
    if tn < 2 {
        return DataQualityReport::default();
    }
    let spike_thr = if is_crypto { 0.85 } else { 0.45 };
    let mut stale = Vec::new();
    let mut spikes = Vec::new();
    let win_start = tn.saturating_sub(10);
    let spike_start = tn.saturating_sub(252);
    for s in 0..pn.n_sym() {
        if !pn.tradable[s] {
            continue;
        }
        let has_recent = (win_start..tn).any(|t| pn.has_bar(s, t));
        if !has_recent {
            stale.push(pn.syms[s].clone());
        }
        let mut found_spike = false;
        for t in (spike_start.max(1))..tn {
            if pn.has_bar(s, t) && pn.has_bar(s, t - 1) && pn.close[s][t - 1] > 0.0 {
                let r = (pn.close[s][t] / pn.close[s][t - 1] - 1.0).abs();
                if r > spike_thr {
                    found_spike = true;
                    break;
                }
            }
        }
        if found_spike {
            spikes.push(pn.syms[s].clone());
        }
    }
    DataQualityReport { n_symbols: pn.n_sym(), stale_symbols: stale, spike_symbols: spikes }
}

/// Calcola l'impatto stimato di 4 shock di mercato sul portafoglio attuale usando il Beta reale.
pub fn portfolio_stress_scenarios(beta_bench: f64, invested_frac: f64, capital: f64) -> Vec<StressScenario> {
    let eff_beta = if beta_bench.is_finite() && beta_bench.abs() > 1e-6 { beta_bench } else { invested_frac };
    let defs = [
        ("Correzione mercato (-10%)", -0.10),
        ("Crash rapido stile COVID (-20%)", -0.20),
        ("Bear market severo (-35%)", -0.35),
        ("Rally di mercato (+15%)", 0.15),
    ];
    defs.iter()
        .map(|&(label, shock)| {
            let imp = (eff_beta * shock).clamp(-0.95, 2.0);
            StressScenario { label, bench_shock: shock, port_impact_pct: imp, port_impact_amt: imp * capital }
        })
        .collect()
}

/// Riepilogo quantitativo strutturato per un singolo titolo (usato anche come contesto per KAIRA AI Mind).
pub fn ticker_quant_json(pn: &Panel, st: &Settings, sym: &str) -> Option<serde_json::Value> {
    let s = pn.index_of(sym)?;
    let t = last_bar(pn, s)?;
    let px_raw = pn.close[s][t];
    let px = pn.quoted(s, t, px_raw);
    let atr_q = pn.quoted(s, t, pn.atr[s][t]);
    let fe = &pn.feat[s][t];
    let ss = sym_stats(pn, st, s, t);
    let mc = masters_checklist(pn, st, s, t);
    let ps = position_sizing_guide(px, atr_q, st.capital, 0.01, st.costs.whole_shares);
    let n_conf = crate::engine::n_confirm(pn, s, t);

    let rets: Vec<f64> = (t.saturating_sub(504)..=t)
        .filter(|&k| k > 0 && pn.has_bar(s, k) && pn.last[s][k - 1].is_finite() && pn.last[s][k - 1] > 0.0)
        .map(|k| pn.close[s][k] / pn.last[s][k - 1] - 1.0)
        .collect();
    let (var95, cvar95) = if rets.len() > 50 {
        let mut r = rets;
        r.sort_by(|a, b| a.total_cmp(b));
        let k = (r.len() as f64 * 0.05) as usize;
        let v = r[k];
        let cv = r[..=k].iter().sum::<f64>() / (k + 1) as f64;
        (Some(v), Some(cv))
    } else {
        (None, None)
    };
    let mu = ss.nu + 0.5 * ss.sigma * ss.sigma;
    let kelly = if ss.sigma > 0.0 { mu / (ss.sigma * ss.sigma) } else { 0.0 };
    let fin = |v: f64| if v.is_finite() { serde_json::json!(v) } else { serde_json::Value::Null };

    Some(serde_json::json!({
        "simbolo": pn.syms[s],
        "data": day_to_date(pn.days[t]),
        "valuta": if st.base_currency.is_empty() { "USD" } else { st.base_currency.as_str() },
        "prezzo": fin(px),
        "regime": pn.regime[t].name(),
        "regimeScore": fin(pn.regime_score[t]),
        "distSma200": fin(fe[f::TREND200]),
        "aboveEma50": fin(fe[f::ABOVE_EMA50]),
        "emaGap": fin(fe[f::EMA_GAP]),
        "rsi14": fin(fe[f::RSI14]),
        "mom1m": fin(fe[f::R_1M]),
        "mom3m": fin(fe[f::MOM_3]),
        "mom6m": fin(fe[f::MOM_6]),
        "mom12_1m": fin(fe[f::MOM_12_1]),
        "dd52": fin(fe[f::DD252]),
        "r2_126": fin(fe[f::R2_126]),
        "er20": fin(fe[f::ER20]),
        "minervini": mc.minervini_score,
        "buffett": mc.buffett_quality,
        "tudorAboveSma200": mc.tudor_above_sma200,
        "vcpRatio": fin(mc.vcp_ratio),
        "vcpReady": mc.vcp_ready,
        "redFlags": mc.traps,
        "volAnnua": fin(ss.sigma),
        "atr": fin(atr_q),
        "atrPct": fin(fe[f::ATR_PCT]),
        "stop2Atr": if ps.stop_price > 0.0 && ps.stop_price.is_finite() { serde_json::json!(ps.stop_price) } else { serde_json::Value::Null },
        "stopDistPct": if ps.stop_dist_pct > 0.0 && ps.stop_dist_pct.is_finite() { serde_json::json!(ps.stop_dist_pct) } else { serde_json::Value::Null },
        "var95": var95.filter(|x| x.is_finite()),
        "cvar95": cvar95.filter(|x| x.is_finite()),
        "pSu": fin(ss.p_abs),
        "pRel": fin(ss.p_rel),
        "driftPrudente": fin(ss.nu),
        "kelly": fin(kelly),
        "conferme": n_conf,
        "confermeMax": crate::engine::N_CONFIRM,
        "orizzonte": st.model_horizon,
    }))
}

pub fn analyze(pn: &Panel, st: &Settings, sym: &str) -> Result<(), String> {
    let s = pn.index_of(sym).ok_or(format!(
        "{sym}: nessun dato valido su Yahoo Finance (simbolo errato? Usa il formato Yahoo, es. ENI.MI, SAP.DE, AAPL)"
    ))?;
    let t = last_bar(pn, s).ok_or("nessun dato")?;
    let px = pn.close[s][t];
    let fe = &pn.feat[s][t];
    let ss = sym_stats(pn, st, s, t);
    let h = st.model_horizon;
    println!("\n=== AEGIS - analisi {} al {} ===", pn.syms[s], day_to_date(pn.days[t]));
    println!("Prezzo: {:.2} (quotato; le statistiche usano i prezzi rettificati per dividendi e split)", pn.quoted(s, t, px));
    println!(
        "Regime di mercato: {}  (score {:+.2}, breadth {}, VIX {:.1})",
        pn.regime[t].name(),
        pn.regime_score[t],
        pctu(pn.breadth[t]),
        pn.vix[t]
    );
    println!("\n-- Trend e momentum --");
    println!("  Distanza da SMA200:   {}", pct(fe[f::TREND200]));
    println!("  Momentum 12-1 mesi:   {}", pct(fe[f::MOM_12_1]));
    println!("  Momentum 6 mesi:      {}", pct(fe[f::MOM_6]));
    println!("  Momentum 3 mesi:      {}", pct(fe[f::MOM_3]));
    println!("  Rendimento 1 mese:    {}", pct(fe[f::R_1M]));
    println!("  R2 trend (126g):      {:+.2}", fe[f::R2_126]);
    println!("  Efficiency ratio:     {:.2}", fe[f::ER20]);
    println!("  RSI14:                {:.1}", fe[f::RSI14]);
    println!("  Drawdown da max 52s:  {}", pct(fe[f::DD252]));

    let mc = masters_checklist(pn, st, s, t);
    println!("\n-- Checklist dei Maestri & Trappole --");
    println!("  Minervini Stage 2:      {}/5  (trend sano sopra SMA200, SMA200 in salita, EMA20>50, vicino max 52s, mom 6m > 0)", mc.minervini_score);
    println!("  Buffett/Munger Qualita': {}/3  (R2 trend >= 0.40, volatilita' <= 35%, drawdown 52s >= -25%)", mc.buffett_quality);
    println!("  Paul Tudor Jones SMA200: {}", if mc.tudor_above_sma200 { "OK (sopra SMA200)" } else { "DIFESA (sotto SMA200)" });
    println!("  Minervini VCP (vol 10g/60g): {:.2}{}", mc.vcp_ratio, if mc.vcp_ready { "  [SETUP VCP PRONTO]" } else { "" });
    let ps = position_sizing_guide(pn.quoted(s, t, px), pn.quoted(s, t, pn.atr[s][t]), st.capital, 0.01, st.costs.whole_shares);
    if ps.shares > 0.0 {
        println!(
            "  Position Sizing (rischio 1% su {:.0}): ~{} azioni ({:.0}, peso {:.1}%), stop 2xATR a {:.2} (-{:.1}%)",
            st.capital,
            fmt_qty(ps.shares),
            ps.notional,
            ps.weight * 100.0,
            ps.stop_price,
            ps.stop_dist_pct * 100.0
        );
    }
    if mc.traps.is_empty() {
        println!("  Trappole (Red Flags):   nessuna trappola rilevata");
    } else {
        for tr in &mc.traps {
            println!("  [!] {}", tr);
        }
    }
    println!("\n-- Rischio --");
    println!("  Volatilita' annua (EWMA+60g): {}", pctu(ss.sigma));
    println!("  ATR14: {:.2} ({} del prezzo)", pn.quoted(s, t, pn.atr[s][t]), pctu(fe[f::ATR_PCT]));
    let rets: Vec<f64> = (t.saturating_sub(504)..=t)
        .filter(|&k| k > 0 && pn.has_bar(s, k) && pn.last[s][k - 1].is_finite())
        .map(|k| pn.close[s][k] / pn.last[s][k - 1] - 1.0)
        .collect();
    if rets.len() > 50 {
        let mut r = rets.clone();
        r.sort_by(|a, b| a.total_cmp(b));
        let k = (r.len() as f64 * 0.05) as usize;
        let var = r[k];
        let cvar = r[..=k].iter().sum::<f64>() / (k + 1) as f64;
        println!("  VaR 95% 1 giorno (storico 2 anni): {}   CVaR: {}", pct(var), pct(cvar));
    }

    println!("\n-- Modello probabilistico (out-of-sample, orizzonte {h} giorni) --");
    println!("  P(rendimento > 0):                 {}", pctu(ss.p_abs));
    println!("  P(batte la mediana dell'universo): {}", pctu(ss.p_rel));
    println!("  Drift stimato (log, annuo, prudente): {}", pct(ss.nu));
    let mu = ss.nu + 0.5 * ss.sigma * ss.sigma;
    let kelly = if ss.sigma > 0.0 { mu / (ss.sigma * ss.sigma) } else { 0.0 };
    println!(
        "  Kelly (continuo) {:.2} -> mezza Kelly: {} (tetto teorico per il SOLO titolo, senza leva;
   ignora la diversificazione: il peso reale lo decide il portafoglio di `segnali`)",
        kelly,
        pctu((kelly * 0.5).clamp(0.0, 1.0))
    );

    println!("\n-- Intervalli di prezzo previsti (lognormale con drift del modello) --");
    println!("  {:>10} {:>10} {:>10} {:>10} {:>10} {:>10}", "orizzonte", "P5", "P25", "mediana", "P75", "P95");
    for (lab, d) in [("1 settim.", 5.0), ("1 mese", 21.0), ("3 mesi", 63.0), ("1 anno", 252.0)] {
        print!("  {:>10}", lab);
        for q in [0.05, 0.25, 0.5, 0.75, 0.95] {
            print!(" {:>10.2}", pn.quoted(s, t, price_quantile(px, ss.nu, ss.sigma, d, q)));
        }
        println!("   P(su) {}", pctu(prob_above(px, px, ss.nu, ss.sigma, d)));
    }

    println!("\n-- Probabilita' di toccare prima il target o lo stop --");
    let atr_pct = fe[f::ATR_PCT];
    let k = if st.params.atr_stop_mult > 0.0 { st.params.atr_stop_mult } else { 3.0 };
    let stop_d = (k * atr_pct).clamp(0.01, 0.6);
    for rr in [1.0, 2.0, 3.0] {
        println!(
            "  target +{:.1}% vs stop -{:.1}% (R={:.0}): P(target prima) = {}",
            stop_d * rr * 100.0,
            stop_d * 100.0,
            rr,
            pctu(prob_up_first(stop_d * rr, stop_d, ss.nu, ss.sigma))
        );
    }

    println!("\n-- Statistiche storiche condizionate (storia del titolo) --");
    let above = fe[f::TREND200] > 0.0;
    let mpos = fe[f::MOM_6] > 0.0;
    println!(
        "  Stato attuale: {} SMA200, momentum 6m {}",
        if above { "sopra" } else { "sotto" },
        if mpos { "positivo" } else { "negativo" }
    );
    for hz in [5usize, 21, 63] {
        let (mut n_all, mut up_all, mut sum_all) = (0usize, 0usize, 0.0);
        let (mut n_c, mut up_c, mut sum_c) = (0usize, 0usize, 0.0);
        for k0 in 0..t.saturating_sub(hz) {
            if !pn.feat_valid(s, k0) {
                continue;
            }
            let a = pn.last[s][k0];
            let b = pn.last[s][k0 + hz];
            if !(a.is_finite() && b.is_finite()) {
                continue;
            }
            let r = b / a - 1.0;
            n_all += 1;
            sum_all += r;
            if r > 0.0 {
                up_all += 1;
            }
            let fk = &pn.feat[s][k0];
            if (fk[f::TREND200] > 0.0) == above && (fk[f::MOM_6] > 0.0) == mpos {
                n_c += 1;
                sum_c += r;
                if r > 0.0 {
                    up_c += 1;
                }
            }
        }
        if n_all > 0 && n_c > 0 {
            println!(
                "  {:>2} giorni: P(su) {} (media {}) | nello stato attuale: P(su) {} (media {}, {} casi)",
                hz,
                pctu(up_all as f64 / n_all as f64),
                pct(sum_all / n_all as f64),
                pctu(up_c as f64 / n_c as f64),
                pct(sum_c / n_c as f64),
                n_c
            );
        }
    }
    // Score medio dell'ensemble: lo stesso criterio usato da `segnali`.
    let ens_score = |o: usize| -> f64 {
        let all: Vec<&crate::config::Params> = std::iter::once(&st.params).chain(st.ensemble.iter()).collect();
        all.iter().map(|q| score(q, &pn.comp[o][t])).sum::<f64>() / all.len() as f64
    };
    let sc = ens_score(s);
    let mut rank = 1;
    let mut tot = 0;
    for o in 0..pn.n_sym() {
        if pn.tradable[o] && !pn.is_haven[o] && pn.feat_valid(o, t) {
            tot += 1;
            if ens_score(o) > sc {
                rank += 1;
            }
        }
    }
    println!(
        "\nScore AEGIS (media ensemble, come in `segnali`): {:+.2}  (posizione {rank} su {tot} titoli dell'universo)",
        sc
    );
    println!("Nota: stime statistiche, non garanzie. Il passato non garantisce il futuro.");
    Ok(())
}

/// Segnali per la prossima seduta, ricavati dal MOTORE: lo stesso stato (posizioni, isteresi,
/// tenuta fiscale, pyramiding, freni, stop, cadenza dei ribilanciamenti) che avrebbe il backtest
/// avviato da `backtest_start`. Gli importi sono riscalati sul capitale indicato.
pub fn signals(pn: &Panel, st: &Settings, capital: f64) {
    if pn.n_days() == 0 {
        println!("Nessun dato disponibile.");
        return;
    }
    let t = pn.n_days() - 1;
    let p = &st.params;
    let t0 = pn.day_index(crate::data::date_to_day(&st.backtest_start).unwrap_or(0)).min(t);
    let sim = crate::engine::Sim { pn, p, ens: &st.ensemble, excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax };
    let r = sim.run(t0, pn.n_days(), st.capital);
    let eq = *r.equity.last().unwrap_or(&st.capital);
    let eq_safe = eq.max(1e-9);
    let k = capital / eq_safe; // riscala posizioni e ordini sul capitale dell'utente
    println!("\n=== AEGIS - portafoglio del modello e ordini per la prossima seduta (dati al {}) ===", day_to_date(pn.days[t]));
    println!(
        "Regime composito: {} (score {:+.2}) | regime lento {} vs SMA200: {} | breadth {} | VIX {:.1}",
        pn.regime[t].name(),
        pn.regime_score[t],
        st.universe.benchmark,
        pn.regime_slow[t].name(),
        pctu(pn.breadth[t]),
        pn.vix[t]
    );
    let _ = regime_exposure(p, pn, t);
    if crate::engine::crash_state_at(pn, p, t) {
        println!(
            "!! CRASH GUARD ATTIVO: crollo rapido del mercato -> esposizione ridotta al {:.0}% finche' il mercato non rimbalza",
            p.crash_expo * 100.0
        );
    }
    let ens_score = |o: usize| -> f64 {
        let all: Vec<&crate::config::Params> = std::iter::once(p).chain(st.ensemble.iter()).collect();
        all.iter().map(|q| score(q, &pn.comp[o][t])).sum::<f64>() / all.len() as f64
    };

    println!("\nPORTAFOGLIO DEL MODELLO (riscalato su un capitale di {:.2}):", capital);
    println!(
        "{:<9} {:>6} {:>10} {:>8} {:>10} {:>10} {:>8} {:>7} {:>7} {:>6}",
        "Titolo", "Peso", "Valore", "Azioni", "Prezzo", "Stop", "Guad.", "P(su)", "P(rel)", "Conf."
    );
    let mut invested = 0.0;
    let mut rows: Vec<(usize, f64)> = r.final_positions.iter().map(|(s, q)| (*s, q.qty * pn.last[*s][t])).collect();
    rows.sort_by(|a, b| b.1.total_cmp(&a.1));
    for (s, v) in &rows {
        let q = &r.final_positions.iter().find(|x| x.0 == *s).unwrap().1;
        let fa = pn.adj(*s, t);
        let px = pn.last[*s][t];
        let avg = q.cost / q.qty.max(1e-12);
        let ss = sym_stats(pn, st, *s, t);
        invested += v;
        println!(
            "{:<9} {:>5.1}% {:>10.2} {:>8} {:>10.2} {:>10} {:>8} {:>7} {:>7} {:>4}/{}",
            pn.syms[*s],
            v / eq_safe * 100.0,
            v * k,
            fmt_qty(st.costs.shown_qty(q.qty * fa * k)),
            px / fa,
            if q.stop > 0.0 { format!("{:.2}", q.stop / fa) } else { "-".into() },
            if avg > 0.0 { pct(px / avg - 1.0) } else { "-".into() },
            pctu(ss.p_abs),
            pctu(ss.p_rel),
            crate::engine::n_confirm(pn, *s, t),
            crate::engine::N_CONFIRM
        );
    }
    println!("Liquidita': {:.1}%   Investito: {:.1}%", (1.0 - invested / eq_safe) * 100.0, invested / eq_safe * 100.0);

    // ordini per l'apertura di domani (eseguiti dal motore alla prossima seduta)
    if r.pending.is_empty() {
        let next = r.last_rebal.map(|lr| p.rebalance_days.saturating_sub(t - lr)).unwrap_or(0);
        println!("\nNessun ordine per la prossima apertura. Prossimo ribilanciamento tra circa {} sedute", next);
        println!("(prima se scatta uno stop, il crash guard o un cambio di regime).");
    } else {
        println!("\nORDINI PER LA PROSSIMA APERTURA:");
        for o in &r.pending {
            let s = o.s;
            let px = pn.last[s][t];
            let qpx = px / pn.adj(s, t);
            let cur_v = r.final_positions.iter().find(|x| x.0 == s).map(|x| x.1.qty * px).unwrap_or(0.0);
            let delta = (o.target_value - cur_v) * k;
            if delta.abs() < 1e-6 || !qpx.is_finite() || qpx <= 0.0 {
                continue;
            }
            println!(
                "  {} {:<9} ~{:>6} azioni (~{:>10.2}) -> peso obiettivo {:>5.1}%  [{}]{}",
                if delta > 0.0 { "COMPRA" } else { "VENDI " },
                pn.syms[s],
                fmt_qty(st.costs.shown_qty(delta.abs() / qpx)),
                delta.abs(),
                o.target_value / eq_safe * 100.0,
                o.reason.name(),
                if o.age > 0 || !pn.has_bar(s, t) { " (rinviato: manca la quotazione)" } else { "" }
            );
        }
    }

    // concentrazione: gruppi/settori del portafoglio risultante
    let tg: Vec<crate::engine::Target> = rows.iter().map(|(s, v)| crate::engine::Target { s: *s, weight: v / eq_safe, score: ens_score(*s) }).collect();
    let groups = crate::engine::describe_groups(pn, p, t, &tg);
    if groups.iter().any(|g| g.0.len() > 1) {
        println!("\nGruppi di titoli che si muovono insieme (settore o correlazione a 120 sedute):");
        for (m, w, cap) in &groups {
            let names: Vec<&str> = m.iter().map(|&s| pn.syms[s].as_str()).collect();
            let mom = m.iter().map(|&s| pn.feat[s][t][f::MOM_6]).sum::<f64>() / m.len() as f64;
            println!(
                "  {:>5.1}%  {:<44} slancio 6m {:>8}{}",
                w * 100.0,
                names.join(", "),
                pct(mom),
                if p.cluster_corr < 1.0 { format!("  tetto dinamico {:.0}%", cap * 100.0) } else { String::new() }
            );
        }
    }

    println!("\nProtezioni attive:");
    if p.cat_stop > 0.0 {
        println!("  - stop anti-catastrofe: -{:.0}% dal prezzo medio di carico", p.cat_stop * 100.0);
    }
    if p.lock_trigger > 0.0 {
        println!("  - blocco guadagni: dopo +{:.0}% trailing a -{:.0}% dal massimo", p.lock_trigger * 100.0, p.lock_trail * 100.0);
    }
    if p.atr_stop_mult > 0.0 {
        println!("  - trailing stop: massimo - {:.1} x ATR14", p.atr_stop_mult);
    }
    if p.crash_guard {
        println!("  - crash guard: benchmark -{:.0}% in 10 sedute -> esposizione {:.0}%", p.crash_drop * 100.0, p.crash_expo * 100.0);
    }
    if p.dd_brake > 0.0 {
        println!("  - freno drawdown: oltre -{:.0}% esposizione dimezzata{}", p.dd_brake * 100.0, if p.dd_daily { " (controllo giornaliero)" } else { "" });
    }
    if p.cat_stop <= 0.0 && p.lock_trigger <= 0.0 && p.atr_stop_mult <= 0.0 {
        println!("  - nessuno stop sul singolo titolo per il set principale (la colonna Stop mostra quelli dell'ensemble)");
    }
    if !st.ensemble.is_empty() {
        println!("Portafoglio = media di {} set di parametri calibrati (ensemble), quote < 3% consolidate.", st.ensemble.len() + 1);
    }
    // Salute interna del mercato + Rischio & Stress Test del portafoglio attuale
    let mi = market_internals(pn, st, t);
    let pw: Vec<(usize, f64)> = rows.iter().map(|&(s, v)| (s, v / eq.max(1e-9))).collect();
    let ph = portfolio_health(pn, t, &pw);
    let inv_frac = invested / eq.max(1e-9);
    let stress = portfolio_stress_scenarios(ph.beta_bench, inv_frac, capital);
    println!(
        "\nSalute interna mercato ({} titoli): sopra SMA200 {} | Stage 2 {} | max 52s {} | Falling Knife {}",
        mi.n_active,
        pctu(mi.pct_above_sma200),
        pctu(mi.pct_stage2),
        pctu(mi.pct_near_high),
        pctu(mi.pct_falling_knife)
    );
    println!("  {}", mi.diagnosis);
    println!(
        "Rischio portafoglio ({}): {} posizioni (effettive {:.1}) | corr. media {:.2} | beta {:.2} | vol. stimata {} | VaR95 1g {}",
        ph.grade,
        ph.n_positions,
        ph.effective_n,
        ph.avg_corr,
        ph.beta_bench,
        pctu(ph.est_vol_ann),
        pct(ph.est_var95_1d)
    );
    println!(
        "  Stress test: -10% => {} ({:+.0}) | -20% => {} ({:+.0}) | -35% => {} ({:+.0}) | +15% => {} ({:+.0})",
        pct(stress[0].port_impact_pct), stress[0].port_impact_amt,
        pct(stress[1].port_impact_pct), stress[1].port_impact_amt,
        pct(stress[2].port_impact_pct), stress[2].port_impact_amt,
        pct(stress[3].port_impact_pct), stress[3].port_impact_amt,
    );
    let dq = data_quality_audit(pn, st.weekdays_only);
    if !dq.stale_symbols.is_empty() || !dq.spike_symbols.is_empty() {
        println!(
            "  Audit dati: titoli fermi >10g: {} | salti anomali ultimo anno: {}",
            if dq.stale_symbols.is_empty() { "nessuno".into() } else { dq.stale_symbols.join(", ") },
            if dq.spike_symbols.is_empty() { "nessuno".into() } else { dq.spike_symbols.join(", ") }
        );
    }
    println!("Gli ordini sono quelli che il backtest eseguirebbe domani: per seguirli nel tempo usa `aegis paper`.");
    println!("P(su) = probabilita' stimata di rialzo a {} sedute; P(rel) = di battere la mediana; Conf. = conferme indipendenti.", st.model_horizon);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn stress_scenarios_scale_with_beta_and_capital() {
        let sc = portfolio_stress_scenarios(0.8, 0.8, 10_000.0);
        assert_eq!(sc.len(), 4);
        // -10% benchmark * 0.8 beta = -8% (-800)
        assert!((sc[0].port_impact_pct - (-0.08)).abs() < 1e-9);
        assert!((sc[0].port_impact_amt - (-800.0)).abs() < 1e-9);
        // +15% benchmark * 0.8 beta = +12% (+1200)
        assert!((sc[3].port_impact_pct - 0.12).abs() < 1e-9);
        assert!((sc[3].port_impact_amt - 1200.0).abs() < 1e-9);
    }

    #[test]
    fn stress_scenarios_fallback_to_invested_when_beta_zero() {
        let sc = portfolio_stress_scenarios(0.0, 0.5, 20_000.0);
        assert!((sc[1].port_impact_pct - (-0.10)).abs() < 1e-9);
        assert!((sc[1].port_impact_amt - (-2000.0)).abs() < 1e-9);
    }

    #[test]
    fn position_sizer_caps_risk_at_one_percent_and_max_weight() {
        // Capitale 10.000, prezzo 100, ATR 2.5 -> stop 2*ATR = 5 (stop a 95), rischio 1% = 100 -> 20 azioni = 2.000 (20%)
        let g = position_sizing_guide(100.0, 2.5, 10_000.0, 0.01, true);
        assert_eq!(g.shares, 20.0);
        assert!((g.stop_price - 95.0).abs() < 1e-9);
        assert!((g.notional - 2000.0).abs() < 1e-9);
        // ATR piccolissimo (0.1): deve comunque rispettare il cap del 25% del capitale (max 25 azioni)
        let g2 = position_sizing_guide(100.0, 0.1, 10_000.0, 0.01, true);
        assert_eq!(g2.shares, 25.0);
        assert!((g2.weight - 0.25).abs() < 1e-9);
        // Crypto / quote frazionarie (BTC a 80.000, ATR 2.000, capitale 10.000): non deve restituire 0
        let g3 = position_sizing_guide(80_000.0, 2_000.0, 10_000.0, 0.01, false);
        assert!(g3.shares > 0.02 && g3.notional > 1500.0);
    }

    #[test]
    fn cross_market_corr_detects_positive_and_negative_links() {
        let mut a: Vec<(i64, f64)> = (0..30).map(|i| (i, if i % 2 == 0 { 0.02 } else { -0.01 })).collect();
        a.push((99, f64::NAN)); // NaN deve essere filtrato senza avvelenare la correlazione
        let b_pos = a.clone();
        let b_neg: Vec<(i64, f64)> = a.iter().map(|&(d, r)| (d, -r)).collect();
        let (cp, n1) = series_corr_on_common_days(&a, &b_pos, 60).unwrap();
        let (cn, n2) = series_corr_on_common_days(&a, &b_neg, 60).unwrap();
        assert_eq!(n1, 30);
        assert_eq!(n2, 30);
        assert!((cp - 1.0).abs() < 1e-9);
        assert!((cn + 1.0).abs() < 1e-9);
    }
}

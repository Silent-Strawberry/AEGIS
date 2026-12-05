//! Metriche di performance (formule corrette rispetto ai bot originali:
//! Sortino con downside deviation attorno a 0, profit factor senza mismatch di unita',
//! CAGR su anni effettivi) + tearsheet istituzionale ispirato a QuantStats / PyFolio / Jesse
//! (Ulcer Index, Martin Ratio, Omega, Tail Ratio, VaR/CVaR 95%, Expectancy, Payoff Ratio,
//! serie consecutive, skewness/kurtosis e confronto relativo al benchmark: Alpha, Beta, IR, Capture).

use crate::engine::{BtResult, Trade};

#[derive(Clone, Debug, Default)]
pub struct Metrics {
    pub years: f64,
    pub total_return: f64,
    pub cagr: f64,
    pub vol: f64,
    pub sharpe: f64,
    pub sortino: f64,
    pub max_dd: f64,
    pub calmar: f64,
    pub win_rate: f64,
    pub profit_factor: f64,
    pub avg_win: f64,
    pub avg_loss: f64,
    pub n_trades: usize,
    pub avg_hold: f64,
    pub exposure: f64,
    pub worst_year: f64,
    pub best_year: f64,
    pub pct_pos_years: f64,
    pub yearly: Vec<(i32, f64)>,
    /// Rendimenti mensili composti (anno, mese 1..=12, rendimento) per heatmap stile QuantStats/PyFolio.
    pub monthly: Vec<(i32, u32, f64)>,
    pub best_month: f64,
    pub worst_month: f64,
    pub pct_pos_months: f64,
    /// Giorni di borsa medi per recuperare il drawdown massimo.
    pub max_dd_days: usize,
    /// Drawdown medio su tutta la serie (frazione negativa).
    pub avg_dd: f64,
    /// Percentuale di sedute passate sotto il picco storico (time underwater, stile QuantStats).
    pub time_underwater_pct: f64,
    // --- Tearsheet istituzionale (QuantStats / PyFolio / Jesse) ---
    /// Ulcer Index: radice della media dei drawdown al quadrato (misura profondita' e durata del dolore).
    pub ulcer_index: f64,
    /// Martin Ratio (Ulcer Performance Index): CAGR / Ulcer Index.
    pub martin_ratio: f64,
    /// Omega Ratio (soglia 0%): somma dei rendimenti positivi / somma dei rendimenti negativi.
    pub omega: f64,
    /// Tail Ratio: 95° percentile / |5° percentile| dei rendimenti giornalieri (>1 = code positive piu' grandi).
    pub tail_ratio: f64,
    /// VaR storico giornaliero al 95% (5° percentile dei rendimenti, numero negativo).
    pub var_95: f64,
    /// CVaR / Expected Shortfall giornaliero al 95% (media del peggior 5% dei giorni).
    pub cvar_95: f64,
    /// Recovery Factor: rendimento totale / |max drawdown|.
    pub recovery_factor: f64,
    /// Asimmetria (skewness) dei rendimenti giornalieri.
    pub skewness: f64,
    /// Curtosi in eccesso (excess kurtosis) dei rendimenti giornalieri (code grasse > 0).
    pub kurtosis: f64,
    /// Probabilistic Sharpe Ratio (Bailey & Lopez de Prado): probabilita' che il vero Sharpe sia > 0,
    /// corretta per lunghezza campione, asimmetria e code grasse.
    pub psr: f64,
    /// Minimum Track Record Length (anni) per confidenza al 95% che il vero Sharpe sia > 0.
    pub min_track_years: f64,
    /// Payoff Ratio: guadagno medio % / |perdita media %| per operazione.
    pub payoff_ratio: f64,
    /// Expectancy: valore atteso medio % per operazione chiusa.
    pub expectancy: f64,
    /// Serie massima di operazioni vincenti consecutive.
    pub max_consec_wins: usize,
    /// Serie massima di operazioni perdenti consecutive.
    pub max_consec_losses: usize,
}

/// Statistiche relative al benchmark (stile PyFolio / QuantStats / LEAN).
#[derive(Clone, Debug, Default)]
pub struct BenchmarkStats {
    /// Beta del portafoglio rispetto al benchmark.
    pub beta: f64,
    /// Alpha annualizzato (Jensen, con risk-free = 0).
    pub alpha_ann: f64,
    /// Correlazione dei rendimenti giornalieri con il benchmark.
    pub corr: f64,
    /// Tracking Error annualizzato (deviazione standard dell'active return).
    pub tracking_error: f64,
    /// Information Ratio: active return annualizzato / tracking error.
    pub info_ratio: f64,
    /// Up Capture Ratio: rendimento composto nei giorni positivi del benchmark / benchmark.
    pub up_capture: f64,
    /// Down Capture Ratio: rendimento composto nei giorni negativi del benchmark / benchmark (<1 = difensivo).
    pub down_capture: f64,
}

pub fn daily_returns(eq: &[f64]) -> Vec<f64> {
    eq.windows(2).map(|w| if w[0] > 0.0 { w[1] / w[0] - 1.0 } else { 0.0 }).collect()
}

pub fn max_drawdown(eq: &[f64]) -> (f64, usize) {
    let mut peak = 0.0f64;
    let mut mdd = 0.0;
    let mut peak_i = 0;
    let mut longest = 0;
    for (i, &v) in eq.iter().enumerate() {
        if !v.is_finite() {
            continue;
        }
        if v > peak {
            peak = v;
            peak_i = i;
        }
        if peak > 0.0 {
            let dd = v / peak - 1.0;
            if dd < mdd {
                mdd = dd;
            }
            longest = longest.max(i - peak_i);
        }
    }
    (mdd, longest)
}

/// Episodi di drawdown piu' profondi di `min_dd` (frazione positiva): (picco, minimo, recupero o None, profondita').
pub fn drawdown_episodes(eq: &[f64], min_dd: f64) -> Vec<(usize, usize, Option<usize>, f64)> {
    let mut out = Vec::new();
    let mut peak_i = 0usize;
    let mut trough_i = 0usize;
    let mut depth = 0.0f64;
    for i in 0..eq.len() {
        if !eq[i].is_finite() {
            continue;
        }
        if eq[i] >= eq[peak_i] {
            if depth <= -min_dd {
                out.push((peak_i, trough_i, Some(i), depth));
            }
            peak_i = i;
            trough_i = i;
            depth = 0.0;
        } else if eq[peak_i] > 0.0 {
            let d = eq[i] / eq[peak_i] - 1.0;
            if d < depth {
                depth = d;
                trough_i = i;
            }
        }
    }
    if depth <= -min_dd {
        out.push((peak_i, trough_i, None, depth));
    }
    out.sort_by(|a, b| a.3.total_cmp(&b.3));
    out
}

pub fn from_equity(eq: &[f64], days: &[i64]) -> Metrics {
    let mut m = Metrics::default();
    if eq.len() < 2 || days.len() != eq.len() {
        return m;
    }
    let first = eq[0];
    let last = *eq.last().unwrap();
    m.years = ((days[days.len() - 1] - days[0]) as f64 / 365.25).max(1.0 / 252.0);
    m.total_return = if first > 0.0 { last / first - 1.0 } else { 0.0 };
    m.cagr = if first > 0.0 && last > 0.0 { (last / first).powf(1.0 / m.years) - 1.0 } else { -1.0 };
    let r = daily_returns(eq);
    let n = r.len() as f64;
    let mean = r.iter().sum::<f64>() / n;
    let sd = (r.iter().map(|x| (x - mean).powi(2)).sum::<f64>() / (n - 1.0).max(1.0)).sqrt();
    let dd = (r.iter().map(|x| x.min(0.0).powi(2)).sum::<f64>() / n).sqrt();
    m.vol = sd * 252f64.sqrt();
    m.sharpe = if sd > 0.0 { mean / sd * 252f64.sqrt() } else { 0.0 };
    m.sortino = if dd > 0.0 { mean / dd * 252f64.sqrt() } else { 0.0 };
    let (mdd, longest) = max_drawdown(eq);
    m.max_dd = mdd;
    m.max_dd_days = longest;
    m.calmar = if mdd < 0.0 { m.cagr / -mdd } else { 0.0 };
    m.recovery_factor = if mdd < 0.0 { m.total_return / -mdd } else { 0.0 };
    // Ulcer Index, Martin Ratio, Drawdown medio e Time Underwater (QuantStats / PyFolio)
    m.ulcer_index = ulcer_index(eq);
    let (avg_dd, uw_pct) = underwater_stats(eq);
    m.avg_dd = avg_dd;
    m.time_underwater_pct = uw_pct;
    m.martin_ratio = if m.ulcer_index > 1e-12 { m.cagr / m.ulcer_index } else { 0.0 };
    // Omega Ratio (soglia 0%), VaR/CVaR 95%, Tail Ratio, Skewness, Excess Kurtosis
    let gains: f64 = r.iter().filter(|&&x| x > 0.0).sum();
    let losses: f64 = r.iter().filter(|&&x| x < 0.0).map(|&x| -x).sum();
    m.omega = if losses > 1e-12 { gains / losses } else if gains > 0.0 { f64::INFINITY } else { 0.0 };
    if !r.is_empty() {
        let mut sorted = r.clone();
        sorted.sort_by(|a, b| a.total_cmp(b));
        let p05 = quantile_sorted(&sorted, 0.05);
        let p95 = quantile_sorted(&sorted, 0.95);
        m.var_95 = p05;
        let tail_n = ((sorted.len() as f64 * 0.05).floor() as usize).max(1);
        m.cvar_95 = sorted[..tail_n].iter().sum::<f64>() / tail_n as f64;
        m.tail_ratio = if p05 < -1e-12 { p95 / -p05 } else { 0.0 };
        if sd > 1e-12 && n >= 4.0 {
            let m3 = r.iter().map(|&x| ((x - mean) / sd).powi(3)).sum::<f64>() / n;
            let m4 = r.iter().map(|&x| ((x - mean) / sd).powi(4)).sum::<f64>() / n;
            m.skewness = m3;
            m.kurtosis = m4 - 3.0;
            // Probabilistic Sharpe Ratio (PSR, Bailey & Lopez de Prado 2012) con SR giornaliero non annualizzato
            let sr_1d = mean / sd;
            let denom_sq = (1.0 - m.skewness * sr_1d + ((m4 - 1.0) / 4.0) * sr_1d * sr_1d).max(1e-9);
            let z = sr_1d * (n - 1.0).max(1.0).sqrt() / denom_sq.sqrt();
            m.psr = crate::prob::norm_cdf(z);
            // Minimum Track Record Length (anni) al 95% (z_95 = 1.64485)
            if sr_1d > 1e-6 {
                let z95 = 1.6448536269514722;
                let min_obs = 1.0 + denom_sq * (z95 / sr_1d).powi(2);
                m.min_track_years = (min_obs / 252.0).min(99.9);
            }
        }
    }
    // rendimenti per anno solare
    let mut yearly: Vec<(i32, f64)> = Vec::new();
    let mut start_v = first;
    let mut cur_y = crate::engine::year_of(days[0]);
    for i in 1..eq.len() {
        let y = crate::engine::year_of(days[i]);
        if y != cur_y {
            if start_v > 0.0 {
                yearly.push((cur_y, eq[i - 1] / start_v - 1.0));
            }
            start_v = eq[i - 1];
            cur_y = y;
        }
    }
    if start_v > 0.0 {
        yearly.push((cur_y, last / start_v - 1.0));
    }
    if !yearly.is_empty() {
        m.worst_year = yearly.iter().map(|x| x.1).fold(f64::MAX, f64::min);
        m.best_year = yearly.iter().map(|x| x.1).fold(f64::MIN, f64::max);
        m.pct_pos_years = yearly.iter().filter(|x| x.1 > 0.0).count() as f64 / yearly.len() as f64;
    }
    m.yearly = yearly;
    // rendimenti per mese solare (anno, mese 1..=12)
    let mut monthly: Vec<(i32, u32, f64)> = Vec::new();
    let ym_of = |d: i64| -> (i32, u32) {
        let s = crate::data::day_to_date(d);
        let y = s.get(0..4).and_then(|x| x.parse::<i32>().ok()).unwrap_or(1970);
        let mo = s.get(5..7).and_then(|x| x.parse::<u32>().ok()).unwrap_or(1);
        (y, mo)
    };
    let mut m_start = first;
    let mut cur_ym = ym_of(days[0]);
    for i in 1..eq.len() {
        let ym = ym_of(days[i]);
        if ym != cur_ym {
            if m_start > 0.0 {
                monthly.push((cur_ym.0, cur_ym.1, eq[i - 1] / m_start - 1.0));
            }
            m_start = eq[i - 1];
            cur_ym = ym;
        }
    }
    if m_start > 0.0 {
        monthly.push((cur_ym.0, cur_ym.1, last / m_start - 1.0));
    }
    if !monthly.is_empty() {
        m.best_month = monthly.iter().map(|x| x.2).fold(f64::MIN, f64::max);
        m.worst_month = monthly.iter().map(|x| x.2).fold(f64::MAX, f64::min);
        m.pct_pos_months = monthly.iter().filter(|x| x.2 > 0.0).count() as f64 / monthly.len() as f64;
    }
    m.monthly = monthly;
    m
}

pub fn add_trades(m: &mut Metrics, trades: &[Trade]) {
    let sells: Vec<&Trade> = trades.iter().filter(|t| !t.buy).collect();
    m.n_trades = sells.len();
    if sells.is_empty() {
        return;
    }
    let wins: Vec<f64> = sells.iter().filter(|t| t.pnl > 0.0).map(|t| t.pnl).collect();
    let losses: Vec<f64> = sells.iter().filter(|t| t.pnl <= 0.0).map(|t| -t.pnl).collect();
    m.win_rate = wins.len() as f64 / sells.len() as f64;
    let gw: f64 = wins.iter().sum();
    let gl: f64 = losses.iter().sum();
    m.profit_factor = if gl > 0.0 { gw / gl } else if gw > 0.0 { f64::INFINITY } else { 0.0 };
    m.avg_win = if wins.is_empty() { 0.0 } else { sells.iter().filter(|t| t.pnl > 0.0).map(|t| t.ret).sum::<f64>() / wins.len() as f64 };
    m.avg_loss = if losses.is_empty() { 0.0 } else { sells.iter().filter(|t| t.pnl <= 0.0).map(|t| t.ret).sum::<f64>() / losses.len() as f64 };
    m.avg_hold = sells.iter().map(|t| t.hold_days as f64).sum::<f64>() / sells.len() as f64;
    m.payoff_ratio = if m.avg_loss < -1e-12 { m.avg_win / -m.avg_loss } else { 0.0 };
    m.expectancy = m.win_rate * m.avg_win + (1.0 - m.win_rate) * m.avg_loss;
    // Serie massime consecutive (vincenti e perdenti)
    let (mut cw, mut cl, mut mw, mut ml) = (0usize, 0usize, 0usize, 0usize);
    for t in &sells {
        if t.pnl > 0.0 {
            cw += 1;
            cl = 0;
            mw = mw.max(cw);
        } else {
            cl += 1;
            cw = 0;
            ml = ml.max(cl);
        }
    }
    m.max_consec_wins = mw;
    m.max_consec_losses = ml;
}

/// Ulcer Index: misura quadratica media dei drawdown percentuali dal picco.
pub fn ulcer_index(eq: &[f64]) -> f64 {
    if eq.len() < 2 {
        return 0.0;
    }
    let mut peak = eq[0].max(1e-12);
    let mut sum_sq = 0.0;
    for &v in eq {
        if v > peak {
            peak = v;
        }
        let dd = (v / peak - 1.0).min(0.0);
        sum_sq += dd * dd;
    }
    (sum_sq / eq.len() as f64).sqrt()
}

/// Statistiche Rolling a finestra mobile (es. 252 sedute = 12 mesi, stile QuantStats/PyFolio).
#[derive(Default, Clone, Debug)]
pub struct RollingStats {
    pub n_windows: usize,
    pub pct_pos_sharpe: f64,
    pub pct_sharpe_above_1: f64,
    pub median_sharpe: f64,
    pub min_sharpe: f64,
    pub max_sharpe: f64,
    pub avg_vol: f64,
}

/// Calcola la distribuzione dello Sharpe Ratio e della volatilita' su finestre mobili di `win` sedute
/// (campionate ogni `step` sedute per efficienza, es. win=252, step=5).
pub fn rolling_sharpe_stats(eq: &[f64], win: usize, step: usize) -> Option<RollingStats> {
    let win = win.max(20);
    let step = step.max(1);
    if eq.len() <= win + 1 {
        return None;
    }
    let rets: Vec<f64> = eq.windows(2).map(|w| if w[0] > 0.0 { w[1] / w[0] - 1.0 } else { 0.0 }).collect();
    if rets.len() < win {
        return None;
    }
    let mut sharpes = Vec::new();
    let mut vols = Vec::new();
    let mut i = win;
    while i <= rets.len() {
        let sl = &rets[i - win..i];
        let n = sl.len() as f64;
        let mean = sl.iter().sum::<f64>() / n;
        let var = sl.iter().map(|x| (x - mean).powi(2)).sum::<f64>() / (n - 1.0).max(1.0);
        let sd = var.sqrt();
        if sd > 1e-12 && mean.is_finite() {
            sharpes.push((mean / sd) * 252f64.sqrt());
            vols.push(sd * 252f64.sqrt());
        }
        i += step;
    }
    if sharpes.is_empty() {
        return None;
    }
    sharpes.sort_by(|a, b| a.total_cmp(b));
    let n = sharpes.len();
    let median = if n % 2 == 0 { 0.5 * (sharpes[n / 2 - 1] + sharpes[n / 2]) } else { sharpes[n / 2] };
    Some(RollingStats {
        n_windows: n,
        pct_pos_sharpe: sharpes.iter().filter(|&&x| x > 0.0).count() as f64 / n as f64,
        pct_sharpe_above_1: sharpes.iter().filter(|&&x| x > 1.0).count() as f64 / n as f64,
        median_sharpe: median,
        min_sharpe: sharpes[0],
        max_sharpe: sharpes[n - 1],
        avg_vol: vols.iter().sum::<f64>() / vols.len() as f64,
    })
}

/// Drawdown medio e frazione di sedute passate sotto il picco storico (Time Underwater).
pub fn underwater_stats(eq: &[f64]) -> (f64, f64) {
    if eq.len() < 2 {
        return (0.0, 0.0);
    }
    let mut peak = eq[0].max(1e-12);
    let mut sum_dd = 0.0;
    let mut uw = 0usize;
    for &v in eq {
        if v >= peak {
            peak = v;
        } else {
            let dd = v / peak - 1.0;
            sum_dd += dd;
            uw += 1;
        }
    }
    (sum_dd / eq.len() as f64, uw as f64 / eq.len() as f64)
}

fn quantile_sorted(sorted: &[f64], q: f64) -> f64 {
    if sorted.is_empty() {
        return 0.0;
    }
    let pos = q.clamp(0.0, 1.0) * (sorted.len() - 1) as f64;
    let lo = pos.floor() as usize;
    let hi = (lo + 1).min(sorted.len() - 1);
    let frac = pos - lo as f64;
    sorted[lo] * (1.0 - frac) + sorted[hi] * frac
}

/// Calcola metriche relative al benchmark (Alpha, Beta, Correlazione, Information Ratio, Up/Down Capture).
pub fn vs_benchmark(eq: &[f64], bench: &[f64]) -> BenchmarkStats {
    let n = eq.len().min(bench.len());
    if n < 5 {
        return BenchmarkStats::default();
    }
    let rp = daily_returns(&eq[..n]);
    let rb = daily_returns(&bench[..n]);
    let m = rp.len() as f64;
    let mp = rp.iter().sum::<f64>() / m;
    let mb = rb.iter().sum::<f64>() / m;
    let mut cov = 0.0;
    let mut var_p = 0.0;
    let mut var_b = 0.0;
    let mut act = Vec::with_capacity(rp.len());
    let (mut up_p, mut up_b, mut dn_p, mut dn_b) = (1.0f64, 1.0f64, 1.0f64, 1.0f64);
    let (mut n_up, mut n_dn) = (0usize, 0usize);
    for (&p, &b) in rp.iter().zip(rb.iter()) {
        cov += (p - mp) * (b - mb);
        var_p += (p - mp).powi(2);
        var_b += (b - mb).powi(2);
        act.push(p - b);
        if b > 0.0 {
            up_p *= (1.0 + p).max(1e-6);
            up_b *= (1.0 + b).max(1e-6);
            n_up += 1;
        } else if b < 0.0 {
            dn_p *= (1.0 + p).max(1e-6);
            dn_b *= (1.0 + b).max(1e-6);
            n_dn += 1;
        }
    }
    let beta = if var_b > 1e-18 { cov / var_b } else { 0.0 };
    let corr = if var_p > 1e-18 && var_b > 1e-18 { cov / (var_p * var_b).sqrt() } else { 0.0 };
    let alpha_ann = (mp - beta * mb) * 252.0;
    let act_mean = act.iter().sum::<f64>() / m;
    let act_sd = (act.iter().map(|x| (x - act_mean).powi(2)).sum::<f64>() / (m - 1.0).max(1.0)).sqrt();
    let tracking_error = act_sd * 252f64.sqrt();
    let info_ratio = if tracking_error > 1e-12 { (act_mean * 252.0) / tracking_error } else { 0.0 };
    let up_capture = if n_up > 0 {
        let gp = up_p.powf(252.0 / n_up as f64) - 1.0;
        let gb = up_b.powf(252.0 / n_up as f64) - 1.0;
        if gb.abs() > 1e-9 { gp / gb } else { 0.0 }
    } else {
        0.0
    };
    let down_capture = if n_dn > 0 {
        let gp = dn_p.powf(252.0 / n_dn as f64) - 1.0;
        let gb = dn_b.powf(252.0 / n_dn as f64) - 1.0;
        if gb.abs() > 1e-9 { gp / gb } else { 0.0 }
    } else {
        0.0
    };
    BenchmarkStats { beta, alpha_ann, corr, tracking_error, info_ratio, up_capture, down_capture }
}

pub fn of_result(r: &BtResult, days: &[i64]) -> Metrics {
    let d = &days[r.t0..r.t0 + r.equity.len()];
    let mut m = from_equity(&r.equity, d);
    add_trades(&mut m, &r.trades);
    m.exposure = if r.exposure.is_empty() { 0.0 } else { r.exposure.iter().sum::<f64>() / r.exposure.len() as f64 };
    m
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn episodes_found() {
        let eq = [100.0, 110.0, 80.0, 115.0, 100.0, 120.0, 90.0];
        let e = drawdown_episodes(&eq, 0.10);
        assert_eq!(e.len(), 3);
        assert!((e[0].3 - (80.0 / 110.0 - 1.0)).abs() < 1e-12);
        assert_eq!(e[0].0, 1);
        assert_eq!(e[0].1, 2);
        assert_eq!(e[0].2, Some(3));
        assert!(e.iter().any(|x| x.2.is_none()));
    }

    #[test]
    fn mdd_simple() {
        let (d, _) = max_drawdown(&[100.0, 120.0, 90.0, 130.0]);
        assert!((d - (90.0 / 120.0 - 1.0)).abs() < 1e-12);
    }
    #[test]
    fn cagr_doubling() {
        let days: Vec<i64> = vec![0, 365 * 2 + 1];
        let m = from_equity(&[100.0, 200.0], &days);
        assert!((m.cagr - (2f64.powf(1.0 / ((731.0) / 365.25)) - 1.0)).abs() < 1e-9);
    }

    #[test]
    fn institutional_metrics_and_benchmark() {
        let eq = [100.0, 102.0, 101.0, 105.0, 103.0, 108.0, 110.0, 107.0, 112.0, 115.0];
        let bm = [100.0, 101.0, 99.0, 102.0, 100.0, 103.0, 104.0, 101.0, 105.0, 106.0];
        let days: Vec<i64> = (0..eq.len() as i64).collect();
        let m = from_equity(&eq, &days);
        assert!(m.ulcer_index > 0.0);
        assert!(m.omega > 1.0);
        assert!(m.var_95 < 0.0);
        assert!(m.cvar_95 <= m.var_95 + 1e-12);
        assert!(m.recovery_factor > 0.0);
        let bs = vs_benchmark(&eq, &bm);
        assert!(bs.corr > 0.8);
        assert!(bs.beta > 0.5);
        assert!(bs.alpha_ann > 0.0);
        assert!(bs.down_capture < 1.0);
        assert!(!m.monthly.is_empty());
        assert!(m.avg_dd < 0.0 && m.time_underwater_pct > 0.0 && m.time_underwater_pct < 1.0);
        assert!(m.psr > 0.5 && m.psr <= 1.0);
    }

    #[test]
    fn rolling_sharpe_consistent_uptrend() {
        let mut eq = Vec::with_capacity(400);
        let mut v = 100.0;
        for i in 0..400 {
            v *= 1.0 + if i % 3 == 0 { -0.002 } else { 0.004 };
            eq.push(v);
        }
        let rs = rolling_sharpe_stats(&eq, 100, 5).unwrap();
        assert!(rs.n_windows >= 50);
        assert!(rs.pct_pos_sharpe > 0.99);
        assert!(rs.median_sharpe > 1.0);
        assert!(rs.min_sharpe <= rs.median_sharpe && rs.median_sharpe <= rs.max_sharpe);
        assert!(rolling_sharpe_stats(&eq[..10], 100, 5).is_none());
    }
}

//! Metriche di performance (formule corrette rispetto ai bot originali:
//! Sortino con downside deviation attorno a 0, profit factor senza mismatch di unita',
//! CAGR su anni effettivi).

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
    /// Giorni di borsa medi per recuperare il drawdown massimo.
    pub max_dd_days: usize,
}

pub fn daily_returns(eq: &[f64]) -> Vec<f64> {
    eq.windows(2).map(|w| if w[0] > 0.0 { w[1] / w[0] - 1.0 } else { 0.0 }).collect()
}

pub fn max_drawdown(eq: &[f64]) -> (f64, usize) {
    let mut peak = f64::MIN;
    let mut mdd = 0.0;
    let mut peak_i = 0;
    let mut longest = 0;
    for (i, &v) in eq.iter().enumerate() {
        if v > peak {
            peak = v;
            peak_i = i;
        }
        let dd = v / peak - 1.0;
        if dd < mdd {
            mdd = dd;
        }
        longest = longest.max(i - peak_i);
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
        if eq[i] >= eq[peak_i] {
            if depth <= -min_dd {
                out.push((peak_i, trough_i, Some(i), depth));
            }
            peak_i = i;
            trough_i = i;
            depth = 0.0;
        } else {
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
    out.sort_by(|a, b| a.3.partial_cmp(&b.3).unwrap_or(std::cmp::Ordering::Equal));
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
    m.total_return = last / first - 1.0;
    m.cagr = if last > 0.0 { (last / first).powf(1.0 / m.years) - 1.0 } else { -1.0 };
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
    // rendimenti per anno solare
    let mut yearly: Vec<(i32, f64)> = Vec::new();
    let mut start_v = first;
    let mut cur_y = crate::engine::year_of(days[0]);
    for i in 1..eq.len() {
        let y = crate::engine::year_of(days[i]);
        if y != cur_y {
            yearly.push((cur_y, eq[i - 1] / start_v - 1.0));
            start_v = eq[i - 1];
            cur_y = y;
        }
    }
    yearly.push((cur_y, last / start_v - 1.0));
    m.worst_year = yearly.iter().map(|x| x.1).fold(f64::MAX, f64::min);
    m.best_year = yearly.iter().map(|x| x.1).fold(f64::MIN, f64::max);
    m.pct_pos_years = yearly.iter().filter(|x| x.1 > 0.0).count() as f64 / yearly.len() as f64;
    m.yearly = yearly;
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
}

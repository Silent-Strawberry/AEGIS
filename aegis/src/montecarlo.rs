//! Monte Carlo con "stationary block bootstrap" dei rendimenti giornalieri della strategia.
//! A differenza di aegis-trader (bootstrap i.i.d. di P&L a capitale fisso) i blocchi
//! preservano autocorrelazione e cluster di volatilita' (crisi), quindi i drawdown
//! simulati sono realistici.

use rand::rngs::StdRng;
use rand::{Rng, SeedableRng};
use rayon::prelude::*;

#[derive(Debug, Clone)]
pub struct McStats {
    pub ret_pct: [f64; 5], // P5 P25 P50 P75 P95 del rendimento totale
    pub cagr_median: f64,
    pub prob_loss: f64,
    pub prob_double: f64,
    pub dd_median: f64,
    pub dd_p95: f64,
    pub prob_dd_20: f64,
    pub prob_dd_35: f64,
}

fn pct(v: &[f64], q: f64) -> f64 {
    if v.is_empty() {
        return f64::NAN;
    }
    let i = ((v.len() - 1) as f64 * q).round() as usize;
    v[i]
}

pub fn simulate(rets: &[f64], days: usize, paths: usize, mean_block: usize, seed: u64) -> McStats {
    // rendimenti non validi (es. benchmark senza dati) esclusi; nessun dato -> statistiche NaN
    let rets: Vec<f64> = rets.iter().copied().filter(|x| x.is_finite()).collect();
    let rets = &rets[..];
    let n = rets.len();
    if n == 0 || paths == 0 {
        let nan = f64::NAN;
        return McStats { ret_pct: [nan; 5], cagr_median: nan, prob_loss: nan, prob_double: nan, dd_median: nan, dd_p95: nan, prob_dd_20: nan, prob_dd_35: nan };
    }
    let p_new = 1.0 / mean_block.max(1) as f64;
    let res: Vec<(f64, f64)> = (0..paths)
        .into_par_iter()
        .map(|k| {
            let mut rng = StdRng::seed_from_u64(seed.wrapping_add((k as u64).wrapping_mul(0x9E3779B97F4A7C15)));
            let mut eq = 1.0f64;
            let mut peak = 1.0f64;
            let mut mdd = 0.0f64;
            let mut i = rng.gen_range(0..n);
            for _ in 0..days {
                if rng.gen::<f64>() < p_new {
                    i = rng.gen_range(0..n);
                } else {
                    i = (i + 1) % n;
                }
                eq *= 1.0 + rets[i];
                peak = peak.max(eq);
                mdd = mdd.min(eq / peak - 1.0);
            }
            (eq - 1.0, mdd)
        })
        .collect();
    let mut r: Vec<f64> = res.iter().map(|x| x.0).collect();
    let mut d: Vec<f64> = res.iter().map(|x| x.1).collect();
    r.sort_by(|a, b| a.partial_cmp(b).unwrap());
    d.sort_by(|a, b| a.partial_cmp(b).unwrap());
    let years = days as f64 / 252.0;
    let med = pct(&r, 0.5);
    McStats {
        ret_pct: [pct(&r, 0.05), pct(&r, 0.25), med, pct(&r, 0.75), pct(&r, 0.95)],
        cagr_median: (1.0 + med).max(0.0).powf(1.0 / years) - 1.0,
        prob_loss: r.iter().filter(|x| **x < 0.0).count() as f64 / paths as f64,
        prob_double: r.iter().filter(|x| **x >= 1.0).count() as f64 / paths as f64,
        dd_median: pct(&d, 0.5),
        dd_p95: pct(&d, 0.05),
        prob_dd_20: d.iter().filter(|x| **x <= -0.20).count() as f64 / paths as f64,
        prob_dd_35: d.iter().filter(|x| **x <= -0.35).count() as f64 / paths as f64,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn constant_returns() {
        let r = vec![0.001; 500];
        let s = simulate(&r, 252, 200, 20, 1);
        let exp = 1.001f64.powi(252) - 1.0;
        assert!((s.ret_pct[2] - exp).abs() < 1e-9);
        assert_eq!(s.prob_loss, 0.0);
        assert_eq!(s.dd_median, 0.0);
    }
}

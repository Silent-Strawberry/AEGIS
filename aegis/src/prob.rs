//! Strumenti di probabilita': normale, inversa, modello lognormale e probabilita' di barriera.

/// Funzione di ripartizione normale standard (errore < 1.5e-7).
pub fn norm_cdf(x: f64) -> f64 {
    let t = 1.0 / (1.0 + 0.3275911 * x.abs() / std::f64::consts::SQRT_2);
    let y = 1.0
        - (((((1.061405429 * t - 1.453152027) * t) + 1.421413741) * t - 0.284496736) * t + 0.254829592)
            * t
            * (-(x * x) / 2.0).exp();
    if x >= 0.0 { 0.5 * (1.0 + y) } else { 0.5 * (1.0 - y) }
}

/// Inversa della normale standard (algoritmo di Acklam, errore relativo ~1e-9).
pub fn norm_inv(p: f64) -> f64 {
    let p = p.clamp(1e-12, 1.0 - 1e-12);
    let a = [-3.969683028665376e+01, 2.209460984245205e+02, -2.759285104469687e+02, 1.383577518672690e+02, -3.066479806614716e+01, 2.506628277459239e+00];
    let b = [-5.447609879822406e+01, 1.615858368580409e+02, -1.556989798598866e+02, 6.680131188771972e+01, -1.328068155288572e+01];
    let c = [-7.784894002430293e-03, -3.223964580411365e-01, -2.400758277161838e+00, -2.549732539343734e+00, 4.374664141464968e+00, 2.938163982698783e+00];
    let d = [7.784695709041462e-03, 3.224671290700398e-01, 2.445134137142996e+00, 3.754408661907416e+00];
    let pl = 0.02425;
    if p < pl {
        let q = (-2.0 * p.ln()).sqrt();
        (((((c[0] * q + c[1]) * q + c[2]) * q + c[3]) * q + c[4]) * q + c[5]) / ((((d[0] * q + d[1]) * q + d[2]) * q + d[3]) * q + 1.0)
    } else if p <= 1.0 - pl {
        let q = p - 0.5;
        let r = q * q;
        (((((a[0] * r + a[1]) * r + a[2]) * r + a[3]) * r + a[4]) * r + a[5]) * q
            / (((((b[0] * r + b[1]) * r + b[2]) * r + b[3]) * r + b[4]) * r + 1.0)
    } else {
        let q = (-2.0 * (1.0 - p).ln()).sqrt();
        -(((((c[0] * q + c[1]) * q + c[2]) * q + c[3]) * q + c[4]) * q + c[5]) / ((((d[0] * q + d[1]) * q + d[2]) * q + d[3]) * q + 1.0)
    }
}

/// Drift annuo dei log-prezzi (nu) implicito in P(rendimento a H giorni > 0) = p.
pub fn implied_log_drift(p: f64, sigma: f64, h_days: usize) -> f64 {
    if h_days == 0 || !sigma.is_finite() || !p.is_finite() {
        return 0.0;
    }
    let t = h_days as f64 / 252.0;
    (sigma * norm_inv(p) / t.sqrt()).clamp(-1.0, 1.0)
}

/// P(S_T > K) con log-drift nu e volatilita' sigma (annui).
pub fn prob_above(s0: f64, k: f64, nu: f64, sigma: f64, days: f64) -> f64 {
    if !(s0.is_finite() && k.is_finite() && s0 > 0.0 && k > 0.0) {
        return 0.0;
    }
    let t = days / 252.0;
    if sigma <= 0.0 || t <= 0.0 || !sigma.is_finite() || !t.is_finite() {
        return if s0 > k { 1.0 } else { 0.0 };
    }
    norm_cdf(((s0 / k).ln() + nu * t) / (sigma * t.sqrt()))
}

/// Quantile del prezzo a `days` giorni.
pub fn price_quantile(s0: f64, nu: f64, sigma: f64, days: f64, q: f64) -> f64 {
    if !(s0.is_finite() && s0 > 0.0 && days.is_finite() && days >= 0.0) {
        return f64::NAN;
    }
    let t = days / 252.0;
    s0 * (nu * t + sigma.max(0.0) * t.sqrt() * norm_inv(q)).exp()
}

/// Probabilita' che il prezzo tocchi prima +up (frazione) che -down (frazione).
/// Moto browniano con drift sui log-prezzi, barriere ln(1+up) e -ln(1-down).
pub fn prob_up_first(up: f64, down: f64, nu: f64, sigma: f64) -> f64 {
    if !(up.is_finite() && down.is_finite() && up > 0.0 && down > 0.0) {
        return 0.5;
    }
    let a = (1.0 + up).ln();
    let b = -(1.0 - down.min(0.999)).ln();
    if sigma <= 0.0 {
        return if nu > 0.0 { 1.0 } else { 0.0 };
    }
    let th = 2.0 * nu / (sigma * sigma);
    if (th * (a + b)).abs() < 1e-8 {
        return b / (a + b);
    }
    // P = (e^{th b} - 1) / (e^{th b} - e^{-th a}), calcolato in modo stabile
    let x = th * b;
    let y = -th * a;
    let num = x.exp_m1();
    let den = x.exp() - y.exp();
    if !num.is_finite() || !den.is_finite() || den == 0.0 {
        return if nu > 0.0 { 1.0 } else { 0.0 };
    }
    (num / den).clamp(0.0, 1.0)
}

/// Volatilita' EWMA (RiskMetrics, lambda 0.94) annualizzata.
pub fn ewma_vol(closes: &[f64], lambda: f64) -> f64 {
    if closes.len() < 30 {
        return f64::NAN;
    }
    let r: Vec<f64> = closes.windows(2).map(|w| (w[1] / w[0]).ln()).collect();
    let mut v = r[..20].iter().map(|x| x * x).sum::<f64>() / 20.0;
    for x in &r[20..] {
        v = lambda * v + (1.0 - lambda) * x * x;
    }
    (v * 252.0).sqrt()
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn cdf_inv_roundtrip() {
        for p in [0.01, 0.1, 0.3, 0.5, 0.7, 0.95, 0.999] {
            assert!((norm_cdf(norm_inv(p)) - p).abs() < 2e-6, "p={p}");
        }
        assert!((norm_cdf(1.96) - 0.975).abs() < 1e-4);
    }
    #[test]
    fn barrier_symmetric_zero_drift() {
        let p = prob_up_first(0.1, 0.1, 0.0, 0.3);
        // barriere log asimmetriche: ln(1.1)=0.0953 vs -ln(0.9)=0.1054
        assert!((p - 0.1054 / (0.0953 + 0.1054)).abs() < 1e-3);
        assert!(prob_up_first(0.1, 0.1, 0.5, 0.2) > 0.7);
        assert!(prob_up_first(0.1, 0.1, -0.5, 0.2) < 0.3);
    }
    #[test]
    fn implied_drift_consistent() {
        let nu = implied_log_drift(0.6, 0.25, 21);
        let p = prob_above(100.0, 100.0, nu, 0.25, 21.0);
        assert!((p - 0.6).abs() < 1e-4);
    }
}

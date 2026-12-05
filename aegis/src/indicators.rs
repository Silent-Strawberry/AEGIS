//! Indicatori tecnici. Regola d'oro: il valore all'indice i usa SOLO dati <= i
//! (nessun look-ahead). I valori non ancora disponibili (warm-up) sono NaN.

#![allow(dead_code)] // libreria completa di indicatori, non tutti usati dalla strategia attuale

use crate::data::Candle;

pub fn sma(x: &[f64], n: usize) -> Vec<f64> {
    let mut out = vec![f64::NAN; x.len()];
    if n == 0 {
        return out;
    }
    let mut sum = 0.0;
    let mut bad = 0usize;
    for i in 0..x.len() {
        if x[i].is_finite() {
            sum += x[i];
        } else {
            bad += 1;
        }
        if i >= n {
            if x[i - n].is_finite() {
                sum -= x[i - n];
            } else {
                bad = bad.saturating_sub(1);
            }
        }
        if i + 1 >= n && bad == 0 {
            out[i] = sum / n as f64;
        }
    }
    out
}

/// EMA con seme = SMA dei primi n valori (come la maggior parte delle piattaforme).
pub fn ema(x: &[f64], n: usize) -> Vec<f64> {
    let mut out = vec![f64::NAN; x.len()];
    if n == 0 || x.len() < n {
        return out;
    }
    let k = 2.0 / (n as f64 + 1.0);
    let seed: f64 = x[..n].iter().sum::<f64>() / n as f64;
    out[n - 1] = seed;
    let mut prev = seed;
    for i in n..x.len() {
        prev = x[i] * k + prev * (1.0 - k);
        out[i] = prev;
    }
    out
}

/// Smoothing di Wilder (RMA) su una serie che puo' iniziare con NaN.
fn wilder(x: &[f64], n: usize) -> Vec<f64> {
    let mut out = vec![f64::NAN; x.len()];
    let start = match x.iter().position(|v| v.is_finite()) {
        Some(s) => s,
        None => return out,
    };
    if x.len() < start + n {
        return out;
    }
    let seed: f64 = x[start..start + n].iter().sum::<f64>() / n as f64;
    out[start + n - 1] = seed;
    let mut prev = seed;
    for i in start + n..x.len() {
        prev = (prev * (n as f64 - 1.0) + x[i]) / n as f64;
        out[i] = prev;
    }
    out
}

pub fn rsi(close: &[f64], n: usize) -> Vec<f64> {
    let len = close.len();
    let mut gain = vec![f64::NAN; len];
    let mut loss = vec![f64::NAN; len];
    for i in 1..len {
        let d = close[i] - close[i - 1];
        gain[i] = d.max(0.0);
        loss[i] = (-d).max(0.0);
    }
    let ag = wilder(&gain, n);
    let al = wilder(&loss, n);
    (0..len)
        .map(|i| {
            if !ag[i].is_finite() {
                f64::NAN
            } else if al[i] <= 1e-12 {
                if ag[i] <= 1e-12 { 50.0 } else { 100.0 }
            } else {
                100.0 - 100.0 / (1.0 + ag[i] / al[i])
            }
        })
        .collect()
}

pub fn true_range(c: &[Candle]) -> Vec<f64> {
    (0..c.len())
        .map(|i| {
            if i == 0 {
                c[0].high - c[0].low
            } else {
                let pc = c[i - 1].close;
                (c[i].high - c[i].low).max((c[i].high - pc).abs()).max((c[i].low - pc).abs())
            }
        })
        .collect()
}

pub fn atr(c: &[Candle], n: usize) -> Vec<f64> {
    wilder(&true_range(c), n)
}

/// ADX di Wilder: forza del trend (0-100), indipendente dalla direzione.
pub fn adx(c: &[Candle], n: usize) -> Vec<f64> {
    let len = c.len();
    let mut pdm = vec![f64::NAN; len];
    let mut mdm = vec![f64::NAN; len];
    let mut tr = vec![f64::NAN; len];
    let trv = true_range(c);
    for i in 1..len {
        let up = c[i].high - c[i - 1].high;
        let dn = c[i - 1].low - c[i].low;
        pdm[i] = if up > dn && up > 0.0 { up } else { 0.0 };
        mdm[i] = if dn > up && dn > 0.0 { dn } else { 0.0 };
        tr[i] = trv[i];
    }
    let s_tr = wilder(&tr, n);
    let s_p = wilder(&pdm, n);
    let s_m = wilder(&mdm, n);
    let dx: Vec<f64> = (0..len)
        .map(|i| {
            if !s_tr[i].is_finite() || s_tr[i] <= 0.0 {
                return f64::NAN;
            }
            let pdi = 100.0 * s_p[i] / s_tr[i];
            let mdi = 100.0 * s_m[i] / s_tr[i];
            let s = pdi + mdi;
            if s <= 0.0 { 0.0 } else { 100.0 * (pdi - mdi).abs() / s }
        })
        .collect();
    wilder(&dx, n)
}

/// Rendimento logaritmico a 1 periodo.
pub fn log_returns(close: &[f64]) -> Vec<f64> {
    let mut r = vec![f64::NAN; close.len()];
    for i in 1..close.len() {
        r[i] = (close[i] / close[i - 1]).ln();
    }
    r
}

/// Rate of change su n periodi (frazione, 0.05 = +5%).
pub fn roc(close: &[f64], n: usize) -> Vec<f64> {
    (0..close.len()).map(|i| if i >= n { close[i] / close[i - n] - 1.0 } else { f64::NAN }).collect()
}

/// Volatilita' realizzata annualizzata (dev. std dei log-rendimenti su n giorni * sqrt(252)).
pub fn realized_vol(close: &[f64], n: usize) -> Vec<f64> {
    let r = log_returns(close);
    let mut out = vec![f64::NAN; close.len()];
    for i in n..close.len() {
        let w = &r[i + 1 - n..=i];
        let m = w.iter().sum::<f64>() / n as f64;
        let v = w.iter().map(|x| (x - m).powi(2)).sum::<f64>() / (n as f64 - 1.0).max(1.0);
        out[i] = v.sqrt() * 252f64.sqrt();
    }
    out
}

/// Z-score del prezzo rispetto alla sua media mobile (in deviazioni standard).
pub fn zscore(close: &[f64], n: usize) -> Vec<f64> {
    let m = sma(close, n);
    let mut out = vec![f64::NAN; close.len()];
    for i in 0..close.len() {
        if i + 1 < n || !m[i].is_finite() {
            continue;
        }
        let w = &close[i + 1 - n..=i];
        let v = w.iter().map(|x| (x - m[i]).powi(2)).sum::<f64>() / n as f64;
        let sd = v.sqrt();
        out[i] = if sd > 0.0 { (close[i] - m[i]) / sd } else { 0.0 };
    }
    out
}

/// Massimo dei massimi degli ultimi n giorni ESCLUSO oggi (canale di Donchian per breakout).
pub fn donchian_high_prev(c: &[Candle], n: usize) -> Vec<f64> {
    let mut out = vec![f64::NAN; c.len()];
    for i in n..c.len() {
        out[i] = c[i - n..i].iter().map(|x| x.high).fold(f64::MIN, f64::max);
    }
    out
}

pub fn donchian_low_prev(c: &[Candle], n: usize) -> Vec<f64> {
    let mut out = vec![f64::NAN; c.len()];
    for i in n..c.len() {
        out[i] = c[i - n..i].iter().map(|x| x.low).fold(f64::MAX, f64::min);
    }
    out
}

/// MACD istogramma normalizzato sul prezzo (MACD - signal) / close.
pub fn macd_hist_norm(close: &[f64], fast: usize, slow: usize, sig: usize) -> Vec<f64> {
    let ef = ema(close, fast);
    let es = ema(close, slow);
    let line: Vec<f64> = (0..close.len()).map(|i| ef[i] - es[i]).collect();
    let start = line.iter().position(|v| v.is_finite()).unwrap_or(close.len());
    let mut signal = vec![f64::NAN; close.len()];
    if start < close.len() {
        let s = ema(&line[start..], sig);
        signal[start..].copy_from_slice(&s);
    }
    (0..close.len()).map(|i| (line[i] - signal[i]) / close[i]).collect()
}

/// Efficiency ratio di Kaufman: |variazione netta| / somma |variazioni| (0 = rumore, 1 = trend puro).
pub fn efficiency_ratio(close: &[f64], n: usize) -> Vec<f64> {
    let mut out = vec![f64::NAN; close.len()];
    for i in n..close.len() {
        let net = (close[i] - close[i - n]).abs();
        let path: f64 = (i - n + 1..=i).map(|k| (close[k] - close[k - 1]).abs()).sum();
        out[i] = if path > 0.0 { net / path } else { 0.0 };
    }
    out
}

/// Massimo drawdown corrente rispetto al massimo degli ultimi n giorni (frazione negativa o 0).
pub fn drawdown_from_high(close: &[f64], n: usize) -> Vec<f64> {
    let mut out = vec![f64::NAN; close.len()];
    for i in 0..close.len() {
        let s = i.saturating_sub(n - 1);
        let hi = close[s..=i].iter().cloned().fold(f64::MIN, f64::max);
        out[i] = close[i] / hi - 1.0;
    }
    out
}

/// R^2 della regressione lineare di ln(prezzo) sul tempo negli ultimi n giorni, con il segno
/// della pendenza: +1 = trend rialzista perfettamente regolare, -1 = ribassista regolare.
pub fn signed_r2_log(close: &[f64], n: usize) -> Vec<f64> {
    let mut out = vec![f64::NAN; close.len()];
    if n < 3 {
        return out;
    }
    let nf = n as f64;
    let sx = nf * (nf - 1.0) / 2.0;
    let sxx = (nf - 1.0) * nf * (2.0 * nf - 1.0) / 6.0;
    let ly: Vec<f64> = close.iter().map(|c| c.ln()).collect();
    for i in n - 1..close.len() {
        let w = &ly[i + 1 - n..=i];
        let (mut sy, mut sxy, mut syy) = (0.0, 0.0, 0.0);
        for (k, y) in w.iter().enumerate() {
            sy += y;
            sxy += k as f64 * y;
            syy += y * y;
        }
        let cov = sxy - sx * sy / nf;
        let vx = sxx - sx * sx / nf;
        let vy = syy - sy * sy / nf;
        out[i] = if vx > 0.0 && vy > 1e-18 { (cov * cov / (vx * vy)) * cov.signum() } else { 0.0 };
    }
    out
}

/// Volume relativo: volume / media del volume degli ultimi n giorni (escluso oggi).
pub fn relative_volume(c: &[Candle], n: usize) -> Vec<f64> {
    let mut out = vec![f64::NAN; c.len()];
    for i in n..c.len() {
        let avg = c[i - n..i].iter().map(|x| x.volume).sum::<f64>() / n as f64;
        out[i] = if avg > 0.0 { c[i].volume / avg } else { 1.0 };
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sma_basic() {
        let v = sma(&[1.0, 2.0, 3.0, 4.0], 2);
        assert!(v[0].is_nan());
        assert_eq!(v[1], 1.5);
        assert_eq!(v[3], 3.5);
    }

    #[test]
    fn rsi_bounds() {
        let up: Vec<f64> = (1..60).map(|x| x as f64).collect();
        let r = rsi(&up, 14);
        assert!((r[58] - 100.0).abs() < 1e-9);
        let zig: Vec<f64> = (0..60).map(|i| if i % 2 == 0 { 10.0 } else { 11.0 }).collect();
        let r2 = rsi(&zig, 14);
        assert!(r2[59] > 40.0 && r2[59] < 60.0);
    }

    #[test]
    fn ema_seed_is_sma() {
        let x = [2.0, 4.0, 6.0, 8.0];
        let e = ema(&x, 3);
        assert!((e[2] - 4.0).abs() < 1e-12);
        assert!((e[3] - (8.0 * 0.5 + 4.0 * 0.5)).abs() < 1e-12);
    }

    #[test]
    fn donchian_excludes_today() {
        let c: Vec<Candle> = (0..5)
            .map(|i| Candle { day: i, open: 1.0, high: (i + 1) as f64, low: 0.5, close: 1.0, volume: 1.0, div: 0.0, adj: 1.0 })
            .collect();
        let d = donchian_high_prev(&c, 3);
        assert_eq!(d[4], 4.0); // massimi di 1,2,3 -> 4.0 (indice 3), non 5.0 di oggi
    }
}

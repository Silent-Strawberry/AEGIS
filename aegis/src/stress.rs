//! Verifiche automatiche su mercati sintetici:
//! 1. assenza di look-ahead (troncando il futuro le decisioni passate non cambiano)
//! 2. rumore puro: nessun vantaggio "magico" (se ci fosse, sarebbe un bug)
//! 3. mercato con momentum persistente: il bot deve trovarlo e sfruttarlo
//! 4. invarianti contabili (liquidita' >= 0, equity finita, esposizione <= 100%)

use crate::config::{Params, Settings, Universe};
use crate::data::{Candle, Series};
use crate::engine::Sim;
use crate::metrics;
use crate::model;
use crate::panel;
use rand::rngs::StdRng;
use rand::{Rng, SeedableRng};

fn gauss(rng: &mut StdRng) -> f64 {
    // Box-Muller
    let u1: f64 = rng.gen_range(1e-12..1.0);
    let u2: f64 = rng.gen::<f64>();
    (-2.0 * u1.ln()).sqrt() * (2.0 * std::f64::consts::PI * u2).cos()
}

/// Mercato sintetico: fattore di mercato con regimi (calmo/crisi) + titoli con beta,
/// rumore idiosincratico e (opzionale) drift latente persistente = momentum sfruttabile.
pub fn synth(n: usize, days: usize, seed: u64, momentum: f64) -> Vec<Series> {
    synth_ex(n, days, seed, momentum, None)
}

/// Come `synth`, con un crollo forzato opzionale: (inizio, durata) in sedute.
pub fn synth_ex(n: usize, days: usize, seed: u64, momentum: f64, crash: Option<(usize, usize)>) -> Vec<Series> {
    let mut rng = StdRng::seed_from_u64(seed);
    let mut crisis = false;
    let mut mkt = vec![0.0; days];
    for d in 0..days {
        if let Some((a, l)) = crash {
            if d >= a && d < a + l {
                // crollo: circa -60% annualizzato con volatilita' da crisi
                mkt[d] = -0.9 / 252.0 + 0.45 / 252f64.sqrt() * gauss(&mut rng);
                continue;
            }
        }
        if crisis {
            if rng.gen::<f64>() < 1.0 / 60.0 {
                crisis = false;
            }
        } else if rng.gen::<f64>() < 1.0 / 900.0 {
            crisis = true;
        }
        let (mu, sg) = if crisis { (-0.35, 0.40) } else { (0.09, 0.13) };
        mkt[d] = mu / 252.0 + sg / 252f64.sqrt() * gauss(&mut rng);
    }
    let mut out = Vec::new();
    let start_day = 9_000i64;
    let mk = |closes: &[f64], rng: &mut StdRng, sym: String| -> Series {
        let mut cs = Vec::with_capacity(closes.len());
        for (i, &c) in closes.iter().enumerate() {
            let prev = if i == 0 { c } else { closes[i - 1] };
            let open = prev * (1.0 + 0.003 * gauss(rng));
            let hi = c.max(open) * (1.0 + 0.006 * gauss(rng).abs());
            let lo = c.min(open) * (1.0 - 0.006 * gauss(rng).abs());
            cs.push(Candle { day: start_day + i as i64, open, high: hi, low: lo, close: c, volume: 1e6 * (1.0 + 0.3 * gauss(rng).abs()), div: 0.0, adj: 1.0 });
        }
        Series { symbol: sym, candles: cs, ..Default::default() }
    };
    let mut idx = vec![100.0; days];
    for d in 1..days {
        idx[d] = idx[d - 1] * mkt[d].exp();
    }
    let s = mk(&idx, &mut rng, "SPY".into());
    out.push(s);
    for i in 0..n {
        let beta = rng.gen_range(0.5..1.5);
        let iv = rng.gen_range(0.15..0.45);
        let mut lat = 0.0f64;
        let phi: f64 = 0.997;
        let mut px = vec![50.0; days];
        for d in 1..days {
            lat = phi * lat + (1.0 - phi * phi).sqrt() * momentum * gauss(&mut rng);
            let r = beta * mkt[d] + lat / 252.0 + iv / 252f64.sqrt() * gauss(&mut rng) - 0.5 * (iv * iv) / 252.0;
            px[d] = px[d - 1] * r.exp();
        }
        let s = mk(&px, &mut rng, format!("S{:02}", i));
        out.push(s);
    }
    out
}

fn synth_settings(n: usize) -> Settings {
    let mut st = Settings::default();
    let mut syms: Vec<String> = (0..n).map(|i| format!("S{:02}", i)).collect();
    syms.push("SPY".into());
    st.universe = Universe { symbols: syms, etf: vec!["SPY".into()], safe_haven: vec![], benchmark: "SPY".into(), vix: String::new(), currencies: Default::default(), sectors: vec![], blacklist: vec![] };
    st
}

fn build(series: &[Series], st: &Settings) -> panel::Panel {
    let mut pn = panel::build(series, st).expect("panel");
    model::train(&mut pn, st.model_horizon, st.model_lr, st.model_l2);
    pn
}

pub struct Check {
    pub name: String,
    pub ok: bool,
    pub detail: String,
}

/// Parametri con TUTTE le funzioni avanzate attive (per verificare che non introducano bug).
pub fn all_features_on(base: &Params) -> Params {
    let mut p = base.clone();
    p.min_confirm = 4;
    p.conv_k = 1.0;
    p.cat_stop = 0.25;
    p.lock_trigger = 0.3;
    p.lock_trail = 0.2;
    p.dd_daily = true;
    p.dd_brake = 0.15;
    p.pyr_trigger = 0.15;
    p.pyr_boost = 0.8;
    p.eq_curve_ma = 100;
    p.eq_curve_cut = 0.5;
    p.fast_entry = true;
    p.fast_breakout = 20;
    p.fast_relvol = 1.0;
    p.fast_w = 0.15;
    p.fast_max = 3;
    p.cluster_corr = 0.5;
    p.atr_stop_mult = 4.0;
    p.core_weight = 0.2;
    p.safe_haven = true;
    p.rel_lookback = 126;
    p.w_high = 0.4;
    p.w_ind = 0.5;
    p.rel_core = 0.6;
    p.hrp_blend = 0.5;
    p.stop_cooldown_days = 10;
    p.stoploss_guard_n = 2;
    p.min_dollar_vol = 1000.0;
    p.max_ext_sma200 = 0.60;
    p.breakeven_trigger = 0.08;
    p.vol_spike_cut = 1.8;
    p
}

pub fn run_all(params: &Params, ens: &[Params]) -> Vec<Check> {
    let mut out = Vec::new();
    let n = 30;
    let days = 3500;
    let st = {
        let mut s = synth_settings(n);
        s.params = params.clone();
        s
    };

    // 1. look-ahead
    {
        let full = synth(n, days, 42, 0.25);
        let cut = 2600;
        let trunc: Vec<Series> = full
            .iter()
            .map(|s| Series { symbol: s.symbol.clone(), candles: s.candles[..cut].to_vec(), ..Default::default() })
            .collect();
        let pf = build(&full, &st);
        let pt = build(&trunc, &st);
        let t0 = 400;
        let rf = Sim { pn: &pf, p: &st.params, ens, excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax }.run(t0, cut, st.capital);
        let rt = Sim { pn: &pt, p: &st.params, ens, excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax }.run(t0, cut, st.capital);
        let mut maxdiff = 0.0f64;
        for i in 0..rt.equity.len() {
            maxdiff = maxdiff.max((rf.equity[i] - rt.equity[i]).abs());
        }
        let prob_diff = (0..pt.n_sym())
            .flat_map(|s| (0..cut).map(move |t| (s, t)))
            .map(|(s, t)| (pf.p_abs[s][t] - pt.p_abs[s][t]).abs())
            .fold(0.0, f64::max);
        out.push(Check {
            name: "Nessun look-ahead (futuro troncato = stesse decisioni)".into(),
            ok: maxdiff < 1e-6 && prob_diff < 1e-12,
            detail: format!("differenza massima equity {:.2e}, probabilita' {:.2e}", maxdiff, prob_diff),
        });
    }

    // 1b. tutte le funzioni avanzate attive: look-ahead + invarianti + uso effettivo delle funzioni
    {
        let pa = all_features_on(params);
        let mut st2 = st.clone();
        st2.params = pa.clone();
        let full = synth(n, days, 77, 0.3);
        let cut = 2600;
        let trunc: Vec<Series> = full.iter().map(|s| Series { symbol: s.symbol.clone(), candles: s.candles[..cut].to_vec(), ..Default::default() }).collect();
        let pf = build(&full, &st2);
        let pt = build(&trunc, &st2);
        let rf = Sim { pn: &pf, p: &pa, ens: &[], excl: &[], liquidate: false, costs: &st2.costs, tax: &st2.tax }.run(400, cut, st2.capital);
        let rt = Sim { pn: &pt, p: &pa, ens: &[], excl: &[], liquidate: false, costs: &st2.costs, tax: &st2.tax }.run(400, cut, st2.capital);
        let maxdiff = (0..rt.equity.len()).map(|i| (rf.equity[i] - rt.equity[i]).abs()).fold(0.0, f64::max);
        let fast = rf.trades.iter().filter(|x| x.buy && x.reason == crate::engine::Reason::Fast).count();
        let stops = rf.trades.iter().filter(|x| !x.buy && x.reason == crate::engine::Reason::Stop).count();
        let inv = rf.final_cash >= -1e-6 && rf.equity.iter().all(|x| x.is_finite() && *x > 0.0) && rf.exposure.iter().all(|x| *x <= 1.0 + 1e-6);
        out.push(Check {
            name: "Tutte le funzioni avanzate attive: niente look-ahead, invarianti ok".into(),
            ok: maxdiff < 1e-6 && inv && fast > 0 && stops > 0,
            detail: format!("diff equity {:.1e}, entrate rapide {}, uscite da stop {}, invarianti {}", maxdiff, fast, stops, if inv { "ok" } else { "VIOLATI" }),
        });
    }

    // 1c. crollo forzato: le protezioni devono ridurre il drawdown
    {
        let mut prot = params.clone();
        prot.use_regime = true;
        prot.regime_trigger = true;
        prot.exp_risk_off = prot.exp_risk_off.min(0.3);
        prot.exp_crisis = 0.0;
        prot.dd_daily = true;
        prot.dd_brake = 0.12;
        prot.cat_stop = 0.25;
        let mut naked = params.clone();
        naked.use_regime = false;
        naked.dd_brake = 0.0;
        naked.cat_stop = 0.0;
        naked.atr_stop_mult = 0.0;
        naked.lock_trigger = 0.0;
        naked.target_vol = 0.0;
        naked.eq_curve_ma = 0;
        let mut dd_p = Vec::new();
        let mut dd_n = Vec::new();
        for seed in 0..4u64 {
            let ser = synth_ex(n, days, 500 + seed, 0.2, Some((2000, 200)));
            let pn = build(&ser, &st);
            let rp = Sim { pn: &pn, p: &prot, ens: &[], excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax }.run(1500, 2600, st.capital);
            let rn = Sim { pn: &pn, p: &naked, ens: &[], excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax }.run(1500, 2600, st.capital);
            dd_p.push(crate::metrics::max_drawdown(&rp.equity).0);
            dd_n.push(crate::metrics::max_drawdown(&rn.equity).0);
        }
        let mp = dd_p.iter().sum::<f64>() / dd_p.len() as f64;
        let mn = dd_n.iter().sum::<f64>() / dd_n.len() as f64;
        out.push(Check {
            name: "Crollo di mercato: le protezioni riducono il drawdown".into(),
            ok: mp > mn + 0.10,
            detail: format!("drawdown medio con protezioni {:.1}% vs senza {:.1}%", mp * 100.0, mn * 100.0),
        });
    }

    // 2 + 4. rumore puro su piu' seed
    {
        let mut excess = Vec::new();
        let mut inv_ok = true;
        for seed in 0..8u64 {
            let ser = synth(n, days, 1000 + seed, 0.0);
            let pn = build(&ser, &st);
            let r = Sim { pn: &pn, p: &st.params, ens, excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax }.run(400, days, st.capital);
            let ms = metrics::of_result(&r, &pn.days);
            let mb = metrics::from_equity(&r.bench, &pn.days[400..days]);
            excess.push(ms.cagr - mb.cagr);
            if r.final_cash < -1e-6 || r.equity.iter().any(|x| !x.is_finite() || *x <= 0.0) || r.exposure.iter().any(|x| *x > 1.0 + 1e-6) {
                inv_ok = false;
            }
        }
        let m = excess.iter().sum::<f64>() / excess.len() as f64;
        out.push(Check {
            name: "Rumore puro: nessun vantaggio fittizio".into(),
            ok: m < 0.03,
            detail: format!("extra-rendimento medio vs indice su 8 mercati casuali: {:+.2}%/anno (atteso <= ~0)", m * 100.0),
        });
        out.push(Check {
            name: "Invarianti contabili (cassa >= 0, equity finita, esposizione <= 100%)".into(),
            ok: inv_ok,
            detail: if inv_ok { "rispettati".into() } else { "VIOLATI".into() },
        });
    }

    // 3. momentum reale: il bot deve sfruttarlo
    {
        let mut excess = Vec::new();
        let mut aucs = Vec::new();
        for seed in 0..6u64 {
            let ser = synth(n, days, 2000 + seed, 0.35);
            let mut pn = panel::build(&ser, &st).unwrap();
            let rep = model::train(&mut pn, st.model_horizon, st.model_lr, st.model_l2);
            aucs.push(rep.auc_rel);
            let r = Sim { pn: &pn, p: &st.params, ens, excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax }.run(400, days, st.capital);
            // confronto con equal-weight di tutti i titoli (buy & hold)
            let ew_ret: f64 = (0..pn.n_sym())
                .filter(|&s| pn.tradable[s] && pn.syms[s] != "SPY")
                .map(|s| pn.last[s][days - 1] / pn.last[s][400] - 1.0)
                .sum::<f64>()
                / n as f64;
            let yrs = (days - 400) as f64 / 252.0;
            let ew_cagr = (1.0 + ew_ret).powf(1.0 / yrs) - 1.0;
            // stessa annualizzazione del confronto (i giorni sintetici sono consecutivi, quindi
            // la CAGR di calendario /365.25 gonfiava la strategia di ~45% rispetto a /252)
            let st_cagr = match (r.equity.first(), r.equity.last()) {
                (Some(&a), Some(&b)) if a > 0.0 => (b / a).powf(1.0 / yrs) - 1.0,
                _ => f64::NAN,
            };
            excess.push(st_cagr - ew_cagr);
        }
        let m = excess.iter().sum::<f64>() / excess.len() as f64;
        let a = aucs.iter().sum::<f64>() / aucs.len() as f64;
        out.push(Check {
            name: "Momentum reale: il bot lo individua e lo sfrutta".into(),
            ok: m > 0.0 && a > 0.52,
            detail: format!("extra-rendimento vs equal-weight {:+.2}%/anno, AUC modello {:.3}", m * 100.0, a),
        });
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn no_lookahead_and_invariants() {
        let checks = run_all(&Params::default(), &[]);
        for c in &checks {
            assert!(c.ok, "{}: {}", c.name, c.detail);
        }
    }
}

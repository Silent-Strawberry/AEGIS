//! Calibrazione dei parametri con ricerca casuale + smoothing sui vicini, validata in
//! walk-forward: per ogni finestra di test i parametri vengono scelti SOLO sui dati
//! precedenti, poi misurati sul periodo successivo mai visto. Il risultato out-of-sample
//! concatenato e' la stima onesta della performance futura.

use crate::config::{Params, Settings};
use crate::engine::{BtResult, Sim};
use crate::metrics::{self, Metrics};
use crate::panel::Panel;
use rand::rngs::StdRng;
use rand::{Rng, SeedableRng};
use rayon::prelude::*;

#[derive(Clone, Debug)]
pub struct Objective {
    /// Drawdown massimo tollerato senza penalita'.
    pub dd_limit: f64,
    pub dd_penalty: f64,
    pub consistency: f64,
    /// Bagging dell'universo: numero di sotto-universi casuali su cui valutare ogni candidato.
    pub bags: usize,
    /// Quota di titoli tenuti in ogni sotto-universo.
    pub bag_keep: f64,
    /// Crash guard imposto a tutti i candidati: (calo del benchmark, esposizione). Calo 0 = spento.
    /// None = regola standard (12%, 20%). Serve a misurare quanto i risultati dipendono da
    /// questa scelta, fatta guardando anche i crolli del 2008 e del 2020.
    pub crash: Option<(f64, f64)>,
    /// Crash guard scelto dalla calibrazione stessa (acceso/spento, soglia, esposizione), usando
    /// solo i dati di training di ogni finestra: stima davvero fuori campione anche per questa regola.
    pub crash_search: bool,
    /// Cerca anche la soglia della vendita fiscale delle perdite.
    pub harvest_search: bool,
    /// Cerca anche le nuove opzioni (HRP, cooldown post-stop, StoplossGuard) con RNG separato.
    pub extra_search: bool,
}

impl Default for Objective {
    fn default() -> Self {
        Objective { dd_limit: 0.40, dd_penalty: 2.0, consistency: 0.0, bags: 3, bag_keep: 0.7, crash: None, crash_search: false, harvest_search: false, extra_search: false }
    }
}

pub fn sample(rng: &mut StdRng) -> Params {
    let mut p = Params {
        top_n: rng.gen_range(3..=12),
        rebalance_days: [5, 10, 15, 21, 42, 63][rng.gen_range(0..6)],
        hold_buffer: rng.gen_range(1.0..4.0),
        w_mom_12_1: rng.gen_range(0.0..1.5),
        w_mom_6: rng.gen_range(0.0..1.5),
        w_mom_3: rng.gen_range(0.0..1.0),
        w_rev_1m: rng.gen_range(-0.8..0.4),
        w_quality: rng.gen_range(0.0..1.0),
        w_low_vol: rng.gen_range(-0.5..0.8),
        w_model: rng.gen_range(0.0..1.5),
        w_ind: if rng.gen_bool(0.4) { 0.0 } else { rng.gen_range(0.0..1.5) },
        w_high: if rng.gen_bool(0.4) { 0.0 } else { rng.gen_range(0.0..1.0) },
        trend_filter: rng.gen_bool(0.7),
        min_score: rng.gen_range(-0.5..0.5),
        vol_power: rng.gen_range(0.0..1.5),
        score_power: rng.gen_range(0.0..1.5),
        max_weight: rng.gen_range(0.10..0.5),
        target_vol: if rng.gen_bool(0.2) { 0.0 } else { rng.gen_range(0.12..0.40) },
        max_exposure: 1.0,
        use_regime: rng.gen_bool(0.85),
        exp_neutral: rng.gen_range(0.5..1.0),
        exp_risk_off: rng.gen_range(0.0..0.8),
        exp_crisis: rng.gen_range(0.0..0.5),
        regime_trigger: rng.gen_bool(0.6),
        atr_stop_mult: if rng.gen_bool(0.5) { 0.0 } else { rng.gen_range(2.0..8.0) },
        dd_brake: if rng.gen_bool(0.7) { 0.0 } else { rng.gen_range(0.10..0.30) },
        safe_haven: rng.gen_bool(0.6),
        safe_haven_max: rng.gen_range(0.2..1.0),
        regime_slow: rng.gen_bool(0.5),
        core_fill: if rng.gen_bool(0.25) { 0.0 } else { rng.gen_range(0.3..1.0) },
        min_trade_frac: rng.gen_range(0.0..0.10),
        core_weight: if rng.gen_bool(0.5) { 0.0 } else { rng.gen_range(0.1..0.8) },
        resize_held: rng.gen_bool(0.5),
        tax_hold: if rng.gen_bool(0.4) { 0.0 } else { rng.gen_range(0.2..3.0) },
        cluster_corr: if rng.gen_bool(0.3) { 1.0 } else { rng.gen_range(0.45..0.85) },
        cluster_cap_base: rng.gen_range(0.2..0.8),
        cluster_cap_mom: rng.gen_range(0.0..2.0),
        cluster_cap_sent: rng.gen_range(0.0..1.0),
        min_confirm: if rng.gen_bool(0.4) { 0 } else { rng.gen_range(2..=6) },
        conv_k: if rng.gen_bool(0.5) { 0.0 } else { rng.gen_range(0.2..2.0) },
        cat_stop: if rng.gen_bool(0.5) { 0.0 } else { rng.gen_range(0.12..0.45) },
        lock_trigger: if rng.gen_bool(0.5) { 0.0 } else { rng.gen_range(0.15..1.2) },
        lock_trail: rng.gen_range(0.10..0.40),
        dd_daily: rng.gen_bool(0.5),
        pyr_trigger: if rng.gen_bool(0.5) { 0.0 } else { rng.gen_range(0.08..0.6) },
        pyr_boost: rng.gen_range(0.2..1.5),
        harvest_loss: 0.0,
        eq_curve_ma: [0, 0, 50, 100, 200][rng.gen_range(0..5)],
        eq_curve_cut: rng.gen_range(0.3..0.9),
        fast_entry: rng.gen_bool(0.4),
        fast_breakout: if rng.gen_bool(0.5) { 20 } else { 55 },
        fast_relvol: rng.gen_range(1.0..2.5),
        fast_w: rng.gen_range(0.05..0.25),
        fast_max: rng.gen_range(1..=3),
        // Crash guard: regola di protezione FISSA (non calibrata). In molti periodi di training
        // non c'e' alcun crollo, quindi il calibratore non potrebbe valutarne il valore e lo
        // spegnerebbe; validata separatamente sui crolli 2008/2020 e su mercati sintetici.
        crash_guard: true,
        crash_drop: 0.12,
        crash_vix: 99.0,
        crash_expo: 0.2,
        rel_lookback: [0, 0, 63, 126, 252][rng.gen_range(0..5)],
        rel_core: rng.gen_range(0.2..1.0),
        stop_cooldown_days: 0,
        hrp_blend: 0.0,
        stoploss_guard_n: 0,
        min_dollar_vol: 0.0,
        max_ext_sma200: 0.0,
        breakeven_trigger: 0.0,
        vol_spike_cut: 0.0,
    };
    monotone(&mut p);
    p
}

fn monotone(p: &mut Params) {
    p.exp_risk_off = p.exp_risk_off.min(p.exp_neutral);
    p.exp_crisis = p.exp_crisis.min(p.exp_risk_off);
    p.sanitize();
}

/// Piccola perturbazione (per verificare che l'ottimo sia un "altopiano" e non un picco fortunato).
pub fn perturb(base: &Params, rng: &mut StdRng) -> Params {
    let mut p = base.clone();
    let j = |x: f64, rng: &mut StdRng| x * rng.gen_range(0.85..1.15) + rng.gen_range(-0.05..0.05);
    p.top_n = ((p.top_n as i64) + rng.gen_range(-1..=1)).max(1) as usize;
    p.hold_buffer = j(p.hold_buffer, rng);
    p.w_mom_12_1 = j(p.w_mom_12_1, rng);
    p.w_mom_6 = j(p.w_mom_6, rng);
    p.w_mom_3 = j(p.w_mom_3, rng);
    p.w_rev_1m = j(p.w_rev_1m, rng);
    p.w_quality = j(p.w_quality, rng);
    p.w_low_vol = j(p.w_low_vol, rng);
    p.w_model = j(p.w_model, rng);
    p.w_ind = j(p.w_ind, rng);
    p.w_high = j(p.w_high, rng);
    p.min_score = j(p.min_score, rng);
    p.vol_power = j(p.vol_power, rng).max(0.0);
    p.score_power = j(p.score_power, rng).max(0.0);
    p.max_weight = j(p.max_weight, rng);
    if p.target_vol > 0.0 {
        p.target_vol = j(p.target_vol, rng).max(0.05);
    }
    p.exp_neutral = j(p.exp_neutral, rng);
    p.exp_risk_off = j(p.exp_risk_off, rng).max(0.0);
    p.exp_crisis = j(p.exp_crisis, rng).max(0.0);
    if p.atr_stop_mult > 0.0 {
        p.atr_stop_mult = j(p.atr_stop_mult, rng).max(1.0);
    }
    if p.dd_brake > 0.0 {
        p.dd_brake = j(p.dd_brake, rng).max(0.05);
    }
    p.safe_haven_max = j(p.safe_haven_max, rng);
    if p.core_fill > 0.0 {
        p.core_fill = j(p.core_fill, rng);
    }
    if p.core_weight > 0.0 {
        p.core_weight = j(p.core_weight, rng).max(0.0);
    }
    if p.tax_hold > 0.0 {
        p.tax_hold = j(p.tax_hold, rng).max(0.0);
    }
    if p.cat_stop > 0.0 {
        p.cat_stop = j(p.cat_stop, rng).max(0.05);
    }
    if p.lock_trigger > 0.0 {
        p.lock_trigger = j(p.lock_trigger, rng).max(0.05);
        p.lock_trail = j(p.lock_trail, rng);
    }
    if p.pyr_trigger > 0.0 {
        p.pyr_trigger = j(p.pyr_trigger, rng).max(0.02);
        p.pyr_boost = j(p.pyr_boost, rng).max(0.0);
    }
    if p.conv_k > 0.0 {
        p.conv_k = j(p.conv_k, rng).max(0.0);
    }
    if p.eq_curve_ma > 0 {
        p.eq_curve_cut = j(p.eq_curve_cut, rng);
    }
    if p.fast_entry {
        p.fast_relvol = j(p.fast_relvol, rng).max(0.8);
        p.fast_w = j(p.fast_w, rng);
    }
    if p.rel_lookback > 0 {
        p.rel_core = j(p.rel_core, rng);
    }
    if p.cluster_corr < 1.0 {
        p.cluster_corr = j(p.cluster_corr, rng).min(0.95);
        p.cluster_cap_base = j(p.cluster_cap_base, rng);
        p.cluster_cap_mom = j(p.cluster_cap_mom, rng).max(0.0);
        p.cluster_cap_sent = j(p.cluster_cap_sent, rng).max(0.0);
    }
    p.min_trade_frac = j(p.min_trade_frac, rng).max(0.0);
    monotone(&mut p);
    p
}

#[allow(dead_code)]
pub fn run(pn: &Panel, st: &Settings, p: &Params, t0: usize, t1: usize) -> BtResult {
    Sim { pn, p, ens: &[], excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax }.run(t0, t1, st.capital)
}

/// Come `run`, ma liquida tutto alla fine (tasse sulle plusvalenze latenti incluse).
pub fn run_liq(pn: &Panel, st: &Settings, p: &Params, ens: &[Params], t0: usize, t1: usize) -> BtResult {
    Sim { pn, p, ens, excl: &[], liquidate: true, costs: &st.costs, tax: &st.tax }.run(t0, t1, st.capital)
}

pub fn run_ens(pn: &Panel, st: &Settings, p: &Params, ens: &[Params], t0: usize, t1: usize) -> BtResult {
    Sim { pn, p, ens, excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax }.run(t0, t1, st.capital)
}

/// Sotto-universi casuali (fissi per tutta la ricerca, quindi confronto equo tra candidati).
pub fn make_bags(pn: &Panel, obj: &Objective, seed: u64) -> Vec<Vec<bool>> {
    let mut rng = StdRng::seed_from_u64(seed ^ 0xBA66_1E5);
    (0..obj.bags)
        .map(|_| {
            (0..pn.n_sym())
                .map(|s| pn.tradable[s] && !pn.is_haven[s] && Some(s) != pn.bench && rng.gen::<f64>() > obj.bag_keep)
                .collect()
        })
        .collect()
}

/// Obiettivo medio sui sotto-universi (o sull'universo intero se `bags` e' vuoto).
pub fn evaluate_bagged(pn: &Panel, st: &Settings, p: &Params, t0: usize, t1: usize, obj: &Objective, bags: &[Vec<bool>]) -> f64 {
    if bags.is_empty() {
        return evaluate(pn, st, p, t0, t1, obj).0;
    }
    let mut tot = 0.0;
    for excl in bags {
        let r = Sim { pn, p, ens: &[], excl, liquidate: true, costs: &st.costs, tax: &st.tax }.run(t0, t1, st.capital);
        let s = score_result(pn, &r, t0, obj).0;
        tot += if s.is_finite() { s } else { -1.0 };
    }
    tot / bags.len() as f64
}

pub fn evaluate(pn: &Panel, st: &Settings, p: &Params, t0: usize, t1: usize, obj: &Objective) -> (f64, Metrics) {
    let r = run_liq(pn, st, p, &[], t0, t1);
    score_result(pn, &r, t0, obj)
}

fn score_result(pn: &Panel, r: &BtResult, t0: usize, obj: &Objective) -> (f64, Metrics) {
    let m = metrics::of_result(r, &pn.days);
    if r.equity.len() < 60 {
        return (f64::NEG_INFINITY, m);
    }
    // consistenza: CAGR su 3 sotto-periodi
    let n = r.equity.len();
    let k = n / 3;
    let mut subs = Vec::new();
    for i in 0..3 {
        let a = i * k;
        let b = if i == 2 { n } else { (i + 1) * k };
        if b > a + 20 {
            let mm = metrics::from_equity(&r.equity[a..b], &pn.days[t0 + a..t0 + b]);
            subs.push(mm.cagr);
        }
    }
    let ms = subs.iter().sum::<f64>() / subs.len().max(1) as f64;
    let sd = (subs.iter().map(|x| (x - ms).powi(2)).sum::<f64>() / subs.len().max(1) as f64).sqrt();
    let mut score = m.cagr - obj.dd_penalty * (-m.max_dd - obj.dd_limit).max(0.0) - obj.consistency * sd;
    if m.n_trades < 10 {
        score -= 1.0; // strategia che non opera: scartata
    }
    if !score.is_finite() {
        return (f64::NEG_INFINITY, m);
    }
    (score, m)
}

/// Ricerca dei parametri migliori su [t0, t1): restituisce i migliori set ordinati
/// per obiettivo medio sui vicini (il primo e' il principale, gli altri l'ensemble).
/// `inject`: aggiunge ai candidati i parametri gia' salvati e i default. Va usato SOLO nella
/// calibrazione finale: nel walk-forward quei parametri sono stati scelti guardando anche le
/// finestre di test (leakage), quindi restano esclusi.
pub fn search(pn: &Panel, st: &Settings, t0: usize, t1: usize, n: usize, seed: u64, obj: &Objective, verbose: bool, inject: bool) -> Vec<(f64, Params)> {
    let mut rng = StdRng::seed_from_u64(seed);
    let mut cands: Vec<Params> = (0..n).map(|_| sample(&mut rng)).collect();
    if obj.harvest_search {
        let mut rh = StdRng::seed_from_u64(seed ^ 0x4A2F_77);
        for c in cands.iter_mut() {
            c.harvest_loss = if rh.gen_bool(0.3) { 0.0 } else { rh.gen_range(0.04..0.30) };
        }
    }
    if obj.extra_search {
        let mut re = StdRng::seed_from_u64(seed ^ 0x4852_5031);
        for c in cands.iter_mut() {
            c.hrp_blend = [0.0, 0.0, 0.35, 0.70, 1.0][re.gen_range(0..5)];
            c.stop_cooldown_days = [0, 0, 5, 10, 20][re.gen_range(0..5)];
            c.stoploss_guard_n = [0, 0, 0, 2, 3][re.gen_range(0..5)];
            c.breakeven_trigger = [0.0, 0.0, 0.08, 0.12, 0.20][re.gen_range(0..5)];
            c.vol_spike_cut = [0.0, 0.0, 1.6, 2.0, 2.5][re.gen_range(0..5)];
        }
    }
    if obj.crash_search {
        // generatore separato: gli altri parametri restano quelli della ricerca standard
        let mut rc = StdRng::seed_from_u64(seed ^ 0xC4A5_11);
        for c in cands.iter_mut() {
            c.crash_guard = rc.gen_bool(0.8);
            c.crash_drop = rc.gen_range(0.06..0.25);
            c.crash_expo = rc.gen_range(0.0..0.6);
            c.sanitize();
        }
    }
    if let Some((drop, expo)) = obj.crash {
        for c in cands.iter_mut() {
            c.crash_guard = drop > 0.0;
            if drop > 0.0 {
                c.crash_drop = drop;
                c.crash_expo = expo;
            }
            c.sanitize();
        }
    }
    if inject {
        cands.push(st.params.clone());
        cands.extend(st.ensemble.iter().cloned());
        cands.push(Params::default());
    }
    let scored: Vec<(f64, Params)> = cands
        .into_par_iter()
        .map(|p| {
            let (s, _) = evaluate(pn, st, &p, t0, t1, obj);
            (s, p)
        })
        .collect();
    let mut scored = scored;
    scored.sort_by(|a, b| b.0.total_cmp(&a.0));
    // secondo stadio: i migliori 60 rivalutati su sotto-universi casuali (bagging), cosi'
    // vincono i parametri che funzionano su molti titoli e non grazie a pochi titoli fortunati
    let bags = make_bags(pn, obj, seed);
    let mut rescored: Vec<(f64, Params)> = scored
        .into_iter()
        .take(60)
        .collect::<Vec<_>>()
        .into_par_iter()
        .map(|(s_full, p)| {
            let sb = evaluate_bagged(pn, st, &p, t0, t1, obj, &bags);
            (if bags.is_empty() { s_full } else { 0.5 * s_full + 0.5 * sb }, p)
        })
        .collect();
    rescored.sort_by(|a, b| b.0.total_cmp(&a.0));
    // smoothing sui vicini per i migliori 20
    let top: Vec<(f64, Params)> = rescored.into_iter().take(20).collect();
    let smoothed: Vec<(f64, Params)> = top
        .into_par_iter()
        .enumerate()
        .map(|(i, (s0, p))| {
            let mut r = StdRng::seed_from_u64(seed ^ (0x9E37 + i as u64 * 7919));
            let mut tot = s0;
            let mut cnt = 1.0;
            for k in 0..6 {
                let q = perturb(&p, &mut r);
                // i vicini sono valutati a rotazione su universo intero e sotto-universi
                let s = if bags.is_empty() || k % 2 == 0 {
                    evaluate(pn, st, &q, t0, t1, obj).0
                } else {
                    evaluate_bagged(pn, st, &q, t0, t1, obj, &bags[(k / 2) % bags.len()..(k / 2) % bags.len() + 1])
                };
                if s.is_finite() {
                    tot += s;
                    cnt += 1.0;
                } else {
                    tot += -1.0;
                    cnt += 1.0;
                }
            }
            (tot / cnt, p)
        })
        .collect();
    let mut best = smoothed;
    best.sort_by(|a, b| b.0.total_cmp(&a.0));
    if verbose {
        if let Some(first) = best.first() {
            eprintln!("    miglior obiettivo (media vicini): {:.4}", first.0);
        }
    }
    best
}

pub struct Fold {
    pub test: (usize, usize),
    pub params: Params,
    pub test_metrics: Metrics,
    pub bench_ret: f64,
    pub default_ret: f64,
}

pub struct WalkForward {
    pub folds: Vec<Fold>,
    pub oos_equity: Vec<f64>,
    pub oos_bench: Vec<f64>,
    /// Costo fiscale finale del benchmark (dividendi netti reinvestiti inclusi).
    pub oos_bench_basis: Option<f64>,
    pub oos_default: Vec<f64>,
    pub oos_days: Vec<i64>,
}

fn chain(dst: &mut Vec<f64>, src: &[f64], capital: f64) {
    let base = *dst.last().unwrap_or(&capital);
    for v in src {
        dst.push(base * v / capital);
    }
}

pub fn walk_forward(pn: &Panel, st: &Settings, start: usize, first_test: usize, test_len: usize, n: usize, obj: &Objective, seed: u64, k_ens: usize) -> WalkForward {
    let mut wf = WalkForward { folds: vec![], oos_equity: vec![], oos_bench: vec![], oos_bench_basis: None, oos_default: vec![], oos_days: vec![] };
    let first_test = first_test.max(1);
    let test_len = test_len.max(1);
    let n = n.max(1);
    let end = pn.n_days();
    // Benchmark: compra e tieni CONTINUO su tutto il periodo fuori campione (tassato una sola
    // volta alla fine da `after_tax_cagr`). AEGIS invece viene liquidato a fine di ogni finestra:
    // confronto prudente per AEGIS, che nella realta' non pagherebbe le tasse ogni 2 anni.
    let bench_run = Sim { pn, p: &Params::default(), ens: &[], excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax }.run(first_test.min(end), end, st.capital);
    let bench_at = |t: usize| -> f64 { bench_run.bench.get(t.saturating_sub(first_test)).copied().unwrap_or(f64::NAN) };
    let mut ts = first_test;
    let mut k = 0u64;
    while ts + 60 < end {
        let te = (ts + test_len).min(end);
        eprintln!(
            "  fold {}: training {} -> {}, test {} -> {}",
            k + 1,
            crate::data::day_to_date(pn.days[start]),
            crate::data::day_to_date(pn.days[ts - 1]),
            crate::data::day_to_date(pn.days[ts]),
            crate::data::day_to_date(pn.days[te - 1])
        );
        let found = search(pn, st, start, ts, n, seed.wrapping_mul(7919).wrapping_add(1000 + k), obj, true, false);
        let best = found[0].1.clone();
        let ens: Vec<Params> = found.iter().skip(1).take(k_ens.saturating_sub(1)).map(|x| x.1.clone()).collect();
        let r = run_liq(pn, st, &best, &ens, ts, te);
        let m = metrics::of_result(&r, &pn.days);
        let rd = run_liq(pn, st, &Params::default(), &[], ts, te);
        // rendimento del benchmark nella finestra (dalla chiusura precedente, senza tasse intermedie)
        let b_start = if ts > first_test { bench_at(ts - 1) } else { st.capital };
        let bench_ret = bench_at(te - 1) / b_start - 1.0;
        eprintln!(
            "    OOS: rendimento {:+.1}% (benchmark {:+.1}%), max DD {:.1}%",
            m.total_return * 100.0,
            bench_ret * 100.0,
            m.max_dd * 100.0
        );
        // concatena le curve: ogni fold parte dal capitale iniziale, riscalato sul valore raggiunto
        chain(&mut wf.oos_equity, &r.equity, st.capital);
        chain(&mut wf.oos_default, &rd.equity, st.capital);
        wf.oos_days.extend_from_slice(&pn.days[ts..te]);
        wf.folds.push(Fold {
            test: (ts, te),
            params: best,
            test_metrics: m,
            bench_ret,
            default_ret: if rd.equity.len() > 1 { rd.equity.last().unwrap() / rd.equity[0] - 1.0 } else { 0.0 },
        });
        ts = te;
        k += 1;
    }
    wf.oos_bench = bench_run.bench.iter().take(wf.oos_days.len()).copied().collect();
    wf.oos_bench_basis = wf.oos_bench.len().checked_sub(1).and_then(|i| bench_run.bench_basis.get(i).copied());
    wf
}

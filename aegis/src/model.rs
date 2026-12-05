//! Modello probabilistico: due regressioni logistiche addestrate ONLINE in walk-forward.
//!
//! * `p_rel` = P(il titolo batte la mediana dell'universo nei prossimi H giorni)
//! * `p_abs` = P(il titolo ha rendimento positivo nei prossimi H giorni)
//!
//! Al giorno t il modello predice usando SOLO esempi la cui etichetta era gia' nota a t
//! (esempi del giorno t-H, etichettati con la chiusura di t). Quindi ogni probabilita'
//! nel pannello e' genuinamente out-of-sample: niente look-ahead, niente overfitting
//! "in-sample" del modello.

use crate::panel::{cross_z, f, refresh_model_component, Panel, Regime};

pub const NIN: usize = f::N + 4;
const MIN_SAMPLES: usize = 4000;

#[derive(Clone)]
pub struct Logit {
    pub w: Vec<f64>,
    pub b: f64,
    g2: Vec<f64>,
    gb: f64,
    lr: f64,
    l2: f64,
    pub seen: usize,
}

impl Logit {
    pub fn new(n: usize, lr: f64, l2: f64) -> Self {
        Logit { w: vec![0.0; n], b: 0.0, g2: vec![1e-8; n], gb: 1e-8, lr, l2, seen: 0 }
    }
    pub fn prob(&self, x: &[f64]) -> f64 {
        let z = self.b + self.w.iter().zip(x).filter(|(_, x)| x.is_finite()).map(|(w, x)| w * x).sum::<f64>();
        1.0 / (1.0 + (-z.clamp(-30.0, 30.0)).exp())
    }
    /// Un passo AdaGrad sulla log-loss con regolarizzazione L2 (immune a feature NaN/Inf).
    pub fn update(&mut self, x: &[f64], y: f64) {
        if !y.is_finite() {
            return;
        }
        let err = self.prob(x) - y;
        for i in 0..self.w.len() {
            let xi = x[i];
            if !xi.is_finite() {
                continue;
            }
            let g = err * xi + self.l2 * self.w[i];
            self.g2[i] += g * g;
            self.w[i] -= self.lr * g / self.g2[i].sqrt();
        }
        self.gb += err * err;
        self.b -= self.lr * err / self.gb.sqrt();
        self.seen += 1;
    }
}

#[derive(Default, Clone, Debug)]
pub struct ModelReport {
    pub n_eval: usize,
    pub base_rate_abs: f64,
    pub acc_rel: f64,
    pub acc_abs: f64,
    pub brier_abs: f64,
    pub brier_abs_naive: f64,
    pub auc_rel: f64,
    pub auc_abs: f64,
    /// Information coefficient medio (correlazione di rango p_rel vs rendimento futuro).
    pub mean_ic: f64,
    pub ic_tstat: f64,
    /// Rendimento medio a H giorni del quintile migliore e peggiore per p_rel.
    pub top_q_ret: f64,
    pub bot_q_ret: f64,
    /// Calibrazione p_abs: (prob media prevista, frequenza osservata, n) per decile.
    pub calibration: Vec<(f64, f64, usize)>,
    pub weights_rel: Vec<f64>,
    /// P(su) stimata per stato di mercato: (descrizione, probabilita', campioni effettivi).
    pub buckets: Vec<(String, f64, f64)>,
}

pub fn input_names() -> Vec<String> {
    let mut v: Vec<String> = f::NAMES.iter().map(|s| s.to_string()).collect();
    v.push("regime di mercato".into());
    v.push("regime x momentum 6m".into());
    v.push("distanza SMA200 (assoluta)".into());
    v.push("momentum 3m (assoluto)".into());
    v
}

/// Numero di "stati" per lo stimatore bayesiano di P(su):
/// trend (sopra/sotto SMA200) x momentum 6m (+/-) x regime (4) x volatilita' (terzili).
pub const NB: usize = 48;

/// `zv` = z-score cross-sezionale della volatilita' a 60 giorni (non e' tra gli input del modello).
fn bucket_of(p: &Panel, s: usize, t: usize, zv: f64) -> usize {
    let tr = (p.feat[s][t][f::TREND200] > 0.0) as usize;
    let mo = (p.feat[s][t][f::MOM_6] > 0.0) as usize;
    let rg = match p.regime[t] {
        Regime::RiskOn => 0,
        Regime::Neutral => 1,
        Regime::RiskOff => 2,
        Regime::Crisis => 3,
    };
    let vt = if zv < -0.43 { 0 } else if zv > 0.43 { 2 } else { 1 };
    ((tr * 2 + mo) * 4 + rg) * 3 + vt
}

pub fn bucket_name(b: usize) -> String {
    let vt = b % 3;
    let rg = (b / 3) % 4;
    let mo = (b / 12) % 2;
    let tr = b / 24;
    format!(
        "{} SMA200, mom6 {}, {}, vol {}",
        if tr == 1 { "sopra" } else { "sotto" },
        if mo == 1 { "+" } else { "-" },
        ["risk-on", "neutrale", "risk-off", "crisi"][rg],
        ["bassa", "media", "alta"][vt]
    )
}

/// Stimatore Beta-binomiale delle frequenze di rialzo per stato, con shrinkage verso la
/// frequenza globale e memoria esponenziale (emivita ~10 anni). Calibrato per costruzione.
struct Buckets {
    up: [f64; NB],
    n: [f64; NB],
    gup: f64,
    gn: f64,
}

impl Buckets {
    const PRIOR: f64 = 5000.0;
    const DECAY: f64 = 0.99973;
    fn new() -> Self {
        Buckets { up: [0.0; NB], n: [0.0; NB], gup: 0.0, gn: 0.0 }
    }
    fn decay(&mut self) {
        for i in 0..NB {
            self.up[i] *= Self::DECAY;
            self.n[i] *= Self::DECAY;
        }
        self.gup *= Self::DECAY;
        self.gn *= Self::DECAY;
    }
    fn add(&mut self, b: usize, up: bool) {
        let y = if up { 1.0 } else { 0.0 };
        self.up[b] += y;
        self.n[b] += 1.0;
        self.gup += y;
        self.gn += 1.0;
    }
    fn prob(&self, b: usize) -> f64 {
        let base = (self.gup + 1.0) / (self.gn + 2.0);
        (self.up[b] + Self::PRIOR * base) / (self.n[b] + Self::PRIOR)
    }
}

/// Z-score cross-sezionale della volatilita' a 60 giorni, per i bucket di P(su).
fn vol_z(p: &Panel, t: usize, valid: &[usize]) -> Vec<f64> {
    let col: Vec<(usize, f64)> = valid.iter().map(|&s| (s, p.feat[s][t][f::VOL60])).collect();
    cross_z(&col).into_iter().map(|x| x.1).collect()
}

fn inputs(p: &Panel, t: usize, valid: &[usize]) -> Vec<[f64; NIN]> {
    let mut zcols: Vec<Vec<(usize, f64)>> = Vec::with_capacity(f::N);
    for k in 0..f::N {
        let col: Vec<(usize, f64)> = valid.iter().map(|&s| (s, p.feat[s][t][k])).collect();
        zcols.push(cross_z(&col));
    }
    let rg = p.regime_score[t];
    (0..valid.len())
        .map(|i| {
            let s = valid[i];
            let mut x = [0.0; NIN];
            for k in 0..f::N {
                // Il livello di volatilita' e' escluso: su un universo scelto "a posteriori"
                // (i vincitori di oggi) il modello imparerebbe che "piu' volatile = meglio",
                // un artefatto di survivorship bias che non si ripete nel futuro.
                if k == f::VOL60 || k == f::ATR_PCT {
                    continue;
                }
                x[k] = zcols[k][i].1;
            }
            x[f::N] = rg;
            x[f::N + 1] = rg * zcols[f::MOM_6][i].1;
            x[f::N + 2] = (p.feat[s][t][f::TREND200] * 5.0).clamp(-3.0, 3.0);
            x[f::N + 3] = (p.feat[s][t][f::MOM_3] * 5.0).clamp(-3.0, 3.0);
            x
        })
        .collect()
}

fn auc(pairs: &mut Vec<(f64, bool)>) -> f64 {
    if pairs.is_empty() {
        return f64::NAN;
    }
    pairs.sort_by(|a, b| a.0.partial_cmp(&b.0).unwrap_or(std::cmp::Ordering::Equal));
    let (mut rank_sum, mut npos) = (0.0, 0.0);
    let n = pairs.len();
    let mut i = 0;
    while i < n {
        let mut j = i;
        while j + 1 < n && pairs[j + 1].0 == pairs[i].0 {
            j += 1;
        }
        let avg_rank = (i + j) as f64 / 2.0 + 1.0;
        for k in i..=j {
            if pairs[k].1 {
                rank_sum += avg_rank;
                npos += 1.0;
            }
        }
        i = j + 1;
    }
    let nneg = n as f64 - npos;
    if npos == 0.0 || nneg == 0.0 {
        return f64::NAN;
    }
    (rank_sum - npos * (npos + 1.0) / 2.0) / (npos * nneg)
}

fn ranks(v: &[f64]) -> Vec<f64> {
    let mut idx: Vec<usize> = (0..v.len()).collect();
    idx.sort_by(|&a, &b| v[a].partial_cmp(&v[b]).unwrap_or(std::cmp::Ordering::Equal));
    let mut r = vec![0.0; v.len()];
    for (k, &i) in idx.iter().enumerate() {
        r[i] = k as f64;
    }
    r
}

fn pearson(a: &[f64], b: &[f64]) -> f64 {
    let n = a.len() as f64;
    let ma = a.iter().sum::<f64>() / n;
    let mb = b.iter().sum::<f64>() / n;
    let (mut c, mut va, mut vb) = (0.0, 0.0, 0.0);
    for i in 0..a.len() {
        c += (a[i] - ma) * (b[i] - mb);
        va += (a[i] - ma).powi(2);
        vb += (b[i] - mb).powi(2);
    }
    if va > 0.0 && vb > 0.0 { c / (va * vb).sqrt() } else { 0.0 }
}

/// Addestra i modelli scorrendo il pannello nel tempo e scrive p_rel / p_abs.
pub fn train(p: &mut Panel, horizon: usize, lr: f64, l2: f64) -> ModelReport {
    let horizon = horizon.max(1);
    let tn = p.n_days();
    let mut rel = Logit::new(NIN, lr, l2);
    let mut abs = Buckets::new();
    // buffer circolare: input del giorno t (per etichettarli a t+H)
    let mut buf: Vec<Vec<(usize, [f64; NIN], usize)>> = vec![Vec::new(); horizon + 1];
    let mut pairs_rel: Vec<(f64, bool)> = Vec::new();
    let mut pairs_abs: Vec<(f64, bool)> = Vec::new();
    let mut brier = (0.0, 0.0, 0usize);
    let mut acc = (0usize, 0usize, 0usize);
    let mut ics: Vec<f64> = Vec::new();
    let mut q_top = (0.0, 0usize);
    let mut q_bot = (0.0, 0usize);
    let mut pos_count = 0usize;
    let mut ready_at = vec![false; tn];

    for t in 0..tn {
        let valid: Vec<usize> = (0..p.n_sym()).filter(|&s| p.tradable[s] && p.feat_valid(s, t)).collect();
        let xs = inputs(p, t, &valid);
        let zv = vol_z(p, t, &valid);
        let bks: Vec<usize> = valid.iter().enumerate().map(|(i, &s)| bucket_of(p, s, t, zv[i])).collect();
        abs.decay();
        // 1) predizione con il modello addestrato fino a ieri
        let ready = rel.seen >= MIN_SAMPLES;
        ready_at[t] = ready;
        for (i, &s) in valid.iter().enumerate() {
            if ready {
                p.p_rel[s][t] = rel.prob(&xs[i]);
                p.p_abs[s][t] = abs.prob(bks[i]);
            }
        }
        // 2) addestramento con gli esempi di t-H, la cui etichetta e' nota oggi
        let slot = t % (horizon + 1);
        if t >= horizon {
            let t0 = t - horizon;
            // le feature del giorno t0 = t-H stanno nello slot t0 % (H+1)
            let old = std::mem::take(&mut buf[t0 % (horizon + 1)]);
            let mut samples: Vec<(usize, [f64; NIN], f64, usize)> = Vec::new();
            for (s, x, bk) in old {
                let a = p.last[s][t0];
                let b = p.last[s][t];
                if a.is_finite() && b.is_finite() && a > 0.0 {
                    samples.push((s, x, b / a - 1.0, bk));
                }
            }
            if samples.len() >= 5 {
                let mut rets: Vec<f64> = samples.iter().map(|x| x.2).collect();
                rets.sort_by(|a, b| a.total_cmp(b));
                // mediana vera (con n pari la media dei due centrali): prima era quella "alta",
                // che etichettava come positivi meno della meta' dei campioni
                let n = rets.len();
                let med = if n % 2 == 0 { 0.5 * (rets[n / 2 - 1] + rets[n / 2]) } else { rets[n / 2] };
                // statistiche out-of-sample (predizioni fatte a t0, prima di vedere l'esito)
                if ready_at[t0] {
                    let pr: Vec<f64> = samples.iter().map(|x| p.p_rel[x.0][t0]).collect();
                    let rr: Vec<f64> = samples.iter().map(|x| x.2).collect();
                    ics.push(pearson(&ranks(&pr), &ranks(&rr)));
                    let mut order: Vec<usize> = (0..samples.len()).collect();
                    order.sort_by(|&a, &b| pr[a].total_cmp(&pr[b]));
                    let q = (samples.len() / 5).max(1);
                    for &k in order.iter().rev().take(q) {
                        q_top.0 += rr[k];
                        q_top.1 += 1;
                    }
                    for &k in order.iter().take(q) {
                        q_bot.0 += rr[k];
                        q_bot.1 += 1;
                    }
                    for (s, _, r, _) in &samples {
                        let yr = *r > med;
                        let ya = *r > 0.0;
                        let prl = p.p_rel[*s][t0];
                        let pab = p.p_abs[*s][t0];
                        pairs_rel.push((prl, yr));
                        pairs_abs.push((pab, ya));
                        if ya {
                            pos_count += 1;
                        }
                        let yaf = if ya { 1.0 } else { 0.0 };
                        brier.0 += (pab - yaf).powi(2);
                        brier.2 += 1;
                        acc.0 += ((prl > 0.5) == yr) as usize;
                        acc.1 += ((pab > 0.5) == ya) as usize;
                        acc.2 += 1;
                    }
                }
                for (_, x, r, bk) in &samples {
                    rel.update(x, if *r > med { 1.0 } else { 0.0 });
                    abs.add(*bk, *r > 0.0);
                }
            }
        }
        buf[slot] = valid.iter().zip(xs.into_iter()).zip(bks.into_iter()).map(|((s, x), b)| (*s, x, b)).collect();
    }
    refresh_model_component(p);

    let mut rep = ModelReport::default();
    rep.n_eval = acc.2;
    if acc.2 > 0 {
        let n = acc.2 as f64;
        rep.acc_rel = acc.0 as f64 / n;
        rep.acc_abs = acc.1 as f64 / n;
        rep.base_rate_abs = pos_count as f64 / n;
        rep.brier_abs = brier.0 / n;
        let br = rep.base_rate_abs;
        rep.brier_abs_naive = br * (1.0 - br);
    }
    // calibrazione per decili di p_abs
    let mut sorted = pairs_abs.clone();
    sorted.sort_by(|a, b| a.0.partial_cmp(&b.0).unwrap_or(std::cmp::Ordering::Equal));
    if sorted.len() >= 100 {
        let k = sorted.len() / 10;
        for d in 0..10 {
            let sl = &sorted[d * k..if d == 9 { sorted.len() } else { (d + 1) * k }];
            let mp = sl.iter().map(|x| x.0).sum::<f64>() / sl.len() as f64;
            let fr = sl.iter().filter(|x| x.1).count() as f64 / sl.len() as f64;
            rep.calibration.push((mp, fr, sl.len()));
        }
    }
    rep.auc_rel = auc(&mut pairs_rel);
    rep.auc_abs = auc(&mut pairs_abs);
    if !ics.is_empty() {
        let n = ics.len() as f64;
        let m = ics.iter().sum::<f64>() / n;
        let sd = (ics.iter().map(|x| (x - m).powi(2)).sum::<f64>() / (n - 1.0).max(1.0)).sqrt();
        rep.mean_ic = m;
        // le finestre si sovrappongono di H giorni: correggo i gradi di liberta'
        let n_eff = n / horizon as f64;
        rep.ic_tstat = if sd > 0.0 { m / sd * n_eff.sqrt() } else { 0.0 };
    }
    rep.top_q_ret = if q_top.1 > 0 { q_top.0 / q_top.1 as f64 } else { 0.0 };
    rep.bot_q_ret = if q_bot.1 > 0 { q_bot.0 / q_bot.1 as f64 } else { 0.0 };
    rep.weights_rel = rel.w.clone();
    rep.buckets = (0..NB).map(|b| (bucket_name(b), abs.prob(b), abs.n[b])).collect();
    rep
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn logit_learns_simple_rule() {
        let mut m = Logit::new(2, 0.1, 0.0);
        let mut seed = 7u64;
        let mut rnd = || {
            seed = seed.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
            ((seed >> 33) as f64 / (1u64 << 31) as f64) * 2.0 - 1.0
        };
        for _ in 0..20000 {
            let x = [rnd(), rnd()];
            let y = if x[0] > 0.0 { 1.0 } else { 0.0 };
            m.update(&x, y);
        }
        assert!(m.prob(&[0.8, 0.0]) > 0.8);
        assert!(m.prob(&[-0.8, 0.0]) < 0.2);
    }
    #[test]
    fn auc_perfect() {
        let mut v = vec![(0.1, false), (0.2, false), (0.8, true), (0.9, true)];
        assert!((auc(&mut v) - 1.0).abs() < 1e-12);
    }
    #[test]
    fn logit_ignores_non_finite_inputs() {
        let mut m = Logit::new(2, 0.1, 0.01);
        m.update(&[f64::NAN, 1.0], 1.0);
        m.update(&[0.5, f64::INFINITY], 0.0);
        m.update(&[0.5, 0.5], f64::NAN);
        assert!(m.w.iter().all(|x| x.is_finite()));
        assert!(m.b.is_finite());
        let p = m.prob(&[f64::NAN, 0.5]);
        assert!(p.is_finite() && (0.0..=1.0).contains(&p));
    }
}

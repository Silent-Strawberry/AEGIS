//! Pannello: tutte le serie allineate su un calendario comune, con feature causali,
//! regime di mercato e (dopo `model::train`) le probabilita' stimate dal modello.

use crate::config::Settings;
use crate::data::Series;
use crate::indicators as ind;
use std::collections::HashMap;

/// Indici delle feature grezze per titolo.
pub mod f {
    pub const MOM_12_1: usize = 0;
    pub const MOM_6: usize = 1;
    pub const MOM_3: usize = 2;
    pub const R_1M: usize = 3;
    pub const R_1W: usize = 4;
    pub const TREND200: usize = 5;
    pub const VOL60: usize = 6;
    pub const RSI14: usize = 7;
    pub const ER20: usize = 8;
    pub const DD252: usize = 9;
    pub const Z20: usize = 10;
    pub const R2_126: usize = 11;
    pub const RELVOL: usize = 12;
    pub const MACD: usize = 13;
    pub const EMA_GAP: usize = 14;
    pub const ATR_PCT: usize = 15;
    pub const ABOVE_EMA50: usize = 16;
    pub const N: usize = 17;
    pub const NAMES: [&str; N] = [
        "momentum 12-1m", "momentum 6m", "momentum 3m", "rendimento 1m", "rendimento 1s", "distanza SMA200",
        "volatilita' 60g", "RSI14", "efficiency ratio", "drawdown 52s", "z-score 20g", "R2 trend 126g",
        "volume relativo", "MACD norm.", "EMA20/EMA50", "ATR%", "prezzo/EMA50",
    ];
}

/// Componenti dello score composito (z-score cross-sezionali).
pub mod c {
    pub const M12: usize = 0;
    pub const M6: usize = 1;
    pub const M3: usize = 2;
    pub const R1M: usize = 3;
    pub const QUALITY: usize = 4;
    pub const LOWVOL: usize = 5;
    pub const MODEL: usize = 6;
    /// Momentum del settore del titolo (Moskowitz-Grinblatt), via ETF settoriale piu' correlato.
    pub const IND: usize = 7;
    /// Vicinanza al massimo a 52 settimane (George-Hwang).
    pub const HIGH: usize = 8;
    pub const N: usize = 9;
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Regime {
    RiskOn,
    Neutral,
    RiskOff,
    Crisis,
}

impl Regime {
    pub fn name(&self) -> &'static str {
        match self {
            Regime::RiskOn => "RISK-ON (rialzista)",
            Regime::Neutral => "NEUTRALE",
            Regime::RiskOff => "RISK-OFF (difensivo)",
            Regime::Crisis => "CRISI",
        }
    }
}

pub struct Panel {
    pub days: Vec<i64>,
    pub syms: Vec<String>,
    pub tradable: Vec<bool>,
    pub is_etf: Vec<bool>,
    pub is_haven: Vec<bool>,
    pub bench: Option<usize>,
    /// Indici degli ETF settoriali presenti nel pannello.
    pub sector_idx: Vec<usize>,
    pub open: Vec<Vec<f64>>,
    pub high: Vec<Vec<f64>>,
    pub low: Vec<Vec<f64>>,
    /// Chiusura del giorno (NaN se il titolo non ha scambiato quel giorno).
    pub close: Vec<Vec<f64>>,
    /// Ultima chiusura nota (per la valorizzazione).
    pub last: Vec<Vec<f64>>,
    /// Rendimenti logaritmici giornalieri causali precalcolati su `last` (0.0 se non disponibile).
    pub log_ret: Vec<Vec<f64>>,
    /// Fattore di rettifica per seduta (riportato in avanti): prezzo quotato = rettificato / factor.
    pub factor: Vec<Vec<f64>>,
    pub atr: Vec<Vec<f64>>,
    pub sma200: Vec<Vec<f64>>,
    /// Massimo dei massimi delle 20 / 55 sedute precedenti (esclusa oggi): livelli di breakout.
    pub hi20: Vec<Vec<f64>>,
    pub hi55: Vec<Vec<f64>>,
    /// Media a 20 sedute del controvalore giornaliero (close * volume): filtro liquidita' causale.
    pub dollar_vol20: Vec<Vec<f64>>,
    /// Dividendo staccato (frazione del prezzo precedente), 0 se nessuno.
    pub div: Vec<Vec<f64>>,
    pub feat: Vec<Vec<[f64; f::N]>>,
    pub comp: Vec<Vec<[f64; c::N]>>,
    pub regime_score: Vec<f64>,
    pub regime: Vec<Regime>,
    /// Regime lento: benchmark sopra (RiskOn) o sotto (RiskOff) la SMA200, isteresi 1%.
    pub regime_slow: Vec<Regime>,
    pub breadth: Vec<f64>,
    pub vix: Vec<f64>,
    /// Probabilita' di battere la mediana dell'universo nei prossimi H giorni.
    pub p_rel: Vec<Vec<f64>>,
    /// Probabilita' di rendimento positivo nei prossimi H giorni.
    pub p_abs: Vec<Vec<f64>>,
}

impl Panel {
    /// Fattore di rettifica alla seduta t (1 se ignoto).
    pub fn adj(&self, s: usize, t: usize) -> f64 {
        self.factor.get(s).and_then(|v| v.get(t)).copied().filter(|x| x.is_finite() && *x > 0.0).unwrap_or(1.0)
    }
    /// Prezzo realmente quotato alla seduta t, dato un prezzo rettificato.
    pub fn quoted(&self, s: usize, t: usize, px: f64) -> f64 {
        px / self.adj(s, t)
    }

    pub fn n_sym(&self) -> usize {
        self.syms.len()
    }
    pub fn n_days(&self) -> usize {
        self.days.len()
    }
    pub fn has_bar(&self, s: usize, t: usize) -> bool {
        self.close[s][t].is_finite()
    }
    pub fn index_of(&self, sym: &str) -> Option<usize> {
        self.syms.iter().position(|x| x.eq_ignore_ascii_case(sym))
    }
    /// Primo indice con giorno >= day.
    pub fn day_index(&self, day: i64) -> usize {
        self.days.partition_point(|d| *d < day)
    }
    pub fn feat_valid(&self, s: usize, t: usize) -> bool {
        self.has_bar(s, t) && self.feat[s][t].iter().all(|x| x.is_finite())
    }
}

fn raw_features(se: &Series) -> Vec<[f64; f::N]> {
    let cd = &se.candles;
    let n = cd.len();
    let cl: Vec<f64> = cd.iter().map(|x| x.close).collect();
    let sma200 = ind::sma(&cl, 200);
    let ema20 = ind::ema(&cl, 20);
    let ema50 = ind::ema(&cl, 50);
    let vol60 = ind::realized_vol(&cl, 60);
    let rsi = ind::rsi(&cl, 14);
    let er = ind::efficiency_ratio(&cl, 20);
    let dd = ind::drawdown_from_high(&cl, 252);
    let z = ind::zscore(&cl, 20);
    let r2 = ind::signed_r2_log(&cl, 126);
    let rv = ind::relative_volume(cd, 20);
    let macd = ind::macd_hist_norm(&cl, 12, 26, 9);
    let atr = ind::atr(cd, 14);
    let mut out = vec![[f64::NAN; f::N]; n];
    for i in 0..n {
        if i < 252 {
            continue; // serve un anno di storia
        }
        let r = |k: usize| cl[i] / cl[i - k] - 1.0;
        let mut v = [f64::NAN; f::N];
        v[f::MOM_12_1] = cl[i - 21] / cl[i - 252] - 1.0;
        v[f::MOM_6] = r(126);
        v[f::MOM_3] = r(63);
        v[f::R_1M] = r(21);
        v[f::R_1W] = r(5);
        v[f::TREND200] = cl[i] / sma200[i] - 1.0;
        v[f::VOL60] = vol60[i].max(1e-4).ln();
        v[f::RSI14] = rsi[i];
        v[f::ER20] = er[i];
        v[f::DD252] = dd[i];
        v[f::Z20] = z[i];
        v[f::R2_126] = r2[i];
        // Volume a zero (indici, alcuni titoli esteri) -> neutro.
        v[f::RELVOL] = if rv[i].is_finite() && rv[i] > 0.0 { rv[i].min(10.0).ln() } else { 0.0 };
        v[f::MACD] = macd[i];
        v[f::EMA_GAP] = ema20[i] / ema50[i] - 1.0;
        v[f::ATR_PCT] = atr[i] / cl[i];
        v[f::ABOVE_EMA50] = cl[i] / ema50[i] - 1.0;
        out[i] = v;
    }
    out
}

pub fn build(series: &[Series], st: &Settings) -> Result<Panel, String> {
    let u = &st.universe;
    let bench_series = series.iter().find(|s| s.symbol.eq_ignore_ascii_case(&u.benchmark));
    // Calendario: giorni del benchmark (o unione di tutti se manca).
    let mut days: Vec<i64> = match bench_series {
        Some(b) => b.candles.iter().map(|c| c.day).collect(),
        None => {
            let mut d: Vec<i64> = series.iter().flat_map(|s| s.candles.iter().map(|c| c.day)).collect();
            d.sort_unstable();
            d.dedup();
            d
        }
    };
    days.dedup();
    if days.len() < 300 {
        return Err("storico insufficiente per costruire il pannello".into());
    }
    let pos: HashMap<i64, usize> = days.iter().enumerate().map(|(i, d)| (*d, i)).collect();
    let tn = days.len();

    // Il VIX non e' un titolo negoziabile: lo teniamo a parte.
    let vix_series = series.iter().find(|s| !u.vix.is_empty() && s.symbol.eq_ignore_ascii_case(&u.vix));
    let mut vix = vec![f64::NAN; tn];
    if let Some(vs) = vix_series {
        for c in &vs.candles {
            if let Some(&t) = pos.get(&c.day) {
                vix[t] = c.close;
            }
        }
        let mut lastv = f64::NAN;
        for v in vix.iter_mut() {
            if v.is_finite() { lastv = *v } else { *v = lastv }
        }
    }

    let mut p = Panel {
        days: days.clone(),
        syms: vec![],
        tradable: vec![],
        is_etf: vec![],
        is_haven: vec![],
        bench: None,
        sector_idx: vec![],
        open: vec![],
        high: vec![],
        low: vec![],
        close: vec![],
        last: vec![],
        log_ret: vec![],
        factor: vec![],
        atr: vec![],
        sma200: vec![],
        hi20: vec![],
        hi55: vec![],
        dollar_vol20: vec![],
        div: vec![],
        feat: vec![],
        comp: vec![],
        regime_score: vec![0.0; tn],
        regime: vec![Regime::Neutral; tn],
        regime_slow: vec![Regime::RiskOn; tn],
        breadth: vec![f64::NAN; tn],
        vix,
        p_rel: vec![],
        p_abs: vec![],
    };
    let has = |list: &Vec<String>, s: &str| list.iter().any(|x| x.eq_ignore_ascii_case(s));

    for se in series {
        if vix_series.map(|v| std::ptr::eq(v, se)).unwrap_or(false) {
            continue;
        }
        let rf = raw_features(se);
        let cl: Vec<f64> = se.candles.iter().map(|c| c.close).collect();
        let atr = ind::atr(&se.candles, 14);
        let sma = ind::sma(&cl, 200);
        let d20 = ind::donchian_high_prev(&se.candles, 20);
        let d55 = ind::donchian_high_prev(&se.candles, 55);
        let dv_raw: Vec<f64> = se.candles.iter().map(|c| c.close * if c.volume.is_finite() && c.volume >= 0.0 { c.volume } else { 0.0 }).collect();
        let dv20_s = ind::sma(&dv_raw, 20);
        let mut h20 = vec![f64::NAN; tn];
        let mut h55 = vec![f64::NAN; tn];
        let mut dvol20 = vec![f64::NAN; tn];
        let mut dv = vec![0.0; tn];
        let mut o = vec![f64::NAN; tn];
        let mut h = vec![f64::NAN; tn];
        let mut l = vec![f64::NAN; tn];
        let mut cc = vec![f64::NAN; tn];
        let mut a = vec![f64::NAN; tn];
        let mut sm = vec![f64::NAN; tn];
        let mut fe = vec![[f64::NAN; f::N]; tn];
        let mut fa = vec![f64::NAN; tn];
        let mut carry_div = 0.0f64;
        for (i, cd) in se.candles.iter().enumerate() {
            if cd.div > 0.0 {
                carry_div = 1.0 - (1.0 - carry_div) * (1.0 - cd.div);
            }
            if let Some(&t) = pos.get(&cd.day) {
                o[t] = cd.open;
                h[t] = cd.high;
                l[t] = cd.low;
                cc[t] = cd.close;
                a[t] = atr[i];
                sm[t] = sma[i];
                h20[t] = d20[i];
                h55[t] = d55[i];
                dvol20[t] = dv20_s[i];
                dv[t] = carry_div;
                carry_div = 0.0;
                fe[t] = rf[i];
                fa[t] = cd.adj;
            }
        }
        let mut last = cc.clone();
        let mut lv = f64::NAN;
        for v in last.iter_mut() {
            if v.is_finite() { lv = *v } else { *v = lv }
        }
        let mut lr = vec![0.0; tn];
        for d in 1..tn {
            let (a, b) = (last[d - 1], last[d]);
            if a.is_finite() && b.is_finite() && a > 0.0 && b > 0.0 {
                lr[d] = (b / a).ln();
            }
        }
        let mut lf = 1.0;
        for v in fa.iter_mut() {
            if v.is_finite() && *v > 0.0 { lf = *v } else { *v = lf }
        }
        let is_blacklisted = u.blacklist.iter().any(|b| b.trim().eq_ignore_ascii_case(se.symbol.trim()));
        p.syms.push(se.symbol.clone());
        p.tradable.push(!is_blacklisted && has(&u.symbols, &se.symbol));
        p.is_etf.push(has(&u.etf, &se.symbol));
        p.is_haven.push(!is_blacklisted && has(&u.safe_haven, &se.symbol));
        p.open.push(o);
        p.high.push(h);
        p.low.push(l);
        p.close.push(cc);
        p.last.push(last);
        p.log_ret.push(lr);
        p.factor.push(fa);
        p.atr.push(a);
        p.sma200.push(sm);
        p.hi20.push(h20);
        p.hi55.push(h55);
        p.dollar_vol20.push(dvol20);
        p.div.push(dv);
        p.feat.push(fe);
    }
    p.bench = p.index_of(&u.benchmark);
    p.sector_idx = u.sectors.iter().filter_map(|x| p.index_of(x)).collect();
    if !p.tradable.iter().any(|x| *x) {
        return Err("nessun titolo negoziabile con dati validi (cambi o dati mancanti: lancia `aegis aggiorna` senza --offline)".into());
    }
    if p.bench.is_none() {
        eprintln!("  avviso: benchmark {} senza dati: regime di mercato e confronto disattivati", u.benchmark);
    }
    let ns = p.n_sym();
    p.comp = vec![vec![[0.0; c::N]; tn]; ns];
    p.p_rel = vec![vec![0.5; tn]; ns];
    p.p_abs = vec![vec![0.5; tn]; ns];

    compute_regime(&mut p);
    compute_components(&mut p);
    compute_industry(&mut p);
    Ok(p)
}

/// Regime di mercato (derivato da aegis-trader, corretto: stesso calcolo in backtest e live).
fn compute_regime(p: &mut Panel) {
    let tn = p.n_days();
    let b = match p.bench {
        Some(b) => b,
        None => return,
    };
    let bc: Vec<f64> = p.last[b].clone();
    let sma200 = ind::sma(&bc, 200);
    let ema20 = ind::ema(&bc, 20);
    let ema50 = ind::ema(&bc, 50);
    let vol20 = ind::realized_vol(&bc, 20);
    let mut smooth = f64::NAN;
    let mut slow = Regime::RiskOn;
    for t in 0..tn {
        if sma200[t].is_finite() {
            if bc[t] < sma200[t] * 0.99 {
                slow = Regime::RiskOff;
            } else if bc[t] > sma200[t] * 1.01 {
                slow = Regime::RiskOn;
            }
        }
        p.regime_slow[t] = slow;
        // breadth: quota di titoli negoziabili sopra la EMA50
        let (mut up, mut tot) = (0usize, 0usize);
        for s in 0..p.n_sym() {
            if p.tradable[s] && p.has_bar(s, t) {
                let v = p.feat[s][t][f::ABOVE_EMA50];
                if v.is_finite() {
                    tot += 1;
                    if v >= 0.0 {
                        up += 1;
                    }
                }
            }
        }
        let breadth = if tot >= 5 { up as f64 / tot as f64 } else { f64::NAN };
        p.breadth[t] = breadth;
        if !sma200[t].is_finite() || !ema50[t].is_finite() {
            continue;
        }
        let px = bc[t];
        let mut sc: f64 = 0.0;
        sc += if px >= sma200[t] { 0.28 } else { -0.38 };
        sc += if ema20[t] > ema50[t] { 0.18 } else { -0.18 };
        let v = vol20[t];
        if v.is_finite() {
            if v < 0.14 {
                sc += 0.14
            } else if v > 0.26 {
                sc -= 0.32
            } else if v > 0.20 {
                sc -= 0.14
            }
        }
        let vx = p.vix[t];
        if vx.is_finite() {
            sc += if vx < 17.5 {
                0.22
            } else if vx < 23.0 {
                0.05
            } else if vx < 30.0 {
                -0.32
            } else {
                -0.72
            };
        }
        if breadth.is_finite() {
            if breadth >= 0.62 {
                sc += 0.20
            } else if breadth <= 0.35 {
                sc -= 0.24
            }
        }
        let raw = sc.clamp(-1.0, 1.0);
        smooth = if smooth.is_finite() { 0.55 * raw + 0.45 * smooth } else { raw };
        p.regime_score[t] = smooth;
        let below = px < sma200[t];
        p.regime[t] = if (vx.is_finite() && vx >= 32.0) || smooth <= -0.55 {
            Regime::Crisis
        } else if smooth <= -0.16 || (below && breadth.is_finite() && breadth < 0.45) {
            Regime::RiskOff
        } else if smooth >= 0.22 && (!vx.is_finite() || vx < 22.5) {
            Regime::RiskOn
        } else {
            Regime::Neutral
        };
    }
}

/// z-score cross-sezionale con winsorizzazione a +-3.
pub fn cross_z(vals: &[(usize, f64)]) -> Vec<(usize, f64)> {
    let n = vals.len();
    if n < 3 {
        return vals.iter().map(|(s, _)| (*s, 0.0)).collect();
    }
    let m = vals.iter().map(|x| x.1).sum::<f64>() / n as f64;
    let sd = (vals.iter().map(|x| (x.1 - m).powi(2)).sum::<f64>() / n as f64).sqrt();
    vals.iter().map(|(s, v)| (*s, if sd > 1e-12 { ((v - m) / sd).clamp(-3.0, 3.0) } else { 0.0 })).collect()
}

/// Componenti dello score (senza il modello, aggiunto da `refresh_model_component`).
fn compute_components(p: &mut Panel) {
    for t in 0..p.n_days() {
        let valid: Vec<usize> = (0..p.n_sym()).filter(|&s| p.tradable[s] && p.feat_valid(s, t)).collect();
        let col = |k: usize| -> Vec<(usize, f64)> { valid.iter().map(|&s| (s, p.feat[s][t][k])).collect() };
        let zs = |k: usize| cross_z(&col(k));
        let m12 = zs(f::MOM_12_1);
        let m6 = zs(f::MOM_6);
        let m3 = zs(f::MOM_3);
        let r1 = zs(f::R_1M);
        let r2 = zs(f::R2_126);
        let er = zs(f::ER20);
        let vo = zs(f::VOL60);
        let hi = zs(f::DD252);
        for i in 0..valid.len() {
            let s = valid[i];
            let cmp = &mut p.comp[s][t];
            cmp[c::M12] = m12[i].1;
            cmp[c::M6] = m6[i].1;
            cmp[c::M3] = m3[i].1;
            cmp[c::R1M] = r1[i].1;
            cmp[c::QUALITY] = 0.5 * (r2[i].1 + er[i].1);
            cmp[c::LOWVOL] = -vo[i].1;
            cmp[c::HIGH] = hi[i].1;
        }
    }
}

/// Momentum settoriale: ogni titolo eredita il momentum a 6 mesi dell'ETF settoriale con cui e'
/// piu' correlato (120 sedute, assegnazione aggiornata ogni 5 sedute, solo dati passati).
fn compute_industry(p: &mut Panel) {
    if p.sector_idx.is_empty() {
        return;
    }
    let tn = p.n_days();
    let ns = p.n_sym();
    const W: usize = 120;
    let lr: Vec<Vec<f64>> = (0..ns)
        .map(|s| {
            (0..tn)
                .map(|t| {
                    if t == 0 {
                        return 0.0;
                    }
                    let x = (p.last[s][t] / p.last[s][t - 1]).ln();
                    if x.is_finite() { x } else { 0.0 }
                })
                .collect()
        })
        .collect();
    let corr = |a: &[f64], b: &[f64]| -> f64 {
        let n = a.len() as f64;
        let (ma, mb) = (a.iter().sum::<f64>() / n, b.iter().sum::<f64>() / n);
        let (mut cv, mut va, mut vb) = (0.0, 0.0, 0.0);
        for i in 0..a.len() {
            cv += (a[i] - ma) * (b[i] - mb);
            va += (a[i] - ma).powi(2);
            vb += (b[i] - mb).powi(2);
        }
        if va > 0.0 && vb > 0.0 { cv / (va * vb).sqrt() } else { 0.0 }
    };
    let secs = p.sector_idx.clone();
    let mut assign: Vec<Option<usize>> = vec![None; ns];
    for t in W..tn {
        if (t - W) % 5 == 0 {
            for s in 0..ns {
                if !p.tradable[s] || !p.last[s][t + 1 - W].is_finite() {
                    continue;
                }
                if secs.contains(&s) {
                    assign[s] = Some(s);
                    continue;
                }
                let a = &lr[s][t + 1 - W..=t];
                let mut best: Option<(usize, f64)> = None;
                for &e in &secs {
                    let c0 = corr(a, &lr[e][t + 1 - W..=t]);
                    if c0 >= 0.3 && best.map(|b| c0 > b.1).unwrap_or(true) {
                        best = Some((e, c0));
                    }
                }
                assign[s] = best.map(|b| b.0);
            }
        }
        let vals: Vec<(usize, f64)> = (0..ns)
            .filter(|&s| p.tradable[s] && p.feat_valid(s, t))
            .filter_map(|s| assign[s].map(|e| (s, p.feat[e][t][f::MOM_6])))
            .filter(|x| x.1.is_finite())
            .collect();
        for (s, z) in cross_z(&vals) {
            p.comp[s][t][c::IND] = z;
        }
    }
}

/// Dopo l'addestramento del modello: z-score cross-sezionale del logit di p_rel.
pub fn refresh_model_component(p: &mut Panel) {
    for t in 0..p.n_days() {
        let vals: Vec<(usize, f64)> = (0..p.n_sym())
            .filter(|&s| p.tradable[s] && p.feat_valid(s, t))
            .map(|s| {
                let q = p.p_rel[s][t].clamp(1e-4, 1.0 - 1e-4);
                (s, (q / (1.0 - q)).ln())
            })
            .collect();
        for (s, z) in cross_z(&vals) {
            p.comp[s][t][c::MODEL] = z;
        }
    }
}

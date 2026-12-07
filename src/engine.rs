//! Motore di simulazione giornaliero, usato identico da backtest, calibrazione e paper trading.
//!
//! Sequenza per ogni giorno t (nessun look-ahead):
//!  1. apertura: esegue gli ordini decisi alla chiusura di t-1 (prima le vendite, poi gli acquisti)
//!  2. durante la seduta: controlla gli stop sul MINIMO del giorno (gap: eseguito all'apertura)
//!  3. aggiorna massimi e trailing stop con i dati di t
//!  4. chiusura: valorizza il portafoglio, valuta regime/ribilanciamento e genera ordini per t+1

use crate::config::{Costs, Params, Tax};
use crate::panel::{c, f, Panel, Regime};

#[derive(Clone, Debug)]
pub struct Pos {
    pub qty: f64,
    /// Costo fiscale complessivo (prezzo + commissioni).
    pub cost: f64,
    pub entry_t: usize,
    pub highest: f64,
    pub stop: f64,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Reason {
    Rebalance,
    Stop,
    Fast,
}

impl Reason {
    pub fn name(&self) -> &'static str {
        match self {
            Reason::Rebalance => "ribilanciamento",
            Reason::Stop => "stop di protezione",
            Reason::Fast => "entrata rapida (breakout)",
        }
    }
}

#[derive(Clone, Debug)]
pub struct Order {
    pub s: usize,
    /// Valore obiettivo della posizione (0 = chiudi).
    pub target_value: f64,
    pub priority: f64,
    pub reason: Reason,
    pub age: usize,
}

#[derive(Clone, Debug)]
pub struct Trade {
    pub s: usize,
    pub t: usize,
    pub buy: bool,
    pub qty: f64,
    pub price: f64,
    pub fee: f64,
    /// Solo vendite: guadagno al netto commissioni, prima delle tasse.
    pub pnl: f64,
    pub ret: f64,
    pub tax: f64,
    pub hold_days: usize,
    pub reason: Reason,
}

#[derive(Clone, Debug)]
pub struct Target {
    pub s: usize,
    pub weight: f64,
    pub score: f64,
}

#[derive(Clone, Debug, Default)]
pub struct BtResult {
    pub t0: usize,
    pub equity: Vec<f64>,
    pub exposure: Vec<f64>,
    pub bench: Vec<f64>,
    /// Costo fiscale del benchmark giorno per giorno: capitale iniziale + dividendi netti
    /// reinvestiti (che non vanno tassati una seconda volta alla vendita).
    pub bench_basis: Vec<f64>,
    pub trades: Vec<Trade>,
    pub fees: f64,
    pub taxes: f64,
    pub final_cash: f64,
    pub final_positions: Vec<(usize, Pos)>,
    pub pending: Vec<Order>,
    pub last_targets: Vec<Target>,
    pub loss_carry: f64,
    pub rebalances: usize,
    /// Vendite fiscali delle perdite eseguite.
    pub harvests: usize,
    /// Seduta dell'ultimo ribilanciamento (per `segnali`).
    pub last_rebal: Option<usize>,
}

/// Zainetto fiscale (minusvalenze compensabili).
#[derive(Default, Clone)]
struct Ledger {
    losses: Vec<(i32, f64)>,
}

impl Ledger {
    fn purge(&mut self, year: i32, carry: i32) {
        self.losses.retain(|(y, a)| year <= y + carry && *a > 1e-9);
    }
    /// Restituisce la tassa dovuta su un realizzo.
    fn realize(&mut self, year: i32, gain: f64, is_etf: bool, tax: &Tax) -> f64 {
        if !tax.enabled {
            return 0.0;
        }
        self.purge(year, tax.loss_carry_years);
        if gain < 0.0 {
            self.losses.push((year, -gain));
            return 0.0;
        }
        let mut taxable = gain;
        if !is_etf {
            for (_, a) in self.losses.iter_mut() {
                let u = a.min(taxable);
                *a -= u;
                taxable -= u;
                if taxable <= 0.0 {
                    break;
                }
            }
        }
        taxable.max(0.0) * tax.rate
    }
    /// Minusvalenze ancora utilizzabili nell'anno indicato (quelle scadute non contano).
    fn total(&self, year: i32, carry: i32) -> f64 {
        self.losses.iter().filter(|(y, _)| year <= y + carry).map(|x| x.1).sum()
    }
}

pub fn year_of(day: i64) -> i32 {
    use chrono::Datelike;
    chrono::DateTime::from_timestamp(day * 86_400, 0).map(|d| d.year()).unwrap_or(1970)
}

pub fn regime_of(p: &Params, pn: &Panel, t: usize) -> Regime {
    if p.regime_slow { pn.regime_slow[t] } else { pn.regime[t] }
}

pub fn regime_exposure(p: &Params, pn: &Panel, t: usize) -> f64 {
    if !p.use_regime {
        return p.max_exposure;
    }
    let r = regime_of(p, pn, t);
    let e = match r {
        Regime::RiskOn => 1.0,
        Regime::Neutral => p.exp_neutral,
        Regime::RiskOff => p.exp_risk_off,
        Regime::Crisis => p.exp_crisis,
    };
    e.min(p.max_exposure)
}

pub fn score(p: &Params, comp: &[f64; c::N]) -> f64 {
    p.w_mom_12_1 * comp[c::M12]
        + p.w_mom_6 * comp[c::M6]
        + p.w_mom_3 * comp[c::M3]
        + p.w_rev_1m * comp[c::R1M]
        + p.w_quality * comp[c::QUALITY]
        + p.w_low_vol * comp[c::LOWVOL]
        + p.w_model * comp[c::MODEL]
        + p.w_ind * comp[c::IND]
        + p.w_high * comp[c::HIGH]
}

/// Volatilita' annua realizzata (60 giorni) di un portafoglio con i pesi dati (usa `pn.log_ret` precalcolati).
fn portfolio_vol(pn: &Panel, t: usize, w: &[(usize, f64)]) -> f64 {
    let n = 60usize;
    if t < n + 1 || w.is_empty() {
        return f64::NAN;
    }
    let mut sum = 0.0;
    let mut sum_sq = 0.0;
    for d in t + 1 - n..=t {
        let mut r = 0.0;
        for &(s, wi) in w {
            r += wi * pn.log_ret[s][d];
        }
        sum += r;
        sum_sq += r * r;
    }
    let nf = n as f64;
    let mean = sum / nf;
    let var = ((sum_sq - nf * mean * mean) / (nf - 1.0)).max(0.0);
    var.sqrt() * 252f64.sqrt()
}

/// Rileva uno spike improvviso di volatilita' sul benchmark (Vol-of-Vol: RMS 10g / RMS 60g >= ratio).
pub fn bench_vol_spike(pn: &Panel, t: usize, ratio: f64) -> bool {
    if ratio <= 0.0 || !ratio.is_finite() || t < 61 {
        return false;
    }
    let Some(b) = pn.bench else { return false };
    let r10 = &pn.log_ret[b][t - 9..=t];
    let r60 = &pn.log_ret[b][t - 59..=t];
    let v10 = (r10.iter().map(|x| x * x).sum::<f64>() / 10.0).sqrt();
    let v60 = (r60.iter().map(|x| x * x).sum::<f64>() / 60.0).sqrt();
    v60 > 1e-6 && (v10 / v60) >= ratio
}

/// Limita ogni peso a `cap` ridistribuendo l'eccesso sugli altri (water-filling).
fn cap_weights(w: &mut [f64], cap: f64) {
    for _ in 0..20 {
        let excess: f64 = w.iter().map(|x| (x - cap).max(0.0)).sum();
        if excess <= 1e-12 {
            return;
        }
        let free: f64 = w.iter().filter(|x| **x < cap).sum();
        for x in w.iter_mut() {
            if *x > cap {
                *x = cap;
            }
        }
        if free <= 1e-12 {
            return;
        }
        let k = 1.0 + excess / free;
        for x in w.iter_mut() {
            if *x < cap {
                *x *= k;
            }
        }
    }
    for x in w.iter_mut() {
        *x = x.min(cap);
    }
}

/// Calcola il portafoglio obiettivo alla chiusura di t.
/// Finestra (sedute) per misurare quanto due titoli si muovono insieme.
const CORR_WIN: usize = 120;

/// Gruppi dinamici di titoli correlati (es. "energia", "banche"), ricalcolati a ogni
/// ribilanciamento dai rendimenti recenti, senza settori fissi. Ogni gruppo ha un tetto
/// che si adatta al mercato:
///   tetto = base x (1 + a x slancio relativo del gruppo) x (1 + b x sentimento di mercato)
/// slancio = momentum 6m medio del gruppo meno la mediana dell'universo;
/// sentimento = punteggio di regime (trend, VIX, ampiezza del mercato), in [-1, 1].
pub struct Groups<'a> {
    pn: &'a Panel,
    p: &'a Params,
    t: usize,
    enabled: bool,
    pub members: Vec<Vec<usize>>,
    /// Settore (indice dell'ETF settoriale) di ogni gruppo, se si raggruppa per settore.
    gkey: Vec<Option<usize>>,
    of: std::collections::HashMap<usize, usize>,
    med_mom6: f64,
}

impl<'a> Groups<'a> {
    pub fn new(pn: &'a Panel, p: &'a Params, t: usize) -> Self {
        let enabled = p.cluster_corr < 1.0 && t > CORR_WIN + 1;
        let mut m: Vec<f64> = (0..pn.n_sym())
            .filter(|&s| pn.tradable[s] && pn.feat_valid(s, t))
            .map(|s| pn.feat[s][t][f::MOM_6])
            .collect();
        m.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let med_mom6 = if m.is_empty() { 0.0 } else { m[m.len() / 2] };
        Groups { pn, p, t, enabled, members: vec![], gkey: vec![], of: Default::default(), med_mom6 }
    }

    #[inline]
    fn rets_of(&self, s: usize) -> Option<&'a [f64]> {
        let a = self.t + 1 - CORR_WIN;
        if !self.pn.last[s][a - 1].is_finite() {
            return None;
        }
        Some(&self.pn.log_ret[s][a..=self.t])
    }

    fn corr(a: &[f64], b: &[f64]) -> f64 {
        let n = a.len() as f64;
        let (ma, mb) = (a.iter().sum::<f64>() / n, b.iter().sum::<f64>() / n);
        let (mut c, mut va, mut vb) = (0.0, 0.0, 0.0);
        for i in 0..a.len() {
            let da = a[i] - ma;
            let db = b[i] - mb;
            c += da * db;
            va += da * da;
            vb += db * db;
        }
        if va > 0.0 && vb > 0.0 { c / (va * vb).sqrt() } else { 0.0 }
    }

    /// Settore di s: l'ETF settoriale piu' correlato (>= 0.3), l'ETF stesso se s e' un ETF settoriale.
    fn sector_of(&self, s: usize) -> Option<usize> {
        let secs = &self.pn.sector_idx;
        if secs.is_empty() {
            return None;
        }
        if secs.contains(&s) {
            return Some(s);
        }
        let rs = self.rets_of(s)?;
        let mut best: Option<(usize, f64)> = None;
        for &e in secs {
            if let Some(re) = self.rets_of(e) {
                let c = Self::corr(rs, re);
                if c >= 0.3 && best.map(|b| c > b.1).unwrap_or(true) {
                    best = Some((e, c));
                }
            }
        }
        best.map(|b| b.0)
    }

    /// Gruppo a cui appartiene s: per settore (se ci sono ETF settoriali), altrimenti
    /// correlazione con il "capofila" del gruppo >= soglia.
    fn find(&self, s: usize) -> Option<usize> {
        if !self.pn.sector_idx.is_empty() {
            let key = self.sector_of(s)?;
            return self.gkey.iter().position(|k| *k == Some(key));
        }
        let rs = self.rets_of(s)?;
        for g in 0..self.members.len() {
            let lead = self.members[g][0];
            if let Some(rl) = self.rets_of(lead) {
                if Self::corr(rs, rl) >= self.p.cluster_corr {
                    return Some(g);
                }
            }
        }
        None
    }

    /// Tetto (frazione del portafoglio) per un gruppo.
    pub fn cap(&self, members: &[usize]) -> f64 {
        let p = self.p;
        let mom = members.iter().map(|&s| self.pn.feat[s][self.t][f::MOM_6]).sum::<f64>() / members.len().max(1) as f64;
        let rel = (mom - self.med_mom6).clamp(-0.5, 1.0);
        let sent = self.pn.regime_score[self.t].clamp(-1.0, 1.0);
        (p.cluster_cap_base * (1.0 + p.cluster_cap_mom * rel).max(0.2) * (1.0 + p.cluster_cap_sent * sent).max(0.2)).clamp(0.10, 1.0)
    }

    fn cap_with(&self, members: &[usize], extra: usize) -> f64 {
        let p = self.p;
        let sum_mom: f64 = members.iter().map(|&s| self.pn.feat[s][self.t][f::MOM_6]).sum::<f64>() + self.pn.feat[extra][self.t][f::MOM_6];
        let mom = sum_mom / (members.len() + 1) as f64;
        let rel = (mom - self.med_mom6).clamp(-0.5, 1.0);
        let sent = self.pn.regime_score[self.t].clamp(-1.0, 1.0);
        (p.cluster_cap_base * (1.0 + p.cluster_cap_mom * rel).max(0.2) * (1.0 + p.cluster_cap_sent * sent).max(0.2)).clamp(0.10, 1.0)
    }

    /// Prova ad aggiungere s al portafoglio rispettando il numero massimo di titoli del suo gruppo.
    pub fn try_add(&mut self, s: usize) -> bool {
        // l'indice di riferimento e' gia' diversificato: non appartiene a nessun gruppo
        if !self.enabled || Some(s) == self.pn.bench {
            return true;
        }
        match self.find(s) {
            Some(g) => {
                let max_n = ((self.p.top_n as f64) * self.cap_with(&self.members[g], s)).round().max(1.0) as usize;
                if self.members[g].len() < max_n {
                    self.members[g].push(s);
                    self.of.insert(s, g);
                    true
                } else {
                    false
                }
            }
            None => {
                let key = if self.pn.sector_idx.is_empty() { None } else { self.sector_of(s) };
                self.members.push(vec![s]);
                self.gkey.push(key);
                self.of.insert(s, self.members.len() - 1);
                true
            }
        }
    }

    /// Riduce il peso dei gruppi oltre il loro tetto e sposta l'eccesso sugli altri gruppi.
    pub fn cap_group_weights(&self, sel: &[(usize, f64)], w: &mut [f64]) {
        if !self.enabled || self.members.len() < 1 {
            return;
        }
        let gid: Vec<usize> = sel.iter().map(|x| *self.of.get(&x.0).unwrap_or(&usize::MAX)).collect();
        let caps: Vec<f64> = self.members.iter().map(|m| self.cap(m)).collect();
        for _ in 0..12 {
            let mut gw = vec![0.0; self.members.len()];
            for (i, &g) in gid.iter().enumerate() {
                if g != usize::MAX {
                    gw[g] += w[i];
                }
            }
            let mut excess = 0.0;
            for (i, &g) in gid.iter().enumerate() {
                if g != usize::MAX && gw[g] > caps[g] + 1e-12 {
                    let nw = w[i] * caps[g] / gw[g];
                    excess += w[i] - nw;
                    w[i] = nw;
                }
            }
            if excess < 1e-9 {
                return;
            }
            // riceventi: titoli di gruppi sotto il tetto e sotto il peso massimo individuale
            let recv: f64 = (0..w.len())
                .filter(|&i| (gid[i] == usize::MAX || gw[gid[i]] < caps[gid[i]] - 1e-12) && w[i] < self.p.max_weight)
                .map(|i| w[i])
                .sum();
            if recv <= 1e-12 {
                return; // tutti i gruppi saturi: il resto va al core o resta liquidita'
            }
            let k = excess / recv;
            for i in 0..w.len() {
                if (gid[i] == usize::MAX || gw[gid[i]] < caps[gid[i]] - 1e-12) && w[i] < self.p.max_weight {
                    w[i] = (w[i] * (1.0 + k)).min(self.p.max_weight);
                }
            }
        }
    }
}

/// Descrizione dei gruppi di un portafoglio (per `segnali`): (titoli, peso totale, tetto).
pub fn describe_groups(pn: &Panel, p: &Params, t: usize, tg: &[Target]) -> Vec<(Vec<usize>, f64, f64)> {
    let mut sorted: Vec<&Target> = tg.iter().filter(|x| pn.tradable[x.s] && !pn.is_haven[x.s]).collect();
    sorted.sort_by(|a, b| b.weight.partial_cmp(&a.weight).unwrap_or(std::cmp::Ordering::Equal));
    let mut gp = p.clone();
    if gp.cluster_corr >= 1.0 {
        gp.cluster_corr = 0.7;
    }
    gp.top_n = 1000; // qui raggruppa soltanto, senza escludere
    let mut g = Groups::new(pn, &gp, t);
    for x in &sorted {
        g.try_add(x.s);
    }
    g.members
        .iter()
        .map(|m| {
            let w: f64 = m.iter().map(|s| tg.iter().find(|x| x.s == *s).map(|x| x.weight).unwrap_or(0.0)).sum();
            (m.clone(), w, if p.cluster_corr < 1.0 { g.cap(m) } else { 1.0 })
        })
        .collect()
}

/// Crash guard: macchina a stati giorno per giorno (stesso risultato in backtest, paper e segnali).
/// Attivazione: benchmark -crash_drop in 10 sedute oppure VIX >= crash_vix.
/// Disattivazione: benchmark di nuovo positivo su 10 sedute e VIX < 85% della soglia.
pub fn crash_step(pn: &Panel, p: &Params, t: usize, was_on: bool) -> bool {
    if !p.crash_guard {
        return false;
    }
    let b = match pn.bench {
        Some(b) => b,
        None => return false,
    };
    if t < 10 {
        return false;
    }
    let (a, c) = (pn.last[b][t - 10], pn.last[b][t]);
    let r10 = if a.is_finite() && c.is_finite() && a > 0.0 { c / a - 1.0 } else { 0.0 };
    let vix = pn.vix[t];
    let trig = r10 <= -p.crash_drop || (vix.is_finite() && vix >= p.crash_vix);
    if trig {
        return true;
    }
    if was_on {
        let calm = !vix.is_finite() || vix < 0.85 * p.crash_vix;
        return !(r10 > 0.0 && calm);
    }
    false
}

/// Stato del crash guard alla seduta t, ricostruito dall'inizio della storia.
pub fn crash_state_at(pn: &Panel, p: &Params, t: usize) -> bool {
    let mut on = false;
    for k in 0..=t.min(pn.n_days().saturating_sub(1)) {
        on = crash_step(pn, p, k, on);
    }
    on
}

/// Contesto del portafoglio al momento della decisione.
#[derive(Clone, Copy, Debug)]
pub struct Ctx {
    /// Drawdown attuale dal massimo (<= 0).
    pub dd: f64,
    /// Moltiplicatore dell'esposizione dalla curva dei profitti (1 = neutro).
    pub eq_factor: f64,
    /// Quota del portafoglio titoli spostata sull'indice (dual momentum della strategia).
    pub core_shift: f64,
}


/// Numero di conferme indipendenti (verifica incrociata) che un titolo e' in un buon momento:
/// 1 trend lungo (sopra SMA200), 2 momentum 6m positivo, 3 forza relativa 3m vs benchmark,
/// 4 modello P(rel) > 50%, 5 trend medio (EMA20 > EMA50), 6 MACD positivo,
/// 7 trend "pulito" (efficiency ratio >= 0.25).
pub const N_CONFIRM: usize = 7;

pub fn confirmations(pn: &Panel, s: usize, t: usize) -> [bool; N_CONFIRM] {
    let fe = &pn.feat[s][t];
    let bench_m3 = pn.bench.map(|b| pn.feat[b][t][f::MOM_3]).filter(|x| x.is_finite()).unwrap_or(0.0);
    let sm = pn.sma200[s][t];
    [
        sm.is_finite() && pn.close[s][t] > sm,
        fe[f::MOM_6] > 0.0,
        fe[f::MOM_3] > bench_m3,
        pn.p_rel[s][t] > 0.5,
        fe[f::EMA_GAP] > 0.0,
        fe[f::MACD] > 0.0,
        fe[f::ER20] >= 0.25,
    ]
}

pub fn n_confirm(pn: &Panel, s: usize, t: usize) -> usize {
    confirmations(pn, s, t).iter().filter(|x| **x).count()
}

/// `held[s]` = guadagno latente (frazione) della posizione aperta su s, NaN se non posseduto.
pub fn targets(pn: &Panel, p: &Params, t: usize, held: &[f64], blocked: &[bool], ctx: Ctx) -> Vec<Target> {
    let equity_dd = ctx.dd;
    let mut cand: Vec<(usize, f64)> = Vec::new();
    for s in 0..pn.n_sym() {
        if !pn.tradable[s] || pn.is_haven[s] || blocked[s] || !pn.feat_valid(s, t) {
            continue;
        }
        if p.trend_filter {
            let sm = pn.sma200[s][t];
            if !(sm.is_finite() && pn.close[s][t] > sm) {
                continue;
            }
        }
        let sc = score(p, &pn.comp[s][t]);
        if !(sc.is_finite() && sc >= p.min_score) {
            continue;
        }
        // filtro anti-estensione (Buffett/Marks/Minervini): evita nuove entrate su titoli parabolici sopra SMA200
        if p.max_ext_sma200 > 0.0 && !held[s].is_finite() {
            let ext = pn.feat[s][t][f::TREND200];
            if ext.is_finite() && ext > p.max_ext_sma200 {
                continue;
            }
        }
        // filtro liquidita' dinamico (controvalore medio 20 sedute): solo nuove entrate
        if p.min_dollar_vol > 0.0 && !held[s].is_finite() {
            let dv20 = pn.dollar_vol20[s][t];
            if !(dv20.is_finite() && dv20 >= p.min_dollar_vol) {
                continue;
            }
        }
        // verifica incrociata: le nuove entrate richiedono abbastanza conferme indipendenti
        if p.min_confirm > 0 && !held[s].is_finite() && n_confirm(pn, s, t) < p.min_confirm {
            continue;
        }
        cand.push((s, sc));
    }
    cand.sort_by(|a, b| b.1.partial_cmp(&a.1).unwrap_or(std::cmp::Ordering::Equal));
    let keep_rank = ((p.top_n as f64) * p.hold_buffer).ceil() as usize;
    let mut sel: Vec<(usize, f64)> = Vec::new();
    let mut groups = Groups::new(pn, p, t);
    // prima i titoli gia' posseduti ancora abbastanza forti (isteresi = meno turnover)
    for (rank, &(s, sc)) in cand.iter().enumerate() {
        // tenuta fiscalmente consapevole: piu' guadagno latente = piu' tolleranza sul rank
        let kr = keep_rank as f64 * (1.0 + p.tax_hold * held[s].max(0.0).min(3.0));
        if held[s].is_finite() && (rank as f64) < kr && sel.len() < p.top_n && groups.try_add(s) {
            sel.push((s, sc));
        }
    }
    for &(s, sc) in &cand {
        if sel.len() >= p.top_n {
            break;
        }
        if !sel.iter().any(|x| x.0 == s) && groups.try_add(s) {
            sel.push((s, sc));
        }
    }
    let mut out: Vec<Target> = Vec::new();
    if !sel.is_empty() {
        let mut w: Vec<f64> = sel
            .iter()
            .map(|&(s, sc)| {
                let vol = pn.feat[s][t][f::VOL60].exp().max(0.05);
                let mut x = (p.score_power * sc.clamp(-3.0, 3.0)).exp() / vol.powf(p.vol_power);
                // convinzione: piu' conferme indipendenti = posizione piu' grande
                if p.conv_k > 0.0 {
                    let c = n_confirm(pn, s, t) as f64 / N_CONFIRM as f64;
                    x *= (1.0 + p.conv_k * (c - 0.5)).max(0.1);
                }
                // pyramiding: piu' capitale ai titoli gia' in forte guadagno e ancora selezionati
                if p.pyr_trigger > 0.0 && held[s].is_finite() && held[s] >= p.pyr_trigger {
                    x *= 1.0 + p.pyr_boost;
                }
                x
            })
            .collect();
        let sum: f64 = w.iter().sum();
        for x in w.iter_mut() {
            *x /= sum;
        }
        // Blending opzionale con Hierarchical Risk Parity (HRP, PyPortfolioOpt / Riskfolio-Lib).
        if p.hrp_blend > 0.0 && sel.len() >= 2 {
            let syms: Vec<usize> = sel.iter().map(|x| x.0).collect();
            let wh = hrp_weights_panel(pn, t, &syms, 120);
            let a = p.hrp_blend.clamp(0.0, 1.0);
            for (wi, hi) in w.iter_mut().zip(&wh) {
                *wi = (1.0 - a) * *wi + a * *hi;
            }
            let s2: f64 = w.iter().sum();
            if s2 > 1e-12 {
                for x in w.iter_mut() {
                    *x /= s2;
                }
            }
        }
        // Con pochi titoli il cap lascia una parte in liquidita' (prudenza voluta).
        cap_weights(&mut w, p.max_weight);
        // Tetto dinamico per gruppo di titoli correlati (slancio + sentimento di mercato).
        groups.cap_group_weights(&sel, &mut w);
        let mut expo = regime_exposure(p, pn, t);
        if p.target_vol > 0.0 {
            let pw: Vec<(usize, f64)> = sel.iter().zip(&w).map(|(a, b)| (a.0, *b)).collect();
            let pv = portfolio_vol(pn, t, &pw);
            if pv.is_finite() && pv > 1e-6 {
                expo = expo.min(p.target_vol / pv);
            }
        }
        if p.dd_brake > 0.0 && equity_dd < -p.dd_brake {
            expo *= 0.5;
        }
        if p.vol_spike_cut > 0.0 && bench_vol_spike(pn, t, p.vol_spike_cut) {
            expo *= 0.5;
        }
        expo *= ctx.eq_factor;
        expo = expo.clamp(0.0, p.max_exposure);
        let cw = p.core_weight + (1.0 - p.core_weight) * ctx.core_shift;
        let budget = 1.0 - cw;
        for (i, &(s, sc)) in sel.iter().enumerate() {
            out.push(Target { s, weight: w[i] * expo * budget, score: sc });
        }
    }
    // Core nell'indice (fisso + spostamento da dual momentum), scalato dal regime.
    let cw = p.core_weight + (1.0 - p.core_weight) * ctx.core_shift;
    if cw > 0.0 {
        if let Some(b) = pn.bench {
            if pn.feat_valid(b, t) {
                let mut e = regime_exposure(p, pn, t);
                if p.dd_brake > 0.0 && equity_dd < -p.dd_brake {
                    e *= 0.5;
                }
                let add = cw * e * ctx.eq_factor;
                match out.iter_mut().find(|x| x.s == b) {
                    Some(x) => x.weight += add,
                    None => out.push(Target { s: b, weight: add, score: 0.0 }),
                }
            }
        }
    }
    // Core: la quota consentita dal regime ma non assegnata ai titoli va nell'indice.
    if p.core_fill > 0.0 {
        if let Some(b) = pn.bench {
            if pn.feat_valid(b, t) {
                let mut cap = regime_exposure(p, pn, t) * ctx.eq_factor;
                if p.dd_brake > 0.0 && equity_dd < -p.dd_brake {
                    cap *= 0.5;
                }
                let used: f64 = out.iter().map(|x| x.weight).sum();
                let fill = (cap - used).max(0.0) * p.core_fill;
                if fill > 0.02 {
                    match out.iter_mut().find(|x| x.s == b) {
                        Some(x) => x.weight += fill,
                        None => out.push(Target { s: b, weight: fill, score: 0.0 }),
                    }
                }
            }
        }
    }
    // Beni rifugio per la quota non investita.
    if p.safe_haven {
        let used: f64 = out.iter().map(|x| x.weight).sum();
        let free = (1.0 - used).min(p.safe_haven_max);
        if free > 0.05 {
            let mut hv: Vec<(usize, f64)> = (0..pn.n_sym())
                .filter(|&s| pn.is_haven[s] && !blocked[s] && pn.feat_valid(s, t))
                .filter(|&s| {
                    let sm = pn.sma200[s][t];
                    sm.is_finite() && pn.close[s][t] > sm && pn.feat[s][t][f::MOM_3] > 0.0
                })
                .map(|s| (s, pn.feat[s][t][f::MOM_6]))
                .collect();
            hv.sort_by(|a, b| b.1.partial_cmp(&a.1).unwrap_or(std::cmp::Ordering::Equal));
            hv.truncate(2);
            let k = hv.len();
            for (s, m) in hv {
                out.push(Target { s, weight: free / k as f64, score: m });
            }
        }
    }
    out
}

/// Ensemble: media dei portafogli obiettivo di piu' set di parametri (riduce la varianza
/// dovuta alla scelta di un singolo "ottimo" fortunato).
pub fn targets_multi(pn: &Panel, p: &Params, ens: &[Params], t: usize, held: &[f64], blocked: &[bool], ctx: Ctx) -> Vec<Target> {
    if ens.is_empty() {
        return targets(pn, p, t, held, blocked, ctx);
    }
    let k = (ens.len() + 1) as f64;
    let mut w = vec![0.0; pn.n_sym()];
    let mut sc = vec![0.0; pn.n_sym()];
    let mut cnt = vec![0usize; pn.n_sym()];
    // peso massimo assegnato a ogni titolo da un singolo membro: rispetta gia' il tetto
    // individuale, i tetti di gruppo e le quote di core e beni rifugio di quel membro
    let mut mx = vec![0.0f64; pn.n_sym()];
    for q in std::iter::once(p).chain(ens.iter()) {
        for x in targets(pn, q, t, held, blocked, ctx) {
            w[x.s] += x.weight / k;
            sc[x.s] += x.score;
            cnt[x.s] += 1;
            mx[x.s] = mx[x.s].max(x.weight);
        }
    }
    // Consolidamento: le quote troppo piccole (poco consenso nell'ensemble) non valgono
    // commissioni e frazioni di azione; il loro peso va proporzionalmente agli altri titoli.
    let total: f64 = w.iter().sum();
    let mut keep: Vec<usize> = (0..pn.n_sym()).filter(|&s| w[s] >= MIN_ENS_WEIGHT).collect();
    if keep.is_empty() {
        keep = (0..pn.n_sym()).filter(|&s| w[s] > 1e-6).collect();
    }
    // Il peso scartato viene ridistribuito in proporzione, ma nessun titolo puo' superare il peso
    // massimo che gli ha dato un membro: prima un riscalamento uniforme poteva raddoppiare
    // il tetto individuale (es. 0.10 -> 0.20). Quello che non trova posto resta liquidita'.
    let mut ww: Vec<f64> = keep.iter().map(|&s| w[s]).collect();
    let mut free = total - ww.iter().sum::<f64>();
    for _ in 0..20 {
        if free <= 1e-12 {
            break;
        }
        let room: f64 = keep.iter().zip(&ww).filter(|(&s, &x)| x < mx[s] - 1e-12).map(|(_, &x)| x).sum();
        if room <= 1e-12 {
            break;
        }
        let f = free / room;
        free = 0.0;
        for (i, &s) in keep.iter().enumerate() {
            if ww[i] < mx[s] - 1e-12 {
                let nw = ww[i] * (1.0 + f);
                if nw > mx[s] {
                    free += nw - mx[s];
                    ww[i] = mx[s];
                } else {
                    ww[i] = nw;
                }
            }
        }
    }
    keep.iter()
        .zip(ww)
        .map(|(&s, wt)| Target { s, weight: wt, score: sc[s] / cnt[s] as f64 })
        .collect()
}

/// Peso minimo di un titolo nel portafoglio ensemble.
pub const MIN_ENS_WEIGHT: f64 = 0.03;

pub struct Sim<'a> {
    pub pn: &'a Panel,
    pub p: &'a Params,
    /// Membri aggiuntivi dell'ensemble (vuoto = strategia singola).
    pub ens: &'a [Params],
    /// Titoli esclusi (sotto-universo per il bagging della calibrazione). Vuoto = nessuno.
    pub excl: &'a [bool],
    /// Liquida tutto alla chiusura dell'ultimo giorno (commissioni, slippage e tasse sulle
    /// plusvalenze latenti): valore realmente incassabile, confrontabile con il benchmark tassato.
    pub liquidate: bool,
    pub costs: &'a Costs,
    pub tax: &'a Tax,
}

impl<'a> Sim<'a> {
    fn exec_price(&self, px: f64, buy: bool) -> f64 {
        let slip = self.costs.slippage_bps / 10_000.0;
        if buy { px * (1.0 + slip) } else { px * (1.0 - slip) }
    }

    fn round_qty(&self, q: f64) -> f64 {
        if self.costs.whole_shares { q.floor() } else { (q * 1e6).floor() / 1e6 }
    }

    /// Arrotonda una quantita' in unita' rettificate al numero di azioni REALI (prezzo quotato =
    /// rettificato / f): con azioni intere q_reali = floor(q * f), poi riportate in unita' rettificate.
    fn round_units(&self, q: f64, f: f64) -> f64 {
        if self.costs.whole_shares { (q * f + 1e-9).floor() / f } else { (q * 1e6).floor() / 1e6 }
    }

    /// Esegue la simulazione su [t0, t1). Con `emit_final` genera anche gli ordini per il giorno dopo t1-1.
    pub fn run(&self, t0: usize, t1: usize, capital: f64) -> BtResult {
        self.run_schedule(t0, t1, capital, &[])
    }

    /// Come `run`, ma i parametri cambiano nel tempo: dalla seduta `t` di ogni voce di `schedule` in poi si
    /// usano i suoi parametri ed ensemble (simulazione che impara: ricalibrazioni successive senza
    /// liquidare il portafoglio tra un periodo e l'altro).
    pub fn run_schedule(&self, t0: usize, t1: usize, capital: f64, schedule: &[(usize, Params, Vec<Params>)]) -> BtResult {
        let pn = self.pn;
        let mut p: &Params = self.p;
        let mut ens: &[Params] = self.ens;
        for (ts, sp, se) in schedule {
            if *ts <= t0 {
                p = sp;
                ens = se;
            }
        }
        let ns = pn.n_sym();
        let t1 = t1.min(pn.n_days());
        let mut res = BtResult { t0, ..Default::default() };
        if t0 >= t1 {
            return res;
        }
        let cap_len = t1 - t0;
        res.equity.reserve(cap_len);
        res.exposure.reserve(cap_len);
        res.bench.reserve(cap_len);
        res.bench_basis.reserve(cap_len);
        let mut cash = capital;
        let mut pos: Vec<Option<Pos>> = vec![None; ns];
        let mut ledger = Ledger::default();
        let mut pending: Vec<Order> = Vec::new();
        let base_block: Vec<bool> = if self.excl.len() == ns { self.excl.to_vec() } else { vec![false; ns] };
        let mut blocked = base_block.clone();
        let mut cooldown_until: Vec<usize> = vec![0; ns];
        let mut stop_days: Vec<usize> = Vec::new();
        let mut sl_guard_until: usize = 0;
        let mut last_rebal: Option<usize> = None;
        let mut last_expo_reg = 1.0;
        let mut peak = capital;
        let mut last_targets: Vec<Target> = Vec::new();
        // curva dei profitti, freno drawdown giornaliero, entrate rapide
        let mut eq_hist: Vec<f64> = Vec::with_capacity(cap_len);
        let mut last_eq_factor = 1.0;
        let mut brake_on = false;
        let mut rel_on = false;
        let mut fast_count = 0usize;
        let mut last_cut = f64::INFINITY;
        let mut crash_on = if t0 > 0 { crash_state_at(pn, p, t0 - 1) } else { false };

        // benchmark buy & hold (frazionario, commissione d'ingresso)
        let bidx = pn.bench;
        let mut bench_units = 0.0;
        let mut bench_cash = capital;
        let mut bench_basis = capital;

        for t in t0..t1 {
            if let Some((_, sp, se)) = schedule.iter().find(|x| x.0 == t && t > t0) {
                p = sp;
                ens = se;
            }
            let year = year_of(pn.days[t]);
            // --- benchmark ---
            if let Some(b) = bidx {
                if bench_units == 0.0 && pn.has_bar(b, t) {
                    let px = self.exec_price(pn.open[b][t], true);
                    let fee = self.costs.fee(capital);
                    bench_units = (capital - fee) / px;
                    bench_cash = 0.0;
                }
                let v = bench_cash + bench_units * pn.last[b][t].max(0.0);
                res.bench.push(if v.is_finite() { v } else { capital });
                res.bench_basis.push(bench_basis);
            }

            // --- 0. dividendi dello stacco di oggi: spettano a chi possedeva il titolo alla chiusura
            //        di ieri (prima di eseguire gli ordini di oggi). Il prezzo rettificato include il
            //        dividendo lordo reinvestito: si paga la tassa e il lordo entra nel costo fiscale,
            //        cosi' alla vendita non viene tassato una seconda volta come plusvalenza.
            if t > t0 {
                for s in 0..ns {
                    let dv = pn.div[s][t];
                    if dv > 0.0 && dv < 1.0 {
                        let mut empty_pos = false;
                        if let Some(ps) = pos[s].as_mut() {
                            let prev = pn.last[s][t - 1];
                            if prev.is_finite() && prev > 0.0 && ps.qty > 0.0 {
                                let gross = dv * ps.qty * prev;
                                ps.cost += gross;
                                if self.tax.enabled && self.tax.dividend_rate > 0.0 {
                                    let tx = self.tax.dividend_rate * gross;
                                    // la tassa si paga con la liquidita'; se non basta (portafoglio
                                    // investito al 100%) si cede la parte mancante della posizione,
                                    // come un reinvestimento solo del dividendo netto
                                    let from_cash = tx.min(cash.max(0.0));
                                    cash -= from_cash;
                                    let rest = tx - from_cash;
                                    if rest > 0.0 {
                                        let px = (prev * (1.0 - dv)).max(1e-12);
                                        let q = (rest / px).min(ps.qty);
                                        ps.cost *= (1.0 - q / ps.qty).max(0.0);
                                        ps.qty -= q;
                                        if ps.qty <= 1e-9 {
                                            empty_pos = true;
                                        }
                                    }
                                    res.taxes += tx;
                                }
                            }
                        }
                        if empty_pos {
                            pos[s] = None;
                        }
                    }
                }
                if let Some(b) = bidx {
                    let dv = pn.div[b][t];
                    if dv > 0.0 && bench_units > 0.0 && self.tax.enabled {
                        // dividendo lordo = dv * valore alla chiusura precedente; reinvestito al netto
                        let prev = pn.last[b][t - 1];
                        if prev.is_finite() && prev > 0.0 {
                            bench_basis += (1.0 - self.tax.dividend_rate) * dv * bench_units * prev;
                        }
                        bench_units *= 1.0 - self.tax.dividend_rate * dv;
                        // il valore registrato oggi deve gia' riflettere la tassa
                        if let (Some(last), Some(lb)) = (res.bench.last_mut(), res.bench_basis.last_mut()) {
                            *last = bench_cash + bench_units * pn.last[b][t].max(0.0);
                            *lb = bench_basis;
                        }
                    }
                }
            }

            // --- 0b. vendita fiscale delle perdite (decisa sulla chiusura di ieri, eseguita
            //         all'apertura di oggi): vendi e ricompra subito, la minusvalenza entra nello
            //         zainetto e compensa le plusvalenze future; quantita' invariata, costo fiscale
            //         riportato al prezzo attuale; paga due commissioni e due volte lo slippage.
            if p.harvest_loss > 0.0 && self.tax.enabled && t > t0 {
                for s in 0..ns {
                    if pending.iter().any(|o| o.s == s && o.target_value <= 0.0) {
                        continue;
                    }
                    let (qty, cost) = match pos[s].as_ref() {
                        Some(ps) => (ps.qty, ps.cost),
                        None => continue,
                    };
                    let prev = pn.last[s][t - 1];
                    let open = pn.open[s][t];
                    if !(prev.is_finite() && open.is_finite() && open > 0.0 && pn.has_bar(s, t) && cost > 0.0) {
                        continue;
                    }
                    if qty * prev / cost - 1.0 >= -p.harvest_loss {
                        continue;
                    }
                    let sell_px = self.exec_price(open, false);
                    let buy_px = self.exec_price(open, true);
                    let n_sell = qty * sell_px;
                    let n_buy = qty * buy_px;
                    let f1 = self.costs.fee(n_sell);
                    let f2 = self.costs.fee(n_buy);
                    let loss = n_sell - f1 - cost;
                    if loss >= 0.0 || cash + n_sell - f1 - n_buy - f2 < 0.0 {
                        continue;
                    }
                    let _ = ledger.realize(year, loss, pn.is_etf[s], self.tax);
                    cash += n_sell - f1 - n_buy - f2;
                    res.fees += f1 + f2;
                    if let Some(ps) = pos[s].as_mut() {
                        ps.cost = n_buy + f2;
                    }
                    res.harvests += 1;
                }
            }

            // --- 1. esecuzione ordini all'apertura ---
            if !pending.is_empty() {
                let mut sells: Vec<Order> = Vec::new();
                let mut buys: Vec<Order> = Vec::new();
                let mut keep: Vec<Order> = Vec::new();
                for mut o in pending.drain(..) {
                    if !pn.has_bar(o.s, t) || !pn.open[o.s][t].is_finite() {
                        o.age += 1;
                        if o.age <= 5 {
                            keep.push(o);
                        }
                        continue;
                    }
                    let cur = pos[o.s].as_ref().map(|x| x.qty).unwrap_or(0.0) * pn.open[o.s][t];
                    if o.target_value < cur - 1e-9 {
                        sells.push(o);
                    } else if o.target_value > cur + 1e-9 {
                        buys.push(o);
                    }
                }
                for o in sells {
                    let s = o.s;
                    let open = pn.open[s][t];
                    if let Some(ps) = pos[s].as_ref() {
                        let min_ord = self.costs.min_order_value.max(0.0);
                        let q = if o.target_value <= 0.0 || (min_ord > 0.0 && o.target_value < min_ord) {
                            ps.qty
                        } else {
                            let trim_q = self.round_units(((ps.qty * open - o.target_value) / open).max(0.0), pn.adj(s, t)).min(ps.qty);
                            if min_ord > 0.0 && trim_q * open < min_ord { 0.0 } else { trim_q }
                        };
                        if q > 0.0 {
                            let px = self.exec_price(open, false);
                            self.sell(&mut pos, &mut cash, &mut ledger, &mut res, s, t, q, px, year, o.reason);
                        }
                    }
                }
                buys.sort_by(|a, b| b.priority.partial_cmp(&a.priority).unwrap_or(std::cmp::Ordering::Equal));
                for o in buys {
                    let s = o.s;
                    let open = pn.open[s][t];
                    let px = self.exec_price(open, true);
                    let cur = pos[s].as_ref().map(|x| x.qty).unwrap_or(0.0) * open;
                    let want = (o.target_value - cur).min(cash);
                    if want <= 0.0 {
                        continue;
                    }
                    let fa = pn.adj(s, t);
                    let mut q = self.round_units(want / (px * (1.0 + self.costs.commission_pct)), fa);
                    while q > 0.0 && q * px + self.costs.fee(q * px) > cash {
                        // un'azione reale in meno = 1/f unita' rettificate
                        q = if self.costs.whole_shares { self.round_units(q - 1.0 / fa, fa) } else { self.round_qty(q * 0.995) };
                    }
                    if q <= 0.0 {
                        continue;
                    }
                    let notional = q * px;
                    if self.costs.min_order_value > 0.0 && notional < self.costs.min_order_value {
                        continue;
                    }
                    let fee = self.costs.fee(notional);
                    // evita ordini minuscoli dove la commissione minima pesa troppo
                    if fee > 0.02 * notional {
                        continue;
                    }
                    cash -= notional + fee;
                    res.fees += fee;
                    let atr_prev = if t > 0 { pn.atr[s][t - 1] } else { f64::NAN };
                    match pos[s].as_mut() {
                        Some(ps) => {
                            ps.qty += q;
                            ps.cost += notional + fee;
                        }
                        None => {
                            let mut stop = if p.atr_stop_mult > 0.0 && atr_prev.is_finite() {
                                px - p.atr_stop_mult * atr_prev
                            } else {
                                0.0
                            };
                            if p.cat_stop > 0.0 {
                                stop = stop.max(px * (1.0 - p.cat_stop));
                            }
                            pos[s] = Some(Pos { qty: q, cost: notional + fee, entry_t: t, highest: px, stop });
                        }
                    }
                    res.trades.push(Trade {
                        s,
                        t,
                        buy: true,
                        qty: q,
                        price: px,
                        fee,
                        pnl: 0.0,
                        ret: 0.0,
                        tax: 0.0,
                        hold_days: 0,
                        reason: o.reason,
                    });
                }
                pending = keep;
            }

            // --- 2. stop intraday ---
            let mut stopped_today = vec![false; 0];
            for s in 0..ns {
                let (hit, stop) = match pos[s].as_ref() {
                    Some(ps) if ps.stop > 0.0 && pn.has_bar(s, t) => (pn.low[s][t] <= ps.stop, ps.stop),
                    _ => (false, 0.0),
                };
                if hit {
                    let px = self.exec_price(pn.open[s][t].min(stop), false);
                    let q = pos[s].as_ref().unwrap().qty;
                    self.sell(&mut pos, &mut cash, &mut ledger, &mut res, s, t, q, px, year, Reason::Stop);
                    blocked[s] = true;
                    if p.stop_cooldown_days > 0 {
                        cooldown_until[s] = t.saturating_add(p.stop_cooldown_days);
                    }
                    if p.stoploss_guard_n > 0 {
                        stop_days.push(t);
                        let win_start = t.saturating_sub(20);
                        stop_days.retain(|&d| d >= win_start);
                        if stop_days.len() >= p.stoploss_guard_n {
                            sl_guard_until = sl_guard_until.max(t.saturating_add(10));
                        }
                    }
                    if stopped_today.is_empty() {
                        stopped_today = vec![false; ns];
                    }
                    stopped_today[s] = true;
                    pending.retain(|o| o.s != s);
                }
            }

            // --- 3. aggiornamento massimi e stop di protezione (valgono da domani) ---
            for s in 0..ns {
                if let Some(ps) = pos[s].as_mut() {
                    if !pn.has_bar(s, t) {
                        continue;
                    }
                    ps.highest = ps.highest.max(pn.high[s][t]);
                    let avg = if ps.qty > 0.0 { ps.cost / ps.qty } else { 0.0 };
                    // trailing ATR (stretto)
                    if p.atr_stop_mult > 0.0 {
                        let a = pn.atr[s][t];
                        if a.is_finite() && a > 0.0 {
                            ps.stop = ps.stop.max(ps.highest - p.atr_stop_mult * a);
                        }
                    }
                    // stop anti-catastrofe (largo, dal prezzo medio)
                    if p.cat_stop > 0.0 && avg > 0.0 {
                        ps.stop = ps.stop.max(avg * (1.0 - p.cat_stop));
                    }
                    // blocco guadagni: dopo un grande rialzo il trailing largo protegge il profitto
                    if p.lock_trigger > 0.0 && avg > 0.0 && ps.highest >= avg * (1.0 + p.lock_trigger) {
                        ps.stop = ps.stop.max(ps.highest * (1.0 - p.lock_trail));
                    }
                    // trailing breakeven stop: dopo +X% alza lo stop almeno in pari (costo medio)
                    if p.breakeven_trigger > 0.0 && avg > 0.0 && ps.highest / avg - 1.0 >= p.breakeven_trigger {
                        ps.stop = ps.stop.max(avg);
                    }
                }
            }

            // --- 4. valorizzazione in chiusura ---
            let mut invested = 0.0;
            for s in 0..ns {
                if let Some(ps) = pos[s].as_ref() {
                    let px = pn.last[s][t];
                    if px.is_finite() {
                        invested += ps.qty * px;
                    }
                }
            }
            let equity = cash + invested;
            res.equity.push(equity);
            res.exposure.push(if equity > 0.0 { invested / equity } else { 0.0 });
            peak = peak.max(equity);
            let dd = equity / peak - 1.0;

            // --- 5. decisione ---
            eq_hist.push(equity);
            let mut eq_factor = if p.eq_curve_ma > 0 && eq_hist.len() > p.eq_curve_ma {
                let n = p.eq_curve_ma;
                let ma = eq_hist[eq_hist.len() - n..].iter().sum::<f64>() / n as f64;
                if equity < ma { p.eq_curve_cut } else { 1.0 }
            } else {
                1.0
            };
            // StoplossGuard globale (stile Freqtrade): troppi stop-loss recenti -> dimezza esposizione
            if p.stoploss_guard_n > 0 && t < sl_guard_until {
                eq_factor *= 0.5;
            }
            let expo_reg = regime_exposure(p, pn, t);
            let due = match last_rebal {
                None => true,
                Some(lr) => t - lr >= p.rebalance_days,
            };
            let mut regime_worse = p.regime_trigger && expo_reg < last_expo_reg - 0.05;
            // la curva dei profitti peggiora: riduzione immediata
            if eq_factor < last_eq_factor - 1e-9 {
                regime_worse = true;
            }
            // freno drawdown controllato ogni giorno
            if p.dd_daily && p.dd_brake > 0.0 {
                if !brake_on && dd < -p.dd_brake {
                    brake_on = true;
                    regime_worse = true;
                } else if brake_on && dd > -0.5 * p.dd_brake {
                    brake_on = false;
                }
            }
            // crash guard: riduzione immediata all'attivazione, rientro immediato alla fine
            let crash_now = crash_step(pn, p, t, crash_on);
            let crash_exit = crash_on && !crash_now;
            if crash_now != crash_on {
                regime_worse = true; // forza il ribilanciamento oggi
            }
            crash_on = crash_now;
            let crash_mult = if crash_on { p.crash_expo } else { 1.0 };
            // dual momentum: se la strategia rende meno dell'indice sulla finestra, sposta capitale
            // sull'indice (con isteresi: entra sotto -2%, esce sopra la parita')
            if p.rel_lookback > 0 && pn.bench.is_some() && res.bench.len() == res.equity.len() && res.equity.len() > p.rel_lookback {
                let n = res.equity.len();
                let l = p.rel_lookback;
                let re = res.equity[n - 1] / res.equity[n - 1 - l];
                let rb = res.bench[n - 1] / res.bench[n - 1 - l];
                if re.is_finite() && rb.is_finite() && rb > 0.0 {
                    if !rel_on && re < rb * 0.98 {
                        rel_on = true;
                        regime_worse = true;
                    } else if rel_on && re > rb {
                        rel_on = false;
                    }
                }
            }
            let core_shift = if rel_on { p.rel_core } else { 0.0 };
            let ctx = Ctx { dd, eq_factor: eq_factor * crash_mult, core_shift };
            if !(due || regime_worse) && !crash_on && p.fast_entry && equity > 0.0 && fast_count < p.fast_max && regime_of(p, pn, t) != Regime::Crisis {
                // --- entrata rapida: breakout con volume e conferme, senza aspettare il ribilanciamento ---
                let rv_min = p.fast_relvol.ln();
                let mut cands: Vec<(usize, f64)> = Vec::new();
                for s in 0..ns {
                    if !pn.tradable[s] || pn.is_haven[s] || blocked[s] || pos[s].is_some() || Some(s) == pn.bench {
                        continue;
                    }
                    if !pn.feat_valid(s, t) || pending.iter().any(|o| o.s == s) {
                        continue;
                    }
                    let lvl = if p.fast_breakout <= 30 { pn.hi20[s][t] } else { pn.hi55[s][t] };
                    if !(lvl.is_finite() && pn.close[s][t] > lvl) || pn.feat[s][t][f::RELVOL] < rv_min {
                        continue;
                    }
                    if p.trend_filter && !(pn.sma200[s][t].is_finite() && pn.close[s][t] > pn.sma200[s][t]) {
                        continue;
                    }
                    if p.max_ext_sma200 > 0.0 && pn.feat[s][t][f::TREND200].is_finite() && pn.feat[s][t][f::TREND200] > p.max_ext_sma200 {
                        continue;
                    }
                    if p.min_dollar_vol > 0.0 && !(pn.dollar_vol20[s][t].is_finite() && pn.dollar_vol20[s][t] >= p.min_dollar_vol) {
                        continue;
                    }
                    let sc = score(p, &pn.comp[s][t]);
                    if !(sc.is_finite() && sc >= last_cut.min(f64::MAX) && sc >= p.min_score) {
                        continue;
                    }
                    if n_confirm(pn, s, t) < p.min_confirm.max(4) {
                        continue;
                    }
                    cands.push((s, sc));
                }
                cands.sort_by(|a, b| b.1.partial_cmp(&a.1).unwrap_or(std::cmp::Ordering::Equal));
                let reserved: f64 = pending.iter().map(|o| o.target_value.max(0.0)).sum();
                let mut free_cash = (cash - reserved).max(0.0);
                for (s, sc) in cands.into_iter().take(p.fast_max - fast_count) {
                    let tv = p.fast_w * equity;
                    let mut fund = free_cash.min(tv);
                    // se manca liquidita', finanzia l'entrata riducendo il core nell'indice
                    let mut core_sell: Option<Order> = None;
                    if fund < tv {
                        if let Some(b) = pn.bench {
                            if let Some(pb) = pos[b].as_ref() {
                                let bv = pb.qty * pn.last[b][t];
                                let take = (tv - fund).min(bv);
                                if take > 0.01 * equity && !pending.iter().any(|o| o.s == b) {
                                    core_sell = Some(Order { s: b, target_value: bv - take, priority: 0.0, reason: Reason::Fast, age: 0 });
                                    fund += take;
                                }
                            }
                        }
                    }
                    if fund < 0.5 * tv {
                        continue; // finanziamento insufficiente: nessuna vendita del core
                    }
                    if let Some(o) = core_sell {
                        pending.push(o);
                    }
                    free_cash -= fund.min(free_cash);
                    pending.push(Order { s, target_value: fund, priority: sc + 100.0, reason: Reason::Fast, age: 0 });
                    fast_count += 1;
                }
            }
            last_eq_factor = eq_factor;
            if (due || regime_worse) && equity > 0.0 {
                blocked.copy_from_slice(&base_block);
                for (s, st) in stopped_today.iter().enumerate() {
                    if *st {
                        blocked[s] = true;
                    }
                }
                if p.stop_cooldown_days > 0 {
                    for s in 0..ns {
                        if t < cooldown_until[s] {
                            blocked[s] = true;
                        }
                    }
                }
                let held: Vec<f64> = pos
                    .iter()
                    .enumerate()
                    .map(|(s, x)| match x {
                        Some(q) if q.cost > 0.0 => q.qty * pn.last[s][t] / q.cost - 1.0,
                        Some(_) => 0.0,
                        None => f64::NAN,
                    })
                    .collect();
                let tg = targets_multi(pn, p, ens, t, &held, &blocked, ctx);
                pending.clear();
                let mut in_target = vec![false; ns];
                for x in &tg {
                    in_target[x.s] = true;
                    let tv = x.weight * equity;
                    let cur = pos[x.s].as_ref().map(|q| q.qty * pn.last[x.s][t]).unwrap_or(0.0);
                    if cur > 0.0 && (tv - cur).abs() < p.min_trade_frac * equity {
                        continue;
                    }
                    // Posizione gia' aperta: non la ritocca, salvo riduzione per regime peggiorato,
                    // sovrappeso oltre il doppio dell'obiettivo o rientro alla fine del crash guard.
                    // (prima un peggioramento poteva anche AUMENTARE le posizioni sotto obiettivo)
                    let shrink = regime_worse && tv < cur;
                    if cur > 0.0 && !p.resize_held && !shrink && !crash_exit && cur < 2.0 * tv {
                        continue;
                    }
                    pending.push(Order { s: x.s, target_value: tv, priority: x.score, reason: Reason::Rebalance, age: 0 });
                }
                for s in 0..ns {
                    // senza barra oggi il titolo non puo' essere valutato: lo si tiene com'e'
                    if pos[s].is_some() && !in_target[s] && pn.has_bar(s, t) {
                        pending.push(Order { s, target_value: 0.0, priority: 0.0, reason: Reason::Rebalance, age: 0 });
                    }
                }
                // soglia di score per le entrate rapide: il titolo piu' debole selezionato oggi
                last_cut = tg
                    .iter()
                    .filter(|x| pn.tradable[x.s] && !pn.is_haven[x.s] && Some(x.s) != pn.bench)
                    // stessa scala dei candidati delle entrate rapide (parametri principali):
                    // lo score medio dell'ensemble usa pesi diversi e non e' confrontabile
                    .map(|x| score(p, &pn.comp[x.s][t]))
                    .filter(|x| x.is_finite())
                    .fold(f64::INFINITY, f64::min);
                fast_count = 0;
                last_targets = tg;
                last_rebal = Some(t);
                last_expo_reg = expo_reg;
                res.rebalances += 1;
            }
        }
        if self.liquidate && t1 > t0 {
            // vende tutto all'ultima chiusura: costi d'uscita e tasse sulle plusvalenze latenti
            let tl = t1 - 1;
            let year = year_of(pn.days[tl]);
            for s in 0..ns {
                let q = match pos[s].as_ref() {
                    Some(ps) => ps.qty,
                    None => continue,
                };
                let px = pn.last[s][tl];
                if px.is_finite() && px > 0.0 {
                    let pxe = self.exec_price(px, false);
                    self.sell(&mut pos, &mut cash, &mut ledger, &mut res, s, tl, q, pxe, year, Reason::Rebalance);
                }
            }
            if let Some(last) = res.equity.last_mut() {
                *last = cash;
            }
            if let Some(last) = res.exposure.last_mut() {
                *last = 0.0;
            }
            pending.clear();
            // stesso trattamento per il benchmark: commissione d'uscita + tassa sulla plusvalenza
            if let Some(last) = res.bench.last_mut() {
                let v = *last;
                let fee = self.costs.fee(v);
                let basis = res.bench_basis.last().copied().unwrap_or(capital);
                let gain = v - fee - basis;
                let tax = if self.tax.enabled && gain > 0.0 { gain * self.tax.rate } else { 0.0 };
                *last = v - fee - tax;
            }
        }
        res.final_cash = cash;
        res.final_positions = pos.into_iter().enumerate().filter_map(|(s, x)| x.map(|q| (s, q))).collect();
        res.pending = pending;
        res.last_targets = last_targets;
        res.last_rebal = last_rebal;
        res.loss_carry = if t1 > t0 { ledger.total(year_of(pn.days[t1 - 1]), self.tax.loss_carry_years) } else { 0.0 };
        res
    }

    #[allow(clippy::too_many_arguments)]
    fn sell(
        &self,
        pos: &mut [Option<Pos>],
        cash: &mut f64,
        ledger: &mut Ledger,
        res: &mut BtResult,
        s: usize,
        t: usize,
        q: f64,
        px: f64,
        year: i32,
        reason: Reason,
    ) {
        let ps = match pos[s].as_mut() {
            Some(x) => x,
            None => return,
        };
        let q = q.min(ps.qty);
        if q <= 0.0 {
            return;
        }
        let notional = q * px;
        let fee = self.costs.fee(notional);
        let basis = ps.cost * q / ps.qty;
        let pnl = notional - fee - basis;
        let tax = ledger.realize(year, pnl, self.pn.is_etf[s], self.tax);
        *cash += notional - fee - tax;
        res.fees += fee;
        res.taxes += tax;
        let hold = t - ps.entry_t;
        ps.cost -= basis;
        ps.qty -= q;
        let closed = ps.qty <= 1e-9;
        res.trades.push(Trade {
            s,
            t,
            buy: false,
            qty: q,
            price: px,
            fee,
            pnl,
            ret: if basis > 0.0 { pnl / basis } else { 0.0 },
            tax,
            hold_days: hold,
            reason,
        });
        if closed {
            pos[s] = None;
        }
    }
}

/// Calcola pesi Hierarchical Risk Parity (Lopez de Prado 2016) data una matrice di covarianza NxN.
/// 1) Matrice delle distanze d_ij = sqrt(0.5 * (1 - corr_ij));
/// 2) Clustering gerarchico single-linkage -> ordinamento quasi-diagonale;
/// 3) Bisezione ricorsiva con pesi inversamente proporzionali alla varianza di cluster (IVP).
pub fn hrp_weights_from_cov(cov: &[Vec<f64>]) -> Vec<f64> {
    let n = cov.len();
    if n == 0 {
        return Vec::new();
    }
    if n == 1 {
        return vec![1.0];
    }
    let sd: Vec<f64> = (0..n).map(|i| cov[i][i].max(1e-12).sqrt()).collect();
    let mut dist = vec![vec![0.0; n]; n];
    for i in 0..n {
        for j in (i + 1)..n {
            let corr = (cov[i][j] / (sd[i] * sd[j])).clamp(-1.0, 1.0);
            let d = (0.5 * (1.0 - corr)).max(0.0).sqrt();
            dist[i][j] = d;
            dist[j][i] = d;
        }
    }
    enum HrpNode {
        Leaf(usize),
        Branch(Box<HrpNode>, Box<HrpNode>, Vec<usize>),
    }
    impl HrpNode {
        fn idxs(&self) -> &[usize] {
            match self {
                HrpNode::Leaf(i) => std::slice::from_ref(i),
                HrpNode::Branch(_, _, v) => v,
            }
        }
    }

    let mut clusters: Vec<HrpNode> = (0..n).map(HrpNode::Leaf).collect();
    while clusters.len() > 1 {
        let mut best = (0usize, 1usize, f64::INFINITY);
        for a in 0..clusters.len() {
            for b in (a + 1)..clusters.len() {
                let mut dmin = f64::INFINITY;
                for &i in clusters[a].idxs() {
                    for &j in clusters[b].idxs() {
                        if dist[i][j] < dmin {
                            dmin = dist[i][j];
                        }
                    }
                }
                if dmin < best.2 {
                    best = (a, b, dmin);
                }
            }
        }
        let right = clusters.remove(best.1);
        let left = clusters.remove(best.0);
        let mut merged = left.idxs().to_vec();
        merged.extend_from_slice(right.idxs());
        clusters.insert(best.0, HrpNode::Branch(Box::new(left), Box::new(right), merged));
    }

    let cluster_var = |idxs: &[usize]| -> f64 {
        let inv: Vec<f64> = idxs.iter().map(|&i| 1.0 / cov[i][i].max(1e-12)).collect();
        let s: f64 = inv.iter().sum();
        let w: Vec<f64> = inv.iter().map(|x| x / s).collect();
        let mut v = 0.0;
        for (a, &i) in idxs.iter().enumerate() {
            for (b, &j) in idxs.iter().enumerate() {
                v += w[a] * w[b] * cov[i][j];
            }
        }
        v.max(1e-12)
    };

    let mut w = vec![1.0; n];
    if let Some(root) = clusters.pop() {
        let mut stack = vec![root];
        while let Some(node) = stack.pop() {
            if let HrpNode::Branch(left, right, _) = node {
                let vl = cluster_var(left.idxs());
                let vr = cluster_var(right.idxs());
                let alpha = 1.0 - vl / (vl + vr);
                for &i in left.idxs() {
                    w[i] *= alpha;
                }
                for &i in right.idxs() {
                    w[i] *= 1.0 - alpha;
                }
                stack.push(*left);
                stack.push(*right);
            }
        }
    }
    let tot: f64 = w.iter().sum();
    if tot > 1e-12 {
        for x in w.iter_mut() {
            *x /= tot;
        }
    }
    w
}

/// Ledoit-Wolf Covariance Shrinkage verso target diagonale (varianze preservate, off-diagonali = 0).
/// Restituisce `(cov_shrunk, delta_opt)` dove `delta_opt in [0, 1]` e' l'intensita' ottimale di shrinkage.
pub fn ledoit_wolf_cov(rets: &[Vec<f64>]) -> (Vec<Vec<f64>>, f64) {
    let n = rets.len();
    let m = rets.first().map(|v| v.len()).unwrap_or(0);
    if n == 0 || m < 2 {
        return (vec![vec![1e-8; n]; n], 1.0);
    }
    let mf = m as f64;
    let means: Vec<f64> = rets.iter().map(|r| r.iter().sum::<f64>() / mf).collect();
    let mut s = vec![vec![0.0; n]; n];
    for i in 0..n {
        for j in i..n {
            let c = (0..m).map(|k| (rets[i][k] - means[i]) * (rets[j][k] - means[j])).sum::<f64>() / mf;
            s[i][j] = c;
            s[j][i] = c;
        }
    }
    // pi_hat (somma varianze campionarie off-diagonali) e gamma_hat (distanza Frobenius^2 dal target diagonale)
    let mut pi_off = 0.0;
    let mut gamma = 0.0;
    for i in 0..n {
        for j in (i + 1)..n {
            let sij = s[i][j];
            gamma += 2.0 * sij * sij;
            let mut v = 0.0;
            for k in 0..m {
                let d = (rets[i][k] - means[i]) * (rets[j][k] - means[j]) - sij;
                v += d * d;
            }
            pi_off += 2.0 * (v / mf);
        }
    }
    let delta = if gamma > 1e-18 { (pi_off / (gamma * mf)).clamp(0.0, 1.0) } else { 1.0 };
    let mut cov = vec![vec![0.0; n]; n];
    for i in 0..n {
        cov[i][i] = s[i][i].max(1e-8);
        for j in (i + 1)..n {
            let c = (1.0 - delta) * s[i][j];
            cov[i][j] = c;
            cov[j][i] = c;
        }
    }
    (cov, delta)
}

/// Costruisce la matrice di covarianza con Ledoit-Wolf shrinkage sulle ultime `win` sedute e calcola i pesi HRP.
fn hrp_weights_panel(pn: &Panel, t: usize, syms: &[usize], win: usize) -> Vec<f64> {
    let n = syms.len();
    let start = t.saturating_sub(win).max(1);
    let mut rets: Vec<Vec<f64>> = vec![Vec::new(); n];
    for d in start..=t {
        if syms.iter().all(|&s| pn.has_bar(s, d) && pn.has_bar(s, d - 1) && pn.close[s][d - 1] > 0.0) {
            for (k, &s) in syms.iter().enumerate() {
                rets[k].push(pn.close[s][d] / pn.close[s][d - 1] - 1.0);
            }
        }
    }
    let m = rets.first().map(|v| v.len()).unwrap_or(0);
    if m < 15 {
        return vec![1.0 / n as f64; n];
    }
    let (cov, _delta) = ledoit_wolf_cov(&rets);
    hrp_weights_from_cov(&cov)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn ledger_offsets_stock_not_etf() {
        let tax = Tax::default();
        let mut l = Ledger::default();
        assert_eq!(l.realize(2020, -100.0, false, &tax), 0.0);
        // ETF: plusvalenza tassata piena anche con zainetto
        assert!((l.realize(2020, 100.0, true, &tax) - 26.0).abs() < 1e-9);
        // Azione: compensata
        assert!(l.realize(2020, 60.0, false, &tax).abs() < 1e-9);
        assert!((l.realize(2020, 60.0, false, &tax) - 20.0 * 0.26).abs() < 1e-9);
    }
    #[test]
    fn ledger_expires() {
        let tax = Tax::default();
        let mut l = Ledger::default();
        l.realize(2010, -100.0, false, &tax);
        assert!((l.realize(2015, 100.0, false, &tax) - 26.0).abs() < 1e-9);
    }
    #[test]
    fn cap_weights_redistributes() {
        let mut w = vec![0.7, 0.2, 0.1];
        cap_weights(&mut w, 0.4);
        assert!((w[0] - 0.4).abs() < 1e-9);
        assert!((w.iter().sum::<f64>() - 1.0).abs() < 1e-9);
        assert!(w.iter().all(|x| *x <= 0.4 + 1e-9));
    }

    #[test]
    fn hrp_diversifies_correlated_pair() {
        // Asset 0 e 1 altamente correlati (rho=0.95), Asset 2 decorrelato (rho=0.0), stessa varianza.
        // HRP deve assegnare circa ~0.50 ad Asset 2 e ~0.25 ciascuno ad Asset 0 e 1.
        let cov = vec![
            vec![0.04, 0.038, 0.0],
            vec![0.038, 0.04, 0.0],
            vec![0.0, 0.0, 0.04],
        ];
        let w = hrp_weights_from_cov(&cov);
        assert!((w.iter().sum::<f64>() - 1.0).abs() < 1e-12);
        assert!(w[2] > w[0] + 0.10 && w[2] > w[1] + 0.10);
        assert!((w[0] - w[1]).abs() < 1e-9);
    }

    #[test]
    fn hrp_handles_degenerate_and_small_matrices() {
        assert_eq!(hrp_weights_from_cov(&[]), Vec::<f64>::new());
        assert_eq!(hrp_weights_from_cov(&[vec![0.04]]), vec![1.0]);
        // Matrice quasi singolare / varianza zero: mai NaN o pesi negativi
        let deg = vec![vec![0.0, 0.0], vec![0.0, 0.0]];
        let w = hrp_weights_from_cov(&deg);
        assert_eq!(w.len(), 2);
        assert!(w.iter().all(|x| x.is_finite() && *x > 0.0));
        assert!((w.iter().sum::<f64>() - 1.0).abs() < 1e-12);
    }

    #[test]
    fn ledoit_wolf_shrinkage_is_symmetric_and_bounded() {
        let r0: Vec<f64> = (0..40).map(|i| if i % 2 == 0 { 0.01 } else { -0.008 }).collect();
        let r1: Vec<f64> = (0..40).map(|i| if i % 3 == 0 { 0.015 } else { -0.005 }).collect();
        let (cov, delta) = ledoit_wolf_cov(&[r0, r1]);
        assert!((0.0..=1.0).contains(&delta));
        assert!(cov[0][0] > 0.0 && cov[1][1] > 0.0);
        assert!((cov[0][1] - cov[1][0]).abs() < 1e-15);
    }

    #[test]
    fn vol_spike_brake_detects_sudden_volatility_surge() {
        let mut st = crate::config::Settings::default();
        st.universe.symbols = vec!["SPY".into(), "S00".into(), "S01".into()];
        st.universe.benchmark = "SPY".into();
        let mut pn = crate::panel::build(&crate::stress::synth(2, 320, 99, 0.0), &st).unwrap();
        let b = pn.bench.unwrap();
        let last_t = pn.n_days() - 1;
        // Regime calmo su 60g poi spike ultimi 10g
        for d in 1..=last_t {
            pn.log_ret[b][d] = if d % 2 == 0 { 0.004 } else { -0.004 };
        }
        assert!(!bench_vol_spike(&pn, last_t, 1.8));
        for d in (last_t - 9)..=last_t {
            pn.log_ret[b][d] = if d % 2 == 0 { 0.04 } else { -0.04 };
        }
        assert!(bench_vol_spike(&pn, last_t, 1.8));
        assert!(!bench_vol_spike(&pn, last_t, 0.0));
    }

    #[test]
    fn min_order_value_blocks_dust_buys() {
        let mut st = crate::config::Settings::default();
        st.universe.symbols = vec!["SPY".into(), "S00".into(), "S01".into()];
        st.universe.benchmark = "SPY".into();
        st.universe.safe_haven.clear();
        st.costs.whole_shares = false;
        st.costs.commission_min = 0.0;
        st.costs.commission_pct = 0.0;
        st.costs.slippage_bps = 0.0;
        st.costs.min_order_value = 500.0;
        st.tax.enabled = false;
        let pn = crate::panel::build(&crate::stress::synth(2, 320, 42, 0.0), &st).unwrap();
        let mut p = crate::config::Params::default();
        p.top_n = 2;
        p.max_weight = 0.5;
        p.max_exposure = 0.05; // su capitale 1000 -> ~25 EUR per posizione (< 500 min_order_value)
        p.core_fill = 0.0;
        p.core_weight = 0.0;
        p.safe_haven = false;
        let r = Sim { pn: &pn, p: &p, ens: &[], excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax }.run(260, pn.n_days(), 1000.0);
        assert_eq!(r.trades.iter().filter(|t| t.buy).count(), 0);
        assert!((r.final_cash - 1000.0).abs() < 1e-9);
    }

    #[test]
    fn min_order_value_allows_full_exit_of_small_position() {
        let mut st = crate::config::Settings::default();
        st.universe.symbols = vec!["SPY".into(), "S00".into(), "S01".into()];
        st.universe.benchmark = "SPY".into();
        st.universe.safe_haven.clear();
        st.costs.whole_shares = false;
        st.costs.commission_min = 0.0;
        st.costs.commission_pct = 0.0;
        st.costs.slippage_bps = 0.0;
        st.costs.min_order_value = 200.0;
        st.tax.enabled = false;
        let pn = crate::panel::build(&crate::stress::synth(2, 320, 77, 0.0), &st).unwrap();
        let mut p1 = crate::config::Params::default();
        p1.top_n = 1;
        p1.max_weight = 1.0;
        p1.max_exposure = 1.0;
        p1.use_regime = false;
        p1.trend_filter = false;
        p1.min_score = -5.0;
        p1.min_confirm = 0;
        p1.target_vol = 0.0;
        p1.core_fill = 0.0;
        p1.core_weight = 0.0;
        p1.safe_haven = false;
        p1.crash_guard = false;
        p1.dd_brake = 0.0;
        p1.eq_curve_ma = 0;
        p1.atr_stop_mult = 0.0;
        p1.cat_stop = 0.0;
        p1.max_ext_sma200 = 0.0;
        p1.min_dollar_vol = 0.0;
        p1.rebalance_days = 10;
        let mut p2 = p1.clone();
        p2.max_exposure = 0.0; // chiude tutto: deve vendere anche se posizione < min_order_value
        let sch = vec![(260, p1.clone(), vec![]), (275, p2, vec![])];
        let r = Sim { pn: &pn, p: &p1, ens: &[], excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax }.run_schedule(260, pn.n_days(), 1000.0, &sch);
        assert!(r.trades.iter().any(|t| t.buy), "deve aver acquistato all'inizio");
        assert!(r.trades.iter().any(|t| !t.buy), "deve chiudere totalmente anche con min_order_value attivo");
        assert!(r.final_positions.is_empty());
    }
}

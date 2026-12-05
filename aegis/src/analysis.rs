//! Analisi statistica di un titolo e segnali operativi per la prossima seduta.

use crate::config::Settings;
use crate::data::day_to_date;
use crate::engine::{regime_exposure, score};
use crate::panel::{f, Panel};
use crate::prob::*;

pub fn pct(x: f64) -> String {
    if x.is_finite() { format!("{:+.2}%", x * 100.0) } else { "n/d".into() }
}

/// Quantita' leggibile: senza decimali se intera, altrimenti fino a 6 decimali.
pub fn fmt_qty(q: f64) -> String {
    if (q - q.round()).abs() < 1e-9 { format!("{:.0}", q) } else { format!("{:.6}", q).trim_end_matches('0').to_string() }
}

pub fn pctu(x: f64) -> String {
    if x.is_finite() { format!("{:.1}%", x * 100.0) } else { "n/d".into() }
}

/// Ultimo indice con barra per il titolo.
fn last_bar(pn: &Panel, s: usize) -> Option<usize> {
    (0..pn.n_days()).rev().find(|&t| pn.has_bar(s, t))
}

pub struct SymStats {
    pub sigma: f64,
    pub nu: f64,
    pub p_abs: f64,
    pub p_rel: f64,
}

pub fn sym_stats(pn: &Panel, st: &Settings, s: usize, t: usize) -> SymStats {
    let closes: Vec<f64> = (0..=t).filter(|&k| pn.has_bar(s, k)).map(|k| pn.close[s][k]).collect();
    let tail = &closes[closes.len().saturating_sub(300)..];
    let ew = ewma_vol(tail, 0.94);
    let r60 = pn.feat[s][t][f::VOL60].exp();
    let sigma = match (ew.is_finite(), r60.is_finite()) {
        (true, true) => 0.5 * ew + 0.5 * r60,
        (true, false) => ew,
        (false, true) => r60,
        _ => 0.3,
    };
    let p_abs = pn.p_abs[s][t];
    // Shrinkage bayesiano 50/50 verso un drift prudente di lungo periodo (5% log annuo):
    // le frequenze storiche vengono da titoli "sopravvissuti" e sarebbero troppo ottimistiche.
    let nu = 0.5 * implied_log_drift(p_abs, sigma, st.model_horizon) + 0.5 * 0.05;
    SymStats { sigma, nu, p_abs, p_rel: pn.p_rel[s][t] }
}

pub fn analyze(pn: &Panel, st: &Settings, sym: &str) -> Result<(), String> {
    let s = pn.index_of(sym).ok_or(format!(
        "{sym}: nessun dato valido su Yahoo Finance (simbolo errato? Usa il formato Yahoo, es. ENI.MI, SAP.DE, AAPL)"
    ))?;
    let t = last_bar(pn, s).ok_or("nessun dato")?;
    let px = pn.close[s][t];
    let fe = &pn.feat[s][t];
    let ss = sym_stats(pn, st, s, t);
    let h = st.model_horizon;
    println!("\n=== AEGIS - analisi {} al {} ===", pn.syms[s], day_to_date(pn.days[t]));
    println!("Prezzo: {:.2} (quotato; le statistiche usano i prezzi rettificati per dividendi e split)", pn.quoted(s, t, px));
    println!(
        "Regime di mercato: {}  (score {:+.2}, breadth {}, VIX {:.1})",
        pn.regime[t].name(),
        pn.regime_score[t],
        pctu(pn.breadth[t]),
        pn.vix[t]
    );
    println!("\n-- Trend e momentum --");
    println!("  Distanza da SMA200:   {}", pct(fe[f::TREND200]));
    println!("  Momentum 12-1 mesi:   {}", pct(fe[f::MOM_12_1]));
    println!("  Momentum 6 mesi:      {}", pct(fe[f::MOM_6]));
    println!("  Momentum 3 mesi:      {}", pct(fe[f::MOM_3]));
    println!("  Rendimento 1 mese:    {}", pct(fe[f::R_1M]));
    println!("  R2 trend (126g):      {:+.2}", fe[f::R2_126]);
    println!("  Efficiency ratio:     {:.2}", fe[f::ER20]);
    println!("  RSI14:                {:.1}", fe[f::RSI14]);
    println!("  Drawdown da max 52s:  {}", pct(fe[f::DD252]));
    println!("\n-- Rischio --");
    println!("  Volatilita' annua (EWMA+60g): {}", pctu(ss.sigma));
    println!("  ATR14: {:.2} ({} del prezzo)", pn.atr[s][t], pctu(fe[f::ATR_PCT]));
    let rets: Vec<f64> = (t.saturating_sub(504)..=t)
        .filter(|&k| k > 0 && pn.has_bar(s, k) && pn.last[s][k - 1].is_finite())
        .map(|k| pn.close[s][k] / pn.last[s][k - 1] - 1.0)
        .collect();
    if rets.len() > 50 {
        let mut r = rets.clone();
        r.sort_by(|a, b| a.partial_cmp(b).unwrap());
        let k = (r.len() as f64 * 0.05) as usize;
        let var = r[k];
        let cvar = r[..=k].iter().sum::<f64>() / (k + 1) as f64;
        println!("  VaR 95% 1 giorno (storico 2 anni): {}   CVaR: {}", pct(var), pct(cvar));
    }

    println!("\n-- Modello probabilistico (out-of-sample, orizzonte {h} giorni) --");
    println!("  P(rendimento > 0):                 {}", pctu(ss.p_abs));
    println!("  P(batte la mediana dell'universo): {}", pctu(ss.p_rel));
    println!("  Drift stimato (log, annuo, prudente): {}", pct(ss.nu));
    let mu = ss.nu + 0.5 * ss.sigma * ss.sigma;
    let kelly = if ss.sigma > 0.0 { mu / (ss.sigma * ss.sigma) } else { 0.0 };
    println!(
        "  Kelly (continuo) {:.2} -> mezza Kelly: {} (tetto teorico per il SOLO titolo, senza leva;
   ignora la diversificazione: il peso reale lo decide il portafoglio di `segnali`)",
        kelly,
        pctu((kelly * 0.5).clamp(0.0, 1.0))
    );

    println!("\n-- Intervalli di prezzo previsti (lognormale con drift del modello) --");
    println!("  {:>10} {:>10} {:>10} {:>10} {:>10} {:>10}", "orizzonte", "P5", "P25", "mediana", "P75", "P95");
    for (lab, d) in [("1 settim.", 5.0), ("1 mese", 21.0), ("3 mesi", 63.0), ("1 anno", 252.0)] {
        print!("  {:>10}", lab);
        for q in [0.05, 0.25, 0.5, 0.75, 0.95] {
            print!(" {:>10.2}", price_quantile(px, ss.nu, ss.sigma, d, q));
        }
        println!("   P(su) {}", pctu(prob_above(px, px, ss.nu, ss.sigma, d)));
    }

    println!("\n-- Probabilita' di toccare prima il target o lo stop --");
    let atr_pct = fe[f::ATR_PCT];
    let k = if st.params.atr_stop_mult > 0.0 { st.params.atr_stop_mult } else { 3.0 };
    let stop_d = (k * atr_pct).clamp(0.01, 0.6);
    for rr in [1.0, 2.0, 3.0] {
        println!(
            "  target +{:.1}% vs stop -{:.1}% (R={:.0}): P(target prima) = {}",
            stop_d * rr * 100.0,
            stop_d * 100.0,
            rr,
            pctu(prob_up_first(stop_d * rr, stop_d, ss.nu, ss.sigma))
        );
    }

    println!("\n-- Statistiche storiche condizionate (storia del titolo) --");
    let above = fe[f::TREND200] > 0.0;
    let mpos = fe[f::MOM_6] > 0.0;
    println!(
        "  Stato attuale: {} SMA200, momentum 6m {}",
        if above { "sopra" } else { "sotto" },
        if mpos { "positivo" } else { "negativo" }
    );
    for hz in [5usize, 21, 63] {
        let (mut n_all, mut up_all, mut sum_all) = (0usize, 0usize, 0.0);
        let (mut n_c, mut up_c, mut sum_c) = (0usize, 0usize, 0.0);
        for k0 in 0..t.saturating_sub(hz) {
            if !pn.feat_valid(s, k0) {
                continue;
            }
            let a = pn.last[s][k0];
            let b = pn.last[s][k0 + hz];
            if !(a.is_finite() && b.is_finite()) {
                continue;
            }
            let r = b / a - 1.0;
            n_all += 1;
            sum_all += r;
            if r > 0.0 {
                up_all += 1;
            }
            let fk = &pn.feat[s][k0];
            if (fk[f::TREND200] > 0.0) == above && (fk[f::MOM_6] > 0.0) == mpos {
                n_c += 1;
                sum_c += r;
                if r > 0.0 {
                    up_c += 1;
                }
            }
        }
        if n_all > 0 && n_c > 0 {
            println!(
                "  {:>2} giorni: P(su) {} (media {}) | nello stato attuale: P(su) {} (media {}, {} casi)",
                hz,
                pctu(up_all as f64 / n_all as f64),
                pct(sum_all / n_all as f64),
                pctu(up_c as f64 / n_c as f64),
                pct(sum_c / n_c as f64),
                n_c
            );
        }
    }
    // Score medio dell'ensemble: lo stesso criterio usato da `segnali`.
    let ens_score = |o: usize| -> f64 {
        let all: Vec<&crate::config::Params> = std::iter::once(&st.params).chain(st.ensemble.iter()).collect();
        all.iter().map(|q| score(q, &pn.comp[o][t])).sum::<f64>() / all.len() as f64
    };
    let sc = ens_score(s);
    let mut rank = 1;
    let mut tot = 0;
    for o in 0..pn.n_sym() {
        if pn.tradable[o] && !pn.is_haven[o] && pn.feat_valid(o, t) {
            tot += 1;
            if ens_score(o) > sc {
                rank += 1;
            }
        }
    }
    println!(
        "\nScore AEGIS (media ensemble, come in `segnali`): {:+.2}  (posizione {rank} su {tot} titoli dell'universo)",
        sc
    );
    println!("Nota: stime statistiche, non garanzie. Il passato non garantisce il futuro.");
    Ok(())
}

/// Segnali per la prossima seduta, ricavati dal MOTORE: lo stesso stato (posizioni, isteresi,
/// tenuta fiscale, pyramiding, freni, stop, cadenza dei ribilanciamenti) che avrebbe il backtest
/// avviato da `backtest_start`. Gli importi sono riscalati sul capitale indicato.
pub fn signals(pn: &Panel, st: &Settings, capital: f64) {
    let t = pn.n_days() - 1;
    let p = &st.params;
    let t0 = pn.day_index(crate::data::date_to_day(&st.backtest_start).unwrap_or(0)).min(t);
    let sim = crate::engine::Sim { pn, p, ens: &st.ensemble, excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax };
    let r = sim.run(t0, pn.n_days(), st.capital);
    let eq = *r.equity.last().unwrap_or(&st.capital);
    let k = capital / eq.max(1e-9); // riscala posizioni e ordini sul capitale dell'utente
    println!("\n=== AEGIS - portafoglio del modello e ordini per la prossima seduta (dati al {}) ===", day_to_date(pn.days[t]));
    println!(
        "Regime composito: {} (score {:+.2}) | regime lento {} vs SMA200: {} | breadth {} | VIX {:.1}",
        pn.regime[t].name(),
        pn.regime_score[t],
        st.universe.benchmark,
        pn.regime_slow[t].name(),
        pctu(pn.breadth[t]),
        pn.vix[t]
    );
    let _ = regime_exposure(p, pn, t);
    if crate::engine::crash_state_at(pn, p, t) {
        println!(
            "!! CRASH GUARD ATTIVO: crollo rapido del mercato -> esposizione ridotta al {:.0}% finche' il mercato non rimbalza",
            p.crash_expo * 100.0
        );
    }
    let ens_score = |o: usize| -> f64 {
        let all: Vec<&crate::config::Params> = std::iter::once(p).chain(st.ensemble.iter()).collect();
        all.iter().map(|q| score(q, &pn.comp[o][t])).sum::<f64>() / all.len() as f64
    };

    println!("\nPORTAFOGLIO DEL MODELLO (riscalato su un capitale di {:.2}):", capital);
    println!(
        "{:<9} {:>6} {:>10} {:>8} {:>10} {:>10} {:>8} {:>7} {:>7} {:>6}",
        "Titolo", "Peso", "Valore", "Azioni", "Prezzo", "Stop", "Guad.", "P(su)", "P(rel)", "Conf."
    );
    let mut invested = 0.0;
    let mut rows: Vec<(usize, f64)> = r.final_positions.iter().map(|(s, q)| (*s, q.qty * pn.last[*s][t])).collect();
    rows.sort_by(|a, b| b.1.total_cmp(&a.1));
    for (s, v) in &rows {
        let q = &r.final_positions.iter().find(|x| x.0 == *s).unwrap().1;
        let fa = pn.adj(*s, t);
        let px = pn.last[*s][t];
        let ss = sym_stats(pn, st, *s, t);
        invested += v;
        println!(
            "{:<9} {:>5.1}% {:>10.2} {:>8} {:>10.2} {:>10} {:>8} {:>7} {:>7} {:>4}/{}",
            pn.syms[*s],
            v / eq * 100.0,
            v * k,
            fmt_qty(st.costs.shown_qty(q.qty * fa * k)),
            px / fa,
            if q.stop > 0.0 { format!("{:.2}", q.stop / fa) } else { "-".into() },
            pct(px / (q.cost / q.qty) - 1.0),
            pctu(ss.p_abs),
            pctu(ss.p_rel),
            crate::engine::n_confirm(pn, *s, t),
            crate::engine::N_CONFIRM
        );
    }
    println!("Liquidita': {:.1}%   Investito: {:.1}%", (1.0 - invested / eq) * 100.0, invested / eq * 100.0);

    // ordini per l'apertura di domani (eseguiti dal motore alla prossima seduta)
    if r.pending.is_empty() {
        let next = r.last_rebal.map(|lr| p.rebalance_days.saturating_sub(t - lr)).unwrap_or(0);
        println!("\nNessun ordine per la prossima apertura. Prossimo ribilanciamento tra circa {} sedute", next);
        println!("(prima se scatta uno stop, il crash guard o un cambio di regime).");
    } else {
        println!("\nORDINI PER LA PROSSIMA APERTURA:");
        for o in &r.pending {
            let s = o.s;
            let px = pn.last[s][t];
            let cur_v = r.final_positions.iter().find(|x| x.0 == s).map(|x| x.1.qty * px).unwrap_or(0.0);
            let delta = (o.target_value - cur_v) * k;
            if delta.abs() < 1e-6 {
                continue;
            }
            println!(
                "  {} {:<9} ~{:>6} azioni (~{:>10.2}) -> peso obiettivo {:>5.1}%  [{}]{}",
                if delta > 0.0 { "COMPRA" } else { "VENDI " },
                pn.syms[s],
                fmt_qty(st.costs.shown_qty(delta.abs() / (px / pn.adj(s, t)))),
                delta.abs(),
                o.target_value / eq * 100.0,
                o.reason.name(),
                if o.age > 0 || !pn.has_bar(s, t) { " (rinviato: manca la quotazione)" } else { "" }
            );
        }
    }

    // concentrazione: gruppi/settori del portafoglio risultante
    let tg: Vec<crate::engine::Target> = rows.iter().map(|(s, v)| crate::engine::Target { s: *s, weight: v / eq, score: ens_score(*s) }).collect();
    let groups = crate::engine::describe_groups(pn, p, t, &tg);
    if groups.iter().any(|g| g.0.len() > 1) {
        println!("\nGruppi di titoli che si muovono insieme (settore o correlazione a 120 sedute):");
        for (m, w, cap) in &groups {
            let names: Vec<&str> = m.iter().map(|&s| pn.syms[s].as_str()).collect();
            let mom = m.iter().map(|&s| pn.feat[s][t][f::MOM_6]).sum::<f64>() / m.len() as f64;
            println!(
                "  {:>5.1}%  {:<44} slancio 6m {:>8}{}",
                w * 100.0,
                names.join(", "),
                pct(mom),
                if p.cluster_corr < 1.0 { format!("  tetto dinamico {:.0}%", cap * 100.0) } else { String::new() }
            );
        }
    }

    println!("\nProtezioni attive:");
    if p.cat_stop > 0.0 {
        println!("  - stop anti-catastrofe: -{:.0}% dal prezzo medio di carico", p.cat_stop * 100.0);
    }
    if p.lock_trigger > 0.0 {
        println!("  - blocco guadagni: dopo +{:.0}% trailing a -{:.0}% dal massimo", p.lock_trigger * 100.0, p.lock_trail * 100.0);
    }
    if p.atr_stop_mult > 0.0 {
        println!("  - trailing stop: massimo - {:.1} x ATR14", p.atr_stop_mult);
    }
    if p.crash_guard {
        println!("  - crash guard: benchmark -{:.0}% in 10 sedute -> esposizione {:.0}%", p.crash_drop * 100.0, p.crash_expo * 100.0);
    }
    if p.dd_brake > 0.0 {
        println!("  - freno drawdown: oltre -{:.0}% esposizione dimezzata{}", p.dd_brake * 100.0, if p.dd_daily { " (controllo giornaliero)" } else { "" });
    }
    if p.cat_stop <= 0.0 && p.lock_trigger <= 0.0 && p.atr_stop_mult <= 0.0 {
        println!("  - nessuno stop sul singolo titolo per il set principale (la colonna Stop mostra quelli dell'ensemble)");
    }
    if !st.ensemble.is_empty() {
        println!("Portafoglio = media di {} set di parametri calibrati (ensemble), quote < 3% consolidate.", st.ensemble.len() + 1);
    }
    println!("Gli ordini sono quelli che il backtest eseguirebbe domani: per seguirli nel tempo usa `aegis paper`.");
    println!("P(su) = probabilita' stimata di rialzo a {} sedute; P(rel) = di battere la mediana; Conf. = conferme indipendenti.", st.model_horizon);
}

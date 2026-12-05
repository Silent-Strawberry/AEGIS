//! Paper trading deterministico: lo stato e' (data di inizio, capitale, parametri congelati).
//! Ad ogni avvio la simulazione viene rieseguita dal giorno di inizio con lo STESSO motore
//! del backtest: niente divergenze tra backtest e "live" (problema B4 di aegis-trader).

use crate::analysis::{pct, pctu};
use crate::config::{Params, Settings};
use crate::data::{date_to_day, day_to_date};
use crate::engine::Sim;
use crate::metrics;
use crate::panel::Panel;
use serde::{Deserialize, Serialize};
use std::path::Path;

#[derive(Serialize, Deserialize)]
pub struct PaperState {
    pub start: String,
    pub capital: f64,
    pub params: Params,
    #[serde(default)]
    pub ensemble: Vec<Params>,
    /// Tutte le impostazioni al momento dell'avvio (universo, costi, fisco, modello):
    /// modificare la configurazione non riscrive le operazioni passate del paper trading.
    #[serde(default)]
    pub settings: Option<Settings>,
}

/// Impostazioni congelate del paper trading, se presenti.
pub fn frozen_settings(path: &Path) -> Option<Settings> {
    let txt = std::fs::read_to_string(path).ok()?;
    let ps: PaperState = serde_json::from_str(&txt).ok()?;
    ps.settings
}

pub fn start(path: &Path, pn: &Panel, st: &Settings, capital: f64, date: Option<String>) -> Result<(), String> {
    if !capital.is_finite() || capital <= 0.0 {
        return Err("capitale non valido (deve essere > 0)".into());
    }
    let last_day = *pn.days.last().ok_or("nessun dato disponibile per avviare il paper trading")?;
    let start = date.unwrap_or_else(|| day_to_date(last_day));
    date_to_day(&start).ok_or("data non valida (usa AAAA-MM-GG)")?;
    let ps = PaperState { start: start.clone(), capital, params: st.params.clone(), ensemble: st.ensemble.clone(), settings: Some(st.clone()) };
    let tmp = path.with_extension(format!("json.{}.tmp", std::process::id()));
    std::fs::write(&tmp, serde_json::to_string_pretty(&ps).unwrap()).map_err(|e| e.to_string())?;
    std::fs::rename(&tmp, path).map_err(|e| {
        let _ = std::fs::remove_file(&tmp);
        e.to_string()
    })?;
    println!("Paper trading avviato dal {start} con capitale {:.2}. Parametri congelati in {}.", capital, path.display());
    println!("Esegui `aegis paper stato` ogni giorno dopo la chiusura per vedere posizioni e ordini.");
    Ok(())
}

pub fn status(path: &Path, pn: &Panel, st: &Settings) -> Result<(), String> {
    let txt = std::fs::read_to_string(path).map_err(|_| "nessun paper trading attivo: usa `aegis paper avvia`".to_string())?;
    let ps: PaperState = serde_json::from_str(&txt).map_err(|e| e.to_string())?;
    let day = date_to_day(&ps.start).ok_or("data di inizio non valida")?;
    let t0 = pn.day_index(day);
    if t0 >= pn.n_days() {
        return Err("la data di inizio e' successiva agli ultimi dati: lancia `aegis aggiorna`".into());
    }
    let mut p = ps.params.clone();
    p.sanitize();
    let mut ens = ps.ensemble.clone();
    for e in ens.iter_mut() {
        e.sanitize();
    }
    let sim = Sim { pn, p: &p, ens: &ens, excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax };
    let r = sim.run(t0, pn.n_days(), ps.capital);
    let t = pn.n_days() - 1;
    let eq = r.equity.last().copied().unwrap_or(ps.capital);
    let cap_safe = ps.capital.max(1e-9);
    let eq_safe = eq.max(1e-9);
    println!("\n=== AEGIS paper trading: dal {} al {} ===", ps.start, day_to_date(pn.days[t]));
    println!("Capitale iniziale {:.2} -> valore attuale {:.2} ({})", ps.capital, eq, pct(eq / cap_safe - 1.0));
    if let Some(b) = r.bench.last() {
        println!("Benchmark {} nello stesso periodo: {}", st.universe.benchmark, pct(b / cap_safe - 1.0));
    }
    if r.equity.len() > 5 {
        let m = metrics::of_result(&r, &pn.days);
        println!(
            "Max drawdown {}  | commissioni {:.2} | tasse {:.2} | zainetto {:.2}",
            pct(m.max_dd),
            r.fees,
            r.taxes,
            r.loss_carry.max(0.0)
        );
    }
    println!("Liquidita': {:.2}", r.final_cash);
    println!("\n{:<8} {:>8} {:>10} {:>10} {:>10} {:>9} {:>10}", "Titolo", "Azioni", "Pr.medio", "Ultimo", "Valore", "P&L", "Stop");
    // prezzi e azioni come li mostra il broker (quotati, non rettificati per i dividendi)
    for (s, q) in &r.final_positions {
        let f = pn.adj(*s, t);
        let last = pn.last[*s][t];
        let avg = q.cost / q.qty;
        println!(
            "{:<8} {:>8.2} {:>10.2} {:>10.2} {:>10.2} {:>9} {:>10}",
            pn.syms[*s],
            q.qty * f,
            avg / f,
            last / f,
            q.qty * last,
            pct(last / avg - 1.0),
            if q.stop > 0.0 { format!("{:.2}", q.stop / f) } else { "-".into() }
        );
    }
    let today: Vec<_> = r.trades.iter().filter(|x| x.t == t).collect();
    if !today.is_empty() {
        println!("\nOperazioni eseguite oggi:");
        for x in today {
            println!(
                "  {} {} {:.2} @ {:.2} ({}){}",
                if x.buy { "ACQUISTO" } else { "VENDITA " },
                pn.syms[x.s],
                x.qty * pn.adj(x.s, x.t),
                pn.quoted(x.s, x.t, x.price),
                x.reason.name(),
                if x.buy { String::new() } else { format!(" P&L {:.2}", x.pnl) }
            );
        }
    }
    if r.pending.is_empty() {
        println!("\nNessun ordine per la prossima apertura.");
    } else {
        println!("\nORDINI PER LA PROSSIMA APERTURA:");
        for o in &r.pending {
            let s = o.s;
            // azioni reali al prezzo quotato (non rettificato)
            let f = pn.adj(s, t);
            let last = pn.last[s][t] / f;
            let cur = r.final_positions.iter().find(|x| x.0 == s).map(|x| x.1.qty * f).unwrap_or(0.0);
            let target_q = if o.target_value <= 0.0 || !last.is_finite() || last <= 0.0 { 0.0 } else { st.costs.shown_qty(o.target_value / last) };
            let d = target_q - cur;
            if d.abs() < 1e-9 {
                continue;
            }
            println!(
                "  {} {:<8} ~{} azioni (obiettivo {}, valore ~{:.2}, peso {}){}",
                if d > 0.0 { "COMPRA" } else { "VENDI " },
                pn.syms[s],
                crate::analysis::fmt_qty(st.costs.shown_qty(d.abs())),
                crate::analysis::fmt_qty(target_q),
                o.target_value,
                pctu(o.target_value / eq_safe),
                if o.age > 0 || !pn.has_bar(s, t) {
                    "  [rinviato: nessuna quotazione valida nell'ultima seduta]"
                } else {
                    ""
                }
            );
        }
    }
    let sells: Vec<_> = r.trades.iter().filter(|x| !x.buy).collect();
    if !sells.is_empty() {
        let w = sells.iter().filter(|x| x.pnl > 0.0).count();
        println!("\nVendite chiuse: {} (in profitto {})", sells.len(), w);
    }
    Ok(())
}

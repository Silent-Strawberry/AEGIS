//! Simulazione che impara: un conto simulato che avanza nel tempo e, a ogni periodo, ristudia il
//! mercato usando SOLO i dati gia' visti (ricalibra i parametri), poi investe con cio' che ha imparato.
//! Il portafoglio non viene liquidato tra un periodo e l'altro. Alla fine studia i propri errori:
//! probabilita' previste contro esiti reali, periodi persi contro l'indice, operazioni peggiori.
//! Lo stato (date e parametri imparati) e' salvato: con `--continua` riprende sui dati nuovi.

use crate::config::{Params, Settings};
use crate::data::{date_to_day, day_to_date};
use crate::engine::Sim;
use crate::metrics;
use crate::optimize::{self, Objective};
use crate::panel::Panel;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::path::{Path, PathBuf};

/// Una tappa di apprendimento: da `data` in poi il bot usa questi parametri.
#[derive(Clone, Serialize, Deserialize)]
pub struct Lesson {
    pub data: String,
    pub inizio_studio: String,
    pub punteggio: f64,
    pub params: Params,
    pub ensemble: Vec<Params>,
}

/// Stato salvato della simulazione che impara.
#[derive(Clone, Serialize, Deserialize)]
pub struct LearnState {
    pub inizio: String,
    pub capitale: f64,
    pub mesi_per_periodo: usize,
    pub prove: usize,
    pub seme: u64,
    pub lezioni: Vec<Lesson>,
}

pub fn state_path(cfg: &Path) -> PathBuf {
    let stem = cfg.file_stem().and_then(|x| x.to_str()).unwrap_or("aegis");
    PathBuf::from(format!("simulazione_{stem}.json"))
}

pub fn report_path(cfg: &Path) -> PathBuf {
    let stem = cfg.file_stem().and_then(|x| x.to_str()).unwrap_or("aegis");
    PathBuf::from(format!("risultati/simulazione_{stem}.json"))
}

pub fn load_state(cfg: &Path) -> Option<LearnState> {
    serde_json::from_str(&std::fs::read_to_string(state_path(cfg)).ok()?).ok()
}

/// Studia il periodo che inizia alla seduta `b`: ricalibra su tutti i dati precedenti dall'inizio dello
/// storico (finestra che si allarga, come nel walk-forward validato di `calibra`).
fn study(pn: &Panel, st: &Settings, b: usize, prove: usize, seed: u64, k_ens: usize) -> Lesson {
    let t0 = pn.day_index(date_to_day(&st.backtest_start).unwrap_or(0)).min(b.saturating_sub(252));
    let obj = Objective::default();
    let found = optimize::search(pn, st, t0, b, prove, seed, &obj, false, false);
    let best = found.first().map(|x| x.1.clone()).unwrap_or_default();
    let ens: Vec<Params> = found.iter().skip(1).take(k_ens.saturating_sub(1)).map(|x| x.1.clone()).collect();
    Lesson {
        data: day_to_date(pn.days[b]),
        inizio_studio: day_to_date(pn.days[t0]),
        punteggio: found.first().map(|x| x.0).unwrap_or(f64::NAN),
        params: best,
        ensemble: ens,
    }
}

fn write_atomic(path: &Path, content: &str) -> Result<(), String> {
    let tmp = path.with_extension(format!("json.{}.tmp", std::process::id()));
    std::fs::write(&tmp, content).map_err(|e| e.to_string())?;
    std::fs::rename(&tmp, path).map_err(|e| {
        let _ = std::fs::remove_file(&tmp);
        e.to_string()
    })
}

/// Avvia (o continua) la simulazione che impara e scrive il report JSON per l'interfaccia.
pub fn run(pn: &Panel, st: &Settings, cfg: &Path, start: Option<String>, capital: f64, months: usize, prove: usize, seed: u64, resume: bool) -> Result<Value, String> {
    let n = pn.n_days();
    if n == 0 {
        return Err("nessun dato disponibile nel pannello".into());
    }
    if !resume && (!capital.is_finite() || capital <= 0.0) {
        return Err("capitale non valido (deve essere > 0)".into());
    }
    let mut state = match (resume, load_state(cfg)) {
        (true, Some(s)) => s,
        (true, None) => return Err("nessuna simulazione da continuare: avviane una".into()),
        (false, _) => {
            let first = pn.day_index(date_to_day(&st.backtest_start).unwrap_or(0));
            let default_start = (first + st.training_years.max(2) * 252).min(n.saturating_sub(1));
            let s = start.unwrap_or_else(|| day_to_date(pn.days[default_start]));
            date_to_day(&s).ok_or("data di inizio non valida (AAAA-MM-GG)")?;
            LearnState { inizio: s, capitale: capital, mesi_per_periodo: months.clamp(1, 24), prove: prove.max(50), seme: seed, lezioni: vec![] }
        }
    };
    let t_start = pn.day_index(date_to_day(&state.inizio).unwrap_or(0));
    if t_start + 20 >= n {
        return Err("la data di inizio e' troppo vicina agli ultimi dati".into());
    }
    let step = (state.mesi_per_periodo * 21).max(21);
    let k_ens = st.ensemble_size.clamp(1, 20);
    let mut st_study = st.clone();
    st_study.capital = state.capitale;
    // tappe gia' studiate (per data) e nuove tappe dove i dati lo permettono
    let mut b = t_start;
    let mut k = 0usize;
    while b < n {
        let date = day_to_date(pn.days[b]);
        if state.lezioni.get(k).map(|l| l.data == date).unwrap_or(false) {
            // gia' studiata
        } else {
            state.lezioni.truncate(k);
            eprintln!("  studio {}: il bot ricalibra usando solo i dati fino al {} ...", k + 1, day_to_date(pn.days[b - 1]));
            let l = study(pn, &st_study, b, state.prove, state.seme.wrapping_mul(7919).wrapping_add(1000 + k as u64), k_ens);
            state.lezioni.push(l);
        }
        k += 1;
        b += step;
    }
    write_atomic(&state_path(cfg), &serde_json::to_string_pretty(&state).unwrap())?;
    let report = report(pn, st, &state);
    std::fs::create_dir_all("risultati").ok();
    write_atomic(&report_path(cfg), &serde_json::to_string(&report).unwrap())?;
    Ok(report)
}

fn schedule(pn: &Panel, state: &LearnState) -> Vec<(usize, Params, Vec<Params>)> {
    state
        .lezioni
        .iter()
        .map(|l| {
            let mut p = l.params.clone();
            p.sanitize();
            let mut e = l.ensemble.clone();
            for x in e.iter_mut() {
                x.sanitize();
            }
            (pn.day_index(date_to_day(&l.data).unwrap_or(0)), p, e)
        })
        .collect()
}

/// Rigioca la simulazione con i parametri imparati e studia gli errori.
pub fn report(pn: &Panel, st: &Settings, state: &LearnState) -> Value {
    let sch = schedule(pn, state);
    let t0 = pn.day_index(date_to_day(&state.inizio).unwrap_or(0));
    let first = sch.first().map(|x| (x.1.clone(), x.2.clone())).unwrap_or_default();
    let r = Sim { pn, p: &first.0, ens: &first.1, excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax }.run_schedule(t0, pn.n_days(), state.capitale, &sch);
    let t_last = pn.n_days() - 1;
    let days = &pn.days[t0..t0 + r.equity.len()];
    let m = metrics::of_result(&r, &pn.days);
    let mb = metrics::from_equity(&r.bench, days);
    let h = st.model_horizon.max(1);

    // periodi: rendimento contro l'indice e qualita' delle previsioni del modello
    let mut periods = Vec::new();
    let mut prev: Option<&Params> = None;
    for (i, (b, p, _)) in sch.iter().enumerate() {
        let e = sch.get(i + 1).map(|x| x.0).unwrap_or(pn.n_days()).min(pn.n_days());
        if *b >= e || *b < t0 {
            continue;
        }
        let i0 = b - t0;
        if r.equity.is_empty() {
            continue;
        }
        let i1 = (e - t0).min(r.equity.len()).saturating_sub(1);
        let base_eq = r.equity[i0.saturating_sub(1).min(r.equity.len() - 1)];
        let ret = if base_eq > 0.0 { r.equity[i1] / base_eq - 1.0 } else { 0.0 };
        let bret = match (r.bench.get(i1), r.bench.get(i0.saturating_sub(1))) {
            (Some(a), Some(z)) if *z > 0.0 => a / z - 1.0,
            _ => f64::NAN,
        };
        // previsioni P(su) a h sedute fatte nel periodo, verificate con i prezzi successivi
        let (mut hit, mut tot, mut brier, mut psum, mut ups) = (0usize, 0usize, 0.0, 0.0, 0usize);
        for t in (*b..e).step_by(5) {
            if t + h > t_last {
                break;
            }
            for s in 0..pn.n_sym() {
                if !pn.tradable[s] || pn.is_haven[s] || !pn.has_bar(s, t) {
                    continue;
                }
                let pr = pn.p_abs[s][t];
                let (a, z) = (pn.last[s][t], pn.last[s][t + h]);
                if !(pr.is_finite() && a.is_finite() && z.is_finite() && a > 0.0) {
                    continue;
                }
                let up = z > a;
                tot += 1;
                ups += up as usize;
                psum += pr;
                brier += (pr - up as u8 as f64).powi(2);
                if (pr > 0.5) == up {
                    hit += 1;
                }
            }
        }
        let sells: Vec<_> = r.trades.iter().filter(|x| !x.buy && x.t >= *b && x.t < e).collect();
        let wins = sells.iter().filter(|x| x.pnl > 0.0).count();
        let changes = prev.map(|q| describe_changes(q, p)).unwrap_or_else(|| vec!["primo studio".to_string()]);
        periods.push(json!({
            "da": day_to_date(pn.days[*b]), "a": day_to_date(pn.days[e - 1]), "rendimento": ret, "indice": bret,
            "previsioniVerificate": tot, "previsioniGiuste": if tot > 0 { Some(hit as f64 / tot as f64) } else { None },
            "pMedia": if tot > 0 { Some(psum / tot as f64) } else { None }, "frequenzaRialzi": if tot > 0 { Some(ups as f64 / tot as f64) } else { None },
            "brier": if tot > 0 { Some(brier / tot as f64) } else { None },
            "vendite": sells.len(), "venditeInProfitto": wins, "studioDal": state.lezioni.get(i).map(|l| l.inizio_studio.clone()),
            "imparato": summary(p), "cambiamenti": changes,
        }));
        prev = Some(p);
    }
    // operazioni peggiori e migliori
    let mut sells: Vec<_> = r.trades.iter().filter(|x| !x.buy).collect();
    sells.sort_by(|a, b| a.ret.total_cmp(&b.ret));
    let tr = |x: &&crate::engine::Trade| json!({ "data": day_to_date(pn.days[x.t]), "titolo": pn.syms[x.s], "rendimento": x.ret, "pnl": x.pnl, "giorni": x.hold_days, "motivo": x.reason.name() });
    let worst: Vec<Value> = sells.iter().take(8).map(tr).collect();
    let best: Vec<Value> = sells.iter().rev().take(5).map(tr).collect();
    // peggior calo
    let (mut peak, mut peak_i, mut dd, mut dd_a, mut dd_b) = (f64::MIN, 0usize, 0.0f64, 0usize, 0usize);
    for (i, v) in r.equity.iter().enumerate() {
        if *v > peak {
            peak = *v;
            peak_i = i;
        }
        let d = v / peak - 1.0;
        if d < dd {
            dd = d;
            dd_a = peak_i;
            dd_b = i;
        }
    }
    let lost = periods.iter().filter(|p| p["rendimento"].as_f64().unwrap_or(0.0) < p["indice"].as_f64().unwrap_or(f64::NAN)).count();
    let curve: Vec<Value> = (0..r.equity.len())
        .step_by(if r.equity.len() > 1500 { 2 } else { 1 })
        .map(|i| json!({ "data": day_to_date(pn.days[t0 + i]), "aegis": r.equity[i], "benchmark": r.bench.get(i) }))
        .collect();
    let mut pos: Vec<Value> = r
        .final_positions
        .iter()
        .map(|(s, q)| {
            let fa = pn.adj(*s, t_last);
            let last = pn.last[*s][t_last];
            json!({ "titolo": pn.syms[*s], "simbolo": pn.syms[*s], "azioni": q.qty * fa, "prezzoMedio": q.cost / q.qty / fa, "ultimo": last / fa, "valore": q.qty * last, "pnl": last / (q.cost / q.qty) - 1.0 })
        })
        .collect();
    pos.sort_by(|a, b| b["valore"].as_f64().unwrap_or(0.0).total_cmp(&a["valore"].as_f64().unwrap_or(0.0)));
    let eq = *r.equity.last().unwrap_or(&state.capitale);
    let eq_safe = eq.max(1e-9);
    let recent: Vec<Value> = r
        .trades
        .iter()
        .rev()
        .take(150)
        .map(|x| json!({ "data": day_to_date(pn.days[x.t]), "lato": if x.buy { "ACQUISTO" } else { "VENDITA" }, "titolo": pn.syms[x.s], "azioni": x.qty * pn.adj(x.s, x.t), "prezzo": pn.quoted(x.s, x.t, x.price), "pnl": if x.buy { None } else { Some(x.pnl) }, "commissione": x.fee, "tasse": x.tax, "motivo": x.reason.name() }))
        .collect();
    let next_study = sch.last().map(|x| x.0 + state.mesi_per_periodo * 21);
    // portafoglio obiettivo per la prossima apertura (posizioni attuali corrette dagli ordini in attesa):
    // e' quello che il conto reale deve copiare
    let mut target: std::collections::BTreeMap<usize, f64> = r.final_positions.iter().map(|(s, q)| (*s, q.qty * pn.last[*s][t_last])).collect();
    for o in &r.pending {
        target.insert(o.s, o.target_value.max(0.0));
    }
    let goals: Vec<Value> = target
        .iter()
        .filter(|(_, v)| **v > eq * 0.001)
        .map(|(s, v)| {
            let fa = pn.adj(*s, t_last);
            json!({ "titolo": pn.syms[*s], "peso": v / eq_safe, "ultimo": pn.last[*s][t_last] / fa, "motivo": r.pending.iter().find(|o| o.s == *s).map(|o| o.reason.name()).unwrap_or("mantenimento") })
        })
        .collect();
    let mut full_universe = st.universe.active_symbols();
    for sh in &st.universe.safe_haven {
        if !sh.is_empty() && !full_universe.contains(sh) {
            full_universe.push(sh.clone());
        }
    }
    json!({
        "inizio": state.inizio, "fine": day_to_date(pn.days[t_last]), "capitale": state.capitale, "valore": eq,
        "rendimento": eq / state.capitale - 1.0, "cagr": m.cagr, "maxDrawdown": m.max_dd, "sharpe": m.sharpe,
        "indiceRendimento": r.bench.last().map(|b| b / state.capitale - 1.0), "indiceCagr": mb.cagr, "indiceMaxDrawdown": mb.max_dd,
        "commissioni": r.fees, "tasse": r.taxes, "zainetto": r.loss_carry.max(0.0), "liquidita": r.final_cash, "studi": state.lezioni.len(), "mesiPerPeriodo": state.mesi_per_periodo,
        "prossimoStudioTraSedute": next_study.map(|x| x.saturating_sub(t_last)),
        "periodi": periods, "periodiSottoIndice": lost, "peggiori": worst, "migliori": best,
        "peggiorCalo": { "valore": dd, "da": day_to_date(pn.days[t0 + dd_a]), "a": day_to_date(pn.days[t0 + dd_b]) },
        "posizioni": pos, "operazioni": recent, "curva": curve, "benchmark": st.universe.benchmark, "obiettivi": goals,
        "universo": full_universe,
        "valuta": if st.base_currency.is_empty() { "USD".to_string() } else { st.base_currency.to_uppercase() },
    })
}

fn summary(p: &Params) -> Value {
    json!({
        "titoli": p.top_n, "ribilanciamentoSedute": p.rebalance_days, "pesoMomentum12m": p.w_mom_12_1, "pesoMomentum6m": p.w_mom_6,
        "pesoMomentum3m": p.w_mom_3, "pesoModello": p.w_model, "pesoBassaVolatilita": p.w_low_vol, "volatilitaObiettivo": p.target_vol,
        "stopAtr": p.atr_stop_mult, "filtroTrend": p.trend_filter, "pesoMassimo": p.max_weight,
    })
}

/// Cosa e' cambiato tra due studi, in parole.
fn describe_changes(a: &Params, b: &Params) -> Vec<String> {
    let mut v = Vec::new();
    if a.top_n != b.top_n {
        v.push(format!("titoli in portafoglio {} -> {}", a.top_n, b.top_n));
    }
    if a.rebalance_days != b.rebalance_days {
        v.push(format!("ribilanciamento ogni {} -> {} sedute", a.rebalance_days, b.rebalance_days));
    }
    let w = |name: &str, x: f64, y: f64, v: &mut Vec<String>| {
        if (x - y).abs() > 0.3 {
            v.push(format!("{name} {} ({:.2} -> {:.2})", if y > x { "piu' importante" } else { "meno importante" }, x, y));
        }
    };
    w("momentum 12 mesi", a.w_mom_12_1, b.w_mom_12_1, &mut v);
    w("momentum 6 mesi", a.w_mom_6, b.w_mom_6, &mut v);
    w("momentum 3 mesi", a.w_mom_3, b.w_mom_3, &mut v);
    w("modello probabilistico", a.w_model, b.w_model, &mut v);
    w("bassa volatilita'", a.w_low_vol, b.w_low_vol, &mut v);
    if (a.target_vol > 0.0) != (b.target_vol > 0.0) {
        v.push(if b.target_vol > 0.0 { "attiva il controllo della volatilita'".into() } else { "toglie il controllo della volatilita'".into() });
    }
    if a.trend_filter != b.trend_filter {
        v.push(if b.trend_filter { "compra solo sopra la media a 200 sedute".into() } else { "toglie il filtro di trend".into() });
    }
    if v.is_empty() {
        v.push("conferma la strategia precedente".into());
    }
    v
}

/// Testo per la riga di comando.
pub fn print(rep: &Value) {
    let p = |v: &Value| v.as_f64().map(|x| format!("{:+.2}%", x * 100.0)).unwrap_or_else(|| "n/d".into());
    println!("\n=== Simulazione che impara: dal {} al {} ===", rep["inizio"].as_str().unwrap_or(""), rep["fine"].as_str().unwrap_or(""));
    println!(
        "Capitale {:.2} -> {:.2} ({}), CAGR {}, calo massimo {} | indice {}: {} (CAGR {})",
        rep["capitale"].as_f64().unwrap_or(0.0),
        rep["valore"].as_f64().unwrap_or(0.0),
        p(&rep["rendimento"]),
        p(&rep["cagr"]),
        p(&rep["maxDrawdown"]),
        rep["benchmark"].as_str().unwrap_or(""),
        p(&rep["indiceRendimento"]),
        p(&rep["indiceCagr"])
    );
    println!("Studi fatti: {} (uno ogni {} mesi, ognuno solo sui dati gia' visti)\n", rep["studi"], rep["mesiPerPeriodo"]);
    println!("{:<24} {:>10} {:>10} {:>12}  {}", "Periodo", "AEGIS", "Indice", "Prev. giuste", "Cosa ha imparato");
    for x in rep["periodi"].as_array().into_iter().flatten() {
        println!(
            "{:<24} {:>10} {:>10} {:>12}  {}",
            format!("{} -> {}", x["da"].as_str().unwrap_or(""), x["a"].as_str().unwrap_or("")),
            p(&x["rendimento"]),
            p(&x["indice"]),
            x["previsioniGiuste"].as_f64().map(|v| format!("{:.0}%", v * 100.0)).unwrap_or_else(|| "-".into()),
            x["cambiamenti"].as_array().map(|a| a.iter().filter_map(|s| s.as_str()).collect::<Vec<_>>().join("; ")).unwrap_or_default()
        );
    }
    println!("\nCome sbaglia: periodi sotto l'indice {} su {}; peggior calo {} ({} -> {})", rep["periodiSottoIndice"], rep["periodi"].as_array().map(|a| a.len()).unwrap_or(0), p(&rep["peggiorCalo"]["valore"]), rep["peggiorCalo"]["da"].as_str().unwrap_or(""), rep["peggiorCalo"]["a"].as_str().unwrap_or(""));
    println!("Operazioni peggiori:");
    for x in rep["peggiori"].as_array().into_iter().flatten() {
        println!("  {} {:<10} {:>9} dopo {:>4} sedute ({})", x["data"].as_str().unwrap_or(""), x["titolo"].as_str().unwrap_or(""), p(&x["rendimento"]), x["giorni"], x["motivo"].as_str().unwrap_or(""));
    }
}

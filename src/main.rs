//! AEGIS - bot quantitativo per il mercato azionario.
//! Fusione e riscrittura in Rust di aegis-trader (Python) e BotMercati (C#).

mod analysis;
mod bot;
mod broker;
mod config;
mod data;
mod engine;
mod fx;
mod gui_api;
mod indicators;
mod kaira_ai;
mod learn;
mod live;
mod metrics;
mod model;
mod montecarlo;
mod news_radar;
mod notify;
mod optimize;
mod panel;
mod paper;
mod prob;
mod server;
mod stress;

use analysis::{pct, pctu};
use config::{Params, Settings};
use std::collections::HashMap;
use std::fmt::Write as _;
use std::path::{Path, PathBuf};
use std::time::Instant;

const HELP: &str = r#"
AEGIS - bot quantitativo per azioni ed ETF (Rust)

USO: aegis <comando> [opzioni]      (senza comandi: menu interattivo)

COMANDI
  aggiorna                 Scarica/aggiorna i dati storici (Yahoo Finance)
  segnali [--capitale X]   Portafoglio consigliato per la prossima seduta
  analizza <TITOLO>        Analisi statistica e probabilistica di un titolo
  backtest [--da AAAA-MM-GG] [--a AAAA-MM-GG] [--capitale X]
                           Simulazione storica con costi e tasse italiane
  calibra [--prove 2000] [--dd 0.40] [--consistenza 0] [--anni-training N] [--anni-test 2] [--ensemble N] [--seme 1]
                           Calibra i parametri in walk-forward e li salva in aegis.toml
                           (anni di training ed ensemble predefiniti: training_years / ensemble_size del file)
                           (--crash-calo 0.12 --crash-esposizione 0.2: crash guard; calo 0 = spento;
                            --crash-calibrato: soglie scelte dalla calibrazione in ogni finestra;
                            --perdite-fiscali: prova anche la vendita fiscale delle perdite;
                            --esplora-nuove: include HRP, cooldown post-stop e StoplossGuard nella ricerca)
  modello                  Qualita' out-of-sample del modello probabilistico
  montecarlo [--anni N] [--percorsi N]
                           Distribuzione dei risultati futuri (block bootstrap)
  paper avvia [--capitale X] [--da AAAA-MM-GG]
  paper stato              Paper trading: posizioni, P&L e ordini per domani
  simula [--da AAAA-MM-GG] [--capitale X] [--mesi 6] [--prove 1000] [--continua]
                           Simulazione che impara: ogni N mesi ristudia il mercato (solo sul passato),
                           ricalibra e continua a investire; poi studia i propri errori
  verifica                 Test automatici su mercati sintetici (look-ahead, rumore, ecc.)
  stato                    Quadro sinottico multi-mercato (Europa, USA, Crypto: regime, Stage 2, top leader)
  server [--porta 8791] [--apri]
                           Interfaccia grafica nel browser (la usa anche AEGIS.Desktop)
  aiuto                    Questo messaggio

OPZIONI GLOBALI
  --config <file>          File di configurazione (default: aegis.toml)
  --offline                Usa solo i dati in cache, senza scaricare

AVVERTENZA: AEGIS e' uno strumento di analisi statistica. Non e' consulenza finanziaria
e i rendimenti passati o simulati non garantiscono quelli futuri.
"#;

/// Numero in formato italiano o inglese: "10.000" -> 10000, "10.000,50" -> 10000.5,
/// "0,25" -> 0.25, "0.25" -> 0.25, "1500" -> 1500.
fn parse_num(v: &str) -> Option<f64> {
    let t = v.trim().replace(['€', ' ', '_'], "");
    let s = if t.contains(',') {
        t.replace('.', "").replace(',', ".")
    } else {
        // "10.000" o "1.250.000": punti come separatori delle migliaia
        let parts: Vec<&str> = t.split('.').collect();
        if parts.len() >= 2 && parts[1..].iter().all(|p| p.len() == 3 && p.chars().all(|c| c.is_ascii_digit())) && parts[0].len() <= 3 && !parts[0].is_empty() && parts[0] != "0" {
            t.replace('.', "")
        } else {
            t
        }
    };
    s.parse::<f64>().ok().filter(|x| x.is_finite())
}

struct Args {
    cmd: String,
    pos: Vec<String>,
    opt: HashMap<String, String>,
    flags: Vec<String>,
}

fn parse_args() -> Args {
    let raw: Vec<String> = std::env::args().skip(1).collect();
    let mut a = Args { cmd: String::new(), pos: vec![], opt: HashMap::new(), flags: vec![] };
    let mut i = 0;
    while i < raw.len() {
        let x = &raw[i];
        if let Some(k) = x.strip_prefix("--") {
            // un'opzione seguita da un'altra "--opzione" e' un flag (es. --crash-calibrato --config x)
            if k == "offline" || raw.get(i + 1).is_some_and(|n| n.starts_with("--")) {
                a.flags.push(k.to_string());
            } else if i + 1 < raw.len() {
                a.opt.insert(k.to_string(), raw[i + 1].clone());
                i += 1;
            } else {
                a.flags.push(k.to_string());
            }
        } else if a.cmd.is_empty() {
            a.cmd = x.to_lowercase();
        } else {
            a.pos.push(x.clone());
        }
        i += 1;
    }
    a
}

impl Args {
    fn f64(&self, k: &str) -> Option<f64> {
        let v = self.opt.get(k)?;
        match parse_num(v) {
            Some(x) => Some(x),
            None => {
                eprintln!("Errore: valore non valido per --{k}: '{v}' (esempi validi: 10000, 10.000, 10000,50)");
                std::process::exit(2);
            }
        }
    }
    fn usize(&self, k: &str) -> Option<usize> {
        let v = self.opt.get(k)?;
        match v.trim().parse::<usize>() {
            Ok(x) => Some(x),
            Err(_) => {
                eprintln!("Errore: --{k} richiede un numero intero, ricevuto '{v}'");
                std::process::exit(2);
            }
        }
    }
}

/// Carica le serie e, se configurata una valuta base, le converte.
fn load_series(st: &Settings, max_age: u64, offline: bool) -> Vec<data::Series> {
    let dir = Path::new(&st.data_dir);
    let mut series = data::load_many(&st.all_symbols(), dir, max_age, offline);
    if st.weekdays_only {
        // crypto: il bot opera dal lunedi' al venerdi'; il weekend confluisce nella barra del lunedi'
        for s in series.iter_mut().filter(|s| s.symbol != st.universe.vix) {
            data::fold_weekends(s);
        }
    }
    if !st.base_currency.is_empty() {
        eprintln!("Converto i prezzi in {} con i cambi storici giornalieri...", st.base_currency.to_uppercase());
        fx::convert_all(&mut series, &st.base_currency, &st.universe.currencies, &[st.universe.vix.clone()], dir, max_age, offline);
    }
    series
}

fn prepare(st: &Settings, offline: bool) -> Result<panel::Panel, String> {
    let t = Instant::now();
    let syms = st.all_symbols();
    eprintln!("Carico {} titoli{}...", syms.len(), if offline { " (offline)" } else { "" });
    let series = load_series(st, st.cache_hours, offline);
    if series.is_empty() {
        return Err("nessun dato disponibile: controlla la connessione e lancia `aegis aggiorna`".into());
    }
    let mut pn = panel::build(&series, st)?;
    eprintln!("Addestro il modello probabilistico (walk-forward, orizzonte {} giorni)...", st.model_horizon);
    model::train(&mut pn, st.model_horizon, st.model_lr, st.model_l2);
    eprintln!("Pronto in {:.1}s: {} titoli, {} sedute ({} -> {}).\n", t.elapsed().as_secs_f64(), pn.n_sym(), pn.n_days(), data::day_to_date(pn.days[0]), data::day_to_date(*pn.days.last().unwrap()));
    Ok(pn)
}

fn print_metrics_table(rows: &[(&str, &metrics::Metrics)]) -> String {
    let mut s = String::new();
    let _ = write!(s, "{:<26}", "");
    for (n, _) in rows {
        let _ = write!(s, "{:>16}", n);
    }
    s.push('\n');
    let line = |s: &mut String, lab: &str, f: &dyn Fn(&metrics::Metrics) -> String| {
        let _ = write!(s, "{:<26}", lab);
        for (_, m) in rows {
            let _ = write!(s, "{:>16}", f(m));
        }
        s.push('\n');
    };
    line(&mut s, "Rendimento totale", &|m| pct(m.total_return));
    line(&mut s, "CAGR (annuo composto)", &|m| pct(m.cagr));
    line(&mut s, "Volatilita' annua", &|m| pctu(m.vol));
    line(&mut s, "Sharpe", &|m| format!("{:.2}", m.sharpe));
    line(&mut s, "Sortino", &|m| format!("{:.2}", m.sortino));
    line(&mut s, "Max drawdown", &|m| pct(m.max_dd));
    line(&mut s, "Calmar", &|m| format!("{:.2}", m.calmar));
    line(&mut s, "Ulcer Index", &|m| pctu(m.ulcer_index));
    line(&mut s, "Omega Ratio", &|m| if m.omega.is_finite() { format!("{:.2}", m.omega) } else { "inf".into() });
    line(&mut s, "Tail Ratio (P95/P05)", &|m| format!("{:.2}", m.tail_ratio));
    line(&mut s, "VaR / CVaR 95% (gg)", &|m| format!("{} / {}", pct(m.var_95), pct(m.cvar_95)));
    line(&mut s, "Anni positivi", &|m| pctu(m.pct_pos_years));
    line(&mut s, "Anno peggiore", &|m| pct(m.worst_year));
    line(&mut s, "Anno migliore", &|m| pct(m.best_year));
    s
}

/// CAGR di un buy & hold liquidato alla fine con tassazione della plusvalenza.
/// `basis` = costo fiscale finale (capitale + dividendi netti reinvestiti); None = capitale.
fn after_tax_cagr(eq: &[f64], days: &[i64], st: &Settings, basis: Option<f64>) -> f64 {
    if eq.len() < 2 || days.len() < 2 {
        return f64::NAN;
    }
    let c = st.capital;
    let v = *eq.last().unwrap();
    let b = basis.filter(|x| x.is_finite()).unwrap_or(c);
    let net = if st.tax.enabled { v - st.tax.rate * (v - b).max(0.0) } else { v };
    let years = (days[days.len() - 1] - days[0]) as f64 / 365.25;
    (net / c).powf(1.0 / years.max(1e-3)) - 1.0
}

fn cmd_backtest(pn: &panel::Panel, st: &Settings, a: &Args, cfg: &Path) -> Result<(), String> {
    let from = a.opt.get("da").cloned().unwrap_or(st.backtest_start.clone());
    let t0 = pn.day_index(data::date_to_day(&from).ok_or("data --da non valida")?);
    let t1 = match a.opt.get("a") {
        Some(d) => pn.day_index(data::date_to_day(d).ok_or("data --a non valida")? + 1),
        None => pn.n_days(),
    };
    let t1 = t1.min(pn.n_days());
    if t0 >= pn.n_days() || t1 < t0 + 2 {
        return Err(format!(
            "intervallo di date non valido: dati disponibili dal {} al {}",
            data::day_to_date(pn.days[0]),
            data::day_to_date(*pn.days.last().unwrap())
        ));
    }
    let mut st2 = st.clone();
    if let Some(c) = a.f64("capitale") {
        st2.capital = c;
    }
    // impostazioni modificate solo per questo test (dalla pagina Backtest): --p.campo strategia, --c.campo costi, --t.campo tasse
    let mut changed = serde_json::Map::new();
    st2.params = override_fields(&st2.params, "p.", &a.opt, &mut changed)?;
    for e in st2.ensemble.iter_mut() {
        *e = override_fields(e, "p.", &a.opt, &mut serde_json::Map::new())?;
        e.sanitize();
    }
    st2.params.sanitize();
    st2.costs = override_fields(&st2.costs, "c.", &a.opt, &mut changed)?;
    st2.tax = override_fields(&st2.tax, "t.", &a.opt, &mut changed)?;
    let use_ens = !matches!(a.opt.get("ensemble").map(String::as_str), Some("no" | "false" | "0"));
    if !use_ens {
        st2.ensemble.clear();
        changed.insert("ensemble".into(), serde_json::json!(false));
    }
    if let Some(unknown) = a.opt.keys().find(|k| k.contains('.') && !["p.", "c.", "t."].iter().any(|p| k.starts_with(p))) {
        return Err(format!("impostazione sconosciuta: --{unknown}"));
    }
    if !changed.is_empty() {
        println!("Impostazioni modificate per questo test: {}", serde_json::Value::Object(changed.clone()));
    }
    let tm = Instant::now();
    let r = optimize::run_ens(pn, &st2, &st2.params, &st2.ensemble, t0, t1);
    let m = metrics::of_result(&r, &pn.days);
    // benchmark misurato dal capitale iniziale (come AEGIS): include commissione d'ingresso e primo giorno
    let mb = if t0 > 0 && !r.bench.is_empty() {
        let mut bv = vec![st2.capital];
        bv.extend_from_slice(&r.bench);
        metrics::from_equity(&bv, &pn.days[t0 - 1..t0 + r.bench.len()])
    } else {
        metrics::from_equity(&r.bench, &pn.days[t0..t0 + r.bench.len()])
    };
    println!(
        "=== AEGIS backtest {} -> {} | capitale {:.0} | {:.2}s ===\n",
        data::day_to_date(pn.days[t0]),
        data::day_to_date(pn.days[t1 - 1]),
        st2.capital,
        tm.elapsed().as_secs_f64()
    );
    print!("{}", print_metrics_table(&[("AEGIS", &m), (st.universe.benchmark.as_str(), &mb)]));
    println!("\nCapitale finale: {:.2} (benchmark {:.2}, al lordo delle tasse finali)", r.equity.last().copied().unwrap_or(st2.capital), r.bench.last().unwrap_or(&0.0));
    println!(
        "CAGR benchmark se venduto alla fine e tassato: {}  (AEGIS e' gia' netto di tasse e costi)",
        pct(after_tax_cagr(&r.bench, &pn.days[t0..t0 + r.bench.len()], &st2, r.bench_basis.last().copied()))
    );
    println!(
        "Operazioni chiuse {} | vincenti {} | profit factor {:.2} | guadagno medio {} | perdita media {} | durata media {:.0} sedute",
        m.n_trades,
        pctu(m.win_rate),
        m.profit_factor,
        pct(m.avg_win),
        pct(m.avg_loss),
        m.avg_hold
    );
    println!("Esposizione media {} | commissioni {:.2} | tasse pagate {:.2} | ribilanciamenti {}", pctu(m.exposure), r.fees, r.taxes, r.rebalances);
    println!("\nRendimenti per anno:");
    let by: HashMap<i32, f64> = mb.yearly.iter().cloned().collect();
    for (y, v) in &m.yearly {
        println!("  {y}: {:>9}   (benchmark {:>9})", pct(*v), pct(*by.get(y).unwrap_or(&f64::NAN)));
    }
    // contributo per titolo
    let mut contrib: HashMap<usize, f64> = HashMap::new();
    for t in r.trades.iter().filter(|x| !x.buy) {
        *contrib.entry(t.s).or_default() += t.pnl;
    }
    let mut cv: Vec<(usize, f64)> = contrib.into_iter().collect();
    cv.sort_by(|a, b| b.1.total_cmp(&a.1));
    // --- studio degli errori: i peggiori cali e cosa c'era in portafoglio ---
    let eps = metrics::drawdown_episodes(&r.equity, 0.15);
    if !eps.is_empty() {
        println!("\nPeggiori cali (oltre -15%) e cosa c'era in portafoglio all'inizio:");
        for (pk, tr, rec, depth) in eps.iter().take(6) {
            let (tp, tt) = (t0 + pk, t0 + tr);
            let bench = match pn.bench {
                Some(b) => pn.last[b][tt] / pn.last[b][tp] - 1.0,
                None => f64::NAN,
            };
            // posizioni al picco ricostruite dalle operazioni
            let mut q: HashMap<usize, f64> = HashMap::new();
            for x in r.trades.iter().filter(|x| x.t <= tp) {
                *q.entry(x.s).or_default() += if x.buy { x.qty } else { -x.qty };
            }
            let mut held: Vec<(usize, f64)> = q
                .into_iter()
                .filter(|(_, v)| *v > 1e-9)
                .map(|(s, v)| (s, v * pn.last[s][tp]))
                .collect();
            let tot: f64 = held.iter().map(|x| x.1).sum::<f64>().max(1e-9);
            held.sort_by(|a, b| b.1.total_cmp(&a.1));
            let names: Vec<String> = held.iter().take(6).map(|(s, v)| format!("{} {:.0}%", pn.syms[*s], v / tot * 100.0)).collect();
            println!(
                "  {} -> {} ({}) {:>8}  benchmark {:>8} | {}",
                data::day_to_date(pn.days[tp]),
                data::day_to_date(pn.days[tt]),
                match rec {
                    Some(k) => format!("recuperato in {} sedute", k - pk),
                    None => "non ancora recuperato".to_string(),
                },
                pct(*depth),
                pct(bench),
                names.join(", ")
            );
        }
    }
    println!("\nMigliori contributi (P&L realizzato):");
    for (s, v) in cv.iter().take(5) {
        println!("  {:<8} {:>12.2}", pn.syms[*s], v);
    }
    println!("Peggiori contributi:");
    for (s, v) in cv.iter().rev().take(5) {
        println!("  {:<8} {:>12.2}", pn.syms[*s], v);
    }
    std::fs::create_dir_all("risultati").ok();
    let mut csv = String::from("data,aegis,benchmark,esposizione\n");
    for i in 0..r.equity.len() {
        let _ = writeln!(csv, "{},{:.2},{:.2},{:.3}", data::day_to_date(pn.days[t0 + i]), r.equity[i], r.bench.get(i).unwrap_or(&f64::NAN), r.exposure[i]);
    }
    std::fs::write("risultati/backtest_equity.csv", csv).ok();
    let mut tcsv = String::from("data,titolo,operazione,quantita,prezzo,commissione,pnl,tassa,motivo\n");
    for t in &r.trades {
        let _ = writeln!(tcsv, "{},{},{},{:.4},{:.4},{:.2},{:.2},{:.2},{}", data::day_to_date(pn.days[t.t]), pn.syms[t.s], if t.buy { "ACQUISTO" } else { "VENDITA" }, t.qty, t.price, t.fee, t.pnl, t.tax, t.reason.name());
    }
    std::fs::write("risultati/backtest_operazioni.csv", tcsv).ok();
    // risultato completo per l'interfaccia grafica (ultimo + storico)
    let mj = |m: &metrics::Metrics, fin: f64| {
        serde_json::json!({
            "cagr": m.cagr, "maxDrawdown": m.max_dd, "sharpe": m.sharpe, "sortino": m.sortino, "calmar": m.calmar,
            "volatilita": m.vol, "vincenti": m.win_rate, "operazioni": m.n_trades, "esposizione": m.exposure,
            "profitFactor": if m.profit_factor.is_finite() { serde_json::json!(m.profit_factor) } else { serde_json::json!("∞") }, "rendimento": m.total_return, "finale": fin,
            "ulcerIndex": m.ulcer_index, "martinRatio": m.martin_ratio, "omega": if m.omega.is_finite() { serde_json::json!(m.omega) } else { serde_json::json!("∞") }, "tailRatio": m.tail_ratio,
            "drawdownMedio": m.avg_dd, "tempoUnderwater": m.time_underwater_pct,
            "psr": m.psr, "minTrackAnni": m.min_track_years,
            "var95": m.var_95, "cvar95": m.cvar_95, "recoveryFactor": m.recovery_factor,
            "skewness": m.skewness, "kurtosis": m.kurtosis,
            "payoffRatio": m.payoff_ratio, "expectancy": m.expectancy,
            "maxConsecWins": m.max_consec_wins, "maxConsecLosses": m.max_consec_losses,
            "migliorMese": m.best_month, "peggiorMese": m.worst_month, "mesiPositivi": m.pct_pos_months
        })
    };
    let bs = metrics::vs_benchmark(&r.equity, &r.bench);
    let stem = cfg.file_stem().and_then(|x| x.to_str()).unwrap_or("aegis").to_string();
    let by_b: HashMap<i32, f64> = mb.yearly.iter().cloned().collect();
    let avg_eq = if r.equity.is_empty() { st2.capital } else { r.equity.iter().sum::<f64>() / r.equity.len() as f64 }.max(1.0);
    let tot_traded: f64 = r.trades.iter().map(|t| t.qty * t.price).sum();
    let turnover_ann = (tot_traded * 0.5) / avg_eq / m.years.max(1e-3);
    let friction_ann = (r.fees + r.taxes) / avg_eq / m.years.max(1e-3);
    // Profit/Loss Attribution per titolo (OpenBB / QuantStats): Top 5 contributori e Top 5 detrattori
    let mut by_sym: HashMap<String, (f64, usize, usize, f64)> = HashMap::new();
    for tr in r.trades.iter().filter(|t| !t.buy) {
        let e = by_sym.entry(pn.syms[tr.s].clone()).or_insert((0.0, 0, 0, 0.0));
        e.0 += tr.pnl;
        e.1 += 1;
        if tr.pnl > 0.0 { e.2 += 1; }
        e.3 += tr.tax + tr.fee;
    }
    let mut attr_all: Vec<(String, f64, usize, f64, f64)> = by_sym
        .into_iter()
        .map(|(sym, (pnl, n, w, cost))| (sym, pnl, n, if n > 0 { w as f64 / n as f64 } else { 0.0 }, cost))
        .collect();
    attr_all.sort_by(|a, b| b.1.total_cmp(&a.1));
    let top_contrib: Vec<serde_json::Value> = attr_all
        .iter()
        .filter(|x| x.1 > 0.0)
        .take(5)
        .map(|(s, pnl, n, wr, c)| serde_json::json!({ "titolo": s, "pnl": pnl, "operazioni": n, "vincenti": wr, "costiTasse": c }))
        .collect();
    let top_detract: Vec<serde_json::Value> = attr_all
        .iter()
        .rev()
        .filter(|x| x.1 < 0.0)
        .take(5)
        .map(|(s, pnl, n, wr, c)| serde_json::json!({ "titolo": s, "pnl": pnl, "operazioni": n, "vincenti": wr, "costiTasse": c }))
        .collect();
    let roll12 = metrics::rolling_sharpe_stats(&r.equity, 252, 5).map(|rs| {
        serde_json::json!({
            "finestre": rs.n_windows,
            "pctPositivi": rs.pct_pos_sharpe,
            "pctSopra1": rs.pct_sharpe_above_1,
            "sharpeMediano": rs.median_sharpe,
            "sharpeMin": rs.min_sharpe,
            "sharpeMax": rs.max_sharpe,
            "volMedia": rs.avg_vol,
        })
    });
    let full = serde_json::json!({
        "id": format!("{}_{}", chrono::Local::now().format("%Y%m%d_%H%M%S"), stem), "creato": chrono::Local::now().timestamp(),
        "mercato": cfg.to_string_lossy(), "da": data::day_to_date(pn.days[t0]), "a": data::day_to_date(pn.days[t1 - 1]), "capitale": st2.capital,
        "benchmark": st.universe.benchmark, "valuta": if st.base_currency.is_empty() { "USD".to_string() } else { st.base_currency.to_uppercase() },
        "aegis": mj(&m, r.equity.last().copied().unwrap_or(st2.capital)), "indice": mj(&mb, *r.bench.last().unwrap_or(&f64::NAN)),
        "vsIndice": { "alpha": bs.alpha_ann, "beta": bs.beta, "correlazione": bs.corr, "trackingError": bs.tracking_error, "informationRatio": bs.info_ratio, "upCapture": bs.up_capture, "downCapture": bs.down_capture },
        "rolling12m": roll12,
        "attribuzione": { "migliori": top_contrib, "peggiori": top_detract },
        "indiceNettoCagr": after_tax_cagr(&r.bench, &pn.days[t0..t0 + r.bench.len()], &st2, r.bench_basis.last().copied()),
        "commissioni": r.fees, "tasse": r.taxes, "ribilanciamenti": r.rebalances, "turnoverAnnuo": turnover_ann, "attritoAnnuo": friction_ann, "modifiche": changed, "ensemble": use_ens,
        "annuali": m.yearly.iter().map(|(y, v)| serde_json::json!({ "anno": y, "aegis": v, "indice": by_b.get(y) })).collect::<Vec<_>>(),
        "mensili": m.monthly.iter().map(|(y, mo, v)| serde_json::json!({ "anno": y, "mese": mo, "aegis": v })).collect::<Vec<_>>(),
        "curva": (0..r.equity.len()).step_by(if r.equity.len() > 2500 { 2 } else { 1 })
            .map(|i| serde_json::json!({ "data": data::day_to_date(pn.days[t0 + i]), "aegis": r.equity[i], "benchmark": r.bench.get(i) })).collect::<Vec<_>>(),
        "operazioni": r.trades.iter().rev().take(2000).map(|t| serde_json::json!({
            "data": data::day_to_date(pn.days[t.t]), "titolo": pn.syms[t.s], "lato": if t.buy { "ACQUISTO" } else { "VENDITA" },
            "quantita": t.qty * pn.adj(t.s, t.t), "prezzo": pn.quoted(t.s, t.t, t.price), "commissione": t.fee,
            "pnl": if t.buy { None } else { Some(t.pnl) }, "tasse": t.tax, "motivo": t.reason.name() })).collect::<Vec<_>>(),
    });
    gui_api::save_backtest(&full);
    println!("\nDettagli salvati in risultati/backtest_equity.csv e risultati/backtest_operazioni.csv");
    Ok(())
}

/// Sostituisce i campi di una struttura di configurazione con le opzioni `--<prefisso><campo> valore`.
/// Il tipo del valore segue quello del campo (vero/falso, intero, numero); un campo inesistente e' un errore.
fn override_fields<T: serde::Serialize + serde::de::DeserializeOwned>(
    x: &T,
    prefix: &str,
    opt: &HashMap<String, String>,
    changed: &mut serde_json::Map<String, serde_json::Value>,
) -> Result<T, String> {
    let mut v = serde_json::to_value(x).map_err(|e| e.to_string())?;
    let obj = v.as_object_mut().ok_or("configurazione non valida")?;
    let mut keys: Vec<&String> = opt.keys().filter(|k| k.starts_with(prefix)).collect();
    keys.sort();
    for k in keys {
        let field = &k[prefix.len()..];
        let raw = opt[k].trim();
        let old = obj.get(field).ok_or_else(|| format!("impostazione sconosciuta: --{k}"))?;
        let new = match old {
            serde_json::Value::Bool(_) => serde_json::Value::Bool(match raw {
                "true" | "si" | "1" => true,
                "false" | "no" | "0" => false,
                _ => return Err(format!("--{k}: scrivi si oppure no")),
            }),
            serde_json::Value::Number(n) if n.is_u64() => {
                serde_json::json!(raw.parse::<u64>().map_err(|_| format!("--{k}: serve un numero intero"))?)
            }
            serde_json::Value::Number(_) => {
                // formato macchina (punto decimale): "2.125" e' 2,125 e non duemila
                let f = raw.replace(',', ".").parse::<f64>().ok().filter(|f| f.is_finite()).ok_or_else(|| format!("--{k}: numero non valido"))?;
                serde_json::json!(f)
            }
            _ => return Err(format!("--{k}: impostazione non modificabile")),
        };
        changed.insert(k.clone(), new.clone());
        obj.insert(field.to_string(), new);
    }
    serde_json::from_value(v).map_err(|e| e.to_string())
}

fn cmd_model(pn: &mut panel::Panel, st: &Settings) {
    let rep = model::train(pn, st.model_horizon, st.model_lr, st.model_l2);
    println!("=== Modello probabilistico AEGIS (orizzonte {} sedute) ===", st.model_horizon);
    println!("Tutte le misure sono OUT-OF-SAMPLE: ogni previsione e' fatta prima di conoscere l'esito.\n");
    println!("Previsioni valutate:                {}", rep.n_eval);
    println!("Frequenza base di rialzi:           {}", pctu(rep.base_rate_abs));
    println!("Accuratezza P(su):                  {}   AUC {:.3}", pctu(rep.acc_abs), rep.auc_abs);
    println!("Brier P(su): {:.4} (ingenuo {:.4}, piu' basso = meglio)", rep.brier_abs, rep.brier_abs_naive);
    println!("Accuratezza P(batte mediana):       {}   AUC {:.3}", pctu(rep.acc_rel), rep.auc_rel);
    println!("Information coefficient medio:      {:+.4}  (t-stat corretto {:.2})", rep.mean_ic, rep.ic_tstat);
    println!(
        "Rendimento medio a {} sedute: quintile migliore {} vs peggiore {} (spread {})",
        st.model_horizon,
        pct(rep.top_q_ret),
        pct(rep.bot_q_ret),
        pct(rep.top_q_ret - rep.bot_q_ret)
    );
    println!("\nCalibrazione P(su) per decili (previsto -> osservato):");
    for (p, f, n) in &rep.calibration {
        println!("  {:>6} -> {:>6}  ({} casi)", pctu(*p), pctu(*f), n);
    }
    let names = model::input_names();
    let mut w: Vec<(String, f64)> = names.iter().enumerate().map(|(i, n)| (n.clone(), rep.weights_rel[i])).collect();
    w.sort_by(|a, b| b.1.abs().total_cmp(&a.1.abs()));
    println!("\nModello P(batte mediana) - pesi appresi (ultimo stato), per importanza:");
    for (n, a) in w {
        println!("  {:<28} {:>+8.3}", n, a);
    }
    let mut bk: Vec<_> = rep.buckets.iter().filter(|b| b.2 > 200.0).collect();
    bk.sort_by(|a, b| b.1.total_cmp(&a.1));
    println!("\nModello P(su) - probabilita' di rialzo a {} sedute per stato (memoria ~10 anni):", st.model_horizon);
    for (n, p, c) in bk {
        println!("  {:<48} {:>6}  ({:.0} casi)", n, pctu(*p), c);
    }
}

/// File con la curva walk-forward (out-of-sample) salvata da `calibra`.
fn wf_file(cfg: &Path) -> PathBuf {
    let stem = cfg.file_stem().and_then(|x| x.to_str()).unwrap_or("aegis");
    PathBuf::from(format!("risultati/walkforward_{stem}.csv"))
}

fn read_wf(cfg: &Path) -> Option<(Vec<f64>, Vec<f64>)> {
    let txt = std::fs::read_to_string(wf_file(cfg)).ok()?;
    let mut e = Vec::new();
    let mut b = Vec::new();
    for l in txt.lines().skip(1) {
        let f: Vec<&str> = l.split(',').collect();
        if f.len() >= 3 {
            e.push(f[1].parse().ok()?);
            b.push(f[2].parse().ok()?);
        }
    }
    if e.len() > 250 { Some((e, b)) } else { None }
}

fn cmd_montecarlo(pn: &panel::Panel, st: &Settings, a: &Args, cfg: &Path) {
    let years = a.usize("anni").unwrap_or(1).max(1);
    let paths = a.usize("percorsi").unwrap_or(5000).max(100);
    // Preferisce i rendimenti OUT-OF-SAMPLE del walk-forward (stima onesta); altrimenti backtest.
    let (eq, be, src) = match read_wf(cfg) {
        Some((e, b)) => (e, b, "rendimenti OUT-OF-SAMPLE del walk-forward (da `calibra`)"),
        None => {
            let t0 = pn.day_index(data::date_to_day(&st.backtest_start).unwrap_or(0));
            let r = optimize::run_ens(pn, st, &st.params, &st.ensemble, t0, pn.n_days());
            (r.equity, r.bench, "rendimenti del backtest IN-SAMPLE (ottimistici: lancia prima `calibra`)")
        }
    };
    let rets = metrics::daily_returns(&eq);
    let mc = montecarlo::simulate(&rets, 252 * years, paths, 20, 7);
    let bret = metrics::daily_returns(&be);
    let mb = montecarlo::simulate(&bret, 252 * years, paths, 20, 7);
    println!("=== Monte Carlo ({} percorsi, {} anni, block bootstrap) ===", paths, years);
    println!("Fonte: {src}\n");
    println!("{:<34}{:>14}{:>14}", "", "AEGIS", st.universe.benchmark);
    let row = |l: &str, x: String, y: String| println!("{:<34}{:>14}{:>14}", l, x, y);
    row("Rendimento P5 (scenario cattivo)", pct(mc.ret_pct[0]), pct(mb.ret_pct[0]));
    row("Rendimento P25", pct(mc.ret_pct[1]), pct(mb.ret_pct[1]));
    row("Rendimento mediano", pct(mc.ret_pct[2]), pct(mb.ret_pct[2]));
    row("Rendimento P75", pct(mc.ret_pct[3]), pct(mb.ret_pct[3]));
    row("Rendimento P95 (scenario buono)", pct(mc.ret_pct[4]), pct(mb.ret_pct[4]));
    row("CAGR mediano", pct(mc.cagr_median), pct(mb.cagr_median));
    row("Probabilita' di perdita", pctu(mc.prob_loss), pctu(mb.prob_loss));
    row("Probabilita' di raddoppio", pctu(mc.prob_double), pctu(mb.prob_double));
    row("Drawdown mediano", pct(mc.dd_median), pct(mb.dd_median));
    row("Drawdown P95 (peggiore 5%)", pct(mc.dd_p95), pct(mb.dd_p95));
    row("P(drawdown > 20%)", pctu(mc.prob_dd_20), pctu(mb.prob_dd_20));
    row("P(drawdown > 35%)", pctu(mc.prob_dd_35), pctu(mb.prob_dd_35));
    println!("\nI percorsi ricampionano blocchi di 20 sedute: conservano crisi e cluster di volatilita'.");
}

fn cmd_calibra(pn: &panel::Panel, st: &mut Settings, a: &Args, cfg: &Path) -> Result<(), String> {
    let n = a.usize("prove").unwrap_or(2000).max(20);
    let mut obj = optimize::Objective::default();
    if let Some(d) = a.f64("dd") {
        obj.dd_limit = d.abs();
    }
    if let Some(c) = a.f64("consistenza") {
        obj.consistency = c.max(0.0);
    }
    if let Some(b) = a.usize("bagging") {
        obj.bags = b.min(20);
    }
    if a.flags.iter().any(|f| f == "crash-calibrato") || a.opt.contains_key("crash-calibrato") {
        obj.crash_search = true;
    }
    if a.flags.iter().any(|f| f == "perdite-fiscali") || a.opt.contains_key("perdite-fiscali") {
        obj.harvest_search = true;
    }
    if a.flags.iter().any(|f| f == "esplora-nuove") || a.opt.contains_key("esplora-nuove") {
        obj.extra_search = true;
    }
    if a.opt.contains_key("crash-calo") || a.opt.contains_key("crash-esposizione") {
        let d = Params::default();
        obj.crash = Some((a.f64("crash-calo").unwrap_or(d.crash_drop).abs(), a.f64("crash-esposizione").unwrap_or(d.crash_expo).clamp(0.0, 1.0)));
    }
    let test_years = a.usize("anni-test").unwrap_or(2).max(1);
    let start = pn.day_index(data::date_to_day(&st.backtest_start).ok_or("backtest_start non valida")?);
    let first_test = start + a.usize("anni-training").unwrap_or(st.training_years).max(2) * 252;
    if first_test + 120 >= pn.n_days() {
        return Err("storico troppo corto per il walk-forward".into());
    }
    let tm = Instant::now();
    println!("=== Calibrazione walk-forward: {} prove per fold, DD tollerato {:.0}% ===", n, obj.dd_limit * 100.0);
    let seed = a.usize("seme").unwrap_or(1) as u64;
    let k_ens = a.usize("ensemble").unwrap_or(st.ensemble_size).clamp(1, 20);
    let wf = optimize::walk_forward(pn, st, start, first_test, test_years * 252, n, &obj, seed, k_ens);
    let mo = metrics::from_equity(&wf.oos_equity, &wf.oos_days);
    let mb = metrics::from_equity(&wf.oos_bench, &wf.oos_days);
    let md = metrics::from_equity(&wf.oos_default, &wf.oos_days);
    let mut rep = String::new();
    let _ = writeln!(rep, "# AEGIS - risultati della calibrazione\n");
    let _ = writeln!(rep, "Generato il {} con {} prove per fold. Capitale {:.0}, costi e tasse italiane inclusi.\n", chrono::Local::now().format("%Y-%m-%d %H:%M"), n, st.capital);
    let _ = writeln!(rep, "## Walk-forward out-of-sample ({} -> {})\n", data::day_to_date(wf.oos_days[0]), data::day_to_date(*wf.oos_days.last().unwrap()));
    let _ = writeln!(rep, "Per ogni finestra di test i parametri sono stati scelti solo con i dati precedenti.\n");
    let _ = writeln!(rep, "```\n{}```\n", print_metrics_table(&[("AEGIS calibrato", &mo), ("Param. default", &md), (st.universe.benchmark.as_str(), &mb)]));
    let _ = writeln!(
        rep,
        "AEGIS e' gia' al netto di commissioni e tasse; il benchmark buy & hold e' al lordo. CAGR del benchmark venduto alla fine e tassato al {:.0}%: {}\n",
        st.tax.rate * 100.0,
        pct(after_tax_cagr(&wf.oos_bench, &wf.oos_days, st, wf.oos_bench_basis))
    );
    let _ = writeln!(rep, "| Test | AEGIS | Benchmark | Default | Max DD | Titoli | Ribil. | Stop ATR | Target vol |\n|---|---|---|---|---|---|---|---|---|");
    for fo in &wf.folds {
        let _ = writeln!(
            rep,
            "| {} -> {} | {} | {} | {} | {} | {} | {} | {:.1} | {:.2} |",
            data::day_to_date(pn.days[fo.test.0]),
            data::day_to_date(pn.days[fo.test.1 - 1]),
            pct(fo.test_metrics.total_return),
            pct(fo.bench_ret),
            pct(fo.default_ret),
            pct(fo.test_metrics.max_dd),
            fo.params.top_n,
            fo.params.rebalance_days,
            fo.params.atr_stop_mult,
            fo.params.target_vol
        );
    }
    // salva la curva out-of-sample (usata da `montecarlo`)
    {
        std::fs::create_dir_all("risultati").ok();
        let mut csv = String::from("data,aegis_oos,benchmark\n");
        for i in 0..wf.oos_equity.len() {
            let _ = writeln!(csv, "{},{:.4},{:.4}", data::day_to_date(wf.oos_days[i]), wf.oos_equity[i], wf.oos_bench.get(i).unwrap_or(&f64::NAN));
        }
        std::fs::write(wf_file(cfg), csv).ok();
    }
    let rets = metrics::daily_returns(&wf.oos_equity);
    let mc = montecarlo::simulate(&rets, 252, 5000, 20, 11);
    let _ = writeln!(rep, "\n## Monte Carlo su rendimenti out-of-sample (1 anno, 5000 percorsi)\n");
    let _ = writeln!(rep, "- Rendimento: P5 {} / mediana {} / P95 {}", pct(mc.ret_pct[0]), pct(mc.ret_pct[2]), pct(mc.ret_pct[4]));
    let _ = writeln!(rep, "- Probabilita' di chiudere l'anno in perdita: {}", pctu(mc.prob_loss));
    let _ = writeln!(rep, "- Drawdown nell'anno: mediano {}, peggiore 5% {}", pct(mc.dd_median), pct(mc.dd_p95));

    println!("\nCalibrazione finale su tutto lo storico...");
    let end = pn.n_days();
    let found = optimize::search(pn, st, start, end, n, seed.wrapping_add(77), &obj, true, true);
    let (score, best) = found[0].clone();
    let ens: Vec<config::Params> = found.iter().skip(1).take(k_ens.saturating_sub(1)).map(|x| x.1.clone()).collect();
    let r = optimize::run_ens(pn, st, &best, &ens, start, end);
    let mf = metrics::of_result(&r, &pn.days);
    let mbf = metrics::from_equity(&r.bench, &pn.days[start..start + r.bench.len()]);
    let _ = writeln!(rep, "\n## Parametri finali (calibrati su tutto lo storico, obiettivo {:.4})\n", score);
    let _ = writeln!(rep, "Performance in-sample (ottimistica per costruzione, usare il walk-forward come stima):\n");
    let _ = writeln!(rep, "```\n{}```\n", print_metrics_table(&[("AEGIS", &mf), (st.universe.benchmark.as_str(), &mbf)]));
    let _ = writeln!(rep, "```toml\n{}```", toml::to_string_pretty(&best).unwrap_or_default());
    for (i, e) in ens.iter().enumerate() {
        let _ = writeln!(rep, "
Membro ensemble {}:
```toml
{}```", i + 2, toml::to_string_pretty(e).unwrap_or_default());
    }
    st.params = best;
    st.ensemble = ens;
    st.save(cfg)?;
    let stem = cfg.file_stem().and_then(|x| x.to_str()).unwrap_or("aegis");
    let report = if stem == "aegis" { "RISULTATI.md".to_string() } else { format!("RISULTATI_{}.md", stem.trim_start_matches("aegis_")) };
    std::fs::write(&report, &rep).map_err(|e| e.to_string())?;
    println!("\n{}", rep);
    println!("Parametri salvati in {} | report in {} | tempo {:.0}s", cfg.display(), report, tm.elapsed().as_secs_f64());
    Ok(())
}

fn cmd_status_overview() {
    println!("\n=== AEGIS — Quadro sinottico multi-mercato (modalita': {}) ===\n", gui_api::mode().to_uppercase());
    println!(
        "{:<10} {:<10} {:<20} {:>6} {:>7} {:>7} {:>5}  {}",
        "Mercato", "Dati al", "Regime", "SMA200", "Stage2", "FKnife", "Div", "Top Leader (Stage2/VCP)"
    );
    println!("{}", "-".repeat(102));
    for (label, file) in [("Europa", "aegis_europa.toml"), ("USA", "aegis.toml"), ("Crypto", "aegis_crypto.toml")] {
        let p = Path::new(file);
        if !p.exists() {
            continue;
        }
        let Ok(st) = Settings::load(p) else { continue };
        let Ok(pn) = prepare(&st, true) else {
            println!("{:<10} errore caricamento dati (usa `aegis aggiorna --config {file}`)", label);
            continue;
        };
        let t = pn.n_days().saturating_sub(1);
        let mi = analysis::market_internals(&pn, &st, t);
        let (leaders, _) = analysis::universe_screener(&pn, &st, t);
        let top: String = leaders
            .iter()
            .take(3)
            .map(|r| format!("{}{}", r.symbol, if r.vcp_ready { "*" } else { "" }))
            .collect::<Vec<_>>()
            .join(", ");
        println!(
            "{:<10} {:<10} {:<20} {:>5.0}% {:>6.0}% {:>6.0}% {:>5}  {}",
            label,
            data::day_to_date(pn.days[t]),
            pn.regime[t].name(),
            mi.pct_above_sma200 * 100.0,
            mi.pct_stage2 * 100.0,
            mi.pct_falling_knife * 100.0,
            if mi.breadth_divergence { "SI!" } else { "no" },
            if top.is_empty() { "nessuno" } else { &top }
        );
    }
    println!("\n(* = setup VCP di Mark Minervini pronto; usa `aegis analizza <TITOLO>` per dettagli e Position Sizing 1%)");
}

fn cmd_verifica(st: &Settings) -> bool {
    println!("=== Verifiche su mercati sintetici ===\n");
    let checks = stress::run_all(&st.params, &st.ensemble);
    let mut all = true;
    for c in &checks {
        println!("[{}] {}\n      {}", if c.ok { " OK " } else { "FAIL" }, c.name, c.detail);
        all &= c.ok;
    }
    println!("\n{}", if all { "Tutte le verifiche superate." } else { "ATTENZIONE: alcune verifiche non superate." });
    all
}

/// Se la cartella corrente non contiene aegis.toml, si sposta in quella dell'eseguibile o in una
/// cartella superiore che lo contiene (es. avvio da target/release o da un collegamento).
fn goto_home() {
    if Path::new("aegis.toml").exists() {
        return;
    }
    let mut dir = std::env::current_exe().ok().and_then(|p| p.parent().map(Path::to_path_buf));
    for _ in 0..4 {
        let Some(d) = dir else { return };
        if d.join("aegis.toml").exists() {
            let _ = std::env::set_current_dir(&d);
            return;
        }
        dir = d.parent().map(Path::to_path_buf);
    }
}

/// File del paper trading di una configurazione (uno per mercato).
fn paper_path(cfg: &Path) -> PathBuf {
    let stem = cfg.file_stem().and_then(|x| x.to_str()).unwrap_or("aegis").to_string();
    PathBuf::from(if stem == "aegis" { "paper.json".to_string() } else { format!("paper_{stem}.json") })
}

fn real_main() -> Result<(), String> {
    let a = parse_args();
    if matches!(a.cmd.as_str(), "server" | "gui" | "interfaccia") {
        goto_home(); // prima di cercare/creare aegis.toml nella cartella corrente
    }
    let explicit_cfg = a.opt.contains_key("config");
    let cfg: PathBuf = a.opt.get("config").map(PathBuf::from).unwrap_or_else(|| PathBuf::from("aegis.toml"));
    if !cfg.exists() {
        if explicit_cfg {
            return Err(format!("file di configurazione non trovato: {}", cfg.display()));
        }
        Settings::default().save(&cfg)?;
        eprintln!("Creato {} con i valori predefiniti.", cfg.display());
    }
    let mut st = Settings::load(&cfg)?;
    let offline = a.flags.iter().any(|f| f == "offline");
    match a.cmd.as_str() {
        "" | "aiuto" | "help" | "-h" => {
            println!("{HELP}");
        }
        "aggiorna" => {
            let syms = st.all_symbols();
            let v = load_series(&st, 0, false);
            for s in &v {
                println!("{:<10} {:>6} sedute  {} -> {}", s.symbol, s.len(), data::day_to_date(s.candles[0].day), data::day_to_date(s.candles.last().unwrap().day));
            }
            println!("\nAggiornati {} titoli su {}.", v.len(), syms.len());
        }
        "segnali" => {
            let pn = prepare(&st, offline)?;
            analysis::signals(&pn, &st, a.f64("capitale").unwrap_or(st.capital));
        }
        "analizza" => {
            let sym = a.pos.first().ok_or("specifica un titolo, es. `aegis analizza AAPL`")?.to_uppercase();
            if !st.all_symbols().iter().any(|x| x.eq_ignore_ascii_case(&sym)) {
                // titolo fuori universo: lo aggiungo solo per questa analisi
                st.universe.symbols.push(sym.clone());
            }
            let pn = prepare(&st, offline)?;
            analysis::analyze(&pn, &st, &sym)?;
        }
        "backtest" => {
            let pn = prepare(&st, offline)?;
            cmd_backtest(&pn, &st, &a, &cfg)?;
        }
        "calibra" => {
            let pn = prepare(&st, offline)?;
            cmd_calibra(&pn, &mut st, &a, &cfg)?;
        }
        "modello" => {
            let mut pn = prepare(&st, offline)?;
            cmd_model(&mut pn, &st);
        }
        "montecarlo" => {
            let pn = prepare(&st, offline)?;
            cmd_montecarlo(&pn, &st, &a, &cfg);
        }
        "paper" => {
            let sub = a.pos.first().map(|s| s.to_lowercase()).unwrap_or_else(|| "stato".into());
            let pfile = paper_path(&cfg);
            let path = pfile.as_path();
            // per lo stato si usano le impostazioni congelate all'avvio del paper trading
            if sub == "stato" {
                if let Some(fs) = paper::frozen_settings(path) {
                    st = fs;
                }
            }
            let pn = prepare(&st, offline)?;
            match sub.as_str() {
                "avvia" => paper::start(path, &pn, &st, a.f64("capitale").unwrap_or(st.capital), a.opt.get("da").cloned())?,
                "stato" => paper::status(path, &pn, &st)?,
                _ => return Err("uso: aegis paper avvia|stato".into()),
            }
        }
        "server" | "gui" | "interfaccia" => {
            let port = a.usize("porta").unwrap_or(8791).clamp(1024, 65535) as u16;
            server::run(port, a.flags.iter().any(|f| f == "apri"))?;
        }
        "simula" => {
            if let Some(e) = a.usize("ensemble") {
                st.ensemble_size = e.clamp(1, 20);
            }
            if let Some(y) = a.usize("anni-training") {
                st.training_years = y.max(2);
            }
            let pn = prepare(&st, offline)?;
            let rep = learn::run(
                &pn,
                &st,
                &cfg,
                a.opt.get("da").cloned(),
                a.f64("capitale").unwrap_or(st.capital),
                a.usize("mesi").unwrap_or(6),
                a.usize("prove").unwrap_or(1000),
                a.usize("seme").unwrap_or(1) as u64,
                a.flags.iter().any(|f| f == "continua"),
            )?;
            learn::print(&rep);
        }
        "verifica" => {
            if !cmd_verifica(&st) {
                return Err("verifiche fallite".into());
            }
        }
        "stato" => cmd_status_overview(),
        other => return Err(format!("comando sconosciuto '{other}'. Usa `aegis aiuto`.")),
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::{parse_num, split_line};
    #[test]
    fn righe_interattive() {
        assert_eq!(split_line("  paper   stato "), vec!["paper", "stato"]);
        assert_eq!(split_line("analizza \"ENI.MI\" --da 2020-01-01"), vec!["analizza", "ENI.MI", "--da", "2020-01-01"]);
        assert_eq!(split_line("config \"file con spazi.toml\""), vec!["config", "file con spazi.toml"]);
        assert!(split_line("   ").is_empty());
    }
    #[test]
    fn numeri_italiani() {
        assert_eq!(parse_num("10.000"), Some(10000.0));
        assert_eq!(parse_num("10.000,50"), Some(10000.5));
        assert_eq!(parse_num("0,25"), Some(0.25));
        assert_eq!(parse_num("0.25"), Some(0.25));
        assert_eq!(parse_num("1500"), Some(1500.0));
        assert_eq!(parse_num("1.250.000"), Some(1250000.0));
        assert_eq!(parse_num("2.5"), Some(2.5));
        assert_eq!(parse_num("abc"), None);
    }
}

/// Divide una riga di comando in parole, rispettando le virgolette doppie.
fn split_line(line: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut cur = String::new();
    let mut quoted = false;
    let mut any = false;
    for c in line.chars() {
        match c {
            '"' => {
                quoted = !quoted;
                any = true;
            }
            c if c.is_whitespace() && !quoted => {
                if any {
                    out.push(std::mem::take(&mut cur));
                    any = false;
                }
            }
            c => {
                cur.push(c);
                any = true;
            }
        }
    }
    if any {
        out.push(cur);
    }
    out
}

/// Mercati disponibili: i file aegis*.toml nella cartella (aegis.toml = USA per primo).
fn markets() -> Vec<(String, String)> {
    let mut v: Vec<(String, String)> = std::fs::read_dir(".")
        .map(|rd| {
            rd.filter_map(|e| e.ok())
                .map(|e| e.file_name().to_string_lossy().to_string())
                .filter(|n| n.to_lowercase().starts_with("aegis") && n.to_lowercase().ends_with(".toml"))
                .collect::<Vec<String>>()
        })
        .unwrap_or_default()
        .into_iter()
        .map(|f: String| {
            let stem = f.trim_end_matches(".toml").trim_start_matches("aegis").trim_start_matches(['_', '-']);
            let name = match stem.to_lowercase().as_str() {
                "" => "USA".to_string(),
                "europa" => "Europa".to_string(),
                s => {
                    let mut c = s.chars();
                    c.next().map(|x| x.to_uppercase().collect::<String>() + c.as_str()).unwrap_or_default()
                }
            };
            (name, f)
        })
        .collect();
    v.sort_by_key(|x| (x.1 != "aegis.toml", x.1.clone()));
    if v.is_empty() {
        v.push(("USA".into(), "aegis.toml".into()));
    }
    v
}

fn ask(prompt: &str) -> Option<String> {
    use std::io::{BufRead, Write};
    print!("{prompt}");
    let _ = std::io::stdout().flush();
    let mut line = String::new();
    match std::io::stdin().lock().read_line(&mut line) {
        Ok(0) | Err(_) => None,
        Ok(_) => Some(line.trim().to_string()),
    }
}

fn clear_screen() {
    if cfg!(windows) {
        let _ = std::process::Command::new("cmd").args(["/c", "cls"]).status();
    } else {
        print!("\x1b[2J\x1b[H");
    }
}

/// Menu interattivo (avvio senza argomenti, es. doppio clic o collegamento sul desktop).
/// Ogni comando gira come processo separato, cosi' un errore non chiude la finestra.
fn interactive() {
    goto_home();
    let exe = match std::env::current_exe() {
        Ok(p) => p,
        Err(e) => {
            eprintln!("Errore: {e}");
            return;
        }
    };
    if cfg!(windows) {
        let _ = std::process::Command::new("cmd").args(["/c", "title AEGIS"]).status();
    }
    let mkts = markets();
    let mut m = 0usize;
    loop {
        clear_screen();
        let (mname, mfile) = mkts[m].clone();
        println!();
        println!("   +------------------------------------------------------------+");
        println!("   |   AEGIS  -  bot quantitativo per azioni ed ETF             |");
        println!("   +------------------------------------------------------------+");
        println!("     Mercato attivo: {mname}   ({mfile})");
        println!();
        println!("     OGNI GIORNO");
        println!("       1   Segnali: portafoglio consigliato per la prossima seduta");
        println!("       2   Paper trading: posizioni, guadagni e ordini di domani");
        println!("       3   Analizza un titolo (probabilita', rischio, statistiche)");
        println!();
        println!("     STUDIO E SIMULAZIONI");
        println!("       4   Backtest: simulazione storica con costi e tasse");
        println!("       5   Monte Carlo: possibili risultati futuri");
        println!("       6   Qualita' del modello probabilistico");
        println!("       7   Verifica automatica (test su mercati sintetici)");
        println!();
        println!("     GESTIONE");
        println!("       8   Aggiorna i dati di mercato");
        println!("       9   Avvia un nuovo paper trading");
        println!("      10   Calibra i parametri (lungo, puo' richiedere ore)");
        println!("      11   Quadro sinottico multi-mercato (Europa, USA, Crypto)");
        println!();
        if mkts.len() > 1 {
            println!("       M   Cambia mercato ({})", mkts.iter().map(|x| x.0.as_str()).collect::<Vec<_>>().join(" / "));
        }
        println!("       I   Apri l'interfaccia grafica");
        println!("       C   Comando libero (es. backtest --da 2015-01-01)");
        println!("       G   Guida completa dei comandi");
        println!("       0   Esci");
        println!();
        let Some(choice) = ask("   Scelta: ") else { break };
        let mut words: Vec<String> = match choice.to_lowercase().as_str() {
            "1" => {
                let Some(c) = ask("   Capitale (Invio = quello della configurazione): ") else { break };
                let mut w = vec!["segnali".to_string()];
                if !c.is_empty() {
                    w.extend(["--capitale".to_string(), c]);
                }
                w
            }
            "2" => vec!["paper".into(), "stato".into()],
            "3" => {
                let Some(sym) = ask("   Titolo (es. AAPL, ENI.MI): ") else { break };
                if sym.is_empty() {
                    continue;
                }
                vec!["analizza".into(), sym]
            }
            "4" => {
                let Some(da) = ask("   Dal giorno AAAA-MM-GG (Invio = inizio predefinito): ") else { break };
                let mut w = vec!["backtest".to_string()];
                if !da.is_empty() {
                    w.extend(["--da".to_string(), da]);
                }
                w
            }
            "5" => {
                let Some(y) = ask("   Anni da simulare (Invio = 1): ") else { break };
                let mut w = vec!["montecarlo".to_string()];
                if !y.is_empty() {
                    w.extend(["--anni".to_string(), y]);
                }
                w
            }
            "6" => vec!["modello".into()],
            "7" => vec!["verifica".into()],
            "8" => vec!["aggiorna".into()],
            "9" => {
                let Some(c) = ask("   Capitale iniziale (Invio = quello della configurazione): ") else { break };
                let Some(ok) = ask("   Il paper trading attuale di questo mercato verra' sostituito. Confermi? (s/n): ") else { break };
                if !ok.eq_ignore_ascii_case("s") {
                    continue;
                }
                let mut w = vec!["paper".to_string(), "avvia".to_string()];
                if !c.is_empty() {
                    w.extend(["--capitale".to_string(), c]);
                }
                w
            }
            "10" => {
                let Some(ok) = ask("   La calibrazione e' lunga e riscrive i parametri del file di configurazione. Confermi? (s/n): ") else { break };
                if !ok.eq_ignore_ascii_case("s") {
                    continue;
                }
                vec!["calibra".into()]
            }
            "11" => vec!["stato".into()],
            "i" => {
                let app = Path::new("app").join("AEGIS.Desktop.exe");
                let r = if app.exists() {
                    std::process::Command::new(&app).spawn().map(|_| ())
                } else {
                    std::process::Command::new(&exe).args(["server", "--apri"]).spawn().map(|_| ())
                };
                if let Err(e) = r {
                    println!("   Interfaccia grafica non avviata: {e}");
                    let _ = ask("   Premi Invio per tornare al menu...");
                }
                continue;
            }
            "m" if mkts.len() > 1 => {
                m = (m + 1) % mkts.len();
                continue;
            }
            "c" => {
                let Some(l) = ask("   aegis> ") else { break };
                let mut w = split_line(&l);
                if w.first().is_some_and(|x| x.eq_ignore_ascii_case("aegis") || x.eq_ignore_ascii_case("aegis.exe")) {
                    w.remove(0);
                }
                if w.is_empty() {
                    continue;
                }
                w
            }
            "g" => {
                clear_screen();
                println!("{HELP}");
                if ask("   Premi Invio per tornare al menu...").is_none() {
                    break;
                }
                continue;
            }
            "0" | "q" | "esci" | "exit" => break,
            _ => continue,
        };
        if !words.iter().any(|w| w == "--config") && mfile != "aegis.toml" {
            words.extend(["--config".to_string(), mfile.clone()]);
        }
        clear_screen();
        println!("   AEGIS > {}   [{mname}]\n", words.join(" "));
        let t = Instant::now();
        match std::process::Command::new(&exe).args(&words).status() {
            Ok(s) if s.success() => println!("\n   (completato in {:.1} s)", t.elapsed().as_secs_f64()),
            Ok(_) => println!("\n   (terminato con errori)"),
            Err(e) => eprintln!("Errore nell'avvio del comando: {e}"),
        }
        if ask("\n   Premi Invio per tornare al menu...").is_none() {
            break;
        }
    }
}

fn main() {
    if std::env::args().len() <= 1 {
        interactive();
        return;
    }
    if let Err(e) = real_main() {
        eprintln!("Errore: {e}");
        std::process::exit(1);
    }
}

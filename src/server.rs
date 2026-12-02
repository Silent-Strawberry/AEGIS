//! Interfaccia grafica di AEGIS: server HTTP locale (solo 127.0.0.1) che serve la pagina web
//! nello stile di BotMercati (cartella `gui/`, incorporata nell'eseguibile) e le API JSON.
//! I comandi lunghi (aggiorna, backtest, calibra, ...) girano come processi separati di aegis.exe
//! ("lavori"), cosi' un errore non ferma il server e la pagina ne mostra l'avanzamento.

use crate::analysis::sym_stats;
use crate::config::Settings;
use crate::data::{date_to_day, day_to_date};
use crate::engine::Sim;
use crate::panel::{f, Panel};
use crate::{metrics, paper};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::io::{BufRead, BufReader, Read};
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use tiny_http::{Header, Method, Request, Response, Server};

// ---------------------------------------------------------------- file statici

const FILES: &[(&str, &str, &str)] = &[
    ("/", include_str!("../gui/index.html"), "text/html; charset=utf-8"),
    ("/index.html", include_str!("../gui/index.html"), "text/html; charset=utf-8"),
    ("/app.css", include_str!("../gui/app.css"), "text/css; charset=utf-8"),
    ("/aegis.css", include_str!("../gui/aegis.css"), "text/css; charset=utf-8"),
    ("/app.js", include_str!("../gui/app.js"), "text/javascript; charset=utf-8"),
    ("/api.js", include_str!("../gui/api.js"), "text/javascript; charset=utf-8"),
    ("/ui.js", include_str!("../gui/ui.js"), "text/javascript; charset=utf-8"),
    ("/format.js", include_str!("../gui/format.js"), "text/javascript; charset=utf-8"),
    ("/charts.js", include_str!("../gui/charts.js"), "text/javascript; charset=utf-8"),
    ("/icons.js", include_str!("../gui/icons.js"), "text/javascript; charset=utf-8"),
    ("/console.js", include_str!("../gui/console.js"), "text/javascript; charset=utf-8"),
    ("/logo.svg", include_str!("../gui/logo.svg"), "image/svg+xml"),
    ("/views/pannello.js", include_str!("../gui/views/pannello.js"), "text/javascript; charset=utf-8"),
    ("/views/segnali.js", include_str!("../gui/views/segnali.js"), "text/javascript; charset=utf-8"),
    ("/views/analizza.js", include_str!("../gui/views/analizza.js"), "text/javascript; charset=utf-8"),
    ("/views/simulazioni.js", include_str!("../gui/views/simulazioni.js"), "text/javascript; charset=utf-8"),
    ("/views/strumenti.js", include_str!("../gui/views/strumenti.js"), "text/javascript; charset=utf-8"),
];

// ---------------------------------------------------------------- lavori in background

struct Job {
    id: u64,
    market: String,
    label: String,
    output: String,
    running: bool,
    code: Option<i32>,
    started: Instant,
    ended: Option<Instant>,
    child: Option<Child>,
}

#[derive(Default)]
struct State {
    jobs: Vec<Job>,
    next_id: u64,
    /// Pannelli gia' preparati, per impronta delle impostazioni che li determinano: (istante, pannello).
    cache: HashMap<String, (Instant, Arc<Panel>)>,
}

/// Una sola preparazione dei dati alla volta (download e modello sono pesanti; evita doppioni in parallelo).
static PREPARE: Mutex<()> = Mutex::new(());

/// Impronta delle impostazioni da cui dipende il pannello: paper trading e segnali dello stesso
/// mercato con lo stesso universo condividono i dati.
fn panel_key(st: &Settings) -> String {
    json!({ "u": st.universe, "c": st.base_currency, "h": st.model_horizon, "lr": st.model_lr, "l2": st.model_l2, "d": st.data_dir, "b": st.backtest_start }).to_string()
}

type Shared = Arc<Mutex<State>>;

/// Comandi che la pagina puo' lanciare come lavoro.
const ALLOWED: &[&str] = &["aggiorna", "backtest", "montecarlo", "modello", "verifica", "analizza", "calibra", "paper"];

fn safe_arg(a: &str) -> bool {
    !a.is_empty() && a.len() <= 40 && a.chars().all(|c| c.is_ascii_alphanumeric() || "-._^=,:".contains(c))
}

fn start_job(state: &Shared, file: &str, cmd: &str, args: &[String]) -> Result<u64, String> {
    if !ALLOWED.contains(&cmd) {
        return Err(format!("comando non ammesso: {cmd}"));
    }
    if let Some(a) = args.iter().find(|a| !safe_arg(a)) {
        return Err(format!("argomento non valido: {a}"));
    }
    if cmd == "paper" && args.first().map(|s| s.as_str()) != Some("avvia") {
        return Err("dalla pagina si puo' solo avviare un nuovo paper trading".into());
    }
    {
        let st = state.lock().unwrap();
        if let Some(j) = st.jobs.iter().find(|j| j.running) {
            return Err(format!("e' gia' in corso: {} (attendi la fine o interrompilo)", j.label));
        }
    }
    let exe = std::env::current_exe().map_err(|e| e.to_string())?;
    let mut c = Command::new(exe);
    c.arg(cmd).args(args).arg("--config").arg(file).stdin(Stdio::null()).stdout(Stdio::piped()).stderr(Stdio::piped());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        c.creation_flags(0x0800_0000); // CREATE_NO_WINDOW
    }
    let mut child = c.spawn().map_err(|e| format!("avvio non riuscito: {e}"))?;
    let out = child.stdout.take();
    let err = child.stderr.take();
    let label = std::iter::once(cmd.to_string()).chain(args.iter().cloned()).collect::<Vec<_>>().join(" ");
    let id = {
        let mut st = state.lock().unwrap();
        st.next_id += 1;
        let id = st.next_id;
        st.jobs.push(Job { id, market: file.to_string(), label, output: String::new(), running: true, code: None, started: Instant::now(), ended: None, child: Some(child) });
        // tiene solo gli ultimi 20 lavori
        let n = st.jobs.len();
        if n > 20 {
            st.jobs.drain(0..n - 20);
        }
        id
    };
    let pump = |r: Option<Box<dyn Read + Send>>, state: Shared| {
        std::thread::spawn(move || {
            if let Some(r) = r {
                for line in BufReader::new(r).lines().map_while(Result::ok) {
                    let mut st = state.lock().unwrap();
                    if let Some(j) = st.jobs.iter_mut().find(|j| j.id == id) {
                        if j.output.len() < 2_000_000 {
                            j.output.push_str(&line);
                            j.output.push('\n');
                        }
                    }
                }
            }
        })
    };
    let h1 = pump(out.map(|x| Box::new(x) as Box<dyn Read + Send>), state.clone());
    let h2 = pump(err.map(|x| Box::new(x) as Box<dyn Read + Send>), state.clone());
    let state2 = state.clone();
    std::thread::spawn(move || {
        loop {
            std::thread::sleep(Duration::from_millis(200));
            let mut st = state2.lock().unwrap();
            let Some(j) = st.jobs.iter_mut().find(|j| j.id == id) else { return };
            let done = match j.child.as_mut().map(|c| c.try_wait()) {
                Some(Ok(Some(status))) => Some(status.code().unwrap_or(-1)),
                Some(Ok(None)) => None,
                _ => Some(-1),
            };
            if let Some(code) = done {
                j.child = None;
                drop(st);
                let _ = h1.join();
                let _ = h2.join();
                let mut st = state2.lock().unwrap();
                if let Some(j) = st.jobs.iter_mut().find(|j| j.id == id) {
                    j.running = false;
                    j.code = Some(code);
                    j.ended = Some(Instant::now());
                }
                // i dati o i parametri possono essere cambiati: si ricalcola al prossimo accesso
                st.cache.clear();
                return;
            }
        }
    });
    Ok(id)
}

fn job_json(j: &Job) -> Value {
    let secs = j.ended.unwrap_or_else(Instant::now).duration_since(j.started).as_secs_f64();
    json!({ "id": j.id, "mercato": j.market, "comando": j.label, "inCorso": j.running, "codice": j.code, "secondi": secs, "output": j.output })
}

// ---------------------------------------------------------------- dati per la pagina

/// Prepara (o riusa) il pannello di un mercato. `frozen` = impostazioni congelate del paper trading.
fn panel_for(state: &Shared, file: &str, frozen: bool) -> Result<(Arc<Panel>, Settings), String> {
    let cfg = PathBuf::from(file);
    let mut st = Settings::load(&cfg)?;
    if frozen {
        if let Some(fs) = paper::frozen_settings(&crate::paper_path(&cfg)) {
            st = fs;
        }
    }
    let key = panel_key(&st);
    let cached = |state: &Shared| -> Option<Arc<Panel>> {
        let s = state.lock().unwrap();
        s.cache.get(&key).filter(|(at, _)| at.elapsed() < Duration::from_secs(600)).map(|(_, pn)| pn.clone())
    };
    if let Some(pn) = cached(state) {
        return Ok((pn, st));
    }
    let _guard = PREPARE.lock().unwrap_or_else(|e| e.into_inner());
    if let Some(pn) = cached(state) {
        return Ok((pn, st)); // preparato da un'altra richiesta mentre si aspettava
    }
    let pn = Arc::new(crate::prepare(&st, false)?);
    state.lock().unwrap().cache.insert(key, (Instant::now(), pn.clone()));
    Ok((pn, st))
}

fn market_json(pn: &Panel, st: &Settings) -> Value {
    let t = pn.n_days() - 1;
    json!({
        "datiAl": day_to_date(pn.days[t]),
        "regime": pn.regime[t].name(),
        "regimeScore": pn.regime_score[t],
        "regimeLento": pn.regime_slow[t].name(),
        "breadth": pn.breadth[t],
        "vix": pn.vix[t],
        "benchmark": st.universe.benchmark,
        "crashGuard": crate::engine::crash_state_at(pn, &st.params, t),
        "valuta": if st.base_currency.is_empty() { "USD".to_string() } else { st.base_currency.to_uppercase() },
    })
}

fn paper_json(state: &Shared, file: &str) -> Result<Value, String> {
    let ppath = crate::paper_path(Path::new(file));
    let Ok(txt) = std::fs::read_to_string(&ppath) else {
        let st = Settings::load(Path::new(file))?;
        return Ok(json!({ "attivo": false, "capitalePredefinito": st.capital }));
    };
    let ps: paper::PaperState = serde_json::from_str(&txt).map_err(|e| e.to_string())?;
    let (pn, st) = panel_for(state, file, true)?;
    let pn = &*pn;
    let day = date_to_day(&ps.start).ok_or("data di inizio non valida")?;
    let t0 = pn.day_index(day);
    if t0 >= pn.n_days() {
        return Ok(json!({ "attivo": true, "inizio": ps.start, "capitale": ps.capital, "inAttesa": true, "mercato": market_json(pn, &st) }));
    }
    let mut p = ps.params.clone();
    p.sanitize();
    let mut ens = ps.ensemble.clone();
    for e in ens.iter_mut() {
        e.sanitize();
    }
    let r = Sim { pn, p: &p, ens: &ens, excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax }.run(t0, pn.n_days(), ps.capital);
    let t = pn.n_days() - 1;
    let eq = *r.equity.last().unwrap_or(&ps.capital);
    let bench = r.bench.last().copied();
    let m = (r.equity.len() > 5).then(|| metrics::of_result(&r, &pn.days));
    let mut pos: Vec<Value> = r
        .final_positions
        .iter()
        .map(|(s, q)| {
            let fa = pn.adj(*s, t);
            let last = pn.last[*s][t];
            let avg = q.cost / q.qty;
            json!({
                "titolo": pn.syms[*s], "azioni": q.qty * fa, "prezzoMedio": avg / fa, "ultimo": last / fa,
                "valore": q.qty * last, "pnl": last / avg - 1.0, "peso": q.qty * last / eq,
                "stop": if q.stop > 0.0 { Some(q.stop / fa) } else { None },
            })
        })
        .collect();
    pos.sort_by(|a, b| b["valore"].as_f64().unwrap_or(0.0).total_cmp(&a["valore"].as_f64().unwrap_or(0.0)));
    let mut orders = Vec::new();
    for o in &r.pending {
        let s = o.s;
        let fa = pn.adj(s, t);
        let last = pn.last[s][t] / fa;
        let cur = r.final_positions.iter().find(|x| x.0 == s).map(|x| x.1.qty * fa).unwrap_or(0.0);
        let target_q = if o.target_value <= 0.0 { 0.0 } else { (o.target_value / last).floor() };
        let d = target_q - cur;
        if d.abs() < 1e-9 {
            continue;
        }
        orders.push(json!({
            "lato": if d > 0.0 { "COMPRA" } else { "VENDI" }, "titolo": pn.syms[s], "azioni": d.abs(),
            "obiettivo": target_q, "valore": o.target_value, "peso": o.target_value / eq, "motivo": o.reason.name(),
            "rinviato": o.age > 0 || !pn.has_bar(s, t),
        }));
    }
    let trades: Vec<Value> = r
        .trades
        .iter()
        .rev()
        .take(200)
        .map(|x| {
            json!({
                "data": day_to_date(pn.days[x.t]), "lato": if x.buy { "ACQUISTO" } else { "VENDITA" }, "titolo": pn.syms[x.s],
                "azioni": x.qty * pn.adj(x.s, x.t), "prezzo": pn.quoted(x.s, x.t, x.price), "commissione": x.fee,
                "pnl": if x.buy { None } else { Some(x.pnl) }, "tasse": x.tax, "motivo": x.reason.name(), "oggi": x.t == t,
            })
        })
        .collect();
    let curve: Vec<Value> = (0..r.equity.len())
        .map(|i| json!({ "data": day_to_date(pn.days[t0 + i]), "aegis": r.equity[i], "benchmark": r.bench.get(i) }))
        .collect();
    let sells: Vec<_> = r.trades.iter().filter(|x| !x.buy).collect();
    Ok(json!({
        "attivo": true, "inizio": ps.start, "fine": day_to_date(pn.days[t]), "capitale": ps.capital, "valore": eq,
        "rendimento": eq / ps.capital - 1.0, "benchmarkRendimento": bench.map(|b| b / ps.capital - 1.0),
        "liquidita": r.final_cash, "commissioni": r.fees, "tasse": r.taxes, "zainetto": r.loss_carry.max(0.0),
        "maxDrawdown": m.as_ref().map(|m| m.max_dd), "vendite": sells.len(), "venditeInProfitto": sells.iter().filter(|x| x.pnl > 0.0).count(),
        "posizioni": pos, "ordini": orders, "operazioni": trades, "curva": curve, "mercato": market_json(pn, &st),
    }))
}

fn signals_json(state: &Shared, file: &str, capital: Option<f64>) -> Result<Value, String> {
    let (pn, st) = panel_for(state, file, false)?;
    let pn = &*pn;
    let capital = capital.unwrap_or(st.capital);
    let t = pn.n_days() - 1;
    let p = &st.params;
    let t0 = pn.day_index(date_to_day(&st.backtest_start).unwrap_or(0)).min(t);
    let r = Sim { pn, p, ens: &st.ensemble, excl: &[], liquidate: false, costs: &st.costs, tax: &st.tax }.run(t0, pn.n_days(), st.capital);
    let eq = *r.equity.last().unwrap_or(&st.capital);
    let k = capital / eq.max(1e-9);
    let mut rows: Vec<(usize, f64)> = r.final_positions.iter().map(|(s, q)| (*s, q.qty * pn.last[*s][t])).collect();
    rows.sort_by(|a, b| b.1.total_cmp(&a.1));
    let mut invested = 0.0;
    let pos: Vec<Value> = rows
        .iter()
        .map(|(s, v)| {
            let q = &r.final_positions.iter().find(|x| x.0 == *s).unwrap().1;
            let fa = pn.adj(*s, t);
            let px = pn.last[*s][t];
            let ss = sym_stats(pn, &st, *s, t);
            invested += v;
            json!({
                "titolo": pn.syms[*s], "peso": v / eq, "valore": v * k, "azioni": (q.qty * fa * k).floor(), "prezzo": px / fa,
                "stop": if q.stop > 0.0 { Some(q.stop / fa) } else { None }, "guadagno": px / (q.cost / q.qty) - 1.0,
                "pSu": ss.p_abs, "pRel": ss.p_rel, "conferme": crate::engine::n_confirm(pn, *s, t), "confermeMax": crate::engine::N_CONFIRM,
            })
        })
        .collect();
    let mut orders = Vec::new();
    for o in &r.pending {
        let s = o.s;
        let px = pn.last[s][t];
        let cur_v = r.final_positions.iter().find(|x| x.0 == s).map(|x| x.1.qty * px).unwrap_or(0.0);
        let delta = (o.target_value - cur_v) * k;
        if delta.abs() < 1e-6 {
            continue;
        }
        orders.push(json!({
            "lato": if delta > 0.0 { "COMPRA" } else { "VENDI" }, "titolo": pn.syms[s], "azioni": (delta.abs() / (px / pn.adj(s, t))).floor(),
            "valore": delta.abs(), "pesoObiettivo": o.target_value / eq, "motivo": o.reason.name(), "rinviato": o.age > 0 || !pn.has_bar(s, t),
        }));
    }
    let ens_score = |o: usize| -> f64 {
        let all: Vec<&crate::config::Params> = std::iter::once(p).chain(st.ensemble.iter()).collect();
        all.iter().map(|q| crate::engine::score(q, &pn.comp[o][t])).sum::<f64>() / all.len() as f64
    };
    let tg: Vec<crate::engine::Target> = rows.iter().map(|(s, v)| crate::engine::Target { s: *s, weight: v / eq, score: ens_score(*s) }).collect();
    let groups: Vec<Value> = crate::engine::describe_groups(pn, p, t, &tg)
        .into_iter()
        .filter(|g| g.0.len() > 1)
        .map(|(m, w, cap)| {
            let mom = m.iter().map(|&s| pn.feat[s][t][f::MOM_6]).sum::<f64>() / m.len() as f64;
            json!({ "titoli": m.iter().map(|&s| pn.syms[s].clone()).collect::<Vec<_>>(), "peso": w, "slancio6m": mom, "tetto": (p.cluster_corr < 1.0).then_some(cap) })
        })
        .collect();
    let mut prot = Vec::new();
    if p.cat_stop > 0.0 {
        prot.push(format!("Stop anti-catastrofe: -{:.0}% dal prezzo medio di carico", p.cat_stop * 100.0));
    }
    if p.lock_trigger > 0.0 {
        prot.push(format!("Blocco guadagni: dopo +{:.0}% trailing a -{:.0}% dal massimo", p.lock_trigger * 100.0, p.lock_trail * 100.0));
    }
    if p.atr_stop_mult > 0.0 {
        prot.push(format!("Trailing stop: massimo - {:.1} x ATR14", p.atr_stop_mult));
    }
    if p.crash_guard {
        prot.push(format!("Crash guard: benchmark -{:.0}% in 10 sedute -> esposizione {:.0}%", p.crash_drop * 100.0, p.crash_expo * 100.0));
    }
    if p.dd_brake > 0.0 {
        prot.push(format!("Freno drawdown: oltre -{:.0}% esposizione dimezzata", p.dd_brake * 100.0));
    }
    let next = r.last_rebal.map(|lr| p.rebalance_days.saturating_sub(t - lr)).unwrap_or(0);
    Ok(json!({
        "capitale": capital, "posizioni": pos, "ordini": orders, "gruppi": groups, "protezioni": prot,
        "investito": invested / eq, "liquidita": 1.0 - invested / eq, "prossimoRibilanciamento": next,
        "ensemble": st.ensemble.len() + 1, "orizzonte": st.model_horizon, "mercato": market_json(pn, &st),
    }))
}

fn backtest_json() -> Result<Value, String> {
    let txt = std::fs::read_to_string("risultati/backtest_equity.csv").map_err(|_| "nessun backtest salvato: lancialo dalla pagina Simulazioni".to_string())?;
    let pts: Vec<Value> = txt
        .lines()
        .skip(1)
        .filter_map(|l| {
            let f: Vec<&str> = l.split(',').collect();
            (f.len() >= 3).then(|| json!({ "data": f[0], "aegis": f[1].parse::<f64>().ok(), "benchmark": f[2].parse::<f64>().ok() }))
        })
        .collect();
    Ok(json!({ "punti": pts }))
}

// ---------------------------------------------------------------- HTTP

fn query(url: &str) -> HashMap<String, String> {
    let mut m = HashMap::new();
    if let Some((_, q)) = url.split_once('?') {
        for kv in q.split('&') {
            let (k, v) = kv.split_once('=').unwrap_or((kv, ""));
            m.insert(decode(k), decode(v));
        }
    }
    m
}

fn decode(s: &str) -> String {
    let b = s.as_bytes();
    let mut out = Vec::with_capacity(b.len());
    let mut i = 0;
    while i < b.len() {
        match b[i] {
            b'+' => out.push(b' '),
            b'%' if i + 2 < b.len() => {
                if let Ok(v) = u8::from_str_radix(&s[i + 1..i + 3], 16) {
                    out.push(v);
                    i += 2;
                } else {
                    out.push(b'%');
                }
            }
            c => out.push(c),
        }
        i += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

fn header(k: &str, v: &str) -> Header {
    Header::from_bytes(k.as_bytes(), v.as_bytes()).unwrap()
}

fn reply_json(req: Request, code: u16, v: &Value) {
    let body = serde_json::to_string(v).unwrap_or_else(|_| "{}".into());
    let resp = Response::from_string(body)
        .with_status_code(code)
        .with_header(header("Content-Type", "application/json; charset=utf-8"))
        .with_header(header("Cache-Control", "no-store"));
    let _ = req.respond(resp);
}

fn reply_err(req: Request, code: u16, msg: &str) {
    reply_json(req, code, &json!({ "error": "errore", "message": msg }));
}

/// Il file di configurazione richiesto, solo se e' uno dei mercati della cartella.
fn market_file(q: &HashMap<String, String>) -> Result<String, String> {
    let list = crate::markets();
    match q.get("m").filter(|s| !s.is_empty()) {
        Some(m) if list.iter().any(|x| &x.1 == m) => Ok(m.clone()),
        Some(m) => Err(format!("mercato sconosciuto: {m}")),
        None => Ok(list.first().map(|x| x.1.clone()).unwrap_or_else(|| "aegis.toml".into())),
    }
}

fn handle(mut req: Request, state: Shared) {
    let url = req.url().to_string();
    let path = url.split('?').next().unwrap_or("/").to_string();
    let q = query(&url);
    let method = req.method().clone();
    if method == Method::Get && !path.starts_with("/api/") {
        match FILES.iter().find(|f| f.0 == path) {
            Some((_, body, ct)) => {
                let resp = Response::from_string(*body)
                    .with_header(header("Content-Type", ct))
                    .with_header(header("Cache-Control", "no-store"))
                    .with_header(header("Content-Security-Policy", "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:"));
                let _ = req.respond(resp);
            }
            None => {
                let _ = req.respond(Response::from_string("non trovato").with_status_code(404));
            }
        }
        return;
    }
    let result: Result<Value, String> = match (method.clone(), path.as_str()) {
        (Method::Get, "/api/salute") => Ok(json!({ "ok": true, "versione": env!("CARGO_PKG_VERSION") })),
        (Method::Get, "/api/mercati") => Ok(json!({ "mercati": crate::markets().into_iter().map(|(n, f)| json!({ "nome": n, "file": f })).collect::<Vec<_>>() })),
        (Method::Get, "/api/guida") => Ok(json!({ "testo": crate::HELP })),
        (Method::Get, "/api/mercato") => market_file(&q).and_then(|m| panel_for(&state, &m, false).map(|(pn, st)| market_json(&pn, &st))),
        (Method::Get, "/api/paper") => market_file(&q).and_then(|m| paper_json(&state, &m)),
        (Method::Get, "/api/segnali") => market_file(&q).and_then(|m| signals_json(&state, &m, q.get("capitale").and_then(|c| crate::parse_num(c)))),
        (Method::Get, "/api/backtest") => backtest_json(),
        (Method::Get, "/api/lavori") => {
            let st = state.lock().unwrap();
            Ok(json!({ "lavori": st.jobs.iter().rev().map(|j| { let mut v = job_json(j); v["output"] = json!(""); v }).collect::<Vec<_>>() }))
        }
        (Method::Get, "/api/lavoro") => {
            let id: u64 = q.get("id").and_then(|s| s.parse().ok()).unwrap_or(0);
            let st = state.lock().unwrap();
            st.jobs.iter().find(|j| j.id == id).map(job_json).ok_or_else(|| "lavoro non trovato".to_string())
        }
        (Method::Post, "/api/lavoro") => {
            let mut body = String::new();
            let _ = req.as_reader().take(65536).read_to_string(&mut body);
            let v: Value = serde_json::from_str(&body).unwrap_or(Value::Null);
            let mq: HashMap<String, String> = [("m".to_string(), v["m"].as_str().unwrap_or("").to_string())].into();
            let args: Vec<String> = v["args"].as_array().map(|a| a.iter().filter_map(|x| x.as_str().map(String::from)).collect()).unwrap_or_default();
            market_file(&mq).and_then(|m| start_job(&state, &m, v["cmd"].as_str().unwrap_or(""), &args)).map(|id| json!({ "id": id }))
        }
        (Method::Post, "/api/lavoro/stop") => {
            let id: u64 = q.get("id").and_then(|s| s.parse().ok()).unwrap_or(0);
            let mut st = state.lock().unwrap();
            match st.jobs.iter_mut().find(|j| j.id == id) {
                Some(j) => {
                    if let Some(c) = j.child.as_mut() {
                        let _ = c.kill();
                    }
                    j.output.push_str("\n[interrotto dall'utente]\n");
                    Ok(json!({ "ok": true }))
                }
                None => Err("lavoro non trovato".into()),
            }
        }
        _ => {
            reply_err(req, 404, "API sconosciuta");
            return;
        }
    };
    match result {
        Ok(v) => reply_json(req, 200, &v),
        Err(e) => reply_err(req, 400, &e),
    }
}

/// Avvia l'interfaccia grafica su http://127.0.0.1:<port>/ (solo dal PC stesso).
pub fn run(port: u16, open_browser: bool) -> Result<(), String> {
    let addr = format!("127.0.0.1:{port}");
    let server = Server::http(&addr).map_err(|e| format!("impossibile aprire {addr}: {e} (AEGIS e' gia' aperto?)"))?;
    let url = format!("http://{addr}/");
    println!("Interfaccia grafica di AEGIS su {url}  (Ctrl+C per chiudere)");
    if open_browser {
        #[cfg(windows)]
        let _ = Command::new("cmd").args(["/c", "start", "", &url]).spawn();
    }
    let state: Shared = Arc::new(Mutex::new(State::default()));
    for req in server.incoming_requests() {
        let st = state.clone();
        std::thread::spawn(move || handle(req, st));
    }
    Ok(())
}

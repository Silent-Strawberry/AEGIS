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
    ("/widgets.js", include_str!("../gui/widgets.js"), "text/javascript; charset=utf-8"),
    ("/kaira.js", include_str!("../gui/kaira.js"), "text/javascript; charset=utf-8"),
    ("/logo.svg", include_str!("../gui/logo.svg"), "image/svg+xml"),
    ("/views/panoramica.js", include_str!("../gui/views/panoramica.js"), "text/javascript; charset=utf-8"),
    ("/views/azioni.js", include_str!("../gui/views/azioni.js"), "text/javascript; charset=utf-8"),
    ("/views/crypto.js", include_str!("../gui/views/crypto.js"), "text/javascript; charset=utf-8"),
    ("/views/simulazioni.js", include_str!("../gui/views/simulazioni.js"), "text/javascript; charset=utf-8"),
    ("/views/conti.js", include_str!("../gui/views/conti.js"), "text/javascript; charset=utf-8"),
    ("/views/pannello.js", include_str!("../gui/views/pannello.js"), "text/javascript; charset=utf-8"),
    ("/views/segnali.js", include_str!("../gui/views/segnali.js"), "text/javascript; charset=utf-8"),
    ("/views/analizza.js", include_str!("../gui/views/analizza.js"), "text/javascript; charset=utf-8"),
    ("/views/laboratorio.js", include_str!("../gui/views/laboratorio.js"), "text/javascript; charset=utf-8"),
    ("/views/impostazioni.js", include_str!("../gui/views/impostazioni.js"), "text/javascript; charset=utf-8"),
    ("/views/guida.js", include_str!("../gui/views/guida.js"), "text/javascript; charset=utf-8"),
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
    /// Il bot in esecuzione continua (sempre in simulazione).
    bot: crate::bot::Bot,
}

/// Una sola preparazione dei dati alla volta (download e modello sono pesanti; evita doppioni in parallelo).
static PREPARE: Mutex<()> = Mutex::new(());

/// Impronta delle impostazioni da cui dipende il pannello: paper trading e segnali dello stesso
/// mercato con lo stesso universo condividono i dati.
fn panel_key(st: &Settings) -> String {
    json!({ "u": st.universe, "c": st.base_currency, "h": st.model_horizon, "lr": st.model_lr, "l2": st.model_l2, "d": st.data_dir, "b": st.backtest_start }).to_string()
}

type Shared = Arc<Mutex<State>>;

/// Acquisisce il lock sullo stato condiviso recuperando da eventuale poison di un thread isolato.
fn lock_state(state: &Mutex<State>) -> std::sync::MutexGuard<'_, State> {
    state.lock().unwrap_or_else(|e| e.into_inner())
}

/// Codice segreto della sessione: scritto nella pagina servita e richiesto a ogni comando che cambia
/// qualcosa. Una pagina web di un altro sito aperta nel browser non puo' leggerlo, quindi non puo'
/// comandare AEGIS (protezione contro le richieste incrociate verso 127.0.0.1).
static TOKEN: std::sync::OnceLock<String> = std::sync::OnceLock::new();

fn token() -> &'static str {
    TOKEN.get_or_init(|| {
        use rand::RngCore;
        let mut b = [0u8; 24];
        rand::thread_rng().fill_bytes(&mut b);
        hex::encode(b)
    })
}

fn read_body(req: &mut Request) -> Value {
    let mut body = String::new();
    let _ = req.as_reader().take(65536).read_to_string(&mut body);
    serde_json::from_str(&body).unwrap_or(Value::Null)
}

/// Comandi che la pagina puo' lanciare come lavoro.
const ALLOWED: &[&str] = &["aggiorna", "backtest", "montecarlo", "modello", "verifica", "analizza", "calibra", "paper", "simula"];

fn safe_arg(a: &str) -> bool {
    !a.is_empty()
        && a.len() <= 40
        && a != "--config"
        && a != "-c"
        && !a.starts_with("--config=")
        && a.chars().all(|c| c.is_ascii_alphanumeric() || "-._^=,:".contains(c))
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
    let label = std::iter::once(cmd.to_string()).chain(args.iter().cloned()).collect::<Vec<_>>().join(" ");
    // Prenota atomicamente lo slot del lavoro prima di spawnare il processo (evita avvii doppi concorrenti)
    let id = {
        let mut st = lock_state(&state);
        if let Some(j) = st.jobs.iter().find(|j| j.running) {
            return Err(format!("e' gia' in corso: {} (attendi la fine o interrompilo)", j.label));
        }
        st.next_id += 1;
        let id = st.next_id;
        st.jobs.push(Job { id, market: file.to_string(), label: label.clone(), output: String::new(), running: true, code: None, started: Instant::now(), ended: None, child: None });
        let n = st.jobs.len();
        if n > 20 {
            st.jobs.drain(0..n - 20);
        }
        id
    };
    let exe = match std::env::current_exe() {
        Ok(e) => e,
        Err(e) => {
            lock_state(&state).jobs.retain(|j| j.id != id);
            return Err(e.to_string());
        }
    };
    let mut c = Command::new(exe);
    c.arg(cmd).args(args).arg("--config").arg(file).stdin(Stdio::null()).stdout(Stdio::piped()).stderr(Stdio::piped());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        c.creation_flags(0x0800_0000); // CREATE_NO_WINDOW
    }
    let mut child = match c.spawn() {
        Ok(ch) => ch,
        Err(e) => {
            lock_state(&state).jobs.retain(|j| j.id != id);
            return Err(format!("avvio non riuscito: {e}"));
        }
    };
    let out = child.stdout.take();
    let err = child.stderr.take();
    {
        let mut st = lock_state(&state);
        if let Some(j) = st.jobs.iter_mut().find(|j| j.id == id) {
            j.child = Some(child);
        }
    }
    let pump = |r: Option<Box<dyn Read + Send>>, state: Shared| {
        std::thread::spawn(move || {
            if let Some(r) = r {
                for line in BufReader::new(r).lines().map_while(Result::ok) {
                    let mut st = lock_state(&state);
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
            let mut st = lock_state(&state2);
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
                let mut st = lock_state(&state2);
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

/// Aspetta la fine di un lavoro e ne restituisce il codice d'uscita (None se interrotto o sparito).
fn wait_job(state: &Shared, id: u64) -> Option<i32> {
    loop {
        std::thread::sleep(Duration::from_millis(500));
        let st = lock_state(&state);
        match st.jobs.iter().find(|j| j.id == id) {
            Some(j) if j.running => {}
            Some(j) => return j.code,
            None => return None,
        }
    }
}

/// Lancia un lavoro appena il server e' libero (attende fino a 30 minuti gli altri lavori) e lo aspetta.
fn run_job_blocking(state: &Shared, file: &str, cmd: &str, args: &[String]) -> Result<i32, String> {
    let t = Instant::now();
    loop {
        if !lock_state(&state).bot.running && !lock_state(&state).bot.run_now {
            return Err("fermato dall'utente".into());
        }
        match start_job(state, file, cmd, args) {
            Ok(id) => return wait_job(state, id).ok_or_else(|| "interrotto".to_string()),
            Err(e) if e.contains("gia' in corso") && t.elapsed() < Duration::from_secs(1800) => std::thread::sleep(Duration::from_secs(3)),
            Err(e) => return Err(e),
        }
    }
}

/// Un giro del bot: per ogni mercato gestito aggiorna i dati e fa avanzare la simulazione che impara.
fn bot_cycle(state: &Shared, auto_mode: bool) {
    let markets = lock_state(&state).bot.markets.clone();
    lock_state(&state).bot.log("ciclo", "", format!("Ciclo del bot: aggiorno {} mercati", markets.len()));
    for m in markets {
        {
            let st = lock_state(&state);
            if !st.bot.running && auto_mode {
                break;
            }
        }
        let cfg = PathBuf::from(&m);
        let before = crate::bot::read_report(&cfg);
        match run_job_blocking(state, &m, "aggiorna", &[]) {
            Ok(0) => {}
            Ok(c) => {
                lock_state(&state).bot.log("errore", &m, format!("aggiornamento dei dati terminato con codice {c}"));
                if !lock_state(&state).bot.running && auto_mode {
                    break;
                }
            }
            Err(e) => {
                lock_state(&state).bot.log("errore", &m, format!("aggiornamento dei dati: {e}"));
                continue;
            }
        }
        if !lock_state(&state).bot.running && auto_mode {
            break;
        }
        if crate::learn::load_state(&cfg).is_none() {
            lock_state(&state).bot.log("info", &m, "nessuna simulazione avviata per questo mercato: avviala dalla vista Simulazione");
            continue;
        }
        match run_job_blocking(state, &m, "simula", &["--continua".to_string()]) {
            Ok(0) => {
                if let Some(after) = crate::bot::read_report(&cfg) {
                    let evs = crate::bot::diff_events(before.as_ref(), &after);
                    let mut st = lock_state(&state);
                    if evs.is_empty() {
                        st.bot.log("info", &m, format!("nessuna nuova operazione; valore {:.2} {}", after["valore"].as_f64().unwrap_or(0.0), after["valuta"].as_str().unwrap_or("")));
                    }
                    for (k, msg) in evs {
                        st.bot.log(&k, &m, msg);
                    }
                }
            }
            Ok(c) => lock_state(&state).bot.log("errore", &m, format!("simulazione terminata con codice {c}")),
            Err(e) => lock_state(&state).bot.log("errore", &m, format!("simulazione: {e}")),
        }
        // Radar News & Spike: controlla tensioni e anomalie live sul mercato (eseguito prima dell'eventuale auto-esecuzione)
        let radar = crate::news_radar::scan(&m);
        let tensione = radar["tensione"].as_u64().unwrap_or(0);
        let n_spike = radar["spike"].as_array().map(|a| a.len()).unwrap_or(0);
        if tensione >= 50 || n_spike > 0 {
            let msg = format!(
                "Radar {} (tensione {}/100): {} spike rilevati. {}",
                radar["stato"].as_str().unwrap_or(""),
                tensione,
                n_spike,
                radar["suggerimento"].as_str().unwrap_or("")
            );
            lock_state(&state).bot.log("spike", &m, &msg);
            crate::notify::send_event(crate::notify::EventKind::MarketSpike, &m, &msg);
        }
        // conti reali: itera su tutti gli account attivi del mercato; prepara gli ordini e li invia automaticamente SOLO se auto_esegui e' attivo
        for acct_meta in crate::live::list_accounts(&cfg) {
            if auto_mode && !lock_state(&state).bot.running {
                break;
            }
            let live_cfg = crate::live::load_for(&cfg, &acct_meta.id);
            if !live_cfg.attivo {
                continue;
            }
            let tag = format!("[{}]", acct_meta.nome);
            if !crate::gui_api::is_real() {
                lock_state(&state).bot.log("info", &m, format!("{tag} conto reale attivo ma AEGIS e' in SIMULAZIONE: nessun ordine preparato"));
                continue;
            }
            match crate::live::propose_for(&cfg, &acct_meta.id) {
                Ok(s) if !s.proposte.is_empty() => {
                    let real_money = crate::broker::info(&s.broker).map(|b| b.real_money).unwrap_or(false);
                    let (closed, cal_note) = crate::live::market_calendar_status(&m, chrono::Local::now().date_naive());
                    if s.auto_esegui && auto_mode && !closed && crate::live::validate_auto_exec_limits(&s, real_money, true).is_ok() {
                        let (ids, skipped_shock) = crate::live::select_auto_exec_ids(&s.proposte, tensione);
                        if skipped_shock > 0 {
                            lock_state(&state).bot.log(
                                "spike",
                                &m,
                                format!("{tag} AUTO-ESECUZIONE: {skipped_shock} acquisti trattenuti per Radar SHOCK CRITICO (tensione {tensione}/100); vendite consentite"),
                            );
                        }
                        if !ids.is_empty() && crate::gui_api::is_real() {
                            match crate::live::approve_for(&cfg, &acct_meta.id, &ids) {
                                Ok(done) => {
                                    let mut n_ok = 0usize;
                                    let mut n_err = 0usize;
                                    {
                                        let mut st = lock_state(&state);
                                        for r in &done {
                                            if r.esito == "INVIATO" { n_ok += 1; } else { n_err += 1; }
                                            st.bot.log(
                                                if r.esito == "INVIATO" { "reale" } else { "errore" },
                                                &m,
                                                format!("{tag} AUTO-ORDINE {} {} {} ({:.2}): {} {}", r.lato, r.titolo, r.broker, r.importo, r.esito, r.dettaglio),
                                            );
                                        }
                                    }
                                    crate::notify::send_event(
                                        crate::notify::EventKind::Proposals,
                                        &format!("{m}:{}", acct_meta.id),
                                        &format!("{tag} AUTO-ESECUZIONE su {}: {} inviati, {} rifiutati/errori.", s.broker, n_ok, n_err),
                                    );
                                }
                                Err(e) => lock_state(&state).bot.log("errore", &m, format!("{tag} auto-esecuzione: {e}")),
                            }
                        }
                        if s.proposte.len() > ids.len() {
                            lock_state(&state).bot.log(
                                "reale",
                                &m,
                                format!("{tag} {} proposte bloccate o trattenute restano in Conto reale per verifica manuale", s.proposte.len() - ids.len()),
                            );
                        }
                    } else if s.auto_esegui && closed {
                        lock_state(&state).bot.log("reale", &m, format!("{tag} borsa chiusa ({cal_note}): {} proposte lasciate in attesa di approvazione", s.proposte.len()));
                    } else if s.auto_esegui && !auto_mode {
                        lock_state(&state).bot.log("reale", &m, format!("{tag} aggiornamento manuale (bot in pausa): {} proposte preparate senza auto-invio", s.proposte.len()));
                    } else {
                        lock_state(&state).bot.log("reale", &m, format!("{tag} {} ordini da approvare nella vista Conto reale", s.proposte.len()));
                    }
                }
                Ok(_) => lock_state(&state).bot.log("reale", &m, format!("{tag} conto reale gia' allineato al bot: nessun ordine")),
                Err(e) => lock_state(&state).bot.log("errore", &m, format!("{tag} conto reale: {e}")),
            }
        }
        // KAIRA AI Mind: analisi automatica event-driven / periodica in thread separato non bloccante
        let k_cfg = crate::kaira_ai::load_config();
        if k_cfg.enabled && k_cfg.auto_in_bot_cycle {
            let regime_now = panel_for(state, &m, false)
                .map(|(pn, _)| if pn.n_days() > 0 { pn.regime[pn.n_days() - 1].name().to_string() } else { "N/D".into() })
                .unwrap_or_else(|_| "N/D".into());
            if let Some(reason) = crate::kaira_ai::should_auto_trigger(&m, &regime_now, tensione, n_spike) {
                let st_clone = state.clone();
                let m_clone = m.clone();
                let radar_clone = radar.clone();
                std::thread::spawn(move || {
                    let ctx = build_kaira_context(&st_clone, &m_clone, Some(radar_clone), None);
                    let res = crate::kaira_ai::analyze_market(&m_clone, None, None, None, &reason, ctx);
                    if res["ok"].as_bool().unwrap_or(false) {
                        let ins = &res["insight"];
                        let stance = ins["market_stance"].as_str().unwrap_or("NEUTRAL");
                        let conf = (ins["confidence"].as_f64().unwrap_or(0.5) * 100.0).round();
                        let brief = ins["executive_briefing"].as_str().unwrap_or("");
                        let msg = format!("KAIRA AI [{stance} {conf:.0}%]: {brief}");
                        lock_state(&st_clone).bot.log("ai", &m_clone, &msg);
                        let has_veto = ins["symbol_insights"].as_array().is_some_and(|arr| {
                            arr.iter().any(|s| s["veto_buy"].as_bool().unwrap_or(false) || s["bias"].as_str() == Some("VETO"))
                        });
                        if stance == "BEARISH" || has_veto {
                            crate::notify::send_event(crate::notify::EventKind::AiAlert, &m_clone, &msg);
                        }
                    }
                });
            }
        }
    }
}

fn build_kaira_context(state: &Shared, file: &str, radar_opt: Option<Value>, focus_symbol: Option<&str>) -> Value {
    let mkt_name = crate::markets()
        .into_iter()
        .find(|(_, f)| f == file)
        .map(|(n, _)| n)
        .unwrap_or_else(|| file.to_string());
    let mut regime = "N/D".to_string();
    let mut regime_lento = "N/D".to_string();
    let mut vix = Value::Null;
    let mut breadth = Value::Null;
    let mut titolo_quant = Value::Null;
    let mut prezzi_mercato = serde_json::Map::new();
    let focus_clean = focus_symbol.map(str::trim).filter(|s| !s.is_empty()).map(|s| s.to_uppercase());

    if let Ok((pn, st)) = panel_for(state, file, false) {
        if pn.n_days() > 0 {
            let t = pn.n_days() - 1;
            regime = pn.regime[t].name().to_string();
            regime_lento = pn.regime_slow[t].name().to_string();
            if pn.vix[t].is_finite() {
                vix = json!(pn.vix[t]);
            }
            if pn.breadth[t].is_finite() {
                breadth = json!(pn.breadth[t]);
            }
            if let Some(ref sym) = focus_clean {
                if let Some(tq) = crate::analysis::ticker_quant_json(&pn, &st, sym) {
                    titolo_quant = tq;
                }
            }
        }
    }
    if focus_clean.is_some() && titolo_quant.is_null() {
        let sym = focus_clean.as_deref().unwrap_or("");
        for (_, other_file) in crate::markets() {
            if other_file == file {
                continue;
            }
            if let Ok((pn, st)) = panel_for(state, &other_file, false) {
                if let Some(tq) = crate::analysis::ticker_quant_json(&pn, &st, sym) {
                    titolo_quant = tq;
                    break;
                }
            }
        }
    }
    let posizioni = live_json(file)
        .ok()
        .and_then(|v| v["posizioni"].as_array().cloned())
        .or_else(|| {
            crate::bot::read_report(Path::new(file)).and_then(|r| r["posizioni"].as_array().cloned())
        })
        .unwrap_or_default();
    for p in &posizioni {
        if let (Some(sym), Some(px)) = (
            p["titolo"].as_str(),
            p["live"].as_f64().or_else(|| p["ultimo"].as_f64()).or_else(|| p["prezzo"].as_f64()),
        ) {
            if px.is_finite() && px > 0.0 {
                prezzi_mercato.insert(sym.to_uppercase(), json!(px));
            }
        }
    }
    let radar = radar_opt.unwrap_or_else(|| crate::news_radar::scan(file));
    let earnings = crate::gui_api::upcoming_earnings(file);
    let ml = crate::gui_api::market_live();
    json!({
        "mercatoNome": mkt_name,
        "regime": regime,
        "regimeLento": regime_lento,
        "vix": vix,
        "breadth": breadth,
        "posizioni": posizioni,
        "prezziMercato": prezzi_mercato,
        "titoloQuant": titolo_quant,
        "spike": radar["spike"],
        "notizie": radar["notizie"],
        "earnings": earnings["earnings"],
        "fearGreed": ml["fearGreed"],
        "eurUsd": ml["eurUsd"],
    })
}

fn build_ai_snapshot(state: &Shared, market_opt: Option<&str>) -> Value {
    let all_mkts = crate::markets();
    let targets: Vec<(String, String)> = match market_opt.map(str::trim).filter(|s| !s.is_empty()) {
        Some(m) => all_mkts.into_iter().filter(|(_, f)| f == m).collect(),
        None => all_mkts,
    };
    let (bot_running, bot_in_cycle, bot_last_cycle, bot_interval) = {
        let st = lock_state(state);
        (st.bot.running, st.bot.in_cycle, st.bot.last_cycle, st.bot.interval_min)
    };
    let build_entries = |max_pos: usize, max_vetoes: usize| -> Vec<Value> {
        let mut arr = Vec::new();
        for (label, file) in &targets {
            let mut regime = "N/D".to_string();
            let mut date_s = String::new();
            let mut vix = Value::Null;
            if let Ok((pn, _)) = panel_for(state, file, false) {
                if pn.n_days() > 0 {
                    let t = pn.n_days() - 1;
                    regime = pn.regime[t].name().to_string();
                    date_s = day_to_date(pn.days[t]);
                    if pn.vix[t].is_finite() {
                        vix = json!((pn.vix[t] * 10.0).round() / 10.0);
                    }
                }
            }
            let rep = crate::bot::read_report(Path::new(file));
            let val = rep.as_ref().and_then(|r| r["valore"].as_f64()).map(|x| (x * 100.0).round() / 100.0);
            let ret = rep.as_ref().and_then(|r| r["rendimento"].as_f64()).map(|x| (x * 10000.0).round() / 10000.0);
            let dd = rep.as_ref().and_then(|r| r["maxDrawdown"].as_f64()).map(|x| (x * 10000.0).round() / 10000.0);
            let top_pos: Vec<Value> = rep
                .as_ref()
                .and_then(|r| r["posizioni"].as_array())
                .into_iter()
                .flatten()
                .take(max_pos)
                .map(|p| {
                    json!({
                        "s": p["titolo"],
                        "w": p["peso"].as_f64().map(|x| (x * 1000.0).round() / 1000.0),
                        "pnl": p["pnl"].as_f64().map(|x| (x * 1000.0).round() / 1000.0),
                    })
                })
                .collect();
            let radar_cached = crate::news_radar::cached_tension(file);
            let vetoes: Vec<Value> = crate::kaira_ai::active_vetoes(Some(file))
                .into_iter()
                .take(max_vetoes)
                .map(|v| json!({ "s": v["symbol"], "ttl": v["ttlRemainingSeconds"] }))
                .collect();
            arr.push(json!({
                "m": file,
                "nome": label,
                "data": date_s,
                "regime": regime,
                "vix": vix,
                "val": val,
                "ret": ret,
                "dd": dd,
                "pos": top_pos,
                "radar": radar_cached.map(|(ten, st_s, sp)| json!({ "ten": ten, "stato": st_s, "spike": sp })),
                "veti": vetoes,
            }));
        }
        arr
    };

    for (max_pos, max_vetoes) in [(5usize, 5usize), (2, 2), (0, 1), (0, 0)] {
        let snap = json!({
            "ts": crate::bot::now_ts(),
            "modo": crate::gui_api::mode(),
            "bot": {
                "attivo": bot_running,
                "inCiclo": bot_in_cycle,
                "ultimoCiclo": bot_last_cycle,
                "intervalloMin": bot_interval,
            },
            "mercati": build_entries(max_pos, max_vetoes),
        });
        if serde_json::to_vec(&snap).map(|b| b.len() < 4096).unwrap_or(false) {
            return snap;
        }
    }
    json!({
        "ts": crate::bot::now_ts(),
        "modo": crate::gui_api::mode(),
        "bot": { "attivo": bot_running, "inCiclo": bot_in_cycle },
        "mercati": [],
        "truncated": true,
    })
}

fn bot_loop(state: Shared) {
    let mut last_tickle = Instant::now();
    loop {
        std::thread::sleep(Duration::from_secs(3));
        // sessione del Client Portal Gateway di Interactive Brokers: va tenuta viva ogni pochi minuti
        if last_tickle.elapsed() > Duration::from_secs(240) {
            last_tickle = Instant::now();
            if crate::markets().iter().any(|(_, m)| {
                let p = Path::new(m);
                crate::live::list_accounts(p).iter().any(|a| {
                    let s = crate::live::load_for(p, &a.id);
                    s.attivo && matches!(s.broker.as_str(), "ibkr" | "ibkr_us")
                })
            }) {
                std::thread::spawn(crate::broker::ib_tickle);
            }
        }
        let (due, auto_mode) = {
            let mut st = lock_state(&state);
            let b = &mut st.bot;
            let due = !b.in_cycle && (b.run_now || (b.running && b.next_cycle.map(|n| Instant::now() >= n).unwrap_or(true)));
            let auto_mode = b.running;
            if due {
                b.in_cycle = true;
                b.run_now = false;
            }
            (due, auto_mode)
        };
        if !due {
            continue;
        }
        bot_cycle(&state, auto_mode);
        let mut st = lock_state(&state);
        let b = &mut st.bot;
        b.in_cycle = false;
        b.last_cycle = Some(crate::bot::now_ts());
        b.next_cycle = Some(Instant::now() + Duration::from_secs(b.interval_min * 60));
    }
}

fn bot_status(state: &Shared) -> Value {
    let st = lock_state(&state);
    let mut v = st.bot.to_json();
    v["modo"] = json!(crate::gui_api::mode());
    v["tuttiMercati"] = json!(crate::markets()
        .into_iter()
        .map(|(n, f)| json!({ "nome": n, "file": f, "gestito": st.bot.markets.contains(&f), "simulazione": crate::learn::load_state(Path::new(&f)).is_some() }))
        .collect::<Vec<_>>());
    v
}

fn live_json(file: &str) -> Result<Value, String> {
    let cfg = PathBuf::from(file);
    let rep = crate::bot::read_report(&cfg).ok_or("nessuna simulazione per questo mercato")?;
    let st = Settings::load(&cfg)?;
    let mut rows = Vec::new();
    let (mut tot, mut tot_prev, mut tot_sim, mut known) = (0.0, 0.0, 0.0, 0usize);
    let mut last_ts: Option<i64> = None;
    for p in rep["posizioni"].as_array().into_iter().flatten() {
        let sym = p["titolo"].as_str().unwrap_or("");
        let qty = p["azioni"].as_f64().unwrap_or(0.0);
        let sim_px = p["ultimo"].as_f64().unwrap_or(f64::NAN);
        let live = crate::bot::live_in_base(sym, &st.base_currency, &st.universe.currencies);
        let (px, prev) = match live {
            Some((x, pr, ts)) => {
                known += 1;
                last_ts = last_ts.max(ts);
                (x, pr.unwrap_or(sim_px))
            }
            None => (sim_px, sim_px),
        };
        tot += qty * px;
        tot_prev += qty * prev;
        tot_sim += qty * sim_px;
        let avg_px = p["prezzoMedio"].as_f64().filter(|x| x.is_finite() && *x > 0.0).unwrap_or(px);
        let var_oggi = if prev.is_finite() && prev > 0.0 { px / prev - 1.0 } else { 0.0 };
        let pnl_pct = if avg_px.is_finite() && avg_px > 0.0 { px / avg_px - 1.0 } else { 0.0 };
        rows.push(json!({ "titolo": sym, "azioni": qty, "prezzoMedio": p["prezzoMedio"], "chiusura": sim_px, "live": px, "variazioneOggi": var_oggi,
            "valore": qty * px, "pnl": pnl_pct, "inDiretta": live.is_some() }));
    }
    let cash = rep["liquidita"].as_f64().unwrap_or(0.0);
    Ok(json!({ "posizioni": rows, "valoreLive": cash + tot, "valoreChiusura": cash + tot_sim, "pnlOggi": tot - tot_prev, "liquidita": cash,
        "prezziLive": known, "oraPrezzi": last_ts, "valuta": rep["valuta"], "capitale": rep["capitale"] }))
}

fn markets_with_sim() -> Vec<String> {
    crate::markets().into_iter().map(|x| x.1).filter(|m| crate::learn::load_state(Path::new(m)).is_some()).collect()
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
        let s = lock_state(&state);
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
    lock_state(&state).cache.insert(key, (Instant::now(), pn.clone()));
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
    let eq_safe = eq.max(1e-9);
    let cap_safe = ps.capital.max(1e-9);
    let bench = r.bench.last().copied();
    let m = (r.equity.len() > 5).then(|| metrics::of_result(&r, &pn.days));
    let mut pos: Vec<Value> = r
        .final_positions
        .iter()
        .map(|(s, q)| {
            let fa = pn.adj(*s, t);
            let last = pn.last[*s][t];
            let avg = q.cost / q.qty.max(1e-12);
            json!({
                "titolo": pn.syms[*s], "azioni": q.qty * fa, "prezzoMedio": avg / fa, "ultimo": last / fa,
                "valore": q.qty * last, "pnl": if avg > 0.0 { last / avg - 1.0 } else { 0.0 }, "peso": q.qty * last / eq_safe,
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
        let target_q = if o.target_value <= 0.0 || !last.is_finite() || last <= 0.0 { 0.0 } else { st.costs.shown_qty(o.target_value / last) };
        let d = target_q - cur;
        if d.abs() < 1e-9 {
            continue;
        }
        orders.push(json!({
            "lato": if d > 0.0 { "COMPRA" } else { "VENDI" }, "titolo": pn.syms[s], "azioni": d.abs(),
            "obiettivo": target_q, "valore": o.target_value, "peso": o.target_value / eq_safe, "motivo": o.reason.name(),
            "rinviato": o.age > 0 || !pn.has_bar(s, t),
        }));
    }
    let trades: Vec<Value> = r
        .trades
        .iter()
        .rev()
        .take(2000)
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
        "rendimento": eq / cap_safe - 1.0, "benchmarkRendimento": bench.map(|b| b / cap_safe - 1.0),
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
    let eq_safe = eq.max(1e-9);
    let k = capital / eq_safe;
    let mut rows: Vec<(usize, f64)> = r.final_positions.iter().map(|(s, q)| (*s, q.qty * pn.last[*s][t])).collect();
    rows.sort_by(|a, b| b.1.total_cmp(&a.1));
    let mut invested = 0.0;
    let pos: Vec<Value> = rows
        .iter()
        .map(|(s, v)| {
            let q = &r.final_positions.iter().find(|x| x.0 == *s).unwrap().1;
            let fa = pn.adj(*s, t);
            let px = pn.last[*s][t];
            let avg = q.cost / q.qty.max(1e-12);
            let ss = sym_stats(pn, &st, *s, t);
            invested += v;
            json!({
                "titolo": pn.syms[*s], "peso": v / eq_safe, "valore": v * k, "azioni": st.costs.shown_qty(q.qty * fa * k), "prezzo": px / fa,
                "stop": if q.stop > 0.0 { Some(q.stop / fa) } else { None }, "guadagno": if avg > 0.0 { px / avg - 1.0 } else { 0.0 },
                "pSu": ss.p_abs, "pRel": ss.p_rel, "conferme": crate::engine::n_confirm(pn, *s, t), "confermeMax": crate::engine::N_CONFIRM,
            })
        })
        .collect();
    let kaira_vetoes = crate::kaira_ai::vetoes_for_ui(Some(file));
    let mut orders = Vec::new();
    for o in &r.pending {
        let s = o.s;
        let px = pn.last[s][t];
        let qpx = px / pn.adj(s, t);
        let cur_v = r.final_positions.iter().find(|x| x.0 == s).map(|x| x.1.qty * px).unwrap_or(0.0);
        let delta = (o.target_value - cur_v) * k;
        if delta.abs() < 1e-6 || !qpx.is_finite() || qpx <= 0.0 {
            continue;
        }
        let lato = if delta > 0.0 { "COMPRA" } else { "VENDI" };
        let veto_ai = if lato == "COMPRA" {
            kaira_vetoes.iter().find(|v| {
                !v["overridden"].as_bool().unwrap_or(false)
                    && v["symbol"].as_str().is_some_and(|vs| vs.eq_ignore_ascii_case(&pn.syms[s]))
            }).map(|v| json!({
                "thesis": v["thesis"],
                "ttlRemainingSeconds": v["ttlRemainingSeconds"],
                "score": v["score"],
            }))
        } else {
            None
        };
        orders.push(json!({
            "lato": lato, "titolo": pn.syms[s], "azioni": st.costs.shown_qty(delta.abs() / qpx),
            "valore": delta.abs(), "pesoObiettivo": o.target_value / eq_safe, "motivo": o.reason.name(), "rinviato": o.age > 0 || !pn.has_bar(s, t),
            "vetoAi": veto_ai,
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
    let mi = crate::analysis::market_internals(pn, &st, t);
    let pw: Vec<(usize, f64)> = rows.iter().map(|&(s, v)| (s, v / eq.max(1e-9))).collect();
    let ph = crate::analysis::portfolio_health(pn, t, &pw);
    let inv_frac = invested / eq.max(1e-9);
    let stress = crate::analysis::portfolio_stress_scenarios(ph.beta_bench, inv_frac, capital);
    // Open Risk (Tudor Jones / Minervini) + Stima fiscale latente & Tax-Loss Harvesting Italia
    let mut stop_risk_amt = 0.0;
    let mut stop_count = 0usize;
    let mut unrl_gain = 0.0;
    let mut unrl_loss = 0.0;
    let mut tlh_candidates: Vec<Value> = Vec::new();
    let tax_rate = if st.tax.enabled { st.tax.rate } else { 0.0 };
    for &(s, v) in &rows {
        if let Some((_, q)) = r.final_positions.iter().find(|x| x.0 == s) {
            if q.stop > 0.0 && pn.last[s][t] > q.stop {
                stop_risk_amt += ((pn.last[s][t] - q.stop) / pn.last[s][t]) * (v * k);
                stop_count += 1;
            }
            let pnl_amt = (v - q.cost) * k;
            let pnl_pct = if q.cost > 1e-9 { v / q.cost - 1.0 } else { 0.0 };
            if pnl_amt >= 0.0 {
                unrl_gain += pnl_amt;
            } else {
                unrl_loss += pnl_amt;
                if pnl_pct <= -0.05 && pnl_amt.abs() >= 25.0 {
                    tlh_candidates.push(json!({
                        "titolo": pn.syms[s],
                        "perditaPct": pnl_pct,
                        "perditaImporto": pnl_amt,
                        "risparmioFiscale": pnl_amt.abs() * tax_rate,
                    }));
                }
            }
        }
    }
    let zainetto_scaled = r.loss_carry.max(0.0) * k;
    let imponibile_oggi = (unrl_gain + unrl_loss - zainetto_scaled).max(0.0);
    let imposta_stimata = imponibile_oggi * tax_rate;
    let dq = crate::analysis::data_quality_audit(pn, st.weekdays_only);
    Ok(json!({
        "capitale": capital, "posizioni": pos, "ordini": orders, "kairaVeti": kaira_vetoes, "gruppi": groups, "protezioni": prot,
        "investito": inv_frac, "liquidita": 1.0 - inv_frac, "prossimoRibilanciamento": next,
        "ensemble": st.ensemble.len() + 1, "orizzonte": st.model_horizon, "mercato": market_json(pn, &st),
        "auditDati": { "totaleTitoli": dq.n_symbols, "fermi": dq.stale_symbols, "saltiAnomali": dq.spike_symbols },
        "fiscoLatente": {
            "attivo": st.tax.enabled,
            "aliquota": tax_rate,
            "plusLatenti": unrl_gain,
            "minusLatenti": unrl_loss,
            "zainetto": zainetto_scaled,
            "impostaStimataOggi": imposta_stimata,
            "candidatiTlh": tlh_candidates,
        },
        "saluteMercato": {
            "attivi": mi.n_active, "sopraSma200": mi.pct_above_sma200, "vicinoMax52s": mi.pct_near_high,
            "drawdownForte": mi.pct_deep_dd, "stage2": mi.pct_stage2, "fallingKnife": mi.pct_falling_knife,
            "divergenza": mi.breadth_divergence, "diagnosi": mi.diagnosis
        },
        "rischioPortafoglio": {
            "posizioni": ph.n_positions, "titoliEffettivi": ph.effective_n, "correlazioneMedia": ph.avg_corr,
            "volatilitaStimata": ph.est_vol_ann, "var95Giorno": ph.est_var95_1d, "beta": ph.beta_bench,
            "giudizio": ph.grade,
            "rischioStopAperti": stop_risk_amt, "rischioStopPct": stop_risk_amt / capital.max(1e-9), "posizioniConStop": stop_count,
            "scenariStress": stress.iter().map(|sc| json!({ "scenario": sc.label, "indice": sc.bench_shock, "impattoPct": sc.port_impact_pct, "impattoImporto": sc.port_impact_amt })).collect::<Vec<_>>()
        },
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
        .with_header(header("Cache-Control", "no-store"))
        .with_header(header("X-Content-Type-Options", "nosniff"))
        .with_header(header("X-Frame-Options", "DENY"))
        .with_header(header("Referrer-Policy", "no-referrer"));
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
    // accetta richieste locali (127.0.0.1/localhost) e, se attivo, dalla tailnet Tailscale (100.64.0.0/10 o *.ts.net)
    let expected_port = *PORT.get().unwrap_or(&0);
    let allow_ts = TAILSCALE_IP.get().and_then(|o| o.as_ref()).is_some();
    if !is_allowed_peer(req.remote_addr(), allow_ts) {
        let _ = req.respond(Response::from_string("indirizzo sorgente non ammesso").with_status_code(403));
        return;
    }
    let host_ok = req
        .headers()
        .iter()
        .find(|h| h.field.equiv("Host"))
        .map(|h| is_allowed_host(h.value.as_str(), expected_port, allow_ts))
        .unwrap_or(false);
    if !host_ok {
        let _ = req.respond(Response::from_string("host non ammesso").with_status_code(403));
        return;
    }
    if method != Method::Get && method != Method::Head {
        let tok = req.headers().iter().find(|h| h.field.equiv("X-AEGIS-Token")).map(|h| h.value.as_str().to_string());
        if tok.as_deref() != Some(token()) {
            reply_err(req, 403, "richiesta non autorizzata: ricarica la pagina di AEGIS");
            return;
        }
    }
    if method == Method::Get && !path.starts_with("/api/") {
        match FILES.iter().find(|f| f.0 == path) {
            Some((_, body, ct)) => {
                let body = if ct.starts_with("text/html") { body.replace("__AEGIS_TOKEN__", token()) } else { body.to_string() };
                let resp = Response::from_string(body)
                    .with_header(header("Content-Type", ct))
                    .with_header(header("Cache-Control", "no-store"))
                    .with_header(header("X-Content-Type-Options", "nosniff"))
                    .with_header(header("X-Frame-Options", "DENY"))
                    .with_header(header("Referrer-Policy", "no-referrer"))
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
        (Method::Get, "/api/segnali") => market_file(&q).and_then(|m| signals_json(&state, &m, q.get("capitale").and_then(|c| crate::parse_num(c)).filter(|c| c.is_finite() && *c > 0.0))),
        (Method::Get, "/api/screener") => market_file(&q).and_then(|m| {
            let (pn, st) = panel_for(&state, &m, false)?;
            if pn.n_days() == 0 {
                return Err("nessun dato disponibile per questo mercato".into());
            }
            let t = pn.n_days() - 1;
            let (leaders, trapped) = crate::analysis::universe_screener(&pn, &st, t);
            let map_row = |r: crate::analysis::ScreenerRow| {
                json!({
                    "titolo": r.symbol, "prezzo": r.price, "minervini": r.minervini, "buffett": r.buffett,
                    "vcpRatio": r.vcp_ratio, "vcpReady": r.vcp_ready, "mom6": r.mom6, "dd52": r.dd52,
                    "pRel": r.p_rel, "nTrappole": r.n_traps, "primaTrappola": r.first_trap
                })
            };
            Ok(json!({
                "valuta": if st.base_currency.is_empty() { "USD" } else { st.base_currency.as_str() },
                "leader": leaders.into_iter().map(map_row).collect::<Vec<_>>(),
                "trappole": trapped.into_iter().map(map_row).collect::<Vec<_>>()
            }))
        }),
        (Method::Get, "/api/maestri") => market_file(&q).and_then(|m| {
            let (pn, st) = panel_for(&state, &m, false)?;
            if pn.n_days() == 0 {
                return Err("nessun dato disponibile per questo mercato".into());
            }
            let t = pn.n_days() - 1;
            let list = crate::analysis::copy_trader_portfolios(&pn, &st, t);
            Ok(json!({
                "valuta": if st.base_currency.is_empty() { "USD" } else { st.base_currency.as_str() },
                "data": crate::data::day_to_date(pn.days[t]),
                "strategie": list.into_iter().map(|g| json!({
                    "id": g.id, "guru": g.guru, "stile": g.style, "regole": g.rule_summary, "liquidita": g.cash_pct,
                    "titoli": g.picks.into_iter().map(|p| json!({
                        "titolo": p.symbol, "peso": p.weight, "prezzo": p.price, "stop2Atr": p.stop_2atr, "nota": p.note
                    })).collect::<Vec<_>>()
                })).collect::<Vec<_>>()
            }))
        }),
        (Method::Get, "/api/crosscheck") => {
            let mut mkts: Vec<(String, String, String, f64, f64, f64, Vec<(i64, f64)>)> = Vec::new();
            let mut vix_now = f64::NAN;
            for (label, file) in [("Europa", "aegis_europa.toml"), ("USA", "aegis.toml"), ("Crypto", "aegis_crypto.toml")] {
                if !Path::new(file).exists() {
                    continue;
                }
                if let Ok((pn, st)) = panel_for(&state, file, false) {
                    if pn.n_days() == 0 || pn.n_sym() == 0 {
                        continue;
                    }
                    let t = pn.n_days() - 1;
                    if vix_now.is_nan() && pn.vix[t].is_finite() {
                        vix_now = pn.vix[t];
                    }
                    let b_idx = pn.bench.unwrap_or(0);
                    let r1m = pn.feat[b_idx][t][crate::panel::f::R_1M];
                    let r3m = pn.feat[b_idx][t][crate::panel::f::MOM_3];
                    let trend = pn.feat[b_idx][t][crate::panel::f::TREND200];
                    let mut rets = Vec::new();
                    for d in t.saturating_sub(90).max(1)..=t {
                        if pn.has_bar(b_idx, d) && pn.has_bar(b_idx, d - 1) && pn.close[b_idx][d - 1] > 0.0 {
                            rets.push((pn.days[d], pn.close[b_idx][d] / pn.close[b_idx][d - 1] - 1.0));
                        }
                    }
                    mkts.push((label.into(), st.universe.benchmark.clone(), pn.regime[t].name().into(), r1m, r3m, trend, rets));
                }
            }
            let mut corrs = Vec::new();
            for i in 0..mkts.len() {
                for j in (i + 1)..mkts.len() {
                    if let Some((c, n)) = crate::analysis::series_corr_on_common_days(&mkts[i].6, &mkts[j].6, 60) {
                        corrs.push(json!({ "coppia": format!("{} ↔ {}", mkts[i].0, mkts[j].0), "correlazione60g": c, "sedute": n }));
                    }
                }
            }
            let mut signals: Vec<String> = Vec::new();
            let eu_on = mkts.iter().find(|x| x.0 == "Europa").map(|x| x.2.contains("RISK-ON")).unwrap_or(false);
            let us_on = mkts.iter().find(|x| x.0 == "USA").map(|x| x.2.contains("RISK-ON")).unwrap_or(false);
            let cr_crisis = mkts.iter().find(|x| x.0 == "Crypto").map(|x| x.2.contains("CRISI") || x.2.contains("RISK-OFF")).unwrap_or(false);
            if eu_on && us_on && !cr_crisis {
                signals.push("RISK-ON GLOBALE SINCRONIZZATO: tutti i mercati confermano il trend rialzista.".into());
            } else if eu_on != us_on {
                signals.push(format!("ROTAZIONE GEOGRAFICA: {} in RISK-ON mentre {} è difensivo — preferenza relativa al mercato più forte.", if eu_on { "Europa" } else { "USA" }, if eu_on { "USA" } else { "Europa" }));
            }
            if cr_crisis && (eu_on || us_on) {
                signals.push("DIVERGENZA LIQUIDITÀ (Murphy): Crypto (barometro liquidità ad alto beta) in debolezza/crisi mentre l'azionario regge — monitorare rischio contagio sui titoli growth.".into());
            }
            if vix_now.is_finite() && vix_now >= 20.0 {
                signals.push(format!("VIX elevato ({vix_now:.1} ≥ 20): volatilità implicita in tensione, evitare ingressi aggressivi su titoli estesi."));
            }
            let leader_3m = mkts.iter().filter(|x| x.4.is_finite()).max_by(|a, b| a.4.total_cmp(&b.4)).map(|x| format!("{} ({:+.1}% a 3m)", x.0, x.4 * 100.0)).unwrap_or_else(|| "—".into());
            Ok(json!({
                "vix": if vix_now.is_finite() { json!(vix_now) } else { Value::Null },
                "leader3m": leader_3m,
                "segnali": signals,
                "mercati": mkts.iter().map(|x| json!({
                    "mercato": x.0, "benchmark": x.1, "regime": x.2, "ret1m": x.3, "ret3m": x.4, "distSma200": x.5
                })).collect::<Vec<_>>(),
                "correlazioni": corrs
            }))
        }
        (Method::Get, "/api/backtest") => crate::gui_api::backtest_open(None).or_else(|_| backtest_json()),
        (Method::Get, "/api/backtest/impostazioni") => market_file(&q).and_then(|m| {
            let st = Settings::load(Path::new(&m))?;
            Ok(json!({ "params": st.params, "costi": st.costs, "tasse": st.tax, "ensemble": st.ensemble.len(), "capitale": st.capital,
                "inizio": st.backtest_start, "valuta": if st.base_currency.is_empty() { "USD".to_string() } else { st.base_currency.to_uppercase() } }))
        }),
        (Method::Get, "/api/backtest/storico") => Ok(crate::gui_api::backtest_history()),
        (Method::Get, "/api/backtest/apri") => crate::gui_api::backtest_open(Some(q.get("id").map(|x| x.as_str()).unwrap_or(""))),
        (Method::Get, "/api/modo") => Ok(json!({ "modo": crate::gui_api::mode() })),
        (Method::Post, "/api/modo") => {
            let v = read_body(&mut req);
            let m = v["modo"].as_str().unwrap_or("").to_string();
            crate::gui_api::set_mode(&m).map(|_| {
                lock_state(&state).bot.log("modo", "", if m == "reale" { "Passato a REALE: gli ordini dei conti attivi possono essere approvati e inviati" } else { "Passato a SIMULAZIONE: nessun ordine reale" });
                json!({ "ok": true, "modo": m })
            })
        }
        (Method::Get, "/api/stime") => market_file(&q).and_then(|m| {
            let mut syms: Vec<String> = q.get("simboli").map(|x| x.split(',').map(|s| s.trim().to_uppercase()).filter(|s| !s.is_empty()).take(30).collect()).unwrap_or_default();
            if syms.is_empty() {
                if let Some(r) = crate::bot::read_report(Path::new(&m)) {
                    syms.extend(r["posizioni"].as_array().into_iter().flatten().filter_map(|p| p["titolo"].as_str().map(String::from)));
                }
                if let Ok(sg) = signals_json(&state, &m, None) {
                    syms.extend(sg["posizioni"].as_array().into_iter().flatten().filter_map(|p| p["titolo"].as_str().map(String::from)));
                }
                let mut seen = std::collections::HashSet::new();
                syms.retain(|s| seen.insert(s.clone()));
                syms.truncate(24);
            }
            let (pn, st) = panel_for(&state, &m, false)?;
            let mut v = crate::gui_api::estimates(&pn, &st, &syms);
            v["mercato"] = market_json(&pn, &st);
            Ok(v)
        }),
        (Method::Get, "/api/mercatolive") => Ok(crate::gui_api::market_live()),
        (Method::Get, "/api/quotazioni") => market_file(&q).and_then(|m| Settings::load(Path::new(&m)).map(|st| crate::gui_api::quotes_json(&st.universe.symbols))),
        (Method::Get, "/api/intraday") => market_file(&q).and_then(|m| {
            let st = Settings::load(Path::new(&m))?;
            let pos = crate::gui_api::parse_weights(q.get("pesi").map(String::as_str).unwrap_or(""))?;
            let cash = q.get("cassa").and_then(|c| c.parse::<f64>().ok()).filter(|c| (0.0..=1.0).contains(c)).unwrap_or(0.0);
            Ok(crate::gui_api::intraday(&pos, cash, &st.universe.benchmark))
        }),
        (Method::Get, "/api/news") => market_file(&q).and_then(|m| crate::gui_api::news(&m)),
        (Method::Get, "/api/news-radar") => market_file(&q).map(|m| crate::news_radar::scan(&m)),
        (Method::Get, "/api/earnings") => market_file(&q).map(|m| crate::gui_api::upcoming_earnings(&m)),
        (Method::Get, "/api/kaira/status") => {
            let probe = q.get("probe").map(|x| x == "1" || x == "true").unwrap_or(false);
            let m_opt = q.get("m").map(String::as_str).filter(|s| !s.is_empty());
            Ok(crate::kaira_ai::status_json(probe, m_opt))
        }
        (Method::Get, "/api/kaira/progress") => Ok(crate::kaira_ai::progress_json()),
        (Method::Post, "/api/kaira/cancel") => {
            let r = crate::kaira_ai::cancel_active();
            if r["wasRunning"].as_bool().unwrap_or(false) {
                lock_state(&state).bot.log("ai", "", "Richiesto annullamento analisi KAIRA AI in corso");
            }
            Ok(r)
        }
        (Method::Get, "/api/kaira/memories") => {
            let cfg = crate::kaira_ai::load_config();
            crate::kaira_ai::fetch_memories(&cfg)
        }
        (Method::Get, "/api/kaira/research") => {
            let cfg = crate::kaira_ai::load_config();
            crate::kaira_ai::fetch_research(&cfg)
        }
        (Method::Post, "/api/kaira/veto/override") => {
            let v = read_body(&mut req);
            let mq: HashMap<String, String> = [("m".to_string(), v["m"].as_str().unwrap_or("").to_string())].into();
            market_file(&mq).and_then(|m| {
                let sym = v["simbolo"].as_str().unwrap_or("").trim();
                let motivo = v["motivo"].as_str().unwrap_or("").trim();
                let res = crate::kaira_ai::override_veto(&m, sym, motivo)?;
                let _ = crate::live::clear_veto_on_all_accounts(Path::new(&m), sym, motivo);
                lock_state(&state).bot.log("ai", &m, format!("Override manuale VETO-AI su {}: {}", sym.to_uppercase(), motivo));
                Ok(res)
            })
        }
        (Method::Post, "/api/kaira/veto/restore") => {
            let v = read_body(&mut req);
            let mq: HashMap<String, String> = [("m".to_string(), v["m"].as_str().unwrap_or("").to_string())].into();
            market_file(&mq).and_then(|m| {
                let sym = v["simbolo"].as_str().unwrap_or("").trim();
                let res = crate::kaira_ai::restore_veto(&m, sym)?;
                lock_state(&state).bot.log("ai", &m, format!("Ripristinato VETO-AI su {}", sym.to_uppercase()));
                Ok(res)
            })
        }
        (Method::Get, "/api/kaira/veto-audit") => {
            market_file(&q).map(|m| {
                let pn_opt = panel_for(&state, &m, false).ok().map(|(pn, _)| pn);
                crate::kaira_ai::evaluate_veto_audit(&m, pn_opt.as_deref())
            })
        }
        (Method::Post, "/api/kaira/config") => {
            let v = read_body(&mut req);
            crate::kaira_ai::save_config(&v).map(|cfg| {
                lock_state(&state).bot.log("ai", "", "Configurazione KAIRA AI aggiornata");
                json!({ "ok": true, "config": cfg })
            })
        }
        (Method::Post, "/api/kaira/analyze") => {
            let v = read_body(&mut req);
            let mq: HashMap<String, String> = [("m".to_string(), v["m"].as_str().unwrap_or("").to_string())].into();
            market_file(&mq).map(|m| {
                let sym = v["simbolo"].as_str();
                let quest = v["domanda"].as_str();
                let use_web = v["web"].as_bool();
                let mem_id = v["memoryId"].as_str().map(str::trim).filter(|s| !s.is_empty());
                let mem_part = v["memoryPart"].as_str().map(str::trim).filter(|s| !s.is_empty());
                let mem = mem_id.map(|id| (id, mem_part));
                let ctx = build_kaira_context(&state, &m, None, sym);
                let res = crate::kaira_ai::analyze_market_with_memory(&m, sym, quest, use_web, "Analisi manuale dalla dashboard AEGIS", ctx, mem);
                if res["ok"].as_bool().unwrap_or(false) {
                    let ins = &res["insight"];
                    lock_state(&state).bot.log("ai", &m, format!(
                        "KAIRA AI [{}]: {}",
                        ins["market_stance"].as_str().unwrap_or("NEUTRAL"),
                        ins["executive_briefing"].as_str().unwrap_or("")
                    ));
                }
                res
            })
        }
        (Method::Post, "/api/kaira/postmortem") => {
            let v = read_body(&mut req);
            let mq: HashMap<String, String> = [("m".to_string(), v["m"].as_str().unwrap_or("").to_string())].into();
            market_file(&mq).and_then(|m| {
                let kind = v["tipo"].as_str().unwrap_or("simulazione").to_ascii_lowercase();
                let mkt_name = crate::markets().into_iter().find(|(_, f)| f == &m).map(|(n, _)| n).unwrap_or_else(|| m.clone());
                let summary = if kind == "backtest" {
                    let id = v["id"].as_str().filter(|s| !s.is_empty());
                    let bt = crate::gui_api::backtest_open(id)?;
                    json!({
                        "da": bt["da"],
                        "a": bt["a"],
                        "benchmark": bt["benchmark"],
                        "capitale": bt["capitale"],
                        "aegis": bt["aegis"],
                        "indice": bt["indice"],
                        "vsIndice": bt["vsIndice"],
                        "rolling12m": bt["rolling12m"],
                        "attribuzione": bt["attribuzione"],
                    })
                } else {
                    let rep = crate::bot::read_report(Path::new(&m)).ok_or("Nessuna simulazione trovata per questo mercato.")?;
                    let periodi: Vec<Value> = rep["periodi"].as_array().into_iter().flatten().rev().take(6).cloned().collect();
                    json!({
                        "inizio": rep["inizio"],
                        "fine": rep["fine"],
                        "benchmark": rep["benchmark"],
                        "capitale": rep["capitale"],
                        "valore": rep["valore"],
                        "cagr": rep["cagr"],
                        "indiceCagr": rep["indiceCagr"],
                        "rendimento": rep["rendimento"],
                        "maxDrawdown": rep["maxDrawdown"],
                        "studi": rep["studi"],
                        "periodiSottoIndice": rep["periodiSottoIndice"],
                        "ultimiPeriodi": periodi,
                        "peggioriTrade": rep["peggiori"].as_array().into_iter().flatten().take(5).cloned().collect::<Vec<_>>(),
                        "miglioriTrade": rep["migliori"].as_array().into_iter().flatten().take(5).cloned().collect::<Vec<_>>(),
                    })
                };
                let quest = v["domanda"].as_str();
                let use_web = v["web"].as_bool().unwrap_or(false);
                let mem_id = v["memoryId"].as_str().map(str::trim).filter(|s| !s.is_empty());
                let mem_part = v["memoryPart"].as_str().map(str::trim).filter(|s| !s.is_empty());
                let mem = mem_id.map(|id| (id, mem_part));
                let res = crate::kaira_ai::analyze_postmortem(&kind, &m, &mkt_name, summary, quest, use_web, mem);
                if res["ok"].as_bool().unwrap_or(false) {
                    let pm = &res["postmortem"];
                    lock_state(&state).bot.log("ai", &m, format!(
                        "KAIRA Post-Mortem ({}) [{}]: {}",
                        kind,
                        pm["verdict"].as_str().unwrap_or("DISCRETO"),
                        pm["executive_briefing"].as_str().unwrap_or("")
                    ));
                }
                Ok(res)
            })
        }
        (Method::Get, "/api/ai/snapshot") => {
            let m_opt = q.get("m").map(String::as_str).filter(|s| !s.is_empty());
            Ok(build_ai_snapshot(&state, m_opt))
        }
        (Method::Get, "/api/impostazioni") => market_file(&q).and_then(|m| crate::gui_api::settings_json(Path::new(&m))),
        (Method::Post, "/api/impostazioni") => {
            let v = read_body(&mut req);
            let mq: HashMap<String, String> = [("m".to_string(), v["m"].as_str().unwrap_or("").to_string())].into();
            market_file(&mq).and_then(|m| {
                crate::gui_api::save_settings(Path::new(&m), &v)?;
                lock_state(&state).bot.log("config", &m, format!("impostazioni salvate: {}", v["sezione"].as_str().unwrap_or("")));
                Ok(json!({ "ok": true }))
            })
        }
        (Method::Post, "/api/backup") => crate::gui_api::backup(),
        (Method::Get, "/api/info") => {
            let port = *PORT.get().unwrap_or(&0);
            let mut info = crate::gui_api::info(port);
            let ts_url = TAILSCALE_IP
                .get()
                .and_then(|o| o.as_ref())
                .map(|ip| format!("http://{ip}:{port}/"));
            info["tailscaleUrl"] = json!(ts_url);
            Ok(info)
        }
        (Method::Get, "/api/bot") => Ok(bot_status(&state)),
        (Method::Get, "/api/simulazione") => market_file(&q).map(|m| {
            crate::bot::read_report(Path::new(&m)).unwrap_or_else(|| {
                let st = Settings::load(Path::new(&m)).unwrap_or_default();
                json!({ "attiva": false, "capitalePredefinito": st.capital })
            })
        }),
        (Method::Get, "/api/live") => market_file(&q).and_then(|m| live_json(&m)),
        (Method::Get, "/api/reale") => market_file(&q).map(|m| crate::live::status_for(Path::new(&m), q.get("a").map(String::as_str))),
        (Method::Get, "/api/reale/salute") => market_file(&q).map(|m| crate::live::preflight_for(Path::new(&m), q.get("a").map(String::as_str))),
        (Method::Get, "/api/reale/tutti") => {
            let mkts = crate::markets();
            let rows: Vec<Value> = std::thread::scope(|sc| {
                let handles: Vec<_> = mkts
                    .into_iter()
                    .map(|(nome, file)| {
                        sc.spawn(move || {
                            let mut items = crate::live::market_accounts_overview(Path::new(&file));
                            for item in &mut items {
                                item["mercato"] = json!(nome);
                                item["file"] = json!(file);
                            }
                            items
                        })
                    })
                    .collect();
                handles.into_iter().flat_map(|h| h.join().unwrap_or_default()).collect()
            });
            Ok(json!({ "conti": rows }))
        }
        (Method::Get, "/api/stato-globale") => {
            let mut rows = Vec::new();
            for (label, file) in [("Europa", "aegis_europa.toml"), ("USA", "aegis.toml"), ("Crypto", "aegis_crypto.toml")] {
                if !Path::new(file).exists() {
                    continue;
                }
                if let Ok((pn, st)) = panel_for(&state, file, false) {
                    if pn.n_days() == 0 {
                        continue;
                    }
                    let t = pn.n_days() - 1;
                    let mi = crate::analysis::market_internals(&pn, &st, t);
                    let (leaders, _) = crate::analysis::universe_screener(&pn, &st, t);
                    let top: Vec<String> = leaders.iter().take(3).map(|r| format!("{}{}", r.symbol, if r.vcp_ready { "*" } else { "" })).collect();
                    rows.push(json!({
                        "mercato": label, "file": file, "data": crate::data::day_to_date(pn.days[t]),
                        "regime": pn.regime[t].name(), "sma200": mi.pct_above_sma200, "stage2": mi.pct_stage2,
                        "fallingKnife": mi.pct_falling_knife, "divergenza": mi.breadth_divergence, "topLeader": top
                    }));
                }
            }
            Ok(json!({ "mercati": rows }))
        }
        (Method::Get, "/api/notifiche") => Ok(crate::notify::status_json()),
        (Method::Post, "/api/notifiche/test") => {
            let v = read_body(&mut req);
            let m = v["m"].as_str().unwrap_or("aegis");
            crate::notify::send_test(m).map(|msg| json!({ "ok": true, "messaggio": msg }))
        }
        (Method::Post, "/api/reale/account/aggiungi") => {
            let v = read_body(&mut req);
            let mq: HashMap<String, String> = [("m".to_string(), v["m"].as_str().unwrap_or("").to_string())].into();
            market_file(&mq).and_then(|m| {
                let nome = v["nome"].as_str().unwrap_or("");
                let broker_id = v["broker"].as_str().unwrap_or("");
                let meta = crate::live::add_account(Path::new(&m), nome, broker_id)?;
                lock_state(&state).bot.log("reale", &m, format!("aggiunto nuovo account '{}' ({})", meta.nome, meta.id));
                Ok(json!({ "ok": true, "account": meta }))
            })
        }
        (Method::Post, "/api/reale/account/rinomina") => {
            let v = read_body(&mut req);
            let mq: HashMap<String, String> = [("m".to_string(), v["m"].as_str().unwrap_or("").to_string())].into();
            market_file(&mq).and_then(|m| {
                let acct = v["account"].as_str().unwrap_or("");
                let nome = v["nome"].as_str().unwrap_or("");
                let meta = crate::live::rename_account(Path::new(&m), acct, nome)?;
                Ok(json!({ "ok": true, "account": meta }))
            })
        }
        (Method::Post, "/api/reale/account/elimina") => {
            let v = read_body(&mut req);
            let mq: HashMap<String, String> = [("m".to_string(), v["m"].as_str().unwrap_or("").to_string())].into();
            market_file(&mq).and_then(|m| {
                let acct = v["account"].as_str().unwrap_or("");
                crate::live::delete_account(Path::new(&m), acct)?;
                lock_state(&state).bot.log("reale", &m, format!("eliminato account ({acct})"));
                Ok(json!({ "ok": true }))
            })
        }
        (Method::Post, "/api/reale/chiavi") => {
            let v = read_body(&mut req);
            let b = v["broker"].as_str().unwrap_or("").to_string();
            let m_raw = v["m"].as_str().unwrap_or("").trim().to_string();
            let (acct, m_opt) = if !m_raw.is_empty() {
                let mq: HashMap<String, String> = [("m".to_string(), m_raw)].into();
                match market_file(&mq) {
                    Ok(m) => {
                        if !crate::broker::brokers_for(&m).contains(&b.as_str()) {
                            return reply_err(req, 400, "broker non valido per questo mercato");
                        }
                        match crate::live::resolve_account_id(Path::new(&m), v["account"].as_str(), true) {
                            Ok(a) => (a, Some(m)),
                            Err(e) => return reply_err(req, 400, &e),
                        }
                    }
                    Err(e) => return reply_err(req, 400, &e),
                }
            } else {
                (crate::live::normalize_account_id(v["account"].as_str()), None)
            };
            crate::broker::save_keys_for(&b, &acct, v["chiave"].as_str().unwrap_or(""), v["segreto"].as_str().unwrap_or("")).and_then(|_| {
                let acct_label = m_opt
                    .as_deref()
                    .map(|m| {
                        let cfg = Path::new(m);
                        let _ = crate::live::with_state_mut_for(cfg, &acct, |s| {
                            s.day_start_equity = None;
                            Ok(())
                        });
                        crate::live::account_name(cfg, &acct)
                    })
                    .unwrap_or_else(|| acct.clone());
                lock_state(&state).bot.log("reale", m_opt.as_deref().unwrap_or(""), format!("[{acct_label}] chiavi API salvate per {b} (cifrate su questo PC)"));
                crate::broker::with_account_scope(&acct, || crate::broker::account(&b))
                    .map(|a| json!({ "ok": true, "valore": a.equity, "valuta": a.currency }))
                    .or_else(|e| Ok(json!({ "ok": false, "errore": e })))
            })
        }
        (Method::Post, "/api/reale/chiavi/elimina") => {
            let v = read_body(&mut req);
            let b = v["broker"].as_str().unwrap_or("").to_string();
            let m_raw = v["m"].as_str().unwrap_or("").trim().to_string();
            let (acct, m_opt) = if !m_raw.is_empty() {
                let mq: HashMap<String, String> = [("m".to_string(), m_raw)].into();
                match market_file(&mq) {
                    Ok(m) => match crate::live::resolve_account_id(Path::new(&m), v["account"].as_str(), true) {
                        Ok(a) => (a, Some(m)),
                        Err(e) => return reply_err(req, 400, &e),
                    },
                    Err(e) => return reply_err(req, 400, &e),
                }
            } else {
                (crate::live::normalize_account_id(v["account"].as_str()), None)
            };
            crate::broker::delete_keys_for(&b, &acct).map(|_| {
                if let Some(ref m) = m_opt {
                    let _ = crate::live::with_state_mut_for(Path::new(m), &acct, |s| {
                        if s.broker == b {
                            s.attivo = false;
                            s.auto_esegui = false;
                            s.proposte.clear();
                        }
                        Ok(())
                    });
                }
                json!({ "ok": true })
            })
        }
        (Method::Post, "/api/reale/impostazioni") => {
            let v = read_body(&mut req);
            let mq: HashMap<String, String> = [("m".to_string(), v["m"].as_str().unwrap_or("").to_string())].into();
            market_file(&mq).and_then(|m| {
                let cfg = PathBuf::from(&m);
                let acct = crate::live::resolve_account_id(&cfg, v["account"].as_str(), true)?;
                crate::live::with_state_mut_for(&cfg, &acct, |s| {
                    if let Some(b) = v["broker"].as_str() {
                        if crate::broker::brokers_for(&m).contains(&b) && b != s.broker {
                            s.broker = b.to_string();
                            s.attivo = false; // cambiando conto la modalita' reale va riattivata
                            s.auto_esegui = false;
                            s.day_start_equity = None;
                            s.proposte.clear();
                        }
                    }
                    if let Some(x) = v["budget"].as_f64().filter(|x| x.is_finite()) {
                        let next_b = x.max(0.0);
                        let real_money = crate::broker::info(&s.broker).map(|b| b.real_money).unwrap_or(false);
                        if s.auto_esegui && real_money && next_b <= 0.0 {
                            return Err("con auto-esecuzione attiva su soldi veri il budget deve restare > 0".into());
                        }
                        s.budget = next_b;
                    }
                    Ok(json!({ "ok": true }))
                })
            })
        }
        (Method::Post, "/api/reale/modalita") => {
            let v = read_body(&mut req);
            let mq: HashMap<String, String> = [("m".to_string(), v["m"].as_str().unwrap_or("").to_string())].into();
            market_file(&mq).and_then(|m| {
                let cfg = PathBuf::from(&m);
                let acct = crate::live::resolve_account_id(&cfg, v["account"].as_str(), true)?;
                let acct_nome = crate::live::account_name(&cfg, &acct);
                let on = v["attivo"].as_bool().unwrap_or(false);
                let msg = crate::live::with_state_mut_for(&cfg, &acct, |s| {
                    let real = crate::broker::info(&s.broker).map(|b| b.real_money).unwrap_or(false);
                    let confirmed = v["conferma"].as_bool() == Some(true)
                        || matches!(v["conferma"].as_str(), Some("SI") | Some("ATTIVA"));
                    if on && real && !confirmed {
                        return Err("conferma richiesta per attivare il conto con soldi veri".into());
                    }
                    if on && !crate::broker::has_keys_for(&s.broker, &acct) {
                        return Err("inserisci prima le chiavi API del conto".into());
                    }
                    s.attivo = on;
                    if !on {
                        s.auto_esegui = false;
                        s.proposte.clear();
                    }
                    Ok(if on {
                        format!("[{acct_nome}] modalita' REALE attivata su {} ({})", s.broker, if real { "soldi veri" } else { "conto di prova" })
                    } else {
                        format!("[{acct_nome}] modalita' reale disattivata")
                    })
                })?;
                lock_state(&state).bot.log("reale", &m, msg);
                Ok(json!({ "ok": true }))
            })
        }
        (Method::Post, "/api/reale/auto") => {
            let v = read_body(&mut req);
            let mq: HashMap<String, String> = [("m".to_string(), v["m"].as_str().unwrap_or("").to_string())].into();
            market_file(&mq).and_then(|m| {
                let cfg = PathBuf::from(&m);
                let acct = crate::live::resolve_account_id(&cfg, v["account"].as_str(), true)?;
                let acct_nome = crate::live::account_name(&cfg, &acct);
                let on = v["autoEsegui"].as_bool().unwrap_or(false);
                let confirmed = v["conferma"].as_bool() == Some(true)
                    || matches!(v["conferma"].as_str(), Some("AUTO") | Some("SI"));
                let msg = crate::live::with_state_mut_for(&cfg, &acct, |s| {
                    if on {
                        if !crate::broker::has_keys_for(&s.broker, &acct) {
                            return Err("inserisci prima le chiavi API del conto".into());
                        }
                        let real = crate::broker::info(&s.broker).map(|b| b.real_money).unwrap_or(false);
                        crate::live::validate_auto_exec_limits(s, real, confirmed)?;
                        s.auto_esegui = true;
                        Ok(format!(
                            "[{acct_nome}] AUTO-ESECUZIONE attivata su {} ({})",
                            s.broker,
                            if real { "soldi veri" } else { "conto di prova" }
                        ))
                    } else {
                        s.auto_esegui = false;
                        Ok(format!("[{acct_nome}] auto-esecuzione disattivata (torna ad approvazione manuale)"))
                    }
                })?;
                lock_state(&state).bot.log("reale", &m, msg);
                Ok(json!({ "ok": true, "autoEsegui": on }))
            })
        }
        (Method::Post, "/api/reale/proponi") => {
            let v = read_body(&mut req);
            let mq: HashMap<String, String> = [("m".to_string(), v["m"].as_str().unwrap_or("").to_string())].into();
            market_file(&mq).and_then(|m| {
                let cfg = PathBuf::from(&m);
                let acct = crate::live::resolve_account_id(&cfg, v["account"].as_str(), true)?;
                crate::live::propose_for(&cfg, &acct).map(|s| json!({ "ok": true, "proposte": s.proposte.len() }))
            })
        }
        (Method::Post, "/api/reale/approva") | (Method::Post, "/api/reale/rifiuta") => {
            let approve = path.ends_with("approva");
            let v = read_body(&mut req);
            let mq: HashMap<String, String> = [("m".to_string(), v["m"].as_str().unwrap_or("").to_string())].into();
            let ids: Vec<String> = v["ids"].as_array().map(|a| a.iter().filter_map(|x| x.as_str().map(String::from)).collect()).unwrap_or_default();
            market_file(&mq).and_then(|m| {
                let cfg = PathBuf::from(&m);
                let acct = crate::live::resolve_account_id(&cfg, v["account"].as_str(), true)?;
                let acct_nome = crate::live::account_name(&cfg, &acct);
                if approve {
                    if !crate::gui_api::is_real() {
                        return Err("AEGIS e' in SIMULAZIONE: passa a REALE con l'interruttore in alto per inviare ordini".to_string());
                    }
                    let done = crate::live::approve_for(&cfg, &acct, &ids)?;
                    let mut st = lock_state(&state);
                    for r in &done {
                        st.bot.log(if r.esito == "INVIATO" { "reale" } else { "errore" }, &m, format!("[{acct_nome}] ordine {} {} {} ({:.2}): {} {}", r.lato, r.titolo, r.broker, r.importo, r.esito, r.dettaglio));
                    }
                    Ok(json!({ "ok": true, "inviati": done.iter().filter(|r| r.esito == "INVIATO").count(), "errori": done.iter().filter(|r| r.esito != "INVIATO").map(|r| format!("{}: {}", r.titolo, r.dettaglio)).collect::<Vec<_>>() }))
                } else {
                    crate::live::reject_for(&cfg, &acct, &ids).map(|_| json!({ "ok": true }))
                }
            })
        }
        (Method::Post, "/api/reale/kill") => {
            let v = read_body(&mut req);
            let mq: HashMap<String, String> = [("m".to_string(), v["m"].as_str().unwrap_or("").to_string())].into();
            market_file(&mq).and_then(|m| {
                let cfg = PathBuf::from(&m);
                let acct = crate::live::resolve_account_id(&cfg, v["account"].as_str(), true)?;
                let acct_nome = crate::live::account_name(&cfg, &acct);
                let r = crate::live::kill_for(&cfg, &acct);
                lock_state(&state).bot.log("kill", &m, format!("KILL-SWITCH account [{acct_nome}]: {}", r.clone().unwrap_or_else(|e| e)));
                r.map(|x| json!({ "ok": true, "messaggio": x }))
            })
        }
        (Method::Post, "/api/bot/avvia") => {
            let mut body = String::new();
            let _ = req.as_reader().take(65536).read_to_string(&mut body);
            let v: Value = serde_json::from_str(&body).unwrap_or(Value::Null);
            let all: Vec<String> = crate::markets().into_iter().map(|x| x.1).collect();
            let chosen: Vec<String> = v["mercati"].as_array().map(|a| a.iter().filter_map(|x| x.as_str().map(String::from)).filter(|m| all.contains(m)).collect()).unwrap_or_default();
            let with_sim = markets_with_sim();
            let mut st = lock_state(&state);
            let b = &mut st.bot;
            if !chosen.is_empty() {
                b.markets = chosen;
            }
            if b.markets.is_empty() {
                b.markets = with_sim;
            }
            if b.markets.is_empty() {
                Err("avvia prima una simulazione (vista Simulazione) per almeno un mercato".to_string())
            } else {
                if let Some(i) = v["intervallo"].as_u64() {
                    b.interval_min = i.clamp(5, 1440);
                }
                b.running = true;
                b.run_now = true;
                let msg = format!("Bot avviato in {} su {} (un ciclo ogni {} minuti)", if crate::gui_api::is_real() { "REALE" } else { "SIMULAZIONE" }, b.markets.join(", "), b.interval_min);
                b.log("avvio", "", msg);
                Ok(json!({ "ok": true }))
            }
        }
        (Method::Post, "/api/bot/pausa") => {
            let mut st = lock_state(&state);
            st.bot.running = false;
            st.bot.run_now = false;
            st.bot.log("pausa", "", "Bot in pausa: nessun nuovo ciclo finche' non lo riavvii");
            Ok(json!({ "ok": true }))
        }
        (Method::Post, "/api/bot/ciclo") => {
            let with_sim = markets_with_sim();
            let mut st = lock_state(&state);
            if st.bot.markets.is_empty() {
                st.bot.markets = with_sim;
            }
            st.bot.run_now = true;
            Ok(json!({ "ok": true }))
        }
        (Method::Post, "/api/bot/kill") => {
            let _ = crate::gui_api::set_mode("simulazione");
            crate::live::bump_global_kill();
            let mut st = lock_state(&state);
            st.bot.running = false;
            st.bot.run_now = false;
            for j in st.jobs.iter_mut().filter(|j| j.running) {
                if let Some(c) = j.child.as_mut() {
                    let _ = c.kill();
                }
                j.output.push_str("\n[fermato dal KILL-SWITCH]\n");
            }
            st.bot.log("kill", "", "KILL-SWITCH: bot fermato e comandi in corso interrotti");
            drop(st);
            let all_mkts: Vec<String> = crate::markets().into_iter().map(|(_, m)| m).collect();
            for (m, acct_nome, r) in crate::live::kill_all_markets_global(&all_mkts) {
                lock_state(&state).bot.log("kill", &m, format!("conto reale [{acct_nome}]: {}", r.unwrap_or_else(|e| e)));
            }
            Ok(json!({ "ok": true }))
        }
        (Method::Get, "/api/lavori") => {
            let st = lock_state(&state);
            Ok(json!({ "lavori": st.jobs.iter().rev().map(|j| { let mut v = job_json(j); v["output"] = json!(""); v }).collect::<Vec<_>>() }))
        }
        (Method::Get, "/api/lavoro") => {
            let id: u64 = q.get("id").and_then(|s| s.parse().ok()).unwrap_or(0);
            let st = lock_state(&state);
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
            let mut st = lock_state(&state);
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

/// Avvia l'interfaccia grafica su http://127.0.0.1:<port>/ e, se Tailscale e' presente,
/// anche sull'IPv4 Tailscale locale (100.64.0.0/10) senza mai esporre la LAN.
static PORT: std::sync::OnceLock<u16> = std::sync::OnceLock::new();
static TAILSCALE_IP: std::sync::OnceLock<Option<String>> = std::sync::OnceLock::new();

pub(crate) fn is_tailscale_ipv4(ip: &str) -> bool {
    ip.trim()
        .parse::<std::net::Ipv4Addr>()
        .map(|a| {
            let o = a.octets();
            o[0] == 100 && (64..=127).contains(&o[1])
        })
        .unwrap_or(false)
}

fn is_allowed_peer(addr: Option<&std::net::SocketAddr>, allow_tailscale: bool) -> bool {
    let Some(a) = addr else { return false };
    if a.ip().is_loopback() {
        return true;
    }
    if allow_tailscale {
        if let std::net::IpAddr::V4(v4) = a.ip() {
            let o = v4.octets();
            return o[0] == 100 && (64..=127).contains(&o[1]);
        }
    }
    false
}

pub(crate) fn is_allowed_host(host_hdr: &str, expected_port: u16, allow_tailscale: bool) -> bool {
    let v = host_hdr.trim();
    if v.is_empty() {
        return false;
    }
    let (host, port_opt) = if let Some(rest) = v.strip_prefix('[') {
        let Some((ip6, tail)) = rest.split_once(']') else { return false };
        if tail.is_empty() {
            (ip6, None)
        } else if let Some(p_str) = tail.strip_prefix(':') {
            let Ok(p) = p_str.parse::<u16>() else { return false };
            (ip6, Some(p))
        } else {
            return false;
        }
    } else if let Some((h, p_str)) = v.rsplit_once(':') {
        let Ok(p) = p_str.parse::<u16>() else { return false };
        (h, Some(p))
    } else {
        (v, None)
    };
    if expected_port > 0 && port_opt != Some(expected_port) {
        return false;
    }
    let low = host.to_ascii_lowercase();
    if matches!(low.as_str(), "127.0.0.1" | "localhost" | "::1") {
        return true;
    }
    allow_tailscale && (is_tailscale_ipv4(&low) || (low.ends_with(".ts.net") && low.len() > 7))
}

fn detect_tailscale_ipv4() -> Option<String> {
    if let Ok(dis) = std::env::var("AEGIS_TAILSCALE") {
        let v = dis.trim().to_ascii_lowercase();
        if matches!(v.as_str(), "0" | "false" | "no" | "off") {
            return None;
        }
    }
    if let Ok(ip) = std::env::var("AEGIS_TAILSCALE_IP") {
        let t = ip.trim().to_string();
        if is_tailscale_ipv4(&t) {
            return Some(t);
        }
    }
    let candidates = [
        "tailscale",
        r"C:\Program Files\Tailscale\tailscale.exe",
    ];
    for bin in candidates {
        let mut cmd = Command::new(bin);
        cmd.args(["ip", "-4"]);
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            cmd.creation_flags(0x0800_0000);
        }
        if let Ok(out) = cmd.output() {
            if out.status.success() {
                if let Some(line) = String::from_utf8_lossy(&out.stdout)
                    .lines()
                    .map(str::trim)
                    .find(|l| is_tailscale_ipv4(l))
                {
                    return Some(line.to_string());
                }
            }
        }
    }
    None
}

pub fn run(port: u16, open_browser: bool) -> Result<(), String> {
    let _ = PORT.set(port);
    let ts_ip = detect_tailscale_ipv4();
    let addr = format!("127.0.0.1:{port}");
    let server = Server::http(&addr).map_err(|e| format!("impossibile aprire {addr}: {e} (AEGIS e' gia' aperto?)"))?;
    let url = format!("http://{addr}/");
    println!("Interfaccia grafica di AEGIS su {url}  (Ctrl+C per chiudere)");
    let ts_server = ts_ip.as_ref().and_then(|ip| {
        let ts_addr = format!("{ip}:{port}");
        match Server::http(&ts_addr) {
            Ok(s) => {
                println!("Accesso Tailscale attivo su http://{ts_addr}/");
                Some(s)
            }
            Err(e) => {
                eprintln!("Avviso Tailscale: impossibile aprire {ts_addr}: {e}");
                None
            }
        }
    });
    let _ = TAILSCALE_IP.set(if ts_server.is_some() { ts_ip } else { None });
    if open_browser {
        #[cfg(windows)]
        let _ = Command::new("cmd").args(["/c", "start", "", &url]).spawn();
    }
    let state: Shared = Arc::new(Mutex::new(State::default()));
    {
        let s = state.clone();
        std::thread::spawn(move || bot_loop(s));
    }
    // Pool fisso di 16 worker thread (evita DoS da thread exhaustion su raffiche HTTP)
    let (tx, rx) = std::sync::mpsc::channel::<Request>();
    let rx = Arc::new(Mutex::new(rx));
    for _ in 0..16 {
        let rx = rx.clone();
        let st = state.clone();
        std::thread::spawn(move || loop {
            let req = {
                let g = rx.lock().unwrap_or_else(|e| e.into_inner());
                g.recv()
            };
            match req {
                Ok(r) => handle(r, st.clone()),
                Err(_) => break,
            }
        });
    }
    if let Some(ts_srv) = ts_server {
        let tx_ts = tx.clone();
        std::thread::spawn(move || {
            for req in ts_srv.incoming_requests() {
                if tx_ts.send(req).is_err() {
                    break;
                }
            }
        });
    }
    for req in server.incoming_requests() {
        if tx.send(req).is_err() {
            break;
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn safe_arg_blocks_config_override_and_shell_chars() {
        assert!(safe_arg("--continua"));
        assert!(safe_arg("2024-01-01"));
        assert!(!safe_arg("--config"));
        assert!(!safe_arg("-c"));
        assert!(!safe_arg("--config=evil.toml"));
        assert!(!safe_arg("a;rm -rf"));
        assert!(!safe_arg(""));
    }

    #[test]
    fn ai_snapshot_is_compact_under_4kb() {
        let state: Shared = Arc::new(Mutex::new(State::default()));
        let snap = build_ai_snapshot(&state, None);
        let raw = serde_json::to_vec(&snap).unwrap();
        assert!(raw.len() < 4096, "snapshot too big: {} bytes", raw.len());
        assert!(snap["bot"].is_object());
        assert!(snap["mercati"].is_array());
    }

    #[test]
    fn tailscale_host_and_ip_guards_restrict_to_loopback_and_cgnat() {
        assert!(is_tailscale_ipv4("100.82.162.14"));
        assert!(is_tailscale_ipv4("100.64.0.1"));
        assert!(is_tailscale_ipv4("100.127.255.254"));
        assert!(!is_tailscale_ipv4("100.63.255.254"));
        assert!(!is_tailscale_ipv4("100.128.0.1"));
        assert!(!is_tailscale_ipv4("192.168.1.15"));

        assert!(is_allowed_host("127.0.0.1:8791", 8791, false));
        assert!(is_allowed_host("localhost:8791", 8791, false));
        assert!(!is_allowed_host("100.82.162.14:8791", 8791, false));
        assert!(is_allowed_host("100.82.162.14:8791", 8791, true));
        assert!(is_allowed_host("nerv.tail1234.ts.net:8791", 8791, true));
        assert!(!is_allowed_host("100.82.162.14:9999", 8791, true));
        assert!(!is_allowed_host("192.168.1.15:8791", 8791, true));
        assert!(!is_allowed_host("evil.com:8791", 8791, true));
    }
}

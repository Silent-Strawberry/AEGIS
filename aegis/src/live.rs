//! Modalita' reale: il conto vero (Alpaca o Bitvavo) copia il portafoglio obiettivo del bot che impara.
//! AEGIS calcola gli ordini necessari e li PROPONE; nessun ordine parte senza l'approvazione dell'utente.
//! Protezioni: modalita' reale da attivare scrivendo ATTIVA (per i conti con soldi veri), budget massimo
//! che il bot puo' usare, importo minimo per ordine, kill-switch che annulla gli ordini aperti.
//! Lo stato di ogni mercato e' in `reale_<mercato>.json` (nessuna chiave: quelle sono cifrate a parte).

use crate::broker;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::path::{Path, PathBuf};

#[derive(Clone, Serialize, Deserialize, Default)]
pub struct Proposal {
    pub id: String,
    pub lato: String,
    pub titolo: String,
    /// Importo nella valuta del conto (per gli acquisti e' quanto si spende).
    pub importo: f64,
    /// Quantita' (per le vendite e' quanto si vende).
    pub quantita: f64,
    pub prezzo: f64,
    pub peso_obiettivo: f64,
    pub motivo: String,
    pub creata: i64,
}

#[derive(Clone, Serialize, Deserialize, Default)]
pub struct Record {
    pub t: i64,
    pub broker: String,
    pub lato: String,
    pub titolo: String,
    pub importo: f64,
    pub quantita: f64,
    pub esito: String,
    pub dettaglio: String,
}

#[derive(Clone, Serialize, Deserialize)]
pub struct LiveState {
    #[serde(default)]
    pub broker: String,
    /// Modalita' reale attiva (senza, gli ordini non possono essere approvati).
    pub attivo: bool,
    /// Esecuzione automatica senza approvazione manuale nei cicli del bot (opt-in esplicito).
    #[serde(default)]
    pub auto_esegui: bool,
    /// Massimo capitale che il bot puo' gestire sul conto (0 = tutto il conto).
    pub budget: f64,
    /// Importo massimo di un singolo ordine (0 = nessun limite oltre al budget).
    #[serde(default)]
    pub max_ordine: f64,
    /// Ordini inviati al massimo in un giorno (0 = nessun limite).
    #[serde(default)]
    pub max_ordini_giorno: u32,
    /// Finestra anti-duplicato in secondi (stile NautilusTrader idempotency guard):
    /// impedisce di inviare lo stesso ordine (stesso lato e titolo) due volte entro N secondi.
    /// Default: 300s (5 minuti); 0 = disattivato.
    #[serde(default = "default_dup_window")]
    pub duplicate_window_sec: i64,
    /// Collar di slippage per ordini Limit (in punti base, es. 35 = ±0,35% dal prezzo di riferimento).
    /// 0 = ordini a mercato (comportamento classico); >0 = ordini Limit con collar su Alpaca/IBKR/Bitvavo.
    #[serde(default)]
    pub limit_collar_bps: f64,
    /// Guardia Fat-Finger (stile NautilusTrader / LEAN): deviazione massima consentita tra prezzo live
    /// del broker e ultimo prezzo noto del modello (default 0.08 = ±8%; 0 = disattivato).
    #[serde(default = "default_max_price_dev")]
    pub max_price_dev_pct: f64,
    /// Stale Data Guard: eta' massima in giorni di calendario dell'ultimo dato della simulazione
    /// prima di bloccare la generazione di proposte (default 5 giorni; 0 = disattivato).
    #[serde(default = "default_max_data_age")]
    pub max_data_age_days: i64,
    /// Daily Loss Circuit Breaker (stile NautilusTrader / LEAN): perdita giornaliera massima sul conto
    /// (es. 0.05 = -5%) oltre la quale vengono bloccati nuovi acquisti per il resto della giornata (0 = spento).
    #[serde(default = "default_max_daily_loss")]
    pub max_daily_loss_pct: f64,
    /// Riferimento equity di inizio giornata `(YYYY-MM-DD, equity)` per il circuit breaker giornaliero.
    #[serde(default)]
    pub day_start_equity: Option<(String, f64)>,
    /// Adatta automaticamente il budget al capitale reale del conto (e opzionalmente max_ordine se auto_max_ordine_pct > 0), senza imporre tetti artificiali al numero di ordini.
    #[serde(default)]
    pub auto_limiti: bool,
    /// Percentuale del capitale del conto assegnata al bot in modalita' auto_limiti (default 1.0 = 100%).
    #[serde(default = "default_auto_budget_pct")]
    pub auto_budget_pct: f64,
    /// Percentuale massima del budget per singolo ordine in modalita' auto_limiti (default 0.0 = illimitato / fino al budget).
    #[serde(default = "default_auto_max_ordine_pct")]
    pub auto_max_ordine_pct: f64,
    pub proposte: Vec<Proposal>,
    pub storico: Vec<Record>,
}

fn default_auto_budget_pct() -> f64 {
    1.0
}

fn default_auto_max_ordine_pct() -> f64 {
    0.0
}

fn default_max_price_dev() -> f64 {
    0.08
}

fn default_max_data_age() -> i64 {
    5
}

fn default_max_daily_loss() -> f64 {
    0.05
}

impl Default for LiveState {
    fn default() -> Self {
        Self {
            broker: String::new(),
            attivo: false,
            auto_esegui: false,
            budget: 0.0,
            max_ordine: 0.0,
            max_ordini_giorno: 0,
            duplicate_window_sec: default_dup_window(),
            limit_collar_bps: 0.0,
            max_price_dev_pct: default_max_price_dev(),
            max_data_age_days: default_max_data_age(),
            max_daily_loss_pct: default_max_daily_loss(),
            day_start_equity: None,
            auto_limiti: false,
            auto_budget_pct: default_auto_budget_pct(),
            auto_max_ordine_pct: default_auto_max_ordine_pct(),
            proposte: Vec::new(),
            storico: Vec::new(),
        }
    }
}

/// Calcola automaticamente `(budget, max_ordine, max_ordini_giorno)` proporzionali al capitale live del conto.
/// Restituisce `None` se `equity <= 0` (non sovrascrive mai i limiti esistenti se il conto e' temporaneamente a 0).
pub fn compute_auto_limits(equity: f64, budget_pct: f64, max_ord_pct: f64, min_order_floor: f64, _top_n: usize) -> Option<(f64, f64, u32)> {
    if !equity.is_finite() || equity <= 0.0 {
        return None;
    }
    let bp = budget_pct.clamp(0.05, 1.0);
    let budget = ((equity * bp) * 100.0).floor() / 100.0;
    if budget <= 0.0 {
        return None;
    }
    let max_ord = if !max_ord_pct.is_finite() || max_ord_pct <= 0.0 {
        0.0
    } else {
        let mp = max_ord_pct.clamp(0.05, 1.0);
        let raw_mo = (budget * mp).max(min_order_floor).min(budget);
        ((raw_mo * 100.0).floor() / 100.0).max(0.01).min(budget)
    };
    // Nessun tetto artificiale sul numero di ordini giornalieri (0 = illimitato)
    Some((budget, max_ord, 0))
}

/// Se `auto_limiti` e' attivo sull'account, aggiorna su disco `budget` (e `max_ordine` se `auto_max_ordine_pct > 0`)
/// in proporzione al capitale live `equity` (se > 0), lasciando `max_ordini_giorno` invariato.
pub fn sync_auto_limits(cfg: &Path, account_id: &str, equity: f64) -> Option<(f64, f64, u32)> {
    let top_n = crate::config::Settings::load(cfg).map(|c| c.params.top_n).unwrap_or(10);
    let acct_id = normalize_account_id(Some(account_id));
    let _g = LIVE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let mut s = load_for_unlocked(cfg, &acct_id);
    if !s.auto_limiti {
        return None;
    }
    let floor = broker::min_order_amount(&s.broker);
    let (b, mo, _) = compute_auto_limits(equity, s.auto_budget_pct, s.auto_max_ordine_pct, floor, top_n)?;
    if (s.budget - b).abs() >= 0.01 || (s.max_ordine - mo).abs() >= 0.01 {
        s.budget = b;
        s.max_ordine = mo;
        let _ = save_for_unlocked(cfg, &acct_id, &s);
    }
    Some((b, mo, s.max_ordini_giorno))
}

/// Verifica il Circuit Breaker di perdita giornaliera massima: restituisce `Err` se l'equity attuale
/// e' scesa oltre `max_loss_pct` rispetto all'equity di inizio giornata.
pub fn check_daily_loss_breaker(cur_equity: f64, start_equity: f64, max_loss_pct: f64) -> Result<(), String> {
    if max_loss_pct <= 0.0 || !cur_equity.is_finite() || !start_equity.is_finite() || start_equity <= 0.0 {
        return Ok(());
    }
    let chg = cur_equity / start_equity - 1.0;
    if chg <= -max_loss_pct {
        return Err(format!(
            "Daily Loss Circuit Breaker: conto a {:.2}% oggi (limite -{:.1}%). Nuovi acquisti bloccati fino a domani.",
            chg * 100.0,
            max_loss_pct * 100.0
        ));
    }
    Ok(())
}

/// Calendario sedute e festivita' principali di borsa (stile QuantConnect LEAN / LumiBot).
/// Restituisce `(chiuso, descrizione)` per la data e il mercato richiesti.
pub fn market_calendar_status(cfg_file: &str, date: chrono::NaiveDate) -> (bool, String) {
    use chrono::{Datelike, Weekday};
    let f = cfg_file.to_lowercase();
    if f.contains("crypto") {
        return (false, "Mercato Crypto aperto 24/7".into());
    }
    let wd = date.weekday();
    if wd == Weekday::Sat || wd == Weekday::Sun {
        return (true, "Fine settimana: borse azionarie chiuse".into());
    }
    let (m, d) = (date.month(), date.day());
    let is_eu = f.contains("europa");
    if (m, d) == (1, 1) {
        return (true, "Festivita' di borsa: Capodanno".into());
    }
    if (m, d) == (12, 25) {
        return (true, "Festivita' di borsa: Natale".into());
    }
    if is_eu {
        if (m, d) == (5, 1) {
            return (true, "Festivita' borse europee: Festa dei Lavoratori (1 Maggio)".into());
        }
        if (m, d) == (12, 26) {
            return (true, "Festivita' borse europee: Santo Stefano (26 Dicembre)".into());
        }
        return (false, "Giorno di borsa aperta (Europa)".into());
    }
    // USA (NYSE / NASDAQ)
    if (m, d) == (7, 4) {
        return (true, "Festivita' NYSE/NASDAQ: Independence Day (4 Luglio)".into());
    }
    if (m, d) == (6, 19) {
        return (true, "Festivita' NYSE/NASDAQ: Juneteenth (19 Giugno)".into());
    }
    // Thanksgiving: 4° giovedi' di novembre
    if m == 11 && wd == Weekday::Thu && (22..=28).contains(&d) {
        return (true, "Festivita' NYSE/NASDAQ: Thanksgiving".into());
    }
    (false, "Giorno di borsa aperta (USA)".into())
}

/// Diagnostica Pre-Flight (Self-Test pre-trading): controlla tutti i presidi di sicurezza
/// prima di attivare o inviare ordini su un conto paper o reale.
#[allow(dead_code)]
pub fn preflight(cfg: &Path) -> Value {
    preflight_for(cfg, None)
}

/// Diagnostica Pre-Flight (Self-Test pre-trading) per un singolo account: controlla tutti i presidi di sicurezza
/// prima di attivare o inviare ordini su un conto paper o reale.
pub fn preflight_for(cfg: &Path, account_id: Option<&str>) -> Value {
    let acct_id = resolve_account_id(cfg, account_id, false).unwrap_or_else(|_| DEFAULT_ACCOUNT_ID.to_string());
    let s = load_for(cfg, &acct_id);
    let today = chrono::Local::now().date_naive();
    let cfg_str = cfg.to_string_lossy().to_string();
    let (closed, cal_note) = market_calendar_status(&cfg_str, today);
    let rep = crate::bot::read_report(cfg);
    let mut checks: Vec<Value> = Vec::new();
    let mut add = |nome: &str, stato: &str, dettaglio: String| {
        checks.push(json!({ "nome": nome, "stato": stato, "dettaglio": dettaglio }));
    };

    let modo = crate::gui_api::mode();
    add("Modalita' generale", if modo == "reale" { "warn" } else { "ok" }, format!("Modalita' attuale: {}", modo.to_uppercase()));
    add("Calendario seduta", if closed { "warn" } else { "ok" }, cal_note);

    match &rep {
        Some(r) => {
            let fine = r["fine"].as_str().unwrap_or("");
            let n_obj = r["obiettivi"].as_array().map(|a| a.len()).unwrap_or(0);
            match check_data_freshness(fine, today, s.max_data_age_days) {
                Ok(()) => add("Freschezza dati (Stale Guard)", "ok", format!("Ultimo dato {fine}, {n_obj} titoli obiettivo (limite {}g)", s.max_data_age_days)),
                Err(e) => add("Freschezza dati (Stale Guard)", "error", e),
            }
        }
        None => add("Simulazione che impara", "warn", "Nessuna simulazione trovata per questo mercato: avviala prima di generare proposte.".into()),
    }

    let has_k = !s.broker.is_empty()
        && broker::has_keys_for(&s.broker, &acct_id)
        && (!matches!(s.broker.as_str(), "ibkr" | "ibkr_us") || broker::gateway_reachable());
    add(
        "Credenziali / Gateway broker",
        if has_k { "ok" } else { "warn" },
        if has_k {
            format!("Configurato per {}", s.broker)
        } else if matches!(s.broker.as_str(), "ibkr" | "ibkr_us") {
            format!("Gateway non avviato su https://localhost:5000 ({})", s.broker)
        } else {
            format!("Chiavi/accesso non configurati per {}", s.broker)
        },
    );

    let limits_ok = s.auto_limiti || s.budget > 0.0 || s.max_daily_loss_pct > 0.0 || s.max_price_dev_pct > 0.0;
    let auto_tag = if s.auto_limiti {
        let mo_tag = if s.auto_max_ordine_pct > 0.0 {
            format!("{:.0}%", s.auto_max_ordine_pct * 100.0)
        } else {
            "illimitato".to_string()
        };
        format!("[AUTO budget {:.0}% / max ord: {mo_tag}] ", s.auto_budget_pct * 100.0)
    } else {
        String::new()
    };
    add(
        "Limiti di rischio",
        if limits_ok { "ok" } else { "warn" },
        format!(
            "{}Budget: {}, Max ordine: {}, Max/giorno: {}, Anti-dup: {}s, Fat-Finger: {:.1}%, Collar Limit: {} bps",
            auto_tag,
            if s.budget > 0.0 { format!("{:.2}", s.budget) } else { "tutto il conto".into() },
            if s.max_ordine > 0.0 { format!("{:.2}", s.max_ordine) } else { "illimitato".into() },
            if s.max_ordini_giorno > 0 { s.max_ordini_giorno.to_string() } else { "illimitato".into() },
            s.duplicate_window_sec,
            s.max_price_dev_pct * 100.0,
            s.limit_collar_bps
        ),
    );

    let ncfg = crate::notify::load_config();
    add(
        "Notifiche esterne",
        "ok",
        if ncfg.enabled { "Attive (notifiche_aegis.json)".into() } else { "Disattivate (opt-in)".into() },
    );
    let (k_st, k_det) = crate::kaira_ai::preflight_summary(&cfg_str);
    add("KAIRA AI Mind", &k_st, k_det);

    let real_money = broker::info(&s.broker).map(|b| b.real_money).unwrap_or(false);
    add(
        "Esecuzione ordini",
        if s.auto_esegui && real_money { "warn" } else { "ok" },
        if s.auto_esegui {
            "AUTOMATICA (senza approvazione manuale; tutti i limiti, Fat-Finger, VETO-AI e Radar Shock restano attivi)".into()
        } else {
            "Approvazione manuale richiesta per ogni ordine".into()
        },
    );

    if let Ok(st_cfg) = crate::config::Settings::load(cfg) {
        let bl_n = st_cfg.universe.blacklist.len();
        add(
            "Blacklist universo",
            "ok",
            if bl_n > 0 { format!("{bl_n} titoli esclusi: {}", st_cfg.universe.blacklist.join(", ")) } else { "Nessun titolo in blacklist".into() },
        );
        let cfg_issues = st_cfg.validate();
        add(
            "Integrita' configurazione (.toml)",
            if cfg_issues.is_empty() { "ok" } else { "warn" },
            if cfg_issues.is_empty() { "Configurazione valida (nessun duplicato o parametro fuori range)".into() } else { cfg_issues.join("; ") },
        );
    }

    let errors = checks.iter().filter(|c| c["stato"] == "error").count();
    let warns = checks.iter().filter(|c| c["stato"] == "warn").count();
    let acct_nome = account_name(cfg, &acct_id);
    json!({
        "ok": errors == 0,
        "accountId": acct_id,
        "accountNome": acct_nome,
        "errori": errors,
        "avvisi": warns,
        "controlli": checks
    })
}

/// Verifica freschezza dati (Stale Data Guard): blocca se `last_date` (YYYY-MM-DD) e' piu' vecchia di `max_days`.
pub fn check_data_freshness(last_date: &str, today: chrono::NaiveDate, max_days: i64) -> Result<(), String> {
    if max_days <= 0 || last_date.trim().is_empty() {
        return Ok(());
    }
    let parsed = chrono::NaiveDate::parse_from_str(last_date.trim(), "%Y-%m-%d")
        .map_err(|_| format!("data ultimo dato non valida: {last_date}"))?;
    let age = (today - parsed).num_days();
    if age > max_days {
        return Err(format!(
            "Stale Data Guard: ultimo dato del {last_date} ({age} giorni fa, limite {max_days}g). Aggiorna prima i dati."
        ));
    }
    Ok(())
}

/// Verifica Fat-Finger: blocca se `broker_px` diverge oltre `max_dev_pct` da `ref_px`.
pub fn check_price_deviation(broker_px: f64, ref_px: f64, max_dev_pct: f64) -> Result<(), String> {
    if max_dev_pct <= 0.0 || !ref_px.is_finite() || ref_px <= 0.0 || !broker_px.is_finite() || broker_px <= 0.0 {
        return Ok(());
    }
    let dev = (broker_px / ref_px - 1.0).abs();
    if dev > max_dev_pct {
        return Err(format!(
            "Fat-Finger Guard: prezzo broker {broker_px:.4} diverge del {:.1}% dal riferimento {ref_px:.4} (limite {:.1}%)",
            dev * 100.0,
            max_dev_pct * 100.0
        ));
    }
    Ok(())
}

fn default_dup_window() -> i64 {
    300
}

/// Voce di riconciliazione tra portafoglio obiettivo del modello e posizioni reali sul broker
/// (ispirato a NautilusTrader / QuantConnect LEAN Portfolio Reconciliation).
#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct ReconcileItem {
    pub titolo: String,
    pub peso_obiettivo: f64,
    pub peso_reale: f64,
    pub drift: f64,
    pub valore_reale: f64,
    /// Stato: "OK", "DRIFT", "MANCANTE", "IN_USCITA", "FUORI_UNIVERSO"
    pub stato: String,
}

#[derive(Clone, Debug, Serialize, Deserialize, Default)]
pub struct ReconcileReport {
    pub capitale_gestito: f64,
    pub drift_totale_l1: f64,
    pub disallineamenti: usize,
    pub voci: Vec<ReconcileItem>,
}

/// Calcolo puro della riconciliazione portafoglio reale vs obiettivo del modello.
/// Segnala drift superiori all'1% e isola chiaramente i titoli fuori universo (mai toccati).
pub fn reconcile(
    goals: &[(String, f64, String)],
    holdings: &[broker::Holding],
    cash: f64,
    budget: f64,
    universe: &[String],
) -> ReconcileReport {
    let managed_now: f64 = holdings.iter().filter(|h| universe.is_empty() || universe.contains(&h.symbol)).map(|h| h.value).sum();
    let mut capital = cash.max(0.0) + managed_now;
    if budget > 0.0 {
        capital = capital.min(budget);
    }
    let mut voci = Vec::new();
    let mut drift_l1 = 0.0;
    let mut dis = 0usize;
    let mut seen = std::collections::HashSet::new();

    for (sym, target_w, _) in goals {
        seen.insert(sym.clone());
        let held = holdings.iter().find(|h| &h.symbol == sym);
        let val = held.map(|h| h.value).unwrap_or(0.0);
        let real_w = if capital > 1e-9 { val / capital } else { 0.0 };
        let drift = real_w - *target_w;
        drift_l1 += drift.abs();
        let stato = if val <= 1e-9 && *target_w > 0.01 {
            dis += 1;
            "MANCANTE"
        } else if drift.abs() > 0.02 {
            dis += 1;
            "DRIFT"
        } else {
            "OK"
        };
        voci.push(ReconcileItem { titolo: sym.clone(), peso_obiettivo: *target_w, peso_reale: real_w, drift, valore_reale: val, stato: stato.into() });
    }

    for h in holdings {
        if seen.contains(&h.symbol) {
            continue;
        }
        let in_u = universe.is_empty() || universe.contains(&h.symbol);
        let real_w = if capital > 1e-9 { h.value / capital } else { 0.0 };
        if in_u {
            drift_l1 += real_w;
            dis += 1;
            voci.push(ReconcileItem { titolo: h.symbol.clone(), peso_obiettivo: 0.0, peso_reale: real_w, drift: real_w, valore_reale: h.value, stato: "IN_USCITA".into() });
        } else {
            voci.push(ReconcileItem { titolo: h.symbol.clone(), peso_obiettivo: 0.0, peso_reale: real_w, drift: 0.0, valore_reale: h.value, stato: "FUORI_UNIVERSO".into() });
        }
    }

    voci.sort_by(|a, b| b.drift.abs().total_cmp(&a.drift.abs()));
    ReconcileReport { capitale_gestito: capital, drift_totale_l1: drift_l1, disallineamenti: dis, voci }
}

/// Verifica anti-duplicato: vero se lo stesso broker + lato + titolo e' gia' stato inviato (o ha esito incerto) nella finestra.
pub fn is_duplicate_recent(storico: &[Record], done: &[Record], broker: &str, lato: &str, titolo: &str, now_ts: i64, window_sec: i64) -> bool {
    if window_sec <= 0 {
        return false;
    }
    storico.iter().chain(done.iter()).any(|r| {
        (r.esito == "INVIATO" || r.esito == "INCERTO")
            && r.broker == broker
            && r.lato == lato
            && r.titolo == titolo
            && (now_ts - r.t).abs() <= window_sec
    })
}

pub const DEFAULT_ACCOUNT_ID: &str = "default";
const MAX_ACCOUNTS_PER_MARKET: usize = 20;

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
pub struct AccountMeta {
    pub id: String,
    pub nome: String,
}

pub fn normalize_account_id(raw: Option<&str>) -> String {
    let s = raw.unwrap_or("").trim().to_ascii_lowercase();
    let clean: String = s
        .chars()
        .filter(|c| c.is_ascii_alphanumeric() || *c == '_' || *c == '-')
        .take(32)
        .collect();
    if clean.is_empty() || clean == DEFAULT_ACCOUNT_ID {
        DEFAULT_ACCOUNT_ID.to_string()
    } else {
        clean
    }
}

pub fn state_path(cfg: &Path) -> PathBuf {
    let stem = cfg.file_stem().and_then(|x| x.to_str()).unwrap_or("aegis");
    PathBuf::from(format!("reale_{stem}.json"))
}

pub fn accounts_index_path(cfg: &Path) -> PathBuf {
    let stem = cfg.file_stem().and_then(|x| x.to_str()).unwrap_or("aegis");
    PathBuf::from(format!("reale_{stem}_accounts.json"))
}

pub fn state_path_for(cfg: &Path, account_id: &str) -> PathBuf {
    let id = normalize_account_id(Some(account_id));
    if id == DEFAULT_ACCOUNT_ID {
        state_path(cfg)
    } else {
        let stem = cfg.file_stem().and_then(|x| x.to_str()).unwrap_or("aegis");
        PathBuf::from(format!("reale_{stem}__{id}.json"))
    }
}

fn default_accounts_list() -> Vec<AccountMeta> {
    vec![AccountMeta { id: DEFAULT_ACCOUNT_ID.to_string(), nome: "Principale".to_string() }]
}

fn list_accounts_unlocked(cfg: &Path) -> Vec<AccountMeta> {
    let Ok(txt) = std::fs::read_to_string(accounts_index_path(cfg)) else {
        return default_accounts_list();
    };
    let Ok(raw) = serde_json::from_str::<Vec<AccountMeta>>(&txt) else {
        return default_accounts_list();
    };
    let mut out = Vec::new();
    let mut seen = std::collections::HashSet::new();
    for m in raw {
        let id = normalize_account_id(Some(&m.id));
        if !seen.insert(id.clone()) {
            continue;
        }
        let nome = m.nome.trim();
        let nome = if nome.is_empty() {
            if id == DEFAULT_ACCOUNT_ID { "Principale".to_string() } else { id.clone() }
        } else {
            nome.chars().take(48).collect()
        };
        out.push(AccountMeta { id, nome });
    }
    if out.is_empty() { default_accounts_list() } else { out }
}

fn save_accounts_index_unlocked(cfg: &Path, list: &[AccountMeta]) -> Result<(), String> {
    let dst = accounts_index_path(cfg);
    let tmp = dst.with_extension(format!("json.{}.tmp", std::process::id()));
    let data = serde_json::to_string_pretty(list).map_err(|e| e.to_string())?;
    std::fs::write(&tmp, &data).map_err(|e| e.to_string())?;
    std::fs::rename(&tmp, &dst).or_else(|_| {
        let _ = std::fs::remove_file(&tmp);
        std::fs::write(&dst, &data)
    }).map_err(|e| e.to_string())
}

pub fn list_accounts(cfg: &Path) -> Vec<AccountMeta> {
    let _g = LIVE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    list_accounts_unlocked(cfg)
}

pub fn resolve_account_id(cfg: &Path, requested: Option<&str>, strict: bool) -> Result<String, String> {
    let list = list_accounts(cfg);
    let req_raw = requested.map(str::trim).filter(|s| !s.is_empty());
    match req_raw {
        None => {
            if strict && list.len() > 1 {
                Err("specifica l'account su cui operare".into())
            } else {
                Ok(list[0].id.clone())
            }
        }
        Some(r) => {
            let norm = normalize_account_id(Some(r));
            if list.iter().any(|a| a.id == norm) {
                Ok(norm)
            } else if strict {
                Err("account non trovato".into())
            } else {
                Ok(list[0].id.clone())
            }
        }
    }
}

pub fn account_name(cfg: &Path, account_id: &str) -> String {
    let norm = normalize_account_id(Some(account_id));
    list_accounts(cfg)
        .into_iter()
        .find(|a| a.id == norm)
        .map(|a| a.nome)
        .unwrap_or(norm)
}

fn make_account_slug(nome: &str, existing: &[AccountMeta]) -> String {
    let mut base: String = nome
        .trim()
        .to_ascii_lowercase()
        .chars()
        .map(|c| if c.is_ascii_alphanumeric() { c } else { '_' })
        .collect();
    while base.contains("__") {
        base = base.replace("__", "_");
    }
    let base = base.trim_matches('_').chars().take(20).collect::<String>();
    let base = if base.is_empty() || base == DEFAULT_ACCOUNT_ID { "conto".to_string() } else { base };
    if !existing.iter().any(|a| a.id == base) {
        return base;
    }
    for n in 2..=999 {
        let cand = format!("{base}_{n}");
        if !existing.iter().any(|a| a.id == cand) {
            return cand;
        }
    }
    format!("conto_{}", now())
}

pub fn add_account(cfg: &Path, nome: &str, broker_id: &str) -> Result<AccountMeta, String> {
    let nome_clean: String = nome.trim().chars().take(48).collect();
    if nome_clean.is_empty() {
        return Err("inserisci un nome per il nuovo account".into());
    }
    let allowed = broker::brokers_for(&cfg.to_string_lossy());
    if allowed.is_empty() {
        return Err("nessun broker configurabile per questo mercato".into());
    }
    let chosen_broker = if broker_id.trim().is_empty() {
        allowed[0].to_string()
    } else if allowed.contains(&broker_id.trim()) {
        broker_id.trim().to_string()
    } else {
        return Err("broker non valido per questo mercato".into());
    };
    let _g = LIVE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let mut list = list_accounts_unlocked(cfg);
    if list.len() >= MAX_ACCOUNTS_PER_MARKET {
        return Err(format!("raggiunto il limite di {MAX_ACCOUNTS_PER_MARKET} account per questo mercato"));
    }
    let id = make_account_slug(&nome_clean, &list);
    let st = LiveState { broker: chosen_broker, ..Default::default() };
    save_for_unlocked(cfg, &id, &st)?;
    let meta = AccountMeta { id, nome: nome_clean };
    list.push(meta.clone());
    save_accounts_index_unlocked(cfg, &list)?;
    Ok(meta)
}

pub fn rename_account(cfg: &Path, account_id: &str, new_nome: &str) -> Result<AccountMeta, String> {
    let nome_clean: String = new_nome.trim().chars().take(48).collect();
    if nome_clean.is_empty() {
        return Err("il nome dell'account non puo' essere vuoto".into());
    }
    let id = normalize_account_id(Some(account_id));
    let _g = LIVE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let mut list = list_accounts_unlocked(cfg);
    let item = list.iter_mut().find(|a| a.id == id).ok_or("account non trovato")?;
    item.nome = nome_clean.clone();
    let updated = item.clone();
    save_accounts_index_unlocked(cfg, &list)?;
    Ok(updated)
}

pub fn delete_account(cfg: &Path, account_id: &str) -> Result<(), String> {
    let id = normalize_account_id(Some(account_id));
    let _g = LIVE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let mut list = list_accounts_unlocked(cfg);
    if list.len() <= 1 {
        return Err("deve rimanere almeno un account per questo mercato".into());
    }
    let pos = list.iter().position(|a| a.id == id).ok_or("account non trovato")?;
    let st = load_for_unlocked(cfg, &id);
    if st.attivo {
        return Err("disattiva prima questo account prima di eliminarlo".into());
    }
    list.remove(pos);
    save_accounts_index_unlocked(cfg, &list)?;
    let path = state_path_for(cfg, &id);
    if let Err(e) = std::fs::remove_file(&path) {
        if e.kind() != std::io::ErrorKind::NotFound {
            return Err(e.to_string());
        }
    }
    for b in broker::brokers_for(&cfg.to_string_lossy()) {
        let _ = broker::delete_keys_for(b, &id);
    }
    Ok(())
}

fn load_for_unlocked(cfg: &Path, account_id: &str) -> LiveState {
    let mut s: LiveState = std::fs::read_to_string(state_path_for(cfg, account_id)).ok().and_then(|t| serde_json::from_str(&t).ok()).unwrap_or_default();
    let allowed = broker::brokers_for(&cfg.to_string_lossy());
    if !allowed.contains(&s.broker.as_str()) {
        s.broker = allowed.first().map(|x| x.to_string()).unwrap_or_default();
        s.attivo = false;
    }
    s
}

pub fn load_for(cfg: &Path, account_id: &str) -> LiveState {
    load_for_unlocked(cfg, account_id)
}

#[allow(dead_code)]
pub fn load(cfg: &Path) -> LiveState {
    load_for_unlocked(cfg, DEFAULT_ACCOUNT_ID)
}

static LIVE_LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());
/// Generazione globale di Kill-Switch (incrementata dal Kill-Switch generale `/api/bot/kill`, mai resettata).
static GLOBAL_KILL_GEN: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
/// Generazioni Kill-Switch per singolo account `(state_path_for(cfg, account_id))` per evitare interferenze cross-account.
static ACCOUNT_KILL_GEN: std::sync::OnceLock<std::sync::Mutex<std::collections::HashMap<PathBuf, u64>>> = std::sync::OnceLock::new();
/// Protezione anti-concorrenza per `approve_for` sullo stesso account.
static IN_FLIGHT_APPROVALS: std::sync::OnceLock<std::sync::Mutex<std::collections::HashSet<PathBuf>>> = std::sync::OnceLock::new();
const PROPOSAL_TTL_SEC: i64 = 3600;

fn kill_gen_snapshot(key: &Path) -> (u64, u64) {
    let g = GLOBAL_KILL_GEN.load(std::sync::atomic::Ordering::SeqCst);
    let map = ACCOUNT_KILL_GEN.get_or_init(|| std::sync::Mutex::new(std::collections::HashMap::new()));
    let a = map.lock().unwrap_or_else(|e| e.into_inner()).get(key).copied().unwrap_or(0);
    (g, a)
}

fn bump_account_kill(key: &Path) {
    let map = ACCOUNT_KILL_GEN.get_or_init(|| std::sync::Mutex::new(std::collections::HashMap::new()));
    let mut g = map.lock().unwrap_or_else(|e| e.into_inner());
    let v = g.entry(key.to_path_buf()).or_insert(0);
    *v = v.wrapping_add(1);
}

pub fn bump_global_kill() {
    GLOBAL_KILL_GEN.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
}

struct InFlightGuard(PathBuf);
impl InFlightGuard {
    fn acquire(key: &Path) -> Result<Self, String> {
        let set = IN_FLIGHT_APPROVALS.get_or_init(|| std::sync::Mutex::new(std::collections::HashSet::new()));
        let mut g = set.lock().unwrap_or_else(|e| e.into_inner());
        if !g.insert(key.to_path_buf()) {
            return Err("invio ordini gia' in corso per questo account: attendi il completamento".into());
        }
        Ok(Self(key.to_path_buf()))
    }
}
impl Drop for InFlightGuard {
    fn drop(&mut self) {
        if let Some(set) = IN_FLIGHT_APPROVALS.get() {
            set.lock().unwrap_or_else(|e| e.into_inner()).remove(&self.0);
        }
    }
}

fn effective_universe(cfg: &Path, rep: &Value) -> Vec<String> {
    let mut u: Vec<String> = rep["universo"]
        .as_array()
        .map(|a| a.iter().filter_map(|x| x.as_str().map(String::from)).collect())
        .unwrap_or_default();
    if let Ok(st) = crate::config::Settings::load(cfg) {
        if u.is_empty() {
            u = st.universe.active_symbols();
        }
        for sh in st.universe.safe_haven {
            if !sh.is_empty() && !u.contains(&sh) {
                u.push(sh);
            }
        }
    }
    u
}

/// Carica, modifica e salva atomicamente lo stato live di uno specifico account sotto `LIVE_LOCK`.
pub fn with_state_mut_for<T>(cfg: &Path, account_id: &str, f: impl FnOnce(&mut LiveState) -> Result<T, String>) -> Result<T, String> {
    let _g = LIVE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let mut s = load_for_unlocked(cfg, account_id);
    let out = f(&mut s)?;
    save_for_unlocked(cfg, account_id, &s)?;
    Ok(out)
}

/// Carica, modifica e salva atomicamente lo stato live sotto `LIVE_LOCK` (evita race con `propose`/`approve`).
#[allow(dead_code)]
pub fn with_state_mut<T>(cfg: &Path, f: impl FnOnce(&mut LiveState) -> Result<T, String>) -> Result<T, String> {
    with_state_mut_for(cfg, DEFAULT_ACCOUNT_ID, f)
}

fn save_for_unlocked(cfg: &Path, account_id: &str, s: &LiveState) -> Result<(), String> {
    let dst = state_path_for(cfg, account_id);
    let tmp = dst.with_extension(format!("json.{}.tmp", std::process::id()));
    let data = serde_json::to_string_pretty(s).map_err(|e| e.to_string())?;
    std::fs::write(&tmp, &data).map_err(|e| e.to_string())?;
    std::fs::rename(&tmp, &dst).or_else(|_| {
        let _ = std::fs::remove_file(&tmp);
        std::fs::write(&dst, &data)
    }).map_err(|e| e.to_string())
}

#[allow(dead_code)]
pub fn save_for(cfg: &Path, account_id: &str, s: &LiveState) -> Result<(), String> {
    save_for_unlocked(cfg, account_id, s)
}

#[allow(dead_code)]
pub fn save(cfg: &Path, s: &LiveState) -> Result<(), String> {
    save_for_unlocked(cfg, DEFAULT_ACCOUNT_ID, s)
}

fn now() -> i64 {
    crate::bot::now_ts()
}

/// Calcolo puro degli ordini (testato): porta i titoli dell'universo verso i pesi obiettivo.
/// - capitale gestito = liquidita' + valore dei titoli dell'universo, al massimo `budget` (se > 0);
/// - i titoli fuori dall'universo non vengono mai toccati;
/// - un titolo dell'universo presente nel conto ma assente dagli obiettivi viene venduto tutto;
/// - differenze sotto `min_order` vengono ignorate; prima le vendite, poi gli acquisti piu' grandi.
#[allow(dead_code)]
pub fn plan(
    goals: &[(String, f64, String)],
    holdings: &[broker::Holding],
    cash: f64,
    budget: f64,
    universe: &[String],
    min_floor: f64,
    price_of: &dyn Fn(&str) -> Option<f64>,
    t: i64,
    whole: bool,
) -> Vec<Proposal> {
    plan_with_dust(goals, holdings, cash, budget, universe, min_floor, 0.0, price_of, t, whole)
}

pub fn plan_with_dust(
    goals: &[(String, f64, String)],
    holdings: &[broker::Holding],
    cash: f64,
    budget: f64,
    universe: &[String],
    min_floor: f64,
    dust_floor: f64,
    price_of: &dyn Fn(&str) -> Option<f64>,
    t: i64,
    whole: bool,
) -> Vec<Proposal> {
    let managed_now: f64 = holdings.iter().filter(|h| universe.contains(&h.symbol)).map(|h| h.value).sum();
    let mut capital = cash.max(0.0) + managed_now;
    if budget > 0.0 {
        capital = capital.min(budget);
    }
    let min_order = (capital * 0.01).max(min_floor);
    let mut targets: Vec<(String, f64, String)> = goals.iter().filter(|g| universe.is_empty() || universe.contains(&g.0)).cloned().collect();
    for h in holdings.iter().filter(|h| universe.contains(&h.symbol)) {
        if !targets.iter().any(|t| t.0 == h.symbol) {
            targets.push((h.symbol.clone(), 0.0, "uscita dal portafoglio del bot".into()));
        }
    }
    let mut out: Vec<Proposal> = Vec::new();
    for (sym, w, why) in targets {
        let held = holdings.iter().find(|h| h.symbol == sym);
        let cur = held.map(|h| h.value).unwrap_or(0.0);
        let held_qty = held.map(|h| h.qty).unwrap_or(0.0);
        let diff = w * capital - cur;
        let full_exit = w <= 0.0 && held_qty > 0.0;
        if full_exit && dust_floor > 0.0 && cur < dust_floor {
            out.push(Proposal {
                id: format!("{t}-{sym}"),
                lato: "NON DISPONIBILE".into(),
                titolo: sym.clone(),
                importo: cur,
                quantita: held_qty,
                prezzo: held.map(|h| h.price).unwrap_or(0.0),
                peso_obiettivo: w,
                motivo: format!("residuo ({cur:.2}) sotto il minimo del broker ({dust_floor:.2}): liquida manualmente dall'app del broker"),
                creata: t,
            });
            continue;
        }
        if diff.abs() < min_order && !full_exit {
            continue;
        }
        let px = held.map(|h| h.price).filter(|p| *p > 0.0).or_else(|| price_of(&sym)).filter(|p| *p > 0.0);
        let Some(px) = px else {
            out.push(Proposal { id: format!("{t}-{sym}"), lato: "NON DISPONIBILE".into(), titolo: sym.clone(), importo: diff.abs(), quantita: 0.0, prezzo: 0.0, peso_obiettivo: w, motivo: "prezzo non disponibile presso il broker".into(), creata: t });
            continue;
        };
        let (lato, mut qty) = if diff > 0.0 { ("COMPRA", diff / px) } else { ("VENDI", if full_exit { held_qty } else { (-diff / px).min(held_qty) }) };
        let mut importo = diff.abs();
        if whole {
            // azioni intere: si arrotonda per difetto (mai oltre l'obiettivo o il budget)
            qty = qty.floor();
            if qty < 1.0 {
                continue;
            }
            importo = qty * px;
        }
        out.push(Proposal { id: format!("{t}-{sym}"), lato: lato.into(), titolo: sym, importo, quantita: qty, prezzo: px, peso_obiettivo: w, motivo: why, creata: t });
    }
    out.sort_by(|a, b| (a.lato != "VENDI").cmp(&(b.lato != "VENDI")).then(b.importo.total_cmp(&a.importo)));
    out
}

fn live_price_for(broker: &str, sym: &str, exchange_prices: &std::collections::HashMap<String, f64>) -> Option<f64> {
    if broker::is_crypto_exchange(broker) {
        if !exchange_prices.is_empty() {
            return exchange_prices.get(&broker::to_broker(broker, sym)).copied();
        }
        let target_cur = if broker == "binance_testnet" { "USD" } else { "EUR" };
        crate::bot::live_in_base(sym, target_cur, &Default::default()).map(|x| x.0)
    } else if broker::is_eur_equity(broker) {
        // azioni europee: prezzo live convertito in euro (franchi svizzeri, sterline)
        crate::bot::live_in_base(sym, "EUR", &Default::default()).map(|x| x.0)
    } else {
        crate::bot::quote(sym).and_then(|q| q["prezzo"].as_f64())
    }
}

fn ref_price_in_broker_currency(ref_px: f64, rep_cur: &str, broker: &str) -> f64 {
    let b_cur = broker::info(broker).map(|b| b.currency).unwrap_or(rep_cur);
    let b_norm = if b_cur == "USDT" { "USD" } else { b_cur };
    let r_norm = if rep_cur.eq_ignore_ascii_case("USDT") || rep_cur.is_empty() { "USD" } else { rep_cur };
    if b_norm.eq_ignore_ascii_case(r_norm) {
        return ref_px;
    }
    if let Some(eurusd) = crate::bot::quote("EURUSD=X").and_then(|q| q["prezzo"].as_f64()) {
        if eurusd > 0.0 {
            if r_norm.eq_ignore_ascii_case("EUR") && b_norm.eq_ignore_ascii_case("USD") {
                return ref_px * eurusd;
            }
            if r_norm.eq_ignore_ascii_case("USD") && b_norm.eq_ignore_ascii_case("EUR") {
                return ref_px / eurusd;
            }
        }
    }
    ref_px
}

pub(crate) fn apply_ai_vetoes(proposte: &mut [Proposal], vetoes: &[serde_json::Value]) {
    for p in proposte.iter_mut() {
        if p.lato != "COMPRA" {
            continue;
        }
        if let Some(v) = vetoes.iter().find(|x| {
            x["symbol"]
                .as_str()
                .is_some_and(|s| s.trim().eq_ignore_ascii_case(p.titolo.trim()))
        }) {
            let thesis = v["thesis"].as_str().unwrap_or("").trim();
            let reason = if thesis.is_empty() {
                "rischio grave segnalato da KAIRA AI".to_string()
            } else {
                thesis.chars().take(120).collect()
            };
            p.lato = "VETO-AI".into();
            p.motivo = format!("Veto KAIRA AI: {reason}");
        }
    }
}

/// Ripristina in `COMPRA` eventuali proposte `VETO-AI` sul simbolo sbloccato manualmente per uno specifico account.
/// Non tocca mai `VENDI`, `FAT-FINGER` o `CIRCUIT-BREAKER`.
pub fn clear_veto_on_proposal_for(cfg: &Path, account_id: &str, symbol: &str, reason: &str) -> Result<bool, String> {
    let sym = symbol.trim();
    if sym.is_empty() {
        return Ok(false);
    }
    let id = normalize_account_id(Some(account_id));
    let _guard = LIVE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let mut s = load_for_unlocked(cfg, &id);
    let mut changed = false;
    for p in s.proposte.iter_mut() {
        if p.lato == "VETO-AI" && p.titolo.trim().eq_ignore_ascii_case(sym) {
            p.lato = "COMPRA".into();
            let r_short: String = reason.trim().chars().take(80).collect();
            p.motivo = format!("Override manuale veto AI ({r_short}) — {}", p.motivo);
            changed = true;
        }
    }
    if changed {
        save_for_unlocked(cfg, &id, &s)?;
    }
    Ok(changed)
}

#[allow(dead_code)]
pub fn clear_veto_on_proposal(cfg: &Path, symbol: &str, reason: &str) -> Result<bool, String> {
    clear_veto_on_proposal_for(cfg, DEFAULT_ACCOUNT_ID, symbol, reason)
}

pub fn clear_veto_on_all_accounts(cfg: &Path, symbol: &str, reason: &str) -> Result<bool, String> {
    let mut any = false;
    for meta in list_accounts(cfg) {
        if clear_veto_on_proposal_for(cfg, &meta.id, symbol, reason)? {
            any = true;
        }
    }
    Ok(any)
}

/// Calcola gli ordini che porterebbero il conto vero sul portafoglio obiettivo del bot e li salva come proposte.
#[allow(dead_code)]
pub fn propose(cfg: &Path) -> Result<LiveState, String> {
    propose_for(cfg, DEFAULT_ACCOUNT_ID)
}

pub fn propose_for(cfg: &Path, account_id: &str) -> Result<LiveState, String> {
    let acct_id = normalize_account_id(Some(account_id));
    let key = state_path_for(cfg, &acct_id);
    let init_kill = kill_gen_snapshot(&key);
    let s_snap = {
        let _guard = LIVE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        load_for_unlocked(cfg, &acct_id)
    };
    if s_snap.broker.is_empty() {
        return Err("nessun conto reale configurato per questo mercato: scegli un broker in Impostazioni conti".into());
    }
    let rep = crate::bot::read_report(cfg).ok_or("avvia prima la simulazione che impara: il conto reale ne copia il portafoglio")?;
    if let Some(last_d) = rep["fine"].as_str() {
        check_data_freshness(last_d, chrono::Local::now().date_naive(), s_snap.max_data_age_days)?;
    }
    let universe = effective_universe(cfg, &rep);
    if universe.is_empty() {
        return Err("universo titoli mancante nel report di simulazione".into());
    }
    // Chiamate HTTP di rete eseguite FUORI da LIVE_LOCK (non bloccano mai il Kill-Switch)
    let acct = broker::with_account_scope(&acct_id, || broker::account(&s_snap.broker))?;
    let mut eff_budget = s_snap.budget;
    if s_snap.auto_limiti {
        if let Some((b, _, _)) = sync_auto_limits(cfg, &acct_id, acct.equity) {
            eff_budget = b;
        }
    }
    let today_s = chrono::Local::now().format("%Y-%m-%d").to_string();
    let start_eq = match &s_snap.day_start_equity {
        Some((d, eq)) if d == &today_s && *eq > 0.0 => *eq,
        _ => acct.equity,
    };
    let daily_breaker_err = check_daily_loss_breaker(acct.equity, start_eq, s_snap.max_daily_loss_pct).err();
    let goals: Vec<(String, f64, String)> = rep["obiettivi"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|o| Some((o["titolo"].as_str()?.to_string(), o["peso"].as_f64()?, o["motivo"].as_str().unwrap_or("").to_string())))
        .collect();
    let prices = if broker::is_crypto_exchange(&s_snap.broker) {
        broker::prices_for(&s_snap.broker)?
    } else {
        Default::default()
    };
    let price_of = |sym: &str| -> Option<f64> { live_price_for(&s_snap.broker, sym, &prices) };
    let floor = broker::min_order_amount(&s_snap.broker);
    let dust_floor = match s_snap.broker.as_str() {
        "bitvavo" => 5.0,
        "binance" | "binance_testnet" | "kraken" => 10.0,
        "alpaca_paper" | "alpaca_live" => 0.01,
        _ => 0.0,
    };
    let eff_cash = if broker::whole_shares(&s_snap.broker) { acct.cash } else { acct.cash * 0.992 };
    let mut proposte = plan_with_dust(&goals, &acct.holdings, eff_cash, eff_budget, &universe, floor, dust_floor, &price_of, now(), broker::whole_shares(&s_snap.broker));
    if let Some(ref why) = daily_breaker_err {
        for p in &mut proposte {
            if p.lato == "COMPRA" {
                p.lato = "CIRCUIT-BREAKER".into();
                p.motivo = why.clone();
            }
        }
    }
    let mkt_name = cfg.file_name().and_then(|x| x.to_str()).unwrap_or("aegis.toml");
    let ai_vetoes = crate::kaira_ai::active_vetoes(Some(mkt_name));
    if !ai_vetoes.is_empty() {
        apply_ai_vetoes(&mut proposte, &ai_vetoes);
    }
    if s_snap.max_price_dev_pct > 0.0 {
        let rep_cur = rep["valuta"].as_str().unwrap_or("USD");
        let mut ref_px: std::collections::HashMap<String, f64> = std::collections::HashMap::new();
        for arr_key in ["posizioni", "obiettivi"] {
            if let Some(arr) = rep[arr_key].as_array() {
                for item in arr {
                    let px = item["ultimo"].as_f64().or_else(|| item["prezzo"].as_f64());
                    if let (Some(sym), Some(px)) = (item["titolo"].as_str(), px) {
                        if px.is_finite() && px > 0.0 {
                            ref_px.insert(sym.to_string(), ref_price_in_broker_currency(px, rep_cur, &s_snap.broker));
                        }
                    }
                }
            }
        }
        for p in &mut proposte {
            if (p.lato == "COMPRA" || p.lato == "VENDI") && p.prezzo > 0.0 {
                if let Some(&rp) = ref_px.get(&p.titolo) {
                    // Le VENDI protettive (stop-loss / ribilanciamenti in calo) tollerano scostamenti fino a max(3x, 35%)
                    let limit_dev = if p.lato == "VENDI" {
                        (s_snap.max_price_dev_pct * 3.0).max(0.35)
                    } else {
                        s_snap.max_price_dev_pct
                    };
                    if let Err(why) = check_price_deviation(p.prezzo, rp, limit_dev) {
                        p.lato = "FAT-FINGER".into();
                        p.motivo = why;
                    }
                }
            }
        }
    }
    let s = {
        let _guard = LIVE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let mut s = load_for_unlocked(cfg, &acct_id);
        if s.broker != s_snap.broker || kill_gen_snapshot(&key) != init_kill {
            return Err("stato dell'account cambiato durante il calcolo delle proposte: operazione annullata".into());
        }
        s.day_start_equity = Some((today_s, start_eq));
        s.proposte = proposte;
        save_for_unlocked(cfg, &acct_id, &s)?;
        s
    };
    if !s.proposte.is_empty() && !s.auto_esegui && crate::gui_api::is_real() {
        let stem = cfg.file_stem().and_then(|x| x.to_str()).unwrap_or("aegis");
        let acct_nome = account_name(cfg, &acct_id);
        crate::notify::send_event(
            crate::notify::EventKind::Proposals,
            &format!("{stem}:{acct_id}"),
            &format!("[{acct_nome}] {} nuove proposte pronte su {} (in attesa di approvazione manuale).", s.proposte.len(), s.broker),
        );
    }
    Ok(s)
}

/// Invia gli ordini approvati dall'utente. Richiede la modalita' reale attiva.
/// Non mantiene `LIVE_LOCK` durante l'I/O di rete (il Kill-Switch non viene mai bloccato) e salva lo stato dopo ogni ordine.
#[allow(dead_code)]
pub fn approve(cfg: &Path, ids: &[String]) -> Result<Vec<Record>, String> {
    approve_for(cfg, DEFAULT_ACCOUNT_ID, ids)
}

pub fn approve_for(cfg: &Path, account_id: &str, ids: &[String]) -> Result<Vec<Record>, String> {
    let acct_id = normalize_account_id(Some(account_id));
    let key = state_path_for(cfg, &acct_id);
    let _in_flight = InFlightGuard::acquire(&key)?;
    let init_kill = kill_gen_snapshot(&key);
    let (s_snap, selected) = {
        let _guard = LIVE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let s = load_for_unlocked(cfg, &acct_id);
        if !s.attivo {
            return Err("modalita' reale non attiva: attivala prima di approvare ordini".into());
        }
        let sel: Vec<Proposal> = s.proposte.iter().filter(|p| ids.contains(&p.id)).cloned().collect();
        (s, sel)
    };
    if !ids.is_empty() && selected.is_empty() {
        return Err("proposte non trovate o aggiornate da un ciclo: ricarica la pagina".into());
    }
    let has_buy = selected.iter().any(|p| p.lato == "COMPRA");
    // Verifica FAIL-CLOSED del Daily Loss Circuit Breaker e del capitale gia' investito nell'universo
    let mut current_invested_univ = 0.0f64;
    let mut remaining_cash = f64::INFINITY;
    let rep_opt = crate::bot::read_report(cfg);
    let universe = rep_opt.as_ref().map(|r| effective_universe(cfg, r)).unwrap_or_default();
    let daily_breaker_err = if has_buy || s_snap.broker.starts_with("alpaca") {
        let today_s = chrono::Local::now().format("%Y-%m-%d").to_string();
        match broker::with_account_scope(&acct_id, || broker::account(&s_snap.broker)) {
            Ok(acct) => {
                if s_snap.broker.starts_with("alpaca") && (acct.status != "ACTIVE" || acct.status.contains("BLOCCATO")) {
                    return Err(format!("conto Alpaca non abilitato al trading (stato: {})", acct.status));
                }
                if s_snap.auto_limiti {
                    let _ = sync_auto_limits(cfg, &acct_id, acct.equity);
                }
                remaining_cash = acct.cash.max(0.0);
                current_invested_univ = acct
                    .holdings
                    .iter()
                    .filter(|h| universe.is_empty() || universe.contains(&h.symbol))
                    .map(|h| h.value.max(0.0))
                    .sum();
                let start_eq = match &s_snap.day_start_equity {
                    Some((d, eq)) if d == &today_s && *eq > 0.0 => *eq,
                    _ => {
                        let _ = with_state_mut_for(cfg, &acct_id, |st| {
                            st.day_start_equity = Some((today_s.clone(), acct.equity));
                            Ok(())
                        });
                        acct.equity
                    }
                };
                if has_buy && s_snap.max_daily_loss_pct > 0.0 {
                    check_daily_loss_breaker(acct.equity, start_eq, s_snap.max_daily_loss_pct).err()
                } else {
                    None
                }
            }
            Err(e) if has_buy && (s_snap.max_daily_loss_pct > 0.0 || s_snap.budget > 0.0) => {
                Some(format!("Controllo live (fail-closed): impossibile verificare equity/budget ({e})"))
            }
            Err(_) => None,
        }
    } else {
        None
    };

    let bv_prices = if broker::is_crypto_exchange(&s_snap.broker) && s_snap.max_price_dev_pct > 0.0 {
        broker::prices_for(&s_snap.broker).unwrap_or_default()
    } else {
        Default::default()
    };
    let mut done = Vec::new();
    let mut spent_buy = 0.0f64;
    let mut sold_any = false;
    let mut refreshed_after_sell = false;
    for p in selected {
        if p.lato != "COMPRA" && p.lato != "VENDI" {
            let _ = with_state_mut_for(cfg, &acct_id, |st| {
                st.proposte.retain(|x| x.id != p.id);
                Ok(())
            });
            continue;
        }
        let buy = p.lato == "COMPRA";
        if buy && sold_any && !refreshed_after_sell {
            refreshed_after_sell = true;
            std::thread::sleep(std::time::Duration::from_millis(if broker::is_crypto_exchange(&s_snap.broker) { 1500 } else { 1000 }));
            if let Ok(acct) = broker::with_account_scope(&acct_id, || broker::account(&s_snap.broker)) {
                remaining_cash = acct.cash.max(0.0);
                current_invested_univ = acct
                    .holdings
                    .iter()
                    .filter(|h| universe.is_empty() || universe.contains(&h.symbol))
                    .map(|h| h.value.max(0.0))
                    .sum();
                spent_buy = 0.0;
            }
        }
        let mut order_amount = p.importo;
        if buy && remaining_cash.is_finite() && order_amount > remaining_cash * 0.995 {
            let min_req = broker::min_order_amount(&s_snap.broker);
            let adj = (remaining_cash * 0.995).floor();
            if adj >= min_req {
                order_amount = adj;
            }
        }
        let now_t = now();
        let (st_now, refuse) = {
            let _guard = LIVE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
            let mut st = load_for_unlocked(cfg, &acct_id);
            let claimed = if st.proposte.iter().any(|x| x.id == p.id) {
                true
            } else {
                false
            };
            let why = if !claimed {
                Some("proposta gia' gestita o rimossa da un altro processo".into())
            } else if kill_gen_snapshot(&key) != init_kill || !st.attivo || !crate::gui_api::is_real() {
                Some("interrotto dal KILL-SWITCH o modalita' reale disattivata".into())
            } else if p.creata > 0 && now_t - p.creata > PROPOSAL_TTL_SEC {
                Some(format!("proposta scaduta (> {} min): rigenera le proposte prima di approvare", PROPOSAL_TTL_SEC / 60))
            } else if buy && daily_breaker_err.is_some() {
                daily_breaker_err.clone()
            } else if st.budget > 0.0 && buy && current_invested_univ + spent_buy + order_amount > st.budget + 1e-6 {
                Some(format!("esposizione cumulativa ({:.2}) oltre il budget ({:.2})", current_invested_univ + spent_buy + order_amount, st.budget))
            } else if buy && st.max_ordine > 0.0 && order_amount > st.max_ordine {
                Some(format!("importo oltre il massimo per ordine ({:.2})", st.max_ordine))
            } else if buy && st.max_ordini_giorno > 0 && sent_today(&st.storico, &[]) >= st.max_ordini_giorno as usize {
                Some(format!("raggiunto il limite di {} ordini al giorno", st.max_ordini_giorno))
            } else if is_duplicate_recent(&st.storico, &[], &st.broker, &p.lato, &p.titolo, now_t, st.duplicate_window_sec) {
                Some(format!("ordine duplicato bloccato (gia' inviato negli ultimi {}s)", st.duplicate_window_sec))
            } else {
                // Claim atomico prima della chiamata di rete: nessun altro thread puo' inviare lo stesso ordine
                st.proposte.retain(|x| x.id != p.id);
                let _ = save_for_unlocked(cfg, &acct_id, &st);
                None
            };
            (st, why)
        };
        let rec = if let Some(why) = refuse {
            Record { t: now(), broker: st_now.broker.clone(), lato: p.lato.clone(), titolo: p.titolo.clone(), importo: order_amount, quantita: p.quantita, esito: "RIFIUTATO".into(), dettaglio: why }
        } else {
            // Verifica Fat-Finger live al momento dell'esecuzione (FUORI da LIVE_LOCK)
            let ff_err = if st_now.max_price_dev_pct > 0.0 && p.prezzo > 0.0 {
                let limit_dev = if !buy { (st_now.max_price_dev_pct * 3.0).max(0.35) } else { st_now.max_price_dev_pct };
                match live_price_for(&st_now.broker, &p.titolo, &bv_prices).filter(|px| px.is_finite() && *px > 0.0) {
                    Some(live_px) => check_price_deviation(live_px, p.prezzo, limit_dev).err(),
                    None if buy && broker::is_crypto_exchange(&st_now.broker) => {
                        Some("prezzo live del broker non disponibile al momento dell'esecuzione (fail-closed)".into())
                    }
                    None => None,
                }
            } else {
                None
            };
            if let Some(why) = ff_err {
                Record { t: now(), broker: st_now.broker.clone(), lato: p.lato.clone(), titolo: p.titolo.clone(), importo: order_amount, quantita: p.quantita, esito: "RIFIUTATO".into(), dettaglio: format!("Fat-Finger all'esecuzione: {why}") }
            } else {
                let limit_px = broker::collar_limit_price(p.prezzo, buy, st_now.limit_collar_bps);
                let r = broker::with_account_scope(&acct_id, || {
                    if !buy && p.peso_obiettivo <= 0.0 && limit_px.is_none() && matches!(st_now.broker.as_str(), "alpaca_paper" | "alpaca_live") {
                        broker::close_position(&st_now.broker, &p.titolo)
                            .or_else(|_| broker::place(&st_now.broker, &p.titolo, buy, order_amount, p.quantita, limit_px))
                    } else {
                        broker::place(&st_now.broker, &p.titolo, buy, order_amount, p.quantita, limit_px)
                    }
                });
                let mode_note = limit_px.map(|lp| format!(" [LMT {lp:.2}]")).unwrap_or_default();
                let (esito, dettaglio) = match r {
                    Ok(v) => {
                        if buy {
                            spent_buy += order_amount;
                            if remaining_cash.is_finite() {
                                remaining_cash = (remaining_cash - order_amount).max(0.0);
                            }
                        } else {
                            sold_any = true;
                            current_invested_univ = (current_invested_univ - order_amount).max(0.0);
                        }
                        let oid = v["id"].as_str().or_else(|| v["orderId"].as_str()).map(|id| format!(" · id:{id}")).unwrap_or_default();
                        (
                            "INVIATO".to_string(),
                            format!("{}{}{}", v["status"].as_str().map(|x| format!("stato: {x}")).unwrap_or_else(|| "accettato dal broker".into()), mode_note, oid),
                        )
                    }
                    Err(e) if e.contains("broker non raggiungibile") => ("INCERTO".to_string(), e),
                    Err(e) => ("ERRORE".to_string(), e),
                };
                Record { t: now(), broker: st_now.broker.clone(), lato: p.lato.clone(), titolo: p.titolo.clone(), importo: order_amount, quantita: p.quantita, esito, dettaglio }
            }
        };
        // Persiste subito ogni singolo esito nello storico
        let _ = with_state_mut_for(cfg, &acct_id, |st| {
            st.proposte.retain(|x| x.id != p.id);
            st.storico.push(rec.clone());
            let n = st.storico.len();
            if n > 5000 {
                st.storico.drain(0..n - 5000);
            }
            Ok(())
        });
        done.push(rec);
    }
    Ok(done)
}

/// Ordini gia' inviati oggi (ora locale), compresi quelli di questo invio.
fn sent_today(storico: &[Record], done: &[Record]) -> usize {
    let today = chrono::Local::now().date_naive();
    let day = |t: i64| chrono::DateTime::from_timestamp(t, 0).map(|d| d.with_timezone(&chrono::Local).date_naive());
    storico.iter().chain(done.iter()).filter(|r| r.esito == "INVIATO" && day(r.t) == Some(today)).count()
}

#[allow(dead_code)]
pub fn reject(cfg: &Path, ids: &[String]) -> Result<(), String> {
    reject_for(cfg, DEFAULT_ACCOUNT_ID, ids)
}

pub fn reject_for(cfg: &Path, account_id: &str, ids: &[String]) -> Result<(), String> {
    let acct_id = normalize_account_id(Some(account_id));
    let _guard = LIVE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let mut s = load_for_unlocked(cfg, &acct_id);
    s.proposte.retain(|p| !ids.contains(&p.id));
    save_for_unlocked(cfg, &acct_id, &s)
}

/// Seleziona gli ID delle proposte eseguibili automaticamente dal bot.
/// - Le vendite (`VENDI`) vengono sempre incluse (anche in shock di mercato).
/// - Gli acquisti (`COMPRA`) vengono esclusi se `radar_tensione >= 75` (SHOCK CRITICO).
/// - `VETO-AI`, `FAT-FINGER`, `CIRCUIT-BREAKER` non vengono mai inclusi.
pub fn select_auto_exec_ids(proposte: &[Proposal], radar_tensione: u64) -> (Vec<String>, usize) {
    let mut ids = Vec::new();
    let mut skipped_buys = 0usize;
    for p in proposte {
        if p.lato == "VENDI" {
            ids.push(p.id.clone());
        } else if p.lato == "COMPRA" {
            if radar_tensione < 75 {
                ids.push(p.id.clone());
            } else {
                skipped_buys += 1;
            }
        }
    }
    (ids, skipped_buys)
}

/// Valida prerequisiti e limiti di sicurezza prima di abilitare l'auto-esecuzione.
pub fn validate_auto_exec_limits(s: &LiveState, real_money: bool, confirmed: bool) -> Result<(), String> {
    if !s.attivo {
        return Err("attiva prima il conto in 'Attivazione del conto'".into());
    }
    if s.broker.is_empty() {
        return Err("nessun broker configurato per questo mercato".into());
    }
    if real_money && !confirmed {
        return Err("conferma esplicita richiesta per abilitare l'auto-esecuzione con soldi veri".into());
    }
    Ok(())
}

/// Kill-switch del conto reale: disattiva subito la modalita' reale, segnala `KILL_SIGNAL` e annulla gli ordini aperti.
#[allow(dead_code)]
pub fn kill(cfg: &Path) -> Result<String, String> {
    kill_for(cfg, DEFAULT_ACCOUNT_ID)
}

pub fn kill_for(cfg: &Path, account_id: &str) -> Result<String, String> {
    let acct_id = normalize_account_id(Some(account_id));
    let key = state_path_for(cfg, &acct_id);
    bump_account_kill(&key);
    let broker_name = with_state_mut_for(cfg, &acct_id, |s| {
        s.attivo = false;
        s.auto_esegui = false;
        s.proposte.clear();
        Ok(s.broker.clone())
    })?;
    let r = if broker_name.is_empty() || !broker::has_keys_for(&broker_name, &acct_id) {
        Ok(())
    } else {
        broker::with_account_scope(&acct_id, || broker::cancel_all(&broker_name))
    };
    let stem = cfg.file_stem().and_then(|x| x.to_str()).unwrap_or("aegis");
    let acct_nome = account_name(cfg, &acct_id);
    crate::notify::send_event(
        crate::notify::EventKind::KillSwitch,
        &format!("{stem}:{acct_id}"),
        &format!("[{acct_nome}] Modalita' reale disattivata e ordini aperti annullati su {broker_name}."),
    );
    r.map(|_| "modalita' reale disattivata e ordini aperti annullati".to_string())
}

#[allow(dead_code)]
pub fn kill_all_accounts(cfg: &Path) -> Vec<(String, Result<String, String>)> {
    let metas = list_accounts(cfg);
    let mut to_cancel: Vec<(String, String, String)> = Vec::new();
    for meta in metas {
        let key = state_path_for(cfg, &meta.id);
        bump_account_kill(&key);
        let Ok(b) = with_state_mut_for(cfg, &meta.id, |s| {
            let had = s.attivo || (!s.broker.is_empty() && broker::has_keys_for(&s.broker, &meta.id));
            s.attivo = false;
            s.auto_esegui = false;
            s.proposte.clear();
            Ok(if had { s.broker.clone() } else { String::new() })
        }) else {
            continue;
        };
        if !b.is_empty() {
            to_cancel.push((meta.id, meta.nome, b));
        }
    }
    std::thread::scope(|sc| {
        let handles: Vec<_> = to_cancel
            .into_iter()
            .map(|(id, nome, broker_name)| {
                sc.spawn(move || {
                    let r = if !broker::has_keys_for(&broker_name, &id) {
                        Ok(())
                    } else {
                        broker::with_account_scope(&id, || broker::cancel_all(&broker_name))
                    };
                    (nome, r.map(|_| "modalita' reale disattivata e ordini aperti annullati".to_string()))
                })
            })
            .collect();
        handles.into_iter().map(|h| h.join().unwrap_or_else(|_| ("account".into(), Err("panic nel kill-switch".into())))).collect()
    })
}

/// Kill-Switch globale su tutti i mercati: prima incrementa `GLOBAL_KILL_GEN` e disattiva tutti gli account
/// su disco istantaneamente (senza attendere HTTP), poi cancella in parallelo gli ordini aperti sui broker.
pub fn kill_all_markets_global(markets: &[String]) -> Vec<(String, String, Result<String, String>)> {
    bump_global_kill();
    let mut to_cancel: Vec<(String, String, String, String)> = Vec::new();
    for m in markets {
        let cfg = Path::new(m);
        for meta in list_accounts(cfg) {
            let key = state_path_for(cfg, &meta.id);
            bump_account_kill(&key);
            if let Ok(b) = with_state_mut_for(cfg, &meta.id, |s| {
                let had = s.attivo || (!s.broker.is_empty() && broker::has_keys_for(&s.broker, &meta.id));
                s.attivo = false;
                s.auto_esegui = false;
                s.proposte.clear();
                Ok(if had { s.broker.clone() } else { String::new() })
            }) {
                if !b.is_empty() {
                    to_cancel.push((m.clone(), meta.id, meta.nome, b));
                }
            }
        }
    }
    std::thread::scope(|sc| {
        let handles: Vec<_> = to_cancel
            .into_iter()
            .map(|(m, id, nome, broker_name)| {
                sc.spawn(move || {
                    let r = if !broker::has_keys_for(&broker_name, &id) {
                        Ok(())
                    } else {
                        broker::with_account_scope(&id, || broker::cancel_all(&broker_name))
                    };
                    (m, nome, r.map(|_| "modalita' reale disattivata e ordini aperti annullati".to_string()))
                })
            })
            .collect();
        handles.into_iter().map(|h| h.join().unwrap_or_else(|_| ("".into(), "account".into(), Err("panic nel kill-switch".into())))).collect()
    })
}

/// Stato per l'interfaccia (con il conto letto dal broker, se le chiavi ci sono).
#[allow(dead_code)]
pub fn status(cfg: &Path) -> Value {
    status_for(cfg, None)
}

pub fn status_for(cfg: &Path, account_id: Option<&str>) -> Value {
    let accounts_meta = list_accounts(cfg);
    let acct_id = resolve_account_id(cfg, account_id, false).unwrap_or_else(|_| DEFAULT_ACCOUNT_ID.to_string());
    let acct_nome = accounts_meta
        .iter()
        .find(|a| a.id == acct_id)
        .map(|a| a.nome.clone())
        .unwrap_or_else(|| "Principale".to_string());
    let mut s = load_for(cfg, &acct_id);
    let allowed = broker::brokers_for(&cfg.to_string_lossy());
    let brokers: Vec<Value> = allowed
        .iter()
        .filter_map(|id| broker::info(id))
        .map(|b| json!({ "id": b.id, "nome": b.name, "soldiVeri": b.real_money, "valuta": b.currency, "haChiavi": broker::has_keys_for(b.id, &acct_id) }))
        .collect();
    let accounts_json: Vec<Value> = accounts_meta
        .iter()
        .map(|m| {
            let st = load_for(cfg, &m.id);
            let binfo = broker::info(&st.broker);
            let ha_chiavi = !st.broker.is_empty() && broker::has_keys_for(&st.broker, &m.id);
            json!({
                "id": m.id,
                "nome": m.nome,
                "broker": st.broker,
                "brokerNome": binfo.map(|b| b.name).unwrap_or(st.broker.as_str()),
                "attivo": st.attivo,
                "autoEsegui": st.auto_esegui,
                "soldiVeri": binfo.map(|b| b.real_money).unwrap_or(false),
                "haChiavi": ha_chiavi,
                "proposte": st.proposte.len(),
            })
        })
        .collect();
    let mut recon: Value = Value::Null;
    let account = if !s.broker.is_empty() && broker::has_keys_for(&s.broker, &acct_id) {
        match broker::with_account_scope(&acct_id, || broker::account(&s.broker)) {
            Ok(a) => {
                if s.auto_limiti {
                    if let Some((b, mo, md)) = sync_auto_limits(cfg, &acct_id, a.equity) {
                        s.budget = b;
                        s.max_ordine = mo;
                        s.max_ordini_giorno = md;
                    }
                }
                if let Some(rep) = crate::bot::read_report(cfg) {
                    let universe: Vec<String> = rep["universo"].as_array().map(|v| v.iter().filter_map(|x| x.as_str().map(String::from)).collect()).unwrap_or_default();
                    let goals: Vec<(String, f64, String)> = rep["obiettivi"]
                        .as_array()
                        .into_iter()
                        .flatten()
                        .filter_map(|o| Some((o["titolo"].as_str()?.to_string(), o["peso"].as_f64()?, o["motivo"].as_str().unwrap_or("").to_string())))
                        .collect();
                    recon = serde_json::to_value(reconcile(&goals, &a.holdings, a.cash, s.budget, &universe)).unwrap_or(Value::Null);
                }
                json!({ "ok": true, "valore": a.equity, "liquidita": a.cash, "valuta": a.currency, "mercatoAperto": a.market_open, "stato": a.status,
                    "posizioni": a.holdings.iter().map(|h| json!({ "titolo": h.symbol, "quantita": h.qty, "prezzo": h.price, "valore": h.value })).collect::<Vec<_>>() })
            }
            Err(e) => json!({ "ok": false, "errore": e }),
        }
    } else {
        Value::Null
    };
    let (giorno_festivo, nota_calendario) = market_calendar_status(&cfg.to_string_lossy(), chrono::Local::now().date_naive());
    let tot_acquisti: f64 = s.proposte.iter().filter(|p| p.lato == "COMPRA").map(|p| p.importo).sum();
    let tot_vendite: f64 = s.proposte.iter().filter(|p| p.lato == "VENDI").map(|p| p.importo).sum();
    let st_cfg = crate::config::Settings::load(cfg).unwrap_or_default();
    let comm_stimate: f64 = s
        .proposte
        .iter()
        .filter(|p| p.lato == "COMPRA" || p.lato == "VENDI")
        .map(|p| st_cfg.costs.fee(p.importo))
        .sum();
    json!({
        "accountId": acct_id,
        "accountNome": acct_nome,
        "accounts": accounts_json,
        "broker": s.broker, "brokers": brokers, "attivo": s.attivo, "autoEsegui": s.auto_esegui, "budget": s.budget, "maxOrdine": s.max_ordine, "maxOrdiniGiorno": s.max_ordini_giorno,
        "autoLimiti": s.auto_limiti, "autoBudgetPct": s.auto_budget_pct, "autoMaxOrdinePct": s.auto_max_ordine_pct,
        "duplicateWindowSec": s.duplicate_window_sec, "limitCollarBps": s.limit_collar_bps,
        "maxPriceDevPct": s.max_price_dev_pct, "maxDataAgeDays": s.max_data_age_days,
        "maxDailyLossPct": s.max_daily_loss_pct,
        "propostaTtlSec": PROPOSAL_TTL_SEC,
        "giornoFestivo": giorno_festivo, "notaCalendario": nota_calendario,
        "riepilogoProposte": { "acquisti": tot_acquisti, "vendite": tot_vendite, "commissioniStimate": comm_stimate },
        "modoGenerale": crate::gui_api::mode(), "conto": account, "riconciliazione": recon, "azioniIntere": broker::whole_shares(&s.broker),
        "soldiVeri": broker::info(&s.broker).map(|b| b.real_money).unwrap_or(false),
        "proposte": s.proposte, "storico": s.storico.iter().rev().take(200).cloned().collect::<Vec<_>>(),
        "simulazione": crate::bot::read_report(cfg).is_some(),
    })
}

pub fn market_accounts_overview(cfg: &Path) -> Vec<Value> {
    let metas = list_accounts(cfg);
    std::thread::scope(|sc| {
        let handles: Vec<_> = metas
            .into_iter()
            .map(|m| {
                sc.spawn(move || {
                    let s = load_for(cfg, &m.id);
                    let binfo = broker::info(&s.broker);
                    let ha_chiavi = !s.broker.is_empty() && broker::has_keys_for(&s.broker, &m.id);
                    let conto = if ha_chiavi {
                        match broker::with_account_scope(&m.id, || broker::account(&s.broker)) {
                            Ok(a) => json!({ "ok": true, "valore": a.equity, "liquidita": a.cash, "valuta": a.currency, "stato": a.status }),
                            Err(e) => json!({ "ok": false, "errore": e }),
                        }
                    } else {
                        Value::Null
                    };
                    json!({
                        "id": m.id,
                        "nome": m.nome,
                        "broker": s.broker,
                        "brokerNome": binfo.map(|b| b.name).unwrap_or(s.broker.as_str()),
                        "attivo": s.attivo,
                        "autoEsegui": s.auto_esegui,
                        "soldiVeri": binfo.map(|b| b.real_money).unwrap_or(false),
                        "haChiavi": ha_chiavi,
                        "proposte": s.proposte.len(),
                        "conto": conto,
                    })
                })
            })
            .collect();
        handles.into_iter().filter_map(|h| h.join().ok()).collect()
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::broker::Holding;

    fn h(sym: &str, qty: f64, px: f64) -> Holding {
        Holding { symbol: sym.into(), qty, price: px, value: qty * px }
    }

    #[test]
    fn plan_respects_universe_budget_and_exits() {
        let universe: Vec<String> = ["AAA", "BBB", "CCC"].iter().map(|x| x.to_string()).collect();
        let goals = vec![("AAA".to_string(), 0.5, "x".to_string()), ("BBB".to_string(), 0.3, "y".to_string())];
        // conto: 1000 di liquidita', CCC (uscito dal bot) 10 x 20, ZZZ fuori universo 5 x 100
        let hold = vec![h("CCC", 10.0, 20.0), h("ZZZ", 5.0, 100.0)];
        let px = |s: &str| match s { "AAA" => Some(10.0), "BBB" => Some(50.0), _ => None };
        let p = plan(&goals, &hold, 1000.0, 0.0, &universe, 1.0, &px, 7, false);
        // ZZZ mai toccato
        assert!(!p.iter().any(|o| o.titolo == "ZZZ"));
        // CCC venduto tutto e per primo
        assert_eq!(p[0].titolo, "CCC");
        assert_eq!(p[0].lato, "VENDI");
        assert!((p[0].quantita - 10.0).abs() < 1e-12);
        // capitale gestito = 1000 + 200: AAA 600, BBB 360
        let a = p.iter().find(|o| o.titolo == "AAA").unwrap();
        assert_eq!(a.lato, "COMPRA");
        assert!((a.importo - 600.0).abs() < 1e-9 && (a.quantita - 60.0).abs() < 1e-9);
        let b = p.iter().find(|o| o.titolo == "BBB").unwrap();
        assert!((b.importo - 360.0).abs() < 1e-9);
        // con budget 500 gli acquisti scendono a 250 e 150
        let p2 = plan(&goals, &hold, 1000.0, 500.0, &universe, 1.0, &px, 7, false);
        // azioni intere: 250 / 10 = 25 azioni di AAA, 150 / 50 = 3 di BBB, importi ricalcolati
        let p3 = plan(&goals, &hold, 1000.0, 500.0, &universe, 1.0, &px, 7, true);
        let a3 = p3.iter().find(|o| o.titolo == "AAA").unwrap();
        assert_eq!(a3.quantita, 25.0);
        assert!((a3.importo - 250.0).abs() < 1e-9);
        // 4% di 1000 = 40, meno di un'azione da 50: nessun ordine con azioni intere
        let b3 = plan(&[("BBB".to_string(), 0.04, "z".to_string())], &[], 1000.0, 0.0, &universe, 1.0, &px, 7, true);
        assert!(b3.is_empty());
        assert!((p2.iter().find(|o| o.titolo == "AAA").unwrap().importo - 250.0).abs() < 1e-9);
        assert!(p2.iter().filter(|o| o.lato == "COMPRA").map(|o| o.importo).sum::<f64>() <= 500.0 + 1e-9);
    }

    #[test]
    fn plan_skips_tiny_differences_and_reports_missing_prices() {
        let universe: Vec<String> = ["AAA", "DDD"].iter().map(|x| x.to_string()).collect();
        let goals = vec![("AAA".to_string(), 0.5, "x".to_string()), ("DDD".to_string(), 0.2, "y".to_string())];
        // AAA gia' quasi al peso giusto (495 su 1000): differenza 5 < 1% di 1000 = 10
        let hold = vec![h("AAA", 49.5, 10.0)];
        let px = |s: &str| if s == "AAA" { Some(10.0) } else { None };
        let p = plan(&goals, &hold, 505.0, 0.0, &universe, 1.0, &px, 1, false);
        assert!(!p.iter().any(|o| o.titolo == "AAA"));
        let d = p.iter().find(|o| o.titolo == "DDD").unwrap();
        assert_eq!(d.lato, "NON DISPONIBILE");
    }

    #[test]
    fn reconcile_detects_drift_missing_and_out_of_universe() {
        let universe: Vec<String> = ["AAA", "BBB", "CCC"].iter().map(|x| x.to_string()).collect();
        let goals = vec![("AAA".to_string(), 0.5, "".into()), ("BBB".to_string(), 0.3, "".into())];
        let hold = vec![h("AAA", 50.0, 10.0), h("CCC", 10.0, 20.0), h("ZZZ", 5.0, 100.0)];
        let rep = reconcile(&goals, &hold, 300.0, 0.0, &universe);
        // capitale gestito = 300 + 500 + 200 = 1000
        assert!((rep.capitale_gestito - 1000.0).abs() < 1e-9);
        assert_eq!(rep.voci.iter().find(|v| v.titolo == "AAA").unwrap().stato, "OK");
        assert_eq!(rep.voci.iter().find(|v| v.titolo == "BBB").unwrap().stato, "MANCANTE");
        assert_eq!(rep.voci.iter().find(|v| v.titolo == "CCC").unwrap().stato, "IN_USCITA");
        assert_eq!(rep.voci.iter().find(|v| v.titolo == "ZZZ").unwrap().stato, "FUORI_UNIVERSO");
        assert_eq!(rep.disallineamenti, 2);
    }

    #[test]
    fn duplicate_order_guard_blocks_within_window() {
        let hist = vec![Record { t: 1000, broker: "alpaca_paper".into(), lato: "COMPRA".into(), titolo: "AAPL".into(), importo: 100.0, quantita: 1.0, esito: "INVIATO".into(), dettaglio: "".into() }];
        assert!(is_duplicate_recent(&hist, &[], "alpaca_paper", "COMPRA", "AAPL", 1120, 300));
        assert!(!is_duplicate_recent(&hist, &[], "alpaca_paper", "COMPRA", "AAPL", 1400, 300));
        assert!(!is_duplicate_recent(&hist, &[], "alpaca_paper", "VENDI", "AAPL", 1120, 300));
    }

    #[test]
    fn fat_finger_and_stale_data_guards() {
        let today = chrono::NaiveDate::from_ymd_opt(2026, 12, 5).unwrap();
        assert!(check_data_freshness("2026-12-03", today, 5).is_ok());
        assert!(check_data_freshness("2026-11-20", today, 5).is_err());
        assert!(check_data_freshness("2026-11-20", today, 0).is_ok());

        assert!(check_price_deviation(105.0, 100.0, 0.08).is_ok());
        assert!(check_price_deviation(115.0, 100.0, 0.08).is_err());
        assert!(check_price_deviation(50.0, 100.0, 0.08).is_err());
        assert!(check_price_deviation(150.0, 100.0, 0.0).is_ok());

        let def = LiveState::default();
        assert_eq!(def.duplicate_window_sec, 300);
        assert!((def.max_price_dev_pct - 0.08).abs() < 1e-12);
        assert_eq!(def.max_data_age_days, 5);
    }

    #[test]
    fn calendar_recognizes_holidays_and_crypto_24_7() {
        let ny = chrono::NaiveDate::from_ymd_opt(2026, 1, 1).unwrap();
        let may1 = chrono::NaiveDate::from_ymd_opt(2026, 5, 1).unwrap();
        let jul4_2025 = chrono::NaiveDate::from_ymd_opt(2025, 7, 4).unwrap();
        let sat = chrono::NaiveDate::from_ymd_opt(2026, 12, 5).unwrap();
        assert!(market_calendar_status("aegis_europa.toml", ny).0);
        assert!(market_calendar_status("aegis_europa.toml", may1).0);
        assert!(!market_calendar_status("aegis.toml", may1).0);
        assert!(market_calendar_status("aegis.toml", jul4_2025).0);
        assert!(market_calendar_status("aegis.toml", sat).0);
        assert!(!market_calendar_status("aegis_crypto.toml", sat).0);
        assert!(!market_calendar_status("aegis_crypto.toml", ny).0);
    }

    #[test]
    fn daily_loss_circuit_breaker_triggers_on_drawdown() {
        assert!(check_daily_loss_breaker(9700.0, 10_000.0, 0.05).is_ok());
        assert!(check_daily_loss_breaker(9450.0, 10_000.0, 0.05).is_err());
        assert!(check_daily_loss_breaker(8000.0, 10_000.0, 0.0).is_ok());
    }

    #[test]
    fn ai_veto_blocks_buy_but_allows_sell() {
        let mut props = vec![
            Proposal { id: "1-NVDA".into(), lato: "COMPRA".into(), titolo: "NVDA".into(), importo: 500.0, quantita: 4.0, prezzo: 125.0, peso_obiettivo: 0.5, motivo: "segnale".into(), creata: 100 },
            Proposal { id: "1-AAPL".into(), lato: "VENDI".into(), titolo: "AAPL".into(), importo: 400.0, quantita: 2.0, prezzo: 200.0, peso_obiettivo: 0.0, motivo: "stop".into(), creata: 100 },
        ];
        let vetoes = vec![
            serde_json::json!({ "symbol": "nvda", "bias": "VETO", "veto_buy": true, "thesis": "Indagine antitrust urgente" }),
            serde_json::json!({ "symbol": "AAPL", "bias": "VETO", "veto_buy": true, "thesis": "Non deve mai bloccare le vendite" }),
        ];
        apply_ai_vetoes(&mut props, &vetoes);
        assert_eq!(props[0].lato, "VETO-AI");
        assert!(props[0].motivo.contains("Indagine antitrust urgente"));
        assert_eq!(props[1].lato, "VENDI");
    }

    #[test]
    fn clear_veto_on_proposal_restores_buy_and_preserves_other_guards() {
        let tmp = std::env::temp_dir().join(format!("aegis_test_veto_{}.toml", std::process::id()));
        std::fs::write(&tmp, "capital = 1000.0\n").unwrap();
        let st = LiveState {
            broker: "alpaca_paper".into(),
            proposte: vec![
                Proposal { id: "1".into(), lato: "VETO-AI".into(), titolo: "NVDA".into(), importo: 500.0, quantita: 4.0, prezzo: 125.0, peso_obiettivo: 0.5, motivo: "Veto KAIRA AI: rischio".into(), creata: 100 },
                Proposal { id: "2".into(), lato: "FAT-FINGER".into(), titolo: "AAPL".into(), importo: 500.0, quantita: 2.0, prezzo: 250.0, peso_obiettivo: 0.5, motivo: "Prezzo fuori banda".into(), creata: 100 },
                Proposal { id: "3".into(), lato: "VENDI".into(), titolo: "MSFT".into(), importo: 500.0, quantita: 1.0, prezzo: 500.0, peso_obiettivo: 0.0, motivo: "stop".into(), creata: 100 },
            ],
            ..Default::default()
        };
        save(&tmp, &st).unwrap();
        let changed = clear_veto_on_proposal(&tmp, "nvda", "Falso positivo verificato").unwrap();
        assert!(changed);
        let reloaded = load(&tmp);
        assert_eq!(reloaded.proposte[0].lato, "COMPRA");
        assert!(reloaded.proposte[0].motivo.contains("Override manuale veto AI"));
        assert_eq!(reloaded.proposte[1].lato, "FAT-FINGER");
        assert_eq!(reloaded.proposte[2].lato, "VENDI");

        let pf = preflight(&tmp);
        let checks = pf["controlli"].as_array().unwrap();
        let k_chk = checks.iter().find(|c| c["nome"] == "KAIRA AI Mind").expect("KAIRA AI Mind in preflight");
        assert!(matches!(k_chk["stato"].as_str(), Some("ok") | Some("warn")));

        let _ = std::fs::remove_file(&tmp);
        let _ = std::fs::remove_file(state_path(&tmp));
    }

    #[test]
    fn auto_exec_defaults_off_and_resets_on_kill() {
        let tmp = std::env::temp_dir().join(format!("aegis_test_autokill_{}.toml", std::process::id()));
        std::fs::write(&tmp, "capital = 1000.0\n").unwrap();
        let def = LiveState::default();
        assert!(!def.auto_esegui);

        let st = LiveState { broker: "alpaca_paper".into(), attivo: true, auto_esegui: true, ..Default::default() };
        save(&tmp, &st).unwrap();
        let _ = kill(&tmp);
        let after = load(&tmp);
        assert!(!after.attivo);
        assert!(!after.auto_esegui);

        let _ = std::fs::remove_file(&tmp);
        let _ = std::fs::remove_file(state_path(&tmp));
    }

    #[test]
    fn select_auto_exec_ids_skips_blocked_and_buys_in_shock() {
        let props = vec![
            Proposal { id: "1-SELL".into(), lato: "VENDI".into(), titolo: "ENI.MI".into(), ..Default::default() },
            Proposal { id: "2-BUY".into(), lato: "COMPRA".into(), titolo: "AAPL".into(), ..Default::default() },
            Proposal { id: "3-VETO".into(), lato: "VETO-AI".into(), titolo: "NVDA".into(), ..Default::default() },
            Proposal { id: "4-FF".into(), lato: "FAT-FINGER".into(), titolo: "MSFT".into(), ..Default::default() },
            Proposal { id: "5-CB".into(), lato: "CIRCUIT-BREAKER".into(), titolo: "META".into(), ..Default::default() },
        ];
        let (ids_ok, skip_ok) = select_auto_exec_ids(&props, 30);
        assert_eq!(ids_ok, vec!["1-SELL", "2-BUY"]);
        assert_eq!(skip_ok, 0);

        let (ids_shock, skip_shock) = select_auto_exec_ids(&props, 75);
        assert_eq!(ids_shock, vec!["1-SELL"]);
        assert_eq!(skip_shock, 1);
    }

    #[test]
    fn validate_auto_exec_limits_enforces_guards_on_real_money() {
        let mut s = LiveState { broker: "bitvavo".into(), attivo: false, ..Default::default() };
        assert!(validate_auto_exec_limits(&s, true, true).is_err());

        s.attivo = true;
        // Paper/demo: ammesso anche senza conferma esplicita se attivo
        assert!(validate_auto_exec_limits(&s, false, true).is_ok());

        // Soldi veri: richiede conferma esplicita, ma NON impone tetti artificiali su budget/ordine/ordini al giorno
        assert!(validate_auto_exec_limits(&s, true, false).is_err());
        assert!(validate_auto_exec_limits(&s, true, true).is_ok());

        // Broker mancante: rifiutato
        s.broker.clear();
        assert!(validate_auto_exec_limits(&s, true, true).is_err());
    }

    #[test]
    fn multi_account_lifecycle_and_isolation() {
        let tmp = std::env::temp_dir().join(format!("aegis_test_multi_{}.toml", std::process::id()));
        std::fs::write(&tmp, "capital = 1000.0\n").unwrap();
        let _ = std::fs::remove_file(accounts_index_path(&tmp));
        let _ = std::fs::remove_file(state_path(&tmp));

        // 1. Default legacy presente
        let initial = list_accounts(&tmp);
        assert_eq!(initial.len(), 1);
        assert_eq!(initial[0].id, "default");
        assert_eq!(initial[0].nome, "Principale");

        // 2. Aggiunta secondo account con broker specifico + slug unico anche con nomi uguali
        let a2 = add_account(&tmp, "Conto 100€", "alpaca_paper").unwrap();
        assert_eq!(a2.id, "conto_100");
        assert_eq!(a2.nome, "Conto 100€");
        let a3 = add_account(&tmp, "Conto 100€", "alpaca_live").unwrap();
        assert_eq!(a3.id, "conto_100_2");

        // 3. Isolamento stato, budget e proposte tra account
        with_state_mut_for(&tmp, &a2.id, |st| {
            st.budget = 100.0;
            st.attivo = true;
            st.proposte.push(Proposal { id: "p-nvda".into(), lato: "VETO-AI".into(), titolo: "NVDA".into(), ..Default::default() });
            Ok(())
        }).unwrap();
        with_state_mut_for(&tmp, DEFAULT_ACCOUNT_ID, |st| {
            st.broker = "alpaca_paper".into();
            st.budget = 5000.0;
            Ok(())
        }).unwrap();

        assert!((load_for(&tmp, DEFAULT_ACCOUNT_ID).budget - 5000.0).abs() < 1e-9);
        assert!((load_for(&tmp, &a2.id).budget - 100.0).abs() < 1e-9);
        assert!(load_for(&tmp, DEFAULT_ACCOUNT_ID).proposte.is_empty());
        assert_eq!(load_for(&tmp, &a2.id).proposte.len(), 1);

        // 4. Override veto su tutti gli account sblocca a2
        assert!(clear_veto_on_all_accounts(&tmp, "NVDA", "OK").unwrap());
        assert_eq!(load_for(&tmp, &a2.id).proposte[0].lato, "COMPRA");

        // 5. Rinomina
        let ren = rename_account(&tmp, &a2.id, "Conto Test 100€").unwrap();
        assert_eq!(ren.nome, "Conto Test 100€");

        // 6. Rifiuta eliminazione se attivo
        assert!(delete_account(&tmp, &a2.id).is_err());

        // 7. kill_all_accounts disattiva a2, poi eliminazione riesce e rimuove il file JSON
        let killed = kill_all_accounts(&tmp);
        assert!(!killed.is_empty());
        assert!(!load_for(&tmp, &a2.id).attivo);

        delete_account(&tmp, &a2.id).unwrap();
        assert!(!state_path_for(&tmp, &a2.id).exists());
        delete_account(&tmp, &a3.id).unwrap();
        assert!(!state_path_for(&tmp, &a3.id).exists());

        // 8. Rifiuta eliminazione dell'ultimo account rimasto
        assert!(delete_account(&tmp, DEFAULT_ACCOUNT_ID).is_err());

        let _ = std::fs::remove_file(&tmp);
        let _ = std::fs::remove_file(accounts_index_path(&tmp));
        let _ = std::fs::remove_file(state_path(&tmp));
    }

    #[test]
    fn pre_live_safety_guards_dust_yahoo_kill_isolation_and_strict_resolve() {
        // 1. Dust floor su full_exit evita loop infinito sotto 5 EUR su Bitvavo
        let universe = vec!["BTC-USD".to_string(), "ALGO-USD".to_string()];
        let hold = vec![h("ALGO-USD", 30.0, 0.12)]; // 3.60 EUR < 5.0 EUR
        let px = |_: &str| Some(0.12);
        let p_dust = plan_with_dust(&[], &hold, 50.0, 100.0, &universe, 5.0, 5.0, &px, 1, false);
        assert_eq!(p_dust.len(), 1);
        assert_eq!(p_dust[0].lato, "NON DISPONIBILE");

        // 2. ZEC-USD assente da exchange_prices su Bitvavo NON fa fallback a Yahoo
        let mut ex_px = std::collections::HashMap::new();
        ex_px.insert("BTC-EUR".to_string(), 43000.0);
        assert_eq!(live_price_for("bitvavo", "BTC-USD", &ex_px), Some(43000.0));
        assert_eq!(live_price_for("bitvavo", "ZEC-USD", &ex_px), None);

        // 3. Kill isolation tra account diversi + bump_global_kill
        let p_a = PathBuf::from("reale_test_ka.json");
        let p_b = PathBuf::from("reale_test_kb.json");
        let snap_a = kill_gen_snapshot(&p_a);
        let snap_b = kill_gen_snapshot(&p_b);
        bump_account_kill(&p_a);
        assert_ne!(kill_gen_snapshot(&p_a), snap_a);
        assert_eq!(kill_gen_snapshot(&p_b), snap_b);
        bump_global_kill();
        assert_ne!(kill_gen_snapshot(&p_b), snap_b);

        // 4. resolve_account_id strict rifiuta None se ci sono >1 account
        let tmp = std::env::temp_dir().join(format!("aegis_test_strict_{}.toml", std::process::id()));
        std::fs::write(&tmp, "capital = 1000.0\n").unwrap();
        let _ = std::fs::remove_file(accounts_index_path(&tmp));
        let _ = std::fs::remove_file(state_path(&tmp));
        let _ = add_account(&tmp, "Kaira", "alpaca_live").unwrap();
        assert!(resolve_account_id(&tmp, None, true).is_err());
        assert!(resolve_account_id(&tmp, Some("kaira"), true).is_ok());

        let _ = std::fs::remove_file(&tmp);
        let _ = std::fs::remove_file(accounts_index_path(&tmp));
        let _ = std::fs::remove_file(state_path(&tmp));
        let _ = std::fs::remove_file(state_path_for(&tmp, "kaira"));
    }

    #[test]
    fn auto_limits_scales_proportionally_and_preserves_on_zero_equity() {
        // 1. $53.76 con 100% budget, 0% max ordine (illimitato) -> maxOrd = 0, maxDay = 0
        let (b0, mo0, md0) = compute_auto_limits(53.76, 1.0, 0.0, 1.0, 12).unwrap();
        assert!((b0 - 53.76).abs() < 1e-9);
        assert!((mo0 - 0.0).abs() < 1e-9);
        assert_eq!(md0, 0);

        // 2. $53.76 con 100% budget, 35% max ordine -> maxDay = 0 (nessun tetto artificiale)
        let (b, mo, md) = compute_auto_limits(53.76, 1.0, 0.35, 1.0, 12).unwrap();
        assert!((b - 53.76).abs() < 1e-9);
        assert!((mo - 18.81).abs() < 1e-9);
        assert_eq!(md, 0);

        // 3. Cresce a $500 -> scala proporzionalmente
        let (b2, mo2, md2) = compute_auto_limits(500.0, 1.0, 0.35, 1.0, 12).unwrap();
        assert!((b2 - 500.0).abs() < 1e-9);
        assert!((mo2 - 175.0).abs() < 1e-9);
        assert_eq!(md2, 0);

        // 4. Conto piccolo €10 su Bitvavo (min 5€): maxOrdine non scende sotto il minimo floor (5€)
        let (b3, mo3, md3) = compute_auto_limits(10.0, 1.0, 0.35, 5.0, 6).unwrap();
        assert!((b3 - 10.0).abs() < 1e-9);
        assert!((mo3 - 5.0).abs() < 1e-9);
        assert_eq!(md3, 0);

        // 5. Equity 0 -> None (preserva limiti esistenti su disco)
        assert!(compute_auto_limits(0.0, 1.0, 0.0, 1.0, 12).is_none());

        let tmp = std::env::temp_dir().join(format!("aegis_test_autolim_{}.toml", std::process::id()));
        std::fs::write(&tmp, "capital = 1000.0\n[params]\ntop_n = 12\n").unwrap();
        let _ = std::fs::remove_file(accounts_index_path(&tmp));
        let _ = std::fs::remove_file(state_path(&tmp));
        with_state_mut_for(&tmp, DEFAULT_ACCOUNT_ID, |s| {
            s.broker = "alpaca_live".into();
            s.auto_limiti = true;
            s.auto_max_ordine_pct = 0.0;
            s.budget = 55.0;
            s.max_ordine = 15.0;
            s.max_ordini_giorno = 0;
            Ok(())
        }).unwrap();
        assert!(sync_auto_limits(&tmp, DEFAULT_ACCOUNT_ID, 0.0).is_none());
        assert!((load_for(&tmp, DEFAULT_ACCOUNT_ID).budget - 55.0).abs() < 1e-9);

        assert!(sync_auto_limits(&tmp, DEFAULT_ACCOUNT_ID, 200.0).is_some());
        let after = load_for(&tmp, DEFAULT_ACCOUNT_ID);
        assert!((after.budget - 200.0).abs() < 1e-9);
        assert!((after.max_ordine - 0.0).abs() < 1e-9);
        assert_eq!(after.max_ordini_giorno, 0);

        // Tetto manuale esplicito su max_ordini_giorno viene rispettato e non sovrascritto da sync_auto_limits
        with_state_mut_for(&tmp, DEFAULT_ACCOUNT_ID, |s| {
            s.max_ordini_giorno = 50;
            Ok(())
        }).unwrap();
        assert!(sync_auto_limits(&tmp, DEFAULT_ACCOUNT_ID, 300.0).is_some());
        let after_manual = load_for(&tmp, DEFAULT_ACCOUNT_ID);
        assert!((after_manual.budget - 300.0).abs() < 1e-9);
        assert_eq!(after_manual.max_ordini_giorno, 50);

        let _ = std::fs::remove_file(&tmp);
        let _ = std::fs::remove_file(accounts_index_path(&tmp));
        let _ = std::fs::remove_file(state_path(&tmp));
    }
}

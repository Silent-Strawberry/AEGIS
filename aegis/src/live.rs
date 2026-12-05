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
    pub broker: String,
    /// Modalita' reale attiva (senza, gli ordini non possono essere approvati).
    pub attivo: bool,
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
    pub proposte: Vec<Proposal>,
    pub storico: Vec<Record>,
}

impl Default for LiveState {
    fn default() -> Self {
        Self {
            broker: String::new(),
            attivo: false,
            budget: 0.0,
            max_ordine: 0.0,
            max_ordini_giorno: 0,
            duplicate_window_sec: default_dup_window(),
            limit_collar_bps: 0.0,
            proposte: Vec::new(),
            storico: Vec::new(),
        }
    }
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

/// Verifica anti-duplicato: vero se lo stesso broker + lato + titolo e' gia' stato inviato nella finestra.
pub fn is_duplicate_recent(storico: &[Record], done: &[Record], broker: &str, lato: &str, titolo: &str, now_ts: i64, window_sec: i64) -> bool {
    if window_sec <= 0 {
        return false;
    }
    storico.iter().chain(done.iter()).any(|r| {
        r.esito == "INVIATO"
            && r.broker == broker
            && r.lato == lato
            && r.titolo == titolo
            && (now_ts - r.t).abs() <= window_sec
    })
}

pub fn state_path(cfg: &Path) -> PathBuf {
    let stem = cfg.file_stem().and_then(|x| x.to_str()).unwrap_or("aegis");
    PathBuf::from(format!("reale_{stem}.json"))
}

pub fn load(cfg: &Path) -> LiveState {
    let mut s: LiveState = std::fs::read_to_string(state_path(cfg)).ok().and_then(|t| serde_json::from_str(&t).ok()).unwrap_or_default();
    let allowed = broker::brokers_for(&cfg.to_string_lossy());
    if !allowed.contains(&s.broker.as_str()) {
        s.broker = allowed.first().map(|x| x.to_string()).unwrap_or_default();
        s.attivo = false;
    }
    s
}

pub fn save(cfg: &Path, s: &LiveState) -> Result<(), String> {
    std::fs::write(state_path(cfg), serde_json::to_string_pretty(s).unwrap()).map_err(|e| e.to_string())
}

fn now() -> i64 {
    crate::bot::now_ts()
}

/// Calcolo puro degli ordini (testato): porta i titoli dell'universo verso i pesi obiettivo.
/// - capitale gestito = liquidita' + valore dei titoli dell'universo, al massimo `budget` (se > 0);
/// - i titoli fuori dall'universo non vengono mai toccati;
/// - un titolo dell'universo presente nel conto ma assente dagli obiettivi viene venduto tutto;
/// - differenze sotto `min_order` vengono ignorate; prima le vendite, poi gli acquisti piu' grandi.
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

/// Calcola gli ordini che porterebbero il conto vero sul portafoglio obiettivo del bot e li salva come proposte.
pub fn propose(cfg: &Path) -> Result<LiveState, String> {
    let mut s = load(cfg);
    if s.broker.is_empty() {
        return Err("nessun conto reale disponibile per questo mercato (Europa: nessun broker con API supportato)".into());
    }
    let rep = crate::bot::read_report(cfg).ok_or("avvia prima la simulazione che impara: il conto reale ne copia il portafoglio")?;
    let acct = broker::account(&s.broker)?;
    let universe: Vec<String> = rep["universo"].as_array().map(|a| a.iter().filter_map(|x| x.as_str().map(String::from)).collect()).unwrap_or_default();
    let goals: Vec<(String, f64, String)> = rep["obiettivi"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|o| Some((o["titolo"].as_str()?.to_string(), o["peso"].as_f64()?, o["motivo"].as_str().unwrap_or("").to_string())))
        .collect();
    let prices = if s.broker == "bitvavo" { broker::bitvavo_prices().unwrap_or_default() } else { Default::default() };
    let is_bitvavo = s.broker == "bitvavo";
    let is_ibkr = s.broker == "ibkr";
    let price_of = |sym: &str| -> Option<f64> {
        if is_bitvavo {
            prices.get(&broker::to_broker("bitvavo", sym)).copied()
        } else if is_ibkr {
            // azioni europee: prezzo live convertito in euro (franchi svizzeri, sterline)
            crate::bot::live_in_base(sym, "EUR", &Default::default()).map(|x| x.0)
        } else {
            crate::bot::quote(sym).and_then(|q| q["prezzo"].as_f64())
        }
    };
    // con commissioni minime per ordine (IBKR) gli ordini troppo piccoli non convengono
    let floor = if is_bitvavo { 5.0 } else if is_ibkr { 100.0 } else { 1.0 };
    s.proposte = plan(&goals, &acct.holdings, acct.cash, s.budget, &universe, floor, &price_of, now(), broker::whole_shares(&s.broker));
    save(cfg, &s)?;
    if !s.proposte.is_empty() {
        let stem = cfg.file_stem().and_then(|x| x.to_str()).unwrap_or("aegis");
        crate::notify::send_event(
            crate::notify::EventKind::Proposals,
            stem,
            &format!("{} nuove proposte pronte su {} (in attesa di approvazione manuale).", s.proposte.len(), s.broker),
        );
    }
    Ok(s)
}

/// Invia gli ordini approvati dall'utente. Richiede la modalita' reale attiva.
pub fn approve(cfg: &Path, ids: &[String]) -> Result<Vec<Record>, String> {
    let mut s = load(cfg);
    if !s.attivo {
        return Err("modalita' reale non attiva: attivala prima di approvare ordini".into());
    }
    let mut done = Vec::new();
    let mut keep = Vec::new();
    for p in std::mem::take(&mut s.proposte) {
        if !ids.contains(&p.id) {
            keep.push(p);
            continue;
        }
        if p.lato != "COMPRA" && p.lato != "VENDI" {
            continue;
        }
        let now_t = now();
        let refuse = if s.budget > 0.0 && p.lato == "COMPRA" && p.importo > s.budget {
            Some("importo oltre il budget".to_string())
        } else if s.max_ordine > 0.0 && p.importo > s.max_ordine {
            Some(format!("importo oltre il massimo per ordine ({:.2})", s.max_ordine))
        } else if s.max_ordini_giorno > 0 && sent_today(&s.storico, &done) >= s.max_ordini_giorno as usize {
            Some(format!("raggiunto il limite di {} ordini al giorno", s.max_ordini_giorno))
        } else if is_duplicate_recent(&s.storico, &done, &s.broker, &p.lato, &p.titolo, now_t, s.duplicate_window_sec) {
            Some(format!("ordine duplicato bloccato (gia' inviato negli ultimi {}s)", s.duplicate_window_sec))
        } else {
            None
        };
        if let Some(why) = refuse {
            done.push(Record { t: now(), broker: s.broker.clone(), lato: p.lato, titolo: p.titolo, importo: p.importo, quantita: p.quantita, esito: "RIFIUTATO".into(), dettaglio: why });
            continue;
        }
        let buy = p.lato == "COMPRA";
        let limit_px = broker::collar_limit_price(p.prezzo, buy, s.limit_collar_bps);
        let r = broker::place(&s.broker, &p.titolo, buy, p.importo, p.quantita, limit_px);
        let mode_note = limit_px.map(|lp| format!(" [LMT {lp:.2}]")).unwrap_or_default();
        let (esito, dettaglio) = match r {
            Ok(v) => (
                "INVIATO".to_string(),
                format!("{}{}", v["status"].as_str().map(|x| format!("stato: {x}")).unwrap_or_else(|| "accettato dal broker".into()), mode_note),
            ),
            Err(e) => ("ERRORE".to_string(), e),
        };
        done.push(Record { t: now(), broker: s.broker.clone(), lato: p.lato, titolo: p.titolo, importo: p.importo, quantita: p.quantita, esito, dettaglio });
    }
    s.proposte = keep;
    s.storico.extend(done.iter().cloned());
    let n = s.storico.len();
    if n > 500 {
        s.storico.drain(0..n - 500);
    }
    save(cfg, &s)?;
    Ok(done)
}

/// Ordini gia' inviati oggi (ora locale), compresi quelli di questo invio.
fn sent_today(storico: &[Record], done: &[Record]) -> usize {
    let today = chrono::Local::now().date_naive();
    let day = |t: i64| chrono::DateTime::from_timestamp(t, 0).map(|d| d.with_timezone(&chrono::Local).date_naive());
    storico.iter().chain(done.iter()).filter(|r| r.esito == "INVIATO" && day(r.t) == Some(today)).count()
}

pub fn reject(cfg: &Path, ids: &[String]) -> Result<(), String> {
    let mut s = load(cfg);
    s.proposte.retain(|p| !ids.contains(&p.id));
    save(cfg, &s)
}

/// Kill-switch del conto reale: disattiva la modalita' reale, annulla gli ordini aperti e le proposte.
pub fn kill(cfg: &Path) -> Result<String, String> {
    let mut s = load(cfg);
    s.attivo = false;
    s.proposte.clear();
    let r = if s.broker.is_empty() || !broker::has_keys(&s.broker) { Ok(()) } else { broker::cancel_all(&s.broker) };
    save(cfg, &s)?;
    let stem = cfg.file_stem().and_then(|x| x.to_str()).unwrap_or("aegis");
    crate::notify::send_event(
        crate::notify::EventKind::KillSwitch,
        stem,
        &format!("Modalita' reale disattivata e ordini aperti annullati su {}.", s.broker),
    );
    r.map(|_| "modalita' reale disattivata e ordini aperti annullati".to_string())
}

/// Stato per l'interfaccia (con il conto letto dal broker, se le chiavi ci sono).
pub fn status(cfg: &Path) -> Value {
    let s = load(cfg);
    let allowed = broker::brokers_for(&cfg.to_string_lossy());
    let brokers: Vec<Value> = allowed
        .iter()
        .filter_map(|id| broker::info(id))
        .map(|b| json!({ "id": b.id, "nome": b.name, "soldiVeri": b.real_money, "valuta": b.currency, "haChiavi": broker::has_keys(b.id) }))
        .collect();
    let mut recon: Value = Value::Null;
    let account = if !s.broker.is_empty() && broker::has_keys(&s.broker) {
        match broker::account(&s.broker) {
            Ok(a) => {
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
    json!({
        "broker": s.broker, "brokers": brokers, "attivo": s.attivo, "budget": s.budget, "maxOrdine": s.max_ordine, "maxOrdiniGiorno": s.max_ordini_giorno,
        "duplicateWindowSec": s.duplicate_window_sec, "limitCollarBps": s.limit_collar_bps,
        "modoGenerale": crate::gui_api::mode(), "conto": account, "riconciliazione": recon, "azioniIntere": broker::whole_shares(&s.broker),
        "soldiVeri": broker::info(&s.broker).map(|b| b.real_money).unwrap_or(false),
        "proposte": s.proposte, "storico": s.storico.iter().rev().take(100).cloned().collect::<Vec<_>>(),
        "simulazione": crate::bot::read_report(cfg).is_some(),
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
}

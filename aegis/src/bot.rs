//! Il bot di AEGIS in esecuzione continua (come il bot di aegis-trader), sempre in SIMULAZIONE:
//! a intervalli regolari aggiorna i dati dei mercati gestiti e fa avanzare la simulazione che impara
//! (`aegis simula --continua`), registrando acquisti, vendite e nuovi studi nel registro eventi.
//! Fornisce anche i prezzi live (Yahoo, con cache) per valorizzare le posizioni durante la giornata.
//! Non si collega a nessun broker o exchange: nessun ordine reale.

use serde_json::{json, Value};
use std::collections::{HashMap, VecDeque};
use std::io::Write;
use std::path::Path;
use std::sync::Mutex;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

#[derive(Clone)]
pub struct Event {
    pub time: i64,
    pub kind: String,
    pub market: String,
    pub msg: String,
}

pub struct Bot {
    pub running: bool,
    pub interval_min: u64,
    pub markets: Vec<String>,
    pub last_cycle: Option<i64>,
    pub next_cycle: Option<Instant>,
    pub in_cycle: bool,
    pub run_now: bool,
    pub events: VecDeque<Event>,
}

impl Default for Bot {
    fn default() -> Self {
        let mut b = Bot { running: false, interval_min: 30, markets: vec![], last_cycle: None, next_cycle: None, in_cycle: false, run_now: false, events: VecDeque::new() };
        b.events = load_events();
        b
    }
}

const EVENTS_FILE: &str = "risultati/eventi_bot.jsonl";
const EVENTS_MAX_BYTES: u64 = 512 * 1024;
const EVENTS_KEEP_LINES: usize = 500;

/// Compatta atomicamente il file eventi se supera la soglia, mantenendo gli ultimi `keep` eventi.
pub fn compact_events_file(path: &Path, max_bytes: u64, keep: usize) {
    let Ok(meta) = std::fs::metadata(path) else { return };
    if meta.len() <= max_bytes {
        return;
    }
    let Ok(txt) = std::fs::read_to_string(path) else { return };
    let lines: Vec<&str> = txt.lines().filter(|l| !l.trim().is_empty()).collect();
    let start = lines.len().saturating_sub(keep);
    let mut out = lines[start..].join("\n");
    if !out.is_empty() {
        out.push('\n');
    }
    let tmp = path.with_extension(format!("jsonl.{}.tmp", std::process::id()));
    if std::fs::write(&tmp, out).is_ok() {
        if std::fs::rename(&tmp, path).is_err() {
            let _ = std::fs::remove_file(&tmp);
        }
    }
}

pub fn now_ts() -> i64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs() as i64).unwrap_or(0)
}

fn load_events() -> VecDeque<Event> {
    let txt = std::fs::read_to_string(EVENTS_FILE).unwrap_or_default();
    let mut v: VecDeque<Event> = txt
        .lines()
        .filter_map(|l| serde_json::from_str::<Value>(l).ok())
        .map(|j| Event {
            time: j["t"].as_i64().unwrap_or(0),
            kind: j["k"].as_str().unwrap_or("").to_string(),
            market: j["m"].as_str().unwrap_or("").to_string(),
            msg: j["x"].as_str().unwrap_or("").to_string(),
        })
        .collect();
    while v.len() > 300 {
        v.pop_front();
    }
    v
}

impl Bot {
    pub fn log(&mut self, kind: &str, market: &str, msg: impl Into<String>) {
        let e = Event { time: now_ts(), kind: kind.into(), market: market.into(), msg: msg.into() };
        let _ = std::fs::create_dir_all("risultati");
        if let Ok(mut f) = std::fs::OpenOptions::new().create(true).append(true).open(EVENTS_FILE) {
            let _ = writeln!(f, "{}", json!({ "t": e.time, "k": e.kind, "m": e.market, "x": e.msg }));
        }
        compact_events_file(Path::new(EVENTS_FILE), EVENTS_MAX_BYTES, EVENTS_KEEP_LINES);
        self.events.push_back(e);
        while self.events.len() > 300 {
            self.events.pop_front();
        }
    }

    pub fn to_json(&self) -> Value {
        let next = self.next_cycle.map(|n| n.saturating_duration_since(Instant::now()).as_secs());
        json!({
            "inEsecuzione": self.running, "inCiclo": self.in_cycle, "intervalloMinuti": self.interval_min, "mercati": self.markets,
            "ultimoCiclo": self.last_cycle, "prossimoCicloTraSecondi": if self.running { next } else { None },
            "eventi": self.events.iter().rev().take(300).map(|e| json!({ "t": e.time, "tipo": e.kind, "mercato": e.market, "testo": e.msg })).collect::<Vec<_>>(),
        })
    }
}

/// Differenze tra due report della simulazione: nuove operazioni e nuovi studi, come eventi leggibili.
pub fn diff_events(before: Option<&Value>, after: &Value) -> Vec<(String, String)> {
    let mut out = Vec::new();
    let last_date = before.and_then(|b| b["operazioni"].as_array()).and_then(|a| a.first()).and_then(|o| o["data"].as_str()).unwrap_or("").to_string();
    let seen: std::collections::HashSet<String> = before
        .and_then(|b| b["operazioni"].as_array())
        .map(|a| a.iter().map(|o| format!("{}|{}|{}", o["data"], o["titolo"], o["lato"])).collect())
        .unwrap_or_default();
    let cur = after["valuta"].as_str().unwrap_or("EUR");
    if let Some(ops) = after["operazioni"].as_array() {
        for o in ops.iter().rev() {
            let key = format!("{}|{}|{}", o["data"], o["titolo"], o["lato"]);
            if before.is_some() && (seen.contains(&key) || o["data"].as_str().unwrap_or("") < last_date.as_str()) {
                continue;
            }
            if before.is_none() {
                continue; // primo giro: non riempie il registro con tutto lo storico
            }
            let pnl = o["pnl"].as_f64().map(|p| format!(", risultato {p:+.2} {cur}")).unwrap_or_default();
            out.push((
                if o["lato"] == "ACQUISTO" { "acquisto" } else { "vendita" }.to_string(),
                format!("{} {} {} a {:.4} ({}){}", o["data"].as_str().unwrap_or(""), o["lato"].as_str().unwrap_or(""), o["titolo"].as_str().unwrap_or(""), o["prezzo"].as_f64().unwrap_or(0.0), o["motivo"].as_str().unwrap_or(""), pnl),
            ));
        }
    }
    let (sb, sa) = (before.and_then(|b| b["studi"].as_u64()).unwrap_or(0), after["studi"].as_u64().unwrap_or(0));
    if before.is_some() && sa > sb {
        if let Some(p) = after["periodi"].as_array().and_then(|a| a.last()) {
            let what = p["cambiamenti"].as_array().map(|a| a.iter().filter_map(|s| s.as_str()).collect::<Vec<_>>().join("; ")).unwrap_or_default();
            out.push(("studio".into(), format!("Nuovo studio del mercato (dati fino al {}): {}", p["da"].as_str().unwrap_or(""), what)));
        }
    }
    out
}

// ---------------------------------------------------------------- prezzi live

static QUOTES: Mutex<Option<HashMap<String, (Instant, Value)>>> = Mutex::new(None);

/// Ultimo prezzo di un simbolo Yahoo (cache di 60 secondi): {prezzo, chiusuraPrecedente, ora, valuta}.
pub fn quote(sym: &str) -> Option<Value> {
    {
        let g = QUOTES.lock().unwrap_or_else(|e| e.into_inner());
        if let Some((at, v)) = g.as_ref().and_then(|m| m.get(sym)) {
            if at.elapsed() < Duration::from_secs(60) {
                return Some(v.clone());
            }
        }
    }
    let url = format!("https://query1.finance.yahoo.com/v8/finance/chart/{}?range=1d&interval=5m", sym.replace('^', "%5E"));
    let agent = ureq::AgentBuilder::new().timeout(Duration::from_secs(10)).build();
    let v: Value = agent.get(&url).set("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)").call().ok()?.into_json().ok()?;
    let m = &v["chart"]["result"][0]["meta"];
    let px = m["regularMarketPrice"].as_f64().filter(|x| x.is_finite() && *x > 0.0)?;
    // mercato aperto: ora attuale dentro la seduta regolare indicata da Yahoo
    let reg = &m["currentTradingPeriod"]["regular"];
    let open = match (reg["start"].as_i64(), reg["end"].as_i64()) {
        (Some(a), Some(b)) => Some((a..b).contains(&now_ts())),
        _ => None,
    };
    // barre a 5 minuti dell'ultima seduta (per i grafici LIVE): [ora, chiusura], senza i buchi
    let r0 = &v["chart"]["result"][0];
    let closes = r0["indicators"]["quote"][0]["close"].as_array();
    let serie: Vec<Value> = r0["timestamp"]
        .as_array()
        .into_iter()
        .flatten()
        .enumerate()
        .filter_map(|(i, t)| Some(json!([t.as_i64()?, closes?.get(i)?.as_f64().filter(|c| c.is_finite() && *c > 0.0)?])))
        .collect();
    let q = json!({ "prezzo": px, "chiusuraPrecedente": m["chartPreviousClose"].as_f64().filter(|x| x.is_finite() && *x > 0.0), "ora": m["regularMarketTime"].as_i64(), "valuta": m["currency"].as_str(), "aperto": open, "serie": serie });
    let mut guard = QUOTES.lock().unwrap_or_else(|e| e.into_inner());
    let map = guard.get_or_insert_with(HashMap::new);
    if map.len() >= 500 {
        map.retain(|_, (at, _)| at.elapsed() < Duration::from_secs(60));
        if map.len() >= 500 {
            map.clear();
        }
    }
    map.insert(sym.to_string(), (Instant::now(), q.clone()));
    Some(q)
}

/// Prezzo live di un simbolo convertito nella valuta base del mercato (None se non disponibile).
pub fn live_in_base(sym: &str, base: &str, overrides: &HashMap<String, String>) -> Option<(f64, Option<f64>, Option<i64>)> {
    let q = quote(sym)?;
    let px = q["prezzo"].as_f64().filter(|x| x.is_finite() && *x > 0.0)?;
    let prev = q["chiusuraPrecedente"].as_f64().filter(|x| x.is_finite() && *x > 0.0);
    let ts = q["ora"].as_i64();
    if base.is_empty() {
        return Some((px, prev, ts));
    }
    let (cur, k) = crate::fx::normalize(&crate::fx::currency_of(sym, q["valuta"].as_str().unwrap_or(""), overrides));
    let base = base.to_uppercase();
    let rate = if cur == base { 1.0 } else { quote(&crate::fx::pair_symbol(&base, &cur))?["prezzo"].as_f64()? };
    if !rate.is_finite() || rate <= 0.0 {
        return None;
    }
    let f = k / rate;
    Some((px * f, prev.map(|p| p * f), ts))
}

/// File di report della simulazione (letto senza ricalcolare nulla).
pub fn read_report(cfg: &Path) -> Option<Value> {
    serde_json::from_str(&std::fs::read_to_string(crate::learn::report_path(cfg)).ok()?).ok()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn compact_events_keeps_tail_when_oversized() {
        let dir = std::env::temp_dir().join("aegis_test_events_compact");
        let _ = std::fs::create_dir_all(&dir);
        let p = dir.join("events.jsonl");
        let mut content = String::new();
        for i in 0..20 {
            content.push_str(&format!("{{\"t\":{i},\"k\":\"info\",\"m\":\"\",\"x\":\"msg-{i}\"}}\n"));
        }
        std::fs::write(&p, &content).unwrap();
        compact_events_file(&p, 100, 5);
        let after = std::fs::read_to_string(&p).unwrap();
        let lines: Vec<&str> = after.lines().collect();
        assert_eq!(lines.len(), 5);
        assert!(lines[0].contains("msg-15"));
        assert!(lines[4].contains("msg-19"));
        let _ = std::fs::remove_file(&p);
    }
}

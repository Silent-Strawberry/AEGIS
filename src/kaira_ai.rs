//! Backbone AI Aegis <-> KAIRA (con fallback OpenAI-compatibile per Ollama / LM Studio / vLLM).
//! Invia prompt quantitativi compatti in italiano, legge stream SSE con web_search nativo,
//! sanitizza output degenerati e produce insight strutturati + veti operativi.

use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::io::{BufRead, BufReader};
use std::path::Path;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Mutex, OnceLock};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

const CONFIG_FILE: &str = "kaira_ai.json";
const STATE_FILE: &str = "risultati/kaira_ai_state.json";

const SYSTEM_PROMPT_MARKET: &str = r#"Sei la mente analitica quantitativa di AEGIS (KAIRA AI Mind).
Analizza cambiamenti di mercato, regime macro, posizioni aperte e notizie chiave
(Tech/AI, Energia/Nucleare, Innovazione, Startup/IPO, Crypto e Macro) usando web_search e web_extract
quando disponibili per verificare i fatti piu' recenti in tempo reale.

REGOLE FERREE:
1. Non inventare mai notizie, prezzi o trimestrali: basa le tesi su fonti reali verificate.
2. Segnala subito rischi gravi (frode, diluizione/offering, indagine SEC, taglio guidance, hack, ban export)
   impostando "veto_buy": true sul simbolo interessato.
3. "score" per ogni simbolo deve stare in [-1.0, +1.0] (+0.6/+0.9 catalizzatore forte, 0.0 neutro, -0.5/-0.9 rischio grave).
4. Rispondi ESCLUSIVAMENTE con un singolo oggetto JSON valido conforme allo schema richiesto, senza testo fuori dal JSON.
5. Mantieni il JSON compatto: massimo 4 elementi in "symbol_insights", massimo 4 in "sources", nessuna virgoletta doppia non escapata.

SCHEMA JSON OBBLIGATORIO:
{
  "market_stance": "BULLISH" | "NEUTRAL" | "CAUTIOUS" | "BEARISH",
  "confidence": 0.0,
  "regime_hint": "RISK-ON" | "NEUTRALE" | "RISK-OFF" | "CRISI",
  "executive_briefing": "Sintesi operativa chiara in italiano (max 3 frasi) su cosa sta muovendo i mercati ora.",
  "macro_catalysts": ["catalizzatore 1", "catalizzatore 2"],
  "risk_warnings": ["rischio 1", "rischio 2"],
  "symbol_insights": [
    {
      "symbol": "TICKER",
      "bias": "BULLISH" | "NEUTRAL" | "BEARISH" | "VETO",
      "score": 0.0,
      "thesis": "Spiegazione sintetica in italiano basata su dati e ricerca web.",
      "catalysts": ["tag1", "tag2"],
      "veto_buy": false
    }
  ],
  "sources": [{"title": "Titolo fonte", "url": "https://..."}]
}"#;

const SYSTEM_PROMPT_POSTMORTEM: &str = r#"Sei il revisore quantitativo senior di AEGIS (KAIRA AI Mind — Diagnosi Post-Mortem).
Analizza il riepilogo di una simulazione o di un backtest AEGIS (metriche, confronto con benchmark, periodi o attribuzione P&L) ed evidenzia punti di forza, punti deboli, vulnerabilita' per regime e azioni concrete di miglioramento.

REGOLE FERREE:
1. Basati esclusivamente sui numeri forniti (e su eventuali ricerche web solo per contesto macro se abilitato). Non inventare statistiche.
2. Rispondi ESCLUSIVAMENTE con un singolo oggetto JSON valido conforme allo schema richiesto, senza testo fuori dal JSON.
3. Mantieni le liste compatte (max 4 elementi per lista, frasi chiare in italiano).

SCHEMA JSON OBBLIGATORIO:
{
  "verdict": "SOLIDO" | "DISCRETO" | "FRAGILE" | "CRITICO",
  "confidence": 0.0,
  "executive_briefing": "Sintesi chiara in italiano (max 3 frasi) sulla qualita' risk-adjusted e sulla robustezza fuori campione.",
  "strengths": ["punto di forza 1", "punto di forza 2"],
  "weaknesses": ["punto debole 1", "punto debole 2"],
  "regime_observations": ["osservazione per regime 1"],
  "action_items": ["azione pratica 1", "azione pratica 2"],
  "risk_warnings": ["rischio 1"]
}"#;

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(default)]
pub struct KairaConfig {
    pub enabled: bool,
    pub base_url: String,
    pub engine_fallback_url: String,
    pub api_key: String,
    pub model: String,
    pub web_search: bool,
    pub effort: f64,
    pub max_tokens: u32,
    pub temperature: Option<f64>,
    pub max_tool_rounds: u32,
    pub max_calls_per_turn: u32,
    pub timeout_seconds: u64,
    pub auto_in_bot_cycle: bool,
    pub min_interval_seconds: u64,
    pub event_cooldown_seconds: u64,
    pub insight_ttl_seconds: u64,
    pub cluster_nodes: Vec<String>,
    pub default_memory_id: String,
    pub default_memory_part: String,
}

impl Default for KairaConfig {
    fn default() -> Self {
        Self {
            enabled: true,
            base_url: "http://127.0.0.1:8765".into(),
            engine_fallback_url: "http://127.0.0.1:8766".into(),
            api_key: String::new(),
            model: String::new(),
            web_search: true,
            effort: 30.0,
            max_tokens: 4096,
            temperature: None,
            max_tool_rounds: 2,
            max_calls_per_turn: 2,
            timeout_seconds: 120,
            auto_in_bot_cycle: true,
            min_interval_seconds: 900,
            event_cooldown_seconds: 300,
            insight_ttl_seconds: 3600,
            cluster_nodes: Vec::new(),
            default_memory_id: String::new(),
            default_memory_part: String::new(),
        }
    }
}

fn sanitize_cluster_nodes(nodes: Vec<String>) -> Vec<String> {
    let mut out = Vec::new();
    for raw in nodes {
        let s: String = raw
            .trim()
            .chars()
            .filter(|c| c.is_ascii_alphanumeric() || matches!(c, '.' | '_' | '-' | ':'))
            .take(64)
            .collect();
        if !s.is_empty() && !out.contains(&s) {
            out.push(s);
            if out.len() >= 8 {
                break;
            }
        }
    }
    out
}

impl KairaConfig {
    pub fn sanitize(mut self) -> Self {
        self.base_url = self.base_url.trim().trim_end_matches('/').to_string();
        if self.base_url.is_empty() {
            self.base_url = "http://127.0.0.1:8765".into();
        }
        self.engine_fallback_url = self.engine_fallback_url.trim().trim_end_matches('/').to_string();
        if self.engine_fallback_url.is_empty() {
            self.engine_fallback_url = "http://127.0.0.1:8766".into();
        }
        self.api_key = self.api_key.trim().to_string();
        self.model = self.model.trim().to_string();
        self.effort = if self.effort.is_finite() { self.effort.clamp(10.0, 100.0) } else { 30.0 };
        self.max_tokens = self.max_tokens.clamp(256, 16384);
        self.temperature = self.temperature.filter(|t| t.is_finite()).map(|t| t.clamp(0.0, 1.2));
        self.max_tool_rounds = self.max_tool_rounds.clamp(1, 10);
        self.max_calls_per_turn = self.max_calls_per_turn.clamp(1, 8);
        self.timeout_seconds = self.timeout_seconds.clamp(10, 600);
        self.min_interval_seconds = self.min_interval_seconds.clamp(60, 86400);
        self.event_cooldown_seconds = self.event_cooldown_seconds.clamp(30, 3600);
        self.insight_ttl_seconds = self.insight_ttl_seconds.clamp(300, 86400);
        self.cluster_nodes = sanitize_cluster_nodes(self.cluster_nodes);
        self.default_memory_id = self.default_memory_id.trim().chars().take(64).collect();
        self.default_memory_part = self.default_memory_part.trim().chars().take(64).collect();
        self
    }
}

static CFG_LOCK: Mutex<()> = Mutex::new(());
static RUNNING: AtomicBool = AtomicBool::new(false);
static CANCEL_REQUESTED: AtomicBool = AtomicBool::new(false);
static REQ_SEQ: AtomicU64 = AtomicU64::new(1);
static STATE: OnceLock<Mutex<MindState>> = OnceLock::new();
static PROGRESS: OnceLock<Mutex<LiveProgress>> = OnceLock::new();

pub(crate) fn market_key(market_file: &str) -> String {
    let base = Path::new(market_file.trim())
        .file_name()
        .and_then(|x| x.to_str())
        .unwrap_or(market_file.trim())
        .to_ascii_lowercase();
    if base.is_empty() { "default".into() } else { base }
}

pub(crate) fn sanitize_id_part(raw: &str) -> String {
    let s: String = raw
        .chars()
        .map(|c| if c.is_ascii_alphanumeric() || c == '-' || c == '_' { c } else { '_' })
        .take(32)
        .collect();
    let trimmed = s.trim_matches('_');
    if trimmed.is_empty() { "market".into() } else { trimmed.to_string() }
}

pub(crate) fn next_request_id() -> String {
    let seq = REQ_SEQ.fetch_add(1, Ordering::Relaxed);
    format!("aegis-{}-{seq}", now_epoch())
}

#[derive(Clone, Debug, Default, Serialize)]
pub struct LiveProgress {
    pub active: bool,
    pub request_id: Option<String>,
    pub market: Option<String>,
    pub symbol: Option<String>,
    pub phase: String,
    pub current_query: Option<String>,
    pub web_queries: Vec<String>,
    pub chars_received: usize,
    pub tok_s: Option<f64>,
    pub node_name: Option<String>,
    pub node_local: Option<bool>,
    pub started_epoch: i64,
    pub elapsed_s: f64,
}

fn live_progress() -> &'static Mutex<LiveProgress> {
    PROGRESS.get_or_init(|| Mutex::new(LiveProgress { phase: "idle".into(), ..Default::default() }))
}

fn start_progress(req_id: &str, market: &str, symbol: Option<&str>) {
    CANCEL_REQUESTED.store(false, Ordering::SeqCst);
    let mut p = live_progress().lock().unwrap_or_else(|e| e.into_inner());
    *p = LiveProgress {
        active: true,
        request_id: Some(req_id.to_string()),
        market: Some(market.to_string()),
        symbol: symbol.map(str::trim).filter(|s| !s.is_empty()).map(|s| s.to_uppercase()),
        phase: "connecting".into(),
        current_query: None,
        web_queries: Vec::new(),
        chars_received: 0,
        tok_s: None,
        node_name: None,
        node_local: None,
        started_epoch: now_epoch(),
        elapsed_s: 0.0,
    };
}

pub fn progress_json() -> Value {
    let mut p = live_progress().lock().unwrap_or_else(|e| e.into_inner()).clone();
    if p.active && p.started_epoch > 0 {
        p.elapsed_s = (now_epoch() - p.started_epoch).max(0) as f64;
    }
    serde_json::to_value(p).unwrap_or_else(|_| json!({ "active": false, "phase": "idle" }))
}

pub fn cancel_active() -> Value {
    let was_running = RUNNING.load(Ordering::SeqCst);
    if was_running {
        CANCEL_REQUESTED.store(true, Ordering::SeqCst);
    }
    let req_id = {
        let mut p = live_progress().lock().unwrap_or_else(|e| e.into_inner());
        if p.active {
            p.phase = "cancelling".into();
        }
        p.request_id.clone()
    };
    json!({
        "ok": true,
        "wasRunning": was_running,
        "requestId": req_id,
    })
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(default)]
struct VetoOverride {
    symbol: String,
    insight_epoch: i64,
    overridden_at: i64,
    reason: String,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(default)]
struct MarketMindState {
    latest_insight: Option<Value>,
    history: Vec<Value>,
    last_regime_seen: Option<String>,
    last_run_epoch: i64,
    veto_overrides: HashMap<String, VetoOverride>,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(default)]
pub struct VetoAuditEntry {
    pub id: String,
    pub market: String,
    pub symbol: String,
    pub issued_epoch: i64,
    pub issued_date: String,
    pub price_at_veto: Option<f64>,
    pub thesis: String,
    pub overridden: bool,
    pub override_reason: Option<String>,
    pub ret_5d: Option<f64>,
    pub ret_20d: Option<f64>,
    pub evaluated_at: Option<i64>,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(default)]
struct MindState {
    latest_insight: Option<Value>,
    history: Vec<Value>,
    markets: HashMap<String, MarketMindState>,
    veto_audit: Vec<VetoAuditEntry>,
    last_status: Option<Value>,
    last_error: Option<String>,
    last_regime_seen: Option<String>,
    last_run_epoch: i64,
    consecutive_failures: u32,
    backoff_until_epoch: i64,
}

fn record_failure(st: &mut MindState, err: String) {
    st.consecutive_failures = st.consecutive_failures.saturating_add(1);
    st.last_error = Some(err);
    let shift = st.consecutive_failures.saturating_sub(1).min(4);
    let delay = (60u64 << shift).min(900) as i64;
    st.backoff_until_epoch = now_epoch() + delay;
}

fn migrate_legacy_state(st: &mut MindState) {
    if st.latest_insight.as_ref().is_some_and(|v| !is_valid_insight(v)) {
        st.latest_insight = None;
    }
    st.history.retain(is_valid_insight);
    st.history.truncate(12);
    for m in st.markets.values_mut() {
        if m.latest_insight.as_ref().is_some_and(|v| !is_valid_insight(v)) {
            m.latest_insight = None;
        }
        m.history.retain(is_valid_insight);
        m.history.truncate(12);
    }
    if st.markets.is_empty() {
        if let Some(ins) = st.latest_insight.clone() {
            let key = market_key(ins["mercato"].as_str().unwrap_or("aegis.toml"));
            let entry = st.markets.entry(key).or_default();
            entry.latest_insight = Some(ins);
            entry.history = st.history.clone();
            entry.last_regime_seen = st.last_regime_seen.clone();
            entry.last_run_epoch = st.last_run_epoch;
        }
    }
    st.veto_audit.truncate(100);
}

fn mind_state() -> &'static Mutex<MindState> {
    STATE.get_or_init(|| {
        let mut st: MindState = std::fs::read_to_string(STATE_FILE)
            .ok()
            .and_then(|t| serde_json::from_str(&t).ok())
            .unwrap_or_default();
        migrate_legacy_state(&mut st);
        Mutex::new(st)
    })
}

fn write_atomic_str(path: &Path, content: &str) -> Result<(), String> {
    static SEQ: AtomicU64 = AtomicU64::new(0);
    if let Some(p) = path.parent() {
        if !p.as_os_str().is_empty() {
            let _ = std::fs::create_dir_all(p);
        }
    }
    let seq = SEQ.fetch_add(1, Ordering::Relaxed);
    let tmp = path.with_extension(format!("tmp.{}.{seq}", std::process::id()));
    std::fs::write(&tmp, content).map_err(|e| e.to_string())?;
    std::fs::rename(&tmp, path).map_err(|e| {
        let _ = std::fs::remove_file(&tmp);
        e.to_string()
    })
}

fn now_epoch() -> i64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs() as i64).unwrap_or(0)
}

fn persist_state(st: &MindState) {
    if let Ok(txt) = serde_json::to_string_pretty(&json!({
        "latest_insight": st.latest_insight,
        "history": st.history.iter().take(12).collect::<Vec<_>>(),
        "markets": st.markets,
        "veto_audit": st.veto_audit.iter().take(100).collect::<Vec<_>>(),
        "last_regime_seen": st.last_regime_seen,
        "last_run_epoch": st.last_run_epoch,
    })) {
        let _ = write_atomic_str(Path::new(STATE_FILE), &txt);
    }
}

/// Consente HTTPS pubblico oppure HTTP solo verso localhost, loopback o LAN/Tailscale privati.
pub fn is_safe_ai_url(url: &str) -> bool {
    let u = url.trim().to_ascii_lowercase();
    if let Some(rest) = u.strip_prefix("https://") {
        return !rest.is_empty() && !rest.starts_with('/');
    }
    let Some(rest) = u.strip_prefix("http://") else {
        return false;
    };
    let host_port = rest.split('/').next().unwrap_or("");
    let host = if let Some(h) = host_port.strip_prefix('[') {
        match h.split_once(']') {
            Some((ip6, tail)) if tail.is_empty() || tail.starts_with(':') => ip6,
            _ => return false,
        }
    } else {
        host_port.split(':').next().unwrap_or("")
    };
    matches!(host, "127.0.0.1" | "localhost" | "::1")
        || host.starts_with("192.168.")
        || host.starts_with("10.")
        || host.starts_with("100.")
}

pub fn load_config() -> KairaConfig {
    let mut cfg: KairaConfig = std::fs::read_to_string(CONFIG_FILE)
        .ok()
        .and_then(|t| serde_json::from_str(&t).ok())
        .unwrap_or_default();
    if let Ok(u) = std::env::var("AEGIS_KAIRA_URL") {
        if !u.trim().is_empty() {
            cfg.base_url = u;
        }
    }
    if let Ok(en) = std::env::var("AEGIS_KAIRA_ENABLED") {
        let v = en.trim().to_ascii_lowercase();
        if !v.is_empty() {
            cfg.enabled = matches!(v.as_str(), "1" | "true" | "yes" | "on");
        }
    }
    if let Ok(ws) = std::env::var("AEGIS_KAIRA_WEB_SEARCH") {
        let v = ws.trim().to_ascii_lowercase();
        if !v.is_empty() {
            cfg.web_search = matches!(v.as_str(), "1" | "true" | "yes" | "on");
        }
    }
    cfg.sanitize()
}

pub fn config_public_json(cfg: &KairaConfig) -> Value {
    json!({
        "enabled": cfg.enabled,
        "baseUrl": cfg.base_url,
        "engineFallbackUrl": cfg.engine_fallback_url,
        "hasApiKey": !cfg.api_key.is_empty(),
        "model": cfg.model,
        "webSearch": cfg.web_search,
        "effort": cfg.effort,
        "maxTokens": cfg.max_tokens,
        "temperature": cfg.temperature,
        "maxToolRounds": cfg.max_tool_rounds,
        "maxCallsPerTurn": cfg.max_calls_per_turn,
        "timeoutSeconds": cfg.timeout_seconds,
        "autoInBotCycle": cfg.auto_in_bot_cycle,
        "minIntervalSeconds": cfg.min_interval_seconds,
        "eventCooldownSeconds": cfg.event_cooldown_seconds,
        "insightTtlSeconds": cfg.insight_ttl_seconds,
        "clusterNodes": cfg.cluster_nodes,
        "defaultMemoryId": cfg.default_memory_id,
        "defaultMemoryPart": cfg.default_memory_part,
    })
}

pub fn save_config(v: &Value) -> Result<Value, String> {
    let _g = CFG_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let mut cfg = load_config();
    if let Some(b) = v["enabled"].as_bool() {
        cfg.enabled = b;
    }
    if let Some(u) = v["baseUrl"].as_str() {
        if !is_safe_ai_url(u) {
            return Err("URL KAIRA non valido: usa http://127.0.0.1:..., localhost, IP LAN/Tailscale o https://".into());
        }
        cfg.base_url = u.to_string();
    }
    if let Some(u) = v["engineFallbackUrl"].as_str() {
        if !u.trim().is_empty() && !is_safe_ai_url(u) {
            return Err("URL fallback engine non valido".into());
        }
        cfg.engine_fallback_url = u.to_string();
    }
    if let Some(k) = v["apiKey"].as_str() {
        // Stringa vuota solo se esplicitamente chiesto clearApiKey, altrimenti preserva chiave esistente
        if !k.trim().is_empty() {
            cfg.api_key = k.trim().to_string();
        }
    }
    if v["clearApiKey"].as_bool() == Some(true) {
        cfg.api_key.clear();
    }
    if let Some(m) = v["model"].as_str() {
        cfg.model = m.trim().to_string();
    }
    if let Some(b) = v["webSearch"].as_bool() {
        cfg.web_search = b;
    }
    if let Some(x) = v["effort"].as_f64().filter(|x| x.is_finite()) {
        cfg.effort = x;
    }
    if let Some(x) = v["maxTokens"].as_u64() {
        cfg.max_tokens = x as u32;
    }
    if let Some(x) = v["timeoutSeconds"].as_u64() {
        cfg.timeout_seconds = x;
    }
    if let Some(b) = v["autoInBotCycle"].as_bool() {
        cfg.auto_in_bot_cycle = b;
    }
    if let Some(x) = v["minIntervalSeconds"].as_u64() {
        cfg.min_interval_seconds = x;
    }
    if let Some(x) = v["eventCooldownSeconds"].as_u64() {
        cfg.event_cooldown_seconds = x;
    }
    if let Some(x) = v["insightTtlSeconds"].as_u64() {
        cfg.insight_ttl_seconds = x;
    }
    if let Some(arr) = v["clusterNodes"].as_array() {
        cfg.cluster_nodes = arr.iter().filter_map(|x| x.as_str().map(String::from)).collect();
    } else if let Some(s) = v["clusterNodes"].as_str() {
        cfg.cluster_nodes = s.split(|c: char| c == ',' || c == ';' || c.is_whitespace()).map(String::from).collect();
    }
    if let Some(id) = v["defaultMemoryId"].as_str() {
        cfg.default_memory_id = id.trim().to_string();
    }
    if let Some(part) = v["defaultMemoryPart"].as_str() {
        cfg.default_memory_part = part.trim().to_string();
    }
    let cfg = cfg.sanitize();
    let txt = serde_json::to_string_pretty(&cfg).map_err(|e| e.to_string())?;
    write_atomic_str(Path::new(CONFIG_FILE), &txt)?;
    Ok(config_public_json(&cfg))
}

// ---------------------------------------------------------------- sanitizzazione & parsing JSON

pub fn strip_think_tags(raw: &str) -> String {
    let mut out = String::with_capacity(raw.len());
    let mut rest = raw;
    loop {
        let low = rest.to_ascii_lowercase();
        let Some(open) = low.find("<think>") else {
            out.push_str(rest);
            break;
        };
        out.push_str(&rest[..open]);
        let after_open = &low[open + 7..];
        if let Some(close) = after_open.find("</think>") {
            rest = &rest[open + 7 + close + 8..];
        } else {
            break;
        }
    }
    out.trim().to_string()
}

pub fn is_garbled_text(text: &str) -> bool {
    let s = text.trim();
    if s.is_empty() {
        return true;
    }
    if s.contains('\u{FFFD}')
        || s.contains("<parameter=")
        || s.contains("<|im_end|>")
        || s.contains("<|endoftext|>")
    {
        return true;
    }
    // Loop di token identici consecutivi (es. "(E) (E) (E) (E) (E) (E)")
    let mut prev: Option<&str> = None;
    let mut streak = 0usize;
    for tok in s.split_whitespace() {
        if tok.len() <= 12 && prev == Some(tok) {
            streak += 1;
            if streak >= 5 {
                return true;
            }
        } else {
            prev = Some(tok);
            streak = 0;
        }
    }
    // Righe identiche ripetute
    let lines: Vec<&str> = s.lines().map(str::trim).filter(|l| l.len() >= 6).collect();
    if lines.len() >= 6 {
        let mut counts: HashMap<&str, usize> = HashMap::new();
        for l in &lines {
            *counts.entry(l).or_insert(0) += 1;
        }
        let max_cnt = counts.values().copied().max().unwrap_or(0);
        if max_cnt >= 4 && (max_cnt as f64 / lines.len() as f64) >= 0.45 {
            return true;
        }
    }
    false
}

fn loads_lenient_json(candidate: &str) -> Option<Value> {
    if let Ok(v @ Value::Object(_)) = serde_json::from_str::<Value>(candidate) {
        return Some(v);
    }
    // Rimuove trailing commas prima di '}' o ']' fuori stringa
    let mut fixed = String::with_capacity(candidate.len());
    let chars: Vec<char> = candidate.chars().collect();
    let mut in_str = false;
    let mut esc = false;
    let mut i = 0usize;
    while i < chars.len() {
        let ch = chars[i];
        if in_str {
            fixed.push(ch);
            if esc {
                esc = false;
            } else if ch == '\\' {
                esc = true;
            } else if ch == '"' {
                in_str = false;
            }
            i += 1;
            continue;
        }
        if ch == '"' {
            in_str = true;
            fixed.push(ch);
            i += 1;
            continue;
        }
        if ch == ',' {
            let mut j = i + 1;
            while j < chars.len() && chars[j].is_whitespace() {
                j += 1;
            }
            if j < chars.len() && (chars[j] == '}' || chars[j] == ']') {
                i += 1;
                continue;
            }
        }
        fixed.push(ch);
        i += 1;
    }
    serde_json::from_str::<Value>(&fixed).ok().filter(|v| v.is_object())
}

fn extract_json_str_field(text: &str, key: &str) -> Option<String> {
    let needle = format!("\"{key}\"");
    let pos = text.find(&needle)?;
    let after_key = &text[pos + needle.len()..];
    let colon = after_key.find(':')?;
    let after_colon = after_key[colon + 1..].trim_start();
    if !after_colon.starts_with('"') {
        return None;
    }
    let mut out = String::new();
    let mut esc = false;
    for ch in after_colon[1..].chars() {
        if esc {
            match ch {
                'n' => out.push(' '),
                't' => out.push(' '),
                '"' | '\\' | '/' => out.push(ch),
                _ => out.push(ch),
            }
            esc = false;
        } else if ch == '\\' {
            esc = true;
        } else if ch == '"' {
            return Some(out.trim().to_string());
        } else {
            out.push(ch);
        }
    }
    None
}

fn recover_partial_market_json(text: &str) -> Option<Value> {
    if !text.contains("\"executive_briefing\"") {
        return None;
    }
    let briefing = extract_json_str_field(text, "executive_briefing")?;
    if briefing.is_empty() {
        return None;
    }
    let mut obj = serde_json::Map::new();
    obj.insert("executive_briefing".into(), json!(briefing));
    if let Some(ms) = extract_json_str_field(text, "market_stance") {
        obj.insert("market_stance".into(), json!(ms));
    }
    if let Some(rh) = extract_json_str_field(text, "regime_hint") {
        obj.insert("regime_hint".into(), json!(rh));
    }
    if let Some(pos) = text.find("\"confidence\"") {
        let rest = &text[pos + 12..];
        if let Some(cpos) = rest.find(':') {
            let num_str: String = rest[cpos + 1..]
                .trim_start()
                .chars()
                .take_while(|c| c.is_ascii_digit() || *c == '.')
                .collect();
            if let Ok(cf) = num_str.parse::<f64>() {
                obj.insert("confidence".into(), json!(cf));
            }
        }
    }
    Some(Value::Object(obj))
}

pub fn extract_json_object(raw_text: &str) -> Option<Value> {
    if raw_text.trim().is_empty() {
        return None;
    }
    let cleaned = strip_think_tags(raw_text);
    // 1) Controlla blocco ```json ... ``` o ``` ... ```
    if let Some(fstart) = cleaned.find("```") {
        let after = &cleaned[fstart + 3..];
        let body_start = after.find('\n').map(|n| n + 1).unwrap_or(0);
        if let Some(fend) = after[body_start..].find("```") {
            let block = after[body_start..body_start + fend].trim();
            if let Some(v) = loads_lenient_json(block) {
                return Some(v);
            }
        }
    }
    // 2) Scansione bilanciata { ... } string-aware
    let bytes = cleaned.as_bytes();
    let mut search_from = 0usize;
    while let Some(rel) = cleaned[search_from..].find('{') {
        let start = search_from + rel;
        let mut depth = 0i32;
        let mut in_str = false;
        let mut esc = false;
        for idx in start..bytes.len() {
            let b = bytes[idx];
            if in_str {
                if esc {
                    esc = false;
                } else if b == b'\\' {
                    esc = true;
                } else if b == b'"' {
                    in_str = false;
                }
            } else {
                if b == b'"' {
                    in_str = true;
                } else if b == b'{' {
                    depth += 1;
                } else if b == b'}' {
                    depth -= 1;
                    if depth == 0 {
                        if let Some(v) = loads_lenient_json(&cleaned[start..=idx]) {
                            return Some(v);
                        }
                        break;
                    }
                }
            }
        }
        search_from = start + 1;
    }
    recover_partial_market_json(&cleaned)
}

fn is_valid_insight(v: &Value) -> bool {
    let Some(b) = v["executive_briefing"].as_str() else {
        return false;
    };
    let s = b.trim();
    s.len() >= 20 && !is_garbled_text(s)
}

// ---------------------------------------------------------------- client HTTP / SSE

fn http_agent(read_timeout_sec: u64) -> ureq::Agent {
    ureq::AgentBuilder::new()
        .timeout_connect(Duration::from_secs(5))
        .timeout_read(Duration::from_secs(read_timeout_sec))
        .timeout_write(Duration::from_secs(10))
        .build()
}

pub fn probe_status(cfg: &KairaConfig) -> Value {
    let mut status = json!({
        "enabled": cfg.enabled,
        "baseUrl": cfg.base_url,
        "online": false,
        "engineReady": false,
        "engineState": if cfg.enabled { "OFFLINE" } else { "DISABLED" },
        "activeModel": Value::Null,
        "webSearchReady": false,
        "canChat": false,
        "via": Value::Null,
        "checkedAt": now_epoch(),
        "error": Value::Null,
    });
    if !cfg.enabled {
        return status;
    }

    let ag = http_agent(2);
    // 1) Host KAIRA nativo (/api/status)
    match ag.get(&format!("{}/api/status", cfg.base_url)).call() {
        Ok(resp) => {
            if let Ok(data) = resp.into_json::<Value>() {
                let eng = &data["engine"];
                let cluster = &data["cluster"];
                let eng_state = eng["state"]
                    .as_str()
                    .or_else(|| eng["status"].as_str())
                    .unwrap_or("Unknown")
                    .to_string();
                let eng_ready = eng["ready"].as_bool().unwrap_or(false)
                    || eng_state.eq_ignore_ascii_case("ready");
                let can_chat = cluster["can_chat"].as_bool().unwrap_or(false) || eng_ready;
                let mut active_model = eng["model_name"]
                    .as_str()
                    .or_else(|| eng["model"].as_str())
                    .or_else(|| eng["active_model"].as_str())
                    .map(String::from);

                let mut web_ready = false;
                if let Ok(rw) = ag.get(&format!("{}/api/settings/web", cfg.base_url)).call() {
                    if let Ok(wd) = rw.into_json::<Value>() {
                        web_ready = wd["enabled"].as_bool().unwrap_or(false)
                            || wd["ready"].as_bool().unwrap_or(false)
                            || wd["has_key"].as_bool().unwrap_or(false)
                            || wd["configured"].as_bool().unwrap_or(false)
                            || wd["chat_sources"].as_array().is_some_and(|arr| !arr.is_empty())
                            || wd["providers"].as_array().is_some_and(|arr| {
                                arr.iter().any(|p| {
                                    p["enabled"].as_bool().unwrap_or(false)
                                        || p["configured"].as_bool().unwrap_or(false)
                                        || p["ready"].as_bool().unwrap_or(false)
                                })
                            });
                    }
                }
                if active_model.is_none() {
                    if let Ok(rm) = ag.get(&format!("{}/api/models", cfg.base_url)).call() {
                        if let Ok(md) = rm.into_json::<Value>() {
                            active_model = md["active"].as_str().map(String::from);
                        }
                    }
                }
                status["online"] = json!(true);
                status["engineReady"] = json!(eng_ready);
                status["engineState"] = json!(eng_state);
                status["engineKind"] = json!(eng["engine"]);
                status["modelId"] = json!(eng["model_id"]);
                status["ctx"] = json!(eng["ctx"]);
                status["appVersion"] = json!(data["app"]["version"]);
                status["clusterNodes"] = json!(cluster["nodes_total"]);
                status["clusterReadyRemote"] = json!(cluster["ready_remote"]);
                if let Some(nodes) = cluster["nodes"].as_array() {
                    let names: Vec<String> = nodes
                        .iter()
                        .filter_map(|n| n["name"].as_str().or_else(|| n["id"].as_str()).map(String::from))
                        .collect();
                    status["clusterNodeNames"] = json!(names);
                }
                status["activeModel"] = json!(active_model);
                status["webSearchReady"] = json!(web_ready);
                status["canChat"] = json!(can_chat);
                status["via"] = json!("kaira_host");
                return status;
            }
        }
        Err(e) => {
            status["error"] = json!(format!("Host KAIRA ({}) non raggiungibile: {e}", cfg.base_url));
        }
    }

    // 2) Fallback diretto sul motore KAIRA (:8766/health)
    if let Ok(resp) = ag.get(&format!("{}/health", cfg.engine_fallback_url)).call() {
        if resp.status() == 200 {
            status["online"] = json!(true);
            status["engineReady"] = json!(true);
            status["engineState"] = json!("Ready (direct)");
            status["canChat"] = json!(true);
            status["via"] = json!("engine_direct");
            status["error"] = Value::Null;
            return status;
        }
    }

    // 3) Fallback OpenAI-compatibile generico (Ollama, LM Studio, vLLM, ecc. su {base_url}/v1/models)
    let mut req = ag.get(&format!("{}/v1/models", cfg.base_url));
    if !cfg.api_key.is_empty() {
        req = req.set("Authorization", &format!("Bearer {}", cfg.api_key));
    }
    if let Ok(resp) = req.call() {
        if let Ok(v) = resp.into_json::<Value>() {
            let model_name = if !cfg.model.is_empty() {
                Some(cfg.model.clone())
            } else {
                v["data"][0]["id"].as_str().map(String::from)
            };
            status["online"] = json!(true);
            status["engineReady"] = json!(true);
            status["engineState"] = json!("Ready (OpenAI-compat)");
            status["activeModel"] = json!(model_name);
            status["canChat"] = json!(true);
            status["via"] = json!("openai_compat");
            status["error"] = Value::Null;
        }
    }

    status
}

fn fetch_kaira_readonly_list(cfg: &KairaConfig, path: &str, list_key: &str) -> Result<Value, String> {
    if !cfg.enabled {
        return Err("KAIRA AI e' disabilitato nelle impostazioni.".into());
    }
    if !is_safe_ai_url(&cfg.base_url) {
        return Err("URL KAIRA non valido".into());
    }
    let ag = http_agent(3);
    let mut req = ag.get(&format!("{}{path}", cfg.base_url));
    if !cfg.api_key.is_empty() {
        req = req.set("Authorization", &format!("Bearer {}", cfg.api_key));
    }
    let resp = req
        .call()
        .map_err(|e| format!("Impossibile leggere {path} da KAIRA ({}): {e}", cfg.base_url))?;
    let data = resp
        .into_json::<Value>()
        .map_err(|e| format!("Risposta JSON non valida da {path}: {e}"))?;
    let items = if data.is_array() {
        data.clone()
    } else if data[list_key].is_array() {
        data[list_key].clone()
    } else if data["items"].is_array() {
        data["items"].clone()
    } else {
        json!([])
    };
    Ok(json!({ "ok": true, "items": items, "raw": data }))
}

pub fn fetch_memories(cfg: &KairaConfig) -> Result<Value, String> {
    fetch_kaira_readonly_list(cfg, "/api/memories", "memories")
}

pub fn fetch_research(cfg: &KairaConfig) -> Result<Value, String> {
    fetch_kaira_readonly_list(cfg, "/api/research", "sessions")
}

pub struct SseResult {
    pub ok: bool,
    pub cancelled: bool,
    pub error: Option<String>,
    pub text: String,
    pub web_queries: Vec<String>,
    pub sources: Vec<Value>,
    pub meta: Value,
}

#[derive(Clone, Debug, Default)]
pub struct SseProgressTick {
    pub phase: String,
    pub current_query: Option<String>,
    pub web_queries: Vec<String>,
    pub chars_received: usize,
    pub tok_s: Option<f64>,
    pub node_name: Option<String>,
    pub node_local: Option<bool>,
}

#[cfg(test)]
pub fn parse_sse_stream<R: BufRead>(reader: R) -> SseResult {
    parse_sse_stream_with_hooks(reader, None, None, |_| {})
}

pub fn parse_sse_stream_with_hooks<R: BufRead, F: FnMut(&SseProgressTick)>(
    mut reader: R,
    cancel_flag: Option<&AtomicBool>,
    deadline: Option<Instant>,
    mut on_tick: F,
) -> SseResult {
    let mut content = String::new();
    let mut web_queries: Vec<String> = Vec::new();
    let mut sources: Vec<Value> = Vec::new();
    let mut meta = serde_json::Map::new();
    let mut stream_err: Option<String> = None;
    let mut cancelled = false;
    let mut current_query: Option<String> = None;
    let mut phase = "connecting".to_string();
    let mut line = String::new();

    loop {
        if cancel_flag.is_some_and(|f| f.load(Ordering::SeqCst)) {
            cancelled = true;
            if stream_err.is_none() {
                stream_err = Some("Analisi annullata dall'utente.".into());
            }
            break;
        }
        if deadline.is_some_and(|dl| Instant::now() >= dl) {
            if stream_err.is_none() {
                stream_err = Some("Timeout lettura risposta KAIRA.".into());
            }
            break;
        }
        match reader.read_line(&mut line) {
            Ok(0) => break,
            Ok(_) => {}
            Err(e) if matches!(e.kind(), std::io::ErrorKind::TimedOut | std::io::ErrorKind::WouldBlock) => {
                continue;
            }
            Err(e) => {
                if cancel_flag.is_some_and(|f| f.load(Ordering::SeqCst)) {
                    cancelled = true;
                    stream_err = Some("Analisi annullata dall'utente.".into());
                } else if stream_err.is_none() {
                    stream_err = Some(format!("Errore lettura stream SSE: {e}"));
                }
                break;
            }
        }
        let tr = line.trim();
        let data_opt = tr.strip_prefix("data:").map(str::trim).map(str::to_string);
        line.clear();
        let Some(data) = data_opt else {
            continue;
        };
        if data.is_empty() {
            continue;
        }
        if data == "[DONE]" {
            break;
        }
        let Ok(evt) = serde_json::from_str::<Value>(&data) else {
            continue;
        };
        let mut tick_dirty = false;
        if let Some(chunk) = evt["choices"][0]["delta"]["content"].as_str() {
            content.push_str(chunk);
            if phase != "generating" {
                phase = "generating".into();
            }
            tick_dirty = true;
        }
        // Eventi tool / web_search di KAIRA
        let tool_evt = if evt["tool"].is_object() {
            Some(&evt["tool"])
        } else if evt["kaira_tool"].is_object() {
            Some(&evt["kaira_tool"])
        } else {
            None
        };
        if let Some(te) = tool_evt {
            let tname = te["name"].as_str().unwrap_or("");
            let tid = te["id"].as_str().unwrap_or("");
            let tok = te["ok"].as_bool();
            let tphase = te["phase"].as_str().unwrap_or("");
            if tok == Some(false) && matches!(tid, "nokey" | "notools") {
                if let Some(msg) = te["error"].as_str() {
                    meta.insert("web_warning".into(), json!(msg));
                }
            }
            let targs_val = if te["args"].is_object() {
                te["args"].clone()
            } else if te["arguments"].is_object() {
                te["arguments"].clone()
            } else if let Some(s) = te["args"].as_str().or_else(|| te["arguments"].as_str()) {
                serde_json::from_str(s).unwrap_or(Value::Null)
            } else {
                Value::Null
            };
            if matches!(tname, "web_search" | "web_extract") {
                if let Some(q) = targs_val["query"].as_str().or_else(|| targs_val["url"].as_str()).or_else(|| te["url"].as_str()) {
                    let qs: String = q.chars().take(140).collect();
                    if !qs.is_empty() {
                        current_query = Some(qs.clone());
                        phase = "web_search".into();
                        tick_dirty = true;
                        if !web_queries.contains(&qs) {
                            web_queries.push(qs);
                        }
                    }
                }
            }
            if tname == "web_extract" && tphase == "end" && tok == Some(true) {
                if let Some(u) = te["url"].as_str() {
                    if (u.starts_with("http://") || u.starts_with("https://")) && !sources.iter().any(|s| s["url"].as_str() == Some(u)) {
                        let title: String = te["title"].as_str().unwrap_or(u).chars().take(120).collect();
                        sources.push(json!({ "title": title, "url": u }));
                    }
                }
            }
            for arr_k in ["results", "sources"] {
                if let Some(arr) = te[arr_k].as_array() {
                    for src in arr {
                        if let Some(u) = src["url"].as_str() {
                            if u.starts_with("http://") || u.starts_with("https://") {
                                let title: String = src["title"].as_str().unwrap_or(u).chars().take(120).collect();
                                sources.push(json!({ "title": title, "url": u }));
                            }
                        }
                    }
                }
            }
        }
        if let Some(ko) = evt["kaira"].as_object() {
            for (k, v) in ko {
                meta.insert(k.clone(), v.clone());
            }
            tick_dirty = true;
            if ko.get("cancelled").and_then(|v| v.as_bool()) == Some(true) {
                cancelled = true;
                if stream_err.is_none() {
                    stream_err = Some("Richiesta annullata o motore KAIRA fermato durante la risposta.".into());
                }
            }
            if let Some(e) = ko.get("error").and_then(|v| v.as_str()) {
                stream_err = Some(e.to_string());
            }
        }
        if stream_err.is_none() && !evt["error"].is_null() {
            stream_err = evt["error"]["message"]
                .as_str()
                .or_else(|| evt["error"].as_str())
                .map(String::from);
        }
        if tick_dirty {
            on_tick(&SseProgressTick {
                phase: phase.clone(),
                current_query: current_query.clone(),
                web_queries: web_queries.clone(),
                chars_received: content.len(),
                tok_s: meta.get("tok_s").and_then(|v| v.as_f64()),
                node_name: meta.get("node_name").and_then(|v| v.as_str()).map(String::from),
                node_local: meta.get("node_local").and_then(|v| v.as_bool()),
            });
        }
    }

    let text = content.trim().to_string();
    sources.truncate(12);
    SseResult {
        ok: !text.is_empty() && !cancelled,
        cancelled,
        error: stream_err,
        text,
        web_queries,
        sources,
        meta: Value::Object(meta),
    }
}

fn fallback_openai_chat(
    cfg: &KairaConfig,
    url: &str,
    messages: &[Value],
    max_tokens: u32,
) -> Option<SseResult> {
    let ag = http_agent(cfg.timeout_seconds);
    let mut body = json!({
        "messages": messages,
        "max_tokens": max_tokens,
        "stream": false,
    });
    if !cfg.model.is_empty() {
        body["model"] = json!(cfg.model);
    }
    if let Some(t) = cfg.temperature {
        body["temperature"] = json!(t);
    }
    let mut req = ag
        .post(&format!("{url}/v1/chat/completions"))
        .set("Content-Type", "application/json");
    if !cfg.api_key.is_empty() {
        req = req.set("Authorization", &format!("Bearer {}", cfg.api_key));
    }
    let resp = req.send_json(body).ok()?;
    let data = resp.into_json::<Value>().ok()?;
    let text = data["choices"][0]["message"]["content"]
        .as_str()
        .unwrap_or("")
        .trim()
        .to_string();
    if text.is_empty() {
        return None;
    }
    Some(SseResult {
        ok: true,
        cancelled: false,
        error: None,
        text,
        web_queries: Vec::new(),
        sources: Vec::new(),
        meta: json!({ "via": "openai_compat" }),
    })
}

fn update_progress_from_tick(tick: &SseProgressTick) {
    let mut p = live_progress().lock().unwrap_or_else(|e| e.into_inner());
    if !p.active {
        return;
    }
    p.phase = tick.phase.clone();
    if tick.current_query.is_some() {
        p.current_query = tick.current_query.clone();
    }
    p.web_queries = tick.web_queries.clone();
    p.chars_received = tick.chars_received;
    if tick.tok_s.is_some() {
        p.tok_s = tick.tok_s;
    }
    if tick.node_name.is_some() {
        p.node_name = tick.node_name.clone();
    }
    if tick.node_local.is_some() {
        p.node_local = tick.node_local;
    }
    if p.started_epoch > 0 {
        p.elapsed_s = (now_epoch() - p.started_epoch).max(0) as f64;
    }
}

fn chat_sse(
    cfg: &KairaConfig,
    messages: &[Value],
    use_web: bool,
    chat_id: &str,
    req_id: &str,
    memory: Option<(&str, Option<&str>)>,
    chunk_read_timeout_sec: Option<u64>,
) -> SseResult {
    let read_slice = chunk_read_timeout_sec.unwrap_or_else(|| cfg.timeout_seconds.clamp(2, 10));
    let ag = http_agent(read_slice);
    let safe_chat_id = format!("aegis-{}", sanitize_id_part(chat_id));
    let mut payload = json!({
        "messages": messages,
        "effort": cfg.effort,
        "max_tokens": cfg.max_tokens,
        "web": use_web,
        "workspace": false,
        "ws_always_allow": false,
        "subagents": false,
        "rag": false,
        "custom_tools": false,
        "tool_builder": false,
        "prompt_refine": false,
        "hyper_compression": false,
        "background": true,
        "max_tool_rounds": cfg.max_tool_rounds,
        "max_calls_per_turn": cfg.max_calls_per_turn,
        "request_id": req_id,
        "chat_id": safe_chat_id,
    });
    if let Some(t) = cfg.temperature {
        payload["temperature"] = json!(t);
    }
    if !cfg.cluster_nodes.is_empty() {
        payload["cluster_nodes"] = json!(cfg.cluster_nodes);
    }
    let eff_mem_id = memory.map(|m| m.0.trim()).filter(|s| !s.is_empty()).or_else(|| {
        let d = cfg.default_memory_id.trim();
        if d.is_empty() { None } else { Some(d) }
    });
    if let Some(mem_id) = eff_mem_id {
        let part = memory
            .and_then(|m| m.1)
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .or_else(|| {
                let d = cfg.default_memory_part.trim();
                if d.is_empty() { None } else { Some(d) }
            });
        let mut mem_obj = json!({ "id": mem_id });
        if let Some(pt) = part {
            mem_obj["part"] = json!(pt);
        }
        payload["memory"] = mem_obj;
    }

    let mut req = ag
        .post(&format!("{}/api/chat", cfg.base_url))
        .set("Accept", "text/event-stream")
        .set("Content-Type", "application/json");
    if !cfg.api_key.is_empty() {
        req = req.set("Authorization", &format!("Bearer {}", cfg.api_key));
    }
    let deadline = Instant::now() + Duration::from_secs(cfg.timeout_seconds);
    match req.send_json(payload) {
        Ok(resp) => {
            let res = parse_sse_stream_with_hooks(
                BufReader::new(resp.into_reader()),
                Some(&CANCEL_REQUESTED),
                Some(deadline),
                update_progress_from_tick,
            );
            if res.cancelled || !res.text.is_empty() || res.error.is_some() {
                return res;
            }
        }
        Err(ureq::Error::Status(code, _)) if code == 404 || code == 405 => {
            if !CANCEL_REQUESTED.load(Ordering::SeqCst) {
                if let Some(fb) = fallback_openai_chat(cfg, &cfg.base_url, messages, cfg.max_tokens) {
                    return fb;
                }
            }
        }
        Err(_) => {}
    }

    if CANCEL_REQUESTED.load(Ordering::SeqCst) {
        return SseResult {
            ok: false,
            cancelled: true,
            error: Some("Analisi annullata dall'utente.".into()),
            text: String::new(),
            web_queries: Vec::new(),
            sources: Vec::new(),
            meta: json!({}),
        };
    }

    if let Some(fb) = fallback_openai_chat(cfg, &cfg.engine_fallback_url, messages, cfg.max_tokens) {
        return fb;
    }
    if let Some(fb) = fallback_openai_chat(cfg, &cfg.base_url, messages, cfg.max_tokens) {
        return fb;
    }

    SseResult {
        ok: false,
        cancelled: false,
        error: Some(format!("Errore connessione KAIRA ({})", cfg.base_url)),
        text: String::new(),
        web_queries: Vec::new(),
        sources: Vec::new(),
        meta: json!({}),
    }
}

// ---------------------------------------------------------------- orchestratore KairaMind

struct RunGuard;
impl Drop for RunGuard {
    fn drop(&mut self) {
        RUNNING.store(false, Ordering::SeqCst);
        CANCEL_REQUESTED.store(false, Ordering::SeqCst);
        let mut p = live_progress().lock().unwrap_or_else(|e| e.into_inner());
        *p = LiveProgress { phase: "idle".into(), ..Default::default() };
    }
}

pub fn build_market_prompt(
    trigger_reason: &str,
    focus_symbol: Option<&str>,
    question: Option<&str>,
    ctx: &Value,
) -> Vec<Value> {
    let now_str = chrono::Utc::now().format("%Y-%m-%d %H:%M UTC").to_string();
    let market_name = ctx["mercatoNome"].as_str().unwrap_or("Mercato");
    let regime = ctx["regime"].as_str().unwrap_or("N/D");
    let regime_lento = ctx["regimeLento"].as_str().unwrap_or("N/D");
    let vix = ctx["vix"].as_f64().map(|x| format!("{x:.1}")).unwrap_or_else(|| "N/D".into());
    let breadth = ctx["breadth"].as_f64().map(|x| format!("{:.0}%", x * 100.0)).unwrap_or_else(|| "N/D".into());
    let fg = ctx["fearGreed"]["valore"]
        .as_f64()
        .map(|v| format!("{v:.0}/100 ({})", ctx["fearGreed"]["etichetta"].as_str().unwrap_or("")))
        .unwrap_or_else(|| "N/D".into());
    let eur_usd = ctx["eurUsd"]["usdPerEur"]
        .as_f64()
        .map(|x| format!("{x:.4}"))
        .unwrap_or_else(|| "N/D".into());

    let pos_lines: Vec<String> = ctx["posizioni"]
        .as_array()
        .into_iter()
        .flatten()
        .take(10)
        .map(|p| {
            format!(
                "- {}: val {:.2}, P&L {:+.1}%, oggi {:+.1}%",
                p["titolo"].as_str().unwrap_or("?"),
                p["valore"].as_f64().unwrap_or(0.0),
                p["pnl"].as_f64().unwrap_or(0.0) * 100.0,
                p["variazioneOggi"].as_f64().unwrap_or(0.0) * 100.0,
            )
        })
        .collect();
    let pos_txt = if pos_lines.is_empty() {
        "- Nessuna posizione aperta (tutto in liquidita')".into()
    } else {
        pos_lines.join("\n")
    };

    let spike_lines: Vec<String> = ctx["spike"]
        .as_array()
        .into_iter()
        .flatten()
        .take(6)
        .map(|s| format!("- {} ({}): {}", s["titolo"].as_str().unwrap_or("?"), s["severita"].as_str().unwrap_or(""), s["verdetto"].as_str().unwrap_or("")))
        .collect();
    let spike_txt = if spike_lines.is_empty() { "- Nessuno spike anomalo".into() } else { spike_lines.join("\n") };

    let news_lines: Vec<String> = ctx["notizie"]
        .as_array()
        .into_iter()
        .flatten()
        .take(10)
        .map(|n| {
            format!(
                "- [{}|{}] ({}, sent {:+.2}) {}",
                n["categoria"].as_str().unwrap_or("NEWS"),
                n["severita"].as_str().unwrap_or("INFO"),
                n["fonte"].as_str().unwrap_or(""),
                n["sentiment"].as_f64().unwrap_or(0.0),
                n["titolo"].as_str().unwrap_or("")
            )
        })
        .collect();
    let news_txt = if news_lines.is_empty() { "- Nessuna news RSS recente".into() } else { news_lines.join("\n") };

    let earn_lines: Vec<String> = ctx["earnings"]
        .as_array()
        .into_iter()
        .flatten()
        .take(6)
        .map(|e| format!("- {}: tra {} giorni ({})", e["titolo"].as_str().unwrap_or("?"), e["giorni"].as_i64().unwrap_or(0), e["data"].as_str().unwrap_or("")))
        .collect();
    let earn_txt = if earn_lines.is_empty() { String::new() } else { format!("\nTRIMESTRALI IMMINENTI:\n{}\n", earn_lines.join("\n")) };

    let mut focus_block = String::new();
    if let Some(sym) = focus_symbol.map(str::trim).filter(|s| !s.is_empty()) {
        focus_block.push_str(&format!(
            "\nFOCUS SPECIFICO RICHIESTO SU: {}. Cerca sul web le ultime notizie, catalizzatori, trimestrali o rischi su {}.\n",
            sym.to_uppercase(),
            sym.to_uppercase()
        ));
    }
    if let Some(tq) = ctx.get("titoloQuant").filter(|v| v.is_object()) {
        let fmt_pct = |k: &str| {
            tq[k].as_f64()
                .filter(|x| x.is_finite())
                .map(|x| format!("{:+.1}%", x * 100.0))
                .unwrap_or_else(|| "N/D".into())
        };
        let fmt_num = |k: &str, d: usize| {
            tq[k].as_f64()
                .filter(|x| x.is_finite())
                .map(|x| format!("{x:.d$}"))
                .unwrap_or_else(|| "N/D".into())
        };
        let flags: Vec<&str> = tq["redFlags"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(|x| x.as_str())
            .take(5)
            .collect();
        let flags_txt = if flags.is_empty() { "nessuna".to_string() } else { flags.join(" | ") };
        focus_block.push_str(&format!(
            "\nDATI QUANTITATIVI AEGIS SU {} (al {}, valuta {}):\n\
             - Prezzo: {} | Dist. SMA200: {} | Sopra EMA50: {} | RSI(14): {}\n\
             - Momentum: 1M={}, 3M={}, 6M={}, 12-1M={} | Drawdown 52s: {}\n\
             - Checklist Maestri: Minervini {}/5 | Buffett {}/3 | VCP ratio={} (pronto: {}) | Conferme: {}/{}\n\
             - Probabilita' OOS ({}g): P(su)={}, P(batte mediana)={}, Kelly={}, Vol annua={}\n\
             - Rischio: Stop 2xATR={} (-{}), VaR95(1g)={}, CVaR95(1g)={}\n\
             - Red Flags: {}\n",
            tq["simbolo"].as_str().unwrap_or("TICKER"),
            tq["data"].as_str().unwrap_or("N/D"),
            tq["valuta"].as_str().unwrap_or("USD"),
            fmt_num("prezzo", 2),
            fmt_pct("distSma200"),
            if tq["aboveEma50"].as_f64().unwrap_or(0.0) > 0.0 { "SI" } else { "NO" },
            fmt_num("rsi14", 1),
            fmt_pct("mom1m"),
            fmt_pct("mom3m"),
            fmt_pct("mom6m"),
            fmt_pct("mom12_1m"),
            fmt_pct("dd52"),
            tq["minervini"].as_u64().unwrap_or(0),
            tq["buffett"].as_u64().unwrap_or(0),
            fmt_num("vcpRatio", 2),
            if tq["vcpReady"].as_bool().unwrap_or(false) { "SI" } else { "NO" },
            tq["conferme"].as_u64().unwrap_or(0),
            tq["confermeMax"].as_u64().unwrap_or(0),
            tq["orizzonte"].as_u64().unwrap_or(63),
            fmt_pct("pSu"),
            fmt_pct("pRel"),
            fmt_num("kelly", 2),
            fmt_pct("volAnnua"),
            fmt_num("stop2Atr", 2),
            tq["stopDistPct"].as_f64().map(|x| format!("{:.1}%", x * 100.0)).unwrap_or_else(|| "N/D".into()),
            fmt_pct("var95"),
            fmt_pct("cvar95"),
            flags_txt,
        ));
    }
    if let Some(q) = question.map(str::trim).filter(|s| !s.is_empty()) {
        focus_block.push_str(&format!("\nDOMANDA UTENTE: {q}\n"));
    }

    let user_prompt = format!(
        "DATA/ORA: {now_str}\nMERCATO: {market_name}\nMOTIVO ATTIVAZIONE: {trigger_reason}\n\
         REGIME MACRO: {regime} (lento {regime_lento}, VIX={vix}, Breadth={breadth}, Crypto F&G={fg}, BCE EUR/USD={eur_usd})\n\n\
         POSIZIONI APERTE:\n{pos_txt}\n\nSPIKE LIVE RILEVATI:\n{spike_txt}\n\nULTIME NEWS RADAR:\n{news_txt}\n{earn_txt}{focus_block}\n\
         ISTRUZIONI: Usa web_search (2-3 query mirate) per verificare cosa muove i mercati oggi, poi restituisci SOLO il JSON richiesto."
    );

    vec![json!({
        "role": "user",
        "content": format!("{SYSTEM_PROMPT_MARKET}\n\n---\n\n{user_prompt}")
    })]
}

pub fn analyze_market(
    market_file: &str,
    focus_symbol: Option<&str>,
    question: Option<&str>,
    use_web: Option<bool>,
    trigger_reason: &str,
    ctx: Value,
) -> Value {
    analyze_market_with_memory(market_file, focus_symbol, question, use_web, trigger_reason, ctx, None)
}

pub fn analyze_market_with_memory(
    market_file: &str,
    focus_symbol: Option<&str>,
    question: Option<&str>,
    use_web: Option<bool>,
    trigger_reason: &str,
    ctx: Value,
    memory: Option<(&str, Option<&str>)>,
) -> Value {
    let cfg = load_config();
    if !cfg.enabled {
        return json!({ "ok": false, "error": "KAIRA AI e' disabilitato nelle impostazioni." });
    }
    let status = probe_status(&cfg);
    {
        let mut st = mind_state().lock().unwrap_or_else(|e| e.into_inner());
        st.last_status = Some(status.clone());
    }
    if !status["online"].as_bool().unwrap_or(false) || !status["canChat"].as_bool().unwrap_or(false) {
        let err = status["error"]
            .as_str()
            .map(String::from)
            .unwrap_or_else(|| format!("KAIRA online ma motore non pronto ({})", status["engineState"].as_str().unwrap_or("OFFLINE")));
        let mut st = mind_state().lock().unwrap_or_else(|e| e.into_inner());
        record_failure(&mut st, err.clone());
        return json!({ "ok": false, "error": err, "kairaStatus": status });
    }
    if RUNNING.compare_exchange(false, true, Ordering::SeqCst, Ordering::SeqCst).is_err() {
        return json!({ "ok": false, "error": "Analisi KAIRA gia' in corso.", "kairaStatus": status });
    }
    let _guard = RunGuard;
    let req_id = next_request_id();
    start_progress(&req_id, market_file, focus_symbol);

    let started = Instant::now();
    let msgs = build_market_prompt(trigger_reason, focus_symbol, question, &ctx);
    let effective_web = use_web.unwrap_or_else(|| cfg.web_search && status["webSearchReady"].as_bool().unwrap_or(true));
    let resp = chat_sse(&cfg, &msgs, effective_web, market_file, &req_id, memory, None);
    if resp.cancelled {
        let err = resp.error.unwrap_or_else(|| "Analisi annullata dall'utente.".into());
        let mut st = mind_state().lock().unwrap_or_else(|e| e.into_inner());
        st.last_error = Some(err.clone());
        return json!({ "ok": false, "cancelled": true, "error": err, "kairaStatus": status });
    }
    if !resp.ok {
        let err = resp.error.unwrap_or_else(|| "Risposta vuota da KAIRA".into());
        let mut st = mind_state().lock().unwrap_or_else(|e| e.into_inner());
        record_failure(&mut st, err.clone());
        return json!({ "ok": false, "error": err, "kairaStatus": status });
    }

    let parsed = extract_json_object(&resp.text);
    let clean = strip_think_tags(&resp.text);
    let briefing = parsed
        .as_ref()
        .and_then(|v| v["executive_briefing"].as_str())
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(String::from)
        .unwrap_or_else(|| clean.chars().take(600).collect());

    let model_name = status["activeModel"].as_str().unwrap_or("KAIRA Local").to_string();
    if briefing.len() < 20 || is_garbled_text(&briefing) {
        let err = format!("Output corrotto/vuoto dal modello attivo in KAIRA ({model_name}).");
        let mut st = mind_state().lock().unwrap_or_else(|e| e.into_inner());
        record_failure(&mut st, err.clone());
        let mkey = market_key(market_file);
        st.last_run_epoch = now_epoch();
        st.markets.entry(mkey).or_default().last_run_epoch = st.last_run_epoch;
        return json!({ "ok": false, "error": err, "kairaStatus": status });
    }

    let mut symbol_insights: Vec<Value> = Vec::new();
    if let Some(arr) = parsed.as_ref().and_then(|v| v["symbol_insights"].as_array()) {
        for item in arr.iter().take(6) {
            let Some(sym) = item["symbol"].as_str().map(|s| s.trim().to_uppercase()).filter(|s| !s.is_empty()) else {
                continue;
            };
            let sc = item["score"].as_f64().filter(|x| x.is_finite()).unwrap_or(0.0).clamp(-1.0, 1.0);
            let bias = item["bias"].as_str().unwrap_or("NEUTRAL").to_uppercase();
            let veto = item["veto_buy"].as_bool().unwrap_or(false) || bias == "VETO";
            let thesis: String = item["thesis"].as_str().unwrap_or("").chars().take(240).collect();
            let cats: Vec<String> = item["catalysts"]
                .as_array()
                .into_iter()
                .flatten()
                .filter_map(|c| c.as_str().map(|x| x.chars().take(45).collect()))
                .take(4)
                .collect();
            symbol_insights.push(json!({
                "symbol": sym, "bias": bias, "score": (sc * 1000.0).round() / 1000.0,
                "thesis": thesis, "catalysts": cats, "veto_buy": veto,
            }));
        }
    }

    let mut merged_sources: Vec<Value> = Vec::new();
    let mut seen_urls: Vec<String> = Vec::new();
    let p_sources = parsed
        .as_ref()
        .and_then(|v| v["sources"].as_array())
        .cloned()
        .unwrap_or_default();
    for src in resp.sources.into_iter().chain(p_sources) {
        if let Some(u) = src["url"].as_str().map(str::trim) {
            if (u.starts_with("http://") || u.starts_with("https://")) && !seen_urls.contains(&u.to_string()) {
                seen_urls.push(u.to_string());
                let title: String = src["title"].as_str().unwrap_or(u).chars().take(120).collect();
                merged_sources.push(json!({ "title": title, "url": u }));
            }
        }
    }
    merged_sources.truncate(10);

    let ep = now_epoch();
    let insight = json!({
        "timestamp": chrono::Utc::now().to_rfc3339(),
        "epoch": ep,
        "mercato": market_file,
        "trigger": trigger_reason,
        "model": model_name,
        "web_used": effective_web,
        "web_queries": resp.web_queries,
        "elapsed_s": (started.elapsed().as_secs_f64() * 100.0).round() / 100.0,
        "tok_s": resp.meta["tok_s"],
        "node_name": resp.meta["node_name"],
        "node_local": resp.meta["node_local"],
        "market_stance": parsed.as_ref().and_then(|v| v["market_stance"].as_str()).unwrap_or("NEUTRAL").to_uppercase(),
        "confidence": parsed.as_ref().and_then(|v| v["confidence"].as_f64()).unwrap_or(0.5).clamp(0.0, 1.0),
        "regime_hint": parsed.as_ref().and_then(|v| v["regime_hint"].as_str()).unwrap_or("NEUTRALE").to_uppercase(),
        "executive_briefing": briefing,
        "macro_catalysts": parsed.as_ref().and_then(|v| v["macro_catalysts"].as_array()).map(|a| a.iter().filter_map(|x| x.as_str()).take(5).collect::<Vec<_>>()).unwrap_or_default(),
        "risk_warnings": parsed.as_ref().and_then(|v| v["risk_warnings"].as_array()).map(|a| a.iter().filter_map(|x| x.as_str()).take(5).collect::<Vec<_>>()).unwrap_or_default(),
        "symbol_insights": symbol_insights,
        "sources": merged_sources,
        "structured_json_ok": parsed.is_some(),
    });

    {
        let mut st = mind_state().lock().unwrap_or_else(|e| e.into_inner());
        let mkey = market_key(market_file);
        st.latest_insight = Some(insight.clone());
        st.last_error = None;
        st.consecutive_failures = 0;
        st.backoff_until_epoch = 0;
        st.last_run_epoch = ep;
        st.last_regime_seen = ctx["regime"].as_str().map(String::from);
        st.history.insert(0, insight.clone());
        st.history.truncate(12);

        let m_entry = st.markets.entry(mkey.clone()).or_default();
        m_entry.latest_insight = Some(insight.clone());
        m_entry.last_run_epoch = ep;
        m_entry.last_regime_seen = ctx["regime"].as_str().map(String::from);
        m_entry.history.insert(0, insight.clone());
        m_entry.history.truncate(12);
        // Rimuovi override scaduti relativi a vecchi insight quando arriva un nuovo veto sullo stesso simbolo
        m_entry.veto_overrides.retain(|_, ov| ov.insight_epoch == ep || ep - ov.overridden_at < 86400);

        let today_str = chrono::Utc::now().format("%Y-%m-%d").to_string();
        for si in &symbol_insights {
            if !(si["veto_buy"].as_bool().unwrap_or(false) || si["bias"].as_str() == Some("VETO")) {
                continue;
            }
            let sym = si["symbol"].as_str().unwrap_or("").to_uppercase();
            if sym.is_empty() {
                continue;
            }
            let dup_recent = st.veto_audit.iter().any(|e| {
                e.market == mkey && e.symbol == sym && (ep - e.issued_epoch).abs() < 86400
            });
            if dup_recent {
                continue;
            }
            let px_veto = ctx["titoloQuant"]["prezzo"]
                .as_f64()
                .filter(|_| ctx["titoloQuant"]["simbolo"].as_str().is_some_and(|s| s.eq_ignore_ascii_case(&sym)))
                .or_else(|| ctx["prezziMercato"][&sym].as_f64())
                .filter(|x| x.is_finite() && *x > 0.0);
            st.veto_audit.insert(
                0,
                VetoAuditEntry {
                    id: format!("{mkey}-{sym}-{ep}"),
                    market: mkey.clone(),
                    symbol: sym,
                    issued_epoch: ep,
                    issued_date: today_str.clone(),
                    price_at_veto: px_veto,
                    thesis: si["thesis"].as_str().unwrap_or("").chars().take(180).collect(),
                    overridden: false,
                    override_reason: None,
                    ret_5d: None,
                    ret_20d: None,
                    evaluated_at: None,
                },
            );
        }
        st.veto_audit.truncate(100);
        persist_state(&st);
    }

    json!({ "ok": true, "insight": insight, "kairaStatus": status })
}

pub fn build_postmortem_prompt(
    kind: &str,
    market_name: &str,
    summary: &Value,
    question: Option<&str>,
) -> Vec<Value> {
    let summary_txt = serde_json::to_string_pretty(summary).unwrap_or_else(|_| "{}".into());
    let q_txt = question
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(|q| format!("\nDOMANDA SPECIFICA UTENTE: {q}\n"))
        .unwrap_or_default();
    let user_prompt = format!(
        "TIPO ANALISI: {kind}\nMERCATO: {market_name}\nDATI RIEPILOGATIVI AEGIS:\n{summary_txt}\n{q_txt}\n\
         Produci esclusivamente il JSON post-mortem richiesto."
    );
    vec![json!({
        "role": "user",
        "content": format!("{SYSTEM_PROMPT_POSTMORTEM}\n\n---\n\n{user_prompt}")
    })]
}

pub fn analyze_postmortem(
    kind: &str,
    market_file: &str,
    market_name: &str,
    summary: Value,
    question: Option<&str>,
    use_web: bool,
    memory: Option<(&str, Option<&str>)>,
) -> Value {
    let cfg = load_config();
    if !cfg.enabled {
        return json!({ "ok": false, "error": "KAIRA AI e' disabilitato nelle impostazioni." });
    }
    let status = probe_status(&cfg);
    {
        let mut st = mind_state().lock().unwrap_or_else(|e| e.into_inner());
        st.last_status = Some(status.clone());
    }
    if !status["online"].as_bool().unwrap_or(false) || !status["canChat"].as_bool().unwrap_or(false) {
        let err = status["error"]
            .as_str()
            .map(String::from)
            .unwrap_or_else(|| format!("KAIRA online ma motore non pronto ({})", status["engineState"].as_str().unwrap_or("OFFLINE")));
        return json!({ "ok": false, "error": err, "kairaStatus": status });
    }
    if RUNNING.compare_exchange(false, true, Ordering::SeqCst, Ordering::SeqCst).is_err() {
        return json!({ "ok": false, "error": "Analisi KAIRA gia' in corso.", "kairaStatus": status });
    }
    let _guard = RunGuard;
    let req_id = next_request_id();
    start_progress(&req_id, market_file, Some(kind));

    let started = Instant::now();
    let msgs = build_postmortem_prompt(kind, market_name, &summary, question);
    let effective_web = use_web && status["webSearchReady"].as_bool().unwrap_or(true);
    let resp = chat_sse(&cfg, &msgs, effective_web, &format!("{market_file}-pm"), &req_id, memory, None);
    if resp.cancelled {
        return json!({ "ok": false, "cancelled": true, "error": resp.error.unwrap_or_else(|| "Analisi annullata dall'utente.".into()) });
    }
    if !resp.ok {
        return json!({ "ok": false, "error": resp.error.unwrap_or_else(|| "Risposta vuota da KAIRA".into()) });
    }
    let parsed = extract_json_object(&resp.text);
    let clean = strip_think_tags(&resp.text);
    let briefing = parsed
        .as_ref()
        .and_then(|v| v["executive_briefing"].as_str())
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(String::from)
        .unwrap_or_else(|| clean.chars().take(800).collect());
    if briefing.len() < 20 || is_garbled_text(&briefing) {
        return json!({ "ok": false, "error": "Output post-mortem vuoto o corrotto da KAIRA." });
    }
    let str_arr = |k: &str| -> Vec<String> {
        parsed
            .as_ref()
            .and_then(|v| v[k].as_array())
            .into_iter()
            .flatten()
            .filter_map(|x| x.as_str().map(String::from))
            .take(5)
            .collect()
    };
    let pm = json!({
        "kind": kind,
        "mercato": market_file,
        "verdict": parsed.as_ref().and_then(|v| v["verdict"].as_str()).unwrap_or("DISCRETO").to_uppercase(),
        "confidence": parsed.as_ref().and_then(|v| v["confidence"].as_f64()).unwrap_or(0.5).clamp(0.0, 1.0),
        "executive_briefing": briefing,
        "strengths": str_arr("strengths"),
        "weaknesses": str_arr("weaknesses"),
        "regime_observations": str_arr("regime_observations"),
        "action_items": str_arr("action_items"),
        "risk_warnings": str_arr("risk_warnings"),
        "model": status["activeModel"].as_str().unwrap_or("KAIRA Local"),
        "elapsed_s": (started.elapsed().as_secs_f64() * 100.0).round() / 100.0,
        "tok_s": resp.meta["tok_s"],
        "node_name": resp.meta["node_name"],
        "sources": resp.sources,
    });
    json!({ "ok": true, "postmortem": pm, "kairaStatus": status })
}

fn collect_vetoes_from_market(
    m_key: &str,
    m_st: &MarketMindState,
    cfg: &KairaConfig,
    include_overridden: bool,
    now: i64,
) -> Vec<Value> {
    if !cfg.enabled {
        return Vec::new();
    }
    let Some(ins) = m_st.latest_insight.as_ref() else {
        return Vec::new();
    };
    let ins_epoch = ins["epoch"].as_i64().unwrap_or(0);
    let age = now - ins_epoch;
    if age < 0 || age as u64 > cfg.insight_ttl_seconds {
        return Vec::new();
    }
    let ttl_rem = (cfg.insight_ttl_seconds as i64 - age).max(0);
    let mut out = Vec::new();
    for s in ins["symbol_insights"].as_array().into_iter().flatten() {
        if !(s["veto_buy"].as_bool().unwrap_or(false) || s["bias"].as_str() == Some("VETO")) {
            continue;
        }
        let sym_up = s["symbol"].as_str().unwrap_or("").trim().to_uppercase();
        if sym_up.is_empty() {
            continue;
        }
        let ov = m_st
            .veto_overrides
            .get(&sym_up)
            .filter(|o| o.insight_epoch == ins_epoch || o.overridden_at >= ins_epoch);
        if ov.is_some() && !include_overridden {
            continue;
        }
        let mut obj = s.clone();
        if let Some(map) = obj.as_object_mut() {
            map.insert("mercato".into(), json!(m_key));
            map.insert("epoch".into(), json!(ins_epoch));
            map.insert("ttlRemainingSeconds".into(), json!(ttl_rem));
            map.insert("overridden".into(), json!(ov.is_some()));
            if let Some(o) = ov {
                map.insert("overrideReason".into(), json!(o.reason));
                map.insert("overriddenAt".into(), json!(o.overridden_at));
            }
        }
        out.push(obj);
    }
    out
}

pub fn active_vetoes(market_file: Option<&str>) -> Vec<Value> {
    let cfg = load_config();
    if !cfg.enabled {
        return Vec::new();
    }
    let st = mind_state().lock().unwrap_or_else(|e| e.into_inner());
    let now = now_epoch();
    if let Some(mf) = market_file {
        let key = market_key(mf);
        return st
            .markets
            .get(&key)
            .map(|m| collect_vetoes_from_market(&key, m, &cfg, false, now))
            .unwrap_or_default();
    }
    let mut out = Vec::new();
    for (k, m) in &st.markets {
        out.extend(collect_vetoes_from_market(k, m, &cfg, false, now));
    }
    out
}

pub fn vetoes_for_ui(market_file: Option<&str>) -> Vec<Value> {
    let cfg = load_config();
    if !cfg.enabled {
        return Vec::new();
    }
    let st = mind_state().lock().unwrap_or_else(|e| e.into_inner());
    let now = now_epoch();
    if let Some(mf) = market_file {
        let key = market_key(mf);
        return st
            .markets
            .get(&key)
            .map(|m| collect_vetoes_from_market(&key, m, &cfg, true, now))
            .unwrap_or_default();
    }
    let mut out = Vec::new();
    for (k, m) in &st.markets {
        out.extend(collect_vetoes_from_market(k, m, &cfg, true, now));
    }
    out
}

fn override_veto_in(st: &mut MindState, market_file: &str, symbol: &str, reason: &str, now: i64) -> Result<Value, String> {
    let key = market_key(market_file);
    let sym = symbol.trim().to_uppercase();
    if sym.is_empty() {
        return Err("Simbolo non valido per override veto.".into());
    }
    let r_clean = reason.trim();
    if r_clean.len() < 3 {
        return Err("Inserisci un motivo di almeno 3 caratteri per l'override manuale.".into());
    }
    let m_st = st
        .markets
        .get_mut(&key)
        .ok_or_else(|| format!("Nessuna analisi AI attiva per il mercato {key}"))?;
    let ins_epoch = m_st
        .latest_insight
        .as_ref()
        .and_then(|ins| ins["epoch"].as_i64())
        .ok_or_else(|| "Nessun insight AI attivo da sbloccare".to_string())?;
    m_st.veto_overrides.insert(
        sym.clone(),
        VetoOverride {
            symbol: sym.clone(),
            insight_epoch: ins_epoch,
            overridden_at: now,
            reason: r_clean.chars().take(160).collect(),
        },
    );
    for a in st.veto_audit.iter_mut() {
        if a.market == key && a.symbol == sym && a.issued_epoch == ins_epoch {
            a.overridden = true;
            a.override_reason = Some(r_clean.chars().take(160).collect());
        }
    }
    Ok(json!({ "ok": true, "market": key, "symbol": sym, "overriddenAt": now }))
}

pub fn override_veto(market_file: &str, symbol: &str, reason: &str) -> Result<Value, String> {
    let mut st = mind_state().lock().unwrap_or_else(|e| e.into_inner());
    let res = override_veto_in(&mut st, market_file, symbol, reason, now_epoch())?;
    persist_state(&st);
    Ok(res)
}

fn restore_veto_in(st: &mut MindState, market_file: &str, symbol: &str) -> Result<Value, String> {
    let key = market_key(market_file);
    let sym = symbol.trim().to_uppercase();
    if let Some(m_st) = st.markets.get_mut(&key) {
        m_st.veto_overrides.remove(&sym);
    }
    Ok(json!({ "ok": true, "market": key, "symbol": sym }))
}

pub fn restore_veto(market_file: &str, symbol: &str) -> Result<Value, String> {
    let mut st = mind_state().lock().unwrap_or_else(|e| e.into_inner());
    let res = restore_veto_in(&mut st, market_file, symbol)?;
    persist_state(&st);
    Ok(res)
}

fn should_auto_trigger_from(
    st: &MindState,
    cfg: &KairaConfig,
    market_file: &str,
    regime: &str,
    tensione: u64,
    n_spikes: usize,
    now: i64,
) -> Option<String> {
    if !cfg.enabled || !cfg.auto_in_bot_cycle || RUNNING.load(Ordering::SeqCst) {
        return None;
    }
    if st.backoff_until_epoch > now {
        return None;
    }
    let mkey = market_key(market_file);
    let (last_run, last_reg) = st
        .markets
        .get(&mkey)
        .map(|m| (m.last_run_epoch, m.last_regime_seen.as_deref()))
        .unwrap_or((0, None));
    let elapsed = if last_run > 0 { (now - last_run).max(0) as u64 } else { u64::MAX };
    if elapsed >= cfg.event_cooldown_seconds {
        if let Some(prev) = last_reg {
            if prev != regime {
                return Some(format!("Cambio regime macro: {prev} -> {regime}"));
            }
        }
        if tensione >= 50 || n_spikes > 0 {
            return Some(format!("Radar tensione {tensione}/100 ({n_spikes} spike)"));
        }
    }
    if elapsed >= cfg.min_interval_seconds {
        return Some("Analisi periodica di mercato e news web".into());
    }
    None
}

pub fn should_auto_trigger(market_file: &str, regime: &str, tensione: u64, n_spikes: usize) -> Option<String> {
    let cfg = load_config();
    let st = mind_state().lock().unwrap_or_else(|e| e.into_inner());
    should_auto_trigger_from(&st, &cfg, market_file, regime, tensione, n_spikes, now_epoch())
}

pub fn preflight_summary(market_file: &str) -> (String, String) {
    let cfg = load_config();
    if !cfg.enabled {
        return ("ok".into(), "Disattivata nelle impostazioni (opt-in)".into());
    }
    let st = mind_state().lock().unwrap_or_else(|e| e.into_inner());
    let now = now_epoch();
    let vetoes = st
        .markets
        .get(&market_key(market_file))
        .map(|m| collect_vetoes_from_market(&market_key(market_file), m, &cfg, false, now))
        .unwrap_or_default();
    let backoff = (st.backoff_until_epoch - now).max(0);
    if backoff > 0 {
        return (
            "warn".into(),
            format!("Attiva (auto-ciclo: {}) ma in pausa errori per {}s ({} veti attivi)", if cfg.auto_in_bot_cycle { "ON" } else { "OFF" }, backoff, vetoes.len()),
        );
    }
    let online = st.last_status.as_ref().and_then(|s| s["online"].as_bool()).unwrap_or(false);
    if !online {
        return (
            "warn".into(),
            format!("Abilitata su {} (ultimo stato non online/non verificato; {} veti attivi)", cfg.base_url, vetoes.len()),
        );
    }
    (
        "ok".into(),
        format!("Online su {} ({} veti attivi su questo mercato)", cfg.base_url, vetoes.len()),
    )
}

fn evaluate_veto_audit_entries(entries: &mut [VetoAuditEntry], market_key_str: &str, pn: Option<&crate::panel::Panel>, now: i64) -> bool {
    let Some(pn) = pn else { return false };
    if pn.n_days() == 0 {
        return false;
    }
    let mut changed = false;
    for e in entries.iter_mut() {
        if e.market != market_key_str {
            continue;
        }
        let Some(sym_idx) = pn.index_of(&e.symbol) else {
            continue;
        };
        let Some(day_i64) = crate::data::date_to_day(&e.issued_date) else {
            continue;
        };
        let t0 = pn.day_index(day_i64).min(pn.n_days().saturating_sub(1));
        let base_px = e.price_at_veto.filter(|p| p.is_finite() && *p > 0.0).unwrap_or_else(|| {
            if pn.has_bar(sym_idx, t0) { pn.quoted(sym_idx, t0, pn.close[sym_idx][t0]) } else { 0.0 }
        });
        if !(base_px > 0.0 && base_px.is_finite()) {
            continue;
        }
        if e.ret_5d.is_none() && t0 + 5 < pn.n_days() && pn.has_bar(sym_idx, t0 + 5) {
            let p5 = pn.quoted(sym_idx, t0 + 5, pn.close[sym_idx][t0 + 5]);
            if p5 > 0.0 && p5.is_finite() {
                e.ret_5d = Some(p5 / base_px - 1.0);
                e.evaluated_at = Some(now);
                changed = true;
            }
        }
        if e.ret_20d.is_none() && t0 + 20 < pn.n_days() && pn.has_bar(sym_idx, t0 + 20) {
            let p20 = pn.quoted(sym_idx, t0 + 20, pn.close[sym_idx][t0 + 20]);
            if p20 > 0.0 && p20.is_finite() {
                e.ret_20d = Some(p20 / base_px - 1.0);
                e.evaluated_at = Some(now);
                changed = true;
            }
        }
    }
    changed
}

pub fn evaluate_veto_audit(market_file: &str, pn: Option<&crate::panel::Panel>) -> Value {
    let mkey = market_key(market_file);
    let now = now_epoch();
    let mut st = mind_state().lock().unwrap_or_else(|e| e.into_inner());
    let changed = evaluate_veto_audit_entries(&mut st.veto_audit, &mkey, pn, now);
    if changed {
        persist_state(&st);
    }
    let m_entries: Vec<&VetoAuditEntry> = st.veto_audit.iter().filter(|e| e.market == mkey).take(30).collect();
    let r5: Vec<f64> = m_entries.iter().filter_map(|e| e.ret_5d).collect();
    let r20: Vec<f64> = m_entries.iter().filter_map(|e| e.ret_20d).collect();
    let helpful_pct = |xs: &[f64]| -> Option<f64> {
        if xs.is_empty() { None } else { Some(xs.iter().filter(|&&x| x < 0.0).count() as f64 / xs.len() as f64) }
    };
    let avg_ret = |xs: &[f64]| -> Option<f64> {
        if xs.is_empty() { None } else { Some(xs.iter().sum::<f64>() / xs.len() as f64) }
    };
    json!({
        "market": mkey,
        "entries": m_entries,
        "summary": {
            "total": m_entries.len(),
            "overridden": m_entries.iter().filter(|e| e.overridden).count(),
            "eval5dCount": r5.len(),
            "helpful5dPct": helpful_pct(&r5),
            "avgRet5d": avg_ret(&r5),
            "eval20dCount": r20.len(),
            "helpful20dPct": helpful_pct(&r20),
            "avgRet20d": avg_ret(&r20),
        }
    })
}

pub fn status_json(probe_now: bool, market_file: Option<&str>) -> Value {
    let cfg = load_config();
    let st_probe = if probe_now { Some(probe_status(&cfg)) } else { None };
    let mut guard = mind_state().lock().unwrap_or_else(|e| e.into_inner());
    if let Some(p) = st_probe {
        guard.last_status = Some(p);
    }
    let status = guard.last_status.clone().unwrap_or_else(|| {
        json!({
            "enabled": cfg.enabled,
            "baseUrl": cfg.base_url,
            "online": false,
            "engineState": if cfg.enabled { "IDLE" } else { "DISABLED" },
            "canChat": false,
        })
    });
    let now = now_epoch();
    let selected_key = market_file.map(market_key);
    let m_state = selected_key.as_ref().and_then(|k| guard.markets.get(k));
    let latest_insight = if selected_key.is_some() {
        m_state.and_then(|m| m.latest_insight.clone())
    } else {
        guard.latest_insight.clone()
    };
    let history: Vec<Value> = if selected_key.is_some() {
        m_state.map(|m| m.history.iter().take(6).cloned().collect()).unwrap_or_default()
    } else {
        guard.history.iter().take(6).cloned().collect()
    };
    let history_count = if selected_key.is_some() {
        m_state.map(|m| m.history.len()).unwrap_or(0)
    } else {
        guard.history.len()
    };
    let active_vetoes_vec = if let Some(ref k) = selected_key {
        m_state.map(|m| collect_vetoes_from_market(k, m, &cfg, false, now)).unwrap_or_default()
    } else {
        let mut all = Vec::new();
        for (k, m) in &guard.markets {
            all.extend(collect_vetoes_from_market(k, m, &cfg, false, now));
        }
        all
    };
    let veto_details = if let Some(ref k) = selected_key {
        m_state.map(|m| collect_vetoes_from_market(k, m, &cfg, true, now)).unwrap_or_default()
    } else {
        let mut all = Vec::new();
        for (k, m) in &guard.markets {
            all.extend(collect_vetoes_from_market(k, m, &cfg, true, now));
        }
        all
    };
    let all_markets_summary: serde_json::Map<String, Value> = guard
        .markets
        .iter()
        .map(|(k, m)| {
            let v_cnt = collect_vetoes_from_market(k, m, &cfg, false, now).len();
            let stance = m.latest_insight.as_ref().and_then(|ins| ins["market_stance"].as_str()).unwrap_or("—");
            (k.clone(), json!({ "stance": stance, "epoch": m.last_run_epoch, "activeVetoesCount": v_cnt }))
        })
        .collect();
    json!({
        "enabled": cfg.enabled,
        "running": RUNNING.load(Ordering::SeqCst),
        "market": selected_key,
        "config": config_public_json(&cfg),
        "status": status,
        "progress": progress_json(),
        "lastError": guard.last_error,
        "consecutiveFailures": guard.consecutive_failures,
        "backoffRemainingSeconds": (guard.backoff_until_epoch - now).max(0),
        "latestInsight": latest_insight,
        "history": history,
        "historyCount": history_count,
        "activeVetoes": active_vetoes_vec,
        "vetoDetails": veto_details,
        "allMarketsSummary": all_markets_summary,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;

    #[test]
    fn strip_think_and_detect_garbled() {
        let raw = "<think>ragionamento interno\nsu due righe</think>{\"ok\":true}";
        assert_eq!(strip_think_tags(raw), "{\"ok\":true}");
        assert!(!is_garbled_text("Mercato USA costruttivo con rotazione su semiconduttori ed energia."));
        assert!(is_garbled_text(""));
        assert!(is_garbled_text("testo rotto \u{FFFD} fine"));
        assert!(is_garbled_text("(E) (E) (E) (E) (E) (E) (E)"));
        assert!(is_garbled_text("riga uguale\nriga uguale\nriga uguale\nriga uguale\nriga uguale\nriga uguale"));
        assert!(is_garbled_text("output<|im_end|>"));
    }

    #[test]
    fn extract_json_handles_fences_trailing_commas_and_recovery() {
        let fenced = "<think>ok</think>\n```json\n{\"market_stance\":\"BULLISH\",\"executive_briefing\":\"Bene i tecnologici oggi.\",}\n```";
        let v = extract_json_object(fenced).expect("fenced json");
        assert_eq!(v["market_stance"], "BULLISH");

        let partial = "{\"market_stance\":\"CAUTIOUS\",\"confidence\":0.72,\"executive_briefing\":\"Volatilita' in aumento dopo i dati CPI.\",\"sources\":[{\"title\":\"rotto\"oops\"}]}";
        let vp = extract_json_object(partial).expect("partial recovery");
        assert_eq!(vp["market_stance"], "CAUTIOUS");
        assert_eq!(vp["confidence"], 0.72);
    }

    #[test]
    fn sse_stream_parses_deltas_tools_and_done() {
        let sse = concat!(
            "data: {\"tool\":{\"name\":\"web_search\",\"args\":{\"query\":\"NVDA news\"},\"results\":[{\"title\":\"Reuters\",\"url\":\"https://reuters.com/nvda\"}]}}\n\n",
            "data: {\"choices\":[{\"delta\":{\"content\":\"{\\\"market_stance\\\":\\\"BULLISH\\\"\"}}]}\n\n",
            "data: {\"choices\":[{\"delta\":{\"content\":\",\\\"executive_briefing\\\":\\\"Forte domanda GPU e trimestrali solide.\\\"}\"}}]}\n\n",
            "data: {\"kaira\":{\"tok_s\":42.5}}\n\n",
            "data: [DONE]\n\n"
        );
        let res = parse_sse_stream(Cursor::new(sse.as_bytes()));
        assert!(res.ok);
        assert_eq!(res.web_queries, vec!["NVDA news"]);
        assert_eq!(res.sources.len(), 1);
        assert_eq!(res.meta["tok_s"], 42.5);
        let obj = extract_json_object(&res.text).expect("json");
        assert_eq!(obj["market_stance"], "BULLISH");
    }

    #[test]
    fn url_validation_and_api_key_redaction() {
        assert!(is_safe_ai_url("http://127.0.0.1:8765"));
        assert!(is_safe_ai_url("http://localhost:11434"));
        assert!(is_safe_ai_url("http://100.95.238.73:8765"));
        assert!(is_safe_ai_url("https://api.openai.com"));
        assert!(!is_safe_ai_url("http://evil.com:8765"));
        assert!(!is_safe_ai_url("http://127.0.0.1.evil.com"));
        assert!(!is_safe_ai_url("file:///etc/passwd"));

        let mut cfg = KairaConfig::default();
        cfg.api_key = "sk-segreto-super".into();
        let pub_json = config_public_json(&cfg);
        assert_eq!(pub_json["hasApiKey"], true);
        assert!(pub_json.get("apiKey").is_none());
        assert!(!pub_json.to_string().contains("sk-segreto-super"));
    }

    #[test]
    fn active_vetoes_respects_ttl() {
        let mut cfg = KairaConfig::default();
        cfg.insight_ttl_seconds = 600;
        let now = now_epoch();
        let st = MarketMindState {
            latest_insight: Some(json!({
                "epoch": now,
                "executive_briefing": "Testo valido di almeno venti caratteri.",
                "symbol_insights": [
                    { "symbol": "NVDA", "bias": "VETO", "veto_buy": true, "score": -0.8, "thesis": "Export ban" },
                    { "symbol": "AAPL", "bias": "BULLISH", "veto_buy": false, "score": 0.6, "thesis": "Buyback" }
                ]
            })),
            ..Default::default()
        };
        let v = collect_vetoes_from_market("aegis.toml", &st, &cfg, false, now);
        assert_eq!(v.len(), 1);
        assert_eq!(v[0]["symbol"], "NVDA");

        let st_old = MarketMindState {
            latest_insight: Some(json!({
                "epoch": now - 1200,
                "executive_briefing": "Testo valido ma scaduto da venti minuti.",
                "symbol_insights": [{ "symbol": "NVDA", "bias": "VETO", "veto_buy": true }]
            })),
            ..Default::default()
        };
        assert!(collect_vetoes_from_market("aegis.toml", &st_old, &cfg, false, now).is_empty());
    }

    #[test]
    fn request_and_chat_ids_match_kaira_contract() {
        let r1 = next_request_id();
        let r2 = next_request_id();
        assert_ne!(r1, r2);
        assert!(r1.len() <= 64 && r1.chars().all(|c| c.is_ascii_alphanumeric() || c == '-' || c == '_'));
        let cid = sanitize_id_part("aegis_europa.toml");
        assert_eq!(cid, "aegis_europa_toml");
        assert!(cid.chars().all(|c| c.is_ascii_alphanumeric() || c == '-' || c == '_'));
    }

    #[test]
    fn sse_stream_handles_cancelled_and_nokey_warning() {
        let sse = concat!(
            "data: {\"kaira_tool\":{\"id\":\"nokey\",\"name\":\"web_search\",\"phase\":\"end\",\"ok\":false,\"error\":\"Chiave Tavily mancante\"}}\n\n",
            "data: {\"choices\":[{\"delta\":{\"content\":\"risposta parziale\"}}]}\n\n",
            "data: {\"kaira\":{\"done\":true,\"cancelled\":true}}\n\n",
            "data: [DONE]\n\n"
        );
        let res = parse_sse_stream(Cursor::new(sse.as_bytes()));
        assert!(!res.ok);
        assert!(res.error.as_deref().unwrap_or("").contains("annullata"));
        assert_eq!(res.meta["web_warning"], "Chiave Tavily mancante");
    }

    #[test]
    fn failure_backoff_scales_and_caps_at_900s() {
        let mut st = MindState::default();
        let expected = [60i64, 120, 240, 480, 900, 900];
        for (idx, exp) in expected.iter().enumerate() {
            let before = now_epoch();
            record_failure(&mut st, format!("err {idx}"));
            let delta = st.backoff_until_epoch - before;
            assert!((delta - *exp).abs() <= 2, "step {idx}: expected ~{exp}, got {delta}");
            assert_eq!(st.consecutive_failures, (idx + 1) as u32);
        }
    }

    #[test]
    fn per_market_isolation_legacy_migration_and_override_restore() {
        let now = now_epoch();
        let mut cfg = KairaConfig::default();
        cfg.insight_ttl_seconds = 600;
        cfg.event_cooldown_seconds = 60;
        cfg.min_interval_seconds = 900;

        let mut st = MindState {
            latest_insight: Some(json!({
                "epoch": now - 10,
                "mercato": "aegis.toml",
                "executive_briefing": "Analisi USA valida e leggibile.",
                "symbol_insights": [
                    { "symbol": "NVDA", "bias": "VETO", "veto_buy": true, "thesis": "Indagine" }
                ]
            })),
            last_regime_seen: Some("RISK-ON".into()),
            last_run_epoch: now - 120,
            ..Default::default()
        };
        migrate_legacy_state(&mut st);
        assert!(st.markets.contains_key("aegis.toml"));

        st.markets.insert("aegis_crypto.toml".into(), MarketMindState {
            latest_insight: Some(json!({
                "epoch": now - 5,
                "mercato": "aegis_crypto.toml",
                "executive_briefing": "Analisi Crypto indipendente da USA.",
                "symbol_insights": [
                    { "symbol": "SOL-USD", "bias": "VETO", "veto_buy": true, "thesis": "Outage rete" }
                ]
            })),
            last_regime_seen: Some("CRISI".into()),
            last_run_epoch: now - 120,
            ..Default::default()
        });

        let usa_v = collect_vetoes_from_market("aegis.toml", &st.markets["aegis.toml"], &cfg, false, now);
        let crypto_v = collect_vetoes_from_market("aegis_crypto.toml", &st.markets["aegis_crypto.toml"], &cfg, false, now);
        assert_eq!(usa_v.len(), 1);
        assert_eq!(usa_v[0]["symbol"], "NVDA");
        assert_eq!(crypto_v.len(), 1);
        assert_eq!(crypto_v[0]["symbol"], "SOL-USD");

        // Nessun falso cambio regime se USA resta RISK-ON mentre Crypto e' in CRISI
        assert!(should_auto_trigger_from(&st, &cfg, "aegis.toml", "RISK-ON", 10, 0, now).is_none());
        let trig = should_auto_trigger_from(&st, &cfg, "aegis.toml", "RISK-OFF", 10, 0, now);
        assert!(trig.as_deref().unwrap_or("").contains("RISK-ON -> RISK-OFF"));

        // Override e restore
        assert!(override_veto_in(&mut st, "aegis.toml", "nvda", "Falso positivo confermato", now).is_ok());
        assert!(collect_vetoes_from_market("aegis.toml", &st.markets["aegis.toml"], &cfg, false, now).is_empty());
        let ui_v = collect_vetoes_from_market("aegis.toml", &st.markets["aegis.toml"], &cfg, true, now);
        assert_eq!(ui_v.len(), 1);
        assert_eq!(ui_v[0]["overridden"], true);
        assert!(restore_veto_in(&mut st, "aegis.toml", "NVDA").is_ok());
        assert_eq!(collect_vetoes_from_market("aegis.toml", &st.markets["aegis.toml"], &cfg, false, now).len(), 1);
    }

    #[test]
    fn build_market_prompt_includes_quant_ticker_and_postmortem() {
        let ctx = json!({
            "mercatoNome": "USA",
            "regime": "RISK-ON",
            "regimeLento": "RISK-ON",
            "vix": 15.2,
            "breadth": 0.68,
            "titoloQuant": {
                "simbolo": "NVDA",
                "data": "2026-12-07",
                "valuta": "USD",
                "prezzo": 140.5,
                "distSma200": 0.18,
                "aboveEma50": 1.0,
                "rsi14": 62.3,
                "mom1m": 0.05,
                "mom3m": 0.14,
                "mom6m": 0.32,
                "mom12_1m": 0.55,
                "dd52": -0.04,
                "minervini": 5,
                "buffett": 3,
                "vcpRatio": 0.64,
                "vcpReady": true,
                "conferme": 5,
                "confermeMax": 6,
                "orizzonte": 63,
                "pSu": 0.61,
                "pRel": 0.58,
                "kelly": 1.25,
                "volAnnua": 0.34,
                "stop2Atr": 128.0,
                "stopDistPct": 0.089,
                "var95": -0.032,
                "cvar95": -0.045,
                "redFlags": ["EUFORIA / ESTENSIONE: test"]
            }
        });
        let msgs = build_market_prompt("Manuale", Some("NVDA"), None, &ctx);
        let txt = msgs[0]["content"].as_str().unwrap();
        assert!(txt.contains("DATI QUANTITATIVI AEGIS SU NVDA"));
        assert!(txt.contains("Minervini 5/5"));
        assert!(txt.contains("Buffett 3/3"));
        assert!(txt.contains("VCP ratio=0.64 (pronto: SI)"));
        assert!(txt.contains("P(su)=+61.0%"));
        assert!(txt.contains("VaR95(1g)=-3.2%"));
        assert!(txt.contains("Stop 2xATR=128.00"));
        assert!(txt.contains("EUFORIA / ESTENSIONE: test"));

        let pm = build_postmortem_prompt("backtest", "USA", &json!({ "cagr": 0.18, "maxDrawdown": -0.14 }), Some("Come ridurre il DD?"));
        let pm_txt = pm[0]["content"].as_str().unwrap();
        assert!(pm_txt.contains("SCHEMA JSON OBBLIGATORIO"));
        assert!(pm_txt.contains("Come ridurre il DD?"));
    }

    #[test]
    fn mock_http_sse_cluster_memory_progress_and_readonly_lists() {
        use std::io::{Read, Write};
        use std::net::TcpListener;

        let listener = TcpListener::bind("127.0.0.1:0").expect("bind mock");
        let addr = listener.local_addr().unwrap();
        let captured_chat = std::sync::Arc::new(Mutex::new(String::new()));
        let captured_clone = captured_chat.clone();

        let srv = std::thread::spawn(move || {
            for _ in 0..3 {
                let (mut sock, _) = listener.accept().unwrap();
                let mut req_bytes = Vec::new();
                let mut buf = [0u8; 4096];
                let mut expected_total: Option<usize> = None;
                while let Ok(n) = sock.read(&mut buf) {
                    if n == 0 {
                        break;
                    }
                    req_bytes.extend_from_slice(&buf[..n]);
                    if expected_total.is_none() {
                        if let Some(pos) = req_bytes.windows(4).position(|w| w == b"\r\n\r\n") {
                            let hdr = String::from_utf8_lossy(&req_bytes[..pos]);
                            let cl = hdr
                                .lines()
                                .find_map(|l| {
                                    let (k, v) = l.split_once(':')?;
                                    if k.trim().eq_ignore_ascii_case("content-length") {
                                        v.trim().parse::<usize>().ok()
                                    } else {
                                        None
                                    }
                                })
                                .unwrap_or(0);
                            expected_total = Some(pos + 4 + cl);
                        }
                    }
                    if let Some(tot) = expected_total {
                        if req_bytes.len() >= tot {
                            break;
                        }
                    }
                }
                let req_str = String::from_utf8_lossy(&req_bytes).to_string();
                let first_line = req_str.lines().next().unwrap_or("");
                if first_line.starts_with("POST /api/chat ") {
                    *captured_clone.lock().unwrap() = req_str.clone();
                    let sse_body = concat!(
                        "data: {\"tool\":{\"name\":\"web_search\",\"args\":{\"query\":\"NVDA earnings\"}}}\n\n",
                        "data: {\"kaira\":{\"node_name\":\"kay-5090\",\"node_local\":false,\"tok_s\":88.4}}\n\n",
                        "data: {\"choices\":[{\"delta\":{\"content\":\"{\\\"market_stance\\\":\\\"BULLISH\\\",\\\"executive_briefing\\\":\\\"Domanda AI solida e margini stabili.\\\"}\"}}]}\n\n",
                        "data: [DONE]\n\n"
                    );
                    let resp = format!(
                        "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                        sse_body.len(),
                        sse_body
                    );
                    let _ = sock.write_all(resp.as_bytes());
                } else if first_line.starts_with("GET /api/memories ") {
                    let body = r#"{"memories":[{"id":"mem-macro","title":"Macro Q4"}]}"#;
                    let resp = format!("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}", body.len(), body);
                    let _ = sock.write_all(resp.as_bytes());
                } else if first_line.starts_with("GET /api/research ") {
                    let body = r#"{"sessions":[{"id":"res-1","query":"Semiconductor capex"}]}"#;
                    let resp = format!("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}", body.len(), body);
                    let _ = sock.write_all(resp.as_bytes());
                }
            }
        });

        let mut cfg = KairaConfig::default();
        cfg.enabled = true;
        cfg.base_url = format!("http://{addr}");
        cfg.cluster_nodes = vec!["kay-5090".into(), "local".into()];
        cfg.default_memory_id = "mem-macro".into();
        cfg.default_memory_part = "macro".into();
        let cfg = cfg.sanitize();

        let mems = fetch_memories(&cfg).expect("fetch_memories");
        assert_eq!(mems["items"][0]["id"], "mem-macro");
        let ress = fetch_research(&cfg).expect("fetch_research");
        assert_eq!(ress["items"][0]["id"], "res-1");

        // Disabled config must NOT make any HTTP request
        let mut cfg_off = cfg.clone();
        cfg_off.enabled = false;
        assert!(fetch_memories(&cfg_off).is_err());

        let msgs = vec![json!({ "role": "user", "content": "Test" })];
        let mut seen_ticks = Vec::new();
        let res = chat_sse(&cfg, &msgs, true, "aegis.toml", "aegis-test-1", None, Some(2));
        assert!(res.ok);
        assert_eq!(res.meta["node_name"], "kay-5090");
        assert_eq!(res.meta["node_local"], false);
        assert_eq!(res.web_queries, vec!["NVDA earnings"]);

        let req_raw = captured_chat.lock().unwrap().clone();
        assert!(req_raw.contains("\"cluster_nodes\":[\"kay-5090\",\"local\"]"));
        assert!(req_raw.contains("\"memory\":{\"id\":\"mem-macro\",\"part\":\"macro\"}"));

        // Verifica hook progress su stream
        let sse = "data: {\"tool\":{\"name\":\"web_search\",\"args\":{\"query\":\"BTC ETF\"}}}\n\ndata: {\"kaira\":{\"node_name\":\"local\",\"node_local\":true,\"tok_s\":45.0}}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"ciao\"}}]}\n\ndata: [DONE]\n\n";
        let _ = parse_sse_stream_with_hooks(Cursor::new(sse.as_bytes()), None, None, |t| seen_ticks.push(t.clone()));
        assert!(seen_ticks.iter().any(|t| t.phase == "web_search" && t.current_query.as_deref() == Some("BTC ETF")));
        assert!(seen_ticks.iter().any(|t| t.phase == "generating" && t.node_name.as_deref() == Some("local")));

        let _ = srv.join();
    }

    #[test]
    fn cooperative_cancel_stops_slow_sse_without_hanging() {
        use std::io::{Read, Write};
        use std::net::TcpListener;

        let listener = TcpListener::bind("127.0.0.1:0").expect("bind cancel mock");
        let addr = listener.local_addr().unwrap();
        let srv = std::thread::spawn(move || {
            if let Ok((mut sock, _)) = listener.accept() {
                let mut buf = [0u8; 2048];
                let _ = sock.read(&mut buf);
                let headers = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\ndata: {\"choices\":[{\"delta\":{\"content\":\"inizio\"}}]}\n\n";
                let _ = sock.write_all(headers.as_bytes());
                let _ = sock.flush();
                std::thread::sleep(Duration::from_millis(2500));
            }
        });

        let ag = http_agent(1);
        let resp = ag.post(&format!("http://{addr}/api/chat")).send_json(json!({ "test": true })).unwrap();
        let cancel = std::sync::Arc::new(AtomicBool::new(false));
        let cancel_bg = cancel.clone();
        std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(150));
            cancel_bg.store(true, Ordering::SeqCst);
        });
        let started = Instant::now();
        let res = parse_sse_stream_with_hooks(
            BufReader::new(resp.into_reader()),
            Some(&cancel),
            Some(Instant::now() + Duration::from_secs(5)),
            |_| {},
        );
        assert!(res.cancelled);
        assert!(!res.ok);
        assert!(started.elapsed() < Duration::from_secs(2));
        let _ = srv.join();
    }

    #[test]
    fn veto_audit_evaluates_5d_and_20d_returns() {
        use crate::config::Settings;
        use crate::data::{Candle, Series};
        let base_day = crate::data::date_to_day("2024-01-02").unwrap();
        let make_series = |sym: &str, step: f64| -> Series {
            let candles = (0..300)
                .map(|i| {
                    let px = 100.0 + (i as f64) * step;
                    Candle { day: base_day + i as i64, open: px, high: px + 1.0, low: px - 1.0, close: px, volume: 100_000.0, div: 0.0, adj: 1.0 }
                })
                .collect();
            Series { symbol: sym.into(), candles, currency: "USD".into(), expires: 0 }
        };
        let mut st = Settings::default();
        st.universe.benchmark = "SPY".into();
        st.universe.symbols = vec!["NVDA".into()];
        let pn = crate::panel::build(&[make_series("SPY", 0.5), make_series("NVDA", 1.0)], &st).expect("panel build");
        let nvda_idx = pn.index_of("NVDA").unwrap();
        let day0 = crate::data::day_to_date(pn.days[250]);
        let p0 = pn.quoted(nvda_idx, 250, pn.close[nvda_idx][250]);
        let p5_exp = pn.quoted(nvda_idx, 255, pn.close[nvda_idx][255]) / p0 - 1.0;
        let p20_exp = pn.quoted(nvda_idx, 270, pn.close[nvda_idx][270]) / p0 - 1.0;

        let mut entries = vec![VetoAuditEntry {
            id: "aegis.toml-NVDA-1".into(),
            market: "aegis.toml".into(),
            symbol: "NVDA".into(),
            issued_epoch: 1000,
            issued_date: day0,
            price_at_veto: Some(p0),
            thesis: "Test veto".into(),
            overridden: false,
            override_reason: None,
            ret_5d: None,
            ret_20d: None,
            evaluated_at: None,
        }];
        let changed = evaluate_veto_audit_entries(&mut entries, "aegis.toml", Some(&pn), 2000);
        assert!(changed);
        assert!((entries[0].ret_5d.unwrap() - p5_exp).abs() < 1e-9);
        assert!((entries[0].ret_20d.unwrap() - p20_exp).abs() < 1e-9);
        assert_eq!(entries[0].evaluated_at, Some(2000));
    }
}

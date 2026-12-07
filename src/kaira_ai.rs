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
        }
    }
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
        self
    }
}

static CFG_LOCK: Mutex<()> = Mutex::new(());
static RUNNING: AtomicBool = AtomicBool::new(false);
static REQ_SEQ: AtomicU64 = AtomicU64::new(1);
static STATE: OnceLock<Mutex<MindState>> = OnceLock::new();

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

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(default)]
struct MindState {
    latest_insight: Option<Value>,
    history: Vec<Value>,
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

fn mind_state() -> &'static Mutex<MindState> {
    STATE.get_or_init(|| {
        let mut st: MindState = std::fs::read_to_string(STATE_FILE)
            .ok()
            .and_then(|t| serde_json::from_str(&t).ok())
            .unwrap_or_default();
        if st.latest_insight.as_ref().is_some_and(|v| !is_valid_insight(v)) {
            st.latest_insight = None;
        }
        st.history.retain(is_valid_insight);
        st.history.truncate(12);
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

pub struct SseResult {
    pub ok: bool,
    pub error: Option<String>,
    pub text: String,
    pub web_queries: Vec<String>,
    pub sources: Vec<Value>,
    pub meta: Value,
}

pub fn parse_sse_stream<R: BufRead>(reader: R) -> SseResult {
    let mut content = String::new();
    let mut web_queries: Vec<String> = Vec::new();
    let mut sources: Vec<Value> = Vec::new();
    let mut meta = serde_json::Map::new();
    let mut stream_err: Option<String> = None;
    let mut cancelled = false;

    for line in reader.lines().map_while(Result::ok) {
        let tr = line.trim();
        if tr.is_empty() || !tr.starts_with("data:") {
            continue;
        }
        let data = tr[5..].trim();
        if data.is_empty() {
            continue;
        }
        if data == "[DONE]" {
            break;
        }
        let Ok(evt) = serde_json::from_str::<Value>(data) else {
            continue;
        };
        if let Some(chunk) = evt["choices"][0]["delta"]["content"].as_str() {
            content.push_str(chunk);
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
                    if !qs.is_empty() && !web_queries.contains(&qs) {
                        web_queries.push(qs);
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
    }

    let text = content.trim().to_string();
    sources.truncate(12);
    SseResult {
        ok: !text.is_empty() && !cancelled,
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
        error: None,
        text,
        web_queries: Vec::new(),
        sources: Vec::new(),
        meta: json!({ "via": "openai_compat" }),
    })
}

fn chat_sse(cfg: &KairaConfig, messages: &[Value], use_web: bool, chat_id: &str) -> SseResult {
    let ag = http_agent(cfg.timeout_seconds);
    let req_id = next_request_id();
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

    let mut req = ag
        .post(&format!("{}/api/chat", cfg.base_url))
        .set("Accept", "text/event-stream")
        .set("Content-Type", "application/json");
    if !cfg.api_key.is_empty() {
        req = req.set("Authorization", &format!("Bearer {}", cfg.api_key));
    }
    match req.send_json(payload)
    {
        Ok(resp) => {
            let res = parse_sse_stream(BufReader::new(resp.into_reader()));
            if !res.text.is_empty() || res.error.is_some() {
                return res;
            }
        }
        Err(ureq::Error::Status(code, _)) if code == 404 || code == 405 => {
            if let Some(fb) = fallback_openai_chat(cfg, &cfg.base_url, messages, cfg.max_tokens) {
                return fb;
            }
        }
        Err(_) => {}
    }

    if let Some(fb) = fallback_openai_chat(cfg, &cfg.engine_fallback_url, messages, cfg.max_tokens) {
        return fb;
    }
    if let Some(fb) = fallback_openai_chat(cfg, &cfg.base_url, messages, cfg.max_tokens) {
        return fb;
    }

    SseResult {
        ok: false,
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

    let started = Instant::now();
    let msgs = build_market_prompt(trigger_reason, focus_symbol, question, &ctx);
    let effective_web = use_web.unwrap_or_else(|| cfg.web_search && status["webSearchReady"].as_bool().unwrap_or(true));
    let resp = chat_sse(&cfg, &msgs, effective_web, market_file);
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
        st.last_run_epoch = now_epoch();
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

    let insight = json!({
        "timestamp": chrono::Utc::now().to_rfc3339(),
        "epoch": now_epoch(),
        "mercato": market_file,
        "trigger": trigger_reason,
        "model": model_name,
        "web_used": effective_web,
        "web_queries": resp.web_queries,
        "elapsed_s": (started.elapsed().as_secs_f64() * 100.0).round() / 100.0,
        "tok_s": resp.meta["tok_s"],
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
        st.latest_insight = Some(insight.clone());
        st.last_error = None;
        st.consecutive_failures = 0;
        st.backoff_until_epoch = 0;
        st.last_run_epoch = now_epoch();
        st.last_regime_seen = ctx["regime"].as_str().map(String::from);
        st.history.insert(0, insight.clone());
        st.history.truncate(12);
        persist_state(&st);
    }

    json!({ "ok": true, "insight": insight, "kairaStatus": status })
}

pub fn active_vetoes() -> Vec<Value> {
    let cfg = load_config();
    if !cfg.enabled {
        return Vec::new();
    }
    let st = mind_state().lock().unwrap_or_else(|e| e.into_inner());
    let Some(ins) = st.latest_insight.as_ref() else {
        return Vec::new();
    };
    let age = now_epoch() - ins["epoch"].as_i64().unwrap_or(0);
    if age < 0 || age as u64 > cfg.insight_ttl_seconds {
        return Vec::new();
    }
    ins["symbol_insights"]
        .as_array()
        .into_iter()
        .flatten()
        .filter(|s| s["veto_buy"].as_bool().unwrap_or(false) || s["bias"].as_str() == Some("VETO"))
        .cloned()
        .collect()
}

pub fn should_auto_trigger(regime: &str, tensione: u64, n_spikes: usize) -> Option<String> {
    let cfg = load_config();
    if !cfg.enabled || !cfg.auto_in_bot_cycle || RUNNING.load(Ordering::SeqCst) {
        return None;
    }
    let st = mind_state().lock().unwrap_or_else(|e| e.into_inner());
    let now = now_epoch();
    if st.backoff_until_epoch > now {
        return None;
    }
    let elapsed = if st.last_run_epoch > 0 {
        (now - st.last_run_epoch).max(0) as u64
    } else {
        u64::MAX
    };
    if elapsed >= cfg.event_cooldown_seconds {
        if let Some(prev) = st.last_regime_seen.as_deref() {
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

pub fn status_json(probe_now: bool) -> Value {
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
    json!({
        "enabled": cfg.enabled,
        "running": RUNNING.load(Ordering::SeqCst),
        "config": config_public_json(&cfg),
        "status": status,
        "lastError": guard.last_error,
        "consecutiveFailures": guard.consecutive_failures,
        "backoffRemainingSeconds": (guard.backoff_until_epoch - now_epoch()).max(0),
        "latestInsight": guard.latest_insight,
        "history": guard.history.iter().take(6).collect::<Vec<_>>(),
        "historyCount": guard.history.len(),
        "activeVetoes": active_vetoes_from(&guard, &cfg),
    })
}

fn active_vetoes_from(st: &MindState, cfg: &KairaConfig) -> Vec<Value> {
    if !cfg.enabled {
        return Vec::new();
    }
    let Some(ins) = st.latest_insight.as_ref() else {
        return Vec::new();
    };
    let age = now_epoch() - ins["epoch"].as_i64().unwrap_or(0);
    if age < 0 || age as u64 > cfg.insight_ttl_seconds {
        return Vec::new();
    }
    ins["symbol_insights"]
        .as_array()
        .into_iter()
        .flatten()
        .filter(|s| s["veto_buy"].as_bool().unwrap_or(false) || s["bias"].as_str() == Some("VETO"))
        .cloned()
        .collect()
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
        let st = MindState {
            latest_insight: Some(json!({
                "epoch": now_epoch(),
                "executive_briefing": "Testo valido di almeno venti caratteri.",
                "symbol_insights": [
                    { "symbol": "NVDA", "bias": "VETO", "veto_buy": true, "score": -0.8, "thesis": "Export ban" },
                    { "symbol": "AAPL", "bias": "BULLISH", "veto_buy": false, "score": 0.6, "thesis": "Buyback" }
                ]
            })),
            ..Default::default()
        };
        let v = active_vetoes_from(&st, &cfg);
        assert_eq!(v.len(), 1);
        assert_eq!(v[0]["symbol"], "NVDA");

        let st_old = MindState {
            latest_insight: Some(json!({
                "epoch": now_epoch() - 1200,
                "executive_briefing": "Testo valido ma scaduto da venti minuti.",
                "symbol_insights": [{ "symbol": "NVDA", "bias": "VETO", "veto_buy": true }]
            })),
            ..Default::default()
        };
        assert!(active_vetoes_from(&st_old, &cfg).is_empty());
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
}

//! Modulo notifiche esterne opt-in (ispirato a Freqtrade / OctoBot / Hummingbot).
//! Supporta Webhook HTTP POST JSON (generico o Discord) e Telegram Bot API.
//!
//! Sicurezza e comportamento:
//! - Disattivato di default: si abilita solo creando/configurando `notifiche_aegis.json`
//!   (file locale ignorato da git; mai committare webhook URL o token Telegram).
//! - Non bloccante e tollerante ai guasti: timeout breve (4s), rate-limit anti-spam,
//!   un eventuale errore di rete non interrompe mai il ciclo del bot né gli ordini.

use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::path::Path;
use std::sync::Mutex;
use std::time::{Duration, Instant};

const NOTIFY_FILE: &str = "notifiche_aegis.json";

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(default)]
pub struct NotifyConfig {
    /// Abilita l'invio delle notifiche esterne (default: false).
    pub enabled: bool,
    /// URL Webhook generico JSON o Discord (se contiene `discord.com/api/webhooks` usa formato embed/content).
    pub webhook_url: String,
    /// Token bot Telegram (opzionale; usare solo in file locale non versionato).
    pub telegram_token: String,
    /// Chat ID Telegram destinatario.
    pub telegram_chat_id: String,
    /// Intervallo minimo in secondi tra due notifiche dello stesso tipo (anti-spam).
    pub min_interval_sec: u64,
    /// Invia avviso quando il bot prepara nuove proposte di ordini reali.
    pub on_proposals: bool,
    /// Invia avviso critico all'attivazione del Kill-Switch.
    pub on_kill_switch: bool,
    /// Invia avviso quando scatta il Crash Guard.
    pub on_crash_guard: bool,
    /// Invia avviso su errori operativi del ciclo/broker.
    pub on_errors: bool,
    /// Invia avviso al completamento di un nuovo studio (`aegis simula`).
    pub on_study: bool,
    /// Invia avviso su spike di mercato o notizie critiche rilevate dal Radar.
    pub on_market_spikes: bool,
    /// Invia avviso quando KAIRA AI segnala un cambio bearish o un veto operativo.
    pub on_ai_alerts: bool,
}

impl Default for NotifyConfig {
    fn default() -> Self {
        Self {
            enabled: false,
            webhook_url: String::new(),
            telegram_token: String::new(),
            telegram_chat_id: String::new(),
            min_interval_sec: 60,
            on_proposals: true,
            on_kill_switch: true,
            on_crash_guard: true,
            on_errors: true,
            on_study: false,
            on_market_spikes: true,
            on_ai_alerts: true,
        }
    }
}

#[allow(dead_code)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum EventKind {
    Proposals,
    KillSwitch,
    CrashGuard,
    Error,
    Study,
    MarketSpike,
    AiAlert,
}

impl EventKind {
    pub fn as_str(self) -> &'static str {
        match self {
            EventKind::Proposals => "proposte",
            EventKind::KillSwitch => "kill_switch",
            EventKind::CrashGuard => "crash_guard",
            EventKind::Error => "errore",
            EventKind::Study => "studio",
            EventKind::MarketSpike => "spike",
            EventKind::AiAlert => "ai_alert",
        }
    }

    pub fn label(self) -> &'static str {
        match self {
            EventKind::Proposals => "Nuove proposte ordini",
            EventKind::KillSwitch => "KILL-SWITCH ATTIVATO",
            EventKind::CrashGuard => "CRASH GUARD ATTIVATO",
            EventKind::Error => "Errore operativo",
            EventKind::Study => "Nuovo studio completato",
            EventKind::MarketSpike => "SPIKE DI MERCATO / NEWS CRITICA",
            EventKind::AiAlert => "ALLERTA KAIRA AI",
        }
    }
}

static LAST_SENT: std::sync::OnceLock<Mutex<HashMap<String, Instant>>> = std::sync::OnceLock::new();

pub fn load_config() -> NotifyConfig {
    let p = Path::new(NOTIFY_FILE);
    std::fs::read_to_string(p).ok().and_then(|t| serde_json::from_str(&t).ok()).unwrap_or_default()
}

pub fn should_send(cfg: &NotifyConfig, kind: EventKind) -> bool {
    if !cfg.enabled {
        return false;
    }
    match kind {
        EventKind::Proposals => cfg.on_proposals,
        EventKind::KillSwitch => cfg.on_kill_switch,
        EventKind::CrashGuard => cfg.on_crash_guard,
        EventKind::Error => cfg.on_errors,
        EventKind::Study => cfg.on_study,
        EventKind::MarketSpike => cfg.on_market_spikes,
        EventKind::AiAlert => cfg.on_ai_alerts,
    }
}

pub fn format_webhook_payload(webhook_url: &str, kind: EventKind, market: &str, msg: &str) -> Value {
    let title = format!("[AEGIS | {}] {}", market.to_uppercase(), kind.label());
    if webhook_url.contains("discord.com/api/webhooks") || webhook_url.contains("discordapp.com/api/webhooks") {
        let color = match kind {
            EventKind::KillSwitch | EventKind::Error => 0xE53935,
            EventKind::CrashGuard | EventKind::MarketSpike => 0xFB8C00,
            EventKind::Proposals => 0x8E24AA,
            EventKind::Study => 0x1E88E5,
            EventKind::AiAlert => 0x8B5CF6,
        };
        json!({
            "content": format!("**{}**", title),
            "embeds": [{
                "title": title,
                "description": msg,
                "color": color
            }]
        })
    } else {
        json!({
            "source": "AEGIS",
            "event": kind.as_str(),
            "title": title,
            "market": market,
            "message": msg,
            "timestamp": crate::bot::now_ts()
        })
    }
}

pub fn format_telegram_payload(chat_id: &str, kind: EventKind, market: &str, msg: &str) -> Value {
    json!({
        "chat_id": chat_id,
        "text": format!("[AEGIS | {}] {}\n{}", market.to_uppercase(), kind.label(), msg),
        "disable_web_page_preview": true
    })
}

/// Consente solo URL HTTPS (oppure HTTP esclusivamente su localhost/127.0.0.1 con delimitatore di host).
pub fn is_safe_webhook_url(url: &str) -> bool {
    let u = url.trim().to_lowercase();
    if u.starts_with("https://") {
        return true;
    }
    for prefix in ["http://127.0.0.1", "http://localhost"] {
        if let Some(rest) = u.strip_prefix(prefix) {
            if rest.is_empty() || rest.starts_with(':') || rest.starts_with('/') {
                return true;
            }
        }
    }
    false
}

/// Formatta un errore HTTP senza mai includere l'URL (evita leak di token Telegram o webhook Discord).
fn safe_http_err(e: &ureq::Error) -> String {
    match e {
        ureq::Error::Status(code, _) => format!("HTTP {code}"),
        ureq::Error::Transport(t) => format!("errore di rete ({:?})", t.kind()),
    }
}

/// Invia una notifica esterna se abilitata e non bloccata dal rate-limit.
/// Il Kill-Switch bypassa sempre il rate-limit per garantire consegna immediata.
pub fn send_event(kind: EventKind, market: &str, msg: &str) {
    let cfg = load_config();
    if !should_send(&cfg, kind) {
        return;
    }
    if kind != EventKind::KillSwitch && cfg.min_interval_sec > 0 {
        let map = LAST_SENT.get_or_init(|| Mutex::new(HashMap::new()));
        if let Ok(mut guard) = map.lock() {
            let key = format!("{}:{}", kind.as_str(), market);
            let now = Instant::now();
            if let Some(prev) = guard.get(&key) {
                if now.duration_since(*prev) < Duration::from_secs(cfg.min_interval_sec) {
                    return;
                }
            }
            guard.insert(key, now);
        }
    }
    let agent = ureq::AgentBuilder::new().timeout(Duration::from_secs(4)).build();
    if !cfg.webhook_url.trim().is_empty() && is_safe_webhook_url(&cfg.webhook_url) {
        let payload = format_webhook_payload(&cfg.webhook_url, kind, market, msg);
        let _ = agent.post(cfg.webhook_url.trim()).send_json(payload);
    }
    if !cfg.telegram_token.trim().is_empty() && !cfg.telegram_chat_id.trim().is_empty() {
        let url = format!("https://api.telegram.org/bot{}/sendMessage", cfg.telegram_token.trim());
        let payload = format_telegram_payload(cfg.telegram_chat_id.trim(), kind, market, msg);
        let _ = agent.post(&url).send_json(payload);
    }
}

/// Stato sanitizzato delle notifiche per la GUI (non espone mai URL webhook o token Telegram).
pub fn status_json() -> Value {
    let cfg = load_config();
    json!({
        "abilitate": cfg.enabled,
        "haWebhook": !cfg.webhook_url.trim().is_empty(),
        "haTelegram": !cfg.telegram_token.trim().is_empty() && !cfg.telegram_chat_id.trim().is_empty(),
        "intervalloMinSec": cfg.min_interval_sec,
        "file": NOTIFY_FILE
    })
}

/// Invia una notifica di prova sincrona (per il pulsante di test in GUI) e restituisce esito leggibile.
pub fn send_test(market: &str) -> Result<String, String> {
    let cfg = load_config();
    if !cfg.enabled {
        return Err(format!("Notifiche disattivate: crea/abilita `{NOTIFY_FILE}` con `\"enabled\": true`."));
    }
    let has_wh = !cfg.webhook_url.trim().is_empty();
    let has_tg = !cfg.telegram_token.trim().is_empty() && !cfg.telegram_chat_id.trim().is_empty();
    if !has_wh && !has_tg {
        return Err(format!("Nessun canale configurato in `{NOTIFY_FILE}` (webhook_url o telegram_token/chat_id)."));
    }
    let agent = ureq::AgentBuilder::new().timeout(Duration::from_secs(5)).build();
    let mut sent = Vec::new();
    if has_wh {
        if !is_safe_webhook_url(&cfg.webhook_url) {
            return Err("Webhook rifiutato: sono ammessi solo URL https:// (o http://127.0.0.1 per test locali).".into());
        }
        let payload = format_webhook_payload(&cfg.webhook_url, EventKind::Study, market, "Notifica di prova da AEGIS: canale operativo.");
        agent.post(cfg.webhook_url.trim()).send_json(payload).map_err(|e| format!("Webhook fallito: {}", safe_http_err(&e)))?;
        sent.push("Webhook");
    }
    if has_tg {
        let url = format!("https://api.telegram.org/bot{}/sendMessage", cfg.telegram_token.trim());
        let payload = format_telegram_payload(cfg.telegram_chat_id.trim(), EventKind::Study, market, "Notifica di prova da AEGIS: canale operativo.");
        agent.post(&url).send_json(payload).map_err(|e| format!("Telegram fallito: {}", safe_http_err(&e)))?;
        sent.push("Telegram");
    }
    Ok(format!("Notifica di prova inviata via {}.", sent.join(" + ")))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn default_config_is_disabled() {
        let cfg = NotifyConfig::default();
        assert!(!cfg.enabled);
        assert!(!should_send(&cfg, EventKind::KillSwitch));
        let mut enabled = cfg.clone();
        enabled.enabled = true;
        assert!(should_send(&enabled, EventKind::MarketSpike));
        let p = format_webhook_payload("https://discord.com/api/webhooks/1/2", EventKind::MarketSpike, "usa", "Spike rilevato");
        assert_eq!(p["embeds"][0]["color"], 0xFB8C00);
    }

    #[test]
    fn discord_and_generic_payloads_format_cleanly() {
        let d = format_webhook_payload(
            "https://discord.com/api/webhooks/123/abc",
            EventKind::KillSwitch,
            "europa",
            "Ordini annullati",
        );
        assert!(d["embeds"].is_array());
        assert_eq!(d["embeds"][0]["description"], "Ordini annullati");

        let g = format_webhook_payload("https://example.local/hook", EventKind::Proposals, "usa", "2 proposte pronte");
        assert_eq!(g["source"], "AEGIS");
        assert_eq!(g["event"], "proposte");
        assert_eq!(g["market"], "usa");
    }

    #[test]
    fn telegram_payload_contains_chat_and_text() {
        let t = format_telegram_payload("99999", EventKind::CrashGuard, "europa", "Esposizione al 20%");
        assert_eq!(t["chat_id"], "99999");
        assert!(t["text"].as_str().unwrap().contains("CRASH GUARD"));
    }

    #[test]
    fn webhook_url_guard_enforces_https_or_localhost() {
        assert!(is_safe_webhook_url("https://discord.com/api/webhooks/123/abc"));
        assert!(is_safe_webhook_url("http://127.0.0.1:9000/hook"));
        assert!(is_safe_webhook_url("http://localhost/hook"));
        assert!(!is_safe_webhook_url("http://localhost.evil.com/hook"));
        assert!(!is_safe_webhook_url("http://127.0.0.1.evil.com/hook"));
        assert!(!is_safe_webhook_url("http://evil.example.com/hook"));
        assert!(!is_safe_webhook_url("file:///C:/Windows/win.ini"));
    }
}

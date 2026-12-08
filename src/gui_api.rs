//! Dati aggiuntivi per l'interfaccia grafica: modalita' SIMULAZIONE/REALE, stime statistiche per titolo
//! (come le "Stime" di BotMercati), mercato live (indici e posizioni del bot), notizie in tempo reale,
//! impostazioni modificabili dalla pagina, backup dei file di stato e storico dei backtest.

use crate::analysis::sym_stats;
use crate::config::Settings;
use crate::data::day_to_date;
use crate::panel::{f, Panel};
use crate::prob::{price_quantile, prob_above};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::{Duration, Instant};

// ---------------------------------------------------------------- modalita' SIMULAZIONE / REALE

const MODE_FILE: &str = "aegis_modo.json";

/// Modalita' generale scelta con l'interruttore in alto: "simulazione" (predefinita) o "reale".
/// In SIMULAZIONE il bot non prepara ordini per i conti veri e nessun ordine puo' essere inviato.
pub fn mode() -> String {
    let v: Value = std::fs::read_to_string(MODE_FILE).ok().and_then(|t| serde_json::from_str(&t).ok()).unwrap_or(Value::Null);
    if v["modo"] == "reale" { "reale".into() } else { "simulazione".into() }
}

pub fn is_real() -> bool {
    mode() == "reale"
}

static MODE_LOCK: Mutex<()> = Mutex::new(());
static BT_LOCK: Mutex<()> = Mutex::new(());

pub fn set_mode(m: &str) -> Result<(), String> {
    if m != "reale" && m != "simulazione" {
        return Err("modalita' non valida".into());
    }
    let _g = MODE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let data = json!({ "modo": m, "dal": crate::bot::now_ts() }).to_string();
    write_atomic_str(Path::new(MODE_FILE), &data)
}

// ---------------------------------------------------------------- stime per titolo

fn bars(pn: &Panel, s: usize) -> Vec<usize> {
    (0..pn.n_days()).filter(|&t| pn.has_bar(s, t)).collect()
}

/// Stime statistiche (dal passato, non previsioni) per i titoli richiesti presenti nel pannello.
pub fn estimates(pn: &Panel, st: &Settings, syms: &[String]) -> Value {
    let mut out = Vec::new();
    let mut missing = Vec::new();
    for sym in syms {
        let Some(s) = pn.index_of(sym) else {
            missing.push(sym.clone());
            continue;
        };
        let b = bars(pn, s);
        if b.len() < 30 {
            missing.push(sym.clone());
            continue;
        }
        let t = *b.last().unwrap();
        let c = |k: usize| pn.close[s][b[k]];
        let n = b.len();
        let ret = |k: usize| if n > k { c(n - 1) / c(n - 1 - k) - 1.0 } else { f64::NAN };
        let ss = sym_stats(pn, st, s, t);
        let fe = &pn.feat[s][t];
        let px = c(n - 1);
        let q = |v: f64| pn.quoted(s, t, v);
        // media a 200 sedute e sua pendenza in 20 sedute
        let sma = |end: usize| -> f64 {
            if end + 1 < 200 {
                return f64::NAN;
            }
            (end + 1 - 200..=end).map(c).sum::<f64>() / 200.0
        };
        let (sma_now, sma_prev) = (sma(n - 1), if n > 20 { sma(n - 21) } else { f64::NAN });
        let above = sma_now.is_finite().then(|| px > sma_now);
        let slope = if sma_now.is_finite() && sma_prev.is_finite() { sma_now / sma_prev - 1.0 } else { f64::NAN };
        let k0 = n.saturating_sub(252);
        let hi52 = (k0..n).map(|k| pn.high[s][b[k]] / pn.adj(s, b[k])).filter(|x| x.is_finite()).fold(f64::MIN, f64::max);
        let lo52 = (k0..n).map(|k| pn.low[s][b[k]] / pn.adj(s, b[k])).filter(|x| x.is_finite()).fold(f64::MAX, f64::min);
        let range = |days: f64| {
            json!({
                "low95": q(price_quantile(px, ss.nu, ss.sigma, days, 0.025)), "low68": q(price_quantile(px, ss.nu, ss.sigma, days, 0.16)),
                "high68": q(price_quantile(px, ss.nu, ss.sigma, days, 0.84)), "high95": q(price_quantile(px, ss.nu, ss.sigma, days, 0.975)),
                "pSu": prob_above(px, px, ss.nu, ss.sigma, days),
            })
        };
        let (m1, m3, m6, m12) = (ret(21), ret(63), ret(126), ret(252));
        let rsi = fe[f::RSI14];
        let dd = fe[f::DD252];
        // semaforo: trend (media a 200) + momentum + probabilita' del modello
        let mut score = 0i32;
        if above == Some(true) { score += 1 } else if above == Some(false) { score -= 1 }
        if m6.is_finite() { score += if m6 > 0.0 { 1 } else { -1 } }
        if ss.p_abs.is_finite() { score += if ss.p_abs > 0.55 { 1 } else if ss.p_abs < 0.45 { -1 } else { 0 } }
        let light = if score >= 2 { "green" } else if score <= -2 { "red" } else { "yellow" };
        let mut why: Vec<String> = Vec::new();
        match above {
            Some(true) => why.push("Prezzo sopra la media a 200 sedute: tendenza di fondo rialzista.".into()),
            Some(false) => why.push("Prezzo sotto la media a 200 sedute: tendenza di fondo ribassista.".into()),
            None => why.push("Storia troppo breve per la media a 200 sedute.".into()),
        }
        if rsi.is_finite() {
            if rsi >= 70.0 {
                why.push(format!("RSI {rsi:.0}: molto salito di recente (ipercomprato), possibili pause."));
            } else if rsi <= 30.0 {
                why.push(format!("RSI {rsi:.0}: molto sceso di recente (ipervenduto), possibili rimbalzi."));
            }
        }
        if dd.is_finite() && dd < -0.25 {
            why.push(format!("Lontano dai massimi dell'ultimo anno ({:.0}%).", dd * 100.0));
        }
        if ss.p_abs.is_finite() {
            why.push(format!(
                "Il modello stima {:.0}% di probabilità di rialzo a {} sedute e {:.0}% di fare meglio della metà dei titoli.",
                ss.p_abs * 100.0,
                st.model_horizon,
                ss.p_rel * 100.0
            ));
        }
        why.push(format!("Volatilità annua {:.0}%: in un mese il prezzo resta di solito (68%) nella fascia indicata.", ss.sigma * 100.0));
        let mc = crate::analysis::masters_checklist(pn, st, s, t);
        let ps = crate::analysis::position_sizing_guide(q(px), q(pn.atr[s][t]), st.capital, 0.01, st.costs.whole_shares);
        why.push(format!(
            "Checklist Maestri: Minervini Stage 2 {}/5 · Qualità Buffett/Munger {}/3 · VCP {:.2}{}.",
            mc.minervini_score,
            mc.buffett_quality,
            mc.vcp_ratio,
            if mc.vcp_ready { " (contrazione pronta)" } else { "" }
        ));
        if ps.shares > 0.0 {
            why.push(format!(
                "Position Sizing (rischio 1% su {:.0}): ~{} unità (peso {:.1}%), stop 2×ATR a {:.2} (-{:.1}%).",
                st.capital,
                crate::analysis::fmt_qty(ps.shares),
                ps.weight * 100.0,
                ps.stop_price,
                ps.stop_dist_pct * 100.0
            ));
        }
        for tr in &mc.traps {
            why.push(format!("Trappola rilevata — {tr}"));
        }
        out.push(json!({
            "maestri": { "minervini": mc.minervini_score, "buffett": mc.buffett_quality, "tudorSma200": mc.tudor_above_sma200, "vcpRatio": mc.vcp_ratio, "vcpReady": mc.vcp_ready },
            "sizing": { "azioni": ps.shares, "controvalore": ps.notional, "peso": ps.weight, "stop": ps.stop_price, "distanzaStopPct": ps.stop_dist_pct },
            "trappole": mc.traps,
            "simbolo": pn.syms[s], "data": day_to_date(pn.days[t]), "ultimo": q(px), "sopraMedia200": above, "pendenzaMedia200": slope,
            "mom1m": m1, "mom3m": m3, "mom6m": m6, "mom12m": m12, "rsi14": rsi, "atrPct": fe[f::ATR_PCT], "volAnnua": ss.sigma,
            "dalMassimo": dd, "min52": if lo52 < f64::MAX { Some(lo52) } else { None }, "max52": if hi52 > f64::MIN { Some(hi52) } else { None },
            "pSu": ss.p_abs, "pRel": ss.p_rel, "settimana": range(5.0), "mese": range(21.0), "luce": light, "spiegazioni": why,
        }));
    }
    json!({ "stime": out, "mancanti": missing, "orizzonte": st.model_horizon, "disponibili": pn.syms })
}

// ---------------------------------------------------------------- mercato live

const INDICES: &[(&str, &str)] = &[
    ("^GSPC", "S&P 500"),
    ("^IXIC", "Nasdaq"),
    ("^STOXX50E", "Euro Stoxx 50"),
    ("FTSEMIB.MI", "FTSE MIB"),
    ("^GDAXI", "DAX"),
    ("BTC-EUR", "Bitcoin"),
    ("ETH-EUR", "Ethereum"),
    ("EURUSD=X", "Euro / Dollaro"),
    ("GC=F", "Oro"),
    ("^VIX", "VIX (paura)"),
];

static CACHE: Mutex<Option<HashMap<String, (Instant, Value)>>> = Mutex::new(None);

fn cached(key: &str, max_age: Duration, fetch: impl FnOnce() -> Option<Value>) -> Option<Value> {
    if let Some((at, v)) = CACHE.lock().unwrap_or_else(|e| e.into_inner()).as_ref().and_then(|m| m.get(key)) {
        if at.elapsed() < max_age {
            return Some(v.clone());
        }
    }
    let v = fetch()?;
    let mut guard = CACHE.lock().unwrap_or_else(|e| e.into_inner());
    let map = guard.get_or_insert_with(HashMap::new);
    if map.len() >= 128 {
        map.retain(|_, (at, _)| at.elapsed() < Duration::from_secs(600));
        if map.len() >= 128 {
            map.clear();
        }
    }
    map.insert(key.to_string(), (Instant::now(), v.clone()));
    Some(v)
}

fn agent() -> ureq::Agent {
    ureq::AgentBuilder::new().timeout(Duration::from_secs(10)).build()
}

/// Indice Fear & Greed delle crypto (alternative.me), cache di 10 minuti.
fn fear_greed() -> Option<Value> {
    cached("fng", Duration::from_secs(600), || {
        let v: Value = agent().get("https://api.alternative.me/fng/?limit=1").call().ok()?.into_json().ok()?;
        let d = &v["data"][0];
        let val: f64 = d["value"].as_str()?.parse().ok()?;
        let lab = match d["value_classification"].as_str().unwrap_or("") {
            "Extreme Fear" => "paura estrema",
            "Fear" => "paura",
            "Neutral" => "neutrale",
            "Greed" => "avidità",
            "Extreme Greed" => "avidità estrema",
            x => x,
        };
        Some(json!({ "valore": val, "etichetta": lab }))
    })
}

fn quotes_parallel(syms: &[String]) -> HashMap<String, Value> {
    let out = Mutex::new(HashMap::new());
    std::thread::scope(|sc| {
        for chunk in syms.chunks(4) {
            let out = &out;
            sc.spawn(move || {
                for s in chunk {
                    if let Some(q) = crate::bot::quote(s) {
                        out.lock().unwrap_or_else(|e| e.into_inner()).insert(s.clone(), q);
                    }
                }
            });
        }
    });
    out.into_inner().unwrap_or_else(|e| e.into_inner())
}

fn row(sym: &str, name: &str, q: Option<&Value>) -> Value {
    let px = q.and_then(|q| q["prezzo"].as_f64());
    let prev = q.and_then(|q| q["chiusuraPrecedente"].as_f64());
    json!({
        "simbolo": sym, "nome": name, "prezzo": px, "variazione": match (px, prev) { (Some(a), Some(b)) if b > 0.0 => Some(a / b - 1.0), _ => None },
        "valuta": q.and_then(|q| q["valuta"].as_str()), "ora": q.and_then(|q| q["ora"].as_i64()), "aperto": q.and_then(|q| q["aperto"].as_bool()),
    })
}

/// Quotazioni live di un elenco di simboli (al massimo 40).
pub fn quotes_json(syms: &[String]) -> Value {
    let syms: Vec<String> = syms.iter().take(40).cloned().collect();
    let q = quotes_parallel(&syms);
    json!({ "quotazioni": syms.iter().map(|s| row(s, s, q.get(s))).collect::<Vec<_>>(), "ora": crate::bot::now_ts() })
}

/// Cambio ufficiale BCE EUR/USD (xml eurofxref), cache di 6 ore.
pub fn ecb_eur_usd() -> Value {
    cached("ecb_eur_usd", Duration::from_secs(21600), || {
        let xml = agent()
            .get("https://www.ecb.europa.eu/stats/eurofxref/eurofxref-daily.xml")
            .call()
            .ok()?
            .into_string()
            .ok()?;
        let as_of = xml
            .split("time='")
            .nth(1)
            .and_then(|s| s.split('\'').next())
            .map(String::from);
        let usd_line = xml.split("currency='USD'").nth(1)?;
        let rate_str = usd_line.split("rate='").nth(1)?.split('\'').next()?;
        let rate: f64 = rate_str.parse().ok()?;
        if !(rate.is_finite() && rate > 0.0) {
            return None;
        }
        Some(json!({
            "usdPerEur": (rate * 10000.0).round() / 10000.0,
            "eurPerUsd": ((1.0 / rate) * 10000.0).round() / 10000.0,
            "asOf": as_of,
            "fonte": "BCE"
        }))
    })
    .unwrap_or_else(|| json!({ "usdPerEur": Value::Null, "eurPerUsd": Value::Null, "asOf": Value::Null, "fonte": "N/D" }))
}

/// Earnings Risk Radar: individua trimestrali imminenti (entro 30 giorni) sui titoli del mercato/portafoglio.
pub fn upcoming_earnings(file: &str) -> Value {
    if file.to_lowercase().contains("crypto") {
        return json!({ "mercato": file, "earnings": [] });
    }
    cached(&format!("earnings|{file}"), Duration::from_secs(43200), || {
        let mut syms: Vec<String> = Vec::new();
        if let Some(rep) = crate::bot::read_report(Path::new(file)) {
            for p in rep["posizioni"].as_array().into_iter().flatten() {
                if let Some(s) = p["titolo"].as_str() {
                    if !syms.contains(&s.to_string()) {
                        syms.push(s.to_string());
                    }
                }
            }
        }
        if let Ok(st) = Settings::load(Path::new(file)) {
            for s in st.universe.symbols {
                if !syms.contains(&s) {
                    syms.push(s);
                }
            }
        }
        syms.truncate(12);
        let out = Mutex::new(Vec::<Value>::new());
        std::thread::scope(|sc| {
            for sym in &syms {
                let out = &out;
                sc.spawn(move || {
                    let ag = ureq::AgentBuilder::new().timeout(Duration::from_secs(4)).build();
                    let url = format!("https://query1.finance.yahoo.com/v10/finance/quoteSummary/{}?modules=calendarEvents", url_encode(sym));
                    let Ok(resp) = ag.get(&url).set("User-Agent", "Mozilla/5.0").call() else { return };
                    let Ok(v) = resp.into_json::<Value>() else { return };
                    let ts = v["quoteSummary"]["result"][0]["calendarEvents"]["earnings"]["earningsDate"][0]["raw"].as_i64();
                    if let Some(ed_ts) = ts {
                        let now = crate::bot::now_ts();
                        let days = (ed_ts - now) / 86400;
                        if (-1..=30).contains(&days) {
                            let d_str = chrono::DateTime::from_timestamp(ed_ts, 0)
                                .map(|dt| dt.format("%Y-%m-%d").to_string())
                                .unwrap_or_default();
                            out.lock().unwrap_or_else(|e| e.into_inner()).push(json!({
                                "titolo": sym,
                                "giorni": days.max(0),
                                "data": d_str,
                                "fonte": "Yahoo Finance"
                            }));
                        }
                    }
                });
            }
        });
        let mut rows = out.into_inner().unwrap_or_else(|e| e.into_inner());
        rows.sort_by_key(|r| r["giorni"].as_i64().unwrap_or(999));
        Some(json!({ "mercato": file, "earnings": rows }))
    })
    .unwrap_or_else(|| json!({ "mercato": file, "earnings": [] }))
}

/// Colonna "Mercato live": indici principali, posizioni del bot per mercato, Fear & Greed e cambio BCE EUR/USD.
pub fn market_live() -> Value {
    let markets = crate::markets();
    let mut per_market: Vec<(String, String, Vec<String>)> = Vec::new();
    for (name, file) in &markets {
        let pos: Vec<String> = crate::bot::read_report(Path::new(file))
            .and_then(|r| r["posizioni"].as_array().cloned())
            .unwrap_or_default()
            .iter()
            .filter_map(|p| p["titolo"].as_str().map(String::from))
            .take(15)
            .collect();
        per_market.push((name.clone(), file.clone(), pos));
    }
    let mut all: Vec<String> = INDICES.iter().map(|x| x.0.to_string()).collect();
    for (_, _, p) in &per_market {
        for s in p {
            if !all.contains(s) {
                all.push(s.clone());
            }
        }
    }
    let q = quotes_parallel(&all);
    let fg = std::thread::spawn(fear_greed);
    let fx = std::thread::spawn(ecb_eur_usd);
    json!({
        "indici": INDICES.iter().map(|(s, n)| row(s, n, q.get(*s))).collect::<Vec<_>>(),
        "mercati": per_market.iter().map(|(n, f, p)| json!({ "nome": n, "file": f, "posizioni": p.iter().map(|s| row(s, s, q.get(s))).collect::<Vec<_>>() })).collect::<Vec<_>>(),
        "fearGreed": fg.join().ok().flatten(),
        "eurUsd": fx.join().ok().unwrap_or(Value::Null),
        "ora": crate::bot::now_ts(),
    })
}

// ---------------------------------------------------------------- notizie in tempo reale

fn news_query(file: &str) -> &'static str {
    if file.contains("crypto") {
        "bitcoin criptovalute when:2d"
    } else if file.contains("europa") {
        "Piazza Affari borse europee when:2d"
    } else {
        "Wall Street borsa when:2d"
    }
}

fn url_encode(s: &str) -> String {
    s.bytes()
        .map(|b| if b.is_ascii_alphanumeric() || b"-_.~".contains(&b) { (b as char).to_string() } else if b == b' ' { "+".into() } else { format!("%{b:02X}") })
        .collect()
}

fn unescape(s: &str) -> String {
    let s = s.trim();
    let s = s.strip_prefix("<![CDATA[").and_then(|x| x.strip_suffix("]]>")).unwrap_or(s);
    s.replace("&lt;", "<").replace("&gt;", ">").replace("&quot;", "\"").replace("&#39;", "'").replace("&apos;", "'").replace("&nbsp;", " ").replace("&amp;", "&")
}

fn tag<'a>(item: &'a str, name: &str) -> Option<&'a str> {
    let open = format!("<{name}");
    let i = item.find(&open)?;
    let j = i + item[i..].find('>')? + 1;
    let k = j + item[j..].find(&format!("</{name}>"))?;
    Some(&item[j..k])
}

/// Elenco di notizie da un feed RSS (titolo, link, data, fonte).
pub fn parse_rss(xml: &str) -> Vec<Value> {
    xml.split("<item>")
        .skip(1)
        .filter_map(|it| {
            let it = it.split("</item>").next()?;
            let mut title = unescape(tag(it, "title")?);
            let source = tag(it, "source").map(unescape).unwrap_or_default();
            if !source.is_empty() {
                if let Some(x) = title.strip_suffix(&format!(" - {source}")) {
                    title = x.to_string();
                }
            }
            let link = unescape(tag(it, "link").unwrap_or(""));
            if !(link.starts_with("https://") || link.starts_with("http://")) {
                return None;
            }
            Some(json!({ "titolo": title, "link": link, "data": tag(it, "pubDate").map(unescape), "fonte": source }))
        })
        .collect()
}

/// Scarica e parsa un feed RSS finanziario generico con cache 5 minuti.
pub fn fetch_rss_url(url: &str, max_items: usize) -> Vec<Value> {
    cached(&format!("rssurl|{url}|{max_items}"), Duration::from_secs(300), || {
        let xml = agent().get(url).set("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)").call().ok()?.into_string().ok()?;
        let mut items = parse_rss(&xml);
        items.truncate(max_items);
        Some(json!(items))
    })
    .and_then(|v| v.as_array().cloned())
    .unwrap_or_default()
}

/// Esegue una query RSS su Google News (con cache di 5 minuti) e restituisce gli item grezzi.
pub fn news_query_rss(qy: &str, max_items: usize) -> Vec<Value> {
    cached(&format!("rss|{qy}|{max_items}"), Duration::from_secs(300), || {
        let url = format!("https://news.google.com/rss/search?q={}&hl=it&gl=IT&ceid=IT:it", url_encode(qy));
        let xml = agent().get(&url).set("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)").call().ok()?.into_string().ok()?;
        let mut items = parse_rss(&xml);
        items.truncate(max_items);
        Some(json!(items))
    })
    .and_then(|v| v.as_array().cloned())
    .unwrap_or_default()
}

/// Notizie di mercato in italiano (Google News), arricchite con categoria/severita'/sentiment, cache di 5 minuti.
pub fn news(file: &str) -> Result<Value, String> {
    let qy = news_query(file);
    let universe = Settings::load(Path::new(file)).map(|s| s.universe.symbols).unwrap_or_default();
    let v = cached(&format!("news|{qy}|{file}"), Duration::from_secs(300), || {
        let url = format!("https://news.google.com/rss/search?q={}&hl=it&gl=IT&ceid=IT:it", url_encode(qy));
        let xml = agent().get(&url).set("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)").call().ok()?.into_string().ok()?;
        let mut items = parse_rss(&xml);
        items.truncate(40);
        let enriched = crate::news_radar::enrich_news_items(&items, &universe);
        Some(json!({ "notizie": enriched, "ricerca": qy }))
    });
    v.ok_or_else(|| "notizie non disponibili (connessione a internet?)".to_string())
}

// ---------------------------------------------------------------- impostazioni modificabili

static TOML_LOCK: Mutex<()> = Mutex::new(());

fn write_atomic_str(path: &Path, content: &str) -> Result<(), String> {
    static SEQ: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    let seq = SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let tmp = path.with_extension(format!("tmp.{}.{seq}", std::process::id()));
    std::fs::write(&tmp, content).map_err(|e| e.to_string())?;
    std::fs::rename(&tmp, path).map_err(|e| {
        let _ = std::fs::remove_file(&tmp);
        e.to_string()
    })
}

/// Cambia `chiave = valore` nella sezione indicata del file TOML (sezione "" = inizio del file),
/// lasciando invariati commenti e resto del file. Se il file risultante non e' valido lo ripristina.
pub fn set_toml(path: &Path, section: &str, key: &str, val: &str) -> Result<(), String> {
    let _guard = TOML_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let old = std::fs::read_to_string(path).map_err(|e| e.to_string())?;
    let mut lines: Vec<String> = old.lines().map(String::from).collect();
    let mut cur = String::new();
    let mut done = false;
    let mut header_at: Option<usize> = if section.is_empty() { Some(0) } else { None };
    for (i, l) in lines.iter_mut().enumerate() {
        let tr = l.trim();
        if tr.starts_with('[') {
            cur = tr.trim_matches(|c| c == '[' || c == ']').trim().to_string();
            if cur == section && !tr.starts_with("[[") {
                header_at = Some(i + 1);
            }
            continue;
        }
        if cur == section && !done {
            if let Some((k, _)) = tr.split_once('=') {
                if k.trim() == key && !tr.starts_with('#') {
                    *l = format!("{key} = {val}");
                    done = true;
                }
            }
        }
    }
    if !done {
        let at = header_at.ok_or(format!("sezione [{section}] non trovata"))?;
        // all'inizio del file: dopo i commenti iniziali
        let at = if section.is_empty() { lines.iter().position(|l| !l.trim_start().starts_with('#')).unwrap_or(0) } else { at };
        lines.insert(at, format!("{key} = {val}"));
    }
    let mut txt = lines.join("\n");
    if old.ends_with('\n') {
        txt.push('\n');
    }
    write_atomic_str(path, &txt)?;
    if let Err(e) = Settings::load(path) {
        let _ = write_atomic_str(path, &old);
        return Err(format!("valore rifiutato: {e}"));
    }
    Ok(())
}

fn protections(st: &Settings) -> Vec<String> {
    let p = &st.params;
    let mut v = vec![
        format!("Titoli in portafoglio: al massimo {}", p.top_n),
        format!("Peso massimo per titolo: {:.0}%", p.max_weight * 100.0),
        format!("Esposizione massima: {:.0}% del capitale", p.max_exposure * 100.0),
    ];
    if p.cat_stop > 0.0 {
        v.push(format!("Stop anti-catastrofe: -{:.0}% dal prezzo medio di carico", p.cat_stop * 100.0));
    }
    if p.atr_stop_mult > 0.0 {
        v.push(format!("Trailing stop: massimo - {:.1} x ATR14", p.atr_stop_mult));
    }
    if p.lock_trigger > 0.0 {
        v.push(format!("Blocco guadagni: dopo +{:.0}% trailing a -{:.0}% dal massimo", p.lock_trigger * 100.0, p.lock_trail * 100.0));
    }
    if p.breakeven_trigger > 0.0 {
        v.push(format!("Trailing Breakeven: dopo +{:.0}% stop minimo in pari", p.breakeven_trigger * 100.0));
    }
    if p.vol_spike_cut > 0.0 {
        v.push(format!("Freno spike volatilita': taglio esposizione -{:.0}% su picco Vol10/Vol60", p.vol_spike_cut * 100.0));
    }
    if p.stop_cooldown_days > 0 {
        v.push(format!("Cooldown post-stop: {} sedute prima di rientrare", p.stop_cooldown_days));
    }
    if p.stoploss_guard_n > 0 {
        v.push(format!("StoplossGuard: pausa dopo {} stop ravvicinati", p.stoploss_guard_n));
    }
    if p.hrp_blend > 0.0 {
        v.push(format!("HRP Blend: {:.0}% pesi gerarchici di rischio", p.hrp_blend * 100.0));
    }
    if p.crash_guard {
        v.push(format!("Crash guard: indice -{:.0}% in 10 sedute -> esposizione {:.0}%", p.crash_drop * 100.0, p.crash_expo * 100.0));
    }
    if p.dd_brake > 0.0 {
        v.push(format!("Freno drawdown: oltre -{:.0}% esposizione dimezzata", p.dd_brake * 100.0));
    }
    if p.use_regime {
        v.push(format!(
            "Regime di mercato: esposizione {:.0}% in fase neutrale, {:.0}% difensiva, {:.0}% in crisi",
            p.exp_neutral * 100.0,
            p.exp_risk_off * 100.0,
            p.exp_crisis * 100.0
        ));
    }
    v
}

pub fn settings_json(cfg: &Path) -> Result<Value, String> {
    let st = Settings::load(cfg)?;
    let accounts = crate::live::list_accounts(cfg);
    let first_acct = accounts
        .first()
        .map(|a| a.id.clone())
        .unwrap_or_else(|| crate::live::DEFAULT_ACCOUNT_ID.to_string());
    let live = crate::live::load_for(cfg, &first_acct);
    let limiti_tutti: Vec<Value> = accounts
        .iter()
        .map(|a| {
            let s = crate::live::load_for(cfg, &a.id);
            json!({
                "id": a.id, "nome": a.nome, "broker": s.broker, "attivo": s.attivo, "autoEsegui": s.auto_esegui,
                "budget": s.budget, "maxOrdine": s.max_ordine, "maxOrdiniGiorno": s.max_ordini_giorno,
                "autoLimiti": s.auto_limiti, "autoBudgetPct": s.auto_budget_pct, "autoMaxOrdinePct": s.auto_max_ordine_pct,
                "limitCollarBps": s.limit_collar_bps, "duplicateWindowSec": s.duplicate_window_sec,
                "maxPriceDevPct": s.max_price_dev_pct, "maxDataAgeDays": s.max_data_age_days,
                "maxDailyLossPct": s.max_daily_loss_pct
            })
        })
        .collect();
    let rep = crate::bot::read_report(cfg);
    Ok(json!({
        "file": cfg.to_string_lossy(), "capitale": st.capital, "valuta": if st.base_currency.is_empty() { "USD".to_string() } else { st.base_currency.to_uppercase() },
        "costi": { "commissionePct": st.costs.commission_pct, "commissioneMin": st.costs.commission_min, "commissioneMax": st.costs.commission_max, "slippageBps": st.costs.slippage_bps, "azioniIntere": st.costs.whole_shares },
        "tasse": { "attive": st.tax.enabled, "aliquota": st.tax.rate, "aliquotaDividendi": st.tax.dividend_rate, "anniZainetto": st.tax.loss_carry_years },
        "protezioni": protections(&st),
        "limiti": { "broker": live.broker, "budget": live.budget, "maxOrdine": live.max_ordine, "maxOrdiniGiorno": live.max_ordini_giorno, "autoLimiti": live.auto_limiti, "autoBudgetPct": live.auto_budget_pct, "autoMaxOrdinePct": live.auto_max_ordine_pct, "limitCollarBps": live.limit_collar_bps, "duplicateWindowSec": live.duplicate_window_sec, "maxPriceDevPct": live.max_price_dev_pct, "maxDataAgeDays": live.max_data_age_days, "maxDailyLossPct": live.max_daily_loss_pct },
        "limitiTutti": limiti_tutti,
        "fisco": rep.map(|r| json!({ "tasse": r["tasse"], "commissioni": r["commissioni"], "zainetto": r["zainetto"], "inizio": r["inizio"], "fine": r["fine"], "valuta": r["valuta"] })),
    }))
}

fn num_in(v: &Value, key: &str, lo: f64, hi: f64, label: &str) -> Result<f64, String> {
    let x = v[key].as_f64().ok_or(format!("{label}: valore mancante"))?;
    if !(lo..=hi).contains(&x) {
        return Err(format!("{label}: valore da {lo} a {hi}"));
    }
    Ok(x)
}

/// Salva una sezione delle impostazioni di un mercato.
pub fn save_settings(cfg: &Path, body: &Value) -> Result<(), String> {
    let v = &body["valori"];
    match body["sezione"].as_str().unwrap_or("") {
        "costi" => {
            let pct = num_in(v, "commissionePct", 0.0, 0.05, "Commissione percentuale")?;
            let min = num_in(v, "commissioneMin", 0.0, 100.0, "Commissione minima")?;
            let max = num_in(v, "commissioneMax", 0.0, 1000.0, "Commissione massima")?;
            if max > 0.0 && min > max {
                return Err(format!("Commissione minima ({min:.2}) non puo' superare la massima ({max:.2})"));
            }
            let slip = num_in(v, "slippageBps", 0.0, 500.0, "Slippage")?;
            set_toml(cfg, "costs", "commission_pct", &format!("{pct:?}"))?;
            set_toml(cfg, "costs", "commission_min", &format!("{min:?}"))?;
            set_toml(cfg, "costs", "commission_max", &format!("{max:?}"))?;
            set_toml(cfg, "costs", "slippage_bps", &format!("{slip:?}"))
        }
        "tasse" => {
            let on = v["attive"].as_bool().ok_or("Tasse attive: valore mancante")?;
            let rate = num_in(v, "aliquota", 0.0, 0.6, "Aliquota sulle plusvalenze")?;
            let div = num_in(v, "aliquotaDividendi", 0.0, 0.6, "Aliquota sui dividendi")?;
            set_toml(cfg, "tax", "enabled", if on { "true" } else { "false" })?;
            set_toml(cfg, "tax", "rate", &format!("{rate:?}"))?;
            set_toml(cfg, "tax", "dividend_rate", &format!("{div:?}"))
        }
        "capitale" => {
            let c = num_in(v, "capitale", 100.0, 1e9, "Capitale")?;
            set_toml(cfg, "", "capital", &format!("{c:?}"))
        }
        "limiti" => {
            let acct_req = body["account"].as_str().or_else(|| v["account"].as_str());
            let acct = crate::live::resolve_account_id(cfg, acct_req, true)?;
            let budget = num_in(v, "budget", 0.0, 1e9, "Budget massimo")?;
            let max_ordine = num_in(v, "maxOrdine", 0.0, 1e9, "Importo massimo per ordine")?;
            let max_ordini_giorno = num_in(v, "maxOrdiniGiorno", 0.0, 1000.0, "Ordini massimi al giorno")? as u32;
            let limit_collar_bps = if v.get("limitCollarBps").is_some() { Some(num_in(v, "limitCollarBps", 0.0, 500.0, "Collar limite (bps)")?) } else { None };
            let duplicate_window_sec = if v.get("duplicateWindowSec").is_some() { Some(num_in(v, "duplicateWindowSec", 0.0, 86400.0, "Anti-duplicato (secondi)")? as i64) } else { None };
            let max_price_dev_pct = if v.get("maxPriceDevPct").is_some() { Some(num_in(v, "maxPriceDevPct", 0.0, 0.5, "Guardia Fat-Finger (%)")?) } else { None };
            let max_data_age_days = if v.get("maxDataAgeDays").is_some() { Some(num_in(v, "maxDataAgeDays", 0.0, 365.0, "Eta' massima dati (giorni)")? as i64) } else { None };
            let max_daily_loss_pct = if v.get("maxDailyLossPct").is_some() { Some(num_in(v, "maxDailyLossPct", 0.0, 0.5, "Circuit Breaker perdita giornaliera (%)")?) } else { None };
            let auto_limiti = v.get("autoLimiti").and_then(|x| x.as_bool());
            let auto_budget_pct = if v.get("autoBudgetPct").is_some() { Some(num_in(v, "autoBudgetPct", 0.05, 1.0, "Quota capitale per il bot (%)")?) } else { None };
            let auto_max_ordine_pct = if v.get("autoMaxOrdinePct").is_some() { Some(num_in(v, "autoMaxOrdinePct", 0.05, 1.0, "Max singolo ordine (% del budget)")?) } else { None };
            let (sync_needed, broker_id) = crate::live::with_state_mut_for(cfg, &acct, |s| {
                let real_money = crate::broker::info(&s.broker).map(|b| b.real_money).unwrap_or(false);
                let next_auto = auto_limiti.unwrap_or(s.auto_limiti);
                if s.auto_esegui && real_money && !next_auto && !(budget > 0.0 && max_ordine > 0.0 && max_ordini_giorno > 0) {
                    return Err("con auto-esecuzione attiva su soldi veri devi mantenere Budget > 0, Max ordine > 0 e Max ordini/giorno > 0 (oppure disattiva prima l'auto-esecuzione)".into());
                }
                s.budget = budget;
                s.max_ordine = max_ordine;
                s.max_ordini_giorno = max_ordini_giorno;
                if let Some(x) = auto_limiti { s.auto_limiti = x; }
                if let Some(x) = auto_budget_pct { s.auto_budget_pct = x; }
                if let Some(x) = auto_max_ordine_pct { s.auto_max_ordine_pct = x; }
                if let Some(x) = limit_collar_bps { s.limit_collar_bps = x; }
                if let Some(x) = duplicate_window_sec { s.duplicate_window_sec = x; }
                if let Some(x) = max_price_dev_pct { s.max_price_dev_pct = x; }
                if let Some(x) = max_data_age_days { s.max_data_age_days = x; }
                if let Some(x) = max_daily_loss_pct { s.max_daily_loss_pct = x; }
                Ok((s.auto_limiti, s.broker.clone()))
            })?;
            if sync_needed && !broker_id.is_empty() && crate::broker::has_keys_for(&broker_id, &acct) {
                if let Ok(a) = crate::broker::with_account_scope(&acct, || crate::broker::account(&broker_id)) {
                    let _ = crate::live::sync_auto_limits(cfg, &acct, a.equity);
                }
            }
            Ok(())
        }
        x => Err(format!("sezione sconosciuta: {x}")),
    }
}

// ---------------------------------------------------------------- backup e informazioni

const BACKUP_DIR: &str = "backup";
const BACKUP_KEEP: usize = 14;

fn backup_candidates() -> Vec<PathBuf> {
    let mut v = Vec::new();
    for dir in [".", "risultati"] {
        let Ok(rd) = std::fs::read_dir(dir) else { continue };
        for e in rd.flatten() {
            let p = e.path();
            let name = p.file_name().and_then(|x| x.to_str()).unwrap_or("").to_string();
            let ok = if dir == "." {
                (name.starts_with("aegis") && name.ends_with(".toml"))
                    || ((name.starts_with("simulazione_") || name.starts_with("paper") || name.starts_with("reale_")) && name.ends_with(".json"))
                    || name == MODE_FILE
                    || name == "ibkr_conid.json"
            } else {
                name.ends_with(".json") || name.ends_with(".jsonl") || name.ends_with(".csv")
            };
            if ok && p.is_file() {
                v.push(p);
            }
        }
    }
    v
}

/// Copia configurazioni, stato di simulazioni, paper trading e conti reali (le chiavi NO: sono cifrate
/// a parte e legate a questo utente di Windows) in backup/<data_ora>/. Tiene gli ultimi 14 backup.
pub fn backup() -> Result<Value, String> {
    let stamp = chrono::Local::now().format("%Y-%m-%d_%H%M%S").to_string();
    let dest = Path::new(BACKUP_DIR).join(&stamp);
    let mut n = 0;
    for p in backup_candidates() {
        let rel = p.strip_prefix(".").unwrap_or(&p);
        let to = dest.join(rel);
        if let Some(parent) = to.parent() {
            std::fs::create_dir_all(parent).map_err(|e| e.to_string())?;
        }
        std::fs::copy(&p, &to).map_err(|e| format!("{}: {e}", p.display()))?;
        n += 1;
    }
    let mut dirs: Vec<PathBuf> = std::fs::read_dir(BACKUP_DIR).map(|rd| rd.flatten().map(|e| e.path()).filter(|p| p.is_dir()).collect()).unwrap_or_default();
    dirs.sort();
    while dirs.len() > BACKUP_KEEP {
        let _ = std::fs::remove_dir_all(dirs.remove(0));
    }
    let abs = std::fs::canonicalize(&dest).map(|p| p.display().to_string()).unwrap_or(dest.display().to_string());
    Ok(json!({ "ok": true, "cartella": abs.trim_start_matches(r"\\?\"), "file": n }))
}

pub fn info(port: u16) -> Value {
    let dir = std::env::current_dir().map(|p| p.display().to_string()).unwrap_or_default();
    let appdata = std::env::var("APPDATA").unwrap_or_default();
    let profile = std::env::var("USERPROFILE").unwrap_or_default();
    let startup = Path::new(&appdata).join(r"Microsoft\Windows\Start Menu\Programs\Startup\AEGIS.lnk").exists();
    let desktop = Path::new(&profile).join(r"Desktop\AEGIS.lnk").exists();
    let mut backups: Vec<String> = std::fs::read_dir(BACKUP_DIR)
        .map(|rd| rd.flatten().filter(|e| e.path().is_dir()).map(|e| e.file_name().to_string_lossy().to_string()).collect())
        .unwrap_or_default();
    backups.sort();
    json!({
        "versione": env!("CARGO_PKG_VERSION"), "cartella": dir, "porta": port, "modo": mode(),
        "avvioAutomatico": startup, "collegamentoDesktop": desktop, "backup": backups.iter().rev().take(BACKUP_KEEP).collect::<Vec<_>>(),
        "chiavi": std::env::var("LOCALAPPDATA").map(|l| format!(r"{l}\AEGIS\chiavi.bin")).unwrap_or_default(),
    })
}

// ---------------------------------------------------------------- storico dei backtest

const BT_INDEX: &str = "risultati/backtest_storico.jsonl";
const BT_DIR: &str = "risultati/backtest_storico";

/// Salva il risultato completo di un backtest come "ultimo" e nello storico (ultimi 30), in modo atomico.
pub fn save_backtest(full: &Value) {
    let _g = BT_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let _ = std::fs::create_dir_all(BT_DIR);
    let txt = full.to_string();
    let _ = write_atomic_str(Path::new("risultati/backtest_ultimo.json"), &txt);
    let raw_id = full["id"].as_str().unwrap_or("x");
    let id: String = raw_id.chars().filter(|c| c.is_ascii_alphanumeric() || *c == '_' || *c == '-').collect();
    let id = if id.is_empty() { "x".to_string() } else { id };
    let _ = write_atomic_str(&Path::new(BT_DIR).join(format!("{id}.json")), &txt);
    let mut summary = full.clone();
    for k in ["curva", "operazioni", "annuali"] {
        summary.as_object_mut().map(|o| o.remove(k));
    }
    let mut lines: Vec<String> = std::fs::read_to_string(BT_INDEX).unwrap_or_default().lines().map(String::from).collect();
    lines.push(summary.to_string());
    while lines.len() > 30 {
        let old = lines.remove(0);
        if let Some(oid) = serde_json::from_str::<Value>(&old).ok().and_then(|v| v["id"].as_str().map(String::from)) {
            if oid.chars().all(|c| c.is_ascii_alphanumeric() || c == '_' || c == '-') {
                let _ = std::fs::remove_file(Path::new(BT_DIR).join(format!("{oid}.json")));
            }
        }
    }
    let _ = write_atomic_str(Path::new(BT_INDEX), &(lines.join("\n") + "\n"));
}

pub fn backtest_history() -> Value {
    let v: Vec<Value> = std::fs::read_to_string(BT_INDEX).unwrap_or_default().lines().rev().filter_map(|l| serde_json::from_str(l).ok()).collect();
    json!({ "storico": v })
}

pub fn backtest_open(id: Option<&str>) -> Result<Value, String> {
    let path = match id {
        Some(id) if !id.is_empty() && id.chars().all(|c| c.is_ascii_alphanumeric() || c == '_' || c == '-') => Path::new(BT_DIR).join(format!("{id}.json")),
        Some(_) => return Err("identificativo non valido".into()),
        None => PathBuf::from("risultati/backtest_ultimo.json"),
    };
    let txt = std::fs::read_to_string(&path).map_err(|_| "nessun backtest salvato: lancialo qui sopra".to_string())?;
    serde_json::from_str(&txt).map_err(|e| e.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rss_items_are_parsed_and_unescaped() {
        let xml = r#"<rss><channel><title>x</title><item><title>Borsa: FTSE MIB &amp; spread - Il Sole</title><link>https://news.example/a</link><pubDate>Thu, 03 Dec 2026 10:00:00 GMT</pubDate><source url="https://s">Il Sole</source></item><item><title><![CDATA[Seconda]]></title><link>javascript:alert(1)</link></item></channel></rss>"#;
        let v = parse_rss(xml);
        assert_eq!(v.len(), 1, "i link non http vengono scartati");
        assert_eq!(v[0]["titolo"], "Borsa: FTSE MIB & spread");
        assert_eq!(v[0]["fonte"], "Il Sole");
        assert_eq!(v[0]["link"], "https://news.example/a");
    }

    #[test]
    fn toml_values_are_replaced_in_the_right_section() {
        let dir = std::env::temp_dir().join(format!("aegis_test_toml_{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let p = dir.join("t.toml");
        std::fs::write(&p, "# commento\ncapital = 10000.0\n\n[costs]\ncommission_pct = 0.0019\n\n[tax]\nrate = 0.26\n").unwrap();
        set_toml(&p, "tax", "rate", "0.33").unwrap();
        set_toml(&p, "", "capital", "5000.0").unwrap();
        let txt = std::fs::read_to_string(&p).unwrap();
        assert!(txt.contains("[tax]\nrate = 0.33"));
        assert!(txt.contains("capital = 5000.0"));
        assert!(txt.contains("commission_pct = 0.0019"));
        assert!(txt.starts_with("# commento"));
        // valore non valido: file ripristinato
        assert!(set_toml(&p, "tax", "rate", "\"abc\"").is_err());
        assert!(std::fs::read_to_string(&p).unwrap().contains("rate = 0.33"));
        let _ = std::fs::remove_dir_all(&dir);
    }
}

// ---------------------------------------------------------------- grafici LIVE

/// Andamento di oggi (barre a 5 minuti dell'ultima seduta) di un portafoglio dato per pesi, normalizzato
/// a 1 alla chiusura precedente: valore(t) = liquidità + somma peso_i * prezzo_i(t) / chiusura_precedente_i.
/// I rapporti di prezzo non dipendono dalla valuta, quindi non serve convertire. `bench` segue lo stesso schema.
pub fn intraday(pos: &[(String, f64)], cash: f64, bench: &str) -> Value {
    let mut syms: Vec<String> = pos.iter().map(|p| p.0.clone()).collect();
    if !bench.is_empty() && !syms.iter().any(|s| s == bench) {
        syms.push(bench.to_string());
    }
    let q = quotes_parallel(&syms);
    // serie di un simbolo: (ora, prezzo / chiusura precedente)
    let ratio = |s: &str| -> Option<Vec<(i64, f64)>> {
        let v = q.get(s)?;
        let prev = v["chiusuraPrecedente"].as_f64().filter(|p| *p > 0.0)?;
        let pts: Vec<(i64, f64)> = v["serie"].as_array()?.iter().filter_map(|p| Some((p[0].as_i64()?, p[1].as_f64()? / prev))).collect();
        (!pts.is_empty()).then_some(pts)
    };
    let series: Vec<(f64, Vec<(i64, f64)>)> = pos.iter().filter_map(|(s, w)| Some((*w, ratio(s)?))).collect();
    let missing: Vec<&str> = pos.iter().filter(|(s, _)| ratio(s).is_none()).map(|p| p.0.as_str()).collect();
    let bser = if bench.is_empty() { None } else { ratio(bench) };
    let mut times: Vec<i64> = series.iter().flat_map(|s| s.1.iter().map(|p| p.0)).chain(bser.iter().flatten().map(|p| p.0)).collect();
    times.sort_unstable();
    times.dedup();
    // valore a un'ora: ultimo prezzo noto (prima della prima barra il titolo vale la chiusura precedente)
    let at = |s: &[(i64, f64)], t: i64| -> f64 {
        match s.partition_point(|p| p.0 <= t) {
            0 => 1.0,
            k => s[k - 1].1,
        }
    };
    // le posizioni senza prezzi live restano ferme alla chiusura (contano 1)
    let still: f64 = pos.iter().filter(|(s, _)| missing.contains(&s.as_str())).map(|p| p.1).sum();
    let pts: Vec<Value> = times
        .iter()
        .map(|&t| {
            let v = cash + still + series.iter().map(|(w, s)| w * at(s, t)).sum::<f64>();
            json!({ "t": t, "valore": v, "indice": bser.as_ref().map(|b| at(b, t)) })
        })
        .collect();
    let open = q.values().any(|v| v["aperto"].as_bool() == Some(true));
    json!({ "punti": pts, "mancanti": missing, "aperto": open, "ora": crate::bot::now_ts() })
}

/// Legge "SIMBOLO:peso,SIMBOLO:peso" (massimo 60 titoli, pesi tra 0 e 2).
pub fn parse_weights(s: &str) -> Result<Vec<(String, f64)>, String> {
    let mut out = Vec::new();
    for it in s.split(',').filter(|x| !x.is_empty()).take(60) {
        let (sym, w) = it.rsplit_once(':').ok_or("formato dei pesi non valido")?;
        let ok = !sym.is_empty() && sym.len() <= 20 && sym.chars().all(|c| c.is_ascii_alphanumeric() || "-.^=".contains(c));
        let w: f64 = w.parse().map_err(|_| "peso non valido")?;
        if !ok || !(0.0..=2.0).contains(&w) {
            return Err(format!("titolo o peso non valido: {it}"));
        }
        out.push((sym.to_uppercase(), w));
    }
    Ok(out)
}

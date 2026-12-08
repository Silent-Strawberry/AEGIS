//! Radar News & Spike di Mercato: classifica le notizie RSS finanziarie per categoria/severità/sentiment,
//! rileva gli spike anomali live sui titoli in portafoglio, sul benchmark e sul VIX,
//! e correla ogni movimento improvviso con la notizia causale più pertinente.

use crate::config::Settings;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::path::Path;
use std::sync::Mutex;
use std::time::{Duration, Instant};

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct EnrichedNews {
    pub titolo: String,
    pub link: String,
    pub data: Option<String>,
    pub fonte: String,
    pub categoria: String,
    pub severita: String,
    pub sentiment: f64,
    #[serde(default)]
    pub tema: String,
    #[serde(rename = "vetoBuy", default)]
    pub veto_buy: bool,
    #[serde(rename = "titoliCorrelati")]
    pub titoli_correlati: Vec<String>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct MarketSpike {
    pub titolo: String,
    pub nome: String,
    #[serde(rename = "variazioneOggi")]
    pub variazione_oggi: f64,
    pub prezzo: f64,
    pub soglia: f64,
    pub direzione: String,
    pub severita: String,
    pub verdetto: String,
    #[serde(rename = "newsCorrelata")]
    pub news_correlata: Option<String>,
    #[serde(rename = "newsLink")]
    pub news_link: Option<String>,
}

const KNOWN_ALIASES: &[(&str, &str)] = &[
    ("bitcoin", "BTC-USD"),
    ("btc", "BTC-USD"),
    ("ethereum", "ETH-USD"),
    ("solana", "SOL-USD"),
    ("ripple", "XRP-USD"),
    ("nvidia", "NVDA"),
    ("apple", "AAPL"),
    ("microsoft", "MSFT"),
    ("amazon", "AMZN"),
    ("alphabet", "GOOGL"),
    ("google", "GOOGL"),
    ("meta", "META"),
    ("tesla", "TSLA"),
    ("eni", "ENI.MI"),
    ("intesa", "ISP.MI"),
    ("unicredit", "UCG.MI"),
    ("ferrari", "RACE.MI"),
    ("leonardo", "LDO.MI"),
    ("stellantis", "STLAM.MI"),
    ("asml", "ASML.AS"),
    ("sap", "SAP.DE"),
    ("lvmh", "MC.PA"),
];

fn has_word_boundary(haystack_lower: &str, needle_lower: &str) -> bool {
    let hb = haystack_lower.as_bytes();
    let nb = needle_lower.as_bytes();
    if nb.is_empty() || nb.len() > hb.len() {
        return false;
    }
    let mut start = 0usize;
    while let Some(pos) = haystack_lower[start..].find(needle_lower) {
        let idx = start + pos;
        let left_ok = idx == 0 || !hb[idx - 1].is_ascii_alphanumeric();
        let right = idx + nb.len();
        let right_ok = right >= hb.len() || !hb[right].is_ascii_alphanumeric();
        if left_ok && right_ok {
            return true;
        }
        start = idx + haystack_lower[idx..].chars().next().map_or(1, char::len_utf8);
    }
    false
}

fn match_kw(haystack_lower: &str, kw: &str) -> bool {
    if kw.len() <= 4 && kw.chars().all(|c| c.is_ascii_alphanumeric()) {
        has_word_boundary(haystack_lower, kw)
    } else {
        haystack_lower.contains(kw)
    }
}

fn has_negation_before(haystack_lower: &str, kw: &str) -> bool {
    let negs = ["not ", "no ", "never ", "without ", "senza ", "smentisce ", "esclude ", "nessun ", "nessuna "];
    let Some(pos) = haystack_lower.find(kw) else {
        return false;
    };
    let win_start = pos.saturating_sub(28);
    let prefix = &haystack_lower[haystack_lower.floor_char_boundary(win_start)..pos];
    negs.iter().any(|n| prefix.contains(n))
}

/// Classifica tema settoriale della notizia (`TECH_AI`, `ENERGIA`, `STARTUP_IPO`, `INNOVAZIONE`, `CRYPTO`, `MACRO`).
pub fn classify_theme(title_lower: &str) -> &'static str {
    let any = |words: &[&str]| words.iter().any(|w| match_kw(title_lower, w));
    if any(&["ipo", "s-1", "goes public", "startup", "unicorn", "venture capital", "funding round", "series c", "series d", "reddit", "arm holdings", "ge vernova"]) {
        "STARTUP_IPO"
    } else if any(&["nuclear", "uranium", "smr", "oil", "crude", "opec", "solar", "clean energy", "renewable", "power grid", "electricity", "constellation energy", "cameco", "battery", "energia"]) {
        "ENERGIA"
    } else if any(&["ai", "artificial intelligence", "nvidia", "broadcom", "palantir", "crowdstrike", "semiconductor", "chip", "gpu", "microsoft", "apple", "meta", "data center", "cybersecurity", "openai", "intesa"]) {
        "TECH_AI"
    } else if any(&["innovation", "robotics", "quantum", "biotech", "genomics", "space", "rocket lab", "autonomous", "tesla", "fda approval", "breakthrough"]) {
        "INNOVAZIONE"
    } else if any(&["bitcoin", "btc", "ethereum", "solana", "crypto", "coinbase", "blockchain", "stablecoin", "defi", "cripto"]) {
        "CRYPTO"
    } else {
        "MACRO"
    }
}

/// Classifica un titolo di notizia finanziaria IT/EN restituendo `(categoria, severita, sentiment, titoli_correlati)`.
pub fn classify_headline(title: &str, universe: &[String]) -> (String, String, f64, Vec<String>) {
    let low = title.to_lowercase();
    let any = |words: &[&str]| words.iter().any(|w| match_kw(&low, w));
    let any_unnegated = |words: &[&str]| words.iter().any(|w| match_kw(&low, w) && !has_negation_before(&low, w));

    let crash_words = [
        "crollo", "crash", "panico", "panic", "bancarotta", "bankrupt", "default",
        "profit warning", "taglio guidance", "guidance cut", "sospeso", "halted",
        "hack", "exploit", "depeg", "sec sue", "sec lawsuit", "liquidazion",
        "liquidation", "precipita", "plunge", "tumbles", "sell-off", "selloff",
        "crolla", "tonfo", "frode", "fraud", "offering", "diluizione", "export ban", "chip ban",
    ];
    let macro_words = [
        "fed", "bce", "ecb", "powell", "lagarde", "inflazione", "inflation", "cpi",
        "tassi", "interest rate", "dazi", "tariff", "recessione", "recession",
        "guerra", "war", "geopolit", "petrolio", "oil",
    ];
    let earnings_words = [
        "trimestrale", "earnings", "guidance", "utile", "ricavi", "revenue",
        "dividendo", "dividend", "buyback", "risultati",
    ];
    let ma_words = [
        "opa", "acquisizione", "acquisition", "fusione", "merger", "takeover",
        "delisting", "spin-off",
    ];
    let rally_words = [
        "vola", "balzo", "rally", "soars", "surges", "record storico",
        "all-time high", "ath", "breakout", "etf approvato", "etf approved",
        "upgrade", "promozione", "fda approval", "contract win",
    ];

    let (categoria, severita, sentiment) = if any_unnegated(&crash_words) {
        ("SHOCK_CRASH", "CRITICA", -0.9)
    } else if any(&ma_words) {
        ("M_AND_A", "ALTA", 0.4)
    } else if any(&earnings_words) {
        let pos = any_unnegated(&["batte stime", "beats", "record utili", "alza guidance", "buyback", "in crescita"]);
        let neg = any_unnegated(&["delude", "misses", "calo utili", "in calo", "taglio"]);
        let sent = if pos && !neg { 0.5 } else if neg && !pos { -0.5 } else { 0.0 };
        let sev = if pos || neg { "ALTA" } else { "MEDIA" };
        ("UTILI_EARNINGS", sev, sent)
    } else if any(&macro_words) {
        let hawk = any_unnegated(&["inflazione", "inflation", "dazi", "tariff", "guerra", "war", "recessione", "recession", "rialzo tassi", "hike"]);
        let dove = any_unnegated(&["taglio tassi", "rate cut", "stimolo", "allentamento"]);
        let sent = if hawk && !dove { -0.25 } else if dove && !hawk { 0.1 } else { 0.0 };
        let sev = if any_unnegated(&["guerra", "war", "recessione", "recession", "dazi", "tariff"]) { "ALTA" } else { "MEDIA" };
        ("MACRO_TASSI", sev, sent)
    } else if any_unnegated(&rally_words) {
        ("RALLY_SPIKE", "ALTA", 0.7)
    } else {
        ("GENERALE", "INFO", 0.0)
    };

    let mut matched = Vec::new();
    for sym in universe {
        let base = sym
            .split('.')
            .next()
            .unwrap_or(sym)
            .split('-')
            .next()
            .unwrap_or(sym)
            .trim();
        if base.len() < 2 {
            continue;
        }
        let bl = base.to_lowercase();
        let hit = if bl.len() <= 3 {
            has_word_boundary(&low, &bl)
        } else {
            low.contains(&bl)
        };
        if hit && !matched.contains(sym) {
            matched.push(sym.clone());
        }
    }
    for &(alias, sym) in KNOWN_ALIASES {
        let hit = if alias.len() <= 4 {
            has_word_boundary(&low, alias)
        } else {
            low.contains(alias)
        };
        if hit && (universe.is_empty() || universe.iter().any(|u| u.eq_ignore_ascii_case(sym))) && !matched.contains(&sym.to_string()) {
            matched.push(sym.to_string());
        }
    }
    matched.truncate(5);

    (categoria.into(), severita.into(), sentiment, matched)
}

/// Calcola Indice di Tensione (0..=100), stato, sentiment medio e suggerimento operativo.
pub fn compute_tension(
    spikes: &[MarketSpike],
    news: &[EnrichedNews],
    vix: Option<f64>,
    vix_chg: Option<f64>,
) -> (u32, String, f64, String) {
    let mut score: u32 = 0;
    for s in spikes {
        score += if s.severita == "CRITICA" { 30 } else { 15 };
    }
    let crit_news = news.iter().filter(|n| n.severita == "CRITICA").count() as u32;
    let high_neg = news.iter().filter(|n| n.severita == "ALTA" && n.sentiment < 0.0).count() as u32;
    score += (crit_news * 15).min(45);
    score += (high_neg * 8).min(24);
    if let Some(vx) = vix.filter(|x| x.is_finite()) {
        if vx >= 30.0 {
            score += 35;
        } else if vx >= 25.0 {
            score += 20;
        }
    }
    if let Some(vc) = vix_chg.filter(|x| x.is_finite()) {
        if vc >= 0.12 {
            score += 20;
        }
    }
    let tension = score.min(100);
    let stato = match tension {
        0..=24 => "CALMO",
        25..=49 => "ATTENZIONE",
        50..=74 => "ALLERTA SPIKE",
        _ => "SHOCK CRITICO",
    }
    .to_string();

    let sent_sum: f64 = news.iter().map(|n| n.sentiment).sum();
    let sent_avg = if news.is_empty() { 0.0 } else { (sent_sum / news.len() as f64).clamp(-1.0, 1.0) };

    let hint = match tension {
        0..=24 => "Mercato ordinato: nessuna anomalia o shock rilevante nelle ultime notizie.",
        25..=49 => "Movimenti o notizie da monitorare: verifica eventuali titoli in portafoglio prima di nuovi ingressi.",
        50..=74 => "Allerta spike o news ad alta tensione: prudenza su nuovi acquisti, controlla stop e Fat-Finger Guard.",
        _ => "Shock critico in corso: evitare ingressi aggressivi e verificare subito posizioni, stop e liquidita'.",
    }
    .to_string();

    (tension, stato, sent_avg, hint)
}

/// Arricchisce gli item RSS con categoria, severita', sentiment, tema, vetoBuy e titoli correlati.
pub fn enrich_news_items(items: &[Value], universe: &[String]) -> Vec<Value> {
    items
        .iter()
        .map(|it| {
            let title = it["titolo"].as_str().unwrap_or("");
            let (cat, sev, sent, syms) = classify_headline(title, universe);
            let tema = classify_theme(&title.to_lowercase());
            let veto_buy = cat == "SHOCK_CRASH" && sev == "CRITICA" && !syms.is_empty();
            let mut out = it.clone();
            if let Some(o) = out.as_object_mut() {
                o.insert("categoria".into(), json!(cat));
                o.insert("severita".into(), json!(sev));
                o.insert("sentiment".into(), json!(sent));
                o.insert("tema".into(), json!(tema));
                o.insert("vetoBuy".into(), json!(veto_buy));
                o.insert("titoliCorrelati".into(), json!(syms));
            }
            out
        })
        .collect()
}

static RADAR_CACHE: Mutex<Option<HashMap<String, (Instant, Value)>>> = Mutex::new(None);

/// Scansione completa Radar News & Spike per un mercato (cache 120s per mercato, cap 20 mercati).
pub fn scan(file: &str) -> Value {
    {
        let g = RADAR_CACHE.lock().unwrap_or_else(|e| e.into_inner());
        if let Some((at, v)) = g.as_ref().and_then(|m| m.get(file)) {
            if at.elapsed() < Duration::from_secs(120) {
                return v.clone();
            }
        }
    }

    let cfg = Path::new(file);
    let st = Settings::load(cfg).unwrap_or_default();
    let universe = st.universe.symbols.clone();
    let is_crypto = file.to_lowercase().contains("crypto");

    // 1. News principali di mercato (gia' arricchite da gui_api::news) + feed internazionali USA opzionali
    let mut raw_news = crate::gui_api::news(file)
        .ok()
        .and_then(|v| v["notizie"].as_array().cloned())
        .unwrap_or_default();
    if !is_crypto && !file.to_lowercase().contains("europa") {
        for rss_url in [
            "https://www.cnbc.com/id/100003114/device/rss/rss.html",
            "https://www.marketwatch.com/rss/topstories",
        ] {
            for it in crate::gui_api::fetch_rss_url(rss_url, 6) {
                if let Some(t) = it["titolo"].as_str() {
                    if !raw_news.iter().any(|x| x["titolo"].as_str() == Some(t)) {
                        raw_news.extend(enrich_news_items(&[it], &universe));
                    }
                }
            }
        }
    }

    let mut enriched: Vec<EnrichedNews> = raw_news
        .iter()
        .filter_map(|v| {
            let titolo = v["titolo"].as_str()?.to_string();
            let link = v["link"].as_str().unwrap_or("").to_string();
            let data = v["data"].as_str().map(String::from);
            let fonte = v["fonte"].as_str().unwrap_or("").to_string();
            let (cat, sev, sent, syms) = if v.get("categoria").is_some() {
                (
                    v["categoria"].as_str().unwrap_or("GENERALE").to_string(),
                    v["severita"].as_str().unwrap_or("INFO").to_string(),
                    v["sentiment"].as_f64().unwrap_or(0.0),
                    v["titoliCorrelati"].as_array().map(|a| a.iter().filter_map(|x| x.as_str().map(String::from)).collect()).unwrap_or_default(),
                )
            } else {
                classify_headline(&titolo, &universe)
            };
            let tema = v["tema"].as_str().map(String::from).unwrap_or_else(|| classify_theme(&titolo.to_lowercase()).into());
            let veto_buy = v["vetoBuy"].as_bool().unwrap_or(cat == "SHOCK_CRASH" && sev == "CRITICA" && !syms.is_empty());
            Some(EnrichedNews { titolo, link, data, fonte, categoria: cat, severita: sev, sentiment: sent, tema, veto_buy, titoli_correlati: syms })
        })
        .collect();

    // 2. Raccolta simboli da monitorare per spike live: benchmark + VIX + max 12 posizioni aperte
    let mut watch: Vec<(String, String, bool)> = Vec::new();
    if !st.universe.benchmark.is_empty() {
        watch.push((st.universe.benchmark.clone(), format!("Benchmark {}", st.universe.benchmark), true));
    }
    if let Some(rep) = crate::bot::read_report(cfg) {
        for p in rep["posizioni"].as_array().into_iter().flatten().take(12) {
            if let Some(sym) = p["titolo"].as_str() {
                if !watch.iter().any(|x| x.0 == sym) {
                    watch.push((sym.to_string(), sym.to_string(), false));
                }
            }
        }
    }

    let mut spikes: Vec<MarketSpike> = Vec::new();
    let single_warn = if is_crypto { 0.07 } else { 0.035 };
    let single_crit = if is_crypto { 0.12 } else { 0.065 };
    let bench_warn = if is_crypto { 0.05 } else { 0.02 };
    let bench_crit = if is_crypto { 0.09 } else { 0.035 };

    for (sym, name, is_bench) in &watch {
        let Some(q) = crate::bot::quote(sym) else { continue };
        let (Some(px), Some(prev)) = (q["prezzo"].as_f64(), q["chiusuraPrecedente"].as_f64()) else { continue };
        if !(px.is_finite() && prev.is_finite() && prev > 0.0) {
            continue;
        }
        let chg = px / prev - 1.0;
        let abs_c = chg.abs();
        let warn_th = if *is_bench { bench_warn } else { single_warn };
        let crit_th = if *is_bench { bench_crit } else { single_crit };
        if abs_c < warn_th {
            continue;
        }
        let dir = if chg >= 0.0 { "RIALZO" } else { "RIBASSO" };
        let sev = if abs_c >= crit_th { "CRITICA" } else { "ALTA" };

        // Cerca prima nelle news gia' caricate; se non trova nulla e non e' benchmark, fa query mirata 5s
        let base_sym = sym.split('.').next().unwrap_or(sym).split('-').next().unwrap_or(sym);
        let mut hit = enriched
            .iter()
            .find(|n| n.titoli_correlati.iter().any(|t| t == sym) || has_word_boundary(&n.titolo.to_lowercase(), &base_sym.to_lowercase()))
            .cloned();
        if hit.is_none() && !*is_bench {
            let extra_items = crate::gui_api::news_query_rss(&format!("{base_sym} borsa OR stock OR crypto when:2d"), 5);
            for it in &extra_items {
                if let Some(t) = it["titolo"].as_str() {
                    let (cat, nsev, sent, syms) = classify_headline(t, &universe);
                    let en = EnrichedNews {
                        titolo: t.to_string(),
                        link: it["link"].as_str().unwrap_or("").to_string(),
                        data: it["data"].as_str().map(String::from),
                        fonte: it["fonte"].as_str().unwrap_or("").to_string(),
                        categoria: cat.clone(),
                        severita: nsev.clone(),
                        sentiment: sent,
                        tema: classify_theme(&t.to_lowercase()).into(),
                        veto_buy: cat == "SHOCK_CRASH" && nsev == "CRITICA",
                        titoli_correlati: if syms.is_empty() { vec![sym.clone()] } else { syms },
                    };
                    if hit.is_none() {
                        hit = Some(en.clone());
                    }
                    if !enriched.iter().any(|x| x.titolo == en.titolo) {
                        enriched.push(en);
                    }
                }
            }
        }
        if hit.is_none() {
            hit = enriched.iter().find(|n| n.categoria == "SHOCK_CRASH" || n.categoria == "MACRO_TASSI").cloned();
        }
        let verdetto = format!(
            "{} {:+.1}% oggi (soglia ±{:.1}%): {}",
            dir,
            chg * 100.0,
            warn_th * 100.0,
            if sev == "CRITICA" { "movimento anomalo estremo" } else { "movimento significativo" }
        );
        spikes.push(MarketSpike {
            titolo: sym.clone(),
            nome: name.clone(),
            variazione_oggi: chg,
            prezzo: px,
            soglia: warn_th,
            direzione: dir.into(),
            severita: sev.into(),
            verdetto,
            news_correlata: hit.as_ref().map(|h| h.titolo.clone()),
            news_link: hit.as_ref().map(|h| h.link.clone()),
        });
    }

    // 3. Controllo VIX live
    let (vix_val, vix_chg) = match crate::bot::quote("^VIX") {
        Some(q) => {
            let vx = q["prezzo"].as_f64();
            let prev = q["chiusuraPrecedente"].as_f64();
            let chg = match (vx, prev) {
                (Some(a), Some(b)) if b > 0.0 => Some(a / b - 1.0),
                _ => None,
            };
            if let Some(a) = vx {
                if a >= 25.0 || chg.unwrap_or(0.0) >= 0.12 {
                    spikes.push(MarketSpike {
                        titolo: "^VIX".into(),
                        nome: "VIX (volatilita' implicita)".into(),
                        variazione_oggi: chg.unwrap_or(0.0),
                        prezzo: a,
                        soglia: 25.0,
                        direzione: "RIALZO".into(),
                        severita: if a >= 30.0 { "CRITICA" } else { "ALTA" }.into(),
                        verdetto: format!("VIX a {:.1} ({:+.1}% oggi): tensione elevata sui mercati", a, chg.unwrap_or(0.0) * 100.0),
                        news_correlata: enriched.iter().find(|n| n.categoria == "SHOCK_CRASH" || n.categoria == "MACRO_TASSI").map(|n| n.titolo.clone()),
                        news_link: enriched.iter().find(|n| n.categoria == "SHOCK_CRASH" || n.categoria == "MACRO_TASSI").map(|n| n.link.clone()),
                    });
                }
            }
            (vx, chg)
        }
        None => (None, None),
    };

    let (tensione, stato, sentiment_medio, suggerimento) = compute_tension(&spikes, &enriched, vix_val, vix_chg);
    let riepilogo = json!({
        "critiche": enriched.iter().filter(|n| n.severita == "CRITICA").count(),
        "macro": enriched.iter().filter(|n| n.categoria == "MACRO_TASSI").count(),
        "utili": enriched.iter().filter(|n| n.categoria == "UTILI_EARNINGS" || n.categoria == "M_AND_A").count(),
        "rally": enriched.iter().filter(|n| n.categoria == "RALLY_SPIKE").count(),
    });

    let mut veto_titoli: Vec<String> = Vec::new();
    for n in enriched.iter().filter(|n| n.veto_buy) {
        for s in &n.titoli_correlati {
            if !veto_titoli.contains(s) {
                veto_titoli.push(s.clone());
            }
        }
    }
    let kaira_veti = crate::kaira_ai::active_vetoes(Some(file));
    for kv in &kaira_veti {
        if let Some(s) = kv["symbol"].as_str() {
            if !veto_titoli.contains(&s.to_string()) {
                veto_titoli.push(s.to_string());
            }
        }
    }

    let out = json!({
        "mercato": file,
        "ora": crate::bot::now_ts(),
        "tensione": tensione,
        "stato": stato,
        "sentimentMedio": sentiment_medio,
        "suggerimento": suggerimento,
        "vix": vix_val,
        "vixVarOggi": vix_chg,
        "spike": spikes,
        "notizie": enriched,
        "vetoTitoli": veto_titoli,
        "kairaVeti": kaira_veti,
        "riepilogo": riepilogo,
    });

    let mut g = RADAR_CACHE.lock().unwrap_or_else(|e| e.into_inner());
    let map = g.get_or_insert_with(HashMap::new);
    if map.len() >= 20 {
        map.retain(|_, (at, _)| at.elapsed() < Duration::from_secs(120));
        if map.len() >= 20 {
            map.clear();
        }
    }
    map.insert(file.to_string(), (Instant::now(), out.clone()));
    out
}

/// Legge solo dalla cache in memoria l'ultima tensione Radar (< 600s) senza fare richieste di rete.
pub fn cached_tension(file: &str) -> Option<(u64, String, usize)> {
    let g = RADAR_CACHE.lock().unwrap_or_else(|e| e.into_inner());
    let (at, out) = g.as_ref()?.get(file)?;
    if at.elapsed() > Duration::from_secs(600) {
        return None;
    }
    let ten = out["tensione"].as_u64().unwrap_or(0);
    let stato = out["stato"].as_str().unwrap_or("CALMO").to_string();
    let n_spikes = out["spike"].as_array().map(|a| a.len()).unwrap_or(0);
    Some((ten, stato, n_spikes))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn classifies_crash_macro_earnings_rally_and_tickers() {
        let univ = vec!["NVDA".into(), "OR.PA".into(), "ENI.MI".into(), "BTC-USD".into()];

        let (cat, sev, sent, syms) = classify_headline("Crollo Nvidia dopo profit warning e taglio guidance", &univ);
        assert_eq!(cat, "SHOCK_CRASH");
        assert_eq!(sev, "CRITICA");
        assert!(sent < -0.5);
        assert!(syms.contains(&"NVDA".to_string()));

        // Anti-falso-positivo su ticker breve "OR" ("OR.PA"): "borsa" o "record" NON devono matchare OR.PA
        let (cat2, _, _, syms2) = classify_headline("Borsa record storico: Fed valuta taglio tassi, Bitcoin in rally", &univ);
        assert!(!syms2.contains(&"OR.PA".to_string()));
        assert!(syms2.contains(&"BTC-USD".to_string()));
        assert_eq!(cat2, "MACRO_TASSI");

        let (cat3, sev3, sent3, _) = classify_headline("Trimestrale Apple batte stime: utile record e buyback", &univ);
        assert_eq!(cat3, "UTILI_EARNINGS");
        assert_eq!(sev3, "ALTA");
        assert!(sent3 > 0.3);

        let (cat4, _, sent4, _) = classify_headline("Bitcoin surges to all-time high after ETF approved", &univ);
        assert_eq!(cat4, "RALLY_SPIKE");
        assert!(sent4 > 0.5);

        // Sicurezza UTF-8 multi-byte in has_word_boundary (caratteri accentati prima/dopo match)
        let (_, _, _, syms_utf8) = classify_headline("Società èùàò: ordinativo record per oro e NVDA", &univ);
        assert!(syms_utf8.contains(&"NVDA".to_string()));
        assert!(!syms_utf8.contains(&"OR.PA".to_string()));
    }

    #[test]
    fn tension_index_escalates_on_spikes_and_vix() {
        let calm = compute_tension(&[], &[], Some(14.5), Some(0.01));
        assert!(calm.0 < 25);
        assert_eq!(calm.1, "CALMO");

        let spikes = vec![MarketSpike {
            titolo: "NVDA".into(),
            nome: "NVDA".into(),
            variazione_oggi: -0.09,
            prezzo: 100.0,
            soglia: 0.035,
            direzione: "RIBASSO".into(),
            severita: "CRITICA".into(),
            verdetto: "RIBASSO -9.0%".into(),
            news_correlata: None,
            news_link: None,
        }];
        let news = vec![EnrichedNews {
            titolo: "Panic selloff on tech".into(),
            link: "https://example.com".into(),
            data: None,
            fonte: "Test".into(),
            categoria: "SHOCK_CRASH".into(),
            severita: "CRITICA".into(),
            sentiment: -0.9,
            tema: "MACRO".into(),
            veto_buy: true,
            titoli_correlati: vec!["NVDA".into()],
        }];
        let high = compute_tension(&spikes, &news, Some(31.0), Some(0.18));
        assert!(high.0 >= 75);
        assert_eq!(high.1, "SHOCK CRITICO");
    }

    #[test]
    fn enrich_preserves_existing_rss_fields() {
        let raw = vec![json!({
            "titolo": "Fed: inflazione e dazi pesano sui mercati",
            "link": "https://news.example/1",
            "data": "Sat, 05 Dec 2026 10:00:00 GMT",
            "fonte": "Sole"
        })];
        let out = enrich_news_items(&raw, &["AAPL".into()]);
        assert_eq!(out.len(), 1);
        assert_eq!(out[0]["titolo"], "Fed: inflazione e dazi pesano sui mercati");
        assert_eq!(out[0]["link"], "https://news.example/1");
        assert_eq!(out[0]["fonte"], "Sole");
        assert_eq!(out[0]["categoria"], "MACRO_TASSI");
        assert_eq!(out[0]["severita"], "ALTA");
        assert_eq!(out[0]["tema"], "MACRO");
    }

    #[test]
    fn word_boundary_and_negation_prevent_false_positives() {
        let univ = vec!["ENI.MI".into(), "NVDA".into()];
        let (c1, _, _, _) = classify_headline("Borse Europa in rialzo: il settore software guida gli indici", &univ);
        assert_ne!(c1, "M_AND_A", "Europa non deve matchare 'opa'");
        assert_ne!(c1, "MACRO_TASSI", "software non deve matchare 'war'");

        let (_, _, _, syms) = classify_headline("Eni, trimestrale sopra le attese", &univ);
        assert!(syms.contains(&"ENI.MI".to_string()));

        let (c_neg, _, _, _) = classify_headline("NVDA: nessun crollo dopo i dati, titolo stabile", &univ);
        assert_ne!(c_neg, "SHOCK_CRASH");

        assert_eq!(classify_theme("nvidia launches new ai gpu chip"), "TECH_AI");
        assert_eq!(classify_theme("constellation energy signs nuclear smr deal"), "ENERGIA");
        assert_eq!(classify_theme("new tech startup files s-1 for ipo"), "STARTUP_IPO");
    }
}

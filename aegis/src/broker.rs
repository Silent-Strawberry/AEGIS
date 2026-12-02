//! Conti reali: Alpaca (azioni USA, conto paper e conto reale, come aegis-trader) e Bitvavo (crypto in euro,
//! come BotMercati). Le chiavi API le inserisce l'utente nell'interfaccia e restano solo su questo PC,
//! cifrate con la protezione dati di Windows (DPAPI, legata all'utente di Windows). AEGIS non invia mai
//! un ordine reale da solo: ogni ordine parte solo dopo l'approvazione dell'utente (vedi `live.rs`).

use hmac::{Hmac, Mac};
use serde_json::{json, Value};
use sha2::Sha256;
use std::path::PathBuf;
use std::time::Duration;

pub struct BrokerInfo {
    pub id: &'static str,
    pub name: &'static str,
    pub real_money: bool,
    pub currency: &'static str,
}

pub const BROKERS: &[BrokerInfo] = &[
    BrokerInfo { id: "alpaca_paper", name: "Alpaca paper (conto di prova)", real_money: false, currency: "USD" },
    BrokerInfo { id: "alpaca_live", name: "Alpaca reale", real_money: true, currency: "USD" },
    BrokerInfo { id: "bitvavo", name: "Bitvavo (crypto in euro)", real_money: true, currency: "EUR" },
];

pub fn info(id: &str) -> Option<&'static BrokerInfo> {
    BROKERS.iter().find(|b| b.id == id)
}

/// Broker ammessi per un mercato: Alpaca per le azioni USA, Bitvavo per le crypto; l'Europa non ha un
/// broker con API pubbliche tra quelli supportati.
pub fn brokers_for(cfg_file: &str) -> Vec<&'static str> {
    let f = cfg_file.to_lowercase();
    if f.contains("crypto") {
        vec!["bitvavo"]
    } else if f.contains("europa") {
        vec![]
    } else {
        vec!["alpaca_paper", "alpaca_live"]
    }
}

// ---------------------------------------------------------------- chiavi cifrate (DPAPI)

fn keys_path() -> PathBuf {
    let base = std::env::var("LOCALAPPDATA").map(PathBuf::from).unwrap_or_else(|_| PathBuf::from("."));
    base.join("AEGIS").join("chiavi.bin")
}

#[cfg(windows)]
fn protect(data: &[u8], encrypt: bool) -> Result<Vec<u8>, String> {
    use windows_sys::Win32::Foundation::LocalFree;
    use windows_sys::Win32::Security::Cryptography::{CryptProtectData, CryptUnprotectData, CRYPT_INTEGER_BLOB};
    let input = CRYPT_INTEGER_BLOB { cbData: data.len() as u32, pbData: data.as_ptr() as *mut u8 };
    let mut out = CRYPT_INTEGER_BLOB { cbData: 0, pbData: std::ptr::null_mut() };
    // SAFETY: puntatori validi per la durata della chiamata; il buffer di uscita e' liberato con LocalFree.
    let ok = unsafe {
        if encrypt {
            CryptProtectData(&input, std::ptr::null(), std::ptr::null(), std::ptr::null(), std::ptr::null(), 0, &mut out)
        } else {
            CryptUnprotectData(&input, std::ptr::null_mut(), std::ptr::null(), std::ptr::null(), std::ptr::null(), 0, &mut out)
        }
    };
    if ok == 0 {
        return Err("protezione dati di Windows non disponibile".into());
    }
    // SAFETY: Windows ha allocato cbData byte in pbData.
    let v = unsafe { std::slice::from_raw_parts(out.pbData, out.cbData as usize).to_vec() };
    unsafe {
        LocalFree(out.pbData as _);
    }
    Ok(v)
}

#[cfg(not(windows))]
fn protect(_data: &[u8], _encrypt: bool) -> Result<Vec<u8>, String> {
    Err("il salvataggio delle chiavi e' disponibile solo su Windows".into())
}

fn load_all() -> Value {
    std::fs::read(keys_path())
        .ok()
        .and_then(|b| protect(&b, false).ok())
        .and_then(|b| serde_json::from_slice(&b).ok())
        .unwrap_or_else(|| json!({}))
}

fn save_all(v: &Value) -> Result<(), String> {
    let p = keys_path();
    std::fs::create_dir_all(p.parent().unwrap()).map_err(|e| e.to_string())?;
    let enc = protect(&serde_json::to_vec(v).unwrap(), true)?;
    std::fs::write(&p, enc).map_err(|e| e.to_string())
}

pub fn save_keys(broker: &str, key: &str, secret: &str) -> Result<(), String> {
    if info(broker).is_none() {
        return Err("broker sconosciuto".into());
    }
    if key.trim().is_empty() || secret.trim().is_empty() {
        return Err("inserisci chiave e segreto".into());
    }
    let mut all = load_all();
    all[broker] = json!({ "key": key.trim(), "secret": secret.trim() });
    save_all(&all)
}

pub fn delete_keys(broker: &str) -> Result<(), String> {
    let mut all = load_all();
    if let Some(o) = all.as_object_mut() {
        o.remove(broker);
    }
    save_all(&all)
}

pub fn has_keys(broker: &str) -> bool {
    load_all().get(broker).is_some()
}

fn keys(broker: &str) -> Result<(String, String), String> {
    let all = load_all();
    let k = all.get(broker).ok_or("chiavi API non inserite per questo conto")?;
    Ok((k["key"].as_str().unwrap_or("").to_string(), k["secret"].as_str().unwrap_or("").to_string()))
}

// ---------------------------------------------------------------- simboli

/// Simbolo Yahoo -> simbolo del broker (BRK-B -> BRK.B su Alpaca; BTC-USD -> BTC-EUR su Bitvavo).
pub fn to_broker(broker: &str, sym: &str) -> String {
    if broker == "bitvavo" {
        format!("{}-EUR", sym.split('-').next().unwrap_or(sym))
    } else {
        sym.replace('-', ".")
    }
}

/// Simbolo del broker -> simbolo Yahoo usato da AEGIS.
pub fn from_broker(broker: &str, sym: &str) -> String {
    if broker == "bitvavo" {
        format!("{}-USD", sym.split('-').next().unwrap_or(sym))
    } else {
        sym.replace('.', "-")
    }
}

// ---------------------------------------------------------------- chiamate HTTP

fn agent() -> ureq::Agent {
    ureq::AgentBuilder::new().timeout(Duration::from_secs(20)).build()
}

fn api_error(e: ureq::Error) -> String {
    match e {
        ureq::Error::Status(code, r) => {
            let body = r.into_string().unwrap_or_default();
            let msg = serde_json::from_str::<Value>(&body).ok().and_then(|v| v["message"].as_str().or(v["error"].as_str()).map(String::from)).unwrap_or(body);
            match code {
                401 | 403 => format!("chiavi API rifiutate dal broker ({code}): {msg}"),
                _ => format!("errore del broker ({code}): {msg}"),
            }
        }
        ureq::Error::Transport(t) => format!("broker non raggiungibile: {t}"),
    }
}

fn alpaca_base(broker: &str) -> &'static str {
    if broker == "alpaca_live" { "https://api.alpaca.markets" } else { "https://paper-api.alpaca.markets" }
}

fn alpaca(broker: &str, method: &str, path: &str, body: Option<&Value>) -> Result<Value, String> {
    let (k, s) = keys(broker)?;
    let url = format!("{}{}", alpaca_base(broker), path);
    let req = agent().request(method, &url).set("APCA-API-KEY-ID", &k).set("APCA-API-SECRET-KEY", &s).set("Accept", "application/json");
    let resp = match body {
        Some(b) => req.send_json(b.clone()),
        None => req.call(),
    }
    .map_err(api_error)?;
    let txt = resp.into_string().unwrap_or_default();
    Ok(if txt.trim().is_empty() { Value::Null } else { serde_json::from_str(&txt).unwrap_or(Value::String(txt)) })
}

fn hmac_hex(secret: &str, msg: &str) -> String {
    let mut mac = Hmac::<Sha256>::new_from_slice(secret.as_bytes()).expect("HMAC accetta chiavi di ogni lunghezza");
    mac.update(msg.as_bytes());
    hex::encode(mac.finalize().into_bytes())
}

/// Testo firmato da Bitvavo: timestamp + metodo + "/v2" + percorso + corpo.
pub fn bitvavo_message(ts: &str, method: &str, path: &str, body: &str) -> String {
    format!("{ts}{method}/v2{path}{body}")
}

/// Firma Bitvavo: HMAC-SHA256(segreto, messaggio), in esadecimale.
pub fn bitvavo_signature(secret: &str, ts: &str, method: &str, path: &str, body: &str) -> String {
    hmac_hex(secret, &bitvavo_message(ts, method, path, body))
}

fn bitvavo(method: &str, path: &str, body: Option<&Value>) -> Result<Value, String> {
    let (k, s) = keys("bitvavo")?;
    let ts = chrono::Utc::now().timestamp_millis().to_string();
    let b = body.map(|v| v.to_string()).unwrap_or_default();
    let sig = bitvavo_signature(&s, &ts, method, path, &b);
    let req = agent()
        .request(method, &format!("https://api.bitvavo.com/v2{path}"))
        .set("Bitvavo-Access-Key", &k)
        .set("Bitvavo-Access-Signature", &sig)
        .set("Bitvavo-Access-Timestamp", &ts)
        .set("Bitvavo-Access-Window", "10000")
        .set("Content-Type", "application/json");
    let resp = if b.is_empty() { req.call() } else { req.send_string(&b) }.map_err(api_error)?;
    let txt = resp.into_string().unwrap_or_default();
    Ok(if txt.trim().is_empty() { Value::Null } else { serde_json::from_str(&txt).unwrap_or(Value::String(txt)) })
}

/// Prezzi pubblici Bitvavo in euro per mercato (nessuna chiave necessaria).
pub fn bitvavo_prices() -> Result<std::collections::HashMap<String, f64>, String> {
    let v: Value = agent().get("https://api.bitvavo.com/v2/ticker/price").call().map_err(api_error)?.into_json().map_err(|e| e.to_string())?;
    Ok(v.as_array()
        .into_iter()
        .flatten()
        .filter_map(|x| Some((x["market"].as_str()?.to_string(), x["price"].as_str()?.parse::<f64>().ok()?)))
        .collect())
}

// ---------------------------------------------------------------- conto e ordini

#[derive(Clone, Debug)]
pub struct Holding {
    pub symbol: String,
    pub qty: f64,
    pub price: f64,
    pub value: f64,
}

#[derive(Clone, Debug)]
pub struct Account {
    pub equity: f64,
    pub cash: f64,
    pub currency: String,
    pub holdings: Vec<Holding>,
    pub market_open: Option<bool>,
    pub status: String,
}

pub fn account(broker: &str) -> Result<Account, String> {
    let f = |v: &Value| v.as_str().and_then(|s| s.parse::<f64>().ok()).or(v.as_f64()).unwrap_or(0.0);
    match broker {
        "alpaca_paper" | "alpaca_live" => {
            let a = alpaca(broker, "GET", "/v2/account", None)?;
            let pos = alpaca(broker, "GET", "/v2/positions", None)?;
            let clock = alpaca(broker, "GET", "/v2/clock", None).ok();
            let holdings = pos
                .as_array()
                .into_iter()
                .flatten()
                .map(|p| Holding { symbol: from_broker(broker, p["symbol"].as_str().unwrap_or("")), qty: f(&p["qty"]), price: f(&p["current_price"]), value: f(&p["market_value"]) })
                .collect();
            Ok(Account {
                equity: f(&a["equity"]),
                cash: f(&a["cash"]),
                currency: a["currency"].as_str().unwrap_or("USD").to_string(),
                holdings,
                market_open: clock.and_then(|c| c["is_open"].as_bool()),
                status: a["status"].as_str().unwrap_or("").to_string(),
            })
        }
        "bitvavo" => {
            let bal = bitvavo("GET", "/balance", None)?;
            let prices = bitvavo_prices()?;
            let mut cash = 0.0;
            let mut holdings = Vec::new();
            for b in bal.as_array().into_iter().flatten() {
                let sym = b["symbol"].as_str().unwrap_or("");
                let qty = f(&b["available"]) + f(&b["inOrder"]);
                if qty <= 0.0 {
                    continue;
                }
                if sym == "EUR" {
                    cash += qty;
                    continue;
                }
                let px = prices.get(&format!("{sym}-EUR")).copied().unwrap_or(0.0);
                holdings.push(Holding { symbol: format!("{sym}-USD"), qty, price: px, value: qty * px });
            }
            let equity = cash + holdings.iter().map(|h| h.value).sum::<f64>();
            Ok(Account { equity, cash, currency: "EUR".into(), holdings, market_open: Some(true), status: "attivo".into() })
        }
        _ => Err("broker sconosciuto".into()),
    }
}

/// Invia un ordine a mercato. Acquisti per importo (`amount`, nella valuta del conto), vendite per quantita'.
pub fn place(broker: &str, sym: &str, buy: bool, amount: f64, qty: f64) -> Result<Value, String> {
    let bsym = to_broker(broker, sym);
    match broker {
        "alpaca_paper" | "alpaca_live" => {
            let mut o = json!({ "symbol": bsym, "side": if buy { "buy" } else { "sell" }, "type": "market", "time_in_force": "day" });
            if buy {
                o["notional"] = json!(format!("{:.2}", amount));
            } else {
                o["qty"] = json!(format!("{:.6}", qty));
            }
            alpaca(broker, "POST", "/v2/orders", Some(&o))
        }
        "bitvavo" => {
            let mut o = json!({ "market": bsym, "side": if buy { "buy" } else { "sell" }, "orderType": "market", "operatorId": 1 });
            if buy {
                o["amountQuote"] = json!(format!("{:.2}", amount));
            } else {
                o["amount"] = json!(format!("{:.8}", qty).trim_end_matches('0').trim_end_matches('.').to_string());
            }
            bitvavo("POST", "/order", Some(&o))
        }
        _ => Err("broker sconosciuto".into()),
    }
}

/// Annulla tutti gli ordini aperti (kill-switch).
pub fn cancel_all(broker: &str) -> Result<(), String> {
    match broker {
        "alpaca_paper" | "alpaca_live" => alpaca(broker, "DELETE", "/v2/orders", None).map(|_| ()),
        "bitvavo" => bitvavo("DELETE", "/orders", None).map(|_| ()),
        _ => Err("broker sconosciuto".into()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bitvavo_signature_is_hmac_sha256_hex() {
        // vettore di prova standard di HMAC-SHA256 (RFC 4231 / Wikipedia)
        assert_eq!(hmac_hex("key", "The quick brown fox jumps over the lazy dog"), "f7bc83f430538424b13298e6aa6fb143ef4d59a14946175997479dbc2d1a3cd8");
        assert_eq!(bitvavo_message("1700000000000", "POST", "/order", "{\"a\":1}"), "1700000000000POST/v2/order{\"a\":1}");
        assert_eq!(bitvavo_signature("k", "1", "GET", "/balance", ""), hmac_hex("k", "1GET/v2/balance"));
    }

    #[test]
    fn symbols_map_both_ways() {
        assert_eq!(to_broker("alpaca_paper", "BRK-B"), "BRK.B");
        assert_eq!(from_broker("alpaca_live", "BRK.B"), "BRK-B");
        assert_eq!(to_broker("bitvavo", "BTC-USD"), "BTC-EUR");
        assert_eq!(from_broker("bitvavo", "ETH-EUR"), "ETH-USD");
        assert_eq!(brokers_for("aegis_crypto.toml"), vec!["bitvavo"]);
        assert!(brokers_for("aegis_europa.toml").is_empty());
    }
}

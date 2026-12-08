//! Conti reali: Alpaca (azioni USA, conto paper e conto reale, come aegis-trader) e Bitvavo (crypto in euro,
//! come BotMercati). Le chiavi API le inserisce l'utente nell'interfaccia e restano solo su questo PC,
//! cifrate con la protezione dati di Windows (DPAPI, legata all'utente di Windows). AEGIS non invia mai
//! un ordine reale da solo: ogni ordine parte solo dopo l'approvazione dell'utente (vedi `live.rs`).

use hmac::{Hmac, Mac};
use serde_json::{json, Value};
use sha2::{Digest, Sha256, Sha512};
use std::collections::HashMap;
use std::path::PathBuf;
use std::time::Duration;

pub struct BrokerInfo {
    pub id: &'static str,
    pub name: &'static str,
    pub real_money: bool,
    pub currency: &'static str,
}

pub const BROKERS: &[BrokerInfo] = &[
    // Azioni & ETF USA
    BrokerInfo { id: "alpaca_paper", name: "Alpaca paper (conto di prova)", real_money: false, currency: "USD" },
    BrokerInfo { id: "alpaca_live", name: "Alpaca reale", real_money: true, currency: "USD" },
    BrokerInfo { id: "trading212_demo_us", name: "Trading 212 Demo USA (conto di prova)", real_money: false, currency: "USD" },
    BrokerInfo { id: "trading212_live_us", name: "Trading 212 Reale USA (Invest)", real_money: true, currency: "USD" },
    BrokerInfo { id: "tradier_sandbox", name: "Tradier Sandbox USA (conto di prova)", real_money: false, currency: "USD" },
    BrokerInfo { id: "tradier_live", name: "Tradier Reale USA", real_money: true, currency: "USD" },
    BrokerInfo { id: "ibkr_us", name: "Interactive Brokers USA (Client Portal Gateway)", real_money: true, currency: "USD" },
    // Azioni & ETF Europa
    BrokerInfo { id: "ibkr", name: "Interactive Brokers Europa (Client Portal Gateway)", real_money: true, currency: "EUR" },
    BrokerInfo { id: "trading212_demo", name: "Trading 212 Demo Europa (conto di prova)", real_money: false, currency: "EUR" },
    BrokerInfo { id: "trading212_live", name: "Trading 212 Reale Europa (Invest)", real_money: true, currency: "EUR" },
    // Crypto
    BrokerInfo { id: "bitvavo", name: "Bitvavo (crypto in euro)", real_money: true, currency: "EUR" },
    BrokerInfo { id: "binance_testnet", name: "Binance Testnet (crypto conto di prova)", real_money: false, currency: "USDT" },
    BrokerInfo { id: "binance", name: "Binance Spot (crypto in euro)", real_money: true, currency: "EUR" },
    BrokerInfo { id: "kraken", name: "Kraken (crypto in euro)", real_money: true, currency: "EUR" },
];

pub fn info(id: &str) -> Option<&'static BrokerInfo> {
    BROKERS.iter().find(|b| b.id == id)
}

/// Broker/exchange ammessi per ciascun mercato.
pub fn brokers_for(cfg_file: &str) -> Vec<&'static str> {
    let f = cfg_file.to_lowercase();
    if f.contains("crypto") {
        vec!["bitvavo", "binance_testnet", "binance", "kraken"]
    } else if f.contains("europa") {
        vec!["ibkr", "trading212_demo", "trading212_live"]
    } else {
        vec![
            "alpaca_paper",
            "alpaca_live",
            "trading212_demo_us",
            "trading212_live_us",
            "tradier_sandbox",
            "tradier_live",
            "ibkr_us",
        ]
    }
}

/// Il broker richiede quantita' intere (IBKR e Tradier) invece di importi frazionari.
pub fn whole_shares(broker: &str) -> bool {
    matches!(broker, "ibkr" | "ibkr_us" | "tradier_sandbox" | "tradier_live")
}

/// Importo minimo consigliato per ordine in base a commissioni/regole del broker.
pub fn min_order_amount(broker: &str) -> f64 {
    match broker {
        "ibkr" => 100.0,
        "ibkr_us" => 50.0,
        "binance" | "binance_testnet" | "kraken" => 10.0,
        "bitvavo" | "trading212_demo" | "trading212_live" | "trading212_demo_us" | "trading212_live_us" => 5.0,
        _ => 1.0,
    }
}

pub fn is_crypto_exchange(broker: &str) -> bool {
    matches!(broker, "bitvavo" | "binance" | "binance_testnet" | "kraken")
}

pub fn is_eur_equity(broker: &str) -> bool {
    matches!(broker, "ibkr" | "trading212_demo" | "trading212_live")
}

pub fn prices_for(broker: &str) -> Result<HashMap<String, f64>, String> {
    match broker {
        "bitvavo" => bitvavo_prices(),
        "binance" | "binance_testnet" => binance_prices(broker),
        "kraken" => kraken_prices(),
        _ => Ok(HashMap::new()),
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

fn load_all_checked() -> Result<Value, String> {
    let bytes = match std::fs::read(keys_path()) {
        Ok(b) => b,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(json!({})),
        Err(e) => return Err(format!("impossibile leggere l'archivio chiavi: {e}")),
    };
    if bytes.is_empty() {
        return Ok(json!({}));
    }
    let dec = protect(&bytes, false)?;
    serde_json::from_slice(&dec).map_err(|e| format!("archivio chiavi corrotto: {e}"))
}

fn load_all() -> Value {
    load_all_checked().unwrap_or_else(|_| json!({}))
}

fn atomic_write(p: &std::path::Path, data: &[u8]) -> Result<(), String> {
    static SEQ: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    let seq = SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let tmp = p.with_extension(format!("tmp.{}.{seq}", std::process::id()));
    std::fs::write(&tmp, data).map_err(|e| e.to_string())?;
    for attempt in 0..3 {
        match std::fs::rename(&tmp, p) {
            Ok(()) => return Ok(()),
            Err(e) if attempt < 2 => {
                let _ = e;
                std::thread::sleep(Duration::from_millis(50));
            }
            Err(e) => {
                let _ = std::fs::remove_file(&tmp);
                return Err(e.to_string());
            }
        }
    }
    Ok(())
}

fn save_all(v: &Value) -> Result<(), String> {
    let p = keys_path();
    std::fs::create_dir_all(p.parent().unwrap()).map_err(|e| e.to_string())?;
    let enc = protect(&serde_json::to_vec(v).unwrap(), true)?;
    atomic_write(&p, &enc)
}

static KEYS_LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());

std::thread_local! {
    static ACTIVE_ACCOUNT: std::cell::RefCell<String> = const { std::cell::RefCell::new(String::new()) };
}

pub fn key_slot(broker: &str, account_id: &str) -> String {
    let a = account_id.trim();
    if a.is_empty() || a == "default" {
        broker.to_string()
    } else {
        format!("{broker}@{a}")
    }
}

/// Esegue `f` usando le chiavi DPAPI isolate dell'account indicato (ripristino garantito anche in caso di panic).
pub fn with_account_scope<T>(account_id: &str, f: impl FnOnce() -> T) -> T {
    struct Reset(String);
    impl Drop for Reset {
        fn drop(&mut self) {
            ACTIVE_ACCOUNT.with(|c| *c.borrow_mut() = std::mem::take(&mut self.0));
        }
    }
    let prev = ACTIVE_ACCOUNT.with(|c| std::mem::replace(&mut *c.borrow_mut(), account_id.trim().to_string()));
    let _guard = Reset(prev);
    f()
}

pub fn save_keys_for(broker: &str, account_id: &str, key: &str, secret: &str) -> Result<(), String> {
    if info(broker).is_none() {
        return Err("broker sconosciuto".into());
    }
    if key.trim().is_empty() || secret.trim().is_empty() {
        return Err("inserisci chiave e segreto".into());
    }
    let slot = key_slot(broker, account_id);
    let _g = KEYS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let mut all = load_all_checked()?;
    all[slot] = json!({ "key": key.trim(), "secret": secret.trim() });
    save_all(&all)
}

#[allow(dead_code)]
pub fn save_keys(broker: &str, key: &str, secret: &str) -> Result<(), String> {
    save_keys_for(broker, "default", key, secret)
}

pub fn delete_keys_for(broker: &str, account_id: &str) -> Result<(), String> {
    let slot = key_slot(broker, account_id);
    let _g = KEYS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let mut all = load_all_checked()?;
    if let Some(o) = all.as_object_mut() {
        o.remove(&slot);
    }
    save_all(&all)
}

#[allow(dead_code)]
pub fn delete_keys(broker: &str) -> Result<(), String> {
    delete_keys_for(broker, "default")
}

/// Interactive Brokers non usa chiavi: l'accesso si fa nel Client Portal Gateway.
pub fn has_keys_for(broker: &str, account_id: &str) -> bool {
    if matches!(broker, "ibkr" | "ibkr_us") {
        return true;
    }
    let _g = KEYS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    load_all().get(&key_slot(broker, account_id)).is_some()
}

#[allow(dead_code)]
pub fn has_keys(broker: &str) -> bool {
    has_keys_for(broker, "default")
}

fn keys(broker: &str) -> Result<(String, String), String> {
    let slot = ACTIVE_ACCOUNT.with(|c| key_slot(broker, &c.borrow()));
    let _g = KEYS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let all = load_all_checked()?;
    let k = all.get(&slot).ok_or("chiavi API non inserite per questo conto")?;
    Ok((k["key"].as_str().unwrap_or("").to_string(), k["secret"].as_str().unwrap_or("").to_string()))
}

// ---------------------------------------------------------------- Base64 RFC 4648 (zero dipendenze)

const B64_TBL: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

pub fn b64_encode(input: &[u8]) -> String {
    let mut out = String::with_capacity(input.len().div_ceil(3) * 4);
    for chunk in input.chunks(3) {
        let b0 = chunk[0] as u32;
        let b1 = if chunk.len() > 1 { chunk[1] as u32 } else { 0 };
        let b2 = if chunk.len() > 2 { chunk[2] as u32 } else { 0 };
        let n = (b0 << 16) | (b1 << 8) | b2;
        out.push(B64_TBL[((n >> 18) & 63) as usize] as char);
        out.push(B64_TBL[((n >> 12) & 63) as usize] as char);
        out.push(if chunk.len() > 1 { B64_TBL[((n >> 6) & 63) as usize] as char } else { '=' });
        out.push(if chunk.len() > 2 { B64_TBL[(n & 63) as usize] as char } else { '=' });
    }
    out
}

pub fn b64_decode(input: &str) -> Result<Vec<u8>, String> {
    let clean: Vec<u8> = input.bytes().filter(|b| !b.is_ascii_whitespace()).collect();
    if !clean.len().is_multiple_of(4) {
        return Err("stringa base64 non valida".into());
    }
    let val = |c: u8| -> Result<u32, String> {
        match c {
            b'A'..=b'Z' => Ok((c - b'A') as u32),
            b'a'..=b'z' => Ok((c - b'a' + 26) as u32),
            b'0'..=b'9' => Ok((c - b'0' + 52) as u32),
            b'+' => Ok(62),
            b'/' => Ok(63),
            _ => Err("carattere base64 non valido".into()),
        }
    };
    let mut out = Vec::with_capacity((clean.len() / 4) * 3);
    for ch in clean.chunks(4) {
        let pad = ch.iter().filter(|&&b| b == b'=').count();
        let v0 = val(ch[0])?;
        let v1 = val(ch[1])?;
        let v2 = if ch[2] == b'=' { 0 } else { val(ch[2])? };
        let v3 = if ch[3] == b'=' { 0 } else { val(ch[3])? };
        let n = (v0 << 18) | (v1 << 12) | (v2 << 6) | v3;
        out.push(((n >> 16) & 0xFF) as u8);
        if pad < 2 {
            out.push(((n >> 8) & 0xFF) as u8);
        }
        if pad < 1 {
            out.push((n & 0xFF) as u8);
        }
    }
    Ok(out)
}

// ---------------------------------------------------------------- simboli

pub fn kraken_asset_to_yahoo(asset: &str) -> String {
    let a = asset.trim().to_uppercase();
    let base = match a.as_str() {
        "XXBT" | "XBT" => "BTC",
        "XETH" => "ETH",
        "XXRP" => "XRP",
        "XLTC" => "LTC",
        "XXLM" => "XLM",
        "XXDG" | "XDG" => "DOGE",
        "XETC" => "ETC",
        "XZEC" => "ZEC",
        "XXMR" => "XMR",
        _ => a.as_str(),
    };
    format!("{base}-USD")
}

/// Simbolo Yahoo -> simbolo del broker (Bitvavo: BTC-EUR; Binance: BTCEUR / BTCUSDT; Kraken: XBTEUR; Alpaca/Tradier: BRK.B).
pub fn to_broker(broker: &str, sym: &str) -> String {
    let base = sym.split('-').next().unwrap_or(sym).trim().to_uppercase();
    match broker {
        "bitvavo" => format!("{base}-EUR"),
        "binance" => format!("{base}EUR"),
        "binance_testnet" => format!("{base}USDT"),
        "kraken" => {
            let kb = match base.as_str() {
                "BTC" => "XBT",
                "DOGE" => "XDG",
                _ => base.as_str(),
            };
            format!("{kb}EUR")
        }
        _ => sym.replace('-', "."),
    }
}

/// Simbolo del broker -> simbolo Yahoo usato da AEGIS.
pub fn from_broker(broker: &str, sym: &str) -> String {
    let u = sym.trim().to_uppercase();
    match broker {
        "bitvavo" => format!("{}-USD", u.split('-').next().unwrap_or(&u)),
        "binance" => format!("{}-USD", u.strip_suffix("EUR").unwrap_or(&u)),
        "binance_testnet" => format!("{}-USD", u.strip_suffix("USDT").unwrap_or(&u)),
        "kraken" => {
            let b = u.strip_suffix("ZEUR").or_else(|| u.strip_suffix("EUR")).unwrap_or(&u);
            kraken_asset_to_yahoo(b)
        }
        _ => sym.replace('.', "-"),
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
            let msg = serde_json::from_str::<Value>(&body)
                .ok()
                .and_then(|v| {
                    v["message"]
                        .as_str()
                        .or_else(|| v["error"].as_str())
                        .or_else(|| v["msg"].as_str())
                        .map(String::from)
                })
                .unwrap_or(body);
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
    let max_tries = if method == "GET" { 3 } else { 1 };
    let mut last_err = None;
    for attempt in 0..max_tries {
        let req = agent().request(method, &url).set("APCA-API-KEY-ID", &k).set("APCA-API-SECRET-KEY", &s).set("Accept", "application/json");
        let res = match body {
            Some(b) => req.send_json(b.clone()),
            None => req.call(),
        };
        match res {
            Ok(resp) => {
                let txt = resp.into_string().unwrap_or_default();
                return Ok(if txt.trim().is_empty() { Value::Null } else { serde_json::from_str(&txt).unwrap_or(Value::String(txt)) });
            }
            Err(e) => {
                let retryable = match &e {
                    ureq::Error::Status(code, _) => is_retryable_http(*code),
                    ureq::Error::Transport(_) => true,
                };
                last_err = Some(api_error(e));
                if retryable && attempt + 1 < max_tries {
                    let delay_ms = 300u64 << attempt;
                    std::thread::sleep(Duration::from_millis(delay_ms));
                    continue;
                }
                break;
            }
        }
    }
    Err(last_err.unwrap_or_else(|| "errore chiamata broker".into()))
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
    let b = body.map(|v| v.to_string()).unwrap_or_default();
    let max_tries = if method == "GET" { 3 } else { 1 };
    let mut last_err = None;
    for attempt in 0..max_tries {
        // Rigenera timestamp e firma HMAC ad ogni tentativo per restare dentro Access-Window
        let ts = chrono::Utc::now().timestamp_millis().to_string();
        let sig = bitvavo_signature(&s, &ts, method, path, &b);
        let req = agent()
            .request(method, &format!("https://api.bitvavo.com/v2{path}"))
            .set("Bitvavo-Access-Key", &k)
            .set("Bitvavo-Access-Signature", &sig)
            .set("Bitvavo-Access-Timestamp", &ts)
            .set("Bitvavo-Access-Window", "10000")
            .set("Content-Type", "application/json");
        let res = if b.is_empty() { req.call() } else { req.send_string(&b) };
        match res {
            Ok(resp) => {
                let txt = resp.into_string().unwrap_or_default();
                return Ok(if txt.trim().is_empty() { Value::Null } else { serde_json::from_str(&txt).unwrap_or(Value::String(txt)) });
            }
            Err(e) => {
                let retryable = match &e {
                    ureq::Error::Status(code, _) => is_retryable_http(*code),
                    ureq::Error::Transport(_) => true,
                };
                last_err = Some(api_error(e));
                if retryable && attempt + 1 < max_tries {
                    std::thread::sleep(Duration::from_millis(300u64 << attempt));
                    continue;
                }
                break;
            }
        }
    }
    Err(last_err.unwrap_or_else(|| "errore chiamata Bitvavo".into()))
}

/// Prezzi pubblici Bitvavo in euro per mercato (nessuna chiave necessaria), con retry su 429/5xx.
pub fn bitvavo_prices() -> Result<std::collections::HashMap<String, f64>, String> {
    let mut last_err = None;
    for attempt in 0..3 {
        match agent().get("https://api.bitvavo.com/v2/ticker/price").call() {
            Ok(resp) => {
                let v: Value = resp.into_json().map_err(|e| e.to_string())?;
                return Ok(v
                    .as_array()
                    .into_iter()
                    .flatten()
                    .filter_map(|x| {
                        let m = x["market"].as_str()?.to_string();
                        let px = x["price"].as_str()?.parse::<f64>().ok()?;
                        (px.is_finite() && px > 0.0).then_some((m, px))
                    })
                    .collect());
            }
            Err(e) => {
                let retryable = match &e {
                    ureq::Error::Status(code, _) => is_retryable_http(*code),
                    ureq::Error::Transport(_) => true,
                };
                last_err = Some(api_error(e));
                if retryable && attempt + 1 < 3 {
                    std::thread::sleep(Duration::from_millis(300u64 << attempt));
                    continue;
                }
                break;
            }
        }
    }
    Err(last_err.unwrap_or_else(|| "errore lettura prezzi Bitvavo".into()))
}

// ---------------------------------------------------------------- Interactive Brokers (Client Portal Gateway)

const IB: &str = "https://localhost:5000/v1/api";

/// Accetta il certificato autofirmato del Gateway SOLO se il server e' questo PC (localhost/127.0.0.1).
#[derive(Debug)]
struct LocalGatewayCert(Vec<rustls::SignatureScheme>);

impl rustls::client::danger::ServerCertVerifier for LocalGatewayCert {
    fn verify_server_cert(
        &self,
        _end: &rustls::pki_types::CertificateDer<'_>,
        _inter: &[rustls::pki_types::CertificateDer<'_>],
        name: &rustls::pki_types::ServerName<'_>,
        _ocsp: &[u8],
        _now: rustls::pki_types::UnixTime,
    ) -> Result<rustls::client::danger::ServerCertVerified, rustls::Error> {
        let local = match name {
            rustls::pki_types::ServerName::DnsName(d) => d.as_ref() == "localhost",
            rustls::pki_types::ServerName::IpAddress(ip) => std::net::IpAddr::from(*ip).is_loopback(),
            _ => false,
        };
        if local {
            Ok(rustls::client::danger::ServerCertVerified::assertion())
        } else {
            Err(rustls::Error::General("certificato accettato solo per il Gateway locale".into()))
        }
    }
    fn verify_tls12_signature(&self, _m: &[u8], _c: &rustls::pki_types::CertificateDer<'_>, _d: &rustls::DigitallySignedStruct) -> Result<rustls::client::danger::HandshakeSignatureValid, rustls::Error> {
        Ok(rustls::client::danger::HandshakeSignatureValid::assertion())
    }
    fn verify_tls13_signature(&self, _m: &[u8], _c: &rustls::pki_types::CertificateDer<'_>, _d: &rustls::DigitallySignedStruct) -> Result<rustls::client::danger::HandshakeSignatureValid, rustls::Error> {
        Ok(rustls::client::danger::HandshakeSignatureValid::assertion())
    }
    fn supported_verify_schemes(&self) -> Vec<rustls::SignatureScheme> {
        self.0.clone()
    }
}

fn ib_agent() -> &'static ureq::Agent {
    static A: std::sync::OnceLock<ureq::Agent> = std::sync::OnceLock::new();
    A.get_or_init(|| {
        let provider = std::sync::Arc::new(rustls::crypto::ring::default_provider());
        let schemes = provider.signature_verification_algorithms.supported_schemes();
        let cfg = rustls::ClientConfig::builder_with_provider(provider)
            .with_safe_default_protocol_versions()
            .expect("protocolli TLS")
            .dangerous()
            .with_custom_certificate_verifier(std::sync::Arc::new(LocalGatewayCert(schemes)))
            .with_no_client_auth();
        ureq::AgentBuilder::new().timeout(Duration::from_secs(20)).tls_config(std::sync::Arc::new(cfg)).build()
    })
}

/// Il Gateway ascolta sulla porta 5000 di questo PC? Controllo rapido (meno di un secondo) prima delle
/// chiamate: su Windows una connessione a una porta chiusa di localhost impiega alcuni secondi a fallire.
fn gateway_up() -> bool {
    use std::net::{SocketAddr, TcpStream};
    ["127.0.0.1:5000", "[::1]:5000"]
        .iter()
        .filter_map(|a| a.parse::<SocketAddr>().ok())
        .any(|a| TcpStream::connect_timeout(&a, Duration::from_millis(400)).is_ok())
}

pub fn gateway_reachable() -> bool {
    gateway_up()
}

pub const IB_OFF: &str = "Client Portal Gateway non avviato: AEGIS non trova il Gateway di Interactive Brokers su https://localhost:5000. Avvialo, esegui l'accesso e premi «Prova il collegamento».";

fn ib(method: &str, path: &str, body: Option<&Value>) -> Result<Value, String> {
    if !gateway_up() {
        return Err(IB_OFF.to_string());
    }
    let max_tries = if method == "GET" { 3 } else { 1 };
    let mut last_err = None;
    for attempt in 0..max_tries {
        let req = ib_agent().request(method, &format!("{IB}{path}")).set("User-Agent", "AEGIS").set("Accept", "application/json");
        let res = match body {
            Some(b) => req.send_json(b.clone()),
            None => req.call(),
        };
        match res {
            Ok(resp) => {
                let txt = resp.into_string().unwrap_or_default();
                return Ok(if txt.trim().is_empty() { Value::Null } else { serde_json::from_str(&txt).unwrap_or(Value::String(txt)) });
            }
            Err(e) => {
                let retryable = match &e {
                    ureq::Error::Status(code, _) => is_retryable_http(*code),
                    ureq::Error::Transport(_) => false,
                };
                last_err = Some(match e {
                    ureq::Error::Transport(_) => IB_OFF.to_string(),
                    ureq::Error::Status(401, _) => "Gateway non autenticato: apri https://localhost:5000 ed esegui l'accesso a Interactive Brokers".to_string(),
                    other => api_error(other),
                });
                if retryable && attempt + 1 < max_tries {
                    std::thread::sleep(Duration::from_millis(300u64 << attempt));
                    continue;
                }
                break;
            }
        }
    }
    Err(last_err.unwrap_or_else(|| IB_OFF.to_string()))
}

/// Mantiene viva la sessione del Gateway (va chiamata ogni pochi minuti).
pub fn ib_tickle() {
    let _ = ib("POST", "/tickle", Some(&json!({})));
}

fn ib_account_id() -> Result<String, String> {
    let st = ib("GET", "/iserver/auth/status", None)?;
    if st["authenticated"].as_bool() == Some(false) {
        return Err("Gateway non autenticato: apri https://localhost:5000 ed esegui l'accesso a Interactive Brokers".into());
    }
    let _ = ib("GET", "/iserver/accounts", None); // richiesto da IBKR prima degli ordini
    let a = ib("GET", "/portfolio/accounts", None)?;
    a.as_array()
        .and_then(|x| x.first())
        .and_then(|x| x["accountId"].as_str().or(x["id"].as_str()))
        .map(String::from)
        .ok_or_else(|| "nessun conto trovato nel Gateway".into())
}

/// Borsa IBKR e valuta per il suffisso Yahoo del simbolo.
pub fn ib_exchange(sym: &str) -> (String, &'static str, &'static str) {
    let (base, suf) = sym.rsplit_once('.').map(|(b, s)| (b.to_string(), s)).unwrap_or((sym.to_string(), ""));
    let (ex, cur) = match suf {
        "MI" => ("BVME", "EUR"),
        "DE" => ("IBIS", "EUR"),
        "F" => ("FWB", "EUR"),
        "PA" => ("SBF", "EUR"),
        "AS" => ("AEB", "EUR"),
        "MC" => ("BM", "EUR"),
        "BR" => ("ENEXT.BE", "EUR"),
        "LS" => ("BVL", "EUR"),
        "HE" => ("HEX", "EUR"),
        "VI" => ("VSE", "EUR"),
        "IR" => ("ISED", "EUR"),
        "SW" => ("EBS", "CHF"),
        "L" => ("LSE", "GBP"),
        _ => return (sym.to_string(), "SMART", "USD"),
    };
    (base, ex, cur)
}

/// Suffisso Yahoo per una borsa IBKR (inverso di `ib_exchange`).
pub fn yahoo_suffix(exchange: &str) -> Option<&'static str> {
    Some(match exchange {
        "BVME" => "MI",
        "IBIS" | "IBIS2" => "DE",
        "FWB" | "FWB2" => "F",
        "SBF" => "PA",
        "AEB" => "AS",
        "BM" => "MC",
        "ENEXT.BE" => "BR",
        "BVL" => "LS",
        "HEX" => "HE",
        "VSE" => "VI",
        "ISED" => "IR",
        "EBS" => "SW",
        "LSE" => "L",
        _ => return None,
    })
}

static CONID_LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());

fn conid_cache_path() -> PathBuf {
    PathBuf::from("ibkr_conid.json")
}

/// Legge una voce della cache `ibkr_conid.json`: supporta sia il formato legacy intero (`12345`)
/// sia il nuovo formato `{ "conid": 12345, "currency": "GBX" }`.
pub fn parse_conid_entry(v: &Value) -> Option<(i64, Option<String>)> {
    if let Some(c) = v.as_i64() {
        return Some((c, None));
    }
    let c = v.get("conid").and_then(|x| x.as_i64())?;
    let cur = v.get("currency").and_then(|x| x.as_str()).map(|s| s.trim().to_string()).filter(|s| !s.is_empty());
    Some((c, cur))
}

/// Riconverte un prezzo limite in EUR nella valuta nativa del contratto IBKR dato `fx_to_eur`.
pub fn ib_eur_to_native_limit(lp_eur: f64, fx_to_eur: f64) -> Result<f64, String> {
    if !lp_eur.is_finite() || lp_eur <= 0.0 || !fx_to_eur.is_finite() || fx_to_eur <= 0.0 {
        return Err("prezzo limite o cambio non valido".into());
    }
    let lp_native = lp_eur / fx_to_eur;
    if !lp_native.is_finite() || lp_native <= 0.0 {
        return Err("prezzo limite non valido nella valuta del contratto".into());
    }
    Ok(lp_native)
}

/// Identificativo IBKR del contratto (conid) e valuta nativa reale (es. `GBX` vs `GBP` su LSE).
fn ib_contract(sym: &str) -> Result<(i64, String), String> {
    let cached = {
        let _g = CONID_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let cache: Value = std::fs::read_to_string(conid_cache_path()).ok().and_then(|t| serde_json::from_str(&t).ok()).unwrap_or_else(|| json!({}));
        parse_conid_entry(&cache[sym])
    };
    if let Some((c, Some(cur))) = cached {
        return Ok((c, cur));
    }
    let (base, ex, fallback_cur) = ib_exchange(sym);
    let c = match cached {
        Some((c, _)) => c,
        None => {
            let r = ib("GET", &format!("/iserver/secdef/search?symbol={}&secType=STK", base.replace(' ', "%20")), None)?;
            let num = |v: &Value| v.as_i64().or_else(|| v.as_str().and_then(|s| s.parse().ok()));
            let list = r.as_array().cloned().unwrap_or_default();
            let pick = list
                .iter()
                .find(|x| x["description"].as_str() == Some(ex))
                .or_else(|| list.iter().find(|x| x["sections"].as_array().into_iter().flatten().any(|s| s["secType"] == "STK" && s["exchange"].as_str().unwrap_or("").split(';').any(|e| e == ex))))
                .or_else(|| if ex == "SMART" { list.first() } else { None })
                .ok_or_else(|| format!("{sym}: contratto non trovato su {ex} presso Interactive Brokers"))?;
            num(&pick["conid"]).ok_or("conid non valido")?
        }
    };
    let cur = ib("GET", &format!("/iserver/contract/{c}/info"), None)
        .ok()
        .and_then(|info| info["currency"].as_str().map(|s| s.trim().to_string()))
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| fallback_cur.to_string());
    {
        let _g = CONID_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let mut cache: Value = std::fs::read_to_string(conid_cache_path()).ok().and_then(|t| serde_json::from_str(&t).ok()).unwrap_or_else(|| json!({}));
        cache[sym] = json!({ "conid": c, "currency": cur });
        let _ = atomic_write(&conid_cache_path(), serde_json::to_string_pretty(&cache).unwrap().as_bytes());
    }
    Ok((c, cur))
}

fn ib_fx_to_cur(cur: &str, target: &str) -> Result<f64, String> {
    let c = cur.trim().to_uppercase();
    let tgt = target.trim().to_uppercase();
    if c == tgt || c.is_empty() {
        return Ok(1.0);
    }
    // Pence britannici (GBX / GBp su LSE) = 1/100 di GBP
    let (lookup, scale) = if c == "GBX" || cur.trim() == "GBp" { ("GBP", 0.01) } else { (c.as_str(), 1.0) };
    if lookup == tgt {
        return Ok(scale);
    }
    crate::bot::quote(&format!("{tgt}{lookup}=X"))
        .and_then(|q| q["prezzo"].as_f64())
        .filter(|r| r.is_finite() && *r > 0.0)
        .map(|r| scale / r)
        .ok_or_else(|| format!("cambio {tgt}/{lookup} non disponibile per Interactive Brokers"))
}

fn ib_account_in(target_cur: &str) -> Result<Account, String> {
    let id = ib_account_id()?;
    let f = |v: &Value| v["amount"].as_f64().or(v.as_f64()).unwrap_or(0.0);
    let sum = ib("GET", &format!("/portfolio/{id}/summary"), None)?;
    let pos = ib("GET", &format!("/portfolio/{id}/positions/0"), None)?;
    let cache: Value = {
        let _g = CONID_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        std::fs::read_to_string(conid_cache_path()).ok().and_then(|t| serde_json::from_str(&t).ok()).unwrap_or_else(|| json!({}))
    };
    let by_conid = |c: i64| cache.as_object().and_then(|o| o.iter().find(|(_, v)| parse_conid_entry(v).map(|x| x.0) == Some(c)).map(|(k, _)| k.clone()));
    let mut holdings = Vec::new();
    for p in pos.as_array().into_iter().flatten() {
        let qty = p["position"].as_f64().unwrap_or(0.0);
        if qty == 0.0 {
            continue;
        }
        let conid = p["conid"].as_i64().unwrap_or(0);
        let ticker = p["ticker"].as_str().or(p["contractDesc"].as_str()).unwrap_or("").to_string();
        let sym = by_conid(conid).or_else(|| p["listingExchange"].as_str().and_then(yahoo_suffix).map(|s| format!("{ticker}.{s}"))).unwrap_or(ticker);
        let fx = ib_fx_to_cur(p["currency"].as_str().unwrap_or(target_cur), target_cur)?;
        let price = p["mktPrice"].as_f64().unwrap_or(0.0) * fx;
        holdings.push(Holding { symbol: sym, qty, price, value: qty * price });
    }
    Ok(Account {
        equity: f(&sum["netliquidation"]),
        cash: f(&sum["totalcashvalue"]),
        currency: sum["netliquidation"]["currency"].as_str().unwrap_or(target_cur).to_string(),
        holdings,
        market_open: None,
        status: if id.starts_with("DU") { format!("conto PAPER {id} (nessun soldo vero)") } else { format!("conto REALE {id}") },
    })
}

/// Calcola il prezzo limite con collar di slippage (es. 35 bps = +0,35% in acquisto, -0,35% in vendita).
/// Restituisce `None` se `collar_bps <= 0` o il prezzo di riferimento non e' valido (ordine a mercato).
pub fn collar_limit_price(ref_price: f64, buy: bool, collar_bps: f64) -> Option<f64> {
    if collar_bps <= 0.0 || !collar_bps.is_finite() || !ref_price.is_finite() || ref_price <= 0.0 {
        return None;
    }
    let f = (collar_bps.min(1000.0)) / 10_000.0;
    let lp = if buy { ref_price * (1.0 + f) } else { ref_price * (1.0 - f) };
    (lp.is_finite() && lp > 0.0).then_some(lp)
}

fn trim_dec(v: f64, dec: usize) -> String {
    let s = format!("{v:.dec$}");
    if s.contains('.') {
        s.trim_end_matches('0').trim_end_matches('.').to_string()
    } else {
        s
    }
}

/// Tronca per difetto a `dec` decimali (evita vendite arrotondate per eccesso oltre la quantita' posseduta).
pub fn floor_dec(v: f64, dec: usize) -> String {
    if !v.is_finite() || v <= 0.0 {
        return "0".into();
    }
    let p = 10f64.powi(dec as i32);
    let floored = (v * p).floor() / p;
    trim_dec(floored, dec)
}

static CID_SEQ: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(1);

/// Genera un client_order_id univoco di idempotenza (stile NautilusTrader / LEAN) per evitare doppi fill.
pub fn make_client_order_id(sym: &str, buy: bool) -> String {
    let ts = chrono::Utc::now().timestamp_millis();
    let seq = CID_SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed) % 10000;
    let clean: String = sym.chars().filter(|c| c.is_ascii_alphanumeric()).take(8).collect();
    format!("aegis-{}-{clean}-{ts}-{seq}", if buy { "b" } else { "s" })
}

/// Genera un UUID v4 deterministico/univoco (8-4-4-4-12) richiesto da Bitvavo `clientOrderId`.
pub fn make_bitvavo_uuid() -> String {
    let ts = chrono::Utc::now().timestamp_nanos_opt().unwrap_or_else(|| chrono::Utc::now().timestamp_millis() * 1_000_000);
    let seq = CID_SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let mut sha = Sha256::new();
    sha.update(ts.to_le_bytes());
    sha.update(seq.to_le_bytes());
    sha.update(std::process::id().to_le_bytes());
    let mut d: [u8; 16] = sha.finalize()[..16].try_into().unwrap();
    d[6] = (d[6] & 0x0f) | 0x40;
    d[8] = (d[8] & 0x3f) | 0x80;
    format!(
        "{:02x}{:02x}{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}",
        d[0], d[1], d[2], d[3], d[4], d[5], d[6], d[7], d[8], d[9], d[10], d[11], d[12], d[13], d[14], d[15]
    )
}

/// Vero se un codice HTTP indica rate-limit (429) o errore transitorio lato server (5xx).
pub fn is_retryable_http(status: u16) -> bool {
    status == 429 || (500..=599).contains(&status)
}

#[derive(Clone, Debug)]
struct BitvavoMarketRules {
    status: String,
    tick_size: f64,
    tick_decimals: usize,
    qty_decimals: usize,
    notional_decimals: usize,
    min_quote: f64,
    min_base: f64,
}

static BV_MARKETS_CACHE: std::sync::OnceLock<std::sync::Mutex<Option<(std::time::Instant, HashMap<String, BitvavoMarketRules>)>>> = std::sync::OnceLock::new();

fn count_decimals_str(s: &str) -> usize {
    s.trim()
        .split_once('.')
        .map(|(_, frac)| frac.trim_end_matches('0').len())
        .unwrap_or(0)
}

fn bitvavo_market_rules(market: &str) -> Result<BitvavoMarketRules, String> {
    let cache = BV_MARKETS_CACHE.get_or_init(|| std::sync::Mutex::new(None));
    {
        let g = cache.lock().unwrap_or_else(|e| e.into_inner());
        if let Some((at, map)) = g.as_ref() {
            if at.elapsed() < Duration::from_secs(3600) {
                if let Some(r) = map.get(market) {
                    if r.status != "trading" {
                        return Err(format!("{market}: mercato in stato '{}' su Bitvavo", r.status));
                    }
                    return Ok(r.clone());
                }
            }
        }
    }
    let resp = agent().get("https://api.bitvavo.com/v2/markets").call().map_err(api_error)?;
    let arr: Value = resp.into_json().map_err(|e| e.to_string())?;
    let mut map = HashMap::new();
    for x in arr.as_array().into_iter().flatten() {
        let Some(mkt) = x["market"].as_str() else { continue };
        let status = x["status"].as_str().unwrap_or("").to_string();
        let tick_s = x["tickSize"].as_str().unwrap_or("0");
        let tick_size = tick_s.parse::<f64>().unwrap_or(0.0);
        let tick_decimals = count_decimals_str(tick_s);
        let qty_decimals = x["quantityDecimals"].as_u64().unwrap_or(8).min(8) as usize;
        let notional_decimals = x["notionalDecimals"].as_u64().unwrap_or(2).min(6) as usize;
        let min_quote = x["minOrderInQuoteAsset"].as_str().and_then(|s| s.parse::<f64>().ok()).unwrap_or(5.0);
        let min_base = x["minOrderInBaseAsset"].as_str().and_then(|s| s.parse::<f64>().ok()).unwrap_or(0.0);
        map.insert(mkt.to_string(), BitvavoMarketRules { status, tick_size, tick_decimals, qty_decimals, notional_decimals, min_quote, min_base });
    }
    let r = map.get(market).cloned().ok_or_else(|| format!("{market}: coppia non quotata su Bitvavo"))?;
    *cache.lock().unwrap_or_else(|e| e.into_inner()) = Some((std::time::Instant::now(), map));
    if r.status != "trading" {
        return Err(format!("{market}: mercato in stato '{}' su Bitvavo", r.status));
    }
    Ok(r)
}

pub fn bitvavo_round_tick(price: f64, tick_size: f64, tick_decimals: usize, buy: bool) -> String {
    if !price.is_finite() || price <= 0.0 {
        return "0".into();
    }
    if tick_size.is_finite() && tick_size > 0.0 {
        let steps = if buy { (price / tick_size + 1e-12).floor() } else { (price / tick_size - 1e-12).ceil() };
        let aligned = (steps.max(1.0)) * tick_size;
        return trim_dec(aligned, tick_decimals);
    }
    trim_dec(price, tick_decimals)
}

/// Costruisce il payload ordine per Alpaca (Market o Limit con collar) con `client_order_id` di idempotenza.
pub fn build_alpaca_order(bsym: &str, buy: bool, amount: f64, qty: f64, limit_px: Option<f64>) -> Value {
    let cid = make_client_order_id(bsym, buy);
    if let Some(lp) = limit_px {
        let q = if buy { amount / lp } else { qty };
        json!({
            "symbol": bsym,
            "side": if buy { "buy" } else { "sell" },
            "type": "limit",
            "limit_price": format!("{lp:.2}"),
            "qty": floor_dec(q, 9),
            "time_in_force": "day",
            "client_order_id": cid
        })
    } else {
        let mut o = json!({ "symbol": bsym, "side": if buy { "buy" } else { "sell" }, "type": "market", "time_in_force": "day", "client_order_id": cid });
        if buy {
            o["notional"] = json!(floor_dec(amount, 2));
        } else {
            o["qty"] = json!(floor_dec(qty, 9));
        }
        o
    }
}

/// Costruisce il payload ordine per Bitvavo (Market o Limit IOC con collar e `clientOrderId` UUID v4).
#[allow(dead_code)]
pub fn build_bitvavo_order(bsym: &str, buy: bool, amount: f64, qty: f64, limit_px: Option<f64>) -> Value {
    build_bitvavo_order_with_rules(bsym, buy, amount, qty, limit_px, 0.0, 6, 8, 2)
}

fn build_bitvavo_order_with_rules(
    bsym: &str,
    buy: bool,
    amount: f64,
    qty: f64,
    limit_px: Option<f64>,
    tick_size: f64,
    tick_decimals: usize,
    qty_decimals: usize,
    notional_decimals: usize,
) -> Value {
    let cid = make_bitvavo_uuid();
    if let Some(lp) = limit_px {
        let q = if buy { amount / lp } else { qty };
        json!({
            "market": bsym,
            "side": if buy { "buy" } else { "sell" },
            "orderType": "limit",
            "price": bitvavo_round_tick(lp, tick_size, tick_decimals, buy),
            "amount": floor_dec(q, qty_decimals),
            "timeInForce": "IOC",
            "operatorId": 1,
            "clientOrderId": cid
        })
    } else {
        let mut o = json!({
            "market": bsym,
            "side": if buy { "buy" } else { "sell" },
            "orderType": "market",
            "operatorId": 1,
            "clientOrderId": cid
        });
        if buy {
            o["amountQuote"] = json!(floor_dec(amount, notional_decimals));
        } else {
            o["amount"] = json!(floor_dec(qty, qty_decimals));
        }
        o
    }
}

/// Costruisce il payload ordine per Interactive Brokers Client Portal Gateway (MKT o LMT).
pub fn build_ibkr_order(conid: i64, sym: &str, buy: bool, qty_whole: f64, limit_px: Option<f64>, coid: &str) -> Value {
    let mut item = json!({
        "conid": conid,
        "orderType": if limit_px.is_some() { "LMT" } else { "MKT" },
        "side": if buy { "BUY" } else { "SELL" },
        "quantity": qty_whole,
        "tif": "DAY",
        "cOID": coid
    });
    if let Some(lp) = limit_px {
        item["price"] = json!((lp * 100.0).round() / 100.0);
    }
    let _ = sym;
    json!({ "orders": [item] })
}

fn ib_place_in(sym: &str, buy: bool, qty: f64, limit_px: Option<f64>, target_cur: &str) -> Result<Value, String> {
    let q = qty.floor();
    if q < 1.0 {
        return Err("importo troppo piccolo per comprare o vendere un'azione intera".into());
    }
    let id = ib_account_id()?;
    let (conid, cur) = ib_contract(sym)?;
    let native_limit = match limit_px {
        Some(lp_tgt) => {
            let fx = ib_fx_to_cur(&cur, target_cur)?;
            Some(ib_eur_to_native_limit(lp_tgt, fx)?)
        }
        None => None,
    };
    let coid = make_client_order_id(sym, buy);
    let order = build_ibkr_order(conid, sym, buy, q, native_limit, &coid);
    let mut r = ib("POST", &format!("/iserver/account/{id}/orders"), Some(&order))?;
    // IBKR puo' chiedere di confermare avvisi precauzionali: l'utente ha gia' approvato l'ordine in AEGIS
    let mut notes = Vec::new();
    for _ in 0..5 {
        let first = r.as_array().and_then(|a| a.first()).cloned().unwrap_or(Value::Null);
        let Some(reply_id) = first["id"].as_str().filter(|_| first.get("order_id").is_none()) else { break };
        notes.extend(first["message"].as_array().into_iter().flatten().filter_map(|m| m.as_str().map(String::from)));
        r = ib("POST", &format!("/iserver/reply/{reply_id}"), Some(&json!({ "confirmed": true })))?;
    }
    let first = r.as_array().and_then(|a| a.first()).cloned().unwrap_or(Value::Null);
    if let Some(e) = r["error"].as_str().or(first["error"].as_str()) {
        return Err(format!("Interactive Brokers: {e}"));
    }
    Ok(json!({ "status": first["order_status"].as_str().unwrap_or("inviato"), "id": first["order_id"], "avvisi": notes }))
}

fn ib_cancel_all() -> Result<(), String> {
    let id = ib_account_id()?;
    let o = ib("GET", "/iserver/account/orders?force=true", None)?;
    let mut errs = Vec::new();
    for x in o["orders"].as_array().into_iter().flatten() {
        let st = x["status"].as_str().unwrap_or("");
        if ["PreSubmitted", "Submitted", "PendingSubmit", "Inactive"].contains(&st) {
            if let Some(oid) = x["orderId"].as_i64().map(|v| v.to_string()).or(x["orderId"].as_str().map(String::from)) {
                if let Err(e) = ib("DELETE", &format!("/iserver/account/{id}/order/{oid}"), None) {
                    errs.push(format!("ordine {oid}: {e}"));
                }
            }
        }
    }
    if !errs.is_empty() {
        return Err(format!("impossibile annullare alcuni ordini IBKR: {}", errs.join("; ")));
    }
    Ok(())
}

// ---------------------------------------------------------------- Binance & Binance Testnet

fn binance_base(broker: &str) -> &'static str {
    if broker == "binance_testnet" { "https://testnet.binance.vision" } else { "https://api.binance.com" }
}

fn binance_quote_asset(broker: &str) -> &'static str {
    if broker == "binance_testnet" { "USDT" } else { "EUR" }
}

pub fn binance_query_signed(secret: &str, params: &str, ts_ms: i64) -> String {
    let q = if params.is_empty() {
        format!("timestamp={ts_ms}&recvWindow=10000")
    } else {
        format!("{params}&timestamp={ts_ms}&recvWindow=10000")
    };
    let sig = hmac_hex(secret, &q);
    format!("{q}&signature={sig}")
}

fn binance(broker: &str, method: &str, path: &str, params: &str) -> Result<Value, String> {
    let (k, s) = keys(broker)?;
    let max_tries = if method == "GET" { 3 } else { 1 };
    let mut last_err = None;
    for attempt in 0..max_tries {
        let ts = chrono::Utc::now().timestamp_millis();
        let signed = binance_query_signed(&s, params, ts);
        let url = format!("{}{path}?{signed}", binance_base(broker));
        let req = agent().request(method, &url).set("X-MBX-APIKEY", &k).set("Accept", "application/json");
        let res = req.call();
        match res {
            Ok(resp) => {
                let txt = resp.into_string().unwrap_or_default();
                return Ok(if txt.trim().is_empty() { Value::Null } else { serde_json::from_str(&txt).unwrap_or(Value::String(txt)) });
            }
            Err(e) => {
                let retryable = match &e {
                    ureq::Error::Status(code, _) => is_retryable_http(*code),
                    ureq::Error::Transport(_) => true,
                };
                last_err = Some(api_error(e));
                if retryable && attempt + 1 < max_tries {
                    std::thread::sleep(Duration::from_millis(300u64 << attempt));
                    continue;
                }
                break;
            }
        }
    }
    Err(last_err.unwrap_or_else(|| "errore chiamata Binance".into()))
}

pub fn binance_prices(broker: &str) -> Result<HashMap<String, f64>, String> {
    let mut last_err = None;
    let url = format!("{}/api/v3/ticker/price", binance_base(broker));
    for attempt in 0..3 {
        match agent().get(&url).call() {
            Ok(resp) => {
                let v: Value = resp.into_json().map_err(|e| e.to_string())?;
                return Ok(v
                    .as_array()
                    .into_iter()
                    .flatten()
                    .filter_map(|x| {
                        let m = x["symbol"].as_str()?.to_string();
                        let px = x["price"].as_str()?.parse::<f64>().ok()?;
                        (px.is_finite() && px > 0.0).then_some((m, px))
                    })
                    .collect());
            }
            Err(e) => {
                let retryable = match &e {
                    ureq::Error::Status(code, _) => is_retryable_http(*code),
                    ureq::Error::Transport(_) => true,
                };
                last_err = Some(api_error(e));
                if retryable && attempt + 1 < 3 {
                    std::thread::sleep(Duration::from_millis(300u64 << attempt));
                    continue;
                }
                break;
            }
        }
    }
    Err(last_err.unwrap_or_else(|| "errore lettura prezzi Binance".into()))
}

fn binance_account(broker: &str) -> Result<Account, String> {
    let a = binance(broker, "GET", "/api/v3/account", "")?;
    let prices = binance_prices(broker)?;
    let quote_cur = binance_quote_asset(broker);
    let mut cash = 0.0;
    let mut locked_cash = 0.0;
    let mut locked_assets = 0.0;
    let mut holdings = Vec::new();
    for b in a["balances"].as_array().into_iter().flatten() {
        let asset = b["asset"].as_str().unwrap_or("");
        let free: f64 = b["free"].as_str().and_then(|s| s.parse::<f64>().ok()).unwrap_or(0.0).max(0.0);
        let locked: f64 = b["locked"].as_str().and_then(|s| s.parse::<f64>().ok()).unwrap_or(0.0).max(0.0);
        if free + locked <= 0.0 {
            continue;
        }
        if asset == quote_cur {
            cash += free;
            locked_cash += locked;
            continue;
        }
        let px = prices.get(&format!("{asset}{quote_cur}")).copied().unwrap_or(0.0);
        locked_assets += locked * px;
        if free > 0.0 && px > 0.0 {
            holdings.push(Holding { symbol: format!("{asset}-USD"), qty: free, price: px, value: free * px });
        }
    }
    let equity = cash + locked_cash + locked_assets + holdings.iter().map(|h| h.value).sum::<f64>();
    Ok(Account {
        equity,
        cash,
        currency: quote_cur.into(),
        holdings,
        market_open: Some(true),
        status: if broker == "binance_testnet" { "Testnet attiva (nessun soldo vero)".into() } else { "Spot attivo".into() },
    })
}

fn binance_place(broker: &str, bsym: &str, buy: bool, amount: f64, qty: f64, limit_px: Option<f64>) -> Result<Value, String> {
    let side = if buy { "BUY" } else { "SELL" };
    let cid = make_client_order_id(bsym, buy);
    let params = if let Some(lp) = limit_px {
        let q = if buy { amount / lp } else { qty };
        let qs = floor_dec(q, 6);
        if qs == "0" {
            return Err("quantita' troppo piccola dopo arrotondamento per difetto".into());
        }
        format!("symbol={bsym}&side={side}&type=LIMIT&timeInForce=GTC&quantity={qs}&price={}&newClientOrderId={cid}", trim_dec(lp, 6))
    } else if buy {
        format!("symbol={bsym}&side=BUY&type=MARKET&quoteOrderQty={}&newClientOrderId={cid}", floor_dec(amount, 2))
    } else {
        let qs = floor_dec(qty, 6);
        if qs == "0" {
            return Err("quantita' troppo piccola dopo arrotondamento per difetto".into());
        }
        format!("symbol={bsym}&side=SELL&type=MARKET&quantity={qs}&newClientOrderId={cid}")
    };
    binance(broker, "POST", "/api/v3/order", &params)
}

fn binance_cancel_all(broker: &str) -> Result<(), String> {
    let open = binance(broker, "GET", "/api/v3/openOrders", "")?;
    let mut syms = Vec::new();
    for o in open.as_array().into_iter().flatten() {
        if let Some(s) = o["symbol"].as_str() {
            if !syms.contains(&s.to_string()) {
                syms.push(s.to_string());
            }
        }
    }
    let mut errs = Vec::new();
    for s in syms {
        if let Err(e) = binance(broker, "DELETE", "/api/v3/openOrders", &format!("symbol={s}")) {
            errs.push(format!("{s}: {e}"));
        }
    }
    if errs.is_empty() { Ok(()) } else { Err(errs.join("; ")) }
}

// ---------------------------------------------------------------- Kraken

pub fn kraken_signature(secret_b64: &str, path: &str, nonce: &str, post_data: &str) -> Result<String, String> {
    let sec_bytes = b64_decode(secret_b64).map_err(|_| "API secret Kraken non in formato Base64 valido".to_string())?;
    let mut sha = Sha256::new();
    sha.update(nonce.as_bytes());
    sha.update(post_data.as_bytes());
    let sha_digest = sha.finalize();
    let mut mac = Hmac::<Sha512>::new_from_slice(&sec_bytes).map_err(|_| "chiave HMAC Kraken non valida".to_string())?;
    mac.update(path.as_bytes());
    mac.update(&sha_digest);
    Ok(b64_encode(&mac.finalize().into_bytes()))
}

static KRAKEN_NONCE: std::sync::atomic::AtomicI64 = std::sync::atomic::AtomicI64::new(0);

fn kraken_private(path: &str, params: &str) -> Result<Value, String> {
    let (k, s) = keys("kraken")?;
    let ts_ms = chrono::Utc::now().timestamp_millis();
    let nonce_val = loop {
        let prev = KRAKEN_NONCE.load(std::sync::atomic::Ordering::SeqCst);
        let next = ts_ms.max(prev + 1);
        if KRAKEN_NONCE.compare_exchange(prev, next, std::sync::atomic::Ordering::SeqCst, std::sync::atomic::Ordering::SeqCst).is_ok() {
            break next;
        }
    };
    let nonce = nonce_val.to_string();
    let body = if params.is_empty() { format!("nonce={nonce}") } else { format!("nonce={nonce}&{params}") };
    let sig = kraken_signature(&s, path, &nonce, &body)?;
    let resp = agent()
        .post(&format!("https://api.kraken.com{path}"))
        .set("API-Key", &k)
        .set("API-Sign", &sig)
        .set("Content-Type", "application/x-www-form-urlencoded")
        .send_string(&body)
        .map_err(api_error)?;
    let v: Value = resp.into_json().map_err(|e| e.to_string())?;
    if let Some(errs) = v["error"].as_array() {
        if !errs.is_empty() {
            let msg: Vec<&str> = errs.iter().filter_map(|e| e.as_str()).collect();
            return Err(format!("Kraken: {}", msg.join("; ")));
        }
    }
    Ok(v["result"].clone())
}

pub fn kraken_prices() -> Result<HashMap<String, f64>, String> {
    let resp = agent().get("https://api.kraken.com/0/public/Ticker").call().map_err(api_error)?;
    let v: Value = resp.into_json().map_err(|e| e.to_string())?;
    let mut out = HashMap::new();
    if let Some(obj) = v["result"].as_object() {
        for (pair, val) in obj {
            if pair.ends_with("EUR") {
                if let Some(px) = val["c"][0].as_str().and_then(|s| s.parse::<f64>().ok()).filter(|x| x.is_finite() && *x > 0.0) {
                    out.insert(pair.clone(), px);
                    let base = pair.strip_suffix("ZEUR").or_else(|| pair.strip_suffix("EUR")).unwrap_or(pair);
                    let ysym = kraken_asset_to_yahoo(base);
                    out.entry(to_broker("kraken", &ysym)).or_insert(px);
                }
            }
        }
    }
    Ok(out)
}

fn kraken_account() -> Result<Account, String> {
    let bal = kraken_private("/0/private/Balance", "")?;
    let prices = kraken_prices()?;
    let mut cash = 0.0;
    let mut holdings = Vec::new();
    if let Some(obj) = bal.as_object() {
        for (asset, val) in obj {
            let qty: f64 = val.as_str().and_then(|s| s.parse::<f64>().ok()).unwrap_or(0.0).max(0.0);
            if qty <= 0.0 {
                continue;
            }
            if asset == "ZEUR" || asset == "EUR" {
                cash += qty;
                continue;
            }
            let ysym = kraken_asset_to_yahoo(asset);
            let kb = to_broker("kraken", &ysym);
            let kb_alt = format!("{asset}ZEUR");
            let px = prices.get(&kb).or_else(|| prices.get(&kb_alt)).or_else(|| prices.get(&format!("{asset}EUR"))).copied().unwrap_or(0.0);
            if px > 0.0 {
                holdings.push(Holding { symbol: ysym, qty, price: px, value: qty * px });
            }
        }
    }
    let equity = cash + holdings.iter().map(|h| h.value).sum::<f64>();
    Ok(Account { equity, cash, currency: "EUR".into(), holdings, market_open: Some(true), status: "attivo".into() })
}

fn kraken_place(bsym: &str, buy: bool, amount: f64, qty: f64, limit_px: Option<f64>) -> Result<Value, String> {
    let side = if buy { "buy" } else { "sell" };
    let body = if let Some(lp) = limit_px {
        let q = if buy { amount / lp } else { qty };
        let qs = floor_dec(q, 6);
        if qs == "0" {
            return Err("quantita' troppo piccola dopo arrotondamento per difetto".into());
        }
        format!("pair={bsym}&type={side}&ordertype=limit&volume={qs}&price={}", trim_dec(lp, 4))
    } else {
        let q = if buy {
            let prices = kraken_prices()?;
            let px = prices.get(bsym).copied().filter(|&x| x > 0.0).ok_or("prezzo Kraken non disponibile per calcolare il volume")?;
            amount / px
        } else {
            qty
        };
        let qs = floor_dec(q, 6);
        if qs == "0" {
            return Err("quantita' troppo piccola dopo arrotondamento per difetto".into());
        }
        format!("pair={bsym}&type={side}&ordertype=market&volume={qs}")
    };
    kraken_private("/0/private/AddOrder", &body)
}

// ---------------------------------------------------------------- Trading 212 (Demo & Live Invest)

fn t212_base(broker: &str) -> &'static str {
    if broker.contains("demo") { "https://demo.trading212.com/api/v0" } else { "https://live.trading212.com/api/v0" }
}

fn t212(broker: &str, method: &str, path: &str, body: Option<&Value>) -> Result<Value, String> {
    let (k, s) = keys(broker)?;
    let auth = format!("Basic {}", b64_encode(format!("{k}:{s}").as_bytes()));
    let url = format!("{}{path}", t212_base(broker));
    let max_tries = if method == "GET" { 3 } else { 1 };
    let mut last_err = None;
    for attempt in 0..max_tries {
        let req = agent().request(method, &url).set("Authorization", &auth).set("Accept", "application/json");
        let res = match body {
            Some(b) => req.send_json(b.clone()),
            None => req.call(),
        };
        match res {
            Ok(resp) => {
                let txt = resp.into_string().unwrap_or_default();
                return Ok(if txt.trim().is_empty() { Value::Null } else { serde_json::from_str(&txt).unwrap_or(Value::String(txt)) });
            }
            Err(e) => {
                let retryable = match &e {
                    ureq::Error::Status(code, _) => is_retryable_http(*code),
                    ureq::Error::Transport(_) => true,
                };
                last_err = Some(api_error(e));
                if retryable && attempt + 1 < max_tries {
                    std::thread::sleep(Duration::from_millis(400u64 << attempt));
                    continue;
                }
                break;
            }
        }
    }
    Err(last_err.unwrap_or_else(|| "errore chiamata Trading 212".into()))
}

static T212_CACHE: std::sync::Mutex<Option<HashMap<String, Vec<(String, String)>>>> = std::sync::Mutex::new(None);

fn t212_instruments(broker: &str) -> Result<Vec<(String, String)>, String> {
    {
        let g = T212_CACHE.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(list) = g.as_ref().and_then(|m| m.get(broker)) {
            if !list.is_empty() {
                return Ok(list.clone());
            }
        }
    }
    let v = t212(broker, "GET", "/equity/metadata/instruments", None)?;
    let list: Vec<(String, String)> = v
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|x| Some((x["ticker"].as_str()?.to_string(), x["shortName"].as_str().unwrap_or("").to_string())))
        .collect();
    let mut g = T212_CACHE.lock().unwrap_or_else(|e| e.into_inner());
    g.get_or_insert_with(HashMap::new).insert(broker.to_string(), list.clone());
    Ok(list)
}

pub fn t212_find_ticker(instruments: &[(String, String)], yahoo_sym: &str) -> Option<String> {
    let (base, suf) = yahoo_sym.rsplit_once('.').map(|(b, s)| (b.to_uppercase(), s.to_uppercase())).unwrap_or((yahoo_sym.to_uppercase(), String::new()));
    let base_dot = base.replace('-', ".");
    let want_us = suf.is_empty();
    let ex_hint = match suf.as_str() {
        "MI" => "m_eq",
        "DE" | "F" => "d_eq",
        "PA" => "p_eq",
        "AS" => "a_eq",
        "L" => "l_eq",
        "SW" => "s_eq",
        "MC" => "e_eq",
        _ => "",
    };
    if want_us {
        if let Some((t, _)) = instruments.iter().find(|(t, sn)| t.ends_with("_US_EQ") && (sn.eq_ignore_ascii_case(&base) || sn.eq_ignore_ascii_case(&base_dot) || t.to_uppercase().starts_with(&format!("{base}_")))) {
            return Some(t.clone());
        }
        return None;
    } else if !ex_hint.is_empty() {
        if let Some((t, _)) = instruments.iter().find(|(t, sn)| {
            let tl = t.to_lowercase();
            tl.ends_with(ex_hint)
                && (sn.eq_ignore_ascii_case(&base)
                    || sn.eq_ignore_ascii_case(&base_dot)
                    || t.to_uppercase().starts_with(&format!("{base}{}", ex_hint.chars().next().unwrap_or('_').to_ascii_uppercase())))
        }) {
            return Some(t.clone());
        }
    }
    instruments.iter().find(|(t, sn)| !t.ends_with("_US_EQ") && (sn.eq_ignore_ascii_case(&base) || t.eq_ignore_ascii_case(yahoo_sym))).map(|(t, _)| t.clone())
}

pub fn t212_to_yahoo(ticker: &str, instruments: &[(String, String)]) -> String {
    let short = instruments.iter().find(|(t, _)| t == ticker).map(|(_, s)| s.as_str()).filter(|s| !s.is_empty());
    let base = short.unwrap_or_else(|| ticker.split('_').next().unwrap_or(ticker));
    let low = ticker.to_lowercase();
    if low.ends_with("_us_eq") {
        base.replace('.', "-")
    } else if low.contains("m_eq") {
        format!("{base}.MI")
    } else if low.contains("d_eq") {
        format!("{base}.DE")
    } else if low.contains("p_eq") {
        format!("{base}.PA")
    } else if low.contains("a_eq") {
        format!("{base}.AS")
    } else if low.contains("l_eq") {
        format!("{base}.L")
    } else if low.contains("s_eq") {
        format!("{base}.SW")
    } else {
        base.to_string()
    }
}

fn t212_account(broker: &str) -> Result<Account, String> {
    let cash_v = t212(broker, "GET", "/equity/account/cash", None)?;
    let port = t212(broker, "GET", "/equity/portfolio", None)?;
    let inst = t212_instruments(broker).unwrap_or_default();
    let cash = cash_v["free"].as_f64().unwrap_or(0.0);
    let total = cash_v["total"].as_f64().unwrap_or(0.0);
    let mut holdings = Vec::new();
    for p in port.as_array().into_iter().flatten() {
        let qty = p["quantity"].as_f64().unwrap_or(0.0);
        if qty == 0.0 {
            continue;
        }
        let t = p["ticker"].as_str().unwrap_or("");
        let px = p["currentPrice"].as_f64().unwrap_or(0.0);
        holdings.push(Holding { symbol: t212_to_yahoo(t, &inst), qty, price: px, value: qty * px });
    }
    let equity = if total > 0.0 { total } else { cash + holdings.iter().map(|h| h.value).sum::<f64>() };
    let cur = info(broker).map(|b| b.currency).unwrap_or("EUR").to_string();
    Ok(Account {
        equity,
        cash,
        currency: cur,
        holdings,
        market_open: None,
        status: if broker.contains("demo") { "Demo attiva (nessun soldo vero)".into() } else { "Invest attivo".into() },
    })
}

fn t212_place(broker: &str, sym: &str, buy: bool, amount: f64, qty: f64, limit_px: Option<f64>) -> Result<Value, String> {
    let inst = t212_instruments(broker)?;
    let ticker = t212_find_ticker(&inst, sym).ok_or_else(|| format!("{sym}: strumento non trovato su Trading 212"))?;
    let raw_q = if let Some(lp) = limit_px {
        if buy { amount / lp } else { qty }
    } else if qty > 0.0 {
        qty
    } else {
        return Err("quantita' non valida per ordine Trading 212".into());
    };
    let signed_q = if buy { raw_q } else { -raw_q };
    let q_round = (signed_q * 10000.0).trunc() / 10000.0;
    if q_round == 0.0 {
        return Err("quantita' troppo piccola per Trading 212".into());
    }
    if let Some(lp) = limit_px {
        t212(broker, "POST", "/equity/orders/limit", Some(&json!({ "ticker": ticker, "quantity": q_round, "limitPrice": (lp * 100.0).round() / 100.0, "timeValidity": "DAY" })))
    } else {
        t212(broker, "POST", "/equity/orders/market", Some(&json!({ "ticker": ticker, "quantity": q_round })))
    }
}

fn t212_cancel_all(broker: &str) -> Result<(), String> {
    let orders = t212(broker, "GET", "/equity/orders", None)?;
    let mut errs = Vec::new();
    for o in orders.as_array().into_iter().flatten() {
        if let Some(id) = o["id"].as_i64() {
            if let Err(e) = t212(broker, "DELETE", &format!("/equity/orders/{id}"), None) {
                errs.push(format!("{id}: {e}"));
            }
        }
    }
    if errs.is_empty() { Ok(()) } else { Err(errs.join("; ")) }
}

// ---------------------------------------------------------------- Tradier (Sandbox & Live USA)

fn tradier_base(broker: &str) -> &'static str {
    if broker == "tradier_sandbox" { "https://sandbox.tradier.com/v1" } else { "https://api.tradier.com/v1" }
}

fn tradier(broker: &str, method: &str, path: &str, form_body: Option<&str>) -> Result<(String, Value), String> {
    let (acct_id, token) = keys(broker)?;
    let full_path = path.replace("{id}", &acct_id);
    let url = format!("{}{full_path}", tradier_base(broker));
    let req = agent().request(method, &url).set("Authorization", &format!("Bearer {token}")).set("Accept", "application/json");
    let res = match form_body {
        Some(b) => req.set("Content-Type", "application/x-www-form-urlencoded").send_string(b),
        None => req.call(),
    };
    let resp = res.map_err(api_error)?;
    let txt = resp.into_string().unwrap_or_default();
    let val = if txt.trim().is_empty() { Value::Null } else { serde_json::from_str(&txt).unwrap_or(Value::String(txt)) };
    Ok((acct_id, val))
}

fn tradier_account(broker: &str) -> Result<Account, String> {
    let (_, bal) = tradier(broker, "GET", "/accounts/{id}/balances", None)?;
    let (_, pos) = tradier(broker, "GET", "/accounts/{id}/positions", None)?;
    let b = &bal["balances"];
    let equity = b["total_equity"].as_f64().unwrap_or(0.0);
    let cash = b["total_cash"].as_f64().or_else(|| b["cash"]["cash_available"].as_f64()).unwrap_or(0.0);
    let raw_p = &pos["positions"]["position"];
    let items: Vec<&Value> = if let Some(arr) = raw_p.as_array() {
        arr.iter().collect()
    } else if raw_p.is_object() {
        vec![raw_p]
    } else {
        vec![]
    };
    let mut holdings = Vec::new();
    for p in items {
        let qty = p["quantity"].as_f64().unwrap_or(0.0);
        if qty == 0.0 {
            continue;
        }
        let sym = from_broker(broker, p["symbol"].as_str().unwrap_or(""));
        let px = crate::bot::quote(&sym).and_then(|q| q["prezzo"].as_f64()).unwrap_or(0.0);
        holdings.push(Holding { symbol: sym, qty, price: px, value: qty * px });
    }
    Ok(Account {
        equity,
        cash,
        currency: "USD".into(),
        holdings,
        market_open: None,
        status: if broker == "tradier_sandbox" { "Sandbox attiva (nessun soldo vero)".into() } else { "attivo".into() },
    })
}

fn tradier_place(broker: &str, bsym: &str, buy: bool, qty: f64, limit_px: Option<f64>) -> Result<Value, String> {
    let q = qty.floor();
    if q < 1.0 {
        return Err("importo troppo piccolo per comprare o vendere un'azione intera".into());
    }
    let side = if buy { "buy" } else { "sell" };
    let body = if let Some(lp) = limit_px {
        format!("class=equity&symbol={bsym}&side={side}&quantity={q:.0}&type=limit&duration=day&price={lp:.2}")
    } else {
        format!("class=equity&symbol={bsym}&side={side}&quantity={q:.0}&type=market&duration=day")
    };
    tradier(broker, "POST", "/accounts/{id}/orders", Some(&body)).map(|(_, v)| v)
}

fn tradier_cancel_all(broker: &str) -> Result<(), String> {
    let (_, v) = tradier(broker, "GET", "/accounts/{id}/orders", None)?;
    let raw = &v["orders"]["order"];
    let items: Vec<&Value> = if let Some(arr) = raw.as_array() {
        arr.iter().collect()
    } else if raw.is_object() {
        vec![raw]
    } else {
        vec![]
    };
    for o in items {
        let st = o["status"].as_str().unwrap_or("");
        if matches!(st, "open" | "pending" | "partially_filled") {
            if let Some(oid) = o["id"].as_i64() {
                tradier(broker, "DELETE", &format!("/accounts/{{id}}/orders/{oid}"), None)?;
            }
        }
    }
    Ok(())
}

// ---------------------------------------------------------------- conto e ordini (dispatch unificato)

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
            if !a.is_object() {
                return Err(format!("risposta conto Alpaca non valida: {a}"));
            }
            let pos = alpaca(broker, "GET", "/v2/positions", None)?;
            if !pos.is_array() {
                return Err(format!("risposta posizioni Alpaca non valida: {pos}"));
            }
            let clock = alpaca(broker, "GET", "/v2/clock", None).ok();
            let holdings = pos
                .as_array()
                .into_iter()
                .flatten()
                .filter_map(|p| {
                    let q_avail = p.get("qty_available").map(&f).filter(|x| *x >= 0.0).unwrap_or_else(|| f(&p["qty"]));
                    if q_avail <= 0.0 {
                        return None;
                    }
                    let px = f(&p["current_price"]);
                    Some(Holding {
                        symbol: from_broker(broker, p["symbol"].as_str().unwrap_or("")),
                        qty: q_avail,
                        price: px,
                        value: if px > 0.0 { q_avail * px } else { f(&p["market_value"]) },
                    })
                })
                .collect();
            let raw_cash = f(&a["cash"]).max(0.0);
            let bp_non_margin = f(&a["non_marginable_buying_power"]).max(0.0);
            let bp = if bp_non_margin > 0.0 { bp_non_margin } else { f(&a["buying_power"]).max(0.0) };
            let cash = if bp > 0.0 { raw_cash.min(bp) } else { raw_cash };
            let mut st = a["status"].as_str().unwrap_or("").to_string();
            if a["trading_blocked"].as_bool() == Some(true) || a["account_blocked"].as_bool() == Some(true) {
                st.push_str(" [TRADING BLOCCATO]");
            }
            Ok(Account {
                equity: f(&a["equity"]),
                cash,
                currency: a["currency"].as_str().unwrap_or("USD").to_string(),
                holdings,
                market_open: clock.and_then(|c| c["is_open"].as_bool()),
                status: st,
            })
        }
        "bitvavo" => {
            let bal = bitvavo("GET", "/balance", None)?;
            let arr = bal.as_array().ok_or_else(|| format!("risposta saldo Bitvavo non valida: {bal}"))?;
            let prices = bitvavo_prices()?;
            let mut cash = 0.0;
            let mut locked_eur = 0.0;
            let mut holdings = Vec::new();
            let mut locked_assets_val = 0.0;
            let mut unpriced = Vec::new();
            for b in arr {
                let sym = b["symbol"].as_str().unwrap_or("").trim();
                let avail = f(&b["available"]).max(0.0);
                let in_ord = f(&b["inOrder"]).max(0.0);
                if avail + in_ord <= 0.0 {
                    continue;
                }
                if sym.eq_ignore_ascii_case("EUR") {
                    cash += avail;
                    locked_eur += in_ord;
                    continue;
                }
                let px = prices.get(&format!("{}-EUR", sym.to_uppercase())).copied().unwrap_or(0.0);
                if px <= 0.0 {
                    unpriced.push(format!("{sym} ({:.4})", avail + in_ord));
                    continue;
                }
                locked_assets_val += in_ord * px;
                if avail > 0.0 {
                    holdings.push(Holding { symbol: format!("{}-USD", sym.to_uppercase()), qty: avail, price: px, value: avail * px });
                }
            }
            let equity = cash + locked_eur + locked_assets_val + holdings.iter().map(|h| h.value).sum::<f64>();
            let mut notes = Vec::new();
            if locked_eur > 0.0 || locked_assets_val > 0.0 {
                notes.push(format!("in ordini aperti: {:.2} EUR", locked_eur + locked_assets_val));
            }
            if !unpriced.is_empty() {
                notes.push(format!("senza coppia EUR: {}", unpriced.join(", ")));
            }
            if let Ok(stk) = bitvavo("GET", "/stakingBalance", None) {
                let stk_items: Vec<String> = stk
                    .as_array()
                    .into_iter()
                    .flatten()
                    .filter_map(|x| {
                        let s = x["symbol"].as_str()?;
                        let amt = f(&x["amount"]);
                        (amt > 0.0).then(|| format!("{s} {amt:.4}"))
                    })
                    .collect();
                if !stk_items.is_empty() {
                    notes.push(format!("Fixed Staking (non tradabile): {}", stk_items.join(", ")));
                }
            }
            let status = if notes.is_empty() {
                if arr.is_empty() {
                    "attivo (saldo spot 0 EUR su /v2/balance)".into()
                } else {
                    "attivo".into()
                }
            } else {
                format!("attivo · {}", notes.join(" · "))
            };
            Ok(Account { equity, cash, currency: "EUR".into(), holdings, market_open: Some(true), status })
        }
        "binance" | "binance_testnet" => binance_account(broker),
        "kraken" => kraken_account(),
        "trading212_demo" | "trading212_live" | "trading212_demo_us" | "trading212_live_us" => t212_account(broker),
        "tradier_sandbox" | "tradier_live" => tradier_account(broker),
        "ibkr" => ib_account_in("EUR"),
        "ibkr_us" => ib_account_in("USD"),
        _ => Err("broker sconosciuto".into()),
    }
}

/// Invia un ordine a mercato oppure limite (se `limit_px` e' `Some`, ordine Limit con collar di slippage).
pub fn place(broker: &str, sym: &str, buy: bool, amount: f64, qty: f64, limit_px: Option<f64>) -> Result<Value, String> {
    if buy && (!amount.is_finite() || amount <= 0.0) {
        return Err("importo ordine di acquisto non valido (<= 0)".into());
    }
    if !buy && (!qty.is_finite() || qty <= 0.0) {
        return Err("quantita' ordine di vendita non valida (<= 0)".into());
    }
    if let Some(lp) = limit_px {
        if !lp.is_finite() || lp <= 0.0 {
            return Err("prezzo limite non valido (<= 0)".into());
        }
    }
    let bsym = to_broker(broker, sym);
    match broker {
        "alpaca_paper" | "alpaca_live" => {
            let o = build_alpaca_order(&bsym, buy, amount, qty, limit_px);
            if o.get("qty").and_then(|v| v.as_str()) == Some("0") {
                return Err("quantita' troppo piccola dopo arrotondamento per difetto".into());
            }
            alpaca(broker, "POST", "/v2/orders", Some(&o))
        }
        "bitvavo" => {
            let rules = bitvavo_market_rules(&bsym)?;
            if buy && amount + 1e-9 < rules.min_quote {
                return Err(format!("{bsym}: importo ({amount:.2} EUR) sotto il minimo Bitvavo ({:.2} EUR)", rules.min_quote));
            }
            if !buy && rules.min_base > 0.0 && qty + 1e-12 < rules.min_base {
                return Err(format!("{bsym}: quantita' ({qty:.8}) sotto il minimo Bitvavo ({:.8})", rules.min_base));
            }
            let o = build_bitvavo_order_with_rules(
                &bsym,
                buy,
                amount,
                qty,
                limit_px,
                rules.tick_size,
                rules.tick_decimals,
                rules.qty_decimals,
                rules.notional_decimals,
            );
            if o.get("amount").and_then(|v| v.as_str()) == Some("0") || o.get("amountQuote").and_then(|v| v.as_str()) == Some("0") {
                return Err("quantita' troppo piccola dopo arrotondamento per difetto".into());
            }
            bitvavo("POST", "/order", Some(&o))
        }
        "binance" | "binance_testnet" => binance_place(broker, &bsym, buy, amount, qty, limit_px),
        "kraken" => kraken_place(&bsym, buy, amount, qty, limit_px),
        "trading212_demo" | "trading212_live" | "trading212_demo_us" | "trading212_live_us" => t212_place(broker, sym, buy, amount, qty, limit_px),
        "tradier_sandbox" | "tradier_live" => tradier_place(broker, &bsym, buy, qty, limit_px),
        "ibkr" => ib_place_in(sym, buy, qty, limit_px, "EUR"),
        "ibkr_us" => ib_place_in(sym, buy, qty, limit_px, "USD"),
        _ => Err("broker sconosciuto".into()),
    }
}

/// Chiude completamente una posizione su Alpaca (`DELETE /v2/positions/{sym}`) evitando dust frazionario.
pub fn close_position(broker: &str, sym: &str) -> Result<Value, String> {
    let bsym = to_broker(broker, sym);
    match broker {
        "alpaca_paper" | "alpaca_live" => alpaca(broker, "DELETE", &format!("/v2/positions/{bsym}"), None),
        _ => Err("close_position non supportato per questo broker".into()),
    }
}

/// Annulla tutti gli ordini aperti (kill-switch).
pub fn cancel_all(broker: &str) -> Result<(), String> {
    match broker {
        "alpaca_paper" | "alpaca_live" => alpaca(broker, "DELETE", "/v2/orders", None).map(|_| ()),
        "bitvavo" => bitvavo("DELETE", "/orders?operatorId=1", None).map(|_| ()),
        "binance" | "binance_testnet" => binance_cancel_all(broker),
        "kraken" => kraken_private("/0/private/CancelAll", "").map(|_| ()),
        "trading212_demo" | "trading212_live" | "trading212_demo_us" | "trading212_live_us" => t212_cancel_all(broker),
        "tradier_sandbox" | "tradier_live" => tradier_cancel_all(broker),
        "ibkr" | "ibkr_us" => ib_cancel_all(),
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
        assert_eq!(brokers_for("aegis_crypto.toml"), vec!["bitvavo", "binance_testnet", "binance", "kraken"]);
        assert_eq!(brokers_for("aegis_europa.toml"), vec!["ibkr", "trading212_demo", "trading212_live"]);
        assert_eq!(brokers_for("aegis.toml").len(), 7);
        assert_eq!(to_broker("binance", "BTC-USD"), "BTCEUR");
        assert_eq!(to_broker("binance_testnet", "BTC-USD"), "BTCUSDT");
        assert_eq!(from_broker("binance", "ETHEUR"), "ETH-USD");
        assert_eq!(from_broker("binance_testnet", "SOLUSDT"), "SOL-USD");
        assert_eq!(to_broker("kraken", "BTC-USD"), "XBTEUR");
        assert_eq!(from_broker("kraken", "XXBTZEUR"), "BTC-USD");
        assert!(whole_shares("ibkr") && whole_shares("ibkr_us") && whole_shares("tradier_sandbox"));
        assert!(!whole_shares("trading212_demo") && !whole_shares("alpaca_paper"));
        assert_eq!(b64_encode(b"foobar"), "Zm9vYmFy");
        assert_eq!(b64_decode("Zm9vYmFy").unwrap(), b"foobar");
        let sig_k = kraken_signature("kQH5HW/8p1uGOVjbgWA7FunAmGO8lsSUXNsu3eow76sz84Q18fWxnyRzBHCd3pd5nE9qa99HAZtuZuj6F1huXg==", "/0/private/AddOrder", "1616492376594", "nonce=1616492376594&ordertype=limit&pair=XBTUSD&price=37500&type=buy&volume=1.25").unwrap();
        assert_eq!(sig_k, "4/dpxb3iT4tp/ZCVEwSnEsLxx0bqyhLpdfOpc6fn7OR8+UClSV5n9E6aSS8MPtnRfp32bAb0nmbRn6H8ndwLUQ==");
        let inst = vec![("AAPL_US_EQ".into(), "AAPL".into()), ("XOM_US_EQ".into(), "XOM".into()), ("DIA_US_EQ".into(), "DIA".into()), ("ENIm_EQ".into(), "ENI".into()), ("SAPd_EQ".into(), "SAP".into()), ("DIAm_EQ".into(), "DIA".into())];
        assert_eq!(t212_find_ticker(&inst, "AAPL").as_deref(), Some("AAPL_US_EQ"));
        assert_eq!(t212_find_ticker(&inst, "ENI.MI").as_deref(), Some("ENIm_EQ"));
        assert_eq!(t212_find_ticker(&inst, "SAP.DE").as_deref(), Some("SAPd_EQ"));
        assert_eq!(t212_find_ticker(&inst, "DIA.MI").as_deref(), Some("DIAm_EQ"));
        assert_eq!(t212_find_ticker(&inst, "XOM.MI"), None);
        assert_eq!(ib_exchange("ENI.MI"), ("ENI".to_string(), "BVME", "EUR"));
        assert_eq!(ib_exchange("NESN.SW"), ("NESN".to_string(), "EBS", "CHF"));
        assert_eq!(ib_exchange("AAPL").1, "SMART");
        for s in ["ENI.MI", "SAP.DE", "MC.PA", "ASML.AS", "IBE.MC", "NESN.SW"] {
            let (b, ex, _) = ib_exchange(s);
            assert_eq!(format!("{b}.{}", yahoo_suffix(ex).unwrap()), s);
        }
    }

    #[test]
    fn limit_collar_and_order_payloads() {
        assert_eq!(collar_limit_price(100.0, true, 0.0), None);
        let buy_lp = collar_limit_price(100.0, true, 35.0).unwrap();
        let sell_lp = collar_limit_price(100.0, false, 35.0).unwrap();
        assert!((buy_lp - 100.35).abs() < 1e-9);
        assert!((sell_lp - 99.65).abs() < 1e-9);

        let a_lmt = build_alpaca_order("AAPL", true, 500.0, 5.0, Some(buy_lp));
        assert_eq!(a_lmt["type"], "limit");
        assert_eq!(a_lmt["limit_price"], "100.35");

        let b_lmt = build_bitvavo_order("BTC-EUR", false, 500.0, 0.01, Some(50000.0));
        assert_eq!(b_lmt["orderType"], "limit");
        assert_eq!(b_lmt["price"], "50000");
        assert_eq!(b_lmt["timeInForce"], "IOC");
        assert_eq!(b_lmt["operatorId"], 1);
        assert_eq!(b_lmt["clientOrderId"].as_str().unwrap_or("").len(), 36);

        // FIX C9: su BUY limit qty deve essere amount / lp (non la vecchia qty pre-collar)
        let a_buy_lmt = build_alpaca_order("LLY", true, 100.0, 0.1, Some(1000.0));
        assert_eq!(a_buy_lmt["qty"], "0.1");
        let a_buy_lmt2 = build_alpaca_order("LLY", true, 50.0, 0.05, Some(100.0));
        assert_eq!(a_buy_lmt2["qty"], "0.5");
        let b_buy_lmt = build_bitvavo_order_with_rules("ALGO-EUR", true, 10.0, 99.0, Some(0.101234), 0.00001, 5, 6, 2);
        assert_eq!(b_buy_lmt["price"], "0.10123");
        assert_eq!(b_buy_lmt["amount"], "98.781041");
        assert_eq!(bitvavo_message("1", "DELETE", "/orders?operatorId=1", ""), "1DELETE/v2/orders?operatorId=1");

        let i_lmt = build_ibkr_order(12345, "ENI.MI", true, 10.0, Some(14.256), "c1");
        assert_eq!(i_lmt["orders"][0]["orderType"], "LMT");
        assert_eq!(i_lmt["orders"][0]["price"], 14.26);

        // Edge cases patologici: NaN, infinito, negativo, collar estremo clampato a 1000 bps (10%)
        assert_eq!(collar_limit_price(f64::NAN, true, 35.0), None);
        assert_eq!(collar_limit_price(f64::INFINITY, false, 35.0), None);
        assert_eq!(collar_limit_price(-10.0, true, 35.0), None);
        assert_eq!(collar_limit_price(100.0, true, f64::NAN), None);
        let clamped = collar_limit_price(100.0, true, 9999.0).unwrap();
        assert!((clamped - 110.0).abs() < 1e-9);
        assert!(a_lmt["client_order_id"].as_str().unwrap_or("").starts_with("aegis-b-AAPL-"));
        assert!(is_retryable_http(429));
        assert!(is_retryable_http(503));
        assert!(!is_retryable_http(400));
        assert!(!is_retryable_http(403));
        // floor_dec tronca sempre per difetto (mai vendita > quantita' posseduta)
        assert_eq!(floor_dec(0.123456789, 6), "0.123456");
        assert_eq!(floor_dec(1.23459, 4), "1.2345");
        assert_eq!(floor_dec(f64::NAN, 4), "0");
        assert_eq!(floor_dec(-1.0, 4), "0");

        // Cache conid legacy int + nuovo formato oggetto con currency reale (GBX vs GBP)
        assert_eq!(parse_conid_entry(&json!(12345)), Some((12345, None)));
        assert_eq!(parse_conid_entry(&json!({ "conid": 999, "currency": "GBX" })), Some((999, Some("GBX".to_string()))));
        assert_eq!(parse_conid_entry(&Value::Null), None);

        // Conversione limite EUR -> GBP vs GBX (100x pence) con EUR/GBP = 0.85
        let fx_gbp = 1.0 / 0.85;
        let fx_gbx = 0.01 / 0.85;
        let lp_gbp = ib_eur_to_native_limit(1.176470588, fx_gbp).unwrap();
        let lp_gbx = ib_eur_to_native_limit(1.176470588, fx_gbx).unwrap();
        assert!((lp_gbp - 1.0).abs() < 1e-6);
        assert!((lp_gbx - 100.0).abs() < 1e-4);
        assert!(ib_eur_to_native_limit(f64::NAN, 1.0).is_err());
        assert!(ib_eur_to_native_limit(10.0, 0.0).is_err());
    }

    #[test]
    fn account_key_slot_and_scope_isolation() {
        assert_eq!(key_slot("bitvavo", ""), "bitvavo");
        assert_eq!(key_slot("bitvavo", "default"), "bitvavo");
        assert_eq!(key_slot("bitvavo", "conto_100"), "bitvavo@conto_100");

        let outer = with_account_scope("conto_a", || {
            let inner = with_account_scope("conto_b", || ACTIVE_ACCOUNT.with(|c| c.borrow().clone()));
            assert_eq!(inner, "conto_b");
            ACTIVE_ACCOUNT.with(|c| c.borrow().clone())
        });
        assert_eq!(outer, "conto_a");
        assert_eq!(ACTIVE_ACCOUNT.with(|c| c.borrow().clone()), "");

        // Verifica ripristino anche dopo panic
        let res = std::panic::catch_unwind(|| {
            with_account_scope("conto_panic", || -> () {
                panic!("simulated panic");
            });
        });
        assert!(res.is_err());
        assert_eq!(ACTIVE_ACCOUNT.with(|c| c.borrow().clone()), "");
    }
}

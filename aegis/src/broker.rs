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
    BrokerInfo { id: "ibkr", name: "Interactive Brokers (Client Portal Gateway)", real_money: true, currency: "EUR" },
];

pub fn info(id: &str) -> Option<&'static BrokerInfo> {
    BROKERS.iter().find(|b| b.id == id)
}

/// Broker ammessi per un mercato: Alpaca per le azioni USA, Bitvavo per le crypto, Interactive Brokers
/// per le azioni europee.
pub fn brokers_for(cfg_file: &str) -> Vec<&'static str> {
    let f = cfg_file.to_lowercase();
    if f.contains("crypto") {
        vec!["bitvavo"]
    } else if f.contains("europa") {
        vec!["ibkr"]
    } else {
        vec!["alpaca_paper", "alpaca_live"]
    }
}

/// Il broker usa azioni intere (Interactive Brokers sulle azioni europee) invece di importi frazionari.
pub fn whole_shares(broker: &str) -> bool {
    broker == "ibkr"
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

fn atomic_write(p: &std::path::Path, data: &[u8]) -> Result<(), String> {
    static SEQ: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    let seq = SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let tmp = p.with_extension(format!("tmp.{}.{seq}", std::process::id()));
    std::fs::write(&tmp, data).map_err(|e| e.to_string())?;
    std::fs::rename(&tmp, p).map_err(|e| {
        let _ = std::fs::remove_file(&tmp);
        e.to_string()
    })
}

fn save_all(v: &Value) -> Result<(), String> {
    let p = keys_path();
    std::fs::create_dir_all(p.parent().unwrap()).map_err(|e| e.to_string())?;
    let enc = protect(&serde_json::to_vec(v).unwrap(), true)?;
    atomic_write(&p, &enc)
}

static KEYS_LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());

pub fn save_keys(broker: &str, key: &str, secret: &str) -> Result<(), String> {
    if info(broker).is_none() {
        return Err("broker sconosciuto".into());
    }
    if key.trim().is_empty() || secret.trim().is_empty() {
        return Err("inserisci chiave e segreto".into());
    }
    let _g = KEYS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let mut all = load_all();
    all[broker] = json!({ "key": key.trim(), "secret": secret.trim() });
    save_all(&all)
}

pub fn delete_keys(broker: &str) -> Result<(), String> {
    let _g = KEYS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let mut all = load_all();
    if let Some(o) = all.as_object_mut() {
        o.remove(broker);
    }
    save_all(&all)
}

/// Interactive Brokers non usa chiavi: l'accesso si fa nel Client Portal Gateway.
pub fn has_keys(broker: &str) -> bool {
    broker == "ibkr" || load_all().get(broker).is_some()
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

fn ib_fx_to_eur(cur: &str) -> Result<f64, String> {
    let c = cur.trim().to_uppercase();
    if c == "EUR" || c.is_empty() {
        return Ok(1.0);
    }
    // Pence britannici (GBX / GBp su LSE) = 1/100 di GBP
    let (lookup, scale) = if c == "GBX" || cur.trim() == "GBp" { ("GBP", 0.01) } else { (c.as_str(), 1.0) };
    crate::bot::quote(&format!("EUR{lookup}=X"))
        .and_then(|q| q["prezzo"].as_f64())
        .filter(|r| r.is_finite() && *r > 0.0)
        .map(|r| scale / r)
        .ok_or_else(|| format!("cambio EUR/{lookup} non disponibile per Interactive Brokers"))
}

fn ib_account() -> Result<Account, String> {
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
        let fx = ib_fx_to_eur(p["currency"].as_str().unwrap_or("EUR"))?;
        let price = p["mktPrice"].as_f64().unwrap_or(0.0) * fx;
        holdings.push(Holding { symbol: sym, qty, price, value: qty * price });
    }
    Ok(Account {
        equity: f(&sum["netliquidation"]),
        cash: f(&sum["totalcashvalue"]),
        currency: sum["netliquidation"]["currency"].as_str().unwrap_or("EUR").to_string(),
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

/// Genera un client_order_id univoco di idempotenza (stile NautilusTrader / LEAN) per evitare doppi fill.
pub fn make_client_order_id(sym: &str, buy: bool) -> String {
    let ts = chrono::Utc::now().timestamp_millis();
    let clean: String = sym.chars().filter(|c| c.is_ascii_alphanumeric()).take(12).collect();
    format!("aegis-{}-{}-{}", if buy { "b" } else { "s" }, clean, ts)
}

/// Vero se un codice HTTP indica rate-limit (429) o errore transitorio lato server (5xx).
pub fn is_retryable_http(status: u16) -> bool {
    status == 429 || (500..=599).contains(&status)
}

/// Costruisce il payload ordine per Alpaca (Market o Limit con collar) con `client_order_id` di idempotenza.
pub fn build_alpaca_order(bsym: &str, buy: bool, amount: f64, qty: f64, limit_px: Option<f64>) -> Value {
    let cid = make_client_order_id(bsym, buy);
    if let Some(lp) = limit_px {
        let q = if qty > 0.0 { qty } else { amount / lp };
        json!({
            "symbol": bsym,
            "side": if buy { "buy" } else { "sell" },
            "type": "limit",
            "limit_price": format!("{lp:.2}"),
            "qty": floor_dec(q, 4),
            "time_in_force": "day",
            "client_order_id": cid
        })
    } else {
        let mut o = json!({ "symbol": bsym, "side": if buy { "buy" } else { "sell" }, "type": "market", "time_in_force": "day", "client_order_id": cid });
        if buy {
            o["notional"] = json!(format!("{amount:.2}"));
        } else {
            o["qty"] = json!(floor_dec(qty, 6));
        }
        o
    }
}

/// Costruisce il payload ordine per Bitvavo (Market o Limit con collar).
pub fn build_bitvavo_order(bsym: &str, buy: bool, amount: f64, qty: f64, limit_px: Option<f64>) -> Value {
    if let Some(lp) = limit_px {
        let q = if qty > 0.0 { qty } else { amount / lp };
        json!({
            "market": bsym,
            "side": if buy { "buy" } else { "sell" },
            "orderType": "limit",
            "price": trim_dec(lp, 6),
            "amount": floor_dec(q, 8),
            "timeInForce": "GTC",
            "operatorId": 1
        })
    } else {
        let mut o = json!({ "market": bsym, "side": if buy { "buy" } else { "sell" }, "orderType": "market", "operatorId": 1 });
        if buy {
            o["amountQuote"] = json!(format!("{amount:.2}"));
        } else {
            o["amount"] = json!(floor_dec(qty, 8));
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

fn ib_place(sym: &str, buy: bool, qty: f64, limit_px: Option<f64>) -> Result<Value, String> {
    let q = qty.floor();
    if q < 1.0 {
        return Err("importo troppo piccolo per comprare o vendere un'azione intera".into());
    }
    let id = ib_account_id()?;
    let (conid, cur) = ib_contract(sym)?;
    // Se e' un ordine Limit, riconverte `limit_px` da EUR alla valuta nativa reale del contratto (es. GBX su LSE, CHF su EBS)
    let native_limit = match limit_px {
        Some(lp_eur) => {
            let fx = ib_fx_to_eur(&cur)?;
            Some(ib_eur_to_native_limit(lp_eur, fx)?)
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
            let mut locked_eur = 0.0;
            let mut holdings = Vec::new();
            let mut locked_assets_val = 0.0;
            for b in bal.as_array().into_iter().flatten() {
                let sym = b["symbol"].as_str().unwrap_or("");
                let avail = f(&b["available"]).max(0.0);
                let in_ord = f(&b["inOrder"]).max(0.0);
                if avail + in_ord <= 0.0 {
                    continue;
                }
                if sym == "EUR" {
                    cash += avail;
                    locked_eur += in_ord;
                    continue;
                }
                let px = prices.get(&format!("{sym}-EUR")).copied().unwrap_or(0.0);
                locked_assets_val += in_ord * px;
                if avail > 0.0 {
                    holdings.push(Holding { symbol: format!("{sym}-USD"), qty: avail, price: px, value: avail * px });
                }
            }
            let equity = cash + locked_eur + locked_assets_val + holdings.iter().map(|h| h.value).sum::<f64>();
            Ok(Account { equity, cash, currency: "EUR".into(), holdings, market_open: Some(true), status: "attivo".into() })
        }
        "ibkr" => ib_account(),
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
            let o = build_bitvavo_order(&bsym, buy, amount, qty, limit_px);
            if o.get("amount").and_then(|v| v.as_str()) == Some("0") {
                return Err("quantita' troppo piccola dopo arrotondamento per difetto".into());
            }
            bitvavo("POST", "/order", Some(&o))
        }
        "ibkr" => ib_place(sym, buy, qty, limit_px),
        _ => Err("broker sconosciuto".into()),
    }
}

/// Annulla tutti gli ordini aperti (kill-switch).
pub fn cancel_all(broker: &str) -> Result<(), String> {
    match broker {
        "alpaca_paper" | "alpaca_live" => alpaca(broker, "DELETE", "/v2/orders", None).map(|_| ()),
        "bitvavo" => bitvavo("DELETE", "/orders", None).map(|_| ()),
        "ibkr" => ib_cancel_all(),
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
        assert_eq!(brokers_for("aegis_europa.toml"), vec!["ibkr"]);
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
}

//! Dati di mercato: download da Yahoo Finance (chart API v8) con cache CSV locale.
//! I prezzi OHLC vengono rettificati per dividendi e split usando adjclose, cosi'
//! i rendimenti calcolati nei backtest sono "total return".

use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime};

#[derive(Clone, Copy, Debug)]
pub struct Candle {
    /// Giorno di borsa (giorni dall'epoch Unix, UTC). Usato per allineare piu' titoli.
    pub day: i64,
    pub open: f64,
    pub high: f64,
    pub low: f64,
    pub close: f64,
    pub volume: f64,
    /// Dividendo staccato in questa seduta, come frazione del prezzo precedente (0 = nessuno).
    /// Serve a tassarlo: i prezzi rettificati lo includono gia' al lordo.
    pub div: f64,
    /// Fattore di rettifica (prezzo rettificato / prezzo quotato quel giorno; 1 = nessuno).
    /// Prezzo realmente quotato = prezzo rettificato / adj: non cambia con i download successivi,
    /// quindi azioni intere e prezzi mostrati restano stabili dopo ogni nuovo stacco.
    pub adj: f64,
}

#[derive(Clone, Debug, Default)]
pub struct Series {
    pub symbol: String,
    pub candles: Vec<Candle>,
    /// Valuta di quotazione dichiarata da Yahoo (es. "USD", "GBp", "CHF"); vuota se ignota.
    pub currency: String,
    /// Istante Unix dopo il quale la cache non e' piu' valida (0 = nessun limite): se al
    /// download la seduta era in corso, la cache scade alla chiusura + 20 minuti, cosi' un
    /// avvio dopo la chiusura riscarica la barra di oggi invece di usare quella di ieri.
    pub expires: i64,
}

impl Series {
    pub fn len(&self) -> usize {
        self.candles.len()
    }
}

pub fn day_to_date(day: i64) -> String {
    let dt = chrono::DateTime::from_timestamp(day * 86_400, 0).unwrap_or_default();
    dt.format("%Y-%m-%d").to_string()
}

pub fn date_to_day(s: &str) -> Option<i64> {
    let d = chrono::NaiveDate::parse_from_str(s, "%Y-%m-%d").ok()?;
    let epoch = chrono::NaiveDate::from_ymd_opt(1970, 1, 1)?;
    Some((d - epoch).num_days())
}

fn cache_path(dir: &Path, symbol: &str) -> PathBuf {
    let safe: String = symbol
        .chars()
        .map(|c| if c.is_ascii_alphanumeric() || c == '.' || c == '-' { c } else { '_' })
        .collect();
    // Su Windows CON, PRN, AUX, NUL, COM1-9 e LPT1-9 sono nomi di dispositivo riservati anche con
    // un'estensione: "CON.DE.csv" (Continental) aprirebbe la console e la lettura resterebbe
    // bloccata per sempre. Questi nomi ricevono un prefisso.
    let stem = safe.split('.').next().unwrap_or("").to_ascii_uppercase();
    let numbered = (stem.starts_with("COM") || stem.starts_with("LPT")) && stem.len() == 4 && stem.as_bytes()[3].is_ascii_digit();
    let reserved = matches!(stem.as_str(), "CON" | "PRN" | "AUX" | "NUL") || numbered;
    if reserved {
        dir.join(format!("_{safe}.csv"))
    } else {
        dir.join(format!("{safe}.csv"))
    }
}

/// Cache valida se piu' recente di `max_age` E scritta oggi (ora locale): cosi' i segnali
/// della sera non usano dati scaricati il giorno prima.
fn is_fresh(p: &Path, max_age: Duration) -> bool {
    let m = match fs::metadata(p).and_then(|m| m.modified()) {
        Ok(m) => m,
        Err(_) => return false,
    };
    let young = SystemTime::now().duration_since(m).map(|a| a < max_age).unwrap_or(false);
    let same_day = chrono::DateTime::<chrono::Local>::from(m).date_naive() == chrono::Local::now().date_naive();
    young && same_day
}

pub fn read_csv(p: &Path, symbol: &str) -> Result<Series, String> {
    let txt = fs::read_to_string(p).map_err(|e| format!("{}: {e}", p.display()))?;
    if !txt.lines().next().unwrap_or("").contains("div") {
        return Err(format!("{}: cache in formato vecchio (senza dividendi)", p.display()));
    }
    // metadati opzionali in coda all'intestazione: ",currency=USD,expires=1767225600"
    let mut currency = String::new();
    let mut expires = 0i64;
    for f in txt.lines().next().unwrap_or("").split(',') {
        if let Some(v) = f.strip_prefix("currency=") {
            currency = v.trim().to_string();
        } else if let Some(v) = f.strip_prefix("expires=") {
            expires = v.trim().parse().unwrap_or(0);
        }
    }
    let mut candles = Vec::new();
    for (i, line) in txt.lines().enumerate() {
        if i == 0 || line.trim().is_empty() {
            continue;
        }
        let f: Vec<&str> = line.split(',').collect();
        if f.len() < 6 {
            continue;
        }
        let day = match date_to_day(f[0]) {
            Some(d) => d,
            None => continue,
        };
        let num = |s: &str| s.trim().parse::<f64>().unwrap_or(f64::NAN);
        let dv = f.get(6).map(|x| num(x)).filter(|x| x.is_finite()).unwrap_or(0.0);
        let adj = f.get(7).map(|x| num(x)).filter(|x| x.is_finite() && *x > 0.0).unwrap_or(1.0);
        let c = Candle { day, open: num(f[1]), high: num(f[2]), low: num(f[3]), close: num(f[4]), volume: num(f[5]), div: dv, adj };
        if valid(&c) {
            candles.push(c);
        }
    }
    Ok(Series { symbol: symbol.to_string(), candles, currency, expires })
}

fn valid(c: &Candle) -> bool {
    c.open.is_finite()
        && c.high.is_finite()
        && c.low.is_finite()
        && c.close.is_finite()
        && c.close > 0.0
        && c.open > 0.0
        && c.low > 0.0
        && c.high >= c.low
}

/// Scrittura atomica: prima un file temporaneo, poi la rinomina. Chi legge nello stesso momento
/// (un altro comando o l'interfaccia grafica) vede il file vecchio o quello nuovo, mai uno a meta'.
pub fn write_csv(p: &Path, s: &Series) -> Result<(), String> {
    static SEQ: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    let seq = SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let tmp = p.with_extension(format!("csv.{}.{seq}.tmp", std::process::id()));
    write_csv_to(&tmp, s).inspect_err(|_| {
        let _ = fs::remove_file(&tmp);
    })?;
    fs::rename(&tmp, p).map_err(|e| {
        let _ = fs::remove_file(&tmp);
        e.to_string()
    })
}

fn write_csv_to(p: &Path, s: &Series) -> Result<(), String> {
    let mut f = fs::File::create(p).map_err(|e| e.to_string())?;
    let mut head = String::from("date,open,high,low,close,volume,div,adj");
    if !s.currency.is_empty() {
        head.push_str(&format!(",currency={}", s.currency));
    }
    if s.expires > 0 {
        head.push_str(&format!(",expires={}", s.expires));
    }
    writeln!(f, "{head}").map_err(|e| e.to_string())?;
    // precisione piena (la rappresentazione piu' corta che si rilegge identica): con 6 decimali
    // i prezzi molto rettificati (es. 0.04) perdevano ~1e-5 relativo e i risultati letti dalla
    // cache differivano da quelli calcolati sui dati appena scaricati
    for c in &s.candles {
        writeln!(f, "{},{},{},{},{},{:.0},{},{}", day_to_date(c.day), c.open, c.high, c.low, c.close, c.volume, c.div, c.adj)
            .map_err(|e| e.to_string())?;
    }
    Ok(())
}

/// Giorno della settimana: 0 = lunedi' ... 5 = sabato, 6 = domenica (1970-01-01 era giovedi').
pub fn weekday(day: i64) -> i64 {
    (day + 3).rem_euclid(7)
}

/// Fonde le barre di sabato e domenica nella barra del lunedi' successivo: il rendimento del weekend
/// finisce nel lunedi', massimo e minimo comprendono il weekend (stop valutati in modo prudente),
/// l'apertura resta quella del lunedi' (prezzo a cui il bot esegue). Un weekend finale senza lunedi'
/// viene scartato.
pub fn fold_weekends(s: &mut Series) {
    let mut out: Vec<Candle> = Vec::with_capacity(s.candles.len());
    let mut pend: Option<(f64, f64, f64)> = None; // (massimo, minimo, dividendo)
    for c in s.candles.iter() {
        if weekday(c.day) >= 5 {
            let p = pend.get_or_insert((c.high, c.low, 0.0));
            p.0 = p.0.max(c.high);
            p.1 = p.1.min(c.low);
            p.2 = 1.0 - (1.0 - p.2) * (1.0 - c.div);
            continue;
        }
        let mut c = *c;
        if let Some((hi, lo, dv)) = pend.take() {
            c.high = c.high.max(hi);
            c.low = c.low.min(lo);
            c.div = 1.0 - (1.0 - c.div) * (1.0 - dv);
        }
        out.push(c);
    }
    s.candles = out;
}

/// Giorno di borsa di un timestamp Yahoo. Yahoo marca ogni barra con l'inizio della seduta in
/// ora locale, ma `gmtoffset` e' quello del momento del download: con l'ora legale l'errore e'
/// di +-1 ora, e per i cambi (barre a mezzanotte di Londra) spostava la data al giorno prima,
/// cioe' un giorno di look-ahead sul cambio in estate. +6 ore di margine prima di troncare al
/// giorno rendono la data corretta per tutte le sedute che iniziano tra le 00:00 e le 17:00 locali.
pub fn session_day(t: i64, gmtoff: i64) -> i64 {
    (t + gmtoff + 6 * 3600).div_euclid(86_400)
}

/// Scarica l'intero storico giornaliero da Yahoo Finance.
pub fn fetch_yahoo(symbol: &str) -> Result<Series, String> {
    let now = chrono::Utc::now().timestamp();
    let url = format!(
        "https://query1.finance.yahoo.com/v8/finance/chart/{}?period1=0&period2={}&interval=1d&events=div%2Csplit&includeAdjustedClose=true",
        symbol.replace('^', "%5E"),
        now
    );
    let agent = ureq::AgentBuilder::new().timeout(Duration::from_secs(30)).build();
    let resp = agent
        .get(&url)
        .set("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)")
        .call()
        .map_err(|e| format!("download {symbol}: {e}"))?;
    let v: serde_json::Value = resp.into_json().map_err(|e| format!("json {symbol}: {e}"))?;
    let res = &v["chart"]["result"][0];
    if res.is_null() {
        return Err(format!("{symbol}: nessun dato ({})", v["chart"]["error"]));
    }
    let ts = res["timestamp"].as_array().ok_or(format!("{symbol}: timestamp mancanti"))?;
    let q = &res["indicators"]["quote"][0];
    let adj = &res["indicators"]["adjclose"][0]["adjclose"];
    let gmtoff = res["meta"]["gmtoffset"].as_i64().unwrap_or(0);
    let currency = res["meta"]["currency"].as_str().unwrap_or("").to_string();
    let get = |k: &serde_json::Value, i: usize| k.get(i).and_then(|x| x.as_f64()).unwrap_or(f64::NAN);
    let mut candles: Vec<Candle> = Vec::with_capacity(ts.len());
    let mut prev_factor = f64::NAN;
    // fattore della prima barra con adjclose valido: usato per le barre iniziali senza adjclose,
    // che altrimenti resterebbero non rettificate (fattore 1) con un salto di prezzo finto dopo
    let first_factor = (0..ts.len())
        .find_map(|i| {
            let (a, c) = (get(adj, i), get(&q["close"], i));
            (a.is_finite() && c.is_finite() && c > 0.0 && a > 0.0).then(|| a / c)
        })
        .unwrap_or(1.0);
    for (i, t) in ts.iter().enumerate() {
        let t = match t.as_i64() {
            Some(t) => t,
            None => continue,
        };
        let close = get(&q["close"], i);
        let a = get(adj, i);
        // adjclose mancante: usa il fattore dell'ultima barra valida (non 1.0, che creerebbe un
        // salto di prezzo finto tra barre rettificate e non rettificate)
        let factor = if a.is_finite() && close.is_finite() && close > 0.0 {
            a / close
        } else if prev_factor.is_finite() {
            prev_factor
        } else {
            first_factor
        };
        // il fattore di rettifica cresce nel tempo a ogni stacco: dividendo = 1 - f(t-1)/f(t)
        let div = if prev_factor.is_finite() && factor > 0.0 { (1.0 - prev_factor / factor).clamp(0.0, 0.5) } else { 0.0 };
        let div = if div < 1e-5 { 0.0 } else { div };
        let c = Candle {
            day: session_day(t, gmtoff),
            open: get(&q["open"], i) * factor,
            high: get(&q["high"], i) * factor,
            low: get(&q["low"], i) * factor,
            close: close * factor,
            volume: get(&q["volume"], i),
            div,
            adj: if factor.is_finite() && factor > 0.0 { factor } else { 1.0 },
        };
        if valid(&c) {
            // il fattore avanza solo sulle barre tenute: se la barra dello stacco viene scartata
            // (es. open mancante), il dividendo passa alla barra valida successiva e viene tassato
            if a.is_finite() && close.is_finite() {
                prev_factor = factor;
            }
            // Yahoo a volte duplica l'ultimo giorno (barra intraday): tieni l'ultima.
            if let Some(last) = candles.last_mut() {
                if last.day == c.day {
                    let d = last.div.max(c.div);
                    *last = c;
                    last.div = d;
                    continue;
                }
            }
            candles.push(c);
        }
    }
    // Seduta in corso: la barra di oggi e' parziale (prezzo "live", volume incompleto).
    // Decidere su di essa e' un errore classico (bug B29 di aegis-trader): la scarto finche'
    // non sono passati 20 minuti dalla chiusura ufficiale.
    // I cambi (simboli "=X") sono esclusi: trattano quasi 24 ore e nello storico il cambio del
    // giorno t e' quello di fine giornata, quindi anche dal vivo serve il tasso di oggi e non
    // quello di ieri (altrimenti l'ultima seduta avrebbe un salto di cambio mai visto nei test).
    let mut expires = 0;
    let reg = &res["meta"]["currentTradingPeriod"]["regular"];
    let is_fx = symbol.ends_with("=X");
    if let (Some(start), Some(end), false) = (reg["start"].as_i64(), reg["end"].as_i64(), is_fx) {
        let session_day = session_day(start, gmtoff);
        if now < end + 20 * 60 {
            expires = end + 20 * 60;
            if let Some(last) = candles.last() {
                if last.day >= session_day {
                    candles.pop();
                }
            }
        }
    }
    // Ripara barre con high/low incoerenti rispetto a open/close.
    for c in candles.iter_mut() {
        c.high = c.high.max(c.open).max(c.close);
        c.low = c.low.min(c.open).min(c.close);
        if !c.volume.is_finite() {
            c.volume = 0.0;
        }
    }
    if candles.len() < 50 {
        return Err(format!("{symbol}: storico troppo corto ({} barre)", candles.len()));
    }
    Ok(Series { symbol: symbol.to_string(), candles, currency, expires })
}

fn rel_close(a: f64, b: f64, tol: f64) -> bool {
    a.is_finite() && b.is_finite() && (a - b).abs() <= tol * a.abs().max(b.abs()).max(1e-12)
}

/// Preserva la storia gia' in cache quando Yahoo Finance cambia solo di micro-scarti di arrotondamento
/// (`~1e-6` su `adjclose`), accettando invece il download completo in caso di nuovi dividendi, split o
/// revisioni reali (`> 2e-5`). Le eventuali nuove sedute vengono accodate in modo deterministico.
pub(crate) fn reconcile_with_cache(cached: &Series, fresh: Series) -> Series {
    const TOL: f64 = 2e-5;
    if cached.candles.is_empty() || fresh.candles.is_empty() {
        return fresh;
    }
    if !cached.currency.is_empty() && !fresh.currency.is_empty() && cached.currency != fresh.currency {
        return fresh;
    }
    let is_fx = fresh.symbol.ends_with("=X");
    let cached_last_day = cached.candles.last().unwrap().day;
    let fresh_last_day = fresh.candles.last().unwrap().day;
    let keep_until_day = if is_fx { cached_last_day.saturating_sub(1) } else { cached_last_day };
    if !is_fx && fresh_last_day < cached_last_day {
        let cached_prefix: Vec<&Candle> = cached.candles.iter().filter(|c| c.day <= fresh_last_day).collect();
        if !cached_prefix.is_empty()
            && cached_prefix.len() == fresh.candles.len()
            && cached_prefix.iter().zip(fresh.candles.iter()).all(|(old, new)| {
                old.day == new.day
                    && rel_close(old.open, new.open, TOL)
                    && rel_close(old.high, new.high, TOL)
                    && rel_close(old.low, new.low, TOL)
                    && rel_close(old.close, new.close, TOL)
                    && rel_close(old.adj, new.adj, TOL)
                    && (old.div - new.div).abs() <= TOL
            })
        {
            let currency = if !fresh.currency.is_empty() { fresh.currency } else { cached.currency.clone() };
            return Series { symbol: fresh.symbol, candles: cached.candles.clone(), currency, expires: fresh.expires };
        }
    }
    if fresh.candles.iter().any(|c| c.day > keep_until_day && c.div > 0.0) {
        return fresh;
    }
    let cached_hist: Vec<&Candle> = cached.candles.iter().filter(|c| c.day <= keep_until_day).collect();
    let fresh_hist: Vec<&Candle> = fresh.candles.iter().filter(|c| c.day <= keep_until_day).collect();
    if cached_hist.is_empty() || cached_hist.len() != fresh_hist.len() {
        return fresh;
    }
    for (old, new) in cached_hist.iter().zip(fresh_hist.iter()) {
        if old.day != new.day
            || !rel_close(old.open, new.open, TOL)
            || !rel_close(old.high, new.high, TOL)
            || !rel_close(old.low, new.low, TOL)
            || !rel_close(old.close, new.close, TOL)
            || !rel_close(old.adj, new.adj, TOL)
            || (old.div - new.div).abs() > TOL
        {
            return fresh;
        }
    }
    let mut candles: Vec<Candle> = cached_hist.into_iter().copied().collect();
    candles.extend(fresh.candles.into_iter().filter(|c| c.day > keep_until_day));
    let currency = if !fresh.currency.is_empty() { fresh.currency } else { cached.currency.clone() };
    Series { symbol: fresh.symbol, candles, currency, expires: fresh.expires }
}

/// Carica dalla cache se recente, altrimenti scarica (e in caso di errore usa la cache vecchia).
pub fn load(symbol: &str, dir: &Path, max_age_hours: u64, offline: bool) -> Result<Series, String> {
    fs::create_dir_all(dir).map_err(|e| e.to_string())?;
    let p = cache_path(dir, symbol);
    // al massimo 1 ora: un download fatto durante la seduta non contiene la barra di oggi
    if offline || is_fresh(&p, Duration::from_secs(max_age_hours.min(1) * 3600)) {
        if let Ok(s) = read_csv(&p, symbol) {
            let expired = s.expires > 0 && chrono::Utc::now().timestamp() >= s.expires;
            if s.len() >= 50 && (offline || !expired) {
                return Ok(s);
            }
        }
        if offline {
            return Err(format!("{symbol}: nessuna cache offline"));
        }
    }
    match fetch_yahoo(symbol) {
        Ok(s) => {
            let s = match read_csv(&p, symbol) {
                Ok(cached) if cached.len() >= 50 => reconcile_with_cache(&cached, s),
                _ => s,
            };
            let _ = write_csv(&p, &s);
            Ok(s)
        }
        Err(e) => match read_csv(&p, symbol) {
            Ok(s) if s.len() >= 50 => {
                eprintln!("  avviso: {e} -> uso cache esistente");
                Ok(s)
            }
            _ => Err(e),
        },
    }
}

/// Carica piu' titoli in parallelo (8 download alla volta), mantenendo l'ordine.
pub fn load_many(symbols: &[String], dir: &Path, max_age_hours: u64, offline: bool) -> Vec<Series> {
    use rayon::prelude::*;
    let pool = rayon::ThreadPoolBuilder::new().num_threads(8).build();
    let res: Vec<Result<Series, String>> = match pool {
        Ok(pl) => pl.install(|| symbols.par_iter().map(|s| load(s, dir, max_age_hours, offline)).collect()),
        Err(_) => symbols.iter().map(|s| load(s, dir, max_age_hours, offline)).collect(),
    };
    let mut out = Vec::new();
    for r in res {
        match r {
            Ok(x) => out.push(x),
            Err(e) => eprintln!("  [dati] {e}"),
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn csv_roundtrip_with_dividend() {
        let dir = std::env::temp_dir().join("aegis_test_csv");
        fs::create_dir_all(&dir).unwrap();
        let p = dir.join("X.csv");
        let s = Series {
            currency: "GBp".into(),
            expires: 1_767_225_600,
            symbol: "X".into(),
            candles: (0..3)
                .map(|i| Candle { day: 19000 + i, open: 10.0, high: 11.0, low: 9.0, close: 10.0, volume: 5.0, div: if i == 1 { 0.02 } else { 0.0 }, adj: if i == 0 { 0.97 } else { 1.0 } })
                .collect(),
        };
        write_csv(&p, &s).unwrap();
        let r = read_csv(&p, "X").unwrap();
        assert_eq!(r.candles.len(), 3);
        assert!((r.candles[1].div - 0.02).abs() < 1e-9);
        assert_eq!(r.currency, "GBp");
        assert!((r.candles[0].adj - 0.97).abs() < 1e-12 && r.candles[1].adj == 1.0);
        assert_eq!(r.expires, 1_767_225_600);
        // precisione piena: un prezzo molto rettificato si rilegge identico
        let mut s2 = s.clone();
        s2.candles[0].close = 0.041234567891234;
        s2.candles[0].low = 0.04;
        write_csv(&p, &s2).unwrap();
        assert_eq!(read_csv(&p, "X").unwrap().candles[0].close, 0.041234567891234);
    }

    #[test]
    fn fx_bar_dates_robust_to_dst() {
        // barra FX del 15/07/2025 alle 00:00 di Londra (estate) = 23:00 UTC del 14/07
        let t = date_to_day("2025-07-15").unwrap() * 86_400 - 3600;
        assert_eq!(day_to_date(session_day(t, 0)), "2025-07-15");
        // azione USA: apertura 09:30 New York (13:30 UTC in estate), offset invernale -5h
        let t2 = date_to_day("2025-07-15").unwrap() * 86_400 + 13 * 3600 + 1800;
        assert_eq!(day_to_date(session_day(t2, -5 * 3600)), "2025-07-15");
        // Milano: apertura 09:00 (07:00 UTC in estate), offset invernale +1h
        let t3 = date_to_day("2025-07-15").unwrap() * 86_400 + 7 * 3600;
        assert_eq!(day_to_date(session_day(t3, 3600)), "2025-07-15");
    }

    #[test]
    fn windows_reserved_names_are_safe() {
        let d = Path::new("data");
        assert_eq!(cache_path(d, "CON.DE"), d.join("_CON.DE.csv"));
        assert_eq!(cache_path(d, "AUX"), d.join("_AUX.csv"));
        assert_eq!(cache_path(d, "COM1.L"), d.join("_COM1.L.csv"));
        assert_eq!(cache_path(d, "COST"), d.join("COST.csv"));
        assert_eq!(cache_path(d, "CONT.MI"), d.join("CONT.MI.csv"));
        assert_eq!(cache_path(d, "COMP"), d.join("COMP.csv"));
    }

    #[test]
    fn weekends_fold_into_monday() {
        // 2026-11-27 venerdi', 28 sabato, 29 domenica, 30 lunedi'
        let d = |s: &str| date_to_day(s).unwrap();
        assert_eq!(weekday(d("2026-11-30")), 0);
        assert_eq!(weekday(d("2026-11-29")), 6);
        let mk = |day, lo: f64, hi: f64| Candle { day, open: 100.0, high: hi, low: lo, close: 100.0, volume: 1.0, div: 0.0, adj: 1.0 };
        let mut s = Series {
            symbol: "BTC-USD".into(),
            candles: vec![mk(d("2026-11-27"), 99.0, 101.0), mk(d("2026-11-28"), 90.0, 102.0), mk(d("2026-11-29"), 95.0, 110.0), mk(d("2026-11-30"), 98.0, 103.0)],
            ..Default::default()
        };
        fold_weekends(&mut s);
        assert_eq!(s.candles.len(), 2);
        assert_eq!(s.candles[1].day, d("2026-11-30"));
        assert_eq!(s.candles[1].low, 90.0);
        assert_eq!(s.candles[1].high, 110.0);
        assert_eq!(s.candles[1].open, 100.0);
    }

    #[test]
    fn date_roundtrip() {
        let d = date_to_day("2024-03-15").unwrap();
        assert_eq!(day_to_date(d), "2024-03-15");
    }

    #[test]
    fn reconcile_preserves_history_under_yahoo_jitter() {
        let mk = |day, px, adj| Candle { day, open: px, high: px * 1.01, low: px * 0.99, close: px, volume: 100.0, div: 0.0, adj };
        let cached = Series {
            symbol: "PG".into(),
            currency: "USD".into(),
            expires: 0,
            candles: (0..5).map(|i| mk(19000 + i, 100.0 + i as f64, 0.95)).collect(),
        };
        let mut fresh_candles: Vec<Candle> = cached
            .candles
            .iter()
            .map(|c| Candle {
                day: c.day,
                open: c.open * (1.0 + 1.5e-6),
                high: c.high * (1.0 - 1.2e-6),
                low: c.low * (1.0 + 1.1e-6),
                close: c.close * (1.0 - 1.5e-6),
                volume: c.volume,
                div: c.div,
                adj: c.adj * (1.0 + 1.4e-6),
            })
            .collect();
        fresh_candles.push(mk(19005, 106.0, 0.95));
        let fresh = Series { symbol: "PG".into(), currency: "USD".into(), expires: 123, candles: fresh_candles };
        let merged = reconcile_with_cache(&cached, fresh);
        assert_eq!(merged.candles.len(), 6);
        for i in 0..5 {
            assert_eq!(merged.candles[i].close.to_bits(), cached.candles[i].close.to_bits());
            assert_eq!(merged.candles[i].adj.to_bits(), cached.candles[i].adj.to_bits());
        }
        assert_eq!(merged.candles[5].day, 19005);
        assert_eq!(merged.candles[5].close, 106.0);
        assert_eq!(merged.expires, 123);
    }

    #[test]
    fn reconcile_accepts_fresh_on_new_dividend() {
        let mk = |day, px, div, adj| Candle { day, open: px, high: px, low: px, close: px, volume: 10.0, div, adj };
        let cached = Series {
            symbol: "NVDA".into(),
            currency: "USD".into(),
            expires: 0,
            candles: (0..4).map(|i| mk(19000 + i, 100.0, 0.0, 0.99)).collect(),
        };
        let mut fc: Vec<Candle> = (0..4).map(|i| mk(19000 + i, 99.993, 0.0, 0.98993)).collect();
        fc.push(mk(19004, 100.0, 7e-5, 0.99));
        let fresh = Series { symbol: "NVDA".into(), currency: "USD".into(), expires: 0, candles: fc };
        let merged = reconcile_with_cache(&cached, fresh.clone());
        assert_eq!(merged.candles.len(), 5);
        assert_eq!(merged.candles[0].close.to_bits(), fresh.candles[0].close.to_bits());
        assert!((merged.candles[4].div - 7e-5).abs() < 1e-12);
    }

    #[test]
    fn reconcile_accepts_fresh_on_split_or_real_revision() {
        let mk = |day, px, adj| Candle { day, open: px, high: px, low: px, close: px, volume: 10.0, div: 0.0, adj };
        let cached = Series {
            symbol: "AAPL".into(),
            currency: "USD".into(),
            expires: 0,
            candles: (0..4).map(|i| mk(19000 + i, 200.0, 1.0)).collect(),
        };
        let fresh = Series {
            symbol: "AAPL".into(),
            currency: "USD".into(),
            expires: 0,
            candles: (0..4).map(|i| mk(19000 + i, 100.0, 0.5)).collect(),
        };
        let merged = reconcile_with_cache(&cached, fresh.clone());
        assert_eq!(merged.candles[0].close, 100.0);
        assert_eq!(merged.candles[0].adj, 0.5);
    }

    #[test]
    fn reconcile_fx_updates_last_bar_and_preserves_prior() {
        let mk = |day, px| Candle { day, open: px, high: px, low: px, close: px, volume: 0.0, div: 0.0, adj: 1.0 };
        let cached = Series {
            symbol: "EURUSD=X".into(),
            currency: "USD".into(),
            expires: 0,
            candles: vec![mk(19000, 1.10), mk(19001, 1.11), mk(19002, 1.1200)],
        };
        let fresh = Series {
            symbol: "EURUSD=X".into(),
            currency: "USD".into(),
            expires: 0,
            candles: vec![mk(19000, 1.10 * (1.0 + 1e-6)), mk(19001, 1.11 * (1.0 - 1e-6)), mk(19002, 1.1234)],
        };
        let merged = reconcile_with_cache(&cached, fresh);
        assert_eq!(merged.candles.len(), 3);
        assert_eq!(merged.candles[0].close.to_bits(), cached.candles[0].close.to_bits());
        assert_eq!(merged.candles[1].close.to_bits(), cached.candles[1].close.to_bits());
        assert_eq!(merged.candles[2].close, 1.1234);
    }

    #[test]
    fn reconcile_does_not_regress_when_yahoo_drops_latest_bar() {
        let mk = |day, px, adj| Candle { day, open: px, high: px * 1.01, low: px * 0.99, close: px, volume: 100.0, div: 0.0, adj };
        let cached = Series {
            symbol: "EXSA.DE".into(),
            currency: "EUR".into(),
            expires: 0,
            candles: (0..5).map(|i| mk(19000 + i, 65.0 + i as f64, 1.0)).collect(),
        };
        let fresh = Series {
            symbol: "EXSA.DE".into(),
            currency: "EUR".into(),
            expires: 999,
            candles: cached.candles[..4]
                .iter()
                .map(|c| Candle {
                    day: c.day,
                    open: c.open * (1.0 + 1.5e-6),
                    high: c.high * (1.0 - 1.2e-6),
                    low: c.low * (1.0 + 1.1e-6),
                    close: c.close * (1.0 - 1.5e-6),
                    volume: c.volume,
                    div: c.div,
                    adj: c.adj,
                })
                .collect(),
        };
        let merged = reconcile_with_cache(&cached, fresh);
        assert_eq!(merged.candles.len(), 5);
        assert_eq!(merged.candles[4].day, 19004);
        assert_eq!(merged.expires, 999);
        for i in 0..5 {
            assert_eq!(merged.candles[i].close.to_bits(), cached.candles[i].close.to_bits());
        }
    }
}

//! Conversione valutaria: porta tutti i prezzi nella valuta base (es. EUR) usando i cambi
//! storici giornalieri di Yahoo ("EURUSD=X" = dollari per 1 euro). Cosi' rendimenti,
//! momentum, volatilita' e tasse riflettono l'esperienza reale di un investitore in euro,
//! incluso il rischio di cambio.

use crate::data::{self, Series};
use std::collections::HashMap;
use std::path::Path;

/// Valuta di quotazione dedotta dal suffisso Yahoo (sovrascrivibile da configurazione).
/// "GBp" = pence britannici (1/100 di sterlina).
pub fn currency_of(sym: &str, overrides: &HashMap<String, String>) -> String {
    if let Some(c) = overrides.iter().find(|(k, _)| k.eq_ignore_ascii_case(sym)).map(|x| x.1) {
        return c.clone();
    }
    let s = sym.to_uppercase();
    let suffix = s.rsplit_once('.').map(|x| x.1).unwrap_or("");
    match suffix {
        "MI" | "PA" | "DE" | "F" | "AS" | "MC" | "BR" | "LS" | "HE" | "VI" | "IR" | "AT" => "EUR",
        "SW" => "CHF",
        "L" => "GBp",
        "ST" => "SEK",
        "CO" => "DKK",
        "OL" => "NOK",
        "T" => "JPY",
        "HK" => "HKD",
        "TO" => "CAD",
        _ => "USD",
    }
    .to_string()
}

/// Simbolo Yahoo del cambio: quante unita' di `cur` per 1 unita' di `base`.
pub fn pair_symbol(base: &str, cur: &str) -> String {
    format!("{}{}=X", base.to_uppercase(), cur.to_uppercase())
}

/// Serie dei cambi come (giorno, tasso) ordinata.
pub struct Rates {
    pts: Vec<(i64, f64)>,
}

impl Rates {
    pub fn from_series(s: &Series) -> Self {
        let mut pts: Vec<(i64, f64)> = s.candles.iter().filter(|c| c.close > 0.0).map(|c| (c.day, c.close)).collect();
        pts.sort_by_key(|x| x.0);
        Rates { pts }
    }
    /// Ultimo tasso noto a quel giorno (o prima). Nessun tasso -> None.
    pub fn at(&self, day: i64) -> Option<f64> {
        let i = self.pts.partition_point(|x| x.0 <= day);
        if i == 0 {
            None
        } else {
            let (d, r) = self.pts[i - 1];
            // un cambio vecchio di oltre 10 giorni e' considerato mancante
            if day - d > 10 { None } else { Some(r) }
        }
    }
}

/// Converte OHLC in valuta base. Le barre senza cambio disponibile vengono scartate.
pub fn convert(s: &mut Series, rates: &Rates, pence: bool) {
    let k = if pence { 0.01 } else { 1.0 };
    s.candles.retain_mut(|c| match rates.at(c.day) {
        Some(r) if r > 0.0 => {
            let f = k / r;
            c.open *= f;
            c.high *= f;
            c.low *= f;
            c.close *= f;
            true
        }
        _ => false,
    });
}

/// Converte tutte le serie nella valuta base. `skip` = simboli da non convertire (es. VIX).
pub fn convert_all(
    series: &mut Vec<Series>,
    base: &str,
    overrides: &HashMap<String, String>,
    skip: &[String],
    dir: &Path,
    max_age_hours: u64,
    offline: bool,
) {
    if base.is_empty() {
        return;
    }
    let base = base.to_uppercase();
    let mut cache: HashMap<String, Option<Rates>> = HashMap::new();
    let mut dropped: Vec<String> = Vec::new();
    for s in series.iter_mut() {
        if skip.iter().any(|x| x.eq_ignore_ascii_case(&s.symbol)) {
            continue;
        }
        let cur_raw = currency_of(&s.symbol, overrides);
        let pence = cur_raw == "GBp";
        let cur = if pence { "GBP".to_string() } else { cur_raw.to_uppercase() };
        if cur == base {
            if pence {
                convert(s, &Rates { pts: vec![(i64::MIN / 2, 1.0)] }, true);
            }
            continue;
        }
        let rates = cache.entry(cur.clone()).or_insert_with(|| {
            let sym = pair_symbol(&base, &cur);
            match data::load(&sym, dir, max_age_hours, offline) {
                Ok(fx) => Some(Rates::from_series(&fx)),
                Err(e) => {
                    eprintln!("  [cambi] {e}");
                    None
                }
            }
        });
        match rates {
            Some(r) => convert(s, r, pence),
            None => {
                s.candles.clear();
                dropped.push(s.symbol.clone());
            }
        }
    }
    series.retain(|s| s.candles.len() >= 50);
    if !dropped.is_empty() {
        eprintln!("  [cambi] esclusi per cambio mancante: {}", dropped.join(", "));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::data::Candle;

    #[test]
    fn suffixes() {
        let o = HashMap::new();
        assert_eq!(currency_of("ENI.MI", &o), "EUR");
        assert_eq!(currency_of("NESN.SW", &o), "CHF");
        assert_eq!(currency_of("AAPL", &o), "USD");
        assert_eq!(currency_of("VOD.L", &o), "GBp");
        let mut o2 = HashMap::new();
        o2.insert("^STOXX50E".to_string(), "EUR".to_string());
        assert_eq!(currency_of("^stoxx50e", &o2), "EUR");
    }

    #[test]
    fn conversion_and_gaps() {
        let mk = |day, px| Candle { day, open: px, high: px, low: px, close: px, volume: 1.0, div: 0.0 };
        let mut s = Series { symbol: "AAPL".into(), candles: vec![mk(10, 110.0), mk(11, 120.0), mk(30, 130.0)] };
        // EURUSD = 1.10 dal giorno 10; nessun dato dopo il 12 -> la barra del 30 e' scartata
        let r = Rates { pts: vec![(10, 1.10), (12, 1.20)] };
        convert(&mut s, &r, false);
        assert_eq!(s.candles.len(), 2);
        assert!((s.candles[0].close - 100.0).abs() < 1e-9);
        assert!((s.candles[1].close - 120.0 / 1.10).abs() < 1e-9);
    }
}

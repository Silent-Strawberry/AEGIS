using System.Globalization;
using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Core.Text;
using Ind = BotMercati.Core.Indicators.Indicators;

namespace BotMercati.Core.Estimates;

public enum TrafficLight { Green, Yellow, Red }

public sealed record PriceRange(double Low68, double High68, double Low95, double High95);

/// <summary><c>AboveSma200</c> is null while SMA200 is NaN (fewer than 200 candles, UI polish E2).</summary>
public sealed record Estimate(string Symbol, double Last, bool? AboveSma200, double Sma200Slope20d, double Mom1m, double Mom3m, double Mom6m, double Mom12m, double Rsi14, double AtrPct, double AnnualVol, PriceRange Week, PriceRange Month, double DrawdownFromMax, double High52w, double Low52w, TrafficLight Light, IReadOnlyList<string> Explanations);

public sealed record CryptoContext(int? FearGreed, string? FearGreedLabel, int MonthsSinceHalving, int MonthsToNextHalving, double? FundingRate);

/// <summary>Statistical estimates from daily candles. Past-based, not forecasts. NaN where data is insufficient.</summary>
public static class MarketEstimator
{
    static readonly CultureInfo It = CultureInfo.GetCultureInfo("it-IT");
    static readonly DateOnly LastHalving = new(2024, 4, 20);
    static readonly DateOnly NextHalving = new(2028, 4, 15);

    public static PriceRange Range(double last, double annualVol, double days, int periodsPerYear)
    {
        var s = annualVol * Math.Sqrt(days / periodsPerYear);
        return new PriceRange(last * Math.Exp(-s), last * Math.Exp(s), last * Math.Exp(-1.96 * s), last * Math.Exp(1.96 * s));
    }

    public static Estimate Estimate(Instrument instrument, IReadOnlyList<Candle> daily)
    {
        if (daily.Count == 0) throw new ArgumentException("nessuna candela");
        var crypto = instrument.Market == MarketKind.Crypto;
        var ppy = crypto ? 365 : 252;
        var closes = Ind.Closes(daily);
        var last = closes[^1];
        var sma = Ind.Sma(closes, 200);
        var smaNow = sma[^1];
        bool? above = double.IsNaN(smaNow) ? null : last > smaNow;
        var aboveNow = above == true;
        var slope = closes.Length < 21 ? double.NaN : sma[^1] / sma[^21] - 1;

        double Mom(int tradingDays) => Ind.Momentum(closes, TrendAtrStrategy.MomentumLookbackFor(instrument.Market, tradingDays));
        var mom1 = Mom(21); var mom3 = Mom(63); var mom6 = Mom(126); var mom12 = Mom(252);
        var rsi = Ind.Rsi(closes, 14)[^1];
        var atrPct = Ind.Atr(daily, 14)[^1] / last;

        var recent = closes.Skip(Math.Max(0, closes.Length - (ppy + 1))).ToArray();
        var vol = Ind.AnnualizedVolatility(recent, ppy);
        var week = Range(last, vol, crypto ? 7 : 5, ppy);
        var month = Range(last, vol, crypto ? 30 : 21, ppy);
        var dd = Ind.DrawdownFromMax(closes);
        var (hi, lo) = Ind.HighLow(closes, ppy);

        var light = aboveNow && mom6 > 0 && rsi < 70 ? TrafficLight.Green
                  : !aboveNow && mom6 < 0 ? TrafficLight.Red
                  : TrafficLight.Yellow;

        static string Pct(double x) => (Math.Abs(x) * 100).ToString("0.0", It) + "%";
        var ex = new List<string>();
        if (above is null) ex.Add("Dati insufficienti per la media a 200 giorni.");
        else if (aboveNow) ex.Add("Il prezzo è sopra la media degli ultimi 200 giorni: tendenza di fondo positiva.");
        else ex.Add("Il prezzo è sotto la media degli ultimi 200 giorni: tendenza di fondo debole.");
        if (!double.IsNaN(mom6)) ex.Add($"Negli ultimi 6 mesi il prezzo è {(mom6 >= 0 ? "salito" : "sceso")} {ItalianNumber.WithDel(Pct(mom6))}.");
        if (rsi >= 70) ex.Add("RSI sopra 70: il prezzo è salito molto in poco tempo (ipercomprato).");
        else if (rsi <= 30) ex.Add("RSI sotto 30: il prezzo è sceso molto in poco tempo (ipervenduto).");
        if (!double.IsNaN(vol)) ex.Add($"Volatilità annua {ItalianNumber.WithDel(Pct(vol))}: più è alta, più la forbice di prezzo è ampia.");
        ex.Add(light switch
        {
            TrafficLight.Green => "Semaforo verde: tendenza e momentum positivi.",
            TrafficLight.Yellow => "Semaforo giallo: segnali misti, meglio aspettare conferme.",
            _ => "Semaforo rosso: tendenza e momentum negativi."
        });

        return new Estimate(instrument.Symbol, last, above, slope, mom1, mom3, mom6, mom12, rsi, atrPct, vol, week, month, dd, hi, lo, light, ex);
    }

    public static CryptoContext Crypto(DateOnly today, int? fearGreed, string? label, double? fundingRate) =>
        new(fearGreed, label, WholeMonths(LastHalving, today), WholeMonths(today, NextHalving), fundingRate);

    static int WholeMonths(DateOnly a, DateOnly b) =>
        Math.Max(0, (b.Year - a.Year) * 12 + b.Month - a.Month - (b.Day < a.Day ? 1 : 0));
}

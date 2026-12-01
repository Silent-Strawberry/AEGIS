using BotMercati.Core.Backtest;
using BotMercati.Core.Model;
using BotMercati.Core.Risk;
using BotMercati.Core.Strategies;
using BotMercati.Core.Tax;
using Xunit;

namespace BotMercati.Tests.Core;

public class BacktesterTests
{
    static readonly Instrument Eni = new("ENI.MI", MarketKind.Stock, Venue.BorsaItaliana, "EUR", TaxCategory.Financial, "Eni");
    static readonly Instrument Btc = new("BTC/EUR", MarketKind.Crypto, Venue.Crypto, "EUR", TaxCategory.Crypto, "Bitcoin");
    static readonly DateTimeOffset Start = new(2026, 1, 5, 0, 0, 0, TimeSpan.Zero);
    static readonly RiskLimits NoLimits = new(MaxPositionWeight: 1m, MaxOrderEur: 1_000_000m, MaxOrdersPerDay: 1000, DailyLossLimit: 1m, MaxDrawdown: 1m);
    const string FewData = "Pochi dati: meno di 300 candele", Overfit = "Ottimizzare sul passato non garantisce risultati futuri.";

    static BacktestConfig Cfg(Instrument i, List<Candle> c, decimal fee = 0m, decimal slip = 0m, bool taxes = false,
        TaxRegime regime = TaxRegime.Amministrato, double inSample = 1.0) =>
        new(new[] { i }, new Dictionary<string, IReadOnlyList<Candle>> { [i.Symbol] = c }, new StrategyConfig("trend", null, null, null),
            10_000m, fee, slip, taxes, regime, NoLimits, inSample);
    static Signal BuySig(MarketSnapshot s, decimal? stop = null) => new(SignalAction.Buy, s.Instrument.Symbol, 0m, 1_000m, OrderPurpose.Entry, "in", stop);
    static Signal NoSig(MarketSnapshot s) => new(SignalAction.None, s.Instrument.Symbol, 0m, 0m, OrderPurpose.Entry, "");
    // buys 1 000 € on the close of day `buy`, sells everything on the close of day `sell`
    static ScriptedStrategy BuyThenSell(int buy, int sell, decimal? stop = null) => new((s, p) =>
        s.Daily.Count - 1 == buy ? BuySig(s, stop)
        : s.Daily.Count - 1 == sell && p is not null ? new Signal(SignalAction.Sell, s.Instrument.Symbol, 1m, 0m, OrderPurpose.Rebalance, "out")
        : NoSig(s));
    static List<Candle> Flat(int n) => SyntheticCandles.FromCloses(Enumerable.Repeat(100m, n), Start);

    [Fact] public void BelowSma_SellsHalfOnTheDayAfterTheCrossing_OncePerEpisode()                    // final review F5
    {
        var trend = new TrendAtrStrategy(new TrendAtrParams());
        var closes = Enumerable.Repeat(100m, 216).Append(97m).Concat(Enumerable.Repeat(97m, 9)).ToList();   // crossing on day 216
        var c = SyntheticCandles.FromCloses(closes, Start, wick: 0m);
        var strat = new ScriptedStrategy((s, p) => p is null
            ? (s.Daily.Count - 1 == 210 ? BuySig(s) : NoSig(s))
            : trend.Evaluate(s, p, new PortfolioContext(10_000m, 10_000m, new Dictionary<string, decimal>(), s.Now)));
        var sells = Backtester.Run(Cfg(Eni, c), strat).Trades.Where(t => t.Side == OrderSide.Sell).ToList();
        var sale = Assert.Single(sells);
        Assert.Equal((c[217].Time, TrendAtrStrategy.BelowSmaReason), (sale.Time, sale.Reason));
    }
    [Fact] public void Stocks_WholeSharesAndMinimumFee_WhenAsked()                                     // final review M4 (a)
    {
        var c = Flat(10);
        var cfg = Cfg(Eni, c, fee: 0.0019m) with { StockWholeShares = true, StockFeeMinEur = 2.95m };
        var t = Assert.Single(Backtester.Run(cfg, BuyThenSell(0, 99)).Trades);
        Assert.Equal((9m, 2.95m), (t.Quantity, t.Fee));                                            // floor(1 000 / 100,19) = 9 shares; 0,19 % of 900 < 2,95 €
        var crypto = Assert.Single(Backtester.Run(Cfg(Btc, c, fee: 0.0019m) with { StockWholeShares = true, StockFeeMinEur = 2.95m }, BuyThenSell(0, 99)).Trades);
        Assert.NotEqual(decimal.Truncate(crypto.Quantity), crypto.Quantity);                       // crypto keeps fractions and the plain rate
    }
    [Fact] public void StopExits_DoNotUseUpTheDaysOrders()                                              // final review M4 (b)
    {
        var eth = new Instrument("ETH/EUR", MarketKind.Crypto, Venue.Crypto, "EUR", TaxCategory.Crypto, "Ethereum");
        var btcC = SyntheticCandles.FromCloses(new[] { 100m, 100m, 100m, 80m, 80m }, Start);
        var ethC = SyntheticCandles.FromCloses(Enumerable.Repeat(50m, 5), Start);
        var cfg = new BacktestConfig(new[] { Btc, eth }, new Dictionary<string, IReadOnlyList<Candle>> { [Btc.Symbol] = btcC, [eth.Symbol] = ethC },
            new StrategyConfig("trend", null, null, null), 10_000m, 0m, 0m, false, TaxRegime.Amministrato, NoLimits with { MaxOrdersPerDay = 1 });
        var strat = new ScriptedStrategy((s, p) => s.Instrument.Symbol == "BTC/EUR" ? (s.Daily.Count - 1 == 0 ? BuySig(s, 95m) : NoSig(s))
            : s.Daily.Count - 1 == 2 ? BuySig(s) : NoSig(s));
        var trades = Backtester.Run(cfg, strat).Trades;
        // day 3: BTC's stop sells first, then ETH's entry still goes (the stop did not use up the one order of the day)
        Assert.Equal(new[] { ("BTC/EUR", OrderSide.Buy), ("BTC/EUR", OrderSide.Sell), ("ETH/EUR", OrderSide.Buy) }, trades.Select(t => (t.Symbol, t.Side)));
        Assert.Equal((btcC[3].Time, btcC[3].Time), (trades[1].Time, trades[2].Time));
    }
    [Fact] public void SignalOnClose_ExecutesNextOpen_WithSlippageAndFee()
    {
        var c = Flat(10);
        var t = Assert.Single(Backtester.Run(Cfg(Eni, c, fee: 0.001m, slip: 0.001m), BuyThenSell(0, 99)).Trades);
        Assert.Equal((c[1].Time, 100.1m), (t.Time, t.Price));
        Assert.Equal(1_000m, t.Quantity * t.Price + t.Fee, 6);
        Assert.Equal(t.Quantity * t.Price * 0.001m, t.Fee, 10);
    }
    [Fact] public void Stop_CheckedAgainstLow_GapFillsAtOpen_IntradayFillsAtStop()
    {
        var gap = Flat(5); gap[2] = gap[2] with { Open = 85m, High = 86m, Low = 80m, Close = 84m };
        var s1 = Backtester.Run(Cfg(Eni, gap), BuyThenSell(0, 99, stop: 91m)).Trades.Single(x => x.Side == OrderSide.Sell);
        Assert.Equal((gap[2].Time, 85m, 10m), (s1.Time, s1.Price, s1.Quantity));
        Assert.Contains("stop", s1.Reason);
        var dip = Flat(5); dip[2] = dip[2] with { Open = 95m, High = 96m, Low = 89m, Close = 90m };      // day-1 high 101 → stop 92
        Assert.Equal(92m, Backtester.Run(Cfg(Eni, dip), BuyThenSell(0, 99, stop: 91m)).Trades.Single(x => x.Side == OrderSide.Sell).Price);
    }
    [Fact] public void Taxes_Amministrato26Pct_CryptoDichiarativo33PctAtYearEnd()
    {
        var c = SyntheticCandles.FromCloses(new[] { 100m, 100m, 120m, 120m, 120m }, Start);
        var r = Backtester.Run(Cfg(Eni, c, taxes: true), BuyThenSell(0, 2));
        Assert.Equal((52m, 52m, 10_148m), (r.TaxesPaidEur, r.Trades.Single(t => t.Side == OrderSide.Sell).TaxEur, r.Stats.FinalEquity));
        Assert.Equal(0m, Backtester.Run(Cfg(Eni, c), BuyThenSell(0, 2)).TaxesPaidEur);
        var k = Backtester.Run(Cfg(Btc, c, taxes: true, regime: TaxRegime.Dichiarativo), BuyThenSell(0, 2));
        Assert.Equal((66m, 10_134m), (k.TaxesPaidEur, k.Stats.FinalEquity));
    }
    [Fact] public void BuyAndHold_InvestsAllAtFirstOpen()
    {
        var r = Backtester.Run(Cfg(Eni, SyntheticCandles.FromCloses(new[] { 100m, 110m, 150m }, Start)), BuyThenSell(99, 99));
        Assert.Equal((3, 15_000m, 10_000m), (r.Equity.Count, r.Equity[^1].BuyAndHold, r.Equity[^1].Equity));
    }
    [Fact] public void Warnings_FewCandlesAndOverfitting()
    {
        var shortR = Backtester.Run(Cfg(Eni, Flat(299)), BuyThenSell(99, 99));
        var longR = Backtester.Run(Cfg(Eni, Flat(300)), BuyThenSell(99, 99));
        Assert.Contains(FewData, shortR.Warnings); Assert.Contains(Overfit, shortR.Warnings);
        Assert.DoesNotContain(FewData, longR.Warnings); Assert.Contains(Overfit, longR.Warnings);
    }
    [Fact] public void InSampleFraction_SplitsStatsAndTrades()
    {
        var c = SyntheticCandles.FromCloses(Enumerable.Range(0, 400).Select(i => 100m + i), Start);
        var r = Backtester.Run(Cfg(Eni, c, inSample: 0.5), BuyThenSell(50, 300));
        Assert.Equal((400, 1, 1), (r.Equity.Count, r.Stats.TradeCount, r.OutOfSample!.TradeCount));
        Assert.Null(Backtester.Run(Cfg(Eni, c), BuyThenSell(50, 300)).OutOfSample);
    }
    [Fact] public void DailyLossHalt_RefusesLaterEntries()
    {
        var c = SyntheticCandles.FromCloses(new[] { 100m, 100m, 50m, 50m, 50m, 50m, 50m }, Start);
        var cfg = Cfg(Eni, c) with { Limits = new RiskLimits(MaxPositionWeight: 1m, MaxOrderEur: 1_000_000m) };
        var r = Backtester.Run(cfg, new ScriptedStrategy((s, p) => s.Daily.Count - 1 is 0 or 4 ? BuySig(s) : NoSig(s)));
        Assert.Single(r.Trades);
        Assert.Contains(r.Warnings, w => w.StartsWith("Blocco di rischio"));
        Assert.Contains("Ordini rifiutati dai limiti di rischio: 1", r.Warnings);
    }
    [Fact] public void CryptoSharpe_AnnualizedWithSqrt365()
    {
        var r = Backtester.Run(Cfg(Btc, SyntheticCandles.Zigzag(400, 100m, 0.015m, -0.01m, Start)), BuyThenSell(10, 999));
        var basis = Performance.Compute(r.Equity.Select(e => (e.Time, e.Equity)).ToList(), r.Trades, r.Stats.Exposure);
        Assert.Equal(basis.Sharpe * Math.Sqrt(365.0 / 252.0), r.Stats.Sharpe, 9);
    }
    [Fact] public void TrendStrategy_EndToEnd_IsDeterministic()
    {
        var closes = SyntheticCandles.Zigzag(300, 100m, 0.015m, -0.01m, Start).Select(x => x.Close).ToList();
        for (var i = 0; i < 200; i++) closes.Add(closes[^1] * (i % 2 == 0 ? 0.985m : 1.01m));
        var cfg = Cfg(Eni, SyntheticCandles.FromCloses(closes, Start)) with { Strategy = new StrategyConfig("trend", new TrendAtrParams(), null, null) };
        var a = Backtester.Run(cfg); var b = Backtester.Run(cfg);
        Assert.Contains(a.Trades, t => t.Side == OrderSide.Buy); Assert.Contains(a.Trades, t => t.Side == OrderSide.Sell);
        Assert.Equal(a.Trades, b.Trades); Assert.Equal(a.Stats, b.Stats);
    }

    [Fact] public void MissingInstrumentsOrCandles_Throw()
    {
        var none = new ScriptedStrategy((s, p) => NoSig(s));
        var cfg = Cfg(Eni, Flat(5));
        Assert.Throws<ArgumentException>(() => Backtester.Run(cfg with { Instruments = Array.Empty<Instrument>() }, none));
        Assert.Throws<ArgumentException>(() => Backtester.Run(cfg with { Daily = new Dictionary<string, IReadOnlyList<Candle>>() }, none));
        Assert.Throws<ArgumentException>(() => Backtester.Run(Cfg(Eni, new List<Candle>()), none));
    }

    // ---- controller rulings (rulings-task-10.md) ----

    static readonly Instrument Ko = new("KO", MarketKind.Stock, Venue.Nyse, "USD", TaxCategory.Financial, "Coca-Cola");
    const string SellCapped = "Vendite ridotte al massimo per ordine";

    static BacktestConfig Multi(bool taxes, params (Instrument I, List<Candle> C)[] xs) =>
        new(xs.Select(x => x.I).ToArray(), xs.ToDictionary(x => x.I.Symbol, x => (IReadOnlyList<Candle>)x.C), new StrategyConfig("trend", null, null, null),
            10_000m, 0m, 0m, taxes, TaxRegime.Amministrato, NoLimits);

    // ruling P04: zero-quantity orders get no risk check, no trade and no refusal count
    [Fact] public void ZeroQuantityOrders_DroppedSilently()
    {
        Signal Sell(MarketSnapshot s, decimal fraction) => new(SignalAction.Sell, s.Instrument.Symbol, fraction, 0m, OrderPurpose.Rebalance, "out");
        var r = Backtester.Run(Cfg(Eni, Flat(7)), new ScriptedStrategy((s, p) => (s.Daily.Count - 1) switch
        {
            0 => BuySig(s) with { BuyAmountEur = 10_000m },   // all the cash
            1 => BuySig(s),                                   // no cash left: spend 0
            2 => Sell(s, 0m),                                 // sell quantity 0
            3 => Sell(s, 1m),
            4 => Sell(s, 1m),                                 // no position left
            _ => NoSig(s),
        }));
        Assert.Equal(new[] { OrderSide.Buy, OrderSide.Sell }, r.Trades.Select(t => t.Side));
        Assert.DoesNotContain(r.Warnings, w => w.StartsWith("Ordini rifiutati"));
    }

    // ruling P09: deductibility comes from TaxRates.FeesDeductible, so an EmtEuro buy fee stays out of the cost basis
    [Fact] public void EmtEuro_BuyFeeNotInCostBasis()
    {
        var eurc = new Instrument("EURC/EUR", MarketKind.Crypto, Venue.Crypto, "EUR", TaxCategory.EmtEuro, "Euro Coin");
        var c = SyntheticCandles.FromCloses(new[] { 100m, 100m, 120m, 120m, 120m }, Start);
        // fee 25 %: buy 8 units at 100 (+200 € fee), sell 8 at 120 → gain 960 − 800 = 160 → 26 % = 41,60 €
        var r = Backtester.Run(Cfg(eurc, c, fee: 0.25m, taxes: true), BuyThenSell(0, 2));
        Assert.Equal(8m, r.Trades.Single(t => t.Side == OrderSide.Buy).Quantity);
        Assert.Equal((41.60m, 41.60m), (r.TaxesPaidEur, r.Trades.Single(t => t.Side == OrderSide.Sell).TaxEur));
    }

    // ruling P10: the realization date is the candle's UTC date, so a NYSE sale after a Milan sale on the same day stays in order
    [Fact] public void MixedMilanNyse_SameDaySales_RecordInDateOrder()
    {
        var c = SyntheticCandles.FromCloses(new[] { 100m, 100m, 120m, 120m, 120m }, Start);
        var r = Backtester.Run(Multi(true, (Eni, c), (Ko, c)), BuyThenSell(0, 2));
        Assert.Equal(2, r.Trades.Count(t => t.Side == OrderSide.Sell));
        Assert.Equal(104m, r.TaxesPaidEur);
    }

    // ruling P12: one warning per distinct non-EUR currency, right after the few-data warning
    [Fact] public void NonEurCurrency_WarnedOnce_AfterFewData()
    {
        var aapl = new Instrument("AAPL", MarketKind.Stock, Venue.Nyse, "usd", TaxCategory.Financial, "Apple");
        var r = Backtester.Run(Multi(false, (Eni, Flat(5)), (Ko, Flat(5)), (aapl, Flat(5))), new ScriptedStrategy((s, p) => NoSig(s)));
        Assert.Equal(new[] { FewData, "Prezzi in USD non convertiti in euro: capitale, rendimenti e tasse ignorano il cambio (stima approssimata).", Overfit },
            r.Warnings);
    }

    // rulings P13 and P14: capital of an instrument that has not started yet is held as cash; B&H trades stay out of Trades
    [Fact] public void BuyAndHold_LaterInstrumentCapitalHeldAsCash()
    {
        var isp = new Instrument("ISP.MI", MarketKind.Stock, Venue.BorsaItaliana, "EUR", TaxCategory.Financial, "Intesa Sanpaolo");
        var r = Backtester.Run(Multi(false, (Eni, Flat(4)), (isp, SyntheticCandles.FromCloses(new[] { 10m, 10m }, Start.AddDays(2)))),
            new ScriptedStrategy((s, p) => NoSig(s)));
        Assert.All(r.Equity, e => Assert.Equal(10_000m, e.BuyAndHold));
        Assert.Equal((0.0, 2), (r.BuyAndHoldStats.Cagr, r.BuyAndHoldStats.TradeCount));
        Assert.Empty(r.Trades);
    }

    // ruling C01 (+ controller flooring): a non-protective sell is capped at MaxOrderEur, the rest stays held
    [Fact] public void RebalanceSell_CappedAtMaxOrderEur_RestStaysHeld()
    {
        var c = SyntheticCandles.FromCloses(new[] { 100m, 100m, 403.7m, 403.7m, 403.7m }, Start);
        var cfg = Cfg(Eni, c) with { Limits = NoLimits with { MaxOrderEur = 500m } };
        var r = Backtester.Run(cfg, BuyThenSell(0, 2));                  // buy 500 € (capped) at Open 100, sell all at Open 403,7
        var buy = r.Trades.Single(t => t.Side == OrderSide.Buy);
        var sell = r.Trades.Single(t => t.Side == OrderSide.Sell);
        Assert.Equal((5m, 403.7m), (buy.Quantity, sell.Price));
        Assert.True(buy.Quantity * 403.7m > 2_000m);
        var notional = sell.Quantity * sell.Price;                       // 500 / 403,7 does not terminate
        Assert.True(notional <= 500m && notional > 499.99m, $"notional {notional}");
        Assert.True(buy.Quantity - sell.Quantity > 3.76m);               // the rest is still held
        Assert.DoesNotContain(r.Warnings, w => w.StartsWith("Ordini rifiutati"));
        Assert.Contains(SellCapped, r.Warnings);
    }

    // ruling C01: the stop exit is protective and never capped
    [Fact] public void StopExit_NeverCapped()
    {
        var c = Flat(6); c[4] = c[4] with { Open = 85m, High = 86m, Low = 80m, Close = 84m };
        var cfg = Cfg(Eni, c) with { Limits = NoLimits with { MaxOrderEur = 500m } };
        var r = Backtester.Run(cfg, new ScriptedStrategy((s, p) => s.Daily.Count - 1 <= 1 ? BuySig(s, 91m) : NoSig(s)));   // 2 × 500 € = 10 units
        var stop = r.Trades.Single(t => t.Side == OrderSide.Sell);
        Assert.Equal((10m, 85m), (stop.Quantity, stop.Price));
        Assert.DoesNotContain(SellCapped, r.Warnings);
    }

    // ruling C02: taxes are withdrawals, never a daily loss or a drawdown
    [Fact] public void TaxPayments_DoNotTriggerHalt()
    {
        var haltLimits = new RiskLimits(MaxPositionWeight: 1m, MaxOrderEur: 1_000_000m);   // 3 % daily loss, 15 % drawdown of 10 000 €
        Signal Out(MarketSnapshot s) => new(SignalAction.Sell, s.Instrument.Symbol, 1m, 0m, OrderPurpose.Rebalance, "out");

        // Dichiarativo crypto: +1 000 € in December → 330 € (> 300 €) paid on 31/12/2026; entry signal on 02/01/2027
        var c = SyntheticCandles.FromCloses(new[] { 100m, 100m }.Concat(Enumerable.Repeat(200m, 15)), new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
        var k = Backtester.Run(Cfg(Btc, c, taxes: true, regime: TaxRegime.Dichiarativo) with { Limits = haltLimits },
            new ScriptedStrategy((s, p) => (s.Daily.Count - 1) switch { 0 or 13 => BuySig(s), 2 => Out(s), _ => NoSig(s) }));
        Assert.Equal(330m, k.TaxesPaidEur);
        Assert.Contains(k.Trades, t => t.Side == OrderSide.Buy && t.Time == c[14].Time);
        Assert.DoesNotContain(k.Warnings, w => w.StartsWith("Blocco di rischio"));

        // Amministrato: +1 500 € → 390 € withheld on the sale day; a later entry still executes
        var a = Backtester.Run(Cfg(Eni, SyntheticCandles.FromCloses(new[] { 100m, 100m }.Concat(Enumerable.Repeat(250m, 6)), Start), taxes: true) with { Limits = haltLimits },
            new ScriptedStrategy((s, p) => (s.Daily.Count - 1) switch { 0 or 4 => BuySig(s), 2 => Out(s), _ => NoSig(s) }));
        Assert.Equal(390m, a.TaxesPaidEur);
        Assert.Equal(2, a.Trades.Count(t => t.Side == OrderSide.Buy));
        Assert.DoesNotContain(a.Warnings, w => w.StartsWith("Blocco di rischio"));
    }

    // ruling C03: the out-of-sample win rate knows the positions bought in-sample
    [Fact] public void OutOfSampleWinRate_SeededWithInSamplePositions()
    {
        var c = SyntheticCandles.FromCloses(Enumerable.Range(0, 400).Select(i => 100m + i), Start);
        var r = Backtester.Run(Cfg(Eni, c, inSample: 0.5), BuyThenSell(50, 300));   // buy in-sample, sell at a profit out-of-sample
        Assert.Equal((1.0, 1), (r.OutOfSample!.WinRate, r.OutOfSample.TradeCount));
    }

    // controller flooring: with FeeRate 0, (500 / 50,0137) × 50,0137 overshoots 500 by a decimal residue unless floored
    [Fact] public void OrdersAtCap_ZeroFee_FlooredNotRefused()
    {
        var c = SyntheticCandles.FromCloses(Enumerable.Repeat(50.0137m, 6), Start);
        var cfg = Cfg(Eni, c) with { Limits = NoLimits with { MaxOrderEur = 500m } };
        var r = Backtester.Run(cfg, new ScriptedStrategy((s, p) => (s.Daily.Count - 1) switch
        {
            0 or 1 => BuySig(s),                                                                  // 1 000 € capped at 500 €
            2 => new Signal(SignalAction.Sell, s.Instrument.Symbol, 1m, 0m, OrderPurpose.Rebalance, "out"),   // ~1 000 € capped at 500 €
            _ => NoSig(s),
        }));
        Assert.Equal(new[] { OrderSide.Buy, OrderSide.Buy, OrderSide.Sell }, r.Trades.Select(t => t.Side));
        Assert.All(r.Trades, t => Assert.True(t.Quantity * t.Price <= 500m && t.Quantity * t.Price > 499.99m, $"notional {t.Quantity * t.Price}"));
        Assert.DoesNotContain(r.Warnings, w => w.StartsWith("Ordini rifiutati"));
    }
}

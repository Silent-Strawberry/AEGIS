using BotMercati.Core.Model;
using Ind = BotMercati.Core.Indicators.Indicators;

namespace BotMercati.Core.Strategies;

public sealed class TrendAtrStrategy : IStrategy
{
    readonly TrendAtrParams p;
    public TrendAtrStrategy(TrendAtrParams p)
    {
        this.p = p;
        ParamsHash = ParamsHasher.Sha256Hex(p with { TakeProfitR = p.TakeProfitR ?? new[] { 2m, 3m } });
    }

    public string Id => "trend";
    public string ParamsHash { get; }

    /// <summary>Crypto trades every calendar day: 126 trading days become 182 calendar days.</summary>
    public static int MomentumLookbackFor(MarketKind market, int tradingDays) =>
        market == MarketKind.Crypto ? tradingDays * 365 / 252 : tradingDays;

    public Signal Evaluate(MarketSnapshot snapshot, PositionState? position, PortfolioContext portfolio)
    {
        var symbol = snapshot.Instrument.Symbol;
        Signal None(string reason) => new(SignalAction.None, symbol, 0m, 0m, OrderPurpose.Entry, reason);
        var closes = Ind.Closes(snapshot.Daily);
        var sma = Ind.Sma(closes, p.SmaLong);

        if (position is { Quantity: > 0 })
        {
            var n = closes.Length;
            var crossed = n >= 2 && !double.IsNaN(sma[^1]) && !double.IsNaN(sma[^2]) && closes[^2] >= sma[^2] && closes[^1] < sma[^1];
            var exit = ExitRules.Evaluate(position, snapshot.Quote, double.NaN, p, symbol);
            if (exit.Action != SignalAction.None) return exit;
            // ruling P03: the crossing is detected from closes; the live price is not re-tested.
            if (crossed && p.BelowSmaSellFraction > 0)
                return new Signal(SignalAction.Sell, symbol, p.BelowSmaSellFraction, 0m, OrderPurpose.Rebalance, "chiusura sotto SMA200");
            var v = portfolio.PositionValuesEur.GetValueOrDefault(symbol);
            var cap = portfolio.BudgetEur * p.MaxPositionWeight;
            if (portfolio.BudgetEur > 0 && v > cap * 1.25m)
                return new Signal(SignalAction.Sell, symbol, (v - cap) / v, 0m, OrderPurpose.Rebalance, "taglio al peso massimo");
            return exit;
        }

        var lookback = MomentumLookbackFor(snapshot.Instrument.Market, p.MomentumLookback);
        if (closes.Length < p.SmaLong + 1) return None("dati insufficienti");
        var rsi = Ind.Rsi(closes, p.RsiPeriod)[^1];
        var atr = Ind.Atr(snapshot.Daily, p.AtrPeriod)[^1];
        var mom = Ind.Momentum(closes, lookback);
        if (double.IsNaN(sma[^1]) || double.IsNaN(rsi) || double.IsNaN(atr) || double.IsNaN(mom)) return None("dati insufficienti");

        if (!(closes[^1] > sma[^1])) return None("prezzo sotto SMA200");
        if (!(mom > 0)) return None("momentum non positivo");
        if (!(rsi < p.RsiMaxEntry)) return None($"RSI {rsi:0} troppo alto");

        var price = snapshot.Quote.Last;
        var dist = ExitRules.InitialStopDistance(atr, p.AtrStopMultiplier);
        var amount = Math.Min(Math.Min(portfolio.BudgetEur * p.RiskPerTrade / (dist / price), portfolio.BudgetEur * p.MaxPositionWeight), portfolio.CashEur);
        if (amount <= 0) return None("liquidità insufficiente");
        return new Signal(SignalAction.Buy, symbol, 0m, amount, OrderPurpose.Entry, $"ingresso trend: sopra SMA200, momentum positivo, RSI {rsi:0}", price - dist);
    }
}

using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using Xunit;
namespace BotMercati.Tests.Core;

public class ExitRulesTests
{
    static readonly TrendAtrParams P = new();
    static PositionState Pos(decimal highest = 100m, int steps = 0) => new("BTC/EUR", 1m, 100m, highest, 9m, steps, "trend", true);
    static Signal Eval(PositionState p, decimal last, double sma = 80) =>
        ExitRules.Evaluate(p, new Quote("BTC/EUR", last, last, last, DateTimeOffset.UnixEpoch), sma, P, "BTC/EUR");

    [Fact] public void InitialStop_SellsAll()
    {
        var s = Eval(Pos(), 91m);
        Assert.Equal((SignalAction.Sell, OrderPurpose.StopExit, 1m), (s.Action, s.Purpose, s.SellFraction));
        Assert.Contains("stop iniziale", s.Reason);
        Assert.Equal(SignalAction.None, Eval(Pos(), 91.01m).Action);
    }
    [Fact] public void TrailingStop_FromHighestPrice()
    {
        var s = Eval(Pos(highest: 120m), 111m);
        Assert.Equal((OrderPurpose.StopExit, 1m, (decimal?)111m), (s.Purpose, s.SellFraction, s.StopPrice));
        Assert.Contains("trailing", s.Reason);
        Assert.Equal(111m, ExitRules.StopPrice(Pos(highest: 120m)));
        Assert.Equal(102m, ExitRules.EmergencyStopPrice(Pos(highest: 120m), P));      // 120 - 2 x 9
    }
    [Fact] public void TakeProfit_ThirdAt2R_HalfOfRemainderAt3R_ThenNone()
    {
        var s1 = Eval(Pos(highest: 118m), 118m);                                      // 100 + 2 x 9
        Assert.Equal((OrderPurpose.TakeProfit, 1m / 3m), (s1.Purpose, s1.SellFraction)); Assert.Contains("+2R", s1.Reason);
        var s2 = Eval(Pos(highest: 127m, steps: 1), 127m);                            // 1/3 of original = 1/2 of remaining 2/3
        Assert.Equal(OrderPurpose.TakeProfit, s2.Purpose); Assert.Equal(0.5m, Math.Round(s2.SellFraction, 6)); Assert.Contains("+3R", s2.Reason);
        Assert.Equal(SignalAction.None, Eval(Pos(highest: 140m, steps: 2), 140m).Action);
        Assert.Equal(SignalAction.None, Eval(Pos(highest: 117.99m), 117.99m).Action);
    }
    [Fact] public void BelowSma200_SellsHalf_NaNSkips_StopWins()
    {
        var s = Eval(Pos(), 97m, sma: 98);
        Assert.Equal((SignalAction.Sell, OrderPurpose.Rebalance, 0.5m, "chiusura sotto SMA200"), (s.Action, s.Purpose, s.SellFraction, s.Reason));
        Assert.Equal(SignalAction.None, Eval(Pos(), 97m, sma: double.NaN).Action);
        Assert.Equal(OrderPurpose.StopExit, Eval(Pos(), 90m, sma: 98).Purpose);
    }
    [Fact] public void InitialStopDistance_IsMultipleOfAtr() => Assert.Equal(7.5m, ExitRules.InitialStopDistance(2.5, 3m));
}

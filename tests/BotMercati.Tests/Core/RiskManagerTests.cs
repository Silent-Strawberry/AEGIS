using BotMercati.Core.Model;
using BotMercati.Core.Risk;
using Xunit;

namespace BotMercati.Tests.Core;

public class RiskManagerTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    static readonly RiskManager Rm = new(new RiskLimits());
    static RiskContext Ctx() => new(BudgetEur: 10_000m, EquityEur: 10_000m, PeakEquityEur: 10_000m, DayStartEquityEur: 10_000m,
        OrdersToday: 0, PositionValueEurAfterOrder: 500m, Quote: new Quote("BTC/EUR", 100m, 100.5m, 100.2m, Now),
        Now: Now, ClockSkewMs: 0, Halted: false, AnomalyPause: false);
    static OrderRequest Order(OrderPurpose p, OrderSide s, decimal qty = 1m, decimal price = 100.5m) => new("bm-test", "BTC/EUR", s, qty, price, p, "test");

    [Fact] public void Halted_AllowsStopExit_BlocksEntry()
    {
        var ctx = Ctx() with { Halted = true };
        Assert.True(Rm.Check(Order(OrderPurpose.StopExit, OrderSide.Sell), ctx).Allowed);
        Assert.True(Rm.Check(Order(OrderPurpose.EmergencyStop, OrderSide.Sell), ctx).Allowed);
        foreach (var (p, s) in new[] { (OrderPurpose.Entry, OrderSide.Buy), (OrderPurpose.Pac, OrderSide.Buy),
                                       (OrderPurpose.Rebalance, OrderSide.Sell), (OrderPurpose.TakeProfit, OrderSide.Sell) })
        {
            var d = Rm.Check(Order(p, s), ctx);
            Assert.False(d.Allowed); Assert.Contains("bloccato", d.Reason); Assert.False(d.TriggerHalt);
        }
    }
    [Fact] public void OrderValueAboveMax_Refused_ProtectiveExempt()
    {
        Assert.Contains("importo", Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy, qty: 5m), Ctx()).Reason);   // 502,50 €
        Assert.True(Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy, qty: 4.9m), Ctx()).Allowed);              // 492,45 €
        Assert.True(Rm.Check(Order(OrderPurpose.StopExit, OrderSide.Sell, qty: 10m, price: 99.5m), Ctx()).Allowed);
    }
    [Fact] public void PositionWeightAboveMax_RefusesEntryBuy_NotSellsPacRebalance()
    {
        var ctx = Ctx() with { PositionValueEurAfterOrder = 1_001m };
        Assert.Contains("peso", Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy), ctx).Reason);
        Assert.True(Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy), Ctx() with { PositionValueEurAfterOrder = 1_000m }).Allowed);
        Assert.True(Rm.Check(Order(OrderPurpose.TakeProfit, OrderSide.Sell), ctx).Allowed);
        Assert.True(Rm.Check(Order(OrderPurpose.Pac, OrderSide.Buy), ctx).Allowed);
        Assert.True(Rm.Check(Order(OrderPurpose.Rebalance, OrderSide.Buy), ctx).Allowed);
        Assert.Contains("budget", Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy), Ctx() with { BudgetEur = 0m }).Reason);
    }
    [Fact] public void MaxOrdersPerDay_Refused_ProtectiveExempt()
    {
        Assert.False(Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy), Ctx() with { OrdersToday = 10 }).Allowed);
        Assert.True(Rm.Check(Order(OrderPurpose.StopExit, OrderSide.Sell), Ctx() with { OrdersToday = 10 }).Allowed);
        Assert.True(Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy), Ctx() with { OrdersToday = 9 }).Allowed);
    }
    [Fact] public void WideSpread_RefusesNonProtective()
    {
        var ctx = Ctx() with { Quote = new Quote("BTC/EUR", 100m, 101.5m, 100.7m, Now) };   // 1,49 % of mid
        Assert.Contains("spread", Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy, price: 101.5m), ctx).Reason);
        Assert.True(Rm.Check(Order(OrderPurpose.StopExit, OrderSide.Sell, price: 99.5m), ctx).Allowed);
    }
    [Fact] public void StaleQuote_RefusesAllOrders()
    {
        var stale = Ctx() with { Quote = Ctx().Quote with { Time = Now.AddSeconds(-121) } };
        foreach (var p in Enum.GetValues<OrderPurpose>()) Assert.Contains("dati vecchi", Rm.Check(Order(p, OrderSide.Sell), stale).Reason);
        Assert.True(Rm.Check(Order(OrderPurpose.StopExit, OrderSide.Sell), Ctx() with { Quote = Ctx().Quote with { Time = Now.AddSeconds(-120) } }).Allowed);
    }
    [Theory, InlineData(5001L, false), InlineData(-5001L, false), InlineData(5000L, true)]
    public void ClockSkew_RefusesAllOrders(long skewMs, bool allowed)
    {
        var d = Rm.Check(Order(OrderPurpose.EmergencyStop, OrderSide.Sell), Ctx() with { ClockSkewMs = skewMs });
        Assert.Equal(allowed, d.Allowed);
        if (!allowed) Assert.Contains("orologio", d.Reason);
    }
    [Fact] public void AnomalyPause_RefusesNonProtective()
    {
        Assert.Contains("anomal", Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy), Ctx() with { AnomalyPause = true }).Reason);
        Assert.True(Rm.Check(Order(OrderPurpose.EmergencyStop, OrderSide.Sell), Ctx() with { AnomalyPause = true }).Allowed);
    }
    [Fact] public void SymbolAnomalous_PostponesStopExit_NeverTheEmergencyStop()                       // final review F7
    {
        var d = Rm.Check(Order(OrderPurpose.StopExit, OrderSide.Sell), Ctx() with { SymbolAnomalous = true });
        Assert.Equal((false, "prezzi anomali su questo simbolo: uscita rinviata"), (d.Allowed, d.Reason));
        Assert.True(Rm.Check(Order(OrderPurpose.EmergencyStop, OrderSide.Sell), Ctx() with { SymbolAnomalous = true }).Allowed);
        Assert.True(Rm.Check(Order(OrderPurpose.StopExit, OrderSide.Sell), Ctx() with { AnomalyPause = true }).Allowed);   // the global pause is not used
    }
    [Fact] public void DailyLoss_TriggersHalt()
    {
        var d = Rm.CheckHaltConditions(Ctx() with { EquityEur = 9_700m });
        Assert.True(d.TriggerHalt); Assert.False(d.Allowed); Assert.Contains("perdita giornaliera", d.Reason);
        Assert.False(Rm.CheckHaltConditions(Ctx() with { EquityEur = 9_701m }).TriggerHalt);
    }
    [Fact] public void Drawdown_TriggersHalt()
    {
        var ctx = Ctx() with { PeakEquityEur = 11_000m, DayStartEquityEur = 9_600m, EquityEur = 9_500m };   // 11 000 − 15 % of 10 000
        var d = Rm.CheckHaltConditions(ctx);
        Assert.True(d.TriggerHalt); Assert.Contains("drawdown", d.Reason);
        Assert.False(Rm.CheckHaltConditions(ctx with { EquityEur = 9_501m }).TriggerHalt);
    }
    [Fact] public void MarketableLimitPrice_HalfPercentThroughTheBook()
    {
        var q = new Quote("BTC/EUR", 100m, 101m, 100.5m, Now);
        Assert.Equal(99.5m, Rm.MarketableLimitPrice(OrderSide.Sell, q));
        Assert.Equal(101.505m, Rm.MarketableLimitPrice(OrderSide.Buy, q));
    }
    [Fact] public void IsAnomalous_EightPercentWithinFiveMinutes()
    {
        Assert.True(Rm.IsAnomalous(new[] { (Now.AddMinutes(-4), 100m), (Now.AddMinutes(-1), 108m) }, Now));
        Assert.True(Rm.IsAnomalous(new[] { (Now.AddMinutes(-3), 108m), (Now, 100m) }, Now));            // drops count too
        Assert.False(Rm.IsAnomalous(new[] { (Now.AddMinutes(-4), 100m), (Now.AddMinutes(-1), 107.9m) }, Now));
        Assert.False(Rm.IsAnomalous(new[] { (Now.AddMinutes(-6), 100m), (Now, 108m) }, Now));            // outside window
        Assert.True(RiskManager.IsProtective(OrderPurpose.EmergencyStop));
        Assert.False(RiskManager.IsProtective(OrderPurpose.Manual));
    }
    [Fact] public void EmptyBook_RefusesEntry()
    {
        var ctx = Ctx() with { Quote = new Quote("BTC/EUR", 0m, 0m, 0m, Now) };
        Assert.Contains("quotazione non valida", Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy), ctx).Reason);
    }
    [Theory]
    [InlineData(0, 100, 100)]
    [InlineData(100, 0, 100)]
    [InlineData(101, 100, 100)]
    [InlineData(100, 101, 0)]
    public void InvalidQuote_BlocksProtectiveToo(double bid, double ask, double last)
    {
        var ctx = Ctx() with { Quote = new Quote("BTC/EUR", (decimal)bid, (decimal)ask, (decimal)last, Now) };
        foreach (var purpose in new[] { OrderPurpose.StopExit, OrderPurpose.EmergencyStop })
        {
            var d = Rm.Check(Order(purpose, OrderSide.Sell), ctx);
            Assert.False(d.Allowed);
            Assert.Contains("quotazione non valida", d.Reason);
        }
    }
    [Fact] public void DailyLoss_IsMeasuredOnBudget_NotOnDayStartEquity()
    {
        var ctx = Ctx() with { DayStartEquityEur = 12_000m, PeakEquityEur = 12_000m, BudgetEur = 10_000m };
        var d = Rm.CheckHaltConditions(ctx with { EquityEur = 11_700m });
        Assert.True(d.TriggerHalt); Assert.False(d.Allowed); Assert.Equal("limite di perdita giornaliera raggiunto", d.Reason);
        Assert.True(Rm.CheckHaltConditions(ctx with { EquityEur = 11_701m }).Allowed);
    }
}

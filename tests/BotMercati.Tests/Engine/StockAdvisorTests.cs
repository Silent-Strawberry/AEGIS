using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Core.Tax;
using BotMercati.Engine.Data;
using BotMercati.Tests.Core;

namespace BotMercati.Tests.Engine;

public partial class StockAdvisorTests
{
    static readonly DateTimeOffset At0910 = new(2026, 12, 1, 8, 10, 0, TimeSpan.Zero);                // Tue 09:10 Rome
    static ScriptedStrategy S(Signal sig) => new((_, _) => sig);

    [Fact] public async Task Buy_AfterFirst15Minutes_LimitStopValidityFee_NoDuplicate()
    {
        using var f = new EngineFixture(At0910);
        f.StockQuote("ENI.MI", 13.98m, 14.00m, 14.00m);
        var adv = f.Advisor(_ => S(new Signal(SignalAction.Buy, "ENI.MI", 0m, 480m, OrderPurpose.Entry, "ingresso trend", 12.50m)));
        Assert.Empty(await adv.RunAsync(default));                                                       // 09:10 < 09:15
        f.Clock.Advance(TimeSpan.FromMinutes(6));
        var s = Assert.Single(await adv.RunAsync(default));
        // limit 14,00 × 1,005; floor(480 / 14,07); broker stop = limit − (14,00 − 12,50); fee 0,19 % of 478,38 < minimum
        Assert.Equal((OrderSide.Buy, 34m, 14.07m, (decimal?)12.57m), (s.Side, s.Quantity, s.LimitPrice, s.BrokerStopPrice));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 16, 30, 0, TimeSpan.Zero), s.ValidUntil);         // 17:30 Rome
        Assert.Equal((2.95m, 0m, SuggestionState.Pending, At0910), (s.FeeEstimateEur, s.TaxEstimateEur, s.State, s.DataAsOf));
        f.Clock.Advance(TimeSpan.FromMinutes(30)); f.StockQuote("ENI.MI", 13.98m, 14.00m, 14.00m);
        Assert.Empty(await adv.RunAsync(default));                                                       // same symbol/side/day
        Assert.Single(f.Repo.Suggestions.List(SuggestionState.Pending)); Assert.Single(f.Repo.Journal.Query(kind: "suggestion"));
    }
    [Fact] public async Task Sell_ManagedPosition_TaxPreviewAmministrato_NothingRecorded()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 100m, 10m, managed: true));
        f.StockQuote("ENI.MI", 12.00m, 12.02m, 12.01m);
        var s = Assert.Single(await f.Advisor(_ => S(new Signal(SignalAction.Sell, "ENI.MI", 1m, 0m, OrderPurpose.StopExit, "trailing stop"))).RunAsync(default));
        Assert.Equal((OrderSide.Sell, 100m, 11.94m, (decimal?)null), (s.Side, s.Quantity, s.LimitPrice, s.BrokerStopPrice));
        Assert.Equal((2.95m, 49.67m), (s.FeeEstimateEur, s.TaxEstimateEur));                             // (1 194 − 1 000 − 2,95) × 26 %
        Assert.Empty(f.Repo.Tax.Realizations(MarketKind.Stock, false));
    }
    [Fact] public async Task MonitoredPosition_ReviewAlertsAtMinus20AndMinus35_OnceEach_NoSuggestions()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 100m, 10m, managed: false));
        var adv = f.Advisor(_ => S(new Signal(SignalAction.Sell, "ENI.MI", 1m, 0m, OrderPurpose.StopExit, "x")));
        foreach (var last in new[] { 8.00m, 7.90m, 6.50m, 6.40m })
        { f.StockQuote("ENI.MI", last, last, last); Assert.Empty(await adv.RunAsync(default)); f.Clock.Advance(TimeSpan.FromMinutes(1)); }
        var alerts = f.Repo.Journal.Query(kind: "alert").Select(a => a.Message).ToList();
        Assert.Equal(2, alerts.Count); Assert.Contains(alerts, m => m.Contains("-20%")); Assert.Contains(alerts, m => m.Contains("-35%"));
    }
    [Fact] public async Task MarkExecuted_BuyWeightedAverage_SellRealization_TwiceRefused_Ignore()
    {
        using var f = new EngineFixture(At0910);
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10m, 10m, managed: true));
        var adv = f.Advisor();
        var buy = f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 10m, 12m));
        f.Repo.Kv.Set($"stock.review:{f.Repo.StockPositions.GetBySymbol("ENI.MI")!.Id}", "35");
        Assert.Equal(SuggestionState.Executed, (await adv.MarkExecutedAsync(buy, 12m, 10m, 2m, f.Clock.UtcNow, default)).State);
        var p = Assert.Single(f.Repo.StockPositions.All());
        Assert.Equal((20m, 11.10m), (p.Quantity, p.AverageCostEur));                                    // (100 + 120 + 2) / 20
        Assert.Null(f.Repo.Kv.Get($"stock.review:{p.Id}"));                                              // new average, new review levels
        await Assert.ThrowsAsync<InvalidOperationException>(() => adv.MarkExecutedAsync(buy, 12m, 10m, 2m, f.Clock.UtcNow, default));
        await adv.MarkExecutedAsync(f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Sell, 5m, 13m)), 13m, 5m, 2.95m, f.Clock.UtcNow, default);
        var r = Assert.Single(f.Repo.Tax.Realizations(MarketKind.Stock, false));
        Assert.Equal((65m, 55.50m, 2.95m, TaxCategory.Financial), (r.ProceedsEur, r.CostEur, r.FeesEur, r.Category));
        Assert.Equal(15m, Assert.Single(f.Repo.StockPositions.All()).Quantity);
        Assert.Equal(SuggestionState.Ignored, adv.Ignore(f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 1m, 12m))).State);
        Assert.Equal(3, f.Repo.Journal.Query(kind: "suggestion").Count);
    }

    [Fact] public async Task SuggestionsDisabled_ReviewAlertsStillRun_NoSuggestionsNoExpiry()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 100m, 10m, managed: true));
        var old = f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 1m, 12m) with { ValidUntil = At0910 });
        f.StockQuote("ENI.MI", 6.40m, 6.40m, 6.40m);
        var adv = f.Advisor(_ => S(new Signal(SignalAction.Sell, "ENI.MI", 1m, 0m, OrderPurpose.StopExit, "x")));
        Assert.Empty(await adv.RunAsync(default, suggestionsEnabled: false));
        Assert.Equal(1, f.StockData.DailyCalls);                                                         // the candle cache is still refreshed
        Assert.Contains(f.Repo.Journal.Query(kind: "alert"), a => a.Message.Contains("-35%"));
        Assert.Equal(SuggestionState.Pending, f.Repo.Suggestions.Get(old)!.State);
        Assert.Single(await adv.RunAsync(default));
        Assert.Equal(SuggestionState.Expired, f.Repo.Suggestions.Get(old)!.State);
    }
    [Fact] public async Task Sell_NonProtective_CappedAtMaxOrder_WithNote()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 100m, 10m, managed: true));
        f.StockQuote("ENI.MI", 12.00m, 12.02m, 12.01m);
        var s = Assert.Single(await f.Advisor(_ => S(new Signal(SignalAction.Sell, "ENI.MI", 1m, 0m, OrderPurpose.TakeProfit, "presa di profitto"))).RunAsync(default));
        Assert.Equal(41m, s.Quantity);                                                                   // floor(500 / 11,94)
        Assert.Contains("ridotto al massimo per ordine (500 €)", s.Reason);
    }
    [Fact] public async Task MissingFxRate_SkipsUsdSymbol_OneAlertPerDay_OtherSymbolsContinue()
    {
        using var f = new EngineFixture(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));         // 16:00 Rome, 10:00 New York
        f.Config.Stocks.Watchlist = ["AAPL", "ENI.MI"]; f.Fx.Missing = true;
        f.StockQuote("AAPL", 99m, 100m, 100m); f.StockQuote("ENI.MI", 13.98m, 14.00m, 14.00m);
        var adv = f.Advisor(sym => S(new Signal(SignalAction.Buy, sym, 0m, 300m, OrderPurpose.Entry, "x")));
        var s = Assert.Single(await adv.RunAsync(default)); Assert.Equal("ENI.MI", s.Symbol);
        await adv.RunAsync(default);
        Assert.Single(f.Repo.Journal.Query(kind: "alert"), a => a.Message.Contains("Cambio BCE"));
    }
    [Fact] public async Task MonitoredHolding_NeverGetsSuggestions_WhileManagedOneDoes()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 100m, 10m, managed: false));
        f.StockQuote("ENI.MI", 12.00m, 12.02m, 12.01m);
        var adv = f.Advisor(_ => S(new Signal(SignalAction.Sell, "ENI.MI", 1m, 0m, OrderPurpose.StopExit, "x")));
        Assert.Empty(await adv.RunAsync(default));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 100m, 10m, managed: true));
        Assert.Single(await adv.RunAsync(default));
    }
    [Fact] public async Task ManagedTrendPosition_ShortHistory_KeepsNoStop_DoesNotThrow()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.StockData.SetDaily("ENI.MI", []);
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10m, 10m, managed: true));
        f.StockQuote("ENI.MI", 12.00m, 12.02m, 12.01m);
        Assert.Empty(await f.Advisor(_ => S(new Signal(SignalAction.None, "ENI.MI", 0m, 0m, OrderPurpose.Entry, "x"))).RunAsync(default));
        Assert.Equal(0m, f.Repo.StockPositions.GetBySymbol("ENI.MI")!.InitialStopDistance);
        Assert.Single(f.Repo.Journal.Query(kind: "decision"), d => d.Message.Contains("dati insufficienti per lo stop"));
    }
    [Fact] public async Task ManagedTrendPosition_GetsThreeAtrStop()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10m, 10m, managed: true));
        f.StockQuote("ENI.MI", 12.00m, 12.02m, 12.01m);
        await f.Advisor(_ => S(new Signal(SignalAction.None, "ENI.MI", 0m, 0m, OrderPurpose.Entry, "x"))).RunAsync(default);
        var p = f.Repo.StockPositions.GetBySymbol("ENI.MI")!;
        Assert.True(p.InitialStopDistance > 0); Assert.Equal(12.01m, p.HighestPriceSinceEntry);
    }
    [Fact] public async Task DailyCandles_FetchedOncePerDay_AndStored()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.StockQuote("ENI.MI", 13.98m, 14.00m, 14.00m);
        var adv = f.Advisor(_ => S(new Signal(SignalAction.None, "ENI.MI", 0m, 0m, OrderPurpose.Entry, "x")));
        await adv.RunAsync(default); f.Clock.Advance(TimeSpan.FromMinutes(1)); f.StockQuote("ENI.MI", 13.98m, 14.00m, 14.00m); await adv.RunAsync(default);
        Assert.Equal(1, f.StockData.DailyCalls);
        Assert.Equal(30, f.Repo.Candles.Get("stocks", "ENI.MI", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)).Count);
        await f.Advisor(_ => S(new Signal(SignalAction.None, "ENI.MI", 0m, 0m, OrderPurpose.Entry, "x"))).RunAsync(default);   // restart: kv marker, no new download
        Assert.Equal(1, f.StockData.DailyCalls);
    }
    [Fact] public async Task MarkExecuted_SellToZero_DeletesPosition_MissingFxRefusedBeforeAnyWrite()
    {
        using var f = new EngineFixture(At0910);
        var adv = f.Advisor();
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 5m, 10m, managed: true));
        var id = f.Repo.StockPositions.GetBySymbol("ENI.MI")!.Id; f.Repo.Kv.Set($"stock.review:{id}", "20");
        var sell = f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Sell, 5m, 13m));
        await Assert.ThrowsAsync<ArgumentException>(() => adv.MarkExecutedAsync(sell, 13m, 6m, 1m, f.Clock.UtcNow, default));
        await Assert.ThrowsAsync<ArgumentException>(() => adv.MarkExecutedAsync(sell, 0m, 5m, 1m, f.Clock.UtcNow, default));
        await adv.MarkExecutedAsync(sell, 13m, 5m, 1m, f.Clock.UtcNow, default);
        Assert.Empty(f.Repo.StockPositions.All()); Assert.Null(f.Repo.Kv.Get($"stock.review:{id}"));
        var usd = f.Repo.Suggestions.Add(StockSamples.Sugg("AAPL", OrderSide.Buy, 1m, 100m)); f.Fx.Missing = true;
        await Assert.ThrowsAsync<ArgumentException>(() => adv.MarkExecutedAsync(usd, 100m, 1m, 1m, f.Clock.UtcNow, default));
        Assert.Equal(SuggestionState.Pending, f.Repo.Suggestions.Get(usd)!.State); Assert.Empty(f.Repo.StockPositions.All());
    }
    [Fact] public async Task AddHolding_ValidatesSource_MergesWeighted_KeepsExistingSource()
    {
        using var f = new EngineFixture(At0910);
        var adv = f.Advisor();
        await Assert.ThrowsAsync<ArgumentException>(() => adv.AddHoldingAsync("ENI.MI", 1m, 10m, null, 0m, false, "web", default));
        await Assert.ThrowsAsync<ArgumentException>(() => adv.AddHoldingAsync("ENI.MI", 0m, 10m, null, 0m, false, "csv", default));
        var a = await adv.AddHoldingAsync("eni.mi", 10m, 10m, new DateOnly(2025, 3, 15), 2m, false, "csv", default);
        Assert.Equal(("ENI.MI", "csv", false, 10.2m), (a.Symbol, a.Source, a.ManagedByBot, a.AverageCostEur));
        var b = await adv.AddHoldingAsync("ENI.MI", 10m, 12m, null, 0m, false, "manual", default);
        Assert.Equal(("csv", 20m, 11.1m), (b.Source, b.Quantity, b.AverageCostEur));
        Assert.Single(f.Repo.StockPositions.All());
    }

    [Fact] public async Task AddHolding_MergeAcrossManagedFlag_Refused_BothDirections()
    {
        using var f = new EngineFixture(At0910);
        var adv = f.Advisor();
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 34m, 14m, managed: true));
        var e1 = await Assert.ThrowsAsync<ArgumentException>(() => adv.AddHoldingAsync("ENI.MI", 1200m, 13m, null, 0m, false, "csv", default));
        Assert.Contains("gestita dal bot", e1.Message);
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ISP.MI", 10m, 3m, managed: false));
        var e2 = await Assert.ThrowsAsync<ArgumentException>(() => adv.AddHoldingAsync("ISP.MI", 5m, 3m, null, 0m, true, "manual", default));
        Assert.Contains("monitorata", e2.Message);
        Assert.Equal(new[] { 34m, 10m }, f.Repo.StockPositions.All().OrderBy(x => x.Symbol).Select(x => x.Quantity));
    }
    [Fact] public async Task AddHolding_Merge_ResetsReviewState()
    {
        using var f = new EngineFixture(At0910);
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10m, 10m, managed: false));
        var id = f.Repo.StockPositions.GetBySymbol("ENI.MI")!.Id; f.Repo.Kv.Set($"stock.review:{id}", "20");
        await f.Advisor().AddHoldingAsync("ENI.MI", 10m, 8m, null, 0m, false, "manual", default);
        Assert.Null(f.Repo.Kv.Get($"stock.review:{id}"));
    }
    [Fact] public async Task OneSymbolThrowing_JournaledOnce_LaterSymbolsStillGetReviewAlerts()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Config.Stocks.Watchlist = ["ENI.MI", "ISP.MI"];
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ISP.MI", 100m, 10m, managed: false));
        f.StockQuote("ENI.MI", 13.98m, 14.00m, 14.00m); f.StockQuote("ISP.MI", 6.40m, 6.40m, 6.40m);
        var adv = f.Advisor(sym => sym == "ENI.MI" ? throw new InvalidOperationException("boom") : S(new Signal(SignalAction.None, sym, 0m, 0m, OrderPurpose.Entry, "x")));
        Assert.Empty(await adv.RunAsync(default)); await adv.RunAsync(default);
        Assert.Single(f.Repo.Journal.Query(kind: "decision"), d => d.Message.Contains("errore nel ciclo per ENI.MI"));
        Assert.Contains(f.Repo.Journal.Query(kind: "alert"), a => a.Message.Contains("-35%") && a.Symbol == "ISP.MI");
    }
    [Fact] public async Task Sell_FractionalHolding_NoSuggestion_OneDecision()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 0.5m, 10m, managed: true));
        f.StockQuote("ENI.MI", 12.00m, 12.02m, 12.01m);
        var adv = f.Advisor(_ => S(new Signal(SignalAction.Sell, "ENI.MI", 1m, 0m, OrderPurpose.StopExit, "stop")));
        Assert.Empty(await adv.RunAsync(default)); await adv.RunAsync(default);
        Assert.Single(f.Repo.Journal.Query(kind: "decision"), d => d.Message.Contains("quantità frazionaria: vendi manualmente"));
    }
    [Fact] public async Task Sell_FullQuantity_IsFlooredToWholeShares()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10.5m, 10m, managed: true));
        f.StockQuote("ENI.MI", 12.00m, 12.02m, 12.01m);
        var s = Assert.Single(await f.Advisor(_ => S(new Signal(SignalAction.Sell, "ENI.MI", 1m, 0m, OrderPurpose.StopExit, "stop"))).RunAsync(default));
        Assert.Equal(10m, s.Quantity);
    }
    [Fact] public async Task Pac_LowerCaseWatchlist_DoesNotRepeatTheNextDay()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Config.Stocks.Watchlist = ["eni.mi"]; f.Config.Stocks.Strategy = new StrategyConfig("pac", null, new PacParams(300m, 7), null);
        f.StockQuote("eni.mi", 13.98m, 14.00m, 14.00m);
        var adv = f.Advisor();
        var s = Assert.Single(await adv.RunAsync(default));
        await adv.MarkExecutedAsync(s.Id, 14m, s.Quantity, 2.95m, f.Clock.UtcNow, default);
        f.Clock.Advance(TimeSpan.FromDays(1)); f.StockQuote("eni.mi", 13.98m, 14.00m, 14.00m);
        Assert.Empty(await adv.RunAsync(default));
    }
    [Fact] public async Task InvalidTaxCategory_FallsBackToFinancial_OneDecisionPerDay()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Config.Stocks.TaxCategories["ENI.MI"] = TaxCategory.Crypto;
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 100m, 10m, managed: true));
        f.StockQuote("ENI.MI", 12.00m, 12.02m, 12.01m);
        var s = Assert.Single(await f.Advisor(_ => S(new Signal(SignalAction.Sell, "ENI.MI", 1m, 0m, OrderPurpose.StopExit, "stop"))).RunAsync(default));
        Assert.Equal(49.67m, s.TaxEstimateEur);
        Assert.Single(f.Repo.Journal.Query(kind: "decision"), d => d.Message.Contains("categoria fiscale non valida"));
    }
}

using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Core.Tax;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Data;
using BotMercati.Tests.Core;
using Microsoft.Data.Sqlite;

namespace BotMercati.Tests.Engine;

/// <summary>Final whole-branch review (final-review-fixlist.md): stock advisor items.</summary>
public partial class StockAdvisorTests
{
    // ---- F1: a holding the user hands to the bot is measured from the hand-over price ----

    [Fact] public async Task CsvHolding_SwitchedToManaged_AnchoredAtLast()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10m, 20m, managed: true) with { Source = "csv" });   // bought at 20, now 12
        f.StockQuote("ENI.MI", 12.00m, 12.02m, 12.01m);
        Assert.Empty(await f.Advisor(_ => S(new Signal(SignalAction.None, "ENI.MI", 0m, 0m, OrderPurpose.Entry, "x"))).RunAsync(default));
        var p = f.Repo.StockPositions.GetBySymbol("ENI.MI")!;
        Assert.True(p.InitialStopDistance > 0);
        Assert.Equal(12.01m, p.ExitReference);
        Assert.True(ExitRules.StopPrice(p.ToPositionState()) < 12.01m);                                  // not 20 − 3 × ATR
        // a bot-bought position keeps its entry as the anchor
        using var g = new EngineFixture(At0910.AddMinutes(20));
        g.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10m, 10m, managed: true) with { Source = "suggestion" });
        g.StockQuote("ENI.MI", 12.00m, 12.02m, 12.01m);
        await g.Advisor(_ => S(new Signal(SignalAction.None, "ENI.MI", 0m, 0m, OrderPurpose.Entry, "x"))).RunAsync(default);
        Assert.Null(g.Repo.StockPositions.GetBySymbol("ENI.MI")!.ExitReference);
    }

    // ---- F4: no decision on yesterday's history ----

    [Fact] public async Task Refetch_ReturnsNothing_NoSuggestionThatDay_OneDecision()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        var adv = f.Advisor(_ => S(new Signal(SignalAction.Buy, "ENI.MI", 0m, 300m, OrderPurpose.Entry, "ingresso")));
        f.StockQuote("ENI.MI", 13.98m, 14.00m, 14.00m);
        Assert.Single(await adv.RunAsync(default));                                                      // day 1: today's history
        f.Clock.Advance(TimeSpan.FromDays(1)); f.StockData.SetDaily("ENI.MI", []);                       // day 2: 429 / timeout
        for (var i = 0; i < 2; i++)
        {
            f.StockQuote("ENI.MI", 13.98m, 14.00m, 14.00m);
            Assert.Empty(await adv.RunAsync(default));
            f.Clock.Advance(TimeSpan.FromMinutes(1));
        }
        Assert.Single(f.Repo.Journal.Query(kind: "decision"), d => d.Message == "storico di oggi non disponibile per ENI.MI: decisione rinviata");
        f.StockData.SetDaily("ENI.MI", SyntheticCandles.FromCloses(Enumerable.Repeat(14m, 31), new DateTimeOffset(2026, 10, 31, 0, 0, 0, TimeSpan.Zero)));
        f.Clock.Advance(TimeSpan.FromMinutes(15)); f.StockQuote("ENI.MI", 13.98m, 14.00m, 14.00m);
        Assert.Single(await adv.RunAsync(default));                                                      // the 15-minute retry brings today's history
    }

    // ---- F5: the below-SMA half sale is suggested once per episode ----

    [Fact] public async Task BelowSmaSuggestion_UsesUpTheEpisode()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10m, 10m, managed: true));
        f.StockQuote("ENI.MI", 12.00m, 12.02m, 12.01m);
        var episode = new DateOnly(2026, 11, 27);
        var adv = f.Advisor(_ => S(new Signal(SignalAction.Sell, "ENI.MI", 0.5m, 0m, OrderPurpose.Rebalance, TrendAtrStrategy.BelowSmaReason, EpisodeStart: episode)));
        Assert.Equal(5m, Assert.Single(await adv.RunAsync(default)).Quantity);
        Assert.Equal(episode, f.Repo.StockPositions.GetBySymbol("ENI.MI")!.BelowSmaSoldOn);
    }

    // ---- F15: one strategy per asset owns the position ----

    [Fact] public async Task PositionOfAnotherStrategy_NotTradedByTheConfiguredOne_OwnerExitsStillApply()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));                                         // configured: trend
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 100m, 10m, managed: true) with { StrategyId = "pac" });
        f.StockQuote("ENI.MI", 12.00m, 12.02m, 12.01m);
        var adv = f.Advisor(_ => S(new Signal(SignalAction.Sell, "ENI.MI", 0.5m, 0m, OrderPurpose.Rebalance, "taglio al peso massimo")));
        Assert.Empty(await adv.RunAsync(default));
        Assert.Single(f.Repo.Journal.Query(kind: "decision"), d => d.Message == "ENI.MI: posizione della strategia pac, la strategia trend non la gestisce");

        using var g = new EngineFixture(At0910.AddMinutes(20));
        g.Config.Stocks.Strategy = new StrategyConfig("pac", null, new PacParams(300m, 1), null);
        g.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 100m, 10m, managed: true) with { InitialStopDistance = 3m, HighestPriceSinceEntry = 15m });   // stop 12, +2R at 16
        g.StockQuote("ENI.MI", 13.98m, 14.00m, 14.00m);
        Assert.Empty(await g.Advisor().RunAsync(default));                                               // no PAC buy into the trend position
        g.Clock.Advance(TimeSpan.FromMinutes(1)); g.StockQuote("ENI.MI", 11.90m, 11.92m, 11.91m);
        var exit = Assert.Single(await g.Advisor().RunAsync(default));                                   // the trend's own stop
        Assert.Equal((OrderSide.Sell, OrderPurpose.StopExit), (exit.Side, exit.Purpose));
    }

    // ---- F19: lots and the regime's cost method ----

    static readonly DateTimeOffset Nov25 = new(2026, 11, 25, 10, 0, 0, TimeSpan.Zero), Nov26 = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);

    static async Task<Realization> BuyTwiceSellTen(EngineFixture f)
    {
        var adv = f.Advisor();
        await adv.MarkExecutedAsync(f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 10m, 100m)), 100m, 10m, 0m, Nov25, default);
        await adv.MarkExecutedAsync(f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 10m, 200m)), 200m, 10m, 0m, Nov26, default);
        Assert.Equal(2, f.Repo.StockLots.ForSymbol("ENI.MI").Count);
        await adv.MarkExecutedAsync(f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Sell, 10m, 250m)), 250m, 10m, 0m, f.Clock.UtcNow, default);
        return Assert.Single(f.Repo.Tax.Realizations(MarketKind.Stock, false));
    }

    [Fact] public async Task Dichiarativo_SellUsesLifo_RemainingLotIsTheOldest()
    {
        using var f = new EngineFixture(At0910);
        f.Config.Stocks.Regime = TaxRegime.Dichiarativo;
        Assert.Equal(2_000m, (await BuyTwiceSellTen(f)).CostEur);
        var lot = Assert.Single(f.Repo.StockLots.ForSymbol("ENI.MI"));
        Assert.Equal((10m, 1_000m), (lot.Quantity, lot.CostEur));
        Assert.Equal((10m, 100m), (f.Repo.StockPositions.GetBySymbol("ENI.MI")!.Quantity, f.Repo.StockPositions.GetBySymbol("ENI.MI")!.AverageCostEur));
    }
    [Fact] public async Task Amministrato_SellUsesTheWeightedAverage()
    {
        using var f = new EngineFixture(At0910);
        Assert.Equal(1_500m, (await BuyTwiceSellTen(f)).CostEur);
        Assert.Equal(150m, f.Repo.StockPositions.GetBySymbol("ENI.MI")!.AverageCostEur);
    }
    [Fact] public async Task FundInDichiarativo_UsesTheWeightedAverage()
    {
        using var f = new EngineFixture(At0910);
        f.Config.Stocks.Regime = TaxRegime.Dichiarativo; f.Config.Stocks.TaxCategories["ENI.MI"] = TaxCategory.Fund;
        Assert.Equal(1_500m, (await BuyTwiceSellTen(f)).CostEur);
    }
    [Fact] public void Migration2_OneLotPerExistingPosition()
    {
        using var f = new EngineFixture(At0910);
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 30m, 13.456m, managed: false));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ISP.MI", 7m, 3.1m, managed: true));
        using (var c = f.Db.Open()) using (var tx = c.BeginTransaction()) { Db.SeedStockLots(c, tx); tx.Commit(); }
        var eni = Assert.Single(f.Repo.StockLots.ForSymbol("ENI.MI"));
        Assert.Equal((new DateOnly(2026, 11, 2), 30m, 403.68m, "manual"), (eni.Date, eni.Quantity, eni.CostEur, eni.Source));
        Assert.Equal(21.7m, Assert.Single(f.Repo.StockLots.ForSymbol("ISP.MI")).CostEur);
    }

    // ---- F20: an expired suggestion can still be confirmed for 7 days ----

    [Fact] public async Task ExpiredSuggestion_ExecutedBeforeItsValidity_Recorded_SevenDaysLaterRefused_ExpiryPublished()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10m, 10m, managed: true));
        var adv = f.Advisor(_ => S(new Signal(SignalAction.None, "ENI.MI", 0m, 0m, OrderPurpose.Entry, "x")));
        var changed = new List<StockSuggestion>(); adv.SuggestionChanged += changed.Add;
        var sell = f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Sell, 5m, 13m) with { ValidUntil = At0910 });
        f.StockQuote("ENI.MI", 13m, 13m, 13m);
        await adv.RunAsync(default);
        Assert.Equal(SuggestionState.Expired, f.Repo.Suggestions.Get(sell)!.State);
        Assert.Equal((sell, SuggestionState.Expired), (Assert.Single(changed).Id, changed[0].State));
        f.Clock.Advance(TimeSpan.FromHours(10));                                                         // confirmed in the evening
        var done = await adv.MarkExecutedAsync(sell, 13m, 5m, 1m, At0910.AddMinutes(-5), default);
        Assert.Equal(SuggestionState.Executed, done.State);
        Assert.Equal(5m, f.Repo.StockPositions.GetBySymbol("ENI.MI")!.Quantity);
        Assert.Single(f.Repo.Tax.Realizations(MarketKind.Stock, false));
        var late = f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Sell, 1m, 13m) with { ValidUntil = At0910 });
        f.Repo.Suggestions.UpdateState(late, SuggestionState.Pending, SuggestionState.Expired);
        f.Clock.Set(At0910.AddDays(7).AddMinutes(1));
        var e = await Assert.ThrowsAsync<SuggestionExpiredException>(() => adv.MarkExecutedAsync(late, 13m, 1m, 1m, At0910.AddMinutes(-5), default));
        Assert.Equal("Ordine scaduto da più di 7 giorni: registra la vendita dalla posizione", e.Message);
    }

    // ---- F21: an executed suggestion can be corrected ----

    [Fact] public async Task CorrectedBuy_SameAsADirectExecutionAtTheCorrectedValues()
    {
        using var f = new EngineFixture(At0910);
        var adv = f.Advisor();
        var buy = f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 10m, 12m));
        await adv.MarkExecutedAsync(buy, 12m, 10m, 2.95m, f.Clock.UtcNow, default);                    // Telegram: the suggested values
        var corrected = await adv.CorrectAsync(buy, 11.9m, 8m, 3.5m, f.Clock.UtcNow, default);
        Assert.Equal((11.9m, 8m, 3.5m), (corrected.ExecutedPrice, corrected.ExecutedQuantity, corrected.ExecutedFeesEur));
        using var g = new EngineFixture(At0910);
        var direct = g.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 10m, 12m));
        await g.Advisor().MarkExecutedAsync(direct, 11.9m, 8m, 3.5m, g.Clock.UtcNow, default);
        var (a, b) = (f.Repo.StockPositions.GetBySymbol("ENI.MI")!, g.Repo.StockPositions.GetBySymbol("ENI.MI")!);
        Assert.Equal((b.Quantity, b.AverageCostEur, b.AverageEntryPrice), (a.Quantity, a.AverageCostEur, a.AverageEntryPrice));
        Assert.Equal(Assert.Single(g.Repo.StockLots.ForSymbol("ENI.MI")).CostEur, Assert.Single(f.Repo.StockLots.ForSymbol("ENI.MI")).CostEur);
        Assert.Contains(f.Repo.Journal.Query(kind: "manual"), j => j.Message.StartsWith($"Ordine {buy} corretto"));
    }
    [Fact] public async Task CorrectedSell_RealizationReplacedNotDuplicated()
    {
        using var f = new EngineFixture(At0910);
        f.Config.Stocks.Regime = TaxRegime.Dichiarativo;
        var adv = f.Advisor();
        await adv.MarkExecutedAsync(f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 10m, 100m)), 100m, 10m, 0m, Nov25, default);
        await adv.MarkExecutedAsync(f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 10m, 200m)), 200m, 10m, 0m, Nov26, default);
        var sell = f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Sell, 10m, 250m));
        await adv.MarkExecutedAsync(sell, 250m, 10m, 2.95m, f.Clock.UtcNow, default);
        await adv.CorrectAsync(sell, 240m, 15m, 4m, f.Clock.UtcNow, default);                            // really sold 15 at 240
        var r = Assert.Single(f.Repo.Tax.Realizations(MarketKind.Stock, false));
        Assert.Equal((3_600m, 2_500m, 4m), (r.ProceedsEur, r.CostEur, r.FeesEur));                        // LIFO: 10 × 200 + 5 × 100
        Assert.Equal(5m, f.Repo.StockPositions.GetBySymbol("ENI.MI")!.Quantity);
        await Assert.ThrowsAsync<ArgumentException>(() => adv.CorrectAsync(sell, 240m, 21m, 4m, f.Clock.UtcNow, default));   // more than was held
    }

    // ---- F22: the portfolio can be edited ----

    [Fact] public async Task DeleteEditAndManualSale_OfAHolding()
    {
        using var f = new EngineFixture(At0910);
        var adv = f.Advisor();
        var eni = await adv.AddHoldingAsync("ENI.MI", 100m, 10m, new DateOnly(2025, 3, 1), 0m, false, "csv", default);
        var isp = await adv.AddHoldingAsync("ISP.MI", 50m, 3m, null, 0m, false, "manual", default);
        Assert.True(await adv.DeleteHoldingAsync(isp.Id, default));
        Assert.Null(f.Repo.StockPositions.GetBySymbol("ISP.MI")); Assert.Empty(f.Repo.StockLots.ForSymbol("ISP.MI"));
        var edited = await adv.EditHoldingAsync(eni.Id, 80m, 11m, new DateOnly(2025, 2, 1), default);
        Assert.Equal((80m, 11m, new DateOnly(2025, 2, 1)), (edited!.Quantity, edited.AverageCostEur, edited.OpenedOn));
        var lot = Assert.Single(f.Repo.StockLots.ForSymbol("ENI.MI"));
        Assert.Equal((80m, 880m, new DateOnly(2025, 2, 1)), (lot.Quantity, lot.CostEur, lot.Date));
        var sold = await adv.RecordSaleAsync(eni.Id, 30m, 14m, 2.95m, new DateOnly(2026, 11, 30), default);        // a monitored holding sold at the broker
        Assert.Equal(50m, sold!.Quantity);
        var r = Assert.Single(f.Repo.Tax.Realizations(MarketKind.Stock, false));
        Assert.Equal((420m, 330m, 2.95m, new DateOnly(2026, 11, 30)), (r.ProceedsEur, r.CostEur, r.FeesEur, r.Date));
        Assert.Null(await adv.RecordSaleAsync(eni.Id, 50m, 14m, 0m, new DateOnly(2026, 11, 30), default));          // sold out: the row goes
        Assert.Empty(f.Repo.StockPositions.All()); Assert.Empty(f.Repo.StockLots.ForSymbol("ENI.MI"));
        Assert.Contains(f.Repo.Journal.Query(kind: "manual"), j => j.Message.StartsWith("Vendita registrata"));
    }
    [Fact] public async Task EditRefused_WhileASuggestionIsPending()
    {
        using var f = new EngineFixture(At0910);
        var adv = f.Advisor();
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10m, 10m, managed: true));
        f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Sell, 5m, 13m));
        var id = f.Repo.StockPositions.GetBySymbol("ENI.MI")!.Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() => adv.EditHoldingAsync(id, 5m, null, null, default));
    }

    // ---- F23: daily-loss and drawdown halts for the stock budget ----

    [Fact] public async Task ManagedPositionsDown4PctOfTheBudget_Halt_NoBuys_SalesContinue_UnhaltClears()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Config.Stocks.Watchlist = ["ENI.MI", "ISP.MI"];
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 100m, 10m, managed: true));
        var signal = new Signal(SignalAction.None, "x", 0m, 0m, OrderPurpose.Entry, "x");
        var adv = f.Advisor(sym => S(signal with { Symbol = sym }));
        f.StockQuote("ENI.MI", 10m, 10m, 10m); f.StockQuote("ISP.MI", 3m, 3m, 3m);
        await adv.RunAsync(default);                                                                     // day start 10 000 €
        Assert.False(adv.StocksHalted);
        f.Clock.Advance(TimeSpan.FromMinutes(5)); f.StockQuote("ENI.MI", 6m, 6m, 6m); f.StockQuote("ISP.MI", 3m, 3m, 3m);   // −400 €: 4 % of the budget
        signal = new Signal(SignalAction.Buy, "x", 0m, 300m, OrderPurpose.Entry, "ingresso");
        Assert.Empty(await adv.RunAsync(default));
        Assert.True(adv.StocksHalted);
        Assert.Equal("Azioni: blocco di rischio: limite di perdita giornaliera raggiunto. Nuovi acquisti non suggeriti; le vendite restano.",
            Assert.Single(f.Repo.Journal.Query(kind: "halt")).Message);
        f.Clock.Advance(TimeSpan.FromMinutes(1)); f.StockQuote("ENI.MI", 6m, 6m, 6m); f.StockQuote("ISP.MI", 3m, 3m, 3m);
        signal = new Signal(SignalAction.Sell, "x", 0.5m, 0m, OrderPurpose.Rebalance, "ribilanciamento");
        Assert.Equal(("ENI.MI", OrderSide.Sell), (Assert.Single(await adv.RunAsync(default)).Symbol, OrderSide.Sell));   // the sale is still suggested
        await adv.UnhaltAsync("ui", default);
        Assert.False(adv.StocksHalted);
        Assert.Single(f.Repo.Journal.Query(kind: "halt"));
    }

    // ---- M2: a tighter risk weight gives a smaller entry ----

    [Fact] public async Task RiskWeight3Pct_EntrySuggestionSizedToIt()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Config.Risk = f.Config.Risk with { MaxPositionWeight = 0.03m };
        f.StockQuote("ENI.MI", 13.98m, 14.00m, 14.00m);
        var s = Assert.Single(await f.Advisor(_ => S(new Signal(SignalAction.Buy, "ENI.MI", 0m, 1_000m, OrderPurpose.Entry, "ingresso"))).RunAsync(default));
        Assert.Equal(21m, s.Quantity);                                                                    // floor(300 / 14,07)
    }

    // ---- M3: the history fetched covers the strategy's own windows ----

    [Fact] public async Task SmaLong350_OnStocks_FetchesEnoughHistory_EntryPossible()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Config.Stocks.Strategy = new StrategyConfig("trend", new TrendAtrParams(SmaLong: 350), null, null);
        var closes = new List<Candle>(); var price = 10m; var i = 0;
        for (var d = new DateTimeOffset(2025, 4, 1, 0, 0, 0, TimeSpan.Zero); d < new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero); d = d.AddDays(1))
        {
            if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            var next = price * (i++ % 2 == 0 ? 1.015m : 0.99m);
            closes.Add(new Candle(d, price, Math.Max(price, next) * 1.01m, Math.Min(price, next) * 0.99m, next, 1000m));
            price = next;
        }
        f.StockData.SetDaily("ENI.MI", closes);
        f.StockQuote("ENI.MI", price - 0.01m, price + 0.01m, price);
        var s = Assert.Single(await f.Advisor().RunAsync(default));
        Assert.Equal(OrderSide.Buy, s.Side);
        Assert.True(f.StockData.LastFrom <= new DateOnly(2026, 12, 1).AddDays(-509), $"{f.StockData.LastFrom}");   // ceil(351 × 365/252) + 30 calendar days
    }

    // ---- F2: one execution = one transaction ----

    [Fact] public async Task MarkExecuted_CrashOnThePositionWrite_SuggestionStaysPending_NoRealization()
    {
        using var f = new EngineFixture(At0910);
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10m, 10m, managed: true));
        var adv = f.Advisor();
        var sell = f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Sell, 5m, 13m));
        using (f.FailWrites("stock_positions"))
            await Assert.ThrowsAnyAsync<SqliteException>(() => adv.MarkExecutedAsync(sell, 13m, 5m, 1m, f.Clock.UtcNow, default));
        Assert.Equal(SuggestionState.Pending, f.Repo.Suggestions.Get(sell)!.State);
        Assert.Empty(f.Repo.Tax.Realizations(MarketKind.Stock, false));
        Assert.Equal(10m, f.Repo.StockPositions.GetBySymbol("ENI.MI")!.Quantity);
        Assert.Empty(f.Repo.Journal.Query(kind: "suggestion"));

        await adv.MarkExecutedAsync(sell, 13m, 5m, 1m, f.Clock.UtcNow, default);
        Assert.Single(f.Repo.Tax.Realizations(MarketKind.Stock, false));
        Assert.Equal(5m, f.Repo.StockPositions.GetBySymbol("ENI.MI")!.Quantity);
    }

    // ---- final review residual R4: a stale history set still lets the quote-based exits through ----

    [Fact] public async Task Refetch_ReturnsNothing_QuoteBelowTheStop_OneStopExitSuggestion()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10m, 14m, managed: true) with { Source = "suggestion", InitialStopDistance = 1m });   // stop 13
        var adv = f.Advisor(_ => S(new Signal(SignalAction.None, "ENI.MI", 0m, 0m, OrderPurpose.Entry, "x")));
        f.StockQuote("ENI.MI", 13.98m, 14.00m, 14.00m);
        Assert.Empty(await adv.RunAsync(default));                                                       // day 1: today's history, no exit
        f.Clock.Advance(TimeSpan.FromDays(1)); f.StockData.SetDaily("ENI.MI", []);                       // day 2: 429 / timeout
        f.StockQuote("ENI.MI", 12.48m, 12.50m, 12.50m);
        var s = Assert.Single(await adv.RunAsync(default));
        Assert.Equal((OrderSide.Sell, OrderPurpose.StopExit, 10m), (s.Side, s.Purpose, s.Quantity));
        Assert.Single(f.Repo.Journal.Query(kind: "decision"), d => d.Message == "storico di oggi non disponibile per ENI.MI: decisione rinviata");
    }

    // ---- final review residual R5: a corrected sale takes the same lots ----

    [Fact] public async Task CorrectedSell_PriceOnly_TwoSameDayLots_LifoCostUnchanged()
    {
        using var f = new EngineFixture(At0910);
        f.Config.Stocks.Regime = TaxRegime.Dichiarativo;
        var adv = f.Advisor();
        await adv.AddHoldingAsync("ENI.MI", 10m, 100m, new DateOnly(2026, 11, 25), 0m, true, "manual", default);
        await adv.MarkExecutedAsync(f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 10m, 200m)), 200m, 10m, 0m, Nov25, default);
        var sell = f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Sell, 10m, 250m));
        await adv.MarkExecutedAsync(sell, 250m, 10m, 0m, f.Clock.UtcNow, default);
        Assert.Equal(2_000m, Assert.Single(f.Repo.Tax.Realizations(MarketKind.Stock, false)).CostEur);   // LIFO: the 200 € lot
        await adv.CorrectAsync(sell, 245m, 10m, 0m, f.Clock.UtcNow, default);                           // only the price was wrong
        var r = Assert.Single(f.Repo.Tax.Realizations(MarketKind.Stock, false));
        Assert.Equal((2_450m, 2_000m), (r.ProceedsEur, r.CostEur));
        await adv.CorrectAsync(sell, 246m, 10m, 0m, f.Clock.UtcNow, default);                           // corrected again: the same lot
        Assert.Equal(2_000m, Assert.Single(f.Repo.Tax.Realizations(MarketKind.Stock, false)).CostEur);
        Assert.Equal((10m, 1_000m), (f.Repo.StockPositions.GetBySymbol("ENI.MI")!.Quantity, f.Repo.StockLots.ForSymbol("ENI.MI").Sum(l => l.CostEur)));
        await adv.AddHoldingAsync("ENI.MI", 1m, 150m, null, 0m, true, "manual", default);                // the lots changed after the sale
        await Assert.ThrowsAsync<ArgumentException>(() => adv.CorrectAsync(sell, 247m, 10m, 0m, f.Clock.UtcNow, default));
    }

    // ---- final review residual R6: handing over, editing or removing a managed holding is not a trading result ----

    [Fact] public async Task HoldingHandedOver_UnrealizedLoss10PctOfTheBudget_NoHalt()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Config.Stocks.BudgetEur = 10_000m;
        var adv = f.Advisor(_ => S(new Signal(SignalAction.None, "ENI.MI", 0m, 0m, OrderPurpose.Entry, "x")));
        var held = await adv.AddHoldingAsync("ENI.MI", 500m, 15m, new DateOnly(2026, 6, 1), 0m, false, "csv", default);   // monitored, cost 15
        f.StockQuote("ENI.MI", 12.98m, 13.00m, 13.00m);                                                  // −1 000 €: 10 % of the budget
        await adv.RunAsync(default);                                                                    // references at 10 000
        await adv.SetManagedByBotAsync(held.Id, true, default);
        f.Clock.Advance(TimeSpan.FromMinutes(1)); f.StockQuote("ENI.MI", 12.98m, 13.00m, 13.00m);
        await adv.RunAsync(default);
        Assert.False(adv.StocksHalted);
        Assert.Empty(f.Repo.Journal.Query(kind: "halt"));
    }
    [Fact] public async Task ManagedHoldingEditedOrRemoved_NoHalt()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Config.Stocks.BudgetEur = 10_000m;
        var adv = f.Advisor(_ => S(new Signal(SignalAction.None, "ENI.MI", 0m, 0m, OrderPurpose.Entry, "x")));
        f.StockQuote("ENI.MI", 12.98m, 13.00m, 13.00m);
        var held = await adv.AddHoldingAsync("ENI.MI", 500m, 11m, new DateOnly(2026, 6, 1), 0m, true, "csv", default);    // managed, +1 000 €
        await adv.RunAsync(default);                                                                    // references at 11 000
        await adv.EditHoldingAsync(held.Id, null, 15m, null, default);                                  // the real cost was 15: −2 000 €
        f.Clock.Advance(TimeSpan.FromMinutes(1)); f.StockQuote("ENI.MI", 12.98m, 13.00m, 13.00m);
        await adv.RunAsync(default);
        Assert.False(adv.StocksHalted);
        await adv.EditHoldingAsync(held.Id, null, 11m, null, default);                                  // back to a gain, then removed
        await adv.RunAsync(default);
        await adv.DeleteHoldingAsync(held.Id, default);
        f.Clock.Advance(TimeSpan.FromMinutes(1)); f.StockQuote("ENI.MI", 12.98m, 13.00m, 13.00m);
        await adv.RunAsync(default);
        Assert.False(adv.StocksHalted);
        Assert.Empty(f.Repo.Journal.Query(kind: "halt"));
    }

    // ---- final review residual 2: a managed holding without a price is valued at its cost; the references stay ----

    [Fact] public async Task ManagedAdd_WithoutAQuote_ValuedAtCost_ReferencesKept_OneLine()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        var adv = f.Advisor(_ => S(new Signal(SignalAction.None, "ENI.MI", 0m, 0m, OrderPurpose.Entry, "x")));
        f.StockQuote("ENI.MI", 12.98m, 13.00m, 13.00m);
        await adv.RunAsync(default);                                                                    // references at 10 000
        static decimal? Ref(EngineFixture f, string key) => decimal.TryParse(f.Repo.Kv.Get(key), System.Globalization.NumberStyles.Number,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
        await adv.AddHoldingAsync("ISP.MI", 100m, 3m, null, 0m, true, "manual", default);               // never quoted yet
        Assert.Equal(10_000m, Ref(f, "bot.peak:stocks"));
        Assert.Equal(10_000m, Ref(f, "bot.daystart:stocks:2026-12-01"));
        Assert.Single(f.Repo.Journal.Query(kind: "config"), e => e.Message.Contains("ISP.MI") && e.Message.Contains("al costo"));
    }
}

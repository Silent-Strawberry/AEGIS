using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Core.Tax;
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
}

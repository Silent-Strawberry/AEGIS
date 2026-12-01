using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using BotMercati.Tests.Core;
using Microsoft.Data.Sqlite;

namespace BotMercati.Tests.Engine;

/// <summary>Final whole-branch review, group A (final-review-fixlist.md).</summary>
public partial class CryptoBotTests
{
    static async Task<OrderRequest> PlaceRow(EngineFixture f, OrderPurpose purpose, OrderSide side, decimal qty, decimal price, int k, bool isPaper = true)
    {
        var req = new OrderRequest(ClientOrderIds.For(f.Ex.ExchangeId, "BTC/EUR", purpose, new DateOnly(2026, 12, 1), k), "BTC/EUR", side, qty, price, purpose, "test");
        f.Repo.Orders.Upsert(new OrderRecord(req, f.Ex.ExchangeId, isPaper, OrderState.Open, null, 0m, null, null, f.Clock.UtcNow, f.Clock.UtcNow));
        await f.Ex.PlaceLimitOrderAsync(req, default);
        return req;
    }

    static readonly DateTimeOffset Nov1 = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    static DateOnly Day(int month, int day) => new(2026, month, day);

    /// <summary>Records (candle date, close) of the newest candle each daily evaluation saw.</summary>
    static ScriptedStrategy Recorder(List<(DateOnly Day, decimal Close)> seen, Func<MarketSnapshot, PositionState?, Signal>? then = null) =>
        S((s, p) => { seen.Add((DateOnly.FromDateTime(s.Daily[^1].Time.UtcDateTime), s.Daily[^1].Close)); return then?.Invoke(s, p) ?? None(s); });

    // ---- F4: the daily decision never runs on a kept or short candle set ----

    [Fact] public async Task DailyCandles_RefetchFails_KeptSetNeverFeedsYesterdaysPartialCandle()
    {
        using var f = new EngineFixture(T0);                                                              // 1 Dec 09:00: the set holds 1 Dec in progress
        f.Ex.Candles["BTC/EUR"] = SyntheticCandles.FromCloses(Enumerable.Repeat(100m, 31), Nov1);
        var seen = new List<(DateOnly, decimal)>();
        var bot = f.NewBot(_ => Recorder(seen));
        f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        Assert.Equal(new[] { (Day(11, 30), 100m) }, seen);
        f.Clock.Set(new DateTimeOffset(2026, 12, 2, 0, 10, 0, TimeSpan.Zero));                           // day D = 2 Dec
        f.Ex.FailNext(nameof(ICryptoExchange.GetDailyCandlesAsync), new ExchangeException("timeout", transient: true));
        f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        Assert.Single(seen);                                                                             // the kept set's 1 Dec is a 09:00 snapshot
        f.Ex.Candles["BTC/EUR"] = SyntheticCandles.FromCloses(Enumerable.Repeat(100m, 30).Append(107m).Append(107m), Nov1);   // the real 1 Dec closed at 107
        f.Clock.Advance(TimeSpan.FromMinutes(1)); f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        Assert.Single(seen);                                                                             // retried at most every 5 minutes
        f.Clock.Advance(TimeSpan.FromMinutes(5)); f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        Assert.Equal((Day(12, 1), 107m), seen[^1]);
    }
    [Fact] public async Task DailyCandles_ShortFetch_NotCachedForTheDay_DecisionRunsOnYesterdaySameDay()
    {
        using var f = new EngineFixture(new DateTimeOffset(2026, 12, 2, 0, 10, 0, TimeSpan.Zero));
        f.Ex.Candles["BTC/EUR"] = SyntheticCandles.FromCloses(Enumerable.Repeat(100m, 30), Nov1);         // up to 30 Nov = D − 2
        var seen = new List<(DateOnly, decimal)>();
        var bot = f.NewBot(_ => Recorder(seen));
        f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        f.Ex.Candles["BTC/EUR"] = SyntheticCandles.FromCloses(Enumerable.Repeat(100m, 31), Nov1);         // the exchange catches up: 1 Dec
        f.Clock.Advance(TimeSpan.FromMinutes(5)); f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        Assert.Equal(Day(12, 1), seen[^1].Item1);
        Assert.DoesNotContain(seen, x => x.Item1 == Day(11, 30));
    }

    // ---- F5: the below-SMA half sale fires once per episode; anomaly and spread refusals postpone ----

    /// <summary>259 closes at 100 then 97 from 30 Nov (the crossing) onward, up to <paramref name="last"/> (in progress).</summary>
    static List<Candle> CrossingOn30Nov(DateOnly last)
    {
        var start = new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero).AddDays(-259);
        var below = last.DayNumber - Day(11, 30).DayNumber + 1;
        return SyntheticCandles.FromCloses(Enumerable.Repeat(100m, 259).Concat(Enumerable.Repeat(97m, below)), start, wick: 0m);
    }

    [Fact] public async Task BelowSma_CrossingCandleMissed_HalfSaleOnTheNextEvaluation()
    {
        using var f = new EngineFixture(new DateTimeOffset(2026, 12, 2, 0, 10, 0, TimeSpan.Zero));
        f.Ex.Candles["BTC/EUR"] = CrossingOn30Nov(Day(12, 2));
        f.SeedPosition(new PositionState("BTC/EUR", 1m, 100m, 100m, 9m, 0, "trend", true));
        f.Repo.Kv.Set("eval:paper:BTC/EUR", "2026-11-29");                                             // down on 1 Dec: 30 Nov never evaluated
        var bot = f.NewBot(_ => new TrendAtrStrategy(new TrendAtrParams()));
        f.Quote("BTC/EUR", 97m); await bot.RunCycleAsync(default);
        var sale = Assert.Single(f.Ex.Placed);
        Assert.Equal((OrderPurpose.Rebalance, 0.5m, TrendAtrStrategy.BelowSmaReason), (sale.Purpose, sale.Quantity, sale.Reason));
        Assert.Equal(Day(11, 30), f.Repo.Positions.Get("BTC/EUR", true)!.BelowSmaSoldOn);
        f.Clock.Advance(TimeSpan.FromDays(1)); f.Ex.Candles["BTC/EUR"] = CrossingOn30Nov(Day(12, 3));
        f.Ex.Fill(sale.ClientOrderId); f.Quote("BTC/EUR", 97m); await bot.RunCycleAsync(default);    // same episode: once
        Assert.Single(f.Ex.Placed);
    }
    [Fact] public async Task BelowSma_RefusedWhileHaltedOnTheCrossingDay_SellsAfterTheUnhalt()
    {
        using var f = new EngineFixture(T0);                                                             // 1 Dec: 30 Nov is the crossing
        f.Ex.Candles["BTC/EUR"] = CrossingOn30Nov(Day(12, 1));
        f.SeedPosition(new PositionState("BTC/EUR", 1m, 100m, 100m, 9m, 0, "trend", true));
        f.State.Halted = true; f.State.HaltReason = "test"; f.State.Save(f.Repo);
        var bot = f.NewBot(_ => new TrendAtrStrategy(new TrendAtrParams()));
        f.Quote("BTC/EUR", 97m); await bot.RunCycleAsync(default);
        Assert.Empty(f.Ex.Placed);
        Assert.Contains(f.Repo.Journal.Query(kind: "decision"), e => e.Message.Contains("bot bloccato"));
        bot.Unhalt("ui");
        f.Clock.Set(new DateTimeOffset(2026, 12, 2, 0, 10, 0, TimeSpan.Zero)); f.Ex.Candles["BTC/EUR"] = CrossingOn30Nov(Day(12, 2));
        f.Quote("BTC/EUR", 97m); await bot.RunCycleAsync(default);
        Assert.Equal(OrderPurpose.Rebalance, Assert.Single(f.Ex.Placed).Purpose);
    }
    [Fact] public async Task DailyEntry_RefusedForAnAnomalyPause_RerunAfterThePause()
    {
        using var f = new EngineFixture(T0);
        var bot = f.NewBot(_ => S((s, p) => p is null ? Buy(s) : None(s)));
        f.State.AnomalyPauseUntil = T0.AddMinutes(30);
        f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        Assert.Empty(f.Ex.Placed);
        Assert.Contains(f.Repo.Journal.Query(kind: "decision"), e => e.Message.Contains("pausa per prezzi anomali"));
        f.Clock.Advance(TimeSpan.FromMinutes(31)); f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        Assert.Equal(OrderPurpose.Entry, Assert.Single(f.Ex.Placed).Purpose);
    }

    // ---- F6: PAC cadence on calendar dates ----

    [Theory, InlineData(7, new[] { 0, 7, 14 }), InlineData(1, new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14 })]
    public async Task Pac_BuysEveryNDays_FillSecondsAfterThePlacement(int everyDays, int[] expected)
    {
        var start = new DateTimeOffset(2026, 12, 1, 0, 0, 30, TimeSpan.Zero);
        using var f = new EngineFixture(start);
        f.Ex.Candles["BTC/EUR"] = SyntheticCandles.FromCloses(Enumerable.Repeat(100m, 60), Nov1);
        f.Config.Crypto.Strategy = new StrategyConfig("pac", null, new PacParams(100m, everyDays), null);
        f.State = BotState.Load(f.Repo, f.Clock);
        f.Reconciler = new Reconciler(_ => f.Ex, f.Repo, f.Journal, f.State, () => f.Config, f.Clock);
        var bot = new CryptoBot(_ => f.Ex, f.Reconciler, f.Repo, f.Journal, f.Hub, f.State, () => f.Config, f.Clock);   // the configured PAC
        var days = new List<int>();
        for (var d = 0; d < 15; d++)
        {
            f.Clock.Set(start.AddDays(d)); f.Quote("BTC/EUR", 100m);
            var before = f.Ex.Placed.Count;
            await bot.RunCycleAsync(default);
            if (f.Ex.Placed.Count == before) continue;
            days.Add(d);
            f.Clock.Advance(TimeSpan.FromSeconds(5)); f.Ex.Fill(f.Ex.Placed[^1].ClientOrderId);
        }
        Assert.Equal(expected, days);
    }

    // ---- F7: no stop exit at the bottom of a wick ----

    [Fact] public async Task StopExit_PostponedWhileTheSymbolIsAnomalous_ExitsOnceTheSpikeLeavesTheWindow()
    {
        using var f = new EngineFixture(T0);
        f.SeedPosition(Held());                                                                           // stop 91
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        for (var i = 1; i <= 5; i++)                                                                       // −10 % in a minute, then flat: the window holds 100
        { f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Quote("BTC/EUR", 90m); await bot.RunCycleAsync(default); }
        Assert.Empty(f.Ex.Placed);
        Assert.Single(f.Repo.Journal.Query(kind: "decision"), e => e.Message.Contains("prezzi anomali su questo simbolo: uscita rinviata"));
        f.Clock.Advance(TimeSpan.FromSeconds(61)); f.Quote("BTC/EUR", 90m); await bot.RunCycleAsync(default);   // 100 left the 5-minute window
        var exit = Assert.Single(f.Ex.Placed);
        Assert.Equal((OrderPurpose.StopExit, 1m), (exit.Purpose, exit.Quantity));
    }
    [Fact] public async Task StopExit_WickRecovered_NoSale()
    {
        using var f = new EngineFixture(T0);
        f.SeedPosition(Held());
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Quote("BTC/EUR", 90m); await bot.RunCycleAsync(default);
        for (var i = 0; i < 7; i++) { f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Quote("BTC/EUR", 99m); await bot.RunCycleAsync(default); }
        Assert.Empty(f.Ex.Placed);
    }

    // ---- F9: cash is reserved for buys placed or still open ----

    [Fact] public async Task Pac100OnTwoSymbols_150OfCash_OneBuy()
    {
        using var f = new EngineFixture(T0);
        f.Config.Crypto.BudgetEur = 150m; f.Config.Crypto.Watchlist = ["BTC/EUR", "ETH/EUR"];
        f.Quote("BTC/EUR", 100m); f.Quote("ETH/EUR", 50m);
        await f.NewBot(_ => new PacStrategy(new PacParams(100m, 1), _ => null)).RunCycleAsync(default);
        Assert.Equal("BTC/EUR", Assert.Single(f.Ex.Placed).Symbol);
    }
    [Fact] public async Task OpenUnfilledBuy_Reserved_NextBuyAtMost50()
    {
        using var f = new EngineFixture(T0);
        f.Config.Crypto.BudgetEur = 150m; f.Config.Crypto.Watchlist = ["BTC/EUR", "ETH/EUR"];
        var open = new OrderRequest("bm-open", "BTC/EUR", OrderSide.Buy, 1m, 100m, OrderPurpose.Entry, "ingresso");
        f.Repo.Orders.Upsert(new OrderRecord(open, f.Ex.ExchangeId, true, OrderState.Open, null, 0m, null, null, T0, T0));
        await f.Ex.PlaceLimitOrderAsync(open, default); f.Ex.Placed.Clear();
        f.Quote("BTC/EUR", 100m); f.Quote("ETH/EUR", 50m);
        await f.NewBot(_ => S((s, p) => s.Instrument.Symbol == "ETH/EUR" ? new Signal(SignalAction.Buy, s.Instrument.Symbol, 0m, 200m, OrderPurpose.Pac, "pac") : None(s))).RunCycleAsync(default);   // 200 € on ETH
        var buy = Assert.Single(f.Ex.Placed);
        Assert.Equal("ETH/EUR", buy.Symbol);
        Assert.True(buy.Quantity * buy.LimitPrice <= 50m, $"{buy.Quantity} × {buy.LimitPrice}");
        Assert.True(buy.Quantity * buy.LimitPrice > 49m);
    }

    // ---- F10: unfilled exits are re-priced or cancelled ----

    [Fact] public async Task UnfilledStopExit_BidBelowItsLimit_CancelledAndReplacedAtTheNewBid()
    {
        using var f = new EngineFixture(T0);
        f.SeedPosition(Held());                                                                           // stop 91
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        f.Quote("BTC/EUR", 90m); await bot.RunCycleAsync(default);
        var first = Assert.Single(f.Ex.Placed);
        Assert.Equal((OrderPurpose.StopExit, 89.46m), (first.Purpose, first.LimitPrice));               // 89,90 × 0,995 rounded up
        f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Quote("BTC/EUR", 85m); await bot.RunCycleAsync(default);
        Assert.Contains(first.ClientOrderId, f.Ex.Cancelled);
        var again = f.Ex.Placed[^1];
        Assert.Equal((OrderPurpose.StopExit, 84.48m, 1m), (again.Purpose, again.LimitPrice, again.Quantity));   // 84,90 × 0,995
        Assert.Equal(ClientOrderIds.For(f.Ex.ExchangeId, "BTC/EUR", OrderPurpose.StopExit, new DateOnly(2026, 12, 1), 1), again.ClientOrderId);
        f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Quote("BTC/EUR", 91.5m); await bot.RunCycleAsync(default); // bounced over the stop: the exit stays committed
        Assert.Equal((OrderPurpose.StopExit, 3), (f.Ex.Placed[^1].Purpose, f.Ex.Placed.Count));
    }
    [Fact] public async Task StaleTakeProfit_Cancelled_EmergencyStopCoversTheWholePositionAgain()
    {
        using var f = new EngineFixture(T0, live: true);
        f.Ex.Balances["BTC"] = 1m; f.SeedPosition(Held(118.5m));
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        f.Quote("BTC/EUR", 118.5m); await bot.RunCycleAsync(default);
        var tp = Assert.Single(f.Ex.Placed, o => o.Purpose == OrderPurpose.TakeProfit);
        Assert.Equal(0.66666667m, Assert.Single(f.Ex.Placed, o => o.Purpose == OrderPurpose.EmergencyStop).Quantity);
        f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Quote("BTC/EUR", 117m); await bot.RunCycleAsync(default);   // bid 116,90 < limit 117,81
        Assert.Contains(tp.ClientOrderId, f.Ex.Cancelled);
        Assert.Contains(f.Repo.Journal.Query(kind: "decision"), e => e.Message.Contains(tp.ClientOrderId) && e.Message.Contains("annullato"));
        Assert.Equal(1m, Assert.Single(f.Repo.Orders.GetOpen(isPaper: false), o => o.Request.Purpose == OrderPurpose.EmergencyStop).Request.Quantity);
    }

    // ---- F11: STOP keeps every real position covered ----

    [Fact] public async Task EntryFilledDuringStop_EmergencyStopPlacedOnTheNextStoppedCycle()
    {
        using var f = new EngineFixture(T0, live: true);
        var bot = f.NewBot(_ => S((s, p) => p is null ? Buy(s) : None(s)));
        f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        var entry = Assert.Single(f.Ex.Placed);
        f.Ex.Fill(entry.ClientOrderId);                                                                    // fills on the exchange as STOP is pressed
        await bot.StopAsync("ui", default);                                                              // the cancel finds it filled
        f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        Assert.Equal(entry.Quantity, f.Repo.Positions.Get("BTC/EUR", isPaper: false)!.Quantity);
        var es = Assert.Single(f.Ex.Placed, o => o.Purpose == OrderPurpose.EmergencyStop);
        Assert.Equal(entry.Quantity, es.Quantity);
        Assert.Equal(2, f.Ex.Placed.Count);                                                                // nothing else while stopped
    }

    // ---- F12: leaving REALE never orphans the live account ----

    [Fact] public async Task LiveEmergencyStopFill_WhileInPaper_Imported_RealeNotification()
    {
        using var f = new EngineFixture(T0, live: true);
        f.Ex.Balances["BTC"] = 1m; f.SeedPosition(Held());
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        var es = Assert.Single(f.Ex.Placed, o => o.Purpose == OrderPurpose.EmergencyStop);
        await bot.StopAsync("mode", default);
        f.State.Mode = BotMode.Paper; f.State.Save(f.Repo);                                              // "Torna alla SIMULAZIONE"
        var n = new ListNotifier(); var hub = new BotMercati.Engine.Notify.NotificationHub([n], f.Clock);
        hub.AttachJournal(f.Journal, () => f.State.Mode);
        f.Clock.Advance(TimeSpan.FromMinutes(5)); f.Ex.Fill(es.ClientOrderId, price: 81.5m);              // the crash hits the real stop
        f.Quote("BTC/EUR", 81m); await bot.RunCycleAsync(default);
        Assert.Null(f.Repo.Positions.Get("BTC/EUR", isPaper: false));
        Assert.Single(f.Repo.Tax.Realizations(MarketKind.Crypto, isPaper: false));
        await hub.FlushAsync(default);
        Assert.Contains(n.Texts, t => t.StartsWith("REALE: Eseguito: Vendita 1 BTC/EUR"));
    }
    [Fact] public async Task RemovedEmergencyStops_NotReplacedWhileStopped_BackAfterStart()
    {
        using var f = new EngineFixture(T0, live: true);
        f.Ex.Balances["BTC"] = 1m; f.SeedPosition(Held());
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        await bot.StopAsync("ui", default);
        Assert.Equal(1, await bot.RemoveEmergencyStopsAsync(default));
        f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        Assert.Single(f.Ex.Placed);                                                                       // the user removed them: not placed again
        bot.Start("ui");
        f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        Assert.Equal(2, f.Ex.Placed.Count(o => o.Purpose == OrderPurpose.EmergencyStop));
    }

    // ---- F14: a failing fill sync leaves the protective exits running ----

    [Fact] public async Task FillSyncFails_ProtectiveOnly_StopExitPlaced_NoEntry_JournaledOncePerStreak()
    {
        using var f = new EngineFixture(T0);
        f.Config.Crypto.Watchlist = ["BTC/EUR", "ETH/EUR"];
        f.SeedPosition(Held());                                                                            // stop 91
        var bot = f.NewBot(_ => S((s, p) => s.Instrument.Symbol == "ETH/EUR" && p is null && s.Now > T0 ? Buy(s) : None(s)));
        f.Quote("BTC/EUR", 100m); f.Quote("ETH/EUR", 50m); await bot.RunCycleAsync(default);           // reconciled; ETH evaluated: nothing
        f.Repo.Kv.Delete("eval:paper:ETH/EUR");                                                            // a new daily decision is due on ETH
        for (var i = 0; i < 2; i++)
        {
            f.Ex.FailNext(nameof(ICryptoExchange.GetFillsSinceAsync), new ExchangeException("BadSymbol: LUNA/EUR", transient: false));
            f.Clock.Advance(TimeSpan.FromMinutes(6)); f.Quote("BTC/EUR", 90m); f.Quote("ETH/EUR", 50m);
            await bot.RunCycleAsync(default);
        }
        Assert.NotEmpty(f.Ex.Placed);
        Assert.All(f.Ex.Placed, o => Assert.Equal(OrderPurpose.StopExit, o.Purpose));                       // re-priced each cycle (F10), never an entry
        Assert.Single(f.Repo.Journal.Query(kind: "alert"), e => e.Message.StartsWith("Sincronizzazione delle esecuzioni non riuscita: solo uscite protettive"));
        f.Clock.Advance(TimeSpan.FromMinutes(1)); f.Quote("BTC/EUR", 90m); f.Quote("ETH/EUR", 50m);
        await bot.RunCycleAsync(default);                                                                 // the sync is back: the postponed entry goes
        Assert.Single(f.Ex.Placed, o => o.Purpose == OrderPurpose.Entry);
    }

    // ---- F15: one strategy per asset owns the position ----

    [Fact] public async Task SwitchPacToTrend_PacPositionBelowSmaAndOverweight_NotSold_OneDecisionPerDay()
    {
        using var f = new EngineFixture(T0);                                                             // configured: trend
        f.Config.Crypto.BudgetEur = 500m;
        f.Ex.Candles["BTC/EUR"] = CrossingOn30Nov(Day(12, 1));
        f.SeedPosition(new PositionState("BTC/EUR", 10m, 100m, 100m, 0m, 0, "pac", true));               // 970 €: far above 10 % of 500 €
        var bot = f.NewBot(_ => new TrendAtrStrategy(new TrendAtrParams()));
        for (var i = 0; i < 2; i++) { f.Quote("BTC/EUR", 97m); await bot.RunCycleAsync(default); f.Clock.Advance(TimeSpan.FromSeconds(60)); }
        Assert.Empty(f.Ex.Placed);
        Assert.Single(f.Repo.Journal.Query(kind: "decision"), e => e.Message == "BTC/EUR: posizione della strategia pac, la strategia trend non la gestisce");
    }
    [Fact] public async Task SwitchTrendToPac_NoPacBuyIntoTheTrendPosition()
    {
        using var f = new EngineFixture(T0);
        f.Config.Crypto.Strategy = new StrategyConfig("pac", null, new PacParams(100m, 1), null);
        f.SeedPosition(new PositionState("BTC/EUR", 1m, 100m, 100m, 9m, 0, "trend", true));
        f.State = BotState.Load(f.Repo, f.Clock);
        f.Reconciler = new Reconciler(_ => f.Ex, f.Repo, f.Journal, f.State, () => f.Config, f.Clock);
        var bot = new CryptoBot(_ => f.Ex, f.Reconciler, f.Repo, f.Journal, f.Hub, f.State, () => f.Config, f.Clock);
        f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        Assert.Empty(f.Ex.Placed);
        f.Clock.Advance(TimeSpan.FromMinutes(6)); f.Quote("BTC/EUR", 90m); await bot.RunCycleAsync(default);    // the trend's own exits still apply
        Assert.Equal(OrderPurpose.StopExit, Assert.Single(f.Ex.Placed).Purpose);
    }

    // ---- F16: dust from base-asset fees is dropped ----

    [Fact] public async Task FeeInBaseBuy_ThenFullStopExit_ResidueRemoved_NewEntryAllowed()
    {
        using var f = new EngineFixture(T0);
        f.Ex.Rules["BTC/EUR"] = new MarketRules(2, 2, 0.01m, 5m);                                         // two amount decimals, like many coins
        var bot = f.NewBot(_ => S((s, p) => p is null ? Buy(s) : None(s)));
        var buy = new OrderRequest("bm-buy", "BTC/EUR", OrderSide.Buy, 1m, 100m, OrderPurpose.Entry, "ingresso");
        var exit = new OrderRequest("bm-exit", "BTC/EUR", OrderSide.Sell, 0.99m, 90m, OrderPurpose.StopExit, "stop iniziale");
        foreach (var r in new[] { buy, exit }) f.Repo.Orders.Upsert(new OrderRecord(r, f.Ex.ExchangeId, true, OrderState.Open, null, 0m, null, null, T0, T0));
        f.Repo.Kv.SetJson("order.meta:bm-buy", new OrderMeta("trend", 9m));
        f.Reconciler!.ApplyFill(new Fill("bm-buy", "BTC/EUR", OrderSide.Buy, 1m, 100m, 0.001m, "BTC", T0.AddMinutes(-10)));   // 0,999 held
        f.Reconciler.ApplyFill(new Fill("bm-exit", "BTC/EUR", OrderSide.Sell, 0.99m, 90m, 0.2m, "EUR", T0.AddMinutes(-5)));   // 0,009 left
        Assert.Equal(0.009m, f.Repo.Positions.Get("BTC/EUR", true)!.Quantity);
        f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        Assert.Contains(f.Repo.Journal.Query(kind: "decision"), e => e.Message == "Residuo trascurabile di 0,009 BTC/EUR rimosso dalla posizione del bot (sotto il minimo dell'exchange)");
        Assert.Equal(OrderPurpose.Entry, Assert.Single(f.Ex.Placed).Purpose);
        Assert.Null(f.Repo.Positions.Get("BTC/EUR", true));
    }

    // ---- F17: an "esito incerto" order is not marked cancelled while unknown trades of its side exist ----

    [Fact] public async Task UncertainOrderMissing_ExtTradeSameSideAfterIt_StaysPending_OneAlert()
    {
        using var f = new EngineFixture(T0, live: true);
        f.Repo.Orders.Upsert(new OrderRecord(new OrderRequest("lost-1", "BTC/EUR", OrderSide.Buy, 1m, 100m, OrderPurpose.Entry, "x"), f.Ex.ExchangeId, false,
            OrderState.Pending, null, 0m, null, "esito incerto: timeout", T0, T0));
        var foreign = new OrderRequest("ext-OX9", "BTC/EUR", OrderSide.Buy, 1m, 100m, OrderPurpose.Manual, "x");   // the exchange knows it by its own id only
        await f.Ex.PlaceLimitOrderAsync(foreign, default); f.Clock.Advance(TimeSpan.FromSeconds(5)); f.Ex.Fill(foreign.ClientOrderId);
        f.Clock.Advance(TimeSpan.FromMinutes(2));
        f.NewBot(_ => S((s, p) => None(s)));
        for (var i = 0; i < 2; i++) await f.Reconciler!.SyncAsync(default);
        Assert.Equal(OrderState.Pending, f.Repo.Orders.GetByClientId("lost-1")!.State);
        Assert.Single(f.Repo.Journal.Query(kind: "alert"), e => e.Message.Contains("lost-1"));
        Assert.Empty(f.Repo.Journal.Query(kind: "order"));
    }
    [Fact] public async Task UncertainOrderMissing_NoExtTrades_MarkedCancelled()
    {
        using var f = new EngineFixture(T0, live: true);
        f.Repo.Orders.Upsert(new OrderRecord(new OrderRequest("lost-2", "BTC/EUR", OrderSide.Buy, 1m, 100m, OrderPurpose.Entry, "x"), f.Ex.ExchangeId, false,
            OrderState.Pending, null, 0m, null, "esito incerto: timeout", T0, T0));
        f.Clock.Advance(TimeSpan.FromMinutes(2));
        f.NewBot(_ => S((s, p) => None(s)));
        await f.Reconciler!.SyncAsync(default);
        Assert.Equal(OrderState.Cancelled, f.Repo.Orders.GetByClientId("lost-2")!.State);
    }

    // ---- M6: STOP during the emergency-stop cancel of a sale ----

    [Fact] public async Task StopDuringTheSalesStopCancel_NoTakeProfit_EmergencyStopForTheWholePosition()
    {
        using var f = new EngineFixture(T0, live: true);
        f.Ex.Balances["BTC"] = 1m; f.SeedPosition(Held());
        var ex = new HookedExchange(f.Ex);
        var bot = BotOn(f, ex, (s, p) => None(s));
        f.Quote("BTC/EUR", 105m); await bot.RunCycleAsync(default);                                         // emergency stop for 1
        Task<int>? stop = null;
        ex.BeforeCancel = () => stop ??= bot.StopAsync("ui", default);
        f.Clock.Advance(TimeSpan.FromMinutes(6)); f.Quote("BTC/EUR", 118.5m); await bot.RunCycleAsync(default);   // +2R: the take-profit cancels the stop first
        await stop!;
        Assert.DoesNotContain(f.Ex.Placed, o => o.Purpose == OrderPurpose.TakeProfit);
        Assert.Equal(1m, Assert.Single(f.Repo.Orders.GetOpen(isPaper: false), o => o.Request.Purpose == OrderPurpose.EmergencyStop).Request.Quantity);
    }

    // ---- M7: the halt cancels every open buy and retries the unconfirmed ones ----

    [Fact] public async Task Halt_CancelsOpenBuys_UnconfirmedCancelRetriedNextCycle()
    {
        var t = new DateTimeOffset(2026, 12, 1, 23, 0, 0, TimeSpan.Zero);
        using var f = new EngineFixture(t);
        f.Config.Crypto.Watchlist = ["BTC/EUR", "ETH/EUR"];
        f.SeedPosition(new PositionState("BTC/EUR", 10m, 100m, 100m, 0m, 0, "manual", true));
        var pac = new OrderRequest("bm-pac", "ETH/EUR", OrderSide.Buy, 1m, 49m, OrderPurpose.Pac, "pac");
        f.Repo.Orders.Upsert(new OrderRecord(pac, f.Ex.ExchangeId, true, OrderState.Open, null, 0m, null, null, t, t));
        await f.Ex.PlaceLimitOrderAsync(pac, default);
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        f.Quote("BTC/EUR", 100m); f.Quote("ETH/EUR", 50m); await bot.RunCycleAsync(default);
        f.Ex.FailNext(nameof(ICryptoExchange.CancelOrderAsync), new ExchangeException("timeout", transient: true));
        f.Clock.Set(t.AddMinutes(70)); f.Quote("BTC/EUR", 60m); f.Quote("ETH/EUR", 50m); await bot.RunCycleAsync(default);   // −400 €: halt
        Assert.True(f.State.Halted);
        Assert.EndsWith("annullamenti non confermati: 1, ritentati a ogni ciclo.", Assert.Single(f.Repo.Journal.Query(kind: "halt")).Message);
        f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Quote("BTC/EUR", 60m); f.Quote("ETH/EUR", 50m); await bot.RunCycleAsync(default);
        Assert.Equal(OrderState.Cancelled, f.Repo.Orders.GetByClientId("bm-pac")!.State);
        Assert.Contains(f.Repo.Journal.Query(kind: "halt"), e => e.Message == "Blocco: annullato l'ordine bm-pac confermato in ritardo");
    }

    // ---- M8: halts suspended without a fresh price are said once a day ----

    [Fact] public async Task HaltCheckSkipped_PositionWithoutAFreshPrice_OneAlertPerDay()
    {
        using var f = new EngineFixture(T0);
        f.Config.Crypto.Watchlist = ["BTC/EUR"];
        f.SeedPosition(new PositionState("ETH/EUR", 1m, 50m, 50m, 0m, 0, "manual", true));
        f.Quote("BTC/EUR", 100m); f.Quote("ETH/EUR", 50m, at: T0.AddSeconds(-200));                          // ETH's last price is 200 s old
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        for (var i = 0; i < 2; i++) { await bot.RunCycleAsync(default); f.Clock.Advance(TimeSpan.FromSeconds(30)); f.Quote("BTC/EUR", 100m); }
        Assert.Single(f.Repo.Journal.Query(kind: "alert"), e => e.Message == "Limiti di perdita giornaliera e drawdown sospesi: manca un prezzo aggiornato per ETH/EUR");
    }

    // ---- M11: STOP never fails, and says when open orders could not be checked ----

    [Fact] public async Task StopSafely_RealeWithoutKeys_BotStopped_OrdersNotVerified()
    {
        using var f = new EngineFixture(T0, live: true);
        f.State = BotState.Load(f.Repo, f.Clock);
        f.Reconciler = new Reconciler(_ => throw new ExchangeException("Chiavi API non impostate", transient: false), f.Repo, f.Journal, f.State, () => f.Config, f.Clock);
        var bot = new CryptoBot(_ => throw new ExchangeException("Chiavi API non impostate", transient: false), f.Reconciler, f.Repo, f.Journal, f.Hub, f.State, () => f.Config, f.Clock);
        var cmds = new BotMercati.Engine.Notify.BotCommands(bot, f.Advisor(), f.Repo, f.State, f.Clock);
        Assert.Equal("STOP eseguito: bot fermato; ordini aperti non verificati: Chiavi API non impostate", await cmds.StopAsync(default));
        Assert.False(f.State.Running);
        Assert.Equal("STOP da telegram: bot fermato, ordini aperti non verificati (Chiavi API non impostate)", Assert.Single(f.Repo.Journal.Query(kind: "stop")).Message);
        var (n, error) = await bot.StopSafelyAsync("ui");
        Assert.Equal((0, "Chiavi API non impostate"), (n, error));
    }

    // ---- M2: a tighter risk weight gives a smaller entry, not a refusal ----

    [Fact] public async Task RiskWeight3Pct_StrategyWeight10Pct_EntryOfAbout3PctOfTheBudget()
    {
        using var f = new EngineFixture(T0);
        f.Config.Risk = f.Config.Risk with { MaxPositionWeight = 0.03m };                                  // 300 €, below the 500 € order cap
        var bot = f.NewBot(_ => S((s, p) => new Signal(SignalAction.Buy, s.Instrument.Symbol, 0m, 1_000m, OrderPurpose.Entry, "ingresso", s.Quote.Last - 9m)));
        f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        var o = Assert.Single(f.Ex.Placed);
        Assert.InRange(o.Quantity * o.LimitPrice, 297m, 300m);
    }

    // ---- F2: one fill = one transaction ----

    [Fact] public async Task ApplyFill_CrashBeforeThePositionWrite_PersistsNothing_NextSyncAppliesOnce()
    {
        using var f = new EngineFixture(T0);
        f.NewBot(_ => S((s, p) => None(s)));
        var buy = await PlaceRow(f, OrderPurpose.Entry, OrderSide.Buy, 1m, 100m, 0);
        f.Ex.Fill(buy.ClientOrderId); f.Clock.Advance(TimeSpan.FromMinutes(1));
        await f.Reconciler!.SyncAsync(default);
        var sell = await PlaceRow(f, OrderPurpose.Rebalance, OrderSide.Sell, 0.5m, 150m, 1);
        f.Ex.Fill(sell.ClientOrderId); f.Clock.Advance(TimeSpan.FromMinutes(1));

        using (f.FailWrites("positions"))
            await Assert.ThrowsAnyAsync<SqliteException>(() => f.Reconciler.SyncAsync(default));
        Assert.Single(f.Repo.Fills.Since(DateTimeOffset.MinValue, isPaper: true));                     // only the buy
        Assert.Empty(f.Repo.Tax.Realizations(MarketKind.Crypto, isPaper: true));
        var row = f.Repo.Orders.GetByClientId(sell.ClientOrderId)!;
        Assert.Equal((OrderState.Open, 0m), (row.State, row.FilledQuantity));
        Assert.Equal(1m, f.Repo.Positions.Get("BTC/EUR", true)!.Quantity);
        Assert.Single(f.Repo.Journal.Query(kind: "fill"));

        Assert.Equal(1, await f.Reconciler.SyncAsync(default));
        Assert.Equal(0, await f.Reconciler.SyncAsync(default));
        Assert.Single(f.Repo.Tax.Realizations(MarketKind.Crypto, isPaper: true));
        Assert.Equal(0.5m, f.Repo.Positions.Get("BTC/EUR", true)!.Quantity);
        Assert.Equal(OrderState.Filled, f.Repo.Orders.GetByClientId(sell.ClientOrderId)!.State);
        Assert.Equal(2, f.Repo.Journal.Query(kind: "fill").Count);
    }

    // ---- F1: assigned holdings are measured from the hand-over price ----

    /// <summary>Daily candles 1 Nov … 1 Dec at <paramref name="close"/> with high − low = <paramref name="range"/> (ATR = range).</summary>
    static List<Candle> Flat(decimal close, decimal range) => Enumerable.Range(0, 31)
        .Select(i => new Candle(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero).AddDays(i), close, close + range / 2, close - range / 2, close, 1m)).ToList();

    static EngineFixture Assigned(decimal unitCost, decimal last, decimal range = 2_000m)
    {
        var f = new EngineFixture(T0, live: true);
        f.Config.Crypto.AssignedHoldings = [new AssignedHolding("BTC", 1m, unitCost)];
        f.Ex.Balances["BTC"] = 1m;
        f.Ex.Candles["BTC/EUR"] = Flat(last, range);
        f.SeedPosition(new PositionState("BTC/EUR", 1m, unitCost, unitCost, 0m, 0, "trend", true));   // as PlanHoldingChanges creates it
        f.Quote("BTC/EUR", last);
        return f;
    }

    [Fact] public async Task AssignedHolding_CostAboveTheMarket_NoStopExit_EmergencyStopFromTheHandOverPrice()
    {
        using var f = Assigned(unitCost: 90_000m, last: 60_000m);
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        for (var i = 0; i < 3; i++) { await bot.RunCycleAsync(default); f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Quote("BTC/EUR", 60_000m); }
        Assert.DoesNotContain(f.Ex.Placed, o => o.Purpose == OrderPurpose.StopExit);
        Assert.Equal(48_000m, Assert.Single(f.Ex.Placed, o => o.Purpose == OrderPurpose.EmergencyStop).StopPrice);   // 60 000 − 2 × 6 000
        var pos = f.Repo.Positions.Get("BTC/EUR", isPaper: false)!;
        Assert.Equal((6_000m, (decimal?)60_000m, 60_000m, 90_000m), (pos.InitialStopDistance, pos.ExitReference, pos.HighestPriceSinceEntry, pos.AverageEntryPrice));
    }
    [Fact] public async Task AssignedHolding_CostZero_TakeProfitOnlyFromTheHandOverPricePlus2R()
    {
        using var f = Assigned(unitCost: 0m, last: 60_000m);
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        foreach (var last in new[] { 60_000m, 66_000m, 71_900m })
        { f.Quote("BTC/EUR", last); await bot.RunCycleAsync(default); f.Clock.Advance(TimeSpan.FromHours(1)); }
        Assert.DoesNotContain(f.Ex.Placed, o => o.Purpose == OrderPurpose.TakeProfit);
        f.Quote("BTC/EUR", 72_000m); await bot.RunCycleAsync(default);                                // 60 000 + 2 × 6 000
        Assert.Single(f.Ex.Placed, o => o.Purpose == OrderPurpose.TakeProfit);
    }
    [Fact] public async Task AssignedHolding_TwentyTimesTheBudget_NoWeightTrim_OnePercentMoveDoesNotHalt()
    {
        using var f = Assigned(unitCost: 150_000m, last: 200_000m);
        f.Config.Crypto.BudgetEur = 10_000m;
        var bot = f.NewBot(_ => new TrendAtrStrategy(new TrendAtrParams()));
        await bot.RunCycleAsync(default);
        f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Quote("BTC/EUR", 198_000m);                       // −2 000 €: 20 % of the budget, 1 % of the holding
        await bot.RunCycleAsync(default);
        Assert.False(f.State.Halted);
        Assert.Empty(f.Repo.Journal.Query(kind: "halt"));
        Assert.DoesNotContain(f.Ex.Placed, o => o.Side == OrderSide.Sell && o.Purpose != OrderPurpose.EmergencyStop);
        Assert.DoesNotContain(f.Repo.Journal.Query(kind: "decision"), e => e.Message.Contains("taglio al peso massimo"));
    }
    [Fact] public async Task AssignedHolding_RebalanceSellNeverSellsAssignedCoins()
    {
        using var f = Assigned(unitCost: 50_000m, last: 60_000m);
        var bot = f.NewBot(_ => S((s, p) => p is null ? None(s) : new Signal(SignalAction.Sell, s.Instrument.Symbol, 0.5m, 0m, OrderPurpose.Rebalance, "ribilanciamento")));
        await bot.RunCycleAsync(default);
        Assert.DoesNotContain(f.Ex.Placed, o => o.Purpose == OrderPurpose.Rebalance);
    }
    [Fact] public async Task BotBoughtTrendPosition_NoExitReference_SameStopsAsBefore()
    {
        using var f = new EngineFixture(T0, live: true);
        f.Ex.Balances["BTC"] = 1m;
        f.SeedPosition(new PositionState("BTC/EUR", 1m, 100m, 100m, 9m, 0, "trend", true));
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        f.Quote("BTC/EUR", 105m); await bot.RunCycleAsync(default);
        f.Clock.Advance(TimeSpan.FromMinutes(6)); f.Quote("BTC/EUR", 95.9m); await bot.RunCycleAsync(default);    // stop 105 − 9 = 96
        Assert.Null(f.Repo.Positions.Get("BTC/EUR", isPaper: false)!.ExitReference);
        Assert.Equal(87m, Assert.Single(f.Ex.Placed, o => o.Purpose == OrderPurpose.EmergencyStop).StopPrice);
        Assert.Equal(OrderPurpose.StopExit, Assert.Single(f.Ex.Placed, o => o.Purpose == OrderPurpose.StopExit).Purpose);
    }

    // ---- F3: the trade id is part of the fill key ----

    [Fact] public async Task TwoEqualTradesOfOneOrder_SameMillisecond_BothApplied()
    {
        using var f = new EngineFixture(T0);
        f.NewBot(_ => S((s, p) => None(s)));
        var buy = await PlaceRow(f, OrderPurpose.Entry, OrderSide.Buy, 2m, 100m, 0);
        f.Ex.Fill(buy.ClientOrderId, quantity: 1m); f.Ex.Fill(buy.ClientOrderId, quantity: 1m);       // two resting makers, same size, price and time
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(2, await f.Reconciler!.SyncAsync(default));
        Assert.Equal(2m, f.Repo.Positions.Get("BTC/EUR", true)!.Quantity);
        Assert.Equal((OrderState.Filled, 2m), (f.Repo.Orders.GetByClientId(buy.ClientOrderId)!.State, f.Repo.Orders.GetByClientId(buy.ClientOrderId)!.FilledQuantity));
    }
    [Fact] public void LegacyKeyFill_FetchedAgainWithATradeId_NotAppliedAgain()
    {
        using var f = new EngineFixture(T0);
        var req = new OrderRequest("bm-legacy", "BTC/EUR", OrderSide.Buy, 1m, 100m, OrderPurpose.Entry, "x");
        f.Repo.Orders.Upsert(new OrderRecord(req, f.Ex.ExchangeId, true, OrderState.Open, null, 0m, null, null, T0, T0));
        f.NewBot(_ => S((s, p) => None(s)));
        var legacy = new Fill("bm-legacy", "BTC/EUR", OrderSide.Buy, 1m, 100m, 0m, "EUR", T0);       // stored before the upgrade: no trade id
        f.Reconciler!.ApplyFill(legacy);
        Assert.True(f.Repo.Fills.Exists(legacy with { TradeId = "T-9" }, isPaper: true));
        Assert.False(f.Repo.Fills.Add(legacy with { TradeId = "T-9" }, isPaper: true));
        f.Reconciler.ApplyFill(legacy with { TradeId = "T-9" });
        Assert.Equal(1m, f.Repo.Positions.Get("BTC/EUR", true)!.Quantity);
        Assert.Single(f.Repo.Fills.Since(DateTimeOffset.MinValue, isPaper: true));
    }

    // ---- final review residual R1: coins assigned to a bot-bought position keep its exit anchor ----

    [Theory]
    [InlineData(90_000)]
    [InlineData(0)]
    public async Task BotBoughtTrendPosition_PlusAssignedHolding_NoStopExitNoTakeProfit(int unitCost)
    {
        using var f = new EngineFixture(T0, live: true);
        f.Ex.Candles["BTC/EUR"] = Flat(60_000m, 6_000m);
        f.SeedPosition(new PositionState("BTC/EUR", 0.01m, 60_000m, 60_000m, 6_000m, 0, "trend", true));      // bought by the bot at 60 000
        var holdings = new List<AssignedHolding> { new("BTC", 1m, unitCost) };
        foreach (var c in BotMercati.Engine.Api.EndpointsCrypto.PlanHoldingChanges(f.Repo, [], holdings, "trend")) BotMercati.Engine.Api.EndpointsCrypto.Apply(f.Repo, c);
        f.Config.Crypto.AssignedHoldings = holdings;
        f.Ex.Balances["BTC"] = 1.01m;
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        for (var i = 0; i < 3; i++) { f.Quote("BTC/EUR", 60_000m); await bot.RunCycleAsync(default); f.Clock.Advance(TimeSpan.FromSeconds(60)); }
        Assert.DoesNotContain(f.Ex.Placed, o => o.Purpose is OrderPurpose.StopExit or OrderPurpose.TakeProfit);
        var pos = f.Repo.Positions.Get("BTC/EUR", isPaper: false)!;
        Assert.Equal((1.01m, (decimal?)60_000m), (pos.Quantity, pos.ExitReference));                          // the pre-blend anchor
    }

    // ---- final review residual 2: an assigned-only holding increased before its first stop is still anchored at Last ----

    [Theory]
    [InlineData(0)]
    [InlineData(90_000)]
    public async Task AssignedOnlyHolding_IncreasedBeforeItsFirstStop_AnchoredAtLast_NoExits_HaltBaseAtHandOver(int unitCost)
    {
        using var f = new EngineFixture(T0, live: true);
        f.Ex.Candles["BTC/EUR"] = Flat(60_000m, 2_000m);
        List<AssignedHolding> before = [];
        foreach (var qty in new[] { 0.5m, 1m })                                                                 // saved, then corrected to 1 BTC
        {
            var after = new List<AssignedHolding> { new("BTC", qty, unitCost) };
            foreach (var c in BotMercati.Engine.Api.EndpointsCrypto.PlanHoldingChanges(f.Repo, before, after, "trend")) BotMercati.Engine.Api.EndpointsCrypto.Apply(f.Repo, c);
            before = after;
        }
        f.Config.Crypto.AssignedHoldings = before;
        f.Ex.Balances["BTC"] = 1m;
        Assert.Null(f.Repo.Positions.Get("BTC/EUR", isPaper: false)!.ExitReference);
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        f.Quote("BTC/EUR", 60_000m); await bot.RunCycleAsync(default);                                        // first REALE cycle: GiveStop
        f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Quote("BTC/EUR", 59_400m); await bot.RunCycleAsync(default);   // −600 €: 6 % of the budget, 1 % of the holding
        Assert.DoesNotContain(f.Ex.Placed, o => o.Purpose is OrderPurpose.StopExit or OrderPurpose.TakeProfit);
        Assert.Equal(60_000m, f.Repo.Positions.Get("BTC/EUR", isPaper: false)!.ExitReference);
        Assert.False(f.State.Halted);
        Assert.Empty(f.Repo.Journal.Query(kind: "halt"));
    }
}

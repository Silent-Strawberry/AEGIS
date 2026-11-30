using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using BotMercati.Tests.Core;

namespace BotMercati.Tests.Engine;

public class CryptoBotTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);                 // Tue 10:00 Rome
    static Signal Buy(MarketSnapshot s) => new(SignalAction.Buy, s.Instrument.Symbol, 0m, 200m, OrderPurpose.Entry, "ingresso", s.Quote.Last - 9m);
    static Signal None(MarketSnapshot s) => new(SignalAction.None, s.Instrument.Symbol, 0m, 0m, OrderPurpose.Entry, "nessun segnale");
    static Signal TakeThird(MarketSnapshot s) => new(SignalAction.Sell, s.Instrument.Symbol, 1m / 3m, 0m, OrderPurpose.TakeProfit, "presa di profitto a +2R");
    static ScriptedStrategy S(Func<MarketSnapshot, PositionState?, Signal> f) => new(f);

    [Fact] public void ClientOrderIds_DeterministicAndDistinct()
    {
        var d = new DateOnly(2026, 12, 1); var a = ClientOrderIds.For("bitvavo", "BTC/EUR", OrderPurpose.Entry, d, 0);
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", a);          // deterministic UUID (spec 18.1)
        Assert.Equal(a, ClientOrderIds.For("bitvavo", "BTC/EUR", OrderPurpose.Entry, d, 0));
        Assert.NotEqual(a, ClientOrderIds.For("kraken", "BTC/EUR", OrderPurpose.Entry, d, 0));
        Assert.NotEqual(a, ClientOrderIds.For("bitvavo", "BTC/EUR", OrderPurpose.Entry, d, 1));
        Assert.NotEqual(a, ClientOrderIds.For("bitvavo", "BTC/EUR", OrderPurpose.TakeProfit, d, 0));
        Assert.NotEqual(a, ClientOrderIds.For("bitvavo", "BTC/EUR", OrderPurpose.Entry, d.AddDays(1), 0));
    }
    [Fact] public async Task Restart_ReconcilesFillsBeforeNewOrders()
    {
        using var f = new EngineFixture(T0);
        f.Quote("BTC/EUR", 100m);
        await f.NewBot(_ => S((s, p) => p is null ? Buy(s) : None(s))).RunCycleAsync(default);
        var entry = Assert.Single(f.Ex.Placed);
        // engine down: the exchange fills the entry; a locally open order disappears from the exchange
        f.Clock.Set(T0.AddMinutes(5)); f.Ex.Fill(entry.ClientOrderId, price: 100.1m);
        f.Repo.Orders.Upsert(new OrderRecord(new OrderRequest("bm-ghost", "BTC/EUR", OrderSide.Buy, 1m, 90m, OrderPurpose.Entry, "x"), f.Ex.ExchangeId, true, OrderState.Open, "x-1", 0m, null, null, T0, T0));
        f.Clock.Set(T0.AddDays(1)); f.Quote("BTC/EUR", 101m);                                        // 1 Dec candle complete → strategy runs again
        await f.NewBot(_ => S((s, p) => p is null ? Buy(s) : None(s))).RunCycleAsync(default);
        Assert.Single(f.Ex.Placed);                                                                 // no second entry: the fill was applied first
        var pos = Assert.Single(f.Repo.Positions.All(isPaper: true));
        Assert.Equal((entry.Quantity, 100.1m, 9m, "scripted"), (pos.Quantity, pos.AverageEntryPrice, pos.InitialStopDistance, pos.StrategyId));
        Assert.Equal(OrderState.Filled, f.Repo.Orders.GetByClientId(entry.ClientOrderId)!.State);
        Assert.Equal(OrderState.Cancelled, f.Repo.Orders.GetByClientId("bm-ghost")!.State);
        Assert.Single(f.Repo.Journal.Query(kind: "fill"));
    }
    [Fact] public async Task SameSignalTwice_DoesNotDuplicateOrder()
    {
        using var f = new EngineFixture(T0);
        f.SeedPosition(new PositionState("BTC/EUR", 1m, 100m, 118.5m, 9m, 0, "trend", true));       // +2R reached
        f.Quote("BTC/EUR", 118.5m);
        await f.NewBot(_ => S((s, p) => TakeThird(s))).RunCycleAsync(default);                      // daily decision
        f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Quote("BTC/EUR", 118.6m);
        await f.NewBot(_ => S((s, p) => TakeThird(s))).RunCycleAsync(default);                      // restart + live exit check
        var o = Assert.Single(f.Ex.Placed);
        Assert.Equal(ClientOrderIds.For(f.Ex.ExchangeId, "BTC/EUR", OrderPurpose.TakeProfit, new DateOnly(2026, 12, 1), 0), o.ClientOrderId);
        Assert.Equal((OrderSide.Sell, 0.33333333m, 117.81m), (o.Side, o.Quantity, o.LimitPrice));       // bid 118,40 × 0,995 rounded up
    }
    [Fact] public async Task StaleQuote_BlocksOrders_RaisesSingleAlert()
    {
        using var f = new EngineFixture(T0);
        f.Quote("BTC/EUR", 100m, at: T0.AddSeconds(-121));                                           // 09:57 Rome
        var bot = f.NewBot(_ => S((s, p) => Buy(s)));
        for (var i = 0; i < 3; i++) { await bot.RunCycleAsync(default); f.Clock.Advance(TimeSpan.FromSeconds(20)); }
        f.Ex.FailNext(nameof(ICryptoExchange.GetQuoteAsync), new ExchangeException("timeout", transient: true));
        await bot.RunCycleAsync(default);                                                             // no throw, same episode
        Assert.Empty(f.Ex.Placed);
        var alert = Assert.Single(f.Repo.Journal.Query(kind: "alert"));
        Assert.Contains("Dati non aggiornati per BTC/EUR", alert.Message); Assert.Contains("09:57", alert.Message);
        f.Quote("BTC/EUR", 100m);
        await bot.RunCycleAsync(default);
        Assert.Equal(OrderPurpose.Entry, Assert.Single(f.Ex.Placed).Purpose);                        // the postponed decision runs on fresh data
    }
    [Fact] public async Task Stop_CancelsEntriesKeepsEmergencyStops()
    {
        using var f = new EngineFixture(T0, live: true);
        f.Config.Crypto.Watchlist = ["BTC/EUR", "ETH/EUR"];
        f.SeedPosition(new PositionState("BTC/EUR", 1m, 100m, 100m, 9m, 0, "trend", true));
        f.Quote("BTC/EUR", 105m); f.Quote("ETH/EUR", 50m);
        var bot = f.NewBot(_ => S((s, p) => s.Instrument.Symbol == "ETH/EUR" ? Buy(s) : TakeThird(s)));
        await bot.RunCycleAsync(default);
        var tp = Assert.Single(f.Ex.Placed, o => o.Purpose == OrderPurpose.TakeProfit);
        var entry = Assert.Single(f.Ex.Placed, o => o.Purpose == OrderPurpose.Entry);
        var es = Assert.Single(f.Ex.Placed, o => o.Purpose == OrderPurpose.EmergencyStop);
        // stop 105 − 2 × 9; limit 87 × 0,995 rounded up; quantity = position − open take-profit
        Assert.Equal(((decimal?)87m, 86.57m, 0.66666667m), (es.StopPrice, es.LimitPrice, es.Quantity));
        Assert.Equal(2, await bot.StopAsync("ui", default));
        Assert.Equal(new[] { entry.ClientOrderId, tp.ClientOrderId }.Order(), f.Ex.Cancelled.Order());
        Assert.Equal((OrderState.Open, OrderState.Cancelled), (f.Repo.Orders.GetByClientId(es.ClientOrderId)!.State, f.Repo.Orders.GetByClientId(tp.ClientOrderId)!.State));
        Assert.False(BotState.Load(f.Repo, f.Clock).Running);
        Assert.Contains("ui", Assert.Single(f.Repo.Journal.Query(kind: "stop")).Message);
        f.Clock.Advance(TimeSpan.FromSeconds(60)); await bot.RunCycleAsync(default);
        Assert.Equal(3, f.Ex.Placed.Count);                                                           // stopped: nothing new
        Assert.Equal(1, await bot.RemoveEmergencyStopsAsync(default));
        Assert.Contains(es.ClientOrderId, f.Ex.Cancelled);
    }
    [Fact] public async Task DailyLoss_HaltsPersists_StopExitStillPlaced_EntryRefused()
    {
        var t = new DateTimeOffset(2026, 12, 1, 23, 0, 0, TimeSpan.Zero);                             // 00:00 Rome, 2 Dec
        using var f = new EngineFixture(t);
        f.Config.Crypto.Watchlist = ["BTC/EUR", "ETH/EUR"];
        f.SeedPosition(new PositionState("BTC/EUR", 10m, 100m, 100m, 9m, 0, "trend", true));
        f.Quote("BTC/EUR", 100m); f.Quote("ETH/EUR", 50m);
        var ethCalls = 0;
        var bot = f.NewBot(_ => S((s, p) => s.Instrument.Symbol == "ETH/EUR" && ++ethCalls == 2 ? Buy(s) : None(s)));
        await bot.RunCycleAsync(default);                                                             // day-start equity 10 000 + 1 000
        f.Clock.Set(t.AddMinutes(70)); f.Quote("BTC/EUR", 66m); f.Quote("ETH/EUR", 50m);               // 1 Dec candle complete, same Rome day
        await bot.RunCycleAsync(default);                                                             // 10 660 ≤ 11 000 − 10 000 × 0,03 = 10 700
        Assert.True(f.State.Halted);
        Assert.Contains("perdita giornaliera", BotState.Load(f.Repo, f.Clock).HaltReason);
        var exit = Assert.Single(f.Ex.Placed);
        Assert.Equal((OrderPurpose.StopExit, OrderSide.Sell, 10m), (exit.Purpose, exit.Side, exit.Quantity));
        Assert.Contains(f.Repo.Journal.Query(kind: "decision"), e => e.Symbol == "ETH/EUR" && e.Message.Contains("bloccato"));
        await bot.RunCycleAsync(default);
        Assert.Single(f.Repo.Journal.Query(kind: "halt")); Assert.Single(f.Ex.Placed);
    }
    [Fact] public async Task ReviewAlerts_AtMinus20AndMinus35_OncePerLevel()
    {
        using var f = new EngineFixture(T0);
        f.SeedPosition(new PositionState("BTC/EUR", 1m, 100m, 100m, 0m, 0, "pac", true));             // PAC: no stops, exits only by rebalance or by hand
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        foreach (var last in new[] { 80m, 79m, 65m, 60m })
        { f.Quote("BTC/EUR", last); await bot.RunCycleAsync(default); f.Clock.Advance(TimeSpan.FromSeconds(60)); }
        var review = f.Repo.Journal.Query(kind: "alert").Select(a => a.Message).Where(m => m.StartsWith("Revisione obbligatoria")).ToList();
        Assert.Equal(2, review.Count); Assert.Contains(review, m => m.Contains("-20%")); Assert.Contains(review, m => m.Contains("-35%"));
        Assert.Empty(f.Ex.Placed);                                                                     // an alert, never an automatic sale
    }
    [Fact] public async Task BelowMinimum_SkippedWithReason_NotRetried()
    {
        using var f = new EngineFixture(T0);
        f.SeedPosition(new PositionState("BTC/EUR", 0.00012m, 100m, 120m, 9m, 0, "trend", true));    // +2R: a third is 0,00004 < 0,0001
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        for (var i = 0; i < 3; i++) { f.Quote("BTC/EUR", 120m); await bot.RunCycleAsync(default); f.Clock.Advance(TimeSpan.FromSeconds(60)); }
        Assert.Empty(f.Ex.Placed);
        Assert.Equal("BTC/EUR", Assert.Single(f.Repo.Journal.Query(kind: "decision"), e => e.Message.Contains("sotto il minimo")).Symbol);
    }

    // ---- rulings and carry-overs (rulings-task-17.md, task-17-carry.md) ----

    [Fact] public async Task InvalidQuote_NoProtectiveSell_KeepsEmergencyStop()                       // ruling C04 + P73
    {
        using var f = new EngineFixture(T0, live: true);
        f.Ex.Balances["BTC"] = 1m;
        f.SeedPosition(new PositionState("BTC/EUR", 1m, 100m, 100m, 9m, 0, "trend", true));
        f.Quote("BTC/EUR", 100m);
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        await bot.RunCycleAsync(default);
        var es = Assert.Single(f.Ex.Placed);
        Assert.Equal((OrderPurpose.EmergencyStop, (decimal?)82m), (es.Purpose, es.StopPrice));          // 100 − 2 × 9
        var alerts = f.Repo.Journal.Query(kind: "alert").Count; var decisions = f.Repo.Journal.Query(kind: "decision").Count;
        f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Ex.SetQuote("BTC/EUR", 0m, 80.1m, 80m);             // bid 0, and last 80 is under the stop 91
        await bot.RunCycleAsync(default);
        f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Ex.SetQuote("BTC/EUR", 80.2m, 79.8m, 80m);          // ask below bid: same episode
        await bot.RunCycleAsync(default);
        Assert.Single(f.Ex.Placed); Assert.Empty(f.Ex.Cancelled);
        Assert.Equal(OrderState.Open, f.Repo.Orders.GetByClientId(es.ClientOrderId)!.State);
        var newAlerts = f.Repo.Journal.Query(kind: "alert").Take(f.Repo.Journal.Query(kind: "alert").Count - alerts).ToList();
        Assert.Contains("Quotazione non valida per BTC/EUR", Assert.Single(newAlerts).Message);
        Assert.Equal(decisions + 1, f.Repo.Journal.Query(kind: "decision").Count);                      // P73: one decision per episode, no skip marker
        f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Quote("BTC/EUR", 100m);                           // valid again: the episode re-arms
        await bot.RunCycleAsync(default);
        f.Clock.Advance(TimeSpan.FromSeconds(60)); f.Ex.SetQuote("BTC/EUR", 0m, 100.1m, 100m);
        await bot.RunCycleAsync(default);
        Assert.Equal(alerts + 2, f.Repo.Journal.Query(kind: "alert").Count);
    }
    [Fact] public async Task CancelledOrOtherAccountIds_AreNeverReused()                               // rulings P07 + P33
    {
        using var f = new EngineFixture(T0);
        var day = new DateOnly(2026, 12, 1);
        string Id(int k) => ClientOrderIds.For(f.Ex.ExchangeId, "BTC/EUR", OrderPurpose.Entry, day, k);
        OrderRecord Row(int k, bool paper, OrderState state) =>
            new(new OrderRequest(Id(k), "BTC/EUR", OrderSide.Buy, 1m, 99m, OrderPurpose.Entry, "x"), f.Ex.ExchangeId, paper, state, null, 0m, null, null, T0, T0);
        f.Repo.Orders.Upsert(Row(0, paper: true, OrderState.Cancelled));                              // a cancelled id is never sent again
        f.Repo.Orders.Upsert(Row(1, paper: false, OrderState.Filled));                                // the live account's row: skipped, never overwritten
        f.Quote("BTC/EUR", 100m);
        await f.NewBot(_ => S((s, p) => Buy(s))).RunCycleAsync(default);
        Assert.Equal(Id(2), Assert.Single(f.Ex.Placed).ClientOrderId);
        Assert.Equal((false, OrderState.Filled), (f.Repo.Orders.GetByClientId(Id(1))!.IsPaper, f.Repo.Orders.GetByClientId(Id(1))!.State));
    }
    [Fact] public async Task EmergencyStop_KeptWhileStopMovesLessThan1Pct_ReplacedAfter()             // ruling P32
    {
        using var f = new EngineFixture(T0, live: true);
        f.Ex.Balances["BTC"] = 1m;
        f.SeedPosition(new PositionState("BTC/EUR", 1m, 100m, 100m, 9m, 0, "trend", true));
        var bot = f.NewBot(_ => S((s, p) => None(s)));
        foreach (var last in new[] { 105m, 105.5m, 110m })                                            // stop 87; 87,5 < 87 × 1,01 kept; 92 replaced
        { f.Quote("BTC/EUR", last); await bot.RunCycleAsync(default); f.Clock.Advance(TimeSpan.FromSeconds(60)); }
        Assert.Equal(new decimal?[] { 87m, 92m }, f.Ex.Placed.Select(o => o.StopPrice));
        Assert.Equal(ClientOrderIds.For(f.Ex.ExchangeId, "BTC/EUR", OrderPurpose.EmergencyStop, new DateOnly(2026, 12, 1), 1), f.Ex.Placed[1].ClientOrderId);
        Assert.Equal(new[] { f.Ex.Placed[0].ClientOrderId }, f.Ex.Cancelled);
        Assert.Equal(OrderState.Cancelled, f.Repo.Orders.GetByClientId(f.Ex.Placed[0].ClientOrderId)!.State);
    }
    [Fact] public async Task Sync_PagesThroughFills()                                                  // carry-over 4
    {
        using var f = new EngineFixture(T0);
        f.Ex.FillsPageSize = 2;
        for (var k = 0; k < 5; k++)
        {
            var req = new OrderRequest(ClientOrderIds.For(f.Ex.ExchangeId, "BTC/EUR", OrderPurpose.Pac, new DateOnly(2026, 12, 1), k), "BTC/EUR", OrderSide.Buy, 1m, 100m, OrderPurpose.Pac, "pac");
            f.Repo.Orders.Upsert(new OrderRecord(req, f.Ex.ExchangeId, true, OrderState.Open, null, 0m, null, null, T0, T0));
            await f.Ex.PlaceLimitOrderAsync(req, default);
            f.Clock.Advance(TimeSpan.FromSeconds(1)); f.Ex.Fill(req.ClientOrderId);
        }
        f.NewBot(_ => S((s, p) => None(s)));
        Assert.Equal(5, await f.Reconciler!.SyncAsync(default));
        var pos = Assert.Single(f.Repo.Positions.All(isPaper: true));
        Assert.Equal((5m, 100m, "pac"), (pos.Quantity, pos.AverageEntryPrice, pos.StrategyId));
        Assert.Equal(5, f.Repo.Journal.Query(kind: "fill").Count);
    }
    [Fact] public async Task SellFill_CostFromStoredBuys_TaxCountedOnce()                             // ruling P28
    {
        using var f = new EngineFixture(T0);
        var k = 0;
        async Task Order(OrderPurpose purpose, OrderSide side, decimal qty, decimal price)
        {
            var req = new OrderRequest(ClientOrderIds.For(f.Ex.ExchangeId, "BTC/EUR", purpose, new DateOnly(2026, 12, 1), k++), "BTC/EUR", side, qty, price, purpose, "test");
            f.Repo.Orders.Upsert(new OrderRecord(req, f.Ex.ExchangeId, true, OrderState.Open, null, 0m, null, null, f.Clock.UtcNow, f.Clock.UtcNow));
            await f.Ex.PlaceLimitOrderAsync(req, default); f.Ex.Fill(req.ClientOrderId);
            f.Clock.Advance(TimeSpan.FromMinutes(1));
            await f.Reconciler!.SyncAsync(default);
        }
        f.NewBot(_ => S((s, p) => None(s)));
        await Order(OrderPurpose.Entry, OrderSide.Buy, 1m, 100m);
        await Order(OrderPurpose.TakeProfit, OrderSide.Sell, 0.5m, 150m);
        var r = Assert.Single(f.Repo.Tax.Realizations(MarketKind.Crypto, isPaper: true));
        Assert.Equal((75m, 50m), (r.ProceedsEur, r.CostEur));
        Assert.Equal(8.25m, f.Reconciler!.LedgerFor(isPaper: true).TaxForYear(2026));                 // (75 − 50) × 0,33, counted once
        Assert.Contains("\"taxEur\":8.25", f.Repo.Journal.Query(kind: "fill")[0].DataJson);
        Assert.Empty(f.Repo.Journal.Query(kind: "alert"));
        Assert.Equal((0.5m, 1), (f.Repo.Positions.Get("BTC/EUR", true)!.Quantity, f.Repo.Positions.Get("BTC/EUR", true)!.TakeProfitStepsDone));
        await Order(OrderPurpose.Rebalance, OrderSide.Sell, 1m, 150m);                                 // 0,5 held: half the cost is undocumented
        Assert.Contains("costo non documentato = zero", Assert.Single(f.Repo.Journal.Query(kind: "alert")).Message);
        Assert.Equal(41.25m, f.Reconciler.LedgerFor(isPaper: true).TaxForYear(2026));                  // (25 + 150 − 50) × 0,33
        Assert.Empty(f.Repo.Positions.All(isPaper: true));
    }
    [Fact] public async Task Reconciler_PaperFillTimeRejection_IsADecisionNotACancel()                // carry-over 3, ruling P26
    {
        using var f = new EngineFixture(T0);
        var paper = new PaperExchangeAdapter(f.Ex, f.Repo.Kv, f.Clock, initialEur: 10_000m);
        var ids = new List<string>();
        for (var k = 0; k < 2; k++)                                                                     // 2 × 6 000 € with 10 000 €: both accepted, the second cannot pay at execution
        {
            var req = new OrderRequest(ClientOrderIds.For(paper.ExchangeId, "BTC/EUR", OrderPurpose.Entry, new DateOnly(2026, 12, 1), k), "BTC/EUR", OrderSide.Buy, 60m, 100m, OrderPurpose.Entry, "x");
            var ack = await paper.PlaceLimitOrderAsync(req, default);
            f.Repo.Orders.Upsert(new OrderRecord(req, paper.ExchangeId, true, ack.State, ack.ExchangeOrderId, 0m, null, null, T0, T0));
            ids.Add(req.ClientOrderId);
        }
        paper.OnQuote(new Quote("BTC/EUR", 99.9m, 100m, 100m, T0));
        f.Clock.Advance(TimeSpan.FromSeconds(61));
        var rec = new Reconciler(_ => paper, f.Repo, f.Journal, f.State, () => f.Config, f.Clock);
        Assert.Equal(1, await rec.SyncAsync(default));
        Assert.Equal((OrderState.Filled, OrderState.Rejected), (f.Repo.Orders.GetByClientId(ids[0])!.State, f.Repo.Orders.GetByClientId(ids[1])!.State));
        Assert.Contains(f.Repo.Journal.Query(kind: "decision"), e => e.Message.Contains("saldo insufficiente al momento dell'esecuzione"));
        Assert.DoesNotContain(f.Repo.Journal.Query(kind: "order"), e => e.Message.Contains("non più presente"));
    }
    [Fact] public async Task Reconciler_UnverifiableOrder_KeptUntouched_OneAlert()                    // ruling P26
    {
        using var f = new EngineFixture(T0);
        f.Repo.Orders.Upsert(new OrderRecord(new OrderRequest("lost-1", "BTC/EUR", OrderSide.Buy, 1m, 90m, OrderPurpose.Entry, "x"), f.Ex.ExchangeId, true,
            OrderState.Pending, null, 0m, null, "esito incerto: timeout", T0, T0));
        f.Clock.Advance(TimeSpan.FromMinutes(2));
        f.NewBot(_ => S((s, p) => None(s)));
        for (var i = 0; i < 2; i++)
        {
            f.Ex.FailNext(nameof(ICryptoExchange.FindOrderAsync), new ExchangeException("ordini chiusi non consultabili", transient: false));
            await f.Reconciler!.SyncAsync(default);
        }
        f.Ex.FailNext(nameof(ICryptoExchange.FindOrderAsync), new ExchangeException("timeout", transient: true));
        await f.Reconciler!.SyncAsync(default);
        var o = f.Repo.Orders.GetByClientId("lost-1")!;
        Assert.Equal((OrderState.Pending, "esito incerto: timeout"), (o.State, o.Error));
        Assert.Contains("ordini chiusi non consultabili", Assert.Single(f.Repo.Journal.Query(kind: "alert")).Message);
        Assert.Empty(f.Repo.Journal.Query(kind: "order"));
    }
    [Fact] public async Task AssignedTrendHolding_GetsAtrStop_ShortHistoryKeepsZeroOnceADay()          // ruling P30
    {
        using (var f = new EngineFixture(T0))
        {
            f.SeedPosition(new PositionState("BTC/EUR", 1m, 100m, 100m, 0m, 0, "trend", true));
            f.Quote("BTC/EUR", 100m);
            await f.NewBot(_ => S((s, p) => None(s))).RunCycleAsync(default);
            Assert.Equal(6m, f.Repo.Positions.Get("BTC/EUR", true)!.InitialStopDistance);               // 3 × ATR 2 (high 101, low 99)
        }
        using var g = new EngineFixture(T0);
        g.Ex.Candles["BTC/EUR"] = SyntheticCandles.FromCloses(Enumerable.Repeat(100m, 5), new DateTimeOffset(2026, 11, 26, 0, 0, 0, TimeSpan.Zero));
        g.SeedPosition(new PositionState("BTC/EUR", 1m, 100m, 100m, 0m, 0, "trend", true));
        var bot = g.NewBot(_ => S((s, p) => None(s)));
        for (var i = 0; i < 2; i++) { g.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default); g.Clock.Advance(TimeSpan.FromSeconds(60)); }
        Assert.Single(g.Repo.Journal.Query(kind: "decision"), e => e.Message == "dati insufficienti per lo stop di BTC/EUR");
        Assert.Equal(0m, g.Repo.Positions.Get("BTC/EUR", true)!.InitialStopDistance);
    }
}

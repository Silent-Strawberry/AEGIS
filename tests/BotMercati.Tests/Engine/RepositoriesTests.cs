using BotMercati.Core.Model;
using BotMercati.Core.Tax;
using BotMercati.Engine.Data;

namespace BotMercati.Tests.Engine;

public class RepositoriesTests : IDisposable
{
    static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    readonly TempDir _dir = new(); readonly Repositories _r;
    public RepositoriesTests() { var db = new Db(_dir.File("bm.db")); db.Migrate(); _r = new Repositories(db); }
    public void Dispose() => _dir.Dispose();

    [Fact] public void Orders_Fills_Positions()
    {
        var rec = new OrderRecord(new OrderRequest("bm-a", "BTC/EUR", OrderSide.Buy, 0.00012345m, 50_123.45m, OrderPurpose.Entry, "trend"),
            "kraken", false, OrderState.Open, "OX1", 0m, null, null, T0, T0);
        _r.Orders.Upsert(rec);
        Assert.Equal(rec, _r.Orders.GetByClientId("bm-a"));                                       // exact decimals
        Assert.Equal("bm-a", _r.Orders.GetByExchangeOrderId("OX1")!.Request.ClientOrderId);
        Assert.Equal((1, 0), (_r.Orders.GetOpen(isPaper: false).Count, _r.Orders.GetOpen(isPaper: true).Count));
        _r.Orders.Upsert(rec with { State = OrderState.Filled, FilledQuantity = 0.00012345m, CreatedAt = T0.AddDays(1), UpdatedAt = T0.AddMinutes(1) });
        Assert.Empty(_r.Orders.GetOpen(false));
        Assert.Equal(OrderState.Filled, Assert.Single(_r.Orders.GetClosed(false)).State);
        Assert.Equal(T0, _r.Orders.GetByClientId("bm-a")!.CreatedAt);                              // kept on update
        Assert.Equal((1, 0), (_r.Orders.CountCreatedSince(T0, false), _r.Orders.CountCreatedSince(T0.AddSeconds(1), false)));

        var f = new Fill("bm-a", "BTC/EUR", OrderSide.Buy, 0.0100m, 50_000m, 2m, "EUR", T0);
        Assert.True(_r.Fills.Add(f, isPaper: false));
        Assert.False(_r.Fills.Add(f with { Quantity = 0.01m }, false));                            // same fill, other scale
        Assert.Equal((true, false), (_r.Fills.Exists(f, false), _r.Fills.Exists(f, true)));
        Assert.Equal(f, Assert.Single(_r.Fills.Since(T0, false)));
        Assert.Equal(T0, _r.Fills.LatestTime(false)); Assert.Null(_r.Fills.LatestTime(true));

        var p = new PositionState("BTC/EUR", 0.01m, 50_000m, 52_000m, 1_500m, 1, "trend", true);
        _r.Positions.Upsert(p, isPaper: true); _r.Positions.Upsert(p with { Quantity = 0.02m }, isPaper: false);
        Assert.Equal(p, _r.Positions.Get("BTC/EUR", true));
        _r.Positions.DeleteAll(isPaper: true);
        Assert.Null(_r.Positions.Get("BTC/EUR", true));
        Assert.Equal(0.02m, Assert.Single(_r.Positions.All(false)).Quantity);
    }
    [Fact] public void Suggestions_KeyDedup_StateChangesOnlyFromExpected()
    {
        var s = new StockSuggestion(0, "sg-1", T0, "ENI.MI", OrderSide.Buy, 30m, 14.55m, 13.10m, T0.AddHours(8), OrderPurpose.Entry, "trend", 0m, 2.95m, T0.AddMinutes(-15));
        var id = _r.Suggestions.Add(s);
        Assert.Equal(id, _r.Suggestions.Add(s));
        Assert.Equal(id, _r.Suggestions.GetByKey("sg-1")!.Id);                                     // ruling P21
        Assert.Null(_r.Suggestions.GetByKey("nope"));
        Assert.True(_r.Suggestions.UpdateState(id, SuggestionState.Pending, SuggestionState.Executed, 14.50m, 30m, 2.95m, T0.AddHours(1)));
        Assert.False(_r.Suggestions.UpdateState(id, SuggestionState.Pending, SuggestionState.Ignored));   // Telegram and UI pressed together
        var got = _r.Suggestions.Get(id)!;
        Assert.Equal((SuggestionState.Executed, (decimal?)14.50m), (got.State, got.ExecutedPrice));
        Assert.Empty(_r.Suggestions.List(SuggestionState.Pending));
    }
    [Fact] public void Journal_SameTimestamp_NewestInsertFirst()                                   // ruling P20
    {
        _r.Journal.Add(new JournalEntry(0, T0, "restart", null, null, "first", null));
        _r.Journal.Add(new JournalEntry(0, T0, "restart", null, null, "second", null));
        Assert.Equal("second", _r.Journal.Query(kind: "restart")[0].Message);
    }
    [Fact] public void Journal_StockPositions_Candles_Fx_Kv_Backtests_Tax()
    {
        _r.Journal.Add(new JournalEntry(0, T0, "decision", MarketKind.Crypto, "BTC/EUR", "acquisto", "{\"rsi\":55}"));
        _r.Journal.Add(new JournalEntry(0, T0.AddMinutes(1), "alert", null, null, "dati vecchi", null));
        Assert.Equal("dati vecchi", _r.Journal.Query()[0].Message);                                 // newest first
        Assert.Equal("{\"rsi\":55}", Assert.Single(_r.Journal.Query(kind: "decision")).DataJson);
        var sp = new StockPositionRecord(0, "ENI.MI", "EUR", 100m, 14.2m, 1_420m, false, "csv", new DateOnly(2026, 3, 2), 14.2m, 0m, 0, "trend");
        var spId = _r.StockPositions.Upsert(sp);
        Assert.Equal(spId, _r.StockPositions.Upsert(sp with { Quantity = 150m }));                  // one row per symbol
        Assert.Equal(150m, _r.StockPositions.Get(spId)!.Quantity);
        var c = new Candle(new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero), 1m, 2m, 0.5m, 1.5m, 10m);
        _r.Candles.Upsert("kraken", "BTC/EUR", [c, c]);
        Assert.Equal(c, Assert.Single(_r.Candles.Get("kraken", "BTC/EUR", c.Time)));
        _r.Fx.Upsert([new FxRate(new DateOnly(2026, 11, 27), "USD", 1.05m)]);
        Assert.Equal(1.05m, _r.Fx.GetOnOrBefore("USD", new DateOnly(2026, 11, 29))!.UnitsPerEur);
        Assert.Null(_r.Fx.GetOnOrBefore("USD", new DateOnly(2026, 11, 26)));
        _r.Kv.SetJson("x", new[] { 1, 2 }); Assert.Equal(new[] { 1, 2 }, _r.Kv.GetJson<int[]>("x")); Assert.Null(_r.Kv.Get("nope"));
        var bt = _r.Backtests.Add(new BacktestRecord(0, T0, ["BTC/EUR"], "trend", "h1", double.NaN, -0.12, "{}"));
        Assert.True(double.IsNaN(_r.Backtests.Get(bt)!.Cagr)); Assert.True(_r.Backtests.AnyWithParamsHash("h1"));
        _r.Tax.AddRealization(MarketKind.Stock, false, new Realization("ENI.MI", TaxCategory.Financial, new DateOnly(2026, 3, 10), 2000m, 1000m, 0m));
        Assert.Equal((1, 0), (_r.Tax.Realizations(MarketKind.Stock, false).Count, _r.Tax.Realizations(MarketKind.Stock, true).Count));
        _r.Tax.ReplaceLosses(MarketKind.Crypto, [new CarriedLoss(Basket.Crypto, 2024, 300m)]);
        Assert.Equal(300m, Assert.Single(_r.Tax.Losses(MarketKind.Crypto)).RemainingEur);
    }
}

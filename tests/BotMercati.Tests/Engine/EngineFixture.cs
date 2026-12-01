using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Core.Tax;
using BotMercati.Core.Time;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using BotMercati.Engine.Market;
using BotMercati.Tests.Core;
using Microsoft.Data.Sqlite;

namespace BotMercati.Tests.Engine;

public sealed class EngineFixture : IDisposable
{
    public readonly TempDir Dir = new();
    public readonly FakeClock Clock; public readonly Repositories Repo; public readonly Journal Journal; public readonly MarketDataHub Hub; public readonly FakeExchange Ex;
    public readonly AppConfig Config = new();
    public readonly ScriptedStockData StockData = new();
    public readonly FixedFxRates Fx = new();
    public BotState State; public Reconciler? Reconciler;
    public readonly Db Db;
    public EngineFixture(DateTimeOffset start, bool live = false)
    {
        Clock = new FakeClock(start);
        var db = Db = new Db(Dir.File("bm.db")); db.Migrate();
        Repo = new Repositories(db); Journal = new Journal(Repo, Clock); Hub = new MarketDataHub(Clock); Journal.AttachMarketAlerts(Hub);
        Ex = new FakeExchange(Clock, isPaper: !live);
        Config.Crypto.BudgetEur = 10_000m; Config.Crypto.Watchlist = ["BTC/EUR"]; Config.Tax.CryptoRegime = TaxRegime.Dichiarativo;
        var month = SyntheticCandles.FromCloses(Enumerable.Repeat(100m, 31), new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero)); // 1 Nov … 1 Dec
        foreach (var s in new[] { "BTC/EUR", "ETH/EUR" }) { Ex.Candles[s] = month; Ex.Rules[s] = new MarketRules(8, 2, 0.0001m, 5m); }
        Config.Stocks.BudgetEur = 10_000m; Config.Stocks.Watchlist = ["ENI.MI"];
        StockData.SetDaily("ENI.MI", SyntheticCandles.FromCloses(Enumerable.Repeat(14m, 30), new DateTimeOffset(2026, 10, 31, 0, 0, 0, TimeSpan.Zero)));
        State = BotState.Load(Repo, Clock); State.Mode = live ? BotMode.Live : BotMode.Paper; State.Running = true; State.Save(Repo);
    }
    public void Quote(string symbol, decimal last, DateTimeOffset? at = null)          // bid/ask ± 0,10 at `at` (default now)
    { var now = Clock.UtcNow; Clock.Set(at ?? now); Ex.SetQuote(symbol, last - 0.1m, last + 0.1m, last); Clock.Set(now); }
    public void SeedPosition(PositionState p) => Repo.Positions.Upsert(p, State.IsPaper);
    public CryptoBot NewBot(Func<string, IStrategy> strategyFor)                       // each call = an engine restart on the same database
    {
        State = BotState.Load(Repo, Clock);
        Reconciler = new Reconciler(_ => Ex, Repo, Journal, State, () => Config, Clock);
        return new CryptoBot(_ => Ex, Reconciler, Repo, Journal, Hub, State, () => Config, Clock, strategyFor);
    }
    public StockAdvisor Advisor(Func<string, IStrategy>? s = null) => new(StockData, Fx, Hub, Repo, Journal, () => Config, Clock, s);
    public void StockQuote(string sym, decimal bid, decimal ask, decimal last) => Hub.UpdateQuote(MarketKind.Stock, sym, new Quote(sym, bid, ask, last, Clock.UtcNow), null);
    /// <summary>Fault hook (final review F2): every insert or update of <paramref name="table"/> fails until the returned handle is disposed.</summary>
    public IDisposable FailWrites(string table)
    {
        Exec($"CREATE TRIGGER fail_ins_{table} BEFORE INSERT ON {table} BEGIN SELECT RAISE(ABORT, 'guasto simulato'); END;" +
             $"CREATE TRIGGER fail_upd_{table} BEFORE UPDATE ON {table} BEGIN SELECT RAISE(ABORT, 'guasto simulato'); END;");
        return new Undo(() => Exec($"DROP TRIGGER fail_ins_{table}; DROP TRIGGER fail_upd_{table};"));
    }
    void Exec(string sql) { using var c = Db.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    sealed class Undo(Action a) : IDisposable { public void Dispose() => a(); }
    public void Dispose() { SqliteConnection.ClearAllPools(); Dir.Dispose(); }
}

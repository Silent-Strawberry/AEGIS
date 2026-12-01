using System.Globalization;
using System.Text.Json;
using BotMercati.Core.Model;
using BotMercati.Core.Tax;
using BotMercati.Engine.Config;
using Microsoft.Data.Sqlite;

namespace BotMercati.Engine.Data;

public sealed record OrderRecord(OrderRequest Request, string ExchangeId, bool IsPaper, OrderState State, string? ExchangeOrderId, decimal FilledQuantity,
    decimal? AveragePrice, string? Error, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record StockPositionRecord(long Id, string Symbol, string Currency, decimal Quantity, decimal AverageEntryPrice, decimal AverageCostEur, bool ManagedByBot,
    string Source, DateOnly OpenedOn, decimal HighestPriceSinceEntry, decimal InitialStopDistance, int TakeProfitStepsDone, string StrategyId,
    decimal? ExitReference = null, DateOnly? BelowSmaSoldOn = null)
{
    public PositionState ToPositionState() => new(Symbol, Quantity, AverageEntryPrice, HighestPriceSinceEntry, InitialStopDistance, TakeProfitStepsDone, StrategyId, ManagedByBot,
        ExitReference, BelowSmaSoldOn);
}

public sealed record JournalEntry(long Id, DateTimeOffset Time, string Kind, MarketKind? Market, string? Symbol, string Message, string? DataJson);

/// <summary>Final review F19: one purchase of a stock (or the opening lot of a holding); <c>CostEur</c> is the lot's total cost.</summary>
public sealed record StockLot(long Id, string Symbol, DateOnly Date, decimal Quantity, decimal CostEur, string Source, long? SuggestionId);

public enum SuggestionState { Pending, Executed, Ignored, Expired }

public sealed record StockSuggestion(long Id, string Key, DateTimeOffset CreatedAt, string Symbol, OrderSide Side, decimal Quantity, decimal LimitPrice, decimal? BrokerStopPrice,
    DateTimeOffset ValidUntil, OrderPurpose Purpose, string Reason, decimal TaxEstimateEur, decimal FeeEstimateEur, DateTimeOffset DataAsOf,
    SuggestionState State = SuggestionState.Pending, decimal? ExecutedPrice = null, decimal? ExecutedQuantity = null, decimal? ExecutedFeesEur = null, DateTimeOffset? ExecutedAt = null);

public sealed record FxRate(DateOnly Date, string Currency, decimal UnitsPerEur);

public sealed record BacktestRecord(long Id, DateTimeOffset CreatedAt, IReadOnlyList<string> Symbols, string StrategyKind, string ParamsHash, double Cagr, double MaxDrawdown, string ResultJson);

/// <summary>Parameter and reader helpers shared by the repositories (all SQL is parameterized).</summary>
static class Sql
{
    /// <summary>A command on the lease's connection, enlisted in its transaction (the ambient one inside <see cref="Db.InTransaction"/>).</summary>
    public static SqliteCommand Cmd(DbLease l, string sql, params (string Name, object? Value)[] p)
    {
        var cmd = l.Connection.CreateCommand();
        cmd.Transaction = l.Transaction;
        cmd.CommandText = sql;
        foreach (var (name, value) in p) cmd.Parameters.AddWithValue(name, Conv(value));
        return cmd;
    }

    public static int Run(Db db, string sql, params (string, object?)[] p)
    {
        using var c = db.Lease();
        using var cmd = Cmd(c, sql, p);
        return cmd.ExecuteNonQuery();
    }

    public static List<T> List<T>(Db db, Func<SqliteDataReader, T> map, string sql, params (string, object?)[] p)
    {
        using var c = db.Lease();
        using var cmd = Cmd(c, sql, p);
        using var r = cmd.ExecuteReader();
        var l = new List<T>();
        while (r.Read()) l.Add(map(r));
        return l;
    }

    public static T? One<T>(Db db, Func<SqliteDataReader, T> map, string sql, params (string, object?)[] p) where T : class
        => List(db, map, sql, p).FirstOrDefault();

    public static object Conv(object? v) => v switch
    {
        null => DBNull.Value,
        decimal d => d.ToString(CultureInfo.InvariantCulture),
        DateTimeOffset t => t.ToUnixTimeMilliseconds(),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        bool b => b ? 1 : 0,
        Enum e => e.ToString(),
        double d when double.IsNaN(d) => DBNull.Value,
        _ => v,
    };

    public static decimal Dec(SqliteDataReader r, int i) => decimal.Parse(r.GetString(i), NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture);
    public static decimal? DecN(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : Dec(r, i);
    public static DateTimeOffset Time(SqliteDataReader r, int i) => DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(i));
    public static DateTimeOffset? TimeN(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : Time(r, i);
    public static DateOnly Date(SqliteDataReader r, int i) => DateOnly.ParseExact(r.GetString(i), "yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static bool Bool(SqliteDataReader r, int i) => r.GetInt64(i) != 0;
    public static string? StrN(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    public static T Enm<T>(SqliteDataReader r, int i) where T : struct, Enum => Enum.Parse<T>(r.GetString(i));
    public static double Dbl(SqliteDataReader r, int i) => r.IsDBNull(i) ? double.NaN : r.GetDouble(i);
    public static DateOnly? DateN(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : Date(r, i);
    public static long LastRowId(DbLease c)
    {
        using var cmd = Cmd(c, "SELECT last_insert_rowid()");
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}

public sealed class OrderRepository
{
    readonly Db _db;
    public OrderRepository(Db db) => _db = db;

    const string Cols = "client_order_id, exchange_id, is_paper, exchange_order_id, symbol, side, quantity, limit_price, stop_price, purpose, reason, state, filled_quantity, average_price, error, created_ms, updated_ms";

    public void Upsert(OrderRecord o)
    {
        var q = o.Request;
        Sql.Run(_db, $"""
            INSERT INTO orders({Cols}) VALUES(@cid, @ex, @paper, @eoid, @sym, @side, @qty, @lim, @stop, @purpose, @reason, @state, @filled, @avg, @err, @created, @updated)
            ON CONFLICT(client_order_id) DO UPDATE SET
              exchange_id=excluded.exchange_id, is_paper=excluded.is_paper, exchange_order_id=excluded.exchange_order_id, symbol=excluded.symbol,
              side=excluded.side, quantity=excluded.quantity, limit_price=excluded.limit_price, stop_price=excluded.stop_price,
              purpose=excluded.purpose, reason=excluded.reason, state=excluded.state, filled_quantity=excluded.filled_quantity,
              average_price=excluded.average_price, error=excluded.error, updated_ms=excluded.updated_ms
            """,
            ("@cid", q.ClientOrderId), ("@ex", o.ExchangeId), ("@paper", o.IsPaper), ("@eoid", o.ExchangeOrderId), ("@sym", q.Symbol),
            ("@side", q.Side), ("@qty", q.Quantity), ("@lim", q.LimitPrice), ("@stop", q.StopPrice), ("@purpose", q.Purpose),
            ("@reason", q.Reason), ("@state", o.State), ("@filled", o.FilledQuantity), ("@avg", o.AveragePrice), ("@err", o.Error),
            ("@created", o.CreatedAt), ("@updated", o.UpdatedAt));
    }

    public OrderRecord? GetByClientId(string clientOrderId)
        => Sql.One(_db, Map, $"SELECT {Cols} FROM orders WHERE client_order_id = @id", ("@id", clientOrderId));

    public OrderRecord? GetByExchangeOrderId(string exchangeOrderId)
        => Sql.One(_db, Map, $"SELECT {Cols} FROM orders WHERE exchange_order_id = @id ORDER BY updated_ms DESC LIMIT 1", ("@id", exchangeOrderId));

    public IReadOnlyList<OrderRecord> GetOpen(bool isPaper)
        => Sql.List(_db, Map, $"SELECT {Cols} FROM orders WHERE is_paper = @paper AND state IN ('Pending','Open','PartiallyFilled') ORDER BY created_ms, client_order_id", ("@paper", isPaper));

    public IReadOnlyList<OrderRecord> GetClosed(bool isPaper, int limit = 200)
        => Sql.List(_db, Map, $"SELECT {Cols} FROM orders WHERE is_paper = @paper AND state NOT IN ('Pending','Open','PartiallyFilled') ORDER BY updated_ms DESC, client_order_id LIMIT @limit",
            ("@paper", isPaper), ("@limit", limit));

    /// <param name="nonProtectiveOnly">true: StopExit and EmergencyStop rows are not counted (they never use up MaxOrdersPerDay, Task 17 fix round 1).</param>
    public int CountCreatedSince(DateTimeOffset since, bool isPaper, bool nonProtectiveOnly = false)
    {
        using var c = _db.Lease();
        using var cmd = Sql.Cmd(c, "SELECT COUNT(*) FROM orders WHERE is_paper = @paper AND created_ms >= @since AND (@all = 1 OR purpose NOT IN (@stopExit, @emergency))",
            ("@paper", isPaper), ("@since", since), ("@all", !nonProtectiveOnly), ("@stopExit", OrderPurpose.StopExit), ("@emergency", OrderPurpose.EmergencyStop));
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    static OrderRecord Map(SqliteDataReader r) => new(
        new OrderRequest(r.GetString(0), r.GetString(4), Sql.Enm<OrderSide>(r, 5), Sql.Dec(r, 6), Sql.Dec(r, 7), Sql.Enm<OrderPurpose>(r, 9), r.GetString(10), Sql.DecN(r, 8)),
        r.GetString(1), Sql.Bool(r, 2), Sql.Enm<OrderState>(r, 11), Sql.StrN(r, 3), Sql.Dec(r, 12), Sql.DecN(r, 13), Sql.StrN(r, 14), Sql.Time(r, 15), Sql.Time(r, 16));
}

public sealed class FillRepository
{
    readonly Db _db;
    public FillRepository(Db db) => _db = db;

    /// <summary>The composite key every fill had before trade ids (and still has without one).</summary>
    static string LegacyKey(Fill f, bool isPaper) => string.Create(CultureInfo.InvariantCulture,
        $"{f.ClientOrderId}|{f.Time.ToUnixTimeMilliseconds()}|{f.Quantity:G29}|{f.Price:G29}|{(isPaper ? 1 : 0)}");

    /// <summary>Final review F3: <c>{clientOrderId}|t:{tradeId}|{paper}</c> when the trade id is known, otherwise the legacy key.</summary>
    static string Key(Fill f, bool isPaper) => string.IsNullOrEmpty(f.TradeId)
        ? LegacyKey(f, isPaper)
        : string.Create(CultureInfo.InvariantCulture, $"{f.ClientOrderId}|t:{f.TradeId}|{(isPaper ? 1 : 0)}");

    /// <summary>False when the fill is already stored, under its key or (stored before trade ids) under the legacy key.</summary>
    public bool Add(Fill f, bool isPaper)
    {
        using var c = _db.Lease();
        using var cmd = Sql.Cmd(c, """
            INSERT OR IGNORE INTO fills(fill_key, is_paper, client_order_id, symbol, side, quantity, price, fee, fee_currency, time_ms, trade_id)
            SELECT @key, @paper, @cid, @sym, @side, @qty, @price, @fee, @cur, @time, @trade
            WHERE NOT EXISTS (SELECT 1 FROM fills WHERE fill_key = @legacy)
            """,
            ("@key", Key(f, isPaper)), ("@legacy", LegacyKey(f, isPaper)), ("@paper", isPaper), ("@cid", f.ClientOrderId), ("@sym", f.Symbol), ("@side", f.Side),
            ("@qty", f.Quantity), ("@price", f.Price), ("@fee", f.Fee), ("@cur", f.FeeCurrency), ("@time", f.Time), ("@trade", f.TradeId));
        return cmd.ExecuteNonQuery() == 1;
    }

    public bool Exists(Fill f, bool isPaper)
    {
        using var c = _db.Lease();
        using var cmd = Sql.Cmd(c, "SELECT COUNT(*) FROM fills WHERE fill_key IN (@key, @legacy)", ("@key", Key(f, isPaper)), ("@legacy", LegacyKey(f, isPaper)));
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    public IReadOnlyList<Fill> Since(DateTimeOffset since, bool isPaper, string? symbol = null)
        => Sql.List(_db, r => new Fill(r.GetString(0), r.GetString(1), Sql.Enm<OrderSide>(r, 2), Sql.Dec(r, 3), Sql.Dec(r, 4), Sql.Dec(r, 5), r.GetString(6), Sql.Time(r, 7), Sql.StrN(r, 8)),
            """
            SELECT client_order_id, symbol, side, quantity, price, fee, fee_currency, time_ms, trade_id FROM fills
            WHERE is_paper = @paper AND time_ms >= @since AND (@sym IS NULL OR symbol = @sym) ORDER BY time_ms, id
            """, ("@paper", isPaper), ("@since", since), ("@sym", symbol));

    public DateTimeOffset? LatestTime(bool isPaper)
    {
        using var c = _db.Lease();
        using var cmd = Sql.Cmd(c, "SELECT MAX(time_ms) FROM fills WHERE is_paper = @paper", ("@paper", isPaper));
        var v = cmd.ExecuteScalar();
        return v is null or DBNull ? null : DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(v));
    }
}

public sealed class PositionRepository
{
    readonly Db _db;
    public PositionRepository(Db db) => _db = db;

    const string Cols = "symbol, quantity, average_entry_price, highest_price, initial_stop_distance, tp_steps, strategy_id, managed_by_bot, exit_reference, below_sma_sold_on";

    public PositionState? Get(string symbol, bool isPaper)
        => Sql.One(_db, Map, $"SELECT {Cols} FROM positions WHERE symbol = @sym AND is_paper = @paper", ("@sym", symbol), ("@paper", isPaper));

    public void Upsert(PositionState p, bool isPaper)
        => Sql.Run(_db, """
            INSERT INTO positions(symbol, is_paper, quantity, average_entry_price, highest_price, initial_stop_distance, tp_steps, strategy_id, managed_by_bot,
              exit_reference, below_sma_sold_on)
            VALUES(@sym, @paper, @qty, @avg, @high, @stop, @tp, @strat, @managed, @exitref, @belowsma)
            ON CONFLICT(symbol, is_paper) DO UPDATE SET quantity=excluded.quantity, average_entry_price=excluded.average_entry_price,
              highest_price=excluded.highest_price, initial_stop_distance=excluded.initial_stop_distance, tp_steps=excluded.tp_steps,
              strategy_id=excluded.strategy_id, managed_by_bot=excluded.managed_by_bot, exit_reference=excluded.exit_reference,
              below_sma_sold_on=excluded.below_sma_sold_on
            """,
            ("@sym", p.Symbol), ("@paper", isPaper), ("@qty", p.Quantity), ("@avg", p.AverageEntryPrice), ("@high", p.HighestPriceSinceEntry),
            ("@stop", p.InitialStopDistance), ("@tp", p.TakeProfitStepsDone), ("@strat", p.StrategyId), ("@managed", p.ManagedByBot),
            ("@exitref", p.ExitReference), ("@belowsma", p.BelowSmaSoldOn));

    public void Delete(string symbol, bool isPaper)
        => Sql.Run(_db, "DELETE FROM positions WHERE symbol = @sym AND is_paper = @paper", ("@sym", symbol), ("@paper", isPaper));

    public IReadOnlyList<PositionState> All(bool isPaper)
        => Sql.List(_db, Map, $"SELECT {Cols} FROM positions WHERE is_paper = @paper ORDER BY symbol", ("@paper", isPaper));

    public void DeleteAll(bool isPaper) => Sql.Run(_db, "DELETE FROM positions WHERE is_paper = @paper", ("@paper", isPaper));

    static PositionState Map(SqliteDataReader r) => new(r.GetString(0), Sql.Dec(r, 1), Sql.Dec(r, 2), Sql.Dec(r, 3), Sql.Dec(r, 4), r.GetInt32(5), r.GetString(6), Sql.Bool(r, 7),
        Sql.DecN(r, 8), Sql.DateN(r, 9));
}

public sealed class StockPositionRepository
{
    readonly Db _db;
    public StockPositionRepository(Db db) => _db = db;

    const string Cols = "id, symbol, currency, quantity, average_entry_price, average_cost_eur, managed_by_bot, source, opened_on, highest_price, initial_stop_distance, tp_steps, strategy_id, exit_reference, below_sma_sold_on";

    public IReadOnlyList<StockPositionRecord> All() => Sql.List(_db, Map, $"SELECT {Cols} FROM stock_positions ORDER BY symbol");
    public StockPositionRecord? Get(long id) => Sql.One(_db, Map, $"SELECT {Cols} FROM stock_positions WHERE id = @id", ("@id", id));
    public StockPositionRecord? GetBySymbol(string symbol) => Sql.One(_db, Map, $"SELECT {Cols} FROM stock_positions WHERE symbol = @sym", ("@sym", symbol));

    /// <summary>One row per symbol: matches on <c>Symbol</c> (the record's Id is ignored) and returns the row id.</summary>
    public long Upsert(StockPositionRecord p)
    {
        using var c = _db.Lease();
        using (var cmd = Sql.Cmd(c, """
            INSERT INTO stock_positions(symbol, currency, quantity, average_entry_price, average_cost_eur, managed_by_bot, source, opened_on,
              highest_price, initial_stop_distance, tp_steps, strategy_id, exit_reference, below_sma_sold_on)
            VALUES(@sym, @cur, @qty, @avg, @cost, @managed, @source, @opened, @high, @stop, @tp, @strat, @exitref, @belowsma)
            ON CONFLICT(symbol) DO UPDATE SET currency=excluded.currency, quantity=excluded.quantity, average_entry_price=excluded.average_entry_price,
              average_cost_eur=excluded.average_cost_eur, managed_by_bot=excluded.managed_by_bot, source=excluded.source, opened_on=excluded.opened_on,
              highest_price=excluded.highest_price, initial_stop_distance=excluded.initial_stop_distance, tp_steps=excluded.tp_steps,
              strategy_id=excluded.strategy_id, exit_reference=excluded.exit_reference, below_sma_sold_on=excluded.below_sma_sold_on
            """,
            ("@sym", p.Symbol), ("@cur", p.Currency), ("@qty", p.Quantity), ("@avg", p.AverageEntryPrice), ("@cost", p.AverageCostEur),
            ("@managed", p.ManagedByBot), ("@source", p.Source), ("@opened", p.OpenedOn), ("@high", p.HighestPriceSinceEntry),
            ("@stop", p.InitialStopDistance), ("@tp", p.TakeProfitStepsDone), ("@strat", p.StrategyId), ("@exitref", p.ExitReference),
            ("@belowsma", p.BelowSmaSoldOn)))
            cmd.ExecuteNonQuery();
        using var sel = Sql.Cmd(c, "SELECT id FROM stock_positions WHERE symbol = @sym", ("@sym", p.Symbol));
        return Convert.ToInt64(sel.ExecuteScalar());
    }

    public void Delete(long id) => Sql.Run(_db, "DELETE FROM stock_positions WHERE id = @id", ("@id", id));

    static StockPositionRecord Map(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2), Sql.Dec(r, 3), Sql.Dec(r, 4), Sql.Dec(r, 5), Sql.Bool(r, 6),
        r.GetString(7), Sql.Date(r, 8), Sql.Dec(r, 9), Sql.Dec(r, 10), r.GetInt32(11), r.GetString(12), Sql.DecN(r, 13), Sql.DateN(r, 14));
}

/// <summary>Final review F19: the purchase lots of each stock, replayed in (date, id) order (ruling P28).</summary>
public sealed class StockLotRepository
{
    readonly Db _db;
    public StockLotRepository(Db db) => _db = db;

    const string Cols = "id, symbol, date, quantity, cost_eur, source, suggestion_id";

    public IReadOnlyList<StockLot> ForSymbol(string symbol)
        => Sql.List(_db, Map, $"SELECT {Cols} FROM stock_lots WHERE symbol = @sym ORDER BY date, id", ("@sym", symbol));

    public long Add(StockLot l)
    {
        using var c = _db.Lease();
        using (var cmd = Sql.Cmd(c, "INSERT INTO stock_lots(symbol, date, quantity, cost_eur, source, suggestion_id) VALUES(@sym, @date, @qty, @cost, @src, @sid)",
            ("@sym", l.Symbol), ("@date", l.Date), ("@qty", l.Quantity), ("@cost", l.CostEur), ("@src", l.Source), ("@sid", l.SuggestionId)))
            cmd.ExecuteNonQuery();
        return Sql.LastRowId(c);
    }

    public void DeleteForSymbol(string symbol) => Sql.Run(_db, "DELETE FROM stock_lots WHERE symbol = @sym", ("@sym", symbol));

    /// <summary>The symbol's lots become <paramref name="lots"/> (inserted in order, so the (date, id) order is kept).</summary>
    public void ReplaceForSymbol(string symbol, IEnumerable<StockLot> lots) => _db.InTransaction(() =>
    {
        DeleteForSymbol(symbol);
        foreach (var l in lots.Where(l => l.Quantity > 0)) Add(l with { Symbol = symbol });
    });

    static StockLot Map(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), Sql.Date(r, 2), Sql.Dec(r, 3), Sql.Dec(r, 4), r.GetString(5), r.IsDBNull(6) ? null : r.GetInt64(6));
}

public sealed class JournalRepository
{
    readonly Db _db;
    public JournalRepository(Db db) => _db = db;

    public long Add(JournalEntry e)
    {
        using var c = _db.Lease();
        using (var cmd = Sql.Cmd(c, "INSERT INTO journal(time_ms, kind, market, symbol, message, data_json) VALUES(@time, @kind, @market, @sym, @msg, @data)",
            ("@time", e.Time), ("@kind", e.Kind), ("@market", e.Market), ("@sym", e.Symbol), ("@msg", e.Message), ("@data", e.DataJson)))
            cmd.ExecuteNonQuery();
        return Sql.LastRowId(c);
    }

    /// <summary>Newest first; entries with the same timestamp come back newest insert first (ruling P20).</summary>
    public IReadOnlyList<JournalEntry> Query(DateTimeOffset? from = null, DateTimeOffset? to = null, string? kind = null, int limit = 200)
        => Sql.List(_db, r => new JournalEntry(r.GetInt64(0), Sql.Time(r, 1), r.GetString(2), r.IsDBNull(3) ? null : Sql.Enm<MarketKind>(r, 3), Sql.StrN(r, 4), r.GetString(5), Sql.StrN(r, 6)),
            """
            SELECT id, time_ms, kind, market, symbol, message, data_json FROM journal
            WHERE (@from IS NULL OR time_ms >= @from) AND (@to IS NULL OR time_ms <= @to) AND (@kind IS NULL OR kind = @kind)
            ORDER BY time_ms DESC, id DESC LIMIT @limit
            """, ("@from", from), ("@to", to), ("@kind", kind), ("@limit", limit));
}

public sealed class SuggestionRepository
{
    readonly Db _db;
    public SuggestionRepository(Db db) => _db = db;

    const string Cols = "id, key, created_ms, symbol, side, quantity, limit_price, broker_stop_price, valid_until_ms, purpose, reason, tax_estimate_eur, fee_estimate_eur, data_as_of_ms, state, executed_price, executed_quantity, executed_fees_eur, executed_at_ms";

    /// <summary>INSERT OR IGNORE on the unique key; returns the id of the new or already existing row.</summary>
    public long Add(StockSuggestion s)
    {
        using var c = _db.Lease();
        using (var cmd = Sql.Cmd(c, """
            INSERT OR IGNORE INTO suggestions(key, created_ms, symbol, side, quantity, limit_price, broker_stop_price, valid_until_ms, purpose, reason,
              tax_estimate_eur, fee_estimate_eur, data_as_of_ms, state, executed_price, executed_quantity, executed_fees_eur, executed_at_ms)
            VALUES(@key, @created, @sym, @side, @qty, @lim, @stop, @valid, @purpose, @reason, @tax, @fee, @asof, @state, @xprice, @xqty, @xfees, @xat)
            """,
            ("@key", s.Key), ("@created", s.CreatedAt), ("@sym", s.Symbol), ("@side", s.Side), ("@qty", s.Quantity), ("@lim", s.LimitPrice),
            ("@stop", s.BrokerStopPrice), ("@valid", s.ValidUntil), ("@purpose", s.Purpose), ("@reason", s.Reason), ("@tax", s.TaxEstimateEur),
            ("@fee", s.FeeEstimateEur), ("@asof", s.DataAsOf), ("@state", s.State), ("@xprice", s.ExecutedPrice), ("@xqty", s.ExecutedQuantity),
            ("@xfees", s.ExecutedFeesEur), ("@xat", s.ExecutedAt)))
            cmd.ExecuteNonQuery();
        using var sel = Sql.Cmd(c, "SELECT id FROM suggestions WHERE key = @key", ("@key", s.Key));
        return Convert.ToInt64(sel.ExecuteScalar());
    }

    public StockSuggestion? Get(long id) => Sql.One(_db, Map, $"SELECT {Cols} FROM suggestions WHERE id = @id", ("@id", id));

    /// <summary>Lookup by the UNIQUE key; null when absent (ruling P21).</summary>
    public StockSuggestion? GetByKey(string key) => Sql.One(_db, Map, $"SELECT {Cols} FROM suggestions WHERE key = @key", ("@key", key));

    /// <summary>Newest first, for one symbol (case-insensitive).</summary>
    public IReadOnlyList<StockSuggestion> ListBySymbol(string symbol, int limit = 200)
        => Sql.List(_db, Map, $"SELECT {Cols} FROM suggestions WHERE symbol = @sym COLLATE NOCASE ORDER BY id DESC LIMIT @limit", ("@sym", symbol), ("@limit", limit));

    public IReadOnlyList<StockSuggestion> List(SuggestionState? state = null, int limit = 200)
        => Sql.List(_db, Map, $"SELECT {Cols} FROM suggestions WHERE (@state IS NULL OR state = @state) ORDER BY id DESC LIMIT @limit", ("@state", state), ("@limit", limit));

    /// <summary>Compare-and-set on the state; executed fields are written only when non-null. False when the state was not <paramref name="expected"/>.</summary>
    public bool UpdateState(long id, SuggestionState expected, SuggestionState next, decimal? executedPrice = null, decimal? executedQuantity = null,
        decimal? executedFeesEur = null, DateTimeOffset? executedAt = null)
        => Sql.Run(_db, """
            UPDATE suggestions SET state = @next,
              executed_price = COALESCE(@xprice, executed_price), executed_quantity = COALESCE(@xqty, executed_quantity),
              executed_fees_eur = COALESCE(@xfees, executed_fees_eur), executed_at_ms = COALESCE(@xat, executed_at_ms)
            WHERE id = @id AND state = @expected
            """,
            ("@next", next), ("@xprice", executedPrice), ("@xqty", executedQuantity), ("@xfees", executedFeesEur), ("@xat", executedAt),
            ("@id", id), ("@expected", expected)) == 1;

    static StockSuggestion Map(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), Sql.Time(r, 2), r.GetString(3), Sql.Enm<OrderSide>(r, 4), Sql.Dec(r, 5), Sql.Dec(r, 6),
        Sql.DecN(r, 7), Sql.Time(r, 8), Sql.Enm<OrderPurpose>(r, 9), r.GetString(10), Sql.Dec(r, 11), Sql.Dec(r, 12), Sql.Time(r, 13),
        Sql.Enm<SuggestionState>(r, 14), Sql.DecN(r, 15), Sql.DecN(r, 16), Sql.DecN(r, 17), Sql.TimeN(r, 18));
}

public sealed class CandleRepository
{
    readonly Db _db;
    public CandleRepository(Db db) => _db = db;

    public void Upsert(string source, string symbol, IEnumerable<Candle> candles) => _db.InTransaction(() =>
    {
        using var c = _db.Lease();
        foreach (var k in candles)
        {
            using var cmd = Sql.Cmd(c, """
                INSERT OR REPLACE INTO candles(source, symbol, time_ms, open, high, low, close, volume) VALUES(@src, @sym, @time, @o, @h, @l, @c, @v)
                """,
                ("@src", source), ("@sym", symbol), ("@time", k.Time), ("@o", k.Open), ("@h", k.High), ("@l", k.Low), ("@c", k.Close), ("@v", k.Volume));
            cmd.ExecuteNonQuery();
        }
    });

    public IReadOnlyList<Candle> Get(string source, string symbol, DateTimeOffset from, DateTimeOffset? to = null)
        => Sql.List(_db, r => new Candle(Sql.Time(r, 0), Sql.Dec(r, 1), Sql.Dec(r, 2), Sql.Dec(r, 3), Sql.Dec(r, 4), Sql.Dec(r, 5)),
            """
            SELECT time_ms, open, high, low, close, volume FROM candles
            WHERE source = @src AND symbol = @sym AND time_ms >= @from AND (@to IS NULL OR time_ms <= @to) ORDER BY time_ms
            """, ("@src", source), ("@sym", symbol), ("@from", from), ("@to", to));

    public DateTimeOffset? LastTime(string source, string symbol)
    {
        using var c = _db.Lease();
        using var cmd = Sql.Cmd(c, "SELECT MAX(time_ms) FROM candles WHERE source = @src AND symbol = @sym", ("@src", source), ("@sym", symbol));
        var v = cmd.ExecuteScalar();
        return v is null or DBNull ? null : DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(v));
    }
}

public sealed class FxRepository
{
    readonly Db _db;
    public FxRepository(Db db) => _db = db;

    public void Upsert(IEnumerable<FxRate> rates) => _db.InTransaction(() =>
    {
        using var c = _db.Lease();
        foreach (var f in rates)
        {
            using var cmd = Sql.Cmd(c, "INSERT OR REPLACE INTO fx(currency, date, units_per_eur) VALUES(@cur, @date, @rate)",
                ("@cur", f.Currency.ToUpperInvariant()), ("@date", f.Date), ("@rate", f.UnitsPerEur));
            cmd.ExecuteNonQuery();
        }
    });

    /// <summary>Latest rate in [date - 7 days, date]; the currency is matched upper-cased.</summary>
    public FxRate? GetOnOrBefore(string currency, DateOnly date)
        => Sql.One(_db, r => new FxRate(Sql.Date(r, 1), r.GetString(0), Sql.Dec(r, 2)),
            "SELECT currency, date, units_per_eur FROM fx WHERE currency = @cur AND date <= @date AND date >= @min ORDER BY date DESC LIMIT 1",
            ("@cur", currency.ToUpperInvariant()), ("@date", date), ("@min", date.AddDays(-7)));
}

public sealed class BacktestRepository
{
    readonly Db _db;
    public BacktestRepository(Db db) => _db = db;

    const string Cols = "id, created_ms, symbols_json, strategy_kind, params_hash, cagr, max_drawdown, result_json";

    public long Add(BacktestRecord b)
    {
        using var c = _db.Lease();
        using (var cmd = Sql.Cmd(c, "INSERT INTO backtests(created_ms, symbols_json, strategy_kind, params_hash, cagr, max_drawdown, result_json) VALUES(@created, @syms, @kind, @hash, @cagr, @dd, @result)",
            ("@created", b.CreatedAt), ("@syms", JsonSerializer.Serialize(b.Symbols)), ("@kind", b.StrategyKind), ("@hash", b.ParamsHash),
            ("@cagr", b.Cagr), ("@dd", b.MaxDrawdown), ("@result", b.ResultJson)))
            cmd.ExecuteNonQuery();
        return Sql.LastRowId(c);
    }

    public BacktestRecord? Get(long id) => Sql.One(_db, Map, $"SELECT {Cols} FROM backtests WHERE id = @id", ("@id", id));

    public IReadOnlyList<BacktestRecord> List(int limit = 50)
        => Sql.List(_db, Map, $"SELECT {Cols} FROM backtests ORDER BY created_ms DESC, id DESC LIMIT @limit", ("@limit", limit));

    public bool AnyWithParamsHash(string paramsHash)
    {
        using var c = _db.Lease();
        using var cmd = Sql.Cmd(c, "SELECT COUNT(*) FROM backtests WHERE params_hash = @hash", ("@hash", paramsHash));
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    static BacktestRecord Map(SqliteDataReader r) => new(r.GetInt64(0), Sql.Time(r, 1), JsonSerializer.Deserialize<List<string>>(r.GetString(2)) ?? [],
        r.GetString(3), r.GetString(4), Sql.Dbl(r, 5), Sql.Dbl(r, 6), r.GetString(7));
}

public sealed class KvRepository
{
    readonly Db _db;
    public KvRepository(Db db) => _db = db;

    public string? Get(string key)
    {
        using var c = _db.Lease();
        using var cmd = Sql.Cmd(c, "SELECT value FROM kv WHERE key = @key", ("@key", key));
        return cmd.ExecuteScalar() as string;
    }

    public void Set(string key, string value)
        => Sql.Run(_db, "INSERT INTO kv(key, value, updated_ms) VALUES(@key, @value, @now) ON CONFLICT(key) DO UPDATE SET value=excluded.value, updated_ms=excluded.updated_ms",
            ("@key", key), ("@value", value), ("@now", DateTimeOffset.UtcNow));

    public void Delete(string key) => Sql.Run(_db, "DELETE FROM kv WHERE key = @key", ("@key", key));

    public T? GetJson<T>(string key)
    {
        var s = Get(key);
        return s is null ? default : JsonSerializer.Deserialize<T>(s, ConfigStore.JsonOptions);
    }

    public void SetJson<T>(string key, T value) => Set(key, JsonSerializer.Serialize(value, ConfigStore.JsonOptions));
}

public sealed class TaxRepository
{
    readonly Db _db;
    public TaxRepository(Db db) => _db = db;

    /// <param name="suggestionId">Final review F21: the stock suggestion this sale executed (its correction replaces the row).</param>
    /// <param name="managed">Final review F23: a sale of a bot-managed stock position (it counts toward the stock halt equity).</param>
    public long AddRealization(MarketKind market, bool isPaper, Realization r, long? suggestionId = null, bool managed = false)
    {
        using var c = _db.Lease();
        using (var cmd = Sql.Cmd(c, """
            INSERT INTO tax_realizations(market, is_paper, symbol, category, date, proceeds_eur, cost_eur, fees_eur, suggestion_id, managed)
            VALUES(@market, @paper, @sym, @cat, @date, @proceeds, @cost, @fees, @sid, @managed)
            """,
            ("@market", market), ("@paper", isPaper), ("@sym", r.Symbol), ("@cat", r.Category), ("@date", r.Date),
            ("@proceeds", r.ProceedsEur), ("@cost", r.CostEur), ("@fees", r.FeesEur), ("@sid", suggestionId), ("@managed", managed)))
            cmd.ExecuteNonQuery();
        return Sql.LastRowId(c);
    }

    /// <summary>Final review F21: the realization a stock suggestion's sale stored, or null.</summary>
    public long? RealizationIdForSuggestion(long suggestionId)
    {
        using var c = _db.Lease();
        using var cmd = Sql.Cmd(c, "SELECT id FROM tax_realizations WHERE suggestion_id = @sid ORDER BY id DESC LIMIT 1", ("@sid", suggestionId));
        return cmd.ExecuteScalar() is { } v and not DBNull ? Convert.ToInt64(v) : null;
    }

    public void DeleteRealization(long id) => Sql.Run(_db, "DELETE FROM tax_realizations WHERE id = @id", ("@id", id));

    /// <summary>Final review F23: Σ (proceeds − cost − fees) of the stock sales of suggestions or of bot-managed positions.</summary>
    public decimal ManagedStockRealizedEur()
        => Sql.List(_db, r => Sql.Dec(r, 0) - Sql.Dec(r, 1) - Sql.Dec(r, 2),
            "SELECT proceeds_eur, cost_eur, fees_eur FROM tax_realizations WHERE market = @m AND is_paper = 0 AND (suggestion_id IS NOT NULL OR managed = 1)",
            ("@m", MarketKind.Stock)).Sum();

    public IReadOnlyList<Realization> Realizations(MarketKind market, bool isPaper)
        => Sql.List(_db, r => new Realization(r.GetString(0), Sql.Enm<TaxCategory>(r, 1), Sql.Date(r, 2), Sql.Dec(r, 3), Sql.Dec(r, 4), Sql.Dec(r, 5)),
            "SELECT symbol, category, date, proceeds_eur, cost_eur, fees_eur FROM tax_realizations WHERE market = @market AND is_paper = @paper ORDER BY date, id",
            ("@market", market), ("@paper", isPaper));

    public void ReplaceLosses(MarketKind market, IEnumerable<CarriedLoss> losses) => _db.InTransaction(() =>
    {
        using var c = _db.Lease();
        using (var del = Sql.Cmd(c, "DELETE FROM carried_losses WHERE market = @market", ("@market", market)))
            del.ExecuteNonQuery();
        foreach (var l in losses)
        {
            using var ins = Sql.Cmd(c, "INSERT INTO carried_losses(market, basket, year_realized, remaining_eur) VALUES(@market, @basket, @year, @rem)",
                ("@market", market), ("@basket", l.Basket), ("@year", l.YearRealized), ("@rem", l.RemainingEur));
            ins.ExecuteNonQuery();
        }
    });

    public IReadOnlyList<CarriedLoss> Losses(MarketKind market)
        => Sql.List(_db, r => new CarriedLoss(Sql.Enm<Basket>(r, 0), r.GetInt32(1), Sql.Dec(r, 2)),
            "SELECT basket, year_realized, remaining_eur FROM carried_losses WHERE market = @market ORDER BY year_realized, basket", ("@market", market));
}

public sealed class Repositories
{
    public OrderRepository Orders { get; }
    public FillRepository Fills { get; }
    public PositionRepository Positions { get; }
    public StockPositionRepository StockPositions { get; }
    public JournalRepository Journal { get; }
    public SuggestionRepository Suggestions { get; }
    public CandleRepository Candles { get; }
    public FxRepository Fx { get; }
    public BacktestRepository Backtests { get; }
    public KvRepository Kv { get; }
    public TaxRepository Tax { get; }
    public StockLotRepository StockLots { get; }
    /// <summary>The database, for <see cref="Db.InTransaction"/> (final review F2).</summary>
    public Db Db { get; }

    public Repositories(Db db)
    {
        Db = db;
        Orders = new OrderRepository(db); Fills = new FillRepository(db); Positions = new PositionRepository(db);
        StockPositions = new StockPositionRepository(db); Journal = new JournalRepository(db); Suggestions = new SuggestionRepository(db);
        Candles = new CandleRepository(db); Fx = new FxRepository(db); Backtests = new BacktestRepository(db); Kv = new KvRepository(db); Tax = new TaxRepository(db);
        StockLots = new StockLotRepository(db);
    }
}

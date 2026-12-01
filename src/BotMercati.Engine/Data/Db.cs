using Microsoft.Data.Sqlite;

namespace BotMercati.Engine.Data;

/// <summary>
/// SQLite database. Storage conventions: decimals TEXT (invariant, exact), instants INTEGER Unix ms UTC,
/// DateOnly TEXT yyyy-MM-dd, enums TEXT name, bools INTEGER, doubles REAL (NaN stored as NULL).
/// Each <see cref="Open"/> call returns its own (pooled) connection, so the repositories are thread-safe.
/// </summary>
public sealed class Db
{
    public string Path { get; }
    readonly string _connectionString;

    public Db(string path)
    {
        Path = path;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
        }.ToString();
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        // FULL: NERV has frequent unclean shutdowns.
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=5000; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;";
        cmd.ExecuteNonQuery();
        return c;
    }

    // ---- ambient transaction (final review F2) ----

    sealed class Ambient
    {
        public required Db Owner;
        public required SqliteConnection Connection;
        public required SqliteTransaction Transaction;
    }

    [ThreadStatic] static Ambient? _ambient;

    /// <summary>
    /// Runs <paramref name="body"/> in one <c>BEGIN IMMEDIATE</c> transaction: every repository call made on this thread meanwhile
    /// uses it (see <see cref="Lease"/>). Commits when the body returns, rolls back when it throws. A nested call joins the
    /// outer transaction. The body must be synchronous (the slot is thread-static).
    /// </summary>
    public void InTransaction(Action body)
    {
        if (_ambient is { } outer && ReferenceEquals(outer.Owner, this)) { body(); return; }
        var saved = _ambient;
        using var c = Open();
        using var tx = c.BeginTransaction(deferred: false);
        _ambient = new Ambient { Owner = this, Connection = c, Transaction = tx };
        try
        {
            body();
            tx.Commit();
        }
        finally { _ambient = saved; }
    }

    /// <summary>The ambient transaction's connection when this thread is inside <see cref="InTransaction"/>, otherwise a fresh one.</summary>
    public DbLease Lease() => _ambient is { } a && ReferenceEquals(a.Owner, this)
        ? new DbLease(a.Connection, a.Transaction, owned: false)
        : new DbLease(Open(), null, owned: true);

    public void Migrate()
    {
        using var c = Open();
        Exec(c, "PRAGMA journal_mode=WAL");
        Exec(c, "CREATE TABLE IF NOT EXISTS schema_migrations(version INTEGER PRIMARY KEY, applied_ms INTEGER NOT NULL)");
        var current = SchemaVersionOn(c);
        foreach (var (version, sql, code) in Migrations.Where(m => m.Version > current).OrderBy(m => m.Version))
        {
            using var tx = c.BeginTransaction();
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }
            code?.Invoke(c, tx);
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO schema_migrations(version, applied_ms) VALUES(@v, @t)";
                cmd.Parameters.AddWithValue("@v", version);
                cmd.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public int SchemaVersion()
    {
        using var c = Open();
        return SchemaVersionOn(c);
    }

    static int SchemaVersionOn(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='schema_migrations'";
        if (Convert.ToInt64(cmd.ExecuteScalar()) == 0) return 0;   // not migrated yet
        cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_migrations";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    static readonly (int Version, string Sql, Action<SqliteConnection, SqliteTransaction>? Code)[] Migrations =
    [
        (1, """
            CREATE TABLE kv(key TEXT PRIMARY KEY, value TEXT NOT NULL, updated_ms INTEGER NOT NULL);
            CREATE TABLE orders(
              client_order_id TEXT PRIMARY KEY, exchange_id TEXT NOT NULL, is_paper INTEGER NOT NULL, exchange_order_id TEXT,
              symbol TEXT NOT NULL, side TEXT NOT NULL, quantity TEXT NOT NULL, limit_price TEXT NOT NULL, stop_price TEXT,
              purpose TEXT NOT NULL, reason TEXT NOT NULL, state TEXT NOT NULL, filled_quantity TEXT NOT NULL, average_price TEXT,
              error TEXT, created_ms INTEGER NOT NULL, updated_ms INTEGER NOT NULL);
            CREATE INDEX ix_orders_state ON orders(state, is_paper);
            CREATE INDEX ix_orders_exchange_order_id ON orders(exchange_order_id);
            CREATE TABLE fills(
              id INTEGER PRIMARY KEY AUTOINCREMENT, fill_key TEXT NOT NULL UNIQUE, is_paper INTEGER NOT NULL, client_order_id TEXT NOT NULL,
              symbol TEXT NOT NULL, side TEXT NOT NULL, quantity TEXT NOT NULL, price TEXT NOT NULL, fee TEXT NOT NULL,
              fee_currency TEXT NOT NULL, time_ms INTEGER NOT NULL);
            CREATE TABLE positions(
              symbol TEXT NOT NULL, is_paper INTEGER NOT NULL, quantity TEXT NOT NULL, average_entry_price TEXT NOT NULL,
              highest_price TEXT NOT NULL, initial_stop_distance TEXT NOT NULL, tp_steps INTEGER NOT NULL, strategy_id TEXT NOT NULL,
              managed_by_bot INTEGER NOT NULL, PRIMARY KEY(symbol, is_paper));
            CREATE TABLE stock_positions(
              id INTEGER PRIMARY KEY AUTOINCREMENT, symbol TEXT NOT NULL UNIQUE, currency TEXT NOT NULL, quantity TEXT NOT NULL,
              average_entry_price TEXT NOT NULL, average_cost_eur TEXT NOT NULL, managed_by_bot INTEGER NOT NULL, source TEXT NOT NULL,
              opened_on TEXT NOT NULL, highest_price TEXT NOT NULL, initial_stop_distance TEXT NOT NULL, tp_steps INTEGER NOT NULL,
              strategy_id TEXT NOT NULL);
            CREATE TABLE tax_realizations(
              id INTEGER PRIMARY KEY AUTOINCREMENT, market TEXT NOT NULL, is_paper INTEGER NOT NULL, symbol TEXT NOT NULL,
              category TEXT NOT NULL, date TEXT NOT NULL, proceeds_eur TEXT NOT NULL, cost_eur TEXT NOT NULL, fees_eur TEXT NOT NULL);
            CREATE TABLE carried_losses(
              market TEXT NOT NULL, basket TEXT NOT NULL, year_realized INTEGER NOT NULL, remaining_eur TEXT NOT NULL,
              PRIMARY KEY(market, basket, year_realized));
            CREATE TABLE journal(
              id INTEGER PRIMARY KEY AUTOINCREMENT, time_ms INTEGER NOT NULL, kind TEXT NOT NULL, market TEXT, symbol TEXT,
              message TEXT NOT NULL, data_json TEXT);
            CREATE INDEX ix_journal_time ON journal(time_ms);
            CREATE TABLE suggestions(
              id INTEGER PRIMARY KEY AUTOINCREMENT, key TEXT NOT NULL UNIQUE, created_ms INTEGER NOT NULL, symbol TEXT NOT NULL,
              side TEXT NOT NULL, quantity TEXT NOT NULL, limit_price TEXT NOT NULL, broker_stop_price TEXT, valid_until_ms INTEGER NOT NULL,
              purpose TEXT NOT NULL, reason TEXT NOT NULL, tax_estimate_eur TEXT NOT NULL, fee_estimate_eur TEXT NOT NULL,
              data_as_of_ms INTEGER NOT NULL, state TEXT NOT NULL, executed_price TEXT, executed_quantity TEXT, executed_fees_eur TEXT,
              executed_at_ms INTEGER);
            CREATE INDEX ix_suggestions_state ON suggestions(state);
            CREATE TABLE candles(
              source TEXT NOT NULL, symbol TEXT NOT NULL, time_ms INTEGER NOT NULL, open TEXT NOT NULL, high TEXT NOT NULL,
              low TEXT NOT NULL, close TEXT NOT NULL, volume TEXT NOT NULL, PRIMARY KEY(source, symbol, time_ms));
            CREATE TABLE fx(currency TEXT NOT NULL, date TEXT NOT NULL, units_per_eur TEXT NOT NULL, PRIMARY KEY(currency, date));
            CREATE TABLE backtests(
              id INTEGER PRIMARY KEY AUTOINCREMENT, created_ms INTEGER NOT NULL, symbols_json TEXT NOT NULL, strategy_kind TEXT NOT NULL,
              params_hash TEXT NOT NULL, cagr REAL, max_drawdown REAL, result_json TEXT NOT NULL);
            CREATE INDEX ix_backtests_hash ON backtests(params_hash);
            """, null),
        // final review: F1 exit reference, F5 below-SMA episode, F3 trade id, F19 stock lots, F21/F23 realization links
        (2, """
            ALTER TABLE positions ADD COLUMN exit_reference TEXT;
            ALTER TABLE positions ADD COLUMN below_sma_sold_on TEXT;
            ALTER TABLE stock_positions ADD COLUMN exit_reference TEXT;
            ALTER TABLE stock_positions ADD COLUMN below_sma_sold_on TEXT;
            ALTER TABLE fills ADD COLUMN trade_id TEXT;
            ALTER TABLE tax_realizations ADD COLUMN suggestion_id INTEGER;
            ALTER TABLE tax_realizations ADD COLUMN managed INTEGER NOT NULL DEFAULT 0;
            CREATE TABLE stock_lots(
              id INTEGER PRIMARY KEY AUTOINCREMENT, symbol TEXT NOT NULL, date TEXT NOT NULL, quantity TEXT NOT NULL, cost_eur TEXT NOT NULL,
              source TEXT NOT NULL, suggestion_id INTEGER);
            CREATE INDEX ix_stock_lots_symbol ON stock_lots(symbol);
            """, SeedStockLots),
    ];

    /// <summary>Migration 2 (F19): one lot per existing stock position (OpenedOn, Quantity, Quantity × AverageCostEur), computed in decimal.</summary>
    internal static void SeedStockLots(SqliteConnection c, SqliteTransaction tx)
    {
        var rows = new List<(string Symbol, string Date, decimal Qty, decimal Cost, string Source)>();
        using (var sel = c.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT symbol, opened_on, quantity, average_cost_eur, source FROM stock_positions ORDER BY id";
            using var r = sel.ExecuteReader();
            while (r.Read())
            {
                var q = decimal.Parse(r.GetString(2), System.Globalization.NumberStyles.Number | System.Globalization.NumberStyles.AllowExponent, System.Globalization.CultureInfo.InvariantCulture);
                var a = decimal.Parse(r.GetString(3), System.Globalization.NumberStyles.Number | System.Globalization.NumberStyles.AllowExponent, System.Globalization.CultureInfo.InvariantCulture);
                rows.Add((r.GetString(0), r.GetString(1), q, q * a, r.GetString(4)));
            }
        }
        foreach (var (symbol, date, qty, cost, source) in rows)
        {
            using var ins = c.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO stock_lots(symbol, date, quantity, cost_eur, source, suggestion_id) VALUES(@s, @d, @q, @c, @src, NULL)";
            ins.Parameters.AddWithValue("@s", symbol);
            ins.Parameters.AddWithValue("@d", date);
            ins.Parameters.AddWithValue("@q", qty.ToString(System.Globalization.CultureInfo.InvariantCulture));
            ins.Parameters.AddWithValue("@c", cost.ToString(System.Globalization.CultureInfo.InvariantCulture));
            ins.Parameters.AddWithValue("@src", source);
            ins.ExecuteNonQuery();
        }
    }
}

/// <summary>A connection lent by <see cref="Db.Lease"/>: the ambient one (not closed on dispose) or a fresh one (closed on dispose).</summary>
public sealed class DbLease : IDisposable
{
    readonly bool _owned;
    public SqliteConnection Connection { get; }
    public SqliteTransaction? Transaction { get; }

    internal DbLease(SqliteConnection connection, SqliteTransaction? transaction, bool owned)
    { Connection = connection; Transaction = transaction; _owned = owned; }

    public void Dispose() { if (_owned) Connection.Dispose(); }
}

/// <summary>Created by the DI container, so disposing the host clears the SQLite connection pools (pooled handles lock the db file).</summary>
public sealed class SqlitePoolReleaser : IDisposable
{
    public void Dispose() => SqliteConnection.ClearAllPools();
}

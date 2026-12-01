using BotMercati.Engine.Data;
using Microsoft.Data.Sqlite;

namespace BotMercati.Tests.Engine;

public class DbTests
{
    [Fact] public void Migrate_CreatesSchema_Idempotent_Wal()
    {
        using var dir = new TempDir();
        var db = new Db(dir.File("bm.db"));
        db.Migrate(); db.Migrate();
        Assert.Equal(2, db.SchemaVersion());                                              // 2: final review migration (F1, F3, F5, F19, F21)
        using var c = db.Open();
        var tables = Query(c, "SELECT name FROM sqlite_master WHERE type='table'");
        foreach (var t in new[] { "schema_migrations", "kv", "orders", "fills", "positions", "stock_positions", "tax_realizations", "carried_losses", "journal", "suggestions", "candles", "fx", "backtests", "stock_lots" })
            Assert.Contains(t, tables);
        Assert.Equal("wal", Query(c, "PRAGMA journal_mode")[0]);
    }
    [Fact] public void SchemaVersion_UnmigratedFile_IsZero()
    {
        using var dir = new TempDir();
        Assert.Equal(0, new Db(dir.File("fresh.db")).SchemaVersion());
    }
    static List<string> Query(SqliteConnection c, string sql)
    { using var cmd = c.CreateCommand(); cmd.CommandText = sql; using var r = cmd.ExecuteReader(); var l = new List<string>(); while (r.Read()) l.Add(r.GetString(0)); return l; }
}

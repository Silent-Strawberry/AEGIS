using System.Globalization;
using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Time;
using Microsoft.Data.Sqlite;

namespace BotMercati.Engine.Data;

/// <summary>Dated online copy of the database (SQLite backup API, safe while the engine writes); keeps the newest <c>keep</c> files.</summary>
public sealed class Backup
{
    readonly Db _db;
    readonly string _dir;
    readonly IClock _clock;
    readonly int _keep;
    readonly object _gate = new();

    public Backup(Db db, string backupsDir, IClock clock, int keep = 14)
    {
        _db = db; _dir = backupsDir; _clock = clock; _keep = keep;
    }

    string TargetFor(DateOnly day) => Path.Combine(_dir, "botmercati-" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".db");

    string TodayTarget() => TargetFor(MarketCalendar.LocalDate(Venue.BorsaItaliana, _clock.UtcNow));

    /// <summary>Null when today's (Rome day) backup already exists.</summary>
    public string? RunIfDue()
    {
        lock (_gate) return File.Exists(TodayTarget()) ? null : RunNow();
    }

    public string RunNow()
    {
        lock (_gate)
        {
            Directory.CreateDirectory(_dir);
            var target = TodayTarget();
            var tmp = target + ".tmp";
            if (File.Exists(tmp)) File.Delete(tmp);
            using (var source = _db.Open())
            using (var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = tmp, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
            {
                dest.Open();
                source.BackupDatabase(dest);
            }
            File.Move(tmp, target, overwrite: true);
            Prune();
            return target;
        }
    }

    void Prune()
    {
        var files = Directory.GetFiles(_dir, "botmercati-*.db")
            .Where(f => f.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).ToList();
        foreach (var f in files.Take(Math.Max(0, files.Count - _keep)))
        {
            try { File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}

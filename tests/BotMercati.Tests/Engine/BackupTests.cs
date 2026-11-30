using BotMercati.Core.Time;
using BotMercati.Engine.Data;

namespace BotMercati.Tests.Engine;

public class BackupTests
{
    [Fact] public void RunIfDue_DatedOnlineCopy_OncePerRomeDay_KeepsNewest14()
    {
        using var dir = new TempDir();
        var db = new Db(dir.File("botmercati.db")); db.Migrate();
        new KvRepository(db).Set("k", "v");
        var backups = Path.Combine(dir.Path, "backups"); Directory.CreateDirectory(backups);
        for (var d = 1; d <= 15; d++) File.WriteAllText(Path.Combine(backups, $"botmercati-202611{d:00}.db"), "old");
        var b = new Backup(db, backups, new FakeClock(new DateTimeOffset(2026, 11, 30, 23, 30, 0, TimeSpan.Zero)));   // 00:30 in Rome, 1 Dec
        var file = b.RunIfDue();
        Assert.Equal(Path.Combine(backups, "botmercati-20261201.db"), file);
        Assert.Null(b.RunIfDue());
        var names = Directory.GetFiles(backups, "botmercati-*.db").Select(Path.GetFileName).Order().ToList();
        Assert.Equal((14, "botmercati-20261103.db"), (names.Count, names[0]));
        Assert.Equal("v", new KvRepository(new Db(file!)).Get("k"));
    }
}

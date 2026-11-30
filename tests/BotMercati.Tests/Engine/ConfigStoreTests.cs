using System.Text.Json;
using System.Text.RegularExpressions;
using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Risk;
using BotMercati.Core.Strategies;
using BotMercati.Core.Tax;
using BotMercati.Engine.Config;

namespace BotMercati.Tests.Engine;

[Collection("HolidayOverrides")]
public class ConfigStoreTests
{
    [Fact] public void Missing_ReturnsDefaults()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.File("config.json"));
        var c = store.Load();
        Assert.Null(store.LoadWarning);
        Assert.Equal(("bitvavo", 0m, "trend", 126), (c.Crypto.ExchangeId, c.Crypto.BudgetEur, c.Crypto.Strategy.Kind, c.Crypto.Strategy.Trend!.MomentumLookback));
        Assert.Equal(new TrendAtrParams(), c.Crypto.Strategy.Trend);                         // trading days; TrendAtrStrategy turns 126 into 182 calendar days for crypto
        Assert.Equal(new[] { "BTC/EUR", "ETH/EUR" }, c.Crypto.Watchlist);
        Assert.Equal((126, TaxRegime.Amministrato, TaxRegime.Dichiarativo), (c.Stocks.Strategy.Trend!.MomentumLookback, c.Stocks.Regime, c.Tax.CryptoRegime));
        Assert.Equal(new RiskLimits(), c.Risk);
        Assert.Equal((false, 8791, 10_000m), (c.Security.LanEnabled, c.Security.LanPort, c.Paper.InitialEur));
        Assert.Null(c.Security.PasswordHash);
    }
    [Fact] public void Save_RoundTrips_AtomicWithBackup()
    {
        using var dir = new TempDir();
        var path = dir.File("config.json");
        var store = new ConfigStore(path);
        var c = store.Load();
        c.Crypto.BudgetEur = 1500.5m; c.Risk = c.Risk with { MaxOrderEur = 250m }; c.Stocks.Regime = TaxRegime.Dichiarativo;
        c.Tax.OpeningLosses.Add(new CarriedLoss(Basket.Financial, 2023, 1200m));
        c.CalendarOverrides.Add(new CalendarOverride(Venue.BorsaItaliana, 2031, [new DateOnly(2031, 1, 2)]));
        store.Save(c);
        c.Crypto.BudgetEur = 2000m; store.Save(c);
        var back = new ConfigStore(path).Load();
        Assert.Equal((2000m, 250m, TaxRegime.Dichiarativo), (back.Crypto.BudgetEur, back.Risk.MaxOrderEur, back.Stocks.Regime));
        Assert.Equal(new CarriedLoss(Basket.Financial, 2023, 1200m), Assert.Single(back.Tax.OpeningLosses));
        Assert.Equal(new DateOnly(2031, 1, 2), Assert.Single(Assert.Single(back.CalendarOverrides).Holidays));
        Assert.Equal(1500.5m, new ConfigStore(path + ".bak").Load().Crypto.BudgetEur);
        Assert.False(File.Exists(path + ".tmp"));
        Assert.Contains("\"regime\": \"dichiarativo\"", File.ReadAllText(path));
        Assert.Same(c, store.Current);
    }
    [Fact] public void Corrupted_LoadsBackup_KeepsCorruptCopy_SetsWarning()
    {
        using var dir = new TempDir();
        var path = dir.File("config.json");
        var store = new ConfigStore(path);
        var c = store.Load(); c.Crypto.BudgetEur = 100m; store.Save(c); c.Crypto.BudgetEur = 200m; store.Save(c);
        File.WriteAllText(path, "{ \"crypto\": { \"budgetEur\": 3");                          // truncated by a power loss
        var reloaded = new ConfigStore(path);
        Assert.Equal(100m, reloaded.Load().Crypto.BudgetEur);
        Assert.Equal("Configurazione danneggiata: caricata la copia di riserva (config.json.bak).", reloaded.LoadWarning);
        Assert.Single(Directory.GetFiles(dir.Path, "config.json.corrupt-*"));
        Assert.False(File.Exists(path));
    }
    [Fact] public void Load_LockedFile_RetriesAndLoadsNormally()
    {
        using var dir = new TempDir();
        var path = dir.File("config.json");
        var store = new ConfigStore(path); var c = store.Load(); c.Crypto.BudgetEur = 77m; store.Save(c); c.Crypto.BudgetEur = 78m; store.Save(c);
        var locker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        _ = Task.Delay(150).ContinueWith(_ => locker.Dispose());
        var reloaded = new ConfigStore(path);
        Assert.Equal(78m, reloaded.Load().Crypto.BudgetEur);
        Assert.Null(reloaded.LoadWarning);
        Assert.Empty(Directory.GetFiles(dir.Path, "config.json.corrupt-*"));
        Assert.True(File.Exists(path));
    }
    [Fact] public void AfterCorruptLoad_NextRestartStillLoadsBackupWithWarning()
    {
        using var dir = new TempDir();
        var path = dir.File("config.json");
        var store = new ConfigStore(path);
        var c = store.Load(); c.Crypto.BudgetEur = 100m; store.Save(c); c.Crypto.BudgetEur = 200m; store.Save(c);
        File.WriteAllText(path, "{ truncated");
        new ConfigStore(path).Load();                        // renames the corrupt file, no Save follows
        var restarted = new ConfigStore(path);
        Assert.Equal(100m, restarted.Load().Crypto.BudgetEur);
        Assert.Equal("Configurazione danneggiata: caricata la copia di riserva (config.json.bak).", restarted.LoadWarning);
    }
    [Fact] public void Save_RetriesWhileFileIsLocked()
    {
        using var dir = new TempDir();
        var path = dir.File("config.json");
        var store = new ConfigStore(path); var c = store.Load(); store.Save(c);
        var locker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);     // e.g. antivirus scan
        _ = Task.Delay(250).ContinueWith(_ => locker.Dispose());
        c.Crypto.BudgetEur = 42m; store.Save(c);
        Assert.Equal(42m, new ConfigStore(path).Load().Crypto.BudgetEur);
    }
    [Fact] public void Json_ContainsNoSecretFields()
    {
        var names = new List<string>();
        void Walk(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Object) foreach (var p in e.EnumerateObject()) { names.Add(p.Name); Walk(p.Value); }
            else if (e.ValueKind == JsonValueKind.Array) foreach (var i in e.EnumerateArray()) Walk(i);
        }
        Walk(JsonDocument.Parse(JsonSerializer.Serialize(new AppConfig(), ConfigStore.JsonOptions)).RootElement);
        Assert.Contains("passwordHash", names);
        Assert.DoesNotContain(names, n => Regex.IsMatch(n, "(?i)apikey|secret|token|passphrase|^password$|smtppassword"));
    }
    [Fact] public void PartialSection_KeepsSectionDefaults_ListsReplace()   // ruling P15
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("config.json"), "{ \"security\": { \"lanEnabled\": true }, \"crypto\": { \"watchlist\": [\"SOL/EUR\"] }, \"notify\": { \"email\": { \"host\": \"h\" } } }");
        var c = new ConfigStore(dir.File("config.json")).Load();
        Assert.Equal((true, 8791), (c.Security.LanEnabled, c.Security.LanPort));
        Assert.Equal(new[] { "SOL/EUR" }, c.Crypto.Watchlist);
        Assert.Equal(("bitvavo", 587), (c.Crypto.ExchangeId, c.Notify.Email.Port));
        Assert.Equal(8791, new SecuritySettings().LanPort);
    }
    [Fact] public void ApplyCalendarOverrides_AppliesWithoutReset()
    {
        // uses a year no other test touches; calendar overrides are global state
        var cfg = new AppConfig();
        cfg.CalendarOverrides.Add(new CalendarOverride(Venue.BorsaItaliana, 2041, [new DateOnly(2041, 1, 2)], [new EarlyCloseEntry(new DateOnly(2041, 12, 24), new TimeOnly(12, 30))]));
        try
        {
            cfg.ApplyCalendarOverrides();
            Assert.True(HolidayTables.HasTable(Venue.BorsaItaliana, 2041));
            Assert.False(MarketCalendar.IsTradingDay(Venue.BorsaItaliana, new DateOnly(2041, 1, 2)));
        }
        finally { HolidayTables.ResetOverrides(); }
    }
}

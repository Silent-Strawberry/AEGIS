using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Risk;
using BotMercati.Core.Strategies;
using BotMercati.Core.Tax;

namespace BotMercati.Engine.Config;

// Contains no secrets: API keys, Telegram token and SMTP password live in SecretStore only.
// Every default lives on its own section class (ruling P15) so a partial JSON section keeps them.
public sealed class AppConfig
{
    public int Version { get; set; } = 1;
    public CryptoSettings Crypto { get; set; } = new();
    public StockSettings Stocks { get; set; } = new();
    public RiskLimits Risk { get; set; } = new RiskLimits();
    public TaxSettings Tax { get; set; } = new();
    public NotifySettings Notify { get; set; } = new();
    public SecuritySettings Security { get; set; } = new();
    public PaperSettings Paper { get; set; } = new();
    public List<CalendarOverride> CalendarOverrides { get; set; } = [];
    public int LogMaxFileMb { get; set; } = 5;
}

public sealed class CryptoSettings
{
    public string ExchangeId { get; set; } = "bitvavo";
    public decimal BudgetEur { get; set; }
    public List<string> Watchlist { get; set; } = ["BTC/EUR", "ETH/EUR"];
    public StrategyConfig Strategy { get; set; } = new("trend", new TrendAtrParams(), null, null);
    public bool NoWithdrawAck { get; set; }
    public List<AssignedHolding> AssignedHoldings { get; set; } = [];
    public bool LastTestOk { get; set; }
    public DateTimeOffset? LastTestAt { get; set; }
    public bool AllowNonEurPairs { get; set; }   // Non supportato in questa versione: ignorato
}

public sealed record AssignedHolding(string Asset, decimal Quantity, decimal UnitCostEur);

public sealed class StockSettings
{
    public decimal BudgetEur { get; set; }
    public List<string> Watchlist { get; set; } = ["ENI.MI", "ISP.MI"];
    public StrategyConfig Strategy { get; set; } = new("trend", new TrendAtrParams(), null, null);
    public TaxRegime Regime { get; set; } = TaxRegime.Amministrato;
    public Dictionary<string, string> StooqSymbols { get; set; } = new();
}

public sealed class TaxSettings
{
    public TaxRegime CryptoRegime { get; set; } = TaxRegime.Dichiarativo;
    public List<CarriedLoss> OpeningLosses { get; set; } = [];
    public decimal DeclaredWealthEur { get; set; }
}

public sealed class NotifySettings
{
    public TelegramSettings Telegram { get; set; } = new();
    public EmailSettings Email { get; set; } = new();
}

public sealed class TelegramSettings
{
    public bool Enabled { get; set; }
    public string? ChatId { get; set; }
}

public sealed class EmailSettings
{
    public bool Enabled { get; set; }
    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    public string? User { get; set; }
    public string? To { get; set; }
}

public sealed class SecuritySettings
{
    public string? PasswordHash { get; set; }
    public bool LanEnabled { get; set; }
    public int LanPort { get; set; } = 8791;
}

public sealed class PaperSettings
{
    public decimal InitialEur { get; set; } = 10_000m;   // the 7-day clock lives in kv (Task 18), never in config.json
}

public sealed record CalendarOverride(Venue Venue, int Year, List<DateOnly> Holidays, List<EarlyCloseEntry>? EarlyCloses = null);
public sealed record EarlyCloseEntry(DateOnly Date, TimeOnly Close);

public static class AppConfigExtensions
{
    // Never resets: removing an override takes effect at restart.
    public static void ApplyCalendarOverrides(this AppConfig cfg)
    {
        foreach (var o in cfg.CalendarOverrides)
            HolidayTables.Override(o.Venue, o.Year, o.Holidays, o.EarlyCloses?.ToDictionary(e => e.Date, e => e.Close));
    }
}

# Bot Mercati Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build "Bot Mercati", a Windows desktop trading bot for NERV (C# .NET 8, KAIRA-style) that trades crypto via exchange APIs (paper by default, live only after an explicit gate), suggests stock orders for a manual Italian broker via Telegram/email, runs backtests and paper trading, shows market estimates, and applies Italian 2026 tax rules and risk limits.

**Architecture:** One solution with four projects: `BotMercati.Core` (pure, testable domain logic: indicators, strategies, risk, Italian tax engine, backtester, paper exchange, estimates, market calendars), `BotMercati.Engine` (24/7 headless process: Kestrel minimal API on 127.0.0.1:8790 serving a vanilla-JS UI, REST + SSE, SQLite, CCXT adapter, data clients, Telegram/email, bot loops), `BotMercati.Desktop` (WinForms tray + WebView2 window + engine watchdog), `BotMercati.Tests` (xUnit). The engine runs at Windows startup as a scheduled task; the desktop attaches to it.

**Tech Stack:** .NET 8 (C# 12), ASP.NET Core minimal API (Kestrel), Microsoft.Data.Sqlite, `ccxt` (official NuGet, C#), System.Security.Cryptography.ProtectedData (DPAPI), Microsoft.Web.WebView2 (WinForms), xUnit + FluentAssertions-free plain `Assert`, vanilla HTML/CSS/JS (no libraries), PowerShell build/install scripts.

**Spec:** `docs/superpowers/specs/2026-11-30-bot-mercati-design.md` (Italian). Sections 17 and 18 of the spec override earlier sections where they differ; the Contract Additions section below overrides the Interface/HTTP contracts. Executors read both documents.

**Where this runs:** NERV, Windows 10 Pro 22H2, repo root `C:\Users\SHC\Desktop\azioni nerv\BotMercati\`. All commands are PowerShell from the repo root unless stated.

## Global Constraints

- Target frameworks: `net8.0` for Core and Tests-of-Core; `net8.0-windows` for Engine (DPAPI, Windows paths), Desktop and Tests. `<Nullable>enable</Nullable>`, `<ImplicitUsings>enable</ImplicitUsings>`, `<LangVersion>12</LangVersion>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` in Core.
- Money, prices and quantities are `decimal` everywhere outside `BotMercati.Core.Indicators` and `BotMercati.Core.Estimates`, which use `double` (NaN for warm-up values).
- Engine HTTP port: **8790**, bound to `127.0.0.1` unless LAN access is enabled in settings. Never use KAIRA's ports 8765, 8766, 8769, 8770, 8779, 47420.
- Mutex names: `Global\BotMercati.Engine` (engine), `BotMercati.Desktop.Singleton` (desktop). Never `KAIRA.Desktop.Singleton`.
- Data root: `%LOCALAPPDATA%\BotMercati\data\` (`config.json`, `secrets.bin`, `botmercati.db`, `backups\`, `logs\`). App root: `%LOCALAPPDATA%\BotMercati\app\`. WebView2 user data: `%LOCALAPPDATA%\BotMercati\webview2\`. All overridable with env var `BOTMERCATI_HOME` (tests use a temp dir).
- Default mode is **paper** ("SIMULAZIONE"). Live ("REALE") exists only for crypto and only through the gate in Task 18.
- Default risk limits (spec 9.4 + 17.1): MaxPositionWeight 0.10 of market budget; MaxCryptoShareOfWealth 0.20 (warning only); MaxOrderEur 500; MaxOrdersPerDay 10; DailyLossLimit 0.03 of budget; MaxDrawdown 0.15 of budget; MaxLimitOffset 0.005; MaxSpread 0.01; AnomalyMovePct 0.08 within AnomalyWindowMinutes 5 → pause AnomalyPauseMinutes 30; MaxDataAgeSeconds 120 (crypto) / 1200 (stocks, delayed feed); MaxClockSkewMs 5000.
- Strategy defaults (spec 9.3 + 17.2): indicators on **daily** candles; SMA long 200, SMA short 50, RSI 14 (Wilder), ATR 14 (Wilder), momentum lookback 126 trading days (crypto: 182 calendar days), RSI max for entry 75, stop = 3×ATR, take-profit tranches 1/3 at +2R and 1/3 at +3R, close below SMA200 → sell 0.5 of position, risk per trade 0.01 of budget, emergency stop at 2× normal stop distance.
- Tax constants (spec 5, 10): Fin/Fund/EmtEuro 0.26; GovBond 0.26 on 0.4808 of the amount (=0.125); Crypto 0.26 if realization date < 2026-01-01, 0.33 from 2026-01-01; losses valid in the realization year + 4; crypto basket losses accepted only from year 2023; crypto fees not deductible; ETF/fund gains are capital income (no offset), ETF/fund losses go to the financial basket; amministrato = weighted average cost and chronological offset; dichiarativo = LIFO and annual netting; bollo 0.002/yr on stocks; IC 0.002/yr on crypto.
- Time zones: `Europe/Rome` and `America/New_York` via `TimeZoneInfo.FindSystemTimeZoneById` (IANA ids work on .NET 8 Windows with ICU; fall back to `TimeZoneInfo.TryConvertIanaIdToWindowsId`).
- Settlement: Borsa Italiana T+2 until 2027-10-10, T+1 from 2027-10-11; NYSE T+1; crypto T+0.
- UI: Italian copy only, `it-IT` number formatting (`1.234,56 €`), dark theme only, KAIRA tokens from spec 13, no external JS/CSS/fonts, CSP `default-src 'self'`; missing value shown as `—`; stale data dimmed (`.stale`, opacity .5). Estimates banner exact text: `Stime statistiche basate sul passato, non previsioni.`; every tax figure carries `Stima, da verificare con un commercialista.`
- Secrets (API keys, Telegram token, SMTP password) only in DPAPI-encrypted `secrets.bin`; never written to `config.json`, logs, journal, SSE or HTTP responses (responses show only `isSet` and last 4 chars).
- Anything that changes NERV's system configuration (scheduled task, Run key, copying into `%LOCALAPPDATA%`, installing tools) runs **only after the user consents** in the "azioni nerv" session.
- Tests: `dotnet test` from repo root must pass before every commit. Network is never used in unit tests (fake `HttpMessageHandler`, `FakeExchange`, `FakeClock`).
- Commit after every task with a conventional message (`feat:`, `test:`, `chore:`).

## Review Focus

1. **Restart in the middle of trading** (Windows Update reboot, crash, power loss): after the engine restarts it must reconcile open orders, fills and balances with the exchange before placing anything, and never place a duplicate order (client order ids are deterministic per signal and checked against the DB). Pinned in Task 17 (`Restart_ReconcilesFillsBeforeNewOrders`, `SameSignalTwice_DoesNotDuplicateOrder`).
2. **Missing, stale or failing data** (Yahoo HTTP 429, exchange timeout, empty candles): no order is placed, the UI shows `—`/stale, one alert is raised (not one per cycle), and the loop keeps running. Pinned in Task 15 (`Yahoo429_ReturnsStaleNotThrow`) and Task 17 (`StaleQuote_BlocksOrders_RaisesSingleAlert`).
3. **Halt and protective exits**: after the daily loss limit or max drawdown halts the bot, new entries are refused but stop exits and emergency stops still work; STOP keeps emergency stops. Pinned in Task 6 (`Halted_AllowsStopExit_BlocksEntry`) and Task 17 (`Stop_CancelsEntriesKeepsEmergencyStops`).
4. **Exchange precision and minimums**: quantities and prices rounded to the market's precision; orders below the minimum amount/cost are skipped with a journal reason, not retried every cycle. Pinned in Task 16 (`RoundsToMarketPrecision`, `BelowMinimum_SkippedWithReason`) and Task 17.
5. **Italian number formats in user input** (`1.234,56`, `0,5`, `€ 12`, blank lines, `;` separators in CSV exports from Italian brokers): parsed correctly or rejected per row with a message naming the row; the rest of the import still succeeds. Pinned in Task 19 (`ImportCsv_ItalianFormats`, `ImportCsv_BadRowReported`).

---

## File Structure

```
BotMercati/
  BotMercati.sln
  Directory.Build.props                 # shared props (nullable, langversion)
  build.ps1  install.ps1  uninstall.ps1  make_icon.ps1  README.md  .gitignore
  docs/superpowers/specs/2026-11-30-bot-mercati-design.md
  docs/superpowers/plans/2026-11-30-bot-mercati.md
  src/BotMercati.Core/
    BotMercati.Core.csproj
    Model/Instrument.cs  Model/Candle.cs  Model/Quote.cs  Model/Orders.cs  Model/Position.cs
    Time/Clock.cs                        # IClock, SystemClock, FakeClock
    Indicators/Indicators.cs
    Calendar/MarketCalendar.cs  Calendar/HolidayTables.cs
    Tax/TaxRates.cs  Tax/CostLedgers.cs  Tax/TaxLedger.cs  Tax/TaxSummary.cs
    Risk/RiskLimits.cs  Risk/RiskManager.cs
    Strategies/StrategyTypes.cs  Strategies/ExitRules.cs  Strategies/TrendAtrStrategy.cs
    Strategies/PacStrategy.cs  Strategies/RebalanceStrategy.cs  Strategies/StrategyFactory.cs
    Paper/PaperExchange.cs
    Backtest/Backtester.cs  Backtest/PerformanceStats.cs
    Estimates/MarketEstimator.cs
    Text/ItalianNumber.cs                # parse/format it-IT numbers
  src/BotMercati.Engine/
    BotMercati.Engine.csproj
    Program.cs  AppPaths.cs  SelfTest.cs
    Config/AppConfig.cs  Config/ConfigStore.cs  Config/SecretStore.cs  Config/PasswordHasher.cs
    Logging/ScrubbingLogger.cs
    Security/SecurityMiddleware.cs  Security/LanAuth.cs
    Data/Db.cs  Data/Repositories.cs  Data/Backup.cs
    Market/StockData.cs  Market/EcbFx.cs  Market/FearGreedClient.cs  Market/MarketDataHub.cs
    Exchange/ICryptoExchange.cs  Exchange/CcxtExchangeAdapter.cs  Exchange/PaperExchangeAdapter.cs
    Exchange/ExchangeCatalog.cs  Exchange/MarketRules.cs
    Bot/CryptoBot.cs  Bot/Reconciler.cs  Bot/LiveGate.cs  Bot/StockAdvisor.cs  Bot/CsvImport.cs
    Bot/BotRunner.cs  Bot/Journal.cs  Bot/BotState.cs
    Notify/INotifier.cs  Notify/TelegramNotifier.cs  Notify/EmailNotifier.cs  Notify/NotificationHub.cs
    Api/Endpoints*.cs  Api/SseHub.cs  Api/Dtos.cs
    wwwroot/index.html  wwwroot/app.css  wwwroot/app.js  wwwroot/api.js  wwwroot/charts.js
    wwwroot/icons.js  wwwroot/format.js  wwwroot/logo.svg
    wwwroot/views/pannello.js  crypto.js  azioni.js  simulazioni.js  stime.js  diario.js  impostazioni.js
  src/BotMercati.Desktop/
    BotMercati.Desktop.csproj  Program.cs  TrayApp.cs  MainWindow.cs  EngineSupervisor.cs  botmercati.ico
  tests/BotMercati.Tests/
    BotMercati.Tests.csproj
    Core/*.cs  Engine/*.cs  Fixtures/*.json  Fixtures/*.csv
```

## Interface Contract (all tasks use exactly these names)

```csharp
// ---- BotMercati.Core.Model ----
public enum MarketKind { Crypto, Stock }
public enum Venue { BorsaItaliana, Nyse, Crypto }
public enum TaxCategory { Financial, GovBond, Fund, Crypto, EmtEuro }
public sealed record Instrument(string Symbol, MarketKind Market, Venue Venue, string Currency, TaxCategory TaxCategory, string DisplayName);
public sealed record Candle(DateTimeOffset Time, decimal Open, decimal High, decimal Low, decimal Close, decimal Volume);
public sealed record Quote(string Symbol, decimal Bid, decimal Ask, decimal Last, DateTimeOffset Time);
public enum OrderSide { Buy, Sell }
public enum OrderPurpose { Entry, TakeProfit, StopExit, EmergencyStop, Rebalance, Pac, Manual }
public enum OrderState { Pending, Open, PartiallyFilled, Filled, Cancelled, Rejected }
public sealed record OrderRequest(string ClientOrderId, string Symbol, OrderSide Side, decimal Quantity, decimal LimitPrice, OrderPurpose Purpose, string Reason, decimal? StopPrice = null);
public sealed record OrderAck(string ClientOrderId, string? ExchangeOrderId, OrderState State, decimal FilledQuantity, decimal? AveragePrice, string? Error = null);
public sealed record Fill(string ClientOrderId, string Symbol, OrderSide Side, decimal Quantity, decimal Price, decimal Fee, string FeeCurrency, DateTimeOffset Time);
public sealed record PositionState(string Symbol, decimal Quantity, decimal AverageEntryPrice, decimal HighestPriceSinceEntry, decimal InitialStopDistance, int TakeProfitStepsDone, string StrategyId, bool ManagedByBot);

// ---- BotMercati.Core.Time ----
public interface IClock { DateTimeOffset UtcNow { get; } }
public sealed class SystemClock : IClock;
public sealed class FakeClock : IClock { public FakeClock(DateTimeOffset start); public void Advance(TimeSpan d); public void Set(DateTimeOffset t); }

// ---- BotMercati.Core.Indicators (double, NaN warm-up, same length as input) ----
public static class Indicators {
  public static double[] Sma(IReadOnlyList<double> values, int period);
  public static double[] Ema(IReadOnlyList<double> values, int period);
  public static double[] Rsi(IReadOnlyList<double> closes, int period = 14);           // Wilder
  public static double[] Atr(IReadOnlyList<Candle> candles, int period = 14);         // Wilder, true range
  public static double Momentum(IReadOnlyList<double> closes, int lookback);          // last/close[^ (lookback+1)] - 1, NaN if short
  public static double AnnualizedVolatility(IReadOnlyList<double> closes, int periodsPerYear); // stdev(log returns, sample) * sqrt(N)
  public static double DrawdownFromMax(IReadOnlyList<double> closes);                 // last/max - 1 (<= 0)
  public static (double High, double Low) HighLow(IReadOnlyList<double> closes, int lookback);
  public static double[] Closes(IReadOnlyList<Candle> candles);
}

// ---- BotMercati.Core.Calendar ----
public enum SessionPhase { Closed, OpeningAuction, Continuous, ClosingAuction, AfterHours, PreMarket, Open24h }
public static class MarketCalendar {
  public static bool IsTradingDay(Venue venue, DateOnly date);
  public static SessionPhase GetPhase(Venue venue, DateTimeOffset utcNow);
  public static DateTimeOffset? NextOpenUtc(Venue venue, DateTimeOffset utcNow);
  public static DateOnly SettlementDate(Venue venue, DateOnly tradeDate);
  public static DateOnly LastTradeDateSettlingInYear(Venue venue, int year);
  public static DateOnly LocalDate(Venue venue, DateTimeOffset utc);                  // Rome for BorsaItaliana/Crypto, New York for Nyse
}

// ---- BotMercati.Core.Tax ----
public enum TaxRegime { Amministrato, Dichiarativo }
public enum CostMethod { WeightedAverage, Lifo }
public enum Basket { Financial, Crypto }
public static class TaxRates {
  public static decimal RateFor(TaxCategory category, DateOnly realizationDate);    // 0.26 / 0.125 / 0.33 ...
  public static decimal TaxableShare(TaxCategory category);                         // GovBond 0.4808m else 1m
  public static Basket? BasketFor(TaxCategory category);                            // Fund gains -> null (capital income)
  public static decimal AnnualStampDuty(MarketKind market);                         // 0.002m both
}
public interface ICostLedger { decimal Quantity { get; } void Buy(DateTimeOffset time, decimal quantity, decimal totalCostEur); decimal Sell(DateTimeOffset time, decimal quantity); }
public sealed class WeightedAverageLedger : ICostLedger;
public sealed class LifoLedger : ICostLedger;
public static class CostLedgerFactory { public static ICostLedger Create(CostMethod method); public static CostMethod MethodFor(TaxRegime regime, TaxCategory category); }
public sealed record Realization(string Symbol, TaxCategory Category, DateOnly Date, decimal ProceedsEur, decimal CostEur, decimal FeesEur);
public sealed record CarriedLoss(Basket Basket, int YearRealized, decimal RemainingEur) { public int LastUsableYear => YearRealized + 4; }
public sealed record TaxOutcome(decimal GainEur, decimal TaxableEur, decimal TaxEur, decimal LossUsedEur, decimal LossAddedEur, string Note);
public sealed class TaxLedger {
  public TaxLedger(TaxRegime regime, IEnumerable<CarriedLoss>? openingLosses = null);
  public TaxRegime Regime { get; }
  public TaxOutcome Record(Realization r);
  public IReadOnlyList<CarriedLoss> Losses { get; }
  public decimal TaxForYear(int year);                       // amministrato: sum withheld; dichiarativo: annual netting incl. carried losses
  public IReadOnlyList<CarriedLoss> ExpiringAtEndOf(int year);
}
public sealed record TaxSummary(int Year, decimal TaxEur, decimal SetAsideEur, IReadOnlyList<CarriedLoss> Losses, IReadOnlyList<CarriedLoss> ExpiringThisYear, decimal StampDutyEstimateEur, decimal CryptoIcEstimateEur, DateOnly LastMilanTradeDate, DateOnly LastNyseTradeDate);
public static class TaxSummaryBuilder { public static TaxSummary Build(int year, IEnumerable<TaxLedger> ledgers, decimal stockValueEur, decimal cryptoValueEur); }

// ---- BotMercati.Core.Risk ----
public sealed record RiskLimits(decimal MaxPositionWeight = 0.10m, decimal MaxCryptoShareOfWealth = 0.20m, decimal MaxOrderEur = 500m, int MaxOrdersPerDay = 10, decimal DailyLossLimit = 0.03m, decimal MaxDrawdown = 0.15m, decimal MaxLimitOffset = 0.005m, decimal MaxSpread = 0.01m, decimal AnomalyMovePct = 0.08m, int AnomalyWindowMinutes = 5, int AnomalyPauseMinutes = 30, int MaxDataAgeSeconds = 120, int MaxClockSkewMs = 5000);
public sealed record RiskContext(decimal BudgetEur, decimal EquityEur, decimal PeakEquityEur, decimal DayStartEquityEur, int OrdersToday, decimal PositionValueEurAfterOrder, Quote Quote, DateTimeOffset Now, long ClockSkewMs, bool Halted, bool AnomalyPause);
public sealed record RiskDecision(bool Allowed, string? Reason, bool TriggerHalt);
public sealed class RiskManager {
  public RiskManager(RiskLimits limits);
  public RiskDecision Check(OrderRequest order, RiskContext ctx);
  public decimal MarketableLimitPrice(OrderSide side, Quote quote);                  // sell: bid*(1-offset), buy: ask*(1+offset)
  public bool IsAnomalous(IReadOnlyList<(DateTimeOffset Time, decimal Price)> recent, DateTimeOffset now);
  public RiskDecision CheckHaltConditions(RiskContext ctx);                          // daily loss / drawdown
}

// ---- BotMercati.Core.Strategies ----
public sealed record MarketSnapshot(Instrument Instrument, IReadOnlyList<Candle> Daily, Quote Quote, DateTimeOffset Now);
public sealed record PortfolioContext(decimal BudgetEur, decimal CashEur, IReadOnlyDictionary<string, decimal> PositionValuesEur, DateTimeOffset Now);
public enum SignalAction { None, Buy, Sell }
public sealed record Signal(SignalAction Action, string Symbol, decimal SellFraction, decimal BuyAmountEur, OrderPurpose Purpose, string Reason, decimal? StopPrice = null);
public interface IStrategy { string Id { get; } string ParamsHash { get; } Signal Evaluate(MarketSnapshot snapshot, PositionState? position, PortfolioContext portfolio); }
public sealed record TrendAtrParams(int SmaLong = 200, int SmaShort = 50, int RsiPeriod = 14, double RsiMaxEntry = 75, int AtrPeriod = 14, decimal AtrStopMultiplier = 3m, int MomentumLookback = 126, decimal RiskPerTrade = 0.01m, decimal MaxPositionWeight = 0.10m, decimal BelowSmaSellFraction = 0.5m, decimal[]? TakeProfitR = null, decimal TakeProfitFraction = 1m/3m, decimal EmergencyStopFactor = 2m);
public sealed class TrendAtrStrategy : IStrategy { public TrendAtrStrategy(TrendAtrParams p); }
public static class ExitRules { public static Signal Evaluate(PositionState position, Quote quote, double sma200, TrendAtrParams p, string symbol); public static decimal InitialStopDistance(double atr, decimal multiplier); }
public sealed record PacParams(decimal AmountEur, int EveryDays);
public sealed class PacStrategy : IStrategy { public PacStrategy(PacParams p, Func<string, DateTimeOffset?> lastBuyTime); }
public sealed record RebalanceParams(IReadOnlyDictionary<string, decimal> TargetWeights, decimal AbsoluteBand = 0.05m, decimal RelativeBand = 0.25m);
public sealed class RebalanceStrategy : IStrategy { public RebalanceStrategy(RebalanceParams p); }
public sealed record StrategyConfig(string Kind, TrendAtrParams? Trend, PacParams? Pac, RebalanceParams? Rebalance);   // Kind: "trend" | "pac" | "rebalance"
public static class StrategyFactory { public static IStrategy Create(StrategyConfig cfg, Func<string, DateTimeOffset?>? lastBuyTime = null); }

// ---- BotMercati.Core.Paper ----
public sealed class PaperExchange {
  public PaperExchange(decimal initialEur, decimal feeRate, IClock clock);
  public OrderAck Place(OrderRequest order);                  // limit and stop-limit (StopPrice != null)
  public OrderAck Cancel(string clientOrderId);
  public void OnQuote(Quote quote);                            // fills buy when Ask <= limit, sell when Bid >= limit; triggers stop-limit when Last <= StopPrice
  public IReadOnlyList<Fill> DrainFills();
  public IReadOnlyDictionary<string, decimal> Balances { get; } // "EUR" and base assets
  public IReadOnlyList<OrderRequest> OpenOrders { get; }
}

// ---- BotMercati.Core.Backtest ----
public sealed record BacktestConfig(IReadOnlyList<Instrument> Instruments, IReadOnlyDictionary<string, IReadOnlyList<Candle>> Daily, StrategyConfig Strategy, decimal InitialCapitalEur, decimal FeeRate, decimal SlippageRate, bool ApplyTaxes, TaxRegime Regime, RiskLimits Limits, double InSampleFraction = 1.0);
public sealed record BacktestTrade(DateTimeOffset Time, string Symbol, OrderSide Side, decimal Quantity, decimal Price, decimal Fee, decimal TaxEur, string Reason);
public sealed record EquityPoint(DateTimeOffset Time, decimal Equity, decimal BuyAndHold);
public sealed record PerformanceStats(double Cagr, double MaxDrawdown, double Sharpe, double WinRate, double Exposure, int TradeCount, decimal FinalEquity);
public sealed record BacktestResult(IReadOnlyList<EquityPoint> Equity, IReadOnlyList<BacktestTrade> Trades, PerformanceStats Stats, PerformanceStats BuyAndHoldStats, decimal TaxesPaidEur, PerformanceStats? OutOfSample, IReadOnlyList<string> Warnings);
public static class Backtester { public static BacktestResult Run(BacktestConfig cfg); }
public static class Performance { public static PerformanceStats Compute(IReadOnlyList<(DateTimeOffset Time, decimal Equity)> curve, IReadOnlyList<BacktestTrade> trades, double exposure); }

// ---- BotMercati.Core.Estimates ----
public enum TrafficLight { Green, Yellow, Red }
public sealed record PriceRange(double Low68, double High68, double Low95, double High95);
public sealed record Estimate(string Symbol, double Last, bool AboveSma200, double Sma200Slope20d, double Mom1m, double Mom3m, double Mom6m, double Mom12m, double Rsi14, double AtrPct, double AnnualVol, PriceRange Week, PriceRange Month, double DrawdownFromMax, double High52w, double Low52w, TrafficLight Light, IReadOnlyList<string> Explanations);
public sealed record CryptoContext(int? FearGreed, string? FearGreedLabel, int MonthsSinceHalving, int MonthsToNextHalving, double? FundingRate);
public static class MarketEstimator {
  public static Estimate Estimate(Instrument instrument, IReadOnlyList<Candle> daily);   // periodsPerYear: crypto 365, stocks 252
  public static CryptoContext Crypto(DateOnly today, int? fearGreed, string? label, double? fundingRate); // last halving 2024-04-20, next ~2028-04-15
  public static PriceRange Range(double last, double annualVol, double days, int periodsPerYear); // lognormal, z 1.0 / 1.96, median = last
}

// ---- BotMercati.Core.Text ----
public static class ItalianNumber { public static bool TryParseDecimal(string? text, out decimal value); public static string FormatEur(decimal value); public static string FormatPercent(double value, int decimals = 1); }

// ---- BotMercati.Engine (selected) ----
public static class AppPaths { public static string Home { get; } public static string Data { get; } public static string ConfigFile { get; } public static string SecretsFile { get; } public static string Database { get; } public static string Backups { get; } public static string Logs { get; } }
public sealed class AppConfig { /* see Task 12: Crypto, Stocks, Risk, Tax, Notify, Security sections; no secrets */ }
public sealed class ConfigStore { public ConfigStore(string path); public AppConfig Load(); public void Save(AppConfig cfg); }   // atomic .tmp -> move with 3 retries, keeps config.json.bak
public sealed class SecretStore { public SecretStore(string path); public void Set(string name, string value); public string? Get(string name); public bool IsSet(string name); public string? Last4(string name); public void Remove(string name); }
public static class PasswordHasher { public static string Hash(string password); public static bool Verify(string password, string hash); }   // PBKDF2-SHA256, 210000 iterations, 16-byte salt
public interface ICryptoExchange {
  string ExchangeId { get; } bool IsPaper { get; }
  Task<ExchangeCapabilities> GetCapabilitiesAsync(CancellationToken ct);
  Task<long> GetServerTimeMsAsync(CancellationToken ct);
  Task<Quote> GetQuoteAsync(string symbol, CancellationToken ct);
  Task<OrderBookTop> GetBookAsync(string symbol, CancellationToken ct);
  Task<IReadOnlyList<Candle>> GetDailyCandlesAsync(string symbol, DateTimeOffset since, CancellationToken ct);
  Task<IReadOnlyDictionary<string, decimal>> GetBalancesAsync(CancellationToken ct);
  Task<MarketRules> GetMarketRulesAsync(string symbol, CancellationToken ct);
  Task<OrderAck> PlaceLimitOrderAsync(OrderRequest order, CancellationToken ct);
  Task<OrderAck> PlaceStopLimitOrderAsync(OrderRequest order, CancellationToken ct);
  Task<OrderAck> CancelOrderAsync(string clientOrderId, string symbol, CancellationToken ct);
  Task<IReadOnlyList<OrderAck>> GetOpenOrdersAsync(string? symbol, CancellationToken ct);
  Task<IReadOnlyList<Fill>> GetFillsSinceAsync(string? symbol, DateTimeOffset since, CancellationToken ct);
}
public sealed record ExchangeCapabilities(bool ClientOrderId, bool StopLimit, bool EurPairs, int MaxCandlesPerRequest, bool FetchMyTrades);
public sealed record OrderBookTop(decimal BestBid, decimal BestAsk, decimal BidDepthEurWithin2Pct, decimal AskDepthEurWithin2Pct, DateTimeOffset Time);
public sealed record MarketRules(int AmountDecimals, int PriceDecimals, decimal MinAmount, decimal MinCostEur) { public decimal RoundAmount(decimal q); public decimal RoundPrice(decimal p, OrderSide side); }   // amount floor; price: buy floor, sell ceiling
public sealed record ExchangeInfo(string Id, string Name, bool MicaAuthorizedHint, string Note);
public static class ExchangeCatalog { public static IReadOnlyList<ExchangeInfo> All { get; } }
public interface IStockData { Task<Quote?> GetQuoteAsync(string symbol, CancellationToken ct); Task<IReadOnlyList<Candle>> GetDailyAsync(string symbol, DateOnly from, CancellationToken ct); }
public interface IFxRates { Task<decimal> EurPerUnitAsync(string currency, DateOnly date, CancellationToken ct); }   // EUR -> 1m
public sealed record DataPoint<T>(T? Value, DateTimeOffset? AsOf, bool Stale, string? Error);
public sealed class MarketDataHub { /* Task 15 */ public DataPoint<Quote> GetQuote(string symbol); public DataPoint<int> FearGreed { get; } }
public static class ClientOrderIds { public static string For(string exchangeId, string symbol, OrderPurpose purpose, DateOnly signalDay, int sequence); } // deterministic UUID (see Contract Additions: ClientOrderIds)
public enum BotMode { Paper, Live }
public sealed class BotState { public BotMode Mode; public bool Halted; public string? HaltReason; public bool Running; public DateTimeOffset? AnomalyPauseUntil; public DateTimeOffset StartedAt; }
public interface INotifier { Task SendAsync(string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct); }
public sealed class Journal { public void Write(string kind, string message, MarketKind? market = null, string? symbol = null, object? data = null); }   // kinds: decision, order, fill, halt, mode, stop, config, suggestion, alert, restart, manual
```

## HTTP API Contract (Task 21 implements, Tasks 23–26 consume)

All JSON is camelCase (System.Text.Json web defaults); decimals serialized as JSON numbers; times ISO-8601 UTC. Every `/api/*` route except `/api/health` and `/api/login` requires header `X-BM-Token` (loopback) or the LAN session cookie `bm_session`. Mutating routes (POST/PUT/PATCH/DELETE) also require `Origin` equal to the served origin. Routes marked 🔒 additionally require `password` in the JSON body (verified with PasswordHasher); if no app password has been set yet, they return 409 `{ "error": "password_not_set" }`. Errors: `{ "error": "<code>", "message": "<Italian text>" }`.

| Method | Route | Body → Response |
|---|---|---|
| GET | /api/health | → `{ ok, version }` (no auth) |
| POST | /api/login | `{ password }` → sets `bm_session` (LAN only) |
| GET | /api/status | → `{ mode: "paper"\|"live", running, halted, haltReason, anomalyPauseUntil, startedAt, markets: { borsaItaliana, nyse, crypto } (SessionPhase strings), lastDataAt, version }` |
| POST | /api/bot/start | → status |
| POST | /api/bot/stop | → status (STOP: cancels entry/take-profit orders, keeps emergency stops, sets running=false) |
| POST | /api/bot/unhalt 🔒 | → status |
| POST | /api/bot/remove-emergency-stops 🔒 | → `{ cancelled: n }` |
| GET | /api/hud | → `{ portfolio: { totalEur, cryptoEur, stocksEur, cashEur, pnlTodayEur, pnlTotalEur }, quotes: [{ symbol, displayName, market, last, changePct24h, asOf, stale }], fearGreed: { value, label, asOf, stale }, alerts: [{ id, level: "info"\|"warn"\|"danger", text, link }], taxYear: { taxEur, setAsideEur } }` |
| GET | /api/stream | SSE events: `status`, `quote`, `alert`, `journal`, `order`, `suggestion` (data = same shapes as the REST items) |
| GET | /api/crypto/exchanges | → `[ExchangeInfo]` |
| GET | /api/crypto/connection | → `{ exchangeId, apiKeyLast4, secretSet, passphraseSet, noWithdrawAck, lastTestOk, lastTestAt, capabilities }` |
| PUT | /api/crypto/connection 🔒 | `{ exchangeId, apiKey, secret, passphrase?, noWithdrawAck, password }` → connection |
| POST | /api/crypto/connection/test | → `{ ok, message, serverTimeSkewMs, capabilities, balancesPreview }` |
| GET | /api/crypto/balances | → `{ asOf, items: [{ asset, total, eurValue }] }` |
| GET / PUT | /api/crypto/settings | `{ budgetEur, watchlist: ["BTC/EUR", …], strategy: StrategyConfig, assignedHoldings: [{ asset, quantity, unitCostEur }] }` (PUT 🔒) |
| GET | /api/crypto/orders?state=open\|closed | → `[{ clientOrderId, symbol, side, quantity, limitPrice, stopPrice, purpose, reason, state, createdAt, isPaper }]` |
| GET | /api/crypto/positions | → `[{ symbol, quantity, averageEntryPrice, last, valueEur, pnlEur, stopPrice, emergencyStopPrice, strategyId, isPaper }]` |
| GET | /api/crypto/live-eligibility | → `{ eligible, checks: [{ id, label, ok, detail }] }` |
| POST | /api/crypto/mode | `{ mode: "paper" }` → status; `{ mode: "live", confirm: "ATTIVA", password }` → status or 422 with failed checks |
| GET / PUT | /api/stocks/settings | `{ budgetEur, watchlist: ["ENI.MI", …], strategy: StrategyConfig, regime: "amministrato" }` (PUT 🔒) |
| GET | /api/stocks/portfolio | → `[{ id, symbol, quantity, averageCostEur, last, valueEur, pnlEur, managedByBot, asOf, stale }]` |
| POST | /api/stocks/portfolio | `{ symbol, quantity, unitCostEur, date, feesEur }` → position |
| PATCH | /api/stocks/portfolio/{id} | `{ managedByBot }` → position |
| POST | /api/stocks/portfolio/import | `text/csv` body → `{ imported, errors: [{ row, message }] }` |
| GET | /api/stocks/suggestions?state=pending\|executed\|ignored | → `[{ id, createdAt, symbol, side, quantity, limitPrice, brokerStopPrice, validUntil, reason, taxEstimateEur, feeEstimateEur, state, dataAsOf }]` |
| POST | /api/stocks/suggestions/{id}/executed | `{ price, quantity, feesEur, executedAt? }` → suggestion |
| POST | /api/stocks/suggestions/{id}/ignore | → suggestion |
| GET | /api/stocks/calendar | → `{ borsaItaliana: { phase, nextOpen, holidays: [date] }, nyse: {…}, lastMilanTradeDateThisYear, lastNyseTradeDateThisYear }` |
| GET / PUT | /api/notify | `{ telegram: { enabled, chatId, tokenSet }, email: { enabled, host, port, user, to, passwordSet } }`; PUT accepts `telegramToken`, `smtpPassword` (🔒) |
| POST | /api/notify/test | → `{ telegram: { ok, message }, email: { ok, message } }` |
| POST | /api/sim/backtest | `{ symbols, from, to, strategy: StrategyConfig, initialCapitalEur, feeRate, slippageRate, applyTaxes, regime, inSampleFraction }` → BacktestResult + `id` |
| GET | /api/sim/backtests | → `[{ id, createdAt, symbols, strategyKind, cagr, maxDrawdown }]` |
| GET | /api/sim/backtests/{id} | → full result |
| POST | /api/sim/paper/reset 🔒 | `{ initialEur, password }` → status |
| GET | /api/estimates?symbols=a,b | → `{ estimates: [Estimate], crypto: CryptoContext }` |
| GET | /api/journal?from&to&kind&limit | → `[{ id, time, kind, market, symbol, message, data }]` |
| GET | /api/journal.csv | → CSV (`;` separator, UTF-8 BOM) |
| GET | /api/tax/summary?year= | → TaxSummary + `{ notes: [string] }` |
| GET / PUT | /api/settings/risk | RiskLimits (PUT 🔒) |
| GET / PUT | /api/settings/tax | `{ cryptoRegime, stocksRegime, openingLosses: [CarriedLoss], declaredWealthEur }` (PUT 🔒) |
| GET / PUT | /api/settings/security | `{ passwordSet, lanEnabled, lanPort }`; PUT `{ newPassword?, currentPassword?, lanEnabled }` |
| GET | /api/settings/autostart | → `{ taskRegistered, taskState, lastRunAt, desktopAtLogon }` |
| POST | /api/settings/backup | → `{ file }` |

## Contract Additions (consolidated from parts A1–D; append after the Interface Contract)

These additions and changes are binding for every task, like the Interface Contract above. Where a line here differs from the Interface Contract or the HTTP API Contract, **this file wins** (most of the changes come from spec section 18).

### Changed contract members

| Contract item | Was | Now | Why |
|---|---|---|---|
| `ClientOrderIds.For(exchangeId, symbol, purpose, signalDay, sequence)` | `"bm-" + 20 hex` | deterministic UUID `xxxxxxxx-xxxx-4xxx-[89ab]xxx-xxxxxxxxxxxx`: first 16 bytes of SHA-256 of `"{exchangeId}\|{symbol}\|{purpose}\|{yyyy-MM-dd}\|{sequence}"` with version-4/variant bits set (Task 17) | spec 18.1: Bitvavo requires a UUID; `CcxtClientIds.ToExchange` drops the dashes for OKX |
| `ICryptoExchange` | 13 members | + `Task<OrderAck?> FindOrderAsync(string clientOrderId, string symbol, CancellationToken ct)`: open **and** closed orders, `null` = the exchange has no such order (Task 16: `CcxtExchangeAdapter`, `PaperExchangeAdapter`, `FakeExchange`; used by Task 17 `Reconciler`) | spec 18.2: client ids are unique only among open orders, so the bot looks an order up before sending it again |
| `Indicators` | 9 members | + `double AverageVolume(IReadOnlyList<Candle> candles, int lookback)` (Task 2) | spec 9.2 "volume medio" |
| `AppConfig.Crypto.ExchangeId` default | (unspecified) | `"bitvavo"`; catalog order `bitvavo`, `myokx` (OKX UE), `kraken`, `coinbase`, `bitstamp`, `onetrading`, `binance` | spec 18 |
| `AppConfig.Crypto.Strategy` default | `TrendAtrParams(MomentumLookback: 182)` (part B1 draft) | `new TrendAtrParams()`: `MomentumLookback` is always in trading days (126); `TrendAtrStrategy.MomentumLookbackFor` turns it into 182 calendar days for crypto | storing 182 gave 263 days, and the `ParamsHash` would differ from the UI's untouched `trend: null` |
| `PaperExchangeAdapter` default `feeRate` | 0.004 (Kraken) | 0.0025 (Bitvavo base taker) | spec 18 |
| `PaperSettings` | `InitialEur`, `StartedAt`, `StrategyHash` | `InitialEur` only; the 7-day clock is in kv (`paper.since`, `paper.last_seen`, `paper.fingerprint`, Task 18) | one source of truth; the bot loop never writes `config.json` |
| `TrendAtrStrategy.Evaluate` (held position) | exits only | + trim: value in `PortfolioContext.PositionValuesEur` > `BudgetEur × MaxPositionWeight × 1.25` → `Rebalance` sell back to `MaxPositionWeight`, reason `"taglio al peso massimo"` (Task 7) | spec 9.3 "taglio al peso massimo" |

### HTTP API Contract additions (Task 21 implements unless noted; Tasks 23–27 consume)

- Status codes for errors `{ error, message }`: `bad_host` 403, `bad_origin` 403, `unauthorized` 401, `lan_disabled` 404, `password_not_set` 409, **`wrong_password` 401** (not 403), `rate_limited` 429, `not_found` 404, `invalid_request` 422, `not_pending` 409, `confirm_required` 400, `live_not_allowed` 422 (+ `checks`), `password_too_short` 422, `no_data` 422, `loopback_only` 403. The UI reloads the page on 401 only when `error == "unauthorized"`.
- GET `/api/stream` and GET `/api/journal.csv` also accept `?token=` (EventSource and download links cannot set headers); `/api/stream` flushes its headers immediately (Task 13).
- `/` and `/index.html`: the server inserts `<meta name="bm-token" content="…">` right after `<head>` (empty content for non-loopback clients); `index.html` itself has no token meta (Task 13).
- GET `/api/hud`: each `quotes[]` item also has `spark: number[]` = closes of the last 30 completed daily candles, oldest first, from `Repositories.Candles.Get(source, symbol, today − 45 d)` (`source` = crypto exchange id or `"stocks"`; Tasks 17 and 19 fill the cache), `[]` when none; `changePct24h` = `last / previous daily close − 1`, `null` without a candle. `alerts[]` also carries, from 1 December, the year-end settlement reminder (Milano, NYSE, crypto 31/12 UTC).
- PUT `/api/crypto/settings` response may carry `warnings: [string]` (e.g. `"Costo zero = tasse sull'intero incasso"`).
- POST `/api/crypto/mode` live: 400 `confirm_required`, 401 `wrong_password`, 409 `password_not_set`, 422 `live_not_allowed` with `checks`.
- PUT `/api/settings/security`: 422 `password_too_short` (< 8 chars), 401 `wrong_password` (wrong `currentPassword`), 409 when `lanEnabled` without a password; a LAN change answers `"Riavvia il motore per applicare"`.
- POST `/api/stocks/suggestions/{id}/executed|ignore`: 404 `not_found`, 409 `not_pending`, 422 `invalid_request`.
- POST `/api/sim/backtest`: 422 `no_data`; crypto history missing before the connected exchange's first candle is taken from Coinbase public candles and reported in `warnings` (spec 18.5–18.6).
- GET `/api/estimates`: candles from the same cache (last 400 days); `crypto.fundingRate` is `null` in this version (UI shows `—`).
- **POST `/api/engine/shutdown`** (Task 27): → 202 `{ ok: true }`; token + Origin like every mutating route; non-loopback → 403 `loopback_only`; journals `manual` `"Arresto del motore richiesto dall'app desktop"`, then `StopApplication()` after 200 ms.
- JSON conventions: camelCase; enums as camelCase strings (`"continuous"`, `"dichiarativo"`, `"emergencyStop"`); every ratio is a fraction (0.0123 = 1,23 %), including `changePct24h`, `Estimate` percentages, `PerformanceStats`, `RiskLimits` and `StrategyConfig` percentages; NaN/±∞ doubles are `null`.

### File structure additions

`src/BotMercati.Engine/`: `EngineOptions.cs`, `EngineHost.cs`, `ServiceSetup.cs`, `Api/EndpointsSecurity.cs`, `Api/EndpointsBot.cs`, `Api/EndpointsCrypto.cs`, `Api/EndpointsStocks.cs`, `Api/EndpointsSim.cs`, `Api/EndpointsSettings.cs`, `Exchange/CcxtMapping.cs`, `Bot/ClientOrderIds.cs`, `Bot/InstrumentResolver.cs`, `wwwroot/ui.js`, `wwwroot/strategy.js`. `src/BotMercati.Desktop/`: `ScheduledTaskProbe.cs`, `EngineClient.cs`, `TrayText.cs`, `NavigationPolicy.cs`, `DesktopPaths.cs`. Repo root: `package.json` (`{"private":true,"type":"module"}`), `tests/ui/run-ui-checks.ps1`, `tests/ui/*.test.mjs`. Tests: `tests/BotMercati.Tests/Desktop/*.cs`, `tests/BotMercati.Tests/Delivery/DeliveryFilesTests.cs`. Evidence: `docs/verification/e2e-nerv.md`, `docs/screenshots/*.png`.

### Cross-part conventions

- Inside `BotMercati.Core.*` a bare `Indicators` is the namespace: use `using Ind = BotMercati.Core.Indicators.Indicators;`. Engine and test code may use `using BotMercati.Core.Indicators;` + `Indicators.X`.
- ccxt-facing code uses `using Cx = ccxt;`, never `using ccxt;`.
- Paper and live rows never mix (`isPaper` on orders, fills, positions, realizations; kv account tag `paper`/`live`; paper adapter state in kv `paper.state.<exchangeId>`).
- `Signal.SellFraction` is relative to the current quantity; the caller increments `TakeProfitStepsDone` after a TakeProfit fill; `InitialStopDistance = Quote.Last at signal time − Signal.StopPrice`.
- Protective orders (`StopExit`, `EmergencyStop`) skip every risk limit except stale data and clock skew; PAC and rebalance buys skip `MaxPositionWeight`.
- `TaxLedger.Record` needs realizations in date order; in Dichiarativo `TaxOutcome.TaxEur` is the change of `TaxForYear` (may be negative).
- `DataPoint<int>`: a missing value is `Value = 0` with `AsOf = null`; test `AsOf`.
- A `Pending` ack with `Error` starting `"esito incerto"` must be reconciled (open orders, fills, `FindOrderAsync`) before the same signal is sent again.

---

The per-part sections below are copied verbatim from the part files and carry the exact signatures.

### Part A1

```csharp
// ---- BotMercati.Core.Indicators ----
// added member on the contract class Indicators (spec 9.2 "volume medio"):
public static double AverageVolume(IReadOnlyList<Candle> candles, int lookback);        // mean volume of the last min(lookback, Count) candles, NaN if empty

// ---- BotMercati.Core.Calendar ----
public static class HolidayTables {                                                     // new type
  public static IReadOnlyCollection<DateOnly> Holidays(Venue venue, int year);          // full-day closures, sorted; Crypto -> empty
  public static TimeOnly? EarlyClose(Venue venue, DateOnly date);                       // local end of Continuous (NYSE 13:00), else null
  public static bool HasTable(Venue venue, int year);                                   // false -> weekends-only fallback (UI may warn)
  public static void Override(Venue venue, int year, IEnumerable<DateOnly> holidays,
                              IReadOnlyDictionary<DateOnly, TimeOnly>? earlyCloses = null); // from config (Task 12); replaces that year
  public static void ResetOverrides();
}
// added member on the contract class MarketCalendar:
public static TimeZoneInfo TimeZoneFor(Venue venue);                                    // Europe/Rome for BorsaItaliana/Crypto, America/New_York for Nyse

// ---- BotMercati.Core.Tax ----
// added members on the contract class TaxRates:
public static bool FeesDeductible(TaxCategory category);                                // false for Crypto, EmtEuro
public const int FirstCryptoLossYear = 2023;                                            // older Crypto-basket losses rejected / not carried
```

Behaviour notes for consumers (no new signatures):
- `TaxLedger.Record` throws `ArgumentException` when `r.Date` is earlier than the previous record's date: callers (Backtester, StockAdvisor, CsvImport, API) record realizations in chronological order.
- In Dichiarativo, `TaxOutcome.TaxEur` is the change in `TaxForYear` caused by the record and can be negative; `LossUsedEur` is 0 (netting is annual). In both regimes the year's `TaxEur` values sum to `TaxForYear(year)`.
- `MarketCalendar.SettlementDate(BorsaItaliana, …)` counts TARGET2 business days (31/12 is a settlement day although Borsa is closed).
- Inside `BotMercati.Core.*` namespaces the namespace `BotMercati.Core.Indicators` shadows the class: reference it as `Indicators.Indicators.Sma(...)` or via `using Ind = BotMercati.Core.Indicators.Indicators;`.

### Part A2

```csharp
// ---- BotMercati.Core.Risk (Task 6) ----
public sealed class RiskManager { public static bool IsProtective(OrderPurpose purpose); }   // StopExit, EmergencyStop

// ---- BotMercati.Core.Strategies (Task 7) ----
public static class ExitRules {
  public static decimal StopPrice(PositionState position);                             // max(entry, highest) − InitialStopDistance
  public static decimal EmergencyStopPrice(PositionState position, TrendAtrParams p);  // max(entry, highest) − EmergencyStopFactor × InitialStopDistance
}
public sealed class TrendAtrStrategy { public static int MomentumLookbackFor(MarketKind market, int tradingDays); }  // crypto: tradingDays*365/252 (126 → 182)

// ---- BotMercati.Core.Paper (Task 9) ----
public sealed class PaperExchange {
  public static PaperExchange Restore(IReadOnlyDictionary<string, decimal> balances, IEnumerable<OrderRequest> openOrders, decimal feeRate, IClock clock);
}

// ---- BotMercati.Core.Backtest (Task 10) ----
public static class Backtester { public static BacktestResult Run(BacktestConfig cfg, IStrategy strategy); }   // cfg.Strategy ignored

// ---- tests/BotMercati.Tests (test support, namespace BotMercati.Tests.Core) ----
public static class SyntheticCandles { public static List<Candle> FromCloses(IEnumerable<decimal> closes, DateTimeOffset? start = null, decimal wick = 0.01m);
                                       public static List<Candle> Zigzag(int count, decimal startPrice, decimal up, decimal down, DateTimeOffset? start = null); }
public sealed class ScriptedStrategy(Func<MarketSnapshot, PositionState?, Signal> decide) : IStrategy;
```

Conventions other tasks rely on (no new signatures):
- **Strategies**: ids are `"trend"`, `"pac"` and `"rebalance"`. `Signal.SellFraction` is relative to the current quantity. `TrendAtrStrategy` trims a held position above `1.25 × MaxPositionWeight` of the budget back to `MaxPositionWeight` (`Rebalance`, `"taglio al peso massimo"`), so callers fill `PortfolioContext.PositionValuesEur` with the market's held positions. `TrendAtrParams.MomentumLookback` is always in trading days (default 126); crypto converts it with `MomentumLookbackFor`, so config must never store 182. The caller increments `TakeProfitStepsDone` after a TakeProfit fill. When an entry fills, `InitialStopDistance = reference price − Signal.StopPrice`. Between daily closes, live stop checks call `ExitRules.Evaluate(..., double.NaN, ...)`.
- **Risk**: protective orders skip every `Check` limit except stale data and clock skew. PAC and rebalance buys are exempt from `MaxPositionWeight`.
- **Other**: `PerformanceStats.MaxDrawdown` is ≤ 0. `Estimate` doubles may be NaN, and Task 21 serializes them as null. `PaperExchange` sets `ExchangeOrderId` to `"paper-" + ClientOrderId`. In Core, call the indicators through the `Ind` alias, because a bare `Indicators` inside `BotMercati.Core.*` resolves to the namespace, not the class.

### Part B1

```csharp
// ---- BotMercati.Engine (Tasks 12–13) ----
public sealed record EngineOptions(bool Headless = false, bool SelfTest = false, int Port = 8790, string? Home = null) { public static EngineOptions Parse(string[] args); }
public sealed record EnginePaths(string Home) { public string Data { get; } public string ConfigFile { get; } public string SecretsFile { get; } public string Database { get; }
  public string Backups { get; } public string Logs { get; } public string App { get; } public string WebView2 { get; } public void EnsureCreated(); }
public static class AppPaths { /* contract members */ public static string ResolveHome(string? botMercatiHome, string localAppData); public static EnginePaths Current { get; } }
public static class EngineHost {
  public static WebApplication Build(EngineOptions options, Action<WebApplicationBuilder>? configure = null);   // unstarted; tests may map endpoints before StartAsync
  public static string Version { get; }
  public static IReadOnlyList<IPEndPoint> ListenEndpoints(EngineOptions options, SecuritySettings security);
}

// ---- BotMercati.Engine.Config (Task 12); section members are public { get; set; } with the defaults of Task 12 Step 4 ----
public sealed class AppConfig { int Version = 1; CryptoSettings Crypto; StockSettings Stocks; RiskLimits Risk; TaxSettings Tax; NotifySettings Notify;
  SecuritySettings Security; PaperSettings Paper; List<CalendarOverride> CalendarOverrides; int LogMaxFileMb = 5; }
public sealed class CryptoSettings { string ExchangeId; decimal BudgetEur; List<string> Watchlist; StrategyConfig Strategy; bool NoWithdrawAck;
  List<AssignedHolding> AssignedHoldings; bool LastTestOk; DateTimeOffset? LastTestAt; bool AllowNonEurPairs; }
public sealed record AssignedHolding(string Asset, decimal Quantity, decimal UnitCostEur);
public sealed class StockSettings { decimal BudgetEur; List<string> Watchlist; StrategyConfig Strategy; TaxRegime Regime; Dictionary<string, string> StooqSymbols; }
public sealed class TaxSettings { TaxRegime CryptoRegime; List<CarriedLoss> OpeningLosses; decimal DeclaredWealthEur; }   // stock regime = StockSettings.Regime
public sealed class NotifySettings { TelegramSettings Telegram; EmailSettings Email; }
public sealed class TelegramSettings { bool Enabled; string? ChatId; }
public sealed class EmailSettings { bool Enabled; string? Host; int Port; string? User; string? To; }
public sealed class SecuritySettings { string? PasswordHash; bool LanEnabled; int LanPort; }
public sealed class PaperSettings { decimal InitialEur; }                                  // the 7-day clock lives in kv (Task 18), never in config.json
public sealed record CalendarOverride(Venue Venue, int Year, List<DateOnly> Holidays, List<EarlyCloseEntry>? EarlyCloses = null);
public sealed record EarlyCloseEntry(DateOnly Date, TimeOnly Close);
public static class AppConfigExtensions { public static void ApplyCalendarOverrides(this AppConfig cfg); }
// added on ConfigStore: public AppConfig Current { get; } public string? LoadWarning { get; } public static JsonSerializerOptions JsonOptions { get; }
// added on SecretStore: public IReadOnlyList<string> CurrentValues(); public string? LoadWarning { get; }
public static class SecretNames { public const string ExchangeApiKey = "exchange.apiKey", ExchangeSecret = "exchange.secret",
  ExchangePassphrase = "exchange.passphrase", TelegramToken = "telegram.token", SmtpPassword = "smtp.password"; }

// ---- BotMercati.Engine.Logging (Task 12) ----
public sealed class ScrubbingLoggerProvider : ILoggerProvider { public ScrubbingLoggerProvider(string logDirectory, Func<IEnumerable<string>> secretValues,
  bool writeToConsole = false, long maxFileBytes = 5_242_880, int maxFiles = 10); }
public static class LogScrubber { public static string Scrub(string text, IEnumerable<string> secretValues); }

// ---- BotMercati.Engine.Security / .Api (Task 13) ----
public sealed class SessionToken { public string Value { get; } public bool Matches(string? candidate); }
public sealed record LoginResult(bool Ok, string? SessionId, string? Error);          // Error: "rate_limited" | "wrong_password" | "password_not_set"
public sealed class LanAuth { public LanAuth(IClock clock); public LoginResult TryLogin(string remoteIp, string password, string? passwordHash);
  public bool IsValidSession(string? sessionId); public void RevokeAll(); }
public sealed class SecurityMiddleware { public SecurityMiddleware(RequestDelegate next, SessionToken token, LanAuth lan, ConfigStore config, EngineOptions options); public Task InvokeAsync(HttpContext ctx); }
public static class EndpointsSecurity { public static void MapSecurityEndpoints(this WebApplication app); }   // "/", "/index.html", /api/health, /api/login

// ---- BotMercati.Engine.Data (Task 14) ----
public sealed class Db { public Db(string path); public string Path { get; } public SqliteConnection Open(); public void Migrate(); public int SchemaVersion(); }
public sealed class Backup { public Backup(Db db, string backupsDir, IClock clock, int keep = 14); public string RunNow(); public string? RunIfDue(); }
public sealed record OrderRecord(OrderRequest Request, string ExchangeId, bool IsPaper, OrderState State, string? ExchangeOrderId, decimal FilledQuantity,
  decimal? AveragePrice, string? Error, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
public sealed class OrderRepository { void Upsert(OrderRecord o); OrderRecord? GetByClientId(string clientOrderId); OrderRecord? GetByExchangeOrderId(string exchangeOrderId);
  IReadOnlyList<OrderRecord> GetOpen(bool isPaper); IReadOnlyList<OrderRecord> GetClosed(bool isPaper, int limit = 200); int CountCreatedSince(DateTimeOffset since, bool isPaper); }
public sealed class FillRepository { bool Add(Fill f, bool isPaper); bool Exists(Fill f, bool isPaper);
  IReadOnlyList<Fill> Since(DateTimeOffset since, bool isPaper, string? symbol = null); DateTimeOffset? LatestTime(bool isPaper); }
public sealed class PositionRepository { PositionState? Get(string symbol, bool isPaper); void Upsert(PositionState p, bool isPaper);
  void Delete(string symbol, bool isPaper); IReadOnlyList<PositionState> All(bool isPaper); void DeleteAll(bool isPaper); }
public sealed record StockPositionRecord(long Id, string Symbol, string Currency, decimal Quantity, decimal AverageEntryPrice, decimal AverageCostEur, bool ManagedByBot,
  string Source, DateOnly OpenedOn, decimal HighestPriceSinceEntry, decimal InitialStopDistance, int TakeProfitStepsDone, string StrategyId)
  { public PositionState ToPositionState(); }    // Source "manual" | "csv" | "suggestion"; prices in the instrument currency, AverageCostEur in EUR
public sealed class StockPositionRepository { IReadOnlyList<StockPositionRecord> All(); StockPositionRecord? Get(long id); StockPositionRecord? GetBySymbol(string symbol);
  long Upsert(StockPositionRecord p); void Delete(long id); }                         // one row per symbol
public sealed record JournalEntry(long Id, DateTimeOffset Time, string Kind, MarketKind? Market, string? Symbol, string Message, string? DataJson);
public sealed class JournalRepository { long Add(JournalEntry e); IReadOnlyList<JournalEntry> Query(DateTimeOffset? from = null, DateTimeOffset? to = null, string? kind = null, int limit = 200); }
public enum SuggestionState { Pending, Executed, Ignored, Expired }
public sealed record StockSuggestion(long Id, string Key, DateTimeOffset CreatedAt, string Symbol, OrderSide Side, decimal Quantity, decimal LimitPrice, decimal? BrokerStopPrice,
  DateTimeOffset ValidUntil, OrderPurpose Purpose, string Reason, decimal TaxEstimateEur, decimal FeeEstimateEur, DateTimeOffset DataAsOf,
  SuggestionState State = SuggestionState.Pending, decimal? ExecutedPrice = null, decimal? ExecutedQuantity = null, decimal? ExecutedFeesEur = null, DateTimeOffset? ExecutedAt = null);
public sealed class SuggestionRepository { long Add(StockSuggestion s); StockSuggestion? Get(long id); IReadOnlyList<StockSuggestion> List(SuggestionState? state = null, int limit = 200);
  bool UpdateState(long id, SuggestionState expected, SuggestionState next, decimal? executedPrice = null, decimal? executedQuantity = null, decimal? executedFeesEur = null, DateTimeOffset? executedAt = null); }
public sealed class CandleRepository { void Upsert(string source, string symbol, IEnumerable<Candle> candles);
  IReadOnlyList<Candle> Get(string source, string symbol, DateTimeOffset from, DateTimeOffset? to = null); DateTimeOffset? LastTime(string source, string symbol); }
public sealed record FxRate(DateOnly Date, string Currency, decimal UnitsPerEur);
public sealed class FxRepository { void Upsert(IEnumerable<FxRate> rates); FxRate? GetOnOrBefore(string currency, DateOnly date); }      // at most 7 days back
public sealed record BacktestRecord(long Id, DateTimeOffset CreatedAt, IReadOnlyList<string> Symbols, string StrategyKind, string ParamsHash, double Cagr, double MaxDrawdown, string ResultJson);
public sealed class BacktestRepository { long Add(BacktestRecord r); BacktestRecord? Get(long id); IReadOnlyList<BacktestRecord> List(int limit = 50); bool AnyWithParamsHash(string paramsHash); }
public sealed class KvRepository { string? Get(string key); void Set(string key, string value); void Delete(string key); T? GetJson<T>(string key); void SetJson<T>(string key, T value); }
public sealed class TaxRepository { long AddRealization(MarketKind market, bool isPaper, Realization r); IReadOnlyList<Realization> Realizations(MarketKind market, bool isPaper);
  void ReplaceLosses(MarketKind market, IEnumerable<CarriedLoss> losses); IReadOnlyList<CarriedLoss> Losses(MarketKind market); }
public sealed class Repositories { public Repositories(Db db); /* public get-only properties: */ OrderRepository Orders; FillRepository Fills; PositionRepository Positions;
  StockPositionRepository StockPositions; JournalRepository Journal; SuggestionRepository Suggestions; CandleRepository Candles; FxRepository Fx;
  BacktestRepository Backtests; KvRepository Kv; TaxRepository Tax; }
// (all repository members above are public; each repository has a public (Db db) constructor)

// ---- BotMercati.Engine.Market (Task 15) ----
public sealed class YahooStockData : IStockData { public YahooStockData(HttpClient http, IClock clock, ILogger<YahooStockData>? log = null); public string? LastError(string symbol); }
public sealed class StooqData : IStockData { public StooqData(HttpClient http, IReadOnlyDictionary<string, string>? symbolMap = null); }   // history only; quote = null
public sealed class FallbackStockData : IStockData { public FallbackStockData(IStockData primary, IStockData fallback); }
public static class StockSymbols { public static Venue VenueFor(string symbol); public static string CurrencyFor(string symbol); }
public sealed class EcbFx : IFxRates { public EcbFx(HttpClient http, FxRepository repo, IClock clock, ILogger<EcbFx>? log = null); public Task<bool> RefreshAsync(CancellationToken ct); }
public sealed record FearGreedReading(int Value, string Label, DateTimeOffset AsOf);                  // Label in Italian
public sealed class FearGreedClient { public FearGreedClient(HttpClient http); public Task<FearGreedReading?> GetAsync(CancellationToken ct); }
public sealed record MarketAlert(string Symbol, bool Stale, string Message, DateTimeOffset Time);
public sealed class MarketDataHub {
  public MarketDataHub(IClock clock, int cryptoMaxAgeSeconds = 120, int stockMaxAgeSeconds = 1200);
  public int CryptoMaxAgeSeconds { get; set; } public int StockMaxAgeSeconds { get; set; } public const int FearGreedMaxAgeHours = 48;
  public DataPoint<Quote> GetQuote(string symbol); public IReadOnlyCollection<string> Symbols { get; }
  public void UpdateQuote(MarketKind market, string symbol, Quote? quote, string? error);            // quote null = failed fetch, last value kept
  public void EvaluateStaleness();
  public DataPoint<int> FearGreed { get; } public string? FearGreedLabel { get; } public void UpdateFearGreed(FearGreedReading? reading, string? error);
  public event Action<MarketAlert>? Alert; public event Action<string, DataPoint<Quote>>? QuoteChanged;
}

// ---- BotMercati.Engine.Exchange (Task 16) ----
// added member on the contract interface ICryptoExchange (spec 18.2; every implementation: CcxtExchangeAdapter, PaperExchangeAdapter, FakeExchange):
//   Task<OrderAck?> FindOrderAsync(string clientOrderId, string symbol, CancellationToken ct);       // open AND closed orders; null = the exchange has no such order
public sealed record ExchangeCredentials(string ApiKey, string Secret, string? Passphrase);            // ToString() masked
public sealed class ExchangeException : Exception { public ExchangeException(string message, bool transient, Exception? inner = null); public bool Transient { get; } }
// added on MarketRules: public string? Validate(decimal quantity, decimal price);                     // null = ok, else "sotto il minimo dell'exchange (…)"
public enum ClientIdStyle { None, Raw, Uuid, Alnum }
public sealed record ExchangeProfile(string Id, ClientIdStyle ClientIdStyle, int MaxCandlesPerRequest, bool RequiresPassphrase,
  bool TradesNeedSymbol = false, bool StopsAreTriggerOrders = false, string ClientIdParam = "clientOrderId");   // Bitvavo / OKX / Coinbase specifics (spec 18)
// added on ExchangeCatalog: public static ExchangeProfile ProfileFor(string exchangeId);
public static class CcxtMapping {
  public static Quote ToQuote(string symbol, ccxt.Ticker t, DateTimeOffset fallbackTime);
  public static OrderBookTop ToBookTop(ccxt.OrderBook b, DateTimeOffset fallbackTime);
  public static IReadOnlyList<Candle> ToCandles(IEnumerable<ccxt.OHLCV> rows);
  public static IReadOnlyDictionary<string, decimal> ToBalances(ccxt.Balances b);
  public static MarketRules ToRules(ccxt.MarketInterface m, int precisionMode);
  public static OrderAck ToAck(ccxt.Order o, string clientOrderId);
  public static Fill ToFill(ccxt.Trade t, string clientOrderId);
  public static string? StopParamName(Dictionary<string, object>? has, Dictionary<string, object>? spotCreateOrderFeatures);
  public static ExchangeCapabilities ToCapabilities(Dictionary<string, object>? has, Dictionary<string, object>? spotCreateOrderFeatures, IEnumerable<ccxt.MarketInterface> markets, ExchangeProfile profile);
}
public static class CcxtClientIds { public static string ToExchange(string exchangeId, string clientOrderId);   // UUID in; OKX → without dashes
  public static string ParamName(string exchangeId); }                                                // "clientOrderId" | Coinbase "client_order_id"
public sealed class CcxtExchangeAdapter : ICryptoExchange {
  public const long BitvavoOperatorId = 20261130;
  public CcxtExchangeAdapter(string exchangeId, ExchangeCredentials? credentials, OrderRepository? orders, IClock clock, ILogger? log = null);   // credentials null = public data only
  public static ccxt.Exchange CreateClient(string exchangeId, ExchangeCredentials? credentials);
}
public sealed class PaperExchangeAdapter : ICryptoExchange {
  public PaperExchangeAdapter(ICryptoExchange publicData, KvRepository kv, IClock clock, decimal initialEur, decimal feeRate = 0.0025m);   // Bitvavo base taker fee
  public void OnQuote(Quote quote); public void Reset(decimal initialEur);
}

// ---- tests/BotMercati.Tests, namespace BotMercati.Tests.Engine (test support) ----
public sealed class TempDir : IDisposable { public string Path { get; } public string File(string name); }
public static class Fixture { public static string Text(string name); }
public sealed class EngineTestHost : IAsyncDisposable {
  public const string SameOrigin = "same";
  public WebApplication App { get; } public HttpClient Client { get; } public string Token { get; } public string Home { get; }
  public static Task<EngineTestHost> StartAsync(Action<AppConfig>? config = null, Action<WebApplicationBuilder>? builder = null, Action<WebApplication>? app = null);
  public HttpRequestMessage Req(HttpMethod method, string path, bool withToken = true, string host = "127.0.0.1:8790", string? remoteIp = null, string? origin = SameOrigin);
}
public sealed class FakeHttpHandler : HttpMessageHandler { public FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond);
  public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } public List<HttpRequestMessage> Requests { get; }
  public static HttpResponseMessage Text(string body, HttpStatusCode code = HttpStatusCode.OK); }
public sealed class FakeExchange : ICryptoExchange {
  public FakeExchange(IClock clock, string exchangeId = "fake", bool isPaper = false);
  public ExchangeCapabilities Capabilities { get; set; } public long ServerTimeOffsetMs { get; set; }
  public Dictionary<string, MarketRules> Rules { get; } public Dictionary<string, decimal> Balances { get; } public Dictionary<string, List<Candle>> Candles { get; }
  public Dictionary<string, OrderBookTop> Books { get; }
  public void SetQuote(string symbol, decimal bid, decimal ask, decimal? last = null);               // Time = clock.UtcNow; last defaults to (bid+ask)/2
  public List<OrderRequest> Placed { get; } public List<string> Cancelled { get; }
  public void Fill(string clientOrderId, decimal? quantity = null, decimal? price = null, decimal fee = 0m);
  public void FailNext(string operation, Exception ex); public Exception? FailAlways { get; set; }
}
```

Behaviour notes for consumers (no new signatures):
- `DataPoint<int>` has an unconstrained `T? Value`, so a missing Fear & Greed value is `Value = 0` with `AsOf = null`: test `AsOf`, not `Value`.
- Paper and live data never mix: order, fill, position and realization rows carry `isPaper`; the paper adapter's balances/orders/fills live in kv key `paper.state.<exchangeId>`.
- A `Pending` ack whose `Error` starts with `"esito incerto"` means the order may exist on the exchange: reconcile open orders and fills, and look it up with `FindOrderAsync` (open and closed), before placing anything for that signal again.
- The catalog's first entry `bitvavo` is the default `Crypto.ExchangeId`; OKX UE is the CCXT id `myokx`.
- Changing `Security.LanEnabled`/`LanPort` takes effect at the next engine start; calendar overrides removed from config take effect at restart.
- ccxt-facing code uses `using Cx = ccxt;`; `using ccxt;` breaks name resolution inside `BotMercati.Engine.Exchange`.

### Part B2

```csharp
// ---- BotMercati.Engine.Bot ----
public static class InstrumentResolver { public static Instrument For(string symbol); }        // "X/EUR" crypto; stocks via StockSymbols (".MI" BorsaItaliana EUR, else Nyse USD)
public sealed class Journal { public Journal(Repositories repo, IClock clock); public event Action<JournalEntry>? Written; public void AttachMarketAlerts(MarketDataHub hub); }
public sealed class BotState { public static BotState Load(Repositories repo, IClock clock); public void Save(Repositories repo); public bool IsPaper { get; } }
public sealed record ReconcileReport(int FillsApplied, int OrdersCancelled, int OrdersUpdated, int UnknownRemoteOrders);
public sealed class Reconciler {
  public Reconciler(Func<BotMode, ICryptoExchange> exchangeFor, Repositories repo, Journal journal, BotState state, Func<AppConfig> config, IClock clock);
  public bool Reconciled { get; } public Task<ReconcileReport> ReconcileAsync(CancellationToken ct); public Task<int> SyncAsync(CancellationToken ct);
  public void ApplyFill(Fill fill); public TaxLedger LedgerFor(bool isPaper); }
public sealed record CryptoEquity(decimal CashEur, decimal PositionsEur, decimal EquityEur, decimal DayStartEquityEur, decimal PeakEquityEur, DateTimeOffset? AsOf);
public sealed class CryptoBot {
  public CryptoBot(Func<BotMode, ICryptoExchange> exchangeFor, Reconciler reconciler, Repositories repo, Journal journal, MarketDataHub hub, BotState state,
                   Func<AppConfig> config, IClock clock, Func<string, IStrategy>? strategyFor = null);
  public Task RunCycleAsync(CancellationToken ct); public void Start(string source);
  public Task<int> StopAsync(string source, CancellationToken ct);              // cancels Entry/TakeProfit/Rebalance/Pac; keeps EmergencyStop and StopExit
  public Task<int> RemoveEmergencyStopsAsync(CancellationToken ct); public void Unhalt(string source); public CryptoEquity GetEquity(); }
public sealed record GateCheck(string Id, string Label, bool Ok, string Detail);
public sealed record GateResult(bool Eligible, IReadOnlyList<GateCheck> Checks);
public sealed record ActivationResult(bool Ok, string? Error, GateResult Gate);             // confirm_required | live_not_allowed | wrong_password
public sealed class LiveGate { public LiveGate(Repositories repo, Journal journal, BotState state, Func<AppConfig> config, IClock clock);
  public GateResult Evaluate(); public void RecordPaperActivity(); public ActivationResult Activate(string confirm, string password);
  public void SwitchToPaper(string source); public static string LimitsHash(RiskLimits limits); }
public sealed class StockAdvisor { public const int MaxDataAgeSeconds = 1200;
  public StockAdvisor(IStockData data, IFxRates fx, MarketDataHub hub, Repositories repo, Journal journal, Func<AppConfig> config, IClock clock, Func<string, IStrategy>? strategyFor = null);
  public event Action<StockSuggestion>? SuggestionCreated; public Task<IReadOnlyList<StockSuggestion>> RunAsync(CancellationToken ct);
  public Task<StockSuggestion> MarkExecutedAsync(long id, decimal price, decimal quantity, decimal feesEur, DateTimeOffset at, CancellationToken ct);
  public StockSuggestion Ignore(long id); public TaxLedger StocksLedger();
  public Task<StockPositionRecord> AddHoldingAsync(string symbol, decimal quantity, decimal unitCostEur, DateOnly? date, decimal feesEur, bool managedByBot, CancellationToken ct); }
public sealed record CsvHolding(int Row, string Symbol, decimal Quantity, decimal AverageCostEur, DateOnly? Date, decimal FeesEur);
public sealed record CsvRowError(int Row, string Message);
public sealed record CsvImportResult(IReadOnlyList<CsvHolding> Rows, IReadOnlyList<CsvRowError> Errors);
public static class CsvImport { public static CsvImportResult Parse(string text); }
public sealed class MarketRefresher { public MarketRefresher(Func<BotMode, ICryptoExchange> exchangeFor, BotState state, IStockData stocks,
  Func<CancellationToken, Task<FearGreedReading?>> fearGreed, Func<CancellationToken, Task<bool>> ecbRefresh, MarketDataHub hub, Func<AppConfig> config, IClock clock);
  public Task RefreshAsync(CancellationToken ct); }
public sealed record BotRunnerDeps(Repositories Repo, Journal Journal, BotState State, Reconciler Reconciler, CryptoBot Crypto, StockAdvisor Stocks, LiveGate Gate,
  NotificationHub Notify, IClock Clock, Func<CancellationToken, Task> RefreshMarketData, Func<CancellationToken, Task> PollTelegram, Func<string?> BackupIfDue,
  Action<string, object> Publish, Func<object> Status, IReadOnlyList<string> StartupWarnings);
public sealed class BotRunner : BackgroundService { public BotRunner(BotRunnerDeps d, ILogger<BotRunner> log);
  public Task StartupAsync(CancellationToken ct); public void MarkCleanShutdown(); public string BuildDailySummary();
  public Task<bool> RunGuardedAsync(string loop, Func<CancellationToken, Task> body, CancellationToken ct);
  public static TimeSpan NextDelay(TimeSpan interval, int consecutiveFailures); public static bool IsDailyDue(DateTimeOffset utcNow, TimeOnly romeTime, string? lastRunRomeDate); }
// ---- BotMercati.Engine.Notify ----
public interface ITelegramCommands { Task<string> StatusTextAsync(CancellationToken ct); Task<string> StopAsync(CancellationToken ct);
  Task<string> ExecuteSuggestionAsync(long id, CancellationToken ct); Task<string> IgnoreSuggestionAsync(long id, CancellationToken ct); }
public sealed class BotCommands : ITelegramCommands { public BotCommands(CryptoBot crypto, StockAdvisor stocks, Repositories repo, BotState state, IClock clock); }
public sealed class TelegramNotifier : INotifier { public TelegramNotifier(HttpClient http, Func<string?> token, Func<string?> chatId, ITelegramCommands commands);
  public Task<int> PollOnceAsync(CancellationToken ct); public Task<(bool Ok, string Message)> TestAsync(CancellationToken ct); }
public sealed class EmailNotifier : INotifier { public EmailNotifier(Func<EmailSettings> settings, Func<string?> password);   // EmailSettings = B1 config class
  public Task<(bool Ok, string Message)> TestAsync(CancellationToken ct);
  public static MailMessage BuildMessage(string from, string to, string text, IReadOnlyList<(string Label, string Data)>? buttons); }
public sealed class NotificationHub { public NotificationHub(IEnumerable<INotifier> notifiers, IClock clock, ILogger<NotificationHub>? log = null);
  public Task NotifyAsync(string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct);            // identical text suppressed for 10 min
  public void Enqueue(string text, IReadOnlyList<(string Label, string Data)>? buttons = null); public Task RunAsync(CancellationToken ct); public Task FlushAsync(CancellationToken ct);
  public void AttachJournal(Journal journal, Func<BotMode> mode); public void NotifySuggestion(StockSuggestion s);
  public static string SuggestionText(StockSuggestion s); public static string RestartText(DateTimeOffset utcNow, bool? previousClean); }
// ---- BotMercati.Engine.Api / root ----
public sealed class SseHub { public void Publish(string evt, object data); public Task HandleAsync(HttpContext ctx); public int ClientCount { get; } }
public sealed class ExchangeProvider { public ExchangeProvider(Func<AppConfig> config, SecretStore secrets, Repositories repo, IClock clock);
  public ICryptoExchange For(BotMode mode); public ICryptoExchange PublicFor(string exchangeId); public void Reset(); public void ResetPaper(decimal initialEur); }
public static class ServiceSetup { public static IServiceCollection AddBotMercati(this IServiceCollection services); public static WebApplication MapBotMercatiApi(this WebApplication app); }
public sealed class SelfTest { public SelfTest(EnginePaths paths, HttpMessageHandler http, Func<CancellationToken, Task<long>> exchangeServerTimeMs, IClock clock, int port = 8790);
  public Task<int> RunAsync(TextWriter output, CancellationToken ct); }
// Dtos.cs: one record per HTTP-contract JSON shape (names in Task 21 Step 3).
// AppConfig (B1 StockSettings): + decimal StockFeeRate = 0.0019m, + decimal StockFeeMinEur = 2.95m.
// Tests (namespace BotMercati.Tests.Engine): EngineFixture, ScriptedStockData, FixedFxRates, StockSamples, RecordingHttpHandler, ListNotifier, FakeCommands.
```

Consumed from part B1 exactly as published there:
- Task 12: `AppConfig` sections, `EmailSettings`, `ConfigStore.Current/Save/JsonOptions/LoadWarning`, `SecretStore.CurrentValues/LoadWarning`, `SecretNames`, `EnginePaths`, `EngineHost.Build/Version`, `LogScrubber`, `TempDir`, `Fixture`.
- Task 13: `SessionToken`, `LanAuth.RevokeAll`, `EngineTestHost`.
- Task 14: `Repositories` and its repositories, `OrderRecord`, `StockPositionRecord`, `JournalEntry`, `StockSuggestion`, `SuggestionState`, `BacktestRecord`, `Backup`.
- Task 15: `MarketDataHub`, `StockSymbols`, `FearGreedReading`.
- Task 16: `FakeExchange`, `ExchangeException`, `MarketRules.Validate`, `CcxtExchangeAdapter`, `PaperExchangeAdapter`.

Changed contract member (spec 18.1 overrides the skeleton comment): `ClientOrderIds.For(...)` returns a deterministic UUID `xxxxxxxx-xxxx-4xxx-[89ab]xxx-xxxxxxxxxxxx` derived from SHA-256, not `"bm-" + 20 hex`.

New kv keys:
- `bot.*`, `eval:{acct}:{symbol}`, `order.meta:{id}`, `skip:{id}`, `alert.nostoplimit:{symbol}`, `alert.unknown:{exchangeOrderId}`, `crypto.review:{acct}:{symbol}`
- `paper.fingerprint`, `paper.since`, `paper.last_seen`, `paper.reset_at`
- `stock.review:{id}`, `clean_shutdown`, `job.summary.last`, `crypto.capabilities`

### Part C

```text
HTTP (Task 21 implements):
- GET /api/hud: each quotes[] item also has `spark: number[]` = last 30 completed daily closes, oldest first, from the candle cache
  (Repositories.Candles.Get(source, symbol, today - 45 d), source = crypto exchange id or "stocks"; filled by Tasks 17 and 19);
  [] when none. `changePct24h` = last / previous daily close - 1. SSE `quote` events do not need `spark`.
- Ratios are fractions in all JSON (0.0123 = 1,23 %): quotes[].changePct24h, Estimate mom1m..mom12m/atrPct/annualVol/
  drawdownFromMax/sma200Slope20d, PerformanceStats cagr/maxDrawdown/winRate/exposure, RiskLimits and StrategyConfig
  percentages. NaN doubles arrive as null.
Engine (Task 23 modifies EngineHost.cs from Tasks 12-13):
- UseStaticFiles with FileExtensionContentTypeProvider: .js/.mjs "text/javascript; charset=utf-8", .css "text/css; charset=utf-8",
  .svg "image/svg+xml"; OnPrepareResponse sets Cache-Control: no-cache.
New files: package.json (repo root), tests/ui/run-ui-checks.ps1, tests/ui/*.test.mjs, wwwroot/ui.js, wwwroot/strategy.js,
  tests/BotMercati.Tests/Engine/UiAssetsTests.cs (public static string[] Modules).
```
```js
// ES modules in src/BotMercati.Engine/wwwroot; only app.js has top-level side effects.
// format.js: DASH, TAX_NOTE, ESTIMATES_BANNER;
//   eur(v, d=2) eurSigned(v, d=2) num(v, d=2) qty(v) pct(fraction, d=1) pctSigned(fraction, d=1) inputNumber(v, maxD=4) price(symbol, v) -> string;
//   dateTime(v) date(v) time(v) todayRome(nowMs?) romeMidnightUtc('YYYY-MM-DD') ago(v, nowMs?) -> string;
//   isStale(asOf, maxAgeSec, nowMs?) -> boolean; parseNumber(text) -> number|null;
//   label(group, value) -> string; tone(v) -> 'gain'|'loss'|''; phaseTone(phase) -> 'gain'|'warn'|'muted'
// api.js: class ApiError extends Error { status; code; body };
//   request(method, path, body?, { timeoutMs=30000, quiet=false, signal, contentType }?) -> Promise<any>;
//   get/post/put/patch(path, body?, opts?); postRaw(path, blob, contentType, opts?);
//   secured(method, path, body, { title, text, confirmLabel }?) -> Promise<any|null>;
//   on(event, fn, signal?) -> unsubscribe  (status|quote|alert|journal|order|suggestion|connection|reconnect);
//   startStream(); backoffMs(attempt); streamUrl(token); downloadUrl(path, token=token()); token(); refreshStatus(); currentStatus()
// ui.js: h(tag, props?, ...children); toast(text, level='info');
//   openModal({ title, text, body, fields, actions, validate, error }) -> Promise<{ action, values }|null>;
//   confirmModal({ title, text, confirmLabel, danger }) -> Promise<boolean>; card(title, { actions, cls }?) -> { el, body };
//   loadInto(target, fetcher, render, { isEmpty, emptyText, signal }); table(columns, rows, { emptyText, rowClass }?);
//   field(label, control, hint?); textInput(opts); select(options, value); checkbox(label, checked); tabs(items, active, onChange);
//   setStale(el, stale); errorList(messages)
// icons.js: ICONS; icon(name, size=20) -> SVGElement
// charts.js: segments(values); extent(seriesList); linear(domain, range); rangeLayout(range, last, width, inset=0);
//   setupCanvas(canvas) -> { ctx, width, height }; autoRedraw(canvas, draw, signal); sparkline(canvas, values);
//   rangeBar(canvas, range, last); lineChart(canvas, { times, series: [{ label, values, color, dashed }], yFormat, splitIndex });
//   equityChart(canvas, points, { splitIndex }?)
// strategy.js: TREND_DEFAULTS; strategyToFields(cfg); fieldsToStrategy(kind, fields) -> { value, errors };
//   parseSymbols(text, 'crypto'|'stock') -> { symbols, errors }; strategyEditor(cfg) -> { el, read() -> { value, errors } }
// views/*.js: export const title; export function mount(root, { signal })
//   views/impostazioni.js also RISK_DEFAULTS, riskToForm, formToRisk, lossesFromForm; views/diario.js also journalQuery
```

### Part D

```csharp
// ---- HTTP API (Task 27, Engine Api/EndpointsBot.cs) ----
// POST /api/engine/shutdown → 202 { ok: true }. Token + Origin like every mutating route; non-loopback → 403 { error: "loopback_only", message: "Consentito solo da questo PC." }.
// Journals kind "manual" "Arresto del motore richiesto dall'app desktop", then IHostApplicationLifetime.StopApplication() after 200 ms (graceful: BotRunner.MarkCleanShutdown runs).

// ---- BotMercati.Desktop (Task 27) ----
public static class DesktopPaths { public static string ResolveHome(string? botMercatiHome, string localAppData); public static string Home { get; } public static string WebView2 { get; }
  public static string Logs { get; } public static string EngineExe { get; } }          // EngineExe: env BOTMERCATI_ENGINE_EXE (dev) else <app folder>\BotMercati.Engine.exe
public static class DesktopLog { public static void Write(string line); }                 // <Home>\data\logs\desktop-yyyyMMdd.log
public sealed record EngineStatus(string Mode, bool Running, bool Halted, string? HaltReason);
public sealed record PendingSuggestion(long Id, string Symbol, string Side, decimal Quantity, decimal LimitPrice);
public sealed class EngineClient { public const string BaseUrl = "http://127.0.0.1:8790"; public EngineClient(HttpMessageHandler handler);
  public static string? ExtractToken(string html);
  public Task<bool> IsHealthyAsync(CancellationToken ct); public Task<EngineStatus?> GetStatusAsync(CancellationToken ct);
  public Task<IReadOnlyList<PendingSuggestion>?> GetPendingSuggestionsAsync(CancellationToken ct);
  public Task<bool> StartBotAsync(CancellationToken ct); public Task<bool> StopBotAsync(CancellationToken ct); public Task<bool> ShutdownEngineAsync(CancellationToken ct); }
public static class RestartBackoff { public static TimeSpan Delay(int attemptsSoFar); }   // 1, 2, 5, 30 s, then 60 s
public enum EngineTaskState { NotRegistered, Unknown, Disabled, Ready, Running }
public enum SupervisorAction { None, StartTask, StartProcess }
public sealed class SupervisorPolicy { public static readonly TimeSpan CheckInterval /* 5 s */, StableAfter /* 5 min */; public SupervisorPolicy(IClock clock);
  public int Attempts { get; } public SupervisorAction OnCheck(bool healthy, EngineTaskState task, bool ownProcessAlive); public TimeSpan NextCheckIn(); }
public interface IScheduledTaskProbe { EngineTaskState GetState(); bool TryRun(); }
public sealed class ScheduledTaskProbe : IScheduledTaskProbe { public const string TaskName = "BotMercati Engine"; }
public sealed class EngineSupervisor : IDisposable { public EngineSupervisor(EngineClient client, IScheduledTaskProbe task, SupervisorPolicy policy);
  public event Action<bool>? HealthChanged; public event Action<string>? Problem; public bool StartedByDesktop { get; }
  public Task RunAsync(CancellationToken ct); public Task<bool> StopOwnedEngineAsync(CancellationToken ct); }
public enum NavigationVerdict { Allow, OpenExternal, Block }
public static class NavigationPolicy { public static NavigationVerdict Classify(string? uri); }   // Allow only http://127.0.0.1:8790
public static class TrayText { public const string HaltTitle = "Bot Mercati — blocco di rischio", SuggestionTitle = "Bot Mercati — nuovo ordine suggerito";
  public static string Tooltip(EngineStatus? status); public static string? HaltBalloon(EngineStatus? previous, EngineStatus current);
  public static (IReadOnlyList<PendingSuggestion> New, long MaxId) NewSuggestions(long? lastSeenMaxId, IReadOnlyList<PendingSuggestion> pending);
  public static string SuggestionBalloon(PendingSuggestion s); }

// ---- tests (namespace BotMercati.Tests.Desktop) ----
public static class RepoFiles { public static string Path(params string[] parts); }       // walks up to BotMercati.sln

// ---- OS-level names (Tasks 27–29) ----
// Desktop args: --tray (start in the tray without a window; used by the Run value). Named event "BotMercati.Desktop.Show" (Local) brings the running instance to front.
// Scheduled task "BotMercati Engine": AtStartup (+30 s delay, repeats every 5 min, IgnoreNew), action <app>\BotMercati.Engine.exe --headless, LogonType Password, RunLevel Limited,
//   RestartCount 999 / PT1M, ExecutionTimeLimit PT0S, Priority 5, task DACL + (A;;GRGX;;;<user SID>) so non-elevated processes (desktop, /api/settings/autostart) can read and run it.
// HKCU\Software\Microsoft\Windows\CurrentVersion\Run value "BotMercati" = "\"%LOCALAPPDATA%\BotMercati\app\BotMercati.Desktop.exe\" --tray".
// Shortcuts "Bot Mercati.lnk" on the Desktop and in Start Menu Programs. dist\BotMercati\version.txt = "<git short hash>[-dirty] yyyy-MM-dd HH:mm".
```

## Task List

Phase A — Core (pure logic, no network)
- Task 1: Solution scaffold, shared props, model types, clock, ItalianNumber, git init, `build.ps1` test stage
- Task 2: Indicators
- Task 3: MarketCalendar + holiday tables 2026–2027 + settlement
- Task 4: TaxRates + cost ledgers (weighted average, LIFO)
- Task 5: TaxLedger + TaxSummaryBuilder
- Task 6: RiskLimits + RiskManager
- Task 7: ExitRules + TrendAtrStrategy
- Task 8: PacStrategy + RebalanceStrategy + StrategyFactory
- Task 9: PaperExchange
- Task 10: Backtester + Performance
- Task 11: MarketEstimator

Phase B — Engine
- Task 12: Engine scaffold: Program args, AppPaths, AppConfig, ConfigStore, SecretStore, PasswordHasher, ScrubbingLogger
- Task 13: Security middleware + LAN auth + static UI serving with token injection + `/api/health`
- Task 14: SQLite Db, repositories, daily backup
- Task 15: Market data clients (Yahoo/Stooq, ECB FX, Fear & Greed) + MarketDataHub (staleness, single alert)
- Task 16: Exchange layer: ICryptoExchange, MarketRules, CcxtExchangeAdapter, PaperExchangeAdapter, ExchangeCatalog, FakeExchange (tests)
- Task 17: CryptoBot cycle, Reconciler, emergency stops, STOP/halt/anomaly, Journal, ClientOrderIds
- Task 18: LiveGate (eligibility + activation) and mode switching
- Task 19: StockAdvisor (suggestions, executed/ignored, monitored positions) + CsvImport
- Task 20: Notifications: Telegram (two-way, limited), email, NotificationHub
- Task 21: HTTP API endpoints + SSE hub + DTOs (integration tests)
- Task 22: BotRunner hosted service wiring, restart handling, SelfTest

Phase C — UI (vanilla JS, KAIRA style)
- Task 23: UI shell (layout, tokens, router, api.js + SSE, STOP, mode pill + watermark, toasts, modal, log panel, format.js)
- Task 24: Views Pannello + Stime (+ charts.js)
- Task 25: Views Crypto + Azioni
- Task 26: Views Simulazioni + Diario + Impostazioni

Phase D — Desktop and delivery
- Task 27: Desktop app (tray, WebView2 window, EngineSupervisor watchdog, icon)
- Task 28: build.ps1 publish, install.ps1 / uninstall.ps1 (scheduled task, Run key, shortcuts), README (Italian user guide)
- Task 29: End-to-end verification on NERV (selftest, paper cycle on live public data, Telegram test, reboot test with user consent)

---

### Task 1: Solution scaffold, model types, clock, ItalianNumber

**Files:**
- Create: `BotMercati.sln`, `Directory.Build.props`, `.gitignore`, `build.ps1`
- Create: `src/BotMercati.Core/BotMercati.Core.csproj`
- Create: `src/BotMercati.Core/Model/Instrument.cs`, `Model/Candle.cs`, `Model/Quote.cs`, `Model/Orders.cs`, `Model/Position.cs` (all under `src/BotMercati.Core/`)
- Create: `src/BotMercati.Core/Time/Clock.cs`, `src/BotMercati.Core/Text/ItalianNumber.cs`
- Create: `tests/BotMercati.Tests/BotMercati.Tests.csproj`
- Test: `tests/BotMercati.Tests/Core/ClockTests.cs`, `tests/BotMercati.Tests/Core/ItalianNumberTests.cs`

**Interfaces:**
- Consumes: nothing.
- Produces: every `BotMercati.Core.Model` type exactly as in the Interface Contract (`MarketKind`, `Venue`, `TaxCategory`, `Instrument`, `Candle`, `Quote`, `OrderSide`, `OrderPurpose`, `OrderState`, `OrderRequest`, `OrderAck`, `Fill`, `PositionState`); `IClock`, `SystemClock`, `FakeClock(DateTimeOffset start)` with `Advance(TimeSpan)` / `Set(DateTimeOffset)` (namespace `BotMercati.Core.Time`); `ItalianNumber.TryParseDecimal(string?, out decimal) : bool`, `FormatEur(decimal) : string` (`"1.234,56 €"`), `FormatPercent(double fraction, int decimals = 1) : string` (`"12,3%"`, NaN → `"—"`) in namespace `BotMercati.Core.Text`. Test project `BotMercati.Tests` (`net8.0-windows`; folders `Core/`, `Engine/`, `Fixtures/`, fixtures copied to output). `build.ps1` with the test stage (Task 28 adds publish).

- [ ] **Step 1: Create the repository, solution and projects**

From `C:\Users\SHC\Desktop\azioni nerv\BotMercati\`:
```powershell
if (-not (Test-Path .git)) { git init -b main }
dotnet new sln -n BotMercati
dotnet new classlib -o src/BotMercati.Core -f net8.0
dotnet new xunit -o tests/BotMercati.Tests -f net8.0
Remove-Item src/BotMercati.Core/Class1.cs, tests/BotMercati.Tests/UnitTest1.cs
dotnet sln add src/BotMercati.Core/BotMercati.Core.csproj tests/BotMercati.Tests/BotMercati.Tests.csproj
dotnet add tests/BotMercati.Tests reference src/BotMercati.Core
```
Expected: `dotnet sln list` shows both projects.

- [ ] **Step 2: Shared props, project settings, .gitignore, build.ps1**

`Directory.Build.props`:
```xml
<Project>
  <PropertyGroup>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <LangVersion>12</LangVersion>
  </PropertyGroup>
</Project>
```
- `BotMercati.Core.csproj`: `TargetFramework` `net8.0`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, `<RootNamespace>BotMercati.Core</RootNamespace>`; delete the template's own `Nullable`/`ImplicitUsings` lines.
- `BotMercati.Tests.csproj`: `TargetFramework` `net8.0-windows` (it references the Windows-only Engine from Task 12; Core stays `net8.0`), `<IsPackable>false</IsPackable>`, template packages kept, `<ItemGroup><Using Include="Xunit" /></ItemGroup>` (test files omit `using Xunit;`), `<ItemGroup><None Update="Fixtures\**" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>`.
- `.gitignore`: `bin/`, `obj/`, `dist/`, `.vs/`, `*.user`, `TestResults/`.
- `build.ps1`:
```powershell
param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
if (-not $SkipTests) {
    dotnet test BotMercati.sln -c Release
    if ($LASTEXITCODE -ne 0) { throw "Test falliti: build interrotta." }
}
# Task 28: publish stage goes here
```

- [ ] **Step 3: Model types**

Copy the `BotMercati.Core.Model` block of the Interface Contract verbatim (file-scoped `namespace BotMercati.Core.Model;`, no extra members): `Instrument.cs` (`MarketKind`, `Venue`, `TaxCategory`, `Instrument`), `Candle.cs`, `Quote.cs`, `Orders.cs` (`OrderSide`, `OrderPurpose`, `OrderState`, `OrderRequest`, `OrderAck`, `Fill`), `Position.cs` (`PositionState`).
Run: `dotnet build` → Expected: `Build succeeded.` with `0 Warning(s)`.

- [ ] **Step 4: Write the failing tests**

Convention for every test file in Tasks 1–5 (headers omitted from the code below): file-scoped `namespace BotMercati.Tests.Core;` plus `using` directives for the namespaces the file touches (`BotMercati.Core.Model`, `.Time`, `.Text`, `.Indicators`, `.Calendar`, `.Tax`, and `System.Globalization` where `CultureInfo` appears).

`tests/BotMercati.Tests/Core/ClockTests.cs`:
```csharp
public class ClockTests
{
    [Fact]
    public void FakeClock_AdvanceAndSet_AreUtc()
    {
        var c = new FakeClock(new DateTimeOffset(2026, 11, 30, 8, 0, 0, TimeSpan.Zero));
        c.Advance(TimeSpan.FromMinutes(90));
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 9, 30, 0, TimeSpan.Zero), c.UtcNow);
        c.Set(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.FromHours(1)));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero), c.UtcNow);
        Assert.Equal(TimeSpan.Zero, c.UtcNow.Offset);
        Assert.Equal(TimeSpan.Zero, new SystemClock().UtcNow.Offset);
    }
}
```
`tests/BotMercati.Tests/Core/ItalianNumberTests.cs`:
```csharp
public class ItalianNumberTests
{
    [Theory]
    [InlineData("1.234,56", "1234.56")] [InlineData("0,5", "0.5")] [InlineData("€ 12", "12")]
    [InlineData("-3,2", "-3.2")] [InlineData("12 €", "12")] [InlineData(" 1.000 ", "1000")]
    [InlineData("1234,5", "1234.5")] [InlineData("1.234.567,891", "1234567.891")] [InlineData("-1.234,50\u00A0€", "-1234.50")]
    public void TryParseDecimal_Valid(string text, string expected)
    {
        Assert.True(ItalianNumber.TryParseDecimal(text, out var v));
        Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture), v);
    }
    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("   ")] [InlineData("abc")] [InlineData("€")]
    [InlineData("1,2,3")] [InlineData("12.5")] [InlineData("1.23,4")] [InlineData("1,234.56")] [InlineData("12a")]
    public void TryParseDecimal_Invalid(string? text)
    {
        Assert.False(ItalianNumber.TryParseDecimal(text, out var v));
        Assert.Equal(0m, v);
    }
    [Fact]
    public void Format_ItalianStyle_RoundTrips()
    {
        Assert.Equal("1.234,56 €", ItalianNumber.FormatEur(1234.56m));
        Assert.Equal("0,00 €", ItalianNumber.FormatEur(0m));
        Assert.Equal("-3,20 €", ItalianNumber.FormatEur(-3.2m));
        Assert.Equal("1.234.567,89 €", ItalianNumber.FormatEur(1234567.891m));
        Assert.True(ItalianNumber.TryParseDecimal(ItalianNumber.FormatEur(-1234.5m), out var v));
        Assert.Equal(-1234.50m, v);
        Assert.Equal("12,3%", ItalianNumber.FormatPercent(0.1234));
        Assert.Equal("-5,00%", ItalianNumber.FormatPercent(-0.05, 2));
        Assert.Equal("—", ItalianNumber.FormatPercent(double.NaN));
    }
}
```

- [ ] **Step 5: Run tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~ClockTests|FullyQualifiedName~ItalianNumberTests"`
Expected: FAIL — build error CS0246 (`FakeClock`, `SystemClock`, `ItalianNumber` not found).

- [ ] **Step 6: Implement `Time/Clock.cs` and `Text/ItalianNumber.cs`**

- `FakeClock` stores `t.ToUniversalTime()` and guards reads/writes with a `lock` (Engine tests read it from loop threads). `SystemClock.UtcNow => DateTimeOffset.UtcNow`.
- `TryParseDecimal`: remove every `€`, trim `' '`, `'\t'`, `'\u00A0'`, `'\u202F'`; null/empty → false. Accept only `^[+-]?(?:[0-9]{1,3}(?:\.[0-9]{3})+|[0-9]+)(?:,[0-9]+)?$` (`[0-9]`, not `\d`, which matches non-ASCII digits): `.` is only a thousands separator, so `12.5` is rejected as ambiguous. Then drop `.`, replace `,` with `.`, `decimal.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)`. On any failure `value = 0m`.
- Formatting uses a private static `NumberFormatInfo { NumberDecimalSeparator = ",", NumberGroupSeparator = ".", NumberGroupSizes = [3], NegativeSign = "-" }` (independent of ICU). `FormatEur`: `value.ToString("#,##0.00", nfi) + " €"` (ASCII space). `FormatPercent`: NaN/Infinity → `"—"`; else `(value * 100).ToString("F" + decimals, nfi) + "%"`.

- [ ] **Step 7: Run tests to verify they pass**

Run: `dotnet test --filter "FullyQualifiedName~ClockTests|FullyQualifiedName~ItalianNumberTests"` → Expected: PASS.
Run: `.\build.ps1` → Expected: exit code 0, `Passed!`.

- [ ] **Step 8: Commit**

```powershell
git add .gitignore Directory.Build.props BotMercati.sln build.ps1 src tests
if (Test-Path docs) { git add docs }
git commit -m "chore: scaffold solution, core model types, clock and ItalianNumber"
```

---

### Task 2: Indicators

**Files:**
- Create: `src/BotMercati.Core/Indicators/Indicators.cs`
- Test: `tests/BotMercati.Tests/Core/IndicatorsTests.cs`

**Interfaces:**
- Consumes: `Candle` (Task 1).
- Produces: `static class Indicators` in namespace `BotMercati.Core.Indicators` with exactly the contract signatures (`Sma`, `Ema`, `Rsi(closes, period = 14)`, `Atr(candles, period = 14)` return `double[]` of input length with `double.NaN` warm-up; `Momentum`, `AnnualizedVolatility`, `DrawdownFromMax`, `HighLow`, `Closes`), plus `AverageVolume(candles, lookback)` (spec 9.2 "volume medio", see Contract additions). Warm-up: SMA/EMA first value at index `period-1`, RSI/ATR at index `period`.
- Note for Tasks 7, 10, 11: inside any `BotMercati.Core.*` namespace the identifier `Indicators` resolves to the namespace, not the class. Write `Indicators.Indicators.Sma(...)` or add a file-local `using Ind = BotMercati.Core.Indicators.Indicators;`. Engine and test code can use `using BotMercati.Core.Indicators;` and `Indicators.Sma(...)`.

- [ ] **Step 1: Write the failing tests**

```csharp
public class IndicatorsTests
{
    static void AssertSeries(double?[] expected, double[] actual)   // null = NaN
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
            if (expected[i] is null) Assert.True(double.IsNaN(actual[i]), $"index {i} should be NaN");
            else Assert.Equal(expected[i]!.Value, actual[i], 6);
    }
    static Candle C(int day, double h, double l, double c) =>
        new(new DateTimeOffset(2026, 1, day, 0, 0, 0, TimeSpan.Zero), (decimal)c, (decimal)h, (decimal)l, (decimal)c, 0m);
    [Fact]
    public void Sma_And_Ema_WarmupNaN()
    {
        AssertSeries(new double?[] { null, null, 4, 6, 26.0 / 3 }, Indicators.Sma(new double[] { 2, 4, 6, 8, 12 }, 3));
        AssertSeries(new double?[] { null, null, 4, 6, 9 }, Indicators.Ema(new double[] { 2, 4, 6, 8, 12 }, 3));
        AssertSeries(new double?[] { null, null }, Indicators.Sma(new double[] { 1, 2 }, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => Indicators.Sma(new double[] { 1 }, 0));
    }
    [Fact]
    public void Rsi_Wilder_HandComputed()
    {
        AssertSeries(new double?[] { null, null, null, 75, 100 - 100 / 5.5, 100 - 1300.0 / 31 },
            Indicators.Rsi(new double[] { 10, 11, 10, 12, 13, 12 }, 3));
        Assert.Equal(100, Indicators.Rsi(new double[] { 1, 2, 3, 4, 5 }, 3)[^1], 6);
    }
    [Fact]
    public void Atr_WilderTrueRange_HandComputed()
    {
        var candles = new[] { C(1, 10, 8, 9), C(2, 11, 9, 10), C(3, 14, 12, 13), C(4, 13, 11, 12), C(5, 12, 6, 7), C(6, 9, 8, 8.5) };
        AssertSeries(new double?[] { null, null, null, 8.0 / 3, 34.0 / 9, 86.0 / 27 }, Indicators.Atr(candles, 3));
        Assert.Equal(new double[] { 9, 10, 13, 12, 7, 8.5 }, Indicators.Closes(candles));
        var withVolume = candles.Select((c, i) => c with { Volume = 100m * (i + 1) }).ToList();          // 100 … 600
        Assert.Equal(500, Indicators.AverageVolume(withVolume, 3), 9);                                 // (400 + 500 + 600) / 3
        Assert.Equal(350, Indicators.AverageVolume(withVolume, 20), 9);                                // whole series when shorter
        Assert.True(double.IsNaN(Indicators.AverageVolume(Array.Empty<Candle>(), 20)));
    }
    [Fact]
    public void ScalarIndicators()
    {
        Assert.Equal(0.3, Indicators.Momentum(new double[] { 100, 110, 120, 130 }, 3), 9);
        Assert.True(double.IsNaN(Indicators.Momentum(new double[] { 100, 110, 120, 130 }, 4)));
        Assert.Equal(1.747064, Indicators.AnnualizedVolatility(new double[] { 100, 110, 100, 110, 100 }, 252), 6);
        Assert.True(double.IsNaN(Indicators.AnnualizedVolatility(new double[] { 100, 110 }, 252)));
        Assert.Equal(-0.25, Indicators.DrawdownFromMax(new double[] { 100, 120, 90 }), 9);
        Assert.Equal(0, Indicators.DrawdownFromMax(new double[] { 100, 120 }), 9);
        Assert.Equal((9.0, 3.0), Indicators.HighLow(new double[] { 5, 1, 9, 3, 4 }, 3));
        Assert.Equal((9.0, 1.0), Indicators.HighLow(new double[] { 5, 1, 9, 3, 4 }, 10));
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~IndicatorsTests"`
Expected: FAIL — build error CS0103/CS0246 (`Indicators` not found).

- [ ] **Step 3: Implement `Indicators.cs`**

Pinned choices (bodies otherwise follow from the tests):
- `period < 1` / `lookback < 1` → `ArgumentOutOfRangeException`.
- `Ema`: α = 2/(period+1); value at index `period-1` = SMA of the first `period` values, then `α·x + (1−α)·prev`.
- `Rsi`: changes from index 1; first average gain/loss at index `period` = simple mean of the first `period` gains/losses; then Wilder `avg = (avg·(period−1) + x)/period`; `avgLoss == 0` → 100 (both 0 → 50).
- `Atr`: `TR[i] = max(H−L, |H−C[i−1]|, |L−C[i−1]|)` for i ≥ 1; first ATR at index `period` = mean(TR[1..period]); then Wilder smoothing.
- `Momentum`: `closes[^1] / closes[^(lookback + 1)] - 1`, NaN if `Count < lookback + 1`.
- `AnnualizedVolatility`: over all given closes (callers slice the window), sample stdev (n−1) of `ln(c[i]/c[i−1])` × `Math.Sqrt(periodsPerYear)`; NaN if fewer than 3 closes.
- `DrawdownFromMax`: `last / max − 1`, NaN if empty. `HighLow`: max/min of the last `min(lookback, Count)` values; empty → `(NaN, NaN)`.
- `AverageVolume`: mean of `(double)Volume` over the last `min(lookback, Count)` candles; NaN if empty.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test --filter "FullyQualifiedName~IndicatorsTests"` → Expected: PASS. Then `dotnet test` → Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add src/BotMercati.Core/Indicators/Indicators.cs tests/BotMercati.Tests/Core/IndicatorsTests.cs
git commit -m "feat: indicators (SMA, EMA, Wilder RSI/ATR, momentum, volatility, drawdown)"
```

---

### Task 3: MarketCalendar, holiday tables 2026–2027, settlement

**Files:**
- Create: `src/BotMercati.Core/Calendar/HolidayTables.cs`, `src/BotMercati.Core/Calendar/MarketCalendar.cs`
- Test: `tests/BotMercati.Tests/Core/MarketCalendarTests.cs`

**Interfaces:**
- Consumes: `Venue` (Task 1).
- Produces: `SessionPhase` and `MarketCalendar` exactly as the contract, plus `MarketCalendar.TimeZoneFor(Venue) : TimeZoneInfo` and `HolidayTables` (see Contract additions). `NextOpenUtc` = start of the next Continuous phase strictly after `utcNow`, with `Offset == TimeSpan.Zero` (`null` for Crypto). `LastTradeDateSettlingInYear`: `(BorsaItaliana, 2026)` → 2026-12-29, `(Nyse, 2026)` → 2026-12-30, `(Crypto, 2026)` → 2026-12-31. Task 5 uses `LastTradeDateSettlingInYear`; Task 12 calls `HolidayTables.Override` from config; Task 21 uses `HolidayTables.Holidays` for `/api/stocks/calendar`.

- [ ] **Step 1: Write the failing tests**

```csharp
public class MarketCalendarTests
{
    static DateTimeOffset T(string iso) => DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture);
    static DateOnly D(string iso) => DateOnly.Parse(iso, CultureInfo.InvariantCulture);
    [Theory]
    [InlineData(Venue.BorsaItaliana, "2026-04-06", false)] [InlineData(Venue.BorsaItaliana, "2026-04-07", true)]
    [InlineData(Venue.BorsaItaliana, "2026-12-24", false)] [InlineData(Venue.BorsaItaliana, "2026-12-31", false)]
    [InlineData(Venue.BorsaItaliana, "2026-12-26", false)] [InlineData(Venue.BorsaItaliana, "2027-03-29", false)]
    [InlineData(Venue.Nyse, "2026-06-19", false)] [InlineData(Venue.Nyse, "2026-12-31", true)]
    [InlineData(Venue.Nyse, "2027-07-05", false)] [InlineData(Venue.Nyse, "2027-12-24", false)]
    [InlineData(Venue.Crypto, "2026-12-25", true)]
    public void IsTradingDay_UsesTables(Venue venue, string date, bool expected) =>
        Assert.Equal(expected, MarketCalendar.IsTradingDay(venue, D(date)));
    [Theory]
    [InlineData(Venue.BorsaItaliana, "2026-12-23T07:29:00+01:00", SessionPhase.Closed)]
    [InlineData(Venue.BorsaItaliana, "2026-12-23T07:30:00+01:00", SessionPhase.OpeningAuction)]
    [InlineData(Venue.BorsaItaliana, "2026-12-23T09:00:00+01:00", SessionPhase.Continuous)]
    [InlineData(Venue.BorsaItaliana, "2026-12-23T17:30:00+01:00", SessionPhase.ClosingAuction)]
    [InlineData(Venue.BorsaItaliana, "2026-12-23T17:35:00+01:00", SessionPhase.Closed)]
    [InlineData(Venue.BorsaItaliana, "2026-12-23T18:00:00+01:00", SessionPhase.AfterHours)]
    [InlineData(Venue.BorsaItaliana, "2026-12-23T20:30:00+01:00", SessionPhase.Closed)]
    [InlineData(Venue.BorsaItaliana, "2026-12-24T10:00:00+01:00", SessionPhase.Closed)]
    [InlineData(Venue.Nyse, "2026-12-23T04:00:00-05:00", SessionPhase.PreMarket)]
    [InlineData(Venue.Nyse, "2026-12-23T09:30:00-05:00", SessionPhase.Continuous)]
    [InlineData(Venue.Nyse, "2026-12-23T16:00:00-05:00", SessionPhase.AfterHours)]
    [InlineData(Venue.Nyse, "2026-12-23T20:00:00-05:00", SessionPhase.Closed)]
    [InlineData(Venue.Nyse, "2026-11-27T12:59:00-05:00", SessionPhase.Continuous)]
    [InlineData(Venue.Nyse, "2026-11-27T13:00:00-05:00", SessionPhase.AfterHours)]   // early close
    [InlineData(Venue.Nyse, "2026-11-27T17:00:00-05:00", SessionPhase.Closed)]
    [InlineData(Venue.Nyse, "2026-11-26T11:00:00-05:00", SessionPhase.Closed)]       // Thanksgiving
    [InlineData(Venue.Crypto, "2026-12-25T03:00:00+00:00", SessionPhase.Open24h)]
    public void GetPhase_LocalSessionTables(Venue venue, string at, SessionPhase expected) =>
        Assert.Equal(expected, MarketCalendar.GetPhase(venue, T(at)));
    // US DST 2026-03-08 .. 2026-11-01, EU DST 2026-03-29 .. 2026-10-25
    [Theory]
    [InlineData("2026-03-16T15:00:00+01:00", SessionPhase.Continuous)]   // 10:00 New York
    [InlineData("2026-03-30T15:00:00+02:00", SessionPhase.PreMarket)]    // 09:00 New York
    [InlineData("2026-10-26T15:00:00+01:00", SessionPhase.Continuous)]   // 10:00 New York
    [InlineData("2026-11-02T15:00:00+01:00", SessionPhase.PreMarket)]    // 09:00 New York
    public void Nyse_SeenFromRome_DstMismatchWeeks(string romeTime, SessionPhase expected) =>
        Assert.Equal(expected, MarketCalendar.GetPhase(Venue.Nyse, T(romeTime)));
    [Fact]
    public void NextOpenUtc_SkipsHolidaysAndWeekends()
    {
        var milan = MarketCalendar.NextOpenUtc(Venue.BorsaItaliana, T("2026-12-23T19:00:00+01:00"));
        Assert.Equal(T("2026-12-28T09:00:00+01:00"), milan);
        Assert.Equal(TimeSpan.Zero, milan!.Value.Offset);
        Assert.Equal(T("2026-11-27T09:30:00-05:00"), MarketCalendar.NextOpenUtc(Venue.Nyse, T("2026-11-26T10:00:00-05:00")));
        Assert.Equal(T("2026-12-24T09:30:00-05:00"), MarketCalendar.NextOpenUtc(Venue.Nyse, T("2026-12-23T10:00:00-05:00")));
        Assert.Null(MarketCalendar.NextOpenUtc(Venue.Crypto, T("2026-12-23T10:00:00+00:00")));
    }
    [Theory]
    [InlineData(Venue.BorsaItaliana, "2027-10-08", "2027-10-12")]   // T+2
    [InlineData(Venue.BorsaItaliana, "2027-10-11", "2027-10-12")]   // T+1 from 2027-10-11
    [InlineData(Venue.BorsaItaliana, "2026-12-29", "2026-12-31")]   // TARGET2 open on 31/12 although Borsa is closed
    [InlineData(Venue.BorsaItaliana, "2026-12-30", "2027-01-04")]
    [InlineData(Venue.Nyse, "2026-12-31", "2027-01-04")]
    [InlineData(Venue.Crypto, "2026-12-31", "2026-12-31")]
    public void SettlementDate_ByVenue(Venue venue, string trade, string expected) =>
        Assert.Equal(D(expected), MarketCalendar.SettlementDate(venue, D(trade)));
    [Theory]
    [InlineData(Venue.BorsaItaliana, 2026, "2026-12-29")] [InlineData(Venue.Nyse, 2026, "2026-12-30")]
    [InlineData(Venue.Crypto, 2026, "2026-12-31")] [InlineData(Venue.BorsaItaliana, 2027, "2027-12-30")]
    public void LastTradeDateSettlingInYear_ByVenue(Venue venue, int year, string expected) =>
        Assert.Equal(D(expected), MarketCalendar.LastTradeDateSettlingInYear(venue, year));
    [Fact]
    public void LocalDate_PerVenueTimeZone()
    {
        Assert.Equal(D("2026-12-30"), MarketCalendar.LocalDate(Venue.Nyse, T("2026-12-31T03:00:00Z")));
        Assert.Equal(D("2027-01-01"), MarketCalendar.LocalDate(Venue.Crypto, T("2026-12-31T23:30:00Z")));
        Assert.Equal(D("2026-12-31"), MarketCalendar.LocalDate(Venue.BorsaItaliana, T("2026-12-31T22:59:00Z")));
    }
    [Fact]
    public void HolidayOverride_FromConfig()
    {
        var day = D("2030-01-02");   // Wednesday, year without built-in table
        Assert.False(HolidayTables.HasTable(Venue.BorsaItaliana, 2030));
        Assert.True(MarketCalendar.IsTradingDay(Venue.BorsaItaliana, day));
        try
        {
            HolidayTables.Override(Venue.BorsaItaliana, 2030, new[] { day });
            Assert.True(HolidayTables.HasTable(Venue.BorsaItaliana, 2030));
            Assert.False(MarketCalendar.IsTradingDay(Venue.BorsaItaliana, day));
        }
        finally { HolidayTables.ResetOverrides(); }
        Assert.True(MarketCalendar.IsTradingDay(Venue.BorsaItaliana, day));
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~MarketCalendarTests"`
Expected: FAIL — build error CS0246 (`MarketCalendar`, `SessionPhase`, `HolidayTables` not found).

- [ ] **Step 3: Implement `HolidayTables.cs`**

Signatures in Contract additions. Built-in full-day closures:
- BorsaItaliana 2026: 01-01, 04-03, 04-06, 05-01, 12-24, 12-25, 12-31. 2027: 01-01, 03-26, 03-29, 12-24, 12-31, with the comment `// 2027-12-24 and 2027-12-31: verify on borsaitaliana.it (2027 calendar not yet published); overridable from config`.
- Nyse 2026: 01-01, 01-19, 02-16, 04-03, 05-25, 06-19, 07-03, 09-07, 11-26, 12-25; early close 13:00 on 2026-11-27 and 2026-12-24. 2027: 01-01, 01-18, 02-15, 03-26, 05-31, 06-18, 07-05, 09-06, 11-25, 12-24; early close 13:00 on 2027-11-26.
- Settlement calendar for BorsaItaliana = TARGET2/T2S closing days: 2026: 01-01, 04-03, 04-06, 05-01, 12-25; 2027: 01-01, 03-26, 03-29. Expose `internal static bool IsSettlementHoliday(Venue venue, DateOnly date)` (BorsaItaliana → TARGET2 table, Nyse → NYSE holidays, Crypto → false).
- Overrides live in a `ConcurrentDictionary<(Venue, int), ...>` consulted before the built-ins; `Override` replaces that year's holidays and early closes. Years without a table → weekends only (`HasTable` false). Crypto → no holidays.

- [ ] **Step 4: Implement `MarketCalendar.cs`**

- `TimeZoneFor`: `"Europe/Rome"` (BorsaItaliana, Crypto) / `"America/New_York"` (Nyse), resolved once with `TimeZoneInfo.FindSystemTimeZoneById`; on `TimeZoneNotFoundException`, use `TimeZoneInfo.TryConvertIanaIdToWindowsId` and look up the Windows id.
- `LocalDate`: date part of `TimeZoneInfo.ConvertTime(utc, TimeZoneFor(venue))`.
- `IsTradingDay`: Crypto → true; Saturday/Sunday → false; otherwise the date must not be in `HolidayTables.Holidays`.
- `GetPhase`: Crypto → `Open24h`; non-trading local day → `Closed`; otherwise local time in half-open intervals `[start, end)`:
  - BorsaItaliana: 07:30–09:00 `OpeningAuction`, 09:00–17:30 `Continuous`, 17:30–17:35 `ClosingAuction`, 18:00–20:30 `AfterHours`, else `Closed`.
  - Nyse: 04:00–09:30 `PreMarket`, 09:30–close `Continuous`, close–(close + 4 h) `AfterHours`, else `Closed`; close = 16:00, or `HolidayTables.EarlyClose` (13:00, after-hours then 13:00–17:00).
- `NextOpenUtc`: Crypto → null; scan local dates from `LocalDate(venue, utcNow)` for at most 15 days; return the first trading day's continuous start (09:00 Rome / 09:30 New York), converted with `TimeZoneInfo.ConvertTimeToUtc`, that is `> utcNow`, as `new DateTimeOffset(utc, TimeSpan.Zero)`.
- `SettlementDate`: business days n = Crypto 0, Nyse 1, BorsaItaliana 2 if `tradeDate < 2027-10-11` else 1; step forward one day at a time skipping weekends and `HolidayTables.IsSettlementHoliday`. No check that `tradeDate` is a trading day.
- `LastTradeDateSettlingInYear`: walk back from 31 Dec of `year`; return the first date with `IsTradingDay` and `SettlementDate(...).Year == year`.

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test --filter "FullyQualifiedName~MarketCalendarTests"` → Expected: PASS. Then `dotnet test` → Expected: PASS.

- [ ] **Step 6: Commit**

```powershell
git add src/BotMercati.Core/Calendar tests/BotMercati.Tests/Core/MarketCalendarTests.cs
git commit -m "feat: market calendars 2026-2027 with sessions, DST and settlement dates"
```

---

### Task 4: TaxRates and cost ledgers (weighted average, LIFO)

**Files:**
- Create: `src/BotMercati.Core/Tax/TaxRates.cs` (also holds enums `TaxRegime`, `CostMethod`, `Basket`), `src/BotMercati.Core/Tax/CostLedgers.cs`
- Test: `tests/BotMercati.Tests/Core/TaxRatesTests.cs`, `tests/BotMercati.Tests/Core/CostLedgerTests.cs`

**Interfaces:**
- Consumes: `TaxCategory`, `MarketKind` (Task 1).
- Produces (namespace `BotMercati.Core.Tax`): `TaxRegime`, `CostMethod`, `Basket`, `TaxRates.RateFor/TaxableShare/BasketFor/AnnualStampDuty` exactly as the contract, plus `TaxRates.FeesDeductible(TaxCategory) : bool` and `TaxRates.FirstCryptoLossYear = 2023`; `ICostLedger`, `WeightedAverageLedger`, `LifoLedger`, `CostLedgerFactory.Create/MethodFor`. `ICostLedger.Sell` returns the EUR cost basis of the sold quantity; throws `InvalidOperationException` when selling more than `Quantity` (state unchanged) and `ArgumentOutOfRangeException` for quantity ≤ 0. Used by Tasks 5, 10, 17, 19.

- [ ] **Step 1: Write the failing tests**

`TaxRatesTests.cs`:
```csharp
public class TaxRatesTests
{
    [Fact]
    public void Rates_Shares_Baskets_Fees_Duties()
    {
        var d = new DateOnly(2026, 6, 1);
        Assert.Equal(0.26m, TaxRates.RateFor(TaxCategory.Financial, d));
        Assert.Equal(0.26m, TaxRates.RateFor(TaxCategory.Fund, d));
        Assert.Equal(0.26m, TaxRates.RateFor(TaxCategory.EmtEuro, d));
        Assert.Equal(0.125m, TaxRates.RateFor(TaxCategory.GovBond, d));
        Assert.Equal(0.26m, TaxRates.RateFor(TaxCategory.Crypto, new DateOnly(2025, 12, 31)));
        Assert.Equal(0.33m, TaxRates.RateFor(TaxCategory.Crypto, new DateOnly(2026, 1, 1)));
        Assert.Equal(0.4808m, TaxRates.TaxableShare(TaxCategory.GovBond));
        Assert.Equal(1m, TaxRates.TaxableShare(TaxCategory.Financial));
        Assert.Equal(Basket.Financial, TaxRates.BasketFor(TaxCategory.GovBond));
        Assert.Null(TaxRates.BasketFor(TaxCategory.Fund));
        Assert.Equal(Basket.Crypto, TaxRates.BasketFor(TaxCategory.EmtEuro));
        Assert.True(TaxRates.FeesDeductible(TaxCategory.Fund));
        Assert.False(TaxRates.FeesDeductible(TaxCategory.Crypto));
        Assert.Equal(0.002m, TaxRates.AnnualStampDuty(MarketKind.Stock));
        Assert.Equal(0.002m, TaxRates.AnnualStampDuty(MarketKind.Crypto));
    }
}
```
`CostLedgerTests.cs`:
```csharp
public class CostLedgerTests
{
    static readonly DateTimeOffset T0 = new(2026, 1, 10, 9, 0, 0, TimeSpan.Zero);
    static DateTimeOffset Y(int year) => new(year, 3, 1, 0, 0, 0, TimeSpan.Zero);
    [Fact]
    public void SpecExample_AverageGain300_LifoLossMinus200()
    {
        var avg = new WeightedAverageLedger(); avg.Buy(T0, 100m, 1000m); avg.Buy(T0.AddDays(1), 100m, 2000m);
        var lifo = new LifoLedger(); lifo.Buy(T0, 100m, 1000m); lifo.Buy(T0.AddDays(1), 100m, 2000m);
        var avgCost = avg.Sell(T0.AddDays(2), 100m);
        var lifoCost = lifo.Sell(T0.AddDays(2), 100m);
        Assert.Equal(1500m, avgCost); Assert.Equal(300m, 100m * 18m - avgCost);
        Assert.Equal(2000m, lifoCost); Assert.Equal(-200m, 100m * 18m - lifoCost);
        Assert.Equal(100m, avg.Quantity);
        Assert.Equal(1500m, avg.Sell(T0.AddDays(3), 100m)); Assert.Equal(0m, avg.Quantity);
        Assert.Equal(1000m, lifo.Sell(T0.AddDays(3), 100m));
    }
    [Fact]
    public void Crypto_LifoGain10000_AverageGain30000()
    {
        var lifo = new LifoLedger(); lifo.Buy(Y(2021), 1m, 20000m); lifo.Buy(Y(2025), 1m, 60000m);
        var avg = new WeightedAverageLedger(); avg.Buy(Y(2021), 1m, 20000m); avg.Buy(Y(2025), 1m, 60000m);
        Assert.Equal(10000m, 70000m - lifo.Sell(Y(2026), 1m));
        Assert.Equal(30000m, 70000m - avg.Sell(Y(2026), 1m));
    }
    [Fact]
    public void Lifo_PartialLots_OrderedByBuyTime()
    {
        var l = new LifoLedger(); l.Buy(T0, 10m, 10m); l.Buy(T0.AddDays(1), 5m, 10m);
        Assert.Equal(13m, l.Sell(T0.AddDays(2), 8m));
        Assert.Equal(7m, l.Quantity);
        var o = new LifoLedger(); o.Buy(Y(2025), 1m, 60000m); o.Buy(Y(2021), 1m, 20000m);   // recorded out of order
        Assert.Equal(60000m, o.Sell(Y(2026), 1m));
    }
    [Fact]
    public void SellingMoreThanHeld_Throws_StateUnchanged()
    {
        foreach (var l in new ICostLedger[] { new WeightedAverageLedger(), new LifoLedger() })
        {
            l.Buy(T0, 1m, 100m);
            Assert.Throws<InvalidOperationException>(() => l.Sell(T0.AddDays(1), 1.5m));
            Assert.Equal(1m, l.Quantity);
            Assert.Throws<ArgumentOutOfRangeException>(() => l.Sell(T0.AddDays(1), 0m));
        }
    }
    [Fact]
    public void Factory_MethodForRegimeAndCategory()
    {
        Assert.Equal(CostMethod.WeightedAverage, CostLedgerFactory.MethodFor(TaxRegime.Amministrato, TaxCategory.Financial));
        Assert.Equal(CostMethod.Lifo, CostLedgerFactory.MethodFor(TaxRegime.Dichiarativo, TaxCategory.Crypto));
        Assert.Equal(CostMethod.Lifo, CostLedgerFactory.MethodFor(TaxRegime.Dichiarativo, TaxCategory.Financial));
        Assert.Equal(CostMethod.WeightedAverage, CostLedgerFactory.MethodFor(TaxRegime.Dichiarativo, TaxCategory.Fund));
        Assert.IsType<LifoLedger>(CostLedgerFactory.Create(CostMethod.Lifo));
        Assert.IsType<WeightedAverageLedger>(CostLedgerFactory.Create(CostMethod.WeightedAverage));
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~TaxRatesTests|FullyQualifiedName~CostLedgerTests"`
Expected: FAIL — build error CS0246 (`TaxRates`, `LifoLedger`, … not found).

- [ ] **Step 3: Implement `TaxRates.cs`**

Financial/Fund/EmtEuro 0.26m; GovBond 0.125m (effective rate on the gross gain: 26% on 48.08%); Crypto 0.26m if `realizationDate < 2026-01-01` else 0.33m. `TaxableShare`: GovBond 0.4808m, others 1m. `BasketFor`: Financial/GovBond → Financial; Crypto/EmtEuro → Crypto (comment: EMT basket uncertain, verify); Fund → null. `FeesDeductible`: false for Crypto and EmtEuro, true otherwise. `AnnualStampDuty`: 0.002m for both. `public const int FirstCryptoLossYear = 2023;`. One `switch` per method under the comment `// tabella aliquote: aggiornare con le leggi di bilancio`.

- [ ] **Step 4: Implement `CostLedgers.cs`**

- `WeightedAverageLedger`: `Quantity` + `TotalCost`; `Sell` returns `TotalCost * q / Quantity` (no rounding) and subtracts it; when `Quantity` reaches 0, `TotalCost = 0`.
- `LifoLedger`: lots (time, qty, cost) consumed from the latest buy time (ties: latest inserted); a partial lot is costed pro rata.
- Both validate before mutating: oversell → `InvalidOperationException("Quantità venduta superiore a quella posseduta")`; q ≤ 0 or cost < 0 → `ArgumentOutOfRangeException`.
- `CostLedgerFactory.MethodFor`: Fund → WeightedAverage; Amministrato → WeightedAverage; Dichiarativo → Lifo. `Create` maps the enum.

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test --filter "FullyQualifiedName~TaxRatesTests|FullyQualifiedName~CostLedgerTests"` → Expected: PASS. Then `dotnet test` → Expected: PASS.

- [ ] **Step 6: Commit**

```powershell
git add src/BotMercati.Core/Tax/TaxRates.cs src/BotMercati.Core/Tax/CostLedgers.cs tests/BotMercati.Tests/Core/TaxRatesTests.cs tests/BotMercati.Tests/Core/CostLedgerTests.cs
git commit -m "feat: Italian tax rates and weighted-average/LIFO cost ledgers"
```

---

### Task 5: TaxLedger and TaxSummaryBuilder

**Files:**
- Create: `src/BotMercati.Core/Tax/TaxLedger.cs` (`Realization`, `CarriedLoss`, `TaxOutcome`, `TaxLedger`), `src/BotMercati.Core/Tax/TaxSummary.cs` (`TaxSummary`, `TaxSummaryBuilder`)
- Test: `tests/BotMercati.Tests/Core/TaxLedgerTests.cs`, `tests/BotMercati.Tests/Core/TaxSummaryBuilderTests.cs`

**Interfaces:**
- Consumes: `TaxRates.*` incl. `FeesDeductible` and `FirstCryptoLossYear`, `Basket`, `TaxRegime` (Task 4); `MarketCalendar.LastTradeDateSettlingInYear` (Task 3); `TaxCategory`, `MarketKind`, `Venue` (Task 1).
- Produces: `Realization`, `CarriedLoss`, `TaxOutcome`, `TaxLedger`, `TaxSummary`, `TaxSummaryBuilder.Build` exactly as the contract. Behaviour Tasks 10, 19 and 21 rely on: amounts rounded to cents (`MidpointRounding.AwayFromZero`); `Record` requires non-decreasing `Date` (else `ArgumentException`); in Amministrato `TaxEur` is the tax withheld on that realization; in Dichiarativo `TaxEur` is the change of `TaxForYear(r.Date.Year)` caused by the record (negative when a loss lowers the year's tax), so in both regimes a year's `TaxEur` values sum to `TaxForYear(year)`. The constructor throws `ArgumentException` for a Crypto opening loss with `YearRealized < 2023` or a negative `RemainingEur`.

- [ ] **Step 1: Write the failing TaxLedger tests**

```csharp
public class TaxLedgerTests
{
    static Realization R(TaxCategory c, string date, decimal proceeds, decimal cost, decimal fees = 0m) =>
        new("X", c, DateOnly.Parse(date, CultureInfo.InvariantCulture), proceeds, cost, fees);
    static TaxLedger Amm(params CarriedLoss[] l) => new(TaxRegime.Amministrato, l);
    static TaxLedger Dich(params CarriedLoss[] l) => new(TaxRegime.Dichiarativo, l);
    [Fact]
    public void Fund_GainTaxed26WithoutLosses_LossGoesToFinancialBasket()
    {
        var l = Amm(new CarriedLoss(Basket.Financial, 2025, 1000m));
        var g = l.Record(R(TaxCategory.Fund, "2026-03-10", 2000m, 1000m));
        Assert.Equal(1000m, g.GainEur); Assert.Equal(1000m, g.TaxableEur); Assert.Equal(260m, g.TaxEur); Assert.Equal(0m, g.LossUsedEur);
        Assert.Equal(1000m, Assert.Single(l.Losses).RemainingEur);
        Assert.Equal(500m, l.Record(R(TaxCategory.Fund, "2026-03-11", 1000m, 1500m)).LossAddedEur);
        Assert.Contains(new CarriedLoss(Basket.Financial, 2026, 500m), l.Losses);
    }
    [Fact]
    public void GovBond_Gain1000_Taxable480_80_Tax125_Loss1000_Adds480_80()
    {
        var l = Amm();
        var g = l.Record(R(TaxCategory.GovBond, "2026-03-10", 11000m, 10000m));
        Assert.Equal(1000m, g.GainEur); Assert.Equal(480.80m, g.TaxableEur); Assert.Equal(125.00m, g.TaxEur);
        Assert.Equal(480.80m, l.Record(R(TaxCategory.GovBond, "2026-03-11", 9000m, 10000m)).LossAddedEur);
        Assert.Equal(480.80m, Assert.Single(l.Losses).RemainingEur);
    }
    [Fact]
    public void Fees_IgnoredForCrypto_ReduceFinancialGain()
    {
        var c = Dich().Record(R(TaxCategory.Crypto, "2026-05-04", 1000m, 500m, 10m));
        Assert.Equal(500m, c.GainEur); Assert.Equal(165.00m, c.TaxEur);
        var f = Amm().Record(R(TaxCategory.Financial, "2026-05-04", 1000m, 500m, 10m));
        Assert.Equal(490m, f.GainEur); Assert.Equal(127.40m, f.TaxEur);
    }
    [Fact]
    public void Crypto_26In2025_33In2026_EmtEuro26()
    {
        var l = Dich();
        Assert.Equal(260m, l.Record(R(TaxCategory.Crypto, "2025-12-31", 2000m, 1000m)).TaxEur);
        Assert.Equal(330m, l.Record(R(TaxCategory.Crypto, "2026-01-01", 2000m, 1000m)).TaxEur);
        Assert.Equal(260m, l.Record(R(TaxCategory.EmtEuro, "2026-06-01", 2000m, 1000m)).TaxEur);
        Assert.Equal(260m, l.TaxForYear(2025)); Assert.Equal(590m, l.TaxForYear(2026));
    }
    [Fact]
    public void Amministrato_Chronological_LossOffsetsOnlyLaterGains()
    {
        var gainFirst = Amm();
        Assert.Equal(780m, gainFirst.Record(R(TaxCategory.Financial, "2026-03-10", 13000m, 10000m)).TaxEur);
        var loss = gainFirst.Record(R(TaxCategory.Financial, "2026-11-10", 7000m, 10000m));
        Assert.Equal(0m, loss.TaxEur); Assert.Equal(3000m, loss.LossAddedEur);
        Assert.Equal(780m, gainFirst.TaxForYear(2026));
        Assert.Equal(new CarriedLoss(Basket.Financial, 2026, 3000m), Assert.Single(gainFirst.Losses));

        var lossFirst = Amm();
        lossFirst.Record(R(TaxCategory.Financial, "2026-03-10", 7000m, 10000m));
        var g = lossFirst.Record(R(TaxCategory.Financial, "2026-11-10", 13000m, 10000m));
        Assert.Equal(3000m, g.LossUsedEur); Assert.Equal(0m, g.TaxEur);
        Assert.Equal(0m, lossFirst.TaxForYear(2026)); Assert.Empty(lossFirst.Losses);
    }
    [Fact]
    public void Dichiarativo_AnnualNetting_SameYear_TaxZero()
    {
        var l = Dich();
        Assert.Equal(780m, l.Record(R(TaxCategory.Financial, "2026-03-10", 13000m, 10000m)).TaxEur);
        Assert.Equal(-780m, l.Record(R(TaxCategory.Financial, "2026-11-10", 7000m, 10000m)).TaxEur);
        Assert.Equal(0m, l.TaxForYear(2026)); Assert.Empty(l.Losses);
    }
    [Theory]
    [InlineData(TaxRegime.Amministrato)] [InlineData(TaxRegime.Dichiarativo)]
    public void Losses_UsableThroughYearPlus4_ThenDropped(TaxRegime regime)
    {
        var expired = new TaxLedger(regime, new[] { new CarriedLoss(Basket.Financial, 2021, 1000m) });
        expired.Record(R(TaxCategory.Financial, "2026-02-02", 2000m, 1000m));
        Assert.Equal(260m, expired.TaxForYear(2026)); Assert.Empty(expired.Losses);
        var valid = new TaxLedger(regime, new[] { new CarriedLoss(Basket.Financial, 2022, 1000m) });
        valid.Record(R(TaxCategory.Financial, "2026-02-02", 2000m, 1000m));
        Assert.Equal(0m, valid.TaxForYear(2026)); Assert.Empty(valid.Losses);
    }
    [Fact]
    public void OldestLossesUsedFirst()
    {
        var l = Amm(new CarriedLoss(Basket.Financial, 2025, 500m), new CarriedLoss(Basket.Financial, 2023, 500m));
        var o = l.Record(R(TaxCategory.Financial, "2026-02-02", 1600m, 1000m));
        Assert.Equal(600m, o.LossUsedEur); Assert.Equal(0m, o.TaxEur);
        Assert.Equal(new CarriedLoss(Basket.Financial, 2025, 400m), Assert.Single(l.Losses));
    }
    [Fact]
    public void CryptoLossesBefore2023_Rejected()
    {
        Assert.Throws<ArgumentException>(() => Dich(new CarriedLoss(Basket.Crypto, 2022, 100m)));
        Assert.Single(Dich(new CarriedLoss(Basket.Financial, 2022, 100m)).Losses);
        var l = Dich();
        Assert.Equal(0m, l.Record(R(TaxCategory.Crypto, "2022-06-01", 500m, 1000m)).LossAddedEur);
        Assert.Empty(l.Losses);
    }
    [Theory]
    [InlineData(TaxRegime.Amministrato)] [InlineData(TaxRegime.Dichiarativo)]
    public void Baskets_NeverOffsetEachOther(TaxRegime regime)
    {
        var a = new TaxLedger(regime, new[] { new CarriedLoss(Basket.Financial, 2024, 1000m) });
        a.Record(R(TaxCategory.Crypto, "2026-03-10", 2000m, 1000m));
        Assert.Equal(330m, a.TaxForYear(2026));
        var b = new TaxLedger(regime, new[] { new CarriedLoss(Basket.Crypto, 2024, 1000m) });
        b.Record(R(TaxCategory.Financial, "2026-03-10", 2000m, 1000m));
        Assert.Equal(260m, b.TaxForYear(2026));
    }
    [Fact]
    public void ExpiringAtEndOf_AndChronologicalOrder()
    {
        var l = Amm(new CarriedLoss(Basket.Financial, 2022, 500m), new CarriedLoss(Basket.Crypto, 2024, 300m));
        Assert.Equal(new CarriedLoss(Basket.Financial, 2022, 500m), Assert.Single(l.ExpiringAtEndOf(2026)));
        Assert.Equal(new CarriedLoss(Basket.Crypto, 2024, 300m), Assert.Single(l.ExpiringAtEndOf(2028)));
        l.Record(R(TaxCategory.Crypto, "2026-05-04", 1100m, 1000m));
        Assert.Throws<ArgumentException>(() => l.Record(R(TaxCategory.Crypto, "2026-04-01", 1100m, 1000m)));
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~TaxLedgerTests"`
Expected: FAIL — build error CS0246 (`TaxLedger`, `Realization`, `CarriedLoss` not found).

- [ ] **Step 3: Implement `TaxLedger.cs`**

Records exactly as the contract. `Round(x) = Math.Round(x, 2, MidpointRounding.AwayFromZero)`. Per realization:
- `gain = Round(ProceedsEur − CostEur − (FeesDeductible(cat) ? FeesEur : 0))`; `share = TaxableShare(cat)`; `k = RateFor(cat, Date) / share` (tax per taxable euro; GovBond: 480.80 × 0.125 / 0.4808 = 125.00).
- Loss basket = `BasketFor(cat) ?? Basket.Financial` (Fund losses). A Crypto-basket loss with `Date.Year < FirstCryptoLossYear` is not carried (`LossAddedEur = 0`).
- Losses merge per `(Basket, YearRealized)`; entries that reach 0 are removed. A loss is usable in year y when `YearRealized ≤ y ≤ LastUsableYear`, oldest `YearRealized` first.

Amministrato `Record`: drop losses with `LastUsableYear < Date.Year`. Fund gain → `TaxableEur = gain`, `TaxEur = Round(gain × 0.26)`, no losses used. Other gain → `T = Round(gain × share)`, use usable losses of its basket up to T, `TaxEur = Round((T − used) × k)`. Loss → `LossAddedEur = Round(−gain × share)` with `YearRealized = Date.Year`, `TaxEur = 0`. `TaxForYear(y)` = sum of `TaxEur` of the records dated in y.

Dichiarativo: keep the records; `Losses` and `TaxForYear` come from a pure replay (queries never mutate). `Record` returns `GainEur`, `TaxableEur = gain > 0 ? Round(gain × share) : 0`, `TaxEur = TaxForYear(y)` after minus before, `LossUsedEur = 0`, `LossAddedEur = Round(−gain × share)` for a carriable loss (else 0). Replay:
```text
carried = copy of opening losses
for y = first record year .. targetYear:
    drop carried with LastUsableYear < y
    taxY = Σ Round(gain × 0.26) over Fund gains in y
    for each basket b:
        gains = records in y with basket b and gain > 0, in record order, as (T = Round(gain × share), k)
        sameL = Σ Round(−gain × share) over carriable losses in y whose loss basket is b
        offset gains in order with sameL, then with carried losses of b usable in y, oldest first
        taxY += Σ Round(T_remaining × k)
        if sameL has a leftover: carried.Add((b, y, leftover))   // added after offsetting, never reused in y
    taxByYear[y] = taxY
```
`TaxForYear(y)` = `taxByYear[y]`, 0 when y has no records; `Losses` = `carried` after replaying through the last record year (the opening losses when there are no records).
`ExpiringAtEndOf(year)` = `Losses` with `LastUsableYear == year` and `RemainingEur > 0`. `Note` is Italian free text, not asserted (e.g. `"Reddito di capitale (ETF/fondi): non compensabile"`, `"Minusvalenza nello zainetto, utilizzabile fino al {LastUsableYear}"`, `"Dichiarativo: compensazione sul saldo annuo"`).

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test --filter "FullyQualifiedName~TaxLedgerTests"` → Expected: PASS (13 cases).

- [ ] **Step 5: Write the failing TaxSummaryBuilder tests**

```csharp
public class TaxSummaryBuilderTests
{
    [Fact]
    public void Build_SumsLedgers_SetAsideDichiarativo_DutiesAndYearEndDates()
    {
        var amm = new TaxLedger(TaxRegime.Amministrato);
        amm.Record(new Realization("ENI.MI", TaxCategory.Financial, new DateOnly(2026, 3, 10), 2000m, 1000m, 0m));
        var dich = new TaxLedger(TaxRegime.Dichiarativo, new[] { new CarriedLoss(Basket.Financial, 2022, 200m) });
        dich.Record(new Realization("BTC/EUR", TaxCategory.Crypto, new DateOnly(2026, 4, 10), 2000m, 1000m, 0m));

        var s = TaxSummaryBuilder.Build(2026, new[] { amm, dich }, stockValueEur: 20000m, cryptoValueEur: 10000m);

        Assert.Equal(2026, s.Year);
        Assert.Equal(590m, s.TaxEur);
        Assert.Equal(330m, s.SetAsideEur);
        Assert.Equal(40.00m, s.StampDutyEstimateEur);
        Assert.Equal(20.00m, s.CryptoIcEstimateEur);
        Assert.Equal(new CarriedLoss(Basket.Financial, 2022, 200m), Assert.Single(s.ExpiringThisYear));
        Assert.Contains(new CarriedLoss(Basket.Financial, 2022, 200m), s.Losses);
        Assert.Equal(new DateOnly(2026, 12, 29), s.LastMilanTradeDate);
        Assert.Equal(new DateOnly(2026, 12, 30), s.LastNyseTradeDate);
    }
    [Fact]
    public void Build_ExcludesExpiredLosses()
    {
        var l = new TaxLedger(TaxRegime.Amministrato, new[] { new CarriedLoss(Basket.Financial, 2021, 100m) });
        Assert.Empty(TaxSummaryBuilder.Build(2026, new[] { l }, 0m, 0m).Losses);
    }
}
```

- [ ] **Step 6: Run tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~TaxSummaryBuilderTests"`
Expected: FAIL — build error CS0246 (`TaxSummaryBuilder` not found).

- [ ] **Step 7: Implement `TaxSummary.cs`**

`TaxSummary` record as the contract. `Build`: `TaxEur` = Σ `TaxForYear(year)`; `SetAsideEur` = Σ `TaxForYear(year)` of ledgers with `Regime == Dichiarativo`; `Losses` = all ledgers' `Losses` with `LastUsableYear >= year`; `ExpiringThisYear` = all `ExpiringAtEndOf(year)`; `StampDutyEstimateEur = Round(stockValueEur × AnnualStampDuty(Stock))`; `CryptoIcEstimateEur = Round(cryptoValueEur × AnnualStampDuty(Crypto))`; `LastMilanTradeDate = LastTradeDateSettlingInYear(Venue.BorsaItaliana, year)`; `LastNyseTradeDate = LastTradeDateSettlingInYear(Venue.Nyse, year)`.

- [ ] **Step 8: Run tests to verify they pass**

Run: `dotnet test --filter "FullyQualifiedName~TaxLedgerTests|FullyQualifiedName~TaxSummaryBuilderTests"` → Expected: PASS. Then `dotnet test` → Expected: PASS.

- [ ] **Step 9: Commit**

```powershell
git add src/BotMercati.Core/Tax/TaxLedger.cs src/BotMercati.Core/Tax/TaxSummary.cs tests/BotMercati.Tests/Core/TaxLedgerTests.cs tests/BotMercati.Tests/Core/TaxSummaryBuilderTests.cs
git commit -m "feat: tax ledger with loss baskets, regimes and yearly tax summary"
```

---

## Contract additions (part A1)

```csharp
// ---- BotMercati.Core.Indicators ----
// added member on the contract class Indicators (spec 9.2 "volume medio"):
public static double AverageVolume(IReadOnlyList<Candle> candles, int lookback);        // mean volume of the last min(lookback, Count) candles, NaN if empty

// ---- BotMercati.Core.Calendar ----
public static class HolidayTables {                                                     // new type
  public static IReadOnlyCollection<DateOnly> Holidays(Venue venue, int year);          // full-day closures, sorted; Crypto -> empty
  public static TimeOnly? EarlyClose(Venue venue, DateOnly date);                       // local end of Continuous (NYSE 13:00), else null
  public static bool HasTable(Venue venue, int year);                                   // false -> weekends-only fallback (UI may warn)
  public static void Override(Venue venue, int year, IEnumerable<DateOnly> holidays,
                              IReadOnlyDictionary<DateOnly, TimeOnly>? earlyCloses = null); // from config (Task 12); replaces that year
  public static void ResetOverrides();
}
// added member on the contract class MarketCalendar:
public static TimeZoneInfo TimeZoneFor(Venue venue);                                    // Europe/Rome for BorsaItaliana/Crypto, America/New_York for Nyse

// ---- BotMercati.Core.Tax ----
// added members on the contract class TaxRates:
public static bool FeesDeductible(TaxCategory category);                                // false for Crypto, EmtEuro
public const int FirstCryptoLossYear = 2023;                                            // older Crypto-basket losses rejected / not carried
```

Behaviour notes for consumers (no new signatures):
- `TaxLedger.Record` throws `ArgumentException` when `r.Date` is earlier than the previous record's date: callers (Backtester, StockAdvisor, CsvImport, API) record realizations in chronological order.
- In Dichiarativo, `TaxOutcome.TaxEur` is the change in `TaxForYear` caused by the record and can be negative; `LossUsedEur` is 0 (netting is annual). In both regimes the year's `TaxEur` values sum to `TaxForYear(year)`.
- `MarketCalendar.SettlementDate(BorsaItaliana, …)` counts TARGET2 business days (31/12 is a settlement day although Borsa is closed).
- Inside `BotMercati.Core.*` namespaces the namespace `BotMercati.Core.Indicators` shadows the class: reference it as `Indicators.Indicators.Sma(...)` or via `using Ind = BotMercati.Core.Indicators.Indicators;`.

### Task 6: RiskLimits + RiskManager

**Files:**
- Create: `src/BotMercati.Core/Risk/RiskLimits.cs` (records `RiskLimits`, `RiskContext`, `RiskDecision`)
- Create: `src/BotMercati.Core/Risk/RiskManager.cs`
- Test: `tests/BotMercati.Tests/Core/RiskManagerTests.cs`

**Interfaces:**
Consumes: `OrderRequest`, `OrderSide`, `OrderPurpose`, `Quote` (Task 1).
Produces: `RiskLimits`, `RiskContext`, `RiskDecision` and `RiskManager(RiskLimits)` with `Check`, `MarketableLimitPrice`, `IsAnomalous` and `CheckHaltConditions`, exactly as in the Interface Contract.
- New: `public static bool IsProtective(OrderPurpose purpose)`, true only for `StopExit` and `EmergencyStop`. Tasks 10 and 17 use it.
- `Check` never sets `TriggerHalt`. An allowed decision is `RiskDecision(true, null, false)`.

- [ ] **Step 1: Write the failing tests**

```csharp
using BotMercati.Core.Model;
using BotMercati.Core.Risk;
using Xunit;

namespace BotMercati.Tests.Core;

public class RiskManagerTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    static readonly RiskManager Rm = new(new RiskLimits());
    static RiskContext Ctx() => new(BudgetEur: 10_000m, EquityEur: 10_000m, PeakEquityEur: 10_000m, DayStartEquityEur: 10_000m,
        OrdersToday: 0, PositionValueEurAfterOrder: 500m, Quote: new Quote("BTC/EUR", 100m, 100.5m, 100.2m, Now),
        Now: Now, ClockSkewMs: 0, Halted: false, AnomalyPause: false);
    static OrderRequest Order(OrderPurpose p, OrderSide s, decimal qty = 1m, decimal price = 100.5m) => new("bm-test", "BTC/EUR", s, qty, price, p, "test");

    [Fact] public void Halted_AllowsStopExit_BlocksEntry()
    {
        var ctx = Ctx() with { Halted = true };
        Assert.True(Rm.Check(Order(OrderPurpose.StopExit, OrderSide.Sell), ctx).Allowed);
        Assert.True(Rm.Check(Order(OrderPurpose.EmergencyStop, OrderSide.Sell), ctx).Allowed);
        foreach (var (p, s) in new[] { (OrderPurpose.Entry, OrderSide.Buy), (OrderPurpose.Pac, OrderSide.Buy),
                                       (OrderPurpose.Rebalance, OrderSide.Sell), (OrderPurpose.TakeProfit, OrderSide.Sell) })
        {
            var d = Rm.Check(Order(p, s), ctx);
            Assert.False(d.Allowed); Assert.Contains("bloccato", d.Reason); Assert.False(d.TriggerHalt);
        }
    }
    [Fact] public void OrderValueAboveMax_Refused_ProtectiveExempt()
    {
        Assert.Contains("importo", Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy, qty: 5m), Ctx()).Reason);   // 502,50 €
        Assert.True(Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy, qty: 4.9m), Ctx()).Allowed);              // 492,45 €
        Assert.True(Rm.Check(Order(OrderPurpose.StopExit, OrderSide.Sell, qty: 10m, price: 99.5m), Ctx()).Allowed);
    }
    [Fact] public void PositionWeightAboveMax_RefusesEntryBuy_NotSellsPacRebalance()
    {
        var ctx = Ctx() with { PositionValueEurAfterOrder = 1_001m };
        Assert.Contains("peso", Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy), ctx).Reason);
        Assert.True(Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy), Ctx() with { PositionValueEurAfterOrder = 1_000m }).Allowed);
        Assert.True(Rm.Check(Order(OrderPurpose.TakeProfit, OrderSide.Sell), ctx).Allowed);
        Assert.True(Rm.Check(Order(OrderPurpose.Pac, OrderSide.Buy), ctx).Allowed);
        Assert.True(Rm.Check(Order(OrderPurpose.Rebalance, OrderSide.Buy), ctx).Allowed);
        Assert.Contains("budget", Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy), Ctx() with { BudgetEur = 0m }).Reason);
    }
    [Fact] public void MaxOrdersPerDay_Refused_ProtectiveExempt()
    {
        Assert.False(Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy), Ctx() with { OrdersToday = 10 }).Allowed);
        Assert.True(Rm.Check(Order(OrderPurpose.StopExit, OrderSide.Sell), Ctx() with { OrdersToday = 10 }).Allowed);
        Assert.True(Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy), Ctx() with { OrdersToday = 9 }).Allowed);
    }
    [Fact] public void WideSpread_RefusesNonProtective()
    {
        var ctx = Ctx() with { Quote = new Quote("BTC/EUR", 100m, 101.5m, 100.7m, Now) };   // 1,49 % of mid
        Assert.Contains("spread", Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy, price: 101.5m), ctx).Reason);
        Assert.True(Rm.Check(Order(OrderPurpose.StopExit, OrderSide.Sell, price: 99.5m), ctx).Allowed);
    }
    [Fact] public void StaleQuote_RefusesAllOrders()
    {
        var stale = Ctx() with { Quote = Ctx().Quote with { Time = Now.AddSeconds(-121) } };
        foreach (var p in Enum.GetValues<OrderPurpose>()) Assert.Contains("dati vecchi", Rm.Check(Order(p, OrderSide.Sell), stale).Reason);
        Assert.True(Rm.Check(Order(OrderPurpose.StopExit, OrderSide.Sell), Ctx() with { Quote = Ctx().Quote with { Time = Now.AddSeconds(-120) } }).Allowed);
    }
    [Theory, InlineData(5001L, false), InlineData(-5001L, false), InlineData(5000L, true)]
    public void ClockSkew_RefusesAllOrders(long skewMs, bool allowed)
    {
        var d = Rm.Check(Order(OrderPurpose.EmergencyStop, OrderSide.Sell), Ctx() with { ClockSkewMs = skewMs });
        Assert.Equal(allowed, d.Allowed);
        if (!allowed) Assert.Contains("orologio", d.Reason);
    }
    [Fact] public void AnomalyPause_RefusesNonProtective()
    {
        Assert.Contains("anomal", Rm.Check(Order(OrderPurpose.Entry, OrderSide.Buy), Ctx() with { AnomalyPause = true }).Reason);
        Assert.True(Rm.Check(Order(OrderPurpose.EmergencyStop, OrderSide.Sell), Ctx() with { AnomalyPause = true }).Allowed);
    }
    [Fact] public void DailyLoss_TriggersHalt()
    {
        var d = Rm.CheckHaltConditions(Ctx() with { EquityEur = 9_700m });
        Assert.True(d.TriggerHalt); Assert.False(d.Allowed); Assert.Contains("perdita giornaliera", d.Reason);
        Assert.False(Rm.CheckHaltConditions(Ctx() with { EquityEur = 9_701m }).TriggerHalt);
    }
    [Fact] public void Drawdown_TriggersHalt()
    {
        var ctx = Ctx() with { PeakEquityEur = 11_000m, DayStartEquityEur = 9_600m, EquityEur = 9_500m };   // 11 000 − 15 % of 10 000
        var d = Rm.CheckHaltConditions(ctx);
        Assert.True(d.TriggerHalt); Assert.Contains("drawdown", d.Reason);
        Assert.False(Rm.CheckHaltConditions(ctx with { EquityEur = 9_501m }).TriggerHalt);
    }
    [Fact] public void MarketableLimitPrice_HalfPercentThroughTheBook()
    {
        var q = new Quote("BTC/EUR", 100m, 101m, 100.5m, Now);
        Assert.Equal(99.5m, Rm.MarketableLimitPrice(OrderSide.Sell, q));
        Assert.Equal(101.505m, Rm.MarketableLimitPrice(OrderSide.Buy, q));
    }
    [Fact] public void IsAnomalous_EightPercentWithinFiveMinutes()
    {
        Assert.True(Rm.IsAnomalous(new[] { (Now.AddMinutes(-4), 100m), (Now.AddMinutes(-1), 108m) }, Now));
        Assert.True(Rm.IsAnomalous(new[] { (Now.AddMinutes(-3), 108m), (Now, 100m) }, Now));            // drops count too
        Assert.False(Rm.IsAnomalous(new[] { (Now.AddMinutes(-4), 100m), (Now.AddMinutes(-1), 107.9m) }, Now));
        Assert.False(Rm.IsAnomalous(new[] { (Now.AddMinutes(-6), 100m), (Now, 108m) }, Now));            // outside window
        Assert.True(RiskManager.IsProtective(OrderPurpose.EmergencyStop));
        Assert.False(RiskManager.IsProtective(OrderPurpose.Manual));
    }
}
```

- [ ] **Step 2: Run to verify failure** — `dotnet test --filter "FullyQualifiedName~RiskManagerTests"`. Expected: FAIL — build error CS0246, `RiskManager` / `RiskContext` not found.

- [ ] **Step 3: Implement**

`RiskLimits.cs`: the three contract records verbatim (namespace `BotMercati.Core.Risk`).

`RiskManager.cs`: `public sealed class RiskManager(RiskLimits limits)`, plus `IsProtective`. `Check` returns the first failure, in this order, as `RiskDecision(false, reason, false)`:
1. `ctx.Now − ctx.Quote.Time > MaxDataAgeSeconds` → `$"dati vecchi: quotazione di {age:0} s fa"`. Applies to all orders.
2. `|ClockSkewMs| > MaxClockSkewMs` → `$"orologio sfasato di {skew} ms rispetto all'exchange"`. Applies to all orders.
3. `IsProtective(Purpose)` → allowed. Protective exits skip every check below, so the bot can still exit while halted and can sell a position worth more than 500 €.
4. `Halted` → `"bot bloccato: consentite solo uscite protettive"`.
5. `AnomalyPause` → `"pausa per prezzi anomali"`.
6. `OrdersToday >= MaxOrdersPerDay` → `$"raggiunto il massimo di {MaxOrdersPerDay} ordini oggi"`.
7. `Quantity × LimitPrice > MaxOrderEur` → `$"importo dell'ordine oltre il massimo di {MaxOrderEur} €"`. The limit price is in EUR because pairs are */EUR.
8. Buy whose Purpose is not `Pac`/`Rebalance`:
   - `BudgetEur <= 0` → `"budget del bot non impostato"`.
   - `PositionValueEurAfterOrder / BudgetEur > MaxPositionWeight` → `"peso della posizione oltre il massimo"`.
   - PAC and rebalance weights are the user's explicit allocation (for example, the 60 % target in Task 8), so they are exempt.
9. `(Ask − Bid) / ((Ask + Bid) / 2) > MaxSpread` → `"spread troppo ampio"`.

`CheckHaltConditions` returns the first match:
- `BudgetEur <= 0` → not triggered.
- `DayStartEquityEur > 0 && EquityEur <= DayStartEquityEur × (1 − DailyLossLimit)` → `RiskDecision(false, "limite di perdita giornaliera raggiunto", true)`.
- `EquityEur <= PeakEquityEur − BudgetEur × MaxDrawdown` → `(false, "drawdown massimo raggiunto", true)`.
- Otherwise `(true, null, false)`.

`MarketableLimitPrice`: sell `Bid × (1 − MaxLimitOffset)`, buy `Ask × (1 + MaxLimitOffset)`. It does not round; Task 16 `MarketRules` rounds.

`IsAnomalous` considers only points with `now − AnomalyWindowMinutes <= Time <= now`. It returns false if there are fewer than 2 points or `min <= 0`; otherwise `max / min − 1 >= AnomalyMovePct`.

Task 17 applies `AnomalyPauseMinutes` and the `MaxCryptoShareOfWealth` warning; this class does not enforce either.

- [ ] **Step 4: Run to verify pass** — same filter. Expected: PASS (14 tests).

- [ ] **Step 5: Commit**

```powershell
dotnet test
git add src/BotMercati.Core/Risk tests/BotMercati.Tests/Core/RiskManagerTests.cs
git commit -m "feat(core): risk manager with order limits, halt conditions and anomaly guard"
```

---

### Task 7: ExitRules + TrendAtrStrategy

**Files:**
- Create: `src/BotMercati.Core/Strategies/StrategyTypes.cs` (`MarketSnapshot`, `PortfolioContext`, `SignalAction`, `Signal`, `IStrategy`, `TrendAtrParams`, `PacParams`, `RebalanceParams`, `StrategyConfig`, internal `ParamsHasher`)
- Create: `src/BotMercati.Core/Strategies/ExitRules.cs`, `src/BotMercati.Core/Strategies/TrendAtrStrategy.cs`
- Create: `tests/BotMercati.Tests/Core/SyntheticCandles.cs` (test helper, reused by Tasks 10–11)
- Test: `tests/BotMercati.Tests/Core/ExitRulesTests.cs`, `tests/BotMercati.Tests/Core/TrendAtrStrategyTests.cs`

**Interfaces:**
Consumes: `Indicators.Sma/Rsi/Atr/Momentum/Closes` (Task 2); `Candle`, `Quote`, `Instrument`, `MarketKind`, `PositionState`, `OrderPurpose` (Task 1).
Produces: the Strategies contract types, `ExitRules.Evaluate`, `ExitRules.InitialStopDistance`, and `TrendAtrStrategy` with `Id == "trend"`. New public members:
- `ExitRules.StopPrice(PositionState) → decimal` = `max(AverageEntryPrice, HighestPriceSinceEntry) − InitialStopDistance`.
- `ExitRules.EmergencyStopPrice(PositionState, TrendAtrParams) → decimal` = `max(entry, highest) − EmergencyStopFactor × InitialStopDistance`. Task 17 uses it, and so does the `/api/crypto/positions` `emergencyStopPrice` field.
- `TrendAtrStrategy.MomentumLookbackFor(MarketKind market, int tradingDays) → int`. Crypto uses `tradingDays * 365 / 252` (integer division, so 126 → 182); stocks return `tradingDays` unchanged.

Conventions:
- `SellFraction` is a fraction of the current quantity.
- A None signal is `new Signal(SignalAction.None, symbol, 0m, 0m, OrderPurpose.Entry, reason)`.
- After a TakeProfit sell fills, the caller increments `TakeProfitStepsDone`.
- When an entry fills, the caller sets `InitialStopDistance = Quote.Last at signal time − Signal.StopPrice`.
- `TrendAtrStrategy.Evaluate` runs once per completed daily candle.
- Trim to the maximum weight (spec 9.3 "taglio al peso massimo"): a held position whose value in `PortfolioContext.PositionValuesEur` exceeds `BudgetEur × MaxPositionWeight × 1.25` gets a `Rebalance` sell back to `MaxPositionWeight` (reason `"taglio al peso massimo"`). The 25 % tolerance avoids a sale after every small rise. Callers must pass the held positions' EUR values.
- Between daily closes, live stop checks call `ExitRules.Evaluate(pos, liveQuote, double.NaN, p, symbol)`. NaN disables the below-SMA rule.

- [ ] **Step 1: Create the synthetic candle helper**

```csharp
using BotMercati.Core.Model;
namespace BotMercati.Tests.Core;

public static class SyntheticCandles
{
    public static readonly DateTimeOffset DefaultStart = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    // One candle per calendar day. Open = previous close (first: own close); High = max(O,C)*(1+wick); Low = min(O,C)*(1-wick).
    public static List<Candle> FromCloses(IEnumerable<decimal> closes, DateTimeOffset? start = null, decimal wick = 0.01m)
    {
        var list = new List<Candle>(); decimal? prev = null; var t = start ?? DefaultStart;
        foreach (var c in closes)
        {
            var o = prev ?? c;
            list.Add(new Candle(t, o, Math.Max(o, c) * (1 + wick), Math.Min(o, c) * (1 - wick), c, 1000m));
            prev = c; t = t.AddDays(1);
        }
        return list;
    }
    // close[0] = startPrice; close[i] = close[i-1] * (1 + (i odd ? up : down)).
    public static List<Candle> Zigzag(int count, decimal startPrice, decimal up, decimal down, DateTimeOffset? start = null)
    {
        var closes = new List<decimal> { startPrice };
        for (var i = 1; i < count; i++) closes.Add(closes[^1] * (1 + (i % 2 == 1 ? up : down)));
        return FromCloses(closes, start);
    }
}
```

- [ ] **Step 2: Write the failing tests**

`ExitRulesTests.cs` (usings: `BotMercati.Core.Model`, `BotMercati.Core.Strategies`, `Xunit`; namespace `BotMercati.Tests.Core`):

```csharp
public class ExitRulesTests
{
    static readonly TrendAtrParams P = new();
    static PositionState Pos(decimal highest = 100m, int steps = 0) => new("BTC/EUR", 1m, 100m, highest, 9m, steps, "trend", true);
    static Signal Eval(PositionState p, decimal last, double sma = 80) =>
        ExitRules.Evaluate(p, new Quote("BTC/EUR", last, last, last, DateTimeOffset.UnixEpoch), sma, P, "BTC/EUR");

    [Fact] public void InitialStop_SellsAll()
    {
        var s = Eval(Pos(), 91m);
        Assert.Equal((SignalAction.Sell, OrderPurpose.StopExit, 1m), (s.Action, s.Purpose, s.SellFraction));
        Assert.Contains("stop iniziale", s.Reason);
        Assert.Equal(SignalAction.None, Eval(Pos(), 91.01m).Action);
    }
    [Fact] public void TrailingStop_FromHighestPrice()
    {
        var s = Eval(Pos(highest: 120m), 111m);
        Assert.Equal((OrderPurpose.StopExit, 1m, (decimal?)111m), (s.Purpose, s.SellFraction, s.StopPrice));
        Assert.Contains("trailing", s.Reason);
        Assert.Equal(111m, ExitRules.StopPrice(Pos(highest: 120m)));
        Assert.Equal(102m, ExitRules.EmergencyStopPrice(Pos(highest: 120m), P));      // 120 − 2 × 9
    }
    [Fact] public void TakeProfit_ThirdAt2R_HalfOfRemainderAt3R_ThenNone()
    {
        var s1 = Eval(Pos(highest: 118m), 118m);                                      // 100 + 2 × 9
        Assert.Equal((OrderPurpose.TakeProfit, 1m / 3m), (s1.Purpose, s1.SellFraction)); Assert.Contains("+2R", s1.Reason);
        var s2 = Eval(Pos(highest: 127m, steps: 1), 127m);                            // 1/3 of original = 1/2 of remaining 2/3
        Assert.Equal(OrderPurpose.TakeProfit, s2.Purpose); Assert.Equal(0.5m, Math.Round(s2.SellFraction, 6)); Assert.Contains("+3R", s2.Reason);
        Assert.Equal(SignalAction.None, Eval(Pos(highest: 140m, steps: 2), 140m).Action);
        Assert.Equal(SignalAction.None, Eval(Pos(highest: 117.99m), 117.99m).Action);
    }
    [Fact] public void BelowSma200_SellsHalf_NaNSkips_StopWins()
    {
        var s = Eval(Pos(), 97m, sma: 98);
        Assert.Equal((SignalAction.Sell, OrderPurpose.Rebalance, 0.5m, "chiusura sotto SMA200"), (s.Action, s.Purpose, s.SellFraction, s.Reason));
        Assert.Equal(SignalAction.None, Eval(Pos(), 97m, sma: double.NaN).Action);
        Assert.Equal(OrderPurpose.StopExit, Eval(Pos(), 90m, sma: 98).Purpose);
    }
    [Fact] public void InitialStopDistance_IsMultipleOfAtr() => Assert.Equal(7.5m, ExitRules.InitialStopDistance(2.5, 3m));
}
```

`TrendAtrStrategyTests.cs` (usings: `BotMercati.Core.Indicators`, `BotMercati.Core.Model`, `BotMercati.Core.Strategies`, `Xunit`):

```csharp
public class TrendAtrStrategyTests
{
    static readonly Instrument Eni = new("ENI.MI", MarketKind.Stock, Venue.BorsaItaliana, "EUR", TaxCategory.Financial, "Eni");
    static readonly List<Candle> Up = SyntheticCandles.Zigzag(300, 100m, 0.015m, -0.01m);    // RSI ≈ 61, above SMA200
    static MarketSnapshot Snap(List<Candle> c) { var l = c[^1].Close; var t = c[^1].Time.AddDays(1); return new(Eni, c, new Quote(Eni.Symbol, l, l, l, t), t); }
    static PortfolioContext Pf(decimal cash = 5_000m) => new(10_000m, cash, new Dictionary<string, decimal>(), DateTimeOffset.UnixEpoch);

    [Fact] public void Entry_AboveSma_MomentumPositive_RsiBelow75_SizedByRisk()
    {
        var s = new TrendAtrStrategy(new TrendAtrParams(MaxPositionWeight: 0.5m)).Evaluate(Snap(Up), null, Pf(cash: 10_000m));
        var price = Up[^1].Close;
        var dist = ExitRules.InitialStopDistance(Indicators.Atr(Up, 14)[^1], 3m);
        Assert.Equal((SignalAction.Buy, OrderPurpose.Entry), (s.Action, s.Purpose));
        Assert.Equal(100m / (dist / price), s.BuyAmountEur, 6);                       // 1 % of budget at risk
        Assert.Equal(price - dist, s.StopPrice!.Value, 6);
    }
    [Fact] public void Entry_CappedByWeightThenCash()
    {
        var strat = new TrendAtrStrategy(new TrendAtrParams(RiskPerTrade: 0.05m));
        Assert.Equal(1_000m, strat.Evaluate(Snap(Up), null, Pf()).BuyAmountEur);       // 10 % of 10 000
        Assert.Equal(300m, strat.Evaluate(Snap(Up), null, Pf(cash: 300m)).BuyAmountEur);
    }
    [Fact] public void NoEntry_WhenRsiHigh_BelowSma_OrShortHistory()
    {
        var strat = new TrendAtrStrategy(new TrendAtrParams());
        Assert.Equal(SignalAction.None, strat.Evaluate(Snap(SyntheticCandles.Zigzag(300, 100m, 0.01m, 0.01m)), null, Pf()).Action);   // RSI 100
        Assert.Equal(SignalAction.None, strat.Evaluate(Snap(SyntheticCandles.Zigzag(300, 100m, 0.01m, -0.015m)), null, Pf()).Action); // below SMA
        Assert.Equal(SignalAction.None, strat.Evaluate(Snap(Up.Take(150).ToList()), null, Pf()).Action);
    }
    [Fact] public void BelowSma_SellsHalfOnlyOnCrossingDay()
    {
        var closes = Enumerable.Repeat(100m, 259).Append(97m).ToList();
        var pos = new PositionState("ENI.MI", 10m, 100m, 100m, 9m, 0, "trend", true);
        var strat = new TrendAtrStrategy(new TrendAtrParams());
        var s = strat.Evaluate(Snap(SyntheticCandles.FromCloses(closes)), pos, Pf());
        Assert.Equal((SignalAction.Sell, 0.5m, "chiusura sotto SMA200"), (s.Action, s.SellFraction, s.Reason));
        Assert.Equal(SignalAction.None, strat.Evaluate(Snap(SyntheticCandles.FromCloses(closes.Append(97m))), pos, Pf()).Action);
    }
    [Fact] public void HeldPosition_AboveMaxWeight_TrimmedBackToWeight()
    {
        var price = Up[^1].Close;                                                       // no stop, no take-profit, no SMA cross
        var pos = new PositionState("ENI.MI", 10m, price, price, price * 0.1m, 0, "trend", true);
        var strat = new TrendAtrStrategy(new TrendAtrParams());
        PortfolioContext Held(decimal v) => new(10_000m, 5_000m, new Dictionary<string, decimal> { ["ENI.MI"] = v }, DateTimeOffset.UnixEpoch);
        var s = strat.Evaluate(Snap(Up), pos, Held(1_500m));                             // 15 % > 10 % × 1,25
        Assert.Equal((SignalAction.Sell, OrderPurpose.Rebalance, "taglio al peso massimo"), (s.Action, s.Purpose, s.Reason));
        Assert.Equal(500m / 1_500m, s.SellFraction, 12);                                // back to 1 000 €
        Assert.Equal(SignalAction.None, strat.Evaluate(Snap(Up), pos, Held(1_200m)).Action);   // 12 %: inside the tolerance
    }
    [Fact] public void MomentumLookback_CryptoUsesCalendarDays()
    {
        Assert.Equal(126, TrendAtrStrategy.MomentumLookbackFor(MarketKind.Stock, 126));
        Assert.Equal(182, TrendAtrStrategy.MomentumLookbackFor(MarketKind.Crypto, 126));
        Assert.Equal(30, TrendAtrStrategy.MomentumLookbackFor(MarketKind.Crypto, 21));
    }
    [Fact] public void ParamsHash_StableAndSensitive()
    {
        var a = new TrendAtrStrategy(new TrendAtrParams());
        Assert.Equal(("trend", 64), (a.Id, a.ParamsHash.Length));
        Assert.Equal(a.ParamsHash, new TrendAtrStrategy(new TrendAtrParams(TakeProfitR: new[] { 2m, 3m })).ParamsHash);
        Assert.NotEqual(a.ParamsHash, new TrendAtrStrategy(new TrendAtrParams(RiskPerTrade: 0.02m)).ParamsHash);
    }
}
```

- [ ] **Step 3: Run to verify failure** — `dotnet test --filter "FullyQualifiedName~ExitRulesTests|FullyQualifiedName~TrendAtrStrategyTests"`. Expected: FAIL — build error CS0246, `ExitRules` / `TrendAtrStrategy` not found.

- [ ] **Step 4: Implement**

**Name-lookup trap.** Inside `namespace BotMercati.Core.*`, a bare `Indicators` resolves to the namespace `BotMercati.Core.Indicators`. Add `using Ind = BotMercati.Core.Indicators.Indicators;` and call `Ind.Sma(...)`; Task 11 does the same. Test files are not affected.

**`StrategyTypes.cs`**: the contract records and interface (namespace `BotMercati.Core.Strategies`), plus `internal static class ParamsHasher { public static string Sha256Hex(object normalized) }`. It returns the lowercase hex of `SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(normalized))`.

**`ExitRules`**
- `InitialStopDistance` = `(decimal)atr × multiplier`. A NaN or ≤ 0 ATR throws `ArgumentOutOfRangeException`.
- `Evaluate` returns the first matching rule:
  1. `Quantity <= 0` → None.
  2. Stop: `InitialStopDistance > 0 && Last <= StopPrice(pos)` → Sell `1m`, `StopExit`, `StopPrice` = that level. Reason is `"stop iniziale"` if `HighestPriceSinceEntry <= AverageEntryPrice`, else `"trailing stop"`.
  3. Take profit, with `R = p.TakeProfitR ?? [2m, 3m]`, `k = TakeProfitStepsDone`, `f = TakeProfitFraction`. If `k < R.Length && InitialStopDistance > 0 && Last >= AverageEntryPrice + R[k] × InitialStopDistance` → Sell `f / (1 − k·f)` (`1m` if the denominator is ≤ 0), `TakeProfit`, Reason `$"presa di profitto a +{R[k]:0.##}R"`.
  4. Below SMA: `!double.IsNaN(sma200) && (double)Last < sma200` → Sell `BelowSmaSellFraction`, `Rebalance`, Reason `"chiusura sotto SMA200"`.
  5. Otherwise None, Reason `"nessuna uscita"`.

**`TrendAtrStrategy`**: `ParamsHash` = `ParamsHasher.Sha256Hex(p with { TakeProfitR = p.TakeProfitR ?? new[] { 2m, 3m } })`. `Evaluate` starts with `closes = Ind.Closes(Daily)` and `sma = Ind.Sma(closes, SmaLong)`.
- **Position held** (`Quantity > 0`): `crossed = Count >= 2 && closes[^2] >= sma[^2] && closes[^1] < sma[^1]` (false when NaN). `exit = ExitRules.Evaluate(pos, Quote, crossed ? sma[^1] : double.NaN, p, symbol)`, so stops still work on a short history. If `exit` is not None, return it. Otherwise, with `v = portfolio.PositionValuesEur.GetValueOrDefault(symbol)` and `cap = BudgetEur × MaxPositionWeight`: `BudgetEur > 0 && v > cap × 1.25m` → `Signal(Sell, symbol, (v − cap) / v, 0m, Rebalance, "taglio al peso massimo")`; else return `exit`.
- **No position**: `lookback = MomentumLookbackFor(Market, MomentumLookback)`.
  - `Count < SmaLong + 1`, or `sma[^1]`, `Rsi[^1]`, `Atr[^1]` or `Momentum(closes, lookback)` NaN → None `"dati insufficienti"`.
  - If `closes[^1] > sma[^1] && mom > 0 && rsi < RsiMaxEntry`: with `price = Quote.Last` and `dist = InitialStopDistance(atr, AtrStopMultiplier)`, compute `amount = min(Budget × RiskPerTrade / (dist / price), Budget × MaxPositionWeight, CashEur)`. `amount <= 0` → None `"liquidità insufficiente"`; otherwise `Signal(Buy, symbol, 0m, amount, Entry, $"ingresso trend: sopra SMA200, momentum positivo, RSI {rsi:0}", price − dist)`.
  - Any other case → None, with a reason naming the failed condition.

- [ ] **Step 5: Run to verify pass** — same filter. Expected: PASS (12 tests).

- [ ] **Step 6: Commit**

```powershell
dotnet test
git add src/BotMercati.Core/Strategies tests/BotMercati.Tests/Core/SyntheticCandles.cs tests/BotMercati.Tests/Core/ExitRulesTests.cs tests/BotMercati.Tests/Core/TrendAtrStrategyTests.cs
git commit -m "feat(core): trend+ATR strategy with initial/trailing stop, tranche take-profit and SMA200 exit"
```

---

### Task 8: PacStrategy + RebalanceStrategy + StrategyFactory

**Files:**
- Create: `src/BotMercati.Core/Strategies/PacStrategy.cs`, `src/BotMercati.Core/Strategies/RebalanceStrategy.cs`, `src/BotMercati.Core/Strategies/StrategyFactory.cs`
- Test: `tests/BotMercati.Tests/Core/PacRebalanceStrategyTests.cs`

**Interfaces:**
Consumes: `IStrategy`, `Signal`, `MarketSnapshot`, `PortfolioContext`, `PacParams`, `RebalanceParams`, `StrategyConfig`, `TrendAtrStrategy`, `ParamsHasher` (Task 7).
Produces:
- `PacStrategy(PacParams, Func<string, DateTimeOffset?>)` with `Id == "pac"`.
- `RebalanceStrategy(RebalanceParams)` with `Id == "rebalance"`.
- `StrategyFactory.Create(StrategyConfig, Func<string, DateTimeOffset?>? = null)`.
- Rebalance weights use `CashEur + Σ PositionValuesEur.Values`. Callers pass one market's positions only (spec 17.3).

- [ ] **Step 1: Write the failing tests**

```csharp
using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using Xunit;

namespace BotMercati.Tests.Core;

public class PacRebalanceStrategyTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    static MarketSnapshot Snap(string sym) => new(new Instrument(sym, MarketKind.Stock, Venue.BorsaItaliana, "EUR", TaxCategory.Fund, sym),
        Array.Empty<Candle>(), new Quote(sym, 100m, 100m, 100m, Now), Now);
    static PortfolioContext Pf(decimal cash, params (string Sym, decimal Value)[] pos) => new(10_000m, cash, pos.ToDictionary(x => x.Sym, x => x.Value), Now);
    static RebalanceStrategy Rb(params (string Sym, decimal W)[] t) => new(new RebalanceParams(t.ToDictionary(x => x.Sym, x => x.W)));

    [Fact] public void Pac_BuysWhenNeverBoughtOrDue_NeverSells()
    {
        DateTimeOffset? last = null;
        var pac = new PacStrategy(new PacParams(100m, 7), _ => last);
        var s = pac.Evaluate(Snap("BTC/EUR"), null, Pf(1_000m));
        Assert.Equal((SignalAction.Buy, 100m, OrderPurpose.Pac, "pac"), (s.Action, s.BuyAmountEur, s.Purpose, pac.Id));
        last = Now.AddDays(-7);                Assert.Equal(SignalAction.Buy, pac.Evaluate(Snap("BTC/EUR"), null, Pf(1_000m)).Action);
        last = Now.AddDays(-7).AddMinutes(1);  Assert.Equal(SignalAction.None, pac.Evaluate(Snap("BTC/EUR"), null, Pf(1_000m)).Action);
        last = null;                           Assert.Equal(SignalAction.None, pac.Evaluate(Snap("BTC/EUR"), null, Pf(99m)).Action);   // cash < amount
        last = Now.AddDays(-1);
        var losing = new PositionState("BTC/EUR", 1m, 500m, 500m, 0m, 0, "pac", true);
        Assert.Equal(SignalAction.None, pac.Evaluate(Snap("BTC/EUR"), losing, Pf(1_000m)).Action);   // never sells
    }
    [Fact] public void Rebalance_60PctTargetAt68Pct_SellsBackToTarget()
    {
        var rb = Rb(("VWCE.MI", 0.60m), ("XGLE.MI", 0.40m));
        var s = rb.Evaluate(Snap("VWCE.MI"), null, Pf(3_200m, ("VWCE.MI", 6_800m)));
        Assert.Equal((SignalAction.Sell, OrderPurpose.Rebalance, "rebalance"), (s.Action, s.Purpose, rb.Id));
        Assert.Equal(800m / 6_800m, s.SellFraction, 12);                                            // back to 6 000 €
        Assert.StartsWith("ribilanciamento", s.Reason);
        Assert.Equal(SignalAction.None, rb.Evaluate(Snap("VWCE.MI"), null, Pf(3_500m, ("VWCE.MI", 6_500m))).Action); // 65 % = band edge
        Assert.Equal(SignalAction.None, rb.Evaluate(Snap("ENI.MI"), null, Pf(3_500m, ("VWCE.MI", 6_500m))).Action);  // not targeted
    }
    [Theory, InlineData(290, SignalAction.Buy), InlineData(300, SignalAction.None), InlineData(500, SignalAction.None), InlineData(510, SignalAction.Sell)]
    public void Rebalance_Crypto4PctTarget_Band3To5(int btcValue, SignalAction expected)
    {
        var s = Rb(("BTC/EUR", 0.04m)).Evaluate(Snap("BTC/EUR"), null, Pf(10_000m - btcValue, ("BTC/EUR", btcValue)));
        Assert.Equal(expected, s.Action);
        if (expected == SignalAction.Buy) Assert.Equal(110m, s.BuyAmountEur);                       // up to 400 €
    }
    [Fact] public void Rebalance_ParamsHash_IgnoresInsertionOrder() =>
        Assert.Equal(Rb(("A", 0.5m), ("B", 0.5m)).ParamsHash, Rb(("B", 0.5m), ("A", 0.5m)).ParamsHash);
    [Fact] public void Factory_CreatesByKind_ElseThrows()
    {
        Assert.IsType<TrendAtrStrategy>(StrategyFactory.Create(new StrategyConfig("trend", null, null, null)));
        Assert.IsType<TrendAtrStrategy>(StrategyFactory.Create(new StrategyConfig("Trend", null, null, null)));
        Assert.IsType<PacStrategy>(StrategyFactory.Create(new StrategyConfig("pac", null, new PacParams(50m, 7), null)));
        Assert.IsType<RebalanceStrategy>(StrategyFactory.Create(new StrategyConfig("rebalance", null, null,
            new RebalanceParams(new Dictionary<string, decimal> { ["BTC/EUR"] = 0.04m }))));
        Assert.Throws<ArgumentException>(() => StrategyFactory.Create(new StrategyConfig("grid", null, null, null)));
        Assert.Throws<ArgumentException>(() => StrategyFactory.Create(new StrategyConfig("pac", null, null, null)));
    }
}
```

- [ ] **Step 2: Run to verify failure** — `dotnet test --filter "FullyQualifiedName~PacRebalanceStrategyTests"`. Expected: FAIL — build error CS0246, `PacStrategy` / `RebalanceStrategy` / `StrategyFactory` not found.

- [ ] **Step 3: Implement**

**`PacStrategy`**: the constructor throws `ArgumentOutOfRangeException` when `AmountEur <= 0` or `EveryDays < 1`. A buy is due when `last is null || snapshot.Now − last >= TimeSpan.FromDays(EveryDays)`.
- Not due → None `"PAC non ancora dovuto"`. `CashEur < AmountEur` → None `"liquidità insufficiente per il PAC"`.
- Otherwise `Signal(Buy, symbol, 0m, AmountEur, Pac, $"PAC: acquisto periodico di {AmountEur} €")`. It never sells. `ParamsHash = ParamsHasher.Sha256Hex(p)`.

**`RebalanceStrategy`**: let `total = CashEur + Σ PositionValuesEur.Values`. Return None when the symbol is not in `TargetWeights` or `total <= 0`. Otherwise compute `v = PositionValuesEur.GetValueOrDefault(symbol)`, `w = v / total` and `band = Math.Min(AbsoluteBand, RelativeBand × target)` (the 5/25 rule).
- `|w − target| <= band` → None; `w > target` → Sell `(v − target × total) / v`; otherwise Buy `Math.Min(target × total − v, CashEur)`.
- Purpose `Rebalance`, Reason `$"ribilanciamento: peso {w*100:0.0}% contro obiettivo {target*100:0.0}%"` formatted with `it-IT`.
- `ParamsHash` hashes `new { TargetWeights = new SortedDictionary<string, decimal>(…, StringComparer.Ordinal), AbsoluteBand, RelativeBand }`.

**`StrategyFactory.Create`** matches `Kind` with `OrdinalIgnoreCase`: `"trend"` → `new TrendAtrStrategy(cfg.Trend ?? new TrendAtrParams())`; `"pac"` → `new PacStrategy(cfg.Pac, lastBuyTime ?? (_ => null))`; `"rebalance"` → `new RebalanceStrategy(cfg.Rebalance)`. Missing params → `ArgumentException($"parametri mancanti per la strategia {cfg.Kind}")`; unknown kind → `ArgumentException($"strategia sconosciuta: {cfg.Kind}")`.

- [ ] **Step 4: Run to verify pass** — same filter. Expected: PASS (8 tests).

- [ ] **Step 5: Commit**

```powershell
dotnet test
git add src/BotMercati.Core/Strategies/PacStrategy.cs src/BotMercati.Core/Strategies/RebalanceStrategy.cs src/BotMercati.Core/Strategies/StrategyFactory.cs tests/BotMercati.Tests/Core/PacRebalanceStrategyTests.cs
git commit -m "feat(core): PAC and 5/25 rebalance strategies, strategy factory"
```

---

### Task 9: PaperExchange

**Files:**
- Create: `src/BotMercati.Core/Paper/PaperExchange.cs`
- Test: `tests/BotMercati.Tests/Core/PaperExchangeTests.cs`

**Interfaces:**
Consumes: `OrderRequest`, `OrderAck`, `OrderState`, `Fill`, `Quote`, `OrderSide`, `OrderPurpose`, `IClock`, `FakeClock` (Task 1).
Produces: `PaperExchange` as in the contract:
- `Place` is idempotent per `ClientOrderId`.
- Fills happen only inside `OnQuote`, for the full quantity, at `LimitPrice`.
- `ExchangeOrderId = "paper-" + ClientOrderId`.
- Only `*/EUR` pairs are accepted, and stop-limits only on the sell side.
- New: `public static PaperExchange Restore(IReadOnlyDictionary<string, decimal> balances, IEnumerable<OrderRequest> openOrders, decimal feeRate, IClock clock)`. Task 16 `PaperExchangeAdapter` uses it to rebuild the SIMULAZIONE portfolio after a restart. Restored stop-limits start untriggered.

- [ ] **Step 1: Write the failing tests**

```csharp
using BotMercati.Core.Model;
using BotMercati.Core.Paper;
using BotMercati.Core.Time;
using Xunit;

namespace BotMercati.Tests.Core;

public class PaperExchangeTests
{
    readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
    PaperExchange Ex(decimal eur = 1_000m) => new(eur, 0.001m, _clock);
    static OrderRequest Buy(string id, decimal qty, decimal limit) => new(id, "BTC/EUR", OrderSide.Buy, qty, limit, OrderPurpose.Entry, "t");
    static OrderRequest Sell(string id, decimal qty, decimal limit, decimal? stop = null) =>
        new(id, "BTC/EUR", OrderSide.Sell, qty, limit, stop is null ? OrderPurpose.TakeProfit : OrderPurpose.EmergencyStop, "t", stop);
    static Quote Q(decimal bid, decimal ask, decimal last) => new("BTC/EUR", bid, ask, last, DateTimeOffset.UnixEpoch);
    PaperExchange WithBtc() { var ex = Ex(); ex.Place(Buy("b0", 0.01m, 50_000m)); ex.OnQuote(Q(49_990m, 50_000m, 50_000m)); ex.DrainFills(); return ex; }

    [Fact] public void LimitBuy_FillsWhenAskAtOrBelowLimit_AtLimitPrice_FeeInEur()
    {
        var ex = Ex();
        Assert.Equal(OrderState.Open, ex.Place(Buy("b1", 0.01m, 50_000m)).State);
        ex.OnQuote(Q(49_990m, 50_001m, 50_000m));
        Assert.Empty(ex.DrainFills());
        _clock.Advance(TimeSpan.FromMinutes(1));
        ex.OnQuote(Q(49_990m, 50_000m, 49_995m));
        var f = Assert.Single(ex.DrainFills());
        Assert.Equal((50_000m, 0.01m, 0.5m, "EUR", _clock.UtcNow), (f.Price, f.Quantity, f.Fee, f.FeeCurrency, f.Time));
        Assert.Equal((499.5m, 0.01m), (ex.Balances["EUR"], ex.Balances["BTC"]));
        Assert.Empty(ex.OpenOrders);
        Assert.Empty(ex.DrainFills());                                   // each fill is returned once
    }
    [Fact] public void LimitSell_FillsWhenBidAtOrAboveLimit()
    {
        var ex = WithBtc();
        ex.Place(Sell("s1", 0.01m, 52_000m));
        ex.OnQuote(Q(51_999m, 52_010m, 52_000m));
        Assert.Empty(ex.DrainFills());
        ex.OnQuote(Q(52_000m, 52_010m, 52_005m));
        Assert.Equal(0.52m, Assert.Single(ex.DrainFills()).Fee);
        Assert.Equal((1_018.98m, 0m), (ex.Balances["EUR"], ex.Balances["BTC"]));     // 499,50 + 520 − 0,52
    }
    [Fact] public void InsufficientBalance_Rejected()
    {
        var ex = Ex(100m);
        var ack = ex.Place(Buy("b1", 0.01m, 50_000m));                    // needs 500,50 €
        Assert.Equal(OrderState.Rejected, ack.State); Assert.NotNull(ack.Error);
        Assert.Equal(OrderState.Rejected, ex.Place(Sell("s1", 1m, 50_000m)).State);
        Assert.Equal(OrderState.Rejected, ex.Place(Buy("u1", 1m, 1m) with { Symbol = "BTC/USDT" }).State);
        Assert.Empty(ex.OpenOrders);
    }
    [Fact] public void StopLimit_TriggersOnLastAtOrBelowStop_ThenActsAsLimit()
    {
        var ex = WithBtc();
        ex.Place(Sell("e1", 0.01m, 44_800m, stop: 45_000m));
        ex.OnQuote(Q(45_090m, 45_110m, 45_100m));  Assert.Empty(ex.DrainFills());   // bid ≥ limit but not triggered
        ex.OnQuote(Q(44_700m, 44_750m, 45_000m));  Assert.Empty(ex.DrainFills());   // triggered, bid below limit
        ex.OnQuote(Q(44_800m, 44_850m, 44_820m));
        Assert.Equal(44_800m, Assert.Single(ex.DrainFills()).Price);
        Assert.Equal(OrderState.Rejected, ex.Place(Buy("b9", 0.001m, 40_000m) with { StopPrice = 39_000m }).State);
    }
    [Fact] public void Cancel_RemovesOpenOrder_UnknownIdRejected()
    {
        var ex = Ex();
        ex.Place(Buy("b1", 0.01m, 50_000m));
        Assert.Equal(OrderState.Cancelled, ex.Cancel("b1").State);
        ex.OnQuote(Q(49_000m, 49_500m, 49_200m));
        Assert.Empty(ex.DrainFills()); Assert.Empty(ex.OpenOrders);
        Assert.Equal(OrderState.Rejected, ex.Cancel("nope").State);
    }
    [Fact] public void SameClientOrderIdTwice_ReturnsExistingOrder()
    {
        var ex = Ex();
        ex.Place(Buy("b1", 0.01m, 50_000m));
        var b = ex.Place(Buy("b1", 0.01m, 50_000m));
        Assert.Equal(("paper-b1", OrderState.Open), (b.ExchangeOrderId, b.State));
        Assert.Single(ex.OpenOrders);
    }
    [Fact] public void Restore_RebuildsBalancesAndOpenOrders()
    {
        var ex = PaperExchange.Restore(new Dictionary<string, decimal> { ["EUR"] = 100m, ["BTC"] = 0.01m }, new[] { Sell("s1", 0.01m, 52_000m) }, 0.001m, _clock);
        Assert.Equal("s1", Assert.Single(ex.OpenOrders).ClientOrderId);
        ex.OnQuote(Q(52_000m, 52_010m, 52_005m));
        Assert.Single(ex.DrainFills());
        Assert.Equal(619.48m, ex.Balances["EUR"]);
    }
}
```

- [ ] **Step 2: Run to verify failure** — `dotnet test --filter "FullyQualifiedName~PaperExchangeTests"`. Expected: FAIL — build error CS0246, `PaperExchange` not found.

- [ ] **Step 3: Implement** `public sealed class PaperExchange` (namespace `BotMercati.Core.Paper`).

State: a balances `Dictionary<string, decimal>` starting as `{"EUR": initialEur}`; orders by id, each with request, `OrderState` and a stop `Triggered` flag; and a pending-fills list. Every public member takes one private lock, because the adapter calls from both the bot loop and API threads.

**`Place`** runs these checks in order:
1. A known id returns the stored ack.
2. Symbol not `"<BASE>/EUR"` → Rejected `"solo coppie in EUR"`.
3. `Quantity <= 0 || LimitPrice <= 0` → Rejected `"quantità o prezzo non validi"`.
4. `StopPrice != null` on a Buy → Rejected `"stop-limit solo in vendita"`.
5. A Buy needs `EUR >= qty × limit × (1 + feeRate)` and a Sell needs `balance[base] >= qty`; otherwise Rejected `"saldo insufficiente"`.
6. Otherwise store the order and return `OrderAck(id, "paper-" + id, Open, 0m, null)`.

Rejected orders are not stored, so a retry is evaluated again. Open orders do not reserve balance.

**`OnQuote`** walks the open orders with `Symbol == quote.Symbol` in placement order:
- An untriggered stop-limit becomes triggered when `Last <= StopPrice` and never fills before that.
- A Buy fills when `Ask <= LimitPrice`, a Sell when `Bid >= LimitPrice`. The balance is re-checked at fill time; if it is short, the order becomes Rejected with no fill.
- A fill charges `fee = feeRate × qty × LimitPrice`. Buy: `EUR −= notional + fee`, `base += qty`. Sell: `base −= qty`, `EUR += notional − fee`. Append `Fill(id, symbol, side, qty, LimitPrice, fee, "EUR", clock.UtcNow)` and mark the order Filled.

**`Cancel`**: Open → Cancelled; Filled or Cancelled → the current ack; unknown → `OrderAck(id, null, Rejected, 0m, null, "ordine non trovato")`.

**Accessors**: `DrainFills` returns a copy and clears the list. `Balances` returns a copy. `OpenOrders` lists the requests of Open orders. **`Restore`** copies the balances and stores each request as Open and untriggered.

- [ ] **Step 4: Run to verify pass** — same filter. Expected: PASS (7 tests).

- [ ] **Step 5: Commit**

```powershell
dotnet test
git add src/BotMercati.Core/Paper tests/BotMercati.Tests/Core/PaperExchangeTests.cs
git commit -m "feat(core): paper exchange with limit/stop-limit fills, fees and idempotent client ids"
```

---

### Task 10: Backtester + Performance

**Files:**
- Create: `src/BotMercati.Core/Backtest/PerformanceStats.cs` (records `BacktestConfig`, `BacktestTrade`, `EquityPoint`, `PerformanceStats`, `BacktestResult`; static `Performance`)
- Create: `src/BotMercati.Core/Backtest/Backtester.cs`
- Create: `tests/BotMercati.Tests/Core/ScriptedStrategy.cs` (test double)
- Test: `tests/BotMercati.Tests/Core/PerformanceTests.cs`, `tests/BotMercati.Tests/Core/BacktesterTests.cs`

**Interfaces:**
Consumes:
- `StrategyFactory.Create`, `IStrategy`, `MarketSnapshot`, `PortfolioContext`, `Signal`, `ExitRules.StopPrice` (Tasks 7–8).
- `RiskManager` (+ `IsProtective`), `RiskContext`, `RiskLimits` (Task 6).
- `TaxLedger`, `Realization`, `TaxRegime` (Task 5); `CostLedgerFactory`, `ICostLedger` (Task 4).
- `MarketCalendar.LocalDate` (Task 3); model types (Task 1); `SyntheticCandles` (Task 7).

Produces: the Backtest contract types, `Backtester.Run(BacktestConfig)` and `Performance.Compute`.
- New overload: `Backtester.Run(BacktestConfig cfg, IStrategy strategy)`, which ignores `cfg.Strategy`.
- `MaxDrawdown` is ≤ 0 (−0.25 = −25 %).
- `TradeCount` is the number of `BacktestTrade`s.
- `Compute` annualizes Sharpe with √252. `Backtester` multiplies every Sharpe it returns by √(365/252) (i.e. √365) when any instrument is crypto.
- `Stats` and `BuyAndHoldStats` cover the in-sample segment (the whole run when `InSampleFraction >= 1`). `OutOfSample` is null when there is no split.

- [ ] **Step 1: Write the failing Performance tests**

```csharp
using BotMercati.Core.Backtest;
using BotMercati.Core.Model;
using Xunit;

namespace BotMercati.Tests.Core;

public class PerformanceTests
{
    static readonly DateTimeOffset T0 = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    static readonly BacktestTrade[] NoTrades = Array.Empty<BacktestTrade>();
    static List<(DateTimeOffset, decimal)> Curve(params decimal[] eq) => eq.Select((e, i) => (T0.AddDays(i), e)).ToList();

    [Fact] public void Cagr_FromFirstLastAndDays()
    {
        var s = Performance.Compute(new List<(DateTimeOffset, decimal)> { (T0, 100m), (T0.AddDays(731), 121m) }, NoTrades, 1.0);
        Assert.Equal(Math.Pow(1.21, 365.25 / 731.0) - 1, s.Cagr, 9);
        Assert.Equal(121m, s.FinalEquity);
    }
    [Fact] public void MaxDrawdown_IsWorstPeakToTrough_Negative() =>
        Assert.Equal(-0.25, Performance.Compute(Curve(100m, 120m, 90m, 130m), NoTrades, 1.0).MaxDrawdown, 12);
    [Fact] public void Sharpe_DailyReturnsTimesSqrt252()
    {
        var s = Performance.Compute(Curve(100m, 102m, 100.98m, 102.9996m, 101.969604m), NoTrades, 1.0);   // +2 %, −1 %, +2 %, −1 %
        Assert.Equal(0.005 / Math.Sqrt(0.0003) * Math.Sqrt(252), s.Sharpe, 6);
        Assert.Equal(0.0, Performance.Compute(Curve(100m, 100m, 100m), NoTrades, 0).Sharpe);
    }
    [Fact] public void WinRate_OnClosedSells_TradeCountAndExposurePassThrough()
    {
        var t = new[] { new BacktestTrade(T0, "X", OrderSide.Buy, 10m, 100m, 0m, 0m, "in"),
                        new BacktestTrade(T0.AddDays(1), "X", OrderSide.Sell, 5m, 110m, 0m, 0m, "tp"),
                        new BacktestTrade(T0.AddDays(2), "X", OrderSide.Sell, 5m, 90m, 0m, 0m, "stop") };
        var s = Performance.Compute(Curve(100m, 101m, 99m), t, 0.4);
        Assert.Equal((0.5, 3, 0.4), (s.WinRate, s.TradeCount, s.Exposure));
    }
}
```

- [ ] **Step 2: Run to verify failure** — `dotnet test --filter "FullyQualifiedName~PerformanceTests"`. Expected: FAIL — build error CS0246, `Performance` not found.

- [ ] **Step 3: Implement `PerformanceStats.cs`**: the five contract records verbatim (namespace `BotMercati.Core.Backtest`) plus `public static class Performance`. `Compute`:
- An empty curve gives all zeros.
- `FinalEquity` is the last equity.
- `Cagr = (last/first)^(365.25/days) − 1`, where `days = (lastTime − firstTime).TotalDays`. It is 0 if `days <= 0` or `first <= 0`.
- `MaxDrawdown` is the minimum of `equity/runningMax − 1`.
- `Sharpe = mean(r) / sampleStdev(r) × √252`, with `r_i = e_i/e_{i−1} − 1`. It is 0 with fewer than 2 returns or a stdev of 0.
- `WinRate`: walk the trades in order, keeping per-symbol quantity and cost (buy notional plus buy fee). Each Sell counts as one closed trip:
  - `pnl = Price × Qty − Fee − avgCost × Qty`; it is a win if `pnl > 0`.
  - Reduce quantity and cost proportionally.
  - `WinRate = wins / sells`, or 0 when there are no sells.
- `Exposure` is the argument as passed. `TradeCount = trades.Count`.

- [ ] **Step 4: Run to verify pass** — same filter. Expected: PASS (4 tests).

- [ ] **Step 5: Write the scripted strategy and the failing Backtester tests**

`ScriptedStrategy.cs` (usings: `BotMercati.Core.Model`, `BotMercati.Core.Strategies`):

```csharp
namespace BotMercati.Tests.Core;
public sealed class ScriptedStrategy(Func<MarketSnapshot, PositionState?, Signal> decide) : IStrategy
{
    public string Id => "scripted";
    public string ParamsHash => "test";
    public Signal Evaluate(MarketSnapshot s, PositionState? p, PortfolioContext pf) => decide(s, p);
}
```

`BacktesterTests.cs` (usings: `BotMercati.Core.Backtest`, `BotMercati.Core.Model`, `BotMercati.Core.Risk`, `BotMercati.Core.Strategies`, `BotMercati.Core.Tax`, `Xunit`):

```csharp
public class BacktesterTests
{
    static readonly Instrument Eni = new("ENI.MI", MarketKind.Stock, Venue.BorsaItaliana, "EUR", TaxCategory.Financial, "Eni");
    static readonly Instrument Btc = new("BTC/EUR", MarketKind.Crypto, Venue.Crypto, "EUR", TaxCategory.Crypto, "Bitcoin");
    static readonly DateTimeOffset Start = new(2026, 1, 5, 0, 0, 0, TimeSpan.Zero);
    static readonly RiskLimits NoLimits = new(MaxPositionWeight: 1m, MaxOrderEur: 1_000_000m, MaxOrdersPerDay: 1000, DailyLossLimit: 1m, MaxDrawdown: 1m);
    const string FewData = "Pochi dati: meno di 300 candele", Overfit = "Ottimizzare sul passato non garantisce risultati futuri.";

    static BacktestConfig Cfg(Instrument i, List<Candle> c, decimal fee = 0m, decimal slip = 0m, bool taxes = false,
        TaxRegime regime = TaxRegime.Amministrato, double inSample = 1.0) =>
        new(new[] { i }, new Dictionary<string, IReadOnlyList<Candle>> { [i.Symbol] = c }, new StrategyConfig("trend", null, null, null),
            10_000m, fee, slip, taxes, regime, NoLimits, inSample);
    static Signal BuySig(MarketSnapshot s, decimal? stop = null) => new(SignalAction.Buy, s.Instrument.Symbol, 0m, 1_000m, OrderPurpose.Entry, "in", stop);
    static Signal NoSig(MarketSnapshot s) => new(SignalAction.None, s.Instrument.Symbol, 0m, 0m, OrderPurpose.Entry, "");
    // buys 1 000 € on the close of day `buy`, sells everything on the close of day `sell`
    static ScriptedStrategy BuyThenSell(int buy, int sell, decimal? stop = null) => new((s, p) =>
        s.Daily.Count - 1 == buy ? BuySig(s, stop)
        : s.Daily.Count - 1 == sell && p is not null ? new Signal(SignalAction.Sell, s.Instrument.Symbol, 1m, 0m, OrderPurpose.Rebalance, "out")
        : NoSig(s));
    static List<Candle> Flat(int n) => SyntheticCandles.FromCloses(Enumerable.Repeat(100m, n), Start);

    [Fact] public void SignalOnClose_ExecutesNextOpen_WithSlippageAndFee()
    {
        var c = Flat(10);
        var t = Assert.Single(Backtester.Run(Cfg(Eni, c, fee: 0.001m, slip: 0.001m), BuyThenSell(0, 99)).Trades);
        Assert.Equal((c[1].Time, 100.1m), (t.Time, t.Price));
        Assert.Equal(1_000m, t.Quantity * t.Price + t.Fee, 6);
        Assert.Equal(t.Quantity * t.Price * 0.001m, t.Fee, 10);
    }
    [Fact] public void Stop_CheckedAgainstLow_GapFillsAtOpen_IntradayFillsAtStop()
    {
        var gap = Flat(5); gap[2] = gap[2] with { Open = 85m, High = 86m, Low = 80m, Close = 84m };
        var s1 = Backtester.Run(Cfg(Eni, gap), BuyThenSell(0, 99, stop: 91m)).Trades.Single(x => x.Side == OrderSide.Sell);
        Assert.Equal((gap[2].Time, 85m, 10m), (s1.Time, s1.Price, s1.Quantity));
        Assert.Contains("stop", s1.Reason);
        var dip = Flat(5); dip[2] = dip[2] with { Open = 95m, High = 96m, Low = 89m, Close = 90m };      // day-1 high 101 → stop 92
        Assert.Equal(92m, Backtester.Run(Cfg(Eni, dip), BuyThenSell(0, 99, stop: 91m)).Trades.Single(x => x.Side == OrderSide.Sell).Price);
    }
    [Fact] public void Taxes_Amministrato26Pct_CryptoDichiarativo33PctAtYearEnd()
    {
        var c = SyntheticCandles.FromCloses(new[] { 100m, 100m, 120m, 120m, 120m }, Start);
        var r = Backtester.Run(Cfg(Eni, c, taxes: true), BuyThenSell(0, 2));
        Assert.Equal((52m, 52m, 10_148m), (r.TaxesPaidEur, r.Trades.Single(t => t.Side == OrderSide.Sell).TaxEur, r.Stats.FinalEquity));
        Assert.Equal(0m, Backtester.Run(Cfg(Eni, c), BuyThenSell(0, 2)).TaxesPaidEur);
        var k = Backtester.Run(Cfg(Btc, c, taxes: true, regime: TaxRegime.Dichiarativo), BuyThenSell(0, 2));
        Assert.Equal((66m, 10_134m), (k.TaxesPaidEur, k.Stats.FinalEquity));
    }
    [Fact] public void BuyAndHold_InvestsAllAtFirstOpen()
    {
        var r = Backtester.Run(Cfg(Eni, SyntheticCandles.FromCloses(new[] { 100m, 110m, 150m }, Start)), BuyThenSell(99, 99));
        Assert.Equal((3, 15_000m, 10_000m), (r.Equity.Count, r.Equity[^1].BuyAndHold, r.Equity[^1].Equity));
    }
    [Fact] public void Warnings_FewCandlesAndOverfitting()
    {
        var shortR = Backtester.Run(Cfg(Eni, Flat(299)), BuyThenSell(99, 99));
        var longR = Backtester.Run(Cfg(Eni, Flat(300)), BuyThenSell(99, 99));
        Assert.Contains(FewData, shortR.Warnings); Assert.Contains(Overfit, shortR.Warnings);
        Assert.DoesNotContain(FewData, longR.Warnings); Assert.Contains(Overfit, longR.Warnings);
    }
    [Fact] public void InSampleFraction_SplitsStatsAndTrades()
    {
        var c = SyntheticCandles.FromCloses(Enumerable.Range(0, 400).Select(i => 100m + i), Start);
        var r = Backtester.Run(Cfg(Eni, c, inSample: 0.5), BuyThenSell(50, 300));
        Assert.Equal((400, 1, 1), (r.Equity.Count, r.Stats.TradeCount, r.OutOfSample!.TradeCount));
        Assert.Null(Backtester.Run(Cfg(Eni, c), BuyThenSell(50, 300)).OutOfSample);
    }
    [Fact] public void DailyLossHalt_RefusesLaterEntries()
    {
        var c = SyntheticCandles.FromCloses(new[] { 100m, 100m, 50m, 50m, 50m, 50m, 50m }, Start);
        var cfg = Cfg(Eni, c) with { Limits = new RiskLimits(MaxPositionWeight: 1m, MaxOrderEur: 1_000_000m) };
        var r = Backtester.Run(cfg, new ScriptedStrategy((s, p) => s.Daily.Count - 1 is 0 or 4 ? BuySig(s) : NoSig(s)));
        Assert.Single(r.Trades);
        Assert.Contains(r.Warnings, w => w.StartsWith("Blocco di rischio"));
        Assert.Contains("Ordini rifiutati dai limiti di rischio: 1", r.Warnings);
    }
    [Fact] public void CryptoSharpe_AnnualizedWithSqrt365()
    {
        var r = Backtester.Run(Cfg(Btc, SyntheticCandles.Zigzag(400, 100m, 0.015m, -0.01m, Start)), BuyThenSell(10, 999));
        var basis = Performance.Compute(r.Equity.Select(e => (e.Time, e.Equity)).ToList(), r.Trades, r.Stats.Exposure);
        Assert.Equal(basis.Sharpe * Math.Sqrt(365.0 / 252.0), r.Stats.Sharpe, 9);
    }
    [Fact] public void TrendStrategy_EndToEnd_IsDeterministic()
    {
        var closes = SyntheticCandles.Zigzag(300, 100m, 0.015m, -0.01m, Start).Select(x => x.Close).ToList();
        for (var i = 0; i < 200; i++) closes.Add(closes[^1] * (i % 2 == 0 ? 0.985m : 1.01m));
        var cfg = Cfg(Eni, SyntheticCandles.FromCloses(closes, Start)) with { Strategy = new StrategyConfig("trend", new TrendAtrParams(), null, null) };
        var a = Backtester.Run(cfg); var b = Backtester.Run(cfg);
        Assert.Contains(a.Trades, t => t.Side == OrderSide.Buy); Assert.Contains(a.Trades, t => t.Side == OrderSide.Sell);
        Assert.Equal(a.Trades, b.Trades); Assert.Equal(a.Stats, b.Stats);
    }
}
```

- [ ] **Step 6: Run to verify failure** — `dotnet test --filter "FullyQualifiedName~BacktesterTests"`. Expected: FAIL — build error CS0103, `Backtester` does not exist.

- [ ] **Step 7: Implement `Backtester.cs`**

**Entry points.** `Run(cfg)` creates the strategy with `StrategyFactory.Create(cfg.Strategy, sym => lastBuy.TryGetValue(sym, out var t) ? t : null)` over a run-local `Dictionary<string, DateTimeOffset> lastBuy`. Both overloads share one private core. Throw `ArgumentException` when `Instruments` is empty or a symbol's `Daily` series is missing or empty.

**State**: `cash`; a `PositionState` per symbol; an `ICostLedger` per symbol from `CostLedgerFactory.Create(CostLedgerFactory.MethodFor(cfg.Regime, inst.TaxCategory))`; `tax = new TaxLedger(cfg.Regime)`; `rm = new RiskManager(cfg.Limits)`; `pending[sym] = (Signal, signal-day close)`.

**Main loop:**

```text
dates = sorted distinct UTC dates of all candles; k = InSampleFraction < 1 ? floor(dates.Count * InSampleFraction) : dates.Count
(no split when k < 2 or dates.Count − k < 2)
B&H: at each instrument's first candle buy (InitialCapitalEur / Instruments.Count) / (Open*(1+slip)*(1+fee)) units (one BacktestTrade each, no taxes)
peak = dayStart = equity = InitialCapitalEur; halted = false; refused = 0
for each date d:
  ordersToday = 0
  for each instrument (cfg order) with candle c on d:
    1. pending signal → execute at c.Open (buy Open*(1+slip), sell Open*(1−slip)); clear pending
    2. pos.InitialStopDistance > 0 and c.Low <= ExitRules.StopPrice(pos) →
         sell all at min(c.Open, stop)*(1−slip), Purpose StopExit, Reason "stop (minimo del giorno)"
    3. pos → HighestPriceSinceEntry = max(Highest, c.High)
    4. now = c.Time + 1 day; snapshot = (inst, candles up to c, Quote(sym, c.Close, c.Close, c.Close, now), now);
       portfolio = (InitialCapitalEur, cash, qty × last close per held symbol, now);
       signal = strategy.Evaluate(...); Action != None → pending[sym] = (signal, c.Close)
  ApplyTaxes && Dichiarativo && (d is last date || next date's year != d.Year) → cash −= tax.TaxForYear(d.Year); taxesPaid += same
  equity = cash + Σ qty × last close; bhEquity = Σ bhQty × last close; exposure[d] = positionsValue / equity
  first rm.CheckHaltConditions(ctx(equity, peak, dayStart)).TriggerHalt → halted = true; warning $"Blocco di rischio il {d:dd/MM/yyyy}: {reason}"
  peak = max(peak, equity); dayStart = equity
```

**Executing an order** (steps 1 and 2):
- **Quantity**: Buy `spend = min(BuyAmountEur, cash, Limits.MaxOrderEur)`, `qty = spend / (price × (1 + fee))`; Sell `qty = pos.Quantity × SellFraction`. `fee = qty × price × FeeRate`.
- **Risk check**: every order goes through `rm.Check(new OrderRequest($"bt-{n}", sym, side, qty, price, purpose, reason), ctx)`. The context is `Budget = InitialCapitalEur`, equity/peak/day start from the last mark, `OrdersToday`, `PositionValueEurAfterOrder = (pos qty ± qty) × price`, `Quote(sym, price, price, price, c.Time)`, `Now = c.Time`, skew 0, `Halted = halted`, no anomaly. A refused order is dropped and counted in `refused`.
- **Buy fill**: `cash −= qty × price + fee`; `ledger.Buy(c.Time, qty, qty × price + (category == Crypto ? 0 : fee))`, since crypto fees are not deductible. A new position is `PositionState(sym, qty, price, price, stopDist, 0, strategy.Id, true)` with `stopDist = max(0, signalClose − Signal.StopPrice)`, or 0 without a StopPrice. Adding to a position takes the weighted average price and the max highest, and keeps the stop distance. Set `lastBuy[sym] = c.Time`.
- **Sell fill**: `cash += qty × price − fee`; `cost = ledger.Sell(c.Time, qty)`. If `ApplyTaxes`: `o = tax.Record(new Realization(sym, inst.TaxCategory, MarketCalendar.LocalDate(inst.Venue, c.Time), qty × price, cost, fee))` and `trade.TaxEur = o.TaxEur`; in Amministrato also `cash −= o.TaxEur` and `taxesPaid += o.TaxEur`. TakeProfit increments `TakeProfitStepsDone`. A position at quantity 0 is removed.
- Each executed order appends a `BacktestTrade` and increments `ordersToday`.

**Results**:
- `Equity` holds one `EquityPoint` per date. In-sample is points `[0, k)` plus trades with `Time < dates[k]`; out-of-sample is points `[k−1, end]` plus the remaining trades.
- `Stats` and `OutOfSample` = `Performance.Compute(segment, trades, mean exposure of segment)`. `BuyAndHoldStats` = `Compute(B&H in-sample curve, B&H trades, 1.0)`. All three get the crypto Sharpe rescale.
- `Warnings`, in order: `"Pochi dati: meno di 300 candele"` (any instrument with < 300 candles); the halt warning; `$"Ordini rifiutati dai limiti di rischio: {refused}"` (when > 0); always `"Ottimizzare sul passato non garantisce risultati futuri."`.

- [ ] **Step 8: Run to verify pass** — `dotnet test --filter "FullyQualifiedName~BacktesterTests|FullyQualifiedName~PerformanceTests"`. Expected: PASS (13 tests).

- [ ] **Step 9: Commit**

```powershell
dotnet test
git add src/BotMercati.Core/Backtest tests/BotMercati.Tests/Core/ScriptedStrategy.cs tests/BotMercati.Tests/Core/PerformanceTests.cs tests/BotMercati.Tests/Core/BacktesterTests.cs
git commit -m "feat(core): daily backtester with next-open execution, gap-aware stops, fees, Italian taxes and stats"
```

---

### Task 11: MarketEstimator

**Files:**
- Create: `src/BotMercati.Core/Estimates/MarketEstimator.cs` (`TrafficLight`, `PriceRange`, `Estimate`, `CryptoContext`, static `MarketEstimator`)
- Test: `tests/BotMercati.Tests/Core/MarketEstimatorTests.cs`

**Interfaces:**
Consumes: `Indicators.*` (Task 2); `Instrument`, `Candle`, `MarketKind` (Task 1); `TrendAtrStrategy.MomentumLookbackFor` (Task 7); `SyntheticCandles` (Task 7).
Produces: the Estimates contract types and methods.
- Fields are `double.NaN` when the history is too short. Task 21 must serialize NaN as `null`; the UI shows it as `—`.
- Horizons are counted in bars: stocks use week 5 and month 21 at 252 bars a year; crypto uses week 7 and month 30 at 365 bars a year.
- The UI shows `Explanations` verbatim.

- [ ] **Step 1: Write the failing tests**

```csharp
using BotMercati.Core.Estimates;
using BotMercati.Core.Indicators;
using BotMercati.Core.Model;
using Xunit;

namespace BotMercati.Tests.Core;

public class MarketEstimatorTests
{
    static readonly Instrument Eni = new("ENI.MI", MarketKind.Stock, Venue.BorsaItaliana, "EUR", TaxCategory.Financial, "Eni");
    static readonly Instrument Btc = new("BTC/EUR", MarketKind.Crypto, Venue.Crypto, "EUR", TaxCategory.Crypto, "Bitcoin");

    [Fact] public void Range_LognormalAroundLast()
    {
        var r = MarketEstimator.Range(100, 0.5, 365, 365);
        Assert.Equal(100 * Math.Exp(-0.5), r.Low68, 9);  Assert.Equal(100 * Math.Exp(0.5), r.High68, 9);
        Assert.Equal(100 * Math.Exp(-0.98), r.Low95, 9); Assert.Equal(100 * Math.Exp(0.98), r.High95, 9);
        var flat = MarketEstimator.Range(100, 0, 30, 365);
        Assert.Equal((100.0, 100.0), (flat.Low95, flat.High95));
    }
    [Fact] public void Uptrend_IsGreen()
    {
        var e = MarketEstimator.Estimate(Eni, SyntheticCandles.Zigzag(300, 100m, 0.015m, -0.01m));
        Assert.True(e.AboveSma200 && e.Mom6m > 0 && e.Rsi14 < 70);
        Assert.Equal(TrafficLight.Green, e.Light);
        Assert.Contains("Semaforo verde: tendenza e momentum positivi.", e.Explanations);
        Assert.Contains(e.Explanations, x => x.StartsWith("Negli ultimi 6 mesi il prezzo è salito del "));
    }
    [Fact] public void Downtrend_IsRed_Overbought_IsYellow()
    {
        var down = MarketEstimator.Estimate(Eni, SyntheticCandles.Zigzag(300, 100m, 0.01m, -0.015m));
        Assert.Equal(TrafficLight.Red, down.Light);
        Assert.Contains("Il prezzo è sotto la media degli ultimi 200 giorni: tendenza di fondo debole.", down.Explanations);
        var hot = MarketEstimator.Estimate(Eni, SyntheticCandles.Zigzag(300, 100m, 0.01m, 0.01m));     // RSI 100
        Assert.Equal(TrafficLight.Yellow, hot.Light);
        Assert.Contains("RSI sopra 70: il prezzo è salito molto in poco tempo (ipercomprato).", hot.Explanations);
    }
    [Fact] public void Horizons_Volatility_Momentum_UseMarketCalendar()
    {
        var c = SyntheticCandles.Zigzag(400, 100m, 0.015m, -0.01m);
        var closes = Indicators.Closes(c);
        var s = MarketEstimator.Estimate(Eni, c);
        Assert.Equal(Indicators.AnnualizedVolatility(closes.TakeLast(253).ToList(), 252), s.AnnualVol, 12);
        Assert.Equal(MarketEstimator.Range(s.Last, s.AnnualVol, 5, 252), s.Week);
        Assert.Equal(MarketEstimator.Range(s.Last, s.AnnualVol, 21, 252), s.Month);
        Assert.Equal(Indicators.Momentum(closes, 126), s.Mom6m, 12);
        var k = MarketEstimator.Estimate(Btc, c);
        Assert.Equal(MarketEstimator.Range(k.Last, k.AnnualVol, 7, 365), k.Week);
        Assert.Equal(MarketEstimator.Range(k.Last, k.AnnualVol, 30, 365), k.Month);
        Assert.Equal(Indicators.Momentum(closes, 182), k.Mom6m, 12);
        Assert.Equal(Indicators.HighLow(closes, 365).High, k.High52w, 12);
    }
    [Fact] public void ShortHistory_NaNFields_Yellow_Explained()
    {
        var e = MarketEstimator.Estimate(Eni, SyntheticCandles.Zigzag(50, 100m, 0.015m, -0.01m));
        Assert.False(e.AboveSma200); Assert.True(double.IsNaN(e.Mom6m)); Assert.Equal(TrafficLight.Yellow, e.Light);
        Assert.Contains("Dati insufficienti per la media a 200 giorni.", e.Explanations);
        Assert.Throws<ArgumentException>(() => MarketEstimator.Estimate(Eni, Array.Empty<Candle>()));
    }
    [Fact] public void Crypto_HalvingCycleMonths()
    {
        var c = MarketEstimator.Crypto(new DateOnly(2026, 11, 30), 22, "Extreme Fear", null);
        Assert.Equal((31, 16), (c.MonthsSinceHalving, c.MonthsToNextHalving));
        Assert.Equal(((int?)22, "Extreme Fear", (double?)null), (c.FearGreed, c.FearGreedLabel, c.FundingRate));
        Assert.Equal(0, MarketEstimator.Crypto(new DateOnly(2028, 5, 1), null, null, null).MonthsToNextHalving);
    }
}
```

- [ ] **Step 2: Run to verify failure** — `dotnet test --filter "FullyQualifiedName~MarketEstimatorTests"`. Expected: FAIL — build error CS0246, `MarketEstimator` not found.

- [ ] **Step 3: Implement** in namespace `BotMercati.Core.Estimates`, with the types verbatim from the contract and the indicators called through `using Ind = BotMercati.Core.Indicators.Indicators;` (see Task 7).

**`Range`**: `s = annualVol × √(days / periodsPerYear)` → `PriceRange(last·e^−s, last·e^s, last·e^−1.96s, last·e^1.96s)`.

**`Estimate`** (an empty `daily` throws `ArgumentException("nessuna candela")`). Let `ppy = Crypto ? 365 : 252`, `closes = Ind.Closes(daily)`, `Last = closes[^1]`, `sma = Ind.Sma(closes, 200)`.
- **Trend**: `AboveSma200 = !NaN(sma[^1]) && Last > sma[^1]`. `Sma200Slope20d = sma[^1] / sma[^21] − 1`, NaN when `Count < 21`.
- **Momentum and oscillators**: `MomXm = Momentum(closes, TrendAtrStrategy.MomentumLookbackFor(market, 21|63|126|252))`. `Rsi14 = Rsi(closes, 14)[^1]`. `AtrPct = Atr(daily, 14)[^1] / Last`.
- **Volatility and ranges**: `AnnualVol = AnnualizedVolatility(last min(Count, ppy + 1) closes, ppy)`. `Week = Range(Last, AnnualVol, Crypto ? 7 : 5, ppy)`, `Month = Range(Last, AnnualVol, Crypto ? 30 : 21, ppy)`. `DrawdownFromMax = DrawdownFromMax(closes)`. `(High52w, Low52w) = HighLow(closes, ppy)`.
- **Light**: Green if `AboveSma200 && Mom6m > 0 && Rsi14 < 70`; Red if `!AboveSma200 && Mom6m < 0`; otherwise Yellow.

**`Explanations`**, in order, with `pct(x) = (|x|·100).ToString("0.0", it-IT) + "%"`:
1. SMA200: sma NaN → `"Dati insufficienti per la media a 200 giorni."`; above → `"Il prezzo è sopra la media degli ultimi 200 giorni: tendenza di fondo positiva."`; below → `"Il prezzo è sotto la media degli ultimi 200 giorni: tendenza di fondo debole."`
2. Mom6m not NaN → `$"Negli ultimi 6 mesi il prezzo è {(Mom6m >= 0 ? "salito" : "sceso")} del {pct(Mom6m)}."`
3. RSI: `>= 70` → `"RSI sopra 70: il prezzo è salito molto in poco tempo (ipercomprato)."`; `<= 30` → `"RSI sotto 30: il prezzo è sceso molto in poco tempo (ipervenduto)."`
4. AnnualVol not NaN → `$"Volatilità annua del {pct(AnnualVol)}: più è alta, più la forbice di prezzo è ampia."`
5. Light: Green → `"Semaforo verde: tendenza e momentum positivi."`; Yellow → `"Semaforo giallo: segnali misti, meglio aspettare conferme."`; Red → `"Semaforo rosso: tendenza e momentum negativi."`

**`Crypto`**: the last halving is `new DateOnly(2024, 4, 20)` and the next estimate `new DateOnly(2028, 4, 15)`. Whole months from `a` to `b` = `(b.Year − a.Year)·12 + b.Month − a.Month − (b.Day < a.Day ? 1 : 0)`, floored at 0. The other arguments pass through unchanged.

- [ ] **Step 4: Run to verify pass** — same filter. Expected: PASS (6 tests).

- [ ] **Step 5: Commit**

```powershell
dotnet test
git add src/BotMercati.Core/Estimates tests/BotMercati.Tests/Core/MarketEstimatorTests.cs
git commit -m "feat(core): market estimator with lognormal ranges, traffic light and halving cycle"
```

---

## Contract additions (part A2)

```csharp
// ---- BotMercati.Core.Risk (Task 6) ----
public sealed class RiskManager { public static bool IsProtective(OrderPurpose purpose); }   // StopExit, EmergencyStop

// ---- BotMercati.Core.Strategies (Task 7) ----
public static class ExitRules {
  public static decimal StopPrice(PositionState position);                             // max(entry, highest) − InitialStopDistance
  public static decimal EmergencyStopPrice(PositionState position, TrendAtrParams p);  // max(entry, highest) − EmergencyStopFactor × InitialStopDistance
}
public sealed class TrendAtrStrategy { public static int MomentumLookbackFor(MarketKind market, int tradingDays); }  // crypto: tradingDays*365/252 (126 → 182)

// ---- BotMercati.Core.Paper (Task 9) ----
public sealed class PaperExchange {
  public static PaperExchange Restore(IReadOnlyDictionary<string, decimal> balances, IEnumerable<OrderRequest> openOrders, decimal feeRate, IClock clock);
}

// ---- BotMercati.Core.Backtest (Task 10) ----
public static class Backtester { public static BacktestResult Run(BacktestConfig cfg, IStrategy strategy); }   // cfg.Strategy ignored

// ---- tests/BotMercati.Tests (test support, namespace BotMercati.Tests.Core) ----
public static class SyntheticCandles { public static List<Candle> FromCloses(IEnumerable<decimal> closes, DateTimeOffset? start = null, decimal wick = 0.01m);
                                       public static List<Candle> Zigzag(int count, decimal startPrice, decimal up, decimal down, DateTimeOffset? start = null); }
public sealed class ScriptedStrategy(Func<MarketSnapshot, PositionState?, Signal> decide) : IStrategy;
```

Conventions other tasks rely on (no new signatures):
- **Strategies**: ids are `"trend"`, `"pac"` and `"rebalance"`. `Signal.SellFraction` is relative to the current quantity. `TrendAtrStrategy` trims a held position above `1.25 × MaxPositionWeight` of the budget back to `MaxPositionWeight` (`Rebalance`, `"taglio al peso massimo"`), so callers fill `PortfolioContext.PositionValuesEur` with the market's held positions. `TrendAtrParams.MomentumLookback` is always in trading days (default 126); crypto converts it with `MomentumLookbackFor`, so config must never store 182. The caller increments `TakeProfitStepsDone` after a TakeProfit fill. When an entry fills, `InitialStopDistance = reference price − Signal.StopPrice`. Between daily closes, live stop checks call `ExitRules.Evaluate(..., double.NaN, ...)`.
- **Risk**: protective orders skip every `Check` limit except stale data and clock skew. PAC and rebalance buys are exempt from `MaxPositionWeight`.
- **Other**: `PerformanceStats.MaxDrawdown` is ≤ 0. `Estimate` doubles may be NaN, and Task 21 serializes them as null. `PaperExchange` sets `ExchangeOrderId` to `"paper-" + ClientOrderId`. In Core, call the indicators through the `Ind` alias, because a bare `Indicators` inside `BotMercati.Core.*` resolves to the namespace, not the class.

### Task 12: Engine scaffold: options, paths, config, secrets, password hashing, scrubbing logger

**Files:**
- Create: `src/BotMercati.Engine/BotMercati.Engine.csproj`, `src/BotMercati.Engine/Program.cs`, `src/BotMercati.Engine/EngineOptions.cs`, `src/BotMercati.Engine/AppPaths.cs` (`AppPaths`, `EnginePaths`), `src/BotMercati.Engine/EngineHost.cs`
- Create: `src/BotMercati.Engine/Config/AppConfig.cs`, `Config/ConfigStore.cs`, `Config/SecretStore.cs`, `Config/PasswordHasher.cs`, `src/BotMercati.Engine/Logging/ScrubbingLogger.cs`
- Modify: `BotMercati.sln`, `tests/BotMercati.Tests/BotMercati.Tests.csproj`
- Test: `tests/BotMercati.Tests/Engine/TestSupport.cs`, `Engine/EngineOptionsTests.cs`, `Engine/ConfigStoreTests.cs`, `Engine/SecretStoreTests.cs`, `Engine/PasswordHasherTests.cs`, `Engine/ScrubbingLoggerTests.cs`

**Interfaces:**
- Consumes: `IClock`, `SystemClock`, `Venue` (Task 1); `HolidayTables.Override` (Task 3); `TaxRegime`, `Basket` (Task 4); `CarriedLoss` (Task 5); `RiskLimits` (Task 6); `TrendAtrParams`, `StrategyConfig` (Tasks 7–8).
- Produces (signatures in Contract additions): `EngineOptions.Parse`, `EnginePaths`, `AppPaths` (contract members + `ResolveHome`, `Current`), `EngineHost.Build/Version`, `AppConfig` and its section classes, `ConfigStore` (contract + `Current`, `LoadWarning`, `JsonOptions`), `SecretStore` (contract + `CurrentValues`, `LoadWarning`), `SecretNames`, `PasswordHasher`, `ScrubbingLoggerProvider`, `LogScrubber`; test support `TempDir`, `Fixture`. Namespaces `BotMercati.Engine`, `.Config`, `.Logging`; tests `BotMercati.Tests.Engine`. Task 22 writes both `LoadWarning`s to the journal as kind `alert`.

- [ ] **Step 1: Create the Engine project and wire references**

```powershell
dotnet new web -o src/BotMercati.Engine
Remove-Item src/BotMercati.Engine/appsettings*.json, src/BotMercati.Engine/Properties -Recurse
dotnet sln add src/BotMercati.Engine/BotMercati.Engine.csproj
dotnet add src/BotMercati.Engine reference src/BotMercati.Core
dotnet add src/BotMercati.Engine package System.Security.Cryptography.ProtectedData --version 8.0.0
dotnet add tests/BotMercati.Tests reference src/BotMercati.Engine
```
Engine csproj (Sdk.Web): `TargetFramework` `net8.0-windows`, `OutputType` `Exe`, `RootNamespace` `BotMercati.Engine`, `Version` `0.1.0`, `<InternalsVisibleTo Include="BotMercati.Tests" />`. Tests csproj: add `<FrameworkReference Include="Microsoft.AspNetCore.App" />`.

- [ ] **Step 2: Write the failing tests**

Every Engine test file: `namespace BotMercati.Tests.Engine;` plus the `using` lines it needs (`BotMercati.Engine[.Config|.Logging|.Data|.Market|.Exchange|.Security]`, `BotMercati.Core.*`, `System.Net`, `System.Text.Json`, `System.Text.RegularExpressions`, `System.Globalization`, `Microsoft.Extensions.Logging`).

`TestSupport.cs` (shared by Tasks 12–22):
```csharp
public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "BotMercatiTests", Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
}
public static class Fixture { public static string Text(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)); }
```
`EngineOptionsTests.cs`:
```csharp
public class EngineOptionsTests
{
    [Fact] public void Parse_DefaultsFlagsAndForbiddenPorts()
    {
        Assert.Equal(new EngineOptions(false, false, 8790, null), EngineOptions.Parse([]));
        Assert.Equal(new EngineOptions(true, false, 8795, null), EngineOptions.Parse(["--headless", "--port", "8795"]));
        Assert.True(EngineOptions.Parse(["--selftest"]).SelfTest);
        foreach (var port in new[] { "8765", "8779", "47420", "80", "abc" })
            Assert.Throws<ArgumentException>(() => EngineOptions.Parse(["--port", port]));
        Assert.Throws<ArgumentException>(() => EngineOptions.Parse(["--live"]));
    }
    [Fact] public void Paths_HonourBotMercatiHome()
    {
        const string local = @"C:\Users\SHC\AppData\Local";
        Assert.Equal(@"D:\bm", AppPaths.ResolveHome(@"D:\bm", local));
        Assert.Equal(@"C:\Users\SHC\AppData\Local\BotMercati", AppPaths.ResolveHome("  ", local));
        var p = new EnginePaths(@"D:\bm");
        Assert.Equal((@"D:\bm\data\config.json", @"D:\bm\data\secrets.bin", @"D:\bm\data\botmercati.db"), (p.ConfigFile, p.SecretsFile, p.Database));
        Assert.Equal((@"D:\bm\data\backups", @"D:\bm\data\logs", @"D:\bm\webview2"), (p.Backups, p.Logs, p.WebView2));
    }
}
```
`ConfigStoreTests.cs`:
```csharp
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
}
```
`SecretStoreTests.cs`:
```csharp
public class SecretStoreTests
{
    [Fact] public void SetGet_EncryptedAtRest_Last4()
    {
        using var dir = new TempDir();
        var path = dir.File("secrets.bin");
        new SecretStore(path).Set(SecretNames.ExchangeApiKey, "ABCDEFGH12345678");
        var s = new SecretStore(path);
        Assert.Equal(("ABCDEFGH12345678", true, "5678"), (s.Get(SecretNames.ExchangeApiKey), s.IsSet(SecretNames.ExchangeApiKey), s.Last4(SecretNames.ExchangeApiKey)));
        var raw = File.ReadAllBytes(path);
        Assert.Equal(-1, raw.AsSpan().IndexOf("ABCDEFGH12345678"u8));
        Assert.Equal(-1, raw.AsSpan().IndexOf("exchange.apiKey"u8));
        Assert.Contains("ABCDEFGH12345678", s.CurrentValues());
        s.Set(SecretNames.TelegramToken, "abc");
        Assert.Equal("****", s.Last4(SecretNames.TelegramToken));
        s.Remove(SecretNames.ExchangeApiKey);
        Assert.False(new SecretStore(path).IsSet(SecretNames.ExchangeApiKey));
        Assert.Null(s.Last4(SecretNames.ExchangeApiKey));
    }
    [Fact] public void UnreadableFile_StartsEmptyWithWarning()
    {
        using var dir = new TempDir();
        File.WriteAllBytes(dir.File("secrets.bin"), [1, 2, 3, 4, 5]);
        var s = new SecretStore(dir.File("secrets.bin"));
        Assert.Null(s.Get(SecretNames.TelegramToken));
        Assert.Equal("Segreti non leggibili con l'utente Windows attuale: reinserisci chiavi e token.", s.LoadWarning);
    }
}
```
`PasswordHasherTests.cs`:
```csharp
public class PasswordHasherTests
{
    [Fact] public void Hash_FormatVerifyAndMalformed()
    {
        var h = PasswordHasher.Hash("Password123!");
        var parts = h.Split('$');
        Assert.Equal(("pbkdf2", "210000", 4), (parts[0], parts[1], parts.Length));
        Assert.Equal((16, 32), (Convert.FromBase64String(parts[2]).Length, Convert.FromBase64String(parts[3]).Length));
        Assert.True(PasswordHasher.Verify("Password123!", h));
        Assert.False(PasswordHasher.Verify("password123!", h));
        Assert.NotEqual(h, PasswordHasher.Hash("Password123!"));                                // random salt
        foreach (var bad in new[] { "", "pbkdf2$abc$AAAA$AAAA", "md5$1$AAAA$AAAA", "pbkdf2$210000$***$AAAA" })
            Assert.False(PasswordHasher.Verify("x", bad));
    }
    [Fact] public void Verify_KnownVector_Pbkdf2Sha256() =>                                     // salt = bytes 0..15
        Assert.True(PasswordHasher.Verify("Password123!", "pbkdf2$210000$AAECAwQFBgcICQoLDA0ODw==$XHbgGSAH9AFeNwN3+l/oKCx9aTEMnCd0DX4LEvoXr/s="));
}
```
`ScrubbingLoggerTests.cs`:
```csharp
public class ScrubbingLoggerTests
{
    [Fact] public void Scrub_SecretValuesQueryParamsTelegramUrlsAndJson()
    {
        Assert.Equal("chiave *** usata", LogScrubber.Scrub("chiave k3yV4lue-XYZ usata", ["k3yV4lue-XYZ"]));
        Assert.Equal("GET /x?apiKey=***&secret=***&symbol=BTC", LogScrubber.Scrub("GET /x?apiKey=abc123&secret=def&symbol=BTC", []));
        Assert.Equal("/api/stream?token=***", LogScrubber.Scrub("/api/stream?token=0123abcd", []));
        Assert.Equal("POST https://api.telegram.org/bot***/sendMessage", LogScrubber.Scrub("POST https://api.telegram.org/bot123456:AAF-x_y/sendMessage", []));
        Assert.Equal("{\"apiKey\":\"***\",\"n\":1}", LogScrubber.Scrub("{\"apiKey\":\"zzz\",\"n\":1}", []));
    }
    [Fact] public void LogLineContainingSecret_IsScrubbedInFile()
    {
        using var dir = new TempDir();
        const string secret = "S3cr3t-Value-99";
        using (var provider = new ScrubbingLoggerProvider(dir.Path, () => [secret]))
        {
            var log = provider.CreateLogger("Test");
            log.LogInformation("token {Token} caricato", secret);
            log.LogError(new InvalidOperationException("chiave " + secret + " rifiutata"), "errore exchange");
        }
        var text = string.Concat(Directory.GetFiles(dir.Path, "engine-*.log").Select(File.ReadAllText));
        Assert.Contains("token *** caricato", text);
        Assert.Contains("chiave *** rifiutata", text);
        Assert.DoesNotContain(secret, text);
    }
}
```

- [ ] **Step 3: Run the tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~EngineOptionsTests|FullyQualifiedName~ConfigStoreTests|FullyQualifiedName~SecretStoreTests|FullyQualifiedName~PasswordHasherTests|FullyQualifiedName~ScrubbingLoggerTests"`
Expected: FAIL — build error CS0246 (`EngineOptions`, `ConfigStore`, `SecretStore`, … not found).

- [ ] **Step 4: Implement `EngineOptions.cs`, `AppPaths.cs`, `Config/AppConfig.cs`, `Config/ConfigStore.cs`**

- `EngineOptions.Parse`: `--headless`, `--selftest`, `--port <n>` (1024–65535, never KAIRA's 8765, 8766, 8769, 8770, 8779, 47420); anything else → `ArgumentException` with Italian text (`"Porta non valida: 8765 (riservata a KAIRA)"`). `Parse` never sets `Home`.
- `AppPaths.ResolveHome`: trimmed non-blank env value wins, else `localAppData\BotMercati`; `Home` reads `BOTMERCATI_HOME` on every access; the contract properties delegate to `Current = new EnginePaths(Home)`. `EnginePaths`: `Data = Home\data` with the files of the test, `App = Home\app`, `WebView2 = Home\webview2`; `EnsureCreated()` creates `Data`, `Backups`, `Logs`.
- `AppConfig` defaults: crypto `ExchangeId "bitvavo"` (spec 18: Bitvavo is the reference exchange), `BudgetEur 0` (spec 17.1), watchlist `BTC/EUR`, `ETH/EUR`, strategy `new StrategyConfig("trend", new TrendAtrParams(), null, null)` (`MomentumLookback` stays 126 trading days: `TrendAtrStrategy.MomentumLookbackFor` already converts it to 182 calendar days for crypto, so storing 182 would give 263; keeping the defaults also keeps the `ParamsHash` equal to the UI's untouched `trend: null`); stocks `BudgetEur 0`, watchlist `ENI.MI`, `ISP.MI`, strategy `new StrategyConfig("trend", new TrendAtrParams(), null, null)`, `Regime Amministrato`; `Tax.CryptoRegime Dichiarativo`; `Risk new RiskLimits()`; `Email.Port 587`; `LanPort 8791`; `Paper.InitialEur 10000`; `LogMaxFileMb 5`. The stock regime lives only in `Stocks.Regime` (Task 21 maps `/api/settings/tax` `stocksRegime` to it). `ApplyCalendarOverrides()` calls `HolidayTables.Override(o.Venue, o.Year, o.Holidays, o.EarlyCloses?.ToDictionary(e => e.Date, e => e.Close))` per entry and never `ResetOverrides` (removing an override takes effect at restart).
- `ConfigStore.JsonOptions`: `new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true, Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } }` (Task 21 reuses it for HTTP JSON).
- `Load`: missing file → defaults, no warning. Empty file or `JsonException` → rename it to `config.json.corrupt-yyyyMMddHHmmss` (so the next `Save` cannot copy garbage over the good `.bak`), load `config.json.bak` with the warning of the test; backup also missing/unreadable → defaults + `"Configurazione danneggiata e copia di riserva non leggibile: caricati i valori predefiniti."`. Sets `Current`.
- `Save` (under a lock): create the directory; write `config.json.tmp` with `FileOptions.WriteThrough` + `Flush(true)`; then up to 4 attempts, waiting 100, 200, 400 ms after an `IOException`/`UnauthorizedAccessException`, each doing `File.Copy(path, path + ".bak", true)` (only when `path` exists) then `File.Move(tmp, path, overwrite: true)`; rethrow the last failure. Sets `Current = cfg`.

- [ ] **Step 5: Implement `Config/SecretStore.cs` and `Config/PasswordHasher.cs`**

- `SecretStore`: file = `ProtectedData.Protect(UTF-8 JSON of Dictionary<string,string>, "BotMercati.secrets.v1"u8.ToArray(), DataProtectionScope.CurrentUser)`, written with the `ConfigStore` `.tmp` → `File.Move` sequence (no `.bak`); loaded once in the constructor and kept in memory under a lock. `CryptographicException`/bad JSON → empty dictionary + the warning of the test; the unreadable file is renamed to `secrets.bin.unreadable-yyyyMMddHHmmss` on the next `Set`. `Last4`: null when not set, `"****"` when shorter than 8 chars, else the last 4. `CurrentValues()`: values of length ≥ 4. Values are never logged.
- `PasswordHasher.Hash`: `ArgumentException` for null/empty; 16-byte random salt; `Rfc2898DeriveBytes.Pbkdf2(password, salt, 210000, HashAlgorithmName.SHA256, 32)`; `pbkdf2$210000$<salt b64>$<hash b64>`. `Verify`: 4 parts, prefix `pbkdf2`, iterations parsed (≥ 100000), base64 decoded inside `try`, recompute with the stored iterations and length, compare with `CryptographicOperations.FixedTimeEquals`; any parse failure → false.

- [ ] **Step 6: Implement `Logging/ScrubbingLogger.cs`**

- `LogScrubber.Scrub`: replace each secret (ordinal, longest first) with `***`; then, case-insensitive, `\b(apiKey|api_key|secret|token|password|passphrase|signature)=[^&\s"']+` → `$1=***`, `"(apiKey|secret|token|password|passphrase)"\s*:\s*"[^"]*"` → `"$1":"***"`, `bot\d+:[A-Za-z0-9_-]+` → `bot***`.
- `ScrubbingLoggerProvider`: one `lock`-synchronised writer shared by all loggers; line `yyyy-MM-ddTHH:mm:ss.fffZ [INF] Category: message`, then `exception.ToString()`; the whole text goes through `Scrub(text, secretValues())` before reaching the file and (when `writeToConsole`) the console. File `engine-yyyyMMdd.log` (UTC); when it would exceed `maxFileBytes` roll to `engine-yyyyMMdd-N.log`; after a roll delete the oldest files beyond `maxFiles`, ordered by (date, N) parsed from the name. `IsEnabled`: `Information` and above.

- [ ] **Step 7: Implement `EngineHost.cs` and `Program.cs`**

- `EngineHost.Build(options, configure)`: `paths = options.Home is null ? AppPaths.Current : new EnginePaths(options.Home)`; `EnsureCreated()`; `WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory, WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot") })`; `ConfigStore(paths.ConfigFile).Load()` + `ApplyCalendarOverrides()`; `SecretStore(paths.SecretsFile)`; singletons `options`, `paths`, both stores, `IClock` → `SystemClock`; `Logging.ClearProviders()` + `ScrubbingLoggerProvider(paths.Logs, secrets.CurrentValues, writeToConsole: !options.Headless, maxFileBytes: cfg.LogMaxFileMb * 1_048_576L)`, minimum `Warning` for `Microsoft.AspNetCore` and `System.Net.Http.HttpClient`; Kestrel `Listen(IPAddress.Loopback, options.Port)` (Task 13 replaces it); `configure?.Invoke(builder)` last (tests replace services); log both load warnings; return `builder.Build()` unstarted. `Version` = informational version without the `+commit` suffix.
- `Program.Main(string[] args) : Task<int>`: `ArgumentException` from `Parse` → stderr, exit 64; `--selftest` → print `Selftest non ancora disponibile.`, exit 0 (Task 22 replaces the branch with `SelfTest.RunAsync`, outside the mutex); else `new Mutex(true, @"Global\BotMercati.Engine", out var created)`, not created → `BotMercati Engine è già in esecuzione.` exit 2; `Build` + `RunAsync`; `IOException` from Kestrel start → `Porta {port} occupata.` exit 3.

- [ ] **Step 8: Run the tests to verify they pass**

Run: the Step 3 filter → Expected: PASS (13 tests). Then `dotnet test` → Expected: PASS.
Run: `$env:BOTMERCATI_HOME="$env:TEMP\bm-dev"; dotnet run --project src/BotMercati.Engine -- --port 8795` → Expected: starts without exceptions, `engine-*.log` appears in `$env:TEMP\bm-dev\data\logs`; stop with Ctrl+C.

- [ ] **Step 9: Commit**

```powershell
git add BotMercati.sln src/BotMercati.Engine tests/BotMercati.Tests/BotMercati.Tests.csproj tests/BotMercati.Tests/Engine
git commit -m "feat(engine): scaffold with paths, atomic config, DPAPI secrets, PBKDF2 and scrubbing logger"
```

---

### Task 13: Security middleware, LAN auth, UI serving with token injection, `/api/health`

**Files:**
- Create: `src/BotMercati.Engine/Security/SecurityMiddleware.cs` (`SessionToken`, `SecurityMiddleware`), `src/BotMercati.Engine/Security/LanAuth.cs` (`LoginResult`, `LanAuth`), `src/BotMercati.Engine/Api/EndpointsSecurity.cs`, `src/BotMercati.Engine/wwwroot/index.html` (placeholder, Task 23 replaces it)
- Modify: `src/BotMercati.Engine/EngineHost.cs`, `src/BotMercati.Engine/BotMercati.Engine.csproj`, `tests/BotMercati.Tests/BotMercati.Tests.csproj`
- Test: `tests/BotMercati.Tests/Engine/EngineTestHost.cs`, `Engine/LanAuthTests.cs`, `Engine/SecurityMiddlewareTests.cs`

**Interfaces:**
- Consumes: `EngineHost.Build`, `EngineOptions`, `EnginePaths`, `ConfigStore.Current`, `SecuritySettings`, `PasswordHasher`, `TempDir` (Task 12); `IClock`, `FakeClock` (Task 1).
- Produces: `SessionToken`, `LanAuth`, `LoginResult`, `SecurityMiddleware`, `EndpointsSecurity.MapSecurityEndpoints`, `EngineHost.ListenEndpoints`; test support `EngineTestHost` (all API tests of Tasks 21–22 use it). Rules for Tasks 21 and 23: `/api/*` needs `X-BM-Token` from loopback and the `bm_session` cookie from other addresses; GET `/api/stream` and GET `/api/journal.csv` also accept `?token=` (EventSource and download links cannot set headers), and `/api/stream` must flush its headers immediately; POST/PUT/PATCH/DELETE on `/api/*` need `Origin == "http://" + Host`; error bodies `{ error, message }` with codes `bad_host` 403, `bad_origin` 403, `unauthorized` 401, `lan_disabled` 404, `password_not_set` 409, `wrong_password` 401, `rate_limited` 429. The UI's `index.html` contains `<head>` and no `bm-token` meta; the server inserts `<meta name="bm-token" content="...">` right after `<head>`, with an empty token for non-loopback clients.

- [ ] **Step 1: Add the test host package and copy `wwwroot` to output**

```powershell
dotnet add tests/BotMercati.Tests package Microsoft.AspNetCore.TestHost --version 8.0.11
```
Engine csproj: `<ItemGroup><Content Update="wwwroot\**" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>`. `wwwroot/index.html`: `<!doctype html><html lang="it"><head><meta charset="utf-8"><title>Bot Mercati</title></head><body><p>Bot Mercati</p></body></html>`.

- [ ] **Step 2: Write `EngineTestHost.cs` and the failing tests**

`EngineTestHost.StartAsync`: new `TempDir`; `ConfigStore(new EnginePaths(home).ConfigFile)`: `Load()`, apply `config`, `Save`; `EngineHost.Build(new EngineOptions(Headless: true, Port: 8790, Home: home), b => { b.WebHost.UseTestServer(); b.Services.AddSingleton<IStartupFilter, TestRemoteIpFilter>(); builder?.Invoke(b); })`; `app?.Invoke(wa)`; `await wa.StartAsync()`; `Client = wa.GetTestClient()`; `Token = wa.Services.GetRequiredService<SessionToken>().Value`. The private `TestRemoteIpFilter` adds a first middleware that sets `Connection.RemoteIpAddress` from header `X-Test-Remote-Ip` (default `IPAddress.Loopback`). `Req` uses the absolute URI `http://{host}{path}` (TestServer takes Host from it), adds `X-BM-Token` when `withToken`, `X-Test-Remote-Ip` when `remoteIp` is set, and `Origin`: `SameOrigin` → `http://{host}` on POST/PUT/PATCH/DELETE only, `null` → none, other values verbatim. `DisposeAsync`: stop, dispose, delete the temp dir.

`LanAuthTests.cs`:
```csharp
public class LanAuthTests
{
    [Fact] public void RateLimit_FiveAttemptsPerTenMinutesPerIp_SessionsExpire()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero));
        var auth = new LanAuth(clock); var hash = PasswordHasher.Hash("Giusta-123");
        for (var i = 0; i < 5; i++) Assert.Equal("wrong_password", auth.TryLogin("192.168.1.50", "sbagliata", hash).Error);
        var blocked = auth.TryLogin("192.168.1.50", "Giusta-123", hash);
        Assert.Equal((false, "rate_limited"), (blocked.Ok, blocked.Error));
        Assert.True(auth.TryLogin("192.168.1.51", "Giusta-123", hash).Ok);                      // other IP unaffected
        Assert.Equal("password_not_set", auth.TryLogin("192.168.1.52", "x", null).Error);
        clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        var ok = auth.TryLogin("192.168.1.50", "Giusta-123", hash);
        Assert.True(ok.Ok); Assert.True(auth.IsValidSession(ok.SessionId));
        Assert.False(auth.IsValidSession("nope")); Assert.False(auth.IsValidSession(null));
        clock.Advance(TimeSpan.FromHours(12) + TimeSpan.FromSeconds(1));
        Assert.False(auth.IsValidSession(ok.SessionId));
    }
}
```
`SecurityMiddlewareTests.cs` (adds `using System.Net.Http.Json; using Microsoft.AspNetCore.Builder; using Microsoft.AspNetCore.Http;`):
```csharp
public class SecurityMiddlewareTests
{
    const string Csp = "default-src 'self'; img-src 'self' data:; style-src 'self'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'";
    const string LanHost = "192.168.1.10:8791", Phone = "192.168.1.50";
    static Task<EngineTestHost> Start(Action<AppConfig>? cfg = null) => EngineTestHost.StartAsync(cfg, app: a =>
    {
        a.MapGet("/api/test/echo", () => Results.Ok(new { ok = true }));
        a.MapPost("/api/test/echo", () => Results.Ok(new { ok = true }));
    });
    static void Lan(AppConfig c) { c.Security.LanEnabled = true; c.Security.PasswordHash = PasswordHasher.Hash("Giusta-123"); }
    static async Task<HttpStatusCode> Status(EngineTestHost h, HttpRequestMessage r)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));                     // /api/stream never ends
        using var res = await h.Client.SendAsync(r, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        return res.StatusCode;
    }

    [Fact] public async Task Index_InjectsTokenMeta_AndSecurityHeaders()
    {
        await using var h = await Start();
        Assert.Matches("^[0-9a-f]{64}$", h.Token);
        foreach (var path in new[] { "/", "/index.html" })
        {
            var r = await h.Client.SendAsync(h.Req(HttpMethod.Get, path, withToken: false));
            Assert.Contains($"<meta name=\"bm-token\" content=\"{h.Token}\">", await r.Content.ReadAsStringAsync());
            Assert.Equal(Csp, r.Headers.GetValues("Content-Security-Policy").Single());
            Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        }
    }
    [Fact] public async Task Api_RequiresToken_HostAndOrigin()
    {
        await using var h = await Start();
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(h, h.Req(HttpMethod.Get, "/api/test/echo", withToken: false)));
        Assert.Equal(HttpStatusCode.OK, await Status(h, h.Req(HttpMethod.Get, "/api/test/echo")));
        Assert.Equal(HttpStatusCode.OK, await Status(h, h.Req(HttpMethod.Get, "/api/test/echo", host: "localhost:8790")));
        var wrong = h.Req(HttpMethod.Get, "/api/test/echo", withToken: false); wrong.Headers.Add("X-BM-Token", new string('0', 64));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(h, wrong));
        Assert.Contains("\"ok\":true", await (await h.Client.SendAsync(h.Req(HttpMethod.Get, "/api/health", withToken: false))).Content.ReadAsStringAsync());
        Assert.NotEqual(HttpStatusCode.Unauthorized, await Status(h, h.Req(HttpMethod.Get, $"/api/stream?token={h.Token}", withToken: false)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(h, h.Req(HttpMethod.Get, $"/api/test/echo?token={h.Token}", withToken: false)));
        foreach (var path in new[] { "/", "/api/health", "/api/test/echo" })
            Assert.Equal(HttpStatusCode.Forbidden, await Status(h, h.Req(HttpMethod.Get, path, host: "evil.example:8790")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(h, h.Req(HttpMethod.Get, "/api/health", host: LanHost, remoteIp: Phone)));   // LAN off
        Assert.Equal(HttpStatusCode.Forbidden, await Status(h, h.Req(HttpMethod.Post, "/api/test/echo", origin: "http://evil.example")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(h, h.Req(HttpMethod.Post, "/api/test/echo", origin: null)));
        Assert.Equal(HttpStatusCode.OK, await Status(h, h.Req(HttpMethod.Post, "/api/test/echo")));
    }
    [Fact] public async Task Lan_CookieLogin_TokenNeverServedToLan()
    {
        await using var h = await Start(Lan);
        var index = await (await h.Client.SendAsync(h.Req(HttpMethod.Get, "/", withToken: false, host: LanHost, remoteIp: Phone))).Content.ReadAsStringAsync();
        Assert.Contains("<meta name=\"bm-token\" content=\"\">", index); Assert.DoesNotContain(h.Token, index);
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(h, h.Req(HttpMethod.Get, "/api/test/echo", host: LanHost, remoteIp: Phone)));   // token alone is not enough from LAN
        var login = h.Req(HttpMethod.Post, "/api/login", withToken: false, host: LanHost, remoteIp: Phone);
        login.Content = JsonContent.Create(new { password = "Giusta-123" });
        var res = await h.Client.SendAsync(login);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var cookie = res.Headers.GetValues("Set-Cookie").Single();
        foreach (var part in new[] { "bm_session=", "httponly", "samesite=strict", "path=/" }) Assert.Contains(part, cookie.ToLowerInvariant());
        var api = h.Req(HttpMethod.Get, "/api/test/echo", withToken: false, host: LanHost, remoteIp: Phone);
        api.Headers.Add("Cookie", cookie.Split(';')[0]);
        Assert.Equal(HttpStatusCode.OK, await Status(h, api));
        HttpRequestMessage Wrong() { var r = h.Req(HttpMethod.Post, "/api/login", withToken: false, host: LanHost, remoteIp: "192.168.1.60"); r.Content = JsonContent.Create(new { password = "no" }); return r; }
        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.Unauthorized, await Status(h, Wrong()));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Status(h, Wrong()));
    }
    [Fact] public void ListenEndpoints_LanOnlyWithPassword()
    {
        string[] Eps(SecuritySettings s) => EngineHost.ListenEndpoints(new EngineOptions(), s).Select(e => e.ToString()).ToArray();
        Assert.Equal(new[] { "127.0.0.1:8790" }, Eps(new SecuritySettings()));
        Assert.Equal(new[] { "127.0.0.1:8790" }, Eps(new SecuritySettings { LanEnabled = true }));
        Assert.Equal(new[] { "127.0.0.1:8790", "0.0.0.0:8791" }, Eps(new SecuritySettings { LanEnabled = true, PasswordHash = "pbkdf2$1" }));
    }
}
```

- [ ] **Step 3: Run the tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~LanAuthTests|FullyQualifiedName~SecurityMiddlewareTests"`
Expected: FAIL — build error CS0246 (`LanAuth`, `SessionToken` not found).

- [ ] **Step 4: Implement `SessionToken` and `LanAuth`**

- `SessionToken`: 32 bytes from `RandomNumberGenerator`, lowercase hex, once per process; `Matches` compares UTF-8 bytes with `CryptographicOperations.FixedTimeEquals` (null or length mismatch → false).
- `LanAuth.TryLogin` (one lock): drop this IP's attempts older than 10 min; ≥ 5 left → `rate_limited` without recording; record the attempt; hash null → `password_not_set`; `Verify` false → `wrong_password`; else new session id (32 random bytes hex) valid 12 h absolute. `IsValidSession` checks existence and expiry (removing expired ones). `RevokeAll()` (Task 21 calls it when the password changes).

- [ ] **Step 5: Implement `SecurityMiddleware` and `EndpointsSecurity`**

`SecurityMiddleware.InvokeAsync`, in this order:
1. `Response.OnStarting`: `Content-Security-Policy` (exact string of the test), `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`; `Cache-Control: no-store` on `/`, `/index.html`, `/api/*`.
2. Host must be `127.0.0.1:{Port}` or `localhost:{Port}` (ignore case), or — only while `LanEnabled && PasswordHash != null` — `<IPv4 literal>:{LanPort}` or `{Environment.MachineName}:{LanPort}`; else 403 `bad_host` `"Host non consentito."`.
3. Outside `/api/` → `next`.
4. Mutating method → `Origin` must equal `"http://" + Request.Host`, else 403 `bad_origin` `"Origine della richiesta non consentita."`.
5. `/api/health`, `/api/login` → `next`.
6. Loopback client (`IPAddress.IsLoopback`; null = not loopback): matching `X-BM-Token`, or GET `/api/stream` / `/api/journal.csv` with matching `?token=` → `next`. Other clients: valid `bm_session` cookie → `next`. Else 401 `unauthorized` `"Accesso richiesto: ricarica la pagina o accedi."`.

`MapSecurityEndpoints`: GET `/` and `/index.html` read `{WebRootPath}/index.html` on each request and insert the meta after the first `<head>` (ordinal, ignore case; token empty for non-loopback), `text/html; charset=utf-8`; GET `/api/health` → `{ ok = true, version = EngineHost.Version }`; POST `/api/login` `{ password }`: LAN disabled → 404 `lan_disabled` `"Accesso da rete disattivato."`; `TryLogin` errors → 409 `password_not_set` `"Imposta prima una password dell'app."`, 429 `rate_limited` `"Troppi tentativi: riprova tra 10 minuti."`, 401 `wrong_password` `"Password errata."`; success → cookie `bm_session` (`HttpOnly`, `SameSite=Strict`, `Path=/`, `MaxAge` 12 h, `Secure=false`, `IsEssential`) and 200 `{ ok = true }`.

- [ ] **Step 6: Wire `EngineHost`**

`ListenEndpoints`: `127.0.0.1:Port`, plus `0.0.0.0:LanPort` only when `LanEnabled && PasswordHash != null`; Kestrel listens on each (replaces Task 12's `Listen`); LAN changes apply at the next engine start. Register `SessionToken` and `LanAuth`; after `Build()`: `app.UseMiddleware<SecurityMiddleware>()`, `app.UseRouting()`, `app.UseStaticFiles()` (after routing, so the `/index.html` endpoint wins over the raw file), `app.MapSecurityEndpoints()`.

- [ ] **Step 7: Run the tests to verify they pass**

Run: the Step 3 filter → Expected: PASS (5 tests). Then `dotnet test` → Expected: PASS.

- [ ] **Step 8: Commit**

```powershell
git add src/BotMercati.Engine tests/BotMercati.Tests
git commit -m "feat(engine): token, host/origin checks, CSP, LAN login with rate limit, index token injection"
```

---

### Task 14: SQLite database, repositories, daily backup

**Files:**
- Create: `src/BotMercati.Engine/Data/Db.cs`, `src/BotMercati.Engine/Data/Repositories.cs`, `src/BotMercati.Engine/Data/Backup.cs`
- Modify: `src/BotMercati.Engine/EngineHost.cs`, `tests/BotMercati.Tests/Engine/TestSupport.cs`
- Test: `tests/BotMercati.Tests/Engine/DbTests.cs`, `Engine/RepositoriesTests.cs`, `Engine/BackupTests.cs`

**Interfaces:**
- Consumes: `OrderRequest`, `OrderState`, `OrderSide`, `OrderPurpose`, `Fill`, `PositionState`, `Candle`, `MarketKind`, `Venue`, `IClock`, `FakeClock` (Task 1); `MarketCalendar.LocalDate` (Task 3); `TaxCategory`, `Basket`, `Realization`, `CarriedLoss` (Tasks 4–5); `EnginePaths`, `ConfigStore.JsonOptions`, `TempDir` (Task 12).
- Produces (namespace `BotMercati.Engine.Data`, signatures in Contract additions): `Db`, `Backup`, `Repositories` and `OrderRepository`, `FillRepository`, `PositionRepository`, `StockPositionRepository`, `JournalRepository`, `SuggestionRepository`, `CandleRepository`, `FxRepository`, `BacktestRepository`, `KvRepository`, `TaxRepository`, with records `OrderRecord`, `StockPositionRecord`, `JournalEntry`, `SuggestionState`, `StockSuggestion`, `FxRate`, `BacktestRecord`. Synchronous, thread-safe (each call opens its own pooled connection); `isPaper` keeps SIMULAZIONE and REALE rows apart everywhere.

- [ ] **Step 1: Add the package**

```powershell
dotnet add src/BotMercati.Engine package Microsoft.Data.Sqlite --version 8.0.11
```
`TempDir.Dispose` now calls `Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()` before deleting (pooled handles lock the files).

- [ ] **Step 2: Write the failing tests** (files add `using BotMercati.Engine.Data; using Microsoft.Data.Sqlite;`)

```csharp
public class DbTests
{
    [Fact] public void Migrate_CreatesSchema_Idempotent_Wal()
    {
        using var dir = new TempDir();
        var db = new Db(dir.File("bm.db"));
        db.Migrate(); db.Migrate();
        Assert.Equal(1, db.SchemaVersion());
        using var c = db.Open();
        var tables = Query(c, "SELECT name FROM sqlite_master WHERE type='table'");
        foreach (var t in new[] { "schema_migrations", "kv", "orders", "fills", "positions", "stock_positions", "tax_realizations", "carried_losses", "journal", "suggestions", "candles", "fx", "backtests" })
            Assert.Contains(t, tables);
        Assert.Equal("wal", Query(c, "PRAGMA journal_mode")[0]);
    }
    static List<string> Query(SqliteConnection c, string sql)
    { using var cmd = c.CreateCommand(); cmd.CommandText = sql; using var r = cmd.ExecuteReader(); var l = new List<string>(); while (r.Read()) l.Add(r.GetString(0)); return l; }
}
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
        Assert.True(_r.Suggestions.UpdateState(id, SuggestionState.Pending, SuggestionState.Executed, 14.50m, 30m, 2.95m, T0.AddHours(1)));
        Assert.False(_r.Suggestions.UpdateState(id, SuggestionState.Pending, SuggestionState.Ignored));   // Telegram and UI pressed together
        var got = _r.Suggestions.Get(id)!;
        Assert.Equal((SuggestionState.Executed, (decimal?)14.50m), (got.State, got.ExecutedPrice));
        Assert.Empty(_r.Suggestions.List(SuggestionState.Pending));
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
```

- [ ] **Step 3: Run the tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~DbTests|FullyQualifiedName~RepositoriesTests|FullyQualifiedName~BackupTests"`
Expected: FAIL — build error CS0246 (`Db`, `Repositories`, `Backup` not found).

- [ ] **Step 4: Implement `Db.cs`**

- Connection string `DataSource = path`, `Mode = ReadWriteCreate`, `Pooling = true`; `Open()` runs `PRAGMA busy_timeout=5000; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;` (FULL: NERV has frequent unclean shutdowns).
- `Migrate()`: `PRAGMA journal_mode=WAL`; `schema_migrations(version INTEGER PRIMARY KEY, applied_ms INTEGER NOT NULL)`; apply each entry of `private static readonly (int Version, string Sql)[] Migrations` above the stored max, each in one transaction with its `schema_migrations` row. `SchemaVersion()` = max (0 when none).
- Storage: decimals `TEXT` via `ToString(CultureInfo.InvariantCulture)` (exact round trip); instants `INTEGER` Unix ms UTC; `DateOnly` `TEXT yyyy-MM-dd`; enums `TEXT` name; bools `INTEGER`; doubles `REAL` (SQLite stores NaN as NULL → read NULL as `double.NaN`).
- Migration 1 (snake_case columns mirroring the records): `kv(key PK, value, updated_ms)`; `orders(client_order_id PK, exchange_id, is_paper, exchange_order_id, symbol, side, quantity, limit_price, stop_price, purpose, reason, state, filled_quantity, average_price, error, created_ms, updated_ms)` + indexes `(state, is_paper)`, `(exchange_order_id)`; `fills(id INTEGER PK AUTOINCREMENT, fill_key UNIQUE, is_paper, client_order_id, symbol, side, quantity, price, fee, fee_currency, time_ms)`; `positions(symbol, is_paper, quantity, average_entry_price, highest_price, initial_stop_distance, tp_steps, strategy_id, managed_by_bot, PRIMARY KEY(symbol, is_paper))`; `stock_positions(id INTEGER PK AUTOINCREMENT, symbol UNIQUE, currency, quantity, average_entry_price, average_cost_eur, managed_by_bot, source, opened_on, highest_price, initial_stop_distance, tp_steps, strategy_id)`; `tax_realizations(id INTEGER PK AUTOINCREMENT, market, is_paper, symbol, category, date, proceeds_eur, cost_eur, fees_eur)`; `carried_losses(market, basket, year_realized, remaining_eur, PRIMARY KEY(market, basket, year_realized))`; `journal(id INTEGER PK AUTOINCREMENT, time_ms, kind, market, symbol, message, data_json)` + index `(time_ms)`; `suggestions(id INTEGER PK AUTOINCREMENT, key UNIQUE, …one column per StockSuggestion field…)`; `candles(source, symbol, time_ms, open, high, low, close, volume, PRIMARY KEY(source, symbol, time_ms))`; `fx(currency, date, units_per_eur, PRIMARY KEY(currency, date))`; `backtests(id INTEGER PK AUTOINCREMENT, created_ms, symbols_json, strategy_kind, params_hash, cagr, max_drawdown, result_json)`.

- [ ] **Step 5: Implement `Repositories.cs`**

Pinned behaviour (the rest follows from the tests): `OrderRepository.Upsert` = `INSERT … ON CONFLICT(client_order_id) DO UPDATE` of every column except `created_ms`; "open" = `Pending|Open|PartiallyFilled`; `GetClosed` newest `updated_ms` first. `FillRepository` key `$"{ClientOrderId}|{Time.ToUnixTimeMilliseconds()}|{Quantity:G29}|{Price:G29}|{(isPaper ? 1 : 0)}"` (invariant; G29 drops trailing zeros); `Add` = `INSERT OR IGNORE`, returns `changes() == 1`. `StockPositionRepository.Upsert` matches on `symbol` (record `Id` ignored), returns the row id. `SuggestionRepository.Add` = `INSERT OR IGNORE`, then the id selected by `key`; `UpdateState` = `UPDATE … WHERE id = @id AND state = @expected` writing executed fields only when non-null, returns `changes() == 1`. `JournalRepository.Query`: newest first, `from`/`to` inclusive. `CandleRepository.Upsert` = `INSERT OR REPLACE` in one transaction; `Get` ascending, `to` inclusive. `FxRepository.GetOnOrBefore`: latest date in `[date − 7 days, date]`, currency upper-cased. `KvRepository` JSON via `ConfigStore.JsonOptions`. `TaxRepository.Realizations` ordered by `date`, `id`; `ReplaceLosses` deletes and inserts the market's rows in one transaction. `BacktestRepository.List` newest first.

- [ ] **Step 6: Implement `Backup.cs` and wire `EngineHost`**

- Day = `MarketCalendar.LocalDate(Venue.BorsaItaliana, clock.UtcNow)`, target `botmercati-yyyyMMdd.db`. `RunIfDue()` → null when today's file exists, else `RunNow()`. `RunNow()`: `source.BackupDatabase(destination)` (SQLite online backup; destination opened with `Pooling=False`) into `<target>.tmp`, then `File.Move(tmp, target, overwrite: true)`; keep the `keep` newest `botmercati-*.db` by name, delete the rest; return the target path.
- `EngineHost.Build`: register `Db(paths.Database)` (after `Migrate()`), `Repositories`, each repository as its own singleton, `Backup(db, paths.Backups, clock)`. Task 22 calls `RunIfDue()` hourly; `/api/settings/backup` (Task 21) calls `RunNow()`.

- [ ] **Step 7: Run the tests to verify they pass**

Run: the Step 3 filter → Expected: PASS (5 tests). Then `dotnet test` → Expected: PASS.

- [ ] **Step 8: Commit**

```powershell
git add src/BotMercati.Engine tests/BotMercati.Tests/Engine
git commit -m "feat(engine): SQLite schema with migrations, repositories and daily online backup"
```

---

### Task 15: Market data clients (Yahoo/Stooq, ECB FX, Fear & Greed) and MarketDataHub

**Files:**
- Create: `src/BotMercati.Engine/Market/StockData.cs` (`IStockData`, `YahooStockData`, `StooqData`, `FallbackStockData`, `StockSymbols`), `Market/EcbFx.cs` (`IFxRates`, `EcbFx`), `Market/FearGreedClient.cs` (`FearGreedReading`, `FearGreedClient`), `Market/MarketDataHub.cs` (`DataPoint<T>`, `MarketAlert`, `MarketDataHub`)
- Create fixtures: `tests/BotMercati.Tests/Fixtures/yahoo_chart_eni.json`, `stooq_aapl.csv`, `ecb_hist_90d.xml`, `ecb_daily.xml`, `fng.json`
- Modify: `src/BotMercati.Engine/EngineHost.cs`
- Test: `tests/BotMercati.Tests/Engine/FakeHttpHandler.cs`, `Engine/MarketDataClientsTests.cs`, `Engine/MarketDataHubTests.cs`

**Interfaces:**
- Consumes: `Quote`, `Candle`, `MarketKind`, `Venue`, `IClock`, `FakeClock` (Task 1); `MarketCalendar.GetPhase/NextOpenUtc/TimeZoneFor` (Task 3); `Db`, `FxRepository`, `FxRate` (Task 14); `TempDir`, `Fixture`, `StockSettings.StooqSymbols` (Task 12).
- Produces: `IStockData`, `IFxRates`, `DataPoint<T>` exactly as the contract (namespace `BotMercati.Engine.Market`); `YahooStockData` (+ `LastError`), `StooqData`, `FallbackStockData`, `StockSymbols`, `EcbFx` (+ `RefreshAsync`), `FearGreedReading`, `FearGreedClient`, `MarketAlert`, `MarketDataHub` (full API in Contract additions); test support `FakeHttpHandler` (Task 20 reuses it). Rules for Tasks 17, 19, 21, 22: data clients never throw to the caller except `OperationCanceledException` from the caller's token; `MarketDataHub.Alert` fires once when a symbol becomes stale and once when it recovers; loops pass every fetch result to `UpdateQuote` (null quote = failed fetch) and call `EvaluateStaleness()` every cycle.

- [ ] **Step 1: Create the fixtures and `FakeHttpHandler`**

- `yahoo_chart_eni.json`: `{"chart":{"result":[{"meta":{"currency":"EUR","symbol":"ENI.MI","regularMarketPrice":14.502,"regularMarketTime":1795787100,"gmtoffset":3600,"exchangeTimezoneName":"Europe/Rome"},"timestamp":[1795593600,1795680000,1795766400],"indicators":{"quote":[{"open":[14.1,14.3,null],"high":[14.4,14.6,null],"low":[14.0,14.2,null],"close":[14.3,14.5,null],"volume":[1000,2000,null]}]}}],"error":null}}` (1795787100 = 2026-11-27T13:45:00Z).
- `stooq_aapl.csv`: `Date,Open,High,Low,Close,Volume` / `2026-11-25,231.1,233.5,230.2,232.9,41000000` / `2026-11-26,233.0,235.0,232.1,234.4,38000000`.
- `ecb_hist_90d.xml`: ECB `gesmes:Envelope` (default namespace `http://www.ecb.int/vocabulary/2002-08-01/eurofxref`) with `<Cube time="2026-11-27">` USD `1.0500`, GBP `0.8400` and `<Cube time="2026-11-26">` USD `1.0412`; `ecb_daily.xml`: same envelope, `<Cube time="2026-11-30">` USD `1.0600`.
- `fng.json`: `{"name":"Fear and Greed Index","data":[{"value":"22","value_classification":"Extreme Fear","timestamp":"1795996800","time_until_update":"3600"}],"metadata":{"error":null}}`.
- `FakeHttpHandler`: records each request in `Requests` and answers `Respond(request)` (an exception thrown by `Respond` propagates like a network failure); `Text(body, code)` builds a `StringContent` response.

- [ ] **Step 2: Write the failing tests**

`MarketDataClientsTests.cs`:
```csharp
public class MarketDataClientsTests
{
    static readonly DateTimeOffset T0 = new(2026, 11, 27, 14, 0, 0, TimeSpan.Zero);
    static FakeHttpHandler Serve(string fixture) => new(_ => FakeHttpHandler.Text(Fixture.Text(fixture)));
    [Fact] public async Task Yahoo_QuoteAndCandles_MinInterval_ErrorsNeverThrow()
    {
        var clock = new FakeClock(T0); var http = Serve("yahoo_chart_eni.json");
        var y = new YahooStockData(new HttpClient(http), clock);
        var q = await y.GetQuoteAsync("ENI.MI", default);
        Assert.Equal(new Quote("ENI.MI", 14.502m, 14.502m, 14.502m, new DateTimeOffset(2026, 11, 27, 13, 45, 0, TimeSpan.Zero)), q);
        Assert.Equal("https://query1.finance.yahoo.com/v8/finance/chart/ENI.MI?range=5d&interval=1d", http.Requests[0].RequestUri!.ToString());
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(q, await y.GetQuoteAsync("ENI.MI", default));
        Assert.Single(http.Requests);                                                            // cached inside 60 s
        var candles = await y.GetDailyAsync("ENI.MI", new DateOnly(2026, 11, 1), default);
        Assert.Equal("https://query1.finance.yahoo.com/v8/finance/chart/ENI.MI?range=1mo&interval=1d", http.Requests[1].RequestUri!.ToString());
        Assert.Equal(2, candles.Count);                                                          // all-null row skipped
        Assert.Equal(new Candle(new DateTimeOffset(2026, 11, 25, 0, 0, 0, TimeSpan.Zero), 14.1m, 14.4m, 14.0m, 14.3m, 1000m), candles[0]);
        http.Respond = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Null(await y.GetQuoteAsync("ENI.MI", default));
        Assert.Contains("500", y.LastError("ENI.MI"));
        http.Respond = _ => throw new HttpRequestException("rete assente");
        Assert.Null(await y.GetQuoteAsync("ISP.MI", default));
        Assert.Contains("rete assente", y.LastError("ISP.MI"));
    }
    [Fact] public async Task Stooq_CsvWithSymbolMap_HistoryOnly_FallbackWhenYahooEmpty()
    {
        var http = Serve("stooq_aapl.csv");
        var s = new StooqData(new HttpClient(http), new Dictionary<string, string> { ["ENI.MI"] = "eni.it" });
        var c = await s.GetDailyAsync("AAPL", new DateOnly(2026, 11, 26), default);
        Assert.Equal("https://stooq.com/q/d/l/?s=aapl.us&i=d", http.Requests[0].RequestUri!.ToString());
        Assert.Equal(new Candle(new DateTimeOffset(2026, 11, 26, 0, 0, 0, TimeSpan.Zero), 233.0m, 235.0m, 232.1m, 234.4m, 38_000_000m), Assert.Single(c));
        await s.GetDailyAsync("ENI.MI", new DateOnly(2026, 11, 1), default);
        Assert.Equal("https://stooq.com/q/d/l/?s=eni.it&i=d", http.Requests[1].RequestUri!.ToString());
        Assert.Empty(await s.GetDailyAsync("ISP.MI", new DateOnly(2026, 11, 1), default));        // unmapped non-US: no guess
        Assert.Null(await s.GetQuoteAsync("AAPL", default));
        Assert.Equal(2, http.Requests.Count);
        var yahooDown = new YahooStockData(new HttpClient(new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))), new FakeClock(T0));
        Assert.Equal(2, (await new FallbackStockData(yahooDown, s).GetDailyAsync("AAPL", new DateOnly(2026, 11, 1), default)).Count);
    }
    [Fact] public async Task Ecb_PreviousBusinessDay_CachedInDb_DailyRefresh()
    {
        using var dir = new TempDir(); var db = new Db(dir.File("bm.db")); db.Migrate();
        var http = Serve("ecb_hist_90d.xml");
        var fx = new EcbFx(new HttpClient(http), new FxRepository(db), new FakeClock(new DateTimeOffset(2026, 11, 30, 16, 30, 0, TimeSpan.Zero)));
        Assert.Equal(1m, await fx.EurPerUnitAsync("EUR", new DateOnly(2026, 11, 29), default));
        Assert.Equal(0.9523809524m, await fx.EurPerUnitAsync("USD", new DateOnly(2026, 11, 29), default));   // Sunday → Friday 1,0500
        Assert.Equal(0.9604302728m, await fx.EurPerUnitAsync("usd", new DateOnly(2026, 11, 26), default));
        Assert.Equal("https://www.ecb.europa.eu/stats/eurofxref/eurofxref-hist-90d.xml", Assert.Single(http.Requests).RequestUri!.ToString());
        await Assert.ThrowsAsync<InvalidOperationException>(() => fx.EurPerUnitAsync("JPY", new DateOnly(2026, 11, 27), default));
        Assert.Single(http.Requests);                                                            // no second download within the hour
        http.Respond = _ => FakeHttpHandler.Text(Fixture.Text("ecb_daily.xml"));
        Assert.True(await fx.RefreshAsync(default));
        Assert.Equal("https://www.ecb.europa.eu/stats/eurofxref/eurofxref-daily.xml", http.Requests[1].RequestUri!.ToString());
        Assert.Equal(0.9433962264m, await fx.EurPerUnitAsync("USD", new DateOnly(2026, 11, 30), default));
        http.Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        Assert.False(await fx.RefreshAsync(default));
    }
    [Fact] public async Task FearGreed_ItalianLabel_NullOnError()
    {
        var http = Serve("fng.json");
        Assert.Equal(new FearGreedReading(22, "Paura estrema", new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero)), await new FearGreedClient(new HttpClient(http)).GetAsync(default));
        Assert.Equal("https://api.alternative.me/fng/?limit=1", http.Requests[0].RequestUri!.ToString());
        http.Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        Assert.Null(await new FearGreedClient(new HttpClient(http)).GetAsync(default));
    }
}
```
`MarketDataHubTests.cs` (Review Focus 2):
```csharp
public class MarketDataHubTests
{
    static DateTimeOffset T(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture);
    [Fact] public async Task Yahoo429_ReturnsStaleNotThrow()
    {
        var clock = new FakeClock(T("2026-11-27T14:00:00Z"));                                    // 15:00 in Rome: continuous trading
        var ok = Fixture.Text("yahoo_chart_eni.json");                                            // data time 13:45Z (15 min delay)
        var http = new FakeHttpHandler(_ => FakeHttpHandler.Text(ok));
        var yahoo = new YahooStockData(new HttpClient(http), clock);
        var hub = new MarketDataHub(clock); var alerts = new List<MarketAlert>(); hub.Alert += alerts.Add;
        async Task<Quote?> Cycle()
        {
            var q = await yahoo.GetQuoteAsync("ENI.MI", default);
            hub.UpdateQuote(MarketKind.Stock, "ENI.MI", q, q is null ? yahoo.LastError("ENI.MI") : null);
            hub.EvaluateStaleness();
            return q;
        }
        Assert.NotNull(await Cycle());
        Assert.False(hub.GetQuote("ENI.MI").Stale);

        http.Respond = _ => new HttpResponseMessage((HttpStatusCode)429);
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Null(await Cycle());                                                               // no exception
        var dp = hub.GetQuote("ENI.MI");
        Assert.Equal((14.502m, T("2026-11-27T13:45:00Z"), false), (dp.Value!.Last, dp.AsOf!.Value, dp.Stale));
        Assert.Contains("429", dp.Error); Assert.Empty(alerts);

        clock.Advance(TimeSpan.FromSeconds(301));                                                 // data age 1262 s > 1200 s
        Assert.Null(await Cycle());
        Assert.True(hub.GetQuote("ENI.MI").Stale);
        var alert = Assert.Single(alerts);
        Assert.True(alert.Stale); Assert.Equal("ENI.MI", alert.Symbol); Assert.Contains("14:45", alert.Message);   // Rome time of the data
        clock.Advance(TimeSpan.FromSeconds(61));
        await Cycle(); hub.EvaluateStaleness();
        Assert.Single(alerts);                                                                    // one alert, not one per cycle

        http.Respond = _ => FakeHttpHandler.Text(ok.Replace("1795787100", "1795788600"));         // fresh data 14:10Z
        clock.Advance(TimeSpan.FromSeconds(300));                                                 // past the 5-minute pause after 429
        Assert.NotNull(await Cycle());
        Assert.False(hub.GetQuote("ENI.MI").Stale); Assert.Null(hub.GetQuote("ENI.MI").Error);
        Assert.Equal(2, alerts.Count); Assert.False(alerts[1].Stale);
        Assert.Equal(4, http.Requests.Count);                                                     // the paused cycle sent nothing
    }
    [Fact] public void CryptoQuote_StaleAfter120s_OneAlertThenRecovery()
    {
        var clock = new FakeClock(T("2026-12-01T10:00:00Z"));
        var hub = new MarketDataHub(clock); var alerts = new List<MarketAlert>(); hub.Alert += alerts.Add;
        hub.UpdateQuote(MarketKind.Crypto, "BTC/EUR", new Quote("BTC/EUR", 50_000m, 50_010m, 50_005m, clock.UtcNow), null);
        clock.Advance(TimeSpan.FromSeconds(120)); hub.EvaluateStaleness();
        Assert.False(hub.GetQuote("BTC/EUR").Stale); Assert.Empty(alerts);
        for (var i = 0; i < 5; i++) { clock.Advance(TimeSpan.FromSeconds(20)); hub.UpdateQuote(MarketKind.Crypto, "BTC/EUR", null, "timeout"); }
        var dp = hub.GetQuote("BTC/EUR");
        Assert.Equal((true, 50_005m, "timeout"), (dp.Stale, dp.Value!.Last, dp.Error));
        Assert.True(Assert.Single(alerts).Stale);
        hub.UpdateQuote(MarketKind.Crypto, "BTC/EUR", new Quote("BTC/EUR", 50_100m, 50_110m, 50_105m, clock.UtcNow), null);
        Assert.False(hub.GetQuote("BTC/EUR").Stale);
        Assert.Equal(2, alerts.Count); Assert.False(alerts[1].Stale);
    }
    [Fact] public void StockNotStaleWhileClosed_UnknownSymbolStale_FearGreed48h()
    {
        var clock = new FakeClock(T("2026-11-28T10:00:00Z"));                                    // Saturday
        var hub = new MarketDataHub(clock);
        hub.UpdateQuote(MarketKind.Stock, "ENI.MI", new Quote("ENI.MI", 14.5m, 14.5m, 14.5m, T("2026-11-27T16:35:00Z")), null);
        hub.UpdateQuote(MarketKind.Crypto, "BTC/EUR", new Quote("BTC/EUR", 1m, 1m, 1m, T("2026-11-28T09:57:00Z")), null);
        Assert.False(hub.GetQuote("ENI.MI").Stale);
        Assert.True(hub.GetQuote("BTC/EUR").Stale);
        var none = hub.GetQuote("NOPE");
        Assert.Null(none.Value); Assert.Null(none.AsOf); Assert.True(none.Stale);
        hub.UpdateFearGreed(new FearGreedReading(22, "Paura estrema", T("2026-11-28T00:00:00Z")), null);
        Assert.Equal((22, false, "Paura estrema"), (hub.FearGreed.Value, hub.FearGreed.Stale, hub.FearGreedLabel));
        clock.Advance(TimeSpan.FromHours(40)); hub.UpdateFearGreed(null, "HTTP 503");
        Assert.Equal((22, true, "HTTP 503"), (hub.FearGreed.Value, hub.FearGreed.Stale, hub.FearGreed.Error));
    }
}
```

- [ ] **Step 3: Run the tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~MarketDataClientsTests|FullyQualifiedName~MarketDataHubTests"`
Expected: FAIL — build error CS0246 (`YahooStockData`, `EcbFx`, `MarketDataHub`, … not found).

- [ ] **Step 4: Implement `StockData.cs`**

- `YahooStockData`: quote URL `…/v8/finance/chart/{Uri.EscapeDataString(symbol)}?range=5d&interval=1d`; history uses `range` from `days = today(UTC) − from`: ≤5 `5d`, ≤30 `1mo`, ≤90 `3mo`, ≤180 `6mo`, ≤365 `1y`, ≤730 `2y`, ≤1825 `5y`, ≤3650 `10y`, else `max`. At most one request per 60 s per symbol and kind (quote/history); inside the window return the last result. HTTP 429 also suspends every Yahoo request for 5 min (null/empty, `LastError` kept). Numbers via `JsonElement.GetDecimal()`. Quote: `regularMarketPrice` as Bid = Ask = Last (the chart API has no book), Time = `regularMarketTime`. Candles: rows with any null skipped; Time = UTC midnight of the local date of `timestamp + gmtoffset`; rows dated ≥ `from` (the last one may be today's partial bar). Non-success → `LastError = $"HTTP {code}"`; exception/bad JSON/`result: null` → `LastError = message` (or `"nessun dato"`); return null/empty. Only `OperationCanceledException` with `ct.IsCancellationRequested` is rethrown.
- `StooqData`: `https://stooq.com/q/d/l/?s={code}&i=d`; code = map entry, else `{symbol.ToLowerInvariant()}.us` for symbols without `.`, else no request (a wrong guess could fetch another instrument). Invariant CSV, skips header/blank/`No data`; `GetQuoteAsync` → null.
- `FallbackStockData`: quote = primary ?? fallback; candles = primary, or fallback when primary returns none.
- `StockSymbols`: `.MI` → `BorsaItaliana`/`EUR`, else `Nyse`/`USD`.

- [ ] **Step 5: Implement `EcbFx.cs` and `FearGreedClient.cs`**

- `EcbFx.EurPerUnitAsync`: upper-case; `EUR` → 1m; `repo.GetOnOrBefore`; on a miss download `eurofxref-hist-90d.xml` (skipped if a download happened in the last hour), upsert every `Cube time`/`currency`/`rate` (`XDocument`, invariant decimals) and retry; still missing → `InvalidOperationException($"Cambio BCE non disponibile per {cur} al {date:yyyy-MM-dd}")`. Result `Math.Round(1m / unitsPerEur, 10)`. `RefreshAsync`: `eurofxref-daily.xml` → upsert → true; any error → false (logged).
- `FearGreedClient.GetAsync`: `data[0]` `value` (string → int), `timestamp` (Unix s), label `Extreme Fear` → `Paura estrema`, `Fear` → `Paura`, `Neutral` → `Neutrale`, `Greed` → `Avidità`, `Extreme Greed` → `Avidità estrema` (unknown → as is); any error → null.

- [ ] **Step 6: Implement `MarketDataHub.cs`**

One lock; per symbol: market, last good quote, last error, `bool? reportedStale`. `UpdateQuote`: non-null quote replaces the value and clears the error; null keeps the value and stores `error`; then that symbol is evaluated. Stale (age = `now − quote.Time`, strictly greater than the limit):
- Crypto: no value, or age > `CryptoMaxAgeSeconds`.
- Stock: no value, or venue (`StockSymbols.VenueFor`) phase is `Continuous`/`ClosingAuction` and `now − max(quote.Time, todayOpen) > StockMaxAgeSeconds`, with `todayOpen = MarketCalendar.NextOpenUtc(venue, now − 12 h)` (no alert every evening or each morning before the first fetch).
`GetQuote` computes `Stale` live (unknown symbol → `DataPoint(null, null, true, null)`). An evaluation raises `Alert` only when the result differs from `reportedStale` (a first evaluation that is stale counts as a change; a first fresh one does not). Messages: `$"Dati non aggiornati per {symbol}: ultimo dato delle {HH:mm} (ora italiana). Nessun ordine finché non tornano aggiornati."` (Rome time via `MarketCalendar.TimeZoneFor(Venue.BorsaItaliana)`), without a value `$"Dati non disponibili per {symbol}."`, recovery `$"Dati di nuovo aggiornati per {symbol}."`. Raise `Alert` and `QuoteChanged` outside the lock. `FearGreed` is stale after `FearGreedMaxAgeHours` (48) or when never received; it raises no alerts.

- [ ] **Step 7: Wire `EngineHost`**

Named `HttpClient` `"market"` (timeout 15 s, `User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) BotMercati/{Version}`); singletons `YahooStockData`, `StooqData` (map `cfg.Stocks.StooqSymbols`), `IStockData` → `FallbackStockData(yahoo, stooq)`, `EcbFx` also as `IFxRates`, `FearGreedClient`, `MarketDataHub(clock, cfg.Risk.MaxDataAgeSeconds)`. The refresh loops belong to Task 22.

- [ ] **Step 8: Run the tests to verify they pass**

Run: the Step 3 filter → Expected: PASS (7 tests). Then `dotnet test` → Expected: PASS.

- [ ] **Step 9: Commit**

```powershell
git add src/BotMercati.Engine tests/BotMercati.Tests/Engine tests/BotMercati.Tests/Fixtures
git commit -m "feat(engine): Yahoo/Stooq/ECB/Fear&Greed clients and market data hub with single stale alerts"
```

---

### Task 16: Exchange layer: ICryptoExchange, MarketRules, CCXT adapter, paper adapter, catalog, FakeExchange

**Files:**
- Create: `src/BotMercati.Engine/Exchange/ICryptoExchange.cs` (`ICryptoExchange`, `ExchangeCapabilities`, `OrderBookTop`, `ExchangeCredentials`, `ExchangeException`), `Exchange/MarketRules.cs`, `Exchange/ExchangeCatalog.cs` (`ExchangeInfo`, `ClientIdStyle`, `ExchangeProfile`, `ExchangeCatalog`), `Exchange/CcxtMapping.cs` (`CcxtMapping`, `CcxtClientIds`), `Exchange/CcxtExchangeAdapter.cs`, `Exchange/PaperExchangeAdapter.cs`
- Test: `tests/BotMercati.Tests/Engine/FakeExchange.cs`, `Engine/ExchangeLayerTests.cs`, `Engine/CcxtMappingTests.cs`, `Engine/PaperExchangeAdapterTests.cs`, `Engine/BitvavoPublicSmokeTests.cs`

**Interfaces:**
- Consumes: `Quote`, `Candle`, `OrderRequest`, `OrderAck`, `OrderState`, `OrderSide`, `OrderPurpose`, `Fill`, `IClock`, `FakeClock`, `SystemClock` (Task 1); `ItalianNumber.FormatEur` (Task 1); `PaperExchange`, `PaperExchange.Restore` (Task 9); `Db`, `KvRepository`, `OrderRepository`, `OrderRecord` (Task 14); `TempDir` (Task 12).
- Produces (namespace `BotMercati.Engine.Exchange`): `ICryptoExchange` (contract members **plus** `FindOrderAsync`, spec 18.2), `ExchangeCapabilities`, `OrderBookTop`, `MarketRules`, `ExchangeInfo`, `ExchangeCatalog.All` exactly as the contract; plus `MarketRules.Validate`, `ExchangeCredentials`, `ExchangeException`, `ClientIdStyle`, `ExchangeProfile`, `ExchangeCatalog.ProfileFor`, `CcxtMapping`, `CcxtClientIds` (`ToExchange`, `ParamName`), `CcxtExchangeAdapter`, `PaperExchangeAdapter`; test support `FakeExchange` (Tasks 17, 18, 21, 22). Rules for Task 17: read methods throw `ExchangeException` (`Transient` for network, timeout, rate limit); place/cancel never throw for exchange errors: a definite refusal is `Rejected` with `Error`, an unknown outcome is `Pending` with `Error` starting `"esito incerto"` and must be reconciled before any retry; `FindOrderAsync(clientOrderId, symbol)` searches open **and** closed orders and returns `null` only when the exchange has no such order (spec 18.2: client ids are unique only among open orders, so the bot looks an order up before sending it again); fills of orders the bot did not place carry `ClientOrderId = "ext-" + exchangeOrderId`; `PaperExchangeAdapter` never sends orders, cancels or private calls to the real exchange. Client order ids arrive as UUIDs (`ClientOrderIds.For`, Task 17, spec 18.1).

- [ ] **Step 1: Add `ccxt` and confirm its C# API**

```powershell
dotnet add src/BotMercati.Engine package ccxt --version 4.5.94
```
Confirm in the Object Browser (4.5.94 has these; if the installed version differs, adapt the calls, never our types): static `ccxt.BaseExchange.DynamicallyCreateInstance(string className, object args, bool isWs, bool forcePrediction)`; class chain `ccxt.Kraken : ccxt.kraken : ccxt.Exchange : ccxt.BaseExchange`; typed `LoadMarkets() → Dictionary<string, MarketInterface>`, `FetchTicker(symbol, params) → Ticker`, `FetchOrderBook(symbol, long? limit, params) → OrderBook`, `FetchOHLCV(symbol, timeframe, long? since, long? limit, params) → List<OHLCV>`, `FetchBalance(params) → Balances`, `CreateOrder(symbol, type, side, double amount, double? price, params) → Order`, `CancelOrder(id, symbol, params)`, `CancelOrderWithClientOrderId(clientOrderId, symbol, params)`, `FetchOpenOrders(symbol, since, limit, params) → List<Order>`, `FetchMyTrades(symbol, since, limit, params) → List<Trade>`, `FetchTime(params) → long`; properties `has` (`Dictionary<string, object>`: `true`/`false`/`"emulated"`/null), `features`, `precisionMode` (2 `DECIMAL_PLACES`, 3 `SIGNIFICANT_DIGITS`, 4 `TICK_SIZE`), `enableRateLimit`, `apiKey`, `secret`, `password`; exceptions `BaseError`, `NetworkError`, `RequestTimeout`, `ExchangeNotAvailable`, `DDoSProtection`, `RateLimitExceeded`, `AuthenticationError`, `InvalidOrder`, `InsufficientFunds`, `OrderNotFound`; also `FetchOrder(id, symbol, params)` and `FetchClosedOrders(symbol, since, limit, params)`. Per-exchange facts from spec 18 (they override anything else in this plan):
- **Bitvavo** (reference exchange, class `ccxt.bitvavo`): `options["operatorId"]` is mandatory for order calls; `clientOrderId` must be a UUID; `FetchMyTrades` requires a symbol; never call `cancelOrdersAfter` (it would cancel the emergency stops while NERV is off); an open stop-loss-limit locks the coins (no OCO), so any other sell must cancel the emergency stop first (Task 17 does).
- **OKX UE** (class `ccxt.myokx`): client id = 32 alphanumeric chars (UUID without dashes); stops are algo orders, listed and cancelled only with `params["trigger"] = true`; fills are available via API for 3 months only (the fills table keeps them locally).
- **Kraken**: stop-limit = type `"limit"` + param `stopLossPrice`; `clientOrderId` → `cl_ord_id` accepts a UUID; OHLC at most 720 candles per request (long backtests use another source, Task 21).
- **Coinbase**: the client id goes in `params["client_order_id"]`.
Files touching ccxt use `using Cx = ccxt;`, never `using ccxt;` (`ccxt.Exchange` collides with our namespace `BotMercati.Engine.Exchange`; ccxt also defines `Order`, `Trade`, `Balances`).

- [ ] **Step 2: Write the failing tests** (files add `using BotMercati.Engine.Exchange; using Cx = ccxt;`)

`ExchangeLayerTests.cs` (Review Focus 4 lives here):
```csharp
public class ExchangeLayerTests
{
    [Fact] public void RoundsToMarketPrecision()
    {
        var btc = new MarketRules(AmountDecimals: 8, PriceDecimals: 1, MinAmount: 0.0001m, MinCostEur: 0.5m);
        Assert.Equal(0.12345678m, btc.RoundAmount(0.123456789m));
        Assert.Equal(50_000.1m, btc.RoundPrice(50_000.19m, OrderSide.Buy));          // buy: floor, never above the computed limit
        Assert.Equal(50_000.2m, btc.RoundPrice(50_000.11m, OrderSide.Sell));         // sell: ceiling, never below the computed limit
        Assert.Equal(50_000.1m, btc.RoundPrice(50_000.1m, OrderSide.Sell));
        var eth = new MarketRules(4, 2, 0.002m, 5m);
        Assert.Equal((1.2345m, 0m), (eth.RoundAmount(1.23459m), eth.RoundAmount(0.00009m)));
        Assert.Equal((2_999.99m, 3_000.00m), (eth.RoundPrice(2_999.999m, OrderSide.Buy), eth.RoundPrice(2_999.991m, OrderSide.Sell)));
        var whole = new MarketRules(0, 0, 1m, 0m);
        Assert.Equal((12m, 13m), (whole.RoundAmount(12.9m), whole.RoundPrice(12.1m, OrderSide.Sell)));
    }
    [Fact] public void BelowMinimum_SkippedWithReason()
    {
        var btc = new MarketRules(8, 1, 0.0001m, 0.5m);
        Assert.StartsWith("sotto il minimo dell'exchange", btc.Validate(0.00005m, 50_000m));      // amount < 0,0001
        Assert.StartsWith("sotto il minimo dell'exchange", btc.Validate(0.0001m, 4_000m));        // cost 0,40 € < 0,50 €
        Assert.StartsWith("sotto il minimo dell'exchange", btc.Validate(0m, 50_000m));
        Assert.Null(btc.Validate(0.001m, 50_000m));
    }
    [Fact] public void Catalog_EuExchangesWithMicaNotes_BinanceFlagged_AllCreatableOffline()
    {
        Assert.Equal(new[] { "bitvavo", "myokx", "kraken", "coinbase", "bitstamp", "onetrading", "binance" }, ExchangeCatalog.All.Select(e => e.Id));   // spec 18 order
        foreach (var e in ExchangeCatalog.All.Where(e => e.Id != "binance")) { Assert.True(e.MicaAuthorizedHint); Assert.Contains("verifica nel registro ESMA dei CASP", e.Note); }
        Assert.Equal(new ExchangeInfo("binance", "Binance", false, "non autorizzata in Italia (MiCA)"), ExchangeCatalog.All[^1]);
        Assert.Equal(("Bitpanda / One Trading", "OKX UE"), (ExchangeCatalog.All.Single(e => e.Id == "onetrading").Name, ExchangeCatalog.All.Single(e => e.Id == "myokx").Name));
        foreach (var e in ExchangeCatalog.All)
        {
            var cx = CcxtExchangeAdapter.CreateClient(e.Id, credentials: null);                   // constructor only, no network
            Assert.Equal("ccxt." + e.Id, cx.GetType().FullName, ignoreCase: true);
            Assert.True(cx.enableRateLimit);
        }
    }
    [Fact] public async Task FakeExchange_ScriptedQuotesFillsAndFailures()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var fx = new FakeExchange(clock); fx.Balances["EUR"] = 1_000m; fx.SetQuote("BTC/EUR", 49_990m, 50_000m);
        var buy = new OrderRequest("bm-1", "BTC/EUR", OrderSide.Buy, 0.01m, 50_000m, OrderPurpose.Entry, "t");
        Assert.Equal(OrderState.Open, (await fx.PlaceLimitOrderAsync(buy, default)).State);
        Assert.Equal(OrderState.Open, (await fx.PlaceLimitOrderAsync(buy, default)).State);        // same id: existing order returned
        Assert.Equal(2, fx.Placed.Count); Assert.Single(await fx.GetOpenOrdersAsync(null, default));
        fx.Fill("bm-1", fee: 0.5m);
        Assert.Empty(await fx.GetOpenOrdersAsync(null, default));
        Assert.Equal((499.5m, 0.01m), (fx.Balances["EUR"], fx.Balances["BTC"]));
        Assert.Equal(50_000m, Assert.Single(await fx.GetFillsSinceAsync("BTC/EUR", clock.UtcNow.AddMinutes(-1), default)).Price);
        Assert.Equal(OrderState.Filled, (await fx.FindOrderAsync("bm-1", "BTC/EUR", default))!.State);   // closed orders are found too
        Assert.Null(await fx.FindOrderAsync("bm-unknown", "BTC/EUR", default));
        fx.FailNext(nameof(ICryptoExchange.GetQuoteAsync), new ExchangeException("timeout", transient: true));
        await Assert.ThrowsAsync<ExchangeException>(() => fx.GetQuoteAsync("BTC/EUR", default));
        Assert.Equal(50_000m, (await fx.GetQuoteAsync("BTC/EUR", default)).Ask);
        Assert.Equal(new MarketRules(8, 1, 0.0001m, 0.5m), await fx.GetMarketRulesAsync("ETH/EUR", default));
    }
}
```
`CcxtMappingTests.cs`:
```csharp
public class CcxtMappingTests
{
    static readonly DateTimeOffset T0 = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);
    const long Ms = 1795996800000;
    [Fact] public void Ticker_Book_Ohlcv_Trade()
    {
        Assert.Equal(new Quote("BTC/EUR", 50_000.1m, 50_000.2m, 50_000.15m, T0),
            CcxtMapping.ToQuote("BTC/EUR", new Cx.Ticker { bid = 50_000.1, ask = 50_000.2, last = 50_000.15, timestamp = Ms }, T0.AddHours(1)));
        var lastOnly = CcxtMapping.ToQuote("BTC/EUR", new Cx.Ticker { last = 49_000 }, T0);
        Assert.Equal((49_000m, 49_000m), (lastOnly.Bid, lastOnly.Ask));
        Assert.Throws<ExchangeException>(() => CcxtMapping.ToQuote("BTC/EUR", new Cx.Ticker(), T0));
        Assert.Equal(new OrderBookTop(100m, 101m, 298m, 407m, T0),
            CcxtMapping.ToBookTop(new Cx.OrderBook { bids = [[100, 1], [99, 2], [97, 5]], asks = [[101, 1], [102, 3], [104, 9]], timestamp = Ms }, T0.AddHours(1)));
        Assert.Equal(new Candle(T0, 1m, 2m, 0.5m, 1.5m, 10m), Assert.Single(CcxtMapping.ToCandles(
            [new Cx.OHLCV { timestamp = Ms, open = 1, high = 2, low = 0.5, close = 1.5, volume = 10 }, new Cx.OHLCV { timestamp = Ms + 86_400_000, open = 1 }])));
        Assert.Equal(new Fill("bm-x", "BTC/EUR", OrderSide.Sell, 0.01m, 52_000m, 0.52m, "EUR", T0),
            CcxtMapping.ToFill(new Cx.Trade { symbol = "BTC/EUR", side = "sell", amount = 0.01, price = 52_000, timestamp = Ms, fee = new Cx.Fee { cost = 0.52, currency = "EUR" } }, "bm-x"));
    }
    [Fact] public void Market_ToRules_TickSizeAndDecimalPlaces()
    {
        var limits = new Cx.Limits { amount = new Cx.MinMax { min = 0.0001 }, cost = new Cx.MinMax { min = 0.5 } };
        Assert.Equal(new MarketRules(8, 1, 0.0001m, 0.5m), CcxtMapping.ToRules(new Cx.MarketInterface { precision = new Cx.Precision { amount = 1e-8, price = 0.1 }, limits = limits }, precisionMode: 4));
        Assert.Equal(new MarketRules(8, 1, 0.0001m, 0.5m), CcxtMapping.ToRules(new Cx.MarketInterface { precision = new Cx.Precision { amount = 8, price = 1 }, limits = limits }, precisionMode: 2));
        Assert.Equal(new MarketRules(2, 2, 0m, 0m), CcxtMapping.ToRules(new Cx.MarketInterface { precision = new Cx.Precision { amount = 0.25, price = 0.01 } }, 4));
    }
    [Theory]
    [InlineData("open", 0.0, OrderState.Open)] [InlineData("open", 0.4, OrderState.PartiallyFilled)] [InlineData("closed", 1.0, OrderState.Filled)]
    [InlineData("canceled", 0.0, OrderState.Cancelled)] [InlineData("expired", 0.0, OrderState.Cancelled)] [InlineData("rejected", 0.0, OrderState.Rejected)] [InlineData(null, 0.0, OrderState.Pending)]
    public void Order_StatusMapping(string? status, double filled, OrderState expected)
    {
        var ack = CcxtMapping.ToAck(new Cx.Order { id = "OX1", status = status, filled = filled, amount = 1, price = 100, average = filled > 0 ? 100 : null }, "bm-0123456789abcdef0123");
        Assert.Equal(("bm-0123456789abcdef0123", "OX1", expected, (decimal)filled), (ack.ClientOrderId, ack.ExchangeOrderId, ack.State, ack.FilledQuantity));
    }
    [Fact] public void Capabilities_StopParam_ClientIds()
    {
        var has = new Dictionary<string, object> { ["createStopLimitOrder"] = true, ["fetchMyTrades"] = true };
        var krakenFeatures = new Dictionary<string, object> { ["stopLossPrice"] = true, ["triggerPrice"] = false };
        Assert.Equal(new ExchangeCapabilities(true, true, true, 720, true),
            CcxtMapping.ToCapabilities(has, krakenFeatures, [new Cx.MarketInterface { spot = true, quote = "EUR", active = true }], ExchangeCatalog.ProfileFor("kraken")));
        Assert.False(CcxtMapping.ToCapabilities(new(), null, [new Cx.MarketInterface { spot = true, quote = "USDT" }], ExchangeCatalog.ProfileFor("binance")).EurPairs);
        Assert.Equal("stopLossPrice", CcxtMapping.StopParamName(has, krakenFeatures));
        Assert.Equal("triggerPrice", CcxtMapping.StopParamName(new Dictionary<string, object> { ["createStopLimitOrder"] = true }, null));
        Assert.Null(CcxtMapping.StopParamName(new Dictionary<string, object> { ["createStopLimitOrder"] = "emulated" }, new Dictionary<string, object> { ["triggerPrice"] = false }));
        const string id = "3f2b8c1e-9a4d-4e7b-8c21-5d6f7a8b9c0d";                                 // ClientOrderIds.For output (spec 18.1)
        Assert.Equal((id, id, id, id), (CcxtClientIds.ToExchange("bitvavo", id), CcxtClientIds.ToExchange("kraken", id),
            CcxtClientIds.ToExchange("coinbase", id), CcxtClientIds.ToExchange("bitstamp", id)));
        Assert.Equal("3f2b8c1e9a4d4e7b8c215d6f7a8b9c0d", CcxtClientIds.ToExchange("myokx", id));   // OKX: 32 alphanumeric chars
        Assert.Equal(("clientOrderId", "client_order_id"), (CcxtClientIds.ParamName("bitvavo"), CcxtClientIds.ParamName("coinbase")));
    }
}
```
`PaperExchangeAdapterTests.cs`:
```csharp
public class PaperExchangeAdapterTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
    readonly KvRepository _kv; readonly FakeExchange _public;
    public PaperExchangeAdapterTests()
    { var db = new Db(_dir.File("bm.db")); db.Migrate(); _kv = new KvRepository(db); _public = new FakeExchange(_clock, "kraken"); _public.SetQuote("BTC/EUR", 49_990m, 50_000m); }
    PaperExchangeAdapter Adapter() => new(_public, _kv, _clock, initialEur: 1_000m, feeRate: 0.004m);
    static OrderRequest Stop(string id) => new(id, "BTC/EUR", OrderSide.Sell, 0.01m, 44_800m, OrderPurpose.EmergencyStop, "stop", 45_000m);
    public void Dispose() => _dir.Dispose();

    [Fact] public async Task FillsOnPublicQuotes_PersistsAcrossRestart_NeverTouchesRealOrders()
    {
        var a = Adapter();
        Assert.Equal((true, "kraken"), (a.IsPaper, a.ExchangeId));
        Assert.Equal(OrderState.Open, (await a.PlaceLimitOrderAsync(new OrderRequest("bm-1", "BTC/EUR", OrderSide.Buy, 0.01m, 50_000m, OrderPurpose.Entry, "t"), default)).State);
        await a.GetQuoteAsync("BTC/EUR", default);                                               // ask 50 000 ≤ limit → fill
        var fill = Assert.Single(await a.GetFillsSinceAsync(null, DateTimeOffset.UnixEpoch, default));
        Assert.Equal((50_000m, 2m), (fill.Price, fill.Fee));
        var b = Adapter();                                                                       // engine restart
        var bal = await b.GetBalancesAsync(default);
        Assert.Equal((498m, 0.01m), (bal["EUR"], bal["BTC"]));
        await b.PlaceStopLimitOrderAsync(Stop("bm-2"), default);
        Assert.Equal("bm-2", Assert.Single(await Adapter().GetOpenOrdersAsync(null, default)).ClientOrderId);
        Assert.Empty(_public.Placed); Assert.Empty(_public.Cancelled);
    }
    [Fact] public async Task MirrorsPublicStopLimitCapability_ResetRestoresInitialBalance()
    {
        _public.Capabilities = _public.Capabilities with { StopLimit = false };
        var a = Adapter();
        Assert.False((await a.GetCapabilitiesAsync(default)).StopLimit);
        Assert.Equal(OrderState.Rejected, (await a.PlaceStopLimitOrderAsync(Stop("bm-3"), default)).State);
        await a.PlaceLimitOrderAsync(new OrderRequest("bm-4", "BTC/EUR", OrderSide.Buy, 0.001m, 40_000m, OrderPurpose.Entry, "t"), default);
        a.Reset(5_000m);
        Assert.Equal(5_000m, (await Adapter().GetBalancesAsync(default))["EUR"]);
        Assert.Empty(await Adapter().GetOpenOrdersAsync(null, default));
    }
}
```
`BitvavoPublicSmokeTests.cs` (manual opt-in; a normal run returns immediately and never uses the network):
```csharp
public class BitvavoPublicSmokeTests
{
    [Fact] public async Task BitvavoPublic_BtcEur()
    {
        if (Environment.GetEnvironmentVariable("BOTMERCATI_LIVE_TESTS") != "1") return;
        var k = new CcxtExchangeAdapter("bitvavo", null, null, new SystemClock());
        var q = await k.GetQuoteAsync("BTC/EUR", default);
        Assert.True(q.Bid > 0 && q.Ask >= q.Bid);
        var rules = await k.GetMarketRulesAsync("BTC/EUR", default);
        Assert.InRange(rules.AmountDecimals, 4, 10); Assert.True(rules.MinAmount > 0);
        Assert.True((await k.GetDailyCandlesAsync("BTC/EUR", DateTimeOffset.UtcNow.AddDays(-400), default)).Count >= 300);
        Assert.InRange(await k.GetServerTimeMsAsync(default) - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), -5000, 5000);
        Assert.Equal(new ExchangeCapabilities(true, true, true, 1440, true), await k.GetCapabilitiesAsync(default));
    }
}
```

- [ ] **Step 3: Run the tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~ExchangeLayerTests|FullyQualifiedName~CcxtMappingTests|FullyQualifiedName~PaperExchangeAdapterTests"`
Expected: FAIL — build error CS0246 (`MarketRules`, `CcxtMapping`, `FakeExchange`, … not found).

- [ ] **Step 4: Implement `ICryptoExchange.cs`, `MarketRules.cs`, `ExchangeCatalog.cs`**

- Contract types verbatim. `ExchangeCredentials.ToString()` overridden to `"ExchangeCredentials(****)"` (the generated record `ToString` would print secrets into logs).
- `RoundAmount` = `Math.Round(q, AmountDecimals, MidpointRounding.ToZero)`; `RoundPrice`: Buy `ToNegativeInfinity`, Sell `ToPositiveInfinity`, at `PriceDecimals`. `Validate(q, p)` (callers pass rounded values): `q <= 0 || q < MinAmount` → `$"sotto il minimo dell'exchange (quantità {q} < minimo {MinAmount})"`; `q × p < MinCostEur` → `$"sotto il minimo dell'exchange (controvalore {FormatEur(q × p)} < {FormatEur(MinCostEur)})"`; it-IT numbers; else null.
- Catalog, in this order (spec 18: reference first, then second choice, then the other selectable ones), Note texts exact: `bitvavo` "Bitvavo" true `"exchange di riferimento; licenza MiCA (AFM, giugno 2025); verifica nel registro ESMA dei CASP"`; `myokx` "OKX UE" true `"seconda scelta; verifica nel registro ESMA dei CASP"`; `kraken` "Kraken" true `"licenza MiCA (Banca Centrale d'Irlanda, giugno 2025); verifica nel registro ESMA dei CASP"`; `coinbase` "Coinbase", `bitstamp` "Bitstamp", `onetrading` "Bitpanda / One Trading", all true with `"verifica nel registro ESMA dei CASP"`; `binance` "Binance" false `"non autorizzata in Italia (MiCA)"`. Profiles (style, max candles/request, passphrase, extra flags): bitvavo `Uuid` 1440 no, `TradesNeedSymbol`; myokx `Alnum` 300 yes, `StopsAreTriggerOrders`; kraken `Uuid` 720 no; coinbase `Raw` 300 no, `ClientIdParam = "client_order_id"`; bitstamp `Raw` 1000 no; onetrading `Uuid` 500 no; binance `Raw` 1000 no; unknown → `None` 500 no; comment `// valori da verificare sulla documentazione API dell'exchange`.

- [ ] **Step 5: Implement `CcxtMapping.cs` and `CcxtExchangeAdapter.cs`**

`CcxtMapping` (pure; decimals via `Convert.ToDecimal(double)`):
- `ToQuote`: bid/ask fall back to `last`, `last` to `close`; nothing usable → `ExchangeException($"ticker vuoto per {symbol}", transient: true)`; Time = `timestamp` or `fallbackTime`. `ToBookTop`: best = first level; depth = Σ price × amount of bids ≥ bestBid × 0.98 and asks ≤ bestAsk × 1.02; empty side → `ExchangeException`. `ToCandles` skips rows with a null. `ToBalances`: `total` entries > 0. `ToFill`: `fee.cost ?? 0`, `fee.currency ?? quote currency of the symbol`.
- `ToRules`: mode 4 → decimals of each tick with `d = 0; while (t != decimal.Truncate(t)) { t *= 10; d++; }` (a non-power-of-ten tick such as 0.25 is approximated; the adapter logs a warning); mode 2 → `(int)value`; mode 3 → `NotSupportedException("precisione a cifre significative non supportata")`; minimums from `limits.amount.min`/`limits.cost.min` (null → 0; cost assumed in EUR).
- `ToAck`: status map of the test; `FilledQuantity = filled ?? 0`; `AveragePrice = average ?? (filled > 0 ? price : null)`.
- `StopParamName`: features `stopLossPrice` is `true` → `"stopLossPrice"`; features `triggerPrice` is `true` → `"triggerPrice"`; else `has["createStopLimitOrder"]` is bool `true` → `"triggerPrice"`; else null. `ToCapabilities`: `ClientOrderId = profile.ClientIdStyle != None`, `StopLimit = StopParamName(...) != null`, `EurPairs` = any spot market with quote `EUR` and `active != false`, `MaxCandlesPerRequest = profile.MaxCandlesPerRequest`, `FetchMyTrades = has["fetchMyTrades"] is true`.
- `CcxtClientIds.ToExchange`: our ids are already UUIDs (spec 18.1), so `Uuid`/`Raw`/`None` → id unchanged; `Alnum` → the id without `-` (32 chars). `ParamName(exchangeId)` = `ProfileFor(exchangeId).ClientIdParam` (`"clientOrderId"` by default, `"client_order_id"` for Coinbase).

`CcxtExchangeAdapter`:
- `CreateClient`: ids outside `ExchangeCatalog.All` → `ArgumentException`; config `{ enableRateLimit = true, timeout = 15000, options = { adjustForTimeDifference = true } }` plus `apiKey`, `secret`, `password` (= passphrase) when given; for `bitvavo` also `options.operatorId = BitvavoOperatorId` (`public const long BitvavoOperatorId = 20261130`, a fixed id that tags the bot's orders); `(Cx.Exchange)Cx.BaseExchange.DynamicallyCreateInstance(id, config, false, false)`, or, if that member is missing in the installed version, `Activator.CreateInstance(typeof(Cx.Exchange).Assembly.GetType("ccxt." + id, throwOnError: true)!, config)`.
- Markets loaded lazily behind a `SemaphoreSlim`, reloaded after 24 h; features = `features["spot"]["createOrder"]`.
- Reads: `FetchTicker`; `FetchOrderBook(symbol, 100)`; `FetchOHLCV(symbol, "1d", sinceMs, MaxCandlesPerRequest)` page by page (next `since` = last + 1 day; stop on an empty or short page, at today, or after 20 pages; de-duplicate by time); `FetchBalance`; `FetchTime` (when `has["fetchTime"]` is not true return local ms and log it); rules from the market. `Cx.NetworkError` → `ExchangeException(msg, transient: true, ex)`, other `Cx.BaseError` → `transient: false`.
- Fills: with `profile.TradesNeedSymbol` (Bitvavo) and `symbol == null`, call `FetchMyTrades` once per distinct symbol of `orders.GetOpen(false)` + `orders.GetClosed(false, 200)` and merge.
- Place: no credentials → `Rejected "chiavi API non impostate"`; stop-limit without `StopPrice` or stop param → `Rejected $"stop-limit non supportato da {id}"`; params `[CcxtClientIds.ParamName(id)] = CcxtClientIds.ToExchange(...)` when the capability holds, plus `[stopParam] = (double)StopPrice`; `CreateOrder(symbol, "limit", side, (double)qty, (double)limit, params)` → `ToAck`. `InvalidOrder`/`InsufficientFunds`/`AuthenticationError`/other non-network `BaseError` → `Rejected` with the message; `NetworkError` (incl. `RequestTimeout`) → `Pending`, `Error = "esito incerto: " + message`. The adapter never calls `cancelOrdersAfter`/dead-man switches.
- Cancel: exchange id from `orders?.GetByClientId(...)` → `CancelOrder`; else, with the capability, `CancelOrderWithClientOrderId(ToExchange(id), symbol)`; with `profile.StopsAreTriggerOrders` (OKX) an `EmergencyStop` order is cancelled with `params["trigger"] = true`; `OrderNotFound` → `Rejected "ordine non trovato"`; network error → `Pending "esito incerto: …"`.
- Open orders: `FetchOpenOrders(symbol)`, and with `StopsAreTriggerOrders` also `FetchOpenOrders(symbol, params { trigger = true })`, merged.
- `FindOrderAsync(clientOrderId, symbol)`: when `has["fetchOrder"]` is true, `FetchOrder("", symbol, { [ParamName] = ToExchange(...) })` (plus `trigger = true` for OKX stops); `OrderNotFound` → continue; otherwise scan `FetchOpenOrders(symbol)` and, when `has["fetchClosedOrders"]` is true, `FetchClosedOrders(symbol, now − 7 days)` for an order whose `clientOrderId` equals `ToExchange(...)`; found → `ToAck(order, clientOrderId)`, else `null`. Network errors throw `ExchangeException(transient: true)`.
- Our id for an exchange order/trade: (1) `orders.GetByExchangeOrderId(order id)`; (2) the order's `clientOrderId` equal to `ToExchange(exchangeId, x)` for `x` in `orders.GetOpen(false)` + `GetClosed(false, 200)`; (3) `"ext-" + exchange order id`.

- [ ] **Step 6: Implement `PaperExchangeAdapter.cs` and `FakeExchange.cs`**

`PaperExchangeAdapter` (default `feeRate` 0.0025 = Bitvavo base taker fee, spec 18):
- kv key `$"paper.state.{ExchangeId}"` holds `{ balances, openOrders: [OrderRequest], fills: [Fill] }` (fills older than 90 days dropped on save); the constructor restores it via `PaperExchange.Restore(balances, openOrders, feeRate, clock)`, else `new PaperExchange(initialEur, feeRate, clock)`. Every mutation runs under one lock and saves.
- `GetQuoteAsync` = `publicData.GetQuoteAsync` then `OnQuote(q)`; `OnQuote` = `paper.OnQuote` + `DrainFills` into the stored list + save when something filled. Book, candles, rules, server time delegate to `publicData`.
- Capabilities = `publicData`'s with `ClientOrderId = true`, `FetchMyTrades = true`; `StopLimit` mirrors the real exchange so 7 days of SIMULAZIONE behave like REALE (stop-limit when false → `Rejected $"stop-limit non supportato da {id}"`).
- Orders → `paper.Place`/`paper.Cancel`; open orders → `OrderAck(id, "paper-" + id, Open, 0m, null)`; balances → `paper.Balances`; fills → stored fills with `Time >= since` and matching symbol. `FindOrderAsync`: an open order → its Open ack; else stored fills for that id → `Filled` ack (filled quantity = sum, average price); else `null`. `Reset(initialEur)`: new `PaperExchange`, no fills, save.

`FakeExchange` (signature in Contract additions): `Placed` records every place call (duplicates too); a known `ClientOrderId` returns its current ack and creates nothing; `FindOrderAsync` returns the current ack of any known id in any state, else `null`; stop-limit with `!Capabilities.StopLimit` → `Rejected`; orders never fill on their own: `Fill(id, quantity, price, fee)` (defaults: remaining quantity, `LimitPrice`) sets `PartiallyFilled`/`Filled`, updates balances (buy: EUR −= qty × price + fee, base += qty; sell the reverse) and appends a `Fill` at `clock.UtcNow`. `FailNext(operation, ex)` throws `ex` once from that method; non-null `FailAlways` throws from every method. Unscripted quote → `ExchangeException("nessuna quotazione", transient: true)`. Defaults: rules `(8, 1, 0.0001m, 0.5m)`, capabilities `(true, true, true, 720, true)`, server time = clock ms + `ServerTimeOffsetMs`, book from `Books` or the quote's bid/ask with 100 000 € depth each side.

- [ ] **Step 7: Run the tests to verify they pass**

Run: the Step 3 filter → Expected: PASS (16 tests). Then `dotnet test` → Expected: PASS (`BitvavoPublicSmokeTests` returns without network).

- [ ] **Step 8: Manual smoke on NERV against Bitvavo public data (no keys, no orders)**

```powershell
$env:BOTMERCATI_LIVE_TESTS = '1'; dotnet test --filter "FullyQualifiedName~BitvavoPublicSmokeTests"; Remove-Item Env:BOTMERCATI_LIVE_TESTS
```
Expected: PASS. If Bitvavo reports different capabilities, fix the catalog profile or the `StopParamName` input, not the expectation, and record the observed values in the commit message.

- [ ] **Step 9: Commit**

```powershell
git add src/BotMercati.Engine tests/BotMercati.Tests/Engine
git commit -m "feat(engine): exchange layer with CCXT adapter, market rules, paper adapter, catalog and FakeExchange"
```

---

## Contract additions (part B1)

```csharp
// ---- BotMercati.Engine (Tasks 12–13) ----
public sealed record EngineOptions(bool Headless = false, bool SelfTest = false, int Port = 8790, string? Home = null) { public static EngineOptions Parse(string[] args); }
public sealed record EnginePaths(string Home) { public string Data { get; } public string ConfigFile { get; } public string SecretsFile { get; } public string Database { get; }
  public string Backups { get; } public string Logs { get; } public string App { get; } public string WebView2 { get; } public void EnsureCreated(); }
public static class AppPaths { /* contract members */ public static string ResolveHome(string? botMercatiHome, string localAppData); public static EnginePaths Current { get; } }
public static class EngineHost {
  public static WebApplication Build(EngineOptions options, Action<WebApplicationBuilder>? configure = null);   // unstarted; tests may map endpoints before StartAsync
  public static string Version { get; }
  public static IReadOnlyList<IPEndPoint> ListenEndpoints(EngineOptions options, SecuritySettings security);
}

// ---- BotMercati.Engine.Config (Task 12); section members are public { get; set; } with the defaults of Task 12 Step 4 ----
public sealed class AppConfig { int Version = 1; CryptoSettings Crypto; StockSettings Stocks; RiskLimits Risk; TaxSettings Tax; NotifySettings Notify;
  SecuritySettings Security; PaperSettings Paper; List<CalendarOverride> CalendarOverrides; int LogMaxFileMb = 5; }
public sealed class CryptoSettings { string ExchangeId; decimal BudgetEur; List<string> Watchlist; StrategyConfig Strategy; bool NoWithdrawAck;
  List<AssignedHolding> AssignedHoldings; bool LastTestOk; DateTimeOffset? LastTestAt; bool AllowNonEurPairs; }
public sealed record AssignedHolding(string Asset, decimal Quantity, decimal UnitCostEur);
public sealed class StockSettings { decimal BudgetEur; List<string> Watchlist; StrategyConfig Strategy; TaxRegime Regime; Dictionary<string, string> StooqSymbols; }
public sealed class TaxSettings { TaxRegime CryptoRegime; List<CarriedLoss> OpeningLosses; decimal DeclaredWealthEur; }   // stock regime = StockSettings.Regime
public sealed class NotifySettings { TelegramSettings Telegram; EmailSettings Email; }
public sealed class TelegramSettings { bool Enabled; string? ChatId; }
public sealed class EmailSettings { bool Enabled; string? Host; int Port; string? User; string? To; }
public sealed class SecuritySettings { string? PasswordHash; bool LanEnabled; int LanPort; }
public sealed class PaperSettings { decimal InitialEur; }                                  // the 7-day clock lives in kv (Task 18), never in config.json
public sealed record CalendarOverride(Venue Venue, int Year, List<DateOnly> Holidays, List<EarlyCloseEntry>? EarlyCloses = null);
public sealed record EarlyCloseEntry(DateOnly Date, TimeOnly Close);
public static class AppConfigExtensions { public static void ApplyCalendarOverrides(this AppConfig cfg); }
// added on ConfigStore: public AppConfig Current { get; } public string? LoadWarning { get; } public static JsonSerializerOptions JsonOptions { get; }
// added on SecretStore: public IReadOnlyList<string> CurrentValues(); public string? LoadWarning { get; }
public static class SecretNames { public const string ExchangeApiKey = "exchange.apiKey", ExchangeSecret = "exchange.secret",
  ExchangePassphrase = "exchange.passphrase", TelegramToken = "telegram.token", SmtpPassword = "smtp.password"; }

// ---- BotMercati.Engine.Logging (Task 12) ----
public sealed class ScrubbingLoggerProvider : ILoggerProvider { public ScrubbingLoggerProvider(string logDirectory, Func<IEnumerable<string>> secretValues,
  bool writeToConsole = false, long maxFileBytes = 5_242_880, int maxFiles = 10); }
public static class LogScrubber { public static string Scrub(string text, IEnumerable<string> secretValues); }

// ---- BotMercati.Engine.Security / .Api (Task 13) ----
public sealed class SessionToken { public string Value { get; } public bool Matches(string? candidate); }
public sealed record LoginResult(bool Ok, string? SessionId, string? Error);          // Error: "rate_limited" | "wrong_password" | "password_not_set"
public sealed class LanAuth { public LanAuth(IClock clock); public LoginResult TryLogin(string remoteIp, string password, string? passwordHash);
  public bool IsValidSession(string? sessionId); public void RevokeAll(); }
public sealed class SecurityMiddleware { public SecurityMiddleware(RequestDelegate next, SessionToken token, LanAuth lan, ConfigStore config, EngineOptions options); public Task InvokeAsync(HttpContext ctx); }
public static class EndpointsSecurity { public static void MapSecurityEndpoints(this WebApplication app); }   // "/", "/index.html", /api/health, /api/login

// ---- BotMercati.Engine.Data (Task 14) ----
public sealed class Db { public Db(string path); public string Path { get; } public SqliteConnection Open(); public void Migrate(); public int SchemaVersion(); }
public sealed class Backup { public Backup(Db db, string backupsDir, IClock clock, int keep = 14); public string RunNow(); public string? RunIfDue(); }
public sealed record OrderRecord(OrderRequest Request, string ExchangeId, bool IsPaper, OrderState State, string? ExchangeOrderId, decimal FilledQuantity,
  decimal? AveragePrice, string? Error, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
public sealed class OrderRepository { void Upsert(OrderRecord o); OrderRecord? GetByClientId(string clientOrderId); OrderRecord? GetByExchangeOrderId(string exchangeOrderId);
  IReadOnlyList<OrderRecord> GetOpen(bool isPaper); IReadOnlyList<OrderRecord> GetClosed(bool isPaper, int limit = 200); int CountCreatedSince(DateTimeOffset since, bool isPaper); }
public sealed class FillRepository { bool Add(Fill f, bool isPaper); bool Exists(Fill f, bool isPaper);
  IReadOnlyList<Fill> Since(DateTimeOffset since, bool isPaper, string? symbol = null); DateTimeOffset? LatestTime(bool isPaper); }
public sealed class PositionRepository { PositionState? Get(string symbol, bool isPaper); void Upsert(PositionState p, bool isPaper);
  void Delete(string symbol, bool isPaper); IReadOnlyList<PositionState> All(bool isPaper); void DeleteAll(bool isPaper); }
public sealed record StockPositionRecord(long Id, string Symbol, string Currency, decimal Quantity, decimal AverageEntryPrice, decimal AverageCostEur, bool ManagedByBot,
  string Source, DateOnly OpenedOn, decimal HighestPriceSinceEntry, decimal InitialStopDistance, int TakeProfitStepsDone, string StrategyId)
  { public PositionState ToPositionState(); }    // Source "manual" | "csv" | "suggestion"; prices in the instrument currency, AverageCostEur in EUR
public sealed class StockPositionRepository { IReadOnlyList<StockPositionRecord> All(); StockPositionRecord? Get(long id); StockPositionRecord? GetBySymbol(string symbol);
  long Upsert(StockPositionRecord p); void Delete(long id); }                         // one row per symbol
public sealed record JournalEntry(long Id, DateTimeOffset Time, string Kind, MarketKind? Market, string? Symbol, string Message, string? DataJson);
public sealed class JournalRepository { long Add(JournalEntry e); IReadOnlyList<JournalEntry> Query(DateTimeOffset? from = null, DateTimeOffset? to = null, string? kind = null, int limit = 200); }
public enum SuggestionState { Pending, Executed, Ignored, Expired }
public sealed record StockSuggestion(long Id, string Key, DateTimeOffset CreatedAt, string Symbol, OrderSide Side, decimal Quantity, decimal LimitPrice, decimal? BrokerStopPrice,
  DateTimeOffset ValidUntil, OrderPurpose Purpose, string Reason, decimal TaxEstimateEur, decimal FeeEstimateEur, DateTimeOffset DataAsOf,
  SuggestionState State = SuggestionState.Pending, decimal? ExecutedPrice = null, decimal? ExecutedQuantity = null, decimal? ExecutedFeesEur = null, DateTimeOffset? ExecutedAt = null);
public sealed class SuggestionRepository { long Add(StockSuggestion s); StockSuggestion? Get(long id); IReadOnlyList<StockSuggestion> List(SuggestionState? state = null, int limit = 200);
  bool UpdateState(long id, SuggestionState expected, SuggestionState next, decimal? executedPrice = null, decimal? executedQuantity = null, decimal? executedFeesEur = null, DateTimeOffset? executedAt = null); }
public sealed class CandleRepository { void Upsert(string source, string symbol, IEnumerable<Candle> candles);
  IReadOnlyList<Candle> Get(string source, string symbol, DateTimeOffset from, DateTimeOffset? to = null); DateTimeOffset? LastTime(string source, string symbol); }
public sealed record FxRate(DateOnly Date, string Currency, decimal UnitsPerEur);
public sealed class FxRepository { void Upsert(IEnumerable<FxRate> rates); FxRate? GetOnOrBefore(string currency, DateOnly date); }      // at most 7 days back
public sealed record BacktestRecord(long Id, DateTimeOffset CreatedAt, IReadOnlyList<string> Symbols, string StrategyKind, string ParamsHash, double Cagr, double MaxDrawdown, string ResultJson);
public sealed class BacktestRepository { long Add(BacktestRecord r); BacktestRecord? Get(long id); IReadOnlyList<BacktestRecord> List(int limit = 50); bool AnyWithParamsHash(string paramsHash); }
public sealed class KvRepository { string? Get(string key); void Set(string key, string value); void Delete(string key); T? GetJson<T>(string key); void SetJson<T>(string key, T value); }
public sealed class TaxRepository { long AddRealization(MarketKind market, bool isPaper, Realization r); IReadOnlyList<Realization> Realizations(MarketKind market, bool isPaper);
  void ReplaceLosses(MarketKind market, IEnumerable<CarriedLoss> losses); IReadOnlyList<CarriedLoss> Losses(MarketKind market); }
public sealed class Repositories { public Repositories(Db db); /* public get-only properties: */ OrderRepository Orders; FillRepository Fills; PositionRepository Positions;
  StockPositionRepository StockPositions; JournalRepository Journal; SuggestionRepository Suggestions; CandleRepository Candles; FxRepository Fx;
  BacktestRepository Backtests; KvRepository Kv; TaxRepository Tax; }
// (all repository members above are public; each repository has a public (Db db) constructor)

// ---- BotMercati.Engine.Market (Task 15) ----
public sealed class YahooStockData : IStockData { public YahooStockData(HttpClient http, IClock clock, ILogger<YahooStockData>? log = null); public string? LastError(string symbol); }
public sealed class StooqData : IStockData { public StooqData(HttpClient http, IReadOnlyDictionary<string, string>? symbolMap = null); }   // history only; quote = null
public sealed class FallbackStockData : IStockData { public FallbackStockData(IStockData primary, IStockData fallback); }
public static class StockSymbols { public static Venue VenueFor(string symbol); public static string CurrencyFor(string symbol); }
public sealed class EcbFx : IFxRates { public EcbFx(HttpClient http, FxRepository repo, IClock clock, ILogger<EcbFx>? log = null); public Task<bool> RefreshAsync(CancellationToken ct); }
public sealed record FearGreedReading(int Value, string Label, DateTimeOffset AsOf);                  // Label in Italian
public sealed class FearGreedClient { public FearGreedClient(HttpClient http); public Task<FearGreedReading?> GetAsync(CancellationToken ct); }
public sealed record MarketAlert(string Symbol, bool Stale, string Message, DateTimeOffset Time);
public sealed class MarketDataHub {
  public MarketDataHub(IClock clock, int cryptoMaxAgeSeconds = 120, int stockMaxAgeSeconds = 1200);
  public int CryptoMaxAgeSeconds { get; set; } public int StockMaxAgeSeconds { get; set; } public const int FearGreedMaxAgeHours = 48;
  public DataPoint<Quote> GetQuote(string symbol); public IReadOnlyCollection<string> Symbols { get; }
  public void UpdateQuote(MarketKind market, string symbol, Quote? quote, string? error);            // quote null = failed fetch, last value kept
  public void EvaluateStaleness();
  public DataPoint<int> FearGreed { get; } public string? FearGreedLabel { get; } public void UpdateFearGreed(FearGreedReading? reading, string? error);
  public event Action<MarketAlert>? Alert; public event Action<string, DataPoint<Quote>>? QuoteChanged;
}

// ---- BotMercati.Engine.Exchange (Task 16) ----
// added member on the contract interface ICryptoExchange (spec 18.2; every implementation: CcxtExchangeAdapter, PaperExchangeAdapter, FakeExchange):
//   Task<OrderAck?> FindOrderAsync(string clientOrderId, string symbol, CancellationToken ct);       // open AND closed orders; null = the exchange has no such order
public sealed record ExchangeCredentials(string ApiKey, string Secret, string? Passphrase);            // ToString() masked
public sealed class ExchangeException : Exception { public ExchangeException(string message, bool transient, Exception? inner = null); public bool Transient { get; } }
// added on MarketRules: public string? Validate(decimal quantity, decimal price);                     // null = ok, else "sotto il minimo dell'exchange (…)"
public enum ClientIdStyle { None, Raw, Uuid, Alnum }
public sealed record ExchangeProfile(string Id, ClientIdStyle ClientIdStyle, int MaxCandlesPerRequest, bool RequiresPassphrase,
  bool TradesNeedSymbol = false, bool StopsAreTriggerOrders = false, string ClientIdParam = "clientOrderId");   // Bitvavo / OKX / Coinbase specifics (spec 18)
// added on ExchangeCatalog: public static ExchangeProfile ProfileFor(string exchangeId);
public static class CcxtMapping {
  public static Quote ToQuote(string symbol, ccxt.Ticker t, DateTimeOffset fallbackTime);
  public static OrderBookTop ToBookTop(ccxt.OrderBook b, DateTimeOffset fallbackTime);
  public static IReadOnlyList<Candle> ToCandles(IEnumerable<ccxt.OHLCV> rows);
  public static IReadOnlyDictionary<string, decimal> ToBalances(ccxt.Balances b);
  public static MarketRules ToRules(ccxt.MarketInterface m, int precisionMode);
  public static OrderAck ToAck(ccxt.Order o, string clientOrderId);
  public static Fill ToFill(ccxt.Trade t, string clientOrderId);
  public static string? StopParamName(Dictionary<string, object>? has, Dictionary<string, object>? spotCreateOrderFeatures);
  public static ExchangeCapabilities ToCapabilities(Dictionary<string, object>? has, Dictionary<string, object>? spotCreateOrderFeatures, IEnumerable<ccxt.MarketInterface> markets, ExchangeProfile profile);
}
public static class CcxtClientIds { public static string ToExchange(string exchangeId, string clientOrderId);   // UUID in; OKX → without dashes
  public static string ParamName(string exchangeId); }                                                // "clientOrderId" | Coinbase "client_order_id"
public sealed class CcxtExchangeAdapter : ICryptoExchange {
  public const long BitvavoOperatorId = 20261130;
  public CcxtExchangeAdapter(string exchangeId, ExchangeCredentials? credentials, OrderRepository? orders, IClock clock, ILogger? log = null);   // credentials null = public data only
  public static ccxt.Exchange CreateClient(string exchangeId, ExchangeCredentials? credentials);
}
public sealed class PaperExchangeAdapter : ICryptoExchange {
  public PaperExchangeAdapter(ICryptoExchange publicData, KvRepository kv, IClock clock, decimal initialEur, decimal feeRate = 0.0025m);   // Bitvavo base taker fee
  public void OnQuote(Quote quote); public void Reset(decimal initialEur);
}

// ---- tests/BotMercati.Tests, namespace BotMercati.Tests.Engine (test support) ----
public sealed class TempDir : IDisposable { public string Path { get; } public string File(string name); }
public static class Fixture { public static string Text(string name); }
public sealed class EngineTestHost : IAsyncDisposable {
  public const string SameOrigin = "same";
  public WebApplication App { get; } public HttpClient Client { get; } public string Token { get; } public string Home { get; }
  public static Task<EngineTestHost> StartAsync(Action<AppConfig>? config = null, Action<WebApplicationBuilder>? builder = null, Action<WebApplication>? app = null);
  public HttpRequestMessage Req(HttpMethod method, string path, bool withToken = true, string host = "127.0.0.1:8790", string? remoteIp = null, string? origin = SameOrigin);
}
public sealed class FakeHttpHandler : HttpMessageHandler { public FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond);
  public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } public List<HttpRequestMessage> Requests { get; }
  public static HttpResponseMessage Text(string body, HttpStatusCode code = HttpStatusCode.OK); }
public sealed class FakeExchange : ICryptoExchange {
  public FakeExchange(IClock clock, string exchangeId = "fake", bool isPaper = false);
  public ExchangeCapabilities Capabilities { get; set; } public long ServerTimeOffsetMs { get; set; }
  public Dictionary<string, MarketRules> Rules { get; } public Dictionary<string, decimal> Balances { get; } public Dictionary<string, List<Candle>> Candles { get; }
  public Dictionary<string, OrderBookTop> Books { get; }
  public void SetQuote(string symbol, decimal bid, decimal ask, decimal? last = null);               // Time = clock.UtcNow; last defaults to (bid+ask)/2
  public List<OrderRequest> Placed { get; } public List<string> Cancelled { get; }
  public void Fill(string clientOrderId, decimal? quantity = null, decimal? price = null, decimal fee = 0m);
  public void FailNext(string operation, Exception ex); public Exception? FailAlways { get; set; }
}
```

Behaviour notes for consumers (no new signatures):
- `DataPoint<int>` has an unconstrained `T? Value`, so a missing Fear & Greed value is `Value = 0` with `AsOf = null`: test `AsOf`, not `Value`.
- Paper and live data never mix: order, fill, position and realization rows carry `isPaper`; the paper adapter's balances/orders/fills live in kv key `paper.state.<exchangeId>`.
- A `Pending` ack whose `Error` starts with `"esito incerto"` means the order may exist on the exchange: reconcile open orders and fills, and look it up with `FindOrderAsync` (open and closed), before placing anything for that signal again.
- The catalog's first entry `bitvavo` is the default `Crypto.ExchangeId`; OKX UE is the CCXT id `myokx`.
- Changing `Security.LanEnabled`/`LanPort` takes effect at the next engine start; calendar overrides removed from config take effect at restart.
- ccxt-facing code uses `using Cx = ccxt;`; `using ccxt;` breaks name resolution inside `BotMercati.Engine.Exchange`.

### Task 17: CryptoBot cycle, Reconciler, emergency stops, STOP/halt/anomaly, Journal, ClientOrderIds

**Files:**
- Create: `src/BotMercati.Engine/Bot/ClientOrderIds.cs`, `Bot/InstrumentResolver.cs`, `Bot/Journal.cs`, `Bot/BotState.cs` (`BotMode`, `BotState`), `Bot/Reconciler.cs` (`Reconciler`, `ReconcileReport`), `Bot/CryptoBot.cs` (`CryptoBot`, `CryptoEquity`), all under `src/BotMercati.Engine/`
- Create: `tests/BotMercati.Tests/Engine/EngineFixture.cs` (reused by Tasks 18–22)
- Test: `tests/BotMercati.Tests/Engine/CryptoBotTests.cs`

**Interfaces:**
Consumes:
- Core: `RiskManager` (+ `IsProtective`), `RiskContext` (Task 6); `ExitRules.*`, `IStrategy`, `Signal`, `MarketSnapshot`, `PortfolioContext`, `StrategyFactory`, `TrendAtrParams` (Tasks 7–8); `TaxLedger`, `Realization`, `CostLedgerFactory` (Tasks 4–5); `MarketCalendar` (Task 3); test helpers `ScriptedStrategy`, `SyntheticCandles`.
- Part B1: `AppConfig`, `TempDir` (Task 12); `Repositories` (`Orders`, `Fills`, `Positions`, `Kv`, `Tax`, `Journal`, `Candles`), `OrderRecord`, `JournalEntry` (Task 14); `MarketDataHub.UpdateQuote/GetQuote/Alert`, `StockSymbols` (Task 15); `ICryptoExchange` (incl. `FindOrderAsync`), `MarketRules.Validate`, `ExchangeException`, `FakeExchange` (Task 16).

Produces (signatures in "Contract additions (part B2)"):
- `ClientOrderIds.For` (contract) and `InstrumentResolver.For`.
- `Journal(Repositories, IClock)` with the contract `Write`, `event Written` and `AttachMarketAlerts(MarketDataHub)`.
- `BotState.Load/Save/IsPaper`.
- `Reconciler` (`Reconciled`, `ReconcileAsync`, `SyncAsync`, `ApplyFill`, `LedgerFor`).
- `CryptoBot` (`RunCycleAsync`, `Start`, `StopAsync`, `RemoveEmergencyStopsAsync`, `Unhalt`, `GetEquity`).

Paper and live never mix. Every row is keyed by `isPaper = state.Mode == BotMode.Paper`, and the kv account tag `acct` is `"paper"` or `"live"`.

- [ ] **Step 1: Shared engine fixture** — `tests/BotMercati.Tests/Engine/EngineFixture.cs` (usings: `BotMercati.Core.Model`, `.Strategies`, `.Tax`, `.Time`, `BotMercati.Engine.Bot`, `.Config`, `.Data`, `.Exchange`, `.Market`, `BotMercati.Tests.Core`, `Microsoft.Data.Sqlite`)

```csharp
public sealed class EngineFixture : IDisposable
{
    public readonly TempDir Dir = new();
    public readonly FakeClock Clock; public readonly Repositories Repo; public readonly Journal Journal; public readonly MarketDataHub Hub; public readonly FakeExchange Ex;
    public readonly AppConfig Config = new();
    public BotState State; public Reconciler? Reconciler;
    public EngineFixture(DateTimeOffset start, bool live = false)
    {
        Clock = new FakeClock(start);
        var db = new Db(Dir.File("bm.db")); db.Migrate();
        Repo = new Repositories(db); Journal = new Journal(Repo, Clock); Hub = new MarketDataHub(Clock); Journal.AttachMarketAlerts(Hub);
        Ex = new FakeExchange(Clock, isPaper: !live);
        Config.Crypto.BudgetEur = 10_000m; Config.Crypto.Watchlist = ["BTC/EUR"]; Config.Tax.CryptoRegime = TaxRegime.Dichiarativo;
        var month = SyntheticCandles.FromCloses(Enumerable.Repeat(100m, 31), new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero)); // 1 Nov … 1 Dec
        foreach (var s in new[] { "BTC/EUR", "ETH/EUR" }) { Ex.Candles[s] = month; Ex.Rules[s] = new MarketRules(8, 2, 0.0001m, 5m); }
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
    public void Dispose() { SqliteConnection.ClearAllPools(); Dir.Dispose(); }
}
```

- [ ] **Step 2: Write the failing tests** — `CryptoBotTests.cs` (usings: `BotMercati.Core.Model`, `.Strategies`, `BotMercati.Engine.Bot`, `.Data`, `.Exchange`, `BotMercati.Tests.Core`)

```csharp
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
        await bot.RunCycleAsync(default);                                                             // 10 660 ≤ 11 000 × 0,97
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
}
```

- [ ] **Step 3: Run to verify failure** — `dotnet test --filter "FullyQualifiedName~CryptoBotTests"`. Expected: FAIL. The build stops with CS0246 because `ClientOrderIds`, `Journal`, `BotState`, `Reconciler` and `CryptoBot` do not exist yet.

- [ ] **Step 4: Implement the small types** (namespace `BotMercati.Engine.Bot`)
- `ClientOrderIds.For` returns a deterministic UUID (spec 18.1 overrides the skeleton's `"bm-"` format): take the first 16 bytes of `SHA256(UTF8($"{exchangeId}|{symbol}|{purpose}|{signalDay:yyyy-MM-dd}|{sequence}"))`, set `b[6] = (b[6] & 0x0F) | 0x40` and `b[8] = (b[8] & 0x3F) | 0x80` (version-4/variant bits, so strict UUID validators such as Bitvavo's accept it), and format lowercase `8-4-4-4-12`. Format the input with the invariant culture. `CcxtClientIds` (Task 16) adapts it per exchange (OKX drops the dashes).
- `InstrumentResolver.For` upper-cases the symbol. A symbol containing `/` becomes `(Crypto, Venue.Crypto, quote part, TaxCategory.Crypto, base part)`. Any other symbol becomes `(Stock, StockSymbols.VenueFor, StockSymbols.CurrencyFor, Financial, symbol without ".MI")`.
- `Journal.Write`: Rejects kinds outside the 11 in the contract with `ArgumentException`. Serializes `data` compactly (`new JsonSerializerOptions(ConfigStore.JsonOptions) { WriteIndented = false }`), stores the entry with `repo.Journal.Add`, then raises `Written`. Exceptions thrown by subscribers are swallowed.
- `AttachMarketAlerts(hub)` subscribes `hub.Alert += a => Write("alert", a.Message, InstrumentResolver.For(a.Symbol).Market, a.Symbol)`. This is the only place stale-data alerts come from: one per stale episode, plus one on recovery.
- `BotState.Load/Save` use these kv keys: `bot.mode`: `"paper"` or `"live"`, default paper. `bot.running`: `"1"` when running, default stopped. `bot.halted` and `bot.halt_reason`. `bot.anomaly_until`: round-trip `"O"` format. `Load` sets `StartedAt = clock.UtcNow`.

- [ ] **Step 5: Implement `Reconciler`**

**`SyncAsync`** runs every cycle:
1. Fetch fills. `since = (Fills.LatestTime ?? oldest open order's CreatedAt ?? now) − 1 min`. In paper mode, `since` is never earlier than kv `paper.reset_at`. Pass the result of `GetFillsSinceAsync(null, since)` to `ApplyFill` in time order.
2. Check local orders that are `Pending`, `Open` or `PartiallyFilled` and were last updated more than 60 s ago. The 60 s grace period lets the exchange list orders that were just placed. Listed by `GetOpenOrdersAsync(null)`: copy the exchange's state and filled quantity. Not listed: ask `FindOrderAsync(id, symbol)` (open **and** closed orders, spec 18.2). Found → copy its state and filled quantity (fills arrive through step 1). `null` → mark `Cancelled` and journal `order` `"Ordine {id} non più presente sull'exchange: segnato come annullato"`. A transient error leaves the order untouched until the next cycle, so a `Pending` order with `"esito incerto"` is never sent again before the exchange has said it does not exist.

**`ReconcileAsync`** runs `SyncAsync`, then:
- Journals one `alert` for each remote open order whose id is not in the DB (the adapter reports those as `ext-*`: placed by hand, or before a database restore), once per exchange order id (kv `alert.unknown:{exchangeOrderId}`).
- In live mode, journals an `alert` when the base-asset balance is lower than a position's quantity. The position itself is not changed.
- Sets `Reconciled`. It stays true only while `state.Mode` equals the mode that was reconciled.

**`ApplyFill`**:
- Skip the fill if it is an `ext-*` fill, if its order is not in `Orders`, or if `Fills.Add` returns false (duplicate).
- Order: `FilledQuantity += qty`. The state becomes `Filled` once `Request.Quantity` is reached, otherwise `PartiallyFilled`.
- Fee in EUR: `Fee` when the fee currency is EUR, `Fee × Price` when it is the base asset, otherwise 0.
- Buy: `avg' = (q·avg + qty·price)/(q + qty)` and `highest' = max(highest, price)`. A new position takes `strategyId` and `stopDistance` from kv `order.meta:{id}` and sets `ManagedByBot = true`.
- Sell: Cost comes from the cost ledger for `min(qty, ledger.Quantity)`. Any uncovered quantity costs 0 and gets one `alert`: `"costo non documentato = zero"`. Record `Tax.AddRealization(Crypto, isPaper, new Realization(symbol, Crypto, LocalDate(Venue.Crypto, time), qty·price, cost, feeEur))`. A `TakeProfit` order that reaches `Filled` increments `TakeProfitStepsDone`. A position at quantity 0 is removed with `Positions.Delete`.
- Journal `fill` with `"Eseguito: {Acquisto|Vendita} {qty} {symbol} a {FormatEur(price)}"` and data `{ clientOrderId, purpose, feeEur, taxEur }`. `taxEur` is `LedgerFor(isPaper).Record(r).TaxEur`.

**Ledgers** are not cached; every call rebuilds them, so settings changes apply immediately.
- Per-symbol cost ledger: `CostLedgerFactory.Create(MethodFor(cfg.Tax.CryptoRegime, Crypto))`, LIFO by default. It replays the account's fills; buys enter at `qty·price` because crypto fees are not deductible. Live ledgers first add `Buy(DateTimeOffset.MinValue, qty, qty·unitCostEur)` for each `Crypto.AssignedHoldings` entry.
- `LedgerFor(isPaper)` = `new TaxLedger(cfg.Tax.CryptoRegime, isPaper ? null : the crypto-basket OpeningLosses)`, replaying `Tax.Realizations(Crypto, isPaper)`.

- [ ] **Step 6: Implement `CryptoBot`**

Defaults:
- `strategyFor = _ => StrategyFactory.Create(cfg.Crypto.Strategy, lastPacFill)`, where `lastPacFill(symbol)` = the `Time` of the account's newest buy fill of `symbol` whose order (`Orders.GetByClientId`) has purpose `Pac`, else `null`
- `trend = cfg.Crypto.Strategy.Trend ?? new()`
- `rm = new RiskManager(cfg.Risk)`

**`RunCycleAsync`**:
1. Run `ReconcileAsync` if not yet `Reconciled`, otherwise `SyncAsync`. Return if `!Running`.
2. `skewMs = GetServerTimeMsAsync − now`. Capabilities are cached per instance and rules per cycle.
3. Quotes, for every watchlist and position symbol: Call `GetQuoteAsync` in try/catch and pass the result to `hub.UpdateQuote(Crypto, symbol, quote or null, error)`. If `hub.GetQuote` is stale or empty, skip the symbol: no order and no eval marker. The hub raises the single alert. Fresh quotes feed a `(Time, Last)` window covering `AnomalyWindowMinutes`. When `rm.IsAnomalous` fires and no pause is active, set `AnomalyPauseUntil = now + AnomalyPauseMinutes`, save, and journal `alert` `"Prezzi anomali su {symbol}: nuove decisioni sospese fino alle {Rome HH:mm}"`.
4. Equity: `cash = BudgetEur + Σ sells (qty·price − feeEur) − Σ buys (qty·price + feeEur)` over the account's fills since `paper.reset_at`. `equity = cash + Σ qty·Last`. kv `bot.peak:{acct}` holds the running maximum; `bot.daystart:{acct}:{Rome date}` holds the first equity of the day. Only when every position has a fresh quote, run `CheckHaltConditions`. A new `TriggerHalt` sets `Halted`/`HaltReason`, saves, journals `halt` once, and cancels open `Entry`/`Pac` orders. When `DeclaredWealthEur > 0` and the crypto share is above `MaxCryptoShareOfWealth`, journal one `alert` per Rome day.
5. For each fresh symbol, watchlist first: Update `HighestPriceSinceEntry`. Review alerts for every position (spec 9.3, all strategies): with `drop = Last / AverageEntryPrice − 1`, at `≤ −0.35` journal `alert` `"Revisione obbligatoria: {symbol} a -35% dal prezzo medio ({FormatEur(Last)} alle {Rome HH:mm})"`, otherwise at `≤ −0.20` the same text with `-20%`; each level once per position (kv `crypto.review:{acct}:{symbol}` = `"20"`/`"35"`, deleted when the position closes); never an order. Daily candles come from `GetDailyCandlesAsync(symbol, now − 400 days)` at most once per symbol per Rome day (kept in memory) and are stored with `Candles.Upsert(ExchangeId, symbol, …)`, the cache that `/api/hud` sparklines and `/api/estimates` read (Task 21). Completed candles are those with `Time + 1 day <= now`. If there are none, journal one `alert` per episode: `"candele giornaliere mancanti per {symbol}"`. If the newest completed date is after kv `eval:{acct}:{symbol}`, compute `daily = strategyFor(symbol).Evaluate(new MarketSnapshot(InstrumentResolver.For(symbol), completed, quote, now), position, portfolio)`, with `portfolio = new PortfolioContext(BudgetEur, max(0, cash), {symbol → qty × Last} of every crypto position, now)` (the values drive the rebalance weights and the trim to the maximum weight), and journal one `decision` with its reason. Write the marker only after the symbol is handled. A `"trend"` position with `InitialStopDistance == 0` (an assigned holding) gets `ExitRules.InitialStopDistance(Atr(completed)[^1], AtrStopMultiplier)`. For `"trend"` positions, `live = ExitRules.Evaluate(pos, quote, double.NaN, trend, symbol)`. `signal = daily` if it is not None, otherwise `live`. A Buy or Sell goes to `TryPlace`. In live mode, refresh the emergency stop afterwards.

**`TryPlace`**:
1. Price and quantity: `price = rules.RoundPrice(rm.MarketableLimitPrice(side, quote), side)`. Every order, `StopExit` included, is a marketable limit. Buy quantity: `BuyAmountEur / price`. Sell quantity: `min(pos.Quantity × SellFraction, pos.Quantity − open non-emergency sells)`. Then apply `RoundAmount`.
2. Client id: `day = LocalDate(Venue.Crypto, now)` and `base = TakeProfit ? TakeProfitStepsDone : 0`. Use the first `k` in `base..base+4` whose id is absent or stored `Cancelled`/`Rejected`. Return without placing when: that id exists in any other state, including a Pending order with an `"esito incerto"` error; kv `skip:{id}` is set; an open order already exists for the same symbol and purpose.
3. `rules.Validate(qty, price)` not null → set kv `skip:{id}` and journal one `decision` `$"Ordine {purpose} su {symbol} saltato: {reason}"`. The reason starts with `"sotto il minimo"`.
4. A non-protective notional above `Ask/BidDepthEurWithin2Pct` → `decision` `"mercato troppo sottile"`.
5. Risk check: `rm.Check(order, new RiskContext(BudgetEur, equity, peak, dayStart, Orders.CountCreatedSince(Rome midnight, isPaper), positionValueAfter, quote, now, skewMs, Halted, AnomalyPauseUntil > now))`. A refusal → `decision` `$"Ordine rifiutato dal gestore del rischio: {reason}"`. Steps 4 and 5 journal at most once per (id, reason).
6. Place the order: A sell that is not an emergency stop first cancels the symbol's emergency stop, which holds the coins. `Entry` and `Pac` write kv `order.meta:{id}` = `{ strategyId, stopDistance = StopPrice is null ? 0 : quote.Last − StopPrice }`. Call `Orders.Upsert` with state `Pending` **before** `PlaceLimitOrderAsync`, then store the ack. Journal `order` `"Ordine {Acquisto|Vendita} {qty} {symbol} a {price} € ({purpose}): {reason}"` with data `{ clientOrderId, isPaper }`. A `Rejected` ack also journals a `decision` with `ack.Error`.

**Emergency stop** (live mode, Running, position with `Quantity > 0 && InitialStopDistance > 0`):
- If `!caps.StopLimit`, journal one `alert` per symbol (kv `alert.nostoplimit:{symbol}`): `"L'exchange non supporta ordini stop-limit: nessuno stop di emergenza per {symbol}"`.
- Otherwise compute: `qty = RoundAmount(pos.Quantity − open non-emergency sells)`; `stop = RoundPrice(ExitRules.EmergencyStopPrice(pos, trend), Sell)`; `limit = RoundPrice(stop × (1 − MaxLimitOffset), Sell)`
- If `Validate` fails, cancel any existing stop.
- Keep the open stop when it has the same quantity and `stop < existing.StopPrice × 1.01`. Otherwise cancel it and place `PlaceStopLimitOrderAsync(new OrderRequest(id, symbol, Sell, qty, limit, EmergencyStop, "stop di emergenza", stop))` with the next free sequence, persisted and journaled the same way.

**Other members**:
- `StopAsync(source)`: Sets `Running = false` and saves. Cancels open `Entry`, `TakeProfit`, `Rebalance` and `Pac` orders on the exchange, then marks them `Cancelled` in the DB. `EmergencyStop` and in-flight `StopExit` orders are kept. Journals `stop` `$"STOP da {source}: annullati {n} ordini, stop di emergenza mantenuti"` and returns `n`.
- `RemoveEmergencyStopsAsync` cancels the emergency stops and journals `stop`.
- `Start` sets `Running = true` and journals `manual`.
- `Unhalt` clears the halt, resets peak and day-start to the current equity, and journals `manual`.
- `GetEquity` uses the last quotes, falling back to `AverageEntryPrice`.

- [ ] **Step 7: Run to verify pass** — same filter. Expected: PASS (8 tests).

- [ ] **Step 8: Commit**

```powershell
dotnet test
git add src/BotMercati.Engine/Bot tests/BotMercati.Tests/Engine/EngineFixture.cs tests/BotMercati.Tests/Engine/CryptoBotTests.cs
git commit -m "feat(engine): crypto bot cycle with reconciliation, idempotent orders, emergency stops, STOP and halt"
```

---

### Task 18: LiveGate (eligibility + activation) and mode switching

**Files:**
- Create: `src/BotMercati.Engine/Bot/LiveGate.cs` (`GateCheck`, `GateResult`, `ActivationResult`, `LiveGate`)
- Test: `tests/BotMercati.Tests/Engine/LiveGateTests.cs`

**Interfaces:**
Consumes:
- `BotState`, `Journal`, `EngineFixture` (Task 17).
- `Repositories.Kv/Backtests/Positions`, `BacktestRecord` (Task 14).
- `AppConfig.Crypto.{LastTestOk, LastTestAt, NoWithdrawAck, BudgetEur, Strategy}`, `Risk`, `Security.PasswordHash`, `PasswordHasher` (Task 12).
- `StrategyFactory` (Task 8).

Produces:
- `GateCheck`, `GateResult`, and `ActivationResult` whose `Error` is `confirm_required`, `live_not_allowed` or `wrong_password`.
- `LiveGate` with `Evaluate`, `RecordPaperActivity`, `Activate`, `SwitchToPaper` and static `LimitsHash`.
- Check ids in order: `connection`, `noWithdraw`, `budget`, `password`, `backtest`, `paper7d`.

- [ ] **Step 1: Write the failing tests** (usings: `BotMercati.Core.Model`, `.Strategies`, `BotMercati.Engine.Bot`, `.Config`, `.Data`)

```csharp
public class LiveGateTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    // Everything satisfied except what the arguments break; SIMULAZIONE ran from T0 to T0 + paperDays.
    static EngineFixture Setup(out LiveGate gate, bool backtest = true, double paperDays = 7)
    {
        var f = new EngineFixture(T0);
        f.Config.Crypto.LastTestOk = true; f.Config.Crypto.LastTestAt = T0; f.Config.Crypto.NoWithdrawAck = true; f.Config.Crypto.BudgetEur = 1_000m;
        f.Config.Security.PasswordHash = PasswordHasher.Hash("pass-1234");
        if (backtest) f.Repo.Backtests.Add(new BacktestRecord(0, T0, ["BTC/EUR"], "trend", StrategyFactory.Create(f.Config.Crypto.Strategy).ParamsHash, 0.1, -0.2, "{}"));
        gate = new LiveGate(f.Repo, f.Journal, f.State, () => f.Config, f.Clock);
        gate.RecordPaperActivity(); f.Clock.Advance(TimeSpan.FromDays(paperDays)); gate.RecordPaperActivity();
        return f;
    }
    [Fact] public void FreshInstall_NotEligible_SixChecksInOrder()
    {
        using var f = new EngineFixture(T0);
        f.Config.Crypto.BudgetEur = 0m;
        var r = new LiveGate(f.Repo, f.Journal, f.State, () => f.Config, f.Clock).Evaluate();
        Assert.False(r.Eligible);
        Assert.Equal(new[] { "connection", "noWithdraw", "budget", "password", "backtest", "paper7d" }, r.Checks.Select(c => c.Id));
        Assert.All(r.Checks, c => Assert.False(c.Ok));
    }
    [Theory, InlineData("connection"), InlineData("noWithdraw"), InlineData("budget"), InlineData("password"), InlineData("backtest"), InlineData("paper7d")]
    public void SingleFailingCheck_BlocksEligibility(string broken)
    {
        using var f = Setup(out var gate, backtest: broken != "backtest", paperDays: broken == "paper7d" ? 6.9 : 7);
        if (broken == "connection") f.Config.Crypto.LastTestOk = false;
        if (broken == "noWithdraw") f.Config.Crypto.NoWithdrawAck = false;
        if (broken == "budget") f.Config.Crypto.BudgetEur = 0m;
        if (broken == "password") f.Config.Security.PasswordHash = null;
        var r = gate.Evaluate();
        Assert.False(r.Eligible); Assert.Equal(broken, Assert.Single(r.Checks, c => !c.Ok).Id);
    }
    [Fact] public void Eligible_AfterSevenDays_ChangedLimitsRestartTheClock()
    {
        using var f = Setup(out var gate);
        Assert.True(gate.Evaluate().Eligible);
        f.Config.Risk = f.Config.Risk with { MaxOrderEur = 400m }; gate.RecordPaperActivity();
        Assert.False(gate.Evaluate().Checks.Single(c => c.Id == "paper7d").Ok);
        f.Clock.Advance(TimeSpan.FromDays(7)); gate.RecordPaperActivity();
        Assert.True(gate.Evaluate().Eligible);
    }
    [Fact] public void Activate_Refusals_ModeStaysPaper()
    {
        using var f = Setup(out var gate, paperDays: 6);
        Assert.Equal("confirm_required", gate.Activate("attiva", "pass-1234").Error);
        var a = gate.Activate("ATTIVA", "pass-1234");
        Assert.Equal((false, "live_not_allowed"), (a.Ok, a.Error)); Assert.Contains(a.Gate.Checks, c => c.Id == "paper7d" && !c.Ok);
        f.Clock.Advance(TimeSpan.FromDays(1)); gate.RecordPaperActivity();
        Assert.Equal("wrong_password", gate.Activate("ATTIVA", "sbagliata").Error);
        Assert.Equal(BotMode.Paper, BotState.Load(f.Repo, f.Clock).Mode);
    }
    [Fact] public void Activate_PersistsLive_StopsBot_DoesNotCopyPaperPortfolio_PaperAlwaysAllowed()
    {
        using var f = Setup(out var gate);
        f.Repo.Positions.Upsert(new PositionState("BTC/EUR", 1m, 100m, 100m, 9m, 0, "trend", true), isPaper: true);
        Assert.True(gate.Activate("ATTIVA", "pass-1234").Ok);
        var st = BotState.Load(f.Repo, f.Clock);
        Assert.Equal((BotMode.Live, false), (st.Mode, st.Running));
        Assert.Empty(f.Repo.Positions.All(isPaper: false)); Assert.Single(f.Repo.Positions.All(isPaper: true));
        Assert.Contains("REALE", Assert.Single(f.Repo.Journal.Query(kind: "mode")).Message);
        f.Config.Security.PasswordHash = null;                            // going back to paper never needs checks or a password
        gate.SwitchToPaper("ui");
        Assert.Equal(BotMode.Paper, BotState.Load(f.Repo, f.Clock).Mode); Assert.Equal(2, f.Repo.Journal.Query(kind: "mode").Count);
    }
}
```

- [ ] **Step 2: Run to verify failure** — `dotnet test --filter "FullyQualifiedName~LiveGateTests"`. Expected: FAIL (CS0246 `LiveGate`).

- [ ] **Step 3: Implement `LiveGate`**
- `LimitsHash` = lowercase SHA-256 hex of `JsonSerializer.SerializeToUtf8Bytes(limits)`. The fingerprint is `$"{StrategyFactory.Create(cfg.Crypto.Strategy).ParamsHash}|{LimitsHash(cfg.Risk)}"`.
- `RecordPaperActivity()` is called by BotRunner after each crypto cycle. It does nothing unless `Mode == Paper && Running`. When the fingerprint differs from kv `paper.fingerprint`, it stores the new fingerprint and sets `paper.since = now`. It always sets `paper.last_seen = now`. Keeping the clock in kv means the loop never writes `config.json`.
- `Evaluate()` runs the checks in id order:

  | Id | Label | Ok when |
  |---|---|---|
  | `connection` | `"Test della connessione riuscito"` | `LastTestOk`. Detail: Rome `dd/MM/yyyy HH:mm` or `"mai eseguito"`. |
  | `noWithdraw` | `"Chiave senza permesso di prelievo (confermato)"` | `NoWithdrawAck` |
  | `budget` | `"Budget del bot maggiore di 0 €"` | `BudgetEur > 0` |
  | `password` | `"Password dell'app impostata"` | `PasswordHash != null` |
  | `backtest` | `"Almeno un backtest della strategia scelta"` | `Backtests.AnyWithParamsHash(current ParamsHash)` |
  | `paper7d` | `"Almeno 7 giorni di SIMULAZIONE con la stessa strategia e gli stessi limiti"` | Same fingerprint and `last_seen − since >= 7 days`. Detail: `$"{days:0.0} giorni su 7"`. |

- `Activate(confirm, password)` checks in this order: `confirm != "ATTIVA"` (ordinal) → `confirm_required`. Not eligible → `live_not_allowed`. `!PasswordHasher.Verify` → `wrong_password`. Otherwise sets `Mode = Live` and `Running = false`; the user still has to press Avvia. It saves and journals `mode` `"Modalità REALE attivata: il bot è fermo, premi Avvia per iniziare"`. The live book starts empty; nothing is copied from paper.
- `SwitchToPaper(source)` is always allowed. It sets `Mode = Paper` and `Running = false`, then journals `mode` `$"Modalità SIMULAZIONE ({source})"`. The API calls `CryptoBot.StopAsync("mode")` first, while still live, so the emergency stops stay on the exchange.

- [ ] **Step 4: Run to verify pass** — same filter. Expected: PASS (10 tests).

- [ ] **Step 5: Commit**

```powershell
dotnet test
git add src/BotMercati.Engine/Bot/LiveGate.cs tests/BotMercati.Tests/Engine/LiveGateTests.cs
git commit -m "feat(engine): live gate with 7-day paper rule, backtest check and ATTIVA activation"
```

---

### Task 19: StockAdvisor (suggestions, executed/ignored, monitored positions) + CsvImport

**Files:**
- Create: `src/BotMercati.Engine/Bot/StockAdvisor.cs`, `src/BotMercati.Engine/Bot/CsvImport.cs` (`CsvImport`, `CsvImportResult`, `CsvHolding`, `CsvRowError`)
- Modify: `src/BotMercati.Engine/Config/AppConfig.cs`: add `StockSettings.StockFeeRate = 0.0019m` and `StockFeeMinEur = 2.95m` (JSON `stocks.stockFeeRate` / `stocks.stockFeeMinEur`)
- Create: `tests/BotMercati.Tests/Engine/StockTestDoubles.cs`
- Modify: `tests/BotMercati.Tests/Engine/EngineFixture.cs`
- Test: `tests/BotMercati.Tests/Engine/StockAdvisorTests.cs`, `tests/BotMercati.Tests/Engine/CsvImportTests.cs`

**Interfaces:**
Consumes:
- Core: `RiskManager`, `TaxLedger`, `Realization`, `MarketCalendar`, `HolidayTables.EarlyClose`, `ItalianNumber`, `StrategyFactory`.
- `IStockData`, `IFxRates`, `MarketDataHub` (Task 15).
- `Repositories.StockPositions/Suggestions/Tax/Kv/Candles`, `StockPositionRecord` (+ `ToPositionState`), `StockSuggestion`, `SuggestionState` (Task 14).
- `Journal`, `InstrumentResolver`, `EngineFixture` (Task 17).

Produces:
- `StockAdvisor` with `MaxDataAgeSeconds = 1200`, `RunAsync`, `MarkExecutedAsync`, `Ignore`, `AddHoldingAsync`, `StocksLedger` and `event SuggestionCreated`.
- `CsvImport.Parse` returning `CsvImportResult(Rows, Errors)`.
- Suggestion key `$"{symbol}|{side}|{Rome yyyy-MM-dd}"`. The repository's unique key blocks a second suggestion for the same symbol, side and day.

- [ ] **Step 1: Test doubles and fixture additions** — `StockTestDoubles.cs` (usings: `BotMercati.Core.Model`, `BotMercati.Engine.Data`, `BotMercati.Engine.Market`):

```csharp
public sealed class ScriptedStockData : IStockData
{
    readonly Dictionary<string, Quote> _q = new(); readonly Dictionary<string, IReadOnlyList<Candle>> _d = new();
    public void SetQuote(Quote q) => _q[q.Symbol] = q;
    public void SetDaily(string symbol, IReadOnlyList<Candle> daily) => _d[symbol] = daily;
    public Task<Quote?> GetQuoteAsync(string symbol, CancellationToken ct) => Task.FromResult(_q.TryGetValue(symbol, out var q) ? q : null);
    public Task<IReadOnlyList<Candle>> GetDailyAsync(string symbol, DateOnly from, CancellationToken ct) =>
        Task.FromResult(_d.TryGetValue(symbol, out var d) ? d : (IReadOnlyList<Candle>)Array.Empty<Candle>());
}
public sealed class FixedFxRates : IFxRates
{ public Task<decimal> EurPerUnitAsync(string currency, DateOnly date, CancellationToken ct) => Task.FromResult(currency == "EUR" ? 1m : 0.92m); }
public static class StockSamples
{
    public static readonly DateTimeOffset Created = new(2026, 12, 1, 8, 20, 0, TimeSpan.Zero);                      // 09:20 Rome
    public static StockPositionRecord Pos(string symbol, decimal qty, decimal avgEur, bool managed) =>
        new(0, symbol, "EUR", qty, avgEur, avgEur, managed, "manual", new DateOnly(2026, 11, 2), avgEur, 0m, 0, "trend");
    public static StockSuggestion Sugg(string symbol, OrderSide side, decimal qty, decimal limit) =>
        new(0, "test-" + Guid.NewGuid().ToString("N"), Created, symbol, side, qty, limit, null, new DateTimeOffset(2026, 12, 1, 16, 30, 0, TimeSpan.Zero),
            side == OrderSide.Buy ? OrderPurpose.Entry : OrderPurpose.Rebalance, "test", 0m, 2.95m, Created);
}
```

Changes to `EngineFixture`:
- Add the field `public readonly ScriptedStockData StockData = new();`.
- Add `public StockAdvisor Advisor(Func<string, IStrategy>? s = null) => new(StockData, new FixedFxRates(), Hub, Repo, Journal, () => Config, Clock, s);`.
- Add `public void StockQuote(string sym, decimal bid, decimal ask, decimal last) => Hub.UpdateQuote(MarketKind.Stock, sym, new Quote(sym, bid, ask, last, Clock.UtcNow), null);`.
- Append to the constructor: `Config.Stocks.BudgetEur = 10_000m; Config.Stocks.Watchlist = ["ENI.MI"]; StockData.SetDaily("ENI.MI", SyntheticCandles.FromCloses(Enumerable.Repeat(14m, 30), new DateTimeOffset(2026, 10, 31, 0, 0, 0, TimeSpan.Zero)));`.

- [ ] **Step 2: Write the failing tests** — `StockAdvisorTests.cs` (usings: `BotMercati.Core.Model`, `.Strategies`, `.Tax`, `BotMercati.Engine.Data`, `BotMercati.Tests.Core`) and `CsvImportTests.cs` (using `BotMercati.Engine.Bot`):

```csharp
public class StockAdvisorTests
{
    static readonly DateTimeOffset At0910 = new(2026, 12, 1, 8, 10, 0, TimeSpan.Zero);                // Tue 09:10 Rome
    static ScriptedStrategy S(Signal sig) => new((_, _) => sig);

    [Fact] public async Task Buy_AfterFirst15Minutes_LimitStopValidityFee_NoDuplicate()
    {
        using var f = new EngineFixture(At0910);
        f.StockQuote("ENI.MI", 13.98m, 14.00m, 14.00m);
        var adv = f.Advisor(_ => S(new Signal(SignalAction.Buy, "ENI.MI", 0m, 480m, OrderPurpose.Entry, "ingresso trend", 12.50m)));
        Assert.Empty(await adv.RunAsync(default));                                                       // 09:10 < 09:15
        f.Clock.Advance(TimeSpan.FromMinutes(6));
        var s = Assert.Single(await adv.RunAsync(default));
        // limit 14,00 × 1,005; floor(480 / 14,07); broker stop = limit − (14,00 − 12,50); fee 0,19 % of 478,38 < minimum
        Assert.Equal((OrderSide.Buy, 34m, 14.07m, (decimal?)12.57m), (s.Side, s.Quantity, s.LimitPrice, s.BrokerStopPrice));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 16, 30, 0, TimeSpan.Zero), s.ValidUntil);         // 17:30 Rome
        Assert.Equal((2.95m, 0m, SuggestionState.Pending, At0910), (s.FeeEstimateEur, s.TaxEstimateEur, s.State, s.DataAsOf));
        f.Clock.Advance(TimeSpan.FromMinutes(30)); f.StockQuote("ENI.MI", 13.98m, 14.00m, 14.00m);
        Assert.Empty(await adv.RunAsync(default));                                                       // same symbol/side/day
        Assert.Single(f.Repo.Suggestions.List(SuggestionState.Pending)); Assert.Single(f.Repo.Journal.Query(kind: "suggestion"));
    }
    [Fact] public async Task Sell_ManagedPosition_TaxPreviewAmministrato_NothingRecorded()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 100m, 10m, managed: true));
        f.StockQuote("ENI.MI", 12.00m, 12.02m, 12.01m);
        var s = Assert.Single(await f.Advisor(_ => S(new Signal(SignalAction.Sell, "ENI.MI", 1m, 0m, OrderPurpose.StopExit, "trailing stop"))).RunAsync(default));
        Assert.Equal((OrderSide.Sell, 100m, 11.94m, (decimal?)null), (s.Side, s.Quantity, s.LimitPrice, s.BrokerStopPrice));
        Assert.Equal((2.95m, 49.67m), (s.FeeEstimateEur, s.TaxEstimateEur));                             // (1 194 − 1 000 − 2,95) × 26 %
        Assert.Empty(f.Repo.Tax.Realizations(MarketKind.Stock, false));
    }
    [Fact] public async Task MonitoredPosition_ReviewAlertsAtMinus20AndMinus35_OnceEach_NoSuggestions()
    {
        using var f = new EngineFixture(At0910.AddMinutes(20));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 100m, 10m, managed: false));
        var adv = f.Advisor(_ => S(new Signal(SignalAction.Sell, "ENI.MI", 1m, 0m, OrderPurpose.StopExit, "x")));
        foreach (var last in new[] { 8.00m, 7.90m, 6.50m, 6.40m })
        { f.StockQuote("ENI.MI", last, last, last); Assert.Empty(await adv.RunAsync(default)); f.Clock.Advance(TimeSpan.FromMinutes(1)); }
        var alerts = f.Repo.Journal.Query(kind: "alert").Select(a => a.Message).ToList();
        Assert.Equal(2, alerts.Count); Assert.Contains(alerts, m => m.Contains("-20%")); Assert.Contains(alerts, m => m.Contains("-35%"));
    }
    [Fact] public async Task MarkExecuted_BuyWeightedAverage_SellRealization_TwiceRefused_Ignore()
    {
        using var f = new EngineFixture(At0910);
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10m, 10m, managed: true));
        var adv = f.Advisor();
        var buy = f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 10m, 12m));
        Assert.Equal(SuggestionState.Executed, (await adv.MarkExecutedAsync(buy, 12m, 10m, 2m, f.Clock.UtcNow, default)).State);
        var p = Assert.Single(f.Repo.StockPositions.All());
        Assert.Equal((20m, 11.10m), (p.Quantity, p.AverageCostEur));                                    // (100 + 120 + 2) / 20
        await Assert.ThrowsAsync<InvalidOperationException>(() => adv.MarkExecutedAsync(buy, 12m, 10m, 2m, f.Clock.UtcNow, default));
        await adv.MarkExecutedAsync(f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Sell, 5m, 13m)), 13m, 5m, 2.95m, f.Clock.UtcNow, default);
        var r = Assert.Single(f.Repo.Tax.Realizations(MarketKind.Stock, false));
        Assert.Equal((65m, 55.50m, 2.95m, TaxCategory.Financial), (r.ProceedsEur, r.CostEur, r.FeesEur, r.Category));
        Assert.Equal(15m, Assert.Single(f.Repo.StockPositions.All()).Quantity);
        Assert.Equal(SuggestionState.Ignored, adv.Ignore(f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 1m, 12m))).State);
        Assert.Equal(3, f.Repo.Journal.Query(kind: "suggestion").Count);
    }
}
```

```csharp
public class CsvImportTests
{
    [Fact] public void ImportCsv_ItalianFormats()
    {
        var r = CsvImport.Parse("\uFEFFSimbolo;Quantità;Prezzo medio;Data;Commissioni\r\nENI.MI;1.200;13,456;15/03/2025;€ 2,95\r\n\r\nvwce.mi;0,5;€ 1.234,56;2025-04-01;\r\n");
        Assert.Empty(r.Errors); Assert.Equal(2, r.Rows.Count);
        Assert.Equal(("ENI.MI", 1200m, 13.456m, (DateOnly?)new DateOnly(2025, 3, 15), 2.95m), (r.Rows[0].Symbol, r.Rows[0].Quantity, r.Rows[0].AverageCostEur, r.Rows[0].Date, r.Rows[0].FeesEur));
        Assert.Equal(("VWCE.MI", 0.5m, 1234.56m, (DateOnly?)new DateOnly(2025, 4, 1), 0m), (r.Rows[1].Symbol, r.Rows[1].Quantity, r.Rows[1].AverageCostEur, r.Rows[1].Date, r.Rows[1].FeesEur));
        var en = CsvImport.Parse("Symbol,Quantity,Average cost,Date,Fees\nAAPL,10,182.5,2025-01-02,1\nMSFT,3,\"1.234,50\",,0\n");
        Assert.Empty(en.Errors);
        Assert.Equal((10m, 182.5m, 1m), (en.Rows[0].Quantity, en.Rows[0].AverageCostEur, en.Rows[0].FeesEur));
        Assert.Equal((1234.5m, (DateOnly?)null), (en.Rows[1].AverageCostEur, en.Rows[1].Date));
    }
    [Fact] public void ImportCsv_BadRowReported()
    {
        var r = CsvImport.Parse("Simbolo;Quantità;Prezzo medio\nENI.MI;10;13,5\nISP.MI;dieci;3,1\n;5;2\nUCG.MI;5;40,1;99\nSTLAM.MI;7;15\n");
        Assert.Equal(new[] { "ENI.MI", "STLAM.MI" }, r.Rows.Select(x => x.Symbol));
        Assert.Equal(new[] { 3, 4, 5 }, r.Errors.Select(e => e.Row));
        Assert.StartsWith("Riga 3:", r.Errors[0].Message); Assert.Contains("quantità", r.Errors[0].Message);
        Assert.Contains("simbolo", r.Errors[1].Message); Assert.Contains("colonne", r.Errors[2].Message);
        var noHeader = Assert.Single(CsvImport.Parse("Nome;Quantità\nENI;1\n").Errors);
        Assert.Equal(1, noHeader.Row); Assert.Contains("Simbolo", noHeader.Message);
    }
}
```

- [ ] **Step 3: Run to verify failure** — `dotnet test --filter "FullyQualifiedName~StockAdvisorTests|FullyQualifiedName~CsvImportTests"`. Expected: FAIL (CS0246 `StockAdvisor`, `CsvImport`).

- [ ] **Step 4: Implement `CsvImport.Parse`**
- **Lines:** strip a leading `\uFEFF` and split on `\r\n|\n`. Row numbers are 1-based physical lines. Skip blank lines.
- **Header:** the first non-blank line. The separator is `;` if the header contains one, otherwise `,`. Fields use RFC-4180 quotes and are trimmed.
- **Header names** are matched after lower-casing and removing diacritics (FormD): `simbolo|symbol|titolo` → symbol; `quantita|quantity|qty` → quantity; `prezzo medio|prezzo medio di carico|average cost|avg cost` → average cost; `data|date` → date; `commissioni|fees` → fees; If symbol, quantity or average cost is missing, the only result is `(n, "Riga {n}: intestazione mancante: Simbolo, Quantità o Prezzo medio")`.
- **Row errors** are `$"Riga {n}: {problem}"`, and a bad row never stops the rest of the import. Problems: `numero di colonne errato`; `simbolo mancante`; `quantità non valida "{raw}"` (quantity must be > 0); `prezzo medio non valido "{raw}"` (must be ≥ 0); `data non valida "{raw}"`; `commissioni non valide "{raw}"` (fees ≥ 0; empty means 0)
- **Numbers:** `;` files use only `ItalianNumber.TryParseDecimal`. `,` files first try `^[+-]?[0-9]+(\.[0-9]+)?$` with the invariant culture, then `ItalianNumber` (quoted `"1.234,50"`, `€ 12`).
- **Dates** are optional, in `dd/MM/yyyy`, `yyyy-MM-dd`, `dd-MM-yyyy` or `dd.MM.yyyy`. Symbols are upper-cased.

- [ ] **Step 5: Implement `StockAdvisor`**

Default `strategyFor = _ => StrategyFactory.Create(cfg.Stocks.Strategy, lastPacBuy)`, where `lastPacBuy(symbol)` = the newest of `ExecutedAt` (executed) or `CreatedAt` (still pending) over the `Pac` buy suggestions of `symbol`, else `null`, so a PAC neither repeats while its suggestion waits nor before `EveryDays`.

**`RunAsync`**:
1. Expire pending suggestions with `ValidUntil < now`: `UpdateState(id, Pending, Expired)`, then journal `suggestion` `"Ordine suggerito scaduto: {symbol}"`.
2. For each symbol in the watchlist or the stock positions, with `inst = InstrumentResolver.For(symbol)`:
   - **Session:** continue only if the venue is `Continuous` and local time is at least 09:15 for BorsaItaliana or 09:45 for Nyse (open + 15 min).
   - **Quote:** `dp = hub.GetQuote(symbol)`. Skip if it is empty or stale; the hub raises the single alert. Then `fx = EurPerUnitAsync(inst.Currency, today)`.
   - **Review alerts:** for every position, `drop = Last × fx / AverageCostEur − 1`. At `≤ −0.35` journal `alert` `"Revisione obbligatoria: {symbol} a -35% dal prezzo medio ({Last} alle {Rome HH:mm})"`; otherwise at `≤ −0.20` the same with `-20%`. Each level fires once, tracked in kv `stock.review:{id}` (`"20"`/`"35"`).
   - **Strategy view:** a managed position (`ManagedByBot`) updates `HighestPriceSinceEntry` and is passed as `ToPositionState()`; a stop distance of 0 becomes 3 × ATR, as in Task 17. Monitored-only positions are passed as `null`, and any Sell signal for them is dropped.
   - **Candles:** completed daily candles come from `data.GetDailyAsync(symbol, today − 400 days)` (dates before today's local date), fetched at most once per symbol per Rome day and stored with `Candles.Upsert("stocks", symbol, …)` for the HUD sparklines and `/api/estimates`. None → one `alert` `"storico non disponibile per {symbol}"`.
   - **Signal:** `strategy.Evaluate(snapshot, posState, new PortfolioContext(Stocks.BudgetEur, max(0, budget − Σ managed cost), managed EUR values, now))`. Skip None, and skip if a suggestion already exists with key `$"{symbol}|{side}|{Rome date}"`.
   - **Limit:** `rm.MarketableLimitPrice`, rounded to 3 decimals (Borsa Italiana) or 2 (NYSE). Buys round up, sells round down.
   - **Quantity:** buy `floor(BuyAmountEur / (limit × fx))`; sell `floor(qty × SellFraction)`, everything when the fraction is ≥ 1. A result of 0 journals one `decision` per day: `"importo insufficiente per 1 azione di {symbol}"`.
   - **Risk:** `new RiskManager(Risk with { MaxDataAgeSeconds = 1200 }).Check(order with { LimitPrice = limit × fx }, new RiskContext(budget, budget, budget, budget, today's suggestions, managedValueAfter, quote, now, 0, false, false))`. The limit is converted to EUR so the 500 € cap stays in euro. A refusal journals one `decision` per day.
   - **Broker stop:** for buys with a `StopPrice`, `limit − (Last − StopPrice)`, rounded down.
   - **Validity:** `ValidUntil` is today's end of Continuous in UTC: 17:30 Rome, or 16:00 New York, or `HolidayTables.EarlyClose`.
   - **Fee:** `Round(max(StockFeeRate × qty × limit × fx, StockFeeMinEur), 2)`.
   - **Tax estimate:** for sells, `new TaxLedger(Stocks.Regime, StocksLedger().Losses).Record(new Realization(symbol, inst.TaxCategory, today, qty·limit·fx, qty·AverageCostEur, fee)).TaxEur`. This is a preview; nothing is stored. Buys get 0.
   - **Reason:** append `" — attenzione: mancano meno di 30 minuti alla chiusura"` when the close is less than 30 minutes away.
   - **Save:** `Suggestions.Add` with `DataAsOf = quote.Time`. Journal `suggestion` `"Ordine suggerito: {Acquista|Vendi} {qty} {symbol} a limite {limit}"`, then raise `SuggestionCreated`.

**`StocksLedger()`** = `new TaxLedger(Stocks.Regime, the financial-basket OpeningLosses)`, replaying `Tax.Realizations(Stock, false)`. It is rebuilt on every call.

**`MarkExecutedAsync(id, price, qty, fees, at)`**:
- Errors are checked before any write, including the sell check `qty > position` below: unknown id → `KeyNotFoundException`. `price/qty <= 0` or `fees < 0` → `ArgumentException`. `!Suggestions.UpdateState(id, Pending, Executed, price, qty, fees, at)` → `InvalidOperationException("ordine suggerito non in attesa")`.
- `fx` is taken on `LocalDate(venue, at)`.
- Buy: Merge into the symbol's row, or create it with `ManagedByBot = true`, `Source "suggestion"` and `InitialStopDistance = BrokerStopPrice is null ? 0 : price − BrokerStopPrice`. `AverageCostEur = (q·avg + qty·price·fx + fees)/(q + qty)`, so fees raise the cost. `AverageEntryPrice` uses the same formula without fx and fees.
- Sell: `qty > position` → `InvalidOperationException`. Otherwise `Tax.AddRealization(Stock, false, new Realization(symbol, category, LocalDate(venue, at), qty·price·fx, qty·AverageCostEur, fees))`. The quantity drops and the average is unchanged. `TakeProfit` → steps + 1.
- Journal `suggestion` `"Ordine eseguito: …"` and return the updated suggestion.

**`Ignore(id)`** requires `UpdateState(id, Pending, Ignored)` to succeed (otherwise `InvalidOperationException`), then journals `suggestion`.

**`AddHoldingAsync`** requires `quantity > 0`, `unitCostEur ≥ 0` and `fees ≥ 0` (otherwise `ArgumentException`). It merges with the same weighted average, sets `AverageEntryPrice = unitCostEur / fx(date ?? today)` and `Source` to `"manual"` or `"csv"`, and journals `manual`.

- [ ] **Step 6: Run to verify pass** — same filter. Expected: PASS (6 tests).

- [ ] **Step 7: Commit**

```powershell
dotnet test
git add src/BotMercati.Engine/Bot/StockAdvisor.cs src/BotMercati.Engine/Bot/CsvImport.cs src/BotMercati.Engine/Config/AppConfig.cs tests/BotMercati.Tests/Engine
git commit -m "feat(engine): stock advisor with suggested orders, manual execution, review alerts and Italian CSV import"
```

---

### Task 20: Notifications: Telegram (two-way, limited), email, NotificationHub

**Files:**
- Create: `src/BotMercati.Engine/Notify/INotifier.cs` (contract `INotifier` + `ITelegramCommands`), `Notify/TelegramNotifier.cs` (`TelegramNotifier`, `BotCommands`), `Notify/EmailNotifier.cs`, `Notify/NotificationHub.cs`, all under `src/BotMercati.Engine/`
- Create: `tests/BotMercati.Tests/Fixtures/telegram_updates.json`, `tests/BotMercati.Tests/Engine/NotifyTestDoubles.cs`
- Test: `tests/BotMercati.Tests/Engine/TelegramNotifierTests.cs`, `tests/BotMercati.Tests/Engine/NotificationHubTests.cs`

**Interfaces:**
Consumes:
- `Journal`, `BotState`, `CryptoBot.StopAsync/GetEquity`, `EngineFixture` (Task 17).
- `StockAdvisor`, `StockSamples` (Task 19).
- `StockSuggestion`, `Repositories.Suggestions` (Task 14).
- `EmailSettings` (config class), `LogScrubber`, `Fixture` (Task 12).
- `ItalianNumber`, `MarketCalendar.TimeZoneFor`.

Produces:
- `ITelegramCommands` and `BotCommands`.
- `TelegramNotifier` (`SendAsync`, `PollOnceAsync`, `TestAsync`).
- `EmailNotifier` (`SendAsync`, `TestAsync`, static `BuildMessage`).
- `NotificationHub` (`NotifyAsync`, `Enqueue`, `RunAsync`, `FlushAsync`, `AttachJournal`, `NotifySuggestion`, static `SuggestionText` and `RestartText`).

- [ ] **Step 1: Fixture and test doubles** — `Fixtures/telegram_updates.json` and `NotifyTestDoubles.cs` (usings: `System.Net`, `System.Text`, `BotMercati.Engine.Notify`). The handler records request bodies, which B1's `FakeHttpHandler` does not.

```json
{"ok":true,"result":[
 {"update_id":100,"message":{"message_id":1,"chat":{"id":42,"type":"private"},"date":1764579600,"text":"/stato"}},
 {"update_id":101,"message":{"message_id":2,"chat":{"id":999,"type":"private"},"date":1764579601,"text":"/stop"}},
 {"update_id":102,"message":{"message_id":3,"chat":{"id":42,"type":"private"},"date":1764579602,"text":"/stop"}},
 {"update_id":103,"message":{"message_id":4,"chat":{"id":42,"type":"private"},"date":1764579603,"text":"/attiva"}},
 {"update_id":104,"callback_query":{"id":"cb1","from":{"id":42},"message":{"message_id":5,"chat":{"id":42,"type":"private"}},"data":"exec:7"}},
 {"update_id":105,"callback_query":{"id":"cb2","from":{"id":42},"message":{"message_id":6,"chat":{"id":42,"type":"private"}},"data":"ign:8"}}
]}
```

```csharp
public sealed class RecordingHttpHandler : HttpMessageHandler
{
    public List<(HttpMethod Method, string Url, string Body)> Requests { get; } = new();
    public Queue<string> Updates { get; } = new();                      // served to /getUpdates, then an empty result
    public Func<HttpRequestMessage, HttpResponseMessage>? Respond;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        Requests.Add((req.Method, req.RequestUri!.ToString(), req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct)));
        if (Respond is not null) return Respond(req);
        var json = req.RequestUri!.AbsolutePath.EndsWith("/getUpdates") ? (Updates.Count > 0 ? Updates.Dequeue() : "{\"ok\":true,\"result\":[]}") : "{\"ok\":true,\"result\":{}}";
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
public sealed class ListNotifier : INotifier
{
    public List<string> Texts { get; } = new(); public List<IReadOnlyList<(string Label, string Data)>?> Buttons { get; } = new();
    public Task SendAsync(string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct) { Texts.Add(text); Buttons.Add(buttons); return Task.CompletedTask; }
}
public sealed class FakeCommands : ITelegramCommands
{
    public List<string> Calls { get; } = new();
    public Task<string> StatusTextAsync(CancellationToken ct) { Calls.Add("status"); return Task.FromResult("Modalità: SIMULAZIONE"); }
    public Task<string> StopAsync(CancellationToken ct) { Calls.Add("stop"); return Task.FromResult("Bot fermato."); }
    public Task<string> ExecuteSuggestionAsync(long id, CancellationToken ct) { Calls.Add($"exec:{id}"); return Task.FromResult("Segnato come eseguito."); }
    public Task<string> IgnoreSuggestionAsync(long id, CancellationToken ct) { Calls.Add($"ign:{id}"); return Task.FromResult("Ignorato."); }
}
```

- [ ] **Step 2: Write the failing tests** — `TelegramNotifierTests.cs` (usings: `System.Text.Json`, `BotMercati.Core.Model`, `.Strategies`, `BotMercati.Engine.Notify`, `BotMercati.Tests.Core`) and `NotificationHubTests.cs` (usings: `BotMercati.Core.Model`, `.Time`, `BotMercati.Engine.Bot`, `.Notify`):

```csharp
public class TelegramNotifierTests
{
    static (TelegramNotifier T, RecordingHttpHandler H, FakeCommands C) Make()
    { var h = new RecordingHttpHandler(); var c = new FakeCommands(); return (new TelegramNotifier(new HttpClient(h), () => "123456:SEGRETO", () => "42", c), h, c); }

    [Fact] public async Task SendAsync_PostsSendMessageWithInlineKeyboard()
    {
        var (t, h, _) = Make();
        await t.SendAsync("Acquista 34 ENI.MI", [("Eseguito", "exec:7"), ("Ignora", "ign:7")], default);
        var (method, url, body) = Assert.Single(h.Requests);
        Assert.Equal((HttpMethod.Post, "https://api.telegram.org/bot123456:SEGRETO/sendMessage"), (method, url));
        var j = JsonDocument.Parse(body).RootElement; var row = j.GetProperty("reply_markup").GetProperty("inline_keyboard")[0];
        Assert.Equal(("42", "Acquista 34 ENI.MI"), (j.GetProperty("chat_id").GetString(), j.GetProperty("text").GetString()));
        Assert.Equal(("Eseguito", "exec:7", "ign:7"), (row[0].GetProperty("text").GetString(), row[0].GetProperty("callback_data").GetString(), row[1].GetProperty("callback_data").GetString()));
    }
    [Fact] public async Task Poll_OnlyConfiguredChat_LimitedCommands_AdvancesOffset()
    {
        var (t, h, c) = Make();
        h.Updates.Enqueue(Fixture.Text("telegram_updates.json"));
        Assert.Equal(6, await t.PollOnceAsync(default));
        Assert.Equal(new[] { "status", "stop", "exec:7", "ign:8" }, c.Calls);
        var sent = h.Requests.Where(r => r.Url.EndsWith("/sendMessage")).Select(r => JsonDocument.Parse(r.Body).RootElement).ToList();
        Assert.Equal(5, sent.Count);                                                       // nothing goes to chat 999
        Assert.All(sent, s => Assert.Equal("42", s.GetProperty("chat_id").GetString()));
        Assert.Contains(sent, s => s.GetProperty("text").GetString() == "Comando non consentito da Telegram.");
        Assert.Equal(2, h.Requests.Count(r => r.Url.EndsWith("/answerCallbackQuery")));
        Assert.Contains("\"timeout\":25", h.Requests.First(r => r.Url.EndsWith("/getUpdates")).Body);
        await t.PollOnceAsync(default);
        Assert.Contains("\"offset\":106", h.Requests.Last(r => r.Url.EndsWith("/getUpdates")).Body);
    }
    [Fact] public async Task TestAsync_Failure_NeverLeaksToken()
    {
        var (t, h, _) = Make();
        h.Respond = req => throw new HttpRequestException($"Errore di rete verso {req.RequestUri}");
        var (ok, message) = await t.TestAsync(default);
        Assert.False(ok); Assert.DoesNotContain("SEGRETO", message);
    }
    [Fact] public async Task BotCommands_Stop_JournalsTelegramSource()
    {
        using var f = new EngineFixture(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var bot = f.NewBot(_ => new ScriptedStrategy((s, p) => new Signal(SignalAction.None, s.Instrument.Symbol, 0m, 0m, OrderPurpose.Entry, "x")));
        var cmds = new BotCommands(bot, f.Advisor(), f.Repo, f.State, f.Clock);
        Assert.Contains("SIMULAZIONE", await cmds.StatusTextAsync(default));
        await cmds.StopAsync(default);
        Assert.Contains("telegram", Assert.Single(f.Repo.Journal.Query(kind: "stop")).Message); Assert.False(f.State.Running);
    }
}
```

```csharp
public class NotificationHubTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    [Fact] public async Task IdenticalMessage_SuppressedFor10Minutes()
    {
        var clock = new FakeClock(T0); var n = new ListNotifier(); var hub = new NotificationHub([n], clock);
        await hub.NotifyAsync("Dati vecchi per BTC/EUR", null, default); await hub.NotifyAsync("Dati vecchi per BTC/EUR", null, default);
        clock.Advance(TimeSpan.FromMinutes(9.99)); await hub.NotifyAsync("Dati vecchi per BTC/EUR", null, default);
        await hub.NotifyAsync("Altro messaggio", null, default);
        clock.Set(T0.AddMinutes(10)); await hub.NotifyAsync("Dati vecchi per BTC/EUR", null, default);
        Assert.Equal(new[] { "Dati vecchi per BTC/EUR", "Altro messaggio", "Dati vecchi per BTC/EUR" }, n.Texts);
    }
    [Fact] public async Task Forwards_HaltAlertLiveFills_SuggestionsWithButtons_RestartText()
    {
        using var f = new EngineFixture(T0);
        var n = new ListNotifier(); var hub = new NotificationHub([n], f.Clock); var mode = BotMode.Paper;
        hub.AttachJournal(f.Journal, () => mode);
        f.Journal.Write("halt", "limite di perdita giornaliera raggiunto");
        f.Journal.Write("alert", "Dati non aggiornati per BTC/EUR: ultimo dato delle 09:57 (ora italiana).");
        f.Journal.Write("decision", "nessun segnale");
        f.Journal.Write("fill", "Eseguito: Vendita 1 BTC/EUR a 100,00 €");                          // paper: not sent
        mode = BotMode.Live; f.Journal.Write("fill", "Eseguito: Vendita 2 BTC/EUR a 100,00 €");
        hub.NotifySuggestion(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 34m, 14.07m) with { Id = 5, BrokerStopPrice = 12.57m });
        await hub.FlushAsync(default);
        Assert.Equal(4, n.Texts.Count);
        Assert.Equal("Blocco di rischio: limite di perdita giornaliera raggiunto", n.Texts[0]);
        Assert.StartsWith("Dati non aggiornati per BTC/EUR", n.Texts[1]);
        Assert.Equal("REALE: Eseguito: Vendita 2 BTC/EUR a 100,00 €", n.Texts[2]);
        foreach (var s in new[] { "Acquista 34 ENI.MI", "14,07 €", "12,57 €", "Stima, da verificare con un commercialista.", "Dato delle 09:20" }) Assert.Contains(s, n.Texts[3]);
        Assert.Equal(new[] { ("Eseguito", "exec:5"), ("Ignora", "ign:5") }, n.Buttons[3]!);
        Assert.StartsWith("Bot riavviato alle 10:00", NotificationHub.RestartText(T0, previousClean: false));
        Assert.StartsWith("Bot avviato alle 10:00", NotificationHub.RestartText(T0, previousClean: null));
        Assert.Equal("Bot Mercati: Prova", EmailNotifier.BuildMessage("a@x.it", "b@x.it", "Prova\nriga 2", null).Subject);
    }
}
```

- [ ] **Step 3: Run to verify failure** — `dotnet test --filter "FullyQualifiedName~TelegramNotifierTests|FullyQualifiedName~NotificationHubTests"`. Expected: FAIL (CS0246 `TelegramNotifier`, `NotificationHub`, `BotCommands`, `EmailNotifier`).

- [ ] **Step 4: Implement**

**`TelegramNotifier`** POSTs snake_case JSON to `https://api.telegram.org/bot{token}/{method}`.
- `SendAsync`: Does nothing without a token or chat id. Otherwise sends `sendMessage { chat_id, text, reply_markup? = { inline_keyboard = [[{ text, callback_data }…]] } }`, with all buttons on one row.
- `PollOnceAsync`: Not configured → waits 30 s and returns 0. Otherwise sends `getUpdates { offset, timeout = 25, allowed_updates = ["message", "callback_query"] }` under a linked 35 s timeout. Then sets `offset = max(update_id) + 1` (in memory) and returns the number of updates received.
- Updates from any chat other than the configured one are ignored silently. The chat id is `message.chat.id` or `callback_query.message.chat.id`, compared as strings.
- Commands: `/stato` replies with `StatusTextAsync`; `/stop` replies with `StopAsync`. Callback `exec:<id>` calls `ExecuteSuggestionAsync` and `ign:<id>` calls `IgnoreSuggestionAsync`. Each is followed by `answerCallbackQuery { callback_query_id, text = "Ricevuto" }` and a `sendMessage` with the reply. Anything else gets exactly `"Comando non consentito da Telegram."`. A command exception replies `$"Errore: {message}"`. Never add commands for live activation, unhalt or limits.
- Every exception message that is returned, logged or rethrown passes through `LogScrubber.Scrub(text, [token])`.
- `TestAsync` sends `"Test Bot Mercati: notifiche Telegram attive."` and returns `(true, "Messaggio di prova inviato")` or `(false, scrubbed message)`.

**`BotCommands`**:
- `StatusTextAsync` returns these lines: `"Bot Mercati"`; `$"Modalità: {SIMULAZIONE|REALE} · Bot: {attivo|fermo} · Blocco: {no|HaltReason}"`; `$"Crypto: patrimonio {FormatEur(equity)} (oggi {±FormatEur})"`; `$"Ordini azioni in attesa: {n}"`; `$"Aggiornato alle {Rome HH:mm}"`
- `StopAsync` → `crypto.StopAsync("telegram")`, replying `$"STOP eseguito: annullati {n} ordini, stop di emergenza mantenuti."`.
- `ExecuteSuggestionAsync(id)` → `MarkExecutedAsync(id, s.LimitPrice, s.Quantity, s.FeeEstimateEur, now)`, replying `$"Ordine {id} segnato come eseguito al prezzo suggerito: correggi prezzo e commissioni nell'app se diversi."`. If the suggestion is no longer pending, it replies `"Ordine già gestito."`.
- `IgnoreSuggestionAsync` → `stocks.Ignore`.

**`EmailNotifier(Func<EmailSettings>, Func<string?> password)`**:
- Sends only when the settings are `Enabled` and have Host and To.
- Sending uses `new SmtpClient(Host, Port) { EnableSsl = true, Credentials = new NetworkCredential(User, password()) }.SendMailAsync(BuildMessage(User, To, text, buttons), ct)`.
- `BuildMessage`: subject `"Bot Mercati: "` + the first line, at most 60 chars; UTF-8 body. With buttons, append `"\n\nConferma (Eseguito) o ignora l'ordine dall'app Bot Mercati."`.
- `TestAsync` never includes the password in its message.

**`NotificationHub`**:
- `NotifyAsync`: Skips a text that was **sent** less than 10 minutes ago (`clock.UtcNow − last < 10 min`); older entries are pruned. Otherwise calls every notifier. A failing notifier is logged and does not stop the others. These failures are never journaled, to avoid loops.
- `Enqueue` writes to an unbounded `Channel`. `RunAsync` drains it until cancelled; `FlushAsync` drains what is queued now.
- `AttachJournal` forwards only these kinds: `halt` → `"Blocco di rischio: " + message`; `alert` → the message unchanged; `fill` → `"REALE: " + message`, in Live mode only
- `NotifySuggestion(s)` enqueues `SuggestionText(s)` with the buttons `[("Eseguito", $"exec:{s.Id}"), ("Ignora", $"ign:{s.Id}")]`.
- `SuggestionText` builds: `$"{Acquista|Vendi} {qty:0.####} {symbol} a limite {price}, valido fino alle {Rome HH:mm}. Motivo: {Reason}."`; plus `$" Stop consigliato da impostare sul broker: {price}."` when there is a broker stop; plus `$" Tasse stimate: {FormatEur} (Stima, da verificare con un commercialista.) Commissioni stimate: {FormatEur}. Dato delle {DataAsOf Rome HH:mm}."`; Prices use `FormatEur` for EUR instruments, otherwise the same number followed by `" USD"`.
- `RestartText` (Rome time): `null` → `"Bot avviato alle {HH:mm}"`. Otherwise → `"Bot riavviato alle {HH:mm}, causa: {riavvio regolare | arresto imprevisto (crash, blackout o riavvio forzato)}"`.

- [ ] **Step 5: Run to verify pass** — same filter. Expected: PASS (6 tests).

- [ ] **Step 6: Commit**

```powershell
dotnet test
git add src/BotMercati.Engine/Notify tests/BotMercati.Tests/Fixtures/telegram_updates.json tests/BotMercati.Tests/Engine/NotifyTestDoubles.cs tests/BotMercati.Tests/Engine/TelegramNotifierTests.cs tests/BotMercati.Tests/Engine/NotificationHubTests.cs
git commit -m "feat(engine): Telegram two-way notifier with limited commands, email notifier and deduplicating hub"
```

---

### Task 21: HTTP API endpoints + SSE hub + DTOs (integration tests)

**Files:**
- Create: `src/BotMercati.Engine/Api/Dtos.cs`, `Api/SseHub.cs`, `Api/EndpointsBot.cs`, `Api/EndpointsCrypto.cs`, `Api/EndpointsStocks.cs`, `Api/EndpointsSim.cs`, `Api/EndpointsSettings.cs`, `ServiceSetup.cs` (`AddBotMercati`, `MapBotMercatiApi`, `ExchangeProvider`), all under `src/BotMercati.Engine/`
- Modify: `src/BotMercati.Engine/EngineHost.cs`: call `services.AddBotMercati()` **before** `configure?.Invoke(builder)`, and `app.MapBotMercatiApi()` after `MapSecurityEndpoints()`
- Test: `tests/BotMercati.Tests/Engine/ApiTests.cs`

**Interfaces:**
Consumes:
- Part B1: Task 12: `EngineHost`, `ConfigStore.Current/Save/JsonOptions/LoadWarning`, `SecretStore`, `SecretNames`, `PasswordHasher`, `LogScrubber`. Task 13: `SessionToken`, `LanAuth.RevokeAll`, `EngineTestHost`. Task 14: `Repositories`, `Backup.RunNow`. Task 15: `MarketDataHub`, `IStockData`, `IFxRates`. Task 16: `CcxtExchangeAdapter`, `PaperExchangeAdapter`, `ExchangeCredentials`, `ExchangeCatalog`, `FakeExchange`.
- Tasks 17–20.
- Core: `Backtester`, `MarketEstimator`, `TaxSummaryBuilder`, `HolidayTables`.
- Error codes match B1's middleware: `unauthorized` 401, `password_not_set` 409, `wrong_password` 401.

Produces:
- Every route of the HTTP API Contract table except `/api/health` and `/api/login` (Task 13), with the exact shapes.
- `SseHub`, `ExchangeProvider`, and `ServiceSetup.AddBotMercati/MapBotMercatiApi`.
- Singletons registered through factories, so that test overrides of `IClock`, `IStockData`, `IFxRates` and `Func<BotMode, ICryptoExchange>` apply: `Func<AppConfig>` (`() => store.Current`), `BotState`, `Journal`, `Func<BotMode, ICryptoExchange>`, `Reconciler`, `CryptoBot`, `LiveGate`, `StockAdvisor`, `TelegramNotifier`, `EmailNotifier`, `NotificationHub`, `BotCommands`, `SseHub`, `ExchangeProvider`.

> These tests use B1's `EngineTestHost` (TestServer over `EngineHost.Build`, with a temp home per test) in place of `WebApplicationFactory<Program>`. `Program.Main` takes the engine mutex, and the host already isolates `BOTMERCATI_HOME`.

- [ ] **Step 1: Write the failing tests** — `ApiTests.cs` (usings: `System.Net`, `System.Net.Http.Json`, `System.Text`, `System.Text.Json`, `System.Text.Json.Nodes`, `BotMercati.Core.Model`, `.Time`, `BotMercati.Engine.Bot`, `.Data`, `.Exchange`, `.Market`, `BotMercati.Tests.Core`, `Microsoft.Extensions.DependencyInjection`)

```csharp
public class ApiTests
{
    static async Task<EngineTestHost> Start()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero));               // Tue 10:30 Rome
        var ex = new FakeExchange(clock, "kraken", isPaper: true);
        ex.Candles["BTC/EUR"] = SyntheticCandles.Zigzag(400, 100m, 0.015m, -0.01m, new DateTimeOffset(2025, 10, 27, 0, 0, 0, TimeSpan.Zero));
        ex.SetQuote("BTC/EUR", 99.9m, 100.1m, 100m);
        return await EngineTestHost.StartAsync(builder: b =>
        {
            b.Services.AddSingleton<IClock>(clock); b.Services.AddSingleton<Func<BotMode, ICryptoExchange>>(_ => _ => ex);
            b.Services.AddSingleton<IStockData>(new ScriptedStockData()); b.Services.AddSingleton<IFxRates>(new FixedFxRates());
        });
    }
    static Task<HttpResponseMessage> Send(EngineTestHost h, HttpMethod m, string path, object? body = null, bool token = true)
    {
        var r = h.Req(m, path, withToken: token);
        r.Content = body as HttpContent ?? (body is null ? null : JsonContent.Create(body));
        return h.Client.SendAsync(r);
    }
    static async Task<JsonElement> J(Task<HttpResponseMessage> r) => JsonDocument.Parse(await (await r).Content.ReadAsStringAsync()).RootElement;
    static async Task SetPassword(EngineTestHost h) =>
        Assert.Equal(HttpStatusCode.OK, (await Send(h, HttpMethod.Put, "/api/settings/security", new { newPassword = "pass-1234", lanEnabled = false })).StatusCode);

    [Fact] public async Task Auth_RequiredExceptHealth()
    {
        await using var h = await Start();
        Assert.Equal(HttpStatusCode.OK, (await Send(h, HttpMethod.Get, "/api/health", token: false)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(h, HttpMethod.Get, "/api/status", token: false)).StatusCode);
        var s = await J(Send(h, HttpMethod.Get, "/api/status"));
        Assert.Equal(("paper", "continuous"), (s.GetProperty("mode").GetString(), s.GetProperty("markets").GetProperty("borsaItaliana").GetString()));
    }
    [Fact] public async Task PasswordRoute_409UntilPasswordSet_ThenVerified()
    {
        await using var h = await Start();
        var body = JsonNode.Parse((await J(Send(h, HttpMethod.Get, "/api/settings/risk"))).GetRawText())!.AsObject();
        body["maxOrderEur"] = 400; body["password"] = "pass-1234";
        var r = await Send(h, HttpMethod.Put, "/api/settings/risk", body);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal("password_not_set", JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        await SetPassword(h);
        body["password"] = "sbagliata"; Assert.Equal(HttpStatusCode.Unauthorized, (await Send(h, HttpMethod.Put, "/api/settings/risk", body)).StatusCode);
        body["password"] = "pass-1234"; Assert.Equal(HttpStatusCode.OK, (await Send(h, HttpMethod.Put, "/api/settings/risk", body)).StatusCode);
        Assert.Equal(400m, (await J(Send(h, HttpMethod.Get, "/api/settings/risk"))).GetProperty("maxOrderEur").GetDecimal());
    }
    [Fact] public async Task ModeLive_Refused422_WithFailingChecks()
    {
        await using var h = await Start(); await SetPassword(h);
        var r = await Send(h, HttpMethod.Post, "/api/crypto/mode", new { mode = "live", confirm = "ATTIVA", password = "pass-1234" });
        Assert.Equal((HttpStatusCode)422, r.StatusCode);
        var checks = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("checks").EnumerateArray();
        Assert.Contains(checks, c => c.GetProperty("id").GetString() == "paper7d" && !c.GetProperty("ok").GetBoolean());
        Assert.Equal("paper", (await J(Send(h, HttpMethod.Get, "/api/status"))).GetProperty("mode").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Send(h, HttpMethod.Post, "/api/crypto/mode", new { mode = "paper" })).StatusCode);
    }
    [Fact] public async Task Suggestion_ExecutedFlow()
    {
        await using var h = await Start();
        var id = h.App.Services.GetRequiredService<Repositories>().Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 10m, 12m));
        var exec = new { price = 12.0, quantity = 10, feesEur = 2.0 };
        Assert.Equal("executed", (await J(Send(h, HttpMethod.Post, $"/api/stocks/suggestions/{id}/executed", exec))).GetProperty("state").GetString());
        var pos = (await J(Send(h, HttpMethod.Get, "/api/stocks/portfolio"))).EnumerateArray().Single();
        Assert.Equal((10m, 12.2m, true), (pos.GetProperty("quantity").GetDecimal(), pos.GetProperty("averageCostEur").GetDecimal(), pos.GetProperty("managedByBot").GetBoolean()));
        Assert.Equal(HttpStatusCode.Conflict, (await Send(h, HttpMethod.Post, $"/api/stocks/suggestions/{id}/executed", exec)).StatusCode);
        Assert.Single((await J(Send(h, HttpMethod.Get, "/api/stocks/suggestions?state=executed"))).EnumerateArray());
    }
    [Fact] public async Task CsvImport_ReportsImportedAndErrors()
    {
        await using var h = await Start();
        var csv = new StringContent("Simbolo;Quantità;Prezzo medio\nENI.MI;10;13,5\nISP.MI;dieci;3,1\nSTLAM.MI;7;15\n", Encoding.UTF8, "text/csv");
        var j = await J(Send(h, HttpMethod.Post, "/api/stocks/portfolio/import", csv));
        Assert.Equal((2, 3), (j.GetProperty("imported").GetInt32(), j.GetProperty("errors")[0].GetProperty("row").GetInt32()));
        var rows = (await J(Send(h, HttpMethod.Get, "/api/stocks/portfolio"))).EnumerateArray().ToList();
        Assert.Equal(2, rows.Count); Assert.All(rows, p => Assert.False(p.GetProperty("managedByBot").GetBoolean()));
    }
    [Fact] public async Task Backtest_ReturnsResult_AndSatisfiesGateBacktestCheck()
    {
        await using var h = await Start();
        var r = await Send(h, HttpMethod.Post, "/api/sim/backtest", new { symbols = new[] { "BTC/EUR" }, from = "2025-10-27", to = "2026-11-30",
            strategy = new { kind = "trend", trend = (object?)null }, initialCapitalEur = 10_000, feeRate = 0.0025, slippageRate = 0.001,   // what the UI sends for an untouched preset
            applyTaxes = true, regime = "dichiarativo", inSampleFraction = 1.0 });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
        Assert.True(j.GetProperty("id").GetInt64() > 0); Assert.True(j.GetProperty("equity").GetArrayLength() > 0); Assert.True(j.GetProperty("stats").TryGetProperty("cagr", out _));
        Assert.Single((await J(Send(h, HttpMethod.Get, "/api/sim/backtests"))).EnumerateArray());
        var checks = (await J(Send(h, HttpMethod.Get, "/api/crypto/live-eligibility"))).GetProperty("checks").EnumerateArray();
        Assert.True(checks.Single(c => c.GetProperty("id").GetString() == "backtest").GetProperty("ok").GetBoolean());   // same ParamsHash as the default crypto strategy
    }
    [Fact] public async Task Secrets_NeverAppearInAnyGetResponse()
    {
        await using var h = await Start(); await SetPassword(h);
        string[] secrets = ["KEY-ABCDEFGH-7890", "SECRET-zz-0042-XYZ", "PASS-qq-77", "999:TGSECRET-abc", "SMTP-PW-31"];
        Assert.True((await Send(h, HttpMethod.Put, "/api/crypto/connection", new { exchangeId = "kraken", apiKey = secrets[0], secret = secrets[1], passphrase = secrets[2], noWithdrawAck = true, password = "pass-1234" })).IsSuccessStatusCode);
        Assert.True((await Send(h, HttpMethod.Put, "/api/notify", new { telegram = new { enabled = true, chatId = "42" }, email = new { enabled = false, host = "smtp.example.org", port = 587, user = "u", to = "t@example.org" },
            telegramToken = secrets[3], smtpPassword = secrets[4], password = "pass-1234" })).IsSuccessStatusCode);
        await Send(h, HttpMethod.Post, "/api/crypto/connection/test");
        string[] routes = ["/api/status", "/api/hud", "/api/crypto/exchanges", "/api/crypto/connection", "/api/crypto/balances", "/api/crypto/settings", "/api/crypto/orders?state=open",
            "/api/crypto/positions", "/api/crypto/live-eligibility", "/api/stocks/settings", "/api/stocks/portfolio", "/api/stocks/suggestions?state=pending", "/api/stocks/calendar",
            "/api/notify", "/api/sim/backtests", "/api/journal", "/api/journal.csv", "/api/tax/summary?year=2026", "/api/settings/risk", "/api/settings/tax", "/api/settings/security"];
        foreach (var route in routes)
        {
            var r = await Send(h, HttpMethod.Get, route); Assert.True(r.IsSuccessStatusCode, route);
            var text = await r.Content.ReadAsStringAsync();
            foreach (var s in secrets) Assert.DoesNotContain(s, text);
        }
        var c = await J(Send(h, HttpMethod.Get, "/api/crypto/connection"));
        Assert.Equal(("7890", true, true), (c.GetProperty("apiKeyLast4").GetString(), c.GetProperty("secretSet").GetBoolean(), c.GetProperty("passphraseSet").GetBoolean()));
        Assert.True((await J(Send(h, HttpMethod.Get, "/api/notify"))).GetProperty("telegram").GetProperty("tokenSet").GetBoolean());
    }
}
```

- [ ] **Step 2: Run to verify failure** — `dotnet test --filter "FullyQualifiedName~ApiTests"`. Expected: FAIL. The tests compile because they only use Task 12–20 types, but every route other than `/api/health` and `/api/login` returns 404.

- [ ] **Step 3: Implement plumbing**
- **JSON:** `ConfigureHttpJsonOptions` copies `ConfigStore.JsonOptions` (web defaults, camelCase string enums) without indentation and adds `NanAsNullDoubleConverter`, which writes NaN and ±∞ from `Estimate` as `null`. Also register `CodePagesEncodingProvider.Instance`.
- **`Dtos.cs`:** one record per JSON shape of the contract table, with the same property names: Status and HUD: `ErrorDto`, `StatusDto`/`MarketsDto`, `HudDto` (+ `PortfolioDto`, `QuoteDto`, `FearGreedDto`, `AlertDto`, `TaxYearDto`). Crypto: `ConnectionDto`/`ConnectionRequest`/`ConnectionTestDto`, `BalancesDto`, `CryptoSettingsDto`, `OrderDto`, `PositionDto`, `EligibilityDto`, `ModeRequest`. Stocks: `StockSettingsDto`, `StockPositionDto`, `AddHoldingRequest`, `PatchHoldingRequest`, `ImportResultDto`, `SuggestionDto`, `ExecutedRequest`, `CalendarDto`. Other: `NotifyDto`/`NotifyRequest`/`NotifyTestDto`, `BacktestRequest`, `BacktestDto` (`BacktestResult` + `Id`), `BacktestListItem`, `JournalDto`, `TaxSettingsDto`, `SecurityDto`/`SecurityRequest`, `AutostartDto`, `PasswordBody`. Requests for 🔒 routes carry `string? Password`.
- **Password check** `RequirePassword(cfg, password)`: No hash set → 409 `{ error: "password_not_set", message: "Imposta prima la password dell'app in Impostazioni." }`. Mismatch → 401 `{ error: "wrong_password", message: "Password errata." }`. `PUT settings/risk` reads a `JsonObject`, removes `password`, and deserializes the rest as `RiskLimits`.
- **Config writes:** each runs under `lock (store)`: mutate `store.Current`, call `store.Save`, then journal `config`. Secret values are never journaled.
- **`SseHub`:** Each client gets a bounded `Channel<string>(100, DropOldest)`, registered **before** the headers are flushed. The response is `text/event-stream` with `Cache-Control: no-cache`. Each frame is `event: {evt}\ndata: {json}\n\n`, with a `: ping` comment every 15 s. Clients are removed on `RequestAborted`.
- **Event wiring:** `Journal.Written` → `journal`. Kinds `order`/`fill` also publish `order` (the `OrderDto` for `data.clientOrderId`); kind `alert` also publishes `alert`. `SuggestionCreated` → `suggestion` and `NotificationHub.NotifySuggestion`. Call `NotificationHub.AttachJournal(journal, () => state.Mode)` and `Journal.AttachMarketAlerts(hub)`. Endpoints that change state → `status`.
- **`ExchangeProvider(Func<AppConfig>, SecretStore, Repositories, IClock)`:** Caches `CcxtExchangeAdapter(cfg.Crypto.ExchangeId, credentials from SecretNames.Exchange*, repo.Orders, clock)` and `PaperExchangeAdapter(PublicFor(id), repo.Kv, clock, cfg.Paper.InitialEur)`. `PublicFor(exchangeId)` caches one keyless `CcxtExchangeAdapter(exchangeId, null, null, clock)` per id (public data only: paper quotes, backtest history from another exchange). `Reset()` drops the keyed and paper adapters; `ResetPaper(eur)` resets the paper adapter. Register `Func<BotMode, ICryptoExchange>` as `provider.For`.

- [ ] **Step 4: Implement the endpoints.** Every error carries an Italian `message`. A missing id → 404 `not_found`; validation failures → 422 `invalid_request`.

**`EndpointsBot.cs`:**
- `GET status`: `markets` from `MarketCalendar.GetPhase` for the 3 venues, `lastDataAt` = the newest hub quote time, `version` = `EngineHost.Version`.
- `POST bot/start` → `Start("ui")`; `bot/stop` → `StopAsync("ui")`; `bot/unhalt` 🔒 → `Unhalt("ui")`; `bot/remove-emergency-stops` 🔒 → `{ cancelled }`.
- `GET hud`: totals come from `GetEquity()`, the stock positions and the hub. Each `quotes[]` item (watchlists and positions of both markets) also carries `spark` (Part C contract addition): the closes of the last 30 completed daily candles, oldest first, from `Candles.Get(source, symbol, today − 45 days)` with `source` = `cfg.Crypto.ExchangeId` for crypto and `"stocks"` for stocks (filled by Tasks 17 and 19), `[]` when none; `changePct24h` = `last / previous completed daily close − 1` (a fraction, `null` without a candle). Alerts: pending suggestions → warn `"{n} ordini azioni da confermare"` with link `#/azioni`; halted → danger; stale hub quotes → warn; `ExpiringAtEndOf(year)` → warn `"minusvalenze {year} scadono il 31/12"`; from 1 December, info `"Fine anno: ultimo giorno per vendere con regolamento nel {year}: Milano {dd/MM}, NYSE {dd/MM}, crypto 31/12 (ora UTC dell'exchange)"` from `MarketCalendar.LastTradeDateSettlingInYear` (spec 10), link `#/impostazioni`; no stop-limit support → warn; config or secrets `LoadWarning` → danger
- `GET stream` → `SseHub.HandleAsync`.

**`EndpointsCrypto.cs`:**
- `GET exchanges` → `ExchangeCatalog.All`.
- `GET connection` → `SecretStore.Last4/IsSet` for `SecretNames.ExchangeApiKey/ExchangeSecret/ExchangePassphrase`, plus capabilities from kv `crypto.capabilities`.
- `PUT connection` 🔒: Unknown exchange, empty key or empty secret → 422. Store the secrets, set `NoWithdrawAck`, reset `LastTestOk`/`LastTestAt`, call `provider.Reset()`, and journal `"Chiavi API aggiornate per {exchangeId}"`.
- `POST connection/test` uses `exchangeFor(Live)`: Returns skew, capabilities and the top 5 non-zero balances. Success sets `LastTestOk = true` and `LastTestAt = now`. Failure returns `ok: false` with `LogScrubber.Scrub(message, secrets.CurrentValues())`. Missing keys → `"Chiavi API non impostate"`.
- `GET balances`: `eurValue` comes from `GetQuoteAsync($"{asset}/EUR")`, null on error.
- `GET/PUT settings` 🔒: The watchlist must be `*/EUR` unless `AllowNonEurPairs`; otherwise 422 `"solo coppie in EUR"`. The strategy must pass `StrategyFactory.Create`. Each assigned holding is saved in config and as a live `PositionState(asset + "/EUR", qty, cost, cost, 0, 0, strategy.Id, true)`. A unit cost of 0 adds `warnings: ["Costo zero = tasse sull'intero incasso"]`.
- `GET orders?state=open|closed` → `Orders.GetOpen/GetClosed(isPaper)`.
- `GET positions`: `stopPrice` = `ExitRules.StopPrice` (trend positions only); `emergencyStopPrice` = the open emergency stop's `StopPrice`, otherwise `ExitRules.EmergencyStopPrice`.
- `GET live-eligibility` → `gate.Evaluate()`.
- `POST mode`: `"paper"`: when live, `StopAsync("mode")` first, then `gate.SwitchToPaper("ui")`. `"live"`: `gate.Activate`. `confirm_required` → 400, `wrong_password` → 401, `live_not_allowed` → 422 `{ error, message: "Requisiti per la modalità REALE non soddisfatti", checks }`.

**`EndpointsStocks.cs`:**
- `GET/PUT settings` 🔒: `regime` maps to `Stocks.Regime`.
- `GET portfolio`: `last`/`asOf`/`stale` from `hub.GetQuote`, EUR values via `IFxRates`.
- `POST portfolio` → `AddHoldingAsync(managedByBot: false)`.
- `PATCH portfolio/{id}` → set the flag and journal `manual`.
- `POST portfolio/import`: Read the body as UTF-8. If it contains U+FFFD, decode it as Windows-1252 instead. `CsvImport.Parse`, then `AddHoldingAsync` per row; exceptions become row errors. Journal `manual` `"Importati {n} titoli da CSV"` and return `{ imported, errors }`.
- `GET suggestions?state` → `Suggestions.List(state)`.
- `POST …/executed` → `MarkExecutedAsync(…, executedAt ?? now)`. `KeyNotFoundException` → 404, `InvalidOperationException` → 409 `not_pending`, `ArgumentException` → 422. `…/ignore` maps errors the same way.
- `GET calendar`: `phase`, `nextOpen`, `HolidayTables.Holidays` for this year and next, and `LastTradeDateSettlingInYear`.

**`EndpointsSim.cs`:**
- `POST backtest`: Validate 1–10 symbols, `from < to` and capital > 0. Candles come from `Candles.Get`. Gaps are filled from `exchangeFor(Paper).GetDailyCandlesAsync` for crypto (source = `ExchangeId`) or from `IStockData.GetDailyAsync` for stocks (source `"stocks"`), then saved with `Candles.Upsert`. Spec 18.5–18.6: when the connected exchange's crypto history still starts more than 7 days after `from` (e.g. Kraken's 720-candle limit), fetch the missing span from `provider.PublicFor("coinbase").GetDailyCandlesAsync` (public data, no account; source `"coinbase"`), use it only before the exchange's first candle, and append the warning `"Storico prima del {dd/MM/yyyy} preso dalle candele pubbliche di Coinbase."` to the result. No data → 422 `no_data`. Run `Backtester.Run(new BacktestConfig(...))` with `InstrumentResolver.For` and `cfg.Risk`, inside `Task.Run`. Save `Backtests.Add(new BacktestRecord(0, now, symbols, kind, StrategyFactory.Create(req.Strategy).ParamsHash, cagr, maxDd, JSON))` and return a `BacktestDto`.
- `GET backtests` and `backtests/{id}`.
- `POST paper/reset` 🔒 (requires `initialEur > 0`): In paper mode, `StopAsync("reset")`. Then `provider.ResetPaper(initialEur)`, `Positions.DeleteAll(true)`, and cancel the open paper orders in the DB. Set kv `paper.reset_at = now`, delete kv `paper.fingerprint`, set `Paper.InitialEur`, journal `config`, and return the status.
- `GET estimates?symbols=` → `MarketEstimator.Estimate(InstrumentResolver.For(symbol), candles)` per symbol, with the last 400 days of candles from the same cache and gap filling as the backtest (a symbol without candles is left out, and the UI lists it as `Dati insufficienti`), plus `MarketEstimator.Crypto(today, FearGreed.AsOf is null ? null : FearGreed.Value, hub.FearGreedLabel, null)`. The funding rate is not fetched in this version: `null` → the UI shows `—` (spec 8/12 "se disponibile").

**`EndpointsSettings.cs`:**
- `GET/PUT notify`: sending `telegramToken` or `smtpPassword` makes the PUT 🔒. `null` leaves a secret unchanged and `""` removes it (`SecretNames.TelegramToken/SmtpPassword`).
- `POST notify/test` → both `TestAsync` calls. A disabled channel → `{ ok: false, message: "Non configurato" }`.
- `GET journal` (default limit 200).
- `GET journal.csv`: UTF-8 BOM, `;` separator, header `Data;Tipo;Mercato;Simbolo;Messaggio;Dati`, Rome time as `dd/MM/yyyy HH:mm:ss`. Quote any field that contains `;`, `"` or a newline.
- `GET tax/summary` → `TaxSummaryBuilder.Build(year, [reconciler.LedgerFor(false), stocks.StocksLedger()], stockValueEur, cryptoLiveValueEur)` plus `notes`: `"Stima, da verificare con un commercialista."`; `"USDT: trattamento fiscale incerto, considerato tassabile."`; `"Alcuni broker contano la data di regolamento (T+2 / T+1), non quella di esecuzione."`
- `GET/PUT settings/risk` 🔒. A PUT also sets `hub.CryptoMaxAgeSeconds = MaxDataAgeSeconds`, so the new data-age limit applies without a restart.
- `GET/PUT settings/tax` 🔒: `stocksRegime` maps to `Stocks.Regime`. Opening losses are validated by constructing a `TaxLedger`; an error → 422.
- `GET/PUT settings/security`: A new password shorter than 8 characters → 422 `password_too_short`. Changing an existing password needs `currentPassword` (401 when wrong) and then calls `LanAuth.RevokeAll()`. `lanEnabled` without a password → 409. A LAN change returns `"Riavvia il motore per applicare"`.
- `GET settings/autostart`: `schtasks /Query /TN "BotMercati Engine" /FO LIST /V` with a 5 s timeout; a failure → `taskRegistered: false`. `desktopAtLogon` checks the HKCU `…\CurrentVersion\Run` value `BotMercati`.
- `POST settings/backup` → `{ file = Path.GetFileName(backup.RunNow()) }`.

- [ ] **Step 5: Run to verify pass** — `dotnet test --filter "FullyQualifiedName~ApiTests"`. Expected: PASS (7 tests). Then run the full `dotnet test`: everything green, including B1's `SecurityMiddlewareTests`.

- [ ] **Step 6: Commit**

```powershell
dotnet test
git add src/BotMercati.Engine/Api src/BotMercati.Engine/ServiceSetup.cs src/BotMercati.Engine/EngineHost.cs tests/BotMercati.Tests/Engine/ApiTests.cs
git commit -m "feat(engine): HTTP API, SSE hub and DTOs with password guard and secret-free responses"
```

---

### Task 22: BotRunner hosted service, restart handling, SelfTest

**Files:**
- Create: `src/BotMercati.Engine/Bot/BotRunner.cs` (`BotRunnerDeps`, `BotRunner`, `MarketRefresher`), `src/BotMercati.Engine/SelfTest.cs`
- Modify: `src/BotMercati.Engine/Program.cs`: The `--selftest` branch runs `SelfTest` without the mutex. The normal path calls `EngineHost.Build(options, b => { b.Services.AddHostedService<BotRunner>(); b.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(15)); })`, so `EngineTestHost` never starts the loops.
- Modify: `src/BotMercati.Engine/ServiceSetup.cs`: register `MarketRefresher` and `BotRunnerDeps`
- Test: `tests/BotMercati.Tests/Engine/BotRunnerTests.cs`, `tests/BotMercati.Tests/Engine/SelfTestTests.cs`

**Interfaces:**
Consumes:
- Tasks 17–21: `Reconciler`, `CryptoBot`, `Journal`, `BotState`, `EngineFixture`, `LiveGate.RecordPaperActivity`, `StockAdvisor.RunAsync`, `NotificationHub`, `TelegramNotifier.PollOnceAsync`, `ListNotifier`, `SseHub`.
- Part B1: Task 14: `Backup.RunIfDue`, `Db`. Task 15: `MarketDataHub.UpdateQuote/UpdateFearGreed/EvaluateStaleness/QuoteChanged`, `FearGreedReading`, `EcbFx.RefreshAsync`. Task 12: `EnginePaths`, `ConfigStore`, `SecretStore.LoadWarning`. Test helpers: `FakeHttpHandler`, `TempDir`.

Produces:
- `BotRunnerDeps`.
- `BotRunner` (`StartupAsync`, `MarkCleanShutdown`, `RunGuardedAsync`, `BuildDailySummary`, static `NextDelay` and `IsDailyDue`).
- `MarketRefresher.RefreshAsync`.
- `SelfTest.RunAsync`, returning 0 or 1.

- [ ] **Step 1: Write the failing tests** — `BotRunnerTests.cs` (usings: `BotMercati.Core.Model`, `.Strategies`, `BotMercati.Engine.Bot`, `.Market`, `.Notify`, `BotMercati.Tests.Core`, `Microsoft.Extensions.Logging.Abstractions`) and `SelfTestTests.cs` (usings: `System.Net`, `System.Net.Sockets`, `BotMercati.Core.Time`, `BotMercati.Engine`, `Microsoft.Data.Sqlite`):

```csharp
public class BotRunnerTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);                       // 10:00 Rome
    static (BotRunner Runner, ListNotifier Sent, NotificationHub Hub) Build(EngineFixture f)
    {
        var bot = f.NewBot(_ => new ScriptedStrategy((s, p) => new Signal(SignalAction.None, s.Instrument.Symbol, 0m, 0m, OrderPurpose.Entry, "x")));
        var sent = new ListNotifier(); var hub = new NotificationHub([sent], f.Clock);
        var deps = new BotRunnerDeps(f.Repo, f.Journal, f.State, f.Reconciler!, bot, f.Advisor(), new LiveGate(f.Repo, f.Journal, f.State, () => f.Config, f.Clock),
            hub, f.Clock, _ => Task.CompletedTask, _ => Task.CompletedTask, () => null, (_, _) => { }, () => new { }, []);
        return (new BotRunner(deps, NullLogger<BotRunner>.Instance), sent, hub);
    }
    [Fact] public async Task Startup_AfterUncleanShutdown_ReconcilesJournalsAndNotifies()
    {
        using var f = new EngineFixture(T0);
        f.Repo.Kv.Set("clean_shutdown", "0");                                                            // previous run crashed
        var (runner, sent, hub) = Build(f);
        await runner.StartupAsync(default);
        Assert.True(f.Reconciler!.Reconciled);
        var e = Assert.Single(f.Repo.Journal.Query(kind: "restart"));
        Assert.Contains("arresto imprevisto", e.Message); Assert.Contains("\"previousClean\":false", e.DataJson);
        Assert.Equal("0", f.Repo.Kv.Get("clean_shutdown"));
        await hub.FlushAsync(default);
        Assert.StartsWith("Bot riavviato alle 10:00", Assert.Single(sent.Texts));
        Assert.Contains("Riepilogo del giorno 01/12/2026", runner.BuildDailySummary());
    }
    [Fact] public async Task CleanShutdown_ReportedAtNextStartup()
    {
        using var f = new EngineFixture(T0);
        var (r1, _, _) = Build(f); await r1.StartupAsync(default); r1.MarkCleanShutdown();
        Assert.Equal("1", f.Repo.Kv.Get("clean_shutdown"));
        var (r2, _, _) = Build(f); await r2.StartupAsync(default);
        Assert.Contains("\"previousClean\":true", f.Repo.Journal.Query(kind: "restart")[0].DataJson);   // newest first
    }
    [Fact] public async Task FailingCycle_OneAlertPerStreak_LoopContinues()
    {
        using var f = new EngineFixture(T0); var (runner, _, _) = Build(f);
        Task Boom(CancellationToken _) => throw new HttpRequestException("timeout");
        for (var i = 0; i < 3; i++) Assert.False(await runner.RunGuardedAsync("crypto", Boom, default));
        Assert.True(await runner.RunGuardedAsync("crypto", _ => Task.CompletedTask, default));
        Assert.False(await runner.RunGuardedAsync("crypto", Boom, default));
        var alerts = f.Repo.Journal.Query(kind: "alert");
        Assert.Equal(2, alerts.Count); Assert.All(alerts, a => Assert.Contains("Errore nel ciclo crypto: timeout", a.Message));
        Assert.Equal(TimeSpan.FromSeconds(20), BotRunner.NextDelay(TimeSpan.FromSeconds(20), 0));
        Assert.Equal(TimeSpan.FromSeconds(80), BotRunner.NextDelay(TimeSpan.FromSeconds(20), 2));
        Assert.Equal(TimeSpan.FromMinutes(5), BotRunner.NextDelay(TimeSpan.FromSeconds(20), 10));
    }
    [Fact] public void DailyJobs_DueOncePerRomeDay()
    {
        var at = new TimeOnly(21, 0);
        Assert.False(BotRunner.IsDailyDue(new DateTimeOffset(2026, 12, 1, 19, 59, 0, TimeSpan.Zero), at, null));          // 20:59 Rome (CET)
        Assert.True(BotRunner.IsDailyDue(new DateTimeOffset(2026, 12, 1, 20, 0, 0, TimeSpan.Zero), at, null));
        Assert.False(BotRunner.IsDailyDue(new DateTimeOffset(2026, 12, 1, 22, 0, 0, TimeSpan.Zero), at, "2026-12-01"));
        Assert.True(BotRunner.IsDailyDue(new DateTimeOffset(2026, 7, 1, 19, 0, 0, TimeSpan.Zero), at, "2026-06-30"));    // 21:00 CEST
    }
    [Fact] public async Task MarketRefresher_FeedsHub_StocksOnlyInSessionEvery60s_FearGreedHourly()
    {
        using var f = new EngineFixture(T0);                                                             // Tue 10:00 Rome: Milan open
        f.Quote("BTC/EUR", 100m); f.StockData.SetQuote(new Quote("ENI.MI", 14m, 14.02m, 14.01m, T0));
        var fng = 0;
        var r = new MarketRefresher(_ => f.Ex, f.State, f.StockData, _ => { fng++; return Task.FromResult<FearGreedReading?>(new FearGreedReading(30, "Paura", T0)); },
            _ => Task.FromResult(true), f.Hub, () => f.Config, f.Clock);
        await r.RefreshAsync(default); f.Clock.Advance(TimeSpan.FromSeconds(20)); await r.RefreshAsync(default);
        Assert.Equal(100m, f.Hub.GetQuote("BTC/EUR").Value!.Last); Assert.Equal(14.01m, f.Hub.GetQuote("ENI.MI").Value!.Last);
        Assert.Equal(1, fng); Assert.Equal(30, f.Hub.FearGreed.Value);
        f.Clock.Set(new DateTimeOffset(2026, 12, 1, 20, 0, 0, TimeSpan.Zero)); f.StockData.SetQuote(new Quote("ENI.MI", 1m, 1m, 1m, f.Clock.UtcNow));
        await r.RefreshAsync(default);                                                                   // 21:00 Rome: Milan closed → no stock fetch
        Assert.Equal(14.01m, f.Hub.GetQuote("ENI.MI").Value!.Last); Assert.Equal(2, fng);
    }
}
```

```csharp
public class SelfTestTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    public void Dispose() { SqliteConnection.ClearAllPools(); _dir.Dispose(); }
    async Task<(int Code, string Report)> Run(Func<HttpRequestMessage, HttpStatusCode> status, long skewMs = 120, int? port = null)
    {
        if (port is null) { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); }
        var sw = new StringWriter();
        var code = await new SelfTest(new EnginePaths(_dir.Path), new FakeHttpHandler(r => FakeHttpHandler.Text("{\"ok\":true}", status(r))),
            _ => Task.FromResult(_clock.UtcNow.ToUnixTimeMilliseconds() + skewMs), _clock, port.Value).RunAsync(sw, default);
        return (code, sw.ToString());
    }
    [Fact] public async Task AllGood_ExitCode0_UnreachableSourceOnlyWarns()
    {
        var (code, report) = await Run(_ => HttpStatusCode.OK);
        Assert.Equal(0, code);
        foreach (var s in new[] { "[OK] Configurazione", "[OK] Cifratura DPAPI", "[OK] Database", "[OK] Porta", "[OK] api.bitvavo.com", "[OK] api.alternative.me", "[OK] Ora dell'exchange", "Autotest superato." })
            Assert.Contains(s, report);
        (code, report) = await Run(r => r.RequestUri!.Host == "query1.finance.yahoo.com" ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK);
        Assert.Equal(0, code); Assert.Contains("[ATTENZIONE] query1.finance.yahoo.com", report);
    }
    [Fact] public async Task ClockSkewOver5s_ExitCode1()
    {
        var (code, report) = await Run(_ => HttpStatusCode.OK, skewMs: 6000);
        Assert.Equal(1, code); Assert.Contains("[ERRORE] Orologio sfasato di 6000 ms", report); Assert.Contains("Autotest fallito", report);
    }
    [Fact] public async Task BusyPort_EngineRunningIsOk_OtherProgramIsError()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var port = ((IPEndPoint)l.LocalEndpoint).Port;
        try
        {
            Assert.Contains("[OK] Motore già in esecuzione", (await Run(_ => HttpStatusCode.OK, port: port)).Report);
            var (code, report) = await Run(r => r.RequestUri!.Host == "127.0.0.1" ? HttpStatusCode.NotFound : HttpStatusCode.OK, port: port);
            Assert.Equal(1, code); Assert.Contains($"[ERRORE] Porta {port} occupata", report);
        }
        finally { l.Stop(); }
    }
}
```

- [ ] **Step 2: Run to verify failure** — `dotnet test --filter "FullyQualifiedName~BotRunnerTests|FullyQualifiedName~SelfTestTests"`. Expected: FAIL (CS0246 `BotRunner`, `BotRunnerDeps`, `MarketRefresher`, `SelfTest`).

- [ ] **Step 3: Implement `MarketRefresher` and `BotRunner`**

**`MarketRefresher.RefreshAsync`** runs every 20 s. Each source is in its own try/catch, so one failure never stops the others:
- Crypto watchlist: `exchangeFor(state.Mode).GetQuoteAsync` → `hub.UpdateQuote(Crypto, …)`. In paper mode this call is also what fills paper orders.
- Stock watchlist and positions whose venue phase is not `Closed`: `IStockData.GetQuoteAsync` → `UpdateQuote(Stock, …)`, at most every 60 s per symbol.
- Fear & Greed hourly → `UpdateFearGreed`.
- `ecbRefresh` once per Rome day, after 16:30.
- Finally `hub.EvaluateStaleness()`.

**`StartupAsync`**:
1. Read `prev = Kv.Get("clean_shutdown")`, then `Kv.Set("clean_shutdown", "0")`.
2. Journal `restart` with data `{ previousClean = prev is null ? null : prev == "1" }`. The message is `"Primo avvio del motore"`, `"Motore avviato (arresto precedente regolare)"` or `"Motore avviato dopo un arresto imprevisto"`.
3. Journal each `StartupWarnings` entry (config/secret `LoadWarning`) as an `alert`.
4. Run `ReconcileAsync` in try/catch. On failure, journal `alert` `"Riconciliazione non riuscita: {msg}. Nessun nuovo ordine finché non riesce."`. CryptoBot retries on every cycle and places nothing until reconciled.
5. `Notify.Enqueue(NotificationHub.RestartText(now, prevClean))`, then `Publish("status", Status())`.

**`ExecuteAsync(ct)`** runs `StartupAsync`, then `Task.WhenAll(Notify.RunAsync(ct), loops…)`:

| Loop | Every | Body |
|---|---|---|
| `quotes` | 20 s | `RefreshMarketData`, then publish `status` |
| `crypto` | 60 s | `Crypto.RunCycleAsync` (daily decisions on the first cycle after the candle closes; exits every cycle), then `Gate.RecordPaperActivity()` |
| `stocks` | 60 s | `Stocks.RunAsync` when BorsaItaliana or NYSE is `Continuous` |
| `daily` | 30 s | Backup: after 03:30 Rome, `BackupIfDue()` and journal `config` with the file name. Summary: `IsDailyDue(now, 21:00, kv job.summary.last)` → `Notify.Enqueue(BuildDailySummary())` and store the Rome date in the kv. |
| `telegram` | 1 s | `PollTelegram` (25 s long poll) |

Each loop body: `failures = await RunGuardedAsync(name, body, ct) ? 0 : failures + 1; await Task.Delay(NextDelay(interval, failures), ct)`, until cancelled.

Other members:
- `RunGuardedAsync` returns false on any exception other than cancellation, and logs it. It journals one `alert` per failure streak per loop (tracked in a `ConcurrentDictionary`, reset on success): `$"Errore nel ciclo {loop}: {ex.Message}"`.
- `NextDelay = failures == 0 ? interval : min(interval × 2^failures, 5 min)`.
- `IsDailyDue` is true when Rome local time is `>= romeTime` and the Rome date differs from `lastRunRomeDate`.
- `override StopAsync` calls `base.StopAsync`, then `MarkCleanShutdown()`, which sets kv `"1"` and journals `restart` `"Motore arrestato regolarmente"` with data `{ clean = true }`.
- `BuildDailySummary()` returns these lines: `$"Riepilogo del giorno {Rome dd/MM/yyyy}"`; `$"Modalità: … · Bot: … · Blocco: …"`; `$"Crypto: patrimonio {FormatEur} (oggi {±FormatEur})"`; `$"Ordini azioni in attesa: {n}"`; `$"Tasse stimate {year}: {FormatEur} (Stima, da verificare con un commercialista.)"`

`ServiceSetup` wiring:
- `RefreshMarketData = refresher.RefreshAsync`; `hub.QuoteChanged` → SSE `quote`.
- `PollTelegram = telegram.PollOnceAsync`, `BackupIfDue = backup.RunIfDue`, `Publish = sse.Publish`.
- `Status` = the `/api/status` builder.

- [ ] **Step 4: Implement `SelfTest(EnginePaths paths, HttpMessageHandler http, Func<CancellationToken, Task<long>> exchangeServerTimeMs, IClock clock, int port = 8790)`**

Each check prints one line starting with `[OK]`, `[ATTENZIONE]` or `[ERRORE]`:
1. **Configuration:** `new ConfigStore(paths.ConfigFile).Load()`. A missing file → `"[OK] Configurazione predefinita (config.json non ancora creato)"`. `LoadWarning` → `[ATTENZIONE]`; an exception → `[ERRORE]`.
2. **DPAPI:** a round trip of 32 random bytes through `ProtectedData` (CurrentUser) → `[OK] Cifratura DPAPI`.
3. **Database:** `paths.EnsureCreated()`, then `new Db(paths.Database).Migrate()` → `[OK] Database`.
4. **Port:** start and stop a `TcpListener(Loopback, port)` → `[OK] Porta {port} libera`. On `SocketException`, GET `http://127.0.0.1:{port}/api/health`: 2xx → `[OK] Motore già in esecuzione sulla porta {port}`. Otherwise → `[ERRORE] Porta {port} occupata da un altro programma`.
5. **Data sources** (warnings only, 10 s timeout each): `https://api.bitvavo.com/v2/time` (reference exchange, spec 18); `https://query1.finance.yahoo.com/v8/finance/chart/ENI.MI?range=1d&interval=1d`; `https://api.alternative.me/fng/`; Each prints `[OK] {host} raggiungibile` or `[ATTENZIONE] {host} non raggiungibile ({HTTP n|message})`.
6. **Exchange clock:** `skew = exchangeServerTimeMs − clock ms`. `|skew| > 5000` → `[ERRORE] Orologio sfasato di {skew} ms rispetto all'exchange (massimo 5000): sincronizza l'ora di Windows (w32tm /resync)`. Otherwise → `[OK] Ora dell'exchange: scarto {skew} ms`. An exception → `[ATTENZIONE] Ora dell'exchange non verificabile`.

The report ends with `"Autotest superato."` or `$"Autotest fallito: {n} errore/i."`, and the method returns 0 or 1.

`Program.cs` `--selftest`:
- Set `Console.OutputEncoding = UTF8`.
- `paths = options.Home is null ? AppPaths.Current : new EnginePaths(options.Home)` and `cfg = new ConfigStore(paths.ConfigFile).Load()`.
- Return `await new SelfTest(paths, new SocketsHttpHandler(), ct => new CcxtExchangeAdapter(cfg.Crypto.ExchangeId, null, null, new SystemClock()).GetServerTimeMsAsync(ct), new SystemClock()).RunAsync(Console.Out, default)`.

- [ ] **Step 5: Run to verify pass** — same filter. Expected: PASS (8 tests). Then run the full `dotnet test`: all green. `ApiTests` are unaffected because only `Program.Main` adds `BotRunner`.

- [ ] **Step 6: Commit**

```powershell
dotnet test
git add src/BotMercati.Engine/Bot/BotRunner.cs src/BotMercati.Engine/SelfTest.cs src/BotMercati.Engine/Program.cs src/BotMercati.Engine/ServiceSetup.cs tests/BotMercati.Tests/Engine/BotRunnerTests.cs tests/BotMercati.Tests/Engine/SelfTestTests.cs
git commit -m "feat(engine): 24/7 bot runner with restart detection, guarded loops, market refresh, daily jobs and Italian selftest"
```

---

## Contract additions (part B2)

```csharp
// ---- BotMercati.Engine.Bot ----
public static class InstrumentResolver { public static Instrument For(string symbol); }        // "X/EUR" crypto; stocks via StockSymbols (".MI" BorsaItaliana EUR, else Nyse USD)
public sealed class Journal { public Journal(Repositories repo, IClock clock); public event Action<JournalEntry>? Written; public void AttachMarketAlerts(MarketDataHub hub); }
public sealed class BotState { public static BotState Load(Repositories repo, IClock clock); public void Save(Repositories repo); public bool IsPaper { get; } }
public sealed record ReconcileReport(int FillsApplied, int OrdersCancelled, int OrdersUpdated, int UnknownRemoteOrders);
public sealed class Reconciler {
  public Reconciler(Func<BotMode, ICryptoExchange> exchangeFor, Repositories repo, Journal journal, BotState state, Func<AppConfig> config, IClock clock);
  public bool Reconciled { get; } public Task<ReconcileReport> ReconcileAsync(CancellationToken ct); public Task<int> SyncAsync(CancellationToken ct);
  public void ApplyFill(Fill fill); public TaxLedger LedgerFor(bool isPaper); }
public sealed record CryptoEquity(decimal CashEur, decimal PositionsEur, decimal EquityEur, decimal DayStartEquityEur, decimal PeakEquityEur, DateTimeOffset? AsOf);
public sealed class CryptoBot {
  public CryptoBot(Func<BotMode, ICryptoExchange> exchangeFor, Reconciler reconciler, Repositories repo, Journal journal, MarketDataHub hub, BotState state,
                   Func<AppConfig> config, IClock clock, Func<string, IStrategy>? strategyFor = null);
  public Task RunCycleAsync(CancellationToken ct); public void Start(string source);
  public Task<int> StopAsync(string source, CancellationToken ct);              // cancels Entry/TakeProfit/Rebalance/Pac; keeps EmergencyStop and StopExit
  public Task<int> RemoveEmergencyStopsAsync(CancellationToken ct); public void Unhalt(string source); public CryptoEquity GetEquity(); }
public sealed record GateCheck(string Id, string Label, bool Ok, string Detail);
public sealed record GateResult(bool Eligible, IReadOnlyList<GateCheck> Checks);
public sealed record ActivationResult(bool Ok, string? Error, GateResult Gate);             // confirm_required | live_not_allowed | wrong_password
public sealed class LiveGate { public LiveGate(Repositories repo, Journal journal, BotState state, Func<AppConfig> config, IClock clock);
  public GateResult Evaluate(); public void RecordPaperActivity(); public ActivationResult Activate(string confirm, string password);
  public void SwitchToPaper(string source); public static string LimitsHash(RiskLimits limits); }
public sealed class StockAdvisor { public const int MaxDataAgeSeconds = 1200;
  public StockAdvisor(IStockData data, IFxRates fx, MarketDataHub hub, Repositories repo, Journal journal, Func<AppConfig> config, IClock clock, Func<string, IStrategy>? strategyFor = null);
  public event Action<StockSuggestion>? SuggestionCreated; public Task<IReadOnlyList<StockSuggestion>> RunAsync(CancellationToken ct);
  public Task<StockSuggestion> MarkExecutedAsync(long id, decimal price, decimal quantity, decimal feesEur, DateTimeOffset at, CancellationToken ct);
  public StockSuggestion Ignore(long id); public TaxLedger StocksLedger();
  public Task<StockPositionRecord> AddHoldingAsync(string symbol, decimal quantity, decimal unitCostEur, DateOnly? date, decimal feesEur, bool managedByBot, CancellationToken ct); }
public sealed record CsvHolding(int Row, string Symbol, decimal Quantity, decimal AverageCostEur, DateOnly? Date, decimal FeesEur);
public sealed record CsvRowError(int Row, string Message);
public sealed record CsvImportResult(IReadOnlyList<CsvHolding> Rows, IReadOnlyList<CsvRowError> Errors);
public static class CsvImport { public static CsvImportResult Parse(string text); }
public sealed class MarketRefresher { public MarketRefresher(Func<BotMode, ICryptoExchange> exchangeFor, BotState state, IStockData stocks,
  Func<CancellationToken, Task<FearGreedReading?>> fearGreed, Func<CancellationToken, Task<bool>> ecbRefresh, MarketDataHub hub, Func<AppConfig> config, IClock clock);
  public Task RefreshAsync(CancellationToken ct); }
public sealed record BotRunnerDeps(Repositories Repo, Journal Journal, BotState State, Reconciler Reconciler, CryptoBot Crypto, StockAdvisor Stocks, LiveGate Gate,
  NotificationHub Notify, IClock Clock, Func<CancellationToken, Task> RefreshMarketData, Func<CancellationToken, Task> PollTelegram, Func<string?> BackupIfDue,
  Action<string, object> Publish, Func<object> Status, IReadOnlyList<string> StartupWarnings);
public sealed class BotRunner : BackgroundService { public BotRunner(BotRunnerDeps d, ILogger<BotRunner> log);
  public Task StartupAsync(CancellationToken ct); public void MarkCleanShutdown(); public string BuildDailySummary();
  public Task<bool> RunGuardedAsync(string loop, Func<CancellationToken, Task> body, CancellationToken ct);
  public static TimeSpan NextDelay(TimeSpan interval, int consecutiveFailures); public static bool IsDailyDue(DateTimeOffset utcNow, TimeOnly romeTime, string? lastRunRomeDate); }
// ---- BotMercati.Engine.Notify ----
public interface ITelegramCommands { Task<string> StatusTextAsync(CancellationToken ct); Task<string> StopAsync(CancellationToken ct);
  Task<string> ExecuteSuggestionAsync(long id, CancellationToken ct); Task<string> IgnoreSuggestionAsync(long id, CancellationToken ct); }
public sealed class BotCommands : ITelegramCommands { public BotCommands(CryptoBot crypto, StockAdvisor stocks, Repositories repo, BotState state, IClock clock); }
public sealed class TelegramNotifier : INotifier { public TelegramNotifier(HttpClient http, Func<string?> token, Func<string?> chatId, ITelegramCommands commands);
  public Task<int> PollOnceAsync(CancellationToken ct); public Task<(bool Ok, string Message)> TestAsync(CancellationToken ct); }
public sealed class EmailNotifier : INotifier { public EmailNotifier(Func<EmailSettings> settings, Func<string?> password);   // EmailSettings = B1 config class
  public Task<(bool Ok, string Message)> TestAsync(CancellationToken ct);
  public static MailMessage BuildMessage(string from, string to, string text, IReadOnlyList<(string Label, string Data)>? buttons); }
public sealed class NotificationHub { public NotificationHub(IEnumerable<INotifier> notifiers, IClock clock, ILogger<NotificationHub>? log = null);
  public Task NotifyAsync(string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct);            // identical text suppressed for 10 min
  public void Enqueue(string text, IReadOnlyList<(string Label, string Data)>? buttons = null); public Task RunAsync(CancellationToken ct); public Task FlushAsync(CancellationToken ct);
  public void AttachJournal(Journal journal, Func<BotMode> mode); public void NotifySuggestion(StockSuggestion s);
  public static string SuggestionText(StockSuggestion s); public static string RestartText(DateTimeOffset utcNow, bool? previousClean); }
// ---- BotMercati.Engine.Api / root ----
public sealed class SseHub { public void Publish(string evt, object data); public Task HandleAsync(HttpContext ctx); public int ClientCount { get; } }
public sealed class ExchangeProvider { public ExchangeProvider(Func<AppConfig> config, SecretStore secrets, Repositories repo, IClock clock);
  public ICryptoExchange For(BotMode mode); public ICryptoExchange PublicFor(string exchangeId); public void Reset(); public void ResetPaper(decimal initialEur); }
public static class ServiceSetup { public static IServiceCollection AddBotMercati(this IServiceCollection services); public static WebApplication MapBotMercatiApi(this WebApplication app); }
public sealed class SelfTest { public SelfTest(EnginePaths paths, HttpMessageHandler http, Func<CancellationToken, Task<long>> exchangeServerTimeMs, IClock clock, int port = 8790);
  public Task<int> RunAsync(TextWriter output, CancellationToken ct); }
// Dtos.cs: one record per HTTP-contract JSON shape (names in Task 21 Step 3).
// AppConfig (B1 StockSettings): + decimal StockFeeRate = 0.0019m, + decimal StockFeeMinEur = 2.95m.
// Tests (namespace BotMercati.Tests.Engine): EngineFixture, ScriptedStockData, FixedFxRates, StockSamples, RecordingHttpHandler, ListNotifier, FakeCommands.
```

Consumed from part B1 exactly as published there:
- Task 12: `AppConfig` sections, `EmailSettings`, `ConfigStore.Current/Save/JsonOptions/LoadWarning`, `SecretStore.CurrentValues/LoadWarning`, `SecretNames`, `EnginePaths`, `EngineHost.Build/Version`, `LogScrubber`, `TempDir`, `Fixture`.
- Task 13: `SessionToken`, `LanAuth.RevokeAll`, `EngineTestHost`.
- Task 14: `Repositories` and its repositories, `OrderRecord`, `StockPositionRecord`, `JournalEntry`, `StockSuggestion`, `SuggestionState`, `BacktestRecord`, `Backup`.
- Task 15: `MarketDataHub`, `StockSymbols`, `FearGreedReading`.
- Task 16: `FakeExchange`, `ExchangeException`, `MarketRules.Validate`, `CcxtExchangeAdapter`, `PaperExchangeAdapter`.

Changed contract member (spec 18.1 overrides the skeleton comment): `ClientOrderIds.For(...)` returns a deterministic UUID `xxxxxxxx-xxxx-4xxx-[89ab]xxx-xxxxxxxxxxxx` derived from SHA-256, not `"bm-" + 20 hex`.

New kv keys:
- `bot.*`, `eval:{acct}:{symbol}`, `order.meta:{id}`, `skip:{id}`, `alert.nostoplimit:{symbol}`, `alert.unknown:{exchangeOrderId}`, `crypto.review:{acct}:{symbol}`
- `paper.fingerprint`, `paper.since`, `paper.last_seen`, `paper.reset_at`
- `stock.review:{id}`, `clean_shutdown`, `job.summary.last`, `crypto.capabilities`

### Task 23: UI shell: layout, KAIRA tokens, router, API client + SSE, STOP, mode pill + watermark, toasts, modal, log panel, format.js

**Files:**
- Create: `package.json` (repo root, `{ "private": true, "type": "module" }`: lets the portable node treat the UI `.js` files as ES modules; no dependencies), `tests/ui/run-ui-checks.ps1`
- Modify: `src/BotMercati.Engine/wwwroot/index.html` (replaces the Task 13 placeholder)
- Create: `src/BotMercati.Engine/wwwroot/app.css`, `app.js`, `api.js`, `ui.js`, `format.js`, `icons.js`, `logo.svg`
- Create: `src/BotMercati.Engine/wwwroot/views/pannello.js`, `crypto.js`, `azioni.js`, `simulazioni.js`, `stime.js`, `diario.js`, `impostazioni.js` (placeholders; Tasks 24–26 replace them)
- Modify: `src/BotMercati.Engine/EngineHost.cs` (static file options), `build.ps1` (optional UI checks)
- Test: `tests/ui/format.test.mjs`, `tests/ui/api.test.mjs`, `tests/BotMercati.Tests/Engine/UiAssetsTests.cs`

**Interfaces:**
- Consumes: from Task 21: the HTTP API Contract routes `/api/status`, `/api/bot/start|stop`, `/api/bot/unhalt` 🔒, `/api/hud`, `/api/stream`, `/api/journal`, `/api/settings/security`. From Task 13: `/api/login`; the server-inserted `<meta name="bm-token" content="…">` right after `<head>` (empty for LAN clients); `?token=` accepted on GET `/api/stream` and `/api/journal.csv`; error codes; `EngineTestHost` (`StartAsync()`, `Client`, `Token`, `Req(method, path, withToken:)`). From Task 12: `EngineHost`.
- Produces: the `format.js`, `api.js`, `ui.js` and `icons.js` exports with the signatures in "Contract additions (part C)". The view module contract: `export const title` + `export function mount(root, { signal })`. `UiAssetsTests.Modules`, which Tasks 24–25 append to. Rule: every module except `app.js` only defines exports and never touches the DOM at top level, so node can import it in tests.

- [ ] **Step 1: Portable node, ES-module marker, check script**

```powershell
$node = Get-ChildItem 'C:\Users\SHC\Desktop\KAIRA-handoff-20261123\_tools' -Recurse -Filter node.exe -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
& $node --version
```
Expected: `v20.x` or newer.
- Use the folder read-only: no `npm`, no writes under `_tools`, no PATH change. If node is missing or older, stop and report, because installing Node changes NERV and needs the user's consent.
- Create `package.json` as above.
- `tests/ui/run-ui-checks.ps1` (`param([switch]$Optional)`; repo root = `Split-Path (Split-Path $PSScriptRoot)`): find node.exe as above. If it is missing: with `-Optional`, `Write-Warning "Controlli UI saltati: node.exe non trovato"` and exit 0; otherwise throw. Run `& $node --check $f` on every `*.js` under `src/BotMercati.Engine/wwwroot`, recursively. Run `& $node --test @paths` with the explicit `tests/ui/*.test.mjs` paths (works on node 20 and 22). Any non-zero `$LASTEXITCODE` → `throw "Controlli UI falliti"`; otherwise `Controlli UI superati.`
- `build.ps1`: after the `dotnet test` check, add `& "$PSScriptRoot\tests\ui\run-ui-checks.ps1" -Optional`.

- [ ] **Step 2: Write the failing tests**

`tests/ui/format.test.mjs`:
```js
import test from 'node:test';
import assert from 'node:assert/strict';
import * as f from '../../src/BotMercati.Engine/wwwroot/format.js';
const NB = '\u00a0';
test('money, numbers and percent: it-IT with grouping, dash for missing', () => {
  assert.equal(f.eur(1234.56), `1.234,56${NB}€`); assert.equal(f.eur(-3.2), `-3,20${NB}€`); assert.equal(f.eur(1234567.891), `1.234.567,89${NB}€`);
  for (const v of [null, undefined, NaN, Infinity]) assert.equal(f.eur(v), '—');
  assert.equal(f.eurSigned(12.3), `+12,30${NB}€`); assert.equal(f.eurSigned(0), `0,00${NB}€`);
  assert.equal(f.num(1234.5, 2), '1.234,50'); assert.equal(f.qty(0.00012345), '0,00012345'); assert.equal(f.qty(1200), '1.200');
  assert.equal(f.pct(0.1234), '12,3%'); assert.equal(f.pct(-0.05, 2), '-5,00%'); assert.equal(f.pctSigned(0.0234), '+2,3%'); assert.equal(f.pct(null), '—');
  assert.equal(f.inputNumber(0.005 * 100), '0,5'); assert.equal(f.inputNumber(0.07 * 100), '7'); assert.equal(f.inputNumber(1500), '1.500'); assert.equal(f.inputNumber(null), '');
});
test('price: currency and decimals from the symbol', () => {
  assert.equal(f.price('ENI.MI', 13.456), `13,46${NB}€`); assert.equal(f.price('BTC/EUR', 81234.5), `81.234,50${NB}€`);
  assert.equal(f.price('ADA/EUR', 0.512345), `0,5123${NB}€`); assert.equal(f.price('AAPL', 1182.5), `1.182,50${NB}USD`); assert.equal(f.price('AAPL', null), '—');
});
test('dates are shown and computed in Europe/Rome', () => {
  assert.equal(f.dateTime('2026-11-30T09:00:00Z'), '30/11/2026 10:00'); assert.equal(f.dateTime('2026-07-01T22:30:00Z'), '02/07/2026 00:30');
  assert.equal(f.time('2026-11-30T23:05:09Z'), '00:05:09'); assert.equal(f.dateTime(null), '—');
  assert.equal(f.date('2026-12-31'), '31/12/2026'); assert.equal(f.date('2026-12-31T23:30:00Z'), '01/01/2027');
  assert.equal(f.todayRome(Date.parse('2026-12-31T23:30:00Z')), '2027-01-01');
  assert.equal(f.romeMidnightUtc('2026-11-30'), '2026-11-29T23:00:00.000Z'); assert.equal(f.romeMidnightUtc('2026-07-01'), '2026-06-30T22:00:00.000Z');
  assert.equal(f.romeMidnightUtc('2026-03-29'), '2026-03-28T23:00:00.000Z'); assert.equal(f.romeMidnightUtc('2026-10-25'), '2026-10-24T22:00:00.000Z');  // DST switch days
});
test('ago and staleness', () => {
  const now = Date.parse('2026-11-30T09:02:30Z');
  assert.equal(f.ago('2026-11-30T09:02:00Z', now), 'adesso'); assert.equal(f.ago('2026-11-30T09:00:00Z', now), '2 min fa');
  assert.equal(f.ago('2026-11-30T06:00:00Z', now), '3 h fa'); assert.equal(f.ago('2026-11-28T09:00:00Z', now), '28/11/2026 10:00'); assert.equal(f.ago(null, now), '—');
  assert.equal(f.isStale('2026-11-30T09:00:29Z', 120, now), true); assert.equal(f.isStale('2026-11-30T09:00:31Z', 120, now), false); assert.equal(f.isStale(null, 120, now), true);
});
test('parseNumber accepts the same Italian input as ItalianNumber.TryParseDecimal', () => {
  for (const [t, v] of [['1.234,56', 1234.56], ['0,5', 0.5], ['€ 12', 12], ['-3,2', -3.2], [' 1.000 ', 1000], ['12 €', 12], ['1234,5', 1234.5], ['1.234.567,891', 1234567.891]])
    assert.equal(f.parseNumber(t), v, t);
  for (const t of [null, '', '   ', 'abc', '€', '1,2,3', '12.5', '1.23,4', '1,234.56', '12a']) assert.equal(f.parseNumber(t), null, String(t));
});
test('labels, tones and fixed copy', () => {
  assert.equal(f.label('phase', 'continuous'), 'APERTA'); assert.equal(f.label('phase', 'open24h'), '24/7'); assert.equal(f.label('purpose', 'emergencyStop'), 'Stop di emergenza');
  assert.equal(f.label('journalKind', 'fill'), 'Eseguito'); assert.equal(f.label('phase', 'boh'), 'boh'); assert.equal(f.label('side', null), '—');
  assert.deepEqual(['continuous', 'openingAuction', 'closed'].map(p => f.phaseTone(p)), ['gain', 'warn', 'muted']);
  assert.deepEqual([1, -0.5, 0, null].map(v => f.tone(v)), ['gain', 'loss', '', '']);
  assert.equal(f.TAX_NOTE, 'Stima, da verificare con un commercialista.'); assert.equal(f.ESTIMATES_BANNER, 'Stime statistiche basate sul passato, non previsioni.');
});
```
`tests/ui/api.test.mjs`:
```js
import test from 'node:test';
import assert from 'node:assert/strict';
import { backoffMs, streamUrl, downloadUrl } from '../../src/BotMercati.Engine/wwwroot/api.js';
test('SSE reconnects after 1, 2, 5 s, then every 5 s', () => assert.deepEqual([0, 1, 2, 3, 10].map(n => backoffMs(n)), [1000, 2000, 5000, 5000, 5000]));
test('token goes in the query only for EventSource and downloads, and only when present', () => {
  assert.equal(streamUrl('ab12'), '/api/stream?token=ab12'); assert.equal(streamUrl(''), '/api/stream');
  assert.equal(downloadUrl('/api/journal.csv', 'ab12'), '/api/journal.csv?token=ab12'); assert.equal(downloadUrl('/api/journal.csv', ''), '/api/journal.csv');
});
```
`tests/BotMercati.Tests/Engine/UiAssetsTests.cs` (usings: `System.Net`, `System.Text.RegularExpressions`):
```csharp
public class UiAssetsTests
{
    public static readonly string[] Modules = ["app.js", "api.js", "ui.js", "format.js", "icons.js", "views/pannello.js", "views/crypto.js",
        "views/azioni.js", "views/simulazioni.js", "views/stime.js", "views/diario.js", "views/impostazioni.js"];
    static readonly string[] KairaColors = ["#050507", "#0b0b0f", "#121218", "#181822", "#1d1d2a", "#222230", "#2d2d40", "#f4f4f5", "#d4d4d8", "#a1a1aa",
        "#8b5cf6", "#a78bfa", "#6366f1", "#06b6d4", "#10b981", "#f59e0b", "#f43f5e", "#4f46e5", "#9333ea", "#22d3ee"];
    static string WebRoot => Path.Combine(AppContext.BaseDirectory, "wwwroot");

    [Fact] public async Task UiFiles_ServedWithTypeAndNoCache()
    {
        await using var h = await EngineTestHost.StartAsync();
        Task<HttpResponseMessage> Get(string p) => h.Client.SendAsync(h.Req(HttpMethod.Get, "/" + p, withToken: false));
        foreach (var m in Modules)
        {
            var r = await Get(m);
            Assert.True(r.StatusCode == HttpStatusCode.OK, m);
            Assert.Equal(("text/javascript", "utf-8"), (r.Content.Headers.ContentType!.MediaType, r.Content.Headers.ContentType.CharSet));
            Assert.True(r.Headers.CacheControl?.NoCache, m);
        }
        Assert.Equal("text/css", (await Get("app.css")).Content.Headers.ContentType!.MediaType);
        Assert.Equal("image/svg+xml", (await Get("logo.svg")).Content.Headers.ContentType!.MediaType);
        Assert.Equal(HttpStatusCode.NotFound, (await Get("views/nope.js")).StatusCode);
    }
    [Fact] public async Task Index_TokenMeta_ModuleEntry_NoInlineCode()
    {
        await using var h = await EngineTestHost.StartAsync();
        var html = await (await h.Client.SendAsync(h.Req(HttpMethod.Get, "/", withToken: false))).Content.ReadAsStringAsync();
        Assert.Contains($"<meta name=\"bm-token\" content=\"{h.Token}\">", html);
        Assert.Single(Regex.Matches(html, "name=\"bm-token\""));
        Assert.Contains("<link rel=\"stylesheet\" href=\"app.css\">", html);
        Assert.Contains("<script type=\"module\" src=\"app.js\"></script>", html);
        Assert.Empty(Regex.Matches(html, "<script(?![^>]*\\ssrc=)"));
        Assert.DoesNotContain("<style", html); Assert.DoesNotContain("style=", html);
        Assert.Empty(Regex.Matches(html, "\\son[a-z]+\\s*="));
        foreach (var id in new[] { "rail", "nav", "stop-btn", "topbar", "banners", "view", "live", "watermark", "log-panel", "toasts", "modal" })
            Assert.Contains($"id=\"{id}\"", html);
    }
    [Fact] public void Sources_FollowCsp_AndUseKairaTokens()
    {
        foreach (var m in Modules) Assert.True(File.Exists(Path.Combine(WebRoot, m)), m);
        var externalLoad = new Regex("(?:\\bfrom\\s*|import\\(\\s*|fetch\\(\\s*|EventSource\\(\\s*)['\"`]https?:");
        foreach (var file in Directory.EnumerateFiles(WebRoot, "*.js", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(WebRoot, file).Replace('\\', '/'); var js = File.ReadAllText(file);
            foreach (var bad in new[] { "style=", "setAttribute('style'", "eval(", "new Function(", "document.write" })
                Assert.False(js.Contains(bad, StringComparison.Ordinal), $"{name}: {bad}");
            Assert.False(externalLoad.IsMatch(js), $"{name}: external load");
            if (name is not ("ui.js" or "icons.js"))
                foreach (var raw in new[] { "innerHTML", "outerHTML", "insertAdjacentHTML" }) Assert.False(js.Contains(raw, StringComparison.Ordinal), $"{name}: {raw}");
        }
        var css = File.ReadAllText(Path.Combine(WebRoot, "app.css"));
        foreach (var c in KairaColors) Assert.Contains(c, css, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@import", css); Assert.DoesNotContain("url(http", css); Assert.Contains("prefers-reduced-motion", css);
    }
}
```

- [ ] **Step 3: Run the tests to verify they fail**

Run: `.\tests\ui\run-ui-checks.ps1` → Expected: FAIL with `ERR_MODULE_NOT_FOUND` (`format.js`, `api.js`).
Run: `dotnet test --filter "FullyQualifiedName~UiAssetsTests"` → Expected: FAIL (`app.js` 404; the placeholder index has no `app.css` link).

- [ ] **Step 4: Implement `format.js`** (pure; no imports)
- Constants: `DASH = '—'`, `TAX_NOTE` and `ESTIMATES_BANNER`, exactly as in the test.
- Numbers: one cached `Intl.NumberFormat('it-IT', { useGrouping: 'always', … })` per option set. Recent ICU leaves `1234` ungrouped without `'always'`. Map U+202F and ASCII space in the output to U+00A0. A non-finite value or `null` → `DASH` (`inputNumber` → `''`). `eur`/`eurSigned`: currency EUR with min = max decimals; signed uses `signDisplay: 'exceptZero'`. `num`: fixed decimals. `qty`: 0–8 decimals. `pct`/`pctSigned`: percent style on fractions. `inputNumber(v, max = 4)`: 0–max decimals. `price(symbol, v)`: EUR when the symbol ends with `/EUR` or `.MI` (ignore case), else USD; 4 decimals when `|v| < 1`, else 2.
- Dates: one `Intl.DateTimeFormat('it-IT', { timeZone: 'Europe/Rome', hourCycle: 'h23', year: 'numeric', month/day/hour/minute/second: '2-digit' })`, assembled via `formatToParts`. Outputs: `dateTime` = `dd/MM/yyyy HH:mm`, `time` = `HH:mm:ss`, `date` = `dd/MM/yyyy`. Inputs are ISO strings or epoch ms; a plain `YYYY-MM-DD` (DateOnly) is reformatted without any time-zone conversion. `todayRome(nowMs)` → `YYYY-MM-DD`. `romeMidnightUtc(day)`: with `offset(t)` = Rome wall-clock of `t` read as UTC − `t` and `guess = Date.UTC(y, m-1, d)`, return `guess − offset(guess − offset(guess))` as `toISOString()`.
- `ago`: < 60 s `adesso`, < 1 h `{n} min fa`, < 24 h `{n} h fa` (floor), else `dateTime`. `isStale`: missing, or older than `maxAgeSec`.
- `parseNumber` = Task 1's `TryParseDecimal` rule: remove `€`; trim space, tab, U+00A0 and U+202F; require `^[+-]?(?:[0-9]{1,3}(?:\.[0-9]{3})+|[0-9]+)(?:,[0-9]+)?$`; drop `.`; turn `,` into `.`. Failure → `null`.
- `tone`: >0 `gain`, <0 `loss`, else `''`. `phaseTone`: `continuous`/`open24h` `gain`, `closed` `muted`, else `warn`.
- `label(group, value)`: null → `DASH`; unknown → the value itself. Groups (API enums are camelCase): `phase`: closed `CHIUSA`, openingAuction `ASTA DI APERTURA`, continuous `APERTA`, closingAuction `ASTA DI CHIUSURA`, afterHours `DOPO CHIUSURA`, preMarket `PRE-APERTURA`, open24h `24/7`; `side`: buy `Acquisto`, sell `Vendita`; `purpose`: entry `Ingresso`, takeProfit `Presa di profitto`, stopExit `Uscita da stop`, emergencyStop `Stop di emergenza`, rebalance `Ribilanciamento`, pac `PAC`, manual `Manuale`; `orderState`: pending `In attesa`, open `Aperto`, partiallyFilled `Parziale`, filled `Eseguito`, cancelled `Annullato`, rejected `Rifiutato`; `journalKind`: decision `Decisione`, order `Ordine`, fill `Eseguito`, halt `Blocco`, mode `Modalità`, stop `STOP`, config `Configurazione`, suggestion `Ordine suggerito`, alert `Avviso`, restart `Riavvio`, manual `Azione manuale`; `suggestionState`: pending `In attesa`, executed `Eseguito`, ignored `Ignorato`; `light`: green `Trend favorevole`, yellow `Segnali misti`, red `Trend sfavorevole`; `basket`: financial `Finanziario`, crypto `Crypto`; `regime`: amministrato `Amministrato (costo medio ponderato)`, dichiarativo `Dichiarativo (LIFO)`; `market`: crypto `Crypto`, stock `Azioni`; `strategy`: trend `Trend + ATR`, pac `Accumulo (PAC)`, rebalance `Ribilanciamento`

- [ ] **Step 5: Implement `api.js`**
- Helpers: `token()` reads `meta[name="bm-token"]` lazily (`''` if absent). `backoffMs(n)` = `[1000, 2000, 5000][min(n, 2)]`. `streamUrl(t)` and `downloadUrl(path, t = token())` add `?token=` (encoded) only when `t` is non-empty.
- `request(method, path, body, { timeoutMs = 30000, quiet = false, signal, contentType })`: sends `X-BM-Token` when the token is non-empty, and `Accept: application/json`. Plain-object bodies go as JSON; `Blob`/`File` bodies go raw with `contentType`. Signal: `AbortSignal.any([AbortSignal.timeout(timeoutMs), signal])`. 2xx → parsed JSON (`null` when the body is empty). Errors are thrown as `ApiError { status, code, message, body }`, with the message from the server's `{ error, message }` or else `Errore {status}`. Timeout → `timeout`, `Il motore non risponde (30 s).`; network failure → `offline`, `Motore non raggiungibile.`; an abort through the caller's `signal` is silent. Unless `quiet`, errors also raise `toast(message, 'error')`.
- 401 handling applies only when `code === 'unauthorized'` (a 401 `wrong_password` from a 🔒 route is an ordinary error handled by the caller): with a token (loopback): the engine restarted and minted a new token, so `location.reload()`, at most once per 15 s (`sessionStorage` key `bm.reloadAt`, inside try/catch). Without a token (LAN): the login modal `Accesso a Bot Mercati` (password) → POST `/api/login`; reload on success, otherwise show the server message inside the modal.
- Wrappers: `get`/`post`/`put`/`patch` wrap `request`; `postRaw(path, blob, contentType, opts)` sends a raw body.
- `secured(method, path, body, { title, text, confirmLabel = 'Conferma' })` for 🔒 routes; returns the result, or `null` when cancelled: GET `/api/settings/security` (quiet). If `passwordSet` is false, open the modal `Imposta la password dell'app`: text `Serve per le operazioni protette: chiavi, limiti di rischio, modalità REALE. Almeno 8 caratteri.` Fields `Nuova password` and `Ripeti password`, with the errors `Almeno 8 caratteri.` and `Le password non coincidono.` PUT `/api/settings/security { newPassword, lanEnabled }` (keeping the current `lanEnabled`), then reuse that password. Otherwise ask for the password, using the caller's title and text. Send `{ ...body, password }` quietly. On 401 `wrong_password` (Task 13/21 status code), reopen the modal with `Password errata.`; on other errors, toast and rethrow.
- Status cache: `refreshStatus()` GETs `/api/status`, caches it and emits `status`. `currentStatus()` returns the cache.
- Events: `on(evt, fn, signal)` returns an unsubscribe function, and an abort of `signal` also unsubscribes. Events from SSE: `status`, `quote`, `alert`, `journal`, `order`, `suggestion` (JSON-parsed). Synthetic events: `connection` (`{ up }`) and `reconnect`.
- `startStream()`: opens `new EventSource(streamUrl(token()))`; LAN clients use the cookie. `open`: reset the attempt counter, emit `connection {up:true}`, and emit `reconnect` when it is not the first connection. `error`: close, emit `connection {up:false}`, and reconnect after `backoffMs(attempt++)`. From the 2nd attempt on, call `refreshStatus()` quietly first, so a 401 after an engine restart triggers the reload.

- [ ] **Step 6: Implement `icons.js` and `ui.js`**
- `icons.js`: `ICONS` holds the inner markup of Lucide-style 24×24 SVGs. Attributes: `fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"`, presentation attributes only. Names: `gauge`, `bitcoin`, `line-chart`, `flask`, `compass`, `book`, `settings`, `square-stop`, `alert-triangle`, `check`, `x`, `play`, `refresh`, `download`, `panel-right`, `terminal`. `icon(name, size = 20)` returns an `aria-hidden` `SVGElement`.
- `ui.js`: apart from `icons.js`, it is the only module allowed `innerHTML`, and then only for trusted constants. Server text always goes in as text nodes.
- `ui.js` `h(tag, props, ...children)`; props: `class`, `text`, `attrs`, `dataset`, `on`. String children become text nodes; `null`/`false` children are skipped. It never sets `style`; sizes computed at runtime go through `el.style.x = …`, which CSP allows. `toast(text, level = 'info')`; levels: `info|success|warn|error`. At most 4 toasts (the oldest goes first). They close after 5 s (8 s for errors) or on click. Role `alert` for errors, `status` for the rest.
- `ui.js` `openModal({ title, text, body, fields, actions, validate, error })` → `{ action, values } | null`: it reuses `<dialog id="modal">` via `showModal()`. `fields`: `[{ name, label, type: 'text'|'password'|'number'|'date', value, placeholder, autocomplete }]`. Password fields are cleared on close. `validate(values)` returns an Italian message, shown in `.modal-error`, or `null`. Escape → `null`. Focus starts on the first field. `confirmModal({ title, text, confirmLabel, danger })` → `boolean`. `card(title, { actions, cls })` → `{ el, body }`.
- `ui.js` `loadInto(target, fetcher, render, { isEmpty, emptyText, signal })`; while loading: `.loading` `Caricamento…`. On error: `.error-box` `Impossibile caricare: {message}` plus a `Riprova` button that runs the load again. Empty result: `.empty` `emptyText`. Otherwise it calls `render(data)`. Aborts are ignored. `table(columns, rows, { emptyText, rowClass })`, with columns `{ label, value: row => Node|string, num }`. `field`, `textInput`, `select`, `checkbox`, `tabs(items, active, onChange)`, `setStale(el, stale)` (toggles `.stale`), `errorList(messages)`.

- [ ] **Step 7: `index.html`, `app.css`, `logo.svg`**

`index.html` (no `bm-token` meta, inline script, style attribute or inline handler; Task 13 inserts the meta):
```html
<!doctype html>
<html lang="it">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Bot Mercati</title>
<link rel="icon" href="logo.svg" type="image/svg+xml">
<link rel="stylesheet" href="app.css">
<script type="module" src="app.js"></script>
</head>
<body>
<div class="app">
  <aside class="rail" id="rail"><img class="rail-logo" src="logo.svg" alt="Bot Mercati"><nav id="nav" aria-label="Viste"></nav><button id="stop-btn" class="stop" type="button">STOP</button></aside>
  <header class="topbar" id="topbar"></header>
  <div class="banners" id="banners"></div>
  <main class="view" id="view" tabindex="-1"></main>
  <aside class="live" id="live" aria-label="Mercato live"></aside>
</div>
<div class="watermark" id="watermark" aria-hidden="true">SIMULAZIONE</div>
<section class="log-panel" id="log-panel" hidden aria-label="Log"></section>
<div class="toasts" id="toasts" aria-live="polite"></div>
<dialog class="modal" id="modal"></dialog>
</body>
</html>
```
`app.css` `:root` tokens (Tasks 24–26 use these names):
```css
--bg-0:#050507; --bg-1:#0b0b0f; --bg-2:#121218; --bg-3:#181822; --bg-4:#1d1d2a; --border:#222230; --border-strong:#2d2d40;
--text:#f4f4f5; --text-2:#d4d4d8; --text-3:#a1a1aa; --accent:#8b5cf6; --accent-light:#a78bfa; --indigo:#6366f1; --cyan:#06b6d4;
--gain:#10b981; --warn:#f59e0b; --loss:#f43f5e; --brand:linear-gradient(135deg,#4f46e5,#9333ea,#22d3ee);
--font-ui:"Segoe UI Variable Text","Segoe UI",system-ui,sans-serif; --font-display:"Segoe UI Variable Display","Segoe UI",system-ui,sans-serif;
--font-num:"Cascadia Mono",Consolas,monospace; --r-sm:6px; --r-md:8px; --r-lg:12px; --r-xl:16px; --t-fast:.12s; --t:.15s;
--rail-w:64px; --topbar-h:56px; --live-w:320px;
```
- Base: dark theme only, with `body` on `--bg-0`/`--text`/`--font-ui`. `.num` uses `--font-num` with `tabular-nums`. Borders are 1 px; `:focus-visible` gets a 2 px `--accent-light` outline.
- Layout: `.app` grid: columns `var(--rail-w) minmax(0,1fr) var(--live-w)` and rows `var(--topbar-h) auto minmax(0,1fr)`, `100vh`. The rail and live column span all rows; only `.view` and `.live` scroll. `@media (max-width: 1099px)`: two columns, and `.live` becomes a fixed right overlay below the topbar (`translateX(100%)`; `body.live-open` slides it in).
- `.rail`: flex column, `#nav` `flex:1; min-height:0; overflow-y:auto`, and `.stop` always last, full width, `--loss`, with the `square-stop` icon.
- `.watermark`: fixed, centred, `rotate(-30deg)`, about 14vw bold, `--warn` at 7 % opacity, `pointer-events:none`, above `.view` and below dialogs, and visible only under `body.mode-paper`.
- Pills: `.pill-paper` is amber (`--warn` on a 12 % tint) and `.pill-live` is red (`--loss`). Market dots are `.dot.gain|warn|muted`.
- Shared classes: Layout: `.card` `.card-title` `.grid-kpi` `.kpi` `.kpi-label` `.kpi-value` `.kpi-sub` `.form-grid` `.field` `.hint` `.table` `.tabs` `.tab.active` `.chips` `.chip`. Buttons: `.btn` `.btn-primary` (`--accent`) `.btn-danger` (`--loss`) `.btn-ghost`. Tones: `.gain` `.loss` `.warn` `.muted`. Banners: `.banner` `.banner-info|warn|danger`. States: `.loading` `.spinner` `.empty` `.error-box`. Overlays: `.toast-*` `.modal` `.modal-error` `.log-panel` `.log-line`. Staleness: `.stale { opacity: .5 }` and `body.sse-down [data-live] { opacity: .5 }`.
- Transitions use `--t-fast`/`--t` and are disabled under `prefers-reduced-motion: reduce`.
- `logo.svg` (64×64): a `#050507` rounded square with a 3 px frame in the brand gradient, two `#f4f4f5` candlesticks and a `#06b6d4` dot at top right.

- [ ] **Step 8: Implement `app.js`** (the only module with top-level side effects)
- **Rail and router:** Entries, in order: `pannello` Pannello `gauge`, `crypto` Crypto `bitcoin`, `azioni` Azioni `line-chart`, `simulazioni` Simulazioni `flask`, `stime` Stime `compass`, `diario` Diario `book`, `impostazioni` Impostazioni `settings`. Each is an `<a href="#/{name}">` with `title` and `aria-label`. On `hashchange`: abort the previous view's `AbortController` and clear `#view`. `await import('./views/{name}.js')`. Set the h1 title and `document.title = '{title} · Bot Mercati'`, and mark the link `.active` + `aria-current="page"`. Call `mount(view, { signal })` inside try/catch (failure → `.error-box`). An unknown hash → `location.replace('#/pannello')`.
- **Topbar:** items: the h1. `#mode-pill`: `SIMULAZIONE` or `REALE`, `—` before the first status; a click goes to `#/crypto`. Market pills `Milano`, `NYSE`, `Crypto` (dot `phaseTone`, `title` = `label('phase', …)`). `#last-update`: `Dati {time(lastDataAt)}`, `.stale` when `isStale(…, 120)`, `title` = `ago(…)`. `#bot-toggle`: `Avvia bot` (POST `/api/bot/start`) or `Ferma bot` (the STOP flow). `Log`, which toggles `#log-panel`; `Mercato`, which toggles `body.live-open` and is shown only below 1100 px. In live mode, `Avvia bot` first asks `confirmModal` with `Avviare il bot in modalità REALE? Invierà ordini veri sull'exchange.` Each status sets `body.mode-paper` or `body.mode-live`; there is no class before the first status, so no watermark shows.
- **STOP** (`#stop-btn` and `Ferma bot`): Ask `confirmModal({ danger: true, confirmLabel: 'STOP', title: 'STOP: fermare il bot?', text: "Il bot si ferma e annulla gli ordini di ingresso e di presa di profitto ancora aperti. Gli stop di emergenza restano sull'exchange e le posizioni non vengono vendute. Per ripartire premi Avvia bot." })`. Then POST `/api/bot/stop` with a 10 s timeout. Success → `toast('Bot fermato.', 'success')`. Failure → `Motore non raggiungibile: STOP non inviato. Riprova, oppure usa l'icona nella tray o /stop su Telegram.`
- **Banners** (re-rendered on each status/connection change): `halted` → `.banner-danger` `Bot bloccato: {haltReason}. Nuovi ingressi sospesi; stop e stop di emergenza restano attivi.`, with a `Sblocca` button → `secured('POST', '/api/bot/unhalt', {}, { title: 'Sbloccare il bot?', text: 'Il bot potrà di nuovo aprire posizioni.' })`. A future `anomalyPauseUntil` → `.banner-warn` `Prezzi anomali: nuove decisioni sospese fino alle {time}.`; `lastDataAt` older than 120 s → `.banner-warn` `Dati non aggiornati dalle {time}: nessun ordine verrà inviato finché non tornano.`; when it is null → `Dati di mercato non ancora disponibili.` SSE down → `.banner-danger` `Connessione con il motore persa: riprovo…`, plus `body.sse-down`.
- **Live column** (`data-live`, heading `MERCATO LIVE`): one row per `/api/hud` quote: name, `price`, `pctSigned(changePct24h)` with ▲/▼ and `tone`, `.stale` when `stale`, and `ritardo ~15 min` for `.MI`. Then `Fear & Greed {value} · {label}` (`—` and `.stale` when missing). SSE `quote` updates rows in place; the column refetches every 60 s and on `reconnect`. Empty: `Nessun titolo in osservazione.`
- **Log panel:** GET `/api/journal?limit=50`, reversed into chronological order, then SSE `journal` appends; at most 200 lines. Line format: `HH:mm:ss  {label('journalKind')}  {symbol}  {message}`. Kinds `alert` get `.warn`; `halt` and `stop` get `.loss`. It autoscrolls only when already at the bottom. Escape closes the panel, the overlay and the modal.
- **Boot:** `refreshStatus()`, `startStream()`, `on('status', …)`, a 30 s status poll as fallback, and the router.

- [ ] **Step 9: Placeholder views and static file options**
- Placeholder views: each imports `h` from `../ui.js` and is `export const title = '<Name>'; export function mount(root) { root.append(h('p', { class: 'empty', text: 'Vista in costruzione.' })); }`.
- `EngineHost.cs`: replace `app.UseStaticFiles()` with `UseStaticFiles(new StaticFileOptions { ContentTypeProvider, OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache" })`. The provider is a `FileExtensionContentTypeProvider` mapping `.js`/`.mjs` → `text/javascript; charset=utf-8`, `.css` → `text/css; charset=utf-8`, and `.svg` → `image/svg+xml`. The JS MIME type is required for module scripts under `nosniff`. `no-cache` stops WebView2 from keeping stale views after an update.

- [ ] **Step 10: Run the tests to verify they pass**

Run: `.\tests\ui\run-ui-checks.ps1` → Expected: no `--check` output, `# pass 8`, `# fail 0`, `Controlli UI superati.`
Run: `dotnet test --filter "FullyQualifiedName~UiAssetsTests"` → Expected: PASS (3 tests). Then `dotnet test` → Expected: PASS.

- [ ] **Step 11: Manual visual check** (Brave is NERV's default browser; the Desktop window comes in Task 27)

```powershell
$env:BOTMERCATI_HOME="$env:TEMP\bm-ui"; dotnet run --project src/BotMercati.Engine -- --port 8790
Start-Process "http://127.0.0.1:8790/"
```
Checklist (all must hold):
1. F12 Console shows no errors and no `Refused to … Content Security Policy` message.
2. Rail: 64 px wide, 7 icons with tooltips, and the red STOP visible at the bottom even at a window height of 600 px.
3. Topbar: 56 px tall, with the amber `SIMULAZIONE` pill, the Milano/NYSE/Crypto dots (colours match the time of day), `Dati …` and `Avvia bot`. The diagonal watermark lets clicks through.
4. Rail links change the hash, the title and the highlight, and Back works. `#/xyz` → Pannello.
5. Below 1100 px the live column hides, `Mercato` opens it as an overlay, and Escape closes it.
6. `Avvia bot` turns into `Ferma bot`. STOP shows the exact modal text: `Annulla` changes nothing; `STOP` → `Bot fermato.` and a `STOP` line in the Log panel.
7. Ctrl+C the engine: within 5 s the red connection banner appears and the live column dims. Restart it: the page reloads itself (new token) and the banner disappears.

- [ ] **Step 12: Commit**

```powershell
git add package.json build.ps1 tests/ui src/BotMercati.Engine/wwwroot src/BotMercati.Engine/EngineHost.cs tests/BotMercati.Tests/Engine/UiAssetsTests.cs
git commit -m "feat(ui): KAIRA-style shell with router, SSE client, STOP, mode watermark, toasts, modal and log panel"
```

---

### Task 24: Views Pannello and Stime, canvas charts

**Files:**
- Create: `src/BotMercati.Engine/wwwroot/charts.js`
- Modify: `src/BotMercati.Engine/wwwroot/views/pannello.js`, `views/stime.js` (replace the placeholders), `app.css` (append a `/* Pannello, Stime, grafici */` section)
- Modify: `tests/BotMercati.Tests/Engine/UiAssetsTests.cs` (append `"charts.js"` to `Modules`)
- Test: `tests/ui/charts.test.mjs`

**Interfaces:**
- Consumes: Task 23 modules: `api.js` (`get`, `on`), `ui.js` (`h`, `card`, `loadInto`, `setStale`) and the `format.js` helpers. API: `/api/hud` (with `quotes[].spark`, see Contract additions), `/api/journal?limit=10`, `/api/estimates?symbols=`, `/api/crypto/settings`, `/api/stocks/settings`, `/api/stocks/portfolio`. SSE `quote`, `alert`, `journal`, `reconnect`.
- Produces: the `charts.js` exports, with the signatures in Contract additions. Task 26 uses `equityChart` and `autoRedraw`.

- [ ] **Step 1: Write the failing test** — `tests/ui/charts.test.mjs`, and append `"charts.js"` to `UiAssetsTests.Modules`.
```js
import test from 'node:test';
import assert from 'node:assert/strict';
import { segments, extent, linear, rangeLayout } from '../../src/BotMercati.Engine/wwwroot/charts.js';
test('segments break lines at null and NaN', () => {
  assert.deepEqual(segments([1, null, 2, 3, NaN, 4]), [[0], [2, 3], [5]]); assert.deepEqual(segments([null, null]), []);
});
test('extent ignores gaps and pads a flat series', () => {
  assert.deepEqual(extent([[1, null, 3], [2, NaN]]), { min: 1, max: 3 }); assert.deepEqual(extent([[5, 5]]), { min: 4.95, max: 5.05 });
  assert.deepEqual(extent([[0]]), { min: -1, max: 1 }); assert.equal(extent([[null], []]), null);
});
test('linear maps domain to range, inverted y included', () => {
  assert.equal(linear([0, 10], [100, 0])(5), 50); assert.equal(linear([90, 110], [0, 200])(95), 50);
});
test('rangeLayout places the 95% and 68% bands and the last price', () => {
  const r = { low95: 90, low68: 95, high68: 105, high95: 110 };
  assert.deepEqual(rangeLayout(r, 100, 200), { x95a: 0, x68a: 50, x68b: 150, x95b: 200, xLast: 100 });
  assert.deepEqual(rangeLayout(r, 120, 300), { x95a: 0, x68a: 50, x68b: 150, x95b: 200, xLast: 300 });
  assert.equal(rangeLayout({ ...r, low68: null }, 100, 200), null);
});
```

- [ ] **Step 2: Run to verify failure** — `.\tests\ui\run-ui-checks.ps1` → Expected: FAIL, `ERR_MODULE_NOT_FOUND` for `charts.js`. `dotnet test --filter "FullyQualifiedName~UiAssetsTests"` → Expected: FAIL (`charts.js` 404).

- [ ] **Step 3: Implement `charts.js`**
- Pure helpers: `segments`: runs of consecutive finite values. `extent`: finite min/max; a flat series is padded by ±1 % (±1 at 0). `rangeLayout`: maps the domain `[min(low95, last), max(high95, last)]` to `[inset, width − inset]`; `null` if any input is non-finite.
- `setupCanvas`: CSS size from `clientWidth`/`clientHeight`, which come from CSS classes and are never set inline. `canvas.width = round(w × devicePixelRatio)` (same for height), then `ctx.setTransform(dpr, 0, 0, dpr, 0, 0)`. `autoRedraw` redraws on `ResizeObserver` and on a change of `matchMedia('(resolution: {dpr}dppx)')`, and disconnects on abort.
- Colours are read at draw time via `getComputedStyle(document.documentElement).getPropertyValue('--…')`.
- Lines are drawn one `segments` run at a time, so nulls leave gaps; a single-point run becomes a 2 px dot.
- Renderers: `sparkline`: no axes, a 1.5 px line in `--gain` if last ≥ first, else `--loss`; with fewer than 2 points it draws nothing. `rangeBar`: the 95 % band in `--indigo` at 35 % alpha, the 68 % band in solid `--indigo`, and the last price as a 2 px `--text` tick. `lineChart`: 4 horizontal `--border` grid lines with `yFormat` labels, and the first/last `date` on the x-axis. `dashed` series use `setLineDash([4,4])`. `splitIndex` draws a dashed vertical `--warn` line labelled `Verifica`. Hover shows a crosshair and a `.chart-tip` tooltip (date + each series value), positioned via `el.style.left/top`. `equityChart(canvas, points, opts)` = `lineChart` with `Strategia` (`equity`, `--accent`) and `Compra e tieni` (`buyAndHold`, `--text-3`, dashed), `yFormat: v => eur(v, 0)`.

- [ ] **Step 4: Implement `views/pannello.js`** (`title = 'Pannello'`)
- Data: `loadInto` with GET `/api/hud`. It refetches every 30 s (cleared on `signal`) and on `reconnect`.
- KPI row (`.grid-kpi`, `data-live`): `Valore portafoglio`, with the sub-line `Crypto {eur} · Azioni {eur}`. `P&L oggi` and `P&L totale` (`eurSigned` + `tone`). `Liquidità`. `Tasse stimate {year}`, with `Da accantonare {eur(setAsideEur)}` and `TAX_NOTE` in `.hint`.
- Price grid (`.quote-grid`, tiles of at least 200 px): each tile shows `displayName` (or `symbol`), the muted symbol, `price(symbol, last)`, `pctSigned(changePct24h)` with ▲/▼ and `tone`, and `agg. {time(asOf)}`. `.MI` symbols add `ritardo ~15 min`. Sparkline: a `<canvas class="spark">` of `[...(q.spark ?? []), q.last]`. `.stale` when `q.stale` or `isStale(asOf, symbol ends with '/EUR' ? 120 : 1200)`, re-checked every 15 s. A tile links to `#/stime`. SSE `quote` updates the price, the change and `asOf`, and replaces the sparkline's last point. Empty: `Nessun titolo in osservazione: aggiungi una watchlist in Crypto o Azioni.`
- `Avvisi`: each `{ level, text, link }` gets the `alert-triangle` icon and `warn`/`loss`/`muted` by level, and `link` becomes an `<a>`. SSE `alert` prepends (deduplicated by `id`). Empty: `Nessun avviso.`
- `Diario (ultime righe)`: GET `/api/journal?limit=10`; each row shows `dateTime`, `label('journalKind')`, symbol and message. SSE `journal` prepends and keeps 10. Link `Apri il diario` → `#/diario`. Empty: `Il diario è vuoto.`

- [ ] **Step 5: Implement `views/stime.js`** (`title = 'Stime'`)
- Banner: the first child is a sticky `.banner-info` with `ESTIMATES_BANNER`. It renders before loading and stays through errors.
- Symbols: the ordered, de-duplicated union of the crypto watchlist, the stocks watchlist and the portfolio symbols, fetched with `Promise.allSettled` (all three failing → error box). None → `Nessun simbolo da stimare: aggiungi una watchlist in Crypto o Azioni.`
- Then GET `/api/estimates?symbols={encodeURIComponent(list.join(','))}` with a 60 s timeout. Symbols without an estimate → `Dati insufficienti per: {list}`.
- Crypto card (only if any symbol ends with `/EUR`): `Fear & Greed: {fearGreed} ({fearGreedLabel})`. `Halving: {monthsSinceHalving} mesi dall'ultimo (aprile 2024), circa {monthsToNextHalving} mesi al prossimo (atteso ~aprile 2028)`. `Funding rate: {pctSigned(fundingRate, 3)}`. Nulls show `—`.
- One card per estimate: header with symbol, `price`, and the dot `.light-green|yellow|red` with `label('light')`. `Sopra la media a 200 giorni` or `Sotto la media a 200 giorni`, plus `pendenza 20 g {pctSigned(sma200Slope20d)}`. Momentum: `1 mese / 3 mesi / 6 mesi / 12 mesi`. Indicators: `RSI 14 {num(rsi14, 0)}`, `ATR {pct(atrPct)}`, `Volatilità annua {pct(annualVol)}`, `Dal massimo {pct(drawdownFromMax)}`, `52 settimane {low52w} – {high52w}`. Ranges: `Tra 1 settimana` (`week`) and `Tra 1 mese` (`month`), each a `<canvas class="range">` plus `68%: {low68} – {high68} · 95%: {low95} – {high95}`. `explanations` as a `<ul>`. Null numbers → `—`. A card is `.stale` when its hud quote is stale.

- [ ] **Step 6: Styles** — append `.quote-grid`, `.quote-tile`, `.spark` (36 px tall), `.range` (18 px), `.chart` (280 px), `.chart-tip`, `.estimate-grid` (cards ≥ 320 px), `.light-green|yellow|red` dots (`--gain`/`--warn`/`--loss`) and a sticky `.banner-info`. Use only the Task 23 tokens.

- [ ] **Step 7: Run tests and the manual check**

Run: `.\tests\ui\run-ui-checks.ps1` → Expected: `# pass 12`, `# fail 0`. Run: the `UiAssetsTests` filter → Expected: PASS (3 tests). Then `dotnet test` → Expected: PASS.

Manual check: stop the engine and set the crypto watchlist `["BTC/EUR","ETH/EUR"]` and the stocks watchlist `["ENI.MI","AAPL"]` in `$env:TEMP\bm-ui\data\config.json`. Restart it as in Task 23 Step 11.
1. Pannello shows 5 KPIs (`—` where data is missing) and 4 tiles with sparklines. ENI.MI shows `ritardo ~15 min`. Prices move without a reload.
2. With Wi-Fi off or the cable unplugged for 3 min, the tiles dim and the stale banner appears; both recover afterwards.
3. Stime shows the exact banner text, the crypto card, and 4 cards with sharp range bars at both 100 % and 150 % Windows scaling.
4. The console shows no errors.

- [ ] **Step 8: Commit**

```powershell
git add src/BotMercati.Engine/wwwroot tests/ui/charts.test.mjs tests/BotMercati.Tests/Engine/UiAssetsTests.cs
git commit -m "feat(ui): Pannello and Stime views with DPI-aware canvas sparklines, range bars and line charts"
```

---

### Task 25: Views Crypto and Azioni, strategy editor

**Files:**
- Create: `src/BotMercati.Engine/wwwroot/strategy.js`
- Modify: `src/BotMercati.Engine/wwwroot/views/crypto.js`, `views/azioni.js` (replace the placeholders), `app.css` (append a `/* Crypto, Azioni */` section)
- Modify: `tests/BotMercati.Tests/Engine/UiAssetsTests.cs` (append `"strategy.js"` to `Modules`)
- Test: `tests/ui/strategy.test.mjs`

**Interfaces:**
- Consumes: all Task 23 modules. API: `/api/crypto/exchanges|connection|connection/test|balances|settings|orders|positions|live-eligibility|mode`, `/api/bot/remove-emergency-stops` 🔒, `/api/stocks/settings|portfolio|portfolio/{id}|portfolio/import|suggestions|suggestions/{id}/executed|suggestions/{id}/ignore|calendar`, `/api/notify`, `/api/notify/test`. The Task 18 check ids, the Task 19 CSV format, and the Task 21 error codes: `confirm_required` 400, `wrong_password` 401, `live_not_allowed` 422 with `checks`, `password_not_set` 409, `not_pending` 409.
- Produces: `strategy.js` (Task 26 uses it for the backtest form): `TREND_DEFAULTS`, `strategyToFields`, `fieldsToStrategy`, `parseSymbols`, `strategyEditor`, with the signatures in Contract additions.

- [ ] **Step 1: Write the failing test** — `tests/ui/strategy.test.mjs`, and append `"strategy.js"` to `UiAssetsTests.Modules`.
```js
import test from 'node:test';
import assert from 'node:assert/strict';
import { strategyToFields, fieldsToStrategy, parseSymbols } from '../../src/BotMercati.Engine/wwwroot/strategy.js';
const DEF = { kind: 'trend', trend: null, pac: null, rebalance: null };
test('untouched trend defaults are sent as null so the server default (and its ParamsHash) is used', () => {
  const f = strategyToFields(DEF);
  assert.equal(f.trend.riskPerTrade, '1'); assert.equal(f.trend.maxPositionWeight, '10'); assert.equal(f.trend.takeProfitR, '2; 3'); assert.equal(f.trend.takeProfitFraction, '1/3');
  assert.deepEqual(fieldsToStrategy('trend', f), { value: DEF, errors: [] });
});
test('edited trend params become an explicit object with fractions', () => {
  const f = strategyToFields(DEF); f.trend.riskPerTrade = '2'; f.trend.takeProfitR = '1,5; 3';
  const { value, errors } = fieldsToStrategy('trend', f);
  assert.deepEqual(errors, []); assert.equal(value.trend.riskPerTrade, 0.02); assert.deepEqual(value.trend.takeProfitR, [1.5, 3]);
  assert.equal(value.trend.smaLong, 200); assert.equal(value.trend.maxPositionWeight, 0.1); assert.equal(value.trend.takeProfitFraction, 1 / 3);
  assert.deepEqual(strategyToFields(value).trend, f.trend);
  f.trend.smaLong = '40'; f.trend.rsiPeriod = '1,5';
  assert.deepEqual(fieldsToStrategy('trend', f).errors, ['Periodo RSI: intero da 2 a 50', 'La media corta deve essere minore della media lunga']);
});
test('pac and rebalance validate', () => {
  assert.deepEqual(fieldsToStrategy('pac', { pac: { amountEur: '1.000', everyDays: '30' } }).value, { kind: 'pac', trend: null, pac: { amountEur: 1000, everyDays: 30 }, rebalance: null });
  assert.deepEqual(fieldsToStrategy('pac', { pac: { amountEur: '0', everyDays: '0' } }).errors, ['Importo PAC: deve essere maggiore di 0', 'Ogni quanti giorni: intero da 1 a 365']);
  const rb = { weights: [{ symbol: 'btc/eur', weight: '60' }, { symbol: 'ETH/EUR', weight: '40' }], absoluteBand: '5', relativeBand: '25' };
  assert.deepEqual(fieldsToStrategy('rebalance', { rebalance: rb }).value.rebalance, { targetWeights: { 'BTC/EUR': 0.6, 'ETH/EUR': 0.4 }, absoluteBand: 0.05, relativeBand: 0.25 });
  assert.deepEqual(fieldsToStrategy('rebalance', { rebalance: { ...rb, weights: [{ symbol: 'BTC/EUR', weight: '70' }] } }).errors, ['I pesi devono sommare 100% (ora 70%)']);
});
test('parseSymbols normalizes, dedupes and validates per market', () => {
  assert.deepEqual(parseSymbols(' btc/eur, ETH/EUR ;btc/eur ', 'crypto'), { symbols: ['BTC/EUR', 'ETH/EUR'], errors: [] });
  assert.deepEqual(parseSymbols('BTC/USDT', 'crypto').errors, ['BTC/USDT: solo coppie in EUR, es. BTC/EUR']);
  assert.deepEqual(parseSymbols('eni.mi aapl', 'stock'), { symbols: ['ENI.MI', 'AAPL'], errors: [] });
});
```

- [ ] **Step 2: Run to verify failure** — `.\tests\ui\run-ui-checks.ps1` → Expected: FAIL, `ERR_MODULE_NOT_FOUND` for `strategy.js`. The `UiAssetsTests` filter → Expected: FAIL (`strategy.js` 404).

- [ ] **Step 3: Implement `strategy.js`**
- `TREND_DEFAULTS` mirrors `TrendAtrParams`: `{ smaLong: 200, smaShort: 50, rsiPeriod: 14, rsiMaxEntry: 75, atrPeriod: 14, atrStopMultiplier: 3, momentumLookback: 126, riskPerTrade: 0.01, maxPositionWeight: 0.10, belowSmaSellFraction: 0.5, takeProfitR: [2, 3], takeProfitFraction: 1/3, emergencyStopFactor: 2 }`.
- Trend fields, in order. `pct` fields are shown ×100 and sent ÷100; ranges are inclusive.

  | key | label | type | range |
  |---|---|---|---|
  | smaLong | `Media lunga (giorni)` | int | 20–400 |
  | smaShort | `Media corta (giorni)` | int | 5–200 |
  | rsiPeriod | `Periodo RSI` | int | 2–50 |
  | rsiMaxEntry | `RSI massimo per entrare` | num | 50–100 |
  | atrPeriod | `Periodo ATR` | int | 2–50 |
  | atrStopMultiplier | `Stop a k × ATR` | num | 1–10 |
  | momentumLookback | `Momentum (giorni di Borsa)` | int | 20–300 |
  | riskPerTrade | `Rischio per operazione (% del budget)` | pct | 0,1–5 |
  | maxPositionWeight | `Peso massimo per posizione (%)` | pct | 1–100 |
  | belowSmaSellFraction | `Vendita sotto la media lunga (% della posizione)` | pct | 0–100 |
  | emergencyStopFactor | `Stop di emergenza (× distanza stop)` | num | 1,5–5 |

- `takeProfitR` is text such as `2; 3`: up to 3 increasing positive numbers, else `Prese di profitto (R): fino a 3 numeri crescenti, es. 2; 3`. `takeProfitFraction` is a select `1/2`, `1/3`, `1/4` → 0.5, 1/3, 0.25. Field errors: `{label}: intero da {min} a {max}` for int fields, `{label}: valore da {min} a {max}` otherwise (bounds via `inputNumber`). After them comes the cross-field error `La media corta deve essere minore della media lunga`. If every field string equals the defaults' string → `trend: null`. Explicit decimals (`0.1` vs `0.10m`) would change the server's `ParamsHash`, and the live gate's backtest check would then never match.
- PAC fields: `Importo PAC (€)` must be > 0, else `Importo PAC: deve essere maggiore di 0`. `Ogni quanti giorni` must be an integer from 1 to 365, else `Ogni quanti giorni: intero da 1 a 365`.
- Rebalance: rows `{ symbol (upper-cased), weight % }`. A bad row gives `Riga {n}: simbolo e peso maggiore di 0`. The weights must sum to 100 ± 0,01, else `I pesi devono sommare 100% (ora {inputNumber(sum)}%)`. `Banda assoluta (punti %)` defaults to 5 and `Banda relativa (%)` to 25, both sent as fractions.
- `parseSymbols(text, market)` splits on whitespace, `,` and `;`, upper-cases and removes duplicates. Crypto must match `^[A-Z0-9]{2,10}/EUR$`, else `{s}: solo coppie in EUR, es. BTC/EUR`. Stocks must match `^[A-Z0-9][A-Z0-9.\-]{0,14}$`, else `{s}: simbolo non valido, es. ENI.MI o AAPL`.
- `strategyEditor(cfg)`: a `Strategia` select (`label('strategy')`) switches the field group; number fields are `inputmode="decimal"` text inputs. Hint: `Una sola strategia per asset. Per la modalità REALE serve un backtest con la stessa strategia e gli stessi parametri.`

- [ ] **Step 4: Implement `views/crypto.js`** (`title = 'Crypto'`; one card per area, each loaded with `loadInto`)
- **Modalità**, paper: the checklist from `/api/crypto/live-eligibility`: ✔/✖, `label` and `detail`. `Attiva modalità REALE` is enabled only when `eligible`. It opens `openModal` with the title `Attivare la modalità REALE?` and the text `Il bot invierà ordini veri sull'exchange con i tuoi soldi, entro il budget e i limiti impostati. Il bot non preleva mai fondi. Dopo l'attivazione il bot resta fermo finché non premi Avvia bot.` Fields `Scrivi ATTIVA per confermare` and `Password dell'app`; `validate` requires exactly `ATTIVA`, else `Scrivi ATTIVA in maiuscolo.` Submit: POST `/api/crypto/mode { mode: 'live', confirm, password }` (quiet). Errors reopen the modal with a message: 400 → `Scrivi ATTIVA in maiuscolo.`; 401 `wrong_password` → `Password errata.`; 422 → `Requisiti non soddisfatti:` followed by the labels of the failing `body.checks`; 409 → the server message. Success → `toast('Modalità REALE attivata: il bot è fermo, premi Avvia bot per iniziare.', 'warn')` and `refreshStatus()`.
- **Modalità**, live: a `.banner-danger` `Modalità REALE attiva: gli ordini sono veri.` and a `Torna alla SIMULAZIONE` button (confirm `Il bot si ferma; gli stop di emergenza restano sull'exchange.`) that POSTs `{ mode: 'paper' }`.
- **Connessione:** Exchange select from `/api/crypto/exchanges`; a `!micaAuthorizedHint` option gets the suffix ` — non autorizzato in Italia`. Under the select: the exchange's `note` and `Verifica la licenza MiCA nel registro ESMA prima di depositare fondi.` Key fields are never prefilled and are cleared after every submit: `Chiave API`, placeholder `impostata (…{apiKeyLast4})` or `non impostata`. `Segreto` (password), placeholder `impostato` or `non impostato`. `Passphrase (solo se l'exchange la richiede)`. Checkbox `La chiave NON ha il permesso di prelievo`, prefilled from `noWithdrawAck`, with the hint `Crea la chiave con soli permessi di lettura e trading. Per cambiare questa conferma reinserisci le chiavi.`; `Salva chiavi`: key and secret are required (`Inserisci chiave e segreto.`), then `secured('PUT', '/api/crypto/connection', { exchangeId, apiKey, secret, passphrase: passphrase || null, noWithdrawAck }, { title: 'Salvare le chiavi API?', text: 'Le chiavi vengono cifrate su questo PC e non sono mai mostrate.' })`. `Test` → POST `/connection/test`, then show `ok` ✔/✖ with the `message`, `Scarto orologio {serverTimeSkewMs} ms` (`.loss` above 5000) and `balancesPreview`. Capabilities (from the test, else `connection.capabilities`): rows `ID ordine del cliente`, `Ordini stop-limit (stop di emergenza)`, `Coppie in EUR`, `Candele per richiesta: {n}`, `Storico dei propri eseguiti`. Without `stopLimit`, a `.warn` line: `Senza stop-limit gli stop di emergenza non sono possibili: le posizioni sono protette solo mentre NERV è acceso.`; `Ultimo test: {dateTime(lastTestAt)}` with ✔/✖.
- **Budget, watchlist e strategia:** `Budget del bot (€)` (`parseNumber`, ≥ 0), with the hint `Il bot usa solo questo budget. Le monete già sull'exchange non vengono toccate se non le assegni qui sotto.` Watchlist `.chips` with ×, plus an input and `Aggiungi` (`parseSymbols(…, 'crypto')`). `strategyEditor`. `Monete assegnate al bot` table: `Moneta`, `Quantità`, `Costo unitario (€)`, a remove button and `Aggiungi riga`. A cost of 0 shows `.warn` `Costo zero = tasse sull'intero incasso`. `Salva` → `secured('PUT', '/api/crypto/settings', …, { title: 'Salvare le regole crypto?', text: 'Cambiare strategia o limiti fa ripartire il conteggio dei 7 giorni di SIMULAZIONE.' })`. Each response `warnings[]` item → a `warn` toast.
- **Saldi:** `Asset`, `Quantità` (`qty`) and `Valore` (`eur`), then `Aggiornato {dateTime(asOf)}`. Empty: `Nessun saldo: collega l'exchange e premi Test.`
- **Posizioni:** Columns `Simbolo`, `Quantità`, `Prezzo medio`, `Ultimo`, `Valore`, `P&L` (`tone`), `Stop`, `Stop di emergenza`, `Strategia`, and a `SIM` badge when `isPaper`. A `.btn-danger` `Rimuovi stop di emergenza` → `secured('POST', '/api/bot/remove-emergency-stops', {}, { title: 'Rimuovere gli stop di emergenza?', text: "Le posizioni resteranno senza protezione sull'exchange quando NERV è spento." })` → `toast('{cancelled} stop di emergenza rimossi.')`. Empty: `Nessuna posizione aperta.`
- **Ordini:** Tabs `Aperti`/`Chiusi` → `?state=open|closed`. Columns `Creato`, `Simbolo`, `Lato`, `Quantità`, `Limite`, `Stop`, `Scopo` (`label('purpose')`), `Motivo`, `Stato` (`label('orderState')`), `SIM`. SSE `order` reloads orders, positions and balances (debounced 1 s). Empty: `Nessun ordine.`

- [ ] **Step 5: Implement `views/azioni.js`** (`title = 'Azioni'`)
- **Ordini suggeriti:** Tabs `In attesa`/`Eseguiti`/`Ignorati` → `?state=pending|executed|ignored`. Columns `Creato`, `Titolo`, `Lato`, `Quantità`, `Prezzo limite`, `Stop da impostare sul broker`, `Valido fino a`, `Motivo`, `Tasse stimate`, `Commissioni stimate`, and `Dato delle` (`time(dataAsOf)`, `.stale` if older than 1200 s). A footer reads `Tasse stimate: {TAX_NOTE}`. A pending row past `validUntil` gets `.muted` and `scaduto`. `Eseguito` opens `openModal`, title `Conferma esecuzione sul broker`: `Prezzo`, `Quantità` and `Commissioni (€)` are prefilled with `inputNumber(limitPrice)`, `inputNumber(quantity, 8)` and `inputNumber(feeEstimateEur, 2)`, and read back with `parseNumber`. Validation messages: `Prezzo non valido.` (≤ 0), `Quantità non valida.` (≤ 0), `Commissioni non valide.` (< 0). Submit: POST `…/executed { price, quantity, feesEur }`. `Ignora`: confirm `Ignorare questo ordine suggerito?`, then POST `…/ignore`. A 409 → `toast('Ordine già confermato o ignorato.', 'warn')` and a reload. SSE `suggestion` → reload the pending tab and `toast('Nuovo ordine suggerito: {label(side)} {symbol}')`. Empty: `Nessun ordine in attesa.`, `Nessun ordine eseguito.`, `Nessun ordine ignorato.`
- **Portafoglio:** Columns `Titolo`, `Quantità`, `Costo medio`, `Ultimo`, `Valore`, `P&L`, `Gestita dal bot` (checkbox) and `Dato delle`. A row is `.stale` when `stale`; `.MI` rows add `ritardo ~15 min`. Turning the checkbox on first asks for confirmation: `Il bot potrà suggerire vendite (stop, prese di profitto) per {symbol}.` Then PATCH `/api/stocks/portfolio/{id} { managedByBot }`; on failure the checkbox reverts. Empty: `Nessuna posizione: aggiungila a mano o importa un CSV.` Hint: `Le posizioni aggiunte o importate sono solo monitorate finché non attivi "Gestita dal bot".` Form `Aggiungi a mano`: fields `Titolo` (`parseSymbols(…, 'stock')`), `Quantità`, `Prezzo medio (€)`, `Data` (default `todayRome()`) and `Commissioni (€)` (default 0). Submit: POST `/api/stocks/portfolio { symbol, quantity, unitCostEur, date, feesEur }`. `Importa CSV`: `<input type=file accept=".csv,text/csv">`, sent as the File itself: `postRaw('/api/stocks/portfolio/import', file, 'text/csv')`. Raw bytes keep the server's Windows-1252 fallback working. Result: `Importati {imported} titoli.` plus a `Riga`/`Problema` table. Format help: `Simbolo;Quantità;Prezzo medio;Data;Commissioni` (`Data` and `Commissioni` are optional; separator `;` or `,`; Italian numbers such as `1.234,56`). Example: `ENI.MI;1.200;13,456;15/03/2025;2,95`.
- **Regole azioni:** Fields `Budget del bot (€)`, watchlist chips (`'stock'`), `strategyEditor` and `Regime fiscale` (`label('regime')`). `Salva` → `secured('PUT', '/api/stocks/settings', …, { title: 'Salvare le regole azioni?' })`.
- **Notifiche:** Telegram: `Attiva`, `Chat id`, and `Token del bot` (password type, never prefilled, placeholder `impostato` or `non impostato`). `Rimuovi token` sends `""`. Email: `Attiva`, `Server SMTP`, `Porta` (587), `Utente`, `Destinatario` and `Password SMTP` (same rules), with the hint `Per Gmail serve una "password per le app".`; `Salva` sends `{ telegram: { enabled, chatId }, email: { enabled, host, port, user, to }, telegramToken, smtpPassword }`. An empty secret field is sent as `null`, which leaves it unchanged. If either secret is non-null, use `secured('PUT', '/api/notify', …)`; otherwise use a plain `put`. `Invia prova` → POST `/api/notify/test` and show `Telegram: ✔/✖ {message}` and `Email: ✔/✖ {message}`. A `<details>` block `Come configurare Telegram`: `In Telegram apri @BotFather, invia /newbot e scegli un nome; il nome utente deve finire con "bot".`; `BotFather risponde con il token (es. 123456789:AA…): incollalo in "Token del bot".`; `Apri la chat con il tuo nuovo bot e premi Avvia.`; `Per il chat id scrivi a @userinfobot: risponde con il tuo "Id" (un numero). Incollalo in "Chat id".`; `Salva e premi "Invia prova": deve arrivare "Test Bot Mercati: notifiche Telegram attive."`; `Il bot risponde solo a questa chat. Comandi: /stato e /stop; sugli ordini suggeriti trovi i pulsanti Eseguito e Ignora. La modalità REALE e i limiti non si cambiano da Telegram.`
- **Borsa e calendario:** For each of `Borsa Italiana` and `NYSE`: the phase pill, `Prossima apertura {dateTime(nextOpen)}` and the next 5 holidays. `Ultimo giorno per vendere con regolamento nel {year}: Milano {date(lastMilanTradeDateThisYear)}, NYSE {date(lastNyseTradeDateThisYear)}`. `Milano: dati in ritardo di ~15 min.`

- [ ] **Step 6: Run tests and the manual check**

Run: `.\tests\ui\run-ui-checks.ps1` → Expected: `# pass 16`, `# fail 0`. Run: the `UiAssetsTests` filter → Expected: PASS (3 tests). Then `dotnet test` → Expected: PASS.

Manual check (engine as in Task 23 Step 11):
1. Crypto: the first save asks you to set the app password. Binance is marked `non autorizzato in Italia`. Save the keys `TEST-KEY-12345678`/`TEST-SECRET` and reload: the fields are empty and the placeholder shows `…5678`. `Test` fails with a message that contains neither value. 6 checklist rows appear in the Task 18 order, and `Attiva modalità REALE` is disabled. `BTC/USDT` is refused, and a budget of `1.000` is saved as 1000 (check in F12 Network).
2. Azioni: importing the rows `ENI.MI;10;13,5` / `ISP.MI;dieci;3,1` / `STLAM.MI;7;15` (after the header) gives `Importati 2 titoli.` plus an error for row 3. Both positions are unmanaged. `Invia prova` with nothing configured shows `Non configurato` twice.
3. The console shows no errors.

- [ ] **Step 7: Commit**

```powershell
git add src/BotMercati.Engine/wwwroot tests/ui/strategy.test.mjs tests/BotMercati.Tests/Engine/UiAssetsTests.cs
git commit -m "feat(ui): Crypto and Azioni views with live gate, key handling, strategy editor, CSV import and suggestions"
```

---

### Task 26: Views Simulazioni, Diario and Impostazioni

**Files:**
- Modify: `src/BotMercati.Engine/wwwroot/views/simulazioni.js`, `views/diario.js`, `views/impostazioni.js` (replace the placeholders), `app.css` (append a `/* Simulazioni, Diario, Impostazioni */` section)
- Test: `tests/ui/views.test.mjs`

**Interfaces:**
- Consumes: Task 23 modules; `equityChart` and `autoRedraw` (Task 24); `strategyEditor` and `parseSymbols` (Task 25). API: `/api/sim/backtest`, `/api/sim/backtests`, `/api/sim/backtests/{id}`, `/api/sim/paper/reset` 🔒, `/api/journal`, `/api/journal.csv`, `/api/settings/risk|tax` 🔒, `/api/tax/summary?year=`, `/api/settings/security|autostart|backup`, `/api/crypto/settings`, `/api/crypto/live-eligibility`, `/api/hud`, `/api/status`. The `RiskLimits` defaults and `TaxRates.FirstCryptoLossYear = 2023`.
- Produces: `views/impostazioni.js`: `RISK_DEFAULTS`, `riskToForm(limits)`, `formToRisk(fields) → { value, errors }`, `lossesFromForm(rows, currentYear) → { value, errors }`. `views/diario.js`: `journalQuery({ kind, from, to, limit }) → string`.

- [ ] **Step 1: Write the failing test** — `tests/ui/views.test.mjs`
```js
import test from 'node:test';
import assert from 'node:assert/strict';
import { RISK_DEFAULTS, riskToForm, formToRisk, lossesFromForm } from '../../src/BotMercati.Engine/wwwroot/views/impostazioni.js';
import { journalQuery } from '../../src/BotMercati.Engine/wwwroot/views/diario.js';
test('risk limits convert between fractions and the percent form', () => {
  assert.deepEqual(RISK_DEFAULTS, { maxPositionWeight: 0.10, maxCryptoShareOfWealth: 0.20, maxOrderEur: 500, maxOrdersPerDay: 10, dailyLossLimit: 0.03, maxDrawdown: 0.15,
    maxLimitOffset: 0.005, maxSpread: 0.01, anomalyMovePct: 0.08, anomalyWindowMinutes: 5, anomalyPauseMinutes: 30, maxDataAgeSeconds: 120, maxClockSkewMs: 5000 });
  const f = riskToForm(RISK_DEFAULTS);
  assert.equal(f.maxPositionWeight, '10'); assert.equal(f.maxLimitOffset, '0,5'); assert.equal(f.maxOrderEur, '500'); assert.equal(f.maxClockSkewMs, '5.000');
  assert.deepEqual(formToRisk(f), { value: { ...RISK_DEFAULTS }, errors: [] });
  assert.deepEqual(formToRisk({ ...f, maxOrderEur: 'abc', maxOrdersPerDay: '2,5' }).errors,
    ['Importo massimo per ordine (€): valore non valido', 'Ordini massimi al giorno: intero da 1 a 100']);
  assert.equal(formToRisk({ ...f, dailyLossLimit: '12,5' }).value.dailyLossLimit, 0.125);
});
test('opening losses: crypto only from 2023, usable until year + 4, positive amounts', () => {
  const r = lossesFromForm([{ basket: 'financial', yearRealized: '2022', remainingEur: '1.234,50' }, { basket: 'crypto', yearRealized: '2022', remainingEur: '100' },
    { basket: 'financial', yearRealized: '2021', remainingEur: '5' }, { basket: 'crypto', yearRealized: '2024', remainingEur: '0' }], 2026);
  assert.deepEqual(r.errors, ['Riga 2: le minusvalenze crypto valgono solo dal 2023', 'Riga 3: minusvalenza scaduta (utilizzabile fino al 2025)', 'Riga 4: importo non valido']);
  assert.deepEqual(r.value, [{ basket: 'financial', yearRealized: 2022, remainingEur: 1234.5 }]);
});
test('journal filters become a Rome-midnight UTC query', () => {
  assert.equal(journalQuery({ kind: 'order', from: '2026-11-30', to: '2026-11-30', limit: 200 }),
    '/api/journal?from=2026-11-29T23%3A00%3A00.000Z&to=2026-11-30T23%3A00%3A00.000Z&kind=order&limit=200');
  assert.equal(journalQuery({ kind: '', from: '', to: '', limit: 200 }), '/api/journal?limit=200');
  assert.equal(journalQuery({ kind: '', from: '', to: '2026-12-31', limit: 400 }), '/api/journal?to=2026-12-31T23%3A00%3A00.000Z&limit=400');
});
```

- [ ] **Step 2: Run to verify failure** — `.\tests\ui\run-ui-checks.ps1` → Expected: FAIL (`SyntaxError`: the requested module does not provide an export named `RISK_DEFAULTS`).

- [ ] **Step 3: Implement the pure helpers**
- `RISK_FIELDS`, in order. `pct` fields are shown ×100 and sent ÷100.

  | key | label | type | range |
  |---|---|---|---|
  | maxPositionWeight | `Peso massimo per posizione (% del budget)` | pct | 1–100 |
  | maxCryptoShareOfWealth | `Tetto crypto sul patrimonio dichiarato (%, solo avviso)` | pct | 1–100 |
  | maxOrderEur | `Importo massimo per ordine (€)` | num | 1–1.000.000 |
  | maxOrdersPerDay | `Ordini massimi al giorno` | int | 1–100 |
  | dailyLossLimit | `Perdita giornaliera massima (% del budget)` | pct | 0,1–50 |
  | maxDrawdown | `Drawdown massimo (% del budget)` | pct | 1–90 |
  | maxLimitOffset | `Scostamento massimo del prezzo limite (%)` | pct | 0,01–5 |
  | maxSpread | `Spread massimo (%)` | pct | 0,01–10 |
  | anomalyMovePct | `Movimento anomalo (%)` | pct | 1–50 |
  | anomalyWindowMinutes | `Finestra del movimento anomalo (minuti)` | int | 1–60 |
  | anomalyPauseMinutes | `Pausa dopo un movimento anomalo (minuti)` | int | 1–1440 |
  | maxDataAgeSeconds | `Età massima dei dati crypto (secondi)` | int | 10–3600 |
  | maxClockSkewMs | `Sfasamento massimo dell'orologio (ms)` | int | 100–60000 |

  Errors (bounds via `inputNumber`): a value `parseNumber` rejects → `{label}: valore non valido`. An `int` field out of range or not an integer → `{label}: intero da {min} a {max}`. Any other field out of range → `{label}: valore da {min} a {max}`.
- `lossesFromForm`: per row `n`, the first rule that fails wins: `Riga {n}: anno non valido` (not an integer); `Riga {n}: anno nel futuro` (after `currentYear`); `Riga {n}: le minusvalenze crypto valgono solo dal 2023` (crypto before 2023); `Riga {n}: minusvalenza scaduta (utilizzabile fino al {year+4})` (`year + 4 < currentYear`); `Riga {n}: importo non valido` (amount not > 0)

  Valid rows become `{ basket, yearRealized, remainingEur }` numbers.
- `journalQuery`: `URLSearchParams` in the order `from`, `to`, `kind`, `limit`. `from` = `romeMidnightUtc(from)`; `to` = `romeMidnightUtc(the day after to)`, computed via `Date.UTC(y, m-1, d+1)`. Empty values are omitted.

- [ ] **Step 4: Implement `views/simulazioni.js`** (`title = 'Simulazioni'`)
- **Backtest form:** fields: `Simboli`: prefilled with the crypto watchlist. `parseSymbols` uses `'crypto'` when every token ends with `/EUR`, else `'stock'`; 1–10 symbols, else `Da 1 a 10 simboli.`; `Dal` / `Al`: today − 3 years / `todayRome()`; `Dal` must be earlier, else `La data iniziale deve precedere quella finale.`; `Strategia`: `strategyEditor`, initialised from `/api/crypto/settings`, plus a `Usa la strategia crypto attuale` button. `Capitale iniziale (€)`: `10.000`, must be > 0. `Commissioni (%)` `0,25` (Bitvavo base taker fee, spec 18) and `Slippage (%)` `0,1`, both sent as fractions. `Applica le tasse italiane`: checked. `Regime`: `dichiarativo` for crypto, `amministrato` for stocks. `Dividi in periodo di prova (70%) e di verifica (30%)`: checked → `inSampleFraction` 0.7, else 1.0. `Avvia backtest` → POST `/api/sim/backtest` with a 180 s timeout. While it runs, the button is disabled and shows a spinner and `Calcolo in corso…`.
- **Risultati:** KPIs: `Rendimento annuo (CAGR)`, `Massimo drawdown`, `Sharpe`, `Operazioni vincenti`, `Capitale finale`. A `<canvas class="chart">` with `equityChart`. `splitIndex` = `floor(equity.length × inSampleFraction)` when the fraction is < 1. HTML legend: `Strategia` / `Compra e tieni`. Stats table: rows `CAGR`, `Massimo drawdown`, `Sharpe` (`num` 2), `Operazioni vincenti`, `Esposizione media`, `Numero di operazioni`, `Capitale finale`. Columns `Strategia`, `Compra e tieni`, and `Periodo di verifica` (only when `outOfSample` is set). Nulls → `—`. Warnings: `warnings[]` as `.banner-warn`, plus the fixed line `Risultati passati non garantiscono risultati futuri: evita di ottimizzare i parametri sul passato.`; `Tasse pagate: {eur(taxesPaidEur)}` + `TAX_NOTE`. Trades table `Data`, `Simbolo`, `Lato`, `Quantità`, `Prezzo`, `Commissione`, `Tasse`, `Motivo`: the first 200 rows, then `Mostra tutte ({n})`.
- **Storico:** `/api/sim/backtests` (`Data`, `Simboli`, `Strategia`, `CAGR`, `Max DD`). A row click loads `/api/sim/backtests/{id}` into Risultati. Empty: `Nessun backtest ancora: lanciane uno qui sopra.`
- **Paper trading:** The mode pill, `Bot {in funzione|fermo} dal {dateTime(startedAt)}`, and `Patrimonio simulato {eur(hud.portfolio.cryptoEur)}` (paper only). `Giorni di SIMULAZIONE validi per la modalità REALE: {paper7d.detail}`. `Azzera simulazione`: Field `Saldo virtuale iniziale (€)`, default `10.000`, must be > 0. Call `secured('POST', '/api/sim/paper/reset', { initialEur }, { title: 'Azzerare la simulazione?', text: 'Saldo, ordini e posizioni simulate vengono cancellati. Il conteggio dei 7 giorni riparte.' })`. Success → `toast('Simulazione azzerata.', 'success')` and `refreshStatus()`.

- [ ] **Step 5: Implement `views/diario.js`** (`title = 'Diario'`)
- Filters: `Tipo` (`Tutti` plus every `journalKind` label), `Dal` and `Al` dates, and an `Applica` button.
- Table: columns `Data` (`date` + `time`), `Tipo`, `Mercato` (`label('market')`), `Simbolo`, `Messaggio`. A row click toggles a `<pre>` with `JSON.stringify(data, null, 2)` (set via `textContent`). `Carica altri` raises `limit` by 200, up to 2000. SSE `journal` prepends matching rows while `Al` is empty. Empty: `Nessuna voce per questi filtri.`
- Export link: `<a class="btn" href="{downloadUrl('/api/journal.csv')}" download="diario-bot-mercati.csv">Esporta CSV (tutto il diario)</a>`, with the hint `Separatore ; e codifica UTF-8: si apre direttamente in Excel.`

- [ ] **Step 6: Implement `views/impostazioni.js`** (`title = 'Impostazioni'`)
- **Limiti di rischio:** The form is `riskToForm(GET /api/settings/risk)`. `Ripristina valori prudenti` loads `riskToForm(RISK_DEFAULTS)`. `Salva`: `formToRisk`, then `secured('PUT', '/api/settings/risk', value, { title: 'Salvare i limiti di rischio?', text: 'Cambiare i limiti fa ripartire il conteggio dei 7 giorni di SIMULAZIONE richiesti per la modalità REALE.' })`.
- **Fisco:** Regime selects `Crypto` and `Azioni`, and `Patrimonio totale dichiarato (€)` with the hint `Serve per l'avviso del tetto crypto (20%).`; `Minusvalenze iniziali (zainetto)` rows: `Cesto`, `Anno`, `Importo residuo (€)`, read-only `Utilizzabile fino al 31/12/{year+4}`, remove, and `Aggiungi riga`. `Salva`: `lossesFromForm(rows, Number(todayRome().slice(0, 4)))`, then `secured('PUT', '/api/settings/tax', { cryptoRegime, stocksRegime, openingLosses, declaredWealthEur }, { title: 'Salvare le impostazioni fiscali?' })`.
- **Riepilogo fiscale:** A year select (current and previous) → `/api/tax/summary?year=`. Figures: `Imposte stimate`, `Da accantonare`. `Bollo 0,2% stimato`, `Imposta crypto 0,2% (IC) stimata`. Losses table `Cesto`, `Anno`, `Residuo`, `Utilizzabile fino al`. Rows in `expiringThisYear` get `.warn` and `scade il 31/12/{year}`. Deadlines: `Ultimo giorno per vendere con regolamento nel {year}: Borsa Italiana {date(lastMilanTradeDate)}, NYSE {date(lastNyseTradeDate)}, crypto 31/12 (attenzione: l'exchange usa l'ora UTC).` Notes: the server `notes`, plus `TAX_NOTE` if missing, always visible.
- **Sicurezza:** password form with fields `Password attuale` (only when `passwordSet`), `Nuova password`, `Ripeti`. Validation messages: `Almeno 8 caratteri.`, `Le password non coincidono.` Then PUT `{ newPassword, currentPassword, lanEnabled }` (quiet). On 401 `wrong_password` show `Password attuale errata.`; on 422 `password_too_short` show `Almeno 8 caratteri.` On success clear the fields and show `toast('Password salvata.', 'success')`. Checkbox `Accesso da rete (telefono, altri PC)`, disabled with `Imposta prima una password.` while `!passwordSet`. Turning it on first asks `confirmModal({ title: "Attivare l'accesso da rete?", text: "La pagina sarà raggiungibile dagli altri dispositivi della rete con la password dell'app. Senza HTTPS la password viaggia in chiaro: senza HTTPS usa una VPN per collegarti da fuori casa." })`, then PUTs `{ lanEnabled }`. Always shown: `Indirizzo: http://<nome-del-PC>:{lanPort} · Si applica al prossimo riavvio del motore.`
- **Avvio automatico** (read-only): `Attività pianificata "BotMercati Engine": {registrata ✔|non registrata ✖} · stato {taskState} · ultimo avvio {dateTime(lastRunAt)}`. `Finestra all'accesso: {sì|no}`, with the hint `Si configura con install.ps1.`
- **Backup:** `Crea backup ora` → POST `/api/settings/backup` → `toast('Backup creato: {file}', 'success')`. Hint: `Cartella: %LOCALAPPDATA%\BotMercati\data\backups (ultimi 14 giornalieri).`
- **Informazioni:** `Bot Mercati {status.version}` and `Interfaccia solo locale su 127.0.0.1:8790 finché non attivi l'accesso da rete.`

- [ ] **Step 7: Run tests and the manual check**

Run: `.\tests\ui\run-ui-checks.ps1` → Expected: `# pass 19`, `# fail 0`. Run: the `UiAssetsTests` filter → Expected: PASS (3 tests). Then `dotnet test` → Expected: PASS.

Manual check (engine as in Task 23 Step 11):
1. Backtest of `BTC/EUR` over 3 years: the chart has 2 lines and the `Verifica` marker at 70 %; the stats table has 3 columns; the tax note is shown. The run appears in Storico, and the Crypto `backtest` check turns ✔.
2. Risk form: it shows `10`, `20`, `500`, `10`, `3`, `15`, `0,5`, `1`, `8`, `5`, `30`, `120`, `5.000`. A wrong password keeps the modal open with `Password errata.`; the right one saves.
3. Fisco: Opening loss `Crypto 2022` is refused with the row message. The tax summary shows `Stima, da verificare con un commercialista.`
4. The LAN modal shows the VPN warning. `Crea backup ora` toasts the file name.
5. Diario: filtering on `Ordine` shows only orders, and `Esporta CSV` opens in Excel in columns.
6. `Azzera simulazione` resets the paper portfolio.
7. The console shows no errors and no CSP violations.

- [ ] **Step 8: Commit**

```powershell
git add src/BotMercati.Engine/wwwroot tests/ui/views.test.mjs
git commit -m "feat(ui): Simulazioni, Diario and Impostazioni views with backtest charts, journal export and protected settings"
```

---

## Contract additions (part C)

```text
HTTP (Task 21 implements):
- GET /api/hud: each quotes[] item also has `spark: number[]` = last 30 completed daily closes, oldest first, from the candle cache
  (Repositories.Candles.Get(source, symbol, today - 45 d), source = crypto exchange id or "stocks"; filled by Tasks 17 and 19);
  [] when none. `changePct24h` = last / previous daily close - 1. SSE `quote` events do not need `spark`.
- Ratios are fractions in all JSON (0.0123 = 1,23 %): quotes[].changePct24h, Estimate mom1m..mom12m/atrPct/annualVol/
  drawdownFromMax/sma200Slope20d, PerformanceStats cagr/maxDrawdown/winRate/exposure, RiskLimits and StrategyConfig
  percentages. NaN doubles arrive as null.
Engine (Task 23 modifies EngineHost.cs from Tasks 12-13):
- UseStaticFiles with FileExtensionContentTypeProvider: .js/.mjs "text/javascript; charset=utf-8", .css "text/css; charset=utf-8",
  .svg "image/svg+xml"; OnPrepareResponse sets Cache-Control: no-cache.
New files: package.json (repo root), tests/ui/run-ui-checks.ps1, tests/ui/*.test.mjs, wwwroot/ui.js, wwwroot/strategy.js,
  tests/BotMercati.Tests/Engine/UiAssetsTests.cs (public static string[] Modules).
```
```js
// ES modules in src/BotMercati.Engine/wwwroot; only app.js has top-level side effects.
// format.js: DASH, TAX_NOTE, ESTIMATES_BANNER;
//   eur(v, d=2) eurSigned(v, d=2) num(v, d=2) qty(v) pct(fraction, d=1) pctSigned(fraction, d=1) inputNumber(v, maxD=4) price(symbol, v) -> string;
//   dateTime(v) date(v) time(v) todayRome(nowMs?) romeMidnightUtc('YYYY-MM-DD') ago(v, nowMs?) -> string;
//   isStale(asOf, maxAgeSec, nowMs?) -> boolean; parseNumber(text) -> number|null;
//   label(group, value) -> string; tone(v) -> 'gain'|'loss'|''; phaseTone(phase) -> 'gain'|'warn'|'muted'
// api.js: class ApiError extends Error { status; code; body };
//   request(method, path, body?, { timeoutMs=30000, quiet=false, signal, contentType }?) -> Promise<any>;
//   get/post/put/patch(path, body?, opts?); postRaw(path, blob, contentType, opts?);
//   secured(method, path, body, { title, text, confirmLabel }?) -> Promise<any|null>;
//   on(event, fn, signal?) -> unsubscribe  (status|quote|alert|journal|order|suggestion|connection|reconnect);
//   startStream(); backoffMs(attempt); streamUrl(token); downloadUrl(path, token=token()); token(); refreshStatus(); currentStatus()
// ui.js: h(tag, props?, ...children); toast(text, level='info');
//   openModal({ title, text, body, fields, actions, validate, error }) -> Promise<{ action, values }|null>;
//   confirmModal({ title, text, confirmLabel, danger }) -> Promise<boolean>; card(title, { actions, cls }?) -> { el, body };
//   loadInto(target, fetcher, render, { isEmpty, emptyText, signal }); table(columns, rows, { emptyText, rowClass }?);
//   field(label, control, hint?); textInput(opts); select(options, value); checkbox(label, checked); tabs(items, active, onChange);
//   setStale(el, stale); errorList(messages)
// icons.js: ICONS; icon(name, size=20) -> SVGElement
// charts.js: segments(values); extent(seriesList); linear(domain, range); rangeLayout(range, last, width, inset=0);
//   setupCanvas(canvas) -> { ctx, width, height }; autoRedraw(canvas, draw, signal); sparkline(canvas, values);
//   rangeBar(canvas, range, last); lineChart(canvas, { times, series: [{ label, values, color, dashed }], yFormat, splitIndex });
//   equityChart(canvas, points, { splitIndex }?)
// strategy.js: TREND_DEFAULTS; strategyToFields(cfg); fieldsToStrategy(kind, fields) -> { value, errors };
//   parseSymbols(text, 'crypto'|'stock') -> { symbols, errors }; strategyEditor(cfg) -> { el, read() -> { value, errors } }
// views/*.js: export const title; export function mount(root, { signal })
//   views/impostazioni.js also RISK_DEFAULTS, riskToForm, formToRisk, lossesFromForm; views/diario.js also journalQuery
```

### Task 27: Desktop app (tray, WebView2 window, EngineSupervisor watchdog, icon)

**Files:**
- Create: `src/BotMercati.Desktop/BotMercati.Desktop.csproj`, `Program.cs`, `TrayApp.cs`, `MainWindow.cs`, `EngineSupervisor.cs` (`RestartBackoff`, `EngineTaskState`, `SupervisorAction`, `SupervisorPolicy`, `EngineSupervisor`), `ScheduledTaskProbe.cs` (`IScheduledTaskProbe`, `ScheduledTaskProbe`), `EngineClient.cs` (`EngineClient`, `EngineStatus`, `PendingSuggestion`), `TrayText.cs`, `NavigationPolicy.cs` (`NavigationVerdict`, `NavigationPolicy`), `DesktopPaths.cs` (`DesktopPaths`, `DesktopLog`), `botmercati.ico` (all under `src/BotMercati.Desktop/`); `make_icon.ps1`
- Modify: `BotMercati.sln`, `tests/BotMercati.Tests/BotMercati.Tests.csproj`, `src/BotMercati.Engine/Api/EndpointsBot.cs` (new route `POST /api/engine/shutdown`)
- Test: `tests/BotMercati.Tests/Desktop/RepoFiles.cs`, `Desktop/SupervisorPolicyTests.cs`, `Desktop/DesktopLogicTests.cs`, `Desktop/IconFileTests.cs`, `tests/BotMercati.Tests/Engine/EngineShutdownTests.cs`

**Interfaces:**
- Consumes: `IClock`, `SystemClock`, `FakeClock` (Task 1); `ItalianNumber` formatting rules (Task 1, reproduced in `TrayText`); HTTP `/api/health`, `/api/status` (`mode`, `running`, `halted`, `haltReason`), `/api/bot/start`, `/api/bot/stop`, `/api/stocks/suggestions?state=pending` (Task 21); the `<meta name="bm-token" content="…">` that Task 13 injects into `/` for loopback clients, and its rules (`X-BM-Token`, `Origin == "http://" + Host` on POST); `EngineOptions` `--headless` (Task 12); `Journal`, `Repositories`, `BotRunner.StopAsync → MarkCleanShutdown` (Tasks 17, 22); test support `EngineTestHost`, `FakeHttpHandler` (part B1).
- Produces: namespace `BotMercati.Desktop` types listed in "Contract additions (part D)"; route `POST /api/engine/shutdown`; desktop argument `--tray`; named event `BotMercati.Desktop.Show`; test helper `RepoFiles.Path(params string[])` (namespace `BotMercati.Tests.Desktop`, reused by Task 28).
- Token decision: the desktop reads the session token from the `bm-token` meta of `GET http://127.0.0.1:8790/` and re-reads it once after any 401 (the engine makes a new token at every start). No token file: the engine already serves the token to every loopback client, so a file would add a second copy at rest without narrowing who can read it, and it works unchanged when the engine runs in session 0 under the scheduled task.

- [ ] **Step 1: Create the Desktop project and wire references**

```powershell
dotnet new winforms -o src/BotMercati.Desktop -f net8.0
Remove-Item src/BotMercati.Desktop/Form1*.cs
dotnet sln add src/BotMercati.Desktop/BotMercati.Desktop.csproj
dotnet add src/BotMercati.Desktop reference src/BotMercati.Core
dotnet add src/BotMercati.Desktop package Microsoft.Web.WebView2 --version 1.0.2903.40
dotnet add tests/BotMercati.Tests reference src/BotMercati.Desktop
```
- Desktop csproj: `OutputType` `WinExe`, `TargetFramework` `net8.0-windows`, `UseWindowsForms` true, `RootNamespace`/`AssemblyName` `BotMercati.Desktop`, `Version` `0.1.0`, `ApplicationIcon` `botmercati.ico`, `ApplicationHighDpiMode` `PerMonitorV2`, `<InternalsVisibleTo Include="BotMercati.Tests" />`, `<EmbeddedResource Include="botmercati.ico" LogicalName="BotMercati.Desktop.botmercati.ico" />`; delete the template's `Nullable`/`ImplicitUsings` lines (Directory.Build.props has them). With WinForms implicit usings, always write `System.Windows.Forms.Timer` (plain `Timer` is ambiguous).
- Tests csproj: `<UseWindowsForms>true</UseWindowsForms>` (runtimeconfig must include the WindowsDesktop framework) plus `<ItemGroup><Using Remove="System.Windows.Forms" /><Using Remove="System.Drawing" /></ItemGroup>` so existing test files keep compiling without new ambiguities.
- Overwrite the template `Program.cs` with a stub `internal static class Program { [STAThread] static void Main(string[] args) { } }` so the WinExe builds until Step 9 fills it.
- If NuGet does not list WebView2 `1.0.2903.40`, use the newest stable `1.0.x` from `dotnet package search Microsoft.Web.WebView2 --exact-match` that is at least two weeks old.

- [ ] **Step 2: Generate the icon with `make_icon.ps1`**

Windows PowerShell 5.1 script, `Add-Type -AssemblyName System.Drawing`, writes `src\BotMercati.Desktop\botmercati.ico`. For each size S in 16, 32, 48, 256: `Bitmap(S, S, Format32bppArgb)`, transparent, `SmoothingMode.AntiAlias`, `PixelOffsetMode.HighQuality`; geometry in fractions of S:
- Frame: rounded square over the whole canvas (inset 0.5 px), radius 0.22·S, `LinearGradientBrush` (0,0)→(S,S) with `InterpolationColors` `#4f46e5`@0, `#9333ea`@0.5, `#22d3ee`@1.
- Background: rounded square inset `f = max(1.5, 0.07·S)` px, radius `0.22·S − f`, `#050507`.
- White candlestick glyph: three bodies of width 0.12·S centred at x = 0.32, 0.50, 0.68; body y ranges 0.50–0.70, 0.38–0.62, 0.28–0.50; wicks of width `max(1, 0.025·S)` reaching 0.07·S above and below each body (no wicks at S = 16).
- Cyan dot `#22d3ee`, centre (0.80, 0.20), radius `max(1.5, 0.06·S)`.

ICO layout: `ICONDIR` (reserved 0, type 1, count 4) + four 16-byte `ICONDIRENTRY` in the order 16, 32, 48, 256 (width/height byte 0 means 256, colorCount 0, planes 1, bitCount 32, bytesInRes, imageOffset). Sizes 16/32/48 are 32-bpp DIBs: `BITMAPINFOHEADER` (40 bytes, biHeight = 2·S, BI_RGB), BGRA rows bottom-up from `LockBits`, then an all-zero AND mask of S rows × `ceil(S/32)·4` bytes. Size 256 is the PNG from `Bitmap.Save(stream, ImageFormat.Png)`. The script ends by loading `[System.Drawing.Icon]::new($path, 16, 16)` and printing `Icona creata: <path>`.

Run: `powershell -NoProfile -ExecutionPolicy Bypass -File .\make_icon.ps1` → Expected: `Icona creata: …\botmercati.ico`; open it in Explorer to eyeball the 256 px frame.

- [ ] **Step 3: Write the failing tests**

All Desktop test files: `namespace BotMercati.Tests.Desktop;` with `using BotMercati.Desktop; using BotMercati.Core.Time; using BotMercati.Tests.Engine; using System.Net;`.

`RepoFiles.cs`: `public static class RepoFiles { public static string Path(params string[] parts) }` walks up from `AppContext.BaseDirectory` to the first directory containing `BotMercati.sln` (none → `InvalidOperationException("BotMercati.sln non trovato")`) and combines `parts` (write `System.IO.Path.Combine` in full: the method name hides the type).

`SupervisorPolicyTests.cs`:
```csharp
public class SupervisorPolicyTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 1, 7, 0, 0, TimeSpan.Zero);
    const EngineTaskState NoTask = EngineTaskState.NotRegistered;
    // advances 1 s per check; returns the seconds since T0 at which OnCheck returned `want`
    static int[] Tick(SupervisorPolicy p, FakeClock c, int seconds, Func<(bool Healthy, EngineTaskState Task, bool Own)> state, SupervisorAction want)
    {
        var hits = new List<int>();
        for (var i = 0; i < seconds; i++)
        {
            c.Advance(TimeSpan.FromSeconds(1)); var s = state();
            if (p.OnCheck(s.Healthy, s.Task, s.Own) == want) hits.Add((int)(c.UtcNow - T0).TotalSeconds);
        }
        return hits.ToArray();
    }
    [Fact] public void Backoff_1_2_5_30_ThenEvery60s() =>
        Assert.Equal(new[] { 1, 2, 5, 30, 60, 60 }, new[] { 0, 1, 2, 3, 4, 50 }.Select(i => (int)RestartBackoff.Delay(i).TotalSeconds));
    [Fact] public void EngineDown_NoTask_StartsProcessOnBackoffSchedule()
    {
        var c = new FakeClock(T0); var p = new SupervisorPolicy(c);
        Assert.Equal(SupervisorAction.None, p.OnCheck(false, NoTask, false));                     // outage seen at t=0
        Assert.Equal(TimeSpan.FromSeconds(1), p.NextCheckIn());
        Assert.Equal(new[] { 1, 3, 8, 38, 98, 158 }, Tick(p, c, 200, () => (false, NoTask, false), SupervisorAction.StartProcess));
        Assert.Equal(6, p.Attempts);
    }
    [Fact] public void TaskRunning_NeverStarts_TaskReady_RunsTask_OtherStates_StartProcess()
    {
        var c = new FakeClock(T0); var p = new SupervisorPolicy(c);
        p.OnCheck(false, EngineTaskState.Running, false);
        Assert.Empty(Tick(p, c, 300, () => (false, EngineTaskState.Running, false), SupervisorAction.StartProcess));
        Assert.Equal(0, p.Attempts);
        Assert.Equal(new[] { 301 }, Tick(p, c, 1, () => (false, EngineTaskState.Ready, false), SupervisorAction.StartTask));
        foreach (var st in new[] { EngineTaskState.Disabled, EngineTaskState.Unknown })
        {
            var c2 = new FakeClock(T0); var p2 = new SupervisorPolicy(c2);
            p2.OnCheck(false, st, false);
            Assert.Equal(new[] { 1 }, Tick(p2, c2, 1, () => (false, st, false), SupervisorAction.StartProcess));
        }
    }
    [Fact] public void OwnProcessStillBooting_Waits_ThenRetriesWhenItDies()
    {
        var c = new FakeClock(T0); var p = new SupervisorPolicy(c);
        p.OnCheck(false, NoTask, false);
        Assert.Equal(new[] { 1 }, Tick(p, c, 1, () => (false, NoTask, false), SupervisorAction.StartProcess));
        Assert.Empty(Tick(p, c, 20, () => (false, NoTask, true), SupervisorAction.StartProcess));    // t=2..21 alive, not yet healthy
        Assert.Equal(new[] { 22 }, Tick(p, c, 1, () => (false, NoTask, false), SupervisorAction.StartProcess));
    }
    [Fact] public void Backoff_ResetsOnlyAfterFiveHealthyMinutes()
    {
        var c = new FakeClock(T0); var p = new SupervisorPolicy(c);
        p.OnCheck(false, NoTask, false);
        Assert.Equal(new[] { 1, 3, 8 }, Tick(p, c, 8, () => (false, NoTask, false), SupervisorAction.StartProcess));
        Assert.Empty(Tick(p, c, 60, () => (true, NoTask, false), SupervisorAction.StartProcess));    // t=9..68: healthy 1 min, no reset
        Assert.Equal(TimeSpan.FromSeconds(5), p.NextCheckIn());
        Assert.Equal(new[] { 99 }, Tick(p, c, 40, () => (false, NoTask, false), SupervisorAction.StartProcess)); // outage at 69, 4th attempt +30 s
        Assert.Empty(Tick(p, c, 301, () => (true, NoTask, false), SupervisorAction.StartProcess));   // t=109..409: stable 5 min → reset
        Assert.Equal(0, p.Attempts);
        Assert.Equal(new[] { 411 }, Tick(p, c, 3, () => (false, NoTask, false), SupervisorAction.StartProcess));
    }
}
```
`DesktopLogicTests.cs`:
```csharp
public class NavigationPolicyTests
{
    [Theory]
    [InlineData("http://127.0.0.1:8790/", NavigationVerdict.Allow)]
    [InlineData("http://127.0.0.1:8790/#/crypto", NavigationVerdict.Allow)]
    [InlineData("http://127.0.0.1:8790/api/journal.csv?token=ab", NavigationVerdict.Allow)]
    [InlineData("https://registers.esma.europa.eu/publication/", NavigationVerdict.OpenExternal)]
    [InlineData("http://127.0.0.1:8790@evil.example/", NavigationVerdict.OpenExternal)]
    [InlineData("http://127.0.0.1.evil.example:8790/", NavigationVerdict.OpenExternal)]
    [InlineData("https://127.0.0.1:8790/", NavigationVerdict.OpenExternal)]
    [InlineData("http://localhost:8790/", NavigationVerdict.OpenExternal)]
    [InlineData("http://127.0.0.1:8791/", NavigationVerdict.OpenExternal)]
    [InlineData("file:///C:/Windows/win.ini", NavigationVerdict.Block)]
    [InlineData("javascript:alert(1)", NavigationVerdict.Block)]
    [InlineData("ms-settings:windowsupdate", NavigationVerdict.Block)]
    [InlineData("non un indirizzo", NavigationVerdict.Block)]
    [InlineData(null, NavigationVerdict.Block)]
    public void Classify(string? uri, NavigationVerdict expected) => Assert.Equal(expected, NavigationPolicy.Classify(uri));
}
public class DesktopPathsTests
{
    [Fact] public void Home_SameRuleAsEngine()
    {
        Assert.Equal(@"D:\bm", DesktopPaths.ResolveHome(@"D:\bm", @"C:\Users\SHC\AppData\Local"));
        Assert.Equal(@"C:\Users\SHC\AppData\Local\BotMercati", DesktopPaths.ResolveHome(" ", @"C:\Users\SHC\AppData\Local"));
    }
}
public class TrayTextTests
{
    static EngineStatus S(string mode = "paper", bool running = true, bool halted = false, string? reason = null) => new(mode, running, halted, reason);
    static PendingSuggestion P(long id) => new(id, "ENI.MI", "buy", 10m, 14.025m);
    [Fact] public void Tooltip_ItalianStates()
    {
        Assert.Equal("Bot Mercati — motore non raggiungibile", TrayText.Tooltip(null));
        Assert.Equal("Bot Mercati — SIMULAZIONE — attivo", TrayText.Tooltip(S()));
        Assert.Equal("Bot Mercati — REALE — fermo", TrayText.Tooltip(S("live", running: false)));
        Assert.Equal("Bot Mercati — SIMULAZIONE — bloccato", TrayText.Tooltip(S(halted: true)));
    }
    [Fact] public void HaltBalloon_OnFirstSightOrTransitionOnly()
    {
        Assert.Equal("Bot bloccato: perdita giornaliera oltre il limite. Lo sblocco si fa solo dall'app.",
            TrayText.HaltBalloon(S(), S(halted: true, reason: "perdita giornaliera oltre il limite")));
        Assert.Equal("Bot bloccato: limite di rischio raggiunto. Lo sblocco si fa solo dall'app.", TrayText.HaltBalloon(null, S(halted: true)));
        Assert.Null(TrayText.HaltBalloon(S(halted: true), S(halted: true)));
        Assert.Null(TrayText.HaltBalloon(S(), S()));
    }
    [Fact] public void Suggestions_BaselineThenOnlyNewIds_ItalianText()
    {
        var (first, max) = TrayText.NewSuggestions(null, [P(3), P(5)]);
        Assert.Empty(first); Assert.Equal(5, max);
        Assert.Equal(0, TrayText.NewSuggestions(null, []).MaxId);
        var (next, max2) = TrayText.NewSuggestions(5, [P(5), P(7)]);
        Assert.Equal(7, Assert.Single(next).Id); Assert.Equal(7, max2);
        Assert.Equal(7, TrayText.NewSuggestions(7, []).MaxId);
        Assert.Equal("Acquista 10 ENI.MI con limite 14,025 €: eseguilo sul broker e confermalo.", TrayText.SuggestionBalloon(P(7)));
        Assert.Equal("Vendi 2,5 AAPL con limite 1.190,50 USD: eseguilo sul broker e confermalo.", TrayText.SuggestionBalloon(new(8, "AAPL", "sell", 2.5m, 1190.5m)));
    }
}
public class EngineClientTests
{
    static readonly string TokA = new('a', 64), TokB = new('b', 64);
    static string Index(string t) => $"<!doctype html><html lang=\"it\"><head><meta name=\"bm-token\" content=\"{t}\"><title>Bot Mercati</title></head></html>";
    [Fact] public void ExtractToken_Only64Hex()
    {
        Assert.Equal(TokA, EngineClient.ExtractToken(Index(TokA)));
        Assert.Null(EngineClient.ExtractToken(Index("")));                                          // what LAN clients get
        Assert.Null(EngineClient.ExtractToken("<html><head></head></html>"));
    }
    [Fact] public async Task Status_ReadsTokenFromIndex_RefetchesOnceAfter401()
    {
        var served = new Queue<string>([TokA, TokB]);                                              // engine restarted: A is stale
        var h = new FakeHttpHandler(r => r.RequestUri!.AbsolutePath switch
        {
            "/" => FakeHttpHandler.Text(Index(served.Dequeue())),
            "/api/status" when r.Headers.TryGetValues("X-BM-Token", out var v) && v.Single() == TokB =>
                FakeHttpHandler.Text("{\"mode\":\"paper\",\"running\":true,\"halted\":false,\"haltReason\":null,\"version\":\"0.1.0\"}"),
            _ => FakeHttpHandler.Text("{\"error\":\"unauthorized\"}", HttpStatusCode.Unauthorized),
        });
        var c = new EngineClient(h);
        Assert.Equal(new EngineStatus("paper", true, false, null), await c.GetStatusAsync(default));
        Assert.Equal(new[] { "/", "/api/status", "/", "/api/status" }, h.Requests.Select(r => r.RequestUri!.AbsolutePath));
        await c.GetStatusAsync(default);
        Assert.Equal(5, h.Requests.Count);                                                          // token cached
    }
    [Fact] public async Task Posts_CarryTokenAndOrigin_FailuresNeverThrow()
    {
        var h = new FakeHttpHandler(r => FakeHttpHandler.Text(r.RequestUri!.AbsolutePath == "/" ? Index(TokA) : "{\"ok\":true}"));
        var c = new EngineClient(h);
        Assert.True(await c.StopBotAsync(default));
        var post = h.Requests.Last();
        Assert.Equal((HttpMethod.Post, "/api/bot/stop"), (post.Method, post.RequestUri!.AbsolutePath));
        Assert.Equal("http://127.0.0.1:8790", post.Headers.GetValues("Origin").Single());
        Assert.Equal(TokA, post.Headers.GetValues("X-BM-Token").Single());
        Assert.True(await c.IsHealthyAsync(default));
        h.Respond = _ => throw new HttpRequestException("Connessione rifiutata");
        Assert.False(await c.IsHealthyAsync(default));
        Assert.Null(await c.GetStatusAsync(default));
        Assert.Null(await c.GetPendingSuggestionsAsync(default));
        Assert.False(await c.StartBotAsync(default));
    }
}
```
`IconFileTests.cs`:
```csharp
public class IconFileTests
{
    [Fact] public void Ico_HasSizes16_32_48_256_At32bpp_256IsPng()
    {
        var b = File.ReadAllBytes(RepoFiles.Path("src", "BotMercati.Desktop", "botmercati.ico"));
        Assert.Equal((0, 1, 4), ((int)BitConverter.ToUInt16(b, 0), (int)BitConverter.ToUInt16(b, 2), (int)BitConverter.ToUInt16(b, 4)));
        Assert.Equal(new[] { 16, 32, 48, 256 }, Enumerable.Range(0, 4).Select(i => b[6 + 16 * i] == 0 ? 256 : b[6 + 16 * i]));
        Assert.All(Enumerable.Range(0, 4), i => Assert.Equal(32, (int)BitConverter.ToUInt16(b, 6 + 16 * i + 6)));
        var png = BitConverter.ToInt32(b, 6 + 16 * 3 + 12);
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, b[png..(png + 4)]);
    }
}
```
`tests/BotMercati.Tests/Engine/EngineShutdownTests.cs` (namespace `BotMercati.Tests.Engine`; usings `System.Net`, `BotMercati.Engine.Data`, `Microsoft.Extensions.DependencyInjection`):
```csharp
public class EngineShutdownTests
{
    [Fact] public async Task Shutdown_FromLoopbackWithToken_StopsHostGracefully()
    {
        await using var h = await EngineTestHost.StartAsync();
        Assert.Equal(HttpStatusCode.Accepted, (await h.Client.SendAsync(h.Req(HttpMethod.Post, "/api/engine/shutdown"))).StatusCode);
        Assert.True(h.App.Lifetime.ApplicationStopping.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
        Assert.Contains(h.App.Services.GetRequiredService<Repositories>().Journal.Query(kind: "manual"),
            e => e.Message == "Arresto del motore richiesto dall'app desktop");
    }
    [Fact] public async Task Shutdown_RequiresTokenOriginAndLoopback()
    {
        await using var h = await EngineTestHost.StartAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Client.SendAsync(h.Req(HttpMethod.Post, "/api/engine/shutdown", withToken: false))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.SendAsync(h.Req(HttpMethod.Post, "/api/engine/shutdown", origin: null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Client.SendAsync(h.Req(HttpMethod.Post, "/api/engine/shutdown", remoteIp: "192.168.1.50"))).StatusCode);
        await Task.Delay(500);
        Assert.False(h.App.Lifetime.ApplicationStopping.IsCancellationRequested);
    }
}
```

- [ ] **Step 4: Run the tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~BotMercati.Tests.Desktop|FullyQualifiedName~EngineShutdownTests"`
Expected: FAIL — build error CS0246 (`SupervisorPolicy`, `EngineClient`, `TrayText`, `NavigationPolicy`, … not found).

- [ ] **Step 5: Implement the pure logic (`DesktopPaths.cs`, `EngineSupervisor.cs` policy part, `NavigationPolicy.cs`, `TrayText.cs`)**

- `DesktopPaths.ResolveHome`: identical rule to `AppPaths.ResolveHome` (trimmed non-blank env value, else `localAppData\BotMercati`). `Home` reads `BOTMERCATI_HOME` on each access; `WebView2 = Home\webview2`; `Logs = Home\data\logs`; `EngineExe` = env `BOTMERCATI_ENGINE_EXE` when non-blank (dev only), else `AppContext.BaseDirectory\BotMercati.Engine.exe`. `DesktopLog.Write(string line)` appends `"{UTC yyyy-MM-ddTHH:mm:ssZ} {line}"` to `Logs\desktop-yyyyMMdd.log` (UTC date), creating the folder, swallowing `IOException`/`UnauthorizedAccessException`. Nothing logs the token.
- `RestartBackoff.Delay(int attemptsSoFar)`: 0→1 s, 1→2 s, 2→5 s, 3→30 s, ≥4→60 s.
- `SupervisorPolicy(IClock clock)`; constants `CheckInterval = 5 s`, `StableAfter = 5 min`; state `Attempts`, `_nextAttemptAt` (null = no outage in progress), `_healthySince`. `OnCheck(healthy, task, ownProcessAlive)` in this order:
  1. healthy → `_nextAttemptAt = null`; `_healthySince ??= now`; `now − _healthySince ≥ StableAfter` → `Attempts = 0`; return `None`.
  2. `_healthySince = null`; `_nextAttemptAt ??= now + Delay(Attempts)` (that first sighting returns `None`).
  3. `task == Running` → `None` (the scheduled task owns the engine; never start a second one).
  4. `ownProcessAlive` → `None` (our engine is still booting).
  5. `now < _nextAttemptAt` → `None`.
  6. `Attempts++`, `_nextAttemptAt = now + Delay(Attempts)`; return `StartTask` when `task == Ready`, else `StartProcess` (`NotRegistered`, `Unknown`, `Disabled`).
  `NextCheckIn()`: no outage → `CheckInterval`; else `clamp(_nextAttemptAt − now, 1 s, 5 s)`.
- `NavigationPolicy.Classify(uri)`: `Uri.TryCreate(uri, UriKind.Absolute)` fails → `Block`; scheme `http`, `Host == "127.0.0.1"`, `Port == 8790`, empty `UserInfo` → `Allow`; any other `http`/`https` → `OpenExternal`; everything else → `Block`.
- `TrayText`: mode label `paper` → `SIMULAZIONE`, `live` → `REALE`; state `bloccato` if halted, else `attivo`/`fermo`; `Tooltip` joins `"Bot Mercati — {mode} — {state}"` and cuts to 63 chars (NotifyIcon limit). `HaltBalloon(previous, current)`: text of the test when `current.Halted && previous is not { Halted: true }`, reason default `"limite di rischio raggiunto"`; titles are constants `HaltTitle = "Bot Mercati — blocco di rischio"`, `SuggestionTitle = "Bot Mercati — nuovo ordine suggerito"`. `NewSuggestions(lastSeenMaxId, pending)`: `null` → baseline (no new, `MaxId = max id or 0`); else ids > last seen, `MaxId = max(last seen, ids)`. `SuggestionBalloon`: `"{Acquista|Vendi} {qty} {symbol} con limite {price} {€|USD}: eseguilo sul broker e confermalo."`, numbers with a private `NumberFormatInfo` (`,` decimal, `.` group, sizes [3]): quantity `#,##0.########`, price `#,##0.00#`; `€` for `.MI` symbols, `USD` otherwise.

- [ ] **Step 6: Implement `EngineClient.cs`**

`EngineClient(HttpMessageHandler handler)`: one `HttpClient(handler, disposeHandler: false) { BaseAddress = new(BaseUrl), Timeout = 5 s }`; production passes `new SocketsHttpHandler { UseProxy = false }`. Records: `EngineStatus(string Mode, bool Running, bool Halted, string? HaltReason)`, `PendingSuggestion(long Id, string Symbol, string Side, decimal Quantity, decimal LimitPrice)`, deserialized with `JsonSerializerDefaults.Web` (extra fields ignored).
- `ExtractToken`: regex `<meta name="bm-token" content="([0-9a-f]{64})">`, else null.
- Authenticated calls go through one private `SendAsync(method, path)`: token null → GET `/` and extract; send with `X-BM-Token` (POST also `Origin: http://127.0.0.1:8790`); a 401 → drop the token, re-read `/` once, resend once. Any exception or non-2xx → `null`/`false` (never throws except `OperationCanceledException` for the caller's token).
- `IsHealthyAsync`: GET `/api/health` with a 3 s linked timeout, 2xx and JSON `ok == true`. `GetStatusAsync` → GET `/api/status`; `GetPendingSuggestionsAsync` → GET `/api/stocks/suggestions?state=pending`; `StartBotAsync`/`StopBotAsync` → POST `/api/bot/start` / `/api/bot/stop`; `ShutdownEngineAsync` → POST `/api/engine/shutdown` (202 = true).

- [ ] **Step 7: Add the engine route `POST /api/engine/shutdown` in `Api/EndpointsBot.cs`**

Handler `(HttpContext ctx, IHostApplicationLifetime life, Journal journal)`: remote IP not loopback → 403 `{ error: "loopback_only", message: "Consentito solo da questo PC." }` (defence in depth: a LAN cookie would otherwise pass the middleware); journal `manual` `"Arresto del motore richiesto dall'app desktop"`; `_ = Task.Run(async () => { await Task.Delay(200); life.StopApplication(); })` so the 202 `{ ok = true }` reaches the client first. `StopApplication` makes `RunAsync` stop the host, so `BotRunner.StopAsync` → `MarkCleanShutdown` runs and the next start reports a clean stop.

Run: the Step 4 filter → Expected: PASS (all Desktop tests incl. the icon test, both shutdown tests). Then `dotnet test` → Expected: PASS.

- [ ] **Step 8: Implement `ScheduledTaskProbe.cs` and `EngineSupervisor`**

- `IScheduledTaskProbe { EngineTaskState GetState(); bool TryRun(); }`. `ScheduledTaskProbe` (`TaskName = "BotMercati Engine"`) uses COM `Schedule.Service` through `dynamic` (`Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)`, `Connect()`, `GetFolder("\\").GetTask(TaskName)`), language-independent unlike `schtasks` text. Map `Enabled == false` → `Disabled`; `State` 4 (running) or 2 (queued) → `Running`; 3 → `Ready`; 1 → `Disabled`; else `Unknown`. `FileNotFoundException` or `COMException` HRESULT `0x80070002` → `NotRegistered`; any other exception → `Unknown`. `TryRun`: `task.Run(null)` → true; any exception → false. Release COM objects with `Marshal.FinalReleaseComObject` in `finally`.
- `EngineSupervisor(EngineClient client, IScheduledTaskProbe task, SupervisorPolicy policy) : IDisposable`; `event Action<bool>? HealthChanged` (raised only on change); `event Action<string>? Problem`; `bool StartedByDesktop => _own is { HasExited: false }`.
- `RunAsync(ct)` loop: `healthy = await client.IsHealthyAsync`; raise `HealthChanged` on change; `state = healthy ? Unknown : task.GetState()` (COM only while down); `action = policy.OnCheck(healthy, state, StartedByDesktop)`; `StartTask` → `task.TryRun()`, falling back to `StartProcess()` when it returns false; `StartProcess` → `StartProcess()`; then `Task.Delay(policy.NextCheckIn(), ct)`. Every exception inside one iteration is logged with `DesktopLog` and the loop continues.
- `StartProcess()`: `DesktopPaths.EngineExe` missing → `Problem("BotMercati.Engine.exe non trovato: reinstalla Bot Mercati.")` once per outage; else `Process.Start(new ProcessStartInfo(exe, "--headless") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder of exe })`, keep it in `_own`, log `Motore avviato dall'app (pid N)`. A second engine started while one is already running exits with code 2 on the engine mutex, so a wrong guess is harmless.
- `StopOwnedEngineAsync(ct) : Task<bool>`: only when `StartedByDesktop`: `client.ShutdownEngineAsync`, wait up to 20 s for exit, then `_own.Kill()` as last resort (only this process, which the desktop started). Never touches any other engine process.

- [ ] **Step 9: Implement `Program.cs`, `TrayApp.cs`, `MainWindow.cs`**

- `Program.Main(string[] args)` `[STAThread]`: `new Mutex(true, "BotMercati.Desktop.Singleton", out var created)`; `new EventWaitHandle(false, EventResetMode.AutoReset, "BotMercati.Desktop.Show")`; not created → P/Invoke `user32!AllowSetForegroundWindow(-1)` (ASFW_ANY, lets the running instance take the foreground), `show.Set()`, return. Else `ApplicationConfiguration.Initialize()`, `Application.ThreadException` and `AppDomain.UnhandledException` → `DesktopLog.Write`, `Application.Run(new TrayApp(showWindow: !args.Contains("--tray"), show))`, `GC.KeepAlive(mutex)`.
- `TrayApp : ApplicationContext`: `NotifyIcon` with the embedded icon at `SystemInformation.SmallIconSize`, menu items exactly `Apri Bot Mercati`, `Avvia bot`, `Ferma bot`, separator, `Esci`; double-click and balloon click → open the window. `ThreadPool.RegisterWaitForSingleObject(show, …)` posts to the UI `SynchronizationContext`: show, restore if minimized, `Activate()`, `BringToFront()`.
  - Engine supervisor started on a background task with the app-lifetime `CancellationTokenSource`; `HealthChanged` and `Problem` marshalled to the UI (Problem → warning balloon).
  - `System.Windows.Forms.Timer` every 2 s (re-entrancy guard): `GetStatusAsync` → `Text = TrayText.Tooltip(status)`; `Avvia bot` enabled when `status is { Running: false }`, `Ferma bot` when `status is { Running: true }`; when `status` is not null, halt balloon from `TrayText.HaltBalloon(lastNonNullStatus, status)` (warning icon, 10 s), then `lastNonNullStatus = status`; every 5th tick `GetPendingSuggestionsAsync` → one info balloon per new id with `TrayText.SuggestionBalloon`. A failed start/stop command → balloon `"Motore non raggiungibile: comando non inviato."`.
  - `Esci`: if `supervisor.StartedByDesktop`, `MessageBox` title `Esci da Bot Mercati`, text `"Il motore del bot è stato avviato da questa app.\n\nVuoi fermare anche il motore?\nSì: il bot smette di sorvegliare i mercati (gli stop di emergenza già piazzati restano sull'exchange).\nNo: il motore resta acceso in background."`, `YesNoCancel`, default `No`; Yes → `await StopOwnedEngineAsync`, Cancel → stay. Otherwise exit without asking and without touching the engine. Exit: cancel the supervisor, `notifyIcon.Visible = false`, dispose, `ExitThread()`.
  - `SystemEvents.SessionEnding` with an owned engine → `ShutdownEngineAsync` with a 2 s timeout (graceful stop before logoff kills it), then exit without dialogs.
- `MainWindow : Form`: title `Bot Mercati`, icon from the embedded resource, `ClientSize` 1440×900, `MinimumSize` 1024×700, `BackColor` `#050507`, one `WebView2` docked fill with `DefaultBackgroundColor` `#050507`.
  - Before creating it: `CoreWebView2Environment.GetAvailableBrowserVersionString()` null or `WebView2RuntimeNotFoundException` (also any exception from `EnsureCoreWebView2Async`) → open `http://127.0.0.1:8790/` with `Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })` and balloon `"Runtime WebView2 non trovato: Bot Mercati si apre nel browser predefinito."`; the tray keeps working and later "Apri" opens the browser again.
  - Environment: `CoreWebView2Environment.CreateAsync(null, DesktopPaths.WebView2)`; settings: `AreDevToolsEnabled` only `#if DEBUG`, `IsStatusBarEnabled = false`, `IsGeneralAutofillEnabled = false`, `IsPasswordAutosaveEnabled = false` (API keys and the app password must never be stored by the browser profile).
  - `NavigationStarting` and `FrameNavigationStarting`: `Classify(e.Uri)` not `Allow` → `e.Cancel = true`, `OpenExternal` → shell-open in the default browser. `NewWindowRequested` → `e.Handled = true`; `Allow` → navigate this view; `OpenExternal` → shell-open.
  - `NavigationCompleted` with `!IsSuccess` → `_needsReload = true`; `HealthChanged(true)` with `_needsReload` → navigate to `http://127.0.0.1:8790/` again.
  - `FormClosing` with `CloseReason.UserClosing` → `e.Cancel = true`, `Hide()`, first time per session balloon `"Bot Mercati resta attivo nella barra delle notifiche."`.

- [ ] **Step 10: Smoke test on NERV (dev layout, temp data, no system changes)**

```powershell
$env:BOTMERCATI_HOME = "$env:TEMP\bm-dev"
dotnet build
$env:BOTMERCATI_ENGINE_EXE = (Resolve-Path src\BotMercati.Engine\bin\Debug\net8.0-windows\BotMercati.Engine.exe).Path
Start-Process src\BotMercati.Desktop\bin\Debug\net8.0-windows\BotMercati.Desktop.exe
```
Expected within 10 s: tray icon; `Get-Process BotMercati.Engine` exists (started by the desktop); window shows the UI; tooltip `Bot Mercati — SIMULAZIONE — fermo`; `Avvia bot` → tooltip `… — attivo` within 2 s; closing the window hides it; launching the exe again brings the window to front; `Esci` asks the question above → `Sì` → engine exits within 20 s and `$env:TEMP\bm-dev\data\logs\desktop-*.log` shows the start. Cleanup: `Remove-Item $env:TEMP\bm-dev -Recurse; Remove-Item Env:BOTMERCATI_HOME, Env:BOTMERCATI_ENGINE_EXE`.

- [ ] **Step 11: Commit**

```powershell
dotnet test
git add BotMercati.sln make_icon.ps1 src/BotMercati.Desktop src/BotMercati.Engine/Api/EndpointsBot.cs tests/BotMercati.Tests/BotMercati.Tests.csproj tests/BotMercati.Tests/Desktop tests/BotMercati.Tests/Engine/EngineShutdownTests.cs
git commit -m "feat(desktop): tray app, WebView2 window, engine watchdog, graceful engine shutdown and icon"
```

---

### Task 28: Publish, install/uninstall scripts, Italian README

**Files:**
- Modify: `build.ps1`
- Create: `install.ps1`, `uninstall.ps1`, `README.md`
- Test: `tests/BotMercati.Tests/Delivery/DeliveryFilesTests.cs`

**Interfaces:**
- Consumes: `build.ps1` test stage (Task 1); Engine `--headless`, `/api/health`, token meta (Tasks 12–13); `POST /api/engine/shutdown`, desktop `--tray`, `RepoFiles.Path` (Task 27); `GET /api/settings/autostart` reads the task `BotMercati Engine` and the Run value `BotMercati` (Task 21), so both names must match exactly.
- Produces: `dist\BotMercati\` (both self-contained apps side by side, `wwwroot\`, `version.txt`, `uninstall.ps1`, `README.md`); installed layout `%LOCALAPPDATA%\BotMercati\app\`; scheduled task `BotMercati Engine`; `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` value `BotMercati` = `"<app>\BotMercati.Desktop.exe" --tray`; shortcuts `Bot Mercati.lnk` on the Desktop and in the Start Menu `Programs` folder.

- [ ] **Step 1: Write the failing test** — `DeliveryFilesTests.cs` (namespace `BotMercati.Tests.Desktop`):

```csharp
public class DeliveryFilesTests
{
    static string Read(string name) => File.ReadAllText(RepoFiles.Path(name));
    [Fact] public void Install_RegistersTaskExactlyAsSpecified()
    {
        var s = Read("install.ps1");
        foreach (var needle in new[] { "'BotMercati Engine'", "-AtStartup", "--headless", "-RunLevel Limited", "-RestartCount 999", "-RestartInterval (New-TimeSpan -Minutes 1)",
                 "-ExecutionTimeLimit ([TimeSpan]::Zero)", "-MultipleInstances IgnoreNew", "-StartWhenAvailable", "-AllowStartIfOnBatteries", "-DontStopIfGoingOnBatteries",
                 "Get-Credential", @"CurrentVersion\Run", "-Name 'BotMercati'", "--tray", "SupportsShouldProcess", "Scrivi SI" })
            Assert.Contains(needle, s);
        Assert.DoesNotContain("Highest", s);
    }
    [Fact] public void Uninstall_KeepsDataUnlessAsked()
    {
        var s = Read("uninstall.ps1");
        foreach (var needle in new[] { "[switch]$RemoveData", "Unregister-ScheduledTask", "'BotMercati Engine'", "CANCELLA", "SupportsShouldProcess" }) Assert.Contains(needle, s);
    }
    [Fact] public void Delivery_NeverUsesKairaResources()
    {
        foreach (var f in new[] { "build.ps1", "install.ps1", "uninstall.ps1", "make_icon.ps1", "README.md" })
            Assert.DoesNotMatch(@"\b(8765|8766|8769|8770|8779|47420)\b|KAIRA\.Desktop\.Singleton|LOCALAPPDATA%?\\KAIRA", Read(f));
    }
    [Fact] public void Readme_HasSectionsAndDisclaimers()
    {
        var r = Read("README.md");
        foreach (var h in new[] { "## Che cos'è", "## Installazione", "## Primo avvio", "## Password dell'app", "## Collegare l'exchange", "## Telegram",
                 "## Simulazione e modalità REALE", "## Pulsante STOP", "## Dove sono i dati", "## Backup", "## Aggiornamento", "## Disinstallazione",
                 "## Antivirus ESET", "## Windows Update", "## Accesso da rete (facoltativo)", "## Avvertenze" })
            Assert.Contains(h, r);
        foreach (var p in new[] { "non è consulenza", "Stima, da verificare con un commercialista.", "7 giorni", "ATTIVA", "prelievo", "registro ESMA", "-ExecutionPolicy Bypass" })
            Assert.Contains(p, r);
    }
}
```

- [ ] **Step 2: Run to verify failure**

Run: `dotnet test --filter "FullyQualifiedName~DeliveryFilesTests"` → Expected: FAIL (`FileNotFoundException` for `install.ps1`, `uninstall.ps1`, `README.md`; `build.ps1` passes the KAIRA check).

- [ ] **Step 3: Extend `build.ps1` with the publish stage**

Replace the `# Task 28` comment with:
```powershell
$dist = Join-Path $PSScriptRoot 'dist\BotMercati'
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
foreach ($p in 'BotMercati.Engine', 'BotMercati.Desktop') {
    dotnet publish "src\$p\$p.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o $dist
    if ($LASTEXITCODE -ne 0) { throw "Pubblicazione di $p non riuscita." }
}
New-Item -ItemType Directory -Force "$dist\wwwroot" | Out-Null
Copy-Item "src\BotMercati.Engine\wwwroot\*" "$dist\wwwroot" -Recurse -Force
Copy-Item uninstall.ps1, README.md $dist -Force
```
Then:
- Same-runtime guard (both apps share one folder, so the shared runtime files must be identical): read `includedFrameworks` from `BotMercati.Engine.runtimeconfig.json` and `BotMercati.Desktop.runtimeconfig.json`; the `Microsoft.NETCore.App` versions must be equal, else `throw "Versioni del runtime diverse tra Engine e Desktop."`.
- Required files, else throw `"File mancante nel pacchetto: <name>"`: `BotMercati.Engine.exe`, `BotMercati.Desktop.exe`, `WebView2Loader.dll`, `wwwroot\index.html`.
- `version.txt` (UTF-8): `"{git rev-parse --short HEAD}{-dirty if git status --porcelain is non-empty} {yyyy-MM-dd HH:mm}"`.
- Last line: `Write-Host "Pacchetto pronto: $dist ($(Get-Content $dist\version.txt))"`.

- [ ] **Step 4: Write `install.ps1`**

Header: `[CmdletBinding(SupportsShouldProcess)] param([string]$Source = (Join-Path $PSScriptRoot 'dist\BotMercati'))`, `$ErrorActionPreference = 'Stop'`, `$TaskName = 'BotMercati Engine'`, `$Root = Join-Path $env:LOCALAPPDATA 'BotMercati'`, `$App = Join-Path $Root 'app'`. Every changing action sits inside `if ($PSCmdlet.ShouldProcess(<target>, <Italian action>))`, so `-WhatIf` prints the whole plan and changes nothing. In order:
1. Unless `$WhatIfPreference`: not elevated → `throw "Apri PowerShell come amministratore e riesegui install.ps1."`; the elevated identity must equal the owner of the running `explorer.exe` (`Get-CimInstance Win32_Process -Filter "Name='explorer.exe'" | Invoke-CimMethod -MethodName GetOwner`), else `throw "Esegui lo script come amministratore con lo stesso utente Windows che userà Bot Mercati."` (otherwise `%LOCALAPPDATA%` and HKCU would belong to another account).
2. `$Source` must contain `BotMercati.Engine.exe`, `BotMercati.Desktop.exe`, `wwwroot\index.html`, `version.txt`, else `throw "Esegui prima build.ps1."`.
3. Consent (skipped under `-WhatIf`): print
   ```
   Bot Mercati — installazione (versione <version.txt>)
   Questo script modifica il sistema di questo PC:
     1. copia il programma in <$App>
     2. crea il collegamento "Bot Mercati" sul Desktop e nel menu Start
     3. registra l'attività pianificata "BotMercati Engine": avvia il motore all'accensione del PC,
        anche senza accesso, con il tuo account Windows (chiede una volta la password di Windows, non il PIN)
     4. avvia l'app Bot Mercati quando accedi a Windows (valore "BotMercati" nella chiave Run)
     5. avvia subito il motore
   I dati in <$Root\data> non vengono toccati.
   ```
   then `Read-Host "Scrivi SI per continuare"`; anything but `SI` (case-insensitive, trimmed) → `Write-Host "Installazione annullata: nessuna modifica."`, `exit 1`.
4. `Stop-BotMercati` (upgrade): stop `BotMercati.Desktop` processes first (else the watchdog restarts the engine during the copy), then a graceful engine stop, then the task, then leftovers:
   ```powershell
   function Stop-BotMercati {
       Get-Process BotMercati.Desktop -ErrorAction SilentlyContinue | Stop-Process -Force
       try {
           $html = (Invoke-WebRequest 'http://127.0.0.1:8790/' -UseBasicParsing -TimeoutSec 3).Content
           if ($html -match '<meta name="bm-token" content="([0-9a-f]{64})">') {
               Invoke-RestMethod 'http://127.0.0.1:8790/api/engine/shutdown' -Method Post -TimeoutSec 5 -Headers @{ 'X-BM-Token' = $Matches[1]; Origin = 'http://127.0.0.1:8790' } | Out-Null
               Wait-Process BotMercati.Engine -Timeout 20 -ErrorAction SilentlyContinue
           }
       } catch { }
       Stop-ScheduledTask -TaskName 'BotMercati Engine' -ErrorAction SilentlyContinue
       Get-Process BotMercati.Engine -ErrorAction SilentlyContinue | Stop-Process -Force
   }
   ```
5. Copy: `robocopy $Source $App /MIR /R:3 /W:2 /NFL /NDL /NJH /NJS`; `$LASTEXITCODE -ge 8` → throw `"Copia non riuscita (robocopy $LASTEXITCODE)."`.
6. Shortcuts with `New-Object -ComObject WScript.Shell`: `[Environment]::GetFolderPath('Desktop')\Bot Mercati.lnk` and `[Environment]::GetFolderPath('Programs')\Bot Mercati.lnk`; `TargetPath` `$App\BotMercati.Desktop.exe`, `WorkingDirectory` `$App`, `IconLocation` `"$App\BotMercati.Desktop.exe,0"`, `Description` `Bot Mercati`.
7. Scheduled task (credentials asked only here, up to 3 attempts; a failed `Register-ScheduledTask`, e.g. wrong password, re-prompts; after the third → `throw "Password non accettata: attività non registrata. Riesegui install.ps1."`):
   ```powershell
   $cred = Get-Credential -UserName "$env:USERDOMAIN\$env:USERNAME" -Message "Password di Windows (non il PIN) per avviare Bot Mercati all'accensione, anche senza accesso"
   $action = New-ScheduledTaskAction -Execute "$App\BotMercati.Engine.exe" -Argument '--headless' -WorkingDirectory $App
   $trigger = New-ScheduledTaskTrigger -AtStartup
   $trigger.Delay = 'PT30S'
   $trigger.Repetition = (New-ScheduledTaskTrigger -Once -At '2026-01-01T00:00' -RepetitionInterval (New-TimeSpan -Minutes 5)).Repetition
   $settings = New-ScheduledTaskSettingsSet -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -ExecutionTimeLimit ([TimeSpan]::Zero) `
       -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -Priority 5
   Register-ScheduledTask -TaskName 'BotMercati Engine' -Description 'Motore di Bot Mercati (24/7)' -Action $action -Trigger $trigger -Settings $settings `
       -User $cred.UserName -Password $cred.GetNetworkCredential().Password -RunLevel Limited -Force | Out-Null
   ```
   `-User`/`-Password` registers with LogonType `Password` ("esegui indipendentemente dall'accesso"; the stored logon also unlocks DPAPI for `secrets.bin`). The 5-minute repetition is a safety net: restart-on-failure is not guaranteed to fire when the process crashes after a successful launch, and `IgnoreNew` makes repetitions no-ops while the engine runs. `-Priority 5` = normal process priority (the task default 7 is below normal with low I/O priority). On Windows 10 an omitted repetition duration means "indefinitely"; if `(Get-ScheduledTask $TaskName).Triggers[0].Repetition.Duration` is not empty after registration, set it to `''` and `Set-ScheduledTask`.
   Then grant the user read+run on the task so the non-elevated desktop and `/api/settings/autostart` can read its state and start it: via COM `Schedule.Service`, `$t = GetFolder('\').GetTask($TaskName)`, `$sddl = $t.GetSecurityDescriptor(4)`, user SID from `([Security.Principal.NTAccount]$cred.UserName).Translate([Security.Principal.SecurityIdentifier])`, `$t.SetSecurityDescriptor($sddl + "(A;;GRGX;;;$sid)", 0)` when that ACE is not already present.
8. Run value: `Set-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'BotMercati' -Value "`"$App\BotMercati.Desktop.exe`" --tray"`.
9. `Start-ScheduledTask -TaskName $TaskName`; poll `Invoke-RestMethod http://127.0.0.1:8790/api/health -TimeoutSec 2` for up to 30 s → `"Motore avviato (versione {version})."`, else warning `"Il motore non risponde ancora: guarda i log in $Root\data\logs."`.
10. Final text: `"Installazione completata. Apri «Bot Mercati» dal collegamento sul Desktop."` The script never launches the desktop itself (it would run elevated).

- [ ] **Step 5: Write `uninstall.ps1`**

`[CmdletBinding(SupportsShouldProcess)] param([switch]$RemoveData)`; same admin/identity checks and `Stop-BotMercati` function as `install.ps1` (copied, the script must work from the app folder alone); `Set-Location $env:TEMP` first (it may run from inside `$App`). Consent: list of what is removed + `"I dati (configurazione, chiavi cifrate, database, backup) restano in <data> salvo -RemoveData."`, `Scrivi SI`. Then, each under `ShouldProcess`: `Stop-BotMercati`; `Unregister-ScheduledTask -TaskName 'BotMercati Engine' -Confirm:$false` (if present); `Remove-ItemProperty … -Name 'BotMercati'` (if present); delete both `Bot Mercati.lnk`; `Remove-Item $App -Recurse -Force`; `Remove-Item $Root\webview2 -Recurse -Force` (browser cache only). With `-RemoveData`: second prompt `Scrivi CANCELLA per eliminare definitivamente anche i dati in <data>` → only on `CANCELLA` remove `$Root\data`, then `$Root` if empty; otherwise print `"Dati conservati in <data>."`.

- [ ] **Step 6: Write `README.md` (Italian, for the user)**

Title `# Bot Mercati`, then the sections of the test, in that order, short and practical:
- `## Che cos'è`: bot 24/7 su NERV; crypto automatiche via API dell'exchange (SIMULAZIONE di default); azioni: ordini suggeriti via Telegram/email da eseguire a mano sul broker e confermare con **Eseguito**; simulazioni, stime, regole fiscali italiane 2026. Il bot non preleva né sposta mai fondi.
- `## Requisiti`: Windows 10 64 bit, .NET 8 SDK solo per costruire, WebView2 Runtime (se manca si apre il browser predefinito).
- `## Installazione`: `powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1`, then in an administrator PowerShell `powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1`; what it changes (same 5 points as the consent text); password di Windows, non il PIN.
- `## Primo avvio`: collegamento "Bot Mercati"; icona nella barra delle notifiche (Apri, Avvia bot, Ferma bot, Esci); chiudere la finestra non ferma nulla; l'interfaccia è su `http://127.0.0.1:8790` solo da questo PC.
- `## Password dell'app`: Impostazioni → Sicurezza; serve per chiavi, limiti di rischio, modalità REALE, sblocco; non è la password di Windows; se la dimentichi: procedura con `config.json` (`passwordHash` a `null` a motore fermo).
- `## Collegare l'exchange`: Bitvavo exchange di riferimento (OKX UE seconda scelta, Kraken e Coinbase selezionabili); verifica la licenza MiCA nel registro ESMA (CASP autorizzati; Binance non autorizzata in Italia); crea una chiave API con permessi **solo lettura e trading**, **senza permesso di prelievo**, con whitelist IP se l'exchange la offre; spunta "la chiave NON ha il permesso di prelievo"; premi Test; la SIMULAZIONE usa solo dati pubblici e non richiede chiavi.
- `## Telegram`: @BotFather → `/newbot` → token; apri la chat con il tuo bot e scrivi `/start`; il chat id di una chat privata è il tuo Id utente (lo dice @userinfobot); inserisci token e chat id in Azioni → Notifiche e premi Invia prova: deve arrivare `Test Bot Mercati: notifiche Telegram attive.`; comandi `/stato`, `/stop`, pulsanti Eseguito/Ignora; da Telegram non si attiva il REALE, non si sblocca un blocco e non si cambiano limiti.
- `## Simulazione e modalità REALE`: SIMULAZIONE (ambra) = portafoglio finto con prezzi veri; REALE (rosso) solo crypto, solo dopo: test chiavi riuscito, spunta "nessun prelievo", almeno un backtest della strategia, almeno **7 giorni** di SIMULAZIONE con la stessa strategia e gli stessi limiti, poi scrivi `ATTIVA` e la password dell'app; torni in SIMULAZIONE con un clic.
- `## Pulsante STOP`: rosso, sempre visibile; annulla ordini di ingresso e prese di profitto, lascia gli stop di emergenza sull'exchange, non vende; per ripartire "Avvia bot"; "Rimuovi stop di emergenza" è un comando separato con conferma e password; `/stop` su Telegram fa lo stesso STOP.
- `## Dove sono i dati`: `%LOCALAPPDATA%\BotMercati\data\` (`config.json`, `secrets.bin` cifrato DPAPI per il tuo utente Windows: su un altro PC/utente le chiavi vanno reinserite, `botmercati.db`, `backups\`, `logs\`); programma in `…\app\`.
- `## Backup`: automatico ogni notte dopo le 03:30, ultimi 14 in `backups\`; pulsante Backup in Impostazioni; copia periodica della cartella `data` su un disco esterno.
- `## Aggiornamento`: rifai build e install; i dati restano.
- `## Disinstallazione`: amministratore, `powershell -NoProfile -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\BotMercati\app\uninstall.ps1"`; `-RemoveData` anche per i dati (chiede `CANCELLA`).
- `## Antivirus ESET`: gli exe non sono firmati; solo se ESET li segnala, aggiungi un'esclusione per la sola cartella `%LOCALAPPDATA%\BotMercati\app\` e segnala il falso positivo a ESET; non disattivare l'antivirus.
- `## Windows Update`: imposta l'orario di attività (Impostazioni → Aggiornamento e sicurezza → Windows Update → Modifica orario di attività) sulle ore in cui il bot lavora; dopo un riavvio il motore riparte da solo prima dell'accesso, riconcilia con l'exchange e invia "Bot riavviato alle HH:MM".
- `## Accesso da rete (facoltativo)`: si attiva in Impostazioni → Sicurezza (porta 8791, password obbligatoria, meglio tramite VPN perché non c'è HTTPS); regola firewall da PowerShell amministratore: `New-NetFirewallRule -DisplayName "Bot Mercati LAN" -Direction Inbound -Protocol TCP -LocalPort 8791 -Profile Private -Action Allow`; vale dal riavvio successivo del motore.
- `## Avvertenze`: Bot Mercati **non è consulenza** finanziaria né fiscale; le stime di mercato sono `Stime statistiche basate sul passato, non previsioni.`; ogni importo fiscale è una `Stima, da verificare con un commercialista.`; si può perdere denaro; usa solo soldi che puoi permetterti di perdere.

- [ ] **Step 7: Verify (no system changes)**

1. `dotnet test --filter "FullyQualifiedName~DeliveryFilesTests"` → Expected: PASS (4 tests).
2. Parse check: `foreach ($f in 'build.ps1','install.ps1','uninstall.ps1','make_icon.ps1') { $e = $null; [void][System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path $f), [ref]$null, [ref]$e); if ($e) { $f; $e } }` → Expected: no output.
3. `powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1` → Expected: tests pass, `Pacchetto pronto: …\dist\BotMercati (<hash> <date>)`; `dist\BotMercati` holds both exes, `WebView2Loader.dll`, `wwwroot\index.html`, `version.txt`, `uninstall.ps1`, `README.md`.
4. Non-elevated `powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1 -WhatIf` and `… .\uninstall.ps1 -WhatIf` → Expected: one WhatIf line per action (copy, 2 shortcuts, task, Run value, start; and the reverse), no prompts; afterwards `Get-ScheduledTask -TaskName 'BotMercati Engine' -ErrorAction SilentlyContinue` returns nothing and `Get-ItemProperty HKCU:\Software\Microsoft\Windows\CurrentVersion\Run -Name BotMercati -ErrorAction SilentlyContinue` returns nothing.
5. Packaged smoke test with temp data: `$env:BOTMERCATI_HOME = "$env:TEMP\bm-dist"; Start-Process .\dist\BotMercati\BotMercati.Desktop.exe` → Expected: `(Get-Process BotMercati.Engine).Path` is inside `dist\BotMercati`, UI loads, `Esci` → `Sì` stops it. Cleanup the temp folder and the env var.

- [ ] **Step 8: Commit**

```powershell
git add build.ps1 install.ps1 uninstall.ps1 README.md tests/BotMercati.Tests/Delivery
git commit -m "feat: self-contained publish, install/uninstall with scheduled task and Italian README"
```

---

### Task 29: End-to-end verification on NERV

**Files:**
- Create: `docs/verification/e2e-nerv.md` (step log, G1–G8 table, anti-goal checks, open items), `docs/screenshots/01-pannello.png`, `02-crypto.png`, `03-azioni.png`, `04-simulazioni.png`, `05-stime.png`, `06-diario.png`, `07-impostazioni.png`, `08-tray.png`

**Interfaces:**
- Consumes: everything from Tasks 1–28: `build.ps1`, `install.ps1`, `uninstall.ps1`, `BotMercati.Engine.exe --selftest` (Task 22 report lines), the desktop and its watchdog (Task 27), the HTTP API (Task 21), Telegram texts (Task 20: `Test Bot Mercati: notifiche Telegram attive.`, `Bot riavviato alle HH:MM, causa: …`, `STOP eseguito: …`, `Ordine {id} segnato come eseguito al prezzo suggerito: …`), journal kinds `restart`/`decision`/`suggestion`, UI hash routes (`#/pannello`, `#/crypto`, `#/azioni`, `#/simulazioni`, `#/stime`, `#/diario`, `#/impostazioni`).
- Produces: evidence only; no code. Every step appends its result (OK / KO + detail / IN ATTESA) and the time to `docs/verification/e2e-nerv.md`. A KO is fixed in the owning task's code with a regression test before ticking the step.

Steps marked **[ASK USER FIRST]** change NERV's system configuration or interrupt the user's work: ask in the "azioni nerv" session, wait for an explicit yes, and skip (recording "non eseguito: consenso negato") otherwise. Phase 1 uses a throw-away data folder, so nothing touches the real `%LOCALAPPDATA%\BotMercati`. Secrets (exchange keys, Telegram token) are typed by the user into the app, never into the chat.

- [ ] **Step 1: Tests and package**

```powershell
git status --short          # expected: clean
dotnet test                 # expected: Passed!, 0 failed; record the total
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```
Record `dist\BotMercati\version.txt`, `[Environment]::OSVersion`, `dotnet --version` in the log.

- [ ] **Step 2: Selftest (Phase 1 data folder)**

```powershell
$env:BOTMERCATI_HOME = "$env:TEMP\bm-e2e"
& .\dist\BotMercati\BotMercati.Engine.exe --selftest; "exit $LASTEXITCODE"
```
Expected: lines `[OK] Configurazione predefinita (config.json non ancora creato)`, `[OK] Cifratura DPAPI`, `[OK] Database`, `[OK] Porta 8790 libera`, `[OK] api.bitvavo.com raggiungibile`, `[OK] api.alternative.me raggiungibile`, `[OK] query1.finance.yahoo.com raggiungibile` (or `[ATTENZIONE]` on HTTP 429, acceptable), `[OK] Ora dell'exchange: scarto N ms` with |N| < 5000, `Autotest superato.`, `exit 0`. An `[ERRORE] Orologio sfasato` → **[ASK USER FIRST]** before `w32tm /resync` (needs admin).

- [ ] **Step 3: Start the packaged desktop and open the UI**

In the same PowerShell (the env var is inherited): `Start-Process .\dist\BotMercati\BotMercati.Desktop.exe`.
Expected within 10 s: tray icon with tooltip `Bot Mercati — SIMULAZIONE — fermo`; `Get-Process BotMercati.Engine` exists (started by the desktop); window on Pannello with the amber `SIMULAZIONE` pill and watermark; `Get-NetTCPConnection -LocalPort 8790 -State Listen` shows only `127.0.0.1`. In Impostazioni → Sicurezza set the throw-away password `e2e-Prova-2026` (only valid in this data folder).

- [ ] **Step 4: Crypto paper on Bitvavo with public data**

Crypto view: exchange Bitvavo (the default, spec 18), no keys, mode SIMULAZIONE, budget `1.000 €`, watchlist `BTC/EUR`, `ETH/EUR`, strategy Trend + ATR (preset); save with the password; `Avvia bot` (tooltip → `… — attivo`).
Expected within 60 s: HUD/Mercato live shows BTC/EUR and ETH/EUR with `asOf` advancing about every 20 s and not dimmed, each with a sparkline; BTC/EUR last within 0.5% of `[decimal](Invoke-RestMethod 'https://api.bitvavo.com/v2/ticker/price?market=BTC-EUR').price`; Fear & Greed shows a value; Stime shows both cards with 1-week/1-month ranges, traffic light, explanations and the banner `Stime statistiche basate sul passato, non previsioni.`; Diario shows `decision` entries from the first crypto cycle and no `order` with `isPaper` false.

- [ ] **Step 5: Stocks with delayed data and calendar**

Azioni: watchlist contains `ENI.MI` and `ISP.MI` (add them if missing).
Expected: during the Milan session the quotes carry a time about 15 minutes behind and the "ritardo ~15 min" note; outside the session they show the last price dimmed as stale (record which case applied). Calendar card: Borsa Italiana phase consistent with the clock, next open, holidays include 24/12/2026, 25/12/2026 and 31/12/2026, last useful trade dates 29/12/2026 (Milano) and 30/12/2026 (NYSE).

- [ ] **Step 6: Backtest BTC/EUR 2019-01-01 → 2026-11-30**

Simulazioni → Backtest: `BTC/EUR`, from `01/01/2019` to `30/11/2026`, Trend + ATR preset, capital `10.000 €`, fees `0,25%`, slippage `0,1%`, taxes on, regime dichiarativo, in-sample 70%.
Expected: equity curve vs compra-e-tieni on the canvas, stats (rendimento annuo composto, massimo drawdown, Sharpe, % vincenti, esposizione, tasse pagate) for both, the out-of-sample block, the trade list, the "ottimizzare sul passato" warning, any data-source warning (e.g. history starting 08/03/2019) shown in Italian; the run appears in the history list. Record CAGR and max drawdown in the log.

- [ ] **Step 7: Screenshots of every view**

Taken now, before Telegram is configured, so no chat id is visible. Headless Brave (Edge is not installed) with a throw-away profile:
```powershell
$brave = @("$env:ProgramFiles\BraveSoftware\Brave-Browser\Application\brave.exe", "$env:LOCALAPPDATA\BraveSoftware\Brave-Browser\Application\brave.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
New-Item -ItemType Directory -Force docs\screenshots | Out-Null
$views = 'pannello','crypto','azioni','simulazioni','stime','diario','impostazioni'
for ($i = 0; $i -lt $views.Count; $i++) {
    & $brave --headless=new --disable-gpu --hide-scrollbars --user-data-dir="$env:TEMP\bm-shots" --window-size=1440,900 --timeout=12000 `
        --screenshot="$PWD\docs\screenshots\0$($i+1)-$($views[$i]).png" "http://127.0.0.1:8790/#/$($views[$i])"
}
Remove-Item "$env:TEMP\bm-shots" -Recurse -Force
```
Expected: 7 PNGs showing populated views (open each one to check; Simulazioni shows the Step 6 result after selecting it from the history, otherwise retake that one manually). If Brave is missing or a PNG is blank, ask the user to capture the desktop window with Win+Shift+S and save under the same names. `08-tray.png`: ask the user to capture the tray tooltip and open menu.

- [ ] **Step 8: Telegram test (user provides the token and chat id)**

Ask the user to create the bot (README "Telegram") and type token and chat id into Azioni → Notifiche, then press `Invia prova`.
Expected: the phone receives `Test Bot Mercati: notifiche Telegram attive.`; `/stato` gets a status reply; `Select-String -Path "$env:BOTMERCATI_HOME\data\logs\*.log", "$env:BOTMERCATI_HOME\data\config.json" -Pattern '\d{6,}:[A-Za-z0-9_-]{30,}'` finds nothing (token never in logs or config).

- [ ] **Step 9: Suggestion and Eseguito from Telegram**

Needs a Borsa Italiana trading day between 09:15 and 17:00 Rome; otherwise record `IN ATTESA` and come back in the next session. Azioni → Regole: budget `2.000 €`, strategy PAC `100 €` every `30` days, save with the password. If the view has no strategy selector, set it through the API:
```powershell
$b = 'http://127.0.0.1:8790'; $t = [regex]::Match((Invoke-WebRequest "$b/" -UseBasicParsing).Content, 'bm-token" content="([0-9a-f]{64})').Groups[1].Value
$h = @{ 'X-BM-Token' = $t; Origin = $b }; $s = Invoke-RestMethod "$b/api/stocks/settings" -Headers $h
$s.budgetEur = 2000; $s.strategy = @{ kind = 'pac'; trend = $null; pac = @{ amountEur = 100; everyDays = 30 }; rebalance = $null }
$s | Add-Member password 'e2e-Prova-2026' -Force
Invoke-RestMethod "$b/api/stocks/settings" -Method Put -Headers $h -ContentType 'application/json' -Body ($s | ConvertTo-Json -Depth 6)
```
Expected within 2 minutes: tray balloon `Bot Mercati — nuovo ordine suggerito`; Telegram messages for ENI.MI and ISP.MI with buttons Eseguito / Ignora; the UI lists both as pending with limit price, broker stop, validity and fee estimate. The user presses **Eseguito** on ENI.MI and **Ignora** on ISP.MI → replies `Ordine {id} segnato come eseguito al prezzo suggerito: …`; UI: ENI.MI under "eseguiti" and in the portfolio (gestita dal bot), ISP.MI under "ignorati"; Diario shows the `suggestion` entries. Then `/stop` from Telegram → reply starting `STOP eseguito:` with `stop di emergenza mantenuti`, tooltip `… — fermo` within 2 s.

- [ ] **Step 10: Kill test with the desktop watchdog (Phase 1)**

`Avvia bot`, note the time, then `Stop-Process -Name BotMercati.Engine -Force`.
Expected: `/api/health` answers again within 10 s with a new PID (`Get-Process BotMercati.Engine`); `desktop-*.log` shows `Motore avviato dall'app`; Diario shows a `restart` entry `Motore avviato dopo un arresto imprevisto`, followed by reconciliation before any new `order` entry; Telegram receives `Bot riavviato alle HH:MM, causa: arresto imprevisto (crash, blackout o riavvio forzato)`.

- [ ] **Step 11: Graceful exit and Phase 1 cleanup**

Tray → `Esci` → the "Vuoi fermare anche il motore?" dialog appears (the desktop started it) → `Sì`. Expected: `BotMercati.Engine` exits within 20 s. `Start-Process .\dist\BotMercati\BotMercati.Desktop.exe` again (same PowerShell, so the env var is inherited): Diario shows `Motore avviato (arresto precedente regolare)`; `Esci` → `Sì`. Then `Remove-Item "$env:TEMP\bm-e2e" -Recurse -Force; Remove-Item Env:BOTMERCATI_HOME`. Commit the log and screenshots so far: `git add docs/verification docs/screenshots; git commit -m "docs: e2e verification phase 1 on NERV"`.

- [ ] **Step 12: [ASK USER FIRST] Install on NERV**

Show the user the output of `powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1 -WhatIf` and ask: "Posso installare Bot Mercati su NERV (attività pianificata all'avvio, avvio all'accesso, collegamenti)? Ti chiederò l'autorizzazione di amministratore e la password di Windows." Only on yes: `Start-Process powershell -Verb RunAs -ArgumentList '-NoProfile -ExecutionPolicy Bypass -File "C:\Users\SHC\Desktop\azioni nerv\BotMercati\install.ps1"'`; the user confirms UAC, types `SI`, enters the Windows password.
Expected, from a non-elevated PowerShell: `Get-ScheduledTask 'BotMercati Engine'` → `State Running`, `Principal.LogonType Password`, `Principal.RunLevel Limited`, `Settings.RestartCount 999`, `Settings.RestartInterval PT1M`, `Settings.ExecutionTimeLimit PT0S`, `Settings.MultipleInstances IgnoreNew`, trigger `MSFT_TaskBootTrigger` with `Repetition.Interval PT5M`; `(Get-Process BotMercati.Engine).SessionId` is `0`; Run value `BotMercati` present; both shortcuts exist; Impostazioni → Avvio automatico shows the task registered and running and `desktopAtLogon` true.

- [ ] **Step 13: Real configuration for the reboot test**

The user opens Bot Mercati from the Desktop shortcut, sets their own app password and enters the Telegram token and chat id again (`Invia prova` must succeed). Crypto stays in SIMULAZIONE.

- [ ] **Step 14: [ASK USER FIRST] Kill test on the installed engine**

Ask: "Posso terminare il motore installato per verificare che riparta da solo?" On yes:
1. Desktop running: `Stop-Process -Name BotMercati.Engine -Force` (if access is denied, ask to repeat it from an administrator PowerShell). Expected: health back within 15 s and the new process has `SessionId` 0 (the desktop restarted it through the task, not as its own child).
2. Tray → `Esci` (expected: no question, the desktop did not start the engine), then kill the engine again. Expected: health back within 6 minutes; record whether restart-on-failure (≈1 min) or the 5-minute repetition brought it back (`Get-ScheduledTaskInfo 'BotMercati Engine'` `LastRunTime`). Reopen the desktop from the shortcut.
Diario shows one `restart` "arresto imprevisto" entry per kill; Telegram shows one "Bot riavviato" per kill.

- [ ] **Step 15: [ASK USER FIRST] Reboot NERV**

Before asking, commit the log (`docs: e2e verification before reboot`) so the resumed session knows where it stopped. Ask: "Posso riavviare NERV adesso? La sessione si chiude; dopo il riavvio resta 3 minuti alla schermata di accesso prima di entrare e guarda se arriva il messaggio Telegram." On yes: `shutdown /r /t 60 /c "Bot Mercati: prova di riavvio"`.
After the user logs in and resumes the session, expected:
- The user confirms that `Bot riavviato alle HH:MM` arrived while NERV was still at the login screen; record the cause text. If a planned reboot reports `arresto imprevisto`, record it as an open item (graceful stop on Windows shutdown) without failing G7.
- `Get-Process BotMercati.Engine | Select-Object Id, SessionId, StartTime` → `SessionId 0` and `StartTime` earlier than `(Get-Process explorer).StartTime`.
- `(Get-ScheduledTaskInfo 'BotMercati Engine').LastRunTime` within 2 minutes after `(Get-CimInstance Win32_OperatingSystem).LastBootUpTime`.
- The desktop started at logon (`--tray`): tray icon present, no window opened, tooltip shows the mode; Diario shows the `restart` entry and the reconciliation.

- [ ] **Step 16: Final checklist and commit**

Complete `docs/verification/e2e-nerv.md` with this table (one row per goal, evidence = step numbers, screenshots, test class names):

| Goal | Evidence |
|---|---|
| G1 Pannello/HUD | Steps 3–5, `01-pannello.png`, `05-stime.png` (Fear & Greed, halving) |
| G2 Crypto | Step 4 (paper on Bitvavo public data, decisions in Diario), `02-crypto.png`, tests `CryptoBotTests`, `LiveGateTests`, `ExchangeLayerTests`, `CcxtMappingTests`, `PaperExchangeAdapterTests` |
| G3 Azioni | Steps 5 and 9 (delayed quotes, calendar, suggestion, Eseguito/Ignora from Telegram), `03-azioni.png`, `StockAdvisorTests`, `CsvImportTests` |
| G4 Simulazioni | Step 6 (backtest + compra e tieni + out-of-sample), Step 4 (paper trading running), `04-simulazioni.png`, `BacktesterTests` |
| G5 Stime | Step 4, `05-stime.png` with the exact banner, `MarketEstimatorTests` |
| G6 Regole | `07-impostazioni.png` with default limits (10%, 20%, 500 €, 10/giorno, 3%, 15%), STOP via Telegram (Step 9), tests `RiskManagerTests`, `TaxLedgerTests`, `MarketCalendarTests`, `ExitRulesTests`, `TrendAtrStrategyTests` |
| G7 Desktop | `08-tray.png`, Steps 10–12, 14, 15 (watchdog, task restart, start before login, Telegram "Bot riavviato") |
| G8 Sicurezza | Step 2 DPAPI, Step 3 loopback-only listener, Step 8 token absent from logs/config, `SecretStoreTests`, `SecurityMiddlewareTests`, `ScrubbingLoggerTests` |

Anti-goal checks to record: no `mode` → live entry in Diario and no live `order`; `Get-NetTCPConnection -State Listen -LocalPort 8765,8766,8769,8770,8779,47420 -ErrorAction SilentlyContinue` shows no BotMercati process; every outage of Steps 10, 14, 15 produced exactly one Telegram message and one Diario `restart` entry. List every `IN ATTESA`/KO item under "Punti aperti".

```powershell
git add docs/verification docs/screenshots
git commit -m "docs: end-to-end verification on NERV with screenshots and goal checklist"
```

---

## Contract additions (part D)

```csharp
// ---- HTTP API (Task 27, Engine Api/EndpointsBot.cs) ----
// POST /api/engine/shutdown → 202 { ok: true }. Token + Origin like every mutating route; non-loopback → 403 { error: "loopback_only", message: "Consentito solo da questo PC." }.
// Journals kind "manual" "Arresto del motore richiesto dall'app desktop", then IHostApplicationLifetime.StopApplication() after 200 ms (graceful: BotRunner.MarkCleanShutdown runs).

// ---- BotMercati.Desktop (Task 27) ----
public static class DesktopPaths { public static string ResolveHome(string? botMercatiHome, string localAppData); public static string Home { get; } public static string WebView2 { get; }
  public static string Logs { get; } public static string EngineExe { get; } }          // EngineExe: env BOTMERCATI_ENGINE_EXE (dev) else <app folder>\BotMercati.Engine.exe
public static class DesktopLog { public static void Write(string line); }                 // <Home>\data\logs\desktop-yyyyMMdd.log
public sealed record EngineStatus(string Mode, bool Running, bool Halted, string? HaltReason);
public sealed record PendingSuggestion(long Id, string Symbol, string Side, decimal Quantity, decimal LimitPrice);
public sealed class EngineClient { public const string BaseUrl = "http://127.0.0.1:8790"; public EngineClient(HttpMessageHandler handler);
  public static string? ExtractToken(string html);
  public Task<bool> IsHealthyAsync(CancellationToken ct); public Task<EngineStatus?> GetStatusAsync(CancellationToken ct);
  public Task<IReadOnlyList<PendingSuggestion>?> GetPendingSuggestionsAsync(CancellationToken ct);
  public Task<bool> StartBotAsync(CancellationToken ct); public Task<bool> StopBotAsync(CancellationToken ct); public Task<bool> ShutdownEngineAsync(CancellationToken ct); }
public static class RestartBackoff { public static TimeSpan Delay(int attemptsSoFar); }   // 1, 2, 5, 30 s, then 60 s
public enum EngineTaskState { NotRegistered, Unknown, Disabled, Ready, Running }
public enum SupervisorAction { None, StartTask, StartProcess }
public sealed class SupervisorPolicy { public static readonly TimeSpan CheckInterval /* 5 s */, StableAfter /* 5 min */; public SupervisorPolicy(IClock clock);
  public int Attempts { get; } public SupervisorAction OnCheck(bool healthy, EngineTaskState task, bool ownProcessAlive); public TimeSpan NextCheckIn(); }
public interface IScheduledTaskProbe { EngineTaskState GetState(); bool TryRun(); }
public sealed class ScheduledTaskProbe : IScheduledTaskProbe { public const string TaskName = "BotMercati Engine"; }
public sealed class EngineSupervisor : IDisposable { public EngineSupervisor(EngineClient client, IScheduledTaskProbe task, SupervisorPolicy policy);
  public event Action<bool>? HealthChanged; public event Action<string>? Problem; public bool StartedByDesktop { get; }
  public Task RunAsync(CancellationToken ct); public Task<bool> StopOwnedEngineAsync(CancellationToken ct); }
public enum NavigationVerdict { Allow, OpenExternal, Block }
public static class NavigationPolicy { public static NavigationVerdict Classify(string? uri); }   // Allow only http://127.0.0.1:8790
public static class TrayText { public const string HaltTitle = "Bot Mercati — blocco di rischio", SuggestionTitle = "Bot Mercati — nuovo ordine suggerito";
  public static string Tooltip(EngineStatus? status); public static string? HaltBalloon(EngineStatus? previous, EngineStatus current);
  public static (IReadOnlyList<PendingSuggestion> New, long MaxId) NewSuggestions(long? lastSeenMaxId, IReadOnlyList<PendingSuggestion> pending);
  public static string SuggestionBalloon(PendingSuggestion s); }

// ---- tests (namespace BotMercati.Tests.Desktop) ----
public static class RepoFiles { public static string Path(params string[] parts); }       // walks up to BotMercati.sln

// ---- OS-level names (Tasks 27–29) ----
// Desktop args: --tray (start in the tray without a window; used by the Run value). Named event "BotMercati.Desktop.Show" (Local) brings the running instance to front.
// Scheduled task "BotMercati Engine": AtStartup (+30 s delay, repeats every 5 min, IgnoreNew), action <app>\BotMercati.Engine.exe --headless, LogonType Password, RunLevel Limited,
//   RestartCount 999 / PT1M, ExecutionTimeLimit PT0S, Priority 5, task DACL + (A;;GRGX;;;<user SID>) so non-elevated processes (desktop, /api/settings/autostart) can read and run it.
// HKCU\Software\Microsoft\Windows\CurrentVersion\Run value "BotMercati" = "\"%LOCALAPPDATA%\BotMercati\app\BotMercati.Desktop.exe\" --tray".
// Shortcuts "Bot Mercati.lnk" on the Desktop and in Start Menu Programs. dist\BotMercati\version.txt = "<git short hash>[-dirty] yyyy-MM-dd HH:mm".
```


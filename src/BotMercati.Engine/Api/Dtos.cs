using System.Text.Json;
using System.Text.Json.Serialization;
using BotMercati.Core.Backtest;
using BotMercati.Core.Calendar;
using BotMercati.Core.Estimates;
using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Core.Tax;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;

namespace BotMercati.Engine.Api;

// One record per JSON shape of the HTTP API Contract (camelCase, enums as camelCase strings, NaN/±∞ as null).
// Requests for password-protected routes carry `Password`.

// ---- shared ----
public sealed record ErrorDto(string Error, string Message);
public sealed record PasswordBody(string? Password);

// ---- status and HUD ----
public sealed record MarketsDto(SessionPhase BorsaItaliana, SessionPhase Nyse, SessionPhase Crypto);
/// <summary><c>Port</c> (loopback listen port) and <c>DataFolder</c> are additive (UI polish E4): Impostazioni shows them instead of fixed text.</summary>
/// <summary>Final review F23: <c>StocksHalted</c>/<c>StocksHaltReason</c> are the stock budget's own halt.</summary>
public sealed record StatusDto(BotMode Mode, bool Running, bool Halted, string? HaltReason, DateTimeOffset? AnomalyPauseUntil, DateTimeOffset StartedAt,
    MarketsDto Markets, DateTimeOffset? LastDataAt, string Version, int Port, string DataFolder, bool StocksHalted = false, string? StocksHaltReason = null);
public sealed record PortfolioDto(decimal? TotalEur, decimal CryptoEur, decimal? StocksEur, decimal CashEur, decimal PnlTodayEur, decimal? PnlTotalEur);
/// <summary>HUD and SSE quote item (ruling P46): <c>Spark</c> only on the HUD, omitted on SSE.</summary>
public sealed record QuoteDto(string Symbol, string DisplayName, MarketKind Market, decimal? Last, double? ChangePct24h, DateTimeOffset? AsOf, bool Stale,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<decimal>? Spark);
public sealed record FearGreedDto(int? Value, string? Label, DateTimeOffset? AsOf, bool Stale);
/// <summary>Level: "info" | "warn" | "danger". Id is never null (ruling P46).</summary>
public sealed record AlertDto(string Id, string Level, string Text, string? Link);
/// <summary><c>Year</c> = the Rome year the figures are for (UI polish E3): the Pannello KPI label uses it.</summary>
public sealed record TaxYearDto(int Year, decimal TaxEur, decimal SetAsideEur);
public sealed record HudDto(PortfolioDto Portfolio, IReadOnlyList<QuoteDto> Quotes, FearGreedDto FearGreed, IReadOnlyList<AlertDto> Alerts, TaxYearDto TaxYear);
public sealed record CancelledDto(int Cancelled);

// ---- crypto ----
public sealed record ConnectionDto(string ExchangeId, string? ApiKeyLast4, bool SecretSet, bool PassphraseSet, bool NoWithdrawAck, bool LastTestOk,
    DateTimeOffset? LastTestAt, ExchangeCapabilities? Capabilities);
public sealed record ConnectionRequest(string? ExchangeId, string? ApiKey, string? Secret, string? Passphrase, bool NoWithdrawAck, string? Password);
public sealed record BalancePreviewDto(string Asset, decimal Total);
public sealed record ConnectionTestDto(bool Ok, string Message, long? ServerTimeSkewMs, ExchangeCapabilities? Capabilities, IReadOnlyList<BalancePreviewDto> BalancesPreview);
public sealed record BalanceItemDto(string Asset, decimal Total, decimal? EurValue);
/// <summary><c>Message</c> only when the exchange could not be read (fix round 1, R8).</summary>
public sealed record BalancesDto(DateTimeOffset? AsOf, IReadOnlyList<BalanceItemDto> Items,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message = null);
public sealed record CryptoSettingsDto(decimal BudgetEur, IReadOnlyList<string> Watchlist, StrategyConfig Strategy, IReadOnlyList<AssignedHolding> AssignedHoldings,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Warnings = null);
public sealed record CryptoSettingsRequest(decimal BudgetEur, List<string>? Watchlist, StrategyConfig? Strategy, List<AssignedHolding>? AssignedHoldings, string? Password);
public sealed record OrderDto(string ClientOrderId, string Symbol, OrderSide Side, decimal Quantity, decimal LimitPrice, decimal? StopPrice, OrderPurpose Purpose,
    string Reason, OrderState State, DateTimeOffset CreatedAt, bool IsPaper);
/// <summary>Final review F13: <c>EmergencyStopPlaced</c> is null in SIMULAZIONE and without a stop; in REALE <c>EmergencyStopPrice</c> is the open order's.</summary>
public sealed record PositionDto(string Symbol, decimal Quantity, decimal AverageEntryPrice, decimal? Last, decimal? ValueEur, decimal? PnlEur, decimal? StopPrice,
    decimal? EmergencyStopPrice, string StrategyId, bool IsPaper, bool? EmergencyStopPlaced = null, bool Stale = false, DateTimeOffset? AsOf = null);
public sealed record EligibilityDto(bool Eligible, IReadOnlyList<GateCheck> Checks);
public sealed record ModeRequest(string? Mode, string? Confirm, string? Password);
public sealed record LiveRefusedDto(string Error, string Message, IReadOnlyList<GateCheck> Checks);

// ---- stocks ----
/// <summary><c>Warnings</c>: only on PUT (final review F15), omitted otherwise.</summary>
public sealed record StockSettingsDto(decimal BudgetEur, IReadOnlyList<string> Watchlist, StrategyConfig Strategy, TaxRegime Regime,
    IReadOnlyDictionary<string, TaxCategory> TaxCategories,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Warnings = null);
public sealed record StockSettingsRequest(decimal BudgetEur, List<string>? Watchlist, StrategyConfig? Strategy, TaxRegime? Regime,
    Dictionary<string, string>? TaxCategories, string? Password);
public sealed record StockPositionDto(long Id, string Symbol, decimal Quantity, decimal AverageCostEur, decimal? Last, decimal? ValueEur, decimal? PnlEur,
    bool ManagedByBot, DateTimeOffset? AsOf, bool Stale);
public sealed record AddHoldingRequest(string? Symbol, decimal Quantity, decimal UnitCostEur, DateOnly? Date, decimal FeesEur);
/// <summary>Final review F22: quantity, average cost (EUR) and opening date can be edited too.</summary>
public sealed record PatchHoldingRequest(bool? ManagedByBot, decimal? Quantity = null, decimal? AverageCostEur = null, DateOnly? OpenedOn = null);
/// <summary>Final review F22: a sale made at the broker outside the suggestions (price in the instrument's currency).</summary>
public sealed record SaleRequest(decimal Quantity, decimal Price, decimal FeesEur, DateOnly? Date);
/// <summary><c>Warnings</c> (final review F22): symbols already in the portfolio, summed or replaced.</summary>
public sealed record ImportResultDto(int Imported, IReadOnlyList<CsvRowError> Errors, IReadOnlyList<string>? Warnings = null);
/// <summary>Final review F21: the executed values (null until executed), shown in the Eseguiti tab and corrected there.</summary>
public sealed record SuggestionDto(long Id, DateTimeOffset CreatedAt, string Symbol, OrderSide Side, decimal Quantity, decimal LimitPrice, decimal? BrokerStopPrice,
    DateTimeOffset ValidUntil, string Reason, decimal TaxEstimateEur, decimal FeeEstimateEur, SuggestionState State, DateTimeOffset DataAsOf,
    decimal? ExecutedPrice = null, decimal? ExecutedQuantity = null, decimal? ExecutedFeesEur = null, DateTimeOffset? ExecutedAt = null);
public sealed record ExecutedRequest(decimal Price, decimal Quantity, decimal FeesEur, DateTimeOffset? ExecutedAt);
public sealed record VenueCalendarDto(SessionPhase Phase, DateTimeOffset? NextOpen, IReadOnlyList<DateOnly> Holidays);
public sealed record CalendarDto(VenueCalendarDto BorsaItaliana, VenueCalendarDto Nyse, DateOnly LastMilanTradeDateThisYear, DateOnly LastNyseTradeDateThisYear);

// ---- notifications ----
public sealed record TelegramDto(bool Enabled, string? ChatId, bool TokenSet);
public sealed record EmailDto(bool Enabled, string? Host, int Port, string? User, string? To, bool PasswordSet);
public sealed record NotifyDto(TelegramDto Telegram, EmailDto Email);
public sealed record TelegramRequest(bool Enabled, string? ChatId);
public sealed record EmailRequest(bool Enabled, string? Host, int? Port, string? User, string? To);
/// <summary><c>TelegramToken</c>/<c>SmtpPassword</c>: null = unchanged, "" = removed, else stored (and the PUT needs the password).</summary>
public sealed record NotifyRequest(TelegramRequest? Telegram, EmailRequest? Email, string? TelegramToken, string? SmtpPassword, string? Password,
    string? CurrentPassword = null);
public sealed record ChannelTestDto(bool Ok, string Message);
public sealed record NotifyTestDto(ChannelTestDto Telegram, ChannelTestDto Email);

// ---- simulations and estimates ----
public sealed record BacktestRequest(List<string>? Symbols, DateOnly? From, DateOnly? To, StrategyConfig? Strategy, decimal InitialCapitalEur, decimal FeeRate,
    decimal SlippageRate, bool ApplyTaxes, TaxRegime Regime, double? InSampleFraction);
/// <summary>The <see cref="BacktestResult"/> members plus <c>Id</c> and the requested <c>InSampleFraction</c> (ruling P48).</summary>
public sealed record BacktestDto(long Id, IReadOnlyList<EquityPoint> Equity, IReadOnlyList<BacktestTrade> Trades, PerformanceStats Stats, PerformanceStats BuyAndHoldStats,
    decimal TaxesPaidEur, PerformanceStats? OutOfSample, IReadOnlyList<string> Warnings, double InSampleFraction)
{
    public static BacktestDto From(BacktestResult r, long id, double inSampleFraction) =>
        new(id, r.Equity, r.Trades, r.Stats, r.BuyAndHoldStats, r.TaxesPaidEur, r.OutOfSample, r.Warnings, inSampleFraction);
}
public sealed record BacktestListItem(long Id, DateTimeOffset CreatedAt, IReadOnlyList<string> Symbols, string StrategyKind, double Cagr, double MaxDrawdown);
public sealed record PaperResetRequest(decimal InitialEur, string? Password);
public sealed record EstimatesDto(IReadOnlyList<Estimate> Estimates, CryptoContext Crypto);

// ---- journal, tax, settings ----
/// <summary><c>Data</c> is the entry's JSON object (or null), never a string (ruling P46).</summary>
public sealed record JournalDto(long Id, DateTimeOffset Time, string Kind, MarketKind? Market, string? Symbol, string Message, JsonElement? Data);
public sealed record TaxSummaryDto(int Year, decimal TaxEur, decimal SetAsideEur, IReadOnlyList<CarriedLoss> Losses, IReadOnlyList<CarriedLoss> ExpiringThisYear,
    decimal StampDutyEstimateEur, decimal CryptoIcEstimateEur, DateOnly LastMilanTradeDate, DateOnly LastNyseTradeDate, IReadOnlyList<string> Notes);
public sealed record TaxSettingsDto(TaxRegime CryptoRegime, TaxRegime StocksRegime, IReadOnlyList<CarriedLoss> OpeningLosses, decimal DeclaredWealthEur);
public sealed record TaxSettingsRequest(TaxRegime? CryptoRegime, TaxRegime? StocksRegime, List<CarriedLoss>? OpeningLosses, decimal? DeclaredWealthEur, string? Password);
public sealed record SecurityDto(bool PasswordSet, bool LanEnabled, int LanPort,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message = null);
public sealed record SecurityRequest(string? NewPassword, string? CurrentPassword, bool? LanEnabled);
/// <summary>TaskState: "notRegistered" | "disabled" | "ready" | "running" | "unknown" (ruling P47).</summary>
/// <summary><c>LastResult</c> (final review F27): the task's last run result in hex ("0x0" = success), null when it never ran.</summary>
public sealed record AutostartDto(bool TaskRegistered, string TaskState, DateTimeOffset? LastRunAt, bool DesktopAtLogon, string? LastResult = null);
public sealed record BackupDto(string File);

/// <summary>JSON conventions: NaN and ±∞ doubles (Estimates, Indicators, stats) are written as null.</summary>
public sealed class NanAsNullDoubleConverter : JsonConverter<double>
{
    /// <summary>A number only: null into a non-nullable double is a malformed request (fix round 1, R18); <c>double?</c> keeps null.</summary>
    public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Number ? reader.GetDouble() : throw new JsonException("numero atteso");

    public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
    {
        if (double.IsFinite(value)) writer.WriteNumberValue(value);
        else writer.WriteNullValue();
    }
}

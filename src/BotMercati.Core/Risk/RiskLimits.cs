namespace BotMercati.Core.Risk;

using BotMercati.Core.Model;

public sealed record RiskLimits(decimal MaxPositionWeight = 0.10m, decimal MaxCryptoShareOfWealth = 0.20m, decimal MaxOrderEur = 500m, int MaxOrdersPerDay = 10, decimal DailyLossLimit = 0.03m, decimal MaxDrawdown = 0.15m, decimal MaxLimitOffset = 0.005m, decimal MaxSpread = 0.01m, decimal AnomalyMovePct = 0.08m, int AnomalyWindowMinutes = 5, int AnomalyPauseMinutes = 30, int MaxDataAgeSeconds = 120, int MaxClockSkewMs = 5000);

/// <param name="SymbolAnomalous">Final review F7: the order's own symbol moved more than the anomaly threshold inside the anomaly window.</param>
public sealed record RiskContext(decimal BudgetEur, decimal EquityEur, decimal PeakEquityEur, decimal DayStartEquityEur, int OrdersToday, decimal PositionValueEurAfterOrder, Quote Quote, DateTimeOffset Now, long ClockSkewMs, bool Halted, bool AnomalyPause,
    bool SymbolAnomalous = false);

public sealed record RiskDecision(bool Allowed, string? Reason, bool TriggerHalt);

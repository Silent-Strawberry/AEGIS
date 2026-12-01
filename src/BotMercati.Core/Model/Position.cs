namespace BotMercati.Core.Model;

/// <param name="ExitReference">Final review F1: the price exits are measured from (hand-over price of an assigned holding); null = AverageEntryPrice.</param>
/// <param name="BelowSmaSoldOn">Final review F5: the start date of the below-SMA episode whose half sale was already placed.</param>
public sealed record PositionState(string Symbol, decimal Quantity, decimal AverageEntryPrice, decimal HighestPriceSinceEntry, decimal InitialStopDistance, int TakeProfitStepsDone, string StrategyId, bool ManagedByBot,
    decimal? ExitReference = null, DateOnly? BelowSmaSoldOn = null);
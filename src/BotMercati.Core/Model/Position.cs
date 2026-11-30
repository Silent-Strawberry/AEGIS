namespace BotMercati.Core.Model;

public sealed record PositionState(string Symbol, decimal Quantity, decimal AverageEntryPrice, decimal HighestPriceSinceEntry, decimal InitialStopDistance, int TakeProfitStepsDone, string StrategyId, bool ManagedByBot);
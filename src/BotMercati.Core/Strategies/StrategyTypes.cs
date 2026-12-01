using System.Security.Cryptography;
using System.Text.Json;
using BotMercati.Core.Model;

namespace BotMercati.Core.Strategies;

public sealed record MarketSnapshot(Instrument Instrument, IReadOnlyList<Candle> Daily, Quote Quote, DateTimeOffset Now);
public sealed record PortfolioContext(decimal BudgetEur, decimal CashEur, IReadOnlyDictionary<string, decimal> PositionValuesEur, DateTimeOffset Now);
public enum SignalAction { None, Buy, Sell }
/// <param name="EpisodeStart">Final review F5: for the below-SMA half sale, the date of the first close of the episode (the engines store it as <see cref="PositionState.BelowSmaSoldOn"/> once the sale is placed).</param>
public sealed record Signal(SignalAction Action, string Symbol, decimal SellFraction, decimal BuyAmountEur, OrderPurpose Purpose, string Reason, decimal? StopPrice = null,
    DateOnly? EpisodeStart = null);
public interface IStrategy { string Id { get; } string ParamsHash { get; } Signal Evaluate(MarketSnapshot snapshot, PositionState? position, PortfolioContext portfolio); }
public sealed record TrendAtrParams(int SmaLong = 200, int SmaShort = 50, int RsiPeriod = 14, double RsiMaxEntry = 75, int AtrPeriod = 14, decimal AtrStopMultiplier = 3m, int MomentumLookback = 126, decimal RiskPerTrade = 0.01m, decimal MaxPositionWeight = 0.10m, decimal BelowSmaSellFraction = 0.5m, decimal[]? TakeProfitR = null, decimal TakeProfitFraction = 1m / 3m, decimal EmergencyStopFactor = 2m);
public sealed record PacParams(decimal AmountEur, int EveryDays);
public sealed record RebalanceParams(IReadOnlyDictionary<string, decimal> TargetWeights, decimal AbsoluteBand = 0.05m, decimal RelativeBand = 0.25m);
public sealed record StrategyConfig(string Kind, TrendAtrParams? Trend, PacParams? Pac, RebalanceParams? Rebalance);

internal static class ParamsHasher
{
    public static string Sha256Hex(object normalized) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(normalized))).ToLowerInvariant();
}

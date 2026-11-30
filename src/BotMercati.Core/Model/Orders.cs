namespace BotMercati.Core.Model;

public enum OrderSide { Buy, Sell }
public enum OrderPurpose { Entry, TakeProfit, StopExit, EmergencyStop, Rebalance, Pac, Manual }
public enum OrderState { Pending, Open, PartiallyFilled, Filled, Cancelled, Rejected }
public sealed record OrderRequest(string ClientOrderId, string Symbol, OrderSide Side, decimal Quantity, decimal LimitPrice, OrderPurpose Purpose, string Reason, decimal? StopPrice = null);
public sealed record OrderAck(string ClientOrderId, string? ExchangeOrderId, OrderState State, decimal FilledQuantity, decimal? AveragePrice, string? Error = null);
public sealed record Fill(string ClientOrderId, string Symbol, OrderSide Side, decimal Quantity, decimal Price, decimal Fee, string FeeCurrency, DateTimeOffset Time);
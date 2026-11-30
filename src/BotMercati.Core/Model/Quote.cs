namespace BotMercati.Core.Model;

public sealed record Quote(string Symbol, decimal Bid, decimal Ask, decimal Last, DateTimeOffset Time);
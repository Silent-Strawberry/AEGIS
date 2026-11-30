using System.Globalization;
using BotMercati.Core.Model;
using BotMercati.Core.Text;

namespace BotMercati.Engine.Exchange;

/// <summary>Precision and minimums of one market. Amount floor; price: buy floor, sell ceiling (never past the computed limit).</summary>
public sealed record MarketRules(int AmountDecimals, int PriceDecimals, decimal MinAmount, decimal MinCostEur)
{
    static readonly NumberFormatInfo It = new() { NumberDecimalSeparator = ",", NumberGroupSeparator = ".", NegativeSign = "-" };

    public decimal RoundAmount(decimal q) => Math.Round(q, AmountDecimals, MidpointRounding.ToZero);

    public decimal RoundPrice(decimal p, OrderSide side) =>
        Math.Round(p, PriceDecimals, side == OrderSide.Buy ? MidpointRounding.ToNegativeInfinity : MidpointRounding.ToPositiveInfinity);

    /// <summary>Callers pass rounded values. null = ok, else the journal reason "sotto il minimo dell'exchange (…)".</summary>
    public string? Validate(decimal quantity, decimal price)
    {
        if (quantity <= 0 || quantity < MinAmount)
            return $"sotto il minimo dell'exchange (quantità {Num(quantity)} < minimo {Num(MinAmount)})";
        var cost = quantity * price;
        if (cost < MinCostEur)
            return $"sotto il minimo dell'exchange (controvalore {ItalianNumber.FormatEur(cost)} < {ItalianNumber.FormatEur(MinCostEur)})";
        return null;
    }

    static string Num(decimal v) => v.ToString("0.############################", It);
}

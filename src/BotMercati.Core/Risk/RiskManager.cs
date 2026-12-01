namespace BotMercati.Core.Risk;

using BotMercati.Core.Model;

public sealed class RiskManager(RiskLimits limits)
{
    static readonly RiskDecision Ok = new(true, null, false);

    static RiskDecision Refuse(string reason) => new(false, reason, false);

    /// <summary>Ordini protettivi: saltano ogni limite tranne dati vecchi, orologio sfasato e quotazione non valida (C04).</summary>
    public static bool IsProtective(OrderPurpose purpose) => purpose is OrderPurpose.StopExit or OrderPurpose.EmergencyStop;

    public RiskDecision Check(OrderRequest order, RiskContext ctx)
    {
        var age = (ctx.Now - ctx.Quote.Time).TotalSeconds;
        if (age > limits.MaxDataAgeSeconds) return Refuse($"dati vecchi: quotazione di {age:0} s fa");
        if (Math.Abs(ctx.ClockSkewMs) > limits.MaxClockSkewMs) return Refuse($"orologio sfasato di {ctx.ClockSkewMs} ms rispetto all'exchange");
        var q = ctx.Quote;
        // quotazione non valida: blocca ogni ordine, anche protettivo (un limite di vendita ~0 equivale a un market sell)
        if (q.Bid <= 0 || q.Ask <= 0 || q.Ask < q.Bid || q.Last <= 0) return Refuse("quotazione non valida");
        // final review F7: no stop exit at the bottom of a wick; the resting emergency stop is never held back
        if (ctx.SymbolAnomalous && order.Purpose == OrderPurpose.StopExit) return Refuse("prezzi anomali su questo simbolo: uscita rinviata");
        if (IsProtective(order.Purpose)) return Ok;
        if (ctx.Halted) return Refuse("bot bloccato: consentite solo uscite protettive");
        if (ctx.AnomalyPause) return Refuse("pausa per prezzi anomali");
        if (ctx.OrdersToday >= limits.MaxOrdersPerDay) return Refuse($"raggiunto il massimo di {limits.MaxOrdersPerDay} ordini oggi");
        if (order.Quantity * order.LimitPrice > limits.MaxOrderEur) return Refuse($"importo dell'ordine oltre il massimo di {limits.MaxOrderEur} €");
        if (order.Side == OrderSide.Buy && order.Purpose is not (OrderPurpose.Pac or OrderPurpose.Rebalance))
        {
            if (ctx.BudgetEur <= 0) return Refuse("budget del bot non impostato");
            if (ctx.PositionValueEurAfterOrder / ctx.BudgetEur > limits.MaxPositionWeight) return Refuse("peso della posizione oltre il massimo");
        }
        var mid = (q.Ask + q.Bid) / 2;
        if ((q.Ask - q.Bid) / mid > limits.MaxSpread) return Refuse("spread troppo ampio");
        return Ok;
    }

    public decimal MarketableLimitPrice(OrderSide side, Quote quote) =>
        side == OrderSide.Sell ? quote.Bid * (1 - limits.MaxLimitOffset) : quote.Ask * (1 + limits.MaxLimitOffset);

    public bool IsAnomalous(IReadOnlyList<(DateTimeOffset Time, decimal Price)> recent, DateTimeOffset now)
    {
        var from = now.AddMinutes(-limits.AnomalyWindowMinutes);
        var prices = recent.Where(p => p.Time >= from && p.Time <= now).Select(p => p.Price).ToList();
        if (prices.Count < 2) return false;
        var min = prices.Min();
        if (min <= 0) return false;
        // soglia inclusiva: per una guardia protettiva un movimento pari all'8% conta già (spec 9.4 'più di X%')
        return prices.Max() / min - 1 >= limits.AnomalyMovePct;
    }

    public RiskDecision CheckHaltConditions(RiskContext ctx)
    {
        if (ctx.BudgetEur <= 0) return Ok;
        // la perdita giornaliera si misura sul budget del mercato (spec 17.1), non sull'equity di inizio giornata
        if (ctx.DayStartEquityEur > 0 && ctx.EquityEur <= ctx.DayStartEquityEur - ctx.BudgetEur * limits.DailyLossLimit)
            return new RiskDecision(false, "limite di perdita giornaliera raggiunto", true);
        if (ctx.EquityEur <= ctx.PeakEquityEur - ctx.BudgetEur * limits.MaxDrawdown)
            return new RiskDecision(false, "drawdown massimo raggiunto", true);
        return Ok;
    }
}

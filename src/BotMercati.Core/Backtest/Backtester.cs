using System.Collections;
using System.Globalization;
using BotMercati.Core.Model;
using BotMercati.Core.Risk;
using BotMercati.Core.Strategies;
using BotMercati.Core.Tax;

namespace BotMercati.Core.Backtest;

/// <summary>
/// Daily backtest: a signal on a close executes at the next open (with slippage and fee), stops are checked against the
/// day's low (a gap fills at the open), every order passes the risk manager, Italian taxes come from the tax engine.
/// </summary>
public static class Backtester
{
    const string FewDataWarning = "Pochi dati: meno di 300 candele";
    const string OverfitWarning = "Ottimizzare sul passato non garantisce risultati futuri.";
    const string SellCappedWarning = "Vendite ridotte al massimo per ordine";
    const string CloseOnlyTakeProfitWarning = "Prese di profitto valutate solo sulla chiusura giornaliera";   // final review M4
    const int MinCandles = 300;

    public static BacktestResult Run(BacktestConfig cfg)
    {
        var series = Prepare(cfg);
        var lastBuy = new Dictionary<string, DateTimeOffset>();
        var strategy = StrategyFactory.Create(cfg.Strategy, sym => lastBuy.TryGetValue(sym, out var t) ? t : null);
        return new Sim(cfg, series, strategy, lastBuy).Run();
    }

    /// <summary>Runs <paramref name="strategy"/>; <c>cfg.Strategy</c> is ignored.</summary>
    public static BacktestResult Run(BacktestConfig cfg, IStrategy strategy)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        return new Sim(cfg, Prepare(cfg), strategy, new Dictionary<string, DateTimeOffset>()).Run();
    }

    static DateOnly DateOf(DateTimeOffset t) => DateOnly.FromDateTime(t.UtcDateTime);
    static DateTimeOffset TimeOf(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    // controller flooring (C01): a quantity derived from an amount never overshoots it by a decimal residue
    static decimal Floor(decimal q) => Math.Round(q, 10, MidpointRounding.ToZero);

    /// <summary>Validates the config; returns each symbol's candles sorted by time (one per UTC date).</summary>
    static Dictionary<string, List<Candle>> Prepare(BacktestConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        if (cfg.Instruments is null || cfg.Instruments.Count == 0) throw new ArgumentException("Nessuno strumento per il backtest", nameof(cfg));
        var series = new Dictionary<string, List<Candle>>();
        foreach (var inst in cfg.Instruments)
        {
            if (series.ContainsKey(inst.Symbol)) throw new ArgumentException($"Strumento ripetuto nel backtest: {inst.Symbol}", nameof(cfg));
            if (cfg.Daily is null || !cfg.Daily.TryGetValue(inst.Symbol, out var raw) || raw is null || raw.Count == 0)
                throw new ArgumentException($"Nessuna candela giornaliera per {inst.Symbol}", nameof(cfg));
            if (raw.Any(c => c.Open <= 0 || c.Close <= 0))
                throw new ArgumentException($"Prezzi non validi nelle candele di {inst.Symbol}", nameof(cfg));
            var sorted = raw.OrderBy(c => c.Time).ToList();
            if (sorted.Select(c => DateOf(c.Time)).Distinct().Count() != sorted.Count)
                throw new ArgumentException($"Più candele nello stesso giorno per {inst.Symbol}", nameof(cfg));
            series[inst.Symbol] = sorted;
        }
        return series;
    }

    /// <summary>Read-only view of the first <c>count</c> candles (no copy per day).</summary>
    sealed class Prefix(List<Candle> source, int count) : IReadOnlyList<Candle>
    {
        public Candle this[int index] => (uint)index < (uint)count ? source[index] : throw new ArgumentOutOfRangeException(nameof(index));
        public int Count => count;
        public IEnumerator<Candle> GetEnumerator() { for (var i = 0; i < count; i++) yield return source[i]; }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    sealed class Sim(BacktestConfig cfg, Dictionary<string, List<Candle>> series, IStrategy strategy, Dictionary<string, DateTimeOffset> lastBuy)
    {
        readonly RiskManager rm = new(cfg.Limits);
        readonly TaxLedger tax = new(cfg.Regime);
        readonly Dictionary<string, ICostLedger> ledgers = cfg.Instruments.ToDictionary(
            i => i.Symbol, i => CostLedgerFactory.Create(CostLedgerFactory.MethodFor(cfg.Regime, i.TaxCategory)));
        readonly Dictionary<string, PositionState> positions = new();
        readonly Dictionary<string, decimal> lastClose = new();
        readonly Dictionary<string, (Signal Signal, decimal Close)> pending = new();
        readonly List<BacktestTrade> trades = new();
        decimal cash = cfg.InitialCapitalEur, taxesPaid, equity = cfg.InitialCapitalEur, peak = cfg.InitialCapitalEur, dayStart = cfg.InitialCapitalEur;
        bool halted, sellCapped;
        int refused, ordersToday, orderSeq;

        public BacktestResult Run()
        {
            var dates = series.Values.SelectMany(l => l.Select(c => DateOf(c.Time))).Distinct().OrderBy(d => d).ToList();
            var index = series.ToDictionary(kv => kv.Key, kv => kv.Value.Select((c, i) => (DateOf(c.Time), i)).ToDictionary(x => x.Item1, x => x.i));

            // buy and hold: an equal share of the capital at each instrument's first open, no taxes (ruling P14: own trade list)
            var alloc = cfg.InitialCapitalEur / cfg.Instruments.Count;
            var bhUnits = new Dictionary<string, decimal>();
            var bhTrades = new List<BacktestTrade>();
            foreach (var inst in cfg.Instruments)
            {
                var first = series[inst.Symbol][0];
                var price = first.Open * (1 + cfg.SlippageRate);
                var units = alloc / (price * (1 + cfg.FeeRate));
                bhUnits[inst.Symbol] = units;
                bhTrades.Add(new BacktestTrade(first.Time, inst.Symbol, OrderSide.Buy, units, price, units * price * cfg.FeeRate, 0m, "compra e tieni"));
            }

            var curve = new List<EquityPoint>(dates.Count);
            var exposure = new List<double>(dates.Count);
            string? haltWarning = null;
            for (var di = 0; di < dates.Count; di++)
            {
                var d = dates[di];
                ordersToday = 0;
                foreach (var inst in cfg.Instruments)
                    if (index[inst.Symbol].TryGetValue(d, out var ci)) Step(inst, ci);

                if (cfg.ApplyTaxes && cfg.Regime == TaxRegime.Dichiarativo && (di == dates.Count - 1 || dates[di + 1].Year != d.Year))
                    PayTax(tax.TaxForYear(d.Year));

                var positionsValue = positions.Sum(kv => kv.Value.Quantity * lastClose[kv.Key]);
                equity = cash + positionsValue;
                // ruling P13: the share of an instrument that has not started yet is held as cash
                var bh = cfg.Instruments.Sum(i => DateOf(series[i.Symbol][0].Time) <= d ? bhUnits[i.Symbol] * lastClose[i.Symbol] : alloc);
                curve.Add(new EquityPoint(TimeOf(d), equity, bh));
                exposure.Add(equity > 0 ? (double)(positionsValue / equity) : 0.0);

                if (!halted)
                {
                    var h = rm.CheckHaltConditions(Context(0m, new Quote("", 0m, 0m, 0m, TimeOf(d)), TimeOf(d)));
                    if (h.TriggerHalt)
                    {
                        halted = true;
                        haltWarning = string.Create(CultureInfo.InvariantCulture, $"Blocco di rischio il {d:dd/MM/yyyy}: {h.Reason}");
                    }
                }
                peak = Math.Max(peak, equity);
                dayStart = equity;
            }

            // in-sample = points [0, k) and trades before dates[k]; out-of-sample = points [k − 1, end] and the rest
            var n = dates.Count;
            var k = cfg.InSampleFraction < 1 ? (int)Math.Floor(n * cfg.InSampleFraction) : n;
            var split = k >= 2 && n - k >= 2;
            if (!split) k = n;
            var cut = split ? TimeOf(dates[k]) : DateTimeOffset.MaxValue;
            var crypto = cfg.Instruments.Any(i => i.Market == MarketKind.Crypto);

            PerformanceStats Stats(int from, int to, IReadOnlyList<BacktestTrade> segTrades, Func<EquityPoint, decimal> value, double? exp,
                IReadOnlyList<BacktestTrade>? prior = null)
            {
                var seg = curve.Skip(from).Take(to - from).ToList();
                var s = Performance.Compute(seg.Select(p => (p.Time, value(p))).ToList(), segTrades,
                    exp ?? (to > from ? exposure.Skip(from).Take(to - from).Average() : 0.0), prior);
                return crypto ? s with { Sharpe = s.Sharpe * Math.Sqrt(365.0 / 252.0) } : s;
            }

            var inSampleTrades = trades.Where(t => t.Time < cut).ToList();
            var stats = Stats(0, k, inSampleTrades, p => p.Equity, null);
            var bhStats = Stats(0, k, bhTrades.Where(t => t.Time < cut).ToList(), p => p.BuyAndHold, 1.0);
            // ruling C03: the out-of-sample WinRate walk starts from the positions bought in-sample
            var oos = split ? Stats(k - 1, n, trades.Where(t => t.Time >= cut).ToList(), p => p.Equity, null, inSampleTrades) : null;

            var warnings = new List<string>();
            if (series.Values.Any(l => l.Count < MinCandles)) warnings.Add(FewDataWarning);
            foreach (var cur in cfg.Instruments.Select(i => i.Currency)
                         .Where(c => !string.Equals(c, "EUR", StringComparison.OrdinalIgnoreCase))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
                warnings.Add($"Prezzi in {cur} non convertiti in euro: capitale, rendimenti e tasse ignorano il cambio (stima approssimata).");
            if (haltWarning is not null) warnings.Add(haltWarning);
            if (refused > 0) warnings.Add($"Ordini rifiutati dai limiti di rischio: {refused}");
            if (sellCapped) warnings.Add(SellCappedWarning);
            if (strategy.Id == "trend") warnings.Add(CloseOnlyTakeProfitWarning);
            warnings.Add(OverfitWarning);

            return new BacktestResult(curve, trades, stats, bhStats, taxesPaid, oos, warnings);
        }

        void Step(Instrument inst, int ci)
        {
            var sym = inst.Symbol;
            var candles = series[sym];
            var c = candles[ci];

            // 1. the signal of the previous close executes at this open
            if (pending.Remove(sym, out var p))
            {
                if (p.Signal.Action == SignalAction.Buy) Buy(inst, c, p.Signal, p.Close);
                else if (p.Signal.Action == SignalAction.Sell && positions.TryGetValue(sym, out var held)
                    && Sell(inst, c, held.Quantity * p.Signal.SellFraction, c.Open * (1 - cfg.SlippageRate), p.Signal.Purpose, p.Signal.Reason)
                    && p.Signal.Reason == TrendAtrStrategy.BelowSmaReason && p.Signal.EpisodeStart is { } episode && positions.TryGetValue(sym, out var after))
                    positions[sym] = after with { BelowSmaSoldOn = episode };                     // final review F5: once per episode
            }

            // 2. stop against the day's low: a gap below the stop fills at the open
            if (positions.TryGetValue(sym, out var pos) && pos.InitialStopDistance > 0)
            {
                var stop = ExitRules.StopPrice(pos);
                if (c.Low <= stop)
                    Sell(inst, c, pos.Quantity, Math.Min(c.Open, stop) * (1 - cfg.SlippageRate), OrderPurpose.StopExit, "stop (minimo del giorno)");
            }

            // 3. highest price since entry
            if (positions.TryGetValue(sym, out pos))
                positions[sym] = pos with { HighestPriceSinceEntry = Math.Max(pos.HighestPriceSinceEntry, c.High) };
            lastClose[sym] = c.Close;

            // 4. evaluate on the close; the signal waits for the next open
            var now = c.Time.AddDays(1);
            var snapshot = new MarketSnapshot(inst, new Prefix(candles, ci + 1), new Quote(sym, c.Close, c.Close, c.Close, now), now);
            var values = positions.ToDictionary(kv => kv.Key, kv => kv.Value.Quantity * lastClose[kv.Key]);
            var signal = strategy.Evaluate(snapshot, positions.GetValueOrDefault(sym), new PortfolioContext(cfg.InitialCapitalEur, cash, values, now));
            if (signal.Action != SignalAction.None) pending[sym] = (signal, c.Close);
        }

        void Buy(Instrument inst, Candle c, Signal s, decimal signalClose)
        {
            var sym = inst.Symbol;
            var price = c.Open * (1 + cfg.SlippageRate);
            var spend = Math.Min(Math.Min(s.BuyAmountEur, cash), cfg.Limits.MaxOrderEur);
            if (spend <= 0) return;                                                     // ruling P04
            var qty = Shares(inst, spend / (price * (1 + cfg.FeeRate)));
            while (qty > 0 && qty * price + Fee(inst, qty * price) > spend) qty = Shares(inst, qty - 1);   // M4: the minimum fee fits too
            if (qty <= 0) return;                                                       // ruling P04
            var pos = positions.GetValueOrDefault(sym);
            if (!Allowed(sym, c, OrderSide.Buy, qty, price, s.Purpose, s.Reason, ((pos?.Quantity ?? 0m) + qty) * price)) return;

            var fee = Fee(inst, qty * price);
            cash -= qty * price + fee;
            var ledger = ledgers[sym];
            ledger.Buy(c.Time, qty, qty * price + (TaxRates.FeesDeductible(inst.TaxCategory) ? fee : 0m));   // ruling P09
            positions[sym] = pos is null
                ? new PositionState(sym, ledger.Quantity, price, price, s.StopPrice is { } sp ? Math.Max(0m, signalClose - sp) : 0m, 0, strategy.Id, true)
                : pos with
                {
                    Quantity = ledger.Quantity,
                    AverageEntryPrice = (pos.Quantity * pos.AverageEntryPrice + qty * price) / (pos.Quantity + qty),
                    HighestPriceSinceEntry = Math.Max(pos.HighestPriceSinceEntry, price),
                };
            lastBuy[sym] = c.Time;
            Record(new BacktestTrade(c.Time, sym, OrderSide.Buy, qty, price, fee, 0m, s.Reason));
        }

        bool Sell(Instrument inst, Candle c, decimal qty, decimal price, OrderPurpose purpose, string reason)
        {
            var sym = inst.Symbol;
            if (!positions.TryGetValue(sym, out var pos)) return false;                 // ruling P04
            var ledger = ledgers[sym];
            qty = Math.Min(Shares(inst, qty), ledger.Quantity);
            var capped = false;
            if (!RiskManager.IsProtective(purpose) && price > 0)                        // ruling C01: stop exits are never capped
            {
                var cap = Shares(inst, cfg.Limits.MaxOrderEur / price);
                if (cap < qty) { qty = cap; capped = true; }
            }
            if (qty <= 0) return false;                                                 // ruling P04
            if (!Allowed(sym, c, OrderSide.Sell, qty, price, purpose, reason, (pos.Quantity - qty) * price)) return false;

            var fee = Fee(inst, qty * price);
            cash += qty * price - fee;
            var cost = ledger.Sell(c.Time, qty);
            var taxEur = 0m;
            if (cfg.ApplyTaxes)
            {
                // ruling P10: the realization date is the candle's own UTC date
                var o = tax.Record(new Realization(sym, inst.TaxCategory, DateOf(c.Time), qty * price, cost, fee));
                taxEur = o.TaxEur;
                if (cfg.Regime == TaxRegime.Amministrato) PayTax(o.TaxEur);
            }
            if (ledger.Quantity <= 0) positions.Remove(sym);
            else positions[sym] = pos with
            {
                Quantity = ledger.Quantity,
                TakeProfitStepsDone = pos.TakeProfitStepsDone + (purpose == OrderPurpose.TakeProfit ? 1 : 0),
            };
            sellCapped |= capped;
            Record(new BacktestTrade(c.Time, sym, OrderSide.Sell, qty, price, fee, taxEur, reason), purpose);
            return true;
        }

        // ruling C02: a tax payment is a withdrawal, not a trading loss, so the halt references drop with the cash
        void PayTax(decimal amount)
        {
            cash -= amount;
            taxesPaid += amount;
            dayStart -= amount;
            peak -= amount;
        }

        bool Allowed(string sym, Candle c, OrderSide side, decimal qty, decimal price, OrderPurpose purpose, string reason, decimal positionValueAfter)
        {
            var order = new OrderRequest($"bt-{++orderSeq}", sym, side, qty, price, purpose, reason);
            var decision = rm.Check(order, Context(positionValueAfter, new Quote(sym, price, price, price, c.Time), c.Time));
            if (!decision.Allowed) refused++;
            return decision.Allowed;
        }

        RiskContext Context(decimal positionValueAfter, Quote quote, DateTimeOffset now) =>
            new(cfg.InitialCapitalEur, equity, peak, dayStart, ordersToday, positionValueAfter, quote, now, 0, halted, false);

        void Record(BacktestTrade t, OrderPurpose purpose = OrderPurpose.Entry)
        {
            trades.Add(t);
            if (!RiskManager.IsProtective(purpose)) ordersToday++;                     // final review M4: as live (A2), stops never use up the day's orders
        }

        // final review M4: whole shares and the broker's minimum fee for stocks (when the config asks for it)
        decimal Shares(Instrument inst, decimal q) => cfg.StockWholeShares && inst.Market == MarketKind.Stock ? Math.Floor(q) : Floor(q);
        decimal Fee(Instrument inst, decimal notional) => inst.Market == MarketKind.Stock && cfg.StockFeeMinEur > 0
            ? Math.Max(notional * cfg.FeeRate, cfg.StockFeeMinEur) : notional * cfg.FeeRate;
    }
}

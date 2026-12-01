using BotMercati.Core.Model;

namespace BotMercati.Core.Tax;

public sealed record Realization(string Symbol, TaxCategory Category, DateOnly Date, decimal ProceedsEur, decimal CostEur, decimal FeesEur);

public sealed record CarriedLoss(Basket Basket, int YearRealized, decimal RemainingEur)
{
    public int LastUsableYear => YearRealized + 4;
}

public sealed record TaxOutcome(decimal GainEur, decimal TaxableEur, decimal TaxEur, decimal LossUsedEur, decimal LossAddedEur, string Note);

/// <summary>
/// Italian tax engine: loss baskets (zainetto: realization year + 4), Amministrato (chronological offset,
/// tax withheld per realization) versus Dichiarativo (annual netting). Realizations must be recorded in date order.
/// </summary>
public sealed class TaxLedger
{
    sealed record Rec(Realization R, decimal Gain);

    readonly List<CarriedLoss> _opening;
    readonly List<CarriedLoss> _ammLosses; // Amministrato live state
    readonly Dictionary<int, decimal> _ammTax = new();
    readonly List<Rec> _records = new();
    DateOnly? _lastDate;

    public TaxLedger(TaxRegime regime, IEnumerable<CarriedLoss>? openingLosses = null)
    {
        Regime = regime;
        _opening = new List<CarriedLoss>();
        foreach (var l in openingLosses ?? Array.Empty<CarriedLoss>())
        {
            if (l.RemainingEur < 0m) throw new ArgumentException("Le minusvalenze residue non possono essere negative", nameof(openingLosses));
            if (l.Basket == Basket.Crypto && l.YearRealized < TaxRates.FirstCryptoLossYear)
                throw new ArgumentException($"Le minusvalenze crypto prima del {TaxRates.FirstCryptoLossYear} non sono riportabili", nameof(openingLosses));
            Add(_opening, l.Basket, l.YearRealized, l.RemainingEur);
        }
        _ammLosses = new List<CarriedLoss>(_opening);
    }

    public TaxRegime Regime { get; }

    public IReadOnlyList<CarriedLoss> Losses =>
        Sorted(Regime == TaxRegime.Amministrato ? _ammLosses : (_records.Count == 0 ? _opening : Replay(_records[^1].R.Date.Year).Carried));

    public decimal TaxForYear(int year)
    {
        if (Regime == TaxRegime.Amministrato) return _ammTax.TryGetValue(year, out var t) ? t : 0m;
        if (_records.Count == 0 || year < _records[0].R.Date.Year) return 0m;
        return Replay(year).TaxByYear.TryGetValue(year, out var v) ? v : 0m;
    }

    public IReadOnlyList<CarriedLoss> ExpiringAtEndOf(int year) =>
        Losses.Where(l => l.LastUsableYear == year && l.RemainingEur > 0m).ToList();

    public TaxOutcome Record(Realization r)
    {
        if (_lastDate is { } last && r.Date < last)
            throw new ArgumentException("Le realizzazioni vanno registrate in ordine di data", nameof(r));

        var gain = Round(r.ProceedsEur - r.CostEur - (TaxRates.FeesDeductible(r.Category) ? r.FeesEur : 0m));
        var outcome = Regime == TaxRegime.Amministrato ? RecordAmministrato(r, gain) : RecordDichiarativo(r, gain);
        _lastDate = r.Date;
        return outcome;
    }

    TaxOutcome RecordAmministrato(Realization r, decimal gain)
    {
        var year = r.Date.Year;
        _ammLosses.RemoveAll(l => l.LastUsableYear < year);
        var share = TaxRates.TaxableShare(r.Category);
        var rate = TaxRates.RateFor(r.Category, r.Date);
        var basket = TaxRates.BasketFor(r.Category);
        decimal taxable = 0m, tax = 0m, used = 0m, added = 0m;
        string note;

        if (gain > 0m)
        {
            if (basket is null)
            {
                taxable = gain;
                tax = Round(gain * rate);
                note = "Reddito di capitale (ETF/fondi): non compensabile";
            }
            else
            {
                taxable = Round(gain * share);
                used = Use(_ammLosses, basket.Value, year, taxable);
                tax = Round((taxable - used) * rate / share);
                note = used > 0m ? "Plusvalenza compensata con minusvalenze pregresse" : "Plusvalenza tassata alla fonte";
            }
        }
        else if (gain < 0m)
        {
            added = CarriableLoss(r, gain);
            if (added > 0m) Add(_ammLosses, LossBasket(r.Category), year, added);
            note = added > 0m ? $"Minusvalenza nello zainetto, utilizzabile fino al {year + 4}" : "Minusvalenza non riportabile";
        }
        else note = "Nessuna plusvalenza";

        _ammTax[year] = (_ammTax.TryGetValue(year, out var cur) ? cur : 0m) + tax;
        return new TaxOutcome(gain, taxable, tax, used, added, note);
    }

    TaxOutcome RecordDichiarativo(Realization r, decimal gain)
    {
        var year = r.Date.Year;
        var before = TaxForYear(year);
        _records.Add(new Rec(r, gain));
        var after = TaxForYear(year);
        var share = TaxRates.TaxableShare(r.Category);
        var taxable = gain > 0m ? Round(gain * share) : 0m;
        var added = gain < 0m ? CarriableLoss(r, gain) : 0m;
        return new TaxOutcome(gain, taxable, after - before, 0m, added, "Dichiarativo: compensazione sul saldo annuo");
    }

    // ---- helpers ----

    static decimal Round(decimal x) => Math.Round(x, 2, MidpointRounding.AwayFromZero);

    static Basket LossBasket(TaxCategory c) => TaxRates.BasketFor(c) ?? Basket.Financial;

    /// <summary>Loss amount that goes into the zainetto (0 when not carriable).</summary>
    static decimal CarriableLoss(Realization r, decimal gain)
    {
        if (gain >= 0m) return 0m;
        if (LossBasket(r.Category) == Basket.Crypto && r.Date.Year < TaxRates.FirstCryptoLossYear) return 0m;
        return Round(-gain * TaxRates.TaxableShare(r.Category));
    }

    static IReadOnlyList<CarriedLoss> Sorted(IEnumerable<CarriedLoss> l) =>
        l.OrderBy(x => x.YearRealized).ThenBy(x => x.Basket).ToList();

    static void Add(List<CarriedLoss> list, Basket basket, int year, decimal amount)
    {
        if (amount <= 0m) return;
        var i = list.FindIndex(l => l.Basket == basket && l.YearRealized == year);
        if (i >= 0) list[i] = list[i] with { RemainingEur = list[i].RemainingEur + amount };
        else list.Add(new CarriedLoss(basket, year, amount));
    }

    /// <summary>Consumes up to <paramref name="amount"/> from usable losses of the basket, oldest first; returns the amount used.</summary>
    static decimal Use(List<CarriedLoss> list, Basket basket, int year, decimal amount)
    {
        decimal used = 0m;
        foreach (var l in list.Where(l => l.Basket == basket && l.YearRealized <= year && year <= l.LastUsableYear)
                              .OrderBy(l => l.YearRealized).ToList())
        {
            if (used >= amount) break;
            var take = Math.Min(l.RemainingEur, amount - used);
            used += take;
            var i = list.IndexOf(l);
            if (l.RemainingEur - take <= 0m) list.RemoveAt(i);
            else list[i] = l with { RemainingEur = l.RemainingEur - take };
        }
        return used;
    }

    (List<CarriedLoss> Carried, Dictionary<int, decimal> TaxByYear) Replay(int targetYear)
    {
        var carried = new List<CarriedLoss>(_opening);
        var taxByYear = new Dictionary<int, decimal>();
        for (var y = _records[0].R.Date.Year; y <= targetYear; y++)
        {
            carried.RemoveAll(l => l.LastUsableYear < y);
            var inYear = _records.Where(x => x.R.Date.Year == y).ToList();
            var taxY = 0m;

            foreach (var x in inYear.Where(x => x.Gain > 0m && TaxRates.BasketFor(x.R.Category) is null))
                taxY += Round(x.Gain * TaxRates.RateFor(x.R.Category, x.R.Date));

            foreach (var b in new[] { Basket.Financial, Basket.Crypto })
            {
                var sameL = inYear.Where(x => LossBasket(x.R.Category) == b).Sum(x => CarriableLoss(x.R, x.Gain));
                foreach (var x in inYear.Where(x => x.Gain > 0m && TaxRates.BasketFor(x.R.Category) == b))
                {
                    var share = TaxRates.TaxableShare(x.R.Category);
                    var rate = TaxRates.RateFor(x.R.Category, x.R.Date);
                    var t = Round(x.Gain * share);
                    var fromSame = Math.Min(sameL, t);
                    sameL -= fromSame;
                    t -= fromSame;
                    t -= Use(carried, b, y, t);
                    taxY += Round(t * rate / share);
                }
                Add(carried, b, y, sameL);
            }
            taxByYear[y] = taxY;
        }
        return (carried, taxByYear);
    }
}

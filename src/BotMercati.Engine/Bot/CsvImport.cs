using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BotMercati.Core.Text;

namespace BotMercati.Engine.Bot;

public sealed record CsvHolding(int Row, string Symbol, decimal Quantity, decimal AverageCostEur, DateOnly? Date, decimal FeesEur);
public sealed record CsvRowError(int Row, string Message);
public sealed record CsvImportResult(IReadOnlyList<CsvHolding> Rows, IReadOnlyList<CsvRowError> Errors);

/// <summary>Parser for Italian broker exports (spec 17: monitor-only import). A bad row is reported and never stops the others.</summary>
public static class CsvImport
{
    static readonly Regex Plain = new(@"^[+-]?[0-9]+(\.[0-9]+)?$", RegexOptions.CultureInvariant);
    /// <summary>Final review F18: "1.200" in a comma file is 1,2 or 1200: refused, never guessed ("0.123" can only be 0,123).</summary>
    static readonly Regex ThousandsDots = new(@"^[+-]?[1-9]\d{0,2}(\.\d{3})+$", RegexOptions.CultureInvariant);
    static readonly string[] DateFormats = ["dd/MM/yyyy", "yyyy-MM-dd", "dd-MM-yyyy", "dd.MM.yyyy"];
    static readonly string[] SymbolNames = ["simbolo", "symbol", "titolo"];
    static readonly string[] QuantityNames = ["quantita", "quantity", "qty"];
    static readonly string[] CostNames = ["prezzo medio", "prezzo medio di carico", "average cost", "avg cost"];
    static readonly string[] DateNames = ["data", "date"];
    static readonly string[] FeeNames = ["commissioni", "fees"];

    public static CsvImportResult Parse(string text)
    {
        var rows = new List<CsvHolding>(); var errors = new List<CsvRowError>();
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        var lines = Regex.Split(text, "\r\n|\n|\r");      // CRLF, LF or CR: the checkout's line endings never matter

        var h = 0;
        while (h < lines.Length && lines[h].Trim().Length == 0) h++;
        if (h == lines.Length) return new CsvImportResult(rows, [new CsvRowError(1, "Riga 1: intestazione mancante: Simbolo, Quantità o Prezzo medio")]);

        var semicolon = lines[h].Contains(';');
        var sep = semicolon ? ';' : ',';
        var header = Split(lines[h], sep).Select(Normalize).ToList();
        int Col(string[] names) => header.FindIndex(n => names.Contains(n));
        int cSym = Col(SymbolNames), cQty = Col(QuantityNames), cCost = Col(CostNames), cDate = Col(DateNames), cFee = Col(FeeNames);
        if (cSym < 0 || cQty < 0 || cCost < 0)
            return new CsvImportResult(rows, [new CsvRowError(h + 1, $"Riga {h + 1}: intestazione mancante: Simbolo, Quantità o Prezzo medio")]);

        for (var i = h + 1; i < lines.Length; i++)
        {
            if (lines[i].Trim().Length == 0) continue;
            var n = i + 1;
            var f = Split(lines[i], sep);
            if (f.All(x => x.Length == 0)) continue;                      // ";;;;" from Excel is a blank line
            string? problem = null;
            string symbol = ""; decimal qty = 0, cost = 0, fees = 0; DateOnly? date = null;

            if (f.Count != header.Count) problem = "numero di colonne errato";
            else if (!semicolon && new[] { cQty, cCost, cFee }.Where(c => c >= 0).Select(c => f[c]).FirstOrDefault(v => ThousandsDots.IsMatch(v)) is { } ambiguous)
                problem = $"numero ambiguo \"{ambiguous}\": usa ; come separatore o scrivi {ambiguous.Replace(".", "")}";
            else
            {
                symbol = f[cSym].ToUpperInvariant();
                if (symbol.Length == 0) problem = "simbolo mancante";
                else if (!TryNumber(f[cQty], semicolon, out qty) || qty <= 0) problem = $"quantità non valida \"{f[cQty]}\"";
                else if (!TryNumber(f[cCost], semicolon, out cost) || cost < 0) problem = $"prezzo medio non valido \"{f[cCost]}\"";
                else if (cDate >= 0 && f[cDate].Length > 0)
                {
                    if (DateOnly.TryParseExact(f[cDate], DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) date = d;
                    else problem = $"data non valida \"{f[cDate]}\"";
                }
                if (problem is null && cFee >= 0 && f[cFee].Length > 0 && (!TryNumber(f[cFee], semicolon, out fees) || fees < 0))
                    problem = $"commissioni non valide \"{f[cFee]}\"";
            }
            if (problem is not null) errors.Add(new CsvRowError(n, $"Riga {n}: {problem}"));
            else rows.Add(new CsvHolding(n, symbol, qty, cost, date, fees));
        }
        return new CsvImportResult(rows, errors);
    }

    static bool TryNumber(string raw, bool italianOnly, out decimal value)
    {
        if (!italianOnly && Plain.IsMatch(raw)) return decimal.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
        return ItalianNumber.TryParseDecimal(raw, out value);
    }

    static string Normalize(string name)
    {
        var d = name.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var c in d) if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    /// <summary>One physical line, RFC-4180 quotes; every field is trimmed of whitespace and stray CR/LF.</summary>
    static List<string> Split(string line, char sep)
    {
        var fields = new List<string>(); var cur = new StringBuilder(); var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"') { if (i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; } else quoted = false; }
                else cur.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == sep) { fields.Add(cur.ToString().Trim()); cur.Clear(); }
            else cur.Append(c);
        }
        fields.Add(cur.ToString().Trim());
        return fields;
    }
}

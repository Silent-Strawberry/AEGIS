using System.Globalization;
using System.Text.RegularExpressions;

namespace BotMercati.Core.Text;

public static class ItalianNumber
{
    // final review F18: the first group of a thousands-grouped number is never zero ("0.123" is rejected, not read as 123)
    private static readonly Regex Shape = new(
        @"^[+-]?(?:[1-9][0-9]{0,2}(?:\.[0-9]{3})+|[0-9]+)(?:,[0-9]+)?$", RegexOptions.CultureInvariant);

    private static readonly char[] Trim = { ' ', '\t', '\u00A0', '\u202F' };

    private static readonly NumberFormatInfo Nfi = new()
    {
        NumberDecimalSeparator = ",",
        NumberGroupSeparator = ".",
        NumberGroupSizes = new[] { 3 },
        NegativeSign = "-",
    };

    public static bool TryParseDecimal(string? text, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrEmpty(text)) return false;
        var s = text.Replace("€", "").Trim(Trim);
        if (s.Length == 0 || !Shape.IsMatch(s)) return false;
        s = s.Replace(".", "").Replace(',', '.');
        if (decimal.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var v))
        {
            value = v;
            return true;
        }
        return false;
    }

    public static string FormatEur(decimal value) => value.ToString("#,##0.00", Nfi) + " €";

    public static string FormatPercent(double value, int decimals = 1)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return "—";
        return (value * 100).ToString("F" + decimals, Nfi) + "%";
    }

    /// <summary>
    /// UI polish U10: <paramref name="shown"/> (a number as displayed, e.g. "8,2%") preceded by "del", "dell'" or "dello", as
    /// Italian reads the number: "dello 0,3%" (zero), "dell'8,2%" (otto; also uno, undici, ottanta…, ottocento…, ottomila…),
    /// "del 18,0%" (diciotto) otherwise. The integer part decides; a leading sign reads "più"/"meno", so it takes "del".
    /// </summary>
    public static string WithDel(string shown) => WithArticle(shown, "del ", "dell'", "dello ");

    /// <summary>UI polish fix round 1 (4i): the same rule for the definite article: "lo 0%", "l'8%", "l'11%", "il 18%", "il 20%".</summary>
    public static string WithIl(string shown) => WithArticle(shown, "il ", "l'", "lo ");

    static string WithArticle(string? shown, string consonant, string vowel, string zero)
    {
        var s = shown ?? "";
        var end = 0;
        while (end < s.Length && (char.IsAsciiDigit(s[end]) || s[end] == '.')) end++;
        var digits = s[..end].Replace(".", "", StringComparison.Ordinal);
        if (digits.Length == 0 || !long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return consonant + s;
        if (n == 0) return zero + s;
        return (StartsWithVowelSound(n) ? vowel : consonant) + s;
    }

    // n ≥ 1, by its Italian words: uno, otto, undici, ottanta…, ottocento…, ottomila…, undicimila…, un milione, un miliardo
    static bool StartsWithVowelSound(long n)
    {
        if (n >= 1_000_000_000) { var b = n / 1_000_000_000; return b == 1 || StartsWithVowelSound(b); }
        if (n >= 1_000_000) { var m = n / 1_000_000; return m == 1 || StartsWithVowelSound(m); }
        if (n >= 1_000) { var t = n / 1_000; return t != 1 && StartsWithVowelSound(t); }   // "mille…" vs "ottomila…"
        if (n >= 100) return n / 100 == 8;                                                  // "cento…" vs "ottocento…"
        return n is 1 or 8 or 11 || n / 10 == 8;
    }
}
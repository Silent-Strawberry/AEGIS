using System.Globalization;
using System.Text.RegularExpressions;

namespace BotMercati.Core.Text;

public static class ItalianNumber
{
    private static readonly Regex Shape = new(
        @"^[+-]?(?:[0-9]{1,3}(?:\.[0-9]{3})+|[0-9]+)(?:,[0-9]+)?$", RegexOptions.CultureInvariant);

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
}
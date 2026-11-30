namespace BotMercati.Engine.Bot;

/// <summary>Mandatory review alerts at −20 % and −35 % from the average price (spec 9.3), each level once per position (ruling P34).</summary>
public static class ReviewAlerts
{
    /// <summary>"35" when the drop reaches −35 % and was not reported yet; "20" at −20 % with nothing reported; else null.</summary>
    public static string? NextLevel(decimal drop, string? stored)
    {
        if (drop <= -0.35m && stored != "35") return "35";
        if (drop <= -0.20m && stored is null) return "20";
        return null;
    }

    public static string Message(string symbol, string level, string lastText, DateTimeOffset at) =>
        $"Revisione obbligatoria: {symbol} a -{level}% dal prezzo medio ({lastText} alle {BotText.RomeHhMm(at)})";
}

using System.Globalization;
using System.Text.Json;

namespace BotMercati.Engine.Market;

public sealed record FearGreedReading(int Value, string Label, DateTimeOffset AsOf);

/// <summary>alternative.me Fear &amp; Greed index. Any error gives null.</summary>
public sealed class FearGreedClient
{
    readonly HttpClient _http;
    public FearGreedClient(HttpClient http) => _http = http;

    public async Task<FearGreedReading?> GetAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync("https://api.alternative.me/fng/?limit=1", ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var d = doc.RootElement.GetProperty("data")[0];
            if (!int.TryParse(d.GetProperty("value").GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value is < 0 or > 100) return null;
            if (!long.TryParse(d.GetProperty("timestamp").GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ts)) return null;
            var label = d.TryGetProperty("value_classification", out var c) ? c.GetString() ?? "" : "";
            return new FearGreedReading(value, Italian(label), DateTimeOffset.FromUnixTimeSeconds(ts));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    static string Italian(string label) => label.Trim() switch
    {
        "Extreme Fear" => "Paura estrema",
        "Fear" => "Paura",
        "Neutral" => "Neutrale",
        "Greed" => "Avidità",
        "Extreme Greed" => "Avidità estrema",
        var other => other,
    };
}

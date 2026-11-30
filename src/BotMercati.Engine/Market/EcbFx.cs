using System.Globalization;
using System.Xml.Linq;
using BotMercati.Core.Time;
using BotMercati.Engine.Data;
using Microsoft.Extensions.Logging;

namespace BotMercati.Engine.Market;

public interface IFxRates
{
    /// <summary>EUR per one unit of <paramref name="currency"/> on or just before <paramref name="date"/> (EUR is 1).
    /// Documented exception to the "data clients never throw" rule: throws <see cref="InvalidOperationException"/>
    /// ("Cambio BCE non disponibile per …") when no rate exists within 7 days. Callers catch it and skip the work or show "—".</summary>
    Task<decimal> EurPerUnitAsync(string currency, DateOnly date, CancellationToken ct);
}

/// <summary>ECB reference rates, cached in the fx table.</summary>
public sealed class EcbFx : IFxRates
{
    const string Hist90 = "https://www.ecb.europa.eu/stats/eurofxref/eurofxref-hist-90d.xml";
    const string Daily = "https://www.ecb.europa.eu/stats/eurofxref/eurofxref-daily.xml";
    static readonly TimeSpan DownloadEvery = TimeSpan.FromHours(1);

    readonly HttpClient _http;
    readonly FxRepository _repo;
    readonly IClock _clock;
    readonly ILogger<EcbFx>? _log;
    readonly SemaphoreSlim _gate = new(1, 1);
    DateTimeOffset? _lastHistDownload;

    public EcbFx(HttpClient http, FxRepository repo, IClock clock, ILogger<EcbFx>? log = null)
    { _http = http; _repo = repo; _clock = clock; _log = log; }

    public async Task<decimal> EurPerUnitAsync(string currency, DateOnly date, CancellationToken ct)
    {
        var cur = currency.Trim().ToUpperInvariant();
        if (cur == "EUR") return 1m;
        var rate = _repo.GetOnOrBefore(cur, date);
        if (rate is null)
        {
            await DownloadHistoryIfDueAsync(ct);
            rate = _repo.GetOnOrBefore(cur, date);
        }
        if (rate is null || rate.UnitsPerEur <= 0) throw new InvalidOperationException($"Cambio BCE non disponibile per {cur} al {date:yyyy-MM-dd}");
        return Math.Round(1m / rate.UnitsPerEur, 10);
    }

    public async Task<bool> RefreshAsync(CancellationToken ct)
    {
        try
        {
            var xml = await GetAsync(Daily, ct);
            _repo.Upsert(Parse(xml));
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _log?.LogWarning("BCE: aggiornamento giornaliero non riuscito: {Message}", ex.Message); return false; }
    }

    async Task DownloadHistoryIfDueAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var now = _clock.UtcNow;
            if (_lastHistDownload is { } last && now - last < DownloadEvery) return;
            _lastHistDownload = now;
            try { _repo.Upsert(Parse(await GetAsync(Hist90, ct))); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _log?.LogWarning("BCE: download storico non riuscito: {Message}", ex.Message); }
        }
        finally { _gate.Release(); }
    }

    async Task<string> GetAsync(string url, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    static List<FxRate> Parse(string xml)
    {
        var list = new List<FxRate>();
        var doc = XDocument.Parse(xml);
        foreach (var day in doc.Descendants().Where(e => e.Name.LocalName == "Cube" && e.Attribute("time") is not null))
        {
            if (!DateOnly.TryParseExact(day.Attribute("time")!.Value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;
            foreach (var c in day.Elements().Where(e => e.Name.LocalName == "Cube"))
            {
                var cur = c.Attribute("currency")?.Value.Trim().ToUpperInvariant();
                if (string.IsNullOrEmpty(cur)) continue;
                if (!decimal.TryParse(c.Attribute("rate")?.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) || rate <= 0) continue;
                list.Add(new FxRate(date, cur, rate));
            }
        }
        return list;
    }
}

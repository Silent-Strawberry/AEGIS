namespace BotMercati.Engine.Exchange;

public sealed record ExchangeInfo(string Id, string Name, bool MicaAuthorizedHint, string Note);

/// <summary>How our client order ids (UUIDs, spec 18.1) reach the exchange.</summary>
public enum ClientIdStyle { None, Raw, Uuid, Alnum }

/// <summary>Per-exchange specifics (spec 18): Bitvavo trades need a symbol, OKX stops are algo/trigger orders, Coinbase client id param.</summary>
public sealed record ExchangeProfile(string Id, ClientIdStyle ClientIdStyle, int MaxCandlesPerRequest, bool RequiresPassphrase,
    bool TradesNeedSymbol = false, bool StopsAreTriggerOrders = false, string ClientIdParam = "clientOrderId");

public static class ExchangeCatalog
{
    const string Esma = "verifica nel registro ESMA dei CASP";

    /// <summary>Spec 18 order: reference exchange first, then the second choice, then the other selectable ones.</summary>
    public static IReadOnlyList<ExchangeInfo> All { get; } = new[]
    {
        new ExchangeInfo("bitvavo", "Bitvavo", true, "exchange di riferimento; licenza MiCA (AFM, giugno 2025); " + Esma),
        new ExchangeInfo("myokx", "OKX UE", true, "seconda scelta; " + Esma),
        new ExchangeInfo("kraken", "Kraken", true, "licenza MiCA (Banca Centrale d'Irlanda, giugno 2025); " + Esma),
        new ExchangeInfo("coinbase", "Coinbase", true, Esma),
        new ExchangeInfo("bitstamp", "Bitstamp", true, Esma),
        new ExchangeInfo("onetrading", "Bitpanda / One Trading", true, Esma),
        new ExchangeInfo("binance", "Binance", false, "non autorizzata in Italia (MiCA)"),
    };

    // valori da verificare sulla documentazione API dell'exchange
    static readonly Dictionary<string, ExchangeProfile> Profiles = new[]
    {
        new ExchangeProfile("bitvavo", ClientIdStyle.Uuid, 1440, false, TradesNeedSymbol: true),
        new ExchangeProfile("myokx", ClientIdStyle.Alnum, 300, true, StopsAreTriggerOrders: true),
        new ExchangeProfile("kraken", ClientIdStyle.Uuid, 720, false),
        new ExchangeProfile("coinbase", ClientIdStyle.Raw, 300, false, ClientIdParam: "client_order_id"),
        new ExchangeProfile("bitstamp", ClientIdStyle.Raw, 1000, false),
        new ExchangeProfile("onetrading", ClientIdStyle.Uuid, 500, false),
        new ExchangeProfile("binance", ClientIdStyle.Raw, 1000, false),
    }.ToDictionary(p => p.Id, StringComparer.Ordinal);

    public static ExchangeProfile ProfileFor(string exchangeId) =>
        Profiles.TryGetValue(exchangeId, out var p) ? p : new ExchangeProfile(exchangeId, ClientIdStyle.None, 500, false);
}

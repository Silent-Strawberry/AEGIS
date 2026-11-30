namespace BotMercati.Core.Model;

public enum MarketKind { Crypto, Stock }
public enum Venue { BorsaItaliana, Nyse, Crypto }
public enum TaxCategory { Financial, GovBond, Fund, Crypto, EmtEuro }
public sealed record Instrument(string Symbol, MarketKind Market, Venue Venue, string Currency, TaxCategory TaxCategory, string DisplayName);
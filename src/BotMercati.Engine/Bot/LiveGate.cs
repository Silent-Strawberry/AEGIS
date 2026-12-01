using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Risk;
using BotMercati.Core.Strategies;
using BotMercati.Core.Time;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;

namespace BotMercati.Engine.Bot;

public sealed record GateCheck(string Id, string Label, bool Ok, string Detail);
public sealed record GateResult(bool Eligible, IReadOnlyList<GateCheck> Checks);
/// <summary>Error: <c>confirm_required</c> | <c>live_not_allowed</c> | <c>wrong_password</c>. <c>Gate</c> always carries the checks.</summary>
public sealed record ActivationResult(bool Ok, string? Error, GateResult Gate);

/// <summary>
/// The only way to REALE (spec 17/18): connection test, "no withdraw" confirmation, budget, app password, a backtest of the chosen strategy
/// and 7 days of SIMULAZIONE with the same strategy and limits (clock in kv: <c>paper.since</c>, <c>paper.last_seen</c>, <c>paper.fingerprint</c>).
/// </summary>
public sealed class LiveGate
{
    const string SinceKey = "paper.since", LastSeenKey = "paper.last_seen", FingerprintKey = "paper.fingerprint";
    static readonly TimeSpan RequiredPaper = TimeSpan.FromDays(7);

    // P38: decimals hash by value, not by scale (0.10m and 0.1 are the same limit).
    static readonly JsonSerializerOptions HashJson = new() { Converters = { new NormalizedDecimal() } };

    sealed class NormalizedDecimal : JsonConverter<decimal>
    {
        public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString("G29", CultureInfo.InvariantCulture));
    }

    readonly Repositories _repo;
    readonly Journal _journal;
    readonly BotState _state;
    readonly Func<AppConfig> _config;
    readonly IClock _clock;

    public LiveGate(Repositories repo, Journal journal, BotState state, Func<AppConfig> config, IClock clock)
    { _repo = repo; _journal = journal; _state = state; _config = config; _clock = clock; }

    public static string LimitsHash(RiskLimits limits) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(limits, HashJson))).ToLowerInvariant();

    static string ParamsHashOf(AppConfig cfg) => StrategyFactory.Create(cfg.Crypto.Strategy).ParamsHash;

    static DateTimeOffset? ReadTime(string? s) =>
        DateTimeOffset.TryParseExact(s, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : null;

    /// <summary>Called by the runner after each crypto cycle. Only SIMULAZIONE while running counts; changed strategy or limits restart the clock.</summary>
    public void RecordPaperActivity()
    {
        if (_state.Mode != BotMode.Paper || !_state.Running) return;
        var now = _clock.UtcNow;
        var cfg = _config();
        var fp = $"{ParamsHashOf(cfg)}|{LimitsHash(cfg.Risk)}";
        if (_repo.Kv.Get(FingerprintKey) != fp || ReadTime(_repo.Kv.Get(SinceKey)) is null)
        {
            _repo.Kv.Set(FingerprintKey, fp);
            _repo.Kv.Set(SinceKey, now.ToString("O", CultureInfo.InvariantCulture));
        }
        _repo.Kv.Set(LastSeenKey, now.ToString("O", CultureInfo.InvariantCulture));
    }

    public GateResult Evaluate()
    {
        var cfg = _config();
        var c = cfg.Crypto;
        var paramsHash = ParamsHashOf(cfg);

        var tested = c.LastTestAt is { } at
            ? TimeZoneInfo.ConvertTime(at, MarketCalendar.TimeZoneFor(Venue.Crypto)).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)
            : "mai eseguito";

        double days = 0; var sameFingerprint = false;
        if (ReadTime(_repo.Kv.Get(SinceKey)) is { } since && ReadTime(_repo.Kv.Get(LastSeenKey)) is { } last
            && _repo.Kv.Get(FingerprintKey) == $"{paramsHash}|{LimitsHash(cfg.Risk)}")
        {
            sameFingerprint = true;
            days = Math.Max(0, (last - since).TotalDays);
        }
        var paperOk = sameFingerprint && (days >= RequiredPaper.TotalDays);

        var checks = new List<GateCheck>
        {
            new("connection", "Test della connessione riuscito", c.LastTestOk, tested),
            new("noWithdraw", "Chiave senza permesso di prelievo (confermato)", c.NoWithdrawAck, ""),
            new("budget", "Budget del bot maggiore di 0 €", c.BudgetEur > 0, ""),
            new("password", "Password dell'app impostata", cfg.Security.PasswordHash != null, ""),
            new("backtest", "Almeno un backtest della strategia scelta", _repo.Backtests.AnyWithParamsHash(paramsHash), ""),
            new("paper7d", "Almeno 7 giorni di SIMULAZIONE con la stessa strategia e gli stessi limiti", paperOk,
                string.Create(CultureInfo.InvariantCulture, $"{days:0.0} giorni su 7")),
        };
        return new GateResult(checks.All(x => x.Ok), checks);
    }

    /// <summary>Order: confirmation text, eligibility, password. Success sets Mode=Live and Running=false in ONE save (the user must press Avvia).</summary>
    public ActivationResult Activate(string confirm, string password)
    {
        var gate = Evaluate();
        if (!string.Equals(confirm, "ATTIVA", StringComparison.Ordinal)) return new(false, "confirm_required", gate);
        if (!gate.Eligible) return new(false, "live_not_allowed", gate);
        var hash = _config().Security.PasswordHash;
        if (hash is null || !PasswordHasher.Verify(password ?? "", hash)) return new(false, "wrong_password", gate);

        _state.Mode = BotMode.Live; _state.Running = false;
        _state.Save(_repo);
        _journal.Write("mode", "Modalità REALE attivata: il bot è fermo, premi Avvia per iniziare");
        return new(true, null, gate);
    }

    /// <summary>Always allowed. The caller stops the bot first (CryptoBot.StopAsync while still live) so emergency stops stay on the exchange.</summary>
    public void SwitchToPaper(string source)
    {
        _state.Mode = BotMode.Paper; _state.Running = false;
        _state.Save(_repo);
        _journal.Write("mode", $"Modalità SIMULAZIONE ({source})");
    }
}

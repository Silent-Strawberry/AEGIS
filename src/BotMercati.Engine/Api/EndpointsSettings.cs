using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Risk;
using BotMercati.Core.Tax;
using BotMercati.Core.Time;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Market;
using BotMercati.Engine.Notify;
using BotMercati.Engine.Security;

namespace BotMercati.Engine.Api;

/// <summary>Notifications, journal, tax summary and the Impostazioni settings (spec 9.7, 10, 13, 14).</summary>
internal static class EndpointsSettings
{
    const string NotConfigured = "Non configurato";
    const string RestartToApply = "Riavvia il motore per applicare";

    static readonly string[] TaxNotes =
    [
        "Stima, da verificare con un commercialista.",
        "USDT: trattamento fiscale incerto, considerato tassabile.",
        "Alcuni broker contano la data di regolamento (T+2 / T+1), non quella di esecuzione.",
    ];

    public static void MapSettingsEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/notify", (ConfigStore store, SecretStore secrets) => Results.Ok(NotifyView(store.Current, secrets)));
        api.MapPut("/notify", PutNotify);
        api.MapPost("/notify/test", TestNotify);
        api.MapGet("/journal", JournalList);
        api.MapGet("/journal.csv", JournalCsv);
        api.MapGet("/tax/summary", TaxSummary);
        api.MapGet("/settings/risk", (ConfigStore store) => Results.Ok(store.Current.Risk));
        api.MapPut("/settings/risk", PutRisk);
        api.MapGet("/settings/tax", (ConfigStore store) => Results.Ok(TaxView(store.Current)));
        api.MapPut("/settings/tax", PutTax);
        api.MapGet("/settings/security", (ConfigStore store) => Results.Ok(SecurityView(store.Current)));
        api.MapPut("/settings/security", PutSecurity);
        api.MapGet("/settings/autostart", async (HttpContext ctx, IAutostartProbe probe) => Results.Ok(await probe.ReadAsync(ctx.RequestAborted)));
        api.MapPost("/settings/backup", (Backup backup) => Results.Ok(new BackupDto(Path.GetFileName(backup.RunNow()))));
    }

    // ---- notifications ----

    static NotifyDto NotifyView(AppConfig cfg, SecretStore secrets)
    {
        var t = cfg.Notify.Telegram;
        var e = cfg.Notify.Email;
        return new NotifyDto(new TelegramDto(t.Enabled, t.ChatId, secrets.IsSet(SecretNames.TelegramToken)),
            new EmailDto(e.Enabled, e.Host, e.Port, e.User, e.To, secrets.IsSet(SecretNames.SmtpPassword)));
    }

    static async Task<IResult> PutNotify(HttpContext ctx, ConfigStore store, SecretStore secrets, Journal journal)
    {
        var (req, err) = await ApiHelpers.ReadRequiredAsync<NotifyRequest>(ctx);
        if (err is not null) return err;
        if (req!.Email?.Port is { } port && (port < 1 || port > 65535)) return ApiHelpers.Invalid("Porta SMTP non valida.");

        lock (store)
        {
            var cfg = store.Current;
            // a secret in the body makes the PUT password-protected; so does pointing a stored SMTP password at another server
            // or user (fix round 1, R5), else it could be sent where the user never meant it to go
            var retarget = req.Email is { } target && secrets.IsSet(SecretNames.SmtpPassword)
                && (!string.Equals(Clean(target.Host), cfg.Notify.Email.Host, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(Clean(target.User), cfg.Notify.Email.User, StringComparison.OrdinalIgnoreCase));
            if ((req.TelegramToken is not null || req.SmtpPassword is not null || retarget)
                && ApiHelpers.RequirePassword(cfg, req.Password ?? req.CurrentPassword) is { } denied) return denied;
            var changed = new List<string>();
            if (req.Telegram is { } t)
            {
                cfg.Notify.Telegram = new TelegramSettings { Enabled = t.Enabled, ChatId = Clean(t.ChatId) };
                changed.Add("telegram");
            }
            if (req.Email is { } e)
            {
                cfg.Notify.Email = new EmailSettings { Enabled = e.Enabled, Host = Clean(e.Host), Port = e.Port ?? cfg.Notify.Email.Port, User = Clean(e.User), To = Clean(e.To) };
                changed.Add("email");
            }
            // null = unchanged, "" = removed; values are never journaled
            if (req.TelegramToken is { } token)
            {
                if (token.Trim().Length == 0) secrets.Remove(SecretNames.TelegramToken); else secrets.Set(SecretNames.TelegramToken, token.Trim());
                changed.Add("telegramToken");
            }
            if (req.SmtpPassword is { } pw)
            {
                if (pw.Length == 0) secrets.Remove(SecretNames.SmtpPassword); else secrets.Set(SecretNames.SmtpPassword, pw);
                changed.Add("smtpPassword");
            }
            store.Save(cfg);
            journal.Write("config", "Notifiche aggiornate", null, null, new { changed });
        }
        return Results.Ok(NotifyView(store.Current, secrets));
    }

    static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    static async Task<IResult> TestNotify(HttpContext ctx, ConfigStore store, SecretStore secrets, TelegramNotifier telegram, EmailNotifier email)
    {
        var cfg = store.Current;
        var ct = ctx.RequestAborted;
        // ruling P52: a disabled or incomplete Telegram is not contacted
        var t = cfg.Notify.Telegram;
        // final review M12: both channels at once, the email bounded to 25 s
        var telegramTask = t.Enabled && !string.IsNullOrWhiteSpace(t.ChatId) && !string.IsNullOrEmpty(secrets.Get(SecretNames.TelegramToken))
            ? telegram.TestAsync(ct)
            : Task.FromResult((false, NotConfigured));
        var emailTask = cfg.Notify.Email.Enabled ? email.TestAsync(ct) : Task.FromResult((false, NotConfigured));
        await Task.WhenAll(telegramTask, emailTask);
        return Results.Ok(new NotifyTestDto(ToDto(await telegramTask), ToDto(await emailTask)));
    }

    static ChannelTestDto ToDto((bool Ok, string Message) r) => new(r.Ok, r.Message);

    // ---- journal ----

    static IResult JournalList(string? from, string? to, string? kind, string? limit, Repositories repo)
    {
        if (!TryTime(from, out var f) || !TryTime(to, out var t)) return ApiHelpers.Invalid("Data non valida: usa il formato ISO-8601.");
        var n = 200;
        if (!string.IsNullOrWhiteSpace(limit) && (!int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out n) || n < 1))
            return ApiHelpers.Invalid("Limite non valido.");
        n = Math.Min(n, 5000);
        return Results.Ok(repo.Journal.Query(f, t, string.IsNullOrWhiteSpace(kind) ? null : kind.Trim(), n).Select(ApiViews.Journal).ToList());
    }

    static bool TryTime(string? s, out DateTimeOffset? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(s)) return true;
        if (!DateTimeOffset.TryParse(s.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)) return false;
        value = t;
        return true;
    }

    static IResult JournalCsv(Repositories repo)
    {
        var rome = MarketCalendar.TimeZoneFor(Venue.BorsaItaliana);
        var sb = new StringBuilder();
        sb.Append("Data;Tipo;Mercato;Simbolo;Messaggio;Dati\r\n");
        foreach (var e in repo.Journal.Query(limit: int.MaxValue))
        {
            var time = TimeZoneInfo.ConvertTime(e.Time, rome).ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture);
            var market = e.Market switch { MarketKind.Crypto => "Crypto", MarketKind.Stock => "Azioni", _ => "" };
            sb.Append(Csv(time)).Append(';').Append(Csv(KindLabels.GetValueOrDefault(e.Kind, e.Kind))).Append(';').Append(Csv(market)).Append(';').Append(Csv(e.Symbol ?? ""))
              .Append(';').Append(Csv(e.Message)).Append(';').Append(Csv(e.DataJson ?? "")).Append("\r\n");
        }
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();   // BOM: Excel opens it as UTF-8
        return Results.File(bytes, "text/csv; charset=utf-8", "diario-bot-mercati.csv");
    }

    /// <summary>The UI labels of the journal kinds (Task 23 <c>label('journalKind')</c>), so the export reads like the Diario.</summary>
    static readonly Dictionary<string, string> KindLabels = new(StringComparer.Ordinal)
    {
        ["decision"] = "Decisione", ["order"] = "Ordine", ["fill"] = "Eseguito", ["halt"] = "Blocco", ["mode"] = "Modalità", ["stop"] = "STOP",
        ["config"] = "Configurazione", ["suggestion"] = "Ordine suggerito", ["alert"] = "Avviso", ["restart"] = "Riavvio", ["manual"] = "Azione manuale",
    };

    /// <summary>Formula-injection guard (a leading = + - @ becomes text), then quoting for ; " and line breaks (fix round 1, R17).</summary>
    static string Csv(string field)
    {
        if (field.Length > 0 && field[0] is '=' or '+' or '-' or '@' or '\t' or '\r') field = "'" + field;   // final review M19: tab and CR too
        return field.IndexOfAny([';', '"', '\n', '\r']) >= 0 ? "\"" + field.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : field;
    }

    // ---- tax ----

    static async Task<IResult> TaxSummary(HttpContext ctx, string? year, Reconciler reconciler, StockAdvisor stocks, Repositories repo, MarketDataHub hub,
        ApiViews views, IClock clock)
    {
        var current = MarketCalendar.LocalDate(Venue.Crypto, clock.UtcNow).Year;
        var y = current;
        if (!string.IsNullOrWhiteSpace(year) && !int.TryParse(year, NumberStyles.None, CultureInfo.InvariantCulture, out y)) return ApiHelpers.Invalid("Anno non valido.");
        if (y < 2020 || y > current + 1) return ApiHelpers.Invalid($"Anno non valido: tra 2020 e {current + 1}.");   // ruling P72

        var rows = await views.StockRowsAsync(ctx.RequestAborted);
        var stockValue = rows.Sum(r => r.ValueEur ?? r.Position.Quantity * r.Position.AverageCostEur);
        var cryptoValue = repo.Positions.All(false).Sum(p => p.Quantity * (hub.GetQuote(p.Symbol).Value is { Last: > 0 } q ? q.Last : p.AverageEntryPrice));
        TaxLedger cryptoLedger, stockLedger;
        try { cryptoLedger = reconciler.LedgerFor(false); stockLedger = stocks.StocksLedger(); }
        catch (ArgumentException e) { return ApiHelpers.Invalid("Minusvalenze iniziali non valide: " + ApiHelpers.MessageOf(e)); }   // fix round 1 (I4)
        var s = TaxSummaryBuilder.Build(y, [cryptoLedger, stockLedger], stockValue, cryptoValue);
        return Results.Ok(new TaxSummaryDto(s.Year, s.TaxEur, s.SetAsideEur, s.Losses, s.ExpiringThisYear, s.StampDutyEstimateEur, s.CryptoIcEstimateEur,
            s.LastMilanTradeDate, s.LastNyseTradeDate, TaxNotes));
    }

    static TaxSettingsDto TaxView(AppConfig cfg) => new(cfg.Tax.CryptoRegime, cfg.Stocks.Regime, cfg.Tax.OpeningLosses, cfg.Tax.DeclaredWealthEur);

    static async Task<IResult> PutTax(HttpContext ctx, ConfigStore store, Journal journal)
    {
        var (req, err) = await ApiHelpers.ReadRequiredAsync<TaxSettingsRequest>(ctx);
        if (err is not null) return err;
        if (ApiHelpers.RequirePassword(store.Current, req!.Password) is { } denied) return denied;
        // fix round 1 (R16): enum values must be names the engine knows
        if (req.CryptoRegime is { } c0 && !Enum.IsDefined(c0) || req.StocksRegime is { } s0 && !Enum.IsDefined(s0)) return ApiHelpers.Invalid("Regime fiscale non valido.");
        var losses = req.OpeningLosses?.ToList();                               // fix round 1 (R7): omitted = unchanged
        if (losses is not null)
        {
            if (losses.Any(l => l is null || !Enum.IsDefined(l.Basket))) return ApiHelpers.Invalid("Minusvalenze iniziali non valide: cesto sconosciuto.");
            try { _ = new TaxLedger(TaxRegime.Dichiarativo, losses); }        // the ledger's own rules (no negative amounts, crypto from 2023)
            catch (ArgumentException e) { return ApiHelpers.Invalid("Minusvalenze iniziali non valide: " + ApiHelpers.MessageOf(e)); }
        }
        if (req.DeclaredWealthEur is < 0) return ApiHelpers.Invalid("Il patrimonio dichiarato non può essere negativo.");

        lock (store)
        {
            var cfg = store.Current;
            if (req.CryptoRegime is { } cr) cfg.Tax.CryptoRegime = cr;
            if (req.StocksRegime is { } sr) cfg.Stocks.Regime = sr;
            if (losses is not null) cfg.Tax.OpeningLosses = [.. losses];       // ruling P58
            if (req.DeclaredWealthEur is { } w) cfg.Tax.DeclaredWealthEur = w;
            store.Save(cfg);
            journal.Write("config", "Impostazioni fiscali aggiornate", null, null,
                new { cryptoRegime = cfg.Tax.CryptoRegime, stocksRegime = cfg.Stocks.Regime, openingLosses = cfg.Tax.OpeningLosses.Count, declaredWealthEur = cfg.Tax.DeclaredWealthEur });
        }
        return Results.Ok(TaxView(store.Current));
    }

    // ---- risk ----

    static async Task<IResult> PutRisk(HttpContext ctx, ConfigStore store, MarketDataHub hub, Journal journal)
    {
        JsonObject body;
        try
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
            if (JsonNode.Parse(ms.ToArray()) is not JsonObject o) return ApiHelpers.Invalid("Richiesta non valida.");
            body = o;
        }
        catch (JsonException) { return ApiHelpers.Invalid("Richiesta non valida: dati in formato errato."); }

        string? password = null;
        if (body["password"] is JsonValue pv && pv.TryGetValue<string>(out var p)) password = p;
        body.Remove("password");
        if (ApiHelpers.RequirePassword(store.Current, password) is { } denied) return denied;

        RiskLimits limits;
        try { limits = body.Deserialize<RiskLimits>(ApiHelpers.JsonOf(ctx)) ?? new RiskLimits(); }
        catch (Exception e) when (e is JsonException or FormatException or NotSupportedException) { return ApiHelpers.Invalid("Limiti di rischio in formato errato."); }
        if (RiskError(limits) is { } why) return ApiHelpers.Invalid(why);

        lock (store)
        {
            var cfg = store.Current;
            cfg.Risk = limits;
            store.Save(cfg);
            hub.CryptoMaxAgeSeconds = limits.MaxDataAgeSeconds;                // carry-over 9 (inside the lock, fix round 1 R3): applies without a restart
            journal.Write("config", "Limiti di rischio aggiornati", null, null, limits);
        }
        return Results.Ok(limits);
    }

    static string? RiskError(RiskLimits l)
    {
        static bool Fraction(decimal v) => v > 0m && v <= 1m;
        if (!Fraction(l.MaxPositionWeight)) return "Peso massimo per posizione non valido (tra 0 e 100%).";
        if (!Fraction(l.MaxCryptoShareOfWealth)) return "Quota crypto massima non valida (tra 0 e 100%).";
        if (l.MaxOrderEur <= 0m) return "Importo massimo per ordine non valido.";
        if (l.MaxOrdersPerDay < 1) return "Numero massimo di ordini al giorno non valido.";
        if (!Fraction(l.DailyLossLimit)) return "Perdita giornaliera massima non valida (tra 0 e 100%).";
        if (!Fraction(l.MaxDrawdown)) return "Drawdown massimo non valido (tra 0 e 100%).";
        if (!Fraction(l.MaxLimitOffset)) return "Scostamento massimo del limite non valido.";
        if (!Fraction(l.MaxSpread)) return "Spread massimo non valido.";
        if (!Fraction(l.AnomalyMovePct)) return "Movimento anomalo non valido.";
        if (l.AnomalyWindowMinutes < 1 || l.AnomalyPauseMinutes < 1) return "Finestra o pausa per prezzi anomali non valida.";
        if (l.MaxDataAgeSeconds < 1) return "Età massima dei dati non valida.";
        if (l.MaxClockSkewMs < 1) return "Scarto massimo dell'orologio non valido.";
        return null;
    }

    // ---- security ----

    static SecurityDto SecurityView(AppConfig cfg, string? message = null) => new(ApiHelpers.PasswordSet(cfg), cfg.Security.LanEnabled, cfg.Security.LanPort, message);

    static async Task<IResult> PutSecurity(HttpContext ctx, ConfigStore store, LanAuth lan, Journal journal)
    {
        var (req, err) = await ApiHelpers.ReadRequiredAsync<SecurityRequest>(ctx);
        if (err is not null) return err;
        string? message = null;
        lock (store)
        {
            var cfg = store.Current;
            var hadPassword = ApiHelpers.PasswordSet(cfg);
            string? newHash = null;
            if (req!.NewPassword is { } pw)
            {
                if (pw.Length < 8) return ApiHelpers.Error(422, "password_too_short", "La password deve avere almeno 8 caratteri.");
                if (hadPassword && !PasswordHasher.Verify(req.CurrentPassword ?? "", cfg.Security.PasswordHash!)) return ApiHelpers.Error(401, "wrong_password", "Password attuale errata.");
                newHash = PasswordHasher.Hash(pw);
            }
            var lanEnabled = req.LanEnabled ?? cfg.Security.LanEnabled;
            if (lanEnabled && newHash is null && !hadPassword) return ApiHelpers.PasswordNotSet();
            var lanChanged = lanEnabled != cfg.Security.LanEnabled;
            // fix round 1 (R5): opening the engine to the network needs the current password once one exists
            if (lanChanged && lanEnabled && hadPassword && newHash is null && !PasswordHasher.Verify(req.CurrentPassword ?? "", cfg.Security.PasswordHash!))
                return ApiHelpers.Error(401, "wrong_password", "Password attuale errata.");

            if (newHash is not null) cfg.Security.PasswordHash = newHash;
            cfg.Security.LanEnabled = lanEnabled;
            if (newHash is null && !lanChanged) return Results.Ok(SecurityView(cfg));
            store.Save(cfg);
            // carry-over 6: LAN sessions end when the password changes and when LAN access is turned off
            if (newHash is not null || (lanChanged && !lanEnabled)) lan.RevokeAll();
            if (newHash is not null) journal.Write("config", hadPassword ? "Password dell'app cambiata" : "Password dell'app impostata");
            if (lanChanged)
            {
                message = RestartToApply;
                journal.Write("config", lanEnabled ? "Accesso da rete attivato: si applica al prossimo riavvio del motore" : "Accesso da rete disattivato: si applica al prossimo riavvio del motore");
            }
        }
        return Results.Ok(SecurityView(store.Current, message));
    }
}

/// <summary>Read-only view of the engine's autostart (ruling P47): the scheduled task and the desktop Run value. Never changes either.</summary>
public interface IAutostartProbe
{
    Task<AutostartDto> ReadAsync(CancellationToken ct);
}

/// <summary>Pure mapping of the Task Scheduler values to the API tokens (ruling P47).</summary>
public static class AutostartMapping
{
    public const int NeverRun = 0x41303;
    public const int FileNotFound = unchecked((int)0x80070002);

    public static (bool Registered, string State, DateTimeOffset? LastRunAt) Map(bool enabled, int state, DateTime lastRunTime, int lastTaskResult)
    {
        var token = !enabled ? "disabled" : state switch { 4 or 2 => "running", 3 => "ready", 1 => "disabled", _ => "unknown" };
        DateTimeOffset? last = lastRunTime.Year < 2000 || lastTaskResult == NeverRun
            ? null
            : new DateTimeOffset(DateTime.SpecifyKind(lastRunTime, DateTimeKind.Local)).ToUniversalTime();
        return (true, token, last);
    }

    /// <summary>Final review F27: the last run result in hex ("0x8007052E" = logon failure, e.g. a changed Windows password); null when never run.</summary>
    public static string? ResultHex(DateTime lastRunTime, int lastTaskResult) =>
        lastRunTime.Year < 2000 || lastTaskResult == NeverRun ? null : "0x" + unchecked((uint)lastTaskResult).ToString("X", CultureInfo.InvariantCulture);

    public static (bool Registered, string State, DateTimeOffset? LastRunAt) FromError(Exception e) =>
        e is FileNotFoundException || (e is COMException com && com.HResult == FileNotFound)
            ? (false, "notRegistered", null)
            : (false, "unknown", null);
}

/// <summary>COM Task Scheduler (read-only) and the HKCU Run value. Only <c>GET /api/settings/autostart</c> uses it; tests use a fake.</summary>
public sealed class WindowsAutostartProbe : IAutostartProbe
{
    public const string TaskName = "BotMercati Engine";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public async Task<AutostartDto> ReadAsync(CancellationToken ct)
    {
        (bool Registered, string State, DateTimeOffset? LastRunAt, string? LastResult) task;
        try { task = await Task.Run(ReadTask).WaitAsync(TimeSpan.FromSeconds(5), ct); }
        catch (TimeoutException) { task = (false, "unknown", null, null); }
        catch (Exception e) when (e is not OperationCanceledException) { var (r, s, l) = AutostartMapping.FromError(e); task = (r, s, l, null); }
        return new AutostartDto(task.Registered, task.State, task.LastRunAt, DesktopAtLogon(), task.LastResult);
    }

    static (bool, string, DateTimeOffset?, string?) ReadTask()
    {
        object? service = null, folder = null, registered = null;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Utilità di pianificazione non disponibile");
            service = Activator.CreateInstance(type)!;
            dynamic svc = service;
            svc.Connect();
            folder = svc.GetFolder("\\");
            dynamic f = folder!;
            registered = f.GetTask(TaskName);
            dynamic t = registered!;
            bool enabled = t.Enabled;
            int state = t.State;
            DateTime last = t.LastRunTime;
            int result = t.LastTaskResult;
            var (registeredOk, token, lastRun) = AutostartMapping.Map(enabled, state, last, result);
            return (registeredOk, token, lastRun, AutostartMapping.ResultHex(last, result));
        }
        finally
        {
            Release(registered);
            Release(folder);
            Release(service);
        }
    }

    static void Release(object? o)
    {
        if (o is not null && Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o);
    }

    static bool DesktopAtLogon()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            return key?.GetValue("BotMercati") is not null;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return false; }
    }
}

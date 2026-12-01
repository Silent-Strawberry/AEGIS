using System.Net;
using System.Net.Mail;
using System.Text;
using BotMercati.Engine.Config;
using BotMercati.Engine.Logging;

namespace BotMercati.Engine.Notify;

public sealed class EmailNotifier : INotifier
{
    readonly Func<EmailSettings> _settings;
    readonly Func<string?> _password;
    readonly Func<EmailSettings, string?, MailMessage, CancellationToken, Task> _send;
    readonly TimeSpan _timeout;

    /// <param name="send">Test seam; the default talks SMTP through <see cref="SmtpClient"/>.</param>
    public EmailNotifier(Func<EmailSettings> settings, Func<string?> password,
        Func<EmailSettings, string?, MailMessage, CancellationToken, Task>? send = null, TimeSpan? timeout = null)
    { _settings = settings; _password = password; _send = send ?? SmtpSendAsync; _timeout = timeout ?? TimeSpan.FromSeconds(60); }

    static bool Ready(EmailSettings s) => s.Enabled && !string.IsNullOrWhiteSpace(s.Host) && !string.IsNullOrWhiteSpace(s.To);

    public async Task SendAsync(string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct)
    {
        var s = _settings();
        if (!Ready(s)) return;
        await DeliverAsync(s, text, buttons, ct).ConfigureAwait(false);
    }

    /// <summary>Final review M12: the test answers within 25 s (before the UI's 60 s), so the 465/587 hint is seen; real sends keep their timeout.</summary>
    public static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(25);

    public async Task<(bool Ok, string Message)> TestAsync(CancellationToken ct, TimeSpan? timeout = null)
    {
        var s = _settings();
        if (!Ready(s)) return (false, "Email non configurata: servono abilitazione, server e destinatario");
        var limit = timeout ?? TestTimeout;
        try
        {
            await DeliverAsync(s, "Test Bot Mercati: notifiche email attive.", null, ct, limit < _timeout ? limit : _timeout).ConfigureAwait(false);
            return (true, "Messaggio di prova inviato");
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested)) { return (false, Scrub(e.Message)); }
    }

    async Task DeliverAsync(EmailSettings s, string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct, TimeSpan? timeout = null)
    {
        var limit = timeout ?? _timeout;
        try
        {
            using var msg = BuildMessage(string.IsNullOrWhiteSpace(s.User) ? s.To! : s.User!, s.To!, text, buttons);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(limit);
            await _send(s, _password(), msg, linked.Token).WaitAsync(limit, ct).ConfigureAwait(false);   // SendMailAsync has no timeout of its own
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            throw new InvalidOperationException("Email: il server non risponde (timeout). La porta 465 (TLS implicito) non è supportata: usa 587 con STARTTLS");
        }
        catch (Exception e) { throw new InvalidOperationException(Scrub(e.Message)); }   // no inner exception: it could carry the password
    }

    string Scrub(string text) => LogScrubber.Scrub(text, [_password() ?? ""]);

    static async Task SmtpSendAsync(EmailSettings s, string? password, MailMessage msg, CancellationToken ct)
    {
        using var client = new SmtpClient(s.Host, s.Port) { EnableSsl = true };
        if (!string.IsNullOrWhiteSpace(s.User)) client.Credentials = new NetworkCredential(s.User, password);
        await client.SendMailAsync(msg, ct).ConfigureAwait(false);
    }

    public static MailMessage BuildMessage(string from, string to, string text, IReadOnlyList<(string Label, string Data)>? buttons)
    {
        var first = text.Split('\n')[0].Trim();
        if (first.Length > 60) first = first[..60];
        var body = buttons is { Count: > 0 } ? text + "\n\nConferma (Eseguito) o ignora l'ordine dall'app Bot Mercati." : text;
        return new MailMessage(from, to)
        {
            Subject = "Bot Mercati: " + first,
            SubjectEncoding = Encoding.UTF8,
            Body = body,
            BodyEncoding = Encoding.UTF8,
            IsBodyHtml = false,
        };
    }
}

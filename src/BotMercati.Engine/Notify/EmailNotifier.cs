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

    /// <param name="send">Test seam; the default talks SMTP through <see cref="SmtpClient"/>.</param>
    public EmailNotifier(Func<EmailSettings> settings, Func<string?> password,
        Func<EmailSettings, string?, MailMessage, CancellationToken, Task>? send = null)
    { _settings = settings; _password = password; _send = send ?? SmtpSendAsync; }

    static bool Ready(EmailSettings s) => s.Enabled && !string.IsNullOrWhiteSpace(s.Host) && !string.IsNullOrWhiteSpace(s.To);

    public async Task SendAsync(string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct)
    {
        var s = _settings();
        if (!Ready(s)) return;
        await DeliverAsync(s, text, buttons, ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string Message)> TestAsync(CancellationToken ct)
    {
        var s = _settings();
        if (!Ready(s)) return (false, "Email non configurata: servono abilitazione, server e destinatario");
        try
        {
            await DeliverAsync(s, "Test Bot Mercati: notifiche email attive.", null, ct).ConfigureAwait(false);
            return (true, "Messaggio di prova inviato");
        }
        catch (Exception e) when (e is not OperationCanceledException) { return (false, Scrub(e.Message)); }
    }

    async Task DeliverAsync(EmailSettings s, string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct)
    {
        try
        {
            using var msg = BuildMessage(string.IsNullOrWhiteSpace(s.User) ? s.To! : s.User!, s.To!, text, buttons);
            await _send(s, _password(), msg, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { throw new InvalidOperationException(Scrub(e.Message)); }   // no inner exception: it could carry the password
    }

    string Scrub(string text) => LogScrubber.Scrub(text, [_password() ?? ""]);

    static async Task SmtpSendAsync(EmailSettings s, string? password, MailMessage msg, CancellationToken ct)
    {
        using var client = new SmtpClient(s.Host, s.Port) { EnableSsl = true, Credentials = new NetworkCredential(s.User, password) };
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

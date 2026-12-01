namespace BotMercati.Engine.Notify;

/// <summary>One outgoing channel (Telegram, email). Buttons are (label, callback data) pairs.</summary>
public interface INotifier
{
    Task SendAsync(string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct);
}

/// <summary>The only things Telegram may do (spec 17/18): status, STOP and the two suggestion buttons.</summary>
public interface ITelegramCommands
{
    Task<string> StatusTextAsync(CancellationToken ct);
    Task<string> StopAsync(CancellationToken ct);
    Task<string> ExecuteSuggestionAsync(long id, CancellationToken ct);
    Task<string> IgnoreSuggestionAsync(long id, CancellationToken ct);
}

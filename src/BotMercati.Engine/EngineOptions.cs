using System.Globalization;

namespace BotMercati.Engine;

public sealed record EngineOptions(bool Headless = false, bool SelfTest = false, int Port = 8790, string? Home = null)
{
    static readonly int[] ReservedForKaira = [8765, 8766, 8769, 8770, 8779, 47420];

    public static EngineOptions Parse(string[] args)
    {
        var headless = false;
        var selfTest = false;
        var port = 8790;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--headless": headless = true; break;
                case "--selftest": selfTest = true; break;
                case "--port":
                    if (i + 1 >= args.Length) throw new ArgumentException("Porta mancante dopo --port");
                    var text = args[++i];
                    if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port))
                        throw new ArgumentException($"Porta non valida: {text}");
                    if (Array.IndexOf(ReservedForKaira, port) >= 0)
                        throw new ArgumentException($"Porta non valida: {port} (riservata a KAIRA)");
                    if (port < 1024 || port > 65535)
                        throw new ArgumentException($"Porta non valida: {port} (ammesse 1024-65535)");
                    break;
                default:
                    throw new ArgumentException($"Argomento non riconosciuto: {args[i]}");
            }
        }
        return new EngineOptions(headless, selfTest, port, null);
    }
}

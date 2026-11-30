using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace BotMercati.Engine.Config;

public static class SecretNames
{
    public const string ExchangeApiKey = "exchange.apiKey", ExchangeSecret = "exchange.secret",
        ExchangePassphrase = "exchange.passphrase", TelegramToken = "telegram.token", SmtpPassword = "smtp.password";
}

// DPAPI (CurrentUser) encrypted name -> value map. Values are never logged and never put in exceptions.
public sealed class SecretStore
{
    static readonly byte[] Entropy = "BotMercati.secrets.v1"u8.ToArray();

    readonly string _path;
    readonly object _gate = new();
    Dictionary<string, string> _values = new(StringComparer.Ordinal);
    bool _unreadableFile;

    public SecretStore(string path)
    {
        _path = path;
        Load();
    }

    public string? LoadWarning { get; private set; }

    void Load()
    {
        if (!File.Exists(_path)) return;
        try
        {
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.CurrentUser);
            _values = JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? new(StringComparer.Ordinal);
        }
        catch (Exception e) when (e is CryptographicException or JsonException or IOException or UnauthorizedAccessException)
        {
            _values = new(StringComparer.Ordinal);
            _unreadableFile = true;
            LoadWarning = "Segreti non leggibili con l'utente Windows attuale: reinserisci chiavi e token.";
        }
    }

    public void Set(string name, string value)
    {
        lock (_gate)
        {
            _values[name] = value;
            Persist();
        }
    }

    public string? Get(string name) { lock (_gate) return _values.TryGetValue(name, out var v) ? v : null; }

    public bool IsSet(string name) { lock (_gate) return _values.ContainsKey(name); }

    public string? Last4(string name)
    {
        var v = Get(name);
        if (v is null) return null;
        return v.Length < 8 ? "****" : v[^4..];
    }

    public void Remove(string name)
    {
        lock (_gate)
        {
            if (_values.Remove(name)) Persist();
        }
    }

    public IReadOnlyList<string> CurrentValues()
    {
        lock (_gate) return _values.Values.Where(v => v.Length >= 4).ToList();
    }

    void Persist()
    {
        if (_unreadableFile && File.Exists(_path))
        {
            var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            try { File.Move(_path, _path + ".unreadable-" + stamp, overwrite: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            _unreadableFile = false;
        }
        var plain = JsonSerializer.SerializeToUtf8Bytes(_values);
        var blob = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
        AtomicFile.Write(_path, blob, keepBackup: false);
    }
}

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BotMercati.Engine.Config;

public sealed class ConfigStore
{
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    readonly string _path;
    readonly object _gate = new();
    AppConfig? _current;

    public ConfigStore(string path) { _path = path; }

    public AppConfig Current { get { lock (_gate) return _current ??= new AppConfig(); } }
    public string? LoadWarning { get; private set; }

    public AppConfig Load()
    {
        lock (_gate)
        {
            LoadWarning = null;
            AppConfig cfg;
            if (!File.Exists(_path)) cfg = new AppConfig();
            else
            {
                var parsed = TryRead(_path);
                if (parsed is not null) cfg = parsed;
                else
                {
                    // Move the bad file away so the next Save cannot copy garbage over the good .bak.
                    var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                    try { File.Move(_path, _path + ".corrupt-" + stamp, overwrite: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    var backup = File.Exists(_path + ".bak") ? TryRead(_path + ".bak") : null;
                    if (backup is not null)
                    {
                        cfg = backup;
                        LoadWarning = "Configurazione danneggiata: caricata la copia di riserva (config.json.bak).";
                    }
                    else
                    {
                        cfg = new AppConfig();
                        LoadWarning = "Configurazione danneggiata e copia di riserva non leggibile: caricati i valori predefiniti.";
                    }
                }
            }
            _current = cfg;
            return cfg;
        }
    }

    static AppConfig? TryRead(string file)
    {
        try
        {
            var text = File.ReadAllText(file);
            if (string.IsNullOrWhiteSpace(text)) return null;
            return JsonSerializer.Deserialize<AppConfig>(text, JsonOptions);
        }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public void Save(AppConfig cfg)
    {
        lock (_gate)
        {
            var json = JsonSerializer.Serialize(cfg, JsonOptions);
            AtomicFile.Write(_path, Encoding.UTF8.GetBytes(json), keepBackup: true);
            _current = cfg;
        }
    }
}

// .tmp (write-through, flushed) then up to 4 move attempts, waiting 100/200/400 ms on IO failures.
internal static class AtomicFile
{
    public static void Write(string path, byte[] bytes, bool keepBackup)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(true);
        }
        var delays = new[] { 100, 200, 400 };
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (keepBackup && File.Exists(path)) File.Copy(path, path + ".bak", true);
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) && attempt < delays.Length)
            {
                Thread.Sleep(delays[attempt]);
            }
        }
    }
}

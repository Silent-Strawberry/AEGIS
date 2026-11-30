using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace BotMercati.Engine.Logging;

public static class LogScrubber
{
    static readonly Regex QueryParam = new(@"\b(apiKey|api_key|secret|token|password|passphrase|signature)=[^&\s""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex JsonField = new(@"""(apiKey|secret|token|password|passphrase)""\s*:\s*""[^""]*""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex TelegramBot = new(@"bot\d+:[A-Za-z0-9_-]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string Scrub(string text, IEnumerable<string> secretValues)
    {
        if (string.IsNullOrEmpty(text)) return text;
        foreach (var secret in secretValues.Where(s => !string.IsNullOrEmpty(s)).OrderByDescending(s => s.Length))
            text = text.Replace(secret, "***", StringComparison.Ordinal);
        text = QueryParam.Replace(text, "$1=***");
        text = JsonField.Replace(text, "\"$1\":\"***\"");
        text = TelegramBot.Replace(text, "bot***");
        return text;
    }
}

public sealed class ScrubbingLoggerProvider : ILoggerProvider
{
    static readonly Regex EngineLogName = new(@"^engine-(\d{8})(?:-(\d+))?\.log$", RegexOptions.Compiled);

    readonly string _dir;
    readonly Func<IEnumerable<string>> _secrets;
    readonly bool _console;
    readonly long _maxBytes;
    readonly int _maxFiles;
    readonly object _gate = new();
    FileStream? _stream;
    string? _day;
    int _index;
    long _size;
    bool _disposed;

    public ScrubbingLoggerProvider(string logDirectory, Func<IEnumerable<string>> secretValues, bool writeToConsole = false,
        long maxFileBytes = 5_242_880, int maxFiles = 10)
    {
        _dir = logDirectory;
        _secrets = secretValues;
        _console = writeToConsole;
        _maxBytes = maxFileBytes;
        _maxFiles = Math.Max(1, maxFiles);
        try { Directory.CreateDirectory(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        Prune();
    }

    public ILogger CreateLogger(string categoryName) => new ScrubbingLogger(this, categoryName);

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _stream?.Dispose();
            _stream = null;
        }
    }

    internal void Write(string category, LogLevel level, string message, Exception? exception)
    {
        var sb = new StringBuilder();
        sb.Append(DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture))
          .Append(" [").Append(Tag(level)).Append("] ").Append(category).Append(": ").Append(message);
        if (exception is not null) sb.AppendLine().Append(exception.ToString());
        string text;
        try { text = LogScrubber.Scrub(sb.ToString(), _secrets()); }
        catch
        {
            // Fail closed: never write the raw text when the secret list is unavailable.
            text = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)
                   + " [" + Tag(level) + "] " + category + ": *** (messaggio omesso: segreti non disponibili)";
        }
        text += Environment.NewLine;

        lock (_gate)
        {
            if (_disposed) return;
            if (_console) Console.Write(text);
            try
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                var today = DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                if (_stream is null || _day != today) Open(today, roll: false);
                else if (_size > 0 && _size + bytes.Length > _maxBytes) Open(today, roll: true);
                if (_stream is null) return;
                _stream.Write(bytes, 0, bytes.Length);
                _stream.Flush();
                _size += bytes.Length;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    void Open(string day, bool roll)
    {
        _stream?.Dispose();
        _stream = null;
        var index = 0;
        if (roll) index = _index + 1;
        else
        {
            foreach (var f in SafeList())
            {
                var m = EngineLogName.Match(Path.GetFileName(f));
                if (m.Success && m.Groups[1].Value == day)
                    index = Math.Max(index, m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0);
            }
            var existing = FileFor(day, index);
            if (File.Exists(existing) && new FileInfo(existing).Length >= _maxBytes) index++;
        }
        var path = FileFor(day, index);
        _stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _day = day;
        _index = index;
        _size = _stream.Length;
        Prune();
    }

    string FileFor(string day, int index) => Path.Combine(_dir, index == 0 ? $"engine-{day}.log" : $"engine-{day}-{index}.log");

    string[] SafeList()
    {
        try { return Directory.GetFiles(_dir, "engine-*.log"); }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    // Only engine-yyyyMMdd(-N).log: desktop-*.log and anything else in the folder is never touched (ruling P18).
    void Prune()
    {
        try
        {
            var files = SafeList()
                .Select(f => (File: f, Match: EngineLogName.Match(Path.GetFileName(f))))
                .Where(x => x.Match.Success)
                .Select(x => (x.File, Day: x.Match.Groups[1].Value, N: x.Match.Groups[2].Success ? int.Parse(x.Match.Groups[2].Value, CultureInfo.InvariantCulture) : 0))
                .OrderByDescending(x => x.Day, StringComparer.Ordinal).ThenByDescending(x => x.N)
                .ToList();
            foreach (var old in files.Skip(_maxFiles))
            {
                try { File.Delete(old.File); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or OverflowException) { }
    }

    static string Tag(LogLevel l) => l switch
    {
        LogLevel.Trace => "TRC", LogLevel.Debug => "DBG", LogLevel.Information => "INF",
        LogLevel.Warning => "WRN", LogLevel.Error => "ERR", LogLevel.Critical => "CRT", _ => "???",
    };

    sealed class ScrubbingLogger(ScrubbingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information && logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            owner.Write(category, logLevel, formatter(state, exception), exception);
        }
    }
}

using System.Runtime.InteropServices;

namespace BotMercati.Desktop;

internal static class Program
{
    const string SingletonName = "BotMercati.Desktop.Singleton", ShowEventName = "BotMercati.Desktop.Show";
    const int AsfwAny = -1;

    [STAThread]
    static void Main(string[] args)
    {
        using var mutex = new Mutex(true, SingletonName, out var created);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        if (!created)
        {
            AllowSetForegroundWindow(AsfwAny);                                  // the running instance may take the foreground
            show.Set();
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.ThreadException += (_, e) => DesktopLog.Write($"Errore non gestito: {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => DesktopLog.Write($"Errore non gestito: {e.ExceptionObject}");
        Application.Run(new TrayApp(showWindow: !args.Contains("--tray"), show));
        GC.KeepAlive(mutex);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AllowSetForegroundWindow(int processId);
}

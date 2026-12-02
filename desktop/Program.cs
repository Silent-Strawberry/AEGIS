namespace Aegis.Desktop;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        // una sola finestra di AEGIS alla volta: la seconda apertura porta avanti la prima
        using var mutex = new Mutex(true, "AEGIS.Desktop.Singleton", out var created);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, "AEGIS.Desktop.Show");
        if (!created)
        {
            show.Set();
            return;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new MainWindow(show));
        GC.KeepAlive(mutex);
    }
}

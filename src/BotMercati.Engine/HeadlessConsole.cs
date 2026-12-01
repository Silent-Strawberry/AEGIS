using System.Runtime.InteropServices;

namespace BotMercati.Engine;

/// <summary>
/// Task 29 (account without a password): the "BotMercati Engine" task then runs with an interactive logon, so Windows gives
/// the console engine its own visible console window, and closing that window ends the engine (0xC000013A).
/// With <c>--headless</c>, a console used by this process alone is released, so no window stays open.
/// A console shared with a terminal (the engine started by hand from PowerShell) is left alone.
/// </summary>
public static class HeadlessConsole
{
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint GetConsoleProcessList(uint[] processList, uint processCount);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool FreeConsole();

    /// <summary>True only when this process is the console's only user (a console Windows created just for it).</summary>
    public static bool ShouldDetach(uint attachedProcesses) => attachedProcesses == 1;

    public static void DetachIfOwn()
    {
        if (!OperatingSystem.IsWindows()) return;
        var list = new uint[4];
        if (!ShouldDetach(GetConsoleProcessList(list, (uint)list.Length))) return;
        if (!FreeConsole()) return;
        // The old handles are invalid now: writes (e.g. EngineMain's error line) go nowhere instead of throwing.
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);
    }
}

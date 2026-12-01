using System.Runtime.InteropServices;

namespace BotMercati.Desktop;

public interface IScheduledTaskProbe
{
    EngineTaskState GetState();
    bool TryRun();
}

/// <summary>
/// The "BotMercati Engine" scheduled task through the COM Task Scheduler (language-independent, unlike <c>schtasks</c> text).
/// <see cref="GetState"/> only reads; <see cref="TryRun"/> runs the registered task. Nothing here creates or changes a task.
/// </summary>
public sealed class ScheduledTaskProbe : IScheduledTaskProbe
{
    public const string TaskName = "BotMercati Engine";
    const int FileNotFound = unchecked((int)0x80070002);

    public EngineTaskState GetState()
    {
        object? service = null, folder = null, registered = null;
        try
        {
            (service, folder, registered) = Open();
            dynamic t = registered;
            bool enabled = t.Enabled;
            int state = t.State;
            return Map(enabled, state);
        }
        catch (Exception e) { return FromError(e); }
        finally
        {
            Release(registered);
            Release(folder);
            Release(service);
        }
    }

    public bool TryRun()
    {
        object? service = null, folder = null, registered = null, running = null;
        try
        {
            (service, folder, registered) = Open();
            dynamic t = registered;
            running = t.Run(null);
            return true;
        }
        catch (Exception) { return false; }
        finally
        {
            Release(running);
            Release(registered);
            Release(folder);
            Release(service);
        }
    }

    static (object Service, object Folder, object Task) Open()
    {
        object service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        object? folder = null;
        try
        {
            dynamic svc = service;
            svc.Connect();
            folder = (object)svc.GetFolder("\\");
            dynamic f = folder;
            object task = f.GetTask(TaskName);
            return (service, folder, task);
        }
        catch
        {
            Release(folder);
            Release(service);
            throw;
        }
    }

    /// <summary>IRegisteredTask.Enabled/State: 4 running or 2 queued, 3 ready, 1 disabled.</summary>
    internal static EngineTaskState Map(bool enabled, int state) =>
        !enabled ? EngineTaskState.Disabled : state switch
        {
            4 or 2 => EngineTaskState.Running,
            3 => EngineTaskState.Ready,
            1 => EngineTaskState.Disabled,
            _ => EngineTaskState.Unknown,
        };

    internal static EngineTaskState FromError(Exception e) =>
        e is FileNotFoundException || (e is COMException com && com.HResult == FileNotFound) ? EngineTaskState.NotRegistered : EngineTaskState.Unknown;

    static void Release(object? o)
    {
        if (o is not null && Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o);
    }
}

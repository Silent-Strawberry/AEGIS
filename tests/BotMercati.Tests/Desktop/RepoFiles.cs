using BotMercati.Desktop;
using BotMercati.Core.Time;
using BotMercati.Tests.Engine;
using System.Net;

namespace BotMercati.Tests.Desktop;

/// <summary>Files of the repository, found from the test output folder (Tasks 27 and 28).</summary>
public static class RepoFiles
{
    /// <summary>Walks up from <see cref="AppContext.BaseDirectory"/> to the first folder holding BotMercati.sln and combines <paramref name="parts"/>.</summary>
    public static string Path(params string[] parts)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(System.IO.Path.Combine(dir.FullName, "BotMercati.sln")))
                return System.IO.Path.Combine([dir.FullName, .. parts]);
        }
        throw new InvalidOperationException("BotMercati.sln non trovato");
    }
}

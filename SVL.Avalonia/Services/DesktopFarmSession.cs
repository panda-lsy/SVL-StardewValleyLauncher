using System.Diagnostics;
using SVL.Core.Platform.Services;

namespace SVL.Avalonia.Services;

internal static class DesktopFarmSession
{
    // Steam, GOG or another launcher can start the game without holding our lock.
    internal static bool IsGameRunning()
    {
        string[] names = OperatingSystem.IsLinux()
            ? ["Stardew Valley", "StardewValley", "StardewModdingAPI", "StardewModdingA"]
            : ["Stardew Valley", "StardewValley", "StardewModdingAPI"];
        foreach (var name in names)
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                if (processes.Length != 0) return true;
            }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }
        return false;
    }

    internal static PcSaveLibrary Prepare(string path, Func<bool> gameRunning)
    {
        var library = new PcSaveLibrary(path, gameRunning);
        try
        {
            library.BeforeGame();
            return library;
        }
        catch
        {
            library.Dispose();
            throw;
        }
    }
}

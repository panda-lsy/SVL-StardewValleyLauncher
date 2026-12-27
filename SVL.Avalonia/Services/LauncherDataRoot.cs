namespace SVL.Avalonia.Services;

// Set once before resolving application services. Tests use a private data
// directory so imports and cache cleanup never touch the installed launcher.
internal static class LauncherDataRoot
{
    internal static string Local { get; set; } =
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
}

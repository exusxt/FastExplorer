using System.Diagnostics;
using System.IO;

namespace FastExplorer.Core;

/// <summary>
/// Locations the app and the engine agree on. Everything lives next to the
/// executable so the app works from a portable folder as well as from
/// <c>%ProgramFiles%\FastExplorer</c>.
/// </summary>
public static class AppPaths
{
    public const string ProductName = "FastExplorer";

    public static string BaseDirectory { get; } = AppContext.BaseDirectory;

    public static string EngineExecutable => Path.Combine(BaseDirectory, "engine", "FastExplorer.Engine.exe");

    public static string SettingsFile => Path.Combine(LocalAppData, "settings.json");

    public static string LogDirectory => Path.Combine(LocalAppData, "logs");

    public static string LocalAppData { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        ProductName);

    /// <summary>
    /// Development fallback: when the engine has not been staged next to the app
    /// (for example during <c>dotnet run</c>), look for a CMake build output.
    /// </summary>
    public static string ResolveEngineExecutable()
    {
        if (File.Exists(EngineExecutable))
        {
            return EngineExecutable;
        }

        var directory = new DirectoryInfo(BaseDirectory);
        for (var depth = 0; directory is not null && depth < 8; depth++, directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "out", "engine", "bin", "FastExplorer.Engine.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return EngineExecutable;
    }

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(LocalAppData);
        Directory.CreateDirectory(LogDirectory);
    }

    public static void OpenInExplorer(string path)
    {
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    public static void OpenWithShell(string path)
    {
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }
}

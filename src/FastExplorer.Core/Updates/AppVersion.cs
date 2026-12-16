using System.Reflection;

namespace FastExplorer.Core.Updates;

/// <summary>The version this running binary reports (Directory.Build.props / CI tag).</summary>
public static class AppVersion
{
    /// <summary>
    /// Plain <c>major.minor.patch[-pre]</c>: the informational version minus
    /// any <c>+githash</c> build metadata the SDK appends.
    /// </summary>
    public static string Current { get; } = Read();

    private static string Read()
    {
        var assembly = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(informational))
        {
            return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }

        var plus = informational.IndexOf('+');
        return plus >= 0 ? informational[..plus] : informational;
    }
}

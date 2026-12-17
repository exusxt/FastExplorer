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

    /// <summary>
    /// The channel this build was produced for (Directory.Build.props
    /// <c>FastExplorerChannel</c>, baked in as assembly metadata): beta builds
    /// default the updater to the Beta channel, stable builds to Stable.
    /// </summary>
    public static UpdateChannel ReleaseChannel { get; } = ReadChannel();

    private static UpdateChannel ReadChannel()
    {
        var assembly = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
        var channel = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => string.Equals(attribute.Key, "Channel", StringComparison.Ordinal))
            ?.Value;

        return channel?.ToLowerInvariant() switch
        {
            "beta" => UpdateChannel.Beta,
            "stable" => UpdateChannel.Stable,
            // No metadata (old build): a prerelease-looking version is beta.
            _ => Current.Contains('-', StringComparison.Ordinal) ? UpdateChannel.Beta : UpdateChannel.Stable,
        };
    }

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

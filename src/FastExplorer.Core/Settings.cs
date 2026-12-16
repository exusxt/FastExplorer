using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastExplorer.Core;

/// <summary>User settings persisted to <c>%LOCALAPPDATA%\FastExplorer\settings.json</c>.</summary>
public sealed class Settings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>Folders shown in the navigation rail.</summary>
    public List<string> PinnedFolders { get; set; } = [];

    /// <summary>Folders opened as tabs on first run.</summary>
    public List<string> StartupTabs { get; set; } = [];

    public string? LastFolder { get; set; }

    /// <summary>"details", "list" or "grid".</summary>
    public string ViewMode { get; set; } = "details";

    public bool ShowHidden { get; set; }

    public bool ShowExtensions { get; set; } = true;

    public bool ConfirmDelete { get; set; } = true;

    /// <summary>Parallel copy workers. 8 measured fastest for many small files.</summary>
    public int Workers { get; set; } = 8;

    public bool VerifyAfterCopy { get; set; }

    public bool PreserveTimestamps { get; set; } = true;

    public bool PreserveAttributes { get; set; } = true;

    /// <summary>
    /// Off by default: overwriting is a decision, not a silent default. With it
    /// off, pasting onto existing items asks first ("Replace" / "Replace all");
    /// with it on, existing files are replaced without asking.
    /// </summary>
    public bool OverwriteExisting { get; set; }

    public double WindowWidth { get; set; } = 1280;

    public double WindowHeight { get; set; } = 820;

    /// <summary>"stable" or "beta": which releases the updater offers.</summary>
    public string UpdateChannel { get; set; } = "stable";

    /// <summary>Check the channel on startup and hint in the status bar when newer exists.</summary>
    public bool AutoCheckUpdates { get; set; } = true;

    public static Settings Load()
    {
        try
        {
            var path = AppPaths.SettingsFile;
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                return JsonSerializer.Deserialize<Settings>(json, JsonOptions) ?? new Settings();
            }
        }
        catch (IOException)
        {
        }
        catch (JsonException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return new Settings();
    }

    public void Save()
    {
        try
        {
            var path = AppPaths.SettingsFile;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

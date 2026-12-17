using System.IO;

namespace FastExplorer.Core;

/// <summary>
/// One row in a file listing. Immutable and cheap: the listing creates these on
/// a background thread and the UI binds to them directly.
/// </summary>
public sealed class FileEntry
{
    public required string Name { get; init; }

    /// <summary>Full path (extended-length form is added by the engine, not here).</summary>
    public required string FullPath { get; init; }

    public bool IsDirectory { get; init; }

    /// <summary>A drive root shown on This PC: behaves like a folder, reads as a drive.</summary>
    public bool IsDrive { get; init; }

    /// <summary>
    /// A shell-namespace item (MTP device, CLSID folder): no real filesystem
    /// path, so copy/move/delete/rename route through the shell instead of
    /// the engine.
    /// </summary>
    public bool IsShell { get; init; }

    /// <summary>Size in bytes; 0 for directories.</summary>
    public long Size { get; init; }

    public DateTime Modified { get; init; }

    public DateTime Created { get; init; }

    public FileAttributes Attributes { get; init; }

    /// <summary>Reparse points (symlinks, junctions, OneDrive placeholders).</summary>
    public bool IsReparsePoint => (Attributes & FileAttributes.ReparsePoint) != 0;

    public bool IsHidden => (Attributes & FileAttributes.Hidden) != 0;

    public bool IsSystem => (Attributes & FileAttributes.System) != 0;

    public bool IsReadOnly => (Attributes & FileAttributes.ReadOnly) != 0;

    /// <summary>Files that live in the cloud but are not on disk yet.</summary>
    /// <remarks>
    /// FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS (0x0040_0000) is not part of
    /// <see cref="FileAttributes"/>, and FILE_ATTRIBUTE_OFFLINE (0x1000) is
    /// reused by the cloud filter for dehydrated placeholders.
    /// </remarks>
    public bool IsCloudPlaceholder =>
        (Attributes & FileAttributes.Offline) != 0
        || ((uint)Attributes & 0x0040_0000u) != 0
        || (Attributes & FileAttributes.ReparsePoint) != 0 && (Attributes & FileAttributes.Directory) == 0
           && (Attributes & FileAttributes.Archive) == 0;

    public string Extension => IsDirectory ? string.Empty : Path.GetExtension(Name);

    /// <summary>Upper-case extension without the dot, for the file badge ("PNG").</summary>
    public string Badge
    {
        get
        {
            if (IsDirectory)
            {
                return string.Empty;
            }

            var extension = Extension.TrimStart('.');
            if (extension.Length == 0)
            {
                return "FILE";
            }

            return extension.Length <= 4 ? extension.ToUpperInvariant() : extension[..3].ToUpperInvariant();
        }
    }

    /// <summary>
    /// Explicit icon kind for shell rows the icon lookup cannot resolve
    /// (MTP device, storage volume); normal rows keep the path lookup.
    /// </summary>
    public ShellIconKind IconKind { get; init; } = ShellIconKind.None;

    /// <summary>Shell icon (or drive icon), shared per extension and frozen.</summary>
    public System.Windows.Media.ImageSource Icon =>
        IconKind != ShellIconKind.None
            ? FileIcons.SemanticIcon(IconKind)
            : FileIcons.GetIcon(FullPath, IsDirectory);

    public string Kind => IsDirectory ? (IsDrive ? "Drive" : "Folder") : DescribeKind(Extension);

    /// <summary>Free bytes on a drive root shown at This PC (0 elsewhere).</summary>
    public long FreeBytes { get; init; }

    // Drives report their capacity like files report their size; folders keep "—".
    public string SizeText => IsDirectory && !IsDrive ? "—" : FormatSize(Size);

    // Explorer shows free space where the date column would be, for drives only.
    public string ModifiedText => IsDrive ? $"{FormatSize(FreeBytes)} free" : FormatDate(Modified);

    public string TypeText => IsDirectory ? (IsDrive ? "Drive" : "Folder") : (Extension.Length > 1 ? Extension[1..].ToUpperInvariant() + " file" : "File");

    public static string FormatSize(long bytes)
    {
        if (bytes < 0)
        {
            return "—";
        }

        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : value.ToString(value >= 100 ? "0" : "0.#") + " " + units[unit];
    }

    public static string FormatDate(DateTime value)
    {
        var today = DateTime.Today;
        if (value.Date == today)
        {
            return "Today, " + value.ToString("HH:mm");
        }

        if (value.Date == today.AddDays(-1))
        {
            return "Yesterday, " + value.ToString("HH:mm");
        }

        return value.Year == today.Year ? value.ToString("MMM d, HH:mm") : value.ToString("MMM d yyyy");
    }

    private static string DescribeKind(string extension) => extension.ToLowerInvariant() switch
    {
        ".png" => "PNG image",
        ".jpg" or ".jpeg" => "JPEG image",
        ".gif" => "GIF image",
        ".webp" => "WebP image",
        ".svg" => "SVG image",
        ".pdf" => "PDF document",
        ".md" => "Markdown",
        ".txt" => "Text document",
        ".json" => "JSON file",
        ".xml" => "XML file",
        ".zip" => "Compressed",
        ".7z" => "Compressed",
        ".rar" => "Compressed",
        ".exe" => "Application",
        ".dll" => "Application extension",
        ".mp4" => "Video",
        ".mkv" => "Video",
        ".mov" => "Video",
        ".mp3" => "Audio",
        ".flac" => "Audio",
        ".wav" => "Audio",
        ".cs" => "C# source",
        ".cpp" or ".cc" or ".cxx" => "C++ source",
        ".h" or ".hpp" => "C++ header",
        ".ps1" => "PowerShell script",
        ".log" => "Log file",
        ".iso" => "Disk image",
        ".fig" => "Figma file",
        ".sketch" => "Sketch file",
        "" => "File",
        _ => extension[1..].ToUpperInvariant() + " file",
    };
}

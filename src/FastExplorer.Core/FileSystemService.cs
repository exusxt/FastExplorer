using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FastExplorer.Core;

/// <summary>One address-bar segment: its display label and the path it opens.</summary>
public sealed record Breadcrumb(string Label, string Path);

/// <summary>
/// Directory listing and drive enumeration. All methods are synchronous and
/// meant to be called from a background thread; the view models wrap them in
/// tasks.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class FileSystemService
{
    /// <summary>
    /// Lists one directory. Uses <see cref="DirectoryInfo.EnumerateFileSystemInfos()"/>
    /// which maps to FindFirstFileEx with large fetches on .NET; entries are
    /// materialised so the UI can sort without touching the disk again.
    /// </summary>
    /// <remarks>
    /// Paths outside the extended namespace are normalised: <c>DirectoryInfo</c>
    /// turns "C:\x\y" into "C:\x\y\" (a trailing separator of its own), which
    /// then breaks every "folder = parent of full path" comparison downstream.
    /// </remarks>
    public IReadOnlyList<FileEntry> List(string directory, bool showHidden = false)
    {
        // Shell namespace (MTP device, CLSID folder): no filesystem to walk.
        if (ShellNamespace.IsShellPath(directory))
        {
            return ShellNamespace.List(directory, showHidden);
        }

        var info = new DirectoryInfo(Extended(Display(directory)));
        if (!info.Exists)
        {
            throw new DirectoryNotFoundException(directory);
        }

        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
            AttributesToSkip = showHidden ? 0 : FileAttributes.Hidden | FileAttributes.System,
        };

        var entries = new List<FileEntry>(256);
        foreach (var item in info.EnumerateFileSystemInfos("*", options))
        {
            entries.Add(ToEntry(item));
        }

        return entries;
    }

    /// <summary>
    /// Recursive name search under <paramref name="root"/>: every file or folder
    /// whose name matches <paramref name="query"/> - a wildcard pattern when
    /// the query contains <c>*</c> or <c>?</c> (<c>*.ps1</c>), a plain
    /// case-insensitive substring otherwise - walking
    /// directories breadth-first. Capped by <paramref name="maxResults"/> and by
    /// visited directories, so a query on a huge tree still returns promptly;
    /// reparse points (junctions, symlinks) are not followed, which keeps the
    /// walk from looping through them.
    /// </summary>
    public IReadOnlyList<FileEntry> Search(
        string root,
        string query,
        bool showHidden = false,
        int maxResults = 5000,
        CancellationToken token = default)
    {
        // Shell namespace: the same contract over shell folders (MTP), where
        // every enumeration is a device round-trip - hence the lower cap.
        if (ShellNamespace.IsShellPath(root))
        {
            return ShellNamespace.Search(root, query, Math.Min(maxResults, 2000), token);
        }

        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
            AttributesToSkip = showHidden ? 0 : FileAttributes.Hidden | FileAttributes.System,
        };

        var entries = new List<FileEntry>(256);
        var queue = new Queue<string>();
        queue.Enqueue(root);
        var visited = 0;

        while (queue.Count > 0 && entries.Count < maxResults && visited < 200_000)
        {
            token.ThrowIfCancellationRequested();
            visited++;

            FileSystemInfo[] items;
            try
            {
                items = new DirectoryInfo(Extended(Display(queue.Dequeue())))
                    .EnumerateFileSystemInfos("*", options)
                    .ToArray();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();

                var isDirectory = (item.Attributes & FileAttributes.Directory) != 0;
                if (isDirectory && (item.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    queue.Enqueue(item.FullName);
                }

                if (NameMatcher.Matches(item.Name, query))
                {
                    entries.Add(ToEntry(item));
                    if (entries.Count >= maxResults)
                    {
                        break;
                    }
                }
            }
        }

        return entries;
    }

    /// <summary>Row data for one filesystem item, tolerating a file that vanished mid-listing.</summary>
    private static FileEntry ToEntry(FileSystemInfo item)
    {
        var isDirectory = (item.Attributes & FileAttributes.Directory) != 0;
        DateTime modified;
        DateTime created;
        long size = 0;
        try
        {
            modified = item.LastWriteTime;
            created = item.CreationTime;
            if (item is FileInfo file)
            {
                size = file.Length;
            }
        }
        catch (IOException)
        {
            modified = DateTime.MinValue;
            created = DateTime.MinValue;
        }
        catch (UnauthorizedAccessException)
        {
            modified = DateTime.MinValue;
            created = DateTime.MinValue;
        }

        return new FileEntry
        {
            Name = item.Name,
            FullPath = item.FullName,
            IsDirectory = isDirectory,
            Size = size,
            Modified = modified,
            Created = created,
            Attributes = item.Attributes,
        };
    }

    /// <summary>
    /// Rows for This PC: one entry per ready drive. Double-clicking one goes to
    /// its root because <see cref="FileEntry.IsDirectory"/> routes to Navigate,
    /// so an empty virtual page becomes an Explorer-like drive list.
    /// </summary>
    public IReadOnlyList<FileEntry> ListDrives()
    {
        var entries = new List<FileEntry>(4);
        foreach (var drive in GetDrives())
        {
            entries.Add(new FileEntry
            {
                Name = drive.DisplayName,
                FullPath = drive.Root,
                IsDirectory = true,
                IsDrive = true,
                Size = drive.TotalBytes,
                FreeBytes = drive.FreeBytes,
                Attributes = FileAttributes.Directory,
            });
        }

        // Portable devices (MTP) sit beside the drives on This PC; an
        // unavailable shell must never blank the drive list.
        try
        {
            foreach (var device in ShellNamespace.ListDevices())
            {
                entries.Add(new FileEntry
                {
                    Name = device.Name,
                    FullPath = device.Path,
                    IsDirectory = true,
                    IsShell = true,
                    IconKind = ShellIconKind.Device,
                    Attributes = FileAttributes.Directory,
                });
            }
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException)
        {
        }

        return entries;
    }

    public IReadOnlyList<DriveInfoModel> GetDrives()
    {
        var drives = new List<DriveInfoModel>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady)
                {
                    continue;
                }

                var type = (int)drive.DriveType;
                if (type is not (2 or 3 or 4 or 6))
                {
                    continue; // skip CD-ROM and unknown
                }

                drives.Add(new DriveInfoModel
                {
                    Root = drive.RootDirectory.FullName,
                    Label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "Local disk" : drive.VolumeLabel,
                    TotalBytes = drive.TotalSize,
                    FreeBytes = drive.AvailableFreeSpace,
                    IsNetwork = drive.DriveType == DriveType.Network,
                    IsRemovable = drive.DriveType == DriveType.Removable,
                });
            }
            catch (IOException)
            {
                // A drive that disappeared between enumeration and query.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return drives;
    }

    public static string Extended(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return path;
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return @"\\?\UNC\" + path[2..];
        }

        return path.Length >= 260 ? @"\\?\" + path : path;
    }

    public static string Display(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
        {
            return @"\\" + path[8..];
        }

        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    /// <summary>
    /// Label for one shell path segment: the shell's own title when it is
    /// usable, a registry CLSID name for raw <c>::{GUID}</c> segments,
    /// "Internal Storage"-style extraction for device SIDs, and null for
    /// technical levels (usb#ids, bare GUIDs) that must not appear at all.
    /// </summary>
    private static string? SegmentLabel(string chain, string part)
    {
        var title = ShellNamespace.Title(chain);
        if (UsableLabel(title))
        {
            return title;
        }

        if (part.StartsWith("::", StringComparison.Ordinal))
        {
            return ShellNamespace.ClsidName(part);
        }

        if (part.StartsWith("SID-{", StringComparison.OrdinalIgnoreCase))
        {
            return SidLabel(part);
        }

        if (part.Equals("?", StringComparison.Ordinal)
            || part.StartsWith(@"\\\?\", StringComparison.Ordinal)
            || part.Contains('#'))
        {
            return null; // fragments and ids like "\\\?\usb#vid_05ac...#{...}"
        }

        return IsBracedGuid(part) ? null : part;
    }

    private static bool UsableLabel(string? label) =>
        !string.IsNullOrWhiteSpace(label)
        && !label.Contains("::", StringComparison.Ordinal)
        && !label.Contains('\\')
        && !label.StartsWith(@"\\\?\", StringComparison.Ordinal);

    /// <summary>"SID-{10002,Internal Storage,256000000000}" -> "Internal Storage".</summary>
    private static string? SidLabel(string part)
    {
        var open = part.IndexOf('{');
        if (open < 0)
        {
            return null;
        }

        var body = part[(open + 1)..];
        var comma = body.IndexOf(',');
        if (comma < 0)
        {
            return null;
        }

        var rest = body[(comma + 1)..];
        var end = rest.IndexOfAny([',', '}']);
        var name = end >= 0 ? rest[..end] : rest;
        name = name.Trim();
        return name.Length > 0 && !name.Contains('#') && !IsBracedGuid(name) ? name : null;
    }

    private static bool IsBracedGuid(string part) =>
        part.Length >= 38 && part[0] == '{' && part[^1] == '}'
        && part[1..^1].All(c => Uri.IsHexDigit(c) || c == '-');

    /// <summary>
    /// Splits a path into breadcrumb segments: ("This PC", "C:\Users\exus\FastExplorer")
    /// becomes ["This PC", "C:", "Users", "exus", "FastExplorer"].
    /// <para>
    /// Named members on purpose: WPF binds by reflection, and a value-tuple
    /// exposes only Item1/Item2 — bindings to Label/Path silently produced
    /// empty crumbs, so the address bar showed only separators.
    /// </para>
    /// </summary>
    public static IReadOnlyList<Breadcrumb> Breadcrumbs(string path)
    {
        var crumbs = new List<Breadcrumb> { new("This PC", string.Empty) };
        if (string.IsNullOrWhiteSpace(path))
        {
            return crumbs;
        }

        path = Display(path);
        if (ShellNamespace.IsShellPath(path))
        {
            // Shell chains resolve their labels through the shell itself;
            // anything still raw ("::{GUID}", "\\\?\usb#...", SIDs, GUID
            // levels) is either pretty-printed or dropped - the address bar
            // must never show unusable text.
            var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            var cursor = 0;
            foreach (var part in parts)
            {
                // Rebuild the chain as the raw prefix of the ORIGINAL path
                // (not chain + "\\" + part): device paths contain \\"\\?\\"
                // sequences whose collapsed rebuild would no longer match
                // the item paths the shell reports - which is exactly what
                // made the device name unresolvable in the address bar.
                var at = path.IndexOf(part, cursor, StringComparison.Ordinal);
                if (at < 0)
                {
                    at = cursor;
                }

                cursor = at + part.Length;
                var chain = path[..cursor];

                // Device chains hang under the This PC CLSID; that segment is
                // already the leading "This PC" crumb (compare the path, not
                // the label: the shell returns it localized).
                if (crumbs.Count == 1
                    && string.Equals(chain, ShellNamespace.ThisPcPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var label = SegmentLabel(chain, part);
                if (label is not null)
                {
                    crumbs.Add(new Breadcrumb(label, chain));
                }
            }

            return crumbs;
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = path.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                crumbs.Add(new Breadcrumb(parts[0], $@"\\{parts[0]}"));
                crumbs.Add(new Breadcrumb(parts[1], $@"\\{parts[0]}\{parts[1]}"));
                var current = $@"\\{parts[0]}\{parts[1]}";
                foreach (var part in parts.Skip(2))
                {
                    current += "\\" + part;
                    crumbs.Add(new Breadcrumb(part, current));
                }
            }

            return crumbs;
        }

        var segments = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return crumbs;
        }

        var drive = segments[0];
        crumbs.Add(new Breadcrumb(drive, drive + "\\"));
        var accumulated = drive + "\\";
        foreach (var segment in segments.Skip(1))
        {
            accumulated += segment + "\\";
            crumbs.Add(new Breadcrumb(segment, accumulated.TrimEnd('\\')));
        }

        return crumbs;
    }

    public static string? Parent(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var display = Display(path).TrimEnd('\\');
        if (ShellNamespace.IsShellPath(display))
        {
            // Structural parent for shell chains; the This PC CLSID collapses
            // to "" so GoUp from a device lands on the drive list, and a bare
            // CLSID (Desktop view) goes up to This PC as well.
            var separator = display.LastIndexOf('\\');
            return separator < 0 ? string.Empty : ShellNamespace.Normalize(display[..separator]);
        }

        if (display.Length <= 2)
        {
            return null;
        }

        var parent = Path.GetDirectoryName(display);
        return string.IsNullOrEmpty(parent) ? null : parent;
    }

    public static string Name(string path)
    {
        var display = Display(path).TrimEnd('\\');
        if (display.Length <= 2)
        {
            return display;
        }

        var name = Path.GetFileName(display);
        return string.IsNullOrEmpty(name) ? display : name;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

    public static string KnownFolder(string name)
    {
        var id = name switch
        {
            "Home" => new Guid("5E6C858F-0E22-4760-9AFE-EA3317B67173"),
            "Desktop" => new Guid("B4BFCC3A-DB2C-424C-B029-7FE99A87C641"),
            "Documents" => new Guid("FDD39AD0-238F-46AF-ADB4-6C85480369C7"),
            "Downloads" => new Guid("374DE290-123F-4565-9164-39C4925E467B"),
            "Pictures" => new Guid("33E28130-4E1E-4676-835A-98395C3BC3BB"),
            "Music" => new Guid("4BD8D571-6D19-48D3-BE97-422220080E43"),
            "Videos" => new Guid("18989B1D-99B5-455B-841C-AB7C74E4DDFC"),
            _ => Guid.Empty,
        };

        if (id == Guid.Empty)
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var pointer) == 0)
        {
            try
            {
                return Marshal.PtrToStringUni(pointer) ?? string.Empty;
            }
            finally
            {
                Marshal.FreeCoTaskMem(pointer);
            }
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }
}

public sealed class DriveInfoModel
{
    public required string Root { get; init; }

    public required string Label { get; init; }

    public long TotalBytes { get; init; }

    public long FreeBytes { get; init; }

    public bool IsNetwork { get; init; }

    public bool IsRemovable { get; init; }

    public string DisplayName => $"{Label} ({Root.TrimEnd('\\')})";

    public double UsedFraction => TotalBytes <= 0 ? 0 : 1.0 - ((double)FreeBytes / TotalBytes);

    public string FreeText => FileEntry.FormatSize(FreeBytes) + " free";
}

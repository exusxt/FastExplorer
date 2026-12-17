using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.CSharp.RuntimeBinder;

namespace FastExplorer.Core;

/// <summary>A portable device (phone, camera) shown on This PC.</summary>
public sealed record ShellDevice(string Name, string Path);

/// <summary>One row from a shell-namespace folder listing.</summary>
public sealed record ShellRow(string Name, string Path, bool IsFolder, long Size, DateTime Modified, FileAttributes Attributes);

/// <summary>
/// Windows shell namespace access through late-bound <c>Shell.Application</c>:
/// MTP devices (phones, cameras) and other namespace folders live here, not as
/// drive letters, so <see cref="FileSystemService.List"/> routes any
/// <c>::{...}</c> path through this class.
/// <para>
/// A fresh <c>Shell.Application</c> is created per call on purpose: a shared
/// runtime-callable object would pin apartment ownership to whichever thread
/// touched it first and make UI-thread calls block behind a long device
/// enumeration. Late binding (IDispatch) keeps the interop surface at zero
/// hand-rolled vtables; the per-call activation costs about a millisecond.
/// </para>
/// <para>
/// The oracle for these semantics (0-based <c>FolderItems.Item</c>,
/// <c>Folder.Title</c> as the display name, <c>System.Size</c> as UInt64,
/// <c>System.FileAttributes</c> as a hex string) was PowerShell driving the
/// same COM object - see the CHANGELOG entry for 0.2.0.
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
public static class ShellNamespace
{
    /// <summary>This PC (My Computer) as a shell parsing name.</summary>
    public const string ThisPcPath = "::{" + "20D04FE0-3AEA-1069-A2D8-08002B30309D}";

    private static readonly ConcurrentDictionary<string, string> TitleCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Child path -> parent path, recorded while listing. MTP item paths
    /// (<c>::{CLSID}\\?\usb#...</c>) cannot always be re-opened by
    /// <c>NameSpace()</c>, but the parent was just listed successfully, so
    /// navigation climbs the recorded chain and finds the child as an item.
    /// </summary>
    private static readonly ConcurrentDictionary<string, string> ParentCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A shell-namespace path (MTP device chains, CLSID folders) as opposed to a filesystem path.</summary>
    public static bool IsShellPath([NotNullWhen(true)] string? path) =>
        path is not null
        && (path.Contains("::", StringComparison.Ordinal)
            || path.StartsWith("MTP\\", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True for an MTP device's own path: a <c>\\?\</c> device-interface
    /// chain without a storage (SID-) segment. Deeper paths (storages,
    /// folders) also carry the chain but always contain the storage id.
    /// </summary>
    public static bool IsMtpDevice([NotNullWhen(true)] string? path) =>
        IsShellPath(path)
        && path.Contains("\\?\\", StringComparison.Ordinal)
        && !path.Contains("SID-{", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Icon kind for a child row: only direct children of an MTP device are
    /// its storage volumes; everything else is an ordinary shell folder.
    /// </summary>
    public static ShellIconKind ChildIconKind(string parentPath, string childPath) =>
        IsMtpDevice(parentPath) && childPath.Contains("SID-{", StringComparison.OrdinalIgnoreCase)
            ? ShellIconKind.Storage
            : ShellIconKind.None;

    /// <summary>The This PC CLSID collapses to the app's empty-path This PC page, so GoUp from a device lands on the drive list.</summary>
    public static string Normalize(string? path) =>
        string.Equals(path?.TrimEnd('\\'), ThisPcPath, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : path ?? string.Empty;

    private static dynamic NewShell()
    {
        var type = Type.GetTypeFromProgID("Shell.Application")
            ?? throw new InvalidOperationException("Shell.Application is not available.");
        return Activator.CreateInstance(type)!;
    }

    private static dynamic? Folder(dynamic shell, string path)
    {
        path = path.TrimEnd('\\');
        if (path.Length == 0)
        {
            return null;
        }

        // 1) The direct parse works for filesystem paths and simple CLSID
        //    folders (and is what every caller relied on before).
        var direct = FolderDirect(shell, path);
        if (direct is not null)
        {
            return direct;
        }

        // 2) Climb the recorded parents: the parent of a path was listed on
        //    the way to it, so re-open the parent (same recursion, strictly
        //    shorter path) and pick the child out of its item list by path.
        var chain = path;
        for (var hop = 0; hop < 32; hop++)
        {
            if (!ParentCache.TryGetValue(chain, out var parent)
                || string.Equals(parent, chain, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            var parentFolder = Folder(shell, parent);
            if (parentFolder is null)
            {
                break;
            }

            var item = FindItemByPath(parentFolder, chain);
            if (item is null)
            {
                chain = parent;
                continue;
            }

            return FolderOf(item);
        }

        // 3) Cold start (restored LastFolder, empty cache): walk down from
        //    This PC matching item paths as prefixes - the shape every
        //    working MTP script uses, since NameSpace() cannot parse deep
        //    device chains directly.
        return FolderByWalk(shell, path);
    }

    private static dynamic? FolderDirect(dynamic shell, string path)
    {
        try
        {
            return shell.NameSpace(path);
        }
        catch (Exception exception) when (IsShellFailure(exception))
        {
            return null;
        }
    }

    private static dynamic? FindItemByPath(dynamic folder, string path)
    {
        try
        {
            dynamic items = folder.Items();
            var count = (int)items.Count;
            for (var i = 0; i < count; i++)
            {
                dynamic? item = items.Item(i);
                if (item is null)
                {
                    continue;
                }

                var itemPath = (item.Path as string ?? string.Empty).TrimEnd('\\');
                if (string.Equals(itemPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }
        }
        catch (Exception exception) when (IsShellFailure(exception))
        {
        }

        return null;
    }

    private static dynamic? FolderOf(dynamic item)
    {
        try
        {
            return item.GetFolder();
        }
        catch (Exception exception) when (IsShellFailure(exception))
        {
            return null;
        }
    }

    /// <summary>Descends from This PC along the longest matching item-path prefix.</summary>
    private static dynamic? FolderByWalk(dynamic shell, string path)
    {
        dynamic? current = FolderDirect(shell, ThisPcPath);
        if (current is null)
        {
            return null;
        }

        for (var depth = 0; depth < 32 && current is not null; depth++)
        {
            dynamic items;
            int count;
            try
            {
                items = current.Items();
                count = (int)items.Count;
            }
            catch (Exception exception) when (IsShellFailure(exception))
            {
                return null;
            }

            dynamic? exact = null;
            dynamic? next = null;
            var nextLength = -1;
            for (var i = 0; i < count; i++)
            {
                dynamic? item;
                try
                {
                    item = items.Item(i);
                }
                catch (Exception exception) when (IsShellFailure(exception))
                {
                    continue;
                }

                if (item is null)
                {
                    continue;
                }

                string itemPath;
                try
                {
                    itemPath = (item.Path as string ?? string.Empty).TrimEnd('\\');
                }
                catch (Exception exception) when (IsShellFailure(exception))
                {
                    continue;
                }

                if (itemPath.Length == 0)
                {
                    continue;
                }

                if (string.Equals(itemPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    exact = item;
                    break;
                }

                if (path.Length > itemPath.Length
                    && path.StartsWith(itemPath, StringComparison.OrdinalIgnoreCase)
                    && path[itemPath.Length] == '\\'
                    && itemPath.Length > nextLength)
                {
                    next = item;
                    nextLength = itemPath.Length;
                }
            }

            if (exact is not null)
            {
                return FolderOf(exact);
            }

            if (next is null)
            {
                return null;
            }

            current = FolderOf(next);
        }

        return null;
    }

    private static bool IsShellFailure(Exception exception)
        => exception is COMException or RuntimeBinderException or InvalidCastException or InvalidOperationException;

    /// <summary>
    /// Display name of a pure <c>::{GUID}</c> segment from the registry -
    /// the address bar fallback when the shell cannot resolve the chain
    /// (never show the raw CLSID to the user).
    /// </summary>
    public static string? ClsidName(string part)
    {
        var id = part.StartsWith("::", StringComparison.Ordinal) ? part[2..] : part;
        if (id.Length < 38 || id[0] != '{')
        {
            return null;
        }

        try
        {
            using var key = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey("CLSID\\" + id);
            var name = key?.GetValue(null) as string;
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------ devices --

    /// <summary>
    /// Portable devices on This PC (MTP phones, cameras). Drives and
    /// filesystem entries are skipped; an unreachable device simply does not
    /// appear, which is exactly the connect/disconnect behaviour wanted.
    /// </summary>
    public static IReadOnlyList<ShellDevice> ListDevices()
    {
        var devices = new List<ShellDevice>(4);
        try
        {
            dynamic shell = NewShell();
            dynamic? folder = Folder(shell, ThisPcPath);
            if (folder is null)
            {
                return devices;
            }

            dynamic items = folder.Items();
            var count = (int)items.Count;
            for (var i = 0; i < count; i++)
            {
                try
                {
                    dynamic item = items.Item(i);
                    if (!(bool)item.IsFolder)
                    {
                        continue;
                    }

                    var itemPath = (string)item.Path;
                    if (LooksLikeDrive(itemPath))
                    {
                        continue;
                    }

                    // Device entries are namespace paths; anything that is a
                    // real filesystem entry (a share shortcut) is not one.
                    var shellish = IsShellPath(itemPath);
                    if (!shellish && IsFileSystem(item))
                    {
                        continue;
                    }

                    devices.Add(new ShellDevice((string)item.Name, itemPath));
                    if (IsShellPath(itemPath))
                    {
                        ParentCache[itemPath.TrimEnd('\\')] = ThisPcPath;
                    }
                }
                catch (Exception exception) when (exception is COMException or InvalidCastException or RuntimeBinderException)
                {
                    // One odd child must not blank the device list.
                }
            }
        }
        catch (Exception exception) when (exception is COMException or RuntimeBinderException or InvalidOperationException)
        {
        }

        return devices;
    }

    private static bool IsFileSystem(dynamic item)
    {
        try
        {
            return (bool)item.IsFileSystem;
        }
        catch (Exception exception) when (exception is COMException or RuntimeBinderException or InvalidCastException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------ listing --

    /// <summary>Rows for one shell folder. <paramref name="withProperties"/> skips size/date/attribute lookups (MTP round-trips) for search walks.</summary>
    public static IReadOnlyList<ShellRow> Enumerate(string path, bool withProperties)
    {
        dynamic shell = NewShell();
        dynamic folder = Folder(shell, path) ?? throw new DirectoryNotFoundException(path);

        dynamic items;
        int count;
        try
        {
            items = folder.Items();
            count = (int)items.Count;
        }
        catch (COMException exception)
        {
            throw new IOException(exception.Message, exception);
        }

        var rows = new List<ShellRow>(Math.Min(count, 256));
        for (var i = 0; i < count; i++)
        {
            dynamic item;
            try
            {
                item = items.Item(i);
            }
            catch (COMException exception)
            {
                // The device went away mid-listing.
                throw new IOException(exception.Message, exception);
            }

            var name = (string)item.Name;
            var rawPath = item.Path as string ?? string.Empty;
            var child = ResolveChild(path, name, rawPath);
            var isFolder = (bool)item.IsFolder;

            if (IsShellPath(child))
            {
                // Remember how we got here: deep MTP chains may not parse as
                // a NameSpace() argument later, but the parent always will.
                ParentCache[child.TrimEnd('\\')] = path.TrimEnd('\\');
            }

            if (!withProperties)
            {
                rows.Add(new ShellRow(name, child, isFolder, 0, DateTime.MinValue,
                    isFolder ? FileAttributes.Directory : FileAttributes.Normal));
                continue;
            }

            rows.Add(new ShellRow(
                name,
                child,
                isFolder,
                isFolder ? 0 : ToSize(item),
                ToDate(item),
                ToAttributes(item, isFolder)));
        }

        return rows;
    }

    /// <summary>FileEntry rows for a shell folder; honors the hidden/system filter.</summary>
    public static IReadOnlyList<FileEntry> List(string path, bool showHidden)
    {
        var rows = Enumerate(path, withProperties: true);
        var entries = new List<FileEntry>(rows.Count);
        foreach (var row in rows)
        {
            if (!showHidden && (row.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
            {
                continue;
            }

            entries.Add(new FileEntry
            {
                Name = row.Name,
                FullPath = row.Path,
                IsDirectory = row.IsFolder,
                IsShell = true,
                IconKind = ChildIconKind(path, row.Path),
                Size = row.Size,
                Modified = row.Modified,
                Attributes = row.Attributes,
            });
        }

        return entries;
    }

    /// <summary>Child names of a shell folder - the conflict gate's destination scan.</summary>
    public static IReadOnlyCollection<string> Names(string path)
    {
        try
        {
            return Enumerate(path, withProperties: false).Select(row => row.Name).ToList();
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException or IOException)
        {
            // A vanished destination cannot conflict with anything.
            return Array.Empty<string>();
        }
    }

    /// <summary>Best-effort size of one shell file (0 when the device does not report it).</summary>
    public static long TryGetSize(string path)
    {
        if (!IsShellPath(path))
        {
            return 0;
        }

        var separator = path.LastIndexOf('\\');
        if (separator <= 0)
        {
            return 0;
        }

        try
        {
            var row = Enumerate(path[..separator], withProperties: true)
                .FirstOrDefault(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
            return row?.Size ?? 0;
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException or IOException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Recursive name search over shell folders (MTP): same contract as
    /// <see cref="FileSystemService.Search"/> - wildcard or substring match,
    /// breadth-first, capped. The cap is far below the filesystem's because
    /// every shell enumeration is a device round-trip.
    /// </summary>
    public static IReadOnlyList<FileEntry> Search(string root, string query, int maxResults, CancellationToken token)
    {
        var results = new List<FileEntry>(256);
        var queue = new Queue<string>();
        queue.Enqueue(root);
        var visited = 0;

        while (queue.Count > 0 && results.Count < maxResults && visited < 5000)
        {
            token.ThrowIfCancellationRequested();
            visited++;

            IReadOnlyList<ShellRow> rows;
            try
            {
                rows = Enumerate(queue.Dequeue(), withProperties: false);
            }
            catch (Exception exception) when (exception is DirectoryNotFoundException or IOException)
            {
                continue;
            }

            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();

                if (row.IsFolder)
                {
                    queue.Enqueue(row.Path);
                }

                if (NameMatcher.Matches(row.Name, query))
                {
                    results.Add(new FileEntry
                    {
                        Name = row.Name,
                        FullPath = row.Path,
                        IsDirectory = row.IsFolder,
                        IsShell = true,
                        Attributes = row.Attributes,
                    });

                    if (results.Count >= maxResults)
                    {
                        break;
                    }
                }
            }
        }

        return results;
    }

    // -------------------------------------------------------- operations --

    /// <summary>Renames an item through the shell (MTP rename is a property set, not a file move).</summary>
    public static string Rename(string path, string newName)
    {
        var separator = path.LastIndexOf('\\');
        if (separator <= 0)
        {
            throw new IOException("This item cannot be renamed.");
        }

        var parent = path[..separator];
        dynamic shell = NewShell();
        dynamic folder = Folder(shell, parent) ?? throw new DirectoryNotFoundException(parent);

        dynamic items = folder.Items();
        var count = (int)items.Count;
        for (var i = 0; i < count; i++)
        {
            dynamic item = items.Item(i);
            var child = ResolveChild(parent, (string)item.Name, item.Path as string ?? string.Empty);
            if (!string.Equals(child, path, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            item.Name = newName;
            return path[..separator] + "\\" + newName;
        }

        throw new FileNotFoundException("Item not found.", path);
    }

    /// <summary>Creates a folder inside a shell folder and returns its path.</summary>
    public static string NewFolder(string parent, string name)
    {
        dynamic shell = NewShell();
        dynamic folder = Folder(shell, parent) ?? throw new DirectoryNotFoundException(parent);
        folder.NewFolder(name);

        // The child's real path comes from a re-scan: a filesystem child of a
        // CLSID folder (Desktop) reports its disk path, an MTP child the chain.
        var row = Enumerate(parent, withProperties: false)
            .FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
        return row?.Path ?? parent.TrimEnd('\\') + "\\" + name;
    }

    // ------------------------------------------------------------ crumbs --

    /// <summary>Display name for a shell path (cached): "Pixel 7", "DCIM", ...</summary>
    public static string? Title(string path)
    {
        if (TitleCache.TryGetValue(path, out var cached))
        {
            return cached;
        }

        string? title = null;
        try
        {
            dynamic shell = NewShell();
            dynamic? folder = Folder(shell, path);
            if (folder is not null)
            {
                try
                {
                    title = folder.Title as string;
                }
                catch (Exception exception) when (exception is COMException or RuntimeBinderException)
                {
                    title = null;
                }

                if (string.IsNullOrEmpty(title))
                {
                    try
                    {
                        title = folder.Self.Name as string;
                    }
                    catch (Exception exception) when (exception is COMException or RuntimeBinderException)
                    {
                        title = null;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is COMException or RuntimeBinderException or InvalidOperationException)
        {
        }

        if (string.IsNullOrEmpty(title))
        {
            // The This PC CLSID maps to the app's own label; any other
            // unresolved chain stays null - callers (breadcrumbs, conflict
            // labels) decide how to fall back, and a raw last segment must
            // never leak into the address bar.
            title = string.Equals(path.TrimEnd('\\'), ThisPcPath, StringComparison.OrdinalIgnoreCase)
                ? "This PC"
                : null;
        }

        if (title is not null)
        {
            TitleCache[path] = title;
        }

        return title;
    }

    // ------------------------------------------------------------ helpers --

    /// <summary>Absolute child path: the shell's own path when it has one, composed otherwise.</summary>
    private static string ResolveChild(string parent, string name, string rawPath)
    {
        if (string.IsNullOrEmpty(rawPath))
        {
            return parent.TrimEnd('\\') + "\\" + name;
        }

        if (LooksLikeDrive(rawPath) || IsShellPath(rawPath))
        {
            return rawPath;
        }

        // Filesystem children of a CLSID folder (Desktop) come back as real
        // disk paths; anything without a separator is a bare name.
        return rawPath.IndexOf('\\') >= 0 || (rawPath.Length >= 2 && rawPath[1] == ':')
            ? rawPath
            : parent.TrimEnd('\\') + "\\" + name;
    }

    private static bool LooksLikeDrive(string? path) =>
        path is { Length: 3 } && path[1] == ':' && (path[2] == '\\' || path[2] == '/');

    private static long ToSize(dynamic item)
    {
        try
        {
            object? value = item.ExtendedProperty("System.Size");
            return value switch
            {
                null => 0,
                ulong unsigned => (long)unsigned,
                long signed => signed,
                int integer => integer,
                uint unsigned32 => unsigned32,
                string text => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0,
                _ => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            };
        }
        catch (Exception exception) when (exception is COMException or RuntimeBinderException or InvalidCastException or OverflowException or ArgumentException)
        {
            return 0;
        }
    }

    private static DateTime ToDate(dynamic item)
    {
        try
        {
            object? value = item.ExtendedProperty("System.DateModified");
            if (value is DateTime date)
            {
                return date;
            }

            if (value is double oleDate)
            {
                return DateTime.FromOADate(oleDate);
            }
        }
        catch (Exception exception) when (exception is COMException or RuntimeBinderException or InvalidCastException or ArgumentException)
        {
        }

        return DateTime.MinValue;
    }

    private static FileAttributes ToAttributes(dynamic item, bool isFolder)
    {
        var attributes = isFolder ? FileAttributes.Directory : FileAttributes.Normal;
        try
        {
            object? value = item.ExtendedProperty("System.FileAttributes");
            if (value is string letters)
            {
                // The shell reports attributes as letters: "A"rchive, "H"idden,
                // "S"ystem, "R"ead-only, "D"irectory - possibly combined ("AR").
                attributes = isFolder ? FileAttributes.Directory : 0;
                foreach (var c in letters.ToUpperInvariant())
                {
                    attributes |= c switch
                    {
                        'A' => FileAttributes.Archive,
                        'H' => FileAttributes.Hidden,
                        'S' => FileAttributes.System,
                        'R' => FileAttributes.ReadOnly,
                        'D' => FileAttributes.Directory,
                        'C' => FileAttributes.Compressed,
                        'E' => FileAttributes.Encrypted,
                        'O' => FileAttributes.Offline,
                        'T' => FileAttributes.Temporary,
                        _ => 0,
                    };
                }
            }
            else if (value is not null)
            {
                attributes = (FileAttributes)Convert.ToUInt32(value, CultureInfo.InvariantCulture);
            }
        }
        catch (Exception exception) when (exception is COMException or RuntimeBinderException or InvalidCastException or OverflowException or ArgumentException)
        {
        }

        return attributes;
    }
}

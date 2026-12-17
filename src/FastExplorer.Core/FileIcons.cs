using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FastExplorer.Core;

/// <summary>
/// Semantic icons for shell rows whose paths the shell cannot resolve to an
/// icon (MTP device chains are <c>\\?\</c> device-interface names).
/// </summary>
public enum ShellIconKind
{
    None = 0,

    /// <summary>An MTP device on This PC (phone glyph).</summary>
    Device,

    /// <summary>A storage volume of an MTP device (hard-drive glyph).</summary>
    Storage,
}

/// <summary>
/// Shell icons for first paint, then optional real thumbnails.
/// <para>
/// Icons are cached per extension (and once for folders), so listing a folder
/// with 50,000 files decodes a few dozen bitmaps and shares them between rows.
/// Thumbnails are requested only for the grid view and only one at a time, so
/// browsing never waits for a slow shell extension.
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
public static class FileIcons
{
    private const uint ShgfiIcon = 0x0000_0100;
    private const uint ShgfiLargeIcon = 0x0000_0000;
    private const uint ShgfiThumbnail = 0x0000_0008;
    private const uint ShgfiUseFileAttributes = 0x0000_0010;
    private const uint ShgfiSysIconIndex = 0x0000_4000;
    private const uint FileAttributeNormal = 0x0000_0080;
    private const uint FileAttributeDirectory = 0x0000_0010;

    private static readonly ConcurrentDictionary<string, ImageSource> Icons = new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<ShellIconKind, ImageSource> SemanticIcons = new();

    private static readonly SolidColorBrush GlyphBrush = CreateGlyphBrush();

    /// <summary>
    /// Phone glyph for an MTP device, hard-drive glyph for its storage
    /// volumes: SHParseDisplayName cannot resolve <c>\\?\</c> device chains,
    /// so the shell never returns a real icon for these rows - a drawn symbol
    /// from the system icon font is used instead (never a folder, never
    /// empty).
    /// </summary>
    public static ImageSource SemanticIcon(ShellIconKind kind)
    {
        if (kind == ShellIconKind.None)
        {
            kind = ShellIconKind.Storage; // defensive: never an empty image
        }

        return SemanticIcons.GetOrAdd(
            kind,
            static k => GlyphIcon(k == ShellIconKind.Device ? "\uE8EA" : "\uEDA2")); // CellPhone / HardDrive
    }

    /// <summary>Draws a glyph from Segoe Fluent Icons (Segoe MDL2 Assets fallback) into a frozen image.</summary>
    private static ImageSource GlyphIcon(string glyph)
    {
        var typeface = new Typeface(
            new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontStyles.Normal,
            FontWeights.Normal,
            FontStretches.Normal);
        var text = new FormattedText(
            glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 32, GlyphBrush, 96.0);
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
        {
            context.DrawText(text, new Point((48 - text.Width) / 2, (48 - text.Height) / 2));
        }

        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    private static SolidColorBrush CreateGlyphBrush()
    {
        // Mid-gray reads on both the light and the dark row background.
        var brush = new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// The cached icon for a path. Cheap after the first call per extension, so
    /// it is safe to bind directly from a data template.
    /// </summary>
    public static ImageSource GetIcon(string path, bool isDirectory)
    {
        // Drive roots must not share the folder key: the first folder listed
        // caches its icon under "\" and every drive in This PC then shows a
        // folder icon. A drive root gets its own key, so the shell returns the
        // real drive icon.
        //
        // Shell paths (MTP devices, storage volumes, CLSID folders) have no
        // extension and no directory on disk: they get a per-path key so a
        // failed lookup can never poison the shared "\" folder key with an
        // empty image either.
        var key = ShellNamespace.IsShellPath(path)
            ? "shell\u001f" + (isDirectory ? 'd' : 'f') + "\u001f" + path
            : isDirectory ? (IsDriveRoot(path) ? path : @"\") : Path.GetExtension(path);
        if (Icons.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var icon = LoadIcon(path, isDirectory);
        Icons.TryAdd(key, icon);
        return icon;
    }

    /// <summary>True for "C:\" style roots (the path a drive entry carries).</summary>
    private static bool IsDriveRoot(string path) =>
        path.Length == 3 && path[1] == ':' && path[2] == '\\';

    /// <summary>
    /// Asks the shell for a real thumbnail (pictures, videos, PDFs). Returns
    /// null when Windows has no thumbnail, so the caller keeps the icon.
    /// </summary>
    public static Task<ImageSource?> GetThumbnailAsync(string path, bool isDirectory) =>
        isDirectory ? Task.FromResult<ImageSource?>(null) : Task.Run(() => LoadThumbnail(path));

    /// <summary>Drops the extension cache (used when the theme switches).</summary>
    public static void ClearCache() => Icons.Clear();

    private static ImageSource LoadIcon(string path, bool isDirectory)
    {
        if (ShellNamespace.IsShellPath(path))
        {
            // SHParseDisplayName understands ::-chains, so SHGetFileInfo (no
            // SHGFI_USEFILEATTRIBUTES) resolves the real item and returns the
            // device's or volume's actual icon; never an empty image.
            var shellIcon = ShellIcon(path);
            return shellIcon ?? GenericIcon(isDirectory);
        }

        var flags = ShgfiIcon | ShgfiLargeIcon | ShgfiUseFileAttributes;
        var attributes = isDirectory ? FileAttributeDirectory : FileAttributeNormal;

        if (!File.Exists(path) && !Directory.Exists(path))
        {
            // Ask for the generic file/folder icon of the shell instead of a
            // path that no longer resolves.
            flags |= ShgfiSysIconIndex;
        }

        if (SHGetFileInfoW(path, attributes, out var info, (uint)Marshal.SizeOf<ShFileInfo>(), flags) != IntPtr.Zero
            && info.IconHandle != IntPtr.Zero)
        {
            var image = FromHandle(info.IconHandle);
            DestroyImageList(info.IconHandle);
            return image;
        }

        return GenericIcon(isDirectory);
    }

    /// <summary>The item's own icon through the shell's path parser (CLSID/MTP chains included).</summary>
    private static ImageSource? ShellIcon(string path)
    {
        try
        {
            if (SHGetFileInfoW(path, 0, out var info, (uint)Marshal.SizeOf<ShFileInfo>(), ShgfiIcon | ShgfiLargeIcon)
                != IntPtr.Zero
                && info.IconHandle != IntPtr.Zero)
            {
                var image = FromHandle(info.IconHandle);
                DestroyImageList(info.IconHandle);
                return image;
            }
        }
        catch (Exception exception) when (exception is ExternalException or COMException or IOException)
        {
            // fall through to the generic icon
        }

        return null;
    }

    /// <summary>The shell's generic folder/file icon, requested by attribute so it always resolves.</summary>
    private static ImageSource GenericIcon(bool isDirectory)
    {
        try
        {
            var attributes = isDirectory ? FileAttributeDirectory : FileAttributeNormal;
            if (SHGetFileInfoW("generic", attributes, out var info, (uint)Marshal.SizeOf<ShFileInfo>(),
                    ShgfiIcon | ShgfiLargeIcon | ShgfiUseFileAttributes) != IntPtr.Zero
                && info.IconHandle != IntPtr.Zero)
            {
                var image = FromHandle(info.IconHandle);
                DestroyImageList(info.IconHandle);
                return image;
            }
        }
        catch (Exception exception) when (exception is ExternalException or COMException or IOException)
        {
            // last resort below
        }

        return new DrawingImage();
    }

    private static ImageSource? LoadThumbnail(string path)
    {
        try
        {
            var flags = ShgfiThumbnail | ShgfiUseFileAttributes;
            if (SHGetFileInfoW(path, FileAttributeNormal, out var info, (uint)Marshal.SizeOf<ShFileInfo>(), flags) ==
                IntPtr.Zero || info.IconHandle == IntPtr.Zero)
            {
                return null;
            }

            var image = FromHandle(info.IconHandle);
            DestroyImageList(info.IconHandle);
            return image;
        }
        catch (Exception exception) when (exception is COMException or ExternalException or IOException)
        {
            return null;
        }
    }

    private static ImageSource FromHandle(IntPtr handle)
    {
        // Frozen bitmaps can be shared across rows and threads.
        var source = Imaging.CreateBitmapSourceFromHIcon(handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        source.Freeze();
        return source;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr IconHandle;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHGetFileInfoW")]
    private static extern IntPtr SHGetFileInfoW(
        string path,
        uint fileAttributes,
        out ShFileInfo fileInfo,
        uint fileInfoSize,
        uint flags);

    // DestroyIcon lives in user32.dll, not shell32.dll; importing it from the
    // wrong library throws EntryPointNotFoundException and leaves every icon
    // binding empty.
    [DllImport("user32.dll", EntryPoint = "DestroyIcon")]
    private static extern bool DestroyImageList(IntPtr handle);
}

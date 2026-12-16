using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace FastExplorer.Core;

/// <summary>Shell verbs the file list and context menu need.</summary>
[SupportedOSPlatform("windows")]
public static class Shell
{
    private const uint FoDelete = 0x0003;
    private const ushort Fox2NoConfirmation = 0x0010;
    private const ushort Fox2AllowUndo = 0x0040;
    private const ushort Fox2NoConnectedElements = 0x2000;

    /// <summary>
    /// Sends paths to the recycle bin. Unlike <see cref="File.Delete"/> this is
    /// undoable and shows the same progress and conflict UI as Explorer.
    /// </summary>
    public static void DeleteToRecycleBin(IEnumerable<string> paths)
    {
        var fileList = Newline(paths);
        if (fileList.Length == 0)
        {
            return;
        }

        var operation = new ShFileOpStruct
        {
            Function = FoDelete,
            From = fileList,
            Flags = Fox2AllowUndo | Fox2NoConfirmation | Fox2NoConnectedElements,
        };
        var result = SHFileOperationW(ref operation);
        if (result != 0)
        {
            throw new IOException($"The shell could not delete the selection (error {result}).");
        }
    }

    /// <summary>
    /// Copies text to the clipboard with the raw Win32 API, so Core does not need
    /// WPF. The caller must own a window (the app routes this through the UI
    /// thread) because the clipboard is per-thread state for OpenClipboard.
    /// </summary>
    public static bool SetClipboardText(string text)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(30);
                continue;
            }

            try
            {
                EmptyClipboard();
                var bytes = (text.Length + 1) * sizeof(char);
                var handle = GlobalAlloc(0x0042 /* GMEM_MOVEABLE */, (nuint)bytes);
                if (handle == IntPtr.Zero)
                {
                    return false;
                }

                var target = GlobalLock(handle);
                if (target == IntPtr.Zero)
                {
                    GlobalFree(handle);
                    return false;
                }

                Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
                Marshal.WriteInt16(target, text.Length * sizeof(char), 0); // terminator
                GlobalUnlock(handle);
                // CF_UNICODETEXT; the handle now belongs to the clipboard.
                if (SetClipboardData(13, handle) == IntPtr.Zero)
                {
                    GlobalFree(handle);
                    return false;
                }

                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }

        return false;
    }

    /// <summary>Opens a path with its default handler, or the folder in Explorer.</summary>
    public static void Open(string path, bool selectInExplorer = false)
    {
        var arguments = selectInExplorer ? $"/select,\"{path}\"" : $"\"{path}\"";
        Process.Start(new ProcessStartInfo("explorer.exe", arguments) { UseShellExecute = true });
    }

    public static void OpenWithShell(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    /// <summary>Starts a new FastExplorer window on a folder.</summary>
    public static void OpenInNewWindow(string path)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable))
        {
            return;
        }

        Process.Start(new ProcessStartInfo(executable, $"\"{path}\"") { UseShellExecute = false });
    }

    /// <summary>Reveals changed entries in other open Explorer windows.</summary>
    public static void NotifyChanged(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            SHChangeNotify(0x00002000 /* SHCNE_UPDATEDIR */, 0x0000 /* SHCNF_PATHW */, path, IntPtr.Zero);
        }
    }

    public static string Newline(IEnumerable<string> paths)
    {
        var builder = new StringBuilder();
        foreach (var path in paths)
        {
            if (string.IsNullOrEmpty(path))
            {
                continue;
            }

            builder.Append(FileSystemService.Extended(path)).Append('\0');
        }

        // SHFileOperation wants a double-null-terminated list.
        return builder.Length == 0 ? string.Empty : builder.Append('\0').ToString();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr Window;
        public uint Function;
        public string? From;
        public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool AnyOperationsAborted;
        public IntPtr NameMappings;
        public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperationW(ref ShFileOpStruct operation);

    [DllImport("shell32.dll", EntryPoint = "SHChangeNotify")]
    private static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);

    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll")] private static extern bool CloseClipboard();

    [DllImport("user32.dll")] private static extern bool EmptyClipboard();

    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr data);

    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);

    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr handle);

    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);

    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
}

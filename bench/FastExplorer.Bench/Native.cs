using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace FastExplorer.Bench;

internal sealed class NativeCopyException : IOException
{
    public NativeCopyException(string operation, int errorCode, string source, string destination)
        : base($"{operation} failed with Win32 error {errorCode} ({new Win32Exception(errorCode).Message}). " +
               $"Source: {source}; destination: {destination}")
    {
        ErrorCode = errorCode;
    }

    public int ErrorCode { get; }

    public bool IsUnsupportedFlagError => ErrorCode is 1 or 50 or 87;
}

internal static class Native
{
    public const uint CopyFileNoBuffering = 0x00001000;
    public const uint CopyFileNoOffload = 0x00040000;
    public const uint CopyFileDisablePreAllocation = 0x04000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileExW(
        string existingFileName,
        string newFileName,
        IntPtr progressRoutine,
        IntPtr progressData,
        IntPtr cancel,
        uint copyFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct CopyFile2ExtendedParameters
    {
        public uint Size;
        public uint CopyFlags;
        public IntPtr Cancel;
        public IntPtr ProgressRoutine;
        public IntPtr CallbackContext;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CopyFile2(
        string existingFileName,
        string newFileName,
        ref CopyFile2ExtendedParameters extendedParameters);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(
        string directoryName,
        out ulong freeBytesAvailable,
        out ulong totalNumberOfBytes,
        out ulong totalNumberOfFreeBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSystemFileCacheSize(IntPtr minimumFileCacheSize, IntPtr maximumFileCacheSize, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(
        string fileName,
        StringBuilder volumePathName,
        uint bufferLength);

    public static void CopyFileEx(string source, string destination, uint flags)
    {
        string extendedSource = ToExtendedPath(source);
        string extendedDestination = ToExtendedPath(destination);

        if (!CopyFileExW(
                extendedSource,
                extendedDestination,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                flags))
        {
            int error = Marshal.GetLastWin32Error();
            throw new NativeCopyException("CopyFileExW", error, source, destination);
        }
    }

    public static void CopyFile2(string source, string destination, uint flags)
    {
        string extendedSource = ToExtendedPath(source);
        string extendedDestination = ToExtendedPath(destination);
        var parameters = new CopyFile2ExtendedParameters
        {
            Size = (uint)Marshal.SizeOf<CopyFile2ExtendedParameters>(),
            CopyFlags = flags,
            Cancel = IntPtr.Zero,
            ProgressRoutine = IntPtr.Zero,
            CallbackContext = IntPtr.Zero,
        };

        int hr = CopyFile2(extendedSource, extendedDestination, ref parameters);
        if (hr < 0)
        {
            int error = hr & 0xFFFF;
            throw new NativeCopyException(
                $"CopyFile2 (HRESULT 0x{hr:X8})",
                error == 0 ? hr : error,
                source,
                destination);
        }
    }

    public static string ToExtendedPath(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return @"\\?\UNC\" + fullPath[2..];
        }

        return @"\\?\" + fullPath;
    }

    public static ulong GetAvailableFreeSpace(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!GetDiskFreeSpaceExW(fullPath, out ulong available, out _, out _))
        {
            int error = Marshal.GetLastWin32Error();
            throw new IOException(
                $"GetDiskFreeSpaceExW failed for '{fullPath}': {error} ({new Win32Exception(error).Message})");
        }

        return available;
    }

    public static string GetVolumePath(string path)
    {
        string fullPath = Path.GetFullPath(path);
        var buffer = new StringBuilder(1024);
        if (GetVolumePathNameW(fullPath, buffer, (uint)buffer.Capacity))
        {
            return buffer.ToString();
        }

        return Path.GetPathRoot(fullPath) ?? fullPath;
    }

    /// <summary>
    /// Flushes the system file cache via SetSystemFileCacheSize. Requires
    /// SeIncreaseQuotaPrivilege and normally only succeeds for an elevated
    /// process; a failure is reported to the caller instead of being hidden.
    /// </summary>
    public static bool TryFlushSystemFileCache(out int errorCode)
    {
        if (SetSystemFileCacheSize(new IntPtr(-1), new IntPtr(-1), 0))
        {
            errorCode = 0;
            return true;
        }

        errorCode = Marshal.GetLastWin32Error();
        return false;
    }

    public static bool AreOnSameVolume(string firstPath, string secondPath)
    {
        string first = GetVolumePath(firstPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string second = GetVolumePath(secondPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
    }
}

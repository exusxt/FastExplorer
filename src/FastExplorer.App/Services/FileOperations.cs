using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using FastExplorer.Core;

namespace FastExplorer.App.Services;

/// <summary>
/// Shell-level file verbs that are not transfers: new folder, rename, delete to
/// the recycle bin, clipboard text. Everything that moves bytes goes through
/// the copy engine instead.
/// </summary>
public static class FileOperations
{
    public static string CreateFolder(string parent, string? name = null)
    {
        name ??= "New folder";
        var candidate = Path.Combine(parent, name);
        for (var index = 2; Directory.Exists(candidate) || File.Exists(candidate); index++)
        {
            candidate = Path.Combine(parent, $"{name} ({index})");
        }

        Directory.CreateDirectory(candidate);
        return candidate;
    }

    /// <summary>
    /// Renames in place. Explorer's rule: keep the name when the user only
    /// changed the extension, and never overwrite an existing entry.
    /// </summary>
    public static string Rename(string path, string newName)
    {
        newName = newName.Trim();
        if (newName.Length == 0 || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            // IOException on purpose: every caller filters on IOException /
            // UnauthorizedAccessException, and an ArgumentException would take
            // the dispatcher down instead of showing a message.
            throw new IOException("That file name is not valid.");
        }

        var parent = Path.GetDirectoryName(path) ?? path;
        var target = Path.Combine(parent, newName);
        if (string.Equals(path, target, StringComparison.OrdinalIgnoreCase))
        {
            return target;
        }

        if (File.Exists(target) || Directory.Exists(target))
        {
            throw new IOException($"'{newName}' already exists in this folder.");
        }

        if (Directory.Exists(path))
        {
            Directory.Move(path, target);
        }
        else
        {
            File.Move(path, target);
        }

        return target;
    }

    public static void DeleteToRecycleBin(IEnumerable<string> paths)
    {
        var list = paths.ToArray();
        if (list.Length == 0)
        {
            return;
        }

        Shell.DeleteToRecycleBin(list);
        Shell.NotifyChanged(list.Select(Path.GetDirectoryName).Where(p => !string.IsNullOrEmpty(p))!);
    }

    /// <summary>
    /// Puts files on the clipboard as CF_HDROP, the format Explorer and
    /// FastExplorer both read, so Copy here and Paste anywhere interoperate.
    /// </summary>
    public static void CopyFiles(IEnumerable<string> paths)
    {
        var drop = new StringCollection();
        drop.AddRange(paths.ToArray());
        Clipboard.SetFileDropList(drop);
    }

    /// <summary>Files on the clipboard, or null when the clipboard has none.</summary>
    public static string[]? GetClipboardFiles()
    {
        try
        {
            if (!Clipboard.ContainsFileDropList())
            {
                return null;
            }

            var files = Clipboard.GetFileDropList();
            var result = new string[files.Count];
            files.CopyTo(result, 0);
            return result;
        }
        catch (COMException)
        {
            // Another program holds the clipboard; the caller falls back.
            return null;
        }
    }

    public static void CopyText(string text)
    {
        // Clipboard calls must come from a thread that owns a window, so the
        // caller (UI thread) is responsible for invoking this there.
        if (!Shell.SetClipboardText(text))
        {
            MessageBox.Show("The clipboard is in use by another program.", "FastExplorer");
        }
    }

    public static void CopyText(IEnumerable<string> paths) => CopyText(string.Join(Environment.NewLine, paths));
}

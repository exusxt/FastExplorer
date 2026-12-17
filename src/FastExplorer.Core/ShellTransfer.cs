using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using FastExplorer.Core.Engine;
using Microsoft.CSharp.RuntimeBinder;

namespace FastExplorer.Core;

/// <summary>
/// Copy/move/delete for shell-only items (MTP devices, This PC namespace) -
/// the engine's fast path can only handle file-system paths. Operations run
/// through the shell's own Shell.Application object (the API Explorer scripts
/// have used forever for device transfers); the late binding is deliberate:
/// an early-bound IFileOperation interop was tried first and misbehaved on
/// current Windows (calls accepted, no side effects), while CopyHere is what
/// actually moves data to and from MTP devices.
/// </summary>
public static class ShellTransfer
{
    // FOF_SILENT | FOF_NOCONFIRMATION | FOF_NOERRORUI - the same contract as
    // the engine: conflicts were resolved before the job started.
    private const int CopyFlags = 0x0004 | 0x0010 | 0x0400;

    private const int StableChecks = 3;
    private const int StableIntervalMs = 250;
    private const int ItemTimeoutMs = 300_000;

    /// <summary>Runs the whole job and reports engine-compatible events.</summary>
    public static Task RunAsync(
        TransferJob job,
        IReadOnlyList<string> sources,
        string destination,
        bool overwrite,
        Action<TransferJob, EngineEvent> publish)
    {
        return Task.Run(() =>
        {
            // Shell.Application is apartment-threaded; one dedicated STA thread
            // per job means the object is always created and used on the same
            // thread - no marshaling, no message pump required.
            var thread = new Thread(() => RunCore(job, sources, destination, overwrite, publish))
            {
                IsBackground = true,
                Name = "FastExplorer shell transfer",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
        });
    }

    /// <summary>Downloads one shell item (MTP photo, ...) to a local folder.</summary>
    public static void CopyToDirectory(IReadOnlyList<string> sources, string destination)
        => RunCore(null, sources, destination, overwrite: true, static (_, _) => { });

    private static void RunCore(
        TransferJob? job,
        IReadOnlyList<string> sources,
        string destination,
        bool overwrite,
        Action<TransferJob, EngineEvent> publish)
    {
        if (job is null && destination.Length > 0)
        {
            Directory.CreateDirectory(destination);
        }

        var pending = new List<string>(sources.Count);
        foreach (var source in sources)
        {
            if (ShellNamespace.IsShellPath(source))
            {
                pending.Add(source);
            }
            else
            {
                // File-system sources travel through the engine (fast path) -
                // this type only covers the shell-only remainder.
                Execute(job, source, destination, overwrite, publish);
            }
        }

        // Overwrite off: pre-filter items that already exist - the same
        // "skip, but show it" contract as the engine; CopyHere runs with
        // NOCONFIRMATION below, so nothing ever asks twice.
        if (!overwrite && job is { Operation: not "delete" } && destination.Length > 0)
        {
            var existing = new HashSet<string>(ShellNamespace.Names(destination), StringComparer.OrdinalIgnoreCase);
            var kept = new List<string>(pending.Count);
            foreach (var source in pending)
            {
                if (existing.Contains(FileSystemService.Name(source)))
                {
                    if (job is not null) job.Skipped += 1;
                }
                else
                {
                    kept.Add(source);
                }
            }

            pending = kept;
        }

        // Sizes are read before anything is moved away.
        var sizes = new Dictionary<string, long>(pending.Count, StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        foreach (var source in pending)
        {
            var size = SizeOf(source);
            sizes[source] = size;
            totalBytes += size;
        }

        if (job is not null)
        {
            publish(job, new EngineEvent { Event = "planned", Files = pending.Count, Bytes = totalBytes });
        }

        long done = 0;
        long bytesDone = 0;
        long errors = 0;
        var cancelled = false;

        foreach (var source in pending)
        {
            // Cooperative pause/cancel at item boundaries.
            while (job?.State == TransferState.Paused)
            {
                Thread.Sleep(150);
            }

            if (job?.State == TransferState.Cancelled)
            {
                cancelled = true;
                break;
            }

            if (job is not null)
            {
                publish(job, new EngineEvent
                {
                    Event = "progress",
                    FilesDone = done,
                    FilesTotal = pending.Count,
                    BytesDone = bytesDone,
                    BytesTotal = totalBytes,
                    Errors = errors,
                    Skipped = job.Skipped,
                    Names = [FileSystemService.Name(source)],
                });
            }

            try
            {
                Execute(job, source, destination, overwrite, publish);
                done += 1;
                bytesDone += sizes.GetValueOrDefault(source);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                break;
            }
            catch (Exception ex)
            {
                errors += 1;
                if (job is not null)
                {
                    PublishError(job, publish, ex, FileSystemService.Name(source));
                }
            }
        }

        if (job is null)
        {
            return;
        }

        publish(job, new EngineEvent
        {
            Event = "completed",
            Ok = !cancelled && errors == 0,
            Cancelled = cancelled,
            Errors = errors,
            Skipped = job.Skipped,
            Bytes = bytesDone,
            BytesTotal = totalBytes,
            Files = done,
            TotalFiles = pending.Count,
            ElapsedMs = (long)(DateTime.UtcNow - job.CreatedAt).TotalMilliseconds,
        });
    }

    /// <summary>Executes one copy/move/delete through Shell.Application.</summary>
    private static void Execute(
        TransferJob? job,
        string source,
        string destination,
        bool overwrite,
        Action<TransferJob, EngineEvent> publish)
    {
        dynamic shell = CreateShell();
        dynamic item = ResolveItem(shell, source);

        if (job?.Operation == "delete")
        {
            try
            {
                item.InvokeVerb("delete");
            }
            catch (Exception exception) when (IsComFailure(exception))
            {
                throw new InvalidOperationException($"'{FileSystemService.Name(source)}' could not be deleted: {exception.Message}", exception);
            }

            WaitUntil(() => !Present(source), $"'{FileSystemService.Name(source)}' could not be deleted.");
            return;
        }

        if (destination.Length == 0)
        {
            throw new InvalidOperationException("The destination folder is unavailable.");
        }

        if (!ShellNamespace.IsShellPath(destination))
        {
            Directory.CreateDirectory(destination);
        }

        dynamic? destNs = shell.NameSpace(destination);
        if (destNs is null)
        {
            throw new DirectoryNotFoundException($"'{destination}' could not be opened.");
        }

        var name = FileSystemService.Name(source);
        try
        {
            destNs.CopyHere(item, CopyFlags);
        }
        catch (Exception exception) when (IsComFailure(exception))
        {
            throw new InvalidOperationException($"'{name}' could not be copied: {exception.Message}", exception);
        }

        var destFull = destination + "\\" + name;
        WaitUntil(() => Settled(destFull), $"'{name}' did not arrive in '{destination}'.");

        if (job?.Operation == "move")
        {
            // There is no MoveHere; a shell move is copy + remove the source.
            try
            {
                item.InvokeVerb("delete");
            }
            catch (Exception exception) when (IsComFailure(exception))
            {
                throw new InvalidOperationException($"'{name}' was copied but could not be removed from the source: {exception.Message}", exception);
            }

            WaitUntil(() => !Present(source), $"'{name}' was copied but could not be removed from the source.");
        }
    }

    private static dynamic CreateShell()
    {
        var type = Type.GetTypeFromProgID("Shell.Application")
            ?? throw new InvalidOperationException("Shell.Application is not available.");
        return (dynamic)Activator.CreateInstance(type)!;
    }

    /// <summary>Resolves "::{...}\folder\file" (or a real path) to a FolderItem.</summary>
    private static dynamic ResolveItem(dynamic shell, string path)
    {
        var parent = ParentOf(path);
        var name = FileSystemService.Name(path);

        dynamic? ns = null;
        try
        {
            ns = shell.NameSpace(parent);
        }
        catch (Exception exception) when (IsComFailure(exception))
        {
            // reported below
        }

        if (ns is null)
        {
            throw new DirectoryNotFoundException($"'{parent}' could not be opened.");
        }

        dynamic? item = null;
        try
        {
            item = ns.ParseName(name);
        }
        catch (Exception exception) when (IsComFailure(exception))
        {
            // fall through to the enumeration scan
        }

        if (item is null)
        {
            // ParseName misses on some devices; the item list does not.
            try
            {
                dynamic items = ns.Items();
                var count = (int)items.Count;
                for (var i = 0; i < count; i++)
                {
                    dynamic? each = items.Item(i);
                    if (each is not null && string.Equals((string?)each.Name ?? string.Empty, name, StringComparison.OrdinalIgnoreCase))
                    {
                        item = each;
                        break;
                    }
                }
            }
            catch (Exception exception) when (IsComFailure(exception))
            {
                // reported below
            }
        }

        return item ?? throw new FileNotFoundException($"'{name}' was not found in '{parent}'.");
    }

    /// <summary>
    /// CopyHere is asynchronous: completion is "present and settled" - the size
    /// (or child count, for folders) must hold still across several polls.
    /// </summary>
    private static void WaitUntil(Func<bool> condition, string failureMessage)
    {
        var waited = 0;
        while (!condition())
        {
            if (waited >= ItemTimeoutMs)
            {
                throw new TimeoutException(failureMessage);
            }

            Thread.Sleep(StableIntervalMs);
            waited += StableIntervalMs;
        }
    }

    private static bool Settled(string path)
    {
        if (!Present(path))
        {
            return false;
        }

        var first = Snapshot(path);
        for (var i = 1; i < StableChecks; i++)
        {
            Thread.Sleep(StableIntervalMs);
            if (!Equals(first, Snapshot(path)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Size for files, child count for folders - either changes while a copy runs.</summary>
    private static object Snapshot(string path)
    {
        try
        {
            if (ShellNamespace.IsShellPath(path))
            {
                var children = ShellNamespace.Names(path);
                return children.Count > 0 ? children.Count : ShellNamespace.TryGetSize(path);
            }

            var info = new FileInfo(path);
            if (info.Exists)
            {
                return info.Length;
            }

            var dir = new DirectoryInfo(path);
            if (dir.Exists)
            {
                return dir.GetFileSystemInfos().LongLength;
            }
        }
        catch (Exception exception) when (IsComFailure(exception) || exception is IOException or UnauthorizedAccessException)
        {
            // a mid-copy read failure simply counts as "not settled"
        }

        return -1L;
    }

    private static bool Present(string path)
    {
        try
        {
            if (ShellNamespace.IsShellPath(path))
            {
                var name = FileSystemService.Name(path);
                var parent = ParentOf(path);
                foreach (var existing in ShellNamespace.Names(parent))
                {
                    if (string.Equals(existing, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                return false;
            }

            return File.Exists(path) || Directory.Exists(path);
        }
        catch (Exception exception) when (IsComFailure(exception) || exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string ParentOf(string path)
    {
        var separator = path.LastIndexOf('\\');
        return separator > 0 ? path[..separator] : path;
    }

    private static long SizeOf(string path)
    {
        try
        {
            if (ShellNamespace.IsShellPath(path))
            {
                return ShellNamespace.TryGetSize(path);
            }
        }
        catch
        {
            // fall through
        }

        if (File.Exists(path))
        {
            try
            {
                return new FileInfo(path).Length;
            }
            catch
            {
                // fall through
            }
        }

        return 0;
    }

    private static bool IsComFailure(Exception exception)
        => exception is COMException
            or RuntimeBinderException
            or InvalidCastException
            or NullReferenceException;

    private static void PublishError(
        TransferJob job,
        Action<TransferJob, EngineEvent> publish,
        Exception? ex,
        string? fileName)
    {
        var error = ex?.InnerException?.Message ?? ex?.Message ?? string.Empty;
        publish(job, new EngineEvent
        {
            Event = "itemError",
            Path = fileName ?? string.Empty,
            Message = error.Length > 0 ? error : "Operation failed.",
        });
    }
}
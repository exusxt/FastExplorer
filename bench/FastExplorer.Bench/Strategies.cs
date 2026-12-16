using System.Buffers;
using System.Runtime.ExceptionServices;

namespace FastExplorer.Bench;

internal enum CopyKind
{
    ManagedFileCopy,
    CopyFileEx,
    CopyFile2,
    Stream,
}

internal sealed record StrategyDefinition(
    string Name,
    string Description,
    CopyKind Kind,
    int Workers,
    uint Flags,
    long NoBufferingMinBytes = 0)
{
    public bool HasNoBufferingFlag => (Flags & Native.CopyFileNoBuffering) != 0;

    public bool RestrictsNoBufferingToLargeFiles =>
        HasNoBufferingFlag && NoBufferingMinBytes > 0;

    public uint FlagsForLength(long length)
    {
        if (RestrictsNoBufferingToLargeFiles && length < NoBufferingMinBytes)
        {
            return Flags & ~Native.CopyFileNoBuffering;
        }

        return Flags;
    }

    public string FlagsText => FormatFlags(Flags);

    public CopyParameters ToParameters() => new(
        Kind.ToString(),
        Workers,
        Flags,
        $"0x{Flags:X8}",
        FlagsText,
        NoBufferingMinBytes,
        RestrictsNoBufferingToLargeFiles,
        Description);

    public static string FormatFlags(uint flags)
    {
        if (flags == 0)
        {
            return "none";
        }

        var names = new List<string>();
        if ((flags & Native.CopyFileNoBuffering) != 0)
        {
            names.Add("COPY_FILE_NO_BUFFERING");
        }

        if ((flags & Native.CopyFileNoOffload) != 0)
        {
            names.Add("COPY_FILE_NO_OFFLOAD");
        }

        if ((flags & Native.CopyFileDisablePreAllocation) != 0)
        {
            names.Add("COPY_FILE_DISABLE_PRE_ALLOCATION");
        }

        uint known = Native.CopyFileNoBuffering | Native.CopyFileNoOffload | Native.CopyFileDisablePreAllocation;
        uint remaining = flags & ~known;
        if (remaining != 0)
        {
            names.Add($"0x{remaining:X8}");
        }

        return string.Join(" | ", names);
    }
}

internal sealed record CopyParameters(
    string Method,
    int Workers,
    uint Flags,
    string FlagsHex,
    string FlagsText,
    long NoBufferingMinBytes,
    bool NoBufferingOnlyForLargeFiles,
    string Description);

internal static class Strategies
{
    private const long OneMiB = 1024L * 1024L;

    public static IReadOnlyList<StrategyDefinition> All { get; } =
    [
        new("filecopy-seq", "System.IO.File.Copy, sequential", CopyKind.ManagedFileCopy, 1, 0),
        new("filecopy-par-8", "System.IO.File.Copy, worker pool 8", CopyKind.ManagedFileCopy, 8, 0),
        new("filecopy-par-16", "System.IO.File.Copy, worker pool 16", CopyKind.ManagedFileCopy, 16, 0),
        new("copyfileex-seq", "CopyFileExW, flags 0, sequential", CopyKind.CopyFileEx, 1, 0),
        new("copyfileex-par-8", "CopyFileExW, flags 0, worker pool 8", CopyKind.CopyFileEx, 8, 0),
        new("copyfileex-par-16", "CopyFileExW, flags 0, worker pool 16", CopyKind.CopyFileEx, 16, 0),
        new(
            "copyfileex-hybrid-16",
            "CopyFileExW, NO_BUFFERING for files >= 1 MiB, worker pool 16",
            CopyKind.CopyFileEx,
            16,
            Native.CopyFileNoBuffering,
            OneMiB),
        new("copyfile2-seq", "CopyFile2, flags 0, sequential", CopyKind.CopyFile2, 1, 0),
        new("copyfile2-par-8", "CopyFile2, flags 0, worker pool 8", CopyKind.CopyFile2, 8, 0),
        new("copyfile2-par-16", "CopyFile2, flags 0, worker pool 16", CopyKind.CopyFile2, 16, 0),
        new("copyfile2-par-32", "CopyFile2, flags 0, worker pool 32", CopyKind.CopyFile2, 32, 0),
        new(
            "copyfile2-noprealloc-16",
            "CopyFile2, DISABLE_PRE_ALLOCATION, worker pool 16",
            CopyKind.CopyFile2,
            16,
            Native.CopyFileDisablePreAllocation),
        new(
            "copyfile2-nooffload-seq",
            "CopyFile2, NO_OFFLOAD, sequential",
            CopyKind.CopyFile2,
            1,
            Native.CopyFileNoOffload),
        new(
            "copyfile2-nobuf-seq",
            "CopyFile2, NO_BUFFERING for files >= 1 MiB, sequential",
            CopyKind.CopyFile2,
            1,
            Native.CopyFileNoBuffering,
            OneMiB),
        new(
            "copyfile2-noprealloc-nooffload-16",
            "CopyFile2, DISABLE_PRE_ALLOCATION | NO_OFFLOAD, worker pool 16",
            CopyKind.CopyFile2,
            16,
            Native.CopyFileDisablePreAllocation | Native.CopyFileNoOffload),
        new("stream-par-8", "Custom 1 MiB pooled-buffer FileStream copy, worker pool 8", CopyKind.Stream, 8, 0),
        new("stream-par-16", "Custom 1 MiB pooled-buffer FileStream copy, worker pool 16", CopyKind.Stream, 16, 0),
    ];

    public static IReadOnlyList<string> QuickDefaultNames { get; } =
    [
        "filecopy-seq",
        "filecopy-par-16",
        "copyfileex-seq",
        "copyfileex-par-16",
        "copyfileex-hybrid-16",
        "copyfile2-seq",
        "copyfile2-par-8",
        "copyfile2-par-16",
        "copyfile2-par-32",
        "copyfile2-noprealloc-16",
        "copyfile2-nooffload-seq",
        "copyfile2-nobuf-seq",
        "stream-par-8",
        "stream-par-16",
    ];

    private static readonly Dictionary<string, StrategyDefinition> ByName =
        All.ToDictionary(strategy => strategy.Name, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<StrategyDefinition> Resolve(string? requested, ProfileDefinition profile)
    {
        IEnumerable<string> names;
        if (!string.IsNullOrWhiteSpace(requested))
        {
            names = requested
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        else if (profile.Name == "quick")
        {
            names = QuickDefaultNames;
        }
        else
        {
            names = All.Select(strategy => strategy.Name);
        }

        var resolved = new List<StrategyDefinition>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
        {
            if (!ByName.TryGetValue(name, out StrategyDefinition? strategy))
            {
                throw new CliException(
                    $"Unknown strategy '{name}'. Use --list to see the available strategy names.");
            }

            if (seen.Add(strategy.Name))
            {
                resolved.Add(strategy);
            }
        }

        if (resolved.Count == 0)
        {
            throw new CliException("No strategies were selected.");
        }

        return resolved;
    }

    public static void Execute(StrategyDefinition strategy, CorpusPlan plan, string destinationRoot)
    {
        Directory.CreateDirectory(destinationRoot);
        CreateDestinationDirectories(strategy, plan, destinationRoot);

        if (strategy.Kind == CopyKind.Stream)
        {
            RunStreamWorkers(strategy, plan, destinationRoot);
            return;
        }

        RunWorkerPool(plan.FileCount, strategy.Workers, index =>
        {
            PlannedFile file = plan.Files[index];
            string destinationPath = Path.Combine(destinationRoot, file.RelativePath);
            switch (strategy.Kind)
            {
                case CopyKind.ManagedFileCopy:
                    File.Copy(file.SourcePath, destinationPath, overwrite: false);
                    break;
                case CopyKind.CopyFileEx:
                    Native.CopyFileEx(file.SourcePath, destinationPath, strategy.FlagsForLength(file.Length));
                    break;
                case CopyKind.CopyFile2:
                    Native.CopyFile2(file.SourcePath, destinationPath, strategy.FlagsForLength(file.Length));
                    break;
                default:
                    throw new InvalidOperationException($"Unhandled copy kind: {strategy.Kind}");
            }
        });
    }

    private static void CreateDestinationDirectories(
        StrategyDefinition strategy,
        CorpusPlan plan,
        string destinationRoot)
    {
        RunWorkerPool(plan.Directories.Count, strategy.Workers, index =>
        {
            string relativeDirectory = plan.Directories[index];
            string destinationDirectory = Path.Combine(destinationRoot, relativeDirectory);
            Directory.CreateDirectory(destinationDirectory);
        });
    }

    private static void RunStreamWorkers(StrategyDefinition strategy, CorpusPlan plan, string destinationRoot)
    {
        int workerCount = Math.Min(strategy.Workers, plan.FileCount);
        if (workerCount <= 0)
        {
            return;
        }

        if (workerCount == 1)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent((int)OneMiB);
            try
            {
                for (int i = 0; i < plan.FileCount; i++)
                {
                    CopyStreamFile(plan.Files[i], destinationRoot, buffer);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return;
        }

        int nextIndex = -1;
        Exception? failure = null;
        var threads = new Thread[workerCount];
        for (int worker = 0; worker < workerCount; worker++)
        {
            threads[worker] = new Thread(() =>
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent((int)OneMiB);
                try
                {
                    while (true)
                    {
                        if (Volatile.Read(ref failure) is not null)
                        {
                            return;
                        }

                        int index = Interlocked.Increment(ref nextIndex);
                        if (index >= plan.FileCount)
                        {
                            return;
                        }

                        CopyStreamFile(plan.Files[index], destinationRoot, buffer);
                    }
                }
                catch (Exception exception)
                {
                    Interlocked.CompareExchange(ref failure, exception, null);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            })
            {
                IsBackground = true,
                Name = $"bench-stream-{worker}",
            };
            threads[worker].Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static void CopyStreamFile(PlannedFile file, string destinationRoot, byte[] buffer)
    {
        string destinationPath = Path.Combine(destinationRoot, file.RelativePath);
        using var source = new FileStream(
            file.SourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1,
            FileOptions.SequentialScan);
        using var destination = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 1,
            FileOptions.SequentialScan);

        int read;
        while ((read = source.Read(buffer, 0, (int)OneMiB)) > 0)
        {
            destination.Write(buffer, 0, read);
        }
    }

    private static void RunWorkerPool(int itemCount, int requestedWorkers, Action<int> action)
    {
        if (itemCount == 0)
        {
            return;
        }

        int workerCount = Math.Min(itemCount, Math.Max(1, requestedWorkers));
        if (workerCount == 1)
        {
            for (int i = 0; i < itemCount; i++)
            {
                action(i);
            }

            return;
        }

        int nextIndex = -1;
        Exception? failure = null;
        var threads = new Thread[workerCount];
        for (int worker = 0; worker < workerCount; worker++)
        {
            threads[worker] = new Thread(() =>
            {
                try
                {
                    while (true)
                    {
                        if (Volatile.Read(ref failure) is not null)
                        {
                            return;
                        }

                        int index = Interlocked.Increment(ref nextIndex);
                        if (index >= itemCount)
                        {
                            return;
                        }

                        action(index);
                    }
                }
                catch (Exception exception)
                {
                    Interlocked.CompareExchange(ref failure, exception, null);
                }
            })
            {
                IsBackground = true,
                Name = $"bench-copy-{worker}",
            };
            threads[worker].Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}

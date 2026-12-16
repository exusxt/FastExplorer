using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace FastExplorer.Bench;

internal sealed class CliException : Exception
{
    public CliException(string message)
        : base(message)
    {
    }
}

internal sealed class CliOptions
{
    public const int Seed = 0x5EED;

    public string ProfileName { get; private set; } = "quick";

    public bool Keep { get; private set; }

    public string? RootBase { get; private set; }

    public string? StrategyList { get; private set; }

    public bool ListOnly { get; private set; }

    public bool Help { get; private set; }

    public bool FlushCache { get; private set; }

    public double SettleSeconds { get; private set; } = 10;

    public static CliOptions Parse(string[] args)
    {
        var options = new CliOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string argument = args[i];
            if (argument is "--keep")
            {
                options.Keep = true;
            }
            else if (argument is "--list")
            {
                options.ListOnly = true;
            }
            else if (argument is "--flush-cache")
            {
                options.FlushCache = true;
            }
            else if (TryReadValue(args, ref i, argument, "--settle-seconds", out string settle))
            {
                try
                {
                    options.SettleSeconds = double.Parse(settle, CultureInfo.InvariantCulture);
                }
                catch (FormatException)
                {
                    throw new CliException($"Invalid --settle-seconds value '{settle}'.");
                }

                if (options.SettleSeconds < 0 || options.SettleSeconds > 300)
                {
                    throw new CliException("--settle-seconds must be between 0 and 300.");
                }
            }
            else if (argument is "--help" or "-h")
            {
                options.Help = true;
            }
            else if (TryReadValue(args, ref i, argument, "--profile", out string profile))
            {
                options.ProfileName = profile;
            }
            else if (TryReadValue(args, ref i, argument, "--root", out string root))
            {
                options.RootBase = root;
            }
            else if (TryReadValue(args, ref i, argument, "--strategies", out string strategies))
            {
                options.StrategyList = strategies;
            }
            else
            {
                throw new CliException($"Unknown argument '{argument}'.");
            }
        }

        return options;
    }

    private static bool TryReadValue(
        string[] args,
        ref int index,
        string argument,
        string option,
        out string value)
    {
        if (argument.Equals(option, StringComparison.Ordinal))
        {
            if (index + 1 >= args.Length)
            {
                throw new CliException($"Missing value for {option}.");
            }

            value = args[++index];
            return true;
        }

        string prefix = option + "=";
        if (argument.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = argument[prefix.Length..];
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new CliException($"Missing value for {option}.");
            }

            return true;
        }

        value = string.Empty;
        return false;
    }
}

internal static class Program
{
    private const long OneMiB = 1024L * 1024L;
    private const long SafetyHeadroomBytes = 512L * OneMiB;

    public static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (CliException exception)
        {
            Console.Error.WriteLine($"Error: {exception.Message}");
            Console.Error.WriteLine();
            PrintUsage(Console.Error);
            return 2;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Benchmark failed: {exception}");
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        CliOptions options = CliOptions.Parse(args);
        if (options.Help)
        {
            PrintUsage(Console.Out);
            return 0;
        }

        if (options.ListOnly)
        {
            PrintList();
            return 0;
        }

        ProfileDefinition profile = ProfileDefinition.Parse(options.ProfileName);
        IReadOnlyList<StrategyDefinition> selectedStrategies = Strategies.Resolve(options.StrategyList, profile);
        string tempRoot = CreateTempRoot(options.RootBase);
        string resultsPath = Report.GetResultsPath();
        var skipped = new List<SkippedStrategy>();
        var runs = new List<RunRecord>();
        int exitCode = 0;

        try
        {
            MachineInfo machine = Report.CaptureMachine(tempRoot, tempRoot);
            Report.PrintHeader(machine, profile, selectedStrategies, tempRoot, options);

            long freeBytes = (long)machine.FreeBytesAtStart;
            long requiredBytes = profile.EstimateCorpusBytes + profile.EstimateLargestSuiteBytes + SafetyHeadroomBytes;
            if (freeBytes < requiredBytes)
            {
                throw new IOException(
                    $"Insufficient free space: need at least {Report.FormatBytes(requiredBytes)} " +
                    $"for corpus plus working set, but {Report.FormatBytes(freeBytes)} is available on " +
                    $"{machine.DestinationVolume}.");
            }

            if (freeBytes < requiredBytes + 1024L * OneMiB)
            {
                Console.WriteLine(
                    $"WARNING: low free space ({Report.FormatBytes(freeBytes)} available; " +
                    $"estimated requirement {Report.FormatBytes(requiredBytes)}).");
            }

            Console.WriteLine($"Generating {profile.Name} corpus (seed fixed, deterministic content)...");
            var corpusTimer = Stopwatch.StartNew();
            CorpusSet corpus = CorpusBuilder.Generate(tempRoot, profile);
            corpusTimer.Stop();
            Console.WriteLine($"Corpus ready in {corpusTimer.Elapsed.TotalSeconds:F1} s; " +
                              $"{corpus.TotalFiles:N0} files, {Report.FormatBytes(corpus.TotalBytes)} total.");
            Report.PrintCorpus(corpus.Suites);

            string cacheFlushState = ResolveCacheFlushState(options);
            Console.WriteLine(
                cacheFlushState.StartsWith("enabled", StringComparison.Ordinal)
                    ? $"Cache flush requested: {cacheFlushState}"
                    : $"Cache flush: {cacheFlushState}");
            Console.WriteLine(
                $"Settle after cache flush: {options.SettleSeconds:F1} s of idle time per repetition.");

            IReadOnlyList<StrategyDefinition> availableStrategies =
                WarmUp(selectedStrategies, tempRoot, skipped);
            IReadOnlyList<StrategyInfo> strategyInfos =
                selectedStrategies.Select(strategy => new StrategyInfo(strategy.Name, strategy.ToParameters())).ToArray();
            IReadOnlyList<CorpusInfo> corpusInfos = corpus.Suites
                .Select(suite => new CorpusInfo(
                    suite.Name,
                    suite.Root,
                    suite.FileCount,
                    suite.Bytes,
                    suite.DirectoryCount,
                    profile.Repetitions))
                .ToArray();

            BenchmarkResults BuildCurrentResults() => BuildResults(
                profile,
                options,
                tempRoot,
                resultsPath,
                machine,
                cacheFlushState,
                strategyInfos,
                corpusInfos,
                runs,
                skipped,
                corpus.Suites);

            for (int suiteIndex = 0; suiteIndex < corpus.Suites.Count; suiteIndex++)
            {
                SuiteCorpus suite = corpus.Suites[suiteIndex];
                for (int repetition = 1; repetition <= profile.Repetitions; repetition++)
                {
                    if (options.FlushCache)
                    {
                        Console.WriteLine(
                            $"Settling for {options.SettleSeconds:F1} s before {suite.Name} rep {repetition}...");
                        Thread.Sleep(TimeSpan.FromSeconds(options.SettleSeconds));
                    }

                    StrategyDefinition[] order = BuildStrategyOrder(
                        availableStrategies,
                        CliOptions.Seed,
                        suiteIndex,
                        repetition);

                    for (int position = 0; position < order.Length; position++)
                    {
                        StrategyDefinition strategy = order[position];
                        Console.WriteLine(
                            $"Running {suite.Name} rep {repetition}/{profile.Repetitions}, " +
                            $"order {position + 1}/{order.Length}: {strategy.Name}");

                        string runDirectory = Path.Combine(
                            tempRoot,
                            "runs",
                            $"{suite.Name}-{strategy.Name}-r{repetition}");
                        RunRecord run = RunOne(
                            strategy,
                            suite,
                            runDirectory,
                            repetition,
                            position + 1,
                            options.Keep);

                        runs.Add(run);
                        if (run.Status == "skipped")
                        {
                            skipped.Add(new SkippedStrategy(strategy.Name, run.Note ?? "unsupported"));
                            Console.WriteLine($"  skipped: {run.Note}");
                        }
                        else if (run.Status == "failed")
                        {
                            exitCode = 1;
                            Console.Error.WriteLine(
                                $"  FAILED {suite.Name}/{strategy.Name} rep {repetition}: {run.Note}");
                        }
                        else
                        {
                            Console.WriteLine(
                                $"  {run.CopyMs:F1} ms, {run.MebibytesPerSecond:F1} MiB/s, " +
                                $"{run.FilesPerSecond:N0} files/s, verify {run.Verification}");
                        }

                        Report.WriteResults(BuildCurrentResults());
                    }
                }
            }

            BenchmarkResults finalResults = BuildCurrentResults();
            string writtenPath = Report.WriteResults(finalResults);

            foreach (SuiteCorpus suite in corpus.Suites)
            {
                Report.PrintTable(suite.Name, corpus.Suites, runs);
            }

            Report.PrintSkips(skipped);
            Report.PrintWinners(finalResults.Winners);
            Console.WriteLine();
            Console.WriteLine($"Results JSON: {writtenPath}");
            if (exitCode != 0)
            {
                Console.Error.WriteLine(
                    $"Benchmark completed with {runs.Count(run => run.Status == "failed")} failed run(s).");
            }

            return exitCode;
        }
        finally
        {
            if (options.Keep)
            {
                Console.WriteLine($"Kept temp data: {tempRoot}");
            }
            else
            {
                if (TryDeleteDirectory(tempRoot, out string? cleanupError))
                {
                    Console.WriteLine("Temp data deleted.");
                }
                else
                {
                    Console.Error.WriteLine($"WARNING: could not completely delete temp data '{tempRoot}': {cleanupError}");
                }
            }
        }
    }

    private static IReadOnlyList<StrategyDefinition> WarmUp(
        IReadOnlyList<StrategyDefinition> strategies,
        string tempRoot,
        List<SkippedStrategy> skipped)
    {
        Console.WriteLine("Warming up discovery, P/Invoke paths, worker pools, and buffer pool...");
        string warmRoot = Path.Combine(tempRoot, "warmup");
        string sourceRoot = Path.Combine(warmRoot, "source");
        string destinationRoot = Path.Combine(warmRoot, "destination");
        Directory.CreateDirectory(sourceRoot);
        Directory.CreateDirectory(destinationRoot);

        try
        {
            WriteWarmupFile(Path.Combine(sourceRoot, "small.bin"), 4L * 1024);
            WriteWarmupFile(Path.Combine(sourceRoot, "large.bin"), 2L * OneMiB);
            _ = CorpusDiscovery.Discover(sourceRoot);

            byte[][] buffers = new byte[16][];
            for (int i = 0; i < buffers.Length; i++)
            {
                buffers[i] = System.Buffers.ArrayPool<byte>.Shared.Rent((int)OneMiB);
            }

            foreach (byte[] buffer in buffers)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }

            CorpusPlan warmPlan = CorpusDiscovery.Discover(sourceRoot);
            var unavailable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (StrategyDefinition strategy in strategies)
            {
                string destination = Path.Combine(destinationRoot, strategy.Name);
                try
                {
                    Strategies.Execute(strategy, warmPlan, destination);
                }
                catch (Exception exception) when (IsUnsupported(exception))
                {
                    unavailable[strategy.Name] =
                        $"warmup reported unsupported flags/API: {exception.Message}";
                    Console.WriteLine($"  {strategy.Name}: unavailable ({exception.Message})");
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine($"  warmup warning for {strategy.Name}: {exception.Message}");
                }
                finally
                {
                    TryDeleteDirectory(destination, out _);
                }
            }

            foreach (StrategyDefinition strategy in strategies)
            {
                if (unavailable.TryGetValue(strategy.Name, out string? reason))
                {
                    skipped.Add(new SkippedStrategy(strategy.Name, reason));
                }
            }

            return strategies
                .Where(strategy => !unavailable.ContainsKey(strategy.Name))
                .ToArray();
        }
        finally
        {
            TryDeleteDirectory(warmRoot, out _);
        }
    }

    private static string ResolveCacheFlushState(CliOptions options)
    {
        if (!options.FlushCache)
        {
            return "disabled (warm-cache runs; pass --flush-cache to attempt a system cache flush per repetition)";
        }

        if (!Native.TryFlushSystemFileCache(out int errorCode))
        {
            if (errorCode == 5)
            {
                return "requested, but blocked: SetSystemFileCacheSize requires SeIncreaseQuotaPrivilege " +
                       "(typically an elevated process); runs are warm-cache";
            }

            return $"requested, but failed with Win32 error {errorCode} " +
                   $"({new Win32Exception(errorCode).Message}); runs are warm-cache";
        }

        return "enabled: SetSystemFileCacheSize flushed the system file cache before each repetition";
    }

    private static RunRecord RunOne(
        StrategyDefinition strategy,
        SuiteCorpus suite,
        string destinationRoot,
        int repetition,
        int order,
        bool keep)
    {
        var discoveryTimer = Stopwatch.StartNew();
        CorpusPlan plan = CorpusDiscovery.Discover(suite.Root);
        discoveryTimer.Stop();

        using Process process = Process.GetCurrentProcess();
        process.Refresh();
        TimeSpan cpuBefore = process.TotalProcessorTime;
        string? copyFailure = null;
        string? skipReason = null;
        long peakWorkingSet = 0;
        var copyTimer = new Stopwatch();

        try
        {
            using var sampler = new WorkingSetSampler(process);
            copyTimer.Start();
            try
            {
                Strategies.Execute(strategy, plan, destinationRoot);
            }
            catch (Exception exception)
            {
                if (IsUnsupported(exception))
                {
                    skipReason = $"unsupported by this Windows/filesystem: {exception.Message}";
                }
                else
                {
                    copyFailure = $"{exception.GetType().Name}: {exception.Message}";
                }
            }
            finally
            {
                copyTimer.Stop();
            }

            peakWorkingSet = sampler.PeakWorkingSetBytes;
        }
        finally
        {
            if (copyTimer.IsRunning)
            {
                copyTimer.Stop();
            }
        }

        process.Refresh();
        TimeSpan cpuAfter = process.TotalProcessorTime;
        double copyMilliseconds = copyTimer.Elapsed.TotalMilliseconds;
        double cpuPercent = copyMilliseconds > 0
            ? (cpuAfter - cpuBefore).TotalMilliseconds / copyMilliseconds * 100d
            : 0;

        var verificationTimer = Stopwatch.StartNew();
        (long verifiedFiles, long verifiedBytes) = VerifyDestination(destinationRoot);
        verificationTimer.Stop();
        bool verified = verifiedFiles == plan.FileCount && verifiedBytes == plan.TotalBytes;
        string verification = verified
            ? "OK"
            : $"FAIL ({verifiedFiles:N0}/{plan.FileCount:N0} files, " +
              $"{Report.FormatBytes(verifiedBytes)}/{Report.FormatBytes(plan.TotalBytes)})";

        string status;
        string? note;
        if (skipReason is not null)
        {
            status = "skipped";
            note = skipReason;
        }
        else if (copyFailure is not null)
        {
            status = "failed";
            note = copyFailure + (verified ? string.Empty : $"; verification {verification}");
        }
        else if (!verified)
        {
            status = "failed";
            note = $"VERIFY FAILURE: expected {plan.FileCount:N0} files / {plan.TotalBytes:N0} bytes, " +
                   $"found {verifiedFiles:N0} files / {verifiedBytes:N0} bytes";
            Console.Error.WriteLine($"VERIFY FAILURE {suite.Name}/{strategy.Name}: {note}");
        }
        else
        {
            status = "ok";
            note = null;
        }

        bool destinationExists = Directory.Exists(destinationRoot);
        bool destinationKept = keep && destinationExists;
        if (!keep && destinationExists)
        {
            if (!TryDeleteDirectory(destinationRoot, out string? deleteError))
            {
                note = string.IsNullOrEmpty(note)
                    ? $"destination cleanup failed: {deleteError}"
                    : $"{note}; destination cleanup failed: {deleteError}";
            }
        }

        double copySeconds = Math.Max(copyMilliseconds / 1000d, 0.000001);
        return new RunRecord
        {
            Suite = suite.Name,
            Strategy = strategy.Name,
            Repetition = repetition,
            Order = order,
            Status = status,
            DiscoveryMs = discoveryTimer.Elapsed.TotalMilliseconds,
            CopyMs = copyMilliseconds,
            FilesPerSecond = plan.FileCount / copySeconds,
            MebibytesPerSecond = plan.TotalBytes / (1024d * 1024d) / copySeconds,
            ProcessCpuPercent = cpuPercent,
            PeakWorkingSetBytes = peakWorkingSet,
            Bytes = plan.TotalBytes,
            FileCount = plan.FileCount,
            Verification = verification,
            VerifiedFileCount = verifiedFiles,
            VerifiedBytes = verifiedBytes,
            VerificationMs = verificationTimer.Elapsed.TotalMilliseconds,
            Parameters = strategy.ToParameters(),
            DestinationPath = destinationRoot,
            DestinationKept = destinationKept,
            Note = note,
        };
    }

    private static bool IsUnsupported(Exception exception)
    {
        if (exception is NativeCopyException native)
        {
            return native.IsUnsupportedFlagError;
        }

        return exception is EntryPointNotFoundException or PlatformNotSupportedException;
    }

    private static (long FileCount, long Bytes) VerifyDestination(string destinationRoot)
    {
        if (!Directory.Exists(destinationRoot))
        {
            return (0, 0);
        }

        long count = 0;
        long bytes = 0;
        foreach (string file in Directory.EnumerateFiles(destinationRoot, "*", SearchOption.AllDirectories))
        {
            count++;
            bytes += new FileInfo(file).Length;
        }

        return (count, bytes);
    }

    private static StrategyDefinition[] BuildStrategyOrder(
        IReadOnlyList<StrategyDefinition> strategies,
        int seed,
        int suiteIndex,
        int repetition)
    {
        StrategyDefinition[] order = strategies.ToArray();
        var random = new Random(unchecked(seed + suiteIndex * 1009 + repetition * 7919));
        for (int i = order.Length - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (order[i], order[j]) = (order[j], order[i]);
        }

        return order;
    }

    private static BenchmarkResults BuildResults(
        ProfileDefinition profile,
        CliOptions options,
        string tempRoot,
        string resultsPath,
        MachineInfo machine,
        string cacheFlushState,
        IReadOnlyList<StrategyInfo> strategyInfos,
        IReadOnlyList<CorpusInfo> corpusInfos,
        IReadOnlyList<RunRecord> runs,
        IReadOnlyList<SkippedStrategy> skipped,
        IReadOnlyList<SuiteCorpus> suites)
    {
        var caveats = new List<string>
        {
            cacheFlushState.StartsWith("enabled", StringComparison.Ordinal)
                ? "The system file cache was flushed before each repetition, but Windows standby/working-set " +
                  "memory, NTFS metadata caching, and any storage-device caches are not reset; treat results as " +
                  "approximate cold-cache observations."
                : Report.WarmCacheCaveat,
            "Source and destination share one volume, so reads and writes contend on the same storage device.",
            "Process CPU% is normalized per logical core; values can exceed 100%.",
            "Peak working set is sampled approximately every 20 ms during the copy.",
            "Copy wall time includes destination directory creation and file copies; " +
            "discovery, verification, and deletion are excluded.",
            "Results are specific to this machine, storage device, filesystem, and cache state.",
        };

        return new BenchmarkResults
        {
            GeneratedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            Profile = profile.Name,
            Repetitions = profile.Repetitions,
            Seed = CliOptions.Seed,
            TempRoot = tempRoot,
            ResultsPath = resultsPath,
            KeepRequested = options.Keep,
            CacheFlush = cacheFlushState,
            SettleSeconds = options.SettleSeconds,
            Caveats = caveats,
            Machine = machine,
            SelectedStrategies = strategyInfos,
            Corpora = corpusInfos,
            Runs = runs.ToArray(),
            Skipped = skipped.ToArray(),
            Winners = Report.BuildWinners(suites, runs),
        };
    }

    private static string CreateTempRoot(string? requestedRoot)
    {
        string rootBase = Path.GetFullPath(
            string.IsNullOrWhiteSpace(requestedRoot) ? Path.GetTempPath() : requestedRoot);
        Directory.CreateDirectory(rootBase);

        for (int attempt = 0; attempt < 10; attempt++)
        {
            string unique = $"FastExplorerBench-{DateTime.UtcNow:yyyyMMdd-HHmmss}-" +
                            $"{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}";
            string candidate = Path.Combine(rootBase, unique);
            if (!Directory.Exists(candidate))
            {
                Directory.CreateDirectory(candidate);
                return candidate;
            }
        }

        throw new IOException($"Could not create a unique benchmark directory under '{rootBase}'.");
    }

    private static bool TryDeleteDirectory(string path, out string? error)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }

                error = null;
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == 2)
                {
                    error = exception.Message;
                    return false;
                }

                Thread.Sleep(100);
            }
        }

        error = null;
        return true;
    }

    private static void WriteWarmupFile(string path, long size)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[64 * 1024];
        new Random(1234).NextBytes(buffer);
        long remaining = size;
        while (remaining > 0)
        {
            int count = (int)Math.Min(remaining, buffer.Length);
            stream.Write(buffer, 0, count);
            remaining -= count;
        }
    }

    private static void PrintList()
    {
        Console.WriteLine("Profiles:");
        Console.WriteLine("  quick  1 repetition, ~1.5 GiB corpus, 14 selected strategies (under ~10 min target)");
        Console.WriteLine("  full   2 repetitions, ~2.0 GiB corpus, all strategies");
        Console.WriteLine();
        Console.WriteLine("Strategies:");
        foreach (StrategyDefinition strategy in Strategies.All)
        {
            Console.WriteLine(
                $"  {strategy.Name,-34} workers={strategy.Workers,-2} " +
                $"flags={strategy.FlagsText}");
            Console.WriteLine($"    {strategy.Description}");
        }

        Console.WriteLine();
        Console.WriteLine("Quick default strategies:");
        Console.WriteLine($"  {string.Join(", ", Strategies.QuickDefaultNames)}");
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine(
            "Usage: dotnet run --project bench/FastExplorer.Bench -c Release -- [options]");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --profile quick|full    Corpus/profile (default: quick)");
        writer.WriteLine("  --strategies a,b,c      Run only the named strategies");
        writer.WriteLine("  --root <dir>            Parent directory for the unique temp benchmark root");
        writer.WriteLine("  --keep                  Keep corpus and run destinations; prints temp path");
        writer.WriteLine("  --list                  List profiles and strategies, then exit");
        writer.WriteLine("  --help                  Show this help");
        writer.WriteLine();
        writer.WriteLine(
            "Example: dotnet run --project bench/FastExplorer.Bench -c Release -- --profile quick");
    }
}

internal sealed class WorkingSetSampler : IDisposable
{
    private readonly Process _process;
    private readonly Thread _thread;
    private volatile bool _stop;
    private long _peakWorkingSetBytes;

    public WorkingSetSampler(Process process)
    {
        _process = process;
        _peakWorkingSetBytes = process.WorkingSet64;
        _thread = new Thread(SampleLoop)
        {
            IsBackground = true,
            Name = "bench-working-set",
        };
        _thread.Start();
    }

    public long PeakWorkingSetBytes => Interlocked.Read(ref _peakWorkingSetBytes);

    private void SampleLoop()
    {
        while (!_stop)
        {
            try
            {
                _process.Refresh();
                long current = _process.WorkingSet64;
                long peak = Interlocked.Read(ref _peakWorkingSetBytes);
                if (current > peak)
                {
                    Interlocked.Exchange(ref _peakWorkingSetBytes, current);
                }
            }
            catch (Exception)
            {
                // Process metrics are best effort and must not fail a copy.
            }

            Thread.Sleep(20);
        }
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join();
        try
        {
            _process.Refresh();
            long current = _process.WorkingSet64;
            long peak = Interlocked.Read(ref _peakWorkingSetBytes);
            if (current > peak)
            {
                Interlocked.Exchange(ref _peakWorkingSetBytes, current);
            }
        }
        catch (Exception)
        {
            // Best effort.
        }
    }
}

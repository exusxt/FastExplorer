using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace FastExplorer.Bench;

internal sealed record MachineInfo(
    string Cpu,
    int LogicalCores,
    string Os,
    string Framework,
    string Architecture,
    string ProcessPriority,
    ulong FreeBytesAtStart,
    string DestinationVolume,
    bool SourceAndDestinationSameVolume);

internal sealed record CorpusInfo(
    string Name,
    string SourcePath,
    int FileCount,
    long Bytes,
    int DirectoryCount,
    int Repetitions);

internal sealed record StrategyInfo(string Name, CopyParameters Parameters);

internal sealed class RunRecord
{
    public required string Suite { get; init; }
    public required string Strategy { get; init; }
    public required int Repetition { get; init; }
    public required int Order { get; init; }
    public string Status { get; init; } = "ok";
    public double DiscoveryMs { get; init; }
    public double CopyMs { get; init; }
    public double FilesPerSecond { get; init; }
    public double MebibytesPerSecond { get; init; }
    public double ProcessCpuPercent { get; init; }
    public long PeakWorkingSetBytes { get; init; }
    public long Bytes { get; init; }
    public int FileCount { get; init; }
    public string Verification { get; init; } = "not verified";
    public long VerifiedFileCount { get; init; }
    public long VerifiedBytes { get; init; }
    public double VerificationMs { get; init; }
    public required CopyParameters Parameters { get; init; }
    public string? DestinationPath { get; init; }
    public bool DestinationKept { get; init; }
    public string? Note { get; init; }
}

internal sealed record SkippedStrategy(string Strategy, string Reason);

internal sealed record RankedStrategy(
    string Strategy,
    double MeanCopyMs,
    double MeanMebibytesPerSecond,
    double MeanDiscoveryMs,
    double MeanProcessCpuPercent,
    long PeakObservedWorkingSetBytes,
    int CompletedRepetitions);

internal sealed class SuiteWinner
{
    public required string Suite { get; init; }
    public required double SuiteMebibytes { get; init; }
    public required int FileCount { get; init; }
    public required IReadOnlyList<RankedStrategy> Ranking { get; init; }
}

internal sealed class BenchmarkResults
{
    public int SchemaVersion { get; init; } = 1;
    public required string GeneratedUtc { get; init; }
    public required string Profile { get; init; }
    public required int Repetitions { get; init; }
    public required int Seed { get; init; }
    public required string TempRoot { get; init; }
    public required string ResultsPath { get; init; }
    public required bool KeepRequested { get; init; }
    public required string CacheFlush { get; init; }
    public required double SettleSeconds { get; init; }
    public required IReadOnlyList<string> Caveats { get; init; }
    public required MachineInfo Machine { get; init; }
    public required IReadOnlyList<StrategyInfo> SelectedStrategies { get; init; }
    public required IReadOnlyList<CorpusInfo> Corpora { get; init; }
    public required IReadOnlyList<RunRecord> Runs { get; init; }
    public required IReadOnlyList<SkippedStrategy> Skipped { get; init; }
    public required IReadOnlyList<SuiteWinner> Winners { get; init; }
}

internal static class Report
{
    public const string WarmCacheCaveat =
        "All runs are warm-cache: the harness does not drop the Windows file cache. " +
        "Absolute throughput and run ordering can differ substantially from cold-cache conditions.";

    private const string Separator = "------------------------------------------------------------------------------------------------------------------------------------------";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static MachineInfo CaptureMachine(string sourcePath, string destinationPath)
    {
        string cpu = ReadCpuName();
        string priority = "unknown";
        try
        {
            using Process process = Process.GetCurrentProcess();
            priority = process.PriorityClass.ToString();
        }
        catch (Exception)
        {
            // Reporting must not fail the benchmark when priority cannot be read.
        }

        string volume = Native.GetVolumePath(destinationPath);
        return new MachineInfo(
            cpu,
            Environment.ProcessorCount,
            RuntimeInformation.OSDescription,
            RuntimeInformation.FrameworkDescription,
            RuntimeInformation.ProcessArchitecture.ToString(),
            priority,
            Native.GetAvailableFreeSpace(destinationPath),
            volume,
            Native.AreOnSameVolume(sourcePath, destinationPath));
    }

    private static string ReadCpuName()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? name = key?.GetValue("ProcessorNameString") as string;
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name.Trim();
            }
        }
        catch (Exception)
        {
            // Fall back to a generic description.
        }

        return "unknown";
    }

    public static void PrintHeader(
        MachineInfo machine,
        ProfileDefinition profile,
        IReadOnlyList<StrategyDefinition> strategies,
        string tempRoot,
        CliOptions options)
    {
        Console.WriteLine("FastExplorer copy benchmark");
        Console.WriteLine($"Profile: {profile.Name} ({profile.Repetitions} repetition(s), seed {CliOptions.Seed})");
        Console.WriteLine($"CPU: {machine.Cpu} ({machine.LogicalCores} logical cores)");
        Console.WriteLine($"OS: {machine.Os}");
        Console.WriteLine($"Runtime: {machine.Framework}, {machine.Architecture}");
        Console.WriteLine($"Process priority: {machine.ProcessPriority}");
        Console.WriteLine($"Free space at start: {FormatBytes((long)machine.FreeBytesAtStart)}");
        Console.WriteLine($"Volume: {machine.DestinationVolume}; source/destination same volume: " +
                          $"{(machine.SourceAndDestinationSameVolume ? "yes" : "no")}");
        Console.WriteLine($"Temp root: {tempRoot}");
        Console.WriteLine($"Strategies ({strategies.Count}): {string.Join(", ", strategies.Select(s => s.Name))}");
        Console.WriteLine($"Keep requested: {(options.Keep ? "yes" : "no")}");
        Console.WriteLine($"Cache flush: {(options.FlushCache ? "requested (see resolution below)" : "disabled")}");
        Console.WriteLine();
        Console.WriteLine($"WARNING: {WarmCacheCaveat}");
        Console.WriteLine("Process CPU% is normalized per logical core (100% = one full core; values can exceed 100%).");
        Console.WriteLine("Peak working set is sampled during each copy; verification and cleanup are excluded from copy time.");
        Console.WriteLine(Separator);
    }

    public static void PrintCorpus(IReadOnlyList<SuiteCorpus> suites)
    {
        Console.WriteLine("Corpus");
        foreach (SuiteCorpus suite in suites)
        {
            Console.WriteLine(
                $"  {suite.Name,-7} {suite.FileCount,9:N0} files  {suite.Mebibytes,9:F1} MiB  " +
                $"{suite.DirectoryCount,3} dirs  {suite.Root}");
        }

        Console.WriteLine(Separator);
    }

    public static void PrintTable(string suiteName, IReadOnlyList<SuiteCorpus> suites, IReadOnlyList<RunRecord> runs)
    {
        SuiteCorpus suite = suites.Single(s => s.Name == suiteName);
        Console.WriteLine();
        Console.WriteLine($"=== {suite.Name.ToUpperInvariant()}: {suite.FileCount:N0} files, {suite.Mebibytes:F1} MiB ===");
        Console.WriteLine(
            $"{"Ord",3} {"Rep",3} {"Strategy",-36} {"Disc ms",9} {"Copy ms",10} {"Files/s",11} " +
            $"{"MiB/s",9} {"CPU%",8} {"PeakWS MiB",11} Verify");
        Console.WriteLine(Separator);

        foreach (RunRecord run in runs.Where(r => r.Suite == suiteName).OrderBy(r => r.Order).ThenBy(r => r.Repetition))
        {
            string status = run.Status switch
            {
                "ok" => "OK",
                "skipped" => "SKIP",
                _ => "FAIL",
            };
            Console.WriteLine(
                $"{run.Order,3} {run.Repetition,3} {run.Strategy,-36} {run.DiscoveryMs,9:F1} {run.CopyMs,10:F1} " +
                $"{run.FilesPerSecond,11:N0} {run.MebibytesPerSecond,9:F1} {run.ProcessCpuPercent,8:F1} " +
                $"{run.PeakWorkingSetBytes / (1024d * 1024d),11:F1} {status}");

            if (run.Status != "ok" && !string.IsNullOrWhiteSpace(run.Note))
            {
                Console.WriteLine($"      note: {run.Note}");
            }
        }
    }

    public static void PrintSkips(IReadOnlyList<SkippedStrategy> skipped)
    {
        if (skipped.Count == 0)
        {
            return;
        }

        Console.WriteLine();
        Console.WriteLine("Skipped strategies:");
        foreach (SkippedStrategy skip in skipped)
        {
            Console.WriteLine($"  {skip.Strategy}: {skip.Reason}");
        }
    }

    public static void PrintWinners(IReadOnlyList<SuiteWinner> winners)
    {
        Console.WriteLine();
        Console.WriteLine("Winners (lowest mean copy wall time across successful repetitions)");
        Console.WriteLine($"{"Suite",-8} {"Winner",-36} {"Copy ms",10} {"MiB/s",9} {"Runner-up",-36}");
        Console.WriteLine(Separator);
        foreach (SuiteWinner winner in winners)
        {
            RankedStrategy? first = winner.Ranking.FirstOrDefault();
            RankedStrategy? second = winner.Ranking.Skip(1).FirstOrDefault();
            string winnerName = first?.Strategy ?? "(none)";
            string firstNumbers = first is null ? "-" : $"{first.MeanCopyMs,10:F1} {first.MeanMebibytesPerSecond,9:F1}";
            string runnerUp = second is null
                ? "-"
                : $"{second.Strategy} ({second.MeanCopyMs:F1} ms)";
            Console.WriteLine($"{winner.Suite,-8} {winnerName,-36} {firstNumbers} {runnerUp,-36}");
        }

        Console.WriteLine();
        Console.WriteLine(
            "Note: copy wall time includes destination directory creation and all file copies, but excludes " +
            "discovery, verification, and deletion. Rankings are one machine's cache-state-specific observations.");
    }

    public static IReadOnlyList<SuiteWinner> BuildWinners(
        IReadOnlyList<SuiteCorpus> suites,
        IReadOnlyList<RunRecord> runs)
    {
        var winners = new List<SuiteWinner>();
        foreach (SuiteCorpus suite in suites)
        {
            List<RankedStrategy> ranking = runs
                .Where(run => run.Suite == suite.Name && run.Status == "ok")
                .GroupBy(run => run.Strategy)
                .Select(group =>
                {
                    RunRecord[] completed = group.ToArray();
                    return new RankedStrategy(
                        group.Key,
                        completed.Average(run => run.CopyMs),
                        completed.Average(run => run.MebibytesPerSecond),
                        completed.Average(run => run.DiscoveryMs),
                        completed.Average(run => run.ProcessCpuPercent),
                        completed.Max(run => run.PeakWorkingSetBytes),
                        completed.Length);
                })
                .OrderBy(item => item.MeanCopyMs)
                .ThenBy(item => item.Strategy, StringComparer.Ordinal)
                .ToList();

            winners.Add(new SuiteWinner
            {
                Suite = suite.Name,
                SuiteMebibytes = suite.Mebibytes,
                FileCount = suite.FileCount,
                Ranking = ranking,
            });
        }

        return winners;
    }

    public static string WriteResults(BenchmarkResults results)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(results.ResultsPath)!);
        string temporaryPath = results.ResultsPath + ".tmp";
        string json = JsonSerializer.Serialize(results, JsonOptions);
        File.WriteAllText(temporaryPath, json);
        File.Move(temporaryPath, results.ResultsPath, overwrite: true);
        return results.ResultsPath;
    }

    public static string GetResultsPath()
    {
        string? projectDirectory = FindProjectDirectory();
        string resultsDirectory = projectDirectory is null
            ? Path.Combine(Directory.GetCurrentDirectory(), "bench", "FastExplorer.Bench", "results")
            : Path.Combine(projectDirectory, "results");
        return Path.Combine(resultsDirectory, "results.json");
    }

    private static string? FindProjectDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "FastExplorer.Bench.csproj")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        return null;
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{value:F2} {units[unit]}");
    }
}

using System.Buffers.Binary;

namespace FastExplorer.Bench;

internal sealed record ProfileDefinition(
    string Name,
    int Repetitions,
    int Small4KiBCount,
    int Small64KiBCount,
    int MixedFileCount,
    int MixedLargeFileCount)
{
    public static ProfileDefinition Parse(string profile) => profile.ToLowerInvariant() switch
    {
        "quick" => new ProfileDefinition("quick", 1, 12_000, 1_500, 4_000, 24),
        "full" => new ProfileDefinition("full", 2, 24_000, 3_000, 8_000, 48),
        _ => throw new CliException($"Unknown profile '{profile}'. Expected 'quick' or 'full'."),
    };

    public long EstimateSmallBytes => (Small4KiBCount * 4L + Small64KiBCount * 64L) * 1024;

    // The mixed manifest uses sizes from 4 through 96 KiB. Use the upper bound
    // for the preflight free-space check.
    public long EstimateMixedBytes => MixedFileCount * 96L * 1024 + MixedLargeFileCount * 8L * 1024 * 1024;

    public long EstimateLargeBytes => 4L * 256 * 1024 * 1024;

    public long EstimateCorpusBytes => EstimateSmallBytes + EstimateMixedBytes + EstimateLargeBytes;

    public long EstimateLargestSuiteBytes =>
        Math.Max(EstimateLargeBytes, Math.Max(EstimateSmallBytes, EstimateMixedBytes));
}

internal sealed record SuiteCorpus(
    string Name,
    string Root,
    int FileCount,
    long Bytes,
    int DirectoryCount)
{
    public double Mebibytes => Bytes / (1024d * 1024d);
}

internal sealed class CorpusSet
{
    private readonly Dictionary<string, SuiteCorpus> _suites;

    public CorpusSet(IEnumerable<SuiteCorpus> suites)
    {
        Suites = suites.ToArray();
        _suites = Suites.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<SuiteCorpus> Suites { get; }

    public long TotalBytes => Suites.Sum(s => s.Bytes);

    public int TotalFiles => Suites.Sum(s => s.FileCount);

    public SuiteCorpus this[string name] => _suites[name];
}

internal static class CorpusBuilder
{
    private const int BlockSize = 1024 * 1024;
    private static readonly byte[] RandomBlock = CreateRandomBlock();

    public static CorpusSet Generate(string root, ProfileDefinition profile)
    {
        string corpusRoot = Path.Combine(root, "corpus");
        Directory.CreateDirectory(corpusRoot);
        var suites = new List<SuiteCorpus>
        {
            CreateSmall(corpusRoot, profile),
            CreateMixed(corpusRoot, profile),
            CreateLarge(corpusRoot),
        };

        long totalBytes = suites.Sum(s => s.Bytes);
        if (totalBytes > 2_500_000_000)
        {
            throw new InvalidOperationException(
                $"Generated corpus is {totalBytes / 1_000_000d:F1} MB, above the 2.5 GB safety limit.");
        }

        return new CorpusSet(suites);
    }

    private static SuiteCorpus CreateSmall(string corpusRoot, ProfileDefinition profile)
    {
        string suiteRoot = Path.Combine(corpusRoot, "small");
        var directories = BuildSmallDirectories();
        CreateDirectories(suiteRoot, directories);

        int ordinal = 0;
        long bytes = 0;
        for (int i = 0; i < profile.Small4KiBCount; i++)
        {
            string relativeDirectory = directories[(i * 37 + 11) % directories.Count];
            string path = Path.Combine(suiteRoot, relativeDirectory, $"f{i:D5}_4k.bin");
            WriteFile(path, 4L * 1024, ordinal++);
            bytes += 4L * 1024;
        }

        for (int i = 0; i < profile.Small64KiBCount; i++)
        {
            string relativeDirectory = directories[(i * 17 + 7) % directories.Count];
            string path = Path.Combine(suiteRoot, relativeDirectory, $"g{i:D4}_64k.bin");
            WriteFile(path, 64L * 1024, ordinal++);
            bytes += 64L * 1024;
        }

        int fileCount = profile.Small4KiBCount + profile.Small64KiBCount;
        return new SuiteCorpus("small", suiteRoot, fileCount, bytes, directories.Count);
    }

    private static SuiteCorpus CreateMixed(string corpusRoot, ProfileDefinition profile)
    {
        string suiteRoot = Path.Combine(corpusRoot, "mixed");
        var directories = BuildMixedDirectories();
        CreateDirectories(suiteRoot, directories);

        var random = new SplitMix64(0x51ED5EED);
        int ordinal = 0;
        long bytes = 0;
        for (int i = 0; i < profile.MixedFileCount; i++)
        {
            string relativeDirectory = directories[random.NextInt(directories.Count)];
            long size = random.NextInt(4, 97) * 1024L;
            string path = Path.Combine(suiteRoot, relativeDirectory, $"m{i:D6}.bin");
            WriteFile(path, size, ordinal++);
            bytes += size;
        }

        for (int i = 0; i < profile.MixedLargeFileCount; i++)
        {
            string relativeDirectory = i % 2 == 0 ? Path.Combine("blobs", "a") : Path.Combine("blobs", "b");
            string path = Path.Combine(suiteRoot, relativeDirectory, $"mb{i:D3}.bin");
            long size = 8L * 1024 * 1024;
            WriteFile(path, size, ordinal++);
            bytes += size;
        }

        int directoryCount = directories.Count;
        int fileCount = profile.MixedFileCount + profile.MixedLargeFileCount;
        return new SuiteCorpus("mixed", suiteRoot, fileCount, bytes, directoryCount);
    }

    private static SuiteCorpus CreateLarge(string corpusRoot)
    {
        string suiteRoot = Path.Combine(corpusRoot, "large");
        var directories = new[] { "segment-a", "segment-b" };
        CreateDirectories(suiteRoot, directories);

        const int fileCount = 4;
        const long size = 256L * 1024 * 1024;
        for (int i = 0; i < fileCount; i++)
        {
            string directory = directories[i % directories.Length];
            string path = Path.Combine(suiteRoot, directory, $"large{i:D2}.bin");
            WriteFile(path, size, i);
        }

        return new SuiteCorpus("large", suiteRoot, fileCount, fileCount * size, directories.Length);
    }

    private static List<string> BuildSmallDirectories()
    {
        var directories = new List<string>();
        for (int i = 0; i < 40; i++)
        {
            directories.Add($"s{i:D2}");
        }

        for (int i = 0; i < 20; i++)
        {
            directories.Add(Path.Combine($"s{i:D2}", "nested", "deep"));
        }

        return directories;
    }

    private static List<string> BuildMixedDirectories()
    {
        var directories = new List<string>();
        for (int i = 0; i < 12; i++)
        {
            string baseDirectory = $"m{i:D2}";
            directories.Add(baseDirectory);
            for (int part = 0; part < 3; part++)
            {
                directories.Add(Path.Combine(baseDirectory, $"p{part}"));
            }

            directories.Add(Path.Combine(baseDirectory, $"p{i % 3}", "deep"));
        }

        directories.Add(Path.Combine("blobs", "a"));
        directories.Add(Path.Combine("blobs", "b"));
        return directories;
    }

    private static void CreateDirectories(string suiteRoot, IEnumerable<string> directories)
    {
        Directory.CreateDirectory(suiteRoot);
        foreach (string directory in directories)
        {
            Directory.CreateDirectory(Path.Combine(suiteRoot, directory));
        }
    }

    private static void WriteFile(string path, long size, int ordinal)
    {
        using var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: BlockSize,
            FileOptions.SequentialScan);

        long remaining = size;
        int offset = (int)(StableHash((ulong)ordinal + 1) & (BlockSize - 1));
        while (remaining > 0)
        {
            int count = (int)Math.Min(remaining, BlockSize - offset);
            stream.Write(RandomBlock, offset, count);
            remaining -= count;
            offset = (offset + count) & (BlockSize - 1);
        }
    }

    private static byte[] CreateRandomBlock()
    {
        var block = new byte[BlockSize];
        var random = new SplitMix64(0xC0FFEE1234ABCDEF);
        Span<byte> span = block;
        int index = 0;
        while (index <= block.Length - sizeof(ulong))
        {
            BinaryPrimitives.WriteUInt64LittleEndian(span[index..], random.NextUInt64());
            index += sizeof(ulong);
        }

        if (index < block.Length)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(span[^sizeof(ulong)..], random.NextUInt64());
        }

        return block;
    }

    private static ulong StableHash(ulong value)
    {
        value += 0x9E3779B97F4A7C15UL;
        value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL;
        value = (value ^ (value >> 27)) * 0x94D049BB133111EBUL;
        return value ^ (value >> 31);
    }
}

internal sealed class SplitMix64
{
    private ulong _state;

    public SplitMix64(ulong seed)
    {
        _state = seed;
    }

    public ulong NextUInt64()
    {
        _state += 0x9E3779B97F4A7C15UL;
        ulong value = _state;
        value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL;
        value = (value ^ (value >> 27)) * 0x94D049BB133111EBUL;
        return value ^ (value >> 31);
    }

    public int NextInt(int exclusiveMaximum) => (int)(NextUInt64() % (uint)exclusiveMaximum);

    public int NextInt(int inclusiveMinimum, int exclusiveMaximum) =>
        inclusiveMinimum + NextInt(exclusiveMaximum - inclusiveMinimum);
}

internal sealed record PlannedFile(string RelativePath, string SourcePath, long Length);

internal sealed class CorpusPlan
{
    public CorpusPlan(string sourceRoot, IReadOnlyList<PlannedFile> files, IReadOnlyList<string> directories)
    {
        SourceRoot = sourceRoot;
        Files = files;
        Directories = directories;
        TotalBytes = files.Sum(f => f.Length);
    }

    public string SourceRoot { get; }

    public IReadOnlyList<PlannedFile> Files { get; }

    public IReadOnlyList<string> Directories { get; }

    public long TotalBytes { get; }

    public int FileCount => Files.Count;
}

internal static class CorpusDiscovery
{
    public static CorpusPlan Discover(string sourceRoot)
    {
        string fullRoot = Path.GetFullPath(sourceRoot);
        var files = new List<PlannedFile>();
        var relativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string filePath in Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories))
        {
            string fullPath = Path.GetFullPath(filePath);
            string relativePath = Path.GetRelativePath(fullRoot, fullPath);
            if (!relativePaths.Add(relativePath))
            {
                throw new InvalidOperationException($"Duplicate relative path discovered: {relativePath}");
            }

            files.Add(new PlannedFile(relativePath, fullPath, new FileInfo(fullPath).Length));
        }

        files.Sort((left, right) => StringComparer.Ordinal.Compare(left.RelativePath, right.RelativePath));

        var directories = Directory
            .EnumerateDirectories(fullRoot, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(fullRoot, Path.GetFullPath(path)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        return new CorpusPlan(fullRoot, files, directories);
    }
}

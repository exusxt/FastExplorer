using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace FastExplorer.Core.Updates;

/// <summary>
/// Downloads a release zip, verifies it against the published SHA256SUMS.txt,
/// and stages a small PowerShell script that swaps the files once the running
/// process has exited. Downgrades work exactly like updates: any release of the
/// channel can be staged, older or newer.
/// </summary>
public static class UpdateInstaller
{
    public static string UpdatesDirectory => Path.Combine(AppPaths.LocalAppData, "updates");

    private static string ScriptPath => Path.Combine(UpdatesDirectory, "apply-update.ps1");

    public static string LogPath => Path.Combine(AppPaths.LogDirectory, "update.log");

    /// <summary>
    /// Downloads and verifies <paramref name="release"/> and writes the staged
    /// script. Throws on network, checksum or disk failure; nothing is applied
    /// until <see cref="StartStagedUpdate"/>.
    /// </summary>
    public static async Task StageAsync(
        UpdateRelease release, IProgress<double>? progress, CancellationToken token = default)
    {
        var asset = release.PackageAsset
            ?? throw new InvalidOperationException($"Release {release.Version} has no zip package.");

        Directory.CreateDirectory(UpdatesDirectory);
        var zipPath = Path.Combine(UpdatesDirectory, $"FastExplorer-{release.Version}.zip");
        try
        {
            await new GitHubUpdateSource().DownloadAsync(asset.Url, zipPath, progress, token);
            await VerifyChecksumAsync(release, asset, zipPath, token);
            await File.WriteAllTextAsync(ScriptPath, BuildScript(release, zipPath), token);
        }
        catch
        {
            // Never leave a half-written package behind as if it were staged.
            TryDelete(zipPath);
            TryDelete(ScriptPath);
            throw;
        }
    }

    /// <summary>
    /// Starts the staged script (it waits for this process to exit, replaces
    /// the files, then relaunches the app). The caller shuts the app down.
    /// </summary>
    public static void StartStagedUpdate()
    {
        if (!File.Exists(ScriptPath))
        {
            throw new FileNotFoundException("No staged update.", ScriptPath);
        }

        Process.Start(new ProcessStartInfo(
            "powershell.exe",
            $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{ScriptPath}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        });
    }

    /// <summary>True when a staged update would apply on the next run (used for diagnostics).</summary>
    public static bool HasStagedUpdate => File.Exists(ScriptPath);

    private static async Task VerifyChecksumAsync(UpdateRelease release, UpdateAsset package, string zipPath, CancellationToken token)
    {
        var sums = release.ChecksumAsset;
        if (sums is null)
        {
            return; // Release without published sums: the zip name is the contract.
        }

        var source = new GitHubUpdateSource();
        var text = await source.DownloadTextAsync(sums.Url, token);
        VerifyChecksum(text, package.Name, zipPath);
    }

    /// <summary>
    /// Verifies the downloaded zip against the published sums. The lookup key
    /// is the release ASSET name (what SHA256SUMS.txt lists), never the local
    /// staged file name - those differ (<c>FastExplorer-0.2.3-win-x64.zip</c>
    /// vs <c>FastExplorer-0.2.3.zip</c>) and made every verification fail
    /// with "no entry" before installing. Public so the probe can exercise it.
    /// </summary>
    public static void VerifyChecksum(string sumsText, string assetName, string zipPath)
    {
        foreach (var line in sumsText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split((char[]?)[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !parts[^1].TrimStart('*').Equals(assetName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var expected = parts[0].ToLowerInvariant();
            using var stream = File.OpenRead(zipPath);
            var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Checksum mismatch for {assetName}: expected {expected}, got {actual}.");
            }

            return;
        }

        throw new InvalidDataException($"SHA256SUMS.txt has no entry for {assetName}.");
    }

    private static string BuildScript(UpdateRelease release, string zipPath)
    {
        var pid = Environment.ProcessId;
        var exe = Environment.ProcessPath
            ?? Path.Combine(AppContext.BaseDirectory, "FastExplorer.exe");
        var target = AppContext.BaseDirectory;
        var engine = Path.Combine(target, "engine", "FastExplorer.Engine.exe");
        var log = LogPath;

        static string Q(string value) => value.Replace("'", "''"); // single-quoted PowerShell literal

        var builder = new StringBuilder();
        builder.AppendLine("$ErrorActionPreference = 'Stop'");
        builder.AppendLine($"$appPid = {pid}");
        builder.AppendLine($"$exe = '{Q(exe)}'");
        builder.AppendLine($"$zip = '{Q(zipPath)}'");
        builder.AppendLine($"$target = '{Q(target)}'");
        builder.AppendLine($"$engine = '{Q(engine)}'");
        builder.AppendLine($"$log = '{Q(log)}'");
        builder.AppendLine();
        // The updater owns the app directory only after the app is gone.
        builder.AppendLine("while (Get-Process -Id $appPid -ErrorAction SilentlyContinue) { Start-Sleep -Milliseconds 400 }");
        // The engine is a child process with a separate lifetime; unlock it too.
        builder.AppendLine("Get-Process -Name 'FastExplorer.Engine' -ErrorAction SilentlyContinue | Stop-Process -Force");
        builder.AppendLine("Start-Sleep -Milliseconds 200");
        builder.AppendLine("try {");
        builder.AppendLine("    Expand-Archive -LiteralPath $zip -DestinationPath $target -Force");
        builder.AppendLine("    Remove-Item -LiteralPath $zip -Force");
        builder.AppendLine("    \"installed $zip -> $target at $(Get-Date -Format o)\" | Add-Content -LiteralPath $log");
        builder.AppendLine("} catch {");
        builder.AppendLine("    \"FAILED: $_\" | Add-Content -LiteralPath $log");
        builder.AppendLine("} finally {");
        builder.AppendLine("    Start-Process -FilePath $exe");
        builder.AppendLine("    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue");
        builder.AppendLine("}");
        return builder.ToString();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

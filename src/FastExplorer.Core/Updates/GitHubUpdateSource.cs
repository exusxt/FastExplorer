using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastExplorer.Core.Updates;

/// <summary>
/// Read-only GitHub Releases client for the updater. Anonymous access is
/// enough (60 requests/hour per IP); the updater needs at most a few per
/// session, so no token is stored or required.
/// </summary>
public sealed class GitHubUpdateSource
{
    /// <summary>Repository releases are published to (owner/name).</summary>
    public const string Repository = "exusxt/FastExplorer";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        // No client-wide timeout: HttpClient.Timeout covers the WHOLE response
        // body, so the old 30 s budget killed every 66 MB zip download on a
        // typical connection. Each call sets its own budget below.
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FastExplorer-Updater");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    private static CancellationTokenSource Budget(CancellationToken token, int milliseconds)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        source.CancelAfter(milliseconds);
        return source;
    }

    /// <summary>
    /// All published releases, newest first as reported by the API. Throws
    /// <see cref="HttpRequestException"/> on network/API failure; the UI turns
    /// that into a status message instead of a crash.
    /// </summary>
    public async Task<IReadOnlyList<UpdateRelease>> GetReleasesAsync(CancellationToken token = default)
    {
        using var budget = Budget(token, 30_000);
        var url = $"https://api.github.com/repos/{Repository}/releases?per_page=50";
        using var response = await Http.GetAsync(url, budget.Token);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(budget.Token);
        var dto = await JsonSerializer.DeserializeAsync<List<ReleaseDto>>(stream, cancellationToken: budget.Token);
        if (dto is null)
        {
            return [];
        }

        var releases = new List<UpdateRelease>(dto.Count);
        foreach (var item in dto)
        {
            if (string.IsNullOrWhiteSpace(item.TagName))
            {
                continue;
            }

            var version = item.TagName.TrimStart('v', 'V');
            releases.Add(new UpdateRelease
            {
                Version = version, // the tag is authoritative, not the display name
                TagName = item.TagName,
                IsPrerelease = item.Prerelease,
                PublishedAt = item.PublishedAt,
                HtmlUrl = item.HtmlUrl,
                Assets = item.Assets?
                    .Where(a => !string.IsNullOrWhiteSpace(a?.BrowserDownloadUrl))
                    .Select(a => new UpdateAsset(a!.Name ?? string.Empty, a.BrowserDownloadUrl!, a.Size))
                    .ToList() ?? [],
            });
        }

        return releases;
    }

    /// <summary>Downloads a small text asset (SHA256SUMS.txt) into a string.</summary>
    public async Task<string> DownloadTextAsync(string url, CancellationToken token = default)
    {
        using var budget = Budget(token, 30_000);
        return await Http.GetStringAsync(url, budget.Token);
    }

    /// <summary>Downloads a release asset to a file with progress in percent (-1 = unknown length).</summary>
    public async Task DownloadAsync(string url, string destination, IProgress<double>? progress, CancellationToken token = default)
    {
        // A package is tens of megabytes: generous budget, still bounded so a
        // dead connection cannot hang the shelf forever.
        using var budget = Budget(token, 30 * 60_000);
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, budget.Token);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength ?? -1;
        await using var source = await response.Content.ReadAsStreamAsync(budget.Token);
        await using var target = File.Create(destination);

        var buffer = new byte[81920];
        long copied = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, budget.Token)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), token);
            copied += read;
            if (total > 0)
            {
                progress?.Report(copied * 100.0 / total);
            }
        }

        if (total <= 0)
        {
            progress?.Report(100);
        }
    }

    private sealed class ReleaseDto
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("prerelease")]
        public bool Prerelease { get; set; }

        [JsonPropertyName("published_at")]
        public DateTimeOffset? PublishedAt { get; set; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; set; }

        [JsonPropertyName("assets")]
        public List<AssetDto>? Assets { get; set; }
    }

    private sealed class AssetDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("browser_download_url")]
        public string? BrowserDownloadUrl { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }
    }
}

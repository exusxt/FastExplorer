namespace FastExplorer.Core.Updates;

/// <summary>
/// Channel logic for the updater: which release counts as "the newest one of
/// the chosen channel", and how that compares to what is running.
/// </summary>
public sealed class UpdateService
{
    private readonly GitHubUpdateSource _source = new();

    /// <summary>
    /// All releases of the channel, newest first. Stable excludes GitHub
    /// pre-releases; beta includes everything, so beta is never behind stable.
    /// </summary>
    public async Task<IReadOnlyList<UpdateRelease>> GetChannelReleasesAsync(
        UpdateChannel channel, CancellationToken token = default)
    {
        var all = await _source.GetReleasesAsync(token);
        var filtered = new List<UpdateRelease>();
        foreach (var release in all)
        {
            if (channel == UpdateChannel.Beta || !release.IsPrerelease)
            {
                filtered.Add(release);
            }
        }

        filtered.Sort(static (a, b) => b.SemVer.CompareTo(a.SemVer));
        return filtered;
    }

    /// <summary>The newest release of the channel, or null when none exists.</summary>
    public async Task<UpdateRelease?> GetLatestAsync(UpdateChannel channel, CancellationToken token = default)
    {
        var releases = await GetChannelReleasesAsync(channel, token);
        return releases.Count > 0 ? releases[0] : null;
    }

    /// <summary>True when the release is newer than what is installed (equal -> false, downgrade still allowed by explicit choice).</summary>
    public static bool IsNewerThanCurrent(UpdateRelease release)
    {
        var current = SemVer.TryParse(AppVersion.Current, out var mine) ? mine : default;
        return release.SemVer.CompareTo(current) > 0;
    }
}

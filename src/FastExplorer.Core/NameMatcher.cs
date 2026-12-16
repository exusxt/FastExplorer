using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace FastExplorer.Core;

/// <summary>
/// The one rule for "does this file name match the search box": a query
/// containing <c>*</c> or <c>?</c> is a wildcard pattern (<c>*.ps1</c>,
/// <c>report?.txt</c>), anything else is a plain case-insensitive substring.
/// The instant row filter and the recursive subfolder walk both use this, so
/// the two can never disagree about what matches.
/// </summary>
public static class NameMatcher
{
    // Patterns are compiled once per query and reused for every row; the cache
    // is bounded because the user can type an unbounded number of queries.
    private static readonly ConcurrentDictionary<string, Regex> Patterns =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool IsWildcard(string query) => query.Contains('*') || query.Contains('?');

    public static bool Matches(string name, string query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return true;
        }

        if (!IsWildcard(query))
        {
            return name.Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        return Pattern(query).IsMatch(name);
    }

    private static Regex Pattern(string query)
    {
        if (Patterns.Count > 64)
        {
            Patterns.Clear();
        }

        return Patterns.GetOrAdd(query, q =>
        {
            // "*.*" style globs: escape everything, then un-escape the two
            // wildcard characters. Anchored, so "*.ps1" means "ends with .ps1"
            // rather than "contains .ps1".
            var pattern = "^" + Regex.Escape(q)
                .Replace("\\*", ".*")
                .Replace("\\?", ".") + "$";
            return new Regex(
                pattern,
                RegexOptions.IgnoreCase
                    | RegexOptions.CultureInvariant
                    | RegexOptions.Singleline
                    | RegexOptions.Compiled);
        });
    }
}

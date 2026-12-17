using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using FastExplorer.Core;

namespace FastExplorer.App.ViewModels;

/// <summary>
/// A directory listing with the column sort state the list binds to.
/// <para>
/// Deliberately not <c>partial</c>: the CommunityToolkit source generator only
/// runs for <c>partial</c> types, so every member here is explicit and the public
/// surface cannot silently depend on generated code. A member that pairs with a
/// generated property (property callback, partial method) compiles to nothing
/// while the property is still called from code, so the stale value goes
/// unnoticed - exactly the bug that blanked the file list.
/// </para>
/// </summary>
public sealed class FileListViewModel : ObservableObject
{
    private readonly FileSystemService _fileSystem;
    private readonly Settings _settings;
    private string _sortColumn = "Name";
    private bool _sortDescending;
    private string _filter = string.Empty;
    private string _countText = string.Empty;
    private IReadOnlyList<FileEntry>? _searchResults;

    public FileListViewModel(FileSystemService fileSystem, Settings settings)
    {
        _fileSystem = fileSystem;
        _settings = settings;
    }

    /// <summary>Everything read from the folder, unsorted and unfiltered.</summary>
    public ObservableCollection<FileEntry> All { get; } = [];

    /// <summary>What the list shows: filtered by the search box, then sorted.</summary>
    public ObservableCollection<FileEntry> Visible { get; } = [];

    /// <summary>Column header the list is sorted by: Name, Size, Modified, Type.</summary>
    public string SortColumn
    {
        get => _sortColumn;
        set => SetProperty(ref _sortColumn, value);
    }

    public bool SortDescending
    {
        get => _sortDescending;
        set => SetProperty(ref _sortDescending, value);
    }

    /// <summary>Search text; matching rows only.</summary>
    public string Filter
    {
        get => _filter;
        set => SetProperty(ref _filter, value);
    }

    /// <summary>"3 folders, 3 files" for the status bar.</summary>
    public string CountText
    {
        get => _countText;
        private set => SetProperty(ref _countText, value);
    }

    public void Load(string path, string filter)
    {
        All.Clear();

        var entries = _fileSystem.List(path, _settings.ShowHidden);
        foreach (var entry in entries)
        {
            All.Add(entry);
        }

        // Refresh takes the filter, so a load can never sort with the previous
        // folder's search text.
        _filter = filter ?? string.Empty;
        OnPropertyChanged(nameof(Filter));
        Refresh();
    }

    public void SetFilter(string filter)
    {
        // The instant filter supersedes any recursive result set: typing
        // always means "filter the folder I am looking at".
        _filter = filter ?? string.Empty;
        _searchResults = null;
        OnPropertyChanged(nameof(Filter));
        Refresh();
    }

    /// <summary>
    /// Shows recursive subfolder hits instead of the folder rows. The rows are
    /// already matches, so <see cref="Refresh"/> must not filter them again.
    /// </summary>
    public void SetSearchResults(IReadOnlyList<FileEntry> results)
    {
        _searchResults = results;
        Refresh();
    }

    /// <summary>Drops the recursive result set; the folder rows stay as they are.</summary>
    public void ClearSearchResults()
    {
        if (_searchResults is null)
        {
            return;
        }

        _searchResults = null;
        Refresh();
    }

    public void ToggleSort(string column)
    {
        if (string.Equals(SortColumn, column, StringComparison.Ordinal))
        {
            SortDescending = !SortDescending;
        }
        else
        {
            SortColumn = column;
            SortDescending = false;
        }

        Refresh();
    }

    /// <summary>Re-applies the filter and the sort (after a rename or delete).</summary>
    public void Refresh()
    {
        IEnumerable<FileEntry> source = _searchResults is not null
            ? _searchResults
            : string.IsNullOrWhiteSpace(_filter)
                ? All.AsEnumerable()
                : All.Where(e => NameMatcher.Matches(e.Name, _filter));

        // Folders first, then the chosen column. That is the order Explorer and
        // the prototype both use.
        Comparison<FileEntry> byColumn = _sortColumn switch
        {
            "Size" => (a, b) => a.Size.CompareTo(b.Size),
            "Modified" => (a, b) => a.Modified.CompareTo(b.Modified),
            "Type" => (a, b) => string.Compare(a.Badge, b.Badge, StringComparison.OrdinalIgnoreCase),
            _ => (a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase),
        };

        Comparison<FileEntry> order = (a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory)
            {
                return a.IsDirectory ? -1 : 1;
            }

            // On This PC: drives before portable devices, like Explorer's
            // "Devices and drives" grouping.
            if (a.IsDrive != b.IsDrive)
            {
                return a.IsDrive ? -1 : 1;
            }

            var result = byColumn(a, b);
            return _sortDescending ? -result : result;
        };

        var sorted = source.ToList();
        sorted.Sort(order);

        Visible.Clear();
        foreach (var entry in sorted)
        {
            Visible.Add(entry);
        }

        if (Environment.GetEnvironmentVariable("FASTEXPLORER_TRACE") is not null)
        {
            Console.WriteLine($"fill {Visible.GetHashCode()} n={Visible.Count} again={Visible.Count}"
                + $" first={Visible.FirstOrDefault()?.Name} viaSelf={ReferenceEquals(Visible, Visible)}");
        }

        var folders = sorted.Count(e => e.IsDirectory);
        CountText = sorted.Count == 0
            ? "Empty folder"
            : $"{folders:N0} folder{(folders == 1 ? string.Empty : "s")}, {sorted.Count - folders:N0} file{(sorted.Count - folders == 1 ? string.Empty : "s")}";
    }
}

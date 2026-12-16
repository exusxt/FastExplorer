using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FastExplorer.Core;

namespace FastExplorer.App.ViewModels;

/// <summary>
/// One tab: its own folder, history, selection and view mode. Tabs are cheap;
/// only the active tab lists the disk.
/// </summary>
public sealed partial class TabSession : ObservableObject
{
    private readonly List<string> _history = [];
    private int _position = -1;

    public TabSession(string initialPath)
    {
        _history.Add(initialPath);
        _position = 0;
        _path = initialPath;
        Title = FileSystemService.Name(initialPath);
    }

    public ObservableCollection<FileEntry> Items { get; } = [];

    [ObservableProperty]
    private string _path;

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private string _searchText = string.Empty;

    /// <summary>Also walk subfolders for the current query (per-tab choice).</summary>
    [ObservableProperty]
    private bool _searchSubfolders;

    /// <summary>True while the list shows recursive hits instead of folder rows.</summary>
    [ObservableProperty]
    private bool _isSearchResults;

    /// <summary>Drives the banner that marks the rows as search results.</summary>
    public bool IsSearchVisible => SearchText.Length > 0;

    partial void OnSearchTextChanged(string value) => OnPropertyChanged(nameof(IsSearchVisible));

    [ObservableProperty]
    private string _viewMode = "details";

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private FileEntry? _selected;

    [ObservableProperty]
    private string _statusText = string.Empty;

    /// <summary>True for the tab the window currently shows.</summary>
    [ObservableProperty]
    private bool _isSelected;

    public IReadOnlyList<Breadcrumb> Breadcrumbs =>
        IsVirtual ? [new Breadcrumb("This PC", string.Empty)] : FileSystemService.Breadcrumbs(Path);

    /// <summary>"This PC": drives and known folders instead of a directory listing.</summary>
    public bool IsVirtual => string.IsNullOrEmpty(Path);

    public bool CanGoBack => _position > 0;

    public bool CanGoForward => _position >= 0 && _position < _history.Count - 1;

    public bool CanGoUp => !IsVirtual && FileSystemService.Parent(Path) is not null;

    [RelayCommand]
    private void Back()
    {
        if (!CanGoBack)
        {
            return;
        }

        _position--;
        NavigateTo(_history[_position], record: false);
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    [RelayCommand]
    private void Forward()
    {
        if (!CanGoForward)
        {
            return;
        }

        _position++;
        NavigateTo(_history[_position], record: false);
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    [RelayCommand]
    private void Up()
    {
        if (FileSystemService.Parent(Path) is { } parent)
        {
            Navigate(parent);
        }
    }

    public void Navigate(string path)
    {
        var target = path;
        if (string.Equals(target, Path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _history.RemoveRange(_position + 1, _history.Count - _position - 1);
        _history.Add(target);
        _position = _history.Count - 1;
        NavigateTo(target, record: false);
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    public void Reset(string path)
    {
        _history.Clear();
        _history.Add(path);
        _position = 0;
        NavigateTo(path, record: false);
    }

    private void NavigateTo(string path, bool record)
    {
        _ = record;
        Path = path;
        Title = string.IsNullOrEmpty(path) ? "This PC" : FileSystemService.Name(path);
        Selected = null;
        Error = null;
        OnPropertyChanged(nameof(Breadcrumbs));
        OnPropertyChanged(nameof(IsVirtual));
        OnPropertyChanged(nameof(CanGoUp));
    }
}

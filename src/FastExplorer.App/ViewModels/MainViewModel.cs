using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FastExplorer.App.Services;
using FastExplorer.Core;
using FastExplorer.Core.Engine;
using Wpf.Ui.Controls;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;

namespace FastExplorer.App.ViewModels;

/// <summary>Window state: tabs, navigation rail, the active listing and commands.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly FileSystemService _fileSystem = new();
    private readonly Settings _settings;
    private CancellationTokenSource? _listing;
    private CancellationTokenSource? _deepSearch;

    private readonly SynchronizationContext _ui;

    public MainViewModel(EngineHost engine, SynchronizationContext ui)
    {
        _ui = ui;
        _settings = Settings.Load();
        Transfers = new TransferViewModel(engine, ui);
        FileList = new FileListViewModel(_fileSystem, _settings);
        Updates = new UpdateViewModel(_settings);

        BuildRail();

        var first = ResolveStartupFolder();
        var firstTab = new TabSession(first) { ViewMode = _settings.ViewMode };
        Tabs.Add(firstTab);
        SelectedTab = firstTab;
        _ = OpenAsync(first);
    }

    public TransferViewModel Transfers { get; }

    public FileListViewModel FileList { get; }

    public ObservableCollection<TabSession> Tabs { get; } = [];

    public ObservableCollection<RailItem> KnownFolders { get; } = [];

    public ObservableCollection<RailItem> Drives { get; } = [];

    public ObservableCollection<RailItem> Pins { get; } = [];

    [ObservableProperty]
    private TabSession? _selectedTab;

    [ObservableProperty]
    private bool _isSearchOpen;

    [ObservableProperty]
    private string _statusText = "Ready";

    [ObservableProperty]
    private bool _isDarkTheme = true;

    public Settings Settings => _settings;

    public string WindowTitle => SelectedTab is { IsVirtual: false } tab ? $"{tab.Title} - FastExplorer" : "FastExplorer";

    // ---------------------------------------------------------------- tabs --

    public void NewTab()
    {
        var tab = new TabSession(SelectedTab?.Path is { Length: > 0 } path ? path : ResolveStartupFolder())
        {
            ViewMode = SelectedTab?.ViewMode ?? _settings.ViewMode,
        };
        Tabs.Add(tab);
        SelectTab(tab);
    }

    public void CloseTab(TabSession? tab)
    {
        tab ??= SelectedTab;
        if (tab is null)
        {
            return;
        }

        var index = Tabs.IndexOf(tab);
        if (Tabs.Count == 1)
        {
            // Reset first: OpenAsync reads SelectedTab.Path synchronously
            // through OpenCoreAsync, so resetting afterwards would list the
            // wrong folder (This PC's drives instead of the startup folder).
            var home = ResolveStartupFolder();
            SelectedTab = tab;
            tab.Reset(home);
            _ = OpenAsync(home);
            return;
        }

        Tabs.Remove(tab);
        if (ReferenceEquals(tab, SelectedTab))
        {
            SelectTab(Tabs[Math.Clamp(index - 1, 0, Tabs.Count - 1)]);
        }
    }

    public void CloseCurrentTab() => CloseTab(SelectedTab);

    public void SelectTab(TabSession tab)
    {
        SelectedTab = tab;
        _ = OpenAsync(tab.Path);
    }

    partial void OnSelectedTabChanged(TabSession? oldValue, TabSession? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }

        if (newValue is null)
        {
            return;
        }

        newValue.IsSelected = true;
        var value = newValue;

        // The row list is shared: switching tabs drops any walk still running
        // for the tab we are leaving.
        _deepSearch?.Cancel();
        if (oldValue is not null)
        {
            oldValue.IsSearchResults = false;
        }

        UpdateRailActive(value.Path);
        IsSearchOpen = value.SearchText.Length > 0;
        FileList.SetFilter(value.SearchText);
        OnPropertyChanged(nameof(WindowTitle));
    }

    // ---------------------------------------------------------- navigation --

    [RelayCommand]
    private void Open(RailItem? item)
    {
        if (item is null)
        {
            return;
        }

        Navigate(item.Path);
    }

    public void GoThisPc() => Navigate(string.Empty);

    [RelayCommand]
    private void GoUp()
    {
        if (SelectedTab is { IsVirtual: false } tab && FileSystemService.Parent(tab.Path) is { } parent)
        {
            Navigate(parent);
        }
    }

    // History moves the tab's Path only; the listing must follow, or the
    // breadcrumbs claim a folder the list does not show.
    [RelayCommand]
    private void Back()
    {
        if (SelectedTab is { CanGoBack: true } tab)
        {
            tab.BackCommand.Execute(null);
            _ = OpenAsync(tab.Path);
        }
    }

    [RelayCommand]
    private void Forward()
    {
        if (SelectedTab is { CanGoForward: true } tab)
        {
            tab.ForwardCommand.Execute(null);
            _ = OpenAsync(tab.Path);
        }
    }

    [RelayCommand]
    private void Refresh()
    {
        if (SelectedTab is { } tab)
        {
            _ = OpenAsync(tab.Path);
        }
    }

    [RelayCommand]
    private void CollapseRail() => IsRailCollapsed = !IsRailCollapsed;

    [ObservableProperty]
    private bool _isRailCollapsed;

    public void Navigate(string path)
    {
        if (SelectedTab is not { } tab)
        {
            return;
        }

        tab.Navigate(path);
        _ = OpenAsync(tab.Path);
    }

    public void NavigateToBreadcrumb(string path) => Navigate(path);

    /// <summary>Sentinel path of the "…" overflow crumb (opens the hidden segments menu).</summary>
    public const string CrumbOverflowPath = "\u2026";

    /// <summary>
    /// The crumbs actually rendered in the address bar: the full chain when
    /// it fits, otherwise first + "…" + the tail that fits (Explorer-style
    /// middle collapse - long paths stay readable instead of overflowing
    /// off-screen).
    /// </summary>
    public ObservableCollection<Breadcrumb> VisibleCrumbs { get; } = [];

    private readonly List<Breadcrumb> _hiddenCrumbs = [];

    /// <summary>The segments hidden behind the "…" crumb, in path order.</summary>
    public IReadOnlyList<Breadcrumb> HiddenCrumbs => _hiddenCrumbs;

    /// <summary>Recomputes <see cref="VisibleCrumbs"/> for the given bar width (view calls on resize/navigation).</summary>
    public void UpdateVisibleCrumbs(double availableWidth)
    {
        var all = SelectedTab?.Breadcrumbs;
        VisibleCrumbs.Clear();
        _hiddenCrumbs.Clear();
        if (all is null || all.Count == 0)
        {
            return;
        }

        // Not measured yet (layout pass pending): show everything.
        if (availableWidth < 80)
        {
            foreach (var crumb in all)
            {
                VisibleCrumbs.Add(crumb);
            }

            return;
        }

        const double perCharacter = 7.2; // 13 px regular text
        const double chrome = 28; // padding, separator, click target
        double Used(Breadcrumb crumb) => (crumb.Label?.Length ?? 0) * perCharacter + chrome;

        if (all.Sum(Used) <= availableWidth)
        {
            foreach (var crumb in all)
            {
                VisibleCrumbs.Add(crumb);
            }

            return;
        }

        // Explorer behaviour: keep the first crumb, collapse the middle, keep
        // as many tail crumbs as fit (the end of the path matters most).
        var tail = new List<Breadcrumb>();
        var used = Used(all[0]) + chrome; // first crumb + overflow slot
        for (var i = all.Count - 1; i >= 1; i--)
        {
            var width = Used(all[i]);
            if (tail.Count > 0 && used + width > availableWidth)
            {
                break;
            }

            tail.Add(all[i]);
            used += width;
        }

        tail.Reverse();
        var hiddenCount = all.Count - 1 - tail.Count;
        VisibleCrumbs.Add(all[0]);
        if (hiddenCount > 0)
        {
            for (var i = 1; i <= hiddenCount; i++)
            {
                _hiddenCrumbs.Add(all[i]);
            }

            VisibleCrumbs.Add(new Breadcrumb(CrumbOverflowPath, CrumbOverflowPath));
        }

        foreach (var crumb in tail)
        {
            VisibleCrumbs.Add(crumb);
        }
    }

    /// <summary>Address bar commit (Enter in the path box): navigates when the text is a real folder.</summary>
    public void NavigateToPathText(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            GoThisPc();
            return;
        }

        if (Directory.Exists(trimmed))
        {
            Navigate(trimmed);
            return;
        }

        StatusText = $"'{trimmed}' is not a valid folder";
    }

    /// <summary>Context menu: open the right-clicked folder in a new tab.</summary>
    [RelayCommand]
    private void OpenInTab(FileEntry? entry)
    {
        if (entry is not { IsDirectory: true })
        {
            return;
        }

        var session = new TabSession(entry.FullPath)
        {
            ViewMode = SelectedTab?.ViewMode ?? _settings.ViewMode,
        };
        Tabs.Add(session);
        SelectTab(session);
    }

    /// <summary>
    /// Reads the active folder on a background thread into the list.
    /// <para>
    /// One listing at a time: the window (and the UI probe) treat this as async,
    /// so a second call can arrive while the first awaits. Without the gate both
    /// would fill <see cref="FileList"/> — and the trailing <c>Visible.Clear()</c>
    /// of the loser would wipe the winner's rows.
    /// </para>
    /// </summary>
    public async Task OpenAsync(string path)
    {
        // Synchronous prefix: no await has run yet, so the gate is atomic with
        // respect to other callers on this thread.
        await _listingGate.WaitAsync();
        try
        {
            // Anything queued before or while this listing loads is superseded:
            // its tab is no longer the one on screen. Leaving queued work alive
            // is what blanked the list (a stale request clearing Visible after a
            // newer one had filled it).
            _listing?.Cancel();

            await OpenCoreAsync(path);
        }
        finally
        {
            _listingGate.Release();
        }
    }

    private readonly SemaphoreSlim _listingGate = new(1, 1);

    private async Task OpenCoreAsync(string path)
    {
        var tab = SelectedTab;
        if (tab is null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _listing = cts;

        // A navigation supersedes any pending subfolder walk.
        _deepSearch?.Cancel();
        tab.IsSearchResults = false;

        // `path` is authoritative: reading tab.Path here is what made a
        // caller that reorders (CloseTab) silently list the wrong folder.
        if (string.IsNullOrEmpty(path))
        {
            // This PC: show the drives instead of a blank page.
            FileList.All.Clear();
            foreach (var entry in _fileSystem.ListDrives())
            {
                FileList.All.Add(entry);
            }

            FileList.SetFilter(tab.SearchText);
            BuildRail();
            UpdateRailActive(tab.Path);
            tab.Error = null;
            StatusText = "This PC";
            tab.StatusText = StatusText;
            OnPropertyChanged(nameof(WindowTitle));
            return;
        }

        tab.IsLoading = true;
        try
        {
            var entries = await Task.Run(() => _fileSystem.List(path, _settings.ShowHidden), cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(tab, SelectedTab))
            {
                return;
            }

                // Rows change from the UI thread only: the list's collection view
            // rejects changes raised from a worker continuation.
            if (SynchronizationContext.Current != _ui)
            {
                var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _ui.Post(_ =>
                {
                    ApplyListing(entries, tab);
                    applied.SetResult();
                }, null);
                await applied.Task;
            }
            else
            {
                ApplyListing(entries, tab);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (DirectoryNotFoundException)
        {
            StatusText = "This folder is no longer available.";
            tab.Error = StatusText;
        }
        catch (UnauthorizedAccessException)
        {
            StatusText = "Access denied.";
            tab.Error = StatusText;
        }
        catch (IOException exception)
        {
            StatusText = exception.Message;
            tab.Error = StatusText;
        }
        finally
        {
            tab.IsLoading = false;
            tab.StatusText = StatusText;
            OnPropertyChanged(nameof(WindowTitle));
        }
    }

    private void ApplyListing(IReadOnlyList<FileEntry> entries, TabSession tab)
    {
        // SetFilter sorts All into Visible; Visible is cleared only there, so
        // there is exactly one place that replaces the rows.
        FileList.All.Clear();
        foreach (var entry in entries)
        {
            FileList.All.Add(entry);
        }

        FileList.SetFilter(tab.SearchText);
        StatusText = FileList.CountText;
        tab.Error = null;
        _settings.LastFolder = tab.Path;
        UpdateRailActive(tab.Path);
    }

    partial void OnIsSearchOpenChanged(bool value)
    {
        if (!value && SelectedTab is { } tab)
        {
            tab.SearchText = string.Empty;
            EndDeepSearch(tab);
            FileList.SetFilter(string.Empty);
        }
    }

    /// <summary>
    /// Typing filters the rows already on screen - fast, and wildcard-aware
    /// (<c>*.ps1</c>). With "Search subfolders" on, the same query also runs a
    /// cancellable recursive walk whose hits replace the rows; the banner
    /// makes it visible that these are search results, not the folder.
    /// </summary>
    public void OnSearchChanged(string text)
    {
        if (SelectedTab is not { } tab)
        {
            return;
        }

        tab.SearchText = text;
        FileList.SetFilter(text); // also drops any previous recursive results
        tab.IsSearchResults = false;
        StatusText = FileList.CountText;

        if (text.Length > 0 && tab.SearchSubfolders)
        {
            StartDeepSearch(text, tab);
        }
        else
        {
            _deepSearch?.Cancel();
        }
    }

    /// <summary>Search box's "Search subfolders" checkbox.</summary>
    public void OnSearchSubfoldersChanged(bool enabled)
    {
        if (SelectedTab is not { } tab)
        {
            return;
        }

        if (!enabled)
        {
            EndDeepSearch(tab);
            FileList.SetFilter(tab.SearchText);
            StatusText = FileList.CountText;
            return;
        }

        if (tab.SearchText.Length > 0)
        {
            StartDeepSearch(tab.SearchText, tab);
        }
    }

    /// <summary>Banner ✕: clear the query and any recursive results.</summary>
    [RelayCommand]
    private void ClearSearch()
    {
        if (SelectedTab is { } tab)
        {
            EndDeepSearch(tab);
            tab.SearchText = string.Empty;
        }

        IsSearchOpen = false;
        FileList.SetFilter(string.Empty);
        StatusText = FileList.CountText;
    }

    private void StartDeepSearch(string query, TabSession tab)
    {
        _deepSearch?.Cancel();
        _deepSearch?.Dispose();

        if (tab.IsVirtual)
        {
            return; // This PC has no folder tree to walk.
        }

        var cts = new CancellationTokenSource();
        _deepSearch = cts;
        StatusText = $"Searching subfolders for '{query}'...";
        _ = WalkAsync(query, tab, tab.Path, cts.Token);
    }

    private async Task WalkAsync(string query, TabSession tab, string root, CancellationToken token)
    {
        try
        {
            var results = await Task.Run(
                () => _fileSystem.Search(root, query, _settings.ShowHidden, token: token), token);

            _ui.Post(_ =>
            {
                // Drop stale walks: newer keystroke, another tab, navigation.
                if (token.IsCancellationRequested
                    || !ReferenceEquals(tab, SelectedTab)
                    || !string.Equals(tab.SearchText, query, StringComparison.Ordinal))
                {
                    return;
                }

                tab.IsSearchResults = true;
                FileList.SetSearchResults(results);
                StatusText = results.Count == 0
                    ? $"No matches for '{query}' in subfolders"
                    : $"{results.Count:N0} match{(results.Count == 1 ? string.Empty : "es")} for '{query}' in subfolders";
            }, null);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void EndDeepSearch(TabSession tab)
    {
        _deepSearch?.Cancel();
        _deepSearch = null;
        tab.IsSearchResults = false;
        FileList.ClearSearchResults();
    }

    // ------------------------------------------------------------ commands --

    [RelayCommand]
    private void NewFolder()
    {
        if (SelectedTab is not { IsVirtual: false } tab)
        {
            return;
        }

        try
        {
            var created = ShellNamespace.IsShellPath(tab.Path)
                ? ShellNamespace.NewFolder(tab.Path, NextShellFolderName(tab.Path))
                : FileOperations.CreateFolder(tab.Path);
            StatusText = $"Created {FileSystemService.Name(created)}";
            _ = OpenAsync(tab.Path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or COMException)
        {
            StatusText = exception.Message;
        }
    }

    /// <summary>"New folder", "New folder (2)", ... against the shell's children.</summary>
    private static string NextShellFolderName(string parent)
    {
        var names = new HashSet<string>(ShellNamespace.Names(parent), StringComparer.OrdinalIgnoreCase);
        var name = "New folder";
        for (var index = 2; names.Contains(name); index++)
        {
            name = $"New folder ({index})";
        }

        return name;
    }

    [RelayCommand]
    private void OpenItem(FileEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        if (entry.IsDirectory)
        {
            Navigate(entry.FullPath);
            return;
        }

        if (entry.IsShell)
        {
            // MTP files have no real path: download to a temp cache, open the
            // cached copy (the same thing Explorer does behind the scenes).
            try
            {
                var cacheDirectory = Path.Combine(Path.GetTempPath(), "FastExplorer");
                Directory.CreateDirectory(cacheDirectory);
                var cached = Path.Combine(cacheDirectory, entry.Name);
                if (!File.Exists(cached) || (entry.Size > 0 && new FileInfo(cached).Length != entry.Size))
                {
                    ShellTransfer.CopyToDirectory([entry.FullPath], cacheDirectory);
                }

                Shell.OpenWithShell(cached);
                StatusText = $"Opened {entry.Name}";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or COMException)
            {
                StatusText = exception.Message;
            }

            return;
        }

        try
        {
            Shell.OpenWithShell(entry.FullPath);
            StatusText = $"Opened {entry.Name}";
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            StatusText = exception.Message;
        }
    }

    /// <summary>
    /// Takes an <c>object</c> on purpose: the inspector binds a single
    /// <see cref="FileEntry"/>, the context menu a selection, and the status path null.
    /// A strongly typed <c>IEnumerable<FileEntry></c> parameter made
    /// RelayCommand throw from CanExecute the moment a file was selected,
    /// which crashed the app (the parameter type must accept what callers pass).
    /// </summary>
    [RelayCommand]
    private void CopyPath(object? selection)
    {
        var paths = selection switch
        {
            FileEntry entry => new[] { entry.FullPath },
            IEnumerable<FileEntry> entries => entries.Select(e => e.FullPath).ToArray(),
            _ => Array.Empty<string>(),
        };
        if (paths.Length == 0 && SelectedTab is { } tab && !tab.IsVirtual)
        {
            paths = [tab.Path];
        }

        FileOperations.CopyText(paths);
        StatusText = paths.Length switch
        {
            0 => "Nothing to copy",
            1 => "Path copied",
            _ => $"{paths.Length} paths copied",
        };
    }

    // Async on purpose: ShowAsync().GetAwaiter().GetResult() on the UI thread
    // blocks the dispatcher the dialog needs to finish.
    [RelayCommand]
    private async Task RenameAsync(FileEntry? entry)
    {
        entry ??= SelectedTab?.Selected;
        if (entry is null)
        {
            return;
        }

        var box = new Wpf.Ui.Controls.TextBox { Text = entry.Name, PlaceholderText = "New name" };
        var dialog = new Wpf.Ui.Controls.ContentDialog
        {
            Title = "Rename",
            PrimaryButtonText = "Rename",
            CloseButtonText = "Cancel",
            Content = box,
            DialogHostEx = DialogHost,
        };

        if (await dialog.ShowAsync() == Wpf.Ui.Controls.ContentDialogResult.Primary)
        {
            try
            {
                var target = entry.IsShell
                    ? ShellNamespace.Rename(entry.FullPath, box.Text.Trim())
                    : FileOperations.Rename(entry.FullPath, box.Text.Trim());
                StatusText = $"Renamed to {Path.GetFileName(target)}";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or COMException)
            {
                StatusText = exception.Message;
            }

            Refresh();
        }
    }

    [RelayCommand]
    private void DeleteSelection(IEnumerable<FileEntry>? selection)
    {
        var entries = (selection ?? []).ToArray();
        if (entries.Length == 0)
        {
            return;
        }

        if (_settings.ConfirmDelete)
        {
            var shellDelete = entries.Any(e => e.IsShell);
            var message = entries.Length == 1
                ? shellDelete
                    ? $"Delete '{entries[0].Name}'?"
                    : $"Move '{entries[0].Name}' to the recycle bin?"
                : shellDelete
                    ? $"Delete these {entries.Length} items?"
                    : $"Move these {entries.Length} items to the recycle bin?";
            // System.Windows types on purpose: Wpf.Ui.Controls has its own MessageBox.
            var answer = System.Windows.MessageBox.Show(message, "FastExplorer",
                System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Question);
            if (answer != System.Windows.MessageBoxResult.OK)
            {
                return;
            }
        }

        if (entries.Any(e => e.IsShell))
        {
            // Shell items (MTP): neither the recycle-bin API nor the engine
            // takes namespace paths - IFileOperation deletes on the device,
            // after the confirmation above.
            var job = Transfers.EnqueueShell(
                "delete",
                entries.Select(e => e.FullPath).ToArray(),
                string.Empty,
                overwrite: true);
            RefreshWhenDone(job);
            StatusText = entries.Length == 1
                ? $"Deleting '{entries[0].Name}'"
                : $"Deleting {entries.Length} items";
            return;
        }

        try
        {
            FileOperations.DeleteToRecycleBin(entries.Select(e => e.FullPath));
            StatusText = entries.Length == 1 ? $"Moved '{entries[0].Name}' to the recycle bin" : "Selection deleted";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusText = exception.Message;
        }

        Refresh();
    }

    [RelayCommand]
    private void ToggleView()
    {
        if (SelectedTab is not { } tab)
        {
            return;
        }

        tab.ViewMode = tab.ViewMode == "details" ? "grid" : "details";
        _settings.ViewMode = tab.ViewMode;
    }

    [RelayCommand]
    private async Task CopySelection(IEnumerable<FileEntry>? selection)
    {
        await CopyTo(selection, prompt: true);
    }

    /// <summary>Plain Explorer-style copy: files land on the clipboard as CF_HDROP.</summary>
    [RelayCommand]
    private void Copy(IEnumerable<FileEntry>? selection)
    {
        var list = new List<FileEntry>();
        if (selection is not null)
        {
            list.AddRange(selection);
        }
        else if (SelectedTab?.Selected is { } current)
        {
            list.Add(current);
        }

        if (list.Count == 0)
        {
            return;
        }

        try
        {
            FileOperations.CopyFiles(list.Select(e => e.FullPath));
            StatusText = list.Count == 1 ? $"Copied {list[0].Name}" : $"Copied {list.Count} items";
        }
        catch (COMException)
        {
            StatusText = "The clipboard is in use by another program.";
        }
    }

    /// <summary>One answer from the conflict dialog.</summary>
    private enum OverwriteChoice
    {
        Replace,
        Skip,
        Cancel,
    }

    /// <summary>
    /// The conflict gate every UI-initiated copy and move goes through: with
    /// overwrite off (the default), existing destination items are asked about
    /// instead of silently skipped or replaced. One conflict asks about that
    /// item; several propose replacing all of them at once.
    /// </summary>
    private async Task<TransferJob?> EnqueueCheckedAsync(
        string operation,
        IReadOnlyList<string> sources,
        string destination)
    {
        var overwrite = _settings.OverwriteExisting;
        if (!overwrite)
        {
            var conflicts = CountConflicts(sources, destination);
            if (conflicts > 0)
            {
                var choice = await AskOverwriteAsync(conflicts, destination);
                if (choice == OverwriteChoice.Cancel)
                {
                    StatusText = "Transfer cancelled";
                    return null;
                }

                overwrite = choice == OverwriteChoice.Replace;
            }
        }

        // A shell path on either end (MTP device, CLSID folder) never reaches
        // the engine - it only speaks filesystem paths.
        if (ShellNamespace.IsShellPath(destination) || sources.Any(ShellNamespace.IsShellPath))
        {
            var job = Transfers.EnqueueShell(operation, sources, destination, overwrite);
            RefreshWhenDone(job);
            return job;
        }

        return Transfers.Enqueue(operation, sources, destination, _settings, overwrite);
    }

    /// <summary>
    /// Re-lists the current folder once a shell transfer finishes. Uploads to
    /// a phone and shell deletes change rows the filesystem never reports, so
    /// the list has to follow the job, not the enqueue.
    /// </summary>
    private void RefreshWhenDone(TransferJob? job)
    {
        if (job is null)
        {
            return;
        }

        void Handler(object? sender, PropertyChangedEventArgs e)
        {
            if (!string.Equals(e.PropertyName, nameof(TransferJob.IsActive), StringComparison.Ordinal) || job.IsActive)
            {
                return;
            }

            job.PropertyChanged -= Handler;
            if (SelectedTab is { } tab)
            {
                _ = OpenAsync(tab.Path);
            }
        }

        job.PropertyChanged += Handler;
    }

    /// <summary>How many sources already exist in the destination (one directory scan).</summary>
    private static int CountConflicts(IReadOnlyList<string> sources, string destination)
    {
        try
        {
            var existing = new HashSet<string>(
                ShellNamespace.IsShellPath(destination)
                    ? ShellNamespace.Names(destination)
                    : Directory.EnumerateFileSystemEntries(destination).Select(entry => Path.GetFileName(entry) ?? entry),
                StringComparer.OrdinalIgnoreCase);

            var conflicts = 0;
            foreach (var source in sources)
            {
                if (existing.Contains(Path.GetFileName(source)))
                {
                    conflicts++;
                }
            }

            return conflicts;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An unreadable destination fails in the engine with a real error.
            return 0;
        }
    }

    /// <summary>The overwrite question: Replace / Skip / Cancel, with "all" variants past one conflict.</summary>
    private async Task<OverwriteChoice> AskOverwriteAsync(int conflicts, string destination)
    {
        var many = conflicts > 1;
        // A shell destination is a GUID chain; the dialog shows its title.
        var destLabel = ShellNamespace.IsShellPath(destination)
            ? ShellNamespace.Title(destination) ?? destination
            : destination;
        var dialog = new Wpf.Ui.Controls.ContentDialog
        {
            Title = many ? $"{conflicts:N0} items already exist" : "Item already exists",
            Content = new System.Windows.Controls.TextBlock
            {
                Text = many
                    ? $"{conflicts:N0} items with the same name already exist in {destLabel}.{Environment.NewLine}Replace all of them?"
                    : $"An item with the same name already exists in {destLabel}.{Environment.NewLine}Replace it?",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 480,
            },
            PrimaryButtonText = many ? "Replace all" : "Replace",
            SecondaryButtonText = many ? "Skip all" : "Skip",
            CloseButtonText = "Cancel",
            DialogHostEx = DialogHost,
        };

        var result = await dialog.ShowAsync();
        return result switch
        {
            Wpf.Ui.Controls.ContentDialogResult.Primary => OverwriteChoice.Replace,
            Wpf.Ui.Controls.ContentDialogResult.Secondary => OverwriteChoice.Skip,
            _ => OverwriteChoice.Cancel,
        };
    }

    /// <summary>
    /// Paste copies into <c>target</c> (a folder path from the context menu) or,
    /// when null, into the current folder. Sources come from the system clipboard
    /// first, so files copied in Explorer paste here too; the session's last copy
    /// is the fallback when the clipboard holds no files. Existing items in the
    /// destination go through <see cref="EnqueueCheckedAsync"/>.
    /// </summary>
    [RelayCommand]
    private async Task Paste(object? target)
    {
        var destination = target as string;
        if (string.IsNullOrEmpty(destination))
        {
            destination = SelectedTab is { IsVirtual: false } tab ? tab.Path : null;
        }

        if (string.IsNullOrEmpty(destination))
        {
            StatusText = "This PC has no folder to paste into";
            return;
        }

        var sources = FileOperations.GetClipboardFiles();
        if (sources is null || sources.Length == 0)
        {
            if (Transfers.LastCopy is not { } last)
            {
                StatusText = "Nothing copied yet to paste here";
                return;
            }

            sources = last.Sources;
        }

        var job = await EnqueueCheckedAsync("copy", sources, destination);
        if (job is not null)
        {
            // A cancelled conflict keeps the dialog's own status line.
            StatusText = $"{ShellVerbs.Describe("copy", destination)}: {job.Title}";
        }
    }

    [RelayCommand]
    private async Task CopyHere(IEnumerable<FileEntry>? selection) => await CopyTo(selection, prompt: true);

    [RelayCommand]
    private async Task MoveHere(IEnumerable<FileEntry>? selection) => await MoveTo(selection, prompt: true);

    public async Task CopyTo(IEnumerable<FileEntry>? selection, bool prompt)
    {
        var sources = (selection ?? []).Select(e => e.FullPath).ToArray();
        if (sources.Length == 0)
        {
            return;
        }

        var destination = prompt ? PickFolder("Copy to folder") : Transfers.LastCopy?.Destination;
        if (string.IsNullOrEmpty(destination))
        {
            return;
        }

        var job = await EnqueueCheckedAsync("copy", sources, destination);
        if (job is not null)
        {
            StatusText = $"Copying {job.Title} to {destination}";
        }
    }

    public async Task MoveTo(IEnumerable<FileEntry>? selection, bool prompt)
    {
        var sources = (selection ?? []).Select(e => e.FullPath).ToArray();
        if (sources.Length == 0)
        {
            return;
        }

        var destination = prompt ? PickFolder("Move to folder") : Transfers.LastCopy?.Destination;
        if (string.IsNullOrEmpty(destination))
        {
            return;
        }

        var job = await EnqueueCheckedAsync("move", sources, destination);
        if (job is not null)
        {
            StatusText = $"Moving {job.Title} to {destination}";
        }
    }

    [RelayCommand]
    private void ShowTransfers() => Transfers.IsShelfOpen = !Transfers.IsShelfOpen;

    /// <summary>The settings dialog: every persisted toggle, in one place.</summary>
    [RelayCommand]
    private async Task ShowSettingsAsync()
    {
        // RelayCommand discards the faulted task, so an exception here would be
        // invisible (a gear click that silently does nothing). Surface it.
        try
        {
            await ShowSettingsCoreAsync();
        }
        catch (Exception exception)
        {
            StatusText = $"Settings error: {exception.Message}";
            try
            {
                File.AppendAllText(
                    Path.Combine(Path.GetTempPath(), "FastExplorer.settings-error.log"),
                    exception + Environment.NewLine);
            }
            catch (IOException)
            {
            }
        }
    }

    private async Task ShowSettingsCoreAsync()
    {
        // Grouped cards with switches (Views/SettingsView.xaml), matching the
        // rest of the app instead of a flat checkbox stack.
        var view = new Views.SettingsView { DataContext = _settings, Updates = Updates };

        var dialog = new Wpf.Ui.Controls.ContentDialog
        {
            Title = "Settings",
            PrimaryButtonText = "Save",
            CloseButtonText = "Close",
            Content = new System.Windows.Controls.ScrollViewer
            {
                Content = view,
                MaxHeight = 460,
                VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            },
            DialogHostEx = DialogHost,
        };

        var result = await dialog.ShowAsync();
        if (result == Wpf.Ui.Controls.ContentDialogResult.Primary)
        {
            SaveSettings();
            StatusText = "Settings saved";
        }
    }

    [RelayCommand]
    private void ToggleTheme() => IsDarkTheme = !IsDarkTheme;

    partial void OnIsDarkThemeChanged(bool value)
    {
        FastExplorer.App.App.ApplyPalette(value);
        Wpf.Ui.Appearance.ApplicationThemeManager.Apply(
            value ? Wpf.Ui.Appearance.ApplicationTheme.Dark : Wpf.Ui.Appearance.ApplicationTheme.Light);
        PaletteChanged?.Invoke(this, value);
    }

    /// <summary>Raised after the palette switched; the window re-applies Mica.</summary>
    public event EventHandler<bool>? PaletteChanged;

    [RelayCommand]
    private void SaveSettings()
    {
        _settings.WindowWidth = Application.Current.MainWindow?.Width ?? _settings.WindowWidth;
        _settings.WindowHeight = Application.Current.MainWindow?.Height ?? _settings.WindowHeight;
        _settings.ViewMode = SelectedTab?.ViewMode ?? _settings.ViewMode;
        _settings.Save();
        StatusText = "Settings saved";
    }

    // ---------------------------------------------------------------- rail --

    /// <summary>
    /// Highlights the rail entry of the folder on screen. Called on tab switch
    /// and after every listing: navigating inside one tab changes the path
    /// without changing SelectedTab, so the highlight must not depend on the
    /// tab-switch event alone.
    /// </summary>
    private void UpdateRailActive(string? path)
    {
        var normalized = path?.TrimEnd('\\');
        var hasPath = normalized is { Length: > 0 };
        foreach (var railItem in KnownFolders.Concat(Drives).Concat(Pins))
        {
            railItem.IsActive = hasPath
                                && string.Equals(railItem.Path.TrimEnd('\\'), normalized,
                                    StringComparison.OrdinalIgnoreCase);
        }
    }

    public void BuildRail()
    {
        KnownFolders.Clear();
        foreach (var (label, folder, icon) in new (string, string, SymbolRegular)[]
                 {
                     ("Home", "Home", SymbolRegular.Home20),
                     ("Desktop", "Desktop", SymbolRegular.Desktop20),
                     ("Documents", "Documents", SymbolRegular.Document20),
                     ("Downloads", "Downloads", SymbolRegular.ArrowDownload20),
                     ("Pictures", "Pictures", SymbolRegular.Image20),
                     ("Music", "Music", SymbolRegular.MusicNote220),
                     ("Videos", "Videos", SymbolRegular.Video20),
                 })
        {
            KnownFolders.Add(new RailItem(label, FileSystemService.KnownFolder(folder), icon));
        }

        Drives.Clear();
        foreach (var drive in _fileSystem.GetDrives())
        {
            Drives.Add(new RailItem(drive.DisplayName, drive.Root, SymbolRegular.HardDrive20, drive.FreeText)
            {
                UsedFraction = drive.UsedFraction,
            });
        }

        Pins.Clear();
        foreach (var pin in _settings.PinnedFolders)
        {
            if (Directory.Exists(pin))
            {
                Pins.Add(new RailItem(FileSystemService.Name(pin), pin, SymbolRegular.Pin20));
            }
        }
    }

    private string ResolveStartupFolder()
    {
        if (_settings.LastFolder is { Length: > 0 } last && Directory.Exists(last))
        {
            return last;
        }

        return FileSystemService.KnownFolder("Home");
    }

    private static string? PickFolder(string title)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = title, Multiselect = false };
        return dialog.ShowDialog() == true && dialog.FolderName.Length > 0 ? dialog.FolderName : null;
    }

    /// <summary>
    /// Runs the host verbs Explorer passes when FastExplorer is launched from the
    /// shell. Explorer gives one path and one verb per process, so a multi
    /// selection arrives as one launch per item; the first verb that targets a
    /// running window pulls the rest along:
    /// <code>
    /// FastExplorer.exe "C:\folder"                    open (default)
    /// FastExplorer.exe --copy-to  C:\dest x a b       copy x a b into dest
    /// FastExplorer.exe --move-to  C:\dest x            move x into dest
    /// FastExplorer.exe --copy-here C:\dest             paste what the engine copied last
    /// FastExplorer.exe --move-here C:\dest
    /// </code>
    /// The verbs land in <see cref="QueuedStartupActions"/>; a single instance
    /// forwards them there, so the window that is already open takes them.
    /// </summary>
    public void ApplyStartupArguments(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0)
        {
            return;
        }

        if (!arguments[0].StartsWith("--", StringComparison.Ordinal))
        {
            foreach (var candidate in arguments)
            {
                if (Directory.Exists(candidate))
                {
                    Navigate(candidate);
                    break;
                }
            }

            return;
        }

        if (!ShellVerbs.TryParse(arguments.ToArray(), out var invocation))
        {
            StatusText = $"Unknown command {arguments[0]}";
            return;
        }

        if (invocation.Verb.EndsWith("-here", StringComparison.Ordinal))
        {
            _ = PasteHere(invocation);
        }
        else
        {
            _ = TransferNow(invocation);
        }
    }

    /// <summary>"Copy to folder" from the shell: runs at once, sheet row included.</summary>
    private async Task TransferNow(ShellVerbs.Invocation invocation)
    {
        // Explorer starts us somewhere unrelated; show the target folder instead.
        if (SelectedTab is not { IsVirtual: false } tab || !PathsEqual(tab.Path, invocation.Destination))
        {
            Navigate(invocation.Destination);
        }

        var job = await EnqueueCheckedAsync(invocation.Operation, invocation.Sources, invocation.Destination);
        if (job is not null)
        {
            StatusText = $"{ShellVerbs.Describe(invocation.Operation, invocation.Destination)}: {job.Title}";
        }
    }

    /// <summary>
    /// "Paste here" from the shell: the engine remembers the last copy, and the
    /// window is asked first because its list may be newer.
    /// </summary>
    private async Task PasteHere(ShellVerbs.Invocation invocation)
    {
        if (Transfers.LastCopy is not { } last)
        {
            Navigate(invocation.Destination);
            StatusText = "Nothing copied yet to paste here";
            return;
        }

        Navigate(invocation.Destination);
        var job = await EnqueueCheckedAsync(invocation.Operation, last.Sources, invocation.Destination);
        if (job is not null)
        {
            StatusText = $"{ShellVerbs.Describe(invocation.Operation, invocation.Destination)}: {job.Title}";
        }
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(left),
            Path.TrimEndingDirectorySeparator(right),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>Set by the window so dialogs can attach to the visual tree.</summary>
    public Wpf.Ui.Controls.ContentDialogHost? DialogHost { get; set; }

    /// <summary>Updater (Settings → UPDATES): channels, check, install, downgrade.</summary>
    public UpdateViewModel Updates { get; }

    // -------------------------------------------------- drive detection --

    private const int WmDeviceChange = 0x0219;

    private HwndSource? _deviceSource;
    private DispatcherTimer? _drivePoll;
    private DispatcherTimer? _driveDebounce;
    private bool _driveCheckRunning;
    private int _driveSignature;

    /// <summary>
    /// Keeps This PC live: <c>WM_DEVICECHANGE</c> reacts to USB and volume
    /// arrival/removal the moment it happens, and a cheap 2 s poll covers what
    /// no window message reports - a mapped network drive that went dead only
    /// changes readiness. The poll compares a signature (names, types, ready)
    /// and re-lists only on a real change.
    /// </summary>
    public void AttachDeviceNotifications(IntPtr hwnd)
    {
        if (_deviceSource is not null)
        {
            return;
        }

        _deviceSource = HwndSource.FromHwnd(hwnd);
        _deviceSource?.AddHook(DeviceHook);

        _driveDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _driveDebounce.Tick += (_, _) =>
        {
            _driveDebounce.Stop();
            RefreshThisPc();
        };

        _driveSignature = ComputeDriveSignature();
        _drivePoll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _drivePoll.Tick += async (_, _) => await PollDrivesAsync();
        _drivePoll.Start();
    }

    private IntPtr DeviceHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmDeviceChange)
        {
            ScheduleDriveRefresh();
        }

        return IntPtr.Zero;
    }

    /// <summary>Coalesces the message burst a device insertion produces into one re-list.</summary>
    private void ScheduleDriveRefresh()
    {
        if (_driveDebounce is { } debounce)
        {
            debounce.Stop();
            debounce.Start();
        }
    }

    private async Task PollDrivesAsync()
    {
        if (_driveCheckRunning)
        {
            return;
        }

        _driveCheckRunning = true;
        try
        {
            var signature = await Task.Run(ComputeDriveSignature);
            if (signature != _driveSignature)
            {
                _driveSignature = signature;
                ScheduleDriveRefresh();
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            // A drive vanished mid-check; the next tick sees the new state.
        }
        finally
        {
            _driveCheckRunning = false;
        }
    }

    /// <summary>
    /// Re-checks the drive signature whenever the window regains focus: even
    /// if a device message or poll tick was missed (remote session, sleep
    /// resume), the view catches up the moment the user comes back.
    /// </summary>
    public void NotifyAppActivated()
    {
        if (_drivePoll is not null)
        {
            _ = PollDrivesAsync();
        }
    }

    /// <summary>Drive names/types/readiness plus the shell's device list - no labels, no sizes.</summary>
    private static int ComputeDriveSignature()
    {
        var hash = 17;
        foreach (var drive in DriveInfo.GetDrives())
        {
            hash = (hash * 31) + StringComparer.OrdinalIgnoreCase.GetHashCode(drive.Name);
            hash = (hash * 31) + (int)drive.DriveType;
            hash = (hash * 31) + (IsReadyBounded(drive) ? 1 : 0);
        }

        foreach (var device in ShellNamespace.ListDevices())
        {
            hash = (hash * 31) + StringComparer.OrdinalIgnoreCase.GetHashCode(device.Path);
        }

        return hash;
    }

    private static bool IsReadyBounded(DriveInfo drive)
    {
        try
        {
            if (drive.DriveType != DriveType.Network)
            {
                return drive.IsReady;
            }

            // An unreachable share answers only after the SMB timeout; silence
            // counts as "not ready" so the drive disappears instead of stalling
            // the check - a healthy share answers in milliseconds.
            var check = Task.Run(() =>
            {
                try
                {
                    return drive.IsReady;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            });
            return check.Wait(1500) && check.Result;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void RefreshThisPc()
    {
        // Only the visible list matters; background tabs re-list when activated.
        if (SelectedTab is { } tab && string.IsNullOrEmpty(tab.Path))
        {
            _ = OpenAsync(string.Empty);
        }
    }
}

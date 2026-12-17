using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FastExplorer.Core;
using FastExplorer.Core.Engine;

namespace FastExplorer.App.ViewModels;

/// <summary>
/// The transfer shelf: owns the engine process, turns engine events into
/// <see cref="TransferJob"/> rows and exposes the pause/cancel/inspect verbs.
/// </summary>
public sealed partial class TransferViewModel : ObservableObject, IAsyncDisposable
{
    private readonly EngineHost _engine;
    private readonly SynchronizationContext _ui;

    public TransferViewModel(EngineHost engine, SynchronizationContext ui)
    {
        _engine = engine;
        _ui = ui;
        Jobs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasJobs));
        _engine.EventReceived += OnEngineEvent;
        _engine.EngineFailed += (_, message) =>
        {
            foreach (var job in Jobs.Where(j => j.IsActive))
            {
                job.MarkFailed(message);
            }

            Error = message;
        };
    }

    public ObservableCollection<TransferJob> Jobs { get; } = [];

    public bool EngineAvailable => _engine.IsAvailable;

    public string EnginePath => _engine.EnginePath;

    public string EngineStatus => !EngineAvailable
        ? "Copy engine not found - build it with CMake (docs/BUILD.md)"
        : _engine.Version is { Length: > 0 } version ? $"Copy engine {version}" : "Copy engine ready";

    [ObservableProperty]
    private TransferJob? _selectedJob;

    [ObservableProperty]
    private string? _error;

    // Closed until a job is enqueued (or the user opens it from the toolbar):
    // the shelf is a notification, not permanent furniture.
    [ObservableProperty]
    private bool _isShelfOpen;

    public bool HasJobs => Jobs.Count > 0;

    public TransferJob? ActiveJob => Jobs.FirstOrDefault(j => j.IsActive);

    public double OverallProgress => ActiveJob?.Progress ?? 1;

    public string ShelfSummary
    {
        get
        {
            if (ActiveJob is not { } job)
            {
                return Jobs.Count == 0 ? "No transfers yet" : $"{Jobs.Count} transfer(s) finished";
            }

            return $"{job.Operation} {job.CountText} - {job.SpeedText}";
        }
    }

    /// <summary>
    /// Starts a copy or move. Returns the created job so the caller can select
    /// it in the shelf. <paramref name="overwrite"/> overrides the setting for
    /// one job - the conflict dialog's "Replace" answer.
    /// </summary>
    public TransferJob? Enqueue(
        string operation,
        IReadOnlyList<string> sources,
        string destination,
        Settings settings,
        bool? overwrite = null)
    {
        if (sources.Count == 0)
        {
            return null;
        }

        var title = sources.Count == 1 ? FileSystemService.Name(sources[0]) : $"{sources.Count} items";
        var job = new TransferJob(Guid.NewGuid().ToString("N"), operation, title, destination, sources.Count);
        Jobs.Insert(0, job);
        SelectedJob = job;
        IsShelfOpen = true;

        try
        {
            _engine.Enqueue(new JobRequest
            {
                Id = job.Id,
                Operation = operation,
                Destination = destination,
                Sources = string.Join('|', sources),
                Workers = settings.Workers,
                Verify = settings.VerifyAfterCopy,
                Recursive = true,
                Overwrite = overwrite ?? settings.OverwriteExisting,
                PreserveTimes = settings.PreserveTimestamps,
                PreserveAttributes = settings.PreserveAttributes,
            });
        }
        catch (EngineUnavailableException)
        {
            job.MarkFailed($"The copy engine was not found at {_engine.EnginePath}.");
        }
        catch (COMException exception)
        {
            job.MarkFailed(exception.Message);
        }

        if (string.Equals(operation, "copy", StringComparison.Ordinal))
        {
            LastCopy = (sources.ToArray(), destination);
        }

        OnPropertyChanged(nameof(ShelfSummary));
        return job;
    }

    /// <summary>Remembers the most recent copy so paste and "copy here" work.</summary>
    public (string[] Sources, string Destination)? LastCopy { get; private set; }

    /// <summary>
    /// Starts a shell-namespace transfer (MTP device or CLSID folder on either
    /// end) - the engine only speaks filesystem paths, so these run through
    /// <see cref="ShellTransfer"/> and report the same job events.
    /// </summary>
    public TransferJob? EnqueueShell(
        string operation,
        IReadOnlyList<string> sources,
        string destination,
        bool overwrite)
    {
        if (sources.Count == 0)
        {
            return null;
        }

        var title = sources.Count == 1 ? FileSystemService.Name(sources[0]) : $"{sources.Count} items";
        var job = new TransferJob(Guid.NewGuid().ToString("N"), operation, title, destination, sources.Count)
        {
            IsShell = true,
        };
        Jobs.Insert(0, job);
        SelectedJob = job;
        IsShelfOpen = true;

        _ = ShellTransfer.RunAsync(job, sources, destination, overwrite, PublishShellEvent);

        if (string.Equals(operation, "copy", StringComparison.Ordinal))
        {
            LastCopy = (sources.ToArray(), destination);
        }

        OnPropertyChanged(nameof(ShelfSummary));
        return job;
    }

    /// <summary>Shell job events arrive on the transfer thread; the shelf binds on the UI thread.</summary>
    private void PublishShellEvent(TransferJob job, EngineEvent e) => _ui.Post(_ =>
    {
        job.Apply(e);
        OnPropertyChanged(nameof(ShelfSummary));
        OnPropertyChanged(nameof(OverallProgress));
        OnPropertyChanged(nameof(ActiveJob));
    }, null);

    [RelayCommand]
    private void PauseResume(TransferJob? job)
    {
        job ??= ActiveJob;
        if (job is null)
        {
            return;
        }

        var pause = job.State != TransferState.Paused;
        if (job.IsShell)
        {
            // The shell loop polls the state between items; the engine must
            // not be sent an id it never received.
            job.State = pause ? TransferState.Paused : TransferState.Running;
            OnPropertyChanged(nameof(ShelfSummary));
            return;
        }

        try
        {
            _engine.Pause(job.Id, pause);
        }
        catch (InvalidOperationException exception)
        {
            // The engine never started (missing binary); report, do not crash.
            Error = exception.Message;
        }
    }

    [RelayCommand]
    private void Cancel(TransferJob? job)
    {
        job ??= ActiveJob;
        if (job is null)
        {
            return;
        }

        if (job.IsShell)
        {
            // IFileOperation cannot abort mid-item: mark the job cancelled and
            // the loop stops at the next item boundary, reporting its real
            // counts in the completed event that follows.
            if (job.IsActive)
            {
                job.Apply(new EngineEvent { Event = "completed", Cancelled = true, Ok = false });
                OnPropertyChanged(nameof(ShelfSummary));
            }

            return;
        }

        try
        {
            _engine.Cancel(job.Id);
        }
        catch (InvalidOperationException exception)
        {
            Error = exception.Message;
        }
    }

    [RelayCommand]
    private void ClearFinished()
    {
        foreach (var job in Jobs.Where(j => !j.IsActive).ToArray())
        {
            Jobs.Remove(job);
        }
    }

    /// <summary>Hides the shelf (the toolbar toggle shows it again).</summary>
    [RelayCommand]
    private void CloseShelf() => IsShelfOpen = false;

    public void CloseError() => Error = null;

    public async ValueTask DisposeAsync() => await _engine.DisposeAsync();

    private void OnEngineEvent(object? sender, EngineEvent e)
    {
        // Engine events arrive on its reader thread; the view models are bound
        // to the UI thread.
        _ui.Post(_ => Apply(e), null);
    }

    private void Apply(EngineEvent e)
    {
        if (e.Event == "ready")
        {
            OnPropertyChanged(nameof(EngineStatus));
            return;
        }

        var job = Jobs.FirstOrDefault(j => j.Id == e.JobId);
        if (job is null)
        {
            return;
        }

        job.Apply(e);
        OnPropertyChanged(nameof(ShelfSummary));
        OnPropertyChanged(nameof(OverallProgress));
        OnPropertyChanged(nameof(ActiveJob));
    }
}

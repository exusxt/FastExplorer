using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FastExplorer.Core.Engine;

public enum TransferState
{
    Queued,
    Planning,
    Running,
    Paused,
    Completed,
    Failed,
    Cancelled,
}

/// <summary>One copy / move / delete shown in the transfer shelf.</summary>
public sealed partial class TransferJob : ObservableObject
{
    private readonly object _gate = new();
    private readonly List<string> _errorLog = [];
    private long _lastBytes;
    private DateTime _lastSample = DateTime.UtcNow;

    public TransferJob(string id, string operation, string title, string destination, int itemCount)
    {
        Id = id;
        Operation = operation;
        Title = title;
        Destination = destination;
        ItemCount = itemCount;
        CreatedAt = DateTimeOffset.Now;
    }

    public string Id { get; }

    /// <summary>"copy", "move" or "delete".</summary>
    public string Operation { get; }

    public string Title { get; }

    public string Destination { get; }

    public int ItemCount { get; }

    public DateTimeOffset CreatedAt { get; }

    /// <summary>
    /// Runs through the shell (MTP / CLSID paths) instead of the engine:
    /// pause and cancel are cooperative between items, and the engine must
    /// not be sent an id it does not know.
    /// </summary>
    public bool IsShell { get; init; }

    public ObservableCollection<string> RecentErrors { get; } = [];

    [ObservableProperty]
    private TransferState _state = TransferState.Queued;

    [ObservableProperty]
    private long _filesDone;

    [ObservableProperty]
    private long _filesTotal;

    [ObservableProperty]
    private long _bytesDone;

    [ObservableProperty]
    private long _bytesTotal;

    [ObservableProperty]
    private long _errors;

    /// <summary>Existing destination items the engine left alone (overwrite off).</summary>
    [ObservableProperty]
    private long _skipped;

    [ObservableProperty]
    private double _bytesPerSecond;

    [ObservableProperty]
    private string? _currentFile;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private TimeSpan _elapsed;

    public bool IsActive => State is TransferState.Queued or TransferState.Planning or TransferState.Running or TransferState.Paused;

    public double Progress => BytesTotal > 0
        ? Math.Clamp((double)BytesDone / BytesTotal, 0, 1)
        : FilesTotal > 0 ? Math.Clamp((double)FilesDone / FilesTotal, 0, 1) : 0;

    public string SpeedText => BytesPerSecond > 1
        ? $"{FileEntry.FormatSize((long)BytesPerSecond)}/s"
        : "—";

    public string EtaText
    {
        get
        {
            if (BytesPerSecond < 1 || BytesTotal <= BytesDone)
            {
                return string.Empty;
            }

            var seconds = (BytesTotal - BytesDone) / BytesPerSecond;
            if (seconds > 86_400)
            {
                return string.Empty;
            }

            var eta = TimeSpan.FromSeconds(seconds);
            return eta.TotalHours >= 1 ? $"{(int)eta.TotalHours}h {eta.Minutes:00}m left" : $"{eta.Minutes}m {eta.Seconds:00}s left";
        }
    }

    public string StateText => State switch
    {
        TransferState.Queued => "Queued",
        TransferState.Planning => "Planning",
        TransferState.Running => "Copying",
        TransferState.Paused => "Paused",
        TransferState.Completed => "Done",
        TransferState.Cancelled => "Cancelled",
        TransferState.Failed => "Failed",
        _ => string.Empty,
    };

    /// <summary>"1,204 of 13,500 files" for the shelf row.</summary>
    public string FilesText => FilesTotal > 0 ? $"{FilesDone:N0} / {FilesTotal:N0}" : FilesDone.ToString("N0");

    public string CountText => FilesTotal > 0
        ? $"{FilesDone:N0} of {FilesTotal:N0} files"
        : $"{FilesDone:N0} files";

    public string BytesText => BytesTotal > 0
        ? $"{FileEntry.FormatSize(BytesDone)} of {FileEntry.FormatSize(BytesTotal)}"
        : FileEntry.FormatSize(BytesDone);

    /// <summary>Every item failure, in order (the shelf only shows the newest few).</summary>
    public IReadOnlyList<string> ErrorLog
    {
        get
        {
            lock (_gate)
            {
                return _errorLog.ToArray();
            }
        }
    }

    public void Apply(EngineEvent e)
    {
        // The engine's 10 Hz tick can post one more progress line after the job
        // already reported completed (two threads, one pipe). A terminal state
        // must never flip back to Running, or the shelf shows "Copying" forever.
        if (State is TransferState.Completed or TransferState.Failed or TransferState.Cancelled
            && e.Event is "progress" or "planned")
        {
            return;
        }

        switch (e.Event)
        {
            case "planned":
                State = TransferState.Running;
                FilesTotal = e.Files;
                BytesTotal = e.Bytes;
                break;

            case "progress":
                if (State is TransferState.Queued or TransferState.Planning)
                {
                    State = TransferState.Running;
                }

                FilesDone = e.FilesDone;
                FilesTotal = e.FilesTotal > 0 ? e.FilesTotal : FilesTotal;
                BytesDone = e.BytesDone;
                BytesTotal = e.BytesTotal > 0 ? e.BytesTotal : BytesTotal;
                Errors = e.Errors;
                Skipped = e.Skipped;
                State = e.Paused ? TransferState.Paused : TransferState.Running;
                if (e.Names is { Count: > 0 })
                {
                    CurrentFile = e.Names[0];
                }

                UpdateSpeed();
                break;

            case "itemError":
                Errors++;
                lock (_gate)
                {
                    _errorLog.Add($"{e.Path}: {e.Message}");
                }

                if (RecentErrors.Count >= 200)
                {
                    RecentErrors.RemoveAt(0);
                }

                RecentErrors.Add($"{e.Path}: {e.Message}");
                break;

            case "completed":
                FilesDone = e.Files;
                FilesTotal = e.TotalFiles > 0 ? e.TotalFiles : FilesTotal;
                BytesDone = e.Bytes;
                BytesTotal = e.BytesTotal > 0 ? e.BytesTotal : BytesTotal;
                Errors = e.Errors;
                Skipped = e.Skipped;
                Elapsed = TimeSpan.FromMilliseconds(e.ElapsedMs);
                BytesPerSecond = 0;
                CurrentFile = null;
                State = e.Cancelled ? TransferState.Cancelled : e.Ok ? TransferState.Completed : TransferState.Failed;
                Message = State switch
                {
                    // Skips must be visible: "Done" alone reads like the files
                    // were replaced when overwrite was off and they were not.
                    TransferState.Completed when Skipped > 0 =>
                        $"Done in {Humanize(Elapsed)} · {Skipped:N0} skipped",
                    TransferState.Completed => $"Done in {Humanize(Elapsed)}",
                    TransferState.Cancelled => "Cancelled",
                    _ => $"{Errors:N0} item(s) failed",
                };
                break;

            case "fatal":
                State = TransferState.Failed;
                Message = e.Message;
                break;
        }

        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(FilesText));
        OnPropertyChanged(nameof(SpeedText));
        OnPropertyChanged(nameof(EtaText));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(BytesText));
        OnPropertyChanged(nameof(IsActive));
    }

    public void MarkFailed(string message)
    {
        State = TransferState.Failed;
        Message = message;
        OnPropertyChanged(nameof(IsActive));
    }

    private void UpdateSpeed()
    {
        var now = DateTime.UtcNow;
        var seconds = (now - _lastSample).TotalSeconds;
        if (seconds < 0.25)
        {
            return;
        }

        var delta = BytesDone - _lastBytes;
        if (delta >= 0)
        {
            // Exponentially smoothed so the number stays readable at 10 Hz.
            var instant = delta / seconds;
            BytesPerSecond = BytesPerSecond <= 0 ? instant : (BytesPerSecond * 0.6) + (instant * 0.4);
        }

        _lastBytes = BytesDone;
        _lastSample = now;
    }

    public static string Humanize(TimeSpan span) =>
        span.TotalHours >= 1
            ? $"{(int)span.TotalHours}h {span.Minutes:00}m {span.Seconds:00}s"
            : span.TotalMinutes >= 1 ? $"{span.Minutes}m {span.Seconds:00}s" : $"{span.TotalSeconds:0.0}s";
}

using FastExplorer.Core.Engine;

namespace FastExplorer.Core;

/// <summary>
/// Application-wide owner of the copy engine process.
/// </summary>
/// <remarks>
/// The engine runs out of process on purpose: a crash while copying from a
/// misbehaving volume must never take the UI down, and the OS reclaims its
/// handles. <see cref="EngineHost"/> keeps one instance alive for the lifetime
/// of the app; <see cref="EngineClient"/> restarts it on the next request if it
/// died.
/// </remarks>
public sealed class EngineHost : IAsyncDisposable
{
    private readonly EngineClient _client;

    public EngineHost(string? executable = null)
    {
        _client = new EngineClient(executable ?? AppPaths.ResolveEngineExecutable());
        _client.EventReceived += OnEvent;
        _client.Exited += OnExited;
    }

    /// <summary>Raised for every engine event (background thread).</summary>
    public event EventHandler<EngineEvent>? EventReceived;

    /// <summary>Raised when the engine exits with a failure code.</summary>
    public event EventHandler<string>? EngineFailed;

    public string EnginePath => _client.ExecutablePath;

    public bool IsAvailable => File.Exists(_client.ExecutablePath);

    public string? Version { get; private set; }

    public int? ProcessId => _client.ProcessId;

    /// <summary>
    /// True once the engine reported <c>ready</c>. Enqueueing before that is
    /// safe (the protocol is a line stream), but the shell waits for
    /// <see cref="Ready"/> before it promises the user a running job.
    /// </summary>
    public bool IsReady { get; private set; }

    /// <summary>Completes when the engine is listening.</summary>
    public Task Ready => _ready.Task;

    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool Start() => _client.Start();

    public void Enqueue(JobRequest request)
    {
        lock (_jobs)
        {
            _jobs.Add(request.Id ?? string.Empty);
        }

        _client.Enqueue(request);
    }

    /// <summary>
    /// Completes when every job enqueued through this host has reported
    /// <c>completed</c> or <c>fatal</c>. Used by the window-less shell verbs.
    /// </summary>
    public Task WaitForJobsAsync(CancellationToken cancellation = default)
    {
        lock (_jobs)
        {
            return _jobs.Count == 0 ? Task.CompletedTask : _allJobs.Task.WaitAsync(cancellation);
        }
    }

    private readonly List<string> _jobs = [];
    private readonly TaskCompletionSource<bool> _allJobs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Pause(string jobId, bool paused) => _client.Pause(jobId, paused);

    public void Cancel(string jobId) => _client.Cancel(jobId);

    public ValueTask DisposeAsync() => _client.DisposeAsync();

    private void OnEvent(object? sender, EngineEvent e)
    {
        if (e.Event == "ready")
        {
            Version = e.Version;
            IsReady = true;
            _ready.TrySetResult(true);
        }
        else if (e.Event is "completed" or "fatal")
        {
            lock (_jobs)
            {
                _jobs.Remove(e.JobId ?? string.Empty);
                if (_jobs.Count == 0)
                {
                    _allJobs.TrySetResult(true);
                }
            }
        }

        EventReceived?.Invoke(this, e);
    }

    private void OnExited(object? sender, int code)
    {
        // Exit code 0 means the engine honoured a shutdown request.
        if (code != 0)
        {
            EngineFailed?.Invoke(this, $"The copy engine stopped unexpectedly (exit code {code}).");
        }
    }
}

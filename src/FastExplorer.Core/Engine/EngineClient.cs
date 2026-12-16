using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace FastExplorer.Core.Engine;

/// <summary>
/// Owns the engine child process and the two pipes that connect it to the UI.
/// </summary>
/// <remarks>
/// The engine is started lazily on the first request and restarted when it dies.
/// All public members are safe to call from any thread; events are raised on the
/// thread that reads the output pipe (a dedicated background thread), so
/// consumers must marshal to the UI thread themselves.
/// </remarks>
public sealed class EngineClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly object _gate = new();
    private readonly string _executable;
    private Process? _process;
    private AnonymousPipeServerStream? _commandPipe;
    private AnonymousPipeServerStream? _eventPipe;
    private StreamWriter? _writer;
    private CancellationTokenSource? _readerCts;
    private Task? _readerTask;
    private bool _disposed;

    public EngineClient(string executable)
    {
        _executable = executable;
    }

    public string ExecutablePath => _executable;

    /// <summary>Raised for every event line the engine writes.</summary>
    public event EventHandler<EngineEvent>? EventReceived;

    /// <summary>Raised when the engine process exits (argument: exit code).</summary>
    public event EventHandler<int>? Exited;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _process is { HasExited: false };
            }
        }
    }

    public int? ProcessId
    {
        get
        {
            lock (_gate)
            {
                try
                {
                    return _process is { HasExited: false } process ? process.Id : null;
                }
                catch (InvalidOperationException)
                {
                    return null;
                }
            }
        }
    }

    public bool Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_process is { HasExited: false })
            {
                return true;
            }

            if (!File.Exists(_executable))
            {
                return false;
            }

            _commandPipe = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            _eventPipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);

            var startInfo = new ProcessStartInfo(_executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(_executable) ?? AppContext.BaseDirectory,
                RedirectStandardError = false,
                RedirectStandardOutput = false,
            };
            startInfo.ArgumentList.Add("--in");
            startInfo.ArgumentList.Add(_commandPipe.GetClientHandleAsString());
            startInfo.ArgumentList.Add("--out");
            startInfo.ArgumentList.Add(_eventPipe.GetClientHandleAsString());

            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            process.Exited += OnProcessExited;
            if (!process.Start())
            {
                return false;
            }

            // The child owns the client ends now; close ours so EOF propagates.
            _commandPipe.DisposeLocalCopyOfClientHandle();
            _eventPipe.DisposeLocalCopyOfClientHandle();

            _process = process;
            _writer = new StreamWriter(_commandPipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            _readerCts = new CancellationTokenSource();
            var reader = new StreamReader(_eventPipe, new UTF8Encoding(false));
            _readerTask = Task.Run(() => ReadLoopAsync(reader, _readerCts.Token));

            Send(new EngineCommand { Command = "hello" });
            return true;
        }
    }

    public void Send(EngineCommand command)
    {
        lock (_gate)
        {
            if (_writer is null)
            {
                throw new InvalidOperationException("The engine is not running.");
            }

            var line = JsonSerializer.Serialize(command, JsonOptions);
            try
            {
                _writer.WriteLine(line);
            }
            catch (IOException)
            {
                // The engine died between Start() and the write. Swallow it:
                // the process Exited event marks running jobs failed, and a
                // pause/cancel click must not take the UI down.
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public void Enqueue(JobRequest request)
    {
        if (!Start())
        {
            throw new EngineUnavailableException(_executable);
        }

        Send(new EngineCommand
        {
            Command = "enqueue",
            Id = request.Id,
            Operation = request.Operation,
            Destination = request.Destination,
            Sources = request.Sources,
            Workers = request.Workers,
            Verify = request.Verify,
            Recursive = request.Recursive,
            Overwrite = request.Overwrite,
            PreserveTimes = request.PreserveTimes,
            PreserveAttributes = request.PreserveAttributes,
            Flatten = request.Flatten,
            PlainNames = request.PlainNames,
        });
    }

    public void Pause(string jobId, bool paused) =>
        Send(new EngineCommand { Command = paused ? "pause" : "resume", Id = jobId, Value = paused });

    public void Cancel(string jobId) => Send(new EngineCommand { Command = "cancel", Id = jobId });

    public void Query(string jobId) => Send(new EngineCommand { Command = "query", Id = jobId });

    public async Task ShutdownAsync(TimeSpan timeout)
    {
        Process? process;
        lock (_gate)
        {
            process = _process;
            try
            {
                if (_writer is not null)
                {
                    Send(new EngineCommand { Command = "shutdown" });
                }
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (process is null)
        {
            return;
        }

        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        lock (_gate)
        {
            _disposed = true;
            _readerCts?.Cancel();
            _readerCts?.Dispose();
            _writer?.Dispose();
            _commandPipe?.Dispose();
            _eventPipe?.Dispose();
            _process?.Dispose();
            _process = null;
        }
    }

    private async Task ReadLoopAsync(StreamReader reader, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (line.Length == 0)
                {
                    continue;
                }

                EngineEvent? parsed;
                try
                {
                    parsed = JsonSerializer.Deserialize<EngineEvent>(line, JsonOptions);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (parsed is not null)
                {
                    EventReceived?.Invoke(this, parsed);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        int code;
        try
        {
            code = (sender as Process)?.ExitCode ?? -1;
        }
        catch (InvalidOperationException)
        {
            code = -1;
        }

        Exited?.Invoke(this, code);
    }
}

public sealed class EngineUnavailableException(string path)
    : Exception($"The copy engine was not found at '{path}'. Build it with CMake (see docs/BUILD.md).");

/// <summary>One enqueue request.</summary>
public sealed record JobRequest
{
    public required string Id { get; init; }

    /// <summary>"copy", "move" or "delete".</summary>
    public string Operation { get; init; } = "copy";

    public string? Destination { get; init; }

    /// <summary>Sources joined with '|'.</summary>
    public required string Sources { get; init; }

    public int Workers { get; init; } = 8;

    public bool Verify { get; init; }

    public bool Recursive { get; init; } = true;

    public bool Overwrite { get; init; } = true;

    public bool PreserveTimes { get; init; } = true;

    public bool PreserveAttributes { get; init; } = true;

    public bool Flatten { get; init; }

    public bool PlainNames { get; init; }
}

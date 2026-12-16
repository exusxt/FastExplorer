using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace FastExplorer.App;

/// <summary>
/// One window per user session: a second launch forwards its arguments to the
/// running window instead of opening a rival Explorer with its own engine.
/// <para>
/// The pipe name is derived from the executable path, so a debug build and an
/// installed build never talk to each other. <see cref="Forward"/> returns false
/// when nobody is listening; the caller then becomes the window.
/// </para>
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private Task _listener = Task.CompletedTask;

    private SingleInstance()
    {
    }

    /// <summary>Arguments from other launches (raised on a background thread).</summary>
    public event Action<string[]>? ArgumentsReceived;

    private static string PipeName
    {
        get
        {
            var path = Environment.ProcessPath ?? "FastExplorer";
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
            return "FastExplorer-" + Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
        }
    }

    public static SingleInstance Create() => new();

    /// <summary>Starts listening; call once the window exists.</summary>
    public void Listen() => _listener = Task.Run(() => ListenAsync(_stop.Token));

    /// <summary>Sends arguments to the running window; false when nobody listens.</summary>
    public static bool Forward(IReadOnlyList<string> arguments)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(800);
            using var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
            writer.WriteLine(Payload(arguments));
            return true;
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task ListenAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(stop);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var line = await reader.ReadLineAsync(stop);
                if (string.IsNullOrEmpty(line))
                {
                    continue;
                }

                var parts = line.Split('\u001f');
                if (parts.Length >= 3 && parts[0] == "startup")
                {
                    ArgumentsReceived?.Invoke(parts.Skip(2).ToArray());
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (IOException)
            {
                // Either the client vanished mid-line, or the pipe name is still
                // taken (two launches racing, or a listener that just exited).
                // Never retry in a tight loop: that pegs a core at 100%.
                await Task.Delay(250, stop);
            }
            catch (UnauthorizedAccessException)
            {
                // Pipe owned by an unrelated session/user; back off like above.
                await Task.Delay(1000, stop);
            }
        }
    }

    private static string Payload(IReadOnlyList<string> arguments) =>
        $"startup\u001f{Environment.ProcessId}\u001f{string.Join('\u001f', arguments.Select(Clean))}";

    private static string Clean(string value) => value.Replace('\u001f', ' ');

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _listener.Wait(250);
        }
        catch (AggregateException)
        {
        }

        _stop.Dispose();
    }
}

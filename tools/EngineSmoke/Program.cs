// Smoke test for the native copy engine: drives a real copy through
// FastExplorer.Core.EngineClient and prints every event it receives.
//
//   dotnet run --project tools/EngineSmoke -- <engine.exe> [source] [destination]
//
// With no arguments it copies a freshly generated corpus of small files into
// %TEMP%, which is what the CI perf job uses too.

using FastExplorer.Core;
using FastExplorer.Core.Engine;

var engine = args.Length > 0 ? args[0] : AppPaths.ResolveEngineExecutable();
if (!File.Exists(engine))
{
    Console.Error.WriteLine($"engine not found: {engine}");
    return 2;
}

var work = Path.Combine(Path.GetTempPath(), "FastExplorer.Smoke", Guid.NewGuid().ToString("N"));
var source = args.Length > 1 ? args[1] : Path.Combine(work, "source");
var destination = args.Length > 2 ? args[2] : Path.Combine(work, "target");
var generated = args.Length <= 1;
if (generated)
{
    Directory.CreateDirectory(source);
    var random = new Random(1234);
    for (var i = 0; i < 2_000; i++)
    {
        var folder = Path.Combine(source, $"d{i % 20:00}");
        Directory.CreateDirectory(folder);
        var payload = new byte[512 + random.Next(4096)];
        random.NextBytes(payload);
        File.WriteAllBytes(Path.Combine(folder, $"f{i:0000}.bin"), payload);
    }
}

Console.WriteLine($"engine   {engine}");
Console.WriteLine($"source   {source}");
Console.WriteLine($"target   {destination}");

var client = new EngineClient(engine);
var done = new TaskCompletionSource<int>();
client.EventReceived += (_, e) =>
{
    switch (e.Event)
    {
        case "ready":
            Console.WriteLine($"ready    version {e.Version} pid {e.ProcessId}");
            break;
        case "planned":
            Console.WriteLine($"planned  {e.Files} files, {e.Bytes} bytes, {e.Items} items");
            break;
        case "progress":
            Console.WriteLine($"progress {e.FilesDone}/{e.FilesTotal} files {e.BytesDone}/{e.BytesTotal} bytes errors {e.Errors}");
            break;
        case "itemError":
            Console.WriteLine($"error    {e.Path}: {e.Message}");
            break;
        case "completed":
            Console.WriteLine($"done     ok={e.Ok} files={e.Files} bytes={e.Bytes} errors={e.Errors} in {e.ElapsedMs} ms");
            done.TrySetResult(e.Ok ? 0 : 1);
            break;
        case "fatal":
            Console.Error.WriteLine($"fatal    {e.Message}");
            done.TrySetResult(3);
            break;
    }
};
client.Exited += (_, code) =>
{
    Console.WriteLine($"exited   {code}");
    done.TrySetResult(code);
};

if (!client.Start())
{
    Console.Error.WriteLine("failed to start the engine");
    return 2;
}

var id = Guid.NewGuid().ToString("N");
client.Enqueue(new JobRequest
{
    Id = id,
    Operation = "copy",
    Destination = destination,
    Sources = source,
    Workers = 8,
    Recursive = true,
});

var finished = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromMinutes(5)));
if (finished != done.Task)
{
    Console.Error.WriteLine("timed out");
    client.Cancel(id);
}

var code = await done.Task;
await client.ShutdownAsync(TimeSpan.FromSeconds(5));

if (generated && code == 0)
{
    Directory.Delete(work, recursive: true);
}

return code;

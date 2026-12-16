using System.IO;
using System.Windows;
using FastExplorer.Core;
using FastExplorer.Core.Engine;

namespace FastExplorer.App;

/// <summary>
/// Entry point. It runs before WPF would, because two launch forms must not
/// create a window at all:
/// <list type="bullet">
/// <item>a second launch hands its arguments to the open window,</item>
/// <item><c>--copy-to</c> / <c>--move-to</c> (Explorer's Send to commands) run
/// headless and exit when the engine reports done, so no window flashes up.</item>
/// </list>
/// <para>
/// A <c>StartupObject</c> would remove the generated WPF entry point but also
/// stop MSBuild from generating App's <c>InitializeComponent</c>, so the
/// partial class rides along with the generated one and only disambiguates
/// <c>/main</c> through its name.
/// </para>
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] arguments)
    {
        var headless = ShellVerbs.IsHeadless(arguments);

        // A headless launch transfers something and exits; it never asks the open
        // window to do the work (several can run at the same time).
        if (!headless && arguments.Length > 0 && SingleInstance.Forward(arguments))
        {
            // A window is open: it owns the transfer, the shelf and the undo path.
            return 0;
        }

        return headless ? RunHeadless(arguments) : ShowWindow(SingleInstance.Create(), arguments);
    }

    private static int ShowWindow(SingleInstance instance, string[] arguments)
    {
        instance.ArgumentsReceived += forwarded => System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            if (Application.Current.MainWindow is { } window)
            {
                window.Activate();
                ((ViewModels.MainViewModel)window.DataContext).ApplyStartupArguments(forwarded);
            }
        });

        // One window, one startup. WPF would raise its queued Application.Startup
        // job from Run() on the first frame, so the startup work runs inline here
        // and Run() only pumps messages. Running both paths is what breaks the
        // list: the queued second startup builds another view model (and may even
        // be a different Application.Current) that overwrites the screen's data.
        var app = new App { SingleInstance = instance, LaunchArguments = arguments };
        app.InitializeComponent();
        app.RaiseStartup();
        return app.Run();
    }

    /// <summary>Exit codes a shell script can branch on.</summary>
    private const int Ok = 0, FilesFailed = 1, Usage = 2, NoEngine = 3, EngineDied = 4, JobFailed = 5;

    /// <summary>Runs a shell verb without a window and waits for the job to end.</summary>
    private static int RunHeadless(string[] arguments)
    {
        if (!ShellVerbs.TryParse(arguments, out var invocation)
            || !ShellVerbs.IsHeadlessVerb(invocation.Verb)
            || !Directory.Exists(invocation.Destination))
        {
            return Usage;
        }

        var host = new EngineHost();
        if (!host.IsAvailable)
        {
            return NoEngine;
        }

        host.Start();
        if (!host.Ready.Wait(TimeSpan.FromSeconds(10)))
        {
            host.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return EngineDied;
        }

        var outcome = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.EventReceived += (_, e) =>
        {
            if (e.Event == "completed")
            {
                outcome.TrySetResult(e.Ok ? Ok : FilesFailed);
            }
            else if (e.Event == "fatal")
            {
                outcome.TrySetResult(JobFailed);
            }
        };

        var settings = Settings.Load();
        host.Enqueue(new JobRequest
        {
            Id = Guid.NewGuid().ToString("N"),
            Operation = invocation.Operation,
            Destination = invocation.Destination,
            Sources = string.Join('|', invocation.Sources),
            Workers = settings.Workers,
            Verify = settings.VerifyAfterCopy,
            Recursive = true,
            Flatten = false,
            PlainNames = true,
            Overwrite = settings.OverwriteExisting,
            PreserveTimes = settings.PreserveTimestamps,
            PreserveAttributes = settings.PreserveAttributes,
        });

        var finished = host.WaitForJobsAsync().Wait(TimeSpan.FromHours(12));
        var code = finished && outcome.Task.IsCompleted ? outcome.Task.Result : EngineDied;

        host.DisposeAsync().AsTask().GetAwaiter().GetResult();

        if (arguments.Contains("--verbose", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine($"{ShellVerbs.Describe(invocation.Operation, invocation.Destination)}: exit {code}");
        }

        return code;
    }
}

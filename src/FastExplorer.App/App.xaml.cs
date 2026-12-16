using System.Windows;
using System.Windows.Threading;
using FastExplorer.App.Themes;
using FastExplorer.App.ViewModels;
using FastExplorer.Core;
using FastExplorer.Core.Engine;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace FastExplorer.App;

public partial class App : Application
{
    private EngineHost? _engine;
    private bool _started;

    /// <summary>
    /// Test seam for <c>tools/UiProbe</c>: when set, the hook runs during
    /// startup with the live window, so UI checks can act on it. Null in
    /// production.
    /// </summary>
    public static Action<App, MainWindow>? TestStartup { get; set; }

    /// <summary>
    /// Set by <see cref="Program"/> once it owns the session; the window listens
    /// for launches from the shell. Null in the UI probe.
    /// </summary>
    public SingleInstance? SingleInstance { get; init; }

    /// <summary>Arguments this process was started with (set by Program).</summary>
    public string[] LaunchArguments { get; init; } = [];

    /// <summary>
    /// Startup work, raised by WPF from <c>Run()</c>.
    /// <para>
    /// It is a plain virtual method rather than an override of
    /// <see cref="Application.OnStartup"/> for a testability reason: that
    /// override takes <see cref="StartupEventArgs"/>, which WPF only constructs
    /// for itself, so a host that owns the message loop (the UI probe) could not
    /// run this path. <c>RaiseStartup</c> keeps that path identical.
    /// </para>
    /// </summary>
    protected virtual void OnApplicationStarting()
    {
        // Program raises this inline before Run(); WPF then raises its queued
        // Startup event from Run() on the first frame, which reaches it again
        // through OnStartup. The second pass would build a second window, a
        // second view model and a second engine, so exactly one pass runs.
        if (_started)
        {
            return;
        }
        _started = true;

        AppPaths.EnsureDirectories();

        // Start the copy engine first: the first transfer of a session should not
        // pay for the process start.
        var engine = new EngineHost();
        _engine = engine;
        engine.Start();

        var ui = new DispatcherSynchronizationContext(Dispatcher);
        var viewModel = new MainViewModel(engine, ui);
        var window = new MainWindow(viewModel);

        // A file manager must outlive a bad volume, a broken binding or a
        // shell extension that throws: report the failure in the status bar,
        // keep the process alive, and leave a trace for diagnosis.
        DispatcherUnhandledException += (_, exception) =>
        {
            viewModel.StatusText = $"Error: {exception.Exception.Message}";
            try
            {
                File.AppendAllText(
                    Path.Combine(Path.GetTempPath(), "FastExplorer.error.log"),
                    $"{DateTimeOffset.Now:O} {exception.Exception}\n");
            }
            catch (Exception)
            {
                // Logging must never be the thing that kills the window.
            }

            exception.Handled = true;
        };

        // Follow the Windows light/dark choice while the window is alive. The
        // palette follows the theme service (not the initial dictionary), so a
        // light system theme does not end up with light-on-light text.
        ApplicationThemeManager.Changed += (theme, _) => Palette.Apply(theme);
        SystemThemeWatcher.Watch(window, WindowBackdropType.Mica, true);
        Palette.Apply(ApplicationThemeManager.GetAppTheme());

        MainWindow = window;
        window.Show();

        if (TestStartup is { } probe)
        {
            probe(this, window);
            return;
        }

        // Later launches ("--copy-to DEST x", "C:\folder") reach this window
        // through the session pipe.
        SingleInstance?.Listen();

        if (LaunchArguments.Length > 0)
        {
            // A folder passed on the command line wins over the remembered one.
            viewModel.ApplyStartupArguments(LaunchArguments);
        }

        // Quiet background check: only speaks when the channel has something
        // newer, and never downloads anything by itself.
        if (viewModel.Settings.AutoCheckUpdates)
        {
            _ = viewModel.Updates.AutoCheckAsync();
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Program raises the same work inline before Run(); a second pass would
        // build a second window and view model over the first.
        OnApplicationStarting();
    }

    /// <summary>
    /// Runs the startup path WPF raises from <c>Run()</c> without entering the
    /// message loop. For hosts that pump the dispatcher themselves (UI probe).
    /// </summary>
    public void RaiseStartup() => OnApplicationStarting();

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_engine is not null)
        {
            await _engine.DisposeAsync();
        }

        base.OnExit(e);
    }

    /// <summary>Swaps the palette; the window re-applies its DWM backdrop separately.</summary>
    public static void ApplyPalette(bool dark) =>
        Palette.Apply(dark ? ApplicationTheme.Dark : ApplicationTheme.Light);
}

using System.Collections.ObjectModel;
using System.Net.Http;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FastExplorer.Core;
using FastExplorer.Core.Updates;

namespace FastExplorer.App.ViewModels;

/// <summary>
/// The updater surfaced in Settings: pick a channel (stable or beta), see the
/// newest release of that channel, install it - or open the full version list
/// and install any older release, which is how a downgrade works. Installing
/// downloads the zip, verifies its SHA256 and stages a script that swaps the
/// files once this process exits, then relaunches.
/// </summary>
public sealed partial class UpdateViewModel : ObservableObject
{
    private readonly Settings _settings;
    private readonly UpdateService _service = new();
    private bool _initializing;

    [ObservableProperty]
    private UpdateChannel _channel;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private UpdateRelease? _latest;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private UpdateRelease? _selectedVersion;

    public UpdateViewModel(Settings settings)
    {
        _settings = settings;
        _initializing = true;
        Channel = UpdateChannelExtensions.FromSettingsString(settings.UpdateChannel);
        _initializing = false;
        Progress = -1;
    }

    /// <summary>Host for the versions dialog (the window's ContentDialogHost).</summary>
    public Wpf.Ui.Controls.ContentDialogHost? DialogHost { get; set; }

    public ObservableCollection<UpdateRelease> Versions { get; } = [];

    /// <summary>Combo box items: the two channels, displayed by enum name.</summary>
    public UpdateChannel[] ChannelOptions { get; } = [UpdateChannel.Stable, UpdateChannel.Beta];

    public string CurrentVersion => AppVersion.Current;

    public string InstalledLine => $"Installed {CurrentVersion}";

    partial void OnChannelChanged(UpdateChannel value)
    {
        if (_initializing)
        {
            return;
        }

        _settings.UpdateChannel = value.ToSettingsString();
        _settings.Save(); // the channel choice must survive a restart

        // Switching channels immediately fetches the newest release of the
        // chosen channel, so the user sees what that channel would install.
        _ = CheckAsync();
    }

    /// <summary>Fetches the newest release of the current channel.</summary>
    [RelayCommand]
    public async Task CheckAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        Progress = -1;
        StatusText = $"Checking the {Channel.DisplayName().ToLowerInvariant()} channel…";
        try
        {
            var latest = await _service.GetLatestAsync(Channel);
            Latest = latest;
            if (latest is null)
            {
                StatusText = Channel == UpdateChannel.Stable
                    ? "No stable releases published yet - switch to Beta for pre-releases."
                    : "No releases published yet.";
            }
            else if (!UpdateService.IsNewerThanCurrent(latest))
            {
                StatusText = $"Up to date: {CurrentVersion} is the newest "
                    + $"{Channel.DisplayName().ToLowerInvariant()} release.";
            }
            else
            {
                StatusText = $"{latest.Version} is available (installed: {CurrentVersion}).";
            }
        }
        catch (Exception exception)
        {
            Latest = null;
            StatusText = $"Update check failed: {Reason(exception)}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Full release list of the channel with an install button: every entry
    /// can be installed, older ones included - that is the downgrade path.
    /// </summary>
    [RelayCommand]
    public async Task ShowVersionsAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        StatusText = "Loading versions…";
        try
        {
            var releases = await _service.GetChannelReleasesAsync(Channel);
            Versions.Clear();
            foreach (var release in releases)
            {
                Versions.Add(release);
            }

            StatusText = Versions.Count == 0
                ? $"No releases in the {Channel.DisplayName().ToLowerInvariant()} channel yet."
                : $"{Versions.Count} release(s) in the {Channel.DisplayName().ToLowerInvariant()} channel.";
        }
        catch (Exception exception)
        {
            Versions.Clear();
            StatusText = $"Loading versions failed: {Reason(exception)}";
        }
        finally
        {
            IsBusy = false;
        }

        if (Versions.Count == 0)
        {
            return; // the status line already explains it
        }

        SelectedVersion ??= Versions[0];
        await ShowVersionsDialogAsync();
    }

    /// <summary>Downloads, verifies and stages a release, then restarts into it.</summary>
    [RelayCommand]
    public async Task InstallAsync(UpdateRelease? release)
    {
        if (release is null)
        {
            StatusText = "Select a version first.";
            return;
        }

        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = $"Downloading {release.Version}…";
            Progress = -1;
            var progress = new Progress<double>(value => Progress = value);
            await UpdateInstaller.StageAsync(release, progress);

            StatusText = $"Restarting to install {release.Version}…";
            Progress = 100;
            await Task.Delay(900); // let the message paint before the window goes
            UpdateInstaller.StartStagedUpdate();
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            StatusText = "Download cancelled.";
            Progress = 0;
        }
        catch (Exception exception)
        {
            StatusText = $"Install failed: {Reason(exception)}";
            Progress = 0;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Startup check: silent unless something is actually newer, in which case
    /// the status bar gets a one-line hint (the install itself stays in
    /// Settings - nothing downloads without the user asking).
    /// </summary>
    public async Task AutoCheckAsync()
    {
        try
        {
            var latest = await _service.GetLatestAsync(Channel);
            if (latest is not null && UpdateService.IsNewerThanCurrent(latest))
            {
                Latest = latest;
                if (StatusText == "Ready")
                {
                    StatusText = $"Update {latest.Version} available - open Settings to install";
                }
            }
        }
        catch
        {
            // Offline or rate-limited must stay invisible: startup is not the
            // place where the updater gets to interrupt.
        }
    }

    private async Task ShowVersionsDialogAsync()
    {
        if (DialogHost is null)
        {
            return;
        }

        var view = new Views.UpdateVersionsView { DataContext = this };
        var dialog = new Wpf.Ui.Controls.ContentDialog
        {
            Title = $"{Channel.DisplayName()} versions",
            CloseButtonText = "Close",
            Content = new System.Windows.Controls.ScrollViewer
            {
                Content = view,
                MaxHeight = 420,
                VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            },
            DialogHostEx = DialogHost,
        };

        await dialog.ShowAsync();
    }

    private static string Reason(Exception exception) => exception switch
    {
        HttpRequestException => "no network or GitHub is unreachable.",
        TaskCanceledException or TimeoutException => "the request timed out.",
        InvalidDataException data => data.Message,
        FileNotFoundException => "the staged update files are missing.",
        _ => exception.Message,
    };
}

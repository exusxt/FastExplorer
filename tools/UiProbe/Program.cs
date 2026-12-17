// Renders the shell without a user: runs the app's real startup (engine, view
// model, theme watcher), navigates to a generated sample folder, runs a copy job
// through the engine, then writes PNGs of the details and grid views.
//
// usage: dotnet run --project tools/UiProbe -- <output-dir> [dark|light|system] [set:value|call:name]
//
// set:/call: run against the live window before rendering (e.g. set:Transfers.IsShelfOpen=false).

using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FastExplorer.App;
using FastExplorer.App.Services;
using FastExplorer.App.ViewModels;
using FastExplorer.Core;
using Wpf.Ui.Appearance;

var output = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(Path.GetTempPath(), "FastExplorer.UiProbe");
var mode = (args.Length > 1 ? args[1] : "dark").ToLowerInvariant();
var actions = args.Skip(2).ToArray();
Directory.CreateDirectory(output);
var sample = CreateSampleTree(Path.Combine(output, "Sample"));
var exitCode = 0;

// WPF needs an STA thread with its own dispatcher. The probe owns that thread
// and pumps it by hand, so it can act between frames.
var thread = new Thread(() =>
{
    try
    {
        var probe = new Probe(output, mode, sample, actions);
        var ui = new Thread(probe.Run);
        ui.SetApartmentState(ApartmentState.STA);
        ui.IsBackground = true;
        ui.Start();
        probe.Drive();
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine(exception);
        exitCode = 1;
    }
});

thread.SetApartmentState(ApartmentState.STA);
thread.Start();
thread.Join();
return exitCode;

static string CreateSampleTree(string root)
{
    var target = Path.Combine(root, "sample");
    if (Directory.Exists(target))
    {
        Directory.Delete(target, recursive: true);
    }

    Directory.CreateDirectory(target);
    var many = Directory.CreateDirectory(Path.Combine(target, "many")).FullName;
    Directory.CreateDirectory(Path.Combine(target, "Projects", "FastExplorer"));

    var extensions = new[] { ".txt", ".md", ".png", ".json", ".cs", ".log", ".pdf", ".zip", ".csv", ".html" };
    for (var index = 0; index < 250; index++)
    {
        var path = Path.Combine(many, $"note-{index:000}{extensions[index % extensions.Length]}");
        File.WriteAllText(path, new string('x', 50 + index));
        File.SetLastWriteTime(path, DateTime.Now.AddMinutes(-index * 37));
    }

    File.WriteAllText(Path.Combine(target, "README.md"), "# Sample folder\n");
    File.WriteAllText(Path.Combine(target, "budget.csv"), "a,b,c\n1,2,3\n");
    File.WriteAllBytes(Path.Combine(target, "screenshot.png"), new byte[2048]);
    return target;
}

internal sealed class Probe(string output, string mode, string sample, string[] actions)
{
    private readonly ManualResetEventSlim _started = new();
    private MainWindow? _window;
    private MainViewModel? _model;

    /// <summary>
    /// Drives the real app. Startup runs exactly the way the shipped exe runs it
    /// (<c>Run()</c> on this thread), because anything less raises it twice: once
    /// by hand and once from WPF's queued startup job, which builds a second
    /// window and view model - both live, both writing, one on screen.
    /// </summary>
    public void Run()
    {
        // No theme call before the app exists: ApplicationThemeManager is
        // idempotent on its state, and App.xaml builds the Wpf.Ui dictionaries
        // from Theme="Dark". An early apply would record the state, the
        // attribute would still build dark dictionaries, and the later forced
        // apply would early-return - the dialog then rendered dark in a light
        // run. The forced mode is applied in TestStartup instead, once the
        // resources exist; "system" is exercised by the watcher during startup.
        var app = new App { LaunchArguments = [] };
        App.TestStartup = (_, window) =>
        {
            // SystemThemeWatcher re-applies the Windows theme when it attaches
            // (during startup), undoing the forced mode above - both "dark" and
            // "light" runs rendered light. Re-apply after startup so the forced
            // mode wins deterministically.
            if (mode != "system")
            {
                ApplicationThemeManager.Apply(mode == "light" ? ApplicationTheme.Light : ApplicationTheme.Dark);
            }

            _window = window;
            _model = (MainViewModel)window.DataContext;
            _started.Set();
        };

        // InitializeComponent loads App.xaml; Run() queues and runs startup, then
        // pumps messages until the window closes.
        app.InitializeComponent();
        app.Run();
    }

    /// <summary>Waits for startup, then drives the UI from here on.</summary>
    public void Drive()
    {
        if (!_started.Wait(TimeSpan.FromSeconds(30)) || _window is null || _model is null)
        {
            throw new InvalidOperationException("App startup did not create the window.");
        }

        var window = _window;
        var model = _model;
        OnUi(() => Console.WriteLine($"theme: {ApplicationThemeManager.GetAppTheme()}"));

        OnUi(() =>
        {
            // Render off-screen: this session has no interactive desktop.
            window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -6000;
            window.Top = -6000;

            foreach (var action in actions)
            {
                Apply(window, model, action);
            }

            model.Navigate(sample);
        });

        // Let the listing finish (it reads the folder on a worker thread).
        for (var step = 0; step < 15; step++)
        {
            Thread.Sleep(200);
            if (OnUi(() => model.FileList.Visible.Count) > 0)
            {
                break;
            }
        }

        OnUi(() =>
        {
            Console.WriteLine(
                $"listed: {model.FileList.Visible.Count} visible ({model.FileList.CountText}), title [{window.Title}]");

            // What the row template actually writes: a binding it cannot resolve
            // renders an empty cell while the list still reports its items.
            var listBox = FindDescendant<System.Windows.Controls.ListBox>(window);
            if (listBox is not null && listBox.Items.Count > 0)
            {
                listBox.UpdateLayout();
                var container = listBox.ItemContainerGenerator.ContainerFromIndex(0) as System.Windows.Controls.ListBoxItem;
                Console.WriteLine("row texts: " + CountTexts(container is null ? listBox : container, visual: true));
            }
        });

        // Context-menu smoke (regression for the crash where selecting a file
        // made RelayCommand throw from CanExecute). Synthetic input only reaches
        // a window inside the virtual screen, and only when ours is the window
        // on top at the cursor — so park onscreen, force foreground and retry
        // (another window stacking up mid-run swallows the click).
        OnUi(() =>
        {
            window.Left = 140;
            window.Top = 120;
        });
        Pump(TimeSpan.FromMilliseconds(300));

        var ctxItems = 0;
        for (var attempt = 0; attempt < 3 && ctxItems == 0; attempt++)
        {
            OnUi(() =>
            {
                window.Topmost = true;
                window.Activate();
                Native.SetForegroundWindow(new System.Windows.Interop.WindowInteropHelper(window).Handle);
            });
            Pump(TimeSpan.FromMilliseconds(350));
            OnUi(() =>
            {
                var lb = VisibleList(window);
                if (lb is null)
                {
                    return;
                }

                if (lb.Items.Count > 0)
                {
                    lb.SelectedIndex = 0; // mirrors FileEntry into the view model
                }

                var container = lb.ItemContainerGenerator.ContainerFromIndex(0) as System.Windows.Controls.ListBoxItem;
                if (container is null)
                {
                    return;
                }

                var screen = container.PointToScreen(new Point(container.ActualWidth / 2, container.ActualHeight / 2));
                Native.SetCursorPos((int)screen.X, (int)screen.Y);
                Native.MouseEvent(0x0008); // right down
                Native.MouseEvent(0x0010); // right up
            });
            Pump(TimeSpan.FromMilliseconds(600));
            OnUi(() =>
            {
                var lb = VisibleList(window);
                var menu = lb?.ContextMenu;
                if (menu is null || menu.Items.Count == 0)
                {
                    return;
                }

                ctxItems = menu.Items.Count;
                Console.WriteLine($"ctx: items={menu.Items.Count} open={menu.IsOpen} sel={lb!.SelectedItems.Count}");
                if (menu.IsOpen)
                {
                    menu.IsOpen = false;
                }
            });
        }

        if (ctxItems == 0)
        {
            Console.WriteLine("ctx: FAILED after retries");
        }

        Pump(TimeSpan.FromMilliseconds(300));

        // Marquee selection: press on empty ground, drag across the rows,
        // release — everything the band touched must be selected. Then a plain
        // click on empty ground must clear the selection again.
        var (startX, startY, overX, overY) = OnUi(() =>
        {
            var list = VisibleList(window);
            if (list is null || list.Items.Count == 0)
            {
                return (-1, -1, -1, -1);
            }

            var first = list.ItemContainerGenerator.ContainerFromIndex(0) as System.Windows.Controls.ListBoxItem;
            if (first is null)
            {
                return (-1, -1, -1, -1);
            }

            var over = first.PointToScreen(new Point(first.ActualWidth / 2, first.ActualHeight / 2));

            // Press below the last row (the floating shelf covers the very
            // bottom of the list, and a press there would hit the shelf).
            var last = list.ItemContainerGenerator.ContainerFromIndex(list.Items.Count - 1)
                       as System.Windows.Controls.ListBoxItem;
            var lastBottom = last is not null
                ? last.PointToScreen(new Point(0, last.ActualHeight)).Y
                : over.Y + 200;
            var listBottom = list.PointToScreen(new Point(0, list.ActualHeight)).Y;
            var emptyY = Math.Min(lastBottom + 50, listBottom - 16);
            return ((int)over.X, (int)emptyY, (int)over.X, (int)over.Y);
        });

        if (startX >= 0)
        {
            var layerOk = OnUi(() => VisibleList(window) is { } probe
                                      && System.Windows.Documents.AdornerLayer.GetAdornerLayer(probe) is not null);
            Console.WriteLine($"marquee: adornerLayer={layerOk}");

            // Press below the rows; retry with foreground forced (the same
            // z-order race as the context menu).
            var captured = false;
            for (var attempt = 0; attempt < 3 && !captured; attempt++)
            {
                OnUi(() =>
                {
                    window.Topmost = true;
                    window.Activate();
                    Native.SetForegroundWindow(new System.Windows.Interop.WindowInteropHelper(window).Handle);
                });
                Pump(TimeSpan.FromMilliseconds(300));
                Native.SetCursorPos(startX - 60, startY);
                Native.MouseEvent(0x0002); // left down
                Pump(TimeSpan.FromMilliseconds(180));
                captured = OnUi(() => VisibleList(window)?.IsMouseCaptured ?? false);
                if (!captured)
                {
                    Native.MouseEvent(0x0004); // stray up before retrying
                    Pump(TimeSpan.FromMilliseconds(200));
                }
            }

            Console.WriteLine($"marquee: pressed captured={captured}");
            if (captured)
            {
                Native.SetCursorPos(startX - 60, (startY + overY) / 2);
                Pump(TimeSpan.FromMilliseconds(150));
                Native.SetCursorPos(overX, overY); // drag up across the rows
                Pump(TimeSpan.FromMilliseconds(200));
                Native.MouseEvent(0x0004); // left up
                Pump(TimeSpan.FromMilliseconds(250));
                OnUi(() =>
                {
                    if (VisibleList(window) is { } list)
                    {
                        Console.WriteLine($"marquee: sel={list.SelectedItems.Count} of {list.Items.Count}");
                    }
                });

                // Plain click on empty ground clears the selection.
                Native.SetCursorPos(startX - 60, startY);
                Native.MouseEvent(0x0002);
                Pump(TimeSpan.FromMilliseconds(120));
                Native.MouseEvent(0x0004);
                Pump(TimeSpan.FromMilliseconds(250));
                OnUi(() =>
                {
                    if (VisibleList(window) is { } list)
                    {
                        Console.WriteLine($"marquee-clear: sel={list.SelectedItems.Count}");
                    }
                });
            }
            else
            {
                Console.WriteLine("marquee: FAILED to capture");
            }
        }
        else
        {
            Console.WriteLine("marquee: no container");
        }

        OnUi(() =>
        {
            window.Topmost = false;
            window.Left = -6000;
            window.Top = -6000;
        });
        Pump(TimeSpan.FromMilliseconds(300));

        // Regression checks for the reported UI defects (each prints one line).
        OnUi(() =>
        {
            Console.WriteLine("crumbs: " + string.Join("\\", model.SelectedTab!.Breadcrumbs.Select(c => c.Label)));

            // Shell paths (MTP device / CLSID folder) must return a real icon
            // and must not poison the shared folder-icon cache on failure.
            var shellIcon = FileIcons.GetIcon("::{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}", true);
            var fsFolderIcon = FileIcons.GetIcon(@"C:\Windows", true);
            bool IsEmptyIcon(System.Windows.Media.ImageSource image) =>
                image is System.Windows.Media.DrawingImage drawing && drawing.Drawing is null;
            Console.WriteLine($"icon-shell: shellEmpty={IsEmptyIcon(shellIcon)} fsEmpty={IsEmptyIcon(fsFolderIcon)}");
            if (IsEmptyIcon(shellIcon) || IsEmptyIcon(fsFolderIcon))
                throw new InvalidOperationException("shell/fs folder icon is empty");

            // MTP device/storage rows: semantic icons (phone / hard drive)
            // instead of a folder, driven by the path-shape classifier.
            const string devicePath = @"::{20D04FE0-DB22-11D2-883B-00105A183419}\\\?\usb#vid_2717&pid_32bb#7&1e3a8c95&0&0000#{6ac27878-a6fa-4155-ba85-f98f491d4f31}";
            var storagePath = devicePath + @"\SID-{10002,Internal Storage,256000000000}";
            var deviceRow = new FileEntry
            {
                Name = "Phone",
                FullPath = devicePath,
                IsDirectory = true,
                IsShell = true,
                IconKind = ShellIconKind.Device,
            };
            var storageRow = new FileEntry
            {
                Name = "Internal Storage",
                FullPath = storagePath,
                IsDirectory = true,
                IsShell = true,
                IconKind = ShellIconKind.Storage,
            };
            var folderIcon = FileIcons.GetIcon(@"C:\Windows", true);
            var deviceIconOk = !ReferenceEquals(deviceRow.Icon, folderIcon) && !IsEmptyIcon(deviceRow.Icon);
            var storageIconOk = !ReferenceEquals(storageRow.Icon, folderIcon) && !IsEmptyIcon(storageRow.Icon);
            var shapeDevice = ShellNamespace.IsMtpDevice(devicePath);
            var shapeStorage = ShellNamespace.ChildIconKind(devicePath, storagePath) == ShellIconKind.Storage;
            var shapeFolder = ShellNamespace.ChildIconKind(devicePath, devicePath + @"\DCIM") == ShellIconKind.None;
            var shapeClsid = !ShellNamespace.IsMtpDevice("::{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}");
            Console.WriteLine($"icon-mtp: device={deviceIconOk} storage={storageIconOk} shapeDevice={shapeDevice} "
                + $"shapeStorage={shapeStorage} shapeFolder={shapeFolder} shapeClsid={shapeClsid}");
            if (!deviceIconOk || !storageIconOk || !shapeDevice || !shapeStorage || !shapeFolder || !shapeClsid)
                throw new InvalidOperationException("MTP semantic icon classification failed");

            // Checksum verification keys on the RELEASE ASSET name (0.2.2
            // regression: it used the local staged name and never matched).
            var checkZip = Path.Combine(Path.GetTempPath(), "fe-chksum.zip");
            var checkPayload = new byte[2048];
            new Random(11).NextBytes(checkPayload);
            File.WriteAllBytes(checkZip, checkPayload);
            var checkHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(checkPayload)).ToLowerInvariant();
            var checkSums = $"{checkHash}  FastExplorer-9.9.9-win-x64.zip\n{checkHash}  FastExplorer-Setup-9.9.9.exe\n";
            FastExplorer.Core.Updates.UpdateInstaller.VerifyChecksum(checkSums, "FastExplorer-9.9.9-win-x64.zip", checkZip);
            var checkNoEntry = false;
            try
            {
                FastExplorer.Core.Updates.UpdateInstaller.VerifyChecksum(checkSums, "FastExplorer-9.9.9.zip", checkZip);
            }
            catch (InvalidDataException)
            {
                checkNoEntry = true; // the staged name must not match - that was the bug
            }

            File.WriteAllBytes(checkZip, new byte[2048]);
            var checkMismatch = false;
            try
            {
                FastExplorer.Core.Updates.UpdateInstaller.VerifyChecksum(checkSums, "FastExplorer-9.9.9-win-x64.zip", checkZip);
            }
            catch (InvalidDataException)
            {
                checkMismatch = true;
            }

            File.Delete(checkZip);
            Console.WriteLine($"checksum: pass=True noEntry={checkNoEntry} mismatch={checkMismatch}");
            if (!checkNoEntry || !checkMismatch)
                throw new InvalidOperationException("checksum verification contract failed");

            // Explorer-style address bar: a deep path collapses to first +
            // "…" + the tail; a wide bar shows every crumb again.
            model.Navigate(sample);
            var allCrumbs = model.SelectedTab!.Breadcrumbs.ToList();
            if (allCrumbs.Count < 3)
            {
                Console.WriteLine($"crumb-overflow: skipped (crumbs={allCrumbs.Count})");
            }
            else
            {
                model.UpdateVisibleCrumbs(160);
                var collapsedCrumbs = model.VisibleCrumbs.ToList();
                var hasOverflow = collapsedCrumbs.Any(c => c.Label == "\u2026");
                var keepsTail = collapsedCrumbs.Count > 0
                    && collapsedCrumbs[^1].Path == allCrumbs[^1].Path;
                model.UpdateVisibleCrumbs(4000);
                var expandedCrumbs = model.VisibleCrumbs.ToList();
                var fullAgain = expandedCrumbs.Count == allCrumbs.Count;
                Console.WriteLine($"crumb-overflow: crumbs={allCrumbs.Count} collapsed={collapsedCrumbs.Count} "
                    + $"overflow={hasOverflow} keepsTail={keepsTail} expanded={expandedCrumbs.Count} fullAgain={fullAgain}");
                if (!hasOverflow || !keepsTail || !fullAgain)
                    throw new InvalidOperationException("breadcrumb overflow collapse failed");
            }

            var crumbBar = window.FindName("CrumbsScroll") as FrameworkElement;
            model.UpdateVisibleCrumbs(crumbBar?.ActualWidth ?? 4000);

            var activeRail = model.KnownFolders.Concat(model.Drives).Concat(model.Pins)
                .Where(i => i.IsActive).Select(i => i.Label).ToArray();
            Console.WriteLine($"rail: active=[{string.Join(",", activeRail)}] path={model.SelectedTab.Path}");

            var tabBorder = FindElement<System.Windows.Controls.Border>(window, b =>
                b.DataContext is TabSession { IsSelected: true }
                && b.Background is SolidColorBrush { Color.A: > 0 });
            Console.WriteLine($"tabsel: highlight={tabBorder is not null} "
                + $"selectedCount={model.Tabs.Count(t => t.IsSelected)}");

            // Multi-selection must survive: adding a second row used to collapse
            // it back to one (two-way SelectedItem pushback).
            if (VisibleList(window) is { } list && list.Items.Count > 1)
            {
                list.SelectedIndex = 0;
                list.SelectedItems.Add(list.Items[1]);
                Console.WriteLine($"multi: sel={list.SelectedItems.Count} vm={model.SelectedTab.Selected?.Name}");
                list.SelectedIndex = -1;
            }

            // Close a tab through the real close button (its DataContext wiring).
            if (model.Tabs.Count == 1)
            {
                model.NewTab();
            }
            var before = model.Tabs.Count;
            var close = FindElement<System.Windows.Controls.Button>(window,
                b => b.ToolTip is string tip && tip.StartsWith("Close tab"));
            if (close is null)
            {
                Console.WriteLine("tabclose: button not found");
            }
            else
            {
                close.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Console.WriteLine($"tabclose: {before} -> {model.Tabs.Count}");
            }
        });

        // Settings must be reachable: open the dialog from the command, confirm
        // it is on screen with all options, then dismiss it through its Save
        // button (a full OnClick: a bare RaiseEvent skips the button's Command,
        // which is what a real click runs).
        OnUi(() => model.ShowSettingsCommand.Execute(null));
        Pump(TimeSpan.FromMilliseconds(900));
        OnUi(() =>
        {
            var dialog = FindElement<FrameworkElement>(window, f =>
                f.GetType().Name == "ContentDialog" && f.IsVisible && f.ActualHeight > 10);
            if (dialog is null)
            {
                Console.WriteLine("settings: dialog not found");
                return;
            }

            var boxes = 0;
            Collect(dialog, element =>
            {
                if (element is Wpf.Ui.Controls.ToggleSwitch)
                {
                    boxes++;
                }
            });
            var save = FindElement<System.Windows.Controls.Primitives.ButtonBase>(dialog,
                b => b.Content?.ToString() == "Save");
            Console.WriteLine($"settings: toggles={boxes} saveButton={save is not null}");
            Render(window, Path.Combine(output, $"settings-{mode}.png"));

            // UPDATES section: channel combo, check/install/version controls,
            // and a live check against the GitHub API. The repository has no
            // releases yet, so the honest answer is "none published" - the
            // point here is that the flow runs and reports, not a version.
            var combo = FindElement<System.Windows.Controls.ComboBox>(dialog, _ => true);
            var check = FindElement<System.Windows.Controls.Primitives.ButtonBase>(dialog,
                b => b.Content?.ToString() == "Check for updates");
            var versions = FindElement<System.Windows.Controls.Primitives.ButtonBase>(dialog,
                b => b.Content?.ToString() == "All versions…");
            var installed = FindElement<FrameworkElement>(dialog,
                e => e is System.Windows.Controls.TextBlock t && t.Text.StartsWith("Installed ", StringComparison.Ordinal));
            Console.WriteLine($"updates: channel={model.Updates.Channel} combo={combo is not null} "
                + $"check={check is not null} versions={versions is not null} installed={installed is not null}");

            void ClickElement(System.Windows.Controls.Primitives.ButtonBase button) =>
                button.GetType().GetMethod("OnClick",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                    null, Type.EmptyTypes, null)?.Invoke(button, null);

            if (check is not null)
            {
                ClickElement(check);
                for (var attempt = 0; attempt < 50; attempt++)
                {
                    if (!model.Updates.StatusText.StartsWith("Checking", StringComparison.Ordinal))
                    {
                        break;
                    }

                    Pump(TimeSpan.FromMilliseconds(200));
                }

                Console.WriteLine($"updates-check: status={model.Updates.StatusText} "
                    + $"latest={model.Updates.Latest?.Version ?? "-"}");
            }

            // The build carries its channel (Directory.Build.props) so a beta
            // install defaults the updater to Beta instead of "stable".
            var baked = FastExplorer.Core.Updates.AppVersion.ReleaseChannel;
            Console.WriteLine($"channel-baked: {baked}"
                + (baked == FastExplorer.Core.Updates.UpdateChannel.Beta ? string.Empty : " FAILED"));

            // Switching channel must fetch the newest release of that channel.
            if (combo is not null)
            {
                OnUi(() => combo.SelectedIndex = 1);
                for (var attempt = 0; attempt < 50; attempt++)
                {
                    if (!model.Updates.StatusText.StartsWith("Checking", StringComparison.Ordinal))
                    {
                        break;
                    }

                    Pump(TimeSpan.FromMilliseconds(200));
                }

                Console.WriteLine($"updates-switch: channel={model.Updates.Channel} "
                    + $"status={model.Updates.StatusText}");
            }

            // No releases yet: the versions list must say so instead of
            // showing an empty panel. With releases it appears inline inside
            // this dialog (a second modal would fight over the same host).
            if (versions is not null)
            {
                ClickElement(versions);
                for (var attempt = 0; attempt < 50; attempt++)
                {
                    if (!model.Updates.StatusText.StartsWith("Loading", StringComparison.Ordinal))
                    {
                        break;
                    }

                    Pump(TimeSpan.FromMilliseconds(200));
                }

                var inline = FindElement<FrameworkElement>(dialog,
                    e => e.GetType().Name == "UpdateVersionsView");
                Console.WriteLine($"updates-versions: count={model.Updates.Versions.Count} "
                    + $"visible={model.Updates.IsVersionsVisible} inline={inline is not null} "
                    + $"status={model.Updates.StatusText}");

                // Capture the UPDATES card itself (it sits below the fold).
                var scroller = FindElement<System.Windows.Controls.ScrollViewer>(dialog,
                    s => s.Content is FastExplorer.App.Views.SettingsView);
                if (scroller is null)
                {
                    Console.WriteLine("settings-scroll: outer scroller not found");
                }
                else
                {
                    scroller.UpdateLayout();
                    scroller.ScrollToVerticalOffset(double.MaxValue);
                    scroller.UpdateLayout();
                    Pump(TimeSpan.FromMilliseconds(300));
                    Console.WriteLine($"settings-scroll: h={scroller.ScrollableHeight} at={scroller.VerticalOffset}");
                }

                Render(window, Path.Combine(output, $"settings-updates-{mode}.png"));

                // Hide again so the settings dialog is back to its compact
                // form when Save is clicked below.
                if (model.Updates.IsVersionsVisible)
                {
                    ClickElement(versions);
                    Pump(TimeSpan.FromMilliseconds(300));
                }
            }

            if (save is not null)
            {
                var onClick = save.GetType().GetMethod("OnClick",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                    null, Type.EmptyTypes, null);
                onClick?.Invoke(save, null);
            }
        });
        Pump(TimeSpan.FromMilliseconds(1200));
        OnUi(() =>
        {
            var gone = FindElement<FrameworkElement>(window, f =>
                f.GetType().Name == "ContentDialog" && f.IsVisible && f.ActualHeight > 10);
            Console.WriteLine($"settings: closed={gone is null}");
        });

        // Rail highlight while navigating inside one tab (the old code only
        // recomputed it on tab switch, so the rail went stale on every folder
        // opened from the rail itself).
        var home = OnUi(() => model.KnownFolders.FirstOrDefault(f => f.Label == "Home"));
        if (home is not null)
        {
            OnUi(() => model.Navigate(home.Path));
            Pump(TimeSpan.FromMilliseconds(800));
            var lit = OnUi(() => model.KnownFolders.Concat(model.Drives).Concat(model.Pins)
                .Where(i => i.IsActive).Select(i => i.Label).ToArray());
            Console.WriteLine($"rail2: active=[{string.Join(",", lit)}] after navigate to {home.Label}");

            OnUi(() => model.Navigate(sample));
            for (var attempt = 0; attempt < 30; attempt++)
            {
                Pump(TimeSpan.FromMilliseconds(200));
                if (OnUi(() => model.FileList.Visible.Count) > 0)
                {
                    break;
                }
            }
        }

        // This PC must list the drives instead of an empty page.
        OnUi(() => model.GoThisPc());
        Pump(TimeSpan.FromMilliseconds(700));
        OnUi(() =>
        {
            var drives = model.FileList.Visible.Take(6).Select(e => $"{e.Name} [{e.TypeText}]").ToArray();
            Console.WriteLine($"thispc: count={model.FileList.Visible.Count} [{string.Join(", ", drives)}]");
            var drive = model.FileList.Visible.FirstOrDefault();
            Console.WriteLine($"thispc-size: {drive?.Name} size={drive?.SizeText} free={drive?.ModifiedText}");
            Render(window, Path.Combine(output, $"thispc-{mode}.png"));
        });
        OnUi(() => model.Navigate(sample));
        for (var attempt = 0; attempt < 30; attempt++)
        {
            Pump(TimeSpan.FromMilliseconds(200));
            if (OnUi(() => model.FileList.Visible.Count) > 0)
            {
                break;
            }
        }

        // The shelf is a notification: closed with no job, opened by Enqueue.
        var openBefore = OnUi(() => model.Transfers.IsShelfOpen);
        // Back must re-list: breadcrumbs and rows have to agree afterwards.
        OnUi(() => model.Navigate(Path.Combine(sample, "many")));
        for (var attempt = 0; attempt < 30; attempt++)
        {
            Pump(TimeSpan.FromMilliseconds(200));
            if (OnUi(() => model.FileList.Visible.Count) >= 250)
            {
                break;
            }
        }

        OnUi(() => model.BackCommand.Execute(null));
        for (var attempt = 0; attempt < 30; attempt++)
        {
            Pump(TimeSpan.FromMilliseconds(200));
            if (OnUi(() => model.FileList.Visible.Any(e => e.Name == "many")))
            {
                break;
            }
        }
        OnUi(() =>
        {
            var manyVisible = model.FileList.Visible.Any(e => e.Name == "many");
            var crumbs = string.Join("\\", model.SelectedTab?.Breadcrumbs.Select(b => b.Label) ?? []);
            Console.WriteLine($"back: path={model.SelectedTab?.Path} manyVisible={manyVisible} crumbs={crumbs}");
        });

        // Context menu contract: plain Copy for any selection, Paste only for a
        // folder (blank space already pastes into the current folder).
        var menuMethod = typeof(FastExplorer.App.Views.FileListView).GetMethod(
            "BuildMenu", BindingFlags.NonPublic | BindingFlags.Static);
        OnUi(() =>
        {
            static string[] Headers(object? menu) => ((System.Windows.Controls.ContextMenu)menu!).Items
                .OfType<System.Windows.Controls.MenuItem>()
                .Select(m => m.Header?.ToString() ?? string.Empty)
                .ToArray();

            var file = model.FileList.Visible.First(e => !e.IsDirectory);
            var folder = model.FileList.Visible.First(e => e.IsDirectory);
            var fileMenu = Headers(menuMethod!.Invoke(null, [new[] { file }, model]));
            var folderMenu = Headers(menuMethod.Invoke(null, [new[] { folder }, model]));
            var blankMenu = Headers(menuMethod.Invoke(null, [Array.Empty<FileEntry>(), model]));
            Console.WriteLine($"menu: copyOnFile={fileMenu.Contains("Copy")} "
                + $"pasteOnFile={fileMenu.Contains("Paste")} "
                + $"pasteOnFolder={folderMenu.Contains("Paste")} "
                + $"pasteOnBlank={blankMenu.Contains("Paste")} "
                + $"openInTabFolder={folderMenu.Contains("Open in new tab")} "
                + $"openInTabFile={fileMenu.Contains("Open in new tab")}");
        });

        // The address bar: named path box (click/Ctrl+L switches to it) and the
        // commit handler, which navigates valid paths and rejects others.
        OnUi(() =>
        {
            var pathBox = window.FindName("PathBox") as System.Windows.Controls.TextBox;
            var crumbs = window.FindName("CrumbsScroll");
            var ctrlL = window.InputBindings.OfType<KeyBinding>()
                .Any(kb => kb.Key == Key.L && kb.Modifiers == ModifierKeys.Control);
            Console.WriteLine($"pathbar: box={(pathBox is null ? "missing" : "ok")} "
                + $"crumbs={(crumbs is null ? "missing" : "ok")} ctrlL={ctrlL}");
        });
        var pathTarget = OnUi(() =>
        {
            var before = model.SelectedTab?.Path;
            model.NavigateToPathText("C:\\definitely\\not\\here");
            var rejected = model.StatusText.Contains("not a valid");
            model.NavigateToPathText(before ?? string.Empty);
            var restored = model.SelectedTab?.Path == before;
            return $"rejectInvalid={rejected} restored={restored}";
        });
        Console.WriteLine($"pathedit: {pathTarget}");

        // "Open in new tab" from the menu actually opens and selects the tab.
        var openInTab = OnUi(() =>
        {
            var folder = model.FileList.Visible.First(e => e.IsDirectory);
            var before = model.Tabs.Count;
            model.OpenInTabCommand.Execute(folder);
            var opened = model.Tabs.Count == before + 1 && model.SelectedTab?.Path == folder.FullPath;
            model.CloseCurrentTab();
            return $"opened={opened} tabs={model.Tabs.Count} (was {before})";
        });
        Console.WriteLine($"openintab: {openInTab}");

        // Search stays in this tab: typing filters the rows instantly (the
        // fast path worth keeping), wildcards like *.ps1 work, an optional
        // checkbox walks subfolders, and a banner marks the rows as results.
        var searchTabsBefore = OnUi(() => model.Tabs.Count);

        bool TypeSearch(string text) => OnUi(() =>
        {
            var box = FindElement<System.Windows.Controls.TextBox>(window, b => b.Name == "SearchBox");
            if (box is null)
            {
                return false;
            }

            box.Text = text; // TextChanged -> OnSearchChanged
            return true;
        });

        // Invokes the protected OnClick: what a real mouse click runs (it also
        // executes the element's Command, which RaiseEvent(Click) skips).
        void ClickUi(object element) => OnUi(() =>
        {
            var onClick = typeof(System.Windows.Controls.Primitives.ButtonBase).GetMethod("OnClick",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            onClick?.Invoke(element, null);
        });

        TypeSearch("budget");
        Pump(TimeSpan.FromMilliseconds(400));
        OnUi(() =>
        {
            var visible = model.FileList.Visible.Select(e => e.Name).ToList();
            Console.WriteLine($"search: tabs={model.Tabs.Count} (was {searchTabsBefore}) "
                + $"banner={model.SelectedTab?.IsSearchVisible} visible=[{string.Join(", ", visible)}] "
                + $"status={model.StatusText}");
        });
        OnUi(() => Render(window, Path.Combine(output, $"search-{mode}.png")));

        // Enter must not open a tab either - the new-tab search is gone.
        OnUi(() =>
        {
            var box = FindElement<System.Windows.Controls.TextBox>(window, b => b.Name == "SearchBox");
            if (box is not null)
            {
                var source = PresentationSource.FromVisual(window);
                box.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Enter)
                {
                    RoutedEvent = Keyboard.KeyDownEvent,
                });
            }
        });
        Pump(TimeSpan.FromMilliseconds(400));
        Console.WriteLine($"search-enter: tabs={OnUi(() => model.Tabs.Count)}");

        // Wildcards: *.csv keeps budget.csv and drops README.md.
        TypeSearch("*.csv");
        Pump(TimeSpan.FromMilliseconds(400));
        OnUi(() =>
        {
            var visible = model.FileList.Visible.Select(e => e.Name).ToList();
            Console.WriteLine($"wildcard: visible=[{string.Join(", ", visible)}] "
                + $"onlyCsv={visible.Count > 0 && visible.All(n => n.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))} "
                + $"hasReadme={visible.Any(n => n.StartsWith("README", StringComparison.OrdinalIgnoreCase))}");
        });

        // Subfolders, optional: "nested" matches nothing in the folder itself...
        var nestedPath = Path.Combine(sample, "sub", "nested.csv");
        OnUi(() => Directory.CreateDirectory(Path.GetDirectoryName(nestedPath)!));
        File.WriteAllText(nestedPath, "deep\n");
        TypeSearch("nested");
        Pump(TimeSpan.FromMilliseconds(400));
        var rowsBeforeToggle = OnUi(() => model.FileList.Visible.Count);

        // ...and the checkbox walks into sample/sub to find it.
        OnUi(() =>
        {
            var box = FindElement<System.Windows.Controls.CheckBox>(window,
                c => c.Content?.ToString() == "Search subfolders");
            if (box is null)
            {
                Console.WriteLine("subfolder: NO CHECKBOX");
                return;
            }

            ClickUi(box);
        });
        var subFound = false;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            Pump(TimeSpan.FromMilliseconds(200));
            subFound = OnUi(() => model.FileList.Visible.Any(e => e.Name == "nested.csv"));
            if (subFound)
            {
                break;
            }
        }

        OnUi(() => Console.WriteLine($"subfolder: rowsBefore={rowsBeforeToggle} found={subFound} "
            + $"isResults={model.SelectedTab?.IsSearchResults} status={model.StatusText}"));

        // The banner's ✕ clears query, results and the walk (the checkbox
        // preference itself is kept for the next search in this tab).
        OnUi(() =>
        {
            var clear = FindElement<System.Windows.Controls.Button>(window,
                b => b.Content?.ToString() == "✕" && b.IsVisible);
            if (clear is null)
            {
                Console.WriteLine("clear: NO BUTTON");
                return;
            }

            ClickUi(clear);
        });
        Pump(TimeSpan.FromMilliseconds(400));
        OnUi(() =>
        {
            var visible = model.FileList.Visible.Select(e => e.Name).ToList();
            Console.WriteLine($"clear: banner={model.SelectedTab?.IsSearchVisible} rows={visible.Count} "
                + $"subfolders={model.SelectedTab?.SearchSubfolders} hasMany={visible.Contains("many")} "
                + $"status={model.StatusText}");
        });

        var job = OnUi(() => model.Transfers.Enqueue("copy",
            [Path.Combine(sample, "many")],
            Path.Combine(sample, "copied"),
            model.Settings));
        var openAfter = OnUi(() => model.Transfers.IsShelfOpen);
        Console.WriteLine($"job: {job?.Id ?? "none"} shelf0: open={openBefore} -> open={openAfter}");

        Thread.Sleep(3000);
        OnUi(() =>
        {
            var active = job is not null && job.IsActive;
            Console.WriteLine($"shelf: {model.Transfers.ShelfSummary} active={active} state={job?.State} msg={job?.Message}");
        });

        // The shelf must be dismissible from its own header.
        OnUi(() =>
        {
            var openBefore = model.Transfers.IsShelfOpen;
            model.Transfers.CloseShelfCommand.Execute(null);
            Console.WriteLine($"shelf-close: open={openBefore} -> {model.Transfers.IsShelfOpen}");
        });

        // Re-open for the renders: the finished job row is part of the picture.
        OnUi(() => model.Transfers.IsShelfOpen = true);

        // Details view, then the grid, then back: the renders below must not
        // leave the view mode (and the in-memory settings) flipped. Settings
        // persist the last mode, so pin it before the first render.
        OnUi(() =>
        {
            if (model.SelectedTab?.ViewMode != "details")
            {
                model.ToggleViewCommand.Execute(null);
            }
        });
        Thread.Sleep(400);
        OnUi(() => Render(window, Path.Combine(output, $"details-{mode}.png")));
        OnUi(() => model.ToggleViewCommand.Execute(null));
        Thread.Sleep(800);
        OnUi(() => Render(window, Path.Combine(output, $"grid-{mode}.png")));
        OnUi(() => model.ToggleViewCommand.Execute(null));
        Thread.Sleep(400);
        OnUi(() => Render(window, Path.Combine(output, $"details-{mode}.png")));
        // Overwrite gate: overwrite defaults off, pasting onto existing items
        // asks first, two conflicts propose "Replace all" / "Skip all", Cancel
        // starts nothing, and skips show up in the finished message instead of
        // a bare "Done".
        Console.WriteLine($"overwrite-default: {new Settings().OverwriteExisting}");

        // Local helpers: the dialog is awaited inside an async command, so each
        // step must wait for the previous one to finish - AsyncRelayCommand
        // silently drops a second Execute while the first is still running.
        Wpf.Ui.Controls.ContentDialog? FindConflictDialog()
        {
            for (var attempt = 0; attempt < 40; attempt++)
            {
                var found = OnUi(() => FindElement<FrameworkElement>(window,
                    f => f.GetType().Name == "ContentDialog" && f.IsVisible && f.ActualHeight > 10)
                    as Wpf.Ui.Controls.ContentDialog);
                if (found is not null)
                {
                    return found;
                }

                Pump(TimeSpan.FromMilliseconds(200));
            }

            return null;
        }

        void ClickConflict(string text)
        {
            var dialog = FindConflictDialog();
            if (dialog is null)
            {
                Console.WriteLine($"conflict-click {text}: NO DIALOG");
                return;
            }

            OnUi(() =>
            {
                var button = FindElement<System.Windows.Controls.Primitives.ButtonBase>(dialog,
                    b => b.Content?.ToString() == text);
                if (button is null)
                {
                    Console.WriteLine($"conflict-click {text}: NO BUTTON");
                    return;
                }

                // Invoke the protected OnClick: that is what a real mouse click
                // runs - it raises Click AND executes the button's Command.
                // RaiseEvent(Click) alone skips the command, which is why the
                // dialog used to stay open and later ShowAsync calls returned
                // None (host still busy).
                var onClick = typeof(System.Windows.Controls.Primitives.ButtonBase).GetMethod("OnClick",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                onClick?.Invoke(button, null);
                Console.WriteLine($"[probe] clicked {text} at {DateTime.Now:HH:mm:ss.fff} "
                    + $"cmd={button.Command?.GetType().Name ?? "none"}");
            });
        }

        void WaitConflictGone()
        {
            var gone = false;
            for (var attempt = 0; attempt < 40; attempt++)
            {
                gone = OnUi(() => FindElement<FrameworkElement>(window,
                    f => f.GetType().Name == "ContentDialog" && f.IsVisible) is null);
                if (gone)
                {
                    break;
                }

                Pump(TimeSpan.FromMilliseconds(200));
            }

            if (!gone)
            {
                Console.WriteLine("conflict-gone: TIMEOUT dialog still open");
            }

            // Let the ShowAsync continuation finish: the next Execute would be
            // dropped while this one is still running.
            Pump(TimeSpan.FromMilliseconds(400));
        }

        void WaitStatus(string fragment)
        {
            for (var attempt = 0; attempt < 40; attempt++)
            {
                if (OnUi(() => model.StatusText.Contains(fragment, StringComparison.Ordinal)))
                {
                    break;
                }

                Pump(TimeSpan.FromMilliseconds(200));
            }
        }

        void WaitNewJob(int previousCount)
        {
            for (var attempt = 0; attempt < 40; attempt++)
            {
                if (OnUi(() => model.Transfers.Jobs.Count > previousCount))
                {
                    break;
                }

                Pump(TimeSpan.FromMilliseconds(200));
            }

            for (var attempt = 0; attempt < 60; attempt++)
            {
                if (OnUi(() => model.Transfers.Jobs[0].IsActive == false))
                {
                    break;
                }

                Pump(TimeSpan.FromMilliseconds(200));
            }
        }

        var conflictDest = Path.Combine(sample, "conflict");
        var conflictFiles = new[] { Path.Combine(sample, "budget.csv"), Path.Combine(sample, "README.md") };
        OnUi(() =>
        {
            Directory.CreateDirectory(conflictDest);
            // Pin the clipboard so Paste cannot pick up whatever the session
            // holds; this first copy is also the no-conflict reference run.
            FileOperations.CopyFiles(conflictFiles);
            model.Transfers.Enqueue("copy", conflictFiles, conflictDest, model.Settings);
        });
        for (var attempt = 0; attempt < 40 && !File.Exists(Path.Combine(conflictDest, "budget.csv")); attempt++)
        {
            Pump(TimeSpan.FromMilliseconds(200));
        }

        var jobsBefore = OnUi(() => model.Transfers.Jobs.Count);
        Console.WriteLine($"[probe] paste1 at {DateTime.Now:HH:mm:ss.fff}");

        // Paste over the copies: two conflicts, so the dialog proposes all.
        OnUi(() => model.PasteCommand.Execute(conflictDest));
        var conflictDialog = FindConflictDialog();
        if (conflictDialog is null)
        {
            Console.WriteLine("conflict-dialog: NOT SHOWN");
        }
        else
        {
            OnUi(() =>
            {
                var primary = FindElement<System.Windows.Controls.Primitives.ButtonBase>(conflictDialog,
                    b => b.Content?.ToString() == "Replace all");
                var secondary = FindElement<System.Windows.Controls.Primitives.ButtonBase>(conflictDialog,
                    b => b.Content?.ToString() == "Skip all");
                var cancel = FindElement<System.Windows.Controls.Primitives.ButtonBase>(conflictDialog,
                    b => b.Content?.ToString() == "Cancel");
                Console.WriteLine($"conflict-dialog: title={conflictDialog.Title} "
                    + $"replaceAll={primary is not null} skipAll={secondary is not null} cancel={cancel is not null}");
            });

            ClickConflict("Cancel");
            WaitConflictGone();
            Console.WriteLine($"[probe] gone+waited at {DateTime.Now:HH:mm:ss.fff} status={OnUi(() => model.StatusText)}");
            WaitStatus("Transfer cancelled");
            var noJob = OnUi(() => model.Transfers.Jobs.Count == jobsBefore);
            var status = OnUi(() => model.StatusText);
            Console.WriteLine($"conflict-cancel: noNewJob={noJob} status={status}");
        }

        // Skip all: the job runs with overwrite off and reports the skips.
        var jobsAfterCancel = OnUi(() => model.Transfers.Jobs.Count);
        Console.WriteLine($"[probe] paste2 at {DateTime.Now:HH:mm:ss.fff}");
        OnUi(() => model.PasteCommand.Execute(conflictDest));
        ClickConflict("Skip all");
        WaitConflictGone();
        WaitNewJob(jobsAfterCancel);
        OnUi(() =>
        {
            var job = model.Transfers.Jobs[0];
            Console.WriteLine($"conflict-skip: jobs={model.Transfers.Jobs.Count} state={job.State} "
                + $"skipped={job.Skipped} msg={job.Message}");
        });

        // Replace all: the same paste now overwrites, nothing skipped.
        var jobsAfterSkip = OnUi(() => model.Transfers.Jobs.Count);
        Console.WriteLine($"[probe] paste3 at {DateTime.Now:HH:mm:ss.fff}");
        OnUi(() => model.PasteCommand.Execute(conflictDest));
        ClickConflict("Replace all");
        WaitConflictGone();
        WaitNewJob(jobsAfterSkip);
        OnUi(() =>
        {
            var job = model.Transfers.Jobs[0];
            Console.WriteLine($"conflict-replace: jobs={model.Transfers.Jobs.Count} state={job.State} "
                + $"skipped={job.Skipped} msg={job.Message}");
        });

        OnUi(() => Console.WriteLine($"engine: {model.Transfers.EngineAvailable} ({model.Transfers.EnginePath})"));

        // -------------------------------------------------- drive watch --
        // A drive that appears or disappears must show up on This PC without
        // a manual refresh: subst is a real volume arrival/removal, caught by
        // WM_DEVICECHANGE and by the 2 s readiness poll.
        void RunCmd(string arguments)
        {
            var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "cmd.exe", "/c " + arguments) { UseShellExecute = false });
            process?.WaitForExit(15000);
        }

        var substLetter = new[] { "X:", "Y:", "Q:", "W:" }
            .FirstOrDefault(letter => !Directory.Exists(letter + "\\")) ?? "X:";
        var substDir = Path.Combine(Path.GetTempPath(), "fe-subst");
        Directory.CreateDirectory(substDir);
        OnUi(() => model.GoThisPc());
        Pump(TimeSpan.FromMilliseconds(500));

        RunCmd($"subst {substLetter} \"{substDir}\"");
        var driveAppeared = false;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            Pump(TimeSpan.FromMilliseconds(250));
            if (OnUi(() => model.FileList.Visible.Any(e =>
                    e.FullPath.StartsWith(substLetter, StringComparison.OrdinalIgnoreCase))))
            {
                driveAppeared = true;
                break;
            }
        }

        Console.WriteLine($"drivewatch-appear: letter={substLetter} found={driveAppeared}");

        RunCmd($"subst {substLetter} /d");
        var driveRemoved = false;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            Pump(TimeSpan.FromMilliseconds(250));
            if (OnUi(() => !model.FileList.Visible.Any(e =>
                    e.FullPath.StartsWith(substLetter, StringComparison.OrdinalIgnoreCase))))
            {
                driveRemoved = true;
                break;
            }
        }

        Console.WriteLine($"drivewatch-remove: found={driveRemoved}");
        Directory.Delete(substDir, true);

        // -------------------------------------------------- shell paths --
        // A CLSID folder exercises exactly the path handling MTP devices use:
        // shell listing, resolved breadcrumb labels, and a paste that must go
        // through IFileOperation because the engine cannot read ::-paths.
        var desktopClsid = "::{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}";
        var desktopDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var shellProbeFile = Path.Combine(desktopDirectory, "__fe_shell_probe.txt");
        File.WriteAllText(shellProbeFile, "shell probe");

        OnUi(() => model.Navigate(desktopClsid));
        for (var attempt = 0; attempt < 30; attempt++)
        {
            Pump(TimeSpan.FromMilliseconds(200));
            if (OnUi(() => model.FileList.Visible.Count > 0))
            {
                break;
            }
        }

        OnUi(() =>
        {
            var present = model.FileList.Visible.Any(e => e.Name == "__fe_shell_probe.txt");
            var crumbs = string.Join("\\", model.SelectedTab?.Breadcrumbs.Select(c => c.Label) ?? []);
            Console.WriteLine($"shellnav: rows={model.FileList.Visible.Count} fileVisible={present} "
                + $"crumbs={crumbs} path={model.SelectedTab?.Path} error={model.SelectedTab?.Error}");
        });

        // Address bar on a device chain: raw ::-chains, \\"\\?\\usb#…" ids
        // and bare GUID levels must never surface; "SID-{…,Internal Storage,…}"
        // must prettify. Synthetic chain - no hardware needed.
        var mtpChain = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"
            + "\\\\?\\usb#vid_05ac&pid_12a8&mi_00#0#{6ac27878-a6fa-4155-ba85-f98f491d4f33}"
            + "\\SID-{10002,Internal Storage,256000000000}\\{0000160A-0000-0000-0A16-000000000000}";
        var mtpCrumbs = FastExplorer.Core.FileSystemService.Breadcrumbs(mtpChain);
        var rawLabels = mtpCrumbs.Where(c =>
                c.Label.Contains("::", StringComparison.Ordinal)
                || c.Label.Contains(@"\\\?\", StringComparison.Ordinal)
                || c.Label.Contains('#')
                || (c.Label.Length >= 38 && c.Label[0] == '{'))
            .Select(c => c.Label)
            .ToList();
        var storageCrumb = mtpCrumbs.Any(c => c.Label == "Internal Storage");
        Console.WriteLine($"crumb-mtp: count={mtpCrumbs.Count} storage={storageCrumb} raw={rawLabels.Count} "
            + $"labels=[{string.Join(" | ", mtpCrumbs.Select(c => c.Label))}]"
            + (storageCrumb && rawLabels.Count == 0 ? string.Empty : " FAILED"));

        var shellPasteSource = Path.Combine(sample, "budget.csv");
        OnUi(() => FileOperations.CopyFiles([shellPasteSource]));
        var jobsBeforeShell = OnUi(() => model.Transfers.Jobs.Count);
        OnUi(() => model.PasteCommand.Execute(null));
        WaitNewJob(jobsBeforeShell);
        OnUi(() =>
        {
            var job = model.Transfers.Jobs[0];
            Console.WriteLine($"shellpaste: state={job.State} isShell={job.IsShell} "
                + $"skipped={job.Skipped} msg={job.Message} err={job.RecentErrors.FirstOrDefault()}");
        });
        var shellPasteFile = Path.Combine(desktopDirectory, "budget.csv");
        Console.WriteLine($"shellpaste-file: exists={File.Exists(shellPasteFile)}");
        if (File.Exists(shellPasteFile))
        {
            File.Delete(shellPasteFile);
        }

        if (File.Exists(shellProbeFile))
        {
            File.Delete(shellProbeFile);
        }

        // Close the window instead of calling Application.Shutdown(): that is
        // the path a user takes, and it avoids Application.DoShutdown's
        // InternalClose re-entry (a second VerifyNotClosing on the same window,
        // which throws while the window is still listed). ShutdownMode is
        // OnLastWindowClose, so Run() returns once the window is gone.
        OnUi(() => window.Close());
    }

    private void OnUi(Action action) => _window!.Dispatcher.Invoke(action);

    private static string CountTexts(DependencyObject node, bool visual = false)
    {
        var texts = new List<string>();
        void Walk(DependencyObject current)
        {
            if (current is System.Windows.Controls.TextBlock block)
            {
                texts.Add("'" + block.Text + "'");
            }

            if (current is System.Windows.Controls.ContentPresenter presenter && presenter.Content is string literal)
            {
                texts.Add("[" + literal + "]");
            }

            if (visual && current is System.Windows.Media.Visual visualNode && current is not System.Windows.Controls.TextBlock)
            {
                var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(visualNode);
                for (var index = 0; index < count; index++)
                {
                    Walk(System.Windows.Media.VisualTreeHelper.GetChild(visualNode, index));
                }

                return;
            }

            foreach (var child in LogicalTreeHelper.GetChildren(current))
            {
                if (child is DependencyObject dependency)
                {
                    Walk(dependency);
                }
            }
        }

        Walk(node);
        return texts.Count + ": " + string.Join(",", texts.Take(12));
    }

    /// <summary>The visible file list (details or grid), whichever is on screen.</summary>
    private static System.Windows.Controls.ListBox? VisibleList(DependencyObject node)
    {
        if (node is System.Windows.Controls.ListBox { Visibility: Visibility.Visible, Items.Count: > 0 } list)
        {
            return list;
        }

        foreach (var child in LogicalTreeHelper.GetChildren(node))
        {
            if (child is DependencyObject dependency && VisibleList(dependency) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static void Collect(DependencyObject node, Action<DependencyObject> visit)
    {
        visit(node);
        if (node is Visual visual)
        {
            var count = VisualTreeHelper.GetChildrenCount(visual);
            for (var index = 0; index < count; index++)
            {
                Collect(VisualTreeHelper.GetChild(visual, index), visit);
            }

            return;
        }

        foreach (var child in LogicalTreeHelper.GetChildren(node))
        {
            if (child is DependencyObject dependency)
            {
                Collect(dependency, visit);
            }
        }
    }

    private static T? FindElement<T>(DependencyObject node, Func<T, bool> predicate) where T : DependencyObject
    {
        if (node is T match && predicate(match))
        {
            return match;
        }

        // Template content (tab close buttons) is reachable through the visual
        // tree; plain logical children stop at ContentPresenter boundaries.
        if (node is System.Windows.Media.Visual visual)
        {
            var count = VisualTreeHelper.GetChildrenCount(visual);
            if (count > 0)
            {
                for (var index = 0; index < count; index++)
                {
                    if (FindElement(VisualTreeHelper.GetChild(visual, index), predicate) is { } found)
                    {
                        return found;
                    }
                }

                return null;
            }
        }

        foreach (var child in LogicalTreeHelper.GetChildren(node))
        {
            if (child is DependencyObject dependency && FindElement(dependency, predicate) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static T? FindDescendant<T>(DependencyObject node) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(node))
        {
            if (child is T match)
            {
                return match;
            }
            if (child is DependencyObject dependency && FindDescendant<T>(dependency) is { } found)
            {
                return found;
            }
        }
        return null;
    }

    private T OnUi<T>(Func<T> read) => _window!.Dispatcher.Invoke(read);

    /// <summary>"set:Path.Property=value" or "call:Method".</summary>
    private static void Apply(Window window, MainViewModel model, string action)
    {
        var parts = action.Split(':', 2);
        if (parts.Length != 2)
        {
            return;
        }

        object target = model;
        var path = parts[1];
        if (path.StartsWith("Window.", StringComparison.Ordinal))
        {
            target = window;
            path = path[7..];
        }

        var segments = path.Split('.');
        for (var index = 0; index < segments.Length - 1; index++)
        {
            target = target.GetType().GetProperty(segments[index])?.GetValue(target) ?? target;
        }

        var leaf = segments[^1];
        if (parts[0] == "call")
        {
            var method = target.GetType().GetMethod(leaf, BindingFlags.Instance | BindingFlags.Public);
            var parameter = method is { } m && m.GetParameters()[0].ParameterType == typeof(string) ? "all" : null;
            method?.Invoke(target, parameter is null ? null : [parameter]);
            return;
        }

        var assignment = leaf.Split('=', 2);
        if (assignment.Length != 2)
        {
            return;
        }

        var property = target.GetType().GetProperty(assignment[0]);
        var value = Convert.ChangeType(assignment[1], property!.PropertyType);
        property.SetValue(target, value);
    }

    /// <summary>
    /// Keeps WPF's own queued startup job from running: the probe already ran
    /// the startup work, and a second pass would build a second window and view
    /// model that overwrite the list.
    /// </summary>
    private static void SuppressApplicationStartup(Application app)
    {
        foreach (var field in typeof(Application).GetFields(
                     System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic))
        {
            var value = field.GetValue(app);
            Console.WriteLine($"field {field.Name}: {value?.GetType().FullName ?? "null"}");
            if (field.Name.Contains("Startup", StringComparison.Ordinal) && value is not null)
            {
                field.SetValue(app, null);
                Console.WriteLine($"field {field.Name}: cleared");
            }
        }
    }

    private static void Pump(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = duration };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Render(Window window, string path)
    {
        // A view switch changes visibility bindings; make sure the layout with
        // the new mode is arranged before the bitmap is taken.
        window.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        window.Arrange(new Rect(window.DesiredSize));
        window.UpdateLayout();
        var width = (int)Math.Ceiling(window.ActualWidth);
        var height = (int)Math.Ceiling(window.ActualHeight);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);

        // The window surface is transparent where Mica shows through; paint the
        // theme's base colour first so the PNG is readable.
        var dark = ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark;
        var background = new DrawingVisual();
        using (var context = background.RenderOpen())
        {
            var color = dark ? Color.FromRgb(0x1B, 0x21, 0x25) : Color.FromRgb(0xEE, 0xF4, 0xF2);
            context.DrawRectangle(new SolidColorBrush(color), null, new Rect(0, 0, width, height));
        }

        bitmap.Render(background);
        bitmap.Render(window);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
        Console.WriteLine($"rendered: {path}");
    }
}

internal static class Native
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    internal static extern bool SetCursorPos(int x, int y);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    internal static extern void mouse_event(uint flags, uint dx, uint dy, uint data, System.UIntPtr extra);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    internal static extern bool GetWindowRect(System.IntPtr handle, out NativeRect rect);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    internal static extern bool SetForegroundWindow(System.IntPtr handle);

    internal static void MouseEvent(uint flags) => mouse_event(flags, 0, 0, 0, System.UIntPtr.Zero);
}

internal struct NativeRect
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
}

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using FastExplorer.App.ViewModels;

namespace FastExplorer.App;

public partial class MainWindow
{
    private readonly MainViewModel _model;
    private TabSession? _hookedCrumbTab;

    /// <summary>The view model this window was constructed with.</summary>
    internal MainViewModel Model => _model;

    public MainWindow(MainViewModel model)
    {
        _model = model;
        DataContext = model;
        InitializeComponent();

        Width = model.Settings.WindowWidth > 800 ? model.Settings.WindowWidth : Width;
        Height = model.Settings.WindowHeight > 500 ? model.Settings.WindowHeight : Height;

        // The title bar sets the drag region itself; tabs inside it must still
        // receive clicks.
        InputBindings.Add(new KeyBinding(new RelayCommand(model.NewTab), Key.T, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(model.CloseCurrentTab), Key.W, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(model.RefreshCommand, Key.F5, ModifierKeys.None));
        InputBindings.Add(new KeyBinding(model.CollapseRailCommand, Key.B, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(model.NewFolderCommand, Key.N, ModifierKeys.Control | ModifierKeys.Shift));
        InputBindings.Add(new KeyBinding(model.BackCommand, Key.Left, ModifierKeys.Alt));
        InputBindings.Add(new KeyBinding(model.ForwardCommand, Key.Right, ModifierKeys.Alt));
        InputBindings.Add(new KeyBinding(model.GoUpCommand, Key.Up, ModifierKeys.Alt));
        // Ctrl+L turns the breadcrumb bar into an editable path box, like Explorer.
        InputBindings.Add(new KeyBinding(new RelayCommand(BeginPathEdit), Key.L, ModifierKeys.Control));

        model.DialogHost = MainHost;
        // Live This PC: WM_DEVICECHANGE (USB/network arrival and removal) plus
        // the readiness poll for mapped drives that die without a message.
        SourceInitialized += (_, _) =>
            model.AttachDeviceNotifications(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        // Belt and braces: a signature check whenever the user comes back to
        // the window catches anything a missed message would have hidden.
        Activated += (_, _) => model.NotifyAppActivated();
        // Switching theme recreates the DWM backdrop, so ask for Mica again.
        model.PaletteChanged += (_, _) =>
            Wpf.Ui.Controls.WindowBackdrop.ApplyBackdrop(this, Wpf.Ui.Controls.WindowBackdropType.Mica);
        // Explorer-style address bar: which crumbs are visible depends on the
        // bar's width (long paths collapse to a "…" popup) and on the path.
        CrumbsScroll.SizeChanged += (_, _) => RefreshVisibleCrumbs();
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.SelectedTab))
            {
                HookSelectedTab();
            }
        };
        Loaded += (_, _) => HookSelectedTab();
    }

    private void HookSelectedTab()
    {
        if (ReferenceEquals(_hookedCrumbTab, _model.SelectedTab))
        {
            return;
        }

        if (_hookedCrumbTab is not null)
        {
            _hookedCrumbTab.PropertyChanged -= OnCrumbTabPropertyChanged;
        }

        _hookedCrumbTab = _model.SelectedTab;
        if (_hookedCrumbTab is not null)
        {
            _hookedCrumbTab.PropertyChanged += OnCrumbTabPropertyChanged;
        }

        RefreshVisibleCrumbs();
    }

    private void OnCrumbTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TabSession.Breadcrumbs))
        {
            RefreshVisibleCrumbs();
        }
    }

    private void RefreshVisibleCrumbs() => _model.UpdateVisibleCrumbs(CrumbsScroll.ActualWidth);

    private void OnTabMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TabSession tab })
        {
            return;
        }

        // The close button sits inside the tab; selecting first would switch
        // folders just before closing. Let the button's Click handle it alone.
        if (e.ChangedButton is MouseButton.Left && !IsInsideButton(e.OriginalSource))
        {
            _model.SelectTab(tab);
        }
    }

    private static bool IsInsideButton(object? source)
    {
        var current = source as DependencyObject;
        while (current is not null)
        {
            if (current is System.Windows.Controls.Primitives.ButtonBase)
            {
                return true;
            }

            current = current is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void OnNewTabClick(object sender, RoutedEventArgs e) => _model.NewTab();

    private void OnCloseTabClick(object sender, RoutedEventArgs e)
    {
        // The tab is the button's DataContext (the template never sets Tag).
        if (sender is FrameworkElement { DataContext: TabSession tab })
        {
            _model.CloseTab(tab);
        }
    }

    private void OnThisPcClick(object sender, RoutedEventArgs e) => _model.GoThisPc();

    private void OnBreadcrumbClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
        {
            if (path == MainViewModel.CrumbOverflowPath)
            {
                ShowCrumbOverflowMenu((Button)sender);
                return;
            }

            _model.NavigateToBreadcrumb(path);
        }
    }

    /// <summary>Explorer's "…" popup: the path segments hidden by the collapse.</summary>
    private void ShowCrumbOverflowMenu(Button anchor)
    {
        var menu = new ContextMenu
        {
            Placement = System.Windows.Controls.Primitives.PlacementMode.Top,
            PlacementTarget = anchor,
        };
        foreach (var crumb in _model.HiddenCrumbs)
        {
            var item = new MenuItem { Header = crumb.Label, Tag = crumb.Path };
            item.Click += (_, _) => _model.NavigateToBreadcrumb((string)item.Tag!);
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox box)
        {
            _model.OnSearchChanged(box.Text);
        }
    }

    /// <summary>Clicking the breadcrumb bar (not a crumb) edits the path.</summary>
    private void OnPathBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Crumb buttons handle their own click; only the empty bar edits.
        if (e.OriginalSource is DependencyObject source && IsInsideButton(source))
        {
            return;
        }

        BeginPathEdit();
    }

    private void BeginPathEdit()
    {
        var tab = _model.SelectedTab;
        PathBox.Text = tab is { IsVirtual: false } ? tab.Path : string.Empty;
        CrumbsScroll.Visibility = Visibility.Collapsed;
        PathBox.Visibility = Visibility.Visible;
        PathBox.Focus();
        PathBox.SelectAll();
    }

    private void OnPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _model.NavigateToPathText(PathBox.Text);
            EndPathEdit();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            EndPathEdit();
            e.Handled = true;
        }
    }

    private void OnPathLostFocus(object sender, RoutedEventArgs e) => EndPathEdit();

    private void EndPathEdit()
    {
        PathBox.Visibility = Visibility.Collapsed;
        CrumbsScroll.Visibility = Visibility.Visible;
    }

    /// <summary>Ctrl+click a tab, or middle-click, closes it.</summary>
    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        if (e.ChangedButton is MouseButton.Middle && FindTab(e.OriginalSource) is { } tab)
        {
            _model.CloseTab(tab);
            e.Handled = true;
            return;
        }

        base.OnPreviewMouseDown(e);
    }

    private TabSession? FindTab(object? source)
    {
        var current = source as DependencyObject;
        while (current is not null)
        {
            if (current is FrameworkElement { DataContext: TabSession tab })
            {
                return tab;
            }

            current = current is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }

    protected override void OnClosed(EventArgs e)
    {
        _model.Settings.WindowWidth = ActualWidth;
        _model.Settings.WindowHeight = ActualHeight;
        _model.Settings.Save();
        base.OnClosed(e);
    }
}

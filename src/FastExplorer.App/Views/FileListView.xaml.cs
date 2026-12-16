using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using FastExplorer.App.ViewModels;
using FastExplorer.Core;

namespace FastExplorer.App.Views;

public partial class FileListView : UserControl
{
    // Marquee state: only one rubber band can be live, on the list the drag
    // started in (details or grid).
    private ListBox? _marqueeList;
    private Point _marqueeAnchor;
    private MarqueeAdorner? _marquee;
    private List<object>? _marqueeBase;
    private bool _marqueeAdditive;

    public FileListView()
    {
        InitializeComponent();
        Wire(DetailsList);
        Wire(TilesList);
    }

    private MainViewModel? Model => DataContext as MainViewModel;

    /// <summary>The list the user is looking at: details or grid.</summary>
    private ListBox ActiveList =>
        DetailsList.Visibility == Visibility.Visible ? DetailsList : TilesList;

    private IReadOnlyList<FileEntry> Selection => ActiveList.SelectedItems.Cast<FileEntry>().ToArray();

    /// <summary>Both views share one set of behaviors: selection, menu, keys, marquee.</summary>
    private void Wire(ListBox list)
    {
        list.SelectionChanged += OnSelectionChanged;
        list.ContextMenuOpening += (_, _) => BuildContextMenu();
        list.ContextMenu = new ContextMenu();
        list.MouseDoubleClick += OnItemDoubleClick;
        list.PreviewMouseRightButtonDown += OnListRightButtonDown;
        list.PreviewMouseLeftButtonDown += OnListLeftButtonDown;
        list.MouseMove += OnListMouseMove;
        list.MouseLeftButtonUp += OnListMouseLeftButtonUp;
        list.LostMouseCapture += (_, _) => EndMarquee();
        list.PreviewKeyDown += OnListKeyDown;
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Model is not { } model || model.SelectedTab is not { } tab)
        {
            return;
        }

        // Always mirror, including the empty selection: navigating clears the
        // rows, and the inspector must not keep showing the previous file.
        var selection = Selection;
        tab.Selected = selection.Count > 0 ? selection[^1] : null;
    }

    /// <summary>
    /// Right-click selects its target first, like Explorer: the menu must act
    /// on what was clicked even when it was not part of the selection yet.
    /// </summary>
    private void OnListRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source || FindItem(source) is not { } entry)
        {
            return;
        }

        var list = ActiveList;
        if (list.SelectedItems.Contains(entry))
        {
            return;
        }

        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            list.SelectedItems.Clear();
        }

        list.SelectedItems.Add(entry);
    }

    // -------------------------------------------------------------- marquee --

    /// <summary>
    /// Press on empty ground and drag: a rubber band is drawn and every row it
    /// touches gets selected — the Explorer gesture. Presses on rows, sort
    /// headers and scrollbars keep their own behavior.
    /// </summary>
    private void OnListLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox list || e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        if (FindItem(source) is not null || IsChrome(source, list))
        {
            return;
        }

        var layer = AdornerLayer.GetAdornerLayer(list);
        if (layer is null)
        {
            return;
        }

        _marqueeList = list;
        _marqueeAnchor = e.GetPosition(list);
        // Ctrl keeps what was already selected; without it the band replaces it.
        _marqueeAdditive = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        _marqueeBase = _marqueeAdditive
            ? list.SelectedItems.Cast<object>().ToList()
            : null;
        _marquee = new MarqueeAdorner(list);
        layer.Add(_marquee);
        list.CaptureMouse();
        e.Handled = true; // the ListBox must not clear the selection mid-drag
    }

    private void OnListMouseMove(object sender, MouseEventArgs e)
    {
        if (_marquee is null || sender is not ListBox list || !ReferenceEquals(_marqueeList, list))
        {
            return;
        }

        _marquee.Update(Clamped(new Rect(_marqueeAnchor, e.GetPosition(list)), list));
        ApplyMarquee(list, _marquee.Bounds);
        e.Handled = true;
    }

    private void OnListMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_marquee is null || sender is not ListBox list || !ReferenceEquals(_marqueeList, list))
        {
            return;
        }

        var raw = new Rect(_marqueeAnchor, e.GetPosition(list));
        if (raw.Width < 4 && raw.Height < 4)
        {
            // A plain click on empty ground clears the selection (Explorer),
            // unless Ctrl says "keep it".
            if (!_marqueeAdditive)
            {
                list.SelectedItems.Clear();
            }
        }
        else
        {
            ApplyMarquee(list, Clamped(raw, list));
        }

        EndMarquee();
        e.Handled = true;
    }

    private void EndMarquee()
    {
        var marquee = _marquee;
        var list = _marqueeList;
        _marquee = null;
        _marqueeList = null;
        _marqueeBase = null;
        if (marquee is null || list is null)
        {
            return;
        }

        AdornerLayer.GetAdornerLayer(list)?.Remove(marquee);
        if (list.IsMouseCaptured)
        {
            list.ReleaseMouseCapture();
        }
    }

    private void ApplyMarquee(ListBox list, Rect band)
    {
        var hits = new List<object>();
        for (var index = 0; index < list.Items.Count; index++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(index) is not ListBoxItem item)
            {
                continue; // virtualized rows outside the viewport are never touched
            }

            var origin = item.TranslatePoint(new Point(0, 0), list);
            if (new Rect(origin, item.RenderSize).IntersectsWith(band))
            {
                hits.Add(list.Items[index]);
            }
        }

        // Ctrl-drag adds the band's rows to the selection from drag start;
        // without Ctrl the band is the whole selection.
        var target = _marqueeAdditive && _marqueeBase is not null ? hits.Union(_marqueeBase).ToList() : hits;

        foreach (var current in list.SelectedItems.Cast<object>().ToArray())
        {
            if (!target.Contains(current))
            {
                list.SelectedItems.Remove(current);
            }
        }

        foreach (var hit in target)
        {
            if (!list.SelectedItems.Contains(hit))
            {
                list.SelectedItems.Add(hit);
            }
        }
    }

    /// <summary>Clamp a band to the list's viewport so it never spills over the rail.</summary>
    private static Rect Clamped(Rect rect, ListBox list)
    {
        var left = Math.Clamp(rect.Left, 0, Math.Max(0, list.ActualWidth));
        var top = Math.Clamp(rect.Top, 0, Math.Max(0, list.ActualHeight));
        var right = Math.Clamp(rect.Right, 0, Math.Max(0, list.ActualWidth));
        var bottom = Math.Clamp(rect.Bottom, 0, Math.Max(0, list.ActualHeight));
        return new Rect(new Point(left, top), new Point(right, bottom));
    }

    /// <summary>True for the list's own chrome: sort headers and scrollbars.</summary>
    private static bool IsChrome(DependencyObject source, ListBox list)
    {
        for (var current = source; current is not null; current = ParentOf(current))
        {
            if (ReferenceEquals(current, list))
            {
                return false;
            }

            if (current is GridViewColumnHeader or ScrollBar)
            {
                return true;
            }
        }

        return false;
    }

    private static DependencyObject? ParentOf(DependencyObject node)
    {
        if (node is Visual visual && VisualTreeHelper.GetParent(visual) is { } visualParent)
        {
            return visualParent;
        }

        return LogicalTreeHelper.GetParent(node);
    }

    // ----------------------------------------------------------------- rest --

    private void OnSortName(object sender, RoutedEventArgs e) => Model?.FileList.ToggleSort("Name");

    private void OnSortSize(object sender, RoutedEventArgs e) => Model?.FileList.ToggleSort("Size");

    private void OnSortModified(object sender, RoutedEventArgs e) => Model?.FileList.ToggleSort("Modified");

    private void OnSortType(object sender, RoutedEventArgs e) => Model?.FileList.ToggleSort("Type");

    private void OnSearchSubfoldersChanged(object sender, RoutedEventArgs e) =>
        Model?.OnSearchSubfoldersChanged(sender is CheckBox { IsChecked: true });

    private void OnClearSearch(object sender, RoutedEventArgs e) => Model?.ClearSearchCommand.Execute(null);

    private void OnItemDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindItem(source) is { } entry)
        {
            Model?.OpenItemCommand.Execute(entry);
        }
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (Model is not { } model)
        {
            return;
        }

        var list = ActiveList;
        var control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);

        switch (e.Key)
        {
            case Key.Enter when Selection.Count == 1:
                model.OpenItemCommand.Execute(Selection[0]);
                break;
            case Key.F5:
                model.RefreshCommand.Execute(null);
                break;
            case Key.Delete when Selection.Count > 0:
                model.DeleteSelectionCommand.Execute(Selection);
                break;
            case Key.F2 when Selection.Count == 1:
                model.RenameCommand.Execute(Selection[0]);
                break;
            case Key.C when control && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift):
                model.CopyPathCommand.Execute(Selection);
                break;
            case Key.C when control && Selection.Count > 0:
                // Clipboard copy, like Explorer. Copy-to-folder stays on Ctrl+Shift+C
                // territory (and in the menu as "Copy to...").
                model.CopyCommand.Execute(Selection);
                break;
            case Key.X when control && Selection.Count > 0:
                _ = model.MoveTo(Selection, prompt: true);
                break;
            case Key.V when control:
                model.PasteCommand.Execute(null);
                break;
            case Key.A when control:
                list.SelectAll();
                break;
            case Key.Escape:
                list.UnselectAll();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void BuildContextMenu()
    {
        if (Model is not { } model)
        {
            return;
        }

        ActiveList.ContextMenu = BuildMenu(Selection, model);
    }

    private static ContextMenu BuildMenu(IReadOnlyList<FileEntry> selection, MainViewModel model)
    {
        var menu = new ContextMenu();
        var hasSelection = selection.Count > 0;

        if (hasSelection)
        {
            Add(menu, "Open", () => model.OpenItemCommand.Execute(selection[0]), selection.Count == 1);
            if (selection.Count == 1 && selection[0].IsDirectory)
            {
                Add(menu, "Open in new tab", () => model.OpenInTabCommand.Execute(selection[0]));
            }

            menu.Items.Add(new Separator());
            Add(menu, "Copy", () => model.CopyCommand.Execute(selection));
            Add(menu, "Copy to...", () => model.CopySelectionCommand.Execute(selection));
            Add(menu, "Move to...", () => _ = model.MoveTo(selection, prompt: true));
            Add(menu, "Copy path", () => model.CopyPathCommand.Execute(selection), selection.Count == 1);

            // Paste targets the right-clicked folder: Explorer offers it only for
            // folders; on blank space it targets the current folder instead.
            if (selection.Count == 1 && selection[0].IsDirectory)
            {
                Add(menu, "Paste", () => model.PasteCommand.Execute(selection[0].FullPath));
            }

            menu.Items.Add(new Separator());
            Add(menu, "Rename", () => model.RenameCommand.Execute(selection[0]), selection.Count == 1);
            Add(menu, "Delete", () => model.DeleteSelectionCommand.Execute(selection));
        }
        else
        {
            Add(menu, "New folder", () => model.NewFolderCommand.Execute(null));
            Add(menu, "Paste", () => model.PasteCommand.Execute(null));
            Add(menu, "Copy current folder path", () => model.CopyPathCommand.Execute(null));
            Add(menu, "Refresh", () => model.RefreshCommand.Execute(null));
        }

        return menu;
    }

    private static void Add(ContextMenu menu, string header, Action action, bool enabled = true)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private static FileEntry? FindItem(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ListBoxItem { DataContext: FileEntry entry })
            {
                return entry;
            }

            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return null;
    }

    /// <summary>The translucent band drawn while the left button is held down.</summary>
    private sealed class MarqueeAdorner : Adorner
    {
        private static readonly SolidColorBrush Fill = CreateFill();
        private static readonly Pen Outline = CreateOutline();

        public MarqueeAdorner(UIElement adornedElement)
            : base(adornedElement)
        {
        }

        public Rect Bounds { get; private set; }

        public void Update(Rect bounds)
        {
            Bounds = bounds;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (Bounds.IsEmpty || Bounds.Width <= 0 || Bounds.Height <= 0)
            {
                return;
            }

            dc.DrawRectangle(Fill, Outline, Bounds);
        }

        private static SolidColorBrush CreateFill()
        {
            var brush = new SolidColorBrush(Color.FromArgb(0x38, 0x0F, 0x8F, 0x80));
            brush.Freeze();
            return brush;
        }

        private static Pen CreateOutline()
        {
            var brush = new SolidColorBrush(Color.FromArgb(0x99, 0x0F, 0x8F, 0x80));
            brush.Freeze();
            return new Pen(brush, 1);
        }
    }
}
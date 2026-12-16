using CommunityToolkit.Mvvm.ComponentModel;
using Wpf.Ui.Controls;

namespace FastExplorer.App.ViewModels;

/// <summary>An entry in the navigation rail: a known folder, a drive or a pin.</summary>
public sealed partial class RailItem : ObservableObject
{
    public RailItem(string label, string path, SymbolRegular icon, string? subtitle = null)
    {
        Label = label;
        Path = path;
        Icon = icon;
        Subtitle = subtitle;
    }

    public string Label { get; }

    public string Path { get; }

    public SymbolRegular Icon { get; }

    /// <summary>"120 GB free", the drive letter, or nothing.</summary>
    public string? Subtitle { get; }

    public bool IsDrive => Subtitle is not null;

    public double UsedFraction { get; init; }

    [ObservableProperty]
    private bool _isActive;
}

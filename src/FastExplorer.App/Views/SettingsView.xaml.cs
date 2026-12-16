using System.Windows.Controls;

namespace FastExplorer.App.Views;

/// <summary>
/// Settings body of the content dialog; DataContext is the settings object.
/// <see cref="Updates"/> carries the updater view model for the UPDATES
/// section, whose bindings resolve against this control.
/// </summary>
public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    public ViewModels.UpdateViewModel? Updates { get; set; }
}

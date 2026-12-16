using System.Windows;
using Wpf.Ui.Appearance;

namespace FastExplorer.App.Themes;

/// <summary>
/// Swaps between <c>Tokens.dark.xaml</c> and <c>Tokens.light.xaml</c>.
/// <para>
/// The palette is a top-level merged dictionary of the application (App.xaml),
/// and this replaces that entry. The level matters: replacing a *nested*
/// dictionary (the old setup merged the palette inside Tokens.xaml) does not
/// re-resolve <c>DynamicResource</c> expressions that already resolved, so
/// every element styled before the swap kept its stale colour - white
/// "This PC" text in light mode and ghost-grey toolbar buttons. A top-level
/// replacement raises the application-resources change every expression
/// listens for.
/// </para>
/// </summary>
public static class Palette
{
    private const string DarkSource = "pack://application:,,,/FastExplorer;component/Themes/Tokens.dark.xaml";
    private const string LightSource = "pack://application:,,,/FastExplorer;component/Themes/Tokens.light.xaml";

    /// <summary>
    /// Makes <paramref name="theme"/>'s palette current. Runs inside the
    /// application resources, so pack URIs resolve against the app assembly
    /// (a relative URI would resolve against Wpf.Ui, whose theme manager raises
    /// the change).
    /// </summary>
    public static void Apply(ApplicationTheme theme)
    {
        var resources = Application.Current?.Resources;
        if (resources is null)
        {
            return;
        }

        var palette = new ResourceDictionary
        {
            Source = new Uri(theme is ApplicationTheme.Light ? LightSource : DarkSource, UriKind.Absolute),
        };

        var dictionaries = resources.MergedDictionaries;
        for (var i = 0; i < dictionaries.Count; i++)
        {
            // The palette dictionary is the only one defining GlassRaisedBrush.
            if (dictionaries[i].Contains("GlassRaisedBrush"))
            {
                dictionaries[i] = palette;
                return;
            }
        }
    }
}

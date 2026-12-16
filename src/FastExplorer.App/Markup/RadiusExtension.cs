using System.Windows;
using System.Windows.Markup;

namespace FastExplorer.App.Markup;

/// <summary>
/// Turns a named radius token into a <see cref="CornerRadius"/>, so a control
/// writes <c>CornerRadius="{markup:Radius Small}"</c> instead of a magic number
/// and one token change re-skins the app.
/// </summary>
[MarkupExtensionReturnType(typeof(CornerRadius))]
public sealed class RadiusExtension : MarkupExtension
{
    public RadiusExtension()
    {
    }

    public RadiusExtension(string token) => Token = token;

    /// <summary>"Small", "Medium" or "Large".</summary>
    public string Token { get; set; } = "Medium";

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new CornerRadius(Token switch
        {
            "Small" => 6,
            "Medium" => 10,
            "Large" => 14,
            _ => 8,
        });
}

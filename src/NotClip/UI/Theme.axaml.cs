using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace NotClip.UI;

/// <summary>NotClip's dark glass theme: palette, icons and control styles.</summary>
internal sealed partial class Theme : Styles
{
    public Theme()
    {
        AvaloniaXamlLoader.Load(this);
    }
}

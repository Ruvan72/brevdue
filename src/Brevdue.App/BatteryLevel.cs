using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Brevdue.App;

/// <summary>A phone's battery level as a small battery that is as full as the phone's, and the number beside it.</summary>
public sealed partial class BatteryLevel : StackPanel
{
    private readonly FontIcon _icon = new() { FontSize = 16 };
    private readonly TextBlock _text = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

    public BatteryLevel()
    {
        (Orientation, Spacing, VerticalAlignment) = (Orientation.Horizontal, 3, VerticalAlignment.Center);
        Children.Add(_icon);
        Children.Add(_text);
        Set(null);
    }

    /// <summary>With the phone's name, when it is not shown beside it already.</summary>
    public static string Describe(int percent, string? phone = null)
    {
        var level = Strings.Format("Battery.Level", (percent / 100.0).ToString("P0", Strings.Culture));
        return phone is null ? level : Strings.Format("MainWindow.PhoneState", phone, level);
    }

    /// <summary>Hidden when the phone does not tell.</summary>
    public void Set(int? percent, string? phone = null)
    {
        Visibility = percent is null ? Visibility.Collapsed : Visibility.Visible;
        if (percent is not { } level) return;
        // The icon font has a battery for each tenth, and the full one elsewhere.
        _icon.Glyph = ((char)(level >= 95 ? 0xE83F : 0xE850 + (level + 5) / 10)).ToString();
        _text.Text = (level / 100.0).ToString("P0", Strings.Culture);
        var described = Describe(level, phone);
        AutomationProperties.SetName(this, described);
        ToolTipService.SetToolTip(this, described);
    }
}

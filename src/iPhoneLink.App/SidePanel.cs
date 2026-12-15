using System.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace iPhoneLink.App;

/// <summary>Width of the left panel. When compact it only shows pictures and unread counts.</summary>
public sealed class SidePanel : INotifyPropertyChanged
{
    public const double CompactWidth = 84, MinWidth = 220, MaxWidth = 600, DefaultWidth = 320;

    public static SidePanel Current { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Width when expanded; kept while compact, so expanding returns to it.</summary>
    public double ExpandedWidth { get; private set; } = DefaultWidth;
    public bool IsCompact { get; private set; }
    public double Width => IsCompact ? CompactWidth : ExpandedWidth;
    public Visibility Details => IsCompact ? Visibility.Collapsed : Visibility.Visible;

    public double ItemSpacing => IsCompact ? 0 : 12;

    public static Visibility CompactBadge(int unread, bool compact) =>
        compact && unread > 0 ? Visibility.Visible : Visibility.Collapsed;

    public void Set(double expandedWidth, bool compact)
    {
        ExpandedWidth = double.IsFinite(expandedWidth) ? Math.Clamp(expandedWidth, MinWidth, MaxWidth) : DefaultWidth;
        IsCompact = compact;
        PropertyChanged?.Invoke(this, new(null));
    }

    /// <summary>Dragging well below the smallest readable width collapses the panel.
    /// It then expands to the width from before the drag, not the narrow one passed on the way.</summary>
    public void DragTo(double width, double widthBeforeDrag)
    {
        if (width < (CompactWidth + MinWidth) / 2) Set(widthBeforeDrag, true);
        else Set(width, false);
    }
}

/// <summary>Drag handle that shows the resize cursor.</summary>
public sealed partial class SplitterHandle : Grid
{
    public SplitterHandle() => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
}

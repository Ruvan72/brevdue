using System.Text.Json;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace iPhoneLink.App;

/// <summary>Window position and size in physical pixels, as stored on this PC.</summary>
internal sealed record WindowPlacement(int X, int Y, int Width, int Height, bool Maximized)
{
    public static WindowPlacement? Parse(string? json)
    {
        try { return json is null ? null : JsonSerializer.Deserialize<WindowPlacement>(json); }
        catch (JsonException) { return null; }
    }

    public string ToJson() => JsonSerializer.Serialize(this);

    /// <summary>The current placement, or the previous normal bounds while the window is maximized.</summary>
    public static WindowPlacement? Read(AppWindow window, WindowPlacement? previous)
    {
        if (!window.IsVisible || window.Presenter is not OverlappedPresenter presenter) return previous;
        return presenter.State switch
        {
            OverlappedPresenterState.Restored => new(window.Position.X, window.Position.Y, window.Size.Width, window.Size.Height, false),
            OverlappedPresenterState.Maximized => previous is null ? null : previous with { Maximized = true },
            _ => previous
        };
    }

    /// <summary>Returns false if the stored position is on a screen that is no longer connected.</summary>
    public bool Apply(AppWindow window)
    {
        var bounds = new RectInt32(X, Y, Width, Height);
        if (Width < 300 || Height < 200 || DisplayArea.GetFromRect(bounds, DisplayAreaFallback.None) is not { } area) return false;
        var work = area.WorkArea;
        bounds.Width = Math.Min(Width, work.Width);
        bounds.Height = Math.Min(Height, work.Height);
        // Keep the title bar within reach.
        bounds.X = Math.Clamp(X, work.X - bounds.Width + 200, work.X + work.Width - 200);
        bounds.Y = Math.Clamp(Y, work.Y, work.Y + work.Height - 60);
        // Moving first lets Windows switch to the target screen's scaling before the size is set.
        window.Move(new(bounds.X, bounds.Y));
        window.MoveAndResize(bounds);
        if (Maximized && window.Presenter is OverlappedPresenter presenter) presenter.Maximize();
        return true;
    }
}

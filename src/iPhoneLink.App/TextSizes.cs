using System.ComponentModel;

namespace iPhoneLink.App;

/// <summary>Text sizes shared by the whole window. Changed with Ctrl and + or -, reset with Ctrl+0.</summary>
public sealed class TextSizes : INotifyPropertyChanged
{
    public const double Default = 14, Min = 10, Max = 32;

    public static TextSizes Current { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public double Body { get; private set; } = Default;
    public double Caption => Math.Round(Body * 12 / 14);
    public double Title => Math.Round(Body * 20 / 14);

    public void Set(double size)
    {
        Body = Math.Clamp(size, Min, Max);
        PropertyChanged?.Invoke(this, new(null)); // all sizes
    }
}

using System.ComponentModel;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using iPhoneLink.Data;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace iPhoneLink.App;

public static partial class Display
{
    /// <summary>The phone replaces media with a fixed text, because it does not share the content. An MMS can also have text of its own.</summary>
    public static string Text(string text) => AttachmentText().Replace(text, "📷 Billede eller fil. Åbn på telefonen");

    public static string Time(DateTimeOffset time) =>
        time.Date == DateTime.Today ? time.ToString("HH:mm")
        : time.Date > DateTime.Today.AddDays(-7) && time.Date < DateTime.Today ? time.ToString("ddd HH:mm", Danish)
        : time.ToString("d. MMM yyyy HH:mm", Danish);

    public static string Day(DateTimeOffset time) =>
        time.Date == DateTime.Today ? "I dag"
        : time.Date == DateTime.Today.AddDays(-1) ? "I går"
        : time.ToString(time.Year == DateTime.Today.Year ? "dddd d. MMMM" : "d. MMMM yyyy", Danish);

    private static readonly System.Globalization.CultureInfo Danish = new("da-DK");

    [GeneratedRegex(@"^Attachment: \d+ \w+$", RegexOptions.Multiline)]
    private static partial Regex AttachmentText();
}

/// <summary>One row in the left panel.</summary>
public sealed partial class ConversationItem : INotifyPropertyChanged
{
    private static readonly Dictionary<string, (byte[] Data, BitmapImage Image)> Photos = [];

    /// <param name="phone">The phone to show, or null when there is only one.</param>
    public ConversationItem(Conversation c, Phone? phone)
    {
        (Source, Phone) = (c, phone);
        Photo = PhotoOf(c.Key, c.Photo);
        Time = c.Time is { } t ? Display.Time(t) : "";
    }

    public static ImageSource? PhotoOf(string key, byte[]? data)
    {
        if (data is null) return null;
        if (!Photos.TryGetValue(key, out var cached) || !cached.Data.AsSpan().SequenceEqual(data))
            Photos[key] = cached = (data, Load(data));
        return cached.Image;
    }

    public Conversation Source { get; }
    public Phone? Phone { get; }
    public string PhoneName => Phone?.Name ?? "";
    public Visibility PhoneVisibility => Phone is null ? Visibility.Collapsed : Visibility.Visible;
    public Brush? PhoneBrush => Phone is null ? null : PhoneBrushOf(Phone.Id);

    /// <summary>Each phone has its own color.</summary>
    public static Brush PhoneBrushOf(int phone) => (Brush)Application.Current.Resources[$"Phone{(phone - 1) % 4 + 1}Brush"];
    public string Key => Source.Key;
    public string Title => Source.Title;
    /// <summary>Initials make no sense for a bare number.</summary>
    public static string InitialsOf(string title) => title.Any(char.IsLetter) ? title : "";
    public bool IsGroup => GroupAddress.IsGroup(Source.Address);
    public string InitialsName => InitialsOf(Source.Title);
    public ImageSource? Photo { get; }
    /// <summary>As it was when the row was made, so it is seen to differ after midnight.</summary>
    public string Time { get; }
    public string Preview => (Source.Draft != "" ? "Kladde: " + Source.Draft : LastSender + Display.Text(Source.LastText)).ReplaceLineEndings(" ");
    /// <summary>The first name is enough to tell who wrote last in a group.</summary>
    private string LastSender => Source.LastSender == "" ? "" : (Source.LastSender.Any(char.IsLetter) ? Source.LastSender.Split(' ')[0] : Source.LastSender) + ": ";
    public static string PinTextOf(bool pinned) => pinned ? "Frigør fra toppen" : "Fastgør øverst";
    public static string PinGlyphOf(bool pinned) => pinned ? "\uE77A" : "\uE718";
    public string PinText => PinTextOf(Source.Pinned);
    public string PinGlyph => PinGlyphOf(Source.Pinned);
    public int Unread => Source.Unread;
    public Visibility UnreadVisibility => Source.Unread > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Windows.UI.Text.FontWeight TitleWeight =>
        Source.Unread > 0 ? Microsoft.UI.Text.FontWeights.Bold
        : _selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;

    private bool _selected;
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The open conversation has a stronger title.</summary>
    public void SetSelected(bool selected)
    {
        if (_selected == selected) return;
        _selected = selected;
        PropertyChanged?.Invoke(this, new(nameof(TitleWeight)));
    }
    public string AccessibleName => $"{Title}{(Phone is null ? "" : $" på {Phone.Name}")}{(Source.Pinned ? ", fastgjort" : "")}{(Unread > 0 ? $", {Unread} ulæste" : "")}, {Preview}";

    public bool SameAs(ConversationItem other) =>
        Source with { Photo = null } == other.Source with { Photo = null } && Phone == other.Phone && ReferenceEquals(Photo, other.Photo) && Time == other.Time;

    private static BitmapImage Load(byte[] data)
    {
        var image = new BitmapImage { DecodePixelWidth = 160 };
        _ = SetAsync();
        return image;

        async Task SetAsync()
        {
            try
            {
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(data.AsBuffer());
                stream.Seek(0);
                await image.SetSourceAsync(stream);
            }
            catch (Exception) { } // a damaged picture just stays blank
        }
    }
}

/// <summary>One bubble in the thread. The first one of a day also shows which day it is.</summary>
/// <param name="canSend">False when the phone is not in use, so trying again is not offered.</param>
public sealed partial class MessageItem(StoredMessage message, StoredMessage? previous, bool canSend) : INotifyPropertyChanged
{
    public string Day { get; private set; } = message.Time.Date == previous?.Time.Date ? "" : Display.Day(message.Time);
    public Visibility DayVisibility => Day == "" ? Visibility.Collapsed : Visibility.Visible;
    public StoredMessage Source { get; private set; } = message;
    /// <summary>Who wrote it, shown above the first of several messages from the same person in a group.</summary>
    public string Sender { get; private set; } = message.Sender is null || (message.Sender == previous?.Sender && message.Time.Date == previous.Time.Date) ? "" : message.Name ?? message.Sender;
    public Visibility SenderVisibility => Sender == "" ? Visibility.Collapsed : Visibility.Visible;
    public long Id => Source.Id;
    public string Text => Display.Text(Source.Text);
    public HorizontalAlignment Side => Source.IsOutgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    public Brush Background => Resource(Source.IsOutgoing ? "AccentFillColorDefaultBrush" : "IncomingBubbleBrush");
    public Brush Foreground => Resource(Source.IsOutgoing ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorPrimaryBrush");
    public bool CanRetry { get; private set; } = canSend && message.Status is MessageStatus.Failed or MessageStatus.Uncertain;
    public Visibility RetryVisibility => CanRetry ? Visibility.Visible : Visibility.Collapsed;
    public string Info { get; private set; } = InfoOf(message);
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Shows a new status in the bubble that is there already. Replacing it would make it blink. Returns false if the text itself differs.</summary>
    public bool Update(MessageItem newer)
    {
        if (newer.Source.Text != Source.Text || newer.Side != Side) return false;
        var changed = newer.Info != Info || newer.Day != Day || newer.CanRetry != CanRetry || newer.Sender != Sender;
        (Source, Info, Day, CanRetry, Sender) = (newer.Source, newer.Info, newer.Day, newer.CanRetry, newer.Sender);
        if (!changed) return true;
        foreach (var name in new[] { nameof(Info), nameof(RetryVisibility), nameof(Day), nameof(DayVisibility), nameof(Sender), nameof(SenderVisibility) }) PropertyChanged?.Invoke(this, new(name));
        return true;
    }

    private static string InfoOf(StoredMessage message) => Display.Time(message.Time) + message.Status switch
    {
        MessageStatus.Queued => " · Venter på forbindelse",
        MessageStatus.Sending => " · Sender...",
        MessageStatus.Sent => " · Afleveret til telefonen",
        MessageStatus.Failed => " · Ikke sendt",
        MessageStatus.Uncertain => " · Måske sendt. Tjek på telefonen, før du prøver igen",
        _ => ""
    };

    private static Brush Resource(string key) => (Brush)Application.Current.Resources[key];
}

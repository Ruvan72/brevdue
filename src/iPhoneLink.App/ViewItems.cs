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
    /// <summary>The phone replaces media with a fixed text, because it does not share the content.</summary>
    public static string Text(string text) =>
        AttachmentText().IsMatch(text) ? "📷 Billede eller fil modtaget. Åbn på iPhone" : text;

    public static string Time(DateTimeOffset time) =>
        time.Date == DateTime.Today ? time.ToString("HH:mm")
        : time.Date > DateTime.Today.AddDays(-7) && time.Date < DateTime.Today ? time.ToString("ddd HH:mm", Danish)
        : time.ToString("d. MMM yyyy HH:mm", Danish);

    private static readonly System.Globalization.CultureInfo Danish = new("da-DK");

    [GeneratedRegex(@"^Attachment: \d+ \w+$")]
    private static partial Regex AttachmentText();
}

/// <summary>One row in the left panel.</summary>
public sealed class ConversationItem
{
    private static readonly Dictionary<string, (byte[] Data, BitmapImage Image)> Photos = [];

    public ConversationItem(Conversation c)
    {
        Source = c;
        if (c.Photo is null) return;
        if (!Photos.TryGetValue(c.Key, out var cached) || !cached.Data.AsSpan().SequenceEqual(c.Photo))
            Photos[c.Key] = cached = (c.Photo, Load(c.Photo));
        Photo = cached.Image;
    }

    public Conversation Source { get; }
    public string Key => Source.Key;
    public string Title => Source.Title;
    /// <summary>Initials make no sense for a bare number.</summary>
    public string InitialsName => Source.Title.Any(char.IsLetter) ? Source.Title : "";
    public ImageSource? Photo { get; }
    public string Time => Source.Time is { } t ? Display.Time(t) : "";
    public string Preview => (Source.Draft != "" ? "Kladde: " + Source.Draft : Display.Text(Source.LastText)).ReplaceLineEndings(" ");
    public string PinText => Source.Pinned ? "Frigør fra toppen" : "Fastgør øverst";
    public string PinGlyph => Source.Pinned ? "\uE77A" : "\uE718";
    public int Unread => Source.Unread;
    public Visibility UnreadVisibility => Source.Unread > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Windows.UI.Text.FontWeight TitleWeight =>
        Source.Unread > 0 ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal;
    public string AccessibleName => $"{Title}{(Source.Pinned ? ", fastgjort" : "")}{(Unread > 0 ? $", {Unread} ulæste" : "")}, {Preview}";

    public bool SameAs(ConversationItem other) =>
        Source with { Photo = null } == other.Source with { Photo = null } && ReferenceEquals(Photo, other.Photo) && Time == other.Time;

    private static BitmapImage Load(byte[] data)
    {
        var image = new BitmapImage { DecodePixelWidth = 96 };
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

/// <summary>One bubble in the thread.</summary>
public sealed class MessageItem(StoredMessage message)
{
    public StoredMessage Source { get; } = message;
    public long Id => Source.Id;
    public string Text => Display.Text(Source.Text);
    public HorizontalAlignment Side => Source.IsOutgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    public Brush Background => Resource(Source.IsOutgoing ? "AccentFillColorDefaultBrush" : "IncomingBubbleBrush");
    public Brush Foreground => Resource(Source.IsOutgoing ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorPrimaryBrush");
    public bool CanRetry => Source.Status is MessageStatus.Failed or MessageStatus.Uncertain;
    public Visibility RetryVisibility => CanRetry ? Visibility.Visible : Visibility.Collapsed;
    public string Info => Display.Time(Source.Time) + Source.Status switch
    {
        MessageStatus.Queued => " · Venter på forbindelse",
        MessageStatus.Sending => " · Sender...",
        MessageStatus.Sent => " · Afleveret til iPhone",
        MessageStatus.Failed => " · Ikke sendt",
        MessageStatus.Uncertain => " · Måske sendt. Tjek på iPhone, før du prøver igen",
        _ => ""
    };

    private static Brush Resource(string key) => (Brush)Application.Current.Resources[key];
}

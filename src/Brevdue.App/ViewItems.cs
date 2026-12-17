using System.ComponentModel;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using Brevdue.Data;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace Brevdue.App;

public static partial class Display
{
    /// <summary>The phone replaces media with a fixed text, because it does not share the content. An MMS can also have text of its own.</summary>
    public static string Text(string text) => AttachmentText().Replace(text, _ => Strings.Get("Display.Attachment")); // as is: a $ in a translation is not a substitution

    /// <summary>A reaction is short in the list of conversations: its emoji and the text it is about. Taking one away is told in words.</summary>
    public static string Preview(string text) =>
        Reactions.Parse(text) is { Emoji: { } emoji } reaction ? Strings.Format("Display.Reaction", emoji, Text(reaction.Quoted)) : Text(text);

    /// <summary>A sender the phone does not name is stored as <see cref="SyncService.UnknownSender"/>, and shown in the user's language.</summary>
    public static string Address(string address) => address == SyncService.UnknownSender ? Strings.Get("Display.UnknownSender") : address;

    // Each language has its own date and time patterns, so a translator controls the order. The time is always 24-hour.
    public static string Time(DateTimeOffset time) => time.ToString(Strings.Get(
        time.Date == DateTime.Today ? "Display.TimeToday"
        : time.Date > DateTime.Today.AddDays(-7) && time.Date < DateTime.Today ? "Display.TimeThisWeek"
        : "Display.TimeOlder"), Strings.Culture);

    public static string Day(DateTimeOffset time) =>
        time.Date == DateTime.Today ? Strings.Get("Display.Today")
        : time.Date == DateTime.Today.AddDays(-1) ? Strings.Get("Display.Yesterday")
        : time.ToString(Strings.Get(time.Year == DateTime.Today.Year ? "Display.DayThisYear" : "Display.DayOlder"), Strings.Culture);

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
    public string Title => Source.Address == SyncService.UnknownSender ? Display.Address(Source.Title) : Source.Title;
    /// <summary>Initials make no sense for a bare number.</summary>
    public static string InitialsOf(string title) => title.Any(char.IsLetter) ? title : "";
    public bool IsGroup => GroupAddress.IsGroup(Source.Address);
    public string InitialsName => InitialsOf(Title);
    public ImageSource? Photo { get; }
    /// <summary>As it was when the row was made, so it is seen to differ after midnight.</summary>
    public string Time { get; }
    public string Preview => (Source.Draft != "" ? Strings.Format("ConversationItem.Draft", Source.Draft) : LastSender + Display.Preview(Source.LastText)).ReplaceLineEndings(" ");
    /// <summary>The first name is enough to tell who wrote last in a group.</summary>
    private string LastSender => Source.LastSender == "" ? "" : FirstNameOf(Display.Address(Source.LastSender)) + ": ";
    private static string FirstNameOf(string sender) => sender.Any(char.IsLetter) ? sender.Split(' ')[0] : sender;
    public static string PinTextOf(bool pinned) => Strings.Get(pinned ? "ConversationItem.Unpin" : "ConversationItem.Pin");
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
    /// <summary>What a screen reader says: a list of facts about the conversation, each a whole phrase.</summary>
    public string AccessibleName => string.Join(", ", new[]
    {
        Phone is null ? Title : Strings.Format("ConversationItem.TitleOnPhone", Title, Phone.Name),
        Source.Pinned ? Strings.Get("ConversationItem.Pinned") : "",
        Unread == 1 ? Strings.Format("ConversationItem.Unread.One", Unread) : Unread > 1 ? Strings.Format("ConversationItem.Unread.Many", Unread) : "",
        Preview
    }.Where(part => part != ""));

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
/// <param name="nameOf">Who sent a message, for telling who reacted.</param>
public sealed partial class MessageItem(ShownMessage shown, StoredMessage? previous, bool canSend, Func<StoredMessage, string> nameOf) : INotifyPropertyChanged
{
    public string Day { get; private set; } = shown.Message.Time.Date == previous?.Time.Date ? "" : Display.Day(shown.Message.Time);
    public Visibility DayVisibility => Day == "" ? Visibility.Collapsed : Visibility.Visible;
    public StoredMessage Source { get; private set; } = shown.Message;
    /// <summary>Who wrote it, shown above the first of several messages from the same person in a group.</summary>
    public string Sender { get; private set; } = shown.Message.Sender is null || (shown.Message.Sender == previous?.Sender && shown.Message.Time.Date == previous.Time.Date) ? "" : shown.Message.Name ?? Display.Address(shown.Message.Sender);
    public Visibility SenderVisibility => Sender == "" ? Visibility.Collapsed : Visibility.Visible;
    public long Id => Source.Id;
    public string Text => Display.Text(Source.Text);
    public HorizontalAlignment Side => Source.IsOutgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    public Brush Background => Resource(Source.IsOutgoing ? "AccentFillColorDefaultBrush" : "IncomingBubbleBrush");
    public Brush Foreground => Resource(Source.IsOutgoing ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorPrimaryBrush");
    public bool CanRetry { get; private set; } = canSend && shown.Message.Status is MessageStatus.Failed or MessageStatus.Uncertain;
    public Visibility RetryVisibility => CanRetry ? Visibility.Visible : Visibility.Collapsed;
    public string Info { get; private set; } = InfoOf(shown.Message);
    /// <summary>Each emoji once, with the number of people if more than one gave it.</summary>
    public string Reactions { get; private set; } = string.Join("  ", shown.Reactions.GroupBy(r => r.Emoji)
        .Select(g => g.Count() > 1 ? $"{g.Key} {g.Count()}" : g.Key));
    public Visibility ReactionsVisibility => Reactions == "" ? Visibility.Collapsed : Visibility.Visible;
    /// <summary>Who reacted with what, for the tooltip and a screen reader.</summary>
    public string ReactionsName { get; private set; } = string.Join(", ", shown.Reactions.Select(r => $"{nameOf(r.From)} {r.Emoji}"));
    /// <summary>The reaction the user has given the message, if any.</summary>
    public string? OwnReaction { get; private set; } = shown.Reactions.FirstOrDefault(r => r.From.IsOutgoing)?.Emoji;
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Shows a new status in the bubble that is there already. Replacing it would make it blink. Returns false if the text itself differs.</summary>
    public bool Update(MessageItem newer)
    {
        if (newer.Source.Text != Source.Text || newer.Side != Side) return false;
        var changed = newer.Info != Info || newer.Day != Day || newer.CanRetry != CanRetry || newer.Sender != Sender
            || newer.Reactions != Reactions || newer.ReactionsName != ReactionsName;
        (Source, Info, Day, CanRetry, Sender, Reactions, ReactionsName, OwnReaction) =
            (newer.Source, newer.Info, newer.Day, newer.CanRetry, newer.Sender, newer.Reactions, newer.ReactionsName, newer.OwnReaction);
        if (!changed) return true;
        foreach (var name in new[] { nameof(Info), nameof(RetryVisibility), nameof(Day), nameof(DayVisibility), nameof(Sender), nameof(SenderVisibility),
                     nameof(Reactions), nameof(ReactionsVisibility), nameof(ReactionsName) }) PropertyChanged?.Invoke(this, new(name));
        return true;
    }

    private static string InfoOf(StoredMessage message) => Display.Time(message.Time) + message.Status switch
    {
        MessageStatus.Queued => " · " + Strings.Get("MessageItem.Queued"),
        MessageStatus.Sending => " · " + Strings.Get("MessageItem.Sending"),
        MessageStatus.Sent => " · " + Strings.Get("MessageItem.Sent"),
        MessageStatus.Failed => " · " + Strings.Get("MessageItem.Failed"),
        MessageStatus.Uncertain => " · " + Strings.Get("MessageItem.Uncertain"),
        _ => ""
    };

    private static Brush Resource(string key) => (Brush)Application.Current.Resources[key];
}

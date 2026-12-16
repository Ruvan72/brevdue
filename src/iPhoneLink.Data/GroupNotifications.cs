using iPhoneLink.Core.Ancs;
using iPhoneLink.Core.Map;

namespace iPhoneLink.Data;

/// <summary>
/// Finds out which messages from an iPhone belong to a group. Over MAP they look like private ones,
/// but the notification for the same message says who else it was sent to. Either of them can arrive first.
/// </summary>
internal sealed class GroupNotifications(MessageStore store, int phone)
{
    private const int MaxRemembered = 100, ComparedLength = 100;
    private static readonly TimeSpan NotificationWithin = TimeSpan.FromSeconds(3), ListensWithin = TimeSpan.FromSeconds(10), SameTime = TimeSpan.FromSeconds(2);
    private readonly Lock _lock = new(); // one message at a time is compared, so none is missed in between
    private readonly List<PhoneNotification> _recent = [];
    private DateTime _started, _listeningSince;

    public bool IsListening { get; private set; }

    /// <summary>The app has connected to the phone, and its notifications should follow in a moment.</summary>
    public void Start()
    {
        lock (_lock) _started = DateTime.UtcNow;
    }

    /// <summary>Returns true if it changed.</summary>
    public bool SetListening(bool value)
    {
        lock (_lock)
        {
            if (IsListening == value) return false;
            IsListening = value;
            if (value) _listeningSince = DateTime.UtcNow;
            return true;
        }
    }

    /// <summary>Returns true if a message that is already stored turned out to belong to a group.</summary>
    public bool Add(PhoneNotification notification)
    {
        if (notification.AppId != PhoneNotification.MessagesApp || notification.Time is not { } time) return false;
        lock (_lock)
        {
            // Everything the phone shows is reported again after each new connection.
            if (_recent.Any(n => n.Time == time && n.Title == notification.Title && n.Message == notification.Message)) return false;
            _recent.Add(notification);
            if (_recent.Count > MaxRemembered) _recent.RemoveAt(0);
            if (GroupHint.Clean(notification.Subtitle) == "") return false;
            var match = store.GetPrivate(phone, time - SameTime, time + SameTime)
                .Where(m => Matches(notification, m.Address, m.Text, m.Time)).OrderByDescending(m => IsFrom(notification, m.Address)).FirstOrDefault();
            if (match is null) return false;
            store.MoveToGroup(match, store.FindGroup(phone, match.Address, notification.Title, notification.Subtitle), match.Address);
            return true;
        }
    }

    /// <summary>Waits a moment for the notification, so a message for a group is not first shown as a private one.</summary>
    public async Task<StoredMessage?> StoreAsync(string sender, string text, DateTimeOffset time, Func<string?, StoredMessage?> save, CancellationToken ct)
    {
        for (var noticed = DateTime.UtcNow; ; await Task.Delay(100, ct))
            lock (_lock)
            {
                var found = _recent.Where(n => Matches(n, sender, text, time)).OrderByDescending(n => IsFrom(n, sender)).FirstOrDefault();
                if (found is not null) return save(GroupHint.Clean(found.Subtitle) == "" ? null : store.FindGroup(phone, sender, found.Title, found.Subtitle));
                // Just after connecting, the phone first has to report what it shows already.
                var isNew = DateTimeOffset.Now - time < TimeSpan.FromMinutes(2);
                var until = !IsListening ? _started + ListensWithin : (isNew && noticed > _listeningSince ? noticed : _listeningSince) + NotificationWithin;
                if (DateTime.UtcNow > until) return save(null);
            }
    }

    private bool Matches(PhoneNotification n, string sender, string text, DateTimeOffset time) =>
        (n.Time!.Value - time).Duration() <= SameTime
        // Pictures are described in the phone's own language in the notification, but not in the message.
        && (Start(n.Message) == Start(text) || (text.Contains(MmsText.AttachmentStart) && IsFrom(n, sender)));

    private bool IsFrom(PhoneNotification n, string sender)
    {
        var title = GroupHint.Clean(n.Title);
        return title == sender || title == store.GetTitle(phone, sender) || store.FindNumber(phone, title) is { } number && store.KeyFor(phone, number) == store.KeyFor(phone, sender);
    }

    /// <summary>The phone cuts off long texts in notifications.</summary>
    private static string Start(string text)
    {
        text = text.ReplaceLineEndings("\n").Trim();
        return text.Length > ComparedLength ? text[..ComparedLength] : text;
    }
}

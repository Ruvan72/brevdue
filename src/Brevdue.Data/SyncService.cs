using System.Globalization;
using System.Threading.Channels;
using Brevdue.Core;
using Brevdue.Core.Ancs;
using Brevdue.Core.Map;
using Brevdue.Core.Obex;
using Brevdue.Core.Pbap;

namespace Brevdue.Data;

public enum LinkState { Connecting, Connected, BluetoothMissing, BluetoothOff, PhoneNotFound, OutOfReach, AccessMissing, Busy, Disconnected }

public enum ContactsState { Unknown, Loading, Ready, AccessMissing, Failed }

/// <summary>
/// Keeps the store in step with one phone and reconnects by itself.
/// It never touches drafts. Events are raised on background threads.
/// </summary>
public sealed class SyncService(IPhoneGateway gateway, MessageStore store, int phone)
{
    private static readonly TimeSpan[] RetryDelays = [.. new[] { 2, 5, 10, 30 }.Select(s => TimeSpan.FromSeconds(s))];
    private const int ImportStep = 20, MaxNotifications = 5;
    private const ushort MaxHistory = 1000, PageSize = 100;
    /// <summary>The address of a sender the phone does not name. It is stored and part of keys, so it is the same in every language; the app translates it when it is shown.</summary>
    public const string UnknownSender = "Ukendt";
    private static readonly TimeSpan LookBackInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan WatchAgainAfter = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan BatteryAgainAfter = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan QueueLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan FailureComesWithin = TimeSpan.FromMinutes(1), NoticeComesWithin = TimeSpan.FromMinutes(10), ClocksDiffer = TimeSpan.FromSeconds(5);
    private readonly string _importedMeta = $"imported:{phone}", _contactsMeta = $"contacts:{phone}",
        _groupsMeta = $"groups:{phone}";
    private readonly GroupNotifications _notifications = new(store, phone);
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private Task _contacts = Task.CompletedTask;
    // What the phone called the messages it accepted, to know which one it later reports as not sent.
    private readonly Lock _sentLock = new();
    private readonly Dictionary<string, Accepted> _sentHandles = [];
    private readonly Dictionary<string, DateTime> _failedHandles = [];
    private DateTime _lookedBack;
    private bool _isIPhone;

    /// <param name="Receiver">As the phone names them.</param>
    private sealed record Accepted(long Id, string Receiver, DateTime Time)
    {
        /// <summary>The phone has shown a notification about a message to this receiver.</summary>
        public bool IsNamed { get; set; }
    }

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Shorter while something is unread, to notice soon when it is read on the phone.</summary>
    public TimeSpan UnreadPollInterval { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public LinkState State { get; private set; } = LinkState.Connecting;

    public ContactsState Contacts { get; private set; } = store.GetMeta($"contacts:{phone}") is { Length: > 0 } ? ContactsState.Ready : ContactsState.Unknown;

    public event Action<LinkState>? StateChanged;
    public event Action<ContactsState>? ContactsChanged;
    /// <summary>False when an iPhone does not tell which messages belong to a group.</summary>
    public bool KnowsGroups => _notifications.IsListening;
    public event Action? GroupsChanged;
    /// <summary>In percent. Null while the phone is away, and for a phone that does not tell.</summary>
    public int? Battery { get; private set; }
    public event Action? BatteryChanged;
    /// <summary>Messages, their status or contacts changed.</summary>
    public event Action? DataChanged;
    /// <summary>A new unread message arrived (not raised for the first import).</summary>
    public event Action<StoredMessage>? MessageArrived;

    /// <summary>Syncs, sends or reconnects now instead of at the next interval.</summary>
    public void Wake() => _wake.Writer.TryWrite(true);

    public void Send(string address, string text)
    {
        store.Queue(phone, address, text);
        DataChanged?.Invoke();
        Wake();
    }

    public void Retry(long id)
    {
        store.Retry(id);
        DataChanged?.Invoke();
        Wake();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        gateway.MessagesChanged += OnPhoneEvent;
        var failures = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // Otherwise keep showing the state while retrying, instead of flickering.
                    if (State is LinkState.Connected or LinkState.Disconnected) SetState(LinkState.Connecting);
                    await RunSessionAsync(() => failures = 0, ct);
                }
                catch (Exception) when (ct.IsCancellationRequested) { return; }
                catch (PhoneBusyException) { SetState(LinkState.Busy); }
                catch (PhoneAccessException) { SetState(LinkState.AccessMissing); }
                catch (PhoneOutOfReachException) { SetState(LinkState.OutOfReach); }
                catch (BluetoothMissingException) { SetState(LinkState.BluetoothMissing); }
                catch (BluetoothOffException) { SetState(LinkState.BluetoothOff); }
                catch (PhoneNotFoundException)
                {
                    ForgetContactsState(); // access must be given again after a new pairing
                    SetState(LinkState.PhoneNotFound);
                }
                catch (Exception) { SetState(LinkState.Disconnected); } // any link error: start over
                ExpireQueue();
                await WaitAsync(RetryDelays[Math.Min(failures++, RetryDelays.Length - 1)], ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            gateway.MessagesChanged -= OnPhoneEvent;
            await _contacts; // nothing may be stored after the phone has been stopped
        }
    }

    private async Task RunSessionAsync(Action connected, CancellationToken ct)
    {
        MapClient map;
        using (var timeout = Timeout(ct))
        {
            map = new MapClient(await gateway.OpenMessagesAsync(timeout.Token));
            try
            {
                await map.ConnectAsync(timeout.Token);
                await gateway.StartNotificationServerAsync();
                await map.SetNotificationsAsync(true, timeout.Token);
            }
            catch (Exception e)
            {
                await map.DisposeAsync();
                if (e is ObexException) throw new PhoneAccessException(); // the phone answered, but refused
                throw;
            }
        }
        await using (map)
        {
            connected();
            SetState(LinkState.Connected);
            lock (_sentLock) // handles may be reused in a new session
            {
                _sentHandles.Clear();
                _failedHandles.Clear();
            }
            _isIPhone = store.GetPhones().Any(p => p.Id == phone && p.IsIPhone);
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var watching = Task.WhenAll(_isIPhone ? WatchNotificationsAsync(ended.Token) : Task.CompletedTask, WatchBatteryAsync(ended.Token));
            try
            {
                while (true)
                {
                    var firstImport = store.GetMeta(_importedMeta) != "1";
                    // Messages from before the app knew about groups are looked at again once.
                    var findGroups = !_isIPhone && store.GetMeta(_groupsMeta) != "1";
                    await FindNotSentAsync(map, ct);
                    await SyncInboxAsync(map, firstImport, findGroups, ct);
                    await SyncSentAsync(map, firstImport, findGroups, ct);
                    if (firstImport) store.SetMeta(_importedMeta, "1");
                    if (findGroups) store.SetMeta(_groupsMeta, "1");
                    await SendQueueAsync(map, ct);
                    if (_contacts.IsCompleted && ContactsAreOld()) _contacts = SyncContactsAsync(ct);
                    await WaitAsync(store.HasRecentUnread(phone) ? UnreadPollInterval : PollInterval, ct);
                }
            }
            finally
            {
                await ended.CancelAsync();
                await watching;
            }
        }
    }

    /// <summary>An iPhone only tells which group a message belongs to in its notifications. Messages work without them.</summary>
    private async Task WatchNotificationsAsync(CancellationToken ct)
    {
        void SetListening(bool value)
        {
            if (_notifications.SetListening(value)) GroupsChanged?.Invoke();
        }
        _notifications.Start();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Run(() => gateway.WatchNotificationsAsync(() => SetListening(true), n =>
                {
                    NoticeNotSent(n);
                    if (!_notifications.Add(n)) return;
                    store.AddSentFromOtherPhones();
                    DataChanged?.Invoke();
                }, ct), ct);
            }
            catch (Exception) { } // out of reach, or another program is using them: tried again in a moment
            SetListening(false);
            try { await Task.Delay(WatchAgainAfter, ct); }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>A level from earlier would mislead, so it is forgotten as soon as the phone stops telling.</summary>
    private async Task WatchBatteryAsync(CancellationToken ct)
    {
        void Set(int? level)
        {
            if (Battery == level) return;
            Battery = level;
            BatteryChanged?.Invoke();
        }
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Run(() => gateway.WatchBatteryAsync(level => Set(level), ct), ct); }
            catch (Exception) { } // the phone does not tell, or the connection was lost: tried again in a moment
            Set(null);
            try { await Task.Delay(BatteryAgainAfter, ct); }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>
    /// An iPhone only offers the latest 10 messages, an Android phone all of them. After the first time, only as many as needed
    /// to reach one that is known already, or the given time. Oldest first, so nothing is skipped if the link breaks halfway.
    /// </summary>
    private async Task<IReadOnlyList<MapMessageInfo>> ListAsync(MapClient map, string folder, bool everything, Func<MapMessageInfo, string?> keyOf,
        DateTimeOffset? backTo, CancellationTokenSource timeout)
    {
        if (everything) return [.. (await map.ListAsync(folder, MaxHistory, timeout.Token)).Reverse()];
        var all = new List<MapMessageInfo>();
        var handles = new HashSet<string>();
        for (ushort offset = 0; offset < MaxHistory; offset += PageSize)
        {
            timeout.CancelAfter(OperationTimeout);
            var page = await map.ListAsync(folder, PageSize, timeout.Token, offset);
            // A message that arrives in between moves the others, so some can come twice.
            var fresh = page.Where(m => handles.Add(m.Handle)).ToList();
            all.AddRange(fresh);
            if (page.Count < PageSize || fresh.Count == 0) break;
            var reachedKnown = page.Any(m => keyOf(m) is { } key && store.IsKnown(key));
            if (reachedKnown && (backTo is null || ParseTime(page[^1].DateTime) <= backTo)) break;
        }
        all.Reverse();
        return all;
    }

    // Handles may be reused in a new session, so a message is recognised by its content.
    private string InboxKey(MapMessageInfo info) => $"{phone}:{SenderOf(info)}\n{info.DateTime}\n{info.Subject}";
    private string? SentKey(MapMessageInfo info) => info.RecipientAddress is { Length: > 0 } recipient ? $"{phone}:sent\n{recipient}\n{info.DateTime}\n{info.Subject}" : null;
    private static string SenderOf(MapMessageInfo info) => info.SenderAddress is { Length: > 0 } a ? a : info.SenderName is { Length: > 0 } n ? n : UnknownSender;

    /// <summary>A long history takes minutes to fetch. Meanwhile the user can see what is there and send messages.</summary>
    private async Task PauseImportAsync(MapClient map, CancellationTokenSource timeout, CancellationToken ct)
    {
        timeout.CancelAfter(System.Threading.Timeout.InfiniteTimeSpan); // sending has its own
        DataChanged?.Invoke();
        await SendQueueAsync(map, ct);
    }

    private async Task SyncInboxAsync(MapClient map, bool firstImport, bool findGroups, CancellationToken ct)
    {
        using var timeout = Timeout(ct);
        var changed = false;
        var added = 0;
        // Older ones are only looked at now and then, to see if they have been read on the phone.
        DateTimeOffset? backTo = null;
        if (DateTime.UtcNow - _lookedBack > LookBackInterval) (backTo, _lookedBack) = (store.OldestToSettle(phone), DateTime.UtcNow);
        var list = await ListAsync(map, "inbox", firstImport || findGroups, InboxKey, backTo, timeout);
        if (!_isIPhone) LearnOwnNumbers(list);
        for (var i = 0; i < list.Count; i++)
        {
            var info = list[i];
            timeout.CancelAfter(OperationTimeout); // for each message, as there can be many
            var (sender, dedupe) = (SenderOf(info), InboxKey(info));
            if (store.IsKnown(dedupe))
            {
                // One way only: unread on the phone does not undo reading on the PC.
                if (info.IsRead && store.MarkReadOnPhone(dedupe)) changed = true;
                if (store.ShouldTellPhone(dedupe))
                {
                    if (!info.IsRead)
                        try { await map.SetReadAsync(info.Handle, timeout.Token); }
                        catch (ObexException) { } // refused: asking again would not help
                    store.PhoneTold(dedupe); // not reached if the link broke, so it is retried
                }
                if (findGroups && await MoveToGroupAsync(map, info, dedupe, sender, timeout.Token))
                {
                    changed = true;
                    if (++added % ImportStep == 0) await PauseImportAsync(map, timeout, ct);
                }
                continue;
            }
            var (text, group) = await GetContentAsync(map, info, timeout.Token);
            var time = ParseTime(info.DateTime);
            StoredMessage? Store(string? group) =>
                store.AddIncoming(phone, group ?? sender, info.SenderName, text, time, info.IsRead, dedupe, group is null ? null : sender);
            var stored = _isIPhone ? await _notifications.StoreAsync(sender, text, time, Store, ct) : Store(group);
            if (stored is null) continue;
            changed = true;
            // After a long pause the number of unread messages says enough.
            if (!firstImport && !info.IsRead && i >= list.Count - MaxNotifications) MessageArrived?.Invoke(stored);
            if (++added % ImportStep == 0) await PauseImportAsync(map, timeout, ct);
        }
        if (!changed) return;
        store.AddSentFromOtherPhones();
        DataChanged?.Invoke();
    }

    /// <summary>What was written on the phone itself. An iPhone does not share it.</summary>
    private async Task SyncSentAsync(MapClient map, bool firstImport, bool findGroups, CancellationToken ct)
    {
        using var timeout = Timeout(ct);
        IReadOnlyList<MapMessageInfo> sent;
        try { sent = await ListAsync(map, "sent", firstImport || findGroups, SentKey, null, timeout); }
        catch (ObexException) { return; } // not shared, or busy right now: asked again next time
        var changed = false;
        var added = 0;
        foreach (var info in sent)
        {
            timeout.CancelAfter(OperationTimeout);
            if (SentKey(info) is not { } dedupe) continue;
            if (!store.IsKnown(dedupe))
            {
                var (text, group) = await GetContentAsync(map, info, timeout.Token);
                store.AddSent(phone, group ?? info.RecipientAddress!, group is null ? info.RecipientName : null, text, ParseTime(info.DateTime), dedupe);
            }
            else if (!findGroups || !await MoveToGroupAsync(map, info, dedupe, null, timeout.Token)) continue;
            changed = true;
            if (++added % ImportStep == 0) await PauseImportAsync(map, timeout, ct);
        }
        if (changed) DataChanged?.Invoke();
    }

    /// <summary>The text, and the address of the group if an Android phone tells that the message belongs to one.</summary>
    private async Task<(string Text, string? Group)> GetContentAsync(MapClient map, MapMessageInfo info, CancellationToken ct)
    {
        var (text, group) = (info.Subject, (string?)null);
        // An iPhone needs to be asked for attachments to mention them; an Android phone would send the whole picture.
        try
        {
            var message = await map.GetAsync(info.Handle, attachments: info.Type != "MMS", ct);
            (text, group) = (message.Text, GroupOf(message.People));
        }
        catch (ObexException) { } // deleted in the meantime, or unreadable: keep the preview text
        return (text.Length > 0 || info.Type != "MMS" ? text : MmsText.Attachment, group);
    }

    private string? GroupOf(IReadOnlyList<string> people)
    {
        // Without knowing the phone's own number, a private conversation would look like a group of two.
        if (people.Count < 3 || store.GetOwnNumbers(phone) is not { Count: > 0 } own) return null;
        var members = people.Where(PhoneAddress.CanReply).DistinctBy(p => store.KeyFor(phone, p))
            .Where(p => !own.Contains(store.PersonFor(phone, p))).ToList();
        return members.Count > 1 ? GroupAddress.Of(members) : null;
    }

    private async Task<bool> MoveToGroupAsync(MapClient map, MapMessageInfo info, string dedupe, string? sender, CancellationToken ct)
    {
        if (info.Type != "MMS" || (await GetContentAsync(map, info, ct)).Group is not { } group) return false;
        if (store.Find(dedupe) is not { } message || message.Conversation == store.KeyFor(phone, group)) return false;
        store.MoveToGroup(message, group, sender);
        return true;
    }

    /// <summary>The receiver of an SMS is the phone itself. There can be two SIM cards.</summary>
    private void LearnOwnNumbers(IReadOnlyList<MapMessageInfo> inbox)
    {
        static bool IsNumber(string? address) => address is not null && PhoneAddress.CanReply(address) && !GroupAddress.IsGroup(address);
        var known = store.GetOwnNumbers(phone) ?? [];
        var receivers = inbox.Where(m => IsNumber(m.RecipientAddress) && m.RecipientAddress != m.SenderAddress)
            .GroupBy(m => store.PersonFor(phone, m.RecipientAddress!)).ToList();
        var own = receivers.Where(r => r.Any(m => m.Type.StartsWith("SMS"))).Select(r => r.Key).Union(known).ToList();
        // A phone that has only received MMS and RCS: the one that occurs most, as another member of a group can also be a receiver.
        if (own.Count == 0 && receivers.MaxBy(r => r.Count()) is { } most) own.Add(most.Key);
        if (own.Count > known.Count) store.SetOwnNumbers(phone, own);
    }

    private async Task SendQueueAsync(MapClient map, CancellationToken ct)
    {
        ExpireQueue();
        while (store.NextQueued(phone) is { } message)
        {
            if (!store.StartSending(message.Id)) continue; // deleted in the meantime
            using var timeout = Timeout(ct);
            DataChanged?.Invoke();
            var result = MessageStatus.Uncertain;
            try
            {
                var members = GroupAddress.MembersOf(message.Address);
                var handle = await map.SendAsync(members.Count > 0 ? members : [message.Address], message.Text, asMms: members.Count > 0 && !_isIPhone, timeout.Token);
                result = HasFailedAlready(handle, message) ? MessageStatus.Failed : MessageStatus.Sent;
            }
            catch (Exception e) when (e is ObexException or ArgumentException) { result = MessageStatus.Failed; } // clear refusal
            finally
            {
                // On a broken link the outcome is unknown. Resending could duplicate it, so the user decides.
                store.SetStatus(message.Id, result);
                DataChanged?.Invoke();
            }
        }
    }

    /// <summary>The phone accepts a message before it tries to send it, and reports afterwards if that failed.</summary>
    private void OnPhoneEvent(MapEvent e)
    {
        if (e is { Type: "SendingFailure" or "DeliveryFailure", Handle: { Length: > 0 } handle })
        {
            Accepted? sent;
            lock (_sentLock)
                if (!_sentHandles.Remove(handle, out sent)) _failedHandles[handle] = DateTime.UtcNow; // can come before the handle is known
            if (sent is not null)
            {
                store.SetStatus(sent.Id, MessageStatus.Failed);
                DataChanged?.Invoke();
            }
        }
        Wake();
    }

    private bool HasFailedAlready(string? handle, StoredMessage message)
    {
        if (handle is not { Length: > 0 }) return false;
        var receiver = store.GetTitle(phone, message.Address);
        lock (_sentLock)
        {
            if (_failedHandles.Remove(handle, out var failed) && DateTime.UtcNow - failed < FailureComesWithin) return true;
            _sentHandles[handle] = new(message.Id, receiver, DateTime.UtcNow);
            return false;
        }
    }

    /// <summary>
    /// An iPhone does not report a message it could not send. It shows a notification that names the receiver,
    /// in the phone's own language, and keeps the message in its outbox.
    /// </summary>
    private void NoticeNotSent(PhoneNotification n)
    {
        if (n.AppId != PhoneNotification.MessagesApp || n.Event.Kind != AncsEventKind.Added || n.Event.IsPreExisting) return;
        var named = false;
        lock (_sentLock)
            foreach (var sent in _sentHandles.Values.Where(s => n.Message.Contains(s.Receiver) && !(n.Time?.UtcDateTime < s.Time - ClocksDiffer)))
                named = sent.IsNamed = true;
        if (named) Wake();
    }

    /// <summary>The notification alone could be a message that mentions the receiver, so the outbox decides.</summary>
    private async Task FindNotSentAsync(MapClient map, CancellationToken ct)
    {
        lock (_sentLock)
        {
            foreach (var (handle, sent) in _sentHandles.Where(s => DateTime.UtcNow - s.Value.Time > NoticeComesWithin).ToList()) _sentHandles.Remove(handle);
            if (!_sentHandles.Values.Any(s => s.IsNamed)) return;
        }
        using var timeout = Timeout(ct);
        IReadOnlyList<MapMessageInfo> outbox;
        try { outbox = await map.ListAsync("outbox", PageSize, timeout.Token); }
        catch (Exception e) when (e is ObexException or System.Xml.XmlException) { return; } // not shared, or empty: asked again next time
        var changed = false;
        foreach (var info in outbox)
        {
            Accepted? sent;
            lock (_sentLock)
                if (!_sentHandles.TryGetValue(info.Handle, out sent) || !sent.IsNamed || !_sentHandles.Remove(info.Handle)) continue;
            store.SetStatus(sent.Id, MessageStatus.Failed);
            changed = true;
        }
        if (changed) DataChanged?.Invoke();
    }

    /// <summary>A message should not suddenly go out many hours after it was written.</summary>
    private void ExpireQueue()
    {
        while (store.NextQueued(phone) is { } message && DateTimeOffset.Now - message.Time > QueueLifetime)
        {
            store.SetStatus(message.Id, MessageStatus.Failed);
            DataChanged?.Invoke();
        }
    }

    private bool ContactsAreOld() => (_isIPhone && store.GetOwnNumbers(phone) is null) ||
        !DateTimeOffset.TryParse(store.GetMeta(_contactsMeta), CultureInfo.InvariantCulture, out var last) || DateTimeOffset.Now - last > TimeSpan.FromHours(12);

    private async Task SyncContactsAsync(CancellationToken ct)
    {
        // Otherwise keep showing the outcome while retrying, instead of flickering.
        if (Contacts == ContactsState.Unknown) SetContacts(ContactsState.Loading);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            await using var pbap = new PbapClient(await gateway.OpenContactsAsync(timeout.Token));
            await pbap.ConnectAsync(timeout.Token);
            var contacts = await pbap.GetContactsAsync(timeout.Token);
            if (contacts.Count == 0)
            {
                // Keeps the names already stored. An empty list usually means that the phone does not share its contacts.
                SetContacts(ContactsState.AccessMissing);
                return;
            }
            await Task.Run(() =>
            {
                store.ReplaceContacts(phone, contacts);
                if (!_isIPhone) return;
                store.SetOwnNumbers(phone, contacts[0].PhoneNumbers); // the first card is always the phone's own
                store.AddSentFromOtherPhones();
            }, timeout.Token);
            store.SetMeta(_contactsMeta, DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
            SetContacts(ContactsState.Ready);
            DataChanged?.Invoke();
        }
        // Messages work without contacts; retried at the next poll.
        catch (Exception e) when (e is PhoneAccessException or ObexException) { SetContacts(ContactsState.AccessMissing); }
        catch (Exception) { SetContacts(ContactsState.Failed); }
    }

    private void ForgetContactsState()
    {
        store.SetMeta(_contactsMeta, "");
        SetContacts(ContactsState.Unknown);
    }

    private void SetContacts(ContactsState state)
    {
        if (Contacts == state) return;
        Contacts = state;
        ContactsChanged?.Invoke(state);
    }

    private CancellationTokenSource Timeout(CancellationToken ct)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        source.CancelAfter(OperationTimeout);
        return source;
    }

    private async Task WaitAsync(TimeSpan time, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(time);
        try { await _wake.Reader.ReadAsync(limit.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    private void SetState(LinkState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(state);
    }

    /// <summary>MAP times are local to the phone, optionally with an offset.</summary>
    private static DateTimeOffset ParseTime(string value) =>
        DateTimeOffset.TryParseExact(value, ["yyyyMMdd'T'HHmmss", "yyyyMMdd'T'HHmmsszzz"], CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal, out var time) ? time : DateTimeOffset.Now;
}

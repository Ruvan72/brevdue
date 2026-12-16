using System.Globalization;
using System.Threading.Channels;
using iPhoneLink.Core;
using iPhoneLink.Core.Map;
using iPhoneLink.Core.Obex;
using iPhoneLink.Core.Pbap;

namespace iPhoneLink.Data;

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
    private static readonly TimeSpan LookBackInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan QueueLifetime = TimeSpan.FromHours(1);
    private readonly string _importedMeta = $"imported:{phone}", _contactsMeta = $"contacts:{phone}";
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private Task _contacts = Task.CompletedTask;
    private DateTime _lookedBack;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Shorter while something is unread, to notice soon when it is read on the phone.</summary>
    public TimeSpan UnreadPollInterval { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public LinkState State { get; private set; } = LinkState.Connecting;

    public ContactsState Contacts { get; private set; } = store.GetMeta($"contacts:{phone}") is { Length: > 0 } ? ContactsState.Ready : ContactsState.Unknown;

    public event Action<LinkState>? StateChanged;
    public event Action<ContactsState>? ContactsChanged;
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
        gateway.MessagesChanged += Wake;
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
        finally { gateway.MessagesChanged -= Wake; }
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
            while (true)
            {
                var firstImport = store.GetMeta(_importedMeta) != "1";
                await SyncInboxAsync(map, firstImport, ct);
                await SyncSentAsync(map, firstImport, ct);
                if (firstImport) store.SetMeta(_importedMeta, "1");
                await SendQueueAsync(map, ct);
                if (_contacts.IsCompleted && ContactsAreOld()) _contacts = SyncContactsAsync(ct);
                await WaitAsync(store.HasRecentUnread(phone) ? UnreadPollInterval : PollInterval, ct);
            }
        }
    }

    /// <summary>
    /// An iPhone only offers the latest 10 messages, an Android phone all of them. After the first time, only as many as needed
    /// to reach one that is known already, or the given time. Oldest first, so nothing is skipped if the link breaks halfway.
    /// </summary>
    private async Task<IReadOnlyList<MapMessageInfo>> ListAsync(MapClient map, string folder, bool firstImport, Func<MapMessageInfo, string?> keyOf,
        DateTimeOffset? backTo, CancellationTokenSource timeout)
    {
        if (firstImport) return [.. (await map.ListAsync(folder, MaxHistory, timeout.Token)).Reverse()];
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
    private static string SenderOf(MapMessageInfo info) => info.SenderAddress is { Length: > 0 } a ? a : info.SenderName is { Length: > 0 } n ? n : "Ukendt";

    /// <summary>A long history takes minutes to fetch. Meanwhile the user can see what is there and send messages.</summary>
    private async Task PauseImportAsync(MapClient map, CancellationTokenSource timeout, CancellationToken ct)
    {
        timeout.CancelAfter(System.Threading.Timeout.InfiniteTimeSpan); // sending has its own
        DataChanged?.Invoke();
        await SendQueueAsync(map, ct);
    }

    private async Task SyncInboxAsync(MapClient map, bool firstImport, CancellationToken ct)
    {
        using var timeout = Timeout(ct);
        var changed = false;
        var added = 0;
        // Older ones are only looked at now and then, to see if they have been read on the phone.
        DateTimeOffset? backTo = null;
        if (DateTime.UtcNow - _lookedBack > LookBackInterval) (backTo, _lookedBack) = (store.OldestToSettle(phone), DateTime.UtcNow);
        var list = await ListAsync(map, "inbox", firstImport, InboxKey, backTo, timeout);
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
                continue;
            }
            var text = await GetTextAsync(map, info, timeout.Token);
            var stored = store.AddIncoming(phone, sender, info.SenderName, text, ParseTime(info.DateTime), info.IsRead, dedupe);
            if (stored is null) continue;
            changed = true;
            // After a long pause the number of unread messages says enough.
            if (!firstImport && !info.IsRead && i >= list.Count - MaxNotifications) MessageArrived?.Invoke(stored);
            if (++added % ImportStep == 0) await PauseImportAsync(map, timeout, ct);
        }
        if (changed) DataChanged?.Invoke();
    }

    /// <summary>What was written on the phone itself. An iPhone does not share it.</summary>
    private async Task SyncSentAsync(MapClient map, bool firstImport, CancellationToken ct)
    {
        using var timeout = Timeout(ct);
        IReadOnlyList<MapMessageInfo> sent;
        try { sent = await ListAsync(map, "sent", firstImport, SentKey, null, timeout); }
        catch (ObexException) { return; } // not shared, or busy right now: asked again next time
        var changed = false;
        var added = 0;
        foreach (var info in sent)
        {
            timeout.CancelAfter(OperationTimeout);
            if (SentKey(info) is not { } dedupe || store.IsKnown(dedupe)) continue;
            store.AddSent(phone, info.RecipientAddress!, info.RecipientName, await GetTextAsync(map, info, timeout.Token), ParseTime(info.DateTime), dedupe);
            changed = true;
            if (++added % ImportStep == 0) await PauseImportAsync(map, timeout, ct);
        }
        if (changed) DataChanged?.Invoke();
    }

    private static async Task<string> GetTextAsync(MapClient map, MapMessageInfo info, CancellationToken ct)
    {
        var text = info.Subject;
        // An iPhone needs to be asked for attachments to mention them; an Android phone would send the whole picture.
        try { text = (await map.GetAsync(info.Handle, attachments: info.Type != "MMS", ct)).Text; }
        catch (ObexException) { } // deleted in the meantime, or unreadable: keep the preview text
        return text.Length > 0 || info.Type != "MMS" ? text : MmsText.Attachment;
    }

    private async Task SendQueueAsync(MapClient map, CancellationToken ct)
    {
        ExpireQueue();
        while (store.NextQueued(phone) is { } message)
        {
            using var timeout = Timeout(ct);
            store.SetStatus(message.Id, MessageStatus.Sending);
            DataChanged?.Invoke();
            var result = MessageStatus.Uncertain;
            try
            {
                await map.SendAsync(message.Address, message.Text, timeout.Token);
                result = MessageStatus.Sent;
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

    /// <summary>A message should not suddenly go out many hours after it was written.</summary>
    private void ExpireQueue()
    {
        while (store.NextQueued(phone) is { } message && DateTimeOffset.Now - message.Time > QueueLifetime)
        {
            store.SetStatus(message.Id, MessageStatus.Failed);
            DataChanged?.Invoke();
        }
    }

    private bool ContactsAreOld() =>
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
            await Task.Run(() => store.ReplaceContacts(phone, contacts), timeout.Token);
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

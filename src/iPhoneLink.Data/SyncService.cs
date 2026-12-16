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
    private static readonly TimeSpan QueueLifetime = TimeSpan.FromHours(1);
    private readonly string _importedMeta = $"imported:{phone}", _contactsMeta = $"contacts:{phone}";
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private Task _contacts = Task.CompletedTask;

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
            var hasSent = true;
            while (true)
            {
                var firstImport = store.GetMeta(_importedMeta) != "1";
                await SyncInboxAsync(map, firstImport, ct);
                if (hasSent) hasSent = await SyncSentAsync(map, firstImport, ct);
                if (firstImport) store.SetMeta(_importedMeta, "1");
                await SendQueueAsync(map, ct);
                if (_contacts.IsCompleted && ContactsAreOld()) _contacts = SyncContactsAsync(ct);
                await WaitAsync(store.HasUnread(phone) ? UnreadPollInterval : PollInterval, ct);
            }
        }
    }

    /// <summary>An iPhone only offers the latest 10 messages, an Android phone all of them. After the first time only new ones are needed.</summary>
    private static ushort ListSize(bool firstImport) => firstImport ? (ushort)1000 : (ushort)100;

    private async Task SyncInboxAsync(MapClient map, bool firstImport, CancellationToken ct)
    {
        using var timeout = Timeout(ct);
        var changed = false;
        // Oldest first keeps the order when times are equal.
        foreach (var info in (await map.ListAsync("inbox", ListSize(firstImport), timeout.Token)).Reverse())
        {
            timeout.CancelAfter(OperationTimeout); // for each message, as there can be many
            // Handles may be reused in a new session, so a message is recognised by its content.
            var sender = info.SenderAddress is { Length: > 0 } a ? a : info.SenderName is { Length: > 0 } n ? n : "Ukendt";
            var dedupe = $"{phone}:{sender}\n{info.DateTime}\n{info.Subject}";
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
            if (!firstImport && !info.IsRead) MessageArrived?.Invoke(stored);
        }
        if (changed) DataChanged?.Invoke();
    }

    /// <summary>What was written on the phone itself. Returns false if the phone does not share it; an iPhone does not.</summary>
    private async Task<bool> SyncSentAsync(MapClient map, bool firstImport, CancellationToken ct)
    {
        using var timeout = Timeout(ct);
        IReadOnlyList<MapMessageInfo> sent;
        try { sent = await map.ListAsync("sent", ListSize(firstImport), timeout.Token); }
        catch (ObexException) { return false; }
        var changed = false;
        foreach (var info in sent.Reverse())
        {
            timeout.CancelAfter(OperationTimeout);
            if (info.RecipientAddress is not { Length: > 0 } recipient) continue;
            var dedupe = $"{phone}:sent\n{recipient}\n{info.DateTime}\n{info.Subject}";
            if (store.IsKnown(dedupe)) continue;
            store.AddSent(phone, recipient, info.RecipientName, await GetTextAsync(map, info, timeout.Token), ParseTime(info.DateTime), dedupe);
            changed = true;
        }
        if (changed) DataChanged?.Invoke();
        return true;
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

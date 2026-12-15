using System.Globalization;
using System.Threading.Channels;
using iPhoneLink.Core;
using iPhoneLink.Core.Map;
using iPhoneLink.Core.Obex;
using iPhoneLink.Core.Pbap;

namespace iPhoneLink.Data;

public enum LinkState { Connecting, Connected, PhoneNotFound, OutOfReach, AccessMissing, Busy, Disconnected }

/// <summary>
/// Keeps the store in step with the phone and reconnects by itself.
/// It never touches drafts. Events are raised on background threads.
/// </summary>
public sealed class SyncService(IPhoneGateway gateway, MessageStore store)
{
    private static readonly TimeSpan[] RetryDelays = [.. new[] { 2, 5, 10, 30 }.Select(s => TimeSpan.FromSeconds(s))];
    private static readonly TimeSpan QueueLifetime = TimeSpan.FromHours(1);
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private Task _contacts = Task.CompletedTask;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Shorter while something is unread, to notice soon when it is read on the phone.</summary>
    public TimeSpan UnreadPollInterval { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public LinkState State { get; private set; } = LinkState.Connecting;

    public event Action<LinkState>? StateChanged;
    /// <summary>Messages, their status or contacts changed.</summary>
    public event Action? DataChanged;
    /// <summary>A new unread message arrived (not raised for the first import).</summary>
    public event Action<StoredMessage>? MessageArrived;

    /// <summary>Syncs, sends or reconnects now instead of at the next interval.</summary>
    public void Wake() => _wake.Writer.TryWrite(true);

    public void Send(string address, string text)
    {
        store.Queue(address, text);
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
                catch (PhoneNotFoundException) { SetState(LinkState.PhoneNotFound); }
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
            catch
            {
                await map.DisposeAsync();
                throw;
            }
        }
        await using (map)
        {
            connected();
            SetState(LinkState.Connected);
            while (true)
            {
                await SyncInboxAsync(map, ct);
                await SendQueueAsync(map, ct);
                if (_contacts.IsCompleted && ContactsAreOld()) _contacts = SyncContactsAsync(ct);
                await WaitAsync(store.HasUnread() ? UnreadPollInterval : PollInterval, ct);
            }
        }
    }

    private async Task SyncInboxAsync(MapClient map, CancellationToken ct)
    {
        using var timeout = Timeout(ct);
        var firstImport = store.GetMeta("imported") is null;
        var changed = false;
        // The phone only offers the latest few messages; oldest first keeps the order when times are equal.
        foreach (var info in (await map.ListAsync("inbox", 100, timeout.Token)).Reverse())
        {
            // Handles may be reused in a new session, so a message is recognised by its content.
            var sender = info.SenderAddress is { Length: > 0 } a ? a : info.SenderName is { Length: > 0 } n ? n : "Ukendt";
            var dedupe = $"{sender}\n{info.DateTime}\n{info.Subject}";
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
            var text = info.Subject;
            try { text = (await map.GetAsync(info.Handle, timeout.Token)).Text; }
            catch (ObexException) { } // deleted in the meantime, or unreadable: keep the preview text
            var stored = store.AddIncoming(sender, info.SenderName, text, ParseTime(info.DateTime), info.IsRead, dedupe);
            if (stored is null) continue;
            changed = true;
            if (!firstImport && !info.IsRead) MessageArrived?.Invoke(stored);
        }
        if (firstImport) store.SetMeta("imported", "1");
        if (changed) DataChanged?.Invoke();
    }

    private async Task SendQueueAsync(MapClient map, CancellationToken ct)
    {
        ExpireQueue();
        while (store.NextQueued() is { } message)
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
        while (store.NextQueued() is { } message && DateTimeOffset.Now - message.Time > QueueLifetime)
        {
            store.SetStatus(message.Id, MessageStatus.Failed);
            DataChanged?.Invoke();
        }
    }

    private bool ContactsAreOld() =>
        !DateTimeOffset.TryParse(store.GetMeta("contacts"), CultureInfo.InvariantCulture, out var last) || DateTimeOffset.Now - last > TimeSpan.FromHours(12);

    private async Task SyncContactsAsync(CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            await using var pbap = new PbapClient(await gateway.OpenContactsAsync(timeout.Token));
            await pbap.ConnectAsync(timeout.Token);
            var contacts = await pbap.GetContactsAsync(timeout.Token);
            await Task.Run(() => store.ReplaceContacts(contacts), timeout.Token);
            store.SetMeta("contacts", DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
            DataChanged?.Invoke();
        }
        catch (Exception) { } // messages work without contacts; retried at the next poll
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

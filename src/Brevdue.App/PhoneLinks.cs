using Brevdue.Bluetooth;
using Brevdue.Data;

namespace Brevdue.App;

/// <summary>One phone in use and its own connection, so one phone can be away without disturbing another.</summary>
public sealed class PhoneLink
{
    private readonly CancellationTokenSource _stop = new();
    private readonly LinkState? _fixedState;
    private Task _running = Task.CompletedTask;

    internal PhoneLink(Phone phone, SyncService sync, LinkState? fixedState = null) => (Phone, Sync, _fixedState) = (phone, sync, fixedState);

    public Phone Phone { get; internal set; }
    public SyncService Sync { get; }
    public int Id => Phone.Id;
    public string Name => Phone.Name;
    public LinkState State => _fixedState ?? Sync.State;
    public bool KnowsGroups => _fixedState is not null || Sync.KnowsGroups;
    /// <summary>In percent, or null when the phone does not tell. In demo mode an iPhone has a level, as a real one would.</summary>
    public int? Battery => _fixedState is null ? Sync.Battery : Phone.IsIPhone ? 86 : null;

    internal void Start(Task after) => _running = Task.Run(async () =>
    {
        await after; // two connections to the same phone would block each other
        await Sync.RunAsync(_stop.Token);
    });

    internal Task Stop()
    {
        _stop.Cancel();
        return _running;
    }
}

/// <summary>The phones in use. Changes happen on the window's thread; events are raised on any thread.</summary>
public sealed class PhoneLinks(MessageStore store, bool demo) : IDisposable
{
    private readonly NotificationHub _hub = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _lock = new();
    private readonly Dictionary<int, Task> _stopped = [];
    private volatile int[] _removing = [];
    private volatile PhoneLink[] _all = [];

    public IReadOnlyList<PhoneLink> All => _all;

    /// <summary>True until it is known whether a phone is paired already.</summary>
    public bool IsSearching { get; private set; } = !demo;

    /// <summary>A phone was added, removed or renamed, or its connection or contacts changed.</summary>
    public event Action? Changed;
    public event Action? DataChanged;
    public event Action<PhoneLink, StoredMessage>? MessageArrived;

    public PhoneLink? Find(int phone) => _all.FirstOrDefault(l => l.Id == phone);

    public void Start()
    {
        foreach (var phone in store.GetPhones().Where(p => p.InUse && p.Device != "")) Add(phone);
        Changed?.Invoke();
        if (!demo) _ = FindFirstPhoneAsync();
    }

    /// <summary>Starts using a paired phone, or updates what is known about one in use.</summary>
    public void Use(PairedDevice device)
    {
        lock (_lock)
        {
            if (store.GetPhones().Any(p => p.Device == device.Id && _removing.Contains(p.Id))) return; // can be chosen again in a moment
            var phone = store.UsePhone(device.Id, device.Name, device.IsIPhone);
            if (Find(phone.Id) is { } link) link.Phone = phone;
            else Add(phone);
        }
        Changed?.Invoke();
        DataChanged?.Invoke(); // names of phones are shown when there are several
    }

    /// <summary>Its messages stay on the PC.</summary>
    public void StopUsing(int phone)
    {
        lock (_lock)
        {
            store.StopUsingPhone(phone);
            if (Find(phone) is not { } link) return;
            _all = [.. _all.Where(l => l != link)];
            _stopped[phone] = link.Stop();
        }
        Changed?.Invoke();
        DataChanged?.Invoke();
    }

    /// <summary>All phones that the app has messages from, also those it no longer uses.</summary>
    public IReadOnlyList<Phone> GetKnown() => [.. store.GetPhones().Where(p => !_removing.Contains(p.Id))];

    /// <summary>Deletes everything from the phone on the PC. Nothing is changed on the phone itself.</summary>
    public async Task RemoveAsync(int phone)
    {
        _removing = [.. _removing, phone];
        try
        {
            StopUsing(phone);
            // Something could still be stored until the connection has ended.
            if (_stopped.TryGetValue(phone, out var stopped)) await Task.WhenAny(stopped);
            await Task.Run(() => store.RemovePhone(phone));
            _stopped.Remove(phone);
        }
        finally
        {
            _removing = [.. _removing.Where(p => p != phone)];
            Changed?.Invoke();
            DataChanged?.Invoke();
        }
    }

    public void Rename(int phone, string name)
    {
        store.RenamePhone(phone, name);
        if (Find(phone) is { } link) link.Phone = link.Phone with { Name = name };
        Changed?.Invoke();
        DataChanged?.Invoke();
    }

    private void Add(Phone phone)
    {
        var sync = new SyncService(new BluetoothGateway(_hub, phone.Device), store, phone.Id);
        var link = new PhoneLink(phone, sync, demo ? LinkState.Connected : null);
        sync.StateChanged += _ => Changed?.Invoke();
        sync.ContactsChanged += _ => Changed?.Invoke();
        sync.GroupsChanged += () => Changed?.Invoke();
        sync.BatteryChanged += () => Changed?.Invoke();
        sync.DataChanged += () => DataChanged?.Invoke();
        if (demo) sync.DataChanged += () => _ = DeliverInDemoAsync(phone.Id);
        sync.MessageArrived += message => MessageArrived?.Invoke(link, message);
        _all = [.. _all.Append(link).OrderBy(l => l.Id)];
        if (!demo) link.Start(after: _stopped.GetValueOrDefault(phone.Id, Task.CompletedTask));
    }

    /// <summary>In demo mode there is no phone, so a message that is written is shown as delivered a moment later.</summary>
    private async Task DeliverInDemoAsync(int phone)
    {
        await Task.Delay(1200);
        if (store.NextQueued(phone) is not { } message) return;
        store.SetStatus(message.Id, MessageStatus.Sent);
        DataChanged?.Invoke();
    }

    /// <summary>
    /// The first phone needs no setup if it is already paired. Messages from before the app could use several phones
    /// came from an iPhone, so they wait for one. With a choice to make, it is left to the user.
    /// </summary>
    private async Task FindFirstPhoneAsync()
    {
        for (var tries = 1; !_stop.IsCancellationRequested; tries++)
        {
            var known = store.GetPhones();
            var waiting = known.Any(p => p.Device == "");
            if ((known.Count > 0 || store.HasRemovedPhone) && !waiting) break;
            try
            {
                var all = await PhoneConnector.GetPairedAsync();
                var paired = all.Where(d => d.IsPhone && (d.IsIPhone || !waiting)).ToList();
                // One that is unknown right now could be another phone, so it gets a few chances before the choice is made.
                if (paired.Count == 1 && (tries > 3 || !all.Any(d => d.IsUnknown))) Use(paired[0]);
            }
            catch (Exception) { } // Bluetooth is off or changing state; tried again in a moment
            if (IsSearching)
            {
                IsSearching = false;
                Changed?.Invoke();
            }
            // The phone may be long gone, so it is not searched for that often forever.
            try { await Task.Delay(TimeSpan.FromSeconds(tries < 24 ? 5 : 60), _stop.Token); }
            catch (OperationCanceledException) { return; }
        }
        IsSearching = false;
    }

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var link in _all) link.Stop();
        _hub.Dispose();
    }
}

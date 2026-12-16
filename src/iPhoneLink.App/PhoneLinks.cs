using iPhoneLink.Bluetooth;
using iPhoneLink.Data;

namespace iPhoneLink.App;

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

    /// <summary>Starts using a paired phone.</summary>
    public void Use(PairedDevice device)
    {
        lock (_lock)
        {
            var phone = store.UsePhone(device.Id, device.Name, device.IsIPhone);
            if (Find(phone.Id) is null) Add(phone);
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
        sync.DataChanged += () => DataChanged?.Invoke();
        sync.MessageArrived += message => MessageArrived?.Invoke(link, message);
        _all = [.. _all.Append(link).OrderBy(l => l.Id)];
        if (!demo) link.Start(after: _stopped.GetValueOrDefault(phone.Id, Task.CompletedTask));
    }

    /// <summary>
    /// The first phone needs no setup if it is already paired. Messages from before the app could use several phones
    /// came from an iPhone, so they wait for one. With a choice to make, it is left to the user.
    /// </summary>
    private async Task FindFirstPhoneAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var known = store.GetPhones();
            var waiting = known.Any(p => p.Device == "");
            if (known.Count > 0 && !waiting) break;
            try
            {
                var paired = (await PhoneConnector.GetPairedAsync()).Where(d => d.IsPhone && (d.IsIPhone || !waiting)).ToList();
                if (paired.Count == 1) Use(paired[0]);
            }
            catch (Exception) { } // Bluetooth is off or changing state; tried again in a moment
            if (IsSearching)
            {
                IsSearching = false;
                Changed?.Invoke();
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), _stop.Token); }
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

using Brevdue.Core;
using Brevdue.Core.Ancs;
using Brevdue.Core.Map;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Radios;

namespace Brevdue.Bluetooth;

/// <summary>Receives events from all phones. The PC can only offer this service once, so the phones share it.</summary>
public sealed class NotificationHub : IDisposable
{
    private static readonly TimeSpan PhoneConnectsWithin = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private MnsServer? _server;
    private DateTime _started;
    private Radio? _radio; // kept, as its event stops when it is collected
    private volatile bool _radioWasOff;

    public event Action<MapEvent>? MessagesChanged;

    /// <summary>
    /// Advertising does not survive the radio being switched off, so it starts over when a phone connects.
    /// That would cut off other phones, so it is left alone while one is connected or about to be.
    /// </summary>
    public async Task StartAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_server is not null && !_radioWasOff && (_server.Sessions > 0 || DateTime.UtcNow - _started < PhoneConnectsWithin)) return;
            _server?.Dispose();
            _server = null;
            await WatchRadioAsync();
            _radioWasOff = false;
            _server = await MnsServer.StartAsync();
            _started = DateTime.UtcNow;
            _server.EventReceived += e => MessagesChanged?.Invoke(e);
        }
        finally { _gate.Release(); }
    }

    /// <summary>The next phone to connect starts the server over.</summary>
    public void RadioWasOff() => _radioWasOff = true;

    /// <summary>Bluetooth can be switched off and on between two attempts to connect.</summary>
    private async Task WatchRadioAsync()
    {
        if (_radio is not null) _radio.StateChanged -= OnRadioChanged;
        _radio = await PhonePairing.GetRadioAsync();
        if (_radio is not null) _radio.StateChanged += OnRadioChanged;
    }

    private void OnRadioChanged(Radio radio, object args)
    {
        if (radio.State != RadioState.On) RadioWasOff();
    }

    public void Dispose()
    {
        if (_radio is not null) _radio.StateChanged -= OnRadioChanged;
        _server?.Dispose();
    }
}

/// <summary>The connection to one paired phone.</summary>
public sealed class BluetoothGateway(NotificationHub hub, string deviceId) : IPhoneGateway
{
    private const int AddressInUse = unchecked((int)0x80072740);

    public event Action<MapEvent>? MessagesChanged { add => hub.MessagesChanged += value; remove => hub.MessagesChanged -= value; }

    public Task<Stream> OpenMessagesAsync(CancellationToken ct) => OpenAsync(PhoneConnector.MessageAccess, ct);
    public Task<Stream> OpenContactsAsync(CancellationToken ct) => OpenAsync(PhoneConnector.PhoneBookAccess, ct);
    public Task StartNotificationServerAsync() => hub.StartAsync();

    public async Task WatchNotificationsAsync(Action listening, Action<PhoneNotification> onNotification, CancellationToken ct)
    {
        using var client = await AncsClient.FindAsync(deviceId, ct: ct) ?? throw new IOException("The phone does not offer its notifications.");
        await client.RunAsync(onNotification, ct, listening);
    }

    public Task WatchBatteryAsync(Action<int> onLevel, CancellationToken ct) => PhoneBattery.WatchAsync(deviceId, onLevel, ct);

    private async Task<Stream> OpenAsync(RfcommServiceId service, CancellationToken ct)
    {
        switch (await PhonePairing.GetRadioStatusAsync())
        {
            case RadioStatus.Missing: hub.RadioWasOff(); throw new BluetoothMissingException();
            case RadioStatus.Off: hub.RadioWasOff(); throw new BluetoothOffException();
        }
        if (!await PhoneConnector.IsPairedAsync(deviceId)) throw new PhoneNotFoundException();
        try { return await PhoneConnector.ConnectAsync(deviceId, service, ct); }
        catch (Exception e) when (e.HResult == AddressInUse) { throw new PhoneBusyException(e); }
    }
}

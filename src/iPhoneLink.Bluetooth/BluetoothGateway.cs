using iPhoneLink.Core;
using Windows.Devices.Bluetooth.Rfcomm;

namespace iPhoneLink.Bluetooth;

/// <summary>Receives events from all phones. The PC can only offer this service once, so the phones share it.</summary>
public sealed class NotificationHub : IDisposable
{
    private static readonly TimeSpan PhoneConnectsWithin = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private MnsServer? _server;
    private DateTime _started;

    public event Action? MessagesChanged;

    /// <summary>
    /// Advertising does not survive the radio being switched off, so it starts over when a phone connects.
    /// That would cut off other phones, so it is left alone while one is connected or about to be.
    /// </summary>
    public async Task StartAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_server is not null && (_server.Sessions > 0 || DateTime.UtcNow - _started < PhoneConnectsWithin)) return;
            _server?.Dispose();
            _server = null;
            _server = await MnsServer.StartAsync();
            _started = DateTime.UtcNow;
            _server.EventReceived += _ => MessagesChanged?.Invoke();
        }
        finally { _gate.Release(); }
    }

    public void Dispose() => _server?.Dispose();
}

/// <summary>The connection to one paired phone.</summary>
public sealed class BluetoothGateway(NotificationHub hub, string deviceId) : IPhoneGateway
{
    private const int AddressInUse = unchecked((int)0x80072740);

    public event Action? MessagesChanged { add => hub.MessagesChanged += value; remove => hub.MessagesChanged -= value; }

    public Task<Stream> OpenMessagesAsync(CancellationToken ct) => OpenAsync(PhoneConnector.MessageAccess, ct);
    public Task<Stream> OpenContactsAsync(CancellationToken ct) => OpenAsync(PhoneConnector.PhoneBookAccess, ct);
    public Task StartNotificationServerAsync() => hub.StartAsync();

    private async Task<Stream> OpenAsync(RfcommServiceId service, CancellationToken ct)
    {
        switch (await PhonePairing.GetRadioStatusAsync())
        {
            case RadioStatus.Missing: throw new BluetoothMissingException();
            case RadioStatus.Off: throw new BluetoothOffException();
        }
        if (!await PhoneConnector.IsPairedAsync(deviceId)) throw new PhoneNotFoundException();
        try { return await PhoneConnector.ConnectAsync(deviceId, service, ct); }
        catch (Exception e) when (e.HResult == AddressInUse) { throw new PhoneBusyException(e); }
    }
}

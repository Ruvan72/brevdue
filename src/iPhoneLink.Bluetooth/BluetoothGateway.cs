using iPhoneLink.Core;
using Windows.Devices.Bluetooth.Rfcomm;

namespace iPhoneLink.Bluetooth;

public sealed class BluetoothGateway : IPhoneGateway, IDisposable
{
    private const int AddressInUse = unchecked((int)0x80072740);
    private MnsServer? _server;

    public event Action? MessagesChanged;

    public Task<Stream> OpenMessagesAsync(CancellationToken ct) => OpenAsync(PhoneConnector.MessageAccess, ct);
    public Task<Stream> OpenContactsAsync(CancellationToken ct) => OpenAsync(PhoneConnector.PhoneBookAccess, ct);

    /// <summary>Starts over each time, because advertising does not survive the radio being switched off.</summary>
    public async Task StartNotificationServerAsync()
    {
        _server?.Dispose();
        _server = null;
        _server = await MnsServer.StartAsync();
        _server.EventReceived += _ => MessagesChanged?.Invoke();
    }

    private static async Task<Stream> OpenAsync(RfcommServiceId service, CancellationToken ct)
    {
        var phones = (await PhoneConnector.GetPairedAsync()).Where(d => d.IsPhone).ToList();
        var phone = phones.FirstOrDefault(p => p.IsConnected) ?? phones.FirstOrDefault() ?? throw new PhoneNotFoundException();
        try { return await PhoneConnector.ConnectAsync(phone.Id, service, ct); }
        catch (Exception e) when (e.HResult == AddressInUse) { throw new PhoneBusyException(e); }
    }

    public void Dispose() => _server?.Dispose();
}

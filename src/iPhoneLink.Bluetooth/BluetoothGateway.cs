using iPhoneLink.Core;
using Windows.Devices.Bluetooth.Rfcomm;

namespace iPhoneLink.Bluetooth;

public sealed class BluetoothGateway : IPhoneGateway, IDisposable
{
    private const int AddressInUse = unchecked((int)0x80072740);
    private MnsServer? _server;

    public event Action? MessagesChanged;
    public string? ChosenPhone { get; set; }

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

    /// <summary>Paired phones, the one in use first.</summary>
    public async Task<IReadOnlyList<PairedDevice>> GetPhonesAsync()
    {
        var chosen = ChosenPhone;
        // A chosen phone counts even if Windows does not report it as a phone.
        return [.. (await PhoneConnector.GetPairedAsync()).Where(d => d.IsPhone || d.Id == chosen)
            .OrderByDescending(d => d.Id == chosen).ThenByDescending(d => d.IsConnected)];
    }

    private async Task<Stream> OpenAsync(RfcommServiceId service, CancellationToken ct)
    {
        switch (await PhonePairing.GetRadioStatusAsync())
        {
            case RadioStatus.Missing: throw new BluetoothMissingException();
            case RadioStatus.Off: throw new BluetoothOffException();
        }
        var phone = (await GetPhonesAsync()).FirstOrDefault() ?? throw new PhoneNotFoundException();
        try { return await PhoneConnector.ConnectAsync(phone.Id, service, ct); }
        catch (Exception e) when (e.HResult == AddressInUse) { throw new PhoneBusyException(e); }
    }

    public void Dispose() => _server?.Dispose();
}

using iPhoneLink.Core;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;

namespace iPhoneLink.Bluetooth;

public sealed record PairedDevice(string Id, string Name, bool IsConnected, bool IsPhone);

/// <summary>Finds paired phones and opens RFCOMM connections to their services.</summary>
public static class PhoneConnector
{
    public static readonly RfcommServiceId MessageAccess = RfcommServiceId.FromShortId(0x1132);
    public static readonly RfcommServiceId PhoneBookAccess = RfcommServiceId.FromShortId(0x112F);

    public static async Task<IReadOnlyList<PairedDevice>> GetPairedAsync()
    {
        var result = new List<PairedDevice>();
        foreach (var info in await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true)))
        {
            using var device = await BluetoothDevice.FromIdAsync(info.Id);
            if (device is null) continue;
            result.Add(new(info.Id, info.Name, device.ConnectionStatus == BluetoothConnectionStatus.Connected,
                device.ClassOfDevice.MajorClass == BluetoothMajorClass.Phone || await OffersPhoneServicesAsync(device)));
        }
        return result;
    }

    /// <summary>Windows does not always report an iPhone's device class, so its known services are checked too.</summary>
    private static async Task<bool> OffersPhoneServicesAsync(BluetoothDevice device)
    {
        var result = await device.GetRfcommServicesAsync(BluetoothCacheMode.Cached);
        var found = result.Services.Any(s => s.ServiceId.Uuid == MessageAccess.Uuid || s.ServiceId.Uuid == PhoneBookAccess.Uuid);
        foreach (var service in result.Services) service.Dispose();
        return found;
    }

    /// <summary>Asks the phone itself, not Windows' cache, which services it offers right now.</summary>
    public static async Task<(BluetoothError Error, IReadOnlyList<Guid> Services)> GetServicesAsync(string deviceId)
    {
        using var device = await OpenAsync(deviceId);
        var result = await device.GetRfcommServicesAsync(BluetoothCacheMode.Uncached);
        var ids = result.Services.Select(s => s.ServiceId.Uuid).ToList();
        foreach (var service in result.Services) service.Dispose();
        return (result.Error, ids);
    }

    public static async Task<Stream> ConnectAsync(string deviceId, RfcommServiceId serviceId, CancellationToken ct)
    {
        using var device = await OpenAsync(deviceId);
        var result = await device.GetRfcommServicesForIdAsync(serviceId, BluetoothCacheMode.Uncached).AsTask(ct);
        if (result.Error != BluetoothError.Success) throw new IOException($"Service lookup failed: {result.Error}.");
        // Windows reports success with no services when the phone is away, so an empty answer alone says nothing about access.
        using var service = result.Services.FirstOrDefault()
            ?? throw (device.ConnectionStatus == BluetoothConnectionStatus.Connected ? new PhoneAccessException() : new PhoneOutOfReachException());
        var socket = new StreamSocket();
        try
        {
            await socket.ConnectAsync(service.ConnectionHostName, service.ConnectionServiceName,
                SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask(ct);
            return Wrap(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static Stream Wrap(StreamSocket socket) =>
        new DuplexStream(socket.InputStream.AsStreamForRead(0), socket.OutputStream.AsStreamForWrite(0), socket);

    private static async Task<BluetoothDevice> OpenAsync(string deviceId) =>
        await BluetoothDevice.FromIdAsync(deviceId) ?? throw new IOException("The Bluetooth device is not available.");
}

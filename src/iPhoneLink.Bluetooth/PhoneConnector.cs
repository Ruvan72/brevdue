using iPhoneLink.Core;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;

namespace iPhoneLink.Bluetooth;

/// <param name="IsUnknown">Windows could not tell what it is right now, so it may be a phone.</param>
public sealed record PairedDevice(string Id, string Name, bool IsConnected, bool IsPhone, bool IsIPhone, bool IsUnknown = false);

/// <summary>Finds paired phones and opens RFCOMM connections to their services.</summary>
public static class PhoneConnector
{
    public static readonly RfcommServiceId MessageAccess = RfcommServiceId.FromShortId(0x1132);
    public static readonly RfcommServiceId PhoneBookAccess = RfcommServiceId.FromShortId(0x112F);

    private static readonly Guid AppleService = new("00000000-deca-fade-deca-deafdecacafe");

    public static async Task<IReadOnlyList<PairedDevice>> GetPairedAsync()
    {
        var all = await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true));
        return await Task.WhenAll(all.Select(info => AskAsync(() => DescribePairedAsync(info))));
    }

    private static async Task<PairedDevice> DescribePairedAsync(DeviceInformation info)
    {
        var unknown = new PairedDevice(info.Id, info.Name, false, false, false, IsUnknown: true);
        try
        {
            using var device = await BluetoothDevice.FromIdAsync(info.Id);
            return device is null ? unknown : await DescribeAsync(device, info.Name, BluetoothCacheMode.Cached);
        }
        catch (System.Runtime.InteropServices.COMException) { return unknown; } // the others still count
    }

    /// <summary>Now and then Windows takes about 40 seconds to answer, while the same question asked again is answered at once.</summary>
    private static async Task<T> AskAsync<T>(Func<Task<T>> ask)
    {
        var asked = new List<Task<T>>();
        for (var i = 0; i < 3; i++)
        {
            asked.Add(ask());
            var answer = Task.WhenAny(asked);
            if (await Task.WhenAny(answer, Task.Delay(TimeSpan.FromSeconds(2))) == answer) break;
        }
        var first = await Task.WhenAny(asked);
        foreach (var late in asked.Where(a => a != first))
            _ = late.ContinueWith(t => (t.Result as IDisposable)?.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);
        return await first;
    }

    public static async Task<bool> IsPairedAsync(string deviceId) =>
        (await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true))).Any(d => d.Id == deviceId);

    /// <summary>Asks the device itself, as Windows does not know the services of a newly paired phone yet. Fails if it does not answer.</summary>
    public static async Task<PairedDevice> DescribeAsync(string deviceId)
    {
        using var device = await OpenAsync(deviceId);
        return await DescribeAsync(device, device.Name, BluetoothCacheMode.Uncached);
    }

    /// <summary>Windows does not always report an iPhone's device class, so its known services are checked too.</summary>
    private static async Task<PairedDevice> DescribeAsync(BluetoothDevice device, string name, BluetoothCacheMode mode)
    {
        var result = await device.GetRfcommServicesAsync(mode);
        // Windows also reports success when the device is away. Without services nothing can be said about it.
        if (mode == BluetoothCacheMode.Uncached && (result.Error != BluetoothError.Success || result.Services.Count == 0)) throw new PhoneOutOfReachException();
        var services = result.Services.Select(s => s.ServiceId.Uuid).ToHashSet();
        foreach (var service in result.Services) service.Dispose();
        return new(device.DeviceId, name, device.ConnectionStatus == BluetoothConnectionStatus.Connected,
            services.Contains(MessageAccess.Uuid) || services.Contains(PhoneBookAccess.Uuid) || device.ClassOfDevice.MajorClass == BluetoothMajorClass.Phone,
            services.Contains(AppleService));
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
        await AskAsync(() => BluetoothDevice.FromIdAsync(deviceId).AsTask()) ?? throw new IOException("The Bluetooth device is not available.");
}

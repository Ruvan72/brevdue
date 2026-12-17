using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Channels;
using iPhoneLink.Core.Ancs;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace iPhoneLink.Bluetooth;

/// <summary>Receives notifications from all apps on the phone over Bluetooth LE.</summary>
public sealed class AncsClient : IDisposable
{
    private static readonly TimeSpan ConnectsWithin = TimeSpan.FromMinutes(5);
    private static readonly Guid OfferedService = new("5d0b3c1e-5b0f-4f0e-9d0a-3f6f2a7c1b10"), OfferedValue = new("5d0b3c1e-5b0f-4f0e-9d0a-3f6f2a7c1b11");
    private readonly BluetoothLEDevice _device;
    private readonly GattSession _session;
    private readonly GattDeviceService _service;
    private readonly Channel<AncsEvent> _events = Channel.CreateUnbounded<AncsEvent>();
    private readonly AncsAttributeReader _reader = new();
    private TaskCompletionSource<(uint, IReadOnlyDictionary<AncsAttribute, string>)>? _pending;

    private AncsClient(BluetoothLEDevice device, GattSession session, GattDeviceService service) => (_device, _session, _service) = (device, session, service);

    /// <summary>
    /// Looks through paired LE devices for one that exposes ANCS. Returns null if there is none.
    /// A phone is paired twice, for Bluetooth and Bluetooth LE, with the same address.
    /// </summary>
    /// <param name="deviceId">The phone's id for ordinary Bluetooth, or null for any phone.</param>
    /// <param name="log">Gets each device's name apart from what was found, so the name can be hidden.</param>
    public static async Task<AncsClient?> FindAsync(string? deviceId, Action<string, string>? log = null, CancellationToken ct = default)
    {
        foreach (var info in await DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)).AsTask(ct))
        {
            if (deviceId is not null && AddressOf(info.Id) != AddressOf(deviceId)) continue;
            var device = await BluetoothLEDevice.FromIdAsync(info.Id).AsTask(ct);
            if (device is null) continue;
            GattSession? session = null;
            try
            {
                session = await GattSession.FromDeviceIdAsync(device.BluetoothDeviceId).AsTask(ct);
                if (deviceId is not null) session.MaintainConnection = true; // otherwise Windows does not connect until something is asked
                if (deviceId is not null) await WaitForConnectionAsync(device, ct);
                var result = await device.GetGattServicesForUuidAsync(AncsIds.Service, BluetoothCacheMode.Uncached).AsTask(ct);
                log?.Invoke(info.Name, $"{result.Status}, ANCS {(result.Services.Count > 0 ? "found" : "not found")}");
                if (result.Services.Count > 0)
                {
                    var client = new AncsClient(device, session, result.Services[0]);
                    (device, session) = (null, null);
                    return client;
                }
            }
            finally
            {
                session?.Dispose();
                device?.Dispose();
            }
        }
        return null;
    }

    internal static string AddressOf(string deviceId) => deviceId[(deviceId.LastIndexOf('-') + 1)..];

    /// <summary>
    /// The PC cannot reach an iPhone this way by itself. The phone connects within seconds when it sees that the PC offers something,
    /// so a service without a purpose of its own is offered until then.
    /// </summary>
    private static async Task WaitForConnectionAsync(BluetoothLEDevice device, CancellationToken ct)
    {
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(BluetoothLEDevice d, object? _)
        {
            if (d.ConnectionStatus == BluetoothConnectionStatus.Connected) connected.TrySetResult();
        }
        device.ConnectionStatusChanged += Check;
        GattServiceProvider? offer = null;
        try
        {
            Check(device, null);
            if (connected.Task.IsCompleted) return;
            offer = (await GattServiceProvider.CreateAsync(OfferedService).AsTask(ct)).ServiceProvider ?? throw new IOException("The PC cannot offer a Bluetooth LE service.");
            await offer.Service.CreateCharacteristicAsync(OfferedValue, new()
            {
                CharacteristicProperties = GattCharacteristicProperties.Read,
                ReadProtectionLevel = GattProtectionLevel.EncryptionRequired
            }).AsTask(ct);
            offer.StartAdvertising(new() { IsConnectable = true, IsDiscoverable = true });
            await connected.Task.WaitAsync(ConnectsWithin, ct);
        }
        finally
        {
            device.ConnectionStatusChanged -= Check;
            try { offer?.StopAdvertising(); } catch (Exception) { } // the radio is off
        }
    }

    /// <summary>Runs until the connection is lost. What the phone already shows is reported first.</summary>
    public async Task RunAsync(Action<PhoneNotification> onNotification, CancellationToken ct, Action? listening = null)
    {
        _device.ConnectionStatusChanged += (device, _) =>
        {
            if (device.ConnectionStatus != BluetoothConnectionStatus.Connected) _events.Writer.TryComplete(new IOException("The phone disconnected."));
        };
        var data = await GetAsync(AncsIds.DataSource);
        var source = await GetAsync(AncsIds.NotificationSource);
        var control = await GetAsync(AncsIds.ControlPoint);

        data.ValueChanged += (_, e) =>
        {
            lock (_reader)
                if (_reader.Append(e.CharacteristicValue.ToArray()) is { } result) _pending?.TrySetResult(result);
        };
        source.ValueChanged += (_, e) =>
        {
            if (AncsEvent.Parse(e.CharacteristicValue.ToArray()) is { } parsed) _events.Writer.TryWrite(parsed);
        };
        // Subscribe to the data channel first, so no reply can be missed.
        await SubscribeAsync(data);
        await SubscribeAsync(source);
        listening?.Invoke();

        await foreach (var e in _events.Reader.ReadAllAsync(ct))
        {
            if (e.Kind == AncsEventKind.Removed) continue;
            var pending = new TaskCompletionSource<(uint Uid, IReadOnlyDictionary<AncsAttribute, string> Values)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_reader)
            {
                _reader.Reset();
                _pending = pending;
            }
            try
            {
                var write = await control.WriteValueWithResultAsync(
                    AncsAttributeReader.CreateRequest(e.Uid).AsBuffer(), GattWriteOption.WriteWithResponse).AsTask(ct);
                if (write.Status != GattCommunicationStatus.Success) continue; // the notification is already gone
                var (uid, values) = await pending.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                if (uid == e.Uid)
                    onNotification(PhoneNotification.Create(e, values));
            }
            catch (TimeoutException) { }
        }
    }

    private async Task<GattCharacteristic> GetAsync(Guid id)
    {
        var result = await _service.GetCharacteristicsForUuidAsync(id, BluetoothCacheMode.Uncached);
        return result.Status == GattCommunicationStatus.Success && result.Characteristics.Count > 0
            ? result.Characteristics[0]
            : throw new IOException($"ANCS characteristic unavailable: {result.Status}.");
    }

    private static async Task SubscribeAsync(GattCharacteristic characteristic)
    {
        var status = await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
            GattClientCharacteristicConfigurationDescriptorValue.Notify);
        if (status != GattCommunicationStatus.Success) throw new IOException($"ANCS subscription failed: {status}.");
    }

    public void Dispose()
    {
        _service.Dispose();
        _session.Dispose();
        _device.Dispose();
    }
}

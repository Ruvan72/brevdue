using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Channels;
using iPhoneLink.Core.Ancs;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace iPhoneLink.Bluetooth;

public sealed record PhoneNotification(AncsEvent Event, string AppId, string Title, string Message);

/// <summary>Receives notifications from all apps on the phone over Bluetooth LE.</summary>
public sealed class AncsClient : IDisposable
{
    private readonly BluetoothLEDevice _device;
    private readonly GattDeviceService _service;
    private readonly Channel<AncsEvent> _events = Channel.CreateUnbounded<AncsEvent>();
    private readonly AncsAttributeReader _reader = new();
    private TaskCompletionSource<(uint, IReadOnlyDictionary<AncsAttribute, string>)>? _pending;

    private AncsClient(BluetoothLEDevice device, GattDeviceService service) => (_device, _service) = (device, service);

    /// <summary>Looks through paired LE devices for one that exposes ANCS. Returns null if there is none.</summary>
    public static async Task<AncsClient?> FindAsync(Action<string> log)
    {
        foreach (var info in await DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)))
        {
            var device = await BluetoothLEDevice.FromIdAsync(info.Id);
            if (device is null) continue;
            var result = await device.GetGattServicesForUuidAsync(AncsIds.Service, BluetoothCacheMode.Uncached);
            log($"{info.Name}: {result.Status}, ANCS {(result.Services.Count > 0 ? "found" : "not found")}");
            if (result.Services.Count > 0) return new(device, result.Services[0]);
            device.Dispose();
        }
        return null;
    }

    public async Task RunAsync(Action<PhoneNotification> onNotification, CancellationToken ct)
    {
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
                    onNotification(new(e, values.GetValueOrDefault(AncsAttribute.AppId, ""),
                        values.GetValueOrDefault(AncsAttribute.Title, ""), values.GetValueOrDefault(AncsAttribute.Message, "")));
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
        _device.Dispose();
    }
}

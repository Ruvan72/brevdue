using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace Brevdue.Bluetooth;

/// <summary>Follows a phone's battery level over Bluetooth LE. An iPhone tells it; an Android phone usually does not.</summary>
public static class PhoneBattery
{
    private static readonly TimeSpan ReadAgainAfter = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Reports the level in percent, and again as it changes, until the connection is lost.
    /// It does not connect by itself: an iPhone is connected for its notifications already.
    /// </summary>
    /// <param name="deviceId">The phone's id for ordinary Bluetooth.</param>
    public static async Task WatchAsync(string deviceId, Action<int> onLevel, CancellationToken ct)
    {
        var paired = await DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)).AsTask(ct);
        var info = paired.FirstOrDefault(i => AncsClient.AddressOf(i.Id) == AncsClient.AddressOf(deviceId))
            ?? throw new IOException("The phone is not paired for Bluetooth LE.");
        using var device = await BluetoothLEDevice.FromIdAsync(info.Id).AsTask(ct) ?? throw new IOException("The phone is not available over Bluetooth LE.");

        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(BluetoothLEDevice d, object? _)
        {
            if (d.ConnectionStatus == BluetoothConnectionStatus.Connected) connected.TrySetResult();
            else if (connected.Task.IsCompleted) lost.TrySetResult();
        }
        device.ConnectionStatusChanged += Check;
        try
        {
            Check(device, null);
            await connected.Task.WaitAsync(ct);
            var services = await device.GetGattServicesForUuidAsync(GattServiceUuids.Battery, BluetoothCacheMode.Uncached).AsTask(ct);
            if (services.Status != GattCommunicationStatus.Success || services.Services.Count == 0) throw new IOException("The phone does not tell its battery level.");
            using var service = services.Services[0];
            var found = await service.GetCharacteristicsForUuidAsync(GattCharacteristicUuids.BatteryLevel, BluetoothCacheMode.Uncached).AsTask(ct);
            if (found.Status != GattCommunicationStatus.Success || found.Characteristics.Count == 0) throw new IOException("The phone does not tell its battery level.");

            while (!lost.Task.IsCompleted)
            {
                var read = await found.Characteristics[0].ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(ct);
                if (read.Status != GattCommunicationStatus.Success || read.Value.Length == 0) throw new IOException($"The battery level could not be read: {read.Status}.");
                onLevel(Math.Min((int)read.Value.ToArray()[0], 100));
                await Task.WhenAny(lost.Task, Task.Delay(ReadAgainAfter, ct));
                ct.ThrowIfCancellationRequested();
            }
        }
        finally { device.ConnectionStatusChanged -= Check; }
    }
}

using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace iPhoneLink.Bluetooth;

public enum RadioStatus { Missing, Off, On }

/// <summary>An unpaired device nearby. MajorClass is null when Windows has not reported it.</summary>
public sealed record NearbyDevice(string Id, string Name, BluetoothMajorClass? MajorClass)
{
    /// <summary>Windows does not always report an iPhone as a phone, so only devices known to be something else are ruled out.</summary>
    public bool MayBePhone => MajorClass is null or BluetoothMajorClass.Miscellaneous or BluetoothMajorClass.Phone;
}

/// <summary>Finds nearby phones and pairs with them without going through Windows' settings.</summary>
public static class PhonePairing
{
    private const string MajorClassProperty = "System.Devices.Aep.Bluetooth.Cod.Major";

    public static async Task<RadioStatus> GetRadioStatusAsync()
    {
        if (await GetRadioAsync() is { } radio) return radio.State == RadioState.On ? RadioStatus.On : RadioStatus.Off;
        // Windows can hide the radio from some programs. An adapter without a visible radio is taken to be on.
        return await BluetoothAdapter.GetDefaultAsync() is null ? RadioStatus.Missing : RadioStatus.On;
    }

    /// <summary>Returns false when Windows does not allow it.</summary>
    public static async Task<bool> TurnOnRadioAsync()
    {
        try
        {
            return await Radio.RequestAccessAsync() == RadioAccessStatus.Allowed
                && await GetRadioAsync() is { } radio
                && await radio.SetStateAsync(RadioState.On) == RadioAccessStatus.Allowed;
        }
        catch (Exception) { return false; }
    }

    internal static async Task<Radio?> GetRadioAsync() =>
        (await Radio.GetRadiosAsync()).FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);

    /// <summary>Pairs after the user has confirmed that both devices show the same code.</summary>
    public static async Task<DevicePairingResultStatus> PairAsync(string deviceId, Func<string, Task<bool>> confirmCode)
    {
        var device = await DeviceInformation.CreateFromIdAsync(deviceId, [], DeviceInformationKind.AssociationEndpoint);
        var pairing = device.Pairing.Custom;
        async void OnRequested(DeviceInformationCustomPairing sender, DevicePairingRequestedEventArgs e)
        {
            using var deferral = e.GetDeferral();
            try { if (await confirmCode(e.Pin)) e.Accept(); }
            catch (Exception) { } // the phone gave up in the meantime
        }
        pairing.PairingRequested += OnRequested;
        try
        {
            // Only pairing with a code the user compares; without it another device could pose as the phone.
            var result = await pairing.PairAsync(DevicePairingKinds.ConfirmPinMatch, DevicePairingProtectionLevel.EncryptionAndAuthentication);
            return result.Status;
        }
        finally { pairing.PairingRequested -= OnRequested; }
    }

    /// <summary>
    /// Removes what Windows knows about the phone. It is paired twice, for Bluetooth and Bluetooth LE, and another program can break
    /// one of them, which leaves a phone that looks paired but cannot be used. Returns false if Windows does not allow it.
    /// </summary>
    public static async Task<bool> ForgetAsync(string deviceId)
    {
        var done = true;
        foreach (var selector in new[] { BluetoothDevice.GetDeviceSelectorFromPairingState(true), BluetoothLEDevice.GetDeviceSelectorFromPairingState(true) })
            foreach (var info in await DeviceInformation.FindAllAsync(selector))
                if (AncsClient.AddressOf(info.Id) == AncsClient.AddressOf(deviceId))
                    done &= (await info.Pairing.UnpairAsync()).Status is DeviceUnpairingResultStatus.Unpaired or DeviceUnpairingResultStatus.AlreadyUnpaired;
        return done;
    }

    /// <summary>Waits until an unpaired phone can be seen. Returns false if that takes too long.</summary>
    public static async Task<bool> WaitForAsync(string deviceId, TimeSpan timeout, CancellationToken ct)
    {
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var search = new Search();
        search.Changed += devices => { if (devices.Any(d => d.Id == deviceId)) seen.TrySetResult(); };
        search.Start();
        try { await seen.Task.WaitAsync(timeout, ct); }
        catch (TimeoutException) { return false; }
        return true;
    }

    /// <summary>Searches for unpaired devices until disposed. The event is raised on background threads.</summary>
    public sealed partial class Search : IDisposable
    {
        private readonly Dictionary<string, DeviceInformation> _found = [];
        private readonly DeviceWatcher _watcher = DeviceInformation.CreateWatcher(
            BluetoothDevice.GetDeviceSelectorFromPairingState(false), [MajorClassProperty], DeviceInformationKind.AssociationEndpoint);
        private bool _disposed;

        /// <summary>All devices found so far that have a name.</summary>
        public event Action<IReadOnlyList<NearbyDevice>>? Changed;

        public Search()
        {
            _watcher.Added += (_, device) => Update(() => _found[device.Id] = device);
            _watcher.Updated += (_, update) => Update(() => { if (_found.TryGetValue(update.Id, out var device)) device.Update(update); });
            _watcher.Removed += (_, update) => Update(() => _found.Remove(update.Id));
            // A search ends by itself after about half a minute; the user may need longer to find the phone's settings.
            _watcher.EnumerationCompleted += (_, _) => _watcher.Stop();
            _watcher.Stopped += (_, _) =>
            {
                lock (_found)
                {
                    if (_disposed || _watcher.Status != DeviceWatcherStatus.Stopped) return;
                    _watcher.Start();
                }
            };
        }

        public void Start() => _watcher.Start();

        private void Update(Action change)
        {
            IReadOnlyList<NearbyDevice> devices;
            lock (_found)
            {
                if (_disposed) return;
                change();
                devices = [.. _found.Values.Where(d => d.Name.Length > 0).Select(d => new NearbyDevice(d.Id, d.Name, MajorClass(d)))];
            }
            Changed?.Invoke(devices);
        }

        private static BluetoothMajorClass? MajorClass(DeviceInformation device) =>
            device.Properties.TryGetValue(MajorClassProperty, out var value) && value is not null
                ? (BluetoothMajorClass)Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture) : null;

        public void Dispose()
        {
            lock (_found)
            {
                if (_disposed) return;
                _disposed = true;
                if (_watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted) _watcher.Stop();
            }
        }
    }
}

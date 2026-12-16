using iPhoneLink.Core.Map;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace iPhoneLink.Bluetooth;

/// <summary>Advertises the Message Notification Service, so the phone can push message events to the PC.</summary>
public sealed class MnsServer : IDisposable
{
    private readonly RfcommServiceProvider _provider;
    private readonly StreamSocketListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private int _sessions;

    /// <summary>How many phones have an open connection for sending events.</summary>
    public int Sessions => Volatile.Read(ref _sessions);

    public event Action<MapEvent>? EventReceived;
    public event Action<string>? StatusChanged;

    private MnsServer(RfcommServiceProvider provider) => _provider = provider;

    public static async Task<MnsServer> StartAsync()
    {
        var server = new MnsServer(await RfcommServiceProvider.CreateAsync(RfcommServiceId.FromShortId(0x1133)));
        try
        {
            server._listener.ConnectionReceived += server.OnConnection;
            await server._listener.BindServiceNameAsync(server._provider.ServiceId.AsString(),
                SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication);
            // SDP attributes: service name, MAP profile 1.2, and supported features (notifications).
            server.SetAttribute(0x0100, [0x25, 3, .. "MNS"u8]);
            server.SetAttribute(0x0009, [0x35, 0x08, 0x35, 0x06, 0x19, 0x11, 0x34, 0x09, 0x01, 0x02]);
            server.SetAttribute(0x0317, [0x0A, 0x00, 0x00, 0x00, 0x1F]);
            server._provider.StartAdvertising(server._listener);
            return server;
        }
        catch
        {
            server._listener.Dispose();
            throw;
        }
    }

    private void SetAttribute(uint id, byte[] value)
    {
        using var writer = new DataWriter();
        writer.WriteBytes(value);
        _provider.SdpRawAttributes[id] = writer.DetachBuffer();
    }

    private async void OnConnection(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
    {
        // async void: nothing may escape, or the process would terminate.
        Interlocked.Increment(ref _sessions);
        try
        {
            StatusChanged?.Invoke("connected");
            await using var stream = PhoneConnector.Wrap(args.Socket);
            await MnsSession.RunAsync(stream, e => EventReceived?.Invoke(e), _stop.Token);
            StatusChanged?.Invoke("closed");
        }
        catch (Exception e) { StatusChanged?.Invoke($"failed: {e.Message}"); }
        finally { Interlocked.Decrement(ref _sessions); }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _provider.StopAdvertising(); } catch (Exception) { /* already stopped, or the radio is off */ }
        _listener.Dispose();
    }
}

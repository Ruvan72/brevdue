using System.Buffers.Binary;

namespace iPhoneLink.Core.Obex;

public sealed class ObexException(string operation, byte code)
    : IOException($"OBEX {operation} failed with response 0x{code:X2}.")
{
    public byte Code { get; } = code;
}

public sealed record ObexResult(IReadOnlyList<ObexHeader> Headers, byte[] Body)
{
    public ObexHeader? Find(byte id) => Headers.FirstOrDefault(h => h.Id == id);
}

/// <summary>
/// OBEX client session. One operation runs at a time. If an operation is cancelled midway,
/// request and response are out of step, so the session must be discarded.
/// </summary>
public sealed class ObexClient(Stream stream) : IAsyncDisposable
{
    private const ushort MaxReceive = 0x2000;
    private const int MaxBody = 64 * 1024 * 1024;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _maxSend = 255;
    private uint? _connectionId;
    private bool _broken;

    public Task ConnectAsync(Guid target, CancellationToken ct = default) => RunAsync(async () =>
    {
        byte[] prefix = [0x10, 0x00, MaxReceive >> 8, MaxReceive & 0xFF];
        var request = new ObexPacket(ObexCode.Connect, prefix,
            [new(ObexHeaderId.Target, target.ToByteArray(bigEndian: true))]);
        var response = await ExchangeAsync(request, 4, ct);
        Require(response, "CONNECT");
        _maxSend = Math.Max(255, (int)BinaryPrimitives.ReadUInt16BigEndian(response.Prefix.AsSpan(2)));
        _connectionId = response.Find(ObexHeaderId.ConnectionId)?.AsUInt32();
        return true;
    }, ct);

    /// <summary>Goes to the root folder and then down through each named folder.</summary>
    public Task SetPathAsync(string[] folders, CancellationToken ct = default) => RunAsync(async () =>
    {
        foreach (var folder in folders.Prepend(""))
        {
            // Flag 0x02: do not create the folder if it is missing.
            var request = new ObexPacket(ObexCode.SetPath, [0x02, 0x00], WithConnection([ObexHeader.Name(folder)]));
            Require(await ExchangeAsync(request, 0, ct), $"SETPATH '{folder}'");
        }
        return true;
    }, ct);

    public Task<ObexResult> GetAsync(ObexHeader[] headers, CancellationToken ct = default) => RunAsync(async () =>
    {
        var collected = new List<ObexHeader>();
        using var body = new MemoryStream();
        var request = new ObexPacket(ObexCode.GetFinal, [], WithConnection(headers));
        while (true)
        {
            var response = await ExchangeAsync(request, 0, ct);
            if (response.Code is not (ObexCode.Continue or ObexCode.Ok)) throw new ObexException("GET", response.Code);
            foreach (var h in response.Headers)
            {
                if (h.Id is ObexHeaderId.Body or ObexHeaderId.EndOfBody) body.Write(h.Value);
                else collected.Add(h);
            }
            if (body.Length > MaxBody) throw new InvalidDataException("OBEX body is too large.");
            if (response.Code == ObexCode.Ok) return new ObexResult(collected, body.ToArray());
            request = new ObexPacket(ObexCode.GetFinal, [], WithConnection([]));
        }
    }, ct);

    public Task<ObexResult> PutAsync(ObexHeader[] headers, byte[] body, CancellationToken ct = default) => RunAsync(async () =>
    {
        var offset = 0;
        var pending = WithConnection(headers);
        while (true)
        {
            var room = _maxSend - 3 - pending.Sum(h => h.EncodedLength) - 3;
            if (room <= 0) throw new InvalidOperationException("OBEX headers exceed the peer's packet size.");
            var size = Math.Min(room, body.Length - offset);
            var last = offset + size == body.Length;
            pending.Add(new(last ? ObexHeaderId.EndOfBody : ObexHeaderId.Body, body.AsSpan(offset, size).ToArray()));
            var response = await ExchangeAsync(new(last ? ObexCode.PutFinal : ObexCode.Put, [], pending), 0, ct);
            offset += size;
            if (last)
            {
                Require(response, "PUT");
                return new ObexResult(response.Headers, []);
            }
            if (response.Code != ObexCode.Continue) throw new ObexException("PUT", response.Code);
            pending = WithConnection([]);
        }
    }, ct);

    private List<ObexHeader> WithConnection(ObexHeader[] headers) =>
        _connectionId is { } id ? [ObexHeader.ConnectionId(id), .. headers] : [.. headers];

    private static void Require(ObexPacket response, string operation)
    {
        if (response.Code != ObexCode.Ok) throw new ObexException(operation, response.Code);
    }

    private async Task<ObexPacket> ExchangeAsync(ObexPacket request, int successPrefix, CancellationToken ct)
    {
        await stream.WriteAsync(request.ToBytes(), ct);
        await stream.FlushAsync(ct);
        var raw = await ObexPacket.ReadRawAsync(stream, ct) ?? throw new EndOfStreamException("The phone closed the connection.");
        // Some peers omit the CONNECT fields when they reject the request.
        return ObexPacket.Parse(raw, raw[0] == ObexCode.Ok ? successPrefix : Math.Min(successPrefix, raw.Length - 3));
    }

    private async Task<T> RunAsync<T>(Func<Task<T>> operation, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_broken) throw new InvalidOperationException("The OBEX session is no longer usable; reconnect.");
            return await operation();
        }
        catch (Exception e) when (e is not (ObexException or InvalidOperationException))
        {
            _broken = true;
            throw;
        }
        finally { _gate.Release(); }
    }

    public ValueTask DisposeAsync() => stream.DisposeAsync();
}

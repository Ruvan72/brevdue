using System.Buffers.Binary;
using System.Text;

namespace iPhoneLink.Core.Obex;

public static class ObexCode
{
    public const byte Connect = 0x80, Disconnect = 0x81, Put = 0x02, PutFinal = 0x82,
        Get = 0x03, GetFinal = 0x83, SetPath = 0x85, Abort = 0xFF;
    public const byte Continue = 0x90, Ok = 0xA0, BadRequest = 0xC0, Forbidden = 0xC3, NotImplemented = 0xD1;
}

public static class ObexHeaderId
{
    public const byte Name = 0x01, Type = 0x42, Target = 0x46, Body = 0x48, EndOfBody = 0x49,
        Who = 0x4A, AppParams = 0x4C, ConnectionId = 0xCB;
}

/// <summary>A raw header. <see cref="Value"/> excludes the id and length prefix.</summary>
public sealed record ObexHeader(byte Id, byte[] Value)
{
    public static ObexHeader Name(string name) =>
        new(ObexHeaderId.Name, name.Length == 0 ? [] : Encoding.BigEndianUnicode.GetBytes(name + "\0"));

    public static ObexHeader Type(string type) => new(ObexHeaderId.Type, Encoding.ASCII.GetBytes(type + "\0"));

    public static ObexHeader ConnectionId(uint id)
    {
        var value = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(value, id);
        return new(ObexHeaderId.ConnectionId, value);
    }

    public string AsUnicode() => Encoding.BigEndianUnicode.GetString(Value).TrimEnd('\0');
    public uint AsUInt32() => BinaryPrimitives.ReadUInt32BigEndian(Value);

    /// <summary>The top two bits of the id define the encoding: 00/01 length-prefixed, 10 one byte, 11 four bytes.</summary>
    internal bool IsLengthPrefixed => Id >> 6 < 2;
    public int EncodedLength => Value.Length + (IsLengthPrefixed ? 3 : 1);
}

/// <summary>An OBEX request or response. <see cref="Prefix"/> holds the fixed fields of CONNECT and SETPATH.</summary>
public sealed record ObexPacket(byte Code, byte[] Prefix, IReadOnlyList<ObexHeader> Headers)
{
    public ObexPacket(byte code, params ObexHeader[] headers) : this(code, [], headers) { }

    public ObexHeader? Find(byte id) => Headers.FirstOrDefault(h => h.Id == id);

    public byte[] ToBytes()
    {
        var length = 3 + Prefix.Length + Headers.Sum(h => h.EncodedLength);
        if (length > ushort.MaxValue) throw new InvalidOperationException("OBEX packet is too large.");
        var buffer = new byte[length];
        buffer[0] = Code;
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(1), (ushort)length);
        Prefix.CopyTo(buffer, 3);
        var pos = 3 + Prefix.Length;
        foreach (var header in Headers)
        {
            buffer[pos++] = header.Id;
            if (header.IsLengthPrefixed)
            {
                BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(pos), (ushort)header.EncodedLength);
                pos += 2;
            }
            header.Value.CopyTo(buffer, pos);
            pos += header.Value.Length;
        }
        return buffer;
    }

    public static ObexPacket Parse(ReadOnlySpan<byte> data, int prefixLength)
    {
        if (data.Length < 3 + prefixLength) throw new InvalidDataException("Truncated OBEX packet.");
        var headers = new List<ObexHeader>();
        var pos = 3 + prefixLength;
        while (pos < data.Length)
        {
            var id = data[pos];
            int start, size;
            if (id >> 6 < 2)
            {
                if (pos + 3 > data.Length) throw new InvalidDataException("Truncated OBEX header.");
                start = pos + 3;
                size = BinaryPrimitives.ReadUInt16BigEndian(data[(pos + 1)..]) - 3;
            }
            else
            {
                start = pos + 1;
                size = id >> 6 == 2 ? 1 : 4;
            }
            if (size < 0 || start + size > data.Length) throw new InvalidDataException("Invalid OBEX header length.");
            headers.Add(new(id, data.Slice(start, size).ToArray()));
            pos = start + size;
        }
        return new(data[0], data.Slice(3, prefixLength).ToArray(), headers);
    }

    /// <summary>Reads one whole packet, or null when the peer closed the link between packets.</summary>
    public static async Task<byte[]?> ReadRawAsync(Stream stream, CancellationToken ct)
    {
        var head = new byte[3];
        var read = await stream.ReadAtLeastAsync(head, 3, throwOnEndOfStream: false, ct);
        if (read == 0) return null;
        if (read < 3) throw new EndOfStreamException();
        var length = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(1));
        if (length < 3) throw new InvalidDataException("Invalid OBEX packet length.");
        var packet = new byte[length];
        head.CopyTo(packet, 0);
        await stream.ReadExactlyAsync(packet.AsMemory(3), ct);
        return packet;
    }
}

/// <summary>Tag-length-value application parameters used by MAP and PBAP.</summary>
public static class AppParams
{
    public static (byte, byte[]) U8(byte tag, byte value) => (tag, [value]);
    public static (byte, byte[]) U16(byte tag, ushort value) => (tag, [(byte)(value >> 8), (byte)value]);

    public static ObexHeader Header(params (byte Tag, byte[] Value)[] items) =>
        new(ObexHeaderId.AppParams, [.. items.SelectMany(i => (byte[])[i.Tag, (byte)i.Value.Length, .. i.Value])]);
}

using System.Buffers.Binary;
using System.Text;

namespace iPhoneLink.Core.Ancs;

public enum AncsEventKind : byte { Added, Modified, Removed }
public enum AncsAttribute : byte { AppId, Title, Subtitle, Message, MessageSize, Date }

/// <summary>Service ids from Apple's Notification Center Service specification.</summary>
public static class AncsIds
{
    public static readonly Guid Service = new("7905F431-B5CE-4E99-A40F-4B1E122D00D0");
    public static readonly Guid NotificationSource = new("9FBF120D-6301-42D9-8C58-25E699A21DBD");
    public static readonly Guid ControlPoint = new("69D1D8F3-45E1-49A8-9821-9BBDFDAAD9D9");
    public static readonly Guid DataSource = new("22EAC6E9-24D6-4BB5-BE44-B36ACE7C7BFB");
}

public sealed record AncsEvent(AncsEventKind Kind, byte Flags, byte Category, uint Uid)
{
    /// <summary>True for notifications that already existed when we subscribed.</summary>
    public bool IsPreExisting => (Flags & 0x04) != 0;

    public static AncsEvent? Parse(ReadOnlySpan<byte> data) => data.Length < 8 ? null
        : new((AncsEventKind)data[0], data[1], data[2], BinaryPrimitives.ReadUInt32LittleEndian(data[4..]));
}

/// <summary>Requests notification details and reassembles the fragmented reply.</summary>
public sealed class AncsAttributeReader
{
    private const int RequestedCount = 3;
    private readonly List<byte> _buffer = [];

    public static byte[] CreateRequest(uint uid, ushort maxLength = 512)
    {
        byte lo = (byte)maxLength, hi = (byte)(maxLength >> 8);
        var head = new byte[5]; // command 0 (get notification attributes) + uid
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(1), uid);
        return [.. head, (byte)AncsAttribute.AppId, (byte)AncsAttribute.Title, lo, hi, (byte)AncsAttribute.Message, lo, hi];
    }

    public void Reset() => _buffer.Clear();

    /// <summary>Returns the attributes once all fragments have arrived, otherwise null.</summary>
    public (uint Uid, IReadOnlyDictionary<AncsAttribute, string> Values)? Append(ReadOnlySpan<byte> fragment)
    {
        _buffer.AddRange(fragment);
        ReadOnlySpan<byte> data = _buffer.ToArray();
        if (data.Length < 5) return null;
        var values = new Dictionary<AncsAttribute, string>();
        var pos = 5;
        for (var i = 0; i < RequestedCount; i++)
        {
            if (pos + 3 > data.Length) return null;
            var size = BinaryPrimitives.ReadUInt16LittleEndian(data[(pos + 1)..]);
            if (pos + 3 + size > data.Length) return null;
            values[(AncsAttribute)data[pos]] = Encoding.UTF8.GetString(data.Slice(pos + 3, size));
            pos += 3 + size;
        }
        _buffer.Clear();
        return (BinaryPrimitives.ReadUInt32LittleEndian(data[1..]), values);
    }
}

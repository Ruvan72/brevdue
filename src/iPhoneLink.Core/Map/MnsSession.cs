using iPhoneLink.Core.Obex;

namespace iPhoneLink.Core.Map;

public sealed record MapEvent(string Type, string? Handle, string? Folder, string? MessageType);

/// <summary>Server side of one Message Notification Service connection opened by the phone.</summary>
public static class MnsSession
{
    private static readonly byte[] Target = new Guid("bb582b41-420c-11db-b0de-0800200c9a66").ToByteArray(bigEndian: true);
    private const int MaxReport = 1024 * 1024;

    public static async Task RunAsync(Stream stream, Action<MapEvent> onEvent, CancellationToken ct = default)
    {
        using var body = new MemoryStream();
        while (await ObexPacket.ReadRawAsync(stream, ct) is { } raw)
        {
            ObexPacket response;
            IReadOnlyList<MapEvent> events = [];
            switch (raw[0])
            {
                case ObexCode.Connect:
                    var isMns = ObexPacket.Parse(raw, 4).Find(ObexHeaderId.Target)?.Value.AsSpan().SequenceEqual(Target) == true;
                    response = new(isMns ? ObexCode.Ok : ObexCode.Forbidden, [0x10, 0x00, 0x20, 0x00],
                        isMns ? [ObexHeader.ConnectionId(1), new(ObexHeaderId.Who, Target)] : []);
                    break;
                case ObexCode.Put or ObexCode.PutFinal:
                    foreach (var h in ObexPacket.Parse(raw, 0).Headers)
                        if (h.Id is ObexHeaderId.Body or ObexHeaderId.EndOfBody) body.Write(h.Value);
                    if (body.Length > MaxReport) throw new InvalidDataException("MAP event report is too large.");
                    if (raw[0] == ObexCode.Put) { response = new(ObexCode.Continue); break; }
                    try
                    {
                        events = ParseReport(body.ToArray());
                        response = new(ObexCode.Ok);
                    }
                    catch (System.Xml.XmlException) { response = new(ObexCode.BadRequest); }
                    body.SetLength(0);
                    break;
                case ObexCode.Disconnect or ObexCode.Abort:
                    body.SetLength(0);
                    response = new(ObexCode.Ok);
                    break;
                default:
                    response = new(ObexCode.NotImplemented);
                    break;
            }
            await stream.WriteAsync(response.ToBytes(), ct);
            await stream.FlushAsync(ct);
            foreach (var e in events) onEvent(e);
            if (raw[0] == ObexCode.Disconnect) return;
        }
    }

    public static IReadOnlyList<MapEvent> ParseReport(byte[] xml) =>
        [.. MapXml.Parse(xml).Descendants("event").Select(e => new MapEvent(
            (string?)e.Attribute("type") ?? "", (string?)e.Attribute("handle"),
            (string?)e.Attribute("folder"), (string?)e.Attribute("msg_type")))];
}

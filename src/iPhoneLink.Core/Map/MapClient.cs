using System.Text;
using System.Xml;
using System.Xml.Linq;
using iPhoneLink.Core.Obex;

namespace iPhoneLink.Core.Map;

public sealed record MapMessageInfo(string Handle, string Type, string Subject, string DateTime,
    string? SenderName, string? SenderAddress, string? RecipientName, string? RecipientAddress, bool IsRead, int AttachmentSize);

/// <summary>Message Access Profile client: lists, reads and sends messages through the phone.</summary>
public sealed class MapClient(Stream stream) : IAsyncDisposable
{
    private static readonly Guid Target = new("bb582b40-420c-11db-b0de-0800200c9a66");
    private readonly ObexClient _obex = new(stream);

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        await _obex.ConnectAsync(Target, ct);
        await _obex.SetPathAsync(["telecom", "msg"], ct);
    }

    /// <summary>Newest first, skipping the number given by the offset.</summary>
    public async Task<IReadOnlyList<MapMessageInfo>> ListAsync(string folder, ushort max, CancellationToken ct = default, ushort offset = 0)
    {
        var result = await _obex.GetAsync([
            ObexHeader.Type("x-bt/MAP-msg-listing"), ObexHeader.Name(folder),
            AppParams.Header(AppParams.U16(0x01, max), AppParams.U16(0x02, offset))], ct); // max count, start offset
        return ParseListing(result.Body);
    }

    /// <summary>Attachments can be left out, as whole pictures would take long to transfer.</summary>
    public async Task<BMessage> GetAsync(string handle, bool attachments = true, CancellationToken ct = default) =>
        BMessage.Parse(await GetRawAsync(handle, attachments, ct));

    public async Task<byte[]> GetRawAsync(string handle, bool attachments = true, CancellationToken ct = default)
    {
        var result = await _obex.GetAsync([
            ObexHeader.Type("x-bt/message"), ObexHeader.Name(handle),
            AppParams.Header(AppParams.U8(0x0A, attachments ? (byte)1 : (byte)0), AppParams.U8(0x14, 1))], ct); // attachments, UTF-8
        return result.Body;
    }

    /// <summary>Success means the phone accepted the message, not that it was delivered.</summary>
    public async Task<string?> SendAsync(IReadOnlyList<string> recipients, string text, bool asMms = false, CancellationToken ct = default)
    {
        var result = await _obex.PutAsync([
            ObexHeader.Type("x-bt/message"), ObexHeader.Name("outbox"),
            AppParams.Header(AppParams.U8(0x14, 1))], BMessage.CreateOutgoing(recipients, text, asMms), ct);
        return result.Find(ObexHeaderId.Name)?.AsUnicode();
    }

    /// <summary>Marks a message as read on the phone, which may send the sender a read receipt.</summary>
    public Task SetReadAsync(string handle, CancellationToken ct = default) => _obex.PutAsync([
        ObexHeader.Type("x-bt/messageStatus"), ObexHeader.Name(handle),
        AppParams.Header(AppParams.U8(0x17, 0), AppParams.U8(0x18, 1))], [0x30], ct); // indicator: read status, value: yes

    /// <summary>Asks the phone to connect back to our notification server.</summary>
    public Task SetNotificationsAsync(bool enabled, CancellationToken ct = default) => _obex.PutAsync([
        ObexHeader.Type("x-bt/MAP-NotificationRegistration"),
        AppParams.Header(AppParams.U8(0x0E, enabled ? (byte)1 : (byte)0))], [0x30], ct);

    public static IReadOnlyList<MapMessageInfo> ParseListing(byte[] xml) =>
        [.. MapXml.Parse(xml).Descendants("msg").Select(m => new MapMessageInfo(
            (string?)m.Attribute("handle") ?? "", (string?)m.Attribute("type") ?? "",
            (string?)m.Attribute("subject") ?? "", (string?)m.Attribute("datetime") ?? "",
            (string?)m.Attribute("sender_name"), (string?)m.Attribute("sender_addressing"),
            (string?)m.Attribute("recipient_name"), (string?)m.Attribute("recipient_addressing"),
            (string?)m.Attribute("read") == "yes",
            int.TryParse((string?)m.Attribute("attachment_size"), out var size) ? size : 0))];

    public ValueTask DisposeAsync() => _obex.DisposeAsync();
}

internal static class MapXml
{
    public static XDocument Parse(byte[] data)
    {
        // Message text can contain control characters that are illegal in XML 1.0.
        var text = string.Concat(Encoding.UTF8.GetString(data).TrimStart('﻿')
            .Where(c => c >= ' ' || c is '\t' or '\n' or '\r'));
        using var reader = XmlReader.Create(new StringReader(text),
            new() { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        return XDocument.Load(reader);
    }
}

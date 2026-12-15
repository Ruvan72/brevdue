using System.Text;
using iPhoneLink.Core.Ancs;
using iPhoneLink.Core.Map;
using iPhoneLink.Core.Obex;
using iPhoneLink.Core.Pbap;

namespace iPhoneLink.Core.Tests;

public class ProtocolTests
{
    /// <summary>Fake phone: answers every written packet using a handler.</summary>
    private sealed class FakePhone(Func<byte[], ObexPacket> handler) : Stream
    {
        private readonly Queue<byte> _replies = new();
        public List<byte[]> Requests { get; } = [];
        public override void Write(byte[] b, int o, int c)
        {
            var request = b.AsSpan(o, c).ToArray();
            Requests.Add(request);
            foreach (var x in handler(request).ToBytes()) _replies.Enqueue(x);
        }
        // One byte at a time, so the reader has to cope with fragmentation.
        public override int Read(byte[] b, int o, int c)
        {
            if (c == 0 || !_replies.TryDequeue(out var x)) return 0;
            b[o] = x;
            return 1;
        }
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get; set; }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
    }

    private static ObexPacket Accept(byte maxHigh = 0x04) =>
        new(ObexCode.Ok, [0x10, 0, maxHigh, 0], [ObexHeader.ConnectionId(7)]);

    [Fact]
    public void Packet_has_expected_wire_format()
    {
        var bytes = new ObexPacket(ObexCode.GetFinal, ObexHeader.ConnectionId(1), ObexHeader.Name("a")).ToBytes();
        Assert.Equal("83000FCB0000000101000700610000", Convert.ToHexString(bytes));
        Assert.Equal("a", ObexPacket.Parse(bytes, 0).Find(ObexHeaderId.Name)!.AsUnicode());
    }

    [Fact]
    public void Corrupt_header_length_is_rejected() =>
        Assert.Throws<InvalidDataException>(() => ObexPacket.Parse([0xA0, 0, 6, 0x48, 0xFF, 0xFF], 0));

    [Fact]
    public async Task Listing_is_joined_across_packets()
    {
        var xml = Encoding.UTF8.GetBytes("""<MAP-msg-listing version="1.0"><msg handle="01" subject="Hej æøå" datetime="20261215T101500" sender_name="Anna" sender_addressing="+4511111111" type="SMS_GSM" read="no" attachment_size="0"/></MAP-msg-listing>""");
        var gets = 0;
        var phone = new FakePhone(r => r[0] switch
        {
            ObexCode.Connect => Accept(),
            ObexCode.GetFinal when gets++ == 0 => new(ObexCode.Continue, new ObexHeader(ObexHeaderId.Body, xml[..50])),
            ObexCode.GetFinal => new(ObexCode.Ok, new ObexHeader(ObexHeaderId.EndOfBody, xml[50..])),
            _ => new(ObexCode.Ok)
        });
        await using var map = new MapClient(phone);
        await map.ConnectAsync();
        var message = Assert.Single(await map.ListAsync("inbox", 10));
        Assert.Equal(("01", "Hej æøå", "Anna", false), (message.Handle, message.Subject, message.SenderName, message.IsRead));
        Assert.Equal(3, phone.Requests.Count(r => r[0] == ObexCode.SetPath)); // root, telecom, msg
    }

    [Fact]
    public async Task Long_message_is_split_to_the_negotiated_size()
    {
        var phone = new FakePhone(r => r[0] switch
        {
            ObexCode.Connect => Accept(0x02), // 512 bytes
            ObexCode.Put => new(ObexCode.Continue),
            ObexCode.PutFinal => new(ObexCode.Ok, ObexHeader.Name("42")),
            _ => new(ObexCode.Ok)
        });
        await using var map = new MapClient(phone);
        await map.ConnectAsync();
        var text = new string('å', 1000);
        Assert.Equal("42", await map.SendAsync("+4511111111", text));

        var puts = phone.Requests.Where(r => r[0] is ObexCode.Put or ObexCode.PutFinal).ToList();
        Assert.True(puts.Count > 1);
        Assert.All(puts, p => Assert.True(p.Length <= 512));
        var body = puts.SelectMany(p => ObexPacket.Parse(p, 0).Headers)
            .Where(h => h.Id is ObexHeaderId.Body or ObexHeaderId.EndOfBody).SelectMany(h => h.Value).ToArray();
        Assert.Equal(text, BMessage.Parse(body).Text);
    }

    [Fact]
    public async Task Rejected_connect_reports_the_code()
    {
        await using var map = new MapClient(new FakePhone(_ => new(ObexCode.Forbidden)));
        Assert.Equal(ObexCode.Forbidden, (await Assert.ThrowsAsync<ObexException>(() => map.ConnectAsync())).Code);
    }

    [Theory]
    [InlineData("Hej 👋\nlinje 2")]
    [InlineData("END:MSG\nEND:BMSG")]
    public void Outgoing_text_survives_and_length_is_correct(string text)
    {
        var bytes = BMessage.CreateOutgoing("+4511111111", text);
        Assert.Equal(text, BMessage.Parse(bytes).Text);
        var raw = Encoding.UTF8.GetString(bytes);
        var content = raw[raw.IndexOf("BEGIN:MSG")..raw.IndexOf("END:BBODY")];
        Assert.Contains($"LENGTH:{Encoding.UTF8.GetByteCount(content)}\r\n", raw);
    }

    [Fact]
    public void Recipient_cannot_inject_lines() =>
        Assert.Throws<ArgumentException>(() => BMessage.CreateOutgoing("+45\r\nTEL:+46", "x"));

    [Fact]
    public void Sender_is_read_from_the_card_outside_the_envelope()
    {
        var m = BMessage.Parse(Encoding.UTF8.GetBytes("BEGIN:BMSG\r\nSTATUS:READ\r\nTYPE:SMS_GSM\r\nFOLDER:telecom/msg/inbox\r\nBEGIN:VCARD\r\nFN:Anna\r\nTEL:+4511111111\r\nEND:VCARD\r\nBEGIN:BENV\r\nBEGIN:VCARD\r\nFN:Mig\r\nTEL:+4522222222\r\nEND:VCARD\r\nBEGIN:BBODY\r\nBEGIN:MSG\r\nHej\r\nEND:MSG\r\nEND:BBODY\r\nEND:BENV\r\nEND:BMSG\r\n"));
        Assert.Equal(("Anna", "+4511111111", "Hej", true), (m.SenderName, m.SenderAddress, m.Text, m.IsRead));
    }

    [Fact]
    public async Task Notification_server_accepts_phone_and_raises_event()
    {
        var target = new Guid("bb582b41-420c-11db-b0de-0800200c9a66").ToByteArray(bigEndian: true);
        var report = Encoding.UTF8.GetBytes("""<MAP-event-report version="1.0"><event type="NewMessage" handle="09" folder="telecom/msg/inbox" msg_type="SMS_GSM"/></MAP-event-report>""");
        byte[] input = [
            .. new ObexPacket(ObexCode.Connect, [0x10, 0, 0x10, 0], [new(ObexHeaderId.Target, target)]).ToBytes(),
            .. new ObexPacket(ObexCode.Put, new ObexHeader(ObexHeaderId.Body, report[..20])).ToBytes(),
            .. new ObexPacket(ObexCode.PutFinal, new ObexHeader(ObexHeaderId.EndOfBody, report[20..])).ToBytes(),
            .. new ObexPacket(ObexCode.Disconnect).ToBytes()];
        var output = new MemoryStream();
        var events = new List<MapEvent>();
        await MnsSession.RunAsync(new DuplexStream(new MemoryStream(input), output), events.Add);
        Assert.Equal(new MapEvent("NewMessage", "09", "telecom/msg/inbox", "SMS_GSM"), Assert.Single(events));
        Assert.Equal(ObexCode.Ok, output.ToArray()[0]);
    }

    [Fact]
    public void Contacts_handle_folding_groups_and_missing_full_name()
    {
        var contacts = VCard.Parse("BEGIN:VCARD\r\nVERSION:3.0\r\nN:Jensen;Anna\r\nitem1.TEL;TYPE=CELL:+45 11 11\r\n  11 11\r\nEND:VCARD\r\nBEGIN:VCARD\r\nFN:Firma\\, ApS\r\nEMAIL:a@example.com\r\nEND:VCARD\r\n");
        Assert.Equal("Anna Jensen", contacts[0].Name);
        Assert.Equal("+45 11 11 11 11", Assert.Single(contacts[0].PhoneNumbers));
        Assert.Equal("Firma, ApS", contacts[1].Name);
        Assert.Equal("a@example.com", Assert.Single(contacts[1].Emails));
    }

    [Fact]
    public void Ancs_event_and_fragmented_attributes_are_parsed()
    {
        Assert.Equal(new AncsEvent(AncsEventKind.Added, 0x04, 4, 0x01020304), AncsEvent.Parse([0, 4, 4, 1, 4, 3, 2, 1]));
        byte[] reply = [0, 4, 3, 2, 1, 0, 3, 0, .. "app"u8, 1, 2, 0, .. "Hi"u8, 3, 4, 0, .. "æø"u8];
        var reader = new AncsAttributeReader();
        Assert.Null(reader.Append(reply.AsSpan(0, 12)));
        var result = reader.Append(reply.AsSpan(12));
        Assert.Equal(0x01020304u, result!.Value.Uid);
        Assert.Equal("æø", result.Value.Values[AncsAttribute.Message]);
    }
}

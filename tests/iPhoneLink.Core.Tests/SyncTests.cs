using System.Net.Sockets;
using System.Net;
using System.Text;
using iPhoneLink.Core.Map;
using iPhoneLink.Core.Obex;
using iPhoneLink.Core.Pbap;
using iPhoneLink.Data;

namespace iPhoneLink.Core.Tests;

public sealed class SyncTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"iphonelink-{Guid.NewGuid():N}.db");
    private readonly CancellationTokenSource _stop = new();

    /// <summary>A phone on a loopback socket, with a link that can be cut.</summary>
    private sealed class FakeGateway : IPhoneGateway
    {
        private Socket? _link;
        public List<(string Handle, string Time, string Text)> Inbox { get; } = [];
        public HashSet<string> ReadHandles { get; } = [];
        public List<string> Sent { get; } = [];
        public bool Reachable { get; set; } = true;
        public Exception? Refusal { get; set; }
        public bool CutDuringSend { get; set; }
        public event Action? MessagesChanged;

        public void Cut() => _link?.Dispose();
        public void Notify() => MessagesChanged?.Invoke();
        public Task StartNotificationServerAsync() => Task.CompletedTask;
        public Task<Stream> OpenContactsAsync(CancellationToken ct) => throw new IOException();

        public async Task<Stream> OpenMessagesAsync(CancellationToken ct)
        {
            if (Refusal is not null) throw Refusal;
            if (!Reachable) throw new IOException("out of range");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new TcpClient();
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
            _link = await listener.AcceptSocketAsync(ct);
            _ = ServeAsync(new NetworkStream(_link, ownsSocket: true));
            return client.GetStream();
        }

        private async Task ServeAsync(Stream stream)
        {
            try
            {
                using var body = new MemoryStream();
                while (await ObexPacket.ReadRawAsync(stream, default) is { } raw)
                {
                    var request = ObexPacket.Parse(raw, raw[0] switch { ObexCode.Connect => 4, ObexCode.SetPath => 2, _ => 0 });
                    var type = request.Find(ObexHeaderId.Type) is { } t ? Encoding.ASCII.GetString(t.Value).TrimEnd('\0') : "";
                    var reply = new ObexPacket(ObexCode.Ok);
                    if (raw[0] == ObexCode.Connect) reply = new(ObexCode.Ok, [0x10, 0, 0x10, 0], [ObexHeader.ConnectionId(1)]);
                    else if (type == "x-bt/MAP-msg-listing") reply = Body("<MAP-msg-listing>" + string.Concat(Inbox.AsEnumerable().Reverse().Select(m =>
                        $"<msg handle=\"{m.Handle}\" subject=\"{m.Text}\" datetime=\"{m.Time}\" sender_addressing=\"+4522222222\" type=\"SMS_GSM\" read=\"{(ReadHandles.Contains(m.Handle) ? "yes" : "no")}\"/>")) + "</MAP-msg-listing>");
                    else if (raw[0] == ObexCode.GetFinal)
                        reply = Body($"BEGIN:BMSG\r\nBEGIN:MSG\r\n{Inbox.Single(m => m.Handle == request.Find(ObexHeaderId.Name)!.AsUnicode()).Text}\r\nEND:MSG\r\nEND:BMSG\r\n");
                    else if (type == "x-bt/messageStatus") ReadHandles.Add(request.Find(ObexHeaderId.Name)!.AsUnicode());
                    else if (type == "x-bt/message")
                    {
                        Sent.Add(BMessage.Parse(request.Find(ObexHeaderId.EndOfBody)!.Value).Text);
                        if (CutDuringSend) { Cut(); return; }
                    }
                    await stream.WriteAsync(reply.ToBytes());
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }

        private static ObexPacket Body(string text) => new(ObexCode.Ok, new ObexHeader(ObexHeaderId.EndOfBody, Encoding.UTF8.GetBytes(text)));
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition(), "Condition was not met within 10 seconds.");
    }

    private MessageStore Open(string password = "test") => new(_path, password);

    [Fact]
    public async Task Draft_survives_lost_link_reconnect_and_restart()
    {
        var phone = new FakeGateway();
        using (var store = Open())
        {
            var sync = new SyncService(phone, store);
            var run = sync.RunAsync(_stop.Token);
            await Until(() => sync.State == LinkState.Connected);
            store.SaveDraft("+4522222222", "Jeg er ved at skr");

            phone.Reachable = false;
            phone.Cut();
            sync.Wake();
            await Until(() => sync.State == LinkState.Disconnected);
            store.SaveDraft("+4522222222", "Jeg er ved at skrive");
            phone.Inbox.Add(("1", "20261215T120000", "Svar imens"));
            phone.Reachable = true;
            sync.Wake();
            await Until(() => sync.State == LinkState.Connected && store.GetMessages("+4522222222").Count == 1);
            Assert.Equal("Jeg er ved at skrive", store.GetDraft("+4522222222"));
            _stop.Cancel();
            await run;
        }
        using var reopened = Open();
        Assert.Equal("Jeg er ved at skrive", reopened.GetConversations().Single().Draft);
    }

    [Fact]
    public async Task Phone_that_is_away_is_not_reported_as_missing_access_and_reconnects()
    {
        var phone = new FakeGateway { Refusal = new PhoneOutOfReachException() };
        using var store = Open();
        var sync = new SyncService(phone, store);
        var states = new List<LinkState>();
        sync.StateChanged += states.Add;
        var run = sync.RunAsync(_stop.Token);
        await Until(() => sync.State == LinkState.OutOfReach);
        phone.Refusal = null;
        sync.Wake();
        await Until(() => sync.State == LinkState.Connected);
        Assert.Equal([LinkState.OutOfReach, LinkState.Connected], states);
        _stop.Cancel();
        await run;
    }

    [Fact]
    public async Task Message_written_offline_is_sent_once_after_reconnect()
    {
        var phone = new FakeGateway { Reachable = false };
        using var store = Open();
        var sync = new SyncService(phone, store);
        var run = sync.RunAsync(_stop.Token);
        await Until(() => sync.State == LinkState.Disconnected);
        store.SaveDraft("+4522222222", "Hej");
        sync.Send("+4522222222", "Hej");
        Assert.Equal("", store.GetDraft("+4522222222"));
        phone.Reachable = true;
        sync.Wake();
        await Until(() => store.GetMessages("+4522222222").Single().Status == MessageStatus.Sent);
        Assert.Equal(["Hej"], phone.Sent);
        _stop.Cancel();
        await run;
    }

    [Fact]
    public async Task Link_lost_while_sending_is_not_resent_automatically()
    {
        var phone = new FakeGateway { CutDuringSend = true };
        using var store = Open();
        var sync = new SyncService(phone, store);
        var run = sync.RunAsync(_stop.Token);
        await Until(() => sync.State == LinkState.Connected);
        sync.Send("+4522222222", "Kun én gang");
        await Until(() => store.GetMessages("+4522222222").Single().Status == MessageStatus.Uncertain);
        phone.CutDuringSend = false;
        await Until(() => sync.State == LinkState.Connected);
        await Task.Delay(300);
        Assert.Single(phone.Sent);
        _stop.Cancel();
        await run;
    }

    [Fact]
    public async Task Messages_are_neither_duplicated_nor_announced_on_first_import()
    {
        var phone = new FakeGateway();
        phone.Inbox.Add(("1", "20261215T120000", "Gammel"));
        using var store = Open();
        var sync = new SyncService(phone, store);
        var announced = new List<string>();
        sync.MessageArrived += m => announced.Add(m.Text);
        var run = sync.RunAsync(_stop.Token);
        await Until(() => store.GetMeta("imported") is not null);

        phone.Cut();
        phone.Inbox[0] = ("99", "20261215T120000", "Gammel"); // same message, new handle after reconnect
        phone.Inbox.Add(("100", "20261215T120100", "Ny"));
        phone.Notify();
        await Until(() => announced.Count > 0);
        Assert.Equal(["Ny"], announced);
        Assert.Equal(["Gammel", "Ny"], store.GetMessages("+4522222222").Select(m => m.Text));
        Assert.Equal(2, store.GetConversations().Single().Unread);
        _stop.Cancel();
        await run;
    }

    [Fact]
    public async Task Message_read_on_the_phone_is_no_longer_unread()
    {
        var phone = new FakeGateway();
        phone.Inbox.Add(("1", "20261215T120000", "Første"));
        phone.Inbox.Add(("2", "20261215T120100", "Anden"));
        using var store = Open();
        var sync = new SyncService(phone, store) { UnreadPollInterval = TimeSpan.FromMilliseconds(50) };
        var run = sync.RunAsync(_stop.Token);
        await Until(() => store.GetConversations().SingleOrDefault()?.Unread == 2);
        phone.ReadHandles.Add("1");
        await Until(() => store.GetConversations().Single().Unread == 1);
        phone.ReadHandles.Add("2");
        await Until(() => !store.HasUnread());
        _stop.Cancel();
        await run;
    }

    [Fact]
    public async Task Message_read_on_the_pc_while_offline_is_marked_on_the_phone_later()
    {
        var phone = new FakeGateway();
        phone.Inbox.Add(("1", "20261215T120000", "Hej"));
        using var store = Open();
        var sync = new SyncService(phone, store);
        var run = sync.RunAsync(_stop.Token);
        await Until(() => store.HasUnread());
        Assert.Empty(phone.ReadHandles); // receiving alone must not mark it

        phone.Reachable = false;
        phone.Cut();
        sync.Wake();
        await Until(() => sync.State == LinkState.Disconnected);
        Assert.True(store.MarkRead("+4522222222"));
        phone.Reachable = true;
        sync.Wake();
        await Until(() => phone.ReadHandles.Contains("1"));
        _stop.Cancel();
        await run;
    }

    [Fact]
    public void Spellings_of_a_number_share_a_conversation()
    {
        Assert.Equal("+4522222222", PhoneAddress.Normalize("22 22 22 22", "DK"));
        Assert.Equal("+4522222222", PhoneAddress.Normalize("0045 22222222", "DK"));
        Assert.Equal("+4522222222", PhoneAddress.Normalize("+45 22 22 22 22", "DK"));
        Assert.False(PhoneAddress.CanReply("PostNord"));
        Assert.True(PhoneAddress.CanReply("+4522222222"));
    }

    [Fact]
    public void Country_is_learned_from_contacts_and_existing_threads_are_merged()
    {
        using var store = Open();
        store.Queue("22 22 22 22", "Hej");
        store.AddIncoming("+4522222222", null, "Hej selv", DateTimeOffset.Now, true, "1");
        store.ReplaceContacts([new("A", ["+4533333333"], []), new("B", ["+4544444444"], []), new("C", ["+12025550123"], [])]);
        Assert.Equal(2, store.GetMessages(Assert.Single(store.GetConversations()).Key).Count);
        Assert.Equal("+4522222222", store.KeyFor("22222222"));
    }

    [Fact]
    public void Contacts_give_names_and_photos_and_search_handles_danish_letters()
    {
        using var store = Open();
        var contact = Assert.Single(VCard.Parse("BEGIN:VCARD\nFN:Østen Ærø\nTEL:+45 22 22 22 22\nPHOTO;ENCODING=b;TYPE=JPEG:AQ\n ID\nEND:VCARD\n"));
        store.ReplaceContacts([contact]);
        store.AddIncoming("+4522222222", null, "Hej", DateTimeOffset.Now, false, "1");
        var conversation = Assert.Single(store.GetConversations("østen"));
        Assert.Equal("Østen Ærø", conversation.Title);
        Assert.Equal([1, 2, 3], conversation.Photo);
        Assert.Single(store.FindContacts("ærø"));
        Assert.Single(store.FindContacts("2222"));
        Assert.Empty(store.GetConversations("findes ikke"));
    }

    [Fact]
    public void Database_is_encrypted()
    {
        using (var store = Open()) store.SaveDraft("+4522222222", "hemmelig tekst");
        Assert.DoesNotContain("SQLite format 3", Encoding.Latin1.GetString(File.ReadAllBytes(_path)));
        Assert.ThrowsAny<Exception>(() => Open("forkert"));
    }

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            try { File.Delete(file); } catch (IOException) { }
    }
}

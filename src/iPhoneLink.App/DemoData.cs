using iPhoneLink.Data;

namespace iPhoneLink.App;

/// <summary>Invented data for looking at the window without a phone (start with --demo).</summary>
internal static class DemoData
{
    public static MessageStore CreateStore()
    {
        var path = Path.Combine(Path.GetTempPath(), $"iphonelink-demo-{Guid.NewGuid():N}.db");
        var store = new MessageStore(path, "demo");
        store.ReplaceContacts([
            new("Anna Jensen", ["+4522222222"], []), new("Peter Holm", ["+4533333333"], []),
            new("Østerbro Tandklinik", ["+4544444444"], []), new("Mette Krogh", ["+4555555555"], [])]);
        var now = DateTimeOffset.Now;
        void In(string from, string text, int minutesAgo, bool read = true) =>
            store.AddIncoming(from, null, text, now.AddMinutes(-minutesAgo), read, Guid.NewGuid().ToString());

        In("+4544444444", "Husk din tid i morgen kl. 10.15.", 3000);
        In("PostNord", "Din pakke er klar til afhentning.", 1500, read: false);
        In("+4533333333", "Skal vi tage den på torsdag?", 300);
        In("+4522222222", "Hej! Er du på vej?", 30);
        store.SetStatus(store.Queue("+4522222222", "Ja, jeg er der om 10 minutter 👍").Id, MessageStatus.Sent);
        In("+4522222222", "Super. Se lige det her:", -1, read: false);
        In("+4522222222", "Attachment: 1 Image", -2, read: false);
        store.SetStatus(store.Queue("+4533333333", "Torsdag passer fint").Id, MessageStatus.Uncertain);
        store.SaveDraft("+4533333333", "Jeg kan fra klokken");
        store.SetPinned("+4522222222", true);
        return store;
    }
}

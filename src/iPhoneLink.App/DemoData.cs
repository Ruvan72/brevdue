using iPhoneLink.Data;

namespace iPhoneLink.App;

/// <summary>Invented data for looking at the window without a phone (start with --demo).</summary>
internal static class DemoData
{
    public static MessageStore CreateStore()
    {
        var path = Path.Combine(Path.GetTempPath(), $"iphonelink-demo-{Guid.NewGuid():N}.db");
        var store = new MessageStore(path, "demo");
        var home = store.UsePhone("demo-iphone", "Privat", true).Id;
        var work = store.UsePhone("demo-android", "Arbejde", false).Id;
        store.ReplaceContacts(home, [
            new("Anna Jensen", ["+4522222222"], []), new("Peter Holm", ["+4533333333"], []),
            new("Østerbro Tandklinik", ["+4544444444"], []), new("Mette Krogh", ["+4555555555"], [])]);
        store.ReplaceContacts(work, [new("Lars (lager)", ["+4566666666"], [])]);
        foreach (var phone in new[] { home, work }) store.SetMeta($"contacts:{phone}", "demo"); // shown as fetched in the guide
        var now = DateTimeOffset.Now;
        void In(int phone, string from, string text, int minutesAgo, bool read = true) =>
            store.AddIncoming(phone, from, null, text, now.AddMinutes(-minutesAgo), read, Guid.NewGuid().ToString());

        In(home, "+4544444444", "Husk din tid i morgen kl. 10.15.", 3000);
        In(home, "PostNord", "Din pakke er klar til afhentning.", 1500, read: false);
        In(home, "+4533333333", "Skal vi tage den på torsdag?", 300);
        In(home, "+4522222222", "Hej! Er du på vej?", 30);
        store.SetStatus(store.Queue(home, "+4522222222", "Ja, jeg er der om 10 minutter 👍").Id, MessageStatus.Sent);
        In(home, "+4522222222", "Super. Se lige det her:", -1, read: false);
        In(home, "+4522222222", "Attachment: 1 Image", -2, read: false);
        store.SetStatus(store.Queue(home, "+4533333333", "Torsdag passer fint").Id, MessageStatus.Uncertain);
        store.SaveDraft(home, "+4533333333", "Jeg kan fra klokken");
        store.SetPinned(home, "+4522222222", true);
        In(work, "+4566666666", "Varerne er kommet.", 95);
        store.AddSent(work, "+4566666666", null, "Tak, jeg henter dem efter frokost", now.AddMinutes(-90), Guid.NewGuid().ToString());
        In(work, "+4522222222", "Kan du ringe, når du er på kontoret?", 200);
        return store;
    }
}

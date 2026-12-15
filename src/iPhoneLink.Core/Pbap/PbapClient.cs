using System.Text;
using iPhoneLink.Core.Obex;

namespace iPhoneLink.Core.Pbap;

public sealed record Contact(string Name, IReadOnlyList<string> PhoneNumbers, IReadOnlyList<string> Emails, byte[]? Photo = null);

/// <summary>Phone Book Access Profile client.</summary>
public sealed class PbapClient(Stream stream) : IAsyncDisposable
{
    private static readonly Guid Target = new("796135f0-f0c5-11d8-0966-0800200c9a66");
    private readonly ObexClient _obex = new(stream);

    public Task ConnectAsync(CancellationToken ct = default) => _obex.ConnectAsync(Target, ct);

    public async Task<IReadOnlyList<Contact>> GetContactsAsync(CancellationToken ct = default)
    {
        var result = await _obex.GetAsync([
            ObexHeader.Name("telecom/pb.vcf"), ObexHeader.Type("x-bt/phonebook"),
            AppParams.Header(AppParams.U8(0x07, 1), AppParams.U16(0x04, 0xFFFF))], ct); // vCard 3.0, no count limit
        return VCard.Parse(Encoding.UTF8.GetString(result.Body));
    }

    public ValueTask DisposeAsync() => _obex.DisposeAsync();
}

public static class VCard
{
    public static IReadOnlyList<Contact> Parse(string text)
    {
        var contacts = new List<Contact>();
        string name = "", structured = "";
        List<string> phones = [], emails = [];
        byte[]? photo = null;
        // A line break followed by whitespace is a folded line.
        var unfolded = text.ReplaceLineEndings("\n").Replace("\n ", "").Replace("\n\t", "");
        foreach (var line in unfolded.Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var key = line[..colon].Split(';')[0].ToUpperInvariant();
            key = key[(key.LastIndexOf('.') + 1)..]; // "item1.TEL" -> "TEL"
            var value = line[(colon + 1)..].Trim();
            switch (key)
            {
                case "BEGIN": (name, structured, phones, emails, photo) = ("", "", [], [], null); break;
                case "FN": name = Unescape(value); break;
                case "N":
                    var parts = value.Split(';'); // family;given;...
                    structured = Unescape(string.Join(' ',
                        new[] { parts.ElementAtOrDefault(1), parts[0] }.Where(p => !string.IsNullOrEmpty(p))));
                    break;
                case "TEL" when value != "": phones.Add(value); break;
                case "EMAIL" when value != "": emails.Add(Unescape(value)); break;
                case "PHOTO":
                    try { photo = Convert.FromBase64String(value); }
                    catch (FormatException) { } // e.g. a link instead of image data
                    break;
                case "END": contacts.Add(new(name != "" ? name : structured, phones, emails, photo)); break;
            }
        }
        return contacts;
    }

    private static string Unescape(string s) =>
        s.Replace("\\,", ",").Replace("\\;", ";").Replace("\\n", " ").Replace("\\\\", "\\");
}

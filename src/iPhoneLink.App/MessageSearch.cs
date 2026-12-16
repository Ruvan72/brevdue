using System.Globalization;

namespace iPhoneLink.App;

/// <summary>One place in a conversation where the search text occurs.</summary>
public sealed record SearchHit(long MessageId, int Start, int Length);

internal static class MessageSearch
{
    /// <summary>All hits from the oldest message to the newest, compared in the same way as the search in the database.</summary>
    public static List<SearchHit> Find(IEnumerable<MessageItem> messages, string search)
    {
        var hits = new List<SearchHit>();
        if (search == "") return hits;
        var compare = CultureInfo.CurrentCulture.CompareInfo;
        foreach (var message in messages)
        {
            var text = message.Text;
            for (var from = 0; from < text.Length;)
            {
                var found = compare.IndexOf(text.AsSpan(from), search, CompareOptions.IgnoreCase, out var length);
                if (found < 0 || length == 0) break;
                hits.Add(new(message.Id, from + found, length));
                from += found + length;
            }
        }
        return hits;
    }
}

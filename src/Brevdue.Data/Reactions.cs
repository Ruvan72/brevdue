using System.Globalization;
using System.Text.RegularExpressions;

namespace Brevdue.Data;

/// <summary>A reaction to a message, and the message it came as.</summary>
public sealed record Reaction(string Emoji, StoredMessage From);

/// <summary>A message to show, with the reactions it has been given.</summary>
public sealed record ShownMessage(StoredMessage Message, IReadOnlyList<Reaction> Reactions);

/// <summary>
/// An iPhone sends a reaction to someone who does not have iMessage as a message of its own, such as «Føjede et hjerte til “jep”»
/// or «Loved “jep”», sometimes with the name and emoji first, as in «Pernille ❤️ liked “Ja”». It is shown on the message it is about instead, if that message is in the conversation.
/// </summary>
public static partial class Reactions
{
    private static readonly string[] DanishVerbs = ["føjede", "reagerede", "elskede", "kunne", "grinede", "fremhævede", "satte", "stillede", "gav", "syntes", "fjernede"];
    private static readonly string[] EnglishVerbs = ["added", "reacted", "loved", "liked", "disliked", "laughed", "emphasized", "emphasised", "questioned", "gave", "removed"];
    private static readonly string[] RemoveVerbs = ["fjernede", "removed"];
    /// <summary>A name can come before the verb, such as in «Pernille ❤️ liked “Ja”».</summary>
    private const int MaxNameWords = 4;

    /// <summary>The first words that match decide, so a dislike is found before a like.</summary>
    private static readonly (string Emoji, string[] Words)[] Kinds =
    [
        ("👎", ["ikke lide", "synes ikke om", "syntes ikke om", "tommelfinger ned", "dislike", "thumbs down"]),
        ("❤️", ["hjerte", "elskede", "heart", "loved"]),
        ("👍", ["lide", "synes godt om", "syntes godt om", "syntes om", "tommelfinger", "like", "thumbs up"]),
        ("😂", ["grin", "latter", "haha", "ha ha", "laugh"]),
        ("‼️", ["udråbstegn", "fremhæv", "emphasi", "exclamation"]),
        ("❓", ["spørgsmål", "question"]),
    ];

    /// <summary>The reaction a text describes: its emoji (null when one is taken away) and the text it is about. Null if it is not one.</summary>
    public static (string? Emoji, string Quoted)? Parse(string text)
    {
        if (Pattern().Match(text) is not { Success: true } match) return null;
        var (phrase, quoted) = (match.Groups["phrase"].Value, match.Groups["quoted"].Value);
        var words = phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length && i <= MaxNameWords; i++)
        {
            var verb = words[i].ToLower(CultureInfo.InvariantCulture);
            var english = EnglishVerbs.Contains(verb);
            if (!english && !DanishVerbs.Contains(verb)) continue;
            if (i > 0 && !IsName(words[..i], english)) return null;
            if (RemoveVerbs.Contains(verb)) return (null, quoted);
            return (EmojiIn(phrase) ?? KindOf(string.Join(' ', words[i..]))) is { } emoji ? (emoji, quoted) : null;
        }
        return null;
    }

    /// <summary>
    /// The words before the verb name who reacted. With an emoji among them they can only be that. Without one, only a name in
    /// front of an English verb, as a Danish sentence such as «Jeg kunne lide “Ja”» could be an ordinary message.
    /// </summary>
    private static bool IsName(string[] words, bool english) =>
        words.Any(w => EmojiIn(w) is not null) || (english && words.All(w => char.IsUpper(w[0])));

    /// <summary>
    /// Leaves out the messages that are reactions, and puts them on the messages they are about. Each person has one reaction
    /// to a message at a time, so a newer one takes the place of the one before. Oldest first, as the messages are given.
    /// </summary>
    public static List<ShownMessage> Fold(IReadOnlyList<StoredMessage> messages) => Fold(messages, null);

    /// <summary>The messages that are reactions to a message, also those a newer one has taken the place of.</summary>
    public static List<StoredMessage> To(IReadOnlyList<StoredMessage> messages, long id)
    {
        var reactions = new List<StoredMessage>();
        Fold(messages, (target, reaction) =>
        {
            if (target.Id == id) reactions.Add(reaction);
        });
        return reactions;
    }

    private static List<ShownMessage> Fold(IReadOnlyList<StoredMessage> messages, Action<StoredMessage, StoredMessage>? folded)
    {
        var shown = new List<StoredMessage>();
        var given = new Dictionary<long, List<Reaction>>();
        foreach (var message in messages)
        {
            // One the user sent that may not have gone out stays a message, so it can be sent again.
            if (message.Status is MessageStatus.Failed or MessageStatus.Uncertain
                || Parse(message.Text) is not { } reaction || FindTarget(shown, reaction.Quoted) is not { } target)
            {
                shown.Add(message);
                continue;
            }
            folded?.Invoke(target, message);
            if (!given.TryGetValue(target.Id, out var list)) given[target.Id] = list = [];
            list.RemoveAll(r => ReactorOf(r.From) == ReactorOf(message));
            if (reaction.Emoji is { } emoji) list.Add(new(emoji, message));
        }
        return [.. shown.Select(m => new ShownMessage(m, given.TryGetValue(m.Id, out var list) ? list : []))];
    }

    /// <summary>The text a reaction quotes. A long one is cut short, which <see cref="Fold"/> also understands.</summary>
    public static string Quote(string text)
    {
        text = Plain(text);
        if (text.Length <= MaxQuote) return text;
        var cut = text[..MaxQuote];
        if (char.IsHighSurrogate(cut[^1])) cut = cut[..^1];
        return cut.TrimEnd() + "…";
    }

    private const int MaxQuote = 200;

    private static string ReactorOf(StoredMessage message) => message.IsOutgoing ? "" : message.Sender ?? message.Address;

    /// <summary>The newest earlier message with the text. A long text can be cut short with an ellipsis.</summary>
    private static StoredMessage? FindTarget(List<StoredMessage> earlier, string quoted)
    {
        var wanted = Plain(quoted);
        if (wanted == "") return null;
        var start = wanted.EndsWith('…') ? wanted[..^1] : wanted.EndsWith("...", StringComparison.Ordinal) ? wanted[..^3] : null;
        for (var i = earlier.Count - 1; i >= 0; i--)
        {
            var text = Plain(earlier[i].Text);
            if (text == wanted || (start is { Length: > 0 } && text.StartsWith(start.TrimEnd(), StringComparison.Ordinal))) return earlier[i];
        }
        return null;
    }

    private static string Plain(string text) => text.ReplaceLineEndings("\n").Trim();

    /// <summary>The first emoji in a text, such as in «Reagerede med 😮 på».</summary>
    private static string? EmojiIn(string phrase)
    {
        var parts = StringInfo.GetTextElementEnumerator(phrase);
        while (parts.MoveNext())
        {
            var part = (string)parts.Current;
            if (char.IsSurrogate(part[0]) || CharUnicodeInfo.GetUnicodeCategory(part, 0) == UnicodeCategory.OtherSymbol) return part;
        }
        return null;
    }

    private static string? KindOf(string phrase)
    {
        var lower = phrase.ToLower(CultureInfo.InvariantCulture);
        return Kinds.FirstOrDefault(k => k.Words.Any(w => lower.Contains(w, StringComparison.Ordinal))).Emoji;
    }

    // A short phrase, then the text in quotes. Phones use different quotation marks.
    [GeneratedRegex(@"^(?<phrase>\w[^“”„""«»]{0,60}?)\s+[“”„""«»‘’'](?<quoted>.+)[“”„""«»‘’']\s*$", RegexOptions.Singleline)]
    private static partial Regex Pattern();
}

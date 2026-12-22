using Brevdue.Data;
using Microsoft.UI.Xaml.Controls;

namespace Brevdue.App;

/// <summary>A contact to choose while typing a name or number.</summary>
public sealed record ContactSuggestion(string Name, string Number)
{
    public string Initials => ConversationItem.InitialsOf(Name);

    public string RemoveText => Strings.Format("MainWindow.RemoveRecipient", Name);

    public static List<ContactSuggestion> Find(MessageStore store, int phone, string text) =>
        text.Trim().Length == 0 ? [] : [.. store.FindContacts(text, phone).Select(c => new ContactSuggestion(c.Name, c.Number))];

    /// <summary>The contact or number the user means, or null if it is not certain.</summary>
    public static ContactSuggestion? Choose(MessageStore store, int phone, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var text = args.QueryText.Trim();
        if (args.ChosenSuggestion is ContactSuggestion chosen) return chosen;
        if (text.Count(char.IsAsciiDigit) >= 3 && !text.Any(char.IsLetter) || text.Contains('@')) return new(text, text);
        // A name is only accepted when it is unambiguous; otherwise the user picks from the list.
        return Find(store, phone, text) is [var only] ? only : null;
    }
}

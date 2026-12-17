using System.Globalization;
using System.Text.RegularExpressions;

namespace iPhoneLink.Data;

/// <summary>
/// The address of a group is the addresses of its members, so it can be stored and looked up like that of a person.
/// If the phone does not tell exactly who they are, the address is instead a question mark and what is known.
/// </summary>
public static class GroupAddress
{
    public static string Of(IEnumerable<string> members) => string.Join(';', members);

    public static bool IsUnknown(string address) => address.StartsWith('?');

    public static bool IsGroup(string address) => IsUnknown(address) || MembersOf(address).Count > 0;

    /// <summary>Empty if it is not a group, or if the members are unknown.</summary>
    public static IReadOnlyList<string> MembersOf(string address)
    {
        if (IsUnknown(address) || !address.Contains(';')) return [];
        var parts = address.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 1 && parts.All(PhoneAddress.CanReply) ? parts : [];
    }

    private const string Count = "?#", Name = "?=";

    internal static string UnknownOf(GroupHint hint, string sender) =>
        hint.Name is not null ? Name + hint.Name
        : hint.Others > 0 ? $"{Count}{1 + hint.People.Count + hint.Others}" // the names differ with the sender, but the number does not
        : "?" + Of(hint.People.Append(sender).Order(StringComparer.Ordinal));

    /// <summary>How many the group has apart from the user, if that is known.</summary>
    public static int? SizeOf(string address) =>
        !IsUnknown(address) ? MembersOf(address).Count
        : address.StartsWith(Name) ? null
        : address.StartsWith(Count) ? int.Parse(address[Count.Length..], CultureInfo.InvariantCulture)
        : address.Split(';').Length;

    /// <summary>The name the group was given on the phone, if it has one.</summary>
    internal static string? NameOf(string unknown) => unknown.StartsWith(Name) ? unknown[Name.Length..] : null;

    /// <summary>The names the phone showed, if it showed all of them.</summary>
    public static IReadOnlyList<string> NamesOf(string unknown) =>
        !IsUnknown(unknown) || unknown.StartsWith(Name) || unknown.StartsWith(Count) ? [] : unknown[1..].Split(';');

    /// <summary>The title of a group the phone only gave the size of, given how many people it has with the user. Set by the app in the user's language.</summary>
    public static Func<int, string> TitleOfSize { get; set; } = people => $"Group of {people} people";

    internal static string TitleOf(string unknown) =>
        NameOf(unknown) ?? (unknown.StartsWith(Count) ? TitleOfSize(SizeOf(unknown)!.Value + 1) : string.Join(", ", NamesOf(unknown)));
}

/// <summary>What an iPhone writes under the sender's name when a message belongs to a group, such as "Til dig og Anna Jensen" or the group's own name.</summary>
/// <param name="People">Members apart from the sender.</param>
/// <param name="Others">How many more there are, without their names.</param>
internal sealed partial record GroupHint(string? Name, IReadOnlyList<string> People, int Others)
{
    public static GroupHint Parse(string text, Func<string, bool> isContact)
    {
        text = Clean(text);
        if (ToYou().Match(text) is not { Success: true } match) return new(text.Replace(';', ','), [], 0);
        var rest = match.Groups[1].Value;
        if (isContact(rest)) return new(null, [rest], 0); // someone can be called "Mor og Far"
        var (people, others) = (new List<string>(), 0);
        foreach (var part in Separator().Split(rest).Where(p => p != ""))
            if (More().Match(part) is { Success: true } more) others += int.Parse(more.Groups[1].Value, CultureInfo.InvariantCulture);
            else people.Add(part);
        return new(null, people, others);
    }

    /// <summary>Names can be surrounded by invisible characters that control the direction of the text.</summary>
    public static string Clean(string text) => Invisible().Replace(text, "").Replace('\u00A0', ' ').Trim();

    [GeneratedRegex(@"^(?:Til dig|To you)(?:,| og| and| &)\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ToYou();

    [GeneratedRegex(@",\s+(?:og |and |& )?|\s+(?:og|and|&)\s+")]
    private static partial Regex Separator();

    [GeneratedRegex(@"^(\d{1,3}) (?:andre|anden|others|other|more)$", RegexOptions.IgnoreCase)]
    private static partial Regex More();

    [GeneratedRegex(@"\p{Cf}")]
    private static partial Regex Invisible();
}

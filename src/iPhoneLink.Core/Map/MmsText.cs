using System.Text.RegularExpressions;

namespace iPhoneLink.Core.Map;

/// <summary>Finds the text in an MMS. Android also uses this format for RCS chats, because it stores them as MMS.</summary>
public static partial class MmsText
{
    /// <summary>The same text an iPhone sends instead of a picture or file.</summary>
    public const string Attachment = AttachmentStart + "1 Image", AttachmentStart = "Attachment: ";

    public static string Parse(string mime)
    {
        var lines = mime.ReplaceLineEndings("\n").Split('\n');
        // The boundary is named in the header. Without one, the first line that looks like a boundary is used.
        var boundary = Boundary().Match(mime) is { Success: true } match ? "--" + match.Groups[1].Value
            : lines.FirstOrDefault(l => l.Length > 2 && l.StartsWith("--") && lines.Contains(l + "--"));
        if (boundary is null || !lines.Contains(boundary)) return ParsePlain(lines);

        var texts = new List<string>();
        var start = Array.IndexOf(lines, boundary);
        while (start >= 0 && start < lines.Length && lines[start] == boundary)
        {
            var end = Array.FindIndex(lines, start + 1, l => l == boundary || l == boundary + "--");
            if (end < 0) end = lines.Length;
            AddPart(lines[(start + 1)..end], texts);
            start = end;
        }
        return string.Join("\n", texts);
    }

    /// <summary>When asked to leave attachments out, Android sends a mail header, an empty line and the text, with file names in angle brackets.</summary>
    private static string ParsePlain(string[] lines)
    {
        var header = HeaderOf(lines);
        if (header.Length == 0) return string.Join("\n", lines).Trim(); // only text after all
        return string.Join("\n", lines.Skip(header.Length + 1).Select(l => FileName().IsMatch(l) ? Attachment : l)).Trim();
    }

    /// <summary>The lines before the first empty one, or nothing if they are not a mail header.</summary>
    private static string[] HeaderOf(string[] lines)
    {
        var end = Array.IndexOf(lines, "");
        return end > 0 && lines[..end].Any(l => l.StartsWith("From:", StringComparison.OrdinalIgnoreCase)) && lines[..end].All(l => HeaderLine().IsMatch(l)) ? lines[..end] : [];
    }

    /// <summary>The addresses in the header: who sent it, who received it, and the other members of a group.</summary>
    public static IReadOnlyList<string> PeopleOf(string mime)
    {
        var header = string.Join("\n", HeaderOf(mime.ReplaceLineEndings("\n").Split('\n')));
        return [.. AddressLine().Matches(Folding().Replace(header, " ")).SelectMany(line => Address().Matches(line.Groups[1].Value))
            .Select(a => (a.Groups[1].Success ? a.Groups[1] : a.Groups[0]).Value.Trim()).Where(a => a != "").Distinct()];
    }

    private static void AddPart(string[] part, List<string> texts)
    {
        var headerEnd = Array.IndexOf(part, "");
        if (headerEnd < 0) headerEnd = part.Length; // the content was left out
        var type = part[..headerEnd].FirstOrDefault(l => l.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase))?["Content-Type:".Length..].Trim() ?? "text/plain";
        if (type.StartsWith("application/smil", StringComparison.OrdinalIgnoreCase)) return; // only the layout of the message
        if (!type.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase)) { texts.Add(Attachment); return; }
        var text = string.Join("\n", part.Skip(headerEnd + 1)).Trim('\n');
        if (text != "") texts.Add(text);
    }

    [GeneratedRegex("""^Content-Type:.*\bboundary="?([^";\r\n]+)""", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex Boundary();

    /// <summary>"Name: value", or the rest of a long value on a line of its own.</summary>
    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9-]*:|[ \t])")]
    private static partial Regex HeaderLine();

    [GeneratedRegex(@"\n[ \t]+")]
    private static partial Regex Folding();

    [GeneratedRegex("^(?:From|To|Cc):(.*)$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex AddressLine();

    /// <summary>An address alone, or a name followed by the address in angle brackets.</summary>
    [GeneratedRegex("""(?:"[^"]*"|[^"<>,;])*<([^<>]*)>|[^<>,;]+""")]
    private static partial Regex Address();

    [GeneratedRegex("^<[^<>]+>$")]
    private static partial Regex FileName();
}

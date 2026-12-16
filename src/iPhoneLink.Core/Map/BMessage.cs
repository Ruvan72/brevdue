using System.Text;

namespace iPhoneLink.Core.Map;

/// <summary>The message envelope MAP uses for both reading and sending.</summary>
public sealed record BMessage(string Type, bool IsRead, string Folder, string? SenderName, string? SenderAddress, string Text)
{
    public static byte[] CreateOutgoing(string recipient, string text)
    {
        if (string.IsNullOrWhiteSpace(recipient) || recipient.Any(char.IsControl))
            throw new ArgumentException("Invalid recipient.", nameof(recipient));
        if (string.IsNullOrEmpty(text)) throw new ArgumentException("The message is empty.", nameof(text));

        // A text line that looks like the end marker is escaped with a slash.
        var lines = text.ReplaceLineEndings("\n").Split('\n').Select(l => l.StartsWith("END:MSG") ? "/" + l : l);
        var content = $"BEGIN:MSG\r\n{string.Join("\r\n", lines)}\r\nEND:MSG\r\n";
        return Encoding.UTF8.GetBytes(
            "BEGIN:BMSG\r\nVERSION:1.0\r\nSTATUS:UNREAD\r\nTYPE:SMS_GSM\r\nFOLDER:telecom/msg/outbox\r\n" +
            "BEGIN:VCARD\r\nVERSION:2.1\r\nN:\r\nTEL:\r\nEND:VCARD\r\n" +
            $"BEGIN:BENV\r\nBEGIN:VCARD\r\nVERSION:2.1\r\nN:\r\nTEL:{recipient.Trim()}\r\nEND:VCARD\r\n" +
            $"BEGIN:BBODY\r\nCHARSET:UTF-8\r\nLENGTH:{Encoding.UTF8.GetByteCount(content)}\r\n" +
            content + "END:BBODY\r\nEND:BENV\r\nEND:BMSG\r\n");
    }

    public static BMessage Parse(byte[] data)
    {
        string type = "", status = "", folder = "";
        string? name = null, address = null;
        var text = new List<string>();
        bool inMessage = false, inEnvelope = false;
        foreach (var line in Encoding.UTF8.GetString(data).ReplaceLineEndings("\n").Split('\n'))
        {
            if (inMessage)
            {
                if (line == "END:MSG") inMessage = false;
                else text.Add(line.StartsWith("/END:MSG") ? line[1..] : line);
                continue;
            }
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var key = line[..colon].Split(';')[0].ToUpperInvariant();
            var value = line[(colon + 1)..].Trim();
            switch (key)
            {
                case "BEGIN" when value == "MSG": inMessage = true; break;
                case "BEGIN" when value == "BENV": inEnvelope = true; break;
                case "TYPE" when type == "": type = value; break;
                case "STATUS": status = value; break;
                case "FOLDER": folder = value; break;
                // Cards before the envelope describe the sender; those inside it describe recipients.
                case "FN" when !inEnvelope && value != "": name = value; break;
                case "N" when !inEnvelope && value != "": name ??= value; break;
                case "TEL" or "EMAIL" when !inEnvelope && value != "": address ??= value; break;
            }
        }
        var content = string.Join("\n", text);
        return new(type, status.Equals("READ", StringComparison.OrdinalIgnoreCase), folder, name, address, type == "MMS" ? MmsText.Parse(content) : content);
    }
}

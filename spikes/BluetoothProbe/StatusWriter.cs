using System.Text;

/// <summary>Adds time and colour to each console line and copies it to a log file.</summary>
internal sealed class StatusWriter(TextWriter console, string logPath) : TextWriter
{
    private readonly StreamWriter _log = new(new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
    private readonly Lock _lock = new();

    public override Encoding Encoding => Encoding.UTF8;

    public override void WriteLine(string? value)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {value}";
        lock (_lock)
        {
            Console.ForegroundColor = value switch
            {
                not null when value.Contains("FEJL") => ConsoleColor.Red,
                not null when value.StartsWith("BESKED") => ConsoleColor.Green,
                not null when value.StartsWith("NOTIFIKATION") => ConsoleColor.Cyan,
                not null when value.StartsWith("OBS") => ConsoleColor.Yellow,
                _ => ConsoleColor.Gray
            };
            console.WriteLine(line);
            Console.ResetColor();
            _log.WriteLine(line);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _log.Dispose();
        base.Dispose(disposing);
    }
}

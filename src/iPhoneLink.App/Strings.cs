using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml.Markup;

namespace iPhoneLink.App;

/// <summary>
/// The text the user sees, in their own language. Each language is a file in the Languages folder, named by its code,
/// such as "da.json", and built into the app. A new file is all it takes to add a language: see Languages/README.md.
/// A text that a language does not have yet is shown in English.
/// </summary>
internal static class Strings
{
    private const string Fallback = "en", Prefix = "Languages.", Suffix = ".json";
    private static Dictionary<string, string> _text = [], _fallback = [];

    /// <summary>The code of the language in use, such as "da".</summary>
    public static string Language { get; private set; } = Fallback;

    /// <summary>For dates and numbers in the same language as the text.</summary>
    public static CultureInfo Culture { get; private set; } = CultureInfo.GetCultureInfo(Fallback);

    /// <summary>The languages that are built in, each with its name in its own language, sorted by name.</summary>
    public static IReadOnlyList<(string Code, string Name)> Available { get; } =
        [.. typeof(Strings).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(Suffix, StringComparison.Ordinal))
            .Select(n => n[Prefix.Length..^Suffix.Length])
            .Select(code => (code, Read(code).GetValueOrDefault("Language.Name") ?? code))
            .OrderBy(l => l.Item2, StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>
    /// The language given with --language, then the one the user chose in the app, or else the one Windows uses, if the app has it.
    /// The app was only in Danish before, so a user from then keeps Danish until they choose another language.
    /// </summary>
    /// <param name="given">For trying a language without choosing it, for example while translating.</param>
    public static void Load(string folder, string? given = null)
    {
        var chosen = given;
        try { chosen ??= File.ReadAllText(Path.Combine(folder, "language.txt")).Trim(); }
        catch (FileNotFoundException) { if (File.Exists(Path.Combine(folder, "messages.db"))) chosen = "da"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // read the next time
        var windows = CultureInfo.CurrentUICulture;
        Language = new[] { chosen, windows.Name, windows.TwoLetterISOLanguageName }
            .Select(code => Available.FirstOrDefault(l => string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase)).Code)
            .FirstOrDefault(code => code is not null) ?? Fallback;
        _fallback = Read(Fallback);
        _text = Language == Fallback ? _fallback : Read(Language);
        try { Culture = CultureInfo.GetCultureInfo(Language); }
        catch (CultureNotFoundException) { Culture = CultureInfo.InvariantCulture; }
    }

    /// <summary>Used from the next start.</summary>
    public static void Choose(string folder, string code)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "language.txt"), code);
    }

    public static string Get(string key) => _text.GetValueOrDefault(key) ?? _fallback.GetValueOrDefault(key) ?? key;

    /// <summary>A text with places for values: {0}, {1} and so on.</summary>
    public static string Format(string key, params object?[] values) => string.Format(Culture, Get(key), values);

    /// <summary>Comments and a comma after the last text are allowed, so translators can leave notes.</summary>
    private static Dictionary<string, string> Read(string code)
    {
        using var stream = typeof(Strings).Assembly.GetManifestResourceStream(Prefix + code + Suffix);
        if (stream is null) return [];
        using var json = JsonDocument.Parse(stream, new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return json.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!);
    }
}

/// <summary>A text in the user's language, in XAML: <c>Text="{local:Translate Key=MainWindow.Send}"</c>.</summary>
[MarkupExtensionReturnType(ReturnType = typeof(string))]
public sealed partial class Translate : MarkupExtension
{
    public string Key { get; set; } = "";

    protected override object ProvideValue() => Strings.Get(Key);
}

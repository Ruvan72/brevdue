using System.Reflection;

namespace iPhoneLink.App;

/// <summary>Version and authors, as set in Directory.Build.props.</summary>
internal static class AppInfo
{
    private static readonly Assembly App = typeof(AppInfo).Assembly;

    /// <summary>For example "0.1.0 (9475800)", where the last part is the commit it was built from.</summary>
    public static string Version { get; } = Format(App.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "");

    // The build uses the authors as the company name, separated by commas.
    private static readonly string[] AuthorNames = (App.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company ?? "").Split(", ");

    /// <summary>Such as "A, B and C", with the last two joined as in the user's language.</summary>
    public static string Authors => AuthorNames is [.. var first, var last] && first.Length > 0
        ? Strings.Format("AppInfo.AuthorList", string.Join(", ", first), last)
        : string.Join(", ", AuthorNames);

    private static string Format(string version) =>
        version.Split('+') is [var number, { Length: >= 7 } commit] ? $"{number} ({commit[..7]})" : version;
}

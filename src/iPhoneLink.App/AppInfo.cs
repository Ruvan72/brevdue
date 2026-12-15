using System.Reflection;

namespace iPhoneLink.App;

/// <summary>Version and authors, as set in Directory.Build.props.</summary>
internal static class AppInfo
{
    private static readonly Assembly App = typeof(AppInfo).Assembly;

    /// <summary>For example "0.1.0 (9475800)", where the last part is the commit it was built from.</summary>
    public static string Version { get; } = Format(App.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "");

    // The build uses the authors as the company name.
    public static string Authors { get; } = (App.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company ?? "").Replace(", ", " og ");

    private static string Format(string version) =>
        version.Split('+') is [var number, { Length: >= 7 } commit] ? $"{number} ({commit[..7]})" : version;
}

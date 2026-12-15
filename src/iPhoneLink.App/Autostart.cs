using Microsoft.Win32;

namespace iPhoneLink.App;

/// <summary>Starts the app in the tray when the user signs in to Windows. The installer writes the same value.</summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    // Windows keeps track here of what the user has switched off in Task Manager or Settings.
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "iPhoneLink";

    private static string Command => $"\"{Environment.ProcessPath}\" {App.BackgroundArgument}";

    public static event Action? Changed;

    public static bool IsEnabled
    {
        get
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            if (!string.Equals(run?.GetValue(ValueName) as string, Command, StringComparison.OrdinalIgnoreCase)) return false;
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
            return approved?.GetValue(ValueName) is not byte[] { Length: > 0 } state || state[0] % 2 == 0; // odd means switched off
        }
        set
        {
            using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
                if (value) run.SetValue(ValueName, Command);
                else run.DeleteValue(ValueName, throwOnMissingValue: false);
            using (var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true))
                approved?.DeleteValue(ValueName, throwOnMissingValue: false);
            Changed?.Invoke();
        }
    }
}

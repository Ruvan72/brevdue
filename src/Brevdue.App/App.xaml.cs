using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Brevdue.Data;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppNotifications;

namespace Brevdue.App;

public partial class App : Application
{
    private static readonly string NewFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Brevdue");
    /// <summary>The app was called iPhoneLink before, and kept its data in a folder with that name until it was moved.</summary>
    private static readonly string OldFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iPhoneLink");
    private static string Folder = Directory.Exists(NewFolder) || !Directory.Exists(OldFolder) ? NewFolder : OldFolder;

    private const string ShowSignal = @"Local\Brevdue.Show", QuitSignal = @"Local\Brevdue.Quit";
    public const string BackgroundArgument = "--background";
    private const string DemoArgument = "--demo", RestartArgument = "--restart";

    private EventWaitHandle? _showSignal, _quitSignal;
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => LogError(e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var arguments = Environment.GetCommandLineArgs();
        Strings.Load(Folder, arguments.SkipWhile(a => a != "--language").Skip(1).FirstOrDefault());
        GroupAddress.TitleOfSize = people => Strings.Format("GroupAddress.TitleOfSize", people);
        if (arguments.Contains("--uninstall"))
            Environment.Exit(Uninstall(deleteData: arguments.Contains("--delete-data")) ? 0 : 1);
        WaitForRestart(arguments);
        var demo = arguments.Contains(DemoArgument);
        var background = arguments.Contains(BackgroundArgument); // started with Windows: stay in the tray
        if (!demo)
        {
            // A second start just brings the running window to the front.
            _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignal, out var first);
            if (!first)
            {
                if (!background) _showSignal.Set();
                Environment.Exit(0);
            }
            _quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, QuitSignal);
            CloseOldName();
            MoveOldFolder();
        }
        try
        {
            Directory.CreateDirectory(Folder);
            var updater = new Updater(Folder);
            if (background && updater.InstallAtSignIn()) Environment.Exit(0);
            var store = demo ? DemoData.CreateStore() : MessageStore.Open(Path.Combine(Folder, "messages.db"), LoadKey());
            var links = new PhoneLinks(store, demo);
            _window = new MainWindow(store, links, updater, demo);
            _window.QuitRequested += update =>
            {
                links.Dispose();
                updater.Dispose();
                if (update is UpdateAtExit.Yes or UpdateAtExit.AndRestart) updater.Install(update is UpdateAtExit.AndRestart ? "" : null);
                if (update is UpdateAtExit.Restart)
                    Process.Start(Environment.ProcessPath!, demo ? [DemoArgument, RestartArgument, $"{Environment.ProcessId}"] : [RestartArgument, $"{Environment.ProcessId}"])?.Dispose();
                Environment.Exit(0);
            };
            links.Start();
            if (!background) _window.ShowWindow();
            if (demo) return;
            updater.Start();
            ThreadPool.RegisterWaitForSingleObject(_showSignal!, (_, _) => _window.DispatcherQueue.TryEnqueue(_window.ShowWindow), null, -1, false);
            ThreadPool.RegisterWaitForSingleObject(_quitSignal!, (_, _) => _window.DispatcherQueue.TryEnqueue(() => _window.Quit(UpdateAtExit.No)), null, -1, true);
        }
        catch (Exception e)
        {
            LogError(e);
            var refused = e is UnauthorizedAccessException or IOException or Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 or 8 or 14 };
            MessageBox(0, refused ? Strings.Format("App.CannotWrite", Folder, e.Message) : Strings.Format("App.CannotStart", e.Message), "Brevdue", 0x10);
            Environment.Exit(1);
        }
    }

    /// <summary>A version from before the new name may still run, for example if the setup program was started by hand. It uses the same data.</summary>
    private static void CloseOldName()
    {
        if (!EventWaitHandle.TryOpenExisting(@"Local\iPhoneLink.Quit", out var quit)) return;
        using (quit) quit.Set();
        foreach (var process in Process.GetProcessesByName("iPhoneLink"))
            using (process)
                try { process.WaitForExit(5000); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { } // closed already, or another user's
    }

    /// <summary>
    /// Moves the data to the folder with the app's new name. Only the running copy does it, never in demo mode.
    /// While a file in it is in use, the old folder is used, and the move is tried again at the next start.
    /// </summary>
    private static void MoveOldFolder()
    {
        if (Folder != OldFolder) return;
        try
        {
            Directory.Move(OldFolder, NewFolder);
            Folder = NewFolder;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A restarted copy waits until the one before it has closed, or it would only bring that one to the front.</summary>
    private static void WaitForRestart(string[] arguments)
    {
        var at = Array.IndexOf(arguments, RestartArgument);
        if (at < 0 || at + 1 >= arguments.Length || !int.TryParse(arguments[at + 1], out var id)) return;
        try
        {
            using var before = Process.GetProcessById(id);
            before.WaitForExit(TimeSpan.FromSeconds(10));
        }
        catch (ArgumentException) { } // closed already
    }

    /// <summary>The language is read when the app starts, before anything is shown.</summary>
    public static void ChooseLanguage(string code) => Strings.Choose(Folder, code);

    /// <summary>Called by the uninstaller before it removes the program. Returns false if some of the user's data is still there.</summary>
    private static bool Uninstall(bool deleteData)
    {
        CloseRunningApps(alsoOtherCopies: deleteData);
        try { AppNotificationManager.Default.UnregisterAll(); }
        catch (Exception) { } // never registered, or notifications are not available
        return !deleteData || DeleteData();
    }

    /// <summary>Asks the running app to save and close, and ends it if it does not. Copies in other folders use the same data.</summary>
    private static void CloseRunningApps(bool alsoOtherCopies)
    {
        if (EventWaitHandle.TryOpenExisting(QuitSignal, out var quit))
            using (quit) quit.Set();
        using var self = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName(self.ProcessName))
            using (process)
                try
                {
                    if (process.Id == self.Id) continue;
                    if (!alsoOtherCopies && !string.Equals(process.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) continue;
                    if (process.WaitForExit(5000)) continue;
                    process.Kill(); // drafts are saved at every keystroke
                    process.WaitForExit(5000);
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { } // already closed, or another user's
    }

    /// <summary>The database goes first: if it is locked, the key must stay, or the app could never open it again.</summary>
    private static bool DeleteData()
    {
        try
        {
            foreach (var folder in new[] { NewFolder, OldFolder }.Where(Directory.Exists))
            {
                foreach (var file in new[] { "messages.db", "messages.db-wal", "messages.db-shm", "messages.db.old", "messages.db.copy" }) File.Delete(Path.Combine(folder, file));
                Directory.Delete(folder, recursive: true);
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// The database key is random and can only be unlocked by this Windows user.
    /// A new one is only made for a new database: one made for an existing database could never open it.
    /// </summary>
    private static string LoadKey()
    {
        var path = Path.Combine(Folder, "key.bin");
        if (File.Exists(path))
            return Convert.ToHexString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
        if (File.Exists(Path.Combine(Folder, "messages.db")))
            throw new InvalidOperationException(Strings.Format("App.KeyMissing", Folder)); // shown to the user
        var key = RandomNumberGenerator.GetBytes(32);
        // Written in full before it gets its name, so a crash cannot leave half a key.
        File.WriteAllBytes(path + ".new", ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser));
        File.Move(path + ".new", path, overwrite: true);
        return Convert.ToHexString(key);
    }

    internal static void LogError(Exception e)
    {
        // Type and location only: exception texts could contain message content.
        try { File.AppendAllText(Path.Combine(Folder, "errors.log"), $"{DateTime.Now:s} {e.GetType().FullName} 0x{e.HResult:X8}{(e is Microsoft.Data.Sqlite.SqliteException s ? $" SQLite {s.SqliteExtendedErrorCode}" : "")}\n{e.StackTrace}\n\n"); }
        catch (Exception) { } // the log must never be the reason the app closes, for example when the antivirus program blocks the file
    }

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint owner, string text, string caption, uint type);
}

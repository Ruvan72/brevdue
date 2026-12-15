using System.Runtime.InteropServices;
using System.Security.Cryptography;
using iPhoneLink.Bluetooth;
using iPhoneLink.Data;
using Microsoft.UI.Xaml;

namespace iPhoneLink.App;

public partial class App : Application
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iPhoneLink");

    private const string ShowSignal = @"Local\iPhoneLink.Show", QuitSignal = @"Local\iPhoneLink.Quit";
    public const string BackgroundArgument = "--background";

    private readonly CancellationTokenSource _stop = new();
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
        if (arguments.Contains("--quit"))
        {
            QuitRunningApp();
            Environment.Exit(0);
        }
        var demo = arguments.Contains("--demo");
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
        }
        try
        {
            Directory.CreateDirectory(Folder);
            var store = demo ? DemoData.CreateStore() : new MessageStore(Path.Combine(Folder, "messages.db"), LoadKey());
            var gateway = new BluetoothGateway { ChosenPhone = store.GetMeta("phone") };
            var sync = new SyncService(gateway, store);
            _window = new MainWindow(store, sync, gateway, demo);
            _window.QuitRequested += () =>
            {
                _stop.Cancel();
                gateway.Dispose();
                Environment.Exit(0);
            };
            if (!background) _window.Activate();
            if (demo) return;
            _ = Task.Run(() => sync.RunAsync(_stop.Token));
            ThreadPool.RegisterWaitForSingleObject(_showSignal!, (_, _) => _window.DispatcherQueue.TryEnqueue(_window.ShowWindow), null, -1, false);
            ThreadPool.RegisterWaitForSingleObject(_quitSignal!, (_, _) => _window.DispatcherQueue.TryEnqueue(_window.Quit), null, -1, true);
        }
        catch (Exception e)
        {
            LogError(e);
            MessageBox(0, $"iPhoneLink kunne ikke starte.\n\n{e.Message}", "iPhoneLink", 0x10);
            Environment.Exit(1);
        }
    }

    /// <summary>Used by the uninstaller. Gives the running app a moment to save and close.</summary>
    private static void QuitRunningApp()
    {
        if (!EventWaitHandle.TryOpenExisting(QuitSignal, out var quit)) return;
        using (quit) quit.Set();
        for (var i = 0; i < 50 && EventWaitHandle.TryOpenExisting(ShowSignal, out var running); i++)
        {
            running.Dispose();
            Thread.Sleep(100);
        }
    }

    /// <summary>The database key is random and can only be unlocked by this Windows user.</summary>
    private static string LoadKey()
    {
        var path = Path.Combine(Folder, "key.bin");
        if (File.Exists(path))
            return Convert.ToHexString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
        var key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(path, ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser));
        return Convert.ToHexString(key);
    }

    private static void LogError(Exception e)
    {
        // Type and location only: exception texts could contain message content.
        try { File.AppendAllText(Path.Combine(Folder, "errors.log"), $"{DateTime.Now:s} {e.GetType().FullName} 0x{e.HResult:X8}\n{e.StackTrace}\n\n"); }
        catch (IOException) { }
    }

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint owner, string text, string caption, uint type);
}

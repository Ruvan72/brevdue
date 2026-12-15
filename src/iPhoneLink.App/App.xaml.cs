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

    private readonly CancellationTokenSource _stop = new();
    private EventWaitHandle? _showSignal;
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => LogError(e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var demo = Environment.GetCommandLineArgs().Contains("--demo");
        if (!demo)
        {
            // A second start just brings the running window to the front.
            _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\iPhoneLink.Show", out var first);
            if (!first)
            {
                _showSignal.Set();
                Environment.Exit(0);
            }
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
            _window.Activate();
            if (demo) return;
            _ = Task.Run(() => sync.RunAsync(_stop.Token));
            ThreadPool.RegisterWaitForSingleObject(_showSignal!, (_, _) => _window.DispatcherQueue.TryEnqueue(_window.ShowWindow), null, -1, false);
        }
        catch (Exception e)
        {
            LogError(e);
            MessageBox(0, $"iPhoneLink kunne ikke starte.\n\n{e.Message}", "iPhoneLink", 0x10);
            Environment.Exit(1);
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

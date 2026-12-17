using System.Diagnostics;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.Networking.Connectivity;

namespace Brevdue.App;

/// <summary>Says which version is the newest. Made and signed by installer/release.ps1.</summary>
internal sealed record UpdateInfo(string Version, string Sha256, string Signature)
{
    public bool IsGenuine()
    {
        if (Updater.PublicKey is null) return false;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(Updater.PublicKey), out _);
            // The app's old name stays in what is signed, so copies from before the new name accept the same versions.
            return key.VerifyData(Encoding.UTF8.GetBytes($"iPhoneLink {Version} {Sha256}"), Convert.FromBase64String(Signature), HashAlgorithmName.SHA256);
        }
        catch (Exception e) when (e is FormatException or CryptographicException) { return false; }
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(UpdateInfo))]
internal sealed partial class UpdateJson : JsonSerializerContext;

internal enum UpdateResult { Newest, Ready, NoContact, NotInstalled }

/// <summary>
/// Fetches new versions in the background. Nothing is installed until the app closes or the user asks for it.
/// Only a version built by installer/release.ps1 knows where to look and which key to trust, so a copy built by someone else never replaces itself.
/// </summary>
internal sealed class Updater(string folder) : IDisposable
{
    /// <summary>The GitHub repository the versions are published in, such as "owner/name".</summary>
    private static readonly string? Repository = Setting("UpdateRepository");
    /// <summary>Only the key that belongs to this one can sign, so a page or connection in the wrong hands cannot make the app install something else.</summary>
    internal static readonly string? PublicKey = Setting("UpdateKey");
    private static readonly string Releases = $"https://github.com/{Repository}/releases";
    private const long MaxSize = 500_000_000;
    private static readonly TimeSpan FirstCheck = TimeSpan.FromSeconds(30), CheckInterval = TimeSpan.FromDays(1), TryAgainAfter = TimeSpan.FromHours(1);
    private static readonly Version Current = typeof(Updater).Assembly.GetName().Version!;
    private readonly string _folder = Path.Combine(folder, "updates");
    private readonly HttpClient _http = CreateClient();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private volatile UpdateInfo? _ready;

    /// <summary>A copy that was built or unpacked by hand cannot be replaced by the setup program.</summary>
    private static bool IsInstalled => Repository is not null && PublicKey is not null
        && Directory.EnumerateFiles(AppContext.BaseDirectory, "unins*.exe").Any(); // can also be unins001

    private static string? Setting(string name) =>
        typeof(Updater).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == name)?.Value is { Length: > 0 } value ? value : null;

    /// <summary>The version that is fetched and can be installed, such as "0.2.0".</summary>
    public string? ReadyVersion => _ready?.Version;

    /// <summary>Raised on a background thread.</summary>
    public event Action? Ready;

    private string InfoFile => Path.Combine(_folder, "update.json");
    private string TriedFile => Path.Combine(_folder, "tried.txt");
    private string SetupFile(UpdateInfo info) => Path.Combine(_folder, $"Brevdue-{info.Version}-setup.exe");

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Brevdue");
        return client;
    }

    public void Start() => _ = Task.Run(async () =>
    {
        if (!IsInstalled) return;
        try
        {
            await FindFetchedAsync();
            await Task.Delay(FirstCheck, _stop.Token);
            while (true)
            {
                var result = IsMetered() ? UpdateResult.NoContact : await CheckAsync();
                await Task.Delay(result == UpdateResult.NoContact ? TryAgainAfter : CheckInterval, _stop.Token);
            }
        }
        catch (OperationCanceledException) { }
    });

    public async Task<UpdateResult> CheckAsync()
    {
        if (!IsInstalled) return UpdateResult.NotInstalled;
        await _gate.WaitAsync(_stop.Token);
        try
        {
            var newest = await _http.GetFromJsonAsync($"{Releases}/latest/download/update.json", UpdateJson.Default.UpdateInfo, _stop.Token);
            if (newest is null || !newest.IsGenuine()) return UpdateResult.NoContact;
            if (newest.Version == ReadyVersion) return UpdateResult.Ready;
            if (!IsNewer(newest)) return _ready is null ? UpdateResult.Newest : UpdateResult.Ready;
            await FetchAsync(newest);
            _ready = newest;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or UnauthorizedAccessException or InvalidDataException
            || (e is OperationCanceledException && !_stop.IsCancellationRequested))
        {
            if (_ready is null) Clear(); // what was fetched of it
            return UpdateResult.NoContact; // tried again later
        }
        finally { _gate.Release(); }
        Ready?.Invoke();
        return UpdateResult.Ready;
    }

    private static bool IsNewer(UpdateInfo info) =>
        Version.TryParse(info.Version, out var version) && version > new Version(Current.Major, Current.Minor, Current.Build);

    private async Task FetchAsync(UpdateInfo info)
    {
        _ready = null;
        Clear();
        Directory.CreateDirectory(_folder);
        var part = Path.Combine(_folder, "setup.part");
        using (var response = await _http.GetAsync($"{Releases}/download/v{info.Version}/Brevdue-{info.Version}-setup.exe", HttpCompletionOption.ResponseHeadersRead, _stop.Token))
        {
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxSize) throw new InvalidDataException("The update is too large.");
            await using var to = File.Create(part);
            await response.Content.CopyToAsync(to, _stop.Token);
        }
        if (!await HasRightContentAsync(part, info)) throw new InvalidDataException("The update is damaged.");
        File.Move(part, SetupFile(info));
        await File.WriteAllTextAsync(InfoFile, JsonSerializer.Serialize(info, UpdateJson.Default.UpdateInfo), _stop.Token);
    }

    private static async Task<bool> HasRightContentAsync(string file, UpdateInfo info)
    {
        await using var stream = File.OpenRead(file);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream)).Equals(info.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>One that was fetched before the app was closed. After it has been installed, the files are no longer needed.</summary>
    private async Task FindFetchedAsync()
    {
        if (await ReadFetchedAsync() is { } info)
        {
            _ready = info;
            Ready?.Invoke();
        }
        else Clear();
    }

    private async Task<UpdateInfo?> ReadFetchedAsync()
    {
        try
        {
            if (!File.Exists(InfoFile)) return null;
            var info = JsonSerializer.Deserialize(await File.ReadAllTextAsync(InfoFile), UpdateJson.Default.UpdateInfo);
            return info is not null && info.IsGenuine() && IsNewer(info) && File.Exists(SetupFile(info)) && await HasRightContentAsync(SetupFile(info), info) ? info : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private void Clear()
    {
        try { if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // still in use by the setup program: next time
    }

    /// <summary>Starts the setup program, which replaces the app as soon as it has closed. Returns false if there is nothing to install.</summary>
    /// <param name="relaunch">The argument to start the new version with, empty for its window, or null to leave it closed.</param>
    public bool Install(string? relaunch)
    {
        if (!IsInstalled || _ready is null || Task.Run(ReadFetchedAsync).Result is not { } info) return false;
        try
        {
            var start = new ProcessStartInfo(SetupFile(info)) { ArgumentList = { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART" } };
            if (relaunch is not null) start.ArgumentList.Add($"/RELAUNCH={(relaunch == "" ? "window" : relaunch)}");
            using var setup = Process.Start(start);
            return setup is not null;
        }
        catch (System.ComponentModel.Win32Exception) { return false; } // blocked by Windows or the antivirus program
    }

    /// <summary>
    /// Signing out of Windows closes the app without warning, so the update is installed when it starts again in the background.
    /// Only tried once for each version, so the app always starts, even if the setup program fails.
    /// </summary>
    public bool InstallAtSignIn()
    {
        if (!IsInstalled) return false;
        _ready = Task.Run(ReadFetchedAsync).Result;
        if (_ready is null) return false;
        try
        {
            if (File.Exists(TriedFile) && File.ReadAllText(TriedFile) == _ready.Version) return false;
            File.WriteAllText(TriedFile, _ready.Version);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        return Install(App.BackgroundArgument);
    }

    /// <summary>An update is large, and the user may pay for the data.</summary>
    private static bool IsMetered()
    {
        try { return NetworkInformation.GetInternetConnectionProfile()?.GetConnectionCost().NetworkCostType is NetworkCostType.Fixed or NetworkCostType.Variable; }
        catch (Exception) { return false; } // Windows does not know
    }

    public void Dispose() => _stop.Cancel();
}

using System.Diagnostics;
using System.Text;
using Brevdue.Bluetooth;
using Brevdue.Core.Map;
using Brevdue.Core.Pbap;

Console.OutputEncoding = Encoding.UTF8;
var command = args.FirstOrDefault() ?? "help";
var showContent = args.Contains("--show-content");
string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
// Personal data stays hidden unless explicitly requested, so output can be shared.
string Mask(string? s) => string.IsNullOrEmpty(s) ? "(tom)" : showContent ? s : $"<{s.Length} tegn>";

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

try
{
    switch (command)
    {
        case "devices": await Devices(); break;
        case "radio": Console.WriteLine($"Bluetooth på pc'en: {await PhonePairing.GetRadioStatusAsync()}"); break;
        case "discover": await Discover(); break;
        case "pair": await Pair(); break;
        case "services": await Services(); break;
        case "contacts": await Contacts(); break;
        case "inbox": await Inbox(); break;
        case "inspect": await Inspect(); break;
        case "history": await History(); break;
        case "send": await Send(); break;
        case "listen": await Listen(); break;
        case "ancs": await Ancs(); break;
        case "monitor": await Monitor(); break;
        default: Help(); break;
    }
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
catch (OperationCanceledException) { Console.Error.WriteLine("FEJL: Telefonen svarede ikke i tide."); return 1; }
catch (Exception e) when (e.HResult == unchecked((int)0x80072740)) // WSAEADDRINUSE
{
    Console.Error.WriteLine("FEJL: Et andet program, sandsynligvis Microsoft Phone Link, bruger allerede forbindelsen.");
    return 2;
}
catch (Exception e) { Console.Error.WriteLine($"FEJL: {e.Message} (0x{e.HResult:X8})"); return 1; }

void Help() => Console.WriteLine("""
    BluetoothProbe: fase 0-test mod en parret iPhone

      devices                       vis parrede Bluetooth-enheder
      radio                         vis, om Bluetooth er slået til på pc'en
      discover                      søg efter enheder, der ikke er parret (Ctrl+C stopper)
      pair --device <del af navn>   par en telefon (åbn Bluetooth på telefonen først)
      services                      vis telefonens tjenester (MAP, PBAP ...)
      contacts                      tæl kontakter
      inbox                         vis de 10 nyeste beskeder
      history                       mål historik pr. mappe og antal kontaktbilleder
      inspect [--folder <mappe>]    vis opbygningen af de 3 nyeste beskeder, uden indhold
      send --to <nummer> --text <t> send en besked (beder om bekræftelse)
      listen                        vent på nye beskeder via MAP (Ctrl+C stopper)
      ancs                          vent på notifikationer fra alle apps (Ctrl+C stopper)
      monitor                       vis beskeder og notifikationer live, genforbinder selv

      --device <del af navn>        vælg telefon
      --show-content                vis navne, numre og tekst (skjules ellers)
    """);

CancellationTokenSource Timeout(int seconds)
{
    var cts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
    cts.CancelAfter(TimeSpan.FromSeconds(seconds));
    return cts;
}

void WarnPhoneLink()
{
    if (Process.GetProcessesByName("PhoneExperienceHost").Length > 0)
        Console.WriteLine("OBS: Microsoft Phone Link kører og kan optage forbindelsen.");
}

async Task<PairedDevice> Phone()
{
    var filter = Option("--device");
    var phones = (await PhoneConnector.GetPairedAsync())
        .Where(d => filter is null ? d.IsPhone : d.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
    return phones.Count switch
    {
        1 => phones[0],
        0 => throw new InvalidOperationException("Ingen parret telefon fundet. Par iPhonen i Windows' Bluetooth-indstillinger."),
        _ => throw new InvalidOperationException("Flere telefoner fundet. Vælg en med --device.")
    };
}

async Task<MapClient> OpenMap()
{
    WarnPhoneLink();
    using var timeout = Timeout(30);
    var phone = await Phone();
    var map = new MapClient(await PhoneConnector.ConnectAsync(phone.Id, PhoneConnector.MessageAccess, timeout.Token));
    try { await map.ConnectAsync(timeout.Token); }
    catch { await map.DisposeAsync(); throw; }
    Console.WriteLine("MAP: forbundet");
    return map;
}

async Task Devices()
{
    foreach (var d in await PhoneConnector.GetPairedAsync())
        Console.WriteLine($"{(d.IsPhone ? "TELEFON" : "andet  ")}  {(d.IsConnected ? "forbundet     " : "ikke forbundet")}  {Mask(d.Name)}");
}

async Task Discover()
{
    var seen = new HashSet<NearbyDevice>();
    using var search = new PhonePairing.Search();
    search.Changed += devices =>
    {
        lock (seen)
            foreach (var d in devices.Where(seen.Add))
                Console.WriteLine($"{(d.MayBePhone ? "MULIG TELEFON" : "andet        ")}  type={d.MajorClass?.ToString() ?? "ukendt"}  {Mask(d.Name)}");
    };
    search.Start();
    Console.WriteLine("Søger. Åbn Indstillinger > Bluetooth på iPhonen.");
    await Task.Delay(int.TryParse(Option("--seconds"), out var seconds) ? seconds * 1000 : System.Threading.Timeout.Infinite, stop.Token);
}

async Task Pair()
{
    var filter = Option("--device") ?? throw new ArgumentException("Angiv --device.");
    var found = new TaskCompletionSource<NearbyDevice>(TaskCreationOptions.RunContinuationsAsynchronously);
    NearbyDevice phone;
    using (var search = new PhonePairing.Search())
    {
        search.Changed += devices =>
        {
            if (devices.FirstOrDefault(d => d.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) is { } match) found.TrySetResult(match);
        };
        search.Start();
        Console.WriteLine("Søger. Åbn Indstillinger > Bluetooth på iPhonen.");
        phone = await found.Task.WaitAsync(TimeSpan.FromMinutes(2), stop.Token);
    }
    var status = await PhonePairing.PairAsync(phone.Id, code =>
    {
        Console.Write($"Viser iPhonen koden {code}? Skriv ja: ");
        return Task.FromResult(Console.ReadLine()?.Trim().ToLowerInvariant() == "ja");
    });
    Console.WriteLine($"Parring: {status}");
}

async Task Services()
{
    WarnPhoneLink();
    var (error, services) = await PhoneConnector.GetServicesAsync((await Phone()).Id);
    Console.WriteLine($"Opslag: {error}, {services.Count} tjenester");
    foreach (var id in services) Console.WriteLine($"  {id}");
    Console.WriteLine($"MAP  (beskeder):  {(services.Contains(PhoneConnector.MessageAccess.Uuid) ? "JA" : "NEJ")}");
    Console.WriteLine($"PBAP (kontakter): {(services.Contains(PhoneConnector.PhoneBookAccess.Uuid) ? "JA" : "NEJ")}");
}

async Task Contacts()
{
    WarnPhoneLink();
    using var timeout = Timeout(120);
    await using var pbap = new PbapClient(
        await PhoneConnector.ConnectAsync((await Phone()).Id, PhoneConnector.PhoneBookAccess, timeout.Token));
    await pbap.ConnectAsync(timeout.Token);
    var contacts = await pbap.GetContactsAsync(timeout.Token);
    Console.WriteLine($"PBAP: {contacts.Count} kontakter, {contacts.Count(c => c.PhoneNumbers.Count > 0)} med nummer");
    if (showContent) foreach (var c in contacts.Take(10)) Console.WriteLine($"  {c.Name}: {string.Join(", ", c.PhoneNumbers)}");
}

async Task Inbox()
{
    await using var map = await OpenMap();
    using var timeout = Timeout(30);
    var messages = await map.ListAsync("inbox", 10, timeout.Token);
    Console.WriteLine($"Indbakke: {messages.Count} beskeder");
    foreach (var m in messages)
        Console.WriteLine($"  {m.DateTime} type={m.Type} læst={m.IsRead} bilag={m.AttachmentSize}B fra={Mask(m.SenderName ?? m.SenderAddress)} tekst={Mask(m.Subject)}");
}

async Task Send()
{
    var to = Option("--to") ?? throw new ArgumentException("Angiv --to.");
    var text = Option("--text") ?? throw new ArgumentException("Angiv --text.");
    Console.Write($"Send \"{text}\" til {to}? Skriv ja: ");
    if (Console.ReadLine()?.Trim().ToLowerInvariant() != "ja") { Console.WriteLine("Ikke sendt."); return; }
    using var server = await MnsServer.StartAsync();
    server.StatusChanged += s => Console.WriteLine($"MNS: {s}");
    server.EventReceived += e => Console.WriteLine($"HÆNDELSE {e.Type} type={e.MessageType} mappe={e.Folder} handle={e.Handle}");
    // A failed message may only show as a notification on the phone.
    var notifications = KeepRunning("Notifikationer", Ancs);
    await using var map = await OpenMap();
    string? handle;
    using (var timeout = Timeout(60))
    {
        await map.SetNotificationsAsync(true, timeout.Token);
        await Task.Delay(5000, timeout.Token); // so the notifications the phone shows already are listed before the message
        handle = await map.SendAsync([to], text, ct: timeout.Token);
        Console.WriteLine($"Telefonen har accepteret beskeden. handle={handle ?? "(intet)"}");
    }
    Console.WriteLine("Tjek på iPhonen, om den blev sendt. Viser i 3 minutter, hvad telefonen melder om den (Ctrl+C stopper).");
    for (var i = 0; i < 12 && !stop.IsCancellationRequested; i++)
    {
        await Task.Delay(15_000, stop.Token);
        foreach (var folder in new[] { "outbox", "sent" })
        {
            try
            {
                using var timeout = Timeout(30);
                var list = await map.ListAsync(folder, 10, timeout.Token);
                var own = list.FirstOrDefault(m => m.Handle == handle);
                Console.WriteLine($"MAPPE {folder}: {list.Count} beskeder{(own is null ? "" : $", heriblandt den sendte (type={own.Type})")}");
            }
            catch (Exception x) when (x is Brevdue.Core.Obex.ObexException or System.Xml.XmlException) { Console.WriteLine($"MAPPE {folder}: {x.Message}"); }
        }
    }
    stop.Cancel();
    await notifications;
}

async Task Listen()
{
    using var server = await MnsServer.StartAsync();
    var events = System.Threading.Channels.Channel.CreateUnbounded<MapEvent>();
    server.StatusChanged += s => Console.WriteLine($"MNS: {s}");
    server.EventReceived += e => events.Writer.TryWrite(e);
    await using var map = await OpenMap();
    using (var timeout = Timeout(30)) await map.SetNotificationsAsync(true, timeout.Token);
    Console.WriteLine("Tilmeldt. Send nu en besked til iPhonen.");
    await foreach (var e in events.Reader.ReadAllAsync(stop.Token))
    {
        Console.WriteLine($"BESKED {e.Type} type={e.MessageType} mappe={e.Folder}");
        if (e is not { Type: "NewMessage", Handle: { } handle }) continue;
        try
        {
            using var timeout = Timeout(30);
            var m = await map.GetAsync(handle, ct: timeout.Token);
            Console.WriteLine($"  fra={Mask(m.SenderName ?? m.SenderAddress)} tekst={Mask(m.Text)}");
        }
        catch (Brevdue.Core.Obex.ObexException x) { Console.WriteLine($"  kunne ikke hentes: {x.Message}"); }
    }
}

async Task Ancs()
{
    using var client = await AncsClient.FindAsync(null, (name, found) => Console.WriteLine($"BLE: {Mask(name)}: {found}"));
    if (client is null) { Console.WriteLine("ANCS: ikke tilgængelig på nogen parret BLE-enhed."); return; }
    Console.WriteLine("ANCS: lytter");
    await client.RunAsync(n => Console.WriteLine(
        $"NOTIFIKATION {n.Event.Kind} app={n.AppId} titel={Mask(n.Title)} undertitel={Mask(n.Subtitle)} tekst={Mask(n.Message)}{(n.Event.IsPreExisting ? " (gammel)" : "")}"), stop.Token);
}

async Task Monitor()
{
    if (showContent) throw new ArgumentException("monitor gemmer en logfil og kan ikke bruges med --show-content.");
    // Not in the app's own folder: it would stop the app from moving its data there from the folder with its old name.
    var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "Brevdue"));
    var log = Path.Combine(folder.FullName, "monitor.log");
    using var writer = new StatusWriter(Console.Out, log);
    Console.SetOut(writer);
    Console.Title = "Brevdue status";
    Console.WriteLine("Brevdue status. Indhold og afsendere er skjult. Ctrl+C stopper.");
    Console.WriteLine($"Log: {log}");
    await Task.WhenAll(KeepRunning("Beskeder", Listen), KeepRunning("Notifikationer", Ancs), Heartbeat());
}

async Task KeepRunning(string name, Func<Task> run)
{
    while (!stop.IsCancellationRequested)
    {
        try { await run(); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        catch (Exception e) { Console.WriteLine($"FEJL {name}: {e.Message.ReplaceLineEndings(" ")} (0x{e.HResult:X8})"); }
        Console.WriteLine($"{name}: prøver igen om 10 sekunder");
        try { await Task.Delay(10_000, stop.Token); } catch (OperationCanceledException) { return; }
    }
}

async Task Heartbeat()
{
    try
    {
        while (true)
        {
            await Task.Delay(30_000, stop.Token);
            var phone = (await PhoneConnector.GetPairedAsync()).FirstOrDefault(d => d.IsPhone);
            Console.WriteLine($"Status: iPhone {(phone?.IsConnected == true ? "forbundet" : "IKKE forbundet")}, lytter stadig");
        }
    }
    catch (OperationCanceledException) { }
    catch (Exception e) { Console.WriteLine($"FEJL Status: {e.Message}"); }
}

async Task Inspect()
{
    await using var map = await OpenMap();
    using var timeout = Timeout(60);
    string[] structural = ["BEGIN", "END", "VERSION", "STATUS", "TYPE", "FOLDER", "CHARSET", "ENCODING", "LENGTH", "PARTID", "LANGUAGE"];
    foreach (var m in await map.ListAsync(Option("--folder") ?? "inbox", 3, timeout.Token))
    {
        var raw = await map.GetRawAsync(m.Handle, ct: timeout.Token);
        var text = BMessage.Parse(raw).Text;
        Console.WriteLine($"--- {m.DateTime} type={m.Type} bilag={m.AttachmentSize}B rå={raw.Length}B");
        Console.WriteLine($"    pladsholder-tegn={text.Contains('\uFFFC')} standardtekst={System.Text.RegularExpressions.Regex.IsMatch(text, @"^Attachment: \d+ \w+$")} MIME={Encoding.UTF8.GetString(raw).Contains("Content-Type", StringComparison.OrdinalIgnoreCase)}");
        var inText = false;
        foreach (var line in Encoding.UTF8.GetString(raw).ReplaceLineEndings("\n").Split('\n'))
        {
            if (line == "END:MSG") inText = false;
            var key = line.Split(':', ';')[0];
            // The parts of an MMS: only the kind of content, not file names.
            var part = line.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase) ? line.Split(';')[0] : null;
            Console.WriteLine("    " + (line == "" ? "" : !inText && structural.Contains(key) ? line : inText && part is not null ? part : inText ? $"<{line.Length} tegn>" : $"{key}:<skjult>"));
            if (line == "BEGIN:MSG") inText = true;
        }
    }
}

async Task History()
{
    await using (var map = await OpenMap())
        foreach (var folder in new[] { "inbox", "sent", "outbox", "deleted" })
        {
            try
            {
                using var timeout = Timeout(60);
                var list = await map.ListAsync(folder, 1000, timeout.Token);
                var span = list.Count == 0 ? "" : $", {list.Min(m => m.DateTime)} til {list.Max(m => m.DateTime)}, {list.Select(m => m.SenderAddress).Distinct().Count()} afsendere, uden nummer: {list.Count(m => string.IsNullOrEmpty(m.SenderAddress))}";
                Console.WriteLine($"{folder}: {list.Count} beskeder{span}");
            }
            catch (Brevdue.Core.Obex.ObexException e) { Console.WriteLine($"{folder}: {e.Message}"); }
        }
    using var limit = Timeout(180);
    var obex = new Brevdue.Core.Obex.ObexClient(await PhoneConnector.ConnectAsync((await Phone()).Id, PhoneConnector.PhoneBookAccess, limit.Token));
    await using (obex)
    {
        await obex.ConnectAsync(new Guid("796135f0-f0c5-11d8-0966-0800200c9a66"), limit.Token);
        var watch = Stopwatch.StartNew();
        var result = await obex.GetAsync([
            Brevdue.Core.Obex.ObexHeader.Name("telecom/pb.vcf"), Brevdue.Core.Obex.ObexHeader.Type("x-bt/phonebook"),
            Brevdue.Core.Obex.AppParams.Header(Brevdue.Core.Obex.AppParams.U8(0x07, 1), Brevdue.Core.Obex.AppParams.U16(0x04, 0xFFFF))], limit.Token);
        var lines = Encoding.UTF8.GetString(result.Body).ReplaceLineEndings("\n").Split('\n');
        var photos = lines.Where(l => l.StartsWith("PHOTO", StringComparison.OrdinalIgnoreCase)).ToList();
        Console.WriteLine($"Kontakter: {lines.Count(l => l == "BEGIN:VCARD")}, med billede: {photos.Count}, {result.Body.Length / 1024} KB på {watch.Elapsed.TotalSeconds:F1} s");
        foreach (var header in photos.Select(l => l.Split(':')[0]).Distinct()) Console.WriteLine($"  format: {header}");
    }
}

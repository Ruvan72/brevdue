using iPhoneLink.Bluetooth;
using iPhoneLink.Data;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Devices.Enumeration;
using Windows.System;

namespace iPhoneLink.App;

public enum StepState { Waiting, Working, Done, Problem }

/// <summary>Shows how far a step is: an empty circle, a spinner, a tick or a warning.</summary>
public sealed partial class StepMark : Grid
{
    private readonly FontIcon _icon = new() { FontSize = 18 };
    private readonly ProgressRing _ring = new() { Width = 18, Height = 18, MinWidth = 0, MinHeight = 0 };

    public StepMark()
    {
        (Width, Height) = (20, 20);
        VerticalAlignment = VerticalAlignment.Top;
        Children.Add(_icon);
        Children.Add(_ring);
        Set(StepState.Waiting);
    }

    public void Set(StepState state)
    {
        _ring.IsActive = state == StepState.Working;
        _icon.Visibility = state == StepState.Working ? Visibility.Collapsed : Visibility.Visible;
        (_icon.Glyph, var brush, var name) = state switch
        {
            StepState.Done => ("", "SystemFillColorSuccessBrush", "Klar"),
            StepState.Problem => ("", "SystemFillColorCautionBrush", "Mangler"),
            StepState.Working => ("", "TextFillColorSecondaryBrush", "Arbejder"),
            _ => ("", "TextFillColorTertiaryBrush", "Venter")
        };
        _icon.Foreground = (Brush)Application.Current.Resources[brush];
        AutomationProperties.SetName(_icon, name);
    }
}

/// <summary>Takes the user from a new phone to a working connection. Follows what happens on the phones while it is open.</summary>
public sealed partial class SetupGuide : ContentDialog
{
    private readonly MessageStore _store;
    private readonly PhoneLinks _links;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private PhonePairing.Search? _search;
    private TaskCompletionSource<bool>? _code;
    private RadioStatus? _radio; // null until the first check is done
    private IReadOnlyList<PairedDevice>? _paired; // null until the first check is done
    private HashSet<string>? _seen; // paired devices that are not new; null while that is unknown
    private bool _checking, _pairing, _adding, _closed;
    private int _checks;

    public SetupGuide(MessageStore store, PhoneLinks links)
    {
        (_store, _links) = (store, links);
        InitializeComponent();
        AutostartBox.IsChecked = Autostart.IsEnabled;
        _timer.Tick += (_, _) => Check();
        Opened += (_, _) =>
        {
            _links.Changed += OnChanged;
            _timer.Start();
            Check();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _links.Changed -= OnChanged;
            _timer.Stop();
            _code?.TrySetResult(false);
            StopSearch();
        };
        Update();
    }

    private void OnChanged() => DispatcherQueue.TryEnqueue(Update);

    /// <summary>Notices by itself when Bluetooth is turned on, or a phone is paired or given access somewhere else.</summary>
    private async void Check()
    {
        if (_checking || _pairing) return;
        _checking = true;
        try
        {
            _radio = await PhonePairing.GetRadioStatusAsync();
            Update(); // the list of phones can take several seconds while Bluetooth is busy
            var all = _radio == RadioStatus.On ? await PhoneConnector.GetPairedAsync() : null;
            if (_closed || _pairing) return;
            _paired = all?.Where(p => p.IsPhone).ToList();
            if (_search is null || _seen is null || all is null) _seen = all?.Select(p => p.Id).ToHashSet();
            // Paired in Windows' settings instead of here, while the user is adding a phone.
            else if (_paired!.FirstOrDefault(p => !_seen.Contains(p.Id) && !IsUsed(p)) is { } added) Use(added);
            // A phone that did not answer when it was paired can turn out to be an iPhone.
            if (_paired?.FirstOrDefault(p => p.IsIPhone && _links.All.Any(l => l.Phone.Device == p.Id && !l.Phone.IsIPhone)) is { } iPhone) _links.Use(iPhone);
            // Do not make the user wait for the next ordinary attempt. Every other check is enough.
            if (_checks++ % 2 == 0)
                foreach (var link in _links.All.Where(l => l.State is not (LinkState.Connected or LinkState.Connecting or LinkState.Busy)
                    || (l.State == LinkState.Connected && l.Sync.Contacts is ContactsState.AccessMissing or ContactsState.Failed)))
                    link.Sync.Wake();
        }
        catch (Exception) { } // Bluetooth may be changing state right now; checked again in a moment
        finally { _checking = false; }
        Update();
    }

    private bool IsUsed(PairedDevice device) => _links.All.Any(l => l.Phone.Device == device.Id);

    private void Use(PairedDevice device)
    {
        _adding = false;
        _seen?.Add(device.Id); // not new if the user stops using it again
        _links.Use(device);
    }

    private void Update()
    {
        if (_closed) return;
        var on = _radio == RadioStatus.On;
        var links = _links.All;

        RadioMark.Set(_radio switch { null => StepState.Working, RadioStatus.On => StepState.Done, _ => StepState.Problem });
        RadioText.Text = _radio switch
        {
            RadioStatus.Off => "Bluetooth er slået fra.",
            RadioStatus.Missing => "Pc'en har ikke Bluetooth. Tilslut en Bluetooth-adapter for at bruge iPhoneLink.",
            _ => ""
        };
        Show(RadioText, RadioText.Text != "");
        Show(TurnOnButton, _radio == RadioStatus.Off);

        ShowCards(links);
        var ready = links.Count > 0 && links.All(PhoneCard.IsReady);
        var adding = on && !_pairing && (_adding || links.Count == 0);
        PairMark.Set(links.Count > 0 ? (ready ? StepState.Done : links.Any(l => l.State is LinkState.AccessMissing or LinkState.PhoneNotFound) ? StepState.Problem : StepState.Working)
            : on ? StepState.Working : StepState.Waiting);
        Show(AddButton, links.Count > 0 && !adding && !_pairing);
        AddButton.IsEnabled = on;
        Show(SearchPanel, adding);
        Show(CancelPairButton, links.Count > 0);
        var known = (_paired ?? []).Where(p => !IsUsed(p)).ToList();
        // Replacing an unchanged list could swallow a click.
        if (KnownList.ItemsSource is not List<PairedDevice> shown || !shown.SequenceEqual(known)) KnownList.ItemsSource = known;
        Show(KnownPanel, adding && known.Count > 0);
        Show(CodePanel, _code is { Task.IsCompleted: false });
        Show(PairingText, PairingText.Text != "");
        if (adding) StartSearch(); else StopSearch();

        Show(BusyStep, links.Any(l => l.State == LinkState.Busy));
        BusyMark.Set(StepState.Problem);
        DoneBar.IsOpen = ready && !adding && !_pairing;
        DoneBar.Message = links.Count == 1 ? $"iPhoneLink er forbundet til {links[0].Name}." : "iPhoneLink er forbundet til alle dine telefoner.";
        CloseButtonText = DoneBar.IsOpen ? "Færdig" : "Luk";
    }

    /// <summary>Keeps the cards that are there, so a name being typed is not lost. Phones no longer in use come last, as they can be removed too.</summary>
    private void ShowCards(IReadOnlyList<PhoneLink> links)
    {
        var phones = _links.GetKnown().Select(p => (Phone: p, Link: links.FirstOrDefault(l => l.Id == p.Id))).OrderBy(p => p.Link is null).ToList();
        foreach (var gone in PhonePanel.Children.OfType<PhoneCard>().Where(c => !phones.Any(p => p.Phone.Id == c.Phone.Id && p.Link == c.Link)).ToList()) PhonePanel.Children.Remove(gone);
        foreach (var (phone, link) in phones)
            if (PhonePanel.Children.OfType<PhoneCard>().FirstOrDefault(c => c.Phone.Id == phone.Id) is { } card) card.Update(phone);
            else PhonePanel.Children.Insert(link is null ? PhonePanel.Children.Count : PhonePanel.Children.OfType<PhoneCard>().Count(c => c.Link is not null), new PhoneCard(_links, phone, link));
        Show(PhonePanel, phones.Count > 0);
    }

    private static void Show(UIElement element, bool visible) => element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    private async void TurnOn_Click(object sender, RoutedEventArgs e)
    {
        await MainWindow.TurnOnBluetoothAsync();
        Check();
    }

    private async void Settings_Click(object sender, RoutedEventArgs e) => await Launcher.LaunchUriAsync(new("ms-settings:bluetooth"));

    private void ClosePhoneLink_Click(object sender, RoutedEventArgs e)
    {
        MainWindow.ClosePhoneLink();
        foreach (var link in _links.All) link.Sync.Wake();
    }

    private void Autostart_Click(object sender, RoutedEventArgs e) => Autostart.IsEnabled = AutostartBox.IsChecked == true;

    // ---- Pairing ----

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        _adding = true;
        Update();
    }

    private void CancelPair_Click(object sender, RoutedEventArgs e)
    {
        _adding = false;
        PairingText.Text = "";
        Update();
    }

    private void Known_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PairedDevice device) Use(device);
    }

    private void StartSearch()
    {
        if (_search is not null) return;
        var search = _search = new();
        search.Changed += devices => DispatcherQueue.TryEnqueue(() =>
        {
            if (_search != search) return;
            var phones = devices.Where(d => d.MayBePhone).OrderBy(d => d.Name).ToList();
            // Replacing an unchanged list could swallow a click.
            if (NearbyList.ItemsSource is not List<NearbyDevice> shown || !shown.SequenceEqual(phones)) NearbyList.ItemsSource = phones;
        });
        search.Start();
    }

    private void StopSearch()
    {
        _search?.Dispose();
        _search = null;
        NearbyList.ItemsSource = null;
    }

    private async void Nearby_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (_pairing || e.ClickedItem is not NearbyDevice device) return;
        _pairing = true;
        PairingText.Text = $"Parrer med {device.Name}...";
        Update(); // also stops the search, which would slow the pairing down
        DevicePairingResultStatus status;
        try { status = await PhonePairing.PairAsync(device.Id, ConfirmCodeAsync); }
        catch (Exception) { status = DevicePairingResultStatus.Failed; }
        _code?.TrySetResult(false); // the phone gave up while the code was shown
        var success = status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired;
        if (success)
        {
            // It is busy right after pairing. Whether it is an iPhone decides if older messages belong to it, so it is asked a few times.
            PairedDevice? phone = null;
            for (var i = 0; i < 5 && phone is null; i++)
                try { phone = await PhoneConnector.DescribeAsync(device.Id); }
                catch (Exception) { await Task.Delay(TimeSpan.FromSeconds(2)); }
            phone ??= new(device.Id, device.Name, false, true, device.Name.Contains("iPhone", StringComparison.OrdinalIgnoreCase)); // corrected later if it is wrong
            Use(phone with { Name = device.Name }); // also when the guide was closed in the meantime
        }
        _pairing = false;
        if (_closed) return;
        PairingText.Text = success ? "" : status switch
        {
            DevicePairingResultStatus.RejectedByHandler or DevicePairingResultStatus.ConnectionRejected => "Parringen blev afvist. Vælg telefonen igen for at prøve en gang til.",
            DevicePairingResultStatus.AuthenticationTimeout => "Det tog for lang tid. Vælg telefonen igen, og godkend koden på begge enheder.",
            _ => "Parringen lykkedes ikke. Prøv igen, eller par telefonen i Windows' indstillinger."
        };
        Update();
        Check();
    }

    /// <summary>Called on a background thread while Windows and the phone wait for an answer.</summary>
    private Task<bool> ConfirmCodeAsync(string code)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (_closed || !_pairing) { answer.TrySetResult(false); return; }
                _code = answer;
                CodeText.Text = code;
                Update();
            })) answer.TrySetResult(false);
        return answer.Task;
    }

    private void CodeYes_Click(object sender, RoutedEventArgs e) => AnswerCode(true);
    private void CodeNo_Click(object sender, RoutedEventArgs e) => AnswerCode(false);

    private void AnswerCode(bool same)
    {
        _code?.TrySetResult(same);
        Update();
    }
}

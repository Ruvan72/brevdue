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

/// <summary>Takes the user from a new iPhone to a working connection. Follows what happens on the phone while it is open.</summary>
public sealed partial class SetupGuide : ContentDialog
{
    private readonly SyncService _sync;
    private readonly BluetoothGateway _gateway;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private PhonePairing.Search? _search;
    private TaskCompletionSource<bool>? _code;
    private RadioStatus? _radio; // null until the first check is done
    private IReadOnlyList<PairedDevice> _phones = [];
    private bool _checking, _pairing, _pairAnother, _updating, _closed;
    private int _checks;

    public SetupGuide(SyncService sync, BluetoothGateway gateway)
    {
        (_sync, _gateway) = (sync, gateway);
        InitializeComponent();
        AutostartBox.IsChecked = Autostart.IsEnabled;
        _timer.Tick += (_, _) => Check();
        Opened += (_, _) =>
        {
            _sync.StateChanged += OnStateChanged;
            _sync.ContactsChanged += OnContactsChanged;
            _timer.Start();
            Check();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _sync.StateChanged -= OnStateChanged;
            _sync.ContactsChanged -= OnContactsChanged;
            _timer.Stop();
            _code?.TrySetResult(false);
            StopSearch();
        };
        Update();
    }

    private void OnStateChanged(LinkState state) => DispatcherQueue.TryEnqueue(Update);
    private void OnContactsChanged(ContactsState state) => DispatcherQueue.TryEnqueue(Update);

    /// <summary>Notices by itself when Bluetooth is turned on, or the phone is paired or given access somewhere else.</summary>
    private async void Check()
    {
        if (_checking || _pairing) return;
        _checking = true;
        try
        {
            _radio = await PhonePairing.GetRadioStatusAsync();
            var phones = _radio == RadioStatus.On ? await _gateway.GetPhonesAsync() : [];
            if (_closed || _pairing) return;
            if (_pairAnother && phones.FirstOrDefault(p => _phones.All(known => known.Id != p.Id)) is { } added)
            {
                // Paired in Windows' settings instead of here.
                _pairAnother = false;
                _sync.UsePhone(added.Id);
                phones = [added, .. phones.Where(p => p != added)];
            }
            _phones = phones;
            // Do not make the user wait for the next ordinary attempt. Every other check is enough.
            var waiting = _sync.State is not (LinkState.Connected or LinkState.Connecting or LinkState.Busy)
                || (_sync.State == LinkState.Connected && _sync.Contacts is ContactsState.AccessMissing or ContactsState.Failed);
            if (_phones.Count > 0 && waiting && _checks++ % 2 == 0) _sync.Wake();
        }
        catch (Exception) { } // Bluetooth may be changing state right now; checked again in a moment
        finally { _checking = false; }
        Update();
    }

    private void Update()
    {
        if (_closed) return;
        var on = _radio == RadioStatus.On;
        var paired = on && _phones.Count > 0;
        var state = _sync.State;
        var connected = paired && state == LinkState.Connected;
        var ready = connected && _sync.Contacts == ContactsState.Ready;

        RadioMark.Set(_radio switch { null => StepState.Working, RadioStatus.On => StepState.Done, _ => StepState.Problem });
        RadioText.Text = _radio switch
        {
            RadioStatus.Off => "Bluetooth er slået fra.",
            RadioStatus.Missing => "Pc'en har ikke Bluetooth. Tilslut en Bluetooth-adapter for at bruge iPhoneLink.",
            _ => ""
        };
        Show(RadioText, RadioText.Text != "");
        Show(TurnOnButton, _radio == RadioStatus.Off);

        var settled = paired && !_pairing && !_pairAnother;
        var searching = on && !_pairing && !settled;
        PairMark.Set(settled ? StepState.Done : on ? StepState.Working : StepState.Waiting);
        Show(PairedPanel, settled);
        Show(SearchPanel, searching);
        Show(CancelPairButton, paired);
        Show(CodePanel, _code is { Task.IsCompleted: false });
        Show(PairingText, PairingText.Text != "");
        if (searching) StartSearch(); else StopSearch();
        if (paired) ShowPhones();

        // The rest is about the phone in use and would only distract while another one is being paired.
        var showAccess = settled && state != LinkState.Busy;
        AccessMark.Set(!showAccess ? StepState.Waiting : ready ? StepState.Done
            : state == LinkState.AccessMissing || (connected && _sync.Contacts == ContactsState.AccessMissing) ? StepState.Problem : StepState.Working);
        Show(AccessText, showAccess && !ready);
        Show(AccessPanel, showAccess);
        (var mark, MessagesText.Text) = state switch
        {
            LinkState.Connected => (StepState.Done, "Beskeder"),
            LinkState.AccessMissing => (StepState.Problem, "Beskeder: slå Vis notifikationer til"),
            LinkState.OutOfReach or LinkState.Disconnected => (StepState.Problem, "Beskeder: ingen kontakt til iPhonen lige nu"),
            _ => (StepState.Working, "Beskeder: forbinder...")
        };
        MessagesMark.Set(mark);
        (mark, ContactsText.Text) = !connected ? (StepState.Waiting, "Kontakter") : _sync.Contacts switch
        {
            ContactsState.Ready => (StepState.Done, "Kontakter"),
            ContactsState.AccessMissing => (StepState.Problem, "Kontakter: slå Synkroniser kontakter til"),
            ContactsState.Failed => (StepState.Problem, "Kontakter: kunne ikke hentes, prøver igen"),
            _ => (StepState.Working, "Kontakter: henter, det kan tage lidt tid...")
        };
        ContactsMark.Set(mark);

        Show(BusyStep, settled && state == LinkState.Busy);
        BusyMark.Set(StepState.Problem);
        DoneBar.IsOpen = ready && settled;
        CloseButtonText = DoneBar.IsOpen ? "Færdig" : "Luk";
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
        _sync.Wake();
    }

    private void Autostart_Click(object sender, RoutedEventArgs e) => Autostart.IsEnabled = AutostartBox.IsChecked == true;

    // ---- Pairing ----

    private void ShowPhones()
    {
        PairedText.Text = $"Parret med {_phones[0].Name}.";
        Show(PairedText, _phones.Count == 1);
        Show(PhoneBox, _phones.Count > 1);
        if (PhoneBox.ItemsSource is IReadOnlyList<PairedDevice> shown && shown.Select(p => p.Id).SequenceEqual(_phones.Select(p => p.Id))) return;
        _updating = true;
        PhoneBox.ItemsSource = _phones;
        PhoneBox.SelectedIndex = 0; // the one in use
        _updating = false;
    }

    private void PhoneBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating && PhoneBox.SelectedItem is PairedDevice phone) _sync.UsePhone(phone.Id);
    }

    private void PairAnother_Click(object sender, RoutedEventArgs e)
    {
        _pairAnother = true;
        Update();
    }

    private void CancelPair_Click(object sender, RoutedEventArgs e)
    {
        _pairAnother = false;
        PairingText.Text = "";
        Update();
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
        _pairing = false;
        var success = status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired;
        if (success)
        {
            _pairAnother = false;
            _sync.UsePhone(device.Id); // also when the guide was closed in the meantime
        }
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

using iPhoneLink.Data;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.AppNotifications;
using Windows.System;

namespace iPhoneLink.App;

/// <summary>One phone in the setup guide: how far it is, what is missing, and its name.</summary>
public sealed partial class PhoneCard : UserControl
{
    private readonly PhoneLinks _links;
    private bool _repairAsked, _wasConnected;

    /// <param name="link">Null for a phone that the app no longer uses.</param>
    public PhoneCard(PhoneLinks links, Phone phone, PhoneLink? link)
    {
        (_links, Phone, Link) = (links, phone, link);
        InitializeComponent();
        Update(phone);
    }

    public Phone Phone { get; private set; }
    public PhoneLink? Link { get; }

    /// <summary>The user wants to pair the phone again.</summary>
    public event Action<PhoneCard>? RepairRequested;

    public static bool IsReady(PhoneLink link) => link.State == LinkState.Connected && link.Sync.Contacts == ContactsState.Ready;

    public void Update(Phone phone)
    {
        Phone = phone;
        NameText.Text = phone.Name;
        foreach (var part in new UIElement[] { MessagesRow, ContactsRow, RepairItem, StopItem }) Show(part, Link is not null);
        if (Link is null)
        {
            Show(GroupsRow, false);
            Show(RepairPanel, false);
            AccessText.Text = phone.InUse ? "Appen leder efter telefonen. Beskederne ligger på pc'en." : "Bruges ikke længere. Beskederne ligger stadig på pc'en.";
            return;
        }
        var (state, contacts, iPhone) = (Link.State, Link.Sync.Contacts, Link.Phone.IsIPhone);
        (var mark, MessagesText.Text) = state switch
        {
            LinkState.Connected => (StepState.Done, "Beskeder"),
            LinkState.AccessMissing => (StepState.Problem, iPhone ? "Beskeder: slå Vis notifikationer til" : "Beskeder: giv adgang på telefonen"),
            LinkState.PhoneNotFound => (StepState.Problem, "Beskeder: telefonen skal parres igen"),
            LinkState.OutOfReach or LinkState.Disconnected => (StepState.Problem, "Beskeder: ingen kontakt lige nu"),
            LinkState.Busy => (StepState.Problem, "Beskeder: forbindelsen er optaget"),
            LinkState.BluetoothOff or LinkState.BluetoothMissing => (StepState.Waiting, "Beskeder"),
            _ => (StepState.Working, "Beskeder: forbinder...")
        };
        MessagesMark.Set(mark);
        (mark, ContactsText.Text) = state != LinkState.Connected ? (StepState.Waiting, "Kontakter") : contacts switch
        {
            ContactsState.Ready => (StepState.Done, "Kontakter"),
            ContactsState.AccessMissing => (StepState.Problem, iPhone ? "Kontakter: slå Synkroniser kontakter til" : "Kontakter: giv adgang på telefonen"),
            ContactsState.Failed => (StepState.Problem, "Kontakter: kunne ikke hentes, prøver igen"),
            _ => (StepState.Working, "Kontakter: henter, det kan tage lidt tid...")
        };
        ContactsMark.Set(mark);
        Show(GroupsRow, iPhone && state == LinkState.Connected);
        GroupsMark.Set(Link.KnowsGroups ? StepState.Done : StepState.Waiting);
        GroupsText.Text = Link.KnowsGroups ? "Gruppebeskeder" : "Gruppebeskeder: venter på iPhonen...";
        ShowRepair(state, iPhone);
        var away = state is LinkState.OutOfReach or LinkState.Disconnected;
        AccessText.Text = away ? "Er telefonen tændt og i nærheden, men der stadig ikke er kontakt? Så vælg Par igen under knappen med de tre prikker." : iPhone
            ? "Gå til Indstillinger > Bluetooth på iPhonen, og tryk på (i) ud for denne pc. Slå Vis notifikationer og Synkroniser kontakter til. Kan du ikke se dem, så gå tilbage, og åbn siden igen."
            : "Sig ja, hvis telefonen spørger om adgang til beskeder og kontakter. Ellers åbn Bluetooth på telefonen, vælg denne pc, og slå begge dele til.";
        Show(AccessText, (away && !_repairAsked) || state is LinkState.AccessMissing or LinkState.Connecting || (state == LinkState.Connected && contacts is ContactsState.AccessMissing or ContactsState.Failed));
    }

    private void ShowRepair(LinkState state, bool iPhone)
    {
        if (state == LinkState.Connected && !_wasConnected) _repairAsked = false; // it worked
        _wasConnected = state == LinkState.Connected;
        var gone = state == LinkState.PhoneNotFound;
        RepairText.Text = (gone ? "Pc'en og telefonen er ikke længere parret rigtigt, også selvom telefonen viser, at de er. Det kan ske, hvis Phone Link har været åben. " : "")
            + "Dine beskeder på pc'en bliver, hvor de er.";
        RepairStep1.Text = iPhone
            ? "1. Gå til Indstillinger > Bluetooth på iPhonen, tryk på (i) ud for denne pc, og vælg Glem denne enhed. Spring over, hvis pc'en ikke er på listen."
            : "1. Åbn Bluetooth på telefonen, vælg denne pc, og glem den eller fjern parringen. Spring over, hvis pc'en ikke er på listen.";
        Show(RepairPanel, gone || _repairAsked);
        Show(CancelRepairButton, !gone);
    }

    /// <summary>Only one phone can be paired at a time.</summary>
    public void SetPairing(bool pairing) => RepairButton.IsEnabled = RepairItem.IsEnabled = !pairing;

    private static void Show(UIElement element, bool visible) => element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        NameBox.Text = Phone.Name;
        Show(StopPanel, false);
        Show(RemovePanel, false);
        Show(RenamePanel, true);
        NameBox.UpdateLayout();
        NameBox.Focus(FocusState.Programmatic);
        NameBox.SelectAll();
    }

    private void NameBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Escape)) return;
        e.Handled = true; // otherwise it would close the whole guide
        if (e.Key == VirtualKey.Enter) SaveName();
        else Show(RenamePanel, false);
    }

    private void SaveName_Click(object sender, RoutedEventArgs e) => SaveName();

    private void SaveName()
    {
        if (NameBox.Text.Trim() is { Length: > 0 } name) _links.Rename(Phone.Id, name);
        Show(RenamePanel, false);
    }

    private void Repair_Click(object sender, RoutedEventArgs e)
    {
        Show(RenamePanel, false);
        Show(StopPanel, false);
        Show(RemovePanel, false);
        _repairAsked = true;
        Update(Phone);
    }

    private void CancelRepair_Click(object sender, RoutedEventArgs e)
    {
        _repairAsked = false;
        Update(Phone);
    }

    private void ConfirmRepair_Click(object sender, RoutedEventArgs e) => RepairRequested?.Invoke(this);

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        Show(RenamePanel, false);
        Show(RemovePanel, false);
        Show(StopPanel, true);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        RemoveText.Text = $"Alle beskeder, kladder og kontakter fra {Phone.Name} bliver slettet fra denne pc. Det kan ikke fortrydes. Der bliver ikke slettet noget på selve telefonen."
            + (Phone.IsIPhone ? " Tilføjer du den igen, kan kun de 10 nyeste beskeder hentes." : "");
        Show(RenamePanel, false);
        Show(StopPanel, false);
        Show(RemovePanel, true);
    }

    private async void ConfirmRemove_Click(object sender, RoutedEventArgs e)
    {
        var id = Phone.Id;
        try { await _links.RemoveAsync(id); }
        catch (Exception) { return; } // nothing was deleted, and the phone is shown again as no longer in use
        try { await AppNotificationManager.Default.RemoveByGroupAsync(MainWindow.NotificationGroup(id)); }
        catch (Exception) { } // notifications are not available
    }

    private void CancelRemove_Click(object sender, RoutedEventArgs e) => Show(RemovePanel, false);

    private void ConfirmStop_Click(object sender, RoutedEventArgs e) => _links.StopUsing(Phone.Id);
    private void CancelStop_Click(object sender, RoutedEventArgs e) => Show(StopPanel, false);
}

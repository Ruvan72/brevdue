using Brevdue.Data;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.AppNotifications;
using Windows.System;

namespace Brevdue.App;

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
        Battery.Set(Link?.Battery);
        foreach (var part in new UIElement[] { MessagesRow, ContactsRow, RepairItem, StopItem }) Show(part, Link is not null);
        if (Link is null)
        {
            Show(GroupsRow, false);
            Show(RepairPanel, false);
            AccessText.Text = Strings.Get(phone.InUse ? "PhoneCard.LookingForPhone" : "PhoneCard.NoLongerUsed");
            return;
        }
        var (state, contacts, iPhone) = (Link.State, Link.Sync.Contacts, Link.Phone.IsIPhone);
        (var mark, MessagesText.Text) = state switch
        {
            LinkState.Connected => (StepState.Done, Strings.Get("PhoneCard.Messages")),
            LinkState.AccessMissing => (StepState.Problem, Strings.Get(iPhone ? "PhoneCard.MessagesTurnOnNotifications" : "PhoneCard.MessagesAllowAccess")),
            LinkState.PhoneNotFound => (StepState.Problem, Strings.Get("PhoneCard.MessagesPairAgain")),
            LinkState.OutOfReach or LinkState.Disconnected => (StepState.Problem, Strings.Get("PhoneCard.MessagesNoContact")),
            LinkState.Busy => (StepState.Problem, Strings.Get("PhoneCard.MessagesBusy")),
            LinkState.BluetoothOff or LinkState.BluetoothMissing => (StepState.Waiting, Strings.Get("PhoneCard.Messages")),
            _ => (StepState.Working, Strings.Get("PhoneCard.MessagesConnecting"))
        };
        MessagesMark.Set(mark);
        (mark, ContactsText.Text) = state != LinkState.Connected ? (StepState.Waiting, Strings.Get("PhoneCard.Contacts")) : contacts switch
        {
            ContactsState.Ready => (StepState.Done, Strings.Get("PhoneCard.Contacts")),
            ContactsState.AccessMissing => (StepState.Problem, Strings.Get(iPhone ? "PhoneCard.ContactsTurnOnSync" : "PhoneCard.ContactsAllowAccess")),
            ContactsState.Failed => (StepState.Problem, Strings.Get("PhoneCard.ContactsFailed")),
            _ => (StepState.Working, Strings.Get("PhoneCard.ContactsLoading"))
        };
        ContactsMark.Set(mark);
        Show(GroupsRow, iPhone && state == LinkState.Connected);
        GroupsMark.Set(Link.KnowsGroups ? StepState.Done : StepState.Waiting);
        GroupsText.Text = Strings.Get(Link.KnowsGroups ? "PhoneCard.GroupMessages" : "PhoneCard.GroupMessagesWaiting");
        ShowRepair(state, iPhone);
        var away = state is LinkState.OutOfReach or LinkState.Disconnected;
        AccessText.Text = Strings.Get(away ? "PhoneCard.NoContactHelp" : iPhone ? "PhoneCard.AccessHelpIPhone" : "PhoneCard.AccessHelpAndroid");
        Show(AccessText, (away && !_repairAsked) || state is LinkState.AccessMissing or LinkState.Connecting || (state == LinkState.Connected && contacts is ContactsState.AccessMissing or ContactsState.Failed));
    }

    private void ShowRepair(LinkState state, bool iPhone)
    {
        if (state == LinkState.Connected && !_wasConnected) _repairAsked = false; // it worked
        _wasConnected = state == LinkState.Connected;
        var gone = state == LinkState.PhoneNotFound;
        RepairText.Text = Strings.Get(gone ? "PhoneCard.PairingBroken" : "PhoneCard.MessagesStay");
        RepairStep1.Text = Strings.Get(iPhone ? "PhoneCard.RepairStep1IPhone" : "PhoneCard.RepairStep1Android");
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
        RemoveText.Text = Strings.Format(Phone.IsIPhone ? "PhoneCard.RemoveWarningIPhone" : "PhoneCard.RemoveWarning", Phone.Name);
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

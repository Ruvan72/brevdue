using iPhoneLink.Data;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace iPhoneLink.App;

/// <summary>One phone in the setup guide: how far it is, what is missing, and its name.</summary>
public sealed partial class PhoneCard : UserControl
{
    private readonly PhoneLinks _links;

    public PhoneCard(PhoneLinks links, PhoneLink link)
    {
        (_links, Link) = (links, link);
        InitializeComponent();
        Update();
    }

    public PhoneLink Link { get; }

    public static bool IsReady(PhoneLink link) => link.State == LinkState.Connected && link.Sync.Contacts == ContactsState.Ready;

    public void Update()
    {
        NameText.Text = Link.Name;
        var (state, contacts, iPhone) = (Link.State, Link.Sync.Contacts, Link.Phone.IsIPhone);
        (var mark, MessagesText.Text) = state switch
        {
            LinkState.Connected => (StepState.Done, "Beskeder"),
            LinkState.AccessMissing => (StepState.Problem, iPhone ? "Beskeder: slå Vis notifikationer til" : "Beskeder: giv adgang på telefonen"),
            LinkState.PhoneNotFound => (StepState.Problem, "Beskeder: telefonen er ikke parret længere"),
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
        AccessText.Text = iPhone
            ? "Gå til Indstillinger > Bluetooth på iPhonen, og tryk på (i) ud for denne pc. Slå Vis notifikationer og Synkroniser kontakter til. Kan du ikke se dem, så gå tilbage, og åbn siden igen."
            : "Sig ja, hvis telefonen spørger om adgang til beskeder og kontakter. Ellers åbn Bluetooth på telefonen, vælg denne pc, og slå begge dele til.";
        Show(AccessText, state is LinkState.AccessMissing or LinkState.Connecting || (state == LinkState.Connected && contacts is ContactsState.AccessMissing or ContactsState.Failed));
    }

    private static void Show(UIElement element, bool visible) => element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        NameBox.Text = Link.Name;
        Show(StopPanel, false);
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
        if (NameBox.Text.Trim() is { Length: > 0 } name) _links.Rename(Link.Id, name);
        Show(RenamePanel, false);
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        Show(RenamePanel, false);
        Show(StopPanel, true);
    }

    private void ConfirmStop_Click(object sender, RoutedEventArgs e) => _links.StopUsing(Link.Id);
    private void CancelStop_Click(object sender, RoutedEventArgs e) => Show(StopPanel, false);
}

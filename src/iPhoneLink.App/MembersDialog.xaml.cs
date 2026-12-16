using System.Collections.ObjectModel;
using iPhoneLink.Data;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace iPhoneLink.App;

/// <summary>Lets the user say who is in a group when an iPhone does not tell, or correct it.</summary>
public sealed partial class MembersDialog : ContentDialog
{
    private readonly MessageStore _store;
    private readonly int _phone;
    private readonly int? _size; // as many as the phone says there are, apart from the user
    private readonly ObservableCollection<ContactSuggestion> _members = [];

    public MembersDialog(MessageStore store, int phone, string address)
    {
        (_store, _phone) = (store, phone);
        InitializeComponent();
        var unknown = GroupAddress.IsUnknown(address);
        _size = unknown ? GroupAddress.SizeOf(address) : null;
        var names = GroupAddress.NamesOf(address);
        IntroText.Text = "Vælg alle andre end dig selv. Det, du skriver i gruppen, bliver sendt til dem, der står her."
            + (names.Count > 0 ? $"\n\niPhonen viser: {string.Join(", ", names)}" : "");
        MemberList.ItemsSource = _members;
        // Those who are known already: the members, or the people who have written and the names that have a single number.
        foreach (var member in unknown ? store.GetSenders(store.KeyFor(phone, address)).Concat(names.Select(n => store.FindNumber(phone, n)).OfType<string>()) : GroupAddress.MembersOf(address))
            Add(member);
        ShowCount();
    }

    public IReadOnlyList<string> Members => [.. _members.Select(m => m.Number)];

    private void Add(string number)
    {
        if (PhoneAddress.CanReply(number) && _members.All(m => _store.KeyFor(_phone, m.Number) != _store.KeyFor(_phone, number)))
            _members.Add(new(_store.GetTitle(_phone, number), number));
    }

    private void ShowCount()
    {
        var missing = (_size ?? Math.Max(2, _members.Count)) - _members.Count;
        IsPrimaryButtonEnabled = missing == 0;
        CountText.Text = missing switch
        {
            0 => "",
            > 0 when _size is null => "En gruppe har mindst to andre end dig.",
            1 => "Du mangler at tilføje 1 person.",
            > 0 => $"Du mangler at tilføje {missing} personer.",
            _ => $"iPhonen viser kun {_size} andre end dig. Fjern {-missing}."
        };
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ContactSuggestion member }) _members.Remove(member);
        ShowCount();
    }

    private void AddBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) sender.ItemsSource = ContactSuggestion.Find(_store, _phone, sender.Text);
    }

    private void AddBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (ContactSuggestion.Choose(_store, _phone, args) is not { } number)
        {
            sender.ItemsSource = ContactSuggestion.Find(_store, _phone, args.QueryText);
            sender.IsSuggestionListOpen = true;
            return;
        }
        Add(number);
        sender.Text = "";
        ShowCount();
    }
}

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows.Input;
using H.NotifyIcon;
using Brevdue.Bluetooth;
using Brevdue.Data;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Brevdue.App;

/// <summary>The uninstaller also asks the app to quit, and then nothing must be installed.</summary>
/// <summary>What happens when the app closes. Restart only starts it again, for example in another language.</summary>
public enum UpdateAtExit { No, Yes, AndRestart, Restart }

public sealed partial class MainWindow : Window
{
    private readonly MessageStore _store;
    private readonly PhoneLinks _links;
    private readonly Updater _updater;
    private readonly ObservableCollection<ConversationItem> _conversations = [];
    private readonly ObservableCollection<MessageItem> _messages = [];
    private readonly TaskbarIcon _tray;
    private bool _canNotify; // false until Windows has accepted the app's own notifications
    private string? _notifyError;
    private Action? _simpleClicked;
    private readonly TaskbarButton _taskbarButton;
    private readonly string _iconFile = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
    private System.Drawing.Icon? _trayIcon;
    private string? _address; // recipient of the open conversation
    private int _phone; // the phone it belongs to
    private int _filter; // only conversations on this phone; 0 is all
    private readonly Dictionary<int, (SelectorBarItem Item, InfoBadge Badge)> _filterItems = [];
    private IReadOnlyList<Phone> _senders = []; // what can be chosen for a new message
    private readonly ObservableCollection<ContactSuggestion> _recipients = []; // of a new message: two or more make a group
    private IReadOnlyDictionary<int, Phone> _phones = new Dictionary<int, Phone>(); // also those no longer in use
    private string? _key;
    private bool _updatingFilter;
    private bool _updatingList, _active, _quitting, _dragging, _dialogOpen, _setupOffered, _contactsHelpClosed, _maximizeWhenShown;
    private double _widthBeforeDrag;
    private Border? _visiblePin;
    private int _refreshPending, _unread;
    private readonly Lock _draftLock = new(), _draftWrite = new();
    private (int Phone, string Address, string Text)? _pendingDraft;
    private bool _writingDrafts;
    private WindowPlacement? _placement;
    private readonly DispatcherTimer _savePlacement = new() { Interval = TimeSpan.FromMilliseconds(500) };

    private List<SearchHit> _hits = []; // of the search text in the open conversation
    private int _hit; // the one the user has come to
    private (string? Conversation, string Text) _searched;

    private PhoneLink? _helpPhone; // the one the banner is about

    public event Action<UpdateAtExit>? QuitRequested;

    internal MainWindow(MessageStore store, PhoneLinks links, Updater updater, bool demo)
    {
        (_store, _links, _updater) = (store, links, updater);
        InitializeComponent();
        ConversationList.ItemsSource = _conversations;
        MessageList.ItemsSource = _messages;

        AppWindow.SetIcon(_iconFile);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        // The window's own buttons must be readable on the app's background.
        void ShowTheme() => AppWindow.TitleBar.PreferredTheme = Root.ActualTheme == ElementTheme.Dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        Root.ActualThemeChanged += (_, _) => ShowTheme();
        ShowTheme();
        _placement = WindowPlacement.Parse(_store.GetMeta("window"));
        if (_placement?.Apply(AppWindow) == true) _maximizeWhenShown = _placement.Maximized;
        else
        {
            var scale = GetScale();
            AppWindow.Resize(new((int)(1040 * scale), (int)(720 * scale)));
        }
        if (double.TryParse(_store.GetMeta("textsize"), CultureInfo.InvariantCulture, out var size)) TextSizes.Current.Set(size);
        _ = double.TryParse(_store.GetMeta("panelwidth"), CultureInfo.InvariantCulture, out var panel);
        SidePanel.Current.Set(panel > 0 ? panel : SidePanel.DefaultWidth, _store.GetMeta("panelcompact") == "1");
        ApplyPanel();
        _savePlacement.Tick += (_, _) => SavePlacement();
        AppWindow.Changed += (_, e) =>
        {
            // Wait until dragging has stopped.
            if (!e.DidPositionChange && !e.DidSizeChange && !e.DidPresenterChange) return;
            _savePlacement.Stop();
            _savePlacement.Start();
        };
        Activated += (_, e) =>
        {
            _active = e.WindowActivationState != WindowActivationState.Deactivated;
            if (_active) Refresh(); // marks the open conversation as read
        };
        AppWindow.Closing += (_, e) =>
        {
            if (_quitting) return;
            e.Cancel = true; // keep receiving in the background
            _active = false;
            SavePlacement();
            AppWindow.Hide();
        };

        var autostart = new ToggleMenuFlyoutItem { Text = Strings.Get("Tray.Autostart"), IsChecked = Autostart.IsEnabled };
        // Does the opposite of what the menu showed, even if the setting has been changed in Windows since.
        autostart.Command = new Command(() => Autostart.IsEnabled = !autostart.IsChecked);
        void ShowAutostart() => autostart.IsChecked = Autostart.IsEnabled;
        Autostart.Changed += ShowAutostart;
        _tray = new TaskbarIcon
        {
            ToolTipText = "Brevdue",
            LeftClickCommand = new Command(ShowWindow),
            RightClickCommand = new Command(ShowAutostart), // runs just before the menu opens
            NoLeftClickDelay = true,
            ContextFlyout = new MenuFlyout
            {
                Items =
                {
                    new MenuFlyoutItem { Text = Strings.Get("Tray.Open"), Command = new Command(ShowWindow) },
                    new MenuFlyoutItem { Text = Strings.Get("Tray.SetUp"), Command = new Command(() => { ShowWindow(); ShowSetup(); }) },
                    autostart,
                    new MenuFlyoutItem { Text = Strings.Get("Tray.About"), Command = new Command(() => { ShowWindow(); ShowAbout(); }) },
                    new MenuFlyoutItem { Text = Strings.Get("Tray.Quit"), Command = new Command(() => Quit(UpdateAtExit.Yes)) }
                }
            }
        };
        _taskbarButton = new(WinRT.Interop.WindowNative.GetWindowHandle(this));
        // Wait until the tray icon has also reacted to a new taskbar.
        _taskbarButton.Created += () => DispatcherQueue.TryEnqueue(ShowUnread);
        ShowUnread();
        CreateTrayIcon();
        _tray.TrayIcon.MessageWindow.MouseEventReceived += (_, e) =>
        {
            if (e.MouseEvent == H.NotifyIcon.Core.MouseEvent.BalloonToolTipClicked) DispatcherQueue.TryEnqueue(() => _simpleClicked?.Invoke());
        };

        // Sync events arrive on background threads. None of them change the text in the composer.
        _links.DataChanged += QueueRefresh;
        _links.Changed += () => DispatcherQueue.TryEnqueue(ShowState);
        _updater.Ready += () => DispatcherQueue.TryEnqueue(ShowUpdate);
        _links.MessageArrived += (link, message) => DispatcherQueue.TryEnqueue(() => Notify(link, message));
        if (!demo) RegisterNotifications();

        Root.Loaded += (_, _) => { ConversationList.Focus(FocusState.Programmatic); OfferSetup(); }; // not the first button in the header
        ShowState();
        Refresh();
        if (demo && _conversations.Count > 0) OpenConversation(_conversations[0].Source);
        else CloseConversation();
    }

    /// <summary>The taskbar may not be ready yet when the app starts with Windows, so it keeps trying.</summary>
    private async void CreateTrayIcon()
    {
        while (!_quitting)
        {
            // Efficiency mode would give the whole app the lowest priority, also while the window is open.
            try { _tray.ForceCreate(enablesEfficiencyMode: false); return; }
            catch (InvalidOperationException) { await Task.Delay(TimeSpan.FromSeconds(3)); }
        }
    }

    /// <summary>Windows can refuse for a while, for example right after the user has signed in. Messages work without notifications, so it keeps trying.</summary>
    private async void RegisterNotifications()
    {
        var listening = false;
        for (var tries = 1; !_quitting; tries++)
        {
            try
            {
                if (!AppNotificationManager.IsSupported()) return; // started as administrator: Windows would drop them without saying so
                var manager = AppNotificationManager.Default;
                if (!listening) manager.NotificationInvoked += (_, e) => DispatcherQueue.TryEnqueue(() => OnNotification(e)); // must come before Register
                listening = true;
                manager.Register();
                (_canNotify, _notifyError) = (true, null);
                return;
            }
            catch (Exception e)
            {
                _notifyError = $"0x{e.HResult:X8}";
                if (tries == 1) App.LogError(e);
                await Task.Delay(TimeSpan.FromSeconds(tries < 10 ? 3 : 60));
            }
        }
    }

    public void ShowWindow()
    {
        if (_maximizeWhenShown && AppWindow.Presenter is OverlappedPresenter presenter) presenter.Maximize();
        _maximizeWhenShown = false;
        AppWindow.Show();
        this.SetForegroundWindow();
        Activate();
        OfferSetup();
    }

    public void Quit(UpdateAtExit update)
    {
        _quitting = true;
        SaveDraft();
        SavePlacement();
        _tray.Dispose();
        try { AppNotificationManager.Default.Unregister(); } catch (Exception) { /* not registered in demo mode */ }
        QuitRequested?.Invoke(update);
    }

    private void SavePlacement()
    {
        _savePlacement.Stop();
        var placement = WindowPlacement.Read(AppWindow, _placement);
        if (placement is null || placement == _placement) return;
        _placement = placement;
        _store.SetMeta("window", placement.ToJson());
    }

    // ---- Left panel ----

    private void ApplyPanel()
    {
        SideColumn.Width = new(SidePanel.Current.Width);
        ToggleButton.HorizontalAlignment = SidePanel.Current.IsCompact ? HorizontalAlignment.Center : HorizontalAlignment.Right;
    }

    private void SavePanel()
    {
        _store.SetMeta("panelwidth", SidePanel.Current.ExpandedWidth.ToString(CultureInfo.InvariantCulture));
        _store.SetMeta("panelcompact", SidePanel.Current.IsCompact ? "1" : "0");
    }

    private void TogglePanel()
    {
        if (!SidePanel.Current.IsCompact) ShowEveryone();
        SidePanel.Current.Set(SidePanel.Current.ExpandedWidth, !SidePanel.Current.IsCompact);
        ApplyPanel();
        SavePanel();
    }

    /// <summary>A hidden search box or choice of phone must not keep filtering the list.</summary>
    private void ShowEveryone()
    {
        if (SearchBox.Text != "") SearchBox.Text = "";
        if (_filter != 0) FilterBar.SelectedItem = FilterBar.Items[0];
    }

    private void TogglePanel_Click(object sender, RoutedEventArgs e) => TogglePanel();
    private void Splitter_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => TogglePanel();

    private void Splitter_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _widthBeforeDrag = SidePanel.Current.ExpandedWidth;
        _dragging = Splitter.CapturePointer(e.Pointer);
    }

    private void Splitter_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        // Leave room for the conversation.
        SidePanel.Current.DragTo(Math.Min(e.GetCurrentPoint(Root).Position.X, Root.ActualWidth - 360), _widthBeforeDrag);
        if (SidePanel.Current.IsCompact) ShowEveryone();
        ApplyPanel();
    }

    private void Splitter_PointerReleased(object sender, PointerRoutedEventArgs e) => Splitter.ReleasePointerCapture(e.Pointer);

    private void Splitter_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_dragging) SavePanel();
        _dragging = false;
    }

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // AltGr counts as Ctrl+Alt and is used for typing characters, so Alt must not be down.
        if (!IsDown(VirtualKey.Control) || IsDown(VirtualKey.Menu)) return;
        const int oemPlus = 187, oemMinus = 189;
        double? size = (int)e.Key switch
        {
            oemPlus or (int)VirtualKey.Add => TextSizes.Current.Body + 1,
            oemMinus or (int)VirtualKey.Subtract => TextSizes.Current.Body - 1,
            (int)VirtualKey.Number0 or (int)VirtualKey.NumberPad0 => TextSizes.Default,
            _ => null
        };
        if (size is null) return;
        e.Handled = true;
        TextSizes.Current.Set(size.Value);
        _store.SetMeta("textsize", TextSizes.Current.Body.ToString(CultureInfo.InvariantCulture));
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    // ---- Lists ----

    private void QueueRefresh()
    {
        // Many changes in a row give a single refresh.
        if (Interlocked.Exchange(ref _refreshPending, 1) == 0)
            DispatcherQueue.TryEnqueue(() =>
            {
                Interlocked.Exchange(ref _refreshPending, 0);
                Refresh();
            });
    }

    private void Refresh()
    {
        if (_address is not null && _store.GetPhones().All(p => p.Id != _store.Resolve(_phone)))
        {
            _address = null; // the phone was removed, so the text must not be saved again
            Header.Visibility = Visibility.Collapsed;
            CloseConversation();
            return;
        }
        if (_address is not null)
        {
            // Learning the country from the contacts can change the key.
            _phone = _store.Resolve(_phone);
            if (_store.CurrentAddress(_phone, _address) != _address)
            {
                OpenConversation(_phone, _address); // the members of the group have become known
                return;
            }
            _key = _store.KeyFor(_phone, _address);
            if (_active && _store.MarkRead(_key)) _links.Find(_phone)?.Sync.Wake();
            HeaderTitle.Text = _store.GetTitle(_phone, _address);
            HeaderPicture.IsGroup = GroupAddress.IsGroup(_address);
            HeaderPicture.DisplayName = ConversationItem.InitialsOf(HeaderTitle.Text);
            HeaderPicture.ProfilePicture = ConversationItem.PhotoOf(_key, _store.GetPhoto(_key));
        }

        ShowPhones();
        ShowUnreadByPhone();
        var items = _store.GetConversations(SearchBox.Text, _filter).Select(c => new ConversationItem(c, PhoneLabel(c.Phone))).ToList();
        _updatingList = true;
        Merge(_conversations, items, (a, b) => a.Key == b.Key, (a, b) => a.SameAs(b));
        ConversationList.SelectedItem = _conversations.FirstOrDefault(c => c.Key == _key);
        foreach (var person in _conversations) person.SetSelected(person.Key == _key);
        _updatingList = false;
        if (_store.CountUnread() != _unread) ShowUnread();

        var search = SearchBox.Text.Trim();
        var shown = Reactions.Fold(_key is null ? [] : _store.GetMessages(_key, search));
        var canSend = _links.Find(_phone) is not null;
        var messages = shown.Select((m, i) => new MessageItem(m, i > 0 ? shown[i - 1].Message : null, canSend, NameOf)).ToList();
        var lastId = _messages.LastOrDefault()?.Id;
        Merge(_messages, messages, (a, b) => a.Id == b.Id, (a, b) => a.Update(b));
        // A new message from the other person must not move the user away from the hit they are looking at.
        if (_messages.Count > 0 && _messages[^1].Id != lastId && (_hits.Count == 0 || _messages[^1].Source.IsOutgoing))
            MessageList.ScrollIntoView(_messages[^1]);
        FindHits(search);
        EmptyText.Visibility = _address is null && NewHeader.Visibility == Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Who sent a message in the open conversation.</summary>
    private string NameOf(StoredMessage message) =>
        message.IsOutgoing ? Strings.Get("MessageItem.You") : message.Sender is { } sender ? message.Name ?? Display.Address(sender) : HeaderTitle.Text;

    /// <summary>Changes only what differs, so scrolling and selection stay put. An item that cannot show the change itself is replaced.</summary>
    private static void Merge<T>(ObservableCollection<T> target, List<T> source, Func<T, T, bool> sameItem, Func<T, T, bool> upToDate)
    {
        for (var i = 0; i < source.Count; i++)
        {
            var found = -1;
            for (var j = i; j < target.Count && found < 0; j++)
                if (sameItem(target[j], source[i])) found = j;
            if (found < 0) target.Insert(i, source[i]);
            else
            {
                if (found != i) target.Move(found, i);
                if (!upToDate(target[i], source[i])) target[i] = source[i];
            }
        }
        while (target.Count > source.Count) target.RemoveAt(target.Count - 1);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => Refresh();

    private void ConversationList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingList && ConversationList.SelectedItem is ConversationItem item && item.Key != _key)
            OpenConversation(item.Source);
    }

    // ---- Several phones ----

    /// <summary>With a single phone there is nothing to tell apart, so it is not mentioned.</summary>
    private Phone? PhoneLabel(int phone) => _phones.Count > 1 ? _phones.GetValueOrDefault(phone) : null;

    private void ShowPhones()
    {
        var phones = _store.GetPhones();
        if (!phones.SequenceEqual(_phones.Values))
        {
            _phones = phones.ToDictionary(p => p.Id);
            // The first phone can have been taken over by another. With only one phone there is no choice to show.
            _filter = phones.Count > 1 && _phones.ContainsKey(_store.Resolve(_filter)) ? _store.Resolve(_filter) : 0;
            _updatingFilter = true;
            FilterBar.Items.Clear();
            _filterItems.Clear();
            foreach (var (id, name) in phones.Select(p => (p.Id, p.Name)).Prepend((0, Strings.Get("MainWindow.AllPhones"))))
            {
                var badge = new InfoBadge { VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
                var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new(12, 10, 12, 10), Children = { new TextBlock { Text = name }, badge } };
                var item = new SelectorBarItem { Child = content, Tag = id, IsSelected = id == _filter };
                _filterItems[id] = (item, badge);
                FilterBar.Items.Add(item);
            }
            _updatingFilter = false;
            FilterRow.Visibility = phones.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        var label = _address is null ? null : PhoneLabel(_phone);
        HeaderPhone.Visibility = label is null ? Visibility.Collapsed : Visibility.Visible;
        if (label is null) return;
        HeaderPhone.Background = ConversationItem.PhoneBrushOf(label.Id);
        HeaderPhoneName.Text = label.Name;
    }

    /// <summary>On each phone's name, so unread messages are noticed while only another phone is shown.</summary>
    private void ShowUnreadByPhone()
    {
        var counts = _store.CountUnreadByPhone();
        foreach (var (id, (item, badge)) in _filterItems)
        {
            var count = counts.GetValueOrDefault(id);
            badge.Value = count;
            badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var name = id == 0 ? Strings.Get("MainWindow.AllPhones") : _phones[id].Name;
            AutomationProperties.SetName(item, count > 0 ? Strings.Format("MainWindow.PhoneUnread", name, count) : name);
        }
    }

    private void FilterBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_updatingFilter || sender.SelectedItem?.Tag is not int phone || phone == _filter) return;
        _filter = phone;
        Refresh();
    }

    // ---- Search hits in the conversation ----

    private void FindHits(string search)
    {
        var current = _hits.ElementAtOrDefault(_hit);
        var isNew = _searched != (_key, search);
        _searched = (_key, search);
        _hits = MessageSearch.Find(_messages, search);
        _hit = isNew || current is null ? -1 : _hits.IndexOf(current);
        if (_hit < 0) _hit = Math.Max(0, _hits.Count - 1); // start with the newest, where the conversation is open
        ShowHits();
        if (isNew) ScrollToHit();
    }

    private void PreviousHit_Click(object sender, RoutedEventArgs e) => GoToHit(_hit - 1);
    private void NextHit_Click(object sender, RoutedEventArgs e) => GoToHit(_hit + 1);

    private void GoToHit(int hit)
    {
        if (_hits.Count == 0) return;
        _hit = (hit + _hits.Count) % _hits.Count; // starts over at either end
        ShowHits();
        ScrollToHit();
    }

    private void ShowHits()
    {
        HitBar.Visibility = _hits.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HitText.Text = _hits.Count > 0 ? Strings.Format("MainWindow.HitCount", _hit + 1, _hits.Count) : "";
        // Messages outside the screen are marked when they are scrolled into view.
        foreach (var row in MessageList.ItemsPanelRoot?.Children.OfType<ListViewItem>() ?? [])
            if (MessageList.ItemFromContainer(row) is MessageItem message) MarkHits(row, message);
    }

    private void ScrollToHit()
    {
        if (_hits.ElementAtOrDefault(_hit) is not { } hit) return;
        var message = _messages.First(m => m.Id == hit.MessageId);
        MessageList.ScrollIntoView(message);
        MessageList.UpdateLayout(); // creates the row, if it was far away
        if (MessageList.ContainerFromItem(message) is not ListViewItem row || TextOf(row) is not { } text) return;
        // A message can be taller than the window, so go to the line with the hit.
        var options = new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.5 };
        if (text.ContentStart.GetPositionAtOffset(hit.Start, LogicalDirection.Forward) is { } position)
            options.TargetRect = position.GetCharacterRect(LogicalDirection.Forward);
        text.StartBringIntoView(options);
    }

    private void MessageList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.Item is MessageItem message) MarkHits(args.ItemContainer, message);
    }

    private void MarkHits(SelectorItem row, MessageItem message)
    {
        if (TextOf(row) is not { } text) return;
        text.TextHighlighters.Clear();
        var current = _hits.ElementAtOrDefault(_hit);
        foreach (var hit in _hits.Where(h => h.MessageId == message.Id))
            text.TextHighlighters.Add(new TextHighlighter
            {
                Background = new SolidColorBrush(hit == current ? Colors.Orange : Colors.Yellow),
                Foreground = new SolidColorBrush(Colors.Black),
                Ranges = { new TextRange(hit.Start, hit.Length) }
            });
    }

    private static TextBlock? TextOf(SelectorItem row) => (row.ContentTemplateRoot as FrameworkElement)?.FindName("MessageText") as TextBlock;

    // ---- Reacting to a message ----

    private static readonly string[] QuickReactions = ["❤️", "👍", "👎", "😂", "‼️", "❓"];

    /// <summary>
    /// The menu of a message, from a right-click or the menu key. A message from someone else can be reacted to, sent as a text that
    /// phones understand as a reaction. It takes the place of the text's own menu, so it also copies.
    /// </summary>
    private void MessageMenu_Opening(object sender, object e)
    {
        if (sender is not Flyout { Target: FrameworkElement { DataContext: MessageItem message } target } flyout) return;
        var text = target as TextBlock ?? (target as Border)?.Child as TextBlock;
        var panel = new StackPanel { Spacing = 4 };
        if (CanReactTo(message))
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            foreach (var emoji in QuickReactions)
            {
                var given = emoji == message.OwnReaction; // chosen again, it is taken away
                var button = new Button
                {
                    Content = emoji, FontSize = 20, Padding = new Thickness(8, 4, 8, 4), IsEnabled = IsConnected,
                    Style = (Style)Application.Current.Resources[given ? "AccentButtonStyle" : "QuietButton"]
                };
                var name = Strings.Format(given ? "MainWindow.Unreact" : "MainWindow.React", emoji);
                AutomationProperties.SetName(button, name);
                ToolTipService.SetToolTip(button, name);
                button.Click += (_, _) =>
                {
                    flyout.Hide();
                    React(message, emoji);
                };
                row.Children.Add(button);
            }
            panel.Children.Add(row);
        }
        var copy = new Button { Content = Strings.Get("MainWindow.CopyText"), Style = (Style)Application.Current.Resources["QuietButton"], HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        copy.Click += (_, _) =>
        {
            flyout.Hide();
            var data = new DataPackage();
            data.SetText(text is { SelectedText.Length: > 0 } ? text.SelectedText : message.Text);
            Clipboard.SetContent(data);
        };
        panel.Children.Add(copy);
        if (message.Source.Status != MessageStatus.Sending) // that one goes out anyway
        {
            var delete = new Button { Content = Strings.Get("MainWindow.DeleteMessage"), Style = (Style)Application.Current.Resources["QuietButton"], HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
            delete.Click += (_, _) =>
            {
                flyout.Hide();
                ConfirmDelete(message);
            };
            panel.Children.Add(delete);
        }
        flyout.Content = panel;
    }

    /// <summary>Asks first, as a deleted message cannot be fetched again.</summary>
    private void ConfirmDelete(MessageItem message)
    {
        var dialog = new ContentDialog
        {
            Title = Strings.Get("MainWindow.DeleteMessage"),
            Content = new TextBlock { Text = Strings.Get("MainWindow.DeleteWarning"), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Strings.Get("MainWindow.Delete"),
            CloseButtonText = Strings.Get("MainWindow.Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        dialog.PrimaryButtonClick += (_, _) =>
        {
            _store.DeleteMessage(message.Id);
            Refresh();
        };
        ShowDialog(dialog);
    }

    /// <summary>Only a text from someone else, in a conversation that can be written to. A picture cannot be quoted.</summary>
    private bool CanReactTo(MessageItem message) =>
        !message.Source.IsOutgoing && _address is not null && PhoneAddress.CanReply(_address) && !GroupAddress.IsUnknown(_address)
        && message.Source.Text.Trim() != "" && Display.Text(message.Source.Text) == message.Source.Text;

    private void React(MessageItem message, string emoji)
    {
        if (!CanReactTo(message) || !IsConnected) return;
        var text = Strings.Format(emoji == message.OwnReaction ? "Reaction.Remove" : "Reaction.Add", emoji, Reactions.Quote(message.Source.Text));
        _links.Find(_phone)!.Sync.Send(_address!, text);
    }

    // ---- Pinned people ----

    private void Person_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        HidePin(); // a row that was moved by a refresh may not have reported that the mouse left it
        if (SidePanel.Current.IsCompact) return; // it would cover the picture
        _visiblePin = ((Grid)sender).Children.OfType<Border>().Single();
        _visiblePin.Visibility = Visibility.Visible;
    }

    private void Person_PointerExited(object sender, PointerRoutedEventArgs e) => HidePin();

    private void HidePin()
    {
        if (_visiblePin is not null) _visiblePin.Visibility = Visibility.Collapsed;
        _visiblePin = null;
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: Conversation person }) TogglePin(person.Phone, person.Address, person.Pinned);
    }

    private void TogglePin(int phone, string address, bool pinned)
    {
        HidePin(); // the row is about to move away from the mouse
        _store.SetPinned(phone, address, !pinned);
        Refresh();
    }

    /// <summary>Right-click, long press or the menu key on a person.</summary>
    private void ConversationList_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        var element = e.OriginalSource as DependencyObject;
        while (element is not null and not ListViewItem) element = VisualTreeHelper.GetParent(element);
        if (element is not ListViewItem row || ConversationList.ItemFromContainer(row) is not ConversationItem item) return;
        e.Handled = true;
        var entry = new MenuFlyoutItem { Text = item.PinText, Icon = new FontIcon { Glyph = item.PinGlyph } };
        entry.Click += (_, _) => TogglePin(item.Source.Phone, item.Source.Address, item.Source.Pinned);
        var delete = new MenuFlyoutItem { Text = Strings.Get("MainWindow.DeleteConversation"), Icon = new FontIcon { Glyph = "\uE74D" } };
        delete.Click += (_, _) => ConfirmDelete(item);
        var menu = new MenuFlyout { Items = { entry, delete } };
        if (e.TryGetPosition(row, out var position)) menu.ShowAt(row, position);
        else menu.ShowAt(row); // opened from the keyboard
    }

    /// <summary>Everything from a person, such as spam. Asks first, as it cannot be fetched again.</summary>
    private void ConfirmDelete(ConversationItem item)
    {
        var dialog = new ContentDialog
        {
            Title = Strings.Get("MainWindow.DeleteConversation"),
            Content = new TextBlock { Text = Strings.Format("MainWindow.DeleteConversationWarning", item.Source.Title), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Strings.Get("MainWindow.Delete"),
            CloseButtonText = Strings.Get("MainWindow.Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        dialog.PrimaryButtonClick += (_, _) =>
        {
            if (item.Key == _key)
            {
                Composer.Text = ""; // otherwise it would be saved as a draft again
                CloseConversation();
            }
            _store.DeleteConversation(item.Key);
            Refresh();
        };
        ShowDialog(dialog);
    }

    // ---- Menu of the open conversation ----

    private void HeaderMenu_Opening(object sender, object e)
    {
        var pinned = _key is not null && _store.IsPinned(_key);
        (HeaderPin.Text, HeaderPinIcon.Glyph) = (ConversationItem.PinTextOf(pinned), ConversationItem.PinGlyphOf(pinned));
        if (_address is null) return;
        HeaderMembers.Visibility = _store.CanSetMembers(_phone, _address) ? Visibility.Visible : Visibility.Collapsed;
        HeaderCopy.Text = GroupAddress.IsGroup(_address) ? Strings.Get("MainWindow.CopyNumbers") : Strings.Get("MainWindow.CopyNumber");
        HeaderCopy.Visibility = GroupAddress.IsUnknown(_address) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void HeaderPin_Click(object sender, RoutedEventArgs e)
    {
        if (_address is not null && _key is not null) TogglePin(_phone, _address, _store.IsPinned(_key));
    }

    private void CopyAddress_Click(object sender, RoutedEventArgs e)
    {
        if (_address is null) return;
        var data = new DataPackage();
        data.SetText(GroupAddress.IsGroup(_address) ? string.Join(", ", GroupAddress.MembersOf(_address)) : _address);
        Clipboard.SetContent(data);
    }

    /// <summary>Nothing is sent to a group before the user has said who is in it, if the phone does not tell.</summary>
    private void Members_Click(object sender, RoutedEventArgs e)
    {
        if (_address is null) return;
        var (phone, address) = (_phone, _address);
        var dialog = new MembersDialog(_store, phone, address);
        dialog.PrimaryButtonClick += (_, _) =>
        {
            SaveDraft();
            var current = _store.SetMembers(phone, _store.CurrentAddress(phone, address), dialog.Members);
            if (_phone == phone && _address == address) OpenConversation(phone, current, draftIsSaved: true);
            else Refresh();
        };
        ShowDialog(dialog);
    }

    // ---- Conversation and drafts ----

    private void OpenConversation(Conversation conversation) => OpenConversation(conversation.Phone, conversation.Address);

    /// <param name="starting">For a new message: the recipients stay visible, so more can be added.</param>
    private void OpenConversation(int phone, string address, bool draftIsSaved = false, bool starting = false)
    {
        if (!draftIsSaved) SaveDraft(); // of the conversation being left
        address = _store.CurrentAddress(phone, address);
        (_phone, _address) = (phone, address);
        _key = _store.KeyFor(phone, address);
        _messages.Clear();
        (_hits, _searched) = ([], default);
        Composer.Text = _store.GetDraft(_key);
        Composer.Select(Composer.Text.Length, 0);
        HeaderAddress.Text = !GroupAddress.IsGroup(address) ? address
            : GroupAddress.IsUnknown(address) ? Strings.Get("MainWindow.NoMembersYet") : GroupAddress.TitleOfSize(GroupAddress.MembersOf(address).Count + 1);
        if (!starting)
        {
            Header.Visibility = Visibility.Visible;
            NewHeader.Visibility = Visibility.Collapsed;
        }
        ShowState(); // about this phone
        Refresh();
        if (!starting && Composer.IsEnabled) Composer.Focus(FocusState.Programmatic);
    }

    private void CloseConversation()
    {
        SaveDraft();
        (_address, _key) = (null, null);
        _hits = [];
        Composer.Text = "";
        UpdateComposer();
        HeaderTitle.Text = HeaderAddress.Text = "";
        Refresh();
    }

    private bool IsConnected => _address is not null && _links.Find(_phone)?.State == LinkState.Connected;

    /// <summary>Without contact the text stays visible and can be copied, but not changed or sent.</summary>
    private void UpdateComposer()
    {
        var connected = _address is null || IsConnected;
        var canReply = _address is not null && PhoneAddress.CanReply(_address);
        Composer.IsEnabled = canReply;
        Composer.IsReadOnly = !connected;
        Composer.Opacity = connected ? 1 : 0.6;
        SendButton.IsEnabled = canReply && connected;
        var unknown = _address is not null && GroupAddress.IsUnknown(_address);
        OutsideGroupText.Visibility = canReply && GroupAddress.IsGroup(_address!) && _links.Find(_phone) is { Phone.IsIPhone: false } ? Visibility.Visible : Visibility.Collapsed;
        MembersBar.Visibility = unknown ? Visibility.Visible : Visibility.Collapsed;
        Composer.Visibility = SendButton.Visibility = unknown ? Visibility.Collapsed : Visibility.Visible;
        Composer.PlaceholderText = _address is not null && !canReply ? Strings.Get("MainWindow.CannotReply")
            : connected ? Strings.Get("MainWindow.Composer") : _links.Find(_phone) is { } link ? Strings.Format("MainWindow.WriteWhenConnected", link.Name)
            : _store.GetPhones().Any(p => p.Id == _phone && p.InUse) ? Strings.Get("MainWindow.WriteWhenFound") : Strings.Get("MainWindow.PhoneNotInUse");
    }

    /// <summary>Writes the draft at once, after any keystroke that is still on its way to the database.</summary>
    private void SaveDraft()
    {
        lock (_draftWrite)
        {
            WritePendingDraft();
            if (_address is not null) _store.SaveDraft(_phone, _address, Composer.Text.Replace('\r', '\n'));
        }
    }

    // Saved at every keystroke, so neither a lost link nor a crash can cost the user any text.
    // Written on another thread, so typing never waits while the phones are using the database.
    private void Composer_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_address is null) return;
        lock (_draftLock)
        {
            _pendingDraft = (_phone, _address, Composer.Text.Replace('\r', '\n'));
            if (_writingDrafts) return;
            _writingDrafts = true;
        }
        _ = Task.Run(WriteDrafts);
    }

    private void WriteDrafts()
    {
        while (true)
            lock (_draftWrite)
            {
                lock (_draftLock)
                    if (_pendingDraft is null)
                    {
                        _writingDrafts = false;
                        return;
                    }
                try { WritePendingDraft(); }
                catch (Exception e) { App.LogError(e); } // the next keystroke tries again, and the window saves it when it closes
            }
    }

    /// <summary>Only called while _draftWrite is held, so an older text is never written after a newer one.</summary>
    private void WritePendingDraft()
    {
        (int Phone, string Address, string Text)? draft;
        lock (_draftLock) (draft, _pendingDraft) = (_pendingDraft, null);
        if (draft is { } d) _store.SaveDraft(d.Phone, d.Address, d.Text);
    }

    private void Composer_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        if (IsDown(VirtualKey.Shift)) return; // new line
        e.Handled = true;
        Send();
    }

    private void Send_Click(object sender, RoutedEventArgs e) => Send();

    private void Send()
    {
        var text = Composer.Text.Replace('\r', '\n').Trim();
        if (!IsConnected || _address is null || text.Length == 0 || !PhoneAddress.CanReply(_address)) return;
        _links.Find(_phone)!.Sync.Send(_address, text); // stored before the field is cleared
        Composer.Text = "";
        SaveDraft(); // at once, so the text cannot come back as a draft
        if (NewHeader.Visibility == Visibility.Visible) OpenConversation(_phone, _address, draftIsSaved: true); // the new message is now a conversation
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: long id }) _links.Find(_phone)?.Sync.Retry(id);
    }

    // ---- New message ----

    private void NewMessage_Click(object sender, RoutedEventArgs e)
    {
        RecipientBox.Text = "";
        RecipientBox.ItemsSource = null;
        _recipients.Clear();
        UpdateRecipients();
        Header.Visibility = Visibility.Collapsed;
        NewHeader.Visibility = Visibility.Visible;
        FromBox.SelectedItem = null;
        _senders = [];
        ShowSenders();
        CloseConversation();
        // The field was hidden until now and cannot take focus before it has been laid out and the click is finished.
        RecipientBox.UpdateLayout();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => RecipientBox.Focus(FocusState.Keyboard));
    }

    /// <summary>Phones can be added, renamed or removed while a new message is being started.</summary>
    private void ShowSenders()
    {
        var links = _links.All;
        var phones = links.Select(l => l.Phone).ToList();
        if (phones.SequenceEqual(_senders) && FromBox.SelectedItem is not null) return;
        _senders = phones;
        // Most likely the phone being looked at; otherwise one that can send right now.
        var selected = links.FirstOrDefault(l => l == FromBox.SelectedItem) ?? _links.Find(_filter) ?? _links.Find(_phone)
            ?? links.FirstOrDefault(l => l.State == LinkState.Connected) ?? links.FirstOrDefault();
        FromBox.ItemsSource = links.ToList(); // a new list, as a changed name is not noticed otherwise
        FromBox.SelectedItem = selected;
        FromBox.Visibility = links.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>A contact's number can be written differently for another phone.</summary>
    private void FromBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RecipientBox.ItemsSource = Suggest(RecipientBox.Text);
        if (_recipients.Count > 0 && NewHeader.Visibility == Visibility.Visible) ShowRecipients(); // the same people, from the other phone
    }

    private void RecipientBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) sender.ItemsSource = Suggest(sender.Text);
    }

    private void RecipientBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (FromBox.SelectedItem is not PhoneLink { Id: var phone }) { ShowSetup(); return; }
        if (args.ChosenSuggestion is null && args.QueryText.Trim().Length == 0)
        {
            if (_recipients.Count > 0 && Composer.IsEnabled) Composer.Focus(FocusState.Keyboard); // Enter in the empty field: done choosing
            return;
        }
        if (ContactSuggestion.Choose(_store, phone, args) is { } chosen)
        {
            if (!_recipients.Any(r => _store.KeyFor(phone, r.Number) == _store.KeyFor(phone, chosen.Number))) _recipients.Add(chosen);
            sender.Text = "";
            sender.ItemsSource = null;
            ShowRecipients();
        }
        else
        {
            sender.ItemsSource = Suggest(args.QueryText);
            sender.IsSuggestionListOpen = true;
        }
    }

    /// <summary>Backspace in the empty field removes the last one chosen.</summary>
    private void RecipientBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Back || RecipientBox.Text.Length > 0 || _recipients.Count == 0) return;
        e.Handled = true;
        _recipients.RemoveAt(_recipients.Count - 1);
        ShowRecipients();
    }

    private void RemoveRecipient_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string number } || _recipients.FirstOrDefault(r => r.Number == number) is not { } removed) return;
        _recipients.Remove(removed);
        ShowRecipients();
        RecipientBox.Focus(FocusState.Programmatic);
    }

    /// <summary>The conversation with those chosen so far is shown below, so earlier messages to the same people can be seen.</summary>
    private void ShowRecipients()
    {
        UpdateRecipients();
        if (FromBox.SelectedItem is not PhoneLink { Id: var phone }) return;
        if (_recipients.Count == 0) { CloseConversation(); return; } // what was written stays as a draft for the last one
        // What has been written so far goes along to the new recipients.
        var text = Composer.Text;
        if (_address is not null && text.Length > 0)
        {
            Composer.Text = "";
            SaveDraft();
        }
        var address = _recipients.Count == 1 ? _recipients[0].Number : GroupAddress.Of(_recipients.Select(r => r.Number));
        OpenConversation(phone, address, starting: true);
        if (text.Length > 0) Composer.Text = Composer.Text.Length == 0 ? text : text + "\n" + Composer.Text;
        Composer.Select(Composer.Text.Length, 0);
    }

    private void UpdateRecipients()
    {
        RecipientList.ItemsSource ??= _recipients;
        RecipientScroller.Visibility = _recipients.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RecipientBox.PlaceholderText = Strings.Get(_recipients.Count > 0 ? "MainWindow.AddRecipientHint" : "MainWindow.RecipientHint");
    }

    private List<ContactSuggestion> Suggest(string text) =>
        ContactSuggestion.Find(_store, (FromBox.SelectedItem as PhoneLink)?.Id ?? 0, text);

    // ---- Connection ----

    private void ShowState()
    {
        _phone = _store.Resolve(_phone); // the first phone can have been taken over by another
        if (NewHeader.Visibility == Visibility.Visible) ShowSenders();
        UpdateComposer();
        var links = _links.All;
        var connected = links.Count(l => l.State == LinkState.Connected);
        var problem = links.FirstOrDefault(l => l.State is not (LinkState.Connected or LinkState.Connecting)) ?? links.FirstOrDefault(l => l.State == LinkState.Connecting);
        StatusText.Text = links.Count == 0 ? (_links.IsSearching ? Strings.Get("MainWindow.Connecting") : Strings.Get("MainWindow.NoPhone"))
            : problem is not null ? Strings.Format("MainWindow.PhoneState", problem.Name, Describe(problem.State))
            : links.Count == 1 ? Strings.Format("MainWindow.ConnectedTo", links[0].Name) : Strings.Format("MainWindow.PhonesConnected", links.Count);
        ToolTipService.SetToolTip(StatusText, string.Join("\n", links.Select(l => Strings.Format("MainWindow.PhoneState", l.Name, Describe(l.State)))));
        StatusDot.Fill = new SolidColorBrush(connected > 0 && connected == links.Count ? Colors.SeaGreen
            : connected > 0 || _links.IsSearching || links.Any(l => l.State == LinkState.Connecting) ? Colors.Orange : Colors.OrangeRed);
        ShowToolTip();
        ShowBattery(links);
        ShowHelp(links, connected > 0);
        OfferSetup();
    }

    /// <summary>Beside the phone at the top. With several phones, the tooltip tells which level is whose.</summary>
    private void ShowBattery(IReadOnlyList<PhoneLink> links)
    {
        var known = links.Where(l => l.Battery is not null).ToList();
        var text = string.Join("\n", known.Select(l => BatteryLevel.Describe(l.Battery!.Value, l.Name)).Prepend(Strings.Get("MainWindow.SetUp")));
        if (text == AutomationProperties.GetName(SetupButton)) return; // nothing to redraw, which would also close an open tooltip
        BatteryPanel.Children.Clear();
        foreach (var link in known)
        {
            var level = new BatteryLevel();
            level.Set(link.Battery, link.Name);
            BatteryPanel.Children.Add(level);
        }
        BatteryPanel.Visibility = known.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(SetupButton, text);
        ToolTipService.SetToolTip(SetupButton, text);
    }

    private static string Describe(LinkState state) => Strings.Get(state switch
    {
        LinkState.Connected => "MainWindow.StateConnected",
        LinkState.Connecting => "MainWindow.StateConnecting",
        LinkState.Busy => "MainWindow.StateBusy",
        LinkState.BluetoothMissing => "MainWindow.StateNoBluetooth",
        LinkState.BluetoothOff => "MainWindow.StateBluetoothOff",
        LinkState.PhoneNotFound => "MainWindow.StatePairAgain",
        LinkState.AccessMissing => "MainWindow.StateNoAccess",
        _ => "MainWindow.StateNoContact"
    });

    private void ShowHelp(IReadOnlyList<PhoneLink> links, bool anyConnected)
    {
        // A banner stays until the outcome is known.
        if (_links.IsSearching || (_helpPhone is { State: LinkState.Connecting } && links.Contains(_helpPhone))) return;

        // Only a hint, as messages work without contacts, so it can be closed.
        bool MissesContacts(PhoneLink l) => l.State == LinkState.Connected && l.Sync.Contacts == ContactsState.AccessMissing && !_contactsHelpClosed;
        var open = _address is null ? null : _links.Find(_phone);
        // One phone may well be left at home while another is in use, so that is only mentioned when it matters.
        _helpPhone = links.OrderByDescending(l => l == open).FirstOrDefault(l => l.State switch
        {
            LinkState.Connecting => false,
            LinkState.Connected => MissesContacts(l),
            LinkState.OutOfReach or LinkState.Disconnected => l == open || !anyConnected,
            _ => true
        });
        var contactsHelp = _helpPhone?.State == LinkState.Connected;
        var (name, iPhone) = (_helpPhone?.Name, _helpPhone?.Phone.IsIPhone != false);
        HelpBar.Severity = contactsHelp ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;
        HelpBar.IsClosable = contactsHelp;
        (HelpBar.Title, HelpBar.Message, HelpButton.Content) = _helpPhone?.State switch
        {
            null when links.Count == 0 => (Strings.Get("MainWindow.AddPhoneTitle"), Strings.Get("MainWindow.AddPhoneText"), Strings.Get("MainWindow.OpenGuide")),
            null => ("", "", ""),
            LinkState.Busy => (Strings.Get("MainWindow.BusyTitle"), Strings.Format("MainWindow.BusyText", name), Strings.Get("MainWindow.ClosePhoneLink")),
            LinkState.PhoneNotFound => (Strings.Format("MainWindow.PairAgainTitle", name), Strings.Get("MainWindow.PairAgainText"), Strings.Get("MainWindow.PairAgain")),
            LinkState.BluetoothMissing => (Strings.Get("MainWindow.NoBluetoothTitle"), Strings.Get("MainWindow.NoBluetoothText"), Strings.Get("MainWindow.TryAgain")),
            LinkState.BluetoothOff => (Strings.Get("MainWindow.BluetoothOffTitle"), Strings.Get("MainWindow.BluetoothOffText"), Strings.Get("MainWindow.TurnOnBluetooth")),
            LinkState.AccessMissing => (Strings.Format("MainWindow.AccessTitle", name), iPhone
                ? Strings.Get("MainWindow.AccessTextIPhone")
                : Strings.Get("MainWindow.AccessTextAndroid"), Strings.Get("MainWindow.OpenGuide")),
            LinkState.Connected => (Strings.Format("MainWindow.NoContactsTitle", name), Strings.Get("MainWindow.NoContactsText"), Strings.Get("MainWindow.OpenGuide")),
            _ => (Strings.Format("MainWindow.NoContactTitle", name), Strings.Get("MainWindow.NoContactText"), Strings.Get("MainWindow.TryAgain"))
        };
        HelpBar.IsOpen = HelpBar.Title != "";
    }

    private void HelpBar_CloseButtonClick(InfoBar sender, object args) => _contactsHelpClosed = true;

    private async void HelpButton_Click(object sender, RoutedEventArgs e)
    {
        switch (_helpPhone?.State)
        {
            case null or LinkState.PhoneNotFound or LinkState.AccessMissing or LinkState.Connected: ShowSetup(); break;
            case LinkState.BluetoothOff: await TurnOnBluetoothAsync(); break;
            case LinkState.Busy: ClosePhoneLink(); break;
        }
        foreach (var link in _links.All) link.Sync.Wake();
    }

    internal static void ClosePhoneLink()
    {
        foreach (var process in Process.GetProcessesByName("PhoneExperienceHost"))
            using (process)
                try { process.Kill(); }
                catch (Exception x) when (x is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>Opens Windows' settings instead if the app is not allowed to turn it on.</summary>
    internal static async Task TurnOnBluetoothAsync()
    {
        if (!await PhonePairing.TurnOnRadioAsync()) await Launcher.LaunchUriAsync(new("ms-settings:bluetooth"));
    }

    // ---- Setup ----

    /// <summary>Opens the guide by itself once per start, until the app has been connected to a phone.</summary>
    private void OfferSetup()
    {
        if (_setupOffered || _dialogOpen || Root.XamlRoot is null || !AppWindow.IsVisible || _links.IsSearching
            || _links.All.Any(l => l.State is LinkState.Connecting or LinkState.Connected) || _phones.Keys.Any(p => _store.GetMeta($"imported:{p}") is not null)) return;
        _setupOffered = true;
        ShowSetup();
    }

    private void Setup_Click(object sender, RoutedEventArgs e) => ShowSetup();

    private void ShowSetup() => ShowDialog(new SetupGuide(_store, _links));

    private async void ShowDialog(ContentDialog dialog)
    {
        if (_dialogOpen) return; // only one dialog can be open at a time
        _dialogOpen = true;
        try
        {
            if (Root.XamlRoot is null) // the window is being shown for the first time
            {
                var loaded = new TaskCompletionSource();
                Root.Loaded += (_, _) => loaded.TrySetResult();
                await loaded.Task;
            }
            dialog.XamlRoot = Root.XamlRoot;
            dialog.Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"]; // not found by itself
            await dialog.ShowAsync();
            // Otherwise the button that opened the dialog gets focus back, with a frame around it.
            if (Composer.IsEnabled) Composer.Focus(FocusState.Programmatic);
            else ConversationList.Focus(FocusState.Programmatic);
        }
        finally { _dialogOpen = false; }
    }

    // ---- About ----

    private void About_Click(object sender, RoutedEventArgs e) => ShowAbout();

    private void ShowAbout()
    {
        var text = new TextBlock
        {
            Text = string.Join("\n\n", Strings.Format("About.Version", AppInfo.Version), Strings.Get("About.Description"), Strings.Format("About.MadeBy", AppInfo.Authors)),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        var language = new ComboBox
        {
            Header = Strings.Get("About.Language"),
            ItemsSource = Strings.Available.Select(l => l.Name).ToList(),
            SelectedIndex = Strings.Available.ToList().FindIndex(l => l.Code == Strings.Language)
        };
        ToolTipService.SetToolTip(language, Strings.Get("About.LanguageRestarts"));
        language.SelectionChanged += (_, _) =>
        {
            var chosen = Strings.Available[language.SelectedIndex].Code;
            if (chosen == Strings.Language) return;
            App.ChooseLanguage(chosen);
            Quit(UpdateAtExit.Restart);
        };
        var outcome = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(outcome, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var check = new Button { Content = Strings.Get("Update.Check") };
        check.Click += async (_, _) =>
        {
            check.IsEnabled = false;
            outcome.Visibility = Visibility.Visible;
            outcome.Text = Strings.Get("Update.Checking");
            outcome.Text = await _updater.CheckAsync() switch
            {
                UpdateResult.Ready => Strings.Format("Update.Downloaded", _updater.ReadyVersion),
                UpdateResult.Newest => Strings.Get("Update.Newest"),
                UpdateResult.NotInstalled => Strings.Get("Update.NotInstalled"),
                _ => Strings.Get("Update.Failed")
            };
            check.IsEnabled = true;
        };
        var tryOut = new Button { Content = Strings.Get("Notification.Try") };
        var tried = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(tried, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var change = new Button { Visibility = Visibility.Collapsed };
        void TryOut()
        {
            var example = Strings.Get("Notification.Example");
            ShowNotification(new AppNotificationBuilder().AddText("Brevdue").AddText(example), "Brevdue", example, ShowWindow);
            var off = _canNotify && AppNotificationManager.Default.Setting != AppNotificationSetting.Enabled;
            tried.Text = off ? Strings.Get("Notification.Off")
                : !UsesSimpleNotifications && _notifyError is null ? Strings.Get("Notification.Coming")
                : string.Join(" ", new[]
                {
                    Strings.Get("Notification.SimpleComing"),
                    _canNotify ? null : Strings.Get("Notification.Refused"),
                    _notifyError is null ? null : Strings.Format("Notification.ErrorCode", _notifyError),
                    Strings.Get("Notification.NotSeen")
                }.OfType<string>());
            change.Content = UsesSimpleNotifications ? Strings.Get("Notification.UseRegular") : Strings.Get("Notification.UseSimple");
            tried.Visibility = Visibility.Visible;
            change.Visibility = _canNotify && !off ? Visibility.Visible : Visibility.Collapsed;
        }
        tryOut.Click += (_, _) => TryOut();
        change.Click += (_, _) =>
        {
            _store.SetMeta("simplenotifications", UsesSimpleNotifications ? "0" : "1");
            TryOut();
        };
        ShowDialog(new ContentDialog
        {
            Title = "Brevdue",
            Content = new StackPanel { Spacing = 12, Children = { text, language, check, outcome, tryOut, tried, change } },
            CloseButtonText = Strings.Get("About.Close"),
            DefaultButton = ContentDialogButton.Close
        });
    }

    // ---- New version ----

    private void ShowUpdate()
    {
        UpdateBar.Title = Strings.Format("Update.ReadyTitle", _updater.ReadyVersion);
        UpdateBar.IsOpen = true;
    }

    private void Update_Click(object sender, RoutedEventArgs e) => Quit(UpdateAtExit.AndRestart);

    // ---- Unread count in the tray and on the taskbar ----

    private void ShowUnread()
    {
        if (_quitting) return;
        _unread = _store.CountUnread();

        const int smallIconWidth = 49;
        var icon = UnreadBadge.DrawOnIcon(_iconFile, _unread, GetSystemMetricsForDpi(smallIconWidth, GetDpiForSystem()));
        // If the taskbar is restarting it still holds the previous icon, and this runs again when it is ready.
        if (_tray.UpdateIcon(icon))
        {
            _trayIcon?.Dispose();
            _trayIcon = icon;
        }
        else icon.Dispose();
        ShowToolTip();

        // Windows makes its own copy of the picture.
        using var bubble = _unread == 0 ? null
            : UnreadBadge.DrawAlone(_unread, GetSystemMetricsForDpi(smallIconWidth, GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this))));
        _taskbarButton.SetOverlay(bubble?.Handle ?? 0, UnreadText());
    }

    private void ShowToolTip()
    {
        if (StatusText.Text == "") return; // Windows' settings keep the first text as the app's name, so that stays "Brevdue"
        const int limit = 127; // set by Windows
        var text = $"Brevdue: {StatusText.Text}{(_unread == 0 ? "" : $"\n{UnreadText()}")}";
        try { _tray.ToolTipText = text.Length > limit ? text[..limit] : text; }
        catch (InvalidOperationException) { } // the taskbar is restarting
    }

    private string UnreadText() => _unread switch { 0 => "", 1 => Strings.Format("Tray.Unread.One", _unread), _ => Strings.Format("Tray.Unread.Many", _unread) };

    // ---- Windows notifications ----

    /// <summary>So those from one phone can be removed together.</summary>
    internal static string NotificationGroup(int phone) => $"phone{phone}";

    private void Notify(PhoneLink link, StoredMessage message)
    {
        if (_active && message.Conversation == _key) return; // already on screen
        var title = Display.Address(_store.GetTitle(link.Id, message.Address));
        var text = (message.Sender is null ? "" : Display.Address(_store.GetSenderName(message)) + ": ") + Display.Text(message.Text);
        var builder = new AppNotificationBuilder()
            .SetGroup(NotificationGroup(link.Id))
            .AddArgument("address", message.Address)
            .AddArgument("phone", link.Id.ToString(CultureInfo.InvariantCulture))
            .AddText(title)
            .AddText(text);
        if (PhoneLabel(link.Id) is { } label) builder.SetAttributionText(label.Name);
        if (PhoneAddress.CanReply(message.Address))
            builder.AddTextBox("reply", Strings.Get("Notification.Reply"), "")
                .AddButton(new AppNotificationButton(Strings.Get("Notification.Send")).AddArgument("address", message.Address)
                    .AddArgument("phone", link.Id.ToString(CultureInfo.InvariantCulture)).AddArgument("action", "reply").SetInputId("reply"));
        ShowNotification(builder, title, text, () => OpenFromNotification(link.Id, message.Address));
    }

    private bool UsesSimpleNotifications => !_canNotify || _store.GetMeta("simplenotifications") == "1";

    /// <summary>Uses the tray icon's simple notifications, without a reply field, when Windows does not accept the others.</summary>
    private void ShowNotification(AppNotificationBuilder builder, string title, string text, Action clicked)
    {
        if (!UsesSimpleNotifications)
            try
            {
                AppNotificationManager.Default.Show(builder.BuildNotification());
                return;
            }
            catch (Exception e)
            {
                if (_notifyError is null) App.LogError(e);
                _notifyError = $"0x{e.HResult:X8}";
            }
        _simpleClicked = clicked;
        const int titleLimit = 63, textLimit = 255; // set by Windows
        try { _tray.ShowNotification(Shorten(title, titleLimit), Shorten(text, textLimit)); }
        catch (Exception) { } // the taskbar is restarting; the message is still in the list
    }

    private static string Shorten(string text, int limit) => text.Length > limit ? text[..(limit - 1)] + "…" : text;

    private void OpenFromNotification(int phone, string address)
    {
        ShowWindow();
        phone = _store.Resolve(phone);
        if (_store.GetPhones().Any(p => p.Id == phone)) OpenConversation(phone, address); // otherwise the phone has been removed
    }

    private void OnNotification(AppNotificationActivatedEventArgs e)
    {
        if (!e.Arguments.TryGetValue("address", out var address)) return;
        // Notifications from before the app could use several phones do not name one; they came from the first.
        var phone = e.Arguments.TryGetValue("phone", out var id) && int.TryParse(id, CultureInfo.InvariantCulture, out var number) ? number : 1;
        phone = _store.Resolve(phone);
        if (_store.GetPhones().All(p => p.Id != phone))
        {
            ShowWindow(); // the phone has been removed
            return;
        }
        if (e.Arguments.TryGetValue("action", out var action) && action == "reply")
        {
            if (e.UserInput.TryGetValue("reply", out var reply) && !string.IsNullOrWhiteSpace(reply))
            {
                var key = _store.KeyFor(phone, address);
                SaveDraft();
                var draft = _store.GetDraft(key);
                if (_links.Find(phone) is not { } link)
                {
                    // The phone is not in use, so it cannot be sent. Kept as a draft and shown, so the text is not lost.
                    var text = draft == "" ? reply.Trim() : $"{draft}\n{reply.Trim()}";
                    if (_key == key) Composer.Text = text;
                    else _store.SaveDraft(phone, address, text);
                    ShowWindow();
                    OpenConversation(phone, address);
                    return;
                }
                // Sending removes the stored draft, but text in progress must be kept.
                link.Sync.Send(address, reply.Trim());
                _store.SaveDraft(phone, address, draft);
                if (_store.MarkRead(key)) link.Sync.Wake();
                Refresh();
            }
            return;
        }
        OpenFromNotification(phone, address);
    }

    private double GetScale() => GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    private static partial uint GetDpiForSystem();

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    private static partial int GetSystemMetricsForDpi(int index, uint dpi);

    [System.Runtime.InteropServices.LibraryImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool BringToFront(nint window);

    private void SetForegroundWindow() => BringToFront(WinRT.Interop.WindowNative.GetWindowHandle(this));

    private sealed class Command(Action action) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => action();
    }
}

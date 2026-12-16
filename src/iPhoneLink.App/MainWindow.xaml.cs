using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows.Input;
using H.NotifyIcon;
using iPhoneLink.Bluetooth;
using iPhoneLink.Data;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace iPhoneLink.App;

public sealed record ContactSuggestion(string Name, string Number);

public sealed partial class MainWindow : Window
{
    private readonly MessageStore _store;
    private readonly SyncService _sync;
    private readonly BluetoothGateway _gateway;
    private readonly ObservableCollection<ConversationItem> _conversations = [];
    private readonly ObservableCollection<MessageItem> _messages = [];
    private readonly TaskbarIcon _tray;
    private readonly TaskbarButton _taskbarButton;
    private readonly string _iconFile = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
    private System.Drawing.Icon? _trayIcon;
    private string? _address; // recipient of the open conversation
    private string? _key;
    private bool _updatingList, _active, _quitting, _dragging, _dialogOpen, _setupOffered, _contactsHelpClosed, _maximizeWhenShown;
    private double _widthBeforeDrag;
    private Border? _visiblePin;
    private int _refreshPending, _unread;
    private WindowPlacement? _placement;
    private readonly DispatcherTimer _savePlacement = new() { Interval = TimeSpan.FromMilliseconds(500) };

    private List<SearchHit> _hits = []; // of the search text in the open conversation
    private int _hit; // the one the user has come to
    private (string? Conversation, string Text) _searched;

    private LinkState _state;

    public event Action? QuitRequested;

    public MainWindow(MessageStore store, SyncService sync, BluetoothGateway gateway, bool demo)
    {
        (_store, _sync, _gateway) = (store, sync, gateway);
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

        var autostart = new ToggleMenuFlyoutItem { Text = "Start med Windows", IsChecked = Autostart.IsEnabled };
        // Does the opposite of what the menu showed, even if the setting has been changed in Windows since.
        autostart.Command = new Command(() => Autostart.IsEnabled = !autostart.IsChecked);
        void ShowAutostart() => autostart.IsChecked = Autostart.IsEnabled;
        Autostart.Changed += ShowAutostart;
        _tray = new TaskbarIcon
        {
            ToolTipText = "iPhoneLink",
            LeftClickCommand = new Command(ShowWindow),
            RightClickCommand = new Command(ShowAutostart), // runs just before the menu opens
            NoLeftClickDelay = true,
            ContextFlyout = new MenuFlyout
            {
                Items =
                {
                    new MenuFlyoutItem { Text = "Åbn iPhoneLink", Command = new Command(ShowWindow) },
                    new MenuFlyoutItem { Text = "Opsæt iPhone", Command = new Command(() => { ShowWindow(); ShowSetup(); }) },
                    autostart,
                    new MenuFlyoutItem { Text = "Om iPhoneLink", Command = new Command(() => { ShowWindow(); ShowAbout(); }) },
                    new MenuFlyoutItem { Text = "Afslut", Command = new Command(Quit) }
                }
            }
        };
        _taskbarButton = new(WinRT.Interop.WindowNative.GetWindowHandle(this));
        // Wait until the tray icon has also reacted to a new taskbar.
        _taskbarButton.Created += () => DispatcherQueue.TryEnqueue(ShowUnread);
        ShowUnread();
        CreateTrayIcon();

        // Sync events arrive on background threads. None of them change the text in the composer.
        _sync.DataChanged += QueueRefresh;
        _sync.StateChanged += state => DispatcherQueue.TryEnqueue(() => ShowState(state));
        _sync.ContactsChanged += _ => DispatcherQueue.TryEnqueue(() => ShowState(_sync.State));
        _sync.MessageArrived += message => DispatcherQueue.TryEnqueue(() => Notify(message));
        if (!demo)
        {
            AppNotificationManager.Default.NotificationInvoked += (_, e) => DispatcherQueue.TryEnqueue(() => OnNotification(e));
            AppNotificationManager.Default.Register();
        }

        Root.Loaded += (_, _) => OfferSetup();
        ShowState(demo ? LinkState.Connected : _sync.State);
        Refresh();
        if (demo && _conversations.Count > 0) OpenConversation(_conversations[0].Source.Address);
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

    public void ShowWindow()
    {
        if (_maximizeWhenShown && AppWindow.Presenter is OverlappedPresenter presenter) presenter.Maximize();
        _maximizeWhenShown = false;
        AppWindow.Show();
        this.SetForegroundWindow();
        Activate();
        OfferSetup();
    }

    public void Quit()
    {
        _quitting = true;
        SaveDraft();
        SavePlacement();
        _tray.Dispose();
        try { AppNotificationManager.Default.Unregister(); } catch (Exception) { /* not registered in demo mode */ }
        QuitRequested?.Invoke();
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
        // A hidden search box must not keep filtering the list.
        if (!SidePanel.Current.IsCompact) SearchBox.Text = "";
        SidePanel.Current.Set(SidePanel.Current.ExpandedWidth, !SidePanel.Current.IsCompact);
        ApplyPanel();
        SavePanel();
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
        if (SidePanel.Current.IsCompact && SearchBox.Text != "") SearchBox.Text = "";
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
        if (_address is not null)
        {
            // Learning the country from the contacts can change the key.
            _key = _store.KeyFor(_address);
            if (_active && _store.MarkRead(_key)) _sync.Wake();
            HeaderTitle.Text = _store.GetTitle(_address);
            HeaderPicture.DisplayName = ConversationItem.InitialsOf(HeaderTitle.Text);
            HeaderPicture.ProfilePicture = ConversationItem.PhotoOf(_key, _store.GetPhoto(_key));
        }

        var items = _store.GetConversations(SearchBox.Text).Select(c => new ConversationItem(c)).ToList();
        _updatingList = true;
        Merge(_conversations, items, (a, b) => a.Key == b.Key, (a, b) => a.SameAs(b));
        ConversationList.SelectedItem = _conversations.FirstOrDefault(c => c.Key == _key);
        foreach (var person in _conversations) person.SetSelected(person.Key == _key);
        _updatingList = false;
        if (_store.CountUnread() != _unread) ShowUnread();

        var search = SearchBox.Text.Trim();
        var stored = _key is null ? [] : _store.GetMessages(_key, search);
        var messages = stored.Select((m, i) => new MessageItem(m, i > 0 ? stored[i - 1] : null)).ToList();
        var lastId = _messages.LastOrDefault()?.Id;
        Merge(_messages, messages, (a, b) => a.Id == b.Id, (a, b) => a.Source == b.Source && a.Info == b.Info && a.Day == b.Day);
        // A new message from the other person must not move the user away from the hit they are looking at.
        if (_messages.Count > 0 && _messages[^1].Id != lastId && (_hits.Count == 0 || _messages[^1].Source.IsOutgoing))
            MessageList.ScrollIntoView(_messages[^1]);
        FindHits(search);
        EmptyText.Visibility = _address is null && RecipientBox.Visibility == Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Changes only what differs, so scrolling and selection stay put.</summary>
    private static void Merge<T>(ObservableCollection<T> target, List<T> source, Func<T, T, bool> sameItem, Func<T, T, bool> unchanged)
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
                if (!unchanged(target[i], source[i])) target[i] = source[i];
            }
        }
        while (target.Count > source.Count) target.RemoveAt(target.Count - 1);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => Refresh();

    private void ConversationList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingList && ConversationList.SelectedItem is ConversationItem item && item.Key != _key)
            OpenConversation(item.Source.Address);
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
        HitText.Text = _hits.Count > 0 ? $"{_hit + 1} af {_hits.Count}" : "";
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
        if (sender is FrameworkElement { Tag: Conversation person }) TogglePin(person.Address, person.Pinned);
    }

    private void TogglePin(string address, bool pinned)
    {
        HidePin(); // the row is about to move away from the mouse
        _store.SetPinned(address, !pinned);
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
        entry.Click += (_, _) => TogglePin(item.Source.Address, item.Source.Pinned);
        var menu = new MenuFlyout { Items = { entry } };
        if (e.TryGetPosition(row, out var position)) menu.ShowAt(row, position);
        else menu.ShowAt(row); // opened from the keyboard
    }

    // ---- Menu of the open conversation ----

    private void HeaderMenu_Opening(object sender, object e)
    {
        var pinned = _key is not null && _store.IsPinned(_key);
        (HeaderPin.Text, HeaderPinIcon.Glyph) = (ConversationItem.PinTextOf(pinned), ConversationItem.PinGlyphOf(pinned));
    }

    private void HeaderPin_Click(object sender, RoutedEventArgs e)
    {
        if (_address is not null && _key is not null) TogglePin(_address, _store.IsPinned(_key));
    }

    private void CopyAddress_Click(object sender, RoutedEventArgs e)
    {
        var data = new DataPackage();
        data.SetText(HeaderAddress.Text);
        Clipboard.SetContent(data);
    }

    // ---- Conversation and drafts ----

    private void OpenConversation(string address)
    {
        SaveDraft(); // of the conversation being left
        _address = address;
        _key = _store.KeyFor(address);
        _messages.Clear();
        (_hits, _searched) = ([], default);
        Composer.Text = _store.GetDraft(_key);
        Composer.Select(Composer.Text.Length, 0);
        HeaderAddress.Text = address;
        Header.Visibility = Visibility.Visible;
        RecipientBox.Visibility = Visibility.Collapsed;
        UpdateComposer();
        Refresh();
        if (Composer.IsEnabled) Composer.Focus(FocusState.Programmatic);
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

    /// <summary>Without contact the text stays visible and can be copied, but not changed or sent.</summary>
    private void UpdateComposer()
    {
        var connected = _state == LinkState.Connected;
        var canReply = _address is not null && PhoneAddress.CanReply(_address);
        Composer.IsEnabled = canReply;
        Composer.IsReadOnly = !connected;
        Composer.Opacity = connected ? 1 : 0.6;
        SendButton.IsEnabled = canReply && connected;
        Composer.PlaceholderText = _address is not null && !canReply ? "Denne afsender kan ikke besvares"
            : connected ? "Skriv en besked" : "Du kan skrive, når der er kontakt til iPhonen";
    }

    private void SaveDraft()
    {
        if (_address is not null) _store.SaveDraft(_address, Composer.Text.Replace('\r', '\n'));
    }

    // Saved at every keystroke, so neither a lost link nor a crash can cost the user any text.
    private void Composer_TextChanged(object sender, TextChangedEventArgs e) => SaveDraft();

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
        if (_state != LinkState.Connected || _address is null || text.Length == 0 || !PhoneAddress.CanReply(_address)) return;
        _sync.Send(_address, text); // stored before the field is cleared
        Composer.Text = "";
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: long id }) _sync.Retry(id);
    }

    // ---- New message ----

    private void NewMessage_Click(object sender, RoutedEventArgs e)
    {
        RecipientBox.Text = "";
        RecipientBox.ItemsSource = null;
        Header.Visibility = Visibility.Collapsed;
        RecipientBox.Visibility = Visibility.Visible;
        CloseConversation();
        // The field was hidden until now and cannot take focus before it has been laid out and the click is finished.
        RecipientBox.UpdateLayout();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => RecipientBox.Focus(FocusState.Keyboard));
    }

    private void RecipientBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) sender.ItemsSource = Suggest(sender.Text);
    }

    private void RecipientBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var text = args.QueryText.Trim();
        if (args.ChosenSuggestion is ContactSuggestion chosen) OpenConversation(chosen.Number);
        else if (text.Count(char.IsAsciiDigit) >= 3 && !text.Any(char.IsLetter) || text.Contains('@')) OpenConversation(text);
        // A name is only accepted when it is unambiguous; otherwise the user picks from the list.
        else if (Suggest(text) is { Count: 1 } only) OpenConversation(only[0].Number);
        else sender.IsSuggestionListOpen = true;
    }

    private List<ContactSuggestion> Suggest(string text) =>
        text.Trim().Length == 0 ? [] : [.. _store.FindContacts(text).Select(c => new ContactSuggestion(c.Name, c.Number))];

    // ---- Connection ----

    private void ShowState(LinkState state)
    {
        _state = state;
        UpdateComposer();
        (StatusText.Text, var color) = state switch
        {
            LinkState.Connected => ("Forbundet til iPhone", Colors.SeaGreen),
            LinkState.Connecting => ("Forbinder...", Colors.Orange),
            LinkState.Busy => ("Forbindelsen er optaget", Colors.OrangeRed),
            LinkState.BluetoothMissing => ("Pc'en har ikke Bluetooth", Colors.OrangeRed),
            LinkState.BluetoothOff => ("Bluetooth er slået fra", Colors.OrangeRed),
            LinkState.PhoneNotFound => ("Ingen iPhone parret", Colors.OrangeRed),
            LinkState.AccessMissing => ("iPhone mangler tilladelse", Colors.OrangeRed),
            _ => ("Ingen kontakt til iPhonen", Colors.OrangeRed)
        };
        StatusDot.Fill = new SolidColorBrush(color);
        ShowToolTip();

        if (state == LinkState.Connecting) return; // a banner stays until the outcome is known
        // Only a hint, as messages work without contacts, so it can be closed.
        var contactsHelp = state == LinkState.Connected && _sync.Contacts == ContactsState.AccessMissing && !_contactsHelpClosed;
        HelpBar.Severity = contactsHelp ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;
        HelpBar.IsClosable = contactsHelp;
        (HelpBar.Title, HelpBar.Message, HelpButton.Content) = state switch
        {
            LinkState.Busy => ("Et andet program bruger forbindelsen", "Det er som regel Microsoft Phone Link. Luk det for at bruge iPhoneLink.", "Luk Phone Link"),
            LinkState.PhoneNotFound => ("Par din iPhone", "Guiden viser dig trin for trin, hvordan du forbinder din iPhone.", "Åbn guiden"),
            LinkState.BluetoothMissing => ("Pc'en har ikke Bluetooth", "iPhoneLink taler med iPhonen over Bluetooth. Tilslut en Bluetooth-adapter for at bruge appen.", "Prøv igen"),
            LinkState.BluetoothOff => ("Bluetooth er slået fra på pc'en", "Slå det til for at få kontakt til iPhonen. Det, du har skrevet, er gemt.", "Slå Bluetooth til"),
            LinkState.AccessMissing => ("Giv adgang på iPhonen", "Gå til Indstillinger > Bluetooth > (i) ud for denne pc, og slå Vis notifikationer og Synkroniser kontakter til.", "Åbn guiden"),
            LinkState.OutOfReach or LinkState.Disconnected => ("Ingen kontakt til iPhonen", "Tjek, at iPhonen er i nærheden, og at Bluetooth er slået til. Appen forbinder selv igen. Det, du har skrevet, er gemt.", "Prøv igen"),
            _ when contactsHelp => ("Appen kan ikke hente dine kontakter", "Derfor kan du se numre i stedet for navne. Guiden viser, hvordan du giver adgang på iPhonen.", "Åbn guiden"),
            _ => ("", "", "")
        };
        HelpBar.IsOpen = HelpBar.Title != "";
        OfferSetup();
    }

    private void HelpBar_CloseButtonClick(InfoBar sender, object args) => _contactsHelpClosed = true;

    private async void HelpButton_Click(object sender, RoutedEventArgs e)
    {
        switch (_sync.State)
        {
            case LinkState.PhoneNotFound or LinkState.AccessMissing or LinkState.Connected: ShowSetup(); break;
            case LinkState.BluetoothOff: await TurnOnBluetoothAsync(); break;
            case LinkState.Busy: ClosePhoneLink(); break;
        }
        _sync.Wake();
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
        if (_setupOffered || _dialogOpen || Root.XamlRoot is null || !AppWindow.IsVisible || _state is LinkState.Connecting or LinkState.Connected || _store.GetMeta("imported") is not null) return;
        _setupOffered = true;
        ShowSetup();
    }

    private void Setup_Click(object sender, RoutedEventArgs e) => ShowSetup();

    private void ShowSetup() => ShowDialog(new SetupGuide(_sync, _gateway));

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
        }
        finally { _dialogOpen = false; }
    }

    // ---- About ----

    private void About_Click(object sender, RoutedEventArgs e) => ShowAbout();

    private void ShowAbout() => ShowDialog(new ContentDialog
    {
        Title = "iPhoneLink",
        Content = new TextBlock
        {
            Text = $"Version {AppInfo.Version}\n\niPhone-beskeder på Windows over Bluetooth.\n\nLavet af {AppInfo.Authors}",
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        },
        CloseButtonText = "Luk",
        DefaultButton = ContentDialogButton.Close
    });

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
        if (StatusText.Text == "") return; // Windows' settings keep the first text as the app's name, so that stays "iPhoneLink"
        try { _tray.ToolTipText = $"iPhoneLink: {StatusText.Text}{(_unread == 0 ? "" : $"\n{UnreadText()}")}"; }
        catch (InvalidOperationException) { } // the taskbar is restarting
    }

    private string UnreadText() => _unread switch { 0 => "", 1 => "1 ulæst besked", _ => $"{_unread} ulæste beskeder" };

    // ---- Windows notifications ----

    private void Notify(StoredMessage message)
    {
        if (_active && message.Conversation == _key) return; // already on screen
        var builder = new AppNotificationBuilder()
            .AddArgument("address", message.Address)
            .AddText(_store.GetTitle(message.Address))
            .AddText(Display.Text(message.Text));
        if (PhoneAddress.CanReply(message.Address))
            builder.AddTextBox("reply", "Skriv et svar", "")
                .AddButton(new AppNotificationButton("Send").AddArgument("address", message.Address).AddArgument("action", "reply").SetInputId("reply"));
        try { AppNotificationManager.Default.Show(builder.BuildNotification()); }
        catch (Exception) { } // notifications may be switched off; the message is still in the list
    }

    private void OnNotification(AppNotificationActivatedEventArgs e)
    {
        if (!e.Arguments.TryGetValue("address", out var address)) return;
        if (e.Arguments.TryGetValue("action", out var action) && action == "reply")
        {
            if (e.UserInput.TryGetValue("reply", out var reply) && !string.IsNullOrWhiteSpace(reply))
            {
                // Sending removes the stored draft, but text in progress must be kept.
                var key = _store.KeyFor(address);
                SaveDraft();
                var draft = _store.GetDraft(key);
                _sync.Send(address, reply.Trim());
                _store.SaveDraft(address, draft);
                if (_store.MarkRead(key)) _sync.Wake();
                Refresh();
            }
            return;
        }
        ShowWindow();
        OpenConversation(address);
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

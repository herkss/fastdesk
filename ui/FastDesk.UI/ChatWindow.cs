using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FastDesk.Core;
using FastDesk.UI.Services;
using Microsoft.Win32;

namespace FastDesk.UI;

/// <summary>
/// 채팅: talk with connected collaborators and hand them documents in the same conversation.
/// Messages travel end-to-end encrypted over the network like documents (no server); a message
/// to someone who is offline waits and goes out when they are back.
/// </summary>
public sealed class ChatWindow : Window
{
    /// <summary>What the main window does for us.</summary>
    public sealed record Host(Func<long[]> SelectedDocs, Action<long> ShowDoc, Func<string[], Task<long[]>> ImportFiles, Action OpenCollaborators);

    private readonly FastDeskCore _core;
    private readonly Host _host;
    private readonly ListBox _people = new() { BorderThickness = new Thickness(0) };
    private readonly StackPanel _messages = new() { Margin = new Thickness(12, 8, 12, 8) };
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly TextBlock _title = new() { FontSize = 15, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _subtitle = new() { FontSize = 11.5 };
    private readonly TextBox _input = new()
    {
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 38,
        MaxHeight = 140,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalContentAlignment = VerticalAlignment.Center,
        Padding = new Thickness(8, 6, 8, 6),
    };
    private readonly Grid _conversation = new();
    private readonly TextBlock _empty;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private List<Collaborator> _collabs = new();
    private Dictionary<long, int> _unread = new();
    private long? _current;
    private string _shown = "";
    private static ChatWindow? _open;

    public static ChatWindow ShowFor(Window owner, FastDeskCore core, Host host, long? collaborator = null, bool activate = true)
    {
        if (_open is null)
        {
            _open = new ChatWindow(core, host) { Owner = owner, ShowActivated = activate };
            _open.Closed += (_, _) => _open = null;
            _open.Show();
        }
        else if (activate)
        {
            if (_open.WindowState == WindowState.Minimized) _open.WindowState = WindowState.Normal;
            _open.Activate();
        }
        if (collaborator is { } c) _open.Open(c);
        return _open;
    }

    public static bool IsShowing(long collaborator) => _open is { IsActive: true } w && w._current == collaborator;

    public static bool IsOpen => _open is not null;

    private ChatWindow(FastDeskCore core, Host host)
    {
        _core = core;
        _host = host;
        Title = L.T("채팅");
        Width = 760;
        Height = 600;
        MinWidth = 560;
        MinHeight = 400;
        ShowInTaskbar = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)Application.Current.FindResource(typeof(Window));
        SourceInitialized += (_, _) => WindowStyling.Apply(this);

        // left: people
        var addPeople = SmallButton(L.T("협업자 추가…"), "", () => _host.OpenCollaborators());
        var left = new DockPanel { Width = 220 };
        var leftHeader = new TextBlock { Text = L.T("대화 상대"), Style = (Style)Application.Current.FindResource("SectionLabel"), Margin = new Thickness(12, 12, 12, 6) };
        DockPanel.SetDock(leftHeader, Dock.Top);
        DockPanel.SetDock(addPeople, Dock.Bottom);
        addPeople.Margin = new Thickness(10);
        left.Children.Add(leftHeader);
        left.Children.Add(addPeople);
        ScrollViewer.SetHorizontalScrollBarVisibility(_people, ScrollBarVisibility.Disabled);
        _people.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _people.Background = Brushes.Transparent;
        _people.SelectionChanged += (_, _) =>
        {
            if (_people.SelectedItem is FrameworkElement { Tag: Collaborator c } && c.Id != _current) Open(c.Id);
        };
        left.Children.Add(_people);
        var leftBorder = new Border { BorderThickness = new Thickness(0, 0, 1, 0), Child = left };
        leftBorder.SetResourceReference(Border.BorderBrushProperty, "Hairline");
        leftBorder.SetResourceReference(Border.BackgroundProperty, "SidebarBg");

        // right: conversation
        var header = new StackPanel { Margin = new Thickness(14, 10, 14, 8), Children = { _title, _subtitle } };
        _subtitle.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var headerBorder = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = header };
        headerBorder.SetResourceReference(Border.BorderBrushProperty, "Hairline");
        _scroll.Content = _messages;

        var attach = IconButton("", L.T("문서 보내기"));
        attach.Click += (_, _) => ShowAttachMenu(attach);
        var send = new Button { Content = L.T("보내기"), Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Bottom, IsDefault = false };
        send.Click += (_, _) => SendText();
        _input.PreviewKeyDown += (_, e) =>
        {
            // Enter sends, Shift+Enter starts a new line (IME composition is left alone)
            if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && e.ImeProcessedKey == Key.None)
            {
                e.Handled = true;
                SendText();
            }
        };
        var inputRow = new DockPanel { Margin = new Thickness(10) };
        DockPanel.SetDock(attach, Dock.Left);
        DockPanel.SetDock(send, Dock.Right);
        inputRow.Children.Add(attach);
        inputRow.Children.Add(send);
        inputRow.Children.Add(_input);
        var hint = new TextBlock { Text = L.T("Enter 보내기 · Shift+Enter 줄 바꿈 · 캔버스의 문서나 파일을 여기로 끌어 놓으면 보냅니다"), FontSize = 11, Margin = new Thickness(12, 0, 12, 8) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var bottom = new StackPanel { Children = { inputRow, hint } };
        var bottomBorder = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = bottom };
        bottomBorder.SetResourceReference(Border.BorderBrushProperty, "Hairline");

        var right = new DockPanel();
        DockPanel.SetDock(headerBorder, Dock.Top);
        DockPanel.SetDock(bottomBorder, Dock.Bottom);
        right.Children.Add(headerBorder);
        right.Children.Add(bottomBorder);
        right.Children.Add(_scroll);
        _empty = new TextBlock
        {
            Text = L.T("왼쪽에서 대화할 협업자를 고르세요.\n\n협업자로 연결된 사람과만 채팅할 수 있습니다. 메시지와 문서는 서버를 거치지 않고 암호화되어 바로 전달되며, 상대가 꺼져 있으면 켜질 때 전달됩니다."),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(40),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _empty.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _conversation.Children.Add(right);
        _conversation.Children.Add(_empty);
        _conversation.AllowDrop = true;
        _conversation.DragOver += (_, e) =>
        {
            e.Effects = _current is not null && (e.Data.GetDataPresent("FastDesk.Cards") || e.Data.GetDataPresent(DataFormats.FileDrop)) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        _conversation.Drop += OnDrop;

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(_conversation, 1);
        root.Children.Add(leftBorder);
        root.Children.Add(_conversation);
        Content = root;

        EventHub.Received += OnEvent;
        Closed += (_, _) => { EventHub.Received -= OnEvent; _timer.Stop(); };
        Activated += (_, _) => MarkRead();
        _timer.Tick += (_, _) => RefreshPeople();
        _timer.Start();
        Loaded += (_, _) =>
        {
            RefreshPeople();
            if (_current is null && _collabs.FirstOrDefault(c => c.Status == "active") is { } first) Open(first.Id);
            ShowConversation();
        };
    }

    // ------------------------------------------------------------------ people

    private void RefreshPeople()
    {
        try
        {
            _collabs = _core.Call<List<Collaborator>>("share.collaborators").Where(c => c.Status == "active").ToList();
            _unread = _core.Call<List<ChatUnread>>("share.chat_unread").ToDictionary(u => u.CollaboratorId, u => u.Count);
        }
        catch (CoreException) { return; }
        var keep = _current;
        _people.Items.Clear();
        foreach (var c in _collabs.OrderByDescending(c => c.Online).ThenBy(c => c.Display, StringComparer.CurrentCulture))
        {
            var dot = new TextBlock { Text = "●", FontSize = 10, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = c.Online ? new SolidColorBrush(Color.FromRgb(0x34, 0xC7, 0x59)) : Brushes.Gray };
            var name = new TextBlock { Text = c.Display, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var row = new DockPanel { Margin = new Thickness(4, 5, 4, 5) };
            DockPanel.SetDock(dot, Dock.Left);
            row.Children.Add(dot);
            if (_unread.TryGetValue(c.Id, out int n) && n > 0 && c.Id != keep)
            {
                var badge = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 0, 6, 1), MinWidth = 18, Child = new TextBlock { Text = n.ToString(), FontSize = 11, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center } };
                badge.SetResourceReference(Border.BackgroundProperty, "Accent");
                DockPanel.SetDock(badge, Dock.Right);
                row.Children.Add(badge);
                name.FontWeight = FontWeights.SemiBold;
            }
            row.Children.Add(name);
            var item = new ListBoxItem { Content = row, Tag = c, ToolTip = c.Online ? L.T("온라인") : L.T("오프라인 — 메시지는 연결되면 전달됩니다") };
            _people.Items.Add(item);
            if (c.Id == keep) item.IsSelected = true;
        }
        if (_people.Items.Count == 0)
            _people.Items.Add(new ListBoxItem { IsEnabled = false, Content = new TextBlock { Text = L.T("연결된 협업자가 없습니다."), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4) } });
        UpdateHeader();
    }

    private Collaborator? Current => _collabs.FirstOrDefault(c => c.Id == _current);

    private void UpdateHeader()
    {
        if (Current is not { } c) return;
        _title.Text = c.Display;
        _subtitle.Text = (c.Online ? L.T("온라인") : L.T("오프라인 — 메시지는 연결되면 전달됩니다")) + (c.Email.Length > 0 ? " · " + c.Email : "");
    }

    private void Open(long collaborator)
    {
        _current = collaborator;
        _shown = "";
        foreach (var it in _people.Items.OfType<ListBoxItem>())
            if (it.Tag is Collaborator c && c.Id == collaborator) it.IsSelected = true;
        UpdateHeader();
        ShowConversation();
        _input.Focus();
    }

    // ------------------------------------------------------------------ conversation

    private void ShowConversation()
    {
        bool has = Current is not null;
        _empty.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        ((UIElement)_conversation.Children[0]).Visibility = has ? Visibility.Visible : Visibility.Hidden;
        if (_current is not { } id) return;
        List<ChatEntry> h;
        try { h = _core.Call<List<ChatEntry>>("share.chat_history", new { id, limit = 500 }); }
        catch (CoreException) { return; }
        // Rebuild only when something changed (keeps the scroll position while idle).
        var sig = string.Join("|", h.Select(e => $"{e.Kind}{e.Id}{e.Status}"));
        if (sig == _shown) { MarkRead(); return; }
        bool atBottom = _shown.Length == 0 || _scroll.VerticalOffset >= _scroll.ScrollableHeight - 30;
        _shown = sig;
        _messages.Children.Clear();
        DateTime? lastDay = null;
        foreach (var e in h)
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(e.Created).LocalDateTime;
            if (lastDay != at.Date)
            {
                lastDay = at.Date;
                var day = new TextBlock { Text = at.ToString("D"), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 6) };
                day.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                _messages.Children.Add(day);
            }
            _messages.Children.Add(Bubble(e, at));
        }
        if (h.Count == 0)
        {
            var t = new TextBlock { Text = L.T("아직 대화가 없습니다. 첫 메시지를 보내 보세요."), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 40, 0, 0) };
            t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            _messages.Children.Add(t);
        }
        if (atBottom) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _scroll.ScrollToEnd());
        MarkRead();
    }

    private FrameworkElement Bubble(ChatEntry e, DateTime at)
    {
        bool mine = e.Direction == "out";
        FrameworkElement body;
        if (e.Kind == "doc")
        {
            var icon = new TextBlock { Text = "", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 22, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { Text = e.Body, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            var what = mine ? L.T("문서를 보냈습니다") : L.T("문서를 받았습니다 → [받은 문서]");
            var info = new TextBlock { Text = e.Pages > 0 ? $"{what} · {L.F("{0}쪽", e.Pages)}" : what, FontSize = 11, TextWrapping = TextWrapping.Wrap };
            info.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            var sp = new StackPanel { Children = { name, info } };
            var row = new DockPanel();
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            row.Children.Add(sp);
            var card = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 14, 9), BorderThickness = new Thickness(1), Child = row, MaxWidth = 380, Cursor = e.DocId is null ? null : Cursors.Hand };
            card.SetResourceReference(Border.BackgroundProperty, "Surface");
            card.SetResourceReference(Border.BorderBrushProperty, "Hairline");
            if (e.DocId is { } doc)
            {
                card.ToolTip = L.T("클릭하면 캔버스에서 이 문서를 보여 줍니다");
                card.MouseLeftButtonUp += (_, _) => _host.ShowDoc(doc);
            }
            body = card;
        }
        else
        {
            var text = new TextBox
            {
                Text = e.Body,
                TextWrapping = TextWrapping.Wrap,
                IsReadOnly = true,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Padding = new Thickness(0),
                Style = (Style)Application.Current.FindResource("BareTextBox"),
            };
            if (mine) text.Foreground = Brushes.White;
            else text.SetResourceReference(ForegroundProperty, "TextPrimary");
            var bubble = new Border { CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 7, 12, 8), Child = text, MaxWidth = 420 };
            bubble.SetResourceReference(Border.BackgroundProperty, mine ? "Accent" : "HoverFill");
            body = bubble;
        }
        string state = mine && e.Kind == "text" && e.Status == "queued" ? " · " + L.T("전송 대기") : mine && e.Kind == "doc" && e.Status == "queued" ? " · " + L.T("전송 대기") : "";
        var time = new TextBlock { Text = at.ToString("t") + state, FontSize = 10.5, Margin = new Thickness(4, 2, 4, 0), HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left };
        time.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        if (state.Length > 0 && e.Error is { Length: > 0 } err) time.ToolTip = err;
        return new StackPanel
        {
            HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Margin = new Thickness(mine ? 60 : 0, 3, mine ? 0 : 60, 3),
            Children = { body, time },
        };
    }

    private void MarkRead()
    {
        if (_current is not { } id || !IsActive) return;
        if (!_unread.TryGetValue(id, out int n) || n == 0) return;
        try { _core.Do("share.chat_read", new { id }); } catch (CoreException) { }
        _unread.Remove(id);
        RefreshPeople();
        ChatRead?.Invoke();
    }

    /// <summary>A conversation was read (the main window updates its unread badge).</summary>
    public static event Action? ChatRead;

    // ------------------------------------------------------------------ sending

    private void SendText()
    {
        if (_current is not { } to) return;
        var text = _input.Text.Trim();
        if (text.Length == 0) return;
        try { _core.Call<ChatEntry>("share.chat_send", new { to, text }); }
        catch (CoreException ex) { MessageBox.Show(this, ex.Message, Title); return; }
        _input.Clear();
        _shown = "";
        ShowConversation();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _scroll.ScrollToEnd());
    }

    private void SendDocs(long[] ids)
    {
        if (_current is not { } to || ids.Length == 0) return;
        try { _core.Call<List<ShareItem>>("share.send", new { ids, to = new[] { to }, message = "", format = "fdesk" }); }
        catch (CoreException ex) { MessageBox.Show(this, ex.Message, Title); return; }
        _shown = "";
        ShowConversation();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _scroll.ScrollToEnd());
    }

    private void ShowAttachMenu(FrameworkElement anchor)
    {
        if (_current is null) return;
        var sel = _host.SelectedDocs();
        var m = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Top };
        var fromDesk = new MenuItem
        {
            Header = sel.Length > 0 ? L.F("캔버스에서 선택한 문서 보내기 ({0}개)", sel.Length) : L.T("캔버스에서 선택한 문서 보내기 (먼저 캔버스에서 문서를 선택하세요)"),
            IsEnabled = sel.Length > 0,
            Icon = MainWindow.MenuIcon(""),
        };
        fromDesk.Click += (_, _) => SendDocs(sel);
        var fromFile = new MenuItem { Header = L.T("파일에서 골라 보내기…"), Icon = MainWindow.MenuIcon("") };
        fromFile.Click += async (_, _) =>
        {
            var dlg = new OpenFileDialog { Multiselect = true, Filter = L.T("문서와 이미지|*.pdf;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.bmp;*.gif;*.webp;*.fdesk|모든 파일|*.*") };
            if (dlg.ShowDialog(this) != true) return;
            SendDocs(await _host.ImportFiles(dlg.FileNames));
        };
        m.Items.Add(fromDesk);
        m.Items.Add(fromFile);
        m.IsOpen = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (_current is null) return;
        if (e.Data.GetData("FastDesk.Cards") is long[] cards && cards.Length > 0) SendDocs(cards);
        else if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0) SendDocs(await _host.ImportFiles(files));
        e.Handled = true;
    }

    // ------------------------------------------------------------------ events

    private void OnEvent(CoreEvent e)
    {
        if (e.Type == "share" && e.What is "chat" or "chat_delivered" or "chat_failed" or "received" or "delivered" or "failed" or "paired")
        {
            if (e.What is "chat" or "paired") RefreshPeople();
            ShowConversation();
        }
        else if (e.Type == "changed" && e.What == "share") RefreshPeople();
    }

    // ------------------------------------------------------------------ helpers

    private static Button SmallButton(string text, string glyph, Action click)
    {
        var icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 13, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        var b = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, new TextBlock { Text = text } } }, Padding = new Thickness(10, 5, 10, 5) };
        b.Click += (_, _) => click();
        return b;
    }

    private static Button IconButton(string glyph, string tip)
    {
        return new Button
        {
            Content = new TextBlock { Text = glyph, FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 16 },
            ToolTip = tip,
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Bottom,
            MinWidth = 0,
        };
    }
}

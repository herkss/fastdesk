using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using FastDesk.Core;
using FastDesk.UI.Services;

namespace FastDesk.UI;

/// <summary>
/// 공유 (collaboration) window: collaborators and invitations, desks on the same network,
/// the 받은 문서 / 보낸 문서 history and my sharing profile.
/// </summary>
public sealed class ShareWindow : Window
{
    /// <summary>What the main window does for us.</summary>
    public sealed record Host(Func<long[]> SelectedDocs, Action<long> ShowDoc, Action<long[], long?> Send);

    private readonly FastDeskCore _core;
    private readonly Host _host;
    private readonly TabControl _tabs = new();
    private readonly ListBox _collabs = new() { BorderThickness = new Thickness(0) };
    private readonly ListBox _nearby = new() { BorderThickness = new Thickness(0) };
    private readonly ListBox _inbox = new() { BorderThickness = new Thickness(0), SelectionMode = SelectionMode.Extended };
    private readonly ListBox _outbox = new() { BorderThickness = new Thickness(0), SelectionMode = SelectionMode.Extended };
    private readonly StackPanel _collabActions = new() { Orientation = Orientation.Horizontal };
    private readonly TextBlock _collabDetail = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _nearbyHint = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private static ShareWindow? _open;

    public static void ShowFor(Window owner, FastDeskCore core, Host host, string tab = "collab")
    {
        if (_open is { } w)
        {
            w.Activate();
            w.Select(tab);
            return;
        }
        _open = new ShareWindow(core, host) { Owner = owner };
        _open.Closed += (_, _) => _open = null;
        _open.Select(tab);
        _open.Show();
    }

    private ShareWindow(FastDeskCore core, Host host)
    {
        _core = core;
        _host = host;
        Title = L.T("공유 · 협업자");
        Width = 720;
        Height = 560;
        MinWidth = 560;
        MinHeight = 420;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)Application.Current.FindResource(typeof(Window));
        SourceInitialized += (_, _) => WindowStyling.Apply(this);

        _tabs.Items.Add(new TabItem { Header = L.T("협업자"), Tag = "collab", Content = CollabTab() });
        _tabs.Items.Add(new TabItem { Header = L.T("같은 네트워크"), Tag = "nearby", Content = NearbyTab() });
        _tabs.Items.Add(new TabItem { Header = L.T("받은 문서"), Tag = "in", Content = HistoryTab(inbound: true) });
        _tabs.Items.Add(new TabItem { Header = L.T("보낸 문서"), Tag = "out", Content = HistoryTab(inbound: false) });
        _tabs.Items.Add(new TabItem { Header = L.T("내 정보"), Tag = "me", Content = MeTab() });
        _tabs.SelectionChanged += (_, e) => { if (e.Source == _tabs) Refresh(); };
        Content = new Border { Padding = new Thickness(12), Child = _tabs };

        EventHub.Received += OnEvent;
        Closed += (_, _) => { EventHub.Received -= OnEvent; _timer.Stop(); };
        _timer.Tick += (_, _) => { if (Tab is "nearby" or "collab") Refresh(); };
        _timer.Start();
        Loaded += (_, _) => Refresh();
    }

    private string Tab => (_tabs.SelectedItem as TabItem)?.Tag as string ?? "collab";

    private void Select(string tab)
    {
        foreach (TabItem t in _tabs.Items)
            if ((string)t.Tag == tab) t.IsSelected = true;
    }

    private void OnEvent(CoreEvent e)
    {
        if (e.Type == "share" || (e.Type == "changed" && e.What is "share" or "nearby")) Refresh();
    }

    // ------------------------------------------------------------------ collaborators

    private FrameworkElement CollabTab()
    {
        var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        top.Children.Add(Btn(L.T("이메일로 초대…"), "", () => { InviteByMail(this, _core); Refresh(); }));
        top.Children.Add(Btn(L.T("초대 코드 입력…"), "", () => { RedeemCode(this, _core); Refresh(); }));
        top.Children.Add(Btn(L.T("같은 네트워크에서 찾기"), "", () => Select("nearby")));

        _collabs.SelectionChanged += (_, _) => UpdateCollabActions();
        _collabs.MouseDoubleClick += (_, _) => { if (Sel is { Status: "active" } c) _host.Send(_host.SelectedDocs(), c.Id); };
        var empty = Hint(L.T("아직 협업자가 없습니다.\n이메일로 초대하거나, 같은 네트워크(사무실 · 집)에 있는 FastDesk를 찾아 초대하세요.\n상대가 수락하면 서로 문서를 보내고 받을 수 있습니다."));
        var bottom = new StackPanel { Margin = new Thickness(0, 8, 0, 0), Children = { _collabActions, _collabDetail } };
        _collabDetail.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var dock = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        dock.Children.Add(top);
        dock.Children.Add(bottom);
        dock.Children.Add(new Grid { Children = { Framed(_collabs), empty } });
        _collabs.Tag = empty;
        return dock;
    }

    private Collaborator? Sel => (_collabs.SelectedItem as FrameworkElement)?.Tag as Collaborator;

    private static string StatusText(Collaborator c) => c.Status switch
    {
        "active" => c.Online ? L.T("연결됨 · 온라인") : L.T("연결됨"),
        "invited" => L.T("초대함 · 상대의 수락을 기다리는 중"),
        "pending" => L.T("나를 초대했습니다 · 수락하면 연결됩니다"),
        "blocked" => L.T("차단됨"),
        _ => c.Status,
    };

    private FrameworkElement CollabRow(Collaborator c)
    {
        var dot = new Ellipse { Width = 9, Height = 9, Margin = new Thickness(2, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        dot.Fill = c.Status == "active" && c.Online ? new SolidColorBrush(Color.FromRgb(0x2e, 0xb8, 0x5c))
            : c.Status == "pending" ? new SolidColorBrush(Color.FromRgb(0xe8, 0xa3, 0x17))
            : new SolidColorBrush(Color.FromArgb(0x60, 0x80, 0x80, 0x80));
        var name = new TextBlock { Text = c.Display, FontWeight = FontWeights.SemiBold };
        var sub = Secondary($"{(c.Email.Length > 0 && c.Email != c.Display ? c.Email + " · " : "")}{StatusText(c)}");
        var right = Secondary(c.Status == "active" ? L.F("보냄 {0} · 받음 {1}", c.Sent, c.Received) : "");
        right.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(right, Dock.Right);
        var row = new DockPanel { Margin = new Thickness(4, 5, 4, 5), Tag = c };
        row.Children.Add(right);
        row.Children.Add(dot);
        row.Children.Add(new StackPanel { Children = { name, sub } });
        return row;
    }

    private void UpdateCollabActions()
    {
        _collabActions.Children.Clear();
        _collabDetail.Text = "";
        if (Sel is not { } c) return;
        switch (c.Status)
        {
            case "pending":
                _collabActions.Children.Add(Btn(L.T("수락"), "", () => { Accept(this, _core, c); Refresh(); }, accent: true));
                _collabActions.Children.Add(Btn(L.T("거절"), "", () => { Do("share.remove", new { id = c.Id }); }));
                break;
            case "active":
                _collabActions.Children.Add(Btn(L.T("문서 보내기…"), "", () => _host.Send(_host.SelectedDocs(), c.Id), accent: true));
                _collabActions.Children.Add(Btn(L.T("주고받은 문서"), "", () => { Select("in"); }));
                break;
            case "invited":
                _collabActions.Children.Add(Btn(L.T("수락 코드 입력…"), "", () => { RedeemCode(this, _core); Refresh(); }));
                _collabActions.Children.Add(Btn(L.T("초대 취소"), "", () => Do("share.remove", new { id = c.Id })));
                break;
        }
        _collabActions.Children.Add(Btn(L.T("이름 바꾸기"), "", () =>
        {
            if (Dialogs.Prompt(this, L.T("이름 바꾸기"), L.T("이 협업자를 표시할 이름:"), c.Name) is { } n) Do("share.rename", new { id = c.Id, name = n });
        }));
        if (c.Status is "active" or "blocked")
            _collabActions.Children.Add(Btn(c.Status == "blocked" ? L.T("차단 해제") : L.T("차단"), "",
                () => Do("share.block", new { id = c.Id, blocked = c.Status != "blocked" })));
        if (c.Status is "active" or "blocked")
            _collabActions.Children.Add(Btn(L.T("삭제"), "", () =>
            {
                if (MessageBox.Show(this, L.F("{0}님을 협업자에서 삭제할까요?\n주고받은 문서와 기록은 그대로 남습니다. 다시 문서를 주고받으려면 다시 초대해야 합니다.", c.Display),
                        "FastDesk", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    Do("share.remove", new { id = c.Id });
            }));
        var lines = new List<string>();
        if (c.Message.Length > 0) lines.Add(L.F("초대 메시지: {0}", c.Message));
        if (c.Fingerprint.Length > 0) lines.Add(L.F("보안 확인 코드: {0}  (상대의 화면과 같으면 안전하게 연결된 것입니다)", c.Fingerprint));
        if (c.LastSeen > 0) lines.Add(L.F("마지막 연결: {0}", When(c.LastSeen)));
        _collabDetail.Text = string.Join("\n", lines);
    }

    // ------------------------------------------------------------------ nearby

    private FrameworkElement NearbyTab()
    {
        _nearbyHint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var empty = Hint(L.T("같은 네트워크에서 FastDesk를 찾는 중…\n상대 PC에서도 FastDesk가 실행 중이어야 합니다. 보이지 않으면 [이메일로 초대]를 이용하세요."));
        _nearby.Tag = empty;
        var dock = new DockPanel();
        DockPanel.SetDock(_nearbyHint, Dock.Top);
        dock.Children.Add(_nearbyHint);
        dock.Children.Add(new Grid { Children = { Framed(_nearby), empty } });
        return dock;
    }

    private FrameworkElement NearbyRow(NearbyPeer p)
    {
        var name = new TextBlock { Text = p.Name, FontWeight = FontWeights.SemiBold };
        var sub = Secondary($"{(p.Email.Length > 0 ? p.Email + " · " : "")}{p.Addr}");
        FrameworkElement action = p.Status switch
        {
            "active" => Secondary(L.T("협업 중")),
            "invited" => Secondary(L.T("초대함 · 수락 대기")),
            "pending" => Btn(L.T("수락"), "", () => { if (Find(p.CollaboratorId) is { } c) Accept(this, _core, c); Refresh(); }, accent: true),
            "blocked" => Secondary(L.T("차단됨")),
            _ => Btn(L.T("협업 초대"), "", () =>
            {
                var msg = Dialogs.Prompt(this, L.T("협업 초대"), L.F("{0}님에게 보낼 초대 메시지 (선택):", p.Name), "");
                if (msg is null) return;
                Do("share.invite_nearby", new { device = p.Device, message = msg });
            }, accent: true),
        };
        action.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(action, Dock.Right);
        var icon = new TextBlock { Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 20, Margin = new Thickness(2, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        var row = new DockPanel { Margin = new Thickness(4, 6, 4, 6) };
        row.Children.Add(action);
        row.Children.Add(icon);
        row.Children.Add(new StackPanel { Children = { name, sub } });
        return row;
    }

    private Collaborator? Find(long? id) =>
        id is null ? null : Call<List<Collaborator>>("share.collaborators")?.FirstOrDefault(c => c.Id == id);

    // ------------------------------------------------------------------ history

    private FrameworkElement HistoryTab(bool inbound)
    {
        var list = inbound ? _inbox : _outbox;
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        ShareItem? One() => (list.SelectedItem as FrameworkElement)?.Tag as ShareItem;
        long[] Many() => list.SelectedItems.Cast<FrameworkElement>().Select(x => ((ShareItem)x.Tag).Id).ToArray();
        bar.Children.Add(Btn(L.T("데스크에서 보기"), "", () => { if (One() is { DocId: { } d }) _host.ShowDoc(d); }));
        if (inbound)
        {
            bar.Children.Add(Btn(L.T("회신…"), "", () =>
            {
                if (One() is { } it) _host.Send(it.DocId is { } d ? new[] { d } : Array.Empty<long>(), it.CollaboratorId);
            }, accent: true));
            bar.Children.Add(Btn(L.T("모두 읽음"), "", () => Do("share.mark_read", new { all = true })));
        }
        else
        {
            bar.Children.Add(Btn(L.T("다시 보내기"), "", () => { foreach (var id in Many()) Do("share.retry", new { id }); }));
            bar.Children.Add(Btn(L.T("보내기 취소"), "", () => { foreach (var id in Many()) Do("share.cancel", new { id }); }));
        }
        bar.Children.Add(Btn(L.T("기록 삭제"), "", () =>
        {
            var ids = Many();
            if (ids.Length > 0) Do("share.forget", new { ids });
        }));
        list.MouseDoubleClick += (_, _) => { if (One() is { DocId: { } d }) _host.ShowDoc(d); };
        var empty = Hint(inbound
            ? L.T("받은 문서가 없습니다.\n협업자가 보낸 문서는 왼쪽 폴더 창의 [받은 문서]에 들어오고 여기에 기록됩니다.")
            : L.T("보낸 문서가 없습니다.\n데스크에서 문서를 오른쪽 클릭 → [보내기]로 협업자에게 보낼 수 있습니다."));
        list.Tag = empty;
        var dock = new DockPanel();
        DockPanel.SetDock(bar, Dock.Bottom);
        dock.Children.Add(bar);
        dock.Children.Add(new Grid { Children = { Framed(list), empty } });
        return dock;
    }

    public static string ItemStatus(ShareItem it) => it.Status switch
    {
        "queued" when it.Attempts > 0 => L.T("대기 중 · 상대가 연결되면 자동으로 보냅니다"),
        "queued" => L.T("보내는 중…"),
        "delivered" => L.T("전송 완료"),
        "exported" => L.T("공유 파일로 저장함"),
        "cancelled" => L.T("취소됨"),
        "received" => it.Unread ? L.T("새 문서") : L.T("받음"),
        _ => it.Status,
    };

    private FrameworkElement ItemRow(ShareItem it)
    {
        bool inbound = it.Direction == "in";
        var icon = new TextBlock
        {
            Text = inbound ? "" : "",
            FontFamily = (FontFamily)FindResource("IconFont"),
            FontSize = 18,
            Margin = new Thickness(2, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        var name = new TextBlock { Text = it.Name, FontWeight = it.Unread ? FontWeights.Bold : FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var who = inbound ? L.F("보낸 사람: {0}", it.PeerName) : L.F("받는 사람: {0}", it.PeerName);
        var fmt = it.Format == "pdf" ? "PDF" : L.T("편집 가능");
        var sub = Secondary($"{who} · {When(it.Created)} · {L.F("{0}페이지", it.Pages)} · {fmt} · {PropertiesWindow.Size(it.Size)}");
        var st = Secondary(ItemStatus(it));
        st.VerticalAlignment = VerticalAlignment.Center;
        if (it.Status == "delivered" || (it.Status == "received" && it.Unread)) st.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        if (it.Error is { Length: > 0 } err && it.Status == "queued") st.ToolTip = err;
        DockPanel.SetDock(st, Dock.Right);
        var text = new StackPanel { Children = { name, sub } };
        if (it.Message.Length > 0)
        {
            var msg = new TextBlock { Text = "“" + it.Message + "”", TextWrapping = TextWrapping.Wrap, FontStyle = FontStyles.Italic, FontSize = 12, Margin = new Thickness(0, 2, 0, 0) };
            text.Children.Add(msg);
        }
        var row = new DockPanel { Margin = new Thickness(4, 6, 4, 6), Tag = it };
        row.Children.Add(st);
        row.Children.Add(icon);
        row.Children.Add(text);
        return row;
    }

    // ------------------------------------------------------------------ me

    private FrameworkElement MeTab()
    {
        var id = Call<ShareIdentity>("share.identity") ?? new ShareIdentity();
        var name = new TextBox { Text = id.Name };
        var email = new TextBox { Text = id.Email };
        bool enabled = GetSetting("share.enabled") != "false";
        var on = new CheckBox { Content = L.T("공유 사용 (같은 네트워크에 내 FastDesk 표시 · 문서 주고받기)"), IsChecked = enabled, Margin = new Thickness(0, 4, 0, 4) };
        var receive = new CheckBox { Content = L.T("협업자가 보낸 문서 받기"), IsChecked = id.Receive, Margin = new Thickness(0, 4, 0, 4) };
        var info = Secondary("");
        info.TextWrapping = TextWrapping.Wrap;
        void Info()
        {
            var me = Call<ShareIdentity>("share.identity");
            if (me is null) return;
            info.Text = me.Running
                ? L.F("이 PC의 주소: {0}", string.Join(", ", me.Addrs.Where(a => !a.StartsWith("127.")))) + "\n" +
                  L.T("처음 사용할 때 Windows 방화벽 창이 나타나면 [개인 네트워크]에서 허용을 눌러 주세요.")
                : L.T("공유가 꺼져 있습니다. 초대 코드와 공유 파일은 계속 사용할 수 있습니다.");
        }
        on.Click += (_, _) =>
        {
            SetSetting("share.enabled", on.IsChecked == true ? "true" : "false");
            try
            {
                if (on.IsChecked == true) _core.Call<int>("share.start", new { discovery = true });
                else _core.Do("share.stop");
            }
            catch (CoreException ex) { MessageBox.Show(this, ex.Message, "FastDesk"); }
            Info();
        };
        var save = new Button { Content = L.T("저장"), MinWidth = 90, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        save.Click += (_, _) =>
        {
            Do("share.set_identity", new { name = name.Text, email = email.Text, receive = receive.IsChecked == true });
            MessageBox.Show(this, L.T("저장했습니다. 새 이름은 다음 초대부터 상대에게 표시됩니다."), "FastDesk");
        };
        Info();
        var g = new Grid { Margin = new Thickness(4, 8, 4, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        void Row(string label, FrameworkElement f)
        {
            int r = g.RowDefinitions.Count;
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var t = new TextBlock { Text = L.T(label), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 5, 8, 5) };
            f.Margin = new Thickness(0, 4, 0, 4);
            Grid.SetRow(t, r);
            Grid.SetRow(f, r);
            Grid.SetColumn(f, 1);
            g.Children.Add(t);
            g.Children.Add(f);
        }
        Row("표시 이름", name);
        Row("이메일", email);
        var panel = new StackPanel { Children = { g, on, receive, save } };
        var note = Secondary(L.T("문서는 협업자에게만 종단간 암호화되어 전송되며, 중간에 서버를 거치지 않습니다. 같은 네트워크에 있지 않으면 문서를 [공유 파일로 저장]해서 이메일 · 메신저로 보내세요 — 그 파일은 받는 사람만 열 수 있습니다."));
        note.TextWrapping = TextWrapping.Wrap;
        note.Margin = new Thickness(0, 16, 0, 6);
        panel.Children.Add(note);
        panel.Children.Add(info);
        return new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    // ------------------------------------------------------------------ refresh

    private readonly Dictionary<ListBox, string> _shown = new();

    /// <summary>The 2 s timer must not rebuild rows (and swallow clicks) when nothing changed.</summary>
    private bool Unchanged(ListBox list, object? data)
    {
        var sig = System.Text.Json.JsonSerializer.Serialize(data);
        if (_shown.TryGetValue(list, out var old) && old == sig) return true;
        _shown[list] = sig;
        return false;
    }

    private void Refresh()
    {
        switch (Tab)
        {
            case "collab":
            {
                var keep = Sel?.Id;
                var data = Call<List<Collaborator>>("share.collaborators");
                // "online" flips with each beacon; compare it too, but not the seconds-old timestamp
                if (Unchanged(_collabs, data?.Select(c => new { c.Id, c.Name, c.Email, c.Status, c.Online, c.Sent, c.Received, c.Message }))) break;
                Fill(_collabs, data?.Select(CollabRow));
                foreach (FrameworkElement it in _collabs.Items)
                    if (((Collaborator)it.Tag).Id == keep) _collabs.SelectedItem = it;
                UpdateCollabActions();
                break;
            }
            case "nearby":
            {
                var me = Call<ShareIdentity>("share.identity");
                _nearbyHint.Text = me is { Running: true }
                    ? L.F("같은 네트워크에 있는 FastDesk입니다. 내 PC는 \"{0}\"(으)로 표시됩니다.", me.Name)
                    : L.T("공유가 꺼져 있어 주변을 찾을 수 없습니다. [내 정보] 탭에서 공유를 켜 주세요.");
                var peers = Call<List<NearbyPeer>>("share.nearby");
                if (Unchanged(_nearby, peers)) break;
                Fill(_nearby, peers?.Select(NearbyRow));
                break;
            }
            case "in":
                Fill(_inbox, Call<List<ShareItem>>("share.items", new { direction = "in" })?.Select(ItemRow));
                break;
            case "out":
                Fill(_outbox, Call<List<ShareItem>>("share.items", new { direction = "out" })?.Select(ItemRow));
                break;
        }
    }

    private static void Fill(ListBox list, IEnumerable<FrameworkElement>? rows)
    {
        list.Items.Clear();
        foreach (var r in rows ?? Enumerable.Empty<FrameworkElement>()) list.Items.Add(r);
        if (list.Tag is UIElement empty) empty.Visibility = list.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ shared flows (also used by the main window)

    /// <summary>이메일로 초대: make a code, then open a mail draft / copy it.</summary>
    public static void InviteByMail(Window owner, FastDeskCore core)
    {
        var w = Dialog(owner, L.T("이메일로 협업 초대"));
        var name = new TextBox();
        var email = new TextBox();
        var msg = new TextBox { Height = 60, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var form = new StackPanel();
        form.Children.Add(Label(L.T("받는 사람 이름")));
        form.Children.Add(name);
        form.Children.Add(Label(L.T("받는 사람 이메일")));
        form.Children.Add(email);
        form.Children.Add(Label(L.T("초대 메시지 (선택)")));
        form.Children.Add(msg);
        var ok = new Button { Content = L.T("초대 만들기"), IsDefault = true, MinWidth = 100, Margin = new Thickness(0, 0, 6, 0) };
        var cancel = new Button { Content = L.T("닫기"), IsCancel = true, MinWidth = 80 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0), Children = { ok, cancel } };
        var root = new StackPanel { Margin = new Thickness(20, 14, 20, 14), Children = { form, buttons } };
        w.Content = root;
        ok.Click += (_, _) =>
        {
            if (!email.Text.Contains('@')) { MessageBox.Show(w, L.T("이메일 주소를 확인하세요."), "FastDesk"); return; }
            InviteCode inv;
            try { inv = core.Call<InviteCode>("share.create_invite", new { name = name.Text, email = email.Text, message = msg.Text }); }
            catch (CoreException ex) { MessageBox.Show(w, ex.Message, "FastDesk"); return; }
            var me = core.Call<ShareIdentity>("share.identity");
            var subject = L.F("{0}님이 FastDesk 문서 공유에 초대했습니다", me.Name);
            var body = L.F("안녕하세요{0},\n\n{1}님이 FastDesk로 문서를 주고받자고 초대했습니다.\n{2}\n1. FastDesk를 설치하세요: {3}\n2. FastDesk에서 [공유] → [초대 코드 입력]을 누르고 아래 코드를 붙여넣으세요.\n\n{4}\n\n수락하면 서로 문서를 보내고 받을 수 있습니다.",
                name.Text.Length > 0 ? " " + name.Text : "", me.Name, msg.Text.Length > 0 ? "\n“" + msg.Text + "”\n" : "",
                "https://github.com/herkss/fastdesk/releases/latest", inv.Code);
            ShowCode(w, L.T("초대를 만들었습니다"), L.T("아래 내용을 이메일로 보내세요. [메일 쓰기]를 누르면 메일 프로그램이 열립니다.\n상대가 수락하면 자동으로 연결됩니다 (같은 네트워크가 아니면 상대가 보내 준 수락 코드를 [초대 코드 입력]에 붙여넣으세요)."),
                body, email.Text, subject);
            w.DialogResult = true;
        };
        w.Loaded += (_, _) => name.Focus();
        w.ShowDialog();
    }

    /// <summary>초대 코드 입력: paste an invite (→ accept) or a reply code (→ connected).</summary>
    public static void RedeemCode(Window owner, FastDeskCore core, string? text = null)
    {
        if (text is null)
        {
            text = Dialogs.Prompt(owner, L.T("초대 코드 입력"), L.T("받은 초대 코드 또는 수락 코드를 붙여넣으세요 (메일 내용 전체를 붙여넣어도 됩니다):"),
                TryClipboardCode() ?? "", multiline: true);
            if (string.IsNullOrWhiteSpace(text)) return;
        }
        Collaborator c;
        try { c = core.Call<Collaborator>("share.redeem", new { code = text }); }
        catch (CoreException ex) { MessageBox.Show(owner, ex.Message, "FastDesk"); return; }
        if (c.Status == "active")
        {
            MessageBox.Show(owner, L.F("{0}님과 연결되었습니다. 이제 서로 문서를 보내고 받을 수 있습니다.", c.Display), "FastDesk");
            return;
        }
        var msg = L.F("{0}님{1}이 협업 초대를 보냈습니다.", c.Display, c.Email.Length > 0 ? $" ({c.Email})" : "")
                  + (c.Message.Length > 0 ? "\n\n“" + c.Message + "”" : "") + "\n\n" + L.T("수락할까요?");
        switch (MessageBox.Show(owner, msg, L.T("협업 초대"), MessageBoxButton.YesNo, MessageBoxImage.Question))
        {
            case MessageBoxResult.Yes: Accept(owner, core, c); break;
            default:
                try { core.Do("share.remove", new { id = c.Id }); } catch (CoreException) { }
                break;
        }
    }

    public static void Accept(Window owner, FastDeskCore core, Collaborator c)
    {
        AcceptResult r;
        try { r = core.Call<AcceptResult>("share.accept", new { id = c.Id }); }
        catch (CoreException ex) { MessageBox.Show(owner, ex.Message, "FastDesk"); return; }
        if (r.Delivered)
        {
            MessageBox.Show(owner, L.F("{0}님과 연결되었습니다. 이제 서로 문서를 보내고 받을 수 있습니다.", c.Display), "FastDesk");
            return;
        }
        var me = core.Call<ShareIdentity>("share.identity");
        var body = L.F("{0}님의 FastDesk 초대를 수락했습니다.\nFastDesk에서 [공유] → [초대 코드 입력]에 아래 수락 코드를 붙여넣으면 연결이 완료됩니다.\n\n{1}", me.Name, r.Code);
        ShowCode(owner, L.T("수락 코드를 보내 주세요"),
            L.F("{0}님의 FastDesk에 바로 연결할 수 없었습니다 (다른 네트워크이거나 꺼져 있음).\n아래 수락 코드를 이메일로 보내 주세요. 상대가 붙여넣으면 연결이 완료됩니다.", c.Display),
            body, c.Email, L.T("FastDesk 초대 수락"));
    }

    private static string? TryClipboardCode()
    {
        try
        {
            var t = Clipboard.ContainsText() ? Clipboard.GetText() : null;
            return t is not null && (t.Contains("FDINV1.") || t.Contains("FDACC1.")) ? t : null;
        }
        catch (Exception) { return null; }
    }

    private static void ShowCode(Window owner, string title, string explain, string body, string to, string subject)
    {
        var w = Dialog(owner, title);
        w.Width = 560;
        var t = new TextBlock { Text = explain, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        var box = new TextBox { Text = body, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Height = 190, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 12 };
        var mail = new Button { Content = L.T("메일 쓰기"), IsDefault = true, MinWidth = 96, Margin = new Thickness(0, 0, 6, 0) };
        var copy = new Button { Content = L.T("복사"), MinWidth = 80, Margin = new Thickness(0, 0, 6, 0) };
        var close = new Button { Content = L.T("닫기"), IsCancel = true, MinWidth = 80 };
        mail.Click += (_, _) =>
        {
            var uri = $"mailto:{Uri.EscapeDataString(to)}?subject={Uri.EscapeDataString(subject)}&body={Uri.EscapeDataString(body.Replace("\n", "\r\n"))}";
            try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
            catch (Exception) { MessageBox.Show(w, L.T("메일 프로그램을 열 수 없습니다. [복사]를 눌러 메일에 붙여넣으세요."), "FastDesk"); }
        };
        copy.Click += (_, _) => { try { Clipboard.SetText(body); copy.Content = L.T("복사됨 ✓"); } catch (Exception) { } };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0), Children = { mail, copy, close } };
        w.Content = new StackPanel { Margin = new Thickness(20, 14, 20, 14), Children = { t, box, buttons } };
        w.ShowDialog();
    }

    // ------------------------------------------------------------------ helpers

    private static Window Dialog(Window owner, string title)
    {
        var w = new Window
        {
            Title = title,
            Owner = owner,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Style = (Style)Application.Current.FindResource(typeof(Window)),
        };
        w.SourceInitialized += (_, _) => WindowStyling.Apply(w);
        return w;
    }

    private static TextBlock Label(string s) => new() { Text = s, Margin = new Thickness(0, 8, 0, 3) };

    private T? Call<T>(string method, object? args = null) where T : class
    {
        try { return _core.Call<T>(method, args); }
        catch (CoreException) { return null; }
    }

    private void Do(string method, object args)
    {
        try { _core.Do(method, args); }
        catch (CoreException ex) { MessageBox.Show(this, ex.Message, "FastDesk"); }
        Refresh();
    }

    private string? GetSetting(string key)
    {
        try { return _core.Call<string?>("settings.get", new { key }); }
        catch (CoreException) { return null; }
    }

    private void SetSetting(string key, string value)
    {
        try { _core.Do("settings.set", new { key, value }); }
        catch (CoreException) { }
    }

    private static Button Btn(string text, string glyph, Action click, bool accent = false)
    {
        var icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 13, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        var b = new Button
        {
            Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center } } },
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 0),
            MinWidth = 0,
        };
        if (accent) icon.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        b.Click += (_, _) => click();
        return b;
    }

    private static Border Framed(ListBox list)
    {
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        list.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var b = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Child = list };
        b.SetResourceReference(Border.BorderBrushProperty, "Hairline");
        return b;
    }

    private static TextBlock Hint(string text)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(30), IsHitTestVisible = false };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        return t;
    }

    private static TextBlock Secondary(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        return t;
    }

    public static string When(long ms) =>
        ms <= 0 ? "—" : DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

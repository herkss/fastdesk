using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using FastDesk.UI.Services;

namespace FastDesk.UI;

/// <summary>
/// A user-defined ribbon / quick-access icon. Kind: "program" (run a program or open a file;
/// "{files}" in Args becomes the selected documents exported as PDFs), "folder" (open in Explorer),
/// "url" (open in the browser) or "desk_folder" (jump to a FastDesk folder; Target = folder id).
/// </summary>
public sealed record CustomShortcut(string Id, string Name, string Glyph, string Kind, string Target, string Args);

/// <summary>
/// Excel-style ribbon: a tab row (the top menu) and the icon strip of the selected tab, plus a
/// quick-access toolbar whose icons the user adds, removes and reorders, and user-defined
/// shortcuts on the "내 메뉴" tab. Layout and the quick-access list are stored in the desk settings.
/// </summary>
public partial class MainWindow
{
    private sealed record UiCommand(string Id, string Label, string Glyph, string? Tip, Action<FrameworkElement?> Run, bool Custom = false);

    private readonly Dictionary<string, UiCommand> _commands = new();
    private List<string> _quick = new();
    private List<CustomShortcut> _custom = new();
    private string _tab = "home";
    private bool _ribbonCollapsed;

    private static readonly string[] DefaultQuick = { "undo", "redo", "import", "print_desk", "preview", "split_pages", "chat" };

    /// <summary>Buttons of commands whose availability depends on the selection (ribbon + quick bar).</summary>
    private readonly List<(string Id, ButtonBase Button)> _stateful = new();

    /// <summary>Commands offered in the quick-access drop-down (like Excel's short list).</summary>
    private static readonly string[] QuickMenuIds =
        { "undo", "redo", "import", "open", "preview", "sidebar", "print_desk", "export_pdf", "send", "chat", "collaborators", "bind", "unbind", "split_pages", "ocr", "trash", "settings", "help" };

    private const string MineGroup = "내 단축 아이콘";

    private static readonly (string Id, string Name, (string Group, string[] Ids)[] Groups)[] Tabs =
    {
        ("file", "파일", new[]
        {
            ("가져오기", new[] { "import", "blank", "scan", "open_pkg" }),
            ("내보내기", new[] { "export_pdf", "export_images", "save_pkg" }),
            ("인쇄", new[] { "print_desk", "print_printer", "install_printer" }),
            ("프로그램", new[] { "settings", "exit" }),
        }),
        ("home", "홈", new[]
        {
            ("문서", new[] { "import", "blank", "open", "preview", "copy" }),
            ("묶음", new[] { "bind", "unbind", "merge", "split_pages", "split", "auto_upright" }),
            ("회전", new[] { "rotate_l", "rotate_r" }),
            ("정렬", new[] { "grid", "stack" }),
            ("도구", new[] { "tag", "ocr", "print_desk", "paper_swap", "export_pdf" }),
            ("도면 산출", new[] { "anchor_count", "sleeve_count" }),
            ("삭제", new[] { "trash" }),
        }),
        ("edit", "편집", new[]
        {
            ("기록", new[] { "undo", "redo" }),
            ("클립보드", new[] { "clip_copy", "paste", "copy" }),
            ("선택 항목", new[] { "select_all", "rename", "properties", "tag", "move" }),
            ("삭제", new[] { "trash", "restore" }),
        }),
        ("share", "공유", new[]
        {
            ("보내기", new[] { "send", "chat", "open_share" }),
            ("협업자", new[] { "collaborators", "invite", "redeem" }),
            ("기록", new[] { "share_in", "share_out" }),
        }),
        ("folder", "폴더", new[]
        {
            ("새로 만들기", new[] { "new_folder", "link_folder" }),
            ("폴더", new[] { "rename_folder", "delete_folder" }),
            ("휴지통", new[] { "delete_forever", "empty_trash" }),
        }),
        ("view", "보기", new[]
        {
            ("확대/축소", new[] { "zoom_fit", "zoom_in", "zoom_out" }),
            ("창", new[] { "preview", "sidebar" }),
            ("화면", new[] { "theme", "language", "dock", "ribbon" }),
        }),
        ("mine", "내 메뉴", new[]
        {
            (MineGroup, Array.Empty<string>()),
            ("관리", new[] { "shortcut_new", "customize" }),
        }),
        ("help", "도움말", new[]
        {
            ("도움말", new[] { "help", "homepage", "about" }),
        }),
    };

    // ------------------------------------------------------------------ setup

    private void InitRibbon()
    {
        RegisterCommands();
        _custom = LoadJson<List<CustomShortcut>>("ui.shortcuts") ?? new();
        RegisterCustom();
        _quick = LoadJson<List<string>>("ui.quick") ?? DefaultQuick.ToList();
        if (GetSetting("ui.quick_preview") != "1")
        {
            // new in this version: the preview icon joins an already customised quick bar once
            if (!_quick.Contains("preview")) _quick.Add("preview");
            SetSetting("ui.quick_preview", "1");
            SetSetting("ui.quick", JsonSerializer.Serialize(_quick));
        }
        if (GetSetting("ui.quick_chat") != "1")
        {
            // new in this version: 채팅 joins the quick bar once
            if (!_quick.Contains("chat")) _quick.Add("chat");
            SetSetting("ui.quick_chat", "1");
            SetSetting("ui.quick", JsonSerializer.Serialize(_quick));
        }
        if (GetSetting("ui.quick_split_pages") != "1")
        {
            // new in this version: "한 장씩 분할" joins the quick bar once
            if (!_quick.Contains("split_pages")) _quick.Add("split_pages");
            SetSetting("ui.quick_split_pages", "1");
            SetSetting("ui.quick", JsonSerializer.Serialize(_quick));
        }
        var tab = GetSetting("ui.ribbon_tab");
        if (Tabs.Any(t => t.Id == tab)) _tab = tab!;
        _ribbonCollapsed = GetSetting("ui.ribbon") == "collapsed";
        if (GetSetting("ui.dock") == "hidden") DockBar.Visibility = Visibility.Collapsed;

        BuildTabs();
        ShowTab(_tab);
        BuildQuickBar();
        ApplyRibbonState();
    }

    private void RegisterCommands()
    {
        void C(string id, string label, string glyph, RoutedEventHandler h, string? tip = null, string? key = null) =>
            _commands[id] = new(id, L.T(label), glyph,
                key is null ? (tip is null ? null : L.T(tip)) : $"{L.T(tip ?? label)} ({key})",
                _ => h(this, new RoutedEventArgs()));
        void D(string id, string label, string glyph, Action<FrameworkElement?> run, string? tip = null) =>
            _commands[id] = new(id, L.T(label), glyph, tip is null ? null : L.T(tip), run);

        C("import", "가져오기", "", Import_Click, "가져오기…");
        C("blank", "빈 페이지", "\uE8A5", NewBlank_Click, "빈 페이지 만들기 (용지 크기 선택)…");
        C("scan", "스캔", "", Scan_Click, "스캔…");
        C("open_pkg", ".fdesk 열기", "", OpenPackage_Click, ".fdesk 열기…");
        C("export_pdf", "PDF", "", ExportPdf_Click, "선택 항목 PDF 내보내기…");
        C("export_images", "이미지", "", ExportImages_Click, "선택 항목 이미지 내보내기…");
        C("save_pkg", ".fdesk", "", SavePackage_Click, "선택 항목 .fdesk 저장…");
        C("print_desk", "FastDesk로 인쇄", "", PrintToDesk_Click, "FastDesk로 인쇄 (데스크에 PDF로)");
        C("paper_swap", "용지 바꾸기", "\uE8B3", PaperSwap_Click, "A4 ↔ A3 처럼 다른 용지에 맞춰 복사본을 캔버스에 인쇄 (용지는 설정 → 일반에서)");
        C("print_printer", "프린터로 인쇄", "", PrintToPrinter_Click, "기본 프린터로 인쇄…");
        C("install_printer", "프린터 설치", "", InstallPrinter_Click, "FastDesk 프린터 설치…");
        C("settings", "설정", "", Settings_Click, "설정…");
        C("exit", "종료", "", Exit_Click);

        C("open", "열기", "", Open_Click, "열기 (Enter)");
        C("preview", "미리보기", "\uE8FF", Preview_Click, "선택한 문서를 오른쪽에서 페이지를 넘기며 보기 (Ctrl+P)");
        C("sidebar", "폴더 창", "\uE700", ToggleSidebar_Click, "왼쪽 폴더 창 열기 / 닫기 (Ctrl+B)");
        C("copy", "복제", "\uE8C8", Duplicate_Click, "선택 항목 복제 (Ctrl+D · Ctrl+드래그)");
        C("clip_copy", "복사", "\uE8C8", CopyToClipboard_Click, "클립보드로 복사 — 탐색기 · 바탕화면에 붙여넣기 (Ctrl+C)");
        C("paste", "붙여넣기", "\uE77F", PasteFromClipboard_Click, "붙여넣기 (Ctrl+V)");
        C("delete_forever", "영구 삭제", "\uE74D", DeleteForever_Click, "휴지통에서 선택 항목을 영구 삭제");
        C("bind", "묶기", "", Bind_Click, "선택 문서를 바인더로 묶기 — 카드를 다른 카드 위에 끌어놓아도 됩니다", key: "Ctrl+G");
        C("unbind", "풀기", "", Unbind_Click, key: "Ctrl+Shift+G");
        C("merge", "합치기", "", Merge_Click, "하나의 문서로 병합", key: "Ctrl+M");
        C("auto_upright", "자동 바로 세우기", "\uE7AD", ToggleAutoUpright_Click, "풀기·분할 때 자동 바로 세우기 켜기 / 끄기 (설정 → 일반 → 바로 세우기와 같음)");
        C("split_pages", "한 장씩", "\uE8A5", SplitPages_Click, "한 장씩 분할 — 묶음·여러 페이지 문서를 묻지 않고 한 장씩 (Ctrl+Shift+S)");
        C("split", "분할", "", SplitEvery_Click, "N쪽씩 분할", key: "Ctrl+Shift+N");
        C("rotate_l", "왼쪽 회전", "", RotateL_Click, "왼쪽으로 회전", key: "Ctrl+L");
        C("rotate_r", "오른쪽 회전", "", RotateR_Click, "오른쪽으로 회전", key: "Ctrl+R");
        C("grid", "격자", "", ArrangeGrid_Click, "격자 정렬");
        C("stack", "겹치기", "", ArrangeStack_Click);
        C("tag", "태그", "", Tag_Click, "태그…");
        C("anchor_count", "앙카 산출", "\uE8EF", AnchorCount_Click, "도면 PDF의 앙카볼트·인서트를 범례별로 셉니다 (aiwa 산출 엔진)");
        C("sleeve_count", "스리브 산출", "\uE8EF", SleeveCount_Click, "도면 PDF의 배관 스리브를 구경·벽두께별로 셉니다 (aiwa 산출 엔진)");
        C("ocr", "OCR", "", Ocr_Click, "OCR 실행");
        C("trash", "휴지통으로", "", Trash_Click, "휴지통으로 (Del)");

        C("undo", "실행취소", "", Undo_Click, "실행취소 (Ctrl+Z)");
        C("redo", "다시실행", "", Redo_Click, "다시실행 (Ctrl+Y)");
        C("select_all", "모두 선택", "", SelectAll_Click, "모두 선택 (Ctrl+A)");
        C("rename", "이름 바꾸기", "", Rename_Click, "이름 바꾸기 (F2)");
        C("properties", "등록정보", "\uE946", Properties_Click, "선택한 문서의 등록정보 (Alt+Enter)");
        C("move", "폴더로 이동", "", MoveToFolder_Click, "다른 폴더로 이동…");
        C("restore", "복원", "", Restore_Click, "휴지통에서 복원");

        C("new_folder", "새 폴더", "", NewFolder_Click, "새 폴더…");
        C("link_folder", "링크 폴더", "", NewLinkFolder_Click, "링크 폴더 추가…");
        C("rename_folder", "폴더 이름", "", RenameFolder_Click, "폴더 이름 바꾸기…");
        C("delete_folder", "폴더 삭제", "", DeleteFolder_Click);
        C("empty_trash", "휴지통 비우기", "", EmptyTrash_Click);

        C("zoom_fit", "전체 보기", "", ZoomFit_Click);
        C("zoom_in", "확대", "", ZoomIn_Click, "확대 (Ctrl++)");
        C("zoom_out", "축소", "", ZoomOut_Click, "축소 (Ctrl+-)");
        D("theme", "테마", "", ShowThemeMenu);
        D("language", "언어", "", ShowLanguageMenu);
        C("dock", "도구 막대", "", ToggleDock_Click, "데스크 아래 도구 막대 표시 / 숨기기");
        C("ribbon", "리본 접기", "", ToggleRibbon_Click, "리본 접기 / 펼치기 (Ctrl+F1)");

        D("shortcut_new", "새 단축 아이콘", "", _ => EditShortcut(null), "프로그램 · 파일 · 폴더 · 웹 주소를 여는 단축 아이콘 만들기");
        D("customize", "사용자 지정", "", _ => ShowCustomize(), "빠른 실행 도구 모음과 단축 아이콘 관리");
        C("send", "보내기", "\uE724", Send_Click, "선택한 문서를 협업자에게 보내기…");
        C("open_share", "공유 파일 열기", "\uE8E5", OpenShareFile_Click, "받은 공유 파일(.fdshare) 열기…");
        C("chat", "채팅", "\uE8BD", Chat_Click, "협업자와 채팅 — 대화하면서 문서도 보냅니다");
        C("collaborators", "협업자", "\uE716", Collaborators_Click, "협업자 · 같은 네트워크 · 주고받은 문서");
        C("invite", "이메일로 초대", "\uE715", InviteByMail_Click, "이메일로 협업자 초대…");
        C("redeem", "초대 코드 입력", "\uE77F", RedeemCode_Click, "받은 초대 코드 · 수락 코드 붙여넣기…");
        C("share_in", "받은 문서", "\uE896", ShareHistoryIn_Click, "받은 문서 기록");
        C("share_out", "보낸 문서", "\uE898", ShareHistoryOut_Click, "보낸 문서 기록 · 전송 상태");


        C("help", "도움말", "", Help_Click, "도움말 보기 (F1)");
        C("homepage", "홈페이지", "", Homepage_Click, "홈페이지 방문 (www.herks.co.kr)");
        C("about", "정보", "", About_Click, "FastDesk 정보");
    }

    /// <summary>Enable/disable selection-dependent icons (e.g. "N쪽씩 분할" needs a document with 2+ pages).</summary>
    private void UpdateCommandStates()
    {
        var sel = Desk.SelectedDocs.ToList();
        bool inTrash = InTrash;
        bool Enabled(string id) => id switch
        {
            "split" => sel.Any(d => !d.IsBinder && d.PageCount > 1),
            "split_pages" => sel.Any(d => d.PageCount > 1) && !inTrash && _remote is null,
            "unbind" => sel.Any(d => d.IsBinder),
            "anchor_count" or "sleeve_count" => sel.Count > 0 && _remote is null,
            "bind" => sel.Count > 1 && !inTrash,
            "merge" => (sel.Count > 1 || sel.Any(d => d.IsBinder)) && !inTrash,
            "restore" or "delete_forever" => inTrash && sel.Count > 0,
            "copy" => sel.Count > 0 && !inTrash && _view == ViewKind.Folder,
            "clip_copy" => sel.Count > 0,
            "send" => sel.Count > 0 && !inTrash,
            _ => true,
        };
        foreach (var (id, b) in _stateful) b.IsEnabled = Enabled(id);
        DockSplit.IsEnabled = Enabled("split");
        DockUnbind.IsEnabled = Enabled("unbind");
    }

    private static readonly HashSet<string> StatefulIds = new() { "anchor_count", "sleeve_count", "split", "split_pages", "unbind", "bind", "merge", "restore", "delete_forever", "copy", "clip_copy", "send" };

    private void TrackState(string id, ButtonBase b, bool quick)
    {
        if (!StatefulIds.Contains(id)) return;
        _stateful.Add((id, b));
        (quick ? _statefulQuick : _statefulRibbon).Add(b);
    }

    private readonly HashSet<ButtonBase> _statefulQuick = new(), _statefulRibbon = new();

    private void ForgetState(HashSet<ButtonBase> set)
    {
        _stateful.RemoveAll(x => set.Contains(x.Button));
        set.Clear();
    }

    private void RegisterCustom()
    {
        foreach (var id in _commands.Keys.Where(k => k.StartsWith("custom:")).ToList()) _commands.Remove(id);
        foreach (var sc in _custom)
            _commands[sc.Id] = new(sc.Id, sc.Name, sc.Glyph, ShortcutTip(sc), _ => RunShortcut(sc), Custom: true);
    }

    private static string ShortcutTip(CustomShortcut sc) => sc.Kind switch
    {
        "desk_folder" => sc.Name,
        _ => $"{sc.Name}\n{sc.Target}{(string.IsNullOrWhiteSpace(sc.Args) ? "" : " " + sc.Args)}",
    };

    // ------------------------------------------------------------------ settings

    private string? GetSetting(string key)
    {
        try { return _core.Call<string?>("settings.get", new { key }); }
        catch (Exception) { return null; }
    }

    private void SetSetting(string key, string value)
    {
        try { _core.Do("settings.set", new { key, value }); }
        catch (Exception) { }
    }

    private T? LoadJson<T>(string key) where T : class
    {
        try { return GetSetting(key) is { Length: > 0 } json ? JsonSerializer.Deserialize<T>(json) : null; }
        catch (JsonException) { return null; }
    }

    private void SaveQuick()
    {
        SetSetting("ui.quick", JsonSerializer.Serialize(_quick));
        BuildQuickBar();
        if (_tab == "mine") ShowTab(_tab);
    }

    private void SaveShortcuts()
    {
        SetSetting("ui.shortcuts", JsonSerializer.Serialize(_custom));
        RegisterCustom();
        _quick.RemoveAll(id => !_commands.ContainsKey(id));
        SaveQuick();
        ShowTab(_tab);
    }

    // ------------------------------------------------------------------ ribbon

    private void BuildTabs()
    {
        RibbonTabs.Children.Clear();
        foreach (var t in Tabs)
        {
            var rb = new RadioButton { Style = (Style)FindResource("RibbonTab"), Content = L.T(t.Name), Tag = t.Id, IsChecked = t.Id == _tab };
            rb.PreviewMouseLeftButtonDown += (_, e) =>
            {
                // Clicking the active tab folds/unfolds the ribbon (like double-clicking a tab in Excel).
                if (rb.IsChecked == true)
                {
                    SetRibbonCollapsed(!_ribbonCollapsed);
                    e.Handled = true;
                }
                else if (_ribbonCollapsed) SetRibbonCollapsed(false);
            };
            rb.Checked += (_, _) =>
            {
                _tab = t.Id;
                SetSetting("ui.ribbon_tab", t.Id);
                ShowTab(t.Id);
            };
            RibbonTabs.Children.Add(rb);
        }
    }

    private void ShowTab(string id)
    {
        ForgetState(_statefulRibbon);
        var tab = Tabs.First(t => t.Id == id);
        var strip = new StackPanel { Orientation = Orientation.Horizontal };
        bool first = true;
        foreach (var (group, ids) in tab.Groups)
        {
            var cmds = group == MineGroup
                ? _custom.Select(c => _commands[c.Id]).ToList()
                : ids.Where(_commands.ContainsKey).Select(i => _commands[i]).ToList();
            if (!first) strip.Children.Add(new Border { Style = (Style)FindResource("RibbonSep") });
            first = false;

            var g = new StackPanel { VerticalAlignment = VerticalAlignment.Stretch };
            var row = new StackPanel { Orientation = Orientation.Horizontal, MinHeight = 44 };
            foreach (var c in cmds) row.Children.Add(RibbonButton(c));
            if (cmds.Count == 0 && group == MineGroup)
            {
                var hint = new TextBlock
                {
                    Text = L.T("[새 단축 아이콘]으로 자주 쓰는 프로그램 · 폴더 · 웹 주소를 등록하세요."),
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 8, 0),
                };
                hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                row.Children.Add(hint);
            }
            g.Children.Add(row);
            g.Children.Add(new TextBlock { Text = L.T(group), Style = (Style)FindResource("RibbonGroupLabel") });
            strip.Children.Add(g);
        }
        if (IsLoaded) Dispatcher.BeginInvoke(UpdateCommandStates);
        RibbonHost.Content = new ScrollViewer
        {
            Content = strip,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }

    private Button RibbonButton(UiCommand c)
    {
        var b = new Button
        {
            Style = (Style)FindResource(Appearance.RibbonStyle switch { "button" => "RibbonButtonBoxed", "tile" => "RibbonButtonTile", _ => "RibbonButton" }),
            Tag = c.Glyph,
            Content = c.Id == "ribbon" && _ribbonCollapsed ? L.T("리본 펼치기")
                : c.Id == "auto_upright" ? (AutoUpright ? L.T("자동 바로 세우기: 켬") : L.T("자동 바로 세우기: 끔"))
                : c.Label,
            ToolTip = c.Tip ?? c.Label,
        };
        if (c.Id == "rotate_l")
        {
            // mirror the rotate glyph for "left"
            b.Loaded += (_, _) =>
            {
                if (b.Template.FindName("Icon", b) is TextBlock icon)
                {
                    icon.RenderTransformOrigin = new Point(0.5, 0.5);
                    icon.RenderTransform = new ScaleTransform(-1, 1);
                }
            };
        }
        b.Click += (_, _) => c.Run(b);
        b.ContextMenu = new ContextMenu();
        b.ContextMenuOpening += (_, _) => FillCommandMenu(b.ContextMenu, c, inQuickBar: false);
        TrackState(c.Id, b, quick: false);
        return b;
    }

    /// <summary>Right-click menu of a ribbon or quick-access icon.</summary>
    private void FillCommandMenu(ContextMenu menu, UiCommand c, bool inQuickBar)
    {
        menu.Items.Clear();
        MenuItem Item(string text, Action a)
        {
            var m = new MenuItem { Header = text };
            m.Click += (_, _) => a();
            menu.Items.Add(m);
            return m;
        }
        int at = _quick.IndexOf(c.Id);
        if (at < 0) Item(L.T("빠른 실행 도구 모음에 추가"), () => { _quick.Add(c.Id); SaveQuick(); });
        else Item(L.T("빠른 실행 도구 모음에서 제거"), () => { _quick.Remove(c.Id); SaveQuick(); });
        if (inQuickBar)
        {
            Item(L.T("왼쪽으로 이동"), () => MoveQuick(c.Id, -1)).IsEnabled = at > 0;
            Item(L.T("오른쪽으로 이동"), () => MoveQuick(c.Id, +1)).IsEnabled = at >= 0 && at < _quick.Count - 1;
        }
        if (c.Custom && _custom.FirstOrDefault(x => x.Id == c.Id) is { } sc)
        {
            menu.Items.Add(new Separator());
            Item(L.T("단축 아이콘 편집…"), () => EditShortcut(sc));
            Item(L.T("단축 아이콘 삭제"), () => DeleteShortcut(sc));
        }
        menu.Items.Add(new Separator());
        Item(L.T("사용자 지정…"), ShowCustomize);
    }

    private void MoveQuick(string id, int delta)
    {
        int i = _quick.IndexOf(id), j = i + delta;
        if (i < 0 || j < 0 || j >= _quick.Count) return;
        (_quick[i], _quick[j]) = (_quick[j], _quick[i]);
        SaveQuick();
    }

    private void SetRibbonCollapsed(bool collapsed)
    {
        _ribbonCollapsed = collapsed;
        SetSetting("ui.ribbon", collapsed ? "collapsed" : "expanded");
        ApplyRibbonState();
    }

    private void ApplyRibbonState()
    {
        RibbonBody.Visibility = _ribbonCollapsed ? Visibility.Collapsed : Visibility.Visible;
        RibbonToggleIcon.Text = _ribbonCollapsed ? "" : "";
        if (_tab == "view") ShowTab(_tab);
    }

    private void ToggleRibbon_Click(object s, RoutedEventArgs e) => SetRibbonCollapsed(!_ribbonCollapsed);

    private void ToggleDock_Click(object s, RoutedEventArgs e)
    {
        bool show = DockBar.Visibility != Visibility.Visible;
        DockBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SetSetting("ui.dock", show ? "shown" : "hidden");
    }

    // ------------------------------------------------------------------ quick-access toolbar

    private void BuildQuickBar()
    {
        QuickBar.Children.Clear();
        ForgetState(_statefulQuick);
        foreach (var id in _quick)
        {
            if (!_commands.TryGetValue(id, out var c)) continue;
            var b = new Button
            {
                Style = (Style)FindResource("ToolButton"),
                Padding = new Thickness(7, 4, 7, 4),
                ToolTip = c.Tip ?? c.Label,
                Content = new TextBlock { Text = c.Glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14 },
            };
            b.Click += (_, _) => c.Run(b);
            b.ContextMenu = new ContextMenu();
            b.ContextMenuOpening += (_, _) => FillCommandMenu(b.ContextMenu, c, inQuickBar: true);
            TrackState(c.Id, b, quick: true);
            QuickBar.Children.Add(b);
        }
        if (IsLoaded) UpdateCommandStates();
    }

    /// <summary>The ▾ after the quick-access icons: tick commands on/off, or open the full editor.</summary>
    private void QuickBarMenu_Click(object s, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)s, Placement = PlacementMode.Bottom };
        var header = new MenuItem { Header = L.T("빠른 실행 도구 모음 사용자 지정"), IsEnabled = false };
        menu.Items.Add(header);
        foreach (var id in QuickMenuIds.Concat(_custom.Select(c => c.Id)))
        {
            if (!_commands.TryGetValue(id, out var c)) continue;
            var m = new MenuItem { Header = c.Label, IsCheckable = true, IsChecked = _quick.Contains(id) };
            m.Click += (_, _) =>
            {
                if (m.IsChecked) { if (!_quick.Contains(id)) _quick.Add(id); }
                else _quick.Remove(id);
                SaveQuick();
            };
            menu.Items.Add(m);
        }
        menu.Items.Add(new Separator());
        var more = new MenuItem { Header = L.T("기타 명령…") };
        more.Click += (_, _) => ShowCustomize();
        menu.Items.Add(more);
        var fold = new MenuItem { Header = L.T(_ribbonCollapsed ? "리본 펼치기" : "리본 접기") };
        fold.Click += (_, _) => SetRibbonCollapsed(!_ribbonCollapsed);
        menu.Items.Add(fold);
        menu.IsOpen = true;
    }

    // ------------------------------------------------------------------ theme / language drop-downs

    private static void OpenBelow(ContextMenu menu, FrameworkElement? anchor)
    {
        menu.PlacementTarget = anchor;
        menu.Placement = anchor is null ? PlacementMode.MousePoint : PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void ShowThemeMenu(FrameworkElement? anchor)
    {
        var menu = new ContextMenu();
        foreach (var t in Themes.All)
        {
            var m = new MenuItem { Header = L.T(t.Name), IsCheckable = true, IsChecked = t.Id == Themes.Current.Id };
            m.Click += (_, _) => App.SetTheme(t.Id);
            menu.Items.Add(m);
        }
        OpenBelow(menu, anchor);
    }

    private void ShowLanguageMenu(FrameworkElement? anchor)
    {
        var saved = GetSetting("ui.language") ?? "system";
        var menu = new ContextMenu();
        foreach (var (code, native) in L.Languages)
        {
            var header = code == "system" ? L.F("시스템 설정 따름 ({0})", L.NativeName(L.SystemCode)) : native;
            var m = new MenuItem { Header = header, IsCheckable = true, IsChecked = code == saved };
            m.Click += (_, _) => App.SetLanguage(code, this);
            menu.Items.Add(m);
        }
        OpenBelow(menu, anchor);
    }

    // ------------------------------------------------------------------ custom shortcuts

    private void EditShortcut(CustomShortcut? existing)
    {
        if (ShortcutDialog.Edit(this, existing, _folders) is not { } sc) return;
        int i = existing is null ? -1 : _custom.FindIndex(c => c.Id == existing.Id);
        if (i >= 0) _custom[i] = sc;
        else
        {
            _custom.Add(sc);
            if (!_quick.Contains(sc.Id)) _quick.Add(sc.Id); // new icons also go to the quick-access bar
        }
        SaveShortcuts();
        Status(L.F("단축 아이콘 '{0}'을(를) 저장했습니다.", sc.Name));
    }

    private void DeleteShortcut(CustomShortcut sc)
    {
        if (MessageBox.Show(this, L.F("단축 아이콘 '{0}'을(를) 삭제할까요?", sc.Name), "FastDesk", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        _custom.RemoveAll(c => c.Id == sc.Id);
        SaveShortcuts();
    }

    private async void RunShortcut(CustomShortcut sc)
    {
        try
        {
            switch (sc.Kind)
            {
                case "folder":
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{sc.Target}\"") { UseShellExecute = true });
                    break;
                case "url":
                    var url = sc.Target.Contains("://") ? sc.Target : "http://" + sc.Target;
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                    break;
                case "desk_folder":
                    if (long.TryParse(sc.Target, out var fid) && !SelectTreeTag(("folder", fid)))
                        Status(L.T("폴더를 찾을 수 없습니다. 단축 아이콘을 다시 설정하세요."), error: true);
                    break;
                default:
                    var args = sc.Args ?? "";
                    if (args.Contains("{files}"))
                    {
                        var files = await ExportSelectionForShortcut();
                        if (files is null) return;
                        args = args.Replace("{files}", string.Join(" ", files.Select(f => $"\"{f}\"")));
                    }
                    Process.Start(new ProcessStartInfo(sc.Target, args) { UseShellExecute = true });
                    break;
            }
        }
        catch (Exception ex)
        {
            Status($"{sc.Name}: {ex.Message}", error: true);
        }
    }

    /// <summary>Selected documents as flattened PDFs in a temp folder (for "{files}").</summary>
    private async Task<List<string>?> ExportSelectionForShortcut()
    {
        var docs = Desk.SelectedDocs.ToList();
        if (docs.Count == 0)
        {
            Status(L.T("먼저 문서를 선택하세요."), error: true);
            return null;
        }
        var dir = Path.Combine(Path.GetTempPath(), "FastDeskShortcut", DateTime.Now.Ticks.ToString());
        Directory.CreateDirectory(dir);
        var files = new List<string>();
        bool ok = await TryAsync(async () =>
        {
            foreach (var d in docs)
            {
                var path = Path.Combine(dir, ViewerWindow.DeskFileName(d.Name) + ".pdf");
                await _core.DoAsync("export.pdf", new { ids = new[] { d.Id }, path, mode = "flatten" });
                files.Add(path);
            }
        }, L.T("인쇄용 PDF 만드는 중…"));
        return ok ? files : null;
    }

    // ------------------------------------------------------------------ customize dialog

    /// <summary>Excel-like editor: all commands on the left, the quick-access bar on the right.</summary>
    private void ShowCustomize()
    {
        var w = new Window
        {
            Title = L.T("빠른 실행 도구 모음 · 단축 아이콘 사용자 지정"),
            Owner = this,
            Width = 680,
            Height = 520,
            MinWidth = 560,
            MinHeight = 400,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Style = (Style)FindResource(typeof(Window)),
        };
        w.SourceInitialized += (_, _) => WindowStyling.Apply(w);

        ListBoxItem Row(UiCommand c)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = new TextBlock { Text = c.Glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14, Width = 26, VerticalAlignment = VerticalAlignment.Center };
            icon.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            p.Children.Add(icon);
            p.Children.Add(new TextBlock { Text = c.Label + (c.Custom ? "  ★" : ""), VerticalAlignment = VerticalAlignment.Center });
            return new ListBoxItem { Content = p, Tag = c.Id, ToolTip = c.Tip ?? c.Label };
        }

        var all = new ListBox();
        var quick = new ListBox();
        var working = _quick.ToList();
        void Refill()
        {
            var sel = (all.SelectedItem as ListBoxItem)?.Tag;
            all.Items.Clear();
            // every command once, in ribbon order, custom shortcuts last
            var seen = new HashSet<string>();
            foreach (var id in Tabs.SelectMany(t => t.Groups).SelectMany(g => g.Ids).Concat(_custom.Select(c => c.Id)))
                if (seen.Add(id) && _commands.TryGetValue(id, out var c)) all.Items.Add(Row(c));
            foreach (ListBoxItem it in all.Items) if (Equals(it.Tag, sel)) all.SelectedItem = it;
            var qsel = (quick.SelectedItem as ListBoxItem)?.Tag;
            quick.Items.Clear();
            working.RemoveAll(id => !_commands.ContainsKey(id));
            foreach (var id in working) quick.Items.Add(Row(_commands[id]));
            foreach (ListBoxItem it in quick.Items) if (Equals(it.Tag, qsel)) quick.SelectedItem = it;
        }
        Refill();

        Button Btn(string text, Action a)
        {
            var b = new Button { Content = text, MinWidth = 96, Margin = new Thickness(0, 3, 0, 3) };
            b.Click += (_, _) => a();
            return b;
        }
        string? Sel(ListBox l) => (l.SelectedItem as ListBoxItem)?.Tag as string;

        var mid = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0) };
        mid.Children.Add(Btn(L.T("추가 ▶"), () => { if (Sel(all) is { } id && !working.Contains(id)) { working.Add(id); Refill(); } }));
        mid.Children.Add(Btn(L.T("◀ 제거"), () => { if (Sel(quick) is { } id) { working.Remove(id); Refill(); } }));
        mid.Children.Add(Btn(L.T("위로"), () => Shift(-1)));
        mid.Children.Add(Btn(L.T("아래로"), () => Shift(+1)));
        mid.Children.Add(Btn(L.T("기본값"), () => { working = DefaultQuick.ToList(); Refill(); }));
        void Shift(int d)
        {
            if (Sel(quick) is not { } id) return;
            int i = working.IndexOf(id), j = i + d;
            if (j < 0 || j >= working.Count) return;
            (working[i], working[j]) = (working[j], working[i]);
            Refill();
        }
        all.MouseDoubleClick += (_, _) => { if (Sel(all) is { } id && !working.Contains(id)) { working.Add(id); Refill(); } };
        quick.MouseDoubleClick += (_, _) => { if (Sel(quick) is { } id) { working.Remove(id); Refill(); } };

        FrameworkElement Column(string title, ListBox list)
        {
            var d = new DockPanel();
            var t = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
            DockPanel.SetDock(t, Dock.Top);
            d.Children.Add(t);
            var frame = new Border { BorderThickness = new Thickness(1), Child = list, Padding = new Thickness(2) };
            frame.SetResourceReference(Border.BorderBrushProperty, "Hairline");
            frame.SetResourceReference(Border.BackgroundProperty, "Surface");
            frame.SetResourceReference(Border.CornerRadiusProperty, "R.Control");
            d.Children.Add(frame);
            return d;
        }

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var left = Column(L.T("명령 (★ = 내 단축 아이콘)"), all);
        var right = Column(L.T("빠른 실행 도구 모음"), quick);
        Grid.SetColumn(mid, 1);
        Grid.SetColumn(right, 2);
        grid.Children.Add(left);
        grid.Children.Add(mid);
        grid.Children.Add(right);

        // custom shortcut management under the lists
        var custom = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        custom.Children.Add(Btn(L.T("새 단축 아이콘…"), () => { EditShortcut(null); working = _quick.ToList(); Refill(); }));
        custom.Children.Add(Btn(L.T("편집…"), () =>
        {
            if (Sel(all) is { } id && _custom.FirstOrDefault(c => c.Id == id) is { } sc) { EditShortcut(sc); Refill(); }
            else MessageBox.Show(w, L.T("왼쪽 목록에서 ★ 단축 아이콘을 선택하세요."), "FastDesk");
        }));
        custom.Children.Add(Btn(L.T("삭제"), () =>
        {
            if (Sel(all) is { } id && _custom.FirstOrDefault(c => c.Id == id) is { } sc) { DeleteShortcut(sc); working.Remove(id); Refill(); }
            else MessageBox.Show(w, L.T("왼쪽 목록에서 ★ 단축 아이콘을 선택하세요."), "FastDesk");
        }));
        foreach (Button b in custom.Children) b.Margin = new Thickness(0, 0, 6, 0);

        var ok = new Button { Content = L.T("확인"), IsDefault = true, MinWidth = 84 };
        ok.Click += (_, _) => { _quick = working; SaveQuick(); w.Close(); };
        var cancel = new Button { Content = L.T("취소"), IsCancel = true, MinWidth = 80 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var root = new DockPanel { Margin = new Thickness(18, 14, 18, 14) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        DockPanel.SetDock(custom, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(custom);
        root.Children.Add(grid);
        w.Content = root;
        w.ShowDialog();
    }
}

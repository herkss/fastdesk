using System.Windows;
using System.Windows.Controls;
using FastDesk.Core;
using Microsoft.Win32;

namespace FastDesk.UI;

/// <summary>Watched folders, virtual-printer options and OCR settings.</summary>
public sealed class SettingsWindow : Window
{
    private readonly FastDeskCore _core;
    private readonly List<Folder> _folders;
    private readonly ListBox _watchList = new() { Height = 150 };

    public SettingsWindow(FastDeskCore core, List<Folder> folders)
    {
        _core = core;
        _folders = folders;
        Title = L.T("설정");
        Width = 560;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Style = (Style)Application.Current.FindResource(typeof(Window));
        SourceInitialized += (_, _) => Services.WindowStyling.Apply(this);

        var status = core.Status();
        var root = new StackPanel { Margin = new Thickness(20, 12, 20, 16) };

        root.Children.Add(Header(L.T("일반")));
        var general = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        general.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        general.ColumnDefinitions.Add(new ColumnDefinition());
        var langBox = new ComboBox { MinWidth = 240, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var (code, native) in L.Languages)
            langBox.Items.Add(new ComboBoxItem
            {
                Tag = code,
                Content = code == "system" ? L.F("시스템 설정 따름 ({0})", L.NativeName(L.SystemCode)) : native,
                IsSelected = code == (core.Call<string?>("settings.get", new { key = "ui.language" }) ?? "system"),
            });
        langBox.SelectionChanged += (_, _) =>
        {
            if (IsLoaded && langBox.SelectedItem is ComboBoxItem { Tag: string code }) App.SetLanguage(code, this);
        };
        var themeBox = new ComboBox { MinWidth = 240, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var t in Services.Themes.All)
            themeBox.Items.Add(new ComboBoxItem { Tag = t.Id, Content = L.T(t.Name), IsSelected = t.Id == Services.Themes.Current.Id });
        themeBox.SelectionChanged += (_, _) =>
        {
            if (themeBox.SelectedItem is ComboBoxItem { Tag: string id }) App.SetTheme(id);
        };
        void GeneralRow(int row, string label, UIElement c)
        {
            general.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var t = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 8, 3) };
            Grid.SetRow(t, row);
            Grid.SetRow(c, row);
            Grid.SetColumn(c, 1);
            general.Children.Add(t);
            general.Children.Add(c);
        }
        GeneralRow(0, L.T("언어"), langBox);
        GeneralRow(1, L.T("테마"), themeBox);
        ComboBox LookBox(string key, (string Id, string Name)[] items, string current)
        {
            var box = new ComboBox { MinWidth = 240, HorizontalAlignment = HorizontalAlignment.Left };
            foreach (var (id, name) in items)
                box.Items.Add(new ComboBoxItem { Tag = id, Content = L.T(name), IsSelected = id == current });
            box.SelectionChanged += (_, _) =>
            {
                if (box.SelectedItem is ComboBoxItem { Tag: string id }) App.SetAppearance(key, id);
            };
            return box;
        }
        GeneralRow(2, L.T("캔버스 바탕"), LookBox("ui.grid", Services.Appearance.Grids, Services.Appearance.Grid));
        GeneralRow(3, L.T("화면 고정 모양"), LookBox("ui.lock_style", Services.Appearance.LockStyles, Services.Appearance.LockStyle));
        GeneralRow(4, L.T("메뉴 아이콘"), LookBox("ui.ribbon_style", Services.Appearance.RibbonStyles, Services.Appearance.RibbonStyle));
        var upright = new CheckBox
        {
            Content = L.T("묶음을 풀거나 분할할 때 내용이 바로 보이도록 페이지 자동 회전"),
            IsChecked = core.Call<string?>("settings.get", new { key = "desk.auto_upright" }) != "0",
        };
        upright.Click += (_, _) => core.Do("settings.set", new { key = "desk.auto_upright", value = upright.IsChecked == true ? "1" : "0" });
        GeneralRow(5, L.T("바로 세우기"), upright);
        // 용지 바꾸기 (A4 ↔ A3): the two papers of the card menu item
        var (paperA, paperB) = Services.PaperSwap.Pair(core);
        ComboBox PaperBox(string sel)
        {
            var box = new ComboBox { MinWidth = 90 };
            foreach (var p in Services.PaperSwap.Papers) box.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p.Name, IsSelected = p.Name == sel });
            return box;
        }
        var boxA = PaperBox(paperA); var boxB = PaperBox(paperB);
        void SavePaper()
        {
            if (boxA.SelectedItem is ComboBoxItem { Tag: string a } && boxB.SelectedItem is ComboBoxItem { Tag: string b } && a != b)
                Services.PaperSwap.SavePair(core, a, b);
        }
        boxA.SelectionChanged += (_, _) => SavePaper();
        boxB.SelectionChanged += (_, _) => SavePaper();
        var paperRow = new StackPanel { Orientation = Orientation.Horizontal };
        paperRow.Children.Add(boxA);
        paperRow.Children.Add(new TextBlock { Text = "  ↔  ", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold });
        paperRow.Children.Add(boxB);
        paperRow.Children.Add(new TextBlock { Text = "  " + L.T("(카드 우클릭 메뉴의 용지 바꾸기)"), VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 });
        GeneralRow(6, L.T("용지 바꾸기"), paperRow);
        root.Children.Add(general);
        var themeNote = new TextBlock { Text = L.T("테마와 모양은 바로 적용됩니다."), FontSize = 11, Margin = new Thickness(90, 0, 0, 0) };
        themeNote.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        root.Children.Add(themeNote);

        root.Children.Add(Header(L.T("감시 폴더 (자동 가져오기)")));
        root.Children.Add(_watchList);
        var wb = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        wb.Children.Add(Btn(L.T("추가…"), AddWatch));
        wb.Children.Add(Btn(L.T("제거"), RemoveWatch));
        root.Children.Add(wb);

        root.Children.Add(Header(L.T("FastDesk 가상 프린터")));
        root.Children.Add(new TextBlock
        {
            Text = L.T("브라우저·엑셀 등 어떤 프로그램에서든 인쇄 대화상자에서 \"FastDesk\"를 고르면, 지금 FastDesk에서 보고 있는 데스크에 PDF 문서로 들어옵니다."),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6),
        });
        var printerStatus = new TextBlock { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
        void RefreshPrinter() => printerStatus.Text = L.T("상태: ") + Services.PrinterSetup.StatusText;
        RefreshPrinter();
        root.Children.Add(printerStatus);
        var pb = new StackPanel { Orientation = Orientation.Horizontal };
        var install = Btn(L.T("설치 / 복구"), async () =>
        {
            try
            {
                printerStatus.Text = L.T("설치 중… (관리자 확인 창에서 '예'를 눌러 주세요)");
                await Services.PrinterSetup.InstallAsync(status.InboxDir);
                RefreshPrinter();
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "FastDesk"); RefreshPrinter(); }
        });
        install.IsDefault = false;
        pb.Children.Add(install);
        pb.Children.Add(Btn(L.T("테스트 인쇄"), () =>
        {
            Services.PrinterSetup.EnsureAgent(status.InboxDir);
            Services.PrinterSetup.PrintTestPage();
        }));
        pb.Children.Add(Btn(L.T("제거"), async () =>
        {
            if (MessageBox.Show(this, L.T("FastDesk 프린터를 제거할까요?"), "FastDesk", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            await Services.PrinterSetup.UninstallAsync();
            RefreshPrinter();
        }));
        root.Children.Add(pb);

        root.Children.Add(Header("OCR"));
        root.Children.Add(new TextBlock { Text = status.Ocr ? L.T("엔진: Tesseract (로컬)") : L.T("엔진: Windows OCR (Tesseract 미설치)") });
        var langs = new TextBox { Text = status.OcrLangs, Margin = new Thickness(0, 4, 0, 0) };
        langs.LostFocus += (_, _) => core.Do("ocr.set_langs", new { langs = langs.Text.Trim() });
        root.Children.Add(new TextBlock { Text = L.T("Tesseract 언어 (예: kor+jpn+eng)"), Margin = new Thickness(0, 6, 0, 0) });
        root.Children.Add(langs);

        var close = Btn(L.T("닫기"), () => Close());
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Margin = new Thickness(0, 14, 0, 0);
        root.Children.Add(close);
        Content = root;
        ReloadWatches();
    }

    private static TextBlock Header(string t) => new() { Text = t, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) };

    private static Button Btn(string t, Action a)
    {
        var b = new Button { Content = t, MinWidth = 80, Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(8, 3, 8, 3) };
        b.Click += (_, _) => a();
        return b;
    }

    private void ReloadWatches()
    {
        var names = _folders.ToDictionary(f => f.Id, f => f.Kind == "workspace" ? L.T("작업 공간") : f.Kind == "inbox" ? L.T("수신함") : f.Name);
        _watchList.ItemsSource = _core.Call<List<WatchedFolder>>("watch.list")
            .Select(w => new ListBoxItem
            {
                Tag = w.Id,
                Content = $"{w.Path}  →  {names.GetValueOrDefault(w.TargetFolderId, "?")}" + (w.Tags.Count > 0 ? $"  #{string.Join(" #", w.Tags)}" : "") + (w.AutoOcr ? "  [OCR]" : ""),
            }).ToList();
    }

    private void AddWatch()
    {
        var dlg = new OpenFolderDialog { Title = L.T("감시할 폴더") };
        if (dlg.ShowDialog(this) != true) return;
        var target = Dialogs.ChooseFolder(this, _folders, L.T("가져올 대상 폴더"));
        if (target is null) return;
        var tags = Dialogs.Prompt(this, L.T("초기 태그"), L.T("가져올 때 붙일 태그 (쉼표로 구분, 비워도 됨):"), "") ?? "";
        var ocr = MessageBox.Show(this, L.T("가져온 문서에 자동으로 OCR을 실행할까요? (Tesseract 필요)"), L.T("감시 폴더"), MessageBoxButton.YesNo) == MessageBoxResult.Yes;
        try
        {
            _core.Call<long>("watch.add", new
            {
                path = dlg.FolderName,
                target = target.Value,
                tags = tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                auto_ocr = ocr,
            });
        }
        catch (CoreException ex) { MessageBox.Show(this, ex.Message); }
        ReloadWatches();
    }

    private void RemoveWatch()
    {
        if (_watchList.SelectedItem is ListBoxItem { Tag: long id })
        {
            _core.Do("watch.remove", new { id });
            ReloadWatches();
        }
    }
}

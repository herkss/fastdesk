using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FastDesk.Core;

namespace FastDesk.UI;

/// <summary>Right-click a card → 등록정보: everything FastDesk knows about a document or binder.</summary>
public sealed class PropertiesWindow : Window
{
    private readonly StringBuilder _plain = new();

    public PropertiesWindow(DocProperties p, Action? rename = null)
    {
        Title = L.F("{0} 등록정보", p.Name);
        Width = 520;
        SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height - 40;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)Application.Current.FindResource(typeof(Window));
        SourceInitialized += (_, _) => Services.WindowStyling.Apply(this);

        bool binder = p.Kind == "binder";
        var root = new StackPanel { Margin = new Thickness(22, 18, 22, 14) };

        // header: icon + name
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var icon = new TextBlock
        {
            Text = binder ? "" : "",
            FontFamily = (FontFamily)FindResource("IconFont"),
            FontSize = 30,
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        DockPanel.SetDock(icon, Dock.Left);
        head.Children.Add(icon);
        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new TextBlock { Text = p.Name, FontSize = 17, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        title.Children.Add(Secondary(binder ? L.F("묶음 · 문서 {0}개 · {1}페이지", p.Children.Count, p.PageCount) : L.F("문서 · {0}페이지", p.PageCount)));
        head.Children.Add(title);
        root.Children.Add(head);
        _plain.AppendLine(p.Name);

        // general
        Section(root, "일반");
        var g = NewGrid(root);
        Row(g, "종류", binder ? L.T("묶음 (바인더)") : L.T("문서"));
        Row(g, "위치", p.FolderPath.Count == 0 ? "—" : string.Join(" › ", p.FolderPath.Select(FolderName)));
        if (p.InBinder is { } b) Row(g, "들어 있는 묶음", b);
        Row(g, "만든 날짜", Date(p.Created));
        Row(g, "수정한 날짜", Date(p.Modified));
        Row(g, "태그", p.Tags.Count == 0 ? L.T("없음") : string.Join(", ", p.Tags.Select(t => "#" + t)));
        Row(g, "페이지 번호", p.PageNumbering ? L.T("사용") : L.T("사용 안 함"));

        // pages
        Section(root, "페이지");
        g = NewGrid(root);
        Row(g, "페이지 수", p.PageCount.ToString());
        Row(g, "용지 크기", string.Join("\n", p.PageSizes.Select(s => $"{Paper(s[0], s[1])}  ×{(int)s[2]}")));
        Row(g, "회전한 페이지", p.RotatedPages.ToString());
        Row(g, "크롭한 페이지", p.CroppedPages.ToString());
        Row(g, "텍스트가 있는 페이지", L.F("{0} / {1} (검색 가능)", p.TextPages, p.PageCount));

        // annotations
        Section(root, "주석");
        g = NewGrid(root);
        if (p.Annotations.Count == 0) Row(g, "주석", L.T("없음"));
        else
        {
            foreach (var a in p.Annotations) Row(g, AnnotationName(a[0].GetString() ?? ""), a[1].GetInt32().ToString());
            Row(g, "합계", p.Annotations.Sum(a => a[1].GetInt32()).ToString());
        }

        // binder members
        if (binder)
        {
            Section(root, "묶음 구성");
            g = NewGrid(root);
            int i = 1;
            foreach (var c in p.Children) Row(g, $"{i++}.", L.F("{0} ({1}페이지)", c[0].GetString(), c[1].GetInt32()), raw: true);
        }

        // original files
        Section(root, "원본 파일");
        g = NewGrid(root);
        foreach (var s in p.Sources)
        {
            Row(g, s.Kind == "pdf" ? "PDF" : L.T("이미지"),
                $"{(s.Name.Length > 0 ? s.Name : "—")}\n{Size(s.Size)} · {L.F("{0}페이지 사용", s.Pages)} · SHA-256 {s.Sha256[..Math.Min(12, s.Sha256.Length)]}…", raw: true);
        }
        Row(g, "원본 합계", Size(p.Sources.Sum(s => s.Size)));
        var note = Secondary(L.T("원본 파일은 변경되지 않습니다. 편집 내용은 별도로 기록됩니다."), 11);
        note.Margin = new Thickness(0, 6, 0, 0);
        root.Children.Add(note);

        // buttons
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        if (rename is not null)
        {
            var rn = new Button { Content = L.T("이름 바꾸기"), MinWidth = 90, Margin = new Thickness(0, 0, 6, 0) };
            rn.Click += (_, _) => { Close(); rename(); };
            buttons.Children.Add(rn);
        }
        var copy = new Button { Content = L.T("정보 복사"), MinWidth = 90, Margin = new Thickness(0, 0, 6, 0) };
        copy.Click += (_, _) => { try { Clipboard.SetText(_plain.ToString()); } catch (Exception) { } };
        var close = new Button { Content = L.T("닫기"), MinWidth = 90, IsDefault = true, IsCancel = true };
        close.Click += (_, _) => Close();
        buttons.Children.Add(copy);
        buttons.Children.Add(close);
        root.Children.Add(buttons);

        Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private static string FolderName(string name) => name switch
    {
        "@workspace" => L.T("작업 공간"),
        "@inbox" => L.T("가상 프린터 수신함"),
        "@trash" => L.T("휴지통"),
        "@link" => L.T("링크 폴더"),
        "@received" => L.T("받은 문서"),
        "@sent" => L.T("보낸 문서"),
        _ => name,
    };

    private void Section(Panel root, string title)
    {
        var t = new TextBlock { Text = L.T(title), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 4) };
        root.Children.Add(t);
        var line = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 4) };
        line.SetResourceReference(Border.BackgroundProperty, "Hairline");
        root.Children.Add(line);
        _plain.AppendLine().AppendLine($"[{t.Text}]");
    }

    private static Grid NewGrid(Panel root)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(g);
        return g;
    }

    private void Row(Grid g, string label, string value, bool raw = false)
    {
        int r = g.RowDefinitions.Count;
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var l = Secondary(raw ? label : L.T(label));
        l.Margin = new Thickness(0, 2, 10, 2);
        var v = new TextBox
        {
            Text = value,
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 2, 0, 2),
        };
        v.SetResourceReference(ForegroundProperty, "TextPrimary");
        System.Windows.Controls.Grid.SetRow(l, r);
        System.Windows.Controls.Grid.SetRow(v, r);
        System.Windows.Controls.Grid.SetColumn(v, 1);
        g.Children.Add(l);
        g.Children.Add(v);
        _plain.AppendLine($"{l.Text}: {value.Replace("\n", " / ")}");
    }

    private static TextBlock Secondary(string text, double size = 12.5)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        return t;
    }

    private static string Date(long ms) =>
        ms <= 0 ? "—" : DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB",
    };

    private static readonly (string Name, double W, double H)[] Papers =
    {
        ("A3", 841.9, 1190.6), ("A4", 595.3, 841.9), ("A5", 419.5, 595.3), ("A6", 297.6, 419.5),
        ("B4 (JIS)", 728.5, 1031.8), ("B5 (JIS)", 515.9, 728.5), ("Letter", 612, 792), ("Legal", 612, 1008), ("Tabloid", 792, 1224),
    };

    /// "A4 세로 (210 × 297 mm)" from a size in points.
    public static string Paper(double w, double h)
    {
        double mmW = w * 25.4 / 72, mmH = h * 25.4 / 72;
        string mm = $"{mmW:0} × {mmH:0} mm";
        double a = Math.Min(w, h), b = Math.Max(w, h);
        foreach (var (name, pw, ph) in Papers)
            if (Math.Abs(a - pw) < 4 && Math.Abs(b - ph) < 4)
                return $"{name} {L.T(w <= h ? "세로" : "가로")} ({mm})";
        return mm;
    }

    private static string AnnotationName(string kind) => L.T(kind switch
    {
        "sticky" => "포스트잇",
        "highlight" => "형광펜",
        "text" => "텍스트",
        "rect" => "사각형",
        "ellipse" => "원",
        "line" => "직선",
        "stamp" => "도장",
        "mask" => "마스킹",
        _ => kind,
    });
}

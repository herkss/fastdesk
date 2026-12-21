using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using FastDesk.Core;

namespace FastDesk.UI;

/// <summary>
/// Right-click the desk → 빈 페이지 만들기: name, paper size (A3…Tabloid or custom mm),
/// orientation and page count. Returns the page size in points.
/// </summary>
public static class BlankPageDialog
{
    public sealed record Result(string Name, double WidthPt, double HeightPt, int Count);

    private static readonly (string Id, string Label, double W, double H)[] Papers =
    {
        ("A3", "A3 (297 × 420 mm)", 297, 420),
        ("A4", "A4 (210 × 297 mm)", 210, 297),
        ("A5", "A5 (148 × 210 mm)", 148, 210),
        ("B4", "B4 (257 × 364 mm)", 257, 364),
        ("B5", "B5 (182 × 257 mm)", 182, 257),
        ("Letter", "Letter (216 × 279 mm)", 215.9, 279.4),
        ("Legal", "Legal (216 × 356 mm)", 215.9, 355.6),
        ("Tabloid", "Tabloid (279 × 432 mm)", 279.4, 431.8),
        ("custom", "직접 입력", 0, 0),
    };

    private const double PtPerMm = 72 / 25.4;

    public static Result? Show(Window owner, FastDeskCore core)
    {
        // last choice is remembered: "A4|portrait|1" or "custom|landscape|2|200|300"
        string last = "";
        try { last = core.Call<string?>("settings.get", new { key = "blank.last" }) ?? ""; } catch (CoreException) { }
        var lp = last.Split('|');
        string paperId = lp.Length > 0 && Papers.Any(p => p.Id == lp[0]) ? lp[0] : "A4";
        bool landscape = lp.Length > 1 && lp[1] == "landscape";
        int count0 = lp.Length > 2 && int.TryParse(lp[2], out var c) ? c : 1;
        double cw = lp.Length > 3 && double.TryParse(lp[3], out var x) ? x : 210, ch = lp.Length > 4 && double.TryParse(lp[4], out var y) ? y : 297;

        var w = new Window
        {
            Title = L.T("빈 페이지 만들기"),
            Owner = owner,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Style = (Style)Application.Current.FindResource(typeof(Window)),
        };
        w.SourceInitialized += (_, _) => Services.WindowStyling.Apply(w);

        var name = new TextBox { Text = L.T("빈 문서") };
        var paper = new ComboBox { MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var p in Papers) paper.Items.Add(new ComboBoxItem { Tag = p.Id, Content = L.T(p.Label), IsSelected = p.Id == paperId });
        var portrait = new RadioButton { Content = L.T("세로"), GroupName = "orient", IsChecked = !landscape, Margin = new Thickness(0, 0, 16, 0) };
        var land = new RadioButton { Content = L.T("가로"), GroupName = "orient", IsChecked = landscape };
        var orient = new StackPanel { Orientation = Orientation.Horizontal, Children = { portrait, land } };
        var mmW = new TextBox { Width = 64, Text = cw.ToString("0.#") };
        var mmH = new TextBox { Width = 64, Text = ch.ToString("0.#") };
        var custom = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { mmW, new TextBlock { Text = " × ", VerticalAlignment = VerticalAlignment.Center }, mmH, new TextBlock { Text = " mm", VerticalAlignment = VerticalAlignment.Center } },
        };
        var count = new ComboBox { IsEditable = true, Width = 80, HorizontalAlignment = HorizontalAlignment.Left, Text = count0.ToString() };
        foreach (var n in new[] { 1, 2, 3, 4, 5, 10, 20, 50 }) count.Items.Add(n.ToString());

        // live preview of the sheet shape
        var sheet = new Rectangle { Fill = Brushes.White, StrokeThickness = 1, RadiusX = 2, RadiusY = 2 };
        sheet.SetResourceReference(Shape.StrokeProperty, "Hairline");
        sheet.SetResourceReference(UIElement.EffectProperty, "CardShadow");
        var sizeLabel = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0), FontSize = 11.5 };
        sizeLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var preview = new StackPanel { Width = 130, VerticalAlignment = VerticalAlignment.Center, Children = { new Border { Height = 130, Child = sheet }, sizeLabel } };

        string PaperId() => (paper.SelectedItem as ComboBoxItem)?.Tag as string ?? "A4";
        (double W, double H)? Mm()
        {
            double a, b;
            if (PaperId() == "custom")
            {
                if (!double.TryParse(mmW.Text, out a) || !double.TryParse(mmH.Text, out b)) return null;
            }
            else
            {
                var p = Papers.First(x => x.Id == PaperId());
                (a, b) = (p.W, p.H);
            }
            if (a < 13 || b < 13 || a > 5000 || b > 5000) return null;
            bool wantLand = land.IsChecked == true;
            if (wantLand != a > b) (a, b) = (b, a);
            return (a, b);
        }
        void Sync()
        {
            custom.IsEnabled = PaperId() == "custom";
            if (Mm() is { } m)
            {
                double s = 110 / Math.Max(m.W, m.H);
                sheet.Width = m.W * s;
                sheet.Height = m.H * s;
                sizeLabel.Text = $"{m.W:0.#} × {m.H:0.#} mm";
            }
            else sizeLabel.Text = "—";
        }
        paper.SelectionChanged += (_, _) => Sync();
        portrait.Checked += (_, _) => Sync();
        land.Checked += (_, _) => Sync();
        mmW.TextChanged += (_, _) => Sync();
        mmH.TextChanged += (_, _) => Sync();

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        void Row(string label, FrameworkElement field)
        {
            int r = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var t = new TextBlock { Text = L.T(label), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 5, 8, 5) };
            field.Margin = new Thickness(0, 4, 0, 4);
            Grid.SetRow(t, r);
            Grid.SetRow(field, r);
            Grid.SetColumn(field, 1);
            grid.Children.Add(t);
            grid.Children.Add(field);
        }
        Row("이름", name);
        Row("용지", paper);
        Row("방향", orient);
        Row("크기", custom);
        Row("페이지 수", count);

        var body = new DockPanel();
        DockPanel.SetDock(preview, Dock.Right);
        preview.Margin = new Thickness(16, 0, 0, 0);
        body.Children.Add(preview);
        body.Children.Add(grid);

        Result? result = null;
        var ok = new Button { Content = L.T("만들기"), IsDefault = true, MinWidth = 84 };
        var cancel = new Button { Content = L.T("취소"), IsCancel = true, MinWidth = 80 };
        ok.Click += (_, _) =>
        {
            if (Mm() is not { } m) { MessageBox.Show(w, L.T("용지 크기를 확인하세요 (13 ~ 5000 mm)."), "FastDesk"); return; }
            if (!int.TryParse(count.Text, out var n) || n < 1 || n > 500) { MessageBox.Show(w, L.T("페이지 수는 1 ~ 500 사이로 입력하세요."), "FastDesk"); return; }
            var nm = string.IsNullOrWhiteSpace(name.Text) ? L.T("빈 문서") : name.Text.Trim();
            result = new Result(nm, m.W * PtPerMm, m.H * PtPerMm, n);
            try
            {
                core.Do("settings.set", new { key = "blank.last", value = $"{PaperId()}|{(land.IsChecked == true ? "landscape" : "portrait")}|{n}|{mmW.Text}|{mmH.Text}" });
            }
            catch (CoreException) { }
            w.DialogResult = true;
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0), Children = { ok, cancel } };

        var root = new StackPanel { Margin = new Thickness(20, 16, 20, 14) };
        root.Children.Add(body);
        root.Children.Add(buttons);
        w.Content = root;
        w.Loaded += (_, _) => { Sync(); name.Focus(); name.SelectAll(); };
        return w.ShowDialog() == true ? result : null;
    }
}

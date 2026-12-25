using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using FastDesk.UI.Services;

namespace FastDesk.UI.Controls;

/// <summary>
/// The option sheet of an annotation tool (right-click a tool) — also used to edit the
/// properties of an existing annotation. Every change is written to the given style and
/// reported through <c>changed</c> immediately (live preview).
/// </summary>
public static class ToolOptions
{
    public static string ToolName(Tool t) => L.T(t switch
    {
        Tool.Select => "선택",
        Tool.Sticky => "포스트잇",
        Tool.Highlight => "형광펜",
        Tool.Text => "텍스트",
        Tool.Rect => "사각형",
        Tool.Ellipse => "원",
        Tool.Line => "직선",
        Tool.Arrow => "화살표",
        Tool.Stamp => "도장",
        Tool.ImageStamp => "이미지 도장",
        Tool.Mask => "마스킹",
        Tool.Region => "영역 선택",
        _ => "크롭",
    });

    public static readonly (string Tag, string Label)[] StampStyles =
    {
        ("approved", "승인 APPROVED"), ("rejected", "반려 REJECTED"), ("received", "접수 RECEIVED"),
        ("confidential", "대외비"), ("date", "날짜"), ("custom", "사용자 문구"),
    };

    /// <summary>True when the tool has options worth a sheet.</summary>
    public static bool HasOptions(Tool t) => t is not (Tool.Select or Tool.Crop or Tool.Region);

    public static FrameworkElement Build(Tool tool, ToolStyle st, Action changed, Action? pickImage = null, string? title = null)
    {
        var grid = new Grid { Margin = new Thickness(12, 6, 12, 10), MinWidth = 280 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        void Row(string label, UIElement field)
        {
            int r = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var t = new TextBlock { Text = L.T(label), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 8, 4), FontSize = 12 };
            t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            Grid.SetRow(t, r);
            Grid.SetRow(field, r);
            Grid.SetColumn(field, 1);
            if (field is FrameworkElement fe) fe.Margin = new Thickness(0, 3, 0, 3);
            grid.Children.Add(t);
            grid.Children.Add(field);
        }

        UIElement Color(string? value, bool allowNone, Action<string?> set, string none = "없음")
        {
            var sw = new ColorSwatch(value) { AllowNone = allowNone, NoneLabel = none, HorizontalAlignment = HorizontalAlignment.Left };
            sw.ColorChanged += v => { set(v); changed(); };
            return sw;
        }

        UIElement Slider(double value, double min, double max, Action<double> set, string fmt = "0.#", double tick = 0)
        {
            var row = new DockPanel();
            var label = new TextBlock { Width = 40, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Text = value.ToString(fmt) };
            DockPanel.SetDock(label, Dock.Right);
            var s = new Slider { Minimum = min, Maximum = max, Value = value, VerticalAlignment = VerticalAlignment.Center };
            if (tick > 0) { s.TickFrequency = tick; s.IsSnapToTickEnabled = true; }
            s.ValueChanged += (_, e) => { set(e.NewValue); label.Text = e.NewValue.ToString(fmt); changed(); };
            row.Children.Add(label);
            row.Children.Add(s);
            return row;
        }

        UIElement Percent(double value, Action<double> set) =>
            Slider(value * 100, 0, 100, v => set(v / 100), "0'%'", 5);

        UIElement Choice(string value, (string Tag, string Label)[] items, Action<string> set)
        {
            var cb = new ComboBox { MinWidth = 150, HorizontalAlignment = HorizontalAlignment.Left };
            foreach (var (tag, label) in items) cb.Items.Add(new ComboBoxItem { Tag = tag, Content = L.T(label), IsSelected = tag == value });
            cb.SelectionChanged += (_, _) => { if (cb.SelectedItem is ComboBoxItem { Tag: string t }) { set(t); changed(); } };
            return cb;
        }

        // 글꼴: installed fonts, each shown in its own face; the usual Korean / Japanese ones first
        UIElement FontChoice(string value, Action<string> set)
        {
            var cb = new ComboBox { MinWidth = 180, MaxDropDownHeight = 360, HorizontalAlignment = HorizontalAlignment.Left, IsEditable = false };
            cb.Items.Add(new ComboBoxItem { Tag = "", Content = L.T("기본 글꼴"), IsSelected = string.IsNullOrEmpty(value) });
            string[] first = { "Malgun Gothic", "맑은 고딕", "Gulim", "굴림", "Dotum", "돋움", "Batang", "바탕", "Gungsuh", "궁서", "Yu Gothic", "Yu Mincho", "Meiryo", "MS Gothic", "MS Mincho", "Arial", "Times New Roman", "Segoe UI", "Consolas" };
            var names = System.Windows.Media.Fonts.SystemFontFamilies
                .Select(f => f.FamilyNames.TryGetValue(System.Windows.Markup.XmlLanguage.GetLanguage("ko-kr"), out var ko) ? ko : f.Source)
                .Distinct().ToList();
            var ordered = first.Where(names.Contains).Concat(names.Where(n => !first.Contains(n)).OrderBy(n => n));
            foreach (var n in ordered)
                cb.Items.Add(new ComboBoxItem { Tag = n, Content = n, FontFamily = new System.Windows.Media.FontFamily(n), IsSelected = n == value });
            cb.SelectionChanged += (_, _) => { if (cb.SelectedItem is ComboBoxItem { Tag: string t }) { set(t); changed(); } };
            return cb;
        }

        UIElement Check(string label, bool value, Action<bool> set)
        {
            var c = new CheckBox { Content = L.T(label), IsChecked = value, VerticalAlignment = VerticalAlignment.Center };
            c.Click += (_, _) => { set(c.IsChecked == true); changed(); };
            return c;
        }

        UIElement Number(double value, double min, double max, Action<double> set)
        {
            var cb = new ComboBox { IsEditable = true, Width = 80, HorizontalAlignment = HorizontalAlignment.Left, Text = value.ToString("0.#") };
            foreach (var v in new[] { 6, 8, 9, 10, 11, 12, 14, 16, 18, 20, 24, 28, 36, 48, 72 }) cb.Items.Add(v.ToString());
            void Apply()
            {
                if (double.TryParse(cb.Text, out var v)) { set(Math.Clamp(v, min, max)); changed(); }
            }
            cb.SelectionChanged += (_, _) => { if (cb.SelectedItem is string s) { cb.Text = s; Apply(); } };
            cb.LostFocus += (_, _) => Apply();
            cb.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) Apply(); };
            return cb;
        }

        var dashes = new[] { ("solid", "실선"), ("dash", "파선"), ("dot", "점선") };

        switch (tool)
        {
            case Tool.Sticky:
                Row("배경색", Color(st.Color, false, v => st.Color = v!));
                Row("투명도", Percent(st.Opacity, v => st.Opacity = v));
                Row("모양", Choice(st.Shape, new[] { ("square", "사각형"), ("rounded", "둥근 모서리"), ("folded", "접힌 모서리") }, v => st.Shape = v));
                Row("글자색", Color(st.TextColor, false, v => st.TextColor = v!));
                Row("글자 크기", Number(st.FontSize, 4, 144, v => st.FontSize = v));
                Row("테두리", Color(st.Border switch { null => "#9e9d24", "none" => null, var b => b }, true, v => st.Border = v ?? "none", "테두리 없음"));
                Row("기본 크기", Slider(st.BoxW, 60, 400, v => { st.BoxW = v; st.BoxH = Math.Round(v * 2 / 3); }, "0", 10));
                Row("회전", Slider(st.Angle, -180, 180, v => st.Angle = v, "0'°'", 5));
                break;
            case Tool.Highlight:
                Row("색", Color(st.Color, false, v => st.Color = v!));
                Row("투명도", Percent(st.Opacity, v => st.Opacity = v));
                Row("굵기", Slider(st.Width, 2, 40, v => st.Width = v, "0", 1));
                Row("", Check("항상 직선으로 (Shift 없이)", st.Straight, v => st.Straight = v));
                break;
            case Tool.Text:
                Row("글자색", Color(st.Color, false, v => st.Color = v!));
                Row("글자 투명도", Percent(st.Opacity, v => st.Opacity = v));
                Row("글자 크기", Number(st.FontSize, 4, 144, v => st.FontSize = v));
                Row("글꼴", FontChoice(st.Font, v => st.Font = v));
                Row("배경색", Color(st.Fill, true, v => st.Fill = v, "배경 없음"));
                Row("배경 투명도", Percent(st.FillOpacity, v => st.FillOpacity = v));
                Row("테두리", Color(st.Border is "none" ? null : st.Border, true, v => st.Border = v, "테두리 없음"));
                Row("회전", Slider(st.Angle, -180, 180, v => st.Angle = v, "0'°'", 5));
                break;
            case Tool.Rect:
            case Tool.Ellipse:
                Row("선 색", Color(st.Color, false, v => st.Color = v!));
                Row("선 투명도", Percent(st.Opacity, v => st.Opacity = v));
                Row("선 굵기", Slider(st.Width, 0, 20, v => st.Width = v, "0.#", 0.5));
                Row("선 종류", Choice(st.Dash, dashes, v => st.Dash = v));
                Row("채우기", Color(st.Fill, true, v => st.Fill = v, "배경 없음"));
                Row("채우기 투명도", Percent(st.FillOpacity, v => st.FillOpacity = v));
                if (tool == Tool.Rect) Row("모서리 둥글기", Slider(st.Radius, 0, 60, v => st.Radius = v, "0", 1));
                break;
            case Tool.Line:
            case Tool.Arrow:
                Row("선 색", Color(st.Color, false, v => st.Color = v!));
                Row("투명도", Percent(st.Opacity, v => st.Opacity = v));
                Row("선 굵기", Slider(st.Width, 0.5, 20, v => st.Width = v, "0.#", 0.5));
                Row("선 종류", Choice(st.Dash, dashes, v => st.Dash = v));
                Row("화살표", new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        Check("시작", st.ArrowStart, v => st.ArrowStart = v),
                        new Border { Width = 12 },
                        Check("끝", st.ArrowEnd, v => st.ArrowEnd = v),
                    },
                });
                break;
            case Tool.Stamp:
                Row("종류", Choice(st.StampStyle, StampStyles, v => st.StampStyle = v));
                var text = new TextBox { Text = st.StampText, MinWidth = 150 };
                text.TextChanged += (_, _) => { st.StampText = text.Text; changed(); };
                Row("사용자 문구", text);
                Row("색", Color(st.Color, false, v => st.Color = v!));
                Row("투명도", Percent(st.Opacity, v => st.Opacity = v));
                Row("", Check("날짜 넣기", st.StampDate, v => st.StampDate = v));
                Row("크기", Slider(st.Scale * 100, 50, 300, v => st.Scale = v / 100, "0'%'", 10));
                Row("회전", Slider(st.Angle, -180, 180, v => st.Angle = v, "0'°'", 5));
                break;
            case Tool.ImageStamp:
                if (pickImage is not null)
                {
                    var pick = new Button { Content = L.T("도장 이미지…"), HorizontalAlignment = HorizontalAlignment.Left };
                    pick.Click += (_, _) => pickImage();
                    Row("이미지", pick);
                }
                Row("폭", Slider(st.BoxW, 20, 800, v => st.BoxW = v, "0", 5));
                Row("투명도", Percent(st.Opacity, v => st.Opacity = v));
                Row("회전", Slider(st.Angle, -180, 180, v => st.Angle = v, "0'°'", 5));
                break;
            case Tool.Mask:
                Row("색", Color(st.Color, false, v => st.Color = v!));
                var note = new TextBlock { Text = L.T("원본은 그대로 두고 위를 덮습니다 (흰색 = 수정테이프, 검정 = 개인정보 가림)."), TextWrapping = TextWrapping.Wrap, FontSize = 11, MaxWidth = 220 };
                note.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                Row("", note);
                break;
        }

        var head = new TextBlock { Text = title ?? L.F("{0} 옵션", ToolName(tool)), FontWeight = FontWeights.SemiBold, Margin = new Thickness(12, 10, 12, 2) };
        var panel = new StackPanel();
        panel.Children.Add(head);
        panel.Children.Add(grid);
        return panel;
    }

    /// <summary>Show an option sheet in a popup next to <paramref name="target"/>.</summary>
    public static Popup Show(UIElement target, FrameworkElement content, PlacementMode placement = PlacementMode.Top, Action? closed = null)
    {
        var popup = new Popup
        {
            PlacementTarget = target,
            Placement = placement,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = new Border { Style = (Style)Application.Current.FindResource("PopupChrome"), Child = content },
        };
        if (closed is not null) popup.Closed += (_, _) => closed();
        popup.IsOpen = true;
        return popup;
    }
}

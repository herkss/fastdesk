using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FastDesk.Core;
using FastDesk.UI.Controls;
using FastDesk.UI.Services;

namespace FastDesk.UI;

/// <summary>
/// 도장 bar: every stamp as a preview icon under the top bar — the built-in ones (승인, 반려,
/// 접수, 대외비, 날짜, 문구) and the pictures registered as stamps (pasted with Ctrl+V or added
/// from a file). Clicking an icon arms the stamp tool with it; the next click on the page stamps.
/// </summary>
public partial class ViewerWindow
{
    private List<StampEntry> _stamps = new();
    private readonly HashSet<string> _stampPending = new();
    private readonly Dictionary<string, Border> _stampTiles = new();

    /// <summary>Largest side of a registered picture, in pixels (one tile at the canvas' stamp level).</summary>
    private const int StampMaxPx = 360;

    private void InitStampBar()
    {
        Button Action(string glyph, string text, string tip, Action click)
        {
            var b = new Button
            {
                Style = (Style)FindResource("ToolButton"),
                ToolTip = L.T(tip),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14, VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = L.T(text), Margin = new Thickness(6, 0, 0, 0), FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                    },
                },
            };
            b.Click += (_, _) => click();
            return b;
        }
        // turn the selected stamp (or the next one to be placed): ↺ ↻ 15° steps, Shift = 90°
        var left = Action("\uE7AD", "", "도장 왼쪽으로 돌리기 (15°, Shift: 90°)", () => TurnStamp(-1));
        if (left.Content is StackPanel lp && lp.Children[0] is TextBlock lg) { lg.RenderTransformOrigin = new Point(0.5, 0.5); lg.RenderTransform = new ScaleTransform(-1, 1); }
        StampActions.Children.Add(left);
        _angleLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MinWidth = 34, TextAlignment = TextAlignment.Center, FontSize = 12, Cursor = Cursors.Hand, ToolTip = L.T("도장 회전 각도 (누르면 0°)") };
        _angleLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _angleLabel.MouseLeftButtonUp += (_, _) => TurnStamp(0);
        StampActions.Children.Add(_angleLabel);
        StampActions.Children.Add(Action("\uE7AD", "", "도장 오른쪽으로 돌리기 (15°, Shift: 90°)", () => TurnStamp(1)));
        StampActions.Children.Add(new Border { Width = 10 });
        ShowStampAngle();
        Canvas.PreviewMouseUp += (_, _) => Dispatcher.BeginInvoke(ShowStampAngle);
        Canvas.AnnotationsChanged += () => Dispatcher.BeginInvoke(ShowStampAngle);
        StampActions.Children.Add(Action("", "붙여넣기", "복사한 그림을 도장으로 등록", PasteStamp));
        StampActions.Children.Add(Action("", "추가…", "그림 파일을 도장으로 등록", PickStampImage));
        StampBarHost.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetData(DataFormats.FileDrop) is string[] f && f.Any(StampLibrary.IsImageFile) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        StampBarHost.Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
            foreach (var f in files.Where(StampLibrary.IsImageFile))
                if (StampLibrary.FromFile(f) is { } img) NewStamp(img, System.IO.Path.GetFileNameWithoutExtension(f));
        };
        StampBarHost.MouseRightButtonUp += (_, e) => { e.Handled = true; BarMenu(); };
        ApplyStampBarVisible(Setting("viewer.stamp_bar") != "hidden");
        BuildStampBar();
    }

    private TextBlock? _angleLabel;

    /// <summary>
    /// Turns the selected stamp by 15° steps (Shift: 90°) — or, when no stamp is selected, sets the
    /// turn the next stamp is placed with. dir 0 = back upright.
    /// </summary>
    private void TurnStamp(int dir)
    {
        double step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 90 : 15;
        if (Canvas.Selected is { Kind: "stamp" or "text" or "sticky" } a)
        {
            var u = a.ToPayload();
            u.Id = a.Id;
            double ang = dir == 0 ? 0 : ToolStyle.NormAngle((a.Angle ?? 0) + dir * step);
            u.Angle = ang == 0 ? null : ang;
            Run(() => _core.UpdateAnnotation(a.Id, u), reload: true);
        }
        else
        {
            var t = Canvas.Tool is Tool.ImageStamp ? Tool.ImageStamp : Tool.Stamp;
            var st = Canvas.Styles[t];
            st.Angle = dir == 0 ? 0 : ToolStyle.NormAngle(st.Angle + dir * step);
            Hint.Text = L.F("다음에 찍는 도장: {0}° 회전", st.Angle);
        }
        ShowStampAngle();
    }

    private void ShowStampAngle()
    {
        if (_angleLabel is null) return;
        double ang = Canvas.Selected is { Kind: "stamp" or "text" or "sticky" } a ? a.Angle ?? 0 : Canvas.Styles[Canvas.Tool is Tool.ImageStamp ? Tool.ImageStamp : Tool.Stamp].Angle;
        _angleLabel.Text = $"{ang:0.#}°";
    }

    private string? Setting(string key)
    {
        try { return _core.Call<string?>("settings.get", new { key }); }
        catch (CoreException) { return null; }
    }

    private void SetSetting(string key, string value)
    {
        try { _core.Do("settings.set", new { key, value }); } catch (CoreException) { }
    }

    // ------------------------------------------------------------------ show / hide the bar

    private void ApplyStampBarVisible(bool on)
    {
        StampBarHost.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        ShowStampBarButton.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetStampBarVisible(bool on)
    {
        ApplyStampBarVisible(on);
        SetSetting("viewer.stamp_bar", on ? "shown" : "hidden");
        Hint.Text = on ? "" : L.T("도장 줄을 숨겼습니다 — 아래 도구 줄의 [도장 줄 보이기]로 다시 볼 수 있습니다");
    }

    private void ShowStampBar_Click(object s, RoutedEventArgs e) => SetStampBarVisible(true);

    /// <summary>Built-in stamps the user removed from the bar (setting stamps.hidden).</summary>
    private HashSet<string> HiddenBuiltIns()
    {
        try { return System.Text.Json.JsonSerializer.Deserialize<HashSet<string>>(Setting("stamps.hidden") ?? "[]") ?? new(); }
        catch (System.Text.Json.JsonException) { return new(); }
    }

    private void SetHiddenBuiltIns(HashSet<string> h) => SetSetting("stamps.hidden", System.Text.Json.JsonSerializer.Serialize(h));

    private MenuItem MenuEntry(string text, string glyph, Action run, string? gesture = null)
    {
        var mi = new MenuItem { Header = L.T(text), Icon = MainWindow.MenuIcon(glyph), InputGestureText = gesture ?? "" };
        mi.Click += (_, _) => run();
        return mi;
    }

    /// <summary>Right-click on the bar itself (not on a stamp).</summary>
    private void BarMenu()
    {
        var m = new ContextMenu();
        m.Items.Add(MenuEntry("붙여넣기", "\uE77F", PasteStamp));
        m.Items.Add(MenuEntry("추가…", "\uE710", PickStampImage));
        if (HiddenBuiltIns().Count > 0)
            m.Items.Add(MenuEntry("삭제한 기본 도장 다시 보이기", "\uE7A7", () => { SetHiddenBuiltIns(new()); BuildStampBar(); }));
        m.Items.Add(new Separator());
        m.Items.Add(MenuEntry("도장 줄 숨기기", "\uE8F5", () => SetStampBarVisible(false)));
        m.IsOpen = true;
    }

    private void BuildStampBar()
    {
        _stamps = StampLibrary.Load(_core);
        StampStrip.Children.Clear();
        _stampTiles.Clear();
        var st = Canvas.Styles[Tool.Stamp];
        var hidden = HiddenBuiltIns();
        foreach (var (tag, label) in ToolOptions.StampStyles)
        {
            if (hidden.Contains(tag)) continue;
            string text = tag switch
            {
                "date" => DateTime.Now.ToString("yyyy-MM-dd"),
                "custom" => st.StampText.Length > 0 ? st.StampText : L.T("문구"),
                "confidential" => L.T("대외비"),
                _ => Paint.StampLabel(tag, null),
            };
            var tile = Tile("b:" + tag, BuiltInPreview(text, st.Color), L.T(label));
            var t = tag;
            tile.MouseLeftButtonUp += (_, _) => UseBuiltIn(t);
            var lb = label;
            tile.MouseRightButtonUp += (_, e) => { e.Handled = true; BuiltInMenu(t, lb, tile); };
            tile.ToolTip = L.T(label) + "\n" + L.T("우클릭: 수정 · 삭제");
            StampStrip.Children.Add(tile);
        }
        if (_stamps.Count > 0)
        {
            var sep = new Border { Width = 1, Height = 30, Margin = new Thickness(6, 0, 6, 0) };
            sep.SetResourceReference(Border.BackgroundProperty, "Hairline");
            StampStrip.Children.Add(sep);
        }
        foreach (var s in _stamps)
        {
            FrameworkElement preview;
            if (BlobImage(s.Blob) is { } img)
                preview = new Image { Source = img, Height = 32, MaxWidth = 90, Stretch = Stretch.Uniform };
            else
            {
                _stampPending.Add(s.Blob);
                preview = new TextBlock { Text = "…", Width = 40, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            }
            var tile = Tile("i:" + s.Id, preview, s.Name + "\n" + L.T("우클릭: 이름 바꾸기 · 삭제"));
            var entry = s;
            tile.MouseLeftButtonUp += (_, _) => UseStamp(entry);
            tile.MouseRightButtonUp += (_, e) => { e.Handled = true; StampMenu(entry, tile); };
            StampStrip.Children.Add(tile);
        }
        if (_stamps.Count == 0)
        {
            var hint = new TextBlock { Text = L.T("그림(도장 · 서명)을 복사한 뒤 Ctrl+V를 누르면 여기에 도장으로 등록됩니다"), FontSize = 11.5, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            StampStrip.Children.Add(hint);
        }
        UpdateStampHighlight();
    }

    private void UseBuiltIn(string tag)
    {
        Canvas.Styles[Tool.Stamp].StampStyle = tag;
        SetTool(Tool.Stamp);
        BuildPropsBar();
        UpdateStampHighlight();
    }

    /// <summary>Right-click on a built-in stamp: edit its look (colour, text, date) or take it off the bar.</summary>
    private void BuiltInMenu(string tag, string label, FrameworkElement anchor)
    {
        var m = new ContextMenu { PlacementTarget = anchor };
        m.Items.Add(new MenuItem { Header = L.T(label), IsEnabled = false });
        m.Items.Add(MenuEntry("수정…", "\uE70F", () =>
        {
            UseBuiltIn(tag);
            var sheet = ToolOptions.Build(Tool.Stamp, Canvas.Styles[Tool.Stamp], () => { BuildPropsBar(); Canvas.InvalidateVisual(); }, null, L.F("{0} 수정", L.T(label)));
            ToolOptions.Show(anchor, sheet, PlacementMode.Bottom, () => { ToolStyle.Save(_core, Canvas.Styles); BuildStampBar(); });
        }));
        m.Items.Add(MenuEntry("삭제 (도장 줄에서 빼기)", "\uE74D", () =>
        {
            var h = HiddenBuiltIns();
            h.Add(tag);
            SetHiddenBuiltIns(h);
            if (Canvas.Tool == Tool.Stamp && Canvas.Styles[Tool.Stamp].StampStyle == tag) SetTool(Tool.Select);
            BuildStampBar();
            Hint.Text = L.T("도장 줄 빈 곳을 우클릭 → [삭제한 기본 도장 다시 보이기]로 되돌릴 수 있습니다");
        }));
        m.Items.Add(new Separator());
        m.Items.Add(MenuEntry("도장 줄 숨기기", "\uE8F5", () => SetStampBarVisible(false)));
        m.IsOpen = true;
    }

    private Border Tile(string key, FrameworkElement content, string tip)
    {
        var b = new Border
        {
            Child = content,
            Padding = new Thickness(5, 3, 5, 3),
            Margin = new Thickness(2, 0, 2, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1.5),
            BorderBrush = Brushes.Transparent,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = tip,
            VerticalAlignment = VerticalAlignment.Center,
        };
        b.MouseEnter += (_, _) => { if (!IsSelectedTile(key)) b.SetResourceReference(Border.BackgroundProperty, "HoverFill"); };
        b.MouseLeave += (_, _) => { if (!IsSelectedTile(key)) b.Background = Brushes.Transparent; };
        _stampTiles[key] = b;
        return b;
    }

    private static FrameworkElement BuiltInPreview(string text, string? colour)
    {
        var brush = ColorSwatch.BrushOf(string.IsNullOrEmpty(colour) ? "#d32f2f" : colour);
        var label = new TextBlock { Text = text, Foreground = brush, FontWeight = FontWeights.Bold, Margin = new Thickness(3, 0, 3, 0) };
        return new Border
        {
            Width = 74,
            Height = 30,
            Background = Brushes.White,
            BorderBrush = brush,
            BorderThickness = new Thickness(1.2),
            Padding = new Thickness(1.5),
            Child = new Border { BorderBrush = brush, BorderThickness = new Thickness(0.8), Child = new Viewbox { Child = label, Stretch = Stretch.Uniform } },
        };
    }

    private string? SelectedStampKey => Canvas.Tool switch
    {
        Tool.Stamp => "b:" + Canvas.Styles[Tool.Stamp].StampStyle,
        Tool.ImageStamp => _stamps.FirstOrDefault(s => s.Blob == Canvas.StampImageBlob) is { } s ? "i:" + s.Id : null,
        _ => null,
    };

    private bool IsSelectedTile(string key) => SelectedStampKey == key;

    private void UpdateStampHighlight()
    {
        var sel = SelectedStampKey;
        foreach (var (key, b) in _stampTiles)
        {
            if (key == sel)
            {
                b.SetResourceReference(Border.BorderBrushProperty, "Accent");
                b.SetResourceReference(Border.BackgroundProperty, "AccentSoft");
            }
            else
            {
                b.BorderBrush = Brushes.Transparent;
                b.Background = Brushes.Transparent;
            }
        }
    }

    private void UseStamp(StampEntry s)
    {
        Canvas.StampImageBlob = s.Blob;
        Canvas.StampImageAspect = (float)(s.W / Math.Max(1, s.H));
        SetTool(Tool.ImageStamp);
        Hint.Text = L.F("{0}: 페이지를 클릭하면 찍힙니다", s.Name);
        UpdateStampHighlight();
    }

    private void StampMenu(StampEntry s, FrameworkElement anchor)
    {
        var m = new ContextMenu { PlacementTarget = anchor };
        var rename = new MenuItem { Header = L.T("이름 바꾸기…"), Icon = MainWindow.MenuIcon("") };
        rename.Click += (_, _) =>
        {
            if (Dialogs.Prompt(this, L.T("도장"), L.T("도장 이름:"), s.Name) is not { Length: > 0 } name) return;
            var list = StampLibrary.Load(_core);
            int i = list.FindIndex(x => x.Id == s.Id);
            if (i < 0) return;
            list[i] = list[i] with { Name = name.Trim() };
            StampLibrary.Save(_core, list);
            BuildStampBar();
        };
        var picture = new MenuItem { Header = L.T("그림 바꾸기"), Icon = MainWindow.MenuIcon("\uE70F") };
        picture.Items.Add(MenuEntry("복사한 그림으로", "\uE77F", () =>
        {
            if (StampLibrary.ClipboardImage() is { } img) ReplaceStamp(s, img);
            else MessageBox.Show(this, L.T("클립보드에 그림이 없습니다.\n도장이나 서명 그림을 복사(Ctrl+C)한 뒤 다시 눌러 주세요."), "FastDesk");
        }));
        picture.Items.Add(MenuEntry("파일에서…", "\uE8E5", () =>
        {
            if (PickFile(L.T("이미지|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp")) is { } path && StampLibrary.FromFile(path) is { } img) ReplaceStamp(s, img);
        }));
        var remove = new MenuItem { Header = L.T("도장 목록에서 삭제"), Icon = MainWindow.MenuIcon("\uE74D") };
        remove.Click += (_, _) =>
        {
            // pages already stamped keep their picture; only the library entry goes
            var list = StampLibrary.Load(_core);
            list.RemoveAll(x => x.Id == s.Id);
            StampLibrary.Save(_core, list);
            if (Canvas.StampImageBlob == s.Blob) { Canvas.StampImageBlob = null; SetTool(Tool.Select); }
            BuildStampBar();
        };
        m.Items.Add(rename);
        m.Items.Add(picture);
        m.Items.Add(remove);
        m.Items.Add(new Separator());
        m.Items.Add(MenuEntry("도장 줄 숨기기", "\uE8F5", () => SetStampBarVisible(false)));
        m.IsOpen = true;
    }

    private void PasteStamp()
    {
        if (StampLibrary.ClipboardImage() is { } img) NewStamp(img, null);
        else MessageBox.Show(this, L.T("클립보드에 그림이 없습니다.\n도장이나 서명 그림을 복사(Ctrl+C)한 뒤 다시 눌러 주세요."), "FastDesk");
    }

    /// <summary>Register a picture as a stamp (asks for a name and a transparent background) and arm it.</summary>
    private void NewStamp(BitmapSource picture, string? name)
    {
        var suggested = name ?? L.F("도장 {0}", StampLibrary.Load(_core).Count + 1);
        if (StampLibrary.AskNew(this, picture, suggested) is not { } answer) return;
        try
        {
            var img = Downscale(StampLibrary.Prepare(picture, answer.ClearWhite), StampMaxPx);
            var entry = StampLibrary.Add(_core, img, answer.Name);
            BuildStampBar();
            UseStamp(entry);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "FastDesk"); }
    }

    /// <summary>A registered stamp gets a new picture (same place in the bar, same name unless changed).</summary>
    private void ReplaceStamp(StampEntry s, BitmapSource picture)
    {
        if (StampLibrary.AskNew(this, picture, s.Name) is not { } answer) return;
        try
        {
            var img = Downscale(StampLibrary.Prepare(picture, answer.ClearWhite), StampMaxPx);
            var added = StampLibrary.Add(_core, img, answer.Name);
            // the new picture takes the old entry's place
            var list = StampLibrary.Load(_core);
            list.RemoveAll(x => x.Id == added.Id);
            int i = list.FindIndex(x => x.Id == s.Id);
            var entry = s with { Name = answer.Name, Blob = added.Blob, W = added.W, H = added.H };
            if (i >= 0) list[i] = entry; else list.Add(entry);
            StampLibrary.Save(_core, list);
            BuildStampBar();
            UseStamp(entry);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "FastDesk"); }
    }

    private static BitmapSource Downscale(BitmapSource src, int maxPx)
    {
        int longest = Math.Max(src.PixelWidth, src.PixelHeight);
        if (longest <= maxPx) return src;
        double s = (double)maxPx / longest;
        var t = new TransformedBitmap(src, new ScaleTransform(s, s));
        t.Freeze();
        return t;
    }

    /// <summary>The stamp picture as a small bitmap (from the tile cache; null until it is rendered).</summary>
    private BitmapSource? BlobImage(string blob)
    {
        if (!_core.TryGetTile(blob, 0, 1, 0, 0, out var rgba, out int w, out int h) || rgba is null) return null;
        for (int i = 0; i < rgba.Length; i += 4) (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]); // RGBA → BGRA
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, rgba, w * 4);
        bmp.Freeze();
        return bmp;
    }
}

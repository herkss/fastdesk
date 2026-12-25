using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FastDesk.Core;
using FastDesk.UI.Services;
using Page = FastDesk.Core.Page;

namespace FastDesk.UI;

/// <summary>
/// 바로 세우기 확인: after an upright run every page is shown as a thumbnail, as it now stands —
/// pages that were turned are marked, pages whose direction could not be told are framed in orange.
/// A click turns a page 90° to the right (right-click: to the left), so anything the automatic check
/// could not judge is put right in one place. Each turn is an ordinary step (Ctrl+Z on the desk).
/// </summary>
public sealed class UprightReviewWindow : Window
{
    private readonly FastDeskCore _core;
    private readonly HashSet<long> _turned, _unsure;
    private readonly WrapPanel _grid = new() { Margin = new Thickness(8) };
    public bool Changed { get; private set; }

    public UprightReviewWindow(Window owner, FastDeskCore core, IReadOnlyCollection<long> docIds, IEnumerable<long> turned, IEnumerable<long> unsure)
    {
        Owner = owner;
        _core = core;
        _turned = turned.ToHashSet();
        _unsure = unsure.ToHashSet();
        Title = L.T("바로 세우기 확인");
        Width = 980; Height = 700;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "WindowBg");

        var root = new DockPanel();
        var head = new StackPanel { Margin = new Thickness(16, 12, 16, 6) };
        DockPanel.SetDock(head, Dock.Top);
        var title = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        title.Text = _unsure.Count > 0
            ? L.F("{0}장은 방향을 판단하지 못했습니다 (주황 테두리) — 눌러서 바로 세워 주세요", _unsure.Count)
            : L.T("자동으로 돌린 페이지를 확인하세요");
        head.Children.Add(title);
        var help = new TextBlock { FontSize = 12, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap,
            Text = L.T("클릭: 오른쪽으로 90° · 우클릭: 왼쪽으로 90° · 파란 표시 = 자동으로 돌린 페이지 · 주황 테두리 = 판단하지 못한 페이지") };
        help.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        head.Children.Add(help);
        root.Children.Add(head);

        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16, 6, 16, 12) };
        DockPanel.SetDock(bar, Dock.Bottom);
        var onlyUnsure = new CheckBox { Content = L.T("판단하지 못한 페이지만 보기"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0), IsChecked = false };
        onlyUnsure.Click += (_, _) =>
        {
            foreach (FrameworkElement c in _grid.Children)
                c.Visibility = onlyUnsure.IsChecked == true && c.Tag is long id && !_unsure.Contains(id) ? Visibility.Collapsed : Visibility.Visible;
        };
        if (_unsure.Count > 0) bar.Children.Add(onlyUnsure);
        var done = new Button { Content = L.T("완료"), MinWidth = 90, IsDefault = true, IsCancel = true };
        done.Click += (_, _) => Close();
        bar.Children.Add(done);
        root.Children.Add(bar);

        root.Children.Add(new ScrollViewer { Content = _grid, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;

        var pages = new List<Page>();
        foreach (var id in docIds)
            try { pages.AddRange(core.Pages(id)); } catch (CoreException) { }
        // unsure pages first, then turned ones, then the rest — what needs a look is on top
        foreach (var p in pages.OrderBy(p => _unsure.Contains(p.Id) ? 0 : _turned.Contains(p.Id) ? 1 : 2))
            _grid.Children.Add(Tile(p));
        Loaded += async (_, _) => await LoadThumbs(pages);
    }

    private readonly Dictionary<long, (Image Img, Page Page)> _tiles = new();

    private FrameworkElement Tile(Page p)
    {
        var img = new Image { Width = 150, Height = 150, Stretch = Stretch.Uniform, LayoutTransform = new RotateTransform(p.Rotation) };
        var frame = new Border
        {
            Width = 172, Height = 196, Margin = new Thickness(6), Padding = new Thickness(8, 8, 8, 4), CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(_unsure.Contains(p.Id) ? 3 : 1), Cursor = Cursors.Hand, Tag = p.Id,
            BorderBrush = _unsure.Contains(p.Id) ? new SolidColorBrush(Color.FromRgb(0xF0, 0x8A, 0x00)) : new SolidColorBrush(Color.FromArgb(60, 128, 128, 128)),
        };
        frame.SetResourceReference(Border.BackgroundProperty, "Surface");
        var stack = new StackPanel();
        var box = new Grid { Width = 150, Height = 150 };
        box.Children.Add(new Border { Background = Brushes.White, Child = img, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(box);
        var label = new TextBlock { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
        void Caption()
        {
            label.Text = (_turned.Contains(p.Id) ? "↻ " + L.T("자동으로 돌림") : _unsure.Contains(p.Id) ? "? " + L.T("판단 못함") : L.T("그대로"))
                         + $" · {((p.Rotation % 360) + 360) % 360}°";
            label.Foreground = _turned.Contains(p.Id) ? new SolidColorBrush(Color.FromRgb(0x19, 0x76, 0xd2))
                : _unsure.Contains(p.Id) ? new SolidColorBrush(Color.FromRgb(0xD0, 0x70, 0x00)) : Brushes.Gray;
        }
        Caption();
        stack.Children.Add(label);
        frame.Child = stack;
        void Turn(int delta)
        {
            try { _core.Do("pages.rotate", new { ids = new[] { p.Id }, delta }); }
            catch (CoreException ex) { MessageBox.Show(this, ex.Message, "FastDesk"); return; }
            p.Rotation = ((p.Rotation + delta) % 360 + 360) % 360;
            img.LayoutTransform = new RotateTransform(p.Rotation);
            if (_unsure.Remove(p.Id)) frame.BorderThickness = new Thickness(1);
            frame.BorderBrush = new SolidColorBrush(Color.FromRgb(0x19, 0x76, 0xd2));
            _turned.Add(p.Id);
            Caption();
            Changed = true;
        }
        frame.MouseLeftButtonUp += (_, e) => { e.Handled = true; Turn(90); };
        frame.MouseRightButtonUp += (_, e) => { e.Handled = true; Turn(-90); };
        _tiles[p.Id] = (img, p);
        return frame;
    }

    /// <summary>Small renderings of the pages (source orientation; the tile turns them as they stand).</summary>
    private async Task LoadThumbs(List<Page> pages)
    {
        var dir = Path.Combine(Path.GetTempPath(), "FastDeskUpright");
        Directory.CreateDirectory(dir);
        foreach (var p in pages)
        {
            if (!IsLoaded) return;
            var png = Path.Combine(dir, $"{p.Id}.png");
            try
            {
                var (w, h) = (p.Width, p.Height);
                double dpi = Math.Clamp(150.0 / Math.Max(w, h) * 72, 10, 72);
                await _core.DoAsync("render.page_png", new { page = p.Id, path = png, dpi });
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(png);
                bmp.EndInit();
                bmp.Freeze();
                if (_tiles.TryGetValue(p.Id, out var t)) t.Img.Source = bmp;
            }
            catch (Exception) { /* thumbnail missing: the tile still turns the page */ }
            finally { try { File.Delete(png); } catch (IOException) { } }
        }
    }
}

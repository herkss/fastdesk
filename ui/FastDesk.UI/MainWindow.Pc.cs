using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using FastDesk.Core;
using FastDesk.UI.Services;

namespace FastDesk.UI;

/// <summary>
/// 내 PC: the folders of this computer as an Explorer-like tree in the folder pane (바탕 화면,
/// 문서, 다운로드, 사진 and every drive). Subfolders load when a node is opened; choosing a folder
/// lists its files, which import onto the desk with a double click or [선택 파일을 데스크로 가져오기].
/// </summary>
public partial class MainWindow
{
    private const string PcRoot = "";
    /// <summary>Opened PC folders, kept across tree rebuilds (case-insensitive like Windows).</summary>
    private readonly HashSet<string> _pcExpanded = new(StringComparer.OrdinalIgnoreCase);
    private string? _pcPath;

    private static readonly EnumerationOptions PcDirs = new()
    {
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        IgnoreInaccessible = true,
    };

    private TreeViewItem PcNode(Func<string, object, string, string?, TreeViewItem> node)
    {
        var root = node(L.T("내 PC"), ("pc", PcRoot), "", null);
        root.IsExpanded = false;
        Lazy(root, PcRoot, () =>
        {
            var list = new List<TreeViewItem>();
            foreach (var (name, glyph, path) in new[]
            {
                ("바탕 화면", "", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
                ("내 문서", "", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
                ("다운로드", "", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")),
                ("사진", "", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            })
                if (path.Length > 0 && Directory.Exists(path)) list.Add(PcFolder(node, L.T(name), path, glyph));
            foreach (var d in DriveInfo.GetDrives())
            {
                string label;
                try
                {
                    // network drives that are offline are skipped quickly instead of hanging the tree
                    if (d.DriveType is DriveType.NoRootDirectory or DriveType.Unknown || !d.IsReady) continue;
                    label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? DriveKindName(d.DriveType) : d.VolumeLabel;
                }
                catch { continue; }
                var glyph = d.DriveType switch { DriveType.Network => "", DriveType.Removable => "", DriveType.CDRom => "", _ => "" };
                list.Add(PcFolder(node, $"{label} ({d.Name.TrimEnd('\\')})", d.RootDirectory.FullName, glyph));
            }
            return list;
        });
        return root;
    }

    private static string DriveKindName(DriveType t) => t switch
    {
        DriveType.Network => L.T("네트워크 드라이브"),
        DriveType.Removable => L.T("이동식 디스크"),
        DriveType.CDRom => "CD/DVD",
        _ => L.T("로컬 디스크"),
    };

    private TreeViewItem PcFolder(Func<string, object, string, string?, TreeViewItem> node, string name, string path, string glyph = "")
    {
        var n = node(name, ("pc", path), glyph, null);
        n.IsExpanded = false;
        n.ToolTip = path;
        Lazy(n, path, () =>
        {
            var list = new List<TreeViewItem>();
            try
            {
                foreach (var d in new DirectoryInfo(path).EnumerateDirectories("*", PcDirs).OrderBy(d => d.Name, NaturalComparer.Instance))
                    list.Add(PcFolder(node, d.Name, d.FullName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            return list;
        });
        return n;
    }

    /// <summary>
    /// Children are made on first opening (a placeholder shows the arrow until then). Folders that
    /// were open before a rebuild of the tree are opened again right away.
    /// </summary>
    private void Lazy(TreeViewItem n, string key, Func<List<TreeViewItem>> children)
    {
        bool loaded = false;
        void Load()
        {
            if (loaded) return;
            loaded = true;
            n.Items.Clear();
            foreach (var c in children()) n.Items.Add(c);
        }
        n.Items.Add(new TreeViewItem { Header = "…", IsEnabled = false });
        n.Expanded += (_, e) =>
        {
            if (e.OriginalSource != n) return;
            Load();
            _pcExpanded.Add(key);
        };
        n.Collapsed += (_, e) => { if (e.OriginalSource == n) _pcExpanded.Remove(key); };
        if (_pcExpanded.Contains(key))
        {
            Load();
            n.IsExpanded = true;
        }
    }

    /// <summary>Open the tree down to <paramref name="path"/> and select it (from a double click in the file list).</summary>
    private void RevealPcFolder(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd('\\');
        bool Under(string p) => p.Length > 0 && (full.Equals(p.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(p.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        TreeViewItem? Find(ItemCollection items)
        {
            foreach (var o in items)
            {
                if (o is not TreeViewItem { Tag: ValueTuple<string, string> { Item1: "pc" } t } it) continue;
                if (t.Item2 == PcRoot) { it.IsExpanded = true; return Find(it.Items); }
                if (!Under(t.Item2)) continue;
                if (full.Equals(t.Item2.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return it;
                it.IsExpanded = true;
                if (Find(it.Items) is { } hit) return hit;
            }
            return null;
        }
        if (Find(FolderTree.Items) is { } item)
        {
            item.IsSelected = true;
            item.BringIntoView();
        }
        else
        {
            // a folder the tree does not show (hidden, or under a quick-access shortcut): list it anyway
            _view = ViewKind.Pc;
            _pcPath = path;
            ReloadDocs(keepSelection: false);
        }
    }

    private void ShowPcFolder()
    {
        LinkPath.Text = _pcPath ?? "";
        try
        {
            LinkList.ItemsSource = _pcPath is null ? null
                : _core.Call<List<LinkEntry>>("fs.list", new { path = _pcPath })
                    .Where(x => x.IsDir ? !IsHiddenDir(x.Path) : true)
                    .Select(x => x.IsDir ? new LinkEntry { Path = x.Path, Name = "\U0001F4C1 " + x.Name, IsDir = true, Modified = x.Modified } : x)
                    .ToList();
        }
        catch (CoreException ex)
        {
            LinkList.ItemsSource = null;
            Status(ex.Message, error: true);
        }
        CurrentFolderLabel.Text = _pcPath is null ? L.T("내 PC") : Path.GetFileName(_pcPath.TrimEnd('\\')) is { Length: > 0 } n ? n : _pcPath;
    }

    private static bool IsHiddenDir(string path)
    {
        try { return (File.GetAttributes(path) & (FileAttributes.Hidden | FileAttributes.System)) != 0; }
        catch { return true; }
    }

    private void OpenInExplorer_Click(object s, RoutedEventArgs e)
    {
        var path = _view == ViewKind.Pc ? _pcPath : _folders.FirstOrDefault(f => f.Id == _folderId)?.LinkPath;
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) { Status(ex.Message, error: true); }
    }

    private void AddPcFolderAsLink(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\'));
        if (name.Length == 0) name = path;
        if (Try(() => _core.CreateFolder(_sys.Links, name, path))) BuildTree();
    }

    /// <summary>Import every supported file directly in a PC folder (not its subfolders).</summary>
    private async void ImportPcFolder(string path)
    {
        string[] files;
        List<LinkEntry> all;
        try { all = _core.Call<List<LinkEntry>>("fs.list", new { path }); }
        catch (CoreException ex) { Status(ex.Message, error: true); return; }
        files = all.Where(x => !x.IsDir && x.Supported).Select(x => x.Path).ToArray();
        var xdw = all.Where(x => !x.IsDir && IsDocuWorks(x.Path)).Select(x => x.Path).ToList();
        if (xdw.Count > 0) { ConvertDocuWorks(xdw); if (files.Length == 0) return; }
        if (files.Length == 0) { Status(L.T("이 폴더에는 가져올 수 있는 파일이 없습니다.")); return; }
        ImportResult? r = null;
        if (await TryAsync(async () => r = await _core.CallAsync<ImportResult>("import.files", new { paths = files, folder = _sys.Workspace }), L.T("가져오는 중…")))
            Status(L.F("작업 공간으로 {0}개 문서를 가져왔습니다.", r!.Ids.Count));
    }
}

public partial class MainWindow
{
    /// <summary>
    /// Double click in the file list: a folder opens (내 PC), a PDF or picture opens in the FastDesk
    /// viewer without being put on a desk, anything else (Excel, text, …) opens in its own program.
    /// </summary>
    private void LinkList_DoubleClick(object s, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as DependencyObject) is { } src && ItemsControl.ContainerFromElement(LinkList, src) is not ListViewItem) return;
        if (LinkList.SelectedItem is not LinkEntry it) return;
        e.Handled = true;
        if (it.IsDir) { RevealPcFolder(it.Path); return; }
        if (it.Supported) ViewPcFile(it.Path);
        else OpenWithShell(it.Path);
    }

    private async void ViewPcFile(string path)
    {
        long id = 0;
        if (!await TryAsync(async () => id = await _core.CallAsync<long>("view.open", new { path }), L.T("여는 중…"))) return;
        var w = new ViewerWindow(id, 0, _tiles) { Owner = this, TitleNote = "  " + L.T("(보기 전용 열기 — 데스크에 없음)") };
        // the document lives only while the viewer is open
        w.Closed += (_, _) => { try { _core.Do("view.close", new { ids = new[] { id } }); } catch (CoreException) { } };
        w.Show();
        Status(L.T("보기만 하는 중입니다. 주석을 남기려면 [선택 파일을 데스크로 가져오기]로 가져오세요."));
    }

    private void OpenWithShell(string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Status(L.T("이 파일을 열 프로그램이 없습니다: ") + ex.Message, error: true); }
    }

    /// <summary>
    /// Imported files fly from the list to 작업 공간 in the folder pane as little notes, so it is
    /// clear where they went.
    /// </summary>
    private void FlyToWorkspace(IReadOnlyList<(string Name, FrameworkElement? Row)> from)
    {
        if (Content is not UIElement root || AdornerLayer.GetAdornerLayer(root) is not { } layer) return;
        Point Center(FrameworkElement el) => el.TranslatePoint(new Point(el.ActualWidth / 2, el.ActualHeight / 2), root);
        TreeViewItem? ws = null;
        foreach (var o in FolderTree.Items)
            if (o is TreeViewItem { Tag: ValueTuple<string, long> { Item1: "folder" } t } ti && t.Item2 == _sys.Workspace) ws = ti;
        Point to = ws is { IsVisible: true } && ws.Header is FrameworkElement head
            ? head.TranslatePoint(new Point(40, head.ActualHeight / 2), root)
            : new Point(40, 60);
        var fallback = LinkList.IsVisible ? Center(LinkList) : new Point(ActualWidth / 2, ActualHeight / 2);
        int n = 0;
        foreach (var (name, row) in from.Take(6))
        {
            var start = row is { IsVisible: true } ? row.TranslatePoint(new Point(60, row.ActualHeight / 2), root) : fallback;
            var note = MakeNote(name);
            var ad = new FlyAdorner(root, note);
            layer.Add(ad);
            var move = new TranslateTransform(start.X - 70, start.Y - 16);
            var scale = new ScaleTransform(1, 1, 70, 16);
            var turn = new RotateTransform(0, 70, 16);
            note.RenderTransform = new TransformGroup { Children = { scale, turn, move } };
            var begin = TimeSpan.FromMilliseconds(90 * n++);
            var dur = new Duration(TimeSpan.FromMilliseconds(650));
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
            DoubleAnimation A(double v, Duration? d = null) => new(v, d ?? dur) { BeginTime = begin, EasingFunction = ease };
            // a little hop up first, then down to the folder
            var y = new DoubleAnimationUsingKeyFrames { BeginTime = begin, Duration = dur };
            y.KeyFrames.Add(new EasingDoubleKeyFrame(Math.Min(start.Y, to.Y) - 50 - 16, KeyTime.FromPercent(0.35), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
            y.KeyFrames.Add(new EasingDoubleKeyFrame(to.Y - 16, KeyTime.FromPercent(1), new QuadraticEase { EasingMode = EasingMode.EaseIn }));
            var x = A(to.X - 70);
            x.Completed += (_, _) => layer.Remove(ad);
            move.BeginAnimation(TranslateTransform.XProperty, x);
            move.BeginAnimation(TranslateTransform.YProperty, y);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, A(0.35));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, A(0.35));
            turn.BeginAnimation(RotateTransform.AngleProperty, A(-14));
            note.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.25, dur) { BeginTime = begin, EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } });
        }
        if (ws is not null) PulseNode(ws, TimeSpan.FromMilliseconds(650 + 90 * (n - 1)));
    }

    private static Border MakeNote(string name)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = "\uE8A5", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 13, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x55, 0x00)) });
        row.Children.Add(new TextBlock { Text = name, MaxWidth = 104, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x30, 0x00)) });
        return new Border
        {
            Width = 140, Height = 32, Padding = new Thickness(8, 0, 8, 0), CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xE5, 0x8A)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0xC0, 0x50)), BorderThickness = new Thickness(1),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 10, ShadowDepth = 3, Opacity = 0.35 },
            IsHitTestVisible = false,
            Child = row,
        };
    }

    /// <summary>The workspace node swells briefly when the notes land.</summary>
    private static void PulseNode(TreeViewItem node, TimeSpan at)
    {
        if (node.Header is not FrameworkElement h) return;
        var s = new ScaleTransform(1, 1);
        h.RenderTransformOrigin = new Point(0.1, 0.5);
        h.RenderTransform = s;
        var a = new DoubleAnimationUsingKeyFrames { BeginTime = at, Duration = TimeSpan.FromMilliseconds(380) };
        a.KeyFrames.Add(new EasingDoubleKeyFrame(1.18, KeyTime.FromPercent(0.4)));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(1)));
        s.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        s.BeginAnimation(ScaleTransform.ScaleYProperty, a);
    }

    /// <summary>Hosts one flying note above the whole window.</summary>
    private sealed class FlyAdorner : Adorner
    {
        private readonly UIElement _child;

        public FlyAdorner(UIElement root, UIElement child) : base(root)
        {
            _child = child;
            IsHitTestVisible = false;
            AddVisualChild(child);
        }

        protected override int VisualChildrenCount => 1;
        protected override Visual GetVisualChild(int index) => _child;

        protected override Size MeasureOverride(Size constraint)
        {
            _child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return constraint;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            _child.Arrange(new Rect(_child.DesiredSize));
            return finalSize;
        }
    }
}

/// <summary>Explorer's name order ("도면 9" before "도면 10").</summary>
internal sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int StrCmpLogicalW(string a, string b);

    public int Compare(string? a, string? b)
    {
        try { return StrCmpLogicalW(a ?? "", b ?? ""); }
        catch (DllNotFoundException) { return string.Compare(a, b, StringComparison.CurrentCultureIgnoreCase); }
    }
}

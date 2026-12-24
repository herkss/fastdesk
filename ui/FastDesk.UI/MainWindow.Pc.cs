using System.IO;
using System.Windows;
using System.Windows.Controls;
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
        try { files = _core.Call<List<LinkEntry>>("fs.list", new { path }).Where(x => !x.IsDir && x.Supported).Select(x => x.Path).ToArray(); }
        catch (CoreException ex) { Status(ex.Message, error: true); return; }
        if (files.Length == 0) { Status(L.T("이 폴더에는 가져올 수 있는 파일이 없습니다.")); return; }
        ImportResult? r = null;
        if (await TryAsync(async () => r = await _core.CallAsync<ImportResult>("import.files", new { paths = files, folder = _sys.Workspace }), L.T("가져오는 중…")))
            Status(L.F("작업 공간으로 {0}개 문서를 가져왔습니다.", r!.Ids.Count));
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

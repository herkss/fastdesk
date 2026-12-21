using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using FastDesk.Core;
using Microsoft.Win32;

namespace FastDesk.UI;

/// <summary>Create / edit a user-defined shortcut icon (name, icon, what it opens).</summary>
public static class ShortcutDialog
{
    /// <summary>Icons offered for custom shortcuts (Segoe Fluent / MDL2 glyphs).</summary>
    private static readonly string[] Glyphs =
    {
        "", "", "", "", "", "", "", "", "", "",
        "", "", "", "", "", "", "", "", "", "",
        "", "", "", "", "", "", "", "", "", "",
    };

    private static readonly (string Kind, string Label)[] Kinds =
    {
        ("program", "프로그램 / 파일 실행"),
        ("folder", "폴더 열기"),
        ("url", "웹 주소 열기"),
        ("desk_folder", "FastDesk 폴더로 이동"),
    };

    public static CustomShortcut? Edit(Window owner, CustomShortcut? existing, IReadOnlyList<Folder> folders)
    {
        var w = new Window
        {
            Title = L.T(existing is null ? "새 단축 아이콘" : "단축 아이콘 편집"),
            Owner = owner,
            Width = 520,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Style = (Style)Application.Current.FindResource(typeof(Window)),
        };
        w.SourceInitialized += (_, _) => Services.WindowStyling.Apply(w);
        var iconFont = (FontFamily)Application.Current.FindResource("IconFont");

        var name = new TextBox { Text = existing?.Name ?? "" };
        var kind = new ComboBox { MinWidth = 240, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var (k, label) in Kinds)
            kind.Items.Add(new ComboBoxItem { Tag = k, Content = L.T(label), IsSelected = k == (existing?.Kind ?? "program") });
        var target = new TextBox { Text = existing?.Target ?? "" };
        var browse = new Button { Content = L.T("찾아보기…"), Margin = new Thickness(6, 0, 0, 0) };
        var targetRow = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        targetRow.Children.Add(browse);
        targetRow.Children.Add(target);
        var args = new TextBox { Text = existing?.Args ?? "" };
        var argsHint = new TextBlock
        {
            Text = L.T("{files} = 선택한 문서를 PDF로 만들어 전달 (예: 다른 PDF 프로그램으로 열기)"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0),
        };
        argsHint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var argsBlock = new StackPanel();
        argsBlock.Children.Add(args);
        argsBlock.Children.Add(argsHint);

        // folder picker for "desk_folder"
        var deskFolders = folders.Where(f => f.Kind is "workspace" or "user" or "inbox").ToList();
        var deskFolder = new ComboBox { MinWidth = 240, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var f in deskFolders)
            deskFolder.Items.Add(new ComboBoxItem
            {
                Tag = f.Id,
                Content = f.Kind switch { "workspace" => L.T("작업 공간"), "inbox" => L.T("가상 프린터 수신함"), _ => f.Name },
                IsSelected = existing?.Kind == "desk_folder" && existing.Target == f.Id.ToString(),
            });

        // icon grid
        string glyph = existing?.Glyph ?? Glyphs[0];
        var icons = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        foreach (var g in Glyphs)
        {
            var t = new ToggleButton
            {
                Style = (Style)Application.Current.FindResource("ToolToggle"),
                Content = new TextBlock { Text = g, FontFamily = iconFont, FontSize = 16 },
                Padding = new Thickness(7, 5, 7, 5),
                Margin = new Thickness(1),
                IsChecked = g == glyph,
                Tag = g,
            };
            t.Click += (_, _) =>
            {
                glyph = (string)t.Tag;
                foreach (ToggleButton o in icons.Children) o.IsChecked = o == t;
            };
            icons.Children.Add(t);
        }

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var rows = new List<(TextBlock Label, FrameworkElement Field)>();
        void Row(string label, FrameworkElement field)
        {
            int r = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var t = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 7, 8, 4) };
            field.Margin = new Thickness(0, 3, 0, 3);
            Grid.SetRow(t, r);
            Grid.SetRow(field, r);
            Grid.SetColumn(field, 1);
            grid.Children.Add(t);
            grid.Children.Add(field);
            rows.Add((t, field));
        }
        Row(L.T("이름"), name);
        Row(L.T("아이콘"), icons);
        Row(L.T("동작"), kind);
        Row(L.T("대상"), targetRow);
        Row(L.T("폴더"), deskFolder);
        Row(L.T("인수"), argsBlock);

        string Kind() => (kind.SelectedItem as ComboBoxItem)?.Tag as string ?? "program";
        void Sync()
        {
            var k = Kind();
            void Show(int i, bool v)
            {
                var vis = v ? Visibility.Visible : Visibility.Collapsed;
                rows[i].Label.Visibility = vis;
                rows[i].Field.Visibility = vis;
            }
            Show(3, k != "desk_folder");
            Show(4, k == "desk_folder");
            Show(5, k == "program");
            browse.Visibility = k == "url" ? Visibility.Collapsed : Visibility.Visible;
        }
        kind.SelectionChanged += (_, _) => Sync();
        Sync();

        browse.Click += (_, _) =>
        {
            if (Kind() == "folder")
            {
                var d = new OpenFolderDialog { Title = L.T("폴더 선택") };
                if (d.ShowDialog(w) == true) target.Text = d.FolderName;
            }
            else
            {
                var d = new OpenFileDialog { Filter = L.T("프로그램|*.exe;*.bat;*.cmd;*.lnk|모든 파일|*.*") };
                if (d.ShowDialog(w) != true) return;
                target.Text = d.FileName;
                if (string.IsNullOrWhiteSpace(name.Text)) name.Text = Path.GetFileNameWithoutExtension(d.FileName);
            }
        };

        var ok = new Button { Content = L.T("확인"), IsDefault = true, MinWidth = 84 };
        var cancel = new Button { Content = L.T("취소"), IsCancel = true, MinWidth = 80 };
        CustomShortcut? result = null;
        ok.Click += (_, _) =>
        {
            var k = Kind();
            string tgt = k == "desk_folder" ? ((deskFolder.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "") : target.Text.Trim();
            if (string.IsNullOrWhiteSpace(name.Text) || tgt.Length == 0)
            {
                MessageBox.Show(w, L.T("이름과 대상을 입력하세요."), "FastDesk");
                return;
            }
            result = new CustomShortcut(existing?.Id ?? "custom:" + Guid.NewGuid().ToString("N")[..10],
                name.Text.Trim(), glyph, k, tgt, k == "program" ? args.Text.Trim() : "");
            w.DialogResult = true;
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var root = new StackPanel { Margin = new Thickness(18, 14, 18, 14) };
        root.Children.Add(grid);
        root.Children.Add(buttons);
        w.Content = root;
        w.Loaded += (_, _) => name.Focus();
        return w.ShowDialog() == true ? result : null;
    }
}

using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using FastDesk.Core;
using FastDesk.UI.Services;

namespace FastDesk.UI;

/// <summary>
/// 보내기: choose collaborators, add a message, pick editable (.fdesk) or flattened PDF, and send
/// directly (queued until they are reachable) or save encrypted .fdshare files for e-mail.
/// </summary>
public static class SendDialog
{
    /// <summary>Returns the number of transfers created (0 = cancelled).</summary>
    public static int Show(Window owner, FastDeskCore core, IReadOnlyList<DeskDocument> docs, long? preselect, Action manage)
    {
        var collabs = core.Call<List<Collaborator>>("share.collaborators").Where(c => c.Status == "active").ToList();
        if (collabs.Count == 0)
        {
            if (MessageBox.Show(owner, L.T("문서를 보낼 협업자가 없습니다.\n먼저 협업자를 초대하고, 상대가 수락하면 문서를 보낼 수 있습니다.\n\n협업자 창을 열까요?"),
                    "FastDesk", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes) manage();
            return 0;
        }
        if (docs.Count == 0)
        {
            MessageBox.Show(owner, L.T("보낼 문서를 데스크에서 먼저 선택하세요."), "FastDesk");
            return 0;
        }
        string? last = null;
        try { last = core.Call<string?>("settings.get", new { key = "share.last_format" }); } catch (CoreException) { }

        var w = new Window
        {
            Title = L.T("문서 보내기"),
            Owner = owner,
            Width = 500,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Style = (Style)Application.Current.FindResource(typeof(Window)),
        };
        w.SourceInitialized += (_, _) => WindowStyling.Apply(w);

        var root = new StackPanel { Margin = new Thickness(20, 14, 20, 14) };
        var what = new TextBlock
        {
            Text = docs.Count == 1 ? L.F("“{0}” ({1}페이지)", docs[0].Name, docs[0].PageCount) : L.F("문서 {0}개 ({1}페이지)", docs.Count, docs.Sum(d => d.PageCount)),
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        root.Children.Add(what);

        root.Children.Add(Section(L.T("받는 사람")));
        var boxes = new List<(CheckBox Box, Collaborator C)>();
        var list = new StackPanel();
        foreach (var c in collabs)
        {
            var dot = new Ellipse
            {
                Width = 8, Height = 8, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
                Fill = c.Online ? new SolidColorBrush(Color.FromRgb(0x2e, 0xb8, 0x5c)) : new SolidColorBrush(Color.FromArgb(0x60, 0x80, 0x80, 0x80)),
            };
            var label = new StackPanel { Orientation = Orientation.Horizontal, Children = { dot, new TextBlock { Text = c.Display } } };
            var sub = new TextBlock { Text = (c.Email.Length > 0 ? "  " + c.Email : "") + (c.Online ? "  · " + L.T("온라인") : ""), FontSize = 11.5 };
            sub.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            label.Children.Add(sub);
            var cb = new CheckBox { Content = label, IsChecked = preselect == c.Id || (preselect is null && collabs.Count == 1), Margin = new Thickness(0, 3, 0, 3) };
            boxes.Add((cb, c));
            list.Children.Add(cb);
        }
        root.Children.Add(new ScrollViewer { Content = list, MaxHeight = 160, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        root.Children.Add(Section(L.T("메시지 (선택)")));
        var msg = new TextBox { Height = 54, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        root.Children.Add(msg);

        root.Children.Add(Section(L.T("보내는 형식")));
        var editable = new RadioButton { Content = L.T("편집 가능한 FastDesk 문서 (주석 · 묶음 · 페이지 그대로, 받는 사람이 이어서 편집)"), GroupName = "fmt", IsChecked = last != "pdf", Margin = new Thickness(0, 2, 0, 2) };
        var pdf = new RadioButton { Content = L.T("PDF (주석을 합친 표준 PDF, 수정 불가)"), GroupName = "fmt", IsChecked = last == "pdf", Margin = new Thickness(0, 2, 0, 2) };
        root.Children.Add(editable);
        root.Children.Add(pdf);

        root.Children.Add(Section(L.T("보내는 방법")));
        var direct = new RadioButton { Content = L.T("바로 보내기 — 상대가 꺼져 있으면 연결될 때 자동으로 전송"), GroupName = "how", IsChecked = true, Margin = new Thickness(0, 2, 0, 2) };
        var file = new RadioButton { Content = L.T("공유 파일로 저장 (.fdshare) — 이메일 · 메신저 · USB로 전달, 받는 사람만 열 수 있음"), GroupName = "how", Margin = new Thickness(0, 2, 0, 2) };
        foreach (var rb in new[] { editable, pdf, direct, file }) rb.Content = new TextBlock { Text = (string)rb.Content, TextWrapping = TextWrapping.Wrap };
        root.Children.Add(direct);
        root.Children.Add(file);

        var note = new TextBlock { Text = L.T("보낸 문서의 사본은 [보낸 문서] 폴더에 보관됩니다. 문서는 종단간 암호화되어 전송됩니다."), TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 12, 0, 0) };
        note.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        root.Children.Add(note);

        int created = 0;
        var ok = new Button { Content = L.T("보내기"), IsDefault = true, MinWidth = 90, Margin = new Thickness(0, 0, 6, 0) };
        var cancel = new Button { Content = L.T("취소"), IsCancel = true, MinWidth = 80 };
        ok.Click += (_, _) =>
        {
            var to = boxes.Where(b => b.Box.IsChecked == true).Select(b => b.C).ToList();
            if (to.Count == 0) { MessageBox.Show(w, L.T("받는 사람을 한 명 이상 선택하세요."), "FastDesk"); return; }
            var format = pdf.IsChecked == true ? "pdf" : "fdesk";
            try { core.Do("settings.set", new { key = "share.last_format", value = format }); } catch (CoreException) { }
            w.Cursor = System.Windows.Input.Cursors.Wait;
            try
            {
                if (direct.IsChecked == true)
                {
                    var items = core.Call<List<ShareItem>>("share.send", new { ids = docs.Select(d => d.Id).ToArray(), to = to.Select(c => c.Id).ToArray(), message = msg.Text, format });
                    created = items.Count;
                }
                else
                {
                    var dlg = new Microsoft.Win32.OpenFolderDialog { Title = L.T("공유 파일을 저장할 폴더") };
                    if (dlg.ShowDialog(w) != true) return;
                    var files = new List<string>();
                    foreach (var d in docs)
                        foreach (var c in to)
                        {
                            var name = ViewerWindow.DeskFileName(to.Count > 1 ? $"{d.Name} ({c.Display})" : d.Name);
                            var path = Unique(System.IO.Path.Combine(dlg.FolderName, name + ".fdshare"));
                            core.Call<ShareItem>("share.export_file", new { id = d.Id, to = c.Id, message = msg.Text, format, path });
                            files.Add(path);
                            created++;
                        }
                    try { Process.Start("explorer.exe", $"/select,\"{files[0]}\""); } catch (Exception) { }
                    MessageBox.Show(w, L.F("공유 파일 {0}개를 저장했습니다.\n이메일이나 메신저에 첨부해서 보내세요. 받는 사람이 FastDesk에서 열면 [받은 문서]에 들어갑니다.", files.Count), "FastDesk");
                }
                w.DialogResult = true;
            }
            catch (CoreException ex) { MessageBox.Show(w, ex.Message, "FastDesk"); }
            finally { w.Cursor = null; }
        };
        root.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0), Children = { ok, cancel } });
        w.Content = root;
        w.Loaded += (_, _) => msg.Focus();
        return w.ShowDialog() == true ? created : 0;
    }

    private static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = System.IO.Path.GetDirectoryName(path)!;
        var stem = System.IO.Path.GetFileNameWithoutExtension(path);
        for (int i = 2; ; i++)
        {
            var p = System.IO.Path.Combine(dir, $"{stem} ({i}).fdshare");
            if (!File.Exists(p)) return p;
        }
    }

    private static TextBlock Section(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 4) };
}

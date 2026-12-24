using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FastDesk.Core;
using FastDesk.UI.Services;
using Microsoft.Win32;

namespace FastDesk.UI;

/// <summary>
/// OCR 저장소 (folder pane): every document whose pages were recognized by OCR, with the text it
/// found. The text itself lives in the desk database (recipe.db, table ocr_text — the same text the
/// search box finds); from here it can be read, copied, saved as .txt files or the document opened.
/// </summary>
public partial class MainWindow
{
    private Grid? _ocrPanel;
    private ListBox? _ocrList;
    private TextBox? _ocrText;
    private TextBlock? _ocrHeader;

    private int OcrCount()
    {
        try { return _core.Call<List<OcrEntry>>("ocr.library").Count; }
        catch (CoreException) { return 0; }
    }

    private Grid OcrPanel()
    {
        if (_ocrPanel is not null) return _ocrPanel;
        var g = new Grid();
        g.SetResourceReference(Panel.BackgroundProperty, "Surface");
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(320), MinWidth = 200 });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
        g.ColumnDefinitions.Add(new ColumnDefinition());

        // left: recognized documents
        var left = new DockPanel { Margin = new Thickness(10, 10, 4, 10) };
        var title = new TextBlock { Text = L.T("OCR로 인식한 문서"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 0, 0, 6) };
        DockPanel.SetDock(title, Dock.Top);
        left.Children.Add(title);
        var allBar = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        DockPanel.SetDock(allBar, Dock.Bottom);
        allBar.Children.Add(OcrButton(L.T("모두 텍스트 파일로 저장…"), SaveAllOcr));
        left.Children.Add(allBar);
        _ocrList = new ListBox { BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
        _ocrList.ItemTemplate = OcrItemTemplate();
        _ocrList.SelectionChanged += (_, _) => ShowOcrText();
        _ocrList.MouseDoubleClick += (_, _) => OpenOcrDoc();
        left.Children.Add(_ocrList);
        g.Children.Add(left);

        var split = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch };
        split.SetResourceReference(Control.BackgroundProperty, "Hairline");
        Grid.SetColumn(split, 1);
        g.Children.Add(split);

        // right: the text of the chosen document
        var right = new DockPanel { Margin = new Thickness(6, 10, 10, 10) };
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(bar, Dock.Top);
        _ocrHeader = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 12, 0), MaxWidth = 360, TextTrimming = TextTrimming.CharacterEllipsis };
        bar.Children.Add(_ocrHeader);
        bar.Children.Add(OcrButton(L.T("텍스트 복사"), () =>
        {
            var t = string.IsNullOrEmpty(_ocrText?.SelectedText) ? _ocrText?.Text : _ocrText!.SelectedText;
            if (!string.IsNullOrEmpty(t)) { Clipboard.SetText(t); Status(L.T("텍스트를 복사했습니다.")); }
        }));
        bar.Children.Add(OcrButton(L.T("텍스트 파일로 저장…"), SaveOcrText));
        bar.Children.Add(OcrButton(L.T("문서 열기"), OpenOcrDoc));
        bar.Children.Add(OcrButton(L.T("다시 인식"), () =>
        {
            if (_ocrList?.SelectedItem is OcrEntry e) RecognizeAgain(e.DocId);
        }));
        right.Children.Add(bar);
        var note = new TextBlock { Text = L.T("인식한 텍스트는 FastDesk 데이터베이스(recipe.db)에 문서와 함께 저장되어 위쪽 검색창으로도 찾을 수 있습니다."), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 6, 0, 0) };
        note.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        DockPanel.SetDock(note, Dock.Bottom);
        right.Children.Add(note);
        _ocrText = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontSize = 13.5,
            Padding = new Thickness(10, 8, 10, 8),
        };
        right.Children.Add(_ocrText);
        Grid.SetColumn(right, 2);
        g.Children.Add(right);
        g.Visibility = Visibility.Collapsed;
        _ocrPanel = g;
        return g;
    }

    private static Button OcrButton(string text, Action a)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(10, 3, 10, 3) };
        b.Click += (_, _) => a();
        return b;
    }

    private static DataTemplate OcrItemTemplate()
    {
        var sp = new FrameworkElementFactory(typeof(StackPanel));
        sp.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 3, 4, 3));
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(OcrEntry.Name)));
        name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        name.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        sp.AppendChild(name);
        var info = new FrameworkElementFactory(typeof(TextBlock));
        info.SetBinding(TextBlock.TextProperty, new System.Windows.Data.MultiBinding
        {
            StringFormat = L.T("{0}쪽 인식 · {1}자 · {2}").Replace("{1}", "{1:N0}"),
            Bindings =
            {
                new System.Windows.Data.Binding(nameof(OcrEntry.PagesWithText)),
                new System.Windows.Data.Binding(nameof(OcrEntry.Chars)),
                new System.Windows.Data.Binding(nameof(OcrEntry.When)),
            },
        });
        info.SetValue(TextBlock.FontSizeProperty, 11.0);
        info.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        sp.AppendChild(info);
        return new DataTemplate { VisualTree = sp };
    }

    private void ShowOcrLibrary()
    {
        var panel = OcrPanel();
        if (panel.Parent is null && LinkPanel.Parent is Panel host) host.Children.Add(panel);
        panel.Visibility = Visibility.Visible;
        var keep = (_ocrList!.SelectedItem as OcrEntry)?.DocId;
        List<OcrEntry> items = new();
        try { items = _core.Call<List<OcrEntry>>("ocr.library"); }
        catch (CoreException ex) { Status(ex.Message, error: true); }
        _ocrList.ItemsSource = items;
        _ocrList.SelectedItem = items.FirstOrDefault(x => x.DocId == keep) ?? items.FirstOrDefault();
        if (items.Count == 0)
        {
            _ocrHeader!.Text = "";
            _ocrText!.Text = L.T("아직 OCR로 인식한 문서가 없습니다.\n\n데스크에서 스캔 문서를 고르고 [OCR] (또는 우클릭 → OCR 실행)을 누르면, 인식한 텍스트가 여기 저장됩니다.");
        }
        CurrentFolderLabel.Text = L.T("OCR 저장소");
    }

    private void HideOcrLibrary()
    {
        if (_ocrPanel is not null) _ocrPanel.Visibility = Visibility.Collapsed;
    }

    private static string FormatText(IEnumerable<PageText> pages, string? title = null)
    {
        var sb = new StringBuilder();
        if (title is not null) sb.AppendLine(title).AppendLine();
        foreach (var p in pages)
        {
            sb.AppendLine(L.F("──── {0}쪽 ────", p.Page));
            sb.AppendLine(p.Text.Trim());
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd() + Environment.NewLine;
    }

    private List<PageText> DocText(long id)
    {
        try { return _core.Call<List<PageText>>("ocr.document_text", new { id }); }
        catch (CoreException) { return new(); }
    }

    private void ShowOcrText()
    {
        if (_ocrList?.SelectedItem is not OcrEntry e) return;
        _ocrHeader!.Text = e.Name;
        _ocrText!.Text = FormatText(DocText(e.DocId));
        _ocrText.ScrollToHome();
    }

    private void SaveOcrText()
    {
        if (_ocrList?.SelectedItem is not OcrEntry e) return;
        var dlg = new SaveFileDialog { Filter = L.T("텍스트 파일") + "|*.txt", FileName = ViewerWindow.DeskFileName(e.Name) + ".txt" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, FormatText(DocText(e.DocId), e.Name), new UTF8Encoding(true));
            Status(L.T("텍스트 저장: ") + dlg.FileName);
        }
        catch (Exception ex) { Status(ex.Message, error: true); }
    }

    private void SaveAllOcr()
    {
        if (_ocrList?.ItemsSource is not List<OcrEntry> { Count: > 0 } items) return;
        var dlg = new OpenFolderDialog { Title = L.T("텍스트 파일을 저장할 폴더") };
        if (dlg.ShowDialog(this) != true) return;
        int n = 0;
        try
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in items)
            {
                var name = ViewerWindow.DeskFileName(e.Name);
                var file = name;
                for (int i = 2; !used.Add(file); i++) file = $"{name} ({i})";
                File.WriteAllText(Path.Combine(dlg.FolderName, file + ".txt"), FormatText(DocText(e.DocId), e.Name), new UTF8Encoding(true));
                n++;
            }
            Status(L.F("텍스트 파일 {0}개를 저장했습니다: {1}", n, dlg.FolderName));
        }
        catch (Exception ex) { Status(ex.Message, error: true); }
    }

    private void OpenOcrDoc()
    {
        if (_ocrList?.SelectedItem is OcrEntry e) OpenViewer(e.DocId, 0);
    }

    private async void RecognizeAgain(long id)
    {
        if (_core.Status().Ocr)
        {
            int n = 0;
            Try(() => n = _core.Call<int>("ocr.document", new { id, force = true }));
            Status(L.F("OCR 대기열에 {0}페이지 추가 (Tesseract)", n));
            return;
        }
        var pages = _core.Pages(id);
        if (await TryAsync(async () => Status(L.F("Windows OCR 완료: {0}페이지", await WindowsOcr.RecognizeAsync(_core, pages))), L.F("Windows OCR: {0}페이지 처리 중…", pages.Count)))
            AfterOcr();
    }

    /// <summary>New text arrived: refresh the count in the tree and the open OCR 저장소.</summary>
    private void AfterOcr()
    {
        BuildTree();
        if (_view == ViewKind.Ocr) ShowOcrLibrary();
    }
}

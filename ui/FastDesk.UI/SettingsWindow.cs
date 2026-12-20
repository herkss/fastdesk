using System.Windows;
using System.Windows.Controls;
using FastDesk.Core;
using Microsoft.Win32;

namespace FastDesk.UI;

/// <summary>Watched folders, virtual-printer options and OCR settings.</summary>
public sealed class SettingsWindow : Window
{
    private readonly FastDeskCore _core;
    private readonly List<Folder> _folders;
    private readonly ListBox _watchList = new() { Height = 150 };

    public SettingsWindow(FastDeskCore core, List<Folder> folders)
    {
        _core = core;
        _folders = folders;
        Title = "설정";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Style = (Style)Application.Current.FindResource(typeof(Window));
        SourceInitialized += (_, _) => Services.WindowStyling.Apply(this);

        var status = core.Status();
        var root = new StackPanel { Margin = new Thickness(20, 12, 20, 16) };

        root.Children.Add(Header("감시 폴더 (자동 가져오기)"));
        root.Children.Add(_watchList);
        var wb = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        wb.Children.Add(Btn("추가…", AddWatch));
        wb.Children.Add(Btn("제거", RemoveWatch));
        root.Children.Add(wb);

        root.Children.Add(Header("가상 프린터"));
        var autoBind = new CheckBox
        {
            Content = "인쇄한 문서를 날짜별 바인더로 자동 묶기",
            IsChecked = core.Call<string?>("settings.get", new { key = "printer.auto_bind" }) == "true",
        };
        autoBind.Click += (_, _) => core.Do("settings.set", new { key = "printer.auto_bind", value = autoBind.IsChecked == true ? "true" : "false" });
        root.Children.Add(autoBind);
        root.Children.Add(new TextBlock
        {
            Text = $"수신 폴더: {status.InboxDir}\n프린터 설치: FastDeskPrinter.exe install (관리자 권한)",
            Foreground = System.Windows.Media.Brushes.DimGray,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });

        root.Children.Add(Header("OCR"));
        root.Children.Add(new TextBlock { Text = status.Ocr ? "엔진: Tesseract (로컬)" : "엔진: Windows OCR (Tesseract 미설치)" });
        var langs = new TextBox { Text = status.OcrLangs, Margin = new Thickness(0, 4, 0, 0) };
        langs.LostFocus += (_, _) => core.Do("ocr.set_langs", new { langs = langs.Text.Trim() });
        root.Children.Add(new TextBlock { Text = "Tesseract 언어 (예: kor+jpn+eng)", Margin = new Thickness(0, 6, 0, 0) });
        root.Children.Add(langs);

        var close = Btn("닫기", () => Close());
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Margin = new Thickness(0, 14, 0, 0);
        root.Children.Add(close);
        Content = root;
        ReloadWatches();
    }

    private static TextBlock Header(string t) => new() { Text = t, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) };

    private static Button Btn(string t, Action a)
    {
        var b = new Button { Content = t, MinWidth = 80, Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(8, 3, 8, 3) };
        b.Click += (_, _) => a();
        return b;
    }

    private void ReloadWatches()
    {
        var names = _folders.ToDictionary(f => f.Id, f => f.Kind == "workspace" ? "작업 공간" : f.Kind == "inbox" ? "수신함" : f.Name);
        _watchList.ItemsSource = _core.Call<List<WatchedFolder>>("watch.list")
            .Select(w => new ListBoxItem
            {
                Tag = w.Id,
                Content = $"{w.Path}  →  {names.GetValueOrDefault(w.TargetFolderId, "?")}" + (w.Tags.Count > 0 ? $"  #{string.Join(" #", w.Tags)}" : "") + (w.AutoOcr ? "  [OCR]" : ""),
            }).ToList();
    }

    private void AddWatch()
    {
        var dlg = new OpenFolderDialog { Title = "감시할 폴더" };
        if (dlg.ShowDialog(this) != true) return;
        var target = Dialogs.ChooseFolder(this, _folders, "가져올 대상 폴더");
        if (target is null) return;
        var tags = Dialogs.Prompt(this, "초기 태그", "가져올 때 붙일 태그 (쉼표로 구분, 비워도 됨):", "") ?? "";
        var ocr = MessageBox.Show(this, "가져온 문서에 자동으로 OCR을 실행할까요? (Tesseract 필요)", "감시 폴더", MessageBoxButton.YesNo) == MessageBoxResult.Yes;
        try
        {
            _core.Call<long>("watch.add", new
            {
                path = dlg.FolderName,
                target = target.Value,
                tags = tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                auto_ocr = ocr,
            });
        }
        catch (CoreException ex) { MessageBox.Show(this, ex.Message); }
        ReloadWatches();
    }

    private void RemoveWatch()
    {
        if (_watchList.SelectedItem is ListBoxItem { Tag: long id })
        {
            _core.Do("watch.remove", new { id });
            ReloadWatches();
        }
    }
}

using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using FastDesk.Core;

namespace FastDesk.UI;

/// <summary>Help → About: version, engine, author and homepage.</summary>
public sealed class AboutWindow : Window
{
    public const string HomepageUrl = "http://www.herks.co.kr";
    public const string HomepageLabel = "www.herks.co.kr";

    /// <summary>"0.1.0" from the assembly; the build's commit (if any) is shown separately.</summary>
    public static (string Version, string? Build) AppVersion
    {
        get
        {
            var info = typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                       ?? typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
            var plus = info.IndexOf('+');
            if (plus < 0) return (info, null);
            var build = info[(plus + 1)..];
            return (info[..plus], build.Length > 7 ? build[..7] : build);
        }
    }

    public static void OpenHomepage()
    {
        try { Process.Start(new ProcessStartInfo(HomepageUrl) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "FastDesk"); }
    }

    public AboutWindow()
    {
        Title = L.T("FastDesk 정보");
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)Application.Current.FindResource(typeof(Window));
        SourceInitialized += (_, _) => Services.WindowStyling.Apply(this);

        var (version, build) = AppVersion;
        string engine = "?", pdfium = "✗";
        try
        {
            engine = FastDeskCore.Version;
            pdfium = App.Core.Status().Pdfium ? "✓" : "✗";
        }
        catch (Exception) { }

        var root = new StackPanel { Margin = new Thickness(28, 26, 28, 18) };

        var tile = new Border { Width = 76, Height = 76, CornerRadius = new CornerRadius(20), HorizontalAlignment = HorizontalAlignment.Center };
        tile.SetResourceReference(Border.BackgroundProperty, "Accent");
        tile.SetResourceReference(EffectProperty, "CardShadow");
        tile.Child = new TextBlock
        {
            Text = "",
            FontFamily = (FontFamily)FindResource("IconFont"),
            FontSize = 38,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        root.Children.Add(tile);
        root.Children.Add(Centered(new TextBlock { Text = "FastDesk", FontSize = 26, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0) }));
        root.Children.Add(Centered(Secondary(L.T("가상 데스크 문서 관리"))));
        root.Children.Add(Centered(new TextBlock
        {
            Text = L.F("버전 {0}", version) + (build is null ? "" : $"  ({build})"),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 12, 0, 0),
        }));
        root.Children.Add(Centered(Secondary(L.F("엔진 {0} · PDFium {1}", engine, pdfium), 11.5)));

        var line = new Border { Height = 1, Margin = new Thickness(0, 16, 0, 12) };
        line.SetResourceReference(Border.BackgroundProperty, "Hairline");
        root.Children.Add(line);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void Row(int r, string label, UIElement value)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = Secondary(label);
            l.Margin = new Thickness(0, 3, 16, 3);
            Grid.SetRow(l, r);
            Grid.SetRow(value, r);
            Grid.SetColumn(value, 1);
            grid.Children.Add(l);
            grid.Children.Add(value);
        }
        Row(0, L.T("제작자"), new TextBlock { Text = L.T("허경수 (헉스)"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 3, 0, 3) });
        var link = new Hyperlink(new Run(HomepageLabel)) { NavigateUri = new Uri(HomepageUrl) };
        link.SetResourceReference(TextElement.ForegroundProperty, "Accent");
        link.RequestNavigate += (_, e) => { OpenHomepage(); e.Handled = true; };
        Row(1, L.T("홈페이지"), new TextBlock(link) { Margin = new Thickness(0, 3, 0, 3) });
        root.Children.Add(grid);

        var oss = Secondary(L.T("오픈소스 구성 요소") + ": PDFium (BSD-3-Clause) · SQLite (Public Domain) · SkiaSharp (MIT) · " +
                            "Rust crates (MIT / Apache-2.0) · Tesseract OCR (Apache-2.0)", 11);
        oss.TextWrapping = TextWrapping.Wrap;
        oss.Margin = new Thickness(0, 14, 0, 0);
        root.Children.Add(oss);
        var copy = Secondary(L.T("© 2026 허경수 (헉스). All rights reserved."), 11);
        copy.Margin = new Thickness(0, 6, 0, 0);
        root.Children.Add(copy);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var copyInfo = new Button { Content = L.T("정보 복사"), MinWidth = 90 };
        copyInfo.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText($"FastDesk {version}{(build is null ? "" : $" ({build})")}\nEngine {engine} · PDFium {pdfium}\n" +
                                  $"{Environment.OSVersion} · .NET {Environment.Version} · {(Environment.Is64BitProcess ? "x64" : "x86")}");
            }
            catch (Exception) { }
        };
        var close = new Button { Content = L.T("닫기"), MinWidth = 90, IsDefault = true, IsCancel = true };
        close.Click += (_, _) => Close();
        buttons.Children.Add(copyInfo);
        buttons.Children.Add(close);
        root.Children.Add(buttons);
        Content = root;
    }

    private static TextBlock Centered(TextBlock t)
    {
        t.HorizontalAlignment = HorizontalAlignment.Center;
        t.TextAlignment = TextAlignment.Center;
        return t;
    }

    private static TextBlock Secondary(string text, double size = 12.5)
    {
        var t = new TextBlock { Text = text, FontSize = size };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        return t;
    }
}

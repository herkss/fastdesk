using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FastDesk.UI;

/// <summary>Help → About → Licenses: the FastDesk license agreement and the open-source notices.</summary>
public sealed class LicenseWindow : Window
{
    public static string Resource(string name)
    {
        using var s = typeof(LicenseWindow).Assembly.GetManifestResourceStream(name);
        if (s is null) return "";
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    public LicenseWindow()
    {
        Title = L.T("라이선스");
        Width = 760;
        Height = 640;
        MinWidth = 480;
        MinHeight = 360;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)Application.Current.FindResource(typeof(Window));
        SourceInitialized += (_, _) => Services.WindowStyling.Apply(this);

        var tabs = new TabControl { Margin = new Thickness(12, 10, 12, 0) };
        tabs.Items.Add(new TabItem { Header = L.T("프로그램 사용권 계약"), Content = Text(Resource("License.txt")) });
        tabs.Items.Add(new TabItem
        {
            Header = L.T("오픈소스 라이선스"),
            Content = Text(L.T("FastDesk에 포함된 오픈소스 구성 요소와 라이선스 전문입니다.") + "\n\n" + Resource("ThirdPartyNotices.txt")),
        });

        var close = new Button { Content = L.T("닫기"), MinWidth = 90, IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(12) };
        close.Click += (_, _) => Close();
        var root = new DockPanel();
        DockPanel.SetDock(close, Dock.Bottom);
        root.Children.Add(close);
        root.Children.Add(tabs);
        Content = root;
    }

    private static TextBox Text(string s) => new()
    {
        Text = s,
        IsReadOnly = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        FontFamily = new FontFamily("Consolas, Malgun Gothic, Segoe UI"),
        FontSize = 12,
        Padding = new Thickness(8),
        BorderThickness = new Thickness(0),
    };
}

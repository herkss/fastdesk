using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using SkiaSharp;

namespace FastDesk.UI.Services;

/// <summary>One colour/shape scheme. Name is the Korean source string (translated with <see cref="L.T"/>).</summary>
public sealed record ThemeSpec(
    string Id, string Name, bool Dark,
    Color Accent, Color WindowBg, Color SidebarBg, Color ToolbarBg, Color Surface, Color Hairline,
    Color TextPrimary, Color TextSecondary,
    Color DeskBg, Color ViewerBg, Color Binder,
    double RadiusControl, double RadiusPanel, double RadiusCard,
    double FontSize, string Font)
{
    public SKColor Sk(Color c) => new(c.R, c.G, c.B, c.A);
}

/// <summary>
/// Runtime theme switching. All XAML colours/radii are DynamicResource lookups into one merged
/// dictionary that <see cref="Apply"/> swaps; the Skia canvases read <see cref="Current"/> and
/// repaint on <see cref="Changed"/>.
/// </summary>
public static class Themes
{
    private static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private const string WinFont = "Segoe UI Variable Text, Segoe UI, Malgun Gothic, Yu Gothic UI, Microsoft YaHei UI";

    public static readonly ThemeSpec[] All =
    {
        // Windows 11 (Fluent) look — the familiar office default.
        new("default", "기본", false,
            C("#0067C0"), C("#F3F3F3"), C("#EBEBEB"), C("#FAFAFA"), C("#FFFFFF"), C("#DDDDDD"),
            C("#1B1B1B"), C("#5F5F5F"),
            C("#ECEEF1"), C("#E4E4E4"), C("#2E9E5B"),
            4, 8, 3, 13, WinFont),
        new("dark", "다크", true,
            C("#3B9CFF"), C("#1E1E20"), C("#18181A"), C("#252528"), C("#2D2D31"), C("#3A3A40"),
            C("#EDEDF0"), C("#A1A1A8"),
            C("#161618"), C("#121214"), C("#30D158"),
            6, 12, 5, 13, WinFont),
        // macOS Finder/Preview: neutral greys, soft shadows, blue accent.
        new("mac", "맥 스타일", false,
            C("#0A84FF"), C("#F5F5F7"), C("#ECECEF"), C("#F7F7F9"), C("#FFFFFF"), C("#E1E1E6"),
            C("#1D1D1F"), C("#6E6E73"),
            C("#F5F5F7"), C("#E8E8ED"), C("#34C759"),
            8, 14, 5, 13, "SF Pro Text, " + WinFont),
        // iOS: grouped-list background, white cards, large radii, slightly larger type.
        new("ios", "아이폰 스타일", false,
            C("#007AFF"), C("#F2F2F7"), C("#FFFFFF"), C("#F9F9FB"), C("#FFFFFF"), C("#D1D1D6"),
            C("#000000"), C("#8E8E93"),
            C("#F2F2F7"), C("#E5E5EA"), C("#34C759"),
            12, 22, 10, 14, "SF Pro Text, " + WinFont),
        // Samsung One UI: very round pill controls, airy light surfaces, vivid blue.
        new("galaxy", "갤럭시 스타일", false,
            C("#0381FE"), C("#F4F4F4"), C("#FAFAFA"), C("#F4F4F4"), C("#FFFFFF"), C("#E4E4E4"),
            C("#111111"), C("#6F6F6F"),
            C("#EFEFEF"), C("#E2E2E2"), C("#00B386"),
            18, 26, 12, 13.5, "SamsungOne, Samsung Sans, One UI Sans, " + WinFont),
        // 부드러운 다크: warm charcoal, low contrast text, muted sand accent — easy on the eyes at night.
        new("soft-dark", "부드러운 다크", true,
            C("#D9A65B"), C("#2A2826"), C("#24221F"), C("#302D2A"), C("#36332F"), C("#45413C"),
            C("#E6E1DA"), C("#A8A097"),
            C("#22201E"), C("#1D1B19"), C("#8FBF6A"),
            8, 14, 6, 13, WinFont),
        // 스무스 다크: deep slate blue-grey with a calm teal accent, rounded and quiet.
        new("smooth-dark", "스무스 다크", true,
            C("#4FC3C7"), C("#1F2630"), C("#1A2029"), C("#252D38"), C("#2B3440"), C("#38424F"),
            C("#E3E8EF"), C("#9AA6B5"),
            C("#181E26"), C("#141921"), C("#5BD6A0"),
            10, 16, 7, 13, WinFont),
        // 연한 다크: a dim grey (not black) — dark but bright enough for daytime offices.
        new("dim-dark", "연한 다크", true,
            C("#6FA8FF"), C("#3A3D42"), C("#34373B"), C("#404348"), C("#46494F"), C("#55595F"),
            C("#F1F2F4"), C("#B9BCC2"),
            C("#323539"), C("#2C2F33"), C("#58D68D"),
            6, 12, 5, 13, WinFont),
        // 미드나잇: navy night blue with a soft violet accent.
        new("midnight", "미드나잇", true,
            C("#9D8CFF"), C("#161A2E"), C("#121527"), C("#1C2138"), C("#222842"), C("#2F3655"),
            C("#E6E8F5"), C("#9CA2C3"),
            C("#11142A"), C("#0D1022"), C("#58D1A6"),
            8, 14, 6, 13, WinFont),
        // 민트: light, fresh mint-green surfaces with a green accent.
        new("mint", "민트", false,
            C("#109A7A"), C("#EEF6F3"), C("#E4F0EB"), C("#F5FAF8"), C("#FFFFFF"), C("#CFE3DB"),
            C("#17322A"), C("#5C7A70"),
            C("#E6F1EC"), C("#DCEAE4"), C("#1FA37A"),
            8, 14, 6, 13, WinFont),
        // 라벤더: light lilac surfaces with a purple accent.
        new("lavender", "라벤더", false,
            C("#7B5BD6"), C("#F4F1FA"), C("#ECE7F6"), C("#F8F6FC"), C("#FFFFFF"), C("#DDD5EE"),
            C("#251F36"), C("#6E6584"),
            C("#EFEBF7"), C("#E6E0F2"), C("#3FB37F"),
            10, 16, 7, 13, WinFont),
        // Warm paper tones — easy on the eyes for long reading sessions.
        new("paper", "종이 (세피아)", false,
            C("#B5651D"), C("#F5EFE3"), C("#EDE4D3"), C("#F8F3E9"), C("#FFFBF3"), C("#E0D5C1"),
            C("#3B2F22"), C("#85735D"),
            C("#EFE6D6"), C("#E6DCCB"), C("#6B8E23"),
            6, 12, 4, 13, WinFont),
    };

    /// <summary>Theme used until the user picks one (Settings / View → Theme).</summary>
    public const string DefaultId = "dark";

    public static ThemeSpec Current { get; private set; } = All.First(x => x.Id == DefaultId);
    public static event Action? Changed;

    private static ResourceDictionary? _dict;

    public static void Apply(string? id)
    {
        var t = All.FirstOrDefault(x => x.Id == id) ?? All.First(x => x.Id == DefaultId);
        Current = t;
        var d = new ResourceDictionary();
        void B(string key, Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            d[key] = b;
        }
        Color A(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
        var ink = t.Dark ? Colors.White : Colors.Black;

        d["AccentColor"] = t.Accent;
        B("Accent", t.Accent);
        B("AccentSoft", A(t.Accent, (byte)(t.Dark ? 0x40 : 0x1A)));
        B("AccentSofter", A(t.Accent, (byte)(t.Dark ? 0x26 : 0x0F)));
        B("WindowBg", t.WindowBg);
        B("SidebarBg", t.SidebarBg);
        B("ToolbarBg", t.ToolbarBg);
        B("Surface", t.Surface);
        B("Hairline", t.Hairline);
        B("HoverFill", A(ink, (byte)(t.Dark ? 0x17 : 0x0F)));
        B("PressFill", A(ink, (byte)(t.Dark ? 0x26 : 0x1F)));
        B("TextPrimary", t.TextPrimary);
        B("TextSecondary", t.TextSecondary);
        B("PanelBg", A(t.Surface, 0xEB));
        B("PanelBorder", A(ink, (byte)(t.Dark ? 0x1F : 0x14)));
        B("MenuBg", t.Dark ? t.Surface : Color.FromRgb(0xFF, 0xFF, 0xFF));
        B("ScrollThumb", A(ink, (byte)(t.Dark ? 0x60 : 0x55)));
        B("ErrorText", t.Dark ? C("#FF6B6B") : C("#C62828"));

        d["R.Control"] = new CornerRadius(t.RadiusControl);
        d["R.Small"] = new CornerRadius(Math.Max(3, Math.Min(t.RadiusControl - 2, 10)));
        d["R.Panel"] = new CornerRadius(t.RadiusPanel);
        d["R.Menu"] = new CornerRadius(Math.Min(t.RadiusPanel, 14));
        d["UiFontSize"] = t.FontSize;
        d["UiFont"] = new FontFamily(t.Font);

        DropShadowEffect Shadow(double blur, double depth, double opacity)
        {
            var e = new DropShadowEffect { BlurRadius = blur, ShadowDepth = depth, Direction = 270, Opacity = opacity, Color = Colors.Black };
            e.Freeze();
            return e;
        }
        d["SoftShadow"] = Shadow(24, 4, t.Dark ? 0.45 : 0.14);
        d["CardShadow"] = Shadow(10, 1, t.Dark ? 0.40 : 0.10);
        d["MenuShadow"] = Shadow(16, 3, t.Dark ? 0.50 : 0.16);

        var merged = Application.Current.Resources.MergedDictionaries;
        if (_dict is not null) merged.Remove(_dict);
        merged.Insert(0, d);
        _dict = d;

        foreach (Window w in Application.Current.Windows) WindowStyling.Apply(w);
        Changed?.Invoke();
    }
}

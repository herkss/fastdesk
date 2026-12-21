using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;

namespace FastDesk.UI;

/// <summary>
/// UI language. Korean is the source language: every UI string is written in Korean and
/// looked up in <see cref="Table"/> (Strings.cs) for English, Japanese, Spanish and Chinese.
/// XAML text is translated by walking the logical tree once after InitializeComponent
/// (<see cref="Apply"/>); code uses <see cref="T"/> / <see cref="F"/>.
/// The language is fixed for the process lifetime — changing it restarts the app.
/// </summary>
public static partial class L
{
    /// <summary>(setting value, name shown in the language picker — always in its own language).</summary>
    public static readonly (string Code, string Native)[] Languages =
    {
        ("system", ""),
        ("ko", "한국어"),
        ("en", "English"),
        ("ja", "日本語"),
        ("es", "Español"),
        ("zh", "中文(简体)"),
    };

    /// <summary>Stored setting: "system" or a language code.</summary>
    public static string Setting { get; private set; } = "system";

    /// <summary>Language the OS would pick (what "system" resolves to).</summary>
    public static string SystemCode { get; private set; } = "ko";

    /// <summary>Effective language code: ko, en, ja, es or zh.</summary>
    public static string Code { get; private set; } = "ko";

    private static int _col = -1; // column in Table; -1 = Korean source text

    public static void Init(string? setting)
    {
        Setting = Languages.Any(l => l.Code == setting) ? setting! : "system";
        SystemCode = FromCulture(CultureInfo.CurrentUICulture);
        Code = Setting == "system" ? SystemCode : Setting;
        _col = Code switch { "en" => 0, "ja" => 1, "es" => 2, "zh" => 3, _ => -1 };

        // Picks the right CJK glyph variants (Japanese vs Chinese vs Korean Han) and number formats.
        var ietf = Code switch { "ko" => "ko-KR", "ja" => "ja-JP", "es" => "es-ES", "zh" => "zh-CN", _ => "en-US" };
        var culture = CultureInfo.GetCultureInfo(ietf);
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        try
        {
            FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
                new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(ietf)));
        }
        catch (ArgumentException) { } // already overridden (Init is meant to run once at startup)
    }

    public static string FromCulture(CultureInfo c) => c.TwoLetterISOLanguageName switch
    {
        "ko" => "ko",
        "ja" => "ja",
        "es" => "es",
        "zh" => "zh",
        _ => "en",
    };

    public static string NativeName(string code) => Languages.FirstOrDefault(l => l.Code == code).Native ?? code;

    /// <summary>Translate a Korean source string (returned unchanged when no translation exists).</summary>
    public static string T(string ko)
    {
        if (_col < 0) return ko;
        return Table.TryGetValue(ko, out var t) && _col < t.Length && !string.IsNullOrEmpty(t[_col]) ? t[_col] : ko;
    }

    /// <summary>Translate, then string.Format with the given arguments.</summary>
    public static string F(string ko, params object?[] args) => string.Format(CultureInfo.CurrentCulture, T(ko), args);

    /// <summary>Translate the static text of a XAML tree: headers, contents, tool tips, text blocks, titles.</summary>
    public static void Apply(DependencyObject root)
    {
        if (_col < 0) return;
        Walk(root);
    }

    private static void Walk(object node)
    {
        switch (node)
        {
            case Window w:
                w.Title = T(w.Title);
                break;
            case HeaderedItemsControl { Header: string h } hi:
                hi.Header = T(h);
                break;
            case HeaderedContentControl { Header: string h } hc:
                hc.Header = T(h);
                break;
            case TextBlock tb when tb.Inlines.Count <= 1:
                if (!string.IsNullOrEmpty(tb.Text)) tb.Text = T(tb.Text);
                break;
        }
        if (node is ContentControl { Content: string c } cc and not Window) cc.Content = T(c);
        if (node is FrameworkElement { ToolTip: string tip } fe) fe.ToolTip = T(tip);
        if (node is ListView { View: GridView gv })
            foreach (var col in gv.Columns)
                if (col.Header is string ch) col.Header = T(ch);

        if (node is not DependencyObject d) return;
        foreach (var child in LogicalTreeHelper.GetChildren(d).Cast<object>().ToList())
            Walk(child);
    }
}

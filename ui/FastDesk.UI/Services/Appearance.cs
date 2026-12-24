namespace FastDesk.UI.Services;

/// <summary>
/// Look options from Settings → 일반: the canvas background grid, the 화면 고정 control and the
/// top menu icons. Stored in the desk's settings table and applied immediately.
/// </summary>
public static class Appearance
{
    public static readonly (string Id, string Name)[] Grids =
    {
        ("dots", "점"),
        ("lines", "줄 (가로·세로선)"),
        ("graph", "모눈종이 (굵은 선 + 가는 선)"),
        ("cross", "십자 (+)"),
        ("ruled", "공책 줄 (가로선)"),
        ("none", "없음"),
    };

    public static readonly (string Id, string Name)[] LockStyles =
    {
        ("switch", "슬라이드 스위치"),
        ("button", "자물쇠 단추"),
        ("chip", "동그란 자물쇠 아이콘"),
        ("check", "기본 체크박스"),
    };

    public static readonly (string Id, string Name)[] RibbonStyles =
    {
        ("flat", "아이콘만 (기본)"),
        ("button", "버튼식 (테두리)"),
        ("tile", "타일식 (색 채움)"),
    };

    public static string Grid { get; private set; } = "dots";
    public static string LockStyle { get; private set; } = "switch";
    public static string RibbonStyle { get; private set; } = "flat";

    public static event Action? Changed;

    public static void Load(Func<string, string?> get)
    {
        Grid = Pick(Grids, get("ui.grid"), Grid);
        LockStyle = Pick(LockStyles, get("ui.lock_style"), LockStyle);
        RibbonStyle = Pick(RibbonStyles, get("ui.ribbon_style"), RibbonStyle);
    }

    public static void Set(string key, string value, Action<string, string> save)
    {
        switch (key)
        {
            case "ui.grid": Grid = Pick(Grids, value, Grid); break;
            case "ui.lock_style": LockStyle = Pick(LockStyles, value, LockStyle); break;
            case "ui.ribbon_style": RibbonStyle = Pick(RibbonStyles, value, RibbonStyle); break;
            default: return;
        }
        save(key, value);
        Changed?.Invoke();
    }

    private static string Pick((string Id, string Name)[] list, string? v, string fallback) =>
        list.Any(x => x.Id == v) ? v! : fallback;
}

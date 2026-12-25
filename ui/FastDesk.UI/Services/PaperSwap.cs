using FastDesk.Core;

namespace FastDesk.UI.Services;

/// <summary>
/// 용지 바꾸기 (A4 ↔ A3): a document is printed onto the other paper of a pair chosen in Settings —
/// an A4 document comes out on A3, an A3 one on A4 — scaled to fit, as a new PDF on the desk.
/// </summary>
public static class PaperSwap
{
    public const string Key = "paper.swap";

    /// <summary>Paper sizes (name, short side, long side in points).</summary>
    public static readonly (string Name, double Short, double Long)[] Papers =
    {
        ("A2", 1190.55, 1683.78), ("A3", 841.89, 1190.55), ("A4", 595.28, 841.89), ("A5", 419.53, 595.28),
        ("B3", 1031.81, 1459.84), ("B4", 728.50, 1031.81), ("B5", 515.91, 728.50),
        ("Letter", 612, 792), ("Legal", 612, 1008), ("Tabloid", 792, 1224),
    };

    public static (string A, string B) Pair(FastDeskCore core)
    {
        string? v = null;
        try { v = core.Call<string?>("settings.get", new { key = Key }); } catch (CoreException) { }
        var p = (v ?? "").Split('|');
        return p.Length == 2 && Papers.Any(x => x.Name == p[0]) && Papers.Any(x => x.Name == p[1]) && p[0] != p[1] ? (p[0], p[1]) : ("A4", "A3");
    }

    public static void SavePair(FastDeskCore core, string a, string b)
    {
        try { core.Do("settings.set", new { key = Key, value = $"{a}|{b}" }); } catch (CoreException) { }
    }

    public static (string Name, double Short, double Long) Paper(string name) => Papers.First(p => p.Name == name);

    /// <summary>The paper a document goes onto: the other one of the pair, judged by the first page —
    /// whichever of the two its long side is closer to is the paper it is on now.</summary>
    public static (string Name, double Short, double Long) TargetFor(FastDeskCore core, DeskDocument d)
    {
        var (a, b) = Pair(core);
        var pa = Paper(a); var pb = Paper(b);
        double longSide = 842;
        if (d.Cover is { } c) { var (w, h) = c.DisplaySize; longSide = Math.Max(w, h); }
        return Math.Abs(longSide - pa.Long) <= Math.Abs(longSide - pb.Long) ? pb : pa;
    }
}

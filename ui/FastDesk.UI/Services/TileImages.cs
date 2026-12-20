using FastDesk.Core;
using SkiaSharp;

namespace FastDesk.UI.Services;

/// <summary>
/// UI-side cache of decoded tiles as SKImages. Never blocks: a miss asks the core (which queues
/// the render on its worker pool) and the caller repaints on the next <c>tile_ready</c> event.
/// </summary>
public sealed class TileImages
{
    public const int Tile = 512;
    private readonly FastDeskCore _core;
    private readonly int _capacity;
    private readonly Dictionary<string, LinkedListNode<(string Key, SKImage Img)>> _map = new();
    private readonly LinkedList<(string Key, SKImage Img)> _lru = new();
    private readonly Dictionary<string, long> _asked = new();

    public TileImages(FastDeskCore core, int capacity = 600)
    {
        _core = core;
        _capacity = capacity;
    }

    private static string K(string blob, uint page, byte level, uint tx, uint ty) => $"{blob}/{page}/{level}/{tx}/{ty}";

    public SKImage? Get(string blob, uint page, byte level, uint tx = 0, uint ty = 0)
    {
        var key = K(blob, page, level, tx, ty);
        if (_map.TryGetValue(key, out var node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
            return node.Value.Img;
        }
        // Throttle repeated asks for the same pending tile.
        long now = Environment.TickCount64;
        if (_asked.TryGetValue(key, out var t) && now - t < 200) return null;
        _asked[key] = now;
        if (!_core.TryGetTile(blob, page, level, tx, ty, out var rgba, out int w, out int h) || rgba is null) return null;
        _asked.Remove(key);
        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var img = SKImage.FromPixelCopy(info, rgba);
        if (img is null) return null;
        var n = _lru.AddFirst((key, img));
        _map[key] = n;
        while (_map.Count > _capacity && _lru.Last is { } last)
        {
            _lru.RemoveLast();
            _map.Remove(last.Value.Key);
            last.Value.Img.Dispose();
        }
        return img;
    }

    /// <summary>A tile_ready event arrived: let the next paint ask again immediately.</summary>
    public void OnTileReady(string blob, uint page)
    {
        var prefix = $"{blob}/{page}/";
        foreach (var k in _asked.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            _asked.Remove(k);
    }

    /// <summary>(pixel width, pixel height, columns, rows) of a page at a pyramid level (matches core tile_cache).</summary>
    public static (int W, int H, int Cols, int Rows) LevelDims(double wPt, double hPt, int level)
    {
        double s = LevelScale(level);
        int w = Math.Max(1, (int)Math.Round(wPt * s));
        int h = Math.Max(1, (int)Math.Round(hPt * s));
        return (w, h, (w + Tile - 1) / Tile, (h + Tile - 1) / Tile);
    }

    /// <summary>Pixels per point: level 3 = 200 dpi, each level below halves it.</summary>
    public static double LevelScale(int level) => 200.0 / 72.0 / (1 << (3 - Math.Clamp(level, 0, 3)));

    /// <summary>Smallest level whose resolution covers <paramref name="pxPerPt"/> screen pixels per point.</summary>
    public static byte LevelFor(double pxPerPt)
    {
        for (byte l = 0; l < 4; l++)
            if (LevelScale(l) >= pxPerPt * 0.9) return l;
        return 3;
    }
}

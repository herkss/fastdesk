using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace FastDesk.Core;

public sealed class CoreException(string message) : Exception(message);

/// <summary>
/// Managed facade over the Rust engine. Every call is thread-safe; long-running calls
/// (import/export/package) should be awaited via the *Async helpers so the UI thread never blocks.
/// </summary>
public sealed class FastDeskCore : IDisposable
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private IntPtr _h;

    public FastDeskCore(string root, object? options = null)
    {
        _h = Native.Open(root, options is null ? null : JsonSerializer.Serialize(options, Json));
        if (_h == IntPtr.Zero) throw new CoreException($"FastDesk core could not open '{root}'");
    }

    public static string Version => Marshal.PtrToStringUTF8(Native.Version()) ?? "?";

    public void Dispose()
    {
        if (_h != IntPtr.Zero)
        {
            Native.Close(_h);
            _h = IntPtr.Zero;
        }
    }

    /// <summary>Raw JSON-RPC style call; throws CoreException on {"error":…}.</summary>
    public JsonNode? CallRaw(string method, object? args = null)
    {
        if (_h == IntPtr.Zero) throw new ObjectDisposedException(nameof(FastDeskCore));
        string a = args is null ? "{}" : JsonSerializer.Serialize(args, Json);
        IntPtr p = Native.Call(_h, method, a);
        if (p == IntPtr.Zero) throw new CoreException("core returned null");
        string s;
        try { s = Marshal.PtrToStringUTF8(p) ?? "{}"; }
        finally { Native.FreeString(p); }
        var node = JsonNode.Parse(s)!;
        if (node["error"] is { } err) throw new CoreException(err.GetValue<string>());
        return node["ok"];
    }

    public T Call<T>(string method, object? args = null)
    {
        var n = CallRaw(method, args);
        return n is null ? default! : n.Deserialize<T>(Json)!;
    }

    public void Do(string method, object? args = null) => CallRaw(method, args);

    public Task<T> CallAsync<T>(string method, object? args = null) => Task.Run(() => Call<T>(method, args));
    public Task DoAsync(string method, object? args = null) => Task.Run(() => Do(method, args));

    /// <summary>Copy a tile (RGBA8 straight alpha). Returns false while it is being produced.</summary>
    public unsafe bool TryGetTile(string blob, uint page, byte level, uint tx, uint ty, out byte[]? rgba, out int width, out int height)
    {
        rgba = null;
        width = height = 0;
        int r = Native.Tile(_h, blob, page, level, tx, ty, null, 0, out uint w, out uint h);
        if (r == 0 || r == -2) return false;
        var buf = new byte[checked((int)(w * h * 4))];
        fixed (byte* p = buf)
        {
            r = Native.Tile(_h, blob, page, level, tx, ty, p, (uint)buf.Length, out w, out h);
        }
        if (r != 1) return false;
        rgba = buf;
        width = (int)w;
        height = (int)h;
        return true;
    }

    // ------------------------------------------------------------------ typed helpers

    public CoreStatus Status() => Call<CoreStatus>("status");
    public List<CoreEvent> PollEvents(int max = 512) => Call<List<CoreEvent>>("events.poll", new { max });

    public List<Folder> Folders() => Call<List<Folder>>("folders.list");
    public SystemFolders SystemFolders() => Call<SystemFolders>("folders.system");
    public long CreateFolder(long? parent, string name, string? linkPath = null) =>
        Call<long>("folders.create", new { parent, name, link_path = linkPath });

    public List<DeskDocument> Documents(long folder) => Call<List<DeskDocument>>("docs.list", new { folder });
    public List<DeskDocument> DocumentsByTag(string tag) => Call<List<DeskDocument>>("docs.by_tag", new { tag });
    public DeskDocument Document(long id) => Call<DeskDocument>("docs.get", new { id });
    public List<DeskDocument> BinderChildren(long id) => Call<List<DeskDocument>>("docs.children", new { id });
    public List<Page> Pages(long docId) => Call<List<Page>>("pages.list", new { id = docId });
    public List<Annotation> Annotations(long pageId) => Call<List<Annotation>>("annots.list", new { id = pageId });

    public long AddAnnotation(long page, Annotation a) => Call<long>("annots.add", new { page, annotation = AnnotationPayload(a) });
    public void UpdateAnnotation(long id, Annotation a) => Do("annots.update", new { id, annotation = AnnotationPayload(a) });

    /// <summary>Strip row fields (id/page_id/z) so the payload is a pure AnnotationKind.</summary>
    public static JsonObject AnnotationPayload(Annotation a)
    {
        var o = JsonSerializer.SerializeToNode(a, Json)!.AsObject();
        o.Remove("id");
        o.Remove("page_id");
        o.Remove("z");
        return o;
    }

    public List<SearchHit> Search(string q, int limit = 200) => Call<List<SearchHit>>("search", new { q, limit });
    public string? Undo() => Call<string?>("undo");
    public string? Redo() => Call<string?>("redo");
    public History History() => Call<History>("history");
    public List<TagCount> Tags()
    {
        // core returns [[name, count], …]
        var n = CallRaw("tags.list")!.AsArray();
        return n.Select(x => new TagCount { Name = x![0]!.GetValue<string>(), Count = x[1]!.GetValue<long>() }).ToList();
    }
}

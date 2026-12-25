using System.Text.Json.Serialization;

namespace FastDesk.Core;

// Mirrors core/src/model.rs. JSON uses snake_case (see FastDeskCore.Json).

public sealed class Folder
{
    public long Id { get; set; }
    public long? ParentId { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "user"; // workspace|user|inbox|link|tags|trash
    public string? LinkPath { get; set; }
}

public sealed class SystemFolders
{
    public long Workspace { get; set; }
    public long Inbox { get; set; }
    public long Links { get; set; }
    public long Tags { get; set; }
    public long Trash { get; set; }
    public long Received { get; set; }
    public long Sent { get; set; }
}

public sealed class CropRect
{
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; }
    public double H { get; set; }
}

public sealed class Page
{
    public long Id { get; set; }
    public long DocId { get; set; }
    public long Ord { get; set; }
    public string Blob { get; set; } = "";
    public uint SrcIndex { get; set; }
    /// <summary>Source display size in points (before user rotation/crop).</summary>
    public double Width { get; set; }
    public double Height { get; set; }
    public int Rotation { get; set; }
    public CropRect? Crop { get; set; }

    [JsonIgnore]
    public (double W, double H) DisplaySize
    {
        get
        {
            var (w, h) = Crop is { } c ? (c.W, c.H) : (Width, Height);
            return Rotation % 180 == 0 ? (w, h) : (h, w);
        }
    }
}

public sealed class PageNumbering
{
    public string Position { get; set; } = "bottom_center";
    public long Start { get; set; } = 1;
    public string Format { get; set; } = "{n}";
    public double FontSize { get; set; } = 10;
    public double Margin { get; set; } = 24;
    public long SkipFirst { get; set; }
    public string Color { get; set; } = "#000000ff";

    public string? Label(long index, long total)
    {
        if (index < SkipFirst) return null;
        long n = Start + index - SkipFirst;
        long t = Start + total - 1 - SkipFirst;
        return Format.Replace("{n}", n.ToString()).Replace("{total}", t.ToString());
    }
}

public sealed class DeskDocument
{
    public long Id { get; set; }
    public long? FolderId { get; set; }
    public string Kind { get; set; } = "doc"; // doc|binder
    public string Name { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public long Z { get; set; }
    public long Created { get; set; }
    public long Modified { get; set; }
    public long PageCount { get; set; }
    public Page? Cover { get; set; }
    public List<string> Tags { get; set; } = new();
    public PageNumbering? PageNumbering { get; set; }

    [JsonIgnore] public bool IsBinder => Kind == "binder";
}

/// <summary>Union of all annotation kinds (core/src/model.rs AnnotationKind). Null fields are omitted.</summary>
public sealed class Annotation
{
    public long Id { get; set; }
    public long PageId { get; set; }
    public long Z { get; set; }
    public string Kind { get; set; } = "rect"; // sticky|highlight|text|rect|ellipse|line|stamp|mask

    public double? X { get; set; }
    public double? Y { get; set; }
    public double? W { get; set; }
    public double? H { get; set; }
    public string? Color { get; set; }
    public string? Text { get; set; }
    public bool? Collapsed { get; set; }
    public List<double[]>? Points { get; set; }
    public double? Width { get; set; }
    public string? Font { get; set; }
    public double? Size { get; set; }
    public string? Background { get; set; }
    public string? Stroke { get; set; }
    public string? Fill { get; set; }
    public double? X1 { get; set; }
    public double? Y1 { get; set; }
    public double? X2 { get; set; }
    public double? Y2 { get; set; }
    public bool? ArrowStart { get; set; }
    public bool? ArrowEnd { get; set; }
    public string? Style { get; set; } // approved|rejected|received|confidential|date|custom|image
    public string? Date { get; set; }
    public string? ImageBlob { get; set; }
    /// <summary>Post-it outline: square | rounded | folded.</summary>
    public string? Shape { get; set; }
    public string? TextColor { get; set; }
    /// <summary>Outline colour of post-its and text boxes.</summary>
    public string? Border { get; set; }
    /// <summary>Corner radius of rectangles.</summary>
    public double? Radius { get; set; }
    /// <summary>Line style: null/solid | dash | dot.</summary>
    public string? Dash { get; set; }
    /// <summary>Stamps: turned this many degrees clockwise about the centre (null = upright).</summary>
    public double? Angle { get; set; }

    /// <summary>Payload for annots.add/update (no id/page/z).</summary>
    public Annotation ToPayload()
    {
        var c = (Annotation)MemberwiseClone();
        return c;
    }

    public (double X, double Y, double W, double H) Bounds()
    {
        switch (Kind)
        {
            case "line":
            {
                double pad = (Width ?? 2) * 4;
                double x1 = X1 ?? 0, y1 = Y1 ?? 0, x2 = X2 ?? 0, y2 = Y2 ?? 0;
                return (Math.Min(x1, x2) - pad, Math.Min(y1, y2) - pad, Math.Abs(x1 - x2) + 2 * pad, Math.Abs(y1 - y2) + 2 * pad);
            }
            case "highlight":
            {
                if (Points is not { Count: > 0 }) return (0, 0, 0, 0);
                double p = (Width ?? 12) / 2;
                double minX = Points.Min(q => q[0]), minY = Points.Min(q => q[1]);
                double maxX = Points.Max(q => q[0]), maxY = Points.Max(q => q[1]);
                return (minX - p, minY - p, maxX - minX + 2 * p, maxY - minY + 2 * p);
            }
            case "sticky" when Collapsed == true:
                return (X ?? 0, Y ?? 0, 18, 18);
            default:
                return (X ?? 0, Y ?? 0, W ?? 0, H ?? 0);
        }
    }
}

public sealed class SearchHit
{
    public long DocId { get; set; }
    public long DeskDocId { get; set; }
    public string DocName { get; set; } = "";
    public long? PageId { get; set; }
    public long? PageIndex { get; set; }
    public string Field { get; set; } = "";
    public string Snippet { get; set; } = "";
}

public sealed class WatchedFolder
{
    public long Id { get; set; }
    public string Path { get; set; } = "";
    public long TargetFolderId { get; set; }
    public List<string> Tags { get; set; } = new();
    public bool AutoOcr { get; set; }
}

/// <summary>A document in the OCR 저장소 (recognized text, not a PDF's own text layer).</summary>
public sealed class OcrEntry
{
    public long DocId { get; set; }
    public string Name { get; set; } = "";
    public long? FolderId { get; set; }
    public long PagesWithText { get; set; }
    public long PageCount { get; set; }
    public long Chars { get; set; }
    public long Updated { get; set; }
    public string Info => $"{PagesWithText}/{PageCount} · {Chars:N0}";
    public string When => DateTimeOffset.FromUnixTimeMilliseconds(Updated).LocalDateTime.ToString("yyyy-MM-dd HH:mm");
}

public sealed class UprightResult
{
    public int Rotated { get; set; }
    public List<long> Unknown { get; set; } = new();
}

public sealed class PageText
{
    public long PageId { get; set; }
    public long Page { get; set; }
    public string Source { get; set; } = "";
    public string Text { get; set; } = "";
}

public sealed class LinkEntry
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsDir { get; set; }
    public ulong Size { get; set; }
    public long Modified { get; set; }
    public bool Supported { get; set; }
}

public sealed class CacheStats
{
    public long L1Bytes { get; set; }
    public long L1Tiles { get; set; }
    public long L1Capacity { get; set; }
    public long Queued { get; set; }
    public long PagesRendered { get; set; }
}

public sealed class CoreStatus
{
    public string Root { get; set; } = "";
    public bool Pdfium { get; set; }
    public bool Ocr { get; set; }
    public string OcrLangs { get; set; } = "";
    public string InboxDir { get; set; } = "";
    public long TextPending { get; set; }
    public CacheStats Tiles { get; set; } = new();
}

/// <summary>Core → UI event (core/src/events.rs).</summary>
public sealed class CoreEvent
{
    public string Type { get; set; } = "";
    public string? Blob { get; set; }
    public uint? Page { get; set; }
    public byte? Level { get; set; }
    public long? DocId { get; set; }
    public long? FolderId { get; set; }
    public string? Name { get; set; }
    public string? Source { get; set; }
    public double? ElapsedMs { get; set; }
    public long? PageId { get; set; }
    public string? What { get; set; }
    public string? Message { get; set; }
    /// <summary>share events: collaborator or transfer id, and who it came from.</summary>
    public long? Id { get; set; }
    public string? From { get; set; }
}

public sealed class ImportResult
{
    public List<long> Ids { get; set; } = new();
    public List<string> Errors { get; set; } = new();
}

public sealed class History
{
    public List<string> Undo { get; set; } = new();
    public List<string> Redo { get; set; } = new();
}

public sealed class TagCount
{
    public string Name { get; set; } = "";
    public long Count { get; set; }
}

/// <summary>docs.properties (core/src/model.rs DocProperties). Tuples arrive as JSON arrays.</summary>
public sealed class DocProperties
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "doc";
    public List<string> FolderPath { get; set; } = new();
    public string? FolderKind { get; set; }
    public string? InBinder { get; set; }
    public long Created { get; set; }
    public long Modified { get; set; }
    public int PageCount { get; set; }
    public List<string> Tags { get; set; } = new();
    public bool PageNumbering { get; set; }
    public List<System.Text.Json.JsonElement[]> Children { get; set; } = new();
    public List<SourceInfo> Sources { get; set; } = new();
    public List<double[]> PageSizes { get; set; } = new();
    public int RotatedPages { get; set; }
    public int CroppedPages { get; set; }
    public List<System.Text.Json.JsonElement[]> Annotations { get; set; } = new();
    public int TextPages { get; set; }
}

public sealed class SourceInfo
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "pdf";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    public int Pages { get; set; }
}

// ---------------------------------------------------------------------------- sharing

public sealed class ShareIdentity
{
    public string Device { get; set; } = "";
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string Public { get; set; } = "";
    public bool Running { get; set; }
    public int Port { get; set; }
    public List<string> Addrs { get; set; } = new();
    public bool Receive { get; set; } = true;
}

public sealed class Collaborator
{
    public long Id { get; set; }
    public string? Device { get; set; }
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    /// <summary>invited · pending · active · blocked</summary>
    public string Status { get; set; } = "";
    public string Message { get; set; } = "";
    public bool Online { get; set; }
    public long LastSeen { get; set; }
    public List<string> Addrs { get; set; } = new();
    public long Created { get; set; }
    public long Sent { get; set; }
    public long Received { get; set; }
    public string Fingerprint { get; set; } = "";
    [JsonIgnore] public string Display => Name.Length > 0 ? Name : Email.Length > 0 ? Email : "?";
}

/// <summary>A folder a collaborator shares with this desk (share.remote_folders).</summary>
public sealed class RemoteFolder
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>workspace · user · inbox · received · sent …</summary>
    public string Kind { get; set; } = "";
    public long Count { get; set; }
}

/// <summary>One line of a chat conversation: a message, or a document sent / received (share.chat_history).</summary>
public sealed class ChatEntry
{
    public long Id { get; set; }
    /// <summary>text · doc</summary>
    public string Kind { get; set; } = "";
    /// <summary>out · in</summary>
    public string Direction { get; set; } = "";
    public long CollaboratorId { get; set; }
    public string Body { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Error { get; set; }
    public long? DocId { get; set; }
    public long Pages { get; set; }
    public bool Unread { get; set; }
    public long Created { get; set; }
}

public sealed class ChatUnread
{
    public long CollaboratorId { get; set; }
    public int Count { get; set; }
}

public sealed class ShareItem
{
    public long Id { get; set; }
    public string Transfer { get; set; } = "";
    public string Direction { get; set; } = "";
    public long CollaboratorId { get; set; }
    public string PeerName { get; set; } = "";
    public string Name { get; set; } = "";
    public string Message { get; set; } = "";
    public string Format { get; set; } = "";
    public long Pages { get; set; }
    public long Size { get; set; }
    /// <summary>out: queued · delivered · exported · cancelled — in: received</summary>
    public string Status { get; set; } = "";
    public string? Error { get; set; }
    public long? DocId { get; set; }
    public bool Unread { get; set; }
    public long Attempts { get; set; }
    public long Created { get; set; }
    public long Updated { get; set; }
}

public sealed class NearbyPeer
{
    public string Device { get; set; } = "";
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string Addr { get; set; } = "";
    public long? CollaboratorId { get; set; }
    public string? Status { get; set; }
}

public sealed class InviteCode
{
    public long Id { get; set; }
    public string Code { get; set; } = "";
}

public sealed class AcceptResult
{
    public bool Delivered { get; set; }
    public string Code { get; set; } = "";
}

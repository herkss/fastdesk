// Usage: BindingSmoke <sample.pdf>   (fastdesk_core + pdfium must be loadable)
using FastDesk.Core;

static void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}");
    if (!ok) Environment.Exit(1);
}

var root = Path.Combine(Path.GetTempPath(), "fd-smoke-" + Guid.NewGuid().ToString("N"));
using var core = new FastDeskCore(root, new { tile_workers = 2, pyramid = false });
Console.WriteLine($"core {FastDeskCore.Version} at {root}");
var sys = core.SystemFolders();
Check(sys.Workspace > 0 && sys.Trash > 0, "system folders");
var f = core.CreateFolder(sys.Workspace, "한글 폴더 日本語");
Check(core.Folders().Any(x => x.Id == f && x.Name == "한글 폴더 日本語"), "unicode folder round trip");

var pdf = args.Length > 0 ? args[0] : throw new ArgumentException("pass a sample PDF");
var imp = core.Call<ImportResult>("import.files", new { paths = new[] { pdf }, folder = f, tags = new[] { "견적" } });
Check(imp.Ids.Count == 1 && imp.Errors.Count == 0, "import");
var doc = core.Document(imp.Ids[0]);
Check(doc.Tags.Contains("견적") && doc.PageCount > 0 && doc.Cover != null, $"document dto ({doc.PageCount} pages)");
var pages = core.Pages(doc.Id);

var a = new Annotation { Kind = "sticky", X = 10, Y = 20, W = 100, H = 60, Text = "메모", Color = "#fff176ff" };
var aid = core.AddAnnotation(pages[0].Id, a);
var back = core.Annotations(pages[0].Id).Single();
Check(back.Id == aid && back.Kind == "sticky" && back.Text == "메모" && back.X == 10, "annotation union round trip");
back.Text = "수정";
core.UpdateAnnotation(aid, back);
Check(core.Annotations(pages[0].Id)[0].Text == "수정", "annotation update");
core.Do("pages.rotate", new { ids = new[] { pages[0].Id }, delta = 90 });
Check(core.Pages(doc.Id)[0].DisplaySize.W == pages[0].Height, "rotation → display size");
Check(core.Undo() == "Rotate" && core.Pages(doc.Id)[0].Rotation == 0, "undo");
core.Do("docs.set_positions", new { moves = new[] { new object[] { doc.Id, 400.5, 300.25 } } });
Check(core.Document(doc.Id).X == 400.5, "positions tuple encoding");

// Non-blocking tile fetch: pending first, ready after the event.
var sw = System.Diagnostics.Stopwatch.StartNew();
byte[]? rgba = null; int w = 0, h = 0;
while (sw.ElapsedMilliseconds < 10000 && !core.TryGetTile(pages[0].Blob, pages[0].SrcIndex, 0, 0, 0, out rgba, out w, out h))
    Thread.Sleep(10);
Check(rgba != null && rgba.Length == w * h * 4, $"thumbnail tile {w}x{h} in {sw.ElapsedMilliseconds} ms");
var evs = core.PollEvents();
Check(evs.Any(e => e.Type == "document_imported" && e.DocId == doc.Id), "events.poll typed");

try { core.Do("docs.get", new { id = 99999 }); Check(false, "error mapping"); }
catch (CoreException e) { Check(e.Message.Contains("not found"), "error → CoreException"); }

var out1 = Path.Combine(root, "out.pdf");
core.Do("export.pdf", new { ids = new[] { doc.Id }, path = out1, mode = "flatten" });
Check(new FileInfo(out1).Length > 0, "export.pdf");
var hits = core.Search(doc.Name.Length >= 3 ? doc.Name[..3] : doc.Name);
Check(hits.Any(x => x.DocId == doc.Id), "search");
Check(core.Status().Pdfium, "status");
Console.WriteLine("ALL PASS");

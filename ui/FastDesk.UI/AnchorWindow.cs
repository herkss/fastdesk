using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using FastDesk.Core;
using FastDesk.UI.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace FastDesk.UI;

/// <summary>
/// 앙카 산출 / 스리브 산출 — aiwa's counting engine (Assets/anchor/engine, copied unchanged from
/// aiwa web/anchor by tools/sync-aiwa-anchor.sh) running in WebView2 on the document's PDF.
/// The screen around it (Assets/anchor/host.*) shows the counts, lets the user correct them and
/// learns from corrections; samples stay in this desk's settings (anchor.samples), no server.
/// </summary>
public sealed class AnchorWindow : Window
{
    /// <summary>What the main window does for us: place a finished report (PDF) on the desk.</summary>
    public sealed record Host(Func<string, string, Task> PlacePdf);

    private const string AssetsHost = "anchor.fastdesk";
    private const string DocHost = "doc.fastdesk";
    private const string SamplesKey = "anchor.samples";

    private readonly FastDeskCore _core;
    private readonly Host _host;
    private readonly long _docId;
    private readonly string _name;
    private string _mode;
    private readonly string _work = Path.Combine(Path.GetTempPath(), "FastDeskAnchor", Guid.NewGuid().ToString("N"));
    private readonly WebView2 _web = new();

    public static void Open(Window owner, FastDeskCore core, Host host, DeskDocument doc, string mode, int? page = null)
    {
        var w = new AnchorWindow(core, host, doc, mode, page) { Owner = owner };
        w.Show();
    }

    private readonly int? _page;

    private AnchorWindow(FastDeskCore core, Host host, DeskDocument doc, string mode, int? page)
    {
        _page = page;
        _core = core;
        _host = host;
        _docId = doc.Id;
        _name = doc.Name;
        _mode = mode;
        Width = 1400;
        Height = 900;
        MinWidth = 900;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)Application.Current.FindResource(typeof(Window));
        SourceInitialized += (_, _) => WindowStyling.Apply(this);
        UpdateTitle();
        Content = _web;
        Loaded += async (_, _) => await Start();
        Closed += (_, _) =>
        {
            try { _web.Dispose(); } catch (Exception) { }
            try { Directory.Delete(_work, recursive: true); } catch (Exception) { }
        };
    }

    private void UpdateTitle() =>
        Title = $"{(_mode == "sleeve" ? L.T("스리브 산출") : L.T("앙카 산출"))} — {_name}{(_page is { } p ? " · " + L.F("{0}쪽", p) : "")}";

    private async Task Start()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "Assets", "anchor");
        if (!File.Exists(Path.Combine(assets, "host.html")))
        {
            MessageBox.Show(this, L.T("산출 화면 파일을 찾을 수 없습니다. FastDesk를 다시 설치해 주세요."), Title);
            Close();
            return;
        }
        Directory.CreateDirectory(_work);
        var pdf = Path.Combine(_work, "drawing.pdf");
        try
        {
            // Annotations stay as PDF annotations (the engine reads only the page drawing); masks are burnt in.
            await _core.DoAsync("export.pdf", new { ids = new[] { _docId }, path = pdf, mode = "editable" });
        }
        catch (CoreException ex)
        {
            MessageBox.Show(this, ex.Message, Title);
            Close();
            return;
        }
        try
        {
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastDesk", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, data);
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            NoRuntime();
            return;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Title);
            Close();
            return;
        }
        var cw = _web.CoreWebView2;
        cw.Settings.AreDevToolsEnabled = Debugger.IsAttached;
        cw.Settings.IsStatusBarEnabled = false;
        cw.Settings.AreDefaultContextMenusEnabled = false;
        cw.SetVirtualHostNameToFolderMapping(AssetsHost, assets, CoreWebView2HostResourceAccessKind.Allow);
        cw.SetVirtualHostNameToFolderMapping(DocHost, _work, CoreWebView2HostResourceAccessKind.Allow);
        cw.WebMessageReceived += OnMessage;
        cw.Navigate($"https://{AssetsHost}/host.html");
    }

    private void NoRuntime()
    {
        if (MessageBox.Show(this,
                L.T("앙카·스리브 산출에는 Microsoft Edge WebView2 런타임이 필요합니다.\nWindows 11에는 들어 있고, Windows 10에서는 한 번 설치하면 됩니다.\n\n지금 설치 페이지를 열까요?"),
                Title, MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            Process.Start(new ProcessStartInfo("https://go.microsoft.com/fwlink/p/?LinkId=2124703") { UseShellExecute = true });
        Close();
    }

    private string? Setting(string key)
    {
        try { return _core.Call<string?>("settings.get", new { key }); }
        catch (CoreException) { return null; }
    }

    private async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        JsonNode? m;
        try { m = JsonNode.Parse(e.WebMessageAsJson); }
        catch (JsonException) { return; }
        var type = m?["type"]?.GetValue<string>();
        var cw = _web.CoreWebView2;
        switch (type)
        {
            case "ready":
            {
                JsonNode samples;
                try { samples = JsonNode.Parse(Setting(SamplesKey) ?? "[]") ?? new JsonArray(); }
                catch (JsonException) { samples = new JsonArray(); }
                string engine = "";
                try { engine = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assets", "anchor", "engine", "AIWA_REVISION")).Trim(); }
                catch (IOException) { }
                var init = new JsonObject
                {
                    ["pdf"] = $"https://{DocHost}/drawing.pdf",
                    ["file"] = _name + ".pdf",
                    ["mode"] = _mode,
                    ["lang"] = L.Code,
                    ["theme"] = Themes.Current.Dark ? "dark" : "light",
                    ["samples"] = samples,
                    ["engine"] = engine,
                    ["only"] = _page ?? 0, // the viewer's page: counted first (all pages are still listed)
                };
                await cw.ExecuteScriptAsync($"fdInit({init.ToJsonString()})");
                break;
            }
            case "samples":
                // every correction becomes a sample right away (as in aiwa)
                try { _core.Do("settings.set", new { key = SamplesKey, value = m!["samples"]!.ToJsonString() }); }
                catch (CoreException ex) { await cw.ExecuteScriptAsync($"fdError({JsonSerializer.Serialize(ex.Message)})"); }
                break;
            case "copy":
                try { Clipboard.SetText(m!["text"]!.GetValue<string>()); } catch (Exception) { }
                break;
            case "mode":
                _mode = m!["mode"]!.GetValue<string>() == "sleeve" ? "sleeve" : "anchor";
                UpdateTitle();
                break;
            case "print":
                try { cw.ShowPrintUI(CoreWebView2PrintDialogKind.Browser); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, Title); }
                break;
            case "place":
            {
                var name = m!["name"]?.GetValue<string>() ?? _name;
                var path = Path.Combine(_work, $"report-{DateTime.Now:HHmmss}.pdf");
                try
                {
                    var ps = cw.Environment.CreatePrintSettings();
                    ps.Orientation = CoreWebView2PrintOrientation.Landscape;
                    ps.PageWidth = 16.54; // A3, inches
                    ps.PageHeight = 11.69;
                    ps.MarginTop = ps.MarginBottom = ps.MarginLeft = ps.MarginRight = 0.4;
                    ps.ShouldPrintBackgrounds = true;
                    ps.ShouldPrintHeaderAndFooter = false;
                    if (!await cw.PrintToPdfAsync(path, ps)) throw new IOException(L.T("결과 PDF를 만들지 못했습니다."));
                    await _host.PlacePdf(path, name);
                    await cw.ExecuteScriptAsync("fdPlaced()");
                }
                catch (Exception ex) { await cw.ExecuteScriptAsync($"fdError({JsonSerializer.Serialize(ex.Message)})"); }
                break;
            }
        }
    }
}

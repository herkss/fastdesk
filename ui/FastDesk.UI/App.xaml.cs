using System.Diagnostics;
using System.IO;
using System.Windows;
using FastDesk.Core;
using FastDesk.UI.Services;

namespace FastDesk.UI;

public partial class App : Application
{
    public static FastDeskCore Core { get; private set; } = null!;
    public static string DataRoot { get; private set; } = "";
    private static bool _restart;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, ex) =>
        {
            MessageBox.Show(ex.Exception.Message, "FastDesk", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };

        // %AppData%\FastDesk holds the recipe DB, blob store, tile cache and the printer Inbox spool.
        DataRoot = Environment.GetEnvironmentVariable("FASTDESK_ROOT")
                   ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FastDesk");
        var exeDir = AppContext.BaseDirectory;
        try
        {
            Core = new FastDeskCore(DataRoot, new
            {
                pdfium_dir = exeDir,
                start_ingest = true,
                inbox_dir = Path.Combine(DataRoot, "Inbox"),
                l1_bytes = 768L << 20,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"엔진을 시작할 수 없습니다 / Engine failed to start:\n{ex.Message}", "FastDesk",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        // UI language (fixed for this run) and theme, both stored in the desk's settings table.
        L.Init(GetSetting("ui.language"));
        Themes.Apply(GetSetting("ui.theme"));
        // Local date + localized prefix for the "인쇄 묶음 yyyy-mm-dd" auto-bind binders.
        Core.Do("settings.set", new { key = "tz_offset_minutes", value = ((int)TimeZoneInfo.Local.GetUtcOffset(DateTime.Now).TotalMinutes).ToString() });
        Core.Do("settings.set", new { key = "printer.binder_prefix", value = L.T("인쇄 묶음") });

        var main = new MainWindow();
        MainWindow = main;
        main.Show();
        // `FastDesk.exe file.pdf …` or `FastDesk.exe work.fdesk` from Explorer.
        if (e.Args.Length > 0) main.OpenFromCommandLine(e.Args);
    }

    private static string? GetSetting(string key)
    {
        try { return Core.Call<string?>("settings.get", new { key }); }
        catch (CoreException) { return null; }
    }

    private static void SaveSetting(string key, string value)
    {
        try { Core.Do("settings.set", new { key, value }); }
        catch (CoreException) { }
    }

    /// <summary>Switch the theme immediately and remember it.</summary>
    public static void SetTheme(string id)
    {
        Themes.Apply(id);
        SaveSetting("ui.theme", Themes.Current.Id);
    }

    /// <summary>Remember the language; it applies after a restart, which is offered right away.</summary>
    public static void SetLanguage(string code, Window owner)
    {
        SaveSetting("ui.language", code);
        if (code == L.Setting) return; // back to the language already in use
        var ask = MessageBox.Show(owner, L.T("언어 설정은 다시 시작한 뒤 적용됩니다. 지금 다시 시작할까요?"), "FastDesk",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ask != MessageBoxResult.Yes) return;
        _restart = true;
        Current.Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Core?.Dispose();
        base.OnExit(e);
        // Start the new instance only after the engine has released the desk database.
        if (_restart && Environment.ProcessPath is { } exe)
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false });
    }
}
